using System.Collections.Immutable;

namespace ApexHUD.Core.RaceControl.Contracts;

/// <summary>Marks a <see cref="RowModel"/> property as the data of a Live Timing column LT-xx (04 §5, 10 §4.1).</summary>
[AttributeUsage(AttributeTargets.Property, AllowMultiple = true)]
public sealed class TimingColumnAttribute : Attribute
{
    public TimingColumnAttribute(string columnId) => ColumnId = columnId;
    public string ColumnId { get; }
}

/// <summary>Status column LT-28 (10 §4.1): empty on track; ПИТ, БОКС, ВЫЕЗД, ГАРАЖ, НЕТ В МИРЕ, ФИНИШ.</summary>
public enum RowStatus : byte
{
    Unknown = 0,
    OnTrack = 1,
    PitLane = 2,
    InStall = 3,
    PitExit = 4,
    Garage = 5,
    NotInWorld = 6,
    Finished = 7,
    Left = 8,
}

/// <summary>Row warnings for the quality column LT-29.</summary>
[Flags]
public enum RowWarnings : byte
{
    None = 0,
    HistoryGap = 1,
    PartialHistory = 2,
    StaleInputs = 4,
    IdentityChanged = 8,
}

/// <summary>Quality column LT-29: freshness, coverage, gaps, warnings (09 §3.2).</summary>
public readonly record struct RowQuality(Freshness Freshness, CoverageFlags Coverage, int GapCount, RowWarnings Warnings);

/// <summary>Gap column LT-12: seconds and laps behind (07 §3.2: "+n кр." when n ≥ 1, decided by progress difference).</summary>
public readonly record struct GapCell(ValueCell Seconds, int LapsBehind)
{
    public static GapCell Unknown => new(ValueCell.Unknown, -1);
}

/// <summary>Observation coverage LT-35: visits with marks / partially marked / total.</summary>
public readonly record struct ObservationCoverage(int Marked, int Partial, int Total);

/// <summary>
/// One Live Timing row (05 §8, 04 §5): stable by <see cref="EntryId"/>, so the UI applies frames as a diff and keeps
/// selection and scroll (10 §4.5). Numbers are unformatted (seconds, laps, positions); the UI formats (10 §12). Every
/// value carries origin and freshness; unknown is <see cref="ValueCell.Unknown"/> / <see cref="RangeCell.Unknown"/>,
/// never 0 (AC-M-05). Covers the M columns of 04 §5; A/O columns are added by CORE-02.
/// </summary>
public sealed record RowModel
{
    public required int EntryId { get; init; }
    /// <summary>Current slot, −1 when not in the session.</summary>
    public int CarIdx { get; init; } = -1;
    public bool IsOwn { get; init; }
    public bool IsWatched { get; init; }
    public int ClassId { get; init; } = -1;

