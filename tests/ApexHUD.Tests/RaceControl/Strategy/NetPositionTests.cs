using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.RaceControl.Strategy;
using ApexHUD.Core.Telemetry;

namespace ApexHUD.Tests.RaceControl.Strategy;

/// <summary>
/// MATH-02: base net position (07 §7) — T-MATH-11 (E4 literals), T-MATH-12 (metamorphic invariants of 07 §12),
/// T-MATH-25 (07 §13 cases 1, 2, 7: E10, E15) and T-MATH-26 (cases 5, 6, 12: E14, E21 a), plus the unknown-age rule of
/// 06 §14.4. Expected values are the literals of 07 (oracle (а): hand calculation recomputed by
/// tools/Verify-Oracles.ps1), hand-computed analytic cases (б, arithmetic in the comments) and invariants (в), never
/// a value produced by the code under test.
/// </summary>
public class NetPositionTests
{
    private const int Gt3 = 1;
    private const int Gtp = 2;

    private static RangeCell R(double lo, double mid, double hi, Strength s = Strength.Strong, ValueFlags f = ValueFlags.None) =>
        RangeCell.Known(lo, mid, hi, ValueOrigin.Estimated, Freshness.Fresh, s, f);

    private static RangeCell Exact(double v) => R(v, v, v);

    private static NetTimeInput In(int id, double gap, RangeCell stops, RangeCell loss, int tie, int cls = Gt3,
        RangeCell? rho = null) => new()
    {
        Id = id, ClassId = cls, Gap = gap, Stops = stops, StopLoss = loss, TieOrder = tie,
        OnPitRoad = rho.HasValue, Remainder = rho ?? RangeCell.Unknown,
    };

    private static void AssertRange(RangeCell cell, double lo, double mid, double hi, int digits = 9)
    {
        Assert.True(cell.IsKnown, "expected a known range");
        Assert.Equal(lo, cell.Lo, digits);
        Assert.Equal(mid, cell.Mid, digits);
        Assert.Equal(hi, cell.Hi, digits);
    }

    private static void AssertPos(NetPositionResult r, double best, double centre, double worst)
    {
        Assert.True(r.Position.IsKnown, $"entry {r.Id}: expected a known net position");
        Assert.Equal(best, r.Position.Lo);
        Assert.Equal(centre, r.Position.Mid);
        Assert.Equal(worst, r.Position.Hi);
    }

    // ================================================================== T-MATH-11: E4 (07 §7)

    private static NetTimeInput[] E4()
    {
        var l = R(57, 60, 63);          // E4: L ∈ [57, 63]
        return
        [
            In(0, 0, Exact(2), l, tie: 0),                              // A — leader on track
            In(1, 25, R(1, 1, 2), Exact(58), tie: 1),                   // B — n 1 (1–2), E[L] 58
            In(2, 48, Exact(2), l, tie: 2),                             // C
            In(3, 70, Exact(1), l, tie: 3, rho: R(18, 20, 22)),         // D — in the box, ρ ∈ [18, 22]
        ];
    }

    [Fact]
    [Trait("Test", "T-MATH-11")]
    public void E4_net_times_are_the_literals_of_07_section_7()
    {
        var r = NetPositionModel.Rank(E4());
        AssertRange(r[0].NetTime, 114, 120, 126);
        AssertRange(r[1].NetTime, 83, 83, 141);
        AssertRange(r[2].NetTime, 162, 168, 174);
        AssertRange(r[3].NetTime, 145, 150, 155);
    }

    [Fact]
    [Trait("Test", "T-MATH-11")]
    public void E4_order_is_B_A_D_C_with_ranges_P1_P2_P1_P2_P3_P4()
    {
        var r = NetPositionModel.Rank(E4());
        // On track A, B, C, D; net — B, A, D, C (07 §7 E4).
        var order = r.OrderBy(x => x.Position.Mid).Select(x => x.Id).ToArray();
        Assert.Equal(new[] { 1, 0, 3, 2 }, order);
        AssertPos(r[1], 1, 1, 2);   // B: P1, P1–P2
        AssertPos(r[0], 1, 2, 2);   // A: P2, P1–P2
        AssertPos(r[3], 3, 3, 3);   // D: P3
        AssertPos(r[2], 4, 4, 4);   // C: P4
        Assert.All(r, x => Assert.False(x.PracticallyEqual));
    }

