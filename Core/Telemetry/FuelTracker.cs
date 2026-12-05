using System;
using System.Collections.Generic;

namespace ApexHUD.Core.Telemetry;

/// <summary>How much the burn figures can be trusted.</summary>
public enum FuelConfidence
{
    /// <summary>No burn data at all.</summary>
    None = 0,
    /// <summary>Extrapolated from a partial lap — rough guide only.</summary>
    Estimate = 1,
    /// <summary>1–2 clean laps measured.</summary>
    Low = 2,
    /// <summary>3+ clean laps measured, outliers rejected.</summary>
    Good = 3
}

/// <summary>
/// Race: fuel to the end of this race session. Practice: practice, qualifying, warm-up, test drive — no "fuel to add
/// to the end of the session" (meaningless there); a planner for the event's race session instead.
/// </summary>
public enum FuelMode { Race = 0, Practice = 1 }

/// <summary>How the laps still to drive were determined.</summary>
public enum RaceEndBasis
{
    /// <summary>No race end known (practice, unlimited session, no pace yet).</summary>
    None = 0,
    /// <summary>Lap-limited race: the leader's laps left (SessionLapsRemainEx) and the paces decide when the player finishes.</summary>
    LapCount,
    /// <summary>Timed race: the overall leader takes the checkered flag at its first line crossing after the clock reaches zero.</summary>
    TimedByLeader,
    /// <summary>Timed race without leader data: the player's own pace stands in for the leader's (an estimate).</summary>
    TimedOwnPace,
    /// <summary>The checkered flag is out: only the rest of the current lap is left.</summary>
    LastLap,
    /// <summary>The player has taken the checkered flag.</summary>
    Finished
}

/// <summary>Where the refuel flow rate comes from. There is no built-in constant: without data there is no fill time.</summary>
public enum RefuelRateSource { None = 0, MeasuredNow = 1, MeasuredEarlier = 2, UserSetting = 3 }

/// <summary>One fuel-tracker input sample (taken from one telemetry frame).</summary>
public struct FuelSample
{
    public float FuelLiters;
    /// <summary>Allowed tank capacity (DriverCarFuelMaxLtr × DriverCarMaxFuelPct); ≤0 = unknown.</summary>
    public float TankLiters;
    public int Lap;
    public float LapDistPct;
    /// <summary>Driving the car (in the car, not in a replay).</summary>
    public bool IsOnTrack;
    public bool IsOnPitRoad;
    /// <summary>irsdk PitstopActive: pit service in progress.</summary>
    public bool PitServiceActive;
    public double SessionTime;
    public int SessionNum;
    /// <summary>irsdk SessionState (3 = parade laps, 4 = racing, 5 = checkered, 6 = cool down).</summary>
    public int SessionState;
    public SessionFlagMask Flags;
    /// <summary>SessionLapsRemainEx: the leader's laps left including its current lap (≥ 30000 = not lap-limited).</summary>
    public int SessionLapsRemain;
    /// <summary>Session clock, seconds (NaN = unknown, ≥ 600000 = unlimited).</summary>
    public double SessionTimeRemain;
    /// <summary>Reference lap of the player's class from SessionInfo (fallback pace).</summary>
    public float ReferenceLapSec;
    public bool IsRaceSession;

    /// <summary>The overall race leader (most race progress) is known.</summary>
    public bool HasLeader;
    public bool LeaderIsPlayer;
    public float LeaderLapDistPct;
    /// <summary>Leader pace range, seconds per lap (≤0 = unknown).</summary>
    public float LeaderLapSecLo, LeaderLapSecHi;

    /// <summary>The event's race session for the practice planner: laps (0 = not lap-limited) and seconds (0 = untimed).</summary>
    public int PlanRaceLaps;
    public double PlanRaceSeconds;
    /// <summary>Fastest class reference lap ÷ player class reference lap (≤ 1; 1 = single class or unknown).</summary>
    public float PlanLeaderLapRatio;
}

/// <summary>
/// One completed refuel of the player's car, observed during pit service (a fuel rise while PitstopActive).
/// Start is the last sample before the level started rising (where <see cref="FuelBeforeLiters"/> was read), End the
/// last sample where it still rose (<see cref="FuelAfterLiters"/>); times are session seconds of <see cref="SessionNum"/>.
/// <see cref="RateLps"/> is the flow rate measured the same way as <see cref="FuelTracker.MeasuredRefuelRate"/>
/// (0.5 s trimmed at both ends), 0 when the fill was too short or irregular to measure one.
/// </summary>
public readonly record struct RefuelObservation(
    int SessionNum,
    double StartSessionTime,
    double EndSessionTime,
    float FuelBeforeLiters,
    float FuelAfterLiters,
    float RateLps)
{
    /// <summary>Litres added.</summary>
    public float Liters => FuelAfterLiters - FuelBeforeLiters;
    /// <summary>Fill duration, seconds.</summary>
    public double Seconds => EndSessionTime - StartSessionTime;
    /// <summary>A flow rate was measured for this fill.</summary>
    public bool HasRate => RateLps > 0f;
}

