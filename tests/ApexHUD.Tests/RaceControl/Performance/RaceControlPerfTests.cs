using System.Diagnostics;
using System.IO;
using System.Runtime;
using System.Text.Json.Nodes;
using ApexHUD.Core.Diagnostics;
using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.RaceControl.Extraction;
using ApexHUD.Core.RaceControl.History;
using ApexHUD.Core.RaceControl.Strategy;
using ApexHUD.Core.Telemetry;
using ApexHUD.Core.Telemetry.Simulation;
using ApexHUD.Tests.RaceControl.Scenarios;
using Xunit.Abstractions;

namespace ApexHUD.Tests.RaceControl.Performance;

/// <summary>
/// PERF-01: timings and allocation counts run alone, after the parallel collections (as <c>AllocationSensitive</c>,
/// <c>ProcessMemorySensitive</c>, DL-020, DL-057): other tests would otherwise share the cores, the GC and the
/// per-thread allocation counter with the measurement.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class RaceControlPerformanceCollection
{
    public const string Name = "RaceControlPerformance";
}

/// <summary>
/// PERF-01 — MVP budgets of 11 §2, class A (11 §5): B-01, B-02 (T-PERF-01), B-03, B-16 (T-PERF-02), B-04 (T-PERF-03),
/// B-07 (T-PERF-05), on SC-14 (24 h, 60 cars, three classes, team race with driver swaps and planned stops, 12 §4) run
/// without pacing. Results: <see cref="PerfReport.FilePath"/> (<c>TestResults/racecontrol-perf.json</c>); summary:
/// <c>tools/racecontrol/Summarize-Perf.ps1</c>. A test fails only on a violation of ≥ 50 % of its budget (12 §7); the
/// exact comparison is in the file (<c>inBudget</c>). The accelerated SC-14 is not the 24-hour real-time run (class B):
/// that one stays NOT RUN here.
/// </summary>
[Collection(RaceControlPerformanceCollection.Name)]
public class RaceControlPerfTests
{
    private readonly ITestOutputHelper _out;

    public RaceControlPerfTests(ITestOutputHelper output)
    {
        _out = output;
        Log.FilePath = null;
    }

    private const string Scenario = "SC-14 (24 h, 60 cars, 3 classes, team race; 12 §4), unpaced, Release";

    // ------------------------------------------------------------------ T-PERF-01: B-01, B-02

    /// <summary>
    /// B-01: the cost added to the telemetry thread per frame by extraction and the full publication into the channel,
    /// wake-up of the history thread included (11 §2 after DL-061) — the same SC-14 frames built by two
    /// <see cref="SnapshotBuilder"/>s in one session, <see cref="BuildOptions.EmitRaceEvents"/> false and true, alternating
    /// which goes first, with the history thread running and waiting on the channel as in the app. Report only (DL-061, no
    /// budget of its own): the paired addition (on − off of the same frame) on the frames with events, where the wake-up is.
    /// </summary>
    [Fact]
    [Trait("Category", "Performance")]
    public void T_PERF_01_B01_extraction_cost_per_frame()
    {
        var run = Sc14PerfRun.Data;
        var env = new PerfEnvironment();
        var off = run.OffMicros;
        var on = run.OnMicros;
        double cpuOff = off.Mean * 60 / 1e6 * 100, cpuOn = on.Mean * 60 / 1e6 * 100;
        var metrics = new List<PerfMetric>
        {
            new("mean added per frame (on − off)", on.Mean - off.Mean, "µs", BudgetKind.AtMost, 3),
            new("p99 added per frame (p99 on − p99 off)", on.P99 - off.P99, "µs", BudgetKind.AtMost, 10),
        };
        const string Paired = "added per frame, paired (on − off of the same frame)";
        var rows = new List<ReportRow>();
        rows.AddRange(ReportRow.Of(Paired + ", frames with events", run.AddedOnFramesWithEvents, "µs",
            "report only (DL-061): no budget of its own; the wake-up of the history thread is on these frames"));
        rows.AddRange(ReportRow.Of(Paired + ", frames with events and a write into the drained ring (wake-up signalled)", run.AddedOnFramesWithWakeup, "µs",
            "a write found the ring empty, so RaceEventChannel.Publish called AutoResetEvent.Set"));
        rows.AddRange(ReportRow.Of(Paired + ", frames without events", run.AddedOnFramesWithoutEvents, "µs"));
        var details = new JsonObject
        {
            ["frames"] = run.Frames,
            ["buildWithoutEvents"] = off.ToJson("µs"),
            ["buildWithEventsAndChannel"] = on.ToJson("µs"),
            ["cpuPercentOfOneCoreAt60HzWithout"] = PerfReport.Num(cpuOff, 4),
            ["cpuPercentOfOneCoreAt60HzWith"] = PerfReport.Num(cpuOn, 4),
            ["eventsOffered"] = run.EventsOffered,
            ["framesWithEvents"] = run.FramesWithEvents,
            ["pairedAddedPerFrame"] = new JsonObject
            {
                ["what"] = "on − off of the same frame (both builders built it in this frame, order alternating); report only, DL-061",
                ["framesWithEvents"] = run.AddedOnFramesWithEvents.ToJson("µs"),
                ["framesWithEventsAndWakeupSignalled"] = run.AddedOnFramesWithWakeup.ToJson("µs"),
                ["framesWithEventsWithoutWriteIntoDrainedRing"] = run.AddedOnFramesWithEventsNoWakeup.ToJson("µs"),
                ["framesWithoutEvents"] = run.AddedOnFramesWithoutEvents.ToJson("µs"),
                ["allFrames"] = run.AddedOnAllFrames.ToJson("µs"),
                ["class"] = "A",
            },
            ["wakeupInTheMeasurement"] = new JsonObject
            {
                ["historyEngineStarted"] = true,
                ["channel"] = nameof(RaceEventChannel) + " (the product channel, behind the timing probe of the original B-03)",
                ["writesIntoDrainedRing"] = run.WritesIntoDrainedRing,
                ["framesWithAWriteIntoDrainedRing"] = run.FramesWithWakeup,
                ["note"] = "a write that finds the ring empty (count 0 before it) certainly calls AutoResetEvent.Set in Publish (head ≥ old tail); a write into a non-empty ring may also signal when the reader drains in between, so these counts are lower bounds of the wake-ups",
                ["class"] = "A",
            },
        };
        Finish("B-01", "T-PERF-01", "Добавка к Build на кадр (извлечение событий + полная публикация в канал, включая пробуждение потока истории)",
            metrics, env, run, details,
        [
            "Timed per frame: UpdateSessionInfo + Build (+ WriteFrameEvents into the channel when on), as TelemetryService does on the telemetry thread.",
            "The wake-up is inside the timed 'on' step (DL-061): TelemetryService.WriteFrameEvents → RaceEventChannel.TryWrite → RaceEventChannel.Publish → AutoResetEvent.Set (DataAvailable), with the HistoryEngine started on its own thread and waiting on DataAvailable as in the app.",
            "Frames with events are < 1 % of SC-14, so the p99 over all frames hardly sees them; the paired addition on those frames is reported apart (reportOnly, pairedAddedPerFrame) without a budget of its own (DL-061).",
            "Both builders get the same frame of one simulator; the order alternates every frame; GC pauses of the history thread fall on both.",
            "The 'on' path includes the TryWrite timing probe of the original B-03 (two Stopwatch timestamps and a ring-count read per offered event).",
            "SC-14 has 60 cars; the budget conditions of 11 §2 say 64.",
        ], rows);
    }

