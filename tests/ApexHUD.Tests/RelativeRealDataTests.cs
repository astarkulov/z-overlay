using System.Diagnostics;
using System.IO;
using ApexHUD.Core.Diagnostics;
using ApexHUD.Core.Telemetry.Engines;
using ApexHUD.Tests.Support;
using Xunit.Abstractions;

namespace ApexHUD.Tests;

/// <summary>
/// The own-lap source of the Relative interval on the user's real laps. iRacing's disk telemetry (.ibt) holds only the
/// player's own car — no CarIdx* channels — so intervals to other cars cannot be checked on real recordings. What can
/// be checked is the principle the best source rests on: "a car needs as long for a stretch as it needed for the same
/// stretch one lap ago". The production RaceTimingTracker + RelativeGapModel are fed the recorded positions; every
/// prediction ("time to reach a point d ahead") is compared with when the car really got there in the recording, and
/// with the constant-speed alternative (distance × last lap time). Only aggregate numbers are printed.
/// </summary>
[Trait("Category", "RealData")]
public class RelativeRealDataTests
{
    private const long MinBytes = 1_000_000, MaxBytes = 400_000_000;
    private readonly ITestOutputHelper _out;

    public RelativeRealDataTests(ITestOutputHelper output)
    {
        _out = output;
        Log.FilePath = null;
    }

    private sealed class Pending
    {
        public double T0, Target, Predicted, Uniform, Gap;
        public bool Rough;
    }

    private static double P(List<double> v, double q) => v.Count == 0 ? double.NaN : v[(int)Math.Min(v.Count - 1, Math.Floor(q * v.Count))];

