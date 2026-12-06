using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.Telemetry.Engines;

namespace ApexHUD.Core.RaceControl.Strategy;

/// <summary>Own-car service order (07 §4.3). Depends on the series (03 SDK-20): always an assumption (16 L-18).</summary>
public enum ServiceRule : byte
{
    /// <summary>Fuel, then tyres: S = F/r + T_tyres. iRacing default since 2026 S3 (03 SDK-20).</summary>
    Sequential = 0,
    /// <summary>Fuel and tyres at once: S = max(F/r, T_tyres). IMSA, NEC, DTM (03 SDK-20).</summary>
    Simultaneous = 1,
}

/// <summary>
/// The service rule in use and where it came from. It is never a measurement: <see cref="Origin"/> is
/// <see cref="ValueOrigin.UserAssumption"/> whether it is the default for the series tag or the user's choice, and the
/// UI labels it "допущение" (16 L-18; changed in What-If).
/// </summary>
public readonly record struct ServiceRuleChoice(ServiceRule Rule, bool FromSeriesTag)
{
    public ValueOrigin Origin => ValueOrigin.UserAssumption;
    public bool IsAssumption => true;
}

/// <summary>Own-car stationary estimate of a future stop (07 §4.3, §5.1, E7). NaN = unknown.</summary>
public readonly record struct OwnServiceEstimate
{
    public OwnServiceEstimate() { }
    /// <summary>F: litres this stop adds (FuelTracker's fuel to add, at most the allowed tank).</summary>
    public double RefuelLiters { get; init; } = double.NaN;
    /// <summary>r, L/s (FuelTracker / RefuelRateStore).</summary>
    public double RefuelRateLps { get; init; } = double.NaN;
    /// <summary>F / r, s.</summary>
    public double RefuelSeconds { get; init; } = double.NaN;
    /// <summary>T_tyres: an assumption or the own past stops, s.</summary>
    public double TyreSeconds { get; init; } = double.NaN;
    /// <summary>S by <see cref="Rule"/>, s.</summary>
    public double StationarySeconds { get; init; } = double.NaN;
    public ServiceRule Rule { get; init; }
    /// <summary>The result is a model (<see cref="ValueOrigin.Estimated"/>) resting on the service-rule assumption.</summary>
    public ValueOrigin Origin { get; init; }
    /// <summary>The service rule is an assumption (16 L-18) — always true, shown with the value.</summary>
    public bool RuleIsAssumption { get; init; } = true;
}

/// <summary>Inputs of the loss of one visit (07 §4.2, §4.3). Progress is on the 07 §2.1 scale (completed laps + fraction).</summary>
public readonly record struct VisitLossInput
{
    public VisitLossInput() { }
    public int VisitNumber { get; init; }
    /// <summary>Λ = t_exit − t_entry, only when both were observed (PitStateTracker), s.</summary>
    public double LaneSeconds { get; init; } = double.NaN;
    /// <summary>S, s.</summary>
    public double StationarySeconds { get; init; } = double.NaN;
    /// <summary>R_sec: the car's own clean pass of [p_in − 1, p_out − 1] (<see cref="PitLossModel.TryReferencePass"/>), s.</summary>
    public double ReferencePassSeconds { get; init; } = double.NaN;
    /// <summary>Median of clean passes of the same stretch by class cars, used when the own pass was not clean, s.</summary>
    public double ClassReferencePassSeconds { get; init; } = double.NaN;
    /// <summary>p_in.</summary>
    public double EntryProgress { get; init; } = double.NaN;
    /// <summary>p_out.</summary>
    public double ExitProgress { get; init; } = double.NaN;
    /// <summary>P̂: pace of the stint before the stop until 3 clean laps after the exit, then the current pace, s/lap.</summary>
    public double Pace { get; init; } = double.NaN;
    public bool UnderCaution { get; init; }
}

