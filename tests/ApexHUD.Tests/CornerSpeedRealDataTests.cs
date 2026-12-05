using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using ApexHUD.Core.Diagnostics;
using ApexHUD.Core.Telemetry;
using ApexHUD.Tests.Support;
using Xunit;
using Xunit.Abstractions;

namespace ApexHUD.Tests;

/// <summary>
/// Measures, on the user's own disk telemetry, how far a corner's minimum speed taken from lap-distance changes
/// (all the SDK offers for other cars: CarIdxLapDistPct × track length / time) is from the car's real minimum speed
/// (the Speed channel). The player's own car is the best case: its lap distance comes from local physics, without
/// network smoothing. Only aggregate numbers are printed; file names, names and session info never are.
/// </summary>
[Trait("Category", "RealData")]
public class CornerSpeedRealDataTests
{
    private const long MinBytes = 1_000_000, MaxBytes = 400_000_000;
    private readonly ITestOutputHelper _out;

    public CornerSpeedRealDataTests(ITestOutputHelper output)
    {
        _out = output;
        Log.FilePath = null;
    }

    internal static double TrackLengthMeters(string yaml)
    {
        var m = Regex.Match(yaml, @"\n\s*TrackLength: ([0-9.]+) (km|mi)");
        if (!m.Success) return double.NaN;
        double v = double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
        return m.Groups[2].Value == "mi" ? v * 1609.344 : v * 1000.0;
    }

    /// <summary>Clean laps: on track, never on pit road or off the racing surface, time and distance continuous.</summary>
    internal static List<(int Start, int End)> CleanLaps(double[] t, double[] sn, double[] lap, double[] pct,
        double[] onTrack, double[] pitRoad, double[]? surface)
    {
        var res = new List<(int, int)>();
        int n = t.Length, start = -1;
        for (int i = 1; i < n; i++)
        {
            bool crossing = sn[i] == sn[i - 1] && lap[i] == lap[i - 1] + 1;
            if (!crossing) continue;
            if (start >= 0 && sn[start] == sn[i])
            {
                bool clean = true;
                for (int k = start + 1; k <= i && clean; k++)
                {
                    if (onTrack[k] < 0.5 || pitRoad[k] > 0.5) clean = false;
                    else if (surface != null && surface[k] != 3) clean = false;
                    else if (t[k] <= t[k - 1] || t[k] - t[k - 1] > 0.1) clean = false;
                    else if (k != i && Math.Abs(pct[k] - pct[k - 1]) > 0.01) clean = false;
                }
                if (clean) res.Add((start, i));
            }
            start = i;
        }
        return res;
    }

    /// <summary>
    /// Corner minima of one lap from the real speed: the lowest point between two speed peaks, at least
    /// <paramref name="drop"/> below the peak before and <paramref name="rise"/> below the peak after.
    /// </summary>
    internal static List<int> CornerMinima(double[] v, int a, int b, double drop, double rise)
    {
        var res = new List<int>();
        int i = a;
        double peak = v[a];
        int minAt = -1;
        double min = double.MaxValue;
        for (; i <= b; i++)
        {
            if (minAt < 0)
            {
                if (v[i] > peak) peak = v[i];
                else if (peak - v[i] >= drop) { minAt = i; min = v[i]; }
            }
            else
            {
                if (v[i] < min) { min = v[i]; minAt = i; }
                else if (v[i] - min >= rise)
                {
                    res.Add(minAt);
                    minAt = -1;
                    peak = v[i];
                }
            }
        }
        return res;
    }

