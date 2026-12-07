using System.Globalization;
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
    /// <summary>The age starts over (garage, 07 §13 E15); the fuel at the next start is not known (П11 е).</summary>
    Reset = 3,
}

/// <summary>
/// One completed stint of a rival in race order (07 §5.2): its length in laps and how it ended. The init-only
/// properties carry what 07 §13 П11 (а), (г), (з) needs to decide whether the stint is representative.
/// </summary>
public readonly record struct CompletedStint(double Laps, StintEndKind End, bool UnderCaution = false)
{
    /// <summary>Laps of the stint run under a caution (П11 а, г). Any → not representative.</summary>
    public int CautionLaps { get; init; }
    /// <summary>
    /// Longest observation gap that touches the stint, s (06 §14.4, П11 з). 0 — none; NaN — a gap of unknown length
    /// (counted as not shorter than Λ_min).
    /// </summary>
    public double GapSeconds { get; init; }
    /// <summary>
    /// The start of this stint was not observed (late join, return after a gap: <see cref="CoverageFlags.PartialStart"/>).
    /// For the first stint <see cref="RivalStopsInput.FirstStintStartKnown"/> says the same.
    /// </summary>
    public bool PartialStart { get; init; }
    /// <summary>
    /// П11 (з1), DL-027: the visit that ended this stint crossed an observation gap — the car was on pit road or in the
    /// box at a gap boundary. Length of that gap, s: 0 — the visit was seen whole; NaN — crossed a gap of unknown length.
    /// Any length counts (the Λ_min threshold does not apply). Such a visit is a stop of unknown purpose (П7) unless
    /// reliable data confirmed what it was; the stints on both sides of it are not representative.
    /// </summary>
    public double EndVisitGapSeconds { get; init; }

    /// <summary>П11 (з1): the end visit crossed an observation gap (<see cref="EndVisitGapSeconds"/> is not 0).</summary>
    public bool EndsAtPitLaneGap => EndVisitGapSeconds != 0;
}

/// <summary>Where the stint capacity of an estimate came from (07 §5.1, §5.2, 07 §13 П5).</summary>
public enum StopsBasis : byte
{
    None = 0,
    /// <summary>Own car: <c>FuelTracker</c> via <see cref="OwnFuelSample"/> (07 §5.1).</summary>
    OwnFuel = 1,
    /// <summary>The entry's own representative stints (П11 а).</summary>
    OwnStints = 2,
    /// <summary>Representative stints of class cars of the same model (07 §5.2, П5): weak.</summary>
    SameModel = 3,
    /// <summary>Strategy unknown: all representative class stints, open upper end, shown "?" (П5).</summary>
    ClassUnknownStrategy = 4,
}

/// <summary>Why a completed fuel stint is not in Ŝ (07 §13 П6, П10, П11 а, е, з). One reason per stint, the first that applies.</summary>
public enum StintExclusion : byte
{
    None = 0,
    /// <summary>Not a full stint (П6): ended by an anomalous stop, a stop of unknown reason, a garage visit or a stop under caution.</summary>
    NotFull = 1,
    /// <summary>The start was not observed (late join, return after a gap): П11 (а), (б).</summary>
    UnobservedStart = 2,
    /// <summary>Started after a stop of unknown purpose or a garage exit: the fuel at its start is unknown (П11 е).</summary>
    AfterUnknownStop = 3,
    /// <summary>
    /// An observation gap not shorter than Λ_min touches it (П11 а, з2; 06 §14.4), or the car was on pit road or in the
    /// box at a boundary of a gap of any length at its start or end (П11 з1, DL-027).
    /// </summary>
    ObservationGap = 4,
    /// <summary>Laps under caution (П11 а, г).</summary>
    CautionLaps = 5,
    /// <summary>Representative in everything but its length: shorter than half the median (П6, П10).</summary>
    Short = 6,
}

/// <summary>A fuel stint left out of Ŝ and why (shown in the explanation of П11 а).</summary>
public readonly record struct ExcludedStint(double Laps, StintExclusion Reason);

/// <summary>Rules of 07 §13 applied by an estimate, for the per-rule explanations (07 §10, §13 "Проверка и объяснение").</summary>
[Flags]
public enum StopsRuleNotes : ushort
{
    None = 0,
    /// <summary>П5: no own representative stints, Ŝ of class cars of the same model.</summary>
    SameModelCapacity = 1,
    /// <summary>П5: strategy unknown ("?"); class numbers as a hint; the last place is only the pessimistic bound.</summary>
    UnknownStrategy = 2,
    /// <summary>П7: a stop of unknown purpose (or a long gap, П11 з) since the last ordinary stop: ages a_lo &lt; a_hi.</summary>
    UnknownStop = 4,
    /// <summary>П7: "no refuel" is physically impossible at some capacity (a_hi &gt; Ŝ'): the minimal refuel (empty tank now) replaces it.</summary>
    MinimalRefuel = 8,
    /// <summary>П8: the proven age a_lo is above a capacity, the capacity grew to it.</summary>
    CapacityGrewWithAge = 16,
    /// <summary>П10: a short stint was seen: n_hi + 1 (heuristic, "с запасом"); n_lo, n_mid and the window are unchanged.</summary>
    ShortStintUpperBound = 32,
    /// <summary>П11 (а): some completed stints were left out of Ŝ.</summary>
    StintsExcluded = 64,
    /// <summary>П11 (б): an incomplete stint raised Ŝ_hi.</summary>
    IncompleteStintBound = 128,
    /// <summary>П11 (в): the current stint is longer than the median, Ŝ_hi widened (heuristic, not a bound).</summary>
    AgeOverMedian = 256,
    /// <summary>
    /// П11 (з1, з2): an observation gap in the current stint not shorter than Λ_min, or of any length with the car on pit
    /// road or in the box at a boundary — treated as a stop of unknown purpose (П7), a_lo from the gap end.
    /// </summary>
    GapInCurrentStint = 512,
    /// <summary>П10: the window starts now because the age without a confirmed refuel reached Ŝ_lo' (a data condition).</summary>
    WindowStartsNow = 1024,
    /// <summary>П11 (е): the last planned stint is shorter than Ŝ_mid' — a short final refuel is possible, not assumed.</summary>
    ShortFinalStint = 2048,
    /// <summary>П11 (и): the first planned stop is at the next crossing — the formula would put it earlier, in the past.</summary>
    StopAtNextCrossing = 4096,
    /// <summary>
    /// П11 (з3), DL-027, DL-032: a gap shorter than Λ_min with the car on the track at both boundaries after the last
    /// reference mark. Centre — without service in the gap (an assumption); the range is the union with the П7 scenario
    /// with a_lo from the gap end (<see cref="StopsEstimate.IfServiced"/>). Not a guaranteed physical bound.
    /// </summary>
    ShortGapInCurrentStint = 8192,
    /// <summary>П11 (з1), DL-027: the car was on pit road or in the box at a boundary of the gap a_lo counts from (any length).</summary>
    PitLaneGap = 16384,
}

/// <summary>Rules of 07 §13 an estimate cites in its explanation lines.</summary>
public enum StopsRule : byte
{
    P5 = 5,
    P7 = 7,
    P8 = 8,
    P10 = 10,
    P11a = 11,
    P11b = 12,
    P11v = 13,
    P11e = 14,
    P11z = 15,
    P11i = 16,
    P11g = 17,
}

/// <summary>One explanation line for one rule (07 §10, 07 §13 table "Проверка и объяснение"). Texts are examples; final wording — 10.</summary>
public readonly record struct RuleExplanation(StopsRule Rule, string Text);

