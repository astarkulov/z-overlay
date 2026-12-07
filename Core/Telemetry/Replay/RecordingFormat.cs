using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using ApexHUD.Core.Telemetry.Sdk;

namespace ApexHUD.Core.Telemetry.Replay;

/// <summary>
/// ApexHUD telemetry recording format (*.ahtel): gzip-compressed binary, little-endian.
/// <code>
///   "AHTEL" + byte version (1 or 2)
///   records: byte kind + payload
///     1 = layout : int bufferLength, int count, count × (string name, byte type, int offset, int count)
///     2 = yaml   : int sessionInfoVersion, string yaml
///     3 = frame  : int tick, double secondsSinceStart, int length, bytes
///     4 = gap    : int framesDropped            (v2: the recorder could not keep up and dropped frames here)
///   0xFF = end marker                           (missing: the recording was not finished)
/// </code>
/// Strings are BinaryWriter strings (7-bit encoded byte length + UTF-8). Raw irsdk buffers are stored unmodified,
/// so a recording replays through the exact live pipeline. A file is written as "name.ahtel.part" and renamed
/// only once it is finished; "name.ahtel.json" next to it holds <see cref="RecordingMeta"/> (optional).
/// </summary>
public static class RecordingFormat
{
    public const string Magic = "AHTEL";
    public const byte Version = 2;
    public const byte MinReadableVersion = 1;
    public const byte KindLayout = 1, KindYaml = 2, KindFrame = 3, KindGap = 4, KindEnd = 0xFF;
    public const string Extension = ".ahtel";
    public const string PartSuffix = ".part";
    public const string MetaSuffix = ".json";

    // Hard limits: a corrupt or hostile file must not make the reader allocate gigabytes or spin.
    // A real irsdk buffer is ~10-60 KB with a few hundred variables; SessionInfo YAML is well under 1 MB.
    public const int MaxBufferLength = 4 * 1024 * 1024;
    public const int MaxVars = 8192;
    /// <summary>irsdk variable names are at most 31 characters.</summary>
    public const int MaxVarNameBytes = 64;
    public const int MaxYamlBytes = 8 * 1024 * 1024;
    /// <summary>Most layout / YAML / gap payload accepted between two frames (decompression-bomb guard).</summary>
    public const long MaxNonFrameBytesBetweenFrames = 64L * 1024 * 1024;
}

/// <summary>What <see cref="RecordingReader.Next"/> found.</summary>
public enum RecordKind
{
    Layout,
    Yaml,
    Frame,
    Gap,
    /// <summary>The end marker: the recording was finished properly.</summary>
    End,
    /// <summary>The data stops without an end marker (app or PC crashed while recording, file cut off).</summary>
    Truncated
}

