using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.RaceControl.Strategy;
using ApexHUD.Core.Telemetry;

namespace ApexHUD.Tests.RaceControl.Strategy;

/// <summary>
/// MATH-01, progress, actual position, gaps and lapping (07 §2, §3) and the absolute leader by progress
/// (07 §13 case 3, П3). Expected values are literals from 07 (E1, E11, E12, E18; oracle (а), recomputed by
/// tools/Verify-Oracles.ps1), simple analytic cases (б) or invariants (в). The predicted crossings fed to
/// <see cref="PositionModel.ProgressAt"/> are the literals printed in 07, not output of a finish model.
/// </summary>
public class PositionModelTests
{
    private static CarProgress Car(int id, double p, int cls = 1, int laps = -1, double crossing = double.NaN, int official = 0) =>
        new() { Id = id, ClassId = cls, Progress = p, LapsCompleted = laps, LastCrossingTime = crossing, OfficialPosition = official };

    // ------------------------------------------------------------------ E1 (07 §2.3, §3.2)

    [Fact]
    [Trait("Test", "T-MATH-01")]
    public void E1_A_is_ahead_at_40_012_against_39_995_although_B_has_the_larger_lap_fraction()
    {
        // A: 40 laps + 0.012; B: 39 laps + 0.995.
        var r = PositionModel.Rank([Car(2, 39.995, laps: 39), Car(1, 40.012, laps: 40)]);
        Assert.Equal(1, r[1].Overall.Value);
        Assert.Equal(2, r[0].Overall.Value);
        Assert.Equal(ValueOrigin.Computed, r[1].Overall.Origin);
        Assert.Equal(0, r[0].LapsBehindClassLeader);   // 0.017 lap apart: not lapped
    }

    [Fact]
    [Trait("Test", "T-MATH-02")]
    public void E1_same_spot_gap_is_1_70_s()
    {
        // A crossed the line of lap 40 at τ = 4012.30 with pace 100: t_A(39.995) = 4012.30 − 0.005·100 = 4011.80;
        // at t = 4013.50 A is at 40 + 1.2/100 = 40.012 and G_AB = 1.70 s (07 §3.2, E1).
        var laps = new[] { new LapRecord { LapNumber = 40, CrossingTime = 4012.30 } };
        double t = 4013.50, pA = 40 + 1.2 / 100;
        Assert.Equal(40.012, pA, 12);
        Assert.Equal(4011.80, PositionModel.TimeAtProgress(laps, 39.995, 100), 9);

        var g = PositionModel.SameSpotGap(t, pA, 39.995, p => PositionModel.TimeAtProgress(laps, p, 100), 100);
        Assert.Equal(1.70, g.Seconds.Value, 9);
        Assert.Equal(ValueOrigin.Computed, g.Seconds.Origin);
        Assert.Equal(0, g.LapsDown);
    }

    [Fact]
    [Trait("Test", "T-MATH-02")]
    public void Time_at_progress_interpolates_between_known_crossings()
    {
        // Analytic (б): crossings 39 at 3912.30 and 40 at 4012.30 → t(39.995) = 3912.30 + 0.995·100 = 4011.80.
        var laps = new[]
        {
            new LapRecord { LapNumber = 39, CrossingTime = 3912.30 },
            new LapRecord { LapNumber = 40, CrossingTime = 4012.30 },
        };
        Assert.Equal(4011.80, PositionModel.TimeAtProgress(laps, 39.995, double.NaN), 9);
        // Without the pace a lone crossing cannot be extrapolated: unknown, not 0.
        Assert.True(double.IsNaN(PositionModel.TimeAtProgress([laps[1]], 39.995, double.NaN)));
    }

    [Fact]
    [Trait("Test", "T-MATH-02")]
    public void Beyond_two_laps_the_gap_is_an_estimate_from_the_leaders_pace()
    {
        // Analytic (б): P_A − P_B = 45.50 − 43.00 = 2.5 > 2 → (P_A − P_B)·P̂_A = 2.5·100 = 250 s, estimate; "+2 кр.".
        var g = PositionModel.SameSpotGap(5000, 45.50, 43.00, _ => 4000, 100);
        Assert.Equal(250, g.Seconds.Value, 9);
        Assert.Equal(ValueOrigin.Estimated, g.Seconds.Origin);
        Assert.Equal(2, g.LapsDown);
    }

