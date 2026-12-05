using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using ApexHUD.Core.Diagnostics;
using ApexHUD.Core.Telemetry.Engines;
using ApexHUD.Core.Telemetry.Sdk;

namespace ApexHUD.Core.Telemetry;

public sealed class BuildOptions
{
    public double FuelMarginLaps { get; set; } = 0.5;
    public string FuelCalcMode { get; set; } = "Avg";
    public int RelativeCarsEachSide { get; set; } = 4;
    public int StandingsMaxRows { get; set; } = 10;
    /// <summary>
    /// Standings / relative / race order are rebuilt every N frames (they are displayed at ≤15 Hz).
    /// Fast channels (inputs, fuel, radar) are processed every frame. Tests use 1.
    /// </summary>
    public int HeavyIntervalFrames { get; set; } = 4;
}

/// <summary>
/// The single source of truth that turns irsdk frames + SessionInfo YAML into an immutable-by-convention
/// <see cref="TelemetrySnapshot"/>. Owns all per-session state (fuel history, pit counters, race order, corner
/// speeds). Source-agnostic: live shared memory, recordings and simulated scenarios all go through here.
///
/// Thread model: called only from the telemetry thread. Snapshots are new objects; lists inside them are
/// never mutated after publication (the UI only reads them).
/// </summary>
public sealed class SnapshotBuilder
{
    public const int MaxCars = 64;
    private const int SessionStateRacing = 4;
    private const int SessionStateCheckered = 5;

    private readonly FuelTracker _fuelTracker = new();
    private readonly CornerSpeedTracker _cornerTracker = new();

    // Per-session counters
    private readonly int[] _pitStops = new int[MaxCars];
    private readonly int[] _lastPitLap = new int[MaxCars];
    private readonly int[] _startClassPos = new int[MaxCars];
    private readonly bool[] _prevOnPitRoad = new bool[MaxCars];
    private bool _pitStateSeeded;

    // Live race order
    private readonly int[] _liveClassPos = new int[MaxCars];
    private readonly double[] _lastProgress = new double[MaxCars];
    private readonly int[] _progressHold = new int[MaxCars];
    private readonly int[] _irDelta = new int[MaxCars];
    private readonly bool[] _hasIrDelta = new bool[MaxCars];
    private readonly LapRelation[] _prevLapRel = new LapRelation[MaxCars];
    private readonly bool[] _hasPrevLapRel = new bool[MaxCars];
    private readonly int[] _lapRelHeld = new int[MaxCars];

    // Per-frame car arrays
    private readonly float[] _carLapDistPct = new float[MaxCars];
    private readonly int[] _carLap = new int[MaxCars];
    private readonly int[] _carLapCompleted = new int[MaxCars];
    private readonly int[] _carPosition = new int[MaxCars];
    private readonly int[] _carClassPosition = new int[MaxCars];
    private readonly float[] _carEstTime = new float[MaxCars];
    private readonly float[] _carF2Time = new float[MaxCars];
    private readonly float[] _carLastLap = new float[MaxCars];
    private readonly float[] _carBestLap = new float[MaxCars];
    private readonly bool[] _carOnPitRoad = new bool[MaxCars];
    private readonly int[] _carTrackSurface = new int[MaxCars];
    private readonly int[] _carTireCompound = new int[MaxCars];

    private YamlSessionMeta _meta = new();
    private int _metaVersion = int.MinValue;
    private (int Sub, int Sess, int Num) _sessionKey = (int.MinValue, int.MinValue, int.MinValue);
    private int _lastTick = int.MinValue;
    private long _frameIndex;
    private int _lastFocusIdx = -2;
    private List<StandingsClassGroup> _standings = new();
    private List<RelativeEntry> _relative = new();
    private int _overallSof;

    // Diagnostics
    private readonly Stopwatch _sw = new();
    private double _buildMicrosEma;
    private double _buildMicrosMax;
    public PipelineDiagnostics Diagnostics { get; } = new();

    public YamlSessionMeta Meta => _meta;

    /// <summary>Feeds the SessionInfo YAML. Parsed only when <paramref name="version"/> changes.</summary>
    public void UpdateSessionInfo(int version, Func<string> getYaml)
    {
        if (version == _metaVersion) return;
        string yaml = getYaml();
        if (string.IsNullOrWhiteSpace(yaml)) return; // keep previous, retry next frame
        try
        {
            _meta = IRacingYamlParser.Parse(yaml);
            _metaVersion = version;
        }
        catch (Exception ex)
        {
            // Malformed SessionInfo: keep the previous metadata instead of dropping the connection
            Log.Error("YAML", "SessionInfo parse failed (keeping previous metadata)", ex);
            _metaVersion = version;
        }
    }

