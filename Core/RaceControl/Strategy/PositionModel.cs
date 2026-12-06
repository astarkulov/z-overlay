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
/// Display parameters of ranked estimates (07 §13 П4). <see cref="PracticallyEqualSeconds"/> is ε≈: a user setting with
/// the initial value 1.0 s (DL-023), not a code constant; a heuristic of the display, not a measurement or a confidence
/// interval. It never replaces the official classification.
/// </summary>
public sealed record PositionRules
{
    /// <summary>Initial value of ε≈ (07 §13 П4, DL-023), s.</summary>
    public const double DefaultPracticallyEqualSeconds = 1.0;

    public static PositionRules Default { get; } = new();

    /// <summary>ε≈, s: results closer than this are "practically equal" (≈). Invalid values fall back to the default.</summary>
    public double PracticallyEqualSeconds { get; init; } = DefaultPracticallyEqualSeconds;

    /// <summary>ε≈ in use: the setting when it is finite and ≥ 0, otherwise <see cref="DefaultPracticallyEqualSeconds"/>.</summary>
    public double Epsilon => double.IsFinite(PracticallyEqualSeconds) && PracticallyEqualSeconds >= 0
        ? PracticallyEqualSeconds
        : DefaultPracticallyEqualSeconds;
}

/// <summary>
/// One car of a ranking by a ranged time (07 §7: NT lo/mid/hi, s; the same shape serves a finish time). Hi may be +∞
/// (unknown strategy, 07 §13 П5). <see cref="TieOrder"/> is the display tie key of П4 (order of the last reliable line
/// crossing at t: smaller is ahead; −1 none, after all keyed cars, then by <see cref="Id"/>).
/// </summary>
public readonly record struct RangedTime
{
    public RangedTime() { }
    public int Id { get; init; } = -1;
    public int ClassId { get; init; } = -1;
    public double Lo { get; init; } = double.NaN;
    public double Mid { get; init; } = double.NaN;
    public double Hi { get; init; } = double.NaN;
    public int TieOrder { get; init; } = -1;
    /// <summary>Robustness carried to the position (07 §9), e.g. the weakest input of NT.</summary>
    public Strength Strength { get; init; } = Strength.Medium;
}

/// <summary>Position in class with its range (07 §7, 07 §13 П4, П5): Lo = best, Mid = by the centre, Hi = worst.</summary>
public readonly record struct RangedRank
{
    public RangedRank() { }
    public int Id { get; init; } = -1;
    public int ClassId { get; init; } = -1;
    public RangeCell Position { get; init; } = RangeCell.Unknown;
    /// <summary>In a group of practically equal results (П4): shown "≈", the order inside is technical, not a prediction.</summary>
    public bool PracticallyEqual { get; init; }
}