    [Fact]
    [Trait("Test", "T-MATH-11")]
    public void E4_net_gaps_are_plus_37_plus_67_plus_85()
    {
        var r = NetPositionModel.Rank(E4());
        Assert.Equal(0, r[1].NetGap.Mid, 9);
        Assert.Equal(37, r[0].NetGap.Mid, 9);
        Assert.Equal(67, r[3].NetGap.Mid, 9);
        Assert.Equal(85, r[2].NetGap.Mid, 9);
    }

    [Fact]
    [Trait("Test", "T-MATH-11")]
    public void Net_position_is_an_estimate_never_a_measurement_and_marks_a_caution()
    {
        var r = NetPositionModel.Rank(E4(), underCaution: true);
        Assert.All(r, x => Assert.Equal(ValueOrigin.Estimated, x.Position.Origin));
        Assert.All(r, x => Assert.True((x.Position.Flags & ValueFlags.UnderCaution) != 0));
    }

    // ================================================================== T-MATH-12: invariants (07 §12, oracle в)

    [Fact]
    [Trait("Test", "T-MATH-12")]
    public void Without_remaining_stops_the_net_position_is_the_actual_position_in_class()
    {
        // Analytic (б): constant pace 100 s/lap, G = (P_leader − P)·100 (07 §3.1). Oracle: the actual order of 07 §2.2
        // (PositionModel.Rank), an implementation independent of the net ranking.
        var rnd = new Random(20261206);
        for (int run = 0; run < 200; run++)
        {
            int n = rnd.Next(2, 12);
            var progress = new double[n];
            var classes = new int[n];
            for (int i = 0; i < n; i++)
            {
                classes[i] = rnd.Next(1, 3);
                // distinct progress on a 0.05-lap grid: same-class neighbours ≥ 5 s apart, far above ε≈ = 1 s
                progress[i] = 40 + 0.05 * (i * 7 + rnd.Next(0, 5) * 100);
            }
            var cars = Enumerable.Range(0, n).Select(i => new CarProgress { Id = i, ClassId = classes[i], Progress = progress[i] }).ToArray();
            var actual = PositionModel.Rank(cars);
            var inputs = new NetTimeInput[n];
            for (int i = 0; i < n; i++)
            {
                double lead = Enumerable.Range(0, n).Where(j => classes[j] == classes[i]).Max(j => progress[j]);
                inputs[i] = In(i, (lead - progress[i]) * 100, Exact(0), RangeCell.Unknown, tie: -1, cls: classes[i]);
            }
            var net = NetPositionModel.Rank(inputs);
            for (int i = 0; i < n; i++)
            {
                Assert.Equal(actual[i].InClass.Value, net[i].Position.Mid);
                Assert.Equal(actual[i].InClass.Value, net[i].Position.Lo);
                Assert.Equal(actual[i].InClass.Value, net[i].Position.Hi);
            }
        }
    }

    private static NetTimeInput[] RandomClass(Random rnd, int n)
    {
        var inputs = new NetTimeInput[n];
        for (int i = 0; i < n; i++)
        {
            int nLo = rnd.Next(0, 3);
            int nMid = nLo + rnd.Next(0, 2);
            double nHi = rnd.Next(0, 6) == 0 ? double.PositiveInfinity : nMid + rnd.Next(0, 2);
            double lMid = 50 + rnd.Next(0, 200) * 0.1;
            double spread = rnd.Next(0, 50) * 0.1;
            bool pit = rnd.Next(0, 4) == 0;
            double rho = rnd.Next(0, 300) * 0.1;
            inputs[i] = new NetTimeInput
            {
                Id = i, ClassId = Gt3, Gap = rnd.Next(0, 2000) * 0.1, TieOrder = i,
                Stops = R(nLo, nMid, nHi, f: double.IsPositiveInfinity(nHi) ? ValueFlags.AtLeast : ValueFlags.None),
                StopLoss = R(Math.Max(0, lMid - spread), lMid, lMid + spread),
                OnPitRoad = pit, Remainder = pit ? R(Math.Max(0, rho - 2), rho, rho + 2) : RangeCell.Unknown,
            };
        }
        return inputs;
    }

