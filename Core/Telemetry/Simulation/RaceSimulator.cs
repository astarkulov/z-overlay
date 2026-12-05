using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using ApexHUD.Core.Telemetry.Sdk;

namespace ApexHUD.Core.Telemetry.Simulation;

public sealed class SimClass
{
    public int Id;
    public string ShortName = "";
    public string ColorHex = "0xffda59";
    /// <summary>CarClassEstLapTime reported in SessionInfo (reference lap).</summary>
    public float EstLap;
    /// <summary>Shape of the class speed profile (0..0.6): different classes are fast in different places.</summary>
    public float Shape = 0.25f;
}

public sealed class SimCar
{
    public int Idx;
    public string Name = "";
    public string Number = "";
    public string CarScreenName = "";
    /// <summary>DriverInfo CarPath (iRacing's car folder id, what layout-profile car rules match); "" = not written.</summary>
    public string CarPath = "";
    public SimClass Class = null!;
    /// <summary>Actual lap time = Class.EstLap × Pace.</summary>
    public float Pace = 1.0f;
    /// <summary>
    /// The driver's own speed profile differs from the class reference: the car drives with shape
    /// Class.Shape + ShapeDelta (CarIdxEstTime keeps reporting the class reference profile, as in iRacing).
    /// </summary>
    public float ShapeDelta;
    /// <summary>Lap-to-lap variation of the profile: each lap's shape gets a uniform random offset within ±this.</summary>
    public float LapShapeNoise;
    public int IRating;
    public string Lic = "A 3.50";
    public string LicColor = "0x0153db";
    public bool IsSpectator;
    /// <summary>Laps on which the car pits (entered at the end of that lap).</summary>
    public HashSet<int> PitOnLaps = new();
    public float PitStopSeconds = 25f;
    public float StartPct = 0f;
    /// <summary>
    /// Stop length for the stop that belongs to one lap of <see cref="PitOnLaps"/> (key = that lap), overriding
    /// <see cref="PitStopSeconds"/>: short top-ups, stop-and-go penalties, 0 = drive-through.
    /// </summary>
    public Dictionary<int, float> PitStopSecondsOnLap = new();
    /// <summary>Team entry (team events, <see cref="RaceSimulator.TeamRacing"/>); null in solo events.</summary>
    public SimTeam? Team;
    /// <summary>DriverInfo UserID of the driver in the car; 0 = the phase 2 default 100000 + Idx.</summary>
    public int UserId;
    /// <summary>CarIdxTireCompound while the car is in the world (0 = the phase 2 value).</summary>
    public int TireCompound;
    /// <summary>Compound fitted at the stop that belongs to one lap of <see cref="PitOnLaps"/>; visible when that stop ends.</summary>
    public Dictionary<int, int> TireCompoundOnStop = new();

    // Dynamic state
    internal double Tau;              // seconds into the current lap (in the car's own time base)
    internal double LapLen;           // duration of the current lap
    internal double LapShape;         // speed-profile shape the car drives this lap
    public int Lap;
    public int LapCompleted;
    public float Pct;
    internal double LapStartTime;
    internal float LastLap = -1f;
    internal float BestLap = -1f;
    internal bool OnPitRoad;
    internal double StopRemaining;
    internal bool InWorld = true;
    internal int Surface = 3;          // 3 on track, 1 pit stall, 2 approaching pits, 0 off track, -1 not in world
    internal int PublishedLap;
    public int Position, ClassPosition;
    internal float F2;
    internal bool Finished;
    internal bool PittedThisLap;
    /// <summary>Lateral offset from the racing line, metres (+ right). Simulator truth for the radar tests.</summary>
    public float Lateral;
    /// <summary>Along-track speed, m/s (simulator truth).</summary>
    public float SpeedMps;
    internal float PrevPct = -1f;
    internal double StopElapsed;
    internal int PendingCompound = -1;
    internal SimDriverSwap? PendingSwap;
}

/// <summary>Team entry of a team event: TeamID and TeamName stay with the car while its drivers change.</summary>
public sealed class SimTeam
{
    public int TeamId;
    public string Name = "";
}

/// <summary>
/// Driver change in the pit stall of a team car (iRacing: only in the stall, 30 s timer that runs during service).
/// The stop that belongs to <see cref="OnLap"/> lasts at least <see cref="RaceSimulator.DriverSwapSeconds"/>; when the
/// timer runs out the same CarIdx gets the new UserName / UserID and SessionInfoVersion is incremented.
/// </summary>
public sealed class SimDriverSwap
{
    public int CarIdx;
    /// <summary>Lap whose pit stop carries the swap (same key as <see cref="SimCar.PitOnLaps"/>; added there if missing).</summary>
    public int OnLap;
    public string NewName = "";
    public int NewUserId;
    /// <summary>Session time when the swap became visible in SessionInfo; −1 until then.</summary>
    public double AppliedAtSessionTime { get; internal set; } = -1;
    /// <summary>SessionInfoVersion that first carries the new driver; 0 until then.</summary>
    public int AppliedInVersion { get; internal set; }
}

/// <summary>
/// CarIdx reuse: the entry in <see cref="CarIdx"/> leaves the world at <see cref="LeaveAt"/> (garage / disconnect,
/// CarIdx data −1) and a different entry takes the same CarIdx at <see cref="JoinAt"/>, starting in the pit stall.
/// Times are scenario seconds (<see cref="RaceSimulator.Time"/>), like <see cref="SimEvent"/>.
/// </summary>
public sealed class SimCarIdxReuse
{
    public int CarIdx;
    public double LeaveAt;
    public double JoinAt;
    public string Name = "";
    public string Number = "";
    public int UserId;
    public SimTeam? Team;
    /// <summary>Class of the new entry; null = same class.</summary>
    public SimClass? Class;
    public string? CarScreenName;
    public string? CarPath;
    public int IRating;
    public HashSet<int> PitOnLaps = new();
    /// <summary>The new entry stands this long in the stall before it drives out.</summary>
    public float JoinStallSeconds = 5f;
    public bool HasLeft { get; internal set; }
    public bool HasJoined { get; internal set; }
}

public sealed class SimSession
{
    public string Type = "Race";       // Practice / Lone Qualify / Race ...
    /// <summary>Lap-limited when &gt; 0, otherwise timed by <see cref="DurationSec"/>.</summary>
    public int Laps;
    public double DurationSec = 600;
}

/// <summary>Event that modifies the simulation at a given session time (seconds since scenario start).</summary>
public sealed class SimEvent
{
    public double At;
    public double Until = double.MaxValue;
    public SimEventKind Kind;
    public int CarIdx = -1;
    public int Value;
}

