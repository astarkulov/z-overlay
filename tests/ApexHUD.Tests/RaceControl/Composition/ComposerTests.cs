using System.Collections.Immutable;
using System.Reflection;
using ApexHUD.Core.RaceControl.Composition;
using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.RaceControl.History.Reducers;
using ApexHUD.Tests.Compliance;
using ApexHUD.Tests.RaceControl.History;
using ApexHUD.Tests.RaceControl.Scenarios;

namespace ApexHUD.Tests.RaceControl.Composition;

/// <summary>
/// Hand-built history states and live samples for the INT-02 tests. Everything is synthetic: car numbers, team names
/// and ids are made up. Entry i sits in CarIdx <see cref="SlotOf"/>(i) unless a test says otherwise.
/// </summary>
internal static class Fx
{
    public const int OwnClass = 1;
    public const int OtherClass = 2;

    public static int SlotOf(int entryId) => entryId + 10;

    public static TimelineInfo Timeline { get; } = new()
    {
        TimelineId = new Guid("00000000-0000-0000-0000-0000000000a1"),
        RaceKey = RaceKey.LiveOnline(1001, 2),
    };

    public static EntryHistory Entry(int id, int classId = OwnClass, EntryStatus status = EntryStatus.Running) => new(
        id,
        new EntryIdentity
        {
            Key = EntryKey.Slot(SlotOf(id), "#" + (id + 1), 1),
            CarIdx = SlotOf(id),
            CarNumber = "#" + (id + 1),
            ClassId = classId,
            ClassName = classId == OwnClass ? "GT3" : "LMP2",
            TeamName = "Synthetic Team " + (id + 1),
            CarName = "Synthetic Car",
        },
        status,
        ImmutableList<LapRecord>.Empty,
        ImmutableList<PitVisit>.Empty,
        ImmutableList<StintRecord>.Empty,
        ImmutableList<DriverSpell>.Empty,
        TireHistory.Empty,
        HistoryCoverage.Full);

    /// <summary>History with <paramref name="entries"/> at their default slots (Left entries hold no slot).</summary>
    public static RaceHistoryState History(double lastSessionTime, params EntryHistory[] entries)
    {
        for (int i = 0; i < entries.Length; i++)
            if (entries[i].EntryId != i) throw new ArgumentException("index in Entries must equal EntryId (05 §6.1)", nameof(entries));
        var slots = Enumerable.Repeat(-1, LiveRaceSample.MaxCars).ToArray();
        foreach (var en in entries)
            if (en.Status != EntryStatus.Left) slots[SlotOf(en.EntryId)] = en.EntryId;
        return RaceHistoryState.Empty(Timeline) with
        {
            LastSessionTime = lastSessionTime,
            LastSeq = 100,
            Entries = entries.ToImmutableArray(),
            EntryIdByCarIdx = slots.ToImmutableArray(),
        };
    }

    /// <summary>A Fresh live sample at <paramref name="sessionTime"/>; cars by CarIdx, others unknown.</summary>
    public static LiveRaceSample Live(double sessionTime, params (int CarIdx, LiveCarSample Car)[] cars)
    {
        var arr = Enumerable.Range(0, LiveRaceSample.MaxCars).Select(_ => new LiveCarSample()).ToArray();
        foreach (var (idx, car) in cars) arr[idx] = car with { CarIdx = idx };
        return new LiveRaceSample
        {
            Space = HistorySpace.Live,
            Freshness = Freshness.Fresh,
            SessionTime = sessionTime,
            Session = SessionKind.Race,
            Phase = RacePhase.Green,
            Cars = arr.ToImmutableArray(),
        };
    }

    /// <summary>A Fresh car in the world on track.</summary>
    public static LiveCarSample Car(LivePitPhase phase = LivePitPhase.OnTrack, int visitNumber = -1) => new()
    {
        InWorld = true,
        Freshness = Freshness.Fresh,
        PitPhase = phase,
        OnPitRoad = phase is LivePitPhase.PitLane or LivePitPhase.InStall or LivePitPhase.PitExit,
        VisitNumber = visitNumber,
    };

    public static PitVisit OpenVisit(int number, double entryTime, int entryLap = 10) => new()
    {
        VisitNumber = number,
        EntryTime = entryTime,
        EntryLap = entryLap,
        Kind = VisitKind.Unknown,
        End = VisitEnd.Open,
    };

    public static PitVisit DoneVisit(int number, double entryTime, double exitTime, int entryLap,
        double lane = double.NaN, double stationary = double.NaN, double laneLoss = double.NaN) => new()
    {
        VisitNumber = number,
        EntryTime = entryTime,
        EntryLap = entryLap,
        StallStart = entryTime + 20,
        StallEnd = exitTime - 15,
        Stall = StallDetection.StationaryInferred,
        ExitTime = exitTime,
        ExitLap = entryLap + 1,
        LaneSeconds = lane,
        StationarySeconds = stationary,
        LaneLossSeconds = laneLoss,
        Kind = VisitKind.Stop,
        End = VisitEnd.Completed,
    };

    public static LapRecord Lap(int number, double crossing, double time = 100) =>
        new() { LapNumber = number, CrossingTime = crossing, LapTime = time, Source = LapTimeSource.SdkLastLap };

    public static ManualObservation Mark(Guid id, int entryId, int visit, ObservationKindSet kinds, bool retracted = false) => new()
    {
        ObservationId = id,
        EntryId = entryId,
        VisitNumber = visit,
        Marks = new ObservationMarks { Kinds = kinds },
        Retracted = retracted,
    };

    public static StrategySnapshot Strategy(params EntryStrategy[] entries)
    {
        int n = entries.Length == 0 ? 0 : entries.Max(e => e.EntryId) + 1;
        var arr = new EntryStrategy?[n];
        foreach (var e in entries) arr[e.EntryId] = e;
        return new StrategySnapshot { Version = 7, HistoryVersion = 100, SessionTime = 0, Entries = arr.ToImmutableArray() };
    }

    public static RangeCell Net(double p) => RangeCell.Known(p, p, p, ValueOrigin.Estimated, Freshness.Fresh, Strength.Medium);

    /// <summary>All value cells of a row with their LT column names.</summary>
    public static IEnumerable<(string Name, object Cell)> Cells(RowModel row)
    {
        foreach (var p in typeof(RowModel).GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (p.PropertyType == typeof(ValueCell) || p.PropertyType == typeof(RangeCell))
                yield return (p.Name, p.GetValue(row)!);
            else if (p.PropertyType == typeof(GapCell))
                yield return (p.Name + ".Seconds", ((GapCell)p.GetValue(row)!).Seconds);
        }
    }
}

/// <summary>
/// INT-02: the 4 Hz frame (05 §8) — T-UI-08 at model level (AC-M-05: unknown is never 0), stable EntryId keys, the
/// missing strategy snapshot, origin and freshness of values (03 §2), coverage and the return after a long absence
/// (06 §14.4, SC-25 at model level), tyre age E8 (07 §5.4) and "no telemetry engines" (IL scan). Expected values are
/// literals from 03, 04, 06, 07 and the scenarios built by hand below (12 §3 а, в), never the composer's output.
/// </summary>
public class ComposerTests
{
    private static RaceControlFrame Compose(LiveRaceSample? live, RaceHistoryState history, StrategySnapshot? strategy = null) =>
        RaceControlComposer.ComposeFrame(1, live, history, strategy, history.LastSeq);

