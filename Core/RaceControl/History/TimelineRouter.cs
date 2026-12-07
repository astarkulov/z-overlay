using System.Collections.Immutable;
using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.RaceControl.History.Reducers;

namespace ApexHUD.Core.RaceControl.History;

/// <summary>What happened to a timeline (for the journal of HIST-06 and diagnostics).</summary>
public enum TimelineChange : byte
{
    /// <summary>A new timeline was created for a race seen for the first time in its space and generation.</summary>
    Opened = 1,
    /// <summary>A restored timeline (06 §14.4) was recognised by its RaceKey and continues.</summary>
    Adopted = 2,
    /// <summary>Closed: another race in the same space, source change or the user's command (06 §8.2 p.6).</summary>
    Closed = 3,
    /// <summary>A memory-only timeline became current again (playback loop, replay of the same session).</summary>
    Reopened = 4,
    /// <summary>A timeline restored from the journal was handed to the router and waits for its race.</summary>
    Restored = 5,
    /// <summary>
    /// A closed Live timeline of this process continues (06 §14.5, DL-027, DL-031 (а)): its race came back with a reliable
    /// identity match, or events of the same race followed the user's close. First event: <c>TelemetryGapDetected{SourceChanged}</c>.
    /// </summary>
    Resumed = 6,
}

/// <summary>Why the router closed a timeline (HIST-06 maps it to the manifest, 06 §8.2 p.6).</summary>
public enum TimelineCloseCause : byte
{
    Unknown = 0,
    /// <summary>Another race began in the same space (<c>RaceSessionEnded{SessionChanged}</c> in memory).</summary>
    AnotherRace = 1,
    /// <summary>A new source generation (<c>RaceSessionEnded{SourceChanged}</c>): not a closing rule of 06 §8.2 p.6.</summary>
    SourceChanged = 2,
    /// <summary>The user closed it (<see cref="TimelineRouter.CloseTimeline"/>).</summary>
    User = 3,
    /// <summary>A restored timeline whose race did not come back before another race began in Live (06 §8.2 p.6).</summary>
    NotContinued = 4,
    /// <summary>The replay timeline follows another live race (memory only).</summary>
    Replay = 5,
}

/// <summary>
/// Receiver of what the router applies, on the history thread (05 §2): every applied event with its <c>Seq</c>, in order,
/// and every timeline change. HIST-06 journals from here; tests check the order and continuity of <c>Seq</c>.
/// Must not block and must not throw.
/// </summary>
public interface IAppliedEventSink
{
    /// <summary>An event was applied to <paramref name="state"/>'s timeline (duplicates are not reported, 05 §7.3).</summary>
    void OnApplied(RaceHistoryState state, in RaceEvent e);

    /// <summary>A timeline was opened, adopted, closed, reopened, restored or resumed.</summary>
    void OnTimelineChanged(RaceHistoryState state, TimelineChange change);

    /// <summary>Right after <see cref="OnTimelineChanged"/> with <see cref="TimelineChange.Closed"/>: why it closed.</summary>
    void OnTimelineClosed(RaceHistoryState state, TimelineCloseCause cause) { }
}

/// <summary>Counters of the router (diagnostics; nothing is lost without being counted, 05 §7.4).</summary>
/// <param name="Waiting">Events waiting for their race right now (all spaces, <see cref="TimelineRouter.PendingCount"/>).</param>
/// <param name="RestoresRefused">Restored timelines refused by <see cref="TimelineRouter.Restore"/> (see its precondition).</param>
public readonly record struct RouterCounters(
    long Routed,
    long Applied,
    long Duplicates,
    long SuppressedBelowHorizon,
    long Orphaned,
    long PendingDropped,
    long SyntheticEvents,
    long CommandsApplied,
    long CommandsRejected,
    long Waiting = 0,
    long RestoresRefused = 0);

/// <summary>
/// Puts every event into its timeline (05 §3.1, §3.3, §9) and folds it there with <see cref="RaceReducer"/>, assigning
/// the timeline's <c>Seq</c> (05 §7.2). Single-threaded: owned by the history thread (05 §2). Memory only — no IO.
/// <para><b>Spaces</b> (05 §9.1): Live, IracingReplay, FilePlayback, Simulation, Demo never share a timeline. A Live frame that is
/// not live (<see cref="ReplayMode"/> other than NotReplay — until LV-01 the live edge is not live, 05 §9.4) goes to
/// IracingReplay; the live timeline gets <c>TelemetryGapDetected{ReplayNotLive}</c> for the time the replay was watched.
/// <c>TelemetryService</c> writes that gap with the viewing window (DL-048); the router's own gap — from the last applied live
/// event to the next one, noted when replay-frame events arrive — is only the fallback and is never added next to it.</para>
/// <para><b>Generations</b> (05 §3.3, §7.5): a new <c>SourceGeneration</c> closes the open timelines of older generations with
/// <c>RaceSessionEnded{SourceChanged}</c>; an event of a new generation never goes into a timeline of an older one before
/// that timeline is closed. The same online race may continue the closed timeline in the new generation on a reliable match,
/// after a <c>SourceChanged</c> gap (DL-031 (а)). A draft of an older generation (a gap marker closed in it, 05 §7.5) still
/// goes to that generation's timeline. The end of a generation (<c>SourceChanged</c>, end unknown) on an online Live
/// timeline is held until the timeline continues — then it is the continuation gap, with its end — or closes for another
/// cause, or the stream ends while it is open (DL-043 (в), HIST-06-f4).</para>
/// <para><b>Races</b>: <c>RaceSessionStarted</c> decides the race (RaceKey, 05 §3.1). Another race in the same space closes
/// the current timeline. A timeline is never closed by a timer (06 §8.2 p.6): only by another race in its space, a source
/// change or <see cref="CloseTimeline"/> (the user). Closing never deletes: a closed Live timeline continues when its race
/// comes back (06 §14.5, DL-027, DL-031).</para>
/// <para><b>Online races in Live</b> (06 §14.5, DL-028): the same timeline only on a <i>reliable identity match</i>
/// (<see cref="IsReliableMatch"/>): same <c>RaceKey</c> (SubSessionId ≠ 0, SessionNum), same track and session type,
/// and the session time of the new frame not before the last one of the timeline. Then: the current timeline goes on
/// (reconnect, 05 §3.3); a closed timeline of this process continues after <c>TelemetryGapDetected{SourceChanged}</c>
/// (A → B → A, Live → playback → Live, DL-031 (а)); a restored one after <c>TelemetryGapDetected{ProcessRestart}</c>.
/// No reliable match (session time back, other track or session type) → a new timeline; the other one is not changed and
/// never merged.</para>
/// <para><b>Offline sessions in Live</b> (SubSessionId = 0, DL-031 (б)): <c>RaceSessionStarted</c> carries no roster hash,
/// so SessionNum + track + session time not going back is not enough. The extractor writes one <c>RaceSessionStarted</c> per
/// timeline it opens (its key holds the first frame time), so an offline timeline continues only inside one source
/// generation without a new <c>RaceSessionStarted</c>: every new one opens a new timeline ("continuity not guaranteed"),
/// unless it repeats the current timeline's own start (same generation, same key — SessionNum, track and first frame time
/// — and that session not ended). Offline timelines are never continued after a restart or a source change.</para>
/// <para><b>User close</b> (06 §14.5, DL-027 (3)): later events of the same race in the same generation continue the closed
/// timeline after <c>TelemetryGapDetected{SourceChanged}</c>; the window shows that it was continued.</para>
/// <para><b>Restored timelines</b> (06 §14.4, used by HIST-06): <see cref="Restore"/> hands over a state folded from the journal.
/// It waits until <c>RaceSessionStarted</c> of the same online race arrives with a reliable match and then continues —
/// same <c>TimelineId</c>, <c>Seq</c> from its <c>LastSeq</c> — after <c>TelemetryGapDetected{ProcessRestart}</c> from its
/// last session time to the first new frame (written here, journaled once by HIST-06, DL-031 (в)). Another race in Live
/// closes it unchanged (it can still continue later, 06 §14.5); an offline session is never matched (after a restart it
/// is another session).
/// <c>SessionInfoVersion</c> restarts with iRacing, so it is never compared across connections.
/// <b>Precondition</b>: restore before the first <c>RaceSessionStarted</c> of that race reaches the router (in practice
/// before the engine starts, or at least before the first Live session start). A timeline that already follows the same
/// race in the same space is never merged with a restored one: such a restore is refused (false, counted in
/// <see cref="RouterCounters.RestoresRefused"/>).</para>
/// <para><b>Playback epochs</b> (05 §9.2, SC-22): outside Live, a new <c>PlaybackEpoch</c> (loop, seek back) replays
/// frames already folded; events up to the timeline's horizon (latest applied session time) are suppressed, so a loop
/// adds no duplicates.</para>
/// <para><b>Before the race is known</b>, events wait in a bounded per-space queue and go to the timeline that opens next.
/// When a <c>RaceSessionStarted</c> opens it, the order is: ProcessRestart gap (adopted timeline only), the session start,
/// the waiting events in stream order, then the overflow gap — so they are folded with the session known, and the
/// timeline's coverage starts at the earliest of them. Overflow is counted and becomes a gap (reason Unknown) there.</para>
/// </summary>
public sealed class TimelineRouter
{
    /// <summary>Events kept per space while no timeline is known (05 §7.1 order of magnitude of one SessionInfo burst).</summary>
    public const int PendingLimitPerSpace = 1024;