public enum SimEventKind
{
    /// <summary>Full-course caution between At and Until.</summary>
    Caution,
    /// <summary>Car goes off track (surface 0, lap delta invalid) between At and Until.</summary>
    OffTrack,
    /// <summary>Sim process gone between At and Until (source reports Disconnected).</summary>
    SimExit,
    /// <summary>Sim hung: tick frozen between At and Until.</summary>
    Freeze,
    /// <summary>Camera switches to CarIdx.</summary>
    Camera,
    /// <summary>Car CarIdx stops dead on the track between At and Until (spin, stall), then drives on.</summary>
    Stall,
    /// <summary>Player enters/leaves the car: Value 1 = in car, 0 = garage.</summary>
    PlayerInCar,
    /// <summary>
    /// iRacing replay plays between At and Until, Value frames behind the live end of the tape (0 = at the live edge):
    /// the published frame is the live frame of Value ticks ago with IsReplayPlaying = 1, ReplayFrameNum and
    /// ReplayFrameNumEnd = Value. The race itself runs on.
    /// </summary>
    ReplayPlaying
}

/// <summary>
/// Deterministic multi-car race simulator that writes genuine irsdk-format frames (same variable names,
/// types and semantics as iRacing) and SessionInfo YAML. Used by the Simulation data source, the test
/// suite and benchmarks. It is NOT a physics model: it models timing, positions, pit stops, flags,
/// session transitions and the SDK quirks the overlay must survive (S/F lap counter lag, missing vars,
/// zeroed EstTime, disconnects, frozen ticks).
///
/// Race Control extensions (all opt-in, phase 2 scenarios are unchanged): team events with driver swaps in the same
/// CarIdx, CarIdx reuse, CarIdxTireCompound changes at stops, per-stop lengths (short top-ups, stop-and-go), pit lane
/// before or across the line, late join, iRacing replay frames. Named scenarios: <see cref="EnduranceScenarios"/>.
///
/// Everything produced here is synthetic and always flagged as such in the UI (IsDemo / SIM badge).
/// </summary>
public sealed class RaceSimulator
{
    public const double Hz = 60.0;

    public string TrackName = "Simulated Circuit";
    public float TrackLengthKm = 5.0f;
    public List<SimClass> Classes = new();
    public List<SimCar> Cars = new();
    public List<SimSession> Sessions = new();
    public List<SimEvent> Events = new();
    public int PlayerIdx;
    /// <summary>Player lap burn (L/lap) and tank.</summary>
    public float PlayerBurnPerLap = 2.9f;
    public float PlayerStartFuel = 40f;
    public float TankLiters = 100f;
    public float TankRestrictionPct = 1f;
    public float RefuelTo = 100f;
    /// <summary>Refuel flow while the player is in the pit stall, L/s (real iRacing fills measured 2.50–2.75 L/s).</summary>
    public float RefuelRateLps = 2.6f;
    public int Seed = 7;
    /// <summary>Variables deliberately not published (telemetry-loss scenarios).</summary>
    public HashSet<string> MissingVars = new(StringComparer.Ordinal);
    /// <summary>Cars whose CarIdxEstTime is reported as 0 (partial data).</summary>
    public HashSet<int> ZeroEstTimeCars = new();
    public double PreRaceSeconds = 2.0;
    /// <summary>WeekendInfo Official / EventType written to SessionInfo (an official race weekend by default).</summary>
    public bool Official = true;
    public string EventType = "Race";

    // ---- Race Control extensions (QA-03). Every default reproduces the phase 2 frames and SessionInfo exactly. ----

    /// <summary>WeekendInfo TeamRacing: 1, and TeamID / TeamName per driver.</summary>
    public bool TeamRacing;
    public List<SimDriverSwap> DriverSwaps = new();
    public List<SimCarIdxReuse> CarIdxReuses = new();
    /// <summary>iRacing driver-change timer: a stop with a driver swap lasts at least this long.</summary>
    public const float DriverSwapSeconds = 30f;
    /// <summary>Lap-to-lap lap-time variation (full width, fraction of the lap); 0 = exact lap times for analytic scenarios.</summary>
    public double LapTimeNoise = 0.006;
    /// <summary>Rolling-grid spacing in fractions of a lap; 0 = the whole field on one line.</summary>
    public float GridGapPct = 0.004f;
    /// <summary>
    /// Pit lane geometry in lap fractions. Default: entry 0.94, stall 0.01 of the next lap, exit 0.06 (pit lane across
    /// the line). With <see cref="PitStallPct"/> &gt; <see cref="PitEntryPct"/> the whole pit lane lies before the line.
    /// </summary>
    public float PitEntryPct = 0.94f;
    public float PitStallPct = 0.01f;
    public float PitExitPct = 0.06f;
    /// <summary>Late join: the first published frame comes after this much scenario time (0 = from the start).</summary>
    public double JoinAtSeconds;
    /// <summary>Late join: the first published frame comes once the leader is on this lap (0 = from the start).</summary>
    public int JoinAtLeaderLap;
    /// <summary>Publish ReplayFrameNum / ReplayFrameNumEnd (always on when a <see cref="SimEventKind.ReplayPlaying"/> event exists).</summary>
    public bool PublishReplayVars;
    /// <summary>Longest replay lag kept for <see cref="SimEventKind.ReplayPlaying"/> (2 minutes at 60 Hz).</summary>
    public const int MaxReplayLagFrames = 7200;

    private Random _rng = new(7);
    private VarLayout? _layout;
    private TelemetryFrame? _frame;
    private int _tick;
    private double _time;          // total scenario time
    private double _sessionTime;   // time inside current session
    private int _sessionNum;
    private int _sessionState = 1;
    private int _yamlVersion = 1;
    private string _yaml = "";
    private float _fuel;
    private int _cam;
    private bool _playerInCar = true;
    private readonly Dictionary<int, List<SimCar>> _results = new();
    private double _checkeredAt = -1;
    private bool _initialised;
    private byte[][]? _replayRing;
    private int _replayRingFirstTick = -1;

    public int SessionInfoVersion => _yamlVersion;
    public string Yaml => _yaml;
    public double Time => _time;
    public int SessionNum => _sessionNum;
    public int SessionState => _sessionState;
    public float PlayerFuel => _fuel;
    public SimCar Player => Cars.First(c => c.Idx == PlayerIdx);

    public bool IsSimExited => Events.Any(e => e.Kind == SimEventKind.SimExit && _time >= e.At && _time < e.Until);
    public bool IsFrozen => Events.Any(e => e.Kind == SimEventKind.Freeze && _time >= e.At && _time < e.Until);

