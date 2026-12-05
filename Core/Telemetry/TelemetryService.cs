using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using ApexHUD.Core.Diagnostics;
using ApexHUD.Core.Settings;
using ApexHUD.Core.Telemetry.Replay;
using ApexHUD.Core.Telemetry.Sdk;
using ApexHUD.Core.Telemetry.Simulation;

namespace ApexHUD.Core.Telemetry;

/// <summary>
/// The one telemetry loop of the app (a single background thread — widgets never poll on their own).
///
/// Sources: live iRacing shared memory, the classic showcase demo, a deterministic simulated scenario or a
/// recorded file. Every non-showcase source runs through the same <see cref="SnapshotBuilder"/>.
///
/// Robustness:
///  * frames are only published when the irsdk tick advances (no duplicate processing);
///  * if a connected live source stops producing frames for <see cref="StallTimeout"/>, it is treated as a
///    crashed/hung sim: state becomes Reconnecting, overlays get no stale data, the source is re-opened;
///  * reconnect attempts back off from 1 s to 5 s;
///  * a frame that throws while being processed is logged (rate-limited) and reported as ProcessingError
///    instead of silently looking like "disconnected".
/// </summary>
public sealed class TelemetryService : IDisposable
{
    /// <summary>No fresh frame for this long while connected = sim stalled/crashed. Settable for tests.</summary>
    public static TimeSpan StallTimeout { get; set; } = TimeSpan.FromSeconds(3);

    private readonly AppSettings _settings;
    private readonly DemoTelemetryProvider _demo = new();
    private readonly SnapshotBuilder _builder = new();
    private readonly BuildOptions _options = new();

    private ITelemetrySource? _source;
    private string _sourceKey = "";
    private TelemetryRecorder? _recorder;
    private Thread? _worker;
    private volatile bool _running;

    public event Action<TelemetrySnapshot>? SnapshotReady;

    /// <summary>Current playback source (null unless playing a file) — for UI transport controls.</summary>
    public TelemetryPlaybackSource? Playback => _source as TelemetryPlaybackSource;
    public ScenarioSource? Scenario => _source as ScenarioSource;
    public string? RecordingPath => _recorder?.Path;

    public TelemetryService(AppSettings settings)
    {
        _settings = settings;
    }

    public void Start()
    {
        if (_running) return;
        _running = true;
        _worker = new Thread(Loop)
        {
            IsBackground = true,
            Name = "ApexHUD-Telemetry",
            Priority = ThreadPriority.AboveNormal
        };
        _worker.Start();
    }

    private string DesiredSourceKey()
    {
        if (!_settings.DemoMode) return "live";
        return _settings.DemoSource switch
        {
            "Scenario" => "scenario:" + _settings.DemoScenario,
            "Playback" when !string.IsNullOrWhiteSpace(_settings.PlaybackFile) => "playback:" + _settings.PlaybackFile,
            _ => "showcase"
        };
    }

    private void EnsureSource()
    {
        string key = DesiredSourceKey();
        if (key == _sourceKey) return;

        _source?.Dispose();
        _source = null;
        _builder.Reset();
        StopRecording();
        _sourceKey = key;

        if (key == "live") _source = new IRacingSdkReader();
        else if (key.StartsWith("scenario:", StringComparison.Ordinal))
            _source = new ScenarioSource(ScenarioLibrary.Create(_settings.DemoScenario));
        else if (key.StartsWith("playback:", StringComparison.Ordinal))
            _source = new TelemetryPlaybackSource(_settings.PlaybackFile) { Loop = true };

        Log.Info("Telemetry", $"Source -> {key}");
    }

