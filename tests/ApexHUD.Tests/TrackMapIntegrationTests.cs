using System.Globalization;
using System.IO;
using System.Text;
using ApexHUD.Core.Telemetry;
using ApexHUD.Core.Telemetry.Sdk;
using ApexHUD.Core.Telemetry.TrackMap;
using ApexHUD.Tests.Support;
using Xunit;

namespace ApexHUD.Tests;

/// <summary>
/// Track map through the production <see cref="SnapshotBuilder"/>: which source may learn, what the snapshot says
/// while there is no map, where cars are placed, and — end to end — that the builder hands the SDK channels to the
/// learner correctly (a slip angle and a constant pitch make a swapped, dropped or mis-signed channel visible as a
/// rotated or scaled outline, compared with the exact synthetic geometry).
/// </summary>
public sealed class TrackMapIntegrationTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ApexHUD.Tests", "map-int-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private TrackMapLearner NewLearner() => new(new TrackMapStore(_dir), saveInBackground: false);

    [Fact]
    public void Source_that_may_not_learn_says_so_and_still_places_every_car()
    {
        var r = new ManualRace(new ManualDriver(0), new ManualDriver(1), new ManualDriver(2, ClassId: 2),
            new ManualDriver(9, IsPaceCar: true));
        r.Builder.MapLearner = NewLearner();
        r.Options.LearnTrackMap = false;
        double[] x = { 3.40, 3.25, 3.10, 3.50 };
        TelemetrySnapshot? s = null;
        for (int k = 1; k <= 5; k++)
        {
            double t = 100 + k / 60.0;
            s = r.Step(t, i => (i == 9 ? x[3] : x[i]) + (t - 100) / 90) ?? s;
        }

        Assert.Null(s!.TrackMap);
        Assert.Contains("live iRacing", s.TrackMapStatus);
        var cars = s.TrackMapCars;
        Assert.Equal(new[] { 0, 1, 2 }, cars.Select(c => c.CarIdx).OrderBy(i => i).ToArray()); // pace car excluded
        foreach (var c in cars)
        {
            double expected = x[c.CarIdx] + 5 / 60.0 / 90;
            Assert.Equal(expected - Math.Floor(expected), c.LapDistPct, 5);
        }
        Assert.True(cars.Single(c => c.CarIdx == 0).IsPlayer);
        Assert.Single(cars, c => c.IsPlayer);
        Assert.True(cars.Single(c => c.CarIdx == 0).IsLeader);   // leads class 1
        Assert.False(cars.Single(c => c.CarIdx == 1).IsLeader);
        Assert.True(cars.Single(c => c.CarIdx == 2).IsLeader);   // alone in class 2
    }

    [Fact]
    public void Stored_map_is_shown_for_any_source()
    {
        var track = SyntheticTrack.Circle(5000 / (2 * Math.PI));
        var pts = Enumerable.Range(0, 1000).Select(k => track.PointAt(k / 1000.0)).ToArray();
        var quality = new TrackMapQuality { LapsUsed = 3, LapLengthMeters = track.Length };
        Assert.True(TrackMapData.TryCreate(1, "", 5000, pts, quality, DateTime.UtcNow, DateTime.UtcNow, out var map, out string err), err);
        Assert.True(new TrackMapStore(_dir).TrySave(map!, out err), err);

        var r = new ManualRace(new ManualDriver(0), new ManualDriver(1));
        r.Builder.MapLearner = NewLearner();
        var s = r.Step(100, i => 2.0 + i * 0.1);
        Assert.NotNull(s!.TrackMap);
        Assert.Equal(1000, s.TrackMap!.Bins);
        Assert.Equal("", s.TrackMapStatus);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Builder_feeds_the_player_channels_into_a_correct_outline(bool learn)
    {
        var track = SyntheticTrack.Ellipse(600, 300);
        const double speed = 45, slip = 5 * Math.PI / 180, pitch = 0.08;
        var builder = new SnapshotBuilder { MapLearner = NewLearner() };
        var opt = new BuildOptions { HeavyIntervalFrames = 1, LearnTrackMap = learn };
        var frame = new TelemetryFrame(Layout());
        string yaml = Yaml(track.Length);

        TelemetrySnapshot? last = null;
        int tick = 0;
        foreach (var smp in SyntheticDriver.Drive(track, 2.3, speed: speed, withVelocity: false))
        {
            // Nose turned `slip` clockwise of the direction of travel: the car moves to its left (VelocityY > 0).
            // Speed is 3-D on a constant slope: horizontal speed = Speed·cos(Pitch) = 45 m/s.
            Array.Clear(frame.Buffer);
            frame.Tick = ++tick;
            frame.Write("SessionTime", smp.SessionTime);
            frame.Write("SessionTick", tick);
            frame.Write("SessionNum", 0);
            frame.Write("SessionState", 4);
            frame.Write("PlayerCarIdx", 0);
            frame.Write("IsOnTrack", true);
            frame.Write("Lap", smp.Lap);
            frame.Write("LapDistPct", smp.LapDistPct);
            frame.Write("Speed", (float)(speed / Math.Cos(pitch)));
            frame.Write("YawNorth", (float)(smp.YawNorth + slip));
            frame.Write("VelocityX", (float)(speed / Math.Cos(pitch) * Math.Cos(slip)));
            frame.Write("VelocityY", (float)(speed / Math.Cos(pitch) * Math.Sin(slip)));
            frame.Write("Pitch", (float)pitch);
            frame.Write("PlayerTrackSurface", 3);
            frame.Write("CarIdxLapDistPct", smp.LapDistPct, 0);
            frame.Write("CarIdxLap", smp.Lap, 0);
            frame.Write("CarIdxTrackSurface", 3, 0);
            builder.UpdateSessionInfo(1, () => yaml);
            last = builder.Build(frame, opt) ?? last;
        }

        if (!learn)
        {
            Assert.Null(last!.TrackMap);
            Assert.False(Directory.Exists(_dir) && Directory.EnumerateFiles(_dir).Any(), "nothing may be stored");
            return;
        }
        var map = last!.TrackMap;
        Assert.True(map != null, $"no map: status '{last.TrackMapStatus}', last lap {builder.MapLearner!.Recorder?.LastResult}");
        var truth = Enumerable.Range(0, map!.Bins).Select(k => track.PointAt(k / (double)map.Bins)).ToList();
        var fit = Procrustes2D.Fit(map.Points, truth);
        Assert.True(fit.RmsMeters < 1.0, $"RMS {fit.RmsMeters:0.00} m");
        Assert.True(Math.Abs(fit.RotationDegrees) < 0.3, $"rotated by {fit.RotationDegrees:0.00}°"); // slip handled
        Assert.True(Math.Abs(fit.BestScale - 1) < 0.002, $"scale {fit.BestScale:0.0000}");              // pitch handled
        Assert.Single(Directory.EnumerateFiles(_dir, "42-*.json"));
        Assert.Equal("", last.TrackMapStatus);
    }

    private static VarLayout Layout()
    {
        var b = new VarLayout.Builder();
        b.Add("SessionTime", IrVarType.Double, 1);
        foreach (var n in new[] { "SessionTick", "SessionNum", "SessionState", "PlayerCarIdx", "Lap", "PlayerTrackSurface" })
            b.Add(n, IrVarType.Int, 1);
        foreach (var n in new[] { "IsOnTrack", "IsInGarage", "IsReplayPlaying", "OnPitRoad" })
            b.Add(n, IrVarType.Bool, 1);
        foreach (var n in new[] { "LapDistPct", "Speed", "YawNorth", "VelocityX", "VelocityY", "Pitch", "PlayerCarTowTime" })
            b.Add(n, IrVarType.Float, 1);
        b.Add("CarIdxLapDistPct", IrVarType.Float, 64);
        b.Add("CarIdxLap", IrVarType.Int, 64);
        b.Add("CarIdxTrackSurface", IrVarType.Int, 64);
        b.Add("CarIdxOnPitRoad", IrVarType.Bool, 64);
        return b.Build();
    }

    private static string Yaml(double trackMeters)
    {
        var inv = CultureInfo.InvariantCulture;
        var sb = new StringBuilder();
        sb.Append("---\nWeekendInfo:\n TrackDisplayName: Synthetic Ellipse\n TrackConfigName: Test\n");
        sb.Append(" TrackLength: ").Append((trackMeters / 1000).ToString("0.0000", inv)).Append(" km\n TrackID: 42\n");
        sb.Append(" SessionID: 1\n SubSessionID: 0\n Official: 0\n EventType: Test\n TeamRacing: 0\n");
        sb.Append("\nSessionInfo:\n Sessions:\n - SessionNum: 0\n   SessionLaps: unlimited\n   SessionTime: 3600.0000 sec\n   SessionType: Practice\n   ResultsPositions: \n");
        sb.Append("\nDriverInfo:\n DriverCarIdx: 0\n DriverCarFuelMaxLtr: 100.000\n DriverCarEstLapTime: 70.0000\n Drivers:\n");
        sb.Append(" - CarIdx: 0\n   UserName: Test Driver\n   UserID: 1\n   TeamID: 0\n   CarNumber: \"1\"\n   CarIsPaceCar: 0\n   CarIsAI: 0\n");
        sb.Append("   IsSpectator: 0\n   CarClassID: 1\n   CarClassShortName: C1\n   CarClassEstLapTime: 70.0000\n   IRating: 1500\n   LicString: A 3.00\n");
        sb.Append("...\n");
        return sb.ToString();
    }
}
