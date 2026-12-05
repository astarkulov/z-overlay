using ApexHUD.Core.Telemetry.TrackMap;
using ApexHUD.Tests.Support;

namespace ApexHUD.Tests;

internal static class TrackMapAssert
{
    public const int TrackId = 4242;

    static TrackMapAssert() => ApexHUD.Core.Diagnostics.Log.FilePath = null;

    /// <summary>
    /// RMS distance between a map and the exact layout at the same lap fractions. Both are centred; no rotation is
    /// allowed because YawNorth is an absolute heading (a turned map would be a bug).
    /// </summary>
    public static double RmsVsTruth(TrackMapData map, SyntheticTrack track)
    {
        var truth = Enumerable.Range(0, map.Bins).Select(k => track.PointAt((double)k / map.Bins)).ToArray();
        double cx = truth.Average(p => p.X), cy = truth.Average(p => p.Y);
        double s = 0;
        for (int k = 0; k < map.Bins; k++)
        {
            double dx = map.Points[k].X - (truth[k].X - cx), dy = map.Points[k].Y - (truth[k].Y - cy);
            s += dx * dx + dy * dy;
        }
        return Math.Sqrt(s / map.Bins);
    }

    public static double Distance(TrackMapPoint a, TrackMapPoint b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));

    /// <summary>A learned map of a circle (two clean laps).</summary>
    public static TrackMapData CircleMap(double radius = 400, int trackId = TrackId, string config = "")
    {
        var track = SyntheticTrack.Circle(radius);
        var rec = new TrackMapRecorder(trackId, config, track.Length);
        SyntheticDriver.Feed(rec, SyntheticDriver.Drive(track, 2.1));
        return rec.Map ?? throw new InvalidOperationException("circle map was not learned");
    }
}

public class TrackMapRecorderTests
{
    private const int TrackId = TrackMapAssert.TrackId;

    [Fact]
    public void Perfect_circle_closes_and_matches_the_true_geometry()
    {
        var track = SyntheticTrack.Circle(400);
        var rec = new TrackMapRecorder(TrackId, "Oval", track.Length);
        // Starts at 95 %: S/F crossings at 1, 2 and 3 laps -> exactly two complete laps; the partial ones never count
        var results = SyntheticDriver.Feed(rec, SyntheticDriver.Drive(track, 2.1, startPct: 0.95));

        Assert.Equal(2, results.Count(r => r.Outcome == TrackMapLapOutcome.Accepted));
        Assert.DoesNotContain(results, r => r.Outcome == TrackMapLapOutcome.Rejected);
        var map = rec.Map;
        Assert.NotNull(map);
        Assert.Equal(TrackMapData.DefaultBins, map.Bins);
        Assert.Equal(2, map.Quality.LapsUsed);
        Assert.True(map.Quality.ClosureErrorMeters < 0.05, $"closure {map.Quality.ClosureErrorMeters:0.000} m");
        Assert.InRange(map.Quality.LapLengthMeters / track.Length, 0.9999, 1.0001);
        Assert.InRange(map.PerimeterMeters / track.Length, 0.999, 1.0);
        Assert.True(TrackMapAssert.RmsVsTruth(map, track) < 0.05, $"rms {TrackMapAssert.RmsVsTruth(map, track):0.000} m");
        // S/F (bin 0) is the north point of the clockwise circle: heading is absolute, the map is never turned
        Assert.InRange(map.Points[0].X, -0.05, 0.05);
        Assert.InRange(map.Points[0].Y, 399.95, 400.05);
        Assert.InRange(map.Points[250].X, 399.95, 400.05); // a quarter lap later: due east
    }

    public static TheoryData<string, TrackMapRejectReason> Incidents => new()
    {
        { "pit-road", TrackMapRejectReason.PitRoad },
        { "pit-stall-surface", TrackMapRejectReason.PitRoad },
        { "approaching-pits-surface", TrackMapRejectReason.PitRoad },
        { "tow", TrackMapRejectReason.Towed },
        { "off-track", TrackMapRejectReason.OffTrack },
        { "not-in-world", TrackMapRejectReason.NotInWorld },
        { "pct-jump", TrackMapRejectReason.LapDistJump },
        { "time-gap", TrackMapRejectReason.TimeGap },
        { "time-reversed", TrackMapRejectReason.TimeReversed },
        { "backwards", TrackMapRejectReason.WentBackwards },
        { "lap-counter-reset", TrackMapRejectReason.LapCounterJump },
        { "spin", TrackMapRejectReason.Spin },
        { "nan-speed", TrackMapRejectReason.BadSample },
        { "infinite-yaw", TrackMapRejectReason.BadSample },
        { "flipped", TrackMapRejectReason.BadSample },
    };