/// <summary>
/// Time lost on a pit visit against an ordinary pass of the same stretch (07 §4.2, §4.3), the expected loss of a
/// future stop, the remainder of the current visit (07 §7, 07 §13 case 2) and the own-car stationary time by the
/// service rule (07 §4.3, E7). Inputs come from the phase 2 algorithms: Λ and S from PitStateTracker, R_sec from
/// RaceTimingTracker.TryCleanPassSeconds, fuel to add and refuel rate from FuelTracker — nothing of them is re-derived
/// here. Pure functions, no state, no IO.
/// </summary>
public static class PitLossModel
{
    /// <summary>Clean laps after the exit that make N final (07 §4.3).</summary>
    public const int FinalAfterCleanLaps = 3;
    /// <summary>Class visits for a strong expected loss (07 §9: ≥ 3 strong, 1–2 medium).</summary>
    public const int StrongClassVisits = 3;
    /// <summary>Own stops of a type needed before the entry's own median replaces the class one (07 §4.3).</summary>
    public const int MinOwnStopsForExpected = 2;

    // ------------------------------------------------------------------ the stretch of the visit

    /// <summary>
    /// Laps of a visit: k_in — the lap driven when the car entered, k_out — when it left; numbered like
    /// <see cref="LapRecord.LapNumber"/> (lap k ends when P reaches k), so k = floor(P) + 1. A pit lane across the line
    /// gives k_out = k_in + 1.
    /// </summary>
    public static (int EntryLap, int ExitLap) VisitLaps(double entryProgress, double exitProgress)
        => ((int)Math.Floor(entryProgress) + 1, (int)Math.Floor(exitProgress) + 1);

    /// <summary>
    /// R_sec (07 §4.3): the time car <paramref name="carIdx"/> took on its previous lap over [p_in − 1, p_out − 1],
    /// only if that pass was clean (RaceTimingTracker.TryCleanPassSeconds: no pit, stop, off-track or data gap). Progress
    /// is absolute on the tracker's scale, so a pit lane across the line is one continuous stretch. False otherwise —
    /// then the class median is used (<see cref="ClassReference"/>) or LL stays unknown.
    /// </summary>
    public static bool TryReferencePass(RaceTimingTracker timing, int carIdx, double entryProgress, double exitProgress, out double seconds)
    {
        seconds = double.NaN;
        if (!double.IsFinite(entryProgress) || !double.IsFinite(exitProgress) || exitProgress <= entryProgress) return false;
        if (!timing.TryCleanPassSeconds(carIdx, entryProgress - 1, exitProgress - 1, out double s)) return false;
        seconds = s;
        return true;
    }

    /// <summary>Median of clean passes of the same stretch by class cars (07 §4.3 fallback); NaN when there is none.</summary>
    public static double ClassReference(IReadOnlyList<double> cleanPasses)
    {
        var values = new List<double>();
        foreach (double p in cleanPasses)
            if (double.IsFinite(p) && p > 0) values.Add(p);
        return PaceModel.Median(values);
    }

    // ------------------------------------------------------------------ loss of a completed visit (07 §4.3, E2)

    /// <summary>
    /// LL = Λ − R_sec, OH = LL − S, N = Σ_{l = k_in..k_out} (T_l − P̂), X = N − LL (07 §4.3). R_sec is the own clean pass
    /// (<see cref="ValueOrigin.Computed"/>) or the class median (<see cref="ValueOrigin.Estimated"/>); with neither, LL,
    /// OH and X are unknown. N needs every lap k_in..k_out with a time; it is provisional until
    /// <see cref="FinalAfterCleanLaps"/> clean laps after k_out; any caution lap of the visit (or a caution visit) marks it.
    /// </summary>
    public static PitLossBreakdown Breakdown(in VisitLossInput input, IReadOnlyList<LapRecord> laps)
    {
        double lane = Positive(input.LaneSeconds);
        double stationary = double.IsFinite(input.StationarySeconds) && input.StationarySeconds >= 0 ? input.StationarySeconds : double.NaN;

        double reference = Positive(input.ReferencePassSeconds);
        var origin = ValueOrigin.Computed;
        if (double.IsNaN(reference))
        {
            reference = Positive(input.ClassReferencePassSeconds);
            origin = double.IsNaN(reference) ? ValueOrigin.Unknown : ValueOrigin.Estimated;
        }

        double laneLoss = lane - reference;            // NaN propagates
        double overhead = laneLoss - stationary;

        double net = double.NaN;
        bool provisional = true, caution = input.UnderCaution;
        if (double.IsFinite(input.EntryProgress) && double.IsFinite(input.ExitProgress) && input.ExitProgress >= input.EntryProgress)
        {
            var (kIn, kOut) = VisitLaps(input.EntryProgress, input.ExitProgress);
            net = NetLoss(laps, kIn, kOut, input.Pace, out bool lapsCaution);
            caution |= lapsCaution;
            provisional = CleanLapsAfter(laps, kOut) < FinalAfterCleanLaps;
        }

        return new PitLossBreakdown
        {
            VisitNumber = input.VisitNumber,
            LaneLoss = laneLoss,
            Overhead = overhead,
            NetLoss = net,
            Extra = net - laneLoss,
            ReferenceOrigin = origin,
            Provisional = provisional,
            UnderCaution = caution,
        };
    }