    private const int SpaceCount = 6; // HistorySpace values 0…5

    private readonly List<Slot> _slots = new();
    private readonly Slot?[] _current = new Slot?[SpaceCount];
    private readonly Queue<RaceEventDraft>[] _pending = new Queue<RaceEventDraft>[SpaceCount];
    private readonly PendingLoss[] _pendingLoss = new PendingLoss[SpaceCount];
    // The timeline the user closed while its race goes on in this generation: later events continue it (06 §14.5).
    private readonly Slot?[] _closedByUser = new Slot?[SpaceCount];
    private readonly Func<Guid> _newTimelineId;
    private readonly IAppliedEventSink? _sink;
    private long _generation;
    private bool _anyGeneration;
    private Slot? _primary;
    private RaceHistoryState? _latestPrimary;
    private long _changeCount;
    private (Guid TimelineId, int CarIdx)? _lastAutoOwnAttempt;

    private long _routed, _applied, _duplicates, _suppressed, _orphaned, _pendingDropped, _synthetic, _commandsApplied, _commandsRejected;
    private long _restoresRefused;

    /// <param name="sink">Receiver of applied events and timeline changes (HIST-06 journal, tests); may be null.</param>
    /// <param name="newTimelineId">TimelineId factory (tests make it deterministic); default <see cref="Guid.NewGuid"/>.</param>
    public TimelineRouter(IAppliedEventSink? sink = null, Func<Guid>? newTimelineId = null)
    {
        _sink = sink;
        _newTimelineId = newTimelineId ?? Guid.NewGuid;
        for (int i = 0; i < SpaceCount; i++) _pending[i] = new Queue<RaceEventDraft>();
    }

    /// <summary>The state the window shows (<see cref="IHistoryView.Current"/>): the timeline that last received an event from
    /// the source's own space (not IracingReplay), or the first restored one; null before any.</summary>
    public RaceHistoryState? Primary => _primary?.State;

    /// <summary>Latest primary state, readable from another thread (Volatile): used when the history thread is abandoned.</summary>
    public RaceHistoryState? LatestPrimaryVolatile => Volatile.Read(ref _latestPrimary);

    /// <summary>Increments on every change of any timeline state; the engine publishes when it moved.</summary>
    public long ChangeCount => _changeCount;

    /// <summary>All timelines, in order of creation or restoration.</summary>
    public ImmutableArray<RaceHistoryState> Timelines
    {
        get
        {
            var b = ImmutableArray.CreateBuilder<RaceHistoryState>(_slots.Count);
            foreach (var s in _slots) b.Add(s.State);
            return b.MoveToImmutable();
        }
    }

    /// <summary>The current (routing) timeline of <paramref name="space"/>, or null.</summary>
    public RaceHistoryState? CurrentOf(HistorySpace space) => (int)space < SpaceCount ? _current[(int)space]?.State : null;

    public RouterCounters Counters => new(_routed, _applied, _duplicates, _suppressed, _orphaned, _pendingDropped, _synthetic,
        _commandsApplied, _commandsRejected, WaitingTotal(), _restoresRefused);

    private long WaitingTotal()
    {
        long n = 0;
        foreach (var q in _pending) n += q.Count;
        return n;
    }

    /// <summary>Events waiting for a timeline in <paramref name="space"/>.</summary>
    public int PendingCount(HistorySpace space) => (int)space < SpaceCount ? _pending[(int)space].Count : 0;

    /// <summary>True when a timeline with this id is known (restored, open or closed).</summary>
    public bool Knows(Guid timelineId)
    {
        foreach (var s in _slots)
            if (s.State.Timeline.TimelineId == timelineId) return true;
        return false;
    }

    // ================================================================ identity (06 §14.5, DL-027, DL-028)

    /// <summary>
    /// Reliable identity match of 06 §14.5 between a saved (or current) timeline and a <c>RaceSessionStarted</c> of the
    /// live space: Live; online (<c>SubSessionId ≠ 0</c>); the same <c>RaceKey</c> (SubSessionId, SessionNum); the same
    /// track and session type as the timeline's own session start; the session time of the new frame not before the
    /// latest one of the timeline. Any condition not met → false: a new timeline, never a merge. Pure.
    /// The key comes from the events only (SubSessionId and TrackId of <c>RaceSessionStarted</c>, SessionNum of its header,
    /// DL-028): no roster hash is needed for an online race.
    /// </summary>
    /// <param name="saved">The timeline (folded from the journal or in memory).</param>
    /// <param name="key">Key of the new session start (<see cref="RaceKey.LiveOnline"/>).</param>
    /// <param name="start">Payload of the new <c>RaceSessionStarted</c>.</param>
    /// <param name="firstFrameSessionTime">Session time of the first new frame (the start or an event that waited for it).</param>
    public static bool IsReliableMatch(RaceHistoryState saved, RaceKey key, in SessionStartedPayload start, double firstFrameSessionTime)
    {
        ArgumentNullException.ThrowIfNull(saved);
        var tl = saved.Timeline;
        if (key.Space != HistorySpace.Live || key.SubSessionId <= 0 || tl.Space != HistorySpace.Live) return false;
        if (tl.RaceKey != key) return false;
        if (saved.Session is not { } session || double.IsNaN(session.StartedSessionTime)) return false; // nothing to compare
        if (session.Start.TrackId != start.TrackId || session.Start.Session != start.Session) return false;
        if (!double.IsFinite(firstFrameSessionTime)) return false;
        double last = saved.LastSessionTime;
        return double.IsNaN(last) || firstFrameSessionTime >= last;
    }

    /// <summary>
    /// True when <paramref name="sessionStart"/> (a <c>RaceSessionStarted</c> draft) has a reliable match among the
    /// timelines this router knows (current, closed or restored). HIST-06 looks into the saved timelines on disk only when
    /// this is false (06 §14.5).
    /// </summary>
    public bool HasReliableMatch(in RaceEventDraft sessionStart)
    {
        foreach (var s in _slots)
            if (s.Space == HistorySpace.Live && Matches(s.State, in sessionStart)) return true;
        return false;
    }

