using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ApexHUD.Controls;
using ApexHUD.Core.Telemetry.TrackMap;

namespace ApexHUD.Tests;

/// <summary>Renders <see cref="TrackMapCanvas"/> off-screen (RenderTargetBitmap on an STA thread) and inspects pixels.</summary>
public class TrackMapCanvasTests
{
    private const int W = 320, H = 220;

    private readonly record struct Px(byte R, byte G, byte B, byte A);

    private sealed class Frame(byte[] bgra)
    {
        public Px this[int x, int y]
        {
            get
            {
                int i = (y * W + x) * 4;
                return new Px(bgra[i + 2], bgra[i + 1], bgra[i], bgra[i + 3]);
            }
        }

        public Px At(TrackMapPoint p) => this[(int)Math.Floor(p.X), (int)Math.Floor(p.Y)];

        public IEnumerable<(int X, int Y, Px P)> Around(TrackMapPoint c, int radius)
        {
            for (int y = Math.Max(0, (int)c.Y - radius); y <= Math.Min(H - 1, (int)c.Y + radius); y++)
                for (int x = Math.Max(0, (int)c.X - radius); x <= Math.Min(W - 1, (int)c.X + radius); x++)
                    yield return (x, y, this[x, y]);
        }

        public IEnumerable<(int X, int Y, Px P)> All()
        {
            for (int y = 0; y < H; y++)
                for (int x = 0; x < W; x++)
                    yield return (x, y, this[x, y]);
        }
    }

