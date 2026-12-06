using System.IO;
using ApexHUD.Core.RaceControl.Contracts;

namespace ApexHUD.Core.RaceControl.Storage;

/// <summary>Why a <see cref="JournalWriter"/> stopped writing (06 §14.3, 05 §13).</summary>
public enum JournalFailure : byte
{
    None = 0,
    /// <summary>No space on the disk.</summary>
    DiskFull = 1,
    /// <summary>No access to the folder or file.</summary>
    AccessDenied = 2,
    /// <summary>Any other IO error.</summary>
    IoError = 3,
    /// <summary>The timeline reached <see cref="JournalWriterOptions.MaxLineBytes"/> (2 GiB, 06 §14.3).</summary>
    SizeLimit = 4,
    /// <summary>One event does not fit into a 1 MiB batch (06 §3). Not expected from the catalog payloads.</summary>
    EventTooLarge = 5,
}

/// <summary>State of a <see cref="JournalWriter"/>.</summary>
public enum JournalWriterState : byte
{
    /// <summary>Accepting and writing events.</summary>
    Open = 0,
    /// <summary>A write failed or a limit was reached (<see cref="JournalWriter.Failure"/>): nothing more is written by
    /// this writer; history continues in memory (06 §14.3). A retry is a new writer on a new segment.</summary>
    Stopped = 1,
    /// <summary>Disposed.</summary>
    Disposed = 2,
}

/// <summary>
/// What one call of the <see cref="JournalWriter"/> changed: which <c>Seq</c> became durable (the <c>Flush(true)</c>
/// of the batch containing them returned, 06 §14.2) and which ones failed and live in memory only. Ranges are
/// inclusive; an empty range is (0, 0). Events neither durable nor failed are still pending.
/// </summary>
public readonly record struct JournalWriteResult(long DurableFirstSeq, long DurableLastSeq, long FailedFirstSeq, long FailedLastSeq, JournalFailure Failure)
{
    public static JournalWriteResult Nothing => default;

    public bool HasDurable => DurableFirstSeq > 0;
    public bool HasFailed => FailedFirstSeq > 0;

    public bool IsDurable(long seq) => HasDurable && seq >= DurableFirstSeq && seq <= DurableLastSeq;
    public bool IsFailed(long seq) => HasFailed && seq >= FailedFirstSeq && seq <= FailedLastSeq;

    /// <summary>Maps a failure to the reason of the history recording state (06 §14.3).</summary>
    public static MemoryOnlyReason ToMemoryOnlyReason(JournalFailure failure) => failure switch
    {
        JournalFailure.None => MemoryOnlyReason.None,
        JournalFailure.DiskFull => MemoryOnlyReason.DiskFull,
        JournalFailure.AccessDenied => MemoryOnlyReason.AccessDenied,
        JournalFailure.SizeLimit => MemoryOnlyReason.SizeLimit,
        _ => MemoryOnlyReason.IoError,
    };
}

/// <summary>Limits and timing of a <see cref="JournalWriter"/>; the defaults are the values of 06 §3, §7, §14.3.</summary>
public sealed record JournalWriterOptions
{
    /// <summary>Automatic events: a batch is written when this many are pending (06 §7: 256).</summary>
    public int AutoBatchEvents { get; init; } = JournalFormat.AutoBatchEvents;
    /// <summary>Automatic events: a batch is written when the oldest pending one is this old (06 §7: 1 s).</summary>
    public TimeSpan AutoFlushInterval { get; init; } = JournalFormat.AutoFlushInterval;
    /// <summary>New segment when the current one would grow past this (06 §3: 64 MiB).</summary>
    public long MaxSegmentBytes { get; init; } = JournalFormat.MaxSegmentBytes;
    /// <summary>New segment when the session time of a batch is this far from the segment's first event (06 §3: 6 h).</summary>
    public double MaxSegmentSessionSeconds { get; init; } = JournalFormat.MaxSegmentSessionSeconds;
    /// <summary>All segments of the timeline together (06 §14.3: 2 GiB).</summary>
    public long MaxLineBytes { get; init; } = JournalFormat.MaxLineBytes;
    /// <summary>Clock of the batching timer (monotonic timestamps only; wall time is never used).</summary>
    public TimeProvider Time { get; init; } = TimeProvider.System;

