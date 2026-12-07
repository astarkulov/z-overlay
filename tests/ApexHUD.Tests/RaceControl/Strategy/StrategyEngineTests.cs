using System.Collections.Immutable;
using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.RaceControl.Strategy;
using ApexHUD.Core.Telemetry;
using ApexHUD.Tests.RaceControl.Composition;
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
    /// green Stops with Λ = 60, S = 30, R_sec = 15 (LL = 45, OH = 15) exiting at lap fraction 0.05.
    /// </summary>
    internal static class Calc
    {
        public const int A = 0, B = 1, C = 2, Q = 3;

        public static PitVisit Done(int number, int exitLap, double time) => new()
        {
            VisitNumber = number, Kind = VisitKind.Stop, End = VisitEnd.Completed,
            EntryTime = time, EntryLap = exitLap - 1, EntryLapPct = 0.95, StallStart = time + 20, StallEnd = time + 50,
            ExitTime = time + 60, ExitLap = exitLap, ExitLapPct = 0.05,
            LaneSeconds = 60, StationarySeconds = 30, ReferencePassSeconds = 15, LaneLossSeconds = 45,
        };

        public static EntryHistory Car(int id, int cls, int secondExitLap = 40, bool inPit = false)
        {
            var visits = ImmutableList.Create(Done(1, 20, 2000), Done(2, secondExitLap, 4000));
            var stints = ImmutableList.Create(
                new StintRecord { StintNumber = 1, StartVisit = 0, StartLap = 0, StartTime = 0, Laps = 20, EndVisit = 1, EndTime = 2000, EndLap = 19 },
                new StintRecord { StintNumber = 2, StartVisit = 1, StartLap = 20, StartTime = 2060, Laps = 22, EndVisit = 2, EndTime = 4000, EndLap = secondExitLap - 1 });
            if (inPit)
            {
                // Visit 3 open since 4980 at 49.90, stopped in the box; it closed stint 3 (19 laps).
                visits = visits.Add(new PitVisit
                {
                    VisitNumber = 3, Kind = VisitKind.Unknown, End = VisitEnd.Open,
                    EntryTime = 4980, EntryLap = 49, EntryLapPct = 0.90, StallStart = 4985,
                });
                stints = stints.Add(new StintRecord
                {
                    StintNumber = 3, StartVisit = 2, StartLap = secondExitLap, StartTime = 4060, Laps = 19, EndVisit = 3, EndTime = 4980, EndLap = 49,
                });
            }
            else
                stints = stints.Add(new StintRecord { StintNumber = 3, StartVisit = 2, StartLap = secondExitLap, StartTime = 4060 });
            return Fx.Entry(id, cls) with { Visits = visits, Stints = stints };
        }

        public static RaceHistoryState History(bool cInPit = false) => Fx.History(5000,
            Car(A, Fx.OwnClass), Car(B, Fx.OwnClass), cInPit ? Car(C, Fx.OwnClass, secondExitLap: 30, inPit: true) : Car(C, Fx.OwnClass),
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
