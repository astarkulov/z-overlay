using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text;
using ApexHUD.Core.Telemetry.Sdk;

namespace ApexHUD.Core.Telemetry.Replay;

/// <summary>
/// ApexHUD telemetry recording format (*.ahtel), gzip-compressed binary:
///   "AHTEL" + byte version(1)
///   records: byte kind + payload
///     1 = layout : int bufferLength, int count, count × (string name, byte type, int offset, int count)
///     2 = yaml   : int sessionInfoVersion, string yaml
///     3 = frame  : int tick, double secondsSinceStart, int length, bytes
///   0xFF = end marker (optional; truncated files are read up to the last complete record)
/// Raw irsdk buffers are stored unmodified so a recording replays through the exact live pipeline.
/// </summary>
internal static class RecordingFormat
{
    public const string Magic = "AHTEL";
    public const byte Version = 1;
    public const byte KindLayout = 1, KindYaml = 2, KindFrame = 3, KindEnd = 0xFF;
    // Hard limits so a corrupt or hostile file cannot make the reader allocate gigabytes.
    // A real irsdk buffer is ~10-60 KB with a few hundred variables; YAML is well under 1 MB.
    public const int MaxBufferLength = 4 * 1024 * 1024;
    public const int MaxVars = 8192;
    public const int MaxYamlChars = 8 * 1024 * 1024;
}

public sealed class TelemetryRecorder : IDisposable
{
    private readonly FileStream _file;
    private readonly GZipStream _gz;
    private readonly BinaryWriter _w;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private VarLayout? _layout;
    private int _yamlVersion = int.MinValue;

    public string Path { get; }
    public long FramesWritten { get; private set; }

    private TelemetryRecorder(string path)
    {
        Path = path;
        _file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        _gz = new GZipStream(_file, CompressionLevel.Fastest);
        _w = new BinaryWriter(_gz, Encoding.UTF8);
        _w.Write(Encoding.ASCII.GetBytes(RecordingFormat.Magic));
        _w.Write(RecordingFormat.Version);
    }

    public static string DefaultDirectory =>
        System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ApexHUD", "recordings");

    public static TelemetryRecorder Create(string directory)
    {
        Directory.CreateDirectory(directory);
        string name = $"session-{DateTime.Now:yyyyMMdd-HHmmss}.ahtel";
        return new TelemetryRecorder(System.IO.Path.Combine(directory, name));
    }

    public static TelemetryRecorder CreateAt(string path)
    {
        string? dir = System.IO.Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        if (File.Exists(path)) File.Delete(path);
        return new TelemetryRecorder(path);
    }

    public void Write(TelemetryFrame frame, int sessionInfoVersion, Func<string> getYaml, double? secondsOverride = null)
    {
        if (!ReferenceEquals(frame.Layout, _layout))
        {
            _layout = frame.Layout;
            _w.Write(RecordingFormat.KindLayout);
            _w.Write(_layout.BufferLength);
            _w.Write(_layout.Vars.Count);
            foreach (var kv in _layout.Vars)
            {
                _w.Write(kv.Key);
                _w.Write((byte)kv.Value.Type);
                _w.Write(kv.Value.Offset);
                _w.Write(kv.Value.Count);
            }
        }

        if (sessionInfoVersion != _yamlVersion)
        {
            string yaml = getYaml();
            if (!string.IsNullOrEmpty(yaml))
            {
                _yamlVersion = sessionInfoVersion;
                _w.Write(RecordingFormat.KindYaml);
                _w.Write(sessionInfoVersion);
                _w.Write(yaml);
            }
        }

        _w.Write(RecordingFormat.KindFrame);
        _w.Write(frame.Tick);
        _w.Write(secondsOverride ?? _clock.Elapsed.TotalSeconds);
        _w.Write(frame.Buffer.Length);
        _w.Write(frame.Buffer);
        FramesWritten++;
    }

    public void Dispose()
    {
        try
        {
            _w.Write(RecordingFormat.KindEnd);
            _w.Flush();
        }
        finally
        {
            _w.Dispose();
            _gz.Dispose();
            _file.Dispose();
        }
    }
}