    private void Init()
    {
        _rng = new Random(Seed);
        int maxLag = -1;
        foreach (var e in Events)
            if (e.Kind == SimEventKind.ReplayPlaying) maxLag = Math.Max(maxLag, Math.Clamp(e.Value, 0, MaxReplayLagFrames));
        _layout = BuildLayout(MissingVars, PublishReplayVars || maxLag >= 0);
        _frame = new TelemetryFrame(_layout);
        if (maxLag >= 0)
        {
            _replayRing = new byte[maxLag + 1][];
            for (int i = 0; i < _replayRing.Length; i++) _replayRing[i] = new byte[_frame.Buffer.Length];
        }
        foreach (var sw in DriverSwaps)
            Cars.FirstOrDefault(c => c.Idx == sw.CarIdx)?.PitOnLaps.Add(sw.OnLap);
        _fuel = PlayerStartFuel;
        _cam = PlayerIdx;
        StartSession(0);
        _initialised = true;

        // Late join: the race runs from the start exactly as it would have, but nobody sees the frames before the join
        if (JoinAtSeconds > 0 || JoinAtLeaderLap > 0)
        {
            long guard = (long)(Hz * 3600 * 72);
            while (!JoinReached() && guard-- > 0) Step();
        }
    }

    private bool JoinReached()
        => _time >= JoinAtSeconds
           && (JoinAtLeaderLap <= 0 || Cars.Where(c => !c.IsSpectator).Max(c => c.Lap) >= JoinAtLeaderLap);

    public static VarLayout BuildLayout(ICollection<string>? missing = null) => BuildLayout(missing, replayVars: false);

    /// <summary>The phase 2 layout; <paramref name="replayVars"/> appends ReplayFrameNum and ReplayFrameNumEnd at the end.</summary>
    public static VarLayout BuildLayout(ICollection<string>? missing, bool replayVars)
    {
        var b = new VarLayout.Builder();
        void Add(string n, IrVarType t, int c = 1) { if (missing == null || !missing.Contains(n)) b.Add(n, t, c); }
        Add("SessionTime", IrVarType.Double);
        Add("SessionTick", IrVarType.Int);
        Add("SessionNum", IrVarType.Int);
        Add("SessionState", IrVarType.Int);
        Add("SessionFlags", IrVarType.BitField);
        Add("SessionTimeRemain", IrVarType.Double);
        Add("SessionLapsRemainEx", IrVarType.Int);
        Add("SessionLapsTotal", IrVarType.Int);
        Add("PlayerCarIdx", IrVarType.Int);
        Add("CamCarIdx", IrVarType.Int);
        Add("IsOnTrack", IrVarType.Bool);
        Add("IsInGarage", IrVarType.Bool);
        Add("IsReplayPlaying", IrVarType.Bool);
        Add("OnPitRoad", IrVarType.Bool);
        Add("Lap", IrVarType.Int);
        Add("LapCompleted", IrVarType.Int);
        Add("LapDistPct", IrVarType.Float);
        Add("LapCurrentLapTime", IrVarType.Float);
        Add("LapLastLapTime", IrVarType.Float);
        Add("LapBestLapTime", IrVarType.Float);
        Add("LapDeltaToBestLap", IrVarType.Float);
        Add("LapDeltaToBestLap_OK", IrVarType.Bool);
        Add("FuelLevel", IrVarType.Float);
        Add("PitstopActive", IrVarType.Bool);
        Add("Speed", IrVarType.Float);
        Add("PlayerTrackSurface", IrVarType.Int);
        Add("RPM", IrVarType.Float);
        Add("Gear", IrVarType.Int);
        Add("Throttle", IrVarType.Float);
        Add("Brake", IrVarType.Float);
        Add("Clutch", IrVarType.Float);
        Add("BrakeABSactive", IrVarType.Bool);
        Add("SteeringWheelAngle", IrVarType.Float);
        Add("SteeringWheelAngleMax", IrVarType.Float);
        Add("ShiftIndicatorPct", IrVarType.Float);
        Add("dcBrakeBias", IrVarType.Float);
        Add("PlayerCarMyIncidentCount", IrVarType.Int);
        Add("TrackTempCrew", IrVarType.Float);
        Add("AirTemp", IrVarType.Float);
        Add("TrackWetness", IrVarType.Int);
        Add("CarLeftRight", IrVarType.Int);
        Add("CarIdxLapDistPct", IrVarType.Float, 64);
        Add("CarIdxLap", IrVarType.Int, 64);
        Add("CarIdxLapCompleted", IrVarType.Int, 64);
        Add("CarIdxPosition", IrVarType.Int, 64);
        Add("CarIdxClassPosition", IrVarType.Int, 64);
        Add("CarIdxEstTime", IrVarType.Float, 64);
        Add("CarIdxF2Time", IrVarType.Float, 64);
        Add("CarIdxLastLapTime", IrVarType.Float, 64);
        Add("CarIdxBestLapTime", IrVarType.Float, 64);
        Add("CarIdxOnPitRoad", IrVarType.Bool, 64);
        Add("CarIdxTrackSurface", IrVarType.Int, 64);
        Add("CarIdxTireCompound", IrVarType.Int, 64);
        if (replayVars)
        {
            Add("ReplayFrameNum", IrVarType.Int);
            Add("ReplayFrameNumEnd", IrVarType.Int);
        }
        return b.Build();
    }

    // ---------- speed-profile maths: EstTime(pct) = L * h(pct), h monotonic, h(0)=0, h(1)=1 ----------
    // Speed ∝ 1 / h'(p) with h'(p) = 1 + a·cos 2πp + a·cos 4πp: a slow corner at the line (p = 0), a medium corner
    // at half distance (p = ½) and a fast stretch in between on each side. h' ≥ 1 − 1.125·a > 0 for a < 0.89.
    public static double H(double p, double a) => p + a * Math.Sin(2 * Math.PI * p) / (2 * Math.PI) + a * Math.Sin(4 * Math.PI * p) / (4 * Math.PI);
    private static double Hp(double p, double a) => 1 + a * Math.Cos(2 * Math.PI * p) + a * Math.Cos(4 * Math.PI * p);
    public static double HInv(double x, double a)
    {
        // Newton from the bisection-safe start; h is monotonic, so the bracket [0, 1] always holds the answer
        double p = x, lo = 0, hi = 1;
        for (int i = 0; i < 40; i++)
        {
            double f = H(p, a) - x;
            if (Math.Abs(f) < 1e-12) break;
            if (f > 0) hi = p; else lo = p;
            double next = p - f / Hp(p, a);
            p = next > lo && next < hi ? next : 0.5 * (lo + hi);
        }
        return Math.Clamp(p, 0, 0.999999);
    }

