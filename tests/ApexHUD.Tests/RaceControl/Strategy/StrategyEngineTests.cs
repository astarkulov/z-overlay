using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.RaceControl.Strategy;
using ApexHUD.Core.Telemetry;
using ApexHUD.Core.Telemetry.Simulation;
using ApexHUD.Tests.RaceControl.Composition;
using ApexHUD.Tests.RaceControl.Scenarios;
using ApexHUD.Tests.RaceControl.Storage;
using Xunit.Abstractions;

namespace ApexHUD.Tests.RaceControl.Strategy;

internal sealed class FakeHistoryView : IHistoryView
{
    public FakeHistoryView(RaceHistoryState state) => Current = state;
    public RaceHistoryState Current { get; set; }
    public long Version { get; private set; } = 1;
    public event Action<long>? VersionChanged;
    public void Bump()
    {
        Version++;
        VersionChanged?.Invoke(Version);
    }
}

internal sealed class FakeLiveView : ILiveRaceSampleView
{
    public LiveRaceSample? Current { get; set; }
}

/// <summary>
/// MATH-02: the strategy thread (05 §8) — debounce 250 ms, at most once a second, never per telemetry frame,
/// cancellation between participants, error → the previous snapshot marked stale (05 §13, AC-M-17) — the pass of
/// <see cref="StrategyCalculator"/> over a synthetic history (current pit counted once, 07 §13 case 1, П1), and
/// T-MATH-14: "почему изменилось" (07 §10). Times come from a manual clock; expected numbers are hand-computed
/// (arithmetic in the comments) or invariants. Everything is synthetic.
/// </summary>
public class StrategyEngineTests
{
    private static readonly StrategyComputation Empty = new();
    private static readonly Action<string, Exception> NoLog = (_, _) => { };

    private static RaceHistoryState History(int? own = 0) => Fx.History(5000, Fx.Entry(0), Fx.Entry(1)) with { OwnEntryId = own };

    private static double Seconds(FakeTime t) => t.GetTimestamp() / (double)t.TimestampFrequency;

    // ================================================================== frequency (05 §8)

    [Fact]
    public void First_computation_waits_for_the_250_ms_debounce()
    {
        var time = new FakeTime();
        int calls = 0;
        using var engine = new StrategyEngine(new FakeHistoryView(History()), new FakeLiveView(), time: time,
            compute: (_, _, _, _) => { calls++; return Empty; }, logError: NoLog);
        Assert.Equal(0.25, engine.Step(), 6);
        time.Advance(TimeSpan.FromMilliseconds(200));
        engine.Step();
        Assert.Equal(0, calls);
        Assert.Null(engine.Current);
        time.Advance(TimeSpan.FromMilliseconds(50));
        engine.Step();
        Assert.Equal(1, calls);
        Assert.NotNull(engine.Current);
        Assert.False(engine.Current!.IsStale);
    }

    [Fact]
    public void A_burst_of_history_versions_computes_at_most_once_a_second_and_is_not_starved()
    {
        var time = new FakeTime();
        var history = new FakeHistoryView(History());
        var starts = new List<double>();
        using var engine = new StrategyEngine(history, new FakeLiveView(), time: time,
            compute: (_, _, _, _) => { starts.Add(Seconds(time)); return Empty; }, logError: NoLog);
        for (int ms = 0; ms <= 3000; ms += 10)
        {
            if (ms % 100 == 0) history.Bump();
            engine.Step();
            time.Advance(TimeSpan.FromMilliseconds(10));
        }
        // A new version every 100 ms for 3 s: starts at 1.0 (burst capped by MaxDebounce) and 2.1 s.
        Assert.InRange(starts.Count, 2, 4);
        for (int i = 1; i < starts.Count; i++) Assert.True(starts[i] - starts[i - 1] >= 1.0 - 1e-9, "two passes less than 1 s apart");
    }

    [Fact]
    public void A_single_trigger_right_after_a_pass_waits_for_the_1_s_minimum_interval()
    {
        var time = new FakeTime();
        double t0 = Seconds(time);
        var history = new FakeHistoryView(History());
        var starts = new List<double>();
        using var engine = new StrategyEngine(history, new FakeLiveView(), time: time,
            compute: (_, _, _, _) => { starts.Add(Seconds(time) - t0); return Empty; }, logError: NoLog);
        for (int ms = 0; ms <= 3000; ms += 10)
        {
            if (ms == 300) history.Bump();   // one new version 50 ms after the first pass
            engine.Step();
            time.Advance(TimeSpan.FromMilliseconds(10));
        }
        // First pass at 0.25 s (debounce). The trigger at 0.30 s is debounced to 0.55 s, but the next start is held to
        // 0.25 + 1 = 1.25 s (05 §8 "минимум 1 с между расчётами"); nothing else is due afterwards.
        Assert.Equal(2, starts.Count);
        Assert.Equal(0.25, starts[0], 6);
        Assert.Equal(1.25, starts[1], 6);
    }

    [Fact]
    public void The_schedule_keeps_1_s_between_starts_for_triggers_and_ticks()
    {
        // Hand values: a start at 10.0 s; a trigger at 10.05 s is debounced to 10.30 s and held to 11.0 s.
        var s = new StrategySchedule(StrategySettings.Default);
        s.Started(10.0);
        s.Trigger(10.05);
        Assert.Equal(11.0, s.DueAt(false), 9);
        Assert.Equal(11.0, s.DueAt(true), 9);
        // A trigger long after the last start: only the debounce applies (12.0 + 0.25).
        s.Started(11.0);
        s.Trigger(12.0);
        Assert.Equal(12.25, s.DueAt(false), 9);
        // A faster tick setting cannot beat the minimum interval: 0.1 s tick → still 1 s after the start.
        var fast = new StrategySchedule(StrategySettings.Default with { Tick = TimeSpan.FromMilliseconds(100) });
        fast.Started(20.0);
        Assert.Equal(21.0, fast.DueAt(true), 9);
        Assert.True(double.IsPositiveInfinity(fast.DueAt(false)));
    }

    [Fact]
    public void Telemetry_frames_alone_never_drive_the_strategy_faster_than_the_1_Hz_tick()
    {
        var time = new FakeTime();
        var live = new FakeLiveView { Current = Fx.Live(1000) };
        int calls = 0;
        using var engine = new StrategyEngine(new FakeHistoryView(History()), live, time: time,
            compute: (_, _, _, _) => { calls++; return Empty; }, logError: NoLog);
        // 60 Hz frames for 5 s: 300 new samples, no history change.
        for (int frame = 0; frame < 300; frame++)
        {
            live.Current = Fx.Live(1000 + frame / 60.0);
            engine.Step();
            time.Advance(TimeSpan.FromTicks(TimeSpan.TicksPerSecond / 60));
        }
        Assert.InRange(calls, 4, 6);   // 0.25, 1.25, 2.25, 3.25, 4.25 s
        // The session time stops (paused source): no tick, no pass.
        int before = calls;
        for (int i = 0; i < 300; i++)
        {
            engine.Step();
            time.Advance(TimeSpan.FromMilliseconds(10));
        }
        Assert.Equal(before + 1, calls);   // at most the one pass for the last moved sample
    }

    // ================================================================== cancellation (05 §8)

    [Fact]
    public void A_new_trigger_cancels_the_running_pass_between_participants_and_it_is_never_published()
    {
        var time = new FakeTime();
        StrategyEngine? engine = null;
        int run = 0, visitedFirst = 0;
        engine = new StrategyEngine(new FakeHistoryView(History()), new FakeLiveView(), time: time, logError: NoLog,
            compute: (_, _, _, ct) =>
            {
                run++;
                for (int participant = 0; participant < 10; participant++)
                {
                    ct.ThrowIfCancellationRequested();
                    if (run == 1) visitedFirst++;
                    if (run == 1 && participant == 3) engine!.Trigger();   // a new history version arrives
                }
                return new StrategyComputation { SessionTime = run };
            });
        using (engine)
        {
            engine.Step();   // the thread wakes and notices the trigger at once
            time.Advance(TimeSpan.FromMilliseconds(250));
            engine.Step();
            Assert.Equal(4, visitedFirst);                  // stopped at the next participant
            Assert.Equal(1, engine.ComputationsCancelled);
            Assert.Equal(0, engine.SnapshotsPublished);
            Assert.Null(engine.Current);

            time.Advance(TimeSpan.FromSeconds(1));          // the retry after the debounce and the 1 s interval
            engine.Step();
            Assert.Equal(1, engine.SnapshotsPublished);
            Assert.Equal(2, engine.Current!.SessionTime);
        }
    }

    [Fact]
    public void Constant_triggers_cannot_starve_the_strategy()
    {
        var time = new FakeTime();
        StrategyEngine? engine = null;
        engine = new StrategyEngine(new FakeHistoryView(History()), new FakeLiveView(), time: time, logError: NoLog,
            compute: (_, _, _, ct) =>
            {
                engine!.Trigger();   // every pass is interrupted by a new trigger
                ct.ThrowIfCancellationRequested();
                return Empty;
            });
        using (engine)
        {
            for (int ms = 0; ms <= 6000 && engine.SnapshotsPublished == 0; ms += 50)
            {
                engine.Step();
                time.Advance(TimeSpan.FromMilliseconds(50));
            }
            // Three passes are cancelled, the fourth is not interrupted and is published.
            Assert.Equal(1, engine.SnapshotsPublished);
            Assert.Equal(3, engine.ComputationsCancelled);
            Assert.Equal(4, engine.ComputationsStarted);
            // The pattern repeats: a publish at least every fourth pass however often triggers come.
            for (int ms = 0; ms <= 10000; ms += 50)
            {
                engine.Step();
                time.Advance(TimeSpan.FromMilliseconds(50));
            }
            Assert.True(engine.SnapshotsPublished >= 2);
            Assert.True(engine.ComputationsCancelled <= 3 * (engine.SnapshotsPublished + 1),
                $"{engine.ComputationsCancelled} cancelled, {engine.SnapshotsPublished} published");
        }
    }

    // ================================================================== errors (05 §8, §13, AC-M-17)

    [Fact]
    public void A_failed_pass_keeps_the_previous_snapshot_marked_stale_and_logs()
    {
        var time = new FakeTime();
        var history = new FakeHistoryView(History());
        var logged = new List<Exception>();
        int run = 0;
        var first = ImmutableArray.Create<EntryStrategy?>(new EntryStrategy { EntryId = 0 }, null);
        using var engine = new StrategyEngine(history, new FakeLiveView(), time: time, logError: (_, ex) => logged.Add(ex),
            compute: (_, _, _, _) => ++run == 2 ? throw new InvalidOperationException("boom") : new StrategyComputation { Entries = first });

        engine.Step();   // the thread wakes and notices the trigger at once

        time.Advance(TimeSpan.FromMilliseconds(250));
        engine.Step();
        var good = engine.Current!;
        Assert.False(good.IsStale);

        history.Bump();

        engine.Step();

        time.Advance(TimeSpan.FromSeconds(1));
        engine.Step();
        Assert.Equal(1, engine.ComputationsFailed);
        var stale = engine.Current!;
        Assert.True(stale.IsStale);
        Assert.Equal(good.Entries, stale.Entries);           // the previous numbers, marked "устарел"
        Assert.IsType<InvalidOperationException>(Assert.Single(logged));

        history.Bump();

        engine.Step();

        time.Advance(TimeSpan.FromSeconds(1));
        engine.Step();
        Assert.False(engine.Current!.IsStale);
    }

    [Fact]
    public void A_failure_before_any_snapshot_publishes_an_empty_stale_one()
    {
        var time = new FakeTime();
        using var engine = new StrategyEngine(new FakeHistoryView(History()), new FakeLiveView(), time: time, logError: NoLog,
            compute: (_, _, _, _) => throw new InvalidOperationException("boom"));
        engine.Step();   // the thread wakes and notices the trigger at once
        time.Advance(TimeSpan.FromMilliseconds(250));
        engine.Step();
        Assert.True(engine.Current!.IsStale);
        Assert.True(engine.Current.Entries.IsEmpty);
    }

    // ================================================================== the thread

    [Fact]
    public void The_thread_is_ApexHUD_Strategy_below_normal_and_survives_a_failed_pass()
    {
        var history = new FakeHistoryView(Calc.History());
        var live = new FakeLiveView { Current = Calc.Live() };
        string? name = null;
        ThreadPriority priority = ThreadPriority.Normal;
        int run = 0;
        using var engine = new StrategyEngine(history, live, logError: NoLog, compute: (h, l, s, ct) =>
        {
            name = Thread.CurrentThread.Name;
            priority = Thread.CurrentThread.Priority;
            if (Interlocked.Increment(ref run) == 1) throw new InvalidOperationException("first pass fails");
            return StrategyCalculator.Compute(h, l, s, ct);
        });
        engine.Start();
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (engine.SnapshotsPublished == 0 && DateTime.UtcNow < deadline)
        {
            history.Bump();
            Thread.Sleep(50);
        }
        Assert.True(engine.SnapshotsPublished >= 1, "the thread stopped after a failure");
        Assert.Equal("ApexHUD-Strategy", name);
        Assert.Equal(ThreadPriority.BelowNormal, priority);
        Assert.True(engine.Current!.EntryAt(0)!.NetPosition.IsKnown);
    }

    // ================================================================== the pass (StrategyCalculator)

    /// <summary>
    /// A synthetic laps race, 3 laps left for the overall leader Q (class 2, P = 50.8, 100 s/lap). Class 1: A, B, C.
    /// Every car: stint 1 = 20 laps from the observed start to visit 1, stint 2 = 22 laps to visit 2; visits are
    /// green Stops with Λ = 60, S = 30, R_sec = 15 (LL = 45, OH = 15) entering at progress k − 0.05 and exiting at
    /// k + 0.05 (07 §2.1), across the line.
    /// <para>Visit laps are written as the history holds them (DL-048): <see cref="PitVisit.EntryLap"/>,
    /// <see cref="PitVisit.ExitLap"/> and the start lap of a stint after a visit are CarIdxLap of PitStateTracker — the lap
    /// being driven, one more than the laps completed. The visit "of lap k" enters on CarIdxLap k at 0.95 (P = k − 0.05)
    /// and leaves on CarIdxLap k + 1 at 0.05 (P = k + 0.05). The progress values, and so every expectation below, are those
    /// the fixture had before it was written in CarIdxLap.</para>
    /// </summary>
    internal static class Calc
    {
        public const int A = 0, B = 1, C = 2, Q = 3;

        /// <summary>A green stop entered on CarIdxLap <paramref name="lap"/> (P = lap − 0.05), left on lap + 1 (P = lap + 0.05).</summary>
        public static PitVisit Done(int number, int lap, double time) => new()
        {
            VisitNumber = number, Kind = VisitKind.Stop, End = VisitEnd.Completed,
            EntryTime = time, EntryLap = lap, EntryLapPct = 0.95, StallStart = time + 20, StallEnd = time + 50,
            ExitTime = time + 60, ExitLap = lap + 1, ExitLapPct = 0.05,
            LaneSeconds = 60, StationarySeconds = 30, ReferencePassSeconds = 15, LaneLossSeconds = 45,
        };

        public static EntryHistory Car(int id, int cls, int secondStopLap = 40, bool inPit = false)
        {
            var visits = ImmutableList.Create(Done(1, 20, 2000), Done(2, secondStopLap, 4000));
            // Start and end laps of a stint at a visit: CarIdxLap of the visit's exit and entry (PitReducer).
            var stints = ImmutableList.Create(
                new StintRecord { StintNumber = 1, StartVisit = 0, StartLap = 0, StartTime = 0, Laps = 20, EndVisit = 1, EndTime = 2000, EndLap = 20 },
                new StintRecord { StintNumber = 2, StartVisit = 1, StartLap = 21, StartTime = 2060, Laps = 22, EndVisit = 2, EndTime = 4000, EndLap = secondStopLap });
            if (inPit)
            {
                // Visit 3 open since 4980 at P = 49.90 (CarIdxLap 50 at 0.90), stopped in the box; it closed stint 3 (19 laps).
                visits = visits.Add(new PitVisit
                {
                    VisitNumber = 3, Kind = VisitKind.Unknown, End = VisitEnd.Open,
                    EntryTime = 4980, EntryLap = 50, EntryLapPct = 0.90, StallStart = 4985,
                });
                stints = stints.Add(new StintRecord
                {
                    StintNumber = 3, StartVisit = 2, StartLap = secondStopLap + 1, StartTime = 4060, Laps = 19, EndVisit = 3, EndTime = 4980, EndLap = 50,
                });
            }
            else
                stints = stints.Add(new StintRecord { StintNumber = 3, StartVisit = 2, StartLap = secondStopLap + 1, StartTime = 4060 });
            return Fx.Entry(id, cls) with { Visits = visits, Stints = stints };
        }

        public static RaceHistoryState History(bool cInPit = false) => Fx.History(5000,
            Car(A, Fx.OwnClass), Car(B, Fx.OwnClass), cInPit ? Car(C, Fx.OwnClass, secondStopLap: 30, inPit: true) : Car(C, Fx.OwnClass),
            Car(Q, Fx.OtherClass)) with { OwnEntryId = A };

        public static LiveCarSample OnTrack(double progress, double gap) => Fx.Car() with
        {
            Progress = progress, GapToClassLeader = gap, LastLapTime = 100,
        };

        public static LiveRaceSample Live(double gapB = 30, double gapC = 60, bool cInPit = false) => Fx.Live(5000,
            (Fx.SlotOf(A), OnTrack(50.5, 0)),
            (Fx.SlotOf(B), OnTrack(50.2, gapB)),
            (Fx.SlotOf(C), cInPit
                ? Fx.Car(LivePitPhase.InStall, 3) with { Progress = 49.92, GapToClassLeader = gapC, LastLapTime = 100 }
                : OnTrack(49.9, gapC)),
            (Fx.SlotOf(Q), OnTrack(50.8, 0))) with
        {
            EndRule = RaceEndRule.Laps,
            LapsRemaining = ValueCell.Known(3, ValueOrigin.Measured, Freshness.Fresh),
        };
    }