/// <summary>
/// Plays an *.ahtel recording as a telemetry source: real-time pacing scaled by <see cref="Speed"/>,
/// pause, restart and optional looping. Streams from disk (constant memory).
/// </summary>
public sealed class TelemetryPlaybackSource : ITelemetrySource
{
    private readonly string _path;
    private FileStream? _file;
    private BinaryReader? _r;
    private VarLayout? _layout;
    private string _yaml = "";
    private readonly Stopwatch _wall = new();
    private double _playheadAtWallStart;
    private double _firstFrameSeconds = double.NaN;
    private (int Tick, double Seconds, byte[] Data)? _pending;
    private bool _connected;
    private double _speed = 1.0;

    public TelemetryPlaybackSource(string path) { _path = path; }

    public DataSourceKind Kind => DataSourceKind.Playback;
    public string Description => "REPLAY " + System.IO.Path.GetFileNameWithoutExtension(_path);
    public bool IsConnected => _connected;
    public int SessionInfoVersion { get; private set; } = -1;
    public bool Loop { get; set; }
    public bool Paused { get; private set; }
    public long FramesRead { get; private set; }
    /// <summary>Incremented each time a looping playback starts over (consumers reset per-session state).</summary>
    public int LoopCount { get; private set; }
    /// <summary>Seconds of recording elapsed since its first frame.</summary>
    public double Position { get; private set; }
    /// <summary>When true, frames are returned as fast as they are read (tests, benchmarks).</summary>
    public bool Unpaced { get; set; }

    public double Speed
    {
        get => _speed;
        set
        {
            Rebase();
            _speed = Math.Clamp(value, 0.1, 16.0);
        }
    }