/// <summary>
/// П11 (г): a change of the rival's current pace (07 §6.4), s/lap, at progress P. The stop lap does not depend on it; the
/// explanation says how much later or earlier that lap is reached (07 §13: «пит на круге 231 ожидается на 0.95 с позже»).
/// </summary>
public readonly record struct PaceChange(double Progress, double PaceBefore, double PaceNow);

/// <summary>
/// The rules of 07 §13 П5–П11 as decided by the user on 2026-12-06 (DL-017, DL-023). <see cref="Default"/> is that rule
/// set. The switches exist so tests can reproduce the documented "wrong rule" numbers of 07 §13 (E16, E17, E23); the
/// application uses <see cref="Default"/>.
/// </summary>
public sealed record StopsRules
{
    public static StopsRules Default { get; } = new();

    /// <summary>П6: a normal-stop stint shorter than this share of the median of such stints is "short" (one pass).</summary>
    public double ShortStintFraction { get; init; } = 0.5;
    /// <summary>П10 (DL-017): a short stint in the history raises n_hi by 1, once. n_lo, n_mid and the window do not change.</summary>
    public bool ShortStintWidensRange { get; init; } = true;
    /// <summary>П7: a stop of unknown reason gives the age range [a_lo, a_hi]; off — the stop is assumed not to refuel.</summary>
    public bool UncertainStopWidensAge { get; init; } = true;
    /// <summary>П8: Ŝ is replaced by max(Ŝ, a_lo) — the stretch since the last possible refuel was driven without one.</summary>
    public bool CapacityGrowsWithAge { get; init; } = true;
    /// <summary>П11 (в), DL-023: a_lo &gt; Ŝ_mid widens Ŝ_hi to max(Ŝ_hi, a_lo + (a_lo − Ŝ_mid)). A heuristic, not a bound.</summary>
    public bool AgeOverMedianWidensUpper { get; init; } = true;
    /// <summary>П11 (б): an incomplete stint without a long gap is a lower bound of the capacity: Ŝ_hi := max(Ŝ_hi, its length).</summary>
    public bool IncompleteStintsBoundCapacity { get; init; } = true;
    /// <summary>П11 (а): a stint whose start was not observed is not representative.</summary>
    public bool RequireObservedStart { get; init; } = true;
    /// <summary>П11 (а), (г): a stint with laps under caution is not representative.</summary>
    public bool ExcludeCautionLaps { get; init; } = true;
    /// <summary>П11 (е): a stint that started after a stop of unknown purpose or a garage exit is not representative.</summary>
    public bool ExcludeAfterUnknownStop { get; init; } = true;
    /// <summary>
    /// П11 (а), (з): a stint touched by an observation gap not shorter than Λ_min, or by a gap of any length with the car
    /// on pit road or in the box at a boundary (з1), is not representative.
    /// </summary>
    public bool ExcludeObservationGaps { get; init; } = true;
    /// <summary>
    /// П11 (з3), DL-027, DL-032: a gap shorter than Λ_min on the track widens the range to the union with the П7 scenario
    /// (a_lo from the gap end); the centre stays "without service". Off — the documented error "короткий разрыв
    /// остановку скрыть не может" (07 §13 E24 b).
    /// </summary>
    public bool ShortGapWidensRange { get; init; } = true;
    /// <summary>П5: no own representative stints → representative stints of class cars of the same model.</summary>
    public bool SameModelFallback { get; init; } = true;
    /// <summary>П5: no same-model data → strategy "unknown": n_lo/n_mid from all representative class stints, n_hi unbounded.</summary>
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

/// <summary>Inputs of the rival model (07 §5.2, 07 §13 П1, П9, П11 з). Unknown doubles are NaN.</summary>
public sealed record RivalStopsInput
{
    /// <summary>Completed stints in race order.</summary>
    public IReadOnlyList<CompletedStint> Stints { get; init; } = Array.Empty<CompletedStint>();
    /// <summary>The first stint began at the race start (not a late join, 05 §7.4): its length and the age through it are known.</summary>
    public bool FirstStintStartKnown { get; init; } = true;
    /// <summary>
    /// Laps of the open stint: P − p_exit of the last visit (or of the start), 07 §13 П9 — through any gap in it.
    /// 0 while stopped in an open Stop (П1).
    /// </summary>
    public double CurrentStintLaps { get; init; } = double.NaN;
    /// <summary>
    /// Longest observation gap in the open stint, s (П11 з, 06 §14.4): 0 none, NaN unknown length. Not shorter than
    /// <see cref="MinLaneSeconds"/> (з2) or with <see cref="CurrentGapAtPitLane"/> (з1) — a stop of unknown purpose (П7)
    /// with a_lo from its end; shorter, on the track (з3) — centre without service, range widened to the П7 scenario.
    /// </summary>
    public double CurrentGapSeconds { get; init; }
    /// <summary>Laps from the end of that gap to now (a_lo of П11 з). NaN unknown → 0, the widest range.</summary>
    public double LapsSinceCurrentGap { get; init; } = double.NaN;
    /// <summary>
    /// П11 (з1), DL-027: the car was on pit road or in the box at a boundary of <see cref="CurrentGapSeconds"/> — any
    /// length is a stop of unknown purpose (П7), the Λ_min threshold does not apply.
    /// </summary>
    public bool CurrentGapAtPitLane { get; init; }
    /// <summary>
    /// Λ_min: the shortest pit-lane time of the class stops, s (07 §4.2, П11 а; 60 s without observations, DL-025). The
    /// threshold is a heuristic for dividing stints, not a proof that there was no service (DL-027): a shorter gap on the
    /// track keeps the stint but widens the range (П11 з3). NaN unknown — every gap counts as not shorter.
    /// </summary>
    public double MinLaneSeconds { get; init; } = double.NaN;
    /// <summary>P now, laps (П1: the expected p_out while stopped in the box). The window is in whole laps of this scale.</summary>
    public double Progress { get; init; } = double.NaN;
    /// <summary>D = K_fin − P, laps to the finish lap (07 §13 П9); L_rem for whole-lap inputs (07 §5.2).</summary>
    public double DistanceToFinish { get; init; } = double.NaN;
    /// <summary>Representative stints of class cars of the same model (П5), from <see cref="StopsModel.Analyze(RivalStopsInput, StopsRules?)"/> of those cars.</summary>
    public IReadOnlyList<double> SameModelFullStints { get; init; } = Array.Empty<double>();
    /// <summary>All representative stints of the class (П5 "данных нет").</summary>
    public IReadOnlyList<double> ClassFullStints { get; init; } = Array.Empty<double>();
    public Freshness Freshness { get; init; } = Freshness.Fresh;
}

/// <summary>Representative stints, bounds and ages of one entry (07 §5.2, П6, П7, П10, П11).</summary>
public sealed record StintAnalysis
{
    /// <summary>Representative (П11 а) stints that are not short: the input of Ŝ_lo/mid/hi.</summary>
    public IReadOnlyList<double> FullStints { get; init; } = Array.Empty<double>();
    /// <summary>Representative in all but the length (П10); their presence widens n_hi by 1.</summary>
    public IReadOnlyList<double> ShortStints { get; init; } = Array.Empty<double>();
    /// <summary>П11 (б): lengths of incomplete stints without a long gap — lower bounds of the capacity.</summary>
    public IReadOnlyList<double> IncompleteBounds { get; init; } = Array.Empty<double>();
    /// <summary>Every completed fuel stint left out of Ŝ with its reason (П6, П10, П11), short ones included.</summary>
    public IReadOnlyList<ExcludedStint> Excluded { get; init; } = Array.Empty<ExcludedStint>();
    /// <summary>a_lo: laps since the last stop of any kind or the end of a long gap (П7, П11 з); NaN unknown.</summary>
    public double AgeLo { get; init; } = double.NaN;
    /// <summary>a_hi: laps since the last ordinary refuel (П7); NaN unknown.</summary>
    public double AgeHi { get; init; } = double.NaN;
    /// <summary>A gap in the open stint that is a stop of unknown purpose (П11 з1, з2).</summary>
    public bool GapInCurrentStint { get; init; }
    /// <summary>П11 (з1): a_lo counts from a gap with the car on pit road or in the box at a boundary.</summary>
    public bool PitLaneGap { get; init; }
    /// <summary>
    /// П11 (з3): a_lo of the "service in the gap" scenario — from the end of a gap shorter than Λ_min on the track after
    /// the last reference mark; NaN when there is no such gap (or it does not lower a_lo).
    /// </summary>
    public double ShortGapAgeLo { get; init; } = double.NaN;
    /// <summary>Length of the gap the explanation names (П11 з), s; NaN unknown or none.</summary>
    public double GapSeconds { get; init; } = double.NaN;
}

/// <summary>Remaining stops, next pit window and stint capacity of one entry (07 §5). Maps onto <see cref="EntryStrategy"/>.</summary>
public sealed record StopsEstimate
{
    /// <summary>n: "2 (2–3)"; Hi = +∞ with <see cref="ValueFlags.AtLeast"/> for an unknown strategy (П5, shown "?").</summary>
    public RangeCell StopsRemaining { get; init; } = RangeCell.Unknown;
    /// <summary>Next pit window as lap numbers (completed laps on the scale of P). Never before the current lap (П11 и).</summary>
    public RangeCell PitWindowLaps { get; init; } = RangeCell.Unknown;
    /// <summary>Ŝ' lo/mid/hi: grown to a_lo (П8), Ŝ_hi with П11 (б), (в).</summary>
    public RangeCell StintCapacity { get; init; } = RangeCell.Unknown;
    /// <summary>Ŝ lo/mid/hi of the stints before П8 and П11 (в) (with П11 б), for the explanation.</summary>
    public RangeCell ObservedCapacity { get; init; } = RangeCell.Unknown;
    public double AgeLo { get; init; } = double.NaN;
    public double AgeHi { get; init; } = double.NaN;
    public bool ShortStintSeen { get; init; }
    public StopsBasis Basis { get; init; }
    /// <summary>Own car whose fuel is not available to this client: counted as a rival (07 §5.1).</summary>
    public bool OwnFuelUnavailable { get; init; }
    /// <summary>Rules that shaped this estimate (one explanation line each, <see cref="StopsModel.Explain"/>).</summary>
    public StopsRuleNotes Notes { get; init; }
    /// <summary>Planned stop laps of the centre for the DES (П11 и): k_j, never before the next crossing.</summary>
    public IReadOnlyList<int> PlannedStopLaps { get; init; } = Array.Empty<int>();
    /// <summary>Length of the last planned stint up to K_fin, laps (П11 е); NaN without planned stops.</summary>
    public double FinalStintLaps { get; init; } = double.NaN;
    public IReadOnlyList<double> ShortStints { get; init; } = Array.Empty<double>();
    public IReadOnlyList<ExcludedStint> ExcludedStints { get; init; } = Array.Empty<ExcludedStint>();
    /// <summary>Number of stints Ŝ was taken from and number of completed stints of the entry (П11 а: "по 3 стинтам из 8").</summary>
    public int StintsUsed { get; init; }
    public int StintsCompleted { get; init; }
    /// <summary>Length of the observation gap the П11 (з) explanation names, s; NaN unknown or none.</summary>
    public double GapSeconds { get; init; } = double.NaN;
    /// <summary>
    /// П11 (з3), DL-032: the scenario "service in the short gap" — П7 with a_lo from the gap end. The ranges of this
    /// estimate are the union of the centre (no service) and this one; null without such a gap.
    /// </summary>
    public StopsEstimate? IfServiced { get; init; }