    private static void AssertNoUnknownAsZero(RaceControlFrame frame)
    {
        foreach (var row in frame.Rows)
            foreach (var (name, cell) in Fx.Cells(row))
            {
                switch (cell)
                {
                    case ValueCell v when !v.IsKnown:
                        Assert.True(v.Origin == ValueOrigin.Unknown && double.IsNaN(v.Value), $"entry {row.EntryId} {name}: unknown must be NaN/Unknown, got {v}");
                        break;
                    case ValueCell v:
                        Assert.NotEqual(ValueOrigin.Unknown, v.Origin);
                        break;
                    case RangeCell r when !r.IsKnown:
                        Assert.True(r.Origin == ValueOrigin.Unknown && double.IsNaN(r.Lo) && double.IsNaN(r.Mid) && double.IsNaN(r.Hi),
                            $"entry {row.EntryId} {name}: unknown range must be NaN/Unknown, got {r}");
                        break;
                }
            }
    }

    // ================================================================ T-UI-08 (model level), AC-M-05

    [Fact]
    [Trait("Test", "T-UI-08")]
    public void T_UI_08_entry_without_live_data_or_strategy_has_only_unknown_cells_never_zero()
    {
        var history = Fx.History(500, Fx.Entry(0) with { Coverage = HistoryCoverage.Full with { Flags = CoverageFlags.PartialStart } });
        var frame = Compose(null, history);

        var row = Assert.Single(frame.Rows);
        foreach (var (name, cell) in Fx.Cells(row))
            switch (cell)
            {
                case ValueCell v: Assert.False(v.IsKnown, name); break;
                case RangeCell r: Assert.False(r.IsKnown, name); break;
            }
        AssertNoUnknownAsZero(frame);
        Assert.Equal(-1, row.GapToClassLeader.LapsBehind);
        Assert.Equal(Freshness.Lost, row.Quality.Freshness);
        Assert.Equal(Freshness.Lost, frame.Summary.DataFreshness);
        Assert.False(frame.Summary.TimeRemaining.IsKnown);
    }

    [Fact]
    [Trait("Test", "T-UI-08")]
    public void T_UI_08_sdk_sentinels_are_unknown_not_zero()
    {
        // SDK-06: position 0 = unknown; LapCompleted −1; iRacing gives −1 for a lap time that does not exist yet.
        var car = Fx.Car() with
        {
            TrackPosition = 0, TrackClassPosition = 0, OfficialPosition = 0, LapCompleted = -1,
            LastLapTime = -1, BestLapTime = 0, TireCompound = -1, LapsBehindClassLeader = -1,
            GapToClassLeader = double.NaN, GapOrigin = ValueOrigin.Unknown, IntervalAhead = 12.5, IntervalOrigin = ValueOrigin.Unknown,
        };
        var history = Fx.History(100, Fx.Entry(0));
        var frame = Compose(Fx.Live(100, (Fx.SlotOf(0), car)), history);

        var row = frame.Rows[0];
        Assert.False(row.TrackPosition.IsKnown);
        Assert.False(row.ClassPosition.IsKnown);
        Assert.False(row.OfficialPosition.IsKnown);
        Assert.False(row.Laps.IsKnown);
        Assert.False(row.LastLap.IsKnown);
        Assert.False(row.BestLap.IsKnown);
        Assert.False(row.TireCompound.IsKnown);
        Assert.False(row.GapToClassLeader.Seconds.IsKnown);
        Assert.False(row.Interval.IsKnown); // a number without an origin is not a value
        AssertNoUnknownAsZero(frame);
    }

    [Fact]
    [Trait("Test", "T-UI-08")]
    public void Known_live_values_carry_origin_and_freshness_of_03()
    {
        var car = Fx.Car() with
        {
            TrackPosition = 4, TrackClassPosition = 2, OfficialPosition = 5, LapCompleted = 37,
            LastLapTime = 101.5, BestLapTime = 100.25, TireCompound = 1,
            GapToClassLeader = 38.9, GapOrigin = ValueOrigin.Computed, LapsBehindClassLeader = 0,
            IntervalAhead = 27.5, IntervalOrigin = ValueOrigin.Estimated,
        };
        var en = Fx.Entry(0) with { Laps = ImmutableList.Create(Fx.Lap(37, 95)) };
        var row = Compose(Fx.Live(100, (Fx.SlotOf(0), car)), Fx.History(100, en)).Rows[0];

        Assert.Equal(ValueCell.Known(4, ValueOrigin.Computed, Freshness.Fresh), row.TrackPosition);   // LT-01 расчёт
        Assert.Equal(ValueCell.Known(2, ValueOrigin.Computed, Freshness.Fresh), row.ClassPosition);   // LT-02 расчёт
        Assert.Equal(ValueCell.Known(5, ValueOrigin.Measured, Freshness.Fresh), row.OfficialPosition); // LT-03 измерение
        Assert.Equal(ValueCell.Known(37, ValueOrigin.Measured, Freshness.Fresh), row.Laps);           // LT-11 измерение
        Assert.Equal(ValueCell.Known(101.5, ValueOrigin.Measured, Freshness.Fresh), row.LastLap);     // LT-14
        Assert.Equal(ValueCell.Known(100.25, ValueOrigin.Measured, Freshness.Fresh, ValueFlags.ClassBest), row.BestLap); // only car of its class
        Assert.Equal(ValueCell.Known(1, ValueOrigin.Measured, Freshness.Fresh), row.TireCompound);
        Assert.Equal(ValueCell.Known(38.9, ValueOrigin.Computed, Freshness.Fresh), row.GapToClassLeader.Seconds);
        Assert.Equal(0, row.GapToClassLeader.LapsBehind);
        Assert.Equal(ValueCell.Known(27.5, ValueOrigin.Estimated, Freshness.Fresh), row.Interval);
        Assert.Equal(RowStatus.OnTrack, row.Status);
        Assert.False(row.StatusSeconds.IsKnown); // on track the status cell is empty (10 §4.1)
    }

    [Fact]
    public void Out_of_world_car_is_stale_and_a_lost_source_is_lost()
    {
        var history = Fx.History(100, Fx.Entry(0));
        var notInWorld = Fx.Car(LivePitPhase.NotInWorld) with { InWorld = false, TrackPosition = 9 };
        var row = Compose(Fx.Live(100, (Fx.SlotOf(0), notInWorld)), history).Rows[0];
        Assert.Equal(Freshness.Stale, row.Quality.Freshness);
        Assert.Equal(Freshness.Stale, row.TrackPosition.Freshness);
        Assert.Equal(RowStatus.NotInWorld, row.Status);
        Assert.True((row.Quality.Warnings & RowWarnings.StaleInputs) != 0);

        var lostLive = Fx.Live(100, (Fx.SlotOf(0), Fx.Car() with { TrackPosition = 9 })) with { Freshness = Freshness.Lost };
        var lost = Compose(lostLive, history);
        Assert.Equal(Freshness.Lost, lost.Rows[0].TrackPosition.Freshness);
        Assert.Equal(Freshness.Lost, lost.Summary.DataFreshness);
    }

    [Fact]
    public void Per_lap_value_ages_after_two_expected_intervals_of_one_and_a_half_laps()
    {
        // 03 §2.2: expected interval of a per-lap value = 1.5 × pace; Aging after 2 intervals. Pace 100 s → 300 s.
        var en = Fx.Entry(0) with { Laps = ImmutableList.Create(Fx.Lap(10, 1000)) };
        var car = Fx.Car() with { LapCompleted = 10, LastLapTime = 100, BestLapTime = 100 };
        var strategy = Fx.Strategy(new EntryStrategy { EntryId = 0, Pace = new PaceEstimate { Center = 100, CleanLaps = 5 } });

        var at1299 = Compose(Fx.Live(1299, (Fx.SlotOf(0), car)), Fx.History(1299, en), strategy).Rows[0];
        Assert.Equal(Freshness.Fresh, at1299.LastLap.Freshness);
        var at1301 = Compose(Fx.Live(1301, (Fx.SlotOf(0), car)), Fx.History(1301, en), strategy).Rows[0];
        Assert.Equal(Freshness.Aging, at1301.LastLap.Freshness);
        Assert.Equal(Freshness.Aging, at1301.Laps.Freshness);
        Assert.Equal(Freshness.Fresh, at1301.BestLap.Freshness); // the best lap is still the current best
    }

