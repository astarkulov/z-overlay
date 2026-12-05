using System;

namespace ApexHUD.Core.Telemetry.Engines;

/// <summary>Where a car is with respect to the pits. One value per car at a time.</summary>
public enum PitPhase
{
    /// <summary>Never seen in this session.</summary>
    Unknown = 0,
    /// <summary>On the circuit (including off the asphalt).</summary>
    OnTrack,
    /// <summary>On the pit lead-in (CarIdxTrackSurface = AproachingPits) but not on pit road yet.</summary>
    PitEntry,
    /// <summary>On pit road, driving in (or through, for a drive-through).</summary>
    PitLane,
    /// <summary>In its pit box area (CarIdxTrackSurface = InPitStall; PlayerCarInPitStall for the player).</summary>
    PitStall,
    /// <summary>Player only: in the box with the crew working (PitstopActive).</summary>
    PitService,
    /// <summary>On pit road after stopping in the box, or on the pit lead-out after leaving pit road.</summary>
    PitExit,
    /// <summary>Not in the world: garage, disconnected, or being towed (other cars).</summary>
    Garage,
    /// <summary>Player only: tow timer running (PlayerCarTowTime &gt; 0; the car may already sit in its box).</summary>
    Tow
}

/// <summary>How the last counted pit visit ended.</summary>
public enum PitVisitKind
{
    None = 0,
    /// <summary>Player only: stopped in the box and the crew worked (PitstopActive was seen).</summary>
    ServiceStop,
    /// <summary>Stopped in the box (service, or a stop-and-go; the SDK does not say which for other cars).</summary>
    Stop,
    /// <summary>Drove through pit road without standing still in the box.</summary>
    DriveThrough,
    /// <summary>Returned to the box without driving there: tow, reset, or leaving and rejoining.</summary>
    TowOrReset
}

/// <summary>
/// Player-only inputs that refine the pit phase. Missing variables leave them false / 0 / null.
/// <paramref name="InPitStall"/> is PlayerCarInPitStall (null when the variable is not available).
/// </summary>
public readonly record struct PlayerPitInputs(int CarIdx, bool InGarage, bool ServiceActive, float TowSeconds,
    bool? InPitStall = null);

/// <summary>
/// Pit visits and stints for every car, from CarIdxTrackSurface (-1 not in world, 0 off track, 1 in pit stall,
/// 2 approaching pits / pit road, 3 on track), CarIdxOnPitRoad and CarIdxLapDistPct. A pit-road edge alone is not a
/// stop:
/// <list type="bullet">
/// <item>A visit counts only when the car was seen driving in from the track. A car first seen on pit road (pit
/// start, joining mid-session, back from the garage, after a tow) is not counted.</item>
/// <item>Standing still (lap distance unchanged within <see cref="StillToleranceMeters"/>) in the box area for
/// <see cref="MinStopSeconds"/> = a stop, counted at that moment. iRacing reports the box area while a car is
/// still rolling in or out, so time in the area alone is not enough. Leaving pit road without a stop = a
/// drive-through.</item>
/// <item>Leaving pit road must last <see cref="ExitConfirmSeconds"/>, so a one-update dropout of CarIdxOnPitRoad
/// does not split one visit into two; the stint starts at the first moment off pit road.</item>
/// <item>Returning to the box without driving there — leaving the world from the track and reappearing in the box,
/// appearing in the box straight from the track (reset), or the player's tow timer — is one tow / reset, counted
/// once until the car drives on the track again.</item>
/// <item>After a gap in the updates (&gt; <see cref="MaxUpdateGapSeconds"/>, or time going backwards) nothing that
/// happened in between is guessed: a car found on pit road starts an uncounted visit, and a visit whose exit was
/// missed is not classified.</item>
/// </list>
/// Thread model: telemetry thread only.
/// </summary>
public sealed class PitStateTracker
{
    public const int MaxCars = 64;
    public const double MinStopSeconds = 1.0;
    public const double StillToleranceMeters = 0.5;
    /// <summary>Stillness tolerance as a lap fraction when the track length is unknown.</summary>
    public const double StillToleranceLapFraction = 0.0001;
    public const double ExitConfirmSeconds = 0.5;
    public const double MaxUpdateGapSeconds = 2.0;

