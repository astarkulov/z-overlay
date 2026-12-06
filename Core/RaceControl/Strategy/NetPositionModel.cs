using ApexHUD.Core.RaceControl.Contracts;

namespace ApexHUD.Core.RaceControl.Strategy;

/// <summary>
/// Inputs of the net time of one entry (07 §7). Ranges come from the models that own them: n — <see cref="StopsModel"/>,
/// E[L_stop] — <see cref="PitLossModel.ExpectedStopLoss"/>, ρ — <see cref="PitLossModel.CurrentVisitRemainder"/>.
/// This type only combines them; it never re-derives any of them.
/// </summary>
public readonly record struct NetTimeInput
{
    public NetTimeInput() { }
    /// <summary>EntryId.</summary>
    public int Id { get; init; } = -1;
    public int ClassId { get; init; } = -1;
    /// <summary>G_i: same-point gap to the class leader on track (07 §3.1), s; 0 for the leader. NaN unknown.</summary>
    public double Gap { get; init; } = double.NaN;
    /// <summary>n_i: remaining stops after the current visit (07 §5; 07 §13 П1). Hi may be +∞ (unknown strategy, П5).</summary>
    public RangeCell Stops { get; init; } = RangeCell.Unknown;
    /// <summary>E[L_stop,i] (07 §4.3). Not needed when n is 0 at both ends.</summary>
    public RangeCell StopLoss { get; init; } = RangeCell.Unknown;
    /// <summary>
    /// The car is on pit road in an open visit: its remainder ρ is the current pit, counted once — here and not in
    /// <see cref="Stops"/> (07 §13 case 1, П1).
    /// </summary>
    public bool OnPitRoad { get; init; }
    /// <summary>ρ_i ≥ 0 (07 §7, 07 §13 case 2). Used only when <see cref="OnPitRoad"/>; unknown there → NT unknown.</summary>
    public RangeCell Remainder { get; init; } = RangeCell.Unknown;
    /// <summary>Display tie key of 07 §13 П4 (<see cref="NetPositionModel.TieOrders"/>): smaller is ahead; −1 none.</summary>
    public int TieOrder { get; init; } = -1;
    /// <summary>Freshness of G (the live sample of the car).</summary>
    public Freshness Freshness { get; init; } = Freshness.Fresh;
}

/// <summary>Net position of one entry (07 §7) with the numbers behind it, for <see cref="EntryStrategy"/> and the explanations.</summary>
public sealed record NetPositionResult
{
    public int Id { get; init; } = -1;
    public int ClassId { get; init; } = -1;
    /// <summary>R_i = ρ_i + n_i·E[L_stop,i], s (07 §7).</summary>
    public RangeCell Remaining { get; init; } = RangeCell.Unknown;
    /// <summary>NT_i = G_i + R_i, s: "чистое время" relative to the class leader on track (07 §7).</summary>
    public RangeCell NetTime { get; init; } = RangeCell.Unknown;
    /// <summary>
    /// Position in class by NT (07 §7, 07 §13 П4, П5): Lo = best, Mid = by the centre, Hi = worst. "Чистая (с учётом
    /// питов)", never "фактическая". <see cref="ValueFlags.Ambiguous"/> marks a group of practically equal results (≈).
    /// </summary>
    public RangeCell Position { get; init; } = RangeCell.Unknown;
    /// <summary>NT_i − min NT of the class (by the centre), s (07 §7). Lo is not below 0.</summary>
    public RangeCell NetGap { get; init; } = RangeCell.Unknown;
    /// <summary>П4: in a group of practically equal results; the order inside is technical, not a prediction.</summary>
    public bool PracticallyEqual { get; init; }
}

/// <summary>
/// Base net position (07 §7, ST-01 MVP: number of stops × typical loss) with the edge-case rules of 07 §13 that belong
/// to MATH-02 (cases 1, 2, 5, 6, 7, 12; DL-017, DL-023):
/// <list type="bullet">
/// <item>the current pit is counted once: ρ for the open visit, never also as a future stop (case 1, П1);</item>
/// <item>ρ is never negative (case 2) — <see cref="PitLossModel.CurrentVisitRemainder"/>;</item>
/// <item>unknown data never improves anyone: an unknown n, E[L] or ρ makes NT unknown and the whole class is not
/// ranked ("?"), an unknown strategy (n_hi = +∞) only widens the bounds (case 7, П5) —
/// <see cref="PositionModel.RankRanges"/>;</item>
/// <item>practically equal results (|ΔNT_mid| &lt; ε≈, a setting, 1.0 s by default) get overlapping ranges and "≈";
/// the deterministic tie key is for display only and is neither a predicted winner nor the official classification
/// (cases 5, 6, П4);</item>
/// <item>positions only inside the class (case 12).</item>
/// </list>
/// Pure functions, no state, no IO.
/// </summary>
public static class NetPositionModel
{
    // ------------------------------------------------------------------ R and NT (07 §7)

