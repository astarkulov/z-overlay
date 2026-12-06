using System.Collections.Concurrent;
using System.Collections.Immutable;
using ApexHUD.Core.Diagnostics;
using ApexHUD.Core.RaceControl.Contracts;

namespace ApexHUD.Core.RaceControl.History;

/// <summary>Settings of <see cref="HistoryEngine"/>. Defaults follow 05 §7.1, §10, §13.</summary>
public sealed record HistoryEngineOptions
{
    /// <summary>Upper bound of one wait for <see cref="IRaceEventChannel.DataAvailable"/> (05 §7.1).</summary>
    public const int MaxWaitMilliseconds = 250;

    /// <summary>Wait for data, ms; clamped to 1…<see cref="MaxWaitMilliseconds"/>.</summary>
    public int WaitMilliseconds { get; init; } = MaxWaitMilliseconds;

    /// <summary>Pause before the history thread resumes after an exception (05 §13).</summary>
    public TimeSpan RestartDelay { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// How long <see cref="HistoryEngine.Dispose"/> waits for the final pass (drain the channel, apply the final gap). Part of the
    /// host's 5 s shutdown budget (05 §10); when exceeded the timeline is published as Incomplete (05 §7.5).
    /// </summary>
    public TimeSpan DisposeBudget { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>Live sample slot (TEL-04): <c>PlayerCarIdx</c> for the automatic "our team" (05 §3.2). Optional.</summary>
    public ILiveRaceSampleView? LiveSample { get; init; }

    /// <summary>Receiver of applied events and timeline changes on the history thread (HIST-06 journal, tests). Optional.</summary>
    public IAppliedEventSink? Sink { get; init; }

    /// <summary>TimelineId factory (tests); default <see cref="Guid.NewGuid"/>.</summary>
    public Func<Guid>? NewTimelineId { get; init; }

    /// <summary>Called on the history thread when it fails (05 §13); default writes the application log.</summary>
    public Action<string, Exception>? OnFault { get; init; }

    /// <summary>ExtractorSeq of the first draft the channel will deliver (the channel numbers from 1, 05 §7.2).</summary>
    public uint FirstExtractorSeq { get; init; } = 1;
}

/// <summary>Diagnostics of the history thread, published with the state (Volatile). Every loss is counted (05 §7.4).</summary>
public sealed record HistoryEngineDiagnostics
{
    public static HistoryEngineDiagnostics Initial { get; } = new();

    /// <summary>Exceptions caught on the history thread (05 §13).</summary>
    public long Faults { get; init; }
    /// <summary>Restarts after an exception, each followed by a HistoryRestart gap.</summary>
    public long Restarts { get; init; }
    /// <summary>Drafts thrown away with the batch that failed (inside the HistoryRestart gaps).</summary>
    public long DiscardedOnFault { get; init; }
    /// <summary>ExtractorSeq jumps without a marker (05 §7.1), each applied as an ExtractorSeqJump gap.</summary>
    public long ExtractorSeqJumps { get; init; }
    /// <summary>ExtractorSeq going backwards (a writer bug); the drafts are applied, natural keys drop duplicates.</summary>
    public long ExtractorSeqRegressions { get; init; }
    /// <summary>Batches drained from the channel.</summary>
    public long Batches { get; init; }
    /// <summary>Commands accepted by TryEnqueue that could not become an event (no timeline).</summary>
    public long CommandsNotApplied { get; init; }
    /// <summary>VersionChanged subscribers that threw (they must only set a flag).</summary>
    public long SubscriberErrors { get; init; }
    /// <summary>The router's counters at the time of publication.</summary>
    public RouterCounters Router { get; init; }
    /// <summary>Final gaps taken from the channel after Complete, or its pending gap at shutdown (05 §7.5).</summary>
    public long FinalGapsApplied { get; init; }
}

/// <summary>
/// The history thread "ApexHUD-History" (05 §2, HIST-03): reads the event channel, checks <c>ExtractorSeq</c> continuity,
/// routes events into timelines (<see cref="TimelineRouter"/>, which assigns <c>Seq</c> and runs the reducers), applies
/// user commands, and publishes the immutable state. Memory only: the journal is HIST-06.
/// <list type="bullet">
/// <item><b>Waiting</b> (05 §7.1): on <see cref="IRaceEventChannel.DataAvailable"/> or a command, at most 250 ms per wait.</item>
/// <item><b>Publication</b> (05 §1 p.6, §12): <see cref="Current"/> and <see cref="Timelines"/> are written with
/// <c>Volatile.Write</c> after every applied batch; <see cref="Version"/> grows; <see cref="VersionChanged"/> is raised on this
/// thread — subscribers only set a flag.</item>
/// <item><b>Continuity</b> (05 §7.1, DL-021): a data draft must have <c>ExtractorSeq == expected</c>, a channel marker
/// <c>From == expected</c> and <c>ExtractorSeq == To</c>. A jump without a marker becomes
/// <c>TelemetryGapDetected{ExtractorSeqJump}</c> before the draft that revealed it.</item>
/// <item><b>Commands</b> (05 §6.3): queue of <see cref="CommandQueueCapacity"/>, written by the UI thread only;
/// <see cref="TryEnqueue"/> = false → nothing is applied.</item>
/// <item><b>Faults</b> (05 §13): an exception is logged, the state is published with "история остановлена"
/// (<see cref="HistoryRuntimeStatus.Stopped"/>), the thread resumes after <see cref="HistoryEngineOptions.RestartDelay"/> and the
/// open timelines get <c>TelemetryGapDetected{HistoryRestart}</c> covering the discarded drafts. Telemetry never waits.</item>
/// <item><b>End</b> (05 §7.5): after <see cref="IRaceEventChannel.Complete"/> the ring is drained first, then every final
/// gap is applied (<c>TryTakeFinalGap</c> until false). <see cref="Dispose"/> does the same final pass; applied events are
/// never dropped. If the pass does not finish within the budget, the published timeline is marked Incomplete.</item>
/// </list>
/// </summary>
public sealed class HistoryEngine : IHistoryView, IRaceCommandSink, IDisposable
{
    /// <summary>Command queue size (05 §6.3).</summary>
    public const int CommandQueueCapacity = 1024;

    /// <summary>Drafts per drained batch; the state is published after each batch.</summary>
    public const int BatchSize = 256;

    private const int MaxBatchesPerPump = 32;
    private const int MaxBatchesFinal = 4096;

    /// <summary>State published before any timeline exists.</summary>
    public static RaceHistoryState NoTimeline { get; } = RaceHistoryState.Empty(new TimelineInfo
    {
        TimelineId = Guid.Empty,
        RaceKey = default,
        Status = TimelineStatus.Unknown,
    });

    private readonly IRaceEventChannel _channel;
    private readonly HistoryEngineOptions _options;
    private readonly TimelineRouter _router;
    private readonly RaceEventDraft[] _buffer = new RaceEventDraft[BatchSize];
    private readonly ConcurrentQueue<RaceCommand> _commands = new();
    private readonly ConcurrentQueue<Action<TimelineRouter>> _controls = new();
    private readonly AutoResetEvent _wake = new(false);
    private readonly ManualResetEventSlim _stopEvent = new(false);
    private readonly WaitHandle[] _waitHandles;
    private readonly Action<string, Exception> _onFault;
    private readonly int _waitMs;
    private readonly object _publishGate = new();

    private RaceHistoryState _current = NoTimeline;
    private TimelineSet _timelines = TimelineSet.Empty;
    private HistoryEngineDiagnostics _diagnostics = HistoryEngineDiagnostics.Initial;
    private long _version;
    private int _commandCount;
    private int _stop;
    private int _disposed;
    private int _recordingRequested;
    private bool _abandoned; // guarded by _publishGate
    private Thread? _thread;

    // ---- history thread only
    private uint _expected;
    private double _lastSeenTime = double.NaN;
    private long _lastGeneration;
    private int _batchIndex = -1;
    private int _batchCount;
    private bool _stopped;
    private bool _inFinalPass;
    private bool _completionSeen;
    private bool _pendingGapApplied;
    private long _publishedChange = -1;
    private long _faults, _restarts, _discarded, _seqJumps, _seqRegressions, _batches, _commandsNotApplied, _finalGaps;
    private long _subscriberErrors; // Interlocked: raised on the history thread and, once, on the disposing thread

    /// <summary>Test hook (fault injection): called for every draft before it is checked and routed.</summary>
    internal Action<RaceEventDraft>? BeforeDraft { get; set; }

    public HistoryEngine(IRaceEventChannel channel, HistoryEngineOptions? options = null)
    {
        _channel = channel ?? throw new ArgumentNullException(nameof(channel));
        _options = options ?? new HistoryEngineOptions();
        _router = new TimelineRouter(_options.Sink, _options.NewTimelineId);
        _waitMs = Math.Clamp(_options.WaitMilliseconds, 1, HistoryEngineOptions.MaxWaitMilliseconds);
        _waitHandles = new[] { _channel.DataAvailable, _wake };
        _onFault = _options.OnFault ?? ((message, ex) => Log.Error("RaceControl", message, ex));
        _expected = _options.FirstExtractorSeq;
    }

    // ================================================================ IHistoryView

    /// <summary>The window's timeline (<see cref="TimelineRouter.Primary"/>), or <see cref="NoTimeline"/>. Volatile read.</summary>
    public RaceHistoryState Current => Volatile.Read(ref _current);

    public long Version => Volatile.Read(ref _version);

    /// <summary>Raised on the history thread after each publication. Subscribers only set a flag (05 §12).</summary>
    public event Action<long>? VersionChanged;

    /// <summary>Every timeline of every space (Live, IracingReplay, FilePlayback, Simulation, Demo). Volatile read.</summary>
    public ImmutableArray<RaceHistoryState> Timelines => Volatile.Read(ref _timelines).Items;

    /// <summary>Counters as of the last publication; <see cref="HistoryEngineDiagnostics.SubscriberErrors"/> is live.</summary>
    public HistoryEngineDiagnostics Diagnostics =>
        Volatile.Read(ref _diagnostics) with { SubscriberErrors = Interlocked.Read(ref _subscriberErrors) };

    /// <summary>Effective wait for data, ms (≤ 250, 05 §7.1).</summary>
    public int WaitMilliseconds => _waitMs;

    /// <summary>Last recording mode asked by <see cref="SetHistoryRecording"/>. HIST-03 keeps history in memory only; HIST-06 writes.</summary>
    public HistoryRecordingMode RecordingRequested => (HistoryRecordingMode)Volatile.Read(ref _recordingRequested);

    /// <summary>True while the thread is running.</summary>
    public bool IsRunning => _thread is { IsAlive: true };

    // ================================================================ IRaceCommandSink

    /// <summary>
    /// UI thread only. Validates the command and queues it (≤ <see cref="CommandQueueCapacity"/>). False — invalid command,
    /// full queue or engine disposed — means nothing will be applied (05 §12, 10 §5.3).
    /// </summary>
    public bool TryEnqueue(RaceCommand command)
    {
        if (command is null || Volatile.Read(ref _disposed) != 0) return false;
        try
        {
            command.Validate();
        }
        catch (ArgumentException)
        {
            return false;
        }
        if (Interlocked.Increment(ref _commandCount) > CommandQueueCapacity)
        {
            Interlocked.Decrement(ref _commandCount);
            return false;
        }
        _commands.Enqueue(command);
        _wake.Set();
        return true;
    }

    // ================================================================ control (any thread)

    /// <summary>
    /// Hands a timeline restored from the journal to the router (06 §14.4; HIST-06 folds the journal, no IO here). It continues
    /// when the same online race appears in Live; see <see cref="TimelineRouter.Restore"/>.
    /// </summary>
    public void RestoreTimeline(RaceHistoryState restored)
    {
        ArgumentNullException.ThrowIfNull(restored);
        _controls.Enqueue(r => r.Restore(restored));
        _wake.Set();
    }

    /// <summary>Closes a timeline at the user's request (06 §8.2 p.6).</summary>
    public void RequestCloseTimeline(Guid timelineId)
    {
        _controls.Enqueue(r => r.CloseTimeline(timelineId));
        _wake.Set();
    }

    /// <summary>Starts the history thread (BelowNormal, background, 05 §2). Idempotent.</summary>
    public void Start()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (_thread is not null) return;
        _thread = new Thread(ThreadMain)
        {
            IsBackground = true,
            Name = "ApexHUD-History",
            Priority = ThreadPriority.BelowNormal,
        };
        _thread.Start();
    }

    /// <summary>
    /// Stops the thread after a final pass: drain the channel, apply the channel's final (or pending) gap, apply queued
    /// commands, publish (05 §7.5). Waits at most <see cref="HistoryEngineOptions.DisposeBudget"/>; if the pass did not
    /// finish, the published timeline becomes Incomplete{FlushBudgetExceeded} with every event applied so far.
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        Volatile.Write(ref _stop, 1);
        _stopEvent.Set();
        _wake.Set();
        var t = _thread;
        if (t is null)
        {
            FinalPassInline();
        }
        else if (t != Thread.CurrentThread && !t.Join(_options.DisposeBudget))
        {
            MarkIncomplete(IncompleteReason.FlushBudgetExceeded);
            return; // the thread may still touch the handles: leave them to the finalizer
        }
        _wake.Dispose();
        _stopEvent.Dispose();
    }