    private const int SurfaceNotInWorld = -1, SurfaceInPitStall = 1, SurfaceApproachingPits = 2;

    private readonly PitPhase[] _phase = new PitPhase[MaxCars];
    private readonly bool[] _seen = new bool[MaxCars];
    private readonly bool[] _inVisit = new bool[MaxCars];
    private readonly bool[] _visitFromTrack = new bool[MaxCars];
    private readonly bool[] _visitStopped = new bool[MaxCars];
    private readonly bool[] _serviceSeen = new bool[MaxCars];
    private readonly bool[] _inBox = new bool[MaxCars];
    private readonly double[] _stillSince = new double[MaxCars];
    private readonly double[] _stillPct = new double[MaxCars];
    private readonly double[] _offPitRoadSince = new double[MaxCars];
    private readonly int[] _offPitRoadLap = new int[MaxCars];
    private readonly bool[] _justExited = new bool[MaxCars];
    private readonly bool[] _leftWorldFromTrack = new bool[MaxCars];
    private readonly bool[] _returnEpisode = new bool[MaxCars];
    private readonly int[] _stops = new int[MaxCars];
    private readonly int[] _driveThroughs = new int[MaxCars];
    private readonly int[] _towsOrResets = new int[MaxCars];
    private readonly PitVisitKind[] _lastVisit = new PitVisitKind[MaxCars];
    private readonly double[] _lastStopSeconds = new double[MaxCars];
    private readonly int[] _stintStartLap = new int[MaxCars];
    private readonly double[] _stintStartTime = new double[MaxCars];
    private readonly bool[] _stintFromPit = new bool[MaxCars];
    private double _lastTime = double.NaN;

    public PitStateTracker() => Reset();

    public void Reset()
    {
        for (int i = 0; i < MaxCars; i++) ResetCar(i);
        _lastTime = double.NaN;
    }

    /// <summary>Forgets one car (its CarIdx now belongs to another entry).</summary>
    public void ResetCar(int idx)
    {
        if (!Ok(idx)) return;
        _phase[idx] = PitPhase.Unknown;
        _seen[idx] = _inVisit[idx] = _visitFromTrack[idx] = _visitStopped[idx] = _serviceSeen[idx] = false;
        _inBox[idx] = _justExited[idx] = _leftWorldFromTrack[idx] = _returnEpisode[idx] = _stintFromPit[idx] = false;
        _stops[idx] = _driveThroughs[idx] = _towsOrResets[idx] = 0;
        _lastVisit[idx] = PitVisitKind.None;
        _lastStopSeconds[idx] = 0;
        _stillSince[idx] = 0;
        _stillPct[idx] = -1;
        _offPitRoadSince[idx] = double.NaN;
        _offPitRoadLap[idx] = 0;
        _stintStartLap[idx] = 0;
        _stintStartTime[idx] = double.NaN;
    }

    public PitPhase Phase(int idx) => Ok(idx) ? _phase[idx] : PitPhase.Unknown;
    /// <summary>Stops in the box during visits driven in from the track (service or stop-and-go).</summary>
    public int Stops(int idx) => Ok(idx) ? _stops[idx] : 0;
    public int DriveThroughs(int idx) => Ok(idx) ? _driveThroughs[idx] : 0;
    /// <summary>Returns to the box without driving there (tow, reset, leave-and-rejoin).</summary>
    public int TowsOrResets(int idx) => Ok(idx) ? _towsOrResets[idx] : 0;
    public PitVisitKind LastVisit(int idx) => Ok(idx) ? _lastVisit[idx] : PitVisitKind.None;
    /// <summary>Seconds the car has stood (or stood) still in its box at its last counted stop (0 = none).</summary>
    public double LastStopSeconds(int idx) => Ok(idx) ? _lastStopSeconds[idx] : 0;
    public bool InPits(int idx) => Ok(idx) && _inVisit[idx];
    /// <summary>CarIdxLap when the current stint started (leaving pit road); 0 = no pit exit seen.</summary>
    public int StintStartLap(int idx) => Ok(idx) ? _stintStartLap[idx] : 0;
    /// <summary>Session time the current stint started (NaN = not observed).</summary>
    public double StintStartTime(int idx) => Ok(idx) ? _stintStartTime[idx] : double.NaN;
    /// <summary>The current stint began by leaving pit road (so its first lap is an out-lap).</summary>
    public bool StintFromPit(int idx) => Ok(idx) && _stintFromPit[idx];

