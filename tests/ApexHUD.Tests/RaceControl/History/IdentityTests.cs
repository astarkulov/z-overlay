using System.IO;
using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.RaceControl.History.Reducers;
using Xunit;

namespace ApexHUD.Tests.RaceControl.History;

/// <summary>
/// HIST-01: identity (05 §3). CarIdx is a slot, not an identity; slot reuse closes the old holder with "end unknown"
/// (05 §3.3, SC-11); OwnEntryId is assigned once per timeline or by the user, never by the camera (05 §3.2, SC-20, SC-21).
/// Expected values are scenario literals; identities are synthetic.
/// </summary>
public class IdentityTests
{
    private static readonly EntryIdentity TeamC = Script.Team(1003, 7, "33", Script.Driver(9010, "Driver C1"));

    // ================================================================ registration

    [Fact]
    public void Entries_get_ids_in_registration_order_and_slots_map_to_them()
    {
        var s = new Script();
        s.Register(Script.TeamA, 0);   // seq 1
        s.Register(Script.TeamB, 0);   // seq 2
        var st = s.Fold();

        Assert.Equal(2, st.Entries.Length);
        Assert.Equal((0, 1), (st.Entries[0].EntryId, st.Entries[1].EntryId));
        Assert.Equal("T1001", st.Entries[0].Identity.Key.Canonical);
        Assert.Equal(0, st.EntryIdByCarIdx[3]);
        Assert.Equal(1, st.EntryIdByCarIdx[5]);
        Assert.Equal(62, st.EntryIdByCarIdx.Count(x => x == -1));
        Assert.Equal(new SlotSpan(3, 1), Assert.Single(st.Entries[0].Slots));
        Assert.Equal(2, st.Drivers.Length);
        Assert.Equal((0, 0), (st.Drivers[0].DriverId, st.Drivers[0].EntryId));
        Assert.Equal((1, 1), (st.Drivers[1].DriverId, st.Drivers[1].EntryId));
        Assert.Equal(0, st.Entries[0].CurrentDriverId);
        Assert.Single(st.Entries[0].Stints);
        Assert.True(RaceReducer.IsOpen(st.Entries[0].Stints[0]));
    }

    [Fact]
    public void Driver_change_in_a_team_keeps_the_entry()
    {
        var s = new Script();
        s.Register(Script.TeamA, 0);
        s.Lap(3, 1, 100, 100);
        s.DriverChange(3, Script.DriverA2, 150);
        s.Lap(3, 2, 200, 100);
        var st = s.Fold();

        Assert.Single(st.Entries);
        Assert.Equal(2, st.Drivers.Length);
        var en = st.Entries[0];
        Assert.Equal(1, en.CurrentDriverId);
        Assert.Equal(new[] { 0, 1 }, en.Stints[0].DriverIds);   // unbound change: both drivers in the stint
        Assert.Equal((0, 1), (en.Laps[0].DriverId, en.Laps[1].DriverId));
        Assert.Equal(150.0, en.DriverSpells[0].EndTime);
        Assert.Equal((1, 150.0, 1), (en.DriverSpells[1].DriverId, en.DriverSpells[1].StartTime, en.DriverSpells[1].StartLap));
    }

    [Fact]
    public void Slot_level_keys_get_the_seq_of_first_registration_and_car_number_keeps_leading_zeros()
    {
        var s = new Script();
        s.Register(Script.Ai(3, "07"), 0);   // seq 1
        s.Register(Script.Ai(4, "7"), 0);    // seq 2
        s.Register(Script.Ai(3, "07"), 5);   // seq 3: re-extraction of the same AI car → duplicate
        var st = s.Fold();

        Assert.Equal(2, st.Entries.Length);
        Assert.Equal("C3:07:1", st.Entries[0].Identity.Key.Canonical);
        Assert.Equal("C4:7:2", st.Entries[1].Identity.Key.Canonical);
        Assert.Equal(1, st.Counters.DuplicatesSkipped);
    }

    [Fact]
    public void Event_with_entry_id_wins_over_its_car_idx()
    {
        var s = new Script();
        s.Register(Script.TeamA, 0);
        s.IdentityChanged(3, Script.Team(1004, 3, "44"), 50);
        s.Lap(3, 1, 100, 100, entryId: 0);   // resolved by the history thread to entry 0 before the change
        s.Lap(3, 1, 101, 101);               // by slot: the new holder, entry 1
        var st = s.Fold();
        Assert.Equal(101.0, st.Entries[1].Laps[0].CrossingTime);
        Assert.Equal(100.0, st.Entries[0].Laps[0].CrossingTime);
    }

    // ================================================================ T-HIST-07: EntryIdentityChanged (SC-11)