    // ================================================================ stable keys

    [Fact]
    public void Rows_are_one_per_entry_in_entry_id_order_whatever_the_slots()
    {
        var entries = new[] { Fx.Entry(0), Fx.Entry(1, Fx.OtherClass), Fx.Entry(2) };
        var h1 = Fx.History(100, entries);
        // Entry 2 moves to another slot (05 §3.3): its key does not change.
        var slots = h1.EntryIdByCarIdx.SetItem(Fx.SlotOf(2), -1).SetItem(3, 2);
        var h2 = h1 with { EntryIdByCarIdx = slots };
        var live = Fx.Live(100, (Fx.SlotOf(0), Fx.Car() with { TrackPosition = 3 }), (Fx.SlotOf(1), Fx.Car() with { TrackPosition = 1 }),
            (Fx.SlotOf(2), Fx.Car() with { TrackPosition = 2 }), (3, Fx.Car() with { TrackPosition = 2 }));

        var f1 = Compose(live, h1);
        var f2 = Compose(live, h2);
        Assert.Equal(new[] { 0, 1, 2 }, f1.Rows.Select(r => r.EntryId));
        Assert.Equal(new[] { 0, 1, 2 }, f2.Rows.Select(r => r.EntryId));
        Assert.Equal(Fx.SlotOf(2), f1.Rows[2].CarIdx);
        Assert.Equal(3, f2.Rows[2].CarIdx);
        Assert.Equal(2, f2.Rows[2].TrackPosition.Value);
    }

    [Fact]
    public void Frames_are_numbered_and_carry_the_snapshots_they_were_made_from()
    {
        var composer = new RaceControlComposer();
        var history = Fx.History(100, Fx.Entry(0));
        var live = Fx.Live(100);
        var a = composer.Compose(live, history, null, historyVersion: 41);
        var b = composer.Compose(live, history, null);
        Assert.Equal(1, a.FrameSeq);
        Assert.Equal(2, b.FrameSeq);
        Assert.Equal(2, composer.LastFrameSeq);
        Assert.Equal(41, a.HistoryVersion);
        Assert.Equal(history.LastSeq, b.HistoryVersion);
        Assert.Same(history, a.History);
        Assert.Same(live, a.Live);
        Assert.Equal(100, a.SessionTime);
    }

    // ================================================================ strategy snapshot may be missing

    [Fact]
    public void Missing_strategy_snapshot_leaves_strategy_columns_unknown()
    {
        var en = Fx.Entry(0) with { Visits = ImmutableList.Create(Fx.DoneVisit(1, 1000, 1070, 9, lane: 70, stationary: 30, laneLoss: 55)) };
        var history = Fx.History(1200, en) with { OwnEntryId = 0 };
        var frame = Compose(Fx.Live(1200, (Fx.SlotOf(0), Fx.Car())), history, null);

        var row = frame.Rows[0];
        Assert.Equal(0, frame.StrategyVersion);
        Assert.Null(frame.Strategy);
        Assert.True(frame.Alerts.IsEmpty);
        Assert.True(frame.Explanations.IsEmpty);
        Assert.False(row.NetPosition.IsKnown);
        Assert.False(row.StopsRemaining.IsKnown);
        Assert.False(row.PitWindowLaps.IsKnown);
        Assert.False(row.CleanPace.IsKnown);
        Assert.False(row.Average5.IsKnown);
        Assert.False(row.TypicalStationary.IsKnown);
        Assert.False(frame.Summary.OwnNetPosition.IsKnown);
        // History values do not need the strategy: LL of the last visit from the history (07 §4.3), Computed.
        Assert.Equal(ValueCell.Known(55, ValueOrigin.Computed, Freshness.Fresh), row.PitLoss);
        Assert.Equal(ValueCell.Known(70, ValueOrigin.Observed, Freshness.Fresh), row.PitLaneSeconds);
        Assert.Equal(ValueCell.Known(30, ValueOrigin.Observed, Freshness.Fresh), row.StationarySeconds);
        AssertNoUnknownAsZero(frame);
    }

    [Fact]
    public void Strategy_values_pass_through_and_a_stale_snapshot_makes_them_stale()
    {
        var en = Fx.Entry(0) with { Visits = ImmutableList.Create(Fx.DoneVisit(1, 1000, 1070, 9, lane: 70, stationary: 41.2)) };
        var es = new EntryStrategy
        {
            EntryId = 0,
            NetPosition = RangeCell.Known(2, 2, 4, ValueOrigin.Estimated, Freshness.Fresh, Strength.Medium),
            StopsRemaining = RangeCell.Known(9, 9, 10, ValueOrigin.Estimated, Freshness.Fresh, Strength.Strong),
            PitWindowLaps = RangeCell.Known(364, 364, 367, ValueOrigin.Predicted, Freshness.Fresh, Strength.Medium),
            Pace = new PaceEstimate { Center = 139.05, Average5 = 139.18, CleanLaps = 7 },
            TypicalStationary = ValueCell.Known(31, ValueOrigin.Computed, Freshness.Fresh),
            StationaryAnomaly = true,
            LastVisitLoss = new PitLossBreakdown { VisitNumber = 1, LaneLoss = 56.4, ReferenceOrigin = ValueOrigin.Estimated },
        };
        var history = Fx.History(1200, en) with { OwnEntryId = 0 };
        var live = Fx.Live(1200, (Fx.SlotOf(0), Fx.Car()));
        var strategy = Fx.Strategy(es) with
        {
            Alerts = ImmutableArray.Create(new StrategyAlert { Kind = AlertKind.StationaryLonger, EntryId = 0, Value = 41.2, Reference = 31 }),
        };

        var frame = Compose(live, history, strategy);
        var row = frame.Rows[0];
        Assert.Equal(7, frame.StrategyVersion);
        Assert.Equal(es.NetPosition, row.NetPosition);
        Assert.Equal(es.StopsRemaining, row.StopsRemaining);
        Assert.Equal(es.PitWindowLaps, row.PitWindowLaps);
        Assert.Equal(ValueCell.Known(139.05, ValueOrigin.Computed, Freshness.Fresh), row.CleanPace);
        Assert.Equal(ValueCell.Known(139.18, ValueOrigin.Computed, Freshness.Fresh), row.Average5);
        Assert.Equal(ValueCell.Known(41.2, ValueOrigin.Observed, Freshness.Fresh, ValueFlags.Anomaly), row.StationarySeconds);
        Assert.Equal(ValueCell.Known(56.4, ValueOrigin.Estimated, Freshness.Fresh), row.PitLoss); // R_sec by class median
        Assert.Equal(es.NetPosition, frame.Summary.OwnNetPosition);
        Assert.Single(frame.Alerts);

        var stale = Compose(live, history, strategy with { IsStale = true }).Rows[0];
        Assert.Equal(Freshness.Stale, stale.NetPosition.Freshness);
        Assert.Equal(Freshness.Stale, stale.StopsRemaining.Freshness);
        Assert.Equal(Freshness.Stale, stale.CleanPace.Freshness);
        Assert.Equal(Freshness.Stale, stale.PitLoss.Freshness);
        Assert.Equal(2, stale.NetPosition.Lo);
        Assert.True((stale.Quality.Warnings & RowWarnings.StaleInputs) != 0);
    }

