using System.Collections.Immutable;
using ApexHUD.Core.RaceControl.Contracts;

namespace ApexHUD.Core.RaceControl.History.Reducers;

/// <summary>
/// The history fold (05 §6.2): <c>Apply(state, event) → state</c>. A pure deterministic function: it reads only its two
/// arguments — no system time, no randomness, no IO, no static mutable state — and never mutates its input.
/// The state at time T is the fold of all events up to T (05 §1 p.5), so rewind, recovery and tests rebuild it the same way.
/// <para>
/// Idempotency (05 §7.3): an event whose natural key (05 §4.2) is already in the projection is a duplicate. It changes
/// nothing but <see cref="HistoryCounters.DuplicatesSkipped"/>; in particular <see cref="RaceHistoryState.LastSeq"/> stays,
/// so the caller (HIST-03) knows not to journal it and may reuse the Seq it offered (Seq stays continuous, 05 §7.2).
/// An event whose <c>Seq</c> was already applied (<c>0 &lt; Seq ≤ LastSeq</c>) is a duplicate too: that covers the kinds
/// whose natural key contains <c>Seq</c>. Contracts v1 keep no set of applied keys, so a duplicate is recognised from the
/// projection itself (rules per kind in the sub-reducers).
/// </para>
/// <para>
/// Identity (05 §3): <c>CarIdx</c> is never an identity. An event about an entry carries <c>EntryId</c>, or the reducer
/// resolves the slot through <see cref="RaceHistoryState.EntryIdByCarIdx"/> at the moment of the event. <c>OwnEntryId</c>
/// changes only through <c>OwnEntryAssigned</c>; no event carries the camera (05 §3.2).
/// </para>
/// </summary>
public static class RaceReducer
{
    /// <summary>
    /// Applies one event (05 §6.2) and returns the new state; <paramref name="state"/> is not modified. An applied event
    /// moves <c>LastSeq</c>, <c>LastSessionTime</c> and <c>EventsApplied</c>, even when it has no projection here; a
    /// duplicate moves only <c>DuplicatesSkipped</c>; a newer schema version only <c>UnknownSkipped</c>.
    /// </summary>
    public static RaceHistoryState Apply(RaceHistoryState state, in RaceEvent e)
    {
        ArgumentNullException.ThrowIfNull(state);
        var h = e.Header;

        // 06 §14.3: an unknown (newer) schema version is skipped and counted; it never reaches a projection.
        if (h.SchemaVersion == 0 || h.SchemaVersion > RaceEventCatalog.CurrentSchemaVersion)
            return state with { Counters = state.Counters with { UnknownSkipped = state.Counters.UnknownSkipped + 1 } };

        if (h.Seq > 0 && h.Seq <= state.LastSeq) return Duplicate(state);

        RaceHistoryState? next = h.Kind switch
        {
            RaceEventKind.RaceSessionStarted => FlagReducer.SessionStarted(state, in e),
            RaceEventKind.RaceSessionEnded => FlagReducer.SessionEnded(state, in e),
            RaceEventKind.RaceFlagChanged => FlagReducer.RaceFlagChanged(state, in e),
            RaceEventKind.EntryRegistered => IdentityReducer.EntryRegistered(state, in e),
            RaceEventKind.EntryIdentityChanged => IdentityReducer.EntryIdentityChanged(state, in e),
            RaceEventKind.DriverChanged => IdentityReducer.DriverChanged(state, in e),
            RaceEventKind.OwnEntryAssigned => IdentityReducer.OwnEntryAssigned(state, in e),
            RaceEventKind.WatchlistChanged => IdentityReducer.WatchlistChanged(state, in e),
            RaceEventKind.LapCompleted => LapReducer.LapCompleted(state, in e),
            RaceEventKind.ResultsSnapshotObserved => LapReducer.ResultsSnapshotObserved(state, in e),
            RaceEventKind.PitEntered => PitReducer.PitEntered(state, in e),
            RaceEventKind.PitStallReached => PitReducer.PitStallReached(state, in e),
            RaceEventKind.PitStallLeft => PitReducer.PitStallLeft(state, in e),
            RaceEventKind.PitExited => PitReducer.PitExited(state, in e),
            RaceEventKind.PitVisitCompleted => PitReducer.PitVisitCompleted(state, in e),
            RaceEventKind.RefuelObserved => PitReducer.RefuelObserved(state, in e),
            RaceEventKind.OwnPitServiceObserved => PitReducer.OwnPitServiceObserved(state, in e),
            RaceEventKind.TelemetryGapDetected => GapReducer.TelemetryGapDetected(state, in e),
            RaceEventKind.ManualObservationAdded => ObservationReducer.Added(state, in e),
            RaceEventKind.ManualObservationCorrected => ObservationReducer.Corrected(state, in e),
            RaceEventKind.ManualObservationRetracted => ObservationReducer.Retracted(state, in e),
            RaceEventKind.ManualObservationReinstated => ObservationReducer.Reinstated(state, in e),
            // Not projected by the history: CarFlagChanged and StrategySnapshotRecorded are Advanced (CORE-02). They are
            // applied (journaled, counted) without a projection.
            RaceEventKind.CarFlagChanged or RaceEventKind.StrategySnapshotRecorded => state,
            _ => throw new ArgumentOutOfRangeException(nameof(e), h.Kind, "kind not in the catalog"),
        };

        if (next is null) return Duplicate(state);

        // Derived projections (HIST-02): visit binding of marks and tyre history of every entry the event changed and of
        // the entry an observation event is about.
        bool observation = ObservationReducer.IsObservationKind(h.Kind);
        next = TireReducer.Derive(state, next, observation ? ObservationReducer.EntryOfEvent(next, in e) : -1, observation);

        return next with
        {
            LastSeq = Math.Max(next.LastSeq, h.Seq),
            LastSessionTime = MaxTime(next.LastSessionTime, h.SessionTime),
            Counters = next.Counters with { EventsApplied = next.Counters.EventsApplied + 1 },
        };
    }

