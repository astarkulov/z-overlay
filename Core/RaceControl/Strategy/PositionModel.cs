using ApexHUD.Core.RaceControl.Contracts;

namespace ApexHUD.Core.RaceControl.Strategy;

/// <summary>
/// Progress of one car for the actual (on-track) order (07 §2). <see cref="Progress"/> is P_i = laps completed + lap
/// fraction as produced by <c>SnapshotBuilder.GetRaceProgress</c> with the guards of 07 §2.1 (carried in
/// <see cref="LiveCarSample.Progress"/>); this model never rebuilds it from the lap counter. NaN = unknown.
/// </summary>
public readonly record struct CarProgress
{
    public CarProgress() { }
    /// <summary>EntryId (or CarIdx when ranking a live sample).</summary>
    public int Id { get; init; } = -1;
    public int ClassId { get; init; } = -1;
    /// <summary>P_i, laps.</summary>
    public double Progress { get; init; } = double.NaN;
    /// <summary>τ(floor(P)): session time of the crossing that completed lap floor(P); NaN unknown. Tie-break of 07 §2.2 p.2.</summary>
    public double LastCrossingTime { get; init; } = double.NaN;
    /// <summary>After the checkered flag (07 §2.2 p.4): the car has finished.</summary>
    public bool Finished { get; init; }
    /// <summary>Laps at the finish (07 §2.2 p.4).</summary>
    public int FinishLaps { get; init; } = -1;
    /// <summary>Session time of the finish crossing (07 §2.2 p.4).</summary>
    public double FinishTime { get; init; } = double.NaN;
    /// <summary>
    /// CarIdxLapCompleted as reported. Not used for the order or for lapping: 07 §3.2 decides by the progress difference,
    /// so a counter that lags or leads at the line changes nothing.
    /// </summary>
    public int LapsCompleted { get; init; } = -1;
    /// <summary>CarIdxPosition (official, updated at line crossings). Shown separately (07 §2.2); never used for the order.</summary>
    public int OfficialPosition { get; init; }
}

/// <summary>Actual position of one car (07 §2.2). Unknown positions are <see cref="ValueCell.Unknown"/>, never 0.</summary>
public readonly record struct TrackPosition
{
    public TrackPosition() { }
    public int Id { get; init; } = -1;
    public int ClassId { get; init; } = -1;
    /// <summary>Overall position by progress (Computed).</summary>
    public ValueCell Overall { get; init; } = ValueCell.Unknown;
    /// <summary>Position in class by progress (Computed).</summary>
    public ValueCell InClass { get; init; } = ValueCell.Unknown;
    /// <summary>"+n кр." to the class leader: floor(P_leader − P) when ≥ 1, else 0 (07 §3.2); −1 unknown.</summary>
    public int LapsBehindClassLeader { get; init; } = -1;
}

/// <summary>Same-point gap with its display rule (07 §3.1, §3.2).</summary>
public readonly record struct GapResult
{
    public GapResult() { }
    /// <summary>Seconds: Computed (timing history) or Estimated ((P_A − P_B)·P̂_A beyond the history). Shown in the tooltip when lapped.</summary>
    public ValueCell Seconds { get; init; } = ValueCell.Unknown;
    /// <summary>n of "+n кр." (07 §3.2): floor(P_A − P_B) when the difference is ≥ 1, else 0; −1 unknown.</summary>
    public int LapsDown { get; init; } = -1;
}

/// <summary>Absolute leader at a moment from a predicted schedule (07 §8.1, 07 §13 П3).</summary>
public readonly record struct LeaderAtResult
{
    public LeaderAtResult() { }
    /// <summary>Index in the input list; −1 when no car has a known progress at that moment.</summary>
    public int Index { get; init; } = -1;
    /// <summary>max_i P_i(T).</summary>
    public double Progress { get; init; } = double.NaN;
    /// <summary>K = ceil(max_i P_i(T)) (07 §13 П3), −1 unknown.</summary>
    public int CheckeredLap { get; init; } = -1;
    /// <summary>The first two differ by less than <see cref="PositionModel.AmbiguousLeaderLaps"/> (07 §8.2).</summary>
    public bool Ambiguous { get; init; }
}

/// <summary>
/// Progress, actual position, same-point gaps and lapping (07 §2, §3) and the absolute leader by progress (07 §8.1,
/// 07 §13 case 3, П3). Pure functions over progress values; the official <c>CarIdxPosition</c> never decides anything here.
/// </summary>
public static class PositionModel
{
    /// <summary>Beyond this progress difference the timing history (2 laps) does not reach: gap = (P_A − P_B)·P̂_A, estimate (07 §3.1).</summary>
    public const double HistoryLaps = 2.0;
    /// <summary>Leader at the time limit is ambiguous below this progress difference (07 §8.2).</summary>
    public const double AmbiguousLeaderLaps = 0.02;
    private const double Eps = 1e-9;

    // ------------------------------------------------------------------ actual position (07 §2.2)

