using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace ApexHUD.Core.Telemetry.Simulation;

/// <summary>
/// Named Race Control scenarios SC-01…SC-24 with the parameters of docs/race-control/12-TEST-PLAN.md §4 (task QA-03).
/// Every <see cref="ScenarioDefinition.Create"/> call builds a new deterministic <see cref="RaceSimulator"/> (fixed
/// <see cref="RaceSimulator.Seed"/>) that runs unpaced. The simulator only provides the race; pipeline steps of a
/// scenario (seek, recording parts, channel delay, process kill, Pit Wall marks) belong to the tests that use it.
///
/// All identities are synthetic: "Sim Driver NNx", "Sim Team NN", UserID 500 000 000+, TeamID 510 000 000+.
/// The phase 2 scenarios live in <see cref="ScenarioLibrary"/> and are not changed.
/// </summary>
public static class EnduranceScenarios
{
    public const int UserIdBase = 500_000_000;
    public const int TeamIdBase = 510_000_000;

    /// <summary>Lap time of the flat-profile classes of the analytic scenarios (SC-01, SC-03, SC-06, SC-11, SC-18).</summary>
    public const float AnalyticLapSeconds = 100f;

    /// <summary>Pit lane wholly before the line (SC-02, SC-03b): entry, stall, exit as lap fractions.</summary>
    public const float BeforeLineEntryPct = 0.84f, BeforeLineStallPct = 0.91f, BeforeLineExitPct = 0.96f;

    public static string DriverName(int carIdx, int driver) => $"Sim Driver {carIdx:00}{(char)('A' + driver)}";
    public static int DriverUserId(int carIdx, int driver) => UserIdBase + carIdx * 10 + driver;
    public static string TeamName(int carIdx) => $"Sim Team {carIdx:00}";
    public static int TeamId(int carIdx) => TeamIdBase + carIdx;

    public static IReadOnlyList<ScenarioDefinition> All { get; } = new List<ScenarioDefinition>
    {
        Def("SC-01", "Net position", "4 cars of one class, constant 100 s pace; stops give A, B, C, D on track with B +25 s, C +48 s and D in its stall (E4)", Sc01),
        Def("SC-02", "Timed finish, multiclass", "E5: A 100, B 99, C 101 s/lap + GT3 G 110 s/lap; time expires at 3600; B stops on lap 36 losing 55 s", Sc02),
        Def("SC-03a", "Pit loss: pit lane across the line", "One car stops 25 s on lap 5 (entry 0.94, stall 0.01, exit 0.06); twin without stops", () => Sc03(beforeLine: false)),
        Def("SC-03b", "Pit loss: pit lane before the line", "One car stops 25 s on lap 5 (entry 0.84, stall 0.91, exit 0.96); twin without stops", () => Sc03(beforeLine: true)),
        Def("SC-04", "Rival stints", "Rival car 2: green stints 27, 28, 26; at its lap 92 the stint age is 11 and 70 laps remain (E3)", Sc04),
        Def("SC-05", "Double stint", "Team race: car 3 swaps driver on lap 8 without new tyres, swaps back and gets compound 1 on lap 16", Sc05),
        Def("SC-06", "Short final top-up", "Own car: 3.10 L/lap, about 3.0 L in the tank at its stop with 20 laps to go, 2.6 L/s, fills to 65.1 L (E7)", Sc06),
        Def("SC-07", "Driver swap", "Team race: car 2 swaps driver in a 35 s stop on lap 4, car 5 in a 20 s stop on lap 6 (30 s timer)", () => Sc07(107)),
        Def("SC-08", "Manual mark undo", "Base race of SC-07 for Pit Wall marks", () => Sc07(108)),
        Def("SC-09", "Late join", "Team race; the first frame comes when the leader is on lap 40", Sc09),
        Def("SC-10", "Reconnect", "Phase 2 'reconnect': sim exits 40-50 s, frozen 80-100 s", () => ScenarioLibrary.Create("reconnect").Create()),
        Def("SC-11", "CarIdx reuse", "Team race: the entry in CarIdx 7 leaves from its stall at 320 s, another entry takes CarIdx 7 at 380 s", Sc11),
        Def("SC-12", "Seek determinism", "2-hour multiclass team race with swaps, a short top-up and a stop-and-go", () => TwoHourTeamRace(112)),
        Def("SC-13", "Recording parts", "30-minute multiclass team race", () => TeamEndurance(113, 1800, 2, 4, 2)),
        Def("SC-14", "24 hours", "60 cars, 3 classes, team race, driver swaps every second stop, planned stops for 24 h", () => TeamEndurance(114, 24 * 3600, 20, 25, 15)),
        Def("SC-15", "48 hours", "As SC-14 for 48 h", () => TeamEndurance(115, 48 * 3600, 20, 25, 15)),
        Def("SC-16", "Channel overflow", "Base race: 2-hour team race", () => TwoHourTeamRace(116)),
        Def("SC-17", "Process crash", "Base race: 2-hour team race", () => TwoHourTeamRace(117)),
        Def("SC-18", "Lapping at the line", "Leader 90.909 s/lap laps a 100 s/lap car 0.5 s before the line at about 1000 s", Sc18),
        Def("SC-19", "iRacing replay frames", "Replay 60-70 s at 600 frames behind, 90-95 s at the live edge, 120-125 s at 1800 frames behind", Sc19),
        Def("SC-20", "Spectator", "Phase 2 'spectator'", () => ScenarioLibrary.Create("spectator").Create()),
        Def("SC-21", "Camera", "Team race, player drives car 3; the camera switches to another car every 5 s", Sc21),
        Def("SC-22", "Source change and loop", "Short team race that loops after 90 s in the Simulation source", Sc22, loopAfterSeconds: 90),
        Def("SC-23", "Losses at boundaries", "40 cars on one line with equal pace: every lap and the stop on lap 2 happen in the same tick; 3-lap race ends", Sc23),
        Def("SC-24", "Restart with recording", "Base race: 2-hour team race with stops for Pit Wall marks", () => TwoHourTeamRace(124)),
        Def("telemetry-loss-zero-est", "Partial telemetry (zero EstTime)",
            "Phase 2 'multiclass' without track/air temperature; CarIdxEstTime published, car 3 reports 0", TelemetryLossZeroEst),
    };