    [Fact]
    [Trait("Test", "T-MATH-12")]
    public void An_extra_stop_never_improves_the_position_of_that_car()
    {
        // ε≈ = 0.25 s: all numbers are on a 0.1 s grid, so no difference sits on the ε≈ boundary.
        var rules = new PositionRules { PracticallyEqualSeconds = 0.25 };
        var rnd = new Random(7);
        for (int run = 0; run < 300; run++)
        {
            var inputs = RandomClass(rnd, rnd.Next(2, 10));
            var before = NetPositionModel.Rank(inputs, rules);
            int i = rnd.Next(0, inputs.Length);
            var s = inputs[i].Stops;
            var more = (NetTimeInput[])inputs.Clone();
            more[i] = more[i] with { Stops = s with { Lo = s.Lo + 1, Mid = s.Mid + 1, Hi = s.Hi + 1 } };
            var after = NetPositionModel.Rank(more, rules);
            Assert.True(after[i].Position.Lo >= before[i].Position.Lo, $"run {run}: best improved");
            Assert.True(after[i].Position.Mid >= before[i].Position.Mid, $"run {run}: centre improved");
            Assert.True(after[i].Position.Hi >= before[i].Position.Hi, $"run {run}: worst improved");
        }
    }

    [Fact]
    [Trait("Test", "T-MATH-12")]
    public void The_same_shift_of_R_for_every_car_does_not_change_the_order_or_the_ranges()
    {
        var rules = new PositionRules { PracticallyEqualSeconds = 0.25 };   // see above: off the 0.1 s grid
        var rnd = new Random(11);
        foreach (double shift in new[] { 13.0, 42.5, 600.0 })
            for (int run = 0; run < 100; run++)
            {
                var inputs = RandomClass(rnd, rnd.Next(2, 10));
                // R + c for everyone: add c to ρ of every car (a car off pit road gets ρ = [c, c, c]).
                var shifted = inputs.Select(x => x with
                {
                    OnPitRoad = true,
                    Remainder = x.OnPitRoad
                        ? x.Remainder with { Lo = x.Remainder.Lo + shift, Mid = x.Remainder.Mid + shift, Hi = x.Remainder.Hi + shift }
                        : Exact(shift),
                }).ToArray();
                var a = NetPositionModel.Rank(inputs, rules);
                var b = NetPositionModel.Rank(shifted, rules);
                for (int i = 0; i < inputs.Length; i++)
                {
                    Assert.Equal(a[i].Position.Lo, b[i].Position.Lo);
                    Assert.Equal(a[i].Position.Mid, b[i].Position.Mid);
                    Assert.Equal(a[i].Position.Hi, b[i].Position.Hi);
                }
            }
    }

    // ================================================================== T-MATH-25: case 1, 2 (E10)

    [Fact]
    [Trait("Test", "T-MATH-25")]
    public void E10_current_pit_is_counted_once_at_5030()
    {
        // ρ by PIT-03: 51.20 − (30.00 − 14.60·0.4) = 27.04 [23.04..31.04].
        var rho = PitLossModel.CurrentVisitRemainder(5030.00, 5000.00, 47.99, 47.95, 48.05, 14.60, R(47.20, 51.20, 55.20));
        AssertRange(rho, 23.04, 27.04, 31.04, 6);

        // Stops after this one (П1, П9): stints 30 and 30, the new stint starts at p_out = 48.05, K_fin = 98.
        var stops = StopsModel.ForRival(new RivalStopsInput
        {
            Stints = [new(30, StintEndKind.NormalStop), new(30, StintEndKind.NormalStop)],
            CurrentStintLaps = 0, Progress = 48.05, DistanceToFinish = 98 - 48.05,
        });
        AssertRange(stops.StopsRemaining, 1, 1, 1);   // X = 19.95, n = ceil(19.95/30) = 1

        var input = In(3, 70.00, stops.StopsRemaining, R(57, 60, 63), tie: 0, rho: rho);
        AssertRange(NetPositionModel.Remaining(input), 80.04, 87.04, 94.04, 6);
        AssertRange(NetPositionModel.NetTime(input), 150.04, 157.04, 164.04, 6);
        // The error "и в R, и в n" would give R = 27.04 + 2·60 = 147.04.
        Assert.NotEqual(147.04, NetPositionModel.Remaining(input).Mid, 6);
    }

