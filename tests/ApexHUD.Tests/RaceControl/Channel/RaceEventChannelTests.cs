using System.Diagnostics;
using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.RaceControl.Extraction;
using ApexHUD.Core.Telemetry;
using ApexHUD.Core.Telemetry.Simulation;
using Xunit;

namespace ApexHUD.Tests.RaceControl.Channel;

/// <summary>
/// TEL-01: <see cref="RaceEventChannel"/> (05 §7.1, §7.2, §7.5, §12). T-CHAN-01…08, SC-16 and SC-23 at channel level.
/// Oracles (12 §3): (в) invariants — every offered draft is accounted exactly once (delivered, or inside exactly one
/// marker / final gap); the reader's continuity rule (<see cref="SeqChecker"/>); and hand-computed literals for small rings.
/// Expected values are never taken from the channel itself.
/// </summary>
[Collection("AllocationSensitive")] // DL-020, QA-12: zero-allocation assertions run without parallel tests
public class RaceEventChannelTests
{
    private const int Small = 16; // SC-16: ring of 16 slots

    // Data draft number i: payload NewFlags = i, so the test knows which offered draft arrived.
    private static RaceEventDraft Data(uint id, double sessionTime, long generation = 0, int sessionNum = 2) =>
        RaceEventDraft.Create(RaceEventKind.RaceFlagChanged, sessionTime, sessionNum, -1, -1, ValueOrigin.Measured,
            EventQuality.None, new RaceFlagChangedPayload { NewFlags = id },
            source: new RaceEventSource(generation, 1, 0, HistorySpace.Live, ReplayMode.NotReplay));

    private static uint IdOf(in RaceEventDraft d) => d.PayloadAs<RaceFlagChangedPayload>().NewFlags;

    private static bool IsMarker(in RaceEventDraft d) => d.Kind == RaceEventKind.TelemetryGapDetected;

    private static TelemetryGapPayload GapOf(in RaceEventDraft d) => d.PayloadAs<TelemetryGapPayload>();

    private static List<RaceEventDraft> DrainAll(RaceEventChannel ch, int chunk = 64)
    {
        var list = new List<RaceEventDraft>();
        var buf = new RaceEventDraft[chunk];
        int n;
        while ((n = ch.Drain(buf)) > 0)
            for (int i = 0; i < n; i++) list.Add(buf[i]);
        return list;
    }

    private static List<RaceEventDraft> DrainExactly(RaceEventChannel ch, int count)
    {
        var buf = new RaceEventDraft[count];
        int n = ch.Drain(buf);
        Assert.Equal(count, n);
        return buf.ToList();
    }

    /// <summary>
    /// Independent reader of 05 §7.1 ("a jump without a marker is a gap"), written from the documented rule:
    /// a data draft has ExtractorSeq = expected; a marker has From = expected, ExtractorSeq = To and Dropped = To − From + 1;
    /// expected then moves past it. Also checks that a marker belongs to the generation of the drafts it stands between.
    /// </summary>
    private sealed class SeqChecker
    {
        public uint Expected = 1;
        public ulong Delivered;
        public ulong DroppedInMarkers;
        public int Markers;
        public readonly List<TelemetryGapPayload> Gaps = new();

        public void Feed(in RaceEventDraft d)
        {
            if (IsMarker(d))
            {
                var g = GapOf(d);
                Assert.Equal(GapReason.ChannelOverflow, g.Reason);
                Assert.Equal(Expected, g.FromExtractorSeq);
                Assert.Equal(g.ToExtractorSeq, d.Header.ExtractorSeq);
                Assert.Equal((ulong)(g.ToExtractorSeq - g.FromExtractorSeq) + 1, g.Dropped);
                Assert.Equal(g.SourceGeneration, d.Source.SourceGeneration);
                Assert.True(g.FromSessionTime <= g.ToSessionTime);
                Expected = g.ToExtractorSeq + 1;
                DroppedInMarkers += g.Dropped;
                Markers++;
                Gaps.Add(g);
            }
            else
            {
                Assert.Equal(Expected, d.Header.ExtractorSeq);
                Expected++;
                Delivered++;
            }
        }

        public void FeedFinal(in AccumulatedGap g)
        {
            Assert.Equal(Expected, g.FromExtractorSeq);
            Assert.Equal((ulong)(g.ToExtractorSeq - g.FromExtractorSeq) + 1, g.Dropped);
            Expected = g.ToExtractorSeq + 1;
            DroppedInMarkers += g.Dropped;
        }
    }

    /// <summary>Reader thread whose assertion failures are reported on the test thread (not as a host crash).</summary>
    private sealed class ReaderThread
    {
        private readonly Thread _thread;
        private Exception? _error;

        public ReaderThread(Action body)
        {
            _thread = new Thread(() =>
            {
                try { body(); }
                catch (Exception ex) { _error = ex; }
            }) { IsBackground = true, Name = "RaceEventChannelTests-reader" };
            _thread.Start();
        }

