using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace ApexHUD.Core.RaceControl.Contracts;

// Payloads of the event catalog (05 §4.2). Rules shared by every payload struct:
// - unmanaged (no references), so all payloads overlap in RaceEventPayload and an event has a fixed size (05 §7.1);
// - strings travel as an immutable attachment object created only on a new SessionInfo version (05 §7.1, 11 §3.1);
// - double fields use NaN for "unknown" (never 0, 04 §3 p.2). Build payloads with `new X { … }`, not `default`:
//   the parameterless constructors set the NaN / -1 sentinels;
// - JSON names of the journal are chosen by the codec (06 §4, STOR-01), not here.

/// <summary>Session type from SessionInfo <c>SessionType</c> (SDK-02).</summary>
public enum SessionKind : byte
{
    Unknown = 0,
    Practice = 1,
    Qualify = 2,
    Race = 3,
    Warmup = 4,
    Other = 5,
}

/// <summary>How the race ends (07 §8.1). 604800 s and 32767 laps mean "unlimited" in the SDK (03 §3.2, SDK-02).</summary>
public enum RaceEndRule : byte
{
    Unknown = 0,
    Laps = 1,
    Time = 2,
    /// <summary>Both limits set: whichever comes first.</summary>
    LapsOrTime = 3,
}

/// <summary>Why a race session ended (05 §4.2, <c>RaceSessionEnded</c>).</summary>
public enum SessionEndReason : byte
{
    Unknown = 0,
    Checkered = 1,
    SessionChanged = 2,
    Disconnected = 3,
    SourceChanged = 4,
}

/// <summary>Race phase derived from <c>SessionState</c> and <c>SessionFlags</c> (SDK-02, SDK-17).</summary>
public enum RacePhase : byte
{
    Unknown = 0,
    PreRace = 1,
    Green = 2,
    Caution = 3,
    Red = 4,
    White = 5,
    Checkered = 6,
    CoolDown = 7,
}

/// <summary>Source of a lap time in priority order (07 §2.3): a higher value replaces a lower one for the same lap (05 §6.2).</summary>
public enum LapTimeSource : byte
{
    Unknown = 0,
    /// <summary>τ(k) − τ(k−1) from interpolated crossings.</summary>
    CrossingDelta = 1,
    /// <summary><c>CarIdxLastLapTime &gt; 0</c> updated after the crossing.</summary>
    SdkLastLap = 2,
}

/// <summary>Lap flags (06 §5.1 <c>LapRecord</c>; clean-lap rule 07 §6.1).</summary>
[Flags]
public enum LapFlags : ushort
{
    None = 0,
    Clean = 1,
    PitIn = 2,
    PitOut = 4,
    Caution = 8,
    AfterGap = 16,
    Backfilled = 32,
    Tow = 64,
    OffWorld = 128,
    /// <summary>First lap of the race (never clean, 07 §6.1).</summary>
    FirstLap = 256,
}

/// <summary>
/// Kind of a pit visit (07 §4.1). Mapping from phase 2 <c>PitVisitKind</c>: Stop/ServiceStop → <see cref="Stop"/>,
/// DriveThrough → <see cref="DriveThrough"/>, TowOrReset → <see cref="TowOrReset"/>; <see cref="Garage"/> and
/// <see cref="Unknown"/> are new (01 P3-I04).
/// </summary>
public enum VisitKind : byte
{
    /// <summary>Exit fell into a data gap (&gt; MaxUpdateGapSeconds): kind unknown, neither fuel nor non-fuel (07 §13).</summary>
    Unknown = 0,
    Stop = 1,
    DriveThrough = 2,
    TowOrReset = 3,
    /// <summary>Visit ended by leaving the world on pit road; own car: IsInGarage.</summary>
    Garage = 4,
}

