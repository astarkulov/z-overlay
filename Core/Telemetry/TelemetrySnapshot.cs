using System;
using System.Collections.Generic;

namespace ApexHUD.Core.Telemetry;

public enum CarProximityState
{
    Off = 0,
    Clear = 1,
    CarLeft = 2,
    CarRight = 3,
    CarLeftRight = 4,
    TwoCarsLeft = 5,
    TwoCarsRight = 6
}

public enum LapRelation
{
    SameLap = 0,
    LapAhead = 1,
    LapDown = -1
}

[Flags]
public enum SessionFlagMask : uint
{
    None = 0,
    Checkered = 0x00000001,
    White = 0x00000002,
    Green = 0x00000004,
    Yellow = 0x00000008,
    Red = 0x00000010,
    Blue = 0x00000020,
    Debris = 0x00000040,
    Crossed = 0x00000080,
    YellowWaving = 0x00000100,
    OneLapToGreen = 0x00000200,
    GreenHeld = 0x00000400,
    Caution = 0x00004000,
    CautionWaving = 0x00008000,
    Black = 0x00010000,
    Disqualify = 0x00020000,
    Repair = 0x00100000
}

/// <summary>One pass through a corner, measured with the player's own Speed channel (see CornerSpeedTracker).</summary>
public sealed class CornerSpeedRecord
{
    /// <summary>C1…Cn: corners found on the reference lap, numbered from the line (not official turn numbers).</summary>
    public string Label { get; set; } = "";
    /// <summary>Lowest speed of this pass, m/s (so far, while <see cref="IsLiveCorner"/>).</summary>
    public float PlayerMinMs { get; set; }
    /// <summary>False: off track, pit road, yellow, tow or not driven through completely — shown, never compared.</summary>
    public bool Comparable { get; set; }
    /// <summary>Lowest speed in this corner on the reference lap (fastest clean lap of the event), m/s.</summary>
    public float RefMinMs { get; set; }
    public bool HasRef { get; set; }
    public bool IsLiveCorner { get; set; }
}

public sealed class InputTelemetry
{
    public float Throttle { get; set; }           // 0..1
    public float Brake { get; set; }              // 0..1
    public float Clutch { get; set; }             // 0..1 (1 = fully pressed)
    public bool AbsActive { get; set; }
    public float SteeringAngleRad { get; set; }   // radians (+ left, - right in iRacing)
    public float SteeringMaxRad { get; set; } = 3.92f;
    public int Gear { get; set; }                 // -1 R, 0 N, 1..8
    public float SpeedMs { get; set; }            // m/s
    public float Rpm { get; set; }
    public float ShiftFirstRpm { get; set; } = 6400f;
    public float ShiftOptimalRpm { get; set; } = 7800f;
    public float ShiftBlinkRpm { get; set; } = 8250f;
    public float ShiftPct { get; set; }           // 0..1

    // Racelab-style in-car electronics & live lap delta
    public float BrakeBiasPct { get; set; }       // e.g. 54.2 (%)
    public int TractionControl { get; set; } = -1;// -1 if unavailable
    public int AbsSetting { get; set; } = -1;     // -1 if unavailable
    public float LapDeltaToBestSec { get; set; }  // negative = faster (green), positive = slower (red)
    public bool HasLapDelta { get; set; }

    // Racelab-style last 4 corners: your min speed vs session fastest min speed at that track sector
    public List<CornerSpeedRecord> RecentCorners { get; set; } = new();
}