    [TimingColumn("LT-01")] public ValueCell TrackPosition { get; init; } = ValueCell.Unknown;
    [TimingColumn("LT-02")] public ValueCell ClassPosition { get; init; } = ValueCell.Unknown;
    /// <summary>MVP: tooltip only (04 §5).</summary>
    [TimingColumn("LT-03")] public ValueCell OfficialPosition { get; init; } = ValueCell.Unknown;
    [TimingColumn("LT-04")] public RangeCell NetPosition { get; init; } = RangeCell.Unknown;
    [TimingColumn("LT-06")] public string CarNumber { get; init; } = "";
    /// <summary>Class colour 0xRRGGBB for the class stripe of LT-06.</summary>
    public uint ClassColorRgb { get; init; }
    [TimingColumn("LT-07")] public string TeamName { get; init; } = "";
    /// <summary>Observed via SessionInfo with a delay (LT-08).</summary>
    [TimingColumn("LT-08")] public string DriverName { get; init; } = "";
    [TimingColumn("LT-09")] public string CarName { get; init; } = "";
    [TimingColumn("LT-10")] public string ClassName { get; init; } = "";
    [TimingColumn("LT-11")] public ValueCell Laps { get; init; } = ValueCell.Unknown;
    [TimingColumn("LT-12")] public GapCell GapToClassLeader { get; init; } = GapCell.Unknown;
    [TimingColumn("LT-13")] public ValueCell Interval { get; init; } = ValueCell.Unknown;
    [TimingColumn("LT-14")] public ValueCell LastLap { get; init; } = ValueCell.Unknown;
    [TimingColumn("LT-15")] public ValueCell BestLap { get; init; } = ValueCell.Unknown;
    [TimingColumn("LT-16")] public ValueCell CleanPace { get; init; } = ValueCell.Unknown;
    [TimingColumn("LT-17")] public ValueCell Average5 { get; init; } = ValueCell.Unknown;
    /// <summary>Laps since the last pit exit ("≥" with partial history).</summary>
    [TimingColumn("LT-19")] public ValueCell StintLaps { get; init; } = ValueCell.Unknown;
    /// <summary>Seconds since the last pit exit (shown as minutes by the UI).</summary>
    [TimingColumn("LT-19")] public ValueCell StintSeconds { get; init; } = ValueCell.Unknown;
    [TimingColumn("LT-20")] public ValueCell PitCount { get; init; } = ValueCell.Unknown;
    [TimingColumn("LT-21")] public ValueCell PitLaneSeconds { get; init; } = ValueCell.Unknown;
    [TimingColumn("LT-22")] public ValueCell StationarySeconds { get; init; } = ValueCell.Unknown;
    [TimingColumn("LT-23")] public ValueCell PitLoss { get; init; } = ValueCell.Unknown;
    [TimingColumn("LT-24")] public RangeCell StopsRemaining { get; init; } = RangeCell.Unknown;
    [TimingColumn("LT-25")] public RangeCell PitWindowLaps { get; init; } = RangeCell.Unknown;
    /// <summary>Tyre age in laps as a range (07 §5.4); <see cref="ValueFlags.AwaitingMark"/> for an unobserved visit.</summary>
    [TimingColumn("LT-26")] public RangeCell TireAgeLaps { get; init; } = RangeCell.Unknown;
    [TimingColumn("LT-27")] public ValueCell TireCompound { get; init; } = ValueCell.Unknown;
    [TimingColumn("LT-28")] public RowStatus Status { get; init; }
    /// <summary>Seconds in the current status (ПИТ 0:06, БОКС 0:21).</summary>
    [TimingColumn("LT-28")] public ValueCell StatusSeconds { get; init; } = ValueCell.Unknown;
    [TimingColumn("LT-29")] public RowQuality Quality { get; init; }
    [TimingColumn("LT-33")] public ValueCell LastVisitLap { get; init; } = ValueCell.Unknown;
    [TimingColumn("LT-34")] public ValueCell TypicalStationary { get; init; } = ValueCell.Unknown;
    [TimingColumn("LT-35")] public ObservationCoverage Observations { get; init; }
}

/// <summary>Race overview S-01 (04 §4): state, time/laps to go, flag, freshness, coverage, our class/position.</summary>
public sealed record RaceSummary
{
    public HistorySpace Space { get; init; }
    public ReplayMode Replay { get; init; }
    public SessionKind Session { get; init; }
    public RaceEndRule EndRule { get; init; }
    public RacePhase Phase { get; init; }
    public ValueCell TimeRemaining { get; init; } = ValueCell.Unknown;
    public ValueCell LapsRemaining { get; init; } = ValueCell.Unknown;
    public Freshness DataFreshness { get; init; } = Freshness.Lost;
    public double CoverageStartSessionTime { get; init; } = double.NaN;
    public int GapCount { get; init; }
    public int? OwnEntryId { get; init; }
    public int OwnClassId { get; init; } = -1;
    public ValueCell OwnClassPosition { get; init; } = ValueCell.Unknown;
    public RangeCell OwnNetPosition { get; init; } = RangeCell.Unknown;
    public TimelineStatus TimelineStatus { get; init; }
    public IncompleteReason IncompleteReason { get; init; }
}

/// <summary>Priority reasons of a queue card (04 §6.3), shown as chips (10 §5.2).</summary>
[Flags]
public enum PriorityReasons : byte
{
    None = 0,
    /// <summary>+100.</summary>
    Watchlist = 1,
    /// <summary>+50: same class and net position within ±2 of ours.</summary>
    StrategicRival = 2,
    /// <summary>+20.</summary>
    SameClass = 4,
    /// <summary>+30.</summary>
    InStall = 8,
    /// <summary>−200.</summary>
    AlreadyMarked = 16,
}

/// <summary>Phase of a queued visit (10 §5.5).</summary>
public enum CardPhase : byte
{
    PitLane = 1,
    InStall = 2,
    PitExit = 3,
    /// <summary>Exited; the card closes 60 s after the exit (04 §6.3).</summary>
    Closed = 4,
}

