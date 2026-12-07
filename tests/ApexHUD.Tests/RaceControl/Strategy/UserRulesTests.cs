using System.Collections.Immutable;
using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.RaceControl.Strategy;

namespace ApexHUD.Tests.RaceControl.Strategy;

/// <summary>
/// MATH-08: the models of MATH-01 under the rules of 07 §13 П5, П7, П10, П11 as decided by the user on 2026-12-06
/// (DL-017, DL-023) and the return after a long absence (06 §14.4, DL-022). One set per rule. Expected values are the
/// literals of 07 §13 E14–E23 (oracle (а): hand calculation recomputed by tools/Verify-Oracles.ps1), hand-computed
/// analytic cases (б, the arithmetic is in the comments) and invariants (в). No expected value is produced by the code
/// under test.
/// </summary>
public class UserRulesTests
{
    private static CompletedStint N(double laps) => new(laps, StintEndKind.NormalStop);
    private static CompletedStint Anomalous(double laps) => new(laps, StintEndKind.AnomalousStop);

    private static RivalStopsInput Rival(double current, double progress, double distance, params CompletedStint[] stints) => new()
    {
        Stints = stints,
        CurrentStintLaps = current,
        Progress = progress,
        DistanceToFinish = distance,
    };

    private static void AssertRange(RangeCell cell, double lo, double mid, double hi)
    {
        Assert.True(cell.IsKnown, "expected a known range");
        Assert.Equal(lo, cell.Lo, 9);
        Assert.Equal(mid, cell.Mid, 9);
        Assert.Equal(hi, cell.Hi, 9);
    }

    private static void AssertWindow(RangeCell window, double lo, double hi)
    {
        Assert.True(window.IsKnown, "expected a known window");
        Assert.Equal(lo, window.Lo, 9);
        Assert.Equal(hi, window.Hi, 9);
    }

    private static RuleExplanation Line(StopsEstimate e, StopsRule rule)
    {
        var lines = StopsModel.Explain(e, "X");
        Assert.Contains(lines, l => l.Rule == rule);
        return lines.First(l => l.Rule == rule);
    }

    private static RangedTime T(int id, double lo, double mid, double hi, int tie, int cls = 1) =>
        new() { Id = id, ClassId = cls, Lo = lo, Mid = mid, Hi = hi, TieOrder = tie };

    private static void AssertPosition(RangedRank r, int best, int center, int worst)
    {
        Assert.True(r.Position.IsKnown, $"position of {r.Id} expected known");
        Assert.Equal(best, r.Position.Lo, 9);
        Assert.Equal(center, r.Position.Mid, 9);
        Assert.Equal(worst, r.Position.Hi, 9);
    }

    // ================================================================== П5: unknown strategy (07 §13 E15, DL-017)

    /// <summary>E15 (b) class: O, U1, W, U3 (unknown), U2; last crossing in the order of G: W, O, U1, U3, U2.</summary>
    private static RangedTime[] E15b(RangedTime u3) =>
    [
        T(1, 102, 105, 108, 1),               // O — own car
        T(2, 107, 110, 176, 2),               // U1
        T(3, 114, 120, 126, 0),               // W — class leader on track
        u3,                                   // U3
        T(5, 152, 155, 158, 4),               // U2
    ];

    [Fact]
    [Trait("Rule", "П5")]
    [Trait("Test", "T-MATH-22")]
    public void P5_unknown_strategy_is_shown_as_question_with_class_hint_and_open_upper_end()
    {
        // E15 (b): U3, a = 10, L_rem = 40, no own and no same-model stints; class 26, 27, 28 (W), 29, 30 (O).
        var u3 = StopsModel.ForRival(Rival(10, 60, 40) with { ClassFullStints = [26, 27, 28, 29, 30] });
        Assert.Equal(1, u3.StopsRemaining.Lo, 9);                       // n(30) = ceil(20/30) = 1 — best physically possible
        Assert.Equal(1, u3.StopsRemaining.Mid, 9);                      // n(28) = ceil(22/28) = 1 — the main estimate
        Assert.True(double.IsPositiveInfinity(u3.StopsRemaining.Hi));   // pessimistic bound, unbounded → «1 (≥ 1)»
        Assert.True(u3.StopsRemaining.Flags.HasFlag(ValueFlags.AtLeast));
        Assert.True(u3.Notes.HasFlag(StopsRuleNotes.UnknownStrategy));  // shown «?»
        Assert.False(u3.StintCapacity.IsKnown);

        var line = Line(u3, StopsRule.P5);
        Assert.Contains("?", line.Text);
        Assert.Contains("не меньше 1", line.Text);
    }

    [Fact]
    [Trait("Rule", "П5")]
    [Trait("Test", "T-MATH-22")]
    public void P5_E15b_unknown_rival_stays_in_the_ranking_last_place_is_only_its_bound()
    {
        // NT (07 §7) of E15 (b): U3 = 65 + 1·60 = 125 [65 + 57 = 122 .. ∞].
        var r = PositionModel.RankRanges(E15b(T(4, 122, 125, double.PositiveInfinity, 3)));
        AssertPosition(r[0], 1, 1, 2);   // O — P1, P1–P2
        AssertPosition(r[1], 1, 2, 5);   // U1 — P2, P1–P5
        AssertPosition(r[2], 2, 3, 4);   // W — P3, P2–P4
        AssertPosition(r[3], 2, 4, 5);   // U3 — P4 main, P2 best, P5 pessimistic bound
        AssertPosition(r[4], 3, 5, 5);   // U2 — P5, P3–P5
        Assert.DoesNotContain(r, x => x.PracticallyEqual);
        // Documented errors: "последнее место как основной прогноз" would give U3 P5 and U2 P4.
        Assert.NotEqual(5, r[3].Position.Mid);
        Assert.Equal(5, r[4].Position.Mid);
    }

    [Fact]
    [Trait("Rule", "П5")]
    [Trait("Test", "T-MATH-22")]
    public void P5_E15a_strategy_from_the_same_model()
    {
        var r = PositionModel.RankRanges(
        [
            T(1, 102, 105, 108, 1), T(2, 107, 110, 176, 2), T(3, 114, 120, 126, 0), T(5, 152, 155, 158, 3),
        ]);
        AssertPosition(r[0], 1, 1, 2);   // O — P1, P1–P2
        AssertPosition(r[1], 1, 2, 4);   // U1 — P2, P1–P4
        AssertPosition(r[2], 2, 3, 3);   // W — P3, P2–P3
        AssertPosition(r[3], 3, 4, 4);   // U2 — P4, P3–P4
    }

    [Fact]
    [Trait("Rule", "П5")]
    [Trait("Test", "T-MATH-22")]
    public void P5_E15b_invariant_unknown_contains_every_known_strategy_and_keeps_the_centres()
    {
        // 07 §13 П5 invariant, checked by the script for n = 1…5: NT_U3 = 65 + n·[57..63]. Every other car's range with
        // the strategy unknown contains its range with any known n, and its centre equals the centre at n = 1 (n_mid).
        var unknown = PositionModel.RankRanges(E15b(T(4, 122, 125, double.PositiveInfinity, 3)));
        for (int n = 1; n <= 5; n++)
        {
            var known = PositionModel.RankRanges(E15b(T(4, 65 + 57 * n, 65 + 60 * n, 65 + 63 * n, 3)));
            foreach (int i in new[] { 0, 1, 2, 4 })
            {
                Assert.True(unknown[i].Position.Lo <= known[i].Position.Lo, $"n={n}, car {i}: best");
                Assert.True(unknown[i].Position.Hi >= known[i].Position.Hi, $"n={n}, car {i}: worst");
                if (n == 1) Assert.Equal(known[i].Position.Mid, unknown[i].Position.Mid);
            }
        }
    }

    [Fact]
    [Trait("Rule", "П5")]
    [Trait("Test", "T-MATH-22")]
    public void P5_a_car_without_any_estimate_hides_its_class_instead_of_being_dropped()
    {
        // 07 §13: "соперник без данных не исключается из класса". Dropping U3 would shrink W to P2–P3 (documented error);
        // with no estimate at all the class gets no net position ("нет", §9). Another class is unaffected.
        var cars = E15b(T(4, double.NaN, double.NaN, double.NaN, 3)).Append(T(9, 50, 60, 70, 0, cls: 2)).ToArray();
        var r = PositionModel.RankRanges(cars);
        for (int i = 0; i < 5; i++) Assert.False(r[i].Position.IsKnown);
        AssertPosition(r[5], 1, 1, 1);
    }

    [Fact]
    [Trait("Rule", "П5")]
    public void P5_same_model_capacity_has_its_own_explanation()
    {
        // E15 (a) U1: garage-ended stint only, a = 14, same model as W (26, 27, 28) → «1 (1–2)».
        var u1 = StopsModel.ForRival(Rival(14, 60, 40, new CompletedStint(31, StintEndKind.Garage)) with { SameModelFullStints = [26, 27, 28] });
        AssertRange(u1.StopsRemaining, 1, 1, 2);
        Assert.True(u1.Notes.HasFlag(StopsRuleNotes.SameModelCapacity));
        Assert.Contains("той же модели", Line(u1, StopsRule.P5).Text);
    }

    // ================================================================== П7: stop of unknown purpose (E22, E16 b)

    private static RivalStopsInput E22() => Rival(10, 328, 56, N(24), N(25), N(26), Anomalous(18));

    [Fact]
    [Trait("Rule", "П7")]
    public void P7_E22_centre_without_confirmed_refuel_and_no_negative_fuel()
    {
        // R: stints 24, 25, 26; last ordinary Stop on lap 300, a 9.0 s anomalous Stop on 318; now 328, L_rem = 56.
        var e = StopsModel.ForRival(E22());
        Assert.Equal(10, e.AgeLo, 9);                      // a_lo = 328 − 318
        Assert.Equal(28, e.AgeHi, 9);                      // a_hi = 328 − 300
        AssertRange(e.StintCapacity, 24, 25, 26);          // П8 only by a_lo: a_hi = 28 does not raise it
        AssertRange(e.StopsRemaining, 2, 3, 3);            // «3 (2–3)»
        AssertWindow(e.PitWindowLaps, 328, 344);           // [328 + max(0, 24 − 28), 328 + max(0, 26 − 10)]
        Assert.True(e.Notes.HasFlag(StopsRuleNotes.UnknownStop));
        Assert.True(e.Notes.HasFlag(StopsRuleNotes.MinimalRefuel));      // a_hi 28 > Ŝ 26: "no refuel" impossible
        Assert.True(e.Notes.HasFlag(StopsRuleNotes.WindowStartsNow));    // justified: 28 ≥ Ŝ_lo = 24
    }

