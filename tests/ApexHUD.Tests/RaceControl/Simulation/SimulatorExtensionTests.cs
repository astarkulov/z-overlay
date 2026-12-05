using System.Security.Cryptography;
using System.Text;
using ApexHUD.Core.Telemetry;
using ApexHUD.Core.Telemetry.Sdk;
using ApexHUD.Core.Telemetry.Simulation;

namespace ApexHUD.Tests.RaceControl.Simulation;

/// <summary>
/// QA-03: simulator extensions for the Race Control scenarios (docs/race-control/12-TEST-PLAN.md §4).
/// Expected values are literals: the E-examples of 07, the scenario parameters of 12 §4 (oracle д), or hand
/// arithmetic written next to the scenario (oracle б). The fingerprints of the phase 2 scenarios were taken from
/// the unmodified simulator at commit 33b3e6d: they pin "the 13 existing scenarios do not change".
/// </summary>
public class SimulatorExtensionTests
{
    private const double Dt = 1.0 / RaceSimulator.Hz;

    /// <summary>SHA-256 over every published frame (tick, SessionInfoVersion, sim exit / freeze, buffer) and every SessionInfo.</summary>
    internal static string Fingerprint(RaceSimulator sim, double seconds)
    {
        using var h = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        int lastVer = -1;
        int n = (int)Math.Round(seconds * RaceSimulator.Hz);
        var meta = new byte[16];
        for (int i = 0; i < n; i++)
        {
            sim.Step();
            var f = sim.Frame;
            BitConverter.TryWriteBytes(meta.AsSpan(0, 4), f.Tick);
            BitConverter.TryWriteBytes(meta.AsSpan(4, 4), sim.SessionInfoVersion);
            meta[8] = (byte)(sim.IsSimExited ? 1 : 0);
            meta[9] = (byte)(sim.IsFrozen ? 1 : 0);
            h.AppendData(meta);
            h.AppendData(f.Buffer);
            if (sim.SessionInfoVersion != lastVer) { lastVer = sim.SessionInfoVersion; h.AppendData(Encoding.UTF8.GetBytes(sim.Yaml)); }
        }
        return Convert.ToHexString(h.GetHashAndReset());
    }

    private static RaceSimulator Sc(string id) => EnduranceScenarios.Get(id).Create();

    private static void Run(RaceSimulator sim, double seconds, Action? each = null)
    {
        int n = (int)Math.Round(seconds * RaceSimulator.Hz);
        for (int i = 0; i < n; i++) { sim.Step(); each?.Invoke(); }
    }

    /// <summary>Reads the per-car arrays of the current frame into reusable buffers.</summary>
    private sealed class Cars
    {
        public readonly int[] LapCompleted = new int[64], Lap = new int[64], Surface = new int[64], Compound = new int[64];
        public readonly float[] Pct = new float[64], Est = new float[64];
        public readonly bool[] OnPitRoad = new bool[64];

        public Cars Read(TelemetryFrame f)
        {
            f.ReadIntArray("CarIdxLapCompleted", LapCompleted, -1);
            f.ReadIntArray("CarIdxLap", Lap, -1);
            f.ReadIntArray("CarIdxTrackSurface", Surface, -1);
            f.ReadIntArray("CarIdxTireCompound", Compound, -1);
            f.ReadFloatArray("CarIdxLapDistPct", Pct);
            f.ReadFloatArray("CarIdxEstTime", Est, 0f);
            f.ReadBoolArray("CarIdxOnPitRoad", OnPitRoad);
            return this;
        }

        /// <summary>Progress P = CarIdxLapCompleted + CarIdxLapDistPct (07 §2.1).</summary>
        public double Progress(int idx) => LapCompleted[idx] + (double)Pct[idx];
    }

    // ---------------- the 13 phase 2 scenarios do not change ----------------

