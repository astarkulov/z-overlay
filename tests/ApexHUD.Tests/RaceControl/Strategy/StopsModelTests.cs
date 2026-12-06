using System.Collections.Immutable;
using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.RaceControl.Strategy;
using ApexHUD.Core.Telemetry;

namespace ApexHUD.Tests.RaceControl.Strategy;

/// <summary>
/// MATH-01, remaining stops and pit windows (07 §5, 07 §13 П1, П5–П10). Expected values are the literals of
/// 07 E3, E10, E15–E19 (oracle (а): hand calculation recomputed by tools/Verify-Oracles.ps1), FuelTracker as the
/// existing verified implementation for the own car (г), and invariants (в). The "wrong rule" numbers printed in 07
/// are used where a rule switch of <see cref="StopsRules"/> reproduces them.
/// </summary>
public class StopsModelTests
{
    private static CompletedStint N(double laps) => new(laps, StintEndKind.NormalStop);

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

    // ------------------------------------------------------------------ E3 (07 §5.2)

    [Fact]
    [Trait("Test", "T-MATH-03")]
    public void E3_two_stops_range_two_to_three_window_in_15_to_17_laps()
    {
        // Stints 27, 28, 26 (all green), a = 11, L_rem = 70. Lap now: 81 (arbitrary; the window is relative).
        var e = StopsModel.ForRival(Rival(11, 81, 70, N(27), N(28), N(26)));
        AssertRange(e.StopsRemaining, 2, 2, 3);                // «2 (2–3)»
        Assert.Equal(81 + 15, e.PitWindowLaps.Lo, 9);           // через 15–17
        Assert.Equal(81 + 17, e.PitWindowLaps.Hi, 9);
        AssertRange(e.StintCapacity, 26, 27, 28);
        Assert.Equal(ValueOrigin.Estimated, e.StopsRemaining.Origin);
        Assert.Equal(ValueOrigin.Predicted, e.PitWindowLaps.Origin);
        Assert.Equal(StopsBasis.OwnStints, e.Basis);
        Assert.Equal(Strength.Strong, e.StopsRemaining.Strength);   // 3 full stints, spread 2 laps (07 §9)
    }

    [Fact]
    [Trait("Test", "T-MATH-03")]
    public void E3_boundary_54_over_27_is_exactly_two()
    {
        // n(27) = ceil((70 − (27 − 11))/27) = ceil(54/27) = 2, not 3; n(28) = ceil(53/28) = 2; n(26) = ceil(55/26) = 3.
        Assert.Equal(2, StopsModel.StopsFor(27, 11, 70));
        Assert.Equal(2, StopsModel.StopsFor(28, 11, 70));
        Assert.Equal(3, StopsModel.StopsFor(26, 11, 70));
    }

    [Theory]
    [Trait("Test", "T-MATH-03")]
    [InlineData(30, 10, 20, 0)]   // X = 0 → 0 stops
    [InlineData(30, 10, 20.5, 1)] // 0 < X ≤ Ŝ → one
    [InlineData(30, 10, 50, 1)]   // X = 30 = Ŝ → one
    [InlineData(30, 10, 50.5, 2)] // Ŝ < X ≤ 2Ŝ → two
    public void Stops_count_follows_ceil_of_X_over_capacity(double cap, double age, double dist, int expected)
        => Assert.Equal(expected, StopsModel.StopsFor(cap, age, dist));

    // ------------------------------------------------------------------ E16 (07 §13 cases 8, 9, 14; П6, П7, П10)

    private static readonly CompletedStint[] E16a = [N(27), N(7), N(28), N(27)];

