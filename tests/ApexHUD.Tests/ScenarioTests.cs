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
        // Relative: focus row once; cars physically ahead above it (far -> near), behind below it (near -> far).
        // The interval is a separate prediction: its sign follows the side, its size need not follow the row order
        // (a faster car further behind can need less time to reach the focus car than a slower one closer to it).
        if (s.Relative.Count > 0)
        {
            int fi = s.Relative.FindIndex(r => r.IsPlayer);
            Assert.True(fi >= 0, "relative without focus row");
            Assert.Single(s.Relative, r => r.IsPlayer);
            for (int i = 0; i < s.Relative.Count; i++)
            {
                var r = s.Relative[i];
                Assert.True(float.IsFinite(r.GapSeconds), "non-finite relative gap");
                if (i < fi) Assert.True(r.TrackOffsetPct >= 0f && r.GapSeconds >= 0f);
                if (i > fi) Assert.True(r.TrackOffsetPct < 0f && r.GapSeconds <= 0f);
                if (i > 0 && i != fi && i != fi + 1) Assert.True(s.Relative[i - 1].TrackOffsetPct > r.TrackOffsetPct
                    || (s.Relative[i - 1].TrackOffsetPct == r.TrackOffsetPct && s.Relative[i - 1].CarIdx < r.CarIdx), "rows not in physical order");
                if (!r.IsPlayer && r.GapSource is RelativeGapSource.Distance or RelativeGapSource.ScaledClassReference) Assert.True(r.GapRough, "rough source not marked rough");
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
                // Race: measured gaps (all taken at the same instant against the leader's path) can never put a car
                // closer to the leader than the car ahead on the same lap. Estimated values (iRacing F2Time from
                // different moments) are not forced into order any more — they are flagged instead.
                var p = i > 0 ? g.Drivers[i - 1] : null;
                if (s.Session.IsRaceSession && p != null && p.ClassPosition == d.ClassPosition - 1
                    && d.GapQuality == TimingQuality.Measured && p.GapQuality == TimingQuality.Measured && d.LapsDown == p.LapsDown)
                    Assert.True(d.GapToLeaderSeconds >= p.GapToLeaderSeconds - 1e-4f, $"gap decreases at P{d.ClassPosition}: {p.GapToLeaderSeconds} -> {d.GapToLeaderSeconds}");
                if (d.GapQuality == TimingQuality.Unavailable && i > 0 && s.Session.IsRaceSession)
                    Assert.Equal(0f, d.GapToLeaderSeconds);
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
        // The flow was measured from the fuel level during pit service; the simulator's configured flow is the
        // independent truth (no constant in the app: before the stop there was no rate at all)
        Assert.Equal(RefuelRateSource.MeasuredNow, h.Last.Fuel.RefuelRateSource);
        Assert.InRange(h.Last.Fuel.RefuelRateLps, h.Sim.RefuelRateLps * 0.98f, h.Sim.RefuelRateLps * 1.02f);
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

        // Pit counters did not leak from practice into the race. Burn per lap did, on purpose: it belongs to the
        // same car on the same track, so the race starts with a burn figure — flagged as coming from an earlier
        // session until the race has its own laps (phase-2 requirement: no history loss inside one event).
        Assert.NotNull(raceStart);
        Assert.All(raceStart!.Standings.SelectMany(g => g.Drivers), d => Assert.Equal(0, d.PitStops));
        Assert.True(raceStart.Fuel.CleanLaps > 0, "practice burn should be kept for the race");
        Assert.True(raceStart.Fuel.BurnFromEarlierSession);
        Assert.Equal(FuelMode.Race, raceStart.Fuel.Mode);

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
        // No EstTime at all: nothing may come from the class reference profile (it is never learned)
        Assert.All(h.Last!.Relative.Where(r => !r.IsPlayer), r => Assert.NotEqual(RelativeGapSource.ClassReference, r.GapSource));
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
    public void Zeroed_esttime_for_one_car_does_not_change_its_interval()
    {
        // Car 3 (GTP) reports EstTime 0 all race. Its interval never needs its own EstTime: the GTP reference profile
        // is learned from the other GTPs, and its own laps come from its positions. Same Relative as with intact data.
        var intact = new PipelineHarness("multiclass");
        var sim = ScenarioLibrary.Create("multiclass").Create();
        sim.ZeroEstTimeCars.Add(3);
        var zeroed = new PipelineHarness(sim);
        int compared = 0;
        for (int i = 0; i < 1300 * 60; i++) // the GTPs start ahead and pass the GT3 player when they lap it
        {
            intact.Run(1.0 / 60);
            zeroed.Run(1.0 / 60, s =>
            {
                AssertInvariants(s);
                AssertRelativeMatchesPhysicalOrder(s, sim);
            });
            var a = intact.Last?.Relative.FirstOrDefault(r => r.CarIdx == 3);
            var b = zeroed.Last?.Relative.FirstOrDefault(r => r.CarIdx == 3);
            Assert.Equal(a == null, b == null);
            if (a == null || b == null) continue;
            Assert.Equal(a.GapSource, b.GapSource);
            Assert.InRange(b.GapSeconds - a.GapSeconds, -0.01f, 0.01f);
            compared++;
        }
        Assert.True(compared > 1000, $"car 3 rarely in the relative: {compared}");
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
        Assert.Empty(h.Last.Radar.Cars); // radar is for the player's own car only
        Assert.Equal(CarProximityState.Off, h.Last.Radar.Proximity);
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
    [Fact]
    public void Corner_passes_under_caution_or_on_pit_road_are_shown_but_not_comparable()
    {
        // Pit stop at the end of lap 3, a full-course caution later: judged by the simulator's own state
        var sim = ScenarioLibrary.Create("pit-refuel").Create();
        sim.Events.Add(new SimEvent { Kind = SimEventKind.Caution, At = 700, Until = 800 });
        var h = new PipelineHarness(sim);
        // A pass is followed by the label of the live corner; when it changes, the pass that just ended is the
        // newest finished record. Its cleanliness is judged from the simulator's state during the pass.
        string? liveLabel = null;
        bool dirty = false, sawStart = false, hadRecords = false;
        int comparable = 0, notComparable = 0, wrong = 0;
        h.Run(1300, s =>
        {
            var me = h.Sim.Player;
            double t = h.Sim.Time;
            bool caution = h.Sim.Events.Any(e => e.Kind == SimEventKind.Caution && t >= e.At && t < e.Until);
            var recs = s.Inputs.RecentCorners;
            string? cur = recs.Count > 0 && recs[0].IsLiveCorner ? recs[0].Label : null;
            if (cur != liveLabel)
            {
                var done = recs.FirstOrDefault(r => !r.IsLiveCorner);
                // Only passes watched from their start; a pass dropped by a new reference lap leaves no record
                if (liveLabel != null && sawStart && done != null && done.Label == liveLabel)
                {
                    if (done.Comparable) comparable++; else notComparable++;
                    if (done.Comparable == dirty) wrong++;
                }
                liveLabel = cur;
                dirty = false;
                // The first corners appear at the line, possibly halfway through a corner: that pass is not judged
                sawStart = cur != null && hadRecords;
            }
            hadRecords = recs.Count > 0;
            if (cur != null && (caution || me.OnPitRoad || me.Surface != 3)) dirty = true;
        });
        Assert.True(comparable >= 2, $"comparable passes {comparable}");
        Assert.True(notComparable >= 2, $"passes under caution / on pit road {notComparable}");
        Assert.Equal(0, wrong);
    }
}

