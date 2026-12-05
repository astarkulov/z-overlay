using System.Globalization;
using System.IO;
using ApexHUD.Core.Diagnostics;
using ApexHUD.Core.Telemetry;
using ApexHUD.Core.Telemetry.TrackMap;
using ApexHUD.Tests.Support;
using Xunit.Abstractions;

namespace ApexHUD.Tests;

/// <summary>
/// Validates the learned track map against GPS on the user's own iRacing disk telemetry (*.ibt, read in place,
/// never copied; file names and session info are never printed). For each track the largest recordings are
/// replayed through <see cref="TrackMapRecorder"/> exactly as live (production options; Speed, YawNorth,
/// VelocityX/Y, Pitch), and an independent reference is built from the Lat/Lon/Alt channels of the very same
/// laps (WGS84 → local east/north tangent plane; no dead reckoning, no closure correction). Map and reference are
/// compared bin by bin after the best rigid alignment (rotation + translation; no scale, no mirror).
/// Runs only where the telemetry folder exists (APEXHUD_IBT_DIR, else Documents\iRacing\telemetry); elsewhere
/// every case returns early and says so in its output.
/// </summary>
[Trait("Category", "RealData")]
public class TrackMapRealDataTests
{
    // --- Tolerances, chosen from measurements: 13 tracks, 1.9–24.2 km laps, 1–3 recordings each ---
    // Production inputs, averaged map vs GPS: RMS 0.08–0.48 m on 1.9–13.6 km laps and 0.55–0.77 m on the 24 km
    // Nürburgring combined (≤ 0.006 % of the lap on road courses, 0.02 % but < 0.5 m on the Charlotte oval).
    // The error grows with lap length (heading noise integrates), so the bound is relative, 0.01 % of the lap,
    // with a 1 m floor: at least twice every measured value. Worst single point measured: 1.44 m (Nürburgring).
    private const double MapRmsRatio = 0.0001, MapRmsFloor = 1.0;
    private const double MapMaxRatio = 0.0002, MapMaxFloor = 2.0;
    // YawNorth is an absolute heading: no map came out turned by more than 0.12° (Charlotte); a mirrored map is
    // off by hundreds of metres.
    private const double MaxRotationDegrees = 0.3;
    // Every single clean lap on its own (before averaging) vs its own GPS lap: ≤ 1.15 m on road courses,
    // up to 1.9 m on the Charlotte oval.
    private const double LapRmsRatio = 0.0002, LapRmsFloor = 3.0;
    // Without Pitch (Speed is 3-D, so hills stretch the outline): up to 0.92 m (Road Atlanta, 0.023 %) and
    // 4.3 m on the Nürburgring (0.018 %); flat tracks are unaffected.
    private const double NoPitchRmsRatio = 0.0004, NoPitchRmsFloor = 2.0;
    // Heading only (neither VelocityX/Y nor Pitch): the slip angle is ignored, 1.8–5.2 m measured (up to 0.18 %
    // on the Charlotte oval, where that map is also turned by 1.6°).
    private const double HeadingRmsRatio = 0.0015, HeadingRmsFloor = 6.0;

    private const int FilesPerTrack = 2;
    private const int MaxAttemptsPerTrack = 4;
    private const long MinBytes = 3_000_000, MaxBytes = 150_000_000;

    private static readonly string[] RequiredChannels =
        { "SessionTime", "LapDistPct", "Lap", "Speed", "YawNorth", "PlayerTrackSurface", "IsOnTrack", "Lat", "Lon" };

    private readonly ITestOutputHelper _out;

    public TrackMapRealDataTests(ITestOutputHelper output)
    {
        _out = output;
        Log.FilePath = null;
    }

    public static TheoryData<string, string> Tracks => new()
    {
        { "spa", "Spa" },
        { "lemans", "Le Mans" },
        { "silverstone", "Silverstone" },
        { "suzuka", "Suzuka" },
    };