    [Fact]
    [Trait("Test", "T-MATH-21")]
    public void E16a_short_stint_is_excluded_from_capacity_and_widens_the_range()
    {
        // Y finished 100 laps, L_rem = 50, a = 100 − 89 = 11. 7 < 27/2 → excluded; full 27, 28, 27.
        var e = StopsModel.ForRival(Rival(11, 100, 50, E16a));
        Assert.True(e.ShortStintSeen);
        AssertRange(e.StintCapacity, 27, 27, 28);
        AssertRange(e.StopsRemaining, 2, 2, 3);                 // «2 (2–3)»
        // Changed by the user's decision on П10 (2026-12-06, DL-017; MATH-08): the window no longer starts at lap_now
        // after a short stint — 07 §13 E16 (a) "было 100–117 → стало 116–117".
        Assert.Equal(116, e.PitWindowLaps.Lo, 9);
        Assert.Equal(117, e.PitWindowLaps.Hi, 9);               // circles 116–117
    }

    [Fact]
    [Trait("Test", "T-MATH-21")]
    public void E16a_rule_switch_reproduces_the_documented_alternative_without_P10()
    {
        // 07 §13 E16 (a): "если короткий стинт просто выбросить: 2 (2–2), окно 116–117".
        var e = StopsModel.ForRival(Rival(11, 100, 50, E16a), new StopsRules { ShortStintWidensRange = false });
        AssertRange(e.StopsRemaining, 2, 2, 2);
        Assert.Equal(116, e.PitWindowLaps.Lo, 9);
        Assert.Equal(117, e.PitWindowLaps.Hi, 9);
    }

    [Fact]
    [Trait("Test", "T-MATH-21")]
    public void E16b_repair_drive_through_and_splash_do_not_close_a_full_stint()
    {
        // After lap 89: 105 Stop 61.0 (anomaly), 108 DriveThrough, 111 Stop 8.0 (anomaly). Now 114 laps, L_rem = 36.
        // Anomalies are inputs (07 §4.4 is PIT-03): 07 §13 E16 (b) states both as anomalies.
        var stints = new[]
        {
            N(27), N(7), N(28), N(27),
            new CompletedStint(16, StintEndKind.AnomalousStop),
            new CompletedStint(3, StintEndKind.DriveThrough),
            new CompletedStint(3, StintEndKind.AnomalousStop),
        };
        var a = StopsModel.Analyze(stints, true, 3);
        Assert.Equal(new double[] { 27, 28, 27 }, a.FullStints);
        Assert.Equal(new double[] { 7 }, a.ShortStints);
        Assert.Equal(3, a.AgeLo, 9);     // 114 − 111
        Assert.Equal(25, a.AgeHi, 9);    // 114 − 89

        var e = StopsModel.ForRival(Rival(3, 114, 36, stints));
        AssertRange(e.StopsRemaining, 1, 2, 3);                 // «2 (1–3)»
        // Changed by the user's decision on П10 (2026-12-06, DL-017; MATH-08): 114 + max(0, 27 − 25) instead of lap_now
        // — 07 §13 E16 (b) "было 114–139 → стало 116–139".
        Assert.Equal(116, e.PitWindowLaps.Lo, 9);
        Assert.Equal(139, e.PitWindowLaps.Hi, 9);               // 114 + max(0, 28 − 3)
    }

    [Fact]
    [Trait("Test", "T-MATH-21")]
    public void E16b_unconfirmed_refuel_is_not_counted_in_the_middle()
    {
        // 07 §13 E16 (b): "splash засчитан как заправка и в середине: n(27, 3) = 1 — остановки Y занижены".
        Assert.Equal(1, StopsModel.StopsFor(27, 3, 36));
        Assert.Equal(2, StopsModel.StopsFor(27, 25, 36));       // what the model uses for n_mid (a_hi)
    }

    [Fact]
    [Trait("Test", "T-MATH-21")]
    public void Drive_through_adds_laps_to_the_fuel_stint_and_does_not_reset_the_age()
    {
        // Analytic (б), П6: 20 laps → drive-through → 8 laps → normal stop is one 28-lap fuel stint; the current stint
        // after a drive-through keeps counting from the last stop: 5 + 6 = 11 for both ages.
        var stints = new[] { N(27), new CompletedStint(20, StintEndKind.DriveThrough), N(8), new CompletedStint(6, StintEndKind.DriveThrough) };
        var a = StopsModel.Analyze(stints, true, 5);
        Assert.Equal(new double[] { 27, 28 }, a.FullStints);
        Assert.Equal(11, a.AgeLo, 9);
        Assert.Equal(11, a.AgeHi, 9);
    }

