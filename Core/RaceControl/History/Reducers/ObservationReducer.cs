using System.Collections.Immutable;
using ApexHUD.Core.RaceControl.Contracts;

namespace ApexHUD.Core.RaceControl.History.Reducers;

/// <summary>
/// Pit Wall marks (04 §6.1, 05 §6.3, 06 §5.1 <c>ManualObservation</c>): the projection of
/// <c>ManualObservationAdded / Corrected / Retracted / Reinstated</c>.
/// <list type="bullet">
/// <item>Events are never deleted: undo is the inverse event (05 §6.3 p.3) — <c>Retracted</c> for <c>Added</c>,
/// <c>Corrected</c> with the old marks for <c>Corrected</c>, <c>Reinstated</c> for the redo. Every event is one step of
/// <see cref="ManualObservation.Revisions"/> (the audit trail) and one line of the event feed.</item>
/// <item>A retracted observation stays in <see cref="RaceHistoryState.Observations"/> (audit) but leaves every other
/// projection: it is not in <see cref="PitVisit.ObservationIds"/> and does not count for tyres (TireReducer). So the
/// projections after <c>Retracted</c> equal the projections before <c>Added</c>, except the audit trail (SC-08).</item>
/// <item>Natural keys (05 §4.2): <c>Added</c> — <c>ObservationId</c> (a repeat, e.g. after a second recovery, is a
/// duplicate, 06 §14.2); the other three — (<c>ObservationId</c>, <c>Seq</c>), handled by the Seq rule of RaceReducer.</item>
/// <item>Not projected (applied and counted, but no state change): an empty id, marks that break 10 §5.3, an entry that
/// cannot be resolved, and a correction / retraction / reinstatement of an unknown id. Commands reject all of these
/// (RaceCommand.Validate); only a damaged or foreign journal can carry them.</item>
/// </list>
/// Visit binding is derived: <see cref="SyncVisits"/> rebuilds <see cref="PitVisit.ObservationIds"/> of an entry from the
/// active observations, ordered by the Seq of their <c>Added</c>, so the list never depends on the path of edits.
/// </summary>
internal static class ObservationReducer
{
    public static RaceHistoryState? Added(RaceHistoryState s, in RaceEvent e)
    {
        var h = e.Header;
        var p = e.PayloadAs<ObservationAddedPayload>();
        if (p.ObservationId == Guid.Empty) return s;
        if (s.Observations.ContainsKey(p.ObservationId)) return null;
        if (!p.Marks.IsConsistent || p.VisitNumber < 1) return s;
        int entryId = h.EntryId >= 0 ? h.EntryId : RaceReducer.ResolveEntryId(s, -1, h.CarIdx);
        if (entryId < 0) return s;

        string? note = e.Attachment as string;
        var obs = new ManualObservation
        {
            ObservationId = p.ObservationId,
            EntryId = entryId,
            VisitNumber = p.VisitNumber,
            Marks = p.Marks,
            Note = note,
            CreatedUtc = p.CreatedUtcTicks >= DateTime.MinValue.Ticks && p.CreatedUtcTicks <= DateTime.MaxValue.Ticks
                ? new DateTime(p.CreatedUtcTicks, DateTimeKind.Utc)
                : default,
            CreatedSessionTime = h.SessionTime,
            Retracted = false,
            Revisions = ImmutableList.Create(new ObservationRevision(h.Seq, ObservationRevisionKind.Added, p.Marks, note, h.SessionTime)),
        };
        s = s with { Observations = s.Observations.SetItem(obs.ObservationId, obs) };
        return Log(s, in h, obs);
    }

    public static RaceHistoryState? Corrected(RaceHistoryState s, in RaceEvent e)
    {
        var h = e.Header;
        var p = e.PayloadAs<ObservationCorrectedPayload>();
        if (!s.Observations.TryGetValue(p.ObservationId, out var obs) || !p.Marks.IsConsistent) return s;
        string? note = e.Attachment as string;
        obs = obs with
        {
            Marks = p.Marks,
            Note = note,
            Revisions = obs.Revisions.Add(new ObservationRevision(h.Seq, ObservationRevisionKind.Corrected, p.Marks, note, h.SessionTime)),
        };
        s = s with { Observations = s.Observations.SetItem(obs.ObservationId, obs) };
        return Log(s, in h, obs);
    }

    public static RaceHistoryState? Retracted(RaceHistoryState s, in RaceEvent e) =>
        SetRetracted(s, in e, retracted: true, ObservationRevisionKind.Retracted);

    public static RaceHistoryState? Reinstated(RaceHistoryState s, in RaceEvent e) =>
        SetRetracted(s, in e, retracted: false, ObservationRevisionKind.Reinstated);

