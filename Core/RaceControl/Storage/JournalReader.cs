using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using ApexHUD.Core.RaceControl.Contracts;

namespace ApexHUD.Core.RaceControl.Storage;

/// <summary>Where and why valid data of a segment or of the timeline ends (06 §3, §14.3).</summary>
public enum JournalStopReason : byte
{
    /// <summary>Read to the end: no damage.</summary>
    None = 0,
    /// <summary>Segment shorter than its 32-byte header (crash right after creation).</summary>
    TruncatedSegmentHeader = 1,
    /// <summary>Wrong segment magic or version 0.</summary>
    BadSegmentHeader = 2,
    /// <summary>Newer format version: the segment is not read and the timeline is view-only (06 §14.3).</summary>
    UnsupportedVersion = 3,
    /// <summary>Segment number in the header differs from the file name.</summary>
    SegmentNumberMismatch = 4,
    /// <summary><c>TimelineId</c> in the header differs from the timeline's.</summary>
    TimelineMismatch = 5,
    /// <summary>Segment numbers of the folder have a hole (or do not start at 1).</summary>
    MissingSegment = 6,
    /// <summary>Batch header magic is wrong (also: zero-filled tail).</summary>
    BadBatchMagic = 7,
    /// <summary>Batch length outside 13…1 MiB (06 §14.3).</summary>
    BatchLengthOutOfRange = 8,
    /// <summary>Batch (header or payload) runs past the end of the file: torn tail.</summary>
    BatchPastEndOfFile = 9,
    /// <summary>CRC-32 of the payload does not match.</summary>
    CrcMismatch = 10,
    /// <summary><c>count</c> outside 1…65 536.</summary>
    BadCount = 11,
    /// <summary><c>firstSeq</c> is 0, does not fit, or <c>firstSeq + count</c> overflows.</summary>
    SeqOverflow = 12,
    /// <summary>Unknown payload encoding.</summary>
    UnknownEncoding = 13,
    /// <summary><c>firstSeq</c> is not the next expected <c>Seq</c> (also across segments).</summary>
    SeqGap = 14,
    /// <summary>The JSON array cannot be parsed (syntax, duplicates, depth, trailing data).</summary>
    MalformedJson = 15,
    /// <summary>Number of array elements ≠ <c>count</c>.</summary>
    CountMismatch = 16,
    /// <summary>An event of a known kind is broken (wrong <c>s</c>, bad envelope or payload, catalog check failed).</summary>
    InvalidEvent = 17,
    /// <summary>The file could not be read (IO error); nothing after this point is trusted.</summary>
    ReadError = 18,
}

/// <summary>What the reader found in one segment file.</summary>
/// <param name="Number">Segment number (from the file name).</param>
/// <param name="Path">File path.</param>
/// <param name="Length">File length when it was opened.</param>
/// <param name="Version">Format version in the header; 0 when the header could not be read.</param>
/// <param name="ValidEnd">Offset just after the last valid batch (32 with no batches; 0 when the header is not valid).</param>
/// <param name="Batches">Valid batches.</param>
/// <param name="FirstSeq">First <c>Seq</c> of the valid batches; 0 when none.</param>
/// <param name="LastSeq">Last <c>Seq</c> of the valid batches; 0 when none.</param>
/// <param name="EndReason">Why reading of this segment ended (<see cref="JournalStopReason.None"/>: clean end of file).</param>
public sealed record JournalSegmentInfo(uint Number, string Path, long Length, ushort Version, long ValidEnd, int Batches,
    long FirstSeq, long LastSeq, JournalStopReason EndReason)
{
    /// <summary>Bytes after the valid data: the damaged or torn tail recovery may copy and cut (STOR-05).</summary>
    public long TailBytes => Math.Max(0, Length - ValidEnd);

    /// <summary>Position of the first byte that is not valid data.</summary>
    public JournalPosition ValidEndPosition => new(Number, Math.Max(ValidEnd, JournalPosition.SegmentHeaderBytes));
}

/// <summary>Result of reading a journal (06 §3, §8.2, §14.3). Read-only facts; the files were not changed.</summary>
public sealed class JournalReadResult
{
    internal JournalReadResult(Guid timelineId, List<RaceEvent> events, List<SkippedJournalEvent> skipped,
        List<JournalSegmentInfo> segments, JournalStopReason stop, JournalPosition stopPosition, int unreadSegments, bool viewOnly)
    {
        TimelineId = timelineId;
        Events = events;
        Skipped = skipped;
        Segments = segments;
        StopReason = stop;
        StopPosition = stopPosition;
        UnreadSegments = unreadSegments;
        ViewOnly = viewOnly;
    }