    /// <summary>Test seam: opens a new segment file (must create, never overwrite). Null = <see cref="FileStream"/>.</summary>
    internal Func<string, IJournalFile>? OpenFile { get; init; }

    internal void Validate()
    {
        if (AutoBatchEvents < 1 || AutoBatchEvents > JournalFormat.MaxEventsPerBatch) throw new ArgumentOutOfRangeException(nameof(AutoBatchEvents));
        if (AutoFlushInterval < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(AutoFlushInterval));
        if (MaxSegmentBytes <= JournalFormat.SegmentHeaderBytes) throw new ArgumentOutOfRangeException(nameof(MaxSegmentBytes));
        if (!(MaxSegmentSessionSeconds > 0)) throw new ArgumentOutOfRangeException(nameof(MaxSegmentSessionSeconds));
        if (MaxLineBytes <= JournalFormat.SegmentHeaderBytes) throw new ArgumentOutOfRangeException(nameof(MaxLineBytes));
        ArgumentNullException.ThrowIfNull(Time);
    }
}

/// <summary>An open segment file as the writer needs it (test seam for IO failures).</summary>
internal interface IJournalFile : IDisposable
{
    long Length { get; }
    void Write(ReadOnlySpan<byte> bytes);
    /// <summary><c>FileStream.Flush(true)</c>: returns after the OS wrote the data to the device (<c>FlushFileBuffers</c>).</summary>
    void FlushToDisk();
}

/// <summary>Segment file on disk: created new (never overwrites), unbuffered writes, readers may open it meanwhile.</summary>
internal sealed class FileJournalFile : IJournalFile
{
    private readonly FileStream _stream;

    public FileJournalFile(string path)
    {
        _stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read, bufferSize: 0, FileOptions.None);
    }

    public long Length => _stream.Length;
    public void Write(ReadOnlySpan<byte> bytes) => _stream.Write(bytes);
    public void FlushToDisk() => _stream.Flush(flushToDisk: true);
    public void Dispose() => _stream.Dispose();
}

/// <summary>
/// Writes the events of one timeline to its journal <c>.rcj</c> (06 §3, §7, §14). Owned by the history thread
/// (05 §2): never used on the telemetry thread — every public member throws there.
/// <list type="bullet">
/// <item>Events arrive in <c>Seq</c> order without holes (05 §7.2); a different <c>Seq</c> is refused.</item>
/// <item>Automatic events are kept in memory and written as one batch, then <c>Flush(true)</c>, when 256 are pending or
/// the oldest is 1 s old (<see cref="Tick"/>), 06 §7.</item>
/// <item>User input (<see cref="RaceEventCatalog.IsUserInput"/>) goes into its own batch with an immediate
/// <c>Flush(true)</c>; pending automatic events are written first, so the order of <c>Seq</c> holds (06 §7, §14.2).</item>
/// <item>Each call returns which <c>Seq</c> became durable or failed (<see cref="JournalWriteResult"/>).</item>
/// <item>A batch never spans segments. New segment at 64 MiB or 6 h of session time (06 §3); the line stops at 2 GiB
/// (06 §14.3).</item>
/// <item>IO errors never escape: the writer stops (<see cref="JournalWriterState.Stopped"/>, <see cref="Failure"/>),
/// the affected events are reported failed, history continues in memory. Bytes of a failed batch may be on disk as a
/// torn tail; the reader ends that segment there.</item>
/// <item>Files are only created (<see cref="FileMode.CreateNew"/>) and appended; existing segments are never
/// overwritten, truncated or deleted here.</item>
/// </list>
/// Continuing a timeline after a restart (06 §8.2 p.5, 06 §14.4) is <see cref="ContinueInNewSegment"/>: always a new
/// segment, the next <c>Seq</c> after the last valid one read by <see cref="JournalReader"/>. Nothing here depends on how
/// long the line was not written (no wall-clock and no maximum absence).
/// </summary>
public sealed class JournalWriter : IDisposable
{
    /// <summary>Name of the telemetry thread (<c>TelemetryService</c>): no file IO there (AGENTS.md §6, 05 §2).</summary>
    public const string TelemetryThreadName = "ApexHUD-Telemetry";