/// <summary>User settings and stored knowledge the tracker needs.</summary>
public readonly record struct FuelOptions(
    double MarginLaps = 1.0,
    string CalcMode = "Avg",
    float RefuelRateSetting = 0f,
    float StoredRefuelRate = 0f,
    bool TimedRaceExtraLap = false);

/// <summary>
/// The race-end rules as pure functions. Verified against the user's own iRacing recordings (FuelRealDataTests):
/// SessionLapsRemainEx is the leader's laps left including its current lap; a timed race ends when the overall leader
/// crosses the line for the first time after the clock reached zero (checkered 0–70 s after zero in all 16 recorded
/// finishes, never a lap later); every other car finishes at its first crossing after that.
/// </summary>
public static class RaceEndModel
{
    /// <summary>
    /// Laps the player still drives (the rest of the current lap included) when the race is ended by the leader
    /// <paramref name="leaderFinishSec"/> seconds from now: the player finishes at its first line crossing after that.
    /// </summary>
    public static double PlayerLapsUntil(double leaderFinishSec, double playerFracLeft, double playerLapSec)
    {
        double first = playerFracLeft * playerLapSec;
        if (!(playerLapSec > 0) || leaderFinishSec <= first) return playerFracLeft;
        double more = Math.Ceiling((leaderFinishSec - first) / playerLapSec - 1e-9);
        return playerFracLeft + more;
    }

    /// <summary>Seconds until the leader finishes a lap-limited race (laps left counted with its current lap).</summary>
    public static double LeaderFinishLaps(int leaderLapsLeft, double leaderFracLeft, double leaderLapSec)
        => leaderFracLeft * leaderLapSec + Math.Max(0, leaderLapsLeft - 1) * leaderLapSec;

    /// <summary>
    /// Seconds until the leader takes the checkered flag in a timed race: its first line crossing at or after the
    /// clock reaching zero (plus one lap where the series adds a final lap).
    /// </summary>
    public static double LeaderFinishTimed(double timeRemain, double leaderFracLeft, double leaderLapSec, bool extraLap)
    {
        double t = leaderFracLeft * leaderLapSec;
        if (timeRemain > t) t += Math.Ceiling((timeRemain - t) / leaderLapSec - 1e-9) * leaderLapSec;
        return extraLap ? t + leaderLapSec : t;
    }
}

/// <summary>
/// Fuel statistics and strategy for the player's car.
///
/// Burn: a lap is clean only when driven completely on track under green, without pit road, refuelling, reset, tow,
/// teleport, garage, and inside the racing state of a race. Statistics use the last <see cref="StatsWindow"/> clean
/// laps: laps more than 12 % from their median are outliers, but when the last three laps agree with each other
/// (within 6 %) and differ from that median by more than 6 % they become the new reference — a new burn level
/// (fuel saving, engine map, rain, a driver change) is adopted after three laps instead of being rejected forever.
/// Clean laps survive the lap counter going backwards and session changes inside one event (the car and track are
/// the same); <see cref="Reset"/> is for a new event, car or source.
///
/// Race end: <see cref="RaceEndModel"/> with the overall leader's position and pace; pace uncertainty gives a range
/// of laps, fuel is planned for its conservative end. The rest of the current lap is the rest of it, weighted by
/// where on the lap fuel is used (profile of the last clean lap), never counted as a full lap.
///
/// Refuel: flow rates are measured during real pit service; nothing is assumed (no fill time without a rate).
/// Every completed fill is also queued as a <see cref="RefuelObservation"/> for a second consumer
/// (<see cref="TryTakeRefuelObservation"/>), independent of <see cref="TakeNewRefuelMeasurement"/>.
/// </summary>
public sealed class FuelTracker
{
    public const int StatsWindow = 6;
    public const float OutlierFraction = 0.12f;
    public const float RegimeAgreement = 0.06f;
    private const int MaxLaps = 24;
    private const int ProfileBins = 50;
    private const float RefuelNetRiseLiters = 0.2f;
    /// <summary>Completed fills kept until taken; the oldest is dropped beyond that (nobody may be taking them).</summary>
    public const int RefuelObservationCapacity = 8;
    /// <summary>A fill must add at least this much to be observed (float jitter during pit service is not a refuel).</summary>
    public const float MinRefuelObservationLiters = RefuelNetRiseLiters;
    /// <summary>The sample before the first rise counts as the fill start only when it is at most this old.</summary>
    private const double RefuelStartMaxGapSec = 1.0;
    /// <summary>Share of the track a lap must cover to count (a lap counter that ticks at a pit exit is not a lap).</summary>
    public const float MinLapCoverage = 0.9f;

    private struct CleanLap
    {
        public float Burn;
        public float LapSec;
        public int SessionNum;
    }

    private readonly List<CleanLap> _laps = new();
    private int _lapsVersion, _statsVersion = -1, _statsSession = int.MinValue;
    private float _statsRefLap = float.NaN;
    private BurnStats _stats;
    private Pace _pace;