public sealed class FuelTelemetry
{
    /// <summary>Race: fuel to the end of this race. Practice: statistics and a planner, never "fuel to add".</summary>
    public FuelMode Mode { get; set; }
    public float FuelLevelLiters { get; set; }
    /// <summary>Allowed tank (series restriction applied). 0 when unknown — check <see cref="HasTankCapacity"/>.</summary>
    public float FuelMaxLiters { get; set; }
    public bool HasTankCapacity { get; set; }
    /// <summary>Physical tank of the car (DriverCarFuelMaxLtr); above <see cref="FuelMaxLiters"/> when the series restricts it. 0 = unknown.</summary>
    public float PhysicalTankLiters { get; set; }
    public float FuelPct { get; set; }
    /// <summary>Burn of the last clean lap.</summary>
    public float LastLapBurn { get; set; }
    /// <summary>Mean of the recent clean laps (outliers removed, a new stable level adopted after three laps).</summary>
    public float AvgLapBurn { get; set; }
    public float MinLapBurn { get; set; }
    /// <summary>Conservative burn: the highest recent clean lap that is not an outlier.</summary>
    public float MaxLapBurn { get; set; }
    /// <summary>The lap in progress projected to a full lap with the fuel profile of the last clean lap (0 = not yet).</summary>
    public float CurrentLapBurn { get; set; }
    /// <summary>Burn per lap actually used for the prediction (depends on calc mode / confidence).</summary>
    public float BurnUsed { get; set; }
    /// <summary>Clean laps stored (this event).</summary>
    public int CleanLaps { get; set; }
    /// <summary>Clean laps behind the statistics (recent window, outliers removed).</summary>
    public int StatsLaps { get; set; }
    /// <summary>Every lap behind the statistics was driven in an earlier session of this event (e.g. practice).</summary>
    public bool BurnFromEarlierSession { get; set; }
    public FuelConfidence Confidence { get; set; }
    public float EstLapsOnFuel { get; set; }
    /// <summary>Driving time the fuel lasts at the own pace, minutes (0 = no pace yet).</summary>
    public float MinutesOnFuel { get; set; }
    /// <summary>How the laps still to drive were determined.</summary>
    public RaceEndBasis RaceEndBasis { get; set; }
    /// <summary>Expected laps still to drive, the rest of the current lap included.</summary>
    public float RaceLapsRemaining { get; set; }
    /// <summary>Range of laps still to drive given the pace uncertainty of the player and the leader.</summary>
    public float RaceLapsRemainingMin { get; set; }
    public float RaceLapsRemainingMax { get; set; }
    /// <summary>True when the laps to drive are a prediction (timed race, or a range wider than zero).</summary>
    public bool RaceLapsRemainingIsEstimate { get; set; }
    public bool IsTimedRace { get; set; }
    /// <summary>Fuel needed to the expected finish with <see cref="BurnUsed"/>.</summary>
    public float FuelToFinishLiters { get; set; }
    /// <summary>Recommended: conservative end of the lap range + safety margin, with <see cref="BurnUsed"/>.</summary>
    public float FuelToAddLiters { get; set; }
    /// <summary>Least that works if everything goes as expected: expected laps, average burn, no margin.</summary>
    public float FuelToAddMinLiters { get; set; }
    /// <summary>Safe: conservative end of the lap range + margin, with the conservative burn.</summary>
    public float FuelToAddSafeLiters { get; set; }
    /// <summary>Fuel beyond the recommended amount (conservative end + margin): + can be left out, − = −<see cref="FuelToAddLiters"/>.</summary>
    public float FuelSurplusLiters { get; set; }
    /// <summary>Expected fuel left at the expected finish with <see cref="BurnUsed"/> (− = runs dry before it).</summary>
    public float FuelAtFinishLiters { get; set; }
    /// <summary>Laps' worth of fuel to the expected finish (rest of this lap weighted by the fuel profile).</summary>
    public float FinishFuelLaps { get; set; }
    /// <summary>Laps' worth of fuel to the conservative finish + safety margin: add = this × burn − fuel.</summary>
    public float FinishFuelLapsRec { get; set; }
    /// <summary>Refuel flow used for the fill time, L/s (0 = unknown: no fill time is shown).</summary>
    public float RefuelRateLps { get; set; }
    public RefuelRateSource RefuelRateSource { get; set; }
    /// <summary>Time to put the recommended fuel in (fuel only; 0 = unknown rate or nothing to add).</summary>
    public float EstRefuelSeconds { get; set; }