    /// <summary>
    /// Connection lost / stalled: forget the tick baseline and force SessionInfo to be re-parsed, but keep race
    /// state (fuel history, pit counts, start positions). If iRacing comes back in the same session (sim hitch,
    /// crash and rejoin) nothing is lost; if it is a different session the session key changes and
    /// <see cref="ResetSessionState"/> runs as usual.
    /// </summary>
    public void ResetConnection()
    {
        // Offline / test sessions have SubSessionId 0, so two different test drives would share a key:
        // only a uniquely identified (online) session may keep its state across a connection loss.
        if (_sessionKey.Sub <= 0 || _sessionKey.Sub == int.MinValue) { Reset(); return; }
        _metaVersion = int.MinValue;
        _lastTick = int.MinValue;
        _lastFocusIdx = -2;
        Array.Clear(_hasPrevLapRel);
        Array.Clear(_lapRelHeld);
    }

    /// <summary>Clears everything (source switched or a session that cannot be identified).</summary>
    public void Reset()
    {
        _meta = new YamlSessionMeta();
        _metaVersion = int.MinValue;
        _sessionKey = (int.MinValue, int.MinValue, int.MinValue);
        _lastTick = int.MinValue;
        _lastFocusIdx = -2;
        ResetSessionState();
    }

    private void ResetSessionState()
    {
        _fuelTracker.Reset();
        _cornerTracker.Reset();
        Array.Clear(_pitStops);
        Array.Clear(_lastPitLap);
        Array.Clear(_startClassPos);
        Array.Clear(_prevOnPitRoad);
        Array.Clear(_hasPrevLapRel);
        Array.Clear(_lapRelHeld);
        Array.Clear(_irDelta);
        Array.Clear(_hasIrDelta);
        _pitStateSeeded = false;
        Array.Clear(_liveClassPos);
        Array.Clear(_lastProgress);
        Array.Clear(_progressHold);
        _standings = new List<StandingsClassGroup>();
        _relative = new List<RelativeEntry>();
        _overallSof = 0;
        _frameIndex = 0;
    }

    /// <summary>
    /// Builds a snapshot from one frame. Returns null when the frame is a duplicate of the last processed
    /// tick (nothing new to publish).
    /// </summary>
    public TelemetrySnapshot? Build(TelemetryFrame frame, BuildOptions opt)
    {
        if (frame.Tick == _lastTick && _lastTick != int.MinValue)
        {
            Diagnostics.FramesSkippedDuplicate++;
            return null;
        }
        _lastTick = frame.Tick;

        _sw.Restart();
        var snap = BuildCore(frame, opt);
        _sw.Stop();

        double us = _sw.Elapsed.TotalMilliseconds * 1000.0;
        _buildMicrosEma = _buildMicrosEma <= 0 ? us : _buildMicrosEma * 0.98 + us * 0.02;
        _buildMicrosMax = Math.Max(_buildMicrosMax * 0.999, us);
        Diagnostics.FramesProcessed++;
        Diagnostics.BuildMicrosAvg = _buildMicrosEma;
        Diagnostics.BuildMicrosMax = _buildMicrosMax;
        return snap;
    }