    // ================================================================ synchronous processing (tests)

    /// <summary>
    /// Processes what is available on the caller's thread — only when the thread was never started (deterministic tests).
    /// Faults are handled as on the thread, without the restart delay. Returns true when something was done.
    /// </summary>
    internal bool ProcessAvailable()
    {
        if (_thread is not null) throw new InvalidOperationException("the history thread is running");
        try
        {
            return Pump(final: false);
        }
        catch (Exception ex)
        {
            HandleFault(ex);
            Resume();
            return true;
        }
    }

    // ================================================================ thread

    private void ThreadMain()
    {
        while (true)
        {
            try
            {
                Loop();
                return;
            }
            catch (Exception ex)
            {
                HandleFault(ex);
                if (_inFinalPass)
                {
                    MarkIncomplete(IncompleteReason.HistoryThreadFault);
                    return;
                }
                try
                {
                    _stopEvent.Wait(_options.RestartDelay);
                }
                catch (ObjectDisposedException)
                {
                    return;
                }
                Resume();
            }
        }
    }

    private void Loop()
    {
        while (true)
        {
            bool stopping = Volatile.Read(ref _stop) != 0;
            if (stopping)
            {
                _inFinalPass = true;
                Pump(final: true);
                return;
            }
            if (!Pump(final: false)) WaitHandle.WaitAny(_waitHandles, _waitMs);
        }
    }

