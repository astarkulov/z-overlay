using System.Collections.Immutable;
using System.IO;
using System.Text.RegularExpressions;
using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.RaceControl.History;
using ApexHUD.Core.RaceControl.History.Reducers;
using Xunit;

namespace ApexHUD.Tests.RaceControl.History;

/// <summary>
/// HIST-01: the history fold (05 §6.2, 05 §7.3, 06 §5, 07 §2.3). Expected values are scenario literals worked out by
/// hand from the event scripts below (constant pace: lap k crosses the line at 100·k s) or invariants (12 §3 a, в) —
/// never the output of the reducers. All identities are synthetic.
/// </summary>
public class ReducerTests
{
    // ================================================================ T-HIST-01: idempotency by natural key

    [Fact]
    public void T_HIST_01_every_event_reapplied_with_its_seq_is_a_duplicate()
    {
        var script = Script.RichRace();
        var final = script.Fold();
        Assert.Equal(0, final.Counters.DuplicatesSkipped);

        foreach (var e in script.Events)
        {
            var again = RaceReducer.Apply(final, in e);
            AssertOnlyDuplicateCounted(final, again, e.Kind + " seq " + e.Seq);
        }
    }

    [Fact]
    public void T_HIST_01_every_event_reextracted_with_a_new_seq_is_a_duplicate()
    {
        var script = Script.RichRace();
        var final = script.Fold();
        foreach (var e in script.Events)
        {
            // Natural keys with Seq (05 §4.2: OwnEntryAssigned, WatchlistChanged) are unique per event by definition.
            if (e.Kind is RaceEventKind.OwnEntryAssigned or RaceEventKind.WatchlistChanged) continue;
            var copy = Script.WithSeq(e, final.LastSeq + 1);
            var again = RaceReducer.Apply(final, in copy);
            AssertOnlyDuplicateCounted(final, again, e.Kind + " seq " + e.Seq);
        }
    }

    [Fact]
    public void T_HIST_01_duplicates_interleaved_change_nothing_but_the_counter()
    {
        var script = Script.RichRace();
        var clean = Script.Empty;
        foreach (var e in script.Events) clean = Script.Offer(clean, e);

        var withCopies = Script.Empty;
        int copies = 0;
        foreach (var e in script.Events)
        {
            withCopies = Script.Offer(withCopies, e);
            if (e.Kind is RaceEventKind.OwnEntryAssigned or RaceEventKind.WatchlistChanged) continue;
            withCopies = Script.Offer(withCopies, e);
            copies++;
        }

        // RichRace has 2 Seq-keyed events; every other event got one copy.
        Assert.Equal(script.Events.Count - 2, copies);
        Assert.Equal(copies, withCopies.Counters.DuplicatesSkipped);
        Assert.Equal(clean.Counters.EventsApplied, withCopies.Counters.EventsApplied);
        // Seq stays continuous: a duplicate does not consume one (05 §7.2).
        Assert.Equal(script.Events.Count, withCopies.LastSeq);
        Assert.Equal(Script.Hash(Script.Normalize(clean)), Script.Hash(Script.Normalize(withCopies)));
    }

    // ================================================================ T-HIST-02: best lap time source wins

    [Fact]
    public void T_HIST_02_better_source_replaces_lap_time_worse_or_equal_is_duplicate()
    {
        var s = new Script();
        s.Register(Script.TeamA, 0);                                         // seq 1
        s.Lap(3, 1, 100, 100.0, LapTimeSource.SdkLastLap);                  // seq 2
        s.Lap(3, 2, 200, double.NaN, LapTimeSource.Unknown);                // seq 3
        var afterUnknown = s.Fold();
        s.Lap(3, 2, 200, 100.4, LapTimeSource.CrossingDelta);               // seq 4: better
        var afterDelta = s.Fold();
        s.Lap(3, 2, 200, 100.5, LapTimeSource.SdkLastLap);                  // seq 5: better
        s.Lap(3, 2, 200, 100.4, LapTimeSource.CrossingDelta);               // seq 6: worse → duplicate
        s.Lap(3, 2, 200, 100.5, LapTimeSource.SdkLastLap);                  // seq 7: same → duplicate
        var final = s.Fold();

        var unknownLap = afterUnknown.Entries[0].Laps[1];
        Assert.Equal(LapTimeSource.Unknown, unknownLap.Source);
        Assert.False(unknownLap.Flags.HasFlag(LapFlags.Clean));
        Assert.Equal(0, afterUnknown.Entries[0].Stints[0].CleanLaps);

        Assert.Equal(100.4, afterDelta.Entries[0].Laps[1].LapTime);
        Assert.Equal(LapTimeSource.CrossingDelta, afterDelta.Entries[0].Laps[1].Source);
        Assert.Equal(1, afterDelta.Entries[0].Stints[0].CleanLaps); // lap 2 now clean; lap 1 is the first lap

        var en = final.Entries[0];
        Assert.Equal(2, en.Laps.Count);
        Assert.Equal(100.5, en.Laps[1].LapTime);
        Assert.Equal(LapTimeSource.SdkLastLap, en.Laps[1].Source);
        Assert.Equal(5, en.Laps[1].Seq);
        Assert.Equal(200, en.Laps[1].CrossingTime);
        Assert.Equal(1, en.Stints[0].CleanLaps);
        Assert.Equal(2, en.Stints[0].Laps);
        Assert.Equal(5, final.Counters.EventsApplied);
        Assert.Equal(2, final.Counters.DuplicatesSkipped);
        Assert.Equal(5, final.LastSeq);
    }

    [Fact]
    public void T_HIST_02_worse_source_after_better_one_keeps_the_better_time()
    {
        var s = new Script();
        s.Register(Script.TeamA, 0);
        s.Lap(3, 1, 100, 101.25, LapTimeSource.SdkLastLap);
        s.Lap(3, 1, 100, 101.30, LapTimeSource.CrossingDelta);
        var final = s.Fold();
        Assert.Single(final.Entries[0].Laps);
        Assert.Equal(101.25, final.Entries[0].Laps[0].LapTime);
        Assert.Equal(LapTimeSource.SdkLastLap, final.Entries[0].Laps[0].Source);
        Assert.Equal(1, final.Counters.DuplicatesSkipped);
    }

    // ================================================================ T-HIST-03: stints from visits (AC-M-07)

    [Fact]
    public void T_HIST_03_stints_are_derived_from_visits()
    {
        var final = Script.TwoStints().Fold();
        var en = final.Entries[0];

        // Laps 1..20; lap 11 crosses at 1100 inside the pit lane (entry 1080, exit 1120).
        Assert.Equal(Enumerable.Range(1, 20), en.Laps.Select(l => l.LapNumber));
        Assert.True(en.Laps[10].Flags.HasFlag(LapFlags.PitIn));   // lap 11: window (1000, 1100] contains the entry 1080
        Assert.True(en.Laps[11].Flags.HasFlag(LapFlags.PitOut));  // lap 12: window (1100, 1200] contains the exit 1120
        Assert.True(en.Laps[0].Flags.HasFlag(LapFlags.FirstLap));

        Assert.Equal(2, en.Stints.Count);
        var s1 = en.Stints[0];
        Assert.Equal((1, 0, 0.0, 0), (s1.StintNumber, s1.StartVisit, s1.StartTime, s1.StartLap));
        Assert.Equal((1, 1080.0, 11), (s1.EndVisit, s1.EndTime, s1.EndLap));
        Assert.Equal(11, s1.Laps);      // laps 1..11 (the in-lap 11 belongs to the stint the visit closed)
        Assert.Equal(9, s1.CleanLaps);  // 2..10
        Assert.Equal(CoverageFlags.Full, s1.Coverage);
        Assert.Equal(new[] { 0 }, s1.DriverIds);

        var s2 = en.Stints[1];
        Assert.Equal((2, 1, 1120.0, 12), (s2.StintNumber, s2.StartVisit, s2.StartTime, s2.StartLap));
        Assert.True(RaceReducer.IsOpen(s2));
        Assert.Equal(0, s2.EndVisit);
        Assert.True(double.IsNaN(s2.EndTime));
        Assert.Equal(9, s2.Laps);       // 12..20
        Assert.Equal(8, s2.CleanLaps);  // 13..20

        var v = Assert.Single(en.Visits);
        Assert.Equal(1, v.VisitNumber);
        Assert.Equal((1080.0, 1085.0, 1110.0, 1120.0), (v.EntryTime, v.StallStart, v.StallEnd, v.ExitTime));
        Assert.Equal(40.0, v.LaneSeconds);        // 1120 − 1080
        Assert.Equal(25.0, v.StationarySeconds);
        Assert.Equal(VisitKind.Stop, v.Kind);
        Assert.Equal(VisitEnd.Completed, v.End);
        Assert.Equal((0, 0), (v.DriverBefore, v.DriverAfter));
        Assert.Equal(EntryStatus.Running, en.Status);

        // Invariants (SC-14, 12 §4): Σ stint laps = laps; stints do not overlap; stints = completed visits + 1.
        Assert.Equal(en.Laps.Count, en.Stints.Sum(st => st.Laps));
        Assert.True(s1.EndTime <= s2.StartTime);
        Assert.Equal(en.Visits.Count(x => x.End == VisitEnd.Completed) + 1, en.Stints.Count);
        Assert.All(en.Laps, l => Assert.Equal(l.CrossingTime < 1120 ? 1 : 2, l.StintNumber));
    }

