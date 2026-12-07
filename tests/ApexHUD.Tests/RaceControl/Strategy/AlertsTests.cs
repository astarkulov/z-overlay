using System.Collections.Immutable;
using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.RaceControl.Strategy;
using ApexHUD.Core.Telemetry;
using ApexHUD.Tests.RaceControl.Composition;

namespace ApexHUD.Tests.RaceControl.Strategy;

/// <summary>
/// MATH-02, T-MATH-13: the alerts of 04 §7.4 — each with its reason (kind and numbers) and a link to the event
/// (RelatedSeq), repeats suppressed, quiet mode. Synthetic histories only (Fx). Expected numbers are hand-set inputs
/// or the 07 §4.4 example (41.3 s against a usual 28.0 s).
/// </summary>
public class AlertsTests
{
    private static EntryStrategy Net(int id, double position) => new()
    {
        EntryId = id,
        NetPosition = RangeCell.Known(position, position, position, ValueOrigin.Estimated, Freshness.Fresh, Strength.Strong),
    };

    /// <summary>Own entry 0 (GT3) at net P3; 1 (GT3) at P4 — a strategic rival; 2 (GT3) at P8; 3 (LMP2) in the watchlist.</summary>
    private static (RaceHistoryState H, ImmutableArray<EntryStrategy?> Entries) Race(params EventLogEntry[] log)
    {
        var h = Fx.History(5000, Fx.Entry(0), Fx.Entry(1), Fx.Entry(2), Fx.Entry(3, Fx.OtherClass)) with
        {
            OwnEntryId = 0,
            Watchlist = ImmutableHashSet.Create(3),
            EventLog = log.ToImmutableList(),
            LastSeq = log.Length == 0 ? 0 : log.Max(e => e.Seq),
        };
        var entries = ImmutableArray.Create<EntryStrategy?>(Net(0, 3), Net(1, 4), Net(2, 8), Net(3, 1));
        return (h, entries);
    }

    private static EventLogEntry Ev(long seq, RaceEventKind kind, int entry, int visit, double time = 5000) =>
        new(seq, kind, time, entry, visit, Guid.Empty);

    [Fact]
    [Trait("Test", "T-MATH-13")]
    public void Rival_pit_entry_alerts_watchlist_and_strategic_rivals_with_a_link_to_the_event()
    {
        var (h, entries) = Race(
            Ev(10, RaceEventKind.PitEntered, 1, 2),
            Ev(11, RaceEventKind.PitEntered, 2, 5),     // 5 net positions away: not a strategic rival
            Ev(12, RaceEventKind.PitEntered, 3, 4),     // other class, but in the watchlist
            Ev(13, RaceEventKind.PitEntered, 0, 7));    // our own car
        var t = new AlertTracker();
        var alerts = t.Evaluate(new AlertContext { History = h, Entries = entries });
        Assert.Equal(2, alerts.Length);
        Assert.Equal((AlertKind.RivalPitEntry, 1, 10L), (alerts[0].Kind, alerts[0].EntryId, alerts[0].RelatedSeq));
        Assert.Equal((AlertKind.RivalPitEntry, 3, 12L), (alerts[1].Kind, alerts[1].EntryId, alerts[1].RelatedSeq));
        Assert.Equal(2, alerts[0].Value);   // visit number
    }

    [Fact]
    [Trait("Test", "T-MATH-13")]
    public void Repeats_are_suppressed_across_passes_and_after_a_replayed_event()
    {
        var (h, entries) = Race(Ev(10, RaceEventKind.PitEntered, 1, 2));
        var t = new AlertTracker();
        Assert.Single(t.Evaluate(new AlertContext { History = h, Entries = entries }));
        Assert.Single(t.Evaluate(new AlertContext { History = h, Entries = entries }));   // same history: nothing new

        // The same visit seen again under another Seq (a replayed or duplicated event): the key is (kind, entry, visit).
        var (h2, _) = Race(Ev(10, RaceEventKind.PitEntered, 1, 2), Ev(20, RaceEventKind.PitEntered, 1, 2));
        Assert.Single(t.Evaluate(new AlertContext { History = h2, Entries = entries }));
        // A new visit is a new alert.
        var (h3, _) = Race(Ev(10, RaceEventKind.PitEntered, 1, 2), Ev(20, RaceEventKind.PitEntered, 1, 2), Ev(30, RaceEventKind.PitEntered, 1, 3));
        Assert.Equal(2, t.Evaluate(new AlertContext { History = h3, Entries = entries }).Length);
    }