    private int _sessionNum = int.MinValue;
    private int _lastLap = int.MinValue;
    private float _lapStartFuel = -1f;
    private float _lapMinFuel = float.MaxValue;
    private double _lapStartTime = -1;
    private bool _lapDirty;
    private bool _seenTrack;
    private float _lastFuel = -1f;
    private float _lastPct = -1f;
    private float _lapCoverage;
    private double _lastLapIncrementTime = double.NaN;

    // Fuel used since the lap start at each profile bin boundary (NaN = boundary not observed this lap)
    private readonly float[] _curProfile = new float[ProfileBins + 1];
    private int _profileBin = -1;
    private float _profPrevPct, _profPrevUsed;
    // Cumulative fraction of a lap's fuel at each bin boundary, from the last clean lap (null = linear)
    private float[]? _refProfile;

    private readonly List<(double T, float Fuel)> _refuel = new();
    private double _refuelLastRise = double.NaN;
    private bool _newRefuelMeasurement;
    private double _prevSampleTime = double.NaN;
    private double _refuelStartTime;
    private float _refuelStartFuel;
    private int _refuelSessionNum;
    // Preallocated and bounded: enqueueing below capacity never allocates
    private readonly Queue<RefuelObservation> _refuelObservations = new(RefuelObservationCapacity);

    private int _checkeredLap = int.MinValue;
    private bool _finished;

    public float LastLapBurn { get; private set; }
    public int CleanLapCount => _laps.Count;
    public int RejectedLapCount { get; private set; }
    /// <summary>Flow rate measured during this run's pit service (L/s), 0 = none yet.</summary>
    public float MeasuredRefuelRate { get; private set; }

    /// <summary>True once after a new refuel rate was measured (the caller may persist it).</summary>
    public bool TakeNewRefuelMeasurement(out float rate)
    {
        rate = MeasuredRefuelRate;
        bool n = _newRefuelMeasurement;
        _newRefuelMeasurement = false;
        return n;
    }

    /// <summary>Completed fills waiting in the queue.</summary>
    public int PendingRefuelObservations => _refuelObservations.Count;
    /// <summary>Completed fills dropped because the queue was full (since the last <see cref="Reset"/>).</summary>
    public int DroppedRefuelObservations { get; private set; }

    /// <summary>
    /// Takes the oldest completed fill, once (one-shot queue). Independent of <see cref="TakeNewRefuelMeasurement"/>:
    /// taking one never consumes the other.
    /// </summary>
    public bool TryTakeRefuelObservation(out RefuelObservation observation)
        => _refuelObservations.TryDequeue(out observation);

    public void Reset()
    {
        _laps.Clear();
        _lapsVersion++;
        _sessionNum = int.MinValue;
        _lastLap = int.MinValue;
        _lapStartFuel = -1f;
        _lapMinFuel = float.MaxValue;
        _lapStartTime = -1;
        _lapDirty = false;
        _seenTrack = false;
        _lastFuel = -1f;
        _lastPct = -1f;
        _lastLapIncrementTime = double.NaN;
        Array.Fill(_curProfile, float.NaN);
        _profileBin = -1;
        _refProfile = null;
        _refuel.Clear();
        _refuelLastRise = double.NaN;
        _newRefuelMeasurement = false;
        _prevSampleTime = double.NaN;
        _refuelObservations.Clear();
        DroppedRefuelObservations = 0;
        MeasuredRefuelRate = 0f;
        _checkeredLap = int.MinValue;
        _finished = false;
        LastLapBurn = 0f;
        RejectedLapCount = 0;
    }

    public FuelTelemetry Update(in FuelSample s, double safetyMarginLaps, string calcMode = "Avg")
        => Update(s, new FuelOptions(safetyMarginLaps, calcMode));

