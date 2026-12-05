using ApexHUD.Core.Telemetry;
using ApexHUD.Core.Telemetry.Sdk;
using ApexHUD.Core.Telemetry.Simulation;

namespace ApexHUD.Tests;

/// <summary>Runs a simulated scenario through the production <see cref="SnapshotBuilder"/>, frame by frame.</summary>
internal sealed class PipelineHarness
{
    public RaceSimulator Sim { get; }
    public SnapshotBuilder Builder { get; } = new();
    public BuildOptions Options { get; } = new() { HeavyIntervalFrames = 1, RelativeCarsEachSide = 4, StandingsMaxRows = 40 };
    public TelemetrySnapshot? Last { get; private set; }

    static PipelineHarness() => ApexHUD.Core.Diagnostics.Log.FilePath = null;

    public PipelineHarness(string scenarioId) : this(ScenarioLibrary.Create(scenarioId).Create()) { }
    public PipelineHarness(RaceSimulator sim) { Sim = sim; }

    /// <summary>Advances <paramref name="seconds"/> of sim time; invokes <paramref name="onSnap"/> for each published snapshot.</summary>
    public void Run(double seconds, Action<TelemetrySnapshot>? onSnap = null)
    {
        int frames = (int)Math.Round(seconds * RaceSimulator.Hz);
        for (int i = 0; i < frames; i++)
        {
            Sim.Step();
            if (Sim.IsSimExited || Sim.IsFrozen) continue;
            Builder.UpdateSessionInfo(Sim.SessionInfoVersion, () => Sim.Yaml);
            var snap = Builder.Build(Sim.Frame, Options);
            if (snap == null) continue;
            Last = snap;
            onSnap?.Invoke(snap);
        }
    }

    public void RunUntil(Func<TelemetrySnapshot, bool> condition, double maxSeconds, Action<TelemetrySnapshot>? onSnap = null)
    {
        int frames = (int)(maxSeconds * RaceSimulator.Hz);
        for (int i = 0; i < frames; i++)
        {
            Sim.Step();
            if (Sim.IsSimExited || Sim.IsFrozen) continue;
            Builder.UpdateSessionInfo(Sim.SessionInfoVersion, () => Sim.Yaml);
            var snap = Builder.Build(Sim.Frame, Options);
            if (snap == null) continue;
            Last = snap;
            onSnap?.Invoke(snap);
            if (condition(snap)) return;
        }
        throw new Xunit.Sdk.XunitException($"Condition not met within {maxSeconds} s of sim time");
    }
}
