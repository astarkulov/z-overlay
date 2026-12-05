using ApexHUD.Core.Telemetry;
using ApexHUD.Core.Telemetry.Simulation;
using Xunit.Abstractions;

namespace ApexHUD.Tests;

/// <summary>
/// Radar end to end against the simulator's own truth. The simulator moves cars sideways to pass and computes the
/// spotter (CarLeftRight) from those lateral positions; the radar only sees what iRacing gives — the spotter and lap
/// distances. Expected results come from the simulator state (lateral offsets, where the cars really are later),
/// never from the radar code.
/// </summary>
public class RadarScenarioTests
{
    private readonly ITestOutputHelper _out;
    public RadarScenarioTests(ITestOutputHelper output) => _out = output;

    private static readonly SimClass Gt3 = new() { Id = 2, ShortName = "GT3", ColorHex = "0xffda59", EstLap = 137.0f, Shape = 0.25f };
    private static readonly SimClass Gtp = new() { Id = 1, ShortName = "GTP", ColorHex = "0x33ceff", EstLap = 121.0f, Shape = 0.40f };
    private static readonly SimClass Gt4 = new() { Id = 3, ShortName = "GT4", ColorHex = "0xae6bff", EstLap = 151.0f, Shape = 0.20f };

    private static SimCar Car(int idx, SimClass cls, float startPct, float pace = 1f)
        => new() { Idx = idx, Name = $"Driver {idx}", Number = idx.ToString(), CarScreenName = cls.ShortName, Class = cls, Pace = pace, StartPct = startPct, IRating = 2000 };

    /// <summary>Along-track metres from <paramref name="a"/> to <paramref name="b"/> (+ = b ahead), simulator truth.</summary>
    private static double Along(RaceSimulator sim, SimCar a, SimCar b)
    {
        double g = b.Pct - a.Pct;
        if (g < -0.5) g += 1; else if (g > 0.5) g -= 1;
        return g * sim.TrackLengthKm * 1000.0;
    }

    [Fact]
    public void A_side_given_to_a_car_always_matches_where_it_really_is()
    {
        var h = new PipelineHarness("overtakes");
        var sim = h.Sim;
        int attributed = 0, wrong = 0, spotterFrames = 0, threeWideOrTwo = 0, left = 0, right = 0, sideInThreeWide = 0;
        h.Run(900, s =>
        {
            if (s.Radar.Proximity is not (CarProximityState.Off or CarProximityState.Clear)) spotterFrames++;
            if (s.Radar.Proximity is CarProximityState.CarLeftRight or CarProximityState.TwoCarsLeft or CarProximityState.TwoCarsRight) threeWideOrTwo++;
            if (s.Radar.Proximity == CarProximityState.CarLeftRight && s.Radar.Cars.Any(c => c.Side != RadarSide.Unknown)) sideInThreeWide++;
            var me = sim.Player;
            foreach (var c in s.Radar.Cars)
            {
                if (c.Side == RadarSide.Unknown) continue;
                attributed++;
                if (c.Side == RadarSide.Left) left++; else right++;
                var o = sim.Cars.First(x => x.Idx == c.CarIdx);
                float lat = o.Lateral - me.Lateral;
                bool ok = c.Side == RadarSide.Left ? lat <= -RaceSimulator.SpotterMinLateral : lat >= RaceSimulator.SpotterMinLateral;
                if (!ok) wrong++;
            }
        });
        _out.WriteLine($"spotter frames {spotterFrames}, of which 3-wide / two on a side {threeWideOrTwo}; side attributions {attributed} (left {left}, right {right}), wrong {wrong}");
        Assert.True(spotterFrames > 300, $"too few side-by-side frames: {spotterFrames}");
        Assert.True(left > 100 && right > 100, $"both sides must occur: left {left}, right {right}");
        Assert.Equal(0, wrong);
        Assert.Equal(0, sideInThreeWide);
    }

