using System;
using System.Runtime.InteropServices;
using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.Telemetry;
using ApexHUD.Core.Telemetry.Engines;

namespace ApexHUD.Core.RaceControl.Extraction;

/// <summary>
/// One heavy tick as <see cref="LiveRaceSampleBuilder"/> sees it: views of <see cref="SnapshotBuilder"/>'s per-car arrays
/// and of its race order, valid for one <see cref="LiveRaceSampleBuilder.Build"/> call. Nothing is copied.
/// </summary>
public readonly ref struct LiveSampleFrame
{
    public required double SessionTime { get; init; }
    public required int SessionNum { get; init; }
    /// <summary>SessionInfo <c>SessionType</c> of <see cref="SessionNum"/> ("" unknown).</summary>
    public required string SessionType { get; init; }
    public required int SessionState { get; init; }
    public required uint SessionFlags { get; init; }
    public required bool IsRaceSession { get; init; }
    /// <summary>SessionTimeRemain, s; NaN when the frame does not carry it.</summary>
    public required double TimeRemain { get; init; }
    /// <summary>SessionLapsRemainEx; 32767 when unlimited or not carried.</summary>
    public required int LapsRemain { get; init; }
    public required int CameraCarIdx { get; init; }
    public required ReadOnlySpan<float> LapDistPct { get; init; }
    public required ReadOnlySpan<int> LapCompleted { get; init; }
    public required ReadOnlySpan<int> Position { get; init; }
    public required ReadOnlySpan<int> ClassPosition { get; init; }
    public required ReadOnlySpan<float> LastLapTime { get; init; }
    public required ReadOnlySpan<float> BestLapTime { get; init; }
    public required ReadOnlySpan<bool> OnPitRoad { get; init; }
    public required ReadOnlySpan<int> TrackSurface { get; init; }
    public required ReadOnlySpan<int> TireCompound { get; init; }
    /// <summary>CarIdxFastRepairsUsed (SDK-16); empty when the frame does not carry it.</summary>
    public required ReadOnlySpan<int> FastRepairsUsed { get; init; }
    /// <summary>
    /// Race progress of this heavy tick as <c>SnapshotBuilder.GetRaceProgress</c> returned it (timing tracker convention,
    /// CarIdxLap + fraction); read only where <see cref="ProgressComputed"/> is set.
    /// </summary>
    public required ReadOnlySpan<double> RaceProgress { get; init; }
    public required ReadOnlySpan<bool> ProgressComputed { get; init; }
    /// <summary>Class positions by progress of this heavy tick (<c>ComputeRaceClassPositions</c>); 0 unknown.</summary>
    public required ReadOnlySpan<int> LiveClassPosition { get; init; }
}

/// <summary>
/// Builds the immutable <see cref="LiveRaceSample"/> on the heavy tick (05 §5, TEL-03) from what the phase 2 pipeline
/// already computed: progress and class order (<c>GetRaceProgress</c>, <c>ComputeRaceClassPositions</c>), gaps
/// (<c>SnapshotBuilder.TimeBehind</c>: timing tracker → Computed, F2Time → Estimated), pit phases and visits
/// (<see cref="PitStateTracker"/>), own fuel (<see cref="FuelTelemetry"/>, a value copy). No second formula.
/// <list type="bullet">
/// <item><b>Progress</b> P = laps completed + fraction (07 §2.1): the builder's progress uses CarIdxLap + fraction, so
/// P = that − 1. Out of the world P is frozen at the last value seen in the world, with <see cref="Freshness.Stale"/>.</item>
/// <item><b>Pit phase time</b> is tracked every frame (<see cref="TrackPhases"/>), so "ПИТ 0:06" counts from the frame
/// where the phase began, not from a heavy tick.</item>
/// </list>
/// Allocation: the sample record and its 64-car array on the heavy tick (B-02: ≤ 8 KB); nothing on other frames.
/// Telemetry thread only.
/// </summary>
public sealed class LiveRaceSampleBuilder
{
    public const int MaxCars = LiveRaceSample.MaxCars;
    private const int SurfaceNotInWorld = -1;
    private const double UnlimitedSeconds = 600000;
    private const int UnlimitedLaps = 32767;

    private readonly LivePitPhase[] _phase = new LivePitPhase[MaxCars];
    private readonly double[] _phaseSince = new double[MaxCars];
    private readonly double[] _frozenProgress = new double[MaxCars];
    private readonly ReplayModeDetector _replay;

    public LiveRaceSampleBuilder(ReplayModeDetector? replay = null)
    {
        _replay = replay ?? new ReplayModeDetector();
        Reset();
    }