        public void Join()
        {
            Assert.True(_thread.Join(TimeSpan.FromSeconds(60)), "reader did not finish");
            if (_error != null) throw new Xunit.Sdk.XunitException("reader failed: " + _error);
        }
    }

    // ================================================================ T-CHAN-01: SPSC, 10⁶ events, two threads

    [Fact]
    public void TChan01_Spsc_MillionEvents_PacedWriter_AllDeliveredInOrder()
    {
        const int N = 1_000_000;
        using var ch = new RaceEventChannel();
        Assert.Equal(8192, ch.Capacity); // 05 §7.1

        var received = new uint[N];
        var seqs = new uint[N];
        int got = 0;
        var reader = new ReaderThread(() =>
        {
            var buf = new RaceEventDraft[512];
            while (true)
            {
                int n = ch.Drain(buf);
                for (int i = 0; i < n; i++)
                {
                    received[got] = IdOf(buf[i]);
                    seqs[got] = buf[i].Header.ExtractorSeq;
                    got++;
                }
                if (n > 0) continue;
                if (ch.State.IsCompleted && ch.Count == 0) break;
                ch.DataAvailable.WaitOne(250);
            }
        });

        int refused = 0;
        for (uint i = 1; i <= N; i++)
        {
            // Test-side pacing (not the channel): wait for a free slot so that nothing is dropped.
            while (ch.Count >= ch.Capacity) Thread.SpinWait(20);
            if (!ch.TryWrite(Data(i, i * 0.001))) refused++;
        }
        ch.Complete();
        reader.Join();

        Assert.Equal(0, refused);
        Assert.Equal(0UL, ch.DroppedTotal);
        Assert.Equal(N, got);
        for (int k = 0; k < N; k++)
        {
            if (received[k] != (uint)(k + 1) || seqs[k] != (uint)(k + 1))
                Assert.Fail($"position {k}: id {received[k]}, seq {seqs[k]}, expected {k + 1}");
        }
        Assert.False(ch.TryTakeFinalGap(out _));
    }

    [Fact]
    public void TChan01_Spsc_MillionEvents_UnpacedWriter_EveryDraftAccountedOnce()
    {
        const int N = 1_000_000;
        using var ch = new RaceEventChannel(1024);
        var checker = new SeqChecker();
        uint lastId = 0;
        bool idsIncreasing = true;
        var reader = new ReaderThread(() =>
        {
            var buf = new RaceEventDraft[100];
            int rounds = 0;
            while (true)
            {
                int n = ch.Drain(buf);
                for (int i = 0; i < n; i++)
                {
                    checker.Feed(buf[i]);
                    if (!IsMarker(buf[i]))
                    {
                        uint id = IdOf(buf[i]);
                        if (id <= lastId) idsIncreasing = false;
                        lastId = id;
                    }
                }
                if (++rounds % 7 == 0) Thread.Yield(); // uneven reader speed
                if (n > 0) continue;
                if (ch.State.IsCompleted && ch.Count == 0) break;
                ch.DataAvailable.WaitOne(250);
            }
        });

        ulong refused = 0;
        for (uint i = 1; i <= N; i++)
            if (!ch.TryWrite(Data(i, i * 0.001))) refused++;
        ch.Complete();
        reader.Join();
        while (ch.TryTakeFinalGap(out var g)) checker.FeedFinal(g);

        Assert.True(idsIncreasing, "order of delivered drafts changed");
        Assert.Equal((ulong)N, checker.Delivered + checker.DroppedInMarkers); // nothing lost silently
        Assert.Equal(refused, ch.DroppedTotal);
        Assert.Equal(refused, checker.DroppedInMarkers);
        Assert.Equal((uint)N + 1, checker.Expected);
    }

    // ================================================================ T-CHAN-02: overflow → marker first

    [Fact]
    public void TChan02_Overflow_CountsAndWritesMarkerFirst()
    {
        using var ch = new RaceEventChannel(Small);
        for (uint i = 1; i <= 20; i++)
            Assert.Equal(i <= 16, ch.TryWrite(Data(i, i)));

        var s = ch.State;
        Assert.Equal(16, s.Count);
        Assert.Equal(20u, s.LastExtractorSeq);
        Assert.Equal(4UL, s.DroppedTotal);
        Assert.Equal(new AccumulatedGap(17, 20, 17.0, 20.0, 4, 0), s.PendingGap);

        var first = DrainExactly(ch, 16);
        for (int k = 0; k < 16; k++)
        {
            Assert.Equal((uint)(k + 1), IdOf(first[k]));
            Assert.Equal((uint)(k + 1), first[k].Header.ExtractorSeq);
        }

        Assert.True(ch.TryWrite(Data(21, 21)));
        var next = DrainAll(ch);
        Assert.Equal(2, next.Count);

        var m = next[0];
        Assert.Equal(RaceEventKind.TelemetryGapDetected, m.Kind);
        Assert.Equal(20u, m.Header.ExtractorSeq);
        Assert.Equal(17.0, m.Header.SessionTime); // header time = start of the gap
        Assert.Equal(-1, m.Header.EntryId);
        Assert.Equal(-1, m.Header.CarIdx);
        var g = GapOf(m);
        Assert.Equal(GapReason.ChannelOverflow, g.Reason);
        Assert.Equal(17u, g.FromExtractorSeq);
        Assert.Equal(20u, g.ToExtractorSeq);
        Assert.Equal(17.0, g.FromSessionTime);
        Assert.Equal(20.0, g.ToSessionTime);
        Assert.Equal(4UL, g.Dropped);

        Assert.Equal(21u, IdOf(next[1]));
        Assert.Equal(21u, next[1].Header.ExtractorSeq);
        Assert.True(ch.State.PendingGap.IsEmpty);
        Assert.Equal(4UL, ch.DroppedTotal);
    }

