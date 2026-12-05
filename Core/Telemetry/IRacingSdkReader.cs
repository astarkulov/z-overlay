using System;
using System.Collections.Generic;
using System.IO.MemoryMappedFiles;
using System.Text;
using ApexHUD.Core.Diagnostics;
using ApexHUD.Core.Native;
using ApexHUD.Core.Telemetry.Sdk;

namespace ApexHUD.Core.Telemetry;

/// <summary>
/// Live iRacing source: read-only access to the documented irsdk shared memory (Local\IRSDKMemMapFileName)
/// synchronised on Local\IRSDKDataValidEvent. IO only — all race logic lives in <see cref="SnapshotBuilder"/>.
///
/// Header layout (irsdk_header): ver@0, status@4, tickRate@8, sessionInfoUpdate@12, sessionInfoLen@16,
/// sessionInfoOffset@20, numVars@24, varHeaderOffset@28, numBuf@32, bufLen@36, varBuf[4]@48 (tickCount, bufOffset, pad[2]).
/// </summary>
public sealed class IRacingSdkReader : ITelemetrySource
{
    private const string MemMapName = "Local\\IRSDKMemMapFileName";
    private const string DataValidEventName = "Local\\IRSDKDataValidEvent";
    private const int StatusConnected = 1;

    private MemoryMappedFile? _mmf;
    private MemoryMappedViewAccessor? _view;
    private IntPtr _dataEvent = IntPtr.Zero;
    private int _rawNumVars; // numVars from the header (the layout drops unusable entries, so its Count may differ)

    private VarLayout? _layout;
    private TelemetryFrame? _frame;
    private int _lastTick = int.MinValue;
    private bool _connected;

    public DataSourceKind Kind => DataSourceKind.Live;
    public string Description => "iRacing";
    public bool IsConnected => _connected;
    public int SessionInfoVersion { get; private set; } = -1;

    public bool TryConnect()
    {
        if (_connected) return true;

        try
        {
            _mmf = MemoryMappedFile.OpenExisting(MemMapName, MemoryMappedFileRights.Read);
            _view = _mmf.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
            _dataEvent = Win32.OpenEvent(Win32.SYNCHRONIZE, false, DataValidEventName);

            int status = _view.ReadInt32(4);
            if ((status & StatusConnected) == 0)
            {
                Disconnect();
                return false;
            }

            _layout = LoadVarHeaders(_view);
            _rawNumVars = _view.ReadInt32(24);
            _frame = new TelemetryFrame(_layout);
            // Baseline = the tick present at connect time. A frame is only published once the tick moves,
            // so a stale section left behind by a crashed sim is never shown as live data.
            _lastTick = ReadLatestTick(_view, out _, out _);
            SessionInfoVersion = -1;
            _connected = true;
            Log.Info("SDK", $"Connected to iRacing shared memory ({_layout.Vars.Count} vars, buffer {_layout.BufferLength} B)");
            return true;
        }
        catch (System.IO.FileNotFoundException)
        {
            // Normal: iRacing is not running
            Disconnect();
            return false;
        }
        catch (Exception ex)
        {
            Log.Warn("SDK", "Connect failed: " + ex.Message);
            Disconnect();
            return false;
        }
    }

    public void Disconnect()
    {
        if (_connected) Log.Info("SDK", "Disconnected from iRacing shared memory");
        _connected = false;
        _layout = null;
        _frame = null;
        _lastTick = int.MinValue;
        SessionInfoVersion = -1;

        if (_dataEvent != IntPtr.Zero)
        {
            Win32.CloseHandle(_dataEvent);
            _dataEvent = IntPtr.Zero;
        }
        _view?.Dispose();
        _view = null;
        _mmf?.Dispose();
        _mmf = null;
    }

