using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using ApexHUD.Core.RaceControl.Contracts;

namespace ApexHUD.Core.RaceControl.Storage;

/// <summary>
/// Byte layout of the event journal <c>.rcj</c> (06 §3) and its limits (06 §7, 06 §14.3). Little-endian throughout.
/// <code>
/// segment header, 32 B : "AHRCJ\0\0\0" (8) | format version u16 = 1 | flags u16 | segment number u32 | TimelineId (16)
/// batch header,   12 B : magic u32 0x464A4352 ("RCJF") | payload length u32 | CRC-32 of the payload u32
/// batch payload, ≤ 1 MiB: firstSeq u64 | count u32 | encoding u8 (1 = UTF-8 JSON) | JSON array of events (06 §4)
/// </code>
/// A batch is the unit of atomicity: all of it or nothing (06 §7). Pure helpers, no IO.
/// </summary>
public static class JournalFormat
{
    /// <summary>Segment magic <c>"AHRCJ\0\0\0"</c>.</summary>
    public static ReadOnlySpan<byte> SegmentMagic => "AHRCJ\0\0\0"u8;

    /// <summary>Format version written by this build. A reader refuses a newer version (06 §10, §14.3).</summary>
    public const ushort CurrentVersion = 1;

    /// <summary>Segment header size (06 §3); equals <see cref="JournalPosition.SegmentHeaderBytes"/>.</summary>
    public const int SegmentHeaderBytes = JournalPosition.SegmentHeaderBytes;

    /// <summary>Batch magic, bytes <c>"RCJF"</c> read as a little-endian u32.</summary>
    public const uint BatchMagic = 0x464A4352u;

    /// <summary>Batch header size: magic, payload length, CRC (06 §3).</summary>
    public const int BatchHeaderBytes = 12;

    /// <summary>Fixed part of the payload before the JSON: firstSeq u64, count u32, encoding u8.</summary>
    public const int PayloadPrefixBytes = 13;

    /// <summary>Largest payload of one batch: 1 MiB (06 §3, §14.3).</summary>
    public const int MaxPayloadBytes = 1 << 20;

    /// <summary>Most events in one batch (06 §14.3).</summary>
    public const int MaxEventsPerBatch = 65_536;

    /// <summary>Payload encoding: UTF-8 JSON array (06 §3).</summary>
    public const byte EncodingUtf8Json = 1;

    /// <summary>Automatic events are flushed at this many pending events (06 §7).</summary>
    public const int AutoBatchEvents = 256;

    /// <summary>Automatic events are flushed at most this long after the oldest pending one (06 §7).</summary>
    public static readonly TimeSpan AutoFlushInterval = TimeSpan.FromSeconds(1);

    /// <summary>A new segment starts at 64 MiB (06 §3).</summary>
    public const long MaxSegmentBytes = 64L << 20;

    /// <summary>... or after 6 h of session time (06 §3).</summary>
    public const double MaxSegmentSessionSeconds = 6 * 3600;

    /// <summary>One timeline holds at most 2 GiB of journal (06 §14.3).</summary>
    public const long MaxLineBytes = 2L << 30;

    /// <summary>Largest segment number the six-digit file name can hold.</summary>
    public const uint MaxSegmentNumber = 999_999;

    /// <summary>File name of segment <paramref name="number"/>: <c>events-000001.rcj</c> (06 §2).</summary>
    public static string SegmentFileName(uint number)
    {
        if (number < 1 || number > MaxSegmentNumber) throw new ArgumentOutOfRangeException(nameof(number));
        return "events-" + number.ToString("D6", CultureInfo.InvariantCulture) + ".rcj";
    }

    /// <summary>Search pattern of the segment files in a timeline folder.</summary>
    public const string SegmentSearchPattern = "events-*.rcj";

    /// <summary>
    /// Parses a segment file name of the exact form <c>events-NNNNNN.rcj</c> (six digits, 1…999999). Anything else
    /// (other names, signs, spaces, more digits) is not a segment.
    /// </summary>
    public static bool TryParseSegmentFileName(string fileName, out uint number)
    {
        number = 0;
        if (fileName is null || fileName.Length != 17) return false;
        if (!fileName.StartsWith("events-", StringComparison.Ordinal) || !fileName.EndsWith(".rcj", StringComparison.Ordinal)) return false;
        uint n = 0;
        for (int i = 7; i < 13; i++)
        {
            char ch = fileName[i];
            if (ch < '0' || ch > '9') return false;
            n = n * 10 + (uint)(ch - '0');
        }
        if (n < 1) return false;
        number = n;
        return true;
    }

    /// <summary>
    /// Segments of a timeline folder sorted by number (only exact <c>events-NNNNNN.rcj</c> names). Reads directory
    /// metadata only.
    /// </summary>
    public static IReadOnlyList<(uint Number, string Path)> ListSegments(string lineDirectory)
    {
        ArgumentException.ThrowIfNullOrEmpty(lineDirectory);
        var list = new List<(uint, string)>();
        if (!Directory.Exists(lineDirectory)) return list;
        foreach (string path in Directory.EnumerateFiles(lineDirectory, SegmentSearchPattern, SearchOption.TopDirectoryOnly))
            if (TryParseSegmentFileName(Path.GetFileName(path), out uint n)) list.Add((n, path));
        list.Sort((a, b) => a.Item1.CompareTo(b.Item1));
        return list;
    }

