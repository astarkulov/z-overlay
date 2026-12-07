using System.Collections.Immutable;
using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.RaceControl.History.Reducers;
using ApexHUD.Core.RaceControl.Strategy;

namespace ApexHUD.Core.RaceControl.Composition;

/// <summary>
/// Composes the immutable UI frame at 4 Hz (05 §8, INT-02) from the latest <see cref="LiveRaceSample"/>,
/// <see cref="RaceHistoryState"/> and <see cref="StrategySnapshot"/> — the three published snapshots only.
/// <list type="bullet">
/// <item>Never calls telemetry engines or strategy models (05 §2: "долгие расчёты" are forbidden here; INT-07 "компоновщик
/// не считает стратегию сам"). Strategy columns come from the snapshot; without one they are Unknown. The one call into
/// the strategy namespace is the pure lap conversion <see cref="StrategyCalculator.VisitProgress"/> (06 §5.1), so the lap
/// convention has one formula.</item>
/// <item>One <see cref="RowModel"/> per history entry, in EntryId order: EntryId is the stable diff key of the UI (10 §4.5).</item>
/// <item>Every value carries origin and freshness (03 §2, 04 §3); unknown is <see cref="ValueCell.Unknown"/> /
/// <see cref="RangeCell.Unknown"/>, never 0 (AC-M-05). A lower bound of 0 ("≥ 0") carries no information and is Unknown.</item>
/// <item>Return after a long absence (06 §14.4): a value obtained before a history gap is Stale, never shown as current;
/// counts that a gap may have hidden (pits, stint laps, last visit) are lower bounds ("≥", <see cref="ValueFlags.AtLeast"/>);
/// entry coverage (PartialStart / PartialEnd / Gap) goes to the row quality.</item>
/// </list>
/// Thread: called from the composer timer only; the frame counter is atomic anyway.
/// </summary>
public sealed class RaceControlComposer
{
    private long _frameSeq;
    private IReadOnlySet<int>? _classFilter;

    /// <summary>Class ids the window shows (10 §5.2 queue cards outside it are listed apart); null = all. Set by the UI.</summary>
    public IReadOnlySet<int>? ClassFilter
    {
        get => Volatile.Read(ref _classFilter);
        set => Volatile.Write(ref _classFilter, value);
    }

    /// <summary>Sequence number of the last composed frame, 0 before the first.</summary>
    public long LastFrameSeq => Interlocked.Read(ref _frameSeq);

    /// <summary>
    /// The next frame. <paramref name="live"/> may be missing (no source yet: live values Unknown, freshness Lost);
    /// <paramref name="strategy"/> may be missing (strategy columns Unknown, <see cref="RaceControlFrame.StrategyVersion"/> 0).
    /// </summary>
    /// <param name="historyVersion">Version of <paramref name="history"/> from <see cref="IHistoryView.Version"/>; when
    /// negative, <see cref="RaceHistoryState.LastSeq"/> is used (monotonic within a timeline).</param>
    public RaceControlFrame Compose(LiveRaceSample? live, RaceHistoryState history, StrategySnapshot? strategy, long historyVersion = -1)
    {
        ArgumentNullException.ThrowIfNull(history);
        long seq = Interlocked.Increment(ref _frameSeq);
        return ComposeFrame(seq, live, history, strategy, historyVersion < 0 ? history.LastSeq : historyVersion, ClassFilter);
    }

    /// <summary>Pure composition: the same inputs give the same frame.</summary>
    public static RaceControlFrame ComposeFrame(long frameSeq, LiveRaceSample? live, RaceHistoryState history,
        StrategySnapshot? strategy, long historyVersion, IReadOnlySet<int>? classFilter = null)
    {
        ArgumentNullException.ThrowIfNull(history);
        if (live != null && !LiveBelongsTo(live, history)) live = null;

        double now = live != null && double.IsFinite(live.SessionTime) ? live.SessionTime : history.LastSessionTime;
        var ctx = new Context(live, history, strategy, now);

        var rows = ImmutableArray.CreateBuilder<RowModel>(history.Entries.Length);
        RowModel? ownRow = null;
        foreach (var en in history.Entries)
        {
            var row = Row(ctx, en);
            rows.Add(row);
            if (row.IsOwn) ownRow = row;
        }

        return new RaceControlFrame
        {
            FrameSeq = frameSeq,
            HistoryVersion = historyVersion,
            StrategyVersion = strategy?.Version ?? 0,
            SessionTime = now,
            Summary = Summary(ctx, ownRow),
            Rows = rows.MoveToImmutable(),
            Queue = ObservationQueue.Build(history, live, strategy, now, classFilter),
            Observations = Observations(history),
            Alerts = strategy?.Alerts ?? ImmutableArray<StrategyAlert>.Empty,
            Explanations = strategy?.Explanations ?? ImmutableArray<ChangeExplanation>.Empty,
            Recording = Recording(history),
            Live = live,
            History = history,
            Strategy = strategy,
        };
    }

