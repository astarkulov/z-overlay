using System.IO;
using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.RaceControl.Storage;
using Xunit;
using static ApexHUD.Tests.RaceControl.Storage.JournalKit;

namespace ApexHUD.Tests.RaceControl.Storage;

/// <summary>
/// STOR-01, amendment D (06 §14.3): the journal is read as untrusted input. T-STOR-11 — length fields, <c>count</c>,
/// overflow; T-STOR-12 — format versions and unknown event kinds. Every file here is built by hand from the byte layout
/// of 06 §3 (<see cref="JournalKit.SegmentHeader"/>, <see cref="JournalKit.Batch"/> with the reference CRC) and literal
/// JSON in the form of 06 §4; expected values are the limits of 06 §14.3. Every read also checks the file was not
/// changed. The allocation check runs in the <c>AllocationSensitive</c> collection (DL-020, QA-12).
/// </summary>
[Collection("AllocationSensitive")] // DL-020, QA-12: allocation assertions run without parallel tests
public class JournalLimitsTests
{
    private static string Flag(long s) =>
        "{\"s\":" + s + ",\"k\":\"RaceFlagChanged\",\"v\":1,\"t\":" + s + ".5,\"sn\":2,\"o\":\"Measured\",\"p\":{\"old\":0,\"new\":4,\"oldPhase\":\"Green\",\"newPhase\":\"Caution\"}}";

    private static string Arr(params string[] events) => "[" + string.Join(",", events) + "]";

    private static readonly byte[] Header1 = SegmentHeader(1, Timeline);
    private static readonly byte[] Good1 = Batch(1, 1, Arr(Flag(1)));

    /// <summary>Writes segment 1 from <paramref name="parts"/>, reads the line, and checks the file is unchanged.</summary>
    private static JournalReadResult Read(TempLine line, params byte[][] parts)
    {
        File.WriteAllBytes(line.Segment(1), Concat(parts));
        var before = Fingerprint(line.Segment(1));
        var r = JournalReader.ReadLine(line.Dir, Timeline);
        Assert.Equal(before, Fingerprint(line.Segment(1)));
        Assert.True(File.Exists(line.Segment(1)));
        return r;
    }

    private static void AssertStopsAfterGood(JournalReadResult r, JournalStopReason reason)
    {
        Assert.Equal(reason, r.StopReason);
        Assert.Equal(new long[] { 1 }, r.Events.Select(e => e.Seq));
        Assert.Equal(1, r.LastSeq);
        Assert.Equal(new JournalPosition(1, 32 + Good1.Length), r.StopPosition);
        Assert.Equal(32 + Good1.Length, r.Segments[0].ValidEnd);
    }

    // ================================================================ T-STOR-11: lengths

    [Theory]
    [InlineData(0u, JournalStopReason.BatchLengthOutOfRange)]                 // 0 < len
    [InlineData(12u, JournalStopReason.BatchLengthOutOfRange)]                // shorter than the 13-byte prefix
    [InlineData((1u << 20) + 1, JournalStopReason.BatchLengthOutOfRange)]     // > 1 MiB
    [InlineData(uint.MaxValue, JournalStopReason.BatchLengthOutOfRange)]
    [InlineData(1u << 20, JournalStopReason.BatchPastEndOfFile)]              // allowed size, but past the end of the file
    public void Batch_length_is_checked(uint length, JournalStopReason expected)
    {
        using var line = new TempLine();
        var r = Read(line, Header1, Good1, Batch(2, 1, Arr(Flag(2)), lengthOverride: length));
        AssertStopsAfterGood(r, expected);
    }

