using System.Diagnostics;
using System.Windows.Media;
using ApexHUD.Core.Diagnostics;
using ApexHUD.Core.RaceControl.Composition;
using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.RaceControl.History;
using ApexHUD.Core.RaceControl.Strategy;
using ApexHUD.Core.Settings;
using ApexHUD.Core.Telemetry;
using ApexHUD.Core.Telemetry.TrackMap;
using ApexHUD.Windows.RaceControl;
using ApexHUD.Windows.RaceControl.Controls.Charts;
using ApexHUD.Windows.RaceControl.Shell;
using ApexHUD.Windows.RaceControl.Views.PitWall;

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
}

/// <summary>
/// Owner of the Race Control pipeline (05 §2, §7.5, §10; INT-01). Created after <see cref="TelemetryService"/>, which
/// got the same <see cref="IRaceEventChannel"/> in <see cref="TelemetryServiceOptions.RaceEvents"/>; the host owns the
/// channel (only it calls <c>Complete</c>). The constructor does no IO and starts no thread.
/// <list type="bullet">
/// <item><b>Collection</b> (04 §10): starts on the first open of the window — history thread "ApexHUD-History", strategy
/// thread "ApexHUD-Strategy", and <see cref="TelemetryConfig.EmitRaceEvents"/> switched on with <c>with</c> (not part of
/// the source key: <see cref="TelemetryService.Generation"/> stays). Closing the window does not stop it: it goes on to
/// the end of the current race — a new timeline or a source change (05 §3.1) — and reopening shows the same history. If
/// the race ended while the window was closed and <see cref="HistoryRecording"/> is Off, collection stops: emission off,
/// both threads end, the history is dropped (memory freed). Writing to disk (LiveRaces) is INT-04: here the history
/// lives in memory only (<see cref="HistoryEngineOptions.Journal"/> = null).</item>
/// <item><b>OwnEntryId</b> (DL-042): the history engine gets the live sample slot, so the router assigns «наша команда»
/// automatically from <c>PlayerCarIdx</c>; <c>CamCarIdx</c> is only read and never moves it.</item>
/// <item><b>Strategy assumptions</b> (07 §5.1, DL-046): the fuel reserve m and the timed-race extra lap are the user's
/// fuel settings, the same values FuelTracker gets; a settings change reaches the running strategy (<see cref="Configure"/>).</item>
/// <item><b>Composition</b>: while the window is open, a 4 Hz timer composes a <see cref="RaceControlFrame"/>
/// (<see cref="LatestFrame"/>, <see cref="FrameReady"/> on the timer thread; the UI takes the latest one).</item>
/// <item><b>Faults</b> (05 §13): the history and strategy threads isolate their own exceptions; a failed composition is
/// counted and skipped. Nothing of it reaches the telemetry thread or the overlays.</item>
/// <item><b>Shutdown</b> (05 §7.5): <see cref="Dispose"/> after the telemetry was disposed: channel <c>Complete</c> (the
/// accumulated gap becomes the final gap) → the history thread reads to the end → strategy ends. ≤ 5 s.</item>
/// </list>
/// Nothing here sends anything to iRacing.
/// </summary>
public sealed class RaceControlHost : IDisposable
{
    private readonly TelemetryService _telemetry;
    private readonly IRaceEventChannel _channel;
    private readonly RaceControlHostOptions _opt;
    private readonly Action<string, Exception> _onFault;
    private readonly LiveSlot _live;
    private readonly RaceControlComposer _composer = new();
    private readonly object _gate = new();