    /// <summary>
    /// Tyre age in laps (07 §5.4) as a cell. The age itself is HIST-02's <see cref="TireReducer.Age"/> — the only
    /// implementation of the 07 §5.4 formula (DL-025, INT-02-f1); this only maps its kind to the cell: Exact → exact,
    /// Strong; Range → [lo, hi], Medium; AtLeast → "≥ n" (<see cref="ValueFlags.AtLeast"/>, open upper end), Weak;
    /// Unknown → <see cref="RangeCell.Unknown"/> ("?"). "≥ 0" carries no information and is Unknown, never 0 (AC-M-05).
    /// Mid = lower bound (no central estimate).
    /// </summary>
    public static RangeCell TireAge(TireHistory tires, double lapsNow, Freshness freshness)
    {
        ArgumentNullException.ThrowIfNull(tires);
        var age = TireReducer.Age(tires, lapsNow);
        return age.Kind switch
        {
            TireAgeKind.Exact => RangeCell.Known(age.Low, age.Low, age.High, ValueOrigin.Computed, freshness, Strength.Strong),
            TireAgeKind.Range => RangeCell.Known(age.Low, age.Low, age.High, ValueOrigin.Computed, freshness, Strength.Medium),
            TireAgeKind.AtLeast when age.Low > 0 =>
                RangeCell.Known(age.Low, age.Low, double.PositiveInfinity, ValueOrigin.Computed, freshness, Strength.Weak, ValueFlags.AtLeast),
            _ => RangeCell.Unknown,
        };
    }

    // ------------------------------------------------------------------------------------------------ rows

    private sealed class Context
    {
        public readonly LiveRaceSample? Live;
        public readonly RaceHistoryState History;
        public readonly StrategySnapshot? Strategy;
        public readonly double Now;
        public readonly int[] CarIdxByEntry;
        /// <summary>Freshness cap of strategy values: Stale when the snapshot is kept after an error (05 §8).</summary>
        public readonly Freshness StrategyFreshness;
        /// <summary>Best live lap per class (for <see cref="ValueFlags.ClassBest"/>).</summary>
        public readonly Dictionary<int, double> ClassBest = new();

        public Context(LiveRaceSample? live, RaceHistoryState history, StrategySnapshot? strategy, double now)
        {
            Live = live;
            History = history;
            Strategy = strategy;
            Now = now;
            CarIdxByEntry = ObservationQueue.CarIdxByEntry(history);
            StrategyFreshness = strategy is { IsStale: true } ? Freshness.Stale : Freshness.Fresh;
            if (live == null) return;
            foreach (var en in history.Entries)
            {
                int carIdx = en.EntryId >= 0 && en.EntryId < CarIdxByEntry.Length ? CarIdxByEntry[en.EntryId] : -1;
                if (carIdx < 0 || en.Status == EntryStatus.Left) continue;
                double best = live.CarAt(carIdx).BestLapTime;
                if (!(best > 0)) continue;
                int cls = en.Identity.ClassId;
                if (!ClassBest.TryGetValue(cls, out double b) || best < b) ClassBest[cls] = best;
            }
        }

        public EntryStrategy? StrategyOf(int entryId)
        {
            var es = Strategy?.EntryAt(entryId);
            return es != null && es.EntryId == entryId ? es : null;
        }

        /// <summary>A history gap (not LateJoin) lies after <paramref name="time"/>: whatever was known then may have changed unseen.</summary>
        public bool GapSince(double time) => GapReducer.GapDuring(History, time, Now);
    }

