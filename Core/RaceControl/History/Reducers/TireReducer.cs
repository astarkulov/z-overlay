using System.Collections.Immutable;
using ApexHUD.Core.RaceControl.Contracts;

namespace ApexHUD.Core.RaceControl.History.Reducers;

/// <summary>Kind of a tyre-age value (07 §5.4).</summary>
public enum TireAgeKind : byte
{
    /// <summary>"?": not computable (no basis, a lap that is not known yet, an unknown wheel).</summary>
    Unknown = 0,
    /// <summary>Exact age: no uncertain visit and no observation break after the last known change.</summary>
    Exact = 1,
    /// <summary>[laps − lap(v_unk); laps − lap(v_known)].</summary>
    Range = 2,
    /// <summary>"≥ n": no known change; <see cref="TireAgeRange.High"/> is +∞.</summary>
    AtLeast = 3,
}

/// <summary>Tyre age in laps (07 §5.4). Unknown: both bounds NaN; AtLeast: <see cref="High"/> = +∞.</summary>
public readonly record struct TireAgeRange(TireAgeKind Kind, double Low, double High)
{
    public static TireAgeRange Unknown => new(TireAgeKind.Unknown, double.NaN, double.NaN);
    public bool IsKnown => Kind != TireAgeKind.Unknown;

    /// <summary>
    /// «в разрыве не наблюдалось» (05 §7.3, DL-027; 07 §13 П11 з3): an observation gap that split nothing (a short gap
    /// with the car on the track at both boundaries) lies after the last point the age is counted from. The age
    /// continues as if there was no service in it — an assumption, not a fact: the Λ_min threshold does not prove that
    /// the tyres were not changed. Set only on a known age, and only by <see cref="TireReducer.Age(RaceHistoryState, EntryHistory, double)"/>.
    /// </summary>
    public bool UnobservedGap { get; init; }
}

/// <summary>
/// Tyre history of an entry (05 §6.2, 06 §5.1 <c>TireSet</c>, 07 §5.4) and the only implementation of the tyre-age
/// formula. Not an event handler: <see cref="RaceReducer"/> calls <see cref="Derive"/> after every applied event, and the
/// tyre projection of each changed entry is derived again from its visits, stints, laps and active marks. So it never
/// depends on the path of edits (a retracted mark leaves no trace, SC-08) and stays a pure function of the fold.
/// <para>
/// Outcome per visit and wheel (05 §6.2): from the active marks of the visit (<see cref="WheelOutcome"/>); a visit
/// without a tyre mark is <see cref="TyreChangeOutcome.Unknown"/> — "не видели ≠ не делали" (04 §6.2). Several active
/// marks on one visit: a later mark (by the Seq of its <c>Added</c>) overrides an earlier one for every wheel it does not
/// leave Unknown. SDK tyre counters of the own car (<c>OwnPitServiceObserved</c>) are BLOCKED until live check
/// (03 §4) and are not used.
/// </para>
/// <para>
/// Observation gaps (05 §7.3, three notions kept apart: the gap is a fact, the stint boundary a decision of the
/// reducers, the service in the gap stays unknown; DL-022, DL-025, DL-027):
/// <list type="bullet">
/// <item>Car on pit road or in the box at a gap boundary, any gap length: the history has a visit with an unknown end or
/// start (<see cref="PitReducer"/>). Without a Pit Wall mark on it its tyre outcome is Unknown like any unobserved visit,
/// so the age is a range from it. A Pit Wall mark on such a visit is what the user saw and is used as on any visit.</item>
/// <item>Car on the track at both boundaries, gap not shorter than Λ_min (and <c>ProcessRestart</c>): the history split
/// the stint — a stint after the first one that began without a visit (<see cref="StintRecord.StartVisit"/> = 0). Such a
/// break is treated like an unobserved visit at the moment the observation resumed: tyres may have been changed in it,
/// but no change, no visit and no tyre set is invented. Its lap is the stint's start lap (laps completed when it began,
/// learned from its first lap); until that lap is known the age is "?".</item>
/// <item>Car on the track at both boundaries, shorter gap: nothing is split and nothing is invented; the tyre knowledge
/// is not raised either. The age continues from the same basis, labelled «в разрыве не наблюдалось»
/// (<see cref="TireAgeRange.UnobservedGap"/>, <see cref="Age(RaceHistoryState, EntryHistory, double)"/>): the threshold
/// is no proof that the tyres were not changed. A later "не меняли" does not remove the label (the gap is before it);
/// a later known or uncertain change does.</item>
/// </list>
/// </para>
/// <para>
/// Laps of a visit = laps completed at the tyre change (stall start, else entry, stall end, exit), from the lap records:
/// low = the last lap that crossed before it (or the coverage base), high = the first lap after it − 1. They differ only
/// when laps around the visit were lost. A known change uses low as v_known and, when high is larger, high as v_unk (the
/// change happened somewhere in low…high: a range, not a false exact age); an uncertain visit uses high (the lower bound
/// is not overstated). With no lap after the visit, high = low unless a history gap lies between them (then unknown → "?").
/// </para>
/// </summary>
public static class TireReducer
{
    private const WheelSet FL = WheelSet.FrontLeft, FR = WheelSet.FrontRight, RL = WheelSet.RearLeft, RR = WheelSet.RearRight;