    [Theory]
    [InlineData("gt3-race", 600, "252DB252DDD03FBF7FC0625D1F26F174FFC4C54BB3BC30E21438D833310C5AF9")]
    [InlineData("multiclass", 600, "41B326520B8B730EF42348BF0DB15497292713F1848B1AABAC707F749B1E8922")]
    [InlineData("lapped", 600, "AF996C49AC6C8542258E9A61588E203A44E2F42BCBA7907BD2D364803E36B2F3")]
    [InlineData("pit-refuel", 600, "E5C350B3632AD93E5BD1050C938E7FD0EC835C8EF7C753B7AEAB8C6180371AF1")]
    [InlineData("overtakes", 600, "9BDA4C8CE1C73290FF2DFD47CB28F4BCB4E5FFB662E09223358578880EDFB2D1")]
    [InlineData("yellow", 600, "73077CEB86442CD1A02A0652B8FF0C2435E5C608FAC25A1D3080C12FC16C32DC")]
    [InlineData("invalid-lap", 600, "C34B80FE5F53911E1290DA8B84640AD26A173C2734138E69E853010F09E52AEE")]
    [InlineData("reconnect", 600, "FF2AFFAAFFB3156B0FD23A5FE6F64939CF17D7DFCD658992E439FD6F42AD8FFC")]
    [InlineData("finish", 600, "7B9CFF4A254941389743C040C79CAEC4D25F9450C42BC76BA20EE65466141CED")]
    [InlineData("sessions", 600, "AFA322C1EFA578AE5A0531D0A5E9299B1A1794EB0B570BD13DF0128CFED10468")]
    [InlineData("telemetry-loss", 600, "9766334D271D7C1309C87F852C633B67B45D0E27A5063E49A24D7DA93001C805")]
    [InlineData("spectator", 600, "69A202FC16491DDCB40BAF6974000025645CE936797EC565BB51F77E35EBFCFF")]
    [InlineData("endurance", 600, "8AF2825B0F5A9860644607EBD2F6D3DC7E32104145FF4E3F4260C982EBC8193B")]
    [InlineData("endurance", 3600, "6804CB16C322A2DB48B0FDF7B84215F1F23B4C2E0BFA23B63EA91560E8EE6325")]
    public void PhaseTwoScenarios_FramesAndSessionInfoUnchanged(string id, int seconds, string baseline)
    {
        Assert.Equal(13, ScenarioLibrary.All.Count);
        Assert.Equal(baseline, Fingerprint(ScenarioLibrary.Create(id).Create(), seconds));
    }

    [Fact]
    public void PhaseTwoScenarios_StaySoloWithoutReplayVariables()
    {
        foreach (var def in ScenarioLibrary.All)
        {
            var sim = def.Create();
            sim.Step();
            Assert.Contains(" TeamRacing: 0\n", sim.Yaml);
            Assert.DoesNotContain("TeamID:", sim.Yaml);
            Assert.False(sim.Frame.Has("ReplayFrameNumEnd"));
        }
    }

    // ---------------- determinism ----------------

    public static TheoryData<string> ScenarioIds()
    {
        var data = new TheoryData<string>();
        foreach (var def in EnduranceScenarios.All) data.Add(def.Id);
        return data;
    }

    [Theory]
    [MemberData(nameof(ScenarioIds))]
    public void SameSeed_TwoRuns_GiveEqualFrames(string id)
    {
        var def = EnduranceScenarios.Get(id);
        var a = def.Create();
        var b = def.Create();
        Assert.NotSame(a, b);
        Assert.Equal(Fingerprint(a, 60), Fingerprint(b, 60));
    }

    [Fact]
    public void DifferentSeed_GivesDifferentFrames()
    {
        var a = Sc("SC-12");
        var b = Sc("SC-12");
        b.Seed = 4242;
        Assert.NotEqual(Fingerprint(a, 60), Fingerprint(b, 60));
    }

    [Fact]
    public void Catalogue_CoversEveryScenarioOfTheTestPlan()
    {
        var ids = EnduranceScenarios.All.Select(s => s.Id).ToHashSet();
        for (int k = 1; k <= 24; k++)
        {
            string id = $"SC-{k:00}";
            Assert.True(ids.Contains(id) || ids.Contains(id + "a"), $"{id} missing");
        }
        Assert.Contains("SC-03b", ids);
        Assert.Throws<ArgumentException>(() => EnduranceScenarios.Get("SC-99"));
        Assert.Equal(90, EnduranceScenarios.Get("SC-22").LoopAfterSeconds);
    }

    // ---------------- team racing and driver swaps ----------------

    [Fact]
    public void TeamRace_SessionInfoCarriesTeamIdTeamNameAndUserId()
    {
        var sim = Sc("SC-07");
        sim.Step();
        Assert.Contains(" TeamRacing: 1\n", sim.Yaml);
        var meta = IRacingYamlParser.Parse(sim.Yaml);
        Assert.True(meta.IsTeamRacing);
        var d = meta.DriversByIdx[2];
        Assert.Equal("Sim Driver 02A", d.UserName);
        Assert.Equal(500_000_020, d.UserId);
        Assert.Equal(510_000_002, d.TeamId);
        Assert.Equal("Sim Team 02", d.TeamName);
        Assert.Equal(6, meta.DriversByIdx.Count);
        Assert.Equal(6, meta.DriversByIdx.Values.Select(x => x.TeamId).Distinct().Count());
    }