    private readonly string _directory;
    private readonly Guid _timelineId;
    private readonly JournalWriterOptions _options;
    private readonly Func<string, IJournalFile> _open;

    // Pending automatic events: encoded JSON and their session times; Seq = _pendingFirstSeq + index.
    private readonly List<byte[]> _pending = new();
    private readonly List<double> _pendingTimes = new();
    private long _pendingFirstSeq;
    private long _pendingSinceTimestamp;

    private IJournalFile? _file;
    private uint _segment;
    private long _segmentBytes;
    private bool _segmentHasBatches;
    private double _segmentFirstSessionTime = double.NaN;
    private long _lineBytesBeforeSegment;

    private JournalWriter(string directory, Guid timelineId, JournalWriterOptions? options, uint segment, long nextSeq, long existingLineBytes)
    {
        _directory = directory;
        _timelineId = timelineId;
        _options = options ?? new JournalWriterOptions();
        _options.Validate();
        _open = _options.OpenFile ?? (p => new FileJournalFile(p));
        _segment = segment;
        NextSeq = nextSeq;
        LastDurableSeq = nextSeq - 1;
        _lineBytesBeforeSegment = existingLineBytes;
    }

    /// <summary>
    /// Starts the journal of a new timeline: creates <c>events-000001.rcj</c> in <paramref name="lineDirectory"/>
    /// (the folder must exist; 06 §2 is STOR-05). The first event must have <c>Seq = 1</c>.
    /// </summary>
    /// <exception cref="IOException">The segment already exists (never overwritten) or cannot be created.</exception>
    /// <exception cref="UnauthorizedAccessException">No access.</exception>
    public static JournalWriter CreateNew(string lineDirectory, Guid timelineId, JournalWriterOptions? options = null)
    {
        GuardThread();
        CheckArgs(lineDirectory, timelineId);
        if (JournalFormat.ListSegments(lineDirectory).Count > 0)
            throw new IOException("the timeline folder already has journal segments; continue with ContinueInNewSegment");
        var w = new JournalWriter(lineDirectory, timelineId, options, 1, 1, 0);
        w.OpenSegment(1);
        return w;
    }

    /// <summary>
    /// Continues a timeline in a new segment (06 §8.2 p.5, 06 §14.4): after a restart or after a failed writer. The
    /// segment number is one past the highest existing one, so earlier segments are never touched. The first event
    /// must have <paramref name="nextSeq"/> = the last valid <c>Seq</c> read by <see cref="JournalReader"/> + 1 (after a
    /// failed write, take it from the reader, not from the failed writer: a batch reported failed may still be on disk).
    /// Existing segment sizes count toward the 2 GiB limit.
    /// </summary>
    public static JournalWriter ContinueInNewSegment(string lineDirectory, Guid timelineId, long nextSeq, JournalWriterOptions? options = null)
    {
        GuardThread();
        CheckArgs(lineDirectory, timelineId);
        if (nextSeq < 1) throw new ArgumentOutOfRangeException(nameof(nextSeq));
        var existing = JournalFormat.ListSegments(lineDirectory);
        uint segment = existing.Count == 0 ? 1 : checked(existing[^1].Number + 1);
        if (segment > JournalFormat.MaxSegmentNumber) throw new IOException("no segment number left");
        long bytes = 0;
        foreach (var (_, path) in existing) bytes = checked(bytes + new FileInfo(path).Length);
        var w = new JournalWriter(lineDirectory, timelineId, options, segment, nextSeq, bytes);
        if (bytes + JournalFormat.SegmentHeaderBytes > w._options.MaxLineBytes)
        {
            w.Stop(JournalFailure.SizeLimit);
            return w;
        }
        w.OpenSegment(segment);
        return w;
    }

