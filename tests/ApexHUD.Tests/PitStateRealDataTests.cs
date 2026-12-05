using System.IO;
using ApexHUD.Core.Diagnostics;
using ApexHUD.Core.Telemetry;
using ApexHUD.Core.Telemetry.Engines;
using ApexHUD.Tests.Support;
using Xunit;
using Xunit.Abstractions;

namespace ApexHUD.Tests;

/// <summary>
/// Replays the player's own pit activity from the user's iRacing disk telemetry (*.ibt, read in place, never copied;
/// file names and session info are never printed) through <see cref="PitStateTracker"/> twice:
/// <list type="bullet">
/// <item>Surface only (PlayerTrackSurface, OnPitRoad, Lap, LapDistPct) — exactly what every other car gets live.
/// Its box phase is checked against PlayerCarInPitStall, a channel it never sees.</item>
/// <item>As the player is fed live (plus IsInGarage, PitstopActive, PlayerCarTowTime, PlayerCarInPitStall).</item>
/// </list>
/// For both, every counted stop must be confirmed by Speed (also never fed): standing still for the last second
/// before it was counted, and driving at racing speed before the car entered pit road.
/// Runs only where the telemetry folder exists (APEXHUD_IBT_DIR, else Documents\iRacing\telemetry).
/// </summary>
[Trait("Category", "RealData")]
public class PitStateRealDataTests
{
    private static readonly string[] Needed =
        { "SessionTime", "PlayerTrackSurface", "OnPitRoad", "PlayerCarInPitStall", "Speed", "Lap", "LapDistPct" };
    private static readonly string[] Optional = { "PitstopActive", "PlayerCarTowTime", "IsInGarage" };
    private const int MaxFiles = 80;
    private const long MinBytes = 1_000_000, MaxBytes = 200_000_000;

    private readonly ITestOutputHelper _out;

    public PitStateRealDataTests(ITestOutputHelper output)
    {
        _out = output;
        Log.FilePath = null;
    }

    private sealed class Tally
    {
        public long Frames, SdkStallNotInBox, BoxNotSdkStall;
        public int Stops, StopsNotStill, StopsNotDrivenIn, DriveThroughs, DriveThroughsWithStandstill, Tows;
        public readonly Dictionary<string, long> Kinds = new();
    }

    [Fact]
    public void Player_pit_phases_and_stops_agree_with_channels_the_tracker_does_not_use()
    {
        string dir = TrackMapRealDataTests.TelemetryDirectory();
        if (!Directory.Exists(dir))
        {
            _out.WriteLine("SKIPPED (not a failure): no iRacing telemetry folder on this machine");
            return;
        }
        var files = Directory.EnumerateFiles(dir, "*.ibt")
            .Select(p => new FileInfo(p))
            .Where(f => f.Length is >= MinBytes and <= MaxBytes)
            .OrderByDescending(f => f.Length)
            .Take(MaxFiles)
            .ToList();

        var surfaceOnly = new Tally();
        var asLive = new Tally();
        int used = 0, unreadable = 0, missing = 0, towEpisodes = 0;

        foreach (var file in files)
        {
            IbtFile ibt;
            try { ibt = IbtFile.Open(file.FullName); }
            catch (Exception ex) when (ex is InvalidDataException or IOException) { unreadable++; continue; }
            using (ibt)
            {
                if (!Needed.All(ibt.Has)) { missing++; continue; }
                double trackMeters = 0;
                try { trackMeters = IRacingYamlParser.Parse(ibt.ReadSessionInfo()).TrackLengthMeters; } catch { /* unknown length */ }
                var c = ibt.ReadColumns(Needed.Concat(Optional).ToArray());
                used++;
                Replay(c, trackMeters, live: false, surfaceOnly);
                Replay(c, trackMeters, live: true, asLive);
                double[]? tow = c["PlayerCarTowTime"];
                if (tow != null)
                    for (int k = 1; k < tow.Length; k++)
                        if (tow[k] > 0 && tow[k - 1] <= 0) towEpisodes++;
            }
        }

        _out.WriteLine($"files used {used} (unreadable {unreadable}, missing channels {missing}); tow-timer episodes {towEpisodes}");
        Report("surface only", surfaceOnly);
        Report("as live", asLive);

        if (used == 0)
        {
            _out.WriteLine("SKIPPED (not a failure): no file had the pit channels");
            return;
        }
        // In the stall per the SDK => the surface-only tracker puts the car in its box (Tow / garage transitions aside)
        Assert.True(surfaceOnly.SdkStallNotInBox <= surfaceOnly.Frames / 10_000,
            $"PlayerCarInPitStall without a box phase on {surfaceOnly.SdkStallNotInBox} of {surfaceOnly.Frames} frames");
        foreach (var t in new[] { surfaceOnly, asLive })
        {
            Assert.Equal(0, t.StopsNotStill);
            Assert.Equal(0, t.StopsNotDrivenIn);
        }
        Assert.True(asLive.Tows >= towEpisodes, "every tow-timer episode must be counted as a tow or reset");
    }