    [Fact]
    [Trait("Test", "T-MATH-21")]
    public void Caution_stop_resets_the_age_but_is_not_a_full_stint()
    {
        // §5.2 / П6: a full stint ends with a green Stop. 14 laps ended under caution: not full, the fuel was topped up.
        var stints = new[] { N(27), new CompletedStint(14, StintEndKind.NormalStop, UnderCaution: true), N(28) };
        var a = StopsModel.Analyze(stints, true, 4);
        Assert.Equal(new double[] { 27, 28 }, a.FullStints);
        Assert.Empty(a.ShortStints);
        Assert.Equal(4, a.AgeHi, 9);
    }

    // ------------------------------------------------------------------ E17 (07 §13 case 11, П8)

    [Fact]
    [Trait("Test", "T-MATH-21")]
    public void E17_age_over_capacity_grows_the_capacity_and_keeps_the_window_from_now()
    {
        // V: full stints 26, 27, 30; now lap 120, a = 28, L_rem = 56.
        var e = StopsModel.ForRival(Rival(28, 120, 56, N(26), N(27), N(30)));
        AssertRange(e.StintCapacity, 28, 28, 30);
        AssertRange(e.StopsRemaining, 2, 2, 2);                 // «2 (2–2)»
        Assert.Equal(120, e.PitWindowLaps.Lo, 9);               // circles 120–122, not 118
        Assert.Equal(122, e.PitWindowLaps.Hi, 9);
    }

    [Fact]
    [Trait("Test", "T-MATH-21")]
    public void E17_rule_switch_reproduces_the_documented_extra_stop_without_P8()
    {
        // 07 §13 E17: "без роста вместимости: n(27, 28) = 3, n(26, 28) = 3, то есть 3 (2–3)".
        var e = StopsModel.ForRival(Rival(28, 120, 56, N(26), N(27), N(30)), new StopsRules { CapacityGrowsWithAge = false });
        AssertRange(e.StopsRemaining, 2, 3, 3);
        Assert.Equal(120, e.PitWindowLaps.Lo, 9);   // max(0, …) still keeps the start out of the past
    }

    // ------------------------------------------------------------------ E15 (07 §13 case 7, П5)

    private static readonly double[] W = [26, 27, 28];

    [Fact]
    [Trait("Test", "T-MATH-22")]
    public void E15a_unknown_strategies_use_same_model_stints_and_never_zero_stops()
    {
        // L_rem = 40. W (own stints 26, 27, 28, a = 20); U1 (garage, a = 14); U2 (no stint, a = 3); both same model as W.
        var w = StopsModel.ForRival(Rival(20, 60, 40, N(26), N(27), N(28)));
        AssertRange(w.StopsRemaining, 2, 2, 2);

        var u1 = StopsModel.ForRival(Rival(14, 60, 40, new CompletedStint(31, StintEndKind.Garage)) with { SameModelFullStints = W });
        AssertRange(u1.StopsRemaining, 1, 1, 2);                // «1 (1–2)», boundary 27/27 = 1
        Assert.Equal(StopsBasis.SameModel, u1.Basis);
        Assert.Equal(Strength.Weak, u1.StopsRemaining.Strength);

        var u2 = StopsModel.ForRival(Rival(3, 60, 40) with { SameModelFullStints = W });
        AssertRange(u2.StopsRemaining, 1, 1, 1);                // «1 (1–1)»
        Assert.Equal(StopsBasis.SameModel, u2.Basis);
    }

