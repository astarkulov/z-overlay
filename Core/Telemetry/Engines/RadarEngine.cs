using System;
using System.Collections.Generic;

namespace ApexHUD.Core.Telemetry.Engines;

/// <summary>
/// Proximity radar from what the SDK really gives:
/// <list type="bullet">
/// <item>Which side is occupied comes only from the spotter (CarLeftRight). There is no lateral position for other
/// cars in the SDK, so a car is given a side only when the spotter's count leaves no choice (one car alongside and
/// the spotter says one car on one side). Three-wide with two cars alongside: both sides are occupied, but which car
/// is where is unknown and stays unknown.</item>
/// <item>Distance is along the track (CarIdxLapDistPct × track length), not the straight-line gap, and only between
/// cars in the same lane: the pit lane runs beside the main straight, so a car on pit road is never "next to" a car
/// on the track.</item>
/// <item>Closing speed and time to contact are estimates from how the along-track distance changes (smoothed over
/// <see cref="SpeedTauSeconds"/>); they are reported as estimates and never as spotter calls. After a gap in the
/// data, a jump in position (tow, reset) or time going backwards, a car's speed is unknown until measured again.</item>
/// <item>"Slow car ahead" needs a car that is slow for where it is: stopped, or below half of the speed cars
/// typically do at that point (learnt from every car passing). Closing on a car that brakes for a corner is racing,
/// not a hazard. Until the typical speed of a stretch is known, only a stopped car counts.</item>
/// <item>A car parked in its pit stall is beside the pit lane, never in the way; a player parked in the stall gets
/// no closing warnings.</item>
/// </list>
/// Thread model: telemetry thread only.
/// </summary>
public sealed class RadarEngine
{
    public const int MaxCars = 64;
    /// <summary>Along-track window in which a car can be alongside (a car length plus the lap-distance error).</summary>
    public const float AlongsideMeters = 6.0f;
    /// <summary>Cars listed in the snapshot.</summary>
    public const float ListMeters = 60f;
    public const float SpeedTauSeconds = 0.25f;
    /// <summary>Per-frame movement above this speed is a tow / reset, not driving.</summary>
    public const float MaxPlausibleSpeedMps = 120f;
    public const double MaxFrameGapSeconds = 0.5;
    /// <summary>A car behind closing at least this fast that would reach us within <see cref="FastBehindTtcSeconds"/>.</summary>
    public const float FastBehindMinClosingMps = 4f;
    public const float FastBehindTtcSeconds = 2.5f;
    public const float FastBehindMaxMeters = 80f;
    /// <summary>A car ahead we close on at least this fast (stopped or very slow) within <see cref="SlowAheadTtcSeconds"/>.</summary>
    public const float SlowAheadMinClosingMps = 8f;
    public const float SlowAheadTtcSeconds = 3f;
    public const float SlowAheadMaxMeters = 150f;
    public const float StoppedMps = 3f;
    /// <summary>Length of track over which the typical speed is kept (one value per stretch).</summary>
    public const float ProfileBinMeters = 25f;
    /// <summary>A car ahead is "slow" below this fraction of the typical speed where it is (or stopped).</summary>
    public const float SlowFractionOfTypical = 0.5f;
    /// <summary>Passes needed before the typical speed of a stretch is used.</summary>
    public const int ProfileMinSamples = 2;

    private readonly float[] _prevPct = new float[MaxCars];
    private readonly float[] _speed = new float[MaxCars];
    private readonly bool[] _hasSpeed = new bool[MaxCars];
    private readonly bool[] _seenNow = new bool[MaxCars];
    private double _prevTime = double.NaN;
    private double _dt;
    /// <summary>Time advanced normally since the last frame: speeds can be measured.</summary>
    private bool _frameValid;
    /// <summary>Same instant as the last frame (a repeated tick): keep what is known, measure nothing.</summary>
    private bool _sameInstant;