    [Fact]
    public void T_HIST_03_double_stint_with_driver_change_bound_to_visit()
    {
        // SC-05 / SC-07 at reducer level: visit 2 with a driver change that SessionInfo reports after the exit.
        var s = Script.TwoStints();
        s.Lap(3, 21, 2100, 100);
        s.PitIn(3, 2, 2150, 22);
        s.StallIn(3, 2, 2155, 22);
        s.Lap(3, 22, 2200, 100);   // in-lap, crosses in the pit lane
        s.StallOut(3, 2, 2190, 22, 35);
        s.PitOut(3, 2, 2230, 23);
        s.PitDone(3, 2, 2150, 2155, 2190, 2230, 22, 23);
        s.Lap(3, 23, 2300, 100);   // out-lap, still attributed to driver A until SessionInfo arrives
        s.DriverChange(3, Script.DriverA2, 2350, visit: 2);
        s.Lap(3, 24, 2400, 100);
        var en = s.Fold().Entries[0];

        Assert.Equal(3, en.Stints.Count);
        Assert.Equal(new[] { 0 }, en.Stints[1].DriverIds);
        Assert.Equal(new[] { 1 }, en.Stints[2].DriverIds);
        Assert.Equal((2, 2230.0), (en.Stints[2].StartVisit, en.Stints[2].StartTime));
        Assert.Equal(11, en.Stints[1].Laps);  // laps 12..22
        Assert.Equal(2, en.Stints[2].Laps);   // laps 23, 24
        Assert.Equal(1, en.Laps.Single(l => l.LapNumber == 23).DriverId);  // rebound to the new driver
        Assert.Equal(1, en.Laps.Single(l => l.LapNumber == 24).DriverId);
        Assert.Equal(0, en.Laps.Single(l => l.LapNumber == 22).DriverId);

        var v2 = en.Visits.Single(v => v.VisitNumber == 2);
        Assert.Equal((0, 1), (v2.DriverBefore, v2.DriverAfter));
        Assert.Equal(35.0, v2.StationarySeconds);

        // Driver spells meet at the exit of visit 2 (2230); the last lap before it is 22.
        Assert.Equal(2, en.DriverSpells.Count);
        Assert.Equal((0, 0.0, 2230.0, 22), (en.DriverSpells[0].DriverId, en.DriverSpells[0].StartTime, en.DriverSpells[0].EndTime, en.DriverSpells[0].EndLap));
        Assert.Equal((1, 2230.0, 22, DriverChangeMethod.SessionInfo), (en.DriverSpells[1].DriverId, en.DriverSpells[1].StartTime, en.DriverSpells[1].StartLap, en.DriverSpells[1].Method));
        Assert.True(double.IsNaN(en.DriverSpells[1].EndTime));
        Assert.Equal(1, en.CurrentDriverId);
    }

    [Fact]
    public void T_HIST_03_lost_exit_the_summary_still_opens_the_next_stint()
    {
        var s = new Script();
        s.Register(Script.TeamA, 0);
        s.Lap(3, 1, 100, 100);
        s.PitIn(3, 1, 150, 2);
        s.PitDone(3, 1, 150, 155, 170, 180, 2, 2);   // PitStallReached/Left/Exited were lost
        s.Lap(3, 2, 200, 100);
        var en = s.Fold().Entries[0];

        Assert.Equal(2, en.Stints.Count);
        Assert.Equal((1, 180.0, 2), (en.Stints[1].StartVisit, en.Stints[1].StartTime, en.Stints[1].StartLap));
        Assert.Equal(1, en.Stints[1].Laps);
        Assert.Equal(VisitEnd.Completed, en.Visits[0].End);
        Assert.Equal(180.0, en.Visits[0].ExitTime);
    }

    [Fact]
    public void T_HIST_03_transition_of_unseen_visit_creates_partial_visit_and_ends_stint_unknown()
    {
        var s = new Script();
        s.Register(Script.TeamA, 0);
        s.Lap(3, 1, 100, 100);
        s.PitOut(3, 4, 160, 2);   // entry of visit 4 not seen
        s.Lap(3, 2, 200, 100);
        var en = s.Fold().Entries[0];

        var v = Assert.Single(en.Visits);
        Assert.True(v.Quality.HasFlag(EventQuality.Partial));
        Assert.True(double.IsNaN(v.EntryTime));
        Assert.Equal(2, en.Stints.Count);
        Assert.Equal(4, en.Stints[0].EndVisit);
        Assert.True(double.IsNaN(en.Stints[0].EndTime));
        Assert.True(en.Stints[0].Coverage.HasFlag(CoverageFlags.PartialEnd));
        Assert.Equal((4, 160.0), (en.Stints[1].StartVisit, en.Stints[1].StartTime));
    }

    [Fact]
    public void T_HIST_03_late_lap_goes_to_the_stint_running_at_its_crossing()
    {
        var s = new Script();
        s.Register(Script.TeamA, 0);
        s.Lap(3, 1, 100, 100);
        s.Lap(3, 3, 300, 100);    // lap 2 not delivered yet
        s.PitIn(3, 1, 320, 4);
        s.PitOut(3, 1, 340, 4);
        s.Lap(3, 4, 400, 100);
        s.Lap(3, 2, 200, 100);    // re-extracted after reconnect: crossing 200 is in stint 1
        var en = s.Fold().Entries[0];

        Assert.Equal(new[] { 1, 2, 3, 4 }, en.Laps.Select(l => l.LapNumber));
        Assert.Equal(new[] { 1, 1, 1, 2 }, en.Laps.Select(l => l.StintNumber));
        Assert.Equal((3, 1), (en.Stints[0].Laps, en.Stints[1].Laps));
        Assert.True(en.Laps[2].Flags.HasFlag(LapFlags.AfterGap));   // lap 3 arrived while lap 2 was missing
    }

    [Fact]
    public void Garage_visit_sets_status_garage()
    {
        var s = new Script();
        s.Register(Script.TeamA, 0);
        s.Lap(3, 1, 100, 100);
        s.PitIn(3, 1, 150, 2);
        s.PitDone(3, 1, 150, double.NaN, double.NaN, 170, 2, 2, VisitKind.Garage);
        var en = s.Fold().Entries[0];
        Assert.Equal(EntryStatus.Garage, en.Status);
        Assert.Equal(VisitKind.Garage, en.Visits[0].Kind);
    }

    // ================================================================ T-HIST-06: late join (SC-09)

    [Fact]
    public void T_HIST_06_late_join_partial_start_base_from_results_no_laps_before_join()
    {
        var s = new Script();
        s.Gap(GapReason.LateJoin, 0, 4000);
        s.Register(Script.TeamA, 4000);
        s.Results(7, (3, 40));
        s.Lap(3, 40, 4000, 100);   // a lap from before the join: never created
        s.Lap(3, 41, 4050, 100);
        s.Lap(3, 42, 4150, 100);
        var final = s.Fold();
        var en = final.Entries[0];

        Assert.Equal(CoverageFlags.PartialStart, en.Coverage.Flags);
        Assert.Equal(40, en.Coverage.StartLap);
        Assert.Equal(0, en.Coverage.GapCount);
        Assert.Equal(0, en.Coverage.BackfilledLaps);
        Assert.Equal(new[] { 41, 42 }, en.Laps.Select(l => l.LapNumber));
        Assert.True(en.Laps[0].Flags.HasFlag(LapFlags.AfterGap));   // the join lap was not seen whole
        Assert.True(en.Laps[1].Flags.HasFlag(LapFlags.Clean));

        var st = Assert.Single(en.Stints);
        Assert.Equal(CoverageFlags.PartialStart, st.Coverage);       // counts are "≥"
        Assert.Equal(40, st.StartLap);
        Assert.Equal(2, st.Laps);
        Assert.Equal(1, st.CleanLaps);

        var gap = Assert.Single(final.Gaps);
        Assert.Equal((GapReason.LateJoin, 0.0, 4000.0), (gap.Reason, gap.From, gap.To));
    }

    [Fact]
    public void T_HIST_06_late_join_without_results_takes_base_from_first_lap_and_order_of_gap_does_not_matter()
    {
        // Registration before the LateJoin gap, results after the laps.
        var s = new Script();
        s.Register(Script.TeamA, 4000);
        s.Gap(GapReason.LateJoin, 0, 4000);
        s.Lap(3, 41, 4050, 100);
        s.Lap(3, 42, 4150, 100);
        s.Results(8, (3, 42));
        var en = s.Fold().Entries[0];

        Assert.Equal(CoverageFlags.PartialStart, en.Coverage.Flags);
        Assert.Equal(40, en.Coverage.StartLap);         // first lap seen − 1
        Assert.Equal(0, en.Coverage.BackfilledLaps);    // 42 − 40 − 2 seen
        Assert.Equal(CoverageFlags.PartialStart, en.Stints[0].Coverage);
        Assert.Equal(40, en.Stints[0].StartLap);
    }

    [Fact]
    public void Entry_without_late_join_has_full_coverage_from_lap_zero()
    {
        var s = new Script();
        s.Register(Script.TeamA, 0);
        s.Lap(3, 1, 100, 100);
        var en = s.Fold().Entries[0];
        Assert.Equal(CoverageFlags.Full, en.Coverage.Flags);
        Assert.Equal(0, en.Coverage.StartLap);
        Assert.Equal(CoverageFlags.Full, en.Stints[0].Coverage);
    }

    // ================================================================ gaps and reconciliation (05 §7.3, §7.4, SC-10)

    [Fact]
    public void Gap_marks_coverage_and_results_count_lost_laps_without_creating_them()
    {
        var s = new Script();
        s.Register(Script.TeamA, 0);
        for (int k = 1; k <= 12; k++) s.Lap(3, k, 100 * k, 100);
        s.Gap(GapReason.SourceLost, 1250, 1350, dropped: 0);   // lap 13 (1300) lost
        s.Lap(3, 14, 1400, 100);
        s.Results(5, (3, 14));
        var final = s.Fold();
        var en = final.Entries[0];

        Assert.Equal(13, en.Laps.Count);
        Assert.DoesNotContain(en.Laps, l => l.LapNumber == 13);
        Assert.True(en.Laps[^1].Flags.HasFlag(LapFlags.AfterGap));
        Assert.False(en.Laps[^1].Flags.HasFlag(LapFlags.Clean));
        Assert.Equal(CoverageFlags.Gap, en.Coverage.Flags);
        Assert.Equal(1, en.Coverage.GapCount);
        Assert.Equal(100.0, en.Coverage.GapSeconds);
        Assert.Equal(1, en.Coverage.BackfilledLaps);
        Assert.True(en.Stints[0].Coverage.HasFlag(CoverageFlags.Gap));
        // After reconciliation the counters match ResultsPositions (SC-10): seen + backfilled − base = 14.
        Assert.Equal(14, en.Laps.Count + en.Coverage.BackfilledLaps - en.Coverage.StartLap);

        var gap = Assert.Single(final.Gaps);
        Assert.Equal((GapReason.SourceLost, 1250.0, 1350.0, 14L), (gap.Reason, gap.From, gap.To, gap.Seq)); // seq: 1 registration + 12 laps + 1
    }