    [Fact]
    [Trait("Test", "T-MATH-22")]
    public void E15b_no_data_gives_one_stop_with_an_open_upper_end()
    {
        // U3: a = 10, L_rem = 40, no own and no same-model stints; class full stints 26, 27, 28 (W), 29, 30 (O).
        var u3 = StopsModel.ForRival(Rival(10, 60, 40) with { ClassFullStints = [26, 27, 28, 29, 30] });
        Assert.True(u3.StopsRemaining.IsKnown);
        Assert.Equal(1, u3.StopsRemaining.Lo, 9);                // n(30) = ceil(20/30) = 1
        Assert.Equal(1, u3.StopsRemaining.Mid, 9);               // n(28) = ceil(22/28) = 1
        Assert.True(double.IsPositiveInfinity(u3.StopsRemaining.Hi));   // «1 (≥ 1)»
        Assert.True(u3.StopsRemaining.Flags.HasFlag(ValueFlags.AtLeast));
        Assert.Equal(Strength.None, u3.StopsRemaining.Strength);
        Assert.Equal(StopsBasis.ClassUnknownStrategy, u3.Basis);
        Assert.False(u3.StintCapacity.IsKnown);                  // the class numbers are not its capacity
    }

    [Fact]
    [Trait("Test", "T-MATH-22")]
    [Trait("Test", "T-MATH-06")]
    public void No_full_stints_anywhere_in_the_class_is_unknown_not_zero()
    {
        var e = StopsModel.ForRival(Rival(10, 60, 40, new CompletedStint(9, StintEndKind.Garage)));
        Assert.False(e.StopsRemaining.IsKnown);
        Assert.False(e.PitWindowLaps.IsKnown);
        Assert.False(e.StintCapacity.IsKnown);
        Assert.True(double.IsNaN(e.StopsRemaining.Mid));
        Assert.Equal(StopsBasis.None, e.Basis);
    }

    [Fact]
    [Trait("Test", "T-MATH-22")]
    public void Unknown_strategy_never_has_fewer_stops_than_with_a_known_strategy()
    {
        // Invariant (в), 07 §13 general rule: same car, same age and distance; the lower bound with the strategy
        // unknown is not below the known strategy's lower bound with the largest class capacity.
        var known = StopsModel.ForRival(Rival(10, 60, 40, N(30), N(30)));
        var unknown = StopsModel.ForRival(Rival(10, 60, 40) with { ClassFullStints = [26, 27, 28, 29, 30] });
        Assert.True(unknown.StopsRemaining.Lo >= known.StopsRemaining.Lo);
        Assert.True(unknown.StopsRemaining.Hi >= known.StopsRemaining.Hi);
    }

    // ------------------------------------------------------------------ E18, E10 (07 §13 cases 13, 1; П9, П1)

    [Fact]
    [Trait("Test", "T-MATH-22")]
    public void E18_partial_last_lap_is_not_rounded()
    {
        // K_fin = 100. Z: P = 62.70, p_exit = 49.95 → D = 37.30, a = 12.75, Ŝ = 25 → X = 25.05 → 2 stops.
        var z = StopsModel.ForRival(Rival(62.70 - 49.95, 62.70, 100 - 62.70, N(25), N(25)));
        AssertRange(z.StopsRemaining, 2, 2, 2);
        // L: P = 62.90, p_exit = 60.50, Ŝ = 40 → X = −0.50 → 0 stops; no next window.
        var l = StopsModel.ForRival(Rival(62.90 - 60.50, 62.90, 100 - 62.90, N(40), N(40)));
        AssertRange(l.StopsRemaining, 0, 0, 0);
        Assert.False(l.PitWindowLaps.IsKnown);
    }

    [Theory]
    [Trait("Test", "T-MATH-22")]
    [InlineData(36.80, 24.55)]   // D = time/pace — last lap not driven
    [InlineData(37.00, 24.75)]   // floor(D)
    public void E18_rounded_distances_from_the_document_would_give_one_stop(double wrongD, double wrongX)
    {
        // 07 §13 E18 "Ошибки, которые дают Z 1 остановку". X = D − (25 − 12.75).
        Assert.Equal(wrongX, wrongD - (25 - 12.75), 9);
        Assert.Equal(1, StopsModel.StopsFor(25, 12.75, wrongD));
        Assert.Equal(2, StopsModel.StopsFor(25, 12.75, 37.30));
    }

