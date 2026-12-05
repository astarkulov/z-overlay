using ApexHUD.Core.RaceControl.Contracts;

namespace ApexHUD.Core.RaceControl.Strategy;

/// <summary>How a completed stint of a rival ended (07 §5.2, 07 §13 П6, П7).</summary>
public enum StintEndKind : byte
{
    /// <summary>Visit kind unknown or end not seen (07 §13: neither fuel nor non-fuel).</summary>
    Unknown = 0,
    /// <summary><c>Stop</c> without a 07 §4.4 anomaly (anomaly decided by PIT-03).</summary>
    NormalStop = 1,
    /// <summary><c>Stop</c> with a 07 §4.4 anomaly in either direction: repair, penalty, splash (07 §13 П6).</summary>
    AnomalousStop = 2,
    DriveThrough = 3,
    TowOrReset = 4,
    Garage = 5,
}

/// <summary>What a stint end means for the fuel stint (07 §13 П6, П7). Chosen by <see cref="StopsRules.EffectOf"/>.</summary>
public enum StopEffect : byte
{
    /// <summary>Unknown reason: maybe refuelled, maybe not — keeps the uncertainty (П7).</summary>
    MaybeFuel = 0,
    /// <summary>No fuel: the fuel stint continues (drive-through, П6).</summary>
    NoFuel = 1,
    /// <summary>Ordinary refuelling stop.</summary>
    Refuel = 2,
    /// <summary>The car starts over with a known state (garage, 07 §13 E15).</summary>
    Reset = 3,
}

/// <summary>One completed stint of a rival in race order (07 §5.2): its length in laps and how it ended.</summary>
public readonly record struct CompletedStint(double Laps, StintEndKind End, bool UnderCaution = false);

/// <summary>Where the stint capacity of an estimate came from (07 §5.1, §5.2, 07 §13 П5).</summary>
public enum StopsBasis : byte
{
    None = 0,
    /// <summary>Own car: <c>FuelTracker</c> via <see cref="OwnFuelSample"/> (07 §5.1).</summary>
    OwnFuel = 1,
    /// <summary>The entry's own full stints.</summary>
    OwnStints = 2,
    /// <summary>Full stints of class cars of the same model (07 §5.2, П5): weak.</summary>
    SameModel = 3,
    /// <summary>Strategy unknown: all class full stints, open upper end (П5).</summary>
    ClassUnknownStrategy = 4,
}

/// <summary>
/// The rules of 07 §13 that MATH-06 proposed and the user has not confirmed yet (DL-015) — П5, П6, П7, П8, П10 —
/// in one place, so a decision changes one value here. <see cref="Default"/> is the rule set of 07 §13.
/// </summary>
public sealed record StopsRules
{
    public static StopsRules Default { get; } = new();

    /// <summary>П6: a normal-stop stint shorter than this share of the median of such stints is "short" (one pass).</summary>
    public double ShortStintFraction { get; init; } = 0.5;
    /// <summary>П10: a short stint in the history raises n_hi by 1 (once) and starts the window now.</summary>
    public bool ShortStintWidensRange { get; init; } = true;
    /// <summary>П7: a stop of unknown reason gives the age range [a_lo, a_hi]; off — the stop is assumed not to refuel.</summary>
    public bool UncertainStopWidensAge { get; init; } = true;
    /// <summary>П8: in n(Ŝ, a) and in the window Ŝ is replaced by max(Ŝ, a).</summary>
    public bool CapacityGrowsWithAge { get; init; } = true;
    /// <summary>П5: no own full stints → full stints of class cars of the same model.</summary>
    public bool SameModelFallback { get; init; } = true;
    /// <summary>П5: no same-model data → strategy "unknown": n_lo/n_mid from all class full stints, n_hi unbounded.</summary>
    public bool ClassFallback { get; init; } = true;

    /// <summary>П6, П7: fuel meaning of a stint end.</summary>
    public StopEffect EffectOf(StintEndKind end) => end switch
    {
        StintEndKind.NormalStop => StopEffect.Refuel,
        StintEndKind.DriveThrough => StopEffect.NoFuel,
        StintEndKind.Garage => StopEffect.Reset,
        // AnomalousStop, TowOrReset, Unknown: the reason is not known (07 §13 general rules, П7)
        _ => StopEffect.MaybeFuel,
    };
}

