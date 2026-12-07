using System.Collections.Immutable;
using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.RaceControl.History.Reducers;
using Xunit;

namespace ApexHUD.Tests.RaceControl.History;

/// <summary>
/// HIST-02: tyre history from marks and the tyre-age range (04 §6.2, 05 §6.2, 07 §5.4; T-HIST-04, E8, SC-05) and tyres
/// after a long absence (06 §14.4, DL-022). Expected values are literals worked out by hand from the scripts (lap k crosses
/// at 100·k s; a stop after lap L changes tyres with L laps completed, <see cref="TyreRace"/>) — e.g. E8: 141 − 128 = 13,
/// 141 − 100 = 41 — or invariants; never the output of the code under test.
/// </summary>
public class TireAgeTests
{
    // ================================================================ the formula (07 §5.4), literal table

    [Theory]
    [Trait("Test", "E8")]
    [InlineData(100, 128, 0, 141, TireAgeKind.Range, 13, 41)]      // E8
    [InlineData(100, -1, 0, 141, TireAgeKind.Exact, 41, 41)]       // no v_unk
    [InlineData(100, 100, 0, 141, TireAgeKind.Exact, 41, 41)]      // v_unk at the same lap adds nothing
    [InlineData(128, -1, 0, 141, TireAgeKind.Exact, 13, 13)]       // 4 tyres seen at the 128 visit
    [InlineData(-1, -1, 20, 141, TireAgeKind.AtLeast, 121, double.PositiveInfinity)]  // no v_known: "≥ 121"
    [InlineData(-1, 128, 0, 141, TireAgeKind.AtLeast, 13, double.PositiveInfinity)]   // no v_known, last unobserved visit
    public void Wheel_age_follows_07_5_4(int known, int uncertain, int start, double laps, TireAgeKind kind, double lo, double hi)
    {
        var age = TireReducer.WheelAge(new WheelAgeBasis(known, uncertain, start), laps);
        Assert.Equal(new TireAgeRange(kind, lo, hi), age);
    }

    [Theory]
    [InlineData(-1, -1, -1, 141)]          // no basis: "?"
    [InlineData(150, -1, 0, 141)]          // change after now
    [InlineData(100, 150, 0, 141)]         // uncertain visit after now
    [InlineData(-1, -1, 160, 141)]         // history starts after now
    [InlineData(100, 128, 0, double.NaN)]  // laps now unknown
    [InlineData(100, 128, 0, -1)]
    public void Wheel_age_is_unknown_without_a_usable_basis(int known, int uncertain, int start, double laps)
    {
        var age = TireReducer.WheelAge(new WheelAgeBasis(known, uncertain, start), laps);
        Assert.Equal(TireAgeKind.Unknown, age.Kind);
        Assert.True(double.IsNaN(age.Low) && double.IsNaN(age.High));   // never 0 (04 §3)
    }

    [Fact]
    public void Car_age_is_the_envelope_of_the_wheels_and_one_unknown_wheel_makes_it_unknown()
    {
        var exact41 = new WheelAgeBasis(100, -1, 0);
        var exact13 = new WheelAgeBasis(128, -1, 0);
        var two = new TireHistory { FrontLeft = exact13, RearLeft = exact13, FrontRight = exact41, RearRight = exact41 };
        Assert.Equal(new TireAgeRange(TireAgeKind.Range, 13, 41), TireReducer.Age(two, 141));

        var four = new TireHistory { FrontLeft = exact13, RearLeft = exact13, FrontRight = exact13, RearRight = exact13 };
        Assert.Equal(new TireAgeRange(TireAgeKind.Exact, 13, 13), TireReducer.Age(four, 141));

        var open = two with { RearRight = new WheelAgeBasis(-1, -1, 20) };
        Assert.Equal(new TireAgeRange(TireAgeKind.AtLeast, 13, double.PositiveInfinity), TireReducer.Age(open, 141));

        Assert.False(TireReducer.Age(two with { RearRight = new WheelAgeBasis(-1, -1, -1) }, 141).IsKnown);
        Assert.False(TireReducer.Age(TireHistory.Empty, 141).IsKnown);
    }

    // ================================================================ T-HIST-04 / E8: tyres from marks through the fold

    [Fact]
    [Trait("Test", "E8")]
    [Trait("Test", "T-HIST-04")]
    public void E8_four_tyres_at_lap_100_unobserved_visit_at_128_now_141_gives_13_to_41()
    {
        var s = TyreRace.Build(141, 100, 128);
        PitWall.Add(s, ObservationTests.M1, 0, 1, PitWall.Four, 10080);
        var tires = s.Fold().Entries[0].Tires;

        AssertAllWheels(tires, new WheelAgeBasis(100, 128, 0));
        Assert.Equal(new TireAgeRange(TireAgeKind.Range, 13, 41), TireReducer.Age(tires, 141));

        Assert.Equal(2, tires.Visits.Count);
        Assert.Equal(new TireVisitOutcome(1, 100, TyreChangeOutcome.Changed, TyreChangeOutcome.Changed,
            TyreChangeOutcome.Changed, TyreChangeOutcome.Changed, ValueOrigin.Manual), tires.Visits[0]);
        Assert.Equal(new TireVisitOutcome(2, 128, TyreChangeOutcome.Unknown, TyreChangeOutcome.Unknown,
            TyreChangeOutcome.Unknown, TyreChangeOutcome.Unknown, ValueOrigin.Unknown), tires.Visits[1]);
    }

    [Fact]
    [Trait("Test", "E8")]
    [Trait("Test", "T-HIST-04")]
    public void E8_after_four_tyres_on_the_unobserved_visit_the_age_is_exact()
    {
        var s = TyreRace.Build(141, 100, 128);
        PitWall.Add(s, ObservationTests.M1, 0, 1, PitWall.Four, 10080);
        PitWall.Add(s, ObservationTests.M2, 0, 2, PitWall.Four, 12880);
        var tires = s.Fold().Entries[0].Tires;
        AssertAllWheels(tires, new WheelAgeBasis(128, -1, 0));
        Assert.Equal(new TireAgeRange(TireAgeKind.Exact, 13, 13), TireReducer.Age(tires, 141));

        // "Не меняли (подтверждено)" on the 128 visit instead: NotChanged does not reset the age → exact 41.
        var c = TyreRace.Build(141, 100, 128);
        PitWall.Add(c, ObservationTests.M1, 0, 1, PitWall.Four, 10080);
        PitWall.Add(c, ObservationTests.M2, 0, 2, PitWall.NotChanged, 12880);
        var confirmed = c.Fold().Entries[0].Tires;
        AssertAllWheels(confirmed, new WheelAgeBasis(100, -1, 0));
        Assert.Equal(new TireAgeRange(TireAgeKind.Exact, 41, 41), TireReducer.Age(confirmed, 141));
    }

