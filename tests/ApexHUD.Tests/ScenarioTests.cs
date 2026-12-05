using ApexHUD.Core.Telemetry;
using ApexHUD.Core.Telemetry.Engines;
using ApexHUD.Core.Telemetry.Simulation;

namespace ApexHUD.Tests;

/// <summary>
/// End-to-end scenario tests: deterministic simulated iRacing frames -> production SnapshotBuilder.
/// They check verifiable invariants and exact expectations, never "looks fine".
/// </summary>
public class ScenarioTests
{
    internal static void AssertInvariants(TelemetrySnapshot s)
    {
        // Relative: focus row once, cars ahead (gap >= 0) above it ordered far->near, behind below near->far
        if (s.Relative.Count > 0)
        {
            int fi = s.Relative.FindIndex(r => r.IsPlayer);
            Assert.True(fi >= 0, "relative without focus row");
            Assert.Single(s.Relative, r => r.IsPlayer);
            for (int i = 0; i < s.Relative.Count; i++)
            {
                var r = s.Relative[i];
                Assert.True(float.IsFinite(r.GapSeconds), "non-finite relative gap");
                if (i < fi) Assert.True(r.GapSeconds >= 0f);
                if (i > fi) Assert.True(r.GapSeconds < 0f);
                if (i > 0 && i < fi) Assert.True(s.Relative[i - 1].GapSeconds >= r.GapSeconds);
                if (i > fi + 1) Assert.True(s.Relative[i - 1].GapSeconds >= r.GapSeconds);
            }
        }

        foreach (var g in s.Standings)
        {
            for (int i = 0; i < g.Drivers.Count; i++)
            {
                var d = g.Drivers[i];
                Assert.True(float.IsFinite(d.GapToLeaderSeconds) && d.GapToLeaderSeconds >= 0f);
                Assert.True(float.IsFinite(d.IntervalSeconds) && d.IntervalSeconds >= 0f);
                if (!d.HasGap) Assert.Equal(0f, d.GapToLeaderSeconds);
                if (i > 0) Assert.True(d.ClassPosition > g.Drivers[i - 1].ClassPosition, "class positions not increasing");
                // Race: a car can never be shown closer to the leader than the car directly ahead on the same lap
                var p = i > 0 ? g.Drivers[i - 1] : null;
                if (s.Session.IsRaceSession && p != null && p.ClassPosition == d.ClassPosition - 1
                    && d.HasGap && p.HasGap && d.LapsDown == p.LapsDown)
                    Assert.True(d.GapToLeaderSeconds >= p.GapToLeaderSeconds, $"gap decreases at P{d.ClassPosition}: {p.GapToLeaderSeconds} -> {d.GapToLeaderSeconds}");
            }
        }

        var f = s.Fuel;
        Assert.True(float.IsFinite(f.FuelLevelLiters) && float.IsFinite(f.EstLapsOnFuel) && float.IsFinite(f.FuelToAddLiters));
    }

    private static void AssertRelativeMatchesPhysicalOrder(TelemetrySnapshot s, RaceSimulator sim)
    {
        var focus = sim.Cars.First(c => c.Idx == s.FocusCarIdx);
        foreach (var r in s.Relative.Where(r => !r.IsPlayer))
        {
            var car = sim.Cars.First(c => c.Idx == r.CarIdx);
            float d = RelativeCalculator.WrapPct(car.Pct - focus.Pct);
            if (Math.Abs(d) < 0.001f) continue;
            Assert.True(Math.Sign(d) == Math.Sign(r.GapSeconds),
                $"car {r.CarIdx} ({car.Class.ShortName}) physical d={d:0.0000} but gap {r.GapSeconds:0.00}");
        }
    }