    [Fact]
    public void DriverSwap_NewDriverInSameCarIdx_AfterThe30sTimer_WithOneVersionBump()
    {
        var sim = Sc("SC-07");
        var cars = new Cars();
        var stall = new Dictionary<int, List<(double Start, double End)>>();
        var swapSeen = new Dictionary<int, (double At, int VersionBefore, int VersionAfter, YamlSessionMeta Meta)>();
        int lastVersion = 0;
        YamlSessionMeta? lastMeta = null;
        var inStall = new bool[64];
        var stallStarts = new double[64];

        Run(sim, 1000, () =>
        {
            var f = sim.Frame;
            double t = f.ReadDouble("SessionTime");
            cars.Read(f);
            if (sim.SessionInfoVersion != lastVersion)
            {
                var meta = IRacingYamlParser.Parse(sim.Yaml);
                if (lastMeta != null)
                    foreach (int idx in new[] { 2, 4, 5 })
                        if (meta.DriversByIdx[idx].UserId != lastMeta.DriversByIdx[idx].UserId)
                            swapSeen[idx] = (t, lastVersion, sim.SessionInfoVersion, meta);
                lastMeta = meta;
                lastVersion = sim.SessionInfoVersion;
            }
            for (int idx = 1; idx <= 6; idx++)
            {
                bool s = cars.Surface[idx] == 1;
                if (s && !inStall[idx]) stallStarts[idx] = t;
                if (!s && inStall[idx])
                {
                    if (!stall.TryGetValue(idx, out var list)) stall[idx] = list = new();
                    list.Add((stallStarts[idx], t));
                }
                inStall[idx] = s;
            }
        });

        // Car 2: 35 s stop with a swap on lap 4; car 4: 25 s stop without; car 5: 20 s asked, the 30 s timer wins
        Assert.InRange(stall[2].Single().End - stall[2].Single().Start, 35.0 - 0.05, 35.0 + 0.05);
        Assert.InRange(stall[4].Single().End - stall[4].Single().Start, 25.0 - 0.05, 25.0 + 0.05);
        Assert.InRange(stall[5].Single().End - stall[5].Single().Start, 30.0 - 0.05, 30.0 + 0.05);

        foreach (int idx in new[] { 2, 5 })
        {
            var (at, before, after, meta) = swapSeen[idx];
            Assert.Equal(before + 1, after);
            double sinceStall = at - stall[idx].Single().Start;
            Assert.InRange(sinceStall, 30.0 - Dt, 30.0 + 2 * Dt);
            var d = meta.DriversByIdx[idx];
            Assert.Equal(idx, d.CarIdx);
            Assert.Equal($"Sim Driver 0{idx}B", d.UserName);
            Assert.Equal(500_000_000 + idx * 10 + 1, d.UserId);
            Assert.Equal(510_000_000 + idx, d.TeamId);   // the team stays: same entry, new driver
        }
        Assert.False(swapSeen.ContainsKey(4));
        Assert.Equal(2, sim.DriverSwaps.Count(s => s.AppliedAtSessionTime >= 0));
    }

    // ---------------- CarIdx reuse ----------------