    private TelemetrySnapshot BuildCore(TelemetryFrame f, BuildOptions opt)
    {
        int sessionNum = f.ReadInt("SessionNum");
        var key = (_meta.SubSessionId, _meta.SessionId, sessionNum);
        if (key != _sessionKey)
        {
            if (_sessionKey.Num != int.MinValue)
                Log.Info("Session", $"Session changed {_sessionKey} -> {key}: per-session state reset");
            _sessionKey = key;
            ResetSessionState();
        }
        bool heavy = _frameIndex++ % Math.Max(1, opt.HeavyIntervalFrames) == 0;

        int playerIdx = f.ReadInt("PlayerCarIdx", _meta.DriverCarIdx);
        bool isOnTrack = f.ReadBool("IsOnTrack");
        bool isInGarage = f.ReadBool("IsInGarage");
        bool isReplayPlaying = f.ReadBool("IsReplayPlaying");
        bool isDriving = isOnTrack && !isInGarage && !isReplayPlaying;
        bool onPitRoad = f.ReadBool("OnPitRoad");
        int currentLap = f.ReadInt("Lap");
        float lapDistPct = f.ReadFloat("LapDistPct", -1f);
        int camIdx = f.ReadInt("CamCarIdx", -1);

        f.ReadFloatArray("CarIdxLapDistPct", _carLapDistPct);
        f.ReadIntArray("CarIdxLap", _carLap, -1);
        f.ReadIntArray("CarIdxLapCompleted", _carLapCompleted, -1);
        f.ReadIntArray("CarIdxPosition", _carPosition);
        f.ReadIntArray("CarIdxClassPosition", _carClassPosition);
        f.ReadFloatArray("CarIdxEstTime", _carEstTime);
        f.ReadFloatArray("CarIdxF2Time", _carF2Time);
        f.ReadFloatArray("CarIdxLastLapTime", _carLastLap);
        f.ReadFloatArray("CarIdxBestLapTime", _carBestLap);
        f.ReadBoolArray("CarIdxOnPitRoad", _carOnPitRoad);
        f.ReadIntArray("CarIdxTrackSurface", _carTrackSurface, -1);
        f.ReadIntArray("CarIdxTireCompound", _carTireCompound, -1);

        bool playerIsSpectator = playerIdx < 0 || playerIdx >= MaxCars
            || (_meta.DriversByIdx.TryGetValue(playerIdx, out var pmeta) && pmeta.IsSpectator == 1);
        int focusIdx = SelectFocus(playerIdx, isOnTrack && !isReplayPlaying, camIdx);
        if (focusIdx != _lastFocusIdx)
        {
            _lastFocusIdx = focusIdx;
            Array.Clear(_hasPrevLapRel);
            Array.Clear(_lapRelHeld);
            heavy = true; // camera switched: rebuild relative immediately
        }

        TrackPitStops();

        // Inputs + in-car electronics (BB / TC / ABS) + live lap delta
        float rawClutch = f.ReadFloat("Clutch", 1f);
        float bb = f.ReadFloat("dcBrakeBias", -1f);
        float tc = f.ReadFloat("dcTractionControl", -1f);
        float absSet = f.ReadFloat("dcABS", -1f);
        bool deltaOk = f.ReadBool("LapDeltaToBestLap_OK");
        float lapDelta = deltaOk ? f.ReadFloat("LapDeltaToBestLap") : 0f;
        double sessionTime = f.ReadDouble("SessionTime");
        float playerSpeedMs = Finite0(f.ReadFloat("Speed"));
        float playerThrottle = Math.Clamp(f.ReadFloat("Throttle"), 0f, 1f);
        float playerBrake = Math.Clamp(f.ReadFloat("Brake"), 0f, 1f);
        float playerSteerRad = f.ReadFloat("SteeringWheelAngle");
        int playerClassId = _meta.DriversByIdx.TryGetValue(playerIdx, out var plMeta) ? plMeta.CarClassId : 0;

        _meta.SessionResultsByNum.TryGetValue(sessionNum, out var yamlResults);
        var recentCorners = isDriving
            ? _cornerTracker.Update(sessionTime, playerIdx, playerClassId, playerSpeedMs, playerBrake, playerThrottle,
                playerSteerRad, lapDistPct, isOnTrack && !onPitRoad, _meta.TrackLengthMeters, _carLapDistPct,
                _carBestLap, _carTrackSurface, _carOnPitRoad, _meta.DriversByIdx, yamlResults)
            : new List<CornerSpeedRecord>();

        var inputs = new InputTelemetry
        {
            Throttle = playerThrottle,
            Brake = playerBrake,
            Clutch = Math.Clamp(1f - rawClutch, 0f, 1f), // irsdk Clutch: 1 = fully engaged (pedal up)
            AbsActive = f.ReadBool("BrakeABSactive"),
            SteeringAngleRad = playerSteerRad,
            SteeringMaxRad = Math.Max(1.0f, f.ReadFloat("SteeringWheelAngleMax", 3.92f)),
            Gear = f.ReadInt("Gear"),
            SpeedMs = playerSpeedMs,
            Rpm = Finite0(f.ReadFloat("RPM")),
            ShiftFirstRpm = _meta.DriverCarSLFirstRpm,
            ShiftOptimalRpm = _meta.DriverCarSLShiftRpm,
            ShiftBlinkRpm = _meta.DriverCarSLBlinkRpm,
            ShiftPct = Math.Clamp(f.ReadFloat("ShiftIndicatorPct"), 0f, 1f),
            BrakeBiasPct = bb > 10f ? bb : 0f,
            TractionControl = tc >= 0f ? (int)Math.Round(tc) : -1,
            AbsSetting = absSet >= 0f ? (int)Math.Round(absSet) : -1,
            LapDeltaToBestSec = lapDelta,
            HasLapDelta = deltaOk,
            RecentCorners = recentCorners
        };

        string sessionType = _meta.SessionTypesByNum.TryGetValue(sessionNum, out var st) ? st : "SESSION";
        bool isRaceSession = sessionType.Contains("RACE", StringComparison.OrdinalIgnoreCase);
        int sessionState = f.ReadInt("SessionState");
        var flags = (SessionFlagMask)f.ReadUInt("SessionFlags");

        // Fuel (player car only — iRacing does not expose opponents' fuel)
        double timeRemain = f.ReadDouble("SessionTimeRemain", double.NaN);
        float tank = _meta.DriverCarFuelMaxLtr * _meta.DriverCarMaxFuelPct;
        var fuelSample = new FuelSample
        {
            FuelLiters = f.ReadFloat("FuelLevel"),
            TankLiters = tank,
            Lap = currentLap,
            LapDistPct = lapDistPct,
            IsOnTrack = isDriving,
            IsOnPitRoad = onPitRoad,
            SessionTime = sessionTime,
            SessionState = sessionState,
            Flags = flags,
            SessionLapsRemain = f.ReadInt("SessionLapsRemainEx", 32767),
            SessionTimeRemain = timeRemain,
            ReferenceLapSec = _meta.DriverCarEstLapTime,
            IsRaceSession = isRaceSession
        };
        var fuel = _fuelTracker.Update(fuelSample, opt.FuelMarginLaps, opt.FuelCalcMode);

        if (heavy)
        {
            if (isRaceSession) ComputeRaceClassPositions(sessionState, sessionNum);
            else Array.Clear(_liveClassPos);

            _standings = BuildStandings(focusIdx, sessionNum, opt.StandingsMaxRows, isRaceSession, sessionState, out _overallSof);
            _relative = BuildRelative(focusIdx, opt.RelativeCarsEachSide, isRaceSession);
        }

        var radar = BuildRadar(f, playerIdx, isDriving);

        int totalLaps = f.ReadInt("SessionLapsTotal");
        if (totalLaps >= 30000 || totalLaps < 0) totalLaps = 0;
        int wetness = f.ReadInt("TrackWetness");

        var state = ResolveState(isReplayPlaying, playerIsSpectator, focusIdx, playerIdx, isOnTrack, isInGarage, onPitRoad);

        return new TelemetrySnapshot
        {
            IsConnected = true,
            IsDemo = false,
            State = state,
            IsOnTrack = isOnTrack,
            IsDriving = isDriving,
            FocusCarIdx = focusIdx,
            PlayerCarIdx = playerIdx,
            TimestampUtc = DateTime.UtcNow,
            Session = new SessionHeaderTelemetry
            {
                TrackName = string.IsNullOrWhiteSpace(_meta.TrackDisplayName) ? "iRacing" : _meta.TrackDisplayName,
                SessionType = sessionType,
                IsRaceSession = isRaceSession,
                IsQualifySession = sessionType.Contains("QUALIFY", StringComparison.OrdinalIgnoreCase),
                SessionState = sessionState,
                // "Lap" belongs to the player; while spectating / in replay the header follows the focus car
                CurrentLap = Math.Max(0, focusIdx >= 0 && focusIdx != playerIdx && focusIdx < _carLap.Length ? _carLap[focusIdx] : currentLap),
                TotalLaps = totalLaps,
                TimeRemainingSeconds = double.IsNaN(timeRemain) || timeRemain >= 600000 ? 0 : Math.Max(0, timeRemain),
                HasTimeLimit = !(double.IsNaN(timeRemain) || timeRemain >= 600000),
                Incidents = f.ReadInt("PlayerCarMyIncidentCount"),
                IncidentLimit = _meta.IncidentLimit,
                OverallSof = _overallSof,
                TrackTempC = f.Has("TrackTempCrew") ? f.ReadFloat("TrackTempCrew") : f.ReadFloat("TrackTemp", float.NaN),
                AirTempC = f.ReadFloat("AirTemp", float.NaN),
                IsWetTrack = wetness >= 2,
                Flags = flags
            },
            Inputs = inputs,
            Fuel = fuel,
            Relative = _relative,
            Standings = _standings,
            Radar = radar,
            Diagnostics = Diagnostics
        };
    }