/// <summary>
/// Validating reader of *.ahtel records, shared by playback, the catalog scan and the anonymizer.
/// Every length, count, offset and type is checked before anything is allocated (64-bit arithmetic, no overflow);
/// strings are length-limited and strictly UTF-8. Corrupt data throws <see cref="InvalidDataException"/>; a cut-off
/// file returns <see cref="RecordKind.Truncated"/>. Not thread-safe.
/// </summary>
public sealed class RecordingReader : IDisposable
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private readonly FileStream _file;
    private readonly GZipStream _gz;
    private readonly BinaryReader _r;
    private byte[] _data = Array.Empty<byte>();
    private long _nonFrameBytes;
    private RecordKind? _terminal;

    public byte FormatVersion { get; }
    public long FileLength { get; }
    /// <summary>Compressed bytes consumed so far (approximate: the decompressor reads ahead).</summary>
    public long CompressedPosition => _file.CanSeek ? _file.Position : 0;

    public VarLayout? Layout { get; private set; }
    public string Yaml { get; private set; } = "";
    public int YamlVersion { get; private set; } = -1;
    /// <summary>Bytes of the YAML as stored (UTF-8).</summary>
    public int YamlBytes { get; private set; }

    // Last frame record
    public int Tick { get; private set; }
    /// <summary>Timestamp as stored (may be anything in a damaged file: see <see cref="PlayClock"/>).</summary>
    public double Seconds { get; private set; }
    /// <summary>Data of the last frame: <see cref="FrameLength"/> valid bytes. The array is reused by the next frame.</summary>
    public byte[] FrameData => _data;
    public int FrameLength { get; private set; }

    /// <summary>Value of the last gap record.</summary>
    public int GapFrames { get; private set; }

    private RecordingReader(FileStream file)
    {
        _file = file;
        FileLength = file.Length;
        _gz = new GZipStream(file, CompressionMode.Decompress, leaveOpen: true);
        _r = new BinaryReader(_gz, StrictUtf8, leaveOpen: true);
        try
        {
            Span<byte> head = stackalloc byte[6];
            _gz.ReadExactly(head);
            if (!head[..5].SequenceEqual("AHTEL"u8))
                throw new InvalidDataException("Not an ApexHUD recording");
            FormatVersion = head[5];
            if (FormatVersion < RecordingFormat.MinReadableVersion || FormatVersion > RecordingFormat.Version)
                throw new InvalidDataException($"Unsupported recording version {FormatVersion}");
        }
        catch (EndOfStreamException)
        {
            throw new InvalidDataException("File too short to be a recording");
        }
    }

    /// <summary>Opens a recording and checks its header. Throws <see cref="InvalidDataException"/> or IO exceptions.</summary>
    public static RecordingReader Open(string path)
    {
        // ReadWrite: a recording still being written can be inspected; Delete: the user may delete a file being played
        var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16);
        try { return new RecordingReader(fs); }
        catch
        {
            fs.Dispose();
            throw;
        }
    }

    /// <summary>Reads the next record. After <see cref="RecordKind.End"/> / <see cref="RecordKind.Truncated"/> it keeps returning that.</summary>
    public RecordKind Next()
    {
        if (_terminal is { } t) return t;
        try
        {
            int kind = _gz.ReadByte();
            if (kind < 0) return (_terminal = RecordKind.Truncated).Value;
            switch (kind)
            {
                case RecordingFormat.KindLayout:
                    ReadLayout();
                    return RecordKind.Layout;
                case RecordingFormat.KindYaml:
                    ReadYaml();
                    return RecordKind.Yaml;
                case RecordingFormat.KindFrame:
                    ReadFrame();
                    return RecordKind.Frame;
                case RecordingFormat.KindGap when FormatVersion >= 2:
                    int dropped = _r.ReadInt32();
                    if (dropped < 0) throw new InvalidDataException($"Invalid gap record ({dropped} frames)");
                    CountNonFrame(4);
                    GapFrames = dropped;
                    return RecordKind.Gap;
                case RecordingFormat.KindEnd:
                    return (_terminal = RecordKind.End).Value;
                default:
                    throw new InvalidDataException($"Unknown record kind {kind}");
            }
        }
        catch (EndOfStreamException)
        {
            return (_terminal = RecordKind.Truncated).Value;
        }
        catch (FormatException ex) // bad 7-bit length
        {
            throw new InvalidDataException(ex.Message);
        }
        catch (DecoderFallbackException)
        {
            throw new InvalidDataException("String is not valid UTF-8");
        }
    }

    private void ReadLayout()
    {
        int bufLen = _r.ReadInt32();
        int count = _r.ReadInt32();
        if (bufLen <= 0 || bufLen > RecordingFormat.MaxBufferLength || count < 0 || count > RecordingFormat.MaxVars)
            throw new InvalidDataException($"Invalid layout record (buffer {bufLen} B, {count} variables)");
        CountNonFrame(8);
        var vars = new Dictionary<string, VarHeader>(count, StringComparer.Ordinal);
        for (int i = 0; i < count; i++)
        {
            string name = ReadString(RecordingFormat.MaxVarNameBytes, out int nameBytes);
            int type = _r.ReadByte();
            int off = _r.ReadInt32();
            int cnt = _r.ReadInt32();
            CountNonFrame(nameBytes + 9L);
            if (name.Length == 0) throw new InvalidDataException("Variable without a name");
            if (type > (int)IrVarType.Double) throw new InvalidDataException($"Variable {i} has an invalid type {type}");
            long end = off + (long)cnt * VarHeader.SizeOf((IrVarType)type);
            if (off < 0 || cnt <= 0 || end > bufLen)
                throw new InvalidDataException($"Variable {i} lies outside the buffer (offset {off}, count {cnt}, buffer {bufLen} B)");
            if (!vars.TryAdd(name, new VarHeader((IrVarType)type, off, cnt)))
                throw new InvalidDataException($"Variable {i} is defined twice");
        }
        Layout = new VarLayout(vars, bufLen);
    }

    private void ReadYaml()
    {
        int version = _r.ReadInt32();
        string yaml = ReadString(RecordingFormat.MaxYamlBytes, out int bytes);
        CountNonFrame(4L + bytes);
        YamlVersion = version;
        Yaml = yaml;
        YamlBytes = bytes;
    }

    private void ReadFrame()
    {
        int tick = _r.ReadInt32();
        double secs = _r.ReadDouble();
        int len = _r.ReadInt32();
        if (len < 0 || len > RecordingFormat.MaxBufferLength) throw new InvalidDataException($"Invalid frame length {len}");
        if (_data.Length < len) _data = new byte[len];
        _gz.ReadExactly(_data, 0, len);
        Tick = tick;
        Seconds = secs;
        FrameLength = len;
        _nonFrameBytes = 0;
    }

    private string ReadString(int maxBytes, out int bytes)
    {
        bytes = _r.Read7BitEncodedInt();
        if (bytes < 0 || bytes > maxBytes) throw new InvalidDataException($"String of {bytes} bytes (limit {maxBytes})");
        if (bytes == 0) return "";
        byte[] buf = ArrayPool<byte>.Shared.Rent(bytes);
        try
        {
            _gz.ReadExactly(buf, 0, bytes);
            return StrictUtf8.GetString(buf, 0, bytes);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buf);
        }
    }

    private void CountNonFrame(long bytes)
    {
        _nonFrameBytes += bytes;
        if (_nonFrameBytes > RecordingFormat.MaxNonFrameBytesBetweenFrames)
            throw new InvalidDataException("Too much non-frame data between two frames");
    }

    public void Dispose()
    {
        _r.Dispose();
        _gz.Dispose();
        _file.Dispose();
    }
}