    public FuelTelemetry Update(in FuelSample s, in FuelOptions o)
    {
        float fuel = float.IsFinite(s.FuelLiters) ? Math.Max(0f, s.FuelLiters) : 0f;
        if (s.SessionNum != _sessionNum)
        {
            // New session of the same event: the lap in progress cannot be completed cleanly; statistics stay
            if (_sessionNum != int.MinValue) _lapDirty = true;
            _sessionNum = s.SessionNum;
            _lastLap = int.MinValue;
            _lastPct = -1f;
            _checkeredLap = int.MinValue;
            _finished = false;
        }
        TrackRefuel(s, fuel);
        TrackLap(s, fuel);

        if (_statsVersion != _lapsVersion || _statsSession != s.SessionNum || _statsRefLap != s.ReferenceLapSec)
        {
            _stats = Stats();
            _pace = OwnPace(s);
            _statsVersion = _lapsVersion;
            _statsSession = s.SessionNum;
            _statsRefLap = s.ReferenceLapSec;
        }
        var st = _stats;
        FuelConfidence conf = st.Count >= 3 ? FuelConfidence.Good : st.Count > 0 ? FuelConfidence.Low : FuelConfidence.None;
        float pct = s.LapDistPct >= 0f ? Math.Clamp(s.LapDistPct, 0f, 1f) : 0f;
        float usedThisLap = !_lapDirty && _lapStartFuel > 0f ? Math.Max(0f, _lapStartFuel - fuel) : 0f;
        float currentBurn = 0f;
        if (!_lapDirty && s.IsOnTrack && pct > 0.15f && usedThisLap > 0.01f)
        {
            float f = ProfileFraction(pct);
            if (f > 0.05f) currentBurn = usedThisLap / f;
            if (currentBurn > 60f) currentBurn = 0f;
        }

        float burn = calcModeBurn(o.CalcMode, st);
        if (burn <= 0.05f && currentBurn > 0.05f)
        {
            burn = currentBurn; // no clean lap yet: the lap in progress, clearly flagged
            conf = FuelConfidence.Estimate;
        }
        bool hasBurn = burn > 0.05f;
        float conservative = Math.Max(burn, st.Max);

        var pace = _pace;
        var end = RaceLaps(s, o, pace, pct);

        float tank = s.TankLiters > 0.5f ? s.TankLiters : 0f;
        float room = tank > 0f ? Math.Max(0f, tank - fuel) : 0f;
        double fracLeft = 1.0 - pct;
        double remFuelFrac = 1.0 - ProfileFraction(pct);
        // Fuel for `laps` laps from here (the rest of the current lap weighted by the lap's fuel profile)
        float Need(double laps, float b) => laps <= 0 ? 0f : (float)(b * Math.Max(0.0, remFuelFrac + (laps - fracLeft)));

        bool race = s.IsRaceSession && end.Basis != RaceEndBasis.None;
        double margin = Math.Max(0.0, o.MarginLaps);
        float needExp = hasBurn && race ? Need(end.Exp, burn) : 0f;
        float addMin = hasBurn && race ? Math.Max(0f, Need(end.Exp, st.Avg > 0.05f ? st.Avg : burn) - fuel) : 0f;
        float addRec = hasBurn && race && end.Max > 0 ? Math.Max(0f, Need(end.Max + margin, burn) - fuel) : 0f;
        float addSafe = hasBurn && race && end.Max > 0 ? Math.Max(0f, Need(end.Max + margin, conservative) - fuel) : 0f;

        var (rate, rateSource) = o.RefuelRateSetting > 0.05f ? (o.RefuelRateSetting, RefuelRateSource.UserSetting)
            : MeasuredRefuelRate > 0.05f ? (MeasuredRefuelRate, RefuelRateSource.MeasuredNow)
            : o.StoredRefuelRate > 0.05f ? (o.StoredRefuelRate, RefuelRateSource.MeasuredEarlier)
            : (0f, RefuelRateSource.None);

        // Laps' worth of fuel to the finish (the rest of this lap weighted by the profile): expected, and
        // conservative end + margin — the multiplier behind "add" for any burn figure the UI shows.
        double lapsEquivalent = race && end.Exp > 0 ? Math.Max(0.0, remFuelFrac + (end.Exp - fracLeft)) : 0;
        double lapsEquivalentRec = race && end.Max > 0 ? Math.Max(0.0, remFuelFrac + (end.Max + margin - fracLeft)) : 0;
        float target = lapsEquivalent > 0.25 ? (float)(fuel / lapsEquivalent) : 0f;
        var t = new FuelTelemetry
        {
            Mode = s.IsRaceSession ? FuelMode.Race : FuelMode.Practice,
            FuelLevelLiters = fuel,
            FuelMaxLiters = tank,
            HasTankCapacity = tank > 0f,
            FuelPct = tank > 0f ? Math.Clamp(fuel / tank, 0f, 1f) : 0f,
            LastLapBurn = LastLapBurn,
            AvgLapBurn = st.Avg > 0.05f ? st.Avg : (conf == FuelConfidence.Estimate ? burn : 0f),
            MinLapBurn = st.Min,
            MaxLapBurn = st.Max,
            CurrentLapBurn = currentBurn,
            BurnUsed = hasBurn ? burn : 0f,
            CleanLaps = _laps.Count,
            StatsLaps = st.Count,
            BurnFromEarlierSession = st.Count > 0 && st.AllFromOtherSessions,
            Confidence = conf,
            EstLapsOnFuel = hasBurn ? fuel / burn : 0f,
            MinutesOnFuel = hasBurn && pace.Mid > 0 ? fuel / burn * (float)pace.Mid / 60f : 0f,
            RaceEndBasis = s.IsRaceSession ? end.Basis : RaceEndBasis.None,
            RaceLapsRemaining = race ? (float)end.Exp : 0f,
            RaceLapsRemainingMin = race ? (float)end.Min : 0f,
            RaceLapsRemainingMax = race ? (float)end.Max : 0f,
            RaceLapsRemainingIsEstimate = race && (end.Basis is RaceEndBasis.TimedByLeader or RaceEndBasis.TimedOwnPace || end.Max - end.Min > 0.01),
            // The session is time-limited (also after the checkered flag, when only the last lap is left)
            IsTimedRace = s.IsRaceSession && !(s.SessionLapsRemain is > 0 and < 30000)
                && double.IsFinite(s.SessionTimeRemain) && s.SessionTimeRemain < 600000,
            FuelToFinishLiters = needExp,
            FuelToAddLiters = addRec,
            FuelToAddMinLiters = addMin,
            FuelToAddSafeLiters = addSafe,
            FinishFuelLaps = (float)lapsEquivalent,
            FinishFuelLapsRec = (float)lapsEquivalentRec,
            FuelSurplusLiters = hasBurn && race && end.Max > 0 ? fuel - (float)(lapsEquivalentRec * burn) : 0f,
            FuelAtFinishLiters = hasBurn && race && end.Exp > 0 ? fuel - needExp : 0f,
            RefuelRateLps = rate,
            RefuelRateSource = rateSource,
            EstRefuelSeconds = rate > 0.05f && addRec > 0.1f ? Math.Min(addRec, tank > 0f ? room : addRec) / rate : 0f,
            PitStopsRemaining = !hasBurn || !race || addRec <= 0.1f ? 0 : tank > 1f ? (int)Math.Ceiling(addRec / tank) : -1,
            TargetBurnPerLap = target,
            SaveNeededPerLap = hasBurn && target > 0f ? Math.Max(0f, burn - target) : 0f,
            HasReliableBurn = conf >= FuelConfidence.Low,
            HasBurnEstimate = hasBurn,
            IsLowFuel = hasBurn && fuel / burn < 2.0f && (!race || end.Exp <= 0 || fuel < needExp),
            IsPitWindowOpen = hasBurn && race && addRec > 0.2f && tank > 0f && room >= addRec,
            PitRequired = hasBurn && race && end.Exp > 0 && addMin > 0.05f
        };
        if (!s.IsRaceSession) Plan(s, o, t, burn, hasBurn, pace, tank);
        return t;
    }