    [Fact]
    public void TChan02_MarkerNeedsTwoFreeSlots()
    {
        using var ch = new RaceEventChannel(Small);
        for (uint i = 1; i <= 16; i++) Assert.True(ch.TryWrite(Data(i, i)));
        Assert.False(ch.TryWrite(Data(17, 17)));   // full
        DrainExactly(ch, 1);                         // 1 free slot: marker fits, the draft would not
        Assert.False(ch.TryWrite(Data(18, 18)));   // 05 §7.1: ≥ 2 slots needed
        DrainExactly(ch, 1);                         // 2 free slots
        Assert.True(ch.TryWrite(Data(19, 19)));

        var rest = DrainAll(ch);
        Assert.Equal(14 + 2, rest.Count);
        for (int k = 0; k < 14; k++) Assert.Equal((uint)(k + 3), IdOf(rest[k]));
        var g = GapOf(rest[14]);
        Assert.Equal((17u, 18u, 2UL, 17.0, 18.0), (g.FromExtractorSeq, g.ToExtractorSeq, g.Dropped, g.FromSessionTime, g.ToSessionTime));
        Assert.Equal(19u, IdOf(rest[15]));
        Assert.Equal(19u, rest[15].Header.ExtractorSeq);
    }

    // ================================================================ T-CHAN-03: ExtractorSeq monotonic and continuous

    [Fact]
    public void TChan03_ExtractorSeq_MonotonicAndContinuesAcrossGenerationsAndReconnects()
    {
        using var ch = new RaceEventChannel(Small);
        var checker = new SeqChecker();
        for (uint i = 1; i <= 3; i++) ch.TryWrite(Data(i, i));
        ch.BeginGeneration(1); // new source / reconnection: numbering continues
        for (uint i = 4; i <= 5; i++) ch.TryWrite(Data(i, i, generation: 1));
        ch.AccountDropped(2, 5.5, 5.6); // seqs 6, 7 → marker immediately (room)
        ch.TryWrite(Data(8, 8, generation: 1));
        ch.BeginGeneration(2);
        ch.TryWrite(Data(9, 9, generation: 2));

        var all = DrainAll(ch);
        foreach (var d in all) checker.Feed(d);
        var seqs = all.Select(d => d.Header.ExtractorSeq).ToArray();
        Assert.Equal(new uint[] { 1, 2, 3, 4, 5, 7, 8, 9 }, seqs); // marker for 6..7 carries 7
        Assert.Equal(10u, checker.Expected);
        Assert.Equal(9u, ch.State.LastExtractorSeq);
        Assert.Equal(2L, ch.State.SourceGeneration);
        for (int k = 1; k < seqs.Length; k++) Assert.True(seqs[k] > seqs[k - 1]);
    }

    [Fact]
    public void TChan03_GenerationIsStampedOnMarkersNotReset()
    {
        using var ch = new RaceEventChannel(Small);
        ch.BeginGeneration(7);
        ch.BeginGeneration(7); // same generation: no-op
        Assert.Equal(7L, ch.State.SourceGeneration);
        Assert.Equal(AccumulatedGap.Empty(7), ch.State.PendingGap);
        Assert.Equal(0u, ch.State.LastExtractorSeq);
    }

    // ================================================================ T-CHAN-04: TryWrite never blocks, no allocation

    [Fact]
    public void TChan04_TryWrite_OnFullRingWithoutReader_ReturnsImmediately()
    {
        using var ch = new RaceEventChannel(Small);
        var d = Data(1, 1);
        for (int i = 0; i < 16; i++) Assert.True(ch.TryWrite(d));
        // No reader at all: a waiting writer would hang here (the test would never finish).
        for (int i = 0; i < 1_000_000; i++)
            if (ch.TryWrite(d)) Assert.Fail("write into a full ring");
        Assert.Equal(1_000_000UL, ch.DroppedTotal);
        Assert.Equal(16, ch.State.Count);
    }