    [Fact]
    public void CarIdxReuse_OldEntryLeavesFromItsStall_NewEntryTakesTheSlot()
    {
        var sim = Sc("SC-11");
        var cars = new Cars();
        var before = IRacingYamlParser.Parse(Yaml(sim));
        Assert.Equal(500_000_070, before.DriversByIdx[7].UserId);
        Assert.Equal(510_000_007, before.DriversByIdx[7].TeamId);

        // Hand arithmetic (oracle б): car 7 starts at 0.971, enters the pit lane at 296.9 s, stands 308.1-338.1 s
        Run(sim, 310);
        cars.Read(sim.Frame);
        Assert.Equal(1, cars.Surface[7]);
        Assert.Equal(3, cars.LapCompleted[7]);
        Run(sim, 9.5);   // 319.5 s
        Assert.Equal(1, cars.Read(sim.Frame).Surface[7]);
        int versionBeforeJoin = sim.SessionInfoVersion;

        Run(sim, 1.0);   // 320.5 s: the old entry is gone
        cars.Read(sim.Frame);
        Assert.Equal(-1, cars.Surface[7]);
        Assert.Equal(-1f, cars.Pct[7]);
        Assert.Equal(-1, cars.LapCompleted[7]);
        Run(sim, 59.0);  // 379.5 s
        Assert.Equal(-1, cars.Read(sim.Frame).Surface[7]);
        Assert.Equal(versionBeforeJoin, sim.SessionInfoVersion);

        Run(sim, 1.0);   // 380.5 s: another entry in CarIdx 7, standing in the stall, no laps yet
        cars.Read(sim.Frame);
        Assert.Equal(1, cars.Surface[7]);
        Assert.Equal(0, cars.LapCompleted[7]);
        Assert.Equal(versionBeforeJoin + 1, sim.SessionInfoVersion);
        var after = IRacingYamlParser.Parse(sim.Yaml).DriversByIdx[7];
        Assert.Equal("Sim Driver 70A", after.UserName);
        Assert.Equal(500_000_700, after.UserId);
        Assert.Equal(510_000_070, after.TeamId);
        Assert.Equal("Sim Team 70", after.TeamName);
        Assert.Equal("70", after.CarNumber);

        Run(sim, 20);    // 5 s in the stall, then out of the pit lane at 0.06
        cars.Read(sim.Frame);
        Assert.Equal(3, cars.Surface[7]);
        Assert.False(cars.OnPitRoad[7]);
    }

    private static string Yaml(RaceSimulator sim) { sim.Step(); return sim.Yaml; }

    // ---------------- tyres, short stops ----------------

    [Fact]
    public void TireCompound_ChangesOnlyAtTheStopThatFitsIt()
    {
        var sim = Sc("SC-05");
        var cars = new Cars();
        var changes = new List<(int Compound, int LapCompleted, bool InStall)>();
        int last = 0;
        bool prevStall = false;
        var drivers = new List<int>();
        int lastVersion = 0;
        Run(sim, 2600, () =>
        {
            cars.Read(sim.Frame);
            for (int idx = 1; idx <= 6; idx++)
                if (idx != 3) Assert.Equal(0, cars.Compound[idx]);
            if (cars.Compound[3] != last)
            {
                changes.Add((cars.Compound[3], cars.LapCompleted[3], prevStall));
                last = cars.Compound[3];
            }
            prevStall = cars.Surface[3] == 1;
            if (sim.SessionInfoVersion != lastVersion)
            {
                int user = IRacingYamlParser.Parse(sim.Yaml).DriversByIdx[3].UserId;
                if (drivers.Count == 0 || drivers[^1] != user) drivers.Add(user);
                lastVersion = sim.SessionInfoVersion;
            }
        });
        // One change only: compound 1 becomes visible as the lap-16 stop ends (car standing in the frame before)
        var c = Assert.Single(changes);
        Assert.Equal(1, c.Compound);
        Assert.Equal(16, c.LapCompleted);
        Assert.True(c.InStall);
        // Driver A → B on lap 8 (no tyres: a double stint on one set), B → A on lap 16
        Assert.Equal(new[] { 500_000_030, 500_000_031, 500_000_030 }, drivers);
    }

    [Fact]
    public void ShortTopUpAndStopAndGo_StandForTheirOwnLength()
    {
        var sim = Sc("SC-12");
        var cars = new Cars();
        var stops = new Dictionary<int, List<int>>();
        var ticks = new int[64];
        Run(sim, 3600, () =>
        {
            cars.Read(sim.Frame);
            foreach (int idx in new[] { 6, 9 })
            {
                if (cars.Surface[idx] == 1) ticks[idx]++;
                else if (ticks[idx] > 0)
                {
                    if (!stops.TryGetValue(idx, out var l)) stops[idx] = l = new();
                    l.Add(ticks[idx]);
                    ticks[idx] = 0;
                }
            }
        });
        // Car 6: 6 s top-up at its first stop; car 9: 2 s stop-and-go on lap 12, then its 40 s planned stop
        Assert.InRange(stops[6][0], 6 * 60, 6 * 60 + 2);
        Assert.InRange(stops[9][0], 2 * 60, 2 * 60 + 2);
        Assert.InRange(stops[9][1], 40 * 60, 40 * 60 + 2);
    }

    // ---------------- late join ----------------