    /// <summary>Practice planner: the event has a race session after this one.</summary>
    public bool HasRacePlan { get; set; }
    /// <summary>Race definition: laps (0 = timed) and minutes (0 = lap-limited).</summary>
    public int PlanRaceLaps { get; set; }
    public float PlanRaceMinutes { get; set; }
    /// <summary>Laps that race will take, pace lap included at the upper end.</summary>
    public float PlanLapsMin { get; set; }
    public float PlanLapsMax { get; set; }
    /// <summary>Fuel for the upper end + safety margin with <see cref="BurnUsed"/> (0 = no burn yet).</summary>
    public float PlanFuelLiters { get; set; }
    /// <summary>Stops that race needs starting with a full allowed tank (−1 = tank unknown).</summary>
    public int PlanStops { get; set; }
    /// <summary>Stops still needed (−1 = unknown because the tank capacity is unknown).</summary>
    public int PitStopsRemaining { get; set; }
    public float TargetBurnPerLap { get; set; }
    /// <summary>How much less per lap must be burned to finish without stopping (0 = no saving needed).</summary>
    public float SaveNeededPerLap { get; set; }
    public bool IsLowFuel { get; set; }
    public bool IsPitWindowOpen { get; set; }
    public bool PitRequired { get; set; }
    /// <summary>At least one clean lap measured (confidence Low or Good).</summary>
    public bool HasReliableBurn { get; set; }
    /// <summary>Any burn figure available (including a partial-lap estimate).</summary>
    public bool HasBurnEstimate { get; set; }
}

public sealed class RelativeEntry
{
    public int CarIdx { get; set; }
    public int ClassPosition { get; set; }
    public string CarNumber { get; set; } = "";
    public CarBrand Brand { get; set; } = CarBrand.Unknown;
    public string DriverName { get; set; } = "";
    public string ClassColorHex { get; set; } = "#F5A623";
    public string LicenseText { get; set; } = "";
    public string LicenseColorHex { get; set; } = "#6B7280";
    public int IRating { get; set; }
    public int ProjectedIRDelta { get; set; }     // race only, same estimate as Standings
    public bool HasIRDelta { get; set; }
    /// <summary>
    /// Predicted interval, + ahead / − behind: seconds the trailing car (the focus car for a car ahead, the other car
    /// for a car behind) needs to reach the point where the leading car is now — what a timing loop there will
    /// measure. A prediction (see <see cref="Engines.RelativeGapModel"/>), never a measurement.
    /// </summary>
    public float GapSeconds { get; set; }
    public Engines.RelativeGapSource GapSource { get; set; }
    /// <summary>Show as rough: the trailing car is stopped, slow or on pit road, or only distance × reference lap is known.</summary>
    public bool GapRough { get; set; }
    /// <summary>Physical position relative to the focus car: wrapped lap fraction, + ahead on track. Rows follow this order.</summary>
    public float TrackOffsetPct { get; set; }
    public float LastLapSeconds { get; set; }
    public float PaceDeltaVsPlayerSec { get; set; } // + slower than you, - faster than you
    public bool HasPaceDelta { get; set; }
    public bool IsPlayer { get; set; }
    public bool IsOnPitRoad { get; set; }
    public bool IsOutLap { get; set; }
    public bool IsOffTrack { get; set; }
    public Engines.PitPhase PitPhase { get; set; }
    public LapRelation LapRelation { get; set; }
}