    [Fact]
    [Trait("Test", "T-HIST-04")]
    public void Jacked_up_only_is_possibly_changed_not_four_tyres()
    {
        // 04 §6.2 "Поднимали ≠ 4 шины": PW-01 alone keeps the age a range.
        var s = TyreRace.Build(141, 100, 128);
        PitWall.Add(s, ObservationTests.M1, 0, 1, PitWall.Four, 10080);
        PitWall.Add(s, ObservationTests.M2, 0, 2, PitWall.Jacked, 12880);
        var tires = s.Fold().Entries[0].Tires;

        var v2 = tires.Visits[1];
        Assert.Equal(TyreChangeOutcome.PossiblyChanged, v2.FrontLeft);
        Assert.Equal(TyreChangeOutcome.PossiblyChanged, v2.RearRight);
        Assert.Equal(ValueOrigin.Manual, v2.Origin);
        AssertAllWheels(tires, new WheelAgeBasis(100, 128, 0));
        Assert.Equal(new TireAgeRange(TireAgeKind.Range, 13, 41), TireReducer.Age(tires, 141));

        // The possible set is recorded as "possibly", not as a known one.
        Assert.Equal(3, tires.Sets.Count);
        Assert.Equal(WheelKnowledge.Possibly, tires.Sets[2].FrontLeft);
        Assert.Equal(WheelKnowledge.Known, tires.Sets[1].FrontLeft);
    }

    [Theory]
    [Trait("Test", "T-HIST-04")]
    [InlineData(0)]   // no mark at all
    [InlineData(1)]   // PW-10 "Пропущено"
    [InlineData(2)]   // PW-06 refuel only says nothing about tyres
    public void Not_seen_is_unknown_not_not_changed(int variant)
    {
        // 04 §6.2 "Не видели ≠ не делали": the age after such a visit is a range, never the old count as certain.
        var s = TyreRace.Build(141, 100, 128);
        PitWall.Add(s, ObservationTests.M1, 0, 1, PitWall.Four, 10080);
        if (variant == 1) PitWall.Add(s, ObservationTests.M2, 0, 2, PitWall.Missed, 12880);
        if (variant == 2) PitWall.Add(s, ObservationTests.M2, 0, 2, PitWall.RefuelOnly, 12880);
        var tires = s.Fold().Entries[0].Tires;

        var v2 = tires.Visits[1];
        Assert.Equal(TyreChangeOutcome.Unknown, v2.FrontLeft);
        Assert.Equal(TyreChangeOutcome.Unknown, v2.FrontRight);
        Assert.Equal(TyreChangeOutcome.Unknown, v2.RearLeft);
        Assert.Equal(TyreChangeOutcome.Unknown, v2.RearRight);
        Assert.Equal(ValueOrigin.Unknown, v2.Origin);
        AssertAllWheels(tires, new WheelAgeBasis(100, 128, 0));
        Assert.Equal(2, tires.Sets.Count);   // no set is invented for an unobserved visit
    }

    [Fact]
    [Trait("Test", "T-HIST-04")]
    public void Two_tyres_change_the_pair_and_the_other_pair_continues()
    {
        var s = TyreRace.Build(141, 100, 128);
        PitWall.Add(s, ObservationTests.M1, 0, 1, PitWall.Four, 10080);
        PitWall.Add(s, ObservationTests.M2, 0, 2, PitWall.Two(TwoTyrePreset.Left), 12880);
        var tires = s.Fold().Entries[0].Tires;

        Assert.Equal(new WheelAgeBasis(128, -1, 0), tires.FrontLeft);
        Assert.Equal(new WheelAgeBasis(128, -1, 0), tires.RearLeft);
        Assert.Equal(new WheelAgeBasis(100, -1, 0), tires.FrontRight);
        Assert.Equal(new WheelAgeBasis(100, -1, 0), tires.RearRight);
        Assert.Equal(TyreChangeOutcome.NotChanged, tires.Visits[1].FrontRight);
        Assert.Equal(new TireAgeRange(TireAgeKind.Exact, 13, 13), TireReducer.WheelAge(tires.FrontLeft, 141));
        Assert.Equal(new TireAgeRange(TireAgeKind.Exact, 41, 41), TireReducer.WheelAge(tires.FrontRight, 141));
        Assert.Equal(new TireAgeRange(TireAgeKind.Range, 13, 41), TireReducer.Age(tires, 141));

        var set = tires.Sets[^1];
        Assert.Equal((WheelKnowledge.Known, WheelKnowledge.Known, WheelKnowledge.Known, WheelKnowledge.Known),
            (set.FrontLeft, set.FrontRight, set.RearLeft, set.RearRight));   // right pair: still the known set of visit 1
    }

    [Fact]
    [Trait("Test", "T-HIST-04")]
    public void Partial_observation_records_only_what_was_seen()
    {
        // PW-09 with FL seen changed: FL exact, the rest unknown ("остальное — неизвестно").
        var partial = new ObservationMarks { Kinds = ObservationKindSet.Partial, Wheels = WheelSet.FrontLeft };
        var s = TyreRace.Build(141, 100, 128);
        PitWall.Add(s, ObservationTests.M1, 0, 1, PitWall.Four, 10080);
        PitWall.Add(s, ObservationTests.M2, 0, 2, partial, 12880);
        var tires = s.Fold().Entries[0].Tires;

        Assert.Equal(new WheelAgeBasis(128, -1, 0), tires.FrontLeft);
        Assert.Equal(new WheelAgeBasis(100, 128, 0), tires.FrontRight);
        Assert.Equal(TyreChangeOutcome.Unknown, tires.Visits[1].RearRight);

        // The same with the car jacked up: the unseen wheels are "possibly changed".
        var jacked = partial with { Kinds = ObservationKindSet.Partial | ObservationKindSet.JackedUp };
        var j = TyreRace.Build(141, 100, 128);
        PitWall.Add(j, ObservationTests.M1, 0, 1, PitWall.Four, 10080);
        PitWall.Add(j, ObservationTests.M2, 0, 2, jacked, 12880);
        var jt = j.Fold().Entries[0].Tires;
        Assert.Equal(TyreChangeOutcome.Changed, jt.Visits[1].FrontLeft);
        Assert.Equal(TyreChangeOutcome.PossiblyChanged, jt.Visits[1].RearRight);
        Assert.Equal(new WheelAgeBasis(100, 128, 0), jt.RearRight);
    }