    private static void AssertExact(RangeCell cell, double value, int digits = 9)
    {
        Assert.True(cell.IsKnown);
        Assert.Equal(value, cell.Lo, digits);
        Assert.Equal(value, cell.Mid, digits);
        Assert.Equal(value, cell.Hi, digits);
    }

    [Fact]
    [Trait("Test", "T-MATH-12")]
    public void Pass_without_remaining_stops_gives_the_actual_class_order()
    {
        // K_fin: Q leads overall, finishes lap 53 in 0.2·100 + 2·100 = 220 s; A, B, C finish lap 53 too.
        // Age 10.45 (A), D = 2.5 → n(22, 10.45) = n(20, 10.45) = 0: no stop left for anyone, NT = G.
        var r = StrategyCalculator.Compute(Calc.History(), Calc.Live(), StrategySettings.Default, default);
        for (int id = 0; id < 4; id++) AssertExact(r.Entries[id]!.StopsRemaining, 0);
        AssertExact(r.Entries[Calc.A]!.NetPosition, 1);
        AssertExact(r.Entries[Calc.B]!.NetPosition, 2);
        AssertExact(r.Entries[Calc.C]!.NetPosition, 3);
        AssertExact(r.Entries[Calc.Q]!.NetPosition, 1);     // only inside its class (07 §13 case 12)
        Assert.Equal(30, r.Entries[Calc.B]!.NetGap.Mid, 9);
        Assert.Equal(60, r.Entries[Calc.C]!.NetGap.Mid, 9);
    }

    [Fact]
    [Trait("Test", "T-MATH-25")]
    public void Pass_counts_the_current_pit_once_and_adds_its_remainder()
    {
        // C stands in the box (visit 3, entered 4980 at 49.90, P = 49.92, now 5000).
        // p_out = 49 + median exit 0.05 → 50.05; R_sec = 15; E[LL] = OH 15 + E[S] 30 = 45 [45..45].
        // share = 0.02/0.15, lost = 20 − 15·0.1333 = 18 → ρ = 27.
        // Stops from p_out (П1): K_fin = 49.92 + 0.08 + 3 = 53, D = 2.95, age 0, Ŝ 19/20/22 → n = 0.
        // Counting visit 3 as a stop of unknown purpose (or a future stop) would give n_mid = 1.
        // NT: A 0, C 40 + 27 = 67, B 70 → net A, C, B.
        var r = StrategyCalculator.Compute(Calc.History(cInPit: true), Calc.Live(gapB: 70, gapC: 40, cInPit: true),
            StrategySettings.Default, default);
        var c = r.Entries[Calc.C]!;
        AssertExact(c.StopsRemaining, 0);
        AssertExact(c.CurrentVisitRemainder, 27, 6);
        AssertExact(r.Entries[Calc.A]!.NetPosition, 1);
        AssertExact(c.NetPosition, 2);
        AssertExact(r.Entries[Calc.B]!.NetPosition, 3);
        Assert.Equal(67, c.NetGap.Mid, 6);
        Assert.Equal(70, r.Entries[Calc.B]!.NetGap.Mid, 6);
    }

    [Fact]
    public void Pass_outside_a_race_or_without_a_live_sample_knows_nothing()
    {
        var none = StrategyCalculator.Compute(Calc.History(), null, StrategySettings.Default, default);
        Assert.All(none.Entries, e => Assert.Null(e));
        var practice = StrategyCalculator.Compute(Calc.History(), Calc.Live() with { Session = SessionKind.Practice }, StrategySettings.Default, default);
        Assert.All(practice.Entries, e => Assert.Null(e));
    }

    [Fact]
    public void Pass_checks_the_cancellation_between_participants()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() =>
            StrategyCalculator.Compute(Calc.History(), Calc.Live(), StrategySettings.Default, cts.Token));
    }

    // ================================================================== visit laps are CarIdxLap (DL-048, qa04-findings §2–§3)

    // Every place of the pass that turns a visit mark into progress, one test each (StrategyEngine.VisitProgress):
    // p_in, p_out of a completed visit (N, X) — E3 below for p_out as the stint start, SC-01 for N; p_in of the open
    // visit (ρ) and its expected exit — T-MATH-25 (Calc, ρ = 27 with p_in 49.90, p_out 50.05); the start-lap fallback
    // after a visit without its exit fraction; a PartialStart stint after a gap (no visit, completed laps, 05 §7.3).

    /// <summary>
    /// E3 (07 §5.2, оракул а) through the pass: one rival, stints 27, 28, 26 between green stops "of laps 27, 55, 81" with
    /// the pit lane across the line (entry 0.94 on CarIdxLap k, exit 0.06 on CarIdxLap k + 1, as SC-04 and the history
    /// record them), P = 92.0 at the lap-92 crossing, 70 laps to go (K_fin = 92 + 70 = 162).
    /// By hand (07 §2.1, П9): p_exit = 82 − 1 + 0.06 = 81.06, a = 92 − 81.06 = 10.94; window
    /// [floor(92 + 26 − 10.94), floor(92 + 28 − 10.94)] = [107, 109] — E3 "через 15–17"; n(28) = ceil(52.94/28) = 2,
    /// n(27) = ceil(53.94/27) = 2, n(26) = ceil(54.94/26) = 3 — E3 "2 (2–3)". CarIdxLap taken as progress (the defect)
    /// gives p_exit 82.06, a = 9.94 and the window 108–110.
    /// </summary>
    [Fact]
    [Trait("Test", "SC-04")]
    public void E3_window_through_the_pass_is_107_to_109_with_visit_laps_in_CarIdxLap()
    {
        static PitVisit Stop(int number, int lap, double time) => new()
        {
            VisitNumber = number, Kind = VisitKind.Stop, End = VisitEnd.Completed,
            EntryTime = time, EntryLap = lap, EntryLapPct = 0.94, StallStart = time + 10, StallEnd = time + 40,
            ExitTime = time + 50, ExitLap = lap + 1, ExitLapPct = 0.06,
            LaneSeconds = 50, StationarySeconds = 30, ReferencePassSeconds = 12, LaneLossSeconds = 38,
        };
        var rival = Fx.Entry(0) with
        {
            Visits = ImmutableList.Create(Stop(1, 27, 2694), Stop(2, 55, 5494), Stop(3, 81, 8094)),
            Stints = ImmutableList.Create(
                new StintRecord { StintNumber = 1, StartVisit = 0, StartLap = 0, StartTime = 0, Laps = 27, EndVisit = 1, EndTime = 2694, EndLap = 27 },
                new StintRecord { StintNumber = 2, StartVisit = 1, StartLap = 28, StartTime = 2744, Laps = 28, EndVisit = 2, EndTime = 5494, EndLap = 55 },
                new StintRecord { StintNumber = 3, StartVisit = 2, StartLap = 56, StartTime = 5544, Laps = 26, EndVisit = 3, EndTime = 8094, EndLap = 81 },
                new StintRecord { StintNumber = 4, StartVisit = 3, StartLap = 82, StartTime = 8144 }),
        };
        var h = Fx.History(9200, rival) with { OwnEntryId = null };
        var live = Fx.Live(9200, (Fx.SlotOf(0), Calc.OnTrack(92.0, 0))) with
        {
            EndRule = RaceEndRule.Laps,
            LapsRemaining = ValueCell.Known(70, ValueOrigin.Measured, Freshness.Fresh),
        };

        var es = StrategyCalculator.Compute(h, live, StrategySettings.Default, default).Entries[0]!;

        Assert.Equal(92 + 15, es.PitWindowLaps.Lo);
        Assert.Equal(92 + 17, es.PitWindowLaps.Hi);
        Assert.Equal((2.0, 2.0, 3.0), (es.StopsRemaining.Lo, es.StopsRemaining.Mid, es.StopsRemaining.Hi));
    }

    /// <summary>
    /// SC-01 analytics (оракул б, qa04-findings §4.1, §7) for one visit: 100 s laps, a flat profile, pit lane 0.12 lap
    /// across the line at 1/1.6 of the speed — 12.0 s of normal pass (R_sec), 19.2 s + S on pit road. The stop "of lap 30"
    /// with S = 20: entry CarIdxLap 30 at 0.94 (p_in 29.94), exit CarIdxLap 31 at 0.06 (p_out 30.06). Laps 30 = 94 + 9.6
    /// = 103.6, 31 = 1.6 + 20 + 8 + 94 = 123.6, the rest 100. Then LL = 39.2 − 12 = 27.2, OH = 27.2 − 20 = 7.2, N over laps
    /// 30, 31 = 3.6 + 23.6 = 27.2, X = 0, and E[L_stop] = OH + E[S] + X = 7.2 + 20 + 0 = 27.2 (07 §4.3; E[S] — the class
    /// median of the one stop). CarIdxLap taken as progress (the defect) sums laps 31, 32: N = 23.6, X = −3.6.
    /// </summary>
    [Fact]
    [Trait("Test", "SC-01")]
    public void SC01_visit_loss_counts_the_laps_of_the_visit_so_X_is_0_and_E_L_stop_is_27_2()
    {
        const int k = 30;
        var laps = ImmutableList.CreateBuilder<LapRecord>();
        double crossing = 0;
        for (int n = 1; n <= 36; n++)
        {
            double time = n == k ? 103.6 : n == k + 1 ? 123.6 : 100;
            crossing += time;
            laps.Add(new LapRecord
            {
                LapNumber = n, CrossingTime = crossing, LapTime = time, Source = LapTimeSource.SdkLastLap,
                StintNumber = n <= k ? 1 : 2,
                Flags = n == k ? LapFlags.PitIn : n == k + 1 ? LapFlags.PitOut : LapFlags.Clean,
            });
        }
        double entryTime = 2900 + 94, exitTime = entryTime + 39.2;
        var visit = new PitVisit
        {
            VisitNumber = 1, Kind = VisitKind.Stop, End = VisitEnd.Completed,
            EntryTime = entryTime, EntryLap = k, EntryLapPct = 0.94, StallStart = entryTime + 11.2, StallEnd = entryTime + 31.2,
            ExitTime = exitTime, ExitLap = k + 1, ExitLapPct = 0.06,
            LaneSeconds = 39.2, StationarySeconds = 20, ReferencePassSeconds = 12, LaneLossSeconds = 27.2,
        };
        var car = Fx.Entry(0) with
        {
            Laps = laps.ToImmutable(),
            Visits = ImmutableList.Create(visit),
            Stints = ImmutableList.Create(
                new StintRecord { StintNumber = 1, StartVisit = 0, StartLap = 0, StartTime = 0, Laps = k, EndVisit = 1, EndTime = entryTime, EndLap = k },
                new StintRecord { StintNumber = 2, StartVisit = 1, StartLap = k + 1, StartTime = exitTime, Laps = 6 }),
        };
        var h = Fx.History(crossing + 50, car) with { OwnEntryId = null };
        var live = Fx.Live(crossing + 50, (Fx.SlotOf(0), Calc.OnTrack(36.5, 0))) with
        {
            EndRule = RaceEndRule.Laps,
            LapsRemaining = ValueCell.Known(64, ValueOrigin.Measured, Freshness.Fresh),
        };

        var es = StrategyCalculator.Compute(h, live, StrategySettings.Default, default).Entries[0]!;

        var b = es.LastVisitLoss;
        Assert.Equal(27.2, b.LaneLoss, 9);
        Assert.Equal(7.2, b.Overhead, 9);
        Assert.Equal(27.2, b.NetLoss, 9);
        Assert.Equal(0, b.Extra, 9);
        Assert.False(b.Provisional);        // laps 32…36 are clean after k_out = 31
        Assert.Equal(27.2, es.ExpectedStopLoss.Mid, 9);
    }

    /// <summary>
    /// SC-01 through the pipeline (simulator → history → strategy, <see cref="RaceControlRig"/>) at the E4 moment — D has
    /// stood 64.6 s in its stall on lap 44 (as MvpScenarioTests). Analytics of the scenario (оракул б, qa04-findings §4.1,
    /// §4.2, §7): OH = 19.2 − 12.0 = 7.2 s, X = 0; E[S] — the class median 20 s for A, C, D (A and D have one typical stop,
    /// both stops of C at 30 s are anomalies against the class, П6), B its own 18.7 s (two typical); E[L_stop] = 7.2 + 20 +
    /// 0 = 27.2 s for A, C, D and 7.2 + 18.7 + 0 = 25.9 s for B. The last visit of A (lap 30): X = 0. The tolerance 0.05 s
    /// covers a 60 Hz tick of the measured S (qa04-findings §6.2). CarIdxLap taken as progress (the defect) gave 23.6 and
    /// 22.3 s with X = −3.6 s.
    /// </summary>
    [Fact]
    [Trait("Test", "SC-01")]
    [Trait("Category", "Scenario")]
    public void SC01_pipeline_expected_stop_loss_is_27_2_and_B_25_9_with_X_0()
    {
        using var rig = RaceControlRig.For("SC-01");
        double stallStart = -1;
        rig.RunUntil(t =>
        {
            var surface = new int[64];
            var laps = new int[64];
            t.Raw.ReadIntArray("CarIdxTrackSurface", surface, -1);
            t.Raw.ReadIntArray("CarIdxLapCompleted", laps, -1);
            if (stallStart < 0 && surface[4] == 1 && laps[4] >= 44) stallStart = t.SessionTime;
            return stallStart >= 0 && t.SessionTime - stallStart >= 64.6 - 1e-9;
        });
        long frames = rig.Frames;
        rig.RunUntil(t => t.Frame > frames);
        var s = rig.ComputeStrategyNow()!;
        Assert.Empty(rig.Faults);
        Assert.Equal(0, rig.Strategy.ComputationsFailed);

        var h = rig.History.Current;
        EntryStrategy Of(int carIdx) => s.EntryAt(h.EntryIdByCarIdx[carIdx])!;
        const double tol = 0.05;
        foreach (int car in new[] { 1, 3, 4 })
            Assert.InRange(Of(car).ExpectedStopLoss.Mid, 27.2 - tol, 27.2 + tol);
        Assert.InRange(Of(2).ExpectedStopLoss.Mid, 25.9 - tol, 25.9 + tol);
        Assert.InRange(Of(1).LastVisitLoss.Extra, -tol, tol);
        Assert.InRange(Of(1).LastVisitLoss.Overhead, 7.2 - tol, 7.2 + tol);
    }

    /// <summary>
    /// Start-lap fallback (StintStartProgress): A's visit 2 lost its exit fraction, so stint 3 starts at its start lap —
    /// CarIdxLap 41 of that visit, i.e. lap 41 − 1 = 40 on the 07 §2.1 scale (the earliest point of the exit lap, the
    /// widest age). LongerRace (T-MATH-13): P = 50.5, a = 50.5 − 40 = 10.5, Ŝ_mid = med(20, 22) = 21, n_mid =
    /// ceil((29.5 − (21 − 10.5))/21) = 1, the planned stop at the mark 50.5 + 21 − 10.5 = 61.0 (the seen fraction gave
    /// 61.05). Start lap 41 taken as progress (the defect): a = 9.5, mark 62.0.
    /// </summary>
    [Fact]
    [Trait("Test", "T-MATH-13")]
    public void A_stint_after_a_visit_without_its_exit_fraction_starts_one_lap_before_the_visit_CarIdxLap()
    {
        var h = Calc.History();
        var a = h.Entries[Calc.A];
        a = a with { Visits = a.Visits.SetItem(1, a.Visits[1] with { ExitLapPct = double.NaN }) };
        Assert.Equal(41, a.Stints[2].StartLap);
        h = h with { Entries = h.Entries.SetItem(Calc.A, a) };

        var r = StrategyCalculator.Compute(h, LongerRace(40), StrategySettings.Default, default);

        Assert.True(r.OwnPlannedStop.IsKnown);
        Assert.Equal(61.0, r.OwnPlannedStop.Mark, 9);
    }

    /// <summary>
    /// PartialStart stint after a gap (05 §7.3, 06 §14.4): no start visit, its start lap is "the first lap seen after the
    /// gap minus 1" — completed laps, already the 07 §2.1 scale, so it is not shifted. B in LongerRace: stints 20 and 22
    /// to green stops, stint 3 from visit 2 cut by a gap (end unknown, 3 laps), stint 4 from the gap end with its first
    /// lap seen being 46 → start lap 45. P = 50.2, a_lo = 50.2 − 45 = 5.2, start unobserved → the window starts now and
    /// ends at floor(P + Ŝ_hi − a_lo) = floor(50.2 + 22 − 5.2) = 67 (NetPositionModel.WithUnknownUpperAge). Subtracting 1
    /// here as after a visit would give a_lo 6.2 and 66.
    /// </summary>
    [Fact]
    [Trait("Test", "T-MATH-13")]
    public void A_PartialStart_stint_after_a_gap_starts_at_its_completed_lap_count()
    {
        var h = Calc.History();
        var b = h.Entries[Calc.B];
        b = b with
        {
            Stints = b.Stints
                .SetItem(2, b.Stints[2] with { Laps = 3, Coverage = CoverageFlags.PartialEnd })
                .Add(new StintRecord { StintNumber = 4, StartVisit = 0, StartLap = 45, StartTime = 4600, Coverage = CoverageFlags.PartialStart }),
        };
        h = h with { Entries = h.Entries.SetItem(Calc.B, b) };

        var es = StrategyCalculator.Compute(h, LongerRace(40), StrategySettings.Default, default).Entries[Calc.B]!;

        Assert.True(es.PitWindowLaps.IsKnown);
        Assert.Equal(50, es.PitWindowLaps.Lo);
        Assert.Equal(67, es.PitWindowLaps.Hi);
    }

    // ================================================================== fuel saving to the planned stop (07 §5.1, DL-044)

    /// <summary>
    /// Calc with 30 laps left for the leader Q: K_fin of A = 50.5 + 0.5 + ceil((2920 − 50)/100) = 80, D = 29.5. A's own
    /// representative stints 20 and 22: Ŝ_mid = 21, age 50.5 − 40.05 = 10.45, n_mid = ceil((29.5 − 10.55)/21) = 1,
    /// the centre stint ends at the mark 50.5 + 21 − 10.45 = 61.05, K_next = max(51, ceil(61.05)) = 62 (П11 и). A's fuel
    /// (FuelTracker): 1 stop left, b = 3.1, tank 85.
    /// </summary>
    private static LiveRaceSample LongerRace(double fuel) => Calc.Live() with
    {
        LapsRemaining = ValueCell.Known(30, ValueOrigin.Measured, Freshness.Fresh),
        OwnFuel = new OwnFuelSample
        {
            Available = true, Confidence = FuelConfidence.Good, PitStopsRemaining = 1, TankLiters = 85, BurnPerLap = 3.1,
            FuelLevelLiters = fuel, RaceLapsRemaining = 29.5,
        },
    };

    [Fact]
    [Trait("Test", "T-MATH-13")]
    public void Pass_gives_the_own_planned_stop_of_the_stop_model()
    {
        var r = StrategyCalculator.Compute(Calc.History(), LongerRace(40), StrategySettings.Default, default);
        Assert.Equal(62, r.OwnPlannedStop.Lap);
        Assert.Equal(61.05, r.OwnPlannedStop.Mark, 9);
        Assert.Equal(50.5, r.OwnProgress, 9);
        Assert.False(r.OwnOnPitRoad);
        AssertExact(r.Entries[Calc.A]!.StopsRemaining, 1);   // n_own of FuelTracker, not the stint model
        // m until the host passes the setting (INT-01): the default of AppSettings.FuelSafetyMarginLaps, 0.5 laps.
        Assert.Equal(0.5, StrategySettings.Default.FuelMarginLaps, 9);
    }

    [Fact]
    [Trait("Test", "T-MATH-13")]
    public void Engine_alerts_the_saving_needed_to_reach_the_planned_stop()
    {
        // D = 61.05 − 50.5 = 10.55, m = 1: with 32.34 l s = 3.1 − 32.34/11.55 = 0.3 l/lap — an alert; with 40 l
        // s = 3.1 − 40/11.55 = −0.3632 — none.
        var settings = StrategySettings.Default with { FuelMarginLaps = 1 };
        var time = new FakeTime();
        var live = new FakeLiveView { Current = LongerRace(40) };
        using var engine = new StrategyEngine(new FakeHistoryView(Calc.History()), live, settings, time, logError: NoLog);
        engine.Step();   // notices the first trigger: the pass follows after the 250 ms debounce
        time.Advance(TimeSpan.FromMilliseconds(250));
        engine.Step();
        Assert.DoesNotContain(engine.Current!.Alerts, a => a.Kind == AlertKind.FuelSaveNeeded);

        live.Current = LongerRace(32.34) with { SessionTime = 5001 };
        time.Advance(TimeSpan.FromSeconds(1));
        engine.Step();
        var save = Assert.Single(engine.Current!.Alerts, a => a.Kind == AlertKind.FuelSaveNeeded);
        Assert.Equal(0.3, save.Value, 9);
        Assert.Equal(62, save.Reference, 9);
        Assert.Equal(Calc.A, save.EntryId);
        Assert.Equal("нужно ≈ 0.30 л/круг до планового пита на круге 62 (оценка)", Alerts.FuelSaveText(save));
    }

    [Fact]
    [Trait("Test", "T-MATH-13")]
    public void A_plan_from_other_cars_stints_is_not_our_planned_stop()
    {
        // A has no completed stint (only the open one from the start): the stop model falls back to the stints of the same
        // model (П5) — not our plan, so there is no K_next and, with a stop left, no fuel alert even with 5 l in the tank.
        var h = Calc.History();
        var a = Fx.Entry(Calc.A) with
        {
            Stints = ImmutableList.Create(new StintRecord { StintNumber = 1, StartVisit = 0, StartLap = 0, StartTime = 0 }),
        };
        h = h with { Entries = h.Entries.SetItem(Calc.A, a) };
        var r = StrategyCalculator.Compute(h, LongerRace(5), StrategySettings.Default, default);
        Assert.False(r.OwnPlannedStop.IsKnown);
        var alerts = new AlertTracker().Evaluate(new AlertContext
        {
            History = h, Live = LongerRace(5), Entries = r.Entries,
            OwnPlannedStop = r.OwnPlannedStop, OwnProgress = r.OwnProgress, OwnOnPitRoad = r.OwnOnPitRoad, FuelMarginLaps = 1,
        });
        Assert.DoesNotContain(alerts, x => x.Kind == AlertKind.FuelSaveNeeded);
    }

    [Fact]
    [Trait("Test", "T-MATH-13")]
    public void The_own_car_in_the_box_has_no_planned_stop_ahead()
    {
        // C stands in the box (Calc, П1); made the own entry: the stop being made is the planned one (D = 0).
        var h = Calc.History(cInPit: true) with { OwnEntryId = Calc.C };
        var r = StrategyCalculator.Compute(h, Calc.Live(gapB: 70, gapC: 40, cInPit: true) with { OwnFuel = LongerRace(5).OwnFuel },
            StrategySettings.Default, default);
        Assert.True(r.OwnOnPitRoad);
        Assert.False(r.OwnPlannedStop.IsKnown);
    }

    // ================================================================== T-MATH-14: "почему изменилось" (07 §10)

    private static EntryStrategy S(int id, double pos, double gap, double n, double loss, double rho = double.NaN) => new()
    {
        EntryId = id,
        NetPosition = RangeCell.Known(pos, pos, pos, ValueOrigin.Estimated, Freshness.Fresh, Strength.Strong),
        NetGap = RangeCell.Known(gap, gap, gap, ValueOrigin.Estimated, Freshness.Fresh, Strength.Strong),
        StopsRemaining = RangeCell.Known(n, n, n, ValueOrigin.Estimated, Freshness.Fresh, Strength.Strong),
        ExpectedStopLoss = RangeCell.Known(loss, loss, loss, ValueOrigin.Estimated, Freshness.Fresh, Strength.Strong),
        CurrentVisitRemainder = double.IsNaN(rho) ? RangeCell.Unknown
            : RangeCell.Known(rho, rho, rho, ValueOrigin.Estimated, Freshness.Fresh, Strength.Strong),
    };

    private static ImmutableArray<EntryStrategy?> A(params EntryStrategy?[] e) => e.ToImmutableArray();

    [Fact]
    [Trait("Test", "T-MATH-14")]
    public void A_changed_stop_estimate_and_the_pace_are_split_as_in_07_section_10()
    {
        // o: R = 1·60. j: NT_j − NT_o = 10 → 67; n 1 → 2 (R +60), so Δ(G_j − G_o) = 57 − 60 = −3.
        var x = Explanations.Explain(A(S(0, 1, 0, 1, 60), S(1, 2, 10, 1, 60)), A(S(0, 1, 0, 1, 60), S(1, 2, 67, 2, 60)), 0);
        Assert.Equal(2, x.Length);
        Assert.Equal((ExplanationKind.StopsEstimateChanged, 1, 60.0, 1.0, 2.0), (x[0].Kind, x[0].EntryId, x[0].Contribution, x[0].Before, x[0].After));
        Assert.Equal((ExplanationKind.TrackPace, 1), (x[1].Kind, x[1].EntryId));
        Assert.Equal(-3, x[1].Contribution, 9);
        Assert.Equal(10, x[1].Before, 9);   // G_j − G_o = 10 − (60 − 60)
        Assert.Equal(7, x[1].After, 9);     // 67 − (120 − 60)
    }

    [Fact]
    [Trait("Test", "T-MATH-14")]
    public void Changes_up_to_2_s_without_an_order_change_are_not_significant()
    {
        Assert.Empty(Explanations.Explain(A(S(0, 1, 0, 1, 60), S(1, 2, 10, 1, 60)), A(S(0, 1, 0, 1, 60), S(1, 2, 11.5, 1, 60)), 0));
        Assert.Empty(Explanations.Explain(A(S(0, 1, 0, 1, 60), S(1, 2, 10, 1, 60)), A(S(0, 1, 0, 1, 60), S(1, 2, 12.0, 1, 60)), 0));
    }

    [Fact]
    [Trait("Test", "T-MATH-14")]
    public void An_order_change_is_significant_even_when_small()
    {
        // j 0.5 s behind → 0.5 s ahead: Δ = −1.0, all of it on track.
        var x = Explanations.Explain(A(S(0, 1, 0, 0, 60), S(1, 2, 0.5, 0, 60)), A(S(0, 2, 0.5, 0, 60), S(1, 1, 0, 0, 60)), 0);
        var e = Assert.Single(x);
        Assert.Equal(ExplanationKind.TrackPace, e.Kind);
        Assert.Equal(-1.0, e.Contribution, 9);
    }

    [Fact]
    [Trait("Test", "T-MATH-14")]
    public void A_completed_stop_is_one_contribution_linked_to_its_event()
    {
        // j had 2 stops left (R 120); it stopped: 1 left (R 60) and G grew by 66.4 → NT_j − NT_o + 6.4
        // ("#12 отстоял: потеря 61.4 с против ожидаемых 55 (+6.4)" in 07 §10 has the same shape).
        var x = Explanations.Explain(A(S(0, 1, 0, 1, 60), S(1, 2, 10, 2, 60)), A(S(0, 1, 0, 1, 60), S(1, 2, 16.4, 1, 60)), 0,
            new Dictionary<int, long> { [1] = 77 });
        var e = Assert.Single(x);
        Assert.Equal((ExplanationKind.StopCompleted, 77L), (e.Kind, e.RelatedSeq));
        Assert.Equal(6.4, e.Contribution, 9);
    }

    [Fact]
    [Trait("Test", "T-MATH-14")]
    public void Our_own_plan_is_its_own_contribution()
    {
        // Our stops 1 → 2 (R_o +60), j unchanged: NT_j − NT_o − 60, all of it "наш план".
        var x = Explanations.Explain(A(S(0, 1, 0, 1, 60), S(1, 2, 10, 1, 60)), A(S(0, 2, 50, 2, 60), S(1, 1, 0, 1, 60)), 0);
        var e = Assert.Single(x);
        Assert.Equal((ExplanationKind.OwnPlan, 0), (e.Kind, e.EntryId));
        Assert.Equal(-60, e.Contribution, 9);
    }

    [Fact]
    [Trait("Test", "T-MATH-14")]
    public void At_most_three_largest_contributions_are_listed()
    {
        var before = A(S(0, 1, 0, 1, 60), S(1, 2, 10, 1, 60), S(2, 3, 20, 1, 60), S(3, 4, 30, 1, 60));
        // Each rival: n +1 (+60) and a different track change: −3, −5, −7.
        var after = A(S(0, 1, 0, 1, 60), S(1, 2, 67, 2, 60), S(2, 3, 75, 2, 60), S(3, 4, 83, 2, 60));
        var x = Explanations.Explain(before, after, 0);
        Assert.Equal(3, x.Length);
        Assert.All(x, e => Assert.Equal(ExplanationKind.StopsEstimateChanged, e.Kind));
    }

    [Fact]
    [Trait("Test", "T-MATH-14")]
    public void The_engine_keeps_the_last_explanation_until_something_new_is_significant()
    {
        var time = new FakeTime();
        var history = new FakeHistoryView(History());
        var seq = new[]
        {
            A(S(0, 1, 0, 1, 60), S(1, 2, 10, 1, 60)),
            A(S(0, 1, 0, 1, 60), S(1, 2, 67, 2, 60)),
            A(S(0, 1, 0, 1, 60), S(1, 2, 67.5, 2, 60)),
        };
        int run = 0;
        using var engine = new StrategyEngine(history, new FakeLiveView(), time: time, logError: NoLog,
            compute: (_, _, _, _) => new StrategyComputation { Entries = seq[Math.Min(run++, seq.Length - 1)] });
        for (int i = 0; i < 3; i++)
        {
            if (i > 0) history.Bump();
            engine.Step();
            time.Advance(TimeSpan.FromSeconds(1));
            engine.Step();
            if (i == 0) Assert.Empty(engine.Current!.Explanations);
        }
        Assert.Equal(3, engine.SnapshotsPublished);
        var x = engine.Current!.Explanations;
        Assert.Equal(2, x.Length);                                   // the change of the second pass, kept
        Assert.Equal(ExplanationKind.StopsEstimateChanged, x[0].Kind);
    }
}