    private static float calcModeBurn(string? mode, in BurnStats st) => mode switch
    {
        "Last" when st.Last > 0.05f => st.Last,
        "Max" when st.Max > 0.05f => st.Max,
        _ => st.Avg
    };

    // ---------------------------------------------------------------- tracking

    private void TrackRefuel(in FuelSample s, float fuel)
    {
        double prevT = _prevSampleTime;
        _prevSampleTime = s.SessionTime;
        bool rising = _lastFuel >= 0f && fuel > _lastFuel + 0.0005f;
        if (s.PitServiceActive && rising)
        {
            if (_refuel.Count == 0)
            {
                // Observation start: the previous sample (the level before the rise), unless it is stale or later
                bool prevUsable = double.IsFinite(prevT) && s.SessionTime >= prevT && s.SessionTime - prevT <= RefuelStartMaxGapSec;
                _refuelStartTime = prevUsable ? prevT : s.SessionTime;
                _refuelStartFuel = prevUsable ? _lastFuel : fuel;
                _refuelSessionNum = s.SessionNum;
            }
            _refuel.Add((s.SessionTime, fuel));
            _refuelLastRise = s.SessionTime;
            return;
        }
        if (_refuel.Count == 0) return;
        if (s.PitServiceActive && s.SessionTime - _refuelLastRise < 0.5 && s.SessionTime >= _refuelLastRise) return;

        // The fill ended: flow over the rising part, 0.5 s trimmed at both ends (valve opening / closing)
        var first = _refuel[0];
        var last = _refuel[^1];
        float observedRate = 0f;
        if (last.T - first.T >= 2.0)
        {
            int a = 0, b = _refuel.Count - 1;
            while (a < b && _refuel[a].T - first.T < 0.5) a++;
            while (b > a && last.T - _refuel[b].T < 0.5) b--;
            double dt = _refuel[b].T - _refuel[a].T;
            if (dt >= 1.0)
            {
                double r = (_refuel[b].Fuel - _refuel[a].Fuel) / dt;
                if (r is >= 0.3 and <= 15.0)
                {
                    MeasuredRefuelRate = (float)r;
                    _newRefuelMeasurement = true;
                    observedRate = (float)r;
                }
            }
        }
        ObserveRefuel(new RefuelObservation(_refuelSessionNum, _refuelStartTime, last.T, _refuelStartFuel, last.Fuel, observedRate));
        _refuel.Clear();
    }

    /// <summary>Queues a completed fill for <see cref="TryTakeRefuelObservation"/>; runs once per fill, never per frame.</summary>
    private void ObserveRefuel(in RefuelObservation o)
    {
        if (!(o.Liters >= MinRefuelObservationLiters)) return;
        if (_refuelObservations.Count >= RefuelObservationCapacity)
        {
            _refuelObservations.Dequeue();
            DroppedRefuelObservations++;
        }
        _refuelObservations.Enqueue(o);
    }