    /// <summary>
    /// <see cref="Breakdown(in VisitLossInput, IReadOnlyList{LapRecord})"/> for a history visit: Λ, S, R_sec and the
    /// caution mark from the visit. Progress p_in, p_out on the 07 §2.1 scale; the caller converts the visit's lap and
    /// fraction. <paramref name="classReferencePassSeconds"/> is the fallback when the visit has no own R_sec.
    /// </summary>
    public static PitLossBreakdown Breakdown(PitVisit visit, double entryProgress, double exitProgress,
        IReadOnlyList<LapRecord> laps, double pace, double classReferencePassSeconds = double.NaN)
        => Breakdown(new VisitLossInput
        {
            VisitNumber = visit.VisitNumber,
            LaneSeconds = visit.LaneSeconds,
            StationarySeconds = visit.StationarySeconds,
            ReferencePassSeconds = visit.ReferencePassSeconds,
            ClassReferencePassSeconds = classReferencePassSeconds,
            EntryProgress = entryProgress,
            ExitProgress = exitProgress,
            Pace = pace,
            UnderCaution = visit.UnderCaution,
        }, laps);

    /// <summary>N = Σ_{l = k_in..k_out} (T_l − P̂); NaN when P̂ or any lap time of the range is missing.</summary>
    public static double NetLoss(IReadOnlyList<LapRecord> laps, int entryLap, int exitLap, double pace, out bool underCaution)
    {
        underCaution = false;
        if (!double.IsFinite(pace) || pace <= 0 || exitLap < entryLap) return double.NaN;
        double sum = 0;
        for (int k = entryLap; k <= exitLap; k++)
        {
            LapRecord? lap = null;
            foreach (var l in laps)
                if (l.LapNumber == k) { lap = l; break; }
            if (lap is null || !double.IsFinite(lap.LapTime) || lap.LapTime <= 0) return double.NaN;
            if ((lap.Flags & LapFlags.Caution) != 0) underCaution = true;
            sum += lap.LapTime - pace;
        }
        return sum;
    }

    private static int CleanLapsAfter(IReadOnlyList<LapRecord> laps, int exitLap)
    {
        int n = 0;
        foreach (var l in laps)
            if (l.LapNumber > exitLap && PaceModel.IsClean(l)) n++;
        return n;
    }

    // ------------------------------------------------------------------ expected loss of a future stop (07 §4.3)

    /// <summary>
    /// E[S_i | type] (07 §4.3): the entry's own typical stops of this type (with or without a driver change,
    /// <see cref="PitAnomaly.TypicalStops"/>) once there are <see cref="MinOwnStopsForExpected"/>, otherwise the class
    /// baseline of the same type.
    /// </summary>
    public static StationaryBaseline ExpectedStationary(IReadOnlyList<double> ownTypicalStops, StationaryBaseline classBaseline)
        => ownTypicalStops.Count >= MinOwnStopsForExpected ? PitAnomaly.Baseline(ownTypicalStops) : classBaseline;

    /// <summary>
    /// E[LL] = OH_c + E[S] — the lane loss of a stop of this entry, used for the remainder ρ (07 §7). Range: each term
    /// median ± σ̂ (the spread of 07 §4.3), lower end not below 0. Unknown without class visits with a known OH or
    /// without E[S].
    /// </summary>
    public static RangeCell ExpectedLaneLoss(IReadOnlyList<PitLossBreakdown> classVisits, StationaryBaseline expectedStationary,
        Freshness freshness = Freshness.Fresh)
        => Expected(classVisits, expectedStationary, withExtra: false, freshness);