    [Fact]
    public void Results_tail_counts_only_after_a_gap_since_the_last_lap()
    {
        var s = new Script();
        s.Register(Script.TeamA, 0);
        for (int k = 1; k <= 12; k++) s.Lap(3, k, 100 * k, 100);
        s.Gap(GapReason.SourceLost, 1250, 1350);
        s.Lap(3, 14, 1400, 100);
        s.Results(5, (3, 15));        // lap 15 may still be pending: only the hole 13 counts
        var a = s.Fold().Entries[0].Coverage.BackfilledLaps;
        s.Gap(GapReason.Reconnect, 1450, 1650);
        s.Results(6, (3, 16));        // a gap after lap 14: laps 13, 15, 16 lost
        var b = s.Fold().Entries[0].Coverage;

        Assert.Equal(1, a);
        Assert.Equal(3, b.BackfilledLaps);
        Assert.Equal(2, b.GapCount);
        Assert.Equal(300.0, b.GapSeconds);   // 100 + 200
    }

    // ================================================================ results monotone per entry (DL-021, 05 §7.3, 06 §14.4)

    /// <summary>Laps 1..12, lap 13 lost (SourceLost 1250–1350), lap 14, then a Reconnect gap 1450–1650.</summary>
    private static Script LostLapsThenReconnect()
    {
        var s = new Script();
        s.Register(Script.TeamA, 0);
        for (int k = 1; k <= 12; k++) s.Lap(3, k, 100 * k, 100);
        s.Gap(GapReason.SourceLost, 1250, 1350);
        s.Lap(3, 14, 1400, 100);
        s.Gap(GapReason.Reconnect, 1450, 1650);
        return s;
    }

    [Fact]
    public void Stale_results_snapshot_after_a_newer_one_changes_nothing()
    {
        var s = LostLapsThenReconnect();
        s.Results(6, (3, 16));   // after the gap: laps 13, 15, 16 lost
        var afterV6 = s.Fold();
        Assert.Equal(3, afterV6.Entries[0].Coverage.BackfilledLaps);

        // v5 reports 15 laps: older than what is known. Before DL-021 it lowered the count to 2.
        var v5 = s.Results(5, (3, 15));
        var afterV5 = RaceReducer.Apply(afterV6, in v5);
        AssertOnlyDuplicateCounted(afterV6, afterV5, "stale v5 after v6");
        Assert.Equal(afterV6.Entries[0].Coverage, afterV5.Entries[0].Coverage);
        Assert.Equal(3, afterV5.Entries[0].Coverage.BackfilledLaps);
        // SC-10 holds: seen 13 + backfilled 3 − base 0 = 16.
        Assert.Equal(16, afterV5.Entries[0].Laps.Count + afterV5.Entries[0].Coverage.BackfilledLaps - afterV5.Entries[0].Coverage.StartLap);
    }

    [Fact]
    public void Repeated_results_snapshot_after_a_reconnect_changes_nothing()
    {
        var s = LostLapsThenReconnect();
        var v6 = s.Results(6, (3, 16));
        s.Gap(GapReason.Reconnect, 1700, 1800);
        var afterSecondGap = s.Fold();
        Assert.Equal(3, afterSecondGap.Entries[0].Coverage.BackfilledLaps);
        Assert.Equal(3, afterSecondGap.Entries[0].Coverage.GapCount);

        // The same snapshot extracted again after the reconnect (same version, same rows, new Seq).
        var again = Script.WithSeq(v6, afterSecondGap.LastSeq + 1);
        var after = RaceReducer.Apply(afterSecondGap, in again);
        AssertOnlyDuplicateCounted(afterSecondGap, after, "repeat of v6 after reconnect");
        Assert.Equal(afterSecondGap.Entries[0].Coverage, after.Entries[0].Coverage);
    }

    [Fact]
    public void Lost_lap_seen_later_is_no_longer_backfilled_and_results_stay_monotone()
    {
        var s = LostLapsThenReconnect();
        s.Results(6, (3, 16));                                   // backfilled: 13, 15, 16
        s.Lap(3, 15, 1500, 100, quality: EventQuality.AfterGap);  // lap 15 arrives after all
        var afterLap15 = s.Fold();
        s.Lap(3, 17, 1700, 100);                                  // above the reconciled lap 16: not a lost lap
        var afterLap17 = s.Fold();
        var v8 = s.Results(8, (3, 17));
        var afterV8 = s.Fold();

        Assert.Equal(2, afterLap15.Entries[0].Coverage.BackfilledLaps);   // 13, 16
        Assert.Equal(2, afterLap17.Entries[0].Coverage.BackfilledLaps);
        Assert.Equal(new[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 14, 15, 17 }, afterLap17.Entries[0].Laps.Select(l => l.LapNumber));
        // v8 confirms 17 laps: 15 seen + 2 lost — nothing new, a duplicate in effect.
        Assert.Equal(1, afterV8.Counters.DuplicatesSkipped);
        Assert.Equal(2, afterV8.Entries[0].Coverage.BackfilledLaps);
        Assert.Equal(17, afterV8.Entries[0].Laps.Count + afterV8.Entries[0].Coverage.BackfilledLaps - afterV8.Entries[0].Coverage.StartLap);
        Assert.Equal(v8.Seq - 1, afterV8.LastSeq);
    }

    [Fact]
    public void Late_join_learned_after_results_recounts_lost_laps_against_the_new_base()
    {
        var s = new Script();
        s.Register(Script.TeamA, 4000);
        s.Lap(3, 41, 4050, 100);
        s.Gap(GapReason.SourceLost, 4100, 4200);   // lap 42 (4150) lost
        s.Lap(3, 43, 4250, 100);
        s.Results(8, (3, 43));                     // base still lap 0: 43 − 2 seen = 41 "lost"
        var before = s.Fold().Entries[0].Coverage;
        s.Gap(GapReason.LateJoin, 0, 4000);        // the timeline began at lap 40: base = first lap − 1
        var atJoin = s.Fold().Entries[0].Coverage;
        s.Results(8, (3, 43));
        var after = s.Fold().Entries[0].Coverage;

        Assert.Equal((0, 41), (before.StartLap, before.BackfilledLaps));
        Assert.Equal((40, 0), (atJoin.StartLap, atJoin.BackfilledLaps));
        Assert.Equal((40, 1), (after.StartLap, after.BackfilledLaps));   // only lap 42
    }

    [Fact(Skip = "BLOCKED on CORE-02: a pending results tail (LapsComplete above the last lap seen, no gap yet) is not " +
        "kept in the contracts v1 projection, so its repeat after a later gap is counted as lost. Needs a per-entry field " +
        "with the furthest LapsComplete reconciled (proposal in the HIST-01-f1 report).")]
    public void Repeated_snapshot_with_a_pending_tail_after_a_reconnect_changes_nothing()
    {
        var s = new Script();
        s.Register(Script.TeamA, 0);
        for (int k = 1; k <= 14; k++) s.Lap(3, k, 100 * k, 100);
        var v5 = s.Results(5, (3, 15));   // lap 15 may still be pending: nothing lost
        s.Gap(GapReason.Reconnect, 1450, 1650);
        var afterGap = s.Fold();
        Assert.Equal(0, afterGap.Entries[0].Coverage.BackfilledLaps);

        var again = Script.WithSeq(v5, afterGap.LastSeq + 1);
        AssertOnlyDuplicateCounted(afterGap, RaceReducer.Apply(afterGap, in again), "repeat of v5 with a pending tail");
    }

    // ================================================================ return after a long absence (06 §14.4, SC-25 core)

    /// <summary>
    /// 7 h without ApexHUD. Team A (slot 3, chosen by the user) laps 1..10 at 100·k, stint 1 open at the restart.
    /// Team B (slot 5) laps 1..10 at 100·k + 2, enters the pits at 1050 (visit 1) and is still in the lane at the
    /// restart. ProcessRestart 1060 → 26260. iRacing restarted too: SessionInfo version 1 after version 40.
    /// After: results A 262, B 255; A lap 263 at 26300, B lap 256 at 26350.
    /// </summary>
    private static Script LongAbsence()
    {
        var s = new Script();
        s.Register(Script.TeamA, 0);
        s.Register(Script.TeamB, 0);
        s.Own(0, OwnEntrySource.User, 1);
        for (int k = 1; k <= 10; k++)
        {
            s.Lap(3, k, 100 * k, 100);
            s.Lap(5, k, 100 * k + 2, 100);
        }
        s.Results(40, (3, 10), (5, 10));
        s.PitIn(5, 1, 1050, 11);
        s.Gap(GapReason.ProcessRestart, 1060, 26260);
        s.Own(1, OwnEntrySource.Auto, 26260);   // the router after the restart: the user's choice stands
        s.Results(1, (3, 262), (5, 255));
        s.Lap(3, 263, 26300, 100);
        s.Lap(5, 256, 26350, 100);
        return s;
    }