    [Fact]
    [Trait("Rule", "П7")]
    public void P7_E22_scenarios_and_documented_errors()
    {
        // Full refuel (a_eff = 10): 2, 2, 2; partial, 9 laps of fuel (a_eff = 19): 2, 2, 3; minimal (a_eff = Ŝ): 3, 3, 3.
        Assert.Equal(2, StopsModel.StopsFor(26, 10, 56));
        Assert.Equal(2, StopsModel.StopsFor(25, 10, 56));
        Assert.Equal(2, StopsModel.StopsFor(24, 10, 56));
        Assert.Equal(2, StopsModel.StopsFor(26, 19, 56));
        Assert.Equal(2, StopsModel.StopsFor(25, 19, 56));
        Assert.Equal(3, StopsModel.StopsFor(24, 19, 56));
        Assert.Equal(3, StopsModel.StopsFor(26, 26, 56));
        Assert.Equal(3, StopsModel.StopsFor(25, 25, 56));
        Assert.Equal(3, StopsModel.StopsFor(24, 24, 56));
        // Errors of 07 E22: "центр засчитывает заправку" n(25, 10) = 2; "П8 по a_hi" n(25, 28) = 2 in the centre.
        var e = StopsModel.ForRival(E22());
        Assert.Equal(3, e.StopsRemaining.Mid);
        Assert.NotEqual(StopsModel.StopsFor(25, 10, 56), e.StopsRemaining.Mid);
        Assert.NotEqual(StopsModel.StopsFor(25, 28, 56), e.StopsRemaining.Mid);
    }

    [Fact]
    [Trait("Rule", "П7")]
    public void P7_partial_refuels_lie_inside_the_range_because_n_does_not_decrease_with_the_age()
    {
        // Invariant (в): n(Ŝ, a) is non-decreasing in a for 0 ≤ a ≤ Ŝ, so every a_eff in [a_lo, min(a_hi, Ŝ')]
        // gives a count inside [n_lo, n_hi].
        foreach (double cap in new[] { 24.0, 25.0, 26.0 })
        {
            int previous = -1;
            for (double a = 10; a <= cap + 1e-9; a += 0.5)
            {
                int n = StopsModel.StopsFor(cap, a, 56);
                Assert.True(n >= previous, $"n({cap}, {a}) decreased");
                Assert.InRange(n, 2, 3);   // E22: n_lo = 2, n_hi = 3
                previous = n;
            }
        }
    }

    [Fact]
    [Trait("Rule", "П7")]
    public void P7_age_beyond_the_capacity_does_not_change_the_answer_no_negative_fuel()
    {
        // Invariant (в): once a_hi exceeds Ŝ', the tank is taken as empty now (a_eff = Ŝ'); a larger a_hi changes nothing.
        var at28 = StopsModel.ForRival(E22());
        var at300 = StopsModel.ForRival(Rival(10, 328, 56, N(24), N(25), N(26), Anomalous(290)));
        Assert.Equal(300, at300.AgeHi, 9);
        Assert.Equal(at28.StopsRemaining, at300.StopsRemaining);
        Assert.Equal(at28.PitWindowLaps, at300.PitWindowLaps);
        Assert.Equal(at28.StintCapacity, at300.StintCapacity);
    }

    [Fact]
    [Trait("Rule", "П7")]
    [Trait("Test", "T-MATH-21")]
    public void P7_E16b_no_refuel_is_possible_when_the_age_is_below_the_capacity()
    {
        // E16 (b): a ∈ 3..25, Ŝ 27/27/28: a_hi = 25 ≤ Ŝ_lo = 27 — the remainder constraint does not fire; «2 (1–3)», 116–139.
        var e = StopsModel.ForRival(Rival(3, 114, 36,
            N(27), N(7), N(28), N(27), Anomalous(16), new CompletedStint(3, StintEndKind.DriveThrough), Anomalous(3)));
        AssertRange(e.StopsRemaining, 1, 2, 3);
        AssertWindow(e.PitWindowLaps, 116, 139);
        Assert.True(e.Notes.HasFlag(StopsRuleNotes.UnknownStop));
        Assert.False(e.Notes.HasFlag(StopsRuleNotes.MinimalRefuel));
    }

    [Fact]
    [Trait("Rule", "П7")]
    public void P7_explanation_names_the_assumption()
    {
        var text = Line(StopsModel.ForRival(E22()), StopsRule.P7).Text;
        Assert.Contains("стоянка неизвестного назначения", text);
        Assert.Contains("без подтверждённой заправки (допущение): 3", text);
        Assert.Contains("полностью — 2", text);
    }

    // ================================================================== П8 (capacity grows with the age, E17)

    [Fact]
    [Trait("Rule", "П8")]
    [Trait("Test", "T-MATH-21")]
    public void P8_E17_capacity_grows_to_the_age_and_has_its_own_explanation()
    {
        var e = StopsModel.ForRival(Rival(28, 120, 56, N(26), N(27), N(30)));
        AssertRange(e.StintCapacity, 28, 28, 30);
        AssertRange(e.StopsRemaining, 2, 2, 2);
        AssertWindow(e.PitWindowLaps, 120, 122);
        Assert.True(e.Notes.HasFlag(StopsRuleNotes.CapacityGrewWithAge));
        Assert.False(e.Notes.HasFlag(StopsRuleNotes.AgeOverMedian));   // П11 (в) does not change 30 here
        Assert.Contains("не меньше 28", Line(e, StopsRule.P8).Text);
    }

    // ================================================================== П10: short stint (E16, DL-017)

    private static readonly CompletedStint[] E16a = [N(27), N(7), N(28), N(27)];

    [Fact]
    [Trait("Rule", "П10")]
    [Trait("Test", "T-MATH-21")]
    public void P10_E16a_short_stint_raises_only_the_upper_bound_and_does_not_move_the_window()
    {
        // Y finished 100 laps, L_rem = 50, a = 11; full 27, 28, 27.
        var e = StopsModel.ForRival(Rival(11, 100, 50, E16a));
        AssertRange(e.StopsRemaining, 2, 2, 3);              // «2 (2–3)»: n_hi = n(27, 11) + 1
        AssertWindow(e.PitWindowLaps, 116, 117);             // was 100–117 before DL-017
        Assert.True(e.Notes.HasFlag(StopsRuleNotes.ShortStintUpperBound));
        Assert.False(e.Notes.HasFlag(StopsRuleNotes.WindowStartsNow));   // a = 11 < Ŝ_lo = 27: no data to start now
        // Documented error "короткий стинт — обязательная лишняя остановка": 3 (2–3).
        Assert.NotEqual(3, e.StopsRemaining.Mid);
    }

    [Fact]
    [Trait("Rule", "П10")]
    [Trait("Test", "T-MATH-21")]
    public void P10_minimum_centre_and_window_are_the_same_as_without_the_short_stint()
    {
        // Metamorphic (в): removing the short stint changes only n_hi, by exactly 1.
        var with = StopsModel.ForRival(Rival(11, 100, 50, E16a));
        var without = StopsModel.ForRival(Rival(11, 100, 50, N(27), N(28), N(27)));
        Assert.Equal(without.StopsRemaining.Lo, with.StopsRemaining.Lo);
        Assert.Equal(without.StopsRemaining.Mid, with.StopsRemaining.Mid);
        Assert.Equal(without.StopsRemaining.Hi + 1, with.StopsRemaining.Hi);
        Assert.Equal(without.PitWindowLaps, with.PitWindowLaps);
        Assert.Equal(without.StintCapacity, with.StintCapacity);
    }

    [Theory]
    [Trait("Rule", "П10")]
    [Trait("Test", "T-MATH-21")]
    [InlineData(new double[] { 27, 7, 28, 6, 27 })]           // two short stints (7, 6): median 27, half 13.5
    [InlineData(new double[] { 27, 7, 28, 6, 27, 5, 27 })]    // three short stints (7, 6, 5): median 27
    public void P10_several_short_stints_raise_the_upper_bound_once(double[] laps)
    {
        // DL-021 review note on MATH-01: +1 once, however many short stints. Full stints stay 27, 28, 27 (Ŝ 27/27/28),
        // so the expected numbers are those of E16 (a): «2 (2–3)», window 116–117.
        var stints = laps.Select(N).ToArray();
        var e = StopsModel.ForRival(Rival(11, 100, 50, stints));
        Assert.True(e.ShortStints.Count >= 2);
        AssertRange(e.StintCapacity, 27, 27, 28);
        AssertRange(e.StopsRemaining, 2, 2, 3);
        AssertWindow(e.PitWindowLaps, 116, 117);
    }

    [Fact]
    [Trait("Rule", "П10")]
    public void P10_window_starts_now_only_when_the_age_reached_the_lower_capacity()
    {
        // E17: a = 28 ≥ Ŝ_lo = 26 → 120–122 starts now; E22: a_hi = 28 ≥ 24 → 328; E16 (a): 11 < 27 → 116.
        Assert.Equal(120, StopsModel.ForRival(Rival(28, 120, 56, N(26), N(27), N(30))).PitWindowLaps.Lo, 9);
        Assert.Equal(328, StopsModel.ForRival(E22()).PitWindowLaps.Lo, 9);
        Assert.Equal(116, StopsModel.ForRival(Rival(11, 100, 50, E16a)).PitWindowLaps.Lo, 9);
    }

    [Fact]
    [Trait("Rule", "П10")]
    public void P10_explanation_says_upper_bound_with_margin_and_window_not_moved()
    {
        var text = Line(StopsModel.ForRival(Rival(11, 100, 50, E16a)), StopsRule.P10).Text;
        Assert.Contains("стинт 7 кругов", text);
        Assert.Contains("+1 (с запасом)", text);
        Assert.Contains("окно не сдвинуто", text);
    }

    // ================================================================== П11 (а)–(и) (E23, E17, E18)

    /// <summary>
    /// E23: M, first seen on lap 4 (PartialStart). Stints by visits 20, 26, 27, 31 (6 caution laps), 28, 9 (ended by a
    /// 7.0 s anomalous stop), 20, 35 (gap 150 s, Λ_min = 60 s). Last exit at 200.05, K_fin = 265.
    /// </summary>
    private static RivalStopsInput E23(double progress) => new()
    {
        Stints =
        [
            N(20), N(26), N(27), N(31) with { CautionLaps = 6 }, N(28), Anomalous(9), N(20), N(35) with { GapSeconds = 150 },
        ],
        FirstStintStartKnown = false,
        MinLaneSeconds = 60,
        CurrentStintLaps = progress - 200.05,
        Progress = progress,
        DistanceToFinish = 265 - progress,
    };

