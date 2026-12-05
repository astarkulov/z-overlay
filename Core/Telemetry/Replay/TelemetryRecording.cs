using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using ApexHUD.Core.Diagnostics;
using ApexHUD.Core.Telemetry.Sdk;

namespace ApexHUD.Core.Telemetry.Replay;

/// <summary>Limits of a recording. The defaults are what the app uses; tests shrink them.</summary>
public sealed class RecordingLimits
{
    /// <summary>A file is closed and the session continues in a new one ("…_2.ahtel") past this many compressed bytes.</summary>
    public long MaxSegmentBytes { get; init; } = 512L * 1024 * 1024;
    /// <summary>… or past this many seconds (keeps seeking — which rebuilds state from the file's start — bounded).</summary>
    public double MaxSegmentSeconds { get; init; } = 30 * 60;
    /// <summary>Recording stops (nothing is deleted) when the recordings folder would grow past this.</summary>
    public long MaxDirectoryBytes { get; init; } = 5L * 1024 * 1024 * 1024;
    /// <summary>Recording stops when the drive has less free space than this; below twice this it warns.</summary>
    public long MinFreeBytes { get; init; } = 1L * 1024 * 1024 * 1024;
    /// <summary>Frames waiting for the disk (10 s at 60 Hz). A full queue drops frames instead of slowing the overlay.</summary>
    public int QueueFrames { get; init; } = 600;
    public long QueueBytes { get; init; } = 64L * 1024 * 1024;
    /// <summary>Wait for room instead of dropping (tests that need every frame; never used live).</summary>
    public bool BlockWhenFull { get; init; }
    /// <summary>Free bytes of the drive holding a directory (tests replace it).</summary>
    public Func<string, long>? FreeSpaceProbe { get; init; }
    /// <summary>Called by the recorder thread before each queued item is written (tests simulate a slow disk).</summary>
    internal Action? OnWriterItem { get; init; }
}

public enum RecorderState
{
    Starting,
    Recording,
    /// <summary>Asked to stop: writing what is still queued, then finishing the file.</summary>
    Stopping,
    Stopped,
    Failed
}

/// <summary>Recorder status for the UI and diagnostics (immutable copy).</summary>
public sealed record RecordingStatus(
    RecorderState State,
    string FileName,
    long Bytes,
    double Seconds,
    long Frames,
    long DroppedFrames,
    int Segment,
    bool LowDiskSpace,
    string Reason);

/// <summary>
/// Records live telemetry to *.ahtel without ever slowing the telemetry loop down:
/// <list type="bullet">
/// <item>the telemetry thread only copies the frame into a bounded queue (<see cref="Write"/> never touches the
/// disk and never blocks); a dedicated low-priority thread compresses and writes;</item>
/// <item>when the disk cannot keep up and the queue is full, frames are dropped, counted
/// (<see cref="DroppedFrames"/>) and marked in the file with a gap record — the overlay always wins over the
/// recording;</item>
/// <item>a file is written as ".part" and renamed when finished; a ".part" left behind by a crash is recovered at
/// the next start (<see cref="RecordingCatalog.RecoverIncomplete"/>);</item>
/// <item>long sessions continue in further files (<see cref="RecordingLimits.MaxSegmentBytes"/>,
/// <see cref="RecordingLimits.MaxSegmentSeconds"/>); each file starts with the layout and SessionInfo, so it plays
/// on its own;</item>
/// <item>recording stops (deletes nothing) when the folder limit or the free-space floor is reached; the reason is
/// in <see cref="Status"/>.</item>
/// </list>
/// </summary>
public sealed class TelemetryRecorder : IDisposable
{
    private sealed class Item
    {
        public byte Kind;
        public VarLayout? Layout;
        public int YamlVersion;
        public string? Yaml;
        public int Tick;
        public double Seconds;
        public byte[]? Data;
        public int Length;
        public int DroppedBefore;
        public long Bytes;
    }

