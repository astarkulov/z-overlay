using System.Diagnostics;
using System.IO;
using ApexHUD.Core.Diagnostics;
using ApexHUD.Core.RaceControl.Composition;
using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.RaceControl.Extraction;
using ApexHUD.Core.RaceControl.History;
using ApexHUD.Core.RaceControl.Strategy;
using ApexHUD.Core.Telemetry;
using ApexHUD.Core.Telemetry.Sdk;
using ApexHUD.Core.Telemetry.Simulation;

namespace ApexHUD.Tests.RaceControl.Scenarios;

/// <summary>
/// QA-04: the Race Control pipeline without <c>App</c> for scenario and load tests (12 §2 "Сценарные"):
/// <c>RaceSimulator</c> → <see cref="TelemetryService"/> (production builder and extraction, TEL-03/TEL-04) →
/// <see cref="RaceEventChannel"/> → <see cref="HistoryEngine"/> → <see cref="StrategyEngine"/> →
/// <see cref="RaceControlComposer"/> (<see cref="RaceControlFrame"/>). Everything is built from the public APIs of these
/// classes; no timing, fuel, pit or identity algorithm is repeated here (01 §3, AGENTS.md §6). The host of the
/// application (<c>RaceControlHost</c>, INT-01) is not used: the rig owns the channel the way the host does.
/// <para><b>Lockstep</b> (deterministic, no lost events): the service runs on its own thread as in the app, reading an
/// unpaced source; the rig hooks <see cref="TelemetryServiceOptions.AfterBuild"/> — the telemetry thread after every
/// built frame — and there, before the frame's events go to the channel, drains the channel into the history
/// (<see cref="HistoryEngine.ProcessAvailable"/>: the history thread is never started, so it runs on the caller's
/// thread), steps the strategy on a manual clock of 1/60 s per built frame (its own 250 ms debounce / 1 s minimum
/// interval decide when it computes, 05 §8) and composes a frame every <see cref="RigOptions.ComposeEverySeconds"/>.
/// So at a <see cref="RigTick"/> of frame N the history and the live sample hold frames ≤ N − 1.</para>
/// <para><b>Pausing</b>: <see cref="RunUntil"/> blocks the telemetry thread inside the hook when its condition holds; the
/// test thread then reads the published states, may <see cref="ApplyCommands"/> (Pit Wall commands through
/// <see cref="HistoryEngine.TryEnqueue"/>) and <see cref="ComputeStrategyNow"/>, and continues with the next
/// <see cref="RunUntil"/>. Only one thread touches the history and the strategy at a time.</para>
/// <para>No file IO on the telemetry thread: the track map is off, refuel rates go to a temporary directory that is
/// deleted on <see cref="Dispose"/>, the application log is off (<c>Log.FilePath = null</c>), the history journal is
/// off. The rig never starts ApexHUD, never talks to iRacing and opens no window.</para>
/// </summary>
internal sealed class RaceControlRig : IDisposable
{
    public const double Hz = RaceSimulator.Hz;

    private readonly RigOptions _options;
    private readonly RigClock _clock = new();
    private readonly LiveSlot _live;
    private readonly string _tempDir;
    private readonly ManualResetEventSlim _paused = new(false);
    private readonly AutoResetEvent _resume = new(false);
    private readonly ManualResetEventSlim _disposing = new(false);
    private readonly List<Action<RigTick>> _observers = new();
    private volatile Func<RigTick, bool>? _stop;
    private Exception? _error;
    private bool _started;
    private bool _disposed;
    private long _frames;
    private double _nextCompose;
    private RigSimSource? _currentSim;
    private TelemetrySnapshot? _lastSnapshot;
    private RaceControlFrame? _lastFrame;
    private int _readerSkip;

    static RaceControlRig() => Log.FilePath = null;