    private void Report(string name, Tally t)
    {
        _out.WriteLine($"[{name}] frames {t.Frames:N0}: SDK in stall but no box phase {t.SdkStallNotInBox}; box phase while the SDK says not in stall {t.BoxNotSdkStall} ({(t.Frames == 0 ? 0 : t.BoxNotSdkStall * 100.0 / t.Frames):0.000} %)");
        _out.WriteLine($"[{name}] stops {t.Stops} (not still {t.StopsNotStill}, not driven in {t.StopsNotDrivenIn}); drive-throughs {t.DriveThroughs} (standstill on pit road {t.DriveThroughsWithStandstill}); tows/resets {t.Tows}");
        foreach (var kv in t.Kinds.OrderByDescending(kv => kv.Value).Take(8))
            _out.WriteLine($"[{name}]   {kv.Value,8}: {kv.Key}");
    }

    private static void Replay(Dictionary<string, double[]?> c, double trackMeters, bool live, Tally tally)
    {
        double[] t = c["SessionTime"]!, surface = c["PlayerTrackSurface"]!, pitRoad = c["OnPitRoad"]!;
        double[] inStall = c["PlayerCarInPitStall"]!, speed = c["Speed"]!, lap = c["Lap"]!, pct = c["LapDistPct"]!;
        double[]? service = c["PitstopActive"], tow = c["PlayerCarTowTime"], garage = c["IsInGarage"];

        var tracker = new PitStateTracker();
        var s = new int[1];
        var p = new bool[1];
        var l = new int[1];
        var d = new float[1];
        int prevStops = 0, prevDrive = 0, prevTows = 0;
        bool prevInPits = false;
        double visitMinSpeed = double.MaxValue, maxSpeedBeforeVisit = 0, longestStill = 0, stillStart = double.NaN;
        int stillSurfaces = 0;
        bool stallSeen = false;
        var recent = new Queue<(double T, double V)>();

        for (int k = 0; k < t.Length; k++)
        {
            s[0] = (int)surface[k];
            p[0] = pitRoad[k] != 0;
            l[0] = (int)lap[k];
            d[0] = (float)pct[k];
            var inputs = live
                ? new PlayerPitInputs(0, garage != null && garage[k] != 0, service != null && service[k] != 0,
                    tow != null ? (float)tow[k] : 0f, inStall[k] != 0)
                : new PlayerPitInputs(-1, false, false, 0f);
            tracker.Update(t[k], s, p, l, d, trackMeters, inputs);

            recent.Enqueue((t[k], speed[k]));
            while (recent.Count > 0 && (recent.Peek().T < t[k] - 120 || recent.Peek().T > t[k]))
                recent.Dequeue();

            var phase = tracker.Phase(0);
            bool box = phase is PitPhase.PitStall or PitPhase.PitService or PitPhase.Tow;
            bool sdkStall = inStall[k] != 0;
            tally.Frames++;
            if (sdkStall && !box && !(garage != null && garage[k] != 0) && surface[k] >= 0)
            {
                tally.SdkStallNotInBox++;
                string key = $"SDK stall, phase={phase} surface={s[0]} pitRoad={p[0]} moving={(speed[k] > 0.5 ? 1 : 0)}";
                tally.Kinds[key] = tally.Kinds.GetValueOrDefault(key) + 1;
            }
            if (!sdkStall && phase is PitPhase.PitStall or PitPhase.PitService) tally.BoxNotSdkStall++;

            bool inPits = tracker.InPits(0);
            if (inPits && !prevInPits)
            {
                visitMinSpeed = double.MaxValue;
                maxSpeedBeforeVisit = recent.Count == 0 ? 0 : recent.Max(x => x.V);
                longestStill = 0;
                stillStart = double.NaN;
                stillSurfaces = 0;
                stallSeen = false;
            }
            if (inPits)
            {
                visitMinSpeed = Math.Min(visitMinSpeed, speed[k]);
                stallSeen |= sdkStall;
                if (speed[k] < 0.3)
                {
                    if (double.IsNaN(stillStart)) stillStart = t[k];
                    longestStill = Math.Max(longestStill, t[k] - stillStart);
                    stillSurfaces |= 1 << (s[0] + 1);
                }
                else stillStart = double.NaN;
            }

            if (tracker.Stops(0) > prevStops)
            {
                tally.Stops++;
                // A real stop reaches a standstill (Speed is never fed to the tracker)
                double minLastSecond = recent.Where(x => x.T >= t[k] - 1.0).Min(x => x.V);
                if (minLastSecond > 0.3) tally.StopsNotStill++;
                if (maxSpeedBeforeVisit < 15) tally.StopsNotDrivenIn++;
            }
            if (tracker.DriveThroughs(0) > prevDrive)
            {
                tally.DriveThroughs++;
                if (visitMinSpeed < 0.3)
                {
                    tally.DriveThroughsWithStandstill++;
                    string key = $"drive-through with standstill: longest {longestStill:0.0} s, surfaces mask {stillSurfaces}, SDK stall seen {stallSeen}";
                    tally.Kinds[key] = tally.Kinds.GetValueOrDefault(key) + 1;
                }
            }
            if (tracker.TowsOrResets(0) > prevTows) tally.Tows++;

            prevStops = tracker.Stops(0);
            prevDrive = tracker.DriveThroughs(0);
            prevTows = tracker.TowsOrResets(0);
            prevInPits = inPits;
        }
    }
}