    private void Loop()
    {
        var clock = Stopwatch.StartNew();
        double lastDemoTime = 0.0;
        double nextConnectAt = 0.0;
        double connectBackoff = 1.0;
        double lastFrameAt = 0.0;
        bool hadFrameSinceConnect = false;
        int playbackLoop = 0;
        double lastIdlePublish = -1.0;
        long fpsFrames = 0;
        double fpsWindowStart = 0.0;

        while (_running)
        {
            try
            {
                EnsureSource();
                double speed = Math.Clamp(_settings.SimulationSpeed, 0.25, 16.0);
                if (_source is ScenarioSource sc) sc.SetSpeed(speed);
                else if (_source is TelemetryPlaybackSource pb && Math.Abs(pb.Speed - speed) > 1e-9) pb.Speed = speed;
                double now = clock.Elapsed.TotalSeconds;

                if (_source == null)
                {
                    // Classic showcase demo: ready-made snapshots
                    double dt = Math.Clamp(now - lastDemoTime, 0.004, 0.1);
                    lastDemoTime = now;
                    var snap = _demo.Step(dt, _settings.FuelSafetyMarginLaps, _settings.FuelCalcMode ?? "Avg");
                    snap.Source = DataSourceKind.Demo;
                    snap.SourceLabel = "DEMO";
                    Publish(snap);
                    Thread.Sleep(16);
                    continue;
                }

                if (!_source.IsConnected)
                {
                    if (now >= nextConnectAt)
                    {
                        if (_source.TryConnect())
                        {
                            connectBackoff = 1.0;
                            hadFrameSinceConnect = false;
                            lastFrameAt = now;
                            _builder.ResetConnection(); // same online session keeps its race state (see SnapshotBuilder)
                        }
                        else
                        {
                            nextConnectAt = now + connectBackoff;
                            connectBackoff = Math.Min(5.0, connectBackoff * 1.5);
                        }
                    }

                    if (!_source.IsConnected)
                    {
                        PublishIdle(ConnectionState.Disconnected, ref lastIdlePublish, now);
                        Thread.Sleep(100);
                        continue;
                    }
                }

                var result = _source.ReadNext(32, out var frame);
                now = clock.Elapsed.TotalSeconds;

                if (result == FrameReadResult.Disconnected)
                {
                    _builder.ResetConnection();
                    StopRecording();
                    PublishIdle(ConnectionState.Disconnected, ref lastIdlePublish, now, force: true);
                    nextConnectAt = now + 1.0;
                    continue;
                }

                if (result == FrameReadResult.NoNewData || frame == null)
                {
                    if (_source.Kind is DataSourceKind.Live or DataSourceKind.Simulation && now - lastFrameAt > StallTimeout.TotalSeconds)
                    {
                        Log.Warn("Telemetry", hadFrameSinceConnect
                            ? $"No new telemetry for {StallTimeout.TotalSeconds:0} s — sim stalled or crashed; reconnecting"
                            : "Shared memory present but no fresh telemetry — waiting / reconnecting");
                        _builder.Diagnostics.Reconnects++;
                        _source.Disconnect();
                        _builder.ResetConnection();
                        StopRecording();
                        nextConnectAt = now + connectBackoff;
                        connectBackoff = Math.Min(5.0, connectBackoff * 1.5);
                        PublishIdle(ConnectionState.Reconnecting, ref lastIdlePublish, now, force: true);
                        continue;
                    }
                    if (!hadFrameSinceConnect)
                        PublishIdle(ConnectionState.WaitingForTelemetry, ref lastIdlePublish, now);
                    continue;
                }

                lastFrameAt = now;
                hadFrameSinceConnect = true;
                if (_source is TelemetryPlaybackSource pbLoop && pbLoop.LoopCount != playbackLoop)
                {
                    // A looping playback restarts the same session: start clean so pit counts etc. do not accumulate
                    playbackLoop = pbLoop.LoopCount;
                    _builder.Reset();
                }
                fpsFrames++;
                if (now - fpsWindowStart >= 1.0)
                {
                    _builder.Diagnostics.SourceFps = fpsFrames / (now - fpsWindowStart);
                    fpsFrames = 0;
                    fpsWindowStart = now;
                }

                _builder.UpdateSessionInfo(_source.SessionInfoVersion, _source.GetSessionInfoYaml);
                UpdateRecording(frame);

                _options.FuelMarginLaps = _settings.FuelSafetyMarginLaps;
                _options.FuelCalcMode = _settings.FuelCalcMode ?? "Avg";
                _options.RelativeCarsEachSide = Math.Clamp(_settings.RelativeCarsEachSide, 1, 6);
                _options.StandingsMaxRows = Math.Clamp(_settings.StandingsMaxRows, 4, 40);

                TelemetrySnapshot? built;
                try
                {
                    built = _builder.Build(frame, _options);
                }
                catch (Exception ex)
                {
                    _builder.Diagnostics.ProcessingErrors++;
                    Log.Error("Pipeline", "Frame processing failed", ex);
                    PublishIdle(ConnectionState.ProcessingError, ref lastIdlePublish, now, force: true);
                    continue;
                }
                if (built == null) continue;

                if (_source.Kind != DataSourceKind.Live)
                {
                    built.IsDemo = true;
                    built.Source = _source.Kind;
                    built.SourceLabel = _source.Description;
                }
                Publish(built);
            }
            catch (Exception ex)
            {
                // Last line of defence: the loop must never die silently
                Log.Error("Telemetry", "Telemetry loop error", ex);
                Thread.Sleep(250);
            }
        }
    }

    private void PublishIdle(ConnectionState state, ref double lastPublish, double now, bool force = false)
    {
        if (!force && now - lastPublish < 0.25) return;
        lastPublish = now;
        Publish(new TelemetrySnapshot
        {
            IsConnected = false,
            IsDemo = _source != null && _source.Kind != DataSourceKind.Live,
            Source = _source?.Kind ?? DataSourceKind.Live,
            SourceLabel = _source?.Description ?? "",
            State = state,
            Diagnostics = _builder.Diagnostics
        });
    }

    private void Publish(TelemetrySnapshot snap)
    {
        try
        {
            SnapshotReady?.Invoke(snap);
        }
        catch (Exception ex)
        {
            Log.Error("Telemetry", "SnapshotReady subscriber threw", ex);
        }
    }

    private void UpdateRecording(TelemetryFrame frame)
    {
        bool want = _settings.RecordLiveTelemetry && _source?.Kind == DataSourceKind.Live;
        if (want && _recorder == null)
        {
            try
            {
                string dir = TelemetryRecorder.DefaultDirectory;
                _recorder = TelemetryRecorder.Create(dir);
                Log.Info("Recorder", "Recording to " + _recorder.Path);
            }
            catch (Exception ex)
            {
                Log.Error("Recorder", "Could not start recording", ex);
                _settings.RecordLiveTelemetry = false;
                return;
            }
        }
        else if (!want && _recorder != null)
        {
            StopRecording();
            return;
        }

        if (_recorder == null || _source == null) return;
        try
        {
            _recorder.Write(frame, _source.SessionInfoVersion, _source.GetSessionInfoYaml);
        }
        catch (Exception ex)
        {
            Log.Error("Recorder", "Recording failed, stopped", ex);
            StopRecording();
            _settings.RecordLiveTelemetry = false;
        }
    }

    private void StopRecording()
    {
        if (_recorder == null) return;
        try { _recorder.Dispose(); }
        catch (Exception ex) { Log.Warn("Recorder", "Closing recording failed: " + ex.Message); }
        _recorder = null;
    }

    public void Dispose()
    {
        _running = false;
        if (_worker != null && !_worker.Join(1500))
            Log.Warn("Telemetry", "Telemetry thread did not stop within 1.5 s");
        StopRecording();
        _source?.Dispose();
        _source = null;
    }
}