    /// <summary>Timeline of the segments (header of the first segment, or the expected id); empty when unknown.</summary>
    public Guid TimelineId { get; }

    /// <summary>Decoded events of the valid prefix, in <c>Seq</c> order (skipped events leave their numbers out).</summary>
    public IReadOnlyList<RaceEvent> Events { get; }

    /// <summary>Events skipped as unknown kind or newer schema (06 §14.3, <c>SkippedUnknown</c>).</summary>
    public IReadOnlyList<SkippedJournalEvent> Skipped { get; }

    /// <summary>Count of <see cref="Skipped"/>.</summary>
    public int SkippedUnknown => Skipped.Count;

    /// <summary>Segments looked at, in order; the last one is where reading ended.</summary>
    public IReadOnlyList<JournalSegmentInfo> Segments { get; }

    /// <summary>Why the timeline's valid data ends; <see cref="JournalStopReason.None"/> when the last segment ended cleanly.</summary>
    public JournalStopReason StopReason { get; }

    /// <summary>First position that is not part of the valid prefix (segment, offset).</summary>
    public JournalPosition StopPosition { get; }

    /// <summary>Segment files after the stop that were not read.</summary>
    public int UnreadSegments { get; }

    /// <summary>A segment has a newer format version: open for viewing only, never continue writing (06 §14.3).</summary>
    public bool ViewOnly { get; }

    /// <summary>True when segment files were found.</summary>
    public bool HasSegments => Segments.Count > 0;

    /// <summary>Highest <c>Seq</c> of the valid prefix (decoded or skipped); 0 when none. The next writer continues at +1.</summary>
    public long LastSeq { get; internal set; }

    /// <summary>True when any segment has bytes after its valid data (damaged or torn).</summary>
    public bool HasDamage => Segments.Any(s => s.EndReason != JournalStopReason.None);
}

