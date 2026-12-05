using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace ApexHUD.Tests.Support;

/// <summary>irsdk_VarType as stored in an .ibt variable header.</summary>
internal enum IbtVarType
{
    Char = 0,
    Bool = 1,
    Int = 2,
    BitField = 3,
    Float = 4,
    Double = 5
}

internal readonly record struct IbtVar(string Name, IbtVarType Type, int Offset, int Count, string Unit);

/// <summary>
/// Minimal reader for iRacing disk telemetry (*.ibt), used only by tests that validate algorithms against
/// the user's own recordings. Layout:
///   irsdk_header at 0 (ver@0, status@4, tickRate@8, sessionInfoUpdate@12, sessionInfoLen@16,
///     sessionInfoOffset@20, numVars@24, varHeaderOffset@28, numBuf@32, bufLen@36, varBuf[0] {tickCount@48, bufOffset@52});
///   irsdk_diskSubHeader at 112 (int64 sessionStartDate, double startTime@120, double endTime@128,
///     int lapCount@136, int recordCount@140);
///   var headers (144 bytes: type@0, offset@4, count@8, name[32]@16, desc[64]@48, unit[32]@112) at varHeaderOffset;
///   recordCount rows of bufLen bytes from varBuf[0].bufOffset.
/// Every header field is bounds-checked: a damaged file throws <see cref="InvalidDataException"/>, never reads
/// outside the file or allocates absurd sizes. Nothing read here is ever written back anywhere.
/// </summary>
internal sealed class IbtFile : IDisposable
{
    private const int HeaderSize = 144;
    private const int VarHeaderSize = 144;
    private readonly FileStream _fs;
    private readonly Dictionary<string, IbtVar> _vars;

    public string FilePath { get; }
    public int Version { get; }
    public int TickRate { get; }
    public int BufLen { get; }
    public int RecordCount { get; }
    public long DataOffset { get; }
    public int SessionLapCount { get; }
    public IReadOnlyDictionary<string, IbtVar> Vars => _vars;

    private readonly int _sessionInfoOffset;
    private readonly int _sessionInfoLen;