    [Fact]
    [Trait("Test", "T-MATH-13")]
    public void Stationary_longer_than_usual_gives_the_value_the_reference_and_the_visit_event()
    {
        // 07 §4.4 example: 41.3 s against a usual 28.0 s. Own stops 27.8, 28.0, 28.2: S̃ = 28.0, MAD = 0.2,
        // σ̂ = 0.2965, threshold max(3, 0.89) = 3; 13.3 > 3 → longer.
        var verdict = PitAnomaly.Evaluate(12, 41.3, false, PitAnomaly.Baseline([27.8, 28.0, 28.2]), StationaryBaseline.None);
        Assert.Equal(StationaryDeviation.Longer, verdict.Kind);
        var (h, entries) = Race(Ev(40, RaceEventKind.PitVisitCompleted, 1, 12), Ev(41, RaceEventKind.PitVisitCompleted, 3, 2));
        var t = new AlertTracker();
        var alerts = t.Evaluate(new AlertContext
        {
            History = h, Entries = entries,
            Verdict = (entry, visit) => entry == 1 && visit == 12 ? verdict : null,
        });
        var a = Assert.Single(alerts);
        Assert.Equal(AlertKind.StationaryLonger, a.Kind);
        Assert.Equal(AlertSeverity.Warning, a.Severity);
        Assert.Equal(1, a.EntryId);
        Assert.Equal(40L, a.RelatedSeq);
        Assert.Equal(41.3, a.Value, 9);
        Assert.Equal(28.0, a.Reference, 9);
    }

    [Fact]
    [Trait("Test", "T-MATH-13")]
    public void Stationary_shorter_than_usual_is_an_alert_too()
    {
        // 07 §13 П6: both directions. Class baseline 28.0 (σ̂ 0): threshold max(5, 0) = 5; 8.0 is 20 s shorter.
        var verdict = PitAnomaly.Evaluate(3, 8.0, false, StationaryBaseline.None, new StationaryBaseline(28.0, 0, 6));
        var (h, entries) = Race(Ev(40, RaceEventKind.PitVisitCompleted, 2, 3));
        var a = Assert.Single(new AlertTracker().Evaluate(new AlertContext
        {
            History = h, Entries = entries, Verdict = (_, _) => verdict,
        }));
        Assert.Equal(AlertKind.StationaryShorter, a.Kind);
        Assert.Equal(8.0, a.Value, 9);
    }

    [Fact]
    [Trait("Test", "T-MATH-13")]
    public void Data_conditions_are_raised_once_per_episode()
    {
        var (h, entries) = Race();
        var t = new AlertTracker();
        LiveRaceSample Live(Freshness f) => Fx.Live(5000) with { Freshness = f };
        AlertContext Ctx(Freshness f) => new() { History = h, Entries = entries, Live = Live(f) };

        Assert.Equal(AlertKind.DataStale, Assert.Single(t.Evaluate(Ctx(Freshness.Stale))).Kind);
        Assert.Single(t.Evaluate(Ctx(Freshness.Stale)));             // still stale: no repeat
        Assert.Single(t.Evaluate(Ctx(Freshness.Fresh)));             // cleared
        var again = t.Evaluate(Ctx(Freshness.Stale));                 // a new episode
        Assert.Equal(2, again.Length);
        Assert.NotEqual(again[0].DedupKey, again[1].DedupKey);
        var lost = t.Evaluate(Ctx(Freshness.Lost));
        Assert.Equal(AlertKind.DataLost, lost[^1].Kind);
        Assert.Equal(AlertSeverity.Critical, lost[^1].Severity);
    }

    [Fact]
    [Trait("Test", "T-MATH-13")]
    public void History_gap_overflow_stop_and_memory_only_have_their_alerts()
    {
        var (h, entries) = Race();
        h = h with
        {
            LastSeq = 31,
            Gaps =
            [
                new GapPeriod(GapReason.SourceStale, 4000, 4150, 0, 0, 0, 0, 30),
                new GapPeriod(GapReason.ChannelOverflow, 4500, 4501, 0, 0, 12, 0, 31),
            ],
            Runtime = HistoryRuntimeStatus.Initial with
            {
                Stopped = true, Recording = RecordingState.MemoryOnly, MemoryOnlyReason = MemoryOnlyReason.DiskFull,
            },
        };
        var alerts = new AlertTracker().Evaluate(new AlertContext { History = h, Entries = entries });
        var gap = Assert.Single(alerts, a => a.Kind == AlertKind.HistoryGap);
        Assert.Equal(30L, gap.RelatedSeq);
        Assert.Equal(150, gap.Value, 9);
        Assert.Equal(31L, Assert.Single(alerts, a => a.Kind == AlertKind.ChannelOverflow).RelatedSeq);
        Assert.Single(alerts, a => a.Kind == AlertKind.HistoryStopped);
        Assert.Single(alerts, a => a.Kind == AlertKind.RecordingMemoryOnly);
    }