    /// <summary>Relative follows the player while driving, otherwise the camera car (spectating, replay, garage TV).</summary>
    private int SelectFocus(int playerIdx, bool playerDriving, int camIdx)
    {
        bool playerValid = playerIdx >= 0 && playerIdx < MaxCars;
        if (playerDriving && playerValid) return playerIdx;
        bool camValid = camIdx >= 0 && camIdx < MaxCars
            && _meta.DriversByIdx.TryGetValue(camIdx, out var cm) && cm.CarIsPaceCar != 1 && cm.IsSpectator != 1;
        if (camValid) return camIdx;
        return playerValid ? playerIdx : -1;
    }

    private static ConnectionState ResolveState(bool replay, bool spectator, int focusIdx, int playerIdx,
        bool onTrack, bool inGarage, bool onPitRoad)
    {
        if (replay) return ConnectionState.Replay;
        if (onTrack) return onPitRoad ? ConnectionState.InPits : ConnectionState.OnTrack;
        if (inGarage) return ConnectionState.InGarage;
        if (spectator || (focusIdx >= 0 && focusIdx != playerIdx)) return ConnectionState.Spectating;
        return ConnectionState.InSession;
    }

    private void TrackPitStops()
    {
        // Pit entries, stint start (lap at pit EXIT) and starting class position baseline. The first frame after
        // connect / session change only seeds the pit-road state so cars already in their stall are not counted.
        for (int i = 0; i < MaxCars; i++)
        {
            if (_startClassPos[i] == 0 && _carClassPosition[i] > 0)
                _startClassPos[i] = _carClassPosition[i];

            if (_pitStateSeeded)
            {
                if (_carOnPitRoad[i] && !_prevOnPitRoad[i] && _carLap[i] > 0)
                    _pitStops[i]++;
                // On most tracks S/F is inside the pit lane, so the lap at entry != out-lap: use the lap at exit
                if (!_carOnPitRoad[i] && _prevOnPitRoad[i] && _carLap[i] > 0)
                    _lastPitLap[i] = _carLap[i];
            }
            _prevOnPitRoad[i] = _carOnPitRoad[i];
        }
        _pitStateSeeded = true;
    }

    /// <summary>1-based starting class position: QualifyResultsInfo grid, else results of the last qualifying session.</summary>
    private int GetGridClassPos(int carIdx, int raceSessionNum)
    {
        if (_meta.GridClassPosByIdx.TryGetValue(carIdx, out int grid) && grid > 0)
            return grid;

        for (int s = raceSessionNum - 1; s >= 0; s--)
        {
            if (!_meta.SessionTypesByNum.TryGetValue(s, out var type) ||
                !type.Contains("QUALIFY", StringComparison.OrdinalIgnoreCase))
                continue;
            if (_meta.SessionResultsByNum.TryGetValue(s, out var res) &&
                res.TryGetValue(carIdx, out var r) && r.ClassPosition >= 0)
                return r.ClassPosition + 1;
            return 0;
        }
        return 0;
    }