/// <summary>How a stall was detected (05 §4.2 <c>PitStallReached</c>, SDK-08).</summary>
public enum StallDetection : byte
{
    Unknown = 0,
    /// <summary>Own car: PlayerCarInPitStall / PitstopActive — a measurement.</summary>
    OwnStallMeasured = 1,
    /// <summary>Rival: InPitStall and lap fraction still for MinStopSeconds — an inference.</summary>
    StationaryInferred = 2,
}

/// <summary>How a driver change became known (05 §4.2 <c>DriverChanged</c>).</summary>
public enum DriverChangeMethod : byte
{
    Unknown = 0,
    /// <summary>New UserID in the same CarIdx in SessionInfo (SDK-10, delayed, LV-06).</summary>
    SessionInfo = 1,
    /// <summary>Pit Wall mark PW-07.</summary>
    Manual = 2,
}

/// <summary>
/// Reason of a history gap (05 §4.2 <c>TelemetryGapDetected</c>, 05 §5, §7, §9.4, 06 §8.2, 06 §14.3).
/// Every loss of events has a gap with bounds (05 §7.4).
/// </summary>
public enum GapReason : byte
{
    Unknown = 0,
    /// <summary>Channel ring full or RaceEventBuffer overflow inside a frame (05 §7.1, §7.5).</summary>
    ChannelOverflow = 1,
    /// <summary>Source freshness Fresh → Stale.</summary>
    SourceStale = 2,
    /// <summary>Source freshness → Lost.</summary>
    SourceLost = 3,
    /// <summary>Reconnect to the SDK (ConnectionId++).</summary>
    Reconnect = 4,
    /// <summary><c>gap</c> records of an .ahtel recording.</summary>
    RecordingGap = 5,
    /// <summary>Forward seek without running frames.</summary>
    SeekForward = 6,
    /// <summary>Source generation changed.</summary>
    SourceChanged = 7,
    /// <summary>Live timeline while iRacing replay is watched (05 §9.4).</summary>
    ReplayNotLive = 8,
    /// <summary>ApexHUD restarted; written first after recovery (06 §8.2 p.5).</summary>
    ProcessRestart = 9,
    /// <summary>Timeline started after the race start (05 §3.3).</summary>
    LateJoin = 10,
    /// <summary>Reader saw an ExtractorSeq jump without a marker (05 §7.1 last bullet).</summary>
    ExtractorSeqJump = 11,
    /// <summary>History thread restarted after an exception (05 §13).</summary>
    HistoryRestart = 12,
    /// <summary>Journal events skipped as unknown kind or newer schema (06 §14.3).</summary>
    SkippedUnknownEvents = 13,
}

/// <summary>Wheels (FL, FR, RL, RR). Same bit order as SDK <c>PitSvFlags</c> 0x01 LF, 0x02 RF, 0x04 LR, 0x08 RR (SDK-14).</summary>
[Flags]
public enum WheelSet : byte
{
    None = 0,
    FrontLeft = 1,
    FrontRight = 2,
    RearLeft = 4,
    RearRight = 8,
    All = FrontLeft | FrontRight | RearLeft | RearRight,
}

/// <summary>
/// Pit Wall marks PW-01…PW-10 (04 §6.1). The numeric value equals the PW number. Frozen.
/// </summary>
public enum ObservationKind : byte
{
    None = 0,
    /// <summary>PW-01: car was jacked up. Not "4 tyres" (04 §6.2).</summary>
    JackedUp = 1,
    /// <summary>PW-02: all four tyres changed.</summary>
    FourTyres = 2,
    /// <summary>PW-03: two tyres (left / right / front / rear preset).</summary>
    TwoTyres = 3,
    /// <summary>PW-04: individual wheels.</summary>
    Wheels = 4,
    /// <summary>PW-05: tyres not changed (confirmed) — the only way to record "not changed".</summary>
    TyresNotChanged = 5,
    /// <summary>PW-06: refuel seen, no litres.</summary>
    RefuelSeen = 6,
    /// <summary>PW-07: driver change seen.</summary>
    DriverChangeSeen = 7,
    /// <summary>PW-08: repair seen (quick or long).</summary>
    RepairSeen = 8,
    /// <summary>PW-09: partial observation — only what was seen is recorded, the rest is unknown.</summary>
    Partial = 9,
    /// <summary>PW-10: stop explicitly missed. Recorded only explicitly (04 §6.3).</summary>
    Missed = 10,
}