    [Theory]
    [MemberData(nameof(Incidents))]
    public void Lap_with_an_incident_is_rejected_and_never_used(string incident, TrackMapRejectReason expected)
    {
        var track = SyntheticTrack.Circle(300);
        const double start = 0.95, speed = 45;
        var samples = SyntheticDriver.Drive(track, 3.1, start, speed, withVelocity: true);
        // The incident happens in the middle of the first complete lap (S/F at 1.0 -> 2.0)
        var (from, to) = SyntheticDriver.Range(samples, track, start, speed, 1.40, 1.45);
        Assert.True(to - from > 30);
        for (int i = from; i < to; i++)
        {
            var s = samples[i];
            samples[i] = incident switch
            {
                "pit-road" => s with { OnPitRoad = true },
                "pit-stall-surface" => s with { TrackSurface = 1 },
                "approaching-pits-surface" => s with { TrackSurface = 2 },
                "tow" => s with { TowTime = 12.5f },
                "off-track" => s with { TrackSurface = 0 },
                "not-in-world" => s with { IsOnTrack = false, TrackSurface = -1, LapDistPct = -1 },
                "pct-jump" => s with { LapDistPct = s.LapDistPct + 0.05f },
                "backwards" => s with { LapDistPct = s.LapDistPct - 0.01f },
                "spin" => s with { VelocityX = (float)(s.Speed * Math.Cos(1.1)), VelocityY = (float)(s.Speed * Math.Sin(1.1)) },
                "nan-speed" when i == from => s with { Speed = float.NaN },
                "infinite-yaw" when i == from => s with { YawNorth = float.PositiveInfinity },
                "flipped" => s with { Pitch = 1.2f },
                _ => s
            };
        }
        if (incident == "time-gap") samples.RemoveRange(from, 30); // 0.5 s without data
        if (incident == "time-reversed")
            for (int i = from; i < samples.Count; i++) samples[i] = samples[i] with { SessionTime = samples[i].SessionTime - 60 };
        if (incident == "lap-counter-reset")
            for (int i = from; i < samples.Count; i++) samples[i] = samples[i] with { Lap = samples[i].Lap - 2 };

        var rec = new TrackMapRecorder(TrackId, "", track.Length);
        var results = SyntheticDriver.Feed(rec, samples);

        var first = results[0];
        Assert.Equal(TrackMapLapOutcome.Rejected, first.Outcome);
        Assert.Equal(expected, first.Result.Reason);
        // The clean laps after the incident still build a map, and the incident lap is not part of it
        Assert.NotNull(rec.Map);
        Assert.All(rec.UsedLaps, l => Assert.True(l.EndSessionTime > first.Result.EndSessionTime));
        Assert.True(TrackMapAssert.RmsVsTruth(rec.Map, track) < 0.1);
    }

    [Fact]
    public void Partial_laps_are_never_accepted()
    {
        var track = SyntheticTrack.Circle(300);
        // Joined mid-lap and drove 1.5 laps: one S/F crossing, but no complete S/F-to-S/F lap
        var rec = new TrackMapRecorder(TrackId, "", track.Length);
        var results = SyntheticDriver.Feed(rec, SyntheticDriver.Drive(track, 1.5, startPct: 0.3));
        Assert.Empty(results);
        Assert.Null(rec.Map);
        Assert.True(rec.IsRecordingLap);
        Assert.InRange(rec.CurrentLapProgress, 0.75, 0.85);

        // Out-lap: the S/F line is crossed on pit road, so recording only starts at the next clean crossing
        var rec2 = new TrackMapRecorder(TrackId, "", track.Length);
        var samples = SyntheticDriver.Drive(track, 1.0, startPct: 0.9); // 0.9 -> 1.9 laps
        int pitEnd = SyntheticDriver.Range(samples, track, 0.9, 50, 0.9, 1.05).To;
        for (int i = 0; i < pitEnd; i++) samples[i] = samples[i] with { OnPitRoad = true, TrackSurface = 2 };
        Assert.Empty(SyntheticDriver.Feed(rec2, samples));
        Assert.False(rec2.IsRecordingLap);
        Assert.Null(rec2.Map);
    }

