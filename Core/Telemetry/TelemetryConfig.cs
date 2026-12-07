using System;
using ApexHUD.Core.Settings;

namespace ApexHUD.Core.Telemetry;

public enum SourceChoice
{
    Live,
    /// <summary>Classic showcase demo (ready-made snapshots).</summary>
    Showcase,
    Scenario,
    Playback
}

/// <summary>
/// Immutable telemetry configuration. Built on the UI thread from <see cref="AppSettings"/> and published to the
/// worker in one atomic write, so the worker never reads half-updated settings (e.g. DemoMode already changed but
/// DemoSource not yet) and never touches the mutable settings object.
/// </summary>
public sealed record TelemetryConfig
{
    public SourceChoice Source { get; init; } = SourceChoice.Live;
    public string ScenarioId { get; init; } = "";
    public string PlaybackFile { get; init; } = "";
    public double SimulationSpeed { get; init; } = 1.0;
    /// <summary>FILE PLAYBACK starts over at the end (otherwise it stops on the last frame).</summary>
    public bool PlaybackLoop { get; init; } = true;
    public bool RecordLive { get; init; }
    /// <summary>Recording stops when the recordings folder reaches this size (nothing is deleted).</summary>
    public int RecordingFolderLimitGb { get; init; } = 5;
    public double FuelMarginLaps { get; init; } = 1.0;
    public string FuelCalcMode { get; init; } = "Avg";
    /// <summary>User refuel flow, L/s (0 = measured rates only).</summary>
    public float FuelRefuelRateLps { get; init; }
    public bool FuelTimedRaceExtraLap { get; init; }
    public int RelativeCarsEachSide { get; init; } = 4;
    public int StandingsMaxRows { get; init; } = 10;
    /// <summary>
    /// Race Control collects history: the telemetry thread extracts events and passes them to the channel of
    /// <see cref="TelemetryServiceOptions.RaceEvents"/> (01 §3.1, 05 §5). Set by <c>App</c> with <c>with</c> while
    /// <c>RaceControlHost</c> runs; not read from <see cref="AppSettings"/>. Without a channel it changes nothing.
    /// <para>Not part of <see cref="SourceKey"/>: switching Race Control on or off never starts a new generation and never
    /// resets the overlays.</para>
    /// </summary>
    public bool EmitRaceEvents { get; init; }

    /// <summary>Identity of the data source: a change means "switch source" (new generation).</summary>
    public string SourceKey => Source switch
    {
        SourceChoice.Scenario => "scenario:" + ScenarioId,
        SourceChoice.Playback => "playback:" + PlaybackFile,
        SourceChoice.Showcase => "showcase",
        _ => "live"
    };

    public static TelemetryConfig FromSettings(AppSettings s)
    {
        SourceChoice source = !s.DemoMode
            ? SourceChoice.Live
            : s.DemoSource switch
            {
                "Scenario" => SourceChoice.Scenario,
                "Playback" when !string.IsNullOrWhiteSpace(s.PlaybackFile) => SourceChoice.Playback,
                _ => SourceChoice.Showcase
            };
        return new TelemetryConfig
        {
            Source = source,
            ScenarioId = s.DemoScenario ?? "",
            PlaybackFile = s.PlaybackFile ?? "",
            SimulationSpeed = Math.Clamp(double.IsFinite(s.SimulationSpeed) ? s.SimulationSpeed : 1.0, 0.25, 16.0),
            PlaybackLoop = s.PlaybackLoop,
            RecordLive = s.RecordLiveTelemetry,
            RecordingFolderLimitGb = Math.Clamp(s.RecordingFolderLimitGb, 1, 500),
            FuelMarginLaps = Math.Clamp(double.IsFinite(s.FuelSafetyMarginLaps) ? s.FuelSafetyMarginLaps : 1.0, 0.0, 5.0),
            FuelCalcMode = string.IsNullOrWhiteSpace(s.FuelCalcMode) ? "Avg" : s.FuelCalcMode,
            FuelRefuelRateLps = s.FuelRefuelRateLps is >= 0.3f and <= 15f ? s.FuelRefuelRateLps : 0f,
            FuelTimedRaceExtraLap = s.FuelTimedRaceExtraLap,
            RelativeCarsEachSide = Math.Clamp(s.RelativeCarsEachSide, 1, 6),
            StandingsMaxRows = Math.Clamp(s.StandingsMaxRows, 4, 40)
        };
    }
}
