using ApexHUD.Core.RaceControl.Contracts;

namespace ApexHUD.Core.RaceControl.Strategy;

/// <summary>Direction of a stationary-time deviation over the 07 §4.4 threshold (07 §13 П6: both directions count).</summary>
public enum StationaryDeviation : byte
{
    None = 0,
    /// <summary>Longer than usual: possibly tyres, driver, repair (07 §4.4).</summary>
    Longer = 1,
    /// <summary>Shorter than usual: splash, stop-and-go, short top-up — indistinguishable for a rival (07 §4.1).</summary>
    Shorter = 2,
}

/// <summary>What a stop was compared with (07 §4.4).</summary>
public enum StationaryBasis : byte
{
    /// <summary>Not evaluated: not a completed Stop, no stationary time, or no baseline yet.</summary>
    None = 0,
    /// <summary>The entry's own median: ≥ 3 green Stops without a driver change, threshold max(3 s, 3·σ̂_i).</summary>
    Entry = 1,
    /// <summary>The class median: fewer own stops, threshold max(5 s, 3·σ̂_c).</summary>
    Class = 2,
    /// <summary>
    /// Stop with a driver change of at least <see cref="PitAnomaly.DriverChangeMinSeconds"/>: never an anomaly in the
    /// verdict and the alert (07 §12); for the stint rules see <see cref="PitAnomaly.StintAnomalyTest"/> (П6, DL-069).
    /// </summary>
    DriverChange = 3,
}

/// <summary>Robust centre and spread of stationary times (07 §1: med, σ̂ = 1.4826·MAD). Unknown: NaN, Count 0.</summary>
public readonly record struct StationaryBaseline(double Median, double Sigma, int Count)
{
    public static StationaryBaseline None => new(double.NaN, double.NaN, 0);

    public bool IsKnown => Count > 0 && double.IsFinite(Median);
}

/// <summary>
/// 07 §4.4 verdict for one visit. A hint, never a claim (07 §4.4): "possibly tyres, driver or repair — check". For a
/// rival the stationary time itself is an inference (07 §4.1), so is the verdict.
/// </summary>
public readonly record struct StationaryVerdict
{
    public StationaryVerdict() { }
    public int VisitNumber { get; init; }
    /// <summary>S of the visit, s.</summary>
    public double Stationary { get; init; } = double.NaN;
    /// <summary>The median compared with (S̃_i or S̃_c), s.</summary>
    public double Reference { get; init; } = double.NaN;
    /// <summary>σ̂ of the baseline (0 when it has a single value), s.</summary>
    public double Sigma { get; init; } = double.NaN;
    /// <summary>Allowed deviation, s.</summary>
    public double Threshold { get; init; } = double.NaN;
    /// <summary>S − reference, s (signed).</summary>
    public double Deviation { get; init; } = double.NaN;
    public StationaryBasis Basis { get; init; }
    public StationaryDeviation Kind { get; init; }
    /// <summary>A driver change is attached to the visit: the probable cause to name in the alert (07 §4.4).</summary>
    public bool DriverChanged { get; init; }
    public bool UnderCaution { get; init; }

    /// <summary>The stop was compared with a baseline (or exempted as a driver change).</summary>
    public bool Evaluated => Basis != StationaryBasis.None;
    public bool IsAnomaly => Kind != StationaryDeviation.None;

    /// <summary>Alert kind for MATH-02 (04 §7.4); <see cref="AlertKind.Unknown"/> when there is nothing to report.</summary>
    public AlertKind AlertKind => Kind switch
    {
        StationaryDeviation.Longer => AlertKind.StationaryLonger,
        StationaryDeviation.Shorter => AlertKind.StationaryShorter,
        _ => AlertKind.Unknown,
    };
}