    private void TrackLap(in FuelSample s, float fuel)
    {
        // Fuel going UP from the lowest point of this lap (refuel, reset, fast repair): not a clean lap.
        // A net rise is used, so small float jitter between frames never marks a lap dirty.
        _lapMinFuel = Math.Min(_lapMinFuel, fuel);
        if (_lastFuel >= 0f && fuel > _lapMinFuel + RefuelNetRiseLiters)
        {
            _lapDirty = true;
            _lapStartFuel = fuel;
            _lapMinFuel = fuel;
        }
        _lastFuel = fuel;

        if (!s.IsOnTrack || s.Lap < 0)
        {
            if (_seenTrack) _lapDirty = true;
            _lastPct = -1f;
            return;
        }

        bool caution = (s.Flags & (SessionFlagMask.Caution | SessionFlagMask.CautionWaving)) != 0;
        if (s.IsOnPitRoad || caution || (s.IsRaceSession && s.SessionState != 4))
            _lapDirty = true;

        if (_lastPct >= 0f && s.LapDistPct >= 0f)
        {
            float d = s.LapDistPct - _lastPct;
            bool wrap = _lastPct > 0.9f && s.LapDistPct < 0.1f;
            if (!wrap && Math.Abs(d) > 0.1f) _lapDirty = true; // teleport / tow
            else if (wrap) _lapCoverage += 1f - _lastPct + s.LapDistPct;
            else if (d > 0f) _lapCoverage += d;
        }
        _lastPct = s.LapDistPct;

        if (_lastLap == int.MinValue)
        {
            StartLap(s, fuel, dirty: s.IsOnPitRoad || s.LapDistPct > 0.03f); // joined mid-lap
            _seenTrack = true;
            return;
        }

        if (s.Lap < _lastLap)
        {
            // Counter went backwards (reset to the pits, tow, new run): this lap is lost, the statistics are not
            RejectedLapCount++;
            StartLap(s, fuel, dirty: true);
            return;
        }

        if (s.Lap > _lastLap)
        {
            bool single = s.Lap == _lastLap + 1;
            float burned = _lapStartFuel - fuel;
            double lapTime = _lapStartTime >= 0 ? s.SessionTime - _lapStartTime : -1;
            if (single && !_lapDirty && _lapCoverage >= MinLapCoverage && _lapStartFuel > 0f && burned > 0.05f && burned < 60f && lapTime > 5 && lapTime < 3600)
            {
                LastLapBurn = burned;
                _laps.Add(new CleanLap { Burn = burned, LapSec = (float)lapTime, SessionNum = s.SessionNum });
                if (_laps.Count > MaxLaps) _laps.RemoveAt(0);
                _lapsVersion++;
                CloseProfile(burned);
            }
            else
            {
                RejectedLapCount++;
            }
            _lastLapIncrementTime = s.SessionTime;
            StartLap(s, fuel, dirty: s.IsOnPitRoad);
            return;
        }

        RecordProfile(s.LapDistPct, fuel);
    }

    private void StartLap(in FuelSample s, float fuel, bool dirty)
    {
        _lastLap = s.Lap;
        _lapStartFuel = fuel;
        _lapMinFuel = fuel;
        _lapStartTime = s.SessionTime;
        _lapDirty = dirty;
        _lapCoverage = 0f;
        Array.Fill(_curProfile, float.NaN);
        _curProfile[0] = 0f;
        _profileBin = 0;
        _profPrevPct = Math.Max(0f, s.LapDistPct);
        _profPrevUsed = 0f;
        RecordProfile(s.LapDistPct, fuel);
    }

    private void RecordProfile(float pct, float fuel)
    {
        if (pct < 0f || _lapStartFuel <= 0f) return;
        int bin = Math.Clamp((int)(pct * ProfileBins), 0, ProfileBins - 1);
        float used = Math.Max(0f, _lapStartFuel - fuel);
        while (_profileBin < bin)
        {
            // Fuel used exactly at the boundary, interpolated between the previous sample and this one
            _profileBin++;
            float edge = (float)_profileBin / ProfileBins;
            float span = pct - _profPrevPct;
            float k = span > 1e-6f ? Math.Clamp((edge - _profPrevPct) / span, 0f, 1f) : 1f;
            _curProfile[_profileBin] = _profPrevUsed + (used - _profPrevUsed) * k;
        }
        _profPrevPct = pct;
        _profPrevUsed = used;
    }

    private void CloseProfile(float burned)
    {
        // Needs (almost) every boundary seen, otherwise the previous reference profile stays
        int seen = 0;
        for (int i = 1; i < ProfileBins; i++) if (!float.IsNaN(_curProfile[i])) seen++;
        if (seen < ProfileBins - 3 || burned <= 0.05f) return;
        var p = new float[ProfileBins + 1];
        float prev = 0f;
        for (int i = 0; i <= ProfileBins; i++)
        {
            float v = i == ProfileBins ? 1f : float.IsNaN(_curProfile[i]) ? prev : Math.Clamp(_curProfile[i] / burned, prev, 1f);
            p[i] = v;
            prev = v;
        }
        _refProfile = p;
    }

    /// <summary>Fraction of a lap's fuel used by lap position <paramref name="pct"/> (linear without a profile).</summary>
    private float ProfileFraction(float pct)
    {
        pct = Math.Clamp(pct, 0f, 1f);
        var p = _refProfile;
        if (p == null) return pct;
        float x = pct * ProfileBins;
        int i = Math.Min((int)x, ProfileBins - 1);
        return p[i] + (p[i + 1] - p[i]) * (x - i);
    }

