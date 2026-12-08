using System.Collections.Immutable;
using ApexHUD.Core.Diagnostics;
using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.Telemetry;

namespace ApexHUD.Core.RaceControl.Strategy;

/// <summary>
/// Settings of the strategy thread (05 §8) and the user assumptions it uses. Cadences are design values of 05 §8 and
/// 04 §3 p.8, not measurements.
/// </summary>
public sealed record StrategySettings
{
    public static StrategySettings Default { get; } = new();

    /// <summary>ε≈ and the other display rules of 07 §13 П4 (a user setting, DL-023).</summary>
    public PositionRules Position { get; init; } = PositionRules.Default;
    /// <summary>Rules of 07 §13 П5–П11 (MATH-08).</summary>
    public StopsRules Stops { get; init; } = StopsRules.Default;
    public AlertSettings Alerts { get; init; } = AlertSettings.Default;
    /// <summary>
    /// Timed race: one more lap after zero (the existing setting <c>FuelTimedRaceExtraLap</c>). An assumption: the rule
    /// after zero is not in the SDK (07 §8.1, 07 §13 П3).
    /// </summary>
    public bool TimedRaceExtraLap { get; init; }
    /// <summary>
    /// The reserve m of 07 §5.1, laps: the existing fuel margin setting (<c>AppSettings.FuelSafetyMarginLaps</c>, the
    /// <see cref="FuelOptions.MarginLaps"/> FuelTracker uses for n_own). The host passes that setting (INT-01); the default
    /// is the one the telemetry pipeline gives FuelTracker (<see cref="BuildOptions.FuelMarginLaps"/>, the AppSettings
    /// default). Used by the fuel-save alert (DL-044); not a second reserve model.
    /// </summary>
    public double FuelMarginLaps { get; init; } = new BuildOptions().FuelMarginLaps;
    /// <summary>Debounce after a trigger (05 §8): 250 ms.</summary>
    public TimeSpan Debounce { get; init; } = TimeSpan.FromMilliseconds(250);
    /// <summary>A burst of triggers postpones the computation by at most this much (no starvation by a busy history).</summary>
    public TimeSpan MaxDebounce { get; init; } = TimeSpan.FromSeconds(1);
    /// <summary>At least this much between computations (05 §8, 04 §3 p.8): at most once a second.</summary>
    public TimeSpan MinInterval { get; init; } = TimeSpan.FromSeconds(1);
    /// <summary>Tick for the time to the end (05 §8): a computation when the session time moved; at most this often.</summary>
    public TimeSpan Tick { get; init; } = TimeSpan.FromSeconds(1);
}

/// <summary>Where E[S | type] of a future stop came from (07 §4.3, DL-067, DL-069).</summary>
public enum ExpectedStationarySource : byte
{
    /// <summary>No green stop of the type in the entry or the class: E[S] and E[L_stop] unknown.</summary>
    Unknown = 0,
    /// <summary>The entry's own median of its typical stops of the type (≥ 2 of them).</summary>
    Own = 1,
    /// <summary>
    /// The class median of the type: «по классу», not by this car. Its range is the σ̂ of the class stops of the type —
    /// the spread between cars — and is not narrowed by the car's own stop.
    /// </summary>
    Class = 2,
}

/// <summary>
/// E[S | type] of an entry's future stop as the pass used it (07 §4.3; DL-069: the origin is kept). <see cref="StopsOfType"/>
/// is n_тип — the stops in the sample E[S] was taken from (own stops of the type with ≥ 2 of them, else the comparable
/// stops of the type in the class); it caps the strength of E[L_stop]: 0 unknown, 1 at most weak, 2 at most medium.
/// Stops of the other type are never counted.
/// </summary>
public readonly record struct ExpectedStationaryOrigin(bool DriverChange, ExpectedStationarySource Source, int StopsOfType,
    double Median, double Sigma)
{
    public static ExpectedStationaryOrigin Unknown => new(false, ExpectedStationarySource.Unknown, 0, double.NaN, double.NaN);
}

/// <summary>Result of one strategy pass before alerts and explanations (05 §8).</summary>
public sealed record StrategyComputation
{
    /// <summary>Index = EntryId; null for entries that are not competitors or when nothing is known.</summary>
    public ImmutableArray<EntryStrategy?> Entries { get; init; } = ImmutableArray<EntryStrategy?>.Empty;
    /// <summary>07 §4.4 verdicts by (entry, visit) for the stationary alerts.</summary>
    public IReadOnlyDictionary<(int Entry, int Visit), StationaryVerdict> Verdicts { get; init; } =
        new Dictionary<(int, int), StationaryVerdict>();
    /// <summary>
    /// E[S | type] of each competitor's future stop by EntryId (07 §4.3, DL-069): type, own or class median, n_тип, median
    /// and σ̂. Internal state of the strategy model; the snapshot contract has no field for it (a CORE decision).
    /// </summary>
    public IReadOnlyDictionary<int, ExpectedStationaryOrigin> ExpectedStationary { get; init; } =
        new Dictionary<int, ExpectedStationaryOrigin>();
    public double SessionTime { get; init; } = double.NaN;
    /// <summary>
    /// The next planned stop of the own car for 07 §5.1 (DL-044): K_next and its mark from the stop model
    /// (<see cref="StopsModel.ForRival"/> over its own representative stints, П11 и, <see cref="PlannedStop.Of"/>);
    /// <see cref="PlannedStop.None"/> when there is no reliable plan — no own representative stints (a plan from other
    /// cars is not ours), the current stint start unobserved, the car on pit road or finished.
    /// </summary>
    public PlannedStop OwnPlannedStop { get; init; } = PlannedStop.None;
    /// <summary>Progress of the own car the plan was made from; NaN unknown.</summary>
    public double OwnProgress { get; init; } = double.NaN;
    /// <summary>The own car is on pit road (open visit or the live pit-road flag).</summary>
    public bool OwnOnPitRoad { get; init; }
}

/// <summary>
/// The pure part of a strategy pass. Must check <paramref name="cancellation"/> between participants (05 §8).
/// </summary>
public delegate StrategyComputation StrategyCompute(RaceHistoryState history, LiveRaceSample? live, StrategySettings settings,
    CancellationToken cancellation);