    private static RowModel Row(Context ctx, EntryHistory en)
    {
        var history = ctx.History;
        int carIdx = en.EntryId >= 0 && en.EntryId < ctx.CarIdxByEntry.Length ? ctx.CarIdxByEntry[en.EntryId] : -1;
        bool left = en.Status == EntryStatus.Left;

        // Row freshness (03 §2.2): Lost when the entry left the session or no live source; Stale out of the world.
        LiveCarSample? car = null;
        Freshness rowF = Freshness.Lost;
        if (!left && ctx.Live != null && carIdx >= 0)
        {
            var c = ctx.Live.CarAt(carIdx);
            car = c;
            rowF = OriginMapping.Worst(ctx.Live.Freshness, c.Freshness, c.InWorld ? Freshness.Fresh : Freshness.Stale);
        }
        var es = ctx.StrategyOf(en.EntryId);
        Freshness stratCap = OriginMapping.Worst(ctx.StrategyFreshness, rowF == Freshness.Lost ? Freshness.Lost : Freshness.Fresh);

        // Per-lap cadence (03 §2.2): 1.5 × the entry's pace.
        double pace = es != null && double.IsFinite(es.Pace.Center) ? es.Pace.Center
            : car is { BestLapTime: > 0 } cb ? cb.BestLapTime
            : car is { LastLapTime: > 0 } cl ? cl.LastLapTime : double.NaN;
        double lastCrossing = en.Laps.IsEmpty ? double.NaN : en.Laps[^1].CrossingTime;
        Freshness lapF = OriginMapping.ForCadence(rowF, ctx.Now - lastCrossing, OriginMapping.LapCadenceSeconds(pace));

        // Laps now: SDK (Measured) while the car is in the session, else the last lap of the history as a stale value.
        double lapsNow;
        ValueCell laps;
        if (car is { LapCompleted: >= 0 } cc)
        {
            lapsNow = cc.LapCompleted;
            laps = OriginMapping.Cell(lapsNow, ValueOrigin.Measured, lapF);
        }
        else
        {
            int last = ReducerCommon.LastLapNumber(en);
            lapsNow = last >= 0 ? last : double.NaN;
            laps = OriginMapping.Cell(lapsNow, ValueOrigin.Measured, OriginMapping.Worst(rowF, Freshness.Stale));
        }

        var (stintLaps, stintSeconds) = Stint(ctx, en, lapsNow, rowF);
        var lastDone = LastCompletedVisit(en);
        PitVisit? lastVisit = en.Visits.IsEmpty ? null : en.Visits[^1];

        return new RowModel
        {
            EntryId = en.EntryId,
            CarIdx = carIdx,
            IsOwn = history.OwnEntryId == en.EntryId,
            IsWatched = history.Watchlist.Contains(en.EntryId),
            ClassId = en.Identity.ClassId,

            TrackPosition = car is { } p1 ? OriginMapping.Cell(Position(p1.TrackPosition), ValueOrigin.Computed, rowF) : ValueCell.Unknown,
            ClassPosition = car is { } p2 ? OriginMapping.Cell(Position(p2.TrackClassPosition), ValueOrigin.Computed, rowF) : ValueCell.Unknown,
            OfficialPosition = car is { } p3 ? OriginMapping.Cell(Position(p3.OfficialPosition), ValueOrigin.Measured, rowF) : ValueCell.Unknown,
            NetPosition = es != null ? OriginMapping.Degrade(es.NetPosition, stratCap) : RangeCell.Unknown,

            CarNumber = en.Identity.CarNumber,
            ClassColorRgb = en.Identity.ClassColorRgb,
            TeamName = en.Identity.TeamName,
            DriverName = DriverName(history, en),
            CarName = en.Identity.CarName,
            ClassName = en.Identity.ClassName,

            Laps = laps,
            GapToClassLeader = car is { } g ? Gap(g, rowF) : GapCell.Unknown,
            Interval = car is { } iv ? OriginMapping.Cell(iv.IntervalAhead, iv.IntervalOrigin, rowF) : ValueCell.Unknown,
            LastLap = car is { } ll ? LastLap(en, ll, lapF) : ValueCell.Unknown,
            BestLap = car is { } bl ? BestLap(ctx, en, bl, rowF) : ValueCell.Unknown,
            CleanPace = es != null ? PaceCell(es.Pace.Center, es.Pace, stratCap) : ValueCell.Unknown,
            Average5 = es != null ? PaceCell(es.Pace.Average5, es.Pace, stratCap) : ValueCell.Unknown,

            StintLaps = stintLaps,
            StintSeconds = stintSeconds,
            PitCount = PitCount(en, rowF),
            PitLaneSeconds = lastDone != null ? OriginMapping.Cell(lastDone.LaneSeconds, ValueOrigin.Observed, VisitFreshness(ctx, lastDone, rowF)) : ValueCell.Unknown,
            StationarySeconds = lastDone != null ? Stationary(ctx, lastDone, es, rowF) : ValueCell.Unknown,
            PitLoss = lastDone != null ? PitLoss(ctx, lastDone, es, rowF) : ValueCell.Unknown,
            StopsRemaining = es != null ? OriginMapping.Degrade(es.StopsRemaining, stratCap) : RangeCell.Unknown,
            PitWindowLaps = es != null ? OriginMapping.Degrade(es.PitWindowLaps, stratCap) : RangeCell.Unknown,
            TireAgeLaps = TireAgeCell(ctx, en, lastVisit, lapsNow, rowF),
            TireCompound = car is { TireCompound: >= 0 } tc ? OriginMapping.Cell(tc.TireCompound, ValueOrigin.Measured, rowF) : ValueCell.Unknown,

            Status = Status(en, car),
            StatusSeconds = car is { } ss && InPitOrGarage(ss.PitPhase) ? OriginMapping.Cell(ss.PitPhaseSeconds, ValueOrigin.Computed, rowF) : ValueCell.Unknown,
            Quality = Quality(ctx, en, rowF),
            LastVisitLap = lastVisit != null ? LastVisitLap(ctx, lastVisit, rowF) : ValueCell.Unknown,
            TypicalStationary = es != null ? OriginMapping.Degrade(es.TypicalStationary, stratCap) : ValueCell.Unknown,
            Observations = Coverage(history, en),
        };
    }