    [Fact]
    public void TChan04_WriterPaths_DoNotAllocate()
    {
        using var ch = new RaceEventChannel(Small);
        var buf = new RaceEventDraft[Small];
        var d = Data(1, 1);

        void Cycle()
        {
            for (int i = 0; i < 20; i++) ch.TryWrite(d); // 16 written, 4 dropped
            ch.AccountDropped(3, 1, 2);
            ch.Drain(buf);
            ch.TryWrite(d);                             // marker + draft
            ch.AccountDropped(1, 1, 1);                 // marker at once (room)
            ch.Drain(buf);
        }

        Cycle(); // warm-up (JIT)
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int k = 0; k < 1000; k++) Cycle();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0, allocated); // B-02 (11 §2): events are structs in preallocated slots
    }

    [Fact]
    public void TChan04_WriterIsNotHeldByAConcurrentStateReader()
    {
        using var ch = new RaceEventChannel(Small);
        using var stop = new ManualResetEventSlim();
        var poller = new Thread(() =>
        {
            while (!stop.IsSet) _ = ch.State; // reader-side seqlock retries; the writer never waits for it
        }) { IsBackground = true };
        poller.Start();
        var d = Data(1, 1);
        var buf = new RaceEventDraft[Small];
        for (int i = 0; i < 200_000; i++)
        {
            ch.TryWrite(d);
            if (i % 8 == 0) ch.Drain(buf);
        }
        stop.Set();
        Assert.True(poller.Join(TimeSpan.FromSeconds(10)));
        var s = ch.State;
        Assert.Equal(200_000u, s.LastExtractorSeq);
        Assert.Equal(s.DroppedTotal, ch.DroppedTotal);
    }

    // ================================================================ T-CHAN-05: frame buffer overflow → same gap (05 §7.5)

    [Fact]
    public void TChan05_FrameBufferOverflow_JoinsTheChannelGap()
    {
        using var ch = new RaceEventChannel(Small);
        for (uint i = 1; i <= 16; i++) Assert.True(ch.TryWrite(Data(i, i)));

        // One frame: 6 events into a buffer of 4 → 2 overflow. The channel is full, so the 4 stored ones drop too.
        var frame = new RaceEventBuffer(4);
        for (uint i = 17; i <= 22; i++) frame.TryAdd(Data(i, i));
        Assert.Equal(2, frame.OverflowCount);
        foreach (var e in frame.Items) Assert.False(ch.TryWrite(e));          // seqs 17..20
        ch.AccountDropped(frame.OverflowCount, frame.OverflowFromSessionTime, frame.OverflowToSessionTime); // 21..22

        Assert.Equal(new AccumulatedGap(17, 22, 17.0, 22.0, 6, 0), ch.State.PendingGap);
        Assert.Equal(6UL, ch.DroppedTotal);

        DrainExactly(ch, 16);
        Assert.True(ch.TryWrite(Data(23, 23)));
        var next = DrainAll(ch);
        Assert.Equal(2, next.Count); // exactly one marker for both kinds of loss
        var g = GapOf(next[0]);
        Assert.Equal((17u, 22u, 6UL, 17.0, 22.0), (g.FromExtractorSeq, g.ToExtractorSeq, g.Dropped, g.FromSessionTime, g.ToSessionTime));
        Assert.Equal(23u, next[1].Header.ExtractorSeq);
    }

    [Fact]
    public void TChan05_FrameBufferOverflow_WithRoom_MarkerFollowsTheFrameAtOnce()
    {
        using var ch = new RaceEventChannel(Small);
        var frame = new RaceEventBuffer(4);
        for (uint i = 1; i <= 6; i++) frame.TryAdd(Data(i, i * 10.0));
        foreach (var e in frame.Items) Assert.True(ch.TryWrite(e));           // seqs 1..4
        ch.AccountDropped(frame.OverflowCount, frame.OverflowFromSessionTime, frame.OverflowToSessionTime); // 5..6

        Assert.True(ch.DataAvailable.WaitOne(0));
        var all = DrainAll(ch);
        Assert.Equal(5, all.Count);
        var g = GapOf(all[4]);
        Assert.Equal((5u, 6u, 2UL, 50.0, 60.0), (g.FromExtractorSeq, g.ToExtractorSeq, g.Dropped, g.FromSessionTime, g.ToSessionTime));
        Assert.Equal(6u, all[4].Header.ExtractorSeq);
        Assert.Equal(2, all[4].Header.SessionNum); // session of the frame
        Assert.True(ch.State.PendingGap.IsEmpty);
    }

    [Fact]
    public void TChan05_AccountDropped_IgnoresNonPositiveCounts()
    {
        using var ch = new RaceEventChannel(Small);
        ch.AccountDropped(0, 1, 2);
        ch.AccountDropped(-3, 1, 2);
        Assert.Equal(0UL, ch.DroppedTotal);
        Assert.Equal(0u, ch.State.LastExtractorSeq);
        Assert.Equal(0, ch.Count);
    }

    // ================================================================ T-CHAN-06: Complete hands the gap past the ring

    [Fact]
    public void TChan06_Complete_HandsPendingGapToReader_PastTheRing()
    {
        using var ch = new RaceEventChannel(Small);
        for (uint i = 1; i <= 18; i++) ch.TryWrite(Data(i, i)); // 17, 18 dropped
        DrainAll(ch);
        Assert.False(ch.TryTakeFinalGap(out _)); // not completed yet
        Assert.Equal(0, ch.Count);

        ch.Complete();
        Assert.True(ch.State.IsCompleted);
        Assert.True(ch.DataAvailable.WaitOne(0));
        Assert.Equal(0, ch.Count); // the marker did not go into the ring
        Assert.Empty(DrainAll(ch));

        Assert.True(ch.TryTakeFinalGap(out var gap));
        Assert.Equal(new AccumulatedGap(17, 18, 17.0, 18.0, 2, 0), gap);
        Assert.False(ch.TryTakeFinalGap(out _));
        Assert.True(ch.State.PendingGap.IsEmpty);
        Assert.Equal(2UL, ch.DroppedTotal);
    }

    [Fact]
    public void TChan06_Complete_FullRing_ReaderDrainsRingThenTakesGap()
    {
        using var ch = new RaceEventChannel(Small);
        var checker = new SeqChecker();
        for (uint i = 1; i <= 19; i++) ch.TryWrite(Data(i, i)); // 16 in the ring, 17..19 dropped
        ch.Complete();
        Assert.Equal(16, ch.Count);
        foreach (var d in DrainAll(ch)) checker.Feed(d);
        while (ch.TryTakeFinalGap(out var g)) checker.FeedFinal(g);
        Assert.Equal(16UL, checker.Delivered);
        Assert.Equal(3UL, checker.DroppedInMarkers);
        Assert.Equal(20u, checker.Expected);
    }

    [Fact]
    public void TChan06_AfterComplete_DraftsAreRefusedAndCounted()
    {
        using var ch = new RaceEventChannel(Small);
        ch.TryWrite(Data(1, 1));
        ch.Complete();
        ch.Complete(); // idempotent
        Assert.False(ch.TryWrite(Data(2, 2)));
        Assert.Equal(1, ch.Count);
        Assert.Equal(1UL, ch.DroppedTotal);
        Assert.Equal(new AccumulatedGap(2, 2, 2.0, 2.0, 1, 0), ch.State.PendingGap);
        Assert.False(ch.TryTakeFinalGap(out _)); // nothing was pending at Complete
    }

    // ================================================================ T-CHAN-07: generation change closes the gap (05 §7.5)

    [Fact]
    public void TChan07_GenerationChange_WithRoom_ClosesGapBeforeFirstEventOfNewGeneration()
    {
        using var ch = new RaceEventChannel(Small);
        ch.BeginGeneration(1);
        for (uint i = 1; i <= 18; i++) ch.TryWrite(Data(i, i, generation: 1)); // 17, 18 dropped in generation 1
        DrainExactly(ch, 16);
        ch.BeginGeneration(2);
        Assert.Equal(1, ch.Count); // the old generation's marker is already in the ring
        Assert.True(ch.TryWrite(Data(19, 19, generation: 2)));

        var all = DrainAll(ch);
        Assert.Equal(2, all.Count);
        var g = GapOf(all[0]);
        Assert.Equal(1L, g.SourceGeneration);
        Assert.Equal(1L, all[0].Source.SourceGeneration);
        Assert.Equal((17u, 18u, 2UL), (g.FromExtractorSeq, g.ToExtractorSeq, g.Dropped));
        Assert.Equal(2L, all[1].Source.SourceGeneration);
        Assert.Equal(19u, all[1].Header.ExtractorSeq);
    }

    [Fact]
    public void TChan07_GenerationChange_RingFull_OldGapStaysInOldGeneration()
    {
        using var ch = new RaceEventChannel(Small);
        var checker = new SeqChecker();
        ch.BeginGeneration(1);
        for (uint i = 1; i <= 19; i++) ch.TryWrite(Data(i, i, generation: 1)); // 17..19 dropped (gen 1)
        ch.BeginGeneration(2);
        Assert.Equal(AccumulatedGap.Empty(2), ch.State.PendingGap); // old gap is closed, not merged
        Assert.False(ch.TryWrite(Data(20, 20, generation: 2)));    // 20..21 dropped (gen 2)
        Assert.False(ch.TryWrite(Data(21, 21, generation: 2)));
        Assert.Equal(new AccumulatedGap(20, 21, 20.0, 21.0, 2, 2), ch.State.PendingGap);
        Assert.Equal(5UL, ch.DroppedTotal);

        foreach (var d in DrainAll(ch)) checker.Feed(d);
        Assert.True(ch.TryWrite(Data(22, 22, generation: 2)));
        var tail = DrainAll(ch);
        foreach (var d in tail) checker.Feed(d);

        Assert.Equal(3, tail.Count);
        var g1 = GapOf(tail[0]);
        var g2 = GapOf(tail[1]);
        Assert.Equal((17u, 19u, 3UL, 1L), (g1.FromExtractorSeq, g1.ToExtractorSeq, g1.Dropped, g1.SourceGeneration));
        Assert.Equal(1L, tail[0].Source.SourceGeneration);
        Assert.Equal((20u, 21u, 2UL, 2L), (g2.FromExtractorSeq, g2.ToExtractorSeq, g2.Dropped, g2.SourceGeneration));
        Assert.Equal(2L, tail[1].Source.SourceGeneration);
        Assert.Equal(22u, IdOf(tail[2]));
        Assert.Equal(23u, checker.Expected);
    }

    [Fact]
    public void TChan07_GenerationChange_ThenComplete_FinalGapsOldestFirst()
    {
        using var ch = new RaceEventChannel(Small);
        ch.BeginGeneration(1);
        for (uint i = 1; i <= 17; i++) ch.TryWrite(Data(i, i, generation: 1)); // 17 dropped (gen 1)
        ch.BeginGeneration(2);
        ch.TryWrite(Data(18, 18, generation: 2));                               // 18 dropped (gen 2)
        ch.Complete();

        Assert.True(ch.TryTakeFinalGap(out var a));
        Assert.True(ch.TryTakeFinalGap(out var b));
        Assert.False(ch.TryTakeFinalGap(out _));
        Assert.Equal(new AccumulatedGap(17, 17, 17.0, 17.0, 1, 1), a);
        Assert.Equal(new AccumulatedGap(18, 18, 18.0, 18.0, 1, 2), b);
    }

    // ================================================================ T-CHAN-08: u64 loss counter (05 §7.5)

    [Fact]
    public void TChan08_LossCounter_IsU64_NoSaturationNoOverflow()
    {
        using var ch = new RaceEventChannel(Small);
        for (uint i = 1; i <= 16; i++) ch.TryWrite(Data(i, i));
        ch.AccountDropped(int.MaxValue, 100, 200);
        ch.AccountDropped(int.MaxValue, 300, 400);
        ch.AccountDropped(int.MaxValue, 500, 600);

        // 3 × 2 147 483 647 = 6 442 450 941 > uint.MaxValue (4 294 967 295).
        const ulong expected = 6_442_450_941UL;
        Assert.Equal(expected, ch.DroppedTotal);
        var s = ch.State;
        Assert.Equal(expected, s.PendingGap.Dropped);
        Assert.Equal(17u, s.PendingGap.FromExtractorSeq);
        Assert.Equal(100.0, s.PendingGap.FromSessionTime);
        Assert.Equal(600.0, s.PendingGap.ToSessionTime);

        ch.Complete();
        DrainAll(ch);
        Assert.True(ch.TryTakeFinalGap(out var gap));
        Assert.Equal(expected, gap.Dropped);
        Assert.Equal(GapReason.ChannelOverflow, GapOf(gap.ToMarker(2)).Reason);
        Assert.Equal(expected, GapOf(gap.ToMarker(2)).Dropped);
    }

    // ================================================================ SC-16 (channel level): 16 slots, slow reader

    [Fact]
    public void SC16_SlowReader_EveryLossClosedByMarkerWithExactBounds()
    {
        const int N = 20_000;
        using var ch = new RaceEventChannel(Small);
        var checker = new SeqChecker();
        var gaps = new List<TelemetryGapPayload>();
        var reader = new ReaderThread(() =>
        {
            var buf = new RaceEventDraft[3];
            while (true)
            {
                int n = ch.Drain(buf);
                for (int i = 0; i < n; i++) checker.Feed(buf[i]);
                if (n > 0) { Thread.Sleep(0); continue; } // artificial delay of the reader
                if (ch.State.IsCompleted && ch.Count == 0) break;
                ch.DataAvailable.WaitOne(250);
            }
        });

        for (uint i = 1; i <= N; i++)
        {
            ch.TryWrite(Data(i, i * 0.25)); // id i has ExtractorSeq i and time i/4 (exact in binary)
            if (i % 200 == 0) Thread.Sleep(1); // bursts, like a race start
        }
        ch.Complete();
        reader.Join();
        var finals = new List<AccumulatedGap>();
        while (ch.TryTakeFinalGap(out var g)) { checker.FeedFinal(g); finals.Add(g); }

        Assert.True(checker.Markers > 0, "the scenario must overflow the ring");
        Assert.True(checker.Delivered > 16);
        Assert.Equal((ulong)N, checker.Delivered + checker.DroppedInMarkers);
        Assert.Equal(ch.DroppedTotal, checker.DroppedInMarkers);
        // Bounds: since draft i has seq i and time i/4, every marker's times are its seq bounds / 4.
        foreach (var g in checker.Gaps)
        {
            Assert.Equal(g.FromExtractorSeq * 0.25, g.FromSessionTime);
            Assert.Equal(g.ToExtractorSeq * 0.25, g.ToSessionTime);
        }
        foreach (var g in finals)
        {
            Assert.Equal(g.FromExtractorSeq * 0.25, g.FromSessionTime);
            Assert.Equal(g.ToExtractorSeq * 0.25, g.ToSessionTime);
        }
    }

    // ================================================================ SC-23 (channel level): boundary losses (05 §7.5)

    [Fact]
    public void SC23_BoundaryLosses_EachClosedInItsGenerationBeforeTheNextEvent()
    {
        using var ch = new RaceEventChannel(Small);
        var checker = new SeqChecker();
        var delivered = new List<RaceEventDraft>();
        void Read() { foreach (var d in DrainAll(ch)) { checker.Feed(d); delivered.Add(d); } }
        ulong offered = 0;
        uint id = 0;
        bool Write(long gen) { offered++; id++; return ch.TryWrite(Data(id, id, gen)); }

        // Generation 1: fill, then a frame overflows its own buffer while the ring is full.
        ch.BeginGeneration(1);
        for (int i = 0; i < 16; i++) Write(1);
        var frame = new RaceEventBuffer(2);
        for (int i = 0; i < 5; i++) { id++; offered++; frame.TryAdd(Data(id, id, 1)); }
        foreach (var e in frame.Items) ch.TryWrite(e);
        ch.AccountDropped(frame.OverflowCount, frame.OverflowFromSessionTime, frame.OverflowToSessionTime);

        // Generation change while the gap is open and the ring is full.
        ch.BeginGeneration(2);
        Write(2); Write(2); // dropped in generation 2
        Read();
        Write(2);           // markers of gen 1 and gen 2, then this draft

        // Race end right after an overflow: the marker must precede RaceSessionEnded.
        for (int i = 0; i < 20; i++) Write(2);
        Read();
        offered++;
        var ended = RaceEventDraft.Create(RaceEventKind.RaceSessionEnded, 999, 2, -1, -1, ValueOrigin.Observed,
            EventQuality.None, new SessionEndedPayload { Reason = SessionEndReason.Checkered },
            source: new RaceEventSource(2, 1, 0, HistorySpace.Live, ReplayMode.NotReplay));
        Assert.True(ch.TryWrite(ended));

        // Close the source with losses not yet reported.
        for (int i = 0; i < 20; i++) Write(2);
        ch.Complete();
        Read();
        while (ch.TryTakeFinalGap(out var g)) checker.FeedFinal(g);

        Assert.Equal(offered, checker.Delivered + checker.DroppedInMarkers);
        Assert.Equal(ch.DroppedTotal, checker.DroppedInMarkers);

        // Generations: every gen-1 marker comes before the first gen-2 item; no gen-2 item precedes a gen-1 marker.
        int firstGen2 = delivered.FindIndex(d => d.Source.SourceGeneration == 2);
        int lastGen1 = delivered.FindLastIndex(d => d.Source.SourceGeneration == 1);
        Assert.True(lastGen1 < firstGen2);
        var gen1Marker = delivered.Single(d => IsMarker(d) && d.Source.SourceGeneration == 1);
        Assert.Equal(1L, GapOf(gen1Marker).SourceGeneration);
        Assert.Equal(5UL, GapOf(gen1Marker).Dropped); // 2 stored in the frame buffer + 3 overflowed it

        // RaceSessionEnded comes right after the marker of the losses before it.
        int endIdx = delivered.FindIndex(d => d.Kind == RaceEventKind.RaceSessionEnded);
        Assert.True(endIdx > 0);
        Assert.True(IsMarker(delivered[endIdx - 1]));
    }
}