/// <summary>
/// One strategy pass (05 §8 "Входы → Выход"): from the immutable <see cref="RaceHistoryState"/> and
/// <see cref="LiveRaceSample"/> to <see cref="EntryStrategy"/> per entry — pace (07 §6), remaining stops and windows
/// (07 §5, MATH-01/MATH-08), expected stop loss and the remainder of the current visit (07 §4.3, §7, PIT-03) and the
/// net position (07 §7, <see cref="NetPositionModel"/>). Every formula lives in its model; this class only gathers the
/// inputs from the history. Decisions made here:
/// <list type="bullet">
/// <item>An open visit is the current pit, counted once (07 §13 case 1, П1): its remainder ρ while the exit is not
/// seen, and it ends the previous fuel stint like a normal stop — never also a future stop. The stops are counted from
/// p_out: the median exit point of the class while the exit is not seen.</item>
/// <item>K_fin of each car (07 §13 П9) in the MVP comes from the phase 2 <see cref="RaceEndModel"/> with the absolute
/// leader by progress (07 §8.1) and the current paces, without planned stops: the DES with stops is MATH-03 (Advanced).
/// Both limits set — whichever comes first, an assumption of the model (07 §13 П3).</item>
/// <item>A fuel stint whose start was not observed (late join, a process restart, 06 §14.4) has an age known only
/// from below: <see cref="NetPositionModel.WithUnknownUpperAge"/> — a range, never "0 stops"; unknown capacity → "?".</item>
/// <item>E[S | type] of a future stop (07 §4.3, DL-067): the type is that of the entry's last comparable stop, else
/// the prevailing type of the class (<see cref="PitAnomaly.FutureStopHasDriverChange"/>); stops with and without a
/// driver change never mix. The strength of E[L_stop] is the lesser of the one by class visits
/// (<see cref="PitLossModel.ExpectedStopLoss"/>) and the cap by n_тип, the stops in the sample of E[S | type]
/// (<see cref="TypeSampleLimit"/>, DL-069); the origin of E[S] is kept in <see cref="StrategyComputation.ExpectedStationary"/>.</item>
/// <item>Stints (07 §13 П6, П7, П10, П11; DL-069, DL-070 option A): a stop with a driver change closes a full stint
/// only when <see cref="PitAnomaly.StintAnomalyTest"/> confirms it against comparable stops of the class (the stops
/// with a driver change, itself included, with at least one other; else the stops without one) — the 30 s exemption
/// of the 07 §4.4 verdict is not a proof of the end of a full fuel stint; otherwise it is a stop of unknown purpose (П7).
/// Stops without a driver change keep their 07 §4.4 verdict. The one predicate serves every stint rule: the full
/// stints and the half-median (П6, П10), unknown purpose and the ages (П7) and representativeness (П11 а, е).</item>
/// <item>G: the live same-point gap; the class leader by progress has 0; when the live gap is unknown (e.g. out of the
/// world) — (P_leader − P)·P̂_leader, an estimate (07 §3.1), with the car's freshness.</item>
/// </list>
/// No IO, no shared state: safe on the strategy thread.
/// </summary>
public static class StrategyCalculator
{
    private sealed class Car
    {
        public required EntryHistory Entry;
        public LiveCarSample Live;
        public bool HasLive;
        public double Progress = double.NaN;
        public Freshness Freshness = Freshness.Lost;
        public PaceEstimate Pace;
        public double PaceCenter = double.NaN;
        public IReadOnlyList<StationaryVerdict> Verdicts = Array.Empty<StationaryVerdict>();
        /// <summary>Type of the future stop (07 §4.3, DL-067): with a driver change.</summary>
        public bool FutureDriverChange;
        /// <summary>The entry's typical stops of that type (07 §4.3 E[S_i | type]).</summary>
        public IReadOnlyList<double> TypicalStops = Array.Empty<double>();
        public List<CompletedStint> Stints = new();
        public bool FirstStintStartKnown = true;
        public PitVisit? OpenVisit;
        public bool InPit;
        public StintRecord? OpenStint;
        public double CurrentStintLaps = double.NaN;
        public double GapSeconds;
        public double LapsSinceGap = double.NaN;
        public bool StartUnobserved;
        public IReadOnlyList<double> FullStints = Array.Empty<double>();
    }

    private sealed class ClassData
    {
        public List<Car> Cars = new();
        /// <summary>S̃_c, σ̂_c of the stops without a driver change: the 07 §4.4 class baseline and E[S | without].</summary>
        public StationaryBaseline Baseline = StationaryBaseline.None;
        /// <summary>S̃_c, σ̂_c of the stops with a driver change: E[S | with] (07 §4.3, DL-067).</summary>
        public StationaryBaseline SwapBaseline = StationaryBaseline.None;
        public double MinLane = double.NaN;
        public double MedianExitPct = double.NaN;
        public double ReferencePass = double.NaN;
        public List<PitLossBreakdown> Breakdowns = new();
        public Dictionary<(int, int), PitLossBreakdown> BreakdownOf = new();
        public List<double> ClassFullStints = new();
        public double PaceMedian = double.NaN;
        public int LeaderIndex = -1;
    }