    /// <summary>Replay classification of frames (05 §9.4); the live-edge threshold stays BLOCKED until LV-01.</summary>
    public ReplayModeDetector Replay => _replay;

    public void Reset()
    {
        Array.Fill(_phase, LivePitPhase.Unknown);
        Array.Fill(_phaseSince, double.NaN);
        Array.Fill(_frozenProgress, double.NaN);
    }

    /// <summary>Forgets one slot (another entry took it).</summary>
    public void ResetCar(int carIdx)
    {
        if ((uint)carIdx >= MaxCars) return;
        _phase[carIdx] = LivePitPhase.Unknown;
        _phaseSince[carIdx] = double.NaN;
        _frozenProgress[carIdx] = double.NaN;
    }

    /// <summary>
    /// Live pit phase of a car from the phase 2 pit phase (LT-28): pit road before the stall → <see cref="LivePitPhase.PitLane"/>,
    /// in the box (crew working or not) → <see cref="LivePitPhase.InStall"/>, after it → <see cref="LivePitPhase.PitExit"/>.
    /// The lead-in to pit road is still the track. Out of the world: the player's own car in the garage
    /// (<c>IsInGarage</c>) → <see cref="LivePitPhase.Garage"/>; any other car out of the world, and the player's car on the
    /// tow timer, → <see cref="LivePitPhase.NotInWorld"/> (the SDK does not say where other cars are).
    /// </summary>
    public static LivePitPhase MapPhase(PitPhase phase, bool playerInGarage) => phase switch
    {
        PitPhase.OnTrack or PitPhase.PitEntry => LivePitPhase.OnTrack,
        PitPhase.PitLane => LivePitPhase.PitLane,
        PitPhase.PitStall or PitPhase.PitService => LivePitPhase.InStall,
        PitPhase.PitExit => LivePitPhase.PitExit,
        PitPhase.Garage => playerInGarage ? LivePitPhase.Garage : LivePitPhase.NotInWorld,
        PitPhase.Tow => LivePitPhase.NotInWorld,
        _ => LivePitPhase.Unknown,
    };

    /// <summary>Every frame, after <see cref="PitStateTracker.Update(double, ReadOnlySpan{int}, ReadOnlySpan{bool}, ReadOnlySpan{int}, ReadOnlySpan{float}, double, PlayerPitInputs)"/>: start times of the live pit phases.</summary>
    public void TrackPhases(double sessionTime, PitStateTracker pits, int playerIdx, bool playerInGarage)
    {
        for (int i = 0; i < MaxCars; i++)
        {
            var p = MapPhase(pits.Phase(i), i == playerIdx && playerInGarage);
            if (p == _phase[i] && !(sessionTime < _phaseSince[i])) continue;
            _phase[i] = p;
            _phaseSince[i] = sessionTime;
        }
    }

