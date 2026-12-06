namespace ApexHUD.Core.RaceControl.Storage;

/// <summary>
/// CRC-32 (IEEE 802.3, reflected polynomial 0xEDB88320, initial value and final XOR 0xFFFFFFFF) of the journal batches
/// (06 §3). Written by hand: <c>System.IO.Hashing</c> is a NuGet package and the app has none (AGENTS.md §6).
/// Check value: <c>"123456789"</c> → <c>0xCBF43926</c>. Pure, thread-safe, allocation-free.
/// </summary>
public static class Crc32
{
    /// <summary>The reflected IEEE 802.3 polynomial.</summary>
    public const uint Polynomial = 0xEDB88320u;

    private static readonly uint[] Table = BuildTable();

    /// <summary>CRC-32 of <paramref name="data"/>.</summary>
    public static uint Compute(ReadOnlySpan<byte> data) => Append(0, data);

    /// <summary>
    /// Continues a CRC: <c>Append(Compute(a), b) == Compute(a + b)</c>. Start with 0 for an empty prefix.
    /// </summary>
    public static uint Append(uint crc, ReadOnlySpan<byte> data)
    {
        uint c = ~crc;
        foreach (byte b in data)
            c = Table[(c ^ b) & 0xFF] ^ (c >> 8);
        return ~c;
    }

    private static uint[] BuildTable()
    {
        var t = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++)
                c = (c & 1) != 0 ? Polynomial ^ (c >> 1) : c >> 1;
            t[n] = c;
        }
        return t;
    }
}