    [Fact]
    public void Strategy_entry_of_another_id_is_not_used()
    {
        var wrong = new EntryStrategy { EntryId = 5, NetPosition = Fx.Net(1) };
        var strategy = new StrategySnapshot { Version = 3, Entries = ImmutableArray.Create<EntryStrategy?>(wrong) };
        var row = Compose(Fx.Live(10, (Fx.SlotOf(0), Fx.Car())), Fx.History(10, Fx.Entry(0)), strategy).Rows[0];
        Assert.False(row.NetPosition.IsKnown);
    }

    // ================================================================ composer never calls telemetry engines

    [Fact]
    public void Composition_calls_neither_telemetry_engines_nor_strategy_models()
    {
        var asm = typeof(RaceControlComposer).Assembly;
        var types = asm.GetTypes().Where(t => t.Namespace == "ApexHUD.Core.RaceControl.Composition").ToList();
        Assert.Contains(typeof(RaceControlComposer), types);
        Assert.Contains(typeof(ObservationQueue), types);
        Assert.Contains(typeof(OriginMapping), types);

        var problems = new List<string>();
        var uses = IlScanner.Uses(types.SelectMany(IlScanner.WithNested).Distinct(), problems);
        Assert.Empty(problems);
        Assert.NotEmpty(uses);
        // The one allowed callee of the strategy namespace: the pure lap conversion of 06 §5.1 (DL-051, INT-02-f2), so the
        // lap convention has one formula. It must be used (LT-19), and nothing else of the strategy may be.
        static bool IsVisitProgress(MethodBase m) =>
            m.DeclaringType == typeof(ApexHUD.Core.RaceControl.Strategy.StrategyCalculator) && m.Name == "VisitProgress";
        Assert.Contains(uses, u => IsVisitProgress(u.Callee));
        var forbidden = uses.Where(u =>
        {
            if (IsVisitProgress(u.Callee)) return false;
            string ns = u.Callee.DeclaringType?.Namespace ?? "";
            return ns.StartsWith("ApexHUD.Core.Telemetry", StringComparison.Ordinal)
                || ns.StartsWith("ApexHUD.Core.RaceControl.Strategy", StringComparison.Ordinal)
                || ns.StartsWith("ApexHUD.Core.RaceControl.Extraction", StringComparison.Ordinal);
        }).Select(u => u.Caller + " → " + u.Callee.DeclaringType + "." + u.Callee.Name).ToList();
        Assert.Empty(forbidden);
    }

    // ================================================================ coverage and return after a long absence (06 §14.4)

    /// <summary>
    /// SC-25 at model level: 4 h of history (ProcessRestart gap 14 400 → 39 600 s, 7 h), three visits before the gap,
    /// the stint opened at the exit of visit 3 (lap 120, t = 13 000) and crossing the gap; after the return two laps
    /// (400 at 39 700, 401 at 39 800); now 39 850, the SDK says LapCompleted = 401.
    /// </summary>
    private static (RaceHistoryState History, LiveRaceSample Live) LongAbsence()
    {
        var visits = ImmutableList.Create(
            Fx.DoneVisit(1, 4000, 4070, 30, lane: 70, stationary: 30, laneLoss: 55),
            Fx.DoneVisit(2, 8500, 8571, 75, lane: 71, stationary: 31, laneLoss: 56),
            Fx.DoneVisit(3, 12930, 13000, 119, lane: 70, stationary: 29, laneLoss: 54));
        var stint = new StintRecord
        {
            StintNumber = 4, StartVisit = 3, StartTime = 13000, StartLap = 120, Laps = 13,
            Coverage = CoverageFlags.Gap,
        };
        var laps = ImmutableList.Create(Fx.Lap(132, 14300), Fx.Lap(400, 39700) with { Flags = LapFlags.AfterGap }, Fx.Lap(401, 39800));
        var en = Fx.Entry(0) with
        {
            Visits = visits,
            Stints = ImmutableList.Create(stint),
            Laps = laps,
            Coverage = HistoryCoverage.Full with { Flags = CoverageFlags.Gap, GapCount = 1, GapSeconds = 25200 },
        };
        var history = Fx.History(39850, en) with
        {
            Gaps = ImmutableList.Create(new GapPeriod(GapReason.ProcessRestart, 14400, 39600, 0, 0, 0, 1, 90)),
        };
        var live = Fx.Live(39850, (Fx.SlotOf(0), Fx.Car() with { LapCompleted = 401, LastLapTime = 100, BestLapTime = 99 }));
        return (history, live);
    }

    [Fact]
    [Trait("Test", "SC-25")]
    public void Long_absence_values_from_before_the_gap_are_stale_and_hidden_counts_are_lower_bounds()
    {
        var (history, live) = LongAbsence();
        var frame = Compose(live, history);
        var row = frame.Rows[0];

        // Live SDK values are current again.
        Assert.Equal(ValueCell.Known(401, ValueOrigin.Measured, Freshness.Fresh), row.Laps);
        Assert.Equal(Freshness.Fresh, row.Quality.Freshness);
        // Visits in the gap are unknown: "≥ 3", never 3 as complete and never 0 (06 §14.4).
        Assert.Equal(ValueCell.Known(3, ValueOrigin.Observed, Freshness.Fresh, ValueFlags.AtLeast), row.PitCount);
        // The stint may have ended unseen: lower bound from the gap end — 2 laps (400, 401), 39 850 − 39 600 = 250 s.
        Assert.Equal(ValueCell.Known(2, ValueOrigin.Computed, Freshness.Fresh, ValueFlags.AtLeast), row.StintLaps);
        Assert.Equal(ValueCell.Known(250, ValueOrigin.Computed, Freshness.Fresh, ValueFlags.AtLeast), row.StintSeconds);
        // Numbers of the last seen visit are kept but Stale, not shown as current.
        Assert.Equal(ValueCell.Known(70, ValueOrigin.Observed, Freshness.Stale), row.PitLaneSeconds);
        Assert.Equal(ValueCell.Known(29, ValueOrigin.Observed, Freshness.Stale), row.StationarySeconds);
        Assert.Equal(ValueCell.Known(54, ValueOrigin.Computed, Freshness.Stale), row.PitLoss);
        Assert.Equal(ValueCell.Known(119, ValueOrigin.Observed, Freshness.Stale, ValueFlags.AtLeast), row.LastVisitLap);
        // Tyres: nothing known → "?" and the last stop awaits a mark.
        Assert.False(row.TireAgeLaps.IsKnown);
        Assert.True((row.TireAgeLaps.Flags & ValueFlags.AwaitingMark) != 0);
        // The gap is visible in the row quality and the summary.
        Assert.Equal(CoverageFlags.Gap, row.Quality.Coverage);
        Assert.Equal(1, row.Quality.GapCount);
        Assert.True((row.Quality.Warnings & RowWarnings.HistoryGap) != 0);
        Assert.Equal(1, frame.Summary.GapCount);
        AssertNoUnknownAsZero(frame);
    }

    [Fact]
    [Trait("Test", "SC-25")]
    public void Long_absence_right_after_the_return_has_no_zero_lower_bounds()
    {
        // First frame after the return, before any lap: stint "≥ 0 laps" carries nothing and is Unknown, not 0.
        var (history, live) = LongAbsence();
        var en = history.Entries[0] with { Laps = ImmutableList.Create(Fx.Lap(132, 14300)) };
        var h = history with { Entries = ImmutableArray.Create(en), LastSessionTime = 39600 };
        var l = live with { SessionTime = 39600 };
        var row = Compose(l, h).Rows[0];
        Assert.False(row.StintLaps.IsKnown);
        Assert.False(row.StintSeconds.IsKnown);
        Assert.True(double.IsNaN(row.StintLaps.Value));
    }