    /// <summary>
    /// Distance-based race progress (laps + lap fraction). Holds the previous value for a few updates when
    /// CarIdxLap and CarIdxLapDistPct change on different ticks at the start/finish line (prevents ±1 lap flicker).
    /// </summary>
    private double GetRaceProgress(int idx)
    {
        float pct = _carLapDistPct[idx];
        double raw = pct >= 0f && _carLap[idx] >= 0
            ? _carLap[idx] + pct
            : Math.Max(0, _carLapCompleted[idx]) + 1.0 - 0.001;
        double prev = _lastProgress[idx];
        bool nearLine = pct >= 0f && (pct < 0.05f || pct > 0.95f);
        if (prev > 0 && nearLine && Math.Abs(raw - prev) > 0.5 && _progressHold[idx] < 4)
        {
            _progressHold[idx]++;
            return prev;
        }
        _progressHold[idx] = 0;
        _lastProgress[idx] = raw;
        return raw;
    }

    private void ComputeRaceClassPositions(int sessionState, int sessionNum)
    {
        Array.Clear(_liveClassPos);
        var byClass = new Dictionary<int, List<(int Idx, double Progress, int Grid, int Official)>>();

        foreach (var meta in _meta.DriversByIdx.Values)
        {
            int idx = meta.CarIdx;
            if (idx < 0 || idx >= MaxCars || meta.CarIsPaceCar == 1 || meta.IsSpectator == 1) continue;
            if (!byClass.TryGetValue(meta.CarClassId, out var list))
                byClass[meta.CarClassId] = list = new();
            int grid = GetGridClassPos(idx, sessionNum);
            list.Add((idx, GetRaceProgress(idx), grid > 0 ? grid : 999, _carClassPosition[idx] > 0 ? _carClassPosition[idx] : 999));
        }

        foreach (var list in byClass.Values)
        {
            bool hasGrid = list.Exists(c => c.Grid < 999);
            if (sessionState >= SessionStateCheckered)
                list.Sort((a, b) => a.Official != b.Official ? a.Official.CompareTo(b.Official) : b.Progress.CompareTo(a.Progress));
            else if (sessionState < SessionStateRacing && hasGrid)
                list.Sort((a, b) => a.Grid != b.Grid ? a.Grid.CompareTo(b.Grid) : b.Progress.CompareTo(a.Progress));
            else
                list.Sort((a, b) =>
                {
                    int c = b.Progress.CompareTo(a.Progress);
                    if (c != 0) return c;
                    c = a.Grid.CompareTo(b.Grid);
                    return c != 0 ? c : a.Official.CompareTo(b.Official);
                });

            for (int i = 0; i < list.Count; i++)
                _liveClassPos[list[i].Idx] = i + 1;
        }
    }

    private static string DisplayName(YamlDriverMeta meta)
        => !string.IsNullOrWhiteSpace(meta.UserName) ? meta.UserName
            : !string.IsNullOrWhiteSpace(meta.AbbrevName) ? meta.AbbrevName
            : $"Car #{meta.CarNumber}";