    private SimSession Session => Sessions[Math.Min(_sessionNum, Sessions.Count - 1)];
    private bool IsRace => Session.Type.Contains("Race", StringComparison.OrdinalIgnoreCase);

    private void StartSession(int num)
    {
        _sessionNum = num;
        _sessionTime = 0;
        _checkeredAt = -1;
        _sessionState = IsRace ? 1 : 4;
        int gridSlot = 0;
        var gridOrder = GridOrder();
        foreach (var c in Cars)
        {
            c.Lap = 0;
            c.LapCompleted = -1;
            c.LastLap = -1f;
            c.BestLap = -1f;
            c.Finished = false;
            c.OnPitRoad = false;
            c.StopRemaining = 0;
            c.PittedThisLap = false;
            c.Surface = c.IsSpectator ? -1 : 3;
            c.InWorld = !c.IsSpectator;
            c.F2 = 0;
            NewLap(c);
            if (IsRace)
            {
                // Rolling grid just behind the line, in qualifying order
                int slot = gridOrder.IndexOf(c);
                c.Pct = slot < 0 ? 0.9f : 0.995f - GridGapPct * (slot < 0 ? gridSlot++ : slot);
                c.Tau = H(c.Pct, c.LapShape) * c.LapLen;
            }
            else
            {
                c.Pct = c.StartPct;
                c.Tau = H(c.Pct, c.LapShape) * c.LapLen;
                c.Lap = 1;
                c.LapCompleted = 0;
            }
            c.PublishedLap = c.Lap;
            c.LapStartTime = 0;
        }
        UpdateOrder(force: true);
        _yamlVersion++;
        _yaml = BuildYaml();
    }

    private List<SimCar> GridOrder()
    {
        // Grid = result of the last qualifying session if any
        for (int s = _sessionNum - 1; s >= 0; s--)
            if (Sessions[s].Type.Contains("Qual", StringComparison.OrdinalIgnoreCase) && _results.TryGetValue(s, out var r))
                return r.ToList();
        return Cars.Where(c => !c.IsSpectator).OrderBy(c => c.Idx).ToList();
    }

    private void NewLap(SimCar c)
    {
        double noise = 1.0 + (_rng.NextDouble() - 0.5) * LapTimeNoise;
        c.LapLen = c.Class.EstLap * c.Pace * noise;
        // Only scenarios that ask for a lap-to-lap profile variation draw from the generator (others keep their sequence)
        double shapeNoise = c.LapShapeNoise > 0 ? (_rng.NextDouble() - 0.5) * 2 * c.LapShapeNoise : 0;
        c.LapShape = Math.Clamp(c.Class.Shape + c.ShapeDelta + shapeNoise, 0.0, 0.6);
        c.PittedThisLap = false;
    }

    private bool Active(SimEventKind k, int carIdx = -1)
        => Events.Any(e => e.Kind == k && _time >= e.At && _time < e.Until && (carIdx < 0 || e.CarIdx < 0 || e.CarIdx == carIdx));

    /// <summary>The car stops in its stall for the stop that belongs to <paramref name="visitLap"/>.</summary>
    private void BeginStop(SimCar c, int visitLap)
    {
        double seconds = c.PitStopSecondsOnLap.TryGetValue(visitLap, out float custom) ? custom : c.PitStopSeconds;
        SimDriverSwap? swap = null;
        foreach (var sw in DriverSwaps)
            if (sw.CarIdx == c.Idx && sw.OnLap == visitLap && sw.AppliedAtSessionTime < 0) { swap = sw; break; }
        if (swap != null) seconds = Math.Max(seconds, DriverSwapSeconds);
        c.PendingSwap = swap;
        c.PendingCompound = c.TireCompoundOnStop.TryGetValue(visitLap, out int compound) ? compound : -1;
        c.StopRemaining = seconds;
        c.StopElapsed = 0;
        c.Surface = 1;
        c.PitOnLaps.Remove(visitLap);
    }

    /// <summary>The driver-change timer ran out: the same CarIdx now carries the new driver in SessionInfo.</summary>
    private void ApplyDriverSwap(SimCar c)
    {
        var sw = c.PendingSwap!;
        c.PendingSwap = null;
        c.Name = sw.NewName;
        c.UserId = sw.NewUserId;
        _yamlVersion++;
        sw.AppliedAtSessionTime = _sessionTime;
        sw.AppliedInVersion = _yamlVersion;
        _yaml = BuildYaml();
    }

    private void ApplyCarIdxReuses()
    {
        foreach (var r in CarIdxReuses)
        {
            var c = Cars.FirstOrDefault(x => x.Idx == r.CarIdx);
            if (c == null) continue;
            if (!r.HasLeft && _time >= r.LeaveAt)
            {
                // The old entry goes to the garage / disconnects: its CarIdx data reads "not in world"
                r.HasLeft = true;
                c.InWorld = false;
                c.OnPitRoad = false;
                c.StopRemaining = 0;
                c.PendingSwap = null;
                c.PendingCompound = -1;
                c.Surface = -1;
            }
            if (r.HasLeft && !r.HasJoined && _time >= r.JoinAt)
            {
                r.HasJoined = true;
                c.Name = r.Name;
                c.Number = r.Number;
                c.UserId = r.UserId;
                c.Team = r.Team;
                if (r.Class != null) c.Class = r.Class;
                if (r.CarScreenName != null) c.CarScreenName = r.CarScreenName;
                if (r.CarPath != null) c.CarPath = r.CarPath;
                c.IRating = r.IRating;
                c.PitOnLaps = new HashSet<int>(r.PitOnLaps);
                c.PitStopSecondsOnLap.Clear();
                c.TireCompoundOnStop.Clear();
                c.TireCompound = 0;
                // A fresh entry: no laps yet, standing in the pit stall
                c.InWorld = true;
                c.Lap = 1;
                c.LapCompleted = 0;
                c.LastLap = -1f;
                c.BestLap = -1f;
                c.Finished = false;
                c.F2 = 0;
                NewLap(c);
                c.Pct = PitStallPct;
                c.Tau = H(c.Pct, c.LapShape) * c.LapLen;
                c.LapStartTime = _sessionTime;
                c.PublishedLap = c.Lap;
                c.OnPitRoad = true;
                c.Surface = 1;
                c.StopRemaining = r.JoinStallSeconds;
                c.StopElapsed = 0;
                c.PrevPct = -1f;
                c.Lateral = 0f;
                _yamlVersion++;
                _yaml = BuildYaml();
            }
        }
    }

