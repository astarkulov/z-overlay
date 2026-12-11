using System;

namespace ApexHUD.Core.Telemetry;

/// <summary>How much the force feedback clipped on a lap: the colour of the FFB Clip widget.</summary>
public enum FfbClipLevel
{
    /// <summary>No clipping worth the name (under <see cref="FfbClipTracker.NoneMaxSeconds"/>): green.</summary>
    None = 0,
    /// <summary>Some clipping, under <see cref="FfbClipTracker.HighFromPct"/> of the lap: yellow.</summary>
    Some = 1,
    /// <summary>A lot: <see cref="FfbClipTracker.HighFromPct"/> of the lap or more: red.</summary>
    High = 2,
}

/// <summary>Force-feedback clipping of the player's car: last complete lap and the lap in progress.</summary>
public sealed class FfbClipTelemetry
{
    /// <summary>The sim gives an FFB channel on this frame (false: nothing to show, never "no clipping").</summary>
    public bool HasData { get; init; }
    /// <summary>Measured from the 360 Hz torque samples (true) or the 60 Hz percent channel (false).</summary>
    public bool HighRate { get; init; }
    /// <summary>A lap driven from line to line has been completed in this session.</summary>
    public bool HasLastLap { get; init; }
    public double LastLapClipSeconds { get; init; }
    /// <summary>Time driven on the last complete lap (sim seconds), the base of the percentage.</summary>
    public double LastLapSeconds { get; init; }
    public double CurrentLapClipSeconds { get; init; }
    public double CurrentLapSeconds { get; init; }

    public double LastLapClipPct => Pct(LastLapClipSeconds, LastLapSeconds);
    public double CurrentLapClipPct => Pct(CurrentLapClipSeconds, CurrentLapSeconds);
    public FfbClipLevel LastLapLevel => FfbClipTracker.Classify(LastLapClipSeconds, LastLapSeconds);
    public FfbClipLevel CurrentLapLevel => FfbClipTracker.Classify(CurrentLapClipSeconds, CurrentLapSeconds);

    private static double Pct(double clip, double lap) => lap > 0 ? 100.0 * clip / lap : 0.0;
}

/// <summary>
/// Time the steering force feedback spends clipped, per lap of the player's own car.
/// <list type="bullet">
/// <item>Clipped: the torque the sim asks of the wheel is at or above the user's maximum force
/// (<c>|SteeringWheelTorque_ST| ≥ SteeringWheelMaxForceNm</c>, six samples per 60 Hz frame), or — when the 360 Hz
/// channel is absent — the 60 Hz <c>|SteeringWheelPctTorqueSign|</c> reaches 1. A small margin
/// (<see cref="ClipFraction"/>) absorbs float rounding at the limit. Read-only SDK variables only.</item>
/// <item>Each frame's clipped share of its samples is multiplied by the sim time since the previous frame; a frame
/// that crosses the line is split between the two laps by distance.</item>
/// <item>A lap counts as "last lap" only when it was driven from line to line without a break (tow, reset, jump,
/// data gap, a frame without an FFB channel, leaving the car) and lasted at least <see cref="MinLapSeconds"/>. The last lap stays shown while the
/// player is not driving; it is forgotten on a session change.</item>
/// </list>
/// Thread model: telemetry thread only.
/// </summary>
public sealed class FfbClipTracker
{
    /// <summary>Share of the maximum force from which a sample counts as clipped.</summary>
    public const float ClipFraction = 0.995f;
    public const double MaxFrameGapSeconds = 0.5;
    public const double MinLapSeconds = 5.0;
    /// <summary>Below this many clipped seconds a lap is green: a frame or two on a kerb is not clipping.</summary>
    public const double NoneMaxSeconds = 0.1;
    /// <summary>From this share of the lap (percent) a lap is red.</summary>
    public const double HighFromPct = 2.0;

    private float _prevPct = -1f;
    private double _prevTime = double.NaN;
    private bool _lapFromLine;
    private double _lapTime, _lapClip;
    private bool _hasLast;
    private double _lastTime, _lastClip;
    private bool _hasData, _highRate;

    /// <summary>Green / yellow / red for a lap with <paramref name="clipSeconds"/> clipped in <paramref name="lapSeconds"/>.</summary>
    public static FfbClipLevel Classify(double clipSeconds, double lapSeconds)
    {
        if (!(clipSeconds >= NoneMaxSeconds)) return FfbClipLevel.None;
        if (lapSeconds > 0 && 100.0 * clipSeconds / lapSeconds < HighFromPct) return FfbClipLevel.Some;
        return FfbClipLevel.High;
    }