    private static OwnFuelSample Fuel(int stops, double lapsLeft, double lapsOnFuel, double save = 0) => new()
    {
        Available = true, Confidence = FuelConfidence.Good, PitStopsRemaining = stops, TankLiters = 85, BurnPerLap = 3.1,
        RaceLapsRemaining = lapsLeft, LapsOnFuel = lapsOnFuel, SaveNeededPerLap = save,
    };

    [Fact]
    [Trait("Test", "T-MATH-13")]
    public void Own_pit_window_from_the_fuel_tracker_values()
    {
        // A full tank lasts 85 / 3.1 = 27.42 laps. One stop left: open when 27.42 ≥ laps left.
        Assert.Equal(OwnWindowState.NotYet, Alerts.OwnWindow(Fuel(1, 30, 10), 1.0));
        Assert.Equal(OwnWindowState.Open, Alerts.OwnWindow(Fuel(1, 27, 10), 1.0));
        Assert.Equal(OwnWindowState.Closing, Alerts.OwnWindow(Fuel(1, 27, 0.8), 1.0));
        Assert.Equal(OwnWindowState.Unknown, Alerts.OwnWindow(Fuel(0, 5, 10), 1.0));
        Assert.Equal(OwnWindowState.Unknown, Alerts.OwnWindow(Fuel(1, 27, 10) with { Available = false }, 1.0));
    }

    [Fact]
    [Trait("Test", "T-MATH-13")]
    public void Own_window_opens_closes_and_fuel_save_are_raised_once()
    {
        var (h, entries) = Race();
        var t = new AlertTracker();
        AlertContext Ctx(OwnFuelSample f) => new() { History = h, Entries = entries, Live = Fx.Live(5000) with { OwnFuel = f } };

        Assert.Empty(t.Evaluate(Ctx(Fuel(1, 30, 10))));
        var open = Assert.Single(t.Evaluate(Ctx(Fuel(1, 27, 10))));
        Assert.Equal(AlertKind.OwnPitWindowOpens, open.Kind);
        Assert.Single(t.Evaluate(Ctx(Fuel(1, 26, 9))));
        var closing = t.Evaluate(Ctx(Fuel(1, 26, 0.8)));
        Assert.Equal(AlertKind.OwnPitWindowCloses, closing[^1].Kind);
        Assert.Equal(0.8, closing[^1].Value, 9);
        // DL-044 (07 §5.1): FuelTracker's saving to the finish is not the target while a stop is left — without a planned
        // stop there is no alert. With K_next = 101 at P = 100.5 (D = 0.5), F_now = 0.8·3.1 = 2.48 l, m = 1:
        // s = 3.1 − 2.48 / 1.5 = 1.44667 l/lap.
        Assert.Equal(2, t.Evaluate(Ctx(Fuel(1, 26, 0.8, save: 0.12))).Length);
        AlertContext Planned(OwnFuelSample f) => Ctx(f) with { OwnPlannedStop = new(101, 101), OwnProgress = 100.5, FuelMarginLaps = 1 };
        var save = t.Evaluate(Planned(Fuel(1, 26, 0.8, save: 0.12) with { FuelLevelLiters = 2.48 }));
        Assert.Equal(AlertKind.FuelSaveNeeded, save[^1].Kind);
        Assert.Equal(1.44667, save[^1].Value, 5);
        Assert.Equal(101, save[^1].Reference, 9);
        Assert.Equal(3, t.Evaluate(Planned(Fuel(1, 26, 0.8, save: 0.12) with { FuelLevelLiters = 2.48 })).Length);
    }

    // ================================================================== fuel saving (07 §5.1, DL-044, E7b)

    /// <summary>E7b inputs: b = 3.10 l/lap, tank 85 l, the given fuel, stops left and laps to the finish.</summary>
    private static OwnFuelSample E7b(int stops, double lapsLeft, double fuel) => new()
    {
        Available = true, Confidence = FuelConfidence.Good, PitStopsRemaining = stops, TankLiters = 85, BurnPerLap = 3.10,
        FuelLevelLiters = fuel, RaceLapsRemaining = lapsLeft,
    };