    private void FinalPassInline()
    {
        try
        {
            _inFinalPass = true;
            Pump(final: true);
        }
        catch (Exception ex)
        {
            HandleFault(ex);
            MarkIncomplete(IncompleteReason.HistoryThreadFault);
        }
    }

    /// <summary>One round: control requests, channel batches, commands, completion, automatic "our team", publication.</summary>
    private bool Pump(bool final)
    {
        bool worked = false;
        while (_controls.TryDequeue(out var control))
        {
            control(_router);
            worked = true;
        }
        if (worked) Publish();

        int limit = final ? MaxBatchesFinal : MaxBatchesPerPump;
        for (int b = 0; b < limit; b++)
        {
            if (!DrainBatch()) break;
            worked = true;
        }

        while (_commands.TryDequeue(out var command))
        {
            Interlocked.Decrement(ref _commandCount);
            ApplyCommand(command);
            worked = true;
        }

        if (!_completionSeen && _channel.State.IsCompleted)
        {
            // 05 §7.5: everything written before Complete comes first, then the final gaps, oldest first, until false.
            _completionSeen = true;
            while (DrainBatch()) { }
            while (_channel.TryTakeFinalGap(out var gap)) ApplyFinalGap(in gap);
            worked = true;
        }
        else if (final && !_completionSeen && !_pendingGapApplied)
        {
            // Shutdown without Complete (writer already stopped): apply the gap the channel still holds (05 §7.5).
            _pendingGapApplied = true;
            var pending = _channel.State.PendingGap;
            if (!pending.IsEmpty) ApplyFinalGap(in pending);
        }

        _router.TryAutoAssignOwnEntry(_options.LiveSample?.Current);
        Publish();
        return worked;
    }