    [Fact]
    public void Process_restart_after_hours_ends_open_stint_unknown_and_starts_a_partial_one()
    {
        var script = LongAbsence();
        var st = script.Fold();
        var a = st.Entries[0];

        Assert.Equal(30, script.Events.Count);
        Assert.Equal(30, st.LastSeq);
        // v40 only confirms the 10 laps seen by each car: a duplicate in effect. The ignored Auto is applied.
        Assert.Equal(new HistoryCounters(29, 1, 0), st.Counters);
        var gap = Assert.Single(st.Gaps);
        Assert.Equal((GapReason.ProcessRestart, 1060.0, 26260.0), (gap.Reason, gap.From, gap.To));
        Assert.Equal(0, st.OwnEntryId);
        Assert.Equal(OwnEntrySource.User, st.OwnEntrySource);

        // Laps of the gap are not created: only counted, without time.
        Assert.Equal(new[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 263 }, a.Laps.Select(l => l.LapNumber));
        Assert.Equal(CoverageFlags.Gap, a.Coverage.Flags);
        Assert.Equal(1, a.Coverage.GapCount);
        Assert.Equal(25200.0, a.Coverage.GapSeconds);
        Assert.Equal(0, a.Coverage.StartLap);
        Assert.Equal(252, a.Coverage.BackfilledLaps);   // 262 − 10 seen
        Assert.Equal(263, a.Laps.Count + a.Coverage.BackfilledLaps - a.Coverage.StartLap);
        var first = a.Laps[^1];
        Assert.True(first.Flags.HasFlag(LapFlags.AfterGap));
        Assert.False(first.Flags.HasFlag(LapFlags.Clean));
        Assert.Empty(a.Visits);

        Assert.Equal(2, a.Stints.Count);
        var before = a.Stints[0];
        Assert.Equal(1, before.StintNumber);
        Assert.Equal(CoverageFlags.Gap | CoverageFlags.PartialEnd, before.Coverage);
        Assert.True(double.IsNaN(before.EndTime));   // end unknown
        Assert.Equal((-1, 0, 10, 9), (before.EndLap, before.EndVisit, before.Laps, before.CleanLaps));
        Assert.False(RaceReducer.IsOpen(before));
        var afterGap = a.Stints[1];
        Assert.Equal(2, afterGap.StintNumber);
        Assert.Equal(CoverageFlags.PartialStart, afterGap.Coverage);
        Assert.Equal((0, 26260.0, 262), (afterGap.StartVisit, afterGap.StartTime, afterGap.StartLap));
        Assert.Equal((1, 0), (afterGap.Laps, afterGap.CleanLaps));
        Assert.True(RaceReducer.IsOpen(afterGap));
        Assert.Equal(2, first.StintNumber);
    }

    [Fact]
    public void Process_restart_after_hours_ends_open_visit_unknown_and_creates_no_visit_in_the_gap()
    {
        var b = LongAbsence().Fold().Entries[1];

        var visit = Assert.Single(b.Visits);
        Assert.Equal(1, visit.VisitNumber);
        Assert.Equal(VisitEnd.EndUnknown, visit.End);
        Assert.True(visit.Quality.HasFlag(EventQuality.Partial));
        Assert.Equal(1050.0, visit.EntryTime);
        Assert.True(double.IsNaN(visit.ExitTime));

        Assert.Equal(2, b.Stints.Count);
        Assert.Equal((1, 1050.0, 11, CoverageFlags.Full), (b.Stints[0].EndVisit, b.Stints[0].EndTime, b.Stints[0].EndLap, b.Stints[0].Coverage));
        Assert.Equal((0, 26260.0, 255, CoverageFlags.PartialStart), (b.Stints[1].StartVisit, b.Stints[1].StartTime, b.Stints[1].StartLap, b.Stints[1].Coverage));
        Assert.Equal(1, b.Stints[1].Laps);

        Assert.Equal(245, b.Coverage.BackfilledLaps);   // 255 − 10 seen
        Assert.Equal(new[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 256 }, b.Laps.Select(l => l.LapNumber));
        // The pit entry at 1050 was before the gap: the first lap after it is not an in-lap.
        var first = b.Laps[^1];
        Assert.True(first.Flags.HasFlag(LapFlags.AfterGap));
        Assert.False(first.Flags.HasFlag(LapFlags.PitIn));
        Assert.False(first.Flags.HasFlag(LapFlags.PitOut));
        Assert.Equal(EntryStatus.Running, b.Status);
    }

    [Fact]
    public void Process_restart_repeated_gap_and_results_old_or_new_are_duplicates()
    {
        var script = LongAbsence();
        var st = script.Fold();
        var restartGap = script.Events.Single(e => e.Kind == RaceEventKind.TelemetryGapDetected);
        var results = script.Events.Where(e => e.Kind == RaceEventKind.ResultsSnapshotObserved).ToList();
        Assert.Equal(2, results.Count);

        foreach (var e in new[] { restartGap, results[0], results[1] })
        {
            // Re-extracted (new Seq): the pre-restart snapshot v40 is stale, the post-restart v1 a repeat.
            var copy = Script.WithSeq(e, st.LastSeq + 1);
            AssertOnlyDuplicateCounted(st, RaceReducer.Apply(st, in copy), e.Kind + " seq " + e.Seq);
        }
    }

    [Fact]
    public void Short_gap_does_not_split_the_stint()
    {
        var s = new Script();
        s.Register(Script.TeamA, 0);
        s.Lap(3, 1, 100, 100);
        s.Gap(GapReason.SourceLost, 120, 160);
        s.Lap(3, 2, 200, 100);
        var en = s.Fold().Entries[0];
        var st = Assert.Single(en.Stints);
        Assert.Equal(CoverageFlags.Gap, st.Coverage);
        Assert.True(RaceReducer.IsOpen(st));
        Assert.Equal(2, st.Laps);
    }

    // ================================================================ HIST-01-f2: gap, stint boundary, service (05 §7.3, DL-025, DL-027)

    private const EventQuality EntryMissed = EventQuality.AfterGap | EventQuality.Partial;

    /// <summary>
    /// Team A (slot 3) laps 1..10 at 100·k, no visit. Team B (slot 5) laps 1..10 at 100·k + 2; with
    /// <paramref name="observedStop"/> B makes one stop seen whole after lap 5: entry 520, stall 525–535, exit 545, so
    /// Λ = 545 − 520 = 25 s is the shortest pit lane of the race (Λ_min = 25 s, as in SC-27); without it Λ_min is the
    /// 60 s assumption.
    /// </summary>
    private static Script GapRace(bool observedStop = true)
    {
        var s = new Script();
        s.Register(Script.TeamA, 0);
        s.Register(Script.TeamB, 0);
        for (int k = 1; k <= 10; k++)
        {
            s.Lap(3, k, 100 * k, 100);
            s.Lap(5, k, 100 * k + 2, 100);
            if (!observedStop || k != 5) continue;
            s.PitIn(5, 1, 520, 6);
            s.StallIn(5, 1, 525, 6);
            s.StallOut(5, 1, 535, 6, 10);
            s.PitOut(5, 1, 545, 6);
            s.PitDone(5, 1, 520, 525, 535, 545, 6, 6);
        }
        return s;
    }

    /// <summary>Visits counted as stops across the race: never more than the stops observed (B's one).</summary>
    private static int Stops(RaceHistoryState st) => st.Entries.Sum(e => e.Visits.Count(v => v.Kind == VisitKind.Stop));

    private static void AssertStint(StintRecord st, int number, int startVisit, double startTime, int startLap, int endVisit,
        double endTime, int endLap, CoverageFlags coverage, int laps)
    {
        Assert.Equal((number, startVisit, startTime, startLap), (st.StintNumber, st.StartVisit, st.StartTime, st.StartLap));
        Assert.Equal((endVisit, endTime, endLap), (st.EndVisit, st.EndTime, st.EndLap));
        Assert.Equal((coverage, laps), (st.Coverage, st.Laps));
    }

    [Fact]
    public void Gap_race_lambda_min_is_the_shortest_observed_lane_or_the_60_s_assumption()
    {
        Assert.Equal(25.0, GapReducer.MinLaneSeconds(GapRace().Fold()));
        Assert.Equal(60.0, GapReducer.MinLaneSeconds(GapRace(observedStop: false).Fold()));
        Assert.Equal(60.0, GapReducer.DefaultMinLaneSeconds);
    }

    [Fact]
    [Trait("Test", "SC-27")]
    public void F2_1_car_in_the_box_short_gap_then_on_track_is_a_visit_with_unknown_end_that_splits_the_stint()
    {
        // A stands in the box when the telemetry is lost for 20 s (< Λ_min = 25 s); after it A is on the track.
        var s = GapRace();
        s.PitIn(3, 1, 1020, 11);
        s.StallIn(3, 1, 1030, 11);
        s.Gap(GapReason.SourceLost, 1040, 1060);
        s.StallOut(3, 1, 1040, 11, 10, EventQuality.AfterGap);
        s.PitOut(3, 1, 1060, 11, EventQuality.AfterGap);   // exit found at the first frame after the gap
        s.PitDone(3, 1, 1020, 1030, 1040, 1060, 11, 11, VisitKind.Unknown, EventQuality.AfterGap);
        s.Lap(3, 11, 1100, 100);
        s.Lap(3, 12, 1200, 100);
        var st = s.Fold();
        var a = st.Entries[0];

        var v = Assert.Single(a.Visits);
        Assert.Equal((1, VisitKind.Unknown, VisitEnd.Completed), (v.VisitNumber, v.Kind, v.End));
        Assert.Equal(EventQuality.AfterGap | EventQuality.Partial, v.Quality);   // unknown end: the exit is somewhere in 1040–1060
        Assert.Equal((1020.0, 1060.0), (v.EntryTime, v.ExitTime));
        Assert.True(double.IsNaN(v.LaneSeconds));                                   // no Λ across a gap

        Assert.Equal(2, a.Stints.Count);                                            // the visit splits the stint, at any gap length
        AssertStint(a.Stints[0], 1, 0, 0, 0, 1, 1020, 11, CoverageFlags.Full, 10);
        AssertStint(a.Stints[1], 2, 1, 1060, 11, 0, double.NaN, -1, CoverageFlags.PartialStart, 2);
        Assert.True(RaceReducer.IsOpen(a.Stints[1]));

        Assert.Equal(Enumerable.Range(1, 12), a.Laps.Select(l => l.LapNumber));   // no lap invented
        Assert.Equal(LapFlags.PitIn | LapFlags.PitOut | LapFlags.AfterGap, a.Laps[10].Flags);
        Assert.Equal(1, Stops(st));                                                 // B's only
        Assert.Equal(EntryStatus.Running, a.Status);
    }