    [Fact]
    [Trait("Test", "T-MATH-25")]
    public void E10_remainder_never_goes_negative_at_5070()
    {
        // Lost 70.00 − 5.84 = 64.16 > 55.20: ρ = 0 at every end (case 2).
        var rho = PitLossModel.CurrentVisitRemainder(5070.00, 5000.00, 47.99, 47.95, 48.05, 14.60, R(47.20, 51.20, 55.20));
        AssertRange(rho, 0, 0, 0);
        var input = In(3, 110.00, Exact(1), R(57, 60, 63), tie: 0, rho: rho);
        Assert.Equal(60.00, NetPositionModel.Remaining(input).Mid, 6);
        Assert.Equal(170.00, NetPositionModel.NetTime(input).Mid, 6);   // NT grew by 12.96, the overrun
    }

    [Fact]
    [Trait("Test", "T-MATH-25")]
    public void A_car_on_pit_road_with_an_unknown_remainder_has_an_unknown_net_time_not_zero()
    {
        var input = In(0, 10, Exact(0), RangeCell.Unknown, tie: 0) with { OnPitRoad = true };
        Assert.False(NetPositionModel.NetTime(input).IsKnown);
    }

    // ================================================================== T-MATH-25: case 7 (E15, П5)

    private static readonly double[] SameModelW = [26, 27, 28];

    /// <summary>E15 (a) through StopsModel (MATH-01/08) into the net position: W, O (own, FuelTracker), U1, U2.</summary>
    private static List<NetTimeInput> E15a()
    {
        var loss = R(57, 60, 63);
        var w = StopsModel.ForRival(new RivalStopsInput
        {
            Stints = [new(26, StintEndKind.NormalStop), new(27, StintEndKind.NormalStop), new(28, StintEndKind.NormalStop)],
            CurrentStintLaps = 20, Progress = 101, DistanceToFinish = 40,
        });
        var o = StopsModel.ForOwnCar(new OwnFuelSample
        {
            Available = true, Confidence = FuelConfidence.Good, PitStopsRemaining = 1, TankLiters = 85, BurnPerLap = 3.1,
            RaceLapsRemaining = 40,
        });
        // U1, U2: the only completed stint ended in the garage; same model as W (П5).
        var u1 = StopsModel.ForRival(new RivalStopsInput
        {
            Stints = [new(30, StintEndKind.Garage)], CurrentStintLaps = 14, Progress = 100, DistanceToFinish = 40,
            SameModelFullStints = SameModelW,
        });
        var u2 = StopsModel.ForRival(new RivalStopsInput
        {
            Stints = [new(30, StintEndKind.Garage)], CurrentStintLaps = 3, Progress = 100, DistanceToFinish = 40,
            SameModelFullStints = SameModelW,
        });
        AssertRange(w.StopsRemaining, 2, 2, 2);
        AssertRange(o.StopsRemaining, 1, 1, 1);
        AssertRange(u1.StopsRemaining, 1, 1, 2);
        AssertRange(u2.StopsRemaining, 1, 1, 1);
        // Last crossing in the order of G: W, O, U1, U2.
        return
        [
            In(0, 0, w.StopsRemaining, loss, tie: 0),
            In(1, 45, o.StopsRemaining, loss, tie: 1),
            In(2, 50, u1.StopsRemaining, loss, tie: 2),
            In(3, 95, u2.StopsRemaining, loss, tie: 3),
        ];
    }

    [Fact]
    [Trait("Test", "T-MATH-25")]
    public void E15a_same_model_strategy_gives_O_P1_U1_P2_W_P3_U2_P4()
    {
        var r = NetPositionModel.Rank(E15a());
        AssertRange(r[2].NetTime, 107, 110, 176);   // U1: 50 + 1·57 .. 50 + 2·63
        AssertPos(r[1], 1, 1, 2);   // O: P1, P1–P2
        AssertPos(r[2], 1, 2, 4);   // U1: P2, P1–P4
        AssertPos(r[0], 2, 3, 3);   // W: P3, P2–P3
        AssertPos(r[3], 3, 4, 4);   // U2: P4, P3–P4
    }