    [Fact]
    public void LateJoin_FirstFrameOnLeaderLap40_SameRaceAsFromTheStart()
    {
        var late = Sc("SC-09");
        late.Step();
        var cars = new Cars().Read(late.Frame);
        Assert.Equal(40, Enumerable.Range(1, 6).Max(i => cars.Lap[i]));
        Assert.True(late.Frame.ReadDouble("SessionTime") > 39 * 90.0);
        // Driver swaps on laps 20-21 happened before anybody watched: SessionInfo already carries the new drivers
        Assert.Equal("Sim Driver 01B", IRacingYamlParser.Parse(late.Yaml).DriversByIdx[1].UserName);

        // Metamorphic: the same scenario watched from the start shows the same frames from the join on
        var full = Sc("SC-09");
        full.JoinAtLeaderLap = 0;
        while (full.Frame.Tick < late.Frame.Tick) full.Step();
        for (int i = 0; i < 600; i++)
        {
            Assert.Equal(late.Frame.Tick, full.Frame.Tick);
            Assert.Equal(full.Frame.Buffer, late.Frame.Buffer);
            Assert.Equal(full.Yaml, late.Yaml);
            late.Step();
            full.Step();
        }
    }

    // ---------------- 24 h / 48 h ----------------

    [Theory]
    [InlineData("SC-14", 24 * 3600)]
    [InlineData("SC-15", 48 * 3600)]
    public void LongRaces_60CarsThreeClassesTeamsSwapsStopsForTheWholeDuration(string id, int seconds)
    {
        var sim = Sc(id);
        Assert.Equal(60, sim.Cars.Count);
        Assert.Equal(3, sim.Cars.Select(c => c.Class.Id).Distinct().Count());
        Assert.True(sim.TeamRacing);
        Assert.Equal(seconds, sim.Sessions.Single().DurationSec);
        Assert.Equal(0, sim.Sessions.Single().Laps);
        foreach (var c in sim.Cars)
        {
            Assert.NotNull(c.Team);
            double lap = c.Class.EstLap * c.Pace;
            // Planned stops reach into the last stint of the race (stints are at most 28 laps)
            Assert.True((c.PitOnLaps.Max() + 28) * lap >= seconds, $"car {c.Idx}: stops end at lap {c.PitOnLaps.Max()}");
            var drivers = sim.DriverSwaps.Where(s => s.CarIdx == c.Idx).Select(s => s.NewUserId).Distinct().Count();
            Assert.True(drivers >= 2, $"car {c.Idx}: {drivers} drivers");
        }

        // Unpaced: two minutes of a 60-car race step without wall-clock waiting
        Run(sim, 120);
        var cars = new Cars().Read(sim.Frame);
        for (int i = 1; i <= 60; i++) Assert.True(cars.Pct[i] >= 0f, $"car {i} not in world");
        Assert.Equal(60, IRacingYamlParser.Parse(sim.Yaml).DriversByIdx.Count);
    }

    // ---------------- analytic scenarios: E5, E4, E3, E7, pit lane geometry, lapping ----------------

    [Fact]
    public void Sc02_ProgressAt3400AndFinishMatchE5()
    {
        var sim = Sc("SC-02");
        var cars = new Cars();
        Run(sim, 3400);
        var f = sim.Frame;
        cars.Read(f);
        Assert.Equal(3400.0, f.ReadDouble("SessionTime"), 6);
        Assert.Equal(200.0, f.ReadDouble("SessionTimeRemain"), 3);
        Assert.InRange(cars.Progress(1), 33.40 - 0.002, 33.40 + 0.002);
        Assert.InRange(cars.Progress(2), 33.10 - 0.002, 33.10 + 0.002);
        Assert.InRange(cars.Progress(3), 32.95 - 0.002, 32.95 + 0.002);
        Assert.InRange(cars.Progress(4), 30.70 - 0.002, 30.70 + 0.002);

        var crossings = new Dictionary<int, List<(int Lap, double At)>>();
        var lastLc = new int[64];
        for (int i = 1; i <= 4; i++) { lastLc[i] = cars.LapCompleted[i]; crossings[i] = new(); }
        double checkeredAt = -1;
        Run(sim, 420, () =>
        {
            var fr = sim.Frame;
            cars.Read(fr);
            double t = fr.ReadDouble("SessionTime");
            if (checkeredAt < 0 && fr.ReadInt("SessionState") >= 5) checkeredAt = t;
            for (int i = 1; i <= 4; i++)
                if (cars.LapCompleted[i] != lastLc[i]) { crossings[i].Add((cars.LapCompleted[i], t)); lastLc[i] = cars.LapCompleted[i]; }
        });

        static void AssertCrossings(List<(int Lap, double At)> actual, params (int Lap, double At)[] expected)
        {
            Assert.Equal(expected.Select(e => e.Lap), actual.Select(a => a.Lap));
            for (int k = 0; k < expected.Length; k++) Assert.InRange(actual[k].At, expected[k].At - 0.05, expected[k].At + 0.05);
        }
        // E5 crossings up to each car's finish; nobody crosses again after the flag
        AssertCrossings(crossings[1], (34, 3460), (35, 3560), (36, 3660));
        AssertCrossings(crossings[2], (34, 3489.1), (35, 3588.1), (36, 3742.1));
        AssertCrossings(crossings[3], (33, 3405.05), (34, 3506.05), (35, 3607.05), (36, 3708.05));
        AssertCrossings(crossings[4], (31, 3433), (32, 3543), (33, 3653), (34, 3763));
        Assert.InRange(checkeredAt, 3660 - 0.05, 3660 + 0.05);
    }