    [Fact]
    [Trait("Rule", "П11 а")]
    public void P11a_E23a_only_representative_stints_form_the_capacity()
    {
        var e = StopsModel.ForRival(E23(212.05));
        AssertRange(e.StintCapacity, 26, 27, 28);
        AssertRange(e.StopsRemaining, 2, 2, 2);              // «2 (2–2)»
        AssertWindow(e.PitWindowLaps, 226, 228);
        Assert.Equal(3, e.StintsUsed);
        Assert.Equal(8, e.StintsCompleted);
        Assert.Equal(
            new[]
            {
                new ExcludedStint(20, StintExclusion.UnobservedStart),
                new ExcludedStint(31, StintExclusion.CautionLaps),
                new ExcludedStint(9, StintExclusion.NotFull),
                new ExcludedStint(20, StintExclusion.AfterUnknownStop),
                new ExcludedStint(35, StintExclusion.ObservationGap),
            },
            e.ExcludedStints);
    }

    [Theory]
    [Trait("Rule", "П11 а")]
    // 07 §13 E23 (a) table "каждое исключение отдельно": one stint returned into the estimate by mistake.
    [InlineData("incomplete", 20, 26.5, 28, 2, 2, 3, 220, 228)]
    [InlineData("caution", 26, 27.5, 31, 2, 2, 2, 226, 231)]
    [InlineData("afterUnknown", 20, 26.5, 28, 2, 2, 3, 220, 228)]
    [InlineData("gap", 26, 27.5, 35, 1, 2, 2, 226, 235)]
    [InlineData("all", 20, 27, 35, 1, 2, 3, 220, 235)]
    public void P11a_E23a_each_exclusion_separately(string returned, double sLo, double sMid, double sHi,
        double nLo, double nMid, double nHi, double wLo, double wHi)
    {
        var rules = returned switch
        {
            "incomplete" => new StopsRules { RequireObservedStart = false },
            "caution" => new StopsRules { ExcludeCautionLaps = false },
            "afterUnknown" => new StopsRules { ExcludeAfterUnknownStop = false },
            "gap" => new StopsRules { ExcludeObservationGaps = false },
            _ => new StopsRules
            {
                RequireObservedStart = false, ExcludeCautionLaps = false, ExcludeAfterUnknownStop = false, ExcludeObservationGaps = false,
            },
        };
        var e = StopsModel.ForRival(E23(212.05), rules);
        AssertRange(e.StintCapacity, sLo, sMid, sHi);
        AssertRange(e.StopsRemaining, nLo, nMid, nHi);
        AssertWindow(e.PitWindowLaps, wLo, wHi);
    }

    [Fact]
    [Trait("Rule", "П11 а")]
    public void P11a_explanation_lists_every_exclusion()
    {
        var text = Line(StopsModel.ForRival(E23(212.05)), StopsRule.P11a).Text;
        Assert.Contains("по 3 стинтам из 8", text);
        Assert.Contains("неполный (20)", text);
        Assert.Contains("с жёлтыми кругами (31)", text);
        Assert.Contains("не полный (9)", text);
        Assert.Contains("после стоянки неизвестного назначения (20)", text);
        Assert.Contains("с разрывом данных (35)", text);
    }

    [Fact]
    [Trait("Rule", "П11 б")]
    public void P11b_E23_incomplete_stint_is_a_lower_bound_without_changing_28()
    {
        // E23: the first stint (20) is not in the median; as a bound max(28, 20) = 28.
        var a = StopsModel.Analyze(E23(212.05));
        Assert.Equal(new double[] { 20 }, a.IncompleteBounds);
        Assert.Equal(new double[] { 26, 27, 28 }, a.FullStints);
        Assert.False(StopsModel.ForRival(E23(212.05)).Notes.HasFlag(StopsRuleNotes.IncompleteStintBound));
    }

    [Fact]
    [Trait("Rule", "П11 б")]
    public void P11b_an_incomplete_stint_longer_than_any_representative_raises_the_upper_capacity()
    {
        // Analytic (б): first stint 30 laps, start not observed; then 26, 27, 28. a = 12, D = 46, P = 100.
        // Ŝ = 26/27/30: n_lo = n(30, 12) = ceil((46 − 18)/30) = 1; n_mid = n(27, 12) = ceil(31/27) = 2;
        // n_hi = n(26, 12) = ceil(32/26) = 2 → «2 (1–2)»; window [100 + 14, 100 + 18] = 114–118.
        var input = Rival(12, 100, 46, N(30), N(26), N(27), N(28)) with { FirstStintStartKnown = false };
        var e = StopsModel.ForRival(input);
        AssertRange(e.ObservedCapacity, 26, 27, 30);
        AssertRange(e.StopsRemaining, 1, 2, 2);
        AssertWindow(e.PitWindowLaps, 114, 118);
        Assert.Contains("не меньше 30", Line(e, StopsRule.P11b).Text);

        // Without the bound (rule off): n_lo = n(28, 12) = ceil(30/28) = 2 → «2 (2–2)», window 114–116.
        var off = StopsModel.ForRival(input, new StopsRules { IncompleteStintsBoundCapacity = false });
        AssertRange(off.StopsRemaining, 2, 2, 2);
        AssertWindow(off.PitWindowLaps, 114, 116);

        // П11 (з): with a gap longer than Λ_min the incomplete stint is no bound — same as without the rule.
        var gapped = StopsModel.ForRival(input with
        {
            Stints = [N(30) with { GapSeconds = 150 }, N(26), N(27), N(28)],
            MinLaneSeconds = 60,
        });
        AssertRange(gapped.StopsRemaining, 2, 2, 2);
    }

    [Fact]
    [Trait("Rule", "П11 в")]
    public void P11v_E23b_stint_longer_than_the_median_widens_only_the_upper_capacity()
    {
        // P = 230.05, a = 30 > median 27 and max 28: Ŝ' = 30/30/max(28, 30 + 3) = 33.
        var e = StopsModel.ForRival(E23(230.05));
        AssertRange(e.StintCapacity, 30, 30, 33);
        AssertRange(e.StopsRemaining, 1, 2, 2);              // «2 (1–2)»
        AssertWindow(e.PitWindowLaps, 230, 233);
        Assert.True(e.Notes.HasFlag(StopsRuleNotes.AgeOverMedian));

        // Documented error "без расширения (только П8)": «2 (2–2)», window 230–230.
        var off = StopsModel.ForRival(E23(230.05), new StopsRules { AgeOverMedianWidensUpper = false });
        AssertRange(off.StopsRemaining, 2, 2, 2);
        AssertWindow(off.PitWindowLaps, 230, 230);
    }

    [Fact]
    [Trait("Rule", "П11 в")]
    public void P11v_widening_equals_the_upper_capacity_while_the_age_is_not_over_the_median()
    {
        // DL-023 property 1 (в): a ≤ Ŝ_mid → Ŝ_hi'. Ŝ_mid = 27, Ŝ_hi = 28; E17: Ŝ_mid = 27, Ŝ_hi = 30 at a = 28 → 30.
        foreach (double a in new[] { 0.0, 5, 12, 26.5, 27 })
            Assert.Equal(28, StopsModel.WidenedUpperCapacity(28, 27, a), 9);
        Assert.Equal(30, StopsModel.WidenedUpperCapacity(30, 27, 28), 9);   // E17
        Assert.Equal(33, StopsModel.WidenedUpperCapacity(28, 27, 30), 9);   // E23 (b)
    }

    [Fact]
    [Trait("Rule", "П11 в")]
    public void P11v_widening_does_not_decrease_with_the_age_and_is_not_below_it()
    {
        // DL-023 properties 2 and 3 (в), over a grid of ages and capacities with Ŝ_hi ≥ Ŝ_mid.
        foreach (var (hi, mid) in new[] { (28.0, 27.0), (30.0, 27.0), (26.0, 26.0), (40.0, 25.5) })
        {
            double previous = double.NegativeInfinity;
            for (double a = 0; a <= 60; a += 0.25)
            {
                double w = StopsModel.WidenedUpperCapacity(hi, mid, a);
                Assert.True(w >= previous - 1e-12, $"decreased at a = {a} (Ŝ_hi {hi}, Ŝ_mid {mid})");
                Assert.True(w >= a - 1e-12, $"below the age at a = {a}");
                Assert.True(w >= hi - 1e-12, $"below Ŝ_hi at a = {a}");
                previous = w;
            }
        }
    }

    [Fact]
    [Trait("Rule", "П11 в")]
    public void P11v_centre_and_lower_bound_do_not_depend_on_the_widening()
    {
        // DL-023 property 4 (в): with and without the widening, Ŝ_lo', Ŝ_mid', n_mid, n_hi and the window start agree
        // for every age; only the upper capacity, n_lo and the window end may differ.
        var on = StopsRules.Default;
        var off = new StopsRules { AgeOverMedianWidensUpper = false };
        for (double a = 0; a <= 45; a += 1.5)
        {
            var input = Rival(a, 300 + a, 80, N(26), N(27), N(28));
            var x = StopsModel.ForRival(input, on);
            var y = StopsModel.ForRival(input, off);
            Assert.Equal(y.StintCapacity.Lo, x.StintCapacity.Lo, 9);
            Assert.Equal(y.StintCapacity.Mid, x.StintCapacity.Mid, 9);
            Assert.Equal(y.StopsRemaining.Mid, x.StopsRemaining.Mid, 9);
            Assert.Equal(y.StopsRemaining.Hi, x.StopsRemaining.Hi, 9);
            Assert.Equal(y.PitWindowLaps.Lo, x.PitWindowLaps.Lo, 9);
            Assert.Equal(y.PlannedStopLaps, x.PlannedStopLaps);
            Assert.True(x.StintCapacity.Hi >= y.StintCapacity.Hi - 1e-9);
        }
    }

    [Fact]
    [Trait("Rule", "П11 в")]
    public void P11v_explanation_matches_the_example_of_07()
    {
        var text = Line(StopsModel.ForRival(E23(230.05)), StopsRule.P11v).Text;
        Assert.Contains("едет 30-й круг при обычных 27 (максимум 28): оценка вместимости до 33 кругов, пит ожидается с круга 231", text);
    }