/// <summary>
/// Turns stored frame timestamps into a playback position that only moves forward at a sane pace, so a damaged
/// file can neither stall playback (NaN, a jump of 1e300 s) nor make it race (equal / backwards timestamps): such a
/// frame is placed one 60 Hz tick after the previous one. Sequential playback, seeking and the catalog scan all use
/// it, so they agree on every frame's position.
/// </summary>
public struct PlayClock
{
    /// <summary>Longest believable pause between two recorded frames (a sim pause or loading screen), seconds.</summary>
    public const double MaxJumpSeconds = 600;
    public const double FallbackStep = 1.0 / 60;
    private double _base, _last;
    private bool _started;

    /// <summary>Position (seconds since the first frame) of a frame stored with <paramref name="raw"/>.</summary>
    public double Next(double raw)
    {
        if (!_started)
        {
            _started = true;
            _base = double.IsFinite(raw) && Math.Abs(raw) < 1e12 ? raw : 0;
            _last = 0;
            return 0;
        }
        double pos = raw - _base;
        if (!double.IsFinite(pos) || !(pos > _last) || pos - _last > MaxJumpSeconds) pos = _last + FallbackStep;
        _last = pos;
        return pos;
    }
}

/// <summary>Metadata next to a recording ("name.ahtel.json"). Optional: a recording plays without it.</summary>
public sealed class RecordingMeta
{
    public int FormatVersion { get; set; }
    public string AppVersion { get; set; } = "";
    public DateTime StartedUtc { get; set; }
    public double DurationSeconds { get; set; }
    public long Frames { get; set; }
    /// <summary>Frames the recorder dropped because the disk could not keep up (marked in the file as gaps).</summary>
    public long DroppedFrames { get; set; }
    /// <summary>1 for the first file of a session; long sessions continue in further files.</summary>
    public int Segment { get; set; } = 1;
    /// <summary>True when the file has its end marker (finished properly).</summary>
    public bool Complete { get; set; }
    public string EndReason { get; set; } = "";
    /// <summary>Track display name from SessionInfo (no personal data).</summary>
    public string Track { get; set; } = "";
    /// <summary>Driver / team names and IDs were replaced (see <see cref="RecordingAnonymizer"/>).</summary>
    public bool Anonymized { get; set; }

    private const int MaxMetaBytes = 64 * 1024;
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static string PathFor(string recordingPath) => recordingPath + RecordingFormat.MetaSuffix;