    /// <summary>
    /// R_i = ρ_i + n_i·E[L_stop,i] for each end of the ranges: lo = ρ_lo + n_lo·L_lo, mid = ρ_mid + n_mid·L_mid,
    /// hi = ρ_hi + n_hi·L_hi (+∞ when n_hi is unbounded). ρ = 0 when the car is not on pit road; E[L] is not needed when
    /// no stop is left at either end. Unknown when an input that is needed is unknown — never 0 (04 §3 p.2).
    /// </summary>
    public static RangeCell Remaining(in NetTimeInput input)
    {
        var n = input.Stops;
        if (!n.IsKnown || n.Lo < 0) return RangeCell.Unknown;

        var strength = n.Strength;
        var flags = n.Flags & (ValueFlags.Provisional | ValueFlags.InputsStale);
        var freshness = n.Freshness;

        double cLo = 0, cMid = 0, cHi = 0;
        if (n.Hi > 0)
        {
            var l = input.StopLoss;
            if (!l.IsKnown || !double.IsFinite(l.Hi) || l.Lo < 0) return RangeCell.Unknown;
            cLo = n.Lo * l.Lo;
            cMid = n.Mid * l.Mid;
            cHi = double.IsPositiveInfinity(n.Hi) ? double.PositiveInfinity : n.Hi * l.Hi;
            strength = Weakest(strength, l.Strength);
            flags |= l.Flags & (ValueFlags.Provisional | ValueFlags.InputsStale | ValueFlags.UnderCaution);
            freshness = Worst(freshness, l.Freshness);
        }

        double rLo = 0, rMid = 0, rHi = 0;
        if (input.OnPitRoad)
        {
            var r = input.Remainder;
            if (!r.IsKnown || !double.IsFinite(r.Hi) || r.Lo < 0) return RangeCell.Unknown;
            (rLo, rMid, rHi) = (r.Lo, r.Mid, r.Hi);
            strength = Weakest(strength, r.Strength);
            flags |= r.Flags & (ValueFlags.Provisional | ValueFlags.InputsStale | ValueFlags.UnderCaution);
            freshness = Worst(freshness, r.Freshness);
        }

        double lo = rLo + cLo, mid = rMid + cMid, hi = rHi + cHi;
        if (double.IsPositiveInfinity(hi)) flags |= ValueFlags.AtLeast;
        // Each end is a sum of the same ends, so lo ≤ mid ≤ hi holds for valid ranges; clamp only rounding noise.
        mid = Math.Clamp(mid, lo, hi);
        return RangeCell.Known(lo, mid, hi, ValueOrigin.Estimated, freshness, strength, flags);
    }

    /// <summary>NT_i = G_i + R_i (07 §7). G is a measured gap without a range; unknown G → unknown NT.</summary>
    public static RangeCell NetTime(in NetTimeInput input)
    {
        if (!double.IsFinite(input.Gap) || input.Gap < 0) return RangeCell.Unknown;
        var r = Remaining(input);
        if (!r.IsKnown) return RangeCell.Unknown;
        var flags = r.Flags;
        if (input.Freshness >= Freshness.Stale) flags |= ValueFlags.InputsStale;
        return RangeCell.Known(input.Gap + r.Lo, input.Gap + r.Mid, input.Gap + r.Hi, ValueOrigin.Estimated,
            Worst(r.Freshness, input.Freshness), r.Strength, flags);
    }

    // ------------------------------------------------------------------ ranking (07 §7, 07 §13 П4, П5)

