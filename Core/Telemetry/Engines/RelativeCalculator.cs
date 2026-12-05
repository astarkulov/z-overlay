using System;

namespace ApexHUD.Core.Telemetry.Engines;

/// <summary>
/// Relative maths that needs no history (no state, no SDK access), so it can be unit tested:
/// <list type="bullet">
/// <item>physical order: CarIdxLapDistPct difference wrapped into [-0.5, 0.5), + = ahead on track;</item>
/// <item>race lap relation (lapping / lapped) from CarIdxLap + LapDistPct, with a short hold at the S/F line.</item>
/// </list>
/// The predicted time interval is a separate concept with its own model and data: see <see cref="RelativeGapModel"/>.
/// (Up to v1.3 the interval came from here: EstTime of the other car converted into the focus car's class time base
/// by the ratio of the reference lap times. That conversion is wrong by seconds wherever two classes are fast in
/// different places — two cars side by side could show a multi-second gap — so it was removed.)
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