    [Fact]
    public void Same_values_without_a_gap_are_fresh_and_exact()
    {
        // Control for the test above: the same visits and stint, no gap.
        var (history, live) = LongAbsence();
        var en = history.Entries[0] with
        {
            Coverage = HistoryCoverage.Full,
            Stints = ImmutableList.Create(history.Entries[0].Stints[0] with { Coverage = CoverageFlags.Full }),
        };
        var h = history with { Entries = ImmutableArray.Create(en), Gaps = ImmutableList<GapPeriod>.Empty };
        var row = Compose(live, h).Rows[0];
        Assert.Equal(ValueCell.Known(3, ValueOrigin.Observed, Freshness.Fresh), row.PitCount);
        // 06 §5.1 (DL-051): the stint began at the exit of visit 3 on CarIdxLap 120, i.e. after 119 completed laps;
        // the line was crossed for laps 120 … 401 since then: 401 − 119 = 282 (not 401 − 120).
        Assert.Equal(ValueCell.Known(282, ValueOrigin.Computed, Freshness.Fresh), row.StintLaps);
        Assert.Equal(ValueCell.Known(26850, ValueOrigin.Computed, Freshness.Fresh), row.StintSeconds); // 39 850 − 13 000
        Assert.Equal(ValueCell.Known(70, ValueOrigin.Observed, Freshness.Fresh), row.PitLaneSeconds);
        Assert.Equal(ValueCell.Known(119, ValueOrigin.Observed, Freshness.Fresh), row.LastVisitLap);
        Assert.Equal(RowWarnings.None, row.Quality.Warnings);
    }

    // ================================================================ LT-19 stint laps by the lap convention (06 §5.1, DL-051)

    /// <summary>
    /// INT-02-f2 at model level. Entry 0 stops on lap 30 (EntryLap 30) and leaves on CarIdxLap 31 at t = 4070, after 30
    /// completed laps; it then crosses the line for laps 31 … 36 (six crossings, one every 100 s), and the SDK says
    /// LapCompleted = 36. Entry 1 never stopped: its stint began at the race start with 0 completed laps and it crossed the
    /// line 36 times. Entry 2 is entry 0 with the exit not seen (PartialStart): the same count, but only a lower bound.
    /// </summary>
    [Fact]
    public void Stint_laps_equal_the_line_crossings_after_the_exit_and_from_the_start()
    {
        var crossings = ImmutableList.CreateRange(Enumerable.Range(31, 6).Select(k => Fx.Lap(k, 4070 + 100 * (k - 30))));
        var afterVisit = new StintRecord { StintNumber = 2, StartVisit = 1, StartTime = 4070, StartLap = 31, Laps = 6 };
        var en0 = Fx.Entry(0) with
        {
            Visits = ImmutableList.Create(Fx.DoneVisit(1, 4000, 4070, 30)),
            Stints = ImmutableList.Create(afterVisit),
            Laps = crossings,
        };
        var en1 = Fx.Entry(1) with
        {
            Stints = ImmutableList.Create(new StintRecord { StintNumber = 1, StartVisit = 0, StartTime = 0, StartLap = 0, Laps = 36 }),
        };
        var en2 = en0 with
        {
            EntryId = 2,
            Identity = Fx.Entry(2).Identity,
            Stints = ImmutableList.Create(afterVisit with { Coverage = CoverageFlags.PartialStart }),
        };
        var live = Fx.Live(4700,
            (Fx.SlotOf(0), Fx.Car() with { LapCompleted = 36 }),
            (Fx.SlotOf(1), Fx.Car() with { LapCompleted = 36 }),
            (Fx.SlotOf(2), Fx.Car() with { LapCompleted = 36 }));
        var rows = Compose(live, Fx.History(4700, en0, en1, en2)).Rows;

        Assert.Equal(31, en0.Visits[0].ExitLap);                                                          // the exit CarIdxLap of the fixture
        Assert.Equal(6, en0.Laps.Count(l => l.CrossingTime > en0.Visits[0].ExitTime));                     // invariant: six crossings
        Assert.Equal(ValueCell.Known(6, ValueOrigin.Computed, Freshness.Fresh), rows[0].StintLaps);        // 36 − 30, not 36 − 31
        Assert.Equal(ValueCell.Known(630, ValueOrigin.Computed, Freshness.Fresh), rows[0].StintSeconds);   // 4700 − 4070
        Assert.Equal(ValueCell.Known(36, ValueOrigin.Computed, Freshness.Fresh), rows[1].StintLaps);       // 36 − 0
        Assert.Equal(ValueCell.Known(6, ValueOrigin.Computed, Freshness.Fresh, ValueFlags.AtLeast), rows[2].StintLaps); // "≥ 6"
        AssertNoUnknownAsZero(Compose(live, Fx.History(4700, en0, en1, en2)));
    }

    /// <summary>
    /// INT-02-f2 through the pipeline (simulator → service → history → frame, <see cref="RaceControlRig"/>), oracle (д)
    /// and (б) of 12 §3 from the SC-03 parameters (EnduranceScenarios.Sc03): 100 s laps, car 1 on the grid at 0.995 crosses
    /// the line at 100·k + 0.5, car 2 (twin without stops) at 100·k + 0.9; car 1 stops 25 s on lap 5 and loses
    /// LL = 32.2 s (QA-03 analytics, SC03 test of MvpScenarioTests), so after the stop it crosses at 100·k + 32.7.
    /// At t = 950 both have completed lap 9. SC-03a (pit lane across the line, exit at 0.06 of lap 6): the stint began
    /// after 5 completed laps and the line was crossed for laps 6 … 9 — 4 laps. SC-03b (pit lane before the line, exit at
    /// 0.96 of lap 5): it began after 4 completed laps, crossings for laps 5 … 9 — 5 laps. Car 2: from the start, 9 laps.
    /// </summary>
    [Theory]
    [Trait("Category", "Scenario")]
    [InlineData("SC-03a", 4)]
    [InlineData("SC-03b", 5)]
    public void Stint_laps_through_the_pipeline_count_line_crossings_after_the_exit(string scenario, int crossingsAfterExit)
    {
        using var rig = RaceControlRig.For(scenario);
        rig.RunUntilScenarioTime(950);
        Assert.Empty(rig.Faults);
        var frame = rig.Compose();
        var h = rig.History.Current;

        int e1 = h.EntryIdByCarIdx[1], e2 = h.EntryIdByCarIdx[2];
        Assert.True(e1 >= 0 && e2 >= 0);
        var visit = Assert.Single(h.Entries[e1].Visits);
        Assert.Equal(5, visit.EntryLap);                                                      // (д) the stop of lap 5
        Assert.Empty(h.Entries[e2].Visits);                                                   // (д) the twin never stops
        var row1 = frame.Rows.Single(r => r.EntryId == e1);
        var row2 = frame.Rows.Single(r => r.EntryId == e2);
        Assert.Equal(ValueCell.Known(9, ValueOrigin.Measured, Freshness.Fresh), row1.Laps);  // (б) lap 9 done at 932.7
        Assert.Equal(ValueCell.Known(9, ValueOrigin.Measured, Freshness.Fresh), row2.Laps);  // (б) lap 9 done at 900.9

        Assert.Equal(crossingsAfterExit, h.Entries[e1].Laps.Count(l => l.CrossingTime > visit.ExitTime)); // invariant
        Assert.Equal(ValueCell.Known(crossingsAfterExit, ValueOrigin.Computed, Freshness.Fresh), row1.StintLaps);
        Assert.Equal(ValueCell.Known(9, ValueOrigin.Computed, Freshness.Fresh), row2.StintLaps);
    }