    [Fact]
    [Trait("Test", "T-MATH-25")]
    public void E15b_unknown_strategy_stays_in_the_ranking_and_does_not_improve_anyone()
    {
        // U3: no stints of its own, no car of its model; class stints 26, 27, 28 (W), 29, 30 (O); a = 10, L_rem = 40.
        var u3 = StopsModel.ForRival(new RivalStopsInput
        {
            Stints = [new(12, StintEndKind.Garage)], CurrentStintLaps = 10, Progress = 100, DistanceToFinish = 40,
            ClassFullStints = [26, 27, 28, 29, 30],
        });
        Assert.Equal(1, u3.StopsRemaining.Lo);
        Assert.Equal(1, u3.StopsRemaining.Mid);
        Assert.True(double.IsPositiveInfinity(u3.StopsRemaining.Hi));   // «1 (≥ 1)», shown "?"

        var inputs = E15a();
        inputs.Add(In(4, 65, u3.StopsRemaining, R(57, 60, 63), tie: 3));
        inputs[3] = inputs[3] with { TieOrder = 4 };
        var r = NetPositionModel.Rank(inputs);
        Assert.Equal(122, r[4].NetTime.Lo, 9);
        Assert.Equal(125, r[4].NetTime.Mid, 9);
        Assert.True(double.IsPositiveInfinity(r[4].NetTime.Hi));
        AssertPos(r[1], 1, 1, 2);   // O: P1, P1–P2
        AssertPos(r[2], 1, 2, 5);   // U1: P2, P1–P5
        AssertPos(r[0], 2, 3, 4);   // W: P3, P2–P4
        AssertPos(r[4], 2, 4, 5);   // U3: P4, P2–P5 — the last place is only its bound
        AssertPos(r[3], 3, 5, 5);   // U2: P5, P3–P5
    }

    [Fact]
    [Trait("Test", "T-MATH-25")]
    public void An_unknown_input_leaves_the_whole_class_unranked_and_other_classes_untouched()
    {
        // 07 §13 П5: a car with an unknown NT is never dropped from its class (that would improve the others).
        var inputs = E15a();
        inputs.Add(In(4, 65, Exact(1), RangeCell.Unknown, tie: 4));          // n = 1, E[L] unknown
        inputs.Add(In(5, 0, Exact(1), R(57, 60, 63), tie: 0, cls: Gtp));     // another class
        var r = NetPositionModel.Rank(inputs);
        Assert.All(r.Where(x => x.ClassId == Gt3), x => Assert.False(x.Position.IsKnown));
        AssertPos(r[5], 1, 1, 1);
    }

    [Fact]
    [Trait("Test", "T-MATH-25")]
    public void An_unknown_number_of_stops_is_never_zero_and_leaves_the_class_unranked()
    {
        // 07 §13 П5: no full stint anywhere in the class → the strategy of the car is unknown → n unknown. That must
        // never become "0 stops" (it would put the car ahead of everyone who still has to stop): NT unknown, and the
        // net position of the whole class is not shown ("?").
        var none = StopsModel.ForRival(new RivalStopsInput
        {
            Stints = [new(12, StintEndKind.Garage)], CurrentStintLaps = 10, Progress = 100, DistanceToFinish = 40,
        });
        Assert.False(none.StopsRemaining.IsKnown);   // precondition from MATH-01/08: no stints, no class data

        var unknownN = In(4, 65, none.StopsRemaining, R(57, 60, 63), tie: 4);
        Assert.False(NetPositionModel.Remaining(unknownN).IsKnown);
        Assert.False(NetPositionModel.NetTime(unknownN).IsKnown);
        // In the box with a known ρ: ρ alone would be the "n = 0" answer — still unknown.
        var inBox = unknownN with { OnPitRoad = true, Remainder = R(18, 20, 22) };
        Assert.False(NetPositionModel.Remaining(inBox).IsKnown);
        Assert.False(NetPositionModel.NetTime(inBox).IsKnown);

        var inputs = E15a();
        inputs.Add(unknownN);
        inputs.Add(In(5, 0, Exact(1), R(57, 60, 63), tie: 0, cls: Gtp));     // another class
        var r = NetPositionModel.Rank(inputs);
        Assert.False(r[4].NetTime.IsKnown);
        Assert.All(r.Where(x => x.ClassId == Gt3), x =>
        {
            Assert.False(x.Position.IsKnown);
            Assert.False(x.NetGap.IsKnown);
        });
        AssertPos(r[5], 1, 1, 1);
    }

