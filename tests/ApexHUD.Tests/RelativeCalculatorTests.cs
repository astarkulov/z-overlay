using ApexHUD.Core.Telemetry;
using ApexHUD.Core.Telemetry.Engines;
using ApexHUD.Core.Telemetry.Simulation;

namespace ApexHUD.Tests;

public class RelativeCalculatorTests
{
    [Theory]
    [InlineData(0.1f, 0.1f)]
    [InlineData(0.6f, -0.4f)]
    [InlineData(-0.6f, 0.4f)]
    [InlineData(0.5f, -0.5f)]
    [InlineData(-0.5f, -0.5f)]
    [InlineData(0.98f, -0.02f)]
    [InlineData(-0.98f, 0.02f)]
    public void WrapPct_maps_into_half_open_interval(float input, float expected)
    {
        Assert.Equal(expected, RelativeCalculator.WrapPct(input), 4);
    }

    [Fact]
    public void WrapPct_handles_nan_and_infinity()
    {
        Assert.Equal(0f, RelativeCalculator.WrapPct(float.NaN));
        Assert.Equal(0f, RelativeCalculator.WrapPct(float.PositiveInfinity));
    }

    [Fact]
    public void Same_class_gap_equals_esttime_difference()
    {
        // Linear profile, 100 s lap: car 0.1 lap ahead is 10 s ahead
        var g = RelativeCalculator.ComputeGap(0.40f, 40f, 100f, 0.50f, 50f, 100f);
        Assert.True(g.FromEstTime);
        Assert.Equal(10f, g.Seconds, 3);

        var b = RelativeCalculator.ComputeGap(0.40f, 40f, 100f, 0.35f, 35f, 100f);
        Assert.Equal(-5f, b.Seconds, 3);
    }

    [Fact]
    public void Gap_across_start_finish_line_is_small_not_a_full_lap()
    {
        // Focus at 0.99 (99 s), other just crossed the line at 0.01 (1 s): other is 2 s AHEAD
        var g = RelativeCalculator.ComputeGap(0.99f, 99f, 100f, 0.01f, 1f, 100f);
        Assert.Equal(2f, g.Seconds, 3);

        // Mirror: focus just crossed, other still before the line: other is 2 s BEHIND
        var b = RelativeCalculator.ComputeGap(0.01f, 1f, 100f, 0.99f, 99f, 100f);
        Assert.Equal(-2f, b.Seconds, 3);
    }

    /// <summary>
    /// Regression for AUDIT P1-1: v1.2.2 subtracted EstTime values from different class time bases.
    /// GTP (100 s reference) at 50 % vs GT3 player (110 s) at 49 %: the GTP is physically AHEAD,
    /// the old code reported it 3.9 s BEHIND.
    /// </summary>
    [Fact]
    public void Multiclass_gap_sign_follows_physical_position()
    {
        float playerPct = 0.49f, playerEst = 0.49f * 110f;
        float gtpPct = 0.50f, gtpEst = 0.50f * 100f;

        float oldAlgorithm = gtpEst - playerEst; // what v1.2.2 did
        Assert.True(oldAlgorithm < 0, "precondition: old algorithm gets the sign wrong");

        var g = RelativeCalculator.ComputeGap(playerPct, playerEst, 110f, gtpPct, gtpEst, 100f);
        Assert.True(g.Seconds > 0, $"GTP physically ahead must have a positive gap, got {g.Seconds}");
        Assert.Equal(1.1f, g.Seconds, 2); // 1 % of the player's 110 s lap
    }

    [Fact]
    public void Car_behind_gap_uses_its_own_pace()
    {
        // GT3 player (110 s) at 50 %, GTP (100 s) 1 % behind: GTP needs 1 % of ITS lap = 1.0 s to reach us
        var g = RelativeCalculator.ComputeGap(0.50f, 55f, 110f, 0.49f, 49f, 100f);
        Assert.Equal(-1.0f, g.Seconds, 2);
    }

    [Fact]
    public void Inconsistent_esttime_falls_back_to_position()
    {
        // Car reset to pits reports EstTime 0 while LapDistPct says 0.6
        var g = RelativeCalculator.ComputeGap(0.5f, 50f, 100f, 0.6f, 0f, 100f);
        Assert.False(g.FromEstTime);
        Assert.Equal(10f, g.Seconds, 3);
    }