/// <summary>Set of <see cref="ObservationKind"/> values: bit <c>1 &lt;&lt; (int)kind</c>.</summary>
[Flags]
public enum ObservationKindSet : ushort
{
    None = 0,
    JackedUp = 0x0002,          // 1 << 1  (PW-01)
    FourTyres = 0x0004,         // 1 << 2  (PW-02)
    TwoTyres = 0x0008,          // 1 << 3  (PW-03)
    Wheels = 0x0010,            // 1 << 4  (PW-04)
    TyresNotChanged = 0x0020,   // 1 << 5  (PW-05)
    RefuelSeen = 0x0040,        // 1 << 6  (PW-06)
    DriverChangeSeen = 0x0080,  // 1 << 7  (PW-07)
    RepairSeen = 0x0100,        // 1 << 8  (PW-08)
    Partial = 0x0200,           // 1 << 9  (PW-09)
    Missed = 0x0400,            // 1 << 10 (PW-10)
}

/// <summary>Preset of PW-03 (10 §5.3: 1 Left / 2 Right / 3 Front / 4 Rear).</summary>
public enum TwoTyrePreset : byte
{
    None = 0,
    Left = 1,
    Right = 2,
    Front = 3,
    Rear = 4,
}

/// <summary>Repair kind of PW-08 (10 §5.3: 1 quick / 2 long); <see cref="Unspecified"/> after the one-action form.</summary>
public enum RepairKind : byte
{
    Unspecified = 0,
    Quick = 1,
    Long = 2,
}

/// <summary>
/// The marks of one manual observation (04 §6.1, 10 §5.3). Compatibility rules are invariants checked by
/// <see cref="IsConsistent"/>: tyre marks (PW-02, PW-03, PW-04, PW-05) exclude each other; PW-10 excludes all else;
/// PW-01 combines with tyre marks; the rest add up.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public readonly record struct ObservationMarks
{
    public ObservationKindSet Kinds { get; init; }
    /// <summary>PW-04 wheels; for PW-09 the wheels that were seen changed.</summary>
    public WheelSet Wheels { get; init; }
    public TwoTyrePreset TwoTyres { get; init; }
    public RepairKind Repair { get; init; }

    public bool Has(ObservationKind kind) => kind != ObservationKind.None && (Kinds & (ObservationKindSet)(1 << (int)kind)) != 0;

    /// <summary>Tyre marks that exclude each other (10 §5.3).</summary>
    public const ObservationKindSet ExclusiveTyreKinds = ObservationKindSet.FourTyres | ObservationKindSet.TwoTyres
        | ObservationKindSet.Wheels | ObservationKindSet.TyresNotChanged;

    /// <summary>True when the marks obey the compatibility rules of 10 §5.3 and carry the details their kinds need.</summary>
    public bool IsConsistent
    {
        get
        {
            const ObservationKindSet known = ObservationKindSet.JackedUp | ExclusiveTyreKinds | ObservationKindSet.RefuelSeen
                | ObservationKindSet.DriverChangeSeen | ObservationKindSet.RepairSeen | ObservationKindSet.Partial | ObservationKindSet.Missed;
            if ((Kinds & ~known) != 0) return false;
            if (Kinds == ObservationKindSet.None) return false;
            if (Has(ObservationKind.Missed) && Kinds != ObservationKindSet.Missed) return false;
            int tyreMarks = System.Numerics.BitOperations.PopCount((uint)(Kinds & ExclusiveTyreKinds));
            if (tyreMarks > 1) return false;
            if (Has(ObservationKind.TwoTyres) != (TwoTyres != TwoTyrePreset.None)) return false;
            if (Has(ObservationKind.Wheels) && Wheels == WheelSet.None) return false;
            if (!Has(ObservationKind.Wheels) && !Has(ObservationKind.Partial) && Wheels != WheelSet.None) return false;
            if (!Has(ObservationKind.RepairSeen) && Repair != RepairKind.Unspecified) return false;
            return true;
        }
    }

    /// <summary>
    /// Wheels reported as changed by the marks (04 §6.1): PW-02 → all, PW-03 → preset pair, PW-04 / PW-09 → <see cref="Wheels"/>.
    /// PW-01 alone changes nothing ("possibly changed", 04 §6.2).
    /// </summary>
    public WheelSet ChangedWheels
    {
        get
        {
            if (Has(ObservationKind.FourTyres)) return WheelSet.All;
            if (Has(ObservationKind.TwoTyres))
            {
                return TwoTyres switch
                {
                    TwoTyrePreset.Left => WheelSet.FrontLeft | WheelSet.RearLeft,
                    TwoTyrePreset.Right => WheelSet.FrontRight | WheelSet.RearRight,
                    TwoTyrePreset.Front => WheelSet.FrontLeft | WheelSet.FrontRight,
                    TwoTyrePreset.Rear => WheelSet.RearLeft | WheelSet.RearRight,
                    _ => WheelSet.None,
                };
            }
            if (Has(ObservationKind.Wheels) || Has(ObservationKind.Partial)) return Wheels;
            return WheelSet.None;
        }
    }
}