    [Fact]
    public void Driven_length_must_match_the_session_track_length()
    {
        var track = SyntheticTrack.Circle(300);
        var rec = new TrackMapRecorder(TrackId, "", track.Length * 1.2); // session says the lap is 20 % longer
        var results = SyntheticDriver.Feed(rec, SyntheticDriver.Drive(track, 2.1));
        Assert.Equal(2, results.Count);
        Assert.All(results, r => Assert.Equal(TrackMapRejectReason.LengthOutOfRange, r.Result.Reason));
        Assert.Null(rec.Map);
    }

    [Fact]
    public void Figure_eight_layout_survives_and_keeps_both_branches_apart()
    {
        var track = SyntheticTrack.FigureEight(500, 300);
        var rec = new TrackMapRecorder(TrackId, "Figure 8", track.Length);
        var results = SyntheticDriver.Feed(rec, SyntheticDriver.Drive(track, 2.1, 0.95, 40));
        Assert.Equal(2, results.Count(r => r.Outcome == TrackMapLapOutcome.Accepted));
        var map = rec.Map;
        Assert.NotNull(map);
        Assert.True(TrackMapAssert.RmsVsTruth(map, track) < 0.1);

        // The outline really crosses itself: lap fractions 0.25 and 0.75 are the same physical point...
        Assert.True(TrackMapAssert.Distance(map.PositionAt(0.25), map.PositionAt(0.75)) < 0.5);
        // ...passed in two different directions (a crossing, not a touch)
        var d1 = (map.PositionAt(0.26).X - map.PositionAt(0.24).X, map.PositionAt(0.26).Y - map.PositionAt(0.24).Y);
        var d2 = (map.PositionAt(0.76).X - map.PositionAt(0.74).X, map.PositionAt(0.76).Y - map.PositionAt(0.74).Y);
        double cos = (d1.Item1 * d2.Item1 + d1.Item2 * d2.Item2)
            / Math.Sqrt((d1.Item1 * d1.Item1 + d1.Item2 * d1.Item2) * (d2.Item1 * d2.Item1 + d2.Item2 * d2.Item2));
        Assert.True(Math.Abs(cos) < 0.8, $"branches cross at acos {Math.Acos(cos) * 180 / Math.PI:0} deg");

        // Cars are placed by lap fraction, so two cars approaching the crossing on different branches stay apart
        var proj = new TrackMapProjector();
        proj.Update(map, 400, 300);
        Assert.True(proj.TryProject(0.22, out var a));
        Assert.True(proj.TryProject(0.72, out var b));
        Assert.True(TrackMapAssert.Distance(a, b) > 20, "cars on different branches collapsed onto one point");
    }

    [Fact]
    public void Closure_error_is_spread_linearly_and_large_errors_are_rejected()
    {
        var track = SyntheticTrack.Circle(400);
        // Speed reads 2 % high on the first half of each lap: the dead-reckoned lap ends 0.02 × 2R = 16 m from its start
        var samples = SyntheticDriver.Drive(track, 2.1).Select(s => s.LapDistPct < 0.5f ? s with { Speed = s.Speed * 1.02f } : s).ToList();
        var rec = new TrackMapRecorder(TrackId, "", track.Length);
        SyntheticDriver.Feed(rec, samples);
        var map = rec.Map;
        Assert.NotNull(map);
        Assert.InRange(map.Quality.ClosureErrorMeters, 15, 17);
        // After the correction the outline closes: the S/F step is an ordinary bin step, not a 16 m jump
        double typical = map.PerimeterMeters / map.Bins;
        Assert.InRange(TrackMapAssert.Distance(map.Points[^1], map.Points[0]) / typical, 0.8, 1.25);
        // The distortion left by the linear correction stays below the closure error itself
        Assert.True(TrackMapAssert.RmsVsTruth(map, track) < map.Quality.ClosureErrorMeters / 2);

        // 10 % too fast on half the lap: ~80 m = 3.2 % of the lap -> rejected (track length unknown: isolate this check)
        var bad = SyntheticDriver.Drive(track, 2.1).Select(s => s.LapDistPct < 0.5f ? s with { Speed = s.Speed * 1.10f } : s).ToList();
        var rec2 = new TrackMapRecorder(TrackId, "", 0);
        var results = SyntheticDriver.Feed(rec2, bad);
        Assert.Equal(2, results.Count);
        Assert.All(results, r => Assert.Equal(TrackMapRejectReason.ClosureTooLarge, r.Result.Reason));
        Assert.Null(rec2.Map);
    }

