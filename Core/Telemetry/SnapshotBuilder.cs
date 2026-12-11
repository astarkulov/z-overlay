using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using ApexHUD.Core.Diagnostics;
using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.RaceControl.Extraction;
using ApexHUD.Core.Telemetry.Engines;
using ApexHUD.Core.Telemetry.Sdk;
using ApexHUD.Core.Telemetry.TrackMap;

namespace ApexHUD.Core.Telemetry;

public sealed class BuildOptions
{
    public double FuelMarginLaps { get; set; } = 0.5;
    public string FuelCalcMode { get; set; } = "Avg";
    /// <summary>User refuel flow (L/s); 0 = use measured rates only.</summary>
    public float FuelRefuelRateLps { get; set; }
    /// <summary>The series adds a lap after the leader's first crossing past zero in timed races.</summary>
    public bool FuelTimedRaceExtraLap { get; set; }
    /// <summary>Remember refuel flow measured in pit service. Only for live iRacing (recordings and the simulator are not real stops).</summary>
    public bool LearnRefuelRate { get; set; }
    public int RelativeCarsEachSide { get; set; } = 4;
    public int StandingsMaxRows { get; set; } = 10;
    /// <summary>
    /// Standings / relative / race order are rebuilt every N frames (they are displayed at ≤15 Hz).
    /// Fast channels (inputs, fuel, radar) are processed every frame. Tests use 1.
    /// </summary>
    public int HeavyIntervalFrames { get; set; } = 4;
    /// <summary>
    /// Learn the track outline from the player's laps. Only for live iRacing: recordings may be edited or
    /// synthetic, and the simulator does not produce real geometry. A stored map is still shown for any source.
    /// </summary>
    public bool LearnTrackMap { get; set; }
    /// <summary>
    /// Extract Race Control events into <see cref="SnapshotBuilder.Events"/> (05 §5). True only while
    /// <c>RaceControlHost</c> runs; a recording indexer uses its own builder. When false, <c>Build</c> behaves and
    /// allocates exactly as without Race Control (R-01) and the buffer stays empty. When true, every frame also yields
    /// the history events of 05 §4.2 (<c>RaceEventExtractor</c>, TEL-03) and every heavy tick a
    /// <see cref="SnapshotBuilder.LiveSample"/>.
    /// </summary>
    public bool EmitRaceEvents { get; set; }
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
    private readonly LapPaceTracker _paces = new();
    private readonly RadarEngine _radar = new();
    /// <summary>Refuel rates per car (null = none stored or learned).</summary>
    public RefuelRateStore? RefuelRates { get; set; }
    private readonly CornerSpeedTracker _cornerTracker = new();
    private readonly FfbClipTracker _ffbClip = new();
    /// <summary>SteeringWheelTorque_ST: six 360 Hz samples per 60 Hz tick.</summary>
    private readonly float[] _ffbTorque = new float[6];
    private readonly RaceTimingTracker _timing = new();
    private readonly RelativeGapModel _gapModel;

    public SnapshotBuilder() => _gapModel = new RelativeGapModel(_timing);

    private readonly PitStateTracker _pits = new();

    private RaceEventBuffer? _events;

    /// <summary>
    /// Race Control events of the last <see cref="Build"/> call (05 §5): cleared at the start of every <c>Build</c>
    /// (also for a duplicate tick), filled only when <see cref="BuildOptions.EmitRaceEvents"/> is set, read by
    /// <c>TelemetryService</c> after <c>Build</c> on the telemetry thread. Created on first access, so a builder that never
    /// emits events allocates nothing for it.
    /// </summary>
    public RaceEventBuffer Events => _events ??= new RaceEventBuffer();

    /// <summary>Test seam: a builder whose frame buffer holds <paramref name="eventBufferCapacity"/> drafts (overflow tests).</summary>
    internal SnapshotBuilder(int eventBufferCapacity) : this() => _events = new RaceEventBuffer(eventBufferCapacity);

    // Race Control extraction (TEL-03): created on the first Build with EmitRaceEvents, so a builder that never emits
    // allocates nothing for it and runs exactly the phase 2 path.
    private sealed class RaceControlParts(RaceTimingTracker timing, PitStateTracker pits)
    {
        public readonly RaceEventExtractor Extractor = new(timing, pits);
        public readonly LiveRaceSampleBuilder Sample = new();
        public readonly double[] Progress = new double[MaxCars];
        public readonly bool[] ProgressComputed = new bool[MaxCars];
        public readonly int[] FastRepairs = new int[MaxCars];
    }

    private RaceControlParts? _rc;
    private bool _emitting;
    private LiveRaceSample? _liveSample;

    /// <summary>
    /// Source stamp of the extracted events (05 §7.2): generation, connection, playback epoch and history space, set by
    /// <c>TelemetryService</c>. <see cref="RaceEventSource.Replay"/> is replaced per frame by the frame's replay mode
    /// (<see cref="ReplayModeDetector"/>).
    /// </summary>
    public RaceEventSource EventSource { get; set; }

    /// <summary>
    /// Latest <see cref="LiveRaceSample"/> (05 §5), replaced on every heavy tick while <see cref="BuildOptions.EmitRaceEvents"/>
    /// is set; null before the first one. Published with a volatile write; the object is never changed after it.
    /// </summary>
    public LiveRaceSample? LiveSample => Volatile.Read(ref _liveSample);

    /// <summary>Drafts refused by the full frame buffer since this builder was created (05 §5, §7.5).</summary>
    public long RaceEventOverflowTotal { get; private set; }

    /// <summary>Replay mode of the last frame built with <see cref="BuildOptions.EmitRaceEvents"/>.</summary>
    public ReplayMode LastReplayMode { get; private set; }

    /// <summary>The extractor, once Race Control was switched on (tests and diagnostics).</summary>
    internal RaceEventExtractor? Extractor => _rc?.Extractor;

    /// <summary>
    /// Race gap of <paramref name="behind"/> to <paramref name="ahead"/> by the phase 2 rule (<see cref="TimeBehind"/>):
    /// for <c>LiveRaceSampleBuilder</c>, which must not repeat it.
    /// </summary>
    internal TimingQuality LiveTimeBehind(int ahead, int behind, out double seconds)
    {
        var (s, q) = TimeBehind(ahead, behind);
        seconds = q == TimingQuality.Unavailable ? double.NaN : s;
        return q;
    }

