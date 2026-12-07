using System.Collections.Immutable;
using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.RaceControl.Strategy;
using ApexHUD.Core.Telemetry;
using ApexHUD.Tests.RaceControl.Composition;
using ApexHUD.Tests.RaceControl.Scenarios;
using ApexHUD.Tests.RaceControl.Storage;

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