    [Fact]
    public void Length_one_byte_past_the_end_and_a_cut_batch_header_are_torn_tails()
    {
        using var line = new TempLine();
        byte[] b2 = Batch(2, 1, Arr(Flag(2)));
        AssertStopsAfterGood(Read(line, Header1, Good1, b2[..^1]), JournalStopReason.BatchPastEndOfFile);
        AssertStopsAfterGood(Read(line, Header1, Good1, b2[..8]), JournalStopReason.BatchPastEndOfFile);
        AssertStopsAfterGood(Read(line, Header1, Good1, Batch(2, 1, Arr(Flag(2)), lengthOverride: (uint)(b2.Length - 12 + 1))), JournalStopReason.BatchPastEndOfFile);
    }

    [Fact]
    public void A_huge_length_is_refused_without_allocating_it()
    {
        using var line = new TempLine();
        File.WriteAllBytes(line.Segment(1), Concat(Header1, Good1, Batch(2, 1, Arr(Flag(2)), lengthOverride: 0xFFFFFFF0u)));
        JournalReader.ReadLine(line.Dir); // warm-up: JIT, static tables
        long before = GC.GetAllocatedBytesForCurrentThread();
        var r = JournalReader.ReadLine(line.Dir);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(JournalStopReason.BatchLengthOutOfRange, r.StopReason);
        Assert.InRange(allocated, 0, 256 * 1024); // the claimed 4 GiB were never allocated (06 §14.3)
    }

    [Fact]
    public void Length_arithmetic_is_checked()
    {
        Assert.Equal(JournalFormat.BatchLengthCheck.PastEndOfFile, JournalFormat.CheckBatchLength(long.MaxValue - 5, 13, long.MaxValue));
        Assert.Equal(JournalFormat.BatchLengthCheck.Ok, JournalFormat.CheckBatchLength(32, 13, 32 + 12 + 13));
        Assert.Equal(JournalFormat.BatchLengthCheck.PastEndOfFile, JournalFormat.CheckBatchLength(32, 13, 32 + 12 + 12));
        Assert.Equal(JournalFormat.BatchLengthCheck.OutOfRange, JournalFormat.CheckBatchLength(32, 0, long.MaxValue));
        Assert.Equal(JournalFormat.BatchLengthCheck.Ok, JournalFormat.CheckBatchLength(32, 1u << 20, 32 + 12 + (1L << 20)));
    }

    [Fact]
    public void Wrong_magic_and_crc_end_the_valid_data()
    {
        using var line = new TempLine();
        AssertStopsAfterGood(Read(line, Header1, Good1, Batch(2, 1, Arr(Flag(2)), magic: 0x464A4353u)), JournalStopReason.BadBatchMagic);
        AssertStopsAfterGood(Read(line, Header1, Good1, Batch(2, 1, Arr(Flag(2)), crcOverride: 0x12345678u)), JournalStopReason.CrcMismatch);
        AssertStopsAfterGood(Read(line, Header1, Good1, new byte[64]), JournalStopReason.BadBatchMagic); // zero-filled tail
    }

    // ================================================================ T-STOR-11: count and Seq

    [Theory]
    [InlineData(0u, JournalStopReason.BadCount)]          // count ≥ 1
    [InlineData(65_537u, JournalStopReason.BadCount)]     // count ≤ 65 536
    [InlineData(65_536u, JournalStopReason.CountMismatch)] // allowed, but the array has one element
    [InlineData(2u, JournalStopReason.CountMismatch)]
    public void Count_is_checked(uint count, JournalStopReason expected)
    {
        using var line = new TempLine();
        AssertStopsAfterGood(Read(line, Header1, Good1, Batch(2, count, Arr(Flag(2)))), expected);
    }

    [Fact]
    public void More_elements_than_count_is_invalid()
    {
        using var line = new TempLine();
        AssertStopsAfterGood(Read(line, Header1, Good1, Batch(2, 1, Arr(Flag(2), Flag(3)))), JournalStopReason.CountMismatch);
    }

