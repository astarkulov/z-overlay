using System;

namespace ApexHUD.Core.Telemetry.Engines;

/// <summary>
/// Pure relative-gap maths (no state, no SDK access) so it can be unit tested.
///
/// Inputs per car come from irsdk: CarIdxLapDistPct (0..1 track position), CarIdxLap, CarIdxEstTime
/// ("estimated time to reach current location on track", computed by iRacing from the reference lap of
/// that car's CLASS) and CarClassEstLapTime from SessionInfo.
///
/// Algorithm
///  1. Physical order: dPct = otherPct - focusPct wrapped into [-0.5, 0.5). Positive = ahead on track.
///  2. Time gap: EstTime is in each car's own class time base, so it is first normalised into the focus
///     car's class time base: tOther' = EstTime[other] * L_focus / L_other. Then g = tOther' - EstTime[focus],
///     wrapped by L_focus so its sign agrees with dPct.
///       ahead  : g  = time the focus car needs to reach the other car's position (focus pace)
///       behind : g * L_other / L_focus = time the other car needs to reach the focus car (its own pace)
///  3. If EstTime is missing or inconsistent with LapDistPct (e.g. a car reset to the pits), the gap falls
///     back to dPct * class lap time and is flagged as estimated.
/// The naive "distance / current speed" model is deliberately NOT used: it explodes for slow or stopped cars.
/// </summary>
public static class RelativeCalculator
{
    /// <summary>Wraps a lap-fraction difference into [-0.5, 0.5).</summary>
    public static float WrapPct(float d)
    {
        if (float.IsNaN(d) || float.IsInfinity(d)) return 0f;
        d %= 1f;
        if (d >= 0.5f) d -= 1f;
        else if (d < -0.5f) d += 1f;
        return d;
    }

    public readonly struct GapResult
    {
        public readonly float Seconds;
        public readonly bool FromEstTime;
        public GapResult(float seconds, bool fromEstTime) { Seconds = seconds; FromEstTime = fromEstTime; }
    }

    /// <param name="focusClassLap">Reference lap of the focus car's class (s). Non-positive = unknown.</param>
    /// <param name="otherClassLap">Reference lap of the other car's class (s). Non-positive = unknown.</param>
    public static GapResult ComputeGap(
        float focusPct, float focusEst, float focusClassLap,
        float otherPct, float otherEst, float otherClassLap)
    {
        float lf = focusClassLap > 1f ? focusClassLap : (otherClassLap > 1f ? otherClassLap : 100f);
        float lo = otherClassLap > 1f ? otherClassLap : lf;
        float dPct = WrapPct(otherPct - focusPct);

        bool estOk = IsEstConsistent(focusPct, focusEst, lf) && IsEstConsistent(otherPct, otherEst, lo);
        if (!estOk)
            return new GapResult(dPct >= 0f ? dPct * lf : dPct * lo, false);

        float g = otherEst * (lf / lo) - focusEst;
        g %= lf;
        if (dPct >= 0f && g < 0f) g += lf;
        else if (dPct < 0f && g > 0f) g -= lf;

        // Guard: if wrapping disagrees badly with the physical gap, trust position
        float physical = dPct * lf;
        if (Math.Abs(g - physical) > lf * 0.25f) g = physical;

        if (g < 0f) g *= lo / lf; // behind: time for them to reach us, at their pace
        return new GapResult(g, true);
    }

    /// <summary>EstTime must roughly agree with position (iRacing reports 0 / stale values for cars being reset).</summary>
    private static bool IsEstConsistent(float pct, float est, float classLap)
    {
        if (!(est > 0f) || float.IsInfinity(est) || pct < 0f) return false;
        float expected = pct * classLap;
        float diff = Math.Abs(est - expected);
        diff = Math.Min(diff, Math.Abs(classLap - diff)); // across S/F
        return diff <= classLap * 0.2f;
    }

    /// <summary>
    /// Race lap relation of <paramref name="otherLap"/>/<paramref name="otherPct"/> relative to the focus car.
    /// The integer lap offset is taken after removing the physical (wrapped) distance so a car just across
    /// the line is not counted as a lap ahead.
    /// </summary>
    public static LapRelation ComputeLapRelation(int focusLap, float focusPct, int otherLap, float otherPct)
    {
        if (focusLap < 0 || otherLap < 0 || focusPct < 0f || otherPct < 0f) return LapRelation.SameLap;
        float dPct = WrapPct(otherPct - focusPct);
        double progressDiff = (otherLap + (double)otherPct) - (focusLap + (double)focusPct);
        int laps = (int)Math.Round(progressDiff - dPct);
        return laps > 0 ? LapRelation.LapAhead : laps < 0 ? LapRelation.LapDown : LapRelation.SameLap;
    }

    /// <summary>Maximum consecutive updates a lap relation is held near the S/F line (~0.5 s at the 15 Hz heavy rate).</summary>
    public const int MaxLapRelationHold = 8;

    /// <summary>
    /// Anti-flicker for the lap relation: near the S/F line the previous value is kept, but only for
    /// <see cref="MaxLapRelationHold"/> updates. A car parked on the line (pit box straddling S/F, stopped car)
    /// must not freeze the relation forever.
    /// </summary>
    public static LapRelation HoldLapRelation(LapRelation computed, LapRelation previous, bool hasPrevious, bool nearLine, ref int heldCount)
    {
        if (nearLine && hasPrevious && computed != previous && heldCount < MaxLapRelationHold)
        {
            heldCount++;
            return previous;
        }
        heldCount = 0;
        return computed;
    }

    /// <summary>True while a car is so close to the S/F line that CarIdxLap and CarIdxLapDistPct may disagree for a tick.</summary>
    public static bool IsNearLine(float pct) => pct >= 0f && (pct < 0.02f || pct > 0.98f);
}