    /// <summary>
    /// B-02: bytes the extraction adds on the telemetry thread — per frame, the difference of the per-thread allocation
    /// counter between the two builders of B-01 on the same frame, by kind of frame. A frame during which the runtime itself
    /// acted — a GC paused it (<see cref="GC.GetTotalPauseDuration"/> moved) or a method was JIT-compiled anywhere in the
    /// process — is counted apart ("disturbed"): there the counter can report bytes nobody allocated, or the two builders
    /// ran different machine code of one method (see the notes), so it does not decide the exact budgets; its numbers are
    /// reported, and every quiet frame with extra bytes is listed with what the runtime did during it.
    /// </summary>
    [Fact]
    [Trait("Category", "Performance")]
    public void T_PERF_01_B02_extraction_allocations()
    {
        var run = Sc14PerfRun.Data;
        var env = new PerfEnvironment();
        var a = run.Alloc;
        var metrics = new List<PerfMetric>
        {
            new("max extra bytes on a frame without events, without SessionInfo change, without a new LiveRaceSample (undisturbed: no GC pause, no JIT)", a.Quiet.Max, "B",
                BudgetKind.AtMost, 0, $"{a.Quiet.Frames} frames, {a.Quiet.NonZero} with extra bytes; {a.QuietDisturbed.Frames} disturbed frames counted apart"),
            new("max extra bytes on a heavy tick (new LiveRaceSample), without events and without SessionInfo change (undisturbed)", a.Sample.Max, "B",
                BudgetKind.AtMost, 8 * 1024, $"{a.Sample.Frames} heavy ticks; {a.SampleDisturbed.Frames} disturbed ones counted apart"),
            new("mean extra bytes per frame without SessionInfo change (undisturbed)", a.MeanWithoutSessionInfo, "B/frame", BudgetKind.AtMost, 2 * 1024),
        };
        var details = new JsonObject
        {
            ["quietFrames"] = a.Quiet.ToJson(),
            ["heavyTicks"] = a.Sample.ToJson(),
            ["framesWithEvents"] = a.Events.ToJson(),
            ["framesWithSessionInfoChange"] = a.SessionInfo.ToJson(),
            ["disturbedFrames"] = new JsonObject
            {
                ["withGcPause"] = run.FramesWithGcPause,
                ["withJitInProcess"] = run.FramesWithJit,
                ["quiet"] = a.QuietDisturbed.ToJson(),
                ["heavyTicks"] = a.SampleDisturbed.ToJson(),
                ["withEvents"] = a.EventsDisturbed.ToJson(),
                ["withSessionInfoChange"] = a.SessionInfoDisturbed.ToJson(),
                ["class"] = "A",
            },
            ["quietFramesWithExtraBytes"] = new JsonArray(run.QuietFramesWithExtraBytes.Select(q => (JsonNode)q.ToJson()).ToArray()),
            ["meanExtraBytesPerFrameWithoutSessionInfoChangeAllFrames"] = PerfReport.Num(a.MeanWithoutSessionInfoAllFrames, 1),
            ["meanExtraBytesPerFrameAllFrames"] = PerfReport.Num(a.MeanAll, 1),
            ["allocatedBytesPerFrameWithout"] = PerfReport.Num(a.OffBytes / (double)run.Frames, 1),
            ["allocatedBytesPerFrameWith"] = PerfReport.Num(a.OnBytes / (double)run.Frames, 1),
            ["minExtraBytesOnAnUndisturbedFrame"] = a.MinExtra == long.MaxValue ? null : a.MinExtra,
            ["minExtraBytesOnADisturbedFrame"] = a.MinExtraDisturbed == long.MaxValue ? null : a.MinExtraDisturbed,
        };
        Finish("B-02", "T-PERF-01", "Аллокации извлечения", metrics, env, run, details,
        [
            "GC.GetAllocatedBytesForCurrentThread around each builder's step; extra = with − without on the same frame.",
            "A zero budget has a zero hard limit: allocation counts of a deterministic path are not timing noise.",
            "A heavy tick is a frame on which the builder published a new LiveRaceSample (HeavyIntervalFrames = 4, ≈ 15 Hz).",
            "Disturbed frame: GC.GetTotalPauseDuration moved during either builder's step, or JitInfo.GetCompiledMethodCount (whole process) moved during the frame (both read outside the timed part). Counted apart (disturbedFrames), listed when quiet with extra bytes (quietFramesWithExtraBytes), and not deciding the budgets.",
            "JIT: a tier-up or OSR finished between the two builders' calls of one method makes them run different machine code on that frame (tier-0 code may box where tier-1 code does not).",
            "GC pause (PERF-01-r2, .NET 10.0.15, this machine): a thread that allocates nothing between two reads of GC.GetAllocatedBytesForCurrentThread can still see the counter grow when a GC pauses the runtime in between (408–7632 B in an empty-loop probe). Probe (8 runs of 10 s, another thread forcing GCs): 12 of 12 such windows had a GC pause in them (GC.GetTotalPauseDuration moved), in Interactive and in Batch latency mode; windows with a pause were 9–75 of 14–17 million.",
            "Before this split, full runs showed one quiet frame with +24 B (review of PERF-01) and one with −32 B without a GC pause (PERF-01-r2, before the JIT check); separate runs of this class showed none. quietFramesWithExtraBytes lists any such frame with the GC and JIT state, so a frame that is neither is a real B-02 finding and fails the test.",
        ]);
    }