    /// <summary>The <see cref="StrategyCompute"/> of the engine.</summary>
    public static StrategyComputation Compute(RaceHistoryState history, LiveRaceSample? live, StrategySettings settings,
        CancellationToken cancellation)
    {
        var entries = new EntryStrategy?[history.Entries.Length];
        var verdicts = new Dictionary<(int, int), StationaryVerdict>();
        double now = live?.SessionTime ?? history.LastSessionTime;
        if (live is null || live.Session != SessionKind.Race || !double.IsFinite(live.SessionTime))
            return new StrategyComputation { Entries = entries.ToImmutableArray(), Verdicts = verdicts, SessionTime = now };

        var carIdxOf = new int[history.Entries.Length];
        Array.Fill(carIdxOf, -1);
        for (int idx = 0; idx < history.EntryIdByCarIdx.Length; idx++)
        {
            int id = history.EntryIdByCarIdx[idx];
            if (id >= 0 && id < carIdxOf.Length) carIdxOf[id] = idx;
        }

        // ---- participants by class
        var classes = new Dictionary<int, ClassData>();
        var cars = new List<Car>();
        foreach (var e in history.Entries)
        {
            cancellation.ThrowIfCancellationRequested();
            if (!IsCompetitor(e)) continue;
            var car = new Car { Entry = e };
            int idx = carIdxOf[e.EntryId];
            if (idx >= 0)
            {
                car.Live = live.CarAt(idx);
                car.HasLive = true;
            }
            car.Freshness = car.HasLive ? NetPositionModel.Worst(car.Live.Freshness, live.Freshness) : Freshness.Lost;
            car.Progress = car.HasLive && double.IsFinite(car.Live.Progress) ? car.Live.Progress : LastLap(e);
            if (!(car.HasLive && double.IsFinite(car.Live.Progress))) car.Freshness = NetPositionModel.Worst(car.Freshness, Freshness.Stale);
            car.Pace = PaceModel.ForEntry(e, car.Freshness);
            car.PaceCenter = car.Pace.Center;
            if (!classes.TryGetValue(e.Identity.ClassId, out var cd)) classes[e.Identity.ClassId] = cd = new ClassData();
            cd.Cars.Add(car);
            cars.Add(car);
        }

        // ---- class statistics (07 §4.3, §4.4, П5, П11 а)
        foreach (var cd in classes.Values)
        {
            cancellation.ThrowIfCancellationRequested();
            var classEntries = new List<EntryHistory>(cd.Cars.Count);
            foreach (var c in cd.Cars) classEntries.Add(c.Entry);
            // 07 §4.4: the class baseline of the anomaly test is the stops without a driver change (a change of at least
            // 30 s is never an anomaly); 07 §4.3, DL-067: each type has its own class baseline for E[S | type].
            cd.Baseline = PitAnomaly.ClassBaseline(classEntries, driverChange: false);
            cd.SwapBaseline = PitAnomaly.ClassBaseline(classEntries, driverChange: true);
            var lanes = new List<double>();
            var exits = new List<double>();
            var refs = new List<double>();
            var paces = new List<double>();
            foreach (var c in cd.Cars)
            {
                if (double.IsFinite(c.PaceCenter)) paces.Add(c.PaceCenter);
                foreach (var v in c.Entry.Visits)
                {
                    if (v.End != VisitEnd.Completed) continue;
                    if (v.Kind == VisitKind.Stop && double.IsFinite(v.LaneSeconds) && v.LaneSeconds > 0) lanes.Add(v.LaneSeconds);
                    if (double.IsFinite(v.ExitLapPct)) exits.Add(v.ExitLapPct);
                    if (double.IsFinite(v.ReferencePassSeconds) && v.ReferencePassSeconds > 0) refs.Add(v.ReferencePassSeconds);
                }
            }
            foreach (double l in lanes) cd.MinLane = double.IsNaN(cd.MinLane) ? l : Math.Min(cd.MinLane, l);
            cd.MedianExitPct = PaceModel.Median(exits);
            cd.ReferencePass = PitLossModel.ClassReference(refs);
            cd.PaceMedian = PaceModel.Median(paces);

            // Leader of the class by progress (07 §2.2): its G is 0.
            for (int k = 0; k < cd.Cars.Count; k++)
            {
                double p = cd.Cars[k].Progress;
                if (double.IsFinite(p) && (cd.LeaderIndex < 0 || p > cd.Cars[cd.LeaderIndex].Progress)) cd.LeaderIndex = k;
            }

            foreach (var c in cd.Cars)
            {
                cancellation.ThrowIfCancellationRequested();   // between participants
                if (!double.IsFinite(c.PaceCenter)) c.PaceCenter = cd.PaceMedian;
                if (!double.IsFinite(c.PaceCenter) && c.HasLive && c.Live.LastLapTime > 0) c.PaceCenter = c.Live.LastLapTime;
                c.Verdicts = PitAnomaly.Classify(c.Entry, cd.Baseline);
                foreach (var v in c.Verdicts) verdicts[(c.Entry.EntryId, v.VisitNumber)] = v;
                // 07 §4.3, DL-067: the type of the future stop and the entry's typical stops of that type only.
                c.FutureDriverChange = PitAnomaly.FutureStopHasDriverChange(c.Entry, classEntries);
                c.TypicalStops = PitAnomaly.TypicalStops(c.Entry, c.Verdicts, c.FutureDriverChange);
                PrepareStints(c, history, live.SessionTime, classEntries);
                var analysis = StopsModel.Analyze(RivalInput(c, cd, double.NaN, Array.Empty<double>(), Array.Empty<double>()), settings.Stops);
                c.FullStints = analysis.FullStints;
                cd.ClassFullStints.AddRange(analysis.FullStints);

                foreach (var v in c.Entry.Visits)
                {
                    if (v.Kind != VisitKind.Stop || v.End != VisitEnd.Completed) continue;
                    var b = PitLossModel.Breakdown(v, VisitProgress(v.EntryLap, v.EntryLapPct), VisitProgress(v.ExitLap, v.ExitLapPct),
                        c.Entry.Laps, c.PaceCenter, cd.ReferencePass);
                    cd.Breakdowns.Add(b);
                    cd.BreakdownOf[(c.Entry.EntryId, v.VisitNumber)] = b;
                }
            }
        }

        // ---- race end: K_fin per car (07 §13 П9) from RaceEndModel (MVP: without planned stops)
        double leaderFinish = LeaderFinishSeconds(cars, live, settings);
        bool afterCheckered = live.Phase is RacePhase.Checkered or RacePhase.CoolDown;

        var inputs = new List<NetTimeInput>(cars.Count);
        var stopsOf = new Dictionary<int, StopsEstimate>();
        var lossOf = new Dictionary<int, RangeCell>();
        var expected = new Dictionary<int, ExpectedStationaryOrigin>();
        var rhoOf = new Dictionary<int, RangeCell>();
        var ownPlannedStop = PlannedStop.None;
        double ownProgress = double.NaN;
        bool ownOnPitRoad = false;
        foreach (var (classId, cd) in classes)
        {
            var crossings = new (int, double)[cd.Cars.Count];
            for (int k = 0; k < cd.Cars.Count; k++) crossings[k] = NetPositionModel.LastReliableCrossing(cd.Cars[k].Entry);
            var tie = NetPositionModel.TieOrders(crossings);

            for (int k = 0; k < cd.Cars.Count; k++)
            {
                cancellation.ThrowIfCancellationRequested();   // between participants (05 §8)
                var c = cd.Cars[k];
                var e = c.Entry;
                bool finished = afterCheckered || e.Status == EntryStatus.Finished;

                // E[S | type], E[L_stop], E[LL] (07 §4.3, DL-067): the entry's median of its typical stops of the type of
                // its future stop, with < 2 of them the class median of that type; the types never mix, and no stop of
                // the type in the entry or the class leaves E[S] — and E[L_stop] — unknown.
                var expS = PitLossModel.ExpectedStationary(c.TypicalStops, c.FutureDriverChange ? cd.SwapBaseline : cd.Baseline);
                // DL-069: n_тип is the size of the sample E[S] came from (expS.Count: the own stops of the type or the class
                // stops of the type — never the other type); it caps the strength by class visits.
                expected[e.EntryId] = expS.IsKnown
                    ? new ExpectedStationaryOrigin(c.FutureDriverChange,
                        c.TypicalStops.Count >= PitLossModel.MinOwnStopsForExpected ? ExpectedStationarySource.Own : ExpectedStationarySource.Class,
                        expS.Count, expS.Median, double.IsFinite(expS.Sigma) ? expS.Sigma : 0)
                    : ExpectedStationaryOrigin.Unknown with { DriverChange = c.FutureDriverChange };
                var loss = PitLossModel.ExpectedStopLoss(cd.Breakdowns, expS, c.Freshness);
                if (loss.IsKnown) loss = loss with { Strength = NetPositionModel.Weakest(loss.Strength, TypeSampleLimit(expS.Count)) };
                lossOf[e.EntryId] = loss;

                // Stops (07 §5, MATH-01/MATH-08) from p_out while in the pit (П1)
                double stopsProgress = c.InPit ? ExpectedExit(c.OpenVisit!, cd) : c.Progress;
                double kFin = FinishLap(c, leaderFinish);
                double distance = double.IsFinite(kFin) && double.IsFinite(stopsProgress) ? Math.Max(0, kFin - stopsProgress) : double.NaN;
                StopsEstimate stops;
                if (finished)
                    stops = new StopsEstimate { StopsRemaining = RangeCell.Known(0, 0, 0, ValueOrigin.Computed, c.Freshness, Strength.Strong) };
                else
                {
                    var input = RivalInput(c, cd, distance, SameModel(cd, c), cd.ClassFullStints) with { Progress = stopsProgress };
                    bool own = history.OwnEntryId == e.EntryId;
                    stops = own
                        ? StopsModel.ForOwnCar(live.OwnFuel, input, settings.Stops)
                        : StopsModel.ForRival(input, settings.Stops);
                    bool ownFuel = stops.Basis == StopsBasis.OwnFuel;
                    if (own)
                    {
                        // 07 §5.1, DL-044: K_next of the fuel-save alert — the planned stops of the existing stop model
                        // (П11 и) over the own representative stints; the fuel values stay those of FuelTracker.
                        ownProgress = c.Progress;
                        ownOnPitRoad = c.InPit || (c.HasLive && c.Live.OnPitRoad);
                        if (ownFuel && !ownOnPitRoad && !c.StartUnobserved)
                        {
                            var plan = StopsModel.ForRival(input, settings.Stops);
                            ownPlannedStop = PlannedStop.Of(plan, stopsProgress);
                        }
                    }
                    if (!ownFuel && c.StartUnobserved)
                        stops = NetPositionModel.WithUnknownUpperAge(stops, c.CurrentStintLaps, stopsProgress, distance, settings.Stops);
                }
                stopsOf[e.EntryId] = stops;

                // ρ of the current visit (07 §7, case 2)
                var rho = RangeCell.Unknown;
                if (c.InPit && !finished)
                {
                    var lane = PitLossModel.ExpectedLaneLoss(cd.Breakdowns, expS, c.Freshness);
                    var v = c.OpenVisit!;
                    rho = PitLossModel.CurrentVisitRemainder(live.SessionTime, v.EntryTime, c.Progress,
                        VisitProgress(v.EntryLap, v.EntryLapPct), stopsProgress, cd.ReferencePass, lane);
                }
                rhoOf[e.EntryId] = rho;

                inputs.Add(new NetTimeInput
                {
                    Id = e.EntryId,
                    ClassId = classId,
                    Gap = Gap(c, cd, live.SessionTime),
                    Stops = stops.StopsRemaining,
                    StopLoss = loss,
                    OnPitRoad = c.InPit && !finished,
                    Remainder = rho,
                    TieOrder = tie[k],
                    Freshness = c.Freshness,
                });
            }
        }

        var ranked = NetPositionModel.Rank(inputs, settings.Position, live.Phase == RacePhase.Caution, cancellation);
        var byId = new Dictionary<int, Car>(cars.Count);
        foreach (var c in cars) byId[c.Entry.EntryId] = c;
        foreach (var r in ranked)
        {
            var car = byId[r.Id];
            var e = car.Entry;
            var stops = stopsOf[e.EntryId];
            var lastLoss = new PitLossBreakdown();
            var lastStop = LastCompletedStop(e);
            if (lastStop is not null && classes[e.Identity.ClassId].BreakdownOf.TryGetValue((e.EntryId, lastStop.VisitNumber), out var b)) lastLoss = b;
            double typicalMedian = PaceModel.Median(car.TypicalStops);   // of the type of the future stop (07 §4.3)
            StationaryVerdict? lastVerdict = car.Verdicts.Count > 0 ? car.Verdicts[^1] : null;
            entries[e.EntryId] = new EntryStrategy
            {
                EntryId = e.EntryId,
                NetPosition = r.Position,
                NetGap = r.NetGap,
                StopsRemaining = stops.StopsRemaining,
                PitWindowLaps = stops.PitWindowLaps,
                StintCapacity = stops.StintCapacity,
                ExpectedStopLoss = lossOf[e.EntryId],
                CurrentVisitRemainder = rhoOf[e.EntryId],
                Pace = car.Pace,
                LastVisitLoss = lastLoss,
                TypicalStationary = double.IsFinite(typicalMedian)
                    ? ValueCell.Known(typicalMedian, ValueOrigin.Computed, car.Freshness)
                    : ValueCell.Unknown,
                StationaryAnomaly = lastVerdict is { IsAnomaly: true },
            };
        }
        return new StrategyComputation
        {
            Entries = entries.ToImmutableArray(), Verdicts = verdicts, SessionTime = live.SessionTime,
            OwnPlannedStop = ownPlannedStop, OwnProgress = ownProgress, OwnOnPitRoad = ownOnPitRoad,
            ExpectedStationary = expected,
        };
    }

