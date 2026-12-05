using System;
using System.Collections.Generic;

namespace ApexHUD.Core.Telemetry;

/// <summary>How much the fuel numbers can be trusted.</summary>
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

/// <summary>One fuel-tracker input sample (taken from one telemetry frame).</summary>
public struct FuelSample
{
    public float FuelLiters;
    /// <summary>Usable tank capacity (restriction already applied); ≤0 = unknown.</summary>
    public float TankLiters;
    public int Lap;
    public float LapDistPct;
    public bool IsOnTrack;
    public bool IsOnPitRoad;
    public double SessionTime;
    /// <summary>irsdk SessionState (4 = racing).</summary>
    public int SessionState;
    public SessionFlagMask Flags;
    public int SessionLapsRemain;
    public double SessionTimeRemain;
    /// <summary>Reference lap from SessionInfo (fallback pace for timed races).</summary>
    public float ReferenceLapSec;
    public bool IsRaceSession;
}

/// <summary>
/// Robust per-lap fuel statistics.
///
/// A lap is "clean" (used for statistics) only if it was driven completely on track, under green
/// (no full-course caution), without pit road, refuelling, reset/tow, and inside the racing session state.
/// The burn estimate is the mean of recent clean laps after rejecting laps more than 12% away from their
/// median, so one anomalous lap cannot skew the prediction. Confidence is reported so the UI never shows
/// false precision.
/// </summary>
public sealed class FuelTracker
{
    private const int Window = 8;
    private const float OutlierFraction = 0.12f;

    private readonly List<float> _cleanBurns = new();
    private readonly List<float> _cleanLapTimes = new();

    private int _lastLap = int.MinValue;
    private float _lapStartFuel = -1f;
    private double _lapStartTime = -1;
    private float _lastFuel = -1f;
    private float _lastPct = -1f;
    private bool _lapDirty;
    private bool _seenTrack;

    public float LastLapBurn { get; private set; }
    public float MinLapBurn { get; private set; }
    public float MaxLapBurn { get; private set; }
    public int CleanLapCount => _cleanBurns.Count;
    public int RejectedLapCount { get; private set; }

    public void Reset()
    {
        _cleanBurns.Clear();
        _cleanLapTimes.Clear();
        _lastLap = int.MinValue;
        _lapStartFuel = -1f;
        _lapStartTime = -1;
        _lastFuel = -1f;
        _lastPct = -1f;
        _lapDirty = false;
        _seenTrack = false;
        LastLapBurn = MinLapBurn = MaxLapBurn = 0f;
        RejectedLapCount = 0;
    }