    /// <summary>Track map learner owned by the telemetry service (null = no track map). Telemetry thread only.</summary>
    public TrackMapLearner? MapLearner { get; set; }
    private bool _mapLearning;
    private List<TrackMapCar> _mapCars = new();

    // Per-session counters
    private readonly int[] _startClassPos = new int[MaxCars];

    // Which entry each CarIdx belongs to (the team in team racing, otherwise the driver). iRacing reuses a CarIdx
    // when someone leaves and another joins; the newcomer must not inherit the previous car's history. 0 = unknown.
    private readonly long[] _carIdentity = new long[MaxCars];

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
    private bool _overallSofPartial;

    // Diagnostics
    private readonly Stopwatch _sw = new();
    private double _buildMicrosEma;
    private double _buildMicrosMax;
    public PipelineDiagnostics Diagnostics { get; } = new();

    public YamlSessionMeta Meta => _meta;

    // SessionInfo retry state: a version that could not be read or parsed is retried with a growing
    // frame interval (1, 2, 4 … 64 frames) and given up after MaxYamlAttempts; a new version starts over.
    private const int MaxYamlAttempts = 8;
    private int _yamlPendingVersion = int.MinValue;
    private int _yamlAttempts;
    private int _yamlWaitFrames;

    /// <summary>
    /// Feeds the SessionInfo YAML. Parsed only when <paramref name="version"/> changes. Tracks three versions
    /// (see <see cref="PipelineDiagnostics"/>): observed (latest seen), parsed (last parsed OK) and active (in use).
    /// An unreadable or invalid YAML never replaces good metadata and is never marked as processed.
    /// </summary>
    public void UpdateSessionInfo(int version, Func<string> getYaml)
    {
        Diagnostics.YamlObservedVersion = version;
        if (version == _metaVersion) return;

        if (version != _yamlPendingVersion)
        {
            _yamlPendingVersion = version;
            _yamlAttempts = 0;
            _yamlWaitFrames = 0;
        }
        else if (_yamlAttempts >= MaxYamlAttempts) return; // gave up on this version; a new one starts over
        if (_yamlWaitFrames > 0) { _yamlWaitFrames--; return; }

        string yaml = getYaml();
        string? problem = null;
        YamlSessionMeta? parsed = null;
        if (string.IsNullOrWhiteSpace(yaml))
        {
            Diagnostics.YamlTornReads++;
            problem = "SessionInfo unavailable or changed while reading";
        }
        else
        {
            try
            {
                parsed = IRacingYamlParser.Parse(yaml);
                problem = IRacingYamlParser.Validate(yaml, parsed);
            }
            catch (Exception ex)
            {
                problem = "parse error: " + ex.Message;
            }
        }

        if (problem == null && parsed != null)
        {
            ApplyIdentityChanges(parsed, version);
            _meta = parsed;
            _metaVersion = version;
            Diagnostics.YamlParsedVersion = version;
            Diagnostics.YamlActiveVersion = version;
            _yamlAttempts = 0;
            _yamlWaitFrames = 0;
            return;
        }

        _yamlAttempts++;
        _yamlWaitFrames = Math.Min(64, 1 << Math.Min(6, _yamlAttempts - 1));
        if (parsed != null || _yamlAttempts >= 3)
        {
            Diagnostics.YamlParseFailures++;
            Diagnostics.YamlLastError = $"v{version}: {problem}";
            if (_yamlAttempts == 1 || _yamlAttempts >= MaxYamlAttempts)
                Log.Warn("YAML", $"SessionInfo v{version} rejected ({problem}); attempt {_yamlAttempts}/{MaxYamlAttempts}, keeping v{Diagnostics.YamlActiveVersion}");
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
        Array.Clear(_carIdentity);
        _fuelTracker.Reset();
        _cornerTracker.Reset();
        ResetSessionState();
        // Race Control: the open timeline is forgotten without events; the service reports the source change (05 §5)
        _rc?.Extractor.Reset();
    }

    /// <summary>
    /// Per-session state. Fuel statistics are NOT part of it: burn per lap belongs to the car and track, so it
    /// survives practice → qualifying → race of one event (reset on a new event or source).
    /// </summary>
    private void ResetSessionState()
    {
        _paces.Reset();
        _radar.Reset();
        _ffbClip.Reset();
        _timing.Reset();
        _gapModel.Reset();
        _pits.Reset();
        Array.Clear(_startClassPos);
        Array.Clear(_hasPrevLapRel);
        Array.Clear(_lapRelHeld);
        Array.Clear(_irDelta);
        Array.Clear(_hasIrDelta);
        Array.Clear(_liveClassPos);
        Array.Clear(_lastProgress);
        Array.Clear(_progressHold);
        _standings = new List<StandingsClassGroup>();
        _relative = new List<RelativeEntry>();
        _mapCars = new List<TrackMapCar>();
        if (_mapLearning) MapLearner?.ResetLap();
        _mapLearning = false;
        _overallSof = 0;
        _overallSofPartial = false;
        _frameIndex = 0;
        _rc?.Sample.Reset();
    }

    /// <summary>
    /// Builds a snapshot from one frame. Returns null when the frame is a duplicate of the last processed
    /// tick (nothing new to publish).
    /// </summary>
    public TelemetrySnapshot? Build(TelemetryFrame frame, BuildOptions opt)
    {
        _events?.Clear(); // events belong to one Build call; a duplicate tick must not re-deliver the previous frame's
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
        // Race Control (TEL-03): everything below that touches _rc runs only with EmitRaceEvents
        RaceControlParts? rc = null;
        RaceEventSource rcSource = default;
        if (opt.EmitRaceEvents)
        {
            rc = _rc ??= new RaceControlParts(_timing, _pits);
            if (!_emitting)
            {
                // Switched on (again): nothing extracted while off is guessed, and stale refuel fills are dropped
                rc.Extractor.Reset();
                rc.Sample.Reset();
                while (_fuelTracker.TryTakeRefuelObservation(out _)) { }
            }
            LastReplayMode = rc.Sample.Replay.Classify(f);
            rcSource = EventSource with { Replay = LastReplayMode };
        }
        else if (_emitting)
        {
            Volatile.Write(ref _liveSample, null); // switched off: no stale sample stays published
        }
        _emitting = rc != null;

        int sessionNum = f.ReadInt("SessionNum");
        var key = (_meta.SubSessionId, _meta.SessionId, sessionNum);
        if (key != _sessionKey)
        {
            // The old timeline ends with the old session's laps and positions (arrays still hold the last frame)
            rc?.Extractor.OnSessionChanging(Events, in rcSource, _carPosition, _carClassPosition);
            bool newEvent = key.Item1 != _sessionKey.Sub || key.Item2 != _sessionKey.Sess;
            if (newEvent)
            {
                _fuelTracker.Reset();
                _cornerTracker.Reset(); // the reference lap belongs to the car and track of one event
            }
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
        _paces.Update(_carLastLap);
        f.ReadFloatArray("CarIdxBestLapTime", _carBestLap);
        f.ReadBoolArray("CarIdxOnPitRoad", _carOnPitRoad);
        f.ReadIntArray("CarIdxTrackSurface", _carTrackSurface, -1);
        f.ReadIntArray("CarIdxTireCompound", _carTireCompound, -1);
        double sessionTime = f.ReadDouble("SessionTime");
        _timing.Update(sessionTime, _carLap, _carLapDistPct, _carTrackSurface);
        LearnClassProfiles();
        var pitInputs = new PlayerPitInputs(playerIdx, isInGarage, f.ReadBool("PitstopActive"), f.ReadFloat("PlayerCarTowTime"),
            f.Has("PlayerCarInPitStall") ? f.ReadBool("PlayerCarInPitStall") : null);
        if (rc == null)
        {
            _pits.Update(sessionTime, _carTrackSurface, _carOnPitRoad, _carLap, _carLapDistPct, _meta.TrackLengthMeters, pitInputs);
        }
        else
        {
            // Same phases and counters; the visit transitions go to the extractor's scratch buffer (PIT-01)
            _pits.Update(sessionTime, _carTrackSurface, _carOnPitRoad, _carLap, _carLapDistPct, _meta.TrackLengthMeters, pitInputs,
                rc.Extractor.PitScratch, sessionNum);
            rc.Sample.TrackPhases(sessionTime, _pits, playerIdx, isInGarage);
        }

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

        SeedStartPositions();

        // Inputs + in-car electronics (BB / TC / ABS) + live lap delta
        float rawClutch = f.ReadFloat("Clutch", 1f);
        float bb = f.ReadFloat("dcBrakeBias", -1f);
        float tc = f.ReadFloat("dcTractionControl", -1f);
        float absSet = f.ReadFloat("dcABS", -1f);
        bool deltaOk = f.ReadBool("LapDeltaToBestLap_OK");
        float lapDelta = deltaOk ? f.ReadFloat("LapDeltaToBestLap") : 0f;
        float playerSpeedMs = Finite0(f.ReadFloat("Speed"));
        float playerThrottle = Math.Clamp(f.ReadFloat("Throttle"), 0f, 1f);
        float playerBrake = Math.Clamp(f.ReadFloat("Brake"), 0f, 1f);
        float playerSteerRad = f.ReadFloat("SteeringWheelAngle");

        // Corner minimum speeds: own laps only, real Speed channel. A pass counts as comparable on the racing
        // surface only — not off track, not on pit road, not under a yellow or a caution.
        const SessionFlagMask yellowMask = SessionFlagMask.Yellow | SessionFlagMask.YellowWaving | SessionFlagMask.Caution | SessionFlagMask.CautionWaving;
        int playerSurface = f.ReadInt("PlayerTrackSurface", int.MinValue);
        if (playerSurface == int.MinValue) playerSurface = playerIdx is >= 0 and < MaxCars ? _carTrackSurface[playerIdx] : -1;
        bool cornerClean = playerSurface == 3 && !onPitRoad
            && ((SessionFlagMask)f.ReadUInt("SessionFlags") & yellowMask) == 0;
        var recentCorners = _cornerTracker.Update(sessionTime, lapDistPct, f.ReadFloat("Speed", float.NaN), isDriving, cornerClean,
            _meta.TrackLengthMeters);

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

        // FFB clipping (read-only SDK channels): 360 Hz shaft torque against the user's max force, else the 60 Hz percent
        float ffbFrac = f.ReadFloatArray("SteeringWheelTorque_ST", _ffbTorque, float.NaN)
            ? FfbClipTracker.ClippedFraction(_ffbTorque, f.ReadFloat("SteeringWheelMaxForceNm", float.NaN))
            : float.NaN;
        bool ffbHighRate = !float.IsNaN(ffbFrac);
        if (!ffbHighRate && f.Has("SteeringWheelPctTorqueSign"))
            ffbFrac = FfbClipTracker.ClippedFraction(f.ReadFloat("SteeringWheelPctTorqueSign", float.NaN));
        var ffbClip = _ffbClip.Update(sessionTime, lapDistPct, isDriving, ffbFrac, ffbHighRate);

        string sessionType = _meta.SessionTypesByNum.TryGetValue(sessionNum, out var st) ? st : "SESSION";
        bool isRaceSession = sessionType.Contains("RACE", StringComparison.OrdinalIgnoreCase);
        int sessionState = f.ReadInt("SessionState");
        var flags = (SessionFlagMask)f.ReadUInt("SessionFlags");

        // Fuel (player car only — iRacing does not expose opponents' fuel)
        double timeRemain = f.ReadDouble("SessionTimeRemain", double.NaN);
        // Allowed tank = physical × series restriction; verified on 319 real recordings (never exceeded, reached in 165)
        float tank = _meta.DriverCarFuelMaxLtr * _meta.DriverCarMaxFuelPct;
        var fuelSample = new FuelSample
        {
            FuelLiters = f.ReadFloat("FuelLevel"),
            TankLiters = tank,
            Lap = currentLap,
            LapDistPct = lapDistPct,
            IsOnTrack = isDriving,
            IsOnPitRoad = onPitRoad,
            PitServiceActive = f.ReadBool("PitstopActive"),
            SessionTime = sessionTime,
            SessionNum = sessionNum,
            SessionState = sessionState,
            Flags = flags,
            SessionLapsRemain = f.ReadInt("SessionLapsRemainEx", 32767),
            SessionTimeRemain = timeRemain,
            ReferenceLapSec = ClassLap(playerIdx),
            IsRaceSession = isRaceSession
        };
        if (isRaceSession && !playerIsSpectator) FillRaceLeader(ref fuelSample, playerIdx);
        if (!isRaceSession && !playerIsSpectator) FillRacePlan(ref fuelSample, sessionNum, playerIdx);
        string carPath = playerIdx >= 0 && _meta.DriversByIdx.TryGetValue(playerIdx, out var carMeta) ? carMeta.CarPath : "";
        var fuel = _fuelTracker.Update(fuelSample, new FuelOptions(opt.FuelMarginLaps, opt.FuelCalcMode, opt.FuelRefuelRateLps,
            StoredRefuelRate(carPath), opt.FuelTimedRaceExtraLap));
        fuel.PhysicalTankLiters = _meta.DriverCarFuelMaxLtr;
        if (_fuelTracker.TakeNewRefuelMeasurement(out float measuredRate))
        {
            Log.Info("Fuel", $"Refuel flow measured: {measuredRate:0.00} L/s");
            if (opt.LearnRefuelRate) RefuelRates?.Record(carPath, measuredRate);
        }

        if (rc != null)
        {
            var events = Events;
            rc.Extractor.Extract(new ExtractionFrame
            {
                SessionTime = sessionTime,
                SessionNum = sessionNum,
                SessionState = sessionState,
                SessionFlags = (uint)flags,
                IsRaceSession = isRaceSession,
                PlayerCarIdx = playerIdx,
                LapCompleted = _carLapCompleted,
                TrackSurface = _carTrackSurface,
                LapDistPct = _carLapDistPct,
                LastLapTime = _carLastLap,
                Position = _carPosition,
                ClassPosition = _carClassPosition,
            }, _meta, _metaVersion != int.MinValue, _metaVersion, _fuelTracker, events, in rcSource);
            RaceEventOverflowTotal += events.OverflowCount;
        }

        if (heavy)
        {
            if (isRaceSession) ComputeRaceClassPositions(sessionState, sessionNum);
            else Array.Clear(_liveClassPos);

            _standings = BuildStandings(focusIdx, sessionNum, opt.StandingsMaxRows, isRaceSession, sessionState, out _overallSof, out _overallSofPartial);
            _relative = BuildRelative(focusIdx, opt.RelativeCarsEachSide, isRaceSession);
            if (MapLearner != null) _mapCars = BuildTrackMapCars(focusIdx, isRaceSession);

            if (rc != null)
                Volatile.Write(ref _liveSample, BuildLiveSample(rc, f, sessionTime, sessionNum, sessionType, sessionState, (uint)flags,
                    isRaceSession, timeRemain, camIdx, playerIsSpectator ? null : fuel, in rcSource));
        }
        UpdateTrackMap(f, opt, sessionTime, lapDistPct, currentLap, isOnTrack, isDriving, onPitRoad);

        var radar = BuildRadar(f, playerIdx, isDriving, onPitRoad, sessionTime);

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
            SessionTimeSeconds = sessionTime,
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
                OverallSofIsPartial = _overallSofPartial,
                IsOfficial = _meta.IsOfficial,
                TrackTempC = f.Has("TrackTempCrew") ? f.ReadFloat("TrackTempCrew") : f.ReadFloat("TrackTemp", float.NaN),
                AirTempC = f.ReadFloat("AirTemp", float.NaN),
                IsWetTrack = wetness >= 2,
                PlayerCarPath = carPath,
                PlayerCarName = playerIdx >= 0 && _meta.DriversByIdx.TryGetValue(playerIdx, out var carName) ? carName.CarScreenName : "",
                Flags = flags
            },
            Inputs = inputs,
            FfbClip = ffbClip,
            Fuel = fuel,
            Relative = _relative,
            Standings = _standings,
            Radar = radar,
            TrackMap = MapLearner?.Map,
            TrackMapStatus = MapLearner == null ? ""
                : MapLearner.Map != null ? ""
                : opt.LearnTrackMap ? MapLearner.StatusText
                : "No map for this track yet. It is learned from your own clean laps in live iRacing.",
            TrackMapCars = _mapCars,
            Diagnostics = Diagnostics
        };
    }