    /// <summary>
    /// Builds the sample of this heavy tick. <paramref name="owner"/> gives the gaps of the phase 2 rule
    /// (<c>SnapshotBuilder.LiveTimeBehind</c>); <paramref name="replay"/> is the frame's <see cref="ReplayModeDetector"/>
    /// result; <paramref name="fuel"/> is null when the own car's fuel is not available (spectator).
    /// </summary>
    public LiveRaceSample Build(in LiveSampleFrame f, YamlSessionMeta meta, SnapshotBuilder owner, PitStateTracker pits,
        FuelTelemetry? fuel, ReplayMode replay, in RaceEventSource source)
    {
        var cars = new LiveCarSample[MaxCars];
        Span<double> progress = stackalloc double[MaxCars];
        Span<int> cls = stackalloc int[MaxCars];
        Span<bool> roster = stackalloc bool[MaxCars];
        progress.Fill(double.NaN);
        cls.Fill(-1);
        roster.Clear();

        foreach (var d in meta.DriversByIdx.Values)
        {
            int i = d.CarIdx;
            if ((uint)i >= MaxCars || d.CarIsPaceCar == 1 || d.IsSpectator == 1) continue;
            roster[i] = true;
            cls[i] = d.CarClassId;
        }

        // Progress (07 §2.1): laps completed + fraction; frozen out of the world
        for (int i = 0; i < MaxCars; i++)
        {
            if (!roster[i]) continue;
            bool inWorld = InWorld(in f, i);
            if (inWorld && At(f.ProgressComputed, i) && double.IsFinite(At(f.RaceProgress, i, double.NaN)))
                _frozenProgress[i] = f.RaceProgress[i] - 1.0;
            progress[i] = _frozenProgress[i];
        }

        // Track order: overall by progress (07 §2.2), class order as the phase 2 race order computed it
        Span<int> order = stackalloc int[MaxCars];
        int n = 0;
        if (f.IsRaceSession)
        {
            for (int i = 0; i < MaxCars; i++)
                if (roster[i] && double.IsFinite(progress[i])) order[n++] = i;
            SortByProgress(order[..n], progress);
        }
        Span<int> trackPos = stackalloc int[MaxCars];
        trackPos.Clear();
        for (int k = 0; k < n; k++) trackPos[order[k]] = k + 1;

        // Class leader and the car ahead in class, from the class positions
        Span<int> leader = stackalloc int[MaxCars];
        Span<int> ahead = stackalloc int[MaxCars];
        leader.Fill(-1);
        ahead.Fill(-1);
        if (f.IsRaceSession)
        {
            for (int i = 0; i < MaxCars; i++)
            {
                int pi = At(f.LiveClassPosition, i);
                if (!roster[i] || pi <= 0) continue;
                for (int j = 0; j < MaxCars; j++)
                {
                    if (!roster[j] || cls[j] != cls[i]) continue;
                    int pj = At(f.LiveClassPosition, j);
                    if (pj == 1) leader[i] = j;
                    if (pj == pi - 1) ahead[i] = j;
                }
            }
        }

        for (int i = 0; i < MaxCars; i++)
        {
            bool inWorld = InWorld(in f, i);
            float pct = At(f.LapDistPct, i, -1f);
            double gap = double.NaN, interval = double.NaN;
            ValueOrigin gapOrigin = ValueOrigin.Unknown, intervalOrigin = ValueOrigin.Unknown;
            int lapsBehind = -1;
            if (roster[i] && f.IsRaceSession && At(f.LiveClassPosition, i) > 0)
            {
                int l = leader[i];
                if (l == i)
                {
                    gap = 0;
                    gapOrigin = ValueOrigin.Computed;
                    lapsBehind = 0;
                }
                else if (l >= 0)
                {
                    (gap, gapOrigin) = Gap(owner, l, i);
                    if (double.IsFinite(progress[l]) && double.IsFinite(progress[i]))
                        lapsBehind = Math.Max(0, (int)Math.Floor(progress[l] - progress[i] + 1e-6));
                }
                if (ahead[i] >= 0) (interval, intervalOrigin) = Gap(owner, ahead[i], i);
            }

            var phase = roster[i] ? _phase[i] : LivePitPhase.Unknown;
            double since = _phaseSince[i];
            cars[i] = new LiveCarSample
            {
                CarIdx = i,
                LapDistPct = inWorld && pct >= 0f ? pct : double.NaN,
                Progress = progress[i],
                PitPhase = phase,
                PitPhaseSeconds = roster[i] && phase is LivePitPhase.PitLane or LivePitPhase.InStall or LivePitPhase.PitExit or LivePitPhase.Garage
                    && double.IsFinite(since) && f.SessionTime >= since ? f.SessionTime - since : double.NaN,
                LastLapTime = Positive(At(f.LastLapTime, i, -1f)),
                BestLapTime = Positive(At(f.BestLapTime, i, -1f)),
                GapToClassLeader = gap,
                GapOrigin = gapOrigin,
                IntervalAhead = interval,
                IntervalOrigin = intervalOrigin,
                LapCompleted = inWorld ? At(f.LapCompleted, i, -1) : -1,
                VisitNumber = pits.VisitOpen(i) ? pits.VisitNumber(i) : -1,
                OfficialPosition = Math.Max(0, At(f.Position, i)),
                OfficialClassPosition = Math.Max(0, At(f.ClassPosition, i)),
                TrackPosition = trackPos[i],
                TrackClassPosition = f.IsRaceSession ? Math.Max(0, At(f.LiveClassPosition, i)) : 0,
                ClassId = cls[i],
                LapsBehindClassLeader = lapsBehind,
                TireCompound = At(f.TireCompound, i, -1),
                FastRepairsUsed = At(f.FastRepairsUsed, i, -1),
                InWorld = inWorld,
                OnPitRoad = At(f.OnPitRoad, i),
                TrackSurface = (sbyte)Math.Clamp(At(f.TrackSurface, i, SurfaceNotInWorld), sbyte.MinValue, sbyte.MaxValue),
                Freshness = !roster[i] ? Freshness.Lost : inWorld ? Freshness.Fresh : Freshness.Stale,
            };
        }

        double remain = f.TimeRemain;
        int lapsRemain = f.LapsRemain;
        int player = meta.DriverCarIdx;
        return new LiveRaceSample
        {
            SourceGeneration = source.SourceGeneration,
            ConnectionId = source.ConnectionId,
            PlaybackEpoch = source.PlaybackEpoch,
            Space = source.Space,
            Replay = replay,
            Freshness = Freshness.Fresh, // built from a frame that was just read; the service downgrades a stale source
            SessionTime = f.SessionTime,
            SessionNum = f.SessionNum,
            Session = RaceEventExtractor.KindOf(f.SessionType),
            Phase = RaceEventExtractor.PhaseOf(f.SessionState, f.SessionFlags & RaceEventExtractor.RaceFlagMask),
            SessionFlags = f.SessionFlags,
            EndRule = RaceEventExtractor.EndRuleOf(meta, f.SessionNum),
            TimeRemaining = double.IsFinite(remain) && remain >= 0 && remain < UnlimitedSeconds
                ? ValueCell.Known(remain, ValueOrigin.Measured, Freshness.Fresh) : ValueCell.Unknown,
            LapsRemaining = lapsRemain >= 0 && lapsRemain < UnlimitedLaps
                ? ValueCell.Known(lapsRemain, ValueOrigin.Measured, Freshness.Fresh) : ValueCell.Unknown,
            PlayerCarIdx = (uint)player < MaxCars ? player : -1,
            CameraCarIdx = (uint)f.CameraCarIdx < MaxCars ? f.CameraCarIdx : -1,
            Cars = ImmutableCollectionsMarshal.AsImmutableArray(cars),
            OwnFuel = OwnFuelOf(fuel, player),
        };
    }