    // Typical along-track speed per stretch of track, from every car on the track (one sample per car per stretch,
    // so a car parked in a stretch does not drag its typical speed down). Tells a slow car from a slow corner.
    private float[] _typical = Array.Empty<float>();
    private int[] _typicalSamples = Array.Empty<int>();
    private float _profileTrackLen;
    private readonly int[] _lastBin = new int[MaxCars];

    // Frame state between Begin / AddCar / End
    private int _player = -1;
    private bool _driving, _playerOnPitRoad, _playerInStall;
    private float _trackLen, _playerPct;
    private CarProximityState _spotter;
    private struct Pending
    {
        public int Idx;
        public float Pct;
        public bool OffTrack;
        public bool InStall;
        public string Color;
    }
    private readonly Pending[] _pending = new Pending[MaxCars];
    private int _pendingCount;

    public RadarEngine()
    {
        Array.Fill(_prevPct, -1f);
        Array.Fill(_lastBin, -1);
    }

    public void Reset()
    {
        Array.Fill(_prevPct, -1f);
        Array.Fill(_lastBin, -1);
        Array.Clear(_speed);
        Array.Clear(_hasSpeed);
        _prevTime = double.NaN;
        _typical = Array.Empty<float>();
        _typicalSamples = Array.Empty<int>();
        _profileTrackLen = 0f;
    }

    /// <summary>Typical speed where a car at <paramref name="lapDistPct"/> is, or NaN while not known.</summary>
    public float TypicalSpeedAt(float lapDistPct)
    {
        if (_typical.Length == 0 || lapDistPct < 0f) return float.NaN;
        int b = Math.Min(_typical.Length - 1, (int)(lapDistPct * _typical.Length));
        return _typicalSamples[b] >= ProfileMinSamples ? _typical[b] : float.NaN;
    }

    /// <summary>Starts a frame. <paramref name="spotter"/> is CarLeftRight; the player's own lap position comes with AddCar.</summary>
    public void Begin(double sessionTime, int playerIdx, bool isDriving, bool playerOnPitRoad, CarProximityState spotter, float trackLengthMeters)
    {
        _pendingCount = 0;
        Array.Clear(_seenNow);
        _player = playerIdx is >= 0 and < MaxCars ? playerIdx : -1;
        _driving = isDriving;
        _playerOnPitRoad = playerOnPitRoad;
        _spotter = spotter;
        _trackLen = trackLengthMeters;
        _playerPct = -1f;
        _playerInStall = false;
        if (trackLengthMeters >= 400f && Math.Abs(trackLengthMeters - _profileTrackLen) > 1f)
        {
            int bins = Math.Clamp((int)Math.Ceiling(trackLengthMeters / ProfileBinMeters), 16, 4096);
            _typical = new float[bins];
            _typicalSamples = new int[bins];
            _profileTrackLen = trackLengthMeters;
            Array.Fill(_lastBin, -1);
        }

        _dt = double.IsNaN(_prevTime) ? double.NaN : sessionTime - _prevTime;
        _sameInstant = _dt == 0;
        _frameValid = _dt > 0 && _dt <= MaxFrameGapSeconds;
        if (!_frameValid && !_sameInstant)
        {
            // First frame, a gap in the data, a pause or time going backwards: nothing is measured across it
            Array.Clear(_hasSpeed);
            Array.Fill(_prevPct, -1f);
        }
        if (!_sameInstant) _prevTime = sessionTime;
    }