    [Fact]
    [Trait("Test", "T-MATH-06")]
    public void Unknown_inputs_give_an_unknown_gap_not_zero()
    {
        var g1 = PositionModel.SameSpotGap(5000, double.NaN, 43.0, _ => 4990, 100);
        Assert.False(g1.Seconds.IsKnown);
        Assert.Equal(-1, g1.LapsDown);
        // History lookup failed and the pace is unknown.
        var g2 = PositionModel.SameSpotGap(5000, 43.5, 43.0, _ => double.NaN, double.NaN);
        Assert.False(g2.Seconds.IsKnown);
        Assert.Equal(0, g2.LapsDown);
    }

    // ------------------------------------------------------------------ lapping (07 §3.2, SC-18 at model level)

    [Fact]
    [Trait("Test", "SC-18")]
    [Trait("Test", "T-MATH-05")]
    public void Lapping_follows_the_progress_difference_even_with_equal_lap_counters()
    {
        // The leader reaches the line one lap ahead of B at the same spot: P 41.000 against 40.000. At this instant
        // CarIdxLapCompleted of the leader has not ticked yet: both counters read 40. Rule: +1 lap by the progress.
        var r = PositionModel.Rank([Car(1, 41.000, laps: 40), Car(2, 40.000, laps: 40)]);
        Assert.Equal(1, r[1].LapsBehindClassLeader);
        Assert.Equal(1, PositionModel.LapsDown(41.000, 40.000));
    }

    [Fact]
    [Trait("Test", "SC-18")]
    [Trait("Test", "T-MATH-05")]
    public void A_leader_who_just_crossed_the_line_does_not_put_the_car_a_lap_down()
    {
        // Counters differ by one (41 against 40) but the progress difference is 41.001 − 40.950 = 0.051 → 0 laps.
        var r = PositionModel.Rank([Car(1, 41.001, laps: 41), Car(2, 40.950, laps: 40)]);
        Assert.Equal(0, r[1].LapsBehindClassLeader);
        // 2.999 laps apart → "+2 кр."; exactly 3 → "+3 кр.".
        Assert.Equal(2, PositionModel.LapsDown(43.999, 41.000));
        Assert.Equal(3, PositionModel.LapsDown(44.000, 41.000));
        Assert.Equal(-1, PositionModel.LapsDown(44.0, double.NaN));
    }

    // ------------------------------------------------------------------ order rules (07 §2.2)

    [Fact]
    [Trait("Test", "T-MATH-01")]
    public void Class_positions_rank_inside_the_class_and_overall_over_all_classes()
    {
        // GTP 50.2 and 49.1; GT3 48.7, 48.9, 47.0 (by hand).
        var r = PositionModel.Rank(
        [
            Car(10, 48.7, cls: 3), Car(11, 50.2, cls: 2), Car(12, 48.9, cls: 3), Car(13, 49.1, cls: 2), Car(14, 47.0, cls: 3),
        ]);
        Assert.Equal(new double[] { 4, 1, 3, 2, 5 }, r.Select(x => x.Overall.Value));
        Assert.Equal(new double[] { 2, 1, 1, 2, 3 }, r.Select(x => x.InClass.Value));
        // GT3 class leader is 12 at 48.9; 14 at 47.0 is 1.9 laps behind → +1 lap.
        Assert.Equal(1, r[4].LapsBehindClassLeader);
    }

    [Fact]
    [Trait("Test", "T-MATH-01")]
    public void Equal_progress_is_broken_by_the_earlier_crossing_of_the_line()
    {
        var r = PositionModel.Rank([Car(1, 30.5, crossing: 3050.4), Car(2, 30.5, crossing: 3050.1)]);
        Assert.Equal(2, r[0].Overall.Value);
        Assert.Equal(1, r[1].Overall.Value);
    }