    private static bool Ok(int idx) => (uint)idx < MaxCars;

    /// <param name="lapDistPct">CarIdxLapDistPct (negative = unknown); used only to tell standing still from rolling.</param>
    /// <param name="trackLengthMeters">Lap length for the stillness tolerance; 0 = unknown.</param>
    public void Update(double time, ReadOnlySpan<int> surface, ReadOnlySpan<bool> onPitRoad, ReadOnlySpan<int> lap,
        ReadOnlySpan<float> lapDistPct, double trackLengthMeters, PlayerPitInputs player)
    {
        bool continuous = !double.IsNaN(_lastTime) && time >= _lastTime && time - _lastTime <= MaxUpdateGapSeconds;
        _lastTime = time;
        double tolerance = trackLengthMeters > 100 ? StillToleranceMeters / trackLengthMeters : StillToleranceLapFraction;
        int n = Math.Min(MaxCars, Math.Min(surface.Length, Math.Min(onPitRoad.Length, Math.Min(lap.Length, lapDistPct.Length))));
        for (int i = 0; i < n; i++)
            UpdateCar(i, time, continuous, surface[i], onPitRoad[i], lap[i], lapDistPct[i], tolerance, player);
    }

    private void UpdateCar(int i, double time, bool continuous, int s, bool onPitRoad, int lap, float pct,
        double stillTolerance, PlayerPitInputs player)
    {
        bool isPlayer = i == player.CarIdx;
        bool towing = isPlayer && player.TowSeconds > 0f;
        bool inWorld = s != SurfaceNotInWorld && !towing && !(isPlayer && player.InGarage);

        if (!inWorld)
        {
            if (towing) CountTowOrReset(i);
            if (_seen[i] && continuous && _phase[i] is PitPhase.OnTrack or PitPhase.PitEntry)
                _leftWorldFromTrack[i] = true;
            if (_inVisit[i]) EndVisit(i);
            _justExited[i] = false;
            _phase[i] = towing ? PitPhase.Tow : PitPhase.Garage;
            _seen[i] = true;
            return;
        }

        bool inBox = s == SurfaceInPitStall || (isPlayer && player.InPitStall == true);
        bool pitRoad = onPitRoad || inBox;
        if (!_seen[i] || _phase[i] is PitPhase.Garage or PitPhase.Tow or PitPhase.Unknown)
        {
            // First sighting, or back in the world: whatever visit starts here was not driven in from the track
            if (_leftWorldFromTrack[i] && inBox) CountTowOrReset(i);
            _leftWorldFromTrack[i] = false;
            _seen[i] = true;
            _justExited[i] = false;
            if (pitRoad) StartVisit(i, fromTrack: false);
            else if (double.IsNaN(_stintStartTime[i])) _stintStartTime[i] = time;
        }
        else if (pitRoad && !_inVisit[i])
        {
            // In the box one update after being on the track: a reset (nobody drives down pit road that fast)
            bool teleport = inBox && continuous;
            if (teleport) CountTowOrReset(i);
            StartVisit(i, fromTrack: continuous && !teleport);
        }

        if (_inVisit[i])
        {
            if (!continuous && !pitRoad)
            {
                // The exit happened in an update gap: we do not know whether the car stopped, so nothing is counted
                EndVisit(i);
                StartStint(i, lap, time);
            }
            else if (inBox)
            {
                _offPitRoadSince[i] = double.NaN;
                if (!_inBox[i] || !continuous)
                {
                    _inBox[i] = true;
                    _stillSince[i] = time;
                    _stillPct[i] = pct;
                }
                else if (pct >= 0f && (_stillPct[i] < 0 || LapDistance(pct, _stillPct[i]) > stillTolerance))
                {
                    _stillSince[i] = time; // rolling: standing still starts over
                    _stillPct[i] = pct;
                }
                if (isPlayer && player.ServiceActive) _serviceSeen[i] = true;
                double still = time - _stillSince[i];
                if (!_visitStopped[i] && still >= MinStopSeconds)
                {
                    _visitStopped[i] = true;
                    if (_visitFromTrack[i]) _stops[i]++;
                }
                if (_visitStopped[i] && _visitFromTrack[i] && still >= MinStopSeconds) _lastStopSeconds[i] = still;
                _phase[i] = isPlayer && player.ServiceActive ? PitPhase.PitService : PitPhase.PitStall;
            }
            else
            {
                _inBox[i] = false;
                _phase[i] = _visitStopped[i] ? PitPhase.PitExit : PitPhase.PitLane;
                if (pitRoad) _offPitRoadSince[i] = double.NaN;
                else
                {
                    if (double.IsNaN(_offPitRoadSince[i]))
                    {
                        _offPitRoadSince[i] = time;
                        _offPitRoadLap[i] = lap;
                    }
                    if (time - _offPitRoadSince[i] >= ExitConfirmSeconds) FinishVisit(i);
                }
            }
        }

        if (!_inVisit[i])
        {
            if (s != SurfaceApproachingPits)
            {
                _justExited[i] = false;
                _returnEpisode[i] = false; // driving on the track again
            }
            _phase[i] = s == SurfaceApproachingPits
                ? (_justExited[i] ? PitPhase.PitExit : PitPhase.PitEntry)
                : PitPhase.OnTrack; // off the asphalt (surface 0) is still the circuit
        }
    }