    [Fact]
    public void T_HIST_07_slot_reuse_closes_open_visit_with_end_unknown_and_registers_the_new_entry()
    {
        var s = new Script();
        s.Register(Script.Team(1001, 7, "07", Script.DriverA1), 0);   // seq 1
        for (int k = 1; k <= 3; k++) s.Lap(7, k, 100 * k, 100);       // seq 2..4
        s.PitIn(7, 1, 350, 4);                                         // seq 5: visit open, stint 1 ended at its entry
        var change = s.IdentityChanged(7, TeamC, 400);                // seq 6
        s.Register(TeamC, 400);                                        // seq 7: duplicate of the new registration
        s.Lap(7, 1, 500, 100);                                         // seq 8: goes to the new entry
        var st = s.Fold();

        Assert.Equal(2, st.Entries.Length);
        var old = st.Entries[0];
        var visit = Assert.Single(old.Visits);
        Assert.Equal(VisitEnd.EndUnknown, visit.End);
        Assert.True(visit.Quality.HasFlag(EventQuality.Partial));
        Assert.True(double.IsNaN(visit.ExitTime));
        Assert.Equal(EntryStatus.Left, old.Status);
        Assert.True(old.Coverage.Flags.HasFlag(CoverageFlags.PartialEnd));
        Assert.Equal(new SlotSpan(7, 1, 6), Assert.Single(old.Slots));
        Assert.Equal(3, old.Laps.Count);
        Assert.DoesNotContain(old.Stints, RaceReducer.IsOpen);
        Assert.Equal(350.0, old.DriverSpells[0].EndTime);   // the driver's spell ends where the entry was last seen: pit entry at 350

        var neu = st.Entries[1];
        Assert.Equal("T1003", neu.Identity.Key.Canonical);
        Assert.Equal(1, st.EntryIdByCarIdx[7]);
        Assert.Equal(new SlotSpan(7, 6), Assert.Single(neu.Slots));
        Assert.Equal(500.0, Assert.Single(neu.Laps).CrossingTime);
        Assert.Equal(1, st.Counters.DuplicatesSkipped);
        Assert.Contains(st.EventLog, x => x.Kind == RaceEventKind.EntryIdentityChanged && x.EntryId == 1 && x.Seq == change.Seq);
    }

    [Fact]
    public void T_HIST_07_slot_reuse_closes_open_stint_with_end_unknown()
    {
        var s = new Script();
        s.Register(Script.Team(1001, 7, "07", Script.DriverA1), 0);
        s.Lap(7, 1, 100, 100);
        s.Lap(7, 2, 200, 100);
        s.IdentityChanged(7, TeamC, 250);
        var old = s.Fold().Entries[0];

        var st = Assert.Single(old.Stints);
        Assert.False(RaceReducer.IsOpen(st));
        Assert.True(st.Coverage.HasFlag(CoverageFlags.PartialEnd));
        Assert.True(double.IsNaN(st.EndTime));
        Assert.Equal(0, st.EndVisit);
        Assert.Equal(2, st.Laps);
    }

    [Fact]
    public void T_HIST_07_identity_change_replayed_or_reextracted_is_a_duplicate()
    {
        var s = new Script();
        s.Register(Script.Team(1001, 7, "07"), 0);
        var change = s.IdentityChanged(7, TeamC, 400);
        var st = s.Fold();

        var same = RaceReducer.Apply(st, in change);
        Assert.Equal(1, same.Counters.DuplicatesSkipped);
        var fresh = Script.WithSeq(change, st.LastSeq + 1);
        var again = RaceReducer.Apply(st, in fresh);
        Assert.Equal(1, again.Counters.DuplicatesSkipped);
        Assert.Equal(Script.Hash(Script.Normalize(st)), Script.Hash(Script.Normalize(again)));
    }

    [Fact]
    public void Known_key_in_another_slot_moves_the_entry_instead_of_creating_one()
    {
        var s = new Script();
        s.Register(Script.Team(1001, 7, "07"), 0);   // seq 1
        s.Lap(7, 1, 100, 100);                       // seq 2
        s.IdentityChanged(7, TeamC, 150);           // seq 3: A leaves slot 7
        s.Register(Script.Team(1001, 9, "07"), 300); // seq 4: A rejoins in slot 9
        s.Lap(9, 2, 400, 100);                       // seq 5
        var st = s.Fold();

        Assert.Equal(2, st.Entries.Length);
        var a = st.Entries[0];
        Assert.Equal(new[] { new SlotSpan(7, 1, 3), new SlotSpan(9, 4) }, a.Slots);
        Assert.Equal(0, st.EntryIdByCarIdx[9]);
        Assert.Equal(1, st.EntryIdByCarIdx[7]);
        Assert.NotEqual(EntryStatus.Left, a.Status);
        Assert.Equal(2, a.Stints.Count);
        Assert.True(a.Stints[0].Coverage.HasFlag(CoverageFlags.PartialEnd));
        Assert.Equal(CoverageFlags.PartialStart, a.Stints[1].Coverage);   // its time away is unknown
        Assert.Equal(new[] { 1, 2 }, a.Laps.Select(l => l.LapNumber));
        Assert.Equal(2, a.Laps[1].StintNumber);
    }

    // ================================================================ T-HIST-09: OwnEntryId (SC-20, SC-21)

