using System.Diagnostics;
using System.Windows.Media;
using ApexHUD.Core.Diagnostics;
using ApexHUD.Core.RaceControl.Composition;
using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.RaceControl.History;
using ApexHUD.Core.RaceControl.Storage;
using ApexHUD.Core.RaceControl.Strategy;
using ApexHUD.Core.Settings;
using ApexHUD.Core.Telemetry;
using ApexHUD.Core.Telemetry.TrackMap;
using ApexHUD.Windows.RaceControl;
using ApexHUD.Windows.RaceControl.Controls.Charts;
using ApexHUD.Windows.RaceControl.Shell;
using ApexHUD.Windows.RaceControl.Views.PitWall;
using RecordingStatusView = ApexHUD.Windows.RaceControl.Views.Recording.RecordingStatusView;

namespace ApexHUD.Core.RaceControl;

/// <summary>Timings and test seams of <see cref="RaceControlHost"/>.</summary>
public sealed record RaceControlHostOptions
{
    /// <summary>Composition rate of the open window: 4 Hz (05 §2, §8).</summary>
    public TimeSpan ComposeInterval { get; init; } = TimeSpan.FromMilliseconds(250);

    /// <summary>Budget of the history final pass at shutdown (05 §7.5); the whole <see cref="RaceControlHost.Dispose"/> stays ≤ 5 s.</summary>
    public TimeSpan HistoryDisposeBudget { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Budget of the whole <see cref="RaceControlHost.Dispose"/> (05 §7.5, INT-01 «Dispose ≤ 5 s»): the strategy ends in
    /// parallel with the history's final pass, and Dispose waits for it only for what is left of this budget.
    /// </summary>
    public TimeSpan DisposeBudget { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Pause before the history thread resumes after a fault (05 §13).</summary>
    public TimeSpan HistoryRestartDelay { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Assumptions of the strategy engine (null = <see cref="StrategySettings.Default"/>). Its fuel reserve and timed-race
    /// rule are always replaced by the user's fuel settings from the telemetry configuration (DL-046,
    /// <see cref="RaceControlHost.Configure"/>).
    /// </summary>
    public StrategySettings? Strategy { get; init; }

    /// <summary>Fault report of the Race Control threads (default: the rate-limited log). Never rethrown.</summary>
    public Action<string, Exception>? OnFault { get; init; }

    /// <summary>Test seam: the strategy computation (fault injection into the strategy thread).</summary>
    internal StrategyCompute? StrategyCompute { get; init; }

    /// <summary>Test seam: called for every draft on the history thread (fault injection, <see cref="HistoryEngine.BeforeDraft"/>).</summary>
    internal Action<RaceEventDraft>? HistoryBeforeDraft { get; init; }

    /// <summary>Test seam: called before every composition (fault injection into the composer).</summary>
    internal Action? BeforeCompose { get; init; }

    /// <summary>Test seam: no timer; the test calls <see cref="RaceControlHost.Tick"/>.</summary>
    internal bool ManualTicks { get; init; }

    /// <summary>
    /// Test seam: the journal of the live history (HIST-06) — its folder and its writer, IO and clock seams. Null:
    /// <see cref="RaceControlHost.DefaultJournalRoot"/> (in the app <see cref="RaceDirectory.DefaultLiveRoot"/>, 06 §2) with
    /// the journal's defaults. <see cref="HistoryJournalOptions.InitialMode"/> is always replaced by
    /// <see cref="RaceControlHost.HistoryRecording"/>. Tests pass their own temporary folder, never %AppData%.
    /// </summary>
    internal HistoryJournalOptions? Journal { get; init; }

    /// <summary>
    /// Test seam: «the telemetry has started» (default <see cref="TelemetryService.IsRunning"/>). The startup recovery waits
    /// for it (06 §8.2: in the background after the telemetry started).
    /// </summary>
    internal Func<bool>? TelemetryStarted { get; init; }
}

/// <summary>
/// Owner of the Race Control pipeline (05 §2, §7.5, §10; INT-01, INT-08). Created after <see cref="TelemetryService"/>,
/// which got the same <see cref="IRaceEventChannel"/> in <see cref="TelemetryServiceOptions.RaceEvents"/>; the host owns
/// the channel (only it calls <c>Complete</c>). The constructor does no IO and starts no thread. The host itself never
/// touches the disk: every journal and recovery IO runs on the history thread (HIST-06, <see cref="HistoryEngine"/>).
/// <list type="bullet">
/// <item><b>Collection</b> (04 §10): starts on the first open of the window — history thread "ApexHUD-History", strategy
/// thread "ApexHUD-Strategy", and <see cref="TelemetryConfig.EmitRaceEvents"/> switched on with <c>with</c> (not part of
/// the source key: <see cref="TelemetryService.Generation"/> stays). Closing the window does not stop it: it goes on to
/// the end of the current race — a new timeline or a source change (05 §3.1) — and reopening shows the same history. If
/// the race ended while the window was closed and <see cref="HistoryRecording"/> is Off, collection stops: emission off,
/// both threads end, the history is dropped (memory freed, the unwritten buffer of the journal with it).</item>
/// <item><b>Recording</b> (04 §10, 06 §14, INT-08): every collection has the journal of the live history
/// (<see cref="HistoryEngineOptions.Journal"/>, folder <see cref="RaceDirectory.DefaultLiveRoot"/>). It writes only while
/// <see cref="HistoryRecording"/> is LiveRaces — Off by default, switched on only by the user: the window's switch (UI-09)
/// sends <see cref="SetHistoryRecording"/> through <see cref="Commands"/>, which sets this property (one path, INT-08-f1);
/// the App saves the choice in the settings and copies the setting here at start and on every settings change (the same
/// value again changes nothing). A change reaches the running history as <see cref="SetHistoryRecording"/>. With
/// recording off the journal keeps the events of the live timelines in memory
/// (≤ <see cref="HistoryJournalOptions.MaxUnwrittenEvents"/> per timeline, 06 §8.2), so switching it on during a race
/// writes that race from <c>Seq</c> 1.</item>
/// <item><b>Startup recovery</b> (06 §8.2, §14.4, DL-022): with recording on, the first host tick after the telemetry
/// started begins a collection without the window, telemetry emission still off. Its history thread restores the newest
/// Active timeline from the journal before it reads the channel. Nothing restored → the collection ends (a race the window
/// never led is not recorded in MVP, INT-04). A restored timeline → emission on: when the same online race appears, the
/// router continues it (same <c>TimelineId</c>, <c>TelemetryGapDetected{ProcessRestart}</c>) and the journal writes it —
/// window open, closed or never opened. Another race → a new timeline, the restored one closed unchanged (router); once
/// no restored race is followed any more (or recording is switched off) this collection ends. Opening the window turns it
/// into the window's collection.</item>
/// <item><b>Return to a saved race</b> (06 §14.5, DL-027): continuing a closed or saved timeline on a reliable identity
/// match is the router's and the journal's (HIST-06); the window and the overlays follow the current timeline without a
/// restart.</item>
/// <item><b>OwnEntryId</b> (DL-042): the history engine gets the live sample slot, so the router assigns «наша команда»
/// automatically from <c>PlayerCarIdx</c>; <c>CamCarIdx</c> is only read and never moves it.</item>
/// <item><b>Strategy assumptions</b> (07 §5.1, DL-046): the fuel reserve m and the timed-race extra lap are the user's
/// fuel settings, the same values FuelTracker gets; a settings change reaches the running strategy (<see cref="Configure"/>).</item>
/// <item><b>Composition</b>: while the window is open, a 4 Hz timer composes a <see cref="RaceControlFrame"/>
/// (<see cref="LatestFrame"/>, <see cref="FrameReady"/> on the timer thread; the UI takes the latest one).</item>
/// <item><b>Faults</b> (05 §13): the history and strategy threads isolate their own exceptions, the journal turns a disk
/// failure into «только память» (06 §14.3); a failed composition is counted and skipped. Nothing of it reaches the
/// telemetry thread or the overlays.</item>
/// <item><b>Shutdown</b> (05 §7.5): <see cref="Dispose"/> after the telemetry was disposed: channel <c>Complete</c> (the
/// accumulated gap becomes the final gap) → the history thread reads to the end and the journal writes the rest and flushes
/// (the manifest stays Active) → strategy ends. ≤ 5 s; a final pass over its budget leaves the timeline Incomplete.</item>
/// </list>
/// Nothing here sends anything to iRacing.
/// </summary>
public sealed class RaceControlHost : IDisposable
{
    private static string? _defaultJournalRoot;

    private readonly TelemetryService _telemetry;
    private readonly IRaceEventChannel _channel;
    private readonly RaceControlHostOptions _opt;
    private readonly Action<string, Exception> _onFault;
    private readonly Func<bool> _telemetryStarted;
    private readonly LiveSlot _live;
    private readonly RaceControlComposer _composer = new();
    private readonly DurationWindow _composeTimes = new(); // the timer thread writes (one tick at a time), diagnostics read
    private readonly object _gate = new();

    private TelemetryConfig _config;
    private Session? _session;          // guarded by _gate; read with Volatile.Read
    private HistoryEngine? _lingering;  // a stopped history whose thread outlived its budget (still a reader)
    private Timer? _timer;
    private int _ticking;
    private bool _windowOpen;
    private bool _emitting;             // guarded by _gate: EmitRaceEvents asked of the telemetry
    private bool _recoveryPending;      // guarded by _gate: recording was switched on with no collection running
    private Guid _closedTimeline;
    private long _closedGeneration;
    private int _recording = (int)HistoryRecordingMode.Off;
    private RaceControlFrame? _latest;
    private long _composeFaults, _sessionsStarted, _sessionsStopped;
    private bool _disposed;

    public RaceControlHost(TelemetryService telemetry, IRaceEventChannel channel, RaceControlHostOptions? options = null)
    {
        _telemetry = telemetry ?? throw new ArgumentNullException(nameof(telemetry));
        _channel = channel ?? throw new ArgumentNullException(nameof(channel));
        _opt = options ?? new RaceControlHostOptions();
        _onFault = _opt.OnFault ?? ((what, ex) => Log.Error("RaceControl", what, ex));
        _telemetryStarted = _opt.TelemetryStarted ?? (() => telemetry.IsRunning);
        _live = new LiveSlot(telemetry);
        _config = telemetry.Config;
        Commands = new CommandSink(this);
    }

    /// <summary>
    /// Folder of the live timelines when <see cref="RaceControlHostOptions.Journal"/> is not given: the existing
    /// <see cref="RaceDirectory.DefaultLiveRoot"/> (06 §2), computed, never created here. The test assembly points it at a
    /// temporary folder once at load, so no test of the host can read or write the user's %AppData%.
    /// </summary>
    internal static string DefaultJournalRoot
    {
        get => Volatile.Read(ref _defaultJournalRoot) ?? RaceDirectory.DefaultLiveRoot;
        set => Volatile.Write(ref _defaultJournalRoot, value);
    }

    /// <summary>
    /// User commands of the window (05 §6.3): to the running history, false while nothing is collected.
    /// <see cref="SetHistoryRecording"/> is the exception (INT-08-f1, DL-053): it is not queued directly but sets
    /// <see cref="HistoryRecording"/>, so the host's mode, the mode it hands to the history and the startup recovery never
    /// disagree; it is accepted (true) whether or not a collection runs, refused only when invalid or after
    /// <see cref="Dispose"/>. The same mode again changes nothing.
    /// </summary>
    public IRaceCommandSink Commands { get; }

    /// <summary>
    /// History and strategy threads are running. The telemetry emits race events for every collection except a startup
    /// recovery that has not restored a timeline yet (<see cref="IsEmitting"/>).
    /// </summary>
    public bool IsCollecting => Volatile.Read(ref _session) != null;

    /// <summary>The telemetry was asked to emit race events (<see cref="TelemetryConfig.EmitRaceEvents"/>).</summary>
    public bool IsEmitting
    {
        get { lock (_gate) return _emitting; }
    }

    /// <summary>The collection runs without the window only to continue a restored timeline (startup recovery, 06 §14.4).</summary>
    public bool IsFollowingRestoredRace => Volatile.Read(ref _session) is { RecoveryOnly: true };

    public bool IsWindowOpen => Volatile.Read(ref _windowOpen);

    /// <summary>The history being collected (null while not collecting).</summary>
    public IHistoryView? History => Volatile.Read(ref _session)?.History;

    /// <summary>The strategy of the collected history (null while not collecting).</summary>
    public IStrategyView? Strategy => Volatile.Read(ref _session)?.Strategy;

    /// <summary>The latest composed frame (null before the first one and after collection stopped).</summary>
    public RaceControlFrame? LatestFrame => Volatile.Read(ref _latest);

    /// <summary>A new frame (timer thread, 4 Hz while the window is open). Subscribers only hand it to the UI thread.</summary>
    public event Action<RaceControlFrame>? FrameReady;

    /// <summary>Compositions that failed (skipped; the previous frame stays).</summary>
    public long ComposeFaults => Interlocked.Read(ref _composeFaults);

    /// <summary>
    /// Duration of the compositor frame, p50 / p99 of the last <see cref="DurationWindow.DefaultCapacity"/> successful
    /// compositions (INT-03, INT-08-f2, DL-054): measured on the timer thread around the composition, percentiles computed
    /// on the reader's thread (diagnostics). <see cref="DurationStats.None"/> before the first frame.
    /// </summary>
    public DurationStats ComposeTimes => _composeTimes.Read();

    public long SessionsStarted => Interlocked.Read(ref _sessionsStarted);
    public long SessionsStopped => Interlocked.Read(ref _sessionsStopped);

    /// <summary>Duration of the last <see cref="Dispose"/> (diagnostics; 05 §7.5 budget 5 s).</summary>
    public TimeSpan LastDisposeDuration { get; private set; }

    /// <summary>
    /// <c>RaceControl.HistoryRecording</c> (04 §10): Off by default; LiveRaces only by the user's action (UI-09, the App
    /// copies the setting here on every settings change — the same value again changes nothing). A change goes to the
    /// running history as <see cref="SetHistoryRecording"/> (the journal applies it on the history thread). Switched on with
    /// no collection running: the startup recovery is armed for the next tick after the telemetry started. No IO here.
    /// </summary>
    public HistoryRecordingMode HistoryRecording
    {
        get => (HistoryRecordingMode)Volatile.Read(ref _recording);
        set
        {
            var mode = Enum.IsDefined(value) ? value : HistoryRecordingMode.Off;
            lock (_gate)
            {
                var old = (HistoryRecordingMode)Volatile.Read(ref _recording);
                Volatile.Write(ref _recording, (int)mode);
                if (_disposed) return;
                if (mode != old)
                {
                    _recoveryPending = mode == HistoryRecordingMode.LiveRaces && _session == null;
                    if (_recoveryPending) EnsureTimer();
                }
                SendRecording(_session);
            }
        }
    }

    internal HistoryEngine? HistoryEngine => Volatile.Read(ref _session)?.History;
    internal StrategyEngine? StrategyEngine => Volatile.Read(ref _session)?.Strategy;

    /// <summary>
    /// Every telemetry configuration of the app goes through here, so a settings change never switches Race Control
    /// emission off: <c>EmitRaceEvents</c> is set with <c>with</c> while emitting (same source key, same generation).
    /// </summary>
    public void Configure(TelemetryConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        lock (_gate)
        {
            _config = config;
            _telemetry.Configure(config with { EmitRaceEvents = _emitting });
            if (_session?.Strategy is { } strategy)
            {
                var wanted = StrategySettingsFor(config);
                var now = strategy.Settings;
                // A change of the assumptions is a strategy trigger (05 §8): only when they really changed
                if (!now.FuelMarginLaps.Equals(wanted.FuelMarginLaps) || now.TimedRaceExtraLap != wanted.TimedRaceExtraLap)
                    strategy.Settings = wanted;
            }
        }
    }

    /// <summary>
    /// The strategy assumptions from the user's settings (07 §5.1, DL-046): the reserve m of the fuel-save alert is the
    /// fuel margin FuelTracker gets (<see cref="TelemetryConfig.FuelMarginLaps"/>, from
    /// <c>AppSettings.FuelSafetyMarginLaps</c>) and the timed-race rule is <see cref="TelemetryConfig.FuelTimedRaceExtraLap"/>
    /// (<c>AppSettings.FuelTimedRaceExtraLap</c>) — the same values the overlays use, not a second setting. Everything
    /// else comes from <see cref="RaceControlHostOptions.Strategy"/>.
    /// </summary>
    internal StrategySettings StrategySettingsFor(TelemetryConfig config) =>
        (_opt.Strategy ?? StrategySettings.Default) with
        {
            FuelMarginLaps = config.FuelMarginLaps,
            TimedRaceExtraLap = config.FuelTimedRaceExtraLap,
        };

    /// <summary>
    /// The window was opened (UI thread): collection starts if it is not running. A collection that only follows a restored
    /// race (startup recovery) becomes the window's: from now on everything is collected.
    /// </summary>
    public void WindowOpened()
    {
        lock (_gate)
        {
            if (_disposed) return;
            Volatile.Write(ref _windowOpen, true);
            if (_session is { } s)
            {
                s.RecoveryOnly = false;
                if (!_emitting) SetEmission(true);
                return;
            }
            StartCollecting(recoveryOnly: false);
        }
    }

    /// <summary>
    /// The window was closed (UI thread): collection goes on to the end of the current race — the timeline and the source
    /// generation it follows now are remembered.
    /// </summary>
    public void WindowClosed()
    {
        lock (_gate)
        {
            Volatile.Write(ref _windowOpen, false);
            _closedGeneration = _telemetry.Generation;
            _closedTimeline = _session?.History.Current.Timeline.TimelineId ?? Guid.Empty;
        }
    }

    /// <summary>Under <see cref="_gate"/>. No IO: the engine's constructor does none, the journal's IO is on its thread.</summary>
    private void StartCollecting(bool recoveryOnly)
    {
        if (_session != null) return;
        if (_lingering is { IsRunning: true })
        {
            // A reader is still inside the channel: a second one would break the single-reader rule (05 §7.1)
            _onFault("Race Control: the previous history thread has not stopped yet; collection not started",
                new InvalidOperationException("history reader still running"));
            return;
        }
        _lingering = null;

        // Emission is off here: drafts left from an earlier collection belong to a race that already ended
        var scratch = new RaceEventDraft[HistoryEngine.BatchSize];
        while (_channel.Drain(scratch) > 0) { }
        uint first = unchecked(_channel.State.LastExtractorSeq + 1);
        if (first == 0) first = 1;

        var mode = HistoryRecording;
        var journal = (_opt.Journal ?? new HistoryJournalOptions { LiveRoot = DefaultJournalRoot }) with { InitialMode = mode };
        var history = new HistoryEngine(_channel, new HistoryEngineOptions
        {
            LiveSample = _live,
            OnFault = (what, ex) => _onFault("Race Control history: " + what, ex),
            RestartDelay = _opt.HistoryRestartDelay,
            DisposeBudget = _opt.HistoryDisposeBudget,
            FirstExtractorSeq = first,
            Journal = journal, // writes only while recording is on (HIST-06); its IO runs on the history thread
        })
        {
            BeforeDraft = _opt.HistoryBeforeDraft,
        };
        var strategy = new StrategyEngine(history, _live, StrategySettingsFor(_config), null, _opt.StrategyCompute,
            (what, ex) => _onFault("Race Control strategy: " + what, ex));
        var session = new Session(history, strategy, recoveryOnly) { SentMode = mode };
        if (recoveryOnly)
        {
            // Applied in the first round of the history thread, after the journal's startup recovery: the publication that
            // follows tells FollowRestored that the recovery has finished, whether or not it restored a timeline.
            history.TryEnqueue(new SetHistoryRecording(mode));
        }
        history.Start();
        strategy.Start();
        Volatile.Write(ref _session, session);
        _recoveryPending = false;
        Interlocked.Increment(ref _sessionsStarted);
        if (!recoveryOnly) SetEmission(true);
        EnsureTimer();
        Log.Info("RaceControl", recoveryOnly
            ? "History recording is on: looking for a saved race to continue (startup recovery)"
            : "History collection started", 0);
    }

    /// <summary>Under <see cref="_gate"/>: EmitRaceEvents of the telemetry, set with <c>with</c> (same generation).</summary>
    private void SetEmission(bool on)
    {
        _emitting = on;
        _telemetry.Configure(_config with { EmitRaceEvents = on });
    }

    /// <summary>Under <see cref="_gate"/>: the compose / follow timer (not with <see cref="RaceControlHostOptions.ManualTicks"/>).</summary>
    private void EnsureTimer()
    {
        if (_opt.ManualTicks || _disposed) return;
        _timer ??= new Timer(_ => Tick(), null, Timeout.Infinite, Timeout.Infinite);
        _timer.Change(_opt.ComposeInterval, _opt.ComposeInterval);
    }

    /// <summary>
    /// Under <see cref="_gate"/>: the recording mode to the running history (<see cref="SetHistoryRecording"/>, applied by
    /// the journal on the history thread). A command the full queue refused is sent again on the next tick.
    /// </summary>
    private void SendRecording(Session? s)
    {
        var mode = HistoryRecording;
        if (s is null || s.SentMode == mode) return;
        if (s.History.TryEnqueue(new SetHistoryRecording(mode))) s.SentMode = mode;
    }

    /// <summary>
    /// One timer step (timer thread; tests call it directly). No collection: start the armed startup recovery once the
    /// telemetry runs. Open window: compose and publish a frame. Startup recovery without the window: follow the restored
    /// race (<see cref="FollowRestored"/>). Closed window with recording Off: stop when the race the window followed has
    /// ended (new timeline or source change, 05 §3.1).
    /// </summary>
    internal void Tick()
    {
        if (Interlocked.Exchange(ref _ticking, 1) != 0) return;
        try
        {
            var s = Volatile.Read(ref _session);
            if (s == null)
            {
                StartRecoveryWhenDue();
                return;
            }
            lock (_gate) SendRecording(s);
            if (Volatile.Read(ref _windowOpen)) Compose(s);
            else if (s.RecoveryOnly) FollowRestored(s);
            else if (RaceEnded(s)) StopCollecting(s, "The race ended with the window closed: history collection stopped and released");
        }
        catch (Exception ex)
        {
            _onFault("Race Control host tick", ex);
        }
        finally
        {
            Volatile.Write(ref _ticking, 0);
        }
    }

    /// <summary>
    /// The startup recovery (06 §8.2: in the background after the telemetry started): a collection without the window and
    /// without emission; its history thread restores the newest Active timeline before it reads the channel.
    /// </summary>
    private void StartRecoveryWhenDue()
    {
        lock (_gate)
        {
            if (!_recoveryPending || _disposed || _session != null) return;
            if (HistoryRecording != HistoryRecordingMode.LiveRaces)
            {
                _recoveryPending = false;
                return;
            }
            if (!_telemetryStarted()) return;
            StartCollecting(recoveryOnly: true);
        }
    }

    /// <summary>
    /// A collection without the window that only continues a restored race (06 §14.4, DL-022). Waits for the end of the
    /// startup recovery (the first publication of the history), then emission on while a restored Live timeline still
    /// waits for its race or continues it; ends when none does (nothing restored, another race closed it, a source change)
    /// or recording was switched off. A race the window never led is not recorded in MVP (INT-04).
    /// </summary>
    private void FollowRestored(Session s)
    {
        if (HistoryRecording != HistoryRecordingMode.LiveRaces)
        {
            StopCollecting(s, "History recording switched off: the collection without the window stopped");
            return;
        }
        var history = s.History;
        if (!s.RecoveryKnown)
        {
            if (history.Version == 0) return; // the startup recovery still runs on the history thread
            s.RecoveryKnown = true;
        }
        if (!FollowsRestoredRace(history.Timelines))
        {
            StopCollecting(s, "No saved race to continue (or it ended): the collection without the window stopped");
            return;
        }
        lock (_gate)
        {
            if (ReferenceEquals(_session, s) && s.RecoveryOnly && !_emitting)
            {
                SetEmission(true);
                Log.Info("RaceControl", "A saved race was restored: collection and recording continue when it comes back", 0);
            }
        }
    }

    /// <summary>A Live timeline restored from the journal that still waits for its race (Recovered) or continues it (Active).</summary>
    private static bool FollowsRestoredRace(System.Collections.Immutable.ImmutableArray<RaceHistoryState> timelines)
    {
        foreach (var t in timelines)
        {
            if (t.Timeline.Space != HistorySpace.Live || !t.Runtime.Recovered) continue;
            if (t.Timeline.Status is TimelineStatus.Recovered or TimelineStatus.Active) return true;
        }
        return false;
    }

    private void Compose(Session s)
    {
        RaceControlFrame frame;
        try
        {
            long started = Stopwatch.GetTimestamp();
            _opt.BeforeCompose?.Invoke();
            var history = s.History;
            frame = _composer.Compose(_live.Current, history.Current, s.Strategy.Current, history.Version);
            _composeTimes.AddSince(started); // a failed composition is counted in ComposeFaults, not timed
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref _composeFaults);
            _onFault("Race Control composition", ex);
            return;
        }
        Volatile.Write(ref _latest, frame);
        try
        {
            FrameReady?.Invoke(frame);
        }
        catch (Exception ex)
        {
            _onFault("Race Control frame subscriber", ex);
        }
    }

    private bool RaceEnded(Session s)
    {
        if (HistoryRecording != HistoryRecordingMode.Off) return false;
        long generation;
        Guid followed;
        lock (_gate)
        {
            generation = _closedGeneration;
            followed = _closedTimeline;
        }
        if (_telemetry.Generation != generation) return true;   // source change
        if (followed == Guid.Empty) return true;                 // no race was followed: nothing to continue
        var now = s.History.Current.Timeline.TimelineId;
        return now != Guid.Empty && now != followed;             // a new timeline
    }

    /// <summary>
    /// Ends a collection (timer thread): emission off, the strategy ends, the history makes its final pass (the journal
    /// writes the rest and flushes on the history thread) and is dropped with its unwritten buffer.
    /// </summary>
    private void StopCollecting(Session expected, string why)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_session, expected) || _windowOpen) return; // reopened meanwhile
            Volatile.Write(ref _session, null);
            SetEmission(false);
            if (!_recoveryPending) _timer?.Change(Timeout.Infinite, Timeout.Infinite);
            Volatile.Write(ref _latest, null);
            expected.Strategy.Dispose();
            expected.History.Dispose(); // final pass; no Complete: the channel lives on for the next collection
            if (expected.History.IsRunning) _lingering = expected.History;
            Interlocked.Increment(ref _sessionsStopped);
        }
        Log.Info("RaceControl", why, 0);
    }

    /// <summary>
    /// Shutdown (05 §7.5), after <see cref="TelemetryService.Dispose"/>: the timer stops, the channel is completed (its
    /// accumulated gap becomes the final gap), the history thread reads to the end and applies it, the journal writes the
    /// rest and flushes (its manifest stays Active, 06 §8.2; over the budget the timeline becomes Incomplete), the strategy
    /// ends. The channel is disposed only when no thread uses it any more.
    /// </summary>
    public void Dispose()
    {
        var sw = Stopwatch.StartNew();
        Session? s;
        Timer? timer;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _recoveryPending = false;
            Volatile.Write(ref _windowOpen, false);
            s = _session;
            timer = _timer;
            _timer = null;
        }
        if (timer != null)
        {
            using var done = new ManualResetEvent(false);
            if (timer.Dispose(done)) done.WaitOne(TimeSpan.FromSeconds(1));
        }
        try { _channel.Complete(); }
        catch (Exception ex) { _onFault("Race Control channel completion", ex); }
        if (s != null)
        {
            // The strategy's own join (up to 5 s) must not add to the history budget: it ends on a pool thread while the
            // history reads to the end, and Dispose waits for it only for the rest of DisposeBudget (a stuck pass is
            // left to end on its own; its thread is a background thread)
            var strategyEnded = Task.Run(s.Strategy.Dispose);
            s.History.Dispose();
            var left = _opt.DisposeBudget - sw.Elapsed;
            try
            {
                if (!strategyEnded.Wait(left > TimeSpan.Zero ? left : TimeSpan.Zero))
                    Log.Warn("RaceControl", "The strategy thread did not end within the shutdown budget");
            }
            catch (AggregateException ex)
            {
                _onFault("Race Control strategy shutdown", ex.InnerException ?? ex);
            }
        }
        bool readersDone = !(s?.History.IsRunning ?? false) && !(_lingering?.IsRunning ?? false);
        if (readersDone && !_telemetry.IsRunning && _channel is IDisposable d) d.Dispose();
        LastDisposeDuration = sw.Elapsed;
    }

    private sealed class Session(HistoryEngine history, StrategyEngine strategy, bool recoveryOnly)
    {
        public HistoryEngine History { get; } = history;
        public StrategyEngine Strategy { get; } = strategy;

        /// <summary>Started without the window to continue a restored race (startup recovery); cleared when the window opens.</summary>
        public volatile bool RecoveryOnly = recoveryOnly;

        /// <summary>The startup recovery has finished (timer thread only).</summary>
        public bool RecoveryKnown;

        /// <summary>The recording mode last handed to the history (guarded by the host's gate).</summary>
        public HistoryRecordingMode SentMode;
    }

    /// <summary>The telemetry's live sample slot (05 §2): the strategy and the composer never call telemetry engines.</summary>
    private sealed class LiveSlot(TelemetryService telemetry) : ILiveRaceSampleView
    {
        public LiveRaceSample? Current => telemetry.LiveSample;
    }

    private sealed class CommandSink(RaceControlHost host) : IRaceCommandSink
    {
        public bool TryEnqueue(RaceCommand command)
        {
            if (command is SetHistoryRecording rec)
            {
                // The window's recording switch (UI-09): one path, through the host's mode (INT-08-f1)
                if (!Enum.IsDefined(rec.Mode)) return false;
                lock (host._gate)
                {
                    if (host._disposed) return false;
                    host.HistoryRecording = rec.Mode; // the same mode again changes nothing
                }
                return true;
            }
            return Volatile.Read(ref host._session)?.History.TryEnqueue(command) ?? false;
        }
    }
}

