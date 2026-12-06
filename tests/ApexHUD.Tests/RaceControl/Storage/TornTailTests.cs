using System.Collections.Immutable;
using System.IO;
using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.RaceControl.Storage;
using Xunit;

namespace ApexHUD.Tests.RaceControl.Storage;

/// <summary>
/// STOR-01, T-STOR-02 (06 §1.1, §3, AC-H-01): 300 torn and damaged tails → the reader returns exactly the expected
/// prefix. Oracle (12 §3, (в)): the batch boundaries are the file sizes observed on disk after each flush of the writer
/// (<see cref="FileInfo.Length"/>), cross-checked by the hand-written walker; the expected prefix of a case is "every
/// batch that ends at or before the first damaged byte" — computed from the offset and those boundaries only, never by
/// the reader. Every case also checks that the reader left the file exactly as it was (06 §14.3: the reader never cuts).
/// </summary>
public class TornTailTests
{
    private const int Batches = 60;

    private sealed record BaseJournal(byte[] Bytes, long[] Boundaries, long[] LastSeqAt, List<RaceEvent> Events);

    /// <summary>
    /// A synthetic journal of 60 batches with 1…5 events each, mixed kinds and sizes. <c>Boundaries[i]</c> is the end of
    /// batch <c>i</c> (<c>Boundaries[0]</c> = 32, the header); <c>LastSeqAt[i]</c> the last <c>Seq</c> in batches 1…i.
    /// </summary>
    private static BaseJournal BuildBase(TempLine line)
    {
        var rng = new Random(20261206);
        var events = new List<RaceEvent>();
        var boundaries = new long[Batches + 1];
        var lastSeq = new long[Batches + 1];
        boundaries[0] = 32;
        long seq = 1;
        double t = 50_000;
        using (var w = JournalWriter.CreateNew(line.Dir, JournalKit.Timeline, new JournalWriterOptions { Time = new FakeTime() }))
        {
            for (int b = 1; b <= Batches; b++)
            {
                int count = rng.Next(1, 6);
                for (int i = 0; i < count; i++)
                {
                    t += rng.NextDouble() * 30;
                    RaceEvent e = (rng.Next(4)) switch
                    {
                        0 => JournalKit.Flag(seq, t, (uint)rng.Next()),
                        1 => JournalKit.Lap(seq, t, entry: rng.Next(0, 60), lap: rng.Next(1, 900)),
                        2 => RaceEvent.Create(seq, RaceEventKind.ResultsSnapshotObserved, t, 2, -1, -1, ValueOrigin.Measured, EventQuality.None,
                            new ResultsSnapshotPayload { SessionInfoVersion = b, RowCount = 3 },
                            new ResultsSnapshot(b, ImmutableArray.Create(
                                new ResultsRow { CarIdx = 1, Position = 1, LapsComplete = b },
                                new ResultsRow { CarIdx = 2, Position = 2, LapsComplete = b, LastLapTime = 101.5 },
                                new ResultsRow { CarIdx = 3, Position = 3 }))),
                        _ => JournalKit.Gap(seq, t - 5, t, GapReason.SourceStale),
                    };
                    events.Add(e);
                    Assert.False(w.Append(e).HasFailed);
                    seq++;
                }
                Assert.Equal(seq - 1, w.Flush().DurableLastSeq);
                boundaries[b] = new FileInfo(line.Segment(1)).Length; // observed on disk
                lastSeq[b] = seq - 1;
            }
        }
        byte[] bytes = File.ReadAllBytes(line.Segment(1));

        // Cross-check of the oracle with the hand-written walker (06 §3 layout, reference CRC).
        var walked = JournalKit.WalkBatches(bytes);
        Assert.Equal(Batches, walked.Count);
        for (int b = 1; b <= Batches; b++)
        {
            Assert.Equal(boundaries[b - 1], walked[b - 1].Offset);
            Assert.Equal(boundaries[b], walked[b - 1].Offset + 12 + walked[b - 1].Length);
            Assert.Equal((ulong)(lastSeq[b - 1] + 1), walked[b - 1].FirstSeq);
        }
        Assert.Equal(bytes.Length, boundaries[Batches]);
        return new BaseJournal(bytes, boundaries, lastSeq, events);
    }

    private enum Damage { Truncate, FlipByte, AppendGarbage, ZeroTail }

    private sealed record Case(int Number, Damage Kind, long Offset, byte[] Bytes);