    public FrameReadResult ReadNext(int timeoutMs, out TelemetryFrame? frame)
    {
        frame = null;
        if (!_connected || _view == null || _layout == null || _frame == null) return FrameReadResult.Disconnected;

        if (_dataEvent != IntPtr.Zero)
            Win32.WaitForSingleObject(_dataEvent, (uint)Math.Max(1, timeoutMs));
        else
            System.Threading.Thread.Sleep(Math.Clamp(timeoutMs, 1, 16)); // no data event: poll at ~60 Hz instead of spinning a core

        try
        {
            int status = _view.ReadInt32(4);
            if ((status & StatusConnected) == 0)
            {
                Disconnect();
                return FrameReadResult.Disconnected;
            }

            SessionInfoVersion = _view.ReadInt32(12);

            int bufLen = _view.ReadInt32(36);
            if (bufLen != _layout.BufferLength || _view.ReadInt32(24) != _rawNumVars)
            {
                // Variable set changed (rare: sim restarted session with another car set) — reload headers
                _layout = LoadVarHeaders(_view);
                _rawNumVars = _view.ReadInt32(24);
                _frame = new TelemetryFrame(_layout);
            }

            // Copy the newest buffer, then re-check its tick (irsdk reference): if iRacing rewrote it while
            // we were copying, the frame is torn — retry up to twice.
            for (int attempt = 0; attempt < 3; attempt++)
            {
                int tick = ReadLatestTick(_view, out int offset, out int entryPos);
                if (offset <= 0) return FrameReadResult.NoNewData;
                if (tick == _lastTick) return FrameReadResult.NoNewData;

                _view.ReadArray(offset, _frame.Buffer, 0, _layout.BufferLength);
                if (_view.ReadInt32(entryPos) != tick) continue;

                _lastTick = tick;
                _frame.Tick = tick;
                frame = _frame;
                return FrameReadResult.NewFrame;
            }
            return FrameReadResult.NoNewData;
        }
        catch (Exception ex)
        {
            Log.Warn("SDK", "Shared memory read failed: " + ex.Message);
            Disconnect();
            return FrameReadResult.Disconnected;
        }
    }

    public string GetSessionInfoYaml()
    {
        if (_view == null) return "";
        try
        {
            int versionBefore = _view.ReadInt32(12);
            int yamlLen = _view.ReadInt32(16);
            int yamlOffset = _view.ReadInt32(20);
            if (yamlLen <= 0 || yamlLen > 8_000_000 || yamlOffset <= 0) return "";
            byte[] yamlBytes = new byte[yamlLen];
            _view.ReadArray(yamlOffset, yamlBytes, 0, yamlLen);
            // iRacing rewrote SessionInfo while we copied it: return nothing, the caller keeps the previous
            // metadata and retries on the next frame (a torn but parseable YAML must never be cached)
            if (_view.ReadInt32(12) != versionBefore) return "";
            int nul = Array.IndexOf(yamlBytes, (byte)0);
            // irsdk session string is ISO-8859-1
            return Encoding.Latin1.GetString(yamlBytes, 0, nul >= 0 ? nul : yamlLen);
        }
        catch (Exception ex)
        {
            Log.Warn("SDK", "SessionInfo read failed: " + ex.Message);
            return "";
        }
    }

    private static int ReadLatestTick(MemoryMappedViewAccessor view, out int offset, out int entryPos)
    {
        int numBuf = Math.Clamp(view.ReadInt32(32), 1, 4);
        int latestTick = int.MinValue;
        offset = -1;
        entryPos = -1;
        for (int i = 0; i < numBuf; i++)
        {
            int pos = 48 + i * 16;
            int tick = view.ReadInt32(pos);
            int off = view.ReadInt32(pos + 4);
            if (tick > latestTick && off > 0)
            {
                latestTick = tick;
                offset = off;
                entryPos = pos;
            }
        }
        return latestTick;
    }

    private static VarLayout LoadVarHeaders(MemoryMappedViewAccessor view)
    {
        var vars = new Dictionary<string, VarHeader>(StringComparer.Ordinal);
        int numVars = view.ReadInt32(24);
        int varHeaderOffset = view.ReadInt32(28);
        int bufLen = view.ReadInt32(36);
        if (numVars < 0 || numVars > 10_000 || bufLen <= 0 || bufLen > 4_000_000)
            throw new InvalidOperationException($"Implausible irsdk header (numVars={numVars}, bufLen={bufLen})");

        byte[] nameBuf = new byte[32];
        // irsdk_varHeader: type@0, offset@4, count@8, countAsTime@12, name[32]@16, desc[64]@48, unit[32]@112 = 144 bytes
        for (int i = 0; i < numVars; i++)
        {
            int pos = varHeaderOffset + i * 144;
            int type = view.ReadInt32(pos);
            int offset = view.ReadInt32(pos + 4);
            int count = view.ReadInt32(pos + 8);
            view.ReadArray(pos + 16, nameBuf, 0, 32);
            int nul = Array.IndexOf(nameBuf, (byte)0);
            string name = Encoding.ASCII.GetString(nameBuf, 0, nul >= 0 ? nul : 32);
            if (!string.IsNullOrEmpty(name) && type is >= 0 and <= 5 && offset >= 0 && count > 0)
                vars[name] = new VarHeader((IrVarType)type, offset, count);
        }
        return new VarLayout(vars, bufLen);
    }

    public void Dispose() => Disconnect();
}