public sealed class StandingsEntry
{
    public int CarIdx { get; set; }
    /// <summary>Displayed class position: live order by distance during a race, otherwise iRacing's order.</summary>
    public int ClassPosition { get; set; }
    /// <summary>iRacing's own class position (CarIdxClassPosition / results; updated at timing lines). 0 = unknown.</summary>
    public int OfficialClassPosition { get; set; }
    /// <summary>True while <see cref="ClassPosition"/> is ApexHUD's live distance order rather than iRacing's position.</summary>
    public bool PositionIsLive { get; set; }
    public int OverallPosition { get; set; }
    public int PosDelta { get; set; }             // + gained positions, - lost positions
    public string CarNumber { get; set; } = "";
    public CarBrand Brand { get; set; } = CarBrand.Unknown;
    public string DriverName { get; set; } = "";
    public int ClassId { get; set; }
    public string ClassName { get; set; } = "GT3";
    public string ClassColorHex { get; set; } = "#F5A623";
    public string LicenseText { get; set; } = "";
    public string LicenseColorHex { get; set; } = "#6B7280";
    public int IRating { get; set; }
    public int ProjectedIRDelta { get; set; }
    public bool HasIRDelta { get; set; }
    /// <summary>Race: seconds since the class leader was where this car is now. Other sessions: best-lap difference.</summary>
    public float GapToLeaderSeconds { get; set; }
    /// <summary>Race: seconds since the car ahead in class was where this car is now. Other sessions: best-lap difference.</summary>
    public float IntervalSeconds { get; set; }
    public Engines.TimingQuality GapQuality { get; set; }
    public Engines.TimingQuality IntervalQuality { get; set; }
    /// <summary>False before timing exists (pre-start, no lap yet): show "--", not "+0.0".</summary>
    public bool HasGap { get; set; }
    public int LapsCompleted { get; set; }
    /// <summary>Whole laps behind the class leader (by distance).</summary>
    public int LapsDown { get; set; }
    /// <summary>Whole laps behind the car ahead in class (by distance).</summary>
    public int IntervalLaps { get; set; }
    public float LastLapSeconds { get; set; }
    public float BestLapSeconds { get; set; }
    public bool IsClassBestLap { get; set; }
    public string TireCode { get; set; } = "D";   // D=Dry, W=Wet, S=Soft, M=Med, H=Hard
    public string TireColorHex { get; set; } = "#94A3B8";
    /// <summary>Laps since the current stint started (pit exit; session start if the car has not pitted).</summary>
    public int StintLaps { get; set; }
    public bool IsPlayer { get; set; }
    public bool IsOnPitRoad { get; set; }
    /// <summary>Stops in the box seen this session (visits driven in from the track; pit starts are not counted).</summary>
    public int PitStops { get; set; }
    public int DriveThroughs { get; set; }
    /// <summary>Returns to the box without driving there (tow, reset, leave-and-rejoin).</summary>
    public int TowsOrResets { get; set; }
    public Engines.PitPhase PitPhase { get; set; }
    public Engines.PitVisitKind LastPitVisit { get; set; }
    /// <summary>Seconds stood in the box at the last counted stop (0 = none).</summary>
    public float LastStopSeconds { get; set; }
}

public sealed class StandingsClassGroup
{
    public int ClassId { get; set; }
    public string ClassName { get; set; } = "";
    public string ClassColorHex { get; set; } = "#F5A623";
    public int Sof { get; set; }
    /// <summary>Some drivers in the class have no known iRating: <see cref="Sof"/> covers only the known ones.</summary>
    public bool SofIsPartial { get; set; }
    /// <summary>Why projected iRating changes are not shown for this class (null = they are).</summary>
    public string? IRatingNote { get; set; }
    public int TotalDrivers { get; set; }
    public List<StandingsEntry> Drivers { get; set; } = new();
}

/// <summary>Side of a car next to the player. The SDK has no lateral positions: Unknown unless the spotter's count
/// leaves exactly one possibility.</summary>
public enum RadarSide { Unknown = 0, Left = 1, Right = 2 }

/// <summary>Estimated (not spotter-called) closing situations.</summary>
public enum RadarApproachKind { None = 0, FastCarBehind = 1, SlowCarAhead = 2 }

