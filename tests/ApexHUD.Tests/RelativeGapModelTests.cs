using ApexHUD.Core.Telemetry.Engines;
using ApexHUD.Core.Telemetry.Simulation;

namespace ApexHUD.Tests;

/// <summary>
/// The relative interval model with hand-made inputs. Expected values are closed-form: travel times of analytic
/// paths (bisection roots of the path equation) and differences of analytic class profiles — never values taken
/// from the model itself.
/// </summary>
public class RelativeGapModelTests
{
    private const double Hz = 60.0;

    /// <summary>Feeds analytic paths (absolute progress in laps over time) at 60 Hz; <paramref name="surface"/> per car and time.</summary>
    private static void Drive(RaceTimingTracker t, double from, double to, Func<double, double>[] paths, Func<int, double, int>? surface = null)
    {
        var lap = new int[64];
        var pct = new float[64];
        var surf = new int[64];
        Array.Fill(lap, -1);
        Array.Fill(pct, -1f);
        Array.Fill(surf, -1);
        for (long k = (long)Math.Round(from * Hz); k <= (long)Math.Round(to * Hz); k++)
        {
            double time = k / Hz;
            for (int i = 0; i < paths.Length; i++)
            {
                double x = paths[i](time);
                int l = (int)Math.Floor(x);
                lap[i] = l;
                pct[i] = (float)(x - l);
                surf[i] = surface?.Invoke(i, time) ?? 3;
            }
            t.Update(time, lap, pct, surf);
        }
    }

    /// <summary>Time at which an increasing path reaches <paramref name="x"/> (bisection).</summary>
    private static double When(Func<double, double> path, double x, double lo, double hi)
    {
        for (int i = 0; i < 200; i++)
        {
            double mid = 0.5 * (lo + hi);
            if (path(mid) < x) lo = mid; else hi = mid;
        }
        return 0.5 * (lo + hi);
    }

    private static float Pct(double x) => (float)(x - Math.Floor(x));

    // Two classes with deliberately different reference profiles (simulator profile shape, closed form)
    private const float LapA = 100f, ShapeA = 0.40f; // fast on the straights
    private const float LapB = 120f, ShapeB = 0.10f; // nearly constant speed
    private const int ClassA = 1, ClassB = 2;

    private static double EstA(double p) => RaceSimulator.H(p, ShapeA) * LapA;
    private static double EstB(double p) => RaceSimulator.H(p, ShapeB) * LapB;

    /// <summary>Profiles learned the way the builder does it: EstTime reported by cars of each class around the lap.</summary>
    private static RelativeGapModel ModelWithProfiles(RaceTimingTracker t)
    {
        var m = new RelativeGapModel(t);
        for (int i = 0; i < 3000; i++)
        {
            float p = i / 3000f;
            m.Learn(ClassA, LapA, p, (float)EstA(p));
            m.Learn(ClassB, LapB, p, (float)EstB(p));
        }
        return m;
    }

    [Fact]
    public void Own_previous_lap_gives_the_trailing_cars_stretch_time()
    {
        // The trailing car's speed varies by about ±10 % around the lap; the leader is 0.05 lap ahead now
        Func<double, double> trail = s => 0.20 + s / 90.0 + 0.004 * Math.Sin(2 * Math.PI * s / 23.0);
        double now = 150;
        double x = trail(now);
        Func<double, double> lead = s => x + 0.05 + (s - now) / 88.0;
        var t = new RaceTimingTracker();
        Drive(t, 0, now, new[] { trail, lead });
        var m = new RelativeGapModel(t);

        var g = m.Predict(new GapCar(0, ClassB, LapB, Pct(x), false), new GapCar(1, ClassB, LapB, Pct(x + 0.05), false), 0.05);

        // Expected: how long the trailing car took from x − 1 to x − 1 + 0.05 one lap ago
        double expected = When(trail, x - 1 + 0.05, 0, now) - When(trail, x - 1, 0, now);
        Assert.Equal(RelativeGapSource.OwnLap, g.Source);
        Assert.False(g.Rough);
        Assert.InRange(g.Seconds, expected - 0.01, expected + 0.01);
    }

