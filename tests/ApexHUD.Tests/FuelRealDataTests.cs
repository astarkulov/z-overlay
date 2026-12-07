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
/// Facts about iRacing session rules that the fuel strategy depends on, measured from the user's own disk telemetry
/// (*.ibt, read in place; file names, names and session info are never printed — only aggregate numbers):
/// <list type="bullet">
/// <item>whether SessionLapsRemainEx counts the lap in progress (value when the white flag appears);</item>
/// <item>when a timed race ends relative to the clock reaching zero (white / checkered after zero);</item>
/// <item>how long the pace (formation) phase is;</item>
/// <item>real refuel flow rates, so no constant has to be assumed.</item>
/// </list>
/// Runs only where the telemetry folder exists (APEXHUD_IBT_DIR, else Documents\iRacing\telemetry). Without the folder,
/// or with no usable recording in it, the result is SKIPPED, never an empty PASSED (QA-02, DL-010).
/// </summary>
[Trait("Category", "RealData")]
public class FuelRealDataTests
{
    private const long MinBytes = 1_000_000, MaxBytes = 400_000_000;
    private const int Checkered = 0x1, White = 0x2;
    private readonly ITestOutputHelper _out;

    public FuelRealDataTests(ITestOutputHelper output)
    {
        _out = output;
        Log.FilePath = null;
    }

    internal sealed record SessionDef(int Num, string Type, int Laps, double TimeSec);

    internal static List<SessionDef> ParseSessions(string yaml)
    {
        var list = new List<SessionDef>();
        int start = yaml.IndexOf("\n Sessions:", StringComparison.Ordinal);
        if (start < 0) return list;
        var blocks = yaml[start..].Split("\n - SessionNum: ");
        foreach (var b in blocks.Skip(1))
        {
            var numM = Regex.Match(b, @"^(\d+)");
            if (!numM.Success) continue;
            int num = int.Parse(numM.Groups[1].Value, CultureInfo.InvariantCulture);
            var lapsM = Regex.Match(b, @"\n\s+SessionLaps: (\S+)");
            var timeM = Regex.Match(b, @"\n\s+SessionTime: ([0-9.]+) sec");
            var typeM = Regex.Match(b, @"\n\s+SessionType: ([^\n]+)");
            int laps = lapsM.Success && int.TryParse(lapsM.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int l) ? l : 0;
            double time = timeM.Success ? double.Parse(timeM.Groups[1].Value, CultureInfo.InvariantCulture) : 0;
            list.Add(new SessionDef(num, typeM.Success ? typeM.Groups[1].Value.Trim() : "", laps, time));
        }
        return list;
    }

    /// <summary>True when the player's lap counter increments within ±3 frames of row k (an S/F crossing).</summary>
    private static bool CrossingNear(int[] idx, double[] lap, int k)
    {
        for (int j = Math.Max(1, k - 3); j <= Math.Min(idx.Length - 1, k + 3); j++)
            if (lap[idx[j]] == lap[idx[j - 1]] + 1) return true;
        return false;
    }

    /// <summary>
    /// Fills found by this test's own reading of a recording: PitstopActive with the fuel level rising, the rate over
    /// the strictly rising part with 0.5 s dropped at each end (valve opening / closing). Fills under 2 s are skipped,
    /// and so is a fill still running when the recording ends (no live tracker could have seen it end either).
    /// </summary>
    internal static List<(double EndTime, double Rate)> RefuelFills(double[] t, double[] fuel, double[] pit)
    {
        var fills = new List<(double, double)>();
        int n = t.Length, i = 1;
        while (i < n)
        {
            if (pit[i] > 0.5 && fuel[i] > fuel[i - 1] + 1e-4)
            {
                int a = i;
                while (i < n && pit[i] > 0.5 && fuel[i] >= fuel[i - 1] - 1e-4 && t[i] >= t[i - 1]) i++;
                int b = i - 1;
                while (b > a && fuel[b] <= fuel[b - 1] + 1e-5) b--; // trim to the strictly rising part
                // Still rising (or within half a second of it) when the recording ended: the end was never seen
                if (i >= n && t[n - 1] - t[b] < 0.5) break;
                if (t[b] - t[a] > 2.0)
                {
                    int a2 = a, b2 = b;
                    while (a2 < b && t[a2] - t[a] < 0.5) a2++;
                    while (b2 > a2 && t[b] - t[b2] < 0.5) b2--;
                    if (t[b2] - t[a2] > 1.0) fills.Add((t[b], (fuel[b2] - fuel[a2]) / (t[b2] - t[a2])));
                }
            }
            i++;
        }
        return fills;
    }

