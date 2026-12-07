using System.Collections.Immutable;
using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.RaceControl.History;
using ApexHUD.Core.RaceControl.History.Reducers;
using Xunit;

namespace ApexHUD.Tests.RaceControl.History;

/// <summary>
/// HIST-02: Pit Wall marks with correction and undo (04 §6.1–6.2, 05 §6.3, 06 §5.1, 06 §14.2; T-HIST-05, SC-08).
/// Oracles: literals of the event scripts below and invariants (12 §3 в) — undo is the inverse event, events are never
/// deleted, and the projections after <c>Retracted</c> equal the projections before <c>Added</c> except the audit trail.
/// Identities and ids are synthetic.
/// </summary>
public class ObservationTests
{
    internal static readonly Guid M1 = new("0bbe0000-0000-4000-8000-000000000001");
    internal static readonly Guid M2 = new("0bbe0000-0000-4000-8000-000000000002");
    internal static readonly Guid M3 = new("0bbe0000-0000-4000-8000-000000000003");
    private static readonly DateTime Created = new(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);

    // ================================================================ T-HIST-05: Added, Corrected, Retracted, Reinstated

    [Fact]
    [Trait("Test", "T-HIST-05")]
    public void Added_projects_the_observation_binds_it_to_the_visit_and_logs_it()
    {
        var s = TyreRace.Build(12, 10);                                 // visit 1 after lap 10
        var add = PitWall.Add(s, M1, 0, 1, PitWall.Four, 1200, "fresh set");
        var st = s.Fold();

        var o = st.Observations[M1];
        Assert.Equal(0, o.EntryId);
        Assert.Equal(1, o.VisitNumber);
        Assert.Equal(PitWall.Four, o.Marks);
        Assert.Equal("fresh set", o.Note);
        Assert.Equal(Created, o.CreatedUtc);
        Assert.Equal(DateTimeKind.Utc, o.CreatedUtc.Kind);
        Assert.Equal(1200, o.CreatedSessionTime);
        Assert.False(o.Retracted);
        var rev = Assert.Single(o.Revisions);
        Assert.Equal(new ObservationRevision(add.Seq, ObservationRevisionKind.Added, PitWall.Four, "fresh set", 1200), rev);

        Assert.Equal(new[] { M1 }, st.Entries[0].Visits[0].ObservationIds);
        var log = st.EventLog[^1];
        Assert.Equal(new EventLogEntry(add.Seq, RaceEventKind.ManualObservationAdded, 1200, 0, 1, M1), log);
    }

    [Fact]
    [Trait("Test", "T-HIST-05")]
    public void Corrected_replaces_marks_and_note_and_appends_to_the_audit_trail()
    {
        var s = TyreRace.Build(12, 10);
        var add = PitWall.Add(s, M1, 0, 1, PitWall.Four, 1200, "first");
        var fix = PitWall.Correct(s, M1, PitWall.NotChanged, 1210, "second");
        var o = s.Fold().Observations[M1];

        Assert.Equal(PitWall.NotChanged, o.Marks);
        Assert.Equal("second", o.Note);
        Assert.Equal(1200, o.CreatedSessionTime);                       // creation is not rewritten
        Assert.Equal(new[] { add.Seq, fix.Seq }, o.Revisions.Select(r => r.Seq));
        Assert.Equal(new[] { ObservationRevisionKind.Added, ObservationRevisionKind.Corrected }, o.Revisions.Select(r => r.Kind));
        Assert.Equal(PitWall.Four, o.Revisions[0].Marks);               // the old marks stay in the audit trail
        Assert.Equal("first", o.Revisions[0].Note);
    }

    [Fact]
    [Trait("Test", "T-HIST-05")]
    public void Retracted_and_Reinstated_toggle_the_mark_without_deleting_anything()
    {
        var s = TyreRace.Build(12, 10);
        PitWall.Add(s, M1, 0, 1, PitWall.Four, 1200);
        PitWall.Retract(s, M1, 1201);
        var retracted = s.Fold();
        PitWall.Reinstate(s, M1, 1202);
        var reinstated = s.Fold();

        var o = retracted.Observations[M1];                             // still there: events are not deleted
        Assert.True(o.Retracted);
        Assert.Equal(2, o.Revisions.Count);
        Assert.Empty(retracted.Entries[0].Visits[0].ObservationIds);   // but it no longer marks the visit

        var back = reinstated.Observations[M1];
        Assert.False(back.Retracted);
        Assert.Equal(PitWall.Four, back.Marks);
        Assert.Equal(new[] { ObservationRevisionKind.Added, ObservationRevisionKind.Retracted, ObservationRevisionKind.Reinstated },
            back.Revisions.Select(r => r.Kind));
        Assert.Equal(new[] { M1 }, reinstated.Entries[0].Visits[0].ObservationIds);
        Assert.Equal(3, reinstated.EventLog.Count(l => l.ObservationId == M1));
    }