    [Fact]
    public void Velocity_slip_is_used_with_the_verified_sign()
    {
        var track = SyntheticTrack.Circle(400);
        const double slip = 0.12; // the nose points 6.9° right of the travel direction; velocity has a left component
        var samples = SyntheticDriver.Drive(track, 2.1, withVelocity: true)
            .Select(s => s with
            {
                YawNorth = (float)(s.YawNorth + slip),
                VelocityX = (float)(s.Speed * Math.Cos(slip)),
                VelocityY = (float)(s.Speed * Math.Sin(slip))
            }).ToList();

        var rec = new TrackMapRecorder(TrackId, "", track.Length);
        SyntheticDriver.Feed(rec, samples);
        Assert.NotNull(rec.Map);
        Assert.True(TrackMapAssert.RmsVsTruth(rec.Map, track) < 0.1); // true direction of travel recovered

        // Heading only: the same laps close but come out turned by the slip angle (2R·sin(slip/2) ≈ 48 m)
        var rec2 = new TrackMapRecorder(TrackId, "", track.Length);
        SyntheticDriver.Feed(rec2, samples.Select(s => s with { VelocityX = float.NaN, VelocityY = float.NaN }));
        Assert.NotNull(rec2.Map);
        Assert.InRange(TrackMapAssert.RmsVsTruth(rec2.Map, track), 40, 56);
    }

    [Fact]
    public void Pitch_turns_the_3d_speed_into_ground_distance()
    {
        var track = SyntheticTrack.Circle(400);
        // Up and down hills (±7°, three crests per lap): Speed reads the 3-D speed, 1/cos(pitch) above the ground speed
        var samples = SyntheticDriver.Drive(track, 2.1, withVelocity: true).Select(s =>
        {
            double pitch = 0.12 * Math.Sin(2 * Math.PI * 3 * s.LapDistPct);
            return s with { Speed = (float)(s.Speed / Math.Cos(pitch)), VelocityX = (float)(s.Speed / Math.Cos(pitch)), Pitch = (float)pitch };
        }).ToList();

        var rec = new TrackMapRecorder(TrackId, "", track.Length);
        SyntheticDriver.Feed(rec, samples);
        Assert.NotNull(rec.Map);
        Assert.True(TrackMapAssert.RmsVsTruth(rec.Map, track) < 0.1);
        Assert.InRange(rec.Map.PerimeterMeters / track.Length, 0.999, 1.0);
        // The driven (3-D) length is longer: mean 1/cos(0.12·sin) ≈ 1.0036
        Assert.InRange(rec.Map.Quality.LapLengthMeters / track.Length, 1.002, 1.005);

        // Without pitch the outline comes out stretched by the same factor
        var rec2 = new TrackMapRecorder(TrackId, "", track.Length);
        SyntheticDriver.Feed(rec2, samples.Select(s => s with { Pitch = float.NaN }));
        Assert.NotNull(rec2.Map);
        Assert.True(TrackMapAssert.RmsVsTruth(rec2.Map, track) > 1.0);
        Assert.InRange(rec2.Map.PerimeterMeters / track.Length, 1.002, 1.005);
    }

    [Fact]
    public void Consensus_keeps_the_majority_shape()
    {
        var circle = SyntheticTrack.Circle(400);
        var ellipse = SyntheticTrack.Ellipse(470, 330);
        var seedRec = new TrackMapRecorder(TrackId, "", 0, options: new TrackMapRecorderOptions { TargetLaps = 3 });
        SyntheticDriver.Feed(seedRec, SyntheticDriver.Drive(circle, 3.1));
        var seed = seedRec.Map;
        Assert.NotNull(seed);
        Assert.Equal(3, seed.Quality.LapsUsed);
        Assert.True(seedRec.IsComplete);

        var rec = new TrackMapRecorder(TrackId, "", 0, seed, new TrackMapRecorderOptions { TargetLaps = 10 });
        Assert.True(rec.SeedUsed);
        var results = SyntheticDriver.Feed(rec, SyntheticDriver.Drive(ellipse, 4.1));
        Assert.Equal(4, results.Count);
        // Laps of a different shape are outvoted by the 3-lap map...
        Assert.Equal(TrackMapRejectReason.InconsistentWithMap, results[0].Result.Reason);
        Assert.Equal(TrackMapRejectReason.InconsistentWithMap, results[1].Result.Reason);
        Assert.True(results[0].Result.DeviationMeters > 20);
        // ...until they outnumber it (4 > 3): then the map follows the majority
        Assert.Equal(TrackMapLapOutcome.Accepted, results[3].Outcome);
        Assert.Equal(4, rec.Map!.Quality.LapsUsed);
        Assert.True(TrackMapAssert.RmsVsTruth(rec.Map, ellipse) < 0.1);
    }