    /// <summary>Basis that gives "?" (07 §5.4: no basis).</summary>
    private static WheelAgeBasis UnknownBasis => new(-1, -1, -1);

    // ------------------------------------------------------------------ the formula (07 §5.4)

    /// <summary>
    /// Age of one wheel at <paramref name="lapsNow"/> laps completed (07 §5.4):
    /// no v_unk → exact <c>L − lap(v_known)</c>; with v_unk → <c>[L − lap(v_unk), L − lap(v_known)]</c>;
    /// no v_known → <c>[L − lap(v_unk or history start), ∞)</c> ("≥ n"); no basis or a lap after <paramref name="lapsNow"/> → "?".
    /// </summary>
    public static TireAgeRange WheelAge(WheelAgeBasis basis, double lapsNow)
    {
        if (!double.IsFinite(lapsNow) || lapsNow < 0) return TireAgeRange.Unknown;
        if (basis.KnownChangeLap >= 0)
        {
            if (basis.KnownChangeLap > lapsNow) return TireAgeRange.Unknown;
            double hi = lapsNow - basis.KnownChangeLap;
            if (basis.UncertainLap <= basis.KnownChangeLap) return new(TireAgeKind.Exact, hi, hi);
            if (basis.UncertainLap > lapsNow) return TireAgeRange.Unknown;
            double lo = lapsNow - basis.UncertainLap;
            return lo == hi ? new(TireAgeKind.Exact, hi, hi) : new(TireAgeKind.Range, lo, hi);
        }
        int from = basis.UncertainLap >= 0 ? basis.UncertainLap : basis.HistoryStartLap;
        if (from < 0 || from > lapsNow) return TireAgeRange.Unknown;
        return new(TireAgeKind.AtLeast, lapsNow - from, double.PositiveInfinity);
    }

    /// <summary>
    /// Age of the car's tyres: the envelope over the four wheels (lowest low, highest high). One unknown wheel → "?";
    /// an open upper end on any wheel → "≥".
    /// </summary>
    public static TireAgeRange Age(TireHistory tires, double lapsNow)
    {
        ArgumentNullException.ThrowIfNull(tires);
        var a = WheelAge(tires.FrontLeft, lapsNow);
        var b = WheelAge(tires.FrontRight, lapsNow);
        var c = WheelAge(tires.RearLeft, lapsNow);
        var d = WheelAge(tires.RearRight, lapsNow);
        if (!a.IsKnown || !b.IsKnown || !c.IsKnown || !d.IsKnown) return TireAgeRange.Unknown;
        double lo = Math.Min(Math.Min(a.Low, b.Low), Math.Min(c.Low, d.Low));
        double hi = Math.Max(Math.Max(a.High, b.High), Math.Max(c.High, d.High));
        if (double.IsPositiveInfinity(hi)) return new(TireAgeKind.AtLeast, lo, hi);
        return new(lo == hi ? TireAgeKind.Exact : TireAgeKind.Range, lo, hi);
    }