    /// <summary>
    /// <see cref="IsReliableMatch"/> of <paramref name="saved"/> against a <c>RaceSessionStarted</c> draft as the router
    /// would route it now: Live (a live frame), online, the first frame time including events that wait for the race.
    /// HIST-06 checks a timeline folded from a saved journal with it before handing it to <see cref="Restore"/>.
    /// </summary>
    public bool Matches(RaceHistoryState saved, in RaceEventDraft sessionStart)
    {
        ArgumentNullException.ThrowIfNull(saved);
        if (sessionStart.Kind != RaceEventKind.RaceSessionStarted || EffectiveSpace(sessionStart.Source) != HistorySpace.Live) return false;
        var p = sessionStart.PayloadAs<SessionStartedPayload>();
        if (p.SubSessionId <= 0) return false;
        var key = RaceKey.LiveOnline(p.SubSessionId, sessionStart.Header.SessionNum);
        double first = FirstPendingTime(HistorySpace.Live, sessionStart.Source.SourceGeneration, sessionStart.Header.SessionTime);
        return IsReliableMatch(saved, key, in p, first);
    }

    /// <summary>
    /// Runtime status a new timeline of a space starts with (HIST-06: recording on → Recording for Live, MemoryOnly
    /// NotLiveSpace for the other spaces). Null → <see cref="HistoryRuntimeStatus.Initial"/> (recording off).
    /// </summary>
    public Func<HistorySpace, HistoryRuntimeStatus>? NewTimelineRuntime { get; set; }

    // ================================================================ runtime status (HIST-06)

    /// <summary>
    /// Changes the runtime status of a timeline (recording state, durability of marks, 06 §14.2). Runtime is not a fold
    /// of events (05 §9.3): no Seq, no reducer. False when the timeline is unknown.
    /// </summary>
    public bool UpdateRuntime(Guid timelineId, Func<HistoryRuntimeStatus, HistoryRuntimeStatus> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        foreach (var s in _slots)
        {
            if (s.State.Timeline.TimelineId != timelineId) continue;
            var next = change(s.State.Runtime);
            if (!Equals(next, s.State.Runtime)) SetState(s, s.State with { Runtime = next });
            return true;
        }
        return false;
    }

    /// <summary>Applies <paramref name="change"/> to the runtime status of every timeline (recording mode switched).</summary>
    public void UpdateRuntimeAll(Func<RaceHistoryState, HistoryRuntimeStatus> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        foreach (var s in _slots)
        {
            var next = change(s.State);
            if (!Equals(next, s.State.Runtime)) SetState(s, s.State with { Runtime = next });
        }
    }

    // ================================================================ events

    /// <summary>Routes one draft from the channel (or a gap made by the history thread) and folds it into its timeline.</summary>
    public void Route(in RaceEventDraft draft)
    {
        _routed++;
        var space = EffectiveSpace(draft.Source);
        if (space == HistorySpace.Unknown)
        {
            _orphaned++;
            return;
        }

        long gen = draft.Source.SourceGeneration;
        if (!_anyGeneration || gen > _generation)
        {
            if (_anyGeneration) CloseOlderGenerations(gen);
            _generation = gen;
            _anyGeneration = true;
        }
        else if (gen < _generation)
        {
            RouteOld(in draft, space, gen);
            return;
        }

        if (space == HistorySpace.IracingReplay) NoteReplayWatched(gen);

        Slot? slot = draft.Kind == RaceEventKind.RaceSessionStarted
            ? SlotForSessionStart(space, in draft)
            : _current[(int)space] ?? OpenImplicit(space, in draft);
        if (slot is null)
        {
            Pend(space, in draft);
            return;
        }
        if (space == HistorySpace.IracingReplay) slot = SyncReplaySlot(slot, in draft) ?? slot;
        if (TryHoldSourceChange(slot, in draft)) return;
        ApplyDraft(slot, in draft);
        // Events that waited for this race come right after its session start (no-op when nothing waits).
        if (draft.Kind == RaceEventKind.RaceSessionStarted) FlushPending(slot, space, gen);
    }

    /// <summary>
    /// The space and session number of the newest timeline of <paramref name="generation"/> outside IracingReplay —
    /// for the final gap of the channel (05 §7.5), which carries only its generation. False when there is none.
    /// </summary>
    public bool TryDescribeGeneration(long generation, out HistorySpace space, out int sessionNum)
    {
        for (int i = _slots.Count - 1; i >= 0; i--)
        {
            var s = _slots[i];
            if (s.Generation != generation || s.Dormant || s.Space == HistorySpace.IracingReplay) continue;
            space = s.Space;
            sessionNum = s.State.Timeline.RaceKey.SessionNum;
            return true;
        }
        // No timeline yet: events of the generation that wait for their race tell the space (05 §9.1 — never another space).
        for (int sp = (int)HistorySpace.Live; sp < SpaceCount; sp++)
        {
            if (sp == (int)HistorySpace.IracingReplay) continue;
            foreach (var d in _pending[sp])
            {
                if (d.Source.SourceGeneration != generation) continue;
                space = (HistorySpace)sp;
                sessionNum = d.Header.SessionNum;
                return true;
            }
        }
        space = HistorySpace.Unknown;
        sessionNum = 0;
        return false;
    }

    /// <summary>
    /// End of the stream (channel completed, or the engine's final pass): gaps still waiting for "the next event" on open
    /// timelines — a history restart (05 §13), an iRacing replay being watched (05 §9.4) or the end of a source generation
    /// whose timeline is still open (<see cref="TryHoldSourceChange"/>) — are applied now with an unknown end (NaN), so no
    /// loss stays invisible (05 §7.4). Returns how many were applied. A held source change of a timeline already closed by
    /// that change is not applied: its end of observation is its <c>RaceSessionEnded{SourceChanged}</c>, and a closed line
    /// is not written again.
    /// </summary>
    public int FlushOpenGapsAtEnd()
    {
        int n = 0;
        foreach (var s in _slots)
        {
            if (s.Dormant || s.State.Timeline.Status != TimelineStatus.Active) continue;
            if (s.PendingRestart is null && !(s.InReplay && s.Space == HistorySpace.Live) && s.HeldSourceChange is null) continue;
            long before = s.State.LastSeq;
            FlushOpenGaps(s, double.NaN);
            ReleaseHeldSourceChange(s);
            n += (int)(s.State.LastSeq - before);
        }
        return n;
    }

    /// <summary>
    /// The history thread failed and restarts (05 §13): every open timeline of <paramref name="generation"/> gets
    /// <c>TelemetryGapDetected{HistoryRestart}</c> from its last session time to its next event, with the discarded drafts.
    /// Returns how many timelines will carry the gap (0: no open timeline of that generation).
    /// </summary>
    public int NoteHistoryRestart(long generation, ulong discarded, uint fromExtractorSeq, uint toExtractorSeq)
    {
        int marked = 0;
        foreach (var s in _slots)
        {
            if (s.Dormant || s.State.Timeline.Status != TimelineStatus.Active) continue;
            if (_anyGeneration && s.Generation != generation) continue;
            var prev = s.PendingRestart;
            s.PendingRestart = prev is { } p
                ? p with { Dropped = p.Dropped + discarded, ToSeq = Math.Max(p.ToSeq, toExtractorSeq) }
                : new RestartGap(s.State.LastSessionTime, discarded, fromExtractorSeq, toExtractorSeq);
            marked++;
        }
        return marked;
    }

    // ================================================================ commands and control