/// <summary>
/// Result of the 07 §13 П6 check of a completed stop with a driver change for the stint rules П6, П7, П10, П11
/// (decisions of the user DL-069, DL-070 option A): the stop against the comparable stops with a driver change in the
/// class — the stop itself included when it is comparable, the same method as the class base of 07 §4.4 for stops
/// without one — when at least one other such stop exists; else against the class stops without a driver change (the
/// samples never mix); threshold max(5 s, 3·σ̂) in both directions. Not <see cref="Confirmed"/> — outside the threshold,
/// no base, or no known S — the stop counts for those rules as a stop of unknown purpose (П7). Never used for the 07
/// §4.4 verdict or the alert. With two stops in the base an anomaly cannot be found (the threshold is always larger
/// than the deviation) — the small-sample limit accepted by the user (07 П6, DL-070); confirmed proves no full refuel.
/// </summary>
public readonly record struct DriverChangeStopCheck
{
    public DriverChangeStopCheck() { }
    public int VisitNumber { get; init; }
    /// <summary>S of the stop, s.</summary>
    public double Stationary { get; init; } = double.NaN;
    /// <summary>Median of the base, s; NaN without a base.</summary>
    public double Reference { get; init; } = double.NaN;
    /// <summary>σ̂ of the base (0 for a single value), s.</summary>
    public double Sigma { get; init; } = double.NaN;
    /// <summary>max(5 s, 3·σ̂), s.</summary>
    public double Threshold { get; init; } = double.NaN;
    /// <summary>S − reference, s (signed).</summary>
    public double Deviation { get; init; } = double.NaN;
    /// <summary>
    /// Stops in the base: with a driver change, the stop itself included when it is green (07 П6, DL-070); without a
    /// driver change (the fallback), never the stop itself.
    /// </summary>
    public int BaseCount { get; init; }
    /// <summary>No other comparable stop with a driver change in the class: the base is the class stops without one.</summary>
    public bool BaseWithoutDriverChange { get; init; }
    /// <summary>|deviation| ≤ threshold: the stop is not different from comparable stops — it closes a full stint on the usual П6, П11 (а) terms.</summary>
    public bool Confirmed { get; init; }
}

/// <summary>
/// Stationary-time anomalies of 07 §4.4 with the edge-case rules of 07 §13 (П6): the threshold works in both
/// directions; anomalous stops do not enter the entry's median S̃_i; a stop with a driver change of at least 30 s is not
/// an anomaly in the verdict and the alert (07 §12, 03 SDK-10: the swap timer). What StopsModel needs to decide that a
/// repair, penalty, splash-and-dash or an unconfirmed driver change does not close a full stint (07 §13 cases 9, 14,
/// П6 with DL-069) is <see cref="StintAnomalyTest"/> — pass it to <see cref="StopsModel.CompletedStintsFrom"/>; for a
/// stop with a driver change it does not use the 30 s exemption (<see cref="CheckDriverChangeStop"/>). The type of a
/// future stop and the stops of one type for E[S | type] (07 §4.3, DL-067) are here too:
/// <see cref="FutureStopHasDriverChange"/>, <see cref="ClassBaseline"/>, <see cref="TypicalStops"/>. Visit phases and
/// kinds come from PitStateTracker (07 §4.1), not re-derived here. Pure functions, no state, no IO.
/// </summary>
public static class PitAnomaly
{
    /// <summary>Own green Stops without a driver change needed to compare with the entry's own median (07 §4.4).</summary>
    public const int MinOwnStops = 3;
    /// <summary>Lower bound of the threshold against the entry's own median, s.</summary>
    public const double OwnFloorSeconds = 3.0;
    /// <summary>Lower bound of the threshold against the class median, s.</summary>
    public const double ClassFloorSeconds = 5.0;
    /// <summary>Threshold in σ̂ (07 §4.4).</summary>
    public const double Sigmas = 3.0;
    /// <summary>Driver swap timer (03 SDK-10): a stop with a driver change at least this long is not an anomaly (07 §12).</summary>
    public const double DriverChangeMinSeconds = 30.0;

    // ------------------------------------------------------------------ baselines

