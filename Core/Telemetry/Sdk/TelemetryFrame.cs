using System;
using System.Collections.Generic;

namespace ApexHUD.Core.Telemetry.Sdk;

/// <summary>irsdk variable types (irsdk_VarType).</summary>
public enum IrVarType
{
    Char = 0,
    Bool = 1,
    Int = 2,
    BitField = 3,
    Float = 4,
    Double = 5
}

public readonly struct VarHeader
{
    public readonly IrVarType Type;
    public readonly int Offset;
    public readonly int Count;

    public VarHeader(IrVarType type, int offset, int count)
    {
        Type = type;
        Offset = offset;
        Count = count;
    }

    public static int SizeOf(IrVarType t) => t switch
    {
        IrVarType.Char or IrVarType.Bool => 1,
        IrVarType.Double => 8,
        _ => 4
    };
}

/// <summary>
/// Variable layout of one irsdk telemetry buffer (name -> type/offset/count). Immutable once built.
/// The same layout type is used for live shared memory, recorded files and synthetic scenario frames.
/// </summary>
public sealed class VarLayout
{
    private readonly Dictionary<string, VarHeader> _vars;
    public int BufferLength { get; }

    public VarLayout(Dictionary<string, VarHeader> vars, int bufferLength)
    {
        _vars = vars;
        BufferLength = bufferLength;
    }

    public IReadOnlyDictionary<string, VarHeader> Vars => _vars;
    public bool TryGet(string name, out VarHeader header) => _vars.TryGetValue(name, out header);
    public bool Has(string name) => _vars.ContainsKey(name);

    /// <summary>Builds a packed layout for synthetic frames (simulation / tests).</summary>
    public sealed class Builder
    {
        private readonly Dictionary<string, VarHeader> _vars = new(StringComparer.Ordinal);
        private int _offset;

        public Builder Add(string name, IrVarType type, int count = 1)
        {
            int size = VarHeader.SizeOf(type) * count;
            // Keep 4/8-byte alignment like irsdk does
            int align = Math.Min(8, VarHeader.SizeOf(type));
            if (align > 1 && _offset % align != 0) _offset += align - _offset % align;
            _vars[name] = new VarHeader(type, _offset, count);
            _offset += size;
            return this;
        }

        public VarLayout Build() => new(new Dictionary<string, VarHeader>(_vars, StringComparer.Ordinal), Math.Max(8, (_offset + 7) / 8 * 8));
    }
}

/// <summary>
/// One telemetry sample: a raw irsdk buffer plus its layout. Reads never throw: a missing variable or an
/// out-of-range offset returns the supplied fallback, so callers can tell "not available" from a real zero.
/// </summary>
public sealed class TelemetryFrame
{
    public VarLayout Layout { get; }
    public byte[] Buffer { get; }
    /// <summary>irsdk tick count of this buffer (monotonic while the sim runs).</summary>
    public int Tick { get; set; }

    public TelemetryFrame(VarLayout layout, byte[]? buffer = null)
    {
        Layout = layout;
        Buffer = buffer ?? new byte[layout.BufferLength];
    }

    public bool Has(string name) => Layout.Has(name);

    public float ReadFloat(string name, float fallback = 0f)
    {
        if (!Layout.TryGet(name, out var h)) return fallback;
        return h.Type switch
        {
            IrVarType.Float when h.Offset + 4 <= Buffer.Length => BitConverter.ToSingle(Buffer, h.Offset),
            IrVarType.Double when h.Offset + 8 <= Buffer.Length => (float)BitConverter.ToDouble(Buffer, h.Offset),
            IrVarType.Int or IrVarType.BitField when h.Offset + 4 <= Buffer.Length => BitConverter.ToInt32(Buffer, h.Offset),
            _ => fallback
        };
    }

    public double ReadDouble(string name, double fallback = 0.0)
    {
        if (!Layout.TryGet(name, out var h)) return fallback;
        if (h.Type == IrVarType.Double && h.Offset + 8 <= Buffer.Length) return BitConverter.ToDouble(Buffer, h.Offset);
        if (h.Type == IrVarType.Float && h.Offset + 4 <= Buffer.Length) return BitConverter.ToSingle(Buffer, h.Offset);
        if (h.Type is IrVarType.Int or IrVarType.BitField && h.Offset + 4 <= Buffer.Length) return BitConverter.ToInt32(Buffer, h.Offset);
        return fallback;
    }

    public int ReadInt(string name, int fallback = 0)
    {
        if (!Layout.TryGet(name, out var h)) return fallback;
        return h.Type switch
        {
            IrVarType.Int or IrVarType.BitField when h.Offset + 4 <= Buffer.Length => BitConverter.ToInt32(Buffer, h.Offset),
            IrVarType.Float when h.Offset + 4 <= Buffer.Length => (int)BitConverter.ToSingle(Buffer, h.Offset),
            IrVarType.Bool or IrVarType.Char when h.Offset < Buffer.Length => Buffer[h.Offset],
            _ => fallback
        };
    }

