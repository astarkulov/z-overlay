using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Threading;
using ApexHUD.Core.Diagnostics;
using ApexHUD.Core.Telemetry.Sdk;

namespace ApexHUD.Core.Telemetry;

/// <summary>Counters of the live reader (worker thread only; copied into snapshot diagnostics).</summary>
public sealed class SdkReaderStats
{
    public long FramesRead;
    public long TornFrames;
    public long LayoutReloads;
    public long TickResets;
    public long HeaderRejects;
    public long WaitFailures;
    public long YamlTornReads;
    public long DroppedVars;
    /// <summary>Tick numbers skipped between two frames read (the loop was late, or iRacing advanced several ticks at once).</summary>
    public long MissedTicks;
    public string LastProblem = "";
}

/// <summary>
/// Live iRacing source: read-only access to the documented irsdk shared memory (Local\IRSDKMemMapFileName)
/// synchronised on Local\IRSDKDataValidEvent. IO only — all race logic lives in <see cref="SnapshotBuilder"/>.
///
/// Header layout (irsdk_header, 112 bytes): ver@0, status@4, tickRate@8, sessionInfoUpdate@12, sessionInfoLen@16,
/// sessionInfoOffset@20, numVars@24, varHeaderOffset@28, numBuf@32, bufLen@36, varBuf[4]@48 (tickCount, bufOffset, pad[2]).
///
/// Robustness (each point has a test in SdkReaderTests):
///  * every header field is validated against the mapping size before use — nothing is clamped into range;
///  * buffer selection and "is newer" use serial-number arithmetic, so a tick overflow does not freeze the reader
///    and a tick that goes backwards (sim restarted on the same mapping) rebases like the irsdk reference;
///  * the variable layout is compared byte-for-byte every frame, so a schema change that keeps numVars/bufLen
///    is detected and never decoded with stale offsets;
///  * a copied frame is accepted only if, after the copy, its slot still has the same tick and offset and the
///    layout is unchanged (torn-frame check);
///  * WaitForMultipleObjects results are classified; WAIT_FAILED never turns into a busy loop and a cancellation
///    token ends any wait at once;
///  * the producer is considered gone when the status bit clears or, after 2 s without a new tick, the iRacing
///    sim process is no longer running (the status bit is not cleared when the sim crashes).
///
/// Frame ownership: the returned <see cref="TelemetryFrame"/> is reused by the next ReadNext call. Consumers that
/// keep data beyond that call (e.g. a background recorder) must copy it.
/// </summary>
public sealed class IRacingSdkReader : ITelemetrySource
{
    public const string MemMapName = "Local\\IRSDKMemMapFileName";
    public const string DataValidEventName = "Local\\IRSDKDataValidEvent";

    /// <summary>No new tick for this long: ask whether the sim process still exists.</summary>
    public const double ProducerCheckAfterSeconds = 2.0;
    private const int MaxConsecutiveHeaderRejects = 10;
    private const int MaxConsecutiveWaitFailures = 3;
    private const int MaxYamlBytes = 16 * 1024 * 1024;

    private readonly Func<ISharedMemory?> _openMemory;
    private readonly Func<ISdkDataSignal?> _openSignal;
    private readonly Func<bool> _producerAlive;
    private readonly Func<double> _clock;

    private ISharedMemory? _mem;
    private ISdkDataSignal? _signal;
    private VarLayout? _layout;
    private TelemetryFrame? _frame;
    private byte[] _varHeaderBytes = Array.Empty<byte>();
    private (int NumVars, int VarHeaderOffset, int BufLen) _layoutKey;

    private bool _connected;
    private bool _haveTick;
    private int _lastTick;
    private double _lastNewDataAt;
    private double _lastProducerCheckAt;
    private int _consecutiveHeaderRejects;
    private int _consecutiveWaitFailures;
    private bool _disposed;

    public IRacingSdkReader()
        : this(() => MappedSharedMemory.TryOpen(MemMapName), () => NativeEventSignal.TryOpen(DataValidEventName), IsSimProcessRunning, null)
    {
    }