    /// <summary>
    /// Net positions of all entries, each ranked only inside its class (07 §13 case 12) by
    /// <see cref="PositionModel.RankRanges"/>: centre by NT_mid ↑ (0.001 s), ties by <see cref="NetTimeInput.TieOrder"/>
    /// then the id (display only, П4); best = 1 + #{NT_j,hi &lt; NT_i,lo}, worst = 1 + #{NT_j,lo &lt; NT_i,hi};
    /// practically equal neighbours (ε≈ of <paramref name="rules"/>) share all positions of their group and are marked
    /// <see cref="ValueFlags.Ambiguous"/> (≈). A class with any unknown NT is not ranked at all: its cars keep unknown
    /// positions ("?") instead of a ranking that silently drops a car (П5). <paramref name="underCaution"/> marks the
    /// result: losses under a caution are smaller and the assumption is less accurate (07 §7).
    /// Result order = input order.
    /// </summary>
    public static NetPositionResult[] Rank(IReadOnlyList<NetTimeInput> inputs, PositionRules? rules = null,
        bool underCaution = false, CancellationToken cancellation = default)
    {
        var results = new NetPositionResult[inputs.Count];
        var times = new RangedTime[inputs.Count];
        var nets = new RangeCell[inputs.Count];
        for (int i = 0; i < inputs.Count; i++)
        {
            cancellation.ThrowIfCancellationRequested();   // between participants (05 §8)
            var input = inputs[i];
            var remaining = Remaining(input);
            var nt = NetTime(input);
            nets[i] = nt;
            results[i] = new NetPositionResult { Id = input.Id, ClassId = input.ClassId, Remaining = remaining, NetTime = nt };
            times[i] = nt.IsKnown
                ? new RangedTime { Id = input.Id, ClassId = input.ClassId, Lo = nt.Lo, Mid = nt.Mid, Hi = nt.Hi, TieOrder = input.TieOrder, Strength = nt.Strength }
                : new RangedTime { Id = input.Id, ClassId = input.ClassId, TieOrder = input.TieOrder };
        }

        var ranks = PositionModel.RankRanges(times, rules);

        // NT_min of each ranked class, by the centre.
        var minMid = new Dictionary<int, double>();
        for (int i = 0; i < inputs.Count; i++)
        {
            if (!ranks[i].Position.IsKnown) continue;
            double m = PositionModel.RoundTime(nets[i].Mid);
            if (!minMid.TryGetValue(inputs[i].ClassId, out double cur) || m < cur) minMid[inputs[i].ClassId] = m;
        }

        for (int i = 0; i < inputs.Count; i++)
        {
            var rank = ranks[i];
            if (!rank.Position.IsKnown) continue;
            var nt = nets[i];
            var flags = nt.Flags & (ValueFlags.InputsStale | ValueFlags.Provisional);
            if (rank.PracticallyEqual) flags |= ValueFlags.Ambiguous;
            if (underCaution) flags |= ValueFlags.UnderCaution;
            var position = rank.Position with { Freshness = nt.Freshness, Flags = rank.Position.Flags | flags };

            double min = minMid[inputs[i].ClassId];
            double gLo = Math.Max(0, PositionModel.RoundTime(nt.Lo) - min);
            double gMid = Math.Max(0, PositionModel.RoundTime(nt.Mid) - min);
            double gHi = double.IsPositiveInfinity(nt.Hi) ? double.PositiveInfinity : Math.Max(gMid, PositionModel.RoundTime(nt.Hi) - min);
            gLo = Math.Min(gLo, gMid);
            var gap = RangeCell.Known(gLo, gMid, gHi, ValueOrigin.Estimated, nt.Freshness, nt.Strength,
                flags | (nt.Flags & ValueFlags.AtLeast));

            results[i] = results[i] with { Position = position, NetGap = gap, PracticallyEqual = rank.PracticallyEqual };
        }
        return results;
    }

    // ------------------------------------------------------------------ П4 tie key

    /// <summary>
    /// The last reliable line crossing of an entry at the moment of the computation (07 §13 П4): the latest lap with a
    /// time source <see cref="LapTimeSource.SdkLastLap"/> or <see cref="LapTimeSource.CrossingDelta"/> (07 §2.3), not
    /// <see cref="LapFlags.Backfilled"/> and not on a data gap (<see cref="LapFlags.AfterGap"/>, 07 §6.1); an
    /// unreliable last lap falls back to the previous reliable one. (−1, NaN) when there is none.
    /// </summary>
    public static (int Laps, double Time) LastReliableCrossing(EntryHistory entry)
    {
        for (int i = entry.Laps.Count - 1; i >= 0; i--)
        {
            var lap = entry.Laps[i];
            if (lap.Source is not (LapTimeSource.SdkLastLap or LapTimeSource.CrossingDelta)) continue;
            if ((lap.Flags & (LapFlags.Backfilled | LapFlags.AfterGap)) != 0) continue;
            if (!double.IsFinite(lap.CrossingTime)) continue;
            return (lap.LapNumber, lap.CrossingTime);
        }
        return (-1, double.NaN);
    }