    [Fact]
    [Trait("Test", "T-MATH-22")]
    public void E10_open_stop_is_a_done_stop_the_new_stint_starts_at_p_out()
    {
        // П1: D stands in the box; the new stint starts at p_out = 48.05; K_fin = 98, Ŝ = 30 → X = 19.95 → n = 1.
        var d = StopsModel.ForRival(Rival(0, 48.05, 98 - 48.05, N(30), N(30)));
        AssertRange(d.StopsRemaining, 1, 1, 1);
        // The documented error (the visit counted as a future stop): a = 28.04 at P = 47.99 → n = 2.
        Assert.Equal(2, StopsModel.StopsFor(30, 47.99 - 19.95, 98 - 47.99));
    }

    // ------------------------------------------------------------------ own car (07 §5.1, E19; FuelTracker = oracle г)

    private static OwnFuelSample Copy(FuelTelemetry f) => new()
    {
        FuelLevelLiters = f.FuelLevelLiters,
        TankLiters = f.HasTankCapacity ? f.FuelMaxLiters : double.NaN,
        BurnPerLap = f.BurnUsed > 0 ? f.BurnUsed : double.NaN,
        LapsOnFuel = f.EstLapsOnFuel,
        RaceLapsRemaining = f.RaceLapsRemaining,
        FuelToAddLiters = f.FuelToAddLiters,
        PitStopsRemaining = f.PitStopsRemaining,
        Confidence = f.Confidence,
        Available = true,
    };

    /// <summary>
    /// E19 through FuelTracker: tank 85 L (C_use = 85·1.0), three clean laps at 3.10 L, 45.0 L in the tank at the line,
    /// 50 laps left (leader's laps incl. the current one), margin 1 lap.
    /// </summary>
    private static FuelTelemetry E19Tracker()
    {
        var t = new FuelTracker();
        var s = new FuelSample
        {
            FuelLiters = 45.0f + 3 * 3.10f,
            TankLiters = 85f,
            Lap = 1,
            LapDistPct = 0f,
            IsOnTrack = true,
            SessionState = 4,
            SessionLapsRemain = 50,
            SessionTimeRemain = 604800,
            ReferenceLapSec = 100f,
            IsRaceSession = true,
            Flags = SessionFlagMask.Green,
        };
        t.Update(s, 1.0);
        float start = s.FuelLiters;
        for (int lap = 0; lap < 3; lap++)
        {
            float lapStart = start - lap * 3.10f;
            for (int i = 1; i <= 60; i++)
            {
                float p = i / 60f;
                s.LapDistPct = i == 60 ? 0.001f : p;
                if (i == 60) s.Lap++;
                s.FuelLiters = lapStart - 3.10f * p;
                s.SessionTime += 100.0 / 60;
                t.Update(s, 1.0);
            }
        }
        s.FuelLiters = 45.0f;
        return t.Update(s, 1.0);
    }

    [Fact]
    [Trait("Test", "T-MATH-23")]
    public void E19_partial_refuel_shortens_the_next_stint_and_needs_two_stops_via_FuelTracker()
    {
        var f = E19Tracker();
        Assert.Equal(3.10f, f.BurnUsed, 3);
        Assert.Equal(14.52f, f.EstLapsOnFuel, 2);          // 45.0 / 3.10 (07 §13 E19) — not 27.42 of a full tank
        Assert.Equal(2, f.PitStopsRemaining);               // ceil((51·3.10 − 45.0)/85) = ceil(113.1/85) = 2

        var own = StopsModel.ForOwnCar(Copy(f));
        AssertRange(own.StopsRemaining, 2, 2, 2);
        Assert.Equal(ValueOrigin.Computed, own.StopsRemaining.Origin);
        Assert.Equal(StopsBasis.OwnFuel, own.Basis);
    }