    /// <summary>The scenario with this id; unknown ids throw (a test must not silently run another scenario).</summary>
    public static ScenarioDefinition Get(string id)
        => All.FirstOrDefault(s => s.Id == id) ?? throw new ArgumentException($"Unknown Race Control scenario '{id}'", nameof(id));

    private static ScenarioDefinition Def(string id, string title, string desc, Func<RaceSimulator> f, double loopAfterSeconds = 0)
        => new() { Id = id, Title = title, Description = desc, Create = f, LoopAfterSeconds = loopAfterSeconds };

    // ---------- classes (new instances per scenario) ----------

    private static SimClass Gtp() => new() { Id = 1, ShortName = "GTP", ColorHex = "0x33ceff", EstLap = 121.0f, Shape = 0.40f };
    private static SimClass Gt3() => new() { Id = 2, ShortName = "GT3", ColorHex = "0xffda59", EstLap = 137.0f, Shape = 0.25f };
    private static SimClass Gt4() => new() { Id = 3, ShortName = "GT4", ColorHex = "0xae6bff", EstLap = 151.0f, Shape = 0.20f };

    /// <summary>Flat speed profile (Shape 0): lap fraction = fraction of the lap time, so positions follow analytically.</summary>
    private static SimClass Flat(int id, string name, float lap, string color = "0x33ceff")
        => new() { Id = id, ShortName = name, ColorHex = color, EstLap = lap, Shape = 0f };

    private static SimTeam Team(int carIdx) => new() { TeamId = TeamId(carIdx), Name = TeamName(carIdx) };

    private static SimCar Car(int idx, SimClass cls, float pace, SimTeam? team = null, int driver = 0)
    {
        int ir = 1400 + idx * 137 % 3200;
        return new SimCar
        {
            Idx = idx,
            Name = DriverName(idx, driver),
            UserId = DriverUserId(idx, driver),
            Number = idx.ToString(CultureInfo.InvariantCulture),
            CarScreenName = cls.ShortName switch { "GTP" => "Porsche 963 GTP", "GT4" => "BMW M4 GT4", "GT3" => "Mercedes-AMG GT3 2020", _ => "Sim Prototype" },
            CarPath = cls.ShortName switch { "GTP" => "porsche963gtp", "GT4" => "bmwm4gt4", "GT3" => "mercedesamgevogt3", _ => "" },
            Class = cls,
            Pace = pace,
            IRating = ir,
            Lic = ir > 3000 ? "A 3.85" : "B 2.41",
            LicColor = ir > 3000 ? "0x0153db" : "0x00c702",
            Team = team
        };
    }