/// <summary>Which own-car service fields were available in this frame (fields BLOCKED until LV-02…LV-04, 03 §4).</summary>
[Flags]
public enum ServiceFields : ushort
{
    None = 0,
    RequestedFuel = 1,
    RequestedTyres = 2,
    TyreCounters = 4,
    RepairTimes = 8,
    FastRepair = 16,
    ServiceTime = 32,
}

/// <summary><c>RaceSessionStarted</c> (05 §4.2): type, track, laps/time, end rules. Names in <see cref="SessionDescriptor"/>.</summary>
[StructLayout(LayoutKind.Sequential)]
public readonly record struct SessionStartedPayload
{
    public SessionStartedPayload() { }
    public long SubSessionId { get; init; }
    /// <summary>Total session time, s; NaN when unlimited (604800) or unknown.</summary>
    public double TimeTotalSeconds { get; init; } = double.NaN;
    public double TrackLengthMeters { get; init; } = double.NaN;
    public int TrackId { get; init; }
    /// <summary>Total laps; −1 when unlimited (32767) or unknown.</summary>
    public int LapsTotal { get; init; } = -1;
    public SessionKind Session { get; init; }
    public RaceEndRule EndRule { get; init; }
    /// <summary>TeamRacing = 1 in SessionInfo.</summary>
    public bool IsTeamRace { get; init; }
}

/// <summary><c>RaceSessionEnded</c> (05 §4.2).</summary>
[StructLayout(LayoutKind.Sequential)]
public readonly record struct SessionEndedPayload
{
    public long SubSessionId { get; init; }
    public SessionEndReason Reason { get; init; }
}

/// <summary>
/// <c>EntryRegistered</c> (05 §4.2). The attachment is the <see cref="EntryIdentity"/> (required); ids are copied here
/// so the reducers need no string comparison.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public readonly record struct EntryRegisteredPayload
{
    public long TeamId { get; init; }
    public long UserId { get; init; }
    public int ClassId { get; init; }
    public int CarId { get; init; }
    public int SessionInfoVersion { get; init; }
    public EntryKeyKind KeyKind { get; init; }
    public bool IsAi { get; init; }
    public bool IsPaceCar { get; init; }
    public bool IsSpectator { get; init; }
}

