using System;
using ApexHUD.Core.RaceControl.Contracts;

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
/// <para>
/// Race Control visits (PIT-01, docs/race-control/01 §3.2, 05 §5, 07 §4.1). Each car also keeps a numbered visit record:
/// entry time / lap fraction / lap, stall start and end, stationary sum, exit time / lap fraction / lap. A visit gets a
/// number when it is driven in from the track, when it starts with a counted tow / reset, or when the car is found on
/// pit road right after an update gap (entry missed). Visits phase 2 does not open (pit start, joining, back from the
/// garage) get no number. The overload with a <see cref="RaceEventBuffer"/> writes the transitions of numbered visits
/// in the order PitEntered → PitStallReached → PitStallLeft → PitExited → PitVisitCompleted; the visit kind follows the
/// existing classification, plus <see cref="VisitKind.Garage"/> (left the world during the visit) and
/// <see cref="VisitKind.Unknown"/> (exit or entry in an update gap). The record is kept with or without a buffer; the
/// phases, counters and thresholds above do not depend on it. No allocation either way.
/// </para>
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

    // Race Control visit record (PIT-01). Kept for every car; written to the buffer only when one is given.
    private const byte RcNone = 0, RcFromTrack = 1, RcTowOrReset = 2, RcEntryInGap = 3;
    private readonly double[] _offPitRoadPct = new double[MaxCars];
    private readonly bool[] _towPending = new bool[MaxCars];
    private readonly int[] _visitNumber = new int[MaxCars];
    private readonly bool[] _rcOpen = new bool[MaxCars];
    private readonly byte[] _rcType = new byte[MaxCars];
    private readonly EventQuality[] _rcQuality = new EventQuality[MaxCars];
    private readonly double[] _entryTime = new double[MaxCars];
    private readonly double[] _entryPct = new double[MaxCars];
    private readonly int[] _entryLap = new int[MaxCars];
    private readonly double[] _stallStart = new double[MaxCars];
    private readonly double[] _stallEnd = new double[MaxCars];
    private readonly double[] _stallPct = new double[MaxCars];
    private readonly int[] _stallLap = new int[MaxCars];
    private readonly double[] _stillClosed = new double[MaxCars];
    private readonly double[] _stillRun = new double[MaxCars];
    private readonly bool[] _stallLeftWritten = new bool[MaxCars];
    private readonly double[] _exitTime = new double[MaxCars];
    private readonly double[] _exitPct = new double[MaxCars];
    private readonly int[] _exitLap = new int[MaxCars];
    // Context of the running Update call (no allocation: a reference and two numbers).
    private RaceEventBuffer? _events;
    private int _sessionNum;
    private int _playerIdx = -1;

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
        _offPitRoadPct[idx] = double.NaN;
        _towPending[idx] = false;
        _visitNumber[idx] = 0;
        _rcOpen[idx] = false;
        _rcType[idx] = RcNone;
        _rcQuality[idx] = EventQuality.None;
        _entryTime[idx] = _entryPct[idx] = double.NaN;
        _entryLap[idx] = 0;
        ClearStall(idx);
        _exitTime[idx] = _exitPct[idx] = double.NaN;
        _exitLap[idx] = 0;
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

    /// <summary>Number of the car's current or last numbered visit, from 1 (0 = none since the last reset).</summary>
    public int VisitNumber(int idx) => Ok(idx) ? _visitNumber[idx] : 0;
    /// <summary>A numbered visit is open (its PitVisitCompleted has not been written yet).</summary>
    public bool VisitOpen(int idx) => Ok(idx) && _rcOpen[idx];
    /// <summary>Session time of the first update on pit road of the numbered visit (NaN = none).</summary>
    public double VisitEntryTime(int idx) => Ok(idx) ? _entryTime[idx] : double.NaN;
    /// <summary>CarIdxLapDistPct at <see cref="VisitEntryTime"/> (NaN = unknown).</summary>
    public double VisitEntryLapPct(int idx) => Ok(idx) ? _entryPct[idx] : double.NaN;
    /// <summary>Start of the first standing still of at least <see cref="MinStopSeconds"/> in the visit (NaN = none).</summary>
    public double VisitStallStart(int idx) => Ok(idx) ? _stallStart[idx] : double.NaN;
    /// <summary>Last update still standing in the last such interval (NaN = none).</summary>
    public double VisitStallEnd(int idx) => Ok(idx) ? _stallEnd[idx] : double.NaN;
    /// <summary>S: sum of the intervals of standing still of at least <see cref="MinStopSeconds"/> in the visit, s.</summary>
    public double VisitStationarySeconds(int idx) => Ok(idx) ? StationarySum(idx) : 0;
    /// <summary>First moment off pit road (after an exit in a gap: the first update after it); NaN = not exited.</summary>
    public double VisitExitTime(int idx) => Ok(idx) ? _exitTime[idx] : double.NaN;
    /// <summary>CarIdxLapDistPct at <see cref="VisitExitTime"/> (NaN = unknown).</summary>
    public double VisitExitLapPct(int idx) => Ok(idx) ? _exitPct[idx] : double.NaN;

    private static bool Ok(int idx) => (uint)idx < MaxCars;

    /// <param name="lapDistPct">CarIdxLapDistPct (negative = unknown); used only to tell standing still from rolling.</param>
    /// <param name="trackLengthMeters">Lap length for the stillness tolerance; 0 = unknown.</param>
    public void Update(double time, ReadOnlySpan<int> surface, ReadOnlySpan<bool> onPitRoad, ReadOnlySpan<int> lap,
        ReadOnlySpan<float> lapDistPct, double trackLengthMeters, PlayerPitInputs player)
        => Update(time, surface, onPitRoad, lap, lapDistPct, trackLengthMeters, player, events: null);

    /// <summary>
    /// Same update; with a non-null <paramref name="events"/> the transitions of numbered visits are also appended to
    /// it as drafts (EntryId −1, resolved by the history thread; CarIdx = the slot; SessionTime = the moment of the
    /// transition, which for PitStallReached and PitExited lies before the update that confirms it). Phases, counters
    /// and thresholds are exactly those of the overload without a buffer. A full buffer counts its own overflow.
    /// </summary>
    /// <param name="sessionNum">SDK SessionNum written into the event headers.</param>
    public void Update(double time, ReadOnlySpan<int> surface, ReadOnlySpan<bool> onPitRoad, ReadOnlySpan<int> lap,
        ReadOnlySpan<float> lapDistPct, double trackLengthMeters, PlayerPitInputs player, RaceEventBuffer? events,
        int sessionNum = 0)
    {
        bool continuous = !double.IsNaN(_lastTime) && time >= _lastTime && time - _lastTime <= MaxUpdateGapSeconds;
        _lastTime = time;
        double tolerance = trackLengthMeters > 100 ? StillToleranceMeters / trackLengthMeters : StillToleranceLapFraction;
        int n = Math.Min(MaxCars, Math.Min(surface.Length, Math.Min(onPitRoad.Length, Math.Min(lap.Length, lapDistPct.Length))));
        _events = events;
        _sessionNum = sessionNum;
        _playerIdx = player.CarIdx;
        try
        {
            for (int i = 0; i < n; i++)
                UpdateCar(i, time, continuous, surface[i], onPitRoad[i], lap[i], lapDistPct[i], tolerance, player);
        }
        finally
        {
            _events = null;
        }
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
            if (_inVisit[i])
            {
                if (_rcOpen[i])
                {
                    // Left the world during the visit: the garage, unless this visit is a tow / reset (07 §4.1)
                    bool tow = towing || _rcType[i] == RcTowOrReset;
                    if (towing) _towPending[i] = false; // this tow belongs to the visit just closed
                    if (!continuous) _rcQuality[i] |= EventQuality.AfterGap;
                    CompleteVisit(i, tow ? VisitKind.TowOrReset : VisitKind.Garage, time, exited: false,
                        exitTime: double.NaN, exitPct: double.NaN, exitLap: 0, EventQuality.None);
                }
                EndVisit(i);
            }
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
            if (pitRoad)
            {
                StartVisit(i, fromTrack: false);
                // Back in the box after a counted tow / reset: a numbered tow-or-reset visit. A plain return from
                // the garage (nothing counted) is not a visit (07 §4.1).
                if (_towPending[i]) OpenVisit(i, RcTowOrReset, time, lap, pct, EventQuality.None);
            }
            else if (double.IsNaN(_stintStartTime[i])) _stintStartTime[i] = time;
        }
        else if (pitRoad && !_inVisit[i])
        {
            // In the box one update after being on the track: a reset (nobody drives down pit road that fast)
            bool teleport = inBox && continuous;
            if (teleport) CountTowOrReset(i);
            bool fromTrack = continuous && !teleport;
            StartVisit(i, fromTrack);
            if (fromTrack) OpenVisit(i, RcFromTrack, time, lap, pct, EventQuality.None);
            else if (_towPending[i]) OpenVisit(i, RcTowOrReset, time, lap, pct, EventQuality.None);
            else if (!continuous)
                OpenVisit(i, RcEntryInGap, time, lap, pct, EventQuality.AfterGap | EventQuality.Partial); // entry missed
        }

        if (_inVisit[i])
        {
            if (!continuous && _rcOpen[i]) _rcQuality[i] |= EventQuality.AfterGap;
            if (!continuous && !pitRoad)
            {
                // The exit happened in an update gap: we do not know whether the car stopped, so nothing is counted
                if (_rcOpen[i])
                    CompleteVisit(i, _rcType[i] == RcTowOrReset ? VisitKind.TowOrReset : VisitKind.Unknown, time,
                        exited: true, exitTime: time, exitPct: PctOrNaN(pct), exitLap: lap, EventQuality.AfterGap);
                EndVisit(i);
                StartStint(i, lap, time);
            }
            else if (inBox)
            {
                _offPitRoadSince[i] = double.NaN;
                if (!_inBox[i] || !continuous)
                {
                    CloseStillRun(i); // a gap in the box ends the interval before it
                    _inBox[i] = true;
                    _stillSince[i] = time;
                    _stillPct[i] = pct;
                }
                else if (pct >= 0f && (_stillPct[i] < 0 || LapDistance(pct, _stillPct[i]) > stillTolerance))
                {
                    CloseStillRun(i);
                    _stillSince[i] = time; // rolling: standing still starts over
                    _stillPct[i] = pct;
                }
                if (isPlayer && player.ServiceActive) _serviceSeen[i] = true;
                double still = time - _stillSince[i];
                if (!_visitStopped[i] && still >= MinStopSeconds)
                {
                    _visitStopped[i] = true;
                    if (_visitFromTrack[i]) _stops[i]++;
                    if (_rcOpen[i]) StallReached(i, lap);
                }
                if (_rcOpen[i])
                {
                    _stillRun[i] = still;
                    if (still >= MinStopSeconds) _stallEnd[i] = time;
                }
                if (_visitStopped[i] && _visitFromTrack[i] && still >= MinStopSeconds) _lastStopSeconds[i] = still;
                _phase[i] = isPlayer && player.ServiceActive ? PitPhase.PitService : PitPhase.PitStall;
            }
            else
            {
                if (_inBox[i])
                {
                    // Left the box area: the standing still is over
                    CloseStillRun(i);
                    WriteStallLeft(i, EventQuality.None);
                }
                _inBox[i] = false;
                _phase[i] = _visitStopped[i] ? PitPhase.PitExit : PitPhase.PitLane;
                if (pitRoad) _offPitRoadSince[i] = double.NaN;
                else
                {
                    if (double.IsNaN(_offPitRoadSince[i]))
                    {
                        _offPitRoadSince[i] = time;
                        _offPitRoadLap[i] = lap;
                        _offPitRoadPct[i] = PctOrNaN(pct);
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
                _towPending[i] = false;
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
        if (_rcOpen[i])
        {
            // Same classification as above; a visit whose entry was missed stays unclassified
            VisitKind kind = _rcType[i] switch
            {
                RcFromTrack => _visitStopped[i] ? VisitKind.Stop : VisitKind.DriveThrough,
                RcTowOrReset => VisitKind.TowOrReset,
                _ => VisitKind.Unknown,
            };
            CompleteVisit(i, kind, time, exited: true, exitTime: time, exitPct: _offPitRoadPct[i], exitLap: lap,
                EventQuality.None);
        }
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
        _towPending[i] = true; // the next numbered visit that is not driven in is this tow / reset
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

    // ---------------------------------------------------------------- Race Control visit record (PIT-01)

    private static double PctOrNaN(double pct) => pct >= 0 ? pct : double.NaN;

    private void ClearStall(int i)
    {
        _stallStart[i] = _stallEnd[i] = _stallPct[i] = double.NaN;
        _stillClosed[i] = _stillRun[i] = 0;
        _stallLap[i] = 0;
        _stallLeftWritten[i] = false;
    }

    private double StationarySum(int i) => _stillClosed[i] + (_stillRun[i] >= MinStopSeconds ? _stillRun[i] : 0);

    /// <summary>Ends the current interval of standing still; it counts towards S only if it lasted MinStopSeconds.</summary>
    private void CloseStillRun(int i)
    {
        if (_rcOpen[i] && _stillRun[i] >= MinStopSeconds) _stillClosed[i] += _stillRun[i];
        _stillRun[i] = 0;
    }

    /// <summary>Own car: the box is measured (PlayerCarInPitStall / PitstopActive); rivals: inferred from standing still (07 §4.1).</summary>
    private StallDetection StallKind(int i) => !_visitStopped[i] ? StallDetection.Unknown
        : i == _playerIdx ? StallDetection.OwnStallMeasured : StallDetection.StationaryInferred;

    private ValueOrigin StallOrigin(int i) => i == _playerIdx ? ValueOrigin.Measured : ValueOrigin.Observed;

    private void OpenVisit(int i, byte type, double time, int lap, double pct, EventQuality quality)
    {
        _visitNumber[i]++;
        _rcOpen[i] = true;
        _rcType[i] = type;
        _rcQuality[i] = quality;
        _towPending[i] = false; // a pending tow / reset is either this visit or superseded by a drive-in
        _entryTime[i] = time;
        _entryPct[i] = PctOrNaN(pct);
        _entryLap[i] = lap;
        ClearStall(i);
        _exitTime[i] = _exitPct[i] = double.NaN;
        _exitLap[i] = 0;
        WriteTransition(i, RaceEventKind.PitEntered, time, ValueOrigin.Observed, quality, new PitTransitionPayload
        {
            VisitNumber = _visitNumber[i], Lap = lap, LapDistPct = _entryPct[i],
        });
    }

    private void StallReached(int i, int lap)
    {
        _stallStart[i] = _stillSince[i];
        _stallPct[i] = PctOrNaN(_stillPct[i]);
        _stallLap[i] = lap;
        WriteTransition(i, RaceEventKind.PitStallReached, _stallStart[i], StallOrigin(i), _rcQuality[i],
            new PitTransitionPayload { VisitNumber = _visitNumber[i], Lap = lap, LapDistPct = _stallPct[i], Stall = StallKind(i) });
    }

    /// <summary>Once per numbered visit that stood still: at the end of the last interval of standing still.</summary>
    private void WriteStallLeft(int i, EventQuality extra)
    {
        if (!_rcOpen[i] || !_visitStopped[i] || _stallLeftWritten[i]) return;
        _stallLeftWritten[i] = true;
        WriteTransition(i, RaceEventKind.PitStallLeft, _stallEnd[i], StallOrigin(i), _rcQuality[i] | extra,
            new PitTransitionPayload
            {
                VisitNumber = _visitNumber[i], Lap = _stallLap[i], LapDistPct = _stallPct[i], Stall = StallKind(i),
                StationarySeconds = StationarySum(i),
            });
    }

    /// <summary>
    /// Closes the numbered visit: PitStallLeft (if not written yet), PitExited (if the car left pit road rather than the
    /// world), PitVisitCompleted. Λ only when both entry and exit were observed; R_sec and LL are left to the extractor
    /// (TEL-03, RaceTimingTracker.TryCleanPassSeconds).
    /// </summary>
    private void CompleteVisit(int i, VisitKind kind, double time, bool exited, double exitTime, double exitPct,
        int exitLap, EventQuality extra)
    {
        CloseStillRun(i);
        EventQuality quality = _rcQuality[i] | extra;
        WriteStallLeft(i, extra);
        _exitTime[i] = exitTime;
        _exitPct[i] = exitPct;
        _exitLap[i] = exitLap;
        if (exited)
            WriteTransition(i, RaceEventKind.PitExited, exitTime, ValueOrigin.Observed, quality,
                new PitTransitionPayload { VisitNumber = _visitNumber[i], Lap = exitLap, LapDistPct = exitPct });

        bool lane = exited && (quality & (EventQuality.AfterGap | EventQuality.Partial)) == 0;
        if (_events is { } events)
        {
            var payload = new PitVisitCompletedPayload
            {
                VisitNumber = _visitNumber[i],
                Kind = kind,
                Stall = StallKind(i),
                EntryTime = _entryTime[i],
                EntryLapPct = _entryPct[i],
                EntryLap = _entryLap[i],
                StallStart = _stallStart[i],
                StallEnd = _stallEnd[i],
                StationarySeconds = StationarySum(i),
                ExitTime = exitTime,
                ExitLapPct = exitPct,
                ExitLap = exitLap,
                LaneSeconds = lane ? exitTime - _entryTime[i] : double.NaN,
            };
            // Own car: stall, tow timer and garage are SDK values; the rest is observed (07 §4.1)
            var origin = i == _playerIdx && kind is VisitKind.Stop or VisitKind.TowOrReset or VisitKind.Garage
                ? ValueOrigin.Measured : ValueOrigin.Observed;
            var draft = RaceEventDraft.Create(RaceEventKind.PitVisitCompleted, time, _sessionNum, -1, i, origin, quality, in payload);
            events.TryAdd(in draft);
        }
        _rcOpen[i] = false;
        _rcType[i] = RcNone;
    }

    private void WriteTransition(int i, RaceEventKind kind, double time, ValueOrigin origin, EventQuality quality,
        in PitTransitionPayload payload)
    {
        if (_events is not { } events) return;
        var draft = RaceEventDraft.Create(kind, time, _sessionNum, -1, i, origin, quality, in payload);
        events.TryAdd(in draft);
    }
}