    /// <summary>Injectable constructor (tests drive the reader with <see cref="ArraySharedMemory"/> and a fake signal).</summary>
    public IRacingSdkReader(Func<ISharedMemory?> openMemory, Func<ISdkDataSignal?> openSignal, Func<bool>? producerAlive, Func<double>? clock)
    {
        _openMemory = openMemory;
        _openSignal = openSignal;
        _producerAlive = producerAlive ?? (() => true);
        if (clock == null)
        {
            var sw = Stopwatch.StartNew();
            clock = () => sw.Elapsed.TotalSeconds;
        }
        _clock = clock;
    }

    public DataSourceKind Kind => DataSourceKind.Live;
    public string Description => "iRacing";
    public bool IsConnected => _connected;
    public int SessionInfoVersion { get; private set; } = -1;
    public SdkReaderStats Stats { get; } = new();
    /// <summary>Human-readable reason of the last disconnect / failed connect (diagnostics).</summary>
    public string Status { get; private set; } = "Not connected";
    /// <summary>irsdk tickRate of the connected sim (Hz), 0 when unknown.</summary>
    public int TickRate { get; private set; }

    public bool TryConnect() => TryConnect(CancellationToken.None);

    public bool TryConnect(CancellationToken cancel)
    {
        if (_disposed) return false;
        if (_connected) return true;
        if (cancel.IsCancellationRequested) return false;

        ISharedMemory? mem = null;
        try
        {
            mem = _openMemory();
            if (mem == null)
            {
                Status = "iRacing is not running";
                return false;
            }
            if (!SdkHeader.TryRead(mem, out var h, out string? error))
            {
                Stats.HeaderRejects++;
                NoteProblem("Rejected irsdk header: " + error);
                mem.Dispose();
                return false;
            }
            if (!h.IsConnected)
            {
                Status = "Shared memory present, sim not connected";
                mem.Dispose();
                return false;
            }

            _mem = mem;
            _signal = _openSignal(); // null: polling fallback (still cancellable, never a spin)
            LoadLayout(h);
            // Baseline = the tick present at connect time. A frame is only published once the tick moves,
            // so a section left behind by a crashed sim is never shown as live data.
            _lastTick = h.Tick(h.LatestIndex());
            _haveTick = true;
            SessionInfoVersion = -1;
            TickRate = h.TickRate;
            _lastNewDataAt = _clock();
            _lastProducerCheckAt = _lastNewDataAt;
            _consecutiveHeaderRejects = 0;
            _consecutiveWaitFailures = 0;
            _connected = true;
            Status = "Connected";
            Log.Info("SDK", $"Connected to iRacing shared memory ({_layout!.Vars.Count} vars, buffer {_layout.BufferLength} B, {h.NumBuf} buffers, {h.TickRate} Hz)");
            return true;
        }
        catch (Exception ex)
        {
            NoteProblem("Connect failed: " + ex.Message);
            if (_mem == null) mem?.Dispose();
            Disconnect();
            return false;
        }
    }

    public void Disconnect() => Disconnect(null);

    private void Disconnect(string? reason)
    {
        if (_connected) Log.Info("SDK", "Disconnected from iRacing shared memory" + (reason != null ? ": " + reason : ""));
        if (reason != null) Status = reason;
        _connected = false;
        _layout = null;
        _frame = null;
        _varHeaderBytes = Array.Empty<byte>();
        _haveTick = false;
        SessionInfoVersion = -1;
        TickRate = 0;

        var signal = _signal;
        _signal = null;
        try { signal?.Dispose(); }
        catch (Exception ex) { Log.Warn("SDK", "Closing the data event failed: " + ex.Message); }
        var mem = _mem;
        _mem = null;
        try { mem?.Dispose(); }
        catch (Exception ex) { Log.Warn("SDK", "Closing the mapping failed: " + ex.Message); }
    }

    public FrameReadResult ReadNext(int timeoutMs, out TelemetryFrame? frame) => ReadNext(timeoutMs, out frame, CancellationToken.None);

    public FrameReadResult ReadNext(int timeoutMs, out TelemetryFrame? frame, CancellationToken cancel)
    {
        frame = null;
        if (!_connected || _mem == null) return FrameReadResult.Disconnected;

        // irsdk reference (irsdk_waitForDataReady): look before sleeping, then wait, then look again
        var r = TryReadFrame(out frame);
        if (r != FrameReadResult.NoNewData) return r;

        WaitForData(timeoutMs, cancel);
        if (cancel.IsCancellationRequested || !_connected) return _connected ? FrameReadResult.NoNewData : FrameReadResult.Disconnected;

        r = TryReadFrame(out frame);
        if (r == FrameReadResult.NoNewData) r = CheckProducer();
        return r;
    }