    // ------------------------------------------------------------------ T-PERF-02: B-03, B-16
    /// <summary>
    /// B-03 (11 §2 after DL-061): the write of one event into the ring of <see cref="RaceEventChannel"/> without waking the
    /// reader — ≤ 200 ns p99, never waits. The xunit gate (fails on a violation of ≥ 50 %, 12 §7; the exact comparison is in
    /// the report) on a microbenchmark of the channel alone: writes into a non-empty ring with no reader (the wake-up signal
    /// is not part of B-03: it is in B-01, DL-061), and writes into a full ring (dropped and counted, never wait). That no
    /// timed write signalled the reader is checked: <see cref="RaceEventChannel.DataAvailable"/> is consumed before and
    /// polled after each timed batch, outside the timed part. The original definition (every TryWrite of SC-14, wake-up
    /// included) stays in the report as history, section <see cref="PerfReport.OriginalB03Section"/>, written by
    /// <see cref="T_PERF_02_B16_SC14_no_channel_losses"/>.
    /// </summary>
    [Fact]
    [Trait("Category", "Performance")]
    public void T_PERF_02_B03_ring_write_never_waits()
    {
        var env = new PerfEnvironment();
        var draft = MicroDraft();
        double ns = 1e9 / Stopwatch.Frequency;
        var buf = new RaceEventDraft[RaceEventChannel.DefaultCapacity];
        const int Batches = 20_000, Batch = 64, Singles = 1_000_000;

        // 1. ring write, ring not empty, no reader: the per-event mean of 64 consecutive writes, and single writes timed per
        //    call (the timestamp pair included)
        var steady = new float[Batches];
        var single = new float[Singles];
        int signalledSteady = 0, signalledSingle = 0;
        using (var ch = new RaceEventChannel())
        {
            ch.BeginGeneration(1);
            for (int i = 0; i < 2_000; i++) { ch.TryWrite(in draft); ch.Drain(buf); } // warm-up (JIT)
            for (int b = 0; b < Batches; b++)
            {
                ch.TryWrite(in draft); // the ring is not empty for the timed writes; this write signals (consumed next)
                ch.DataAvailable.WaitOne(0);
                long t0 = Stopwatch.GetTimestamp();
                for (int k = 0; k < Batch; k++) ch.TryWrite(in draft);
                steady[b] = (float)((Stopwatch.GetTimestamp() - t0) * ns / Batch);
                if (ch.DataAvailable.WaitOne(0)) signalledSteady++;
                ch.Drain(buf);
            }
            for (int s = 0; s < Singles;)
            {
                ch.TryWrite(in draft);
                ch.DataAvailable.WaitOne(0);
                for (int k = 0; k < Batch && s < Singles; k++, s++)
                {
                    long t0 = Stopwatch.GetTimestamp();
                    ch.TryWrite(in draft);
                    single[s] = (float)((Stopwatch.GetTimestamp() - t0) * ns);
                }
                if (ch.DataAvailable.WaitOne(0)) signalledSingle++;
                ch.Drain(buf);
            }
            Assert.Equal(0UL, ch.DroppedTotal);
        }

        // 2. a write into a full ring: dropped and counted, never waits
        var full = new float[Batches];
        int signalledFull = 0;
        using (var ch = new RaceEventChannel())
        {
            ch.BeginGeneration(1);
            while (ch.TryWrite(in draft)) { }
            ch.DataAvailable.WaitOne(0);
            for (int b = 0; b < Batches; b++)
            {
                long t0 = Stopwatch.GetTimestamp();
                for (int k = 0; k < Batch; k++) ch.TryWrite(in draft);
                full[b] = (float)((Stopwatch.GetTimestamp() - t0) * ns / Batch);
                if (ch.DataAvailable.WaitOne(0)) signalledFull++;
            }
            Assert.Equal((ulong)(1 + Batches * Batch), ch.DroppedTotal);
        }

        var steadyStats = Stats.Of(steady, steady.Length);
        var singleStats = Stats.Of(single, single.Length);
        var fullStats = Stats.Of(full, full.Length);
        var pair = Sc14PerfRun.TimestampPair();
        var metrics = new List<PerfMetric>
        {
            new("ring write, ring not empty, no wake-up: p99 of per-event means of 64 writes", steadyStats.P99, "ns", BudgetKind.AtMost, 200),
            new("write into a full ring (dropped, never waits): p99 of per-event means of 64 writes", fullStats.P99, "ns", BudgetKind.AtMost, 200),
        };
        var rows = new List<ReportRow>
        {
            new("ring write, ring not empty: single writes timed per call (timestamp pair included): p50", singleStats.P50, "ns",
                $"timer resolution {ns:0.#} ns; an empty timestamp pair alone: p50 {pair.P50:0.#} ns, p99 {pair.P99:0.#} ns"),
            new("ring write, ring not empty: single writes timed per call (timestamp pair included): p99", singleStats.P99, "ns"),
            new("ring write, ring not empty: single writes timed per call (timestamp pair included): max", singleStats.Max, "ns"),
            new("write into a full ring: max of per-event means of 64 writes", fullStats.Max, "ns"),
        };
        var details = new JsonObject
        {
            ["definition"] = "11 §2 after DL-061: the write of an event into the ring buffer of the channel (TryWrite without waking the reader), ≤ 200 ns p99 per event, never waits; the wake-up is in B-01",
            ["ringWriteNonEmpty"] = steadyStats.ToJson("ns"),
            ["ringWriteNonEmptySingleWritesTimedPerCall"] = singleStats.ToJson("ns"),
            ["writeIntoFullRing"] = fullStats.ToJson("ns"),
            ["emptyTimestampPairNs"] = pair.ToJson("ns"),
            ["timedBatchesThatSignalledTheReader"] = new JsonObject
            {
                ["ringNotEmpty"] = signalledSteady, ["ringNotEmptySingleWrites"] = signalledSingle, ["fullRing"] = signalledFull, ["class"] = "A",
            },
            ["timerResolutionNs"] = PerfReport.Num(ns, 1),
        };
        _out.WriteLine($"single ring writes timed per call: p50 {singleStats.P50:0} ns, p99 {singleStats.P99:0} ns, max {singleStats.Max:0} ns");
        Finish("B-03", "T-PERF-02", "Запись события в кольцевой буфер канала (TryWrite без пробуждения читателя; DL-061)", metrics, env, null, details,
        [
            "Definition of 11 §2 after DL-061 (user decision, variant 1): the ring write alone. The full publication with the wake-up of the history thread is counted in B-01; its cost alone is reported in section B-03/wake-up.",
            "Channel alone, no reader thread: the ring stays non-empty during the timed writes, so RaceEventChannel.Publish does not signal; checked per batch (timedBatchesThatSignalledTheReader must be 0).",
            "A batch time is divided by 64: the timer resolution (details) is coarser than one write. Single writes timed per call are reported too (they include the timestamp pair).",
            "The original definition (TryWrite on SC-14 with the wake-up) and its honest FAILED status stay in section " + PerfReport.OriginalB03Section + " (history, asserted nowhere).",
        ], rows, gate: "xunit gate T_PERF_02_B03_ring_write_never_waits: definition of DL-061, fails on a violation of >= 50 %");
        Assert.Equal(0, signalledSteady);
        Assert.Equal(0, signalledSingle);
        Assert.Equal(0, signalledFull);
    }

    /// <summary>
    /// Report only (DL-061: the wake-up belongs to B-01, it has no budget of its own): a write that wakes a reader blocked
    /// on <see cref="RaceEventChannel.DataAvailable"/>, as the history thread waits (≤ 250 ms), timed per call — the cost of
    /// <c>AutoResetEvent.Set</c> inside <see cref="RaceEventChannel.TryWrite"/> when the reader has drained the ring.
    /// </summary>
    [Fact]
    [Trait("Category", "Performance")]
    public void T_PERF_02_B03_wakeup_write_report_only()
    {
        var env = new PerfEnvironment();
        var draft = MicroDraft();
        double ns = 1e9 / Stopwatch.Frequency;
        const int Wakes = 10_000;
        var wake = new float[Wakes];
        using (var ch = new RaceEventChannel())
        {
            ch.BeginGeneration(1);
            long received = 0;
            bool stop = false;
            var reader = new Thread(() =>
            {
                var rb = new RaceEventDraft[HistoryEngine.BatchSize];
                while (!Volatile.Read(ref stop))
                {
                    int n;
                    while ((n = ch.Drain(rb)) > 0) Interlocked.Add(ref received, n);
                    ch.DataAvailable.WaitOne(250);
                }
            }) { IsBackground = true, Name = "PERF-01 reader", Priority = ThreadPriority.BelowNormal };
            reader.Start();
            for (int i = 0; i < 500 + Wakes; i++)
            {
                long t0 = Stopwatch.GetTimestamp();
                ch.TryWrite(in draft);
                long dt = Stopwatch.GetTimestamp() - t0;
                if (i >= 500) wake[i - 500] = (float)(dt * ns);
                long until = Stopwatch.GetTimestamp() + Stopwatch.Frequency; // ≤ 1 s for the reader to take it
                while (Interlocked.Read(ref received) < i + 1 && Stopwatch.GetTimestamp() < until) Thread.SpinWait(20);
                long settle = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 10_000; // 100 µs: the reader is back in WaitOne
                while (Stopwatch.GetTimestamp() < settle) Thread.SpinWait(20);
            }
            Volatile.Write(ref stop, true);
            ch.Complete();
            Assert.True(reader.Join(TimeSpan.FromSeconds(5)), "reader did not stop");
            Assert.Equal(500 + Wakes, Interlocked.Read(ref received));
        }

        var wakeStats = Stats.Of(wake, wake.Length);
        var rows = new List<ReportRow>
        {
            new("write waking a blocked reader, timed per call: p50", wakeStats.P50, "ns", "report only (DL-061): part of B-01, no budget of its own"),
            new("write waking a blocked reader, timed per call: p99", wakeStats.P99, "ns"),
            new("write waking a blocked reader, timed per call: max", wakeStats.Max, "ns"),
        };
        var details = new JsonObject
        {
            ["writeWakingBlockedReader"] = wakeStats.ToJson("ns"),
            ["timerResolutionNs"] = PerfReport.Num(ns, 1),
        };
        _out.WriteLine($"wake-up write: p50 {wakeStats.P50:0} ns, p99 {wakeStats.P99:0} ns, max {wakeStats.Max:0} ns");
        Finish("B-03/wake-up", "T-PERF-02", "Запись с пробуждением читателя: микробенчмарк, только отчёт (входит в B-01 по DL-061)", [], env, null, details,
        [
            "Not a budget (DL-061): the wake-up signal (AutoResetEvent.Set in RaceEventChannel.Publish) is part of the full publication counted in B-01. Shown so that the split of the original B-03 is visible: ring write (section B-03) + wake-up (this section).",
            "The reader drains and waits on DataAvailable as the history thread; the writer waits until the reader took each draft and 100 µs more, so every timed write finds the ring drained and the reader blocked.",
        ], rows);
    }

    private static RaceEventDraft MicroDraft() => RaceEventDraft.Create(RaceEventKind.RaceFlagChanged, 1.0, 2, -1, -1, ValueOrigin.Measured,
        EventQuality.None, new RaceFlagChangedPayload { NewFlags = 1 },
        source: new RaceEventSource(1, 1, 0, HistorySpace.Live, ReplayMode.NotReplay));