    internal static double YamlNumber(string yaml, string key)
    {
        var m = Regex.Match(yaml, @"\n\s*" + Regex.Escape(key) + @": ([0-9.]+)");
        return m.Success ? double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) : double.NaN;
    }

    /// <summary>Recordings of a plausible size, largest first; none at all is SKIPPED, not an empty PASSED.</summary>
    private static List<FileInfo> UsableSizeFiles(string dir)
    {
        var files = Directory.EnumerateFiles(dir, "*.ibt").Select(p => new FileInfo(p))
            .Where(f => f.Length is >= MinBytes and <= MaxBytes).OrderByDescending(f => f.Length).ToList();
        if (files.Count == 0)
        {
            TestStatus.Skip($"no .ibt of {MinBytes / 1_000_000}-{MaxBytes / 1_000_000} MB in the telemetry folder");
        }
        return files;
    }

    [SkippableFact]
    public void Session_end_rules_and_refuel_rates_from_real_recordings()
        => CheckSessionEndRules(TrackMapRealDataTests.TelemetryDirectory());

    /// <summary>
    /// The body of <see cref="Session_end_rules_and_refuel_rates_from_real_recordings"/> on a given folder, so the
    /// honest SKIPPED on a folder without usable recordings is itself tested (<c>TestStatusTests</c>).
    /// </summary>
    internal void CheckSessionEndRules(string dir)
    {
        if (!Directory.Exists(dir))
        {
            TestStatus.Skip("no iRacing telemetry folder on this machine");
        }
        var files = UsableSizeFiles(dir);

        var remainAtWhite = new Dictionary<string, int>();
        var remainAtGreen = new Dictionary<string, int>();
        var timedFacts = new List<string>();
        var paceSeconds = new List<double>();
        var paceLaps = new List<double>();
        var refuelRates = new List<double>();
        var maxFuelPct = new Dictionary<string, int>();
        int lapRaces = 0, timedRaces = 0, lapDecreases = 0;
        int capExceeded = 0, capReached = 0, capNotReached = 0, restrictedSeenOverPhysicalHalf = 0;

        int unreadable = 0;
        int greenMatches = 0, greenMismatches = 0, timedEnds = 0, timedEndsOutOfRule = 0;
        foreach (var fi in files)
        {
            IbtFile ibt;
            // A recording iRacing is still writing is locked; an unfinished one may be malformed: skip both
            try { ibt = IbtFile.Open(fi.FullName); }
            catch (Exception ex) when (ex is InvalidDataException or IOException) { unreadable++; continue; }
            using var _ = ibt;
            string yaml = ibt.ReadSessionInfo();
            var sessions = ParseSessions(yaml);
            double pctMax = YamlNumber(yaml, "DriverCarMaxFuelPct");
            string pctKey = double.IsNaN(pctMax) ? "absent" : pctMax.ToString("0.000", CultureInfo.InvariantCulture);
            maxFuelPct[pctKey] = maxFuelPct.GetValueOrDefault(pctKey) + 1;

            var c = ibt.ReadColumns("SessionTime", "SessionNum", "SessionState", "SessionFlags", "SessionLapsRemainEx",
                "SessionTimeRemain", "Lap", "LapDistPct", "FuelLevel", "PitstopActive", "IsOnTrack", "LapLastLapTime");
            // Physical tank vs allowed maximum: the most fuel ever seen against FuelMaxLtr × MaxFuelPct
            double tankMax = YamlNumber(yaml, "DriverCarFuelMaxLtr");
            if (c["FuelLevel"] is { } fuelCol && tankMax > 1)
            {
                double frac = double.IsNaN(pctMax) ? 1 : pctMax > 1.0001 ? pctMax / 100 : pctMax;
                double cap = tankMax * frac, seen = fuelCol.Max();
                if (seen > cap * 1.005 + 0.05) capExceeded++;
                else if (seen >= cap * 0.995 - 0.05) capReached++;
                else capNotReached++;
                if (frac < 0.999) restrictedSeenOverPhysicalHalf += seen > tankMax * 0.5 + 0.1 && frac <= 0.5 ? 1 : 0;
            }

            var t = c["SessionTime"]; var sn = c["SessionNum"]; var st = c["SessionState"]; var fl = c["SessionFlags"];
            var rem = c["SessionLapsRemainEx"]; var trem = c["SessionTimeRemain"]; var lap = c["Lap"]; var pct = c["LapDistPct"];
            var fuel = c["FuelLevel"]; var pit = c["PitstopActive"]; var onTrack = c["IsOnTrack"]; var last = c["LapLastLapTime"];
            if (t == null || sn == null || st == null || fl == null || lap == null || pct == null) continue;
            int n = t.Length;

            // Lap counter going backwards inside one session (fuel history must survive this)
            for (int i = 1; i < n; i++)
                if (sn[i] == sn[i - 1] && lap[i] < lap[i - 1] && lap[i] >= 0) lapDecreases++;

            if (fuel != null && pit != null) refuelRates.AddRange(RefuelFills(t, fuel, pit).Select(x => x.Rate));

            foreach (var s in sessions.Where(s => s.Type.Equals("Race", StringComparison.OrdinalIgnoreCase)))
            {
                var idx = Enumerable.Range(0, n).Where(i => (int)sn[i] == s.Num).ToArray();
                if (idx.Length < 600) continue;
                int green = Array.FindIndex(idx, i => st[i] == 4);
                // Pace phase: time and distance in state 3 while on track
                int p0 = Array.FindIndex(idx, i => st[i] == 3 && (onTrack == null || onTrack[i] > 0.5));
                if (p0 >= 0 && green > p0)
                {
                    paceSeconds.Add(t[idx[green]] - t[idx[p0]]);
                    double dist = (lap[idx[green]] + pct[idx[green]]) - (lap[idx[p0]] + pct[idx[p0]]);
                    paceLaps.Add(dist);
                }
                int white = Array.FindIndex(idx, i => ((int)fl[i] & White) != 0 && st[i] >= 4);
                int chk = Array.FindIndex(idx, i => ((int)fl[i] & Checkered) != 0 || st[i] >= 5);
                if (s.Laps > 0)
                {
                    lapRaces++;
                    if (rem != null && green >= 0)
                    {
                        if ((int)rem[idx[green]] == s.Laps) greenMatches++; else greenMismatches++;
                        string k = $"total {s.Laps}: RemainEx at green = total{(int)rem[idx[green]] - s.Laps:+0;-0;+0}";
                        remainAtGreen[k] = remainAtGreen.GetValueOrDefault(k) + 1;
                    }
                    if (rem != null && white >= 0)
                    {
                        bool crossAtWhite = CrossingNear(idx, lap, white);
                        bool crossAtChk = chk >= 0 && CrossingNear(idx, lap, chk);
                        int change = Array.FindIndex(idx, white, i => rem[i] != rem[idx[white]]);
                        string lag = change < 0 ? "never changes" : $"changes to {(int)rem[idx[change]]} {t[idx[change]] - t[idx[white]]:0.00} s later";
                        string k = $"total {s.Laps}: at first white RemainEx = {(int)rem[idx[white]]} ({lag}), player laps completed = {(int)lap[idx[white]] - 1}, " +
                                   $"white at a player crossing = {crossAtWhite}; checkered at a player crossing = {crossAtChk}";
                        remainAtWhite[k] = remainAtWhite.GetValueOrDefault(k) + 1;
                    }
                    if (rem != null && green >= 0)
                    {
                        // Is SessionLapsRemainEx driven by the player's own line crossings or by someone else's?
                        var cr = new List<double>();
                        for (int j = 1; j < idx.Length; j++) if (lap[idx[j]] == lap[idx[j - 1]] + 1) cr.Add(t[idx[j]]);
                        int atCrossing = 0, elsewhere = 0;
                        var offs = new List<double>();
                        for (int j = green + 1; j < idx.Length; j++)
                        {
                            if (rem[idx[j]] == rem[idx[j - 1]] || st[idx[j]] != 4) continue;
                            double off = cr.Count == 0 ? double.NaN : t[idx[j]] - cr.MinBy(x => Math.Abs(x - t[idx[j]]));
                            if (Math.Abs(off) < 0.1) atCrossing++; else { elsewhere++; offs.Add(off); }
                        }
                        string k2 = $"total {s.Laps}: RemainEx changes during green: {atCrossing} at a player crossing, {elsewhere} elsewhere" +
                                    (offs.Count > 0 ? $" (offsets {string.Join(", ", offs.Take(6).Select(o => o.ToString("0.0", CultureInfo.InvariantCulture)))} s)" : "");
                        remainAtWhite[k2] = remainAtWhite.GetValueOrDefault(k2) + 1;
                    }
                }
                else if (s.TimeSec > 0 && trem != null)
                {
                    timedRaces++;
                    // Clock reaching zero: the first fall from > 0 to <= 0 after the green
                    int zero = -1;
                    for (int k = Math.Max(1, green); green >= 0 && k < idx.Length; k++)
                        if (st[idx[k]] == 4 && trem[idx[k]] <= 0 && trem[idx[k - 1]] > 0) { zero = k; break; }
                    var lapTimes = last == null ? new List<double>() : idx.Select(i => last[i]).Where(v => v > 20 && v < 900).Distinct().ToList();
                    double med = lapTimes.Count == 0 ? double.NaN : lapTimes.OrderBy(v => v).ElementAt(lapTimes.Count / 2);
                    var crossings = new List<double>();
                    for (int k = 1; k < idx.Length; k++) if (lap[idx[k]] == lap[idx[k - 1]] + 1) crossings.Add(t[idx[k]]);
                    string F(int k) => k < 0 ? "never" : zero < 0 ? "(no zero)" : $"{t[idx[k]] - t[idx[zero]]:+0.0;-0.0} s";
                    string Near(int k) => k < 0 || crossings.Count == 0 ? "" : $" [{t[idx[k]] - crossings.MinBy(x => Math.Abs(x - t[idx[k]])):+0.00;-0.00} s from a player crossing]";
                    string remW = white >= 0 && rem != null ? ((int)rem[idx[white]]).ToString(CultureInfo.InvariantCulture) : "-";
                    string tremW = white >= 0 ? $"{trem[idx[white]]:0.0}" : "-";
                    string fin = chk < 0 ? "-" : crossings.Where(x => x > t[idx[chk]] + 0.05).Select(x => $"{x - t[idx[chk]]:0.0} s").FirstOrDefault() ?? "none";
                    string lastBeforeZero = zero < 0 ? "-" : crossings.Where(x => x <= t[idx[zero]]).Select(x => $"{t[idx[zero]] - x:0.0} s").LastOrDefault() ?? "none";
                    if (zero >= 0 && chk >= 0 && !double.IsNaN(med))
                    {
                        // The overall leader (possibly a faster class) crosses within one of its laps after zero; the
                        // player's median lap bounds a leader of the same or a faster class.
                        timedEnds++;
                        double after = t[idx[chk]] - t[idx[zero]];
                        if (after < -0.5 || after > med * 1.05 + 2.0) timedEndsOutOfRule++;
                    }
                    if (white >= 0 || chk >= 0)
                        timedFacts.Add($"timed {s.TimeSec / 60:0} min, lap {med:0.0} s: player crossed {lastBeforeZero} before zero; " +
                                       $"white {F(white)}{Near(white)} (time remain {tremW}), checkered {F(chk)}{Near(chk)}, player's next crossing {fin} after checkered");
                }
            }
        }

        _out.WriteLine($"files {files.Count}, lap-limited races {lapRaces}, timed races {timedRaces}, lap counter decreases {lapDecreases}");
        _out.WriteLine($"allowed tank (FuelMaxLtr x MaxFuelPct): exceeded in {capExceeded} recordings, filled to it in {capReached}, never reached in {capNotReached}; restricted to 50% yet above half the physical tank: {restrictedSeenOverPhysicalHalf}");
        _out.WriteLine("DriverCarMaxFuelPct: " + string.Join(", ", maxFuelPct.OrderBy(k => k.Key).Select(k => $"{k.Key} ×{k.Value}")));
        foreach (var kv in remainAtGreen.OrderBy(k => k.Key)) _out.WriteLine($"  {kv.Key}  ×{kv.Value}");
        foreach (var kv in remainAtWhite.OrderBy(k => k.Key)) _out.WriteLine($"  {kv.Key}  ×{kv.Value}");
        foreach (var f in timedFacts) _out.WriteLine("  " + f);
        if (paceSeconds.Count > 0)
            _out.WriteLine($"pace phase on track: {paceSeconds.Count} races, {paceSeconds.Min():0} – {paceSeconds.Max():0} s, distance {paceLaps.Min():0.00} – {paceLaps.Max():0.00} laps");
        if (refuelRates.Count > 0)
        {
            var r = refuelRates.OrderBy(v => v).ToList();
            _out.WriteLine($"refuel flow: {r.Count} fills, L/s min {r[0]:0.000}, median {r[r.Count / 2]:0.000}, max {r[^1]:0.000}; distinct ≈ " +
                           string.Join(", ", r.Select(v => Math.Round(v, 2)).Distinct().Take(20).Select(v => v.ToString("0.00", CultureInfo.InvariantCulture))));
        }
        _out.WriteLine($"unreadable (locked / unfinished) recordings skipped: {unreadable}");
        _out.WriteLine($"RemainEx at green = total laps: {greenMatches} of {greenMatches + greenMismatches}; " +
                       $"timed finishes outside [zero, zero + one lap]: {timedEndsOutOfRule} of {timedEnds}");

        // Recordings that show none of the three rules checked nothing: SKIPPED, never an empty PASSED
        if (greenMatches + greenMismatches + timedEnds + capExceeded + capReached + capNotReached == 0)
        {
            TestStatus.Skip($"no usable .ibt: {files.Count} of {MinBytes / 1_000_000}-{MaxBytes / 1_000_000} MB, {unreadable} unreadable, " +
                            "none shows a lap race green, a timed finish or the fuel level against the allowed tank");
        }

        // The rules FuelTracker / RaceEndModel are built on; each must hold in every recording that shows it
        Assert.Equal(0, greenMismatches);    // SessionLapsRemainEx counts the lap in progress: the total at the green
        Assert.Equal(0, timedEndsOutOfRule); // a timed race ends at the first leader crossing after zero, never a lap later
        Assert.Equal(0, capExceeded);        // the allowed tank (FuelMaxLtr × MaxFuelPct) is never exceeded
    }

    /// <summary>
    /// Replays every recording through <see cref="FuelTracker"/> frame by frame, as live frames arrive,
    /// and scores its burn prediction against the lap that follows. The truth is computed here, independently: fuel
    /// at consecutive line crossings of laps this test judges clean by its own rules (on track, no pit road, no pit
    /// service, no full-course caution, racing state, no fuel rise, no teleport, lap time within 7 % of the session
    /// median). The tracker has only seen the laps before the one it is scored on.
    /// Every refuel flow the tracker measures is also checked against this test's own reading of the same fill.
    /// Requirements (set from what a fuel calculator needs, not from the measurement):
    /// median error of the average burn ≤ 3 % of a lap's fuel (≈ 0.6 lap over a 20-lap stint), the conservative burn
    /// covering the next lap in ≥ 75 % of laps (the maximum of 6 i.i.d. laps covers the 7th with probability 6/7),
    /// and every measured flow within 3 % of the independent reading.
    /// </summary>
    [SkippableFact]
    public void Burn_prediction_and_refuel_flow_on_real_recordings()
        => CheckBurnPrediction(TrackMapRealDataTests.TelemetryDirectory());

    /// <summary>The body of <see cref="Burn_prediction_and_refuel_flow_on_real_recordings"/> on a given folder.</summary>
    internal void CheckBurnPrediction(string dir)
    {
        if (!Directory.Exists(dir))
        {
            TestStatus.Skip("no iRacing telemetry folder on this machine");
        }
        var files = UsableSizeFiles(dir);

        var avgErr = new List<double>();
        var lastErr = new List<double>();
        var lowErr = new List<double>();
        int maxCovered = 0, unreadable = 0, filesUsed = 0, truthLaps = 0;
        int flowsChecked = 0, flowsMismatched = 0, flowsUnmatched = 0, fillsSeen = 0;
        var flowDiff = new List<double>();
        var sw = System.Diagnostics.Stopwatch.StartNew();

        foreach (var fi in files)
        {
            IbtFile ibt;
            try { ibt = IbtFile.Open(fi.FullName); }
            catch (Exception ex) when (ex is InvalidDataException or IOException) { unreadable++; continue; }
            using var _ = ibt;
            string yaml = ibt.ReadSessionInfo();
            var raceSessions = ParseSessions(yaml).Where(s => s.Type.Contains("Race", StringComparison.OrdinalIgnoreCase))
                .Select(s => s.Num).ToHashSet();
            double tankMax = YamlNumber(yaml, "DriverCarFuelMaxLtr");
            double pctMax = YamlNumber(yaml, "DriverCarMaxFuelPct");
            double frac = double.IsNaN(pctMax) ? 1 : pctMax > 1.0001 ? pctMax / 100 : pctMax;
            float tank = tankMax > 1 ? (float)(tankMax * frac) : 0f;

            var c = ibt.ReadColumns("SessionTime", "SessionNum", "SessionState", "SessionFlags", "SessionLapsRemainEx",
                "SessionTimeRemain", "Lap", "LapDistPct", "FuelLevel", "PitstopActive", "IsOnTrack", "OnPitRoad");
            var t = c["SessionTime"]; var sn = c["SessionNum"]; var st = c["SessionState"]; var fl = c["SessionFlags"];
            var rem = c["SessionLapsRemainEx"]; var trem = c["SessionTimeRemain"]; var lap = c["Lap"]; var pct = c["LapDistPct"];
            var fuel = c["FuelLevel"]; var pit = c["PitstopActive"]; var onTrack = c["IsOnTrack"]; var pitRoad = c["OnPitRoad"];
            if (t == null || sn == null || st == null || fl == null || lap == null || pct == null || fuel == null
                || onTrack == null || pitRoad == null) continue;
            int n = t.Length;
            filesUsed++;

            // ---- independent truth: the burn of each lap this test calls clean, keyed by its first row
            var crossings = new List<int>();
            for (int i = 1; i < n; i++)
                if (sn[i] == sn[i - 1] && lap[i] == lap[i - 1] + 1) crossings.Add(i);
            var candidates = new List<(int Start, int End, double Time, double Burn, int Session)>();
            for (int k = 0; k + 1 < crossings.Count; k++)
            {
                int a = crossings[k], b = crossings[k + 1];
                if (sn[a] != sn[b] || lap[b] != lap[a] + 1) continue;
                bool clean = true;
                for (int i = a; i <= b && clean; i++)
                {
                    if (onTrack[i] < 0.5 || pitRoad[i] > 0.5 || (pit != null && pit[i] > 0.5)) clean = false;
                    else if (((long)fl[i] & 0xC000) != 0 || st[i] != 4) clean = false;
                    else if (i > a && (fuel[i] > fuel[i - 1] + 0.02 || t[i] < t[i - 1])) clean = false;
                    else if (i > a && i != b && Math.Abs(pct[i] - pct[i - 1]) > 0.02) clean = false;
                }
                double burn = fuel[a] - fuel[b];
                if (clean && burn > 0.05) candidates.Add((a, b, t[b] - t[a], burn, (int)sn[a]));
            }
            var truth = new Dictionary<int, double>();
            foreach (var g in candidates.GroupBy(x => x.Session))
            {
                var times = g.Select(x => x.Time).OrderBy(x => x).ToList();
                double med = times[times.Count / 2];
                foreach (var x in g)
                    if (Math.Abs(x.Time - med) <= med * 0.07) truth[x.Start] = x.Burn;
            }
            truthLaps += truth.Count;

            var fills = pit != null ? RefuelFills(t, fuel, pit) : new List<(double EndTime, double Rate)>();
            fillsSeen += fills.Count;

            // ---- replay, frame by frame
            var tracker = new FuelTracker();
            var opt = new FuelOptions(1.0, "Avg");
            for (int i = 0; i < n; i++)
            {
                int session = (int)sn[i];
                var s = new FuelSample
                {
                    FuelLiters = (float)fuel[i],
                    TankLiters = tank,
                    Lap = (int)lap[i],
                    LapDistPct = (float)pct[i],
                    IsOnTrack = onTrack[i] > 0.5,
                    IsOnPitRoad = pitRoad[i] > 0.5,
                    PitServiceActive = pit != null && pit[i] > 0.5,
                    SessionTime = t[i],
                    SessionNum = session,
                    SessionState = (int)st[i],
                    Flags = (SessionFlagMask)unchecked((uint)(long)fl[i]),
                    SessionLapsRemain = rem != null ? (int)rem[i] : 32767,
                    SessionTimeRemain = trem != null ? trem[i] : double.NaN,
                    IsRaceSession = raceSessions.Contains(session)
                };
                var f = tracker.Update(s, opt);

                if (tracker.TakeNewRefuelMeasurement(out float rate))
                {
                    var match = fills.Where(x => t[i] - x.EndTime is >= 0 and <= 3.0).Select(x => x.Rate).DefaultIfEmpty(double.NaN).Last();
                    if (double.IsNaN(match)) flowsUnmatched++;
                    else
                    {
                        flowsChecked++;
                        double d = Math.Abs(rate - match) / match;
                        flowDiff.Add(d);
                        if (d > 0.03) flowsMismatched++;
                    }
                }

                if (!truth.TryGetValue(i, out double actual) || f.Confidence < FuelConfidence.Low) continue;
                if (f.Confidence == FuelConfidence.Good)
                {
                    avgErr.Add(Math.Abs(f.AvgLapBurn - actual) / actual);
                    if (f.LastLapBurn > 0) lastErr.Add(Math.Abs(f.LastLapBurn - actual) / actual);
                    if (actual <= f.MaxLapBurn + 1e-4) maxCovered++;
                }
                else lowErr.Add(Math.Abs(f.AvgLapBurn - actual) / actual);
            }
        }

        static string Q(List<double> v)
        {
            if (v.Count == 0) return "n/a";
            var o = v.OrderBy(x => x).ToList();
            return $"n {o.Count}, median {o[o.Count / 2] * 100:0.00} %, p90 {o[(int)(o.Count * 0.9)] * 100:0.00} %, max {o[^1] * 100:0.0} %";
        }
        _out.WriteLine($"files used {filesUsed} (unreadable {unreadable}), clean laps by the test's rules {truthLaps}, replay {sw.Elapsed.TotalSeconds:0.0} s");
        _out.WriteLine($"AVG burn vs the next clean lap (3+ laps known): {Q(avgErr)}");
        _out.WriteLine($"LAST burn vs the next clean lap (baseline):      {Q(lastErr)}");
        _out.WriteLine($"AVG burn with only 1–2 laps known:               {Q(lowErr)}");
        _out.WriteLine($"conservative (MAX) burn covers the next lap: {maxCovered} of {avgErr.Count} ({(avgErr.Count == 0 ? 0 : 100.0 * maxCovered / avgErr.Count):0.0} %)");
        _out.WriteLine($"refuel flow: {fillsSeen} fills in the data, {flowsChecked} measured by the tracker and matched (deviation {Q(flowDiff)}), " +
                       $"{flowsMismatched} off by > 3 %, {flowsUnmatched} without a matching fill");

        if (avgErr.Count < 100)
        {
            TestStatus.Skip("INCONCLUSIVE: fewer than 100 scored laps on this machine");
        }
        var sorted = avgErr.OrderBy(x => x).ToList();
        Assert.True(sorted[sorted.Count / 2] <= 0.03, $"median AVG error {sorted[sorted.Count / 2] * 100:0.00} % > 3 %");
        Assert.True(maxCovered >= avgErr.Count * 0.75, $"MAX covered only {maxCovered} of {avgErr.Count}");
        Assert.Equal(0, flowsMismatched);
        Assert.Equal(0, flowsUnmatched);
    }
}
