using System.Collections.Immutable;
using ApexHUD.Core.Telemetry;

namespace ApexHUD.Core.RaceControl.Contracts;

/// <summary>
/// Live pit phase of a car for the status column and the pit-lane monitor (LT-28, 10 §4.1, 10 §5.5): pit road is split
/// into before the stall (ПИТ) and after it (ВЫЕЗД).
/// </summary>
public enum LivePitPhase : byte
{
    Unknown = 0,
    OnTrack = 1,
    /// <summary>On pit road before the stall.</summary>
    PitLane = 2,
    /// <summary>Stationary in the box.</summary>
    InStall = 3,
    /// <summary>On pit road after the stall.</summary>
    PitExit = 4,
    Garage = 5,
    NotInWorld = 6,
}

/// <summary>
/// One car in a <see cref="LiveRaceSample"/> (05 §5): progress, pit road, surface, laps, positions, gaps, freshness.
/// Unmanaged and compact (64 × this ≤ B-02's 8 KB per heavy tick). Unknown doubles are NaN, unknown ints −1.
/// </summary>
public readonly record struct LiveCarSample
{
    public LiveCarSample() { }

    /// <summary>CarIdx lap fraction 0…1 (SDK-03); NaN out of the world.</summary>
    public double LapDistPct { get; init; } = double.NaN;
    /// <summary>P_i = laps completed + fraction, with the guards of 07 §2.1 (SnapshotBuilder.GetRaceProgress).</summary>
    public double Progress { get; init; } = double.NaN;
    /// <summary>Seconds in the current <see cref="PitPhase"/> (LT-28 "ПИТ 0:06").</summary>
    public double PitPhaseSeconds { get; init; } = double.NaN;
    /// <summary>CarIdxLastLapTime, s (SDK-04, Measured).</summary>
    public double LastLapTime { get; init; } = double.NaN;
    /// <summary>CarIdxBestLapTime, s (SDK-04, Measured).</summary>
    public double BestLapTime { get; init; } = double.NaN;
    /// <summary>Gap to the class leader at the same track point (07 §3.1), s.</summary>
    public double GapToClassLeader { get; init; } = double.NaN;
    /// <summary>Interval to the car ahead in class (07 §3.1), s.</summary>
    public double IntervalAhead { get; init; } = double.NaN;
    public int CarIdx { get; init; } = -1;
    public int LapCompleted { get; init; } = -1;
    /// <summary>Visit number of the open visit, −1 when none.</summary>
    public int VisitNumber { get; init; } = -1;
    /// <summary>CarIdxPosition (official, at the last crossing), 0 = unknown (SDK-06).</summary>
    public int OfficialPosition { get; init; }
    public int OfficialClassPosition { get; init; }
    /// <summary>Position on track by progress (07 §2.2), 0 = unknown.</summary>
    public int TrackPosition { get; init; }
    public int TrackClassPosition { get; init; }
    public int ClassId { get; init; } = -1;
    /// <summary>floor(P_leader − P) when ≥ 1 (07 §3.2: "+n кр."), 0 otherwise, −1 unknown.</summary>
    public int LapsBehindClassLeader { get; init; } = -1;
    /// <summary>CarIdxTireCompound when the SDK gives it (SDK-15), −1 otherwise.</summary>
    public int TireCompound { get; init; } = -1;
    /// <summary>CarIdxFastRepairsUsed (SDK-16), −1 when not given.</summary>
    public int FastRepairsUsed { get; init; } = -1;
    public bool InWorld { get; init; }
    public bool OnPitRoad { get; init; }
    /// <summary>CarIdxTrackSurface: −1 NotInWorld, 0 OffTrack, 1 InPitStall, 2 ApproachingPits, 3 OnTrack (SDK-07).</summary>
    public sbyte TrackSurface { get; init; } = -1;
    public LivePitPhase PitPhase { get; init; }
    /// <summary>Computed (RaceTimingTracker) or Estimated (RelativeGapModel / F2Time fallback), 03 §3.2 SDK-05.</summary>
    public ValueOrigin GapOrigin { get; init; }
    public ValueOrigin IntervalOrigin { get; init; }
    public Freshness Freshness { get; init; } = Freshness.Lost;
}

