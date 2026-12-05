using System;
using System.Threading;

namespace ApexHUD.Core.Telemetry.Sdk;

public enum DataSourceKind
{
    /// <summary>Live iRacing shared memory.</summary>
    Live = 0,
    /// <summary>Classic showcase demo (ready-made snapshots, no calculation pipeline).</summary>
    Demo = 1,
    /// <summary>Deterministic synthetic scenario rendered as irsdk frames (runs the real pipeline).</summary>
    Simulation = 2,
    /// <summary>Playback of a recorded telemetry file (runs the real pipeline).</summary>
    Playback = 3
}

public enum FrameReadResult
{
    /// <summary>A frame with a new tick was produced.</summary>
    NewFrame,
    /// <summary>Source is alive but there is no new frame yet (timeout / paused playback).</summary>
    NoNewData,
    /// <summary>Source is gone (sim closed, end of file without loop, read failure).</summary>
    Disconnected
}

/// <summary>
/// A provider of irsdk-format telemetry frames plus the SessionInfo YAML.
/// Implemented by live shared memory, the recording player and the scenario simulator, so every source
/// runs through the exact same <see cref="SnapshotBuilder"/> calculations.
///
/// Threading and ownership contract:
///  * a source is used by one thread at a time (the telemetry worker owns it, including Dispose);
///  * every blocking call honours the cancellation token and returns promptly once it fires;
///  * the frame returned by ReadNext stays valid only until the next ReadNext / Disconnect / Dispose call on the
///    same source (live sources reuse one buffer); keep a copy (<see cref="TelemetryFrame.Clone"/>) to retain it;
///  * Dispose is idempotent.
/// </summary>
public interface ITelemetrySource : IDisposable
{
    DataSourceKind Kind { get; }
    string Description { get; }
    bool IsConnected { get; }

    /// <summary>Attempts to (re)open the source. Cheap to call repeatedly.</summary>
    bool TryConnect();
    bool TryConnect(CancellationToken cancel) => !cancel.IsCancellationRequested && TryConnect();
    void Disconnect();

    /// <summary>Waits up to <paramref name="timeoutMs"/> for the next frame.</summary>
    FrameReadResult ReadNext(int timeoutMs, out TelemetryFrame? frame);

    /// <summary>
    /// Waits up to <paramref name="timeoutMs"/> for the next frame; returns <see cref="FrameReadResult.NoNewData"/>
    /// as soon as <paramref name="cancel"/> fires.
    /// </summary>
    FrameReadResult ReadNext(int timeoutMs, out TelemetryFrame? frame, CancellationToken cancel);

    /// <summary>irsdk SessionInfoUpdate counter: changes whenever the YAML changes.</summary>
    int SessionInfoVersion { get; }
    string GetSessionInfoYaml();
}