    public static StopsEstimate Unknown { get; } = new();
}

/// <summary>
/// Remaining stops and pit windows (07 §5.1, §5.2) with the edge-case rules of 07 §13 (П1, П5–П11) as decided by
/// the user on 2026-12-06 (DL-017, DL-023). Own car: the values of <c>FuelTracker</c> as copied into
/// <see cref="OwnFuelSample"/> — no second fuel formula. Rivals: stint capacity from representative stints only.
/// Unknown stays unknown and never becomes "0 stops". Pure functions, no state, no IO.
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

    /// <summary>
    /// П11 (в), DL-023: Ŝ_hi' = max(Ŝ_hi, a + (a − Ŝ_mid)) when a &gt; Ŝ_mid, otherwise Ŝ_hi. A heuristic, not a physical
    /// bound: the stint is already d = a − Ŝ_mid longer than the median, so the upper tail is put d above the age.
    /// Depends only on Ŝ_hi, Ŝ_mid and a; Ŝ_lo and the centre never depend on it. NaN when an input is unknown.
    /// </summary>
    public static double WidenedUpperCapacity(double capacityHi, double capacityMid, double age)
    {
        if (!double.IsFinite(capacityHi) || !double.IsFinite(capacityMid) || !double.IsFinite(age)) return double.NaN;
        return age > capacityMid ? Math.Max(capacityHi, age + (age - capacityMid)) : capacityHi;
    }

    // ------------------------------------------------------------------ stints (07 §5.2, П6, П7, П10, П11)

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
    /// known when neither the entry nor the stint has <see cref="CoverageFlags.PartialStart"/>. A stint that is not the
    /// last one but has no end visit ended unseen (<see cref="CoverageFlags.PartialEnd"/>) and is a stop of unknown
    /// purpose. Caution laps are the stint's laps with <see cref="LapFlags.Caution"/>; a stint with
    /// <see cref="CoverageFlags.Gap"/> gets the longest touching gap of <paramref name="gaps"/>, or NaN (unknown length)
    /// when none is given (П11 з, 06 §14.4).
    /// <para>П11 (з1), DL-027: an end visit marked <see cref="EventQuality.AfterGap"/> crossed an observation gap (HIST-01-f2:
    /// the car was on pit road or in the box at a gap boundary, entry or exit unseen) — a visit with an unknown start or
    /// end whose service is unknown: <see cref="StintEndKind.Unknown"/> (П7) at any gap length, with
    /// <see cref="CompletedStint.EndVisitGapSeconds"/>. <paramref name="confirmedEnd"/> is new reliable data about such a
    /// visit (a manual mark, a later observation): the kind it returns replaces Unknown; the stints next to the visit stay
    /// not representative.</para>
    /// </summary>
    public static IReadOnlyList<CompletedStint> CompletedStintsFrom(EntryHistory entry, Func<PitVisit, bool> isAnomalous,
        out bool firstStintStartKnown, IReadOnlyList<GapPeriod>? gaps = null, Func<PitVisit, StintEndKind?>? confirmedEnd = null)
    {
        firstStintStartKnown = entry.Stints.Count == 0
            ? (entry.Coverage.Flags & CoverageFlags.PartialStart) == 0
            : ((entry.Coverage.Flags | entry.Stints[0].Coverage) & CoverageFlags.PartialStart) == 0;
        var result = new List<CompletedStint>();
        for (int s = 0; s < entry.Stints.Count; s++)
        {
            var stint = entry.Stints[s];
            bool last = s == entry.Stints.Count - 1;
            if (stint.EndVisit <= 0 && last) continue; // open
            PitVisit? visit = null;
            if (stint.EndVisit > 0)
                foreach (var v in entry.Visits)
                    if (v.VisitNumber == stint.EndVisit) { visit = v; break; }
            // П11 (з1): the car was on pit road or in the box at a gap boundary — service unknown whatever the gap length.
            bool acrossGap = visit is not null && (visit.Quality & EventQuality.AfterGap) != 0;
            StintEndKind kind;
            if (acrossGap) kind = confirmedEnd?.Invoke(visit!) ?? StintEndKind.Unknown;
            else if (visit is null || (stint.Coverage & CoverageFlags.PartialEnd) != 0) kind = StintEndKind.Unknown;
            else kind = EndKindOf(visit.Kind, visit.End, visit.Kind == VisitKind.Stop && isAnomalous(visit));

            int caution = 0;
            foreach (var lap in entry.Laps)
                if (lap.StintNumber == stint.StintNumber && (lap.Flags & LapFlags.Caution) != 0) caution++;

            result.Add(new CompletedStint(stint.Laps, kind, visit?.UnderCaution ?? false)
            {
                CautionLaps = caution,
                GapSeconds = (stint.Coverage & CoverageFlags.Gap) != 0 ? LongestGap(stint.StartTime, stint.EndTime, gaps) : 0,
                PartialStart = s > 0 && (stint.Coverage & CoverageFlags.PartialStart) != 0,
                EndVisitGapSeconds = acrossGap ? VisitGap(visit!, gaps) : 0,
            });
        }
        return result;
    }