    [Fact]
    [Trait("Test", "T-MATH-13")]
    public void E7b_saving_to_the_next_planned_stop()
    {
        // Not the last stint, D = 100 − 86 = 14, m = 1: s = 3.10 − 40/15 = 0.4333 l/lap — an alert.
        var s = Alerts.FuelSave(E7b(1, 40, 40.0), 86, new PlannedStop(100, 100), 1, false);
        Assert.Equal(FuelSaveTarget.PlannedStop, s.Target);
        Assert.Equal(0.4333, s.SavePerLap, 4);
        Assert.Equal(14, s.Distance, 9);
        Assert.Equal(100, s.StopLap);
        Assert.True(s.IsAlert);

        var (h, entries) = Race();
        var a = Assert.Single(new AlertTracker().Evaluate(new AlertContext
        {
            History = h, Entries = entries, Live = Fx.Live(5000) with { OwnFuel = E7b(1, 40, 40.0) },
            OwnPlannedStop = new(100, 100), OwnProgress = 86, FuelMarginLaps = 1,
        }));
        Assert.Equal((AlertKind.FuelSaveNeeded, AlertSeverity.Warning, 0), (a.Kind, a.Severity, a.EntryId));
        Assert.Equal(0.4333, a.Value, 4);
        Assert.Equal(100, a.Reference, 9);
        Assert.Equal("нужно ≈ 0.43 л/круг до планового пита на круге 100 (оценка)", Alerts.FuelSaveText(a));
    }

    [Fact]
    [Trait("Test", "T-MATH-13")]
    public void E7b_saving_to_the_finish_on_the_last_stint()
    {
        // Last stint, D = L_rem = 12, m = 1: s = 3.10 − 40/13 = 0.0231 — an alert; with 41.0 l: 3.10 − 41/13 = −0.0538 — none.
        var s = Alerts.FuelSave(E7b(0, 12, 40.0), double.NaN, PlannedStop.None, 1, false);
        Assert.Equal(FuelSaveTarget.Finish, s.Target);
        Assert.Equal(0.0231, s.SavePerLap, 4);
        Assert.Equal(12, s.Distance, 9);
        Assert.True(s.IsAlert);
        var enough = Alerts.FuelSave(E7b(0, 12, 41.0), double.NaN, PlannedStop.None, 1, false);
        Assert.Equal(-0.0538, enough.SavePerLap, 4);
        Assert.False(enough.IsAlert);

        var (h, entries) = Race();
        var t = new AlertTracker();
        AlertContext Ctx(double fuel) => new() { History = h, Entries = entries, Live = Fx.Live(5000) with { OwnFuel = E7b(0, 12, fuel) }, FuelMarginLaps = 1 };
        Assert.Empty(t.Evaluate(Ctx(41.0)));
        var a = Assert.Single(t.Evaluate(Ctx(40.0)));
        Assert.Equal(AlertKind.FuelSaveNeeded, a.Kind);
        Assert.Equal(0.0231, a.Value, 4);
        Assert.True(double.IsNaN(a.Reference));
        Assert.Equal("нужно ≈ 0.02 л/круг до финиша (оценка)", Alerts.FuelSaveText(a));
        Assert.Single(t.Evaluate(Ctx(40.0)));   // one alert per episode
    }