    [Fact]
    public void Gt3_race_relative_follows_physical_order()
    {
        var h = new PipelineHarness("gt3-race");
        int checks = 0;
        h.Run(240, s =>
        {
            AssertInvariants(s);
            if (s.Relative.Count > 0) { AssertRelativeMatchesPhysicalOrder(s, h.Sim); checks++; }
        });
        Assert.True(checks > 10000);
        Assert.Equal(h.Sim.PlayerIdx, h.Last!.FocusCarIdx);
        Assert.Equal(ConnectionState.OnTrack, h.Last.State);
        // 4 ahead + player + 4 behind, limited by how many cars are physically on each side
        var me = h.Sim.Player;
        int ahead = h.Sim.Cars.Count(c => c != me && RelativeCalculator.WrapPct(c.Pct - me.Pct) >= 0);
        int behind = h.Sim.Cars.Count - 1 - ahead;
        Assert.Equal(Math.Min(4, ahead) + 1 + Math.Min(4, behind), h.Last.Relative.Count);
    }

    [Fact]
    public void Multiclass_relative_sign_and_class_grouping()
    {
        var h = new PipelineHarness("multiclass");
        int closeGtpSamples = 0;
        h.Run(1500, s =>
        {
            AssertInvariants(s);
            AssertRelativeMatchesPhysicalOrder(s, h.Sim);
            closeGtpSamples += s.Relative.Count(r => r.CarIdx <= 6 && Math.Abs(r.GapSeconds) < 5f);
        });
        // Coverage: the faster class really came through the player's position (the case v1.2.2 got wrong)
        Assert.True(closeGtpSamples > 500, $"GTP never close to the player ({closeGtpSamples} samples)");
        var st = h.Last!.Standings;
        Assert.Equal(2, st.Count);
        Assert.Equal("GT3", st[0].ClassName); // focus car's class first
        Assert.Equal(10, st[0].TotalDrivers);
        Assert.Equal(6, st[1].TotalDrivers);
        Assert.True(h.Last.Session.OverallSof > 0);
    }

    [Fact]
    public void Lapped_cars_get_lap_down_without_flicker()
    {
        var h = new PipelineHarness("lapped");
        var history = new Dictionary<int, List<(double T, LapRelation R)>>();
        h.Run(1100, s =>
        {
            AssertInvariants(s);
            foreach (var r in s.Relative.Where(r => !r.IsPlayer))
            {
                if (!history.TryGetValue(r.CarIdx, out var l)) history[r.CarIdx] = l = new();
                if (l.Count == 0 || l[^1].R != r.LapRelation) l.Add((h.Sim.Time, r.LapRelation));
            }
        });

        Assert.Contains(h.Last!.Relative, r => r.LapRelation == LapRelation.LapDown);
        // A relation must never flip back within one second (S/F CarIdxLap lag must not cause flashes)
        foreach (var (car, l) in history)
            for (int i = 1; i < l.Count; i++)
                Assert.True(l[i].T - l[i - 1].T > 1.0, $"car {car} relation flicker at t={l[i].T:0.00}");
    }

    [Fact]
    public void Pit_stop_counted_and_fuel_excludes_in_and_out_laps()
    {
        var h = new PipelineHarness("pit-refuel");
        float minFuel = float.MaxValue;
        h.RunUntil(s => s.Session.CurrentLap >= 8, 1400, s =>
        {
            AssertInvariants(s);
            minFuel = Math.Min(minFuel, s.Fuel.FuelLevelLiters);
        });
        var me = h.Last!.Standings.SelectMany(g => g.Drivers).First(d => d.CarIdx == h.Sim.PlayerIdx);
        Assert.Equal(1, me.PitStops);
        var car2 = h.Last.Standings.SelectMany(g => g.Drivers).First(d => d.CarIdx == 2);
        Assert.Equal(1, car2.PitStops);
        Assert.True(h.Last.Fuel.FuelLevelLiters > minFuel + 20f, "refuel not visible");
        // laps 1..7 driven; in-lap 3 and out-lap 4 dirty; lap 1 starts from the grid behind the line (dirty)
        Assert.InRange(h.Last.Fuel.CleanLaps, 3, 5);
        Assert.InRange(h.Last.Fuel.AvgLapBurn, 2.9f * 0.95f, 2.9f * 1.05f);
    }