    [Fact]
    [Trait("Rule", "П11 г")]
    public void P11g_pace_change_moves_the_time_of_the_stop_not_its_lap()
    {
        // E23 (b): the stop is on lap 231 from P = 230.05; +1 s/lap of pace → 0.95·1 = 0.95 s later, the lap is the same
        // (the planned laps take no pace at all).
        var e = StopsModel.ForRival(E23(230.05));
        Assert.Equal(231, e.PlannedStopLaps[0]);
        foreach (double pace in new[] { 100.0, 104.2 })
        {
            double shift = PaceModel.SecondsToProgress(230.05, 231, pace + 1) - PaceModel.SecondsToProgress(230.05, 231, pace);
            Assert.Equal(0.95, shift, 9);
        }
        Assert.True(double.IsNaN(PaceModel.SecondsToProgress(230.05, 229, 100)));   // behind: not a time "in the past"
    }

    [Fact]
    [Trait("Rule", "П11 г")]
    public void P11g_pace_change_has_its_own_explanation()
    {
        // 07 §13 table: «Темп M изменился: пит на круге 231 ожидается на 0.95 с позже» (E23 b: 231 − 230.05 = 0.95 lap · 1 s).
        var e = StopsModel.ForRival(E23(230.05));
        var slower = StopsModel.Explain(e, "M", new PaceChange(230.05, 100.0, 101.0));
        var line = Assert.Single(slower, l => l.Rule == StopsRule.P11g);
        Assert.Equal("Темп M изменился: пит на круге 231 ожидается на 0.95 с позже", line.Text);
        // Faster by 1 s/lap: the same lap, 0.95 s earlier.
        var faster = StopsModel.Explain(e, "M", new PaceChange(230.05, 101.0, 100.0));
        Assert.Contains("пит на круге 231 ожидается на 0.95 с раньше", Assert.Single(faster, l => l.Rule == StopsRule.P11g).Text);
        // No pace change given, or no planned stop: no П11 (г) line.
        Assert.DoesNotContain(StopsModel.Explain(e, "M"), l => l.Rule == StopsRule.P11g);
        Assert.DoesNotContain(StopsModel.Explain(e, "M", new PaceChange(230.05, 100.0, 100.0)), l => l.Rule == StopsRule.P11g);
        Assert.DoesNotContain(StopsModel.Explain(StopsEstimate.Unknown, "M", new PaceChange(230.05, 100.0, 101.0)), l => l.Rule == StopsRule.P11g);
    }

    [Fact]
    [Trait("Rule", "П11 е")]
    public void P11e_E23b_last_planned_stint_is_4_95_laps_and_shown_in_the_explanation()
    {
        var e = StopsModel.ForRival(E23(230.05));
        Assert.Equal(4.95, e.FinalStintLaps, 9);              // 265 − 260.05
        Assert.True(e.Notes.HasFlag(StopsRuleNotes.ShortFinalStint));
        Assert.Contains("останется 4.95 круга", Line(e, StopsRule.P11e).Text);
    }

    [Fact]
    [Trait("Rule", "П11 е")]
    public void P11e_stint_after_a_garage_exit_or_an_unknown_stop_is_not_representative()
    {
        // Analytic (б): 27, 28, then 31 ended in the garage, then 26 (fuel at its start unknown) → full 27, 28.
        var garage = StopsModel.Analyze([N(27), N(28), new CompletedStint(31, StintEndKind.Garage), N(26)], true, 5);
        Assert.Equal(new double[] { 27, 28 }, garage.FullStints);
        Assert.Contains(new ExcludedStint(26, StintExclusion.AfterUnknownStop), garage.Excluded);
        // Tow or reset is a stop of unknown purpose (П7): the next stint is not representative either.
        var tow = StopsModel.Analyze([N(27), N(28), new CompletedStint(12, StintEndKind.TowOrReset), N(25)], true, 5);
        Assert.Equal(new double[] { 27, 28 }, tow.FullStints);
        // A drive-through gives no fuel (П6): the fuel stint 20 + 8 = 28 runs from a Stop to a Stop and stays in Ŝ.
        var dt = StopsModel.Analyze([N(27), new CompletedStint(20, StintEndKind.DriveThrough), N(8)], true, 5);
        Assert.Equal(new double[] { 27, 28 }, dt.FullStints);
    }

    [Fact]
    [Trait("Rule", "П11 и")]
    public void P11i_planned_stops_never_in_the_past()
    {
        // E23 (b): max(231, ceil(200.05 + 30)) = 231 and ceil(200.05 + 60) = 261 (before DL-017: 228, in the past).
        var b = StopsModel.ForRival(E23(230.05));
        Assert.Equal(new[] { 231, 261 }, b.PlannedStopLaps);
        Assert.True(b.Notes.HasFlag(StopsRuleNotes.StopAtNextCrossing));
        Assert.Contains("круг 231", Line(b, StopsRule.P11i).Text);
        // E18: Z — ceil(49.95 + 25) = 75 and ceil(49.95 + 50) = 100.
        var z = StopsModel.ForRival(Rival(62.70 - 49.95, 62.70, 100 - 62.70, N(25), N(25)));
        Assert.Equal(new[] { 75, 100 }, z.PlannedStopLaps);
        // E17: P = 120 (whole), a = 28 = Ŝ_mid' = max(27, 28), n_mid = 2, p_exit = 120 − 28 = 92:
        // k_1 = max(120 + 1, ceil(92 + 28) = 120) = 121 — lap 120 is already crossed; k_2 = ceil(92 + 56) = 148.
        var e17 = StopsModel.ForRival(Rival(28, 120, 56, N(26), N(27), N(30)));
        Assert.Equal(new[] { 121, 148 }, e17.PlannedStopLaps);
        Assert.True(e17.Notes.HasFlag(StopsRuleNotes.StopAtNextCrossing));
        // E22: P = 328 (whole), Ŝ_mid' = 25 (П8 by a_lo only), centre without a confirmed refuel: a_eff = min(28, 25) = 25
        // (07 E22: "бак пуст сейчас, a_eff = Ŝ"), so the stint is counted from 328 − 25 = 303; n_mid = 3:
        // k_1 = max(329, ceil(303 + 25) = 328) = 329; k_2 = ceil(303 + 50) = 353; k_3 = ceil(303 + 75) = 378.
        var e22 = StopsModel.ForRival(E22());
        Assert.Equal(new[] { 329, 353, 378 }, e22.PlannedStopLaps);
        Assert.True(e22.Notes.HasFlag(StopsRuleNotes.StopAtNextCrossing));
        // E17 and E22 windows start at the current lap, not before it (118 and 324 without max(0, …)).
        Assert.Equal(120, StopsModel.ForRival(Rival(28, 120, 56, N(26), N(27), N(30))).PitWindowLaps.Lo, 9);
        Assert.Equal(328, StopsModel.ForRival(E22()).PitWindowLaps.Lo, 9);
    }

    [Fact]
    [Trait("Rule", "П11 и")]
    public void P11i_invariant_window_and_stops_not_before_the_next_crossing()
    {
        // Invariant (в) over ages below, at and over the capacity, with and without a stop of unknown purpose. Fractional
        // and whole P: with a whole P and the age at Ŝ_mid', ceil(p_exit + Ŝ_mid') is P itself — the lap just crossed.
        foreach (double fraction in new[] { 0.37, 0.0 })
        foreach (bool unknownStop in new[] { false, true })
            for (double a = 0; a <= 45; a += 0.25)
            {
                double p = 200 + fraction + a;
                var stints = unknownStop
                    ? new[] { N(26), N(27), N(28), Anomalous(15) }
                    : new[] { N(26), N(27), N(28) };
                var e = StopsModel.ForRival(Rival(a, p, 90, stints));
                int lapNow = (int)Math.Floor(p);
                if (e.PitWindowLaps.IsKnown) Assert.True(e.PitWindowLaps.Lo >= lapNow, $"window in the past at a = {a}");
                int previous = lapNow;
                foreach (int k in e.PlannedStopLaps)
                {
                    Assert.True(k > previous, $"planned stop {k} not after {previous} at a = {a}");
                    previous = k;
                }
            }
    }

    // ================================================================== П11 (з) and the return after a long absence (06 §14.4, DL-022)

    [Fact]
    [Trait("Rule", "П11 з")]
    public void P11z_E23_stint_with_a_gap_longer_than_the_shortest_pit_lane_is_not_representative()
    {
        var a = StopsModel.Analyze(E23(212.05));
        Assert.Contains(new ExcludedStint(35, StintExclusion.ObservationGap), a.Excluded);
        // П11 (з3) after MATH-07-f1 (DL-027): a gap shorter than Λ_min on the track does not prove that there was no
        // service, but for a completed stint it keeps representativeness — the same division heuristic. The same 35 with
        // a 40 s gap stays in Ŝ.
        var shortGap = E23(212.05) with
        {
            Stints = [N(20), N(26), N(27), N(31) with { CautionLaps = 6 }, N(28), Anomalous(9), N(20), N(35) with { GapSeconds = 40 }],
        };
        Assert.DoesNotContain(new ExcludedStint(35, StintExclusion.ObservationGap), StopsModel.Analyze(shortGap).Excluded);
        Assert.True(StopsModel.IsLongGap(double.NaN, 60));     // unknown length: could hide a stop
        Assert.True(StopsModel.IsLongGap(30, double.NaN));     // unknown Λ_min: could hide a stop
        Assert.False(StopsModel.IsLongGap(0, 60));
    }

    [Theory]
    [Trait("Rule", "П11 з")]
    // Analytic (б): stints 27, 28, 26 (Ŝ 26/27/28), current stint 20 laps, 5 laps since the gap, D = 100.
    // Long gap (90 s) or unknown Λ_min: a_lo = 5, a_hi = 20 → n_lo = n(28, 5) = ceil(77/28) = 3, n_mid = n(27, 20) = 4,
    // n_hi = n(26, 20) = 4.
    // Short gap (30 s < Λ_min 60) on the track — changed by the user's decision (DL-027, DL-032; 07 §13 П11 з3 in the
    // MATH-07-f1 wording): it was «4 (4–4)», «разрыв короче Λ_min остановку скрыть не может». Now the centre is
    // without service, a = 20: n(27, 20) = ceil(93/27) = 4, n(28, 20) = ceil(92/28) = 4, n(26, 20) = ceil(94/26) = 4;
    // the range is the union with the П7 scenario a_lo = 5 (3, 4, 4 above): «4 (3–4)». a_lo of the centre stays 20.
    [InlineData(30, 60, 20, 3, 4, 4)]
    [InlineData(90, 60, 5, 3, 4, 4)]
    [InlineData(30, double.NaN, 5, 3, 4, 4)]
    public void P11z_gap_in_the_current_stint_is_a_stop_of_unknown_purpose(double gap, double lane, double ageLo, double nLo, double nMid, double nHi)
    {
        var e = StopsModel.ForRival(Rival(20, 120, 100, N(27), N(28), N(26)) with
        {
            CurrentGapSeconds = gap, LapsSinceCurrentGap = 5, MinLaneSeconds = lane,
        });
        Assert.Equal(ageLo, e.AgeLo, 9);
        Assert.Equal(20, e.AgeHi, 9);
        AssertRange(e.StopsRemaining, nLo, nMid, nHi);
        Assert.Equal(ageLo < 20, e.Notes.HasFlag(StopsRuleNotes.GapInCurrentStint));
    }