/// <summary>
/// MATH-02-f3 (decision of the user DL-067, 07 §4.3): the type of a future stop — with a driver change or without — and
/// E[S_i | type] in the strategy pass. The type is that of the entry's last comparable stop; without one, the type with
/// more comparable stops in the class; a tie or none — without a driver change. E[S | type] is the entry's median of its
/// typical stops of that type, with fewer than 2 of them the class median of that type; the types never mix; no stop of
/// the type — E[S] and E[L_stop] unknown. A driver change by itself neither drops a stop or a stint from the samples nor
/// proves a full refuel or the end of a full fuel stint: the stints, the capacity and the stops stay what they are
/// without it (07 §5.2, П6, П11 unchanged) — for a stop shorter than 30 s too (07 §4.4 compares it as usual). The one
/// place where the change matters is the existing 07 §12 rule: a stop with a change of at least 30 s is never an
/// anomaly, so it closes a stint as an ordinary stop where the same stop without a change could be anomalous (not
/// changed here; see the MATH-02-f3 report).
/// <para>Fixture (оракул б, as SC-01, qa04-findings §4.1): 100 s laps, pit lane across the line, entry on CarIdxLap k at
/// 0.94, exit on k + 1 at 0.06; Λ = 19.2 + S, R_sec = 12, so LL = 7.2 + S, OH = 7.2; laps k = 103.6 and k + 1 = 103.6 + S,
/// so N = 7.2 + S and X = 0. Hence E[L_stop] = OH_c + E[S] + X_c = 7.2 + E[S] and its range is E[S] ± σ̂ (OH and X do not
/// spread). Medians and σ̂ = 1.4826·MAD below are hand arithmetic, checked by an independent script (not the code under
/// test). Everything is synthetic.</para>
/// </summary>
public class FutureStopTypeTests
{
    private const double Sigma1 = 1.4826;    // 1.4826·1
    private const double Sigma2 = 2.9652;    // 1.4826·2
    private const double Sigma25 = 3.7065;   // 1.4826·2.5

    /// <summary>A planned stop of the fixture: entered on CarIdxLap <paramref name="Lap"/>, stationary S seconds.</summary>
    internal readonly record struct StopSpec(int Lap, double S, bool Swap, bool Caution = false);

    /// <summary>
    /// An entry of class <paramref name="cls"/> with <paramref name="lapsDone"/> completed laps and the stops in order.
    /// Drivers: 0 at the start, a swap stop hands over to the next one. Stints follow the visits; the first stint starts
    /// at the observed race start unless <paramref name="firstStartUnseen"/> (a late join: PartialStart).
    /// </summary>
    internal static EntryHistory Car(int id, int cls, int lapsDone, IReadOnlyList<StopSpec> stops, bool firstStartUnseen = false)
    {
        var lapTimes = new double[lapsDone + 1];
        for (int n = 1; n <= lapsDone; n++) lapTimes[n] = 100;
        foreach (var s in stops)
        {
            lapTimes[s.Lap] = 103.6;
            lapTimes[s.Lap + 1] = 103.6 + s.S;
        }
        var crossing = new double[lapsDone + 1];
        for (int n = 1; n <= lapsDone; n++) crossing[n] = crossing[n - 1] + lapTimes[n];

        var visits = ImmutableList.CreateBuilder<PitVisit>();
        var stints = ImmutableList.CreateBuilder<StintRecord>();
        int driver = 0, prevLap = 0, prevVisit = 0;
        double prevExit = 0;
        for (int i = 0; i < stops.Count; i++)
        {
            var s = stops[i];
            double entry = crossing[s.Lap - 1] + 94;
            double exit = entry + 19.2 + s.S;
            int after = s.Swap ? driver + 1 : driver;
            visits.Add(new PitVisit
            {
                VisitNumber = i + 1, Kind = VisitKind.Stop, End = VisitEnd.Completed,
                EntryTime = entry, EntryLap = s.Lap, EntryLapPct = 0.94, StallStart = entry + 11.2, StallEnd = entry + 11.2 + s.S,
                ExitTime = exit, ExitLap = s.Lap + 1, ExitLapPct = 0.06,
                LaneSeconds = 19.2 + s.S, StationarySeconds = s.S, ReferencePassSeconds = 12, LaneLossSeconds = 7.2 + s.S,
                UnderCaution = s.Caution, DriverBefore = driver, DriverAfter = after,
            });
            stints.Add(new StintRecord
            {
                StintNumber = i + 1, StartVisit = prevVisit, StartLap = prevVisit == 0 ? 0 : prevLap + 1, StartTime = prevExit,
                Laps = s.Lap - prevLap, EndVisit = i + 1, EndTime = entry, EndLap = s.Lap,
                Coverage = i == 0 && firstStartUnseen ? CoverageFlags.PartialStart : default(CoverageFlags),
            });
            driver = after;
            prevLap = s.Lap;
            prevVisit = i + 1;
            prevExit = exit;
        }
        stints.Add(new StintRecord
        {
            StintNumber = stops.Count + 1, StartVisit = prevVisit, StartLap = prevVisit == 0 ? 0 : prevLap + 1, StartTime = prevExit,
            Laps = lapsDone - prevLap,
            Coverage = stops.Count == 0 && firstStartUnseen ? CoverageFlags.PartialStart : default(CoverageFlags),
        });

        var laps = ImmutableList.CreateBuilder<LapRecord>();
        int stint = 1;
        for (int n = 1; n <= lapsDone; n++)
        {
            bool pitIn = stops.Any(s => s.Lap == n), pitOut = stops.Any(s => s.Lap + 1 == n);
            if (pitOut) stint++;
            laps.Add(new LapRecord
            {
                LapNumber = n, CrossingTime = crossing[n], LapTime = lapTimes[n], Source = LapTimeSource.SdkLastLap, StintNumber = stint,
                Flags = pitIn ? LapFlags.PitIn : pitOut ? LapFlags.PitOut : LapFlags.Clean,
            });
        }
        return Fx.Entry(id, cls) with { Laps = laps.ToImmutable(), Visits = visits.ToImmutable(), Stints = stints.ToImmutable() };
    }