    /// <summary>Value copy of the phase 2 fuel numbers (07 §5.1: REUSE). Zero in <see cref="FuelTelemetry"/> means unknown.</summary>
    public static OwnFuelSample OwnFuelOf(FuelTelemetry? fuel, int playerCarIdx)
    {
        if (fuel == null || (uint)playerCarIdx >= MaxCars) return new OwnFuelSample();
        return new OwnFuelSample
        {
            FuelLevelLiters = fuel.FuelLevelLiters >= 0 && float.IsFinite(fuel.FuelLevelLiters) ? fuel.FuelLevelLiters : double.NaN,
            TankLiters = fuel.HasTankCapacity ? fuel.FuelMaxLiters : double.NaN,
            BurnPerLap = Positive(fuel.BurnUsed),
            LapsOnFuel = fuel.HasBurnEstimate ? Finite(fuel.EstLapsOnFuel) : double.NaN,
            RaceLapsRemaining = Positive(fuel.RaceLapsRemaining),
            RaceLapsRemainingMin = Positive(fuel.RaceLapsRemainingMin),
            RaceLapsRemainingMax = Positive(fuel.RaceLapsRemainingMax),
            FuelToAddLiters = fuel.HasBurnEstimate ? Finite(fuel.FuelToAddLiters) : double.NaN,
            SaveNeededPerLap = fuel.HasBurnEstimate ? Finite(fuel.SaveNeededPerLap) : double.NaN,
            RefuelRateLps = Positive(fuel.RefuelRateLps),
            PitStopsRemaining = fuel.PitStopsRemaining,
            Confidence = fuel.Confidence,
            IsTimedRace = fuel.IsTimedRace,
            Available = true,
        };
    }

    private static (double Seconds, ValueOrigin Origin) Gap(SnapshotBuilder owner, int ahead, int behind)
    {
        var q = owner.LiveTimeBehind(ahead, behind, out double s);
        return q switch
        {
            TimingQuality.Measured => (s, ValueOrigin.Computed),
            TimingQuality.Estimated => (s, ValueOrigin.Estimated),
            _ => (double.NaN, ValueOrigin.Unknown),
        };
    }

    /// <summary>Insertion sort, progress descending, slot ascending on a tie (≤ 64 cars, no allocation).</summary>
    private static void SortByProgress(Span<int> idx, ReadOnlySpan<double> progress)
    {
        for (int a = 1; a < idx.Length; a++)
        {
            int v = idx[a];
            int b = a - 1;
            while (b >= 0 && (progress[idx[b]] < progress[v] || (progress[idx[b]] == progress[v] && idx[b] > v)))
            {
                idx[b + 1] = idx[b];
                b--;
            }
            idx[b + 1] = v;
        }
    }

    private static bool InWorld(in LiveSampleFrame f, int i)
        => At(f.TrackSurface, i, SurfaceNotInWorld) != SurfaceNotInWorld && At(f.LapDistPct, i, -1f) >= 0f;

    private static double Positive(float v) => float.IsFinite(v) && v > 0f ? v : double.NaN;

    private static double Finite(float v) => float.IsFinite(v) ? v : double.NaN;

    private static T At<T>(ReadOnlySpan<T> s, int i, T missing = default!) => (uint)i < (uint)s.Length ? s[i] : missing;
}