    /// <summary>SDK positions: 0 = unknown (SDK-06), never shown as 0.</summary>
    private static double Position(int p) => p > 0 ? p : double.NaN;

    private static GapCell Gap(LiveCarSample car, Freshness f)
    {
        var seconds = OriginMapping.Cell(car.GapToClassLeader, car.GapOrigin, f);
        int lapsBehind = car.LapsBehindClassLeader >= 0 && car.GapOrigin != ValueOrigin.Unknown ? car.LapsBehindClassLeader : -1;
        return new GapCell(seconds, lapsBehind);
    }

    private static ValueCell LastLap(EntryHistory en, LiveCarSample car, Freshness f)
    {
        if (!(car.LastLapTime > 0)) return ValueCell.Unknown;
        var flags = ValueFlags.None;
        if (car.BestLapTime > 0 && car.LastLapTime == car.BestLapTime) flags |= ValueFlags.PersonalBest;
        if (!en.Laps.IsEmpty && en.Laps[^1].LapNumber == car.LapCompleted
            && (en.Laps[^1].Flags & (LapFlags.PitIn | LapFlags.PitOut | LapFlags.Caution | LapFlags.Tow | LapFlags.OffWorld)) != 0)
            flags |= ValueFlags.Slow;
        return ValueCell.Known(car.LastLapTime, ValueOrigin.Measured, f, flags);
    }

    private static ValueCell BestLap(Context ctx, EntryHistory en, LiveCarSample car, Freshness f)
    {
        if (!(car.BestLapTime > 0)) return ValueCell.Unknown;
        var flags = ctx.ClassBest.TryGetValue(en.Identity.ClassId, out double best) && car.BestLapTime == best
            ? ValueFlags.ClassBest : ValueFlags.None;
        return ValueCell.Known(car.BestLapTime, ValueOrigin.Measured, f, flags);
    }

    /// <summary>LT-16, LT-17: robust centre / mean of clean laps (04 §5 "расчёт").</summary>
    private static ValueCell PaceCell(double value, PaceEstimate pace, Freshness cap) =>
        OriginMapping.Cell(value, ValueOrigin.Computed, OriginMapping.Worst(pace.Freshness, cap));

