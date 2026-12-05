using System.Collections.Immutable;

namespace ApexHUD.Core.RaceControl.Contracts;

// History projections (05 §6.1, 06 §5): the state at time T is the fold of all events with time ≤ T (05 §1 p.5).
// Everything here is immutable. Numbers: seconds of session time, laps; unknown doubles are NaN, unknown ids −1.
// The canonical hash (HIST-01) covers every projection field except RaceHistoryState.Runtime.

/// <summary>Entry status (06 §5.1 <c>RaceEntry</c>).</summary>
public enum EntryStatus : byte
{
    Unknown = 0,
    Running = 1,
    InPit = 2,
    Garage = 3,
    NotInWorld = 4,
    Finished = 5,
    Left = 6,
}

/// <summary>How much of an entry's or stint's history is covered (06 §5.1 <c>StintRecord</c>, 05 §3.3, 07 §12).</summary>
[Flags]
public enum CoverageFlags : byte
{
    /// <summary>Full coverage.</summary>
    Full = 0,
    /// <summary>Began after the start (late join): counts are "≥".</summary>
    PartialStart = 1,
    /// <summary>End not seen (gap, identity change, overflow before the end).</summary>
    PartialEnd = 2,
    /// <summary>Contains a history gap.</summary>
    Gap = 4,
}

/// <summary>How a visit ended (05 §3.3: identity change closes it with "end unknown").</summary>
public enum VisitEnd : byte
{
    Open = 0,
    Completed = 1,
    EndUnknown = 2,
}

/// <summary>Tyre change outcome per wheel and visit (05 §6.2).</summary>
public enum TyreChangeOutcome : byte
{
    /// <summary>Visit not observed: "не видели ≠ не делали" (04 §6.2).</summary>
    Unknown = 0,
    /// <summary>Confirmed not changed (PW-05). Does not reset the age (07 §5.4).</summary>
    NotChanged = 1,
    /// <summary>Only "jacked up" (PW-01) or a partial observation.</summary>
    PossiblyChanged = 2,
    Changed = 3,
}

/// <summary>Knowledge of one wheel of a tyre set (06 §5.1 <c>TireSet</c>).</summary>
public enum WheelKnowledge : byte
{
    Unknown = 0,
    Possibly = 1,
    Known = 2,
}

/// <summary>Disk recording state of the history thread (amendment A, 06 §14).</summary>
public enum RecordingState : byte
{
    /// <summary>Recording off (default, 04 §10).</summary>
    Off = 0,
    /// <summary>Journal is written.</summary>
    Recording = 1,
    /// <summary>Recording wanted but impossible: history continues in memory (<see cref="MemoryOnlyReason"/>).</summary>
    MemoryOnly = 2,
}

/// <summary>Why recording is <see cref="RecordingState.MemoryOnly"/> (06 §14.3, 05 §13).</summary>
public enum MemoryOnlyReason : byte
{
    None = 0,
    DiskFull = 1,
    AccessDenied = 2,
    IoError = 3,
    /// <summary>Timeline journal reached 2 GiB.</summary>
    SizeLimit = 4,
    /// <summary>Unknown newer segment version: opened view-only (06 §14.3).</summary>
    UnsupportedJournalVersion = 5,
    /// <summary>Space is never written (not Live, D-13).</summary>
    NotLiveSpace = 6,
}

/// <summary>Timeline of one race in one history space (05 §3.1). Statuses shared with the manifest (06 §14).</summary>
public sealed record TimelineInfo
{
    public required Guid TimelineId { get; init; }
    public required RaceKey RaceKey { get; init; }
    public HistorySpace Space => RaceKey.Space;
    public long SourceGeneration { get; init; }
    public TimelineStatus Status { get; init; } = TimelineStatus.Active;
    /// <summary>Set iff <see cref="Status"/> is Incomplete (05 §7.5, amendment C).</summary>
    public IncompleteReason IncompleteReason { get; init; }
    /// <summary>Offline live race or other case where continuity is not guaranteed (05 §3.1).</summary>
    public bool ContinuityNotGuaranteed { get; init; }
    /// <summary>Session time where the history coverage starts (first frame or recovery).</summary>
    public double CoverageStartSessionTime { get; init; } = double.NaN;