/// <summary>
/// p50 / p99 of the last durations of a <see cref="DurationWindow"/> (INT-03, INT-08-f2, 11 B-07), milliseconds.
/// <see cref="Samples"/> = 0: nothing measured yet, both NaN.
/// </summary>
public readonly record struct DurationStats(int Samples, double P50Ms, double P99Ms)
{
    public static DurationStats None => new(0, double.NaN, double.NaN);
}

/// <summary>
/// The last <see cref="Capacity"/> durations of one repeated piece of work (INT-08-f2, DL-054): the compositor frame of
/// <see cref="RaceControlHost"/> and the pass of <see cref="Strategy.StrategyEngine"/>. The worker measures with
/// <see cref="Stopwatch.GetTimestamp"/> and calls <see cref="Add"/> — one store into a fixed ring and one counter, no
/// allocation, no lock, no IO; it never runs on the telemetry thread. <see cref="Read"/> (diagnostics, UI thread) copies
/// the ring and computes the percentiles there. One writer at a time (the host's tick guard, the strategy thread); a
/// reader may race the writer and then sees a slot's previous or newer value — both real recent durations.
/// Percentile: nearest rank of the ascending values, the ⌈q·n⌉-th of n.
/// </summary>
public sealed class DurationWindow
{
    /// <summary>Durations kept: about a minute of compositor frames at 4 Hz, four minutes of strategy passes at 1 Hz.</summary>
    public const int DefaultCapacity = 256;