    /// <summary>
    /// Turns a user command into its event (05 §6.3) and applies it to the primary timeline. False when there is no
    /// timeline or the command is not a race event (<see cref="SetHistoryRecording"/> is handled by the engine).
    /// </summary>
    public bool ApplyCommand(RaceCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        var slot = _primary;
        if (slot is null)
        {
            _commandsRejected++;
            return false;
        }
        var st = slot.State;
        double t = double.IsFinite(st.LastSessionTime) ? st.LastSessionTime : 0;
        int sn = st.Timeline.RaceKey.SessionNum;
        RaceEventDraft draft;
        switch (command)
        {
            case AddObservation a:
                draft = RaceEventDraft.Create(RaceEventKind.ManualObservationAdded, t, sn, a.EntryId, -1, ValueOrigin.Manual,
                    EventQuality.None, new ObservationAddedPayload
                    {
                        ObservationId = a.ObservationId, CreatedUtcTicks = a.CreatedUtc.Ticks, VisitNumber = a.VisitNumber, Marks = a.Marks,
                    }, a.Note);
                break;
            case CorrectObservation c:
                draft = RaceEventDraft.Create(RaceEventKind.ManualObservationCorrected, t, sn, ObservationEntry(st, c.ObservationId), -1,
                    ValueOrigin.Manual, EventQuality.None, new ObservationCorrectedPayload { ObservationId = c.ObservationId, Marks = c.Marks }, c.Note);
                break;
            case RetractObservation r:
                draft = RaceEventDraft.Create(RaceEventKind.ManualObservationRetracted, t, sn, ObservationEntry(st, r.ObservationId), -1,
                    ValueOrigin.Manual, EventQuality.None, new ObservationRefPayload { ObservationId = r.ObservationId });
                break;
            case ReinstateObservation r:
                draft = RaceEventDraft.Create(RaceEventKind.ManualObservationReinstated, t, sn, ObservationEntry(st, r.ObservationId), -1,
                    ValueOrigin.Manual, EventQuality.None, new ObservationRefPayload { ObservationId = r.ObservationId });
                break;
            case SetOwnEntry o:
                draft = RaceEventDraft.Create(RaceEventKind.OwnEntryAssigned, t, sn, o.EntryId, -1, ValueOrigin.Manual, EventQuality.None,
                    new OwnEntryAssignedPayload { PreviousEntryId = st.OwnEntryId ?? -1, Source = OwnEntrySource.User });
                break;
            case SetWatch w:
                draft = RaceEventDraft.Create(RaceEventKind.WatchlistChanged, t, sn, w.EntryId, -1, ValueOrigin.Manual, EventQuality.None,
                    new WatchlistChangedPayload { Watched = w.Watched });
                break;
            default:
                _commandsRejected++;
                return false;
        }
        ApplyEvent(slot, in draft);
        _commandsApplied++;
        return true;
    }

    /// <summary>
    /// Assigns "our team" automatically (05 §3.2, OwnEntryAssigned{Auto}): the entry in <c>PlayerCarIdx</c> of the live
    /// sample, once per timeline, only for a real participant (the reducer refuses spectators and the pace car, SC-20).
    /// The camera is never read (SC-21). Does nothing when the sample is not of the primary timeline's source and session.
    /// </summary>
    public void TryAutoAssignOwnEntry(LiveRaceSample? sample)
    {
        var slot = _primary;
        if (sample is null || slot is null || slot.Dormant) return;
        var st = slot.State;
        if (st.Timeline.Status != TimelineStatus.Active || st.OwnEntryId is not null || st.OwnEntrySource == OwnEntrySource.User) return;
        if (sample.Replay != ReplayMode.NotReplay || sample.Space != slot.Space || sample.SourceGeneration != slot.Generation) return;
        if (sample.SessionNum != st.Timeline.RaceKey.SessionNum) return;
        int carIdx = sample.PlayerCarIdx;
        if (carIdx < 0 || carIdx >= st.EntryIdByCarIdx.Length) return;
        int entryId = st.EntryIdByCarIdx[carIdx];
        if (entryId < 0) return;
        // One attempt per timeline and slot: the reducer decides (real participant, once per timeline).
        if (_lastAutoOwnAttempt == (st.Timeline.TimelineId, carIdx)) return;
        _lastAutoOwnAttempt = (st.Timeline.TimelineId, carIdx);
        var identity = st.Entries[entryId].Identity;
        if (identity.IsSpectator || identity.IsPaceCar) return;
        double t = double.IsFinite(st.LastSessionTime) ? st.LastSessionTime : 0;
        var draft = RaceEventDraft.Create(RaceEventKind.OwnEntryAssigned, t, st.Timeline.RaceKey.SessionNum, entryId, carIdx,
            ValueOrigin.Computed, EventQuality.Inferred, new OwnEntryAssignedPayload { Source = OwnEntrySource.Auto });
        ApplyEvent(slot, in draft);
        _synthetic++;
    }

    /// <summary>
    /// Hands over a timeline restored from the journal (06 §8.2 p.1–4, §14.4, §14.5; called by HIST-06 — no IO here). It keeps
    /// its <c>TimelineId</c>, <c>RaceKey</c> and state and waits, status Recovered, until the same online race appears in
    /// Live with a reliable match (<see cref="IsReliableMatch"/>); the saved status (Active, Recovered, Closed, Incomplete)
    /// does not matter (06 §14.5). False when the state has no timeline id or race key, or the timeline is already known.
    /// <para>Precondition (for HIST-06 / INT-08): call it before the first <c>RaceSessionStarted</c> of that race is routed —
    /// before the engine starts, or at least before the first Live session start. If a timeline of this router already
    /// follows the same race (same space and RaceKey), the two are never merged: the restore is refused (false) and counted
    /// in <see cref="RouterCounters.RestoresRefused"/>, and the journal's timeline stays as it is on disk.</para>
    /// </summary>
    public bool Restore(RaceHistoryState restored)
    {
        ArgumentNullException.ThrowIfNull(restored);
        var tl = restored.Timeline;
        if (tl.TimelineId == Guid.Empty || !tl.RaceKey.IsDefined || (int)tl.Space >= SpaceCount) return false;
        foreach (var s in _slots)
        {
            if (s.State.Timeline.TimelineId == tl.TimelineId) return false;
            if (!s.Dormant && s.Space == tl.Space && s.State.Timeline.RaceKey == tl.RaceKey)
            {
                _restoresRefused++;
                return false;
            }
        }

        var state = restored with
        {
            Timeline = tl with { Status = TimelineStatus.Recovered, IncompleteReason = IncompleteReason.None },
            Runtime = restored.Runtime with { Recovered = true },
        };
        var slot = new Slot(state, tl.Space, long.MinValue) { Dormant = true };
        _slots.Add(slot);
        if (_primary is null) SetPrimary(slot);
        Changed(slot);
        _sink?.OnTimelineChanged(slot.State, TimelineChange.Restored);
        return true;
    }

    /// <summary>
    /// Closes a timeline by the user's decision (06 §8.2 p.6). Its open gaps are applied first. Closing does not delete
    /// (06 §14.5, DL-027 (3)): later events of the same race in the same generation continue this timeline after
    /// <c>TelemetryGapDetected{SourceChanged}</c>, and its race coming back with a reliable match continues it too.
    /// False when unknown or already closed.
    /// </summary>
    public bool CloseTimeline(Guid timelineId)
    {
        foreach (var s in _slots)
        {
            if (s.State.Timeline.TimelineId != timelineId) continue;
            if (s.State.Timeline.Status == TimelineStatus.Closed) return false;
            int sp = (int)s.Space;
            if (_current[sp] == s)
            {
                _current[sp] = null;
                _closedByUser[sp] = s.Dormant ? null : s;
            }
            Close(s, endSession: false, SessionEndReason.Unknown, TimelineCloseCause.User);
            return true;
        }
        return false;
    }