/// <summary>Inputs of the rival model (07 §5.2, 07 §13 П1, П9). Unknown doubles are NaN.</summary>
public sealed record RivalStopsInput
{
    /// <summary>Completed stints in race order.</summary>
    public IReadOnlyList<CompletedStint> Stints { get; init; } = Array.Empty<CompletedStint>();
    /// <summary>The first stint began at the race start (not a late join, 05 §7.4): its length and the age through it are known.</summary>
    public bool FirstStintStartKnown { get; init; } = true;
    /// <summary>Laps of the open stint: P − p_exit of the last visit (or of the start), 07 §13 П9. 0 while stopped in an open Stop (П1).</summary>
    public double CurrentStintLaps { get; init; } = double.NaN;
    /// <summary>P now, laps (П1: the expected p_out while stopped in the box). The window is in whole laps of this scale.</summary>
    public double Progress { get; init; } = double.NaN;
    /// <summary>D = K_fin − P, laps to the finish lap (07 §13 П9); L_rem for whole-lap inputs (07 §5.2).</summary>
    public double DistanceToFinish { get; init; } = double.NaN;
    /// <summary>Full stints of class cars of the same model (П5), from <see cref="StopsModel.Analyze"/> of those cars.</summary>
    public IReadOnlyList<double> SameModelFullStints { get; init; } = Array.Empty<double>();
    /// <summary>All full stints of the class (П5 "данных нет").</summary>
    public IReadOnlyList<double> ClassFullStints { get; init; } = Array.Empty<double>();
    public Freshness Freshness { get; init; } = Freshness.Fresh;
}

/// <summary>Full stints and age of one entry (07 §5.2, П6, П7, П10).</summary>
public sealed record StintAnalysis
{
    /// <summary>Full stints: ended by a green normal Stop, started at a refuel (or the start), no unknown stop inside, not short.</summary>
    public IReadOnlyList<double> FullStints { get; init; } = Array.Empty<double>();
    /// <summary>Candidates excluded as short (П6); their presence widens the range (П10).</summary>
    public IReadOnlyList<double> ShortStints { get; init; } = Array.Empty<double>();
    /// <summary>a_lo: laps since the last stop of any kind (П7); NaN unknown.</summary>
    public double AgeLo { get; init; } = double.NaN;
    /// <summary>a_hi: laps since the last ordinary refuel (П7); NaN unknown.</summary>
    public double AgeHi { get; init; } = double.NaN;
}

/// <summary>Remaining stops, next pit window and stint capacity of one entry (07 §5). Maps onto <see cref="EntryStrategy"/>.</summary>
public sealed record StopsEstimate
{
    /// <summary>n: "2 (2–3)"; Hi = +∞ with <see cref="ValueFlags.AtLeast"/> for an unknown strategy (П5).</summary>
    public RangeCell StopsRemaining { get; init; } = RangeCell.Unknown;
    /// <summary>Next pit window as lap numbers (completed laps on the scale of P).</summary>
    public RangeCell PitWindowLaps { get; init; } = RangeCell.Unknown;
    /// <summary>Ŝ lo/mid/hi, grown to the age (П8).</summary>
    public RangeCell StintCapacity { get; init; } = RangeCell.Unknown;
    public double AgeLo { get; init; } = double.NaN;
    public double AgeHi { get; init; } = double.NaN;
    public bool ShortStintSeen { get; init; }
    public StopsBasis Basis { get; init; }
    /// <summary>Own car whose fuel is not available to this client: counted as a rival (07 §5.1).</summary>
    public bool OwnFuelUnavailable { get; init; }

    public static StopsEstimate Unknown { get; } = new();
}

/// <summary>
/// Remaining stops and pit windows (07 §5.1, §5.2) with the edge-case rules of 07 §13 (П1, П5–П10).
/// Own car: the values of <c>FuelTracker</c> as copied into <see cref="OwnFuelSample"/> — no second fuel formula.
/// Rivals: stint capacity from full stints only. Unknown stays unknown and never becomes "0 stops".
/// Pure functions, no state, no IO.
/// </summary>
public static class StopsModel
{
    private const double Eps = 1e-9;

    // ------------------------------------------------------------------ n(Ŝ, a) (07 §5.2, П8, П9)

    /// <summary>
    /// n(Ŝ, a) = max(0, ceil((D − (Ŝ − a)) / Ŝ)) with Ŝ replaced by max(Ŝ, a) when <paramref name="growWithAge"/> (П8).
    /// D = laps to the finish lap (П9; L_rem for whole laps). −1 when an input is unknown.
    /// </summary>
    public static int StopsFor(double capacity, double age, double distance, bool growWithAge = true)
    {
        if (!double.IsFinite(capacity) || capacity <= 0 || !double.IsFinite(age) || age < -Eps || !double.IsFinite(distance))
            return -1;
        double s = growWithAge ? Math.Max(capacity, age) : capacity;
        double x = distance - (s - age);
        return x <= Eps ? 0 : (int)Math.Ceiling(x / s - Eps);
    }