    [Theory]
    [InlineData(0UL)]                    // Seq starts at 1
    [InlineData(9_223_372_036_854_775_808UL)] // 2^63: does not fit in long
    [InlineData(9_223_372_036_854_775_807UL)] // long.MaxValue + count 1 overflows
    public void First_seq_must_fit_with_its_count(ulong firstSeq)
    {
        using var line = new TempLine();
        File.WriteAllBytes(line.Segment(1), Concat(Header1, Batch(firstSeq, 1, Arr(Flag(1)))));
        var r = JournalReader.ReadSegment(line.Segment(1)); // no expected Seq: the prefix check alone must refuse it
        Assert.Equal(JournalStopReason.SeqOverflow, r.StopReason);
        Assert.Empty(r.Events);
    }

    [Fact]
    public void The_line_starts_at_seq_1_and_batches_continue_it()
    {
        using var line = new TempLine();
        var r = Read(line, Header1, Batch(2, 1, Arr(Flag(2))));
        Assert.Equal(JournalStopReason.SeqGap, r.StopReason);
        Assert.Empty(r.Events);
        AssertStopsAfterGood(Read(line, Header1, Good1, Batch(3, 1, Arr(Flag(3)))), JournalStopReason.SeqGap);
        AssertStopsAfterGood(Read(line, Header1, Good1, Batch(1, 1, Arr(Flag(1)))), JournalStopReason.SeqGap); // repeated batch
    }

    [Fact]
    public void Event_seq_must_match_its_place_in_the_batch()
    {
        using var line = new TempLine();
        AssertStopsAfterGood(Read(line, Header1, Good1, Batch(2, 2, Arr(Flag(2), Flag(4)))), JournalStopReason.InvalidEvent);
        AssertStopsAfterGood(Read(line, Header1, Good1, Batch(2, 1, Arr("{\"k\":\"RaceFlagChanged\",\"v\":1,\"t\":2.5,\"o\":\"Measured\",\"p\":{}}"))), JournalStopReason.InvalidEvent);
    }

    [Fact]
    public void Unknown_encoding_is_refused()
    {
        using var line = new TempLine();
        AssertStopsAfterGood(Read(line, Header1, Good1, Batch(2, 1, Arr(Flag(2)), encoding: 2)), JournalStopReason.UnknownEncoding);
        AssertStopsAfterGood(Read(line, Header1, Good1, Batch(2, 1, Arr(Flag(2)), encoding: 0)), JournalStopReason.UnknownEncoding);
    }

    [Fact]
    public void Malformed_json_ends_the_valid_data()
    {
        using var line = new TempLine();
        string deep = string.Concat(Enumerable.Repeat("{\"a\":", 20)) + "1" + new string('}', 20);
        string[] bad =
        [
            "[" + Flag(2)[..20],                                   // cut JSON
            Arr(Flag(2)) + "x",                                    // trailing data
            Flag(2),                                               // not an array
            "[" + Flag(2).Replace("\"s\":2,", "\"s\":2,\"s\":2,") + "]", // duplicate property
            Arr(Flag(2).Replace("\"p\":{", "\"p\":{\"deep\":" + deep + ",")), // depth > 16
        ];
        foreach (string json in bad)
            AssertStopsAfterGood(Read(line, Header1, Good1, Batch(2, 1, json)), JournalStopReason.MalformedJson);
        AssertStopsAfterGood(Read(line, Header1, Good1, Batch(2, 1, "[null]")), JournalStopReason.InvalidEvent);
    }