    /// <summary>
    /// Feeds the player's own samples to the map learner while driving live (never other cars, replays or
    /// spectating: only the player's car has speed and heading channels). A stored map is shown for any source.
    /// </summary>
    private void UpdateTrackMap(TelemetryFrame f, BuildOptions opt, double sessionTime, float lapDistPct, int lap,
        bool isOnTrack, bool isDriving, bool onPitRoad)
    {
        var learner = MapLearner;
        if (learner == null) return;
        learner.SetTrack(_meta.TrackId, _meta.TrackConfigName, _meta.TrackLengthMeters);
        if (opt.LearnTrackMap && isDriving)
        {
            learner.Add(new TrackMapSample
            {
                SessionTime = sessionTime,
                LapDistPct = lapDistPct,
                Lap = lap,
                Speed = f.ReadFloat("Speed"),
                YawNorth = f.ReadFloat("YawNorth"),
                VelocityX = f.Has("VelocityX") ? f.ReadFloat("VelocityX") : float.NaN,
                VelocityY = f.Has("VelocityY") ? f.ReadFloat("VelocityY") : float.NaN,
                Pitch = f.Has("Pitch") ? f.ReadFloat("Pitch") : float.NaN,
                OnPitRoad = onPitRoad,
                TrackSurface = f.ReadInt("PlayerTrackSurface", -1),
                IsOnTrack = isOnTrack,
                TowTime = f.ReadFloat("PlayerCarTowTime")
            });
            _mapLearning = true;
        }
        else if (_mapLearning)
        {
            learner.ResetLap(); // left the car / replay / source changed: the lap in progress is not usable
            _mapLearning = false;
        }
    }