    [Fact]
    [Trait("Test", "T-MATH-23")]
    public void Own_car_takes_FuelTracker_stops_as_they_are_without_a_second_formula()
    {
        // A sample whose fields would give 1 stop by the §5.1 formula with a full tank (85 L, 3.10 L/lap, 50 laps):
        // the model must report FuelTracker's 2, not recompute.
        var sample = new OwnFuelSample
        {
            FuelLevelLiters = 85, TankLiters = 85, BurnPerLap = 3.10, RaceLapsRemaining = 50,
            PitStopsRemaining = 2, Confidence = FuelConfidence.Good, Available = true,
        };
        AssertRange(StopsModel.ForOwnCar(sample).StopsRemaining, 2, 2, 2);
        Assert.Equal(Strength.Strong, StopsModel.ForOwnCar(sample).StopsRemaining.Strength);
    }

    [Fact]
    [Trait("Test", "T-MATH-23")]
    [Trait("Test", "T-MATH-06")]
    public void Own_car_without_a_burn_figure_is_unknown_not_FuelTrackers_zero()
    {
        // FuelTracker reports PitStopsRemaining = 0 when it has no burn yet; that 0 is not an answer.
        var t = new FuelTracker();
        var f = t.Update(new FuelSample
        {
            FuelLiters = 40f, TankLiters = 85f, Lap = 1, IsOnTrack = true, SessionState = 4,
            SessionLapsRemain = 50, SessionTimeRemain = 604800, ReferenceLapSec = 100f, IsRaceSession = true,
        }, 1.0);
        Assert.Equal(0, f.PitStopsRemaining);
        Assert.Equal(FuelConfidence.None, f.Confidence);
        Assert.False(StopsModel.ForOwnCar(Copy(f)).StopsRemaining.IsKnown);

        // Tank unknown (FuelTracker −1) and fuel not available to this client: unknown as well.
        Assert.False(StopsModel.ForOwnCar(Copy(f) with { PitStopsRemaining = -1, Confidence = FuelConfidence.Good, BurnPerLap = 3.1, RaceLapsRemaining = 10 }).StopsRemaining.IsKnown);
        Assert.False(StopsModel.ForOwnCar(new OwnFuelSample()).StopsRemaining.IsKnown);
    }

    [Fact]
    [Trait("Test", "T-MATH-23")]
    public void Own_car_without_fuel_data_is_counted_as_a_rival_with_a_mark()
    {
        // 07 §5.1: crew or spectator — no fuel; the own car is estimated from its stints like a rival (E3 numbers).
        var e = StopsModel.ForOwnCar(new OwnFuelSample { Available = false }, Rival(11, 81, 70, N(27), N(28), N(26)));
        Assert.True(e.OwnFuelUnavailable);
        AssertRange(e.StopsRemaining, 2, 2, 3);
        Assert.Equal(ValueOrigin.Estimated, e.StopsRemaining.Origin);
    }

    // ------------------------------------------------------------------ unknowns and history adapter

    [Fact]
    [Trait("Test", "T-MATH-06")]
    public void Late_join_without_a_seen_refuel_has_unknown_age_and_stops()
    {
        // The first stint began before the history: its length and the age through it are unknown.
        var e = StopsModel.ForRival(Rival(12, 60, 40) with { FirstStintStartKnown = false, SameModelFullStints = W });
        Assert.True(double.IsNaN(e.AgeHi));
        Assert.False(e.StopsRemaining.IsKnown);
        Assert.False(e.PitWindowLaps.IsKnown);
        // A partial first stint is never a full stint.
        var a = StopsModel.Analyze([N(18), N(27)], firstStintStartKnown: false, 5);
        Assert.Equal(new double[] { 27 }, a.FullStints);
        Assert.Equal(5, a.AgeHi, 9);
    }

    [Fact]
    [Trait("Test", "T-MATH-06")]
    public void Unknown_distance_or_progress_gives_unknown_stops_but_keeps_the_capacity()
    {
        var e = StopsModel.ForRival(Rival(11, double.NaN, double.NaN, N(27), N(28), N(26)));
        Assert.False(e.StopsRemaining.IsKnown);
        Assert.False(e.PitWindowLaps.IsKnown);
        AssertRange(e.StintCapacity, 26, 27, 28);
        Assert.Equal(-1, StopsModel.StopsFor(double.NaN, 11, 70));
        Assert.Equal(-1, StopsModel.StopsFor(27, 11, double.NaN));
    }