    private bool DrainBatch()
    {
        int n = _channel.Drain(_buffer);
        if (n <= 0) return false;
        _batchCount = n;
        for (int i = 0; i < n; i++)
        {
            _batchIndex = i;
            ref var d = ref _buffer[i];
            BeforeDraft?.Invoke(d);
            CheckContinuity(in d);
            _router.Route(in d);
        }
        _batchIndex = -1;
        Array.Clear(_buffer, 0, n); // release attachments
        _batches++;
        Publish();
        return true;
    }

    private void ApplyCommand(RaceCommand command)
    {
        if (command is SetHistoryRecording rec)
        {
            // Not a race event (Commands.cs). HIST-03 keeps history in memory only; HIST-06 starts the journal.
            Volatile.Write(ref _recordingRequested, (int)rec.Mode);
            return;
        }
        if (!_router.ApplyCommand(command)) _commandsNotApplied++;
    }

    private void ApplyFinalGap(in AccumulatedGap gap)
    {
        if (gap.IsEmpty) return;
        if (!_router.TryDescribeGeneration(gap.SourceGeneration, out var space, out int sessionNum))
        {
            space = HistorySpace.Live;
            sessionNum = 0;
        }
        var marker = gap.ToMarker(sessionNum, new RaceEventSource(gap.SourceGeneration, 0, 0, space, ReplayMode.NotReplay));
        marker.Header = marker.Header with { ExtractorSeq = gap.ToExtractorSeq };
        CheckContinuity(in marker);
        _router.Route(in marker);
        _finalGaps++;
    }