    public uint ReadUInt(string name, uint fallback = 0)
    {
        if (!Layout.TryGet(name, out var h) || h.Offset + 4 > Buffer.Length) return fallback;
        return BitConverter.ToUInt32(Buffer, h.Offset);
    }

    public bool ReadBool(string name, bool fallback = false)
    {
        if (!Layout.TryGet(name, out var h) || h.Offset >= Buffer.Length) return fallback;
        return h.Type switch
        {
            IrVarType.Bool or IrVarType.Char => Buffer[h.Offset] != 0,
            _ when h.Offset + 4 <= Buffer.Length => BitConverter.ToInt32(Buffer, h.Offset) != 0,
            _ => fallback
        };
    }

    /// <summary>Fills <paramref name="dest"/>; slots without data get <paramref name="missing"/>. Returns false if the variable is absent.</summary>
    public bool ReadFloatArray(string name, float[] dest, float missing = -1f)
    {
        Array.Fill(dest, missing);
        if (!Layout.TryGet(name, out var h) || h.Type != IrVarType.Float) return false;
        int n = Math.Min(dest.Length, h.Count);
        for (int i = 0; i < n; i++)
        {
            int off = h.Offset + i * 4;
            if (off + 4 <= Buffer.Length) dest[i] = BitConverter.ToSingle(Buffer, off);
        }
        return true;
    }

    public bool ReadIntArray(string name, int[] dest, int missing = 0)
    {
        Array.Fill(dest, missing);
        if (!Layout.TryGet(name, out var h) || h.Type is not (IrVarType.Int or IrVarType.BitField)) return false;
        int n = Math.Min(dest.Length, h.Count);
        for (int i = 0; i < n; i++)
        {
            int off = h.Offset + i * 4;
            if (off + 4 <= Buffer.Length) dest[i] = BitConverter.ToInt32(Buffer, off);
        }
        return true;
    }

    public bool ReadBoolArray(string name, bool[] dest)
    {
        Array.Clear(dest);
        if (!Layout.TryGet(name, out var h) || h.Type is not (IrVarType.Bool or IrVarType.Char)) return false;
        int n = Math.Min(dest.Length, h.Count);
        for (int i = 0; i < n; i++)
        {
            int off = h.Offset + i;
            if (off < Buffer.Length) dest[i] = Buffer[off] != 0;
        }
        return true;
    }

    // ---- Writers (synthetic frames for simulation / tests) ----

    public void Write(string name, float value, int index = 0)
    {
        if (!Layout.TryGet(name, out var h) || index >= h.Count) return;
        int off = h.Offset + index * VarHeader.SizeOf(h.Type);
        switch (h.Type)
        {
            case IrVarType.Float: BitConverter.TryWriteBytes(Buffer.AsSpan(off, 4), value); break;
            case IrVarType.Double: BitConverter.TryWriteBytes(Buffer.AsSpan(off, 8), (double)value); break;
            case IrVarType.Int or IrVarType.BitField: BitConverter.TryWriteBytes(Buffer.AsSpan(off, 4), (int)value); break;
            default: Buffer[off] = value != 0 ? (byte)1 : (byte)0; break;
        }
    }

    public void Write(string name, double value, int index = 0)
    {
        if (!Layout.TryGet(name, out var h) || index >= h.Count) return;
        if (h.Type == IrVarType.Double)
            BitConverter.TryWriteBytes(Buffer.AsSpan(h.Offset + index * 8, 8), value);
        else
            Write(name, (float)value, index);
    }

    public void Write(string name, int value, int index = 0)
    {
        if (!Layout.TryGet(name, out var h) || index >= h.Count) return;
        int off = h.Offset + index * VarHeader.SizeOf(h.Type);
        switch (h.Type)
        {
            case IrVarType.Int or IrVarType.BitField: BitConverter.TryWriteBytes(Buffer.AsSpan(off, 4), value); break;
            case IrVarType.Float: BitConverter.TryWriteBytes(Buffer.AsSpan(off, 4), (float)value); break;
            case IrVarType.Double: BitConverter.TryWriteBytes(Buffer.AsSpan(off, 8), (double)value); break;
            default: Buffer[off] = value != 0 ? (byte)1 : (byte)0; break;
        }
    }

    public void Write(string name, bool value, int index = 0) => Write(name, value ? 1 : 0, index);

    public TelemetryFrame Clone() => new(Layout, (byte[])Buffer.Clone()) { Tick = Tick };
}