    [Fact]
    public void T_HIST_09_own_entry_is_set_once_by_the_router_and_never_by_other_events()
    {
        var s = new Script();
        s.Register(Script.TeamA, 0);
        s.Register(Script.TeamB, 0);
        s.Own(0, OwnEntrySource.Auto, 0);
        var afterAuto = s.Fold();
        // What a camera following car B would make the extractor emit: nothing about "our" team changes.
        s.Own(1, OwnEntrySource.Auto, 10);                 // second Auto in the same timeline: ignored
        for (int k = 1; k <= 3; k++) s.Lap(5, k, 100 * k + 2, 100);
        s.PitIn(5, 1, 330, 4);
        s.DriverChange(5, Script.Driver(9020, "Driver B2"), 340, visit: 1);
        s.IdentityChanged(3, Script.Team(1005, 3, "55"), 350);   // our slot is reused by someone else
        s.Watch(1, true, 360);
        var st = s.Fold();

        Assert.Equal(0, afterAuto.OwnEntryId);
        Assert.Equal(OwnEntrySource.Auto, afterAuto.OwnEntrySource);
        Assert.Equal(0, st.OwnEntryId);                    // an EntryId, not a CarIdx: unaffected by slot reuse
        Assert.Equal(OwnEntrySource.Auto, st.OwnEntrySource);
        Assert.Equal(new[] { 1 }, st.Watchlist);
    }

    [Fact]
    public void T_HIST_09_user_choice_overrides_and_later_auto_does_not()
    {
        var s = new Script();
        s.Register(Script.TeamA, 0);
        s.Register(Script.TeamB, 0);
        s.Own(0, OwnEntrySource.Auto, 0);
        s.Own(1, OwnEntrySource.User, 50);
        s.Own(0, OwnEntrySource.Auto, 60);
        var st = s.Fold();
        Assert.Equal(1, st.OwnEntryId);
        Assert.Equal(OwnEntrySource.User, st.OwnEntrySource);

        s.Own(-1, OwnEntrySource.User, 70);   // the user clears the choice
        var cleared = s.Fold();
        Assert.Null(cleared.OwnEntryId);
        Assert.Equal(OwnEntrySource.User, cleared.OwnEntrySource);
    }

    [Fact]
    public void T_HIST_09_user_clear_is_not_overridden_by_a_later_auto()
    {
        // DL-021: Auto(0), User(−1), Auto(1) — the explicit clear stands; before the fix the last Auto gave OwnEntryId 1.
        var s = new Script();
        s.Register(Script.TeamA, 0);
        s.Register(Script.TeamB, 0);
        s.Own(0, OwnEntrySource.Auto, 0);
        s.Own(-1, OwnEntrySource.User, 50);
        var lateAuto = s.Own(1, OwnEntrySource.Auto, 60);
        s.Own(0, OwnEntrySource.Auto, 70);
        var st = s.Fold();

        Assert.Null(st.OwnEntryId);
        Assert.Equal(OwnEntrySource.User, st.OwnEntrySource);
        // The ignored Autos are applied events (natural key Seq) without a projection change: counted, not duplicates.
        Assert.Equal(6, st.Counters.EventsApplied);
        Assert.Equal(0, st.Counters.DuplicatesSkipped);
        Assert.DoesNotContain(st.EventLog, x => x.Seq == lateAuto.Seq);

        // A clear before any assignment also stands (the user said "no own car" before the router spoke).
        var t = new Script();
        t.Register(Script.TeamA, 0);
        t.Own(-1, OwnEntrySource.User, 0);
        t.Own(0, OwnEntrySource.Auto, 1);
        var st2 = t.Fold();
        Assert.Null(st2.OwnEntryId);
        Assert.Equal(OwnEntrySource.User, st2.OwnEntrySource);

        // A new user choice after the clear still applies.
        s.Own(1, OwnEntrySource.User, 80);
        var chosen = s.Fold();
        Assert.Equal(1, chosen.OwnEntryId);
        Assert.Equal(OwnEntrySource.User, chosen.OwnEntrySource);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void T_HIST_09_spectator_or_pace_car_is_never_assigned_automatically(bool spectator, bool paceCar)
    {
        var s = new Script();
        s.Register(Script.Team(1006, 0, "0", spectator: spectator, paceCar: paceCar), 0);
        s.Own(0, OwnEntrySource.Auto, 0);
        var st = s.Fold();
        Assert.Null(st.OwnEntryId);
        Assert.Equal(OwnEntrySource.Unknown, st.OwnEntrySource);
    }

    [Fact]
    public void T_HIST_09_reducers_never_read_the_camera()
    {
        var dir = Path.Combine(Script.RepoRoot(), "Core", "RaceControl", "History", "Reducers");
        foreach (var file in Directory.GetFiles(dir, "*.cs"))
        {
            var code = ReducerTests.StripComments(File.ReadAllText(file));
            Assert.DoesNotContain("Camera", code, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("CamCar", code, StringComparison.OrdinalIgnoreCase);
        }
    }
}