    /// <summary>Advances the simulation by one 60 Hz tick (or <paramref name="dt"/>).</summary>
    public void Step(double dt = 1.0 / Hz)
    {
        if (!_initialised) Init();
        if (IsFrozen || IsSimExited) { _time += dt; return; }

        _time += dt;
        _sessionTime += dt;
        _tick++;

        foreach (var e in Events)
        {
            if (e.Kind == SimEventKind.Camera && _time >= e.At && _time - dt < e.At) _cam = e.CarIdx;
            if (e.Kind == SimEventKind.PlayerInCar && _time >= e.At && _time - dt < e.At) _playerInCar = e.Value == 1;
        }
        if (CarIdxReuses.Count > 0) ApplyCarIdxReuses();

        var s = Session;
        if (IsRace && _sessionState == 1 && _sessionTime >= PreRaceSeconds) _sessionState = 4;
        bool caution = Active(SimEventKind.Caution);
        bool moving = !IsRace || _sessionState >= 4;

        if (moving)
        {
            foreach (var c in Cars)
            {
                if (c.IsSpectator || !c.InWorld) continue;
                if (c.Finished && _sessionState >= 5) { c.OnPitRoad = c.Pct > 0.3f; continue; }

                double rate = 1.0;
                if (caution) rate /= 1.5;
                if (c.OnPitRoad) rate /= 1.6;
                if (Active(SimEventKind.Stall, c.Idx)) rate = 0;
                if (c.StopRemaining > 0)
                {
                    c.StopRemaining -= dt;
                    rate = 0;
                    if (c.Idx == PlayerIdx) _fuel = Math.Min(Math.Min(RefuelTo, TankLiters * TankRestrictionPct), _fuel + (float)(RefuelRateLps * dt));
                    c.StopElapsed += dt;
                    if (c.PendingSwap != null && c.StopElapsed >= DriverSwapSeconds - 1e-6) ApplyDriverSwap(c);
                }

                double prevTau = c.Tau;
                c.Tau += dt * rate;
                if (c.Idx == PlayerIdx && rate > 0)
                {
                    float burnFactor = caution ? 0.6f : 1f;
                    _fuel = Math.Max(0f, _fuel - (float)(PlayerBurnPerLap * burnFactor * (c.Tau - prevTau) / c.LapLen * (1.0 + (_rng.NextDouble() - 0.5) * 0.02)));
                }

                if (c.Tau >= c.LapLen)
                {
                    // Crossed S/F
                    c.Tau -= c.LapLen;
                    double lapTime = _sessionTime - c.LapStartTime;
                    c.LapStartTime = _sessionTime;
                    if (c.Lap >= 1 && (IsRace ? _sessionState >= 4 : true))
                    {
                        c.LapCompleted = c.Lap;
                        c.LastLap = (float)lapTime;
                        if (c.BestLap <= 0 || c.LastLap < c.BestLap) c.BestLap = c.LastLap;
                    }
                    else c.LapCompleted = Math.Max(c.LapCompleted, 0);
                    c.Lap++;
                    NewLap(c);

                    if (IsRace && _sessionState >= 5) c.Finished = true;
                    if (IsRace && s.Laps > 0 && _sessionState == 4 && c.LapCompleted >= s.Laps)
                    {
                        _sessionState = 5;
                        _checkeredAt = _sessionTime;
                        c.Finished = true;
                    }
                    double prog = c.Lap + c.Tau / c.LapLen;
                    bool isLeader = Cars.All(x => x == c || x.IsSpectator || x.Lap + (double)x.Pct <= prog);
                    if (IsRace && s.Laps <= 0 && _sessionState == 4 && _sessionTime >= s.DurationSec && isLeader)
                    {
                        _sessionState = 5;
                        _checkeredAt = _sessionTime;
                        c.Finished = true;
                    }
                }

                c.Pct = (float)HInv(c.Tau / c.LapLen, c.LapShape);

                // Pit stops. Default: pit road from 0.94 of the planned lap to 0.06 of the next (stall at 0.01).
                // With the stall after the entry the whole visit stays on the planned lap (pit lane before the line).
                bool acrossLine = PitStallPct < PitEntryPct;
                int visitLap = acrossLine ? c.Lap - 1 : c.Lap;
                if (!c.OnPitRoad && c.PitOnLaps.Contains(c.Lap) && c.Pct >= PitEntryPct && !c.PittedThisLap)
                {
                    c.OnPitRoad = true;
                    c.PittedThisLap = true;
                }
                bool atStall = acrossLine ? c.Pct >= PitStallPct && c.Pct < 0.5f : c.Pct >= PitStallPct && c.Pct < PitExitPct;
                if (c.OnPitRoad && atStall && c.StopRemaining <= 0 && c.Surface != 1 && c.PitOnLaps.Contains(visitLap))
                    BeginStop(c, visitLap);
                bool pastExit = acrossLine ? c.Pct >= PitExitPct && c.Pct < 0.5f : c.Pct >= PitExitPct;
                if (c.OnPitRoad && c.StopRemaining <= 0 && pastExit)
                {
                    c.OnPitRoad = false;
                }
                if (c.PendingCompound >= 0 && c.StopRemaining <= 0)
                {
                    c.TireCompound = c.PendingCompound;
                    c.PendingCompound = -1;
                }
                if (c.StopRemaining <= 0)
                    c.Surface = Active(SimEventKind.OffTrack, c.Idx) ? 0 : c.OnPitRoad ? 2 : 3;
            }
        }

        // Timed non-race sessions end after DurationSec; race ends after checkered + cool-down
        if (!IsRace && _sessionTime >= s.DurationSec) EndSession();
        else if (IsRace && _sessionState >= 5 && _checkeredAt >= 0)
        {
            if (Cars.Where(c => !c.IsSpectator).All(c => c.Finished) || _sessionTime - _checkeredAt > 30)
            {
                if (_sessionState == 5) { _sessionState = 6; EndSessionResults(); }
                if (_sessionNum + 1 < Sessions.Count) EndSession();
            }
        }

        UpdateLateral(dt);
        UpdateOrder(force: false);
        WriteFrame();
    }

    /// <summary>Car length used by the simulated spotter: overlapping cars side by side are "alongside".</summary>
    public const float SpotterCarLength = 4.8f;
    /// <summary>Lateral separation from which two overlapping cars are side by side.</summary>
    public const float SpotterMinLateral = 1.4f;