    [Fact]
    [Trait("Test", "T-MATH-13")]
    public void No_reliable_target_distance_gives_no_fuel_alert()
    {
        // Every case would need saving if D were taken anyway (40 l at 3.10 l/lap lasts 12.9 laps).
        // E7b: no planned stop while n_own ≥ 1.
        Assert.Equal(FuelSaveTarget.None, Alerts.FuelSave(E7b(1, 40, 40.0), 86, PlannedStop.None, 1, false).Target);
        Assert.Equal(FuelSaveTarget.None, Alerts.FuelSave(E7b(1, 40, 40.0), 86, new PlannedStop(0, 0), 1, false).Target);
        Assert.Equal(FuelSaveTarget.None, Alerts.FuelSave(E7b(1, 40, 40.0), double.NaN, new PlannedStop(100, 100), 1, false).Target);
        Assert.Equal(FuelSaveTarget.None, Alerts.FuelSave(E7b(1, 40, 40.0), 86, new PlannedStop(100, double.NaN), 1, false).Target);
        // D ≤ 0: the planned stop is now or behind.
        Assert.Equal(FuelSaveTarget.None, Alerts.FuelSave(E7b(1, 40, 40.0), 100, new PlannedStop(100, 100), 1, false).Target);
        Assert.Equal(FuelSaveTarget.None, Alerts.FuelSave(E7b(1, 40, 40.0), 100.4, new PlannedStop(100, 100), 1, false).Target);
        // Race end unknown (last stint and with a plan: FuelTracker's 0 stops without an end is not an answer).
        Assert.Equal(FuelSaveTarget.None, Alerts.FuelSave(E7b(0, double.NaN, 40.0), double.NaN, PlannedStop.None, 1, false).Target);
        Assert.Equal(FuelSaveTarget.None, Alerts.FuelSave(E7b(1, double.NaN, 40.0), 86, new PlannedStop(100, 100), 1, false).Target);
        Assert.Equal(FuelSaveTarget.None, Alerts.FuelSave(E7b(0, 0, 40.0), double.NaN, PlannedStop.None, 1, false).Target);
        // Fuel data not usable: not available (crew, spectator), no burn, no confidence, no tank, no fuel level, stops unknown.
        Assert.Equal(FuelSaveTarget.None, Alerts.FuelSave(E7b(0, 12, 40.0) with { Available = false }, double.NaN, PlannedStop.None, 1, false).Target);
        Assert.Equal(FuelSaveTarget.None, Alerts.FuelSave(E7b(0, 12, 40.0) with { BurnPerLap = double.NaN }, double.NaN, PlannedStop.None, 1, false).Target);
        Assert.Equal(FuelSaveTarget.None, Alerts.FuelSave(E7b(0, 12, 40.0) with { Confidence = FuelConfidence.None }, double.NaN, PlannedStop.None, 1, false).Target);
        Assert.Equal(FuelSaveTarget.None, Alerts.FuelSave(E7b(0, 12, 40.0) with { TankLiters = double.NaN }, double.NaN, PlannedStop.None, 1, false).Target);
        Assert.Equal(FuelSaveTarget.None, Alerts.FuelSave(E7b(0, 12, 40.0) with { FuelLevelLiters = double.NaN }, double.NaN, PlannedStop.None, 1, false).Target);
        Assert.Equal(FuelSaveTarget.None, Alerts.FuelSave(E7b(-1, 12, 40.0), double.NaN, PlannedStop.None, 1, false).Target);
        // Unknown reserve m; on pit road (the planned stop is being made, the fuel is changing).
        Assert.Equal(FuelSaveTarget.None, Alerts.FuelSave(E7b(0, 12, 40.0), double.NaN, PlannedStop.None, double.NaN, false).Target);
        Assert.Equal(FuelSaveTarget.None, Alerts.FuelSave(E7b(0, 12, 40.0), double.NaN, PlannedStop.None, 1, true).Target);
        Assert.Equal(FuelSaveTarget.None, Alerts.FuelSave(E7b(1, 40, 40.0), 86, new PlannedStop(100, 100), 1, true).Target);

        // The tracker: no plan, then the player's car on pit road — no alert at all.
        var (h, entries) = Race();
        var t = new AlertTracker();
        Assert.Empty(t.Evaluate(new AlertContext
        {
            History = h, Entries = entries, Live = Fx.Live(5000) with { OwnFuel = E7b(1, 40, 40.0) }, OwnProgress = 86, FuelMarginLaps = 1,
        }));
        var inPit = Fx.Live(5001, (Fx.SlotOf(0), Fx.Car(LivePitPhase.InStall, 3))) with { OwnFuel = E7b(0, 12, 40.0), PlayerCarIdx = Fx.SlotOf(0) };
        Assert.Empty(t.Evaluate(new AlertContext { History = h, Entries = entries, Live = inPit, FuelMarginLaps = 1 }));
    }

    [Fact]
    [Trait("Test", "T-MATH-13")]
    public void Fuel_alert_text_states_a_needed_estimate_and_no_promise()
    {
        foreach (var a in new[]
        {
            new StrategyAlert { Kind = AlertKind.FuelSaveNeeded, Value = 0.4333, Reference = 100 },
            new StrategyAlert { Kind = AlertKind.FuelSaveNeeded, Value = 0.0231 },
        })
        {
            string text = Alerts.FuelSaveText(a);
            Assert.StartsWith("нужно ≈ ", text);
            Assert.EndsWith("(оценка)", text);
            foreach (string promise in new[] { "гарант", "достиж", "хватит", "успеете" })
                Assert.DoesNotContain(promise, text, StringComparison.OrdinalIgnoreCase);
        }
    }