    // ================================================================ SC-08: undo by the inverse event

    [Fact]
    [Trait("Test", "SC-08")]
    public void SC_08_projections_after_Retracted_equal_those_before_Added_and_Reinstated_restores_Corrected()
    {
        // E8 race (07 §5.4): stops after laps 100 and 128, 141 laps; the 4-tyre mark on visit 1 is known before the test.
        var s = TyreRace.Build(141, 100, 128);
        PitWall.Add(s, M2, 0, 1, PitWall.Four, 14100);
        var beforeAdded = s.Fold();
        PitWall.Add(s, M1, 0, 2, PitWall.Four, 14100, "seen");          // Added
        var afterAdded = s.Fold();
        PitWall.Correct(s, M1, PitWall.Jacked, 14100, "only jacks");    // Corrected
        var afterCorrected = s.Fold();
        PitWall.Retract(s, M1, 14100);                                  // Retracted
        var afterRetracted = s.Fold();
        PitWall.Reinstate(s, M1, 14100);                                // Reinstated
        var afterReinstated = s.Fold();

        // Preconditions: each step changed the projections, so the equalities below are not vacuous.
        Assert.NotEqual(Projection(beforeAdded), Projection(afterAdded));
        Assert.NotEqual(Projection(afterAdded), Projection(afterCorrected));
        Assert.NotEqual(Projection(afterCorrected), Projection(afterRetracted));

        Assert.Equal(Projection(beforeAdded), Projection(afterRetracted));
        Assert.Equal(Projection(afterCorrected), Projection(afterReinstated));
        // The audit trail is what differs: the four events are kept.
        Assert.Equal(4, afterReinstated.Observations[M1].Revisions.Count);
        Assert.NotEqual(CanonicalHash.Compute(beforeAdded), CanonicalHash.Compute(afterRetracted));
    }

    [Fact]
    [Trait("Test", "T-HIST-05")]
    public void Undo_of_a_correction_is_a_correction_with_the_old_marks()
    {
        var s = TyreRace.Build(141, 100, 128);
        PitWall.Add(s, M1, 0, 2, PitWall.Four, 14100, "n");
        var added = s.Fold();
        PitWall.Correct(s, M1, PitWall.NotChanged, 14100, "m");
        var corrected = s.Fold();
        PitWall.Correct(s, M1, PitWall.Four, 14100, "n");               // undo = inverse event
        var undone = s.Fold();

        Assert.NotEqual(Projection(added), Projection(corrected));
        Assert.Equal(Projection(added), Projection(undone));
        Assert.Equal(3, undone.Observations[M1].Revisions.Count);
    }

    // ================================================================ idempotency (05 §7.3, 06 §14.2)

    [Fact]
    [Trait("Test", "T-HIST-05")]
    public void Repeated_Added_is_a_duplicate_and_a_second_recovery_gives_the_same_hash()
    {
        var s = TyreRace.Build(141, 100, 128);
        PitWall.Add(s, M1, 0, 2, PitWall.Four, 14100);
        PitWall.Correct(s, M1, PitWall.Jacked, 14100);
        PitWall.Retract(s, M1, 14100);
        var once = s.Fold();
        var twice = s.Fold();
        Assert.Equal(CanonicalHash.Compute(once), CanonicalHash.Compute(twice));

        // The same Added again (re-delivered with a new Seq): a duplicate, nothing but the counter moves.
        var added = s.Events.First(e => e.Kind == RaceEventKind.ManualObservationAdded);
        var again = RaceReducer.Apply(once, Script.WithSeq(added, once.LastSeq + 1));
        Assert.Equal(once.Counters.DuplicatesSkipped + 1, again.Counters.DuplicatesSkipped);
        Assert.Equal(once.LastSeq, again.LastSeq);
        Assert.Equal(CanonicalHash.Compute(Script.Normalize(once)), CanonicalHash.Compute(Script.Normalize(again)));

        // Every observation event re-applied with its own Seq is a duplicate too.
        foreach (var e in s.Events.Where(e => ObservationKinds.Contains(e.Kind)))
        {
            var dup = RaceReducer.Apply(once, in e);
            Assert.Equal(CanonicalHash.Compute(Script.Normalize(once)), CanonicalHash.Compute(Script.Normalize(dup)));
        }
    }

