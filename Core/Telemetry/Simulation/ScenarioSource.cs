using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using ApexHUD.Core.Telemetry.Sdk;

namespace ApexHUD.Core.Telemetry.Simulation;

/// <summary>Telemetry source backed by a <see cref="RaceSimulator"/> scenario. Paced at 60 Hz × Speed.</summary>
public sealed class ScenarioSource : ITelemetrySource
{
    private readonly Func<RaceSimulator> _factory;
    private RaceSimulator _sim;
    private readonly Stopwatch _wall = new();
    private double _simTimeAtWallStart;
    private bool _connected;
    private int _lastTick = -1;

    public ScenarioSource(ScenarioDefinition def)
    {
        Definition = def;
        _factory = def.Create;
        _sim = _factory();
    }

    public ScenarioDefinition Definition { get; }
    public RaceSimulator Simulator => _sim;
    public DataSourceKind Kind => DataSourceKind.Simulation;
    public string Description => "SIM " + Definition.Title;
    public bool IsConnected => _connected;
    public int SessionInfoVersion => _sim.SessionInfoVersion;
    public double Speed { get; set; } = 1.0;
    public bool Paused { get; set; }
    /// <summary>Tests: step exactly one tick per ReadNext without sleeping.</summary>
    public bool Unpaced { get; set; }
    public bool Loop { get; set; } = true;

    public bool TryConnect()
    {
        if (_connected) return true;
        if (!_wall.IsRunning) { _wall.Restart(); _simTimeAtWallStart = _sim.Time; }
        if (_sim.IsSimExited)
        {
            AdvanceToWallClock(); // the scenario clock keeps running while the "sim" is closed
            if (_sim.IsSimExited) return false;
        }
        _connected = true;
        return true;
    }

    private void AdvanceToWallClock()
    {
        if (Unpaced) { _sim.Step(); return; }
        double target = _simTimeAtWallStart + _wall.Elapsed.TotalSeconds * Speed;
        int guard = 0;
        while (_sim.Time < target && guard++ < 20000) _sim.Step();
    }

    /// <summary>Changes speed without a time jump.</summary>
    public void SetSpeed(double speed)
    {
        speed = Math.Clamp(speed, 0.25, 16);
        if (Math.Abs(speed - Speed) < 1e-9) return;
        _simTimeAtWallStart = _sim.Time;
        _wall.Restart();
        Speed = speed;
    }

    public void Disconnect() => _connected = false;

    public void Restart()
    {
        _sim = _factory();
        _lastTick = -1;
        _wall.Restart();
        _simTimeAtWallStart = 0;
    }

    public FrameReadResult ReadNext(int timeoutMs, out TelemetryFrame? frame) => ReadNext(timeoutMs, out frame, System.Threading.CancellationToken.None);

    public FrameReadResult ReadNext(int timeoutMs, out TelemetryFrame? frame, System.Threading.CancellationToken cancel)
    {
        frame = null;
        if (!_connected) return FrameReadResult.Disconnected;

        if (Paused)
        {
            cancel.WaitHandle.WaitOne(Math.Clamp(timeoutMs, 1, 16));
            return FrameReadResult.NoNewData;
        }

        if (!Unpaced && cancel.WaitHandle.WaitOne(Math.Clamp(timeoutMs, 1, 16))) return FrameReadResult.NoNewData;
        AdvanceToWallClock();

        if (Loop && Definition.LoopAfterSeconds > 0 && _sim.Time > Definition.LoopAfterSeconds) Restart();

        if (_sim.IsSimExited)
        {
            _connected = false;
            return FrameReadResult.Disconnected;
        }

        var f = _sim.Frame;
        if (f.Tick == _lastTick) return FrameReadResult.NoNewData; // frozen sim
        _lastTick = f.Tick;
        frame = f;
        return FrameReadResult.NewFrame;
    }

    public string GetSessionInfoYaml() => _sim.Yaml;

    public void Dispose() => _connected = false;
}

public sealed class ScenarioDefinition
{
    public string Id = "";
    public string Title = "";
    public string Description = "";
    public double LoopAfterSeconds;
    public Func<RaceSimulator> Create = () => new RaceSimulator();
}