    public FuelTelemetry Update(in FuelSample s, double safetyMarginLaps, string calcMode = "Avg")
    {
        float fuel = float.IsFinite(s.FuelLiters) ? Math.Max(0f, s.FuelLiters) : 0f;
        Track(s, fuel);

        var (avg, max, retained) = RobustStats();
        FuelConfidence conf = retained >= 3 ? FuelConfidence.Good : retained > 0 ? FuelConfidence.Low : FuelConfidence.None;

        float burn = calcMode switch
        {
            "Last" when LastLapBurn > 0.05f => LastLapBurn,
            "Max" when max > 0.05f => max,
            _ => avg
        };

        // No clean lap yet: extrapolate the lap in progress (clearly flagged as an estimate)
        if (burn <= 0.05f && !_lapDirty && _lapStartFuel > fuel && s.LapDistPct > 0.3f && s.IsOnTrack)
        {
            float live = (_lapStartFuel - fuel) / s.LapDistPct;
            if (live > 0.05f && live < 60f)
            {
                burn = live;
                conf = FuelConfidence.Estimate;
            }
        }

        float lapSec = MedianLapTime();
        if (lapSec <= 0f) lapSec = s.ReferenceLapSec;
        var (lapsRemaining, lapsIsEstimate, isTimed) = EstimateRaceLapsRemaining(s, lapSec);

        bool hasBurn = burn > 0.05f;
        float estLapsOnFuel = hasBurn ? fuel / burn : 0f;
        float neededMin = hasBurn ? lapsRemaining * burn : 0f;
        float neededTarget = hasBurn ? (lapsRemaining + (float)safetyMarginLaps) * burn : 0f;
        float neededSafe = hasBurn ? (lapsRemaining + (float)safetyMarginLaps + 1.0f) * burn : 0f;

        float toAddMin = Math.Max(0f, neededMin - fuel);
        float toAdd = Math.Max(0f, neededTarget - fuel);
        float toAddSafe = Math.Max(0f, neededSafe - fuel);
        float tank = s.TankLiters;
        float room = tank > 0.5f ? Math.Max(0f, tank - fuel) : 0f;
        int stops = !hasBurn || lapsRemaining <= 0f || toAdd <= 0.1f ? 0
            : tank > 1f ? (int)Math.Ceiling(toAdd / tank) : -1;
        float targetBurn = lapsRemaining > 0.25f ? fuel / lapsRemaining : 0f;
        float saveNeeded = hasBurn && targetBurn > 0f ? Math.Max(0f, burn - targetBurn) : 0f;

        return new FuelTelemetry
        {
            FuelLevelLiters = fuel,
            FuelMaxLiters = tank > 0.5f ? tank : 0f,
            HasTankCapacity = tank > 0.5f,
            FuelPct = tank > 0.5f ? Math.Clamp(fuel / tank, 0f, 1f) : 0f,
            LastLapBurn = LastLapBurn,
            AvgLapBurn = avg > 0.05f ? avg : (conf == FuelConfidence.Estimate ? burn : 0f),
            MinLapBurn = MinLapBurn,
            MaxLapBurn = MaxLapBurn,
            BurnUsed = hasBurn ? burn : 0f,
            CleanLaps = _cleanBurns.Count,
            Confidence = conf,
            EstLapsOnFuel = estLapsOnFuel,
            RaceLapsRemaining = lapsRemaining,
            RaceLapsRemainingIsEstimate = lapsIsEstimate,
            IsTimedRace = isTimed,
            FuelToAddLiters = toAdd,
            FuelToAddMinLiters = toAddMin,
            FuelToAddSafeLiters = toAddSafe,
            FuelSurplusLiters = hasBurn && lapsRemaining > 0f ? fuel - neededMin : 0f,
            FuelAtFinishLiters = hasBurn && lapsRemaining > 0f ? fuel - neededMin : 0f,
            EstRefuelSeconds = toAdd > 0.1f ? Math.Min(toAdd, room > 0 ? room : toAdd) / RefuelRateLps : 0f,
            PitStopsRemaining = stops,
            TargetBurnPerLap = targetBurn,
            SaveNeededPerLap = saveNeeded,
            HasReliableBurn = conf >= FuelConfidence.Low,
            HasBurnEstimate = hasBurn,
            IsLowFuel = hasBurn && estLapsOnFuel < 2.0f && (lapsRemaining <= 0f || estLapsOnFuel < lapsRemaining),
            IsPitWindowOpen = hasBurn && toAdd > 0.2f && tank > 0.5f && room >= toAdd,
            PitRequired = hasBurn && lapsRemaining > 0f && toAddMin > 0.05f
        };
    }

    /// <summary>Approximate iRacing refuel flow (L/s). Car dependent; shown with "~".</summary>
    public const float RefuelRateLps = 2.4f;