    [Fact]
    [Trait("Test", "SC-27")]
    public void F2_1_car_in_the_box_long_gap_is_split_by_the_visit_not_by_the_gap()
    {
        // 150 s ≥ Λ_min, but A is in the box at the gap start: the threshold does not apply (07 П11 з1).
        var s = GapRace();
        s.PitIn(3, 1, 1020, 11);
        s.StallIn(3, 1, 1030, 11);
        s.Gap(GapReason.SourceLost, 1040, 1190);
        s.PitOut(3, 1, 1190, 11, EventQuality.AfterGap);
        s.PitDone(3, 1, 1020, 1030, 1040, 1190, 11, 11, VisitKind.Unknown, EventQuality.AfterGap);
        s.Lap(3, 11, 1250, 100);
        s.Lap(5, 12, 1202, 100);                                                    // B: lap 11 (1102) lost in the gap
        var st = s.Fold();
        var a = st.Entries[0];
        var b = st.Entries[1];

        Assert.Single(a.Visits);
        Assert.Equal(EventQuality.AfterGap | EventQuality.Partial, a.Visits[0].Quality);
        Assert.Equal(2, a.Stints.Count);
        AssertStint(a.Stints[0], 1, 0, 0, 0, 1, 1020, 11, CoverageFlags.Full, 10);
        AssertStint(a.Stints[1], 2, 1, 1190, 11, 0, double.NaN, -1, CoverageFlags.PartialStart, 1);

        // B was on the track at both boundaries: the long gap splits its stint after the stop, without a visit.
        Assert.Single(b.Visits);
        Assert.Equal(3, b.Stints.Count);
        AssertStint(b.Stints[1], 2, 1, 545, 6, 0, double.NaN, -1, CoverageFlags.Gap | CoverageFlags.PartialEnd, 5);
        AssertStint(b.Stints[2], 3, 0, 1190, 11, 0, double.NaN, -1, CoverageFlags.PartialStart, 1);
        Assert.Equal(1, Stops(st));
    }

    [Fact]
    [Trait("Test", "SC-27")]
    public void F2_2_pit_entry_seen_short_gap_then_on_track_keeps_the_in_lap_and_ends_the_visit_unknown()
    {
        var s = GapRace();
        s.PitIn(3, 1, 1030, 11);                                                    // entry seen before the gap
        s.Gap(GapReason.Reconnect, 1035, 1055);
        s.PitOut(3, 1, 1055, 11, EventQuality.AfterGap);
        s.PitDone(3, 1, 1030, double.NaN, double.NaN, 1055, 11, 11, VisitKind.Unknown, EventQuality.AfterGap);
        s.Lap(3, 11, 1100, 100);
        s.Lap(3, 12, 1200, 100);
        var st = s.Fold();
        var a = st.Entries[0];

        var v = Assert.Single(a.Visits);
        Assert.Equal((VisitKind.Unknown, VisitEnd.Completed), (v.Kind, v.End));
        Assert.Equal(EventQuality.AfterGap | EventQuality.Partial, v.Quality);
        Assert.Equal((1030.0, 1055.0), (v.EntryTime, v.ExitTime));
        Assert.True(double.IsNaN(v.LaneSeconds));
        Assert.Equal(2, a.Stints.Count);
        AssertStint(a.Stints[0], 1, 0, 0, 0, 1, 1030, 11, CoverageFlags.Full, 10);
        AssertStint(a.Stints[1], 2, 1, 1055, 11, 0, double.NaN, -1, CoverageFlags.PartialStart, 2);
        // Lap 10 was seen, so the window 1000–1100 is lap 11 whole: the entry at 1030 before the gap keeps its PitIn.
        Assert.Equal(LapFlags.PitIn | LapFlags.PitOut | LapFlags.AfterGap, a.Laps[10].Flags);
        Assert.Equal(Enumerable.Range(1, 12), a.Laps.Select(l => l.LapNumber));
        Assert.Equal(1, Stops(st));
    }

    [Fact]
    public void Pit_lane_on_both_sides_of_a_short_gap_keeps_the_seen_exit_and_drops_only_the_lane_time()
    {
        var s = GapRace();
        s.PitIn(3, 1, 1030, 11);
        s.Gap(GapReason.SourceStale, 1035, 1045);
        s.PitOut(3, 1, 1060, 11, EventQuality.AfterGap);                           // still in the lane after the gap, exit seen
        s.PitDone(3, 1, 1030, double.NaN, double.NaN, 1060, 11, 11, VisitKind.DriveThrough, EventQuality.AfterGap);
        s.Lap(3, 11, 1100, 100);
        var st = s.Fold();
        var a = st.Entries[0];

        var v = Assert.Single(a.Visits);
        Assert.Equal(EventQuality.AfterGap, v.Quality);                             // a gap inside, entry and exit seen
        Assert.Equal((1030.0, 1060.0), (v.EntryTime, v.ExitTime));
        Assert.True(double.IsNaN(v.LaneSeconds));
        AssertStint(a.Stints[1], 2, 1, 1060, 11, 0, double.NaN, -1, CoverageFlags.Full, 1);
        Assert.Equal(LapFlags.PitIn | LapFlags.PitOut | LapFlags.AfterGap, a.Laps[10].Flags);
        Assert.Equal(25.0, GapReducer.MinLaneSeconds(st));                         // 30 s across a gap is not a Λ
    }

    [Fact]
    [Trait("Test", "SC-27")]
    public void F2_3_on_track_short_gap_then_on_pit_road_is_a_visit_with_unknown_start_that_splits_the_stint()
    {
        var s = GapRace();
        s.Gap(GapReason.SourceLost, 1040, 1060);
        s.PitIn(3, 1, 1060, 11, EntryMissed);                                       // found on pit road after the gap
        s.StallIn(3, 1, 1070, 11, EntryMissed);
        s.StallOut(3, 1, 1085, 11, 15, EntryMissed);
        s.PitOut(3, 1, 1095, 11, EntryMissed);
        s.PitDone(3, 1, 1060, 1070, 1085, 1095, 11, 11, VisitKind.Unknown, EntryMissed);
        s.Lap(3, 11, 1100, 100);
        s.Lap(3, 12, 1200, 100);
        var st = s.Fold();
        var a = st.Entries[0];

        var v = Assert.Single(a.Visits);
        Assert.Equal((VisitKind.Unknown, VisitEnd.Completed), (v.Kind, v.End));
        Assert.Equal(EventQuality.AfterGap | EventQuality.Partial, v.Quality);   // unknown start: the entry is in 1040–1060
        Assert.Equal((1060.0, 1095.0), (v.EntryTime, v.ExitTime));                  // first seen in the pits, exit seen
        Assert.True(double.IsNaN(v.LaneSeconds));
        Assert.Equal(2, a.Stints.Count);
        AssertStint(a.Stints[0], 1, 0, 0, 0, 1, double.NaN, -1, CoverageFlags.Gap | CoverageFlags.PartialEnd, 10);
        AssertStint(a.Stints[1], 2, 1, 1095, 11, 0, double.NaN, -1, CoverageFlags.Full, 2);
        Assert.Equal(LapFlags.PitIn | LapFlags.PitOut | LapFlags.AfterGap, a.Laps[10].Flags);
        Assert.Equal(Enumerable.Range(1, 12), a.Laps.Select(l => l.LapNumber));
        Assert.Equal(1, Stops(st));
    }

    [Fact]
    [Trait("Test", "SC-27")]
    public void F2_3_on_track_long_gap_then_on_pit_road_is_split_by_the_visit_only()
    {
        // 50 s ≥ Λ_min splits A's stint at the gap end; then A turns out to be on pit road there: the visit is the
        // boundary, the empty stint the gap opened is dropped (no stint without laps between the gap and the visit).
        var s = GapRace();
        s.Gap(GapReason.SourceLost, 1010, 1060);
        s.PitIn(3, 1, 1060, 11, EntryMissed);
        s.PitOut(3, 1, 1095, 11, EntryMissed);
        s.PitDone(3, 1, 1060, double.NaN, double.NaN, 1095, 11, 11, VisitKind.Unknown, EntryMissed);
        s.Lap(3, 11, 1100, 100);
        s.Lap(5, 11, 1102, 100);
        var st = s.Fold();
        var a = st.Entries[0];
        var b = st.Entries[1];

        Assert.Single(a.Visits);
        Assert.Equal(2, a.Stints.Count);
        AssertStint(a.Stints[0], 1, 0, 0, 0, 1, double.NaN, -1, CoverageFlags.Gap | CoverageFlags.PartialEnd, 10);
        AssertStint(a.Stints[1], 2, 1, 1095, 11, 0, double.NaN, -1, CoverageFlags.Full, 1);
        // B on the track at both boundaries: split by the gap.
        Assert.Equal(3, b.Stints.Count);
        AssertStint(b.Stints[2], 3, 0, 1060, 10, 0, double.NaN, -1, CoverageFlags.PartialStart, 1);
        Assert.Equal(1, Stops(st));
    }

    [Fact]
    [Trait("Test", "SC-27")]
    public void F2_4_short_gap_on_track_on_both_sides_marks_the_stint_and_creates_nothing()
    {
        var s = GapRace();
        s.Gap(GapReason.SourceLost, 1040, 1060);                                    // 20 s < Λ_min = 25 s
        s.Lap(3, 11, 1100, 100);
        s.Lap(3, 12, 1200, 100);
        var st = s.Fold();
        var a = st.Entries[0];

        Assert.Empty(a.Visits);
        var stint = Assert.Single(a.Stints);
        AssertStint(stint, 1, 0, 0, 0, 0, double.NaN, -1, CoverageFlags.Gap, 12);
        Assert.True(RaceReducer.IsOpen(stint));
        Assert.Equal(LapFlags.AfterGap, a.Laps[10].Flags);                         // not an in-lap, not clean
        Assert.Equal((CoverageFlags.Gap, 1, 20.0), (a.Coverage.Flags, a.Coverage.GapCount, a.Coverage.GapSeconds));
        Assert.Equal(1, Stops(st));
    }

