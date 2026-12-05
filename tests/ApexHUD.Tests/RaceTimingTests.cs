using ApexHUD.Core.Telemetry;
using ApexHUD.Core.Telemetry.Engines;
using ApexHUD.Core.Telemetry.Simulation;
using ApexHUD.Tests.Support;
using Xunit.Abstractions;

namespace ApexHUD.Tests;

/// <summary>
/// Race timing (Standings gaps). Expected values never come from the production algorithm: they are closed-form
/// results for analytic paths, a bisection root of the path equation, or a brute-force search over the
/// simulator's internal (true) positions.
/// </summary>
public class RaceTimingTests
{
    private const double Hz = 60.0;
    private readonly ITestOutputHelper _out;

    public RaceTimingTests(ITestOutputHelper output) => _out = output;

    /// <summary>Feeds analytic paths (absolute progress in laps as a function of time) at 60 Hz.</summary>
    private static void Drive(RaceTimingTracker t, double from, double to, Func<double, double>[] paths,
        Func<int, double, int>? publishLap = null, Action<double>? afterFrame = null)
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
                lap[i] = publishLap?.Invoke(i, time) ?? l;
                pct[i] = (float)(x - l);
                surf[i] = 3;
            }
            t.Update(time, lap, pct, surf);
            afterFrame?.Invoke(time);
        }
    }

    [Fact]
    public void Equal_speeds_give_the_exact_time_offset()
    {
        var t = new RaceTimingTracker();
        Func<double, double> a = s => 0.30 + s / 90.0;
        Func<double, double> b = s => 0.30 + (s - 5.0) / 90.0; // the same path, 5 s later
        Drive(t, 0, 60, new[] { a, b });
        Assert.True(t.TryTimeBehind(0, 1, out double gap));
        Assert.Equal(5.0, gap, 3);
        Assert.False(t.TryTimeBehind(1, 0, out _)); // B is not ahead of A
    }

    [Fact]
    public void Different_constant_speeds_match_the_closed_form()
    {
        var t = new RaceTimingTracker();
        Func<double, double> a = s => 0.50 + s / 88.0;
        Func<double, double> b = s => 0.45 + s / 91.0;
        Drive(t, 0, 40, new[] { a, b });
        // A was at x when (x - 0.50) * 88 seconds had passed
        double xb = b(40);
        double expected = 40 - (xb - 0.50) * 88.0;
        Assert.True(t.TryTimeBehind(0, 1, out double gap));
        Assert.Equal(expected, gap, 3);
    }

    [Fact]
    public void Varying_speed_matches_a_bisection_root_of_the_path()
    {
        // Speeds vary by about ±10 %; both paths are strictly increasing.
        Func<double, double> a = s => 0.20 + s / 90.0 + 0.004 * Math.Sin(2 * Math.PI * s / 23.0);
        Func<double, double> b = s => 0.15 + s / 89.0 + 0.003 * Math.Sin(2 * Math.PI * s / 31.0 + 1.0);
        var t = new RaceTimingTracker();
        double maxErr = 0;
        int checks = 0;
        Drive(t, 0, 200, new[] { a, b }, afterFrame: now =>
        {
            if (now < 20 || Math.Round(now * Hz) % 30 != 0) return;
            double xb = b(now);
            if (xb >= a(now)) return;
            double lo = 0, hi = now; // A(lo) < xb <= A(hi): bisection on the analytic path
            for (int i = 0; i < 80; i++) { double mid = (lo + hi) / 2; if (a(mid) < xb) lo = mid; else hi = mid; }
            double expected = now - hi;
            Assert.True(t.TryTimeBehind(0, 1, out double gap), $"no gap at t={now}");
            maxErr = Math.Max(maxErr, Math.Abs(gap - expected));
            checks++;
        });
        _out.WriteLine($"checks={checks} max |error| = {maxErr * 1000:0.000} ms");
        Assert.True(checks > 300);
        // Bound: linear interpolation over 1/1000 lap with |t''(x)| <= 297 s/lap^2 gives 3.7e-5 s; plus float pct.
        Assert.True(maxErr < 2e-4, $"max error {maxErr} s");
    }

    [Theory]
    [InlineData(-1)] // CarIdxLap changes one tick after LapDistPct wraps (seen in iRacing)
    [InlineData(1)]  // ... or one tick before
    public void Lap_counter_one_tick_off_at_the_line_is_bridged(int lagTicks)
    {
        var t = new RaceTimingTracker();
        Func<double, double> a = s => 0.30 + s / 90.0;
        Func<double, double> b = s => 0.30 + (s - 5.0) / 90.0;
        var paths = new[] { a, b };
        Drive(t, 0, 400, paths, publishLap: (i, s) => (int)Math.Floor(paths[i](s + lagTicks / Hz)));
        Assert.Equal(0, t.Discontinuities);
        Assert.True(t.TryTimeBehind(0, 1, out double gap));
        Assert.Equal(5.0, gap, 3);
        Assert.True(t.TryProgress(0, out double prog, out _));
        Assert.Equal(a(400), prog, 5);
    }

    [Fact]
    public void Lap_counter_that_stays_wrong_resyncs_to_the_shared_count()
    {
        // The counter lags a whole second after every line crossing (60 ticks): not a one-tick glitch.
        var t = new RaceTimingTracker();
        Func<double, double> a = s => 0.30 + s / 90.0;
        Func<double, double> b = s => 0.30 + (s - 5.0) / 90.0;
        var paths = new[] { a, b };
        Drive(t, 0, 80, paths, publishLap: (i, s) => (int)Math.Floor(paths[i](s - 1.0)));
        Assert.True(t.Discontinuities >= 1);
        // Clean driving afterwards: progress follows the published count again, gaps come back
        Drive(t, 80, 200, paths);
        Assert.True(t.TryProgress(0, out double prog, out _));
        Assert.Equal(a(200), prog, 5);
        Assert.True(t.TryTimeBehind(0, 1, out double gap));
        Assert.Equal(5.0, gap, 3);
    }

    [Fact]
    public void Jump_backwards_forgets_the_records_ahead_of_the_new_position()
    {
        var t = new RaceTimingTracker();
        // Drives 0.30 -> 0.80, is towed back to 0.50 at t = 45 s, stands for 10 s, drives on
        Func<double, double> a = s => s < 45 ? 0.30 + s / 90.0 : s < 55 ? 0.50 : 0.50 + (s - 55) / 90.0;
        Drive(t, 0, 50, new[] { a });
        Assert.Equal(1, t.Discontinuities);
        Assert.False(t.TryTimeAt(0, 0.70, out _));             // that pass ended in a tow: no longer a valid record
        Assert.True(t.TryTimeAt(0, 0.40, out double before));  // history before the new position stays
        Assert.Equal((0.40 - 0.30) * 90.0, before, 3);
        Drive(t, 50.0 + 1 / Hz, 80, new[] { a });
        Assert.True(t.TryTimeAt(0, 0.70, out double again));
        Assert.Equal(55 + (0.70 - 0.50) * 90.0, again, 3);
    }

    [Fact]
    public void Stop_inside_a_timing_interval_is_timed_exactly()
    {
        // A drives, stops at 0.5005 (inside the 0.500..0.501 interval) for 20 s, drives on. B takes A's path 3 s later.
        const double stop = 0.5005, v = 1 / 90.0, arrive = (stop - 0.30) / v, depart = arrive + 20.0;
        Func<double, double> a = s => s < arrive ? 0.30 + s * v : s < depart ? stop : stop + (s - depart) * v;
        Func<double, double> b = s => a(s - 3.0);
        var t = new RaceTimingTracker();
        double maxErr = 0;
        int checks = 0;
        Drive(t, 0, 70, new[] { a, b }, afterFrame: now =>
        {
            if (now < 6) return;
            double xb = b(now), xa = a(now);
            // Time since A was where B is: A's unique pass, or — at A's stop point — when A left it (0 while still there)
            double expected = xb != stop ? 3.0 : xa == stop ? 0.0 : now - depart;
            Assert.True(t.TryTimeBehind(0, 1, out double gap), $"no gap at t={now}");
            maxErr = Math.Max(maxErr, Math.Abs(gap - expected));
            checks++;
        });
        _out.WriteLine($"checks={checks} max |error| = {maxErr * 1000:0.0} ms");
        // Arrival and departure are only known to the frame (1/60 s)
        Assert.True(maxErr <= 1 / Hz + 1e-3, $"max error {maxErr} s");
    }

    [Fact]
    public void Lapped_car_gap_includes_the_lap_and_history_is_bounded()
    {
        var t = new RaceTimingTracker();
        Func<double, double> a = s => 2.30 + s / 90.0;
        Func<double, double> b = s => 1.30 + (s - 3.0) / 90.0;  // one lap and 3 s behind
        Func<double, double> c = s => 0.10 + s / 90.0;          // more than two laps behind A
        Drive(t, 0, 120, new[] { a, b, c });
        Assert.True(t.TryTimeBehind(0, 1, out double gap));
        Assert.Equal(93.0, gap, 3);
        Assert.False(t.TryTimeBehind(0, 2, out _)); // beyond the kept history: no made-up value
    }

    [Fact]
    public void Car_not_in_the_world_has_no_progress_and_no_gap()
    {
        var t = new RaceTimingTracker();
        Drive(t, 0, 10, new Func<double, double>[] { s => 0.3 + s / 90.0, s => 0.2 + s / 90.0 });
        var lap = new int[64]; var pct = new float[64]; var surf = new int[64];
        Array.Fill(lap, -1); Array.Fill(pct, -1f); Array.Fill(surf, -1);
        lap[0] = 0; pct[0] = 0.42f; surf[0] = 3; // car 1 left the world
        t.Update(10 + 1 / Hz, lap, pct, surf);
        Assert.False(t.TryProgress(1, out _, out _));
        Assert.False(t.TryTimeBehind(0, 1, out _));
    }

    [Fact]
    public void Gaps_to_a_common_car_are_monotonic_along_the_distance_order()
    {
        // Property: 8 cars with random but strictly increasing paths. Ordered by distance, the time since the
        // leader was at each car's position never decreases down the order.
        var rng = new Random(1234);
        var paths = new Func<double, double>[8];
        for (int i = 0; i < paths.Length; i++)
        {
            double start = 0.9 - 0.04 * i, speed = 1 / (88.0 + rng.NextDouble() * 6), amp = rng.NextDouble() * 0.003,
                period = 15 + rng.NextDouble() * 20, phase = rng.NextDouble() * 6;
            paths[i] = s => start + s * speed + amp * Math.Sin(2 * Math.PI * s / period + phase);
        }
        var t = new RaceTimingTracker();
        int checks = 0;
        Drive(t, 0, 300, paths, afterFrame: now =>
        {
            if (now < 40 || Math.Round(now * Hz) % 20 != 0) return;
            var order = Enumerable.Range(0, paths.Length).OrderByDescending(i => paths[i](now)).ToList();
            double prevGap = 0;
            for (int k = 1; k < order.Count; k++)
            {
                if (!t.TryTimeBehind(order[0], order[k], out double g)) continue;
                Assert.True(g >= prevGap - 1e-9, $"t={now}: gap {g} after {prevGap}");
                prevGap = g;
                checks++;
            }
        });
        Assert.True(checks > 1000);
    }

    // ---------------------------------------------------------------------------------------------------------
    // Standings through the production SnapshotBuilder
    // ---------------------------------------------------------------------------------------------------------

    [Fact]
    public void Without_history_the_iracing_gap_is_shown_as_estimated_then_measured_takes_over()
    {
        var race = new ManualRace(new ManualDriver(0), new ManualDriver(1));
        Func<int, double?> pos(double s) => i => i == 0 ? 3.50 + s / 90.0 : 3.40 + s / 90.0;
        var first = race.Step(100.0, pos(0), extra: f => { f.Write("CarIdxF2Time", 0f, 0); f.Write("CarIdxF2Time", 9.1f, 1); })!;
        var e = ManualRace.Entry(first, 1);
        Assert.Equal(TimingQuality.Estimated, e.GapQuality);
        Assert.Equal(9.1f, e.GapToLeaderSeconds, 3);

        TelemetrySnapshot? last = null;
        for (int k = 1; k <= 60 * 12; k++)
        {
            double s = k / Hz;
            last = race.Step(100.0 + s, pos(s), extra: f => { f.Write("CarIdxF2Time", 0f, 0); f.Write("CarIdxF2Time", 9.1f, 1); });
        }
        e = ManualRace.Entry(last!, 1);
        Assert.Equal(TimingQuality.Measured, e.GapQuality);
        Assert.Equal(9.0f, e.GapToLeaderSeconds, 2); // 0.10 lap at 90 s/lap, measured — not iRacing's 9.1
        Assert.Equal(TimingQuality.Measured, e.IntervalQuality);
    }

    [Fact]
    public void Estimated_gap_that_contradicts_the_order_is_not_shown_instead_of_being_clamped()
    {
        var race = new ManualRace(new ManualDriver(0), new ManualDriver(1), new ManualDriver(2));
        // Distance order 0, 1, 2; iRacing's F2Time (refreshed at different timing lines) says car 2 is closer than car 1
        var s = race.Step(50.0, i => i switch { 0 => 4.60, 1 => 4.50, _ => 4.45 },
            extra: f => { f.Write("CarIdxF2Time", 0f, 0); f.Write("CarIdxF2Time", 8.0f, 1); f.Write("CarIdxF2Time", 6.5f, 2); })!;
        var p2 = ManualRace.Entry(s, 1);
        var p3 = ManualRace.Entry(s, 2);
        Assert.Equal(2, p2.ClassPosition);
        Assert.Equal(3, p3.ClassPosition);
        Assert.Equal(TimingQuality.Estimated, p3.GapQuality);
        Assert.Equal(6.5f, p3.GapToLeaderSeconds, 3);              // shown as iRacing reports it, marked Estimated
        Assert.Equal(TimingQuality.Unavailable, p3.IntervalQuality); // 6.5 - 8.0 < 0: no interval, not a clamped 0.0
    }

    [Fact]
    public void Before_the_start_no_race_gap_is_shown()
    {
        var race = new ManualRace(new ManualDriver(0), new ManualDriver(1));
        TelemetrySnapshot? last = null;
        for (int k = 0; k < 120; k++)
            last = race.Step(10 + k / Hz, i => i == 0 ? 0.99 + k / Hz / 300 : 0.985 + k / Hz / 300, sessionState: 3);
        var e = ManualRace.Entry(last!, 1);
        Assert.False(e.HasGap);
        Assert.Equal(TimingQuality.Unavailable, e.GapQuality);
    }

    public static IEnumerable<object[]> TimingScenarios() => new[]
    {
        new object[] { "gt3-race", 600.0 },
        new object[] { "multiclass", 600.0 },
        new object[] { "pit-refuel", 720.0 },
        new object[] { "yellow", 400.0 },
        new object[] { "lapped", 900.0 },
        new object[] { "endurance", 900.0 },
    };

    [Theory]
    [MemberData(nameof(TimingScenarios))]
    public void Measured_standings_gaps_match_the_true_positions(string scenario, double seconds)
    {
        var h = new PipelineHarness(scenario);
        var history = new Dictionary<int, List<(double T, double X)>>();
        double maxErr = 0;
        long compared = 0, raceRows = 0, measuredRows = 0;
        int frame = 0;
        h.Run(seconds, s =>
        {
            double now = h.Sim.Frame.ReadDouble("SessionTime");
            foreach (var c in h.Sim.Cars.Where(c => !c.IsSpectator))
            {
                if (!history.TryGetValue(c.Idx, out var list)) history[c.Idx] = list = new();
                if (list.Count > 0 && now < list[^1].T) list.Clear(); // new session
                list.Add((now, c.Lap + (double)c.Pct));
            }
            if (!s.Session.IsRaceSession || s.Session.SessionState != 4 || frame++ % 7 != 0) return;

            foreach (var g in s.Standings)
            {
                for (int i = 1; i < g.Drivers.Count; i++)
                {
                    var e = g.Drivers[i];
                    raceRows++;
                    if (e.GapQuality == TimingQuality.Measured) measuredRows++;
                    Check(g.Drivers[0].CarIdx, e, e.GapQuality, e.GapToLeaderSeconds);
                    Check(g.Drivers[i - 1].CarIdx, e, e.IntervalQuality, e.IntervalSeconds);
                }
            }

            void Check(int ahead, StandingsEntry e, TimingQuality q, float shown)
            {
                if (q != TimingQuality.Measured) return;
                double xb = history[e.CarIdx][^1].X;
                double? ta = ReferenceTimeAt(history[ahead], xb);
                Assert.True(ta.HasValue, $"{scenario}: measured gap for car {e.CarIdx} but car {ahead} never was at {xb:0.0000}");
                double expected = now - ta!.Value;
                maxErr = Math.Max(maxErr, Math.Abs(shown - expected));
                compared++;
            }
        });
        double coverage = raceRows == 0 ? 0 : measuredRows / (double)raceRows;
        _out.WriteLine($"{scenario}: compared={compared} max |error| = {maxErr * 1000:0.0} ms, measured coverage {coverage:P1}");
        Assert.True(compared > 500, $"only {compared} comparisons");
        Assert.True(coverage > 0.9, $"measured coverage {coverage:P1}");
        // Bound: abrupt pace changes (pit lane, caution) inside one 1/1000-lap interval plus frame quantisation
        Assert.True(maxErr < 0.05, $"{scenario}: max error {maxErr * 1000:0.0} ms");
    }

    /// <summary>
    /// Independent reference: the last moment the car had not yet passed <paramref name="x"/>, by linear
    /// interpolation between consecutive true positions (a stop at x counts until the car leaves it).
    /// </summary>
    private static double? ReferenceTimeAt(List<(double T, double X)> path, double x)
    {
        int lo = 0, hi = path.Count; // first index with X > x
        while (lo < hi) { int mid = (lo + hi) / 2; if (path[mid].X > x) hi = mid; else lo = mid + 1; }
        if (lo == 0) return null;
        if (lo == path.Count) return path[^1].X == x ? path[^1].T : null;
        var (t0, x0) = path[lo - 1];
        var (t1, x1) = path[lo];
        return t0 + (x - x0) / (x1 - x0) * (t1 - t0);
    }
}