    // ================================================================== T-MATH-26: cases 6, 12 (E14), 5, 6 (E21 a)

    [Fact]
    [Trait("Test", "T-MATH-26")]
    public void Equal_net_times_are_ordered_by_the_tie_key_not_by_the_id_or_the_input_order()
    {
        // Hand case: three cars with NT = 100 exactly (G 40 + 1·60). Tie keys 2, 0, 1 against ids 0, 1, 2 and input
        // order: the П4 key alone gives the centre order id 1, id 2, id 0; all three share P1–P3 ("≈").
        var l = Exact(60);
        var r = NetPositionModel.Rank(
        [
            In(0, 40, Exact(1), l, tie: 2),
            In(1, 40, Exact(1), l, tie: 0),
            In(2, 40, Exact(1), l, tie: 1),
        ]);
        AssertPos(r[1], 1, 1, 3);
        AssertPos(r[2], 1, 2, 3);
        AssertPos(r[0], 1, 3, 3);
        Assert.All(r, x => Assert.True(x.PracticallyEqual));
    }

    [Fact]
    [Trait("Test", "T-MATH-26")]
    public void E14_overlapping_ranges_tie_by_the_last_crossing_and_only_inside_the_class()
    {
        var l = R(57, 60, 63);
        // Ids run against the tie keys (H has a smaller id than J), so the order J, H can only come from the П4 key that
        // Rank passes on, never from the id fallback.
        var r = NetPositionModel.Rank(
        [
            In(7, 0, Exact(2), l, tie: 0),              // J — GT3 leader on track
            In(5, 30, Exact(1), l, tie: 1),             // F
            In(2, 60, Exact(1), l, tie: 2),             // H
            In(3, 0, Exact(1), l, tie: 0, cls: Gtp),    // Q — GTP, not in the GT3 ranking
        ]);
        AssertRange(r[0].NetTime, 114, 120, 126);
        AssertRange(r[1].NetTime, 87, 90, 93);
        AssertRange(r[2].NetTime, 117, 120, 123);
        AssertPos(r[1], 1, 1, 1);   // F — P1, P1
        AssertPos(r[0], 2, 2, 3);   // J — P2, P2–P3 (ahead of H by the last crossing, П4)
        AssertPos(r[2], 2, 3, 3);   // H — P3, P2–P3
        Assert.Equal(30, r[0].NetGap.Mid, 9);
        Assert.Equal(30, r[2].NetGap.Mid, 9);
        // П4: J and H are practically equal (0 < 1.0): "≈", the order is technical.
        Assert.True(r[0].PracticallyEqual && r[2].PracticallyEqual);
        Assert.True((r[0].Position.Flags & ValueFlags.Ambiguous) != 0);
        Assert.False(r[1].PracticallyEqual);
        AssertPos(r[3], 1, 1, 1);   // Q is alone in its class
    }

    [Fact]
    [Trait("Test", "T-MATH-26")]
    public void E14_tie_key_is_the_last_reliable_crossing()
    {
        // J, F, H crossed the line in this order on the same lap (07 §13 E14); П4: more laps first, then earlier.
        var keys = NetPositionModel.TieOrders([(80, 1000.0), (80, 1030.0), (80, 1060.0)]);
        Assert.Equal(new[] { 0, 1, 2 }, keys);
        // more completed laps ahead; no reliable crossing — after all keyed cars
        Assert.Equal(new[] { 1, 0, -1 }, NetPositionModel.TieOrders([(79, 900.0), (80, 1060.0), (-1, double.NaN)]));
    }