    /// <summary>
    /// Age of the entry's tyres (<see cref="Age(TireHistory, double)"/>) with the label «в разрыве не наблюдалось»
    /// (<see cref="TireAgeRange.UnobservedGap"/>) when, for any wheel, an observation gap ends after the last point its
    /// age is counted from. A pure function of the state; the projection itself is not changed.
    /// </summary>
    public static TireAgeRange Age(RaceHistoryState s, EntryHistory en, double lapsNow)
    {
        ArgumentNullException.ThrowIfNull(s);
        ArgumentNullException.ThrowIfNull(en);
        var age = Age(en.Tires, lapsNow);
        if (!age.IsKnown) return age;
        bool gap = UnobservedGap(s, en, FL) || UnobservedGap(s, en, FR) || UnobservedGap(s, en, RL) || UnobservedGap(s, en, RR);
        return gap ? age with { UnobservedGap = true } : age;
    }

    /// <summary>
    /// True when an observation gap that is not represented in the basis of <paramref name="wheel"/> ends after the last
    /// point the age is counted from (05 §7.3, П11 з3): that point is the latest Changed, Unknown or PossiblyChanged visit
    /// (its end: the exit, the first moment seen after a gap) or observation break (its resumption), else the start of the
    /// entry's history. A gap inside such a visit, or the gap a break was split at, ends at that point and does not count;
    /// "не меняли" visits are skipped (a confirmation after the gap does not resolve it). LateJoin (the history start) and
    /// SkippedUnknownEvents (not a loss of observation) are not gaps here.
    /// </summary>
    public static bool UnobservedGap(RaceHistoryState s, EntryHistory en, WheelSet wheel)
    {
        ArgumentNullException.ThrowIfNull(s);
        ArgumentNullException.ThrowIfNull(en);
        double from = BasisEnd(en, wheel);
        if (double.IsPositiveInfinity(from)) return false;
        foreach (var g in s.Gaps)
        {
            if (g.Reason is GapReason.LateJoin or GapReason.SkippedUnknownEvents) continue;
            double end = double.IsNaN(g.To) ? double.PositiveInfinity : g.To;
            if (end > from) return true;
        }
        return false;
    }

    /// <summary>
    /// Outcome of one mark set for <paramref name="wheel"/> (04 §6.1–6.2, 05 §6.2):
    /// PW-10 → Unknown; a wheel in <see cref="ObservationMarks.ChangedWheels"/> → Changed; PW-05 → NotChanged;
    /// PW-02/03/04 without PW-09 (the whole stop was seen) → the other wheels NotChanged; otherwise PW-01 → PossiblyChanged
    /// ("поднимали ≠ 4 шины"); otherwise Unknown (PW-09: only what was seen is recorded).
    /// </summary>
    public static TyreChangeOutcome WheelOutcome(in ObservationMarks marks, WheelSet wheel)
    {
        if (marks.Has(ObservationKind.Missed)) return TyreChangeOutcome.Unknown;
        if ((marks.ChangedWheels & wheel) != 0) return TyreChangeOutcome.Changed;
        if (marks.Has(ObservationKind.TyresNotChanged)) return TyreChangeOutcome.NotChanged;
        bool tyreMark = marks.Has(ObservationKind.FourTyres) || marks.Has(ObservationKind.TwoTyres) || marks.Has(ObservationKind.Wheels);
        if (tyreMark && !marks.Has(ObservationKind.Partial)) return TyreChangeOutcome.NotChanged;
        if (marks.Has(ObservationKind.JackedUp)) return TyreChangeOutcome.PossiblyChanged;
        return TyreChangeOutcome.Unknown;
    }

    // ------------------------------------------------------------------ derivation (called by RaceReducer)

    /// <summary>
    /// Re-derives visit binding of marks and the tyre history of every entry that the event changed
    /// (<paramref name="after"/>'s entry differs from <paramref name="before"/>'s) and of <paramref name="markedEntry"/>
    /// (the entry of an observation event, −1 otherwise).
    /// </summary>
    internal static RaceHistoryState Derive(RaceHistoryState before, RaceHistoryState after, int markedEntry, bool observationEvent)
    {
        var entries = after.Entries;
        for (int i = 0; i < entries.Length; i++)
        {
            var en = entries[i];
            var old = i < before.Entries.Length ? before.Entries[i] : null;
            if (ReferenceEquals(en, old) && i != markedEntry) continue;

            // Marks and visit binding change only with an observation event or with the visits themselves; otherwise (laps,
            // stints, coverage) the wheel outcomes of the previous derivation still hold and only the laps are recomputed.
            // This keeps the fold linear: the observations are not scanned on every lap (B-14).
            ImmutableArray<ManualObservation>? active = null;
            if (observationEvent || old is null || !ReferenceEquals(en.Visits, old.Visits) || !Matches(en.Tires.Visits, en.Visits))
            {
                active = ObservationReducer.ActiveOf(after, i);
                en = ObservationReducer.SyncVisits(en, active.Value);
            }
            en = DeriveEntry(after, en, active);
            if (!ReferenceEquals(en, entries[i])) entries = entries.SetItem(i, en);
        }
        return entries == after.Entries ? after : after with { Entries = entries };
    }