    [Fact]
    [Trait("Rule", "П11 з")]
    [Trait("AC", "AC-M-23")]
    public void Return_after_a_long_absence_gives_a_range_not_zero_and_not_an_improvement()
    {
        // 06 §14.4: ApexHUD off for 7 h (25200 s). The last ordinary stop was 250 laps ago, 5 laps since the return,
        // D = 100, P = 520, Ŝ 26/27/28. a_lo = 5, a_hi = 250 > Ŝ → minimal refuel (П7).
        // n_lo = n(28, 5) = ceil(77/28) = 3; n_mid = n(27, 27) = ceil(100/27) = 4; n_hi = n(26, 26) = ceil(100/26) = 4.
        // Window [520 + max(0, 26 − 250), 520 + (28 − 5)] = 520–543.
        var e = StopsModel.ForRival(Rival(250, 520, 100, N(27), N(28), N(26)) with
        {
            CurrentGapSeconds = 25200, LapsSinceCurrentGap = 5, MinLaneSeconds = 60,
        });
        AssertRange(e.StopsRemaining, 3, 4, 4);
        AssertWindow(e.PitWindowLaps, 520, 543);
        AssertRange(e.StintCapacity, 26, 27, 28);   // 250 laps without data do not prove a 250-lap tank
        Assert.True(e.Notes.HasFlag(StopsRuleNotes.GapInCurrentStint));
        Assert.True(e.Notes.HasFlag(StopsRuleNotes.MinimalRefuel));
        Assert.Contains("разрыв данных", Line(e, StopsRule.P11z).Text);
        Assert.Contains("время без данных", Line(e, StopsRule.P7).Text);
    }

    [Fact]
    [Trait("Rule", "П11 з")]
    [Trait("AC", "AC-M-23")]
    public void Stops_of_a_rival_during_the_gap_are_a_range_never_zero()
    {
        // 06 §14.4. Analytic (б): 235 laps in the gap, age 10 at its start, Ŝ 26/27/28.
        // lo = n(28, 10, 235) = ceil((235 − 18)/28) = 8; mid = n(27, 10, 235) = ceil((235 − 17)/27) = 9; hi unbounded («≥ 8»).
        var cap = RangeCell.Known(26, 27, 28, ValueOrigin.Estimated, Freshness.Fresh, Strength.Strong);
        var g = StopsModel.StopsDuringGap(235, 10, cap);
        Assert.Equal(8, g.Lo, 9);
        Assert.Equal(9, g.Mid, 9);
        Assert.True(double.IsPositiveInfinity(g.Hi));
        Assert.True(g.Flags.HasFlag(ValueFlags.AtLeast));
        // A short gap: n = 0 at the lower end, still "≥ 0" with an open upper end, not an exact 0.
        var shortGap = StopsModel.StopsDuringGap(5, 10, cap);
        Assert.Equal(0, shortGap.Lo, 9);
        Assert.True(double.IsPositiveInfinity(shortGap.Hi));
        // Unknown laps in the gap or unknown capacity: "?", not 0.
        Assert.False(StopsModel.StopsDuringGap(double.NaN, 10, cap).IsKnown);
        Assert.False(StopsModel.StopsDuringGap(235, 10, RangeCell.Unknown).IsKnown);
        // Unknown age at the gap start: a full tank (the fewest stops): n(28, 0, 235) = ceil(207/28) = 8, n(27, 0, 235) = ceil(208/27) = 8.
        var noAge = StopsModel.StopsDuringGap(235, double.NaN, cap);
        Assert.Equal(8, noAge.Lo, 9);
        Assert.Equal(8, noAge.Mid, 9);
    }

    [Fact]
    [Trait("Rule", "П11 з")]
    [Trait("AC", "AC-M-23")]
    public void Unknown_after_a_gap_does_not_improve_anyone_in_the_ranking()
    {
        // 06 §14.4 "позиция не улучшается за счёт неизвестного": a rival whose stops after the gap are open-ended
        // (NT hi = +∞) is never certainly ahead, and every other car keeps it in its worst position.
        var r = PositionModel.RankRanges([T(1, 100, 105, 110, 0), T(2, 90, 120, double.PositiveInfinity, 1), T(3, 130, 135, 140, 2)]);
        AssertPosition(r[0], 1, 1, 2);   // 1: 2 (lo 90 < 110) may be ahead
        AssertPosition(r[1], 1, 2, 3);   // 2: last place only as the bound
        AssertPosition(r[2], 2, 3, 3);   // 3: 1 certainly ahead, 2 possibly
    }

    [Fact]
    [Trait("Rule", "П11 з")]
    public void History_adapter_marks_gaps_caution_laps_partial_start_and_unseen_ends()
    {
        // Synthetic history of a return after an absence: stint 1 (27, Stop), stint 2 ended unseen at the gap
        // (PartialEnd, Gap), stint 3 began after the gap (PartialStart) with 2 caution laps, then the open stint 4.
        var visits = ImmutableList.Create(
            new PitVisit { VisitNumber = 1, Kind = VisitKind.Stop, End = VisitEnd.Completed, StationarySeconds = 28 },
            new PitVisit { VisitNumber = 2, Kind = VisitKind.Stop, End = VisitEnd.Completed, StationarySeconds = 28 });
        var stints = ImmutableList.Create(
            new StintRecord { StintNumber = 1, EndVisit = 1, Laps = 27, StartTime = 0, EndTime = 2700 },
            new StintRecord { StintNumber = 2, StartVisit = 1, Laps = 10, StartTime = 2700, Coverage = CoverageFlags.PartialEnd | CoverageFlags.Gap },
            new StintRecord { StintNumber = 3, StartVisit = 0, EndVisit = 2, Laps = 20, StartTime = 30000, EndTime = 32000, Coverage = CoverageFlags.PartialStart },
            new StintRecord { StintNumber = 4, StartVisit = 2, Laps = 3, StartTime = 32030 });
        var laps = ImmutableList.Create(
            new LapRecord { LapNumber = 40, StintNumber = 3, Flags = LapFlags.Caution },
            new LapRecord { LapNumber = 41, StintNumber = 3, Flags = LapFlags.Caution },
            new LapRecord { LapNumber = 42, StintNumber = 3 });
        var entry = new EntryHistory(0, new EntryIdentity { Key = new EntryKey { CarIdx = 2 } }, EntryStatus.Running,
            laps, visits, stints, ImmutableList<DriverSpell>.Empty, TireHistory.Empty, HistoryCoverage.Full);
        var gaps = new[] { new GapPeriod(GapReason.ProcessRestart, 3800, 29000, 0, 0, 0, 0, 0) };

        var list = StopsModel.CompletedStintsFrom(entry, _ => false, out bool startKnown, gaps);
        Assert.True(startKnown);
        Assert.Equal(3, list.Count);
        Assert.Equal(new CompletedStint(27, StintEndKind.NormalStop), list[0]);
        Assert.Equal(new CompletedStint(10, StintEndKind.Unknown) { GapSeconds = 25200 }, list[1]);   // 29000 − 3800
        Assert.Equal(new CompletedStint(20, StintEndKind.NormalStop) { CautionLaps = 2, PartialStart = true }, list[2]);

        // Without gap periods the length is unknown: counted as a gap that could hide a stop.
        var noPeriods = StopsModel.CompletedStintsFrom(entry, _ => false, out _);
        Assert.True(double.IsNaN(noPeriods[1].GapSeconds));

        // Only stint 1 (observed race start to a green Stop) is representative: stint 2 ended unseen at the gap,
        // stint 3 began after it (start not observed, caution laps). The ages restart at the Stop that ended stint 3.
        var a = StopsModel.Analyze(new RivalStopsInput { Stints = list, CurrentStintLaps = 3, MinLaneSeconds = 60 });
        Assert.Equal(new double[] { 27 }, a.FullStints);
        Assert.Equal(
            new[] { new ExcludedStint(10, StintExclusion.NotFull), new ExcludedStint(20, StintExclusion.UnobservedStart) },
            a.Excluded);
        Assert.Equal(new double[] { 20 }, a.IncompleteBounds);   // П11 (б): stint 3 has no gap → a lower bound
        Assert.Equal(3, a.AgeLo, 9);
        Assert.Equal(3, a.AgeHi, 9);
    }

    // ================================================================== П11 (з) in the MATH-07-f1 wording (DL-027, DL-032), E24
    //
    // 07 §13 E24: representative stints 30, 31, 32 (Ŝ 30/31/32); last ordinary Stop on lap 400; a 20 s telemetry gap at
    // lap 420; Λ_min = 25 s; now 432 laps done, L_rem = 64, K_fin = 496. Literals of 07 E24 (recomputed by
    // tools/Verify-Oracles.ps1); the numbers that 07 does not print (the confirmed visit, the analytic theory case) are
    // hand-computed in the comments and were recomputed by an independent walk over the empty-tank marks (stops = marks
    // before K_fin, stop laps = first crossing at or after each mark), not by the code under test.

    private static readonly CompletedStint[] E24Stints = [N(30), N(31), N(32)];

    /// <summary>E24 (a) X: the visit at 420 crossed the gap (HIST-01-f2: exit unseen) — a stop of unknown purpose.</summary>
    private static RivalStopsInput E24a() => new()
    {
        Stints = [.. E24Stints, new CompletedStint(20, StintEndKind.Unknown) { EndVisitGapSeconds = 20 }],
        CurrentStintLaps = 12,
        MinLaneSeconds = 25,
        Progress = 432,
        DistanceToFinish = 64,
    };