    /// <summary>Length of the gap a visit crossed (П11 з1): the longest gap touching the visit; NaN when not known.</summary>
    private static double VisitGap(PitVisit visit, IReadOnlyList<GapPeriod>? gaps)
    {
        double from = double.IsFinite(visit.EntryTime) ? visit.EntryTime : visit.StallStart;
        double to = double.IsFinite(visit.ExitTime) ? visit.ExitTime : visit.StallEnd;
        double length = LongestGap(from, to, gaps);
        return length > 0 ? length : double.NaN;
    }

    /// <summary>Longest gap touching [from, to] (NaN ends are open); NaN when none is known (unknown length).</summary>
    private static double LongestGap(double fromTime, double toTime, IReadOnlyList<GapPeriod>? gaps)
    {
        if (gaps is null) return double.NaN;
        double from = double.IsFinite(fromTime) ? fromTime : double.NegativeInfinity;
        double to = double.IsFinite(toTime) ? toTime : double.PositiveInfinity;
        double longest = double.NaN;
        foreach (var g in gaps)
        {
            double gTo = double.IsFinite(g.To) ? g.To : double.PositiveInfinity;
            if (g.From > to || gTo < from) continue;
            double length = double.IsFinite(g.To) && double.IsFinite(g.From) ? g.To - g.From : double.NaN;
            if (double.IsNaN(length)) return double.NaN;
            if (double.IsNaN(longest) || length > longest) longest = length;
        }
        return longest;
    }

    /// <summary>
    /// A gap that divides the stint (П11 а, з2): not shorter than Λ_min; unknown length or unknown Λ_min count as such.
    /// The threshold is a heuristic (DL-025, DL-027), not a proof that a shorter gap hid no service — that is П11 (з3).
    /// </summary>
    public static bool IsLongGap(double gapSeconds, double minLaneSeconds)
    {
        if (double.IsNaN(gapSeconds)) return true;
        if (!(gapSeconds > 0)) return false;
        return !(minLaneSeconds > 0) || gapSeconds >= minLaneSeconds;
    }

    /// <summary>07 §5.2 with П6, П7, П10, П11 for a stint list without gap data (see the input overload).</summary>
    public static StintAnalysis Analyze(IReadOnlyList<CompletedStint> stints, bool firstStintStartKnown, double currentStintLaps, StopsRules? rules = null)
        => Analyze(new RivalStopsInput { Stints = stints, FirstStintStartKnown = firstStintStartKnown, CurrentStintLaps = currentStintLaps }, rules);

    /// <summary>
    /// 07 §5.2 with П6, П7, П10, П11. A fuel stint runs from a possible refuel (or the start) to the next one;
    /// drive-throughs inside it add laps (no fuel, П6). It is <b>representative</b> (П11 а) when it ended with a green
    /// normal Stop, started at a normal Stop or at an observed race start, its start was observed, no lap ran under a
    /// caution, no observation gap not shorter than Λ_min touches it (з2) and it neither starts nor ends at a visit across
    /// a gap of any length (з1, DL-027). A shorter gap on the track keeps a completed stint representative (з3: the same
    /// division heuristic). Representative stints shorter than <see cref="StopsRules.ShortStintFraction"/> of their
    /// median are short (one pass, П6, П10); the rest are full. Incomplete stints (start not observed) without such a gap
    /// are lower bounds (П11 б).
    /// Ages (П7, П11 з, 07 §13 time line): a_lo since the last stop of any kind (p_U: a visit across a gap, the end of a
    /// gap in the open stint that is з1 or з2), a_hi since the last ordinary refuel or garage (p_N); through the first
    /// stint only when its start is known, otherwise NaN. A shorter gap on the track after p_U (з3) gives only
    /// <see cref="StintAnalysis.ShortGapAgeLo"/>, the a_lo of the "service in the gap" bound.
    /// </summary>
    public static StintAnalysis Analyze(RivalStopsInput input, StopsRules? rules = null)
    {
        rules ??= StopsRules.Default;
        var stints = input.Stints;
        double lane = input.MinLaneSeconds;

        var candidates = new List<double>();
        var excluded = new List<ExcludedStint>();
        var bounds = new List<double>();
        double run = 0;
        bool startObserved = input.FirstStintStartKnown;
        bool afterUnknown = false, caution = false, gap = false, lapsKnown = true;
        // П11 (з1): the run began at a visit that crossed a gap (car on pit road or in the box at a boundary).
        bool startAtPitGap = false;
        foreach (var s in stints)
        {
            if (s.PartialStart)
            {
                // A new observation begins (late join, return after a gap): the laps before are not this run.
                run = 0; startObserved = false; afterUnknown = false; caution = false; gap = startAtPitGap; lapsKnown = true;
            }
            if (!double.IsFinite(s.Laps) || s.Laps < 0) lapsKnown = false;
            else run += s.Laps;
            if (s.CautionLaps > 0) caution = true;
            if (IsLongGap(s.GapSeconds, lane)) gap = true;
            // П11 (з1): ends at a visit across a gap of any length — the stint touches the gap, not representative.
            if (s.EndsAtPitLaneGap) gap = true;
            startAtPitGap = s.EndsAtPitLaneGap;

            var effect = rules.EffectOf(s.End);
            if (effect == StopEffect.NoFuel) continue;

            // The run ends here (a possible refuel): classify it.
            if (lapsKnown && run > 0)
            {
                var reason = StintExclusion.None;
                if (s.End != StintEndKind.NormalStop || s.UnderCaution) reason = StintExclusion.NotFull;
                else if (!startObserved && rules.RequireObservedStart) reason = StintExclusion.UnobservedStart;
                else if (afterUnknown && rules.ExcludeAfterUnknownStop) reason = StintExclusion.AfterUnknownStop;
                else if (gap && rules.ExcludeObservationGaps) reason = StintExclusion.ObservationGap;
                else if (caution && rules.ExcludeCautionLaps) reason = StintExclusion.CautionLaps;

                if (reason == StintExclusion.None) candidates.Add(run);
                else excluded.Add(new ExcludedStint(run, reason));

                if (!startObserved && !gap && rules.IncompleteStintsBoundCapacity) bounds.Add(run);
            }

            // The next run starts at this visit: across a gap (з1) it touches that gap too.
            run = 0; caution = false; gap = s.EndsAtPitLaneGap; lapsKnown = true; startObserved = true;
            afterUnknown = effect is StopEffect.MaybeFuel or StopEffect.Reset;
        }

        // П6, П10: short = representative except the length, below the fraction of the median of the candidates.
        double median = PaceModel.Median(candidates);
        var full = new List<double>();
        var shortStints = new List<double>();
        foreach (double c in candidates)
        {
            if (c < rules.ShortStintFraction * median - Eps)
            {
                shortStints.Add(c);
                excluded.Add(new ExcludedStint(c, StintExclusion.Short));
            }
            else full.Add(c);
        }

        double current = input.CurrentStintLaps;
        double ageLo = AgeBack(stints, input.FirstStintStartKnown, current, rules, lane, AgeWalk.ToAnyStop, out int boundary);
        double ageHi = AgeBack(stints, input.FirstStintStartKnown, current, rules, lane, AgeWalk.ToRefuel, out _);
        // a_lo counts from a visit across a gap whose service is still unknown (з1); confirmed afterwards — an ordinary end.
        bool pitLaneGap = boundary >= 0 && stints[boundary].EndsAtPitLaneGap
            && rules.EffectOf(stints[boundary].End) == StopEffect.MaybeFuel;
        double gapSeconds = pitLaneGap ? stints[boundary].EndVisitGapSeconds : double.NaN;

        // The gap in the open stint (П11 з, DL-027): the car state at its boundaries picks the case. The gap of the з1
        // visit the open stint starts at (HIST-01-f2: exit unseen) also touches the open stint; it is that visit already.
        double gapNowSeconds = input.CurrentGapSeconds;
        if (pitLaneGap && !input.CurrentGapAtPitLane && SameGap(gapNowSeconds, stints[boundary].EndVisitGapSeconds)) gapNowSeconds = 0;
        bool anyGapNow = double.IsNaN(gapNowSeconds) || gapNowSeconds > 0;
        bool pitGapNow = anyGapNow && input.CurrentGapAtPitLane;            // з1: any length
        bool gapNow = pitGapNow || IsLongGap(gapNowSeconds, lane);          // з1, з2: a stop of unknown purpose (П7)
        double since = double.IsFinite(input.LapsSinceCurrentGap) && input.LapsSinceCurrentGap >= 0 ? input.LapsSinceCurrentGap : 0;
        if (gapNow && double.IsFinite(ageHi))
        {
            // a_lo from the gap end (unknown → 0, widest). The gap is the reference mark when it is later than p_U.
            if (!double.IsFinite(ageLo) || since < ageLo - Eps)
            {
                pitLaneGap = pitGapNow;
                gapSeconds = gapNowSeconds;
            }
            ageLo = double.IsFinite(ageLo) ? Math.Min(ageLo, since) : since;
        }

        // з3: a gap shorter than Λ_min with the car on the track — not a reference mark of the centre; its end bounds the
        // "service in the gap" scenario (DL-032). Also a short gap inside an earlier no-fuel stint of the current fuel stint.
        double shortGapAgeLo = double.NaN;
        if (rules.ShortGapWidensRange && rules.UncertainStopWidensAge && double.IsFinite(ageLo) && double.IsFinite(ageHi))
        {
            double bound = AgeBack(stints, input.FirstStintStartKnown, current, rules, lane, AgeWalk.ToAnyGap, out _);
            bool shortNow = anyGapNow && !gapNow;
            if (shortNow) bound = double.IsFinite(bound) ? Math.Min(bound, since) : since;
            if (double.IsFinite(bound) && bound < ageLo - Eps)
            {
                shortGapAgeLo = bound;
                if (shortNow && since <= bound + Eps) gapSeconds = gapNowSeconds;
            }
        }
        if (!rules.UncertainStopWidensAge) ageLo = ageHi;
        return new StintAnalysis
        {
            FullStints = full,
            ShortStints = shortStints,
            IncompleteBounds = bounds,
            Excluded = excluded,
            AgeLo = ageLo,
            AgeHi = ageHi,
            GapInCurrentStint = gapNow,
            PitLaneGap = pitLaneGap,
            ShortGapAgeLo = shortGapAgeLo,
            GapSeconds = gapSeconds,
        };
    }