    // ================================================================ routing internals

    private static HistorySpace EffectiveSpace(in RaceEventSource source)
    {
        var space = source.Space;
        if ((int)space >= SpaceCount) return HistorySpace.Unknown;
        // 05 §9.4 with the TEL-02 rule until LV-01: only a frame without replay is live; LiveEdge is not.
        if (space == HistorySpace.Live && source.Replay != ReplayMode.NotReplay) return HistorySpace.IracingReplay;
        return space;
    }

    private void RouteOld(in RaceEventDraft draft, HistorySpace space, long gen)
    {
        // Only a gap may arrive from an older generation (marker closed in it, 05 §7.5): it goes to the timeline that held
        // that generation — also when the same race continued it in a newer one since (DL-031 (а)): never lost, never mixed
        // into another race.
        if (draft.Kind == RaceEventKind.TelemetryGapDetected)
        {
            for (int i = _slots.Count - 1; i >= 0; i--)
            {
                var s = _slots[i];
                if (s.Space == space && !s.Dormant && s.Hosted(gen))
                {
                    ApplyEvent(s, in draft);
                    return;
                }
            }
        }
        _orphaned++;
    }

    private void CloseOlderGenerations(long newGen)
    {
        foreach (var s in _slots)
        {
            if (s.Dormant || s.Generation >= newGen || s.State.Timeline.Status != TimelineStatus.Active) continue;
            Close(s, endSession: true, SessionEndReason.SourceChanged, TimelineCloseCause.SourceChanged);
        }
        for (int i = 0; i < SpaceCount; i++)
        {
            if (_current[i] is { } c && c.Generation < newGen) _current[i] = null;
            if (_closedByUser[i] is { } u && u.Generation < newGen) _closedByUser[i] = null;
            // Events that waited for a race of an older generation never get one: counted, not mixed in (05 §3.3).
            var q = _pending[i];
            while (q.Count > 0 && q.Peek().Source.SourceGeneration < newGen)
            {
                q.Dequeue();
                _orphaned++;
            }
            if (_pendingLoss[i].Generation < newGen && _pendingLoss[i].Count > 0)
            {
                _orphaned += (long)_pendingLoss[i].Count;
                _pendingLoss[i] = default;
            }
        }
    }


    private Slot? SlotForSessionStart(HistorySpace space, in RaceEventDraft draft)
    {
        var p = draft.PayloadAs<SessionStartedPayload>();
        int sessionNum = draft.Header.SessionNum;
        long gen = draft.Source.SourceGeneration;
        var key = KeyOf(space, in p, sessionNum, gen, draft.Header.SessionTime);
        var cur = _current[(int)space];
        // Coverage starts at the earliest event of the race: the session start or an event that waited for it.
        double first = FirstPendingTime(space, gen, draft.Header.SessionTime);

        Slot? chosen = null;
        var change = TimelineChange.Opened;
        if (space == HistorySpace.Live && key.SubSessionId > 0)
        {
            // Online (06 §14.5, DL-028, DL-031 (а)): only a reliable identity match continues a timeline.
            if (cur is not null && IsReliableMatch(cur.State, key, in p, first)) return cur;
            for (int i = _slots.Count - 1; i >= 0; i--)
            {
                var s = _slots[i];
                if (s == cur || s.Space != HistorySpace.Live || !IsReliableMatch(s.State, key, in p, first)) continue;
                chosen = s;
                change = s.Dormant ? TimelineChange.Adopted : TimelineChange.Resumed;
                break;
            }
        }
        else if (space == HistorySpace.Live)
        {
            // Offline (DL-031 (б)): only a repeat of the current timeline's own start in the same generation; never a
            // timeline of an earlier generation, of an earlier process or one already ended.
            if (cur is not null && cur.Generation == gen && cur.State.Timeline.RaceKey == key
                && (cur.State.Session is null || double.IsNaN(cur.State.Session.EndedSessionTime)))
                return cur;
        }
        else
        {
            if (cur is not null && cur.State.Timeline.RaceKey == key) return cur;
            // Memory-only spaces: the same race of the same generation again (playback loop, replay) — no duplicate timeline.
            for (int i = _slots.Count - 1; i >= 0; i--)
            {
                var s = _slots[i];
                if (!s.Dormant && s.Space == space && s.Generation == gen && s.State.Timeline.RaceKey == key)
                {
                    chosen = s;
                    change = TimelineChange.Reopened;
                    break;
                }
            }
        }

        if (cur is not null && cur != chosen) Close(cur, endSession: true, SessionEndReason.SessionChanged, TimelineCloseCause.AnotherRace);
        if (space == HistorySpace.Live)
        {
            // Another race in Live closes restored timelines that did not continue, unchanged (06 §8.2 p.6, SC-25); they
            // still continue if their race comes back with a reliable match (06 §14.5).
            foreach (var s in _slots)
            {
                if (s == chosen || !s.Dormant || s.Space != HistorySpace.Live || s.State.Timeline.Status == TimelineStatus.Closed) continue;
                SetState(s, s.State with { Timeline = s.State.Timeline with { Status = TimelineStatus.Closed } });
                _sink?.OnTimelineChanged(s.State, TimelineChange.Closed);
                _sink?.OnTimelineClosed(s.State, TimelineCloseCause.NotContinued);
            }
        }

        // The continued timeline keeps its own last session time for the gap (taken before it is reopened): the last
        // session time of its journal (06 §8.2 p.5) — a restored state carries it (HistoryJournal.Fold), a closed one of
        // this process has applied everything it journaled, its RaceSessionEnded{SourceChanged} included (F1, F3).
        double gapFrom = chosen?.State.LastSessionTime ?? double.NaN;
        ulong heldDropped = chosen is not null && change is TimelineChange.Adopted or TimelineChange.Resumed ? TakeHeldSourceChange(chosen) : 0;
        chosen = change switch
        {
            TimelineChange.Adopted => Adopt(chosen!, gen),
            TimelineChange.Resumed => Resume(chosen!, gen),
            TimelineChange.Reopened => Reopen(chosen!),
            _ => Open(space, key, gen, first),
        };
        _current[(int)space] = chosen;
        _closedByUser[(int)space] = null;
        _sink?.OnTimelineChanged(chosen.State, change);

        if (change is TimelineChange.Adopted or TimelineChange.Resumed)
        {
            // 06 §8.2 p.5, §14.5: first after recovery — ProcessRestart; first after a close in this process — SourceChanged;
            // from the timeline's last session time to the first new frame. Written once, here (DL-031 (в)); the held end
            // of the old generation (SourceChanged, end unknown) gets its end in it (DL-043 (в)).
            var reason = change == TimelineChange.Adopted ? GapReason.ProcessRestart : GapReason.SourceChanged;
            var gap = GapDraft(reason, gapFrom, first, heldDropped, 0, 0, gen, space, sessionNum);
            ApplyEvent(chosen, in gap);
            _synthetic++;
        }
        // The waiting events follow the session start (Route flushes them after applying it).
        return chosen;
    }


    private static RaceKey KeyOf(HistorySpace space, in SessionStartedPayload p, int sessionNum, long gen, double sessionTime) => space switch
    {
        HistorySpace.Live => p.SubSessionId > 0
            ? RaceKey.LiveOnline(p.SubSessionId, sessionNum)
            : RaceKey.LiveOffline(sessionNum, p.TrackId, 0, sessionTime),
        HistorySpace.IracingReplay => RaceKey.IracingReplay(p.SubSessionId, sessionNum),
        HistorySpace.FilePlayback => RaceKey.FilePlayback(GenerationGuid(gen), p.SubSessionId, sessionNum),
        // ScenarioId and run number are not carried by the events: the generation names the run, RunNumber the session.
        HistorySpace.Simulation => RaceKey.Simulation("generation-" + gen.ToString(System.Globalization.CultureInfo.InvariantCulture), sessionNum),
        _ => RaceKey.Demo,
    };