    /// <summary>
    /// B-03 by its original definition (11 §2 before DL-061: <c>TryWrite</c> ≤ 200 ns p99 per event, never waits) on
    /// SC-14: every <see cref="RaceEventChannel.TryWrite"/> of 24 hours timed where the service calls it (inside
    /// <c>WriteFrameEvents</c>), with the history thread draining and waiting on <see cref="RaceEventChannel.DataAvailable"/>
    /// as in the app — so the wake-up signal of a write into a drained ring is included. History (DL-061): written with its
    /// honest status by the original budget, asserted nowhere.
    /// </summary>
    private void RecordOriginalB03OnSc14(Sc14PerfRun run, string writtenBy)
    {
        var env = new PerfEnvironment();
        var all = run.TryWriteAll;
        var metric = new PerfMetric("TryWrite p99 per event (SC-14 stream, reader waiting as in the app; original definition)", all.P99, "ns",
            BudgetKind.AtMost, 200, $"timer resolution {1e9 / Stopwatch.Frequency:0.#} ns");
        string status = metric.InBudget ? "PASSED" : "FAILED";
        var rows = new List<ReportRow>
        {
            new("TryWrite into the drained ring (wake-up signalled): p99", run.TryWriteIntoEmpty.P99, "ns", $"{run.TryWriteIntoEmpty.Count} writes"),
            new("TryWrite into a non-empty ring: p99", run.TryWriteIntoNonEmpty.P99, "ns", $"{run.TryWriteIntoNonEmpty.Count} writes"),
        };
        var details = new JsonObject
        {
            ["originalDefinition"] = "11 §2 before DL-061: TryWrite into the channel, ≤ 200 ns p99 per event, never waits (the wake-up of the reader included)",
            ["originalStatus"] = status,
            ["decision"] = "DL-061 (user, variant 1): B-03 is the ring write alone; the full publication with the wake-up is counted in B-01. This section is history: the original result is kept, not asserted.",
            ["allWrites"] = all.ToJson("ns"),
            ["writesIntoDrainedRing"] = run.TryWriteIntoEmpty.ToJson("ns"),
            ["writesIntoNonEmptyRing"] = run.TryWriteIntoNonEmpty.ToJson("ns"),
            ["timerResolutionNs"] = PerfReport.Num(1e9 / Stopwatch.Frequency, 1),
            ["emptyTimestampPairNs"] = run.EmptyTimestampPair.ToJson("ns"),
            ["writtenBy"] = writtenBy,
        };
        Record(PerfReport.OriginalB03Section, "T-PERF-02", "B-03 (исходное определение, до DL-061): TryWrite с пробуждением на SC-14", [metric], env, run, details,
        [
            "History (DL-061): the original definition of B-03, measured as before; its honest status by the original budget is originalStatus. It decides no test and is not counted in the exit code of Summarize-Perf.ps1.",
            "Each call is timed with two Stopwatch timestamps (resolution in details); a write into a drained ring signals the waiting reader (AutoResetEvent.Set in RaceEventChannel.Publish, 05 §7.1) inside TryWrite.",
            "The split of DL-061: the ring write is section B-03, the wake-up alone section B-03/wake-up, and the full publication per frame is in B-01.",
        ], rows, gate: "not asserted in xunit: superseded by DL-061 (user decision, variant 1); honest status by the original budget: " + status,
            supersededBy: "DL-061");
        _out.WriteLine($"{PerfReport.OriginalB03Section}: original definition, honest status {status}");
    }

    /// <summary>
    /// B-16: no channel loss in the 24 h of SC-14 at 8192 slots; how full the ring got. The same channel run also gives
    /// original B-03 on SC-14 (before DL-061): its history section is written here, asserted nowhere.
    /// </summary>
    [Fact]
    [Trait("Category", "Performance")]
    public void T_PERF_02_B16_SC14_no_channel_losses()
    {
        var run = Sc14PerfRun.Data;
        RecordOriginalB03OnSc14(run, writtenBy: nameof(T_PERF_02_B16_SC14_no_channel_losses) + " (history section, DL-061)");
        var env = new PerfEnvironment();
        var metrics = new List<PerfMetric>
        {
            new("lost events in SC-14 (24 h) at 8192 slots", run.Dropped, "events", BudgetKind.AtMost, 0),
        };
        var details = new JsonObject
        {
            ["capacity"] = RaceEventChannel.DefaultCapacity,
            ["eventsOffered"] = run.EventsOffered,
            ["eventsDelivered"] = run.EventsDelivered,
            ["draftsReadByHistory"] = run.Drafts.Count,
            ["peakRingOccupancyObserved"] = run.PeakRingCount,
            ["maxEventsInOneFrame"] = run.MaxPerFrame,
            ["maxEventsIn15Frames(250 ms, the reader's longest wait)"] = run.MaxPer15Frames,
            ["maxEventsIn60Frames(1 s)"] = run.MaxPer60Frames,
            ["frameBufferOverflows"] = run.FrameBufferOverflows,
        };
        Finish("B-16", "T-PERF-02", "Канал событий", metrics, env, run, details,
        [
            "Accelerated SC-14 (class A): the 24 h are simulated in minutes. The 24-hour real-time run of SC-14 (class B) is NOT RUN here.",
            "The history thread runs as in the app (woken by DataAvailable); maxEventsIn15Frames shows the ring needed if it slept its full 250 ms each time.",
            "Forced losses (SC-16) are tested elsewhere (RaceEventChannelTests, LossBoundaryScenarioTests).",
        ]);
        Assert.Equal(run.EventsOffered, run.EventsDelivered);
    }

    // ------------------------------------------------------------------ T-PERF-03: B-04

    /// <summary>
    /// B-04: the drafts the history thread read during SC-14, applied again — one by one through a
    /// <see cref="TimelineRouter"/> (assigns <c>Seq</c>, runs the reducers), each timed; and all at once through a
    /// <see cref="HistoryEngine"/> with its journal in a temporary folder (throughput, the method of T-PERF-03) and
    /// without it.
    /// </summary>
    [Fact]
    [Trait("Category", "Performance")]
    public void T_PERF_03_B04_reducer_apply_and_throughput()
    {
        var run = Sc14PerfRun.Data;
        var env = new PerfEnvironment();
        var drafts = run.Drafts;
        Assert.True(drafts.Count > 1000, $"only {drafts.Count} drafts in SC-14");
        double us = 1e6 / Stopwatch.Frequency;

        // per event: a cold pass (first use in this process, JIT included), then a warm pass on a fresh router
        var cold = new float[drafts.Count];
        var warm = new float[drafts.Count];
        foreach (var times in new[] { cold, warm })
        {
            var router = new TimelineRouter();
            for (int i = 0; i < drafts.Count; i++)
            {
                var d = drafts[i];
                long t0 = Stopwatch.GetTimestamp();
                router.Route(in d);
                times[i] = (float)((Stopwatch.GetTimestamp() - t0) * us);
            }
            Assert.Equal(drafts.Count, router.Counters.Routed);
            Assert.Equal(0, router.Counters.Orphaned);
        }
        var coldStats = Stats.Of(cold, cold.Length);
        var warmStats = Stats.Of(warm, warm.Length);

        var withJournal = Throughput(drafts, journal: true);
        var withoutJournal = Throughput(drafts, journal: false);

        var metrics = new List<PerfMetric>
        {
            new("apply p99 per event (TimelineRouter.Route, warm)", warmStats.P99, "µs", BudgetKind.AtMost, 50),
            new("throughput, HistoryEngine with journal in a temporary folder", withJournal.EventsPerSecond, "events/s", BudgetKind.AtLeast, 20_000),
        };
        var details = new JsonObject
        {
            ["events"] = drafts.Count,
            ["applyWarm"] = warmStats.ToJson("µs"),
            ["applyColdFirstPassWithJit"] = coldStats.ToJson("µs"),
            ["withJournal"] = withJournal.ToJson(),
            ["withoutJournal"] = withoutJournal.ToJson(),
        };
        Finish("B-04", "T-PERF-03", "Применение события редьюсером", metrics, env, run, details,
        [
            "Drafts: the ones the history thread read during the SC-14 run of this class, in order (TelemetryGapDetected included if any).",
            "Per event: TimelineRouter.Route, which assigns Seq and folds the reducers (the history thread does the same per draft). The cold pass is reported, the budget uses the warm one.",
            "Throughput: HistoryEngine.ProcessAvailable over all drafts at once (a burst far above the race rate), journal written by the engine as with recording on (B-05 is not part of PERF-01).",
        ]);
        Assert.True(withJournal.LinesCreated >= 1, "the journal recorded no line: the throughput with journal measured nothing");
    }