    [Fact]
    public void Broken_events_of_known_kinds_invalidate_the_batch()
    {
        using var line = new TempLine();
        string[] bad =
        [
            Flag(2).Replace("\"sn\":2", "\"sn\":2,\"c\":64"),                 // CarIdx outside 0…63
            Flag(2).Replace("\"t\":2.5", "\"t\":\"NaN\""),                     // session time must be a number
            Flag(2).Replace("\"t\":2.5,", ""),                                 // no session time
            Flag(2).Replace("\"v\":1", "\"v\":0"),                             // no schema version 0
            Flag(2).Replace("\"Caution\"", "\"6\""),                           // numeric enum text
            Flag(2).Replace("\"Caution\"", "4"),                               // numeric enum
            Flag(2).Replace("\"Caution\"", "\"Green, Caution\""),             // combined names of a non-flags enum
            Flag(2).Replace("\"p\":{\"old\":0,\"new\":4,\"oldPhase\":\"Green\",\"newPhase\":\"Caution\"}", "\"p\":[1,2]"), // payload not an object
            "{\"s\":2,\"k\":\"EntryRegistered\",\"v\":1,\"t\":1,\"e\":0,\"c\":3,\"o\":\"Measured\",\"p\":{\"team\":0}}", // required attachment missing
        ];
        foreach (string ev in bad)
            AssertStopsAfterGood(Read(line, Header1, Good1, Batch(2, 1, Arr(ev))), JournalStopReason.InvalidEvent);
    }

    [Fact]
    public void Nothing_after_the_first_bad_batch_is_used()
    {
        using var line = new TempLine();
        var r = Read(line, Header1, Good1, Batch(2, 1, Arr(Flag(2)), crcOverride: 1), Batch(2, 1, Arr(Flag(2))), Batch(3, 1, Arr(Flag(3))));
        AssertStopsAfterGood(r, JournalStopReason.CrcMismatch);
        Assert.False(r.ViewOnly);
    }

    // ================================================================ T-STOR-12: versions

    [Fact]
    public void A_newer_segment_version_is_not_read_and_the_line_is_view_only()
    {
        using var line = new TempLine();
        var r = Read(line, SegmentHeader(1, Timeline, version: 2), Good1);
        Assert.Equal(JournalStopReason.UnsupportedVersion, r.StopReason);
        Assert.True(r.ViewOnly);
        Assert.Empty(r.Events);
        Assert.Equal(2, r.Segments[0].Version);

        var one = JournalReader.ReadSegment(line.Segment(1));
        Assert.True(one.ViewOnly);
        Assert.Empty(one.Events);
    }

    [Fact]
    public void A_newer_later_segment_keeps_the_earlier_ones_view_only()
    {
        using var line = new TempLine();
        File.WriteAllBytes(line.Segment(1), Concat(Header1, Good1));
        File.WriteAllBytes(line.Segment(2), Concat(SegmentHeader(2, Timeline, version: 7), Batch(2, 1, Arr(Flag(2)))));
        var before = Fingerprint(line.Segment(2));
        var r = JournalReader.ReadLine(line.Dir, Timeline);
        Assert.Equal(new long[] { 1 }, r.Events.Select(e => e.Seq));
        Assert.True(r.ViewOnly);
        Assert.Equal(JournalStopReason.UnsupportedVersion, r.StopReason);
        Assert.Equal(new JournalPosition(2, 32), r.StopPosition);
        Assert.Equal(before, Fingerprint(line.Segment(2)));
    }

    [Fact]
    public void Broken_segment_headers()
    {
        using var line = new TempLine();
        Assert.Equal(JournalStopReason.BadSegmentHeader, Read(line, SegmentHeader(1, Timeline, version: 0), Good1).StopReason);
        byte[] badMagic = SegmentHeader(1, Timeline);
        badMagic[0] = (byte)'X';
        Assert.Equal(JournalStopReason.BadSegmentHeader, Read(line, badMagic, Good1).StopReason);
        Assert.Equal(JournalStopReason.SegmentNumberMismatch, Read(line, SegmentHeader(2, Timeline), Good1).StopReason);
        Assert.Equal(JournalStopReason.TimelineMismatch, Read(line, SegmentHeader(1, Guid.NewGuid()), Good1).StopReason);
        Assert.Equal(JournalStopReason.TruncatedSegmentHeader, Read(line, Header1[..20]).StopReason);
        Assert.False(Read(line, SegmentHeader(1, Timeline, version: 0), Good1).ViewOnly);
    }