    /// <summary>
    /// A simple passing model so that cars really go side by side: a car closing on the car ahead in the same lane
    /// (within 12 m, or 2 s at the closing speed) moves 2.6 m to one side (away from where the car ahead is), and
    /// drifts back to the racing line when nobody is near. Only on the track, never on pit road.
    /// </summary>
    private void UpdateLateral(double dt)
    {
        double len = TrackLengthKm * 1000.0;
        foreach (var c in Cars)
        {
            if (!c.InWorld || c.IsSpectator) { c.PrevPct = -1f; c.SpeedMps = 0f; c.Lateral = 0f; continue; }
            if (c.OnPitRoad) c.Lateral = 0f;
            if (c.PrevPct >= 0f)
            {
                double d = c.Pct - c.PrevPct;
                if (d < -0.5) d += 1; else if (d > 0.5) d -= 1;
                // A jump (new grid, session change) is not driving: keep the last speed
                if (Math.Abs(d) <= 0.01) c.SpeedMps = (float)(d * len / dt);
            }
            c.PrevPct = c.Pct;
        }
        foreach (var c in Cars)
        {
            if (!c.InWorld || c.IsSpectator || c.OnPitRoad) continue;
            SimCar? ahead = null;
            double best = double.MaxValue, near = double.MaxValue;
            foreach (var o in Cars)
            {
                if (o == c || !o.InWorld || o.IsSpectator || o.OnPitRoad) continue;
                double g = o.Pct - c.Pct;
                if (g < -0.5) g += 1; else if (g > 0.5) g -= 1;
                g *= len;
                near = Math.Min(near, Math.Abs(g));
                // Pull out in time: at least 12 m before, or 2 s at the closing speed
                float closing = c.SpeedMps - o.SpeedMps;
                if (g > 0 && g < best && closing > 0.2f && g < Math.Max(12.0, 2.0 * closing) && Math.Abs(o.Lateral - c.Lateral) < 1.8f) { best = g; ahead = o; }
            }
            // Pass on the side away from the car ahead; on the racing line, alternate between passes (both sides occur)
            float side = ahead == null ? 0f : ahead.Lateral > 0.3f ? -1f : ahead.Lateral < -0.3f ? 1f : (c.Idx + c.Lap + ahead.Idx) % 2 == 0 ? -1f : 1f;
            float target = ahead != null ? ahead.Lateral + side * 2.6f : near > 15 ? 0f : c.Lateral;
            float step = (float)((ahead != null ? 1.5 : 0.7) * dt);
            c.Lateral = Math.Clamp(c.Lateral + Math.Clamp(target - c.Lateral, -step, step), -3.5f, 3.5f);
        }
    }

    /// <summary>The spotter as iRacing reports it for the player: cars overlapping lengthwise and side by side.</summary>
    private int SpotterState(SimCar p)
    {
        double len = TrackLengthKm * 1000.0;
        int left = 0, right = 0;
        foreach (var o in Cars)
        {
            if (o == p || !o.InWorld || o.IsSpectator || o.OnPitRoad) continue;
            double g = o.Pct - p.Pct;
            if (g < -0.5) g += 1; else if (g > 0.5) g -= 1;
            if (Math.Abs(g * len) >= SpotterCarLength) continue;
            float lat = o.Lateral - p.Lateral;
            if (lat <= -SpotterMinLateral) left++;
            else if (lat >= SpotterMinLateral) right++;
        }
        return (left, right) switch
        {
            (0, 0) => 1,
            (1, 0) => 2,
            (0, 1) => 3,
            ( >= 2, 0) => 5,
            (0, >= 2) => 6,
            _ => 4
        };
    }

    private void EndSessionResults()
    {
        _results[_sessionNum] = OrderedForResults();
        _yamlVersion++;
        _yaml = BuildYaml();
    }

    private void EndSession()
    {
        if (!_results.ContainsKey(_sessionNum)) _results[_sessionNum] = OrderedForResults();
        if (_sessionNum + 1 < Sessions.Count) StartSession(_sessionNum + 1);
        else { _sessionState = 6; _yamlVersion++; _yaml = BuildYaml(); }
    }

    private List<SimCar> OrderedForResults()
    {
        var active = Cars.Where(c => !c.IsSpectator);
        return IsRace
            ? active.OrderByDescending(c => c.Lap + (double)c.Pct).ToList()
            : active.OrderBy(c => c.BestLap > 0 ? c.BestLap : float.MaxValue).ToList();
    }

    private void UpdateOrder(bool force)
    {
        var active = Cars.Where(c => !c.IsSpectator).ToList();
        if (IsRace)
        {
            var leader = active.OrderByDescending(c => c.Lap + (double)c.Pct).First();
            foreach (var c in active)
            {
                double behind = (leader.Lap + (double)leader.Pct) - (c.Lap + (double)c.Pct);
                if (_sessionState >= 4 && (force || CrossedTimingLine(c))) c.F2 = (float)Math.Max(0, behind * c.Class.EstLap * c.Pace);
            }
        }

        // Official positions are only refreshed at the S/F line (as in iRacing)
        bool anyCross = force || active.Any(c => c.Tau < 1.0 / Hz * 1.01);
        if (!anyCross) return;
        var order = OrderedForResults();
        for (int i = 0; i < order.Count; i++) order[i].Position = (IsRace && _sessionState < 4) ? 0 : i + 1;
        foreach (var g in order.GroupBy(c => c.Class.Id))
        {
            int p = 1;
            foreach (var c in g) c.ClassPosition = (IsRace && _sessionState < 4) ? 0 : p++;
        }
    }

    private static bool CrossedTimingLine(SimCar c)
    {
        // three timing lines per lap
        double frac = c.Tau / c.LapLen;
        double step = 1.0 / Hz / c.LapLen * 1.01;
        return frac % (1.0 / 3.0) < step;
    }