    [Fact]
    [Trait("Test", "SC-27")]
    public void F2_5_long_gap_on_track_on_both_sides_splits_the_stint_without_a_visit()
    {
        var s = GapRace();
        s.Gap(GapReason.SourceLost, 1040, 1190);                                    // 150 s ≥ Λ_min = 25 s (SC-27 Z)
        s.Lap(3, 12, 1200, 100);                                                    // lap 11 (1100) lost in the gap
        var st = s.Fold();
        var a = st.Entries[0];

        Assert.Empty(a.Visits);
        Assert.Equal(2, a.Stints.Count);
        AssertStint(a.Stints[0], 1, 0, 0, 0, 0, double.NaN, -1, CoverageFlags.Gap | CoverageFlags.PartialEnd, 10);
        AssertStint(a.Stints[1], 2, 0, 1190, 11, 0, double.NaN, -1, CoverageFlags.PartialStart, 1);
        Assert.False(RaceReducer.IsOpen(a.Stints[0]));
        Assert.True(RaceReducer.IsOpen(a.Stints[1]));
        Assert.Equal(new[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 12 }, a.Laps.Select(l => l.LapNumber));
        Assert.Equal(LapFlags.AfterGap, a.Laps[^1].Flags);
        Assert.Equal(2, a.Laps[^1].StintNumber);
        Assert.Equal(EntryStatus.Running, a.Status);
        Assert.Equal(1, Stops(st));                                                 // the split is not a stop
        Assert.Single(st.Entries[1].Visits);
    }

    [Fact]
    [Trait("Test", "SC-27")]
    public void F2_6_the_boundary_is_the_observed_lambda_min_not_the_60_s_assumption()
    {
        // The same 40 s gap on the track: shorter than the 60 s assumption, not shorter than the observed 25 s.
        var assumed = GapRace(observedStop: false);
        assumed.Gap(GapReason.Reconnect, 1040, 1080);
        assumed.Lap(3, 11, 1100, 100);
        var observed = GapRace();
        observed.Gap(GapReason.Reconnect, 1040, 1080);
        observed.Lap(3, 11, 1100, 100);

        var notSplit = assumed.Fold();
        var split = observed.Fold();
        AssertStint(Assert.Single(notSplit.Entries[0].Stints), 1, 0, 0, 0, 0, double.NaN, -1, CoverageFlags.Gap, 11);
        Assert.Equal(2, split.Entries[0].Stints.Count);
        AssertStint(split.Entries[0].Stints[1], 2, 0, 1080, 10, 0, double.NaN, -1, CoverageFlags.PartialStart, 1);
        Assert.Equal((0, 1), (Stops(notSplit), Stops(split)));
        Assert.Empty(split.Entries[0].Visits);
    }

    [Theory]
    [InlineData(1065.0, 2)]    // 25 s = Λ_min: "not shorter" splits
    [InlineData(1064.5, 1)]    // 24.5 s: shorter, only marked
    public void F2_6_a_gap_exactly_lambda_min_long_splits(double to, int stints)
    {
        var s = GapRace();
        s.Gap(GapReason.SourceLost, 1040, to);
        s.Lap(3, 11, 1100, 100);
        Assert.Equal(stints, s.Fold().Entries[0].Stints.Count);
    }

    [Fact]
    public void Gap_of_unknown_length_splits_and_skipped_unknown_events_only_mark()
    {
        var unknown = GapRace();
        unknown.Gap(GapReason.SourceChanged, 1040, double.NaN);                     // could hide a stop
        var a = unknown.Fold().Entries[0];
        Assert.Equal(2, a.Stints.Count);
        Assert.Equal((0, CoverageFlags.PartialStart), (a.Stints[1].StartVisit, a.Stints[1].Coverage));
        Assert.True(double.IsNaN(a.Stints[1].StartTime));

        var skipped = GapRace();
        skipped.Gap(GapReason.SkippedUnknownEvents, 1040, 1190);                  // not a loss of observation
        var b = skipped.Fold().Entries[0];
        Assert.Equal(CoverageFlags.Gap, Assert.Single(b.Stints).Coverage);
    }

    [Fact]
    public void Gap_split_after_the_race_end_changes_no_stint()
    {
        var s = GapRace();
        s.SessionEnd(1010, SessionEndReason.Checkered);
        var ended = s.Fold();
        s.Gap(GapReason.SourceLost, 1040, 1190);
        var after = s.Fold();
        var stint = Assert.Single(after.Entries[0].Stints);
        AssertStint(stint, 1, 0, 0, 0, 0, 1010, 10, CoverageFlags.Full, 10);
        Assert.Equal(ended.Entries[1].Stints.Count, after.Entries[1].Stints.Count);
    }

    [Fact]
    public void Gap_scenarios_re_extracted_events_are_duplicates()
    {
        var s = GapRace();
        s.PitIn(3, 1, 1020, 11);
        s.Gap(GapReason.SourceLost, 1040, 1060);
        s.PitOut(3, 1, 1060, 11, EventQuality.AfterGap);
        s.PitDone(3, 1, 1020, double.NaN, double.NaN, 1060, 11, 11, VisitKind.Unknown, EventQuality.AfterGap);
        s.Gap(GapReason.SourceLost, 1110, 1160);
        s.PitIn(5, 2, 1160, 12, EntryMissed);
        s.PitOut(5, 2, 1180, 12, EntryMissed);
        s.PitDone(5, 2, 1160, double.NaN, double.NaN, 1180, 12, 12, VisitKind.Unknown, EntryMissed);
        s.Lap(3, 12, 1200, 100);
        s.Lap(5, 12, 1202, 100);
        var st = s.Fold();
        Assert.Equal(0, st.Counters.DuplicatesSkipped);
        Assert.Equal(3, st.Entries[1].Stints.Count);   // B: stop 1, visit 2 (the gap split was dropped)

        foreach (var e in s.Events)
        {
            var again = Script.WithSeq(e, st.LastSeq + 1);
            AssertOnlyDuplicateCounted(st, RaceReducer.Apply(st, in again), e.Kind + " seq " + e.Seq);
        }
    }

    // ================================================================ flags and caution

    [Fact]
    public void Caution_period_flags_overlapping_laps_and_visits()
    {
        var s = new Script();
        s.Flag(0, RacePhase.Green, 0x0004);
        s.Register(Script.TeamA, 0);
        s.Register(Script.TeamB, 0);
        for (int k = 1; k <= 4; k++) s.Lap(3, k, 100 * k, 100);
        s.Flag(450, RacePhase.Caution, 0x4000);
        s.Lap(3, 5, 500, 100);
        s.PitIn(5, 1, 520, 6);
        s.Lap(3, 6, 600, 100);
        s.Flag(650, RacePhase.Green, 0x0004);
        s.Lap(3, 7, 700, 100);
        s.Lap(3, 8, 800, 100);
        var final = s.Fold();

        var caution = final.Entries[0].Laps.Where(l => l.Flags.HasFlag(LapFlags.Caution)).Select(l => l.LapNumber);
        Assert.Equal(new[] { 5, 6, 7 }, caution);
        Assert.Equal(new[] { 2, 3, 4, 8 }, final.Entries[0].Laps.Where(l => l.Flags.HasFlag(LapFlags.Clean)).Select(l => l.LapNumber));
        Assert.True(final.Entries[1].Visits[0].UnderCaution);

        Assert.Equal(3, final.FlagPeriods.Count);
        Assert.Equal(new FlagPeriod(0, 450, RacePhase.Green, 0x0004), final.FlagPeriods[0]);
        Assert.Equal(new FlagPeriod(450, 650, RacePhase.Caution, 0x4000), final.FlagPeriods[1]);
        Assert.Equal(650, final.FlagPeriods[2].Start);
        Assert.True(double.IsNaN(final.FlagPeriods[2].End));
    }

    // ================================================================ race end (05 §7.5)

    [Fact]
    public void Checkered_ends_open_stints_at_the_end_time()
    {
        var s = new Script();
        s.Register(Script.TeamA, 0);
        s.Lap(3, 1, 100, 100);
        s.Lap(3, 2, 200, 100);
        s.SessionEnd(210, SessionEndReason.Checkered);
        var final = s.Fold();
        var st = final.Entries[0].Stints[0];
        Assert.False(RaceReducer.IsOpen(st));
        Assert.Equal((210.0, 2, 0), (st.EndTime, st.EndLap, st.EndVisit));
        Assert.Equal(CoverageFlags.Full, st.Coverage);
        Assert.Equal(210.0, final.Session!.EndedSessionTime);
        Assert.Equal(SessionEndReason.Checkered, final.Session.EndReason);
    }

    [Fact]
    public void Race_end_after_overflow_marks_entries_without_data_after_the_gap_partial_end()
    {
        var s = new Script();
        s.Register(Script.TeamA, 0);
        s.Register(Script.TeamB, 0);
        s.Lap(3, 1, 100, 100);
        s.Lap(5, 1, 101, 101);
        s.Gap(GapReason.ChannelOverflow, 120, 180, dropped: 17);
        s.Lap(3, 2, 200, 100);             // A seen after the gap, B not
        s.SessionEnd(210, SessionEndReason.Checkered);
        var final = s.Fold();

        // HIST-01-f2 (DL-025): the 60 s gap is not shorter than Λ_min (no pit lane observed: 60 s), so it splits both
        // stints at 180; the race end closes the stint running after it. Before f2 the gap did not split and the literals
        // below were on stint 1 (index 0).
        Assert.False(final.Entries[0].Coverage.Flags.HasFlag(CoverageFlags.PartialEnd));
        Assert.Equal(2, final.Entries[0].Stints.Count);
        Assert.Equal(CoverageFlags.Gap | CoverageFlags.PartialEnd, final.Entries[0].Stints[0].Coverage);
        Assert.Equal(210.0, final.Entries[0].Stints[1].EndTime);
        Assert.Equal(CoverageFlags.PartialStart, final.Entries[0].Stints[1].Coverage);
        Assert.True(final.Entries[1].Coverage.Flags.HasFlag(CoverageFlags.PartialEnd));
        Assert.Equal(2, final.Entries[1].Stints.Count);
        Assert.True(final.Entries[1].Stints[0].Coverage.HasFlag(CoverageFlags.PartialEnd));
        Assert.True(double.IsNaN(final.Entries[1].Stints[0].EndTime));
        Assert.True(final.Entries[1].Stints[1].Coverage.HasFlag(CoverageFlags.PartialEnd));   // nothing seen after the gap
        Assert.True(double.IsNaN(final.Entries[1].Stints[1].EndTime));
        Assert.Equal(17UL, final.Gaps[0].Dropped);
    }