    // A synthetic 24-hour laps race: 864 laps of 100 s; the team runs stints of a fixed number of laps (crossings, the
    // in-lap crossing on pit road included, as StintReducer counts them) with a full tank of 85 l, which at 3.10 l/lap
    // lasts 27.42 laps; pit entry at .95, exit at .05 of a lap; m = 1. Every lap the alert sees the FuelTracker values
    // (n_own by the 07 §5.1 formula, F_now) and the planned stop of the stop model over the completed stints.
    private const int RaceLaps24h = 864;
    private const double Tank24h = 85, Burn24h = 3.10, Margin24h = 1;

    private static List<StrategyAlert> FuelAlertsOf24hRace(int stintLaps, Func<int, double> burnOfStint)
    {
        var (h, entries) = Race();
        var t = new AlertTracker();
        var stints = new List<CompletedStint>();
        var raised = new List<StrategyAlert>();
        var keys = new HashSet<ulong>();
        for (int j = 0; j * stintLaps < RaceLaps24h; j++)
        {
            double exit = j == 0 ? 0 : j * stintLaps + 0.05;
            double b = burnOfStint(j);
            for (int lap = j * stintLaps; lap < Math.Min((j + 1) * stintLaps, RaceLaps24h); lap++)
            {
                double p = lap + 0.5;
                double age = p - exit;
                double fuel = Tank24h - b * age;
                double left = RaceLaps24h - p;
                int n = Math.Max(0, (int)Math.Ceiling(((left + Margin24h) * b - fuel) / Tank24h));   // n_own, 07 §5.1
                var plan = StopsModel.ForRival(new RivalStopsInput
                {
                    Stints = stints.ToArray(), FirstStintStartKnown = true, CurrentStintLaps = age, Progress = p,
                    DistanceToFinish = left, MinLaneSeconds = 60,
                });
                var own = new OwnFuelSample
                {
                    Available = true, Confidence = FuelConfidence.Good, PitStopsRemaining = n, TankLiters = Tank24h,
                    BurnPerLap = b, FuelLevelLiters = fuel, LapsOnFuel = fuel / b, RaceLapsRemaining = left,
                };
                // Window alerts come and go every stint; the fuel alerts are collected per pass (Recent keeps the last 50).
                foreach (var a in t.Evaluate(new AlertContext
                {
                    History = h, Entries = entries, Live = Fx.Live(p * 100) with { OwnFuel = own },
                    OwnPlannedStop = PlannedStop.Of(plan, p), OwnProgress = p, FuelMarginLaps = Margin24h,
                }))
                    if (a.Kind == AlertKind.FuelSaveNeeded && keys.Add(a.DedupKey)) raised.Add(a);
            }
            stints.Add(new CompletedStint(stintLaps, StintEndKind.NormalStop));
        }
        return raised;
    }

    [Fact]
    [Trait("Test", "T-MATH-13")]
    public void A_24_hour_race_with_stops_ahead_and_normal_burn_has_no_fuel_alert()
    {
        // Invariant: the stint of 24 crossings from the exit 24j + 0.05 ends at the mark 24j + 24.05, D + m = 25 − a,
        // F_now = 85 − 3.10·a = 3.10·(27.42 − a) > 3.10·(25 − a) at every age a → s < 0. Last stint (n_own = 0):
        // F_now ≥ 3.10·(24.95 − a) = 77.345 − 3.10·a. FuelTracker's saving to the finish without the planned stops would
        // be positive almost all race (DL-043 a).
        Assert.Empty(FuelAlertsOf24hRace(24, _ => Burn24h));
    }

    [Fact]
    [Trait("Test", "T-MATH-13")]
    public void A_24_hour_race_whose_stints_leave_more_than_the_reserve_has_no_fuel_alert()
    {
        // MATH-02-f1 review: 26-lap stints leave 27.42 − 25.90 = 1.52 laps (> m = 1) at the pit entry. The stint ends at
        // the mark 26j + 26.05: D + m = 27 − a < 27.42 − a → s < 0 all race. Measured to the crossing
        // K_next = ceil(26j + 26.05) = 26j + 27 instead, D + m = 27.95 − a > 27.42 − a: s > 0 from lap 26.5 to the finish,
        // one alert that never ends although the team keeps its reserve.
        Assert.Empty(FuelAlertsOf24hRace(26, _ => Burn24h));
    }