    public void Pause() { if (!Paused) { Rebase(); Paused = true; _wall.Stop(); } }
    public void Resume() { if (Paused) { Paused = false; _wall.Restart(); } }
    public void Restart() { Disconnect(); TryConnect(); }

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
            _file = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var gz = new GZipStream(_file, CompressionMode.Decompress);
            _r = new BinaryReader(gz, Encoding.UTF8);
            string magic = Encoding.ASCII.GetString(_r.ReadBytes(5));
            byte ver = _r.ReadByte();
            if (magic != RecordingFormat.Magic || ver != RecordingFormat.Version)
                throw new InvalidDataException($"Not an ApexHUD recording (magic '{magic}', version {ver})");
            _layout = null;
            _yaml = "";
            SessionInfoVersion = -1;
            _pending = null;
            _firstFrameSeconds = double.NaN;
            _playheadAtWallStart = 0;
            Position = 0;
            FramesRead = 0;
            _wall.Restart();
            _connected = true;
            return true;
        }
        catch (Exception ex)
        {
            Diagnostics.Log.Error("Playback", $"Cannot open recording '{_path}'", ex);
            Disconnect();
            return false;
        }
    }

    public void Disconnect()
    {
        _connected = false;
        _r?.Dispose();
        _r = null;
        _file?.Dispose();
        _file = null;
    }

    /// <summary>Reads records until the next frame. Returns null at end of file.</summary>
    private (int Tick, double Seconds, byte[] Data)? ReadFrameRecord()
    {
        if (_r == null) return null;
        try
        {
            while (true)
            {
                byte kind = _r.ReadByte();
                switch (kind)
                {
                    case RecordingFormat.KindLayout:
                    {
                        int bufLen = _r.ReadInt32();
                        int count = _r.ReadInt32();
                        if (bufLen <= 0 || bufLen > RecordingFormat.MaxBufferLength || count < 0 || count > RecordingFormat.MaxVars)
                            throw new InvalidDataException($"Invalid layout record (bufLen {bufLen}, vars {count})");
                        var vars = new Dictionary<string, VarHeader>(count, StringComparer.Ordinal);
                        for (int i = 0; i < count; i++)
                        {
                            string name = _r.ReadString();
                            var type = (IrVarType)_r.ReadByte();
                            int off = _r.ReadInt32();
                            int cnt = _r.ReadInt32();
                            if (off < 0 || off >= bufLen || cnt <= 0 || cnt > bufLen)
                                throw new InvalidDataException($"Invalid variable '{name}' (offset {off}, count {cnt})");
                            vars[name] = new VarHeader(type, off, cnt);
                        }
                        _layout = new VarLayout(vars, bufLen);
                        break;
                    }
                    case RecordingFormat.KindYaml:
                        SessionInfoVersion = _r.ReadInt32();
                        string yaml = _r.ReadString();
                        if (yaml.Length > RecordingFormat.MaxYamlChars) throw new InvalidDataException("YAML record too large");
                        _yaml = yaml;
                        break;
                    case RecordingFormat.KindFrame:
                    {
                        int tick = _r.ReadInt32();
                        double secs = _r.ReadDouble();
                        int len = _r.ReadInt32();
                        if (len < 0 || len > RecordingFormat.MaxBufferLength)
                            throw new InvalidDataException($"Invalid frame length {len}");
                        byte[] data = _r.ReadBytes(len);
                        if (data.Length != len) return null; // truncated file
                        return (tick, secs, data);
                    }
                    case RecordingFormat.KindEnd:
                        return null;
                    default:
                        throw new InvalidDataException($"Unknown record kind {kind}");
                }
            }
        }
        catch (EndOfStreamException)
        {
            return null; // recording cut off (app crash while recording): play what we have
        }
        catch (InvalidDataException ex)
        {
            // Corrupt record: stop playback at this point instead of crashing the telemetry thread
            Diagnostics.Log.Warn("Playback", $"Recording '{_path}' is corrupt after {FramesRead} frames: {ex.Message}");
            return null;
        }
        catch (IOException ex)
        {
            Diagnostics.Log.Warn("Playback", $"Recording '{_path}' could not be read after {FramesRead} frames: {ex.Message}");
            return null;
        }
    }

    public FrameReadResult ReadNext(int timeoutMs, out TelemetryFrame? frame)
    {
        frame = null;
        if (!_connected) return FrameReadResult.Disconnected;
        if (Paused)
        {
            System.Threading.Thread.Sleep(Math.Min(timeoutMs, 16));
            return FrameReadResult.NoNewData;
        }

        _pending ??= ReadFrameRecord();
        if (_pending == null)
        {
            if (Loop && FramesRead > 0) // a file with no playable frame must not be re-opened in a tight loop
            {
                LoopCount++;
                Restart();
                return FrameReadResult.NoNewData;
            }
            Disconnect();
            return FrameReadResult.Disconnected;
        }

        var p = _pending.Value;
        if (double.IsNaN(_firstFrameSeconds)) _firstFrameSeconds = p.Seconds;
        double due = p.Seconds - _firstFrameSeconds;

        if (!Unpaced)
        {
            double playhead = _playheadAtWallStart + _wall.Elapsed.TotalSeconds * _speed;
            double waitSec = (due - playhead) / _speed;
            if (waitSec > 0) // false for NaN timestamps
            {
                // Clamp before the int cast: a corrupt timestamp must never become a negative Sleep argument
                int ms = (int)Math.Ceiling(Math.Min(waitSec * 1000, timeoutMs + 1.0));
                if (ms > timeoutMs)
                {
                    System.Threading.Thread.Sleep(timeoutMs);
                    return FrameReadResult.NoNewData;
                }
                System.Threading.Thread.Sleep(ms);
            }
        }

        _pending = null;
        if (_layout == null) return FrameReadResult.NoNewData;
        var bytes = p.Data.Length == _layout.BufferLength ? p.Data : Resize(p.Data, _layout.BufferLength);
        frame = new TelemetryFrame(_layout, bytes) { Tick = p.Tick };
        Position = due;
        FramesRead++;
        return FrameReadResult.NewFrame;
    }

    private static byte[] Resize(byte[] data, int len)
    {
        var b = new byte[len];
        Array.Copy(data, b, Math.Min(len, data.Length));
        return b;
    }

    public string GetSessionInfoYaml() => _yaml;

    public void Dispose() => Disconnect();
}