    private sealed record ThroughputResult(int Events, double Seconds, double DisposeSeconds, long LinesCreated, long WriteFailures, long Faults, long LastSeq)
    {
        public double EventsPerSecond => Events / Seconds;

        public JsonObject ToJson() => new()
        {
            ["events"] = Events,
            ["seconds"] = PerfReport.Num(Seconds, 4),
            ["eventsPerSecond"] = PerfReport.Num(EventsPerSecond, 0),
            ["finalPassSeconds"] = PerfReport.Num(DisposeSeconds, 4),
            ["journalLinesCreated"] = LinesCreated,
            ["journalWriteFailures"] = WriteFailures,
            ["historyFaults"] = Faults,
            ["lastSeq"] = LastSeq,
            ["class"] = "A",
        };
    }

    private ThroughputResult Throughput(IReadOnlyList<RaceEventDraft> drafts, bool journal)
    {
        string root = Path.Combine(Path.GetTempPath(), "ApexHUD.Tests", "perf01-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var faults = new List<string>();
            var ch = new ReplayChannel(drafts);
            var engine = new HistoryEngine(ch, new HistoryEngineOptions
            {
                OnFault = (m, ex) => faults.Add(m + ": " + ex.Message),
                Journal = journal ? new HistoryJournalOptions { LiveRoot = root, InitialMode = HistoryRecordingMode.LiveRaces } : null,
            });
            long t0 = Stopwatch.GetTimestamp();
            for (int guard = 0; guard < 1_000_000 && engine.ProcessAvailable(); guard++) { }
            long t1 = Stopwatch.GetTimestamp();
            Assert.Equal(drafts.Count, ch.Taken);
            ch.Complete();
            long lastSeq = engine.Current.LastSeq;
            var journalCounters = engine.Diagnostics.Journal;
            engine.Dispose();
            long t2 = Stopwatch.GetTimestamp();
            foreach (var f in faults) _out.WriteLine("history fault: " + f);
            Assert.Empty(faults);
            double f0 = Stopwatch.Frequency;
            return new ThroughputResult(drafts.Count, (t1 - t0) / f0, (t2 - t1) / f0, journalCounters.LinesCreated, journalCounters.WriteFailures, faults.Count, lastSeq);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    // ------------------------------------------------------------------ T-PERF-05: B-07

    /// <summary>
    /// B-07: the MVP strategy pass of <see cref="StrategyEngine"/> (compute and snapshot with alerts and explanations) on
    /// the SC-14 history at 100 points of the race (every 864 s of the 24 h), three passes per point.
    /// </summary>
    [Fact]
    [Trait("Category", "Performance")]
    public void T_PERF_05_B07_strategy_pass_at_100_points()
    {
        var run = Sc14PerfRun.Data;
        var env = new PerfEnvironment();
        var all = run.StrategyAll;
        Assert.Equal(Sc14PerfRun.StrategyPoints * Sc14PerfRun.PassesPerPoint, all.Count);
        var metrics = new List<PerfMetric>
        {
            new("strategy pass p99 (100 points × 3 passes)", all.P99, "ms", BudgetKind.AtMost, 20),
        };
        var details = new JsonObject
        {
            ["allPasses"] = all.ToJson("ms"),
            ["firstPassAtEachPoint"] = run.StrategyFirst.ToJson("ms"),
            ["engineOwnPassTimes"] = new JsonObject
            {
                ["samples"] = run.EnginePassTimes.Samples,
                ["p50Ms"] = PerfReport.Num(run.EnginePassTimes.P50Ms, 4),
                ["p99Ms"] = PerfReport.Num(run.EnginePassTimes.P99Ms, 4),
                ["note"] = "StrategyEngine.PassTimes (INT-08-f2): its last window of published passes",
            },
            ["entriesWithNetPositionAtLastPoint"] = run.RankedAtLastPoint,
            ["entriesAtLastPoint"] = run.EntriesAtLastPoint,
            ["passesRetried"] = run.StrategyRetries,
            ["firstPassByPoint"] = new JsonObject
            {
                ["scenarioSeconds"] = new JsonArray(run.PointSessionTimes.Select(t => (JsonNode)JsonValue.Create(t)!).ToArray()),
                ["ms"] = new JsonArray(run.FirstPassMsByPoint.Select(t => (JsonNode)JsonValue.Create(t)!).ToArray()),
                ["class"] = "A",
            },
            ["strategyFaults"] = run.StrategyFaults.Count,
        };
        Finish("B-07", "T-PERF-05", "Проход стратегии, MVP", metrics, env, run, details,
        [
            "Each pass is StrategyEngine.Step on the test thread with a manual clock (trigger, clock past debounce and minimum interval); the history thread is caught up and idle.",
            "Points: SessionTime 864 s × k, k = 1…100, of the same SC-14 run; the own entry is the simulator's player car (SetOwnEntry, as a user would).",
        ]);
        Assert.Empty(run.StrategyFaults);
        Assert.True(run.RankedAtLastPoint > 0, "the strategy ranked nobody: the pass measured an empty computation");
    }

    // ------------------------------------------------------------------ shared

    private void Finish(string budgetId, string testId, string title, List<PerfMetric> metrics, PerfEnvironment env, Sc14PerfRun? run,
        JsonObject details, IEnumerable<string> notes, IEnumerable<ReportRow>? reportRows = null, string? gate = null)
    {
        Record(budgetId, testId, title, metrics, env, run, details, notes, reportRows, gate);
        PerfReport.AssertHardLimits(budgetId, metrics);
    }

    /// <summary>Writes the section and prints it; asserts nothing.</summary>
    private void Record(string budgetId, string testId, string title, List<PerfMetric> metrics, PerfEnvironment env, Sc14PerfRun? run,
        JsonObject details, IEnumerable<string> notes, IEnumerable<ReportRow>? reportRows = null, string? gate = null, string? supersededBy = null)
    {
        var conditions = env.Close();
        conditions["scenario"] = run is null ? "channel alone (no scenario)" : Scenario;
        if (run is not null) conditions["sc14Run"] = run.Conditions.DeepClone();
        var rows = reportRows?.ToList() ?? [];
        PerfReport.Write(budgetId, testId, title, metrics, conditions, details, notes, gate, rows, supersededBy);
        foreach (var m in metrics) _out.WriteLine(budgetId + ": " + m.Describe() + (m.InBudget ? " — in budget" : m.OverHardLimit ? " — VIOLATION ≥ 50 %" : " — over budget (< 50 %)"));
        foreach (var r in rows) _out.WriteLine(budgetId + " (report only): " + r.Name + " = " + r.Value.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) + " " + r.Unit + ", class A");
        if (gate is not null) _out.WriteLine(budgetId + ": " + gate);
        _out.WriteLine(details.ToJsonString());
    }

    /// <summary>The drafts of a run handed to a <see cref="HistoryEngine"/> as its channel (reader side only).</summary>
    private sealed class ReplayChannel(IReadOnlyList<RaceEventDraft> drafts) : IRaceEventChannel, IDisposable
    {
        private readonly ManualResetEvent _signal = new(true);
        private bool _completed;

        public int Taken { get; private set; }

        public bool TryWrite(in RaceEventDraft draft) => throw new NotSupportedException("replay: reader side only");
        public void AccountDropped(int count, double fromSessionTime, double toSessionTime) => throw new NotSupportedException("replay: reader side only");
        public void BeginGeneration(long sourceGeneration) { }
        public void Complete() => _completed = true;

        public int Drain(Span<RaceEventDraft> into)
        {
            int n = Math.Min(into.Length, drafts.Count - Taken);
            for (int i = 0; i < n; i++) into[i] = drafts[Taken + i];
            Taken += n;
            return n;
        }

        public bool TryTakeFinalGap(out AccumulatedGap gap)
        {
            gap = default;
            return false;
        }

        public WaitHandle DataAvailable => _signal;
        public ulong DroppedTotal => 0;

        public RaceEventChannelState State => new(drafts.Count, drafts.Count - Taken,
            Taken > 0 ? drafts[Taken - 1].Header.ExtractorSeq : 0, 0, 1, AccumulatedGap.Empty(1), _completed);

        public void Dispose() => _signal.Dispose();
    }
}

/// <summary>Extra bytes (with − without extraction) on one kind of frame.</summary>
internal sealed class AllocClass
{
    public long Frames, NonZero, Total, Max = long.MinValue, Min = long.MaxValue;