    /// <summary>
    /// E[L_stop,i] = OH_c + E[S_i | type] + X_c (07 §4.3). OH_c and X_c are medians over green visits of the class on
    /// this track (<paramref name="classVisits"/>, caution visits skipped; X_c prefers final N and falls back to
    /// provisional ones, then the value is <see cref="ValueFlags.Provisional"/>). Range: each term median ± σ̂, lower
    /// end not below 0. Strength by 07 §9: ≥ 3 class visits strong, 1–2 medium.
    /// </summary>
    public static RangeCell ExpectedStopLoss(IReadOnlyList<PitLossBreakdown> classVisits, StationaryBaseline expectedStationary,
        Freshness freshness = Freshness.Fresh)
        => Expected(classVisits, expectedStationary, withExtra: true, freshness);

    private static RangeCell Expected(IReadOnlyList<PitLossBreakdown> classVisits, StationaryBaseline s, bool withExtra, Freshness freshness)
    {
        if (!s.IsKnown) return RangeCell.Unknown;
        var oh = new List<double>();
        var xFinal = new List<double>();
        var xProvisional = new List<double>();
        foreach (var v in classVisits)
        {
            if (v.UnderCaution) continue;
            if (double.IsFinite(v.Overhead)) oh.Add(v.Overhead);
            if (double.IsFinite(v.Extra)) (v.Provisional ? xProvisional : xFinal).Add(v.Extra);
        }
        if (oh.Count == 0) return RangeCell.Unknown;
        var ohB = Spread(oh);
        double sSigma = double.IsFinite(s.Sigma) ? s.Sigma : 0;
        double mid = ohB.Median + s.Median;
        double spread = ohB.Sigma + sSigma;
        var flags = ValueFlags.None;
        if (withExtra)
        {
            var x = xFinal.Count > 0 ? xFinal : xProvisional;
            if (x.Count == 0) return RangeCell.Unknown;
            if (xFinal.Count == 0) flags |= ValueFlags.Provisional;
            var xB = Spread(x);
            mid += xB.Median;
            spread += xB.Sigma;
        }
        mid = Math.Max(0, mid);
        var strength = oh.Count >= StrongClassVisits ? Strength.Strong : Strength.Medium;
        return RangeCell.Known(Math.Max(0, mid - spread), mid, mid + spread, ValueOrigin.Estimated, freshness, strength, flags);
    }

    /// <summary>Median and σ̂ of values that may be negative (X can be).</summary>
    private static StationaryBaseline Spread(List<double> values)
    {
        double median = PaceModel.Median(values);
        var dev = new double[values.Count];
        for (int i = 0; i < dev.Length; i++) dev[i] = Math.Abs(values[i] - median);
        return new StationaryBaseline(median, PaceModel.MadToSigma * PaceModel.Median(dev), values.Count);
    }

    // ------------------------------------------------------------------ remainder of the current visit (07 §7, 07 §13 case 2)

    /// <summary>
    /// ρ = max(0, E[LL] − ((t − t_entry) − R_sec · (P − p_in)/(p_out − p_in))) for each end of
    /// <paramref name="expectedLaneLoss"/> (07 §7, E10). The share of the stretch is clamped to [0, 1]. Never negative:
    /// a stop longer than expected leaves nothing to add (07 §13 case 2). While the exit is not seen p_out is the class
    /// median exit (П1). Unknown when an input is unknown.
    /// </summary>
    public static RangeCell CurrentVisitRemainder(double sessionTime, double entryTime, double progress,
        double entryProgress, double exitProgress, double referencePassSeconds, RangeCell expectedLaneLoss)
    {
        if (!expectedLaneLoss.IsKnown || !double.IsFinite(expectedLaneLoss.Hi)) return RangeCell.Unknown;
        if (!double.IsFinite(sessionTime) || !double.IsFinite(entryTime) || sessionTime < entryTime) return RangeCell.Unknown;
        if (!double.IsFinite(progress) || !double.IsFinite(entryProgress) || !double.IsFinite(exitProgress)
            || exitProgress <= entryProgress) return RangeCell.Unknown;
        double reference = Positive(referencePassSeconds);
        if (double.IsNaN(reference)) return RangeCell.Unknown;

        double share = Math.Clamp((progress - entryProgress) / (exitProgress - entryProgress), 0, 1);
        double lost = (sessionTime - entryTime) - reference * share;
        return RangeCell.Known(
            Math.Max(0, expectedLaneLoss.Lo - lost),
            Math.Max(0, expectedLaneLoss.Mid - lost),
            Math.Max(0, expectedLaneLoss.Hi - lost),
            ValueOrigin.Estimated, expectedLaneLoss.Freshness, expectedLaneLoss.Strength,
            expectedLaneLoss.Flags & (ValueFlags.Provisional | ValueFlags.UnderCaution | ValueFlags.InputsStale));
    }

