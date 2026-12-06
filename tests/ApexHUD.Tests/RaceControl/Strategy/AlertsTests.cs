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
        var save = t.Evaluate(Ctx(Fuel(1, 26, 0.8, save: 0.12)));
        Assert.Equal(AlertKind.FuelSaveNeeded, save[^1].Kind);
        Assert.Equal(0.12, save[^1].Value, 9);
        Assert.Equal(3, t.Evaluate(Ctx(Fuel(1, 26, 0.8, save: 0.12))).Length);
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