    /// <summary>E24 (b) Y: continuous stint from 400 (a = 32) with a 20 s gap on the track ending at 420 (12 laps ago).</summary>
    private static RivalStopsInput E24b(double gapSeconds = 20, bool atPitLane = false) => new()
    {
        Stints = E24Stints,
        CurrentStintLaps = 32,
        CurrentGapSeconds = gapSeconds,
        LapsSinceCurrentGap = 12,
        CurrentGapAtPitLane = atPitLane,
        MinLaneSeconds = 25,
        Progress = 432,
        DistanceToFinish = 64,
    };

    /// <summary>E24 (a) numbers: «3 (2–3)», window 432–452, Ŝ 30/31/32, stops 433, 463, 494.</summary>
    private static void AssertE24a(StopsEstimate e)
    {
        Assert.Equal(12, e.AgeLo, 9);                      // a_lo = 432 − 420
        Assert.Equal(32, e.AgeHi, 9);                      // a_hi = 432 − 400
        AssertRange(e.StintCapacity, 30, 31, 32);          // П8 by a_lo = 12 only; П11 (в) inactive (12 ≤ 31)
        AssertRange(e.StopsRemaining, 2, 3, 3);            // n(32, 12) = 2; n(31, 31) = 3; n(30, 30) = 3
        AssertWindow(e.PitWindowLaps, 432, 452);           // [432 + max(0, 30 − 32), 432 + (32 − 12)]
        Assert.Equal(new[] { 433, 463, 494 }, e.PlannedStopLaps);   // p_exit = 432 − 31 = 401
        Assert.Equal(2, e.FinalStintLaps, 9);              // 496 − 494
        Assert.True(e.Notes.HasFlag(StopsRuleNotes.PitLaneGap));
        Assert.True(e.Notes.HasFlag(StopsRuleNotes.MinimalRefuel));       // 31 − 32 and 30 − 32 < 0
        Assert.False(e.Notes.HasFlag(StopsRuleNotes.ShortGapInCurrentStint));
        Assert.Null(e.IfServiced);
    }

    [Fact]
    [Trait("Rule", "П11 з")]
    [Trait("Oracle", "E24")]
    [Trait("AC", "AC-M-22")]
    public void P11z1_E24a_car_in_the_box_before_the_telemetry_loss_20s_is_a_stop_of_unknown_purpose()
    {
        var e = StopsModel.ForRival(E24a());
        AssertE24a(e);
        Assert.True(e.Notes.HasFlag(StopsRuleNotes.UnknownStop));
        // The 20-lap stint that ended at the visit across the gap is not representative; Ŝ stays 30/31/32.
        Assert.Contains(new ExcludedStint(20, StintExclusion.NotFull), e.ExcludedStints);
        Assert.Equal(3, e.StintsUsed);
        // Documented error «разрыв короче Λ_min остановку скрыть не может» (the visit lost, a continuous stint from 400,
        // a = 32): Ŝ 32/32/33, «2 (2–2)», window 432–433.
        var lost = StopsModel.ForRival(new RivalStopsInput
        {
            Stints = E24Stints, CurrentStintLaps = 32, Progress = 432, DistanceToFinish = 64, MinLaneSeconds = 25,
        });
        AssertRange(lost.StopsRemaining, 2, 2, 2);
        AssertWindow(lost.PitWindowLaps, 432, 433);
        Assert.NotEqual(lost.StopsRemaining, e.StopsRemaining);
    }

    [Theory]
    [Trait("Rule", "П11 з")]
    [Trait("Oracle", "E24")]
    // П11 (з1): the car on pit road or in the box at a gap boundary — any length, the Λ_min threshold does not apply.
    [InlineData(1.0)]
    [InlineData(20.0)]
    [InlineData(24.9)]
    [InlineData(25.0)]
    [InlineData(600.0)]
    [InlineData(double.NaN)]
    public void P11z1_pit_lane_at_a_gap_boundary_any_length_gives_E24a(double gapSeconds)
    {
        var e = StopsModel.ForRival(E24b(gapSeconds, atPitLane: true));
        AssertE24a(e);
        Assert.True(e.Notes.HasFlag(StopsRuleNotes.GapInCurrentStint));
    }

    [Fact]
    [Trait("Rule", "П11 з")]
    [Trait("Oracle", "E24")]
    public void P11z1_the_gap_of_the_visit_the_open_stint_starts_at_is_not_counted_again_as_a_gap_on_the_track()
    {
        // The open stint starts at the visit across the gap, so the same 20 s gap also touches it; the crossing-based
        // "laps since the gap" can be up to a lap short (11 instead of 12). It is the з1 visit, not a з3 gap on the track:
        // E24 (a) unchanged, no union, one П11 (з) line about the box.
        var e = StopsModel.ForRival(E24a() with { CurrentGapSeconds = 20, LapsSinceCurrentGap = 11 });
        AssertE24a(e);
        Assert.False(e.Notes.HasFlag(StopsRuleNotes.GapInCurrentStint));
        Assert.DoesNotContain("на трассе", Line(e, StopsRule.P11z).Text);
        // A different gap later in the open stint (5 s on the track, 4 laps ago) is з3 on top of (a): a_lo bound 4.
        var later = StopsModel.ForRival(E24a() with { CurrentGapSeconds = 5, LapsSinceCurrentGap = 4 });
        Assert.True(later.Notes.HasFlag(StopsRuleNotes.ShortGapInCurrentStint));
        Assert.Equal(4, later.IfServiced!.AgeLo, 9);
        Assert.Equal(3, later.StopsRemaining.Mid, 9);   // the centre of (a)
    }

    [Fact]
    [Trait("Rule", "П11 з")]
    [Trait("Oracle", "E24")]
    public void P11z1_explanation_names_the_box_the_gap_and_the_assumption()
    {
        // 07 §13: «X: стоял в боксе, когда пропали данные (20 с), — выезд не наблюдался, сервис неизвестен. Центр — без
        // подтверждённой заправки (допущение): 3 остановки; если заправили полностью — 2».
        var e = StopsModel.ForRival(E24a());
        var z = Line(e, StopsRule.P11z).Text;
        Assert.Contains("стоял в боксе", z);
        Assert.Contains("(20 с)", z);
        Assert.Contains("сервис неизвестен", z);
        var p7 = Line(e, StopsRule.P7).Text;
        Assert.Contains("без подтверждённой заправки (допущение): 3", p7);
        Assert.Contains("полностью — 2", p7);
        var rules = StopsModel.Explain(e, "X").Select(l => l.Rule).ToList();
        Assert.Single(rules, r => r == StopsRule.P11z);
    }

    [Fact]
    [Trait("Rule", "П11 з")]
    public void P11z1_stints_touching_a_visit_across_a_gap_are_not_representative()
    {
        // The stint that ended at the visit and the one that started at it are both left out — also when the visit was
        // confirmed later (an ordinary end): the gap hid part of the visit (DL-027).
        var unknown = StopsModel.Analyze(new RivalStopsInput
        {
            Stints = [.. E24Stints, new CompletedStint(20, StintEndKind.Unknown) { EndVisitGapSeconds = 20 }, N(31)],
            CurrentStintLaps = 5, MinLaneSeconds = 25,
        });
        Assert.Equal(new double[] { 30, 31, 32 }, unknown.FullStints);
        Assert.Equal(new[] { new ExcludedStint(20, StintExclusion.NotFull), new ExcludedStint(31, StintExclusion.AfterUnknownStop) }, unknown.Excluded);

        var confirmed = StopsModel.Analyze(new RivalStopsInput
        {
            Stints = [.. E24Stints, N(29) with { EndVisitGapSeconds = 20 }, N(31)],
            CurrentStintLaps = 5, MinLaneSeconds = 25,
        });
        Assert.Equal(new double[] { 30, 31, 32 }, confirmed.FullStints);
        Assert.Equal(new[] { new ExcludedStint(29, StintExclusion.ObservationGap), new ExcludedStint(31, StintExclusion.ObservationGap) }, confirmed.Excluded);
        // A completed stint with a 20 s gap on the track (з3) keeps representativeness: the same division heuristic.
        var onTrack = StopsModel.Analyze(new RivalStopsInput
        {
            Stints = [.. E24Stints, N(29) with { GapSeconds = 20 }], CurrentStintLaps = 5, MinLaneSeconds = 25,
        });
        Assert.Equal(new double[] { 30, 31, 32, 29 }, onTrack.FullStints);
    }

    [Fact]
    [Trait("Rule", "П11 з")]
    [Trait("Oracle", "E24")]
    public void P11z1_history_adapter_visit_across_a_gap_is_unknown_and_a_confirmation_replaces_it()
    {
        // Synthetic history after HIST-01-f2: X stopped in the box (visit 4), the telemetry was lost 42000–42020 while it
        // stood there, it was found on the track at the gap end — exit unseen, the visit AfterGap | Partial, the next
        // stint PartialStart. Stints 30, 31, 32 by ordinary Stops before.
        var visits = ImmutableList.Create(
            new PitVisit { VisitNumber = 1, Kind = VisitKind.Stop, End = VisitEnd.Completed, StationarySeconds = 28, EntryTime = 3000, ExitTime = 3060 },
            new PitVisit { VisitNumber = 2, Kind = VisitKind.Stop, End = VisitEnd.Completed, StationarySeconds = 28, EntryTime = 6200, ExitTime = 6260 },
            new PitVisit { VisitNumber = 3, Kind = VisitKind.Stop, End = VisitEnd.Completed, StationarySeconds = 28, EntryTime = 9500, ExitTime = 9560 },
            new PitVisit
            {
                VisitNumber = 4, Kind = VisitKind.Stop, End = VisitEnd.Completed, EntryTime = 41980, StallStart = 41990, ExitTime = 42020,
                Quality = EventQuality.AfterGap | EventQuality.Partial,
            });
        var stints = ImmutableList.Create(
            new StintRecord { StintNumber = 1, EndVisit = 1, Laps = 30, StartTime = 0, EndTime = 3000 },
            new StintRecord { StintNumber = 2, StartVisit = 1, EndVisit = 2, Laps = 31, StartTime = 3060, EndTime = 6200 },
            new StintRecord { StintNumber = 3, StartVisit = 2, EndVisit = 3, Laps = 32, StartTime = 6260, EndTime = 9500 },
            new StintRecord { StintNumber = 4, StartVisit = 3, EndVisit = 4, Laps = 20, StartTime = 39900, EndTime = 41980 },
            new StintRecord { StintNumber = 5, StartVisit = 4, Laps = 12, StartTime = 42020, Coverage = CoverageFlags.PartialStart });
        var entry = new EntryHistory(0, new EntryIdentity { Key = new EntryKey { CarIdx = 3 } }, EntryStatus.Running,
            ImmutableList<LapRecord>.Empty, visits, stints, ImmutableList<DriverSpell>.Empty, TireHistory.Empty, HistoryCoverage.Full);
        var gaps = new[] { new GapPeriod(GapReason.SourceStale, 42000, 42020, 0, 0, 0, 0, 0) };

        var list = StopsModel.CompletedStintsFrom(entry, _ => false, out bool startKnown, gaps);
        Assert.True(startKnown);
        Assert.Equal(4, list.Count);
        Assert.Equal(new CompletedStint(20, StintEndKind.Unknown) { EndVisitGapSeconds = 20 }, list[3]);   // 42020 − 42000
        var e = StopsModel.ForRival(new RivalStopsInput { Stints = list, CurrentStintLaps = 12, MinLaneSeconds = 25, Progress = 432, DistanceToFinish = 64 });
        AssertE24a(e);

        // Without gap periods the length is unknown, the visit is still a stop of unknown purpose.
        Assert.True(double.IsNaN(StopsModel.CompletedStintsFrom(entry, _ => false, out _)[3].EndVisitGapSeconds));
        Assert.Equal(StintEndKind.Unknown, StopsModel.CompletedStintsFrom(entry, _ => false, out _)[3].End);

        // New reliable data about visit 4 (a mark or a later observation that it was an ordinary refuel): recomputed.
        var marked = StopsModel.CompletedStintsFrom(entry, _ => false, out _, gaps, v => v.VisitNumber == 4 ? StintEndKind.NormalStop : null);
        Assert.Equal(new CompletedStint(20, StintEndKind.NormalStop) { EndVisitGapSeconds = 20 }, marked[3]);
    }

