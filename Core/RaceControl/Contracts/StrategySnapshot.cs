using System.Collections.Immutable;

namespace ApexHUD.Core.RaceControl.Contracts;

/// <summary>Pace model of an entry (07 §6): robust centre, spread, rolling mean; no formatting.</summary>
public readonly record struct PaceEstimate
{
    public PaceEstimate() { }
    /// <summary>c = median of the window (07 §6.2), s/lap.</summary>
    public double Center { get; init; } = double.NaN;
    /// <summary>σ̂ = 1.4826·MAD, s/lap.</summary>
    public double Sigma { get; init; } = double.NaN;
    /// <summary>Mean of the last 5 clean non-outlier laps (LT-17), s/lap.</summary>
    public double Average5 { get; init; } = double.NaN;
    /// <summary>Scenario band P̂_lo / P̂_hi (07 §6.4), s/lap.</summary>
    public double Low { get; init; } = double.NaN;
    public double High { get; init; } = double.NaN;
    public int CleanLaps { get; init; }
    public Strength Strength { get; init; }
    public Freshness Freshness { get; init; } = Freshness.Fresh;
}

/// <summary>Loss of a completed visit (07 §4.3). NaN = unknown.</summary>
public readonly record struct PitLossBreakdown
{
    public PitLossBreakdown() { }
    public int VisitNumber { get; init; }
    /// <summary>LL = Λ − R_sec.</summary>
    public double LaneLoss { get; init; } = double.NaN;
    /// <summary>OH = LL − S.</summary>
    public double Overhead { get; init; } = double.NaN;
    /// <summary>N = Σ (T_l − P̂) over the visit laps.</summary>
    public double NetLoss { get; init; } = double.NaN;
    /// <summary>X = N − LL.</summary>
    public double Extra { get; init; } = double.NaN;
    /// <summary>R_sec origin: Computed (own pass) or Estimated (class median).</summary>
    public ValueOrigin ReferenceOrigin { get; init; }
    /// <summary>N before 3 clean laps after the exit (07 §4.3).</summary>
    public bool Provisional { get; init; }
    public bool UnderCaution { get; init; }
}

/// <summary>Strategy of one entry (05 §8 output, 07 §5, §7). Positions and counts are whole numbers in ranges.</summary>
public sealed record EntryStrategy
{
    public required int EntryId { get; init; }
    /// <summary>Net position in class with range (07 §7: best/worst; LT-04). Never called "actual".</summary>
    public RangeCell NetPosition { get; init; } = RangeCell.Unknown;
    /// <summary>NT_i − min NT, s.</summary>
    public RangeCell NetGap { get; init; } = RangeCell.Unknown;
    /// <summary>n_i: remaining stops (07 §5; LT-24). Own car: Computed from FuelTracker.</summary>
    public RangeCell StopsRemaining { get; init; } = RangeCell.Unknown;
    /// <summary>Next pit window as lap numbers (07 §5.2; LT-25).</summary>
    public RangeCell PitWindowLaps { get; init; } = RangeCell.Unknown;
    /// <summary>Ŝ: stint capacity in laps (07 §5.2).</summary>
    public RangeCell StintCapacity { get; init; } = RangeCell.Unknown;
    /// <summary>E[L_stop,i] (07 §4.3), s.</summary>
    public RangeCell ExpectedStopLoss { get; init; } = RangeCell.Unknown;
    /// <summary>ρ_i: remainder of the current visit, ≥ 0 (07 §7, 07 §13 case 2), s.</summary>
    public RangeCell CurrentVisitRemainder { get; init; } = RangeCell.Unknown;
    public PaceEstimate Pace { get; init; } = new();
    public PitLossBreakdown LastVisitLoss { get; init; } = new();
    /// <summary>Median stationary time of the entry (LT-34), s.</summary>
    public ValueCell TypicalStationary { get; init; } = ValueCell.Unknown;
    /// <summary>Last stall deviates over the 07 §4.4 threshold.</summary>
    public bool StationaryAnomaly { get; init; }
}