    private void WaitForData(int timeoutMs, CancellationToken cancel)
    {
        int timeout = Math.Max(1, timeoutMs);
        if (_signal == null)
        {
            // No data event: poll at ~60 Hz instead of spinning a core
            cancel.WaitHandle.WaitOne(Math.Min(timeout, 16));
            return;
        }

        var w = _signal.Wait(timeout, cancel);
        if (w != SignalWaitResult.Failed)
        {
            _consecutiveWaitFailures = 0;
            return;
        }

        Stats.WaitFailures++;
        NoteProblem($"Waiting on the irsdk data event failed (Win32 error {_signal.LastError})");
        if (++_consecutiveWaitFailures >= MaxConsecutiveWaitFailures)
        {
            // The handle is unusable: reopen it (falls back to polling when it cannot be opened)
            try { _signal.Dispose(); } catch (Exception ex) { Log.Warn("SDK", "Closing the data event failed: " + ex.Message); }
            _signal = null;
            try { _signal = _openSignal(); } catch (Exception ex) { Log.Warn("SDK", "Reopening the data event failed: " + ex.Message); }
            _consecutiveWaitFailures = 0;
        }
        // A failed wait returns immediately: sleep the poll interval so a broken handle cannot spin a core
        cancel.WaitHandle.WaitOne(Math.Min(timeout, 16));
    }