    private TelemetryConfig _config;
    private Session? _session;          // guarded by _gate; read with Volatile.Read
    private HistoryEngine? _lingering;  // a stopped history whose thread outlived its budget (still a reader)
    private Timer? _timer;
    private int _ticking;
    private bool _windowOpen;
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
        _live = new LiveSlot(telemetry);
        _config = telemetry.Config;
        Commands = new CommandSink(this);
    }

    /// <summary>User commands of the window (05 §6.3): to the running history, false while nothing is collected.</summary>
    public IRaceCommandSink Commands { get; }

    /// <summary>History and strategy threads are running and the telemetry emits race events.</summary>
    public bool IsCollecting => Volatile.Read(ref _session) != null;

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

    public long SessionsStarted => Interlocked.Read(ref _sessionsStarted);
    public long SessionsStopped => Interlocked.Read(ref _sessionsStopped);

    /// <summary>Duration of the last <see cref="Dispose"/> (diagnostics; 05 §7.5 budget 5 s).</summary>
    public TimeSpan LastDisposeDuration { get; private set; }

    /// <summary>
    /// <c>RaceControl.HistoryRecording</c> (04 §10). Off: the history ends with the race when the window is closed.
    /// LiveRaces keeps collecting; the journal on disk is INT-04.
    /// </summary>
    public HistoryRecordingMode HistoryRecording
    {
        get => (HistoryRecordingMode)Volatile.Read(ref _recording);
        set => Volatile.Write(ref _recording, (int)(Enum.IsDefined(value) ? value : HistoryRecordingMode.Off));
    }

    internal HistoryEngine? HistoryEngine => Volatile.Read(ref _session)?.History;
    internal StrategyEngine? StrategyEngine => Volatile.Read(ref _session)?.Strategy;

    /// <summary>
    /// Every telemetry configuration of the app goes through here, so a settings change never switches Race Control
    /// emission off: <c>EmitRaceEvents</c> is set with <c>with</c> while collecting (same source key, same generation).
    /// </summary>
    public void Configure(TelemetryConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        lock (_gate)
        {
            _config = config;
            _telemetry.Configure(config with { EmitRaceEvents = _session != null });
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

    /// <summary>The window was opened (UI thread): collection starts if it is not running.</summary>
    public void WindowOpened()
    {
        lock (_gate)
        {
            if (_disposed) return;
            Volatile.Write(ref _windowOpen, true);
            StartCollecting();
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

    private void StartCollecting()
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

        var history = new HistoryEngine(_channel, new HistoryEngineOptions
        {
            LiveSample = _live,
            OnFault = (what, ex) => _onFault("Race Control history: " + what, ex),
            RestartDelay = _opt.HistoryRestartDelay,
            DisposeBudget = _opt.HistoryDisposeBudget,
            FirstExtractorSeq = first,
            Journal = null, // memory only; the journal is INT-04
        })
        {
            BeforeDraft = _opt.HistoryBeforeDraft,
        };
        var strategy = new StrategyEngine(history, _live, StrategySettingsFor(_config), null, _opt.StrategyCompute,
            (what, ex) => _onFault("Race Control strategy: " + what, ex));
        history.Start();
        strategy.Start();
        Volatile.Write(ref _session, new Session(history, strategy));
        Interlocked.Increment(ref _sessionsStarted);
        _telemetry.Configure(_config with { EmitRaceEvents = true });

        if (!_opt.ManualTicks)
        {
            _timer ??= new Timer(_ => Tick(), null, Timeout.Infinite, Timeout.Infinite);
            _timer.Change(_opt.ComposeInterval, _opt.ComposeInterval);
        }
        Log.Info("RaceControl", "History collection started", 0);
    }

    /// <summary>
    /// One timer step (timer thread; tests call it directly). Open window: compose and publish a frame. Closed window with
    /// recording Off: stop when the race the window followed has ended (new timeline or source change, 05 §3.1).
    /// </summary>
    internal void Tick()
    {
        if (Interlocked.Exchange(ref _ticking, 1) != 0) return;
        try
        {
            var s = Volatile.Read(ref _session);
            if (s == null) return;
            if (Volatile.Read(ref _windowOpen)) Compose(s);
            else if (RaceEnded(s)) StopCollecting(s);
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

    private void Compose(Session s)
    {
        RaceControlFrame frame;
        try
        {
            _opt.BeforeCompose?.Invoke();
            var history = s.History;
            frame = _composer.Compose(_live.Current, history.Current, s.Strategy.Current, history.Version);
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

    private void StopCollecting(Session expected)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_session, expected) || _windowOpen) return; // reopened meanwhile
            Volatile.Write(ref _session, null);
            _telemetry.Configure(_config with { EmitRaceEvents = false });
            _timer?.Change(Timeout.Infinite, Timeout.Infinite);
            Volatile.Write(ref _latest, null);
            expected.Strategy.Dispose();
            expected.History.Dispose(); // final pass in memory; no Complete: the channel lives on for the next collection
            if (expected.History.IsRunning) _lingering = expected.History;
            Interlocked.Increment(ref _sessionsStopped);
        }
        Log.Info("RaceControl", "The race ended with the window closed: history collection stopped and released", 0);
    }

    /// <summary>
    /// Shutdown (05 §7.5), after <see cref="TelemetryService.Dispose"/>: the timer stops, the channel is completed (its
    /// accumulated gap becomes the final gap), the history thread reads to the end and applies it, the strategy ends.
    /// The channel is disposed only when no thread uses it any more.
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

    private sealed record Session(HistoryEngine History, StrategyEngine Strategy);

    /// <summary>The telemetry's live sample slot (05 §2): the strategy and the composer never call telemetry engines.</summary>
    private sealed class LiveSlot(TelemetryService telemetry) : ILiveRaceSampleView
    {
        public LiveRaceSample? Current => telemetry.LiveSample;
    }

    private sealed class CommandSink(RaceControlHost host) : IRaceCommandSink
    {
        public bool TryEnqueue(RaceCommand command) => Volatile.Read(ref host._session)?.History.TryEnqueue(command) ?? false;
    }
}

/// <summary>
/// Creates the real Race Control window for <see cref="RaceControlWindowLauncher"/> (INT-01): the shell from the
/// settings (workspace, density, scale, collapsed panels), placement from and to <c>RaceControl.Window</c>, the Pit Wall
/// (UI-03) and the Strategist workspace (UI-04, DL-043: charts, commands, track maps, UI clock) — S-01 in the strip,
/// S-03 and S-05 in the Strategist, S-10 in Engineer and Pit Wall. The window is a normal window (not topmost, not
/// click-through); closing it does not end ApexHUD.
/// </summary>
public static class RaceControlWindowFactory
{
    public static RaceControlWindow Create(RaceControlHost host, RaceControlSettings settings, TrackMapStore? trackMaps,
        Func<Matrix, IReadOnlyList<MonitorInfo>>? monitors = null, Func<TimeSpan>? uiClock = null, TimeProvider? time = null)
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
        window.Closing += (_, _) => settings.CaptureShell(shell);
        if (host.LatestFrame is { } frame) window.ApplyFrame(frame);
        return window;
    }
}