    public RaceControlRig(RigOptions options)
    {
        _options = options;
        _tempDir = Path.Combine(Path.GetTempPath(), "apexhud-rig-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        Channel = new RaceEventChannel(options.ChannelCapacity);
        Tap = new TapChannel(Channel, options.TapWrites);
        History = new HistoryEngine(Tap, new HistoryEngineOptions
        {
            OnFault = (m, ex) => Faults.Add(m + ": " + ex.Message),
            DisposeBudget = TimeSpan.FromSeconds(20),
        });
        _live = new LiveSlot(this);
        Strategy = new StrategyEngine(History, _live, options.Strategy ?? StrategySettings.Default, _clock,
            logError: (m, ex) => Faults.Add(m + ": " + ex.Message));
        Composer = new RaceControlComposer();
        var config = options.Config ?? new TelemetryConfig { Source = SourceChoice.Live, EmitRaceEvents = true };
        Service = new TelemetryService(config, new TelemetryServiceOptions
        {
            SourceFactory = CreateSource,
            RaceEvents = Tap,
            AfterBuild = Gate,
            StaleAfterSeconds = options.StaleAfterSeconds,
            DisableTrackMap = true,
            RefuelRates = new RefuelRateStore(_tempDir),
        });
        Service.SnapshotReady += s => Volatile.Write(ref _lastSnapshot, s);
    }

    /// <summary>A rig on one simulator scenario, delivered as <paramref name="kind"/> (Live: the history space Live).</summary>
    public static RaceControlRig For(Func<RaceSimulator> scenario, DataSourceKind kind = DataSourceKind.Live,
        Action<RigOptions>? configure = null)
    {
        var o = new RigOptions();
        o.Sources["live"] = cfg => new RigSimSource(scenario(), kind, o.ScenarioClockSessionTime);
        configure?.Invoke(o);
        return new RaceControlRig(o);
    }

    public static RaceControlRig For(string scenarioId, DataSourceKind kind = DataSourceKind.Live, Action<RigOptions>? configure = null)
        => For(EnduranceScenarios.Get(scenarioId).Create, kind, configure);

    public RaceEventChannel Channel { get; }
    public TapChannel Tap { get; }
    public HistoryEngine History { get; }
    public StrategyEngine Strategy { get; }
    public RaceControlComposer Composer { get; }
    public TelemetryService Service { get; }

    /// <summary>History and strategy faults (they must stay empty in a healthy run).</summary>
    public List<string> Faults { get; } = new();

    /// <summary>Built frames so far (rig clock = frames / 60 s).</summary>
    public long Frames => Interlocked.Read(ref _frames);

    private volatile bool _readerPaused;

    /// <summary>While set the history does not read the channel at all (SC-23: losses pending at a boundary). Set while paused.</summary>
    public bool ReaderPaused
    {
        get => _readerPaused;
        set => _readerPaused = value;
    }

    /// <summary>The simulator of the current scenario source, or null.</summary>
    public RaceSimulator? Simulator => Volatile.Read(ref _currentSim)?.Sim;

    /// <summary>The last telemetry snapshot published by the service (phase 2 values: fuel, standings).</summary>
    public TelemetrySnapshot? LastSnapshot => Volatile.Read(ref _lastSnapshot);

    /// <summary>The last frame composed on the rig's 4 Hz cadence.</summary>
    public RaceControlFrame? LastFrame => Volatile.Read(ref _lastFrame);

    /// <summary>Observer on the telemetry thread at every built frame (after the history, strategy and frame steps).</summary>
    public void Observe(Action<RigTick> observer) => _observers.Add(observer);

    /// <summary>
    /// Runs the pipeline until <paramref name="stop"/> holds at a built frame, then pauses it there. Throws when the
    /// condition is not reached within <paramref name="wallTimeout"/> (default 5 min) or an observer threw.
    /// </summary>
    public void RunUntil(Func<RigTick, bool> stop, TimeSpan? wallTimeout = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ThrowIfFailed();
        _paused.Reset();
        _stop = stop;
        if (!_started)
        {
            _started = true;
            Service.Start();
        }
        else
        {
            _resume.Set();
        }
        if (!_paused.Wait(wallTimeout ?? TimeSpan.FromMinutes(5)))
            throw new Xunit.Sdk.XunitException(
                $"rig: condition not reached (frames {Frames}, scenario time {Simulator?.Time:0.000} s, faults: {string.Join("; ", Faults)})");
        ThrowIfFailed();
    }

    /// <summary>Runs until the scenario clock of the simulator reaches <paramref name="scenarioTime"/> s.</summary>
    public void RunUntilScenarioTime(double scenarioTime, TimeSpan? wallTimeout = null)
        => RunUntil(t => t.ScenarioTime >= scenarioTime - 1e-9, wallTimeout);

    /// <summary>Publishes a new telemetry configuration (source switch); takes effect when the pipeline continues.</summary>
    public void Configure(TelemetryConfig config) => Service.Configure(config);

    /// <summary>Paused: applies the queued history commands on the test thread (the history thread is never started).</summary>
    public void ApplyCommands()
    {
        RequirePaused();
        for (int guard = 0; guard < 10_000 && History.ProcessAvailable(); guard++) { }
    }

    /// <summary>
    /// Paused: one strategy pass over the current history and live sample, through the engine's own schedule (trigger,
    /// then the clock moved past the debounce and the minimum interval). Returns the published snapshot.
    /// </summary>
    public StrategySnapshot? ComputeStrategyNow()
    {
        RequirePaused();
        int before = Strategy.SnapshotsPublished;
        Strategy.Trigger();
        Strategy.Step();
        for (int i = 0; i < 4 && Strategy.SnapshotsPublished == before; i++)
        {
            _clock.Advance(1.5);
            Strategy.Step();
        }
        return Strategy.Current;
    }

    /// <summary>Paused: a frame of the current states (the composer never computes strategy itself).</summary>
    public RaceControlFrame Compose()
    {
        RequirePaused();
        return Composer.Compose(Service.LiveSample, History.Current, Strategy.Current, History.Version);
    }

    /// <summary>
    /// Ends the run as the host does at shutdown (05 §7.5): the service stops, the channel is completed and the history
    /// makes its final pass (drain, final gap). The states stay readable.
    /// </summary>
    public void Complete()
    {
        if (_disposed) return;
        _disposing.Set();
        Service.Dispose();
        Channel.Complete();
        History.Dispose();
        Strategy.Dispose();
        _disposed = true;
    }

    public void Dispose()
    {
        Complete();
        _paused.Dispose();
        _resume.Dispose();
        _disposing.Dispose();
        try { Directory.Delete(_tempDir, true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    // ------------------------------------------------------------------ telemetry thread

    private ITelemetrySource? CreateSource(TelemetryConfig cfg)
    {
        string key = cfg.Source switch
        {
            SourceChoice.Live => "live",
            SourceChoice.Scenario => "scenario:" + cfg.ScenarioId,
            SourceChoice.Playback => "playback",
            _ => "",
        };
        if (!_options.Sources.TryGetValue(key, out var factory)) return null;
        var src = factory(cfg);
        Volatile.Write(ref _currentSim, src as RigSimSource);
        return src;
    }

    private void Gate(SnapshotBuilder builder, BuildOptions options, TelemetryFrame frame)
    {
        if (_error is not null || _disposing.IsSet) return;
        try
        {
            long n = Interlocked.Increment(ref _frames);
            double rigTime = n / Hz;

            _options.BeforeTransfer?.Invoke(builder, frame);

            if (!_readerPaused && ++_readerSkip >= _options.ReaderEveryFrames)
            {
                _readerSkip = 0;
                for (int guard = 0; guard < 10_000 && History.ProcessAvailable(); guard++) { }
            }

            _clock.MoveTo(rigTime);
            if (_options.StrategyEnabled) Strategy.Step();

            RaceControlFrame? composed = null;
            if (rigTime + 1e-9 >= _nextCompose)
            {
                _nextCompose = rigTime + _options.ComposeEverySeconds;
                composed = Composer.Compose(Service.LiveSample, History.Current, Strategy.Current, History.Version);
                Volatile.Write(ref _lastFrame, composed);
            }

            var sim = Volatile.Read(ref _currentSim);
            var tick = new RigTick
            {
                Frame = n,
                RigTime = rigTime,
                SessionTime = frame.ReadDouble("SessionTime"),
                ScenarioTime = sim?.Sim.Time ?? double.NaN,
                Raw = frame,
                Sim = sim?.Sim,
                Composed = composed,
                History = History.Current,
                Live = Service.LiveSample,
                Strategy = Strategy.Current,
                Snapshot = LastSnapshot,
            };
            foreach (var o in _observers) o(tick);

            var stop = _stop;
            if (stop is not null && stop(tick))
            {
                _stop = null;
                _paused.Set();
                WaitHandle.WaitAny(new[] { _resume, _disposing.WaitHandle });
            }
        }
        catch (Exception ex)
        {
            _error = ex;
            try { _paused.Set(); } catch (ObjectDisposedException) { }
        }
    }

    private void ThrowIfFailed()
    {
        if (_error is { } e) throw new Xunit.Sdk.XunitException("rig: observer or pipeline step failed: " + e);
    }

    private void RequirePaused()
    {
        if (_disposed) return;
        if (_started && !_paused.IsSet) throw new InvalidOperationException("the rig is running");
    }

    /// <summary>Strategy view of the live sample: the service's Volatile slot (05 §2, §5).</summary>
    private sealed class LiveSlot(RaceControlRig rig) : ILiveRaceSampleView
    {
        public LiveRaceSample? Current => rig.Service.LiveSample;
    }
}

/// <summary>Options of <see cref="RaceControlRig"/>.</summary>
internal sealed class RigOptions
{
    /// <summary>Source by key: "live", "scenario:&lt;id&gt;", "playback" (from <see cref="TelemetryConfig.Source"/>).</summary>
    public Dictionary<string, Func<TelemetryConfig, ITelemetrySource>> Sources { get; } = new();
    /// <summary>First configuration (default: Live with Race Control on).</summary>
    public TelemetryConfig? Config { get; set; }
    /// <summary>Ring size of the channel (SC-16: 16 slots).</summary>
    public int ChannelCapacity { get; set; } = RaceEventChannel.DefaultCapacity;
    /// <summary>The history reads the channel only every n-th built frame (SC-16: an artificially slow reader).</summary>
    public int ReaderEveryFrames { get; set; } = 1;
    /// <summary>Record every write to the channel (ExtractorSeq, delivered or dropped) in <see cref="TapChannel"/>.</summary>
    public bool TapWrites { get; set; }
    /// <summary>As <see cref="TelemetryServiceOptions.StaleAfterSeconds"/>: the scenario is unpaced, a frozen tick is stale at once.</summary>
    public double StaleAfterSeconds { get; set; }
    /// <summary>SessionTime := the simulator clock, which keeps running while the sim is closed or frozen (SC-10).</summary>
    public bool ScenarioClockSessionTime { get; set; }
    public bool StrategyEnabled { get; set; } = true;
    public StrategySettings? Strategy { get; set; }
    public double ComposeEverySeconds { get; set; } = 0.25;
    /// <summary>Test seam on the telemetry thread after Build, before the frame's events go to the channel (SC-23 bursts).</summary>
    public Action<SnapshotBuilder, TelemetryFrame>? BeforeTransfer { get; set; }
}

/// <summary>One built frame as the rig saw it. History, live sample and strategy hold frames ≤ <see cref="Frame"/> − 1.</summary>
internal readonly record struct RigTick
{
    public long Frame { get; init; }
    /// <summary>Built frames / 60 s: the rig's monotonic clock (also the strategy's clock).</summary>
    public double RigTime { get; init; }
    /// <summary>SessionTime of the raw frame.</summary>
    public double SessionTime { get; init; }
    /// <summary>The simulator's own clock (NaN without a simulator source).</summary>
    public double ScenarioTime { get; init; }
    public TelemetryFrame Raw { get; init; }
    public RaceSimulator? Sim { get; init; }
    /// <summary>The frame composed at this tick (4 Hz), else null.</summary>
    public RaceControlFrame? Composed { get; init; }
    public RaceHistoryState History { get; init; }
    public LiveRaceSample? Live { get; init; }
    public StrategySnapshot? Strategy { get; init; }
    public TelemetrySnapshot? Snapshot { get; init; }
}

/// <summary>
/// A simulator scenario as a telemetry source: one 60 Hz step per read, no pacing. Like the app's sources it reports
/// Disconnected while the sim is closed (<see cref="RaceSimulator.IsSimExited"/>) and NoNewData while it is frozen.
/// Reconnecting skips the closed part at once (the scenario clock kept running). With
/// <see cref="ScenarioClockSessionTime"/> the frame's SessionTime is the scenario clock (the server clock of an online
/// race keeps running while this client is away).
/// </summary>
internal sealed class RigSimSource : ITelemetrySource
{
    private TelemetryFrame? _out;
    private int _lastTick = -1;

    public RigSimSource(RaceSimulator sim, DataSourceKind kind, bool scenarioClockSessionTime = false)
    {
        Sim = sim;
        Kind = kind;
        ScenarioClockSessionTime = scenarioClockSessionTime;
    }

    public RaceSimulator Sim { get; }
    public bool ScenarioClockSessionTime { get; }
    public DataSourceKind Kind { get; }
    public string Description => "RIG";
    public bool IsConnected { get; private set; }
    public int ConnectCalls { get; private set; }
    public int SessionInfoVersion => Sim.SessionInfoVersion;

    public bool TryConnect()
    {
        ConnectCalls++;
        int guard = 0;
        while (Sim.IsSimExited && guard++ < 10_000_000) Sim.Step();
        IsConnected = true;
        return true;
    }

    public void Disconnect() => IsConnected = false;

    public FrameReadResult ReadNext(int timeoutMs, out TelemetryFrame? frame) => ReadNext(timeoutMs, out frame, CancellationToken.None);

    public FrameReadResult ReadNext(int timeoutMs, out TelemetryFrame? frame, CancellationToken cancel)
    {
        frame = null;
        if (!IsConnected) return FrameReadResult.Disconnected;
        Sim.Step();
        if (Sim.IsSimExited)
        {
            IsConnected = false;
            return FrameReadResult.Disconnected;
        }
        var f = Sim.Frame;
        if (f.Tick == _lastTick) return FrameReadResult.NoNewData;
        _lastTick = f.Tick;
        if (!ScenarioClockSessionTime)
        {
            frame = f;
            return FrameReadResult.NewFrame;
        }
        if (_out == null || !ReferenceEquals(_out.Layout, f.Layout)) _out = new TelemetryFrame(f.Layout);
        System.Buffer.BlockCopy(f.Buffer, 0, _out.Buffer, 0, _out.Buffer.Length);
        _out.Write("SessionTime", Sim.Time);
        _out.Tick = f.Tick;
        frame = _out;
        return FrameReadResult.NewFrame;
    }

    public string GetSessionInfoYaml() => Sim.Yaml;
    public void Dispose() => IsConnected = false;
}

/// <summary>
/// The channel as both ends see it, plus an independent record of what was offered to it (oracle в for SC-16, SC-23):
/// per the contract every offered draft consumes one <c>ExtractorSeq</c> whether it is delivered or dropped, and
/// <see cref="IRaceEventChannel.AccountDropped"/> consumes <c>count</c>. The record numbers them itself.
/// </summary>
internal sealed class TapChannel(RaceEventChannel inner, bool record) : IRaceEventChannel
{
    private readonly object _gate = new();
    private readonly List<TapWrite> _writes = new();
    private uint _seq;

    public RaceEventChannel Inner => inner;

    /// <summary>Every offered draft in order (only with recording on).</summary>
    public List<TapWrite> Writes { get { lock (_gate) return new List<TapWrite>(_writes); } }

    /// <summary>ExtractorSeq values consumed so far by this count.</summary>
    public uint OfferedSeq { get { lock (_gate) return _seq; } }

    public bool TryWrite(in RaceEventDraft draft)
    {
        bool ok = inner.TryWrite(in draft);
        lock (_gate)
        {
            _seq++;
            if (record) _writes.Add(new TapWrite(_seq, ok, draft.Kind, draft.Header.SessionTime, draft.Source.SourceGeneration));
        }
        return ok;
    }

    public void AccountDropped(int count, double fromSessionTime, double toSessionTime)
    {
        inner.AccountDropped(count, fromSessionTime, toSessionTime);
        lock (_gate)
            for (int i = 0; i < count; i++)
            {
                _seq++;
                if (record) _writes.Add(new TapWrite(_seq, false, default, fromSessionTime, -1));
            }
    }

    public void BeginGeneration(long sourceGeneration) => inner.BeginGeneration(sourceGeneration);
    public void Complete() => inner.Complete();
    public int Drain(Span<RaceEventDraft> into) => inner.Drain(into);
    public bool TryTakeFinalGap(out AccumulatedGap gap) => inner.TryTakeFinalGap(out gap);
    public WaitHandle DataAvailable => inner.DataAvailable;
    public ulong DroppedTotal => inner.DroppedTotal;
    public RaceEventChannelState State => inner.State;
}

/// <summary>One draft offered to the channel: its ExtractorSeq, whether the ring took it, kind, time, generation.</summary>
internal readonly record struct TapWrite(uint ExtractorSeq, bool Delivered, RaceEventKind Kind, double SessionTime, long Generation);

/// <summary>Manual monotonic clock of the strategy engine: the rig time (1/60 s per built frame).</summary>
internal sealed class RigClock : TimeProvider
{
    private long _ticks;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => Interlocked.Read(ref _ticks);
    public double Now => GetTimestamp() / (double)TimestampFrequency;

    /// <summary>Moves to <paramref name="seconds"/> if that is later (never backwards).</summary>
    public void MoveTo(double seconds)
    {
        long t = (long)Math.Round(seconds * TimeSpan.TicksPerSecond);
        if (t > Interlocked.Read(ref _ticks)) Interlocked.Exchange(ref _ticks, t);
    }

    public void Advance(double seconds) => Interlocked.Add(ref _ticks, (long)Math.Round(seconds * TimeSpan.TicksPerSecond));
}