/// <summary><c>EntryIdentityChanged</c> (05 §3.3): the slot now belongs to another entry. Attachment: the new <see cref="EntryIdentity"/>.</summary>
[StructLayout(LayoutKind.Sequential)]
public readonly record struct EntryIdentityChangedPayload
{
    public EntryIdentityChangedPayload() { }
    /// <summary>−1 until the history thread resolves it.</summary>
    public int OldEntryId { get; init; } = -1;
    public int NewEntryId { get; init; } = -1;
    public int SessionInfoVersion { get; init; }
}

/// <summary><c>DriverChanged</c> (05 §4.2). Attachment: the new <see cref="DriverIdentity"/>.</summary>
[StructLayout(LayoutKind.Sequential)]
public readonly record struct DriverChangedPayload
{
    public DriverChangedPayload() { }
    public long NewUserId { get; init; }
    /// <summary>DriverIds are assigned by the history thread; −1 until resolved.</summary>
    public int OldDriverId { get; init; } = -1;
    public int NewDriverId { get; init; } = -1;
    /// <summary>Visit the change is bound to; −1 when none (then the event is <see cref="EventQuality.Inferred"/>, LV-06).</summary>
    public int VisitNumber { get; init; } = -1;
    public int SessionInfoVersion { get; init; }
    public DriverChangeMethod Method { get; init; }
}

/// <summary><c>LapCompleted</c> (05 §4.2, 05 §5 "ожидающий круг", 07 §2.3).</summary>
[StructLayout(LayoutKind.Sequential)]
public readonly record struct LapCompletedPayload
{
    public LapCompletedPayload() { }
    /// <summary>τ(k): interpolated crossing time, s (RaceTimingTracker.TryTimeAt).</summary>
    public double CrossingTime { get; init; } = double.NaN;
    /// <summary>T(k), s; NaN when <see cref="Source"/> is Unknown.</summary>
    public double LapTime { get; init; } = double.NaN;
    /// <summary>Own car only; NaN otherwise.</summary>
    public double FuelUsedLiters { get; init; } = double.NaN;
    public int LapNumber { get; init; }
    /// <summary>Official position at the crossing (CarIdxPosition); 0 = unknown.</summary>
    public int Position { get; init; }
    public int ClassPosition { get; init; }
    /// <summary>Driver at the crossing; −1 until resolved by the history thread.</summary>
    public int DriverId { get; init; } = -1;
    public LapTimeSource Source { get; init; }
    public LapFlags Flags { get; init; }
}

/// <summary>
/// <c>PitEntered</c>, <c>PitStallReached</c>, <c>PitStallLeft</c>, <c>PitExited</c> (05 §4.2). The event time is
/// <see cref="RaceEventHeader.SessionTime"/>. Thresholds are PitStateTracker's (07 §4.1), never duplicated.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public readonly record struct PitTransitionPayload
{
    public PitTransitionPayload() { }
    public double LapDistPct { get; init; } = double.NaN;
    /// <summary><c>PitStallLeft</c>: stationary duration of this stall, s.</summary>
    public double StationarySeconds { get; init; } = double.NaN;
    /// <summary><c>PitExited</c>: R_sec — clean pass over [p_in − 1, p_out − 1] on the previous lap (07 §4.3).</summary>
    public double ReferencePassSeconds { get; init; } = double.NaN;
    public int VisitNumber { get; init; }
    public int Lap { get; init; }
    public StallDetection Stall { get; init; }
}