    /// <summary>
    /// Cap on the strength of E[L_stop] by n_тип, the stops in the sample of E[S | type] (07 §4.3, §9; decision of the
    /// user DL-069): 0 — none (E[S] unknown); 1 — at most weak; 2 — at most medium; ≥ 3 — no cap (strong if the class
    /// visits allow it). Only stops of the type of the future stop count.
    /// </summary>
    public static Strength TypeSampleLimit(int stopsOfType) => stopsOfType switch
    {
        <= 0 => Strength.None,
        1 => Strength.Weak,
        2 => Strength.Medium,
        _ => Strength.Strong,
    };

    // ------------------------------------------------------------------ inputs of one car

    /// <summary>A competitor: not the pace car, not a spectator, not an entry that left the session.</summary>
    public static bool IsCompetitor(EntryHistory e) =>
        e.Status != EntryStatus.Left && !e.Identity.IsPaceCar && !e.Identity.IsSpectator;

    /// <summary>
    /// Completed stints with the current pit counted once (07 §13 П1): the stint that the open visit ended is a
    /// normal-stop stint (a done stop, a refuel boundary), the age counts from p_out (0 while still in the pit).
    /// Open-stint age, gaps in it (П11 з) and whether its start was observed (06 §14.4). A stint end is anomalous by
    /// <see cref="PitAnomaly.StintAnomalyTest"/> (П6 with DL-069): a stop with a driver change only closes a full stint
    /// when comparable stops of the class confirm it.
    /// </summary>
    private static void PrepareStints(Car c, RaceHistoryState h, double now, IReadOnlyList<EntryHistory> classEntries)
    {
        var e = c.Entry;
        var stints = StopsModel.CompletedStintsFrom(e, PitAnomaly.StintAnomalyTest(e, c.Verdicts, classEntries), out bool firstKnown, h.Gaps);
        c.Stints = new List<CompletedStint>(stints);
        c.FirstStintStartKnown = firstKnown;

        PitVisit? open = null;
        foreach (var v in e.Visits)
            if (v.End == VisitEnd.Open && (open is null || v.VisitNumber > open.VisitNumber)) open = v;
        c.OpenVisit = open;
        c.InPit = open is not null && !double.IsFinite(open.ExitTime);

        // П1: the stint ended by the open visit is a done stop. CompletedStintsFrom keeps every stint except a last
        // open one, so a stint with an end visit has the same index in both lists. A stint whose end was not seen
        // (PartialEnd) stays a stop of unknown purpose.
        if (open is not null)
            for (int s = 0; s < e.Stints.Count && s < c.Stints.Count; s++)
                if (e.Stints[s].EndVisit == open.VisitNumber && (e.Stints[s].Coverage & CoverageFlags.PartialEnd) == 0
                    && c.Stints[s].End == StintEndKind.Unknown)
                    c.Stints[s] = c.Stints[s] with { End = StintEndKind.NormalStop };

        StintRecord? openStint = !e.Stints.IsEmpty && e.Stints[^1].EndVisit <= 0 && double.IsNaN(e.Stints[^1].EndTime)
            && (e.Stints[^1].Coverage & CoverageFlags.PartialEnd) == 0 ? e.Stints[^1] : null;
        c.OpenStint = openStint;

        if (c.InPit) c.CurrentStintLaps = 0;   // П1: the new stint begins at p_out
        else if (openStint is not null && double.IsFinite(c.Progress))
        {
            double start = StintStartProgress(e, openStint);
            c.CurrentStintLaps = double.IsFinite(start) ? Math.Max(0, c.Progress - start) : double.NaN;
            c.StartUnobserved = (openStint.Coverage & CoverageFlags.PartialStart) != 0
                || (e.Stints.Count == 1 && (e.Coverage.Flags & CoverageFlags.PartialStart) != 0);

            // П11 (з): the longest gap touching the open stint and the laps since its end.
            double from = double.IsFinite(openStint.StartTime) ? openStint.StartTime : double.NegativeInfinity;
            double longest = 0, gapEnd = double.NaN;
            foreach (var g in h.Gaps)
            {
                double to = double.IsFinite(g.To) ? g.To : double.PositiveInfinity;
                if (to < from || g.From > now) continue;
                double length = double.IsFinite(g.To) && double.IsFinite(g.From) ? g.To - g.From : double.NaN;
                if (double.IsNaN(length)) { longest = double.NaN; gapEnd = to; break; }
                if (length > longest) { longest = length; gapEnd = g.To; }
            }
            c.GapSeconds = longest;
            if (!(longest == 0))
            {
                double since = 0;
                if (double.IsFinite(gapEnd))
                    foreach (var lap in e.Laps)
                        if (double.IsFinite(lap.CrossingTime) && lap.CrossingTime > gapEnd)
                        {
                            since = Math.Max(0, c.Progress - lap.LapNumber);   // the gap may have ended just before it: widest
                            break;
                        }
                c.LapsSinceGap = since;
            }
        }
    }

