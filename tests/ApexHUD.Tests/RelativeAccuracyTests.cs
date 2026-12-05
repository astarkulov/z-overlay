using ApexHUD.Core.Telemetry;
using ApexHUD.Core.Telemetry.Engines;
using ApexHUD.Core.Telemetry.Simulation;
using Xunit.Abstractions;

namespace ApexHUD.Tests;

/// <summary>
/// Absolute error of the Relative interval against what really happens. A row claims "the trailing car needs X s to
/// reach where the leading car is now"; the simulator later shows when the trailing car really got there (its true
/// position over time). Expected values are those realized arrival times — never the model, never CarIdxEstTime.
///
/// In this race every driver has a speed profile of their own: the class reference shape plus an individual offset
/// (±0.04) and a lap-to-lap variation (±0.015), on top of pace factors 1.000–1.024 and ±0.3 % lap noise.
/// CarIdxEstTime keeps reporting the class reference profile, as iRacing does. The error bounds asserted below follow
/// from those injected variations (worked out in the comments), not from what the model happens to produce.
/// </summary>
public class RelativeAccuracyTests
{
    private readonly ITestOutputHelper _out;
    public RelativeAccuracyTests(ITestOutputHelper output) => _out = output;

    private static readonly SimClass Gtp = new() { Id = 1, ShortName = "GTP", ColorHex = "0x33ceff", EstLap = 121.0f, Shape = 0.40f };
    private static readonly SimClass Gt3 = new() { Id = 2, ShortName = "GT3", ColorHex = "0xffda59", EstLap = 137.0f, Shape = 0.25f };
    private static readonly SimClass Gt4 = new() { Id = 3, ShortName = "GT4", ColorHex = "0xae6bff", EstLap = 151.0f, Shape = 0.20f };

    /// <summary>Individual profile offsets, spread over ±0.04 (car 1 … 17).</summary>
    private static readonly float[] Deltas =
        { 0.03f, -0.02f, 0.04f, -0.04f, 0.01f, -0.01f, 0.02f, -0.03f, 0.0f, 0.035f, -0.015f, 0.025f, -0.035f, 0.005f, -0.025f, 0.015f, -0.005f };

    private const int PlayerIdx = 9;

    private static RaceSimulator Race()
    {
        var sim = new RaceSimulator { TrackName = "Relative accuracy", PlayerIdx = PlayerIdx, TrackLengthKm = 5.8f };
        int idx = 1;
        void Add(SimClass cls, int n)
        {
            for (int i = 0; i < n; i++, idx++)
                sim.Cars.Add(new SimCar
                {
                    Idx = idx, Name = $"Driver {idx}", Number = idx.ToString(), CarScreenName = cls.ShortName, Class = cls,
                    Pace = 1.0f + i * 0.006f, ShapeDelta = Deltas[idx - 1], LapShapeNoise = 0.015f, IRating = 2500
                });
        }
        Add(Gtp, 5); // 1–5
        Add(Gt3, 7); // 6–12, the player is 9
        Add(Gt4, 5); // 13–17
        sim.Cars.First(c => c.Idx == 7).PitOnLaps.Add(3);
        sim.Cars.First(c => c.Idx == 14).PitOnLaps.Add(4);
        sim.Cars.First(c => c.Idx == 2).PitOnLaps.Add(5);
        sim.Cars.First(c => c.Idx == PlayerIdx).PitOnLaps.Add(6);
        sim.Events.Add(new SimEvent { Kind = SimEventKind.Stall, CarIdx = PlayerIdx, At = 600, Until = 615 }); // the player stops
        sim.Events.Add(new SimEvent { Kind = SimEventKind.Stall, CarIdx = 15, At = 300, Until = 330 });
        sim.Sessions.Add(new SimSession { Type = "Race", DurationSec = 1500 });
        return sim;
    }

    private sealed class Prediction
    {
        public double T0, Target, Predicted, V13, Uniform, Realized = double.NaN;
        public int Trailer;
        public RelativeGapSource Source;
        public bool Rough, CrossClass, Disturbed;
    }

