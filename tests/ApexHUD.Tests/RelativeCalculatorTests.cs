using ApexHUD.Core.Telemetry;
using ApexHUD.Core.Telemetry.Engines;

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

    // The predicted interval (formerly ComputeGap, an EstTime conversion between class time bases) has its own
    // model and tests now: RelativeGapModelTests (closed-form expectations) and RelativeAccuracyTests (simulator truth).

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