    [Theory]
    [Trait("Test", "T-MATH-21")]
    [InlineData(VisitKind.Stop, VisitEnd.Completed, false, StintEndKind.NormalStop)]
    [InlineData(VisitKind.Stop, VisitEnd.Completed, true, StintEndKind.AnomalousStop)]
    [InlineData(VisitKind.DriveThrough, VisitEnd.Completed, false, StintEndKind.DriveThrough)]
    [InlineData(VisitKind.TowOrReset, VisitEnd.Completed, false, StintEndKind.TowOrReset)]
    [InlineData(VisitKind.Garage, VisitEnd.Completed, false, StintEndKind.Garage)]
    [InlineData(VisitKind.Unknown, VisitEnd.Completed, false, StintEndKind.Unknown)]
    [InlineData(VisitKind.Stop, VisitEnd.EndUnknown, false, StintEndKind.Unknown)]
    public void Visit_kinds_map_to_stint_ends(VisitKind kind, VisitEnd end, bool anomalous, StintEndKind expected)
        => Assert.Equal(expected, StopsModel.EndKindOf(kind, end, anomalous));

    [Fact]
    [Trait("Test", "T-MATH-21")]
    public void Unknown_visit_kind_keeps_the_uncertainty_in_both_directions()
    {
        // 07 §13: a visit Unknown is neither fuel nor non-fuel → a_lo resets at it, a_hi does not.
        var a = StopsModel.Analyze([N(27), N(28), new CompletedStint(20, StintEndKind.Unknown)], true, 4);
        Assert.Equal(4, a.AgeLo, 9);
        Assert.Equal(24, a.AgeHi, 9);
        Assert.Equal(new double[] { 27, 28 }, a.FullStints);
    }

    [Fact]
    [Trait("Test", "T-MATH-21")]
    public void Completed_stints_are_read_from_the_history_with_the_anomaly_test_supplied()
    {
        // Synthetic history: stints 1–3 closed by visits 1 (Stop), 2 (Stop, anomalous by the supplied test), 3 (DriveThrough).
        var visits = ImmutableList.Create(
            new PitVisit { VisitNumber = 1, Kind = VisitKind.Stop, End = VisitEnd.Completed, StationarySeconds = 28 },
            new PitVisit { VisitNumber = 2, Kind = VisitKind.Stop, End = VisitEnd.Completed, StationarySeconds = 61 },
            new PitVisit { VisitNumber = 3, Kind = VisitKind.DriveThrough, End = VisitEnd.Completed });
        var stints = ImmutableList.Create(
            new StintRecord { StintNumber = 1, EndVisit = 1, Laps = 27 },
            new StintRecord { StintNumber = 2, StartVisit = 1, EndVisit = 2, Laps = 16 },
            new StintRecord { StintNumber = 3, StartVisit = 2, EndVisit = 3, Laps = 3 },
            new StintRecord { StintNumber = 4, StartVisit = 3, Laps = 2 });
        var entry = new EntryHistory(0, new EntryIdentity { Key = new EntryKey { CarIdx = 2 } }, EntryStatus.Running,
            ImmutableList<LapRecord>.Empty, visits, stints, ImmutableList<DriverSpell>.Empty, TireHistory.Empty, HistoryCoverage.Full);

        var list = StopsModel.CompletedStintsFrom(entry, v => v.StationarySeconds > 40, out bool startKnown);
        Assert.True(startKnown);
        Assert.Equal(
            new[] { new CompletedStint(27, StintEndKind.NormalStop), new CompletedStint(16, StintEndKind.AnomalousStop), new CompletedStint(3, StintEndKind.DriveThrough) },
            list);

        var late = entry with { Coverage = new HistoryCoverage { Flags = CoverageFlags.PartialStart } };
        StopsModel.CompletedStintsFrom(late, _ => false, out bool lateKnown);
        Assert.False(lateKnown);
    }
}