    [Fact]
    [Trait("Test", "T-HIST-05")]
    public void Unknown_id_inconsistent_marks_and_unresolved_entry_are_applied_but_not_projected()
    {
        var s = TyreRace.Build(12, 10);
        var baseState = s.Fold();
        PitWall.Correct(s, M1, PitWall.Four, 1200);                     // unknown id
        PitWall.Retract(s, M2, 1200);                                   // unknown id
        PitWall.Add(s, M1, 0, 1, new ObservationMarks { Kinds = ObservationKindSet.FourTyres | ObservationKindSet.TyresNotChanged }, 1200);
        PitWall.Add(s, M2, -1, 1, PitWall.Four, 1200);                  // no entry, no slot
        var st = s.Fold();

        Assert.Empty(st.Observations);
        Assert.Equal(baseState.Counters.EventsApplied + 4, st.Counters.EventsApplied);
        Assert.Equal(0, st.Counters.DuplicatesSkipped);
        Assert.Equal(CanonicalHash.Compute(baseState with { LastSeq = 0, Counters = default }),
            CanonicalHash.Compute(st with { LastSeq = 0, Counters = default }));
    }

    [Fact]
    [Trait("Test", "T-HIST-05")]
    public void Marks_do_not_move_the_entry_last_seen_time()
    {
        var s = TyreRace.Build(12, 10);
        double seen = s.Fold().Entries[0].LastSeenSessionTime;
        PitWall.Add(s, M1, 0, 1, PitWall.Four, 5000);
        var st = s.Fold();
        Assert.Equal(seen, st.Entries[0].LastSeenSessionTime);
        Assert.Equal(5000, st.LastSessionTime);                         // the fold clock moves, the entry did not appear
    }

    [Fact]
    [Trait("Test", "T-HIST-05")]
    public void Two_marks_on_one_visit_are_listed_in_order_and_retracting_the_later_one_restores_the_earlier()
    {
        var s = TyreRace.Build(141, 100, 128);
        PitWall.Add(s, M1, 0, 1, PitWall.Four, 14100);
        PitWall.Add(s, M2, 0, 2, PitWall.Jacked, 14100);
        PitWall.Add(s, M3, 0, 2, PitWall.Four, 14100);
        var both = s.Fold();
        Assert.Equal(new[] { M2, M3 }, both.Entries[0].Visits[1].ObservationIds);
        Assert.Equal(TyreChangeOutcome.Changed, both.Entries[0].Tires.Visits[1].FrontLeft);   // the later mark knows more

        PitWall.Retract(s, M3, 14100);
        var one = s.Fold();
        Assert.Equal(new[] { M2 }, one.Entries[0].Visits[1].ObservationIds);
        Assert.Equal(TyreChangeOutcome.PossiblyChanged, one.Entries[0].Tires.Visits[1].FrontLeft);
    }

    private static readonly RaceEventKind[] ObservationKinds =
    {
        RaceEventKind.ManualObservationAdded, RaceEventKind.ManualObservationCorrected,
        RaceEventKind.ManualObservationRetracted, RaceEventKind.ManualObservationReinstated,
    };

    /// <summary>
    /// Canonical hash of the projections without the audit trail (SC-08): the journal position (<c>LastSeq</c>, counters),
    /// the mark lines of the event feed, the audit steps of active observations and retracted observations are dropped.
    /// Everything else — entries, visits, tyres, stints, other feed lines, the fold clock — is compared.
    /// </summary>
    internal static string Projection(RaceHistoryState s)
    {
        var active = ImmutableDictionary<Guid, ManualObservation>.Empty;
        foreach (var kv in s.Observations)
            if (!kv.Value.Retracted) active = active.Add(kv.Key, kv.Value with { Revisions = ImmutableList<ObservationRevision>.Empty });
        return CanonicalHash.Compute(s with
        {
            LastSeq = 0,
            Counters = default,
            EventLog = s.EventLog.RemoveAll(l => l.ObservationId != Guid.Empty),
            Observations = active,
        });
    }
}

