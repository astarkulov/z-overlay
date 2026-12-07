namespace ApexHUD.Core.RaceControl.Contracts;

/// <summary>
/// Domain event kinds — the catalog of 05 §4.2. Stored as <c>ushort</c> in the envelope and by name in the journal
/// (06 §4, field <c>k</c>). Values are explicit and frozen: never renumber or reuse a value, only append.
/// </summary>
public enum RaceEventKind : ushort
{
    /// <summary>Not an event (default value). Never emitted.</summary>
    None = 0,
    RaceSessionStarted = 1,
    RaceSessionEnded = 2,
    EntryRegistered = 3,
    EntryIdentityChanged = 4,
    DriverChanged = 5,
    LapCompleted = 6,
    PitEntered = 7,
    PitStallReached = 8,
    PitStallLeft = 9,
    PitExited = 10,
    PitVisitCompleted = 11,
    RefuelObserved = 12,
    /// <summary>MVP kind; its fields stay BLOCKED until live checks LV-02…LV-04 (03 §4).</summary>
    OwnPitServiceObserved = 13,
    RaceFlagChanged = 14,
    /// <summary>Advanced stage; enabled only after LV-09 (03 §4).</summary>
    CarFlagChanged = 15,
    TelemetryGapDetected = 16,
    ResultsSnapshotObserved = 17,
    ManualObservationAdded = 18,
    ManualObservationCorrected = 19,
    ManualObservationRetracted = 20,
    ManualObservationReinstated = 21,
    OwnEntryAssigned = 22,
    WatchlistChanged = 23,
    /// <summary>Advanced stage.</summary>
    StrategySnapshotRecorded = 24,
}

/// <summary>Delivery stage of an event kind (05 §4.2, column "Этап").</summary>
public enum RaceStage : byte
{
    Mvp = 1,
    Advanced = 2,
    Hardening = 3,
}

/// <summary>
/// Static facts about the catalog of 05 §4.2: stage, payload type, schema version. Pure lookups, no state.
/// </summary>
public static class RaceEventCatalog
{
    /// <summary>Schema version written to <see cref="RaceEventHeader.SchemaVersion"/> for every kind in contracts v1 (06 §10).</summary>
    public const byte CurrentSchemaVersion = 1;

    /// <summary>All real kinds in numeric order (without <see cref="RaceEventKind.None"/>).</summary>
    public static IReadOnlyList<RaceEventKind> All { get; } = Enum.GetValues<RaceEventKind>().Where(k => k != RaceEventKind.None).ToArray();

    // Index = numeric value of a kind; true for every real kind of the catalog. Built once from the declared values, so
    // a kind appended later (only appends, see RaceEventKind) is covered without editing this table.
    private static readonly bool[] s_isEventKind = BuildEventKindTable();

    /// <summary>
    /// True when <paramref name="kind"/> is a real catalog kind (declared and not <see cref="RaceEventKind.None"/>).
    /// Allocation-free on every call, unlike <c>Enum.IsDefined</c>, which allocates after each garbage collection
    /// (DL-035); used on the event-creation hot path.
    /// </summary>
    internal static bool IsEventKind(RaceEventKind kind)
    {
        uint index = (ushort)kind;
        var table = s_isEventKind;
        return index < (uint)table.Length && table[index];
    }

    private static bool[] BuildEventKindTable()
    {
        var kinds = Enum.GetValues<RaceEventKind>();
        var table = new bool[(int)kinds.Max() + 1];
        foreach (var k in kinds)
            if (k != RaceEventKind.None) table[(ushort)k] = true;
        return table;
    }