    /// <summary>Planned stops with their own lengths (key = lap of <see cref="SimCar.PitOnLaps"/>).</summary>
    private static void Stops(SimCar c, params (int Lap, float Seconds)[] stops)
    {
        foreach (var (lap, seconds) in stops)
        {
            c.PitOnLaps.Add(lap);
            c.PitStopSecondsOnLap[lap] = seconds;
        }
    }

    private static void Swap(RaceSimulator sim, int carIdx, int onLap, int driver)
        => sim.DriverSwaps.Add(new SimDriverSwap { CarIdx = carIdx, OnLap = onLap, NewName = DriverName(carIdx, driver), NewUserId = DriverUserId(carIdx, driver) });

    /// <summary>Exact lap times, cars move from the first tick: positions follow from the parameters by hand.</summary>
    private static RaceSimulator Analytic(int seed) => new()
    {
        Seed = seed,
        TrackName = "Simulated Analytic Circuit",
        LapTimeNoise = 0,
        PreRaceSeconds = 0,
        TankLiters = 120f,
        PlayerStartFuel = 110f,
        RefuelTo = 110f
    };

    private static void BeforeLine(RaceSimulator sim)
    {
        sim.PitEntryPct = BeforeLineEntryPct;
        sim.PitStallPct = BeforeLineStallPct;
        sim.PitExitPct = BeforeLineExitPct;
    }

    // ---------- SC-01: E4. Through-line pit lane costs 0.072 laps (7.2 s) + stop. Grid 0.4 s apart. ----------
    // B: 2·(7.2 + 18.7) − (7.2 + 20) + 0.4 = 25.0 s; C: 2·(7.2 + 30) − 27.2 + 0.8 = 48.0 s;
    // D: 27.2 − 27.2 + 1.2 = 1.2 s before its lap-44 stop, then 4.2 s to the stall: after 64.6 s in the 81.6 s stop
    // D is 70.0 s behind with 17 s stop + 3 s exit (20 s) still to lose. Future stops: A 2, B 1, C 2, D 1.
    private static RaceSimulator Sc01()
    {
        var sim = Analytic(101);
        var cls = Flat(11, "LMP", AnalyticLapSeconds);
        var a = Car(1, cls, 1f); var b = Car(2, cls, 1f); var c = Car(3, cls, 1f); var d = Car(4, cls, 1f);
        Stops(a, (30, 20f), (60, 20f), (90, 20f));
        Stops(b, (20, 18.7f), (40, 18.7f), (70, 20f));
        Stops(c, (15, 30f), (35, 30f), (65, 30f), (95, 30f));
        Stops(d, (20, 20f), (44, 81.6f), (74, 20f));
        sim.Cars.AddRange(new[] { a, b, c, d });
        sim.PlayerIdx = 1;
        sim.Sessions.Add(new SimSession { Type = "Race", Laps = 100 });
        return sim;
    }

    // ---------- SC-02: E5. Before-line pit lane: a stop costs 0.072·lap + stop and stays within its lap. ----------
    // Early stops on lap 5 put the cars at the E5 progress at t = 3400 (grid 0.995 − 0.004·slot, progress = LapCompleted + pct):
    // A −0.005 + 3400/100 − (7.2 + 52.3)/100 = 33.40; B −0.009 + 3400/99 − (7.128 + 115.081)/99 = 33.10;
    // C −0.013 + 3400/101 − (7.272 + 63.465)/101 = 32.95; G −0.017 + 3400/110 − (7.92 + 13.21)/110 = 30.70.
    // B's stop on lap 36: 7.128 + 47.872 = 55 s.
    private static RaceSimulator Sc02()
    {
        var sim = Analytic(102);
        BeforeLine(sim);
        var proto = Flat(11, "LMP", AnalyticLapSeconds);
        var gt3 = Flat(12, "GT3", 110f, "0xffda59");
        var a = Car(1, proto, 1.00f); var b = Car(2, proto, 0.99f); var c = Car(3, proto, 1.01f); var g = Car(4, gt3, 1.00f);
        Stops(a, (5, 52.3f));
        Stops(b, (5, 115.081f), (36, 47.872f));
        Stops(c, (5, 63.465f));
        Stops(g, (5, 13.21f));
        sim.Cars.AddRange(new[] { a, b, c, g });
        sim.PlayerIdx = 4;
        sim.Sessions.Add(new SimSession { Type = "Race", Laps = 0, DurationSec = 3600 });
        return sim;
    }