    /// <summary>Median and σ̂ = 1.4826·MAD of <paramref name="stationary"/> (non-finite values skipped). σ̂ = 0 for one value.</summary>
    public static StationaryBaseline Baseline(IEnumerable<double> stationary)
    {
        var values = new List<double>();
        foreach (double s in stationary)
            if (double.IsFinite(s) && s >= 0) values.Add(s);
        if (values.Count == 0) return StationaryBaseline.None;
        double median = PaceModel.Median(values);
        var dev = new double[values.Count];
        for (int i = 0; i < dev.Length; i++) dev[i] = Math.Abs(values[i] - median);
        return new StationaryBaseline(median, PaceModel.MadToSigma * PaceModel.Median(dev), values.Count);
    }

    /// <summary>A completed <c>Stop</c> with a known stationary time — the only visits 07 §4.4 compares.</summary>
    public static bool IsComparableStop(PitVisit visit) =>
        visit.Kind == VisitKind.Stop && visit.End == VisitEnd.Completed
        && double.IsFinite(visit.StationarySeconds) && visit.StationarySeconds >= 0;

    /// <summary>A driver change is attached to the visit (driver before and after known and different, 05 §4.2 <c>DriverChanged</c>).</summary>
    public static bool HasDriverChange(PitVisit visit) =>
        visit.DriverBefore >= 0 && visit.DriverAfter >= 0 && visit.DriverBefore != visit.DriverAfter;

    /// <summary>
    /// Type of the entry's future stop (07 §4.3, decision of the user DL-067): true — with a driver change, false —
    /// without. The type of the entry's last comparable stop (<see cref="IsComparableStop"/>, by visit number); an entry
    /// without one takes the type that has more comparable stops in <paramref name="classEntries"/>; a tie or no stops in
    /// the class — without a driver change. A driver change is only what <see cref="HasDriverChange"/> sees (both drivers
    /// known and different). The type only chooses which stationary times E[S | type] uses: it says nothing about fuel,
    /// tyres or the end of a fuel stint (07 §4.3: a fuel stint and a driver stint are different quantities).
    /// </summary>
    public static bool FutureStopHasDriverChange(EntryHistory entry, IEnumerable<EntryHistory> classEntries)
    {
        PitVisit? last = null;
        foreach (var v in entry.Visits)
            if (IsComparableStop(v) && (last is null || v.VisitNumber > last.VisitNumber)) last = v;
        if (last is not null) return HasDriverChange(last);

        int with = 0, without = 0;
        foreach (var other in classEntries)
            foreach (var v in other.Visits)
            {
                if (!IsComparableStop(v)) continue;
                if (HasDriverChange(v)) with++;
                else without++;
            }
        return with > without;
    }

    /// <summary>
    /// Class baseline S̃_c, σ̂_c: green comparable stops of the class entries, with or without a driver change as asked
    /// (07 §4.3 E[S | type]). Robust statistics, so a few anomalous stops of other entries do not move it much; the
    /// per-entry exclusion of П6 applies to S̃_i (<see cref="Classify"/>).
    /// </summary>
    public static StationaryBaseline ClassBaseline(IEnumerable<EntryHistory> classEntries, bool driverChange = false)
    {
        var values = new List<double>();
        foreach (var entry in classEntries)
            foreach (var v in entry.Visits)
                if (IsComparableStop(v) && !v.UnderCaution && HasDriverChange(v) == driverChange)
                    values.Add(v.StationarySeconds);
        return Baseline(values);
    }

    // ------------------------------------------------------------------ verdicts