    private static readonly Regex TrackRegex = new(@"^\s*TrackDisplayName:\s*(.+?)\s*$", RegexOptions.Multiline | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));

    private readonly RecordingLimits _limits;
    private readonly string _directory;
    private readonly string _firstPath;
    private readonly bool _autoName;
    private string _segmentBase = "";
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly object _lock = new();
    private readonly Queue<Item> _queue = new();
    private readonly Thread _thread;
    private readonly ManualResetEventSlim _done = new(false);
    private int _queuedFrames;
    private long _queuedBytes;
    private bool _closing;      // guarded by _lock: no more items accepted
    private bool _writerDone;   // guarded by _lock
    private string _stopReason = "stopped";

    // Producer side (telemetry thread only)
    private VarLayout? _sentLayout;
    private int _sentYamlVersion = int.MinValue;
    private int _pendingDrops;
    private double _lastWarnDrop = double.NegativeInfinity;

    // Status (written by the writer thread, read by anyone)
    private volatile RecorderState _state = RecorderState.Starting;
    private volatile string _reason = "";
    private volatile string _currentPath;
    private volatile bool _lowDisk;
    private volatile int _segment = 1;
    private long _bytesFinished, _bytesCurrent, _frames, _dropped;
    private long _durationTicks; // seconds × 1e6, for atomic reads
    private readonly List<string> _finishedFiles = new();
    private string _track = "";
    private long _folderBytesAtStart;
    private double _firstSeconds = double.NaN;
    private long _gapsWritten;

    private TelemetryRecorder(string directory, string firstPath, RecordingLimits? limits, bool autoName)
    {
        _limits = limits ?? new RecordingLimits();
        _directory = directory;
        _firstPath = firstPath;
        _autoName = autoName;
        _currentPath = firstPath;
        _thread = new Thread(Run) { IsBackground = true, Name = "ApexHUD-Recorder", Priority = ThreadPriority.BelowNormal };
        _thread.Start();
    }

    /// <summary>%AppData%\ApexHUD\recordings (tests point it elsewhere).</summary>
    public static string DefaultDirectory { get; set; } =
        System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ApexHUD", "recordings");

    /// <summary>Starts recording into a new file "session-yyyyMMdd-HHmmss.ahtel" in <paramref name="directory"/>.
    /// Returns at once: the file is opened (and limits are checked) on the recorder thread.</summary>
    public static TelemetryRecorder Create(string directory, RecordingLimits? limits = null) =>
        new(directory, System.IO.Path.Combine(directory, $"session-{DateTime.Now:yyyyMMdd-HHmmss}{RecordingFormat.Extension}"), limits, autoName: true);

    /// <summary>Records to exactly <paramref name="path"/> (fails if it exists). Tests.</summary>
    public static TelemetryRecorder CreateAt(string path, RecordingLimits? limits = null)
    {
        string dir = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path)) ?? ".";
        return new TelemetryRecorder(dir, System.IO.Path.GetFullPath(path), limits, autoName: false);
    }

    public RecorderState State => _state;
    /// <summary>Final path of the file being written (or the last one written).</summary>
    public string Path => _currentPath;
    public long FramesWritten => Interlocked.Read(ref _frames);
    public long DroppedFrames => Interlocked.Read(ref _dropped);
    public long BytesWritten => Interlocked.Read(ref _bytesFinished) + Interlocked.Read(ref _bytesCurrent);
    public double DurationSeconds => Interlocked.Read(ref _durationTicks) / 1e6;
    public int Segment => _segment;
    public bool LowDiskSpace => _lowDisk;
    /// <summary>Why recording stopped or failed ("" while recording).</summary>
    public string Reason => _reason;

    /// <summary>Finished files of this recording (one per segment).</summary>
    public IReadOnlyList<string> FinishedFiles
    {
        get { lock (_finishedFiles) return _finishedFiles.ToArray(); }
    }

    public RecordingStatus Status => new(_state, System.IO.Path.GetFileName(_currentPath), BytesWritten, DurationSeconds,
        FramesWritten, DroppedFrames, _segment, _lowDisk, _reason);

    // ------------------------------------------------------------------ producer (telemetry thread)

    /// <summary>
    /// Queues one frame (plus layout / SessionInfo when they changed). Never blocks and never does IO unless
    /// <see cref="RecordingLimits.BlockWhenFull"/>: when the queue is full the frame is dropped and counted.
    /// The frame buffer is copied, so the source may reuse it.
    /// </summary>
    public void Write(TelemetryFrame frame, int sessionInfoVersion, Func<string> getYaml, double? secondsOverride = null)
    {
        if (_state is RecorderState.Stopping or RecorderState.Stopped or RecorderState.Failed) return;
        double secs = secondsOverride ?? _clock.Elapsed.TotalSeconds;

        if (!ReferenceEquals(frame.Layout, _sentLayout))
        {
            // Layout and SessionInfo are never dropped on their own: if they do not fit, this frame is dropped
            // and they are offered again with the next one.
            int r = Enqueue(new Item { Kind = RecordingFormat.KindLayout, Layout = frame.Layout, Bytes = 64L * frame.Layout.Vars.Count }, isFrame: false);
            if (r <= 0)
            {
                if (r == 0) Drop();
                return;
            }
            _sentLayout = frame.Layout;
        }
        if (sessionInfoVersion != _sentYamlVersion)
        {
            string yaml = getYaml();
            if (!string.IsNullOrEmpty(yaml))
            {
                int r = Enqueue(new Item { Kind = RecordingFormat.KindYaml, YamlVersion = sessionInfoVersion, Yaml = yaml, Bytes = 2L * yaml.Length }, isFrame: false);
                if (r <= 0)
                {
                    if (r == 0) Drop();
                    return;
                }
                _sentYamlVersion = sessionInfoVersion;
            }
        }

        int len = frame.Buffer.Length;
        byte[] data = ArrayPool<byte>.Shared.Rent(Math.Max(1, len));
        System.Buffer.BlockCopy(frame.Buffer, 0, data, 0, len);
        var item = new Item
        {
            Kind = RecordingFormat.KindFrame, Tick = frame.Tick, Seconds = secs, Data = data, Length = len,
            DroppedBefore = _pendingDrops, Bytes = len
        };
        int added = Enqueue(item, isFrame: true);
        if (added <= 0)
        {
            ArrayPool<byte>.Shared.Return(data);
            if (added == 0) Drop();
            return;
        }
        _pendingDrops = 0;
    }

    /// <returns>1 queued, 0 queue full (the caller drops the frame), -1 the recorder is closing.</returns>
    private int Enqueue(Item item, bool isFrame)
    {
        lock (_lock)
        {
            while (true)
            {
                if (_closing || _writerDone) return -1;
                bool fits = (!isFrame || _queuedFrames < _limits.QueueFrames)
                            && (_queuedBytes + item.Bytes <= _limits.QueueBytes || _queue.Count == 0);
                if (fits) break;
                if (!_limits.BlockWhenFull) return 0;
                Monitor.Wait(_lock, 100);
            }
            _queue.Enqueue(item);
            if (isFrame) _queuedFrames++;
            _queuedBytes += item.Bytes;
            Monitor.PulseAll(_lock);
            return 1;
        }
    }

    private void Drop()
    {
        _pendingDrops++;
        Interlocked.Increment(ref _dropped);
        double now = _clock.Elapsed.TotalSeconds;
        if (now - _lastWarnDrop > 30)
        {
            _lastWarnDrop = now;
            Log.Warn("Recorder", $"The disk is not keeping up: dropping telemetry frames from the recording ({DroppedFrames} so far, marked in the file)");
        }
    }

    /// <summary>Stops accepting frames; the recorder thread writes what is queued and finishes the file. Never blocks.</summary>
    public void Stop(string reason = "stopped")
    {
        lock (_lock)
        {
            if (_closing) return;
            _closing = true;
            _stopReason = reason;
            if (_state is RecorderState.Starting or RecorderState.Recording) _state = RecorderState.Stopping;
            Monitor.PulseAll(_lock);
        }
    }

    /// <summary>Waits for the recorder thread to finish the file. True when it finished in time.</summary>
    public bool WaitForExit(TimeSpan timeout) => _done.Wait(timeout);

    /// <summary>Stops and waits (bounded) until the file is finished.</summary>
    public void Dispose()
    {
        Stop();
        if (!_done.Wait(TimeSpan.FromSeconds(10)))
            Log.Warn("Recorder", "The recorder is still writing after 10 s; it finishes in the background");
    }

    // ------------------------------------------------------------------ writer thread

    private Item? Take()
    {
        lock (_lock)
        {
            while (_queue.Count == 0)
            {
                if (_closing) return null;
                Monitor.Wait(_lock, 1000);
                if (_queue.Count == 0 && !_closing) return null; // periodic checks
            }
            var item = _queue.Dequeue();
            if (item.Kind == RecordingFormat.KindFrame) _queuedFrames--;
            _queuedBytes -= item.Bytes;
            Monitor.PulseAll(_lock);
            return item;
        }
    }

    private bool QueueEmptyAndClosing()
    {
        lock (_lock) return _closing && _queue.Count == 0;
    }

    private void Run()
    {
        RecordingFileWriter? file = null;
        string endReason = "stopped";
        bool failed = false;
        try
        {
            Directory.CreateDirectory(_directory);
            _folderBytesAtStart = RecordingCatalog.FolderBytes(_directory);
            if (_folderBytesAtStart >= _limits.MaxDirectoryBytes)
            {
                StopSelf($"the recordings folder has reached its limit of {Gb(_limits.MaxDirectoryBytes)} — delete old recordings in the Hub");
                return;
            }
            if (!CheckFreeSpace()) return;

            // Two sessions started within the same second (or a reconnect) get "name (2)": never a collision
            file = _autoName ? RecordingFileWriter.CreateUnique(_firstPath) : new RecordingFileWriter(_firstPath);
            _currentPath = file.FinalPath;
            _segmentBase = System.IO.Path.GetFileNameWithoutExtension(file.FinalPath);
            lock (_lock)
                if (!_closing && _state == RecorderState.Starting) _state = RecorderState.Recording;
            Log.Info("Recorder", "Recording to " + file.FinalPath);
            var sinceCheck = Stopwatch.StartNew();

            while (true)
            {
                var item = Take();
                if (item != null)
                {
                    try
                    {
                        _limits.OnWriterItem?.Invoke();
                        file = WriteItem(file, item);
                    }
                    finally
                    {
                        if (item.Data != null) ArrayPool<byte>.Shared.Return(item.Data);
                    }
                }
                else if (QueueEmptyAndClosing())
                {
                    lock (_lock) endReason = _stopReason;
                    break;
                }

                if (_state is RecorderState.Stopped or RecorderState.Failed) // a limit was reached
                {
                    endReason = _reason;
                    break;
                }
                if (sinceCheck.Elapsed.TotalSeconds >= 2)
                {
                    sinceCheck.Restart();
                    if (!CheckFreeSpace())
                    {
                        endReason = _reason;
                        break;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            failed = true;
            endReason = "write error: " + ex.Message;
            _reason = endReason;
            _state = RecorderState.Failed;
            Log.Error("Recorder", "Recording failed and stopped", ex);
        }
        finally
        {
            List<Item> leftover;
            lock (_lock)
            {
                _writerDone = true;
                leftover = new List<Item>(_queue);
                _queue.Clear();
                _queuedFrames = 0;
                _queuedBytes = 0;
                Monitor.PulseAll(_lock);
            }
            foreach (var it in leftover)
                if (it.Data != null) ArrayPool<byte>.Shared.Return(it.Data);

            if (file != null) FinishSegment(file, endReason, failed);
            if (_state is RecorderState.Starting or RecorderState.Recording or RecorderState.Stopping)
            {
                _reason = endReason;
                _state = RecorderState.Stopped;
            }
            _done.Set();
        }
    }

    private RecordingFileWriter WriteItem(RecordingFileWriter file, Item item)
    {
        switch (item.Kind)
        {
            case RecordingFormat.KindLayout:
                file.WriteLayout(item.Layout!);
                break;
            case RecordingFormat.KindYaml:
                if (!file.WriteYaml(item.YamlVersion, item.Yaml!))
                    Log.Warn("Recorder", "SessionInfo larger than a recording may hold — not recorded");
                else if (_track.Length == 0)
                    _track = TryTrackName(item.Yaml!);
                break;
            case RecordingFormat.KindFrame:
                if (file.Frames > 0 && (file.CompressedBytes >= _limits.MaxSegmentBytes
                                        || item.Seconds - file.FirstSeconds >= _limits.MaxSegmentSeconds))
                    file = NextSegment(file);
                if (item.DroppedBefore > 0)
                {
                    file.WriteGap(item.DroppedBefore);
                    _gapsWritten += item.DroppedBefore;
                }
                file.WriteFrame(item.Tick, item.Seconds, item.Data.AsSpan(0, item.Length));
                if (double.IsNaN(_firstSeconds)) _firstSeconds = item.Seconds;
                Interlocked.Increment(ref _frames);
                Interlocked.Exchange(ref _bytesCurrent, file.CompressedBytes);
                Interlocked.Exchange(ref _durationTicks, (long)(Math.Max(0, item.Seconds - _firstSeconds) * 1e6));
                if (_folderBytesAtStart + BytesWritten >= _limits.MaxDirectoryBytes)
                    StopSelf($"the recordings folder reached its limit of {Gb(_limits.MaxDirectoryBytes)} — delete old recordings in the Hub");
                break;
        }
        return file;
    }

    private RecordingFileWriter NextSegment(RecordingFileWriter file)
    {
        var layout = file.Layout;
        string yaml = file.Yaml;
        int yamlVersion = file.YamlVersion;
        FinishSegment(file, "file size or length limit — continued in the next file", failed: false);

        int seg = _segment + 1;
        var next = RecordingFileWriter.CreateUnique(System.IO.Path.Combine(_directory, $"{_segmentBase}_{seg}{RecordingFormat.Extension}"));
        _segment = seg;
        _currentPath = next.FinalPath;
        Interlocked.Exchange(ref _bytesCurrent, 0);
        if (layout != null) next.WriteLayout(layout);
        if (yaml.Length > 0) next.WriteYaml(yamlVersion, yaml);
        Log.Info("Recorder", "Recording continues in " + next.FinalPath);
        return next;
    }

    private void FinishSegment(RecordingFileWriter file, string reason, bool failed)
    {
        try
        {
            if (file.Frames == 0)
            {
                file.Abort(); // header only: nothing worth keeping
                return;
            }
            string path = failed ? file.FinishIncomplete() : file.Finish();
            Interlocked.Add(ref _bytesFinished, file.CompressedBytes);
            Interlocked.Exchange(ref _bytesCurrent, 0);
            _currentPath = path;
            lock (_finishedFiles) _finishedFiles.Add(path);
            bool last = failed || !reason.StartsWith("file size", StringComparison.Ordinal);
            long dropped = file.GapFrames;
            if (last) dropped += Math.Max(0, DroppedFrames - _gapsWritten); // dropped after the last written frame
            try
            {
                new RecordingMeta
                {
                    FormatVersion = RecordingFormat.Version,
                    AppVersion = Updates.UpdateService.CurrentVersionString,
                    StartedUtc = file.OpenedUtc,
                    DurationSeconds = Math.Max(0, file.LastSeconds - file.FirstSeconds),
                    Frames = file.Frames,
                    DroppedFrames = dropped,
                    Segment = _segment,
                    Complete = !failed,
                    EndReason = reason,
                    Track = _track
                }.Write(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Warn("Recorder", "Recording metadata not written (the recording itself is fine): " + ex.Message);
            }
            Log.Info("Recorder", $"Recording finished ({reason}): {path}, {file.Frames} frames");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException or InvalidDataException)
        {
            // The .part file stays; it is recovered at the next start
            Log.Error("Recorder", "Finishing the recording file failed", ex);
            _reason = "the file could not be finished: " + ex.Message;
            _state = RecorderState.Failed;
        }
    }

    private bool CheckFreeSpace()
    {
        long free;
        try
        {
            free = _limits.FreeSpaceProbe != null
                ? _limits.FreeSpaceProbe(_directory)
                : new DriveInfo(System.IO.Path.GetPathRoot(System.IO.Path.GetFullPath(_directory))!).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return true; // unknown: keep recording, the write itself fails if the disk is full
        }
        _lowDisk = free < 2 * _limits.MinFreeBytes;
        if (free >= _limits.MinFreeBytes) return true;
        StopSelf($"low disk space ({Gb(free)} free, recording needs at least {Gb(_limits.MinFreeBytes)})");
        return false;
    }

    private void StopSelf(string reason)
    {
        lock (_lock)
        {
            _reason = reason;
            _state = RecorderState.Stopped;
            _closing = true;
            Monitor.PulseAll(_lock);
        }
        Log.Warn("Recorder", "Recording stopped: " + reason);
    }

    private static string Gb(long bytes) => $"{bytes / (1024.0 * 1024 * 1024):0.#} GB";

    internal static string TryTrackName(string yaml)
    {
        try
        {
            var m = TrackRegex.Match(yaml);
            if (!m.Success) return "";
            string s = m.Groups[1].Value.Trim().Trim('"', '\'');
            return s.Length > 80 ? s[..80] : s;
        }
        catch (RegexMatchTimeoutException)
        {
            return "";
        }
    }
}

/// <summary>
/// Plays an *.ahtel recording as a telemetry source (FILE PLAYBACK): real-time pacing scaled by <see cref="Speed"/>,
/// pause, looping, and the primitives the service uses to seek (<see cref="TryPeekPosition"/>,
/// <see cref="SetPlayhead"/>). Streams from disk (constant memory). Damaged files play up to the damage and stop;
/// <see cref="Problem"/> says why.
/// </summary>
public sealed class TelemetryPlaybackSource : ITelemetrySource
{
    /// <summary>A looping playback starts over no sooner than this after it opened the file (no re-open spin).</summary>
    public const double MinLoopSeconds = 1.0;
    public const double MinSpeed = 0.25, MaxSpeed = 16.0;

    private readonly string _path;
    private RecordingReader? _reader;
    private TelemetryFrame? _frame;
    private PlayClock _clock;
    private bool _hasPending;
    private double _pendingPos;
    private int _pendingTick;
    private bool _atEnd;
    private readonly Stopwatch _wall = new();
    private readonly Stopwatch _sinceOpen = new();
    private double _playheadAtWallStart;
    private bool _connected;
    private double _speed = 1.0;
    private RecordingMeta? _meta;
    private bool _metaLoaded;
    private double _scannedDuration = double.NaN;
    private CancellationTokenSource? _scanCts;

    public TelemetryPlaybackSource(string path) { _path = path; }

    public DataSourceKind Kind => DataSourceKind.Playback;
    public string Description => "FILE " + System.IO.Path.GetFileNameWithoutExtension(_path);
    public string FilePath => _path;
    public bool IsConnected => _connected;
    public int SessionInfoVersion => _reader?.YamlVersion ?? -1;
    public bool Loop { get; set; }
    public bool Paused { get; private set; }
    /// <summary>Reached the end and not looping: holds the last frame until restarted or seeked.</summary>
    public bool Ended { get; private set; }
    /// <summary>Frames delivered since the file was (re)opened.</summary>
    public long FramesRead { get; private set; }
    /// <summary>Incremented each time a looping playback starts over (consumers reset per-session state).</summary>
    public int LoopCount { get; private set; }
    /// <summary>Position of the last delivered frame, seconds since the recording's first frame.</summary>
    public double Position { get; private set; }
    /// <summary>When true, frames are returned as fast as they are read (seeking, tests, benchmarks).</summary>
    public bool Unpaced { get; set; }
    /// <summary>Frames the recorder dropped (gap records) seen so far in this pass.</summary>
    public long GapFrames { get; private set; }
    public byte FormatVersion => _reader?.FormatVersion ?? 0;
    /// <summary>Why playback ended early (damaged / unfinished file); null when it played to its end marker.</summary>
    public string? Problem { get; private set; }
    public RecordingMeta? Meta => _meta;

    /// <summary>Length of the recording (metadata, a background scan, or the end once reached); NaN while unknown.</summary>
    public double Duration
    {
        get
        {
            if (_meta is { Complete: true, DurationSeconds: > 0 }) return _meta.DurationSeconds;
            double scanned = Volatile.Read(ref _scannedDuration);
            if (!double.IsNaN(scanned)) return scanned;
            if (_meta is { DurationSeconds: > 0 }) return _meta.DurationSeconds;
            return _atEnd ? Position : double.NaN;
        }
    }

    public double Speed
    {
        get => _speed;
        set
        {
            if (!double.IsFinite(value)) return;
            Rebase();
            _speed = Math.Clamp(value, MinSpeed, MaxSpeed);
        }
    }

    public void Pause()
    {
        if (Paused) return;
        Rebase();
        Paused = true;
        _wall.Reset();
    }

    public void Resume()
    {
        if (!Paused) return;
        Paused = false;
        _wall.Restart();
    }

    /// <summary>Starts again from the first frame (keeps pause / loop / speed).</summary>
    public void Restart()
    {
        CloseReader();
        Open();
    }

    private void Rebase()
    {
        _playheadAtWallStart += _wall.Elapsed.TotalSeconds * _speed;
        if (!Paused) _wall.Restart(); else _wall.Reset();
    }

    public bool TryConnect()
    {
        if (_connected) return true;
        try
        {
            Open();
            _connected = true;
            if (!_metaLoaded)
            {
                _metaLoaded = true;
                _meta = RecordingMeta.TryRead(_path);
                if (_meta is not { Complete: true, DurationSeconds: > 0 }) StartDurationScan();
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            Log.Error("Playback", $"Cannot open recording '{_path}'", ex);
            CloseReader();
            return false;
        }
    }

    private void Open()
    {
        _reader = RecordingReader.Open(_path);
        _clock = default;
        _hasPending = false;
        _atEnd = false;
        Ended = false;
        Problem = null;
        Position = 0;
        FramesRead = 0;
        GapFrames = 0;
        _playheadAtWallStart = 0;
        if (Paused) _wall.Reset(); else _wall.Restart();
        _sinceOpen.Restart();
    }

    private void StartDurationScan()
    {
        _scanCts = new CancellationTokenSource();
        var token = _scanCts.Token;
        string path = _path;
        Task.Run(() =>
        {
            var info = RecordingCatalog.Scan(path, token);
            if (info != null && info.Frames > 0) Volatile.Write(ref _scannedDuration, info.DurationSeconds);
        }, token);
    }

    public void Disconnect()
    {
        _connected = false;
        CloseReader();
    }

    private void CloseReader()
    {
        _reader?.Dispose();
        _reader = null;
        _hasPending = false;
    }

    /// <summary>Reads records up to the next frame (kept pending). False at the end of the recording.</summary>
    private bool TryPeek()
    {
        if (_hasPending) return true;
        if (_reader == null || _atEnd) return false;
        try
        {
            while (true)
            {
                switch (_reader.Next())
                {
                    case RecordKind.Frame:
                        _pendingPos = _clock.Next(_reader.Seconds);
                        _pendingTick = _reader.Tick;
                        _hasPending = true;
                        return true;
                    case RecordKind.Gap:
                        GapFrames += _reader.GapFrames;
                        break;
                    case RecordKind.Layout:
                    case RecordKind.Yaml:
                        break;
                    case RecordKind.End:
                        _atEnd = true;
                        return false;
                    case RecordKind.Truncated:
                        _atEnd = true;
                        Problem = "the recording was not finished (no end marker) — it plays up to where it stops";
                        return false;
                }
            }
        }
        catch (InvalidDataException ex)
        {
            _atEnd = true;
            Problem = $"the file is damaged after {FramesRead} frames ({ex.Message})";
            Log.Warn("Playback", $"Recording '{_path}' is damaged after {FramesRead} frames: {ex.Message}");
            return false;
        }
        catch (IOException ex)
        {
            _atEnd = true;
            Problem = $"the file could not be read after {FramesRead} frames ({ex.Message})";
            Log.Warn("Playback", $"Recording '{_path}' could not be read after {FramesRead} frames: {ex.Message}");
            return false;
        }
    }

    /// <summary>Position of the next frame without delivering it. False at the end of the recording.</summary>
    public bool TryPeekPosition(out double position)
    {
        position = 0;
        if (!_connected || !TryPeek()) return false;
        position = _pendingPos;
        return true;
    }

    /// <summary>Pacing continues from <paramref name="position"/> (after a seek).</summary>
    public void SetPlayhead(double position)
    {
        _playheadAtWallStart = Math.Max(0, position);
        if (Paused) _wall.Reset(); else _wall.Restart();
    }

    public FrameReadResult ReadNext(int timeoutMs, out TelemetryFrame? frame) => ReadNext(timeoutMs, out frame, CancellationToken.None);

    public FrameReadResult ReadNext(int timeoutMs, out TelemetryFrame? frame, CancellationToken cancel)
    {
        frame = null;
        if (!_connected) return FrameReadResult.Disconnected;
        if (Paused || Ended)
        {
            if (!Unpaced) cancel.WaitHandle.WaitOne(Math.Clamp(timeoutMs, 1, 16));
            return FrameReadResult.NoNewData;
        }

        if (!TryPeek())
        {
            if (Loop && FramesRead > 0)
            {
                double wait = MinLoopSeconds - _sinceOpen.Elapsed.TotalSeconds;
                if (wait > 0)
                {
                    cancel.WaitHandle.WaitOne((int)Math.Clamp(Math.Ceiling(wait * 1000), 1, Math.Max(1, timeoutMs)));
                    return FrameReadResult.NoNewData;
                }
                LoopCount++;
                try { Restart(); }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
                {
                    Log.Warn("Playback", "Recording could not be reopened for the next loop: " + ex.Message);
                    Disconnect();
                    return FrameReadResult.Disconnected;
                }
                return FrameReadResult.NoNewData;
            }
            Ended = true;
            return FrameReadResult.NoNewData;
        }

        double due = _pendingPos;
        if (!Unpaced)
        {
            double playhead = _playheadAtWallStart + _wall.Elapsed.TotalSeconds * _speed;
            double waitSec = (due - playhead) / _speed;
            if (waitSec > 0)
            {
                int ms = (int)Math.Ceiling(Math.Min(waitSec * 1000, timeoutMs + 1.0));
                if (ms > timeoutMs)
                {
                    cancel.WaitHandle.WaitOne(Math.Max(1, timeoutMs));
                    return FrameReadResult.NoNewData;
                }
                if (cancel.WaitHandle.WaitOne(ms)) return FrameReadResult.NoNewData;
            }
        }

        return Deliver(out frame);
    }

    /// <summary>Delivers the next frame at once, ignoring pause and pacing (seeking). NoNewData at the end.</summary>
    public FrameReadResult ReadNextImmediate(out TelemetryFrame? frame)
    {
        frame = null;
        if (!_connected) return FrameReadResult.Disconnected;
        if (!TryPeek()) return FrameReadResult.NoNewData;
        return Deliver(out frame);
    }

    private FrameReadResult Deliver(out TelemetryFrame? frame)
    {
        frame = null;
        _hasPending = false;
        Position = _pendingPos;
        var layout = _reader!.Layout;
        if (layout == null) return FrameReadResult.NoNewData; // a frame before any layout cannot be decoded
        if (_frame == null || !ReferenceEquals(_frame.Layout, layout)) _frame = new TelemetryFrame(layout);
        int n = Math.Min(_reader.FrameLength, layout.BufferLength);
        System.Buffer.BlockCopy(_reader.FrameData, 0, _frame.Buffer, 0, n);
        if (n < layout.BufferLength) Array.Clear(_frame.Buffer, n, layout.BufferLength - n);
        _frame.Tick = _pendingTick;
        FramesRead++;
        frame = _frame;
        return FrameReadResult.NewFrame;
    }

    public string GetSessionInfoYaml() => _reader?.Yaml ?? "";

    public void Dispose()
    {
        _scanCts?.Cancel();
        Disconnect();
    }
}