    [Fact]
    [Trait("Test", "T-HIST-04")]
    public void Lap_of_an_unobserved_visit_after_a_gap_is_unknown_until_the_next_lap_is_seen()
    {
        // Lap 105 at 10 500, a 5 s gap at 10 510, then an unobserved stop (stall 10 530). Whether a crossing hid in the gap
        // is not known until lap 106 is seen: "?" first, then 106 − 1 = 105 laps done → 110 − 105 = 5, 110 − 100 = 10.
        var s = TyreRace.Build(105, 100);
        PitWall.Add(s, ObservationTests.M1, 0, 1, PitWall.Four, 10080);
        s.Gap(GapReason.Reconnect, 10510, 10515);
        TyreRace.Stop(s, 2, 105);
        var pending = s.Fold().Entries[0].Tires;
        s.Lap(3, 106, 10600, 100);
        var seen = s.Fold().Entries[0].Tires;

        AssertAllWheels(pending, new WheelAgeBasis(-1, -1, -1));
        AssertAllWheels(seen, new WheelAgeBasis(100, 105, 0));
        Assert.Equal(new TireAgeRange(TireAgeKind.Range, 5, 10), TireReducer.Age(seen, 110));
    }

    [Fact]
    [Trait("Test", "T-HIST-04")]
    public void A_lap_that_crossed_at_the_moment_of_the_change_counts_as_done()
    {
        // Stall start exactly at the lap 30 crossing (3 000): 30 laps done → at lap 40 the age is 40 − 30 = 10.
        var s = TyreRace.Build(29);
        s.Lap(3, 30, 3000, 100);
        s.PitIn(3, 1, 2990, 30);
        s.StallIn(3, 1, 3000, 31);
        s.StallOut(3, 1, 3025, 31, 25);
        s.PitOut(3, 1, 3040, 31);
        s.PitDone(3, 1, 2990, 3000, 3025, 3040, 30, 31);
        PitWall.Add(s, ObservationTests.M1, 0, 1, PitWall.Four, 3045);
        TyreRace.Continue(s, 31, 40, null, 1);
        var tires = s.Fold().Entries[0].Tires;
        AssertAllWheels(tires, new WheelAgeBasis(30, -1, 0));
        Assert.Equal(new TireAgeRange(TireAgeKind.Exact, 10, 10), TireReducer.Age(tires, 40));
    }

    [Fact]
    [Trait("Test", "T-HIST-04")]
    public void A_later_mark_on_the_same_visit_does_not_erase_what_an_earlier_mark_knew()
    {
        // Visit 2: "4 шины", then a partial mark that saw only RR changed. FL…RL stay Changed (the partial mark knows
        // nothing about them), so every wheel is exact: 141 − 128 = 13.
        var rrOnly = new ObservationMarks { Kinds = ObservationKindSet.Partial, Wheels = WheelSet.RearRight };
        var s = TyreRace.Build(141, 100, 128);
        PitWall.Add(s, ObservationTests.M1, 0, 1, PitWall.Four, 10080);
        PitWall.Add(s, ObservationTests.M2, 0, 2, PitWall.Four, 12880);
        PitWall.Add(s, ObservationTests.M3, 0, 2, rrOnly, 12890);
        var tires = s.Fold().Entries[0].Tires;
        AssertAllWheels(tires, new WheelAgeBasis(128, -1, 0));
        Assert.Equal(new TireAgeRange(TireAgeKind.Exact, 13, 13), TireReducer.Age(tires, 141));
    }

    [Fact]
    [Trait("Test", "T-HIST-04")]
    public void Lap_of_a_change_is_laps_completed_at_the_stall_even_with_the_pit_lane_across_the_line()
    {
        // TwoStints: stall 1085–1110, lap 11 crosses at 1100 inside the pit lane → the tyres change with 10 laps done.
        var s = Script.TwoStints();
        PitWall.Add(s, ObservationTests.M1, 0, 1, PitWall.Four, 1150);
        var en = s.Fold().Entries[0];
        AssertAllWheels(en.Tires, new WheelAgeBasis(10, -1, 0));
        Assert.Equal(new TireAgeRange(TireAgeKind.Exact, 10, 10), TireReducer.Age(en.Tires, 20));   // 20 − 10
        Assert.Equal(TyreChangeOutcome.Changed, en.Stints[1].TyresAtStart);
        Assert.Equal(TyreChangeOutcome.Unknown, en.Stints[0].TyresAtStart);
    }

    [Fact]
    [Trait("Test", "T-HIST-04")]
    public void Laps_lost_around_a_visit_widen_the_range_instead_of_guessing_the_lap()
    {
        // Laps 101 (10 100) and 102 (10 200) are lost in a 200 s gap; visit 2 stalls at 10 270, lap 103 crosses at 10 300.
        // The history knows only 100 ≤ laps done at the change ≤ 102.
        Script Race(ObservationMarks? second)
        {
            var s = TyreRace.Build(100, 50);
            PitWall.Add(s, ObservationTests.M1, 0, 1, PitWall.Four, 5080);
            s.Gap(GapReason.SourceLost, 10050, 10250);
            s.PitIn(3, 2, 10260, 103);
            s.StallIn(3, 2, 10270, 103);
            s.StallOut(3, 2, 10290, 103, 20);
            s.PitOut(3, 2, 10295, 103);
            s.PitDone(3, 2, 10260, 10270, 10290, 10295, 103, 103);
            if (second is { } m) PitWall.Add(s, ObservationTests.M2, 0, 2, m, 10296);
            for (int k = 103; k <= 110; k++) s.Lap(3, k, 100 * k, 100);
            return s;
        }

        // Unobserved: the latest possible lap (102) bounds the age from below — 110 − 102 = 8; 110 − 50 = 60.
        var unobserved = Race(null).Fold().Entries[0].Tires;
        AssertAllWheels(unobserved, new WheelAgeBasis(50, 102, 0));
        Assert.Equal(new TireAgeRange(TireAgeKind.Range, 8, 60), TireReducer.Age(unobserved, 110));

        // 4 tyres seen at that visit: changed with 100…102 laps done → 8–10, not a falsely exact 8 or 10.
        var seen = Race(PitWall.Four).Fold().Entries[0].Tires;
        AssertAllWheels(seen, new WheelAgeBasis(100, 102, 0));
        Assert.Equal(new TireAgeRange(TireAgeKind.Range, 8, 10), TireReducer.Age(seen, 110));
    }