    private IbtFile(string path, FileStream fs)
    {
        FilePath = path;
        _fs = fs;
        long fileLen = fs.Length;
        if (fileLen < HeaderSize) throw new InvalidDataException("file shorter than the irsdk header");

        var head = new byte[HeaderSize];
        fs.ReadExactly(head);
        int I(int off) => BinaryPrimitives.ReadInt32LittleEndian(head.AsSpan(off, 4));

        Version = I(0);
        TickRate = I(8);
        _sessionInfoLen = I(16);
        _sessionInfoOffset = I(20);
        int numVars = I(24);
        int varHeaderOffset = I(28);
        BufLen = I(36);
        DataOffset = I(52);
        SessionLapCount = I(136);
        int recordCount = I(140);

        if (Version is < 1 or > 10) throw new InvalidDataException($"unsupported irsdk version {Version}");
        if (numVars is <= 0 or > 10000) throw new InvalidDataException($"bad variable count {numVars}");
        if (BufLen is <= 0 or > 4 * 1024 * 1024) throw new InvalidDataException($"bad row length {BufLen}");
        if (varHeaderOffset < HeaderSize || varHeaderOffset + (long)numVars * VarHeaderSize > fileLen)
            throw new InvalidDataException("variable headers outside the file");
        if (DataOffset < HeaderSize || DataOffset > fileLen) throw new InvalidDataException("data offset outside the file");

        // recordCount is 0 in files that were not closed cleanly: fall back to what is physically present
        long physical = (fileLen - DataOffset) / BufLen;
        RecordCount = (int)Math.Min(int.MaxValue, recordCount > 0 ? Math.Min(recordCount, physical) : physical);

        var vh = new byte[numVars * VarHeaderSize];
        fs.Position = varHeaderOffset;
        fs.ReadExactly(vh);
        _vars = new Dictionary<string, IbtVar>(StringComparer.Ordinal);
        for (int i = 0; i < numVars; i++)
        {
            var span = vh.AsSpan(i * VarHeaderSize, VarHeaderSize);
            var type = (IbtVarType)BinaryPrimitives.ReadInt32LittleEndian(span[..4]);
            int offset = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(4, 4));
            int count = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(8, 4));
            string name = CString(span.Slice(16, 32));
            string unit = CString(span.Slice(112, 32));
            if (name.Length == 0 || type is < IbtVarType.Char or > IbtVarType.Double || count <= 0) continue;
            if (offset < 0 || offset + (long)SizeOf(type) * count > BufLen) continue;
            _vars[name] = new IbtVar(name, type, offset, count, unit);
        }
    }

    public static IbtFile Open(string path)
    {
        var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 16, FileOptions.SequentialScan);
        try
        {
            return new IbtFile(path, fs);
        }
        catch
        {
            fs.Dispose();
            throw;
        }
    }

    public static int SizeOf(IbtVarType t) => t switch
    {
        IbtVarType.Char or IbtVarType.Bool => 1,
        IbtVarType.Double => 8,
        _ => 4
    };

    public bool Has(string name) => _vars.ContainsKey(name);

    /// <summary>Session info YAML (local use only: never persist or print it).</summary>
    public string ReadSessionInfo()
    {
        if (_sessionInfoLen <= 0 || _sessionInfoLen > 16 * 1024 * 1024 || _sessionInfoOffset < HeaderSize
            || _sessionInfoOffset + (long)_sessionInfoLen > _fs.Length)
            return "";
        var buf = new byte[_sessionInfoLen];
        _fs.Position = _sessionInfoOffset;
        _fs.ReadExactly(buf);
        int end = Array.IndexOf(buf, (byte)0);
        return Encoding.Latin1.GetString(buf, 0, end < 0 ? buf.Length : end);
    }

    /// <summary>
    /// Reads scalar variables (element 0) for every row as doubles. Missing variables come back as null
    /// so the caller can tell "absent" from zero.
    /// </summary>
    public Dictionary<string, double[]?> ReadColumns(params string[] names)
    {
        var result = new Dictionary<string, double[]?>(StringComparer.Ordinal);
        var present = new List<(IbtVar Var, double[] Data)>();
        foreach (var n in names)
        {
            if (_vars.TryGetValue(n, out var v))
            {
                var arr = new double[RecordCount];
                result[n] = arr;
                present.Add((v, arr));
            }
            else
            {
                result[n] = null;
            }
        }
        if (present.Count == 0 || RecordCount == 0) return result;

        const int rowsPerChunk = 2048;
        var chunk = new byte[BufLen * rowsPerChunk];
        _fs.Position = DataOffset;
        int row = 0;
        while (row < RecordCount)
        {
            int rows = Math.Min(rowsPerChunk, RecordCount - row);
            int bytes = rows * BufLen;
            _fs.ReadExactly(chunk, 0, bytes);
            for (int r = 0; r < rows; r++)
            {
                var span = chunk.AsSpan(r * BufLen, BufLen);
                foreach (var (v, data) in present)
                    data[row + r] = ReadScalar(span, v);
            }
            row += rows;
        }
        return result;
    }

    private static double ReadScalar(ReadOnlySpan<byte> row, IbtVar v) => v.Type switch
    {
        IbtVarType.Char or IbtVarType.Bool => row[v.Offset],
        IbtVarType.Int or IbtVarType.BitField => BinaryPrimitives.ReadInt32LittleEndian(row.Slice(v.Offset, 4)),
        IbtVarType.Float => BinaryPrimitives.ReadSingleLittleEndian(row.Slice(v.Offset, 4)),
        IbtVarType.Double => BinaryPrimitives.ReadDoubleLittleEndian(row.Slice(v.Offset, 8)),
        _ => double.NaN
    };

    private static string CString(ReadOnlySpan<byte> s)
    {
        int end = s.IndexOf((byte)0);
        return Encoding.ASCII.GetString(end < 0 ? s : s[..end]).Trim();
    }

    public void Dispose() => _fs.Dispose();
}