    /// <summary>Two gap lengths of the same gap period: equal, or both of unknown length.</summary>
    private static bool SameGap(double a, double b) =>
        (double.IsNaN(a) && double.IsNaN(b)) || (double.IsFinite(a) && double.IsFinite(b) && a > 0 && Math.Abs(a - b) < 1e-6);

    /// <summary>Which stint ends stop the walk back from now (П7, П11 з).</summary>
    private enum AgeWalk : byte
    {
        /// <summary>a_hi: only an ordinary refuel or a garage visit (through stops of unknown purpose).</summary>
        ToRefuel,
        /// <summary>a_lo: any possible refuel, a visit across a gap (з1), a gap not shorter than Λ_min in a no-fuel stint (з2).</summary>
        ToAnyStop,
        /// <summary>a_lo of the з3 bound: also a shorter gap with the car on the track in a no-fuel stint.</summary>
        ToAnyGap,
    }

    /// <summary>
    /// Laps back from now to the last stint end that resets the age (П7, П11 з). <paramref name="boundary"/> — index of
    /// the stint whose end stopped the walk; −1 when the walk reached the first stint or the age is unknown.
    /// </summary>
    private static double AgeBack(IReadOnlyList<CompletedStint> stints, bool firstStintStartKnown, double current, StopsRules rules,
        double lane, AgeWalk walk, out int boundary)
    {
        boundary = -1;
        if (!double.IsFinite(current) || current < -Eps) return double.NaN;
        double age = Math.Max(0, current);
        bool throughUncertain = walk == AgeWalk.ToRefuel;
        for (int i = stints.Count - 1; i >= 0; i--)
        {
            // The end of stints[i] is the boundary just behind the stretch counted so far.
            var s = stints[i];
            var effect = rules.EffectOf(s.End);
            bool continues = effect == StopEffect.NoFuel || (throughUncertain && effect == StopEffect.MaybeFuel);
            if (continues && !throughUncertain)
            {
                // П11 (з2): a gap not shorter than Λ_min inside a no-fuel stint may hide a stop: a_lo ends there (at its
                // end — the widest). З3: for the bound a shorter gap ends it as well. A visit across a gap (з1) is
                // Unknown (MaybeFuel) unless reliable data confirmed it, so it already ends a_lo.
                if (IsLongGap(s.GapSeconds, lane)) continues = false;
                else if (walk == AgeWalk.ToAnyGap && s.GapSeconds > 0) continues = false;
            }
            if (!continues) { boundary = i; return age; }
            if (!double.IsFinite(s.Laps) || s.Laps < 0) return double.NaN;
            // A stint whose start was not observed: the laps before it are not known.
            if (s.PartialStart) return double.NaN;
            age += s.Laps;
        }
        // Reached the first stint: its start is the race start only when it was seen.
        return firstStintStartKnown ? age : double.NaN;
    }

    // ------------------------------------------------------------------ rivals (07 §5.2, П5, П7, П8, П10, П11)

