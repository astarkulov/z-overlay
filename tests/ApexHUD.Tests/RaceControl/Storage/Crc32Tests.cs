using System.IO;
using System.Text;
using ApexHUD.Core.RaceControl.Storage;
using Xunit;

namespace ApexHUD.Tests.RaceControl.Storage;

/// <summary>
/// STOR-01, T-STOR-01: hand-written CRC-32 (06 §3). Oracles (12 §3): (а) published check values — "123456789" →
/// CBF43926 (06 §3) and the widely published IEEE CRC-32 values of "a" and of the "quick brown fox" pangram; (г) an
/// independent bit-by-bit implementation (<see cref="JournalKit.ReferenceCrc32"/>, no table) on random data.
/// </summary>
public class Crc32Tests
{
    [Fact]
    public void Check_value_of_123456789_is_CBF43926()
    {
        Assert.Equal(0xCBF43926u, Crc32.Compute("123456789"u8)); // 06 §3
    }

    [Fact]
    public void Published_values()
    {
        Assert.Equal(0x00000000u, Crc32.Compute(ReadOnlySpan<byte>.Empty));
        Assert.Equal(0xE8B7BE43u, Crc32.Compute("a"u8));
        Assert.Equal(0x414FA339u, Crc32.Compute("The quick brown fox jumps over the lazy dog"u8));
    }

    [Fact]
    public void Polynomial_is_the_reflected_IEEE_one()
    {
        Assert.Equal(0xEDB88320u, Crc32.Polynomial);
    }

    [Fact]
    public void Matches_an_independent_bitwise_implementation()
    {
        var rng = new Random(20261206);
        for (int n = 0; n < 200; n++)
        {
            var data = new byte[rng.Next(0, 3000)];
            rng.NextBytes(data);
            Assert.Equal(JournalKit.ReferenceCrc32(data), Crc32.Compute(data));
        }
    }

    [Fact]
    public void Append_continues_a_crc()
    {
        var rng = new Random(7);
        var data = new byte[1000];
        rng.NextBytes(data);
        for (int split = 0; split <= data.Length; split += 37)
            Assert.Equal(Crc32.Compute(data), Crc32.Append(Crc32.Compute(data.AsSpan(0, split)), data.AsSpan(split)));
    }

    [Fact]
    public void Detects_every_single_bit_flip()
    {
        byte[] data = Encoding.ASCII.GetBytes("RCJF journal batch payload for the flip test");
        uint good = Crc32.Compute(data);
        for (int i = 0; i < data.Length * 8; i++)
        {
            data[i / 8] ^= (byte)(1 << (i % 8));
            Assert.NotEqual(good, Crc32.Compute(data));
            data[i / 8] ^= (byte)(1 << (i % 8));
        }
    }

    [Fact]
    public void No_NuGet_hashing_package_in_the_app()
    {
        string csproj = File.ReadAllText(Path.Combine(Compliance.SourceScanner.RepoRoot, "ApexHUD.csproj"));
        Assert.DoesNotContain("PackageReference", csproj, StringComparison.Ordinal);
        Assert.DoesNotContain("System.IO.Hashing", csproj, StringComparison.Ordinal);
    }
}