    [Fact]
    public void Disconnect_ends_stints_with_end_unknown()
    {
        var s = new Script();
        s.Register(Script.TeamA, 0);
        s.Lap(3, 1, 100, 100);
        s.SessionEnd(150, SessionEndReason.Disconnected);
        var en = s.Fold().Entries[0];
        Assert.True(en.Coverage.Flags.HasFlag(CoverageFlags.PartialEnd));
        Assert.True(en.Stints[0].Coverage.HasFlag(CoverageFlags.PartialEnd));
        Assert.True(double.IsNaN(en.Stints[0].EndTime));
        Assert.False(RaceReducer.IsOpen(en.Stints[0]));
    }

    // ================================================================ envelope, event log, unknown versions

    [Fact]
    public void Newer_schema_version_is_skipped_and_counted()
    {
        var s = new Script();
        var e = s.Register(Script.TeamA, 0);
        var newer = new RaceEvent(e.Header with { SchemaVersion = 2 }, e.Payload, e.Attachment);
        var after = RaceReducer.Apply(Script.Empty, in newer);
        Assert.Equal(1, after.Counters.UnknownSkipped);
        Assert.Equal(0, after.Counters.EventsApplied);
        Assert.True(after.Entries.IsEmpty);
        Assert.Equal(0, after.LastSeq);
    }

    [Fact]
    public void Event_log_lists_pits_flags_gaps_and_driver_changes_but_not_laps()
    {
        var final = Script.RichRace().Fold();
        Assert.DoesNotContain(final.EventLog, x => x.Kind == RaceEventKind.LapCompleted);
        var kinds = final.EventLog.Select(x => x.Kind).Distinct().ToHashSet();
        Assert.Contains(RaceEventKind.PitEntered, kinds);
        Assert.Contains(RaceEventKind.PitVisitCompleted, kinds);
        Assert.Contains(RaceEventKind.RaceFlagChanged, kinds);
        Assert.Contains(RaceEventKind.TelemetryGapDetected, kinds);
        Assert.Contains(RaceEventKind.DriverChanged, kinds);
        // In Seq order.
        Assert.Equal(final.EventLog.Select(x => x.Seq).OrderBy(x => x), final.EventLog.Select(x => x.Seq));
    }

    [Fact]
    public void Own_car_service_goes_to_pit_services()
    {
        var final = Script.RichRace().Fold();
        var service = Assert.Single(final.Entries[0].PitServices);
        Assert.Equal(1, service.VisitNumber);
        Assert.Equal(42.5, service.Refuel!.Value.Liters);
        Assert.Equal(24.0, final.Entries[0].Visits[0].ServiceSeconds);
    }

    // ================================================================ T-HIST-10: determinism and purity

    [Fact]
    public void T_HIST_10_same_events_give_the_same_hash_and_prefix_states_are_stable()
    {
        var script = Script.RichRace();
        var states = new List<RaceHistoryState>();
        var st = Script.Empty;
        foreach (var e in script.Events)
        {
            st = RaceReducer.Apply(st, in e);
            states.Add(st);
        }
        Assert.Equal(Script.Hash(st), Script.Hash(script.Fold()));

        // State at k = fold of the first k events, whatever comes after (05 §1 p.5, 05 §9.3).
        for (int k = 0; k < script.Events.Count; k++)
        {
            var prefix = RaceReducer.ApplyAll(Script.Empty, script.Events.Take(k + 1));
            Assert.Equal(Script.Hash(states[k]), Script.Hash(prefix));
        }
    }

    [Fact]
    public void T_HIST_10_apply_does_not_mutate_its_input()
    {
        var script = Script.RichRace();
        var st = Script.Empty;
        foreach (var e in script.Events)
        {
            string before = Script.Hash(st);
            var copyOfEntries = st.Entries;
            _ = RaceReducer.Apply(st, in e);
            Assert.Equal(before, Script.Hash(st));
            Assert.True(copyOfEntries == st.Entries);
            st = RaceReducer.Apply(st, in e);
        }
    }

    [Fact]
    public void T_HIST_10_reducers_use_no_clock_randomness_io_or_mutable_statics()
    {
        var dir = Path.Combine(Script.RepoRoot(), "Core", "RaceControl", "History", "Reducers");
        var files = Directory.GetFiles(dir, "*.cs");
        Assert.True(files.Length >= 7, "reducer files not found in " + dir);
        var forbidden = new Regex(
            @"DateTime(Offset)?\s*\.\s*(Now|UtcNow|Today)|Environment\s*\.\s*TickCount|Stopwatch|\bRandom\b|Guid\s*\.\s*NewGuid|"
            + @"System\.IO|\bFile\s*\.|\bDirectory\s*\.|\bThread\s*\.|\bTask\s*\.|\bConsole\s*\.|\bDebug\s*\.|\bTrace\s*\.|Interlocked|Volatile");
        var mutableStatic = new Regex(@"\bstatic\s+(?!readonly\b|class\b)[\w<>\[\],\.\?\s]+?\s+\w+\s*(=(?!>)|;)");
        foreach (var file in files)
        {
            var code = StripComments(File.ReadAllText(file));
            var m = forbidden.Match(code);
            Assert.False(m.Success, Path.GetFileName(file) + ": " + m.Value);
            var s = mutableStatic.Match(code);
            Assert.False(s.Success, Path.GetFileName(file) + ": mutable static " + s.Value);
        }
    }

    // ================================================================ helpers

    private static void AssertOnlyDuplicateCounted(RaceHistoryState before, RaceHistoryState after, string what)
    {
        Assert.Equal(before.Counters with { DuplicatesSkipped = before.Counters.DuplicatesSkipped + 1 }, after.Counters);
        Assert.True(before.LastSeq == after.LastSeq, what + ": LastSeq moved");
        Assert.True(Script.Hash(Script.Normalize(before)) == Script.Hash(Script.Normalize(after)), what + ": projection changed");
    }

    internal static string StripComments(string code) =>
        Regex.Replace(code, @"//[^\n]*|/\*.*?\*/", "", RegexOptions.Singleline);
}

/// <summary>
/// Builder of synthetic event scripts for the history tests. Seq = 1, 2, … in the order of the calls. Names and ids are
/// invented. Constant pace: lap k crosses at 100·k s unless a test says otherwise.
/// </summary>
internal sealed class Script
{
    public static readonly TimelineInfo Timeline = new()
    {
        TimelineId = new Guid("4f1d3a20-0000-4000-8000-00000000a001"),
        RaceKey = RaceKey.Simulation("hist-01", 1),
    };

    public static RaceHistoryState Empty => RaceHistoryState.Empty(Timeline);

    public static readonly DriverIdentity DriverA1 = Driver(9001, "Driver A1");
    public static readonly DriverIdentity DriverA2 = Driver(9002, "Driver A2");
    public static readonly DriverIdentity DriverB1 = Driver(9003, "Driver B1");

    /// <summary>Team 1001 in slot 3, number "07".</summary>
    public static EntryIdentity TeamA => Team(1001, 3, "07", DriverA1);
    /// <summary>Team 1002 in slot 5, number "12".</summary>
    public static EntryIdentity TeamB => Team(1002, 5, "12", DriverB1);

    private long _seq;
    public List<RaceEvent> Events { get; } = new();

    public static DriverIdentity Driver(long userId, string name) => new(DriverKey.User(userId), userId, name, name[..2]);

    public static EntryIdentity Team(long teamId, int carIdx, string number, DriverIdentity? driver = null, bool spectator = false, bool paceCar = false) => new()
    {
        Key = EntryKey.Team(teamId),
        CarIdx = carIdx,
        CarNumber = number,
        TeamId = teamId,
        TeamName = "Team " + teamId,
        ClassId = 1,
        ClassName = "Class 1",
        Driver = driver,
        IsSpectator = spectator,
        IsPaceCar = paceCar,
        SessionInfoVersion = 1,
    };

    public static EntryIdentity Ai(int carIdx, string number) => new()
    {
        Key = EntryKey.Slot(carIdx, number, 0),
        CarIdx = carIdx,
        CarNumber = number,
        IsAi = true,
        TeamName = "AI " + number,
    };

    public RaceEvent Add<T>(RaceEventKind kind, double t, int entryId, int carIdx, T payload, object? attachment = null,
        EventQuality quality = EventQuality.None, ValueOrigin origin = ValueOrigin.Observed) where T : unmanaged
    {
        var e = RaceEvent.Create(++_seq, kind, t, 0, entryId, carIdx, origin, quality, in payload, attachment);
        Events.Add(e);
        return e;
    }

    public RaceHistoryState Fold() => RaceReducer.ApplyAll(Empty, Events);

    public RaceEvent SessionStart(double t) => Add(RaceEventKind.RaceSessionStarted, t, -1, -1,
        new SessionStartedPayload { SubSessionId = 0, Session = SessionKind.Race, EndRule = RaceEndRule.Time, TimeTotalSeconds = 21600 },
        new SessionDescriptor { TrackName = "Test Track" });

    public RaceEvent SessionEnd(double t, SessionEndReason reason) =>
        Add(RaceEventKind.RaceSessionEnded, t, -1, -1, new SessionEndedPayload { Reason = reason });