    /// <summary>Recording group id stand-in until RecordingGroupSource (Hardening) supplies one: one per source generation.</summary>
    private static Guid GenerationGuid(long gen)
    {
        Span<byte> b = stackalloc byte[16];
        BitConverter.TryWriteBytes(b, gen);
        b[8] = 0xF1; // never Guid.Empty
        return new Guid(b);
    }

    private Slot? OpenImplicit(HistorySpace space, in RaceEventDraft draft)
    {
        long gen = draft.Source.SourceGeneration;
        int sp = (int)space;
        Slot? slot = null;
        if (_closedByUser[sp] is { } closed && closed.Generation == gen && closed.State.Timeline.Status == TimelineStatus.Closed)
        {
            // The user closed the timeline but its race goes on (06 §14.5, DL-027 (3)): the same timeline continues after
            // TelemetryGapDetected{SourceChanged} — closing does not delete, and the race is not split into two timelines.
            _closedByUser[sp] = null;
            double from = closed.State.LastSessionTime;
            ulong heldDropped = TakeHeldSourceChange(closed);
            slot = Resume(closed, gen);
            _current[sp] = slot;
            _sink?.OnTimelineChanged(slot.State, TimelineChange.Resumed);
            var gap = GapDraft(GapReason.SourceChanged, from, draft.Header.SessionTime, heldDropped, 0, 0, gen, space, slot.State.Timeline.RaceKey.SessionNum);
            ApplyEvent(slot, in gap);
            _synthetic++;
            FlushPending(slot, space, gen);
            return slot;
        }
        if (space == HistorySpace.Demo)
        {
            slot = Open(space, RaceKey.Demo, gen, draft.Header.SessionTime);
        }
        else if (space == HistorySpace.IracingReplay && _current[(int)HistorySpace.Live] is { } live && live.Generation == gen)
        {
            slot = ReplaySlotFor(live, draft.Header.SessionNum, gen, draft.Header.SessionTime);
            return slot;
        }
        if (slot is null) return null;
        _current[sp] = slot;
        _sink?.OnTimelineChanged(slot.State, TimelineChange.Opened);
        FlushPending(slot, space, gen);
        return slot;
    }

    /// <summary>The replay timeline must follow the live race being replayed (05 §9.4); switch when the live race changed.</summary>
    private Slot? SyncReplaySlot(Slot current, in RaceEventDraft draft)
    {
        if (draft.Kind == RaceEventKind.RaceSessionStarted) return null;
        if (_current[(int)HistorySpace.Live] is not { } live || live.Generation != current.Generation) return null;
        var want = RaceKey.IracingReplay(live.State.Timeline.RaceKey.SubSessionId, draft.Header.SessionNum);
        if (current.State.Timeline.RaceKey == want) return null;
        return ReplaySlotFor(live, draft.Header.SessionNum, current.Generation, draft.Header.SessionTime);
    }

    private Slot ReplaySlotFor(Slot live, int sessionNum, long gen, double sessionTime)
    {
        const int sp = (int)HistorySpace.IracingReplay;
        var key = RaceKey.IracingReplay(live.State.Timeline.RaceKey.SubSessionId, sessionNum);
        var cur = _current[sp];
        if (cur is not null && cur.State.Timeline.RaceKey == key && cur.Generation == gen) return cur;
        if (cur is not null) Close(cur, endSession: false, SessionEndReason.Unknown, TimelineCloseCause.Replay);

        Slot? slot = null;
        for (int i = _slots.Count - 1; i >= 0 && slot is null; i--)
        {
            var s = _slots[i];
            if (!s.Dormant && s.Space == HistorySpace.IracingReplay && s.Generation == gen && s.State.Timeline.RaceKey == key) slot = Reopen(s);
        }
        var change = TimelineChange.Reopened;
        if (slot is null)
        {
            slot = Open(HistorySpace.IracingReplay, key, gen, sessionTime);
            change = TimelineChange.Opened;
            SeedReplay(slot, live.State, gen, sessionNum);
        }
        _current[sp] = slot;
        _sink?.OnTimelineChanged(slot.State, change);
        FlushPending(slot, HistorySpace.IracingReplay, gen);
        return slot;
    }

    /// <summary>
    /// A replay timeline starts with the live race's session and current slot holders, so replay events about a CarIdx
    /// resolve to entries (identity is not re-sent while watching a replay). Copies of identity only; memory only.
    /// </summary>
    private void SeedReplay(Slot slot, RaceHistoryState live, long gen, int sessionNum)
    {
        var source = new RaceEventSource(gen, 0, 0, HistorySpace.IracingReplay, ReplayMode.Replay);
        double t0 = double.IsFinite(live.Timeline.CoverageStartSessionTime) ? live.Timeline.CoverageStartSessionTime : 0;
        if (live.Session is { } session)
        {
            double ts = double.IsFinite(session.StartedSessionTime) ? session.StartedSessionTime : t0;
            var start = RaceEventDraft.Create(RaceEventKind.RaceSessionStarted, ts, sessionNum, -1, -1, ValueOrigin.Observed,
                EventQuality.None, session.Start, session.Names, source);
            ApplyEvent(slot, in start);
            _synthetic++;
        }
        var map = live.EntryIdByCarIdx;
        for (int carIdx = 0; carIdx < map.Length; carIdx++)
        {
            int id = map[carIdx];
            if (id < 0) continue;
            var en = live.Entries[id];
            var identity = en.Identity with { CarIdx = carIdx };
            double t = double.IsFinite(en.FirstSeenSessionTime) ? en.FirstSeenSessionTime : t0;
            var reg = RaceEventDraft.Create(RaceEventKind.EntryRegistered, t, sessionNum, -1, carIdx, ValueOrigin.Observed,
                EventQuality.None, new EntryRegisteredPayload
                {
                    TeamId = identity.TeamId, UserId = identity.Driver?.UserId ?? 0, ClassId = identity.ClassId, CarId = identity.CarId,
                    SessionInfoVersion = identity.SessionInfoVersion, KeyKind = identity.Key.Kind,
                    IsAi = identity.IsAi, IsPaceCar = identity.IsPaceCar, IsSpectator = identity.IsSpectator,
                }, identity, source);
            ApplyEvent(slot, in reg);
            _synthetic++;
        }
        // The seed is identity, not replayed frames: the horizon starts with the first replay frame.
        slot.Horizon = double.NaN;
        slot.HasHorizon = false;
    }

    private void NoteReplayWatched(long gen)
    {
        var live = _current[(int)HistorySpace.Live];
        if (live is null || live.Generation != gen || live.InReplay) return;
        live.InReplay = true;
        live.ReplayFrom = live.State.LastSessionTime;
    }

    private Slot Open(HistorySpace space, RaceKey key, long gen, double sessionTime)
    {
        var info = new TimelineInfo
        {
            TimelineId = _newTimelineId(),
            RaceKey = key,
            SourceGeneration = gen,
            Status = TimelineStatus.Active,
            ContinuityNotGuaranteed = space == HistorySpace.Live && key.SubSessionId == 0,
            CoverageStartSessionTime = sessionTime,
        };
        var empty = RaceHistoryState.Empty(info);
        if (NewTimelineRuntime is { } runtime) empty = empty with { Runtime = runtime(space) };
        var slot = new Slot(empty, space, gen);
        _slots.Add(slot);
        Changed(slot);
        return slot;
    }

