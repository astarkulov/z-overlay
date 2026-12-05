namespace ApexHUD.Core.RaceControl.Contracts;

/// <summary>
/// How a Race Control value was obtained (docs/race-control/03 §2.1). Independent of <see cref="Freshness"/>:
/// an estimate can be fresh and a measurement can be stale. The UI shows both (04 §3, 09).
/// Values are explicit and persisted by name in the journal (06 §4): never renumber, only append.
/// </summary>
public enum ValueOrigin : byte
{
    /// <summary>No value: shown as "—" or "?", never as 0 (04 §3 p.2).</summary>
    Unknown = 0,
    /// <summary>Direct SDK value: FuelLevel, CarIdxLastLapTime, CarIdxOnPitRoad.</summary>
    Measured = 1,
    /// <summary>Event derived from measurements by a rule: rival stall, visit, driver change.</summary>
    Observed = 2,
    /// <summary>Deterministic function of measurements and observations: same-point gap, pit loss.</summary>
    Computed = 3,
    /// <summary>Model with assumptions from the past: stint capacity, rival stops.</summary>
    Estimated = 4,
    /// <summary>Estimate of the future: pit window, predicted finish, pit exit.</summary>
    Predicted = 5,
    /// <summary>Human mark (Pit Wall, 04 §6).</summary>
    Manual = 6,
    /// <summary>Parameter set by the user: service rule, extra lap, pace offset.</summary>
    UserAssumption = 7,
}

/// <summary>
/// How current a value is (03 §2.2). Mapping from phase 2 <c>DataFreshness</c>/<c>TimingQuality</c> is 03 §2.3
/// (implemented by INT-02 OriginMapping, not here). Manual marks and assumptions never age: always <see cref="Fresh"/>.
/// </summary>
public enum Freshness : byte
{
    /// <summary>Reflects the current state: source Fresh and the value updated at its expected cadence.</summary>
    Fresh = 0,
    /// <summary>Source alive, but the value is older than two expected intervals (03 §2.2).</summary>
    Aging = 1,
    /// <summary>Last known value: source Stale, car NotInWorld, or value obtained before a history gap.</summary>
    Stale = 2,
    /// <summary>No longer maintained: source Lost or the entry left the session.</summary>
    Lost = 3,
}

/// <summary>
/// Event-level quality flags (05 §4.1, 03 §2.3): a third dimension next to origin and freshness, never a replacement.
/// Persisted as an array of names (06 §4, field <c>q</c>).
/// </summary>
[Flags]
public enum EventQuality : byte
{
    None = 0,
    /// <summary>Time interpolated between timing points (crossing time from RaceTimingTracker.TryTimeAt).</summary>
    Interpolated = 1,
    /// <summary>First event after a history gap: its context (previous lap, open visit) may be missing.</summary>
    AfterGap = 2,
    /// <summary>Created by reconciliation (ResultsSnapshotObserved), time unknown (05 §7.3).</summary>
    Backfilled = 4,
    /// <summary>Derived by a rule without direct evidence (e.g. driver change bound to a visit without SessionInfo, LV-06).</summary>
    Inferred = 8,
    /// <summary>Only part of the event was seen (e.g. visit started before the timeline).</summary>
    Partial = 16,
}

/// <summary>
/// Robustness class of an estimate (07 §9 p.2). Shown next to ranges; not a probability.
/// </summary>
public enum Strength : byte
{
    /// <summary>Nothing to base the estimate on.</summary>
    None = 0,
    /// <summary>Only class data or 1–2 samples.</summary>
    Weak = 1,
    /// <summary>One full stint / 3–4 laps / 1–2 class visits.</summary>
    Medium = 2,
    /// <summary>≥ 2 full stints / ≥ 5 clean laps / ≥ 3 class visits (07 §9).</summary>
    Strong = 3,
}