    // ---------- SC-03: the same 25 s stop with the pit lane across and before the line; car 2 is a twin without stops ----------
    private static RaceSimulator Sc03(bool beforeLine)
    {
        var sim = Analytic(beforeLine ? 1032 : 1031);
        if (beforeLine) BeforeLine(sim);
        var cls = Flat(11, "LMP", AnalyticLapSeconds);
        var car = Car(1, cls, 1f);
        Stops(car, (5, 25f));
        sim.Cars.Add(car);
        sim.Cars.Add(Car(2, cls, 1f));
        sim.PlayerIdx = 1;
        sim.Sessions.Add(new SimSession { Type = "Race", Laps = 12 });
        return sim;
    }

    // ---------- SC-04: E3. Stops at the ends of laps 27, 55, 81 → stints 27, 28, 26; race 162 laps ----------
    private static RaceSimulator Sc04()
    {
        var sim = new RaceSimulator { Seed = 104, TrackName = "Simulated Short Circuit", TrackLengthKm = 2.6f };
        var cls = new SimClass { Id = 2, ShortName = "GT3", ColorHex = "0xffda59", EstLap = 60f, Shape = 0.25f };
        var player = Car(1, cls, 1.000f); var rival = Car(2, cls, 1.002f); var other = Car(3, cls, 1.004f);
        foreach (int lap in new[] { 26, 54, 80, 107, 134 }) player.PitOnLaps.Add(lap);
        foreach (int lap in new[] { 27, 55, 81, 108, 135 }) rival.PitOnLaps.Add(lap);
        foreach (int lap in new[] { 25, 52, 79, 106, 133 }) other.PitOnLaps.Add(lap);
        sim.Cars.AddRange(new[] { player, rival, other });
        sim.PlayerIdx = 1;
        sim.PlayerBurnPerLap = 1.2f;
        sim.Sessions.Add(new SimSession { Type = "Race", Laps = 162 });
        return sim;
    }

    // ---------- SC-06: E7. Player on grid 0.995 burns 3.10 L/lap over 0.005 + 5 + 0.01 laps to its stall on lap 6: ----------
    // 18.55 − 3.10·5.015 = 3.0035 L; 20 of 25 laps remain; 2.6 L/s adds 62.1 L (to 65.1 L) in 23.9 s of the 24 s stop.
    private static RaceSimulator Sc06()
    {
        var sim = Analytic(106);
        var cls = Flat(12, "GT3", AnalyticLapSeconds, "0xffda59");
        var player = Car(1, cls, 1f);
        Stops(player, (5, 24f));
        sim.Cars.Add(player);
        for (int i = 2; i <= 4; i++) sim.Cars.Add(Car(i, cls, 1.01f + (i - 2) * 0.005f));
        sim.PlayerIdx = 1;
        sim.PlayerBurnPerLap = 3.10f;
        sim.RefuelRateLps = 2.6f;
        sim.PlayerStartFuel = 18.55f;
        sim.RefuelTo = 65.1f;
        sim.TankLiters = 100f;
        sim.Sessions.Add(new SimSession { Type = "Race", Laps = 25 });
        return sim;
    }

    private static RaceSimulator TeamField(int seed, int cars, SimClass cls, int laps, double durationSec = 0)
    {
        var sim = new RaceSimulator { Seed = seed, TrackName = "Simulated Endurance Circuit", TrackLengthKm = 5.8f, TeamRacing = true };
        for (int i = 1; i <= cars; i++)
        {
            var c = Car(i, cls, 1.0f + i * 0.0025f, Team(i));
            c.PitStopSeconds = 30f;
            sim.Cars.Add(c);
        }
        sim.Sessions.Add(new SimSession { Type = "Race", Laps = laps, DurationSec = durationSec > 0 ? durationSec : 600 });
        return sim;
    }

    // ---------- SC-05: double stint ----------
    private static RaceSimulator Sc05()
    {
        var sim = TeamField(105, 6, Gt3(), laps: 24);
        sim.PlayerIdx = 3;
        var car = sim.Cars.First(c => c.Idx == 3);
        Stops(car, (8, 35f), (16, 35f));
        Swap(sim, 3, 8, driver: 1);   // tyres stay: the second stint runs on the same set
        Swap(sim, 3, 16, driver: 0);
        car.TireCompoundOnStop[16] = 1;
        foreach (var c in sim.Cars.Where(c => c.Idx != 3)) { c.PitOnLaps.Add(10); c.PitOnLaps.Add(20); }
        return sim;
    }