    public RaceEvent Register(EntryIdentity id, double t) => Add(RaceEventKind.EntryRegistered, t, -1, id.CarIdx,
        new EntryRegisteredPayload { TeamId = id.TeamId, KeyKind = id.Key.Kind, IsAi = id.IsAi, IsSpectator = id.IsSpectator, IsPaceCar = id.IsPaceCar, SessionInfoVersion = 1 },
        id);

    public RaceEvent IdentityChanged(int carIdx, EntryIdentity id, double t) => Add(RaceEventKind.EntryIdentityChanged, t, -1, carIdx,
        new EntryIdentityChangedPayload { SessionInfoVersion = 2 }, id);

    public RaceEvent Lap(int carIdx, int lap, double crossing, double lapTime, LapTimeSource source = LapTimeSource.SdkLastLap,
        int entryId = -1, EventQuality quality = EventQuality.Interpolated) => Add(RaceEventKind.LapCompleted, crossing + 0.5, entryId, carIdx,
        new LapCompletedPayload { LapNumber = lap, CrossingTime = crossing, LapTime = lapTime, Source = source, Position = 1, ClassPosition = 1 },
        null, quality, ValueOrigin.Measured);

    // Pit transitions; <c>quality</c> as PitStateTracker writes it (PIT-01): AfterGap after an update gap of the visit,
    // AfterGap | Partial for a visit whose entry was missed in a gap.
    public RaceEvent PitIn(int carIdx, int visit, double t, int lap, EventQuality quality = EventQuality.None) =>
        Add(RaceEventKind.PitEntered, t, -1, carIdx, new PitTransitionPayload { VisitNumber = visit, Lap = lap, LapDistPct = 0.95 }, null, quality);

    public RaceEvent StallIn(int carIdx, int visit, double t, int lap, EventQuality quality = EventQuality.None) =>
        Add(RaceEventKind.PitStallReached, t, -1, carIdx, new PitTransitionPayload { VisitNumber = visit, Lap = lap, Stall = StallDetection.StationaryInferred }, null, quality);

    public RaceEvent StallOut(int carIdx, int visit, double t, int lap, double stationary, EventQuality quality = EventQuality.None) =>
        Add(RaceEventKind.PitStallLeft, t, -1, carIdx, new PitTransitionPayload { VisitNumber = visit, Lap = lap, StationarySeconds = stationary }, null, quality);

    public RaceEvent PitOut(int carIdx, int visit, double t, int lap, EventQuality quality = EventQuality.None) =>
        Add(RaceEventKind.PitExited, t, -1, carIdx, new PitTransitionPayload { VisitNumber = visit, Lap = lap, LapDistPct = 0.05 }, null, quality);

    /// <summary>The visit summary; like PitStateTracker, Λ only when neither AfterGap nor Partial (entry and exit both seen).</summary>
    public RaceEvent PitDone(int carIdx, int visit, double entry, double stallStart, double stallEnd, double exit, int entryLap, int exitLap,
        VisitKind kind = VisitKind.Stop, EventQuality quality = EventQuality.None) => Add(RaceEventKind.PitVisitCompleted,
        double.IsNaN(exit) ? entry : exit + 0.5, -1, carIdx,
        new PitVisitCompletedPayload
        {
            VisitNumber = visit, EntryTime = entry, StallStart = stallStart, StallEnd = stallEnd, ExitTime = exit,
            LaneSeconds = (quality & (EventQuality.AfterGap | EventQuality.Partial)) == 0 ? exit - entry : double.NaN,
            StationarySeconds = stallEnd - stallStart, EntryLap = entryLap, ExitLap = exitLap, Kind = kind,
        }, null, quality);

    public RaceEvent Flag(double t, RacePhase phase, uint flags) =>
        Add(RaceEventKind.RaceFlagChanged, t, -1, -1, new RaceFlagChangedPayload { NewFlags = flags, NewPhase = phase });

    /// <summary>The gap, timed at its end (its start when the end is unknown).</summary>
    public RaceEvent Gap(GapReason reason, double from, double to, ulong dropped = 0) =>
        Add(RaceEventKind.TelemetryGapDetected, double.IsNaN(to) ? from : to, -1, -1,
            new TelemetryGapPayload { Reason = reason, FromSessionTime = from, ToSessionTime = to, Dropped = dropped });

    public RaceEvent Results(int version, params (int CarIdx, int Laps)[] rows) => Add(RaceEventKind.ResultsSnapshotObserved,
        Events.Count == 0 ? 0 : Events[^1].Header.SessionTime, -1, -1,
        new ResultsSnapshotPayload { SessionInfoVersion = version, RowCount = rows.Length },
        new ResultsSnapshot(version, rows.Select(r => new ResultsRow { CarIdx = r.CarIdx, LapsComplete = r.Laps }).ToImmutableArray()));

    public RaceEvent DriverChange(int carIdx, DriverIdentity driver, double t, int visit = -1, DriverChangeMethod method = DriverChangeMethod.SessionInfo) =>
        Add(RaceEventKind.DriverChanged, t, -1, carIdx,
            new DriverChangedPayload { NewUserId = driver.UserId, VisitNumber = visit, Method = method, SessionInfoVersion = 3 },
            driver, visit < 0 ? EventQuality.Inferred : EventQuality.None);

    public RaceEvent Own(int entryId, OwnEntrySource source, double t) =>
        Add(RaceEventKind.OwnEntryAssigned, t, entryId, -1, new OwnEntryAssignedPayload { Source = source }, null, EventQuality.None,
            source == OwnEntrySource.User ? ValueOrigin.Manual : ValueOrigin.Observed);

    public RaceEvent Watch(int entryId, bool watched, double t) =>
        Add(RaceEventKind.WatchlistChanged, t, entryId, -1, new WatchlistChangedPayload { Watched = watched }, null, EventQuality.None, ValueOrigin.Manual);

    public RaceEvent Refuel(int carIdx, int visit, double start, double end, double liters) =>
        Add(RaceEventKind.RefuelObserved, end, -1, carIdx,
            new RefuelObservedPayload { VisitNumber = visit, StartTime = start, EndTime = end, Liters = liters, RateLps = liters / (end - start) },
            null, EventQuality.None, ValueOrigin.Measured);

    public RaceEvent OwnService(int carIdx, int visit, double t, double serviceSeconds) =>
        Add(RaceEventKind.OwnPitServiceObserved, t, -1, carIdx,
            new OwnPitServicePayload { VisitNumber = visit, ServiceSeconds = serviceSeconds, Available = ServiceFields.ServiceTime },
            null, EventQuality.None, ValueOrigin.Measured);

    /// <summary>Entry 0 = team A (slot 3), entry 1 = team B (slot 5): one visit of A with a driver change, a caution, a gap, results, race end.</summary>
    public static Script RichRace()
    {
        var s = new Script();
        s.SessionStart(0);
        s.Flag(0, RacePhase.Green, 0x0004);
        s.Register(TeamA, 0);
        s.Register(TeamB, 0);
        s.Own(0, OwnEntrySource.Auto, 0);
        s.Watch(1, true, 1);
        for (int k = 1; k <= 5; k++)
        {
            s.Lap(3, k, 100 * k, 100);
            if (k != 5) s.Lap(5, k, 100 * k + 2, 100);   // lap 5 of B is lost
        }
        s.Flag(520, RacePhase.Caution, 0x4000);
        s.PitIn(3, 1, 560, 6);
        s.StallIn(3, 1, 565, 6);
        s.StallOut(3, 1, 590, 6, 25);
        s.Refuel(3, 1, 566, 583, 42.5);
        s.OwnService(3, 1, 589, 24);
        s.PitOut(3, 1, 600, 6);
        s.PitDone(3, 1, 560, 565, 590, 600, 6, 6);
        s.DriverChange(3, DriverA2, 640, visit: 1);
        s.Flag(650, RacePhase.Green, 0x0004);
        s.Lap(3, 6, 700, 140);
        s.Lap(5, 6, 702, 100);
        s.Gap(GapReason.SourceLost, 720, 760);
        s.Results(2, (3, 6), (5, 6));
        s.Lap(3, 7, 800, 100);
        s.Lap(5, 7, 802, 100);
        s.SessionEnd(900, SessionEndReason.Checkered);
        return s;
    }

    /// <summary>Team A: laps 1..20 at 100·k; visit 1 enters at 1080, stall 1085–1110, exits at 1120 (pit lane across the line).</summary>
    public static Script TwoStints()
    {
        var s = new Script();
        s.Register(TeamA, 0);
        for (int k = 1; k <= 10; k++) s.Lap(3, k, 100 * k, 100);
        s.PitIn(3, 1, 1080, 11);
        s.StallIn(3, 1, 1085, 11);
        s.Lap(3, 11, 1100, 100);
        s.StallOut(3, 1, 1110, 11, 25);
        s.PitOut(3, 1, 1120, 12);
        s.PitDone(3, 1, 1080, 1085, 1110, 1120, 11, 12);
        for (int k = 12; k <= 20; k++) s.Lap(3, k, 100 * k, 100);
        return s;
    }

    public static RaceEvent WithSeq(in RaceEvent e, long seq) => new(e.Header with { Seq = seq }, e.Payload, e.Attachment);

    /// <summary>The history thread's protocol (HIST-03): offer Seq = LastSeq + 1; a duplicate does not consume it.</summary>
    public static RaceHistoryState Offer(RaceHistoryState s, in RaceEvent e)
    {
        var stamped = WithSeq(e, s.LastSeq + 1);
        return RaceReducer.Apply(s, in stamped);
    }

    public static string Hash(RaceHistoryState s) => CanonicalHash.Compute(s);

    /// <summary>The projection without the fold counters.</summary>
    public static RaceHistoryState Normalize(RaceHistoryState s) => s with { Counters = default };

    public static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "ApexHUD.sln"))) return dir.FullName;
        throw new InvalidOperationException("ApexHUD.sln not found above " + AppContext.BaseDirectory);
    }
}