    [Fact]
    public void Cars_of_different_classes_side_by_side_have_no_gap()
    {
        var t = new RaceTimingTracker();
        var m = ModelWithProfiles(t);
        const float p = 0.30f;

        var g = m.Predict(new GapCar(0, ClassB, LapB, p, false), new GapCar(1, ClassA, LapA, p, false), 0);
        Assert.Equal(RelativeGapSource.ClassReference, g.Source);
        Assert.InRange(g.Seconds, 0f, 0.01f);

        // What v1.3 showed: the other car's EstTime converted into the focus class time base by the lap-time ratio
        double v13 = EstA(p) * (LapB / LapA) - EstB(p);
        Assert.True(Math.Abs(v13) > 3.0, $"precondition: the old conversion is seconds off here ({v13:0.00} s)");
    }

    [Theory]
    [InlineData(ClassB, 0.30, 0.34)]
    [InlineData(ClassA, 0.30, 0.34)]
    [InlineData(ClassA, 0.62, 0.71)]
    [InlineData(ClassB, 0.98, 0.03)] // across the line
    [InlineData(ClassA, 0.995, 0.002)]
    public void Class_reference_is_the_trailing_classs_own_profile_between_the_two_points(int trailerClass, double from, double to)
    {
        var t = new RaceTimingTracker();
        var m = ModelWithProfiles(t);
        int leaderClass = trailerClass == ClassA ? ClassB : ClassA; // the leading car's class must not matter
        double d = to >= from ? to - from : to + 1 - from;
        var g = m.Predict(new GapCar(0, trailerClass, trailerClass == ClassA ? LapA : LapB, (float)from, false),
            new GapCar(1, leaderClass, leaderClass == ClassA ? LapA : LapB, (float)to, false), d);

        Func<double, double> est = trailerClass == ClassA ? EstA : EstB;
        double lap = trailerClass == ClassA ? LapA : LapB;
        double expected = to >= from ? est(to) - est(from) : lap - est(from) + est(to);
        Assert.Equal(RelativeGapSource.ClassReference, g.Source);
        Assert.InRange(g.Seconds, expected - 0.01, expected + 0.01);
    }

    [Fact]
    public void Class_reference_bridges_a_few_missing_points_but_not_a_long_hole()
    {
        var t = new RaceTimingTracker();
        var m = new RelativeGapModel(t);
        for (int i = 0; i < 1000; i++)
        {
            if (i is >= 500 and < 505) continue; // 5 bins never seen: bridged
            if (i is >= 700 and < 760) continue; // 60 bins never seen: unknown
            float p = (i + 0.5f) / 1000f;
            m.Learn(ClassA, LapA, p, (float)EstA(p));
        }
        var short1 = m.Predict(new GapCar(0, ClassA, LapA, 0.49f, false), new GapCar(1, ClassA, LapA, 0.503f, false), 0.013);
        Assert.Equal(RelativeGapSource.ClassReference, short1.Source);
        double expected = EstA(0.503) - EstA(0.49);
        Assert.InRange(short1.Seconds, expected - 0.02, expected + 0.02);

        var hole = m.Predict(new GapCar(0, ClassA, LapA, 0.69f, false), new GapCar(1, ClassA, LapA, 0.73f, false), 0.04);
        Assert.Equal(RelativeGapSource.Distance, hole.Source);
        Assert.True(hole.Rough);
        Assert.Equal(0.04f * LapA, hole.Seconds, 3);
    }

    [Fact]
    public void Before_its_class_reached_the_point_the_leading_classs_profile_is_scaled_and_rough()
    {
        // Race start: class B has only been up to 0.40 lap so far; the class A car ahead is at 0.45
        var m = new RelativeGapModel(new RaceTimingTracker());
        for (int i = 0; i < 1000; i++)
        {
            float p = (i + 0.5f) / 1000f;
            m.Learn(ClassA, LapA, p, (float)EstA(p));
            if (p < 0.40f) m.Learn(ClassB, LapB, p, (float)EstB(p));
        }
        var g = m.Predict(new GapCar(0, ClassB, LapB, 0.38f, false), new GapCar(1, ClassA, LapA, 0.45f, false), 0.07);
        double expected = (EstA(0.45) - EstA(0.38)) * LapB / LapA;
        Assert.Equal(RelativeGapSource.ScaledClassReference, g.Source);
        Assert.True(g.Rough);
        Assert.InRange(g.Seconds, expected - 0.01, expected + 0.01);
    }

