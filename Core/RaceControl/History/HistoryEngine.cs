using System.Collections.Concurrent;
using System.Collections.Immutable;
using ApexHUD.Core.Diagnostics;
using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.RaceControl.History.Reducers;
using ApexHUD.Core.RaceControl.Storage;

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

    /// <summary>
    /// Journal of the live history (HIST-06). Null: memory only, as in HIST-03 — <see cref="SetHistoryRecording"/> is kept
    /// but nothing is written and the recording state stays Off.
    /// </summary>
    public HistoryJournalOptions? Journal { get; init; }

    /// <summary>ExtractorSeq of the first draft the channel will deliver (the channel numbers from 1, 05 §7.2).</summary>
    public uint FirstExtractorSeq { get; init; } = 1;

    /// <summary>
    /// Priority of the history thread. Production: BelowNormal (05 §2). Tests of thread behaviour may raise it so that a
    /// fully loaded machine cannot starve the thread for seconds while the test waits (the priority itself is tested).
    /// </summary>
    internal ThreadPriority Priority { get; init; } = ThreadPriority.BelowNormal;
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
    /// <summary>
    /// Final gaps of a generation that left no trace at all (no timeline, no waiting event, no draft seen): there is no
    /// space to put them in (05 §9.1), so they are counted here with their lost drafts instead.
    /// </summary>
    public long FinalGapsUnplaced { get; init; }
    /// <summary>Drafts lost inside <see cref="FinalGapsUnplaced"/> (u64 sum of their Dropped).</summary>
    public ulong FinalGapsUnplacedDropped { get; init; }
    /// <summary>Gaps applied at the end of the stream with an unknown end (history restart, replay watch; 05 §7.4).</summary>
    public long OpenGapsClosedAtEnd { get; init; }
    /// <summary>Commands accepted but still queued when the final pass was abandoned (Incomplete): not in the published state.</summary>
    public long CommandsLostAtShutdown { get; init; }
    /// <summary>Counters of the journal (HIST-06); all zero without <see cref="HistoryEngineOptions.Journal"/>.</summary>
    public JournalCounters Journal { get; init; }
}