    /// <summary>
    /// The one comparison of the actual order (07 §2.2): known progress before unknown; after the checkered flag
    /// finished cars first by (laps ↓, finish time ↑); otherwise progress ↓; at equal progress the earlier crossing of
    /// the line of floor(P) (p.2); finally the id, so the order is deterministic. Negative: <paramref name="a"/> ahead.
    /// </summary>
    public static int CompareOnTrack(in CarProgress a, in CarProgress b)
    {
        if (a.Finished != b.Finished) return a.Finished ? -1 : 1;
        if (a.Finished)
        {
            int byLaps = b.FinishLaps.CompareTo(a.FinishLaps);
            if (byLaps != 0) return byLaps;
            int byTime = CompareKnownFirst(a.FinishTime, b.FinishTime);
            if (byTime != 0) return byTime;
        }
        bool ka = double.IsFinite(a.Progress), kb = double.IsFinite(b.Progress);
        if (ka != kb) return ka ? -1 : 1;
        if (ka)
        {
            int byProgress = b.Progress.CompareTo(a.Progress);
            if (byProgress != 0) return byProgress;
            int byCrossing = CompareKnownFirst(a.LastCrossingTime, b.LastCrossingTime);
            if (byCrossing != 0) return byCrossing;
        }
        return a.Id.CompareTo(b.Id);
    }

    /// <summary>Ascending with NaN last.</summary>
    private static int CompareKnownFirst(double a, double b)
    {
        bool ka = double.IsFinite(a), kb = double.IsFinite(b);
        if (ka != kb) return ka ? -1 : 1;
        return ka ? a.CompareTo(b) : 0;
    }

    /// <summary>
    /// Actual positions overall and in class (07 §2.2) and laps behind the class leader by the progress difference
    /// (07 §3.2). Cars with unknown progress (and not finished) get unknown positions. Result order = input order.
    /// </summary>
    public static TrackPosition[] Rank(IReadOnlyList<CarProgress> cars, Freshness freshness = Freshness.Fresh)
    {
        var order = new int[cars.Count];
        for (int i = 0; i < order.Length; i++) order[i] = i;
        Array.Sort(order, (x, y) => CompareOnTrack(cars[x], cars[y]));

        var result = new TrackPosition[cars.Count];
        var classCount = new Dictionary<int, int>();
        var classLeader = new Dictionary<int, double>();
        int overall = 0;
        foreach (int i in order)
        {
            var car = cars[i];
            bool known = car.Finished || double.IsFinite(car.Progress);
            if (!known)
            {
                result[i] = new TrackPosition { Id = car.Id, ClassId = car.ClassId };
                continue;
            }
            overall++;
            classCount.TryGetValue(car.ClassId, out int inClass);
            classCount[car.ClassId] = ++inClass;
            if (inClass == 1) classLeader[car.ClassId] = car.Progress;
            result[i] = new TrackPosition
            {
                Id = car.Id,
                ClassId = car.ClassId,
                Overall = ValueCell.Known(overall, ValueOrigin.Computed, freshness),
                InClass = ValueCell.Known(inClass, ValueOrigin.Computed, freshness),
                LapsBehindClassLeader = LapsDown(classLeader[car.ClassId], car.Progress),
            };
        }
        return result;
    }

    /// <summary>Index of the absolute leader by progress over all classes (07 §13 case 3); −1 when none is known.</summary>
    public static int AbsoluteLeader(IReadOnlyList<CarProgress> cars)
    {
        int best = -1;
        for (int i = 0; i < cars.Count; i++)
        {
            if (!cars[i].Finished && !double.IsFinite(cars[i].Progress)) continue;
            if (best < 0 || CompareOnTrack(cars[i], cars[best]) < 0) best = i;
        }
        return best;
    }

    // ------------------------------------------------------------------ lapping and gaps (07 §3)

    /// <summary>
    /// "+n кр." rule (07 §3.2): n = floor(P_A − P_B) when P_A − P_B ≥ 1, else 0; −1 when either progress is unknown.
    /// Decided by the progress difference only, never by the lap counters.
    /// </summary>
    public static int LapsDown(double progressAhead, double progressBehind)
    {
        if (!double.IsFinite(progressAhead) || !double.IsFinite(progressBehind)) return -1;
        double d = progressAhead - progressBehind;
        return d >= 1.0 - Eps ? (int)Math.Floor(d + Eps) : 0;
    }