    [Fact]
    public void Segments_of_another_timeline_end_the_line()
    {
        using var line = new TempLine();
        File.WriteAllBytes(line.Segment(1), Concat(Header1, Good1));
        File.WriteAllBytes(line.Segment(2), Concat(SegmentHeader(2, Guid.NewGuid()), Batch(2, 1, Arr(Flag(2)))));
        var r = JournalReader.ReadLine(line.Dir); // timeline taken from segment 1
        Assert.Equal(Timeline, r.TimelineId);
        Assert.Equal(JournalStopReason.TimelineMismatch, r.StopReason);
        Assert.Equal(new long[] { 1 }, r.Events.Select(e => e.Seq));
    }

    // ================================================================ T-STOR-12: unknown kinds and fields

    [Fact]
    public void Unknown_kinds_and_newer_schemas_are_skipped_and_counted()
    {
        using var line = new TempLine();
        string future = "{\"s\":2,\"k\":\"FutureKind\",\"v\":1,\"t\":7.25,\"sn\":2,\"o\":\"Measured\",\"p\":{\"whatever\":[1,2,3]}}";
        string newer = Flag(3).Replace("\"v\":1", "\"v\":2");
        string numericKind = Flag(4).Replace("\"RaceFlagChanged\"", "\"6\"");
        string origin = Flag(5).Replace("\"Measured\"", "\"Telepathic\"");
        string quality = Flag(6).Replace("\"o\":", "\"q\":[\"Interpolated\",\"Psychic\"],\"o\":");
        var r = Read(line, Header1, Good1, Batch(2, 5, Arr(future, newer, numericKind, origin, quality)), Batch(7, 1, Arr(Flag(7))));

        Assert.Equal(JournalStopReason.None, r.StopReason);
        Assert.Equal(new long[] { 1, 7 }, r.Events.Select(e => e.Seq));
        Assert.Equal(7, r.LastSeq); // skipped events still hold their Seq
        Assert.Equal(5, r.SkippedUnknown);
        Assert.Equal(new SkippedJournalEvent(2, "FutureKind", 1, 7.25), r.Skipped[0]);
        Assert.Equal(new SkippedJournalEvent(3, "RaceFlagChanged", 2, 3.5), r.Skipped[1]);
        Assert.Equal(new long[] { 2, 3, 4, 5, 6 }, r.Skipped.Select(s => s.Seq));
    }

    [Fact]
    public void Unknown_fields_are_ignored_and_missing_ones_get_the_defaults()
    {
        using var line = new TempLine();
        string extra = Flag(1).Replace("\"p\":{", "\"future\":{\"x\":1},\"p\":{\"later\":\"y\",");
        string minimal = "{\"s\":2,\"k\":\"LapCompleted\",\"v\":1,\"t\":10}";
        var r = Read(line, Header1, Batch(1, 2, Arr(extra, minimal)));
        Assert.Equal(JournalStopReason.None, r.StopReason);
        Assert.Equal(2, r.Events.Count);
        Assert.Equal(RacePhase.Caution, r.Events[0].PayloadAs<RaceFlagChangedPayload>().NewPhase);

        var m = r.Events[1];
        Assert.Equal(new RaceEventHeader(2, 0, RaceEventKind.LapCompleted, 1, 10.0, 0, -1, -1, ValueOrigin.Unknown, EventQuality.None), m.Header);
        var p = m.PayloadAs<LapCompletedPayload>();
        Assert.True(double.IsNaN(p.CrossingTime));
        Assert.True(double.IsNaN(p.LapTime));
        Assert.True(double.IsNaN(p.FuelUsedLiters));
        Assert.Equal(0, p.LapNumber);
        Assert.Equal(-1, p.DriverId);
        Assert.Equal(LapTimeSource.Unknown, p.Source);
        Assert.Equal(LapFlags.None, p.Flags);
    }
}