/// <summary>
/// The history thread "ApexHUD-History" (05 §2, HIST-03): reads the event channel, checks <c>ExtractorSeq</c> continuity,
/// routes events into timelines (<see cref="TimelineRouter"/>, which assigns <c>Seq</c> and runs the reducers), applies
/// user commands, and publishes the immutable state. With <see cref="HistoryEngineOptions.Journal"/> it also writes the
/// journal of the Live timelines while recording is on (HIST-06, <see cref="HistoryJournal"/>): all its IO runs on this
/// thread, after each batch or command, never on the telemetry thread.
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
/// never dropped. If the pass does not finish within the budget, the published timelines are marked Incomplete
/// (<see cref="Current"/> and <see cref="Timelines"/> agree). A fault inside the completion repeats it after the restart;
/// a final gap already taken goes into the HistoryRestart gap. Once no next event can come, gaps that wait for one
/// (history restart, replay watch) are applied with an unknown end. A final gap is placed only in its own generation's
/// space; a generation that left no trace is counted in <see cref="HistoryEngineDiagnostics.FinalGapsUnplaced"/>.</item>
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
    private readonly HistoryJournal? _journal;
    private bool _processedSynchronously; // ProcessAvailable was used (tests): the caller's thread is the history thread
    private bool _journalIdle;            // disposed before Start: no journal IO on the disposing thread
    private readonly RaceEventDraft[] _buffer = new RaceEventDraft[BatchSize];
    private readonly ConcurrentQueue<RaceCommand> _commands = new();
    private readonly ConcurrentQueue<Action<TimelineRouter>> _controls = new();
    private readonly AutoResetEvent _wake = new(false);
    private readonly ManualResetEventSlim _stopEvent = new(false);
    private readonly WaitHandle[] _waitHandles;
    private readonly Action<string, Exception> _onFault;
    private readonly int _waitMs;
    private readonly object _publishGate = new();
    private readonly object _commandGate = new(); // TryEnqueue vs. the final pass closing the queue
    private bool _commandsClosed;                 // guarded by _commandGate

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
    private AccumulatedGap? _finalGapInFlight; // taken from the channel, not yet applied (a fault counts it, 05 §7.4)
    private long _lastSeenGeneration = long.MinValue;
    private HistorySpace _lastSeenSpace = HistorySpace.Unknown;
    private int _lastSeenSessionNum;
    private long _publishedChange = -1;
    private bool _dirty; // a counter moved without a router change: publish anyway
    private long _faults, _restarts, _discarded, _seqJumps, _seqRegressions, _batches, _commandsNotApplied, _finalGaps;
    private long _finalGapsUnplaced, _openGapsClosedAtEnd;
    private ulong _finalGapsUnplacedDropped;
    private long _subscriberErrors; // Interlocked: raised on the history thread and, once, on the disposing thread

    /// <summary>Test hook (fault injection): called for every draft before it is checked and routed.</summary>
    internal Action<RaceEventDraft>? BeforeDraft { get; set; }

    public HistoryEngine(IRaceEventChannel channel, HistoryEngineOptions? options = null)
    {
        _channel = channel ?? throw new ArgumentNullException(nameof(channel));
        _options = options ?? new HistoryEngineOptions();
        if (_options.Journal is { } journal)
        {
            _journal = new HistoryJournal(journal, _options.Sink);
            _recordingRequested = (int)journal.InitialMode;
        }
        _router = new TimelineRouter((IAppliedEventSink?)_journal ?? _options.Sink, _options.NewTimelineId);
        _journal?.Attach(_router);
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

    /// <summary>
    /// Last recording mode asked by <see cref="SetHistoryRecording"/> (initially <see cref="HistoryJournalOptions.InitialMode"/>).
    /// The journal writes only with <see cref="HistoryEngineOptions.Journal"/> and <see cref="HistoryRecordingMode.LiveRaces"/>.
    /// </summary>
    public HistoryRecordingMode RecordingRequested => (HistoryRecordingMode)Volatile.Read(ref _recordingRequested);

    /// <summary>The journal when it may do IO on this thread (history thread, or <see cref="ProcessAvailable"/> in tests).</summary>
    private HistoryJournal? ActiveJournal => _journalIdle ? null : _journal;

    /// <summary>True while the thread is running.</summary>
    public bool IsRunning => _thread is { IsAlive: true };

    // ================================================================ IRaceCommandSink

    /// <summary>
    /// UI thread only. Validates the command and queues it (≤ <see cref="CommandQueueCapacity"/>). False — invalid command,
    /// no timeline to apply a race command to, full queue, engine disposing or disposed — means nothing will be applied
    /// (05 §12, 10 §5.3). True means the history thread will apply it: the final pass closes the queue under the same lock
    /// before its last drain, so a command accepted while <see cref="Dispose"/> runs is still applied. Only an abandoned
    /// final pass (Incomplete) leaves accepted commands unapplied; they are counted in
    /// <see cref="HistoryEngineDiagnostics.CommandsLostAtShutdown"/>.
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
        // A race command becomes an event of the primary timeline; with none published there is nothing to apply it to.
        // Once a timeline exists the router always has a primary one, so "published" is enough.
        if (command is not SetHistoryRecording && Current.Timeline.TimelineId == Guid.Empty) return false;
        lock (_commandGate)
        {
            if (_commandsClosed || Volatile.Read(ref _disposed) != 0) return false;
            if (Volatile.Read(ref _commandCount) >= CommandQueueCapacity) return false;
            Interlocked.Increment(ref _commandCount);
            _commands.Enqueue(command);
        }
        try
        {
            _wake.Set();
        }
        catch (ObjectDisposedException)
        {
            // Dispose finished between the enqueue and here: its final pass already drained the command.
        }
        return true;
    }

    /// <summary>Final pass: no command is accepted after this; returns how many are still queued.</summary>
    private int CloseCommands()
    {
        lock (_commandGate)
        {
            _commandsClosed = true;
            return Volatile.Read(ref _commandCount);
        }
    }

    // ================================================================ control (any thread)

    /// <summary>
    /// Hands a timeline restored from the journal to the router (06 §14.4; HIST-06 folds the journal, no IO here). It continues
    /// when the same online race appears in Live; see <see cref="TimelineRouter.Restore"/>.
    /// <para><b>Precondition</b> (HIST-06, INT-08): call it before <see cref="Start"/>, or at least before the first Live
    /// <c>RaceSessionStarted</c> reaches the history thread. Requests queued before the channel is read are applied first
    /// (each round handles control requests before the channel). A restore that comes after a timeline already follows the
    /// same race is refused and counted in <see cref="RouterCounters.RestoresRefused"/>; the two are never merged.</para>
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
            Priority = _options.Priority,
        };
        _thread.Start();
    }

    /// <summary>
    /// Stops the thread after a final pass: drain the channel, apply the channel's final (or pending) gap, apply queued
    /// commands, publish (05 §7.5). Waits at most <see cref="HistoryEngineOptions.DisposeBudget"/>; if the pass did not
    /// finish, the published timeline becomes Incomplete{FlushBudgetExceeded} with every event applied so far; the journal
    /// marks its manifests Incomplete from the history thread when that thread gets there (no IO on the disposing thread).
    /// Disposed before <see cref="Start"/>: the final pass runs on the caller's thread in memory only — the journal is not
    /// touched (its IO belongs to the history thread), except after <see cref="ProcessAvailable"/> (tests).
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
            if (!_processedSynchronously) _journalIdle = true;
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
        _processedSynchronously = true;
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
                    CloseJournalAfterFault();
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
                FinishJournal();
                return;
            }
            if (!Pump(final: false)) WaitHandle.WaitAny(_waitHandles, Math.Min(_waitMs, ActiveJournal?.DueInMilliseconds() ?? int.MaxValue));
        }
    }

    private void FinalPassInline()
    {
        try
        {
            _inFinalPass = true;
            Pump(final: true);
            FinishJournal();
        }
        catch (Exception ex)
        {
            HandleFault(ex);
            MarkIncomplete(IncompleteReason.HistoryThreadFault);
            CloseJournalAfterFault();
        }
    }

    /// <summary>End of the final pass: the journal writes the rest and closes its writers (DL-029), then the last publication.</summary>
    private void FinishJournal()
    {
        if (ActiveJournal is null) return;
        ActiveJournal.Shutdown();
        Publish();
    }

    /// <summary>The final pass failed: the journal still closes what it can and marks its manifests Incomplete (history thread).</summary>
    private void CloseJournalAfterFault()
    {
        if (ActiveJournal is null) return;
        try
        {
            ActiveJournal.Shutdown();
        }
        catch (Exception ex)
        {
            try { _onFault("History journal failed while closing after a fault", ex); }
            catch { /* the log must never take the history thread down */ }
        }
    }

    /// <summary>One round: control requests, channel batches, commands, completion, automatic "our team", publication.</summary>
    private bool Pump(bool final)
    {
        bool worked = false;
        // Recording mode first (HIST-06): the startup recovery restores before the channel is read (06 §8.2, DL-031 (г)).
        ActiveJournal?.SetMode(RecordingRequested);
        while (_controls.TryDequeue(out var control))
        {
            control(_router);
            worked = true;
            _dirty = true; // a refused request changes only a counter
        }
        ActiveJournal?.Sync();
        if (worked) Publish();

        int limit = final ? MaxBatchesFinal : MaxBatchesPerPump;
        for (int b = 0; b < limit; b++)
        {
            if (!DrainBatch()) break;
            worked = true;
        }

        // Final pass: close the queue first (under the TryEnqueue lock), then drain — every accepted command is applied.
        if (final) CloseCommands();
        while (_commands.TryDequeue(out var command))
        {
            Interlocked.Decrement(ref _commandCount);
            ApplyCommand(command);
            ActiveJournal?.Sync(); // a mark is flushed at once (06 §7, §14.2)
            worked = true;
        }

        if (!_completionSeen && _channel.State.IsCompleted)
        {
            // 05 §7.5: everything written before Complete comes first, then the final gaps, oldest first, until false.
            // Marked seen only when all of it is done: a fault in here repeats the block after the restart (or in the final
            // pass), and a gap already taken from the channel is counted in the HistoryRestart gap (HandleFault).
            while (DrainBatch()) { }
            while (_channel.TryTakeFinalGap(out var gap)) ApplyFinalGap(in gap);
            _completionSeen = true;
            worked = true;
        }
        else if (final && !_completionSeen && !_pendingGapApplied)
        {
            // Shutdown without Complete (writer already stopped): apply the gap the channel still holds (05 §7.5).
            _pendingGapApplied = true;
            var pending = _channel.State.PendingGap;
            if (!pending.IsEmpty) ApplyFinalGap(in pending);
        }

        if (_completionSeen || final)
        {
            // No next event will come: gaps waiting for one are applied now with an unknown end (05 §7.4).
            int closed = _router.FlushOpenGapsAtEnd();
            if (closed > 0)
            {
                _openGapsClosedAtEnd += closed;
                worked = true;
            }
        }

        _router.TryAutoAssignOwnEntry(_options.LiveSample?.Current);
        if (ActiveJournal is not null)
        {
            ActiveJournal.Sync();
            ActiveJournal.Tick(); // batch timer (≤ 1 s, 06 §7) and retries (≤ once per 30 s, 06 §14.3)
        }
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
            ActiveJournal?.BeforeRoute(in d); // return to a saved race (06 §14.5): restore before its session start is routed
            _router.Route(in d);
        }
        _batchIndex = -1;
        Array.Clear(_buffer, 0, n); // release attachments
        _batches++;
        ActiveJournal?.Sync();
        _dirty = true; // counters moved even when every draft only waits for its race
        Publish();
        return true;
    }

    private void ApplyCommand(RaceCommand command)
    {
        if (command is SetHistoryRecording rec)
        {
            // Not a race event (Commands.cs): switches the journal (HIST-06); without one, history stays in memory only.
            Volatile.Write(ref _recordingRequested, (int)rec.Mode);
            ActiveJournal?.SetMode(rec.Mode);
            _dirty = true;
            return;
        }
        if (!_router.ApplyCommand(command))
        {
            _commandsNotApplied++;
            _dirty = true;
        }
    }

    /// <summary>
    /// Applies a gap handed over past the ring (05 §7.5) in the space of its own generation (05 §9.1): the space of a
    /// timeline or of a waiting event of that generation, else of the last draft seen from it. A generation that left no
    /// trace has no space: the gap is counted in <see cref="HistoryEngineDiagnostics.FinalGapsUnplaced"/>, never put into
    /// another space's queue.
    /// </summary>
    private void ApplyFinalGap(in AccumulatedGap gap)
    {
        if (gap.IsEmpty) return;
        _finalGapInFlight = gap;
        if (!_router.TryDescribeGeneration(gap.SourceGeneration, out var space, out int sessionNum))
        {
            if (gap.SourceGeneration != _lastSeenGeneration || _lastSeenSpace == HistorySpace.Unknown)
            {
                _finalGapsUnplaced++;
                _finalGapsUnplacedDropped = unchecked(_finalGapsUnplacedDropped + gap.Dropped);
                _dirty = true;
                _finalGapInFlight = null;
                return;
            }
            space = _lastSeenSpace;
            sessionNum = _lastSeenSessionNum;
        }
        var marker = gap.ToMarker(sessionNum, new RaceEventSource(gap.SourceGeneration, 0, 0, space, ReplayMode.NotReplay));
        marker.Header = marker.Header with { ExtractorSeq = gap.ToExtractorSeq };
        BeforeDraft?.Invoke(marker);
        CheckContinuity(in marker);
        _router.Route(in marker);
        _finalGapInFlight = null;
        _finalGaps++;
        _dirty = true;
    }

    // ================================================================ continuity (05 §7.1)

    private void CheckContinuity(in RaceEventDraft d)
    {
        _lastGeneration = d.Source.SourceGeneration;
        if (d.Source.SourceGeneration != _lastSeenGeneration || d.Source.Space != HistorySpace.Unknown)
        {
            _lastSeenGeneration = d.Source.SourceGeneration;
            _lastSeenSpace = d.Source.Space;
            _lastSeenSessionNum = d.Header.SessionNum;
        }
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
        bool finalGap = false;
        if (_batchIndex < 0 && _finalGapInFlight is { } fg)
        {
            // A gap taken from the channel past the ring (05 §7.5) but not applied: it is gone from the channel, so its
            // lost drafts go into the HistoryRestart gap instead of vanishing.
            finalGap = true;
            dropped = fg.Dropped;
            fromSeq = fg.FromExtractorSeq;
            toSeq = fg.ToExtractorSeq;
            gen = fg.SourceGeneration;
            if (unchecked(toSeq + 1 - _expected) < 0x8000_0000u) _expected = unchecked(toSeq + 1);
        }
        _finalGapInFlight = null;
        int marked = 0;
        try
        {
            marked = _router.NoteHistoryRestart(gen, dropped, fromSeq, toSeq);
        }
        catch
        {
            // the router is consistent per event; the gap is best effort
        }
        if (finalGap && marked == 0)
        {
            // No open timeline of that generation can carry it: counted with the unplaced final gaps, never silent.
            _finalGapsUnplaced++;
            _finalGapsUnplacedDropped = unchecked(_finalGapsUnplacedDropped + dropped);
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
        if (!force && !_dirty && change == _publishedChange) return;
        _publishedChange = change;
        _dirty = false;

        var state = _router.Primary ?? NoTimeline;
        if (_stopped) state = state with { Runtime = state.Runtime with { Stopped = true } };
        var timelines = new TimelineSet(_router.Timelines);
        var diagnostics = new HistoryEngineDiagnostics
        {
            Faults = _faults, Restarts = _restarts, DiscardedOnFault = _discarded,
            ExtractorSeqJumps = _seqJumps, ExtractorSeqRegressions = _seqRegressions, Batches = _batches,
            CommandsNotApplied = _commandsNotApplied, SubscriberErrors = Interlocked.Read(ref _subscriberErrors),
            Router = _router.Counters, FinalGapsApplied = _finalGaps,
            FinalGapsUnplaced = _finalGapsUnplaced, FinalGapsUnplacedDropped = _finalGapsUnplacedDropped,
            OpenGapsClosedAtEnd = _openGapsClosedAtEnd,
            Journal = _journal?.Counters ?? default,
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
    /// <remarks>
    /// Both published views agree afterwards (05 §7.5): <see cref="Current"/> is the newest applied state of the primary
    /// timeline marked Incomplete, and <see cref="Timelines"/> holds that same object in its place. Every other timeline that
    /// was still Active there is Incomplete with the same reason too (the final pass finished for none of them); closed and
    /// restored-but-not-continued ones are left as they are. Runs on the disposing thread (budget exceeded) or on the history
    /// thread (fault in the final pass); it reads only published or volatile state, never the router's mutable lists.
    /// </remarks>
    private void MarkIncomplete(IncompleteReason reason)
    {
        // The manifests follow on the history thread when it gets there (no IO on the disposing thread, 05 §2).
        _journal?.RequestAbandon(reason);
        int lostCommands = CloseCommands();
        long version;
        lock (_publishGate)
        {
            if (_abandoned) return;
            var latest = _router.LatestPrimaryVolatile;
            Guid primaryId = latest?.Timeline.TimelineId ?? Guid.Empty;
            var primary = latest is null || primaryId == Guid.Empty ? null : WithIncomplete(latest, reason);

            var items = Volatile.Read(ref _timelines).Items;
            var b = ImmutableArray.CreateBuilder<RaceHistoryState>(items.Length + 1);
            bool listed = false;
            foreach (var item in items)
            {
                if (primary is not null && item.Timeline.TimelineId == primaryId)
                {
                    b.Add(primary);
                    listed = true;
                }
                else
                {
                    b.Add(item.Timeline.Status == TimelineStatus.Active ? WithIncomplete(item, reason) : item);
                }
            }
            if (primary is not null && !listed) b.Add(primary);
            var diagnostics = Volatile.Read(ref _diagnostics) with { CommandsLostAtShutdown = lostCommands };

            Volatile.Write(ref _current, primary ?? NoTimeline);
            Volatile.Write(ref _timelines, new TimelineSet(b.ToImmutable()));
            Volatile.Write(ref _diagnostics, diagnostics);
            _abandoned = true;
            version = Interlocked.Increment(ref _version);
        }
        RaiseVersionChanged(version);
    }

    private static RaceHistoryState WithIncomplete(RaceHistoryState s, IncompleteReason reason) =>
        s with { Timeline = s.Timeline with { Status = TimelineStatus.Incomplete, IncompleteReason = reason } };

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

/// <summary>
/// Settings of the journal of the live history (HIST-06; 06 §2, §7, §8.2, §14). Given in
/// <see cref="HistoryEngineOptions.Journal"/>; without them the engine keeps history in memory only (HIST-03).
/// </summary>
public sealed record HistoryJournalOptions
{
    /// <summary>Folder of the live timelines (06 §2). Tests pass a temporary folder, never %AppData%.</summary>
    public string LiveRoot { get; init; } = RaceDirectory.DefaultLiveRoot;

    /// <summary>Recording mode at start (04 §10: off by default); later <see cref="SetHistoryRecording"/>.</summary>
    public HistoryRecordingMode InitialMode { get; init; } = HistoryRecordingMode.Off;

    /// <summary>Clock of the batching timer, of the retry and of the manifest times.</summary>
    public TimeProvider Time { get; init; } = TimeProvider.System;

    /// <summary>A failed journal is tried again at most once per this interval (06 §14.3: 30 s).</summary>
    public TimeSpan RetryInterval { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Events of one timeline kept in memory while they are not on disk (recording off, failed disk). Past it the timeline
    /// is no longer written in this process: it stays in memory (<see cref="MemoryOnlyReason.IoError"/>).
    /// </summary>
    public int MaxUnwrittenEvents { get; init; } = 1 << 18;

    /// <summary>Limits of the writer (06 §3, §7); its <see cref="JournalWriterOptions.Time"/> is replaced by <see cref="Time"/>.</summary>
    public JournalWriterOptions? Writer { get; init; }

    /// <summary>Test seam: manifest and repair operations (full disk, denied access).</summary>
    internal IStorageIo? Io { get; init; }
}

/// <summary>Counters of the journal (diagnostics, HIST-06).</summary>
/// <param name="LinesCreated">Timeline folders created.</param>
/// <param name="LinesRestored">Saved timelines handed to the router (startup recovery and return to a saved race).</param>
/// <param name="WriteFailures">Failed writes (each turns the timeline memory-only until a retry succeeds).</param>
/// <param name="Retries">Attempts to write again after a failure (≤ one per 30 s and timeline).</param>
/// <param name="ManifestWriteFailures">Manifest changes the disk refused (the next start decides from the segments).</param>
/// <param name="CatalogLookups">Look-ups of saved timelines for a race start without a match in memory (06 §14.5).</param>
public readonly record struct JournalCounters(
    long LinesCreated,
    long LinesRestored,
    long WriteFailures,
    long Retries,
    long ManifestWriteFailures,
    long CatalogLookups);

/// <summary>
/// The journal of the live history (HIST-06): writes what the <see cref="TimelineRouter"/> applies to Live timelines into
/// their journals (06 §2, §7), restores and continues saved timelines (06 §8.2, §14.4, §14.5) and keeps the manifests
/// (DL-029). History thread only (05 §2): every call except <see cref="RequestAbandon"/> (no IO) comes from it; nothing here
/// runs on the telemetry thread, and telemetry never waits for it (the channel decouples them, 05 §7.1).
/// <list type="bullet">
/// <item><b>What is written</b> (D-13): only Live timelines and only while recording is on. Events of a Live timeline are
/// kept in memory until they are durable, so recording switched on during a race writes that race from <c>Seq</c> 1, and a
/// failed disk can be retried without a hole.</item>
/// <item><b>Durability</b> (06 §7, §14.2): user input is flushed at once, automatic events in batches of ≤ 256 or ≤ 1 s
/// (<see cref="JournalWriter"/>). A mark becomes Durable only when the writer confirms its <c>Seq</c>.</item>
/// <item><b>Disk errors</b> (06 §14.3): the timeline continues in memory (MemoryOnly with the reason, marks Failed), the
/// manifest becomes Incomplete{JournalWriteFailed}, a warning is logged; a new segment is tried at most once per
/// <see cref="HistoryJournalOptions.RetryInterval"/>.</item>
/// <item><b>Manifests</b> (06 §8.2 p.6, DL-029): closed when another race begins in Live or by the user — Closed only after a
/// final flush without failed ranges, else Incomplete with the reason. A source change is not a closing rule: the manifest
/// stays Active until another race (the same race may continue it). Exit is not a closing rule either: after a complete
/// final pass the manifest stays Active and the next start recovers the timeline (06 §8.2 p.4); an exit that did not
/// finish (budget, fault) or did not write everything marks it Incomplete with the reason (05 §7.5).</item>
/// <item><b>Restore</b>: when recording is switched on (or at start), <see cref="Recovery.RecoverActive"/> folds the newest
/// open timeline and hands it to the router; at a race start without a reliable match in memory, the newest saved timeline of
/// the same online race is read, folded and handed over when it matches reliably (06 §14.5, DL-027, DL-028). The router
/// writes the first gap (ProcessRestart / SourceChanged, DL-031 (в)); this class only journals it. A continued saved timeline
/// gets its manifest back to Active (<see cref="Recovery.Reopen"/>) and a new segment.</item>
/// </list>
/// </summary>
internal sealed class HistoryJournal : IAppliedEventSink
{
    private readonly HistoryJournalOptions _o;
    private readonly IAppliedEventSink? _next;
    private readonly JournalWriterOptions _writerOptions;
    private readonly RecoveryOptions _recoveryOptions;
    private readonly IStorageIo _io;
    private readonly Dictionary<Guid, Line> _lines = new();
    private readonly List<Line> _order = new();
    private readonly List<Change> _changes = new();
    private readonly HashSet<Line> _touched = new();
    private TimelineRouter? _router;
    private bool _enabled;
    private bool _startupRecoveryDone;
    private int _abandonReason; // IncompleteReason; any thread (Interlocked)
    private bool _abandonApplied;
    private long _linesCreated, _linesRestored, _writeFailures, _retries, _manifestFailures, _lookups;

    public HistoryJournal(HistoryJournalOptions options, IAppliedEventSink? next)
    {
        _o = options ?? throw new ArgumentNullException(nameof(options));
        ArgumentException.ThrowIfNullOrEmpty(_o.LiveRoot);
        ArgumentNullException.ThrowIfNull(_o.Time);
        if (_o.RetryInterval < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(options), "RetryInterval");
        if (_o.MaxUnwrittenEvents < 1) throw new ArgumentOutOfRangeException(nameof(options), "MaxUnwrittenEvents");
        _next = next;
        _writerOptions = (_o.Writer ?? new JournalWriterOptions()) with { Time = _o.Time };
        _writerOptions.Validate();
        _io = _o.Io ?? FileStorageIo.Instance;
        _recoveryOptions = new RecoveryOptions { Io = _o.Io, MaxLineBytes = _writerOptions.MaxLineBytes };
    }

    public JournalCounters Counters => new(_linesCreated, _linesRestored, _writeFailures, _retries, _manifestFailures, _lookups);

    /// <summary>Recording is on (the mode applied on the history thread).</summary>
    public bool Enabled => _enabled;

    public void Attach(TimelineRouter router)
    {
        _router = router ?? throw new ArgumentNullException(nameof(router));
        router.NewTimelineRuntime = NewRuntime;
    }

    private TimelineRouter Router => _router ?? throw new InvalidOperationException("journal not attached");

    private HistoryRuntimeStatus NewRuntime(HistorySpace space) => !_enabled
        ? HistoryRuntimeStatus.Initial
        : space == HistorySpace.Live
            ? HistoryRuntimeStatus.Initial with { Recording = RecordingState.Recording }
            : HistoryRuntimeStatus.Initial with { Recording = RecordingState.MemoryOnly, MemoryOnlyReason = MemoryOnlyReason.NotLiveSpace };

    // ================================================================ sink (inside router calls: record only, no IO)

    public void OnApplied(RaceHistoryState state, in RaceEvent e)
    {
        _next?.OnApplied(state, in e);
        if (state.Timeline.Space != HistorySpace.Live) return;
        var line = LineOf(state.Timeline);
        line.LastApplied = e.Seq;
        if (e.Kind == RaceEventKind.RaceSessionStarted && line.Track is null)
        {
            line.Track = state.Session?.Names?.TrackName ?? "";
            line.SessionLength = state.Session?.Start.TimeTotalSeconds ?? double.NaN;
        }
        if (line.Unrecordable) return;
        if (line.Unwritten.Count >= _o.MaxUnwrittenEvents)
        {
            // Not silent: the timeline is no longer written in this process (its events stay in the state, 06 §14.3).
            line.Unrecordable = true;
            line.Unwritten.Clear();
            line.Failure = MemoryOnlyReason.IoError;
            line.Permanent = true;
            line.RuntimeDirty = true;
            if (line.Written && line.Incomplete == IncompleteReason.None) line.Incomplete = IncompleteReason.JournalWriteFailed;
            Log.Warn("RaceControl", "History journal: too many events not on disk; the race continues in memory only");
            return;
        }
        line.Unwritten.Add(e);
        _touched.Add(line);
    }

    public void OnTimelineChanged(RaceHistoryState state, TimelineChange change)
    {
        _next?.OnTimelineChanged(state, change);
        if (state.Timeline.Space != HistorySpace.Live) return;
        var line = LineOf(state.Timeline);
        if (change == TimelineChange.Restored && !line.FromJournal)
        {
            // Restored by someone else (HistoryEngine.RestoreTimeline): its journal is not known here, so it is not written.
            line.Unrecordable = true;
            line.Failure = MemoryOnlyReason.IoError;
            line.Permanent = true;
            line.RuntimeDirty = true;
        }
        _changes.Add(new Change(line, change, TimelineCloseCause.Unknown, state.LastSeq));
    }

    public void OnTimelineClosed(RaceHistoryState state, TimelineCloseCause cause)
    {
        _next?.OnTimelineClosed(state, cause);
        if (state.Timeline.Space != HistorySpace.Live) return;
        for (int i = _changes.Count - 1; i >= 0; i--)
        {
            if (_changes[i].Line.Id != state.Timeline.TimelineId || _changes[i].Kind != TimelineChange.Closed) continue;
            _changes[i] = _changes[i] with { Cause = cause };
            break;
        }
    }

    private Line LineOf(TimelineInfo tl)
    {
        if (_lines.TryGetValue(tl.TimelineId, out var line)) return line;
        line = new Line(tl.TimelineId, tl.RaceKey);
        _lines.Add(line.Id, line);
        _order.Add(line);
        return line;
    }

    // ================================================================ mode (history thread)

    /// <summary>Applies the recording mode (idempotent). On: startup recovery once, then writing; off: flush and close.</summary>
    public void SetMode(HistoryRecordingMode mode)
    {
        bool on = mode == HistoryRecordingMode.LiveRaces;
        if (on == _enabled) return;
        if (on)
        {
            _enabled = true;
            if (!_startupRecoveryDone)
            {
                _startupRecoveryDone = true;
                Guard(null, RecoverAtStart);
            }
            foreach (var line in _order)
            {
                line.RuntimeDirty = true;
                if (line.Unwritten.Count > 0) _touched.Add(line);
            }
        }
        else
        {
            foreach (var line in _order)
            {
                Guard(line, () =>
                {
                    WriteNew(line);
                    CloseWriter(line);
                });
                line.RuntimeDirty = true;
            }
            _enabled = false;
        }
        Router.UpdateRuntimeAll(st => st.Timeline.Space == HistorySpace.Live && _lines.TryGetValue(st.Timeline.TimelineId, out var l)
            ? RuntimeOf(l, st.Runtime)
            : NonLiveRuntime(st.Runtime));
        foreach (var line in _order) line.RuntimeDirty = false;
    }

    private HistoryRuntimeStatus NonLiveRuntime(HistoryRuntimeStatus rt) => _enabled
        ? rt with { Recording = RecordingState.MemoryOnly, MemoryOnlyReason = MemoryOnlyReason.NotLiveSpace }
        : rt with { Recording = RecordingState.Off, MemoryOnlyReason = MemoryOnlyReason.None };

    private HistoryRuntimeStatus RuntimeOf(Line line, HistoryRuntimeStatus rt)
    {
        var next = !_enabled
            ? rt with { Recording = RecordingState.Off, MemoryOnlyReason = MemoryOnlyReason.None }
            : line.Failure != MemoryOnlyReason.None
                ? rt with { Recording = RecordingState.MemoryOnly, MemoryOnlyReason = line.Failure }
                : rt with { Recording = RecordingState.Recording, MemoryOnlyReason = MemoryOnlyReason.None };
        next = next with { DurableSeq = line.DurableSeq };
        if (line.Marks.Count > 0)
        {
            next = next with { ObservationDurability = next.ObservationDurability.SetItems(line.Marks) };
            line.Marks.Clear();
        }
        return next;
    }

    // ================================================================ restore (06 §8.2, §14.4, §14.5)

    private void RecoverAtStart()
    {
        var r = Recovery.RecoverActive(_o.LiveRoot, UtcNow(), _recoveryOptions);
        if (r.Outcome == RecoveryOutcome.Failed)
            Log.Warn("RaceControl", "History journal: saved timelines could not be checked (" + r.MemoryOnlyReason + ")");
        if (r.Outcome != RecoveryOutcome.Recovered || r.Line is null || r.LineDirectory is null) return;
        // The fold takes every event of the journal as read back after the repair (06 §8.2 p.4), as LookUp does: the
        // reducers drop true duplicates themselves, with the entry resolved from the slot (05 §7.3). Recovery's event list
        // is deduplicated by natural keys computed before the slot is resolved (EntryId −1 of extractor events), which
        // drops laps, pit transitions and driver changes of different cars (HIST-06-f4, F1). Its list is used only when
        // the journal cannot be read back the same.
        var read = JournalReader.ReadLine(r.LineDirectory, r.Line.TimelineId);
        var state = !read.ViewOnly && read.StopReason != JournalStopReason.ReadError && read.LastSeq == r.NextSeq - 1
            ? Fold(r.Line.TimelineId, r.Line.RaceKey, read.Events, read.LastSeq, LastSessionTimeOf(read))
            : Fold(r.Line.TimelineId, r.Line.RaceKey, r.Events, r.NextSeq - 1, r.LastSessionTime);
        Restore(state, r.LineDirectory, r.CanContinueWriting ? MemoryOnlyReason.None : r.MemoryOnlyReason);
    }

    /// <summary>The last session time in the journal (06 §8.2 p.5): of every event read, skipped unknown ones included.</summary>
    internal static double LastSessionTimeOf(JournalReadResult read)
    {
        double last = double.NaN;
        foreach (var e in read.Events) last = LaterTime(last, e.Header.SessionTime);
        foreach (var s in read.Skipped) last = LaterTime(last, s.SessionTime);
        return last;
    }

    private static double LaterTime(double a, double b) =>
        !double.IsFinite(b) ? a : double.IsNaN(a) || b > a ? b : a;

    /// <summary>
    /// Before the router sees a Live online <c>RaceSessionStarted</c> that matches nothing in memory: the newest saved
    /// timeline of the same race (RaceKey of its manifest; key, track, session type and time from its journal, DL-028) is
    /// folded and handed over when it matches reliably (06 §14.5). Otherwise nothing changes: a new timeline.
    /// </summary>
    public void BeforeRoute(in RaceEventDraft d)
    {
        if (!_enabled || d.Kind != RaceEventKind.RaceSessionStarted) return;
        if (d.Source.Space != HistorySpace.Live || d.Source.Replay != ReplayMode.NotReplay) return;
        var p = d.PayloadAs<SessionStartedPayload>();
        if (p.SubSessionId <= 0 || Router.HasReliableMatch(in d)) return;
        var key = RaceKey.LiveOnline(p.SubSessionId, d.Header.SessionNum);
        var draft = d;
        Guard(null, () => LookUp(key, in draft));
    }

    private void LookUp(RaceKey key, in RaceEventDraft d)
    {
        _lookups++;
        var catalog = RaceDirectory.ListSaved(_o.LiveRoot);
        for (int i = catalog.Lines.Count - 1; i >= 0; i--)
        {
            var saved = catalog.Lines[i];
            if (saved.RaceKey != key || Router.Knows(saved.TimelineId)) continue;
            if (saved.Status == TimelineStatus.Aborted) return; // the user's refusal (06 §14.5): a new timeline
            var read = JournalReader.ReadLine(saved.Directory, saved.TimelineId);
            if (read.ViewOnly || read.Events.Count == 0 || read.StopReason == JournalStopReason.ReadError) return;
            var state = Fold(saved.TimelineId, saved.RaceKey, read.Events, read.LastSeq, LastSessionTimeOf(read));
            if (Router.Matches(state, in d)) Restore(state, saved.Directory, MemoryOnlyReason.None);
            return; // only the newest saved timeline of the race is a candidate
        }
    }

    /// <summary>
    /// Folds journal events into a restored state (06 §8.2 p.4). The race key comes from the journal (DL-028): SubSessionId
    /// and TrackId of <c>RaceSessionStarted</c>, SessionNum of its header; no roster hash (0, as the router). Marks in the
    /// journal are Durable. <c>LastSessionTime</c> is the last session time in the journal (<paramref name="journalLastSessionTime"/>,
    /// skipped unknown events and events the reducers found duplicate included) when that is later than the fold's: the
    /// continuation gap starts there and a reliable match compares with it (06 §8.2 p.5, §14.5; HIST-06-f4, F1).
    /// </summary>
    internal static RaceHistoryState Fold(Guid timelineId, RaceKey manifestKey, IReadOnlyList<RaceEvent> events, long lastSeq,
        double journalLastSessionTime = double.NaN)
    {
        var key = manifestKey;
        double coverage = double.NaN;
        bool keyFound = false;
        foreach (var e in events)
        {
            double t = e.Header.SessionTime;
            if (double.IsFinite(t) && (double.IsNaN(coverage) || t < coverage)) coverage = t;
            if (keyFound || e.Kind != RaceEventKind.RaceSessionStarted) continue;
            var p = e.PayloadAs<SessionStartedPayload>();
            key = p.SubSessionId > 0
                ? RaceKey.LiveOnline(p.SubSessionId, e.Header.SessionNum)
                : RaceKey.LiveOffline(e.Header.SessionNum, p.TrackId, 0, e.Header.SessionTime);
            keyFound = true;
        }
        var info = new TimelineInfo
        {
            TimelineId = timelineId,
            RaceKey = key,
            Status = TimelineStatus.Recovered,
            ContinuityNotGuaranteed = key.SubSessionId == 0,
            CoverageStartSessionTime = coverage,
        };
        var state = RaceReducer.ApplyAll(RaceHistoryState.Empty(info), events);
        if (state.LastSeq < lastSeq) state = state with { LastSeq = lastSeq };
        double last = LaterTime(state.LastSessionTime, journalLastSessionTime);
        if (!last.Equals(state.LastSessionTime)) state = state with { LastSessionTime = last };
        var durability = state.Runtime.ObservationDurability;
        foreach (var id in state.Observations.Keys) durability = durability.SetItem(id, DurabilityState.Durable);
        return state with
        {
            Runtime = state.Runtime with { DurableSeq = state.LastSeq, ObservationDurability = durability },
        };
    }

    private void Restore(RaceHistoryState state, string directory, MemoryOnlyReason failure)
    {
        var tl = state.Timeline;
        if (_lines.ContainsKey(tl.TimelineId)) return;
        var line = new Line(tl.TimelineId, tl.RaceKey)
        {
            Dir = directory,
            FromJournal = true,
            DurableSeq = state.LastSeq,
            LastApplied = state.LastSeq,
            NeedsReopen = true,
            Failure = failure,
            Permanent = failure is MemoryOnlyReason.SizeLimit or MemoryOnlyReason.UnsupportedJournalVersion,
            Track = state.Session?.Names?.TrackName ?? "",
            SessionLength = state.Session?.Start.TimeTotalSeconds ?? double.NaN,
        };
        _lines.Add(line.Id, line);
        _order.Add(line);
        var restored = state with { Runtime = RuntimeOf(line, state.Runtime) };
        if (Router.Restore(restored))
        {
            _linesRestored++;
            return;
        }
        // Refused (a timeline of the same race is already followed): never merged; the saved one stays as it is on disk.
        _lines.Remove(line.Id);
        _order.Remove(line);
    }

    // ================================================================ writing (history thread)

    /// <summary>After router work: timeline changes in order, then the new events of the open Live timelines.</summary>
    public void Sync()
    {
        if (_changes.Count > 0)
        {
            var changes = _changes.ToArray();
            _changes.Clear();
            foreach (var c in changes) Guard(c.Line, () => Process(c));
        }
        if (_touched.Count > 0)
        {
            var touched = new List<Line>(_touched);
            _touched.Clear();
            if (_enabled)
                foreach (var line in touched)
                    Guard(line, () => WriteNew(line));
        }
        PushRuntime();
    }

    /// <summary>
    /// Writes what a timeline received since the last call. A closed timeline gets events only from an older generation
    /// (a late gap marker, 05 §7.5): written when its journal exists, then its writer is closed again unless the close was a
    /// source change. A timeline closed while recording was off and never written is not written later.
    /// </summary>
    private void WriteNew(Line line)
    {
        if (line.Closed && line.Dir is null) return;
        WriteUpTo(line, long.MaxValue);
        if (line.Closed && !line.LeftOpen) CloseWriter(line);
    }

    /// <summary>Every wake-up of the history thread (≤ 250 ms): batch timer of the writers and due retries.</summary>
    public void Tick()
    {
        if (!_enabled) return;
        long now = _o.Time.GetTimestamp();
        foreach (var line in _order)
        {
            if (line.Writer is { } w)
            {
                Guard(line, () => Handle(line, w.Tick()));
            }
            else if (line.Failure != MemoryOnlyReason.None && !line.Permanent && !line.Closed && line.Unwritten.Count > 0
                && now >= line.RetryAt)
            {
                Guard(line, () => WriteUpTo(line, long.MaxValue));
            }
        }
        PushRuntime();
    }

    /// <summary>Milliseconds until a batch or a retry is due (the history thread waits no longer); int.MaxValue when none.</summary>
    public int DueInMilliseconds()
    {
        if (!_enabled) return int.MaxValue;
        long now = _o.Time.GetTimestamp();
        double best = double.PositiveInfinity;
        foreach (var line in _order)
        {
            double due = double.PositiveInfinity;
            if (line.Writer is { PendingCount: > 0 })
                due = (_writerOptions.AutoFlushInterval - _o.Time.GetElapsedTime(line.PendingSince, now)).TotalMilliseconds;
            else if (line.Failure != MemoryOnlyReason.None && !line.Permanent && !line.Closed && line.Unwritten.Count > 0)
                due = _o.Time.GetElapsedTime(now, Math.Max(now, line.RetryAt)).TotalMilliseconds;
            if (due < best) best = due;
        }
        if (double.IsPositiveInfinity(best)) return int.MaxValue;
        return (int)Math.Clamp(Math.Ceiling(best), 1, int.MaxValue);
    }

    private void Process(Change c)
    {
        var line = c.Line;
        switch (c.Kind)
        {
            case TimelineChange.Opened:
                line.Closed = false;
                CloseLeftOpen(line);
                break;
            case TimelineChange.Adopted:
            case TimelineChange.Resumed:
                line.Closed = false;
                if (line.Writer is null && line.Dir is not null) line.NeedsReopen = true; // manifest back to Active (06 §14.5)
                CloseLeftOpen(line);
                break;
            case TimelineChange.Closed:
                if (_enabled && !line.Closed) WriteUpTo(line, c.Seq);
                line.Closed = true;
                if (line.Writer is { } w) Handle(line, w.Flush());
                switch (c.Cause)
                {
                    case TimelineCloseCause.SourceChanged:
                        // Not a closing rule of 06 §8.2 p.6: the same race may continue it (DL-031 (а)); closed on disk
                        // when another race begins in Live.
                        line.LeftOpen = true;
                        break;
                    case TimelineCloseCause.User:
                        CloseOnDisk(line, LineCloseReason.User);
                        break;
                    default:
                        CloseOnDisk(line, LineCloseReason.NewRace);
                        break;
                }
                break;
        }
    }

    private void CloseLeftOpen(Line except)
    {
        foreach (var other in _order)
            if (other != except && other.LeftOpen) Guard(other, () => CloseOnDisk(other, LineCloseReason.NewRace));
    }

    private void CloseOnDisk(Line line, LineCloseReason reason)
    {
        line.LeftOpen = false;
        CloseWriter(line);
        if (!_enabled || line.Dir is null || line.DiskClosed) return;
        var incomplete = line.Incomplete;
        if (incomplete == IncompleteReason.None && line.Unwritten.Count > 0 && line.Written) incomplete = IncompleteReason.JournalWriteFailed;
        var r = RaceDirectory.CloseLine(line.Dir, reason, UtcNow(), incomplete, _io);
        if (!r.Ok) _manifestFailures++; // stays open on disk: the next start decides from the segments (DL-030)
        line.DiskClosed = true;
    }

    private void CloseWriter(Line line)
    {
        if (line.Writer is not { } w) return;
        line.Writer = null;
        Handle(line, w.Close());
    }

    /// <summary>Hands the events up to <paramref name="upTo"/> to the writer (creating or continuing the journal first).</summary>
    private void WriteUpTo(Line line, long upTo)
    {
        if (!_enabled || line.Unrecordable) return;
        if (line.Unwritten.Count == 0 || line.Unwritten[0].Seq > upTo) return;
        if (line.Writer is null && !Open(line)) return;
        var w = line.Writer!;
        var batch = new List<RaceEvent>();
        foreach (var e in line.Unwritten)
        {
            if (e.Seq > upTo) break;
            if (e.Seq >= w.NextSeq) batch.Add(e);
        }
        foreach (var e in batch)
        {
            if (line.Writer != w) break; // failed: the rest waits for the retry
            int before = w.PendingCount;
            var r = w.Append(in e);
            if (before == 0 && w.PendingCount > 0) line.PendingSince = _o.Time.GetTimestamp();
            Handle(line, r);
        }
    }

    /// <summary>
    /// Opens the writer of a timeline: a new folder and journal (first event <c>Seq</c> 1), or a new segment of its journal
    /// after the last valid <c>Seq</c> read from the disk (06 §8.2 p.5) — after <see cref="Recovery.Reopen"/> when a saved or
    /// closed timeline continues. False when the disk refuses (memory only, retry later) or the timeline cannot be written.
    /// </summary>
    private bool Open(Line line)
    {
        if (line.Unrecordable) return false;
        if (line.Failure != MemoryOnlyReason.None)
        {
            if (line.Permanent || _o.Time.GetTimestamp() < line.RetryAt) return false;
            _retries++;
        }
        try
        {
            if (line.Dir is null)
            {
                if (line.Unwritten.Count == 0 || line.Unwritten[0].Seq != 1)
                {
                    Fail(line, MemoryOnlyReason.IoError, IncompleteReason.JournalWriteFailed, permanent: true, "events before the journal are not in memory");
                    return false;
                }
                var created = RaceDirectory.CreateLine(_o.LiveRoot, line.Id, line.Key, line.Track, UtcNow(), null, line.SessionLength, _io);
                if (!created.Ok)
                {
                    Fail(line, created.MemoryOnlyReason, IncompleteReason.JournalWriteFailed, permanent: false, "timeline folder not created");
                    return false;
                }
                line.Dir = created.Directory;
                _linesCreated++;
                line.Written = true; // the manifest is ours from here on
                line.Writer = JournalWriter.CreateNew(line.Dir!, line.Id, _writerOptions);
            }
            else
            {
                long next;
                if (line.NeedsReopen)
                {
                    var r = Recovery.Reopen(line.Dir, _recoveryOptions);
                    if (!r.CanContinueWriting)
                    {
                        var reason = r.Outcome == RecoveryOutcome.ViewOnly ? MemoryOnlyReason.UnsupportedJournalVersion
                            : r.MemoryOnlyReason != MemoryOnlyReason.None ? r.MemoryOnlyReason : MemoryOnlyReason.IoError;
                        bool permanent = r.Outcome is RecoveryOutcome.Refused or RecoveryOutcome.ViewOnly
                            || reason is MemoryOnlyReason.SizeLimit or MemoryOnlyReason.UnsupportedJournalVersion;
                        Fail(line, reason, IncompleteReason.JournalWriteFailed, permanent, "saved timeline not reopened");
                        return false;
                    }
                    line.NeedsReopen = false;
                    line.DiskClosed = false;
                    line.Written = true;
                    next = r.NextSeq;
                }
                else
                {
                    var read = JournalReader.ReadLine(line.Dir, line.Id);
                    if (read.ViewOnly)
                    {
                        Fail(line, MemoryOnlyReason.UnsupportedJournalVersion, IncompleteReason.JournalWriteFailed, permanent: true, "journal view-only");
                        return false;
                    }
                    if (read.StopReason == JournalStopReason.ReadError)
                    {
                        Fail(line, MemoryOnlyReason.IoError, IncompleteReason.JournalWriteFailed, permanent: false, "journal not readable");
                        return false;
                    }
                    next = read.LastSeq + 1;
                }
                // What the journal already holds is on disk (whole valid batches as read back); the rest continues after it.
                Durable(line, next - 1);
                bool hole = line.Unwritten.Count > 0 ? line.Unwritten[0].Seq != next : next - 1 != line.LastApplied;
                if (hole)
                {
                    Fail(line, MemoryOnlyReason.IoError, IncompleteReason.JournalWriteFailed, permanent: true, "journal and memory disagree on Seq");
                    return false;
                }
                var w = JournalWriter.ContinueInNewSegment(line.Dir, line.Id, next, _writerOptions);
                if (w.State != JournalWriterState.Open)
                {
                    var failure = w.Failure;
                    w.Close();
                    Fail(line, JournalWriteResult.ToMemoryOnlyReason(failure),
                        failure == JournalFailure.SizeLimit ? IncompleteReason.SizeLimitReached : IncompleteReason.JournalWriteFailed,
                        permanent: failure is JournalFailure.SizeLimit or JournalFailure.EventTooLarge, "segment not opened");
                    return false;
                }
                line.Writer = w;
            }
        }
        catch (Exception ex) when (RaceDirectory.IsDiskProblem(ex))
        {
            Fail(line, JournalWriteResult.ToMemoryOnlyReason(JournalWriter.Classify(ex)), IncompleteReason.JournalWriteFailed, permanent: false,
                "journal not opened: " + ex.GetType().Name);
            return false;
        }
        line.Failure = MemoryOnlyReason.None;
        line.RuntimeDirty = true;
        return true;
    }

    private void Handle(Line line, JournalWriteResult r)
    {
        if (r.HasDurable) Durable(line, r.DurableLastSeq);
        if (r.HasFailed)
        {
            Fail(line, JournalWriteResult.ToMemoryOnlyReason(r.Failure),
                r.Failure == JournalFailure.SizeLimit ? IncompleteReason.SizeLimitReached : IncompleteReason.JournalWriteFailed,
                permanent: r.Failure is JournalFailure.SizeLimit or JournalFailure.EventTooLarge, "write failed: " + r.Failure);
        }
    }

    /// <summary>Everything up to <paramref name="lastSeq"/> is on disk: dropped from memory, marks Durable (06 §14.2).</summary>
    private void Durable(Line line, long lastSeq)
    {
        int n = 0;
        while (n < line.Unwritten.Count && line.Unwritten[n].Seq <= lastSeq)
        {
            var e = line.Unwritten[n];
            if (e.Kind == RaceEventKind.ManualObservationAdded)
                line.Marks[e.PayloadAs<ObservationAddedPayload>().ObservationId] = DurabilityState.Durable;
            n++;
        }
        if (n > 0)
        {
            line.Unwritten.RemoveRange(0, n);
            line.RuntimeDirty = true;
        }
        if (lastSeq > line.DurableSeq)
        {
            line.DurableSeq = lastSeq;
            line.RuntimeDirty = true;
        }
    }

    /// <summary>
    /// The disk refused (06 §14.3): memory only with the reason, marks not on disk Failed, the manifest Incomplete, a
    /// warning in the log, a new attempt after <see cref="HistoryJournalOptions.RetryInterval"/> (never for a limit).
    /// </summary>
    private void Fail(Line line, MemoryOnlyReason reason, IncompleteReason incomplete, bool permanent, string detail)
    {
        if (reason == MemoryOnlyReason.None) reason = MemoryOnlyReason.IoError;
        _writeFailures++;
        bool first = line.Failure == MemoryOnlyReason.None;
        line.Failure = reason;
        line.Permanent |= permanent;
        line.RetryAt = _o.Time.GetTimestamp() + (long)(_o.RetryInterval.TotalSeconds * _o.Time.TimestampFrequency);
        line.RuntimeDirty = true;
        foreach (var e in line.Unwritten)
            if (e.Kind == RaceEventKind.ManualObservationAdded)
                line.Marks[e.PayloadAs<ObservationAddedPayload>().ObservationId] = DurabilityState.Failed;
        if (line.Permanent)
        {
            // Never retried (limit, newer format, Seq disagreement): nothing more is kept for the disk.
            line.Unrecordable = true;
            line.Unwritten.Clear();
        }
        if (line.Writer is { } w)
        {
            line.Writer = null;
            w.Close(); // stopped writer: nothing pending, no IO error escapes
        }
        if (line.Dir is not null && line.Written)
        {
            if (line.Incomplete == IncompleteReason.None) line.Incomplete = incomplete;
            var r = RaceDirectory.MarkIncomplete(line.Dir, line.Incomplete, _io);
            if (!r.Ok) _manifestFailures++;
        }
        if (first)
            Log.Warn("RaceControl", "History journal: " + detail + " (" + reason + "); the race continues in memory only"
                + (line.Permanent ? "" : ", next attempt in " + _o.RetryInterval.TotalSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture) + " s"));
    }

    private void PushRuntime()
    {
        foreach (var line in _order)
        {
            if (!line.RuntimeDirty) continue;
            line.RuntimeDirty = false;
            Router.UpdateRuntime(line.Id, rt => RuntimeOf(line, rt));
        }
    }

    // ================================================================ shutdown (05 §7.5, 05 §10, DL-029)

    /// <summary>
    /// End of the final pass (history thread): the rest is written and every writer closed with its final flush. A timeline
    /// with a failed range or events not on disk gets Incomplete with the reason; a complete one stays Active (exit is not
    /// a closing rule, 06 §8.2 p.6: the next start recovers it). Then an abandoned exit is applied (<see cref="RequestAbandon"/>).
    /// </summary>
    public void Shutdown()
    {
        try
        {
            Sync();
            foreach (var line in _order)
            {
                Guard(line, () =>
                {
                    if (_enabled) WriteNew(line);
                    CloseWriter(line);
                    if (!_enabled || line.Dir is null || !line.Written) return;
                    var reason = line.Incomplete;
                    if (reason == IncompleteReason.None && line.Unwritten.Count > 0) reason = IncompleteReason.JournalWriteFailed;
                    if (reason == IncompleteReason.None) return;
                    line.Incomplete = reason;
                    var r = RaceDirectory.MarkIncomplete(line.Dir, reason, _io);
                    if (!r.Ok) _manifestFailures++;
                });
            }
            PushRuntime();
        }
        finally
        {
            ApplyAbandon();
        }
    }

    /// <summary>
    /// The final pass did not finish (budget exceeded on the disposing thread, or a fault): remembered without IO; the history
    /// thread marks the manifests of the timelines it wrote Incomplete with the reason when it gets there
    /// (<see cref="ApplyAbandon"/>). If it never does (the process ends first), the manifests stay Active and the next start
    /// decides from the segments (DL-030, STOR-05-f1).
    /// </summary>
    public void RequestAbandon(IncompleteReason reason) => Interlocked.CompareExchange(ref _abandonReason, (int)reason, 0);

    /// <summary>History thread: marks the manifests if the exit was abandoned (idempotent).</summary>
    public void ApplyAbandon()
    {
        var reason = (IncompleteReason)Volatile.Read(ref _abandonReason);
        if (reason == IncompleteReason.None || _abandonApplied) return;
        _abandonApplied = true;
        foreach (var line in _order)
        {
            if (line.Dir is null || !line.Written) continue;
            try
            {
                var r = RaceDirectory.MarkIncomplete(line.Dir, reason, _io);
                if (!r.Ok) _manifestFailures++;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _manifestFailures++;
            }
        }
    }

    // ================================================================ helpers

    private DateTime UtcNow() => _o.Time.GetUtcNow().UtcDateTime;

    /// <summary>
    /// A defect in the journal must not stop the history (05 §13): it is logged and the timeline is no longer written in
    /// this process (memory only). Disk problems never reach here (the storage reports them as results).
    /// </summary>
    private void Guard(Line? line, Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.Error("RaceControl", "History journal failed; the timeline stays in memory only", ex);
            _writeFailures++;
            if (line is null) return;
            line.Unrecordable = true;
            line.Permanent = true;
            line.Failure = MemoryOnlyReason.IoError;
            line.RuntimeDirty = true;
            if (line.Writer is { } w)
            {
                line.Writer = null;
                try { w.Close(); } catch (Exception closeEx) when (closeEx is not OutOfMemoryException) { /* best effort */ }
            }
            if (line.Dir is not null && line.Written && line.Incomplete == IncompleteReason.None) line.Incomplete = IncompleteReason.JournalWriteFailed;
        }
    }

    private readonly record struct Change(Line Line, TimelineChange Kind, TimelineCloseCause Cause, long Seq);

    private sealed class Line
    {
        public Line(Guid id, RaceKey key)
        {
            Id = id;
            Key = key;
        }

        public readonly Guid Id;
        public readonly RaceKey Key;
        public string? Dir;
        public string? Track;
        public double SessionLength = double.NaN;
        public JournalWriter? Writer;
        /// <summary>Applied events not yet durable, <c>Seq</c> ascending without holes.</summary>
        public readonly List<RaceEvent> Unwritten = new();
        /// <summary>Durability changes of marks not yet pushed to the runtime status.</summary>
        public readonly Dictionary<Guid, DurabilityState> Marks = new();
        public long DurableSeq;
        public long LastApplied;
        public long PendingSince;
        public long RetryAt;
        public MemoryOnlyReason Failure;
        public bool Permanent;
        public bool Unrecordable;
        public IncompleteReason Incomplete;
        public bool FromJournal;
        /// <summary>This process wrote (or continued) its journal and its manifest.</summary>
        public bool Written;
        public bool Closed;
        public bool LeftOpen;
        public bool DiskClosed;
        public bool NeedsReopen;
        public bool RuntimeDirty;
    }
}