    [Fact]
    public void Sc01_GapsAndPitStateMatchE4()
    {
        var sim = Sc("SC-01");
        var cars = new Cars();
        double stallStart = -1;
        bool evaluated = false;
        Run(sim, 4700, () =>
        {
            if (evaluated) return;
            var f = sim.Frame;
            cars.Read(f);
            double t = f.ReadDouble("SessionTime");
            if (stallStart < 0 && cars.Surface[4] == 1 && cars.LapCompleted[4] >= 44) stallStart = t;
            if (stallStart >= 0 && t - stallStart >= 64.6 - 1e-9)
            {
                evaluated = true;
                // On track A, B, C, D; G = (P_A − P_X)·100 s at equal pace
                Assert.True(cars.Progress(1) > cars.Progress(2) && cars.Progress(2) > cars.Progress(3) && cars.Progress(3) > cars.Progress(4));
                Assert.InRange((cars.Progress(1) - cars.Progress(2)) * 100, 25.0 - 0.1, 25.0 + 0.1);
                Assert.InRange((cars.Progress(1) - cars.Progress(3)) * 100, 48.0 - 0.1, 48.0 + 0.1);
                Assert.InRange((cars.Progress(1) - cars.Progress(4)) * 100, 70.0 - 0.1, 70.0 + 0.1);
                Assert.Equal(1, cars.Surface[4]);
            }
        });
        Assert.True(evaluated);
        // Planned stops still ahead (oracle д): A 2, B 1, C 2, D 1
        Assert.Equal(new[] { 60, 90 }, sim.Cars.First(c => c.Idx == 1).PitOnLaps.Order());
        Assert.Equal(new[] { 70 }, sim.Cars.First(c => c.Idx == 2).PitOnLaps.Order());
        Assert.Equal(new[] { 65, 95 }, sim.Cars.First(c => c.Idx == 3).PitOnLaps.Order());
        Assert.Equal(new[] { 74 }, sim.Cars.First(c => c.Idx == 4).PitOnLaps.Order());
    }

    [Fact]
    public void Sc03_SameStopLosesTheSameAcrossOrBeforeTheLine()
    {
        double Loss(string id, float entry, float exit)
        {
            var sim = Sc(id);
            var cars = new Cars();
            double crossing7 = -1, twin7 = -1;
            Run(sim, 760, () =>
            {
                var f = sim.Frame;
                cars.Read(f);
                double t = f.ReadDouble("SessionTime");
                if (crossing7 < 0 && cars.LapCompleted[1] == 7) crossing7 = t;
                if (twin7 < 0 && cars.LapCompleted[2] == 7) twin7 = t;
                // The pit lane is exactly where the scenario puts it
                if (cars.OnPitRoad[1])
                    Assert.True(entry < exit ? cars.Pct[1] >= entry - 0.001f && cars.Pct[1] <= exit + 0.001f
                                             : cars.Pct[1] >= entry - 0.001f || cars.Pct[1] <= exit + 0.001f, $"{id}: pit road at {cars.Pct[1]}");
            });
            Assert.InRange(twin7, 700.9 - 0.05, 700.9 + 0.05);   // grid 0.991, no stop: (7 + 0.009)·100
            return crossing7 - 700.5;                             // grid 0.995: (7 + 0.005)·100 without the stop
        }

        double across = Loss("SC-03a", 0.94f, 0.06f);
        double before = Loss("SC-03b", 0.84f, 0.96f);
        Assert.InRange(across, 32.2 - 0.05, 32.2 + 0.05);   // 0.12 lap at 1/1.6 speed = 7.2 s + 25 s stop
        Assert.InRange(before, 32.2 - 0.05, 32.2 + 0.05);
        Assert.InRange(Math.Abs(across - before), 0, 0.05);
    }

