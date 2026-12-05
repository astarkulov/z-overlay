using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using ApexHUD.Core.Diagnostics;
using ApexHUD.Core.Settings;
using ApexHUD.Core.Telemetry.Replay;
using ApexHUD.Core.Telemetry.Sdk;
using ApexHUD.Core.Telemetry.Simulation;

namespace ApexHUD.Core.Telemetry;

/// <summary>Tunables of <see cref="TelemetryService"/>; tests inject sources, recorders and short thresholds.</summary>
public sealed class TelemetryServiceOptions
{
    /// <summary>No new frame for this long while connected: data is marked <see cref="DataFreshness.Stale"/>.</summary>
    public double StaleAfterSeconds { get; init; } = 0.5;
    /// <summary>Rate of idle / stale re-publication (the UI ages its indicators with it).</summary>
    public double IdlePublishSeconds { get; init; } = 0.25;
    /// <summary>How long Dispose waits for the worker to close its source. Not a correctness mechanism:
    /// every wait in the worker ends on cancellation; this only bounds a source whose own close is slow.</summary>
    public TimeSpan ShutdownWait { get; init; } = TimeSpan.FromSeconds(2);
    /// <summary>Creates the source for a configuration (null = showcase demo).</summary>
    public Func<TelemetryConfig, ITelemetrySource?>? SourceFactory { get; init; }
    /// <summary>Opens a recorder (default: <see cref="TelemetryRecorder.Create"/> in the default folder with the
    /// configured folder limit).</summary>
    public Func<TelemetryRecorder>? RecorderFactory { get; init; }
    /// <summary>Longest a seek works before the loop handles commands and publishes progress again.</summary>
    public TimeSpan SeekSlice { get; init; } = TimeSpan.FromMilliseconds(50);
    /// <summary>Where learned track maps live (default: %AppData%\ApexHUD\trackmaps). Null with
    /// <see cref="DisableTrackMap"/> = no track map at all.</summary>
    public TrackMap.TrackMapStore? TrackMapStore { get; init; }
    public bool DisableTrackMap { get; init; }
    /// <summary>Refuel rate storage (null = the default %AppData% file).</summary>
    public RefuelRateStore? RefuelRates { get; init; }
}

/// <summary>
/// The one telemetry loop of the app (a single background thread — widgets never poll on their own).
///
/// Lifecycle and ownership:
///  * the worker thread owns the source and the recorder: it creates, uses and disposes them; no other thread
///    touches them, so there is no use-after-dispose between threads;
///  * configuration arrives as an immutable <see cref="TelemetryConfig"/> (<see cref="Configure"/>); the worker
///    never reads mutable settings;
///  * every wait in the worker is a wait on the cancellation token (or the config-changed event), so Dispose
///    and source switches take effect immediately — no timeout tuning involved;
///  * <see cref="SnapshotReady"/> is raised under a publish lock; after <see cref="Dispose"/> returns it is never
///    raised again. Subscribers must not block on the thread that calls Dispose (the app marshals with BeginInvoke);
///  * every source switch gets a new generation; snapshots carry it and the UI drops older generations, so a frame
///    of the old source can never be drawn after the switch was requested.
///
/// Data quality: frames are published only when the source produces a new tick. Connected without new frames for
/// <see cref="TelemetryServiceOptions.StaleAfterSeconds"/> = Stale (the last snapshot is re-published marked
/// stale; pauses, loading screens and hitches no longer cause reconnects). The source decides when the producer is
/// gone (status bit cleared, sim process exited, end of file) and reports Disconnected.
/// </summary>
public sealed class TelemetryService : IDisposable
{
    private sealed record ConfigState(TelemetryConfig Config, long Generation);