    /// <summary>
    /// The tyre projection of one entry; returns <paramref name="en"/> itself when nothing changes. With
    /// <paramref name="active"/> null the wheel outcomes are taken from the entry's current tyre history (same visits,
    /// same marks), otherwise they are derived from the active marks.
    /// </summary>
    internal static EntryHistory DeriveEntry(RaceHistoryState s, EntryHistory en, ImmutableArray<ManualObservation>? active)
    {
        var visits = en.Visits;
        int nv = visits.Count;
        if (active is null && !Matches(en.Tires.Visits, visits)) active = ObservationReducer.ActiveOf(s, en.EntryId);
        var outcomes = nv == 0 ? Array.Empty<TireVisitOutcome>() : new TireVisitOutcome[nv];
        var keys = nv == 0 ? Array.Empty<double>() : new double[nv];
        var low = nv == 0 ? Array.Empty<int>() : new int[nv];
        var high = nv == 0 ? Array.Empty<int>() : new int[nv];

        // Visit order keys (time of the tyre change), non-decreasing in visit order.
        double prev = double.NegativeInfinity;
        for (int i = 0; i < nv; i++)
        {
            double t = ChangeTime(visits[i]);
            prev = double.IsNaN(t) ? prev : Math.Max(prev, t);
            keys[i] = prev;
        }
        LapsAt(s, en, keys, low, high);

        if (active is null)
        {
            int i = 0;
            foreach (var o in en.Tires.Visits)
            {
                outcomes[i] = o with { Lap = low[i] };
                i++;
            }
        }
        else
        {
            for (int i = 0; i < nv; i++)
            {
                var v = visits[i];
                var fl = TyreChangeOutcome.Unknown; var fr = fl; var rl = fl; var rr = fl;
                foreach (var o in active.Value)
                {
                    if (o.VisitNumber != v.VisitNumber) continue;
                    var m = o.Marks;
                    fl = Override(fl, WheelOutcome(in m, FL));
                    fr = Override(fr, WheelOutcome(in m, FR));
                    rl = Override(rl, WheelOutcome(in m, RL));
                    rr = Override(rr, WheelOutcome(in m, RR));
                }
                bool manual = (fl | fr | rl | rr) != TyreChangeOutcome.Unknown;
                outcomes[i] = new TireVisitOutcome(v.VisitNumber, low[i], fl, fr, rl, rr, manual ? ValueOrigin.Manual : ValueOrigin.Unknown);
            }
        }

        var tires = en.Tires;
        var next = new TireHistory
        {
            Visits = SameVisits(tires.Visits, outcomes) ? tires.Visits : ImmutableList.Create(outcomes),
            Sets = Sets(tires.Sets, outcomes),
            FrontLeft = Basis(en, outcomes, keys, low, high, FL),
            FrontRight = Basis(en, outcomes, keys, low, high, FR),
            RearLeft = Basis(en, outcomes, keys, low, high, RL),
            RearRight = Basis(en, outcomes, keys, low, high, RR),
        };
        bool same = ReferenceEquals(next.Visits, tires.Visits) && ReferenceEquals(next.Sets, tires.Sets)
            && next.FrontLeft == tires.FrontLeft && next.FrontRight == tires.FrontRight
            && next.RearLeft == tires.RearLeft && next.RearRight == tires.RearRight;
        if (!same) en = en with { Tires = next };
        return StintStarts(en, outcomes);
    }

    // ------------------------------------------------------------------ helpers