/// <summary>
/// <c>PitVisitCompleted</c> (05 §4.2, 06 §4 example, 07 §4.2–4.3): the visit summary. Lane loss LL = Λ − R_sec;
/// the net loss N needs pace and is computed by the strategy (PIT-03), not carried here.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public readonly record struct PitVisitCompletedPayload
{
    public PitVisitCompletedPayload() { }
    public double EntryTime { get; init; } = double.NaN;
    public double EntryLapPct { get; init; } = double.NaN;
    public double StallStart { get; init; } = double.NaN;
    public double StallEnd { get; init; } = double.NaN;
    public double ExitTime { get; init; } = double.NaN;
    public double ExitLapPct { get; init; } = double.NaN;
    /// <summary>Λ = t_exit − t_entry.</summary>
    public double LaneSeconds { get; init; } = double.NaN;
    /// <summary>S: sum of stationary intervals in the visit.</summary>
    public double StationarySeconds { get; init; } = double.NaN;
    /// <summary>R_sec (07 §4.3).</summary>
    public double ReferencePassSeconds { get; init; } = double.NaN;
    /// <summary>LL = Λ − R_sec; NaN when R_sec is unknown.</summary>
    public double LaneLossSeconds { get; init; } = double.NaN;
    public int VisitNumber { get; init; }
    public int EntryLap { get; init; }
    public int ExitLap { get; init; }
    public VisitKind Kind { get; init; }
    public StallDetection Stall { get; init; }
}

/// <summary><c>RefuelObserved</c> (05 §4.2): own car only, from FuelTracker's RefuelObservation (PIT-02).</summary>
[StructLayout(LayoutKind.Sequential)]
public readonly record struct RefuelObservedPayload
{
    public RefuelObservedPayload() { }
    public double StartTime { get; init; } = double.NaN;
    public double EndTime { get; init; } = double.NaN;
    public double Liters { get; init; } = double.NaN;
    public double RateLps { get; init; } = double.NaN;
    public int VisitNumber { get; init; }
}

/// <summary><c>OwnPitServiceObserved</c> (05 §4.2): own car only; fields BLOCKED until LV-02…LV-04 — check <see cref="Available"/>.</summary>
[StructLayout(LayoutKind.Sequential)]
public readonly record struct OwnPitServicePayload
{
    public OwnPitServicePayload() { }
    public double RequestedFuelLiters { get; init; } = double.NaN;
    /// <summary>Duration of PitstopActive = true (07 §4.2), s.</summary>
    public double ServiceSeconds { get; init; } = double.NaN;
    public double RepairSeconds { get; init; } = double.NaN;
    public double OptionalRepairSeconds { get; init; } = double.NaN;
    public int VisitNumber { get; init; }
    public int TireSetsUsed { get; init; } = -1;
    public int FastRepairsUsed { get; init; } = -1;
    public ServiceFields Available { get; init; }
    public WheelSet RequestedTyres { get; init; }
    /// <summary>Requested compound index; −1 unknown.</summary>
    public sbyte RequestedCompound { get; init; } = -1;
}

/// <summary><c>RaceFlagChanged</c> (05 §4.2). Flags are the SDK <c>SessionFlags</c> bits of this client (SDK-17).</summary>
[StructLayout(LayoutKind.Sequential)]
public readonly record struct RaceFlagChangedPayload
{
    public uint OldFlags { get; init; }
    public uint NewFlags { get; init; }
    public RacePhase OldPhase { get; init; }
    public RacePhase NewPhase { get; init; }
}

/// <summary><c>CarFlagChanged</c> (Advanced, after LV-09): <c>CarIdxSessionFlags</c> bits.</summary>
[StructLayout(LayoutKind.Sequential)]
public readonly record struct CarFlagChangedPayload
{
    public uint OldFlags { get; init; }
    public uint NewFlags { get; init; }
}

/// <summary>
/// <c>TelemetryGapDetected</c> (05 §4.2, §7.1, §7.5): from, to, reason, lost events. <see cref="Dropped"/> is the exact
/// number of lost events for <see cref="GapReason.ChannelOverflow"/>, 0 when events were not counted (time gaps).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public readonly record struct TelemetryGapPayload
{
    public TelemetryGapPayload() { }
    public double FromSessionTime { get; init; } = double.NaN;
    public double ToSessionTime { get; init; } = double.NaN;
    public ulong Dropped { get; init; }
    public long SourceGeneration { get; init; }
    public uint FromExtractorSeq { get; init; }
    public uint ToExtractorSeq { get; init; }
    public GapReason Reason { get; init; }
}