    private static RivalStopsInput RivalInput(Car c, ClassData cd, double distance, IReadOnlyList<double> sameModel, IReadOnlyList<double> classStints) => new()
    {
        Stints = c.Stints,
        FirstStintStartKnown = c.FirstStintStartKnown,
        CurrentStintLaps = c.CurrentStintLaps,
        CurrentGapSeconds = c.GapSeconds,
        LapsSinceCurrentGap = c.LapsSinceGap,
        MinLaneSeconds = cd.MinLane,
        Progress = c.Progress,
        DistanceToFinish = distance,
        SameModelFullStints = sameModel,
        ClassFullStints = classStints,
        Freshness = c.Freshness,
    };

    /// <summary>Representative stints of the class cars of the same model (07 §5.2, П5).</summary>
    private static IReadOnlyList<double> SameModel(ClassData cd, Car c)
    {
        var list = new List<double>();
        foreach (var other in cd.Cars)
            if (other.Entry.Identity.CarId == c.Entry.Identity.CarId) list.AddRange(other.FullStints);
        return list;
    }

    /// <summary>
    /// Progress where a stint began, on the 07 §2.1 scale: the exit of its start visit; else its start lap — after a
    /// visit that is the visit's CarIdxLap, taken at the start of that lap, CarIdxLap − 1 (<see cref="VisitProgress"/>
    /// with fraction 0: the exit fraction is unknown, the earliest point gives the widest age); without a start visit (race start, late join,
    /// PartialStart after a gap or a restart: "first lap seen after it minus 1", 05 §7.3) it already counts completed
    /// laps and is taken as is; else the race start.
    /// </summary>
    private static double StintStartProgress(EntryHistory e, StintRecord stint)
    {
        if (stint.StartVisit > 0)
        {
            foreach (var v in e.Visits)
                if (v.VisitNumber == stint.StartVisit)
                {
                    double p = VisitProgress(v.ExitLap, v.ExitLapPct);
                    if (double.IsFinite(p)) return p;
                    break;
                }
            return VisitProgress(stint.StartLap, 0);
        }
        return stint.StartLap >= 0 ? stint.StartLap : 0;
    }