    private static StopSpec[] Stops(params StopSpec[] s) => s;

    /// <summary>A Green laps race at <paramref name="now"/>: entry i on track at <paramref name="progress"/>[i], 30 laps left.</summary>
    private static LiveRaceSample Live(double now, params (int Id, double Progress, double Gap)[] cars) =>
        Fx.Live(now, cars.Select(c => (Fx.SlotOf(c.Id), Fx.Car() with { Progress = c.Progress, GapToClassLeader = c.Gap, LastLapTime = 100 })).ToArray()) with
        {
            EndRule = RaceEndRule.Laps,
            LapsRemaining = ValueCell.Known(30, ValueOrigin.Measured, Freshness.Fresh),
        };

    private static void AssertRange(RangeCell cell, double lo, double mid, double hi, int digits = 6)
    {
        Assert.True(cell.IsKnown, "unknown");
        Assert.Equal(lo, cell.Lo, digits);
        Assert.Equal(mid, cell.Mid, digits);
        Assert.Equal(hi, cell.Hi, digits);
    }

    // ================================================================== the type of the future stop (PitAnomaly)

    private static PitVisit Visit(int number, double s, bool swap, VisitKind kind = VisitKind.Stop, VisitEnd end = VisitEnd.Completed,
        bool caution = false) => new()
    {
        VisitNumber = number, Kind = kind, End = end, StationarySeconds = s, UnderCaution = caution,
        DriverBefore = 0, DriverAfter = swap ? 1 : 0,
    };

    private static EntryHistory With(int id, params PitVisit[] visits) => Fx.Entry(id) with { Visits = visits.ToImmutableList() };

    [Fact]
    [Trait("Test", "MATH-02-f3")]
    public void The_type_is_that_of_the_entrys_last_comparable_stop_by_visit_number()
    {
        var none = Array.Empty<EntryHistory>();
        Assert.True(PitAnomaly.FutureStopHasDriverChange(With(0, Visit(1, 20, false), Visit(2, 40, true)), none));
        Assert.False(PitAnomaly.FutureStopHasDriverChange(With(0, Visit(1, 40, true), Visit(2, 24, false)), none));
        // Visit order, not list order
        Assert.True(PitAnomaly.FutureStopHasDriverChange(With(0, Visit(2, 40, true), Visit(1, 20, false)), none));
        // Not comparable (07 §4.4: a completed Stop with a known S): a drive-through, an open visit, an unknown S — skipped
        Assert.True(PitAnomaly.FutureStopHasDriverChange(With(0, Visit(1, 40, true), Visit(2, double.NaN, false, VisitKind.DriveThrough),
            Visit(3, 20, false, end: VisitEnd.Open), Visit(4, double.NaN, false)), none));
        // A stop under caution is still a comparable stop of its type (its S stays out of the medians)
        Assert.True(PitAnomaly.FutureStopHasDriverChange(With(0, Visit(1, 20, false), Visit(2, 45, true, caution: true)), none));
        // Drivers not known on both sides: no driver change is seen (PitAnomaly.HasDriverChange)
        Assert.False(PitAnomaly.FutureStopHasDriverChange(With(0, Visit(1, 40, true) with { DriverBefore = -1 }), none));
    }

    [Fact]
    [Trait("Test", "MATH-02-f3")]
    public void Without_own_stops_the_type_with_more_class_stops_wins_and_a_tie_or_none_is_without_a_change()
    {
        var fresh = Fx.Entry(9);
        // 2 with : 1 without → with
        Assert.True(PitAnomaly.FutureStopHasDriverChange(fresh, new[] { With(0, Visit(1, 40, true), Visit(2, 22, false)), With(1, Visit(1, 44, true)), fresh }));
        // 1 with : 2 without → without
        Assert.False(PitAnomaly.FutureStopHasDriverChange(fresh, new[] { With(0, Visit(1, 40, true), Visit(2, 22, false)), With(1, Visit(1, 20, false)) }));
        // 1 : 1 → without
        Assert.False(PitAnomaly.FutureStopHasDriverChange(fresh, new[] { With(0, Visit(1, 40, true)), With(1, Visit(1, 20, false)) }));
        // no comparable stop in the class → without
        Assert.False(PitAnomaly.FutureStopHasDriverChange(fresh, new[] { With(0, Visit(1, double.NaN, true, VisitKind.DriveThrough)), fresh }));
        Assert.False(PitAnomaly.FutureStopHasDriverChange(fresh, Array.Empty<EntryHistory>()));
        // A driver change counts as one stop of its type, never more
        Assert.True(PitAnomaly.FutureStopHasDriverChange(fresh, new[] { With(0, Visit(1, 40, true), Visit(2, 41, true)), With(1, Visit(1, 20, false)) }));
    }

    // ================================================================== E[S | type] in the pass (07 §4.3)

    /// <summary>
    /// Mixed race, one class, 30 laps done, stops (S, type; «с» = with a driver change):
    /// A 20, 22, 45с; B 40с, 24; C 20, 20; D 50с, 46с; E none.
    /// Class stops with a change: 45, 40, 50, 46 → S̃ 45.5, |dev| 0.5, 0.5, 4.5, 5.5 → MAD 2.5, σ̂ 3.7065.
    /// Without: 20, 22, 24, 20, 20 → S̃ 20, MAD 0, σ̂ 0. No anomaly (07 §4.4): every stop with a change is ≥ 30 s, the
    /// others are within 5 s of 20, nobody has 3 own normal stops.
    /// <list type="bullet">
    /// <item>A: last stop 45с → type «with»; own typical of that type [45] (&lt; 2) → class 45.5 ± 3.7065:
    /// E[L] 52.7 [48.9935..56.4065]; typical stationary shown 45.</item>
    /// <item>B: last stop 24 → «without»; own [24] (&lt; 2) → class 20 ± 0: E[L] 27.2; shown 24.</item>
    /// <item>C: «without», own [20, 20] → 20 ± 0: E[L] 27.2; shown 20.</item>
    /// <item>D: «with», own [50, 46] → 48, MAD 2, σ̂ 2.9652: E[L] 55.2 [52.2348..58.1652]; shown 48.</item>
    /// <item>E: no stop; class 4 with : 5 without → «without» → class 20: E[L] 27.2; shown unknown.</item>
    /// </list>
    /// Mixing the types would give one median 24 (σ̂ 5.9304) for everyone without 2 own stops: A, B, E 31.2.
    /// 9 class visits with a known OH → strong (07 §9); C and D take E[S] from 2 stops of their type → at most medium
    /// (07 §4.3, §9, DL-069; the one change allowed by the user in DL-070).
    /// </summary>
    internal static RaceHistoryState MixedRace() => Fx.History(3200,
        Car(0, Fx.OwnClass, 30, Stops(new StopSpec(8, 20, false), new StopSpec(16, 22, false), new StopSpec(24, 45, true))),
        Car(1, Fx.OwnClass, 30, Stops(new StopSpec(8, 40, true), new StopSpec(16, 24, false))),
        Car(2, Fx.OwnClass, 30, Stops(new StopSpec(8, 20, false), new StopSpec(16, 20, false))),
        Car(3, Fx.OwnClass, 30, Stops(new StopSpec(8, 50, true), new StopSpec(16, 46, true))),
        Car(4, Fx.OwnClass, 30, Stops())) with { OwnEntryId = null };

    private static LiveRaceSample MixedLive() => Live(3200, (0, 30.5, 0), (1, 30.4, 10), (2, 30.3, 20), (3, 30.2, 30), (4, 30.1, 40));

    [Fact]
    [Trait("Test", "MATH-02-f3")]
    public void Mixed_race_each_entry_gets_the_expected_stop_of_its_own_type_and_the_types_never_mix()
    {
        var r = StrategyCalculator.Compute(MixedRace(), MixedLive(), StrategySettings.Default, default);
        EntryStrategy E(int id) => r.Entries[id]!;

        AssertRange(E(0).ExpectedStopLoss, 52.7 - Sigma25, 52.7, 52.7 + Sigma25);
        AssertRange(E(1).ExpectedStopLoss, 27.2, 27.2, 27.2);
        AssertRange(E(2).ExpectedStopLoss, 27.2, 27.2, 27.2);
        AssertRange(E(3).ExpectedStopLoss, 55.2 - Sigma2, 55.2, 55.2 + Sigma2);
        AssertRange(E(4).ExpectedStopLoss, 27.2, 27.2, 27.2);
        // DL-070: C and D take E[S] from 2 own stops of their type — at most medium (07 §4.3, §9; DL-069); the others strong
        var strength = new[] { Strength.Strong, Strength.Strong, Strength.Medium, Strength.Medium, Strength.Strong };
        for (int id = 0; id < 5; id++) Assert.Equal(strength[id], E(id).ExpectedStopLoss.Strength);

        Assert.Equal(45.0, E(0).TypicalStationary.Value, 9);
        Assert.Equal(24.0, E(1).TypicalStationary.Value, 9);
        Assert.Equal(20.0, E(2).TypicalStationary.Value, 9);
        Assert.Equal(48.0, E(3).TypicalStationary.Value, 9);
        Assert.False(E(4).TypicalStationary.IsKnown);

        // Nothing is anomalous: the driver change stops are exempt (≥ 30 s), the others within 5 s of the class median
        Assert.All(r.Verdicts.Values, v => Assert.False(v.IsAnomaly));
        for (int id = 0; id < 5; id++) Assert.True(E(id).NetPosition.IsKnown, $"entry {id}: net position unknown");
    }

    /// <summary>
    /// The same mixed race with the last stop of A (the only one of its type for A) flipped: A 20, 22, 45 without a
    /// change. A's type is now «without». The 45 s stop is first checked as an anomaly (07 §4.4): class without a change
    /// 20, 22, 45, 24, 20, 20 → sorted 20, 20, 20, 22, 24, 45, S̃ 21, |dev| 1, 1, 1, 1, 3, 24 → MAD 1, σ̂ 1.4826, threshold
    /// max(5, 4.4478) = 5 (A has only 2 own normal stops before it, so the class is the basis): 45 − 21 = 24 &gt; 5 — an
    /// anomaly (longer), out of A's typical stops → own [20, 22], median 21, MAD 1, σ̂ 1.4826: E[L] 28.2 [26.7174..29.6826].
    /// D keeps its own stops with a change (55.2 ± 2.9652): a stop's type, not the entry, decides which sample it joins.
    /// </summary>
    [Fact]
    [Trait("Test", "MATH-02-f3")]
    public void Flipping_the_type_of_the_last_stop_moves_the_entry_to_the_other_sample()
    {
        var h = MixedRace();
        h = h with { Entries = h.Entries.SetItem(0, Car(0, Fx.OwnClass, 30, Stops(new StopSpec(8, 20, false), new StopSpec(16, 22, false), new StopSpec(24, 45, false)))) };
        var r = StrategyCalculator.Compute(h, MixedLive(), StrategySettings.Default, default);

        Assert.True(r.Verdicts[(0, 3)].IsAnomaly);
        AssertRange(r.Entries[0]!.ExpectedStopLoss, 28.2 - Sigma1, 28.2, 28.2 + Sigma1);
        AssertRange(r.Entries[3]!.ExpectedStopLoss, 55.2 - Sigma2, 55.2, 55.2 + Sigma2);
    }

    /// <summary>
    /// Too few stops of the type keep the uncertainty (07 §9, DL-067): a class of 2 cars, one stop each, both with a
    /// change — 40 and 44. Each has &lt; 2 own stops of the type → class median 42, |dev| 2, 2 → σ̂ 2.9652:
    /// E[L] 49.2 [46.2348..52.1652], and only 2 class visits → medium, not strong.
    /// </summary>
    [Fact]
    [Trait("Test", "MATH-02-f3")]
    public void Few_stops_of_the_type_give_the_class_range_and_a_medium_strength()
    {
        var h = Fx.History(1500,
            Car(0, Fx.OwnClass, 14, Stops(new StopSpec(10, 40, true))),
            Car(1, Fx.OwnClass, 14, Stops(new StopSpec(10, 44, true)))) with { OwnEntryId = null };
        var r = StrategyCalculator.Compute(h, Live(1500, (0, 14.5, 0), (1, 14.3, 20)), StrategySettings.Default, default);
        foreach (int id in new[] { 0, 1 })
        {
            var l = r.Entries[id]!.ExpectedStopLoss;
            AssertRange(l, 49.2 - Sigma2, 49.2, 49.2 + Sigma2);
            Assert.Equal(Strength.Medium, l.Strength);
        }
    }

    /// <summary>
    /// No green stop of the type anywhere → E[S] and E[L_stop] unknown, never borrowed from the other type: H's only stop
    /// (45 s with a change) was under caution — its type is «with», but caution stops stay out of the medians; the
    /// class has only green stops without a change (C 20, 20 → 27.2 for C). H gets no E[L], not 27.2.
    /// </summary>
    [Fact]
    [Trait("Test", "MATH-02-f3")]
    public void No_stop_of_the_type_leaves_the_expected_stop_unknown()
    {
        var h = Fx.History(2000,
            Car(0, Fx.OwnClass, 18, Stops(new StopSpec(8, 20, false), new StopSpec(16, 20, false))),
            Car(1, Fx.OwnClass, 18, Stops(new StopSpec(10, 45, true, Caution: true)))) with { OwnEntryId = null };
        var r = StrategyCalculator.Compute(h, Live(2000, (0, 18.5, 0), (1, 18.3, 20)), StrategySettings.Default, default);
        AssertRange(r.Entries[0]!.ExpectedStopLoss, 27.2, 27.2, 27.2);
        Assert.False(r.Entries[1]!.ExpectedStopLoss.IsKnown);
        Assert.False(r.Entries[1]!.CurrentVisitRemainder.IsKnown);
    }

    // ================================================================== a driver change by itself changes no sample

    /// <summary>
    /// A team race where every stop is a driver change, against the identical race without any change (same laps, same
    /// S). One class, 25 laps done, stops (lap: S): A 10: 40, 20: 40; B 9: 38, 19: 42; C 11: 41, 21: 39; D 10: 40,
    /// 20: 44 with a late join (its first stint's start not seen, PartialStart — not representative, П11 а).
    /// <para>Without a change: class S̃ 40, MAD 1, σ̂ 1.4826, threshold 5 — the largest deviation is 4 (44): no anomaly;
    /// with a change every stop is ≥ 30 s: exempt. So the verdicts let the same stints through, and the type of every
    /// entry is its own type in each race. E[S] own (2 stops each): A 40 ± 0, B 40 ± 2.9652, C 40 ± 1.4826,
    /// D 42 ± 2.9652 → E[L] A 47.2, B 47.2 [44.2348..50.1652], C 47.2 [45.7174..48.6826], D 49.2 [46.2348..52.1652] —
    /// in both races.</para>
    /// <para>Relation: every strategy value of every entry is the same in both races — the change neither drops a stop
    /// or a stint from the samples nor adds one (no proof of a full refuel or of a full fuel stint); D's first stint stays
    /// out of the capacity as unobserved. Before DL-067 the race with the changes had E[L] and the net position unknown
    /// for all.</para>
    /// </summary>
    [Fact]
    [Trait("Test", "MATH-02-f3")]
    public void A_race_with_a_driver_change_at_every_stop_equals_the_same_race_without_them()
    {
        static RaceHistoryState Race(bool swap) => Fx.History(2700,
            Car(0, Fx.OwnClass, 25, Stops(new StopSpec(10, 40, swap), new StopSpec(20, 40, swap))),
            Car(1, Fx.OwnClass, 25, Stops(new StopSpec(9, 38, swap), new StopSpec(19, 42, swap))),
            Car(2, Fx.OwnClass, 25, Stops(new StopSpec(11, 41, swap), new StopSpec(21, 39, swap))),
            Car(3, Fx.OwnClass, 25, Stops(new StopSpec(10, 40, swap), new StopSpec(20, 44, swap)), firstStartUnseen: true)) with { OwnEntryId = null };
        var live = Live(2700, (0, 25.5, 0), (1, 25.3, 20), (2, 25.1, 40), (3, 24.9, 60));

        var with = StrategyCalculator.Compute(Race(true), live, StrategySettings.Default, default);
        var without = StrategyCalculator.Compute(Race(false), live, StrategySettings.Default, default);

        Assert.All(Race(true).Entries, e => Assert.All(e.Visits, v => Assert.True(PitAnomaly.HasDriverChange(v))));
        Assert.All(Race(false).Entries, e => Assert.All(e.Visits, v => Assert.False(PitAnomaly.HasDriverChange(v))));

        AssertRange(with.Entries[0]!.ExpectedStopLoss, 47.2, 47.2, 47.2);
        AssertRange(with.Entries[1]!.ExpectedStopLoss, 47.2 - Sigma2, 47.2, 47.2 + Sigma2);
        AssertRange(with.Entries[2]!.ExpectedStopLoss, 47.2 - Sigma1, 47.2, 47.2 + Sigma1);
        AssertRange(with.Entries[3]!.ExpectedStopLoss, 49.2 - Sigma2, 49.2, 49.2 + Sigma2);

        for (int id = 0; id < 4; id++)
        {
            var a = with.Entries[id]!;
            var b = without.Entries[id]!;
            Assert.True(a.NetPosition.IsKnown, $"entry {id}: net position unknown with the changes");
            Assert.True(a.StopsRemaining.IsKnown && a.StintCapacity.IsKnown, $"entry {id}: stops unknown with the changes");
            Assert.Equal(b.StopsRemaining, a.StopsRemaining);
            Assert.Equal(b.PitWindowLaps, a.PitWindowLaps);
            Assert.Equal(b.StintCapacity, a.StintCapacity);
            Assert.Equal(b.ExpectedStopLoss, a.ExpectedStopLoss);
            Assert.Equal(b.NetPosition, a.NetPosition);
            Assert.Equal(b.NetGap, a.NetGap);
            Assert.Equal(b.TypicalStationary, a.TypicalStationary);
        }

        // The fuel stints are those between the stops whatever the driver: A, B, C have 2 representative stints each
        // (10, 10 / 9, 10 / 11, 10 laps) — strong (07 §9: ≥ 2 full stints, spread ≤ 2 laps); D only its second one
        // (10 laps; the first began before it was seen) — medium, in both races.
        foreach (int id in new[] { 0, 1, 2 }) Assert.Equal(Strength.Strong, with.Entries[id]!.StintCapacity.Strength);
        Assert.Equal(Strength.Medium, with.Entries[3]!.StintCapacity.Strength);
    }