    [Fact]
    public void Late_join_partial_start_gives_lower_bounds_and_partial_history_warning()
    {
        // 04 §3 p.2 "≥ 3 пита": joined at lap 50 (results snapshot base), 3 visits seen since, stint from the join.
        var stint = new StintRecord { StintNumber = 1, StartVisit = 0, StartTime = 6000, StartLap = 50, Laps = 4, Coverage = CoverageFlags.PartialStart };
        var en = Fx.Entry(0) with
        {
            Visits = ImmutableList.Create(Fx.DoneVisit(1, 5000, 5070, 40), Fx.DoneVisit(2, 5300, 5370, 43), Fx.DoneVisit(3, 5600, 5670, 46)),
            Stints = ImmutableList.Create(stint),
            Coverage = HistoryCoverage.Full with { Flags = CoverageFlags.PartialStart, StartLap = 50 },
        };
        var row = Compose(Fx.Live(6400, (Fx.SlotOf(0), Fx.Car() with { LapCompleted = 54 })), Fx.History(6400, en)).Rows[0];
        Assert.Equal(ValueCell.Known(3, ValueOrigin.Observed, Freshness.Fresh, ValueFlags.AtLeast), row.PitCount);
        Assert.Equal(ValueCell.Known(4, ValueOrigin.Computed, Freshness.Fresh, ValueFlags.AtLeast), row.StintLaps);   // 54 − 50
        Assert.Equal(ValueCell.Known(400, ValueOrigin.Computed, Freshness.Fresh, ValueFlags.AtLeast), row.StintSeconds); // 6400 − 6000
        Assert.Equal(CoverageFlags.PartialStart, row.Quality.Coverage);
        Assert.True((row.Quality.Warnings & RowWarnings.PartialHistory) != 0);
    }

    [Fact]
    public void Partial_end_coverage_is_reflected_in_the_row_quality()
    {
        var en = Fx.Entry(0) with { Coverage = HistoryCoverage.Full with { Flags = CoverageFlags.PartialEnd } };
        var row = Compose(Fx.Live(10, (Fx.SlotOf(0), Fx.Car())), Fx.History(10, en)).Rows[0];
        Assert.Equal(CoverageFlags.PartialEnd, row.Quality.Coverage);
        Assert.Equal(RowWarnings.PartialHistory, row.Quality.Warnings);
    }

    [Fact]
    public void Entry_that_left_is_lost_and_takes_no_live_values()
    {
        var left = Fx.Entry(0, status: EntryStatus.Left) with { Laps = ImmutableList.Create(Fx.Lap(12, 1200)) };
        var history = Fx.History(1300, left);
        // A new car took the old slot; it must not fill the row of the entry that left.
        var live = Fx.Live(1300, (Fx.SlotOf(0), Fx.Car() with { TrackPosition = 1, LapCompleted = 3 }));
        var row = Compose(live, history).Rows[0];
        Assert.Equal(-1, row.CarIdx);
        Assert.Equal(RowStatus.Left, row.Status);
        Assert.Equal(Freshness.Lost, row.Quality.Freshness);
        Assert.False(row.TrackPosition.IsKnown);
        Assert.Equal(ValueCell.Known(12, ValueOrigin.Measured, Freshness.Lost), row.Laps); // last value of the history, Lost
    }

    [Fact]
    public void Without_a_live_sample_history_laps_are_stale_and_status_comes_from_history()
    {
        var en = Fx.Entry(0, status: EntryStatus.Finished) with { Laps = ImmutableList.Create(Fx.Lap(12, 1200)) };
        var frame = Compose(null, Fx.History(1300, en));
        Assert.Equal(1300, frame.SessionTime);
        Assert.Equal(RowStatus.Finished, frame.Rows[0].Status);
        Assert.Equal(ValueCell.Known(12, ValueOrigin.Measured, Freshness.Lost), frame.Rows[0].Laps);
    }

    [Fact]
    public void Live_sample_of_another_history_space_does_not_fill_the_rows()
    {
        var live = Fx.Live(100, (Fx.SlotOf(0), Fx.Car() with { TrackPosition = 2 })) with { Space = HistorySpace.IracingReplay };
        var frame = Compose(live, Fx.History(100, Fx.Entry(0)));
        Assert.False(frame.Rows[0].TrackPosition.IsKnown);
        Assert.Null(frame.Live);
    }

    // ================================================================ status, observations, tyres

    [Theory]
    [InlineData(LivePitPhase.PitLane, RowStatus.PitLane)]
    [InlineData(LivePitPhase.InStall, RowStatus.InStall)]
    [InlineData(LivePitPhase.PitExit, RowStatus.PitExit)]
    [InlineData(LivePitPhase.Garage, RowStatus.Garage)]
    public void Pit_phase_gives_status_and_seconds_in_it(LivePitPhase phase, RowStatus expected)
    {
        var car = Fx.Car(phase) with { PitPhaseSeconds = 21 };
        var row = Compose(Fx.Live(100, (Fx.SlotOf(0), car)), Fx.History(100, Fx.Entry(0))).Rows[0];
        Assert.Equal(expected, row.Status);
        Assert.Equal(ValueCell.Known(21, ValueOrigin.Computed, Freshness.Fresh), row.StatusSeconds);
    }

    [Fact]
    public void Observation_coverage_counts_full_partial_and_all_visits()
    {
        // LT-35 "7+1/13" shape: full mark, partial (PW-09), "Пропущено" (PW-10, not a mark of the stop), none.
        Guid a = new("00000000-0000-0000-0000-00000000000a"), b = new("00000000-0000-0000-0000-00000000000b"),
             c = new("00000000-0000-0000-0000-00000000000c"), d = new("00000000-0000-0000-0000-00000000000d");
        var visits = ImmutableList.Create(
            Fx.DoneVisit(1, 100, 170, 1) with { ObservationIds = ImmutableList.Create(a) },
            Fx.DoneVisit(2, 300, 370, 3) with { ObservationIds = ImmutableList.Create(b) },
            Fx.DoneVisit(3, 500, 570, 5) with { ObservationIds = ImmutableList.Create(c) },
            Fx.DoneVisit(4, 700, 770, 7) with { ObservationIds = ImmutableList.Create(d) },
            Fx.DoneVisit(5, 900, 970, 9));
        var history = Fx.History(1000, Fx.Entry(0) with { Visits = visits }) with
        {
            Observations = ImmutableDictionary.CreateRange(new Dictionary<Guid, ManualObservation>
            {
                [a] = Fx.Mark(a, 0, 1, ObservationKindSet.FourTyres | ObservationKindSet.RefuelSeen),
                [b] = Fx.Mark(b, 0, 2, ObservationKindSet.Partial),
                [c] = Fx.Mark(c, 0, 3, ObservationKindSet.Missed),
                [d] = Fx.Mark(d, 0, 4, ObservationKindSet.FourTyres, retracted: true),
            }),
        };
        var frame = Compose(Fx.Live(1000, (Fx.SlotOf(0), Fx.Car())), history);
        Assert.Equal(new ObservationCoverage(1, 1, 5), frame.Rows[0].Observations);
        Assert.Equal(4, frame.Observations.Length);
        Assert.True(frame.Observations.Single(o => o.ObservationId == d).Retracted);
    }