    /// <summary>p_out of the open visit: the seen exit, otherwise the median exit point of the class after p_in (П1).</summary>
    private static double ExpectedExit(PitVisit v, ClassData cd)
    {
        double seen = VisitProgress(v.ExitLap, v.ExitLapPct);
        if (double.IsFinite(seen)) return seen;
        double pIn = VisitProgress(v.EntryLap, v.EntryLapPct);
        if (!double.IsFinite(pIn) || !double.IsFinite(cd.MedianExitPct)) return double.NaN;
        double pOut = Math.Floor(pIn) + cd.MedianExitPct;
        return pOut > pIn ? pOut : pOut + 1;
    }

    /// <summary>
    /// Progress on the 07 §2.1 scale (P = laps completed + lap fraction) of a visit mark. <see cref="PitVisit.EntryLap"/>,
    /// <see cref="PitVisit.ExitLap"/> and <see cref="StintRecord.StartLap"/> of a stint that began at a visit are the
    /// CarIdxLap of PitStateTracker (the lap being driven, RaceEventExtractor.CleanPass), one more than the laps
    /// completed, so P = CarIdxLap − 1 + fraction (DL-048, results/qa04-findings.md §2). The only conversion of a visit
    /// lap in the strategy; NaN when the lap (−1) or the fraction is unknown.
    /// </summary>
    public static double VisitProgress(int carIdxLap, double pct) =>
        carIdxLap >= 0 && double.IsFinite(pct) ? carIdxLap - 1 + pct : double.NaN;

    private static double LastLap(EntryHistory e)
    {
        int lap = e.Laps.IsEmpty ? e.Coverage.StartLap : e.Laps[^1].LapNumber;
        return lap >= 0 ? lap : double.NaN;
    }

    private static PitVisit? LastCompletedStop(EntryHistory e)
    {
        PitVisit? last = null;
        foreach (var v in e.Visits)
            if (v.Kind == VisitKind.Stop && v.End == VisitEnd.Completed && (last is null || v.VisitNumber > last.VisitNumber)) last = v;
        return last;
    }

    /// <summary>G (07 §3.1): live gap; 0 for the class leader; otherwise (P_leader − P)·P̂_leader as an estimate.</summary>
    private static double Gap(Car c, ClassData cd, double now)
    {
        if (cd.LeaderIndex >= 0 && ReferenceEquals(cd.Cars[cd.LeaderIndex], c)) return 0;
        if (c.HasLive && double.IsFinite(c.Live.GapToClassLeader) && c.Live.GapToClassLeader >= 0) return c.Live.GapToClassLeader;
        if (cd.LeaderIndex < 0) return double.NaN;
        var leader = cd.Cars[cd.LeaderIndex];
        var g = PositionModel.SameSpotGap(now, leader.Progress, c.Progress, _ => double.NaN, leader.PaceCenter);
        return g.Seconds.IsKnown ? g.Seconds.Value : double.NaN;
    }

    // ------------------------------------------------------------------ race end (MVP)

    /// <summary>
    /// Seconds until the absolute leader by progress (07 §8.1, 07 §13 case 3) takes the checkered flag, by the phase 2
    /// <see cref="RaceEndModel"/>; NaN when the limit or the leader's pace is unknown.
    /// </summary>
    private static double LeaderFinishSeconds(List<Car> cars, LiveRaceSample live, StrategySettings settings)
    {
        Car? leader = null;
        foreach (var c in cars)
            if (c.HasLive && double.IsFinite(c.Live.Progress) && (leader is null || c.Live.Progress > leader.Live.Progress)) leader = c;
        if (leader is null || !(leader.PaceCenter > 0)) return double.NaN;
        double fracLeft = 1.0 - (leader.Progress - Math.Floor(leader.Progress));
        double byLaps = double.NaN, byTime = double.NaN;
        if (live.LapsRemaining.IsKnown && live.EndRule is RaceEndRule.Laps or RaceEndRule.LapsOrTime or RaceEndRule.Unknown)
            byLaps = RaceEndModel.LeaderFinishLaps((int)Math.Round(live.LapsRemaining.Value), fracLeft, leader.PaceCenter);
        if (live.TimeRemaining.IsKnown && live.EndRule is RaceEndRule.Time or RaceEndRule.LapsOrTime or RaceEndRule.Unknown)
            byTime = RaceEndModel.LeaderFinishTimed(Math.Max(0, live.TimeRemaining.Value), fracLeft, leader.PaceCenter, settings.TimedRaceExtraLap);
        if (double.IsFinite(byLaps) && double.IsFinite(byTime)) return Math.Min(byLaps, byTime);   // П3: assumption of the model
        return double.IsFinite(byLaps) ? byLaps : byTime;
    }

    /// <summary>K_fin of a car: its first line crossing after the leader's checkered flag (RaceEndModel.PlayerLapsUntil).</summary>
    private static double FinishLap(Car c, double leaderFinish)
    {
        if (!double.IsFinite(leaderFinish) || !double.IsFinite(c.Progress) || !(c.PaceCenter > 0)) return double.NaN;
        double fracLeft = 1.0 - (c.Progress - Math.Floor(c.Progress));
        return c.Progress + RaceEndModel.PlayerLapsUntil(leaderFinish, fracLeft, c.PaceCenter);
    }
}

/// <summary>
/// When to compute (05 §8): a trigger starts a trailing debounce of <see cref="StrategySettings.Debounce"/>, a burst
/// postpones it by at most <see cref="StrategySettings.MaxDebounce"/>, and two starts are at least
/// <see cref="StrategySettings.MinInterval"/> apart. Without a trigger a tick (session time moved) computes every
/// <see cref="StrategySettings.Tick"/>. Times are seconds of a monotonic clock. Not thread-safe: the strategy thread only.
/// </summary>
public sealed class StrategySchedule
{
    private bool _pending;
    private double _firstTrigger, _lastTrigger;
    private double _lastStart = double.NegativeInfinity;

    public StrategySchedule(StrategySettings settings) => Settings = settings;