    // ------------------------------------------------------------------ own car: stationary time by the service rule

    /// <summary>
    /// Default service rule for <c>WeekendInfo.AltAssetTag</c> (03 SDK-20): IMSA, NEC, DTM — simultaneous; anything else
    /// (empty included) — sequential. An assumption either way (16 L-18).
    /// </summary>
    public static ServiceRuleChoice DefaultServiceRule(string? altAssetTag)
    {
        string tag = (altAssetTag ?? "").Trim();
        bool simultaneous = tag.Equals("IMSA", StringComparison.OrdinalIgnoreCase)
            || tag.Equals("NEC", StringComparison.OrdinalIgnoreCase)
            || tag.Equals("DTM", StringComparison.OrdinalIgnoreCase);
        return new ServiceRuleChoice(simultaneous ? ServiceRule.Simultaneous : ServiceRule.Sequential, FromSeriesTag: tag.Length > 0);
    }

    /// <summary>
    /// Own car (07 §4.3): S = F/r + T_tyres (sequential) or max(F/r, T_tyres) (simultaneous). F = 0 needs no rate. A
    /// missing rate or tyre time leaves S unknown — no built-in constant (FuelTracker has none either).
    /// </summary>
    public static OwnServiceEstimate OwnService(double refuelLiters, double refuelRateLps, double tyreSeconds, ServiceRule rule)
    {
        double liters = double.IsFinite(refuelLiters) ? Math.Max(0, refuelLiters) : double.NaN;
        double refuel = liters == 0 ? 0
            : double.IsFinite(refuelRateLps) && refuelRateLps > 0 ? liters / refuelRateLps : double.NaN;
        double tyres = double.IsFinite(tyreSeconds) && tyreSeconds >= 0 ? tyreSeconds : double.NaN;
        double stationary = rule == ServiceRule.Simultaneous ? Math.Max(refuel, tyres) : refuel + tyres;
        if (double.IsNaN(refuel) || double.IsNaN(tyres)) stationary = double.NaN; // either part unknown → S unknown
        return new OwnServiceEstimate
        {
            RefuelLiters = liters,
            RefuelRateLps = refuelRateLps,
            RefuelSeconds = refuel,
            TyreSeconds = tyres,
            StationarySeconds = stationary,
            Rule = rule,
            Origin = double.IsNaN(stationary) ? ValueOrigin.Unknown : ValueOrigin.Estimated,
        };
    }

    /// <summary>
    /// Own car from the FuelTracker copy (07 §5.1 REUSE): F = <see cref="OwnFuelSample.FuelToAddLiters"/>, at most the
    /// allowed tank C_use (one stop cannot add more), r = <see cref="OwnFuelSample.RefuelRateLps"/>. A short final fill
    /// (07 E7) is just a smaller F. Fuel not available to this client → unknown.
    /// </summary>
    public static OwnServiceEstimate OwnService(in OwnFuelSample fuel, double tyreSeconds, ServiceRule rule)
    {
        if (!fuel.Available || !double.IsFinite(fuel.FuelToAddLiters)) return new OwnServiceEstimate { Rule = rule };
        double liters = double.IsFinite(fuel.TankLiters) && fuel.TankLiters > 0
            ? Math.Min(fuel.FuelToAddLiters, fuel.TankLiters)
            : fuel.FuelToAddLiters;
        return OwnService(liters, fuel.RefuelRateLps, tyreSeconds, rule);
    }

    private static double Positive(double value) => double.IsFinite(value) && value > 0 ? value : double.NaN;
}