    private readonly long[] _ticks;
    private readonly long _frequency;
    private long _count;

    public DurationWindow() : this(DefaultCapacity, Stopwatch.Frequency) { }

    /// <param name="frequency">Ticks per second of the values given to <see cref="Add"/> (<see cref="Stopwatch.Frequency"/>).</param>
    internal DurationWindow(int capacity, long frequency)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(frequency, 1);
        _ticks = new long[capacity];
        _frequency = frequency;
    }

    public int Capacity => _ticks.Length;

    /// <summary>Durations added since creation (not only those still kept).</summary>
    public long Count => Interlocked.Read(ref _count);

    /// <summary>A duration between two <see cref="Stopwatch.GetTimestamp"/> values (the writer's thread; no allocation).</summary>
    public void AddSince(long startTimestamp) => Add(Stopwatch.GetTimestamp() - startTimestamp);

    /// <summary>One duration in ticks of the window's frequency (the writer's thread; no allocation). Negative counts as 0.</summary>
    public void Add(long elapsedTicks)
    {
        long n = Interlocked.Read(ref _count);
        Interlocked.Exchange(ref _ticks[n % _ticks.Length], Math.Max(0, elapsedTicks));
        Interlocked.Exchange(ref _count, n + 1); // published after the slot: a reader never takes an unwritten slot
    }

    /// <summary>p50 / p99 of the kept durations (any thread; allocates a copy — diagnostics only).</summary>
    public DurationStats Read()
    {
        long n = Interlocked.Read(ref _count);
        int k = (int)Math.Min(n, _ticks.Length);
        if (k == 0) return DurationStats.None;
        var copy = new long[k];
        for (int i = 0; i < k; i++) copy[i] = Interlocked.Read(ref _ticks[i]);
        Array.Sort(copy);
        return new DurationStats(k, Ms(NearestRank(copy, 50)), Ms(NearestRank(copy, 99)));
    }

    private static long NearestRank(long[] sorted, int percent)
    {
        int rank = (int)((percent * (long)sorted.Length + 99) / 100); // ⌈percent·n / 100⌉ in integers
        return sorted[Math.Clamp(rank, 1, sorted.Length) - 1];
    }

    private double Ms(long ticks) => ticks * 1000.0 / _frequency;
}