    /// <summary>
    /// 07 §4.4 for one stop of <paramref name="stationary"/> seconds. With ≥ <see cref="MinOwnStops"/> own stops in
    /// <paramref name="own"/>: against S̃_i, threshold max(3 s, 3·σ̂_i); otherwise against <paramref name="classBaseline"/>,
    /// threshold max(5 s, 3·σ̂_c). A deviation strictly over the threshold is an anomaly in either direction (П6). A
    /// driver change with S ≥ 30 s is exempt (07 §12). No baseline → not evaluated, never "normal by default".
    /// </summary>
    public static StationaryVerdict Evaluate(int visitNumber, double stationary, bool driverChanged,
        StationaryBaseline own, StationaryBaseline classBaseline, bool underCaution = false)
    {
        var verdict = new StationaryVerdict
        {
            VisitNumber = visitNumber, Stationary = stationary, DriverChanged = driverChanged, UnderCaution = underCaution,
        };
        if (!double.IsFinite(stationary) || stationary < 0) return verdict;
        if (driverChanged && stationary >= DriverChangeMinSeconds)
            return verdict with { Basis = StationaryBasis.DriverChange };

        StationaryBasis basis;
        StationaryBaseline b;
        double floor;
        if (own.Count >= MinOwnStops && own.IsKnown) (basis, b, floor) = (StationaryBasis.Entry, own, OwnFloorSeconds);
        else if (classBaseline.IsKnown) (basis, b, floor) = (StationaryBasis.Class, classBaseline, ClassFloorSeconds);
        else return verdict;

        double sigma = double.IsFinite(b.Sigma) ? b.Sigma : 0;
        double threshold = Math.Max(floor, Sigmas * sigma);
        double deviation = stationary - b.Median;
        var kind = Math.Abs(deviation) > threshold
            ? (deviation > 0 ? StationaryDeviation.Longer : StationaryDeviation.Shorter)
            : StationaryDeviation.None;
        return verdict with
        {
            Reference = b.Median, Sigma = sigma, Threshold = threshold, Deviation = deviation, Basis = basis, Kind = kind,
        };
    }

    /// <summary>
    /// Verdicts for every comparable stop of <paramref name="entry"/> in visit order, each "at the moment of the stop"
    /// (07 §13 E16): S̃_i is the median of the entry's earlier green stops without a driver change that were not
    /// anomalous (П6). Other visits get no verdict.
    /// </summary>
    public static IReadOnlyList<StationaryVerdict> Classify(EntryHistory entry, StationaryBaseline classBaseline)
    {
        var visits = new List<PitVisit>(entry.Visits);
        visits.Sort((a, b) => a.VisitNumber.CompareTo(b.VisitNumber));
        var normal = new List<double>();
        var result = new List<StationaryVerdict>();
        foreach (var v in visits)
        {
            if (!IsComparableStop(v)) continue;
            bool dc = HasDriverChange(v);
            var own = normal.Count >= MinOwnStops ? Baseline(normal) : StationaryBaseline.None;
            var verdict = Evaluate(v.VisitNumber, v.StationarySeconds, dc, own, classBaseline, v.UnderCaution);
            result.Add(verdict);
            if (verdict.Evaluated && !verdict.IsAnomaly && !dc && !v.UnderCaution) normal.Add(v.StationarySeconds);
        }
        return result;
    }

    /// <summary>
    /// The 07 §4.4 verdict as a predicate: a visit is anomalous when its verdict says so. A stop without a verdict (no
    /// baseline yet) is not called anomalous here; StopsModel then treats it as an ordinary stop, as 07 §5.2 does before
    /// any statistics exist. A stop with a driver change of at least 30 s is never anomalous here (07 §12) — for the
    /// stint rules use <see cref="StintAnomalyTest"/>, which does not take that exemption (П6, DL-069).
    /// </summary>
    public static Func<PitVisit, bool> AnomalyTest(IReadOnlyList<StationaryVerdict> verdicts)
    {
        var anomalous = new HashSet<int>();
        foreach (var v in verdicts)
            if (v.IsAnomaly) anomalous.Add(v.VisitNumber);
        return visit => anomalous.Contains(visit.VisitNumber);
    }

    /// <summary>
    /// The stint-end test of 07 §13 П6, П7, П10, П11 as a predicate for <see cref="StopsModel.CompletedStintsFrom"/>
    /// (decisions of the user DL-069, DL-070). A completed <c>Stop</c> with a driver change (<see cref="HasDriverChange"/>) is
    /// anomalous unless <see cref="CheckDriverChangeStop"/> confirms it against comparable stops of the class — whatever
    /// its length: the 30 s exemption of the verdict (07 §12) proves no end of a full fuel stint, and the length of a
    /// stop by itself proves no refuel. Every other visit — a stop without a driver change, an open visit (П1) — is
    /// anomalous when its 07 §4.4 verdict is (<see cref="AnomalyTest"/>), as before. The verdicts and alerts of 07 §4.4
    /// and the samples of E[S | type] are not affected.
    /// </summary>
    /// <param name="entry">The entry whose stints are built.</param>
    /// <param name="verdicts">Its 07 §4.4 verdicts (<see cref="Classify"/>).</param>
    /// <param name="classEntries">The entries of its class (the entry itself included) — the comparable observations.</param>
    public static Func<PitVisit, bool> StintAnomalyTest(EntryHistory entry, IReadOnlyList<StationaryVerdict> verdicts,
        IReadOnlyList<EntryHistory> classEntries)
    {
        var verdict = AnomalyTest(verdicts);
        int entryId = entry.EntryId;
        return visit => visit.Kind == VisitKind.Stop && visit.End == VisitEnd.Completed && HasDriverChange(visit)
            ? !CheckDriverChangeStop(entryId, visit, classEntries).Confirmed
            : verdict(visit);
    }