    [Fact]
    public void Lap_distance_speed_versus_real_speed_at_corner_minima()
    {
        string dir = TrackMapRealDataTests.TelemetryDirectory();
        if (!Directory.Exists(dir))
        {
            _out.WriteLine("SKIPPED (not a failure): no iRacing telemetry folder on this machine");
            return;
        }
        var files = Directory.EnumerateFiles(dir, "*.ibt").Select(p => new FileInfo(p))
            .Where(f => f.Length is >= MinBytes and <= MaxBytes).OrderByDescending(f => f.Length).ToList();

        var err = new List<double>();      // km/h: lap-distance minimum − real minimum
        var slowErr = new List<double>();  // corners slower than 100 km/h
        int filesUsed = 0, laps = 0, unreadable = 0;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        foreach (var fi in files)
        {
            if (sw.Elapsed.TotalSeconds > 90 || laps > 3000) break;
            IbtFile ibt;
            try { ibt = IbtFile.Open(fi.FullName); }
            catch (Exception ex) when (ex is InvalidDataException or IOException) { unreadable++; continue; }
            using var _ = ibt;
            double len = TrackLengthMeters(ibt.ReadSessionInfo());
            if (double.IsNaN(len) || len < 400) continue;
            var c = ibt.ReadColumns("SessionTime", "SessionNum", "Lap", "LapDistPct", "Speed", "IsOnTrack", "OnPitRoad", "PlayerTrackSurface");
            var t = c["SessionTime"]; var sn = c["SessionNum"]; var lap = c["Lap"]; var pct = c["LapDistPct"];
            var v = c["Speed"]; var onTrack = c["IsOnTrack"]; var pitRoad = c["OnPitRoad"];
            if (t == null || sn == null || lap == null || pct == null || v == null || onTrack == null || pitRoad == null) continue;
            filesUsed++;
            foreach (var (a, b) in CleanLaps(t, sn, lap, pct, onTrack, pitRoad, c["PlayerTrackSurface"]))
            {
                laps++;
                // Speed from lap distance, as it would be computed for another car: centred over 3 frames
                foreach (int m in CornerMinima(v, a, b, drop: 5, rise: 3))
                {
                    int lo = Math.Max(a + 2, m - 60), hi = Math.Min(b - 2, m + 60);
                    double realMin = double.MaxValue, distMin = double.MaxValue;
                    for (int k = lo; k <= hi; k++)
                    {
                        realMin = Math.Min(realMin, v[k]);
                        double dp = pct[k + 1] - pct[k - 1];
                        if (dp < -0.5) dp += 1;
                        double dt = t[k + 1] - t[k - 1];
                        if (dt > 0) distMin = Math.Min(distMin, dp * len / dt);
                    }
                    double e = (distMin - realMin) * 3.6;
                    err.Add(e);
                    if (realMin * 3.6 < 100) slowErr.Add(e);
                }
            }
        }
        double P(List<double> x, double q) { if (x.Count == 0) return double.NaN; var s = x.OrderBy(y => y).ToList(); return s[(int)Math.Min(s.Count - 1, Math.Floor(q * s.Count))]; }
        double Share(List<double> x, double lim) => x.Count == 0 ? double.NaN : x.Count(y => Math.Abs(y) > lim) / (double)x.Count;
        _out.WriteLine($"files {filesUsed} (unreadable {unreadable}), clean laps {laps}, corners {err.Count} (slower than 100 km/h: {slowErr.Count}), {sw.Elapsed.TotalSeconds:0} s");
        _out.WriteLine($"lap-distance min − real min, km/h: median {P(err, 0.5):0.0}, p10 {P(err, 0.1):0.0}, p90 {P(err, 0.9):0.0}; |error| > 2 km/h: {Share(err, 2):P0}, > 5 km/h: {Share(err, 5):P0}");
        _out.WriteLine($"corners slower than 100 km/h: median {P(slowErr, 0.5):0.0}, p10 {P(slowErr, 0.1):0.0}, p90 {P(slowErr, 0.9):0.0}; |error| > 2 km/h: {Share(slowErr, 2):P0}, > 5 km/h: {Share(slowErr, 5):P0}");
        if (err.Count < 200)
        {
            _out.WriteLine("INCONCLUSIVE: fewer than 200 corners");
            return;
        }
        // The decision this measurement supports: lap-distance speed is not the car's speed at a corner minimum.
        // If this ever stops holding, opponents' corner speeds could be shown again (as estimates).
        Assert.True(Share(err, 2) > 0.2, "lap-distance corner speed matched the real speed within 2 km/h at more than 80 % of corners");
    }