    /// <summary>
    /// LT-19: laps and seconds since the last pit exit. Partial coverage (late join) or a history gap inside the stint
    /// (a pit may have happened unseen) makes it a lower bound: counted from the coverage start or from the gap end.
    /// No open stint (the car is on pit road) → Unknown.
    /// </summary>
    private static (ValueCell Laps, ValueCell Seconds) Stint(Context ctx, EntryHistory en, double lapsNow, Freshness f)
    {
        if (en.Stints.IsEmpty || !StintReducer.IsOpen(en.Stints[^1])) return (ValueCell.Unknown, ValueCell.Unknown);
        var st = en.Stints[^1];

        bool gap = (st.Coverage & CoverageFlags.Gap) != 0 || ctx.GapSince(st.StartTime);
        if (gap)
        {
            double gapEnd = GapReducer.LastGapEnd(ctx.History);
            int lapsAfter = 0;
            foreach (var lap in en.Laps)
                if (lap.CrossingTime > gapEnd) lapsAfter++;
            return (AtLeast(lapsAfter, ValueOrigin.Computed, f), AtLeast(ctx.Now - gapEnd, ValueOrigin.Computed, f));
        }

        bool partial = (st.Coverage & CoverageFlags.PartialStart) != 0;
        double startLaps = StintStartLaps(st);
        double laps = double.IsFinite(startLaps) && double.IsFinite(lapsNow) ? lapsNow - startLaps : partial ? st.Laps : double.NaN;
        double seconds = ctx.Now - st.StartTime;
        if (partial) return (AtLeast(laps, ValueOrigin.Computed, f), AtLeast(seconds, ValueOrigin.Computed, f));
        return (laps >= 0 ? OriginMapping.Cell(laps, ValueOrigin.Computed, f) : ValueCell.Unknown,
                seconds >= 0 ? OriginMapping.Cell(seconds, ValueOrigin.Computed, f) : ValueCell.Unknown);
    }

    /// <summary>
    /// Laps completed when the stint began, by the lap convention of 06 §5.1 (DL-048, DL-051): the <see cref="StintRecord.StartLap"/>
    /// of a stint that began at a visit is the CarIdxLap of the exit and goes through the one conversion of the strategy,
    /// <see cref="StrategyCalculator.VisitProgress"/>, with fraction 0 — the start of the exit lap, so laps now minus it is the
    /// number of line crossings after the exit (LT-19 counts whole laps); a stint without a start visit (race start, late
    /// join, PartialStart after a gap) already holds completed laps. NaN when the start lap is unknown (−1).
    /// </summary>
    private static double StintStartLaps(StintRecord st) =>
        st.StartLap < 0 ? double.NaN
        : st.StartVisit > 0 ? StrategyCalculator.VisitProgress(st.StartLap, 0)
        : st.StartLap;

    /// <summary>"≥ n" (04 §3 p.2). "≥ 0" says nothing and is Unknown, so a lower bound never shows as 0.</summary>
    private static ValueCell AtLeast(double value, ValueOrigin origin, Freshness f) =>
        double.IsFinite(value) && value > 0 ? ValueCell.Known(value, origin, f, ValueFlags.AtLeast) : ValueCell.Unknown;

    /// <summary>LT-20: visits seen; "≥ n" with a late join or a history gap (visits in a gap are unknown, 06 §14.4).</summary>
    private static ValueCell PitCount(EntryHistory en, Freshness f)
    {
        bool partial = (en.Coverage.Flags & (CoverageFlags.PartialStart | CoverageFlags.Gap)) != 0;
        return partial ? AtLeast(en.Visits.Count, ValueOrigin.Observed, f) : ValueCell.Known(en.Visits.Count, ValueOrigin.Observed, f);
    }

    private static PitVisit? LastCompletedVisit(EntryHistory en)
    {
        for (int i = en.Visits.Count - 1; i >= 0; i--)
            if (en.Visits[i].End == VisitEnd.Completed) return en.Visits[i];
        return null;
    }