    /// <summary>
    /// Same-point gap G_AB = t − t_A(P_B) (07 §3.1). <paramref name="timeAtAhead"/> gives t_A(p) (NaN when unknown),
    /// e.g. <c>RaceTimingTracker.TryTimeAt</c> or <see cref="TimeAtProgress"/>. Beyond <see cref="HistoryLaps"/> laps,
    /// or when t_A(P_B) is unknown, the gap is (P_A − P_B)·P̂_A and is an estimate. Unknown inputs → unknown.
    /// </summary>
    public static GapResult SameSpotGap(double sessionTime, double progressAhead, double progressBehind,
        Func<double, double> timeAtAhead, double paceAhead, Freshness freshness = Freshness.Fresh)
    {
        if (!double.IsFinite(sessionTime) || !double.IsFinite(progressAhead) || !double.IsFinite(progressBehind))
            return new GapResult();
        double d = progressAhead - progressBehind;
        int lapsDown = LapsDown(progressAhead, progressBehind);
        if (d <= HistoryLaps)
        {
            double tA = timeAtAhead(progressBehind);
            if (double.IsFinite(tA) && tA <= sessionTime + Eps)
                return new GapResult
                {
                    Seconds = ValueCell.Known(Math.Max(0, sessionTime - tA), ValueOrigin.Computed, freshness),
                    LapsDown = lapsDown,
                };
        }
        if (double.IsFinite(paceAhead) && paceAhead > 0 && d >= 0)
            return new GapResult
            {
                Seconds = ValueCell.Known(d * paceAhead, ValueOrigin.Estimated, freshness),
                LapsDown = lapsDown,
            };
        return new GapResult { LapsDown = lapsDown };
    }

    /// <summary>
    /// t_A(p) from the car's crossing times (<see cref="LapRecord.LapNumber"/> = k, <see cref="LapRecord.CrossingTime"/> = τ(k)):
    /// linear between τ(k) and τ(k+1) for k = floor(p) when both are known; otherwise from the one known neighbour
    /// with the pace. NaN when neither crossing is known or the pace is needed and unknown.
    /// </summary>
    public static double TimeAtProgress(IReadOnlyList<LapRecord> laps, double progress, double pace)
    {
        if (!double.IsFinite(progress)) return double.NaN;
        int k = (int)Math.Floor(progress + Eps);
        double tk = double.NaN, tk1 = double.NaN;
        for (int i = laps.Count - 1; i >= 0; i--)
        {
            var lap = laps[i];
            if (lap.LapNumber == k && double.IsNaN(tk)) tk = lap.CrossingTime;
            else if (lap.LapNumber == k + 1 && double.IsNaN(tk1)) tk1 = lap.CrossingTime;
        }
        double frac = progress - k;
        if (double.IsFinite(tk) && double.IsFinite(tk1) && tk1 > tk) return tk + frac * (tk1 - tk);
        bool paceKnown = double.IsFinite(pace) && pace > 0;
        if (double.IsFinite(tk1) && paceKnown) return tk1 - (1.0 - frac) * pace;
        if (double.IsFinite(tk) && paceKnown) return tk + frac * pace;
        return double.NaN;
    }

    // ------------------------------------------------------------------ absolute leader at a moment (07 §8.1, П3)

    /// <summary>
    /// P_i(T) by 07 §13 П3: linear from the measured state (t, P) to the first predicted crossing, then between
    /// neighbouring predicted crossings. <paramref name="crossings"/> are (lap completed, time) in order, the first
    /// being lap floor(P) + 1. NaN when T is before t or after the last crossing, or inputs are unknown.
    /// </summary>
    public static double ProgressAt(double time, double sessionTime, double progressNow, IReadOnlyList<(int Lap, double Time)> crossings)
    {
        if (!double.IsFinite(time) || !double.IsFinite(sessionTime) || !double.IsFinite(progressNow) || time < sessionTime - Eps)
            return double.NaN;
        double prevP = progressNow, prevT = sessionTime;
        foreach (var (lap, t) in crossings)
        {
            if (!double.IsFinite(t) || t <= prevT) return double.NaN;
            if (time <= t)
                return prevP + (time - prevT) / (t - prevT) * (lap - prevP);
            prevP = lap;
            prevT = t;
        }
        return Math.Abs(time - prevT) <= Eps ? prevP : double.NaN;
    }

    /// <summary>
    /// Absolute leader at <paramref name="time"/> (07 §13 П3): the car with the largest P_i(T) over all classes, and
    /// K = ceil(max P_i(T)). Each car is (t, P now, predicted crossings). Ambiguous when the first two differ by less
    /// than <see cref="AmbiguousLeaderLaps"/> (07 §8.2).
    /// </summary>
    public static LeaderAtResult LeaderAt(double time, double sessionTime,
        IReadOnlyList<(double Progress, IReadOnlyList<(int Lap, double Time)> Crossings)> cars)
    {
        int best = -1;
        double bestP = double.NegativeInfinity, secondP = double.NegativeInfinity;
        for (int i = 0; i < cars.Count; i++)
        {
            double p = ProgressAt(time, sessionTime, cars[i].Progress, cars[i].Crossings);
            if (!double.IsFinite(p)) continue;
            if (p > bestP)
            {
                secondP = bestP;
                bestP = p;
                best = i;
            }
            else if (p > secondP) secondP = p;
        }
        if (best < 0) return new LeaderAtResult();
        return new LeaderAtResult
        {
            Index = best,
            Progress = bestP,
            CheckeredLap = (int)Math.Ceiling(bestP - Eps),
            Ambiguous = double.IsFinite(secondP) && bestP - secondP < AmbiguousLeaderLaps,
        };
    }
}