    [Fact]
    public void Own_lap_prediction_against_real_arrivals()
    {
        string dir = TrackMapRealDataTests.TelemetryDirectory();
        if (!Directory.Exists(dir))
        {
            _out.WriteLine("SKIPPED (not a failure): no iRacing telemetry folder on this machine");
            return;
        }
        var files = Directory.EnumerateFiles(dir, "*.ibt").Select(p => new FileInfo(p))
            .Where(f => f.Length is >= MinBytes and <= MaxBytes).OrderByDescending(f => f.Length).ToList();

        double[] gaps = { 0.5, 1, 2, 5, 10 };
        var own = gaps.ToDictionary(g => g, _ => new List<double>());   // predicted − realized, s
        var uni = gaps.ToDictionary(g => g, _ => new List<double>());   // distance × last lap − realized, s
        var roughErr = new List<double>();
        int filesUsed = 0, unreadable = 0, disturbed = 0, notOwn = 0;
        var lapArr = new int[1];
        var pctArr = new float[1];
        var surfArr = new int[1];
        var sw = Stopwatch.StartNew();
        foreach (var fi in files)
        {
            if (sw.Elapsed.TotalSeconds > 100 || own[1].Count > 40_000) break;
            IbtFile ibt;
            try { ibt = IbtFile.Open(fi.FullName); }
            catch (Exception ex) when (ex is InvalidDataException or IOException) { unreadable++; continue; }
            using var _ = ibt;
            var c = ibt.ReadColumns("SessionTime", "SessionNum", "Lap", "LapDistPct", "IsOnTrack", "OnPitRoad", "PlayerTrackSurface", "LapLastLapTime");
            var t = c["SessionTime"]; var sn = c["SessionNum"]; var lap = c["Lap"]; var pct = c["LapDistPct"];
            var onTrack = c["IsOnTrack"]; var pitRoad = c["OnPitRoad"]; var surface = c["PlayerTrackSurface"]; var last = c["LapLastLapTime"];
            if (t == null || sn == null || lap == null || pct == null || onTrack == null || pitRoad == null || last == null) continue;
            filesUsed++;

            var timing = new RaceTimingTracker();
            var model = new RelativeGapModel(timing);
            var pending = new List<Pending>();
            double x = 0; // continuous progress from LapDistPct alone (independent of the lap counter and of the tracker)
            for (int k = 0; k < t.Length; k++)
            {
                bool inWorld = onTrack[k] > 0.5 && pct[k] >= 0 && lap[k] >= 0;
                int surf = surface != null ? (int)surface[k] : pitRoad[k] > 0.5 ? 2 : 3;
                bool continuous = k > 0 && sn[k] == sn[k - 1] && t[k] > t[k - 1] && t[k] - t[k - 1] <= 0.1 && onTrack[k - 1] > 0.5;
                double step = 0;
                if (continuous)
                {
                    step = pct[k] - pct[k - 1];
                    if (step < -0.5) step += 1; else if (step > 0.5) step -= 1;
                    continuous = Math.Abs(step) <= 0.01;
                }
                if (!continuous)
                {
                    if (k > 0 && sn[k] != sn[k - 1]) timing.Reset();
                    disturbed += pending.Count;
                    pending.Clear();
                    x = lap[k] + pct[k];
                }
                else x += step;

                lapArr[0] = inWorld ? (int)lap[k] : -1;
                pctArr[0] = inWorld ? (float)pct[k] : -1f;
                surfArr[0] = inWorld ? surf : -1;
                timing.Update(t[k], lapArr, pctArr, surfArr);
                bool clean = inWorld && pitRoad[k] < 0.5 && surf == 3;

                // Arrivals: linear between the two frames around the target
                for (int i = pending.Count - 1; i >= 0; i--)
                {
                    var p = pending[i];
                    if (!clean) { disturbed++; pending.RemoveAt(i); continue; }
                    if (x < p.Target) continue;
                    double px = x - step;
                    double tc = step > 0 ? t[k - 1] + (p.Target - px) / step * (t[k] - t[k - 1]) : t[k];
                    double realized = tc - p.T0;
                    if (p.Rough) roughErr.Add(p.Predicted - realized);
                    else
                    {
                        own[p.Gap].Add(p.Predicted - realized);
                        uni[p.Gap].Add(p.Uniform - realized);
                    }
                    pending.RemoveAt(i);
                }

                if (k % 30 != 0 || !clean || !continuous || !(last[k] > 20)) continue;
                double lapTime = last[k];
                foreach (double g in gaps)
                {
                    double d = g / lapTime;
                    var pr = model.Predict(new GapCar(0, 1, (float)lapTime, (float)pct[k], false),
                        new GapCar(1, 1, (float)lapTime, (float)((pct[k] + d) % 1.0), false), d);
                    if (pr.Source != RelativeGapSource.OwnLap) { notOwn++; continue; }
                    pending.Add(new Pending { T0 = t[k], Target = x + d, Predicted = pr.Seconds, Uniform = d * lapTime, Gap = g, Rough = pr.Rough });
                }
            }
        }

        _out.WriteLine($"files used {filesUsed}, unreadable/locked {unreadable}, {sw.Elapsed.TotalSeconds:0} s");
        _out.WriteLine($"own-lap predictions resolved: {own.Values.Sum(l => l.Count)} (+{roughErr.Count} marked rough); dropped because the car pitted, went off or the data broke before arriving: {disturbed}; no own lap available: {notOwn}");
        foreach (double g in gaps)
        {
            var o = own[g].OrderBy(v => v).ToList();
            var u = uni[g].OrderBy(v => v).ToList();
            var oa = own[g].Select(Math.Abs).OrderBy(v => v).ToList();
            var ua = uni[g].Select(Math.Abs).OrderBy(v => v).ToList();
            _out.WriteLine($"interval ≈{g,4:0.0} s  n={o.Count,6}  own lap: error p10 {P(o, 0.1):+0.000;-0.000} median {P(o, 0.5):+0.000;-0.000} p90 {P(o, 0.9):+0.000;-0.000}, |error| p90 {P(oa, 0.9):0.000} s" +
                           $"  |  constant speed: |error| median {P(ua, 0.5):0.000} p90 {P(ua, 0.9):0.000} s");
        }
        var ra = roughErr.Select(Math.Abs).OrderBy(v => v).ToList();
        if (ra.Count > 0) _out.WriteLine($"rough (car much slower than last lap / stopped): |error| median {P(ra, 0.5):0.00} s, p90 {P(ra, 0.9):0.00} s");

        if (own[1].Count < 500)
        {
            _out.WriteLine("INCONCLUSIVE (not a failure): fewer than 500 own-lap predictions on this machine's recordings");
            return;
        }
        // The claim the Relative relies on: the car's own previous lap predicts a stretch far better than a constant
        // speed around the lap would.
        foreach (double g in gaps.Where(g => own[g].Count >= 500))
        {
            double ownP90 = P(own[g].Select(Math.Abs).OrderBy(v => v).ToList(), 0.9);
            double uniP90 = P(uni[g].Select(Math.Abs).OrderBy(v => v).ToList(), 0.9);
            Assert.True(ownP90 < uniP90, $"≈{g} s: own-lap p90 {ownP90:0.000} s is not better than constant speed {uniP90:0.000} s");
        }
    }
}