    // ------------------------------------------------------------------ stints (07 §5.2, П6, П7, П10)

    /// <summary>Stint end of a visit: Stop → normal or anomalous (07 §4.4 decided by PIT-03); a visit whose end was not seen is unknown.</summary>
    public static StintEndKind EndKindOf(VisitKind kind, VisitEnd end, bool anomalous)
    {
        if (end == VisitEnd.EndUnknown) return StintEndKind.Unknown;
        return kind switch
        {
            VisitKind.Stop => anomalous ? StintEndKind.AnomalousStop : StintEndKind.NormalStop,
            VisitKind.DriveThrough => StintEndKind.DriveThrough,
            VisitKind.TowOrReset => StintEndKind.TowOrReset,
            VisitKind.Garage => StintEndKind.Garage,
            _ => StintEndKind.Unknown,
        };
    }

    /// <summary>
    /// Completed stints of an entry from its history: every closed stint with the kind of the visit that ended it.
    /// <paramref name="isAnomalous"/> is the 07 §4.4 test of PIT-03 (not duplicated here). The first stint start is
    /// known when neither the entry nor the stint has <see cref="CoverageFlags.PartialStart"/>.
    /// </summary>
    public static IReadOnlyList<CompletedStint> CompletedStintsFrom(EntryHistory entry, Func<PitVisit, bool> isAnomalous, out bool firstStintStartKnown)
    {
        firstStintStartKnown = entry.Stints.Count == 0
            ? (entry.Coverage.Flags & CoverageFlags.PartialStart) == 0
            : ((entry.Coverage.Flags | entry.Stints[0].Coverage) & CoverageFlags.PartialStart) == 0;
        var result = new List<CompletedStint>();
        foreach (var stint in entry.Stints)
        {
            if (stint.EndVisit <= 0) continue; // open
            PitVisit? visit = null;
            foreach (var v in entry.Visits)
                if (v.VisitNumber == stint.EndVisit) { visit = v; break; }
            var kind = visit is null || (stint.Coverage & CoverageFlags.PartialEnd) != 0
                ? StintEndKind.Unknown
                : EndKindOf(visit.Kind, visit.End, visit.Kind == VisitKind.Stop && isAnomalous(visit));
            result.Add(new CompletedStint(stint.Laps, kind, visit?.UnderCaution ?? false));
        }
        return result;
    }

    /// <summary>
    /// 07 §5.2 with П6, П7, П10. A fuel stint runs from a refuel (or the known start) to the next refuel; drive-throughs
    /// inside it add laps (no fuel); a stop of unknown reason inside it makes it uncertain. Candidates: fuel stints that
    /// started at a refuel or the known start, ended by a green normal Stop, without an unknown stop inside. Candidates
    /// shorter than <see cref="StopsRules.ShortStintFraction"/> of their median are short (one pass); the rest are full.
    /// Ages (П7): a_lo since the last stop of any kind, a_hi since the last ordinary refuel; through the first stint only
    /// when its start is known, otherwise NaN.
    /// </summary>
    public static StintAnalysis Analyze(IReadOnlyList<CompletedStint> stints, bool firstStintStartKnown, double currentStintLaps, StopsRules? rules = null)
    {
        rules ??= StopsRules.Default;
        var candidates = new List<double>();
        double run = 0;
        bool startKnown = firstStintStartKnown, uncertain = false;
        foreach (var s in stints)
        {
            if (!double.IsFinite(s.Laps) || s.Laps < 0) startKnown = false;
            else run += s.Laps;
            switch (rules.EffectOf(s.End))
            {
                case StopEffect.NoFuel:
                    break;
                case StopEffect.MaybeFuel:
                    uncertain = true;
                    break;
                case StopEffect.Refuel:
                    if (s.End == StintEndKind.NormalStop && !s.UnderCaution && startKnown && !uncertain && run > 0)
                        candidates.Add(run);
                    run = 0; uncertain = false; startKnown = true;
                    break;
                case StopEffect.Reset:
                    run = 0; uncertain = false; startKnown = true;
                    break;
            }
        }

        double median = PaceModel.Median(candidates);
        var full = new List<double>();
        var shortStints = new List<double>();
        foreach (double c in candidates)
            (c < rules.ShortStintFraction * median - Eps ? shortStints : full).Add(c);

        double ageLo = AgeBack(stints, firstStintStartKnown, currentStintLaps, rules, throughUncertain: false);
        double ageHi = AgeBack(stints, firstStintStartKnown, currentStintLaps, rules, throughUncertain: true);
        if (!rules.UncertainStopWidensAge) ageLo = ageHi;
        return new StintAnalysis { FullStints = full, ShortStints = shortStints, AgeLo = ageLo, AgeHi = ageHi };
    }

