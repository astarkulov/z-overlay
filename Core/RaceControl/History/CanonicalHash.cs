using System.Buffers;
using System.Buffers.Binary;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using ApexHUD.Core.RaceControl.Contracts;

namespace ApexHUD.Core.RaceControl.History;

/// <summary>
/// Hash of the canonical serialization of a <see cref="RaceHistoryState"/> (05 §9.3, 06 §14.3): the determinism check of
/// rewind, rebuild and recovery. Two states with equal projections have equal hashes, whatever path built them.
/// <para>
/// Independent of the reducers by construction: the state is walked generically through its public stored properties
/// (by reflection, sorted by ordinal name), so the hash knows nothing of how a projection is computed and covers every
/// field, including ones added by later contract versions. Excluded: <see cref="RaceHistoryState.Runtime"/> (not a fold
/// of events) and computed properties (no setter).
/// </para>
/// Canonical rules:
/// <list type="bullet">
/// <item>sets and dictionaries are written sorted by the canonical bytes of their elements / keys, so neither insertion
/// order nor hashing affects the result; lists and arrays keep their order (it is part of the projection);</item>
/// <item>doubles by bits, with every NaN as one value and −0 as +0; enums by numeric value; strings as UTF-8 with length;</item>
/// <item>every value is tagged with its kind and every object with its type name and property names, so different
/// shapes never produce the same bytes.</item>
/// </list>
/// Not for the telemetry thread or per-frame use: it allocates and uses reflection.
/// </summary>
public static class CanonicalHash
{
    /// <summary>SHA-256 of <see cref="Serialize"/> as 64 lower-case hex digits.</summary>
    public static string Compute(RaceHistoryState state) => Convert.ToHexStringLower(SHA256.HashData(Serialize(state)));

    /// <summary>The canonical bytes of <paramref name="state"/> (diagnostics and tests).</summary>
    public static byte[] Serialize(RaceHistoryState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        var w = new ArrayBufferWriter<byte>(4096);
        WriteValue(w, state);
        return w.WrittenSpan.ToArray();
    }

    // ------------------------------------------------------------------ writer

    private const byte TagNull = 0x00;
    private const byte TagBool = 0x01;
    private const byte TagInt = 0x02;
    private const byte TagUInt = 0x03;
    private const byte TagDouble = 0x04;
    private const byte TagString = 0x05;
    private const byte TagGuid = 0x06;
    private const byte TagDateTime = 0x07;
    private const byte TagEnum = 0x08;
    private const byte TagDecimal = 0x09;
    private const byte TagTimeSpan = 0x0A;
    private const byte TagListBegin = 0x10;
    private const byte TagListEnd = 0x11;
    private const byte TagSetBegin = 0x12;
    private const byte TagDictBegin = 0x13;
    private const byte TagDefaultArray = 0x14;
    private const byte TagObjectBegin = 0x20;
    private const byte TagObjectEnd = 0x21;

    private static readonly ConcurrentDictionary<Type, PropertyInfo[]> PropertyCache = new();

    private static void WriteValue(ArrayBufferWriter<byte> w, object? value)
    {
        if (value is null) { WriteByte(w, TagNull); return; }
        var type = value.GetType();

        if (type.IsEnum)
        {
            WriteByte(w, TagEnum);
            var underlying = Enum.GetUnderlyingType(type);
            if (underlying == typeof(ulong) || underlying == typeof(uint) || underlying == typeof(ushort) || underlying == typeof(byte))
                WriteUInt64(w, Convert.ToUInt64(value, System.Globalization.CultureInfo.InvariantCulture));
            else
                WriteInt64(w, Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture));
            return;
        }