    // ================================================================== a driver change does not close a full fuel stint

    /// <summary>
    /// A short stop with a driver change and no refuel seen (a rival's service is never seen, 07 §4.1) and the same stop
    /// without the change. 30 laps done, stops (lap: S): A 10: 40, 16: 12 (with a change, or without — the twin race),
    /// 26: 40; B 10: 40, 20: 40; C 10: 41, 20: 39.
    /// <para>07 §4.4: a change exempts only a stop of at least 30 s (§12); a shorter one "is compared as usual". Class
    /// baseline without a change — with the swap 40, 40, 40, 40, 41, 39 → S̃ 40, |dev| 0, 0, 0, 0, 1, 1 → MAD 0, σ̂ 0;
    /// in the twin 12, 39, 40, 40, 40, 40, 41 → S̃ 40, |dev| 0, 0, 0, 0, 1, 1, 28 → MAD 0, σ̂ 0. A has one own normal
    /// stop before #2 (&lt; 3) → the class is the basis, threshold max(5, 0) = 5: 12 − 40 = −28, |−28| &gt; 5 — an anomaly
    /// (shorter) in both races.</para>
    /// <para>Stints of A (07 §5.2, П6, П7, П11 е): 10 (start → #1, normal stop) — full; 6 (#1 → #2, anomalous stop) —
    /// not full; 10 (#2 → #3) — begun after a stop of unknown purpose, not representative; then the open stint. Full
    /// stints [10], so the capacity is 10..10..10 from one own stint — medium (07 §9); the open stint (exit of #3 at
    /// 27 − 1 + 0.06 = 26.06, now 30.5: 4.44 laps) does not grow it (П8). If the driver change closed a full fuel stint,
    /// the 6-lap stint would pass the half-median test (median of 10, 6, 10 is 10; 6 ≥ 5) and the capacity would become
    /// 6..10..10 — only the 07 §4.4 verdict keeps it out, with or without the change.</para>
    /// </summary>
    [Fact]
    [Trait("Test", "MATH-02-f3")]
    public void A_short_driver_change_stop_does_not_close_a_full_fuel_stint()
    {
        static RaceHistoryState Race(bool swap) => Fx.History(3200,
            Car(0, Fx.OwnClass, 30, Stops(new StopSpec(10, 40, false), new StopSpec(16, 12, swap), new StopSpec(26, 40, false))),
            Car(1, Fx.OwnClass, 30, Stops(new StopSpec(10, 40, false), new StopSpec(20, 40, false))),
            Car(2, Fx.OwnClass, 30, Stops(new StopSpec(10, 41, false), new StopSpec(20, 39, false)))) with { OwnEntryId = null };
        var live = Live(3200, (0, 30.5, 0), (1, 30.4, 10), (2, 30.3, 20));

        foreach (bool swap in new[] { true, false })
        {
            var h = Race(swap);
            var a = h.Entries[0];
            Assert.Equal(swap, PitAnomaly.HasDriverChange(a.Visits[1]));

            // The verdict of the short stop (07 §4.4): against the class, an anomaly whatever the driver
            var baseline = PitAnomaly.ClassBaseline(h.Entries, driverChange: false);
            Assert.Equal(40.0, baseline.Median, 9);
            Assert.Equal(0.0, baseline.Sigma, 9);
            var verdict = PitAnomaly.Classify(a, baseline).Single(v => v.VisitNumber == 2);
            Assert.Equal(StationaryBasis.Class, verdict.Basis);
            Assert.Equal(StationaryDeviation.Shorter, verdict.Kind);
            Assert.Equal(-28.0, verdict.Deviation, 9);
            Assert.Equal(5.0, verdict.Threshold, 9);
            Assert.Equal(swap, verdict.DriverChanged);   // named as the probable cause, not an exemption

            // The stints and the full stints (07 §5.2, П6, П7, П11 е)
            var stints = StopsModel.CompletedStintsFrom(a, PitAnomaly.AnomalyTest(PitAnomaly.Classify(a, baseline)), out bool firstKnown);
            Assert.True(firstKnown);
            Assert.Equal(new[] { (10.0, StintEndKind.NormalStop), (6.0, StintEndKind.AnomalousStop), (10.0, StintEndKind.NormalStop) },
                stints.Select(s => (s.Laps, s.End)));
            var analysis = StopsModel.Analyze(stints, firstKnown, 4.44);
            Assert.Equal(new[] { 10.0 }, analysis.FullStints);
            Assert.Equal(new[] { new ExcludedStint(6, StintExclusion.NotFull), new ExcludedStint(10, StintExclusion.AfterUnknownStop) },
                analysis.Excluded);
        }

        // The pass: the same capacity of A with and without the change, 10..10..10 medium, and every strategy value equal
        var with = StrategyCalculator.Compute(Race(true), live, StrategySettings.Default, default);
        var without = StrategyCalculator.Compute(Race(false), live, StrategySettings.Default, default);
        Assert.True(with.Verdicts[(0, 2)].IsAnomaly);
        Assert.True(without.Verdicts[(0, 2)].IsAnomaly);
        AssertRange(with.Entries[0]!.StintCapacity, 10, 10, 10);
        Assert.Equal(Strength.Medium, with.Entries[0]!.StintCapacity.Strength);
        for (int id = 0; id < 3; id++)
        {
            var x = with.Entries[id]!;
            var y = without.Entries[id]!;
            Assert.Equal(y.StintCapacity, x.StintCapacity);
            Assert.Equal(y.StopsRemaining, x.StopsRemaining);
            Assert.Equal(y.PitWindowLaps, x.PitWindowLaps);
            Assert.Equal(y.ExpectedStopLoss, x.ExpectedStopLoss);
            Assert.Equal(y.NetPosition, x.NetPosition);
            Assert.Equal(y.NetGap, x.NetGap);
            Assert.Equal(y.TypicalStationary, x.TypicalStationary);
        }
    }
}

/// <summary>
/// MATH-02-f4 (decisions of the user DL-069 and DL-070 option A, 07 §13 П6 refinement, §4.3, §9). Two fixes:
/// <list type="number">
/// <item>The 07 §12 rule "a stop with a driver change of at least 30 s is not an anomaly" stays for the 07 §4.4 verdict
/// and the alert, but proves no end of a full fuel stint. For the stint rules (П6, П7, П10, П11) a stop with a driver
/// change is compared with the comparable stops with a driver change in the class (green completed Stops with a known S,
/// the stop itself included — the same method as the class base of 07 §4.4 for stops without a change), when at least
/// one other such stop exists; else with the class stops without a change (the samples never mix); threshold
/// max(5 s, 3·σ̂) both ways; over it, or no base — not confirmed: it does not close a full stint and the next stint is
/// not representative (П7, П11 а, е). With two stops in the base an anomaly is never found — the small-sample limit
/// accepted by the user (07 П6, DL-070).</item>
/// <item>The strength of E[L_stop] is the lesser of the one by class visits and the cap by n_тип — the stops in the
/// sample E[S | type] came from (own of the type with ≥ 2, else the class stops of the type): 0 unknown, 1 at most weak,
/// 2 at most medium, ≥ 3 strong allowed. Stops of the other type never count. The origin of E[S] (own / class) is kept
/// in the strategy model.</item>
/// </list>
/// Fixture: <see cref="FutureStopTypeTests.Car"/> (оракул б, as SC-01): E[L_stop] = 7.2 + E[S] with the range E[S] ± σ̂.
/// Medians and σ̂ = 1.4826·MAD are hand arithmetic in the comments, checked by an independent script (not the code
/// under test); thresholds and stint lists follow from 07 П6, П7, П11 by hand. Everything is synthetic.
/// </summary>
public class DriverChangeStintTests
{
    private const double Sigma1 = 1.4826;     // 1.4826·1
    private const double Sigma05 = 0.7413;    // 1.4826·0.5
    private const double Sigma2 = 2.9652;     // 1.4826·2
    private const double Sigma25 = 3.7065;    // 1.4826·2.5

    private static FutureStopTypeTests.StopSpec S(int lap, double s, bool swap, bool caution = false) => new(lap, s, swap, caution);
    private static FutureStopTypeTests.StopSpec[] Stops(params FutureStopTypeTests.StopSpec[] s) => s;
    private static EntryHistory Car(int id, int laps, params FutureStopTypeTests.StopSpec[] stops) =>
        FutureStopTypeTests.Car(id, Fx.OwnClass, laps, stops);

    /// <summary>A Green laps race at <paramref name="now"/>: entry i on track at <paramref name="progress"/>[i], 30 laps left.</summary>
    private static LiveRaceSample Live(double now, params (int Id, double Progress, double Gap)[] cars) =>
        Fx.Live(now, cars.Select(c => (Fx.SlotOf(c.Id), Fx.Car() with { Progress = c.Progress, GapToClassLeader = c.Gap, LastLapTime = 100 })).ToArray()) with
        {
            EndRule = RaceEndRule.Laps,
            LapsRemaining = ValueCell.Known(30, ValueOrigin.Measured, Freshness.Fresh),
        };

    private static void AssertRange(RangeCell cell, double lo, double mid, double hi, int digits = 6)
    {
        Assert.True(cell.IsKnown, "unknown");
        Assert.Equal(lo, cell.Lo, digits);
        Assert.Equal(mid, cell.Mid, digits);
        Assert.Equal(hi, cell.Hi, digits);
    }

    private static IReadOnlyList<CompletedStint> StintsOf(RaceHistoryState h, int id)
    {
        var e = h.Entries[id];
        var verdicts = PitAnomaly.Classify(e, PitAnomaly.ClassBaseline(h.Entries, driverChange: false));
        return StopsModel.CompletedStintsFrom(e, PitAnomaly.StintAnomalyTest(e, verdicts, h.Entries), out _);
    }

    private static void AssertCheck(DriverChangeStopCheck c, double reference, double sigma, double threshold, double deviation,
        int baseCount, bool withoutChange, bool confirmed)
    {
        Assert.Equal(reference, c.Reference, 6);
        Assert.Equal(sigma, c.Sigma, 6);
        Assert.Equal(threshold, c.Threshold, 6);
        Assert.Equal(deviation, c.Deviation, 6);
        Assert.Equal(baseCount, c.BaseCount);
        Assert.Equal(withoutChange, c.BaseWithoutDriverChange);
        Assert.Equal(confirmed, c.Confirmed);
    }

    // ================================================================== (а) the user's example

    /// <summary>
    /// The user's example (DL-069): a team class where the stops with a driver change take ≈ 60 s; A hands over in 35 s
    /// without a refuel (the service of a rival is never seen, 07 §4.1). 34 laps done, stops (lap: S, all with a change):
    /// A 10: 60, 15: 35, 20: 60, 30: 60; B 10: 60, 20: 61, 30: 59; C 10: 59, 20: 60, 30: 61.
    /// <para>07 §4.4 verdict of A #2: a change with S = 35 ≥ 30 s — exempt (07 §12): not an anomaly, no alert, as before.</para>
    /// <para>П6 (DL-069, DL-070 option A) for the stints: the stops with a change in the class, the 35 itself included
    /// (it has 9 others) — A 60, 35, 60, 60, B 60, 61, 59, C 59, 60, 61 (10) → sorted 35, 59, 59, 60, 60, 60, 60, 60, 61,
    /// 61, S̃ (60 + 60)/2 = 60, |dev| 25, 1, 1, 0, 0, 0, 0, 0, 1, 1 → sorted 0, 0, 0, 0, 0, 1, 1, 1, 1, 25, MAD
    /// (0 + 1)/2 = 0.5, σ̂ 0.7413, threshold max(5, 2.2239) = 5; 35 − 60 = −25, |−25| &gt; 5 — not confirmed. Every other
    /// stop is checked against the same base of 10 and confirmed: 60 → 0, 61 → +1, 59 → −1.</para>
    /// <para>Stints of A: 10 (start → #1) full; 5 (#1 → #2, ended by the unconfirmed change) not full; 5 (#2 → #3) begun
    /// after a stop of unknown purpose — not representative (П11 е); 10 (#3 → #4) full; open 34.5 − 30.06 = 4.44 laps.
    /// Full stints [10, 10]: capacity 10..10..10, strong (07 §9: ≥ 2 full stints, spread 0). With the 30 s exemption as
    /// the stint test the 5-lap stints would pass the half-median test (median of 10, 5, 5, 10 is 7.5; 5 ≥ 3.75) and the
    /// capacity would be 5..7.5..10.</para>
    /// </summary>
    [Fact]
    [Trait("Test", "MATH-02-f4")]
    public void A_35_s_driver_change_in_a_class_of_60_s_changes_does_not_close_a_full_stint_and_raises_no_alert()
    {
        var h = Fx.History(3700,
            Car(0, 34, S(10, 60, true), S(15, 35, true), S(20, 60, true), S(30, 60, true)),
            Car(1, 34, S(10, 60, true), S(20, 61, true), S(30, 59, true)),
            Car(2, 34, S(10, 59, true), S(20, 60, true), S(30, 61, true))) with { OwnEntryId = null };
        var a = h.Entries[0];
        var swap35 = a.Visits[1];
        Assert.Equal(35.0, swap35.StationarySeconds);
        Assert.True(PitAnomaly.HasDriverChange(swap35));

        // П6 (DL-069, DL-070 option A): against the changes of the class, itself included — not confirmed
        AssertCheck(PitAnomaly.CheckDriverChangeStop(0, swap35, h.Entries), 60, Sigma05, 5, -25, 10, withoutChange: false, confirmed: false);
        AssertCheck(PitAnomaly.CheckDriverChangeStop(0, a.Visits[2], h.Entries), 60, Sigma05, 5, 0, 10, withoutChange: false, confirmed: true);
        AssertCheck(PitAnomaly.CheckDriverChangeStop(1, h.Entries[1].Visits[1], h.Entries), 60, Sigma05, 5, 1, 10, withoutChange: false, confirmed: true);
        AssertCheck(PitAnomaly.CheckDriverChangeStop(1, h.Entries[1].Visits[2], h.Entries), 60, Sigma05, 5, -1, 10, withoutChange: false, confirmed: true);
        foreach (var e in h.Entries)
            foreach (var v in e.Visits)
                if (!(e.EntryId == 0 && v.VisitNumber == 2))
                    Assert.True(PitAnomaly.CheckDriverChangeStop(e.EntryId, v, h.Entries).Confirmed, $"entry {e.EntryId} visit {v.VisitNumber}");

        // 07 §4.4: the verdict and the alert are unchanged — exempt, not an anomaly, no alert
        var r = StrategyCalculator.Compute(h, Live(3700, (0, 34.5, 0), (1, 34.4, 10), (2, 34.3, 20)), StrategySettings.Default, default);
        var verdict = r.Verdicts[(0, 2)];
        Assert.Equal(StationaryBasis.DriverChange, verdict.Basis);
        Assert.False(verdict.IsAnomaly);
        Assert.False(r.Entries[0]!.StationaryAnomaly);
        var logged = h with
        {
            EventLog = ImmutableList.Create(new ApexHUD.Core.RaceControl.Contracts.EventLogEntry(101, RaceEventKind.PitVisitCompleted, swap35.ExitTime, 0, 2, Guid.Empty)),
        };
        Assert.Empty(Alerts.StationaryAnomalies(logged, 0, (e, v) => r.Verdicts.TryGetValue((e, v), out var x) ? x : null, null));
        // (control: the same event with an anomalous verdict does raise the alert)
        Assert.Single(Alerts.StationaryAnomalies(logged, 0, (_, _) => new StationaryVerdict { Kind = StationaryDeviation.Shorter }, null));

        // The verdict alone would let the 35 s change close a stint (the old stint test); the stint test does not
        var byVerdict = StopsModel.CompletedStintsFrom(a, PitAnomaly.AnomalyTest(PitAnomaly.Classify(a, PitAnomaly.ClassBaseline(h.Entries))), out _);
        Assert.All(byVerdict, s => Assert.Equal(StintEndKind.NormalStop, s.End));
        var stints = StintsOf(h, 0);
        Assert.Equal(new[] { (10.0, StintEndKind.NormalStop), (5.0, StintEndKind.AnomalousStop), (5.0, StintEndKind.NormalStop), (10.0, StintEndKind.NormalStop) },
            stints.Select(s => (s.Laps, s.End)));
        var analysis = StopsModel.Analyze(stints, true, 4.44);
        Assert.Equal(new[] { 10.0, 10.0 }, analysis.FullStints);
        Assert.Equal(new[] { new ExcludedStint(5, StintExclusion.NotFull), new ExcludedStint(5, StintExclusion.AfterUnknownStop) }, analysis.Excluded);

        // The pass: A's capacity from its two full stints only
        AssertRange(r.Entries[0]!.StintCapacity, 10, 10, 10);
        Assert.Equal(Strength.Strong, r.Entries[0]!.StintCapacity.Strength);
        for (int id = 0; id < 3; id++) Assert.True(r.Entries[id]!.NetPosition.IsKnown, $"entry {id}: net position unknown");
    }