    /// <summary>Writes the 32-byte segment header (06 §3) for <paramref name="segment"/> of <paramref name="timelineId"/>.</summary>
    public static void WriteSegmentHeader(Span<byte> destination, uint segment, Guid timelineId, ushort version = CurrentVersion, ushort flags = 0)
    {
        if (destination.Length < SegmentHeaderBytes) throw new ArgumentException("needs 32 bytes", nameof(destination));
        SegmentMagic.CopyTo(destination);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[8..], version);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[10..], flags);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[12..], segment);
        if (!timelineId.TryWriteBytes(destination.Slice(16, 16))) throw new InvalidOperationException("Guid write failed");
    }

    /// <summary>Fields of a segment header as stored; <see cref="TryReadSegmentHeader"/> checks only the magic.</summary>
    public readonly record struct SegmentHeader(ushort Version, ushort Flags, uint Segment, Guid TimelineId);

    /// <summary>Reads a segment header; false when it is shorter than 32 bytes or the magic differs.</summary>
    public static bool TryReadSegmentHeader(ReadOnlySpan<byte> source, out SegmentHeader header)
    {
        header = default;
        if (source.Length < SegmentHeaderBytes || !source[..8].SequenceEqual(SegmentMagic)) return false;
        header = new SegmentHeader(
            BinaryPrimitives.ReadUInt16LittleEndian(source[8..]),
            BinaryPrimitives.ReadUInt16LittleEndian(source[10..]),
            BinaryPrimitives.ReadUInt32LittleEndian(source[12..]),
            new Guid(source.Slice(16, 16)));
        return true;
    }

    /// <summary>Writes a batch header for <paramref name="payload"/>: magic, length, CRC-32 of the payload.</summary>
    public static void WriteBatchHeader(Span<byte> destination, ReadOnlySpan<byte> payload)
    {
        if (destination.Length < BatchHeaderBytes) throw new ArgumentException("needs 12 bytes", nameof(destination));
        BinaryPrimitives.WriteUInt32LittleEndian(destination, BatchMagic);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[4..], (uint)payload.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[8..], Crc32.Compute(payload));
    }

    /// <summary>Writes the 13-byte payload prefix: firstSeq, count, encoding.</summary>
    public static void WritePayloadPrefix(Span<byte> destination, long firstSeq, int count, byte encoding = EncodingUtf8Json)
    {
        if (destination.Length < PayloadPrefixBytes) throw new ArgumentException("needs 13 bytes", nameof(destination));
        if (firstSeq < 1) throw new ArgumentOutOfRangeException(nameof(firstSeq));
        if (count < 1 || count > MaxEventsPerBatch) throw new ArgumentOutOfRangeException(nameof(count));
        BinaryPrimitives.WriteUInt64LittleEndian(destination, (ulong)firstSeq);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[8..], (uint)count);
        destination[12] = encoding;
    }

    /// <summary>
    /// Checks a batch length before anything is allocated (06 §14.3): <c>13 ≤ len ≤ 1 MiB</c> (the payload must hold
    /// its own prefix, so 0 &lt; len) and <c>offset + 12 + len ≤ fileLength</c>, all in checked <c>long</c> arithmetic.
    /// </summary>
    public static BatchLengthCheck CheckBatchLength(long offset, uint length, long fileLength)
    {
        if (length < PayloadPrefixBytes || length > MaxPayloadBytes) return BatchLengthCheck.OutOfRange;
        try
        {
            long end = checked(offset + BatchHeaderBytes + (long)length);
            return end <= fileLength ? BatchLengthCheck.Ok : BatchLengthCheck.PastEndOfFile;
        }
        catch (OverflowException)
        {
            return BatchLengthCheck.PastEndOfFile;
        }
    }

    /// <summary>
    /// Checks the payload prefix (06 §14.3): firstSeq ≥ 1 and fits in <c>long</c>, <c>1 ≤ count ≤ 65 536</c>,
    /// <c>firstSeq + count</c> without overflow, encoding known. Returns the parsed values when valid.
    /// </summary>
    public static PrefixCheck CheckPayloadPrefix(ReadOnlySpan<byte> payload, out long firstSeq, out int count)
    {
        firstSeq = 0;
        count = 0;
        if (payload.Length < PayloadPrefixBytes) return PrefixCheck.BadCount;
        ulong rawFirst = BinaryPrimitives.ReadUInt64LittleEndian(payload);
        uint rawCount = BinaryPrimitives.ReadUInt32LittleEndian(payload[8..]);
        byte encoding = payload[12];
        if (rawCount < 1 || rawCount > MaxEventsPerBatch) return PrefixCheck.BadCount;
        if (rawFirst < 1 || rawFirst > long.MaxValue) return PrefixCheck.SeqOverflow;
        try
        {
            _ = checked((long)rawFirst + (long)rawCount);
        }
        catch (OverflowException)
        {
            return PrefixCheck.SeqOverflow;
        }
        if (encoding != EncodingUtf8Json) return PrefixCheck.UnknownEncoding;
        firstSeq = (long)rawFirst;
        count = (int)rawCount;
        return PrefixCheck.Ok;
    }

    /// <summary>Result of <see cref="CheckBatchLength"/>.</summary>
    public enum BatchLengthCheck : byte
    {
        Ok = 0,
        OutOfRange = 1,
        PastEndOfFile = 2,
    }

    /// <summary>Result of <see cref="CheckPayloadPrefix"/>.</summary>
    public enum PrefixCheck : byte
    {
        Ok = 0,
        BadCount = 1,
        SeqOverflow = 2,
        UnknownEncoding = 3,
    }
}