    /// <summary>
    /// What v1.3 showed (RelativeCalculator.ComputeGap, removed): the other car's EstTime converted into the focus
    /// car's class time base by the ratio of the reference lap times. Kept here for the comparison only.
    /// </summary>
    private static double V13Gap(float focusPct, float focusEst, float lf, float otherPct, float otherEst, float lo)
    {
        float dPct = RelativeCalculator.WrapPct(otherPct - focusPct);
        float g = otherEst * (lf / lo) - focusEst;
        g %= lf;
        if (dPct >= 0f && g < 0f) g += lf;
        else if (dPct < 0f && g > 0f) g -= lf;
        float physical = dPct * lf;
        if (Math.Abs(g - physical) > lf * 0.25f) g = physical;
        if (g < 0f) g *= lo / lf;
        return Math.Abs(g);
    }

    private static double P(List<double> v, double q) => v.Count == 0 ? double.NaN : v[(int)Math.Min(v.Count - 1, Math.Floor(q * v.Count))];

    [Fact]
    public void Interval_predictions_match_the_realized_intervals()
    {
        var sim = Race();
        var h = new PipelineHarness(sim);
        var open = new List<Prediction>();
        var done = new List<Prediction>();
        var prevProg = new Dictionary<int, double>();
        var lastMoved = new Dictionary<int, double>();
        var est = new float[64];
        int frame = 0, expired = 0, stoppedRows = 0, stoppedNotRough = 0, pitRows = 0, pitNotRough = 0, sideBySide = 0, sideBySideOff = 0, sideBySideV13Off = 0;
        double prevT = 0;

        h.Run(1500, s =>
        {
            double t = sim.Time;
            var prog = new Dictionary<int, double>();
            var disturbed = new HashSet<int>();
            foreach (var c in sim.Cars)
            {
                double x = c.Lap + (double)c.Pct;
                prog[c.Idx] = x;
                if (!prevProg.TryGetValue(c.Idx, out double px) || x > px + 1e-7) lastMoved[c.Idx] = t;
                if (c.OnPitRoad || c.StopRemaining > 0 || c.Surface != 3 || t - lastMoved[c.Idx] >= 0.5) disturbed.Add(c.Idx);
            }

            // 1. Resolve open predictions with the true positions (linear between the two frames around the arrival)
            for (int i = open.Count - 1; i >= 0; i--)
            {
                var p = open[i];
                if (disturbed.Contains(p.Trailer)) p.Disturbed = true;
                double x = prog[p.Trailer];
                if (x >= p.Target)
                {
                    double px = prevProg[p.Trailer];
                    double tc = x > px ? prevT + (p.Target - px) / (x - px) * (t - prevT) : t;
                    p.Realized = tc - p.T0;
                    done.Add(p);
                    open.RemoveAt(i);
                }
                else if (t - p.T0 > 90) { expired++; open.RemoveAt(i); }
            }

            // 2. Every 15th frame (4 Hz): record every interval shown
            if (frame++ % 15 == 0 && s.Relative.Count > 0)
            {
                sim.Frame.ReadFloatArray("CarIdxEstTime", est);
                var focus = sim.Cars.First(c => c.Idx == s.FocusCarIdx);
                foreach (var r in s.Relative.Where(r => !r.IsPlayer && r.GapSource != RelativeGapSource.None))
                {
                    var other = sim.Cars.First(c => c.Idx == r.CarIdx);
                    bool ahead = r.TrackOffsetPct >= 0f;
                    var trailer = ahead ? focus : other;
                    double d = Math.Abs(r.TrackOffsetPct);
                    var pr = new Prediction
                    {
                        T0 = t, Trailer = trailer.Idx, Target = prog[trailer.Idx] + d, Predicted = Math.Abs(r.GapSeconds),
                        Source = r.GapSource, Rough = r.GapRough, CrossClass = focus.Class != other.Class,
                        V13 = V13Gap(focus.Pct, est[focus.Idx], focus.Class.EstLap, other.Pct, est[other.Idx], other.Class.EstLap),
                        Disturbed = disturbed.Contains(trailer.Idx),
                        Uniform = d * trailer.Class.EstLap
                    };
                    open.Add(pr);

                    if (t - lastMoved[trailer.Idx] >= 1.5) { stoppedRows++; if (!r.GapRough) stoppedNotRough++; }
                    if (trailer.OnPitRoad) { pitRows++; if (!r.GapRough) pitNotRough++; }
                    if (pr.CrossClass && d < 0.0005)
                    {
                        sideBySide++;
                        if (pr.Predicted > 0.15) sideBySideOff++;
                        if (pr.V13 > 0.15) sideBySideV13Off++;
                    }
                }
            }

            foreach (var kv in prog) prevProg[kv.Key] = kv.Value;
            prevT = t;
        });

        var clean = done.Where(p => !p.Rough && !p.Disturbed).ToList();
        _out.WriteLine($"predictions resolved {done.Count} (clean {clean.Count}), still open {open.Count}, expired {expired}");
        _out.WriteLine($"rows with the trailing car stopped ≥1.5 s: {stoppedRows}, not marked rough: {stoppedNotRough}; on pit road: {pitRows}, not rough: {pitNotRough}");
        _out.WriteLine($"different classes side by side (< 0.0005 lap): {sideBySide}, interval > 0.15 s: {sideBySideOff} (v1.3 formula: {sideBySideV13Off})");

        var stats = new Dictionary<RelativeGapSource, double>();
        foreach (var src in new[] { RelativeGapSource.OwnLap, RelativeGapSource.SameClassPass, RelativeGapSource.ClassReference, RelativeGapSource.Distance })
        {
            foreach (bool cross in new[] { false, true })
            {
                var set = clean.Where(p => p.Source == src && p.CrossClass == cross).ToList();
                if (set.Count == 0) continue;
                var abs = set.Select(p => Math.Abs(p.Predicted - p.Realized)).OrderBy(x => x).ToList();
                var v13 = set.Select(p => Math.Abs(p.V13 - p.Realized)).OrderBy(x => x).ToList();
                var real = set.Select(p => p.Realized).OrderBy(x => x).ToList();
                _out.WriteLine($"{src,-15} {(cross ? "cross-class" : "same class "),-11} n={set.Count,5}  realized median {P(real, 0.5):0.00} s, p90 {P(real, 0.9):0.00} s | " +
                               $"|error| median {P(abs, 0.5):0.000} s, p90 {P(abs, 0.9):0.000} s, max {abs[^1]:0.000} s | v1.3 |error| median {P(v13, 0.5):0.000} s, p90 {P(v13, 0.9):0.000} s");
            }
            var all = clean.Where(p => p.Source == src).ToList();
            if (all.Count == 0) continue;
            // Normalised error: |error| / (0.05 s + realized interval) — relative error, 50 ms floor for frame timing
            var norm = all.Select(p => Math.Abs(p.Predicted - p.Realized) / (0.05 + p.Realized)).OrderBy(x => x).ToList();
            stats[src] = P(norm, 0.9);
            _out.WriteLine($"{src,-15} all         n={all.Count,5}  normalised error median {P(norm, 0.5):0.000}, p90 {P(norm, 0.9):0.000}");
        }
        // Close cars matter most in a Relative: absolute error by the size of the interval
        foreach (var (lo, hi) in new[] { (0.0, 1.0), (1.0, 3.0), (3.0, 10.0), (10.0, 1e9) })
        {
            var line = $"interval {lo:0}–{(hi > 1e8 ? "∞" : hi.ToString("0"))} s:";
            foreach (var src in new[] { RelativeGapSource.OwnLap, RelativeGapSource.SameClassPass, RelativeGapSource.ClassReference })
            {
                var abs = clean.Where(p => p.Source == src && p.Realized >= lo && p.Realized < hi)
                    .Select(p => Math.Abs(p.Predicted - p.Realized)).OrderBy(x => x).ToList();
                var v13 = clean.Where(p => p.Source == src && p.Realized >= lo && p.Realized < hi)
                    .Select(p => Math.Abs(p.V13 - p.Realized)).OrderBy(x => x).ToList();
                line += abs.Count == 0 ? $"  {src} n=0" : $"  {src} n={abs.Count} median {P(abs, 0.5):0.000} p90 {P(abs, 0.9):0.000} (v1.3 p90 {P(v13, 0.9):0.000})";
            }
            _out.WriteLine(line);
        }
        // Rough sources (the first part of the race): how far off they are, against constant speed
        foreach (var src in new[] { RelativeGapSource.ScaledClassReference, RelativeGapSource.Distance })
        {
            var set = done.Where(p => p.Source == src && !p.Disturbed).ToList();
            if (set.Count == 0) { _out.WriteLine($"{src}: n=0"); continue; }
            var abs = set.Select(p => Math.Abs(p.Predicted - p.Realized)).OrderBy(x => x).ToList();
            var uni = set.Select(p => Math.Abs(p.Uniform - p.Realized)).OrderBy(x => x).ToList();
            _out.WriteLine($"{src} (rough) n={set.Count}: |error| median {P(abs, 0.5):0.000} s, p90 {P(abs, 0.9):0.000} s; constant speed would be median {P(uni, 0.5):0.000} s, p90 {P(uni, 0.9):0.000} s");
            // The scaled profile of another class is only worth showing if it beats constant speed
            if (src == RelativeGapSource.ScaledClassReference && set.Count >= 100)
                Assert.True(P(abs, 0.9) < P(uni, 0.9), "scaled class reference is no better than constant speed");
        }
        var roughSet = done.Where(p => p.Rough).ToList();
        _out.WriteLine($"rough rows {roughSet.Count} (of which disturbed before arriving: {roughSet.Count(p => p.Disturbed)})");

        // Coverage: every source and situation really occurred
        Assert.True(clean.Count(p => p.Source == RelativeGapSource.OwnLap) >= 1000, "too few own-lap predictions");
        Assert.True(clean.Count(p => p.Source == RelativeGapSource.ClassReference) >= 100, "too few class-reference predictions");
        Assert.True(clean.Count(p => p.Source == RelativeGapSource.SameClassPass) >= 30, "too few same-class predictions");
        Assert.True(clean.Count(p => p.CrossClass) >= 200, "too few multiclass predictions");
        Assert.True(stoppedRows >= 10 && pitRows >= 10, $"coverage: stopped {stoppedRows}, pit road {pitRows}");
        Assert.True(sideBySide >= 10, $"too few side-by-side pairs of different classes: {sideBySide}");

        // A stopped or pit-road trailing car never gets a confident interval
        Assert.Equal(0, stoppedNotRough);
        Assert.Equal(0, pitNotRough);
        // Two cars of different classes side by side: no interval between them (v1.3 showed seconds here)
        Assert.Equal(0, sideBySideOff);

        // Error bounds from the injected variation, not from the model:
        // OwnLap — the same car one lap earlier: the profile varies by ±0.015 per lap (two laps: up to 0.03 apart) and
        //   the pace by ±0.3 %. Locally the time per metre scales with 1 + a·c, c ∈ [−1.125, 2], so a 0.03 shape
        //   difference changes it by up to ~6 % (GTP, fast section), typically far less: p90 ≤ 6 %.
        Assert.InRange(stats[RelativeGapSource.OwnLap], 0, 0.06);
        // ClassReference — the reference profile vs the driver's own: pace 0–2.4 % slower, individual shape ±0.04 and
        //   ±0.015 per lap → locally up to ~12 %: p90 ≤ 12 %.
        Assert.InRange(stats[RelativeGapSource.ClassReference], 0, 0.12);
        // SameClassPass — another driver of the class: shapes up to 0.08 + 0.03 apart, pace up to 2.4 % → up to ~20 %.
        Assert.InRange(stats[RelativeGapSource.SameClassPass], 0, 0.20);
    }
}