/// <summary>The deterministic test scenarios (also selectable in the Hub as data source).</summary>
public static class ScenarioLibrary
{
    private static readonly SimClass Gt3 = new() { Id = 2, ShortName = "GT3", ColorHex = "0xffda59", EstLap = 137.0f, Shape = 0.25f };
    private static readonly SimClass Gtp = new() { Id = 1, ShortName = "GTP", ColorHex = "0x33ceff", EstLap = 121.0f, Shape = 0.40f };
    private static readonly SimClass Gt4 = new() { Id = 3, ShortName = "GT4", ColorHex = "0xae6bff", EstLap = 151.0f, Shape = 0.20f };

    private static readonly string[] Names =
    {
        "Alex Moreno", "Jonas Lindqvist", "Priya Raman", "Tomasz Wrobel", "Kenji Sato", "Lucia Ferreira",
        "Marek Novak", "Hannah Becker", "Diego Alvarez", "Sofia Kowalska", "Liam O'Connor", "Nadia Petrova",
        "Oliver Grant", "Yusuf Demir", "Emma Laurent", "Rafael Costa", "Ines Martins", "Viktor Hale",
        "Chloe Dubois", "Mateo Rossi", "Aiko Tanaka", "Bram de Vries", "Freya Nilsson", "Konstantin Volkov-Aleksandrovich"
    };

    public static IReadOnlyList<ScenarioDefinition> All { get; } = new List<ScenarioDefinition>
    {
        Def("gt3-race", "GT3 race", "12 GT3 cars, 15-lap race", () => Field(Gt3, 12, laps: 15)),
        Def("multiclass", "GTP + GT3", "Multiclass: 6 GTP + 10 GT3, player in GT3", () => Multi()),
        Def("lapped", "Lapped traffic", "Player GTP lapping a slow GT4 field", () => Lapped()),
        Def("pit-refuel", "Pit stop & refuel", "Player pits at the end of lap 3 and refuels", () => PitRefuel()),
        Def("overtakes", "Overtaking", "Player 2.5% faster, starts last", () => Overtakes()),
        Def("yellow", "Full-course yellow", "Caution between 60 s and 200 s", () => Yellow()),
        Def("invalid-lap", "Invalid lap", "Player off track on lap 2", () => Invalid()),
        Def("reconnect", "Sim restart", "Sim exits at 40 s, back at 50 s; hangs (frozen tick) 80–100 s", () => Reconnect()),
        Def("finish", "Race finish", "3-lap race to the checkered flag", () => Field(Gt3, 10, laps: 3)),
        Def("sessions", "Practice → Qualify → Race", "Short practice and qualifying, then race", () => Sessions()),
        Def("telemetry-loss", "Partial telemetry", "No CarIdxEstTime / temps; one car with zero EstTime", () => Loss()),
        Def("spectator", "Spectating / camera", "Player is a spectator; camera cycles cars", () => Spectator()),
        Def("endurance", "Endurance (timed)", "2-hour timed multiclass race with stops", () => Endurance()),
    };

    public static ScenarioDefinition Create(string id)
        => All.FirstOrDefault(s => s.Id == id) ?? All[1];

    private static ScenarioDefinition Def(string id, string title, string desc, Func<RaceSimulator> f)
        => new() { Id = id, Title = title, Description = desc, Create = f };

    private static SimCar Car(int idx, SimClass cls, float pace, int ir)
        => new()
        {
            Idx = idx,
            Name = Names[idx % Names.Length],
            Number = (idx * 7 % 97 + 1).ToString(),
            CarScreenName = cls == Gtp ? "Porsche 963 GTP" : cls == Gt4 ? "BMW M4 GT4" : "Mercedes-AMG GT3 2020",
            CarPath = cls == Gtp ? "porsche963gtp" : cls == Gt4 ? "bmwm4gt4" : "mercedesamgevogt3",
            Class = cls,
            Pace = pace,
            IRating = ir,
            Lic = ir > 3000 ? "A 3.85" : "B 2.41",
            LicColor = ir > 3000 ? "0x0153db" : "0x00c702"
        };

    private static RaceSimulator Field(SimClass cls, int n, int laps = 0, double duration = 1800, int player = 4)
    {
        var sim = new RaceSimulator { TrackName = "Simulated GP Circuit", PlayerIdx = player };
        for (int i = 1; i <= n; i++) sim.Cars.Add(Car(i, cls, 1.0f + i * 0.0025f, 4200 - i * 180));
        sim.Sessions.Add(new SimSession { Type = "Race", Laps = laps, DurationSec = duration });
        return sim;
    }