    [Fact]
    public void Overtaking_player_gains_positions()
    {
        var h = new PipelineHarness("overtakes");
        h.RunUntil(s => s.Session.CurrentLap >= 9, 1600, AssertInvariants);
        var me = h.Last!.Standings[0].Drivers.First(d => d.IsPlayer);
        Assert.True(me.ClassPosition < 10, $"player still P{me.ClassPosition}");
        Assert.True(me.PosDelta > 0);
    }

    [Fact]
    public void Yellow_flag_laps_are_excluded_from_fuel()
    {
        var h = new PipelineHarness("yellow");
        h.RunUntil(s => s.Session.CurrentLap >= 7, 1400, AssertInvariants);
        Assert.InRange(h.Last!.Fuel.AvgLapBurn, 2.9f * 0.96f, 2.9f * 1.04f);
        Assert.Equal(FuelConfidence.Good, h.Last.Fuel.Confidence);
    }

    [Fact]
    public void Race_finish_classification_matches_official_order()
    {
        var h = new PipelineHarness("finish");
        h.RunUntil(s => s.Session.SessionState >= 6, 900, AssertInvariants);
        var official = h.Sim.Cars.OrderBy(c => c.Position).Select(c => c.Idx).ToList();
        var shown = h.Last!.Standings[0].Drivers.Select(d => d.CarIdx).ToList();
        Assert.Equal(official, shown);
        Assert.True(h.Last.Session.IsSessionFinished);
    }

    [Fact]
    public void Practice_qualify_race_transitions_reset_session_state()
    {
        var h = new PipelineHarness("sessions");
        var types = new List<string>();
        TelemetrySnapshot? raceStart = null;
        h.RunUntil(s => s.Session.IsRaceSession && s.Session.SessionState >= 4 && s.Session.CurrentLap >= 2, 1400, s =>
        {
            AssertInvariants(s);
            if (types.Count == 0 || types[^1] != s.Session.SessionType) types.Add(s.Session.SessionType);
            if (s.Session.IsRaceSession && raceStart == null) raceStart = s;

            if (!s.Session.IsRaceSession && s.Standings.Count > 0)
            {
                // Practice / qualifying: ordered by best lap; cars without a time at the bottom
                var d = s.Standings[0].Drivers;
                for (int i = 1; i < d.Count; i++)
                    if (d[i].BestLapSeconds > 10f) Assert.True(d[i - 1].BestLapSeconds > 10f && d[i - 1].BestLapSeconds <= d[i].BestLapSeconds);
            }
        });
        Assert.Equal(new[] { "PRACTICE", "LONE QUALIFY", "RACE" }, types);

        // Fuel history and pit counters did not leak from practice into the race
        Assert.NotNull(raceStart);
        Assert.Equal(0, raceStart!.Fuel.CleanLaps);
        Assert.All(raceStart.Standings.SelectMany(g => g.Drivers), d => Assert.Equal(0, d.PitStops));

        // Grid = qualifying result
        var qual = h.Builder.Meta.GridClassPosByIdx;
        Assert.NotEmpty(qual);
        var startOrder = raceStart.Standings[0].Drivers.Select(d => d.CarIdx).ToList();
        var gridOrder = qual.OrderBy(kv => kv.Value).Select(kv => kv.Key).ToList();
        Assert.Equal(gridOrder, startOrder);
    }

    [Fact]
    public void Missing_esttime_and_temps_degrade_gracefully()
    {
        var h = new PipelineHarness("telemetry-loss");
        h.Run(200, s =>
        {
            AssertInvariants(s);
            AssertRelativeMatchesPhysicalOrder(s, h.Sim);
        });
        Assert.All(h.Last!.Relative.Where(r => !r.IsPlayer), r => Assert.False(r.GapFromEstTime));
        Assert.True(float.IsNaN(h.Last.Session.TrackTempC));
        Assert.True(float.IsNaN(h.Last.Session.AirTempC));
    }