    private Slot Adopt(Slot slot, long gen)
    {
        slot.Dormant = false;
        slot.MoveTo(gen);
        var st = slot.State;
        SetState(slot, st with
        {
            Timeline = st.Timeline with { Status = TimelineStatus.Active, IncompleteReason = IncompleteReason.None, SourceGeneration = gen },
            Runtime = st.Runtime with { Recovered = true },
        });
        return slot;
    }

    /// <summary>A closed timeline of this process continues in <paramref name="gen"/> (06 §14.5, DL-031 (а)).</summary>
    private Slot Resume(Slot slot, long gen)
    {
        slot.MoveTo(gen);
        var st = slot.State;
        SetState(slot, st with
        {
            Timeline = st.Timeline with { Status = TimelineStatus.Active, IncompleteReason = IncompleteReason.None, SourceGeneration = gen },
        });
        return slot;
    }

    private Slot Reopen(Slot slot)
    {
        if (slot.State.Timeline.Status != TimelineStatus.Active)
            SetState(slot, slot.State with { Timeline = slot.State.Timeline with { Status = TimelineStatus.Active } });
        return slot;
    }

    private void Close(Slot s, bool endSession, SessionEndReason reason, TimelineCloseCause cause)
    {
        if (!s.Dormant)
        {
            // A source change keeps the held end of its generation for a continuation (DL-043 (в)); the session ends at
            // the last frame of that generation, so the journal's last session time is where a continuation starts (F1).
            // Any other close applies it now with an unknown end.
            double t = double.IsFinite(s.State.LastSessionTime) ? s.State.LastSessionTime : 0;
            double heldFrom = HeldSourceChangeFrom(s);
            if (cause == TimelineCloseCause.SourceChanged && double.IsFinite(heldFrom) && heldFrom > t) t = heldFrom;
            FlushOpenGaps(s, double.NaN);
            if (cause != TimelineCloseCause.SourceChanged) ReleaseHeldSourceChange(s);
            if (endSession && (s.State.Session is null || double.IsNaN(s.State.Session.EndedSessionTime)))
            {
                var ended = RaceEventDraft.Create(RaceEventKind.RaceSessionEnded, t, s.State.Timeline.RaceKey.SessionNum, -1, -1,
                    ValueOrigin.Computed, EventQuality.None,
                    new SessionEndedPayload { SubSessionId = s.State.Timeline.RaceKey.SubSessionId, Reason = reason });
                ApplyEvent(s, in ended);
                _synthetic++;
            }
        }
        SetState(s, s.State with { Timeline = s.State.Timeline with { Status = TimelineStatus.Closed } });
        _sink?.OnTimelineChanged(s.State, TimelineChange.Closed);
        _sink?.OnTimelineClosed(s.State, cause);
    }

    private void Pend(HistorySpace space, in RaceEventDraft draft)
    {
        int sp = (int)space;
        var q = _pending[sp];
        if (q.Count < PendingLimitPerSpace)
        {
            q.Enqueue(draft);
            return;
        }
        // Not silent (05 §7.4): becomes a gap of the timeline that opens next.
        ref var loss = ref _pendingLoss[sp];
        double t = draft.Header.SessionTime;
        uint seq = draft.Header.ExtractorSeq;
        if (loss.Count == 0)
            loss = new PendingLoss(1, t, t, seq, seq, draft.Source.SourceGeneration, draft.Header.SessionNum);
        else
            loss = loss with
            {
                Count = loss.Count + 1,
                FromTime = Math.Min(loss.FromTime, t), ToTime = Math.Max(loss.ToTime, t),
                FromSeq = Math.Min(loss.FromSeq, seq), ToSeq = Math.Max(loss.ToSeq, seq),
            };
        _pendingDropped++;
    }

    private double FirstPendingTime(HistorySpace space, long gen, double fallback)
    {
        double first = fallback;
        foreach (var d in _pending[(int)space])
        {
            double t = d.Header.SessionTime;
            if (d.Source.SourceGeneration == gen && double.IsFinite(t) && (double.IsNaN(first) || t < first)) first = t;
        }
        return first;
    }

    private void FlushPending(Slot slot, HistorySpace space, long gen)
    {
        int sp = (int)space;
        var q = _pending[sp];
        while (q.Count > 0)
        {
            var d = q.Dequeue();
            if (d.Source.SourceGeneration != gen)
            {
                _orphaned++;
                continue;
            }
            ApplyDraft(slot, in d);
        }
        ref var loss = ref _pendingLoss[sp];
        if (loss.Count > 0)
        {
            var gap = GapDraft(GapReason.Unknown, loss.FromTime, loss.ToTime, loss.Count, loss.FromSeq, loss.ToSeq, gen, space, loss.SessionNum);
            loss = default;
            ApplyEvent(slot, in gap);
            _synthetic++;
        }
    }

    private void ApplyDraft(Slot slot, in RaceEventDraft draft)
    {
        double t = draft.Header.SessionTime;
        // DL-048: TelemetryService writes ReplayNotLive with the exact viewing window (05 §5, §9.4). It replaces the gap this
        // router would make from replay-frame events, so the watch is one gap, not two; the router's own gap stays the
        // fallback when no such gap comes (the source ended or switched during the watch).
        if (slot.InReplay && slot.Space == HistorySpace.Live && draft.Kind == RaceEventKind.TelemetryGapDetected
            && draft.PayloadAs<TelemetryGapPayload>().Reason == GapReason.ReplayNotLive)
            slot.InReplay = false;
        FlushOpenGaps(slot, t);

        if (slot.Space != HistorySpace.Live)
        {
            int epoch = draft.Source.PlaybackEpoch;
            if (!slot.EpochKnown)
            {
                slot.Epoch = epoch;
                slot.EpochKnown = true;
            }
            else if (epoch != slot.Epoch)
            {
                slot.Epoch = epoch;
                slot.Suppressing = slot.HasHorizon;
            }
            if (slot.Suppressing)
            {
                // 05 §9.2 p.4: until the playback passes the horizon, what it re-extracts is already in the timeline.
                double end = t;
                if (draft.Kind == RaceEventKind.TelemetryGapDetected)
                {
                    var g = draft.PayloadAs<TelemetryGapPayload>();
                    if (double.IsFinite(g.ToSessionTime)) end = g.ToSessionTime;
                }
                if (end <= slot.Horizon)
                {
                    _suppressed++;
                    return;
                }
                slot.Suppressing = false;
            }
        }
        ApplyEvent(slot, in draft);
    }

    /// <summary>Gaps waiting on this timeline: the end of an iRacing replay watch (05 §9.4) and a history restart (05 §13).</summary>
    private void FlushOpenGaps(Slot slot, double to)
    {
        if (slot.InReplay && slot.Space == HistorySpace.Live)
        {
            slot.InReplay = false;
            var gap = GapDraft(GapReason.ReplayNotLive, slot.ReplayFrom, to, 0, 0, 0, slot.Generation, slot.Space,
                slot.State.Timeline.RaceKey.SessionNum);
            ApplyEvent(slot, in gap);
            _synthetic++;
        }
        if (slot.PendingRestart is { } r)
        {
            slot.PendingRestart = null;
            var gap = GapDraft(GapReason.HistoryRestart, r.From, to, r.Dropped, r.FromSeq, r.ToSeq, slot.Generation, slot.Space,
                slot.State.Timeline.RaceKey.SessionNum);
            ApplyEvent(slot, in gap);
            _synthetic++;
        }
    }