    [Fact]
    [Trait("Test", "T-MATH-13")]
    public void A_24_hour_race_with_overburn_against_the_planned_stop_alerts_once_for_that_stint()
    {
        // Stint 20 (exit 480.05) burns 3.50 l/lap (the tank lasts 24.29 laps) against the planned stop at the mark 504.05,
        // K_next = 505: at P = 480.5 (a = 0.45) F_now = 85 − 3.50·0.45 = 83.425, D = 23.55,
        // s = 3.50 − 83.425/24.55 = 0.10183 l/lap. F_now/b = 24.29 − a < D + m = 25 − a to the end of the stint; after
        // the stop the burn is normal again and the episode ends.
        var alerts = FuelAlertsOf24hRace(24, j => j == 20 ? 3.50 : Burn24h);
        var a = Assert.Single(alerts);
        Assert.Equal(0.10183, a.Value, 5);
        Assert.Equal(505, a.Reference, 9);
        Assert.Equal(48050, a.SessionTime, 6);
        Assert.Equal("нужно ≈ 0.10 л/круг до планового пита на круге 505 (оценка)", Alerts.FuelSaveText(a));
    }

    [Fact]
    [Trait("Test", "T-MATH-13")]
    public void The_planned_stop_is_where_the_centre_stint_ends_not_the_crossing_after_it()
    {
        // Own stints 24 and 24, exit 48.05, P = 58.5 (a = 10.45), 100 laps to go: Ŝ_mid = 24, the stint ends at the mark
        // 48.05 + 24 = 72.05, K_next = ceil(72.05) = 73 (П11 и). With 46.5 l (15 laps at 3.10): measured to the mark
        // D = 13.55, s = 3.10 − 46.5/14.55 = −0.0959 — no alert; to the crossing it would be 3.10 − 46.5/15.5 = 0.1.
        var stints = new[] { new CompletedStint(24, StintEndKind.NormalStop), new CompletedStint(24, StintEndKind.NormalStop) };
        RivalStopsInput Input(double p, double age) => new()
        {
            Stints = stints, FirstStintStartKnown = true, CurrentStintLaps = age, Progress = p, DistanceToFinish = 100,
            MinLaneSeconds = 60,
        };
        var stop = PlannedStop.Of(StopsModel.ForRival(Input(58.5, 10.45)), 58.5);
        Assert.Equal(73, stop.Lap);
        Assert.Equal(72.05, stop.Mark, 9);
        var s = Alerts.FuelSave(E7b(2, 100, 46.5), 58.5, stop, 1, false);
        Assert.Equal(13.55, s.Distance, 9);
        Assert.Equal(-0.0959, s.SavePerLap, 4);
        Assert.False(s.IsAlert);

        // The stint is already longer than the median (a = 25 > 24, П8): the plan is the next crossing 74, the centre
        // stint ends now (Ŝ_mid' = 25 = a) — D = 0, no saving target.
        var over = PlannedStop.Of(StopsModel.ForRival(Input(73.05, 25)), 73.05);
        Assert.Equal(74, over.Lap);
        Assert.Equal(73.05, over.Mark, 9);
        Assert.Equal(FuelSaveTarget.None, Alerts.FuelSave(E7b(2, 100, 5.0), 73.05, over, 1, false).Target);

        // A plan from the stints of other cars of the same model (П5) is not ours.
        var sameModel = StopsModel.ForRival(new RivalStopsInput
        {
            FirstStintStartKnown = true, CurrentStintLaps = 10.45, Progress = 58.5, DistanceToFinish = 100, MinLaneSeconds = 60,
            SameModelFullStints = new[] { 24.0 },
        });
        Assert.Equal(StopsBasis.SameModel, sameModel.Basis);
        Assert.NotEmpty(sameModel.PlannedStopLaps);
        Assert.False(PlannedStop.Of(sameModel, 58.5).IsKnown);
    }