    public bool IsIncomplete => Status == TimelineStatus.Incomplete;
}

/// <summary>Race session as seen by <c>RaceSessionStarted/Ended</c> (06 §5.1 <c>RaceSession</c>).</summary>
public sealed record RaceSessionRecord
{
    public SessionStartedPayload Start { get; init; } = new();
    public SessionDescriptor? Names { get; init; }
    public double StartedSessionTime { get; init; } = double.NaN;
    public double EndedSessionTime { get; init; } = double.NaN;
    public SessionEndReason EndReason { get; init; }
}

/// <summary>A CarIdx slot held by an entry from a Seq on (06 §5.1 "история слотов").</summary>
public readonly record struct SlotSpan(int CarIdx, long FromSeq, long ToSeq = long.MaxValue);

/// <summary>Completed lap (06 §5.1 <c>LapRecord</c>).</summary>
public sealed record LapRecord
{
    public int LapNumber { get; init; }
    public double CrossingTime { get; init; } = double.NaN;
    public double LapTime { get; init; } = double.NaN;
    public LapTimeSource Source { get; init; }
    public int DriverId { get; init; } = -1;
    public int StintNumber { get; init; }
    public int Position { get; init; }
    public int ClassPosition { get; init; }
    public LapFlags Flags { get; init; }
    /// <summary>Own car only.</summary>
    public double FuelUsedLiters { get; init; } = double.NaN;
    /// <summary>Seq of the event that last set this record.</summary>
    public long Seq { get; init; }
}

/// <summary>Pit visit (06 §5.1 <c>PitVisit</c>, formulas 07 §4).</summary>
public sealed record PitVisit
{
    public int VisitNumber { get; init; }
    public double EntryTime { get; init; } = double.NaN;
    public int EntryLap { get; init; } = -1;
    public double EntryLapPct { get; init; } = double.NaN;
    public double StallStart { get; init; } = double.NaN;
    public double StallEnd { get; init; } = double.NaN;
    public StallDetection Stall { get; init; }
    public double ExitTime { get; init; } = double.NaN;
    public int ExitLap { get; init; } = -1;
    public double ExitLapPct { get; init; } = double.NaN;
    /// <summary>Λ.</summary>
    public double LaneSeconds { get; init; } = double.NaN;
    /// <summary>S.</summary>
    public double StationarySeconds { get; init; } = double.NaN;
    /// <summary>R_sec.</summary>
    public double ReferencePassSeconds { get; init; } = double.NaN;
    /// <summary>LL = Λ − R_sec.</summary>
    public double LaneLossSeconds { get; init; } = double.NaN;
    /// <summary>Own car only: PitstopActive duration (07 §4.2).</summary>
    public double ServiceSeconds { get; init; } = double.NaN;
    public VisitKind Kind { get; init; }
    public EventQuality Quality { get; init; }
    public VisitEnd End { get; init; }
    /// <summary>A caution was out during the visit (excluded from medians, 07 §4.3).</summary>
    public bool UnderCaution { get; init; }
    public int DriverBefore { get; init; } = -1;
    public int DriverAfter { get; init; } = -1;
    /// <summary>Manual observations on this visit (ids into <see cref="RaceHistoryState.Observations"/>).</summary>
    public ImmutableList<Guid> ObservationIds { get; init; } = ImmutableList<Guid>.Empty;
}