    /// <summary>E24 (b) numbers: «2 (2–3)», window 432–452, stops 433, 464 (centre), «если сервис — 3 (2–3), 432–452».</summary>
    [Fact]
    [Trait("Rule", "П11 з")]
    [Trait("Oracle", "E24")]
    [Trait("AC", "AC-M-22")]
    public void P11z3_E24b_short_gap_on_the_track_centre_without_service_range_is_the_union_with_P7()
    {
        var e = StopsModel.ForRival(E24b());
        // Centre — as without the gap (assumption), a = 32: Ŝ' 32/32/33 (П8, П11 в: max(32, 32 + (32 − 31))), n_mid = 2.
        Assert.Equal(32, e.AgeLo, 9);
        Assert.Equal(32, e.AgeHi, 9);
        AssertRange(e.StopsRemaining, 2, 2, 3);            // n_lo = min(2, 2), n_hi = max(2, 3): «2 (2–3)»
        AssertWindow(e.PitWindowLaps, 432, 452);           // [min(432, 432), max(433, 452)]
        Assert.Equal(432, e.PitWindowLaps.Mid, 9);         // centre: 432 + max(0, 32 − 32)
        Assert.Equal(new[] { 433, 464 }, e.PlannedStopLaps);   // from p_exit = 400: 433, ceil(400 + 64); 496 is not before K_fin
        AssertRange(e.StintCapacity, 30, 32, 33);          // union of 32/32/33 and 30/31/32, centre 32
        Assert.True(e.Notes.HasFlag(StopsRuleNotes.ShortGapInCurrentStint));
        Assert.False(e.Notes.HasFlag(StopsRuleNotes.GapInCurrentStint));
        Assert.False(e.Notes.HasFlag(StopsRuleNotes.PitLaneGap));
        Assert.False(e.Notes.HasFlag(StopsRuleNotes.UnknownStop));   // the centre has no stop of unknown purpose
        // The serviced scenario — П7 with a_lo = 432 − 420 = 12: «3 (2–3)», 432–452, as in (a).
        Assert.NotNull(e.IfServiced);
        AssertRange(e.IfServiced!.StopsRemaining, 2, 3, 3);
        AssertWindow(e.IfServiced.PitWindowLaps, 432, 452);
        Assert.Equal(12, e.IfServiced.AgeLo, 9);
    }

    [Fact]
    [Trait("Rule", "П11 з")]
    [Trait("Oracle", "E24")]
    public void P11z3_E24b_documented_errors()
    {
        // «короткий разрыв остановку скрыть не может»: «2 (2–2)», 432–433 — the uncertainty of service is hidden.
        var hidden = StopsModel.ForRival(E24b(), StopsRules.Default with { ShortGapWidensRange = false });
        AssertRange(hidden.StopsRemaining, 2, 2, 2);
        AssertWindow(hidden.PitWindowLaps, 432, 433);
        // «короткий разрыв на трассе — как стоянка неизвестного назначения» (П7 whole, here by a Λ_min below 20 s): «3 (2–3)»
        // — the centre assumes a refuel in the gap on the track.
        var wholeP7 = StopsModel.ForRival(E24b() with { MinLaneSeconds = 10 });
        AssertRange(wholeP7.StopsRemaining, 2, 3, 3);
        var e = StopsModel.ForRival(E24b());
        Assert.Equal(2, e.StopsRemaining.Mid, 9);
        Assert.NotEqual(hidden.StopsRemaining, e.StopsRemaining);
        Assert.NotEqual(wholeP7.StopsRemaining.Mid, e.StopsRemaining.Mid);
    }

    [Fact]
    [Trait("Rule", "П11 з")]
    [Trait("Oracle", "E24")]
    public void P11z3_explanation_names_the_gap_the_assumption_both_bounds_and_not_a_guaranteed_bound()
    {
        // 07 §13: «Y: разрыв данных 20 с на трассе — обслуживание в нём не наблюдалось. Центр — без обслуживания
        // (допущение): 2 остановки; если в разрыве был сервис — до 3, окно до круга 452». DL-032: the range is not shown
        // as a guaranteed physical bound.
        var lines = StopsModel.Explain(StopsModel.ForRival(E24b()), "Y");
        var z = Assert.Single(lines, l => l.Rule == StopsRule.P11z).Text;
        Assert.StartsWith("Y: разрыв данных 20 с на трассе", z);
        Assert.Contains("обслуживание в нём не наблюдалось", z);
        Assert.Contains("без обслуживания (допущение): 2", z);
        Assert.Contains("если в разрыве был сервис — до 3", z);
        Assert.Contains("окно до круга 452", z);
        Assert.Contains("не гарантированная граница", z);
        // The centre does not assume a refuel: no П7 line «без подтверждённой заправки».
        Assert.DoesNotContain(lines, l => l.Rule == StopsRule.P7);
        // П8 of the centre is labelled as the assumption.
        Assert.Contains("если в разрыве не было обслуживания (допущение)", Assert.Single(lines, l => l.Rule == StopsRule.P8).Text);
    }

    [Theory]
    [Trait("Rule", "П11 з")]
    // Boundary of з2 / з3: «не короче Λ_min» splits (з2, П7 whole: «3 (2–3)»), shorter keeps the centre (з3: «2 (2–3)»).
    [InlineData(25.0, 3, true)]
    [InlineData(60.0, 3, true)]
    [InlineData(24.9, 2, false)]
    [InlineData(1.0, 2, false)]
    public void P11z2_gap_not_shorter_than_lambda_min_is_a_stop_of_unknown_purpose_shorter_is_z3(double gapSeconds, double centre, bool long_)
    {
        var e = StopsModel.ForRival(E24b(gapSeconds));
        AssertRange(e.StopsRemaining, 2, centre, 3);
        AssertWindow(e.PitWindowLaps, 432, 452);
        Assert.Equal(long_, e.Notes.HasFlag(StopsRuleNotes.GapInCurrentStint));
        Assert.Equal(!long_, e.Notes.HasFlag(StopsRuleNotes.ShortGapInCurrentStint));
        Assert.Equal(long_ ? 12 : 32, e.AgeLo, 9);
        Assert.Equal(long_ ? new[] { 433, 463, 494 } : new[] { 433, 464 }, e.PlannedStopLaps);
        Assert.Equal(long_, StopsModel.IsLongGap(gapSeconds, 25));
        // Completed stints: not shorter than Λ_min → not representative (П11 а); shorter → stays.
        var a = StopsModel.Analyze(new RivalStopsInput { Stints = [.. E24Stints, N(29) with { GapSeconds = gapSeconds }], CurrentStintLaps = 1, MinLaneSeconds = 25 });
        Assert.Equal(long_, a.Excluded.Contains(new ExcludedStint(29, StintExclusion.ObservationGap)));
    }

    [Fact]
    [Trait("Rule", "П11 з")]
    public void P11z3_invariants_centre_as_without_the_gap_range_is_the_union_pit_never_in_the_past()
    {
        // Invariants (в), DL-032, over the gap end (laps since it) and fractional / whole P:
        // centre, ages and planned stops = the estimate without the gap; the serviced scenario = П7 with a_lo from the gap
        // end (a long gap at the same point); the range contains both and nothing else; window and stops not in the past.
        foreach (double fraction in new[] { 0.0, 0.37 })
            for (double since = 0; since <= 40; since += 0.5)
            {
                double p = 432 + fraction;
                var gap = E24b() with { Progress = p, CurrentStintLaps = 32 + fraction, LapsSinceCurrentGap = since };
                var e = StopsModel.ForRival(gap);
                var none = StopsModel.ForRival(gap with { CurrentGapSeconds = 0 });
                var serviced = StopsModel.ForRival(gap with { CurrentGapSeconds = 60 });
                Assert.Equal(none.StopsRemaining.Mid, e.StopsRemaining.Mid);
                Assert.Equal(none.PitWindowLaps.Mid, e.PitWindowLaps.Mid);
                Assert.Equal(none.PlannedStopLaps, e.PlannedStopLaps);
                Assert.Equal(none.AgeLo, e.AgeLo);
                Assert.Equal(Math.Min(none.StopsRemaining.Lo, serviced.StopsRemaining.Lo), e.StopsRemaining.Lo);
                Assert.Equal(Math.Max(none.StopsRemaining.Hi, serviced.StopsRemaining.Hi), e.StopsRemaining.Hi);
                Assert.Equal(Math.Min(none.PitWindowLaps.Lo, serviced.PitWindowLaps.Lo), e.PitWindowLaps.Lo);
                Assert.Equal(Math.Max(none.PitWindowLaps.Hi, serviced.PitWindowLaps.Hi), e.PitWindowLaps.Hi);
                int lapNow = (int)Math.Floor(p);
                Assert.True(e.PitWindowLaps.Lo >= lapNow, $"window in the past, since = {since}");
                int previous = lapNow;
                foreach (int k in e.PlannedStopLaps) { Assert.True(k > previous, $"stop {k} in the past, since = {since}"); previous = k; }
                // A gap that ended before the last reference mark (here: the stint start, since ≥ a) changes nothing.
                if (since >= 32 + fraction) Assert.Equal(none.StopsRemaining, e.StopsRemaining);
            }
    }