    /// <summary>State owned by the worker thread.</summary>
    private sealed class Worker
    {
        public ITelemetrySource? Source;
        public long Generation = -1;
        public string SourceKey = "";
        /// <summary>The recording of the current session. A recorder that stopped on its own (limit, error) stays
        /// here to report why, until recording is switched off or the source changes.</summary>
        public TelemetryRecorder? Recorder;
        public bool RecorderFailed;
        /// <summary>Recorders finishing their files in the background; waited for (bounded) when the loop exits.</summary>
        public readonly List<TelemetryRecorder> Closing = new();
        public double SeekTarget = double.NaN;
        public bool SeekFromStart;
        public long SeekCount;
        public double LastSeekPublish = double.NegativeInfinity;
        public long FramesReceived;
        public double NextConnectAt;
        public double Backoff = 1.0;
        public bool HadFrame;
        public double LastFrameAt;
        public double LastGoodBuildAt;
        public bool IsStale;
        public TelemetrySnapshot? LastBuilt;
        public double LastIdlePublish = double.NegativeInfinity;
        public int PlaybackLoop;
        public long FpsFrames;
        public double FpsWindowStart;
        public double LastDemoTime;
        public double LastErrorLog = double.NegativeInfinity;
    }

    private readonly TelemetryServiceOptions _opt;
    private readonly DemoTelemetryProvider _demo = new();
    private readonly SnapshotBuilder _builder = new();
    private readonly BuildOptions _buildOptions = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly CancellationTokenSource _cts = new();
    private readonly AutoResetEvent _wake = new(false);
    private readonly WaitHandle[] _waitHandles;
    private readonly object _publishLock = new();
    private readonly object _configLock = new();
    private readonly ConcurrentQueue<PlaybackCommand> _commands = new();

    private ConfigState _config;
    private bool _stopped; // guarded by _publishLock
    private Thread? _worker;
    private int _started;
    private int _disposed;

    public event Action<TelemetrySnapshot>? SnapshotReady;

    public TelemetryService(TelemetryConfig config, TelemetryServiceOptions? options = null)
    {
        _opt = options ?? new TelemetryServiceOptions();
        _config = new ConfigState(config, 1);
        _waitHandles = new[] { _cts.Token.WaitHandle, _wake };
        if (!_opt.DisableTrackMap)
            _builder.MapLearner = new TrackMap.TrackMapLearner(_opt.TrackMapStore ?? new TrackMap.TrackMapStore());
        _builder.RefuelRates = _opt.RefuelRates ?? new RefuelRateStore();
    }

    /// <summary>Waits (bounded) for a track map save still being written, so a map learned just before exit is kept.</summary>
    public void FlushTrackMap(TimeSpan timeout)
    {
        var learner = _builder.MapLearner;
        if (learner == null) return;
        try { learner.LastSave.Wait(timeout); }
        catch (AggregateException ex) { Log.Warn("TrackMap", "Saving the track map at exit failed: " + ex.InnerException?.Message); }
    }

    public TelemetryService(AppSettings settings, TelemetryServiceOptions? options = null)
        : this(TelemetryConfig.FromSettings(settings), options)
    {
    }

    /// <summary>Generation of the most recently requested source. Snapshots with a lower generation are outdated.</summary>
    public long Generation => Volatile.Read(ref _config).Generation;
    public TelemetryConfig Config => Volatile.Read(ref _config).Config;
    public bool IsRunning => _worker is { IsAlive: true };

    /// <summary>Publishes a new configuration (any thread). A different source key starts a new generation.</summary>
    public void Configure(TelemetryConfig config)
    {
        lock (_configLock)
        {
            var cur = _config;
            if (cur.Config == config) return;
            long gen = cur.Config.SourceKey == config.SourceKey ? cur.Generation : cur.Generation + 1;
            Volatile.Write(ref _config, new ConfigState(config, gen));
        }
        if (Volatile.Read(ref _disposed) != 0) return;
        try { _wake.Set(); }
        catch (ObjectDisposedException) { }
    }

    /// <summary>Controls a FILE PLAYBACK source (any thread). Ignored for other sources.</summary>
    public void SendPlaybackCommand(PlaybackCommand command)
    {
        if (_commands.Count > 64) return; // a stuck worker must not accumulate commands
        _commands.Enqueue(command);
        if (Volatile.Read(ref _disposed) != 0) return;
        try { _wake.Set(); }
        catch (ObjectDisposedException) { }
    }