    [Fact]
    public void Zero_missing_or_inconsistent_esttime_is_never_learned()
    {
        var m = new RelativeGapModel(new RaceTimingTracker());
        m.Learn(ClassA, LapA, 0.5f, 0f);            // reset car: EstTime 0
        m.Learn(ClassA, LapA, 0.5f, float.NaN);
        m.Learn(ClassA, LapA, 0.5f, -3f);
        m.Learn(ClassA, LapA, 0.5f, 5f);            // 45 s away from where 0.5 lap should be
        m.Learn(ClassA, 0f, 0.5f, 50f);             // class lap unknown
        m.Learn(ClassA, LapA, -1f, 50f);            // not in world
        Assert.Equal(0, m.ProfilePoints(ClassA));

        var g = m.Predict(new GapCar(0, ClassA, LapA, 0.5f, false), new GapCar(1, ClassA, LapA, 0.52f, false), 0.02);
        Assert.Equal(RelativeGapSource.Distance, g.Source);
        Assert.True(g.Rough);
        Assert.Equal(2.0f, g.Seconds, 3);
    }

    [Fact]
    public void A_new_reference_lap_time_starts_the_class_profile_again()
    {
        var m = new RelativeGapModel(new RaceTimingTracker());
        for (int i = 0; i < 1000; i++) m.Learn(ClassA, LapA, (i + 0.5f) / 1000f, (float)EstA((i + 0.5) / 1000.0));
        Assert.Equal(1000, m.ProfilePoints(ClassA));
        m.Learn(ClassA, 90f, 0.5f, 45f); // another track or car: its reference lap differs
        Assert.Equal(1, m.ProfilePoints(ClassA));
    }

    [Fact]
    public void Same_class_leader_pass_is_used_before_the_trailer_has_a_lap()
    {
        // 40 s into the session: neither car has a previous lap. Constant speeds, closed form.
        Func<double, double> trail = s => 0.10 + s / 95.0;
        Func<double, double> lead = s => 0.13 + s / 93.0;
        var t = new RaceTimingTracker();
        Drive(t, 0, 40, new[] { trail, lead });
        var m = new RelativeGapModel(t);
        double xt = trail(40), xl = lead(40);

        var g = m.Predict(new GapCar(0, ClassA, LapA, Pct(xt), false), new GapCar(1, ClassA, LapA, Pct(xl), false), xl - xt);
        // The leader was at xt at time (xt − 0.13) × 93
        double expected = 40 - (xt - 0.13) * 93.0;
        Assert.Equal(RelativeGapSource.SameClassPass, g.Source);
        Assert.InRange(g.Seconds, expected - 0.01, expected + 0.01);

        // Different classes: the leader's pass says nothing about the trailer's speed
        var other = m.Predict(new GapCar(0, ClassA, LapA, Pct(xt), false), new GapCar(1, ClassB, LapB, Pct(xl), false), xl - xt);
        Assert.NotEqual(RelativeGapSource.SameClassPass, other.Source);
    }

    [Fact]
    public void A_stopped_trailing_car_is_rough_and_a_stopped_leader_is_not_its_pass()
    {
        // Trailer drives 1.5 laps then stands still for 6 s; the leader (same class) stops for 6 s too, later
        Func<double, double> trail = s => s < 140 ? 0.10 + s / 95.0 : 0.10 + 140 / 95.0;
        Func<double, double> lead = s => s < 143 ? 0.30 + s / 95.0 : 0.30 + 143 / 95.0;
        var t = new RaceTimingTracker();
        Drive(t, 0, 146, new[] { trail, lead });
        var m = new RelativeGapModel(t);
        double xt = trail(146), xl = lead(146);

        var g = m.Predict(new GapCar(0, ClassA, LapA, Pct(xt), false), new GapCar(1, ClassA, LapA, Pct(xl), false), xl - xt);
        Assert.Equal(RelativeGapSource.OwnLap, g.Source); // its previous lap is still the best data for when it drives on
        Assert.True(g.Rough);                              // ... but it is not driving now
        Assert.InRange(g.Seconds, (xl - xt) * 95.0 - 0.01, (xl - xt) * 95.0 + 0.01);

        // A leader standing still: its "pass" would include the stop, so it is never used
        Assert.False(t.TryCleanPassSeconds(1, xl - 0.02, xl, out _));
    }