/// <summary>Stint (06 §5.1 <c>StintRecord</c>), derived from visits (05 §6.2): from the exit of visit k−1 (or start / join) to the entry of visit k.</summary>
public sealed record StintRecord
{
    public int StintNumber { get; init; }
    /// <summary>Visit that started the stint; 0 = race start or join.</summary>
    public int StartVisit { get; init; }
    public double StartTime { get; init; } = double.NaN;
    public int StartLap { get; init; } = -1;
    /// <summary>NaN while the stint is open.</summary>
    public double EndTime { get; init; } = double.NaN;
    public int EndLap { get; init; } = -1;
    /// <summary>Visit that ended the stint; 0 while open.</summary>
    public int EndVisit { get; init; }
    public int Laps { get; init; }
    public int CleanLaps { get; init; }
    public ImmutableList<int> DriverIds { get; init; } = ImmutableList<int>.Empty;
    /// <summary>Tyre state at the stint start (worst knowledge across wheels).</summary>
    public TyreChangeOutcome TyresAtStart { get; init; }
    public CoverageFlags Coverage { get; init; }
}

/// <summary>One driver's time at the wheel of an entry (05 §6.1).</summary>
public sealed record DriverSpell
{
    public int DriverId { get; init; } = -1;
    public double StartTime { get; init; } = double.NaN;
    public int StartLap { get; init; } = -1;
    public double EndTime { get; init; } = double.NaN;
    public int EndLap { get; init; } = -1;
    public DriverChangeMethod Method { get; init; }
}

/// <summary>Driver registry entry (06 §5.1 <c>Driver</c>); index = DriverId.</summary>
public sealed record DriverRecord(int DriverId, DriverIdentity Identity, int EntryId);

/// <summary>Tyre outcome of one visit per wheel (05 §6.2), from marks and SDK data.</summary>
public readonly record struct TireVisitOutcome(
    int VisitNumber, int Lap,
    TyreChangeOutcome FrontLeft, TyreChangeOutcome FrontRight, TyreChangeOutcome RearLeft, TyreChangeOutcome RearRight,
    ValueOrigin Origin);

/// <summary>
/// Inputs of the tyre-age range of one wheel (07 §5.4): lap of the last known change (v_known) and of the last
/// Unknown/PossiblyChanged visit after it (v_unk). −1 = none. The range itself is computed by HIST-02.
/// </summary>
public readonly record struct WheelAgeBasis(int KnownChangeLap, int UncertainLap, int HistoryStartLap);

/// <summary>Tyre set (06 §5.1 <c>TireSet</c>).</summary>
public sealed record TireSet
{
    public int SetNumber { get; init; }
    public int InstalledVisit { get; init; }
    public WheelKnowledge FrontLeft { get; init; }
    public WheelKnowledge FrontRight { get; init; }
    public WheelKnowledge RearLeft { get; init; }
    public WheelKnowledge RearRight { get; init; }
    /// <summary>Compound index if known (SDK-15), −1 otherwise.</summary>
    public int Compound { get; init; } = -1;
    public ValueOrigin Origin { get; init; }
}

/// <summary>Tyre history of an entry (05 §6.1 <c>TireHistory</c>, HIST-02).</summary>
public sealed record TireHistory
{
    public static TireHistory Empty { get; } = new();
    public ImmutableList<TireVisitOutcome> Visits { get; init; } = ImmutableList<TireVisitOutcome>.Empty;
    public ImmutableList<TireSet> Sets { get; init; } = ImmutableList<TireSet>.Empty;
    public WheelAgeBasis FrontLeft { get; init; } = new(-1, -1, -1);
    public WheelAgeBasis FrontRight { get; init; } = new(-1, -1, -1);
    public WheelAgeBasis RearLeft { get; init; } = new(-1, -1, -1);
    public WheelAgeBasis RearRight { get; init; } = new(-1, -1, -1);
}

/// <summary>Own car only: service observed at a visit (06 §5.1 <c>PitServiceObservation</c>).</summary>
public sealed record PitServiceObservation
{
    public int VisitNumber { get; init; }
    public RefuelObservedPayload? Refuel { get; init; }
    public OwnPitServicePayload? Service { get; init; }
}