    [Fact]
    public void Gap_sign_always_matches_physical_order_for_nonlinear_profiles()
    {
        // Property test over the simulator's non-linear class profiles
        var rng = new Random(3);
        for (int i = 0; i < 20000; i++)
        {
            float lf = 100f + (float)rng.NextDouble() * 60f, lo = 100f + (float)rng.NextDouble() * 60f;
            float sf = (float)rng.NextDouble() * 0.5f, so = (float)rng.NextDouble() * 0.5f;
            float pf = (float)rng.NextDouble(), po = (float)rng.NextDouble();
            float ef = (float)(RaceSimulator.H(pf, sf) * lf), eo = (float)(RaceSimulator.H(po, so) * lo);
            float d = RelativeCalculator.WrapPct(po - pf);
            if (Math.Abs(d) < 0.002f) continue;
            var g = RelativeCalculator.ComputeGap(pf, ef, lf, po, eo, lo);
            Assert.True(Math.Sign(g.Seconds) == Math.Sign(d), $"pf={pf} po={po} d={d} gap={g.Seconds}");
            // A half-lap gap can legitimately be ~0.66 of a lap in TIME for strongly non-linear profiles
            Assert.True(Math.Abs(g.Seconds) <= Math.Max(lf, lo) * 0.8f, $"gap {g.Seconds} too large");
        }
    }

    [Theory]
    [InlineData(5, 0.50f, 5, 0.60f, LapRelation.SameLap)]   // 0.1 ahead, same lap
    [InlineData(5, 0.50f, 6, 0.40f, LapRelation.LapAhead)]  // physically behind, a lap ahead in the race
    [InlineData(5, 0.50f, 4, 0.60f, LapRelation.LapDown)]   // physically ahead, a lap down
    [InlineData(5, 0.95f, 6, 0.05f, LapRelation.SameLap)]   // other just crossed the line
    [InlineData(6, 0.05f, 5, 0.95f, LapRelation.SameLap)]   // focus just crossed the line
    [InlineData(5, 0.50f, 7, 0.55f, LapRelation.LapAhead)]  // two laps ahead
    public void Lap_relation(int fl, float fp, int ol, float op, LapRelation expected)
    {
        Assert.Equal(expected, RelativeCalculator.ComputeLapRelation(fl, fp, ol, op));
    }

    [Fact]
    public void Lap_relation_with_missing_data_is_same_lap()
    {
        Assert.Equal(LapRelation.SameLap, RelativeCalculator.ComputeLapRelation(-1, 0.5f, 3, 0.2f));
        Assert.Equal(LapRelation.SameLap, RelativeCalculator.ComputeLapRelation(3, -1f, 3, 0.2f));
    }

    [Fact]
    public void Lap_relation_hold_near_line_expires()
    {
        // Focus car parked on the S/F line (pit box straddling the line): another car laps it.
        // The old value may be held briefly against one-tick flicker, but never indefinitely.
        int held = 0;
        var shown = LapRelation.SameLap;
        int updatesUntilChange = -1;
        for (int i = 0; i < 100; i++)
        {
            shown = RelativeCalculator.HoldLapRelation(LapRelation.LapAhead, shown, hasPrevious: true, nearLine: true, ref held);
            if (shown == LapRelation.LapAhead) { updatesUntilChange = i; break; }
        }
        Assert.Equal(RelativeCalculator.MaxLapRelationHold, updatesUntilChange);
    }

    [Fact]
    public void Lap_relation_one_tick_glitch_at_line_is_suppressed_and_away_from_line_is_immediate()
    {
        int held = 0;
        // glitch for one update at the line, then the true value returns
        Assert.Equal(LapRelation.SameLap, RelativeCalculator.HoldLapRelation(LapRelation.LapAhead, LapRelation.SameLap, true, true, ref held));
        Assert.Equal(LapRelation.SameLap, RelativeCalculator.HoldLapRelation(LapRelation.SameLap, LapRelation.SameLap, true, true, ref held));
        Assert.Equal(0, held);
        // away from the line a change is shown at once
        Assert.Equal(LapRelation.LapDown, RelativeCalculator.HoldLapRelation(LapRelation.LapDown, LapRelation.SameLap, true, false, ref held));
    }
}