    private static void CheckArgs(string lineDirectory, Guid timelineId)
    {
        ArgumentException.ThrowIfNullOrEmpty(lineDirectory);
        if (timelineId == Guid.Empty) throw new ArgumentOutOfRangeException(nameof(timelineId));
        if (!Directory.Exists(lineDirectory)) throw new DirectoryNotFoundException("timeline folder does not exist");
    }

    /// <summary>The <c>Seq</c> the next <see cref="Append"/> must carry.</summary>
    public long NextSeq { get; private set; }

    /// <summary>Highest <c>Seq</c> confirmed on disk (everything up to it is durable); <c>nextSeq − 1</c> at start.</summary>
    public long LastDurableSeq { get; private set; }

    /// <summary>Number of the segment being written.</summary>
    public uint CurrentSegment => _segment;

    /// <summary>Bytes of all segments of the timeline, as far as this writer knows.</summary>
    public long LineBytes => _lineBytesBeforeSegment + _segmentBytes;

    public JournalWriterState State { get; private set; }

    public JournalFailure Failure { get; private set; }

    /// <summary>Automatic events waiting for their batch.</summary>
    public int PendingCount => _pending.Count;

    /// <summary>
    /// Takes the next event. User input is written in its own batch at once with <c>Flush(true)</c>; automatic events
    /// wait for the batch rule (06 §7). After the writer stopped, the event is reported failed at once.
    /// </summary>
    /// <exception cref="ArgumentException"><c>Seq</c> is not <see cref="NextSeq"/>, or the event cannot be encoded
    /// (undefined enum value): nothing changes.</exception>
    public JournalWriteResult Append(in RaceEvent e)
    {
        GuardThread();
        ObjectDisposedException.ThrowIf(State == JournalWriterState.Disposed, this);
        if (e.Seq != NextSeq) throw new ArgumentException("Seq " + e.Seq + " where " + NextSeq + " was expected (05 §7.2)", nameof(e));
        byte[] json = EventCodec.Encode(in e); // throws before any state changes

        if (State == JournalWriterState.Stopped)
        {
            NextSeq++;
            return new JournalWriteResult(0, 0, e.Seq, e.Seq, Failure);
        }
        if (_pending.Count == 0)
        {
            _pendingFirstSeq = e.Seq;
            _pendingSinceTimestamp = _options.Time.GetTimestamp();
        }
        _pending.Add(json);
        _pendingTimes.Add(e.Header.SessionTime);
        NextSeq++;

        if (RaceEventCatalog.IsUserInput(e.Kind))
            return WritePending(lastAlone: true);
        if (_pending.Count >= _options.AutoBatchEvents || IsDue())
            return WritePending(lastAlone: false);
        return JournalWriteResult.Nothing;
    }

    /// <summary>The history loop calls this on every wake-up (≤ 250 ms, 05 §7.1): writes the pending batch when the
    /// oldest automatic event is <see cref="JournalWriterOptions.AutoFlushInterval"/> old.</summary>
    public JournalWriteResult Tick()
    {
        GuardThread();
        if (State != JournalWriterState.Open || _pending.Count == 0 || !IsDue()) return JournalWriteResult.Nothing;
        return WritePending(lastAlone: false);
    }