    /// <summary>
    /// Remaining stops, window and capacity of a rival (or of the own car without fuel data, 07 §5.1).
    /// П7: n_lo = n(Ŝ_hi', a_lo), n_mid = n(Ŝ_mid', min(a_hi, Ŝ_mid')), n_hi = n(Ŝ_lo', min(a_hi, Ŝ_lo')) with
    /// Ŝ' = max(Ŝ, a_lo) (П8 only by a_lo) — the fuel left is never negative. П10: n_hi + 1 once when a short stint was
    /// seen. П11 (в): Ŝ_hi widened by the age over the median. Window [P + max(0, Ŝ_lo' − a_hi), P + max(0, Ŝ_hi' − a_lo)]
    /// — never before the current lap. П5: unknown strategy → n_hi unbounded ("?").
    /// <para>П11 (з), DL-027, DL-032: a gap with the car on pit road or in the box at a boundary (any length, з1) or a gap
    /// on the track not shorter than Λ_min (з2) is a stop of unknown purpose — a_lo from its end. A shorter gap on the
    /// track (з3): the centre is computed as without the gap (assumption "без обслуживания в разрыве"), the range is the
    /// union with the П7 scenario with a_lo from the gap end (<see cref="StopsEstimate.IfServiced"/>): n_lo — the
    /// smaller, n_hi — the larger, window from the earlier start to the later end. Not a guaranteed physical bound.
    /// Inputs that carry new reliable data (an observed visit, a confirmed mark, a closed gap) are simply recomputed.</para>
    /// </summary>
    public static StopsEstimate ForRival(RivalStopsInput input, StopsRules? rules = null)
    {
        rules ??= StopsRules.Default;
        var a = Analyze(input, rules);
        var centre = Estimate(input, rules, a);
        if (!double.IsFinite(a.ShortGapAgeLo)) return centre;

        // П11 (з3): the "service in the gap" scenario — П7 with a_lo from the gap end.
        var serviced = Estimate(input, rules, a with { AgeLo = a.ShortGapAgeLo, ShortGapAgeLo = double.NaN });
        return Union(centre, serviced, a.GapSeconds);
    }

    /// <summary>
    /// П11 (з3), DL-032: the range of the centre (no service in the short gap) and of the serviced scenario together; the
    /// centre values, ages and planned stops stay those of the centre.
    /// </summary>
    private static StopsEstimate Union(StopsEstimate centre, StopsEstimate serviced, double gapSeconds)
    {
        if (!centre.StopsRemaining.IsKnown || !serviced.StopsRemaining.IsKnown) return centre;
        var notes = centre.Notes | StopsRuleNotes.ShortGapInCurrentStint | (serviced.Notes & StopsRuleNotes.WindowStartsNow);
        RangeCell window = centre.PitWindowLaps.IsKnown && serviced.PitWindowLaps.IsKnown
            ? Widen(centre.PitWindowLaps, serviced.PitWindowLaps)
            : centre.PitWindowLaps.IsKnown ? centre.PitWindowLaps : serviced.PitWindowLaps;
        return centre with
        {
            StopsRemaining = Widen(centre.StopsRemaining, serviced.StopsRemaining),
            PitWindowLaps = window,
            StintCapacity = centre.StintCapacity.IsKnown && serviced.StintCapacity.IsKnown
                ? Widen(centre.StintCapacity, serviced.StintCapacity)
                : centre.StintCapacity,
            Notes = notes,
            GapSeconds = gapSeconds,
            IfServiced = serviced,
        };
    }

    /// <summary>Lo — the smaller, Hi — the larger of two ranges; the centre and quality of the first.</summary>
    private static RangeCell Widen(RangeCell centre, RangeCell other) => centre with
    {
        Lo = Math.Min(centre.Lo, other.Lo),
        Hi = Math.Max(centre.Hi, other.Hi),
        Flags = centre.Flags | (other.Flags & ValueFlags.AtLeast),
    };

    /// <summary>One scenario of <see cref="ForRival"/> for the ages of <paramref name="a"/>.</summary>
    private static StopsEstimate Estimate(RivalStopsInput input, StopsRules rules, StintAnalysis a)
    {
        bool shortSeen = a.ShortStints.Count > 0 && rules.ShortStintWidensRange;
        var notes = StopsRuleNotes.None;
        if (a.Excluded.Count > 0) notes |= StopsRuleNotes.StintsExcluded;
        if (a.GapInCurrentStint) notes |= StopsRuleNotes.GapInCurrentStint;
        if (a.PitLaneGap) notes |= StopsRuleNotes.PitLaneGap;

        IReadOnlyList<double> caps = Array.Empty<double>();
        var basis = StopsBasis.None;
        if (a.FullStints.Count > 0) (caps, basis) = (a.FullStints, StopsBasis.OwnStints);
        else if (rules.SameModelFallback && input.SameModelFullStints.Count > 0) (caps, basis) = (input.SameModelFullStints, StopsBasis.SameModel);
        else if (rules.ClassFallback && input.ClassFullStints.Count > 0) (caps, basis) = (input.ClassFullStints, StopsBasis.ClassUnknownStrategy);

        var known = new StopsEstimate
        {
            AgeLo = a.AgeLo, AgeHi = a.AgeHi, ShortStintSeen = shortSeen, ShortStints = a.ShortStints,
            ExcludedStints = a.Excluded, StintsUsed = a.FullStints.Count, StintsCompleted = input.Stints.Count,
            GapSeconds = a.GapInCurrentStint || a.PitLaneGap ? a.GapSeconds : double.NaN,
        };
        if (basis == StopsBasis.None) return known with { Notes = notes };
        notes |= basis switch
        {
            StopsBasis.SameModel => StopsRuleNotes.SameModelCapacity,
            StopsBasis.ClassUnknownStrategy => StopsRuleNotes.UnknownStrategy,
            _ => StopsRuleNotes.None,
        };
        if (shortSeen) notes |= StopsRuleNotes.ShortStintUpperBound;
        known = known with { Basis = basis, Notes = notes };

        double sLo = double.PositiveInfinity, sHi = double.NegativeInfinity;
        foreach (double c in caps) { sLo = Math.Min(sLo, c); sHi = Math.Max(sHi, c); }
        double sMid = PaceModel.Median(caps);
        if (!(sLo > 0)) return known;

        // П11 (б): an incomplete stint driven without a stop is a lower bound of this car's capacity.
        foreach (double b in a.IncompleteBounds)
            if (b > sHi + Eps) { sHi = b; notes |= StopsRuleNotes.IncompleteStintBound; }

        var strength = basis switch
        {
            StopsBasis.OwnStints => caps.Count >= 2 && sHi - sLo <= 2 + Eps ? Strength.Strong : Strength.Medium,
            StopsBasis.SameModel => Strength.Weak,
            _ => Strength.None,
        };
        var fresh = input.Freshness;
        bool grow = rules.CapacityGrowsWithAge;
        var observed = basis == StopsBasis.ClassUnknownStrategy
            ? RangeCell.Unknown
            : RangeCell.Known(sLo, sMid, sHi, ValueOrigin.Estimated, fresh, strength);

        // П8 by a_lo only: that stretch was driven without any stop. a_hi does not raise it (the car may have refuelled).
        // Unknown a_lo (late join, no stop seen): the observed laps of the open stint are still a lower bound (П11 б).
        double proven = double.IsFinite(a.AgeLo) ? a.AgeLo
            : double.IsFinite(input.CurrentStintLaps) && input.CurrentStintLaps > 0 ? input.CurrentStintLaps : 0;
        double sLo2 = Grow(sLo, proven, grow), sMid2 = Grow(sMid, proven, grow), sHi2 = Grow(sHi, proven, grow);
        if (grow && proven > sLo + Eps) notes |= StopsRuleNotes.CapacityGrewWithAge;
        // П11 (в): the stint is longer than the median — the upper end widens (heuristic). Not for an unknown strategy:
        // П5 grows the class maximum by П8 only.
        if (rules.AgeOverMedianWidensUpper && basis != StopsBasis.ClassUnknownStrategy)
        {
            double widened = WidenedUpperCapacity(sHi2, sMid, proven);
            if (widened > sHi2 + Eps) { sHi2 = widened; notes |= StopsRuleNotes.AgeOverMedian; }
        }

        RangeCell capacity = basis == StopsBasis.ClassUnknownStrategy
            ? RangeCell.Unknown
            : RangeCell.Known(sLo2, sMid2, sHi2, ValueOrigin.Estimated, fresh, strength);
        known = known with { StintCapacity = capacity, ObservedCapacity = observed, Notes = notes };

        // The age is needed for n and the window; unknown age (late join without a refuel seen) → unknown ("?"), not 0.
        if (!double.IsFinite(a.AgeLo) || !double.IsFinite(a.AgeHi) || !double.IsFinite(input.DistanceToFinish) || !double.IsFinite(input.Progress))
            return known;

        if (a.AgeHi > a.AgeLo + Eps) notes |= StopsRuleNotes.UnknownStop;
        double d = input.DistanceToFinish;
        double ageMid = Math.Min(a.AgeHi, sMid2);   // П7: the fuel left is never negative
        double ageHiEff = Math.Min(a.AgeHi, sLo2);
        if (a.AgeHi > sLo2 + Eps) notes |= StopsRuleNotes.MinimalRefuel;

        int nLo = StopsFor(sHi2, a.AgeLo, d, grow);
        int nMid = StopsFor(sMid2, ageMid, d, grow);
        double nHi;
        ValueFlags flags = ValueFlags.None;
        if (basis == StopsBasis.ClassUnknownStrategy)
        {
            nHi = double.PositiveInfinity; // П5: unbounded — the pessimistic bound, shown "?"
            flags |= ValueFlags.AtLeast;
        }
        else nHi = StopsFor(sLo2, ageHiEff, d, grow) + (shortSeen ? 1 : 0);   // П10: +1 to the upper bound only

        double lo = Math.Min(nLo, Math.Min(nMid, nHi));
        double hi = Math.Max(nHi, Math.Max(nLo, nMid));
        var stops = RangeCell.Known(lo, Math.Clamp(nMid, lo, hi), hi, ValueOrigin.Estimated, fresh, strength, flags);

        // Window (07 §5.2, П7, П8, П10, П11 и) in whole laps on the scale of P; max(0, …) keeps it out of the past.
        // Unknown strategy: Ŝ_lo is not known (n_hi unbounded), so the formula's start is now.
        RangeCell window = RangeCell.Unknown;
        if (hi > 0)
        {
            double p = input.Progress;
            double startLaps = basis == StopsBasis.ClassUnknownStrategy ? 0 : Math.Max(0, sLo2 - a.AgeHi);
            double wLo = Lap(p + startLaps);
            double wHi = Lap(p + Math.Max(0, sHi2 - a.AgeLo));
            double wMid = Lap(p + Math.Max(0, sMid2 - a.AgeHi));
            wHi = Math.Max(wHi, wLo);
            if (startLaps <= Eps) notes |= StopsRuleNotes.WindowStartsNow;
            window = RangeCell.Known(wLo, Math.Clamp(wMid, wLo, wHi), wHi, ValueOrigin.Predicted, fresh, strength,
                flags & ValueFlags.AtLeast);
        }

        // П11 (и), (е): planned stop laps of the centre and the length of the last planned stint.
        var planned = PlannedStopLaps(input.Progress, sMid2, ageMid, nMid);
        double finalStint = FinalStintLaps(input.Progress, d, sMid2, ageMid, nMid);
        if (double.IsFinite(finalStint) && finalStint < sMid2 - Eps) notes |= StopsRuleNotes.ShortFinalStint;
        if (planned.Length > 0 && planned[0] == (int)Math.Floor(input.Progress + Eps) + 1) notes |= StopsRuleNotes.StopAtNextCrossing;

        return known with
        {
            StopsRemaining = stops, PitWindowLaps = window, Notes = notes,
            PlannedStopLaps = planned, FinalStintLaps = finalStint,
        };
    }