/// <summary>
/// Own-car fuel values copied from phase 2 <c>FuelTelemetry</c> (07 §5.1: REUSE, no second formula). A value copy so the
/// sample stays immutable; NaN / −1 = unknown (crew or spectator may have none, LV-02).
/// </summary>
public readonly record struct OwnFuelSample
{
    public OwnFuelSample() { }
    public double FuelLevelLiters { get; init; } = double.NaN;
    /// <summary>Allowed tank (series restriction applied).</summary>
    public double TankLiters { get; init; } = double.NaN;
    public double BurnPerLap { get; init; } = double.NaN;
    public double LapsOnFuel { get; init; } = double.NaN;
    public double RaceLapsRemaining { get; init; } = double.NaN;
    public double RaceLapsRemainingMin { get; init; } = double.NaN;
    public double RaceLapsRemainingMax { get; init; } = double.NaN;
    public double FuelToAddLiters { get; init; } = double.NaN;
    public double SaveNeededPerLap { get; init; } = double.NaN;
    public double RefuelRateLps { get; init; } = double.NaN;
    /// <summary>FuelTelemetry.PitStopsRemaining; −1 unknown.</summary>
    public int PitStopsRemaining { get; init; } = -1;
    public FuelConfidence Confidence { get; init; }
    public bool IsTimedRace { get; init; }
    /// <summary>False when the own car's fuel is not available to this client.</summary>
    public bool Available { get; init; }
}

/// <summary>
/// Immutable summary of the live race on the heavy tick (~15 Hz, 05 §5): published in a Volatile slot, read by the
/// strategy and the composer. Built by LiveRaceSampleBuilder (TEL-03). Never mutated after publication.
/// </summary>
public sealed record LiveRaceSample
{
    /// <summary>Car slots of the pipeline (SnapshotBuilder.MaxCars, 01 P3-I05).</summary>
    public const int MaxCars = 64;

    public long SourceGeneration { get; init; }
    public int ConnectionId { get; init; }
    public int PlaybackEpoch { get; init; }
    public HistorySpace Space { get; init; }
    public ReplayMode Replay { get; init; }
    /// <summary>Source freshness (DataFreshness mapped by 03 §2.3).</summary>
    public Freshness Freshness { get; init; } = Freshness.Lost;
    public double SessionTime { get; init; } = double.NaN;
    public int SessionNum { get; init; }
    public SessionKind Session { get; init; }
    public RacePhase Phase { get; init; }
    /// <summary>SDK SessionFlags of this client (SDK-17).</summary>
    public uint SessionFlags { get; init; }
    public RaceEndRule EndRule { get; init; }
    /// <summary>SessionTimeRemain, s (Measured); Unknown before start or when unlimited.</summary>
    public ValueCell TimeRemaining { get; init; } = ValueCell.Unknown;
    /// <summary>SessionLapsRemainEx (Measured); Unknown when unlimited.</summary>
    public ValueCell LapsRemaining { get; init; } = ValueCell.Unknown;
    /// <summary>DriverInfo.DriverCarIdx (05 §3.2); −1 unknown.</summary>
    public int PlayerCarIdx { get; init; } = -1;
    /// <summary>Camera car (read only, 05 §3.2); −1 unknown. Never changes the own entry.</summary>
    public int CameraCarIdx { get; init; } = -1;
    /// <summary>Exactly <see cref="MaxCars"/> entries, index = CarIdx.</summary>
    public ImmutableArray<LiveCarSample> Cars { get; init; } = ImmutableArray<LiveCarSample>.Empty;
    public OwnFuelSample OwnFuel { get; init; } = new();

    /// <summary>The car in slot <paramref name="carIdx"/>, or an unknown car.</summary>
    public LiveCarSample CarAt(int carIdx) =>
        carIdx >= 0 && carIdx < Cars.Length ? Cars[carIdx] : new LiveCarSample();
}