/// <summary>
/// T-EXT-08 for TEL-01: <see cref="BuildOptions.EmitRaceEvents"/> and <see cref="SnapshotBuilder.Events"/>. With the flag off
/// the builder must behave and allocate as in v1.4.0 (R-01); the 532 phase-2 tests cover behaviour. Here: the new surface
/// adds 0 bytes per frame, and the buffer is cleared at the start of every Build.
/// </summary>
[Collection("AllocationSensitive")] // DL-020, QA-12: zero-allocation assertions run without parallel tests
public class SnapshotBuilderEventSurfaceTests
{
    static SnapshotBuilderEventSurfaceTests() => ApexHUD.Core.Diagnostics.Log.FilePath = null;

    [Fact]
    public void EmitRaceEvents_IsOffByDefault()
    {
        Assert.False(new BuildOptions().EmitRaceEvents);
    }

    [Fact]
    public void Events_ClearedAtStartOfEveryBuild_IncludingDuplicateTick()
    {
        var sim = ScenarioLibrary.Create("multiclass").Create();
        var builder = new SnapshotBuilder();
        var opt = new BuildOptions { HeavyIntervalFrames = 1, EmitRaceEvents = true };
        sim.Step();
        builder.UpdateSessionInfo(sim.SessionInfoVersion, () => sim.Yaml);
        Assert.Same(builder.Events, builder.Events);

        var stray = RaceEventDraft.Create(RaceEventKind.WatchlistChanged, 1, 0, 3, -1, ValueOrigin.Manual,
            EventQuality.None, new WatchlistChangedPayload { Watched = true });
        builder.Events.TryAdd(stray);
        Assert.NotNull(builder.Build(sim.Frame, opt));
        // DL-028 (user decision, TEL-03-r2): the planted stale draft is gone; this frame's own TEL-03 events are there,
        // the timeline beginning with RaceSessionStarted
        var first = builder.Events.Items.ToArray();
        Assert.DoesNotContain(first, d => d.Kind == RaceEventKind.WatchlistChanged);
        Assert.NotEmpty(first);
        Assert.Equal(RaceEventKind.RaceSessionStarted, first[0].Kind);

        builder.Events.TryAdd(stray);
        Assert.Null(builder.Build(sim.Frame, opt)); // same tick → duplicate
        Assert.Equal(0, builder.Events.Count);

        opt.EmitRaceEvents = false;
        sim.Step();
        builder.Events.TryAdd(stray);
        builder.Build(sim.Frame, opt);
        Assert.Equal(0, builder.Events.Count);
        Assert.Equal(0, builder.Events.OverflowCount);
    }