    /// <summary>
    /// The end of a source generation (05 §3.3, §7.5: <c>TelemetryGapDetected{SourceChanged}</c> from the last transferred
    /// frame, end unknown) on an online Live timeline is held, not applied: the same race may continue the timeline in a
    /// later generation (DL-031 (а)), and then this gap gets its end there — one <c>SourceChanged</c> gap from the last
    /// session time of the journal to the first new frame, the first event of the continuation (DL-043 (в), 06 §14.5).
    /// Applied at once with an unknown end, it would have the natural key (reason, from) of that continuation gap, which
    /// would then be a duplicate (05 §7.3). The held end is applied with an unknown end when the timeline is closed for
    /// any other cause (<see cref="Close"/>) or the stream ends while it is still open (<see cref="FlushOpenGapsAtEnd"/>).
    /// Offline timelines never continue after a source change (DL-031 (б)): theirs is applied as before.
    /// </summary>
    private static bool TryHoldSourceChange(Slot slot, in RaceEventDraft draft)
    {
        if (draft.Kind != RaceEventKind.TelemetryGapDetected || slot.Space != HistorySpace.Live || slot.Dormant) return false;
        if (slot.State.Timeline.RaceKey.SubSessionId <= 0 || draft.Source.SourceGeneration != slot.Generation) return false;
        if (slot.State.Timeline.Status != TimelineStatus.Active) return false;
        if (slot.HeldSourceChange is not null) return false; // one end per generation; a second one is applied as it is
        var p = draft.PayloadAs<TelemetryGapPayload>();
        if (p.Reason != GapReason.SourceChanged || !double.IsNaN(p.ToSessionTime)) return false;
        slot.HeldSourceChange = draft;
        return true;
    }

    /// <summary>Takes the held end of a generation for the continuation gap; returns its lost-event count.</summary>
    private static ulong TakeHeldSourceChange(Slot slot)
    {
        if (slot.HeldSourceChange is not { } h) return 0;
        slot.HeldSourceChange = null;
        return h.PayloadAs<TelemetryGapPayload>().Dropped;
    }

    /// <summary>Session time where the held end of a generation starts; NaN when none is held.</summary>
    private static double HeldSourceChangeFrom(Slot slot) =>
        slot.HeldSourceChange is { } h ? h.PayloadAs<TelemetryGapPayload>().FromSessionTime : double.NaN;

    /// <summary>Applies the held end of a generation as it came: <c>SourceChanged</c> with an unknown end.</summary>
    private void ReleaseHeldSourceChange(Slot slot)
    {
        if (slot.HeldSourceChange is not { } h) return;
        slot.HeldSourceChange = null;
        ApplyEvent(slot, in h);
    }

    private static RaceEventDraft GapDraft(GapReason reason, double from, double to, ulong dropped, uint fromSeq, uint toSeq,
        long gen, HistorySpace space, int sessionNum)
    {
        if (double.IsFinite(from) && double.IsFinite(to) && to < from) to = from;
        double t = double.IsFinite(from) ? from : double.IsFinite(to) ? to : 0;
        var payload = new TelemetryGapPayload
        {
            Reason = reason, FromSessionTime = from, ToSessionTime = to, Dropped = dropped,
            FromExtractorSeq = fromSeq, ToExtractorSeq = toSeq, SourceGeneration = gen,
        };
        var replay = space == HistorySpace.IracingReplay ? ReplayMode.Replay : ReplayMode.NotReplay;
        return RaceEventDraft.Create(RaceEventKind.TelemetryGapDetected, t, sessionNum, -1, -1, ValueOrigin.Computed,
            EventQuality.None, in payload, null, new RaceEventSource(gen, 0, 0, space == HistorySpace.IracingReplay ? HistorySpace.Live : space, replay));
    }

    /// <summary>Assigns the next Seq of the timeline and folds the event (05 §7.2). A duplicate does not consume a Seq.</summary>
    private void ApplyEvent(Slot slot, in RaceEventDraft draft)
    {
        var st = slot.State;
        long seq = st.LastSeq + 1;
        var e = RaceEvent.FromDraft(in draft, seq);
        var next = RaceReducer.Apply(st, in e);
        bool applied = next.LastSeq == seq;
        if (applied && e.Kind == RaceEventKind.ManualObservationAdded)
        {
            // 06 §14.2: Pending while the journal is written (HIST-06 makes it Durable after the writer confirms); Failed when
            // recording is wanted but the disk refused; MemoryOnly when recording is off or the space is never written.
            var rt = next.Runtime;
            var durability = rt.Recording == RecordingState.Recording ? DurabilityState.Pending
                : rt.Recording == RecordingState.MemoryOnly && rt.MemoryOnlyReason != MemoryOnlyReason.NotLiveSpace ? DurabilityState.Failed
                : DurabilityState.MemoryOnly;
            var id = e.PayloadAs<ObservationAddedPayload>().ObservationId;
            next = next with { Runtime = rt with { ObservationDurability = rt.ObservationDurability.SetItem(id, durability) } };
        }
        SetState(slot, next);
        double t = draft.Header.SessionTime;
        if (!slot.HasHorizon || t > slot.Horizon) slot.Horizon = t;
        slot.HasHorizon = true;
        if (applied)
        {
            _applied++;
            if (slot.Space != HistorySpace.IracingReplay && !slot.Dormant) SetPrimary(slot);
            _sink?.OnApplied(slot.State, in e);
        }
        else
        {
            _duplicates++;
        }
    }

    private void SetState(Slot slot, RaceHistoryState state)
    {
        slot.State = state;
        Changed(slot);
    }

    private void SetPrimary(Slot slot)
    {
        _primary = slot;
        Volatile.Write(ref _latestPrimary, slot.State);
    }

    private void Changed(Slot slot)
    {
        _changeCount++;
        if (_primary == slot) Volatile.Write(ref _latestPrimary, slot.State);
    }

    private static int ObservationEntry(RaceHistoryState s, Guid id) =>
        s.Observations.TryGetValue(id, out var o) && o.EntryId >= 0 ? o.EntryId : -1;

    private readonly record struct RestartGap(double From, ulong Dropped, uint FromSeq, uint ToSeq);

    private readonly record struct PendingLoss(ulong Count, double FromTime, double ToTime, uint FromSeq, uint ToSeq, long Generation, int SessionNum);

    private sealed class Slot
    {
        public Slot(RaceHistoryState state, HistorySpace space, long generation)
        {
            State = state;
            Space = space;
            Generation = generation;
        }

        public RaceHistoryState State;
        public readonly HistorySpace Space;
        public long Generation;
        /// <summary>Earlier generations this timeline held before it continued in <see cref="Generation"/> (DL-031 (а)).</summary>
        private List<long>? _earlier;

        /// <summary>The timeline held <paramref name="gen"/> (now or before it continued in a newer one).</summary>
        public bool Hosted(long gen) => Generation == gen || (_earlier is not null && _earlier.Contains(gen));

        public void MoveTo(long gen)
        {
            if (Generation == gen) return;
            if (Generation != long.MinValue) (_earlier ??= new List<long>()).Add(Generation);
            Generation = gen;
        }

        /// <summary>Restored from the journal, its race not seen yet (06 §14.4).</summary>
        public bool Dormant;
        public int Epoch;
        public bool EpochKnown;
        public bool Suppressing;
        public double Horizon = double.NaN;
        public bool HasHorizon;
        /// <summary>Live only: an iRacing replay is being watched since <see cref="ReplayFrom"/> (05 §9.4).</summary>
        public bool InReplay;
        public double ReplayFrom = double.NaN;
        public RestartGap? PendingRestart;
        /// <summary>Online Live only: the end of this timeline's generation, held for a continuation (DL-043 (в)).</summary>
        public RaceEventDraft? HeldSourceChange;
    }
}