    [Fact]
    [Trait("Test", "T-MATH-13")]
    public void Net_position_change_names_old_and_new_and_does_not_flap()
    {
        var (h, entries) = Race();
        var t = new AlertTracker();
        AlertContext Ctx(double before, double after, double time, long seq) => new()
        {
            History = h with { LastSeq = seq }, Entries = entries.SetItem(0, Net(0, after)), PreviousOwn = Net(0, before),
            Live = Fx.Live(time), NetChangeRelatedSeq = 77,
        };
        var a = Assert.Single(t.Evaluate(Ctx(3, 2, 5000, 1)));
        Assert.Equal((AlertKind.NetPositionChanged, 2.0, 3.0, 77L), (a.Kind, a.Value, a.Reference, a.RelatedSeq));
        Assert.Single(t.Evaluate(Ctx(2, 3, 5004, 2)));    // a flip within 10 s: held back
        Assert.Single(t.Evaluate(Ctx(3, 2, 5008, 3)));    // back to the announced P2: nothing to say
        Assert.Single(t.Evaluate(Ctx(2, 2, 5030, 4)));    // no change, no alert
        // Unknown before is not a change.
        Assert.Null(Alerts.NetPositionChange(h, new EntryStrategy { EntryId = 0 }, Net(0, 2), 5000, 0));
    }

    [Fact]
    [Trait("Test", "T-MATH-13")]
    public void A_net_position_change_inside_the_anti_flap_interval_is_announced_later_not_dropped()
    {
        var (h, entries) = Race();
        var t = new AlertTracker();
        AlertContext Ctx(double before, double after, double time) => new()
        {
            History = h, Entries = entries.SetItem(0, Net(0, after)), PreviousOwn = Net(0, before), Live = Fx.Live(time),
        };
        Assert.Single(t.Evaluate(Ctx(3, 2, 5000)));                  // P3 → P2 announced at 5000
        Assert.Single(t.Evaluate(Ctx(2, 1, 5005)));                  // P2 → P1 at 5005: inside 10 s, held back
        Assert.Single(t.Evaluate(Ctx(1, 1, 5008)));                  // still P1, still inside 10 s
        var later = t.Evaluate(Ctx(1, 1, 5010));                     // 10 s after the last announcement, P1 holds
        Assert.Equal(2, later.Length);
        Assert.Equal((AlertKind.NetPositionChanged, 1.0, 2.0), (later[1].Kind, later[1].Value, later[1].Reference));
        Assert.Equal(5010, later[1].SessionTime, 9);
        Assert.Equal(2, t.Evaluate(Ctx(1, 1, 5030)).Length);         // announced once
        // An unknown position in between is not a change: P1 → ? → P1 says nothing, P1 → ? → P3 is announced.
        AlertContext Unknown(double time) => Ctx(1, 1, time) with { Entries = entries.SetItem(0, new EntryStrategy { EntryId = 0 }) };
        Assert.Equal(2, t.Evaluate(Unknown(5040)).Length);
        Assert.Equal(2, t.Evaluate(Ctx(1, 1, 5041)).Length);
        Assert.Equal(2, t.Evaluate(Unknown(5042)).Length);
        var third = t.Evaluate(Ctx(1, 3, 5043));
        Assert.Equal(3, third.Length);
        Assert.Equal((3.0, 1.0), (third[2].Value, third[2].Reference));
    }

    [Fact]
    [Trait("Test", "T-MATH-13")]
    public void Quiet_mode_hides_info_alerts_but_keeps_warnings()
    {
        var verdict = PitAnomaly.Evaluate(3, 8.0, false, StationaryBaseline.None, new StationaryBaseline(28.0, 0, 6));
        var (h, entries) = Race(Ev(10, RaceEventKind.PitEntered, 1, 3), Ev(11, RaceEventKind.PitVisitCompleted, 1, 3));
        var t = new AlertTracker(new AlertSettings { Quiet = true });
        var a = Assert.Single(t.Evaluate(new AlertContext { History = h, Entries = entries, Verdict = (_, _) => verdict }));
        Assert.Equal(AlertKind.StationaryShorter, a.Kind);
    }

    [Fact]
    [Trait("Test", "T-MATH-13")]
    public void Dedup_keys_are_deterministic_and_distinct()
    {
        Assert.Equal(Alerts.Key(AlertKind.RivalPitEntry, 1, 2, 0), Alerts.Key(AlertKind.RivalPitEntry, 1, 2, 0));
        Assert.NotEqual(Alerts.Key(AlertKind.RivalPitEntry, 1, 2, 0), Alerts.Key(AlertKind.RivalPitEntry, 2, 1, 0));
        Assert.NotEqual(Alerts.Key(AlertKind.RivalPitEntry, 1, 2, 0), Alerts.Key(AlertKind.StationaryLonger, 1, 2, 0));
    }
}