    /// <summary>Writes and flushes everything pending now (shutdown, end of the timeline).</summary>
    public JournalWriteResult Flush()
    {
        GuardThread();
        if (State != JournalWriterState.Open || _pending.Count == 0) return JournalWriteResult.Nothing;
        return WritePending(lastAlone: false);
    }

    /// <summary>Flushes what is pending (errors are swallowed and leave the events failed) and closes the file.</summary>
    public void Dispose()
    {
        if (State == JournalWriterState.Disposed) return;
        GuardThread();
        if (State == JournalWriterState.Open && _pending.Count > 0) WritePending(lastAlone: false);
        CloseFile();
        State = JournalWriterState.Disposed;
    }

    private bool IsDue() => _options.Time.GetElapsedTime(_pendingSinceTimestamp) >= _options.AutoFlushInterval;

    // ------------------------------------------------------------------ writing

    private JournalWriteResult WritePending(bool lastAlone)
    {
        long first = _pendingFirstSeq;
        long last = first + _pending.Count - 1;
        var batches = Split(lastAlone);
        _pending.Clear();
        _pendingTimes.Clear();

        if (batches is null) return Fail(first, last, JournalFailure.EventTooLarge);

        long written = first - 1; // last Seq whose batch was handed to the file
        try
        {
            foreach (var b in batches)
            {
                if (!EnsureRoom(b.Bytes.Length, b.FirstSessionTime))
                {
                    // Size limit: what was written so far is flushed and reported; the rest fails.
                    _file?.FlushToDisk();
                    var limited = Durable(first, written);
                    Stop(JournalFailure.SizeLimit);
                    return limited with { FailedFirstSeq = written + 1, FailedLastSeq = last, Failure = JournalFailure.SizeLimit };
                }
                _file!.Write(b.Bytes);
                _segmentBytes += b.Bytes.Length;
                _segmentHasBatches = true;
                written = b.LastSeq;
            }
            _file!.FlushToDisk();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ObjectDisposedException)
        {
            // Nothing of this call is confirmed: report all of it failed (some bytes may be on disk as a torn tail).
            return Fail(first, last, Classify(ex));
        }
        return Durable(first, last);
    }

    private JournalWriteResult Durable(long first, long last)
    {
        if (last < first) return JournalWriteResult.Nothing;
        LastDurableSeq = last;
        return new JournalWriteResult(first, last, 0, 0, JournalFailure.None);
    }

    private JournalWriteResult Fail(long first, long last, JournalFailure failure)
    {
        Stop(failure);
        return new JournalWriteResult(0, 0, first, last, failure);
    }

    private void Stop(JournalFailure failure)
    {
        Failure = failure;
        State = JournalWriterState.Stopped;
        CloseFile();
    }