    // ================================================================ continuity (05 §7.1)

    private void CheckContinuity(in RaceEventDraft d)
    {
        _lastGeneration = d.Source.SourceGeneration;
        bool marker = IsChannelMarker(in d, out var gap);
        uint first = marker ? gap.FromExtractorSeq : d.Header.ExtractorSeq;
        uint last = marker ? gap.ToExtractorSeq : d.Header.ExtractorSeq;
        // A regression does not move the expectation back, or the next regular draft would look like a jump.
        if (first == _expected || Mismatch(first, in d)) _expected = unchecked(last + 1);
        if (double.IsFinite(d.Header.SessionTime)) _lastSeenTime = d.Header.SessionTime;
    }

    private static bool IsChannelMarker(in RaceEventDraft d, out TelemetryGapPayload gap)
    {
        gap = default;
        if (d.Kind != RaceEventKind.TelemetryGapDetected) return false;
        gap = d.PayloadAs<TelemetryGapPayload>();
        return gap.Reason == GapReason.ChannelOverflow && d.Header.ExtractorSeq == gap.ToExtractorSeq
            && gap.FromExtractorSeq <= gap.ToExtractorSeq;
    }

    /// <summary>Handles <paramref name="got"/> ≠ expected. Returns false for a regression (expectation unchanged).</summary>
    private bool Mismatch(uint got, in RaceEventDraft d)
    {
        uint ahead = unchecked(got - _expected);
        if (ahead >= 0x8000_0000u)
        {
            // Backwards: a writer bug or a repeat. Applied anyway; natural keys drop duplicates (05 §7.3).
            _seqRegressions++;
            return false;
        }
        // 05 §7.1: a jump without a marker is a gap — applied before the draft that revealed it.
        double to = d.Header.SessionTime;
        double from = double.IsFinite(_lastSeenTime) && (!double.IsFinite(to) || _lastSeenTime <= to) ? _lastSeenTime : to;
        var payload = new TelemetryGapPayload
        {
            Reason = GapReason.ExtractorSeqJump,
            FromSessionTime = from, ToSessionTime = to,
            FromExtractorSeq = _expected, ToExtractorSeq = unchecked(got - 1),
            Dropped = ahead, SourceGeneration = d.Source.SourceGeneration,
        };
        double t = double.IsFinite(from) ? from : 0;
        var jump = RaceEventDraft.Create(RaceEventKind.TelemetryGapDetected, t, d.Header.SessionNum, -1, -1, ValueOrigin.Computed,
            EventQuality.None, in payload, null, d.Source);
        _seqJumps++;
        _router.Route(in jump);
        return true;
    }

    // ================================================================ faults (05 §13)