    /// <summary>
    /// A connection loss in the same online session (sim hitch, crash and rejoin) must not wipe the race state:
    /// fuel history and pit counts survive; the snapshot pipeline resumes on the next tick.
    /// </summary>
    [Fact]
    public void Connection_loss_in_same_online_session_keeps_fuel_history()
    {
        var h = new PipelineHarness("gt3-race");
        h.Run(600);
        int cleanBefore = h.Last!.Fuel.CleanLaps;
        Assert.True(cleanBefore >= 2, $"precondition: {cleanBefore} clean laps");

        h.Builder.ResetConnection();
        h.Run(2);
        Assert.Equal(cleanBefore, h.Last!.Fuel.CleanLaps);

        h.Builder.Reset(); // a full reset (new source) still clears it
        h.Run(2);
        Assert.Equal(0, h.Last!.Fuel.CleanLaps);
    }

    /// <summary>NaN / infinity in SDK floats (seen during loading and resets) must never reach a displayed value.</summary>
    [Fact]
    public void Nan_and_infinite_sdk_values_never_reach_the_snapshot()
    {
        var sim = ScenarioLibrary.Create("multiclass").Create();
        var builder = new SnapshotBuilder();
        var opt = new BuildOptions { HeavyIntervalFrames = 1, StandingsMaxRows = 40 };
        int checkedFrames = 0;
        for (int i = 0; i < 400 * 60; i++)
        {
            sim.Step();
            var f = sim.Frame;
            if (i % 7 == 0)
            {
                for (int c = 0; c < 64; c++) f.Write("CarIdxF2Time", c % 2 == 0 ? float.NaN : float.PositiveInfinity, c);
                f.Write("CarIdxEstTime", float.NaN, 1);
                f.Write("CarIdxLapDistPct", float.NaN, 2);
                f.Write("Speed", float.NaN);
                f.Write("RPM", float.NegativeInfinity);
                f.Write("FuelLevel", float.NaN);
            }
            builder.UpdateSessionInfo(sim.SessionInfoVersion, () => sim.Yaml);
            var s = builder.Build(f, opt);
            if (s == null) continue;
            checkedFrames++;
            AssertInvariants(s);
            Assert.True(float.IsFinite(s.Inputs.SpeedMs) && float.IsFinite(s.Inputs.Rpm), "speed/rpm not finite");
            Assert.True(float.IsFinite(s.Fuel.FuelLevelLiters), "fuel not finite");
            Assert.All(s.Relative, r => Assert.True(float.IsFinite(r.GapSeconds)));
        }
        Assert.True(checkedFrames > 20_000);
    }

    [Fact]
    public void Zeroed_esttime_for_one_car_uses_position_fallback_for_that_car_only()
    {
        var sim = ScenarioLibrary.Create("multiclass").Create();
        sim.ZeroEstTimeCars.Add(3);
        var h = new PipelineHarness(sim);
        h.Run(300, s =>
        {
            AssertInvariants(s);
            AssertRelativeMatchesPhysicalOrder(s, h.Sim);
            foreach (var r in s.Relative.Where(r => !r.IsPlayer))
                Assert.Equal(r.CarIdx != 3, r.GapFromEstTime);
        });
    }

    [Fact]
    public void Spectator_follows_camera_car()
    {
        var h = new PipelineHarness("spectator");
        var focusSeen = new HashSet<int>();
        h.Run(120, s =>
        {
            AssertInvariants(s);
            if (h.Sim.Time > 6)
            {
                Assert.Equal(ConnectionState.Spectating, s.State);
                Assert.NotEqual(40, s.FocusCarIdx);
                Assert.Equal(s.FocusCarIdx, s.Relative.First(r => r.IsPlayer).CarIdx);
                focusSeen.Add(s.FocusCarIdx);
            }
        });
        Assert.True(focusSeen.Count >= 5, "camera switches were not followed");
        Assert.False(h.Last!.IsDriving);
        Assert.Empty(h.Last.Radar.Blips); // radar is for the player's own car only
    }

    [Fact]
    public void Invalid_lap_does_not_break_delta_or_fuel()
    {
        var h = new PipelineHarness("invalid-lap");
        bool sawOff = false;
        h.Run(260, s =>
        {
            AssertInvariants(s);
            if (h.Sim.Time > 200.1 && h.Sim.Time < 202.9)
            {
                Assert.False(s.Inputs.HasLapDelta);
                sawOff = true;
            }
        });
        Assert.True(sawOff);
    }
}