    // ================================================================== (б) base without a driver change

    /// <summary>
    /// No other stop with a driver change in the class: the base is the class stops without one (without the stop
    /// itself — it has a change, so it is not there anyway). 24 laps done: A 10: 60, 15: 35с, 20: 60; B 10: 60, 20: 60;
    /// C 10: 61, 20: 59. Base 60, 60, 60, 60, 61, 59 → sorted 59, 60, 60, 60, 60, 61, S̃ 60, |dev| 1, 0, 0, 0, 0, 1 → MAD 0,
    /// σ̂ 0, threshold 5: 35 − 60 = −25 — not confirmed; stints of A 10 full, 5 not full, 5 after a stop of unknown
    /// purpose; full [10] → capacity 10..10..10 medium (one full stint). The same race with a 58 s change: −2, within 5 —
    /// confirmed, every stint of A ends at a normal stop. The verdict of the 35 s change: exempt, not an anomaly.
    /// </summary>
    [Fact]
    [Trait("Test", "MATH-02-f4")]
    public void Without_other_driver_changes_the_change_is_compared_with_the_class_stops_without_one()
    {
        static RaceHistoryState Race(double swapS) => Fx.History(2700,
            Car(0, 24, S(10, 60, false), S(15, swapS, true), S(20, 60, false)),
            Car(1, 24, S(10, 60, false), S(20, 60, false)),
            Car(2, 24, S(10, 61, false), S(20, 59, false))) with { OwnEntryId = null };

        var h = Race(35);
        AssertCheck(PitAnomaly.CheckDriverChangeStop(0, h.Entries[0].Visits[1], h.Entries), 60, 0, 5, -25, 6, withoutChange: true, confirmed: false);
        Assert.Equal(new[] { StintEndKind.NormalStop, StintEndKind.AnomalousStop, StintEndKind.NormalStop }, StintsOf(h, 0).Select(s => s.End));
        var analysis = StopsModel.Analyze(StintsOf(h, 0), true, 4.44);
        Assert.Equal(new[] { 10.0 }, analysis.FullStints);
        Assert.Equal(new[] { new ExcludedStint(5, StintExclusion.NotFull), new ExcludedStint(5, StintExclusion.AfterUnknownStop) }, analysis.Excluded);

        var r = StrategyCalculator.Compute(h, Live(2700, (0, 24.5, 0), (1, 24.4, 10), (2, 24.3, 20)), StrategySettings.Default, default);
        Assert.Equal(StationaryBasis.DriverChange, r.Verdicts[(0, 2)].Basis);
        Assert.False(r.Verdicts[(0, 2)].IsAnomaly);
        AssertRange(r.Entries[0]!.StintCapacity, 10, 10, 10);
        Assert.Equal(Strength.Medium, r.Entries[0]!.StintCapacity.Strength);

        // Within the threshold: a 58 s change is not different from the comparable stops and closes a stint as usual
        var near = Race(58);
        AssertCheck(PitAnomaly.CheckDriverChangeStop(0, near.Entries[0].Visits[1], near.Entries), 60, 0, 5, -2, 6, withoutChange: true, confirmed: true);
        Assert.All(StintsOf(near, 0), s => Assert.Equal(StintEndKind.NormalStop, s.End));
    }

    // ================================================================== (в) no base at all

    /// <summary>
    /// The only stop of the class is a driver change (60 s): no base at all — not confirmed, its stint does not count as
    /// full (A: one stint of 10 laps ended by it); the stop itself alone is no base (DL-070: at least one other change).
    /// When a second comparable change (B, 61 s) appears, both are checked against the base of both (DL-070 option A):
    /// [60, 61] → S̃ 60.5, |dev| 0.5, 0.5 → MAD 0.5, σ̂ 0.7413, threshold max(5, 2.2239) = 5; A −0.5, B +0.5 — both
    /// confirmed, both stints of 10 laps are full (capacity 10..10..10, medium: one full stint each).
    /// </summary>
    [Fact]
    [Trait("Test", "MATH-02-f4")]
    public void A_lone_driver_change_is_not_confirmed_until_a_second_comparable_one_appears()
    {
        var lone = Fx.History(1500, Car(0, 14, S(10, 60, true)), Car(1, 14)) with { OwnEntryId = null };
        var check = PitAnomaly.CheckDriverChangeStop(0, lone.Entries[0].Visits[0], lone.Entries);
        Assert.False(check.Confirmed);
        Assert.Equal(0, check.BaseCount);
        Assert.True(check.BaseWithoutDriverChange);   // the fallback, empty: B has no stop
        Assert.True(double.IsNaN(check.Reference));
        Assert.Equal(new[] { (10.0, StintEndKind.AnomalousStop) }, StintsOf(lone, 0).Select(s => (s.Laps, s.End)));
        Assert.Empty(StopsModel.Analyze(StintsOf(lone, 0), true, 3.44).FullStints);
        // The verdict: exempt as before (07 §12)
        Assert.Equal(StationaryBasis.DriverChange, PitAnomaly.Classify(lone.Entries[0], StationaryBaseline.None).Single().Basis);

        var two = Fx.History(1500, Car(0, 14, S(10, 60, true)), Car(1, 14, S(10, 61, true))) with { OwnEntryId = null };
        AssertCheck(PitAnomaly.CheckDriverChangeStop(0, two.Entries[0].Visits[0], two.Entries), 60.5, Sigma05, 5, -0.5, 2, withoutChange: false, confirmed: true);
        AssertCheck(PitAnomaly.CheckDriverChangeStop(1, two.Entries[1].Visits[0], two.Entries), 60.5, Sigma05, 5, 0.5, 2, withoutChange: false, confirmed: true);
        var r = StrategyCalculator.Compute(two, Live(1500, (0, 14.5, 0), (1, 14.4, 10)), StrategySettings.Default, default);
        foreach (int id in new[] { 0, 1 })
        {
            Assert.Equal(new[] { (10.0, StintEndKind.NormalStop) }, StintsOf(two, id).Select(s => (s.Laps, s.End)));
            AssertRange(r.Entries[id]!.StintCapacity, 10, 10, 10);
            Assert.Equal(Strength.Medium, r.Entries[id]!.StintCapacity.Strength);
        }
    }

    // ================================================================== (в′) the small-sample limit (DL-070)

    /// <summary>
    /// The limit accepted by the user (07 П6, DL-070): with two comparable changes an anomaly is not found. A 10: 35с,
    /// B 10: 60с, 14 laps done: base [35, 60] → S̃ 47.5, |dev| 12.5, 12.5 → MAD 12.5, σ̂ 18.5325, threshold
    /// max(5, 55.5975) = 55.5975 &gt; 12.5 — both confirmed, both 10-lap stints end at a normal stop (no proof of a full
    /// refuel: confirmed only means "not different from the comparable stops"). The same limit holds for the class base of
    /// 07 §4.4 without a change: two stops 35 and 60 → the same S̃ and threshold, neither is an anomaly. One more
    /// comparable change (C 10: 60с) is enough: [35, 60, 60] → S̃ 60, |dev| 25, 0, 0 → MAD 0, σ̂ 0, threshold 5 —
    /// 35 − 60 = −25, not confirmed; B and C (0) confirmed. The uncertainty of the small sample is carried by the strength
    /// limits (07 §9, §4.3), which do not change: E[L_stop] of A and B — class «with» n 2 → at most medium.
    /// </summary>
    [Fact]
    [Trait("Test", "MATH-02-f4")]
    public void Two_comparable_changes_35_and_60_s_find_no_anomaly_the_accepted_small_sample_limit()
    {
        var two = Fx.History(1500, Car(0, 14, S(10, 35, true)), Car(1, 14, S(10, 60, true))) with { OwnEntryId = null };
        AssertCheck(PitAnomaly.CheckDriverChangeStop(0, two.Entries[0].Visits[0], two.Entries), 47.5, 12.5 * 1.4826, 3 * 12.5 * 1.4826, -12.5, 2, withoutChange: false, confirmed: true);
        AssertCheck(PitAnomaly.CheckDriverChangeStop(1, two.Entries[1].Visits[0], two.Entries), 47.5, 12.5 * 1.4826, 3 * 12.5 * 1.4826, 12.5, 2, withoutChange: false, confirmed: true);
        foreach (int id in new[] { 0, 1 })
            Assert.Equal(new[] { (10.0, StintEndKind.NormalStop) }, StintsOf(two, id).Select(s => (s.Laps, s.End)));
        var r = StrategyCalculator.Compute(two, Live(1500, (0, 14.5, 0), (1, 14.4, 10)), StrategySettings.Default, default);
        foreach (int id in new[] { 0, 1 })
        {
            Assert.Equal((true, ExpectedStationarySource.Class, 2), (r.ExpectedStationary[id].DriverChange, r.ExpectedStationary[id].Source, r.ExpectedStationary[id].StopsOfType));
            Assert.Equal(Strength.Medium, r.Entries[id]!.ExpectedStopLoss.Strength);
        }

        // The same limit in the 07 §4.4 class base for stops without a change: 35 and 60, neither anomalous
        var plain = Fx.History(1500, Car(0, 14, S(10, 35, false)), Car(1, 14, S(10, 60, false))) with { OwnEntryId = null };
        var baseline = PitAnomaly.ClassBaseline(plain.Entries, driverChange: false);
        Assert.Equal(47.5, baseline.Median, 9);
        foreach (var e in plain.Entries)
            Assert.False(PitAnomaly.Classify(e, baseline).Single().IsAnomaly);

        // A third comparable change finds it
        var three = Fx.History(1500, Car(0, 14, S(10, 35, true)), Car(1, 14, S(10, 60, true)), Car(2, 14, S(10, 60, true))) with { OwnEntryId = null };
        AssertCheck(PitAnomaly.CheckDriverChangeStop(0, three.Entries[0].Visits[0], three.Entries), 60, 0, 5, -25, 3, withoutChange: false, confirmed: false);
        AssertCheck(PitAnomaly.CheckDriverChangeStop(1, three.Entries[1].Visits[0], three.Entries), 60, 0, 5, 0, 3, withoutChange: false, confirmed: true);
        AssertCheck(PitAnomaly.CheckDriverChangeStop(2, three.Entries[2].Visits[0], three.Entries), 60, 0, 5, 0, 3, withoutChange: false, confirmed: true);
        Assert.Equal(new[] { (10.0, StintEndKind.AnomalousStop) }, StintsOf(three, 0).Select(s => (s.Laps, s.End)));
    }

    // ================================================================== (г) team race: every stop a driver change

    /// <summary>
    /// A team race where every stop is a driver change (the unit form of the MATH-02-f3 scenario, 25 laps done): A 10: 40,
    /// 20: 40; B 10: 36, 20: 44; C 10: 50; D no stop yet. Without regular stops the strategy is not unknown: the changes
    /// are checked against each other with the same method as the class base of 07 §4.4 (DL-070 option A) — one base of
    /// all 5 green changes, each stop included in it (each has 4 others): sorted 36, 40, 40, 44, 50 → S̃ 40, |dev| 4, 0, 0,
    /// 4, 10 → sorted 0, 0, 4, 4, 10 → MAD 4, σ̂ 5.9304, threshold 17.7912.
    /// <list type="bullet">
    /// <item>A 40 (#1, #2): deviation 0 — confirmed;</item>
    /// <item>B 36: −4, B 44: +4 — confirmed;</item>
    /// <item>C 50: +10 — confirmed (10 ≤ 17.7912), as the same 50 s stop without a change would be against the class base
    /// of 07 §4.4 for such stops (the f3 metamorphic tests: the same race with and without the changes).</item>
    /// </list>
    /// A and B: full stints [10, 10] — capacity strong from their own stints. C: one own full stint (10) — medium (07 §9).
    /// The stops, E[L] and the net position stay known for every car (no regression to an unknown strategy).
    /// </summary>
    [Fact]
    [Trait("Test", "MATH-02-f4")]
    public void Team_race_with_only_driver_changes_keeps_the_strategy_known()
    {
        var h = Fx.History(2700,
            Car(0, 25, S(10, 40, true), S(20, 40, true)),
            Car(1, 25, S(10, 36, true), S(20, 44, true)),
            Car(2, 25, S(10, 50, true)),
            Car(3, 25)) with { OwnEntryId = null };
        const double sigma4 = 4 * 1.4826;   // 5.9304
        AssertCheck(PitAnomaly.CheckDriverChangeStop(0, h.Entries[0].Visits[0], h.Entries), 40, sigma4, 3 * sigma4, 0, 5, false, true);
        AssertCheck(PitAnomaly.CheckDriverChangeStop(0, h.Entries[0].Visits[1], h.Entries), 40, sigma4, 3 * sigma4, 0, 5, false, true);
        AssertCheck(PitAnomaly.CheckDriverChangeStop(1, h.Entries[1].Visits[0], h.Entries), 40, sigma4, 3 * sigma4, -4, 5, false, true);
        AssertCheck(PitAnomaly.CheckDriverChangeStop(1, h.Entries[1].Visits[1], h.Entries), 40, sigma4, 3 * sigma4, 4, 5, false, true);
        AssertCheck(PitAnomaly.CheckDriverChangeStop(2, h.Entries[2].Visits[0], h.Entries), 40, sigma4, 3 * sigma4, 10, 5, false, true);

        var r = StrategyCalculator.Compute(h, Live(2700, (0, 25.5, 0), (1, 25.3, 20), (2, 25.1, 40), (3, 24.9, 60)), StrategySettings.Default, default);
        Assert.All(r.Verdicts.Values, v => Assert.False(v.IsAnomaly));   // the verdicts: every change ≥ 30 s is exempt
        foreach (int id in new[] { 0, 1 })
        {
            AssertRange(r.Entries[id]!.StintCapacity, 10, 10, 10);
            Assert.Equal(Strength.Strong, r.Entries[id]!.StintCapacity.Strength);
        }
        Assert.Equal(new[] { (10.0, StintEndKind.NormalStop) }, StintsOf(h, 2).Select(s => (s.Laps, s.End)));
        Assert.Equal(new[] { 10.0 }, StopsModel.Analyze(StintsOf(h, 2), true, 15.04).FullStints);
        Assert.True(r.Entries[2]!.StintCapacity.IsKnown);
        Assert.Equal(Strength.Medium, r.Entries[2]!.StintCapacity.Strength);
        for (int id = 0; id < 4; id++)
        {
            var e = r.Entries[id]!;
            Assert.True(e.StopsRemaining.IsKnown, $"entry {id}: stops unknown");
            Assert.True(e.ExpectedStopLoss.IsKnown, $"entry {id}: E[L] unknown");
            Assert.True(e.NetPosition.IsKnown, $"entry {id}: net position unknown");
        }
    }

    // ================================================================== (д) mixed race