    public void Add(long extra)
    {
        Frames++;
        Total += extra;
        if (extra != 0) NonZero++;
        if (extra > Max) Max = extra;
        if (extra < Min) Min = extra;
    }

    public double Mean => Frames == 0 ? double.NaN : Total / (double)Frames;

    public JsonObject ToJson() => new()
    {
        ["frames"] = Frames,
        ["framesWithExtraBytes"] = NonZero,
        ["totalExtraBytes"] = Total,
        ["meanExtraBytes"] = PerfReport.Num(Mean, 1),
        ["maxExtraBytes"] = Frames == 0 ? null : Max,
        ["minExtraBytes"] = Frames == 0 ? null : Min,
        ["class"] = "A",
    };
}

/// <summary>
/// Extra bytes by kind of frame. Frames during whose measurement the runtime itself acted — a GC paused it, or a method
/// was JIT-compiled anywhere in the process — are kept apart (<c>…Disturbed</c>): there the per-thread counter can count
/// bytes nobody allocated, or the two builders ran different machine code of the same method, so they are reported but
/// do not decide the budgets.
/// </summary>
internal sealed class AllocBreakdown
{
    public readonly AllocClass Quiet = new(), Sample = new(), Events = new(), SessionInfo = new();
    public readonly AllocClass QuietDisturbed = new(), SampleDisturbed = new(), EventsDisturbed = new(), SessionInfoDisturbed = new();
    public long OffBytes, OnBytes, MinExtra = long.MaxValue, MinExtraDisturbed = long.MaxValue;

    public void Add(long extra, bool sessionInfoChanged, bool events, bool newSample, bool disturbed)
    {
        if (disturbed) { if (extra < MinExtraDisturbed) MinExtraDisturbed = extra; }
        else if (extra < MinExtra) MinExtra = extra;
        var c = sessionInfoChanged ? (disturbed ? SessionInfoDisturbed : SessionInfo)
            : events ? (disturbed ? EventsDisturbed : Events)
            : newSample ? (disturbed ? SampleDisturbed : Sample)
            : disturbed ? QuietDisturbed : Quiet;
        c.Add(extra);
    }

    /// <summary>Mean extra bytes per frame without SessionInfo change, undisturbed frames.</summary>
    public double MeanWithoutSessionInfo => (Quiet.Total + Sample.Total + Events.Total) / (double)(Quiet.Frames + Sample.Frames + Events.Frames);

    /// <summary>The same over every frame without SessionInfo change, disturbed ones included.</summary>
    public double MeanWithoutSessionInfoAllFrames =>
        (Quiet.Total + Sample.Total + Events.Total + QuietDisturbed.Total + SampleDisturbed.Total + EventsDisturbed.Total)
        / (double)(Quiet.Frames + Sample.Frames + Events.Frames + QuietDisturbed.Frames + SampleDisturbed.Frames + EventsDisturbed.Frames);

    public double MeanAll => (OnBytes - OffBytes) / (double)(Quiet.Frames + Sample.Frames + Events.Frames + SessionInfo.Frames
        + QuietDisturbed.Frames + SampleDisturbed.Frames + EventsDisturbed.Frames + SessionInfoDisturbed.Frames);
}

/// <summary>A quiet frame whose extra bytes were not 0, with what the runtime did during it.</summary>
internal readonly record struct QuietFrameRecord(long Frame, double SessionTime, bool OnBuiltFirst, long OffBytes, long OnBytes,
    bool GcPauseInOff, bool GcPauseInOn, long JitInProcess, long JitOnThisThread)
{
    public JsonObject ToJson() => new()
    {
        ["frame"] = Frame,
        ["sessionTime"] = SessionTime,
        ["onBuiltFirst"] = OnBuiltFirst,
        ["bytesWithout"] = OffBytes,
        ["bytesWith"] = OnBytes,
        ["extraBytes"] = OnBytes - OffBytes,
        ["gcPauseInWithout"] = GcPauseInOff,
        ["gcPauseInWith"] = GcPauseInOn,
        ["methodsJitCompiledInProcess"] = JitInProcess,
        ["methodsJitCompiledOnThisThread"] = JitOnThisThread,
        ["class"] = "A",
    };
}

/// <summary>
/// One unpaced 24-hour run of SC-14, shared by the tests of <see cref="RaceControlPerfTests"/> (built once, on first use;
/// immutable afterwards). On the test thread, frame by frame, as the telemetry thread of the app: the simulator steps,
/// then two <see cref="SnapshotBuilder"/>s build the same frame — without extraction and with it plus the channel write
/// (<c>TelemetryService.WriteFrameEvents</c>) — timed and with the per-thread allocation counter read around each. The
/// <see cref="HistoryEngine"/> runs on its own thread (as in the app, woken by the channel). At 100 points of the race the
/// telemetry loop pauses, waits until the history has read everything written, and times strategy passes. No file IO,
/// no log (<c>Log.FilePath = null</c>), no window, no iRacing.
/// </summary>
internal sealed class Sc14PerfRun
{
    public const string ScenarioId = "SC-14";
    public const double RaceSeconds = 24 * 3600;
    public const int StrategyPoints = 100, PassesPerPoint = 3;
    private const int MaxTimedWrites = 1 << 18;
    private const byte FrameNoEvents = 0, FrameEvents = 1, FrameEventsWakeup = 2;

    private static readonly Lazy<Sc14PerfRun> s_data = new(() => new Sc14PerfRun(), LazyThreadSafetyMode.ExecutionAndPublication);

    public static Sc14PerfRun Data => s_data.Value;

    public long Frames { get; }
    public Stats OffMicros { get; }
    public Stats OnMicros { get; }
    public AllocBreakdown Alloc { get; } = new();
    public long EventsOffered { get; private set; }
    public long EventsDelivered { get; private set; }
    public long FramesWithEvents { get; private set; }
    public double Dropped { get; }
    public int PeakRingCount { get; private set; }
    public int MaxPerFrame { get; private set; }
    public int MaxPer15Frames { get; private set; }
    public int MaxPer60Frames { get; private set; }
    public long FrameBufferOverflows { get; private set; }
    /// <summary>Frames during whose measurement (either builder) <see cref="GC.GetTotalPauseDuration"/> moved.</summary>
    public long FramesWithGcPause { get; private set; }
    /// <summary>Frames during which a method was JIT-compiled anywhere in the process (tier-up, OSR, first call).</summary>
    public long FramesWithJit { get; private set; }
    private const int MaxListedQuietFrames = 64;
    /// <summary>The first quiet frames (no events, no SessionInfo change, no new sample) whose extra bytes were not 0.</summary>
    public List<QuietFrameRecord> QuietFramesWithExtraBytes { get; } = new(MaxListedQuietFrames);
    /// <summary>Paired addition per frame (on − off of the same frame, µs) on the frames with events (DL-061, report only).</summary>
    public Stats AddedOnFramesWithEvents { get; }
    /// <summary>The same on the frames with events where a write found the ring drained (the wake-up was signalled).</summary>
    public Stats AddedOnFramesWithWakeup { get; }
    /// <summary>The same on the frames with events where no write found the ring drained.</summary>
    public Stats AddedOnFramesWithEventsNoWakeup { get; }
    public Stats AddedOnFramesWithoutEvents { get; }
    public Stats AddedOnAllFrames { get; }
    /// <summary>Writes that found the ring empty (count 0 before them): each signalled the reader (a lower bound of the wake-ups).</summary>
    public long WritesIntoDrainedRing { get; }
    public long FramesWithWakeup { get; }
    public Stats TryWriteAll { get; }
    public Stats TryWriteIntoEmpty { get; }
    public Stats TryWriteIntoNonEmpty { get; }
    public Stats EmptyTimestampPair { get; }
    public List<RaceEventDraft> Drafts { get; } = new(1 << 17);
    public Stats StrategyAll { get; }
    public Stats StrategyFirst { get; }
    public global::ApexHUD.Core.RaceControl.DurationStats EnginePassTimes { get; }
    public int StrategyRetries { get; private set; }
    /// <summary>Scenario time (s) of each strategy point and the time of its first pass (ms), in race order.</summary>
    public List<double> PointSessionTimes { get; } = new(StrategyPoints);
    public List<double> FirstPassMsByPoint { get; private set; } = new();
    public List<string> StrategyFaults { get; } = new();
    public int RankedAtLastPoint { get; private set; }
    public int EntriesAtLastPoint { get; private set; }
    public JsonObject Conditions { get; }