    /// <summary>Entry whose projections an observation event may change (its observation's entry), −1 for other kinds.</summary>
    public static int EntryOfEvent(RaceHistoryState s, in RaceEvent e)
    {
        Guid id;
        switch (e.Kind)
        {
            case RaceEventKind.ManualObservationAdded: id = e.PayloadAs<ObservationAddedPayload>().ObservationId; break;
            case RaceEventKind.ManualObservationCorrected: id = e.PayloadAs<ObservationCorrectedPayload>().ObservationId; break;
            case RaceEventKind.ManualObservationRetracted:
            case RaceEventKind.ManualObservationReinstated: id = e.PayloadAs<ObservationRefPayload>().ObservationId; break;
            default: return -1;
        }
        return s.Observations.TryGetValue(id, out var obs) ? obs.EntryId : -1;
    }

    /// <summary>True for the four observation kinds.</summary>
    public static bool IsObservationKind(RaceEventKind kind) => kind is RaceEventKind.ManualObservationAdded
        or RaceEventKind.ManualObservationCorrected or RaceEventKind.ManualObservationRetracted
        or RaceEventKind.ManualObservationReinstated;

    /// <summary>
    /// Active (not retracted) observations of <paramref name="entryId"/>, ordered by the Seq of their <c>Added</c>
    /// (ties by id). Empty when there are none.
    /// </summary>
    public static ImmutableArray<ManualObservation> ActiveOf(RaceHistoryState s, int entryId)
    {
        if (s.Observations.IsEmpty) return ImmutableArray<ManualObservation>.Empty;
        ImmutableArray<ManualObservation>.Builder? list = null;
        foreach (var kv in s.Observations)
        {
            var o = kv.Value;
            if (o.EntryId != entryId || o.Retracted) continue;
            list ??= ImmutableArray.CreateBuilder<ManualObservation>();
            list.Add(o);
        }
        if (list is null) return ImmutableArray<ManualObservation>.Empty;
        list.Sort(static (a, b) =>
        {
            int c = AddedSeq(a).CompareTo(AddedSeq(b));
            return c != 0 ? c : a.ObservationId.CompareTo(b.ObservationId);
        });
        return list.ToImmutable();
    }

    /// <summary>
    /// <see cref="PitVisit.ObservationIds"/> of every visit of <paramref name="en"/> = the ids of the active observations
    /// on it, in <paramref name="active"/> order. Returns <paramref name="en"/> itself when nothing changes.
    /// </summary>
    public static EntryHistory SyncVisits(EntryHistory en, ImmutableArray<ManualObservation> active)
    {
        var visits = en.Visits;
        for (int i = 0; i < visits.Count; i++)
        {
            var v = visits[i];
            int n = 0;
            foreach (var o in active)
                if (o.VisitNumber == v.VisitNumber) n++;

            if (n == v.ObservationIds.Count)
            {
                int k = 0;
                bool same = true;
                foreach (var o in active)
                {
                    if (o.VisitNumber != v.VisitNumber) continue;
                    if (v.ObservationIds[k++] != o.ObservationId) { same = false; break; }
                }
                if (same) continue;
            }

            var ids = ImmutableList<Guid>.Empty;
            if (n > 0)
            {
                var b = ImmutableList.CreateBuilder<Guid>();
                foreach (var o in active)
                    if (o.VisitNumber == v.VisitNumber) b.Add(o.ObservationId);
                ids = b.ToImmutable();
            }
            visits = visits.SetItem(i, v with { ObservationIds = ids });
        }
        return ReferenceEquals(visits, en.Visits) ? en : en with { Visits = visits };
    }

    // ------------------------------------------------------------------ helpers

    private static RaceHistoryState SetRetracted(RaceHistoryState s, in RaceEvent e, bool retracted, ObservationRevisionKind kind)
    {
        var h = e.Header;
        var p = e.PayloadAs<ObservationRefPayload>();
        if (!s.Observations.TryGetValue(p.ObservationId, out var obs)) return s;
        obs = obs with
        {
            Retracted = retracted,
            Revisions = obs.Revisions.Add(new ObservationRevision(h.Seq, kind, obs.Marks, obs.Note, h.SessionTime)),
        };
        s = s with { Observations = s.Observations.SetItem(obs.ObservationId, obs) };
        return Log(s, in h, obs);
    }

    private static long AddedSeq(ManualObservation o) => o.Revisions.IsEmpty ? 0 : o.Revisions[0].Seq;

    private static RaceHistoryState Log(RaceHistoryState s, in RaceEventHeader h, ManualObservation obs) =>
        s with { EventLog = s.EventLog.Add(new EventLogEntry(h.Seq, h.Kind, h.SessionTime, obs.EntryId, obs.VisitNumber, obs.ObservationId)) };
}
