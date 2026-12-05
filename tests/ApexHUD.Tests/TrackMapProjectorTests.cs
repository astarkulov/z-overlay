using ApexHUD.Core.Telemetry.TrackMap;
using ApexHUD.Tests.Support;

namespace ApexHUD.Tests;

public class TrackMapProjectorTests
{
    private static TrackMapData EllipseMap(double eastSemiAxis, double northSemiAxis)
    {
        var track = SyntheticTrack.Ellipse(eastSemiAxis, northSemiAxis);
        var rec = new TrackMapRecorder(TrackMapAssert.TrackId, "", track.Length);
        SyntheticDriver.Feed(rec, SyntheticDriver.Drive(track, 2.1));
        return rec.Map!;
    }

    private static TrackMapData RotatedEllipseMap(double degrees)
    {
        double a = degrees * Math.PI / 180;
        var track = new SyntheticTrack(t =>
        {
            double x = 500 * Math.Sin(t), y = 150 * Math.Cos(t);
            return (x * Math.Cos(a) + y * Math.Sin(a), -x * Math.Sin(a) + y * Math.Cos(a));
        });
        var rec = new TrackMapRecorder(TrackMapAssert.TrackId, "", track.Length);
        SyntheticDriver.Feed(rec, SyntheticDriver.Drive(track, 2.1));
        return rec.Map!;
    }

    private static TrackMapPoint Mid(TrackMapPoint a, TrackMapPoint b) => new((a.X + b.X) / 2, (a.Y + b.Y) / 2);

    [Fact]
    public void Positions_wrap_at_start_finish_and_interpolate_between_bins()
    {
        var map = TrackMapAssert.CircleMap();
        var p = new TrackMapProjector();
        Assert.True(p.Update(map, 300, 200));
        Assert.True(p.IsReady);
        var o = p.Outline;
        Assert.Equal(map.Bins, o.Count);

        Assert.True(p.TryProject(0.0, out var at0));
        Assert.True(p.TryProject(1.0, out var at1));
        Assert.Equal(p.StartFinish, at0);
        Assert.True(TrackMapAssert.Distance(at0, at1) < 1e-9);

        // Half a bin before the line: between the last bin and bin 0 (not across the whole map)
        Assert.True(p.TryProject(0.9995, out var beforeLine));
        Assert.True(TrackMapAssert.Distance(beforeLine, Mid(o[^1], o[0])) < 1e-9);
        Assert.True(p.TryProject(0.0005, out var afterLine));
        Assert.True(TrackMapAssert.Distance(afterLine, Mid(o[0], o[1])) < 1e-9);
        // Slightly above 1 (iRacing reports 1.00001 at the line) wraps instead of extrapolating
        Assert.True(p.TryProject(1.25, out var wrapped));
        Assert.True(p.TryProject(0.25, out var quarter));
        Assert.True(TrackMapAssert.Distance(wrapped, quarter) < 1e-9);

        // Not in world / garbage: no position at all
        Assert.False(p.TryProject(-1, out _));
        Assert.False(p.TryProject(double.NaN, out _));
        Assert.False(p.TryProject(double.PositiveInfinity, out _));

        // S/F direction follows the direction of travel (clockwise circle starting at the north point: east)
        p.Update(map, 300, 300, northUp: true);
        Assert.True(p.StartFinishDirection.X > 0.99);
    }

    [Fact]
    public void Outline_fits_the_target_with_uniform_scale()
    {
        var map = EllipseMap(600, 250);
        var p = new TrackMapProjector();
        p.Update(map, 400, 250, rotationDegrees: 0, northUp: true, padding: 10);
        var o = p.Outline;
        double minX = o.Min(q => q.X), maxX = o.Max(q => q.X), minY = o.Min(q => q.Y), maxY = o.Max(q => q.Y);
        Assert.True(minX >= 10 - 1e-6 && maxX <= 390 + 1e-6 && minY >= 10 - 1e-6 && maxY <= 240 + 1e-6);
        // As large as possible: fills the available width or height exactly
        Assert.True(Math.Abs(maxX - minX - 380) < 1e-6 || Math.Abs(maxY - minY - 230) < 1e-6);
        // Uniform scale: every screen distance is the world distance × Scale
        for (int k = 0; k < map.Bins; k += 97)
        {
            int j = (k * 7 + 300) % map.Bins;
            double world = TrackMapAssert.Distance(map.Points[k], map.Points[j]);
            double screen = TrackMapAssert.Distance(o[k], o[j]);
            Assert.True(Math.Abs(screen - world * p.Scale) < 1e-6);
        }
    }