    private void WriteFrame()
    {
        var f = _frame!;
        Array.Clear(f.Buffer);
        var p = Player;
        bool caution = Active(SimEventKind.Caution);
        bool playerOnTrack = !p.IsSpectator && _playerInCar && (!IsRace || _sessionState >= 1);
        bool offTrack = Active(SimEventKind.OffTrack, PlayerIdx);
        var s = Session;

        f.Tick = _tick;
        f.Write("SessionTime", _sessionTime);
        f.Write("SessionTick", _tick);
        f.Write("SessionNum", _sessionNum);
        f.Write("SessionState", _sessionState);
        uint flags = (uint)SessionFlagMask.Green;
        if (caution) flags |= (uint)(SessionFlagMask.Caution | SessionFlagMask.CautionWaving);
        if (_sessionState >= 5) flags |= (uint)SessionFlagMask.Checkered;
        f.Write("SessionFlags", (int)flags);
        double remain = s.Laps > 0 ? 604800.0 : Math.Max(0, s.DurationSec - _sessionTime);
        f.Write("SessionTimeRemain", remain);
        int leaderLaps = Cars.Where(c => !c.IsSpectator).Max(c => Math.Max(0, c.LapCompleted));
        f.Write("SessionLapsRemainEx", s.Laps > 0 ? Math.Max(0, s.Laps - leaderLaps) : 32767);
        f.Write("SessionLapsTotal", s.Laps > 0 ? s.Laps : 32767);
        f.Write("PlayerCarIdx", PlayerIdx);
        f.Write("CamCarIdx", _cam);
        f.Write("IsOnTrack", playerOnTrack);
        f.Write("IsInGarage", !p.IsSpectator && !_playerInCar);
        f.Write("IsReplayPlaying", false);
        f.Write("OnPitRoad", playerOnTrack && p.OnPitRoad);
        f.Write("Lap", p.PublishedLap);
        f.Write("LapCompleted", Math.Max(0, p.LapCompleted));
        f.Write("LapDistPct", p.IsSpectator ? -1f : p.Pct);
        f.Write("LapCurrentLapTime", (float)(_sessionTime - p.LapStartTime));
        f.Write("LapLastLapTime", p.LastLap);
        f.Write("LapBestLapTime", p.BestLap);
        bool deltaOk = p.BestLap > 0 && !offTrack && !p.OnPitRoad;
        f.Write("LapDeltaToBestLap_OK", deltaOk);
        f.Write("LapDeltaToBestLap", deltaOk ? (float)((_sessionTime - p.LapStartTime) - p.BestLap * p.Tau / p.LapLen) : 0f);
        f.Write("FuelLevel", _fuel);
        // Pit service runs while the car stands in the stall (iRacing: PitstopActive)
        f.Write("PitstopActive", playerOnTrack && p.StopRemaining > 0 && p.Surface == 1);

        // Player inputs from the speed profile (corner where the profile is slow)
        double slow = Math.Cos(2 * Math.PI * p.Pct); // 1 = slowest point of the lap
        // Speed is how fast the car really moves along the track in the simulation (consistent with LapDistPct)
        float speed = playerOnTrack ? Math.Max(0f, p.SpeedMps) : 0f;
        f.Write("PlayerTrackSurface", playerOnTrack ? p.Surface : -1);
        float brake = playerOnTrack && slow > 0.85 ? (float)((slow - 0.85) / 0.15) : 0f;
        f.Write("Speed", speed);
        f.Write("RPM", playerOnTrack ? 4500f + speed * 55f : 0f);
        f.Write("Gear", playerOnTrack ? Math.Clamp((int)(speed / 11) + 1, 1, 6) : 0);
        f.Write("Throttle", playerOnTrack ? Math.Clamp(1f - brake * 1.5f, 0f, 1f) : 0f);
        f.Write("Brake", brake);
        f.Write("Clutch", 1f);
        f.Write("BrakeABSactive", brake > 0.8f);
        f.Write("SteeringWheelAngle", (float)(Math.Sin(4 * Math.PI * p.Pct) * 0.4));
        f.Write("SteeringWheelAngleMax", 7.85f);
        f.Write("ShiftIndicatorPct", Math.Clamp((speed - 40f) / 25f, 0f, 1f));
        f.Write("dcBrakeBias", 54.5f);
        f.Write("PlayerCarMyIncidentCount", offTrack ? 1 : 0);
        f.Write("TrackTempCrew", 31.5f);
        f.Write("AirTemp", 22.0f);
        f.Write("TrackWetness", 1);
        f.Write("CarLeftRight", playerOnTrack && !p.OnPitRoad ? SpotterState(p) : 0);

        foreach (var c in Cars)
        {
            int i = c.Idx;
            bool inWorld = c.InWorld && !c.IsSpectator;
            // irsdk quirk: CarIdxLap updates one tick after LapDistPct wraps — reproduced on purpose
            int publishedLap = c.PublishedLap;
            c.PublishedLap = c.Lap;
            if (c.Idx == PlayerIdx) { }
            f.Write("CarIdxLapDistPct", inWorld ? c.Pct : -1f, i);
            f.Write("CarIdxLap", inWorld ? publishedLap : -1, i);
            f.Write("CarIdxLapCompleted", inWorld ? c.LapCompleted : -1, i);
            f.Write("CarIdxPosition", c.Position, i);
            f.Write("CarIdxClassPosition", c.ClassPosition, i);
            float est = (float)(H(c.Pct, c.Class.Shape) * c.Class.EstLap);
            f.Write("CarIdxEstTime", inWorld && !ZeroEstTimeCars.Contains(i) ? est : 0f, i);
            f.Write("CarIdxF2Time", IsRace ? c.F2 : (c.BestLap > 0 ? c.BestLap : 0f), i);
            f.Write("CarIdxLastLapTime", c.LastLap, i);
            f.Write("CarIdxBestLapTime", c.BestLap, i);
            f.Write("CarIdxOnPitRoad", inWorld && c.OnPitRoad, i);
            f.Write("CarIdxTrackSurface", inWorld ? c.Surface : -1, i);
            f.Write("CarIdxTireCompound", inWorld ? c.TireCompound : -1, i);
        }
        for (int i = 0; i < 64; i++)
        {
            if (Cars.Any(c => c.Idx == i)) continue;
            f.Write("CarIdxLapDistPct", -1f, i);
            f.Write("CarIdxLap", -1, i);
            f.Write("CarIdxLapCompleted", -1, i);
            f.Write("CarIdxTrackSurface", -1, i);
            f.Write("CarIdxTireCompound", -1, i);
        }

        if (f.Has("ReplayFrameNumEnd"))
        {
            f.Write("ReplayFrameNum", _tick);
            f.Write("ReplayFrameNumEnd", 0);
        }
        if (_replayRing != null) WriteReplay(f);
    }

    /// <summary>
    /// Keeps the live frames of the last <see cref="MaxReplayLagFrames"/> ticks; while a replay plays, the published
    /// frame is the live frame of Value ticks ago (clamped to what is kept) with the replay variables set.
    /// </summary>
    private void WriteReplay(TelemetryFrame f)
    {
        var ring = _replayRing!;
        int n = ring.Length;
        System.Buffer.BlockCopy(f.Buffer, 0, ring[_tick % n], 0, f.Buffer.Length);
        if (_replayRingFirstTick < 0) _replayRingFirstTick = _tick;

        SimEvent? replay = null;
        foreach (var e in Events)
            if (e.Kind == SimEventKind.ReplayPlaying && _time >= e.At && _time < e.Until) { replay = e; break; }
        if (replay == null) return;

        int lag = Math.Clamp(replay.Value, 0, Math.Min(n - 1, _tick - _replayRingFirstTick));
        System.Buffer.BlockCopy(ring[(_tick - lag) % n], 0, f.Buffer, 0, f.Buffer.Length);
        f.Write("IsReplayPlaying", true);
        f.Write("ReplayFrameNum", _tick - lag);
        f.Write("ReplayFrameNumEnd", lag);
    }