    public StrategySettings Settings { get; set; }
    public bool Pending => _pending;
    public double LastStart => _lastStart;

    public void Trigger(double now)
    {
        if (!_pending)
        {
            _pending = true;
            _firstTrigger = now;
        }
        _lastTrigger = now;
    }

    /// <summary>Earliest start time; +∞ when nothing is due. <paramref name="tickWanted"/>: the session time moved since the last start.</summary>
    public double DueAt(bool tickWanted)
    {
        double min = _lastStart + Settings.MinInterval.TotalSeconds;
        if (_pending)
        {
            double debounced = Math.Min(_lastTrigger + Settings.Debounce.TotalSeconds, _firstTrigger + Settings.MaxDebounce.TotalSeconds);
            return Math.Max(debounced, min);
        }
        if (tickWanted) return Math.Max(_lastStart + Settings.Tick.TotalSeconds, min);
        return double.PositiveInfinity;
    }

    public void Started(double now)
    {
        _pending = false;
        _lastStart = now;
    }
}

/// <summary>
/// The strategy thread "ApexHUD-Strategy" (05 §2, §8): BelowNormal, recomputes from the immutable history and the
/// latest live sample — never per telemetry frame (04 §3 p.8): after a trigger (a new history version, a settings or
/// assumption change) with a 250 ms debounce, at most once a second, plus a 1 Hz tick while the session time moves.
/// A new trigger cancels the running pass (the token is checked between participants); a pass that fails leaves the
/// previous snapshot published with <see cref="StrategySnapshot.IsStale"/> = true and logs with a rate limit (05 §13,
/// AC-M-17). Each published snapshot carries the alerts (04 §7.4, <see cref="AlertTracker"/>) and the explanations
/// (07 §10, <see cref="Explanations"/>). The history subscriber only sets a flag and wakes the thread (05 §12).
/// No file or network IO; the application log is written only on a failure, rate-limited.
/// </summary>
public sealed class StrategyEngine : IStrategyView, IDisposable
{
    private const int MaxConsecutiveCancels = 3;

    private readonly IHistoryView _history;
    private readonly ILiveRaceSampleView _live;
    private readonly StrategyCompute _compute;
    private readonly TimeProvider _time;
    private readonly Action<string, Exception> _logError;
    private readonly AutoResetEvent _wake = new(false);
    private readonly AlertTracker _alerts;
    private readonly StrategySchedule _schedule;
    private StrategySettings _settings;
    private StrategySnapshot? _current;
    private Thread? _thread;
    private volatile bool _stopping;
    private int _triggers;
    private int _seenTriggers;
    private CancellationTokenSource? _running;
    private int _consecutiveCancels;
    private long _version;
    private double _lastLiveTime = double.NaN;
    private ImmutableArray<EntryStrategy?> _explainBase;
    private long _explainBaseSeq;
    private ImmutableArray<ChangeExplanation> _lastExplanations = ImmutableArray<ChangeExplanation>.Empty;
    private Guid _timelineId;

    private int _started, _published, _cancelled, _failed;
    private readonly DurationWindow _passTimes = new(); // the strategy thread writes, diagnostics read

    public StrategyEngine(IHistoryView history, ILiveRaceSampleView live, StrategySettings? settings = null,
        TimeProvider? time = null, StrategyCompute? compute = null, Action<string, Exception>? logError = null)
    {
        _history = history;
        _live = live;
        _settings = settings ?? StrategySettings.Default;
        _time = time ?? TimeProvider.System;
        _compute = compute ?? StrategyCalculator.Compute;
        _logError = logError ?? ((message, ex) => Log.Error("Strategy", message, ex));
        _alerts = new AlertTracker(_settings.Alerts);
        _schedule = new StrategySchedule(_settings);
        _history.VersionChanged += OnHistoryVersion;
        Trigger();   // the first computation as soon as the debounce allows
    }

    /// <summary>Latest snapshot (05 §12); null until the first computation. Read with Volatile.Read.</summary>
    public StrategySnapshot? Current => Volatile.Read(ref _current);

    /// <summary>Computations started / published / cancelled by a new trigger / failed.</summary>
    public int ComputationsStarted => Volatile.Read(ref _started);
    public int SnapshotsPublished => Volatile.Read(ref _published);
    public int ComputationsCancelled => Volatile.Read(ref _cancelled);
    public int ComputationsFailed => Volatile.Read(ref _failed);

    /// <summary>
    /// Duration of a strategy pass (11 B-07), p50 / p99 of the last <see cref="DurationWindow.DefaultCapacity"/> published
    /// passes (INT-03, INT-08-f2, DL-054): measured on the strategy thread from the computation to the finished snapshot
    /// (a cancelled or failed pass is counted, not timed); percentiles computed on the reader's thread (diagnostics).
    /// <see cref="DurationStats.None"/> before the first published pass. Only a measurement: the pass itself is unchanged.
    /// </summary>
    public DurationStats PassTimes => _passTimes.Read();

    /// <summary>Assumptions and rules (ε≈ etc.). A change is a trigger (05 §8 "изменение допущений").</summary>
    public StrategySettings Settings
    {
        get => Volatile.Read(ref _settings);
        set
        {
            Volatile.Write(ref _settings, value ?? StrategySettings.Default);
            Trigger();
        }
    }

    /// <summary>Starts the thread "ApexHUD-Strategy" (BelowNormal, background).</summary>
    public void Start()
    {
        if (_thread is not null) return;
        _thread = new Thread(Loop) { IsBackground = true, Name = "ApexHUD-Strategy", Priority = ThreadPriority.BelowNormal };
        _thread.Start();
    }

    /// <summary>A trigger from any thread: only a counter, a cancel of the running pass and a wake (05 §12).</summary>
    public void Trigger()
    {
        Interlocked.Increment(ref _triggers);
        if (Volatile.Read(ref _consecutiveCancels) < MaxConsecutiveCancels)
        {
            try { Volatile.Read(ref _running)?.Cancel(); }
            catch (ObjectDisposedException) { }
        }
        try { _wake.Set(); }
        catch (ObjectDisposedException) { }
    }

    private void OnHistoryVersion(long version) => Trigger();