/// <summary>A car near the player. Distance is along the track (lap distance), not a 2D position.</summary>
public sealed class RadarCar
{
    public int CarIdx { get; set; }
    /// <summary>Along-track distance in metres: + ahead, − behind.</summary>
    public float DistanceMeters { get; set; }
    public RadarSide Side { get; set; }
    /// <summary>Estimate: how fast the along-track gap shrinks, m/s (+ closing). Valid when <see cref="SpeedKnown"/>.</summary>
    public float ClosingMps { get; set; }
    public bool SpeedKnown { get; set; }
    /// <summary>Estimate: seconds until the gap closes at the current closing speed (∞ = not closing / unknown).</summary>
    public float TimeToContactSec { get; set; } = float.PositiveInfinity;
    public bool OffTrack { get; set; }
    /// <summary>Moving slower than walking pace along the track (estimate).</summary>
    public bool Stopped { get; set; }
    /// <summary>Estimate: the car's own along-track speed, m/s. Valid when <see cref="SpeedKnown"/>.</summary>
    public float SpeedMps { get; set; }
    /// <summary>Estimate: stopped, or below half of the speed cars typically do at that point of the track.</summary>
    public bool SlowForPosition { get; set; }
    /// <summary>Parked in its pit stall (beside the pit lane, not in it): never a hazard.</summary>
    public bool InPitStall { get; set; }
    public string ColorHex { get; set; } = "#F5A623";
}

public sealed class RadarTelemetry
{
    public const float RearAlertMeters = 14f;
    public const float AheadAlertMeters = 10f;

    /// <summary>iRacing's spotter (CarLeftRight) — measured by the sim, the only lateral information there is.</summary>
    public CarProximityState Proximity { get; set; } = CarProximityState.Clear;
    /// <summary>Nearest car on the track in the same lane, along-track metres (999 = none).</summary>
    public float NearestAheadMeters { get; set; } = 999f;
    public float NearestBehindMeters { get; set; } = 999f;
    /// <summary>Cars within <see cref="Engines.RadarEngine.ListMeters"/>, nearest first.</summary>
    public List<RadarCar> Cars { get; set; } = new();
    /// <summary>Estimate: the most urgent car closing in (shown as an estimate, never as a spotter call).</summary>
    public RadarApproachKind Approach { get; set; }
    public float ApproachSeconds { get; set; }
    public float ApproachMeters { get; set; }
    public int ApproachCarIdx { get; set; } = -1;

    public bool HasActiveThreat =>
        Proximity is not (CarProximityState.Off or CarProximityState.Clear)
        || NearestBehindMeters < RearAlertMeters || NearestAheadMeters < AheadAlertMeters
        || Approach != RadarApproachKind.None;
}

public sealed class SessionHeaderTelemetry
{
    public string TrackName { get; set; } = "Disconnected";
    public string SessionType { get; set; } = "WAIT";
    public bool IsRaceSession { get; set; } = true;
    public bool IsQualifySession { get; set; }
    /// <summary>irsdk_SessionState: 0 invalid, 1 get in car, 2 warmup, 3 parade laps, 4 racing, 5 checkered, 6 cool down.</summary>
    public int SessionState { get; set; }
    public bool IsSessionFinished => SessionState >= 5;
    public int CurrentLap { get; set; }
    public int TotalLaps { get; set; }
    public double TimeRemainingSeconds { get; set; }
    /// <summary>False when iRacing reports an unlimited session clock (lap-limited race, practice without timer).</summary>
    public bool HasTimeLimit { get; set; } = true;
    public int Incidents { get; set; }
    /// <summary>0 = unlimited / unknown.</summary>
    public int IncidentLimit { get; set; }
    public int OverallSof { get; set; }
    /// <summary>Some drivers have no known iRating: <see cref="OverallSof"/> covers only the known ones.</summary>
    public bool OverallSofIsPartial { get; set; }
    /// <summary>iRacing counts this event (WeekendInfo Official = 1).</summary>
    public bool IsOfficial { get; set; }
    /// <summary>NaN when not available.</summary>
    public float TrackTempC { get; set; } = float.NaN;
    /// <summary>NaN when not available.</summary>
    public float AirTempC { get; set; } = float.NaN;
    public bool IsWetTrack { get; set; }
    /// <summary>The player's car: SessionInfo DriverInfo CarPath (model id, e.g. "porsche992rgt3") and CarScreenName.
    /// Empty while spectating without a car or before SessionInfo arrives.</summary>
    public string PlayerCarPath { get; set; } = "";
    public string PlayerCarName { get; set; } = "";
    public SessionFlagMask Flags { get; set; }
}

