using ApexHUD.Core.Telemetry;

namespace ApexHUD.Tests;

/// <summary>
/// Fuel strategy. Expected values are worked out by hand in the comments (line crossings listed explicitly),
/// never taken from the production model.
/// </summary>
public class FuelTrackerTests
{
    /// <summary>Drives one lap in <paramref name="steps"/> samples, burning <paramref name="burn"/> litres.</summary>
    private static FuelTelemetry DriveLap(FuelTracker t, ref FuelSample s, float burn, int steps = 60,
        bool pit = false, bool caution = false, double lapSec = 100, string mode = "Avg", double margin = 0.5,
        Func<float, float>? usedAt = null)
    {
        FuelTelemetry last = null!;
        float start = s.FuelLiters;
        for (int i = 1; i <= steps; i++)
        {
            float p = (float)i / steps;
            s.LapDistPct = i == steps ? 0.001f : p;
            if (i == steps) s.Lap++;
            s.FuelLiters = start - burn * (usedAt?.Invoke(p) ?? p);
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

    // ---------------------------------------------------------------- race-end rules (closed form, by hand)

    [Fact]
    public void Lap_race_player_behind_the_leader_finishes_at_its_first_crossing_after_the_leader()
    {
        // Leader at 0.6 of its lap, 5 laps left (current included), 100 s laps: finishes in 0.4·100 + 4·100 = 440 s.
        double tl = RaceEndModel.LeaderFinishLaps(5, 0.4, 100);
        Assert.Equal(440, tl, 9);
        // Player at 0.2 (0.8 left), 100 s laps: crossings at 80, 180, 280, 380, 480 → first ≥ 440 is 480 → 0.8 + 4.
        Assert.Equal(4.8, RaceEndModel.PlayerLapsUntil(tl, 0.8, 100), 9);
    }

    [Fact]
    public void Lapped_player_drives_fewer_laps_than_the_leader_has_left()
    {
        // Leader: 0.9 of a 90 s lap left, 2 laps left → 81 + 90 = 171 s. Player at half a 100 s lap:
        // crossings at 50, 150, 250 → first ≥ 171 is 250 → 0.5 + 2 = 2.5 laps (the leader still has 1.9).
        Assert.Equal(2.5, RaceEndModel.PlayerLapsUntil(RaceEndModel.LeaderFinishLaps(2, 0.9, 90), 0.5, 100), 9);
    }

    [Fact]
    public void Timed_race_ends_at_the_leaders_first_crossing_after_zero()
    {
        // 600 s left, leader at 0.75 of a 120 s lap: crossings at 30, 150, …, 510, 630 → first ≥ 600 is 630.
        Assert.Equal(630, RaceEndModel.LeaderFinishTimed(600, 0.25, 120, extraLap: false), 9);
        Assert.Equal(750, RaceEndModel.LeaderFinishTimed(600, 0.25, 120, extraLap: true), 9);
        // Clock already at zero: the leader's next crossing ends it.
        Assert.Equal(30, RaceEndModel.LeaderFinishTimed(0, 0.25, 120, extraLap: false), 9);
        Assert.Equal(30, RaceEndModel.LeaderFinishTimed(-3, 0.25, 120, extraLap: false), 9);
    }

    [Fact]
    public void Multiclass_timed_race_follows_the_overall_leader_not_the_own_pace()
    {
        // 150 s left. Overall leader (GTP, 100 s laps) at the line: crossings 100, 200 → finishes at 200.
        // Player (GT3, 120 s) at half a lap: crossings 60, 180, 300 → first ≥ 200 is 300 → 0.5 + 2 = 2.5 laps.
        double byLeader = RaceEndModel.PlayerLapsUntil(RaceEndModel.LeaderFinishTimed(150, 1.0, 100, false), 0.5, 120);
        Assert.Equal(2.5, byLeader, 9);
        // With its own pace as the leader's the player would stop one lap early: crossings 60, 180 → first ≥ 150 = 180.
        double byOwnPace = RaceEndModel.PlayerLapsUntil(RaceEndModel.LeaderFinishTimed(150, 0.5, 120, false), 0.5, 120);
        Assert.Equal(1.5, byOwnPace, 9);
    }

    [Fact]
    public void Tracker_uses_the_overall_leader_in_a_timed_multiclass_race()
    {
        var t = new FuelTracker();
        var s = Start(fuel: 90f);
        s.SessionLapsRemain = 32767;
        s.SessionTimeRemain = 100000; // long race: the end is far away while laps are recorded
        t.Update(s, 0.5);
        for (int i = 0; i < 3; i++) DriveLap(t, ref s, 3f, lapSec: 120);
        // Now: player at the line (0.999 left) with 120 s laps; leader at the line of a 100 s lap, 150 s left.
        s.LapDistPct = 0.5f;
        s.SessionTimeRemain = 150;
        s.HasLeader = true;
        s.LeaderLapDistPct = 0f;
        s.LeaderLapSecLo = 100f;
        s.LeaderLapSecHi = 100f;
        var f = t.Update(s, 0.5);
        Assert.Equal(RaceEndBasis.TimedByLeader, f.RaceEndBasis);
        // Expected as worked out above: 2.5 laps (the own-pace guess would be 1.5).
        Assert.Equal(2.5f, f.RaceLapsRemaining, 3);
        Assert.True(f.IsTimedRace);
        Assert.True(f.RaceLapsRemainingIsEstimate);
        Assert.InRange(f.RaceLapsRemainingMin, 1.5f, 2.5f);
        Assert.InRange(f.RaceLapsRemainingMax, 2.5f, 3.5f);
    }

    [Fact]
    public void Timed_race_without_leader_data_uses_own_pace_and_says_so()
    {
        var t = new FuelTracker();
        var s = Start(fuel: 90f);
        s.SessionLapsRemain = 32767;
        s.SessionTimeRemain = 100000;
        t.Update(s, 0.5);
        for (int i = 0; i < 3; i++) DriveLap(t, ref s, 3f, lapSec: 100);
        // Half a lap (50 s) to the line, 950 s left: crossings 50, 150, …, 950 → the one at 950 (= zero) ends it: 9.5 laps.
        s.LapDistPct = 0.5f;
        s.SessionTimeRemain = 950;
        var f = t.Update(s, 0.5);
        Assert.Equal(RaceEndBasis.TimedOwnPace, f.RaceEndBasis);
        Assert.Equal(9.5f, f.RaceLapsRemaining, 3);
        s.SessionTimeRemain = 0;
        Assert.Equal(0.5f, t.Update(s, 0.5).RaceLapsRemaining, 3); // finish this lap
    }

    [Fact]
    public void Unlimited_session_has_no_race_end()
    {
        var t = new FuelTracker();
        var s = Start();
        s.SessionLapsRemain = 32767;
        s.SessionTimeRemain = 604800;
        var f = t.Update(s, 0.5);
        Assert.Equal(RaceEndBasis.None, f.RaceEndBasis);
        Assert.Equal(0f, f.RaceLapsRemaining);
    }

    [Fact]
    public void Pace_lap_before_the_green_adds_the_rest_of_the_lap_to_a_lap_race()
    {
        var t = new FuelTracker();
        var s = Start(lapsRemain: 20);
        s.SessionState = 3;      // parade lap, rolling towards the line
        s.LapDistPct = 0.6f;
        var f = t.Update(s, 0.5);
        Assert.Equal(20.4f, f.RaceLapsRemaining, 3);
        Assert.Equal(20.4f, f.RaceLapsRemainingMin, 3);
        Assert.Equal(20.4f, f.RaceLapsRemainingMax, 3);
        s.SessionState = 1;      // still gridding: 0–1 pace lap still to come
        f = t.Update(s, 0.5);
        Assert.Equal(20f, f.RaceLapsRemainingMin, 3);
        Assert.Equal(21f, f.RaceLapsRemainingMax, 3);
    }

    [Fact]
    public void Checkered_flag_leaves_the_rest_of_the_lap_then_nothing()
    {
        var t = new FuelTracker();
        var s = Start(lapsRemain: 1);
        s.HasLeader = true;
        s.LeaderLapDistPct = 0.95f;
        s.LeaderLapSecLo = s.LeaderLapSecHi = 100f;
        s.LapDistPct = 0.7f;
        t.Update(s, 0.5);
        s.Flags = SessionFlagMask.Checkered;
        s.SessionState = 5;
        var f = t.Update(s, 0.5);
        Assert.Equal(RaceEndBasis.LastLap, f.RaceEndBasis);
        Assert.Equal(0.3f, f.RaceLapsRemaining, 3);
        s.Lap++;
        s.LapDistPct = 0.001f;
        f = t.Update(s, 0.5);
        Assert.Equal(RaceEndBasis.Finished, f.RaceEndBasis);
        Assert.Equal(0f, f.RaceLapsRemaining);
        Assert.False(f.PitRequired);
    }

    [Fact]
    public void Leader_who_raises_the_checkered_flag_has_finished()
    {
        var t = new FuelTracker();
        var s = Start(lapsRemain: 1);
        s.HasLeader = true;
        s.LeaderIsPlayer = true;
        s.LapDistPct = 0.99f;
        t.Update(s, 0.5);
        s.Lap++;                  // the player's own crossing …
        s.LapDistPct = 0.001f;
        s.SessionTime += 0.5;
        t.Update(s, 0.5);
        s.SessionState = 5;       // … raises the flag half a second later
        s.Flags = SessionFlagMask.Checkered;
        s.SessionTime += 0.5;
        Assert.Equal(RaceEndBasis.Finished, t.Update(s, 0.5).RaceEndBasis);
    }

    // ---------------------------------------------------------------- burn statistics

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
                Assert.Equal(3f, f.CurrentLapBurn, 2);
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
    public void Outlier_lap_does_not_skew_average_or_the_conservative_burn()
    {
        var t = new FuelTracker();
        var s = Start(fuel: 90f);
        t.Update(s, 0.5);
        foreach (float b in new[] { 3.0f, 3.05f, 2.95f, 4.6f, 3.0f })
            DriveLap(t, ref s, b);
        var f = t.Update(s, 0.5);
        Assert.InRange(f.AvgLapBurn, 2.98f, 3.02f); // 4.6 rejected (> 12 % from median 3.0)
        Assert.Equal(3.05f, f.MaxLapBurn, 2);        // conservative = highest lap that is not an outlier
        Assert.Equal(2.95f, f.MinLapBurn, 2);
        Assert.Equal(3.0f, f.LastLapBurn, 2);
        Assert.Equal(4, f.StatsLaps);
    }

    [Fact]
    public void A_new_stable_burn_level_is_adopted_after_three_laps()
    {
        // Fuel saving from lap 6: 3.0 → 2.6 L/lap (−13 %, outside the ±12 % band of the old median).
        var t = new FuelTracker();
        var s = Start(fuel: 95f);
        t.Update(s, 0.5);
        for (int i = 0; i < 5; i++) DriveLap(t, ref s, 3.0f);
        var f = DriveLap(t, ref s, 2.6f);
        Assert.InRange(f.AvgLapBurn, 2.97f, 3.03f); // one lap is not a new level
        f = DriveLap(t, ref s, 2.6f);
        Assert.InRange(f.AvgLapBurn, 2.97f, 3.03f); // two neither
        f = DriveLap(t, ref s, 2.6f);
        Assert.InRange(f.AvgLapBurn, 2.59f, 2.61f); // three agreeing laps are
        // … and back to full attack: adopted again after three laps, never rejected forever
        DriveLap(t, ref s, 3.0f);
        DriveLap(t, ref s, 3.0f);
        f = DriveLap(t, ref s, 3.0f);
        Assert.InRange(f.AvgLapBurn, 2.99f, 3.01f);
    }

    [Fact]
    public void Slipstream_noise_stays_in_the_average_without_flipping_the_level()
    {
        var t = new FuelTracker();
        var s = Start(fuel: 95f);
        t.Update(s, 0.5);
        float[] burns = { 3.0f, 2.85f, 3.1f, 2.9f, 3.15f, 2.95f, 3.05f, 2.9f, 3.1f, 3.0f };
        FuelTelemetry f = null!;
        foreach (float b in burns) f = DriveLap(t, ref s, b);
        // last 6: 3.15, 2.95, 3.05, 2.9, 3.1, 3.0 → mean 3.025
        Assert.Equal(3.025f, f.AvgLapBurn, 3);
        Assert.Equal(3.15f, f.MaxLapBurn, 3);
    }

    [Fact]
    public void Float_jitter_between_frames_does_not_dirty_a_lap()
    {
        var t = new FuelTracker();
        var s = Start(fuel: 60f);
        t.Update(s, 0.5);
        var rnd = new Random(7);
        int rises = 0;
        float prev = s.FuelLiters;
        for (int lap = 0; lap < 2; lap++)
        {
            float start = s.FuelLiters;
            // 60 Hz over a 100 s lap: 0.5 mL burned per frame, ±1 mL of noise → the level goes up between many frames
            for (int i = 1; i <= 6000; i++)
            {
                s.LapDistPct = i == 6000 ? 0.001f : i / 6000f;
                if (i == 6000) s.Lap++;
                s.FuelLiters = start - 3f * i / 6000f + (float)(rnd.NextDouble() - 0.5) * 0.002f;
                if (s.FuelLiters > prev) rises++;
                prev = s.FuelLiters;
                s.SessionTime += 100.0 / 6000;
                t.Update(s, 0.5);
            }
        }
        Assert.True(rises > 1000, $"precondition: the noise must make the level rise between frames ({rises})");
        Assert.Equal(2, t.CleanLapCount);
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
    public void Lap_counter_going_backwards_drops_only_the_lap_not_the_history()
    {
        // 153 such resets inside one session in the user's own recordings: the statistics must survive them.
        var t = new FuelTracker();
        var s = Start();
        t.Update(s, 0.5);
        DriveLap(t, ref s, 3f);
        DriveLap(t, ref s, 3f);
        s.Lap = 0;
        s.LapDistPct = 0.5f;
        var f = t.Update(s, 0.5);
        Assert.Equal(2, f.CleanLaps);
        Assert.Equal(3f, f.AvgLapBurn, 2);
    }

    [Fact]
    public void Session_change_inside_an_event_keeps_burn_and_marks_its_origin()
    {
        var t = new FuelTracker();
        var s = Start(race: false);
        s.SessionNum = 0; // practice
        t.Update(s, 0.5);
        for (int i = 0; i < 3; i++) DriveLap(t, ref s, 3f);
        s.SessionNum = 2; // race
        s.IsRaceSession = true;
        s.Lap = 0;
        s.LapDistPct = 0.9f;
        s.SessionState = 1;
        var f = t.Update(s, 0.5);
        Assert.Equal(3, f.CleanLaps);
        Assert.True(f.BurnFromEarlierSession);
        Assert.Equal(3f, f.AvgLapBurn, 2);
        t.Reset(); // a new event / car / source
        Assert.Equal(0, t.Update(s, 0.5).CleanLaps);
    }

    [Fact]
    public void Lap_counter_ticking_at_the_pit_exit_does_not_make_a_short_lap_count()
    {
        // Seen in real recordings: the counter ticks where the car leaves the pits (here at 92 % of the lap), so the
        // next "lap" ends 8 % of a lap later at the line. Its 0.21 L must not become the burn figure.
        var t = new FuelTracker();
        var s = Start(fuel: 50f, lapsRemain: 20, race: false);
        s.Lap = 0;
        s.LapDistPct = 0.90f;
        s.IsOnPitRoad = true;
        t.Update(s, 0.5);
        s.IsOnPitRoad = false;
        s.LapDistPct = 0.92f;
        s.Lap = 1;
        s.SessionTime += 1;
        t.Update(s, 0.5);
        float start = s.FuelLiters;
        for (int i = 1; i <= 7; i++)
        {
            s.LapDistPct = 0.92f + i * 0.01f;
            s.FuelLiters = start - 0.03f * i;
            s.SessionTime += 1;
            t.Update(s, 0.5);
        }
        s.LapDistPct = 0.001f;
        s.Lap = 2;
        s.SessionTime += 1;
        var f = t.Update(s, 0.5);
        Assert.Equal(0, f.CleanLaps);
        Assert.Equal(0f, f.LastLapBurn);
        // The first full lap from the line counts
        f = DriveLap(t, ref s, 3f);
        Assert.Equal(1, f.CleanLaps);
        Assert.Equal(3f, f.LastLapBurn, 2);
    }

    [Fact]
    public void Teleport_mid_lap_invalidates_lap()
    {
        var t = new FuelTracker();
        var s = Start();
        t.Update(s, 0.5);
        DriveLap(t, ref s, 3f);
        // tow: position jumps from 0.3 to 0.02 mid-lap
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

    // ---------------------------------------------------------------- strategy numbers

    [Fact]
    public void Lap_race_strategy_numbers()
    {
        var t = new FuelTracker();
        var s = Start(fuel: 40f, lapsRemain: 20);
        t.Update(s, 0.5);
        for (int i = 0; i < 3; i++) DriveLap(t, ref s, 3f);
        // fuel 31 L, at the line (0.001), leader = player, SessionLapsRemainEx 20 → 0.999 + 19 laps, 3 L/lap
        var f = t.Update(s, 0.5);
        Assert.Equal(20f, f.RaceLapsRemaining, 2);
        Assert.False(f.RaceLapsRemainingIsEstimate);
        Assert.Equal(31f / 3f, f.EstLapsOnFuel, 2);
        Assert.InRange(f.FuelToAddMinLiters, 29f - 0.02f, 29f + 0.02f);   // 20·3 − 31
        Assert.InRange(f.FuelToAddLiters, 30.5f - 0.02f, 30.5f + 0.02f);  // (20 + 0.5)·3 − 31
        Assert.True(f.PitRequired);
        Assert.Equal(1, f.PitStopsRemaining);
        Assert.True(f.IsPitWindowOpen); // 69 L of room ≥ 30.5 L needed
        Assert.InRange(f.TargetBurnPerLap, 31f / 20f - 0.002f, 31f / 20f + 0.002f);
        Assert.InRange(f.SaveNeededPerLap, 3f - 31f / 20f - 0.002f, 3f - 31f / 20f + 0.002f);
        // Lap equivalents the UI multiplies with any burn figure: 20 laps expected, 20 + 0.5 with the margin
        Assert.InRange(f.FinishFuelLaps, 20f - 0.01f, 20f + 0.01f);
        Assert.InRange(f.FinishFuelLapsRec, 20.5f - 0.01f, 20.5f + 0.01f);
        Assert.InRange(f.FuelAtFinishLiters, -29f - 0.02f, -29f + 0.02f);  // 31 − 60: runs dry before the end
        Assert.InRange(f.FuelSurplusLiters, -30.5f - 0.02f, -30.5f + 0.02f); // short of the recommended by 30.5
    }

    [Fact]
    public void Fuel_at_finish_and_surplus_use_different_targets()
    {
        // 70 L, 20 laps of 3 L to go, margin 0.5 lap: 10 L expected at the finish, but only 8.5 L of it
        // is beyond the recommended reserve (20.5 laps × 3 L = 61.5 L).
        var t = new FuelTracker();
        var s = Start(fuel: 79f, lapsRemain: 20);
        t.Update(s, 0.5);
        for (int i = 0; i < 3; i++) DriveLap(t, ref s, 3f);
        var f = t.Update(s, 0.5);
        Assert.InRange(f.FuelLevelLiters, 70f - 0.01f, 70f + 0.01f);
        Assert.Equal(0f, f.FuelToAddLiters);
        Assert.InRange(f.FuelAtFinishLiters, 10f - 0.02f, 10f + 0.02f);
        Assert.InRange(f.FuelSurplusLiters, 8.5f - 0.02f, 8.5f + 0.02f);
        Assert.False(f.PitRequired);
        Assert.Equal(0, f.PitStopsRemaining);
    }

    [Fact]
    public void Rest_of_the_lap_uses_where_the_fuel_is_burned_not_a_straight_line()
    {
        // 70 % of the lap's fuel goes in the first half (heavy braking zones), 30 % in the second.
        static float Used(float p) => p <= 0.5f ? 1.4f * p : 0.7f + 0.6f * (p - 0.5f);
        var t = new FuelTracker();
        var s = Start(fuel: 50f, lapsRemain: 20);
        t.Update(s, 0.5);
        DriveLap(t, ref s, 4f, usedAt: Used);
        DriveLap(t, ref s, 4f, usedAt: Used);
        // Half way round the next lap with 2 laps left (current included): 0.5 + 1 lap to drive.
        float start = s.FuelLiters;
        for (int i = 1; i <= 30; i++)
        {
            s.LapDistPct = i / 60f;
            s.FuelLiters = start - 4f * Used(i / 60f);
            s.SessionTime += 100.0 / 60;
            t.Update(s, 0.5);
        }
        s.SessionLapsRemain = 2;
        var f = t.Update(s, 0.5);
        // Needed: 30 % of a lap (1.2 L) + one lap (4 L) = 5.2 L; a straight line would say 2 + 4 = 6 L.
        Assert.InRange(f.FuelToFinishLiters, 5.2f - 0.05f, 5.2f + 0.05f);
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
    public void Allowed_tank_limits_stops_and_window()
    {
        // A 100 L tank restricted to 50 % by the series: the tracker gets 50 L (FuelMaxLtr × MaxFuelPct).
        var t = new FuelTracker();
        var s = Start(fuel: 45f, lapsRemain: 40);
        s.TankLiters = 50f;
        t.Update(s, 0.5);
        for (int i = 0; i < 3; i++) DriveLap(t, ref s, 3f);
        // 36 L, 40 laps × 3 L + margin 0.5 lap = 121.5 L needed → 85.5 L to add → 2 stops of ≤ 50 L
        var f = t.Update(s, 0.5);
        Assert.InRange(f.FuelToAddLiters, 85.5f - 0.05f, 85.5f + 0.05f);
        Assert.Equal(2, f.PitStopsRemaining);
        Assert.False(f.IsPitWindowOpen); // only 14 L fit now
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

    // ---------------------------------------------------------------- refuel flow

    private static void Refuel(FuelTracker t, ref FuelSample s, float rate, double seconds)
    {
        s.IsOnPitRoad = true;
        s.PitServiceActive = true;
        for (int i = 0; i < (int)(seconds * 60); i++)
        {
            s.SessionTime += 1.0 / 60;
            s.FuelLiters += rate / 60f;
            t.Update(s, 0.5);
        }
        s.PitServiceActive = false;
        s.SessionTime += 1.0 / 60;
        t.Update(s, 0.5);
    }

    [Fact]
    public void Without_a_measured_rate_there_is_no_fill_time()
    {
        var t = new FuelTracker();
        var s = Start(fuel: 20f, lapsRemain: 20);
        t.Update(s, 0.5);
        var f = DriveLap(t, ref s, 3f);
        Assert.True(f.FuelToAddLiters > 1f);
        Assert.Equal(RefuelRateSource.None, f.RefuelRateSource);
        Assert.Equal(0f, f.EstRefuelSeconds);
    }

    [Fact]
    public void Refuel_rate_is_measured_in_pit_service_and_used_for_the_fill_time()
    {
        var t = new FuelTracker();
        var s = Start(fuel: 20f, lapsRemain: 20);
        t.Update(s, 0.5);
        DriveLap(t, ref s, 3f);
        Refuel(t, ref s, 2.75f, 8.0); // 22 L at 2.75 L/s (as measured on real cars: 2.50–2.75)
        Assert.True(t.TakeNewRefuelMeasurement(out float rate));
        Assert.InRange(rate, 2.74f, 2.76f);
        Assert.False(t.TakeNewRefuelMeasurement(out _)); // reported once
        s.IsOnPitRoad = false;
        var f = t.Update(s, 0.5);
        Assert.Equal(RefuelRateSource.MeasuredNow, f.RefuelRateSource);
        Assert.InRange(f.EstRefuelSeconds, f.FuelToAddLiters / 2.76f, f.FuelToAddLiters / 2.74f);
    }

    [Fact]
    public void A_short_top_up_is_not_a_rate_measurement()
    {
        var t = new FuelTracker();
        var s = Start(fuel: 20f);
        t.Update(s, 0.5);
        Refuel(t, ref s, 2.7f, 1.5);
        Assert.False(t.TakeNewRefuelMeasurement(out _));
    }

    [Fact]
    public void User_rate_wins_over_stored_and_stored_over_nothing()
    {
        var t = new FuelTracker();
        var s = Start(fuel: 20f, lapsRemain: 20);
        t.Update(s, 0.5);
        DriveLap(t, ref s, 3f);
        var f = t.Update(s, new FuelOptions(0.5, "Avg", StoredRefuelRate: 2.5f));
        Assert.Equal(RefuelRateSource.MeasuredEarlier, f.RefuelRateSource);
        Assert.Equal(2.5f, f.RefuelRateLps);
        f = t.Update(s, new FuelOptions(0.5, "Avg", RefuelRateSetting: 3.0f, StoredRefuelRate: 2.5f));
        Assert.Equal(RefuelRateSource.UserSetting, f.RefuelRateSource);
        Assert.Equal(3.0f, f.RefuelRateLps);
    }

    // ---------------------------------------------------------------- practice mode

    [Fact]
    public void Practice_never_recommends_fuel_to_the_end_of_the_session()
    {
        var t = new FuelTracker();
        var s = Start(fuel: 10f, race: false);
        s.SessionLapsRemain = 32767;
        s.SessionTimeRemain = 3600; // one hour of practice left
        t.Update(s, 0.5);
        var f = DriveLap(t, ref s, 3f);
        Assert.Equal(FuelMode.Practice, f.Mode);
        Assert.Equal(0f, f.RaceLapsRemaining);
        Assert.Equal(0f, f.FuelToAddLiters);
        Assert.Equal(0, f.PitStopsRemaining);
        Assert.False(f.PitRequired);
        Assert.False(f.IsPitWindowOpen);
        Assert.Equal(7f / 3f, f.EstLapsOnFuel, 2);
        Assert.InRange(f.MinutesOnFuel, 7f / 3f * 100f / 60f - 0.01f, 7f / 3f * 100f / 60f + 0.01f);
    }

    [Fact]
    public void Practice_plans_a_lap_race_of_the_event()
    {
        var t = new FuelTracker();
        var s = Start(fuel: 60f, race: false);
        s.PlanRaceLaps = 20;
        t.Update(s, 0.5);
        for (int i = 0; i < 3; i++) DriveLap(t, ref s, 3f);
        var f = t.Update(s, 0.5);
        Assert.True(f.HasRacePlan);
        Assert.Equal(20f, f.PlanLapsMin, 3);
        Assert.Equal(21f, f.PlanLapsMax, 3);                  // + the pace lap
        Assert.Equal((20 + 1 + 0.5f) * 3f, f.PlanFuelLiters, 2); // 64.5 L
        Assert.Equal(0, f.PlanStops);                         // fits a 100 L tank
        s.TankLiters = 50f;
        Assert.Equal(1, t.Update(s, 0.5).PlanStops);          // 64.5 L from a 50 L tank
    }

    [Fact]
    public void Practice_plans_a_timed_race_with_a_lap_range()
    {
        // 2650 s race, own laps exactly 100 s → pace range 99.5–100.5 s, single class (ratio 1).
        // Same pace 100: crossings 100…2700 → 27 laps. Slow player 100.5 vs fast leader 99.5: leader finishes at
        // 27·99.5 = 2686.5, player crossings 26·100.5 = 2613 < 2686.5 ≤ 2713.5 → 27. Fast player 99.5 vs slow leader
        // 100.5: leader at 2713.5, player 27·99.5 = 2686.5 < 2713.5 ≤ 2786 → 28. Range 27–28 (+1 pace lap on top).
        var t = new FuelTracker();
        var s = Start(fuel: 90f, race: false);
        s.PlanRaceSeconds = 2650;
        s.PlanLeaderLapRatio = 1f;
        t.Update(s, 0.5);
        for (int i = 0; i < 3; i++) DriveLap(t, ref s, 3f, lapSec: 100);
        var f = t.Update(s, 0.5);
        Assert.True(f.HasRacePlan);
        Assert.Equal(27f, f.PlanLapsMin, 3);
        Assert.Equal(29f, f.PlanLapsMax, 3);
        Assert.Equal((28 + 1 + 0.5f) * 3f, f.PlanFuelLiters, 2);
    }

    [Fact]
    public void Hub_refuel_rate_buttons_stay_in_the_range_the_engine_accepts()
    {
        string Label(float v) => ApexHUD.Windows.HubWindow.RefuelRateLabel(v);
        float Step(float v, int dir) => ApexHUD.Windows.HubWindow.RefuelRateStep(v, dir);
        Assert.Equal("авто", Label(0f));
        Assert.Equal(2.0f, Step(0f, +1));          // leaving automatic
        Assert.Equal(0f, Step(0f, -1));            // already automatic
        Assert.Equal(2.1f, Step(2.0f, +1), 3);
        Assert.Equal(0.3f, Step(0.4f, -1), 3);
        Assert.Equal(0f, Step(0.3f, -1));          // below 0.3 L/s: back to automatic
        Assert.Equal(15f, Step(15f, +1));          // the top of the range
        Assert.Equal("2.4 л/с", Label(2.4f));
        // What the Hub shows is what the engine uses: "авто" exactly when the configured rate is 0
        foreach (float v in new[] { 0f, 0.2f, 0.3f, 2.4f, 15f, 15.1f, -1f })
            Assert.Equal(Label(v) == "авто",
                TelemetryConfig.FromSettings(new ApexHUD.Core.Settings.AppSettings { FuelRefuelRateLps = v }).FuelRefuelRateLps == 0f);
    }
}