    /// <summary>Laps back from now to the last stint end that resets the age (П7).</summary>
    private static double AgeBack(IReadOnlyList<CompletedStint> stints, bool firstStintStartKnown, double current, StopsRules rules, bool throughUncertain)
    {
        if (!double.IsFinite(current) || current < -Eps) return double.NaN;
        double age = Math.Max(0, current);
        for (int i = stints.Count - 1; i >= 0; i--)
        {
            // The end of stints[i] is the boundary just behind the stretch counted so far.
            var effect = rules.EffectOf(stints[i].End);
            bool continues = effect == StopEffect.NoFuel || (throughUncertain && effect == StopEffect.MaybeFuel);
            if (!continues) return age;
            if (!double.IsFinite(stints[i].Laps) || stints[i].Laps < 0) return double.NaN;
            age += stints[i].Laps;
        }
        // Reached the first stint: its start is the race start only when it was seen.
        return firstStintStartKnown ? age : double.NaN;
    }

    // ------------------------------------------------------------------ rivals (07 §5.2, П5, П7, П8, П10)

    /// <summary>Remaining stops, window and capacity of a rival (or of the own car without fuel data, 07 §5.1).</summary>
    public static StopsEstimate ForRival(RivalStopsInput input, StopsRules? rules = null)
    {
        rules ??= StopsRules.Default;
        var a = Analyze(input.Stints, input.FirstStintStartKnown, input.CurrentStintLaps, rules);
        bool shortSeen = a.ShortStints.Count > 0 && rules.ShortStintWidensRange;

        IReadOnlyList<double> caps;
        StopsBasis basis;
        if (a.FullStints.Count > 0) (caps, basis) = (a.FullStints, StopsBasis.OwnStints);
        else if (rules.SameModelFallback && input.SameModelFullStints.Count > 0) (caps, basis) = (input.SameModelFullStints, StopsBasis.SameModel);
        else if (rules.ClassFallback && input.ClassFullStints.Count > 0) (caps, basis) = (input.ClassFullStints, StopsBasis.ClassUnknownStrategy);
        else return new StopsEstimate { AgeLo = a.AgeLo, AgeHi = a.AgeHi, ShortStintSeen = shortSeen };

        double sLo = double.PositiveInfinity, sHi = double.NegativeInfinity;
        foreach (double c in caps) { sLo = Math.Min(sLo, c); sHi = Math.Max(sHi, c); }
        double sMid = PaceModel.Median(caps);
        var known = new StopsEstimate { AgeLo = a.AgeLo, AgeHi = a.AgeHi, ShortStintSeen = shortSeen, Basis = basis };
        if (!(sLo > 0)) return known;

        var strength = basis switch
        {
            StopsBasis.OwnStints => caps.Count >= 2 && sHi - sLo <= 2 + Eps ? Strength.Strong : Strength.Medium,
            StopsBasis.SameModel => Strength.Weak,
            _ => Strength.None,
        };
        var fresh = input.Freshness;
        bool grow = rules.CapacityGrowsWithAge;

        // Capacity of this entry: unknown for an unknown strategy (the class numbers are not its own); grown to a_lo,
        // the age proven without any stop since (П8).
        double proven = double.IsFinite(a.AgeLo) ? a.AgeLo : 0;
        RangeCell capacity = basis == StopsBasis.ClassUnknownStrategy
            ? RangeCell.Unknown
            : RangeCell.Known(Grow(sLo, proven, grow), Grow(sMid, proven, grow), Grow(sHi, proven, grow),
                ValueOrigin.Estimated, fresh, strength);

        // The age is needed for n and the window; unknown age (late join without a refuel seen) → unknown, not 0.
        if (!double.IsFinite(a.AgeLo) || !double.IsFinite(a.AgeHi) || !double.IsFinite(input.DistanceToFinish) || !double.IsFinite(input.Progress))
            return known with { StintCapacity = capacity };

        double d = input.DistanceToFinish;
        int nLo = StopsFor(sHi, a.AgeLo, d, grow);
        int nMid = StopsFor(sMid, a.AgeHi, d, grow);
        double nHi;
        ValueFlags flags = ValueFlags.None;
        if (basis == StopsBasis.ClassUnknownStrategy)
        {
            nHi = double.PositiveInfinity; // П5: unbounded, shown "≥"
            flags |= ValueFlags.AtLeast;
        }
        else nHi = StopsFor(sLo, a.AgeHi, d, grow) + (shortSeen ? 1 : 0);

        double lo = Math.Min(nLo, Math.Min(nMid, nHi));
        double hi = Math.Max(nHi, Math.Max(nLo, nMid));
        var stops = RangeCell.Known(lo, Math.Clamp(nMid, lo, hi), hi, ValueOrigin.Estimated, fresh, strength, flags);

        // Window (07 §5.2, П7, П8, П10) in whole laps on the scale of P.
        RangeCell window = RangeCell.Unknown;
        if (hi > 0)
        {
            double p = input.Progress;
            double wLo = basis == StopsBasis.ClassUnknownStrategy || shortSeen
                ? Lap(p)
                : Lap(p + Math.Max(0, Grow(sLo, a.AgeHi, grow) - a.AgeHi));
            double wHi = Lap(p + Math.Max(0, Grow(sHi, a.AgeLo, grow) - a.AgeLo));
            double wMid = Lap(p + Math.Max(0, Grow(sMid, a.AgeHi, grow) - a.AgeHi));
            wHi = Math.Max(wHi, wLo);
            window = RangeCell.Known(wLo, Math.Clamp(wMid, wLo, wHi), wHi, ValueOrigin.Predicted, fresh, strength,
                flags & ValueFlags.AtLeast);
        }
        return known with { StopsRemaining = stops, PitWindowLaps = window, StintCapacity = capacity };
    }