/// <summary>History coverage of an entry (05 §6.1 <c>HistoryCoverage</c>, 05 §7.4).</summary>
public sealed record HistoryCoverage
{
    public static HistoryCoverage Full { get; } = new();
    public CoverageFlags Flags { get; init; }
    /// <summary>First session time with history for this entry.</summary>
    public double StartSessionTime { get; init; } = double.NaN;
    /// <summary>Laps completed when the history began (late join base from ResultsSnapshotObserved), −1 unknown.</summary>
    public int StartLap { get; init; } = -1;
    public int GapCount { get; init; }
    public double GapSeconds { get; init; }
    /// <summary>Laps known to exist but with unknown time (Backfilled, 05 §7.3).</summary>
    public int BackfilledLaps { get; init; }
}

/// <summary>Per-entry projection (05 §6.1). Index in <see cref="RaceHistoryState.Entries"/> = EntryId.</summary>
public sealed record EntryHistory(
    int EntryId,
    EntryIdentity Identity,
    EntryStatus Status,
    ImmutableList<LapRecord> Laps,
    ImmutableList<PitVisit> Visits,
    ImmutableList<StintRecord> Stints,
    ImmutableList<DriverSpell> DriverSpells,
    TireHistory Tires,
    HistoryCoverage Coverage)
{
    public ImmutableList<SlotSpan> Slots { get; init; } = ImmutableList<SlotSpan>.Empty;
    public ImmutableList<PitServiceObservation> PitServices { get; init; } = ImmutableList<PitServiceObservation>.Empty;
    public int CurrentDriverId { get; init; } = -1;
    public double FirstSeenSessionTime { get; init; } = double.NaN;
    public double LastSeenSessionTime { get; init; } = double.NaN;
}

/// <summary>A period of a race phase (05 §6.1 <c>FlagPeriod</c>); <see cref="End"/> NaN while open.</summary>
public readonly record struct FlagPeriod(double Start, double End, RacePhase Phase, uint Flags);

/// <summary>A history gap (05 §6.1 <c>GapPeriod</c>, 05 §7.4): shown on the time axis and in row quality.</summary>
public readonly record struct GapPeriod(
    GapReason Reason, double From, double To, uint FromExtractorSeq, uint ToExtractorSeq, ulong Dropped, long SourceGeneration, long Seq);

/// <summary>Kind of a revision in an observation's audit trail.</summary>
public enum ObservationRevisionKind : byte
{
    Added = 1,
    Corrected = 2,
    Retracted = 3,
    Reinstated = 4,
}

/// <summary>One step of an observation's audit trail (06 §5.1 "версии правок").</summary>
public readonly record struct ObservationRevision(long Seq, ObservationRevisionKind Kind, ObservationMarks Marks, string? Note, double SessionTime);

/// <summary>Pit Wall observation projection (06 §5.1 <c>ManualObservation</c>); its history is the events (05 §6.3).</summary>
public sealed record ManualObservation
{
    public required Guid ObservationId { get; init; }
    public int EntryId { get; init; } = -1;
    public int VisitNumber { get; init; }
    public ObservationMarks Marks { get; init; }
    public string? Note { get; init; }
    public DateTime CreatedUtc { get; init; }
    public double CreatedSessionTime { get; init; } = double.NaN;
    public bool Retracted { get; init; }
    /// <summary>Audit trail; excluded from the "hash after Retracted = hash before Added" check (SC-08).</summary>
    public ImmutableList<ObservationRevision> Revisions { get; init; } = ImmutableList<ObservationRevision>.Empty;
}

/// <summary>Notable event for the event feed S-10 (04 §4): pits, driver changes, flags, gaps, marks. Laps are not logged.</summary>
public readonly record struct EventLogEntry(long Seq, RaceEventKind Kind, double SessionTime, int EntryId, int VisitNumber, Guid ObservationId);

/// <summary>Counters of the fold (05 §7.3: duplicates are counted, not applied; 06 §14.3: unknown events skipped).</summary>
public readonly record struct HistoryCounters(long EventsApplied, long DuplicatesSkipped, long UnknownSkipped);