    // ---------------------------------------------------------------- statistics

    private readonly struct BurnStats
    {
        public readonly float Avg, Min, Max, Last;
        public readonly int Count;
        public readonly bool AllFromOtherSessions;
        public BurnStats(float avg, float min, float max, float last, int count, bool other)
        { Avg = avg; Min = min; Max = max; Last = last; Count = count; AllFromOtherSessions = other; }
    }

    private BurnStats Stats()
    {
        int n = Math.Min(StatsWindow, _laps.Count);
        if (n == 0) return default;
        var w = new List<int>(n);
        for (int i = _laps.Count - n; i < _laps.Count; i++) w.Add(i);

        float median = Median(w, i => _laps[i].Burn);
        if (w.Count >= 4)
        {
            // A new, stable burn level: the last three laps agree with each other but not with the window
            var last3 = w.GetRange(w.Count - 3, 3);
            float m3 = Median(last3, i => _laps[i].Burn);
            float lo = float.MaxValue, hi = float.MinValue;
            foreach (int i in last3) { lo = Math.Min(lo, _laps[i].Burn); hi = Math.Max(hi, _laps[i].Burn); }
            if (hi - lo <= m3 * RegimeAgreement && Math.Abs(m3 - median) > median * RegimeAgreement)
            {
                w = last3;
                median = m3;
            }
        }

        float sum = 0f, min = float.MaxValue, max = 0f;
        int kept = 0;
        bool allOther = true;
        foreach (int i in w)
        {
            float b = _laps[i].Burn;
            if (w.Count >= 3 && Math.Abs(b - median) > median * OutlierFraction) continue;
            sum += b; min = Math.Min(min, b); max = Math.Max(max, b);
            kept++;
            if (_laps[i].SessionNum == _sessionNum) allOther = false;
        }
        if (kept == 0) return new BurnStats(median, median, median, _laps[^1].Burn, 1, false);
        return new BurnStats(sum / kept, min, max, _laps[^1].Burn, kept, allOther);
    }

    private static float Median(List<int> idx, Func<int, float> value)
    {
        var tmp = new float[idx.Count];
        for (int k = 0; k < tmp.Length; k++) tmp[k] = value(idx[k]);
        Array.Sort(tmp);
        int m = tmp.Length / 2;
        return tmp.Length % 2 == 1 ? tmp[m] : 0.5f * (tmp[m - 1] + tmp[m]);
    }

    private readonly record struct Pace(double Lo, double Mid, double Hi);

    /// <summary>Own pace: clean laps of this session (else of earlier sessions), else the class reference ±3 %.</summary>
    private Pace OwnPace(in FuelSample s)
    {
        var times = new List<float>();
        for (int i = _laps.Count - 1; i >= 0 && times.Count < 5; i--)
            if (_laps[i].SessionNum == s.SessionNum) times.Add(_laps[i].LapSec);
        if (times.Count < 2)
        {
            times.Clear();
            for (int i = _laps.Count - 1; i >= 0 && times.Count < 5; i--) times.Add(_laps[i].LapSec);
        }
        if (times.Count == 0)
        {
            float r = s.ReferenceLapSec;
            return r > 10f ? new Pace(r * 0.97, r, r * 1.03) : default;
        }
        times.Sort();
        double mid = times.Count % 2 == 1 ? times[times.Count / 2] : 0.5 * (times[times.Count / 2 - 1] + times[times.Count / 2]);
        double lo = Math.Min(times[0], mid * 0.995), hi = Math.Max(times[^1], mid * 1.005);
        return new Pace(lo, mid, hi);
    }

    // ---------------------------------------------------------------- race end

    private readonly record struct EndRange(double Exp, double Min, double Max, RaceEndBasis Basis);