    /// <summary>
    /// 07 §13 П6 (DL-069, DL-070 option A) for one completed stop with a driver change of entry <paramref name="entryId"/>:
    /// the base is the median and σ̂ (07 §1) of the comparable stops with a driver change in the class — green completed
    /// <c>Stop</c>s with a known S (<see cref="IsComparableStop"/>, not under caution) of every entry, the stop itself
    /// included when it is one of them: the same method as the class base of 07 §4.4 (<see cref="ClassBaseline"/>) for
    /// stops without a driver change. That base counts only with at least one other such stop; otherwise the base is the
    /// class stops without a driver change (the stop, having a change, is never in it). A stop under caution is checked
    /// against the green bases and is never in a base. Threshold max(<see cref="ClassFloorSeconds"/>,
    /// <see cref="Sigmas"/>·σ̂) in both directions; within it — confirmed. No base, or no known S of the stop — not confirmed.
    /// </summary>
    public static DriverChangeStopCheck CheckDriverChangeStop(int entryId, PitVisit visit, IEnumerable<EntryHistory> classEntries)
    {
        var check = new DriverChangeStopCheck { VisitNumber = visit.VisitNumber, Stationary = visit.StationarySeconds };
        if (!IsComparableStop(visit)) return check;
        var with = new List<double>();
        var without = new List<double>();
        int others = 0;   // comparable green stops with a driver change other than this one
        foreach (var other in classEntries)
            foreach (var v in other.Visits)
            {
                if (!IsComparableStop(v) || v.UnderCaution) continue;
                if (!HasDriverChange(v)) { without.Add(v.StationarySeconds); continue; }
                with.Add(v.StationarySeconds);   // the stop itself included (DL-070), when green
                if (!(other.EntryId == entryId && v.VisitNumber == visit.VisitNumber)) others++;
            }
        bool fallback = others == 0;
        var b = Baseline(fallback ? without : with);
        check = check with { BaseWithoutDriverChange = fallback, BaseCount = b.Count };
        if (!b.IsKnown) return check;
        double sigma = double.IsFinite(b.Sigma) ? b.Sigma : 0;
        double threshold = Math.Max(ClassFloorSeconds, Sigmas * sigma);
        double deviation = visit.StationarySeconds - b.Median;
        return check with
        {
            Reference = b.Median, Sigma = sigma, Threshold = threshold, Deviation = deviation,
            Confirmed = Math.Abs(deviation) <= threshold,
        };
    }

    /// <summary>
    /// Stationary times of the entry's typical stops of one type (07 §4.3 E[S_i | type]): green comparable stops, with
    /// or without a driver change, that are not anomalous by <paramref name="verdicts"/>.
    /// </summary>
    public static IReadOnlyList<double> TypicalStops(EntryHistory entry, IReadOnlyList<StationaryVerdict> verdicts, bool driverChange)
    {
        var anomalous = new HashSet<int>();
        foreach (var v in verdicts)
            if (v.IsAnomaly) anomalous.Add(v.VisitNumber);
        var result = new List<double>();
        foreach (var v in entry.Visits)
            if (IsComparableStop(v) && !v.UnderCaution && HasDriverChange(v) == driverChange && !anomalous.Contains(v.VisitNumber))
                result.Add(v.StationarySeconds);
        return result;
    }
}