    /// <summary>Moment of the tyre change of a visit: stall start, else entry, stall end, exit; NaN when none is known.</summary>
    private static double ChangeTime(PitVisit v) =>
        double.IsFinite(v.StallStart) ? v.StallStart
        : double.IsFinite(v.EntryTime) ? v.EntryTime
        : double.IsFinite(v.StallEnd) ? v.StallEnd
        : double.IsFinite(v.ExitTime) ? v.ExitTime
        : double.NaN;

    /// <summary>A later mark overrides an earlier one, except where it knows nothing.</summary>
    private static TyreChangeOutcome Override(TyreChangeOutcome current, TyreChangeOutcome later) =>
        later == TyreChangeOutcome.Unknown ? current : later;

    /// <summary>
    /// Laps completed at each moment of <paramref name="keys"/>: <paramref name="low"/> = the last lap that crossed at or
    /// before it (else the coverage base, −1 when unknown), <paramref name="high"/> = the first lap after it − 1; without a
    /// later lap = low, unless a history gap lies in between (−1). Binary search per moment (laps are ordered by number,
    /// so by crossing), so a lap event costs O(visits · log² laps), not O(laps) (B-14).
    /// </summary>
    private static void LapsAt(RaceHistoryState s, EntryHistory en, double[] keys, int[] low, int[] high)
    {
        var laps = en.Laps;
        for (int k = 0; k < keys.Length; k++)
        {
            double t = keys[k];
            // A visit with no known moment at all has no lap.
            if (double.IsNegativeInfinity(t)) { low[k] = high[k] = -1; continue; }

            int next = FirstCrossingAfter(laps, t);
            int prev = next - 1;
            while (prev >= 0 && double.IsNaN(laps[prev].CrossingTime)) prev--;
            low[k] = prev >= 0 ? laps[prev].LapNumber : en.Coverage.StartLap;
            if (next < laps.Count)
            {
                high[k] = laps[next].LapNumber - 1;
                continue;
            }
            double from = prev >= 0 ? laps[prev].CrossingTime
                : double.IsFinite(en.Coverage.StartSessionTime) ? en.Coverage.StartSessionTime
                : en.FirstSeenSessionTime;
            high[k] = low[k] < 0 || GapReducer.GapDuring(s, from, t) ? -1 : low[k];
        }
    }

    /// <summary>Index of the first lap with a known crossing after <paramref name="t"/>, or the lap count when none.</summary>
    private static int FirstCrossingAfter(ImmutableList<LapRecord> laps, double t)
    {
        int lo = 0, hi = laps.Count;
        while (lo < hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            int j = mid;
            while (j < hi && double.IsNaN(laps[j].CrossingTime)) j++;   // laps without a crossing are skipped
            if (j == hi) hi = mid;
            else if (laps[j].CrossingTime > t) hi = j;
            else lo = j + 1;
        }
        while (lo < laps.Count && double.IsNaN(laps[lo].CrossingTime)) lo++;
        return lo;
    }

    /// <summary>
    /// Basis of one wheel (07 §5.4), scanning back from now over visits and observation breaks: the last Changed visit is
    /// v_known; the latest Unknown / PossiblyChanged visit or break after it is v_unk. NotChanged does not reset the age.
    /// A point whose lap is needed but unknown gives "?".
    /// </summary>
    private static WheelAgeBasis Basis(EntryHistory en, TireVisitOutcome[] outcomes, double[] keys, int[] low, int[] high, WheelSet wheel)
    {
        int start = en.Coverage.StartLap;
        var stints = en.Stints;
        int vi = outcomes.Length - 1;
        int si = stints.Count - 1;
        bool uncertain = false;
        int uncertainLap = -1;
        while (true)
        {
            // Next point back in time: a break (stint ≥ 2 that began without a visit) or a visit. On a tie the visit is the
            // later one: the observation resumed, then the visit was seen.
            while (si >= 1 && stints[si].StartVisit != 0) si--;
            bool hasBreak = si >= 1;
            bool hasVisit = vi >= 0;
            if (!hasBreak && !hasVisit) break;
            double breakKey = hasBreak ? BreakKey(stints[si]) : double.NegativeInfinity;
            if (hasBreak && (!hasVisit || breakKey > keys[vi]))
            {
                if (!uncertain)
                {
                    uncertain = true;
                    uncertainLap = stints[si].StartLap;
                    if (uncertainLap < 0) return UnknownBasis;
                }
                si--;
                continue;
            }

            var o = Of(outcomes[vi], wheel);
            if (o == TyreChangeOutcome.Changed)
            {
                int known = low[vi];
                if (known < 0) return UnknownBasis;
                if (uncertain) return new WheelAgeBasis(known, uncertainLap, start);
                // Laps around the change were lost: it happened with low…high laps done — a range, not a false exact age.
                if (high[vi] < 0) return UnknownBasis;
                return new WheelAgeBasis(known, high[vi] > known ? high[vi] : -1, start);
            }
            if (!uncertain && o is TyreChangeOutcome.Unknown or TyreChangeOutcome.PossiblyChanged)
            {
                uncertain = true;
                uncertainLap = high[vi];
                if (uncertainLap < 0) return UnknownBasis;
            }
            vi--;
        }
        return new WheelAgeBasis(-1, uncertain ? uncertainLap : -1, start);
    }