    private List<StandingsClassGroup> BuildStandings(int focusIdx, int sessionNum, int maxRows, bool isRaceSession,
        int sessionState, out int overallSof)
    {
        var activeDrivers = new List<StandingsEntry>(MaxCars);
        var knownIRatings = new List<int>(MaxCars);
        Array.Clear(_hasIrDelta);
        _meta.SessionResultsByNum.TryGetValue(sessionNum, out var yamlResults);

        foreach (var meta in _meta.DriversByIdx.Values)
        {
            int idx = meta.CarIdx;
            if (idx < 0 || idx >= MaxCars || meta.CarIsPaceCar == 1 || meta.IsSpectator == 1)
                continue;

            if (meta.IRating > 0) knownIRatings.Add(meta.IRating);

            YamlSessionResult? yRes = null;
            yamlResults?.TryGetValue(idx, out yRes);

            int classPos = isRaceSession && _liveClassPos[idx] > 0
                ? _liveClassPos[idx]
                : _carClassPosition[idx] > 0
                    ? _carClassPosition[idx]
                    : (yRes != null && yRes.ClassPosition >= 0 ? yRes.ClassPosition + 1 : 99);
            int overallPos = _carPosition[idx] > 0
                ? _carPosition[idx]
                : (yRes != null && yRes.Position > 0 ? yRes.Position : 99);

            float bestLap = _carBestLap[idx] > 10f
                ? _carBestLap[idx]
                : (yRes != null && yRes.FastestTime > 10f ? yRes.FastestTime : 0f);
            float lastLap = _carLastLap[idx] > 10f
                ? _carLastLap[idx]
                : (yRes != null && yRes.LastTime > 10f ? yRes.LastTime : 0f);

            var (tireCode, tireColor) = MapTireCompound(_carTireCompound[idx]);
            int stintLaps = _carOnPitRoad[idx] ? 0 : Math.Max(0, _carLap[idx] - _lastPitLap[idx]);
            int startPos = isRaceSession ? GetGridClassPos(idx, sessionNum) : 0;
            if (startPos <= 0) startPos = _startClassPos[idx];
            int posDelta = (startPos > 0 && classPos > 0 && classPos < 99) ? (startPos - classPos) : 0;

            activeDrivers.Add(new StandingsEntry
            {
                CarIdx = idx,
                ClassPosition = classPos,
                OverallPosition = overallPos,
                PosDelta = posDelta,
                CarNumber = meta.CarNumber,
                Brand = meta.Brand,
                DriverName = DisplayName(meta),
                ClassId = meta.CarClassId,
                ClassName = meta.CarClassShortName,
                ClassColorHex = meta.CarClassColorHex,
                LicenseText = meta.LicString,
                LicenseColorHex = meta.LicColorHex,
                IRating = meta.IRating,
                GapToLeaderSeconds = float.IsFinite(_carF2Time[idx]) ? Math.Max(0f, _carF2Time[idx]) : 0f, // NaN never reaches the UI
                LapsCompleted = Math.Max(0, _carLapCompleted[idx]),
                LastLapSeconds = lastLap,
                BestLapSeconds = bestLap,
                TireCode = tireCode,
                TireColorHex = tireColor,
                StintLaps = stintLaps,
                IsPlayer = idx == focusIdx,
                IsOnPitRoad = _carOnPitRoad[idx],
                PitStops = _pitStops[idx]
            });
        }

        overallSof = IRatingEstimator.CalculateSof(knownIRatings);

        var groups = new List<StandingsClassGroup>();
        int focusClassId = _meta.DriversByIdx.TryGetValue(focusIdx, out var pm) ? pm.CarClassId : -1;

        var grouped = activeDrivers
            .GroupBy(d => d.ClassId)
            .OrderByDescending(g => g.Key == focusClassId)
            .ThenBy(g => g.Min(x => x.OverallPosition));

        bool timingStarted = sessionState >= SessionStateRacing;

        foreach (var g in grouped)
        {
            List<StandingsEntry> ordered;
            if (isRaceSession)
            {
                ordered = g.OrderBy(d => d.ClassPosition).ThenBy(d => d.OverallPosition).ToList();
                for (int i = 0; i < ordered.Count; i++)
                    if (ordered[i].ClassPosition == 99) ordered[i].ClassPosition = i + 1;
            }
            else
            {
                // Practice / Qualifying / Warmup: fastest lap first; cars without a time keep official order
                ordered = g
                    .OrderBy(d => d.BestLapSeconds > 10f ? 0 : 1)
                    .ThenBy(d => d.BestLapSeconds > 10f ? d.BestLapSeconds : float.MaxValue)
                    .ThenBy(d => d.ClassPosition)
                    .ToList();
                for (int i = 0; i < ordered.Count; i++)
                    ordered[i].ClassPosition = i + 1;
            }

            // SOF and projected ±iR only over drivers with a known rating
            var known = ordered.Where(x => x.IRating > 0).ToList();
            int classSof = IRatingEstimator.CalculateSof(known.Select(x => x.IRating).ToList());
            int[] deltas = IRatingEstimator.EstimateDeltas(known.Select(x => x.IRating).ToList());
            for (int k = 0; k < known.Count; k++)
            {
                known[k].ProjectedIRDelta = deltas[k];
                known[k].HasIRDelta = isRaceSession && known.Count > 1;
                if (isRaceSession) { _irDelta[known[k].CarIdx] = deltas[k]; _hasIrDelta[known[k].CarIdx] = known.Count > 1; }
            }

            float leaderF2 = ordered[0].GapToLeaderSeconds;
            float leaderBest = ordered[0].BestLapSeconds;

            int bestClassIdx = -1;
            float bestClassLap = float.MaxValue;
            for (int i = 0; i < ordered.Count; i++)
            {
                if (ordered[i].BestLapSeconds > 10f && ordered[i].BestLapSeconds < bestClassLap)
                {
                    bestClassLap = ordered[i].BestLapSeconds;
                    bestClassIdx = i;
                }
            }
            if (bestClassIdx >= 0) ordered[bestClassIdx].IsClassBestLap = true;

            for (int i = 0; i < ordered.Count; i++)
            {
                var e = ordered[i];
                if (i == 0)
                {
                    e.GapToLeaderSeconds = 0f;
                    e.IntervalSeconds = 0f;
                    e.LapsDown = 0;
                    e.HasGap = isRaceSession ? timingStarted : e.BestLapSeconds > 10f;
                }
                else if (isRaceSession)
                {
                    // Distance-based: a car on the leader's lap is never "+1L" just because the leader crossed S/F first
                    int lapDiff = (int)Math.Floor(_lastProgress[ordered[0].CarIdx] - _lastProgress[e.CarIdx] + 1e-6);
                    e.LapsDown = Math.Max(0, lapDiff);
                    float raw = e.GapToLeaderSeconds;
                    e.HasGap = timingStarted && (raw > 0f || e.LapsDown > 0);
                    e.GapToLeaderSeconds = e.HasGap ? Math.Max(0f, raw - leaderF2) : 0f;
                    var prev = ordered[i - 1];
                    // CarIdxF2Time is only refreshed at timing lines, while the order is live; a car that just lost a
                    // place (e.g. in the pits) can briefly carry a smaller gap than the car now ahead. Never show that.
                    if (e.HasGap && prev.HasGap && e.LapsDown == prev.LapsDown && e.GapToLeaderSeconds < prev.GapToLeaderSeconds)
                        e.GapToLeaderSeconds = prev.GapToLeaderSeconds;
                    e.IntervalSeconds = e.HasGap && prev.HasGap ? Math.Max(0f, e.GapToLeaderSeconds - prev.GapToLeaderSeconds) : 0f;
                }
                else
                {
                    e.LapsDown = 0;
                    e.HasGap = e.BestLapSeconds > 10f && leaderBest > 10f;
                    if (e.HasGap)
                    {
                        e.GapToLeaderSeconds = Math.Max(0f, e.BestLapSeconds - leaderBest);
                        float prevBest = ordered[i - 1].BestLapSeconds;
                        e.IntervalSeconds = prevBest > 10f ? Math.Max(0f, e.BestLapSeconds - prevBest) : e.GapToLeaderSeconds;
                    }
                    else
                    {
                        e.GapToLeaderSeconds = 0f;
                        e.IntervalSeconds = 0f;
                    }
                }
            }

            groups.Add(new StandingsClassGroup
            {
                ClassId = g.Key,
                ClassName = ordered[0].ClassName,
                ClassColorHex = ordered[0].ClassColorHex,
                Sof = classSof,
                TotalDrivers = ordered.Count,
                Drivers = SelectStandingsSlice(ordered, maxRows)
            });
        }

        return groups;
    }