    /// <summary>
    /// Display tie keys of 07 §13 П4 from the last reliable crossings: more completed laps first, then the earlier
    /// crossing; 0 is the first. Entries without a reliable crossing get −1 (after all keyed entries, then by id —
    /// <see cref="PositionModel.RankRanges"/>). The key is taken at the moment t, so it is the same in every scenario.
    /// </summary>
    public static int[] TieOrders(IReadOnlyList<(int Laps, double Time)> crossings)
    {
        var order = new List<int>();
        for (int i = 0; i < crossings.Count; i++)
            if (crossings[i].Laps >= 0 && double.IsFinite(crossings[i].Time)) order.Add(i);
        order.Sort((a, b) =>
        {
            int byLaps = crossings[b].Laps.CompareTo(crossings[a].Laps);
            if (byLaps != 0) return byLaps;
            int byTime = crossings[a].Time.CompareTo(crossings[b].Time);
            return byTime != 0 ? byTime : a.CompareTo(b);
        });
        var keys = new int[crossings.Count];
        Array.Fill(keys, -1);
        for (int r = 0; r < order.Count; r++) keys[order[r]] = r;
        return keys;
    }

    // ------------------------------------------------------------------ unknown age after a gap (06 §14.4, П7, П11 з)

    /// <summary>
    /// Remaining stops when the age of the current fuel stint is known only from below (06 §14.4: the start of the stint
    /// was not observed — a process restart or a long gap split it): П7 with a_hi unbounded. With Ŝ' lo/mid/hi of the
    /// entry (<see cref="StopsEstimate.StintCapacity"/>, already grown to a_lo by П8):
    /// n_lo = n(Ŝ_hi', a_lo), n_mid = n(Ŝ_mid', Ŝ_mid'), n_hi = n(Ŝ_lo', Ŝ_lo') (+1 when a short stint was seen, П10) —
    /// min(a_hi, Ŝ') = Ŝ': the fuel left is never negative and the centre does not assume a refuel that was not seen.
    /// Window [P, P + max(0, Ŝ_hi' − a_lo)] — the start is now because nothing excludes an empty tank (П10 data
    /// condition). Stops during the gap are therefore never 0 by assumption; with an unknown capacity the result is
    /// unknown ("?"). Formulas are <see cref="StopsModel.StopsFor"/>; nothing is re-derived.
    /// </summary>
    public static StopsEstimate WithUnknownUpperAge(StopsEstimate estimate, double ageLo, double progress, double distance,
        StopsRules? rules = null)
    {
        rules ??= StopsRules.Default;
        var cap = estimate.StintCapacity;
        if (!cap.IsKnown || !double.IsFinite(cap.Hi) || !(cap.Lo > 0) || !double.IsFinite(progress) || !double.IsFinite(distance))
            return estimate with { StopsRemaining = RangeCell.Unknown, PitWindowLaps = RangeCell.Unknown, PlannedStopLaps = Array.Empty<int>() };
        double aLo = double.IsFinite(ageLo) && ageLo >= 0 ? ageLo : 0;
        bool grow = rules.CapacityGrowsWithAge;
        int nLo = StopsModel.StopsFor(cap.Hi, aLo, distance, grow);
        int nMid = StopsModel.StopsFor(cap.Mid, cap.Mid, distance, grow);
        int nHi = StopsModel.StopsFor(cap.Lo, cap.Lo, distance, grow) + (estimate.ShortStintSeen ? 1 : 0);
        if (nLo < 0 || nMid < 0 || nHi < 0)
            return estimate with { StopsRemaining = RangeCell.Unknown, PitWindowLaps = RangeCell.Unknown, PlannedStopLaps = Array.Empty<int>() };
        double lo = Math.Min(nLo, Math.Min(nMid, nHi));
        double hi = Math.Max(nHi, Math.Max(nLo, nMid));
        var strength = Weakest(cap.Strength, Strength.Weak);
        var stops = RangeCell.Known(lo, Math.Clamp(nMid, lo, hi), hi, ValueOrigin.Estimated, cap.Freshness, strength);

        RangeCell window = RangeCell.Unknown;
        if (hi > 0)
        {
            double wLo = Math.Floor(progress + 1e-9);
            double wHi = Math.Max(wLo, Math.Floor(progress + Math.Max(0, cap.Hi - aLo) + 1e-9));
            window = RangeCell.Known(wLo, wLo, wHi, ValueOrigin.Predicted, cap.Freshness, strength);
        }
        return estimate with
        {
            StopsRemaining = stops,
            PitWindowLaps = window,
            AgeLo = aLo,
            AgeHi = double.PositiveInfinity,
            Notes = estimate.Notes | StopsRuleNotes.UnknownStop | StopsRuleNotes.WindowStartsNow,
            PlannedStopLaps = StopsModel.PlannedStopLaps(progress, cap.Mid, cap.Mid, nMid),
            FinalStintLaps = StopsModel.FinalStintLaps(progress, distance, cap.Mid, cap.Mid, nMid),
        };
    }

    // ------------------------------------------------------------------ helpers

    internal static Strength Weakest(Strength a, Strength b) => a < b ? a : b;

    internal static Freshness Worst(Freshness a, Freshness b) => a > b ? a : b;
}