/// <summary>A card of the observation queue (04 §6.3, INT-02).</summary>
public sealed record ObservationCard
{
    public required int EntryId { get; init; }
    public required int VisitNumber { get; init; }
    public CardPhase Phase { get; init; }
    public double EntryTime { get; init; } = double.NaN;
    public double StallStart { get; init; } = double.NaN;
    public double ExitTime { get; init; } = double.NaN;
    /// <summary>Session time when the card closes (exit + 60 s); NaN while the car is on pit road.</summary>
    public double ClosesAt { get; init; } = double.NaN;
    public int Priority { get; init; }
    public PriorityReasons Reasons { get; init; }
    public bool HasObservation { get; init; }
    /// <summary>Not in the class filter: listed as "ещё 1 в пит-лейне … вне фильтра класса" (10 §5.2).</summary>
    public bool OutsideClassFilter { get; init; }
}

/// <summary>Observation queue: at most three active cards, the rest counted (04 §6.3).</summary>
public sealed record ObservationQueueView
{
    public const int MaxActiveCards = 3;
    public static ObservationQueueView Empty { get; } = new();
    public ImmutableArray<ObservationCard> Active { get; init; } = ImmutableArray<ObservationCard>.Empty;
    public ImmutableArray<ObservationCard> More { get; init; } = ImmutableArray<ObservationCard>.Empty;
    public ImmutableArray<ObservationCard> RecentlyClosed { get; init; } = ImmutableArray<ObservationCard>.Empty;
    public int MoreCount => More.Length;
}

/// <summary>An observation as the UI shows it, with its durability (06 §14.2, UI-03, UI-09).</summary>
public sealed record ObservationView
{
    public required Guid ObservationId { get; init; }
    public int EntryId { get; init; } = -1;
    public int VisitNumber { get; init; }
    public ObservationMarks Marks { get; init; }
    public string? Note { get; init; }
    public bool Retracted { get; init; }
    public bool Edited { get; init; }
    public DurabilityState Durability { get; init; }
}

/// <summary>Recording status for the window status bar (UI-09): off / writing / memory only (reason) / recovered with a gap.</summary>
public sealed record RecordingStatusView
{
    public static RecordingStatusView Off { get; } = new();
    public HistoryRecordingMode Mode { get; init; }
    public RecordingState State { get; init; }
    public MemoryOnlyReason MemoryOnlyReason { get; init; }
    public bool Recovered { get; init; }
    /// <summary>Marks not yet durable (Pending or Failed): shown with a sign and a caption (AC-UX-06).</summary>
    public int UnsavedObservations { get; init; }
}

/// <summary>
/// Immutable UI frame (05 §8): composed at 4 Hz from the latest <see cref="LiveRaceSample"/>,
/// <see cref="RaceHistoryState"/> and <see cref="StrategySnapshot"/> (which may be missing). Published to a slot and
/// applied on the UI thread. Charts and the stint timeline read <see cref="History"/> directly.
/// </summary>
public sealed record RaceControlFrame
{
    public long FrameSeq { get; init; }
    public long HistoryVersion { get; init; }
    /// <summary>0 when no strategy snapshot exists yet.</summary>
    public long StrategyVersion { get; init; }
    public double SessionTime { get; init; } = double.NaN;
    public RaceSummary Summary { get; init; } = new();
    /// <summary>One row per entry, keyed by EntryId (stable diff key).</summary>
    public ImmutableArray<RowModel> Rows { get; init; } = ImmutableArray<RowModel>.Empty;
    public ObservationQueueView Queue { get; init; } = ObservationQueueView.Empty;
    public ImmutableArray<ObservationView> Observations { get; init; } = ImmutableArray<ObservationView>.Empty;
    public ImmutableArray<StrategyAlert> Alerts { get; init; } = ImmutableArray<StrategyAlert>.Empty;
    public ImmutableArray<ChangeExplanation> Explanations { get; init; } = ImmutableArray<ChangeExplanation>.Empty;
    public RecordingStatusView Recording { get; init; } = RecordingStatusView.Off;
    public LiveRaceSample? Live { get; init; }
    public RaceHistoryState? History { get; init; }
    public StrategySnapshot? Strategy { get; init; }

    /// <summary>The frame shown before any data arrives (empty state, UI-01).</summary>
    public static RaceControlFrame Empty { get; } = new();
}