/// <summary>
/// Runtime status of the history thread (amendment A, 06 §14): not a fold of events, so excluded from the canonical
/// hash and from rewind determinism (05 §9.3).
/// </summary>
public sealed record HistoryRuntimeStatus
{
    public static HistoryRuntimeStatus Initial { get; } = new();

    public RecordingState Recording { get; init; } = RecordingState.Off;
    /// <summary>Set iff <see cref="Recording"/> is MemoryOnly.</summary>
    public MemoryOnlyReason MemoryOnlyReason { get; init; }
    /// <summary>"История остановлена" after an exception until the restart (05 §13).</summary>
    public bool Stopped { get; init; }
    /// <summary>Highest Seq confirmed on disk; 0 when none.</summary>
    public long DurableSeq { get; init; }
    /// <summary>Durability of every observation (06 §14.2). Missing id = <see cref="DurabilityState.Pending"/>.</summary>
    public ImmutableDictionary<Guid, DurabilityState> ObservationDurability { get; init; } = ImmutableDictionary<Guid, DurabilityState>.Empty;
    /// <summary>The timeline was restored from the journal in this process (UI-09 "восстановлено с разрывом").</summary>
    public bool Recovered { get; init; }

    public DurabilityState DurabilityOf(Guid observationId) =>
        ObservationDurability.TryGetValue(observationId, out var d) ? d : DurabilityState.Pending;

    /// <summary>Invariant: MemoryOnly ⇔ a reason.</summary>
    public bool IsValid => (Recording == RecordingState.MemoryOnly) == (MemoryOnlyReason != MemoryOnlyReason.None);
}

/// <summary>
/// Immutable history state (05 §6.1): the fold of events (05 §6.2). Shape of the positional part as in 05 §6.1;
/// additional projections are init properties.
/// </summary>
public sealed record RaceHistoryState(
    TimelineInfo Timeline,
    long LastSeq,
    double LastSessionTime,
    ImmutableArray<EntryHistory> Entries,
    ImmutableArray<DriverRecord> Drivers,
    ImmutableList<FlagPeriod> FlagPeriods,
    ImmutableList<GapPeriod> Gaps,
    ImmutableDictionary<Guid, ManualObservation> Observations,
    int? OwnEntryId,
    ImmutableHashSet<int> Watchlist)
{
    /// <summary>Current CarIdx → EntryId map (06 §5.2), length 64, −1 = empty slot.</summary>
    public ImmutableArray<int> EntryIdByCarIdx { get; init; } = EmptySlots;
    public RaceSessionRecord? Session { get; init; }
    public OwnEntrySource OwnEntrySource { get; init; }
    public ImmutableList<EventLogEntry> EventLog { get; init; } = ImmutableList<EventLogEntry>.Empty;
    public HistoryCounters Counters { get; init; }
    /// <summary>Not part of the projection (see <see cref="HistoryRuntimeStatus"/>).</summary>
    public HistoryRuntimeStatus Runtime { get; init; } = HistoryRuntimeStatus.Initial;

    private static readonly ImmutableArray<int> EmptySlots = Enumerable.Repeat(-1, LiveRaceSample.MaxCars).ToImmutableArray();

    /// <summary>The state before the first event of <paramref name="timeline"/>.</summary>
    public static RaceHistoryState Empty(TimelineInfo timeline) => new(
        timeline, 0, double.NaN,
        ImmutableArray<EntryHistory>.Empty, ImmutableArray<DriverRecord>.Empty,
        ImmutableList<FlagPeriod>.Empty, ImmutableList<GapPeriod>.Empty,
        ImmutableDictionary<Guid, ManualObservation>.Empty, null, ImmutableHashSet<int>.Empty);

    /// <summary>Entry by id, or null.</summary>
    public EntryHistory? EntryAt(int entryId) => entryId >= 0 && entryId < Entries.Length ? Entries[entryId] : null;
}