    public static List<StandingsEntry> SelectStandingsSlice(List<StandingsEntry> ordered, int maxRows)
    {
        maxRows = Math.Max(1, maxRows);
        if (ordered.Count <= maxRows) return ordered;

        int playerIndex = ordered.FindIndex(d => d.IsPlayer);
        if (playerIndex < 0 || playerIndex < maxRows)
            return ordered.Take(maxRows).ToList();

        // Top 3 + a slice centred on the player
        var result = new List<StandingsEntry>(maxRows);
        int topCount = Math.Max(0, Math.Min(3, maxRows - 3));
        for (int i = 0; i < topCount; i++)
            result.Add(ordered[i]);

        int remaining = maxRows - topCount;
        int start = Math.Clamp(playerIndex - remaining / 2, topCount, ordered.Count - remaining);
        for (int i = start; i < start + remaining && i < ordered.Count; i++)
            result.Add(ordered[i]);

        return result;
    }

    private List<RelativeEntry> BuildRelative(int focusIdx, int eachSide, bool isRaceSession)
    {
        var result = new List<RelativeEntry>();
        if (focusIdx < 0 || focusIdx >= MaxCars) return result;

        float focusPct = _carLapDistPct[focusIdx];
        if (focusPct < 0f) return result;

        float focusClassLap = ClassLap(focusIdx);
        float focusLast = _carLastLap[focusIdx];
        var candidates = new List<RelativeEntry>(MaxCars);

        foreach (var meta in _meta.DriversByIdx.Values)
        {
            int idx = meta.CarIdx;
            if (idx < 0 || idx >= MaxCars || meta.CarIsPaceCar == 1 || meta.IsSpectator == 1)
                continue;

            float pct = _carLapDistPct[idx];
            if (pct < 0f || _carTrackSurface[idx] == -1) continue; // not in world

            bool isFocus = idx == focusIdx;
            float gapSec = 0f;
            bool fromEst = true;
            if (!isFocus)
            {
                var gap = RelativeCalculator.ComputeGap(focusPct, _carEstTime[focusIdx], focusClassLap,
                    pct, _carEstTime[idx], ClassLap(idx));
                gapSec = gap.Seconds;
                fromEst = gap.FromEstTime;
            }

            LapRelation lapRel = LapRelation.SameLap;
            if (!isFocus && isRaceSession)
            {
                // Near the S/F line CarIdxLap and LapDistPct can disagree for a tick: briefly keep the last relation
                var computed = RelativeCalculator.ComputeLapRelation(_carLap[focusIdx], focusPct, _carLap[idx], pct);
                bool nearLine = RelativeCalculator.IsNearLine(pct) || RelativeCalculator.IsNearLine(focusPct);
                lapRel = RelativeCalculator.HoldLapRelation(computed, _prevLapRel[idx], _hasPrevLapRel[idx], nearLine, ref _lapRelHeld[idx]);
                _prevLapRel[idx] = lapRel;
                _hasPrevLapRel[idx] = true;
            }

            float carLast = _carLastLap[idx] > 10f ? _carLastLap[idx] : 0f;
            bool hasPace = !isFocus && carLast > 10f && focusLast > 10f;
            bool isOutLap = !_carOnPitRoad[idx] && _lastPitLap[idx] > 0 && _carLap[idx] == _lastPitLap[idx];

            candidates.Add(new RelativeEntry
            {
                CarIdx = idx,
                ClassPosition = _liveClassPos[idx] > 0 ? _liveClassPos[idx]
                    : _carClassPosition[idx] > 0 ? _carClassPosition[idx] : _carPosition[idx],
                CarNumber = meta.CarNumber,
                Brand = meta.Brand,
                DriverName = DisplayName(meta),
                ClassColorHex = meta.CarClassColorHex,
                LicenseText = meta.LicString,
                LicenseColorHex = meta.LicColorHex,
                IRating = meta.IRating,
                ProjectedIRDelta = _irDelta[idx],
                HasIRDelta = _hasIrDelta[idx],
                GapSeconds = gapSec,
                GapFromEstTime = fromEst,
                LastLapSeconds = carLast,
                PaceDeltaVsPlayerSec = hasPace ? carLast - focusLast : 0f, // + slower than focus car
                HasPaceDelta = hasPace,
                IsPlayer = isFocus,
                IsOnPitRoad = _carOnPitRoad[idx],
                IsOutLap = isOutLap,
                IsOffTrack = _carTrackSurface[idx] == 0,
                LapRelation = lapRel
            });
        }

        var ahead = candidates.Where(c => !c.IsPlayer && c.GapSeconds >= 0f)
            .OrderBy(c => c.GapSeconds).ThenBy(c => c.CarIdx).Take(eachSide).Reverse().ToList();
        var focus = candidates.FirstOrDefault(c => c.IsPlayer);
        var behind = candidates.Where(c => !c.IsPlayer && c.GapSeconds < 0f)
            .OrderByDescending(c => c.GapSeconds).ThenBy(c => c.CarIdx).Take(eachSide).ToList();

        result.AddRange(ahead);
        if (focus != null) result.Add(focus);
        result.AddRange(behind);
        return result;
    }

