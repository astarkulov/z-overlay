using ApexHUD.Core.Telemetry;

namespace ApexHUD.Tests;

public class FuelTrackerTests
{
    /// <summary>Drives one lap in <paramref name="steps"/> samples, burning <paramref name="burn"/> litres.</summary>
    private static FuelTelemetry DriveLap(FuelTracker t, ref FuelSample s, float burn, int steps = 60,
        bool pit = false, bool caution = false, double lapSec = 100, string mode = "Avg", double margin = 0.5)
    {
        FuelTelemetry last = null!;
        for (int i = 1; i <= steps; i++)
        {
            s.LapDistPct = i == steps ? 0.001f : (float)i / steps;
            if (i == steps) s.Lap++;
            s.FuelLiters -= burn / steps;
            s.SessionTime += lapSec / steps;
            s.IsOnPitRoad = pit && i > steps - 3;
            s.Flags = caution ? SessionFlagMask.Caution : SessionFlagMask.Green;
            last = t.Update(s, margin, mode);
        }
        return last;
    }

    private static FuelSample Start(float fuel = 60f, int lapsRemain = 20, bool race = true)
        => new()
        {
            FuelLiters = fuel,
            TankLiters = 100f,
            Lap = 1,
            LapDistPct = 0.0f,
            IsOnTrack = true,
            SessionState = 4,
            SessionLapsRemain = lapsRemain,
            SessionTimeRemain = 604800,
            ReferenceLapSec = 100f,
            IsRaceSession = race
        };

    [Fact]
    public void No_data_reports_no_confidence_and_no_numbers()
    {
        var t = new FuelTracker();
        var s = Start();
        var f = t.Update(s, 0.5);
        Assert.Equal(FuelConfidence.None, f.Confidence);
        Assert.False(f.HasReliableBurn);
        Assert.False(f.HasBurnEstimate);
        Assert.Equal(0f, f.EstLapsOnFuel);
        Assert.False(f.IsLowFuel);
    }

    [Fact]
    public void Partial_lap_extrapolation_is_flagged_as_estimate()
    {
        var t = new FuelTracker();
        var s = Start();
        t.Update(s, 0.5);
        for (int i = 1; i <= 30; i++)
        {
            s.LapDistPct = i / 60f;
            s.FuelLiters -= 3f / 60f;
            var f = t.Update(s, 0.5);
            if (i == 30)
            {
                Assert.Equal(FuelConfidence.Estimate, f.Confidence);
                Assert.False(f.HasReliableBurn);
                Assert.Equal(3f, f.BurnUsed, 2);
            }
        }
    }

    [Fact]
    public void One_clean_lap_is_low_confidence_three_is_good()
    {
        var t = new FuelTracker();
        var s = Start();
        t.Update(s, 0.5);
        var f = DriveLap(t, ref s, 3f);
        Assert.Equal(FuelConfidence.Low, f.Confidence);
        Assert.Equal(1, f.CleanLaps);
        DriveLap(t, ref s, 3f);
        f = DriveLap(t, ref s, 3f);
        Assert.Equal(FuelConfidence.Good, f.Confidence);
        Assert.Equal(3f, f.AvgLapBurn, 2);
    }

    [Fact]
    public void Outlier_lap_does_not_skew_average()
    {
        var t = new FuelTracker();
        var s = Start(fuel: 90f);
        t.Update(s, 0.5);
        foreach (float b in new[] { 3.0f, 3.05f, 2.95f, 4.6f, 3.0f })
            DriveLap(t, ref s, b);
        var f = t.Update(s, 0.5);
        Assert.InRange(f.AvgLapBurn, 2.98f, 3.02f); // 4.6 rejected (> 12 % from median)
        Assert.Equal(4.6f, f.MaxLapBurn, 2);        // still reported as the observed max
        Assert.Equal(2.95f, f.MinLapBurn, 2);
    }

    [Fact]
    public void Pit_lap_and_refuel_are_excluded()
    {
        var t = new FuelTracker();
        var s = Start(fuel: 30f);
        t.Update(s, 0.5);
        DriveLap(t, ref s, 3f);
        DriveLap(t, ref s, 3f, pit: true); // in-lap
        s.FuelLiters += 40f;               // refuel in the stall
        t.Update(s, 0.5);
        var f = DriveLap(t, ref s, 3f);    // out-lap: started with refuel -> dirty
        Assert.Equal(1, f.CleanLaps);
        f = DriveLap(t, ref s, 3f);
        Assert.Equal(2, f.CleanLaps);
        Assert.Equal(3f, f.AvgLapBurn, 2);
    }

    [Fact]
    public void Caution_laps_are_excluded()
    {
        var t = new FuelTracker();
        var s = Start();
        t.Update(s, 0.5);
        DriveLap(t, ref s, 3f);
        DriveLap(t, ref s, 1.6f, caution: true);
        var f = DriveLap(t, ref s, 3f);
        Assert.Equal(2, f.CleanLaps);
        Assert.Equal(3f, f.AvgLapBurn, 2);
    }

    [Fact]
    public void Formation_lap_before_green_is_excluded()
    {
        var t = new FuelTracker();
        var s = Start();
        s.SessionState = 3; // parade laps
        t.Update(s, 0.5);
        var f = DriveLap(t, ref s, 1.2f);
        Assert.Equal(0, f.CleanLaps);
    }