    /// <summary>
    /// П11 (и): planned stop laps of the centre for the DES (07 §8.2): k_j = max(floor(P) + 1, ceil(P + (Ŝ_mid' − a) + (j − 1)·Ŝ_mid')),
    /// j = 1…n — the first crossing after the age reached Ŝ_mid', never before the next crossing; the next stint
    /// starts at that fractional mark (with a = P − p_exit this is ceil(p_exit + j·Ŝ_mid')). In laps, not seconds:
    /// a pace change moves the time of a stop, not its lap (П11 г). Empty when n ≤ 0 or an input is unknown.
    /// </summary>
    public static int[] PlannedStopLaps(double progress, double capacityMid, double ageMid, int stops)
    {
        if (stops <= 0 || !double.IsFinite(progress) || !(capacityMid > 0) || !double.IsFinite(ageMid)) return Array.Empty<int>();
        var laps = new int[stops];
        double first = progress + Math.Max(0, capacityMid - ageMid);
        int next = (int)Math.Floor(progress + Eps) + 1;
        for (int j = 0; j < stops; j++)
            laps[j] = Math.Max(next, (int)Math.Ceiling(first + j * capacityMid - Eps));
        return laps;
    }

    /// <summary>П11 (е): laps of the last planned stint up to K_fin = P + D (П9); NaN without planned stops.</summary>
    public static double FinalStintLaps(double progress, double distance, double capacityMid, double ageMid, int stops)
    {
        if (stops <= 0 || !double.IsFinite(progress) || !double.IsFinite(distance) || !(capacityMid > 0) || !double.IsFinite(ageMid))
            return double.NaN;
        double lastStart = progress + Math.Max(0, capacityMid - ageMid) + (stops - 1) * capacityMid;
        return progress + distance - lastStart;
    }

    /// <summary>
    /// Stops of a rival during an observation gap (06 §14.4): a range, never 0. Lower end — the fewest stops that
    /// cover <paramref name="gapLaps"/> with the largest capacity and the age at the gap start (unknown → a full tank,
    /// the fewest); centre — the median capacity; upper end unbounded ("≥", repairs and penalties are possible).
    /// Unknown laps in the gap or an unknown capacity → unknown ("?").
    /// </summary>
    public static RangeCell StopsDuringGap(double gapLaps, double ageAtGapStart, RangeCell capacity, Freshness freshness = Freshness.Fresh)
    {
        if (!double.IsFinite(gapLaps) || gapLaps < 0 || !capacity.IsKnown || !(capacity.Lo > 0)) return RangeCell.Unknown;
        double age = double.IsFinite(ageAtGapStart) && ageAtGapStart >= 0 ? ageAtGapStart : 0;
        int lo = StopsFor(capacity.Hi, age, gapLaps);
        int mid = StopsFor(capacity.Mid, age, gapLaps);
        if (lo < 0 || mid < 0) return RangeCell.Unknown;
        return RangeCell.Known(lo, Math.Max(lo, mid), double.PositiveInfinity, ValueOrigin.Estimated, freshness, Strength.Weak, ValueFlags.AtLeast);
    }

    private static double Grow(double capacity, double age, bool grow) => grow ? Math.Max(capacity, age) : capacity;

    private static double Lap(double progress) => Math.Floor(progress + Eps);

    // ------------------------------------------------------------------ explanations (07 §10, 07 §13)