    private float ClassLap(int idx)
    {
        if (_meta.DriversByIdx.TryGetValue(idx, out var m) && m.CarClassEstLapTime > 1f) return m.CarClassEstLapTime;
        return _meta.DriverCarEstLapTime > 1f ? _meta.DriverCarEstLapTime : 0f;
    }

    /// <summary>Clamps to >= 0 and maps NaN / infinity (possible in SDK data) to 0. Math.Max(0, NaN) is NaN.</summary>
    private static float Finite0(float v) => float.IsFinite(v) && v > 0f ? v : 0f;

    private RadarTelemetry BuildRadar(TelemetryFrame f, int playerIdx, bool isDriving)
    {
        var radar = new RadarTelemetry
        {
            Proximity = isDriving ? (CarProximityState)f.ReadInt("CarLeftRight", 1) : CarProximityState.Off
        };

        if (!isDriving || playerIdx < 0 || playerIdx >= MaxCars) return radar;
        float playerPct = _carLapDistPct[playerIdx];
        float trackLen = _meta.TrackLengthMeters;
        if (playerPct < 0f || trackLen < 400f) return radar; // no reliable distance scale -> side warnings only

        float nearestAhead = 999f;
        float nearestBehind = 999f;

        foreach (var meta in _meta.DriversByIdx.Values)
        {
            int idx = meta.CarIdx;
            if (idx == playerIdx || idx < 0 || idx >= MaxCars || meta.CarIsPaceCar == 1) continue;
            if (_carTrackSurface[idx] <= 0 || _carOnPitRoad[idx]) continue;

            float pct = _carLapDistPct[idx];
            if (pct < 0f) continue;

            float distMeters = RelativeCalculator.WrapPct(pct - playerPct) * trackLen;
            if (distMeters >= 0f && distMeters < nearestAhead) nearestAhead = distMeters;
            if (distMeters < 0f && -distMeters < nearestBehind) nearestBehind = -distMeters;

            if (Math.Abs(distMeters) <= 18f)
            {
                // Lateral position is NOT available from the SDK: only CarLeftRight tells which side is occupied.
                float lat = 0f;
                if (Math.Abs(distMeters) <= 6.5f)
                {
                    if (radar.Proximity is CarProximityState.CarLeft or CarProximityState.TwoCarsLeft) lat = -2.6f;
                    else if (radar.Proximity is CarProximityState.CarRight or CarProximityState.TwoCarsRight) lat = 2.6f;
                    else if (radar.Proximity == CarProximityState.CarLeftRight) lat = (idx % 2 == 0) ? -2.6f : 2.6f;
                }
                radar.Blips.Add(new RadarBlip { OffsetX = lat, OffsetY = distMeters, ColorHex = meta.CarClassColorHex });
            }
        }

        radar.NearestAheadMeters = nearestAhead;
        radar.NearestBehindMeters = nearestBehind;
        return radar;
    }

    private static (string Code, string ColorHex) MapTireCompound(int compound) => compound switch
    {
        0 => ("D", "#CBD5E1"),
        1 => ("W", "#38BDF8"),
        2 => ("S", "#EF4444"),
        3 => ("M", "#EAB308"),
        4 => ("H", "#F8FAFC"),
        _ => ("", "#94A3B8") // unknown: render nothing rather than a made-up "D"
    };
}