    public void Start()
    {
        if (Volatile.Read(ref _disposed) != 0 || Interlocked.Exchange(ref _started, 1) != 0) return;
        _worker = new Thread(Run)
        {
            IsBackground = true,
            Name = "ApexHUD-Telemetry",
            Priority = ThreadPriority.AboveNormal
        };
        _worker.Start();
    }

    private double Now => _clock.Elapsed.TotalSeconds;

    private void Run()
    {
        var token = _cts.Token;
        var w = new Worker();
        try
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    Step(w, token);
                }
                catch (Exception ex)
                {
                    if (token.IsCancellationRequested) break;
                    // Last line of defence: the loop must never die silently
                    if (Now - w.LastErrorLog > 5.0)
                    {
                        w.LastErrorLog = Now;
                        Log.Error("Telemetry", "Telemetry loop error", ex);
                    }
                    WaitWake(token, 250);
                }
            }
        }
        finally
        {
            // The worker owns everything it opened: close it here, on this thread, exactly once
            StopRecording(w, "ApexHUD closed");
            WaitForRecorders(w, TimeSpan.FromSeconds(5));
            CloseSource(w);
            ReleaseHandlesVote();
        }
    }

    private int _handleVotes;

    /// <summary>The wait handles are released by whichever of worker exit / Dispose comes second.</summary>
    private void ReleaseHandlesVote()
    {
        if (Interlocked.Increment(ref _handleVotes) != 2) return;
        _cts.Dispose();
        _wake.Dispose();
    }

    private void Step(Worker w, CancellationToken token)
    {
        var cs = Volatile.Read(ref _config);
        if (cs.Generation != w.Generation || cs.Config.SourceKey != w.SourceKey) SwitchSource(w, cs);
        var cfg = cs.Config;
        double now = Now;
        HandleCommands(w);

        if (w.Source is ScenarioSource sc) sc.SetSpeed(cfg.SimulationSpeed);
        else if (w.Source is TelemetryPlaybackSource pb)
        {
            if (Math.Abs(pb.Speed - cfg.SimulationSpeed) > 1e-9) pb.Speed = cfg.SimulationSpeed;
            pb.Loop = cfg.PlaybackLoop;
            if (!double.IsNaN(w.SeekTarget))
            {
                if (pb.IsConnected)
                {
                    SeekStep(w, pb, cfg, token);
                    return;
                }
                w.SeekTarget = double.NaN; // nothing to seek in a file that is not open
            }
        }

        if (w.Source == null)
        {
            // Classic showcase demo: ready-made snapshots
            double dt = Math.Clamp(now - w.LastDemoTime, 0.004, 0.1);
            w.LastDemoTime = now;
            var snap = _demo.Step(dt, cfg.FuelMarginLaps, cfg.FuelCalcMode);
            snap.Source = DataSourceKind.Demo;
            snap.SourceLabel = "DEMO";
            snap.IsDemo = true;
            snap.Generation = w.Generation;
            snap.Freshness = DataFreshness.Fresh;
            Publish(snap, w);
            WaitWake(token, 16);
            return;
        }

        var source = w.Source;
        if (!source.IsConnected)
        {
            if (now >= w.NextConnectAt)
            {
                if (source.TryConnect(token))
                {
                    w.Backoff = 1.0;
                    w.HadFrame = false;
                    w.IsStale = false;
                    w.LastFrameAt = now;
                    w.LastGoodBuildAt = now;
                    _builder.ResetConnection(); // same online session keeps its race state (see SnapshotBuilder)
                }
                else
                {
                    w.NextConnectAt = now + w.Backoff;
                    w.Backoff = Math.Min(5.0, w.Backoff * 1.5);
                }
            }
            if (!source.IsConnected)
            {
                PublishIdle(w, ConnectionState.Disconnected, now);
                WaitWake(token, 100);
                return;
            }
        }

        var result = source.ReadNext(32, out var frame, token);
        if (token.IsCancellationRequested) return;
        now = Now;

        if (result == FrameReadResult.Disconnected)
        {
            if (w.HadFrame) _builder.Diagnostics.Reconnects++;
            _builder.ResetConnection();
            StopRecording(w, "source disconnected");
            w.HadFrame = false;
            w.IsStale = false;
            w.LastBuilt = null;
            _builder.Diagnostics.SourceFps = 0;
            w.FpsFrames = 0;
            w.FpsWindowStart = now;
            PublishIdle(w, ConnectionState.Disconnected, now, force: true);
            w.NextConnectAt = now + 1.0;
            return;
        }

        if (result == FrameReadResult.NoNewData || frame == null)
        {
            UpdateSourceFps(w, now); // a pause or a stall reads as 0 Hz, not as the last busy second's rate
            if (source is TelemetryPlaybackSource { Paused: true } or TelemetryPlaybackSource { Ended: true })
            {
                PublishHeld(w, (TelemetryPlaybackSource)source, now);
                return;
            }
            if (!w.HadFrame)
            {
                PublishIdle(w, ConnectionState.WaitingForTelemetry, now);
                return;
            }
            double age = now - w.LastGoodBuildAt;
            if (age >= _opt.StaleAfterSeconds)
            {
                if (!w.IsStale)
                {
                    w.IsStale = true;
                    _builder.Diagnostics.StaleEpisodes++;
                    if (source.Kind == DataSourceKind.Live) Log.Info("Telemetry", $"No new telemetry for {age:0.0} s — data marked stale");
                }
                PublishStale(w, now, age);
            }
            return;
        }

        // ---- new frame ----
        w.LastFrameAt = now;
        w.HadFrame = true;
        w.FramesReceived++;
        if (source is TelemetryPlaybackSource pbLoop && pbLoop.LoopCount != w.PlaybackLoop)
        {
            // A looping playback restarts the same session: start clean so pit counts etc. do not accumulate
            w.PlaybackLoop = pbLoop.LoopCount;
            _builder.Reset();
        }
        w.FpsFrames++;
        UpdateSourceFps(w, now);

        _builder.UpdateSessionInfo(source.SessionInfoVersion, source.GetSessionInfoYaml);
        UpdateRecording(w, frame, cfg);
        ApplyBuildOptions(cfg, source.Kind);

        TelemetrySnapshot? built;
        try
        {
            built = _builder.Build(frame, _buildOptions);
        }
        catch (Exception ex)
        {
            _builder.Diagnostics.ProcessingErrors++;
            if (now - w.LastErrorLog > 5.0)
            {
                w.LastErrorLog = now;
                Log.Error("Pipeline", "Frame processing failed", ex);
            }
            // One bad frame keeps the last good data; persistent failure is reported as an error state
            if (now - w.LastGoodBuildAt >= _opt.StaleAfterSeconds)
                PublishIdle(w, ConnectionState.ProcessingError, now);
            return;
        }
        if (built == null) return;

        w.LastGoodBuildAt = now;
        w.IsStale = false;
        Decorate(built, w, source);
        w.LastBuilt = built;
        Publish(built, w);
    }

    /// <summary>Frames per second delivered by the source, over windows of at least 1 s. Also called when no frame
    /// arrives, so the rate falls to 0 within two seconds of a pause or a stall.</summary>
    private void UpdateSourceFps(Worker w, double now)
    {
        double span = now - w.FpsWindowStart;
        if (span < 1.0) return;
        _builder.Diagnostics.SourceFps = w.FpsFrames / span;
        w.FpsFrames = 0;
        w.FpsWindowStart = now;
    }

    /// <summary>Build options for the current configuration (the same for live frames and seeking).</summary>
    private void ApplyBuildOptions(TelemetryConfig cfg, DataSourceKind kind)
    {
        _buildOptions.FuelMarginLaps = cfg.FuelMarginLaps;
        _buildOptions.FuelCalcMode = cfg.FuelCalcMode;
        _buildOptions.FuelRefuelRateLps = cfg.FuelRefuelRateLps;
        _buildOptions.FuelTimedRaceExtraLap = cfg.FuelTimedRaceExtraLap;
        _buildOptions.LearnRefuelRate = kind == DataSourceKind.Live;
        _buildOptions.RelativeCarsEachSide = cfg.RelativeCarsEachSide;
        _buildOptions.StandingsMaxRows = cfg.StandingsMaxRows;
        _buildOptions.LearnTrackMap = kind == DataSourceKind.Live;
    }

    /// <summary>Marks a freshly built snapshot with its source, generation and status.</summary>
    private void Decorate(TelemetrySnapshot built, Worker w, ITelemetrySource source)
    {
        if (source.Kind != DataSourceKind.Live)
        {
            built.IsDemo = true;
            built.Source = source.Kind;
            built.SourceLabel = source.Description;
        }
        built.Generation = w.Generation;
        built.Freshness = DataFreshness.Fresh;
        built.DataAgeSeconds = 0;
        built.IsHeld = false;
        built.Diagnostics = SnapshotDiagnostics(w);
        built.Playback = source is TelemetryPlaybackSource pb ? PlaybackStatusOf(w, pb) : null;
        built.Recording = w.Recorder?.Status;
    }

    private static PlaybackStatus PlaybackStatusOf(Worker w, TelemetryPlaybackSource pb) => new(
        Path.GetFileName(pb.FilePath), pb.Position, pb.Duration, pb.Paused, pb.Ended, pb.Loop, pb.Speed,
        !double.IsNaN(w.SeekTarget), w.SeekTarget, w.SeekCount, pb.FramesRead, pb.GapFrames, pb.FormatVersion,
        pb.Meta?.Complete, pb.IsConnected ? pb.Problem : "the recording cannot be opened (see the log)", pb.Meta?.Anonymized == true,
        pb.Meta?.Frames, pb.Meta?.DroppedFrames);

    private void HandleCommands(Worker w)
    {
        while (_commands.TryDequeue(out var cmd))
        {
            if (w.Source is not TelemetryPlaybackSource pb) continue;
            switch (cmd.Kind)
            {
                case PlaybackCommandKind.Play:
                    Play(w, pb);
                    break;
                case PlaybackCommandKind.Pause:
                    pb.Pause();
                    break;
                case PlaybackCommandKind.TogglePause:
                    if (pb.Paused || pb.Ended) Play(w, pb); else pb.Pause();
                    break;
                case PlaybackCommandKind.Stop:
                    pb.Pause();
                    RequestSeek(w, pb, 0);
                    break;
                case PlaybackCommandKind.Restart:
                    RequestSeek(w, pb, 0);
                    pb.Resume();
                    break;
                case PlaybackCommandKind.Seek:
                    RequestSeek(w, pb, cmd.Seconds);
                    break;
            }
            w.LastIdlePublish = double.NegativeInfinity; // show the new state at once
        }
    }

    private static void Play(Worker w, TelemetryPlaybackSource pb)
    {
        if (pb.Ended) RequestSeek(w, pb, 0); // played to the end: start over
        pb.Resume();
    }

    /// <summary>
    /// Forward from the current state is exact (it is sequential playback, only unpaced); backwards the state is
    /// rebuilt from the first frame (see <see cref="PlaybackSeek"/>).
    /// </summary>
    private static void RequestSeek(Worker w, TelemetryPlaybackSource pb, double target)
    {
        if (!double.IsFinite(target)) return;
        target = Math.Max(0, target);
        double duration = pb.Duration;
        if (double.IsFinite(duration)) target = Math.Min(target, duration);
        w.SeekFromStart = w.SeekFromStart || target < pb.Position;
        w.SeekTarget = target;
    }

    private void SeekStep(Worker w, TelemetryPlaybackSource pb, TelemetryConfig cfg, CancellationToken token)
    {
        if (w.SeekFromStart)
        {
            w.SeekFromStart = false;
            _builder.Reset();
            w.LastBuilt = null;
            try { pb.Restart(); }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                Log.Warn("Playback", "Seeking failed, the recording could not be reopened: " + ex.Message);
                w.SeekTarget = double.NaN;
                pb.Disconnect();
                return;
            }
            w.PlaybackLoop = pb.LoopCount;
        }

        ApplyBuildOptions(cfg, pb.Kind);
        TelemetrySnapshot? last = null;
        bool done;
        try
        {
            done = PlaybackSeek.Advance(pb, _builder, _buildOptions, w.SeekTarget, _opt.SeekSlice, ref last, token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _builder.Diagnostics.ProcessingErrors++;
            Log.Error("Pipeline", "Frame processing failed while seeking", ex);
            done = true;
        }
        if (token.IsCancellationRequested) return;

        double now = Now;
        w.LastGoodBuildAt = now;
        w.IsStale = false;
        if (done)
        {
            pb.SetPlayhead(w.SeekTarget);
            w.SeekTarget = double.NaN;
            w.SeekCount++;
        }
        if (last != null)
        {
            w.HadFrame = true;
            Decorate(last, w, pb); // after the seek state changed, so its playback status is current
            w.LastBuilt = last;
        }
        if (!done && now - w.LastSeekPublish < 0.25) return;
        w.LastSeekPublish = now;
        w.LastIdlePublish = now;
        if (w.LastBuilt == null)
        {
            PublishIdle(w, ConnectionState.WaitingForTelemetry, now, force: true);
            return;
        }
        var s = last ?? w.LastBuilt.ShallowCopy();
        if (last == null) Decorate(s, w, pb);
        Publish(s, w);
    }

    /// <summary>
    /// A paused or finished FILE PLAYBACK: the last frame is re-published (fresh, marked <see cref="TelemetrySnapshot.IsHeld"/>)
    /// so the UI keeps showing that moment and the playback state, without counting it as new data or as stale.
    /// </summary>
    private void PublishHeld(Worker w, TelemetryPlaybackSource pb, double now)
    {
        w.LastGoodBuildAt = now;
        w.IsStale = false;
        if (now - w.LastIdlePublish < _opt.IdlePublishSeconds) return;
        w.LastIdlePublish = now;
        if (w.LastBuilt == null)
        {
            PublishIdle(w, ConnectionState.WaitingForTelemetry, now, force: true);
            return;
        }
        var s = w.LastBuilt.ShallowCopy();
        s.Freshness = DataFreshness.Fresh;
        s.DataAgeSeconds = 0;
        s.TimestampUtc = DateTime.UtcNow;
        s.IsHeld = true;
        s.Diagnostics = SnapshotDiagnostics(w);
        s.Playback = PlaybackStatusOf(w, pb);
        Publish(s, w);
    }

    private void SwitchSource(Worker w, ConfigState cs)
    {
        StopRecording(w, "source switched");
        CloseSource(w);
        _builder.Reset();
        w.Generation = cs.Generation;
        w.SourceKey = cs.Config.SourceKey;
        w.HadFrame = false;
        w.IsStale = false;
        w.LastBuilt = null;
        w.NextConnectAt = 0;
        w.Backoff = 1.0;
        w.PlaybackLoop = 0;
        w.RecorderFailed = false;
        w.SeekTarget = double.NaN;
        w.SeekFromStart = false;
        w.SeekCount = 0;
        w.LastIdlePublish = double.NegativeInfinity;
        _builder.Diagnostics.Generation = cs.Generation;

        try
        {
            w.Source = (_opt.SourceFactory ?? CreateDefaultSource)(cs.Config);
        }
        catch (Exception ex)
        {
            Log.Error("Telemetry", "Creating the telemetry source failed: " + cs.Config.SourceKey, ex);
            w.Source = null;
        }
        if (w.Source is TelemetryPlaybackSource pb) w.PlaybackLoop = pb.LoopCount;
        Log.Info("Telemetry", $"Source -> {cs.Config.SourceKey} (generation {cs.Generation})");
    }

    private static ITelemetrySource? CreateDefaultSource(TelemetryConfig cfg) => cfg.Source switch
    {
        SourceChoice.Live => new IRacingSdkReader(),
        SourceChoice.Scenario => new ScenarioSource(ScenarioLibrary.Create(cfg.ScenarioId)),
        SourceChoice.Playback => new TelemetryPlaybackSource(cfg.PlaybackFile) { Loop = cfg.PlaybackLoop },
        _ => null
    };

    private static void CloseSource(Worker w)
    {
        var s = w.Source;
        w.Source = null;
        if (s == null) return;
        try { s.Dispose(); }
        catch (Exception ex) { Log.Warn("Telemetry", $"Closing source '{s.Description}' failed: {ex.Message}"); }
    }

    private PipelineDiagnostics SnapshotDiagnostics(Worker w)
    {
        var d = _builder.Diagnostics;
        if (w.Source is IRacingSdkReader r)
        {
            var s = r.Stats;
            d.TornFrames = s.TornFrames;
            d.LayoutReloads = s.LayoutReloads;
            d.TickResets = s.TickResets;
            d.HeaderRejects = s.HeaderRejects;
            d.WaitFailures = s.WaitFailures;
            d.DroppedVars = s.DroppedVars;
            d.MissedTicks = s.MissedTicks;
            d.SdkFramesRead = s.FramesRead;
            d.SdkTickRate = r.IsConnected ? r.TickRate : 0;
            d.SourceStatus = r.Status;
        }
        else
        {
            d.SourceStatus = w.Source?.IsConnected == true ? "Connected" : "Not connected";
            d.SdkTickRate = 0;
        }
        d.FramesReceived = w.FramesReceived;
        var rec = w.Recorder;
        d.RecorderStatus = rec == null ? (w.RecorderFailed ? "Recording could not start (see log)" : "")
            : rec.State switch
            {
                RecorderState.Starting => "Recording: starting",
                RecorderState.Recording or RecorderState.Stopping => $"Recording: {rec.BytesWritten / 1048576.0:0.0} MB, {rec.DurationSeconds:0} s, {rec.DroppedFrames} frames dropped",
                RecorderState.Stopped => "Recording stopped: " + rec.Reason,
                _ => "Recording failed: " + rec.Reason
            };
        return d.Clone();
    }

    private void PublishIdle(Worker w, ConnectionState state, double now, bool force = false)
    {
        if (!force && now - w.LastIdlePublish < _opt.IdlePublishSeconds) return;
        w.LastIdlePublish = now;
        Publish(new TelemetrySnapshot
        {
            IsConnected = false,
            IsDemo = w.Source != null && w.Source.Kind != DataSourceKind.Live,
            Source = w.Source?.Kind ?? DataSourceKind.Live,
            SourceLabel = w.Source?.Description ?? "",
            State = state,
            Freshness = DataFreshness.Lost,
            Generation = w.Generation,
            Diagnostics = SnapshotDiagnostics(w),
            Playback = w.Source is TelemetryPlaybackSource pb ? PlaybackStatusOf(w, pb) : null,
            Recording = w.Recorder?.Status
        }, w);
    }

    private void PublishStale(Worker w, double now, double age)
    {
        if (now - w.LastIdlePublish < _opt.IdlePublishSeconds) return;
        w.LastIdlePublish = now;
        if (w.LastBuilt == null)
        {
            PublishIdle(w, ConnectionState.WaitingForTelemetry, now, force: true);
            return;
        }
        var s = w.LastBuilt.ShallowCopy();
        s.Freshness = DataFreshness.Stale;
        s.DataAgeSeconds = age;
        s.TimestampUtc = DateTime.UtcNow;
        s.Diagnostics = SnapshotDiagnostics(w);
        s.Recording = w.Recorder?.Status;
        Publish(s, w);
    }

    private void Publish(TelemetrySnapshot snap, Worker w)
    {
        lock (_publishLock)
        {
            if (_stopped) return;
            try
            {
                SnapshotReady?.Invoke(snap);
            }
            catch (Exception ex)
            {
                if (Now - w.LastErrorLog > 5.0)
                {
                    w.LastErrorLog = Now;
                    Log.Error("Telemetry", "SnapshotReady subscriber threw", ex);
                }
            }
        }
    }

    /// <summary>
    /// Feeds the recorder on the telemetry thread. Recording costs this thread one buffer copy per frame: compression
    /// and disk IO run on the recorder's own thread, and a disk that cannot keep up costs recorded frames (counted and
    /// marked in the file), never overlay frames.
    /// </summary>
    private void UpdateRecording(Worker w, TelemetryFrame frame, TelemetryConfig cfg)
    {
        bool want = cfg.RecordLive && w.Source?.Kind == DataSourceKind.Live;
        if (!want)
        {
            if (w.Recorder != null) StopRecording(w, "recording turned off");
            if (!cfg.RecordLive) w.RecorderFailed = false; // unticking + ticking again retries after a failure
            return;
        }
        if (w.Recorder == null)
        {
            if (w.RecorderFailed) return;
            try
            {
                w.Recorder = (_opt.RecorderFactory ?? (() => TelemetryRecorder.Create(TelemetryRecorder.DefaultDirectory,
                    new RecordingLimits { MaxDirectoryBytes = (long)cfg.RecordingFolderLimitGb * 1024 * 1024 * 1024 })))();
            }
            catch (Exception ex)
            {
                Log.Error("Recorder", "Could not start recording", ex);
                w.RecorderFailed = true;
                return;
            }
        }
        var rec = w.Recorder;
        if (rec.State is RecorderState.Stopped or RecorderState.Failed) return; // stays to report why
        if (w.Source == null) return;
        rec.Write(frame, w.Source.SessionInfoVersion, w.Source.GetSessionInfoYaml);
    }

    /// <summary>Asks the recorder to finish its file; never waits for the disk here.</summary>
    private static void StopRecording(Worker w, string reason)
    {
        var rec = w.Recorder;
        w.Recorder = null;
        if (rec == null) return;
        rec.Stop(reason);
        w.Closing.RemoveAll(r => r.WaitForExit(TimeSpan.Zero));
        w.Closing.Add(rec);
    }

    private static void WaitForRecorders(Worker w, TimeSpan total)
    {
        var sw = Stopwatch.StartNew();
        foreach (var rec in w.Closing)
        {
            var left = total - sw.Elapsed;
            if (left <= TimeSpan.Zero || !rec.WaitForExit(left))
            {
                Log.Warn("Recorder", "A recording is still being finished at exit; it is recovered at the next start if it cannot finish");
                break;
            }
        }
        w.Closing.Clear();
    }

    /// <summary>Waits for cancellation, a configuration change or the timeout — never a plain sleep.</summary>
    private void WaitWake(CancellationToken token, int ms)
    {
        if (token.IsCancellationRequested) return;
        try { WaitHandle.WaitAny(_waitHandles, ms); }
        catch (ObjectDisposedException) { }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _cts.Cancel(); }
        catch (ObjectDisposedException) { }

        // Waits for an in-flight SnapshotReady to return; nothing is published after this block
        lock (_publishLock) _stopped = true;

        var worker = _worker;
        if (worker == null || Volatile.Read(ref _started) == 0)
        {
            // Never started: nothing else owns the handles
            ReleaseHandlesVote();
            ReleaseHandlesVote();
            return;
        }
        if (worker != Thread.CurrentThread // Dispose from a SnapshotReady handler: the loop exits on its own
            && !worker.Join(_opt.ShutdownWait))
            Log.Warn("Telemetry", $"Telemetry worker is still closing its source after {_opt.ShutdownWait.TotalSeconds:0.#} s; it finishes in the background");
        ReleaseHandlesVote();
    }
}