/// <summary>
/// Progress, actual position, same-point gaps and lapping (07 §2, §3), the absolute leader by progress (07 §8.1,
/// 07 §13 case 3, П3) and ranking by ranged times with the rules of 07 §13 П4, П5. Pure functions over progress values;
/// the official <c>CarIdxPosition</c> never decides anything here.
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

    // ------------------------------------------------------------------ ranked ranges (07 §7, 07 §13 П4, П5)

    /// <summary>Times are compared rounded to 0.001 s (07 §13 П4).</summary>
    public static double RoundTime(double seconds) => double.IsFinite(seconds) ? Math.Round(seconds, 3, MidpointRounding.AwayFromZero) : seconds;

    /// <summary>П4: |a − b| &lt; ε≈ after rounding to 0.001 s. ε≈ comes from <paramref name="rules"/> (a setting, DL-023).</summary>
    public static bool ArePracticallyEqual(double a, double b, PositionRules? rules = null)
    {
        if (!double.IsFinite(a) || !double.IsFinite(b)) return false;
        return Math.Abs(RoundTime(a) - RoundTime(b)) < (rules ?? PositionRules.Default).Epsilon;
    }

    /// <summary>
    /// Positions in class by ranged times (07 §7; 07 §13 П4, П5). Only cars of the same class rank against each other.
    /// Centre — by Mid ↑ (0.001 s), ties by <see cref="RangedTime.TieOrder"/>, then Id (display only, П4).
    /// best = 1 + #{j : Hi_j &lt; Lo_i}, worst = 1 + #{j : Lo_j &lt; Hi_i}. An unknown strategy (Hi = +∞) is never
    /// "certainly ahead" of anyone, its Lo counts in everyone's worst, and its own worst is the last place — a bound,
    /// while its centre is ranked like any other (П5). A chain of neighbours by the centre closer than ε≈ is a group of
    /// practically equal results: each member's range covers all positions of the group (П4). If a car of a class has
    /// no known Lo or Mid, no position of that class is shown (П5: the car is not dropped, which would improve the
    /// others). Result order = input order.
    /// </summary>
    public static RangedRank[] RankRanges(IReadOnlyList<RangedTime> cars, PositionRules? rules = null, Freshness freshness = Freshness.Fresh)
    {
        double eps = (rules ?? PositionRules.Default).Epsilon;
        var result = new RangedRank[cars.Count];
        for (int i = 0; i < cars.Count; i++) result[i] = new RangedRank { Id = cars[i].Id, ClassId = cars[i].ClassId };

        var byClass = new Dictionary<int, List<int>>();
        for (int i = 0; i < cars.Count; i++)
        {
            if (!byClass.TryGetValue(cars[i].ClassId, out var list)) byClass[cars[i].ClassId] = list = new List<int>();
            list.Add(i);
        }

        foreach (var members in byClass.Values)
        {
            bool allKnown = true;
            foreach (int i in members)
            {
                var c = cars[i];
                if (!double.IsFinite(c.Lo) || !double.IsFinite(c.Mid) || double.IsNaN(c.Hi) || c.Lo > c.Mid || c.Mid > c.Hi)
                {
                    allKnown = false;
                    break;
                }
            }
            if (!allKnown) continue;   // the class is not ranked: unknown, never a dropped car

            int n = members.Count;
            var lo = new double[n];
            var mid = new double[n];
            var hi = new double[n];
            for (int k = 0; k < n; k++)
            {
                var c = cars[members[k]];
                lo[k] = RoundTime(c.Lo);
                mid[k] = RoundTime(c.Mid);
                hi[k] = RoundTime(c.Hi);
            }

            var order = new int[n];
            for (int k = 0; k < n; k++) order[k] = k;
            Array.Sort(order, (x, y) =>
            {
                int byMid = mid[x].CompareTo(mid[y]);
                if (byMid != 0) return byMid;
                int tx = cars[members[x]].TieOrder, ty = cars[members[y]].TieOrder;
                if ((tx >= 0) != (ty >= 0)) return tx >= 0 ? -1 : 1;
                if (tx != ty) return tx.CompareTo(ty);
                return cars[members[x]].Id.CompareTo(cars[members[y]].Id);
            });

            var center = new int[n];
            for (int r = 0; r < n; r++) center[order[r]] = r + 1;

            var best = new int[n];
            var worst = new int[n];
            for (int k = 0; k < n; k++)
            {
                int ahead = 0, maybe = 0;
                for (int j = 0; j < n; j++)
                {
                    if (j == k) continue;
                    if (hi[j] < lo[k]) ahead++;
                    if (lo[j] < hi[k]) maybe++;
                }
                best[k] = Math.Min(1 + ahead, center[k]);
                worst[k] = Math.Max(1 + maybe, center[k]);
            }

            // П4: chains of neighbours by the centre closer than ε≈.
            var equal = new bool[n];
            int start = 0;
            for (int r = 1; r <= n; r++)
            {
                bool chained = r < n && Math.Abs(mid[order[r]] - mid[order[r - 1]]) < eps;
                if (chained) continue;
                if (r - start >= 2)
                    for (int g = start; g < r; g++)
                    {
                        int k = order[g];
                        best[k] = Math.Min(best[k], start + 1);
                        worst[k] = Math.Max(worst[k], r);
                        equal[k] = true;
                    }
                start = r;
            }

            for (int k = 0; k < n; k++)
            {
                int i = members[k];
                result[i] = result[i] with
                {
                    Position = RangeCell.Known(best[k], center[k], worst[k], ValueOrigin.Estimated, freshness, cars[i].Strength),
                    PracticallyEqual = equal[k],
                };
            }
        }
        return result;
    }
}