    /// <summary>
    /// One line per rule that shaped the estimate (07 §13 "Проверка и объяснение"). <paramref name="car"/> is the label
    /// the UI shows (car number). Texts follow the examples of 07 §13; final wording is 10's. <paramref name="pace"/>:
    /// the rival's pace changed since the previous estimate (П11 г) — one line with the time shift of the first planned stop.
    /// </summary>
    public static IReadOnlyList<RuleExplanation> Explain(StopsEstimate e, string car, PaceChange? pace = null)
    {
        var lines = new List<RuleExplanation>();
        var n = e.StopsRemaining;
        var notes = e.Notes;
        string F(double x) => x.ToString("0.##", CultureInfo.InvariantCulture);

        if ((notes & StopsRuleNotes.UnknownStrategy) != 0)
            lines.Add(new(StopsRule.P5, n.IsKnown
                ? $"{car}: стратегия ? — своих стинтов нет. По классу ~{F(n.Mid)}, не меньше {F(n.Lo)}; последнее место — только худший случай"
                : $"{car}: стратегия ? — своих стинтов нет"));
        else if ((notes & StopsRuleNotes.SameModelCapacity) != 0)
            lines.Add(new(StopsRule.P5, $"{car}: своих стинтов нет — длина стинта по машинам той же модели (оценка слабая)"));

        bool pitGap = (notes & StopsRuleNotes.PitLaneGap) != 0;
        bool shortGap = (notes & StopsRuleNotes.ShortGapInCurrentStint) != 0;
        string gapLength = double.IsFinite(e.GapSeconds) && e.GapSeconds > 0 ? $"{F(e.GapSeconds)} с" : "длина неизвестна";

        if ((notes & (StopsRuleNotes.UnknownStop | StopsRuleNotes.GapInCurrentStint)) != 0 && n.IsKnown)
            lines.Add(new(StopsRule.P7,
                $"{car}: после последней обычной остановки {(pitGap ? "въезд или выезд из боксов пришёлся на разрыв данных" : (notes & StopsRuleNotes.GapInCurrentStint) != 0 ? "было время без данных" : "была стоянка неизвестного назначения")}. " +
                $"Центр — без подтверждённой заправки (допущение): {F(n.Mid)}; если заправили полностью — {F(n.Lo)}"));

        // П11 (з): one line, the case by the car state at the gap boundaries (DL-027); з3 — the assumption and the union (DL-032).
        var gapParts = new List<string>();
        if (pitGap)
            gapParts.Add($"{car}: стоял в боксе или на пит-лейне, когда пропали данные ({gapLength}), — въезд или выезд не наблюдался, сервис неизвестен");
        else if ((notes & StopsRuleNotes.GapInCurrentStint) != 0)
            gapParts.Add($"{car}: разрыв данных в текущем стинте ({gapLength}) мог скрыть остановку — возраст стинта {F(e.AgeLo)}–{F(e.AgeHi)} кругов");
        if (shortGap && e.IfServiced is { } sv && n.IsKnown)
        {
            string window = sv.PitWindowLaps.IsKnown ? $", окно до круга {F(sv.PitWindowLaps.Hi)}" : "";
            string upTo = double.IsPositiveInfinity(sv.StopsRemaining.Hi) ? "?" : F(sv.StopsRemaining.Hi);
            string who = gapParts.Count == 0 ? car + ": " : "";
            string seconds = double.IsFinite(e.GapSeconds) && e.GapSeconds > 0 ? F(e.GapSeconds) + " с " : "";
            gapParts.Add($"{who}разрыв данных {seconds}на трассе — обслуживание в нём не наблюдалось. " +
                $"Центр — без обслуживания (допущение): {F(n.Mid)}; если в разрыве был сервис — до {upTo}{window}. " +
                "Диапазон — оценка, не гарантированная граница");
        }
        if (gapParts.Count > 0) lines.Add(new(StopsRule.P11z, string.Join("; ", gapParts)));

        if ((notes & StopsRuleNotes.CapacityGrewWithAge) != 0 && e.StintCapacity.IsKnown)
            lines.Add(new(StopsRule.P8, shortGap
                ? $"{car}: уже {F(e.AgeLo)} кругов без остановки, если в разрыве не было обслуживания (допущение), — вместимость не меньше {F(e.AgeLo)}"
                : $"{car}: уже {F(e.AgeLo)} кругов без остановки — вместимость не меньше {F(e.StintCapacity.Lo)}"));

        if ((notes & StopsRuleNotes.ShortStintUpperBound) != 0 && e.ShortStints.Count > 0)
            lines.Add(new(StopsRule.P10, $"{car}: был стинт {F(e.ShortStints[0])} кругов, причина неизвестна. Верхняя граница остановок +1 (с запасом), окно не сдвинуто"));

        if ((notes & StopsRuleNotes.StintsExcluded) != 0)
        {
            var parts = new List<string>();
            foreach (var x in e.ExcludedStints)
                parts.Add($"{ReasonText(x.Reason)} ({F(x.Laps)})");
            lines.Add(new(StopsRule.P11a, $"{car}: длина стинта — по {e.StintsUsed} стинтам из {e.StintsCompleted}. Не учтены: {string.Join(", ", parts)}"));
        }

        if ((notes & StopsRuleNotes.IncompleteStintBound) != 0 && e.ObservedCapacity.IsKnown)
            lines.Add(new(StopsRule.P11b, $"{car}: неполный стинт без разрыва — вместимость не меньше {F(e.ObservedCapacity.Hi)}"));

        if ((notes & StopsRuleNotes.AgeOverMedian) != 0 && e.ObservedCapacity.IsKnown && e.StintCapacity.IsKnown)
        {
            string pit = e.PlannedStopLaps.Count > 0 ? $", пит ожидается с круга {e.PlannedStopLaps[0]}" : "";
            lines.Add(new(StopsRule.P11v,
                $"{car} едет {F(e.AgeLo)}-й круг при обычных {F(e.ObservedCapacity.Mid)} (максимум {F(e.ObservedCapacity.Hi)}): " +
                $"оценка вместимости до {F(e.StintCapacity.Hi)} кругов{pit}"));
        }

        // П11 (г): the planned lap stays, only the time of reaching it moves with the pace.
        if (pace is { } pc && e.PlannedStopLaps.Count > 0)
        {
            int k = e.PlannedStopLaps[0];
            double shift = PaceModel.SecondsToProgress(pc.Progress, k, pc.PaceNow) - PaceModel.SecondsToProgress(pc.Progress, k, pc.PaceBefore);
            if (double.IsFinite(shift) && Math.Abs(shift) >= 0.005)
                lines.Add(new(StopsRule.P11g,
                    $"Темп {car} изменился: пит на круге {k} ожидается на {F(Math.Abs(shift))} с {(shift > 0 ? "позже" : "раньше")}"));
        }

        if ((notes & StopsRuleNotes.ShortFinalStint) != 0)
            lines.Add(new(StopsRule.P11e, $"{car}: после последнего пита останется {F(e.FinalStintLaps)} круга — возможен короткий долив, в центре не учтён"));

        if ((notes & StopsRuleNotes.WindowStartsNow) != 0 && e.PitWindowLaps.IsKnown)
            lines.Add(new(StopsRule.P10, (notes & StopsRuleNotes.UnknownStrategy) != 0
                ? $"{car}: окно открыто с круга {F(e.PitWindowLaps.Lo)} — нижняя оценка вместимости неизвестна"
                : $"{car}: окно открыто с круга {F(e.PitWindowLaps.Lo)} — без подтверждённой заправки уже {F(e.AgeHi)} кругов, нижняя оценка вместимости {F(e.StintCapacity.Lo)}"));

        if ((notes & StopsRuleNotes.StopAtNextCrossing) != 0 && e.PlannedStopLaps.Count > 0)
            lines.Add(new(StopsRule.P11i, $"{car}: пит ожидается с ближайшего пересечения (круг {e.PlannedStopLaps[0]}), не раньше"));

        return lines;
    }

    private static string ReasonText(StintExclusion reason) => reason switch
    {
        StintExclusion.NotFull => "не полный",
        StintExclusion.UnobservedStart => "неполный",
        StintExclusion.AfterUnknownStop => "после стоянки неизвестного назначения",
        StintExclusion.ObservationGap => "с разрывом данных",
        StintExclusion.CautionLaps => "с жёлтыми кругами",
        StintExclusion.Short => "короткий",
        _ => "?",
    };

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