    /// <summary>Current frame (valid after the first <see cref="Step"/>). The same buffer is reused.</summary>
    public TelemetryFrame Frame
    {
        get
        {
            if (!_initialised) Step();
            return _frame!;
        }
    }

    private string BuildYaml()
    {
        var inv = CultureInfo.InvariantCulture;
        var sb = new StringBuilder(8192);
        sb.Append("---\nWeekendInfo:\n");
        sb.Append(" TrackName: sim_track\n");
        sb.Append(" TrackID: 999\n");
        sb.Append(" TrackLength: ").Append(TrackLengthKm.ToString("0.00", inv)).Append(" km\n");
        sb.Append(" TrackDisplayName: ").Append(TrackName).Append('\n');
        sb.Append(" TrackConfigName: Grand Prix\n");
        sb.Append(" SessionID: 4242\n");
        sb.Append(" SubSessionID: 9001\n");
        sb.Append(" Official: ").Append(Official ? 1 : 0).Append('\n');
        sb.Append(" EventType: ").Append(EventType).Append('\n');
        sb.Append(" TeamRacing: ").Append(TeamRacing ? 1 : 0).Append('\n');
        sb.Append(" WeekendOptions:\n  IncidentLimit: 17\n");
        sb.Append("\nSessionInfo:\n Sessions:\n");
        for (int s = 0; s < Sessions.Count; s++)
        {
            var ss = Sessions[s];
            sb.Append(" - SessionNum: ").Append(s).Append('\n');
            sb.Append("   SessionLaps: ").Append(ss.Laps > 0 ? ss.Laps.ToString(inv) : "unlimited").Append('\n');
            sb.Append("   SessionTime: ").Append(ss.Laps > 0 ? "unlimited" : ss.DurationSec.ToString("0.0000", inv) + " sec").Append('\n');
            sb.Append("   SessionType: ").Append(ss.Type).Append('\n');
            if (_results.TryGetValue(s, out var res))
            {
                sb.Append("   ResultsPositions:\n");
                int pos = 1;
                var classPos = new Dictionary<int, int>();
                foreach (var c in res)
                {
                    int cp = classPos.TryGetValue(c.Class.Id, out int v) ? v : 0;
                    classPos[c.Class.Id] = cp + 1;
                    sb.Append("   - Position: ").Append(pos++).Append('\n');
                    sb.Append("     ClassPosition: ").Append(cp).Append('\n');
                    sb.Append("     CarIdx: ").Append(c.Idx).Append('\n');
                    sb.Append("     FastestTime: ").Append(c.BestLap.ToString("0.0000", inv)).Append('\n');
                    sb.Append("     LastTime: ").Append(c.LastLap.ToString("0.0000", inv)).Append('\n');
                    sb.Append("     LapsComplete: ").Append(Math.Max(0, c.LapCompleted)).Append('\n');
                }
            }
            else sb.Append("   ResultsPositions: \n");
        }

        // Grid for the race from the last qualifying result
        var qual = Enumerable.Range(0, _sessionNum).Reverse()
            .FirstOrDefault(s => Sessions[s].Type.Contains("Qual", StringComparison.OrdinalIgnoreCase) && _results.ContainsKey(s), -1);
        if (qual >= 0)
        {
            sb.Append("\nQualifyResultsInfo:\n Results:\n");
            var classPos = new Dictionary<int, int>();
            int pos = 0;
            foreach (var c in _results[qual])
            {
                int cp = classPos.TryGetValue(c.Class.Id, out int v) ? v : 0;
                classPos[c.Class.Id] = cp + 1;
                sb.Append(" - Position: ").Append(pos++).Append('\n');
                sb.Append("   ClassPosition: ").Append(cp).Append('\n');
                sb.Append("   CarIdx: ").Append(c.Idx).Append('\n');
            }
        }

        var player = Player;
        sb.Append("\nDriverInfo:\n");
        sb.Append(" DriverCarIdx: ").Append(PlayerIdx).Append('\n');
        sb.Append(" DriverCarFuelMaxLtr: ").Append(TankLiters.ToString("0.000", inv)).Append('\n');
        sb.Append(" DriverCarMaxFuelPct: ").Append(TankRestrictionPct.ToString("0.000", inv)).Append('\n');
        sb.Append(" DriverCarSLFirstRPM: 6800.000\n DriverCarSLShiftRPM: 7600.000\n DriverCarSLBlinkRPM: 7900.000\n");
        sb.Append(" DriverCarEstLapTime: ").Append(player.Class.EstLap.ToString("0.0000", inv)).Append('\n');
        sb.Append(" Drivers:\n");
        foreach (var c in Cars)
        {
            sb.Append(" - CarIdx: ").Append(c.Idx).Append('\n');
            sb.Append("   UserName: ").Append(c.Name).Append('\n');
            sb.Append("   AbbrevName: \n");
            sb.Append("   UserID: ").Append(c.UserId > 0 ? c.UserId : 100000 + c.Idx).Append('\n');
            if (TeamRacing)
            {
                sb.Append("   TeamID: ").Append(c.Team?.TeamId ?? 0).Append('\n');
                sb.Append("   TeamName: ").Append(c.Team?.Name ?? "").Append('\n');
            }
            sb.Append("   CarNumber: \"").Append(c.Number).Append("\"\n");
            sb.Append("   CarScreenName: ").Append(c.CarScreenName).Append('\n');
            if (c.CarPath.Length > 0) sb.Append("   CarPath: ").Append(c.CarPath).Append('\n');
            sb.Append("   CarIsPaceCar: 0\n");
            sb.Append("   IsSpectator: ").Append(c.IsSpectator ? 1 : 0).Append('\n');
            sb.Append("   CarClassID: ").Append(c.Class.Id).Append('\n');
            sb.Append("   CarClassShortName: ").Append(c.Class.ShortName).Append('\n');
            sb.Append("   CarClassColor: ").Append(c.Class.ColorHex).Append('\n');
            sb.Append("   CarClassEstLapTime: ").Append(c.Class.EstLap.ToString("0.0000", inv)).Append('\n');
            sb.Append("   IRating: ").Append(c.IRating).Append('\n');
            sb.Append("   LicString: ").Append(c.Lic).Append('\n');
            sb.Append("   LicColor: ").Append(c.LicColor).Append('\n');
        }
        sb.Append("...\n");
        return sb.ToString();
    }
}
