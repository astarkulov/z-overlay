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

public sealed class CornerSpeedRecord
{
    public string Label { get; set; } = "";
    public float PlayerMinMs { get; set; }
    public float PlayerBestMinMs { get; set; }
    public float SessionFastestMinMs { get; set; }
    public bool HasBestRef { get; set; }
    public bool HasFastestRef { get; set; }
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
    public float FuelLevelLiters { get; set; }
    /// <summary>Usable tank (series restriction applied). 0 when unknown — check <see cref="HasTankCapacity"/>.</summary>
    public float FuelMaxLiters { get; set; }
    public bool HasTankCapacity { get; set; }
    public float FuelPct { get; set; }
    public float LastLapBurn { get; set; }
    public float AvgLapBurn { get; set; }
    public float MinLapBurn { get; set; }
    public float MaxLapBurn { get; set; }
    /// <summary>Burn per lap actually used for the prediction (depends on calc mode / confidence).</summary>
    public float BurnUsed { get; set; }
    public int CleanLaps { get; set; }
    public FuelConfidence Confidence { get; set; }
    public float EstLapsOnFuel { get; set; }
    public float RaceLapsRemaining { get; set; }
    /// <summary>True for timed races (laps remaining is derived from pace, not counted).</summary>
    public bool RaceLapsRemainingIsEstimate { get; set; }
    public bool IsTimedRace { get; set; }
    public float FuelToAddLiters { get; set; }
    public float FuelToAddMinLiters { get; set; }
    public float FuelToAddSafeLiters { get; set; }
    public float FuelSurplusLiters { get; set; }  // + surplus to end, - deficit
    public float FuelAtFinishLiters { get; set; }
    public float EstRefuelSeconds { get; set; }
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
    public float GapSeconds { get; set; }         // + ahead, - behind
    /// <summary>False when the gap is a position-only fallback (EstTime unavailable).</summary>
    public bool GapFromEstTime { get; set; } = true;
    public float LastLapSeconds { get; set; }
    public float PaceDeltaVsPlayerSec { get; set; } // + slower than you, - faster than you
    public bool HasPaceDelta { get; set; }
    public bool IsPlayer { get; set; }
    public bool IsOnPitRoad { get; set; }
    public bool IsOutLap { get; set; }
    public bool IsOffTrack { get; set; }
    public LapRelation LapRelation { get; set; }
}

public sealed class StandingsEntry
{
    public int CarIdx { get; set; }
    public int ClassPosition { get; set; }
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
    public float GapToLeaderSeconds { get; set; }
    public float IntervalSeconds { get; set; }    // gap to car directly ahead in class
    /// <summary>False before timing exists (pre-start, no lap yet): show "--", not "+0.0".</summary>
    public bool HasGap { get; set; }
    public int LapsCompleted { get; set; }
    public int LapsDown { get; set; }
    public float LastLapSeconds { get; set; }
    public float BestLapSeconds { get; set; }
    public bool IsClassBestLap { get; set; }
    public string TireCode { get; set; } = "D";   // D=Dry, W=Wet, S=Soft, M=Med, H=Hard
    public string TireColorHex { get; set; } = "#94A3B8";
    public int StintLaps { get; set; }
    public bool IsPlayer { get; set; }
    public bool IsOnPitRoad { get; set; }
    public int PitStops { get; set; }
}

public sealed class StandingsClassGroup
{
    public int ClassId { get; set; }
    public string ClassName { get; set; } = "";
    public string ClassColorHex { get; set; } = "#F5A623";
    public int Sof { get; set; }
    public int TotalDrivers { get; set; }
    public List<StandingsEntry> Drivers { get; set; } = new();
}

public sealed class RadarBlip
{
    public float OffsetX { get; set; }   // meters, - left, + right
    public float OffsetY { get; set; }   // meters, + ahead, - behind
    public string ColorHex { get; set; } = "#F5A623";
}

public sealed class RadarTelemetry
{
    public CarProximityState Proximity { get; set; } = CarProximityState.Clear;
    public float NearestAheadMeters { get; set; } = 999f;
    public float NearestBehindMeters { get; set; } = 999f;
    public List<RadarBlip> Blips { get; set; } = new();
    public bool HasActiveThreat =>
        Proximity is not (CarProximityState.Off or CarProximityState.Clear) || Blips.Count > 0;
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
    /// <summary>NaN when not available.</summary>
    public float TrackTempC { get; set; } = float.NaN;
    /// <summary>NaN when not available.</summary>
    public float AirTempC { get; set; } = float.NaN;
    public bool IsWetTrack { get; set; }
    public SessionFlagMask Flags { get; set; }
}

/// <summary>Where the app is in its lifecycle with respect to the sim. Exactly one state at a time.</summary>
public enum ConnectionState
{
    /// <summary>iRacing shared memory not found.</summary>
    Disconnected = 0,
    /// <summary>Shared memory open, waiting for the first fresh frame.</summary>
    WaitingForTelemetry,
    /// <summary>Frames stopped arriving (sim crashed / hung). Reconnecting; no stale data is shown.</summary>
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
}

public sealed class TelemetrySnapshot
{
    public bool IsConnected { get; set; }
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
    public PipelineDiagnostics? Diagnostics { get; set; }

    public SessionHeaderTelemetry Session { get; set; } = new();
    public InputTelemetry Inputs { get; set; } = new();
    public FuelTelemetry Fuel { get; set; } = new();
    public List<RelativeEntry> Relative { get; set; } = new();
    public List<StandingsClassGroup> Standings { get; set; } = new();
    public RadarTelemetry Radar { get; set; } = new();
}