    [Fact]
    [Trait("Test", "T-HIST-04")]
    public void Without_a_known_change_the_age_is_at_least_the_laps_since_the_last_unobserved_visit_or_the_start()
    {
        var none = TyreRace.Build(30).Fold().Entries[0].Tires;
        AssertAllWheels(none, new WheelAgeBasis(-1, -1, 0));
        Assert.Equal(new TireAgeRange(TireAgeKind.AtLeast, 30, double.PositiveInfinity), TireReducer.Age(none, 30));

        var unobserved = TyreRace.Build(30, 20).Fold().Entries[0].Tires;
        AssertAllWheels(unobserved, new WheelAgeBasis(-1, 20, 0));
        Assert.Equal(new TireAgeRange(TireAgeKind.AtLeast, 10, double.PositiveInfinity), TireReducer.Age(unobserved, 30));
    }

    [Fact]
    [Trait("Test", "T-HIST-04")]
    public void Late_join_counts_from_the_history_start_and_is_unknown_until_the_base_is_known()
    {
        var s = new Script();
        s.Register(Script.TeamA, 5000);
        s.Gap(GapReason.LateJoin, 0, 5000);
        var noBase = s.Fold().Entries[0].Tires;
        s.Results(1, (3, 50));                                         // base: 50 laps done when the history began
        for (int k = 51; k <= 60; k++) s.Lap(3, k, 100 * k, 100);
        var tires = s.Fold().Entries[0].Tires;

        AssertAllWheels(noBase, new WheelAgeBasis(-1, -1, -1));
        AssertAllWheels(tires, new WheelAgeBasis(-1, -1, 50));
        Assert.Equal(new TireAgeRange(TireAgeKind.AtLeast, 10, double.PositiveInfinity), TireReducer.Age(tires, 60));
    }

    // ================================================================ SC-05: double stint

    [Fact]
    [Trait("Test", "SC-05")]
    public void SC_05_double_stint_with_confirmed_no_change_continues_the_tyre_age()
    {
        var driverChangeNoTyres = new ObservationMarks { Kinds = ObservationKindSet.TyresNotChanged | ObservationKindSet.DriverChangeSeen };
        var s = TyreRace.Build(70, (sc, visit, lap) =>
        {
            if (visit == 1) PitWall.Add(sc, ObservationTests.M1, 0, 1, PitWall.Four, 100 * lap + 75);
            if (visit != 2) return;
            sc.DriverChange(3, Script.DriverA2, 100 * lap + 80, visit: 2);
            PitWall.Add(sc, ObservationTests.M2, 0, 2, driverChangeNoTyres, 100 * lap + 85);
        }, 10, 40);
        var en = s.Fold().Entries[0];

        Assert.Equal(3, en.Stints.Count);                               // start → v1 → v2 → now
        Assert.Equal(2, en.Stints[2].StartVisit);
        Assert.Equal(TyreChangeOutcome.Changed, en.Stints[1].TyresAtStart);
        Assert.Equal(TyreChangeOutcome.NotChanged, en.Stints[2].TyresAtStart);
        Assert.NotEqual(en.Stints[1].DriverIds, en.Stints[2].DriverIds);   // the second stint of the set has another driver

        AssertAllWheels(en.Tires, new WheelAgeBasis(10, -1, 0));
        Assert.Equal(new TireAgeRange(TireAgeKind.Exact, 60, 60), TireReducer.Age(en.Tires, 70));   // 70 − 10, not 70 − 40
        Assert.Equal(2, en.Tires.Sets.Count);                           // no new set at the double stint
    }

    // ================================================================ 06 §14.4: back after a long absence

    [Fact]
    [Trait("Test", "SC-25")]
    public void After_a_process_restart_tyres_are_unknown_then_a_range_until_a_new_mark()
    {
        // Lap 105 done at 10 500; ApexHUD off from 10 550 to 30 550 (≈ 5.5 h); laps 106–305 were not seen.
        var s = TyreRace.Build(105, 100);
        PitWall.Add(s, ObservationTests.M1, 0, 1, PitWall.Four, 10080);
        s.Gap(GapReason.ProcessRestart, 10550, 30550);
        var resumed = s.Fold().Entries[0];

        // Before a lap after the gap: the lap where observation resumed is not known → "?" on every wheel.
        AssertAllWheels(resumed.Tires, new WheelAgeBasis(-1, -1, -1));
        Assert.False(TireReducer.Age(resumed.Tires, 306).IsKnown);
        // Nothing is invented in the gap: no visit, no tyre set, no outcome.
        Assert.Single(resumed.Visits);
        Assert.Single(resumed.Tires.Visits);
        Assert.Equal(2, resumed.Tires.Sets.Count);

        s.Lap(3, 306, 30600, 100);                                     // first lap after the gap: 305 laps were done at 30 550
        var lapSeen = s.Fold().Entries[0];
        AssertAllWheels(lapSeen.Tires, new WheelAgeBasis(100, 305, 0));
        Assert.Equal(new TireAgeRange(TireAgeKind.Range, 5, 210), TireReducer.Age(lapSeen.Tires, 310));   // 310 − 305, 310 − 100
        Assert.Equal(TyreChangeOutcome.Unknown, lapSeen.Stints[^1].TyresAtStart);
        Assert.Single(lapSeen.Tires.Visits);

        // A confirmation that tyres were not changed at a later stop does not resolve the gap.
        var confirmed = Continue(s, 307, 315, 310, PitWall.NotChanged);
        AssertAllWheels(confirmed.Tires, new WheelAgeBasis(100, 305, 0));
        Assert.Equal(new TireAgeRange(TireAgeKind.Range, 10, 215), TireReducer.Age(confirmed.Tires, 315));
    }