    // ---------- SC-07 / SC-08: driver swaps with the 30 s timer ----------
    private static RaceSimulator Sc07(int seed)
    {
        var sim = TeamField(seed, 6, Gt3(), laps: 10);
        sim.PlayerIdx = 1;
        Stops(sim.Cars.First(c => c.Idx == 2), (4, 35f));
        Swap(sim, 2, 4, driver: 1);
        Stops(sim.Cars.First(c => c.Idx == 4), (4, 25f));            // stop without a swap for comparison
        Stops(sim.Cars.First(c => c.Idx == 5), (6, 20f));
        Swap(sim, 5, 6, driver: 1);                                  // shorter than the timer: the stop lasts 30 s
        return sim;
    }

    // ---------- SC-09: late join on lap 40 ----------
    private static RaceSimulator Sc09()
    {
        var cls = new SimClass { Id = 4, ShortName = "LMP2", ColorHex = "0x4f8bff", EstLap = 90f, Shape = 0.30f };
        var sim = TeamField(109, 6, cls, laps: 0, durationSec: 3 * 3600);
        sim.PlayerIdx = 2;
        foreach (var c in sim.Cars)
            foreach (int lap in new[] { 20, 41, 62, 83, 104 }) c.PitOnLaps.Add(lap + c.Idx % 2);
        for (int idx = 1; idx <= 3; idx++) Swap(sim, idx, 20 + idx % 2, driver: 1);
        sim.JoinAtLeaderLap = 40;
        return sim;
    }

    // ---------- SC-11: CarIdx reuse. Car 7: grid 0.971, pit entry at 296.9 s, stall 308.1-338.1 s ----------
    private static RaceSimulator Sc11()
    {
        var sim = Analytic(111);
        sim.TeamRacing = true;
        var cls = Flat(11, "LMP", AnalyticLapSeconds);
        for (int i = 1; i <= 10; i++) sim.Cars.Add(Car(i, cls, 1f + (i - 1) * 0.002f, Team(i)));
        var c7 = sim.Cars.First(c => c.Idx == 7);
        c7.Pace = 1f;
        Stops(c7, (3, 30f));
        var reuse = new SimCarIdxReuse
        {
            CarIdx = 7, LeaveAt = 320, JoinAt = 380,
            Name = DriverName(70, 0), Number = "70", UserId = DriverUserId(70, 0), Team = Team(70), IRating = 2100
        };
        reuse.PitOnLaps.Add(20);
        sim.CarIdxReuses.Add(reuse);
        sim.PlayerIdx = 1;
        sim.Sessions.Add(new SimSession { Type = "Race", Laps = 40 });
        return sim;
    }

    // ---------- SC-18: lapping just before the line. Both start on 0.995; A laps B at 1000 s, B at 0.995 ----------
    private static RaceSimulator Sc18()
    {
        var sim = Analytic(118);
        sim.GridGapPct = 0f;
        var cls = Flat(11, "LMP", AnalyticLapSeconds);
        sim.Cars.Add(Car(1, cls, 1000f / 11f / AnalyticLapSeconds));   // 90.909 s per lap
        sim.Cars.Add(Car(2, cls, 1f));
        sim.PlayerIdx = 2;
        sim.Sessions.Add(new SimSession { Type = "Race", Laps = 30 });
        return sim;
    }

    // ---------- SC-19: iRacing replay frames ----------
    private static RaceSimulator Sc19()
    {
        var sim = TeamField(119, 8, Gt3(), laps: 10);
        sim.PlayerIdx = 2;
        sim.Events.Add(new SimEvent { Kind = SimEventKind.ReplayPlaying, At = 60, Until = 70, Value = 600 });
        sim.Events.Add(new SimEvent { Kind = SimEventKind.ReplayPlaying, At = 90, Until = 95, Value = 0 });
        sim.Events.Add(new SimEvent { Kind = SimEventKind.ReplayPlaying, At = 120, Until = 125, Value = 1800 });
        return sim;
    }