    private static RaceSimulator Multi()
    {
        var sim = new RaceSimulator { TrackName = "Simulated Endurance Circuit", PlayerIdx = 10, TrackLengthKm = 5.8f };
        for (int i = 1; i <= 6; i++) sim.Cars.Add(Car(i, Gtp, 1.0f + i * 0.003f, 5200 - i * 200));
        for (int i = 7; i <= 16; i++) sim.Cars.Add(Car(i, Gt3, 1.0f + (i - 7) * 0.0025f, 3600 - (i - 7) * 150));
        sim.Sessions.Add(new SimSession { Type = "Race", Laps = 20 });
        return sim;
    }

    private static RaceSimulator Lapped()
    {
        var sim = new RaceSimulator { PlayerIdx = 1 };
        sim.Cars.Add(Car(1, Gtp, 1.0f, 4800));
        for (int i = 2; i <= 9; i++) { var c = Car(i, Gt4, 1.0f + i * 0.004f, 2200); c.StartPct = 0f; sim.Cars.Add(c); }
        sim.Sessions.Add(new SimSession { Type = "Race", Laps = 25 });
        return sim;
    }

    private static RaceSimulator PitRefuel()
    {
        var sim = Field(Gt3, 8, laps: 12);
        sim.PlayerStartFuel = 14f;
        sim.RefuelTo = 60f;
        sim.Player.PitOnLaps.Add(3);
        sim.Player.PitStopSeconds = 22f;
        sim.Cars.First(c => c.Idx == 2).PitOnLaps.Add(5);
        return sim;
    }

    private static RaceSimulator Overtakes()
    {
        var sim = Field(Gt3, 10, laps: 10, player: 10);
        sim.Player.Pace = 0.975f;
        return sim;
    }

    private static RaceSimulator Yellow()
    {
        var sim = Field(Gt3, 10, laps: 15);
        sim.Events.Add(new SimEvent { Kind = SimEventKind.Caution, At = 60, Until = 200 });
        return sim;
    }

    private static RaceSimulator Invalid()
    {
        var sim = Field(Gt3, 8, laps: 10);
        sim.Events.Add(new SimEvent { Kind = SimEventKind.OffTrack, CarIdx = sim.PlayerIdx, At = 200, Until = 203 });
        return sim;
    }

    private static RaceSimulator Reconnect()
    {
        var sim = Field(Gt3, 8, laps: 15);
        sim.Events.Add(new SimEvent { Kind = SimEventKind.SimExit, At = 40, Until = 50 });
        sim.Events.Add(new SimEvent { Kind = SimEventKind.Freeze, At = 80, Until = 100 });
        return sim;
    }

    private static RaceSimulator Sessions()
    {
        var sim = Field(Gt3, 10, laps: 8);
        sim.Sessions.Clear();
        sim.Sessions.Add(new SimSession { Type = "Practice", DurationSec = 420 });
        sim.Sessions.Add(new SimSession { Type = "Lone Qualify", DurationSec = 320 });
        sim.Sessions.Add(new SimSession { Type = "Race", Laps = 8 });
        foreach (var c in sim.Cars) c.StartPct = 0.05f + c.Idx * 0.02f;
        return sim;
    }

    private static RaceSimulator Loss()
    {
        var sim = Multi();
        sim.MissingVars.Add("CarIdxEstTime");
        sim.MissingVars.Add("TrackTempCrew");
        sim.MissingVars.Add("AirTemp");
        return sim;
    }

    private static RaceSimulator Spectator()
    {
        var sim = Multi();
        var spec = new SimCar { Idx = 40, Name = "Spectator", Number = "0", Class = Gt3, IsSpectator = true, IRating = 0, Lic = "" };
        sim.Cars.Add(spec);
        sim.PlayerIdx = 40;
        for (int k = 0; k < 20; k++)
            sim.Events.Add(new SimEvent { Kind = SimEventKind.Camera, At = 5 + k * 10, CarIdx = 1 + (k * 5) % 16 });
        return sim;
    }

    private static RaceSimulator Endurance()
    {
        var sim = Multi();
        sim.Sessions.Clear();
        sim.Sessions.Add(new SimSession { Type = "Race", Laps = 0, DurationSec = 7200 });
        sim.TankLiters = 106f;
        sim.TankRestrictionPct = 0.88f;
        sim.PlayerStartFuel = 90f;
        sim.RefuelTo = 93f;
        foreach (var c in sim.Cars)
        {
            c.PitStopSeconds = 40f; // full refuel at ~2.4 L/s
            for (int lap = 27; lap < 80; lap += 27) c.PitOnLaps.Add(lap + c.Idx % 3);
        }
        return sim;
    }
}