    private static double BreakKey(StintRecord st) => double.IsNaN(st.StartTime) ? double.PositiveInfinity : st.StartTime;

    /// <summary>
    /// Session time where the last point of the basis of <paramref name="wheel"/> ends, walking back over visits and
    /// breaks in the order of <see cref="Basis"/>: a break — its resumption (+∞ when unknown); a visit that is not
    /// "не меняли" — its exit (+∞ while it is open: the car is still in the pits), else its latest known moment; none —
    /// the start of the entry's history (−∞ when unknown, so any gap counts).
    /// </summary>
    private static double BasisEnd(EntryHistory en, WheelSet wheel)
    {
        var visits = en.Visits;
        var outcomes = en.Tires.Visits;
        bool matched = Matches(outcomes, visits);
        int nv = visits.Count;
        var keys = nv == 0 ? Array.Empty<double>() : new double[nv];
        double prev = double.NegativeInfinity;
        for (int i = 0; i < nv; i++)
        {
            double t = ChangeTime(visits[i]);
            prev = double.IsNaN(t) ? prev : Math.Max(prev, t);
            keys[i] = prev;
        }

        var stints = en.Stints;
        int vi = nv - 1;
        int si = stints.Count - 1;
        while (true)
        {
            while (si >= 1 && stints[si].StartVisit != 0) si--;
            bool hasBreak = si >= 1;
            bool hasVisit = vi >= 0;
            if (!hasBreak && !hasVisit) break;
            double breakKey = hasBreak ? BreakKey(stints[si]) : double.NegativeInfinity;
            if (hasBreak && (!hasVisit || breakKey > keys[vi])) return breakKey;

            // Outcomes not derived for these visits (not a folded state): every visit counts as unobserved.
            var o = matched ? Of(outcomes[vi], wheel) : TyreChangeOutcome.Unknown;
            if (o != TyreChangeOutcome.NotChanged) return VisitEndTime(visits[vi]);
            vi--;
        }
        return double.IsFinite(en.Coverage.StartSessionTime) ? en.Coverage.StartSessionTime
            : double.IsFinite(en.FirstSeenSessionTime) ? en.FirstSeenSessionTime
            : double.NegativeInfinity;
    }

    /// <summary>End of a visit: +∞ while open; else the exit, else the latest known moment, else −∞.</summary>
    private static double VisitEndTime(PitVisit v)
    {
        if (PitReducer.IsOpen(v)) return double.PositiveInfinity;
        if (double.IsFinite(v.ExitTime)) return v.ExitTime;
        double end = double.NegativeInfinity;
        if (double.IsFinite(v.StallEnd)) end = Math.Max(end, v.StallEnd);
        if (double.IsFinite(v.StallStart)) end = Math.Max(end, v.StallStart);
        if (double.IsFinite(v.EntryTime)) end = Math.Max(end, v.EntryTime);
        return end;
    }

    private static TyreChangeOutcome Of(in TireVisitOutcome o, WheelSet wheel) => wheel switch
    {
        WheelSet.FrontLeft => o.FrontLeft,
        WheelSet.FrontRight => o.FrontRight,
        WheelSet.RearLeft => o.RearLeft,
        _ => o.RearRight,
    };

    /// <summary>The tyre outcomes are listed for exactly these visits, in this order.</summary>
    private static bool Matches(ImmutableList<TireVisitOutcome> outcomes, ImmutableList<PitVisit> visits)
    {
        if (outcomes.Count != visits.Count) return false;
        int i = 0;
        foreach (var o in outcomes)
            if (o.VisitNumber != visits[i++].VisitNumber) return false;
        return true;
    }