    /// <param name="surface">CarIdxTrackSurface: -1 not in world, 0 off track, 1 pit stall, 2 approaching pits, 3 on track.</param>
    /// <param name="eligible">False for the pace car and spectators (no car on track).</param>
    public void AddCar(int idx, float lapDistPct, int surface, bool onPitRoad, bool eligible, string colorHex)
    {
        if (idx is < 0 or >= MaxCars) return;
        _seenNow[idx] = true;
        bool inWorld = surface >= 0 && lapDistPct >= 0f;
        if (!inWorld)
        {
            _prevPct[idx] = -1f;
            _hasSpeed[idx] = false;
            _lastBin[idx] = -1;
            return;
        }

        // Speed along the track for every car (also far away), so it is known when the car gets close
        if (_sameInstant)
        {
            // A repeated tick: positions did not move, the speed estimate stands
        }
        else if (_frameValid && _prevPct[idx] >= 0f && _trackLen > 0f)
        {
            float v = (float)(RelativeCalculator.WrapPct(lapDistPct - _prevPct[idx]) * _trackLen / _dt);
            if (Math.Abs(v) > MaxPlausibleSpeedMps) _hasSpeed[idx] = false; // tow / reset: not a speed
            else if (!_hasSpeed[idx])
            {
                _speed[idx] = v;
                _hasSpeed[idx] = true;
            }
            else
            {
                float a = (float)(1.0 - Math.Exp(-_dt / SpeedTauSeconds));
                _speed[idx] += a * (v - _speed[idx]);
            }
        }
        else _hasSpeed[idx] = false;
        if (!_sameInstant) _prevPct[idx] = lapDistPct;
        SampleTypicalSpeed(idx, lapDistPct, surface, onPitRoad, eligible);

        if (idx == _player)
        {
            _playerPct = lapDistPct;
            _playerInStall = surface == 1;
            return;
        }
        if (!eligible) return;
        // Same lane only: pit road and track run side by side without being next to each other
        if (onPitRoad != _playerOnPitRoad) return;

        // Distances follow in End(), when the player's own position is known
        _pending[_pendingCount++] = new Pending { Idx = idx, Pct = lapDistPct, OffTrack = surface == 0, InStall = surface == 1, Color = colorHex };
    }

    private void SampleTypicalSpeed(int idx, float pct, int surface, bool onPitRoad, bool eligible)
    {
        if (_typical.Length == 0) return;
        int b = Math.Min(_typical.Length - 1, (int)(pct * _typical.Length));
        if (b == _lastBin[idx]) return;
        _lastBin[idx] = b;
        // Racing cars on the racing surface only: not the pace car, not pit road, not a stopped or crawling car
        if (!eligible || surface != 3 || onPitRoad || !_hasSpeed[idx]) return;
        float v = _speed[idx];
        if (v < StoppedMps) return;
        if (_typicalSamples[b] == 0) _typical[b] = v;
        else _typical[b] += 0.25f * (v - _typical[b]);
        if (_typicalSamples[b] < int.MaxValue) _typicalSamples[b]++;
    }

    public RadarTelemetry End()
    {
        for (int i = 0; i < MaxCars; i++)
            if (!_seenNow[i]) { _prevPct[i] = -1f; _hasSpeed[i] = false; }

        var radar = new RadarTelemetry { Proximity = _driving ? _spotter : CarProximityState.Off };
        if (!_driving || _player < 0) return radar;
        // Without a usable track length there is no distance scale: spotter sides only
        if (_playerPct < 0f || _trackLen < 400f) return radar;

        bool playerSpeedKnown = _hasSpeed[_player];
        float playerSpeed = _speed[_player];
        float nearestAhead = 999f, nearestBehind = 999f;
        int alongside = 0;
        var list = radar.Cars;
        for (int k = 0; k < _pendingCount; k++)
        {
            ref var p = ref _pending[k];
            float d = (float)(RelativeCalculator.WrapPct(p.Pct - _playerPct) * _trackLen);
            if (Math.Abs(d) > Math.Max(ListMeters, SlowAheadMaxMeters)) continue;
            var c = new RadarCar { CarIdx = p.Idx, DistanceMeters = d, OffTrack = p.OffTrack, InPitStall = p.InStall, ColorHex = p.Color };
            if (playerSpeedKnown && _hasSpeed[c.CarIdx])
            {
                float rel = _speed[c.CarIdx] - playerSpeed; // + = moving away forwards
                c.ClosingMps = d >= 0f ? -rel : rel;
                c.SpeedKnown = true;
                c.SpeedMps = _speed[c.CarIdx];
                c.Stopped = Math.Abs(_speed[c.CarIdx]) < StoppedMps;
                float typical = TypicalSpeedAt(p.Pct);
                c.SlowForPosition = c.Stopped || (!float.IsNaN(typical) && c.SpeedMps < typical * SlowFractionOfTypical);
                c.TimeToContactSec = c.ClosingMps > 0.5f ? Math.Max(0f, Math.Abs(d) - AlongsideMeters * 0.5f) / c.ClosingMps : float.PositiveInfinity;
            }
            else c.TimeToContactSec = float.PositiveInfinity;

            // A car parked in its pit stall is beside the pit lane, not in it
            if (c.InPitStall) { list.Add(c); continue; }
            if (Math.Abs(d) <= AlongsideMeters) alongside++;
            if (!c.OffTrack)
            {
                if (d >= 0f && d < nearestAhead) nearestAhead = d;
                if (d < 0f && -d < nearestBehind) nearestBehind = -d;
            }
            list.Add(c);
        }
        radar.NearestAheadMeters = nearestAhead;
        radar.NearestBehindMeters = nearestBehind;

        AttributeSides(list, alongside);
        // Parked in the pit stall: nothing is approaching the player in a way the radar could warn about
        if (!_playerInStall) FindApproach(radar);
        list.RemoveAll(c => Math.Abs(c.DistanceMeters) > ListMeters);
        list.Sort((a, b) => Math.Abs(a.DistanceMeters).CompareTo(Math.Abs(b.DistanceMeters)));
        return radar;
    }