    /// <summary>Null when missing, oversized or unreadable.</summary>
    public static RecordingMeta? TryRead(string recordingPath)
    {
        try
        {
            var fi = new FileInfo(PathFor(recordingPath));
            if (!fi.Exists || fi.Length > MaxMetaBytes) return null;
            var meta = JsonSerializer.Deserialize<RecordingMeta>(File.ReadAllText(fi.FullName), Json);
            if (meta == null || !double.IsFinite(meta.DurationSeconds) || meta.DurationSeconds < 0 || meta.Frames < 0) return null;
            return meta;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>Writes the metadata file atomically (temp file + rename).</summary>
    public void Write(string recordingPath)
    {
        string path = PathFor(recordingPath);
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, Json));
        File.Move(tmp, path, overwrite: true);
    }
}

/// <summary>
/// Writes one *.ahtel file: into "name.ahtel.part" first, renamed to the final name only by <see cref="Finish"/>,
/// so a file with the final name is always complete. Used by the recorder thread and the anonymizer.
/// </summary>
internal sealed class RecordingFileWriter : IDisposable
{
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);
    private readonly FileStream _file;
    private readonly GZipStream _gz;
    private readonly BinaryWriter _w;
    private bool _closed;
    private bool _kept; // finished (or finished incomplete) and renamed: Dispose leaves it alone

    public string FinalPath { get; private set; }
    public string PartPath { get; }
    public DateTime OpenedUtc { get; } = DateTime.UtcNow;
    public long Frames { get; private set; }
    public long GapFrames { get; private set; }
    public double FirstSeconds { get; private set; } = double.NaN;
    public double LastSeconds { get; private set; } = double.NaN;
    /// <summary>Last layout / YAML written: a new segment starts with them.</summary>
    public VarLayout? Layout { get; private set; }
    public string Yaml { get; private set; } = "";
    public int YamlVersion { get; private set; } = int.MinValue;
    /// <summary>Compressed bytes written so far (lags the data by the compressor's buffer).</summary>
    public long CompressedBytes => _closed ? _finalBytes : _file.Position;
    private long _finalBytes;

    public RecordingFileWriter(string finalPath)
    {
        FinalPath = finalPath;
        PartPath = finalPath + RecordingFormat.PartSuffix;
        _file = new FileStream(PartPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 1 << 16);
        try
        {
            _gz = new GZipStream(_file, CompressionLevel.Fastest, leaveOpen: true);
            _w = new BinaryWriter(_gz, Utf8, leaveOpen: true);
            _w.Write("AHTEL"u8);
            _w.Write(RecordingFormat.Version);
        }
        catch
        {
            _file.Dispose();
            TryDelete(PartPath);
            throw;
        }
    }

    public void WriteLayout(VarLayout layout)
    {
        _w.Write(RecordingFormat.KindLayout);
        _w.Write(layout.BufferLength);
        _w.Write(layout.Vars.Count);
        foreach (var kv in layout.Vars)
        {
            _w.Write(kv.Key);
            _w.Write((byte)kv.Value.Type);
            _w.Write(kv.Value.Offset);
            _w.Write(kv.Value.Count);
        }
        Layout = layout;
    }

    /// <summary>False (nothing written) when the YAML exceeds what a reader accepts.</summary>
    public bool WriteYaml(int version, string yaml)
    {
        if (Utf8.GetByteCount(yaml) > RecordingFormat.MaxYamlBytes) return false;
        _w.Write(RecordingFormat.KindYaml);
        _w.Write(version);
        _w.Write(yaml);
        Yaml = yaml;
        YamlVersion = version;
        return true;
    }

    public void WriteGap(int dropped)
    {
        if (dropped <= 0) return;
        _w.Write(RecordingFormat.KindGap);
        _w.Write(dropped);
        GapFrames += dropped;
    }

    public void WriteFrame(int tick, double seconds, ReadOnlySpan<byte> data)
    {
        _w.Write(RecordingFormat.KindFrame);
        _w.Write(tick);
        _w.Write(seconds);
        _w.Write(data.Length);
        _w.Write(data);
        Frames++;
        if (double.IsNaN(FirstSeconds)) FirstSeconds = seconds;
        LastSeconds = seconds;
    }

    /// <summary>
    /// Writes the end marker, closes the file and renames it to its final name (never over another file). When writing
    /// or closing fails (a full disk at the last flush…) the file is still closed before the exception leaves: the
    /// ".part" stays for recovery, which needs it closed (an exclusive open), and no handle waits for a finalizer.
    /// </summary>
    /// <param name="beforeClose">Called after the end marker went to the compressor, before the file is flushed and
    /// closed (tests inject a failure there: <see cref="RecorderStep.Closing"/>).</param>
    public string Finish(Action? beforeClose = null)
    {
        if (_closed) return FinalPath;
        try
        {
            _w.Write(RecordingFormat.KindEnd);
            beforeClose?.Invoke();
            Close();
        }
        catch
        {
            CloseQuietly();
            throw;
        }
        FinalPath = FinalNameFor(FinalPath);
        File.Move(PartPath, FinalPath);
        _kept = true;
        return FinalPath;
    }

    /// <summary>Closes without the end marker and keeps the data under its final name (readable up to the cut).</summary>
    public string FinishIncomplete()
    {
        if (!_closed)
        {
            try { Close(); }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidDataException)
            {
                CloseQuietly(); // the compressor may hold a partial block: what reached the disk stays readable
            }
        }
        FinalPath = FinalNameFor(FinalPath);
        File.Move(PartPath, FinalPath);
        _kept = true;
        return FinalPath;
    }

    /// <summary>Closes and deletes the unfinished file.</summary>
    public void Abort()
    {
        CloseQuietly();
        TryDelete(PartPath);
    }

    private void Close()
    {
        _closed = true;
        _w.Flush();
        _gz.Dispose();
        _finalBytes = _file.Length;
        _file.Flush(flushToDisk: true);
        _file.Dispose();
    }

    /// <summary>Closes after a failure (also a second time, or after a <see cref="Close"/> that failed half way):
    /// whatever the compressor throws, the file handle is released.</summary>
    private void CloseQuietly()
    {
        _closed = true;
        try { _gz.Dispose(); } catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidDataException or NotSupportedException or UnauthorizedAccessException) { }
        try { _finalBytes = _file.Length; } catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
        try { _file.Dispose(); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // the handle is closed even when the last flush fails
    }

    /// <summary>Deletes the ".part" unless <see cref="Finish"/> or <see cref="FinishIncomplete"/> kept the file
    /// (the anonymizer's "nothing is left behind" on a failure). The recorder never disposes a writer: a ".part"
    /// it could not finish stays for recovery.</summary>
    public void Dispose()
    {
        if (!_kept) Abort();
    }

    /// <summary>Creates a writer at <paramref name="path"/> or, if taken (also by a recorder racing for the same name),
    /// at "name (2).ahtel", "name (3).ahtel"…</summary>
    internal static RecordingFileWriter CreateUnique(string path)
    {
        for (int attempt = 0; ; attempt++)
        {
            string candidate = UniquePath(path);
            try { return new RecordingFileWriter(candidate); }
            catch (IOException) when (attempt < 20 && (File.Exists(candidate) || File.Exists(candidate + RecordingFormat.PartSuffix)))
            {
                // another writer created it between the check and CreateNew: try the next name
            }
        }
    }

    /// <summary>
    /// The name a finished "<paramref name="path"/>.part" is renamed to: <paramref name="path"/> itself unless another
    /// file took it meanwhile (then "name (2).ahtel"…). Its own ".part" does not count as taken.
    /// </summary>
    internal static string FinalNameFor(string path) => File.Exists(path) ? UniquePath(path) : path;

    /// <summary><paramref name="path"/> if neither it nor its ".part" exists, else "name (2).ahtel", "name (3).ahtel"…</summary>
    internal static string UniquePath(string path)
    {
        if (!File.Exists(path) && !File.Exists(path + RecordingFormat.PartSuffix)) return path;
        string dir = Path.GetDirectoryName(path) ?? "";
        string name = Path.GetFileNameWithoutExtension(path);
        string ext = Path.GetExtension(path);
        for (int i = 2; i < 10_000; i++)
        {
            string p = Path.Combine(dir, $"{name} ({i}){ext}");
            if (!File.Exists(p) && !File.Exists(p + RecordingFormat.PartSuffix)) return p;
        }
        throw new IOException("No free file name for the recording");
    }

    internal static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Diagnostics.Log.Warn("Recorder", "Could not delete an unfinished recording file: " + ex.Message);
        }
    }
}