    private static double Grow(double capacity, double age, bool grow) => grow ? Math.Max(capacity, age) : capacity;

    private static double Lap(double progress) => Math.Floor(progress + Eps);

    // ------------------------------------------------------------------ own car (07 §5.1, 07 §13 case 10)

    /// <summary>
    /// The own car's fuel values are usable: available to this client, a burn figure exists, the tank is known and
    /// the race end is known (FuelTracker reports 0 stops without a burn or outside a race — that 0 is not an answer).
    /// </summary>
    public static bool IsUsable(in OwnFuelSample fuel) =>
        fuel.Available
        && fuel.Confidence != Telemetry.FuelConfidence.None
        && fuel.PitStopsRemaining >= 0
        && double.IsFinite(fuel.TankLiters) && fuel.TankLiters > 0
        && double.IsFinite(fuel.BurnPerLap) && fuel.BurnPerLap > 0
        && double.IsFinite(fuel.RaceLapsRemaining) && fuel.RaceLapsRemaining > 0;

    /// <summary>
    /// Own car (07 §5.1): n = <c>FuelTelemetry.PitStopsRemaining</c> as copied into <see cref="OwnFuelSample"/>,
    /// Computed. No second formula: a short or partial refuel is already in the fuel level FuelTracker sees (E19).
    /// Unusable data → unknown, never 0.
    /// </summary>
    public static StopsEstimate ForOwnCar(in OwnFuelSample fuel, Freshness freshness = Freshness.Fresh)
    {
        if (!IsUsable(fuel)) return StopsEstimate.Unknown;
        var strength = fuel.Confidence switch
        {
            Telemetry.FuelConfidence.Good => Strength.Strong,
            Telemetry.FuelConfidence.Low => Strength.Medium,
            _ => Strength.Weak,
        };
        double n = fuel.PitStopsRemaining;
        return new StopsEstimate
        {
            StopsRemaining = RangeCell.Known(n, n, n, ValueOrigin.Computed, freshness, strength),
            Basis = StopsBasis.OwnFuel,
        };
    }

    /// <summary>Own car: fuel when usable, otherwise counted as a rival with a mark (07 §5.1: crew, spectator).</summary>
    public static StopsEstimate ForOwnCar(in OwnFuelSample fuel, RivalStopsInput asRival, StopsRules? rules = null)
        => IsUsable(fuel)
            ? ForOwnCar(fuel, asRival.Freshness)
            : ForRival(asRival, rules) with { OwnFuelUnavailable = true };
}