    private void Track(in FuelSample s, float fuel)
    {
        // Refuel / fast repair / reset: fuel goes UP
        if (_lastFuel >= 0f && fuel > _lastFuel + 0.3f)
        {
            _lapDirty = true;
            _lapStartFuel = fuel;
        }
        _lastFuel = fuel;

        if (!s.IsOnTrack || s.Lap < 0)
        {
            // Out of car / in garage: the current lap can no longer be a clean one
            if (_seenTrack) _lapDirty = true;
            _lastPct = -1f;
            return;
        }

        bool caution = (s.Flags & (SessionFlagMask.Caution | SessionFlagMask.CautionWaving)) != 0;
        if (s.IsOnPitRoad || caution || (s.IsRaceSession && s.SessionState != 4))
            _lapDirty = true;

        // Teleport / tow: position jumps far mid-lap
        if (_lastPct >= 0f && s.LapDistPct >= 0f)
        {
            float d = s.LapDistPct - _lastPct;
            bool wrap = _lastPct > 0.9f && s.LapDistPct < 0.1f;
            if (!wrap && Math.Abs(d) > 0.1f) _lapDirty = true;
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
            // Lap counter went backwards: new session / reset. History of this run is no longer valid.
            Reset();
            StartLap(s, fuel, dirty: true);
            _seenTrack = true;
            return;
        }

        if (s.Lap > _lastLap)
        {
            bool single = s.Lap == _lastLap + 1;
            float burned = _lapStartFuel - fuel;
            double lapTime = _lapStartTime >= 0 ? s.SessionTime - _lapStartTime : -1;
            if (single && !_lapDirty && _lapStartFuel > 0f && burned > 0.05f && burned < 60f)
            {
                LastLapBurn = burned;
                MinLapBurn = MinLapBurn <= 0f ? burned : Math.Min(MinLapBurn, burned);
                MaxLapBurn = Math.Max(MaxLapBurn, burned);
                _cleanBurns.Add(burned);
                if (_cleanBurns.Count > Window) _cleanBurns.RemoveAt(0);
                if (lapTime > 5 && lapTime < 3600)
                {
                    _cleanLapTimes.Add((float)lapTime);
                    if (_cleanLapTimes.Count > Window) _cleanLapTimes.RemoveAt(0);
                }
            }
            else
            {
                RejectedLapCount++;
            }
            StartLap(s, fuel, dirty: s.IsOnPitRoad);
        }
    }

    private void StartLap(in FuelSample s, float fuel, bool dirty)
    {
        _lastLap = s.Lap;
        _lapStartFuel = fuel;
        _lapStartTime = s.SessionTime;
        _lapDirty = dirty;
    }

    private (float Avg, float Max, int Retained) RobustStats()
    {
        int n = _cleanBurns.Count;
        if (n == 0) return (0f, 0f, 0);
        float median = Median(_cleanBurns);
        float sum = 0f, max = 0f;
        int kept = 0;
        foreach (float b in _cleanBurns)
        {
            if (n >= 3 && Math.Abs(b - median) > median * OutlierFraction) continue;
            sum += b;
            max = Math.Max(max, b);
            kept++;
        }
        if (kept == 0) return (median, median, 1);
        return (sum / kept, max, kept);
    }

    private float MedianLapTime() => _cleanLapTimes.Count == 0 ? 0f : Median(_cleanLapTimes);

    private static float Median(List<float> values)
    {
        var tmp = values.ToArray();
        Array.Sort(tmp);
        int m = tmp.Length / 2;
        return tmp.Length % 2 == 1 ? tmp[m] : 0.5f * (tmp[m - 1] + tmp[m]);
    }

    /// <summary>Laps still to drive including the rest of the current lap.</summary>
    public static (float Laps, bool IsEstimate, bool IsTimed) EstimateRaceLapsRemaining(in FuelSample s, float lapSec)
    {
        float pct = s.LapDistPct >= 0f ? Math.Clamp(s.LapDistPct, 0f, 1f) : 0f;
        float lapFractionLeft = 1f - pct;

        // Lap-limited session (iRacing uses 32767 for "unlimited")
        if (s.SessionLapsRemain > 0 && s.SessionLapsRemain < 30000)
            return (Math.Max(0f, (s.SessionLapsRemain - 1) + lapFractionLeft), false, false);

        // Unlimited (test drive / open practice ~604800 s) or unknown
        if (s.SessionTimeRemain >= 600000 || double.IsNaN(s.SessionTimeRemain)) return (0f, false, false);

        if (lapSec <= 10f) return (0f, true, true);

        // Timed: clock at 0 -> finish the current lap
        if (s.SessionTimeRemain <= 0)
            return (s.SessionLapsRemain >= 30000 ? lapFractionLeft : 0f, true, true);

        // Timed race: after the clock reaches zero the current lap is completed (the leader's lap governs;
        // own pace is used here, so the value is an estimate).
        double afterCurrent = Math.Max(0.0, s.SessionTimeRemain - lapFractionLeft * lapSec);
        int fullLaps = (int)Math.Ceiling(afterCurrent / lapSec);
        return (fullLaps + lapFractionLeft, true, true);
    }
}