/// <summary><c>ResultsSnapshotObserved</c> (05 §4.2, §7.3): attachment <see cref="ResultsSnapshot"/> (required).</summary>
[StructLayout(LayoutKind.Sequential)]
public readonly record struct ResultsSnapshotPayload
{
    public int SessionInfoVersion { get; init; }
    public int RowCount { get; init; }
}

/// <summary><c>ManualObservationAdded</c> (05 §4.2, 05 §6.3). Attachment: the note (<see cref="string"/>) or null.</summary>
[StructLayout(LayoutKind.Sequential)]
public readonly record struct ObservationAddedPayload
{
    public Guid ObservationId { get; init; }
    /// <summary>Creation time, UTC ticks, supplied by the UI command (contracts never read the clock).</summary>
    public long CreatedUtcTicks { get; init; }
    public int VisitNumber { get; init; }
    public ObservationMarks Marks { get; init; }
}

/// <summary><c>ManualObservationCorrected</c>: new marks; attachment = new note or null. Undo of a correction is a correction with the old marks (05 §6.3).</summary>
[StructLayout(LayoutKind.Sequential)]
public readonly record struct ObservationCorrectedPayload
{
    public Guid ObservationId { get; init; }
    public ObservationMarks Marks { get; init; }
}

/// <summary><c>ManualObservationRetracted</c> / <c>ManualObservationReinstated</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
public readonly record struct ObservationRefPayload
{
    public Guid ObservationId { get; init; }
}

/// <summary><c>OwnEntryAssigned</c> (05 §3.2): entry in <see cref="RaceEventHeader.EntryId"/>.</summary>
[StructLayout(LayoutKind.Sequential)]
public readonly record struct OwnEntryAssignedPayload
{
    public OwnEntryAssignedPayload() { }
    public int PreviousEntryId { get; init; } = -1;
    public OwnEntrySource Source { get; init; }
}

/// <summary><c>WatchlistChanged</c>: entry in <see cref="RaceEventHeader.EntryId"/>.</summary>
[StructLayout(LayoutKind.Sequential)]
public readonly record struct WatchlistChangedPayload
{
    public bool Watched { get; init; }
}

/// <summary><c>StrategySnapshotRecorded</c> (Advanced): compact summary; the detailed attachment type is added by CORE-02.</summary>
[StructLayout(LayoutKind.Sequential)]
public readonly record struct StrategySnapshotRecordedPayload
{
    public ulong AssumptionsHash { get; init; }
    public int OwnLap { get; init; }
}