    /// <summary>Cars in the world for the track map, placed by lap fraction (pace car and spectators excluded).</summary>
    private List<TrackMapCar> BuildTrackMapCars(int focusIdx, bool isRaceSession)
    {
        var list = new List<TrackMapCar>(MaxCars);
        bool focusValid = focusIdx >= 0 && focusIdx < MaxCars && _carLapDistPct[focusIdx] >= 0f;
        foreach (var meta in _meta.DriversByIdx.Values)
        {
            int idx = meta.CarIdx;
            if (idx < 0 || idx >= MaxCars || meta.CarIsPaceCar == 1 || meta.IsSpectator == 1) continue;
            float pct = _carLapDistPct[idx];
            if (pct < 0f || _carTrackSurface[idx] == -1) continue;
            int classPos = isRaceSession && _liveClassPos[idx] > 0 ? _liveClassPos[idx] : _carClassPosition[idx];
            int rel = 0;
            if (isRaceSession && focusValid && idx != focusIdx)
                rel = (int)RelativeCalculator.ComputeLapRelation(_carLap[focusIdx], _carLapDistPct[focusIdx], _carLap[idx], pct);
            list.Add(new TrackMapCar
            {
                CarIdx = idx,
                LapDistPct = pct,
                ClassColorHex = meta.CarClassColorHex,
                IsPlayer = idx == focusIdx,
                IsLeader = classPos == 1,
                IsOnPitRoad = _carOnPitRoad[idx],
                LapRelation = Math.Sign(rel)
            });
        }
        return list;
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

    /// <summary>Starting-position fallback (no grid in SessionInfo): the first class position iRacing reports.</summary>
    private void SeedStartPositions()
    {
        for (int i = 0; i < MaxCars; i++)
            if (_startClassPos[i] == 0 && _carClassPosition[i] > 0)
                _startClassPos[i] = _carClassPosition[i];
    }

    /// <summary>
    /// Entry identity of a SessionInfo driver row: the team in team racing (a driver swap keeps the car's history),
    /// otherwise the driver. AI and rows without IDs fall back to name + car number (only compared, never logged).
    /// </summary>
    internal static long IdentityOf(YamlDriverMeta d, bool teamRacing)
    {
        if (teamRacing && d.TeamId > 0) return (1L << 40) | (uint)d.TeamId;
        if (d.UserId > 0 && !d.IsAi) return (2L << 40) | (uint)d.UserId;
        return (3L << 40) | (uint)StringComparer.Ordinal.GetHashCode(d.UserName + "\u0001" + d.CarNumber);
    }

    /// <summary>
    /// Called with every accepted SessionInfo before it replaces the current one: a CarIdx that now belongs to a
    /// different entry loses everything accumulated for the previous one (timing, pit history, start position).
    /// A different event (subsession / session id) is not compared: its state is reset by the session key anyway.
    /// While Race Control extracts events, every row also goes to the extractor with the same identity
    /// (<c>EntryRegistered</c>, <c>EntryIdentityChanged</c>, <c>DriverChanged</c>; 05 §5).
    /// </summary>
    private void ApplyIdentityChanges(YamlSessionMeta next, int version)
    {
        bool sameEvent = _meta.SubSessionId == next.SubSessionId && _meta.SessionId == next.SessionId;
        var extractor = _emitting ? _rc?.Extractor : null;
        foreach (var d in next.DriversByIdx.Values)
        {
            int i = d.CarIdx;
            if ((uint)i >= MaxCars) continue;
            long id = IdentityOf(d, next.IsTeamRacing);
            extractor?.OnSessionInfoRow(d, id, sameEvent, next.IsTeamRacing, version);
            long old = _carIdentity[i];
            _carIdentity[i] = id;
            if (!sameEvent || old == 0 || old == id) continue;
            ResetCarState(i);
            Diagnostics.CarIdxReassignments++;
            Log.Info("Session", $"CarIdx {i} now belongs to another entry: its timing, pit and position history was reset");
        }
        extractor?.OnSessionInfoApplied();
    }

    /// <summary>Forgets everything accumulated about one car.</summary>
    private void ResetCarState(int i)
    {
        _timing.ResetCar(i);
        _pits.ResetCar(i);
        _paces.ResetCar(i);
        _startClassPos[i] = 0;
        _liveClassPos[i] = 0;
        _lastProgress[i] = 0;
        _progressHold[i] = 0;
        _irDelta[i] = 0;
        _hasIrDelta[i] = false;
        _hasPrevLapRel[i] = false;
        _lapRelHeld[i] = 0;
        _rc?.Sample.ResetCar(i);
    }

    /// <summary>
    /// <see cref="LiveRaceSample"/> of this heavy tick (TEL-03). Progress and class order are those just computed for the
    /// race order (<see cref="GetRaceProgress"/>, <see cref="ComputeRaceClassPositions"/>); outside a race the timing
    /// tracker's progress is used as is, and there is no race order.
    /// </summary>
    private LiveRaceSample BuildLiveSample(RaceControlParts rc, TelemetryFrame f, double sessionTime, int sessionNum,
        string sessionType, int sessionState, uint flags, bool isRaceSession, double timeRemain, int camIdx,
        FuelTelemetry? fuel, in RaceEventSource source)
    {
        for (int i = 0; i < MaxCars; i++)
        {
            if (isRaceSession)
            {
                rc.Progress[i] = _lastProgress[i];
                rc.ProgressComputed[i] = true;
            }
            else
            {
                rc.ProgressComputed[i] = _timing.TryProgress(i, out double p, out _);
                rc.Progress[i] = rc.ProgressComputed[i] ? p : double.NaN;
            }
        }
        bool hasRepairs = f.ReadIntArray("CarIdxFastRepairsUsed", rc.FastRepairs, -1);
        return rc.Sample.Build(new LiveSampleFrame
        {
            SessionTime = sessionTime,
            SessionNum = sessionNum,
            SessionType = _meta.SessionTypesByNum.ContainsKey(sessionNum) ? sessionType : "",
            SessionState = sessionState,
            SessionFlags = flags,
            IsRaceSession = isRaceSession,
            TimeRemain = timeRemain,
            LapsRemain = f.ReadInt("SessionLapsRemainEx", 32767),
            CameraCarIdx = camIdx,
            LapDistPct = _carLapDistPct,
            LapCompleted = _carLapCompleted,
            Position = _carPosition,
            ClassPosition = _carClassPosition,
            LastLapTime = _carLastLap,
            BestLapTime = _carBestLap,
            OnPitRoad = _carOnPitRoad,
            TrackSurface = _carTrackSurface,
            TireCompound = _carTireCompound,
            FastRepairsUsed = hasRepairs ? rc.FastRepairs : ReadOnlySpan<int>.Empty,
            RaceProgress = rc.Progress,
            ProgressComputed = rc.ProgressComputed,
            LiveClassPosition = _liveClassPos,
        }, _meta, this, _pits, fuel, LastReplayMode, in source);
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
        // Cars moving in the world: the timing tracker's continuous progress (S/F glitches already bridged), so the
        // order and the measured gaps use exactly the same positions.
        if (_timing.TryProgress(idx, out double tracked, out _))
        {
            _progressHold[idx] = 0;
            _lastProgress[idx] = tracked;
            return tracked;
        }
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

    internal static string DisplayName(YamlDriverMeta meta)
        => !string.IsNullOrWhiteSpace(meta.UserName) ? meta.UserName
            : !string.IsNullOrWhiteSpace(meta.AbbrevName) ? meta.AbbrevName
            : $"Car #{meta.CarNumber}";

    private List<StandingsClassGroup> BuildStandings(int focusIdx, int sessionNum, int maxRows, bool isRaceSession,
        int sessionState, out int overallSof, out bool overallSofPartial)
    {
        var activeDrivers = new List<StandingsEntry>(MaxCars);
        var knownIRatings = new List<int>(MaxCars);
        var aiCars = new HashSet<int>();
        Array.Clear(_hasIrDelta);
        _meta.SessionResultsByNum.TryGetValue(sessionNum, out var yamlResults);

        foreach (var meta in _meta.DriversByIdx.Values)
        {
            int idx = meta.CarIdx;
            if (idx < 0 || idx >= MaxCars || meta.CarIsPaceCar == 1 || meta.IsSpectator == 1)
                continue;

            if (meta.IRating > 0) knownIRatings.Add(meta.IRating);
            if (meta.IsAi) aiCars.Add(idx);

            YamlSessionResult? yRes = null;
            yamlResults?.TryGetValue(idx, out yRes);

            int officialClassPos = _carClassPosition[idx] > 0
                ? _carClassPosition[idx]
                : (yRes != null && yRes.ClassPosition >= 0 ? yRes.ClassPosition + 1 : 0);
            bool positionIsLive = isRaceSession && _liveClassPos[idx] > 0
                && sessionState >= SessionStateRacing && sessionState < SessionStateCheckered;
            int classPos = isRaceSession && _liveClassPos[idx] > 0
                ? _liveClassPos[idx]
                : officialClassPos > 0 ? officialClassPos : 99;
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
            int stintLaps = _pits.InPits(idx) ? 0 : Math.Max(0, _carLap[idx] - _pits.StintStartLap(idx));
            int startPos = isRaceSession ? GetGridClassPos(idx, sessionNum) : 0;
            if (startPos <= 0) startPos = _startClassPos[idx];
            int posDelta = (startPos > 0 && classPos > 0 && classPos < 99) ? (startPos - classPos) : 0;

            activeDrivers.Add(new StandingsEntry
            {
                CarIdx = idx,
                ClassPosition = classPos,
                OfficialClassPosition = officialClassPos,
                PositionIsLive = positionIsLive,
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
                LapsCompleted = Math.Max(0, _carLapCompleted[idx]),
                LastLapSeconds = lastLap,
                BestLapSeconds = bestLap,
                TireCode = tireCode,
                TireColorHex = tireColor,
                StintLaps = stintLaps,
                IsPlayer = idx == focusIdx,
                IsOnPitRoad = _carOnPitRoad[idx],
                PitStops = _pits.Stops(idx),
                DriveThroughs = _pits.DriveThroughs(idx),
                TowsOrResets = _pits.TowsOrResets(idx),
                PitPhase = _pits.Phase(idx),
                LastPitVisit = _pits.LastVisit(idx),
                LastStopSeconds = (float)_pits.LastStopSeconds(idx)
            });
        }

        overallSof = IRatingEstimator.CalculateSof(knownIRatings);
        overallSofPartial = knownIRatings.Count > 0 && knownIRatings.Count < activeDrivers.Count;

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

            // SOF over the drivers with a known rating (flagged partial when some are unknown). The projected ±iR
            // needs the whole field: dropping unknown drivers would change everyone's expected score, so it is shown
            // only when iRacing will actually rate this race and every rating is known.
            var known = ordered.Where(x => x.IRating > 0).ToList();
            int classSof = IRatingEstimator.CalculateSof(known.Select(x => x.IRating).ToList());
            string? irNote = IRatingProjectionBlocker(isRaceSession, ordered, known.Count, aiCars);
            if (irNote == null)
            {
                int[] deltas = IRatingEstimator.EstimateDeltas(ordered.Select(x => x.IRating).ToList());
                for (int k = 0; k < ordered.Count; k++)
                {
                    ordered[k].ProjectedIRDelta = deltas[k];
                    ordered[k].HasIRDelta = true;
                    _irDelta[ordered[k].CarIdx] = deltas[k];
                    _hasIrDelta[ordered[k].CarIdx] = true;
                }
            }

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
                    e.IntervalLaps = 0;
                    e.HasGap = isRaceSession ? timingStarted : e.BestLapSeconds > 10f;
                    e.GapQuality = e.IntervalQuality = e.HasGap ? TimingQuality.Measured : TimingQuality.Unavailable;
                }
                else if (isRaceSession)
                {
                    var leader = ordered[0];
                    var prev = ordered[i - 1];
                    // Distance-based: a car on the leader's lap is never "+1L" just because the leader crossed S/F first
                    e.LapsDown = LapsBehind(leader.CarIdx, e.CarIdx);
                    e.IntervalLaps = LapsBehind(prev.CarIdx, e.CarIdx);
                    if (timingStarted)
                    {
                        (e.GapToLeaderSeconds, e.GapQuality) = TimeBehind(leader.CarIdx, e.CarIdx);
                        (e.IntervalSeconds, e.IntervalQuality) = TimeBehind(prev.CarIdx, e.CarIdx);
                    }
                    else
                    {
                        e.GapToLeaderSeconds = e.IntervalSeconds = 0f;
                        e.GapQuality = e.IntervalQuality = TimingQuality.Unavailable;
                    }
                    e.HasGap = e.GapQuality != TimingQuality.Unavailable || (timingStarted && e.LapsDown > 0);
                }
                else
                {
                    // Practice / qualifying: difference of best laps — both are completed, timed laps
                    e.LapsDown = 0;
                    e.IntervalLaps = 0;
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
                    e.GapQuality = e.IntervalQuality = e.HasGap ? TimingQuality.Measured : TimingQuality.Unavailable;
                }
            }

            groups.Add(new StandingsClassGroup
            {
                ClassId = g.Key,
                ClassName = ordered[0].ClassName,
                ClassColorHex = ordered[0].ClassColorHex,
                Sof = classSof,
                SofIsPartial = known.Count > 0 && known.Count < ordered.Count,
                IRatingNote = irNote,
                TotalDrivers = ordered.Count,
                Drivers = SelectStandingsSlice(ordered, maxRows)
            });
        }