    // ---------- SC-21: camera follows other cars every 5 s; the player stays in car 3 ----------
    private static RaceSimulator Sc21()
    {
        var sim = TeamField(121, 8, Gt3(), laps: 10);
        sim.PlayerIdx = 3;
        int[] others = { 1, 2, 4, 5, 6, 7, 8 };
        for (int k = 0; k < 120; k++)
            sim.Events.Add(new SimEvent { Kind = SimEventKind.Camera, At = 5 + k * 5, CarIdx = others[k % others.Length] });
        return sim;
    }

    // ---------- SC-22: short race for source switching and the playback loop ----------
    private static RaceSimulator Sc22()
    {
        var sim = TeamField(122, 6, Gt3(), laps: 3);
        sim.PlayerIdx = 1;
        return sim;
    }

    // ---------- SC-23: bursts — 40 cars on one line, equal pace, exact lap times ----------
    private static RaceSimulator Sc23()
    {
        var sim = Analytic(123);
        sim.GridGapPct = 0f;
        sim.TeamRacing = true;
        var cls = Flat(11, "LMP", 60f);
        for (int i = 1; i <= 40; i++)
        {
            var c = Car(i, cls, 1f, Team(i));
            Stops(c, (2, 5f));
            sim.Cars.Add(c);
        }
        sim.PlayerIdx = 1;
        sim.Sessions.Add(new SimSession { Type = "Race", Laps = 3 });
        return sim;
    }

    // ---------- endurance team races: SC-12, SC-13, SC-14, SC-15, SC-16, SC-17, SC-24 ----------

    /// <summary>
    /// Multiclass team race. Stints: GTP 28, GT3 25, GT4 24 laps (offset by CarIdx mod 3), 40 s stops planned over the
    /// whole duration; every second stop swaps the driver (3 drivers per team, so each driver does double stints).
    /// </summary>
    private static RaceSimulator TeamEndurance(int seed, double durationSec, int nGtp, int nGt3, int nGt4,
        int driversPerTeam = 3, int swapEveryStops = 2, float stopSeconds = 40f)
    {
        var sim = new RaceSimulator
        {
            Seed = seed,
            TrackName = "Simulated Endurance Circuit",
            TrackLengthKm = 5.8f,
            TeamRacing = true,
            TankLiters = 106f,
            TankRestrictionPct = 0.88f,
            PlayerStartFuel = 90f,
            RefuelTo = 93f
        };
        int idx = 1;
        void AddGroup(SimClass cls, int n, int stint)
        {
            for (int k = 0; k < n; k++, idx++)
            {
                var car = Car(idx, cls, 1f + k * 0.0025f, Team(idx));
                car.PitStopSeconds = stopSeconds;
                int laps = (int)Math.Ceiling(durationSec / (cls.EstLap * car.Pace)) + 1;
                int stopNo = 0;
                for (int lap = stint + idx % 3; lap < laps; lap += stint)
                {
                    car.PitOnLaps.Add(lap);
                    stopNo++;
                    if (swapEveryStops > 0 && driversPerTeam > 1 && stopNo % swapEveryStops == 0)
                        Swap(sim, idx, lap, (stopNo / swapEveryStops) % driversPerTeam);
                }
                sim.Cars.Add(car);
            }
        }
        AddGroup(Gtp(), nGtp, 28);
        AddGroup(Gt3(), nGt3, 25);
        AddGroup(Gt4(), nGt4, 24);
        sim.PlayerIdx = nGt3 > 0 ? nGtp + 1 : 1;
        sim.Sessions.Add(new SimSession { Type = "Race", Laps = 0, DurationSec = durationSec });
        return sim;
    }

    /// <summary>2-hour team race; rivals also make a short top-up (car 6, 6 s at its first stop) and a stop-and-go (car 9, 2 s on lap 12).</summary>
    private static RaceSimulator TwoHourTeamRace(int seed)
    {
        var sim = TeamEndurance(seed, 7200, 4, 6, 2);
        var topUp = sim.Cars.First(c => c.Idx == 6);
        topUp.PitStopSecondsOnLap[topUp.PitOnLaps.Min()] = 6f;
        Stops(sim.Cars.First(c => c.Idx == 9), (12, 2f));
        return sim;
    }

    // ---------- the 'telemetry-loss' description promises a car with zero EstTime; this scenario provides it ----------
    private static RaceSimulator TelemetryLossZeroEst()
    {
        var sim = ScenarioLibrary.Create("multiclass").Create();
        sim.MissingVars.Add("TrackTempCrew");
        sim.MissingVars.Add("AirTemp");
        sim.ZeroEstTimeCars.Add(3);
        return sim;
    }
}