    [Fact]
    [Trait("Test", "SC-25")]
    public void After_a_process_restart_a_new_four_tyre_mark_gives_the_exact_age_again()
    {
        var s = TyreRace.Build(105, 100);
        PitWall.Add(s, ObservationTests.M1, 0, 1, PitWall.Four, 10080);
        s.Gap(GapReason.ProcessRestart, 10550, 30550);
        s.Lap(3, 306, 30600, 100);
        var en = Continue(s, 307, 315, 310, PitWall.Four);

        AssertAllWheels(en.Tires, new WheelAgeBasis(310, -1, 0));
        Assert.Equal(new TireAgeRange(TireAgeKind.Exact, 5, 5), TireReducer.Age(en.Tires, 315));   // 315 − 310
        Assert.Equal(2, en.Tires.Visits.Count);                         // visits 1 and 2: none created for the gap
    }

    [Fact]
    [Trait("Test", "SC-25")]
    public void After_a_process_restart_without_a_known_change_the_age_is_at_least_since_the_return()
    {
        var s = TyreRace.Build(105);
        s.Gap(GapReason.ProcessRestart, 10550, 30550);
        s.Lap(3, 306, 30600, 100);
        var tires = s.Fold().Entries[0].Tires;
        AssertAllWheels(tires, new WheelAgeBasis(-1, 305, 0));
        Assert.Equal(new TireAgeRange(TireAgeKind.AtLeast, 5, double.PositiveInfinity), TireReducer.Age(tires, 310));
    }

    [Fact]
    public void Short_gap_that_does_not_split_the_stint_keeps_the_exact_age()
    {
        // A 40 s reconnect, shorter than Λ_min = 50 s (the stop at lap 100: exit 10 070 − entry 10 020), does not split the
        // stint (HIST-01-f2) and invents nothing. That is no proof that nothing happened in it (DL-027): the age
        // continues, labelled «в разрыве не наблюдалось».
        var s = TyreRace.Build(105, 100);
        PitWall.Add(s, ObservationTests.M1, 0, 1, PitWall.Four, 10080);
        s.Gap(GapReason.Reconnect, 10320, 10360);
        var st = s.Fold();
        var tires = st.Entries[0].Tires;
        AssertAllWheels(tires, new WheelAgeBasis(100, -1, 0));
        Assert.Equal(new TireAgeRange(TireAgeKind.Exact, 5, 5) { UnobservedGap = true }, TireReducer.Age(st, st.Entries[0], 105));
    }

    [Fact]
    [Trait("Test", "SC-25")]
    public void After_a_long_reconnect_gap_tyres_are_a_range_like_after_a_restart()
    {
        // iRacing closed for hours while ApexHUD kept running (DL-025): same as a restart for the tyres.
        var s = TyreRace.Build(105, 100);
        PitWall.Add(s, ObservationTests.M1, 0, 1, PitWall.Four, 10080);
        s.Gap(GapReason.SourceLost, 10550, 30550);
        s.Lap(3, 306, 30600, 100);
        var tires = s.Fold().Entries[0].Tires;
        AssertAllWheels(tires, new WheelAgeBasis(100, 305, 0));
    }

    // ================================================================ HIST-02-f1: tyres and gaps by the three notions (05 §7.3, DL-027)
    //
    // Race: laps 1–10 at 100·k; stop 1 after lap 5 (entry 520, stall 530–555, exit 570) with "4 шины" → v_known = 5 laps;
    // Λ_min = 570 − 520 = 50 s. Scenarios (1)–(5) of HIST-01-f2 then happen around lap 11; laps go on to lap 20. Literals by
    // hand: the change of visit 2 is at its stall (or first moment seen in the pits) with 10 laps done → at lap 20 the age
    // is [20 − 10; 20 − 5] = [10; 15].

    private const EventQuality EntryMissed = EventQuality.AfterGap | EventQuality.Partial;

    private static Script GapTyreRace(bool knownChange = true)
    {
        var s = TyreRace.Build(10, 5);
        if (knownChange) PitWall.Add(s, ObservationTests.M1, 0, 1, PitWall.Four, 580);
        return s;
    }

    private static void Laps(Script s, int from, int to, double offset = 0)
    {
        for (int k = from; k <= to; k++) s.Lap(3, k, 100 * k + offset, 100);
    }

    /// <summary>No tyre change, visit or set is invented: one outcome per history visit, sets only from marked changes.</summary>
    private static void AssertNothingInvented(EntryHistory en, int visits, int sets)
    {
        Assert.Equal(visits, en.Visits.Count);
        Assert.Equal(en.Visits.Select(v => v.VisitNumber), en.Tires.Visits.Select(o => o.VisitNumber));
        Assert.Equal(sets, en.Tires.Sets.Count);
    }

    private static void AssertUnobservedVisit(TireVisitOutcome o, int visit, int lap) =>
        Assert.Equal(new TireVisitOutcome(visit, lap, TyreChangeOutcome.Unknown, TyreChangeOutcome.Unknown,
            TyreChangeOutcome.Unknown, TyreChangeOutcome.Unknown, ValueOrigin.Unknown), o);

    [Fact]
    public void F1_gap_race_lambda_min_is_the_observed_50_s()
    {
        Assert.Equal(50.0, GapReducer.MinLaneSeconds(GapTyreRace().Fold()));
    }

    [Fact]
    [Trait("Test", "SC-27")]
    public void F1_car_in_the_box_short_gap_then_on_track_unknown_change_and_a_range()
    {
        // (1): in the box when the telemetry is lost for 20 s (< Λ_min); on the track after it. The visit has an unknown end.
        var s = GapTyreRace();
        s.PitIn(3, 2, 1020, 11);
        s.StallIn(3, 2, 1030, 11);
        s.Gap(GapReason.SourceLost, 1040, 1060);
        s.StallOut(3, 2, 1040, 11, 10, EventQuality.AfterGap);
        s.PitOut(3, 2, 1060, 11, EventQuality.AfterGap);
        s.PitDone(3, 2, 1020, 1030, 1040, 1060, 11, 11, VisitKind.Unknown, EventQuality.AfterGap);
        Laps(s, 11, 20);
        var st = s.Fold();
        var en = st.Entries[0];

        Assert.Equal(EntryMissed, en.Visits[1].Quality);                   // unknown end (HIST-01-f2)
        AssertNothingInvented(en, 2, 2);
        AssertUnobservedVisit(en.Tires.Visits[1], 2, 10);
        Assert.Equal(new[] { 0, 1, 2 }, en.Stints.Select(x => x.StartVisit)); // split by the visit, not by the threshold
        Assert.Equal(TyreChangeOutcome.Unknown, en.Stints[2].TyresAtStart);
        AssertAllWheels(en.Tires, new WheelAgeBasis(5, 10, 0));
        Assert.Equal(new TireAgeRange(TireAgeKind.Range, 10, 15), TireReducer.Age(st, en, 20));

        // What the Pit Wall saw at that stop is a mark like on any visit: "4 шины" → exact 20 − 10 = 10.
        PitWall.Add(s, ObservationTests.M2, 0, 2, PitWall.Four, 2050);
        var marked = s.Fold();
        AssertAllWheels(marked.Entries[0].Tires, new WheelAgeBasis(10, -1, 0));
        Assert.Equal(new TireAgeRange(TireAgeKind.Exact, 10, 10), TireReducer.Age(marked, marked.Entries[0], 20));
    }