    /// <summary>A side only where the spotter's count and the cars alongside leave a single possibility.</summary>
    private void AttributeSides(List<RadarCar> cars, int alongside)
    {
        RadarSide side = _spotter switch
        {
            CarProximityState.CarLeft or CarProximityState.TwoCarsLeft => RadarSide.Left,
            CarProximityState.CarRight or CarProximityState.TwoCarsRight => RadarSide.Right,
            _ => RadarSide.Unknown
        };
        int expected = _spotter switch
        {
            CarProximityState.CarLeft or CarProximityState.CarRight => 1,
            CarProximityState.TwoCarsLeft or CarProximityState.TwoCarsRight => 2,
            _ => 0
        };
        if (side == RadarSide.Unknown || alongside != expected) return;
        foreach (var c in cars)
            if (!c.InPitStall && Math.Abs(c.DistanceMeters) <= AlongsideMeters) c.Side = side;
    }

    /// <summary>The most urgent closing car, as an estimate (never shown as a spotter call).</summary>
    private static void FindApproach(RadarTelemetry radar)
    {
        float best = float.PositiveInfinity;
        foreach (var c in radar.Cars)
        {
            if (c.OffTrack || c.InPitStall || !c.SpeedKnown || float.IsInfinity(c.TimeToContactSec)) continue;
            bool behind = c.DistanceMeters < -AlongsideMeters;
            bool ahead = c.DistanceMeters > AlongsideMeters;
            RadarApproachKind kind = RadarApproachKind.None;
            if (behind && c.ClosingMps >= FastBehindMinClosingMps && c.TimeToContactSec <= FastBehindTtcSeconds && -c.DistanceMeters <= FastBehindMaxMeters)
                kind = RadarApproachKind.FastCarBehind;
            // Only a car that is slow for where it is: closing on a car braking for a corner is racing, not a hazard
            else if (ahead && c.SlowForPosition && c.ClosingMps >= SlowAheadMinClosingMps && c.TimeToContactSec <= SlowAheadTtcSeconds && c.DistanceMeters <= SlowAheadMaxMeters)
                kind = RadarApproachKind.SlowCarAhead;
            if (kind == RadarApproachKind.None || c.TimeToContactSec >= best) continue;
            best = c.TimeToContactSec;
            radar.Approach = kind;
            radar.ApproachSeconds = c.TimeToContactSec;
            radar.ApproachMeters = Math.Abs(c.DistanceMeters);
            radar.ApproachCarIdx = c.CarIdx;
        }
    }
}