    [Fact]
    public void Observation_views_carry_durability_and_unsaved_marks_are_counted_while_recording()
    {
        Guid a = new("00000000-0000-0000-0000-00000000001a"), b = new("00000000-0000-0000-0000-00000000001b");
        var history = Fx.History(1000, Fx.Entry(0)) with
        {
            Observations = ImmutableDictionary.CreateRange(new Dictionary<Guid, ManualObservation>
            {
                [a] = Fx.Mark(a, 0, 1, ObservationKindSet.FourTyres) with { CreatedSessionTime = 10 },
                [b] = Fx.Mark(b, 0, 2, ObservationKindSet.JackedUp) with
                {
                    CreatedSessionTime = 20,
                    Revisions = ImmutableList.Create(new ObservationRevision(5, ObservationRevisionKind.Corrected, default, null, 25)),
                },
            }),
            Runtime = new HistoryRuntimeStatus
            {
                Recording = RecordingState.Recording,
                ObservationDurability = ImmutableDictionary<Guid, DurabilityState>.Empty.Add(a, DurabilityState.Durable),
            },
        };
        var frame = Compose(null, history);
        Assert.Equal(new[] { a, b }, frame.Observations.Select(o => o.ObservationId));
        Assert.Equal(DurabilityState.Durable, frame.Observations[0].Durability);
        Assert.Equal(DurabilityState.Pending, frame.Observations[1].Durability);
        Assert.True(frame.Observations[1].Edited);
        Assert.Equal(1, frame.Recording.UnsavedObservations);
        Assert.Equal(RecordingState.Recording, frame.Recording.State);

        var off = Compose(null, history with { Runtime = HistoryRuntimeStatus.Initial });
        Assert.Equal(0, off.Recording.UnsavedObservations);
        Assert.Equal(HistoryRecordingMode.Off, off.Recording.Mode);
    }

    [Fact]
    [Trait("Test", "E8")]
    public void E8_tyre_age_13_to_41_and_exact_after_four_tyres()
    {
        // 07 §5.4 E8: 4 tyres seen at lap 100, visit at lap 128 not observed, now lap 141 → "13–41".
        var e8 = new WheelAgeBasis(100, 128, -1);
        var tires = new TireHistory { FrontLeft = e8, FrontRight = e8, RearLeft = e8, RearRight = e8 };
        var range = RaceControlComposer.TireAge(tires, 141, Freshness.Fresh);
        Assert.True(range.IsKnown);
        Assert.Equal(13, range.Lo);
        Assert.Equal(41, range.Hi);
        Assert.Equal(ValueFlags.None, range.Flags);

        // After "4 шины" (the uncertain visit is resolved): exact 141 − 100 = 41.
        var known = new WheelAgeBasis(100, -1, -1);
        var exact = RaceControlComposer.TireAge(new TireHistory { FrontLeft = known, FrontRight = known, RearLeft = known, RearRight = known }, 141, Freshness.Fresh);
        Assert.Equal(41, exact.Lo);
        Assert.Equal(41, exact.Mid);
        Assert.Equal(41, exact.Hi);
    }

    [Fact]
    public void Tyre_age_without_a_known_change_is_open_ended_or_unknown()
    {
        // 07 §5.4 "нет v_known": history from lap 20 → "≥ 121"; one unknown wheel → "?" for the row.
        var fromStart = new WheelAgeBasis(-1, -1, 20);
        var open = RaceControlComposer.TireAge(new TireHistory { FrontLeft = fromStart, FrontRight = fromStart, RearLeft = fromStart, RearRight = fromStart }, 141, Freshness.Fresh);
        Assert.Equal(121, open.Lo);
        Assert.True(double.IsPositiveInfinity(open.Hi));
        Assert.Equal(ValueFlags.AtLeast, open.Flags);

        var oneUnknown = new TireHistory { FrontLeft = fromStart, FrontRight = fromStart, RearLeft = fromStart };
        Assert.False(RaceControlComposer.TireAge(oneUnknown, 141, Freshness.Fresh).IsKnown);
        Assert.False(RaceControlComposer.TireAge(TireHistory.Empty, 141, Freshness.Fresh).IsKnown);
        Assert.False(RaceControlComposer.TireAge(new TireHistory { FrontLeft = fromStart, FrontRight = fromStart, RearLeft = fromStart, RearRight = fromStart }, double.NaN, Freshness.Fresh).IsKnown);
    }

    [Fact]
    public void Unobserved_last_stop_awaits_a_mark_and_a_marked_one_does_not()
    {
        Guid m = new("00000000-0000-0000-0000-00000000002a");
        var en = Fx.Entry(0) with { Visits = ImmutableList.Create(Fx.DoneVisit(1, 100, 170, 1)) };
        var unmarked = Compose(Fx.Live(200, (Fx.SlotOf(0), Fx.Car())), Fx.History(200, en)).Rows[0];
        Assert.Equal(ValueFlags.AwaitingMark, unmarked.TireAgeLaps.Flags);
        Assert.False(unmarked.TireAgeLaps.IsKnown);

        var marked = en with { Visits = ImmutableList.Create(Fx.DoneVisit(1, 100, 170, 1) with { ObservationIds = ImmutableList.Create(m) }) };
        var h = Fx.History(200, marked) with
        {
            Observations = ImmutableDictionary<Guid, ManualObservation>.Empty.Add(m, Fx.Mark(m, 0, 1, ObservationKindSet.TyresNotChanged)),
        };
        Assert.Equal(ValueFlags.None, Compose(Fx.Live(200, (Fx.SlotOf(0), Fx.Car())), h).Rows[0].TireAgeLaps.Flags);
    }

    // ================================================================ INT-02-f1: tyre age from HIST-02 (DL-025)

    [Fact]
    public void Tyre_age_lower_bound_of_zero_is_unknown_not_zero()
    {
        // 07 §5.4 "нет v_known" with the history starting at the current lap: "≥ 0" says nothing → "?" (AC-M-05).
        var atNow = new WheelAgeBasis(-1, -1, 141);
        var zero = RaceControlComposer.TireAge(new TireHistory { FrontLeft = atNow, FrontRight = atNow, RearLeft = atNow, RearRight = atNow }, 141, Freshness.Fresh);
        Assert.Equal(RangeCell.Unknown, zero);
        // One lap later: "≥ 1".
        var one = RaceControlComposer.TireAge(new TireHistory { FrontLeft = atNow, FrontRight = atNow, RearLeft = atNow, RearRight = atNow }, 142, Freshness.Fresh);
        Assert.Equal(RangeCell.Known(1, 1, double.PositiveInfinity, ValueOrigin.Computed, Freshness.Fresh, Strength.Weak, ValueFlags.AtLeast), one);
        // Exact 0 (tyres changed on this very lap) is a real value, not a lower bound.
        var now = new WheelAgeBasis(141, -1, 0);
        Assert.Equal(RangeCell.Known(0, 0, 0, ValueOrigin.Computed, Freshness.Fresh, Strength.Strong),
            RaceControlComposer.TireAge(new TireHistory { FrontLeft = now, FrontRight = now, RearLeft = now, RearRight = now }, 141, Freshness.Fresh));
    }