    private EndRange RaceLaps(in FuelSample s, in FuelOptions o, Pace own, float pct)
    {
        if (!s.IsRaceSession) return default;
        double fracLeft = 1.0 - pct;

        if (s.SessionState >= 5 || (s.Flags & SessionFlagMask.Checkered) != 0)
        {
            if (_checkeredLap == int.MinValue)
            {
                _checkeredLap = s.Lap;
                // The leader's own crossing raises the flag: the player who leads has finished at that crossing
                if (s.LeaderIsPlayer && !double.IsNaN(_lastLapIncrementTime) && s.SessionTime - _lastLapIncrementTime < 2.0)
                    _finished = true;
            }
            if (s.Lap > _checkeredLap) _finished = true;
            return _finished ? new EndRange(0, 0, 0, RaceEndBasis.Finished) : new EndRange(fracLeft, fracLeft, fracLeft, RaceEndBasis.LastLap);
        }

        bool lapLimited = s.SessionLapsRemain is > 0 and < 30000;
        bool timed = !lapLimited && double.IsFinite(s.SessionTimeRemain) && s.SessionTimeRemain < 600000;
        if (!lapLimited && !timed) return default;

        // Before the green: the race starts at the line, after the rest of the pace lap (0–1 lap when not rolling yet)
        bool preGreen = s.SessionState < 4;
        double formLo = 0, formHi = 0;
        if (preGreen)
        {
            formLo = s.SessionState == 3 && s.IsOnTrack ? fracLeft : 0;
            formHi = s.SessionState == 3 && s.IsOnTrack ? fracLeft : 1;
        }

        if (lapLimited && (preGreen || !s.HasLeader || s.LeaderIsPlayer))
        {
            // The player leads (or the race has not started): its laps are the leader's laps, exactly
            double laps = preGreen ? s.SessionLapsRemain : fracLeft + (s.SessionLapsRemain - 1);
            return new EndRange(laps + (formLo + formHi) / 2, laps + formLo, laps + formHi, RaceEndBasis.LapCount);
        }

        if (own.Mid <= 0) return default;
        bool leaderKnown = s.HasLeader && !s.LeaderIsPlayer && s.LeaderLapSecLo > 10f && s.LeaderLapSecHi >= s.LeaderLapSecLo;
        double leaderFrac = preGreen ? 1.0 : leaderKnown ? 1.0 - Math.Clamp(s.LeaderLapDistPct, 0f, 1f) : fracLeft;
        double playerFrac = preGreen ? 1.0 : fracLeft;
        double llLo = leaderKnown ? s.LeaderLapSecLo : own.Lo;
        double llHi = leaderKnown ? s.LeaderLapSecHi : own.Hi;
        double llMid = leaderKnown ? 0.5 * (llLo + llHi) : own.Mid;
        bool extra = o.TimedRaceExtraLap;
        int lapsLeft = s.SessionLapsRemain;
        double timeLeft = s.SessionTimeRemain;

        double Laps(double lp, double ll)
        {
            // Without leader data the player is its own leader: its finish is the leader's finish
            double frac = leaderKnown ? leaderFrac : playerFrac;
            double pace = leaderKnown ? ll : lp;
            double tl = lapLimited
                ? RaceEndModel.LeaderFinishLaps(lapsLeft, frac, pace)
                : RaceEndModel.LeaderFinishTimed(timeLeft, frac, pace, extra);
            return RaceEndModel.PlayerLapsUntil(tl, playerFrac, lp);
        }

        // Fewer laps: slow player, fast leader; more laps: fast player, slow leader (both monotone)
        double exp = Laps(own.Mid, llMid);
        double min = Math.Min(exp, Math.Min(Laps(own.Hi, llLo), Laps(own.Hi, llHi)));
        double max = Math.Max(exp, Math.Max(Laps(own.Lo, llHi), Laps(own.Lo, llLo)));
        var basis = lapLimited ? RaceEndBasis.LapCount : leaderKnown ? RaceEndBasis.TimedByLeader : RaceEndBasis.TimedOwnPace;
        return new EndRange(exp + (formLo + formHi) / 2, min + formLo, max + formHi, basis);
    }

    // ---------------------------------------------------------------- practice planner

    private static void Plan(in FuelSample s, in FuelOptions o, FuelTelemetry t, float burn, bool hasBurn, Pace own, float tank)
    {
        if (s.PlanRaceLaps <= 0 && !(s.PlanRaceSeconds > 0)) return;
        t.HasRacePlan = true;
        t.PlanRaceLaps = s.PlanRaceLaps;
        t.PlanRaceMinutes = s.PlanRaceSeconds > 0 ? (float)(s.PlanRaceSeconds / 60.0) : 0f;
        double lo, hi;
        if (s.PlanRaceLaps > 0)
        {
            lo = s.PlanRaceLaps;
            hi = s.PlanRaceLaps;
        }
        else
        {
            if (own.Mid <= 0) return;
            // Everyone starts at the line; the overall leader may be a faster class (reference lap ratio)
            double ratio = s.PlanLeaderLapRatio is > 0.3f and <= 1f ? s.PlanLeaderLapRatio : 1.0;
            double raceSec = s.PlanRaceSeconds;
            bool extra = o.TimedRaceExtraLap;
            double Laps(double lp, double ll) => RaceEndModel.PlayerLapsUntil(
                RaceEndModel.LeaderFinishTimed(raceSec, 1.0, ll, extra), 1.0, lp);
            lo = Math.Min(Laps(own.Hi, own.Lo * ratio), Laps(own.Hi, own.Hi * ratio));
            hi = Math.Max(Laps(own.Lo, own.Hi * ratio), Laps(own.Lo, own.Lo * ratio));
        }
        t.PlanLapsMin = (float)lo;
        t.PlanLapsMax = (float)(hi + 1.0); // the pace lap before the start (measured 0–0.94 laps)
        if (!hasBurn) return;
        float need = (float)((hi + 1.0 + Math.Max(0, o.MarginLaps)) * burn);
        t.PlanFuelLiters = need;
        t.PlanStops = tank > 0.5f ? Math.Max(0, (int)Math.Ceiling((need - tank) / tank - 1e-6)) : -1;
    }
}