    private void CloseFile()
    {
        try { _file?.Dispose(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* closing a failed file: nothing left to save */ }
        _file = null;
    }

    /// <summary>Maps an IO exception to a failure (disk full: ERROR_DISK_FULL 112, ERROR_HANDLE_DISK_FULL 39).</summary>
    public static JournalFailure Classify(Exception ex) => ex switch
    {
        UnauthorizedAccessException => JournalFailure.AccessDenied,
        IOException io when (io.HResult & 0xFFFF) is 112 or 39 => JournalFailure.DiskFull,
        _ => JournalFailure.IoError,
    };

    private readonly record struct Batch(byte[] Bytes, long LastSeq, double FirstSessionTime);

    /// <summary>
    /// Cuts the pending events into batches of at most <see cref="JournalFormat.MaxPayloadBytes"/>; with
    /// <paramref name="lastAlone"/> the last event (user input) gets a batch of its own. Null when one event alone is
    /// larger than a batch.
    /// </summary>
    private List<Batch>? Split(bool lastAlone)
    {
        var result = new List<Batch>();
        int n = _pending.Count;
        int autoEnd = lastAlone ? n - 1 : n;
        int start = 0;
        while (start < autoEnd)
        {
            int end = start;
            long size = JournalFormat.PayloadPrefixBytes + 2; // '[' and ']'
            while (end < autoEnd && end - start < JournalFormat.MaxEventsPerBatch)
            {
                long add = _pending[end].Length + (end > start ? 1 : 0);
                if (size + add > JournalFormat.MaxPayloadBytes) break;
                size += add;
                end++;
            }
            if (end == start) return null;
            result.Add(Build(start, end));
            start = end;
        }
        if (lastAlone)
        {
            if (JournalFormat.PayloadPrefixBytes + 2L + _pending[n - 1].Length > JournalFormat.MaxPayloadBytes) return null;
            result.Add(Build(n - 1, n));
        }
        return result;
    }

    private Batch Build(int start, int end)
    {
        int jsonBytes = 2 + (end - start - 1);
        for (int i = start; i < end; i++) jsonBytes += _pending[i].Length;
        int payloadLength = JournalFormat.PayloadPrefixBytes + jsonBytes;
        var bytes = new byte[JournalFormat.BatchHeaderBytes + payloadLength];
        var payload = bytes.AsSpan(JournalFormat.BatchHeaderBytes);
        long firstSeq = _pendingFirstSeq + start;
        JournalFormat.WritePayloadPrefix(payload, firstSeq, end - start);
        int at = JournalFormat.PayloadPrefixBytes;
        payload[at++] = (byte)'[';
        for (int i = start; i < end; i++)
        {
            if (i > start) payload[at++] = (byte)',';
            _pending[i].CopyTo(payload[at..]);
            at += _pending[i].Length;
        }
        payload[at] = (byte)']';
        JournalFormat.WriteBatchHeader(bytes, payload);
        return new Batch(bytes, _pendingFirstSeq + end - 1, _pendingTimes[start]);
    }

    /// <summary>
    /// Makes sure the current segment can take a batch of <paramref name="batchBytes"/>: rolls to a new segment at the
    /// size or session-time limit (06 §3). False when the timeline limit (06 §14.3) would be passed.
    /// </summary>
    private bool EnsureRoom(int batchBytes, double batchSessionTime)
    {
        bool roll = _segmentHasBatches && (
            _segmentBytes + batchBytes > _options.MaxSegmentBytes
            || batchSessionTime - _segmentFirstSessionTime >= _options.MaxSegmentSessionSeconds);
        long need = batchBytes + (roll ? JournalFormat.SegmentHeaderBytes : 0);
        if (LineBytes + need > _options.MaxLineBytes) return false;
        if (roll)
        {
            if (_segment >= JournalFormat.MaxSegmentNumber) throw new IOException("no segment number left");
            _file!.FlushToDisk();
            CloseFile();
            _lineBytesBeforeSegment += _segmentBytes;
            _segmentBytes = 0;
            OpenSegment(_segment + 1);
        }
        if (!_segmentHasBatches) _segmentFirstSessionTime = batchSessionTime;
        return true;
    }

    private void OpenSegment(uint number)
    {
        string path = Path.Combine(_directory, JournalFormat.SegmentFileName(number));
        var file = _open(path); // CreateNew: an existing segment is never overwritten
        try
        {
            Span<byte> header = stackalloc byte[JournalFormat.SegmentHeaderBytes];
            JournalFormat.WriteSegmentHeader(header, number, _timelineId);
            file.Write(header);
        }
        catch
        {
            file.Dispose();
            throw;
        }
        _file = file;
        _segment = number;
        _segmentBytes = JournalFormat.SegmentHeaderBytes;
        _segmentHasBatches = false;
        _segmentFirstSessionTime = double.NaN;
    }

    private static void GuardThread()
    {
        if (Thread.CurrentThread.Name == TelemetryThreadName)
            throw new InvalidOperationException("journal IO on the telemetry thread (AGENTS.md §6, 05 §2)");
    }
}