    /// <summary>
    /// The mixed race of <see cref="FutureStopTypeTests.MixedRace"/> (A 20, 22, 45с; B 40с, 24; C 20, 20; D 50с, 46с; E
    /// none). Stops without a change keep their 07 §4.4 verdict (none is anomalous). Stops with a change against the
    /// changes of the class, each one included (DL-070 option A; each has 3 others): 45, 40, 50, 46 → sorted 40, 45, 46,
    /// 50, S̃ (45 + 46)/2 = 45.5, |dev| 0.5, 5.5, 4.5, 0.5 → sorted 0.5, 0.5, 4.5, 5.5, MAD (0.5 + 4.5)/2 = 2.5,
    /// σ̂ 3.7065, threshold max(5, 11.1195) = 11.1195: A 45 −0.5, B 40 −5.5, D 50 +4.5, D 46 +0.5 — all confirmed. The
    /// samples never mix: the 5 stops without a change are not in this base.
    /// <para>B: stints 8 and 8, both ended at a normal stop — full [8, 8], strong (07 §9: ≥ 2 full stints, spread 0); D: full
    /// [8, 8], strong. E[S | type] and its origin (07 §4.3, DL-069): A class «with» n 4, S̃ 45.5, σ̂ 3.7065 — the range
    /// of E[L] is the class spread 52.7 ± 3.7065, not narrowed by A's own 45; B class «without» n 5, 20, 0; C own n 2, 20,
    /// 0; D own «with» n 2, 48, 2.9652; E class «without» n 5. Strength: A, B, E strong (n ≥ 3, 9 class visits); C, D at
    /// most medium (n 2).</para>
    /// </summary>
    [Fact]
    [Trait("Test", "MATH-02-f4")]
    public void Mixed_race_checks_driver_changes_against_driver_changes_and_keeps_the_origin_of_E_S()
    {
        var h = FutureStopTypeTests.MixedRace();
        AssertCheck(PitAnomaly.CheckDriverChangeStop(0, h.Entries[0].Visits[2], h.Entries), 45.5, Sigma25, 3 * Sigma25, -0.5, 4, false, true);
        AssertCheck(PitAnomaly.CheckDriverChangeStop(1, h.Entries[1].Visits[0], h.Entries), 45.5, Sigma25, 3 * Sigma25, -5.5, 4, false, true);
        AssertCheck(PitAnomaly.CheckDriverChangeStop(3, h.Entries[3].Visits[0], h.Entries), 45.5, Sigma25, 3 * Sigma25, 4.5, 4, false, true);
        AssertCheck(PitAnomaly.CheckDriverChangeStop(3, h.Entries[3].Visits[1], h.Entries), 45.5, Sigma25, 3 * Sigma25, 0.5, 4, false, true);

        Assert.Equal(new[] { (8.0, StintEndKind.NormalStop), (8.0, StintEndKind.NormalStop) }, StintsOf(h, 1).Select(s => (s.Laps, s.End)));
        Assert.Equal(new[] { StintEndKind.NormalStop, StintEndKind.NormalStop }, StintsOf(h, 3).Select(s => s.End));
        Assert.Equal(new[] { StintEndKind.NormalStop, StintEndKind.NormalStop, StintEndKind.NormalStop }, StintsOf(h, 0).Select(s => s.End));

        var r = StrategyCalculator.Compute(h, Live(3200, (0, 30.5, 0), (1, 30.4, 10), (2, 30.3, 20), (3, 30.2, 30), (4, 30.1, 40)), StrategySettings.Default, default);
        Assert.All(r.Verdicts.Values, v => Assert.False(v.IsAnomaly));
        Assert.Equal(Strength.Strong, r.Entries[1]!.StintCapacity.Strength);   // full [8, 8]; its value grows with the age 14.34 (П8)
        Assert.Equal(Strength.Strong, r.Entries[3]!.StintCapacity.Strength);   // its value grows with the age 14.14 (П8)

        var x = r.ExpectedStationary;
        Assert.Equal((true, ExpectedStationarySource.Class, 4), (x[0].DriverChange, x[0].Source, x[0].StopsOfType));
        Assert.Equal(45.5, x[0].Median, 9);
        Assert.Equal(Sigma25, x[0].Sigma, 9);
        Assert.Equal((false, ExpectedStationarySource.Class, 5), (x[1].DriverChange, x[1].Source, x[1].StopsOfType));
        Assert.Equal((false, ExpectedStationarySource.Own, 2), (x[2].DriverChange, x[2].Source, x[2].StopsOfType));
        Assert.Equal((true, ExpectedStationarySource.Own, 2), (x[3].DriverChange, x[3].Source, x[3].StopsOfType));
        Assert.Equal(48.0, x[3].Median, 9);
        Assert.Equal(Sigma2, x[3].Sigma, 9);
        Assert.Equal((false, ExpectedStationarySource.Class, 5), (x[4].DriverChange, x[4].Source, x[4].StopsOfType));

        // The class median keeps the spread between cars: A's own 45 does not narrow it
        AssertRange(r.Entries[0]!.ExpectedStopLoss, 52.7 - Sigma25, 52.7, 52.7 + Sigma25);
        Assert.Equal(45.0, r.Entries[0]!.TypicalStationary.Value, 9);
        var strength = new[] { Strength.Strong, Strength.Strong, Strength.Medium, Strength.Medium, Strength.Strong };
        for (int id = 0; id < 5; id++)
        {
            Assert.Equal(strength[id], r.Entries[id]!.ExpectedStopLoss.Strength);
            Assert.True(r.Entries[id]!.NetPosition.IsKnown, $"entry {id}: net position unknown");
        }
    }

    // ================================================================== (е) the strength of E[L_stop] by n_тип

    [Fact]
    [Trait("Test", "MATH-02-f4")]
    public void The_cap_by_the_stops_of_the_type_is_none_weak_medium_strong()
    {
        Assert.Equal(Strength.None, StrategyCalculator.TypeSampleLimit(0));
        Assert.Equal(Strength.Weak, StrategyCalculator.TypeSampleLimit(1));
        Assert.Equal(Strength.Medium, StrategyCalculator.TypeSampleLimit(2));
        Assert.Equal(Strength.Strong, StrategyCalculator.TypeSampleLimit(3));
        Assert.Equal(Strength.Strong, StrategyCalculator.TypeSampleLimit(10));
    }

    /// <summary>
    /// One class, 30 laps done, stops (lap: S, «с» = with a driver change):
    /// P 8: 20, 16: 20, 24: 45с; Q 8: 20, 16: 21, 24: 19; R 8: 20, 16: 22; T 8: 21, 16: 19, 24: 20; U none; then
    /// <paramref name="extra"/> more cars with one change each (8: 44с, then 8: 46с). Stops without a change: 10 —
    /// sorted 19, 19, 20, 20, 20, 20, 20, 21, 21, 22, S̃ 20, |dev| sorted 0, 0, 0, 0, 0, 1, 1, 1, 1, 2 → MAD 0.5,
    /// σ̂ 0.7413. Class visits with a known OH: 11 + extra (≥ 3, strong by 07 §9). No verdict is anomalous.
    /// </summary>
    private static RaceHistoryState StrengthRace(int extra = 0, bool cautionChange = false)
    {
        var cars = new List<EntryHistory>
        {
            Car(0, 30, S(8, 20, false), S(16, 20, false), S(24, 45, true, cautionChange)),
            Car(1, 30, S(8, 20, false), S(16, 21, false), S(24, 19, false)),
            Car(2, 30, S(8, 20, false), S(16, 22, false)),
            Car(3, 30, S(8, 21, false), S(16, 19, false), S(24, 20, false)),
            Car(4, 30),
        };
        if (extra >= 1) cars.Add(Car(5, 30, S(8, 44, true)));
        if (extra >= 2) cars.Add(Car(6, 30, S(8, 46, true)));
        return Fx.History(3200, cars.ToArray()) with { OwnEntryId = null };
    }

    private static StrategyComputation Pass(RaceHistoryState h) => StrategyCalculator.Compute(h,
        Live(3200, h.Entries.Select(e => (e.EntryId, 30.5 - 0.1 * e.EntryId, 10.0 * e.EntryId)).ToArray()), StrategySettings.Default, default);

    /// <summary>
    /// The strength of E[L_stop] follows n_тип (DL-069), never the stops of the other type:
    /// <list type="bullet">
    /// <item>P, future type «with» (its last stop): own [45] (&lt; 2) → the class stops with a change [45], n 1 → at most
    /// weak although the class has 10 stops without a change and 11 visits: E[L] 52.2 [52.2..52.2] weak;</item>
    /// <item>Q, own «without» [20, 21, 19] → S̃ 20, |dev| 0, 1, 1 → MAD 1, σ̂ 1.4826, n 3 → strong: E[L] 27.2 ± 1.4826;</item>
    /// <item>R, own [20, 22] → S̃ 21, MAD 1, σ̂ 1.4826, n 2 (with 10 in the class) → at most medium: E[L] 28.2 ± 1.4826;</item>
    /// <item>T, own [21, 19, 20] → S̃ 20, σ̂ 1.4826, n 3 → strong: E[L] 27.2 ± 1.4826;</item>
    /// <item>U, no stop: class 1 with : 10 without → «without», class n 10 → strong: E[L] 27.2 ± 0.7413.</item>
    /// </list>
    /// A second change in the class (44с): P and the new car — class [45, 44] → S̃ 44.5, |dev| 0.5, 0.5 → MAD 0.5,
    /// σ̂ 0.7413, n 2 → medium: E[L] 51.7 ± 0.7413. A third (46с): [45, 44, 46] → S̃ 45, |dev| 0, 1, 1 → MAD 1,
    /// σ̂ 1.4826, n 3 → strong: E[L] 52.2 ± 1.4826. P's change under caution: its type stays «with», no green stop of the
    /// type → n 0, E[S] and E[L] unknown (not borrowed from the 10 stops without a change).
    /// </summary>
    [Fact]
    [Trait("Test", "MATH-02-f4")]
    public void The_strength_of_E_L_stop_follows_the_stops_of_the_type_and_never_the_other_type()
    {
        var r = Pass(StrengthRace());
        Assert.All(r.Verdicts.Values, v => Assert.False(v.IsAnomaly));
        RangeCell L(StrategyComputation c, int id) => c.Entries[id]!.ExpectedStopLoss;

        AssertRange(L(r, 0), 52.2, 52.2, 52.2);
        Assert.Equal(Strength.Weak, L(r, 0).Strength);
        Assert.Equal((true, ExpectedStationarySource.Class, 1), (r.ExpectedStationary[0].DriverChange, r.ExpectedStationary[0].Source, r.ExpectedStationary[0].StopsOfType));
        AssertRange(L(r, 1), 27.2 - Sigma1, 27.2, 27.2 + Sigma1);
        Assert.Equal(Strength.Strong, L(r, 1).Strength);
        AssertRange(L(r, 2), 28.2 - Sigma1, 28.2, 28.2 + Sigma1);
        Assert.Equal(Strength.Medium, L(r, 2).Strength);
        Assert.Equal((ExpectedStationarySource.Own, 2), (r.ExpectedStationary[2].Source, r.ExpectedStationary[2].StopsOfType));
        AssertRange(L(r, 3), 27.2 - Sigma1, 27.2, 27.2 + Sigma1);
        Assert.Equal(Strength.Strong, L(r, 3).Strength);
        AssertRange(L(r, 4), 27.2 - Sigma05, 27.2, 27.2 + Sigma05);
        Assert.Equal(Strength.Strong, L(r, 4).Strength);
        Assert.Equal((false, ExpectedStationarySource.Class, 10), (r.ExpectedStationary[4].DriverChange, r.ExpectedStationary[4].Source, r.ExpectedStationary[4].StopsOfType));

        var two = Pass(StrengthRace(extra: 1));
        foreach (int id in new[] { 0, 5 })
        {
            AssertRange(L(two, id), 51.7 - Sigma05, 51.7, 51.7 + Sigma05);
            Assert.Equal(Strength.Medium, L(two, id).Strength);
            Assert.Equal(2, two.ExpectedStationary[id].StopsOfType);
        }
        Assert.Equal(Strength.Strong, L(two, 4).Strength);

        var three = Pass(StrengthRace(extra: 2));
        foreach (int id in new[] { 0, 5, 6 })
        {
            AssertRange(L(three, id), 52.2 - Sigma1, 52.2, 52.2 + Sigma1);
            Assert.Equal(Strength.Strong, L(three, id).Strength);
            Assert.Equal(3, three.ExpectedStationary[id].StopsOfType);
        }

        var none = Pass(StrengthRace(cautionChange: true));
        Assert.False(L(none, 0).IsKnown);
        Assert.Equal((true, ExpectedStationarySource.Unknown, 0), (none.ExpectedStationary[0].DriverChange, none.ExpectedStationary[0].Source, none.ExpectedStationary[0].StopsOfType));
        Assert.Equal(Strength.Strong, L(none, 1).Strength);
    }

    // ================================================================== edge cases of the П6 check (review of MATH-02-f4)

    private static PitVisit V(int number, double s, bool swap, VisitEnd end = VisitEnd.Completed, bool caution = false) => new()
    {
        VisitNumber = number, Kind = VisitKind.Stop, End = end, StationarySeconds = s, UnderCaution = caution,
        DriverBefore = 0, DriverAfter = swap ? 1 : 0,
    };

    /// <summary>
    /// Readings of 07 П6 (DL-069, DL-070) that the rule text does not spell out, pinned so that a change is visible:
    /// <list type="bullet">
    /// <item>A completed stop with a driver change and an unknown S cannot be compared: not confirmed (no base is
    /// built, BaseCount 0), so for the stint rules it is a stop of unknown purpose (П7) — as "no base" in П6.</item>
    /// <item>An open visit with a driver change (the car still in the box, П1) is not a completed Stop: it keeps the 07 §4.4
    /// path (<see cref="PitAnomaly.AnomalyTest"/>) — with no verdict it is not anomalous, as before DL-069.</item>
    /// <item>A driver change under caution is still checked, against green bases only, and never enters a base. Class:
    /// A 35с under caution; B 60с, C 61с, D 59с green. A 35 against 59, 60, 61 → S̃ 60, |dev| 1, 0, 1 → MAD 1, σ̂ 1.4826,
    /// threshold max(5, 4.4478) = 5, −25 — not confirmed (3 in the base). B 60 against 60, 61, 59 (itself included,
    /// DL-070; A's caution stop left out) → S̃ 60, |dev| 0, 1, 1 → MAD 1, threshold 5, 0 — confirmed (3 in the base).
    /// The same A stop at 60 s: 0 — confirmed.</item>
    /// <item>A green change whose only other change is under caution has no other comparable change: the base is the
    /// class stops without a change (DL-070). B 60с green, A 35с under caution, E 58 and 62 without a change → base
    /// [58, 62], S̃ 60, |dev| 2, 2 → MAD 2, σ̂ 2.9652, threshold max(5, 8.8956) = 8.8956, B 0 — confirmed; without the
    /// stops of E — no base, not confirmed.</item>
    /// </list>
    /// </summary>
    [Fact]
    [Trait("Test", "MATH-02-f4")]
    public void A_change_with_unknown_S_is_not_confirmed_an_open_visit_keeps_its_verdict_and_caution_stops_stay_out_of_the_bases()
    {
        var b = Fx.Entry(1) with { Visits = ImmutableList.Create(V(1, 60, true)) };
        var c = Fx.Entry(2) with { Visits = ImmutableList.Create(V(1, 61, true)) };
        var d = Fx.Entry(3) with { Visits = ImmutableList.Create(V(1, 59, true)) };
        var noVerdicts = Array.Empty<StationaryVerdict>();

        // unknown S: not confirmed, no base built, anomalous for the stint rules
        var unknownS = V(1, double.NaN, true);
        var a1 = Fx.Entry(0) with { Visits = ImmutableList.Create(unknownS) };
        var cls1 = new[] { a1, b, c, d };
        var check = PitAnomaly.CheckDriverChangeStop(0, unknownS, cls1);
        Assert.False(check.Confirmed);
        Assert.Equal(0, check.BaseCount);
        Assert.True(double.IsNaN(check.Reference));
        Assert.True(PitAnomaly.StintAnomalyTest(a1, noVerdicts, cls1)(unknownS));

        // open visit with a driver change: the 07 §4.4 path — no verdict, not anomalous (the П6 check would say "not confirmed")
        var open = V(1, double.NaN, true, VisitEnd.Open);
        var a2 = Fx.Entry(0) with { Visits = ImmutableList.Create(open) };
        var cls2 = new[] { a2, b, c, d };
        Assert.False(PitAnomaly.StintAnomalyTest(a2, noVerdicts, cls2)(open));
        Assert.False(PitAnomaly.CheckDriverChangeStop(0, open, cls2).Confirmed);

        // a change under caution: checked against the green changes, never a base for the others
        var caution35 = V(1, 35, true, caution: true);
        var a3 = Fx.Entry(0) with { Visits = ImmutableList.Create(caution35) };
        var cls3 = new[] { a3, b, c, d };
        AssertCheck(PitAnomaly.CheckDriverChangeStop(0, caution35, cls3), 60, Sigma1, 5, -25, 3, withoutChange: false, confirmed: false);
        Assert.True(PitAnomaly.StintAnomalyTest(a3, noVerdicts, cls3)(caution35));
        AssertCheck(PitAnomaly.CheckDriverChangeStop(1, b.Visits[0], cls3), 60, Sigma1, 5, 0, 3, withoutChange: false, confirmed: true);
        var caution60 = V(1, 60, true, caution: true);
        var a4 = Fx.Entry(0) with { Visits = ImmutableList.Create(caution60) };
        AssertCheck(PitAnomaly.CheckDriverChangeStop(0, caution60, new[] { a4, b, c, d }), 60, Sigma1, 5, 0, 3, withoutChange: false, confirmed: true);

        // the only other change is under caution: no other comparable change — the base without a change, or none
        var e = Fx.Entry(4) with { Visits = ImmutableList.Create(V(1, 58, false), V(2, 62, false)) };
        AssertCheck(PitAnomaly.CheckDriverChangeStop(1, b.Visits[0], new[] { a3, b, e }), 60, Sigma2, 3 * Sigma2, 0, 2, withoutChange: true, confirmed: true);
        var alone = PitAnomaly.CheckDriverChangeStop(1, b.Visits[0], new[] { a3, b });
        Assert.False(alone.Confirmed);
        Assert.Equal(0, alone.BaseCount);
        Assert.True(alone.BaseWithoutDriverChange);
    }
}

/// <summary>
/// MATH-02-f3 (decision of the user DL-067, 07 §4.3) through the whole pipeline: simulator → telemetry → history →
/// strategy (<see cref="RaceControlRig"/>). Two synthetic team races built here from the public simulator fields (the
/// simulator code is only used): one where every stop is a driver change, one with stops of both types.
/// <para>Oracles (12 §3): (б) analytics of the constant-pace scenario, as SC-01 (results/qa04-findings.md §4.1): one
/// class at 100 s/lap, a flat profile, the pit lane across the line at 1/1.6 of the speed — 12.0 s of normal pass,
/// 19.2 s + S on pit road, so OH = 7.2 s and X = 0 for every visit, and E[L_stop] = 7.2 + E[S | type] with the range
/// E[S] ± σ̂; (д) the scenario parameters (stop laps, stop lengths, which stops carry a swap); (в) the relation between
/// the race with the swaps and the identical race without them. Medians and σ̂ = 1.4826·MAD are hand arithmetic checked
/// by an independent script, never read back from the code under test. The tolerance 0.05 s covers the 60 Hz tick of
/// the measured S (qa04-findings §4.5). All identities are synthetic ("Sim Driver"/"Sim Team").</para>
/// </summary>
[Trait("Category", "Scenario")]
public class FutureStopTypeScenarioTests(ITestOutputHelper output)
{
    private const double Tol = 0.05;