    /// <summary>Folds <paramref name="events"/> in order onto <paramref name="state"/>.</summary>
    public static RaceHistoryState ApplyAll(RaceHistoryState state, IEnumerable<RaceEvent> events)
    {
        ArgumentNullException.ThrowIfNull(events);
        foreach (var e in events) state = Apply(state, in e);
        return state;
    }

    /// <summary>
    /// Entry an event is about: its <c>EntryId</c> when that is a known entry, else the current holder of its
    /// <c>CarIdx</c> slot (06 §5.2), else −1.
    /// </summary>
    public static int ResolveEntryId(RaceHistoryState state, int entryId, int carIdx)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (entryId >= 0) return entryId < state.Entries.Length ? entryId : -1;
        if (carIdx >= 0 && carIdx < state.EntryIdByCarIdx.Length) return state.EntryIdByCarIdx[carIdx];
        return -1;
    }

    /// <summary>True while the stint has neither an end nor an "end unknown" mark (06 §5.1).</summary>
    public static bool IsOpen(StintRecord stint) => StintReducer.IsOpen(stint);

    /// <summary>True while the visit is neither completed nor closed with "end unknown".</summary>
    public static bool IsOpen(PitVisit visit) => PitReducer.IsOpen(visit);

    private static RaceHistoryState Duplicate(RaceHistoryState s) =>
        s with { Counters = s.Counters with { DuplicatesSkipped = s.Counters.DuplicatesSkipped + 1 } };

    internal static double MaxTime(double a, double b) => double.IsNaN(a) ? b : double.IsNaN(b) ? a : Math.Max(a, b);
}

/// <summary>Shared helpers of the reducers. Pure functions over immutable values.</summary>
internal static class ReducerCommon
{
    /// <summary>Puts <paramref name="entry"/> back into the state and moves its "last seen" to <paramref name="time"/>.</summary>
    public static RaceHistoryState Put(RaceHistoryState s, EntryHistory entry, double time)
    {
        var seen = RaceReducer.MaxTime(entry.LastSeenSessionTime, time);
        if (!seen.Equals(entry.LastSeenSessionTime)) entry = entry with { LastSeenSessionTime = seen };
        return s with { Entries = s.Entries.SetItem(entry.EntryId, entry) };
    }

    /// <summary>The entry an event header points at, or null (05 §3.1: through the slot map, never by CarIdx alone).</summary>
    public static EntryHistory? EntryOf(RaceHistoryState s, in RaceEventHeader h)
    {
        int id = RaceReducer.ResolveEntryId(s, h.EntryId, h.CarIdx);
        return id >= 0 ? s.Entries[id] : null;
    }

    public static RaceHistoryState Log(RaceHistoryState s, in RaceEventHeader h, int entryId, int visitNumber) =>
        s with { EventLog = s.EventLog.Add(new EventLogEntry(h.Seq, h.Kind, h.SessionTime, entryId, visitNumber, Guid.Empty)) };

    /// <summary>Lap number of the last lap of the entry, or the coverage start lap when none (−1 unknown).</summary>
    public static int LastLapNumber(EntryHistory en) => en.Laps.IsEmpty ? en.Coverage.StartLap : en.Laps[^1].LapNumber;

    /// <summary>
    /// <c>+0.0</c> and <c>−0.0</c> are the same moment, NaN equals NaN — the comparison of time components of natural
    /// keys (RaceEventKeys.TimeBits).
    /// </summary>
    public static bool SameTime(double a, double b) => a == b || (double.IsNaN(a) && double.IsNaN(b));
}