    [Fact]
    public void North_up_and_quarter_turns_are_clockwise_and_never_mirror()
    {
        var map = EllipseMap(200, 500); // long north-south
        var p = new TrackMapProjector();
        int north = Enumerable.Range(0, map.Bins).MaxBy(k => map.Points[k].Y);
        int east = Enumerable.Range(0, map.Bins).MaxBy(k => map.Points[k].X);

        p.Update(map, 300, 300, 0, northUp: true);
        Assert.Equal(north, Enumerable.Range(0, map.Bins).MinBy(k => p.Outline[k].Y)); // north on top
        Assert.Equal(east, Enumerable.Range(0, map.Bins).MaxBy(k => p.Outline[k].X));  // east on the right

        p.Update(map, 300, 300, 90, northUp: true);
        Assert.Equal(north, Enumerable.Range(0, map.Bins).MaxBy(k => p.Outline[k].X)); // north to the right
        Assert.Equal(east, Enumerable.Range(0, map.Bins).MaxBy(k => p.Outline[k].Y));  // east at the bottom

        p.Update(map, 300, 300, 180, northUp: true);
        Assert.Equal(north, Enumerable.Range(0, map.Bins).MaxBy(k => p.Outline[k].Y));
        p.Update(map, 300, 300, 270, northUp: true);
        Assert.Equal(north, Enumerable.Range(0, map.Bins).MinBy(k => p.Outline[k].X));

        // Every orientation keeps the travel direction's handedness (clockwise circuit stays clockwise on screen)
        foreach (int rot in new[] { 0, 90, 180, 270 })
        foreach (bool northUp in new[] { true, false })
        {
            p.Update(map, 320, 240, rot, northUp);
            double area = 0;
            var o = p.Outline;
            for (int k = 0; k < o.Count; k++)
            {
                var a = o[k];
                var b = o[(k + 1) % o.Count];
                area += a.X * b.Y - b.X * a.Y;
            }
            Assert.True(area > 0, $"rot {rot} northUp {northUp}: orientation flipped (mirrored)"); // Y down: clockwise = positive
        }
    }

    [Fact]
    public void Best_fit_aligns_the_long_axis_with_the_long_side()
    {
        var map = RotatedEllipseMap(30); // 1000 m × 300 m, long axis 30° off east-west
        var p = new TrackMapProjector();

        p.Update(map, 400, 200);
        var o = p.Outline;
        double w = o.Max(q => q.X) - o.Min(q => q.X), h = o.Max(q => q.Y) - o.Min(q => q.Y);
        Assert.InRange(w / h, 3.0, 3.6); // long axis horizontal (north-up would give ~1.5)
        double bestFitScale = p.Scale;

        p.Update(map, 200, 400);
        o = p.Outline;
        w = o.Max(q => q.X) - o.Min(q => q.X);
        h = o.Max(q => q.Y) - o.Min(q => q.Y);
        Assert.InRange(h / w, 3.0, 3.6); // portrait target: long axis vertical

        // North-up keeps the 30° tilt: bounding box 879 × 563 m instead of 1000 × 300 m -> ~15 % smaller here
        p.Update(map, 400, 200, northUp: true);
        Assert.True(bestFitScale > p.Scale * 1.1, "best fit should use the space better than north-up here");
    }

    [Fact]
    public void Outline_is_cached_until_an_input_changes()
    {
        var map = TrackMapAssert.CircleMap();
        var p = new TrackMapProjector();
        Assert.True(p.Update(map, 300, 200, 90, false, 8));
        var outline = p.Outline;
        Assert.False(p.Update(map, 300, 200, 90, false, 8));
        Assert.False(p.Update(map, 300, 200, 450, false, 8)); // 450 == 90
        Assert.Same(outline, p.Outline);
        Assert.True(p.Update(map, 301, 200, 90, false, 8));
        Assert.True(p.Update(map, 301, 200, 180, false, 8));
        Assert.True(p.Update(map, 301, 200, 180, true, 8));
        Assert.True(p.Update(map, 301, 200, 180, true, 9));

        Assert.True(p.Update(null, 301, 200, 180, true, 9));
        Assert.False(p.IsReady);
        Assert.Empty(p.Outline);
        Assert.False(p.TryProject(0.5, out _));

        Assert.True(p.Update(map, 10, 10, 0, false, 8)); // smaller than the padding: nothing to draw
        Assert.False(p.IsReady);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(90, 90)]
    [InlineData(450, 90)]
    [InlineData(-90, 270)]
    [InlineData(44, 0)]
    [InlineData(46, 90)]
    [InlineData(359, 0)]
    [InlineData(181, 180)]
    public void Rotation_snaps_to_quarter_turns(int input, int expected)
        => Assert.Equal(expected, TrackMapProjector.NormalizeRotation(input));
}