    /// <summary>Stop lap → (S, with a driver change) per car index.</summary>
    private static RaceSimulator Race(int seed, int laps, Dictionary<int, (int Lap, float S, bool Swap)[]> stops)
    {
        var cls = new SimClass { Id = 11, ShortName = "LMP", ColorHex = "0x33ceff", EstLap = EnduranceScenarios.AnalyticLapSeconds, Shape = 0f };
        var sim = new RaceSimulator
        {
            Seed = seed,
            TrackName = "Simulated Analytic Circuit",
            LapTimeNoise = 0,
            PreRaceSeconds = 0,
            TankLiters = 120f,
            PlayerStartFuel = 110f,
            RefuelTo = 110f,
            PlayerBurnPerLap = 1.0f,
            TeamRacing = true,
        };
        foreach (var (idx, list) in stops.OrderBy(p => p.Key))
        {
            var car = new SimCar
            {
                Idx = idx,
                Name = EnduranceScenarios.DriverName(idx, 0),
                UserId = EnduranceScenarios.DriverUserId(idx, 0),
                Number = idx.ToString(CultureInfo.InvariantCulture),
                CarScreenName = "Sim Prototype",
                Class = cls,
                Pace = 1f,
                IRating = 2000 + idx,
                Team = new SimTeam { TeamId = EnduranceScenarios.TeamId(idx), Name = EnduranceScenarios.TeamName(idx) },
            };
            int driver = 0;
            foreach (var (lap, s, swap) in list)
            {
                car.PitOnLaps.Add(lap);
                car.PitStopSecondsOnLap[lap] = s;
                if (!swap) continue;
                driver = (driver + 1) % 3;
                sim.DriverSwaps.Add(new SimDriverSwap
                {
                    CarIdx = idx, OnLap = lap, NewName = EnduranceScenarios.DriverName(idx, driver), NewUserId = EnduranceScenarios.DriverUserId(idx, driver),
                });
            }
            sim.Cars.Add(car);
        }
        sim.PlayerIdx = 1;
        sim.Sessions.Add(new SimSession { Type = "Race", Laps = laps });
        return sim;
    }

    /// <summary>Runs to the first frame where car 1 has completed <paramref name="lap"/> laps, one frame more, then a strategy pass.</summary>
    private (RaceControlRig Rig, StrategySnapshot Strategy) RunTo(Func<RaceSimulator> scenario, int lap)
    {
        var sw = Stopwatch.StartNew();
        var rig = RaceControlRig.For(scenario);
        rig.RunUntil(t => t.Sim!.Cars.First(c => c.Idx == 1).LapCompleted >= lap);
        long n = rig.Frames;
        rig.RunUntil(t => t.Frame > n);
        var s = rig.ComputeStrategyNow();
        Assert.NotNull(s);
        Assert.Empty(rig.Faults);
        Assert.Equal(0, rig.History.Diagnostics.Faults);
        Assert.Equal(0, rig.Strategy.ComputationsFailed);
        output.WriteLine($"wall {sw.Elapsed.TotalSeconds:0.0} s, {rig.Frames} frames, scenario time {rig.Simulator?.Time:0.0} s");
        return (rig, s!);
    }

    private static EntryHistory Entry(RaceHistoryState h, int carIdx) => h.Entries[h.EntryIdByCarIdx[carIdx]];

    private void Print(RaceHistoryState h, StrategySnapshot s, IEnumerable<int> cars)
    {
        foreach (int car in cars)
        {
            var e = Entry(h, car);
            var es = s.EntryAt(e.EntryId)!;
            string visits = string.Join(", ", e.Visits.Select(v =>
                $"{v.EntryLap}:{v.StationarySeconds:0.000}{(PitAnomaly.HasDriverChange(v) ? " swap" : "")}"));
            output.WriteLine($"car {car}: visits [{visits}], E[L] {Cell(es.ExpectedStopLoss)}, typical S {(es.TypicalStationary.IsKnown ? es.TypicalStationary.Value.ToString("0.000", CultureInfo.InvariantCulture) : "?")}, " +
                $"stops {Cell(es.StopsRemaining)}, capacity {Cell(es.StintCapacity)}, net {Cell(es.NetPosition)}");
        }
    }

    private static string Cell(RangeCell c) => c.IsKnown
        ? string.Create(CultureInfo.InvariantCulture, $"{c.Lo:0.000}/{c.Mid:0.000}/{c.Hi:0.000} {c.Strength}")
        : "?";

    private static void AssertLoss(RangeCell cell, double lo, double mid, double hi, string what)
    {
        Assert.True(cell.IsKnown, $"{what}: E[L_stop] unknown");
        Assert.InRange(cell.Lo, lo - Tol, lo + Tol);
        Assert.InRange(cell.Mid, mid - Tol, mid + Tol);
        Assert.InRange(cell.Hi, hi - Tol, hi + Tol);
    }

    // ================================================================== every stop a driver change

    /// <summary>
    /// Team race of 40 laps, 4 cars at 100 s/lap, every stop a driver change (swap): car 1 laps 8 and 16 (40 s each),
    /// car 2 laps 8 (36 s) and 16 (44 s), car 3 lap 10 (50 s), car 4 lap 30 (40 s, after the observation).
    /// <paramref name="swaps"/> = false: the same stops, no swap (the twin).
    /// </summary>
    private static RaceSimulator AllSwaps(bool swaps) => Race(seed: 6301, laps: 40, new()
    {
        [1] = new[] { (8, 40f, swaps), (16, 40f, swaps) },
        [2] = new[] { (8, 36f, swaps), (16, 44f, swaps) },
        [3] = new[] { (10, 50f, swaps) },
        [4] = new[] { (30, 40f, swaps) },
    });

    /// <summary>
    /// At car 1's lap 21 every stop so far is a driver change: class stops with a change 40, 40, 36, 44, 50 → S̃ 40,
    /// |dev| 0, 0, 4, 4, 10 → MAD 4, σ̂ 5.9304. All ≥ 30 s: none is an anomaly (07 §12).
    /// <list type="bullet">
    /// <item>car 1: type «with», own [40, 40] → 40 ± 0: E[L] 47.2 [47.2..47.2];</item>
    /// <item>car 2: own [36, 44] → 40, MAD 4, σ̂ 5.9304: E[L] 47.2 [41.2696..53.1304];</item>
    /// <item>car 3: own [50] (&lt; 2) → class 40 ± 5.9304: E[L] 47.2 [41.2696..53.1304], typical S shown 50;</item>
    /// <item>car 4: no stop; class 5 with : 0 without → «with» → class: E[L] 47.2 [41.2696..53.1304], typical S unknown.</item>
    /// </list>
    /// Before DL-067 E[S] only took stops without a change: E[L] and the net position were "?" for the whole class
    /// (QA-11-f3, SC-25: 0 of 6). Now the net position is known for every car.
    /// </summary>
    [Fact]
    [Trait("Test", "MATH-02-f3")]
    public void Team_race_where_every_stop_is_a_driver_change_has_the_expected_stop_and_the_net_position()
    {
        var (rig, s) = RunTo(() => AllSwaps(swaps: true), lap: 21);
        using (rig)
        {
            var h = rig.History.Current;
            Print(h, s, new[] { 1, 2, 3, 4 });
            // (д) the visits of the scenario, every one with a driver change, none open
            Assert.Equal(new[] { 8, 16 }, Entry(h, 1).Visits.Select(v => v.EntryLap));
            Assert.Equal(new[] { 8, 16 }, Entry(h, 2).Visits.Select(v => v.EntryLap));
            Assert.Equal(new[] { 10 }, Entry(h, 3).Visits.Select(v => v.EntryLap));
            Assert.Empty(Entry(h, 4).Visits);
            foreach (int car in new[] { 1, 2, 3 })
                Assert.All(Entry(h, car).Visits, v =>
                {
                    Assert.True(PitAnomaly.HasDriverChange(v), $"car {car}: visit {v.VisitNumber} without a driver change");
                    Assert.Equal(VisitEnd.Completed, v.End);
                });

            EntryStrategy E(int car) => s.EntryAt(Entry(h, car).EntryId)!;
            AssertLoss(E(1).ExpectedStopLoss, 47.2, 47.2, 47.2, "car 1");
            AssertLoss(E(2).ExpectedStopLoss, 41.2696, 47.2, 53.1304, "car 2");
            AssertLoss(E(3).ExpectedStopLoss, 41.2696, 47.2, 53.1304, "car 3");
            AssertLoss(E(4).ExpectedStopLoss, 41.2696, 47.2, 53.1304, "car 4");
            Assert.InRange(E(1).TypicalStationary.Value, 40 - Tol, 40 + Tol);
            Assert.InRange(E(2).TypicalStationary.Value, 40 - Tol, 40 + Tol);
            Assert.InRange(E(3).TypicalStationary.Value, 50 - Tol, 50 + Tol);
            Assert.False(E(4).TypicalStationary.IsKnown);

            // The net position is known for every car, a valid range in the class of 4
            for (int car = 1; car <= 4; car++)
            {
                var p = E(car).NetPosition;
                Assert.True(p.IsKnown, $"car {car}: net position unknown");
                Assert.True(1 <= p.Lo && p.Lo <= p.Mid && p.Mid <= p.Hi && p.Hi <= 4, $"car {car}: P{p.Lo}…P{p.Mid}…P{p.Hi}");
            }
        }
    }

    /// <summary>
    /// Relation (в): the same race, the same stops, once with a driver change at every stop and once without any. The
    /// stops are all within 17.8 s (3·σ̂ = 3·5.9304) of the class median 40, so without a change no stop is an anomaly
    /// either, and every entry's type is its own type in each race. Then a driver change by itself must change no
    /// strategy value: the fuel stints, the stint capacity, the stops, the window, E[L], the net position and the net
    /// gap are the same — the change neither drops a stop or a stint from the samples nor proves a full refuel, a tyre
    /// change or the end of a full fuel stint (DL-067).
    /// </summary>
    [Fact]
    [Trait("Test", "MATH-02-f3")]
    public void A_driver_change_at_every_stop_changes_no_strategy_value_against_the_same_race_without_them()
    {
        var (rigWith, sWith) = RunTo(() => AllSwaps(swaps: true), lap: 21);
        var (rigWithout, sWithout) = RunTo(() => AllSwaps(swaps: false), lap: 21);
        using (rigWith)
        using (rigWithout)
        {
            var hw = rigWith.History.Current;
            var ho = rigWithout.History.Current;
            Print(hw, sWith, new[] { 1, 2, 3, 4 });
            Print(ho, sWithout, new[] { 1, 2, 3, 4 });
            Assert.All(Entry(ho, 1).Visits.Concat(Entry(ho, 2).Visits).Concat(Entry(ho, 3).Visits), v => Assert.False(PitAnomaly.HasDriverChange(v)));
            for (int car = 1; car <= 4; car++)
            {
                // The fuel stints of the history are those between the stops in both races (05 §4.2): the swap neither
                // opens nor closes one.
                Assert.Equal(Entry(ho, car).Stints.Select(x => (x.StartVisit, x.EndVisit, x.Laps)), Entry(hw, car).Stints.Select(x => (x.StartVisit, x.EndVisit, x.Laps)));
                var a = sWith.EntryAt(Entry(hw, car).EntryId)!;
                var b = sWithout.EntryAt(Entry(ho, car).EntryId)!;
                Assert.True(a.NetPosition.IsKnown, $"car {car}: net position unknown with the swaps");
                Assert.Equal(b.StopsRemaining, a.StopsRemaining);
                Assert.Equal(b.PitWindowLaps, a.PitWindowLaps);
                Assert.Equal(b.StintCapacity, a.StintCapacity);
                Assert.Equal(b.ExpectedStopLoss, a.ExpectedStopLoss);
                Assert.Equal(b.NetPosition, a.NetPosition);
                Assert.Equal(b.NetGap, a.NetGap);
                Assert.Equal(b.TypicalStationary, a.TypicalStationary);
            }
        }
    }

    // ================================================================== stops of both types

    /// <summary>
    /// Team race of 40 laps, 5 cars at 100 s/lap, stops (lap: S, «с» = with a driver change): car 1 8: 20, 16: 22,
    /// 24: 45с; car 2 8: 40с, 16: 24; car 3 8: 20, 16: 20; car 4 8: 50с, 16: 46с; car 5 35: 20 (after the observation).
    /// </summary>
    private static RaceSimulator Mixed() => Race(seed: 6302, laps: 40, new()
    {
        [1] = new[] { (8, 20f, false), (16, 22f, false), (24, 45f, true) },
        [2] = new[] { (8, 40f, true), (16, 24f, false) },
        [3] = new[] { (8, 20f, false), (16, 20f, false) },
        [4] = new[] { (8, 50f, true), (16, 46f, true) },
        [5] = new[] { (35, 20f, false) },
    });

    /// <summary>
    /// At car 1's lap 27. Class stops with a change 45, 40, 50, 46 → S̃ 45.5, |dev| 0.5, 0.5, 4.5, 5.5 → MAD 2.5,
    /// σ̂ 3.7065; without 20, 22, 24, 20, 20 → S̃ 20, MAD 0, σ̂ 0. No anomaly (07 §4.4): stops with a change ≥ 30 s, the
    /// others within 5 s of 20.
    /// <list type="bullet">
    /// <item>car 1: last stop 45с → «with», own [45] → class 45.5 ± 3.7065: E[L] 52.7 [48.9935..56.4065], typical S 45;</item>
    /// <item>car 2: last stop 24 → «without», own [24] → class 20: E[L] 27.2, typical S 24;</item>
    /// <item>car 3: «without», own [20, 20]: E[L] 27.2, typical S 20;</item>
    /// <item>car 4: «with», own [50, 46] → 48 ± 2.9652: E[L] 55.2 [52.2348..58.1652], typical S 48;</item>
    /// <item>car 5: no stop; class 4 with : 5 without → «without» → class 20: E[L] 27.2, typical S unknown.</item>
    /// </list>
    /// The types never mix: one sample of all 9 stops would give S̃ 24, σ̂ 5.9304 and E[L] 31.2 for cars 1, 2, 5.
    /// </summary>
    [Fact]
    [Trait("Test", "MATH-02-f3")]
    public void Mixed_team_race_keeps_the_stops_with_and_without_a_driver_change_apart()
    {
        var (rig, s) = RunTo(Mixed, lap: 27);
        using (rig)
        {
            var h = rig.History.Current;
            Print(h, s, new[] { 1, 2, 3, 4, 5 });
            // (д) the visits and their types as in the scenario
            static bool[] Swaps(EntryHistory e) => e.Visits.Select(PitAnomaly.HasDriverChange).ToArray();
            Assert.Equal(new[] { false, false, true }, Swaps(Entry(h, 1)));
            Assert.Equal(new[] { true, false }, Swaps(Entry(h, 2)));
            Assert.Equal(new[] { false, false }, Swaps(Entry(h, 3)));
            Assert.Equal(new[] { true, true }, Swaps(Entry(h, 4)));
            Assert.Empty(Entry(h, 5).Visits);

            EntryStrategy E(int car) => s.EntryAt(Entry(h, car).EntryId)!;
            AssertLoss(E(1).ExpectedStopLoss, 48.9935, 52.7, 56.4065, "car 1");
            AssertLoss(E(2).ExpectedStopLoss, 27.2, 27.2, 27.2, "car 2");
            AssertLoss(E(3).ExpectedStopLoss, 27.2, 27.2, 27.2, "car 3");
            AssertLoss(E(4).ExpectedStopLoss, 52.2348, 55.2, 58.1652, "car 4");
            AssertLoss(E(5).ExpectedStopLoss, 27.2, 27.2, 27.2, "car 5");
            Assert.InRange(E(1).TypicalStationary.Value, 45 - Tol, 45 + Tol);
            Assert.InRange(E(2).TypicalStationary.Value, 24 - Tol, 24 + Tol);
            Assert.InRange(E(3).TypicalStationary.Value, 20 - Tol, 20 + Tol);
            Assert.InRange(E(4).TypicalStationary.Value, 48 - Tol, 48 + Tol);
            Assert.False(E(5).TypicalStationary.IsKnown);

            // No stop is called anomalous (a driver change of ≥ 30 s never is; the rest are within 5 s of 20)
            var pass = StrategyCalculator.Compute(h, rig.Service.LiveSample, StrategySettings.Default, CancellationToken.None);
            Assert.NotEmpty(pass.Verdicts);
            Assert.All(pass.Verdicts.Values, v => Assert.False(v.IsAnomaly, $"visit {v.VisitNumber}: {v.Stationary:0.000} s called anomalous"));

            // A stint closed by a driver change stays a fuel stint of the capacity: car 4 (only swap stops) and car 3 (no
            // swap) both have the stints start → lap 8 → lap 16 of 8 laps: the same class of the capacity, from their own
            // stints (07 §9: not "only class data", weak). Their values differ only by the age of the current stint (П8).
            Assert.True(E(4).StintCapacity.IsKnown);
            Assert.Equal(E(3).StintCapacity.Strength, E(4).StintCapacity.Strength);
            Assert.NotEqual(Strength.Weak, E(4).StintCapacity.Strength);

            for (int car = 1; car <= 5; car++)
            {
                var p = E(car).NetPosition;
                Assert.True(p.IsKnown, $"car {car}: net position unknown");
                Assert.True(1 <= p.Lo && p.Lo <= p.Mid && p.Mid <= p.Hi && p.Hi <= 5, $"car {car}: P{p.Lo}…P{p.Mid}…P{p.Hi}");
            }
        }
    }
}