    [Fact]
    public void Lap_race_strategy_numbers()
    {
        var t = new FuelTracker();
        var s = Start(fuel: 40f, lapsRemain: 20);
        t.Update(s, 0.5);
        for (int i = 0; i < 3; i++) DriveLap(t, ref s, 3f);
        // fuel now 31 L, at the line, SessionLapsRemainEx 20 -> 20 laps to go (19 + full current)
        var f = t.Update(s, 0.5);
        Assert.Equal(20f, f.RaceLapsRemaining, 2);
        Assert.False(f.RaceLapsRemainingIsEstimate);
        Assert.Equal(31f / 3f, f.EstLapsOnFuel, 2);
        Assert.Equal(20f * 3f - 31f, f.FuelToAddMinLiters, 2);
        Assert.Equal(20.5f * 3f - 31f, f.FuelToAddLiters, 2);
        Assert.True(f.PitRequired);
        Assert.Equal(1, f.PitStopsRemaining);
        Assert.True(f.IsPitWindowOpen); // 69 L of room >= 30.5 L needed
        Assert.Equal(31f / 20f, f.TargetBurnPerLap, 3);
        Assert.Equal(3f - 31f / 20f, f.SaveNeededPerLap, 3);
    }

    [Fact]
    public void Timed_race_laps_remaining_is_estimate_from_own_pace()
    {
        var s = Start();
        s.SessionLapsRemain = 32767;
        s.SessionTimeRemain = 950; // 9.5 laps of 100 s
        s.LapDistPct = 0.5f;
        var (laps, est, timed) = FuelTracker.EstimateRaceLapsRemaining(s, 100f);
        Assert.True(est);
        Assert.True(timed);
        // half lap (50 s) now, 900 s left -> 9 more full laps (clock hits 0 at the line -> one more lap)
        Assert.Equal(9.5f, laps, 2);

        s.SessionTimeRemain = 0;
        (laps, _, _) = FuelTracker.EstimateRaceLapsRemaining(s, 100f);
        Assert.Equal(0.5f, laps, 2); // white flag: finish this lap
    }

    [Fact]
    public void Unlimited_session_has_no_laps_remaining()
    {
        var s = Start();
        s.SessionLapsRemain = 32767;
        s.SessionTimeRemain = 604800;
        Assert.Equal(0f, FuelTracker.EstimateRaceLapsRemaining(s, 100f).Laps);
    }

    [Fact]
    public void Unknown_tank_does_not_invent_stops_or_window()
    {
        var t = new FuelTracker();
        var s = Start(fuel: 10f, lapsRemain: 20);
        s.TankLiters = 0f;
        t.Update(s, 0.5);
        var f = DriveLap(t, ref s, 3f);
        Assert.False(f.HasTankCapacity);
        Assert.Equal(-1, f.PitStopsRemaining);
        Assert.False(f.IsPitWindowOpen);
    }

    [Fact]
    public void Low_fuel_warning()
    {
        var t = new FuelTracker();
        var s = Start(fuel: 9.5f, lapsRemain: 10);
        t.Update(s, 0.5);
        var f = DriveLap(t, ref s, 3f); // 6.5 L left / 3 = 2.17 laps
        Assert.False(f.IsLowFuel);
        f = DriveLap(t, ref s, 3f);     // 3.5 L -> 1.17 laps
        Assert.True(f.IsLowFuel);
    }

    [Fact]
    public void Lap_counter_going_backwards_resets_history()
    {
        var t = new FuelTracker();
        var s = Start();
        t.Update(s, 0.5);
        DriveLap(t, ref s, 3f);
        DriveLap(t, ref s, 3f);
        s.Lap = 0;
        var f = t.Update(s, 0.5);
        Assert.Equal(0, f.CleanLaps);
    }

    [Fact]
    public void Teleport_mid_lap_invalidates_lap()
    {
        var t = new FuelTracker();
        var s = Start();
        t.Update(s, 0.5);
        DriveLap(t, ref s, 3f);
        // tow: position jumps from 0.3 to 0.05 mid-lap
        for (int i = 1; i <= 18; i++) { s.LapDistPct = i / 60f; s.FuelLiters -= 0.05f; t.Update(s, 0.5); }
        s.LapDistPct = 0.02f; t.Update(s, 0.5);
        for (int i = 2; i <= 60; i++)
        {
            s.LapDistPct = i == 60 ? 0.001f : i / 60f;
            if (i == 60) s.Lap++;
            s.FuelLiters -= 0.05f;
            t.Update(s, 0.5);
        }
        Assert.Equal(1, t.CleanLapCount);
    }

    [Fact]
    public void Calc_modes_select_burn()
    {
        var t = new FuelTracker();
        var s = Start(fuel: 90f);
        t.Update(s, 0.5);
        DriveLap(t, ref s, 3.0f);
        DriveLap(t, ref s, 3.2f);
        DriveLap(t, ref s, 3.1f);
        Assert.Equal(3.1f, t.Update(s, 0.5, "Avg").BurnUsed, 2);
        Assert.Equal(3.1f, t.Update(s, 0.5, "Last").BurnUsed, 2);
        Assert.Equal(3.2f, t.Update(s, 0.5, "Max").BurnUsed, 2);
    }

    [Fact]
    public void Nan_fuel_is_treated_as_zero_not_propagated()
    {
        var t = new FuelTracker();
        var s = Start();
        s.FuelLiters = float.NaN;
        var f = t.Update(s, 0.5);
        Assert.Equal(0f, f.FuelLevelLiters);
        Assert.False(float.IsNaN(f.EstLapsOnFuel));
    }
}