    [Fact]
    public void Tyre_age_formula_is_not_duplicated_in_the_composer()
    {
        // DL-025: 07 §5.4 has one implementation, HIST-02's TireReducer. The composer calls it and holds no copy: no
        // method of the Composition namespace takes a WheelAgeBasis or is named like the formula.
        var types = typeof(RaceControlComposer).Assembly.GetTypes()
            .Where(t => t.Namespace == "ApexHUD.Core.RaceControl.Composition").SelectMany(IlScanner.WithNested).Distinct().ToList();
        var methods = types.SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static
            | BindingFlags.Instance | BindingFlags.DeclaredOnly)).ToList();
        Assert.DoesNotContain(methods, m => m.GetParameters().Any(p => p.ParameterType == typeof(WheelAgeBasis)
            || p.ParameterType == typeof(WheelAgeBasis).MakeByRefType()));
        Assert.DoesNotContain(methods, m => m.Name.Contains("WheelAge", StringComparison.Ordinal));

        var problems = new List<string>();
        var uses = IlScanner.Uses(types, problems);
        Assert.Empty(problems);
        Assert.Contains(uses, u => u.Callee.DeclaringType == typeof(TireReducer) && u.Callee.Name == nameof(TireReducer.Age));
    }

    /// <summary>The tyre cell of entry 0 (team A, slot 3) of a folded HIST-02 history, live: <paramref name="lapsDone"/> laps at <paramref name="now"/>.</summary>
    private static (RangeCell Tyres, RowModel Row) FoldedTyres(Script s, double now, int lapsDone)
    {
        var h = s.Fold();
        var live = Fx.Live(now, (3, Fx.Car() with { LapCompleted = lapsDone })) with { Space = h.Timeline.Space };
        var row = Compose(live, h).Rows[0];
        Assert.Equal(Freshness.Fresh, row.Quality.Freshness);   // the live source is current: only the tyre basis is old
        return (row.TireAgeLaps, row);
    }

    [Fact]
    [Trait("Test", "SC-25")]
    public void Tyre_basis_from_before_a_restart_gap_is_unknown_until_the_return_lap_then_a_stale_range()
    {
        // HIST-02 race (lap k at 100·k s): 4 tyres seen at the stop after lap 100; ApexHUD off 10 550 → 30 550.
        var s = TyreRace.Build(105, 100);
        PitWall.Add(s, ObservationTests.M1, 0, 1, PitWall.Four, 10080);
        s.Gap(GapReason.ProcessRestart, 10550, 30550);

        // Back, no lap seen yet: the lap of the return is unknown → "?" (never 0, never the old exact age).
        var (before, _) = FoldedTyres(s, 30560, 305);
        Assert.Equal(RangeCell.Unknown, before);
        Assert.Equal(ValueFlags.None, before.Flags);   // the last stop is marked: nothing awaited

        // Lap 306 seen (305 done at the return), now 310 done: [310 − 305, 310 − 100] = 5–210, Stale (basis before the gap).
        s.Lap(3, 306, 30600, 100);
        var (range, _) = FoldedTyres(s, 31010, 310);
        Assert.Equal(RangeCell.Known(5, 5, 210, ValueOrigin.Computed, Freshness.Stale, Strength.Medium), range);
    }

    [Fact]
    [Trait("Test", "SC-25")]
    public void New_four_tyre_mark_after_the_gap_makes_the_tyre_age_exact_and_fresh_again()
    {
        var s = TyreRace.Build(105, 100);
        PitWall.Add(s, ObservationTests.M1, 0, 1, PitWall.Four, 10080);
        s.Gap(GapReason.ProcessRestart, 10550, 30550);
        s.Lap(3, 306, 30600, 100);
        TyreRace.Continue(s, 307, 315, (sc, visit, lap) => PitWall.Add(sc, ObservationTests.M2, 0, visit, PitWall.Four, 100 * lap + 75), 1, 310);

        // Visit 2 after lap 310 (31 020 … 31 070), after the gap: 315 − 310 = 5, exact, Fresh.
        var (tyres, _) = FoldedTyres(s, 31510, 315);
        Assert.Equal(RangeCell.Known(5, 5, 5, ValueOrigin.Computed, Freshness.Fresh, Strength.Strong), tyres);
    }

    [Fact]
    public void Short_gap_after_the_tyre_basis_makes_the_age_stale_without_inventing_a_change()
    {
        // 07 §13 П11 (з3): a 40 s reconnect on track neither creates a visit nor proves that tyres were kept. HIST-02 keeps
        // the age (105 − 100 = 5); the basis is older than the gap, so the cell is Stale, not current.
        var s = TyreRace.Build(105, 100);
        PitWall.Add(s, ObservationTests.M1, 0, 1, PitWall.Four, 10080);
        s.Gap(GapReason.Reconnect, 10320, 10360);
        var (gap, _) = FoldedTyres(s, 10510, 105);
        Assert.Equal(RangeCell.Known(5, 5, 5, ValueOrigin.Computed, Freshness.Stale, Strength.Strong), gap);

        // Control: the same race without the gap is exact and Fresh.
        var c = TyreRace.Build(105, 100);
        PitWall.Add(c, ObservationTests.M1, 0, 1, PitWall.Four, 10080);
        var (clean, _) = FoldedTyres(c, 10510, 105);
        Assert.Equal(RangeCell.Known(5, 5, 5, ValueOrigin.Computed, Freshness.Fresh, Strength.Strong), clean);
    }

    [Fact]
    public void Late_join_is_not_a_gap_for_the_tyre_basis()
    {
        // No visit, history from a late join with 50 laps done (LateJoin gap 0 → 5 000): "≥ 105 − 50 = 55" at lap 105,
        // Fresh — partial coverage is not a break of observation (06 §14.4).
        var s = new Script();
        s.Register(Script.TeamA, 5000);
        s.Gap(GapReason.LateJoin, 0, 5000);
        s.Results(1, (3, 50));
        TyreRace.Continue(s, 51, 105, null, 0);
        var (tyres, _) = FoldedTyres(s, 10510, 105);
        Assert.Equal(RangeCell.Known(55, 55, double.PositiveInfinity, ValueOrigin.Computed, Freshness.Fresh, Strength.Weak, ValueFlags.AtLeast), tyres);
    }

    [Fact]
    public void Summary_carries_own_entry_coverage_and_timeline_state()
    {
        var en = Fx.Entry(0) with { };
        var history = Fx.History(100, en, Fx.Entry(1)) with
        {
            OwnEntryId = 0,
            Watchlist = ImmutableHashSet.Create(1),
            Timeline = Fx.Timeline with { CoverageStartSessionTime = 12.5, Status = TimelineStatus.Recovered },
            Gaps = ImmutableList.Create(new GapPeriod(GapReason.LateJoin, 0, 12.5, 0, 0, 0, 1, 1)),
        };
        var live = Fx.Live(100, (Fx.SlotOf(0), Fx.Car() with { TrackClassPosition = 3 }), (Fx.SlotOf(1), Fx.Car()))
            with { TimeRemaining = ValueCell.Known(3600, ValueOrigin.Measured, Freshness.Fresh) };
        var frame = Compose(live, history);
        Assert.Equal(0, frame.Summary.OwnEntryId);
        Assert.Equal(Fx.OwnClass, frame.Summary.OwnClassId);
        Assert.Equal(ValueCell.Known(3, ValueOrigin.Computed, Freshness.Fresh), frame.Summary.OwnClassPosition);
        Assert.Equal(12.5, frame.Summary.CoverageStartSessionTime);
        Assert.Equal(0, frame.Summary.GapCount); // a late join is partial coverage, not a gap
        Assert.Equal(TimelineStatus.Recovered, frame.Summary.TimelineStatus);
        Assert.Equal(ValueCell.Known(3600, ValueOrigin.Measured, Freshness.Fresh), frame.Summary.TimeRemaining);
        Assert.True(frame.Rows[0].IsOwn);
        Assert.True(frame.Rows[1].IsWatched);
        Assert.False(frame.Rows[1].IsOwn);
    }
}