/// <summary>Where the app is in its lifecycle with respect to the sim. Exactly one state at a time.</summary>
public enum ConnectionState
{
    /// <summary>iRacing shared memory not found.</summary>
    Disconnected = 0,
    /// <summary>Shared memory open, waiting for the first fresh frame.</summary>
    WaitingForTelemetry,
    /// <summary>Not published by the current pipeline: frames that stop arriving are shown as stale data
    /// (<see cref="DataFreshness.Stale"/>) and a producer that is gone as <see cref="Disconnected"/>. Kept so the
    /// state still has its labels and the tests can assert that the old stall-and-reconnect behaviour stays gone.</summary>
    Reconnecting,
    /// <summary>In a session but not in the car (menus, loading, out of car).</summary>
    InSession,
    InGarage,
    InPits,
    OnTrack,
    /// <summary>Spectator / watching another car through the camera.</summary>
    Spectating,
    Replay,
    /// <summary>A frame could not be processed (logged). The previous good data is not shown.</summary>
    ProcessingError
}

public sealed class PipelineDiagnostics
{
    public double BuildMicrosAvg { get; set; }
    public double BuildMicrosMax { get; set; }
    public long FramesProcessed { get; set; }
    public long FramesSkippedDuplicate { get; set; }
    public int Reconnects { get; set; }
    public int ProcessingErrors { get; set; }
    public double SourceFps { get; set; }

    // Source / SDK health (live reader counters, copied by the service)
    public long TornFrames { get; set; }
    public long LayoutReloads { get; set; }
    public long TickResets { get; set; }
    public long HeaderRejects { get; set; }
    public long WaitFailures { get; set; }
    public long DroppedVars { get; set; }
    /// <summary>Times live data went stale (no new tick for the stale threshold).</summary>
    public long StaleEpisodes { get; set; }
    public string SourceStatus { get; set; } = "";

    // SessionInfo YAML: observed = latest SessionInfoUpdate seen, parsed = last version parsed OK, active = in use
    public int YamlObservedVersion { get; set; } = -1;
    public int YamlParsedVersion { get; set; } = -1;
    public int YamlActiveVersion { get; set; } = -1;
    public long YamlTornReads { get; set; }
    public long YamlParseFailures { get; set; }
    /// <summary>SessionInfo moved a CarIdx to a different entry (driver or team): that car's state was reset.</summary>
    public long CarIdxReassignments { get; set; }
    public string YamlLastError { get; set; } = "";

    public string RecorderStatus { get; set; } = "";
    /// <summary>Frames the source delivered to the pipeline (all sources).</summary>
    public long FramesReceived { get; set; }
    /// <summary>Live: frames iRacing published (new ticks read).</summary>
    public long SdkFramesRead { get; set; }
    /// <summary>Live: tickRate from the validated irsdk header (iRacing's publish rate, normally 60); 0 = not connected.</summary>
    public int SdkTickRate { get; set; }
    /// <summary>Live: tick numbers skipped between two frames read (the loop was late, or iRacing advanced several ticks at once).</summary>
    public long MissedTicks { get; set; }
    /// <summary>Source generation: increments on every source switch.</summary>
    public long Generation { get; set; }