    [Fact]
    [Trait("Test", "T-MATH-01")]
    public void After_the_checkered_flag_finished_cars_rank_by_laps_then_finish_time()
    {
        var cars = new[]
        {
            new CarProgress { Id = 1, ClassId = 1, Progress = 60.3, Finished = false },
            new CarProgress { Id = 2, ClassId = 1, Progress = 60.01, Finished = true, FinishLaps = 60, FinishTime = 7300.5 },
            new CarProgress { Id = 3, ClassId = 1, Progress = 60.02, Finished = true, FinishLaps = 60, FinishTime = 7299.0 },
            new CarProgress { Id = 4, ClassId = 1, Progress = 59.004, Finished = true, FinishLaps = 59, FinishTime = 7260.0 },
        };
        var r = PositionModel.Rank(cars);
        // 3 (60 laps, 7299.0), 2 (60, 7300.5), 4 (59), then the unfinished 1.
        Assert.Equal(new double[] { 4, 2, 1, 3 }, r.Select(x => x.Overall.Value));
    }

    [Fact]
    [Trait("Test", "T-MATH-06")]
    public void Unknown_progress_gets_an_unknown_position_not_zero_and_does_not_take_a_place()
    {
        var r = PositionModel.Rank([Car(1, double.NaN), Car(2, 12.5), Car(3, 12.9)]);
        Assert.False(r[0].Overall.IsKnown);
        Assert.False(r[0].InClass.IsKnown);
        Assert.Equal(-1, r[0].LapsBehindClassLeader);
        Assert.Equal(2, r[1].Overall.Value);
        Assert.Equal(1, r[2].Overall.Value);
    }

    [Fact]
    [Trait("Test", "T-MATH-23")]
    public void Absolute_leader_is_by_progress_over_all_classes_not_by_the_official_position()
    {
        // During a pit stop A keeps CarIdxPosition 1 until its next crossing; B is ahead by progress. A GT3 car with a
        // better class standing does not matter either (07 §13 case 3).
        var cars = new[] { Car(1, 70.40, cls: 2, official: 1), Car(2, 70.70, cls: 2, official: 2), Car(3, 66.0, cls: 3, official: 9) };
        Assert.Equal(1, PositionModel.AbsoluteLeader(cars));
        Assert.Equal(-1, PositionModel.AbsoluteLeader([Car(1, double.NaN)]));
    }

    // ------------------------------------------------------------------ П3: progress at T_exp (07 §13 E11, E12, E18)

    private static IReadOnlyList<(int, double)> X(params (int, double)[] c) => c;

    [Fact]
    [Trait("Test", "T-MATH-23")]
    public void E11_leader_at_the_time_limit_is_B_by_progress_and_K_is_73()
    {
        // t = 7000, T_exp = 7230. Crossings from 07 §13 E11 (П2: ρ_A = 40 added to A's next crossing).
        var a = X((71, 7045.00), (72, 7145.00), (73, 7245.00));
        var b = X((71, 7030.30), (72, 7131.30), (73, 7232.30), (74, 7333.30));
        Assert.Equal(72.8500, PositionModel.ProgressAt(7230, 7000, 70.95, a), 4);
        Assert.Equal(72.9772, PositionModel.ProgressAt(7230, 7000, 70.70, b), 4);

        var leader = PositionModel.LeaderAt(7230, 7000, [(70.95, a), (70.70, b)]);
        Assert.Equal(1, leader.Index);          // B, although A has CarIdxPosition 1 and is ahead at t
        Assert.Equal(73, leader.CheckeredLap);
        Assert.False(leader.Ambiguous);
    }

    [Fact]
    [Trait("Test", "T-MATH-23")]
    public void E11_RaceEndModel_with_the_leader_by_progress_gives_the_checkered_flag_at_7232_30()
    {
        // B (no stops, pace 101, P 70.70 → 0.30 of the lap left), 230 s left: RaceEndModel (oracle г) gives the
        // leader's first crossing ≥ T_exp; E11 prints B — 73@7232.30. With A (in the box) the plain lap model would
        // not see ρ_A, which is why the leader comes from the progress, not from CarIdxPosition.
        Assert.Equal(7232.30, 7000 + RaceEndModel.LeaderFinishTimed(230, 0.30, 101, extraLap: false), 6);
    }