    /// <summary>A completed visit's numbers are Stale when a history gap followed its exit (a later visit may be unseen).</summary>
    private static Freshness VisitFreshness(Context ctx, PitVisit v, Freshness f) =>
        OriginMapping.Worst(f, ctx.GapSince(double.IsFinite(v.ExitTime) ? v.ExitTime : v.EntryTime) ? Freshness.Stale : Freshness.Fresh);

    /// <summary>LT-22: rivals — observation; own car — service measurement (04 §5). ⚠ from the strategy (07 §4.4).</summary>
    private static ValueCell Stationary(Context ctx, PitVisit v, EntryStrategy? es, Freshness f)
    {
        var origin = v.Stall == StallDetection.OwnStallMeasured ? ValueOrigin.Measured : ValueOrigin.Observed;
        var flags = es is { StationaryAnomaly: true } ? ValueFlags.Anomaly : ValueFlags.None;
        return OriginMapping.Cell(v.StationarySeconds, origin, VisitFreshness(ctx, v, f), flags);
    }

    /// <summary>
    /// LT-23: LL = Λ − R_sec of the last visit (07 §4.3). The strategy's breakdown when it covers this visit (its R_sec
    /// origin decides Computed / Estimated), otherwise the history's own-pass LL (Computed).
    /// </summary>
    private static ValueCell PitLoss(Context ctx, PitVisit v, EntryStrategy? es, Freshness f)
    {
        var fresh = VisitFreshness(ctx, v, f);
        if (es != null && es.LastVisitLoss.VisitNumber == v.VisitNumber && double.IsFinite(es.LastVisitLoss.LaneLoss))
        {
            var loss = es.LastVisitLoss;
            var origin = loss.ReferenceOrigin == ValueOrigin.Estimated ? ValueOrigin.Estimated : ValueOrigin.Computed;
            var flags = loss.UnderCaution ? ValueFlags.UnderCaution : ValueFlags.None;
            return OriginMapping.Cell(loss.LaneLoss, origin, OriginMapping.Worst(fresh, ctx.StrategyFreshness), flags);
        }
        return OriginMapping.Cell(v.LaneLossSeconds, ValueOrigin.Computed, fresh, v.UnderCaution ? ValueFlags.UnderCaution : ValueFlags.None);
    }

    /// <summary>LT-33: lap of the last visit; after a history gap it is a lower bound and Stale (06 §14.4).</summary>
    private static ValueCell LastVisitLap(Context ctx, PitVisit v, Freshness f)
    {
        if (v.EntryLap < 0) return ValueCell.Unknown;
        bool gap = ctx.GapSince(double.IsFinite(v.EntryTime) ? v.EntryTime : v.ExitTime);
        return gap
            ? AtLeast(v.EntryLap, ValueOrigin.Observed, OriginMapping.Worst(f, Freshness.Stale))
            : ValueCell.Known(v.EntryLap, ValueOrigin.Observed, f);
    }

    /// <summary>
    /// LT-26: tyre age range (07 §5.4, from HIST-02), plus "ждёт ✎" (<see cref="ValueFlags.AwaitingMark"/>) while the last
    /// stop has no mark and no known tyre outcome (04 §6.2 "не видели ≠ не делали").
    /// <para>
    /// Return after a gap (06 §14.4, DL-025): a tyre basis obtained before a history gap (not LateJoin) is Stale until a
    /// visit after the gap brings a new mark or confirmation. The value stays HIST-02's: after a gap that split the stint
    /// it is "?" until the lap of the return is known, then a range (or "≥ n"); the composer does not widen or guess it.
    /// </para>
    /// </summary>
    private static RangeCell TireAgeCell(Context ctx, EntryHistory en, PitVisit? last, double lapsNow, Freshness f)
    {
        var history = ctx.History;
        var tf = ctx.GapSince(TireBasisTime(en)) ? OriginMapping.Worst(f, Freshness.Stale) : f;
        var cell = TireAge(en.Tires, lapsNow, tf);
        if (last == null || last.Kind != VisitKind.Stop || ObservationQueue.HasActiveObservation(history, last)) return cell;
        foreach (var o in en.Tires.Visits)
            if (o.VisitNumber == last.VisitNumber && (o.FrontLeft | o.FrontRight | o.RearLeft | o.RearRight) != TyreChangeOutcome.Unknown)
                return cell;
        return cell with { Flags = cell.Flags | ValueFlags.AwaitingMark };
    }