/// <summary>
/// Creates the real Race Control window for <see cref="RaceControlWindowLauncher"/> (INT-01): the shell from the
/// settings (workspace, density, scale, collapsed panels), placement from and to <c>RaceControl.Window</c>, the Pit Wall
/// (UI-03) and the Strategist workspace (UI-04, DL-043: charts, commands, track maps, UI clock) — S-01 in the strip,
/// S-03 and S-05 in the Strategist, S-10 in Engineer and Pit Wall — and the recording status with its switch in the status
/// line (UI-09, INT-08-f1). The window is a normal window (not topmost, not click-through); closing it does not end ApexHUD.
/// </summary>
public static class RaceControlWindowFactory
{
    /// <param name="recordingChosen">
    /// The user's recording choice after the host took it (INT-08-f1, DL-053): the App saves it through its existing
    /// settings path. The switch itself only sends <see cref="SetHistoryRecording"/> through
    /// <see cref="RaceControlHost.Commands"/> (which sets <see cref="RaceControlHost.HistoryRecording"/>) and writes
    /// <c>settings.HistoryRecording</c> in memory; the UI writes no file. Called once per real change, never for the same
    /// mode again.
    /// </param>
    public static RaceControlWindow Create(RaceControlHost host, RaceControlSettings settings, TrackMapStore? trackMaps,
        Func<Matrix, IReadOnlyList<MonitorInfo>>? monitors = null, Func<TimeSpan>? uiClock = null, TimeProvider? time = null,
        Action<HistoryRecordingMode>? recordingChosen = null)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(settings);
        var shell = settings.CreateShell();
        var window = new RaceControlWindow(shell,
            () => settings.Window?.ToPlacement(),
            p => settings.Window = RaceControlWindowSettings.From(p),
            monitors);
        PitWallView.Register(window, new PitWallViewModel(host.Commands, time));
        StrategistWorkspace.Register(window, new ChartWorkspace(), host.Commands, trackMaps, uiClock);
        InstallRecording(window, host, settings, recordingChosen);
        window.Closing += (_, _) => settings.CaptureShell(shell);
        if (host.LatestFrame is { } frame) window.ApplyFrame(frame);
        return window;
    }

    /// <summary>
    /// UI-09 in the real window (INT-08-f1, DL-053): the status in the status line, the switch on the host's command path
    /// and the setting (Off by default); each real change of the user's choice goes to <paramref name="recordingChosen"/>
    /// once — a frame, an error text or the same choice again is not a change.
    /// </summary>
    private static void InstallRecording(RaceControlWindow window, RaceControlHost host, RaceControlSettings settings,
        Action<HistoryRecordingMode>? recordingChosen)
    {
        RecordingStatusView.Install(window, host.Commands, settings);
        if (recordingChosen == null) return;
        var vm = window.Shell.Recording;
        var chosen = vm.RequestedMode;
        vm.Changed += (_, _) =>
        {
            var mode = vm.RequestedMode;
            if (mode == chosen) return;
            chosen = mode;
            recordingChosen(mode);
        };
    }
}