    private static double LapDistance(double a, double b)
    {
        double d = Math.Abs(a - b);
        return d > 0.5 ? 1 - d : d;
    }

    private void FinishVisit(int i)
    {
        if (_visitFromTrack[i])
        {
            if (_visitStopped[i])
                _lastVisit[i] = _serviceSeen[i] ? PitVisitKind.ServiceStop : PitVisitKind.Stop;
            else
            {
                _driveThroughs[i]++;
                _lastVisit[i] = PitVisitKind.DriveThrough;
            }
        }
        int lap = _offPitRoadLap[i];
        double time = _offPitRoadSince[i];
        EndVisit(i);
        _justExited[i] = true;
        StartStint(i, lap, time);
    }

    private void StartStint(int i, int lap, double time)
    {
        _stintStartLap[i] = Math.Max(0, lap);
        _stintStartTime[i] = time;
        _stintFromPit[i] = true;
    }

    /// <summary>One count per return to the box; repeated signals of the same return (reset frame, then the tow
    /// timer, then reappearing in the box) do not count again until the car has driven on the track.</summary>
    private void CountTowOrReset(int i)
    {
        if (_returnEpisode[i]) return;
        _returnEpisode[i] = true;
        _towsOrResets[i]++;
        _lastVisit[i] = PitVisitKind.TowOrReset;
    }

    private void StartVisit(int i, bool fromTrack)
    {
        _inVisit[i] = true;
        _visitFromTrack[i] = fromTrack;
        _visitStopped[i] = false;
        _serviceSeen[i] = false;
        _inBox[i] = false;
        _offPitRoadSince[i] = double.NaN;
    }

    private void EndVisit(int i)
    {
        _inVisit[i] = false;
        _visitFromTrack[i] = false;
        _visitStopped[i] = false;
        _serviceSeen[i] = false;
        _inBox[i] = false;
        _offPitRoadSince[i] = double.NaN;
    }
}