    private void HandleFault(Exception ex)
    {
        _faults++;
        try
        {
            _onFault("History thread failed: history stopped, restarting with a gap", ex);
        }
        catch
        {
            // the log must never take the history thread down
        }

        // The rest of the failed batch is discarded; the HistoryRestart gap counts it (05 §7.4: never silent).
        ulong dropped = 0;
        uint fromSeq = 0, toSeq = 0;
        long gen = _lastGeneration;
        if (_batchIndex >= 0)
        {
            for (int i = _batchIndex; i < _batchCount; i++)
            {
                ref var d = ref _buffer[i];
                bool marker = IsChannelMarker(in d, out var g);
                uint first = marker ? g.FromExtractorSeq : d.Header.ExtractorSeq;
                if (i == _batchIndex)
                {
                    fromSeq = first;
                    gen = d.Source.SourceGeneration;
                }
                toSeq = d.Header.ExtractorSeq;
                dropped += marker ? g.Dropped : 1;
            }
            _expected = unchecked(toSeq + 1);
            _discarded += _batchCount - _batchIndex;
            Array.Clear(_buffer, 0, _batchCount);
            _batchIndex = -1;
        }
        try
        {
            _router.NoteHistoryRestart(gen, dropped, fromSeq, toSeq);
        }
        catch
        {
            // the router is consistent per event; the gap is best effort
        }
        _stopped = true;
        try
        {
            Publish(force: true);
        }
        catch
        {
            // publication of the stopped flag is best effort
        }
    }

    private void Resume()
    {
        _restarts++;
        _stopped = false;
        Publish(force: true);
    }

    // ================================================================ publication (05 §1 p.6)

    private void Publish(bool force = false)
    {
        long change = _router.ChangeCount;
        if (!force && change == _publishedChange) return;
        _publishedChange = change;

        var state = _router.Primary ?? NoTimeline;
        if (_stopped) state = state with { Runtime = state.Runtime with { Stopped = true } };
        var timelines = new TimelineSet(_router.Timelines);
        var diagnostics = new HistoryEngineDiagnostics
        {
            Faults = _faults, Restarts = _restarts, DiscardedOnFault = _discarded,
            ExtractorSeqJumps = _seqJumps, ExtractorSeqRegressions = _seqRegressions, Batches = _batches,
            CommandsNotApplied = _commandsNotApplied, SubscriberErrors = Interlocked.Read(ref _subscriberErrors),
            Router = _router.Counters, FinalGapsApplied = _finalGaps,
        };

        long version;
        lock (_publishGate)
        {
            if (_abandoned) return;
            Volatile.Write(ref _current, state);
            Volatile.Write(ref _timelines, timelines);
            Volatile.Write(ref _diagnostics, diagnostics);
            version = Interlocked.Increment(ref _version);
        }
        RaiseVersionChanged(version);
    }

    /// <summary>
    /// The final pass did not complete (budget exceeded or it failed): publish the last applied primary state as Incomplete
    /// (05 §7.5). Nothing applied is dropped; later publications of the abandoned thread are ignored.
    /// </summary>
    private void MarkIncomplete(IncompleteReason reason)
    {
        long version;
        lock (_publishGate)
        {
            if (_abandoned) return;
            var state = _router.LatestPrimaryVolatile ?? NoTimeline;
            if (state.Timeline.TimelineId != Guid.Empty)
                state = state with { Timeline = state.Timeline with { Status = TimelineStatus.Incomplete, IncompleteReason = reason } };
            Volatile.Write(ref _current, state);
            _abandoned = true;
            version = Interlocked.Increment(ref _version);
        }
        RaiseVersionChanged(version);
    }

    private void RaiseVersionChanged(long version)
    {
        var handler = VersionChanged;
        if (handler is null) return;
        foreach (var d in handler.GetInvocationList())
        {
            try
            {
                ((Action<long>)d)(version);
            }
            catch (Exception ex)
            {
                Interlocked.Increment(ref _subscriberErrors);
                Log.Warn("RaceControl", "VersionChanged subscriber failed (subscribers must only set a flag): " + ex.Message);
            }
        }
    }

    private sealed class TimelineSet
    {
        public static readonly TimelineSet Empty = new(ImmutableArray<RaceHistoryState>.Empty);

        public TimelineSet(ImmutableArray<RaceHistoryState> items) => Items = items;

        public ImmutableArray<RaceHistoryState> Items { get; }
    }
}
