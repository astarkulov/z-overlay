using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using ApexHUD.Core.Settings;
using ApexHUD.Core.Telemetry;
using ApexHUD.Core.Telemetry.Sdk;
using ApexHUD.Core.Telemetry.Simulation;
using Xunit.Abstractions;

namespace ApexHUD.Tests;

[Collection("Service")] // touches static StallTimeout
public class ServiceTests
{
    /// <summary>
    /// Full TelemetryService loop (the production thread) against the "reconnect" scenario at 16×:
    /// sim exit 40–50 s and a hung sim (frozen tick) 80–100 s. Verifies the state machine and that no
    /// stale data is published while the sim is gone or hung.
    /// </summary>
    [Fact]
    public void Disconnect_and_hang_are_detected_and_recovered()
    {
        ApexHUD.Core.Diagnostics.Log.FilePath = null;
        var oldStall = TelemetryService.StallTimeout;
        TelemetryService.StallTimeout = TimeSpan.FromSeconds(0.6);
        var settings = new AppSettings { DemoMode = true, DemoSource = "Scenario", DemoScenario = "reconnect", SimulationSpeed = 16 };
        var states = new ConcurrentQueue<(ConnectionState State, bool Connected, int Rel)>();
        using var svc = new TelemetryService(settings);
        svc.SnapshotReady += s => states.Enqueue((s.State, s.IsConnected, s.Relative.Count));
        try
        {
            svc.Start();
            var sw = Stopwatch.StartNew();
            while (sw.Elapsed < TimeSpan.FromSeconds(12))
            {
                Thread.Sleep(100);
                if (svc.Scenario?.Simulator.Time > 110) break;
            }
        }
        finally
        {
            svc.Dispose();
            TelemetryService.StallTimeout = oldStall;
        }

        var seq = new List<ConnectionState>();
        foreach (var (st, _, _) in states)
            if (seq.Count == 0 || seq[^1] != st) seq.Add(st);

        // Must see: driving -> disconnected (exit) -> driving -> reconnecting (hang) -> driving
        int a = seq.IndexOf(ConnectionState.OnTrack);
        int b = seq.FindIndex(a + 1, s => s == ConnectionState.Disconnected);
        int c = seq.FindIndex(Math.Max(0, b) + 1, s => s == ConnectionState.OnTrack);
        int d = seq.FindIndex(Math.Max(0, c) + 1, s => s == ConnectionState.Reconnecting);
        int e = seq.FindIndex(Math.Max(0, d) + 1, s => s == ConnectionState.OnTrack);
        Assert.True(a >= 0 && b > a && c > b && d > c && e > d, "state sequence: " + string.Join(" > ", seq));

        // While disconnected / reconnecting nothing stale is published
        Assert.All(states.Where(x => x.State is ConnectionState.Disconnected or ConnectionState.Reconnecting),
            x => { Assert.False(x.Connected); Assert.Equal(0, x.Rel); });
    }

    [Fact]
    public void Showcase_demo_is_flagged_as_demo()
    {
        var settings = new AppSettings { DemoMode = true, DemoSource = "Showcase" };
        TelemetrySnapshot? got = null;
        using var svc = new TelemetryService(settings);
        svc.SnapshotReady += s => got ??= s;
        svc.Start();
        var sw = Stopwatch.StartNew();
        while (got == null && sw.Elapsed < TimeSpan.FromSeconds(3)) Thread.Sleep(20);
        Assert.NotNull(got);
        Assert.True(got!.IsDemo);
        Assert.Equal(DataSourceKind.Demo, got.Source);
    }
}

public class SoakAndPerformanceTests
{
    private readonly ITestOutputHelper _out;
    public SoakAndPerformanceTests(ITestOutputHelper output) { _out = output; ApexHUD.Core.Diagnostics.Log.FilePath = null; }

    /// <summary>2-hour timed multiclass endurance race with pit stops, run unpaced (≈432 000 frames).</summary>
    [Fact]
    [Trait("Category", "Soak")]
    public void Endurance_two_hours_no_errors_and_bounded_memory()
    {
        var h = new PipelineHarness("endurance");
        h.Options.HeavyIntervalFrames = 4; // production setting
        long frames = 0;
        long memAfterWarmup = 0;
        int playerStopsSeen = 0;
        bool prevPit = false;
        float maxFuel = 0, minFuel = float.MaxValue;

        h.Run(7400, s =>
        {
            frames++;
            if (frames % 600 == 0) ScenarioTests.AssertInvariants(s);
            bool pit = s.State == ConnectionState.InPits;
            if (pit && !prevPit) playerStopsSeen++;
            prevPit = pit;
            maxFuel = Math.Max(maxFuel, s.Fuel.FuelLevelLiters);
            if (s.Session.SessionState == 4) minFuel = Math.Min(minFuel, s.Fuel.FuelLevelLiters);
            if (frames == 60 * 600) { GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); memAfterWarmup = GC.GetTotalMemory(true); }
        });

        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        long memEnd = GC.GetTotalMemory(true);
        _out.WriteLine($"frames={frames} memAfter10min={memAfterWarmup / 1024} KB memEnd={memEnd / 1024} KB stops={playerStopsSeen}");