    [Fact]
    [Trait("Test", "T-MATH-23")]
    public void E12_progress_at_T_exp_before_the_first_crossing_and_between_crossings()
    {
        // (a) A: (7000, 71.50) to 72@7110.00 → 71.9545; B: between 72@7060.60 and 73@7161.60 → 72.3901.
        var aA = X((72, 7110.00), (73, 7210.00), (74, 7310.00));
        var aB = X((72, 7060.60), (73, 7161.60), (74, 7262.60));
        Assert.Equal(71.9545, PositionModel.ProgressAt(7100, 7000, 71.50, aA), 4);
        Assert.Equal(72.3901, PositionModel.ProgressAt(7100, 7000, 71.40, aB), 4);
        var la = PositionModel.LeaderAt(7100, 7000, [(71.50, aA), (71.40, aB)]);
        Assert.Equal(1, la.Index);
        Assert.Equal(73, la.CheckeredLap);

        // (b) A: (7000, 72.20) to 73@7140.00 → 72.7714; B: between 72@7030.00 and 73@7130.00 → 72.7000; 0.0714 > 0.02.
        var bA = X((73, 7140.00));
        var bB = X((72, 7030.00), (73, 7130.00), (74, 7230.00));
        Assert.Equal(72.7714, PositionModel.ProgressAt(7100, 7000, 72.20, bA), 4);
        Assert.Equal(72.7000, PositionModel.ProgressAt(7100, 7000, 71.70, bB), 4);
        var lb = PositionModel.LeaderAt(7100, 7000, [(72.20, bA), (71.70, bB)]);
        Assert.Equal(0, lb.Index);
        Assert.Equal(73, lb.CheckeredLap);
        Assert.False(lb.Ambiguous);
    }

    [Fact]
    [Trait("Test", "T-MATH-22")]
    public void E18_progress_at_T_exp_keeps_the_lap_fraction()
    {
        // L: (10000, 62.90), pace 100: 99@13610, 100@13710 → 99.70. Z without stops: 99@13630, 100@13730 → 99.50;
        // with its stops: 98@13590, 99@13690 → 98.90. K = 100 from L.
        Assert.Equal(99.70, PositionModel.ProgressAt(13680, 13610, 99.0, X((100, 13710.00))), 9);
        Assert.Equal(99.50, PositionModel.ProgressAt(13680, 13630, 99.0, X((100, 13730.00))), 9);
        Assert.Equal(98.90, PositionModel.ProgressAt(13680, 13590, 98.0, X((99, 13690.00), (100, 13850.00))), 9);
        var leader = PositionModel.LeaderAt(13680, 13590,
            [(98.80, X((99, 13610.00), (100, 13710.00))), (98.0, X((99, 13690.00), (100, 13850.00)))]);
        Assert.Equal(0, leader.Index);
        Assert.Equal(100, leader.CheckeredLap);
    }

    [Fact]
    [Trait("Test", "T-MATH-06")]
    public void Progress_outside_the_predicted_schedule_is_unknown()
    {
        var c = X((71, 7045.00));
        Assert.True(double.IsNaN(PositionModel.ProgressAt(7100, 7000, 70.95, c)));   // after the last crossing
        Assert.True(double.IsNaN(PositionModel.ProgressAt(6990, 7000, 70.95, c)));   // before t
        Assert.True(double.IsNaN(PositionModel.ProgressAt(7010, 7000, double.NaN, c)));
        Assert.Equal(-1, PositionModel.LeaderAt(7100, 7000, [(70.95, c)]).Index);
    }

    [Fact]
    [Trait("Test", "T-MATH-23")]
    public void Leader_at_the_limit_is_ambiguous_below_0_02_lap()
    {
        // Analytic (б): both 100 s/lap; P(T) = 50.50 and 50.49 → 0.01 < 0.02.
        var l = PositionModel.LeaderAt(1100, 1000, [(49.50, X((50, 1050.0), (51, 1150.0))), (49.49, X((50, 1051.0), (51, 1151.0)))]);
        Assert.Equal(0, l.Index);
        Assert.True(l.Ambiguous);
    }
}