    /// <summary>
    /// The production tracker fed frame by frame with the real channels. Each comparable pass it reports must be the
    /// real lowest Speed since the previous corner was finished — computed here from the raw channel. A difference
    /// means the corner's stretch (taken from the reference lap) missed where this lap was really slowest.
    /// </summary>
    [Fact]
    public void Tracker_corner_minimums_on_real_laps_are_the_real_minimums()
    {
        string dir = TrackMapRealDataTests.TelemetryDirectory();
        if (!Directory.Exists(dir))
        {
            _out.WriteLine("SKIPPED (not a failure): no iRacing telemetry folder on this machine");
            return;
        }
        var files = Directory.EnumerateFiles(dir, "*.ibt").Select(p => new FileInfo(p))
            .Where(f => f.Length is >= MinBytes and <= MaxBytes).OrderByDescending(f => f.Length).ToList();
        const long yellowMask = 0x8 | 0x100 | 0x4000 | 0x8000;
        int filesUsed = 0, withReference = 0, passes = 0, exact = 0, notComparable = 0, refChanges = 0;
        int captured = 0, justOutside = 0, betweenCorners = 0, uncleanSegment = 0;
        var cornerCounts = new List<int>();
        var misses = new List<double>();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        foreach (var fi in files)
        {
            if (sw.Elapsed.TotalSeconds > 120) break;
            IbtFile ibt;
            try { ibt = IbtFile.Open(fi.FullName); }
            catch (Exception ex) when (ex is InvalidDataException or IOException) { continue; }
            using var _ = ibt;
            double len = TrackLengthMeters(ibt.ReadSessionInfo());
            if (double.IsNaN(len) || len < 400) continue;
            var c = ibt.ReadColumns("SessionTime", "LapDistPct", "Speed", "IsOnTrack", "OnPitRoad", "PlayerTrackSurface", "SessionFlags", "IsReplayPlaying");
            var t = c["SessionTime"]; var pct = c["LapDistPct"]; var v = c["Speed"]; var onTrack = c["IsOnTrack"];
            var pitRoad = c["OnPitRoad"]; var surf = c["PlayerTrackSurface"]; var fl = c["SessionFlags"];
            if (t == null || pct == null || v == null || onTrack == null || pitRoad == null || surf == null || fl == null) continue;
            filesUsed++;
            var tr = new CornerSpeedTracker();
            int segStart = -1;
            (string, float)? prevKey = null;
            double refTime = double.PositiveInfinity;
            for (int i = 0; i < t.Length; i++)
            {
                bool driving = onTrack[i] > 0.5;
                bool clean = surf[i] == 3 && pitRoad[i] < 0.5 && ((long)fl[i] & yellowMask) == 0;
                var list = tr.Update(t[i], (float)pct[i], (float)v[i], driving, clean, (float)len);
                if (tr.ReferenceLapSeconds != refTime)
                {
                    // New reference: corners found again, labels may move — start the comparison afresh
                    if (!double.IsPositiveInfinity(refTime)) refChanges++;
                    refTime = tr.ReferenceLapSeconds;
                    segStart = -1;
                    prevKey = null;
                }
                if (!driving || i > 0 && (t[i] - t[i - 1] > 0.5 || t[i] <= t[i - 1])) { segStart = -1; prevKey = null; continue; }
                var head = list.FirstOrDefault(r => !r.IsLiveCorner);
                (string, float)? key = head == null ? null : (head.Label, head.PlayerMinMs);
                if (key != null && key != prevKey)
                {
                    if (segStart >= 0 && prevKey != null)
                    {
                        if (!head!.Comparable) notComparable++;
                        else
                        {
                            // 1) The tracker's own claim: the lowest Speed inside the corner's stretch during this pass
                            var w = tr.CornerStretches.First(x => x.Label == head.Label);
                            int nb = tr.BinCount;
                            bool In(double p)
                            {
                                int b = tr.BinOfPct((float)p);
                                return w.Start <= w.End ? b >= w.Start && b <= w.End : b >= w.Start || b <= w.End;
                            }
                            double windowMin = double.MaxValue, segMin = double.MaxValue;
                            int segMinAt = -1;
                            bool segClean = true;
                            // Judge from the top speed of the approach: before it the car was still leaving the last corner
                            int topAt = segStart + 1;
                            for (int k = segStart + 1; k <= i; k++)
                            {
                                if (In(pct[k])) break;
                                if (v[k] > v[topAt]) topAt = k;
                            }
                            // From the frame that ended the previous pass: it can already lie in this corner's stretch
                            for (int k = segStart; k <= i; k++)
                            {
                                if (In(pct[k])) windowMin = Math.Min(windowMin, v[k]);
                                if (k >= topAt && v[k] < segMin) { segMin = v[k]; segMinAt = k; }
                                if (!(surf[k] == 3 && pitRoad[k] < 0.5 && ((long)fl[k] & yellowMask) == 0)) segClean = false;
                            }
                            passes++;
                            double diff = head.PlayerMinMs - windowMin;
                            if (Math.Abs(diff) < 0.01) exact++;
                            else misses.Add(diff * 3.6);
                            // 2) Was this lap's slowest point since the previous corner inside the stretch?
                            if (!segClean) uncleanSegment++;
                            else if (Math.Abs(segMin - windowMin) < 0.01) captured++;
                            else
                            {
                                int b = tr.BinOfPct((float)pct[segMinAt]);
                                double before = ((w.Start - b) % nb + nb) % nb * CornerSpeedTracker.BinMeters;
                                double after = ((b - w.End) % nb + nb) % nb * CornerSpeedTracker.BinMeters;
                                if (Math.Min(before, after) <= 50) justOutside++; else betweenCorners++;
                            }
                        }
                    }
                    segStart = i;
                }
                prevKey = key;
            }
            if (tr.CornerCount > 0) { withReference++; cornerCounts.Add(tr.CornerCount); }
        }
        cornerCounts.Sort();
        misses.Sort();
        _out.WriteLine($"files {filesUsed}, with a reference lap {withReference}, reference changes {refChanges}, corners per track median {(cornerCounts.Count > 0 ? cornerCounts[cornerCounts.Count / 2] : 0)}, {sw.Elapsed.TotalSeconds:0} s");
        _out.WriteLine($"comparable passes {passes}: reported = real lowest Speed in its stretch {exact} ({(passes > 0 ? exact / (double)passes : 0):P1}); not comparable {notComparable}");
        if (misses.Count > 0)
            _out.WriteLine($"  differences, km/h (reported − real): median {misses[misses.Count / 2]:0.0}, max {misses[^1]:0.0}, min {misses[0]:0.0}");
        int judged = captured + justOutside + betweenCorners;
        _out.WriteLine($"lap's slowest point since the previous corner: in the stretch {captured}, within 50 m outside it {justOutside} ({(judged > 0 ? justOutside / (double)judged : 0):P1}), elsewhere on the approach {betweenCorners}; segments with pit/off-track/yellow {uncleanSegment}");
        if (passes < 500)
        {
            _out.WriteLine("INCONCLUSIVE: fewer than 500 comparable passes");
            return;
        }
        Assert.Equal(passes, exact);
        Assert.True(justOutside <= judged * 0.02, $"{justOutside} of {judged} passes had their slowest point just outside the corner stretch");
    }
}