    /// <summary>The 300 cases: 100 truncations, 100 byte flips, 50 garbage tails, 50 zero-filled tails.</summary>
    private static List<Case> Cases(BaseJournal b)
    {
        var rng = new Random(424242);
        int len = b.Bytes.Length;
        var cases = new List<Case>();
        int n = 0;

        // Truncations: some exactly at, one before and one after boundaries; some inside the segment header; the rest random.
        var cuts = new List<long> { 0, 1, 31, 32, 33, len - 1, len };
        for (int i = 0; i < 12; i++)
        {
            long bd = b.Boundaries[rng.Next(1, Batches + 1)];
            cuts.Add(bd);
            cuts.Add(bd - 1);
            cuts.Add(Math.Min(len, bd + 1));
        }
        while (cuts.Count < 100) cuts.Add(rng.NextInt64(0, len + 1));
        foreach (long x in cuts) cases.Add(new Case(++n, Damage.Truncate, x, b.Bytes[..(int)x]));

        // Byte flips anywhere after the segment header (header magic, length, CRC, prefix and JSON all included).
        for (int i = 0; i < 100; i++)
        {
            long p = i < 10 ? b.Boundaries[rng.Next(0, Batches)] + i % 12 : rng.NextInt64(32, len); // first 10: inside a batch header
            var bytes = (byte[])b.Bytes.Clone();
            bytes[p] ^= (byte)rng.Next(1, 256);
            cases.Add(new Case(++n, Damage.FlipByte, p, bytes));
        }

        // Garbage appended after the last batch (a crashed writer of random bytes).
        for (int i = 0; i < 50; i++)
        {
            var garbage = new byte[rng.Next(1, 3000)];
            rng.NextBytes(garbage);
            cases.Add(new Case(++n, Damage.AppendGarbage, len, JournalKit.Concat(b.Bytes, garbage)));
        }

        // Zero-filled tail from a random offset, sometimes longer than the file (the OS extended it with zeros).
        for (int i = 0; i < 50; i++)
        {
            long p = rng.NextInt64(32, len + 1);
            int extra = i % 2 == 0 ? 0 : rng.Next(1, 4096);
            var bytes = new byte[Math.Max(len + extra, (int)p + 12)]; // always at least one zero batch header
            Array.Copy(b.Bytes, bytes, p);
            cases.Add(new Case(++n, Damage.ZeroTail, p, bytes));
        }
        return cases;
    }

    [Fact]
    public void Three_hundred_damaged_tails_give_the_expected_prefix()
    {
        using var line = new TempLine();
        var b = BuildBase(line);
        var cases = Cases(b);
        Assert.Equal(300, cases.Count);
        Assert.Equal(100, cases.Count(c => c.Kind == Damage.Truncate));
        Assert.Equal(100, cases.Count(c => c.Kind == Damage.FlipByte));

        var failures = new List<string>();
        foreach (var c in cases)
        {
            string dir = Path.Combine(line.Dir, "case-" + c.Number.ToString("D3"));
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, JournalFormat.SegmentFileName(1));
            File.WriteAllBytes(path, c.Bytes);
            var before = JournalKit.Fingerprint(path);

            // Oracle: complete batches that end at or before the first damaged byte.
            int k = 0;
            while (k < Batches && b.Boundaries[k + 1] <= c.Offset) k++;
            long expectedLastSeq = b.LastSeqAt[k];
            long expectedValidEnd = c.Offset < 32 ? 0 : b.Boundaries[k];
            bool expectDamage = c.Kind != Damage.Truncate || c.Offset != b.Boundaries[k] || c.Offset < 32;

            var read = JournalReader.ReadLine(dir, JournalKit.Timeline);
            var seg = read.Segments.Single();
            var seqs = read.Events.Select(e => e.Seq).ToArray();
            string? problem =
                read.LastSeq != expectedLastSeq ? $"LastSeq {read.LastSeq} ≠ {expectedLastSeq}" :
                !seqs.SequenceEqual(Enumerable.Range(1, (int)expectedLastSeq).Select(i => (long)i)) ? "Seq not 1…k" :
                seg.ValidEnd != expectedValidEnd ? $"ValidEnd {seg.ValidEnd} ≠ {expectedValidEnd}" :
                (read.StopReason != JournalStopReason.None) != expectDamage ? $"StopReason {read.StopReason}" :
                c.Offset < 32 && read.StopReason != JournalStopReason.TruncatedSegmentHeader ? $"header cut → {read.StopReason}" :
                c.Kind == Damage.ZeroTail && c.Offset == b.Boundaries[k] && read.StopReason != JournalStopReason.BadBatchMagic ? $"zero tail → {read.StopReason}" :
                JournalKit.Fingerprint(path) != before ? "the reader changed the file" :
                null;
            if (problem is not null) failures.Add($"case {c.Number} {c.Kind} @{c.Offset}: {problem}");
            else
                for (int i = 0; i < read.Events.Count; i++) JournalKit.AssertSame(b.Events[i], read.Events[i]);
        }
        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }

    [Fact]
    public void Every_cut_inside_one_batch_drops_exactly_that_batch()
    {
        // Exhaustive over one batch: each truncation point between two boundaries keeps the batches before it.
        using var line = new TempLine();
        var b = BuildBase(line);
        int batch = 30;
        string dir = Path.Combine(line.Dir, "cuts");
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, JournalFormat.SegmentFileName(1));
        for (long x = b.Boundaries[batch - 1]; x <= b.Boundaries[batch]; x++)
        {
            File.WriteAllBytes(path, b.Bytes[..(int)x]);
            var read = JournalReader.ReadLine(dir);
            long expected = x == b.Boundaries[batch] ? b.LastSeqAt[batch] : b.LastSeqAt[batch - 1];
            Assert.Equal(expected, read.LastSeq);
            Assert.Equal(x == b.Boundaries[batch - 1] || x == b.Boundaries[batch], read.StopReason == JournalStopReason.None);
        }
    }
}