    [Fact]
    public void Fast_car_behind_warnings_come_true_and_fast_arrivals_are_warned()
    {
        // Practice: the player in a GT4, five GTPs behind at different gaps, lapping the player again and again
        var sim = new RaceSimulator { TrackName = "Radar test", PlayerIdx = 1 };
        sim.Cars.Add(Car(1, Gt4, 0.30f));
        float[] starts = { 0.28f, 0.25f, 0.21f, 0.16f, 0.10f };
        for (int i = 0; i < starts.Length; i++) sim.Cars.Add(Car(2 + i, Gtp, starts[i], 1f + i * 0.004f));
        sim.Sessions.Add(new SimSession { Type = "Practice", DurationSec = 3600 });
        var h = new PipelineHarness(sim);

        var open = new Dictionary<int, (double T0, float Predicted)>();
        var lastWarned = new Dictionary<int, double>();
        var errors = new List<double>();
        var leads = new List<double>();
        var prevAlong = new Dictionary<int, double>();
        int neverArrived = 0, fastArrivals = 0, missed = 0;
        h.Run(1300, s =>
        {
            double t = sim.Time;
            var me = sim.Player;
            var r = s.Radar;
            if (r.Approach == RadarApproachKind.FastCarBehind)
            {
                lastWarned[r.ApproachCarIdx] = t;
                if (!open.ContainsKey(r.ApproachCarIdx)) open[r.ApproachCarIdx] = (t, r.ApproachSeconds);
            }
            foreach (var o in sim.Cars.Where(c => c != me))
            {
                double d = Along(sim, me, o);
                bool arrived = prevAlong.TryGetValue(o.Idx, out double pd) && pd < -3 && d >= -3 && d < 50;
                prevAlong[o.Idx] = d;
                if (arrived)
                {
                    if (open.Remove(o.Idx, out var w))
                    {
                        errors.Add(t - w.T0 - w.Predicted);
                        leads.Add(t - w.T0);
                    }
                    // A car arriving clearly fast (truth: ≥ 6 m/s faster) must have been announced
                    if (o.SpeedMps - me.SpeedMps >= 6f)
                    {
                        fastArrivals++;
                        if (!lastWarned.TryGetValue(o.Idx, out double lw) || t - lw > 3.0) missed++;
                    }
                }
            }
            foreach (var kv in open.Where(kv => t - kv.Value.T0 > 10).ToList())
            {
                neverArrived++;
                open.Remove(kv.Key);
            }
        });
        errors.Sort();
        leads.Sort();
        double P(List<double> v, double q) => v.Count == 0 ? double.NaN : v[(int)Math.Min(v.Count - 1, Math.Floor(q * v.Count))];
        _out.WriteLine($"warnings that came true {errors.Count}, never arrived {neverArrived}; fast arrivals {fastArrivals}, missed {missed}");
        _out.WriteLine($"arrival − predicted: median {P(errors, 0.5):0.00} s, p10 {P(errors, 0.1):0.00} s, p90 {P(errors, 0.9):0.00} s; warning lead median {P(leads, 0.5):0.00} s, min {P(leads, 0):0.00} s");

        Assert.True(errors.Count >= 10, $"too few warnings to judge: {errors.Count}");
        Assert.Equal(0, neverArrived);
        Assert.True(fastArrivals >= 10, $"too few fast arrivals: {fastArrivals}");
        Assert.Equal(0, missed);
        // The estimate assumes the closing speed stays as it is; speeds change through the lap, so it is "≈"
        Assert.InRange(P(errors, 0.5), -0.5, 0.5);
        Assert.InRange(P(errors, 0.1), -1.0, 1.0);
        Assert.InRange(P(errors, 0.9), -1.0, 1.0);
        Assert.True(P(leads, 0) >= 0.5, $"a warning came only {P(leads, 0):0.00} s before the car arrived");
    }

    [Fact]
    public void Lapping_slower_class_cars_is_not_a_slow_car_warning()
    {
        // The player's GTP laps a GT4 field: closing at 8+ m/s on cars ahead is normal multiclass traffic
        var h = new PipelineHarness("lapped");
        int oldRuleFrames = 0, slowWarnings = 0;
        h.Run(900, s =>
        {
            var r = s.Radar;
            if (r.Approach == RadarApproachKind.SlowCarAhead) slowWarnings++;
            // What a closing-speed-only rule (before this change) would have flagged
            if (r.Cars.Any(c => c.SpeedKnown && !c.OffTrack && c.DistanceMeters > 6 && c.ClosingMps >= 8 && c.TimeToContactSec <= 3)) oldRuleFrames++;
        });
        _out.WriteLine($"frames a closing-speed-only rule would warn: {oldRuleFrames}; slow-car warnings now: {slowWarnings}");
        Assert.True(oldRuleFrames > 30, "the scenario never closes fast on a car ahead: it proves nothing");
        Assert.Equal(0, slowWarnings);
    }

    [Fact]
    public void Car_stopped_on_the_track_ahead_is_announced_in_time()
    {
        // Practice: the player, and a GT3 stopped dead 1 000 m ahead from the start; two more cars for traffic
        var sim = new RaceSimulator { TrackName = "Radar test", PlayerIdx = 1 };
        sim.Cars.Add(Car(1, Gt3, 0.10f));
        sim.Cars.Add(Car(2, Gt3, 0.30f));
        sim.Cars.Add(Car(3, Gt3, 0.02f, 1.01f));
        sim.Cars.Add(Car(4, Gt3, 0.60f, 1.01f));
        sim.Sessions.Add(new SimSession { Type = "Practice", DurationSec = 3600 });
        sim.Events.Add(new SimEvent { Kind = SimEventKind.Stall, CarIdx = 2, At = 0, Until = 120 });
        var h = new PipelineHarness(sim);

        double firstWarning = double.NaN, arrival = double.NaN;
        float predicted = float.NaN;
        double prev = double.NaN;
        h.Run(110, s =>
        {
            double t = sim.Time;
            if (double.IsNaN(firstWarning) && s.Radar.Approach == RadarApproachKind.SlowCarAhead && s.Radar.ApproachCarIdx == 2)
            {
                firstWarning = t;
                predicted = s.Radar.ApproachSeconds;
            }
            double d = Along(sim, sim.Player, sim.Cars.First(c => c.Idx == 2));
            if (double.IsNaN(arrival) && !double.IsNaN(prev) && prev > 3 && d <= 3) arrival = t;
            prev = d;
        });
        _out.WriteLine($"stopped car announced {arrival - firstWarning:0.00} s before reaching it, predicted {predicted:0.00} s");
        Assert.False(double.IsNaN(arrival), "the player never reached the stopped car");
        Assert.False(double.IsNaN(firstWarning), "no warning for a car stopped on the track");
        Assert.True(arrival - firstWarning >= 2.0, $"warned only {arrival - firstWarning:0.00} s before");
        Assert.InRange(arrival - firstWarning - predicted, -0.75, 0.75);
    }
}