    /// <summary>
    /// Last moment the tyre basis of the entry was observed: the latest known moment of its last visit (marks and
    /// confirmations belong to visits), else the start of its coverage. Unknown → −∞, so any gap makes the basis Stale.
    /// An observation break that split the stint is not a new observation of the tyres and does not refresh the basis.
    /// </summary>
    private static double TireBasisTime(EntryHistory en)
    {
        double t = double.NaN;
        if (!en.Visits.IsEmpty)
        {
            var v = en.Visits[^1];
            foreach (double x in (ReadOnlySpan<double>)[v.EntryTime, v.StallStart, v.StallEnd, v.ExitTime])
                if (double.IsFinite(x) && (double.IsNaN(t) || x > t)) t = x;
        }
        else
        {
            t = double.IsFinite(en.Coverage.StartSessionTime) ? en.Coverage.StartSessionTime : en.FirstSeenSessionTime;
        }
        return double.IsFinite(t) ? t : double.NegativeInfinity;
    }

    private static bool InPitOrGarage(LivePitPhase phase) =>
        phase is LivePitPhase.PitLane or LivePitPhase.InStall or LivePitPhase.PitExit or LivePitPhase.Garage;

    /// <summary>LT-28: Left and Finished from the history first; then the live pit phase; without live data the history status.</summary>
    private static RowStatus Status(EntryHistory en, LiveCarSample? car)
    {
        if (en.Status == EntryStatus.Left) return RowStatus.Left;
        if (en.Status == EntryStatus.Finished) return RowStatus.Finished;
        if (car is { } c)
        {
            switch (c.PitPhase)
            {
                case LivePitPhase.OnTrack: return RowStatus.OnTrack;
                case LivePitPhase.PitLane: return RowStatus.PitLane;
                case LivePitPhase.InStall: return RowStatus.InStall;
                case LivePitPhase.PitExit: return RowStatus.PitExit;
                case LivePitPhase.Garage: return RowStatus.Garage;
                case LivePitPhase.NotInWorld: return RowStatus.NotInWorld;
            }
        }
        return en.Status switch
        {
            EntryStatus.Running => RowStatus.OnTrack,
            EntryStatus.InPit => RowStatus.PitLane,
            EntryStatus.Garage => RowStatus.Garage,
            EntryStatus.NotInWorld => RowStatus.NotInWorld,
            _ => RowStatus.Unknown,
        };
    }

    /// <summary>LT-29: row freshness, the entry's coverage (PartialStart / PartialEnd / Gap), gap count and warnings.</summary>
    private static RowQuality Quality(Context ctx, EntryHistory en, Freshness rowF)
    {
        var cov = en.Coverage;
        var w = RowWarnings.None;
        if ((cov.Flags & CoverageFlags.Gap) != 0 || cov.GapCount > 0) w |= RowWarnings.HistoryGap;
        if ((cov.Flags & (CoverageFlags.PartialStart | CoverageFlags.PartialEnd)) != 0) w |= RowWarnings.PartialHistory;
        if (rowF >= Freshness.Stale || ctx.StrategyFreshness >= Freshness.Stale) w |= RowWarnings.StaleInputs;
        return new RowQuality(rowF, cov.Flags, cov.GapCount, w);
    }

    /// <summary>LT-35: visits with a full mark / with only a partial mark (PW-09) / all visits. "Пропущено" (PW-10) is not a mark of the stop.</summary>
    private static ObservationCoverage Coverage(RaceHistoryState history, EntryHistory en)
    {
        int marked = 0, partial = 0;
        foreach (var v in en.Visits)
        {
            bool full = false, part = false;
            foreach (var id in v.ObservationIds)
            {
                if (!history.Observations.TryGetValue(id, out var o) || o.Retracted) continue;
                var kinds = o.Marks.Kinds & ~ObservationKindSet.Missed;
                if (kinds == ObservationKindSet.None) continue;
                if ((kinds & ObservationKindSet.Partial) != 0) part = true;
                else full = true;
            }
            if (full) marked++;
            else if (part) partial++;
        }
        return new ObservationCoverage(marked, partial, en.Visits.Count);
    }