    private Sc14PerfRun()
    {
        Log.FilePath = null;
        var env = new PerfEnvironment();
        int gc0 = GC.CollectionCount(0), gc1 = GC.CollectionCount(1), gc2 = GC.CollectionCount(2);
        var pause0 = GC.GetTotalPauseDuration();
        var sim = EnduranceScenarios.Get(ScenarioId).Create();
        long total = (long)Math.Round(RaceSeconds * RaceSimulator.Hz);
        long pointEvery = total / StrategyPoints;

        var off = new SnapshotBuilder();
        var on = new SnapshotBuilder();
        var optOff = new BuildOptions { EmitRaceEvents = false };
        var optOn = new BuildOptions { EmitRaceEvents = true };
        var stamp = new RaceEventSource(1, 1, 0, HistorySpace.Live, ReplayMode.NotReplay);
        on.EventSource = stamp;
        Func<string> yaml = () => sim.Yaml;

        using var channel = new RaceEventChannel(RaceEventChannel.DefaultCapacity);
        channel.BeginGeneration(stamp.SourceGeneration);
        var timed = new TimedChannel(channel, MaxTimedWrites);
        var live = new LiveView(on);
        var historyFaults = new List<string>();
        var history = new HistoryEngine(channel, new HistoryEngineOptions
        {
            OnFault = (m, ex) => { lock (historyFaults) historyFaults.Add(m + ": " + ex.Message); },
            LiveSample = live,
        });
        var drafts = Drafts;
        history.BeforeDraft = d => drafts.Add(d); // the history thread only
        var clock = new RigClock();
        var strategy = new StrategyEngine(history, live, StrategySettings.Default, clock,
            logError: (m, ex) => { lock (StrategyFaults) StrategyFaults.Add(m + ": " + ex.Message); });
        var passes = new List<float>(StrategyPoints * PassesPerPoint);
        var firstPasses = new List<float>(StrategyPoints);

        var offTimes = new float[total];
        var onTimes = new float[total];
        var frameKind = new byte[total]; // FrameNoEvents, FrameEvents, FrameEventsWakeup (B-01 paired addition, DL-061)
        var window = new int[60];
        int sum15 = 0, sum60 = 0, outages = 0, lastVersion = int.MinValue;
        LiveRaceSample? lastSample = null;
        double us = 1e6 / Stopwatch.Frequency;
        history.Start();

        var frame = sim.Frame;
        int version = 0;
        var wall = Stopwatch.StartNew();
        for (long f = 0; f < total; f++)
        {
            sim.Step();
            if (sim.IsSimExited || sim.IsFrozen) outages++;
            frame = sim.Frame;
            version = sim.SessionInfoVersion;
            bool siChanged = version != lastVersion;
            lastVersion = version;

            long offAlloc, onAlloc, offTicks, onTicks;
            bool offPaused, onPaused;
            // JIT anywhere in the process during the frame (tier-up, OSR, first call): the two builders may then run
            // different machine code of the same method on this frame (B-02 counts such frames apart).
            long jitAll0 = JitInfo.GetCompiledMethodCount(currentThread: false);
            long jitOwn0 = JitInfo.GetCompiledMethodCount(currentThread: true);
            long drained0 = timed.WritesIntoDrainedRing;
            if ((f & 1) == 0)
            {
                (offTicks, offAlloc, offPaused) = BuildOff();
                (onTicks, onAlloc, onPaused) = BuildOn();
            }
            else
            {
                (onTicks, onAlloc, onPaused) = BuildOn();
                (offTicks, offAlloc, offPaused) = BuildOff();
            }
            long jitAll = JitInfo.GetCompiledMethodCount(currentThread: false) - jitAll0;
            long jitOwn = JitInfo.GetCompiledMethodCount(currentThread: true) - jitOwn0;
            bool paused = offPaused || onPaused;
            if (paused) FramesWithGcPause++;
            if (jitAll != 0) FramesWithJit++;
            offTimes[f] = (float)(offTicks * us);
            onTimes[f] = (float)(onTicks * us);

            int n = on.Events.Count;
            FrameBufferOverflows += on.Events.OverflowCount;
            var sample = on.LiveSample;
            bool newSample = !ReferenceEquals(sample, lastSample);
            lastSample = sample;
            long extra = onAlloc - offAlloc;
            Alloc.OffBytes += offAlloc;
            Alloc.OnBytes += onAlloc;
            bool disturbed = paused || jitAll != 0;
            Alloc.Add(extra, siChanged, n > 0, newSample, disturbed);
            if (extra != 0 && !siChanged && n == 0 && !newSample && QuietFramesWithExtraBytes.Count < MaxListedQuietFrames)
                QuietFramesWithExtraBytes.Add(new QuietFrameRecord(f, Math.Round(sim.Time, 3), (f & 1) == 1, offAlloc, onAlloc,
                    offPaused, onPaused, jitAll, jitOwn));

            frameKind[f] = n == 0 ? FrameNoEvents : timed.WritesIntoDrainedRing != drained0 ? FrameEventsWakeup : FrameEvents;
            if (n > 0) FramesWithEvents++;
            if (n > MaxPerFrame) MaxPerFrame = n;
            int slot = (int)(f % 60);
            sum60 += n - window[slot];
            sum15 += n - window[(int)((f + 45) % 60)];
            window[slot] = n;
            if (sum15 > MaxPer15Frames) MaxPer15Frames = sum15;
            if (sum60 > MaxPer60Frames) MaxPer60Frames = sum60;

            if ((f + 1) % pointEvery == 0) StrategyPoint(f + 1 == total);
        }
        wall.Stop();

        WaitForHistory();
        channel.Complete();
        history.Dispose();
        strategy.Dispose();
        if (outages != 0) throw new InvalidOperationException($"SC-14 had {outages} frames with the sim exited or frozen; the run assumes none");
        lock (historyFaults)
            if (historyFaults.Count > 0) throw new InvalidOperationException("history faults: " + string.Join("; ", historyFaults));

        Frames = total;
        // Paired additions first: Stats.Of sorts the arrays in place.
        AddedOnFramesWithEvents = Paired(k => k != FrameNoEvents);
        AddedOnFramesWithWakeup = Paired(k => k == FrameEventsWakeup);
        AddedOnFramesWithEventsNoWakeup = Paired(k => k == FrameEvents);
        AddedOnFramesWithoutEvents = Paired(k => k == FrameNoEvents);
        AddedOnAllFrames = Paired(_ => true);
        FramesWithWakeup = AddedOnFramesWithWakeup.Count;
        WritesIntoDrainedRing = timed.WritesIntoDrainedRing;
        OffMicros = Stats.Of(offTimes, offTimes.Length);
        OnMicros = Stats.Of(onTimes, onTimes.Length);
        EventsOffered = timed.Offered;
        EventsDelivered = timed.Delivered;
        Dropped = channel.DroppedTotal;
        PeakRingCount = timed.PeakCount;
        TryWriteAll = timed.All();
        TryWriteIntoEmpty = timed.Split(empty: true);
        TryWriteIntoNonEmpty = timed.Split(empty: false);
        EmptyTimestampPair = TimestampPair();
        FirstPassMsByPoint = firstPasses.Select(x => Math.Round((double)x, 3)).ToList();
        StrategyAll = Stats.Of(passes);
        StrategyFirst = Stats.Of(firstPasses);
        EnginePassTimes = strategy.PassTimes;

        Conditions = env.Close();
        Conditions["simulatedSeconds"] = RaceSeconds;
        Conditions["framesAt60Hz"] = total;
        Conditions["telemetryLoopWallSeconds"] = Math.Round(wall.Elapsed.TotalSeconds, 1);
        Conditions["timesRealTime"] = Math.Round(RaceSeconds / wall.Elapsed.TotalSeconds, 1);
        Conditions["cars"] = sim.Cars.Count;
        Conditions["framesWithGcPauseInTheMeasurement"] = FramesWithGcPause;
        Conditions["framesWithJitInProcess"] = FramesWithJit;
        Conditions["gcCollectionsDuringRun"] = new JsonObject
        {
            ["gen0"] = GC.CollectionCount(0) - gc0, ["gen1"] = GC.CollectionCount(1) - gc1, ["gen2"] = GC.CollectionCount(2) - gc2,
        };
        Conditions["gcPauseSecondsDuringRun"] = Math.Round((GC.GetTotalPauseDuration() - pause0).TotalSeconds, 3);
        Conditions["gcLatencyMode"] = System.Runtime.GCSettings.LatencyMode.ToString();
        Conditions["historyThread"] = "started (BelowNormal), woken by the channel as in the app";
        Conditions["note"] = "Class A: accelerated, unpaced. Not the 24-hour real-time run (class B).";

        // on − off of the same frame (µs), over the frames whose kind matches.
        Stats Paired(Func<byte, bool> match)
        {
            var d = new List<float>();
            for (long i = 0; i < total; i++)
                if (match(frameKind[i])) d.Add(onTimes[i] - offTimes[i]);
            return Stats.Of(d);
        }

        // The GC pause total is read outside the allocation reads, which are outside the timed part: a pause anywhere in
        // the allocation window moves it (B-02 counts such frames apart).
        (long Ticks, long Bytes, bool Paused) BuildOff()
        {
            var p0 = GC.GetTotalPauseDuration();
            long a0 = GC.GetAllocatedBytesForCurrentThread();
            long t0 = Stopwatch.GetTimestamp();
            off.UpdateSessionInfo(version, yaml);
            off.Build(frame, optOff);
            long t1 = Stopwatch.GetTimestamp();
            long a1 = GC.GetAllocatedBytesForCurrentThread();
            return (t1 - t0, a1 - a0, GC.GetTotalPauseDuration() != p0);
        }

        (long Ticks, long Bytes, bool Paused) BuildOn()
        {
            var p0 = GC.GetTotalPauseDuration();
            long a0 = GC.GetAllocatedBytesForCurrentThread();
            long t0 = Stopwatch.GetTimestamp();
            on.UpdateSessionInfo(version, yaml);
            on.Build(frame, optOn);
            TelemetryService.WriteFrameEvents(timed, on.Events, in stamp);
            long t1 = Stopwatch.GetTimestamp();
            long a1 = GC.GetAllocatedBytesForCurrentThread();
            return (t1 - t0, a1 - a0, GC.GetTotalPauseDuration() != p0);
        }

        void WaitForHistory()
        {
            var sw = Stopwatch.StartNew();
            while (history.Diagnostics.Router.Routed < timed.Delivered)
            {
                if (sw.Elapsed > TimeSpan.FromMinutes(1))
                    throw new TimeoutException($"history did not catch up: routed {history.Diagnostics.Router.Routed} of {timed.Delivered}");
                Thread.Sleep(1);
            }
        }

        void StrategyPoint(bool last)
        {
            WaitForHistory();
            var h = history.Current;
            if (h.OwnEntryId is null)
            {
                foreach (var e in h.Entries)
                {
                    if (e == null || e.Identity.CarIdx != sim.PlayerIdx || e.Identity.IsSpectator || e.Identity.IsPaceCar) continue;
                    long applied = history.Diagnostics.Router.CommandsApplied;
                    if (history.TryEnqueue(new SetOwnEntry(e.EntryId)))
                    {
                        var sw = Stopwatch.StartNew();
                        while (history.Diagnostics.Router.CommandsApplied == applied && sw.Elapsed < TimeSpan.FromSeconds(30)) Thread.Sleep(1);
                    }
                    break;
                }
            }
            for (int k = 0; k < PassesPerPoint; k++)
            {
                for (int attempt = 0; ; attempt++)
                {
                    int before = strategy.SnapshotsPublished;
                    // The engine's own schedule (05 §8): the trigger is noticed now, the pass is due after the debounce
                    // and the minimum interval; only the step that runs the pass is timed.
                    strategy.Trigger();
                    strategy.Step();
                    clock.Advance(1.5);
                    if (strategy.SnapshotsPublished != before) throw new InvalidOperationException("the strategy computed inside its debounce");
                    long t0 = Stopwatch.GetTimestamp();
                    strategy.Step();
                    long t1 = Stopwatch.GetTimestamp();
                    if (strategy.SnapshotsPublished == before + 1)
                    {
                        float ms = (float)((t1 - t0) * 1000.0 / Stopwatch.Frequency);
                        passes.Add(ms);
                        if (k == 0)
                        {
                            firstPasses.Add(ms);
                            PointSessionTimes.Add(Math.Round(sim.Time, 1));
                        }
                        break;
                    }
                    if (attempt >= 5) throw new InvalidOperationException($"strategy published no pass at frame {sim.Frame.Tick} (started {strategy.ComputationsStarted}, cancelled {strategy.ComputationsCancelled}, failed {strategy.ComputationsFailed})");
                    StrategyRetries++;
                }
            }
            if (last)
            {
                var s = strategy.Current!;
                EntriesAtLastPoint = s.Entries.Count(e => e is not null);
                RankedAtLastPoint = s.Entries.Count(e => e is { NetPosition.IsKnown: true });
            }
        }
    }