    private static bool SameVisits(ImmutableList<TireVisitOutcome> current, TireVisitOutcome[] outcomes)
    {
        if (current.Count != outcomes.Length) return false;
        int i = 0;
        foreach (var o in current)
            if (o != outcomes[i++]) return false;
        return true;
    }

    /// <summary>
    /// Tyre sets (06 §5.1 <c>TireSet</c>): set 1 is what the car started or joined on (knowledge Unknown); each visit with
    /// a Changed or PossiblyChanged wheel installs the next set — Changed → Known, PossiblyChanged → Possibly, Unknown →
    /// Unknown, NotChanged → the wheel's knowledge in the previous set. Unobserved visits and breaks install no set: the
    /// number of sets is not invented.
    /// </summary>
    private static ImmutableList<TireSet> Sets(ImmutableList<TireSet> current, TireVisitOutcome[] outcomes)
    {
        var b = ImmutableList.CreateBuilder<TireSet>();
        var last = new TireSet { SetNumber = 1, InstalledVisit = 0, Origin = ValueOrigin.Unknown };
        b.Add(last);
        foreach (var o in outcomes)
        {
            bool installs = Installs(o.FrontLeft) || Installs(o.FrontRight) || Installs(o.RearLeft) || Installs(o.RearRight);
            if (!installs) continue;
            last = new TireSet
            {
                SetNumber = last.SetNumber + 1,
                InstalledVisit = o.VisitNumber,
                FrontLeft = Knowledge(o.FrontLeft, last.FrontLeft),
                FrontRight = Knowledge(o.FrontRight, last.FrontRight),
                RearLeft = Knowledge(o.RearLeft, last.RearLeft),
                RearRight = Knowledge(o.RearRight, last.RearRight),
                Origin = o.Origin,
            };
            b.Add(last);
        }
        if (b.Count == current.Count)
        {
            bool same = true;
            for (int i = 0; i < b.Count && same; i++) same = b[i] == current[i];
            if (same) return current;
        }
        return b.ToImmutable();
    }

    private static bool Installs(TyreChangeOutcome o) => o is TyreChangeOutcome.Changed or TyreChangeOutcome.PossiblyChanged;

    private static WheelKnowledge Knowledge(TyreChangeOutcome o, WheelKnowledge previous) => o switch
    {
        TyreChangeOutcome.Changed => WheelKnowledge.Known,
        TyreChangeOutcome.PossiblyChanged => WheelKnowledge.Possibly,
        TyreChangeOutcome.NotChanged => previous,
        _ => WheelKnowledge.Unknown,
    };

    /// <summary>
    /// <see cref="StintRecord.TyresAtStart"/>: the worst knowledge over the four wheels of the visit that started the
    /// stint (Unknown &lt; PossiblyChanged &lt; NotChanged &lt; Changed); Unknown for a stint begun without a visit.
    /// </summary>
    private static EntryHistory StintStarts(EntryHistory en, TireVisitOutcome[] outcomes)
    {
        var stints = en.Stints;
        for (int i = 0; i < stints.Count; i++)
        {
            var st = stints[i];
            var at = TyreChangeOutcome.Unknown;
            if (st.StartVisit > 0)
            {
                foreach (var o in outcomes)
                {
                    if (o.VisitNumber != st.StartVisit) continue;
                    at = Worst(Worst(o.FrontLeft, o.FrontRight), Worst(o.RearLeft, o.RearRight));
                    break;
                }
            }
            if (at != st.TyresAtStart) stints = stints.SetItem(i, st with { TyresAtStart = at });
        }
        return ReferenceEquals(stints, en.Stints) ? en : en with { Stints = stints };
    }

    private static TyreChangeOutcome Worst(TyreChangeOutcome a, TyreChangeOutcome b) => Rank(a) <= Rank(b) ? a : b;

    private static int Rank(TyreChangeOutcome o) => o switch
    {
        TyreChangeOutcome.Unknown => 0,
        TyreChangeOutcome.PossiblyChanged => 1,
        TyreChangeOutcome.NotChanged => 2,
        _ => 3,
    };
}