    /// <summary>Stage of the kind (05 §4.2).</summary>
    public static RaceStage StageOf(RaceEventKind kind) => kind switch
    {
        RaceEventKind.CarFlagChanged or RaceEventKind.StrategySnapshotRecorded => RaceStage.Advanced,
        RaceEventKind.None => throw new ArgumentOutOfRangeException(nameof(kind)),
        _ when Enum.IsDefined(kind) => RaceStage.Mvp,
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    /// <summary>The payload struct of the kind inside <see cref="RaceEventPayload"/> (05 §4.1: one payload per kind).</summary>
    public static Type PayloadTypeOf(RaceEventKind kind) => kind switch
    {
        RaceEventKind.RaceSessionStarted => typeof(SessionStartedPayload),
        RaceEventKind.RaceSessionEnded => typeof(SessionEndedPayload),
        RaceEventKind.EntryRegistered => typeof(EntryRegisteredPayload),
        RaceEventKind.EntryIdentityChanged => typeof(EntryIdentityChangedPayload),
        RaceEventKind.DriverChanged => typeof(DriverChangedPayload),
        RaceEventKind.LapCompleted => typeof(LapCompletedPayload),
        RaceEventKind.PitEntered or RaceEventKind.PitStallReached or RaceEventKind.PitStallLeft or RaceEventKind.PitExited
            => typeof(PitTransitionPayload),
        RaceEventKind.PitVisitCompleted => typeof(PitVisitCompletedPayload),
        RaceEventKind.RefuelObserved => typeof(RefuelObservedPayload),
        RaceEventKind.OwnPitServiceObserved => typeof(OwnPitServicePayload),
        RaceEventKind.RaceFlagChanged => typeof(RaceFlagChangedPayload),
        RaceEventKind.CarFlagChanged => typeof(CarFlagChangedPayload),
        RaceEventKind.TelemetryGapDetected => typeof(TelemetryGapPayload),
        RaceEventKind.ResultsSnapshotObserved => typeof(ResultsSnapshotPayload),
        RaceEventKind.ManualObservationAdded => typeof(ObservationAddedPayload),
        RaceEventKind.ManualObservationCorrected => typeof(ObservationCorrectedPayload),
        RaceEventKind.ManualObservationRetracted or RaceEventKind.ManualObservationReinstated => typeof(ObservationRefPayload),
        RaceEventKind.OwnEntryAssigned => typeof(OwnEntryAssignedPayload),
        RaceEventKind.WatchlistChanged => typeof(WatchlistChangedPayload),
        RaceEventKind.StrategySnapshotRecorded => typeof(StrategySnapshotRecordedPayload),
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    /// <summary>
    /// Type of the immutable attachment of the kind (05 §7.1: strings travel by reference), or null when the kind has
    /// none. <see cref="AttachmentRequired"/> tells whether it may be absent.
    /// </summary>
    public static Type? AttachmentTypeOf(RaceEventKind kind) => kind switch
    {
        RaceEventKind.RaceSessionStarted => typeof(SessionDescriptor),
        RaceEventKind.EntryRegistered or RaceEventKind.EntryIdentityChanged => typeof(EntryIdentity),
        RaceEventKind.DriverChanged => typeof(DriverIdentity),
        RaceEventKind.ResultsSnapshotObserved => typeof(ResultsSnapshot),
        RaceEventKind.ManualObservationAdded or RaceEventKind.ManualObservationCorrected => typeof(string),
        _ => null,
    };

    /// <summary>True when the event is invalid without its attachment.</summary>
    public static bool AttachmentRequired(RaceEventKind kind) => kind is RaceEventKind.EntryRegistered
        or RaceEventKind.EntryIdentityChanged or RaceEventKind.ResultsSnapshotObserved;

    /// <summary>
    /// Kinds produced by user commands (05 §6.3): written as their own journal batch with an immediate flush (06 §7).
    /// </summary>
    public static bool IsUserInput(RaceEventKind kind) => kind is RaceEventKind.ManualObservationAdded
        or RaceEventKind.ManualObservationCorrected or RaceEventKind.ManualObservationRetracted
        or RaceEventKind.ManualObservationReinstated or RaceEventKind.WatchlistChanged
        or RaceEventKind.OwnEntryAssigned;

    /// <summary>
    /// Kinds that trigger a strategy recompute (05 §8: lap, pit, manual mark, flag, driver change, gap).
    /// </summary>
    public static bool TriggersStrategy(RaceEventKind kind) => kind is RaceEventKind.LapCompleted
        or RaceEventKind.PitEntered or RaceEventKind.PitStallReached or RaceEventKind.PitStallLeft
        or RaceEventKind.PitExited or RaceEventKind.PitVisitCompleted or RaceEventKind.RefuelObserved
        or RaceEventKind.DriverChanged or RaceEventKind.RaceFlagChanged or RaceEventKind.TelemetryGapDetected
        or RaceEventKind.ManualObservationAdded or RaceEventKind.ManualObservationCorrected
        or RaceEventKind.ManualObservationRetracted or RaceEventKind.ManualObservationReinstated
        or RaceEventKind.OwnEntryAssigned or RaceEventKind.EntryIdentityChanged;
}