    [Fact]
    public void Sc04_RivalStintsMatchE3()
    {
        var sim = Sc("SC-04");
        var cars = new Cars();
        var stopLaps = new List<int>();
        bool prev = false;
        int lapsTotal = sim.Sessions.Single().Laps;
        Run(sim, 5800, () =>
        {
            cars.Read(sim.Frame);
            if (cars.LapCompleted[2] > 92) return;
            bool s = cars.Surface[2] == 1;
            if (s && !prev) stopLaps.Add(cars.LapCompleted[2]);
            prev = s;
        });
        Assert.True(cars.LapCompleted[2] >= 92);
        Assert.Equal(new[] { 27, 55, 81 }, stopLaps);
        Assert.Equal(new[] { 27, 28, 26 }, new[] { stopLaps[0], stopLaps[1] - stopLaps[0], stopLaps[2] - stopLaps[1] });
        Assert.Equal(11, 92 - stopLaps[2]);
        Assert.Equal(70, lapsTotal - 92);
    }

    [Fact]
    public void Sc06_OwnCarShortTopUpMatchesE7()
    {
        var sim = Sc("SC-06");
        var cars = new Cars();
        double stallStart = -1, fuelAtStall = -1, fullAt = -1, fuelAfter = -1;
        int lapsRemain = -1, lapAtStall = -1;
        bool serviceSeen = false;
        Run(sim, 700, () =>
        {
            var f = sim.Frame;
            cars.Read(f);
            double t = f.ReadDouble("SessionTime");
            float fuel = f.ReadFloat("FuelLevel");
            if (stallStart < 0 && cars.Surface[1] == 1)
            {
                stallStart = t;
                fuelAtStall = fuel;
                lapsRemain = f.ReadInt("SessionLapsRemainEx");
                lapAtStall = cars.LapCompleted[1];
            }
            if (stallStart >= 0 && cars.Surface[1] == 1 && f.ReadBool("PitstopActive")) serviceSeen = true;
            if (stallStart >= 0 && fullAt < 0 && fuel >= 65.1f - 0.001f) fullAt = t;
            if (stallStart >= 0 && fuelAfter < 0 && cars.Surface[1] != 1) fuelAfter = fuel;
        });
        Assert.Equal(5, lapAtStall);
        Assert.Equal(20, lapsRemain);
        Assert.InRange(fuelAtStall, 3.0 - 0.02, 3.0 + 0.02);
        Assert.InRange(fuelAfter - fuelAtStall, 62.1 - 0.03, 62.1 + 0.03);
        Assert.InRange(fullAt - stallStart, 23.9 - 0.05, 23.9 + 0.05);
        Assert.True(serviceSeen);
    }

    [Fact]
    public void Sc18_LeaderLapsTheCarHalfASecondBeforeTheLine()
    {
        var sim = Sc("SC-18");
        var cars = new Cars();
        double lappedAt = -1;
        float lappedPct = -1;
        Run(sim, 1010, () =>
        {
            if (lappedAt >= 0) return;
            var f = sim.Frame;
            cars.Read(f);
            if (cars.LapCompleted[1] < 0 || cars.LapCompleted[2] < 0) return;
            if (cars.Progress(1) - cars.Progress(2) >= 1.0)
            {
                lappedAt = f.ReadDouble("SessionTime");
                lappedPct = cars.Pct[2];
            }
        });
        // Both start on 0.995; 1000·(1/90.909 − 1/100) = 1 lap at t = 1000 s, where the lapped car is at 0.995
        Assert.InRange(lappedAt, 1000 - 0.1, 1000 + 0.1);
        Assert.InRange(lappedPct, 0.994f, 0.996f);
    }

    // ---------------- replay frames, camera, bursts, partial telemetry ----------------