    internal static string TelemetryDirectory()
    {
        string? env = Environment.GetEnvironmentVariable("APEXHUD_IBT_DIR");
        if (!string.IsNullOrWhiteSpace(env)) return env;
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "iRacing", "telemetry");
    }

    /// <summary>A map learned from one input set, compared with the GPS average of the very laps it used.</summary>
    private sealed record Variant(TrackMapData Map, RigidFit Fit, RigidFit Mirrored);

    private sealed record Evaluation(
        string? Skip,
        double TrackLength = 0,
        Variant? Production = null,
        Variant? NoPitch = null,
        Variant? HeadingOnly = null,
        IReadOnlyList<RigidFit>? Laps = null,
        int Accepted = 0,
        string Rejections = "",
        bool HasPitch = false);

    [Theory]
    [MemberData(nameof(Tracks))]
    public void Learned_map_matches_gps_on_real_laps(string key, string label)
    {
        string dir = TelemetryDirectory();
        if (!Directory.Exists(dir))
        {
            _out.WriteLine($"SKIPPED (not a failure): no iRacing telemetry folder at {dir}. Set APEXHUD_IBT_DIR to run the real-data validation.");
            return;
        }
        var files = new DirectoryInfo(dir).EnumerateFiles("*.ibt")
            .Where(f => f.Name.Contains(key, StringComparison.OrdinalIgnoreCase) && f.Length is >= MinBytes and <= MaxBytes)
            .OrderByDescending(f => f.Length).ThenBy(f => f.Name, StringComparer.Ordinal)
            .Take(MaxAttemptsPerTrack)
            .ToList();
        if (files.Count == 0)
        {
            _out.WriteLine($"SKIPPED (not a failure): no {label} recording of 3–150 MB in the telemetry folder.");
            return;
        }

        var failures = new List<string>();
        int evaluated = 0, attempt = 0;
        foreach (var file in files)
        {
            if (evaluated >= FilesPerTrack) break;
            attempt++;
            Evaluation e;
            try
            {
                e = Evaluate(file.FullName);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                _out.WriteLine($"{label} recording {attempt}: unreadable ({ex.GetType().Name})");
                continue;
            }
            if (e.Skip != null)
            {
                _out.WriteLine($"{label} recording {attempt} ({file.Length / 1_000_000} MB): not evaluated, {e.Skip}");
                continue;
            }
            evaluated++;
            Report(label, attempt, e, failures);
        }

        Assert.True(evaluated > 0, $"{label}: {files.Count} recording(s) found but none produced a map with a GPS reference");
        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

    private void Report(string label, int attempt, Evaluation e, List<string> failures)
    {
        var inv = CultureInfo.InvariantCulture;
        double len = e.TrackLength;
        double rmsBound = Math.Max(MapRmsFloor, MapRmsRatio * len);
        double maxBound = Math.Max(MapMaxFloor, MapMaxRatio * len);
        double lapBound = Math.Max(LapRmsFloor, LapRmsRatio * len);
        double noPitchBound = Math.Max(NoPitchRmsFloor, NoPitchRmsRatio * len);
        double headingBound = Math.Max(HeadingRmsFloor, HeadingRmsRatio * len);
        var p = e.Production!;
        var f = p.Fit;
        var q = p.Map.Quality;
        var laps = e.Laps ?? Array.Empty<RigidFit>();
        string who = $"{label} recording {attempt}";

        _out.WriteLine(string.Format(inv,
            "{0} (recording {1}): RMS {2:0.00} m, max {3:0.00} m over a {4:0} m lap ({5:0.0000} % of the lap; bounds {6:0.00} / {7:0.00} m), " +
            "rotation {8:+0.000;-0.000}°, scale {9:0.00000}, {10} laps averaged, mirrored RMS {11:0} m{12}",
            label, attempt, f.RmsMeters, f.MaxMeters, len, f.RmsMeters / len * 100, rmsBound, maxBound,
            f.RotationDegrees, f.BestScale, q.LapsUsed, p.Mirrored.RmsMeters, e.HasPitch ? "" : " (no Pitch channel)"));
        _out.WriteLine(string.Format(inv,
            "    map quality: closure {0:0.00} m ({1:0.000} %), driven length {2:0.0} m ({3:0.00} % of the session length), lap spread {4:0.00} m",
            q.ClosureErrorMeters, q.ClosureErrorRatio * 100, q.LapLengthMeters, q.LapLengthMeters / len * 100, q.LapSpreadMeters));
        if (laps.Count > 0)
        {
            var rms = laps.Select(l => l.RmsMeters).OrderBy(v => v).ToList();
            _out.WriteLine(string.Format(inv,
                "    single clean laps vs their own GPS lap: {0} laps, RMS median {1:0.00} m, worst {2:0.00} m (bound {3:0.00} m), worst max {4:0.00} m, worst rotation {5:0.000}°",
                laps.Count, rms[rms.Count / 2], rms[^1], lapBound, laps.Max(l => l.MaxMeters), laps.Max(l => Math.Abs(l.RotationDegrees))));
        }
        _out.WriteLine($"    laps: {e.Accepted} accepted (all-laps run); rejected: {(e.Rejections.Length == 0 ? "none" : e.Rejections)}");
        ReportVariant("without Pitch", e.NoPitch, noPitchBound, who, failures);
        ReportVariant("heading only (no VelocityX/Y, no Pitch)", e.HeadingOnly, headingBound, who, failures);

        if (!(f.RmsMeters <= rmsBound)) failures.Add($"{who}: map RMS {f.RmsMeters:0.00} m > {rmsBound:0.00} m");
        if (!(f.MaxMeters <= maxBound)) failures.Add($"{who}: map max error {f.MaxMeters:0.00} m > {maxBound:0.00} m");
        if (!(Math.Abs(f.RotationDegrees) <= MaxRotationDegrees)) failures.Add($"{who}: map turned by {f.RotationDegrees:0.000}°");
        if (!(p.Mirrored.RmsMeters > 10 * f.RmsMeters)) failures.Add($"{who}: mirrored map fits about as well ({p.Mirrored.RmsMeters:0.0} m)");
        foreach (var l in laps.Where(l => !(l.RmsMeters <= lapBound)))
            failures.Add($"{who}: a single lap has RMS {l.RmsMeters:0.00} m > {lapBound:0.00} m");
    }

    private void ReportVariant(string name, Variant? v, double bound, string who, List<string> failures)
    {
        if (v == null)
        {
            _out.WriteLine($"    {name}: no map (no lap passed the checks)");
            return;
        }
        _out.WriteLine(string.Format(CultureInfo.InvariantCulture,
            "    {0}: RMS {1:0.00} m, max {2:0.00} m, rotation {3:+0.000;-0.000}°, scale {4:0.00000} (bound {5:0.00} m)",
            name, v.Fit.RmsMeters, v.Fit.MaxMeters, v.Fit.RotationDegrees, v.Fit.BestScale, bound));
        if (!(v.Fit.RmsMeters <= bound)) failures.Add($"{who}: {name} map RMS {v.Fit.RmsMeters:0.00} m > {bound:0.00} m");
    }

    private static Evaluation Evaluate(string path)
    {
        using var ibt = IbtFile.Open(path);
        var meta = IRacingYamlParser.Parse(ibt.ReadSessionInfo());
        var c = ibt.ReadColumns("SessionTime", "LapDistPct", "Lap", "Speed", "YawNorth", "VelocityX", "VelocityY", "Pitch",
            "OnPitRoad", "PlayerTrackSurface", "IsOnTrack", "PlayerCarTowTime", "Lat", "Lon", "Alt");
        var missing = RequiredChannels.Where(n => c[n] == null).ToList();
        if (missing.Count > 0) return new Evaluation("missing channels: " + string.Join(", ", missing));
        double len = meta.TrackLengthMeters;
        if (!(len > 0)) return new Evaluation("no track length in the session info");

        var t = c["SessionTime"]!;
        var pct = c["LapDistPct"]!;
        var lap = c["Lap"]!;
        var speed = c["Speed"]!;
        var yaw = c["YawNorth"]!;
        var vx = c["VelocityX"];
        var vy = c["VelocityY"];
        var pitch = c["Pitch"];
        var pit = c["OnPitRoad"];
        var surface = c["PlayerTrackSurface"]!;
        var onTrack = c["IsOnTrack"]!;
        var tow = c["PlayerCarTowTime"];
        var lat = c["Lat"]!;
        var lon = c["Lon"]!;
        var alt = c["Alt"];

        int trackId = meta.TrackId > 0 ? meta.TrackId : 1;
        string config = meta.TrackConfigName;
        var production = new TrackMapRecorder(trackId, config, len);
        var noPitch = new TrackMapRecorder(trackId, config, len);
        var headingOnly = new TrackMapRecorder(trackId, config, len);
        var allLaps = new TrackMapRecorder(trackId, config, len,
            options: new TrackMapRecorderOptions { TargetLaps = int.MaxValue, MaxStoredLaps = 400 });
        var gps = new GpsLapCollector(TrackMapData.DefaultBins, alt != null ? GpsProjection.Wgs84EnuWithAltitude : GpsProjection.Wgs84Enu);
        var lapFits = new List<RigidFit>();
        var rejected = new Dictionary<TrackMapRejectReason, int>();

        for (int i = 0; i < t.Length; i++)
        {
            var s = new TrackMapSample
            {
                SessionTime = t[i],
                LapDistPct = (float)pct[i],
                Lap = (int)lap[i],
                Speed = (float)speed[i],
                YawNorth = (float)yaw[i],
                VelocityX = vx != null ? (float)vx[i] : float.NaN,
                VelocityY = vy != null ? (float)vy[i] : float.NaN,
                Pitch = pitch != null ? (float)pitch[i] : float.NaN,
                OnPitRoad = pit != null && pit[i] != 0,
                TrackSurface = (int)surface[i],
                IsOnTrack = onTrack[i] != 0,
                TowTime = tow != null ? (float)tow[i] : 0f
            };
            production.Add(s);
            noPitch.Add(s with { Pitch = float.NaN });
            headingOnly.Add(s with { VelocityX = float.NaN, VelocityY = float.NaN, Pitch = float.NaN });
            var outcome = allLaps.Add(s);
            var gpsLap = gps.Add(t[i], pct[i], lat[i], lon[i], alt != null ? alt[i] : 0);
            if (outcome == TrackMapLapOutcome.None) continue;

            var result = allLaps.LastResult;
            if (outcome == TrackMapLapOutcome.Rejected)
                rejected[result.Reason] = rejected.GetValueOrDefault(result.Reason) + 1;
            // Every lap that passed the per-lap checks (accepted, or outvoted by the consensus) vs its own GPS lap
            bool clean = outcome == TrackMapLapOutcome.Accepted || result.Reason == TrackMapRejectReason.InconsistentWithMap;
            if (clean && gpsLap != null && allLaps.LastLapPoints != null)
                lapFits.Add(Procrustes2D.Fit(allLaps.LastLapPoints, gpsLap));
        }

        var main = Compare(production, gps);
        if (main == null)
            return new Evaluation(production.Map == null ? $"no clean lap ({Describe(rejected)})" : "no GPS reference for the laps used");
        return new Evaluation(null, len, main, Compare(noPitch, gps), Compare(headingOnly, gps),
            lapFits, allLaps.LapsAccepted, Describe(rejected), pitch != null);
    }

    private static Variant? Compare(TrackMapRecorder rec, GpsLapCollector gps)
    {
        if (rec.Map is not { } map || gps.Average(rec.UsedLaps) is not { } reference) return null;
        return new Variant(map, Procrustes2D.Fit(map.Points, reference), Procrustes2D.Fit(Procrustes2D.Mirror(map.Points), reference));
    }

    private static string Describe(Dictionary<TrackMapRejectReason, int> reasons)
        => string.Join(", ", reasons.OrderByDescending(kv => kv.Value).Select(kv => $"{kv.Key} {kv.Value}"));
}