    [Fact]
    [Trait("Test", "T-MATH-26")]
    public void Last_reliable_crossing_skips_backfilled_and_after_gap_laps()
    {
        var entry = Composition.Fx.Entry(0) with
        {
            Laps =
            [
                new LapRecord { LapNumber = 10, CrossingTime = 1000, Source = LapTimeSource.SdkLastLap },
                new LapRecord { LapNumber = 11, CrossingTime = 1100, Source = LapTimeSource.CrossingDelta },
                new LapRecord { LapNumber = 12, CrossingTime = double.NaN, Source = LapTimeSource.Unknown, Flags = LapFlags.Backfilled },
                new LapRecord { LapNumber = 13, CrossingTime = 1300, Source = LapTimeSource.SdkLastLap, Flags = LapFlags.AfterGap },
            ],
        };
        Assert.Equal((11, 1100.0), NetPositionModel.LastReliableCrossing(entry));
        Assert.Equal((-1, double.NaN), NetPositionModel.LastReliableCrossing(Composition.Fx.Entry(1)));
    }

    private static NetTimeInput[] E21a() =>
    [
        In(0, 0.0, Exact(0), RangeCell.Unknown, tie: 0),    // C1
        In(1, 0.4, Exact(0), RangeCell.Unknown, tie: 1),    // C2
        In(2, 14.0, Exact(0), RangeCell.Unknown, tie: 2),   // C3
    ];

    [Fact]
    [Trait("Test", "T-MATH-26")]
    public void E21a_practically_equal_results_get_overlapping_ranges_not_a_winner()
    {
        var r = NetPositionModel.Rank(E21a());
        AssertPos(r[0], 1, 1, 2);   // C1 — P1, P1–P2
        AssertPos(r[1], 1, 2, 2);   // C2 — P2, P1–P2
        AssertPos(r[2], 3, 3, 3);   // C3 — P3
        Assert.True(r[0].PracticallyEqual && r[1].PracticallyEqual);
        Assert.True((r[1].Position.Flags & ValueFlags.Ambiguous) != 0);
        Assert.False(r[2].PracticallyEqual);
    }

    [Fact]
    [Trait("Test", "T-MATH-26")]
    public void Epsilon_is_a_setting_with_the_initial_value_1_0_s()
    {
        Assert.Equal(1.0, PositionRules.Default.PracticallyEqualSeconds);
        // With ε≈ = 0.3 s the 0.4 s gap is not "≈": §7 ranges as is (07 §13 E21 a, "диапазоны §7 как есть").
        var r = NetPositionModel.Rank(E21a(), new PositionRules { PracticallyEqualSeconds = 0.3 });
        AssertPos(r[0], 1, 1, 1);
        AssertPos(r[1], 2, 2, 2);
        Assert.False(r[0].PracticallyEqual);
    }

    // ================================================================== 06 §14.4: age known only from below

    [Fact]
    [Trait("Test", "T-MATH-25")]
    public void After_an_unobserved_stint_start_the_stops_are_a_range_that_does_not_improve_the_rival()
    {
        // Ŝ' 26/27/28, a_lo = 5 (laps seen since the gap), D = 40, P = 100.3.
        // n_lo = n(28, 5) = ceil((40 − 23)/28) = 1; n_mid = n(27, 27) = ceil(40/27) = 2; n_hi = n(26, 26) = ceil(40/26) = 2.
        // Window [100, floor(100.3 + 28 − 5)] = 100–123.
        var est = new StopsEstimate { StintCapacity = R(26, 27, 28, Strength.Medium) };
        var e = NetPositionModel.WithUnknownUpperAge(est, 5, 100.3, 40);
        AssertRange(e.StopsRemaining, 1, 2, 2);
        Assert.Equal(100, e.PitWindowLaps.Lo);
        Assert.Equal(123, e.PitWindowLaps.Hi);

        // Not better than any known age a ≥ a_lo at the centre and the upper end (independent: StopsFor per age).
        for (double a = 5; a <= 40; a += 0.5)
        {
            Assert.True(e.StopsRemaining.Mid >= StopsModel.StopsFor(27, Math.Min(a, 27), 40));
            Assert.True(e.StopsRemaining.Hi >= StopsModel.StopsFor(26, Math.Min(a, 26), 40));
        }
        // Unknown capacity → "?", never 0.
        Assert.False(NetPositionModel.WithUnknownUpperAge(new StopsEstimate(), 5, 100.3, 40).StopsRemaining.IsKnown);
    }
}