/// <summary>
/// Fixed-size union of all payloads (05 §7.1: "заголовок + объединение полезных нагрузок"). Every payload overlaps
/// at offset 0; <see cref="Size"/> bounds the largest one. Read only the payload of the event's kind — use
/// <see cref="RaceEvent.PayloadAs{T}"/> / <see cref="RaceEventDraft.PayloadAs{T}"/>, which check the kind.
/// </summary>
[StructLayout(LayoutKind.Explicit, Size = Size)]
public readonly struct RaceEventPayload
{
    /// <summary>Bytes reserved for a payload. A payload larger than this is a contract change (CORE task).</summary>
    public const int Size = 96;

    // The fields exist so the runtime sizes and aligns the union for every payload; access goes through Get/From.
#pragma warning disable CS0169, CS0649 // never read / never assigned by design: layout only
    [FieldOffset(0)] private readonly SessionStartedPayload _sessionStarted;
    [FieldOffset(0)] private readonly SessionEndedPayload _sessionEnded;
    [FieldOffset(0)] private readonly EntryRegisteredPayload _entryRegistered;
    [FieldOffset(0)] private readonly EntryIdentityChangedPayload _entryIdentityChanged;
    [FieldOffset(0)] private readonly DriverChangedPayload _driverChanged;
    [FieldOffset(0)] private readonly LapCompletedPayload _lapCompleted;
    [FieldOffset(0)] private readonly PitTransitionPayload _pitTransition;
    [FieldOffset(0)] private readonly PitVisitCompletedPayload _pitVisitCompleted;
    [FieldOffset(0)] private readonly RefuelObservedPayload _refuelObserved;
    [FieldOffset(0)] private readonly OwnPitServicePayload _ownPitService;
    [FieldOffset(0)] private readonly RaceFlagChangedPayload _raceFlagChanged;
    [FieldOffset(0)] private readonly CarFlagChangedPayload _carFlagChanged;
    [FieldOffset(0)] private readonly TelemetryGapPayload _telemetryGap;
    [FieldOffset(0)] private readonly ResultsSnapshotPayload _resultsSnapshot;
    [FieldOffset(0)] private readonly ObservationAddedPayload _observationAdded;
    [FieldOffset(0)] private readonly ObservationCorrectedPayload _observationCorrected;
    [FieldOffset(0)] private readonly ObservationRefPayload _observationRef;
    [FieldOffset(0)] private readonly OwnEntryAssignedPayload _ownEntryAssigned;
    [FieldOffset(0)] private readonly WatchlistChangedPayload _watchlistChanged;
    [FieldOffset(0)] private readonly StrategySnapshotRecordedPayload _strategySnapshotRecorded;
#pragma warning restore CS0169, CS0649

    /// <summary>Wraps a payload. No allocation. <typeparamref name="T"/> must be one of the catalog payloads (05 §4.2).</summary>
    public static RaceEventPayload From<T>(in T payload) where T : unmanaged
    {
        if (Unsafe.SizeOf<T>() > Size) throw new ArgumentException("payload larger than RaceEventPayload.Size", nameof(payload));
        RaceEventPayload union = default;
        Unsafe.As<RaceEventPayload, T>(ref union) = payload;
        return union;
    }

    /// <summary>Reads the bytes as <typeparamref name="T"/> without a kind check (callers check the kind).</summary>
    public T Get<T>() where T : unmanaged
    {
        if (Unsafe.SizeOf<T>() > Size) throw new InvalidOperationException("payload larger than RaceEventPayload.Size");
        return Unsafe.As<RaceEventPayload, T>(ref Unsafe.AsRef(in this));
    }
}

/// <summary>Attachment of <c>RaceSessionStarted</c>: names from SessionInfo (SDK-02, SDK-20, SDK-21).</summary>
public sealed record SessionDescriptor
{
    public string TrackName { get; init; } = "";
    public string TrackConfig { get; init; } = "";
    public string SessionTypeName { get; init; } = "";
    /// <summary><c>WeekendInfo.AltAssetTag</c> (service rule default, SDK-20).</summary>
    public string AltAssetTag { get; init; } = "";
    public string DcRuleSet { get; init; } = "";
}

/// <summary>One row of <c>ResultsPositions[]</c> (SDK-22). Unknown numbers are −1 / NaN.</summary>
public readonly record struct ResultsRow
{
    public ResultsRow() { }
    public int CarIdx { get; init; } = -1;
    /// <summary>−1 until the history thread resolves CarIdx to an entry.</summary>
    public int EntryId { get; init; } = -1;
    /// <summary>1-based overall position; 0 = unknown.</summary>
    public int Position { get; init; }
    /// <summary>Class position as read; the base (0 or 1) is normalised by the parser (SDK-06, LV-11).</summary>
    public int ClassPosition { get; init; }
    public int LapsComplete { get; init; } = -1;
    public double LastLapTime { get; init; } = double.NaN;
    public double FastestLapTime { get; init; } = double.NaN;
    public int ReasonOutId { get; init; } = -1;
}

/// <summary>Attachment of <c>ResultsSnapshotObserved</c>: immutable copy of <c>ResultsPositions[]</c>. Used for reconciliation only (05 §7.3).</summary>
public sealed record ResultsSnapshot(int SessionInfoVersion, ImmutableArray<ResultsRow> Rows);