    private static string DriverName(RaceHistoryState history, EntryHistory en)
    {
        int id = en.CurrentDriverId;
        if (id >= 0 && id < history.Drivers.Length && history.Drivers[id].DriverId == id)
            return history.Drivers[id].Identity.DisplayName;
        return en.Identity.Driver?.DisplayName ?? "";
    }

    // ------------------------------------------------------------------------------------------------ frame parts

    /// <summary>
    /// A live sample of another history space (e.g. a replay while the live timeline is shown) is not this timeline's:
    /// its CarIdx slots must not fill the rows.
    /// </summary>
    private static bool LiveBelongsTo(LiveRaceSample live, RaceHistoryState history)
    {
        var space = history.Timeline.Space;
        return space == HistorySpace.Unknown || live.Space == HistorySpace.Unknown || live.Space == space;
    }

    private static RaceSummary Summary(Context ctx, RowModel? own)
    {
        var live = ctx.Live;
        var timeline = ctx.History.Timeline;
        int gaps = 0;
        foreach (var g in ctx.History.Gaps)
            if (g.Reason != GapReason.LateJoin) gaps++;
        var liveF = live?.Freshness ?? Freshness.Lost;
        return new RaceSummary
        {
            Space = live?.Space ?? timeline.Space,
            Replay = live?.Replay ?? ReplayMode.NotReplay,
            Session = live?.Session ?? default,
            EndRule = live?.EndRule ?? default,
            Phase = live?.Phase ?? default,
            TimeRemaining = live != null ? OriginMapping.Degrade(live.TimeRemaining, liveF) : ValueCell.Unknown,
            LapsRemaining = live != null ? OriginMapping.Degrade(live.LapsRemaining, liveF) : ValueCell.Unknown,
            DataFreshness = liveF,
            CoverageStartSessionTime = timeline.CoverageStartSessionTime,
            GapCount = gaps,
            OwnEntryId = ctx.History.OwnEntryId,
            OwnClassId = own?.ClassId ?? -1,
            OwnClassPosition = own?.ClassPosition ?? ValueCell.Unknown,
            OwnNetPosition = own?.NetPosition ?? RangeCell.Unknown,
            TimelineStatus = timeline.Status,
            IncompleteReason = timeline.IncompleteReason,
        };
    }

    private static ImmutableArray<ObservationView> Observations(RaceHistoryState history)
    {
        if (history.Observations.IsEmpty) return ImmutableArray<ObservationView>.Empty;
        var list = new List<ManualObservation>(history.Observations.Values);
        list.Sort((a, b) =>
        {
            int c = a.CreatedSessionTime.CompareTo(b.CreatedSessionTime);
            return c != 0 ? c : a.ObservationId.CompareTo(b.ObservationId);
        });
        var b = ImmutableArray.CreateBuilder<ObservationView>(list.Count);
        foreach (var o in list)
        {
            bool edited = false;
            foreach (var r in o.Revisions)
                if (r.Kind == ObservationRevisionKind.Corrected) { edited = true; break; }
            b.Add(new ObservationView
            {
                ObservationId = o.ObservationId,
                EntryId = o.EntryId,
                VisitNumber = o.VisitNumber,
                Marks = o.Marks,
                Note = o.Note,
                Retracted = o.Retracted,
                Edited = edited,
                Durability = history.Runtime.DurabilityOf(o.ObservationId),
            });
        }
        return b.MoveToImmutable();
    }

    /// <summary>UI-09 status bar. Unsaved marks (Pending / Failed) count only while recording is wanted (AC-UX-06).</summary>
    private static RecordingStatusView Recording(RaceHistoryState history)
    {
        var rt = history.Runtime;
        int unsaved = 0;
        if (rt.Recording != RecordingState.Off)
            foreach (var id in history.Observations.Keys)
                if (rt.DurabilityOf(id) is DurabilityState.Pending or DurabilityState.Failed) unsaved++;
        return new RecordingStatusView
        {
            Mode = rt.Recording == RecordingState.Off ? HistoryRecordingMode.Off : HistoryRecordingMode.LiveRaces,
            State = rt.Recording,
            MemoryOnlyReason = rt.MemoryOnlyReason,
            Recovered = rt.Recovered,
            UnsavedObservations = unsaved,
        };
    }
}