    /// <summary>Two consecutive Stopwatch timestamps with nothing between them (ns): the floor of a per-call timing.</summary>
    internal static Stats TimestampPair()
    {
        var a = new float[100_000];
        double ns = 1e9 / Stopwatch.Frequency;
        for (int i = 0; i < a.Length; i++)
        {
            long t0 = Stopwatch.GetTimestamp();
            a[i] = (float)((Stopwatch.GetTimestamp() - t0) * ns);
        }
        return Stats.Of(a, a.Length);
    }

    private sealed class LiveView(SnapshotBuilder builder) : ILiveRaceSampleView
    {
        public LiveRaceSample? Current => builder.LiveSample;
    }

    /// <summary>
    /// The channel as the service writes it, with every <see cref="TryWrite"/> timed (Stopwatch, no allocation: fixed
    /// arrays; writes past the capacity are delivered but not timed) and the ring occupancy seen before it.
    /// </summary>
    private sealed class TimedChannel(RaceEventChannel inner, int capacity) : IRaceEventChannel
    {
        private readonly float[] _ns = new float[capacity];
        private readonly bool[] _intoEmpty = new bool[capacity];
        private readonly double _nsPerTick = 1e9 / Stopwatch.Frequency;
        private int _timed;

        public long Offered { get; private set; }
        public long Delivered { get; private set; }
        public int PeakCount { get; private set; }
        /// <summary>Writes that found the ring empty: each of them signalled the reader in <c>Publish</c> (head ≥ old tail).</summary>
        public long WritesIntoDrainedRing { get; private set; }

        public bool TryWrite(in RaceEventDraft draft)
        {
            int count = inner.Count;
            if (count > PeakCount) PeakCount = count;
            if (count == 0) WritesIntoDrainedRing++;
            long t0 = Stopwatch.GetTimestamp();
            bool ok = inner.TryWrite(in draft);
            long t1 = Stopwatch.GetTimestamp();
            Offered++;
            if (ok) Delivered++;
            if (_timed < _ns.Length)
            {
                _ns[_timed] = (float)((t1 - t0) * _nsPerTick);
                _intoEmpty[_timed] = count == 0;
                _timed++;
            }
            return ok;
        }

        public Stats All() => Stats.Of((float[])_ns.Clone(), _timed);

        public Stats Split(bool empty)
        {
            var list = new List<float>();
            for (int i = 0; i < _timed; i++)
                if (_intoEmpty[i] == empty) list.Add(_ns[i]);
            return Stats.Of(list);
        }

        public void AccountDropped(int count, double fromSessionTime, double toSessionTime)
        {
            Offered += count;
            inner.AccountDropped(count, fromSessionTime, toSessionTime);
        }

        public void BeginGeneration(long sourceGeneration) => inner.BeginGeneration(sourceGeneration);
        public void Complete() => inner.Complete();
        public int Drain(Span<RaceEventDraft> into) => inner.Drain(into);
        public bool TryTakeFinalGap(out AccumulatedGap gap) => inner.TryTakeFinalGap(out gap);
        public WaitHandle DataAvailable => inner.DataAvailable;
        public ulong DroppedTotal => inner.DroppedTotal;
        public RaceEventChannelState State => inner.State;
    }
}