    /// <summary>Share (0..1) of the torque samples at or above <paramref name="maxForceNm"/>; NaN when there is no
    /// usable sample or no maximum.</summary>
    public static float ClippedFraction(ReadOnlySpan<float> torqueNm, float maxForceNm)
    {
        if (!(maxForceNm > 0f) || !float.IsFinite(maxForceNm)) return float.NaN;
        float limit = maxForceNm * ClipFraction;
        int n = 0, clipped = 0;
        foreach (float t in torqueNm)
        {
            if (!float.IsFinite(t)) continue;
            n++;
            if (Math.Abs(t) >= limit) clipped++;
        }
        return n == 0 ? float.NaN : clipped / (float)n;
    }

    /// <summary>1 when the signed percent of maximum torque (−1..1) is at the limit, else 0; NaN when not finite.</summary>
    public static float ClippedFraction(float pctTorqueSigned)
        => float.IsFinite(pctTorqueSigned) ? (Math.Abs(pctTorqueSigned) >= ClipFraction ? 1f : 0f) : float.NaN;

    /// <summary>Forgets everything (new session or source).</summary>
    public void Reset()
    {
        _hasLast = false;
        _lastTime = _lastClip = 0;
        _hasData = _highRate = false;
        Break();
    }

    /// <summary>The lap in progress cannot be a complete one any more.</summary>
    private void Break()
    {
        _prevPct = -1f;
        _prevTime = double.NaN;
        _lapFromLine = false;
        _lapTime = _lapClip = 0;
    }

    /// <param name="clippedFraction">Share of this frame's samples that clipped (0..1), NaN = no FFB channel.</param>
    /// <param name="highRate">The share comes from the 360 Hz samples.</param>
    public FfbClipTelemetry Update(double sessionTime, float lapDistPct, bool driving, float clippedFraction, bool highRate)
    {
        _hasData = float.IsFinite(clippedFraction);
        _highRate = _hasData && highRate;
        // No FFB channel on this frame: the lap cannot be measured, so it must never come out as "no clipping"
        if (!_hasData || !driving || lapDistPct is < 0f or > 1f || !double.IsFinite(sessionTime))
        {
            Break();
            return Output();
        }

        double dt = double.IsNaN(_prevTime) ? double.NaN : sessionTime - _prevTime;
        if (dt == 0 && _prevPct == lapDistPct) return Output(); // repeated tick (paused sim, held playback)
        bool continuous = _prevPct >= 0f && dt > 0 && dt <= MaxFrameGapSeconds;
        float raw = continuous ? lapDistPct - _prevPct : 0f;
        bool crossed = continuous && raw < -0.5f;
        float step = crossed ? raw + 1f : raw;
        if (continuous && (step < -0.002f || step > 0.02f)) continuous = false; // backwards, tow, reset
        if (!continuous)
        {
            Break();
            _prevPct = lapDistPct;
            _prevTime = sessionTime;
            return Output();
        }

        float frac = Math.Clamp(clippedFraction, 0f, 1f);
        if (crossed)
        {
            double before = step > 0 ? dt * Math.Clamp((1f - _prevPct) / step, 0f, 1f) : 0;
            Add(before, frac);
            CloseLap();
            Add(dt - before, frac);
        }
        else Add(dt, frac);

        _prevPct = lapDistPct;
        _prevTime = sessionTime;
        return Output();
    }

    private void Add(double seconds, float frac)
    {
        _lapTime += seconds;
        _lapClip += seconds * frac;
    }

    private void CloseLap()
    {
        if (_lapFromLine && _lapTime >= MinLapSeconds)
        {
            _hasLast = true;
            _lastTime = _lapTime;
            _lastClip = _lapClip;
        }
        _lapFromLine = true;
        _lapTime = _lapClip = 0;
    }

    private FfbClipTelemetry Output() => new()
    {
        HasData = _hasData,
        HighRate = _highRate,
        HasLastLap = _hasLast,
        LastLapClipSeconds = _lastClip,
        LastLapSeconds = _lastTime,
        CurrentLapClipSeconds = _lapClip,
        CurrentLapSeconds = _lapTime,
    };
}