    [Fact]
    public void Much_slower_than_last_lap_is_rough()
    {
        // Same path as last lap until 140 s, then at a third of the speed (damage, limping back)
        Func<double, double> trail = s => s < 140 ? 0.10 + s / 95.0 : 0.10 + 140 / 95.0 + (s - 140) / 285.0;
        var t = new RaceTimingTracker();
        Drive(t, 0, 150, new[] { trail });
        var m = new RelativeGapModel(t);
        double xt = trail(150);
        var g = m.Predict(new GapCar(0, ClassA, LapA, Pct(xt), false), new GapCar(1, ClassA, LapA, Pct(xt + 0.02), false), 0.02);
        Assert.Equal(RelativeGapSource.OwnLap, g.Source);
        Assert.True(g.Rough);

        // At its usual speed the same prediction is not rough
        var t2 = new RaceTimingTracker();
        Func<double, double> steady = s => 0.10 + s / 95.0;
        Drive(t2, 0, 150, new[] { steady });
        var m2 = new RelativeGapModel(t2);
        double xs = steady(150);
        Assert.False(m2.Predict(new GapCar(0, ClassA, LapA, Pct(xs), false), new GapCar(1, ClassA, LapA, Pct(xs + 0.02), false), 0.02).Rough);
    }

    [Fact]
    public void A_previous_lap_through_pit_road_or_off_track_is_not_used()
    {
        Func<double, double> trail = s => 0.10 + s / 95.0;
        double now = 150, x = trail(now);
        // One lap ago the car was off the racing surface between x − 1 + 0.01 and x − 1 + 0.02
        double offFrom = When(trail, x - 1 + 0.01, 0, now), offTo = When(trail, x - 1 + 0.02, 0, now);
        var t = new RaceTimingTracker();
        Drive(t, 0, now, new[] { trail }, (i, s) => s >= offFrom && s <= offTo ? 2 : 3);
        var m = ModelWithProfiles(t);

        var through = m.Predict(new GapCar(0, ClassA, LapA, Pct(x), false), new GapCar(1, ClassB, LapB, Pct(x + 0.03), false), 0.03);
        Assert.Equal(RelativeGapSource.ClassReference, through.Source);

        var before = m.Predict(new GapCar(0, ClassA, LapA, Pct(x), false), new GapCar(1, ClassB, LapB, Pct(x + 0.005), false), 0.005);
        Assert.Equal(RelativeGapSource.OwnLap, before.Source); // the stretch before the excursion was clean
    }

    [Fact]
    public void Trailing_car_on_pit_road_is_rough()
    {
        var m = ModelWithProfiles(new RaceTimingTracker());
        var g = m.Predict(new GapCar(0, ClassA, LapA, 0.30f, true), new GapCar(1, ClassA, LapA, 0.31f, false), 0.01);
        Assert.True(g.Rough);
    }

    [Fact]
    public void After_a_tow_the_old_lap_is_not_used()
    {
        // Towed 0.2 lap forward at 100 s: the path before belongs to another segment
        Func<double, double> trail = s => s < 100 ? 0.10 + s / 95.0 : 0.30 + s / 95.0;
        var t = new RaceTimingTracker();
        Drive(t, 0, 160, new[] { trail });
        var m = new RelativeGapModel(t);
        double x = trail(160);
        var g = m.Predict(new GapCar(0, ClassA, LapA, Pct(x), false), new GapCar(1, ClassB, LapB, Pct(x + 0.02), false), 0.02);
        Assert.NotEqual(RelativeGapSource.OwnLap, g.Source);
    }
}