    private FrameReadResult TryReadFrame(out TelemetryFrame? frame)
    {
        frame = null;
        var mem = _mem!;
        try
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                if (!SdkHeader.TryRead(mem, out var h, out string? error))
                {
                    Stats.HeaderRejects++;
                    NoteProblem("Rejected irsdk header: " + error);
                    if (++_consecutiveHeaderRejects >= MaxConsecutiveHeaderRejects)
                    {
                        Disconnect("irsdk header stayed invalid: " + error);
                        return FrameReadResult.Disconnected;
                    }
                    return FrameReadResult.NoNewData;
                }
                _consecutiveHeaderRejects = 0;

                if (!h.IsConnected)
                {
                    Disconnect("iRacing reported disconnected (status bit cleared)");
                    return FrameReadResult.Disconnected;
                }

                SessionInfoVersion = h.SessionInfoUpdate;
                TickRate = h.TickRate;

                if (!LayoutMatches(mem, h))
                {
                    Stats.LayoutReloads++;
                    Log.Info("SDK", $"Variable layout changed (numVars {h.NumVars}, bufLen {h.BufLen}) — reloading");
                    LoadLayout(h);
                }

                int slot = h.LatestIndex();
                int tick = h.Tick(slot);
                if (!_haveTick)
                {
                    _lastTick = tick;
                    _haveTick = true;
                    return FrameReadResult.NoNewData;
                }

                int diff = unchecked(tick - _lastTick);
                if (diff == 0) return FrameReadResult.NoNewData;
                if (diff < 0)
                {
                    // Tick went backwards: the sim restarted on this mapping. Rebase like irsdk_getNewData;
                    // the next tick is published.
                    Stats.TickResets++;
                    Log.Info("SDK", $"irsdk tick went backwards ({_lastTick} -> {tick}) — rebasing");
                    _lastTick = tick;
                    return FrameReadResult.NoNewData;
                }

                int bufOffset = h.BufOffset(slot);
                var target = _frame!;
                mem.Read(bufOffset, target.Buffer.AsSpan(0, h.BufLen));

                // Torn-frame check: after the copy the slot must still hold the same tick at the same place and
                // the header + variable layout must be unchanged
                if (SdkHeader.TryRead(mem, out var after, out _) && after.IsConnected
                    && after.NumBuf == h.NumBuf && after.BufLen == h.BufLen
                    && after.NumVars == h.NumVars && after.VarHeaderOffset == h.VarHeaderOffset
                    && after.Tick(slot) == tick && after.BufOffset(slot) == bufOffset
                    && mem.ContentEquals(h.VarHeaderOffset, _varHeaderBytes))
                {
                    if (diff > 1) Stats.MissedTicks += diff - 1;
                    _lastTick = tick;
                    _lastNewDataAt = _clock();
                    target.Tick = tick;
                    Stats.FramesRead++;
                    frame = target;
                    return FrameReadResult.NewFrame;
                }
                Stats.TornFrames++;
            }
            return FrameReadResult.NoNewData; // overwritten twice while copying: skip, the next tick will come
        }
        catch (SdkMemoryException ex)
        {
            Stats.HeaderRejects++;
            NoteProblem(ex.Message);
            if (++_consecutiveHeaderRejects >= MaxConsecutiveHeaderRejects)
            {
                Disconnect("Shared memory reads kept leaving the mapping");
                return FrameReadResult.Disconnected;
            }
            return FrameReadResult.NoNewData;
        }
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException or UnauthorizedAccessException)
        {
            Disconnect("Shared memory read failed: " + ex.Message);
            return FrameReadResult.Disconnected;
        }
    }

    /// <summary>No new tick: after a while, verify that the producer still exists.</summary>
    private FrameReadResult CheckProducer()
    {
        double now = _clock();
        if (now - _lastNewDataAt < ProducerCheckAfterSeconds || now - _lastProducerCheckAt < ProducerCheckAfterSeconds)
            return FrameReadResult.NoNewData;
        _lastProducerCheckAt = now;
        bool alive;
        try { alive = _producerAlive(); }
        catch (Exception ex)
        {
            NoteProblem("Producer check failed: " + ex.Message);
            return FrameReadResult.NoNewData; // unknown: stay connected, the snapshot is marked stale
        }
        if (alive) return FrameReadResult.NoNewData; // paused / loading / hung: stale, not gone
        Disconnect($"No new telemetry for {now - _lastNewDataAt:0.0} s and the iRacing sim process is gone");
        return FrameReadResult.Disconnected;
    }

    private bool LayoutMatches(ISharedMemory mem, in SdkHeader h)
    {
        if (_layout == null) return false;
        if (_layoutKey != (h.NumVars, h.VarHeaderOffset, h.BufLen)) return false;
        return mem.ContentEquals(h.VarHeaderOffset, _varHeaderBytes);
    }

    private void LoadLayout(in SdkHeader h)
    {
        var mem = _mem!;
        int total = checked(h.NumVars * SdkHeader.VarHeaderSize);
        var raw = new byte[total];
        mem.Read(h.VarHeaderOffset, raw);

        var vars = new Dictionary<string, VarHeader>(h.NumVars, StringComparer.Ordinal);
        int dropped = 0;
        for (int i = 0; i < h.NumVars; i++)
        {
            var entry = raw.AsSpan(i * SdkHeader.VarHeaderSize, SdkHeader.VarHeaderSize);
            if (TryParseVarHeader(entry, h.BufLen, out string name, out var header) && vars.TryAdd(name, header)) continue;
            dropped++;
        }
        if (dropped > 0)
        {
            Stats.DroppedVars += dropped;
            Log.Warn("SDK", $"{dropped} of {h.NumVars} variable headers were invalid or duplicated and are ignored");
        }

        _varHeaderBytes = raw;
        _layoutKey = (h.NumVars, h.VarHeaderOffset, h.BufLen);
        _layout = new VarLayout(vars, h.BufLen);
        _frame = new TelemetryFrame(_layout); // a new frame object: a consumer still holding the old one keeps a consistent pair
    }

    /// <summary>irsdk_varHeader: type@0, offset@4, count@8, countAsTime@12, name[32]@16, desc[64]@48, unit[32]@112.</summary>
    internal static bool TryParseVarHeader(ReadOnlySpan<byte> entry, int bufLen, out string name, out VarHeader header)
    {
        name = "";
        header = default;
        int type = BinaryPrimitives.ReadInt32LittleEndian(entry);
        int offset = BinaryPrimitives.ReadInt32LittleEndian(entry[4..]);
        int count = BinaryPrimitives.ReadInt32LittleEndian(entry[8..]);
        if (type is < 0 or > 5 || offset < 0 || count < 1) return false;
        long size = (long)VarHeader.SizeOf((IrVarType)type) * count;
        if (offset + size > bufLen) return false;

        var nameBytes = entry.Slice(16, 32);
        int len = nameBytes.IndexOf((byte)0);
        if (len < 0) len = 32;
        if (len == 0) return false;
        foreach (byte b in nameBytes[..len])
            if (b is < 0x21 or > 0x7E) return false; // irsdk names are printable ASCII without spaces
        name = Encoding.ASCII.GetString(nameBytes[..len]);
        header = new VarHeader((IrVarType)type, offset, count);
        return true;
    }

    public string GetSessionInfoYaml()
    {
        if (!_connected || _mem == null) return "";
        int expected = SessionInfoVersion;
        byte[]? rented = null;
        try
        {
            if (!SdkHeader.TryRead(_mem, out var h, out _)) return "";
            // The version moved since the last frame: return nothing; the caller asks again with the new version,
            // so a YAML is never attributed to the wrong SessionInfoUpdate
            if (h.SessionInfoUpdate != expected) return "";
            int len = h.SessionInfoLen;
            if (len <= 0) return "";
            if (len > MaxYamlBytes)
            {
                NoteProblem($"SessionInfo length {len} B exceeds the {MaxYamlBytes} B limit");
                return "";
            }
            rented = ArrayPool<byte>.Shared.Rent(len);
            _mem.Read(h.SessionInfoOffset, rented.AsSpan(0, len));
            // iRacing rewrote SessionInfo while we copied it: a torn but parseable YAML must never be cached
            if (_mem.ReadInt32(SdkHeader.OffSessionInfoUpdate) != expected)
            {
                Stats.YamlTornReads++;
                return "";
            }
            int nul = rented.AsSpan(0, len).IndexOf((byte)0);
            return SdkText.DecodeSessionInfo(rented.AsSpan(0, nul >= 0 ? nul : len));
        }
        catch (Exception ex) when (ex is SdkMemoryException or ObjectDisposedException or InvalidOperationException)
        {
            NoteProblem("SessionInfo read failed: " + ex.Message);
            return "";
        }
        finally
        {
            if (rented != null) ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private string _lastLoggedProblem = "";
    private double _lastProblemLogAt = double.NegativeInfinity;

    private void NoteProblem(string problem)
    {
        Stats.LastProblem = problem;
        Status = problem;
        double now = _clock();
        // Rate-limited: a persistent fault logs once per 10 s, a new kind of fault immediately
        if (problem != _lastLoggedProblem || now - _lastProblemLogAt >= 10.0)
        {
            _lastLoggedProblem = problem;
            _lastProblemLogAt = now;
            Log.Warn("SDK", problem);
        }
    }

    /// <summary>True when an iRacing sim process (iRacingSim64DX11 etc.) runs. Only called while telemetry is stale.</summary>
    public static bool IsSimProcessRunning()
    {
        Process[] procs = Process.GetProcesses();
        try
        {
            foreach (var p in procs)
            {
                try
                {
                    if (p.ProcessName.StartsWith("iRacingSim", StringComparison.OrdinalIgnoreCase)) return true;
                }
                catch (InvalidOperationException) { } // exited while enumerating
            }
            return false;
        }
        finally
        {
            foreach (var p in procs) p.Dispose();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Disconnect();
    }
}

/// <summary>Validated copy of irsdk_header. <see cref="TryRead"/> never returns values outside the mapping.</summary>
public readonly struct SdkHeader
{
    public const int Size = 112;
    public const int VarHeaderSize = 144;
    public const int MaxBufs = 4;
    public const int SupportedVersion = 2;
    public const int MaxVars = 8192;
    public const int MaxBufLen = 4 * 1024 * 1024;
    public const int OffSessionInfoUpdate = 12;
    public const int OffBufLen = 36;
    public static int VarBufPos(int i) => 48 + i * 16;

    public readonly int Version, Status, TickRate, SessionInfoUpdate, SessionInfoLen, SessionInfoOffset;
    public readonly int NumVars, VarHeaderOffset, NumBuf, BufLen;
    private readonly int _t0, _t1, _t2, _t3, _o0, _o1, _o2, _o3;

    private SdkHeader(ReadOnlySpan<byte> b)
    {
        Version = I(b, 0); Status = I(b, 4); TickRate = I(b, 8); SessionInfoUpdate = I(b, 12);
        SessionInfoLen = I(b, 16); SessionInfoOffset = I(b, 20); NumVars = I(b, 24); VarHeaderOffset = I(b, 28);
        NumBuf = I(b, 32); BufLen = I(b, 36);
        _t0 = I(b, 48); _o0 = I(b, 52); _t1 = I(b, 64); _o1 = I(b, 68);
        _t2 = I(b, 80); _o2 = I(b, 84); _t3 = I(b, 96); _o3 = I(b, 100);
    }

    private static int I(ReadOnlySpan<byte> b, int at) => BinaryPrimitives.ReadInt32LittleEndian(b[at..]);

    public bool IsConnected => (Status & 1) != 0;
    public int Tick(int i) => i switch { 0 => _t0, 1 => _t1, 2 => _t2, _ => _t3 };
    public int BufOffset(int i) => i switch { 0 => _o0, 1 => _o1, 2 => _o2, _ => _o3 };

    /// <summary>Index of the newest buffer, compared in serial-number arithmetic (survives int overflow).</summary>
    public int LatestIndex()
    {
        int best = 0;
        for (int i = 1; i < NumBuf; i++)
            if (unchecked(Tick(i) - Tick(best)) > 0) best = i;
        return best;
    }

    public static bool TryRead(ISharedMemory mem, out SdkHeader header, out string? error)
    {
        header = default;
        if (mem.Capacity < Size)
        {
            error = $"mapping is {mem.Capacity} B, smaller than the {Size} B header";
            return false;
        }
        Span<byte> raw = stackalloc byte[Size];
        mem.Read(0, raw);
        var h = new SdkHeader(raw);
        error = h.Validate(mem.Capacity);
        if (error != null) return false;
        header = h;
        return true;
    }

    /// <summary>Null when every field is consistent with a mapping of <paramref name="capacity"/> bytes.</summary>
    public string? Validate(long capacity)
    {
        if (Version != SupportedVersion) return $"unsupported irsdk version {Version} (expected {SupportedVersion})";
        if (TickRate is < 1 or > 10_000) return $"tickRate {TickRate} out of range";
        if (NumBuf is < 1 or > MaxBufs) return $"numBuf {NumBuf} out of range 1..{MaxBufs}";
        if (BufLen is < 1 or > MaxBufLen) return $"bufLen {BufLen} out of range";
        if (NumVars is < 1 or > MaxVars) return $"numVars {NumVars} out of range";
        if (!Fits(VarHeaderOffset, (long)NumVars * VarHeaderSize, capacity)) return $"variable headers [{VarHeaderOffset}, +{(long)NumVars * VarHeaderSize}) outside the mapping";
        if (SessionInfoLen < 0 || (SessionInfoLen > 0 && !Fits(SessionInfoOffset, SessionInfoLen, capacity)))
            return $"session info [{SessionInfoOffset}, +{SessionInfoLen}) outside the mapping";
        for (int i = 0; i < NumBuf; i++)
            if (!Fits(BufOffset(i), BufLen, capacity)) return $"buffer {i} [{BufOffset(i)}, +{BufLen}) outside the mapping";
        return null;
    }

    /// <summary>Region starts after the header and ends inside the mapping (64-bit arithmetic, no overflow).</summary>
    private static bool Fits(int offset, long length, long capacity) => offset >= Size && length >= 0 && offset + length <= capacity;
}

/// <summary>Text encodings used by irsdk data.</summary>
public static class SdkText
{
    /// <summary>
    /// SessionInfo YAML is single-byte text. Bytes 0x80–0x9F occur in real files (e.g. accented driver names
    /// written as Windows-1252), so Windows-1252 is used; Latin-1 would turn them into control characters.
    /// </summary>
    public static readonly Encoding SessionInfoEncoding = CreateSessionInfoEncoding();

    private static Encoding CreateSessionInfoEncoding()
    {
        try
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            return Encoding.GetEncoding(1252);
        }
        catch (Exception)
        {
            return Encoding.Latin1;
        }
    }

    public static string DecodeSessionInfo(ReadOnlySpan<byte> bytes) => SessionInfoEncoding.GetString(bytes);
}