/// <summary>Strategy alerts (04 §7.4). Text is chosen by the UI from the kind and the numbers.</summary>
public enum AlertKind : byte
{
    Unknown = 0,
    RivalPitEntry = 1,
    StationaryLonger = 2,
    StationaryShorter = 3,
    OwnPitWindowOpens = 4,
    OwnPitWindowCloses = 5,
    FuelSaveNeeded = 6,
    NetPositionChanged = 7,
    DataStale = 8,
    DataLost = 9,
    HistoryGap = 10,
    ChannelOverflow = 11,
    HistoryStopped = 12,
    RecordingMemoryOnly = 13,
}

public enum AlertSeverity : byte
{
    Info = 0,
    Warning = 1,
    Critical = 2,
}

/// <summary>
/// One alert (04 §7.4): reason as kind + numbers and a link to the event (<see cref="RelatedSeq"/>). Repeats with the
/// same <see cref="DedupKey"/> are suppressed (MATH-02).
/// </summary>
public readonly record struct StrategyAlert
{
    public StrategyAlert() { }
    public AlertKind Kind { get; init; }
    public AlertSeverity Severity { get; init; }
    public int EntryId { get; init; } = -1;
    public double SessionTime { get; init; } = double.NaN;
    /// <summary>Seq of the event behind the alert, 0 when none.</summary>
    public long RelatedSeq { get; init; }
    /// <summary>Main number (e.g. stationary 41.3 s).</summary>
    public double Value { get; init; } = double.NaN;
    /// <summary>Reference number (e.g. usual 28.0 s).</summary>
    public double Reference { get; init; } = double.NaN;
    public ulong DedupKey { get; init; }
}

/// <summary>Kinds of change explanations (07 §10).</summary>
public enum ExplanationKind : byte
{
    Unknown = 0,
    StopCompleted = 1,
    StopsEstimateChanged = 2,
    TrackPace = 3,
    OwnPlan = 4,
    ManualObservation = 5,
    /// <summary>MVP: which inputs changed (MATH-02).</summary>
    InputsChanged = 6,
}

/// <summary>One contribution to the change of a net gap between snapshots (07 §10).</summary>
public readonly record struct ChangeExplanation
{
    public ChangeExplanation() { }
    public ExplanationKind Kind { get; init; }
    public int EntryId { get; init; } = -1;
    /// <summary>Contribution to Δ(NT_j − NT_o), s.</summary>
    public double Contribution { get; init; } = double.NaN;
    public double Before { get; init; } = double.NaN;
    public double After { get; init; } = double.NaN;
    public long RelatedSeq { get; init; }
}

/// <summary>
/// Immutable strategy output (05 §8). Computed at most once a second from <see cref="RaceHistoryState"/> and
/// <see cref="LiveRaceSample"/>, never per telemetry frame (04 §3 p.8). On error the previous snapshot is kept with
/// <see cref="IsStale"/> = true.
/// </summary>
public sealed record StrategySnapshot
{
    public long Version { get; init; }
    /// <summary>History version the snapshot was computed from.</summary>
    public long HistoryVersion { get; init; }
    public double SessionTime { get; init; } = double.NaN;
    public bool IsStale { get; init; }
    /// <summary>Index = EntryId; null where nothing is known.</summary>
    public ImmutableArray<EntryStrategy?> Entries { get; init; } = ImmutableArray<EntryStrategy?>.Empty;
    public ImmutableArray<StrategyAlert> Alerts { get; init; } = ImmutableArray<StrategyAlert>.Empty;
    /// <summary>"Почему изменилось": up to 3 largest contributions (07 §10).</summary>
    public ImmutableArray<ChangeExplanation> Explanations { get; init; } = ImmutableArray<ChangeExplanation>.Empty;

    public EntryStrategy? EntryAt(int entryId) => entryId >= 0 && entryId < Entries.Length ? Entries[entryId] : null;
}