    [Fact]
    [Trait("Rule", "П11 з")]
    [Trait("Oracle", "E24")]
    public void P11z_new_reliable_data_recomputes_and_narrows_the_range()
    {
        // DL-032: with new reliable data the uncertainty is recomputed.
        var z1 = StopsModel.ForRival(E24a());
        var z3 = StopsModel.ForRival(E24b());

        // (1) Observed visit / manual mark: the visit at 420 was an ordinary refuel. Ŝ 30/31/32 (the 20-lap stint stays
        // out — it touches the gap), a_lo = a_hi = 12: n(32, 12) = ceil(44/32) = 2, n(31, 12) = ceil(45/31) = 2,
        // n(30, 12) = ceil(46/30) = 2 → «2 (2–2)»; window [432 + (30 − 12), 432 + (32 − 12)] = 450–452; stops from
        // p_exit = 420: max(433, ceil(420 + 31)) = 451, ceil(420 + 62) = 482.
        var confirmed = StopsModel.ForRival(E24a() with { Stints = [.. E24Stints, N(20) with { EndVisitGapSeconds = 20 }] });
        AssertRange(confirmed.StopsRemaining, 2, 2, 2);
        AssertWindow(confirmed.PitWindowLaps, 450, 452);
        Assert.Equal(new[] { 451, 482 }, confirmed.PlannedStopLaps);
        Assert.False(confirmed.Notes.HasFlag(StopsRuleNotes.PitLaneGap));
        Assert.Contains(new ExcludedStint(20, StintExclusion.ObservationGap), confirmed.ExcludedStints);
        AssertNarrower(confirmed, z1);
        AssertNarrower(confirmed, z3);

        // (2) No service in the short gap established (the gap is closed): the centre alone, «2 (2–2)», 432–433.
        var noService = StopsModel.ForRival(E24b() with { CurrentGapSeconds = 0 });
        AssertRange(noService.StopsRemaining, 2, 2, 2);
        AssertWindow(noService.PitWindowLaps, 432, 433);
        Assert.Null(noService.IfServiced);
        AssertNarrower(noService, z3);

        // (3) Own car with usable fuel data: FuelTracker's number (07 §5.1), not the gap envelope.
        var fuel = new OwnFuelSample
        {
            Available = true, Confidence = ApexHUD.Core.Telemetry.FuelConfidence.Good, PitStopsRemaining = 2, TankLiters = 85,
            BurnPerLap = 2.8, RaceLapsRemaining = 64, LapsOnFuel = 20,
        };
        var own = StopsModel.ForOwnCar(fuel, E24b());
        AssertRange(own.StopsRemaining, 2, 2, 2);
        Assert.Equal(StopsBasis.OwnFuel, own.Basis);
        var ownNoFuel = StopsModel.ForOwnCar(fuel with { Available = false }, E24b());
        AssertRange(ownNoFuel.StopsRemaining, 2, 2, 3);   // without its fuel the own car is counted as a rival: E24 (b)
    }

    private static void AssertNarrower(StopsEstimate after, StopsEstimate before)
    {
        Assert.True(after.StopsRemaining.Lo >= before.StopsRemaining.Lo && after.StopsRemaining.Hi <= before.StopsRemaining.Hi, "stops widened");
        Assert.True(after.PitWindowLaps.Lo >= before.PitWindowLaps.Lo && after.PitWindowLaps.Hi <= before.PitWindowLaps.Hi, "window widened");
        double widthAfter = after.StopsRemaining.Hi - after.StopsRemaining.Lo + after.PitWindowLaps.Hi - after.PitWindowLaps.Lo;
        double widthBefore = before.StopsRemaining.Hi - before.StopsRemaining.Lo + before.PitWindowLaps.Hi - before.PitWindowLaps.Lo;
        Assert.True(widthAfter < widthBefore, "range did not narrow");
    }

    [Fact]
    [Trait("Rule", "П11 и")]
    [Trait("Oracle", "E22")]
    public void P11i_E22_stop_laps_follow_the_MATH_07_f1_time_line()
    {
        // 07 §13 E22 after MATH-07-f1 (DL-026, DL-027): effective exit 328 − 25 = 303, stops 329, 353, 378; last stint 6.
        var e = StopsModel.ForRival(E22());
        Assert.Equal(new[] { 329, 353, 378 }, e.PlannedStopLaps);
        Assert.Equal(6, e.FinalStintLaps, 9);
        Assert.Null(e.IfServiced);
    }

    // ================================================================== П4 ε≈ as a setting (DL-023), E14, E21, E4

    [Fact]
    [Trait("Rule", "П4")]
    [Trait("Test", "T-MATH-26")]
    public void Epsilon_is_a_setting_with_the_initial_value_1_0_s()
    {
        Assert.Equal(1.0, PositionRules.Default.PracticallyEqualSeconds, 12);
        Assert.Equal(1.0, PositionRules.Default.Epsilon, 12);
        Assert.Equal(2.5, new PositionRules { PracticallyEqualSeconds = 2.5 }.Epsilon, 12);
        Assert.Equal(1.0, new PositionRules { PracticallyEqualSeconds = double.NaN }.Epsilon, 12);
        Assert.Equal(1.0, new PositionRules { PracticallyEqualSeconds = -1 }.Epsilon, 12);
        // E21 (b): 0.30 s apart — practically equal at 1.0, not at 0.2; E13: 1.10 s apart — not at 1.0.
        Assert.True(PositionModel.ArePracticallyEqual(6015.00, 6015.30));
        Assert.False(PositionModel.ArePracticallyEqual(6015.00, 6015.30, new PositionRules { PracticallyEqualSeconds = 0.2 }));
        Assert.False(PositionModel.ArePracticallyEqual(5275.50, 5276.60));
    }

    [Fact]
    [Trait("Rule", "П4")]
    [Trait("Test", "T-MATH-26")]
    public void E21a_practically_equal_net_times_share_their_positions_and_the_setting_changes_it()
    {
        RangedTime[] cars = [T(1, 0, 0, 0, 0), T(2, 0.4, 0.4, 0.4, 1), T(3, 14, 14, 14, 2)];
        var r = PositionModel.RankRanges(cars);
        AssertPosition(r[0], 1, 1, 2);   // C1 — P1, P1–P2 «≈»
        AssertPosition(r[1], 1, 2, 2);   // C2 — P2, P1–P2 «≈»
        AssertPosition(r[2], 3, 3, 3);   // C3 — P3
        Assert.True(r[0].PracticallyEqual && r[1].PracticallyEqual && !r[2].PracticallyEqual);

        // ε≈ = 0.3 s (user setting): 0.4 s apart is no longer "≈" — the §7 ranges as they are (documented error at 1.0).
        var narrow = PositionModel.RankRanges(cars, new PositionRules { PracticallyEqualSeconds = 0.3 });
        AssertPosition(narrow[0], 1, 1, 1);
        AssertPosition(narrow[1], 2, 2, 2);
        Assert.False(narrow[0].PracticallyEqual);

        // Exact equality (C2 also 0): both P1–P2, C1 ahead by the П4 key; never two first places.
        var exact = PositionModel.RankRanges([T(1, 0, 0, 0, 0), T(2, 0, 0, 0, 1), T(3, 14, 14, 14, 2)]);
        AssertPosition(exact[0], 1, 1, 2);
        AssertPosition(exact[1], 1, 2, 2);
    }

    [Fact]
    [Trait("Rule", "П4")]
    [Trait("Test", "T-MATH-26")]
    public void E14_tie_by_the_line_crossing_order_and_only_inside_the_class()
    {
        // GT3: J 120 [114..126], F 90 [87..93], H 120 [117..123]; last crossing J, F, H. GTP: Q 60 [57..63].
        var r = PositionModel.RankRanges([T(1, 114, 120, 126, 0), T(2, 87, 90, 93, 1), T(3, 117, 120, 123, 2), T(4, 57, 60, 63, 0, cls: 2)]);
        AssertPosition(r[1], 1, 1, 1);   // F — P1
        AssertPosition(r[0], 2, 2, 3);   // J — P2, P2–P3 «≈»
        AssertPosition(r[2], 2, 3, 3);   // H — P3, P2–P3 «≈»
        AssertPosition(r[3], 1, 1, 1);   // Q ranks only in GTP
        Assert.True(r[0].PracticallyEqual && r[2].PracticallyEqual && !r[1].PracticallyEqual);
    }

    [Fact]
    [Trait("Rule", "П4")]
    [Trait("Rule", "07 §7")]
    public void E4_net_order_B_A_D_C_with_ranges()
    {
        // 07 §7 E4: A 120 [114..126], B 83 [83..141], C 168 [162..174], D 150 [145..155]; on track A, B, C, D.
        var r = PositionModel.RankRanges([T(1, 114, 120, 126, 0), T(2, 83, 83, 141, 1), T(3, 162, 168, 174, 2), T(4, 145, 150, 155, 3)]);
        AssertPosition(r[1], 1, 1, 2);   // B — P1, P1–P2
        AssertPosition(r[0], 1, 2, 2);   // A — P2, P1–P2
        AssertPosition(r[3], 3, 3, 3);   // D — P3
        AssertPosition(r[2], 4, 4, 4);   // C — P4
    }

    // ================================================================== one line per rule

    [Fact]
    public void Each_rule_has_its_own_explanation_line()
    {
        var lines = StopsModel.Explain(StopsModel.ForRival(E23(230.05)), "M");
        var rules = lines.Select(l => l.Rule).ToList();
        Assert.Equal(rules.Distinct().Count(), rules.Count);
        Assert.Contains(StopsRule.P8, rules);
        Assert.Contains(StopsRule.P11a, rules);
        Assert.Contains(StopsRule.P11v, rules);
        Assert.Contains(StopsRule.P11e, rules);
        Assert.Contains(StopsRule.P11i, rules);
        Assert.All(lines, l => Assert.StartsWith("M", l.Text));
    }
}