    [Fact]
    [Trait("Test", "SC-27")]
    public void F1_car_in_the_box_long_gap_is_one_unobserved_visit_not_also_a_break()
    {
        // (1) with 150 s ≥ Λ_min: the car was in the box at the gap start, so the visit (not the gap) is the boundary.
        // Lap 11 crosses at 1250, after the exit at 1190: the change at the stall (1030) is with 10 laps done.
        var s = GapTyreRace();
        s.PitIn(3, 2, 1020, 11);
        s.StallIn(3, 2, 1030, 11);
        s.Gap(GapReason.SourceLost, 1040, 1190);
        s.PitOut(3, 2, 1190, 11, EventQuality.AfterGap);
        s.PitDone(3, 2, 1020, 1030, 1040, 1190, 11, 11, VisitKind.Unknown, EventQuality.AfterGap);
        Laps(s, 11, 20, 150);
        var st = s.Fold();
        var en = st.Entries[0];

        AssertNothingInvented(en, 2, 2);
        AssertUnobservedVisit(en.Tires.Visits[1], 2, 10);
        Assert.Equal(new[] { 0, 1, 2 }, en.Stints.Select(x => x.StartVisit));
        AssertAllWheels(en.Tires, new WheelAgeBasis(5, 10, 0));
        Assert.Equal(new TireAgeRange(TireAgeKind.Range, 10, 15), TireReducer.Age(st, en, 20));
    }

    [Fact]
    [Trait("Test", "SC-27")]
    public void F2_pit_entry_seen_short_gap_then_on_track_unknown_change_and_a_range()
    {
        // (2): entry at 1030 seen, 20 s gap, exit found at its end (1055). No stall seen: the change moment is the entry.
        var s = GapTyreRace();
        s.PitIn(3, 2, 1030, 11);
        s.Gap(GapReason.Reconnect, 1035, 1055);
        s.PitOut(3, 2, 1055, 11, EventQuality.AfterGap);
        s.PitDone(3, 2, 1030, double.NaN, double.NaN, 1055, 11, 11, VisitKind.Unknown, EventQuality.AfterGap);
        Laps(s, 11, 20);
        var st = s.Fold();
        var en = st.Entries[0];

        Assert.Equal(EntryMissed, en.Visits[1].Quality);
        AssertNothingInvented(en, 2, 2);
        AssertUnobservedVisit(en.Tires.Visits[1], 2, 10);
        Assert.Equal(new[] { 0, 1, 2 }, en.Stints.Select(x => x.StartVisit));
        Assert.Equal(TyreChangeOutcome.Unknown, en.Stints[2].TyresAtStart);
        AssertAllWheels(en.Tires, new WheelAgeBasis(5, 10, 0));
        Assert.Equal(new TireAgeRange(TireAgeKind.Range, 10, 15), TireReducer.Age(st, en, 20));
    }

    [Fact]
    [Trait("Test", "SC-27")]
    public void F3_on_track_short_gap_then_on_pit_road_unknown_change_and_a_range()
    {
        // (3): on the track at 1040, found on pit road at 1060 (unknown start); stall 1070–1085 and exit 1095 seen.
        var s = GapTyreRace();
        s.Gap(GapReason.SourceLost, 1040, 1060);
        s.PitIn(3, 2, 1060, 11, EntryMissed);
        s.StallIn(3, 2, 1070, 11, EntryMissed);
        s.StallOut(3, 2, 1085, 11, 15, EntryMissed);
        s.PitOut(3, 2, 1095, 11, EntryMissed);
        s.PitDone(3, 2, 1060, 1070, 1085, 1095, 11, 11, VisitKind.Unknown, EntryMissed);
        Laps(s, 11, 20);
        var st = s.Fold();
        var en = st.Entries[0];

        Assert.Equal(EntryMissed, en.Visits[1].Quality);
        AssertNothingInvented(en, 2, 2);
        AssertUnobservedVisit(en.Tires.Visits[1], 2, 10);
        Assert.Equal(new[] { 0, 1, 2 }, en.Stints.Select(x => x.StartVisit));
        AssertAllWheels(en.Tires, new WheelAgeBasis(5, 10, 0));
        Assert.Equal(new TireAgeRange(TireAgeKind.Range, 10, 15), TireReducer.Age(st, en, 20));
    }

    [Fact]
    [Trait("Test", "SC-27")]
    public void F3_on_track_long_gap_then_on_pit_road_is_the_visit_only_without_an_extra_break()
    {
        // (3) with 50 s = Λ_min: the gap first splits the stint at 1060, then the car turns out to be on pit road there —
        // the visit is the boundary (HIST-01-f2 drops the empty stint), so there is one uncertain point, not two.
        var s = GapTyreRace();
        s.Gap(GapReason.SourceLost, 1010, 1060);
        s.PitIn(3, 2, 1060, 11, EntryMissed);
        s.PitOut(3, 2, 1095, 11, EntryMissed);
        s.PitDone(3, 2, 1060, double.NaN, double.NaN, 1095, 11, 11, VisitKind.Unknown, EntryMissed);
        Laps(s, 11, 20);
        var st = s.Fold();
        var en = st.Entries[0];

        AssertNothingInvented(en, 2, 2);
        AssertUnobservedVisit(en.Tires.Visits[1], 2, 10);
        Assert.Equal(new[] { 0, 1, 2 }, en.Stints.Select(x => x.StartVisit));
        AssertAllWheels(en.Tires, new WheelAgeBasis(5, 10, 0));
        Assert.Equal(new TireAgeRange(TireAgeKind.Range, 10, 15), TireReducer.Age(st, en, 20));
    }