    /// <summary>Snapshots carry a copy: the worker keeps mutating its own instance.</summary>
    public PipelineDiagnostics Clone() => (PipelineDiagnostics)MemberwiseClone();
}

/// <summary>How current the data in a snapshot is (independent of connection, session and source).</summary>
public enum DataFreshness
{
    /// <summary>Built from a frame that just arrived.</summary>
    Fresh = 0,
    /// <summary>
    /// The producer is alive but no new frame arrived within the stale threshold (pause, loading, hitch).
    /// Values are the last known ones; live-only widgets (radar, inputs) must not present them as current.
    /// </summary>
    Stale = 1,
    /// <summary>No data source (disconnected / gone).</summary>
    Lost = 2
}

public sealed class TelemetrySnapshot
{
    public bool IsConnected { get; set; }
    public DataFreshness Freshness { get; set; } = DataFreshness.Fresh;
    /// <summary>Seconds since the frame this snapshot was built from arrived (0 for fresh snapshots).</summary>
    public double DataAgeSeconds { get; set; }
    /// <summary>Source generation that produced this snapshot; the UI drops snapshots of an older generation.</summary>
    public long Generation { get; set; }
    /// <summary>True for every non-live source (classic demo, simulation, playback).</summary>
    public bool IsDemo { get; set; }
    public Sdk.DataSourceKind Source { get; set; } = Sdk.DataSourceKind.Live;
    /// <summary>Short label of the source (scenario or file name) for the mode indicator.</summary>
    public string SourceLabel { get; set; } = "";
    public ConnectionState State { get; set; } = ConnectionState.Disconnected;
    public bool IsOnTrack { get; set; }
    public bool IsDriving { get; set; }
    /// <summary>Car the relative is centred on: the player while driving, otherwise the camera car.</summary>
    public int FocusCarIdx { get; set; } = -1;
    public int PlayerCarIdx { get; set; } = -1;
    public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;
    /// <summary>irsdk SessionTime of the frame (sim seconds: stops while the sim is paused, runs faster in a fast
    /// playback). NaN for sources without one (the showcase demo).</summary>
    public double SessionTimeSeconds { get; set; } = double.NaN;
    public PipelineDiagnostics? Diagnostics { get; set; }
    /// <summary>
    /// A paused or finished FILE PLAYBACK re-publishing its last frame: nothing new happened, so widgets keep what
    /// they show (and add nothing to their own history); only status displays update.
    /// </summary>
    public bool IsHeld { get; set; }
    /// <summary>State of a FILE PLAYBACK source (null for other sources).</summary>
    public Replay.PlaybackStatus? Playback { get; set; }
    /// <summary>State of the live recording (null when not recording).</summary>
    public Replay.RecordingStatus? Recording { get; set; }

    public SessionHeaderTelemetry Session { get; set; } = new();
    public InputTelemetry Inputs { get; set; } = new();
    /// <summary>Force-feedback clipping of the player's car: last complete lap and the lap in progress.</summary>
    public FfbClipTelemetry FfbClip { get; set; } = new();
    public FuelTelemetry Fuel { get; set; } = new();
    public List<RelativeEntry> Relative { get; set; } = new();
    public List<StandingsClassGroup> Standings { get; set; } = new();
    public RadarTelemetry Radar { get; set; } = new();
    /// <summary>Outline learned from the player's own clean laps on this track (null = none yet). Immutable.</summary>
    public TrackMap.TrackMapData? TrackMap { get; set; }
    /// <summary>Why there is no map ("" once one exists), shown in its place.</summary>
    public string TrackMapStatus { get; set; } = "";
    /// <summary>Cars in the world, placed on the map by lap fraction.</summary>
    public List<TrackMap.TrackMapCar> TrackMapCars { get; set; } = new();

    /// <summary>Shallow copy (nested DTOs are never mutated after publication).</summary>
    public TelemetrySnapshot ShallowCopy() => (TelemetrySnapshot)MemberwiseClone();
}