/// <summary>Pit Wall events for the history tests (05 §4.2, 05 §6.3). Manual origin; creation time is a fixed UTC literal.</summary>
internal static class PitWall
{
    public static readonly ObservationMarks Four = new() { Kinds = ObservationKindSet.FourTyres };
    public static readonly ObservationMarks Jacked = new() { Kinds = ObservationKindSet.JackedUp };
    public static readonly ObservationMarks NotChanged = new() { Kinds = ObservationKindSet.TyresNotChanged };
    public static readonly ObservationMarks Missed = new() { Kinds = ObservationKindSet.Missed };
    public static readonly ObservationMarks RefuelOnly = new() { Kinds = ObservationKindSet.RefuelSeen };

    public static ObservationMarks Two(TwoTyrePreset preset) => new() { Kinds = ObservationKindSet.TwoTyres, TwoTyres = preset };

    public static RaceEvent Add(Script s, Guid id, int entryId, int visit, ObservationMarks marks, double t, string? note = null) =>
        s.Add(RaceEventKind.ManualObservationAdded, t, entryId, -1,
            new ObservationAddedPayload { ObservationId = id, VisitNumber = visit, Marks = marks, CreatedUtcTicks = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc).Ticks },
            note, EventQuality.None, ValueOrigin.Manual);

    public static RaceEvent Correct(Script s, Guid id, ObservationMarks marks, double t, string? note = null) =>
        s.Add(RaceEventKind.ManualObservationCorrected, t, -1, -1, new ObservationCorrectedPayload { ObservationId = id, Marks = marks },
            note, EventQuality.None, ValueOrigin.Manual);

    public static RaceEvent Retract(Script s, Guid id, double t) =>
        s.Add(RaceEventKind.ManualObservationRetracted, t, -1, -1, new ObservationRefPayload { ObservationId = id }, null, EventQuality.None, ValueOrigin.Manual);

    public static RaceEvent Reinstate(Script s, Guid id, double t) =>
        s.Add(RaceEventKind.ManualObservationReinstated, t, -1, -1, new ObservationRefPayload { ObservationId = id }, null, EventQuality.None, ValueOrigin.Manual);
}

/// <summary>
/// Synthetic race of team A (entry 0, slot 3) for the tyre tests: lap k crosses the line at 100·k s. A stop after lap L:
/// pit entry 100·L + 20, stall 100·L + 30 … + 55, exit 100·L + 70 — the tyres change with L laps completed.
/// </summary>
internal static class TyreRace
{
    public static Script Build(int laps, params int[] stopsAfterLap) => Build(laps, null, stopsAfterLap);

    public static Script Build(int laps, Action<Script, int, int>? afterStop, params int[] stopsAfterLap)
    {
        var s = new Script();
        s.Register(Script.TeamA, 0);
        Continue(s, 1, laps, afterStop, 0, stopsAfterLap);
        return s;
    }

    /// <summary>Laps <paramref name="from"/>…<paramref name="to"/>; visits are numbered after <paramref name="visitsSoFar"/>.</summary>
    public static void Continue(Script s, int from, int to, Action<Script, int, int>? afterStop, int visitsSoFar, params int[] stopsAfterLap)
    {
        int visit = visitsSoFar;
        for (int k = from; k <= to; k++)
        {
            s.Lap(3, k, 100 * k, 100);
            if (Array.IndexOf(stopsAfterLap, k) < 0) continue;
            Stop(s, ++visit, k);
            afterStop?.Invoke(s, visit, k);
        }
    }

    public static void Stop(Script s, int visit, int afterLap)
    {
        double t0 = 100.0 * afterLap;
        s.PitIn(3, visit, t0 + 20, afterLap + 1);
        s.StallIn(3, visit, t0 + 30, afterLap + 1);
        s.StallOut(3, visit, t0 + 55, afterLap + 1, 25);
        s.PitOut(3, visit, t0 + 70, afterLap + 1);
        s.PitDone(3, visit, t0 + 20, t0 + 30, t0 + 55, t0 + 70, afterLap + 1, afterLap + 1);
    }
}