    [Fact]
    [Trait("Test", "SC-27")]
    public void F4_short_gap_on_track_on_both_sides_continues_the_age_labelled_and_raises_nothing()
    {
        // (4): 20 s on the track (< Λ_min): no visit, no split, no tyre change invented, knowledge not raised. The exact
        // age 20 − 5 = 15 continues, labelled «в разрыве не наблюдалось» — not "не меняли".
        var s = GapTyreRace();
        s.Gap(GapReason.SourceLost, 1040, 1060);
        Laps(s, 11, 20);
        var st = s.Fold();
        var en = st.Entries[0];

        AssertNothingInvented(en, 1, 2);
        Assert.Equal(new[] { 0, 1 }, en.Stints.Select(x => x.StartVisit));
        AssertAllWheels(en.Tires, new WheelAgeBasis(5, -1, 0));
        var age = TireReducer.Age(st, en, 20);
        Assert.Equal(new TireAgeRange(TireAgeKind.Exact, 15, 15) { UnobservedGap = true }, age);
        Assert.Equal(new TireAgeRange(TireAgeKind.Exact, 15, 15), TireReducer.Age(en.Tires, 20));   // same numbers
        Assert.True(TireReducer.UnobservedGap(st, en, WheelSet.FrontLeft));

        // Without a known change: "≥ 15" since the unobserved stop, still labelled, not upgraded.
        var u = GapTyreRace(knownChange: false);
        u.Gap(GapReason.SourceLost, 1040, 1060);
        Laps(u, 11, 20);
        var ust = u.Fold();
        AssertAllWheels(ust.Entries[0].Tires, new WheelAgeBasis(-1, 5, 0));
        Assert.Equal(new TireAgeRange(TireAgeKind.AtLeast, 15, double.PositiveInfinity) { UnobservedGap = true },
            TireReducer.Age(ust, ust.Entries[0], 20));
    }

    [Theory]
    [Trait("Test", "SC-27")]
    [InlineData(0)]   // "не меняли" at a later stop: the gap is before it — basis 5, exact 15, still labelled
    [InlineData(1)]   // "4 шины" at a later stop: exact 20 − 15 = 5, the gap is before the change — no label
    [InlineData(2)]   // an unobserved later stop: [20 − 15; 20 − 5] = [5; 15] already covers the gap — no label
    public void F4_the_label_stays_until_a_change_point_after_the_gap(int variant)
    {
        var s = GapTyreRace();
        s.Gap(GapReason.SourceLost, 1040, 1060);
        TyreRace.Continue(s, 11, 20, (sc, visit, lap) =>
        {
            if (variant == 0) PitWall.Add(sc, ObservationTests.M2, 0, visit, PitWall.NotChanged, 100 * lap + 75);
            if (variant == 1) PitWall.Add(sc, ObservationTests.M2, 0, visit, PitWall.Four, 100 * lap + 75);
        }, 1, 15);
        var st = s.Fold();
        var en = st.Entries[0];

        var expected = variant switch
        {
            0 => (new WheelAgeBasis(5, -1, 0), new TireAgeRange(TireAgeKind.Exact, 15, 15) { UnobservedGap = true }),
            1 => (new WheelAgeBasis(15, -1, 0), new TireAgeRange(TireAgeKind.Exact, 5, 5)),
            _ => (new WheelAgeBasis(5, 15, 0), new TireAgeRange(TireAgeKind.Range, 5, 15)),
        };
        AssertAllWheels(en.Tires, expected.Item1);
        Assert.Equal(expected.Item2, TireReducer.Age(st, en, 20));
        AssertNothingInvented(en, 2, variant == 1 ? 3 : 2);
    }

    [Fact]
    public void A_short_gap_before_the_known_change_does_not_label_the_age()
    {
        // Gap 240–260 (between laps 2 and 3), then "4 шины" at the stop after lap 5: nothing unobserved since the change.
        var s = new Script();
        s.Register(Script.TeamA, 0);
        Laps(s, 1, 2);
        s.Gap(GapReason.SourceLost, 240, 260);
        TyreRace.Continue(s, 3, 20, (sc, visit, lap) => PitWall.Add(sc, ObservationTests.M1, 0, visit, PitWall.Four, 100 * lap + 75), 0, 5);
        var st = s.Fold();
        AssertAllWheels(st.Entries[0].Tires, new WheelAgeBasis(5, -1, 0));
        Assert.Equal(new TireAgeRange(TireAgeKind.Exact, 15, 15), TireReducer.Age(st, st.Entries[0], 20));
    }

    [Fact]
    [Trait("Test", "SC-27")]
    public void F5_long_gap_on_track_on_both_sides_is_like_an_unobserved_visit()
    {
        // (5): 150 s ≥ Λ_min on the track; lap 11 (1100) lost in the gap, lap 12 at 1200 → 11 laps were done when the
        // observation resumed: [20 − 11; 20 − 5] = [9; 15]. No visit, no tyre outcome, no set for the gap.
        var s = GapTyreRace();
        s.Gap(GapReason.SourceLost, 1040, 1190);
        Laps(s, 12, 20);
        var st = s.Fold();
        var en = st.Entries[0];

        AssertNothingInvented(en, 1, 2);
        Assert.Equal(new[] { 0, 1, 0 }, en.Stints.Select(x => x.StartVisit));   // split by the gap, without a visit
        Assert.Equal(11, en.Stints[2].StartLap);
        Assert.Equal(TyreChangeOutcome.Unknown, en.Stints[2].TyresAtStart);
        AssertAllWheels(en.Tires, new WheelAgeBasis(5, 11, 0));
        Assert.Equal(new TireAgeRange(TireAgeKind.Range, 9, 15), TireReducer.Age(st, en, 20));   // the break, not a label
    }

    [Theory]
    [Trait("Test", "SC-27")]
    [InlineData(1090.0, true)]    // 50 s = Λ_min: split → break at lap 10 → [10; 15]
    [InlineData(1089.5, false)]   // 49.5 s: not split → exact 15, labelled
    public void F5_at_the_threshold_the_gap_is_either_a_break_or_a_label(double to, bool split)
    {
        var s = GapTyreRace();
        s.Gap(GapReason.Reconnect, 1040, to);
        Laps(s, 11, 20);
        var st = s.Fold();
        var en = st.Entries[0];

        AssertNothingInvented(en, 1, 2);
        if (split)
        {
            AssertAllWheels(en.Tires, new WheelAgeBasis(5, 10, 0));
            Assert.Equal(new TireAgeRange(TireAgeKind.Range, 10, 15), TireReducer.Age(st, en, 20));
        }
        else
        {
            AssertAllWheels(en.Tires, new WheelAgeBasis(5, -1, 0));
            Assert.Equal(new TireAgeRange(TireAgeKind.Exact, 15, 15) { UnobservedGap = true }, TireReducer.Age(st, en, 20));
        }
    }