    private static void OnSta(Action action)
    {
        Exception? error = null;
        var t = new Thread(() =>
        {
            try { action(); }
            catch (Exception ex) { error = ex; }
            finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();
        if (error != null) ExceptionDispatchInfo.Capture(error).Throw();
    }

    private static Frame Render(TrackMapCanvas c)
    {
        c.Width = W;
        c.Height = H;
        c.Measure(new Size(W, H));
        c.Arrange(new Rect(0, 0, W, H));
        c.UpdateLayout();
        var bmp = new RenderTargetBitmap(W, H, 96, 96, PixelFormats.Pbgra32);
        bmp.Render(c);
        var px = new byte[W * H * 4];
        bmp.CopyPixels(px, W * 4, 0);
        return new Frame(px);
    }

    private static bool IsGold(Px p) => p.A > 200 && p.R > 200 && p.G is > 150 and < 215 && p.B < 80;

    [Fact]
    public void Without_a_map_only_the_state_text_is_drawn_never_a_placeholder_shape()
    {
        OnSta(() =>
        {
            var c = new TrackMapCanvas();
            var cars = new[] { new TrackMapCar { CarIdx = 3, LapDistPct = 0.3f, IsPlayer = true, ClassColorHex = "#FF0000" } };
            c.Update(null, cars, TrackMapLearner.LearningText);
            var f = Render(c);

            var drawn = f.All().Where(q => q.P.A > 0).ToList();
            Assert.True(drawn.Count > 100, "the state text should be visible");
            // Only a one-line text band around the vertical centre...
            Assert.InRange(drawn.Min(q => q.Y), H / 2 - 16, H / 2);
            Assert.InRange(drawn.Max(q => q.Y), H / 2, H / 2 + 16);
            // ...in the muted text colour (grey): no car dot, no ring, no outline
            Assert.All(drawn, q => Assert.True(Math.Abs(q.P.R - q.P.G) < 24 && Math.Abs(q.P.G - q.P.B) < 24, $"coloured pixel at {q.X},{q.Y}"));
            Assert.False(c.Projector.IsReady);

            // No text either: nothing at all
            c.Update(null, cars, "");
            Assert.All(Render(c).All(), q => Assert.Equal(0, q.P.A));
        });
    }

    [Fact]
    public void With_a_map_the_outline_start_finish_and_cars_are_drawn()
    {
        OnSta(() =>
        {
            var map = TrackMapAssert.CircleMap(); // clockwise circle, S/F at the north point
            var c = new TrackMapCanvas { NorthUp = true };
            var cars = new[]
            {
                new TrackMapCar { CarIdx = 1, LapDistPct = 0.25f, ClassColorHex = "#00FF00" },                          // filled dot
                new TrackMapCar { CarIdx = 2, LapDistPct = 0.75f, ClassColorHex = "#00FF00", IsOnPitRoad = true },     // hollow
                new TrackMapCar { CarIdx = 4, LapDistPct = 0.40f, ClassColorHex = "#00FF00", LapRelation = -1 },       // lapped: dimmed
                new TrackMapCar { CarIdx = 5, LapDistPct = 0.62f, ClassColorHex = "not a colour", IsLeader = true },   // fallback colour
                new TrackMapCar { CarIdx = 0, LapDistPct = 0.50f, ClassColorHex = "#0000FF", IsPlayer = true },
                new TrackMapCar { CarIdx = 6, LapDistPct = float.NaN, ClassColorHex = "#FF0000" },                       // no position: not drawn
            };
            c.Update(map, cars, "must not be drawn while a map is shown");
            var f = Render(c);
            var p = c.Projector;
            Assert.True(p.IsReady);

            // The middle of the circle stays empty: no fill and no state text
            Assert.All(f.Around(new TrackMapPoint(W / 2.0, H / 2.0), 30), q => Assert.Equal(0, q.P.A));

            // Road colour on the outline away from the cars
            Assert.True(p.TryProject(0.1, out var road));
            var r = f.At(road);
            Assert.True(r.A == 255 && r.R is > 170 and < 215 && Math.Abs(r.R - r.B) < 20, $"road pixel {r}");

            // White start/finish tick across the road at the north point
            var tick = f.At(new TrackMapPoint(p.StartFinish.X, p.StartFinish.Y - 5));
            Assert.True(tick.R > 240 && tick.G > 240 && tick.B > 240, $"S/F pixel {tick}");

            // Class colour fills a normal car...
            Assert.True(p.TryProject(0.25, out var car));
            var cp = f.At(car);
            Assert.True(cp.G > 230 && cp.R < 40 && cp.B < 40, $"car pixel {cp}");
            // ...a pit-road car is hollow (the road shows through its centre)...
            Assert.True(p.TryProject(0.75, out var pit));
            var pp = f.At(pit);
            Assert.True(pp.G - pp.R < 30, $"pit car centre {pp}");
            Assert.Contains(f.Around(pit, 6), q => q.P.G > 200 && q.P.R < 60);
            // ...and a lapped car is dimmed
            Assert.True(p.TryProject(0.40, out var lapped));
            var lp = f.At(lapped);
            Assert.True(lp.G > lp.R + 20 && lp.R > 60, $"lapped car centre {lp}");

            // Player on top with the gold ring; the leader gets a white ring
            Assert.True(p.TryProject(0.50, out var me));
            var mp = f.At(me);
            Assert.True(mp.B > 200 && mp.R < 40, $"player dot {mp}");
            Assert.Contains(f.Around(me, 12), q => IsGold(q.P));
            Assert.True(p.TryProject(0.62, out var leader));
            Assert.Contains(f.Around(leader, 10), q => q.P.R > 235 && q.P.G > 235 && q.P.B > 235);

            // Nothing red anywhere: the car without a valid lap fraction is not drawn
            Assert.DoesNotContain(f.All(), q => q.P.R > 200 && q.P.G < 60 && q.P.B < 60);
            // Gold appears only around the player
            Assert.All(f.All().Where(q => IsGold(q.P)), q => Assert.True(Math.Abs(q.X - me.X) < 14 && Math.Abs(q.Y - me.Y) < 14));
        });
    }

    [Fact]
    public void Removing_the_map_goes_back_to_the_state_text()
    {
        OnSta(() =>
        {
            var c = new TrackMapCanvas();
            c.Update(TrackMapAssert.CircleMap(), null, "");
            Assert.Contains(Render(c).All(), q => q.P.A > 0);
            Assert.True(c.Projector.IsReady);

            c.Update(null, null, "Waiting for track info…");
            var f = Render(c);
            Assert.False(c.Projector.IsReady);
            var drawn = f.All().Where(q => q.P.A > 0).ToList();
            Assert.NotEmpty(drawn);
            Assert.InRange(drawn.Min(q => q.Y), H / 2 - 16, H / 2);
        });
    }
}