    /// <summary>
    /// Allocation budget of the no-GC region around one measured window (DL-035, PERF-06 §3.5 and §7.3).
    /// One window (N = 1800 frames of "multiclass") allocates 10 714 144 bytes on this thread (measured on .NET 10.0.15,
    /// Release, workstation GC); 64 MiB leaves about 6× that for the window plus any runtime threads. The default GC
    /// (regions) accepted up to 1 GiB; the segments GC (DOTNET_GCName=clrgc.dll) refuses more than 240 MiB
    /// ("totalSize is too large", ephemeral segment limit), so 64 MiB is valid in both.
    /// </summary>
    private const long NoGcRegionBytes = 64L * 1024 * 1024;

    [Fact]
    public void EmitRaceEventsOff_AddsNoAllocationPerFrame()
    {
        // Same frames through two builders with the flag off: A never touches Events (v1.4.0 path),
        // B has the buffer materialized, so Build clears it every frame. The difference must be 0 bytes (B-02).
        var sim = ScenarioLibrary.Create("multiclass").Create();
        const int Warm = 600, N = 1800;
        var frames = new List<ApexHUD.Core.Telemetry.Sdk.TelemetryFrame>(Warm + N);
        for (int i = 0; i < Warm + N; i++) { sim.Step(); frames.Add(sim.Frame.Clone()); }
        string yaml = sim.Yaml;
        int ver = sim.SessionInfoVersion;

        // Each window itself allocates ~10.7 MB, so without a no-GC region a collection can fall inside A or B and
        // charge GC-dependent allocations (PERF-06 §3.1, §3.2) to one window only. The region starts after the warm-up
        // (TryStartNoGCRegion collects first) and must hold to the end of the window; if it does not, the test fails
        // with that reason. There is no retry.
        long Measure(SnapshotBuilder b, BuildOptions o, string window)
        {
            for (int i = 0; i < Warm; i++) { b.UpdateSessionInfo(ver, () => yaml); b.Build(frames[i], o); }
            if (!GC.TryStartNoGCRegion(NoGcRegionBytes))
                Assert.Fail($"Window {window}: область без сборки мусора не удержалась (no-GC region did not hold): " +
                            $"GC.TryStartNoGCRegion({NoGcRegionBytes}) returned false.");
            long alloc;
            int collections;
            System.Runtime.GCLatencyMode mode;
            string? endError = null;
            try
            {
                int gen0 = GC.CollectionCount(0);
                long before = GC.GetAllocatedBytesForCurrentThread();
                for (int i = Warm; i < Warm + N; i++) { b.UpdateSessionInfo(ver, () => yaml); b.Build(frames[i], o); }
                alloc = GC.GetAllocatedBytesForCurrentThread() - before;
                mode = System.Runtime.GCSettings.LatencyMode;
                collections = GC.CollectionCount(0) - gen0;
            }
            finally
            {
                try { GC.EndNoGCRegion(); }
                catch (InvalidOperationException e) { endError = e.Message; }
            }
            if (mode != System.Runtime.GCLatencyMode.NoGCRegion || collections != 0 || endError != null)
                Assert.Fail($"Window {window}: область без сборки мусора не удержалась (no-GC region did not hold): " +
                            $"LatencyMode at end = {mode}, gen0 collections in window = {collections}, " +
                            $"EndNoGCRegion: {endError ?? "ok"}; window allocated {alloc} bytes, region {NoGcRegionBytes}.");
            return alloc;
        }

        // A throwaway builder first runs every frame, so one-time static/JIT work is not charged to A or B.
        Measure(new SnapshotBuilder(), new BuildOptions { EmitRaceEvents = false }, "warm-up");
        var a = new SnapshotBuilder();
        var b = new SnapshotBuilder();
        _ = b.Events;
        long allocA = Measure(a, new BuildOptions { EmitRaceEvents = false }, "A");
        long allocB = Measure(b, new BuildOptions { EmitRaceEvents = false }, "B");
        Assert.Equal(allocA, allocB);
        Assert.Equal(0, b.Events.Count);
    }
}