/// <summary>
/// Reads the journal of a timeline as untrusted input (06 §3, §14.3, amendment D). Never writes: files are opened
/// read-only and shared, nothing is truncated, renamed or deleted here — cutting a damaged tail is recovery's job after
/// it saved a copy (STOR-05).
/// <list type="bullet">
/// <item>Segments are read in number order; inside a segment the first error ends its valid data (06 §3).</item>
/// <item>Every length and count is checked before memory is allocated, in checked <c>long</c> arithmetic: batch length
/// 13…1 MiB and inside the file, <c>count</c> 1…65 536, <c>firstSeq + count</c> without overflow; number of decoded
/// events = <c>count</c>.</item>
/// <item><c>Seq</c> continuity is checked inside and across segments: the line starts at <c>Seq 1</c> and every batch
/// starts right after the previous one, also in the next segment. A segment written after a restart (06 §8.2 p.5,
/// 06 §14.4) is accepted when it continues the <c>Seq</c>; how long the line was not written does not matter — no
/// wall clock and no maximum absence are assumed.</item>
/// <item>A newer segment version is not read: the timeline is view-only (<see cref="JournalReadResult.ViewOnly"/>).</item>
/// <item>Unknown event kinds and newer schema versions are skipped and counted; the batch stays valid.</item>
/// </list>
/// History thread or background recovery only — never the telemetry thread.
/// </summary>
public static class JournalReader
{
    /// <summary>Reads all segments of the timeline folder. Never throws for damaged or missing files.</summary>
    /// <param name="lineDirectory">Timeline folder (06 §2).</param>
    /// <param name="expectedTimelineId">When given, every segment header must carry it.</param>
    public static JournalReadResult ReadLine(string lineDirectory, Guid? expectedTimelineId = null)
    {
        GuardThread();
        ArgumentException.ThrowIfNullOrEmpty(lineDirectory);
        var events = new List<RaceEvent>();
        var skipped = new List<SkippedJournalEvent>();
        var infos = new List<JournalSegmentInfo>();
        IReadOnlyList<(uint Number, string Path)> segments;
        try
        {
            segments = JournalFormat.ListSegments(lineDirectory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new JournalReadResult(expectedTimelineId ?? Guid.Empty, events, skipped, infos, JournalStopReason.ReadError,
                JournalPosition.Start, 0, false);
        }

        Guid? timeline = expectedTimelineId;
        long expectedSeq = 1;
        long lastSeq = 0;
        var stop = JournalStopReason.None;
        var stopAt = JournalPosition.Start;
        bool viewOnly = false;
        int unread = 0;
        byte[]? buffer = null;
        try
        {
            for (int i = 0; i < segments.Count; i++)
            {
                var (number, path) = segments[i];
                if (number != (uint)(i + 1))
                {
                    stop = JournalStopReason.MissingSegment;
                    stopAt = new JournalPosition((uint)(i + 1), JournalPosition.SegmentHeaderBytes);
                    unread = segments.Count - i;
                    break;
                }
                var info = ReadSegmentCore(path, number, timeline, expectedSeq, events, skipped, ref buffer, out Guid headerTimeline);
                infos.Add(info);
                timeline ??= info.Version != 0 ? headerTimeline : null;
                if (info.Batches > 0)
                {
                    expectedSeq = info.LastSeq + 1;
                    lastSeq = info.LastSeq;
                }
                stop = info.EndReason;
                stopAt = info.ValidEndPosition;
                if (info.EndReason == JournalStopReason.UnsupportedVersion) viewOnly = true;
                bool headerUsable = info.ValidEnd >= JournalPosition.SegmentHeaderBytes;
                bool continuable = headerUsable && info.EndReason is not (JournalStopReason.SeqGap or JournalStopReason.ReadError);
                if (!continuable)
                {
                    unread = segments.Count - i - 1;
                    break;
                }
                // A damaged tail ends this segment; the next one is read only if it continues the Seq (checked there).
            }
        }
        finally
        {
            if (buffer is not null) ArrayPool<byte>.Shared.Return(buffer);
        }
        return new JournalReadResult(timeline ?? Guid.Empty, events, skipped, infos, stop, stopAt, unread, viewOnly) { LastSeq = lastSeq };
    }

    /// <summary>
    /// Reads one segment file (diagnostics, recovery of the last segment). <paramref name="expectedFirstSeq"/> when
    /// given must be the first batch's <c>firstSeq</c>; otherwise the first batch sets it.
    /// </summary>
    public static JournalReadResult ReadSegment(string path, Guid? expectedTimelineId = null, long? expectedFirstSeq = null)
    {
        GuardThread();
        ArgumentException.ThrowIfNullOrEmpty(path);
        var events = new List<RaceEvent>();
        var skipped = new List<SkippedJournalEvent>();
        byte[]? buffer = null;
        try
        {
            uint? number = JournalFormat.TryParseSegmentFileName(System.IO.Path.GetFileName(path), out uint n) ? n : null;
            var info = ReadSegmentCore(path, number, expectedTimelineId, expectedFirstSeq, events, skipped, ref buffer, out Guid headerTimeline);
            return new JournalReadResult(expectedTimelineId ?? (info.Version != 0 ? headerTimeline : Guid.Empty), events, skipped,
                new List<JournalSegmentInfo> { info }, info.EndReason, info.ValidEndPosition, 0,
                info.EndReason == JournalStopReason.UnsupportedVersion) { LastSeq = info.LastSeq };
        }
        finally
        {
            if (buffer is not null) ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static JournalSegmentInfo ReadSegmentCore(string path, uint? expectedNumber, Guid? expectedTimeline, long? expectedSeq,
        List<RaceEvent> events, List<SkippedJournalEvent> skipped, ref byte[]? buffer, out Guid headerTimeline)
    {
        headerTimeline = Guid.Empty;
        uint number = expectedNumber ?? 0;
        long length = 0;
        ushort version = 0;
        long validEnd = 0;
        int batches = 0;
        long firstSeq = 0, lastSeq = 0;
        long offset = 0;

        JournalSegmentInfo Info(JournalStopReason reason) =>
            new(number, path, length, version, validEnd, batches, firstSeq, lastSeq, reason);

        FileStream fs;
        try
        {
            // Read-only, shared with a live writer and with recovery; never modifies the file.
            fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 0, FileOptions.SequentialScan);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Info(JournalStopReason.ReadError);
        }

        using (fs)
        {
            try
            {
                length = fs.Length;
                Span<byte> head = stackalloc byte[JournalFormat.SegmentHeaderBytes];
                if (length < JournalFormat.SegmentHeaderBytes) return Info(JournalStopReason.TruncatedSegmentHeader);
                fs.ReadExactly(head);
                if (!JournalFormat.TryReadSegmentHeader(head, out var header) || header.Version == 0) return Info(JournalStopReason.BadSegmentHeader);
                version = header.Version;
                headerTimeline = header.TimelineId;
                if (header.Version > JournalFormat.CurrentVersion) return Info(JournalStopReason.UnsupportedVersion);
                if (expectedNumber is uint en && header.Segment != en) return Info(JournalStopReason.SegmentNumberMismatch);
                number = header.Segment;
                if (header.TimelineId == Guid.Empty || (expectedTimeline is Guid et && header.TimelineId != et))
                    return Info(JournalStopReason.TimelineMismatch);

                offset = JournalFormat.SegmentHeaderBytes;
                validEnd = offset;
                long? expected = expectedSeq;
                Span<byte> bh = stackalloc byte[JournalFormat.BatchHeaderBytes];
                while (offset < length)
                {
                    if (length - offset < JournalFormat.BatchHeaderBytes) return Info(JournalStopReason.BatchPastEndOfFile);
                    fs.ReadExactly(bh);
                    if (BinaryPrimitives.ReadUInt32LittleEndian(bh) != JournalFormat.BatchMagic) return Info(JournalStopReason.BadBatchMagic);
                    uint len = BinaryPrimitives.ReadUInt32LittleEndian(bh[4..]);
                    uint crc = BinaryPrimitives.ReadUInt32LittleEndian(bh[8..]);
                    switch (JournalFormat.CheckBatchLength(offset, len, length)) // before any allocation (06 §14.3)
                    {
                        case JournalFormat.BatchLengthCheck.OutOfRange: return Info(JournalStopReason.BatchLengthOutOfRange);
                        case JournalFormat.BatchLengthCheck.PastEndOfFile: return Info(JournalStopReason.BatchPastEndOfFile);
                    }
                    int size = (int)len; // ≤ 1 MiB after the check
                    if (buffer is null || buffer.Length < size)
                    {
                        if (buffer is not null) ArrayPool<byte>.Shared.Return(buffer);
                        buffer = ArrayPool<byte>.Shared.Rent(size);
                    }
                    var payload = buffer.AsSpan(0, size);
                    fs.ReadExactly(payload);
                    if (Crc32.Compute(payload) != crc) return Info(JournalStopReason.CrcMismatch);
                    switch (JournalFormat.CheckPayloadPrefix(payload, out long batchFirst, out int count))
                    {
                        case JournalFormat.PrefixCheck.BadCount: return Info(JournalStopReason.BadCount);
                        case JournalFormat.PrefixCheck.SeqOverflow: return Info(JournalStopReason.SeqOverflow);
                        case JournalFormat.PrefixCheck.UnknownEncoding: return Info(JournalStopReason.UnknownEncoding);
                    }
                    if (expected is long exp && batchFirst != exp) return Info(JournalStopReason.SeqGap);
                    switch (EventCodec.DecodeBatch(payload[JournalFormat.PayloadPrefixBytes..], batchFirst, count, events, skipped))
                    {
                        case EventCodec.BatchDecodeStatus.MalformedJson: return Info(JournalStopReason.MalformedJson);
                        case EventCodec.BatchDecodeStatus.CountMismatch: return Info(JournalStopReason.CountMismatch);
                        case EventCodec.BatchDecodeStatus.InvalidEvent: return Info(JournalStopReason.InvalidEvent);
                    }
                    long batchLast = checked(batchFirst + count - 1);
                    if (batches == 0) firstSeq = batchFirst;
                    lastSeq = batchLast;
                    batches++;
                    expected = batchLast + 1;
                    offset = checked(offset + JournalFormat.BatchHeaderBytes + len);
                    validEnd = offset;
                }
                return Info(JournalStopReason.None);
            }
            catch (EndOfStreamException)
            {
                return Info(JournalStopReason.BatchPastEndOfFile); // the file shrank while it was read
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return Info(JournalStopReason.ReadError);
            }
        }
    }

    private static void GuardThread()
    {
        if (Thread.CurrentThread.Name == JournalWriter.TelemetryThreadName)
            throw new InvalidOperationException("journal IO on the telemetry thread (AGENTS.md §6, 05 §2)");
    }
}