        switch (value)
        {
            case bool b: WriteByte(w, TagBool); WriteByte(w, b ? (byte)1 : (byte)0); return;
            case sbyte v: WriteSigned(w, v); return;
            case short v: WriteSigned(w, v); return;
            case int v: WriteSigned(w, v); return;
            case long v: WriteSigned(w, v); return;
            case byte v: WriteUnsigned(w, v); return;
            case ushort v: WriteUnsigned(w, v); return;
            case uint v: WriteUnsigned(w, v); return;
            case ulong v: WriteUnsigned(w, v); return;
            case char v: WriteUnsigned(w, v); return;
            case double v: WriteDouble(w, v); return;
            case float v: WriteDouble(w, v); return;
            case decimal v:
                WriteByte(w, TagDecimal);
                foreach (int part in decimal.GetBits(v)) WriteInt64(w, part);
                return;
            case string str: WriteString(w, str); return;
            case Guid g:
            {
                WriteByte(w, TagGuid);
                var span = w.GetSpan(16);
                g.TryWriteBytes(span);
                w.Advance(16);
                return;
            }
            case DateTime dt: WriteByte(w, TagDateTime); WriteInt64(w, dt.Ticks); WriteByte(w, (byte)dt.Kind); return;
            case TimeSpan ts: WriteByte(w, TagTimeSpan); WriteInt64(w, ts.Ticks); return;
        }

        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(ImmutableArray<>)
            && (bool)type.GetProperty(nameof(ImmutableArray<int>.IsDefault))!.GetValue(value)!)
        {
            WriteByte(w, TagDefaultArray);
            return;
        }

        if (value is IDictionary dict)
        {
            WriteByte(w, TagDictBegin);
            var pairs = new List<(byte[] Key, byte[] Value)>(dict.Count);
            foreach (DictionaryEntry de in dict) pairs.Add((Bytes(de.Key), Bytes(de.Value)));
            pairs.Sort(static (a, b) => a.Key.AsSpan().SequenceCompareTo(b.Key));
            WriteInt64(w, pairs.Count);
            foreach (var (k, v) in pairs) { w.Write<byte>(k); w.Write<byte>(v); }
            return;
        }

        if (value is IEnumerable sequence && IsSet(type))
        {
            WriteByte(w, TagSetBegin);
            var items = new List<byte[]>();
            foreach (var item in sequence) items.Add(Bytes(item));
            items.Sort(static (a, b) => a.AsSpan().SequenceCompareTo(b));
            WriteInt64(w, items.Count);
            foreach (var item in items) w.Write<byte>(item);
            return;
        }

        if (value is IEnumerable list)
        {
            WriteByte(w, TagListBegin);
            foreach (var item in list) WriteValue(w, item);
            WriteByte(w, TagListEnd);
            return;
        }

        WriteObject(w, value, type);
    }

    private static void WriteObject(ArrayBufferWriter<byte> w, object value, Type type)
    {
        WriteByte(w, TagObjectBegin);
        WriteString(w, type.FullName ?? type.Name);
        foreach (var prop in PropertiesOf(type))
        {
            WriteString(w, prop.Name);
            WriteValue(w, prop.GetValue(value));
        }
        WriteByte(w, TagObjectEnd);
    }

    /// <summary>Public stored instance properties (readable and settable, incl. <c>init</c>), sorted by ordinal name.</summary>
    private static PropertyInfo[] PropertiesOf(Type type) => PropertyCache.GetOrAdd(type, static t =>
        t.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.CanRead && p.CanWrite && p.GetIndexParameters().Length == 0 && p.GetMethod!.IsPublic)
            .Where(p => !(t == typeof(RaceHistoryState) && p.Name == nameof(RaceHistoryState.Runtime)))
            .OrderBy(p => p.Name, StringComparer.Ordinal)
            .ToArray());

    private static bool IsSet(Type type)
    {
        foreach (var i in type.GetInterfaces())
            if (i.IsGenericType && (i.GetGenericTypeDefinition() == typeof(ISet<>) || i.GetGenericTypeDefinition() == typeof(IReadOnlySet<>)))
                return true;
        return false;
    }

    private static byte[] Bytes(object? value)
    {
        var w = new ArrayBufferWriter<byte>(64);
        WriteValue(w, value);
        return w.WrittenSpan.ToArray();
    }

    private static void WriteSigned(ArrayBufferWriter<byte> w, long v) { WriteByte(w, TagInt); WriteInt64(w, v); }

    private static void WriteUnsigned(ArrayBufferWriter<byte> w, ulong v) { WriteByte(w, TagUInt); WriteUInt64(w, v); }

    private static void WriteDouble(ArrayBufferWriter<byte> w, double v)
    {
        WriteByte(w, TagDouble);
        long bits = double.IsNaN(v) ? BitConverter.DoubleToInt64Bits(double.NaN) : v == 0 ? 0L : BitConverter.DoubleToInt64Bits(v);
        WriteInt64(w, bits);
    }

    private static void WriteString(ArrayBufferWriter<byte> w, string s)
    {
        WriteByte(w, TagString);
        int n = Encoding.UTF8.GetByteCount(s);
        WriteInt64(w, n);
        var span = w.GetSpan(n);
        Encoding.UTF8.GetBytes(s, span);
        w.Advance(n);
    }

    private static void WriteByte(ArrayBufferWriter<byte> w, byte b)
    {
        w.GetSpan(1)[0] = b;
        w.Advance(1);
    }

    private static void WriteInt64(ArrayBufferWriter<byte> w, long v)
    {
        BinaryPrimitives.WriteInt64LittleEndian(w.GetSpan(8), v);
        w.Advance(8);
    }

    private static void WriteUInt64(ArrayBufferWriter<byte> w, ulong v)
    {
        BinaryPrimitives.WriteUInt64LittleEndian(w.GetSpan(8), v);
        w.Advance(8);
    }
}