        Assert.True(frames > 400_000);
        Assert.True(h.Last!.Session.IsSessionFinished, "timed race did not finish");
        // Player GT3 (~137 s laps) runs ~52 laps in 2 h with one planned stop (lap 28) on a 90 L start
        Assert.Equal(1, playerStopsSeen);
        Assert.True(minFuel > 0.5f, $"ran dry: {minFuel}");
        Assert.True(maxFuel <= 106f * 0.88f + 0.01f, "fuel exceeded restricted tank");
        Assert.Equal(FuelConfidence.Good, h.Last.Fuel.Confidence);
        Assert.True(h.Last.Fuel.IsTimedRace);
        // Memory must not grow with session length (allow 4 MB slack for GC/JIT noise)
        Assert.True(memEnd - memAfterWarmup < 4 * 1024 * 1024, $"memory grew {(memEnd - memAfterWarmup) / 1024} KB");
    }

    /// <summary>
    /// Measures the per-frame cost of the snapshot pipeline (excluding the simulator) and allocations.
    /// HeavyIntervalFrames=1 reproduces the v1.2.2 behaviour (standings/relative rebuilt on every 60 Hz frame);
    /// 4 is the v1.3 production setting. Results are written to TestResults/perf.json.
    /// </summary>
    [Fact]
    [Trait("Category", "Performance")]
    public void Pipeline_cost_per_frame()
    {
        var results = new Dictionary<string, object>();
        foreach (int interval in new[] { 1, 4 })
        {
            var sim = ScenarioLibrary.Create("multiclass").Create();
            var builder = new SnapshotBuilder();
            var opt = new BuildOptions { HeavyIntervalFrames = interval, StandingsMaxRows = 10 };
            for (int i = 0; i < 1200; i++) // warm-up 20 s
            {
                sim.Step();
                builder.UpdateSessionInfo(sim.SessionInfoVersion, () => sim.Yaml);
                builder.Build(sim.Frame, opt);
            }

            const int N = 18000; // 5 minutes of 60 Hz
            var frames = new List<ApexHUD.Core.Telemetry.Sdk.TelemetryFrame>(N);
            for (int i = 0; i < N; i++) { sim.Step(); frames.Add(sim.Frame.Clone()); }
            string yaml = sim.Yaml;
            int ver = sim.SessionInfoVersion;

            long alloc0 = GC.GetAllocatedBytesForCurrentThread();
            int gc0 = GC.CollectionCount(0);
            var sw = Stopwatch.StartNew();
            var perFrame = new double[N];
            for (int i = 0; i < N; i++)
            {
                long t0 = Stopwatch.GetTimestamp();
                builder.UpdateSessionInfo(ver, () => yaml);
                builder.Build(frames[i], opt);
                perFrame[i] = (Stopwatch.GetTimestamp() - t0) * 1e6 / Stopwatch.Frequency;
            }
            sw.Stop();
            long alloc = GC.GetAllocatedBytesForCurrentThread() - alloc0;
            Array.Sort(perFrame);
            var r = new
            {
                heavyIntervalFrames = interval,
                frames = N,
                meanMicros = Math.Round(sw.Elapsed.TotalMilliseconds * 1000 / N, 1),
                p50Micros = Math.Round(perFrame[N / 2], 1),
                p99Micros = Math.Round(perFrame[(int)(N * 0.99)], 1),
                maxMicros = Math.Round(perFrame[^1], 1),
                allocBytesPerFrame = alloc / N,
                gen0PerMinute = Math.Round((GC.CollectionCount(0) - gc0) / (N / 3600.0), 1),
                cpuPercentOfOneCoreAt60Hz = Math.Round(sw.Elapsed.TotalSeconds / (N / 60.0) * 100, 3)
            };
            results[$"interval{interval}"] = r;
            _out.WriteLine(JsonSerializer.Serialize(r));
        }

        results["machine"] = new
        {
            Environment.ProcessorCount,
            os = Environment.OSVersion.VersionString,
            runtime = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
            cpu = Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER"),
            build =
#if DEBUG
                "Debug"
#else
                "Release"
#endif
        };
        string dir = Path.Combine(AppContext.BaseDirectory, "TestResults");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "perf.json"), JsonSerializer.Serialize(results, new JsonSerializerOptions { WriteIndented = true }));

        // Budget: well under 1 ms per frame (60 Hz frame = 16.7 ms)
        dynamic prod = results["interval4"];
        Assert.True((double)prod.meanMicros < 1000, "pipeline too slow");
    }
}