    [Fact]
    public void Sc19_ReplayFramesShowTheLivePastWithReplayVariables()
    {
        var sim = Sc("SC-19");
        var live = new Dictionary<int, (double SessionTime, float[] Pct)>();
        var seen = new HashSet<int>();
        Run(sim, 130, () =>
        {
            var f = sim.Frame;
            double scenarioTime = sim.Time;
            bool replay = f.ReadBool("IsReplayPlaying");
            int num = f.ReadInt("ReplayFrameNum"), end = f.ReadInt("ReplayFrameNumEnd");
            var pct = new float[64];
            f.ReadFloatArray("CarIdxLapDistPct", pct);
            double st = f.ReadDouble("SessionTime");
            int lag = scenarioTime >= 60 && scenarioTime < 70 ? 600
                    : scenarioTime >= 90 && scenarioTime < 95 ? 0
                    : scenarioTime >= 120 && scenarioTime < 125 ? 1800 : -1;
            if (lag < 0)
            {
                Assert.False(replay);
                Assert.Equal(0, end);
                Assert.Equal(f.Tick, num);
                live[f.Tick] = (st, pct);
                return;
            }
            seen.Add(lag);
            Assert.True(replay);
            Assert.Equal(lag, end);
            Assert.Equal(f.Tick - lag, num);
            if (lag == 0)
            {
                // The live edge is the live frame: the session clock runs on from the previous tick
                Assert.Equal(live[f.Tick - 1].SessionTime + Dt, st, 9);
                live[f.Tick] = (st, pct);
                return;
            }
            var past = live[f.Tick - lag];
            Assert.Equal(past.SessionTime, st);
            Assert.Equal(past.Pct, pct);
        });
        Assert.Equal(new[] { 0, 600, 1800 }, seen.OrderBy(x => x));
    }

    [Fact]
    public void Sc21_CameraFollowsOtherCars_PlayerCarStays()
    {
        var sim = Sc("SC-21");
        var cams = new List<int>();
        Run(sim, 59, () =>
        {
            var f = sim.Frame;
            Assert.Equal(3, f.ReadInt("PlayerCarIdx"));
            int cam = f.ReadInt("CamCarIdx");
            if (cams.Count == 0 || cams[^1] != cam) cams.Add(cam);
        });
        Assert.Equal(new[] { 3, 1, 2, 4, 5, 6, 7, 8, 1, 2, 4, 5 }, cams);
    }

    [Fact]
    public void Sc23_WholeFieldCrossesAndStopsInOneTick_ThenTheRaceEnds()
    {
        var sim = Sc("SC-23");
        var cars = new Cars();
        var last = new int[64];
        var lastSurface = new int[64];
        var crossingsPerTick = new List<int>();
        var stallStartsPerTick = new List<int>();
        bool first = true;
        int finalState = 0;
        Run(sim, 260, () =>
        {
            var f = sim.Frame;
            cars.Read(f);
            finalState = f.ReadInt("SessionState");
            if (first) { Array.Copy(cars.LapCompleted, last, 64); Array.Copy(cars.Surface, lastSurface, 64); first = false; return; }
            int crossed = 0, stopped = 0;
            for (int i = 1; i <= 40; i++)
            {
                if (cars.LapCompleted[i] > last[i] && cars.LapCompleted[i] >= 1) crossed++;
                if (cars.Surface[i] == 1 && lastSurface[i] != 1) stopped++;
                last[i] = cars.LapCompleted[i];
                lastSurface[i] = cars.Surface[i];
            }
            if (crossed > 0) crossingsPerTick.Add(crossed);
            if (stopped > 0) stallStartsPerTick.Add(stopped);
        });
        Assert.Equal(new[] { 40, 40, 40 }, crossingsPerTick);   // laps 1, 2, 3: all 40 cars in one tick each
        Assert.Equal(new[] { 40 }, stallStartsPerTick);         // the lap-2 stop
        Assert.Equal(6, finalState);                            // checkered and session over
    }

    [Fact]
    public void TelemetryLossZeroEst_PublishesEstTimeWithOneZeroCar()
    {
        var sim = Sc("telemetry-loss-zero-est");
        Run(sim, 10);
        var f = sim.Frame;
        Assert.True(f.Has("CarIdxEstTime"));
        Assert.False(f.Has("TrackTempCrew"));
        Assert.False(f.Has("AirTemp"));
        var cars = new Cars().Read(f);
        Assert.Equal(0f, cars.Est[3]);
        for (int i = 1; i <= 16; i++)
            if (i != 3) Assert.True(cars.Est[i] > 0f, $"car {i}");

        // The phase 2 scenario keeps its behaviour: no CarIdxEstTime at all
        var phase2 = ScenarioLibrary.Create("telemetry-loss").Create();
        phase2.Step();
        Assert.False(phase2.Frame.Has("CarIdxEstTime"));
    }
}
