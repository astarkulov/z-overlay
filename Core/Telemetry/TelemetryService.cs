using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using ApexHUD.Core.Diagnostics;
using ApexHUD.Core.RaceControl.Contracts;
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
    /// <summary>
    /// Race Control event channel (01 §3.1, 05 §5): while <see cref="TelemetryConfig.EmitRaceEvents"/> is set, the frame
    /// events of <see cref="SnapshotBuilder.Events"/> and the service's own gap events go here, stamped with generation,
    /// connection, playback epoch and history space. Null = the service behaves exactly as in v1.4.0 (R-01).
    /// The service only writes; <c>Complete</c> belongs to the owner of the channel (<c>RaceControlHost</c>).
    /// </summary>
    public IRaceEventChannel? RaceEvents { get; init; }
    /// <summary>
    /// Test seam: called on the telemetry thread after every frame that <c>Build</c> turned into a snapshot, before the
    /// frame buffer goes to the channel (tests put drafts into <see cref="SnapshotBuilder.Events"/> here). Runs inside the
    /// frame's error handling: an exception counts as a failed frame.
    /// </summary>
    internal Action<SnapshotBuilder, BuildOptions, TelemetryFrame>? AfterBuild { get; init; }
    /// <summary>
    /// Where the service takes the builder's latest <see cref="LiveRaceSample"/> for its slot. Null = the builder
    /// (<see cref="TelemetryService.BuilderLiveSample"/>); tests supply samples here.
    /// </summary>
    internal Func<SnapshotBuilder, LiveRaceSample?>? LiveSampleSource { get; init; }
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
///
/// Race Control (01 §3.1, 05 §5, TEL-04), only with <see cref="TelemetryServiceOptions.RaceEvents"/> and
/// <see cref="TelemetryConfig.EmitRaceEvents"/>; otherwise nothing below runs and the builder does not extract:
///  * after every built frame the frame buffer goes to the channel, stamped with generation, <see cref="ConnectionId"/>,
///    <see cref="PlaybackEpoch"/> and the history space of the source kind (the replay mode of a draft is kept);
///  * gap events of the service itself, from the last transferred frame to the first one after (session time; the end
///    is NaN when the session changed or the time went back): reconnect, Lost, Stale, forward seek, recording gap
///    records, Race Control switched off for a while (reason Unknown) — one gap per interruption, most severe reason;
///    a source switch writes SourceChanged (end NaN) in the old generation before the channel starts the new one;
///  * a watched iRacing replay (Live space, 05 §9.4, DL-048): ReplayNotLive from the last live frame to the first live
///    frame after the watch, in the live timeline; replay frames still hand over their events but never move the bounds;
///  * a race end the channel refused is held and offered again first when the ring has room (05 §7.5, DL-051);
///  * the latest <see cref="LiveRaceSample"/> goes to the <see cref="LiveSample"/> slot.
/// No IO and no per-frame allocation on this path; the telemetry thread never waits for the channel.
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
        /// <summary>A source of this generation was connected before (a playback that opens again starts over).</summary>
        public bool HadConnection;

        // ---- Race Control (TEL-04): only used while EmitActive
        public bool EmitActive;
        /// <summary>Session time / number / playback position / connection of the last frame whose events went to the
        /// channel (or that a seek reached). NaN time = nothing transferred in this generation yet.</summary>
        public double LastTxTime = double.NaN;
        public int LastTxSessionNum;
        public double LastTxPosition = double.NaN;
        public int LastTxConnection;
        /// <summary>Why the stream of transferred frames was interrupted since <see cref="LastTxTime"/>.</summary>
        public bool OutageStale, OutageLost, OutageSeek, OutagePaused;
        /// <summary>Recorder gap frames of the playback seen up to the last transferred frame.</summary>
        public long LastGapFrames;
        /// <summary>
        /// Live space: frames off the live edge (an iRacing replay is watched, 05 §9.4) were transferred since the last live
        /// frame (<see cref="LastTxTime"/>). The first live frame after closes the watch with one ReplayNotLive gap (DL-048).
        /// </summary>
        public bool ReplayWatch;
        /// <summary>
        /// A <c>RaceSessionEnded</c> the channel refused (05 §7.5, DL-051), with the service's stamp: offered again first, as
        /// soon as the ring has room for it and the pending marker. While it waits, later drafts are counted as lost.
        /// </summary>
        public bool EndHeld;
        public RaceEventDraft HeldEnd;
        /// <summary>The builder's sample last handed to the slot (reference comparison).</summary>
        public LiveRaceSample? LastSourceSample;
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

    // Race Control (TEL-04). Written by the worker only; read by any thread.
    private readonly Func<SnapshotBuilder, LiveRaceSample?> _liveSampleSource;
    private int _connectionId;
    private int _playbackEpoch;
    private LiveRaceSample? _liveSample;

    public event Action<TelemetrySnapshot>? SnapshotReady;

    public TelemetryService(TelemetryConfig config, TelemetryServiceOptions? options = null)
    {
        _opt = options ?? new TelemetryServiceOptions();
        _config = new ConfigState(config, 1);
        _waitHandles = new[] { _cts.Token.WaitHandle, _wake };
        if (!_opt.DisableTrackMap)
            _builder.MapLearner = new TrackMap.TrackMapLearner(_opt.TrackMapStore ?? new TrackMap.TrackMapStore());
        _builder.RefuelRates = _opt.RefuelRates ?? new RefuelRateStore();
        _liveSampleSource = _opt.LiveSampleSource ?? BuilderLiveSample;
    }

    /// <summary>
    /// SDK connection counter (05 §3.1): +1 on every successful <c>TryConnect</c> of any source. Monotonic in the
    /// process (never reset by a source switch), so a value identifies one connection. 0 before the first one.
    /// </summary>
    public int ConnectionId => Volatile.Read(ref _connectionId);

    /// <summary>
    /// Playback epoch (05 §3.1, §9.2): +1 when a playback starts over or jumps — a finished seek (back: rebuilt from the
    /// first frame; forward: run without transferring events), a loop, a playback file opened again. Monotonic in the
    /// process. Events of a new epoch may repeat what an earlier epoch delivered; the history router suppresses them.
    /// </summary>
    public int PlaybackEpoch => Volatile.Read(ref _playbackEpoch);

    /// <summary>
    /// Volatile slot of the latest <see cref="LiveRaceSample"/> (05 §2, §5), last one wins. Null without Race Control,
    /// after a source switch and before the builder's first sample. Stamped with the generation, connection, epoch and
    /// space of the service; when the source goes Stale or Lost the last sample is re-published with that freshness.
    /// </summary>
    public LiveRaceSample? LiveSample => Volatile.Read(ref _liveSample);

    /// <summary>
    /// The builder's latest <see cref="LiveRaceSample"/> (<see cref="SnapshotBuilder.LiveSample"/>, TEL-03): replaced on
    /// every heavy tick while the builder extracts, null otherwise (DL-033).
    /// </summary>
    internal static LiveRaceSample? BuilderLiveSample(SnapshotBuilder builder) => builder.LiveSample;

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
        UpdateEmission(w, cfg);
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
                    Interlocked.Increment(ref _connectionId);
                    // A playback that opens again reads from its first frame: what follows repeats earlier events
                    if (source is TelemetryPlaybackSource && w.HadConnection) Interlocked.Increment(ref _playbackEpoch);
                    w.HadConnection = true;
                }
                else
                {
                    w.NextConnectAt = now + w.Backoff;
                    w.Backoff = Math.Min(5.0, w.Backoff * 1.5);
                }
            }
            if (!source.IsConnected)
            {
                MarkOutage(w, lost: true);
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
            MarkOutage(w, lost: true);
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
                    MarkOutage(w, lost: false);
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
            // A new epoch has its own continuity: a wait before the loop (Stale) is not a gap of the new pass
            Interlocked.Increment(ref _playbackEpoch);
            w.OutageStale = w.OutageLost = w.OutageSeek = w.OutagePaused = false;
            w.LastGapFrames = pbLoop.GapFrames;
        }
        w.FpsFrames++;
        UpdateSourceFps(w, now);

        _builder.UpdateSessionInfo(source.SessionInfoVersion, source.GetSessionInfoYaml);
        UpdateRecording(w, frame, cfg);
        ApplyBuildOptions(cfg, source.Kind);
        // The builder stamps its drafts and its sample with the service's source (05 §7.2) before it extracts, so the
        // sample matches the slot's stamp and is handed over without a copy (TEL-03, DL-033)
        if (w.EmitActive) _builder.EventSource = StampOf(w, source);

        TelemetrySnapshot? built;
        try
        {
            built = _builder.Build(frame, _buildOptions);
            if (built != null) _opt.AfterBuild?.Invoke(_builder, _buildOptions, frame);
        }
        catch (Exception ex)
        {
            _builder.Diagnostics.ProcessingErrors++;
            if (w.EmitActive) AccountFailedFrame(_opt.RaceEvents!, _builder.Events);
            if (now - w.LastErrorLog > 5.0)
            {
                w.LastErrorLog = now;
                Log.Error("Pipeline", "Frame processing failed", ex);
            }
            // One bad frame keeps the last good data; persistent failure is reported as an error state
            if (now - w.LastGoodBuildAt >= _opt.StaleAfterSeconds)
            {
                MarkOutage(w, lost: true);
                PublishIdle(w, ConnectionState.ProcessingError, now);
            }
            return;
        }
        if (built == null) return;

        w.LastGoodBuildAt = now;
        w.IsStale = false;
        if (w.EmitActive) TransferFrame(w, source, frame, built.SessionTimeSeconds);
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
        // Without a channel nothing would read the events: the builder runs exactly the v1.4.0 path (R-01)
        _buildOptions.EmitRaceEvents = _opt.RaceEvents != null && cfg.EmitRaceEvents;
    }

    // ================================================================ Race Control (TEL-04)

    /// <summary>History space of a source kind (05 §3.1). The router moves Live frames off the live edge to IracingReplay.</summary>
    internal static HistorySpace SpaceOf(DataSourceKind kind) => kind switch
    {
        DataSourceKind.Live => HistorySpace.Live,
        DataSourceKind.Playback => HistorySpace.FilePlayback,
        DataSourceKind.Simulation => HistorySpace.Simulation,
        DataSourceKind.Demo => HistorySpace.Demo,
        _ => HistorySpace.Unknown
    };

    private RaceEventSource StampOf(Worker w, ITelemetrySource? source) =>
        new(w.Generation, _connectionId, _playbackEpoch, source == null ? HistorySpace.Demo : SpaceOf(source.Kind), ReplayMode.NotReplay);

    /// <summary>
    /// Race Control switched on or off (<see cref="TelemetryConfig.EmitRaceEvents"/>, not part of the source key: the
    /// generation stays). On: the channel learns the current generation. Off: the slot empties; if it comes back in the
    /// same generation, the time in between is a gap (reason Unknown).
    /// </summary>
    private void UpdateEmission(Worker w, TelemetryConfig cfg)
    {
        bool want = _opt.RaceEvents != null && cfg.EmitRaceEvents;
        if (want == w.EmitActive) return;
        w.EmitActive = want;
        if (want)
        {
            _opt.RaceEvents!.BeginGeneration(w.Generation);
            return;
        }
        if (!double.IsNaN(w.LastTxTime)) w.OutagePaused = true;
        w.LastSourceSample = null;
        Volatile.Write(ref _liveSample, null);
    }

    /// <summary>The source stopped delivering (Stale) or is gone (Lost): remembered for the gap, the slot degrades.</summary>
    private void MarkOutage(Worker w, bool lost)
    {
        if (!w.EmitActive) return;
        if (lost) w.OutageLost = true;
        else w.OutageStale = true;
        var s = Volatile.Read(ref _liveSample);
        var f = lost ? Freshness.Lost : Freshness.Stale;
        if (s != null && s.Freshness < f) Volatile.Write(ref _liveSample, s with { Freshness = f });
    }

    /// <summary>
    /// A new generation (05 §3.3, §7.5): the old one ends with <c>TelemetryGapDetected{SourceChanged}</c> from its last
    /// transferred frame (end NaN: what followed in that source is unknown), stamped with the old generation, and only
    /// then the channel starts the new generation (a pending overflow gap stays in the old one).
    /// </summary>
    private void EndGeneration(Worker w, IRaceEventChannel ch, long newGeneration)
    {
        // A held race end gets its last chance in its own generation (DL-051); then it is dropped: the router closes the
        // old timeline, and the end never moves into the new generation. Its loss is already in the channel's gap.
        if (w.EndHeld) TryReleaseEnd(w, ch);
        ClearHeldEnd(w);
        if (!double.IsNaN(w.LastTxTime))
        {
            var stamp = StampOf(w, w.Source);
            var gap = CreateGapDraft(GapReason.SourceChanged, w.LastTxTime, double.NaN, w.LastTxSessionNum, in stamp);
            ch.TryWrite(in gap);
        }
        ch.BeginGeneration(newGeneration);
    }

    private void ResetTransferState(Worker w)
    {
        w.LastTxTime = double.NaN;
        w.LastTxSessionNum = 0;
        w.LastTxPosition = double.NaN;
        w.LastTxConnection = _connectionId;
        w.OutageStale = w.OutageLost = w.OutageSeek = w.OutagePaused = false;
        w.LastGapFrames = 0;
        w.ReplayWatch = false;
        ClearHeldEnd(w);
        w.LastSourceSample = null;
        Volatile.Write(ref _liveSample, null);
    }

    /// <summary>
    /// After a built frame (01 §3.1): first a held race end (DL-051), then the gap that this frame closes, then the frame's
    /// events, then the slot.
    /// <para>iRacing replay (05 §9.4, DL-048): in the Live space a frame that is not live (until LV-01: any replay frame,
    /// the live edge included — the router's rule) still hands over its events (the router moves them to IracingReplay),
    /// but it does not continue the live stream: the bounds of the live gaps stay at the last live frame (a replay frame's
    /// session time goes back). The first live frame after the watch writes one <c>TelemetryGapDetected{ReplayNotLive}</c>
    /// from the last live frame to itself, stamped <c>NotReplay</c> so it reaches the live timeline — also when the watched
    /// frames held no event. A loss of the source while watching is part of that one interruption.</para>
    /// </summary>
    private void TransferFrame(Worker w, ITelemetrySource source, TelemetryFrame frame, double sessionTime)
    {
        var ch = _opt.RaceEvents!;
        var stamp = StampOf(w, source);
        int sessionNum = frame.ReadInt("SessionNum");
        long gapFrames = source is TelemetryPlaybackSource pb ? pb.GapFrames : 0;
        bool recordingGap = gapFrames > w.LastGapFrames;
        w.LastGapFrames = gapFrames;

        // DL-051: nothing of this frame overtakes a held race end; while it cannot go, this frame's drafts are lost
        bool holding = w.EndHeld && !TryReleaseEnd(w, ch);

        bool notLive = stamp.Space == HistorySpace.Live && _builder.LastReplayMode != ReplayMode.NotReplay;
        if (notLive)
        {
            // Watching a replay: the live stream waits for its next live frame (no live frame yet: nothing to bound)
            if (!double.IsNaN(w.LastTxTime)) w.ReplayWatch = true;
        }
        else
        {
            if (!double.IsNaN(w.LastTxTime) && TryGapReason(w, recordingGap, out var reason))
            {
                double from = w.LastTxTime;
                double to = sessionNum == w.LastTxSessionNum && sessionTime >= from ? sessionTime : double.NaN;
                var gap = CreateGapDraft(reason, from, to, w.LastTxSessionNum, in stamp);
                if (holding) ch.AccountDropped(1, from, from);
                else ch.TryWrite(in gap);
            }
            w.OutageStale = w.OutageLost = w.OutageSeek = w.OutagePaused = false;
            w.ReplayWatch = false;
        }

        if (holding) AccountFailedFrame(ch, _builder.Events);
        else WriteFrameEvents(ch, _builder.Events, in stamp, ref w.EndHeld, ref w.HeldEnd);

        if (!notLive)
        {
            if (double.IsFinite(sessionTime)) w.LastTxTime = sessionTime;
            w.LastTxSessionNum = sessionNum;
            w.LastTxPosition = source is TelemetryPlaybackSource p ? p.Position : double.NaN;
            w.LastTxConnection = _connectionId;
        }
        UpdateLiveSample(w, in stamp);
    }

    /// <summary>
    /// Offers the held race end (05 §7.5, DL-051) when the channel shows room for it and its pending marker: the writer is
    /// this thread and the reader only frees slots, so the write goes through, after the marker — the gap comes before the
    /// end, and the end keeps its time and reason. No room: no offer, so waiting adds no loss. No priority in the channel:
    /// the end waits for room like any draft. A gap closed in an older generation that still waits for room is not visible
    /// in <see cref="IRaceEventChannel.State"/>; then the offer is refused and counted like any loss, and the end stays held.
    /// </summary>
    private static bool TryReleaseEnd(Worker w, IRaceEventChannel ch)
    {
        var st = ch.State;
        if (st.IsCompleted) return false;
        int need = st.PendingGap.IsEmpty ? 1 : 2;
        if (st.Capacity - st.Count < need) return false;
        if (!ch.TryWrite(in w.HeldEnd)) return false;
        ClearHeldEnd(w);
        return true;
    }

    private static void ClearHeldEnd(Worker w)
    {
        w.EndHeld = false;
        w.HeldEnd = default;
    }

    /// <summary>One gap per interruption, the most severe cause first; a watched iRacing replay names the whole interruption
    /// of the live stream (05 §9.4: the live timeline gets ReplayNotLive for the time of the watch; the router replaces its own
    /// fallback gap only with this reason, DL-048).</summary>
    private bool TryGapReason(Worker w, bool recordingGap, out GapReason reason)
    {
        if (w.ReplayWatch) reason = GapReason.ReplayNotLive;
        else if (w.LastTxConnection != _connectionId) reason = GapReason.Reconnect;
        else if (w.OutageLost) reason = GapReason.SourceLost;
        else if (w.OutageStale) reason = GapReason.SourceStale;
        else if (w.OutageSeek) reason = GapReason.SeekForward;
        else if (w.OutagePaused) reason = GapReason.Unknown;
        else if (recordingGap) reason = GapReason.RecordingGap;
        else
        {
            reason = default;
            return false;
        }
        return true;
    }

    /// <summary>
    /// Copies the drafts of one frame into the channel with the service's stamp (the draft's replay mode is kept), then
    /// folds the drafts the frame buffer refused into the channel's accumulated gap (05 §7.5). Allocation-free.
    /// </summary>
    internal static void WriteFrameEvents(IRaceEventChannel ch, RaceEventBuffer events, in RaceEventSource stamp)
    {
        bool endHeld = false;
        RaceEventDraft heldEnd = default;
        WriteFrameEvents(ch, events, in stamp, ref endHeld, ref heldEnd);
    }

    /// <summary>
    /// As <see cref="WriteFrameEvents(IRaceEventChannel, RaceEventBuffer, in RaceEventSource)"/>, and a
    /// <c>RaceSessionEnded</c> the channel refuses is kept in <paramref name="heldEnd"/> (05 §7.5, DL-051): it is already
    /// counted in the channel's gap and is offered again later. The drafts after it in this frame are counted as lost
    /// instead of offered, so none of them overtakes the end. Allocation-free.
    /// </summary>
    internal static void WriteFrameEvents(IRaceEventChannel ch, RaceEventBuffer events, in RaceEventSource stamp,
        ref bool endHeld, ref RaceEventDraft heldEnd)
    {
        var items = events.Items;
        int lost = 0;
        double lostFrom = double.NaN, lostTo = double.NaN;
        for (int i = 0; i < items.Length; i++)
        {
            var d = items[i];
            d.Source = new RaceEventSource(stamp.SourceGeneration, stamp.ConnectionId, stamp.PlaybackEpoch, stamp.Space, d.Source.Replay);
            if (endHeld)
            {
                double t = d.Header.SessionTime;
                if (lost == 0)
                {
                    lostFrom = t;
                    lostTo = t;
                }
                else
                {
                    if (t < lostFrom) lostFrom = t;
                    if (t > lostTo) lostTo = t;
                }
                lost++;
                continue;
            }
            if (!ch.TryWrite(in d) && d.Kind == RaceEventKind.RaceSessionEnded)
            {
                endHeld = true;
                heldEnd = d;
            }
        }
        if (lost > 0) ch.AccountDropped(lost, lostFrom, lostTo);
        if (events.OverflowCount > 0)
            ch.AccountDropped(events.OverflowCount, events.OverflowFromSessionTime, events.OverflowToSessionTime);
    }

    /// <summary>
    /// A frame whose processing failed after extraction: its drafts never reach the channel, so they are counted as
    /// lost there (they join the accumulated ChannelOverflow gap, 05 §7.4: every loss is visible).
    /// </summary>
    internal static void AccountFailedFrame(IRaceEventChannel ch, RaceEventBuffer events)
    {
        int lost = events.Count + events.OverflowCount;
        if (lost <= 0) return;
        double from = events.OverflowFromSessionTime, to = events.OverflowToSessionTime;
        var items = events.Items;
        for (int i = 0; i < items.Length; i++)
        {
            double t = items[i].Header.SessionTime;
            if (double.IsNaN(from) || t < from) from = t;
            if (double.IsNaN(to) || t > to) to = t;
        }
        ch.AccountDropped(lost, from, to);
        events.Clear(); // never transferred later
    }

    /// <summary><c>TelemetryGapDetected</c> of the service: a time gap (no events counted), header time = its start.</summary>
    internal static RaceEventDraft CreateGapDraft(GapReason reason, double from, double to, int sessionNum, in RaceEventSource stamp)
    {
        var payload = new TelemetryGapPayload
        {
            Reason = reason,
            FromSessionTime = from,
            ToSessionTime = to,
            SourceGeneration = stamp.SourceGeneration,
        };
        return RaceEventDraft.Create(RaceEventKind.TelemetryGapDetected, from, sessionNum, -1, -1,
            ValueOrigin.Observed, EventQuality.None, in payload, null, stamp);
    }

    /// <summary>
    /// Hands the builder's latest sample to the slot when it changed. A sample whose stamp differs from the service's
    /// (the builder does not know connection and epoch) is re-stamped once per sample — the heavy tick, not every frame.
    /// </summary>
    private void UpdateLiveSample(Worker w, in RaceEventSource stamp)
    {
        var s = _liveSampleSource(_builder);
        if (ReferenceEquals(s, w.LastSourceSample)) return;
        w.LastSourceSample = s;
        if (s != null && (s.SourceGeneration != stamp.SourceGeneration || s.ConnectionId != stamp.ConnectionId
            || s.PlaybackEpoch != stamp.PlaybackEpoch || s.Space != stamp.Space))
        {
            s = s with
            {
                SourceGeneration = stamp.SourceGeneration,
                ConnectionId = stamp.ConnectionId,
                PlaybackEpoch = stamp.PlaybackEpoch,
                Space = stamp.Space,
            };
        }
        Volatile.Write(ref _liveSample, s);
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
            // The frames of a seek are built but their events are not transferred (05 §5): a new epoch; past the last
            // transferred position the skipped part is a SeekForward gap, closed by the next transferred frame. Back
            // (rebuilt from the first frame) leaves no gap: the history already holds that part.
            Interlocked.Increment(ref _playbackEpoch);
            if (w.EmitActive)
            {
                w.OutageStale = w.OutageLost = w.OutagePaused = false;
                w.OutageSeek = pb.Position > w.LastTxPosition;
                w.LastGapFrames = pb.GapFrames;
            }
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
        if (w.EmitActive) EndGeneration(w, _opt.RaceEvents!, cs.Generation);
        StopRecording(w, "source switched");
        CloseSource(w);
        _builder.Reset();
        w.Generation = cs.Generation;
        w.HadConnection = false;
        ResetTransferState(w);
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