        return groups;
    }

    /// <summary>
    /// Why a projected iRating change must not be shown for a class (null = it may be shown, as a projection).
    /// iRacing rates only official race events; a field with unknown ratings or AI cannot be projected.
    /// </summary>
    private string? IRatingProjectionBlocker(bool isRaceSession, List<StandingsEntry> classField, int knownRatings, HashSet<int> aiCars)
    {
        if (!isRaceSession) return "not a race session";
        if (!_meta.IsOfficial) return "unofficial session: iRating does not change";
        if (!string.Equals(_meta.EventType, "Race", StringComparison.OrdinalIgnoreCase)) return $"event type '{_meta.EventType}' is not rated";
        if (classField.Count < 2) return "only one driver in the class";
        if (classField.Exists(d => aiCars.Contains(d.CarIdx))) return "AI drivers in the class";
        if (knownRatings < classField.Count) return $"iRating unknown for {classField.Count - knownRatings} of {classField.Count} drivers";
        return null;
    }

    /// <summary>Whole laps <paramref name="behind"/> is behind <paramref name="ahead"/> by race progress (distance).</summary>
    private int LapsBehind(int ahead, int behind)
        => Math.Max(0, (int)Math.Floor(_lastProgress[ahead] - _lastProgress[behind] + 1e-6));

    /// <summary>
    /// Race gap of <paramref name="behind"/> to <paramref name="ahead"/>. Measured: seconds since the car ahead was
    /// where the car behind is now (timing tracker). Otherwise iRacing's CarIdxF2Time difference — each value is
    /// refreshed when that car crosses a timing line, so the two may describe different moments: Estimated.
    /// A difference that contradicts the order is not shown at all (the old code clamped it, which hid the problem).
    /// </summary>
    private (float Seconds, TimingQuality Quality) TimeBehind(int ahead, int behind)
    {
        if (_timing.TryTimeBehind(ahead, behind, out double seconds))
            return ((float)seconds, TimingQuality.Measured);
        float fa = _carF2Time[ahead], fb = _carF2Time[behind];
        if (float.IsFinite(fa) && float.IsFinite(fb) && fb > 0f && fb >= fa)
            return (fb - fa, TimingQuality.Estimated);
        return (0f, TimingQuality.Unavailable);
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

        var focusCar = GapCarOf(focusIdx);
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
            // Physical order: wrapped distance along the lap, + = ahead of the focus car on track. The interval is a
            // separate prediction: how long the trailing car needs to reach where the leading car is now.
            float offset = isFocus ? 0f : RelativeCalculator.WrapPct(pct - focusPct);
            var gap = default(RelativeGap);
            if (!isFocus)
            {
                var other = GapCarOf(idx);
                gap = offset >= 0f
                    ? _gapModel.Predict(focusCar, other, offset)   // the focus car trails the car ahead
                    : _gapModel.Predict(other, focusCar, -offset); // the car behind trails the focus car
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
            bool isOutLap = _pits.StintFromPit(idx) && !_pits.InPits(idx) && _carLap[idx] == _pits.StintStartLap(idx);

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
                GapSeconds = offset >= 0f ? gap.Seconds : -gap.Seconds,
                GapSource = gap.Source,
                GapRough = gap.Rough,
                TrackOffsetPct = offset,
                LastLapSeconds = carLast,
                PaceDeltaVsPlayerSec = hasPace ? carLast - focusLast : 0f, // + slower than focus car
                HasPaceDelta = hasPace,
                IsPlayer = isFocus,
                IsOnPitRoad = _carOnPitRoad[idx],
                IsOutLap = isOutLap,
                IsOffTrack = _carTrackSurface[idx] == 0,
                PitPhase = _pits.Phase(idx),
                LapRelation = lapRel
            });
        }

        // Rows in physical order (nearest cars on each side by distance), not by the predicted interval: in multiclass
        // traffic a faster car further behind can need less time to reach the focus car than a slower one closer to it.
        var ahead = candidates.Where(c => !c.IsPlayer && c.TrackOffsetPct >= 0f)
            .OrderBy(c => c.TrackOffsetPct).ThenBy(c => c.CarIdx).Take(eachSide).Reverse().ToList();
        var focus = candidates.FirstOrDefault(c => c.IsPlayer);
        var behind = candidates.Where(c => !c.IsPlayer && c.TrackOffsetPct < 0f)
            .OrderByDescending(c => c.TrackOffsetPct).ThenBy(c => c.CarIdx).Take(eachSide).ToList();

        result.AddRange(ahead);
        if (focus != null) result.Add(focus);
        result.AddRange(behind);
        return result;
    }

    private string _storedRateCar = "\u0000";
    private float _storedRate;

    /// <summary>Stored refuel rate of the player's car (looked up once per car, not per frame).</summary>
    private float StoredRefuelRate(string carPath)
    {
        if (RefuelRates == null) return 0f;
        if (!string.Equals(carPath, _storedRateCar, StringComparison.Ordinal))
        {
            _storedRateCar = carPath;
            _storedRate = RefuelRates.Get(carPath);
        }
        return _storedRate;
    }

    /// <summary>
    /// The overall race leader for the race-end prediction: the car with the most race progress (laps completed +
    /// lap fraction) among cars in the world — every class, because the overall leader's finish ends the race for
    /// all of them. Its pace: its recent timed laps, else its class reference lap ±3 %.
    /// </summary>
    private void FillRaceLeader(ref FuelSample s, int playerIdx)
    {
        int leader = -1;
        double best = double.MinValue;
        foreach (var d in _meta.DriversByIdx.Values)
        {
            int i = d.CarIdx;
            if ((uint)i >= MaxCars || d.CarIsPaceCar == 1 || d.IsSpectator == 1) continue;
            float pct = _carLapDistPct[i];
            if (pct < 0f || _carTrackSurface[i] < 0) continue;
            int done = _carLapCompleted[i] >= 0 ? _carLapCompleted[i] : _carLap[i] - 1;
            if (done < 0) continue;
            double progress = done + (double)pct;
            if (progress > best) { best = progress; leader = i; }
        }
        if (leader < 0) return;
        s.HasLeader = true;
        s.LeaderIsPlayer = leader == playerIdx;
        s.LeaderLapDistPct = _carLapDistPct[leader];
        if (_paces.TryGetPace(leader, out float lo, out _, out float hi))
        {
            s.LeaderLapSecLo = lo;
            s.LeaderLapSecHi = hi;
        }
        else
        {
            float est = ClassLap(leader);
            if (est > 10f) { s.LeaderLapSecLo = est * 0.97f; s.LeaderLapSecHi = est * 1.03f; }
        }
    }

    /// <summary>The event's race session after this one, for the practice planner.</summary>
    private void FillRacePlan(ref FuelSample s, int sessionNum, int playerIdx)
    {
        int race = int.MaxValue;
        foreach (var kv in _meta.SessionTypesByNum)
            if (kv.Key > sessionNum && kv.Key < race && kv.Value.Contains("RACE", StringComparison.OrdinalIgnoreCase)) race = kv.Key;
        if (race == int.MaxValue) return;
        s.PlanRaceLaps = _meta.SessionLapsByNum.TryGetValue(race, out int laps) ? laps : 0;
        s.PlanRaceSeconds = s.PlanRaceLaps > 0 ? 0 : _meta.SessionTimeSecByNum.TryGetValue(race, out double sec) ? sec : 0;
        // The overall leader may be a faster class: its reference lap against ours
        float own = ClassLap(playerIdx), fastest = own;
        foreach (var d in _meta.DriversByIdx.Values)
            if (d.CarIsPaceCar != 1 && d.IsSpectator != 1 && d.CarClassEstLapTime > 10f) fastest = Math.Min(fastest, d.CarClassEstLapTime);
        s.PlanLeaderLapRatio = own > 10f && fastest > 10f ? Math.Clamp(fastest / own, 0.3f, 1f) : 1f;
    }

    private GapCar GapCarOf(int idx)
    {
        int cls = _meta.DriversByIdx.TryGetValue(idx, out var m) ? m.CarClassId : -1;
        return new GapCar(idx, cls, ClassLap(idx), _carLapDistPct[idx], _carOnPitRoad[idx]);
    }

    /// <summary>Every frame: each car's CarIdxEstTime at its position, into its class's reference profile.</summary>
    private void LearnClassProfiles()
    {
        foreach (var meta in _meta.DriversByIdx.Values)
        {
            int i = meta.CarIdx;
            if ((uint)i >= MaxCars || meta.CarIsPaceCar == 1 || meta.IsSpectator == 1 || _carTrackSurface[i] == -1) continue;
            float lap = meta.CarClassEstLapTime > 1f ? meta.CarClassEstLapTime : _meta.DriverCarEstLapTime;
            _gapModel.Learn(meta.CarClassId, lap, _carLapDistPct[i], _carEstTime[i]);
        }
    }

    private float ClassLap(int idx)
    {
        if (_meta.DriversByIdx.TryGetValue(idx, out var m) && m.CarClassEstLapTime > 1f) return m.CarClassEstLapTime;
        return _meta.DriverCarEstLapTime > 1f ? _meta.DriverCarEstLapTime : 0f;
    }

    /// <summary>Clamps to >= 0 and maps NaN / infinity (possible in SDK data) to 0. Math.Max(0, NaN) is NaN.</summary>
    private static float Finite0(float v) => float.IsFinite(v) && v > 0f ? v : 0f;

    private RadarTelemetry BuildRadar(TelemetryFrame f, int playerIdx, bool isDriving, bool playerOnPitRoad, double sessionTime)
    {
        // CarLeftRight: 0 off, 1 clear, 2 left, 3 right, 4 both, 5 two left, 6 two right. Missing or unknown = off,
        // never "clear": that would claim nothing is alongside.
        int lr = f.ReadInt("CarLeftRight", -1);
        var spotter = lr is >= 0 and <= 6 ? (CarProximityState)lr : CarProximityState.Off;
        int player = playerIdx is >= 0 and < MaxCars ? playerIdx : -1;
        _radar.Begin(sessionTime, player, isDriving && player >= 0, playerOnPitRoad, spotter, _meta.TrackLengthMeters);
        foreach (var meta in _meta.DriversByIdx.Values)
        {
            int idx = meta.CarIdx;
            if (idx < 0 || idx >= MaxCars) continue;
            bool eligible = meta.CarIsPaceCar != 1 && meta.IsSpectator != 1;
            _radar.AddCar(idx, _carLapDistPct[idx], _carTrackSurface[idx], _carOnPitRoad[idx], eligible, meta.CarClassColorHex);
        }
        return _radar.End();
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