    /// <summary>
    /// One step of the loop: notices triggers, and when a computation is due runs it on the calling thread. Returns the
    /// seconds until the next due time (+∞ when nothing is due). The thread calls this; tests may call it directly with
    /// a manual <see cref="TimeProvider"/>.
    /// </summary>
    public double Step()
    {
        var settings = Settings;
        _schedule.Settings = settings;
        _alerts.Settings = settings.Alerts;
        double now = Now();
        int triggers = Volatile.Read(ref _triggers);
        if (triggers != _seenTriggers)
        {
            _seenTriggers = triggers;
            _schedule.Trigger(now);
        }
        var live = _live.Current;
        bool tick = live is not null && double.IsFinite(live.SessionTime) && !live.SessionTime.Equals(_lastLiveTime);
        double due = _schedule.DueAt(tick);
        if (now + 1e-9 < due) return due - now;

        _schedule.Started(now);
        RunOnce(settings);
        return _schedule.DueAt(false) - Now();
    }

    private double Now() => _time.GetTimestamp() / (double)_time.TimestampFrequency;

    private void RunOnce(StrategySettings settings)
    {
        Interlocked.Increment(ref _started);
        var history = _history.Current;
        long historyVersion = _history.Version;
        var live = _live.Current;
        _lastLiveTime = live?.SessionTime ?? double.NaN;
        var cts = new CancellationTokenSource();
        Volatile.Write(ref _running, cts);
        // A trigger that arrived after the step noticed the counter but before the source existed must still cancel.
        if (Volatile.Read(ref _triggers) != _seenTriggers && _consecutiveCancels < MaxConsecutiveCancels) cts.Cancel();
        try
        {
            long passStarted = System.Diagnostics.Stopwatch.GetTimestamp();
            var computation = _compute(history, live, settings, cts.Token);
            cts.Token.ThrowIfCancellationRequested();
            var snapshot = Finish(history, historyVersion, live, computation, settings, cts.Token);
            _passTimes.AddSince(passStarted);
            Volatile.Write(ref _current, snapshot);
            Interlocked.Increment(ref _published);
            Volatile.Write(ref _consecutiveCancels, 0);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            Interlocked.Increment(ref _cancelled);
            Interlocked.Increment(ref _consecutiveCancels);
            // The trigger that cancelled is pending: the next pass follows after the debounce.
            int triggers = Volatile.Read(ref _triggers);
            _seenTriggers = triggers;
            _schedule.Trigger(Now());
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref _failed);
            Volatile.Write(ref _consecutiveCancels, 0);
            try { _logError("strategy pass failed; the previous snapshot is kept as stale", ex); }
            catch { /* logging never breaks the thread */ }
            PublishStale(historyVersion);
        }
        finally
        {
            Volatile.Write(ref _running, null);
            cts.Dispose();
        }
    }

    /// <summary>05 §8 "Ошибка": the previous snapshot stays, marked stale (an empty stale one when there was none).</summary>
    private void PublishStale(long historyVersion)
    {
        var prev = Volatile.Read(ref _current);
        var stale = prev is null
            ? new StrategySnapshot { Version = ++_version, HistoryVersion = historyVersion, IsStale = true }
            : prev with { IsStale = true };
        Volatile.Write(ref _current, stale);
    }

    private StrategySnapshot Finish(RaceHistoryState history, long historyVersion, LiveRaceSample? live, StrategyComputation computation,
        StrategySettings settings, CancellationToken cancellation)
    {
        if (history.Timeline.TimelineId != _timelineId)
        {
            _timelineId = history.Timeline.TimelineId;
            _alerts.Reset();
            _explainBase = default;
            _explainBaseSeq = 0;
            _lastExplanations = ImmutableArray<ChangeExplanation>.Empty;
        }
        var prev = Volatile.Read(ref _current);
        int own = history.OwnEntryId ?? -1;

        // 07 §10: against the base; the base moves when something significant was explained.
        var explanations = _lastExplanations;
        if (_explainBase.IsDefault || own < 0) _explainBase = computation.Entries;
        else
        {
            var fresh = Explanations.Explain(_explainBase, computation.Entries, own, Explanations.CompletedStopsSince(history, _explainBaseSeq));
            if (fresh.Length > 0)
            {
                explanations = fresh;
                _lastExplanations = fresh;
                _explainBase = computation.Entries;
                _explainBaseSeq = history.LastSeq;
            }
        }
        if (_explainBaseSeq == 0) _explainBaseSeq = history.LastSeq;

        long related = 0;
        foreach (var x in explanations)
            if (x.RelatedSeq != 0) { related = x.RelatedSeq; break; }
        var verdicts = computation.Verdicts;
        var alerts = _alerts.Evaluate(new AlertContext
        {
            History = history,
            Live = live,
            Entries = computation.Entries,
            PreviousOwn = prev is not null && own >= 0 ? prev.EntryAt(own) : null,
            Verdict = (entry, visit) => verdicts.TryGetValue((entry, visit), out var v) ? v : null,
            NetChangeRelatedSeq = related,
            OwnPlannedStop = computation.OwnPlannedStop,
            OwnProgress = computation.OwnProgress,
            OwnOnPitRoad = computation.OwnOnPitRoad,
            FuelMarginLaps = settings.FuelMarginLaps,
        }, cancellation);

        return new StrategySnapshot
        {
            Version = ++_version,
            HistoryVersion = historyVersion,
            SessionTime = double.IsFinite(computation.SessionTime) ? computation.SessionTime : live?.SessionTime ?? history.LastSessionTime,
            IsStale = false,
            Entries = computation.Entries,
            Alerts = alerts,
            Explanations = explanations,
        };
    }

    private void Loop()
    {
        while (!_stopping)
        {
            double wait;
            try { wait = Step(); }
            catch (Exception ex)
            {
                // Nothing escapes the thread (AC-M-17); RunOnce already handles pass failures.
                try { _logError("strategy loop failed", ex); } catch { }
                wait = 1.0;
            }
            if (_stopping) break;
            int ms = double.IsPositiveInfinity(wait) ? 1000 : (int)Math.Clamp(Math.Ceiling(wait * 1000), 1, 1000);
            try { _wake.WaitOne(ms); }
            catch (ObjectDisposedException) { break; }
        }
    }

    public void Dispose()
    {
        if (_stopping) return;
        _stopping = true;
        _history.VersionChanged -= OnHistoryVersion;
        try { Volatile.Read(ref _running)?.Cancel(); } catch (ObjectDisposedException) { }
        try { _wake.Set(); } catch (ObjectDisposedException) { }
        _thread?.Join(TimeSpan.FromSeconds(5));
        _wake.Dispose();
    }
}