    [Fact]
    public void A_complete_stored_map_stops_learning()
    {
        var circle = SyntheticTrack.Circle(400);
        var seedRec = new TrackMapRecorder(TrackId, "GP", 0, options: new TrackMapRecorderOptions { TargetLaps = 2 });
        SyntheticDriver.Feed(seedRec, SyntheticDriver.Drive(circle, 2.1));
        var seed = seedRec.Map!;

        var rec = new TrackMapRecorder(TrackId, "gp", 0, seed, new TrackMapRecorderOptions { TargetLaps = 2 });
        Assert.True(rec.IsComplete);
        Assert.Same(seed, rec.Map);
        Assert.Empty(SyntheticDriver.Feed(rec, SyntheticDriver.Drive(circle, 2.1)));
        Assert.Same(seed, rec.Map);

        // A seed of another track or configuration is never used
        Assert.False(new TrackMapRecorder(TrackId + 1, "GP", 0, seed).SeedUsed);
        Assert.False(new TrackMapRecorder(TrackId, "Oval", 0, seed).SeedUsed);
    }

    [Fact]
    public void Duplicate_frames_and_pauses_change_nothing()
    {
        var track = SyntheticTrack.Circle(350);
        var samples = SyntheticDriver.Drive(track, 2.1);
        var rec = new TrackMapRecorder(TrackId, "", track.Length);
        SyntheticDriver.Feed(rec, samples);

        // Every frame twice (same SessionTime), plus a 3 s pause (sim paused: time frozen) in the middle of a lap
        var noisy = new List<TrackMapSample>();
        for (int i = 0; i < samples.Count; i++)
        {
            noisy.Add(samples[i]);
            noisy.Add(samples[i]);
            if (i == samples.Count / 2) for (int k = 0; k < 180; k++) noisy.Add(samples[i]);
        }
        var rec2 = new TrackMapRecorder(TrackId, "", track.Length);
        SyntheticDriver.Feed(rec2, noisy);

        Assert.NotNull(rec.Map);
        Assert.NotNull(rec2.Map);
        Assert.Equal(rec.Map.Quality.LapsUsed, rec2.Map.Quality.LapsUsed);
        for (int k = 0; k < rec.Map.Bins; k++)
            Assert.True(TrackMapAssert.Distance(rec.Map.Points[k], rec2.Map.Points[k]) < 1e-9);
    }

    [Fact]
    public void Garbage_input_never_throws_and_never_produces_a_map()
    {
        var rnd = new Random(1234);
        float[] floats = { float.NaN, float.PositiveInfinity, float.NegativeInfinity, -1, 0, 0.5f, 1, 1.5f, 1e9f, -1e9f };
        var rec = new TrackMapRecorder(TrackId, "", 2000);
        double t = 0;
        for (int i = 0; i < 200_000; i++)
        {
            t += rnd.Next(4) switch { 0 => 0, 1 => 1.0 / 60, 2 => -0.5, _ => rnd.NextDouble() };
            var s = new TrackMapSample
            {
                SessionTime = rnd.Next(50) == 0 ? double.NaN : t,
                LapDistPct = rnd.Next(3) == 0 ? floats[rnd.Next(floats.Length)] : (float)rnd.NextDouble(),
                Lap = rnd.Next(-2, 5),
                Speed = rnd.Next(3) == 0 ? floats[rnd.Next(floats.Length)] : (float)(rnd.NextDouble() * 90),
                YawNorth = rnd.Next(3) == 0 ? floats[rnd.Next(floats.Length)] : (float)(rnd.NextDouble() * 7 - 3.5),
                VelocityX = floats[rnd.Next(floats.Length)],
                VelocityY = floats[rnd.Next(floats.Length)],
                OnPitRoad = rnd.Next(10) == 0,
                TrackSurface = rnd.Next(-2, 5),
                IsOnTrack = rnd.Next(10) != 0,
                TowTime = rnd.Next(20) == 0 ? floats[rnd.Next(floats.Length)] : 0
            };
            rec.Add(s);
        }
        Assert.Null(rec.Map);
    }

    [Fact]
    public void Constructor_rejects_unknown_track()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new TrackMapRecorder(0, "", 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new TrackMapRecorder(1, "", 0, options: new TrackMapRecorderOptions { Bins = 10 }));
    }
}