    [Fact]
    public void Late_join_and_skipped_unknown_events_are_not_unobserved_gaps()
    {
        var s = GapTyreRace();
        s.Gap(GapReason.SkippedUnknownEvents, 1040, 1190);   // journal events this build cannot read: not a loss of observation
        Laps(s, 11, 20);
        var st = s.Fold();
        Assert.Equal(new TireAgeRange(TireAgeKind.Exact, 15, 15), TireReducer.Age(st, st.Entries[0], 20));
    }

    [Fact]
    public void Unknown_age_carries_no_label()
    {
        // A gap with no lap after it yet: the age is "?" — the label is only on a known age.
        var s = TyreRace.Build(105, 100);
        PitWall.Add(s, ObservationTests.M1, 0, 1, PitWall.Four, 10080);
        s.Gap(GapReason.ProcessRestart, 10550, 30550);
        var st = s.Fold();
        Assert.Equal(TireAgeRange.Unknown, TireReducer.Age(st, st.Entries[0], 306));
    }

    // ================================================================ derived, not path-dependent

    [Fact]
    [Trait("Test", "T-HIST-04")]
    public void Retracting_and_correcting_marks_rederive_the_tyres()
    {
        var s = TyreRace.Build(141, 100, 128);
        PitWall.Add(s, ObservationTests.M1, 0, 1, PitWall.Four, 14100);
        PitWall.Add(s, ObservationTests.M2, 0, 2, PitWall.Four, 14100);
        var exact = s.Fold().Entries[0].Tires;
        PitWall.Retract(s, ObservationTests.M2, 14100);
        var retracted = s.Fold().Entries[0].Tires;
        PitWall.Reinstate(s, ObservationTests.M2, 14100);
        var reinstated = s.Fold().Entries[0].Tires;
        PitWall.Correct(s, ObservationTests.M2, PitWall.NotChanged, 14100);
        var corrected = s.Fold().Entries[0].Tires;
        PitWall.Retract(s, ObservationTests.M1, 14100);
        var noKnown = s.Fold().Entries[0].Tires;

        AssertAllWheels(exact, new WheelAgeBasis(128, -1, 0));
        AssertAllWheels(retracted, new WheelAgeBasis(100, 128, 0));
        AssertAllWheels(reinstated, new WheelAgeBasis(128, -1, 0));
        AssertAllWheels(corrected, new WheelAgeBasis(100, -1, 0));
        AssertAllWheels(noKnown, new WheelAgeBasis(-1, 100, 0));       // visit 1 unobserved again, visit 2 confirmed
    }

    [Fact]
    [Trait("Test", "T-HIST-04")]
    public void Mark_right_after_the_stop_or_at_the_end_gives_the_same_tyres()
    {
        var early = TyreRace.Build(141, (sc, visit, lap) =>
        {
            if (visit == 1) PitWall.Add(sc, ObservationTests.M1, 0, 1, PitWall.Four, 100 * lap + 75);
        }, 100, 128);
        var late = TyreRace.Build(141, 100, 128);
        PitWall.Add(late, ObservationTests.M1, 0, 1, PitWall.Four, 14100);

        var a = early.Fold().Entries[0];
        var b = late.Fold().Entries[0];
        Assert.Equal(a.Tires.Visits, b.Tires.Visits);
        Assert.Equal(a.Tires.Sets, b.Tires.Sets);
        Assert.Equal((a.Tires.FrontLeft, a.Tires.FrontRight, a.Tires.RearLeft, a.Tires.RearRight),
            (b.Tires.FrontLeft, b.Tires.FrontRight, b.Tires.RearLeft, b.Tires.RearRight));
        Assert.Equal(a.Stints.Select(x => x.TyresAtStart), b.Stints.Select(x => x.TyresAtStart));
        Assert.Equal(a.Visits.Select(v => v.ObservationIds.ToArray()), b.Visits.Select(v => v.ObservationIds.ToArray()));
    }

    [Fact]
    public void Every_prefix_of_a_race_with_marks_equals_its_own_fold()
    {
        // 05 §1 p.5: the state at k is the fold of the first k events, whatever comes after.
        var s = TyreRace.Build(40, (sc, visit, lap) =>
            PitWall.Add(sc, visit == 1 ? ObservationTests.M1 : ObservationTests.M2, 0, visit, visit == 1 ? PitWall.Four : PitWall.Jacked, 100 * lap + 75),
            10, 30);
        s.Gap(GapReason.ProcessRestart, 4050, 9050);
        s.Lap(3, 91, 9100, 100);
        PitWall.Retract(s, ObservationTests.M2, 9100);

        var st = Script.Empty;
        for (int k = 0; k < s.Events.Count; k++)
        {
            st = RaceReducer.Apply(st, s.Events[k]);
            if (k % 7 != 0 && k != s.Events.Count - 1) continue;
            var prefix = RaceReducer.ApplyAll(Script.Empty, s.Events.Take(k + 1));
            Assert.Equal(Script.Hash(prefix), Script.Hash(st));
        }
        AssertAllWheels(st.Entries[0].Tires, new WheelAgeBasis(10, 90, 0));   // v_known lap 10, break at the return (lap 90)
    }

    // ================================================================ helpers

    private static void AssertAllWheels(TireHistory tires, WheelAgeBasis expected)
    {
        Assert.Equal(expected, tires.FrontLeft);
        Assert.Equal(expected, tires.FrontRight);
        Assert.Equal(expected, tires.RearLeft);
        Assert.Equal(expected, tires.RearRight);
    }

    /// <summary>Laps <paramref name="from"/>…<paramref name="to"/> with visit 2 after lap <paramref name="stopAfter"/> marked with <paramref name="marks"/>.</summary>
    private static EntryHistory Continue(Script s, int from, int to, int stopAfter, ObservationMarks marks)
    {
        TyreRace.Continue(s, from, to, (sc, visit, lap) => PitWall.Add(sc, ObservationTests.M2, 0, visit, marks, 100 * lap + 75), 1, stopAfter);
        return s.Fold().Entries[0];
    }
}
