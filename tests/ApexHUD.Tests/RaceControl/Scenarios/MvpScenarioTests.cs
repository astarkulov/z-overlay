using System.Diagnostics;
using ApexHUD.Core.RaceControl.Composition;
using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.RaceControl.History.Reducers;
using ApexHUD.Core.Telemetry;
using ApexHUD.Core.Telemetry.Replay;
using ApexHUD.Core.Telemetry.Sdk;
using ApexHUD.Core.Telemetry.Simulation;
using ApexHUD.Tests.RaceControl.History;
using ApexHUD.Windows.RaceControl.Controls.Charts;
using Xunit.Abstractions;

namespace ApexHUD.Tests.RaceControl.Scenarios;

/// <summary>
/// QA-04: the MVP scenarios of 12 §4 through the whole pipeline — simulator → <c>TelemetryService</c> → channel →
/// history → strategy → frame (<see cref="RaceControlRig"/>).
/// <para>Oracles (12 §3): (а) the hand-computed examples of 07 (E3, E4, E7), carried over as literals; (б) analytics of the
/// constant-pace scenarios — numbers derived by hand from the scenario parameters and written next to the assertion;
/// (в) invariants; (г) <c>FuelTracker</c> for the own car; (д) the scenario parameters (laps and lengths of the planned
/// stops, swap laps, the CarIdx reuse times, the sim exit / freeze / replay windows). The simulator's own frame is the
/// ground truth of what happened on track; no expected value is taken from the code under test.</para>
/// <para>Times: the simulator runs at 60 Hz, so a boundary of the scenario is seen within two ticks.</para>
/// </summary>
[Trait("Category", "Scenario")]
public class MvpScenarioTests(ITestOutputHelper output)
{
    private const double TwoTicks = 2.0 / 60 + 1e-9;

    // ================================================================== helpers

    private static EntryHistory CarEntry(RaceHistoryState h, int carIdx)
    {
        int id = h.EntryIdByCarIdx[carIdx];
        Assert.True(id >= 0, $"no entry in CarIdx {carIdx}");
        return h.Entries[id];
    }

    private static int[] Ints(TelemetryFrame f, string name)
    {
        var a = new int[64];
        f.ReadIntArray(name, a, -1);
        return a;
    }

    private static float[] Floats(TelemetryFrame f, string name)
    {
        var a = new float[64];
        f.ReadFloatArray(name, a);
        return a;
    }

    private static RowModel Row(RaceControlFrame f, int carIdx) => f.Rows.Single(r => r.CarIdx == carIdx);

    private void Took(Stopwatch sw, RaceControlRig rig) =>
        output.WriteLine($"wall {sw.Elapsed.TotalSeconds:0.0} s, {rig.Frames} frames, scenario time {rig.Simulator?.Time:0.0} s");

    /// <summary>Laps of an entry are unique and increasing (no duplicate laps, 12 §4 SC-10, SC-22).</summary>
    private static void AssertLapsUnique(EntryHistory e)
    {
        for (int i = 1; i < e.Laps.Count; i++)
            Assert.True(e.Laps[i].LapNumber > e.Laps[i - 1].LapNumber,
                $"entry {e.EntryId}: lap {e.Laps[i].LapNumber} after {e.Laps[i - 1].LapNumber}");
    }

    private static void AssertNoFaults(RaceControlRig rig)
    {
        Assert.Empty(rig.Faults);
        Assert.Equal(0, rig.History.Diagnostics.Faults);
        Assert.Equal(0, rig.Strategy.ComputationsFailed);
    }

    // ================================================================== SC-01: net position (E4)

    /// <summary>
    /// Runs SC-01 to the E4 moment: car 4 (D) has stood 64.6 s of its 81.6 s stop on lap 44 (QA-03 hand arithmetic,
    /// EnduranceScenarios.Sc01). Returns the paused rig with a fresh strategy pass.
    /// </summary>
    private static (RaceControlRig Rig, StrategySnapshot Strategy) Sc01AtE4()
    {
        var rig = RaceControlRig.For("SC-01");
        double stallStart = -1;
        rig.RunUntil(t =>
        {
            var surface = Ints(t.Raw, "CarIdxTrackSurface");
            var laps = Ints(t.Raw, "CarIdxLapCompleted");
            if (stallStart < 0 && surface[4] == 1 && laps[4] >= 44) stallStart = t.SessionTime;
            return stallStart >= 0 && t.SessionTime - stallStart >= 64.6 - 1e-9;
        });
        // One more frame, so the history and the live sample hold the frame of the E4 moment (frames ≤ N − 1 at a tick)
        long n = rig.Frames;
        rig.RunUntil(t => t.Frame > n);
        var s = rig.ComputeStrategyNow();
        Assert.NotNull(s);
        return (rig, s!);
    }

    [Fact]
    [Trait("Test", "SC-01")]
    public void SC01_at_the_E4_moment_the_live_gaps_are_25_48_70_and_D_stands_in_its_stall()
    {
        var sw = Stopwatch.StartNew();
        var (rig, _) = Sc01AtE4();
        using (rig)
        {
            Took(sw, rig);
            AssertNoFaults(rig);
            var live = rig.Service.LiveSample!;
            // (б) equal 100 s pace: G = (P_A − P_X)·100 s — B 25.0, C 48.0, D 70.0 (E4 inputs, EnduranceScenarios.Sc01)
            Assert.Equal(0.0, live.CarAt(1).GapToClassLeader, 1e-9);
            Assert.InRange(live.CarAt(2).GapToClassLeader, 25.0 - 0.1, 25.0 + 0.1);
            Assert.InRange(live.CarAt(3).GapToClassLeader, 48.0 - 0.1, 48.0 + 0.1);
            Assert.InRange(live.CarAt(4).GapToClassLeader, 70.0 - 0.1, 70.0 + 0.1);
            // On track A, B, C, D (E4 "На трассе порядок A, B, C, D")
            Assert.Equal(new[] { 1, 2, 3, 4 }, new[] { 1, 2, 3, 4 }.OrderBy(c => live.CarAt(c).TrackClassPosition).ToArray());
            Assert.Equal(LivePitPhase.InStall, live.CarAt(4).PitPhase);
            // (д) visits so far: A 1 (lap 30), B 2 (20, 40), C 2 (15, 35), D 2 (20, 44 open)
            var h = rig.History.Current;
            Assert.Equal(new[] { 30 }, CarEntry(h, 1).Visits.Select(v => v.EntryLap));
            Assert.Equal(new[] { 20, 40 }, CarEntry(h, 2).Visits.Select(v => v.EntryLap));
            Assert.Equal(new[] { 15, 35 }, CarEntry(h, 3).Visits.Select(v => v.EntryLap));
            Assert.Equal(new[] { 20, 44 }, CarEntry(h, 4).Visits.Select(v => v.EntryLap));
            Assert.Equal(VisitEnd.Open, CarEntry(h, 4).Visits[^1].End);
        }
    }

    /// <summary>
    /// SC-01 (12 §4, DL-049, оракулы б, д по 07 §4.3, §4.4, §5.2, §7, П1, П5, П7, П9): at the E4 moment the expectation is
    /// the independent analytics of the scenario's actual inputs (results/qa04-findings.md §4, §7), not E4's inputs —
    /// E4 itself is checked with its literals by T-MATH-11 (<c>NetPositionTests</c>), unchanged.
    /// <para>Literals of 12 §4: <c>E[L_stop]</c> A, C, D = 27.2 [25.27..29.13], B = 25.9, <c>X</c> = 0; <c>n</c> A 2, B 2,
    /// C 3 (2–3), D 2; <c>ρ_D</c> = 0; net A P1, B P2, D P3 (P3–P4), C P4 (P3–P4). Tolerance 0.05 s on the losses
    /// (qa04-findings §4.5): it covers the one-tick (1/60 s) measurement of <c>S</c> (§6.2) and the two-decimal literals.</para>
    /// </summary>
    [Fact]
    [Trait("Test", "SC-01")]
    public void SC01_net_position_matches_the_scenario_analytics()
    {
        var (rig, s) = Sc01AtE4();
        using (rig)
        {
            AssertNoFaults(rig);
            var h = rig.History.Current;
            EntryStrategy E(int car) => s.EntryAt(CarEntry(h, car).EntryId)!;
            for (int car = 1; car <= 4; car++)
            {
                var es = E(car);
                output.WriteLine($"car {car}: net {es.NetPosition.Lo}/{es.NetPosition.Mid}/{es.NetPosition.Hi}, n {es.StopsRemaining.Lo}/"
                    + $"{es.StopsRemaining.Mid}/{es.StopsRemaining.Hi}, E[L] {es.ExpectedStopLoss.Lo:0.000}/{es.ExpectedStopLoss.Mid:0.000}/"
                    + $"{es.ExpectedStopLoss.Hi:0.000}, X {es.LastVisitLoss.Extra:0.000}, rho {es.CurrentVisitRemainder.Lo:0.000}/"
                    + $"{es.CurrentVisitRemainder.Mid:0.000}/{es.CurrentVisitRemainder.Hi:0.000}");
            }
            const double tol = 0.05;

            // X = 0 (б: laps L, L + 1 of a visit across the line = 103.6 and 103.6 + S, N = 7.2 + S = LL) for every car's last
            // completed visit (A lap 30, B 40, C 35, D 20)
            for (int car = 1; car <= 4; car++)
                Assert.InRange(E(car).LastVisitLoss.Extra, 0.0 - tol, 0.0 + tol);

            // E[L_stop] = OH + E[S] + X: A, C, D 27.2 [25.27..29.13] (class median S 20, σ̂_c 1.927), B 25.9 (own S 18.7, σ̂ 0)
            foreach (int car in new[] { 1, 3, 4 })
            {
                var l = E(car).ExpectedStopLoss;
                Assert.InRange(l.Lo, 25.27 - tol, 25.27 + tol);
                Assert.InRange(l.Mid, 27.2 - tol, 27.2 + tol);
                Assert.InRange(l.Hi, 29.13 - tol, 29.13 + tol);
            }
            var lb = E(2).ExpectedStopLoss;
            Assert.InRange(lb.Lo, 25.9 - tol, 25.9 + tol);
            Assert.InRange(lb.Mid, 25.9 - tol, 25.9 + tol);
            Assert.InRange(lb.Hi, 25.9 - tol, 25.9 + tol);

            // n (07 §5.2 from the observed stints, K_fin = 100): A 2, B 2, C 3 (2–3), D 2
            RangeCell N(int car) => E(car).StopsRemaining;
            Assert.Equal((2.0, 2.0, 2.0), (N(1).Lo, N(1).Mid, N(1).Hi));
            Assert.Equal((2.0, 2.0, 2.0), (N(2).Lo, N(2).Mid, N(2).Hi));
            Assert.Equal((2.0, 3.0, 3.0), (N(3).Lo, N(3).Mid, N(3).Hi));
            Assert.Equal((2.0, 2.0, 2.0), (N(4).Lo, N(4).Mid, N(4).Hi));

            // ρ_D = max(0, E[LL_D] − lost 68.8) = 0 (07 §7): D has stood 64.6 s, E[LL_D] ≤ 29.13
            var rho = E(4).CurrentVisitRemainder;
            Assert.InRange(rho.Lo, 0.0, 0.0 + tol);
            Assert.InRange(rho.Mid, 0.0, 0.0 + tol);
            Assert.InRange(rho.Hi, 0.0, 0.0 + tol);

            // Net position: A P1, B P2, D P3 (P3–P4), C P4 (P3–P4)
            RangeCell Net(int car) => E(car).NetPosition;
            Assert.Equal((1.0, 1.0, 1.0), (Net(1).Lo, Net(1).Mid, Net(1).Hi));
            Assert.Equal((2.0, 2.0, 2.0), (Net(2).Lo, Net(2).Mid, Net(2).Hi));
            Assert.Equal((3.0, 4.0, 4.0), (Net(3).Lo, Net(3).Mid, Net(3).Hi));
            Assert.Equal((3.0, 3.0, 4.0), (Net(4).Lo, Net(4).Mid, Net(4).Hi));
        }
    }

    // ================================================================== SC-03: pit loss across / before the line

    private double Sc03LaneLoss(string id, out PitLossBreakdown fromStrategy)
    {
        var sw = Stopwatch.StartNew();
        using var rig = RaceControlRig.For(id);
        rig.RunUntilScenarioTime(760);
        var s = rig.ComputeStrategyNow()!;
        Took(sw, rig);
        AssertNoFaults(rig);
        var e = CarEntry(rig.History.Current, 1);
        var v = Assert.Single(e.Visits);
        Assert.Equal(VisitKind.Stop, v.Kind);
        Assert.Equal(VisitEnd.Completed, v.End);
        Assert.Equal(5, v.EntryLap);                                   // (д) the stop of lap 5
        Assert.Empty(CarEntry(rig.History.Current, 2).Visits);        // (д) the twin never stops
        fromStrategy = s.EntryAt(e.EntryId)!.LastVisitLoss;
        return v.LaneLossSeconds;
    }

    /// <summary>
    /// SC-03 (12 §4, 07 §12 «Пит-лейн через линию и до линии», оракулы в, д): the same 25 s stop with the pit lane across
    /// the line (SC-03a) and wholly before it (SC-03b) gives the same LL within 0.05 s. (б) QA-03 analytics: 0.12 lap of
    /// pit lane at 1/1.6 of the speed is 19.2 s for 12 s of normal pass, so LL = 7.2 + 25 = 32.2 s.
    /// </summary>
    [Fact]
    [Trait("Test", "SC-03")]
    public void SC03_lane_loss_is_the_same_with_the_pit_lane_across_or_before_the_line()
    {
        double across = Sc03LaneLoss("SC-03a", out var acrossStrategy);
        double before = Sc03LaneLoss("SC-03b", out var beforeStrategy);
        output.WriteLine($"LL across {across:0.000}, before {before:0.000}");
        Assert.InRange(Math.Abs(across - before), 0, 0.05);
        Assert.InRange(across, 32.2 - 0.05, 32.2 + 0.05);
        Assert.InRange(before, 32.2 - 0.05, 32.2 + 0.05);
        // The strategy's breakdown of the same visit (PIT-03) carries the same LL
        Assert.InRange(Math.Abs(acrossStrategy.LaneLoss - beforeStrategy.LaneLoss), 0, 0.05);
        Assert.InRange(acrossStrategy.LaneLoss, 32.2 - 0.05, 32.2 + 0.05);
    }

    // ================================================================== SC-04: rival stints (E3)

    /// <summary>Runs SC-04 until the rival (car 2) has completed lap 92 (E3: a = 11, 70 laps to go) and computes the strategy.</summary>
    private static (RaceControlRig Rig, StrategySnapshot Strategy) Sc04AtLap92()
    {
        var rig = RaceControlRig.For("SC-04");
        rig.RunUntil(t => Ints(t.Raw, "CarIdxLapCompleted")[2] >= 92);
        long n = rig.Frames;
        rig.RunUntil(t => t.Frame > n); // the history and the live sample now hold the crossing frame
        return (rig, rig.ComputeStrategyNow()!);
    }

    [Fact]
    [Trait("Test", "SC-04")]
    public void SC04_rival_history_has_the_E3_stints_27_28_26()
    {
        var sw = Stopwatch.StartNew();
        var (rig, _) = Sc04AtLap92();
        using (rig)
        {
            Took(sw, rig);
            AssertNoFaults(rig);
            var e = CarEntry(rig.History.Current, 2);
            // (д) stops at the ends of laps 27, 55, 81 → three completed stints of 27, 28, 26 laps (E3)
            Assert.Equal(new[] { 27, 55, 81 }, e.Visits.Select(v => v.EntryLap));
            Assert.All(e.Visits, v => Assert.Equal(VisitKind.Stop, v.Kind));
            Assert.Equal(new[] { 27, 28, 26 }, e.Stints.Take(3).Select(st => st.Laps));
            Assert.Equal(4, e.Stints.Count);
            Assert.True(StintReducer.IsOpen(e.Stints[^1]));
        }
    }

    /// <summary>E3 (07 §5.2, оракул а): «2 (2–3)» remaining stops with stints 27, 28, 26, a = 11, L_rem = 70.</summary>
    [Fact]
    [Trait("Test", "SC-04")]
    public void SC04_rival_remaining_stops_are_E3_2_of_2_to_3()
    {
        var (rig, s) = Sc04AtLap92();
        using (rig)
        {
            var es = s.EntryAt(CarEntry(rig.History.Current, 2).EntryId)!;
            output.WriteLine($"n {es.StopsRemaining}");
            Assert.Equal((2.0, 2.0, 3.0), (es.StopsRemaining.Lo, es.StopsRemaining.Mid, es.StopsRemaining.Hi));
        }
    }

    /// <summary>E3 (07 §5.2, оракул а): the window opens in 15–17 laps from lap 92, i.e. laps 107–109.</summary>
    [Fact]   // Skip of QA-04 removed by MATH-02-f2 (DL-048): the visit lap (CarIdxLap) is now converted to 07 §2.1 progress
    [Trait("Test", "SC-04")]
    public void SC04_rival_pit_window_opens_in_15_to_17_laps_E3()
    {
        var (rig, s) = Sc04AtLap92();
        using (rig)
        {
            var es = s.EntryAt(CarEntry(rig.History.Current, 2).EntryId)!;
            output.WriteLine($"window {es.PitWindowLaps}");
            Assert.Equal(92 + 15, es.PitWindowLaps.Lo);
            Assert.Equal(92 + 17, es.PitWindowLaps.Hi);
        }
    }

    // ================================================================== SC-05: double stint

    /// <summary>
    /// SC-05 (12 §4, 07 §12 «Двойной стинт», оракулы б, в): car 3 swaps the driver on lap 8 without new tyres (PW-05 mark
    /// "не меняли"). Before its second stop: 2 stints, the second one with the new driver; with the mark the tyre age
    /// continues from the race start — at 15 laps completed it is "≥ 15" (laps from the start, б), without the mark the
    /// lap-8 visit is an unknown tyre outcome and the age is "≥ 7" (07 §5.4).
    /// </summary>
    [Fact]
    [Trait("Test", "SC-05")]
    public void SC05_double_stint_two_stints_and_the_tyre_age_continues_after_not_changed()
    {
        var sw = Stopwatch.StartNew();
        using var rig = RaceControlRig.For("SC-05");
        rig.RunUntil(t => Ints(t.Raw, "CarIdxLapCompleted")[3] >= 15);
        long n = rig.Frames;
        rig.RunUntil(t => t.Frame > n + 60); // a second on lap 16, before the lap-16 stop
        Took(sw, rig);
        AssertNoFaults(rig);

        var h = rig.History.Current;
        var e = CarEntry(h, 3);
        var v1 = Assert.Single(e.Visits);
        Assert.Equal(8, v1.EntryLap);                                              // (д) swap on lap 8
        Assert.NotEqual(v1.DriverBefore, v1.DriverAfter);
        Assert.Equal(EnduranceScenarios.DriverUserId(3, 1), h.Drivers[v1.DriverAfter].Identity.UserId);
        Assert.Equal(2, e.Stints.Count);                                           // 2 stints (б)
        Assert.Equal(new[] { v1.DriverAfter }, e.Stints[1].DriverIds);

        var before = rig.Compose();
        var ageBefore = Row(before, 3).TireAgeLaps;
        Assert.Equal(15.0, Row(before, 3).Laps.Value);
        Assert.Equal((7.0, ValueFlags.AtLeast), (ageBefore.Lo, ageBefore.Flags & ValueFlags.AtLeast));

        var mark = new AddObservation(Guid.NewGuid(), e.EntryId, v1.VisitNumber,
            new ObservationMarks { Kinds = ObservationKindSet.TyresNotChanged }, null, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        Assert.True(rig.History.TryEnqueue(mark));
        rig.ApplyCommands();

        var after = rig.Compose();
        var e2 = CarEntry(rig.History.Current, 3);
        Assert.Equal(2, e2.Stints.Count);
        Assert.Equal(TyreChangeOutcome.NotChanged, e2.Stints[1].TyresAtStart);
        var ageAfter = Row(after, 3).TireAgeLaps;
        Assert.Equal((15.0, ValueFlags.AtLeast), (ageAfter.Lo, ageAfter.Flags & ValueFlags.AtLeast));   // continues: 15 = 7 + 8
    }

    // ================================================================== SC-06: short final top-up (E7)

    /// <summary>
    /// SC-06 (12 §4, 07 §5.1 E7, оракулы а, г): the own car stops on lap 5 with 20 laps to go and ≈ 3.0 L, burning
    /// 3.10 L/lap, margin 1 lap: FuelTracker asks for 21·3.10 − 3.0 = 62.1 L; at 2.6 L/s that is 23.9 s. The live sample
    /// carries FuelTracker's value (AC-M-10), and the history's refuel observation of the stop is 62.1 L in 23.9 s.
    /// </summary>
    [Fact]
    [Trait("Test", "SC-06")]
    public void SC06_short_final_top_up_is_62_1_L_in_23_9_s_and_matches_FuelTracker()
    {
        var sw = Stopwatch.StartNew();
        using var rig = RaceControlRig.For("SC-06");
        double snapAdd = double.NaN, liveAdd = double.NaN;
        // Stop where the car enters its stall: the values the strategist sees at the stop
        rig.RunUntil(t => Ints(t.Raw, "CarIdxTrackSurface")[1] == 1);
        long n = rig.Frames;
        rig.RunUntil(t =>
        {
            if (t.Frame <= n + 1) return false;
            snapAdd = t.Snapshot!.Fuel.FuelToAddLiters;
            liveAdd = t.Live!.OwnFuel.FuelToAddLiters;
            return true;
        });
        output.WriteLine($"FuelToAdd snapshot {snapAdd:0.000} live {liveAdd:0.000}");
        Assert.InRange(snapAdd, 62.1 - 0.1, 62.1 + 0.1);                         // E7 (а)
        Assert.InRange(liveAdd, snapAdd - 0.06, snapAdd + 0.06);                   // (г) FuelTracker, the same value in the sample

        rig.RunUntilScenarioTime(800);
        Took(sw, rig);
        AssertNoFaults(rig);
        var e = CarEntry(rig.History.Current, 1);
        Assert.Equal(e.EntryId, rig.History.Current.OwnEntryId);
        var v = Assert.Single(e.Visits);
        Assert.Equal(5, v.EntryLap);
        var refuel = Assert.Single(e.PitServices, p => p.VisitNumber == v.VisitNumber && p.Refuel is not null).Refuel!.Value;
        output.WriteLine($"refuel {refuel}");
        Assert.InRange(refuel.Liters, 62.1 - 0.05, 62.1 + 0.05);                   // E7: 65.1 − 3.0
        Assert.InRange(refuel.EndTime - refuel.StartTime, 23.9 - 0.05, 23.9 + 0.05);
    }

    // ================================================================== SC-07: driver swap

    /// <summary>
    /// SC-07 (12 §4, 07 §12 «Смена пилота», оракулы б, д): car 2 swaps in a 35 s stop on lap 4, car 5 in a stop on lap 6
    /// that lasts the 30 s timer. DriverChanged is bound to the visit; a stop of ≥ 30 s with a driver change is not an anomaly.
    /// </summary>
    [Fact]
    [Trait("Test", "SC-07")]
    public void SC07_driver_change_is_bound_to_the_visit_and_a_30_s_stop_with_it_is_not_an_anomaly()
    {
        var sw = Stopwatch.StartNew();
        using var rig = RaceControlRig.For("SC-07");
        rig.RunUntilScenarioTime(1000);
        var s = rig.ComputeStrategyNow()!;
        Took(sw, rig);
        AssertNoFaults(rig);
        var h = rig.History.Current;

        foreach (var (car, lap, stop) in new[] { (2, 4, 35.0), (5, 6, 30.0) })
        {
            var e = CarEntry(h, car);
            var v = Assert.Single(e.Visits);
            Assert.Equal(lap, v.EntryLap);                                        // (д)
            Assert.InRange(v.StationarySeconds, stop - TwoTicks, stop + TwoTicks);   // (д) 35 s; 20 s planned → 30 s timer
            Assert.NotEqual(v.DriverBefore, v.DriverAfter);
            Assert.Equal(EnduranceScenarios.DriverUserId(car, 1), h.Drivers[v.DriverAfter].Identity.UserId);
            Assert.Equal(v.DriverAfter, e.CurrentDriverId);
            Assert.Contains(h.EventLog, l => l.Kind == RaceEventKind.DriverChanged && l.EntryId == e.EntryId && l.VisitNumber == v.VisitNumber);
            Assert.Equal(2, e.DriverSpells.Count);
            var es = s.EntryAt(e.EntryId)!;
            Assert.False(es.StationaryAnomaly, $"car {car}: a {stop} s stop with a driver change flagged as an anomaly");
            Assert.DoesNotContain(s.Alerts, a => a.EntryId == e.EntryId && a.Kind is AlertKind.StationaryLonger or AlertKind.StationaryShorter);
        }
        // Car 4: a 25 s stop without a swap keeps its driver
        var c4 = Assert.Single(CarEntry(h, 4).Visits);
        Assert.Equal(c4.DriverBefore, c4.DriverAfter);
    }

    // ================================================================== SC-08: undo of a manual mark

    /// <summary>
    /// SC-08 (12 §4, оракул в): Added → Corrected → Retracted → Reinstated on a visit of the SC-07 base race, applied by the
    /// history through its command queue while the race is paused. The projections after Retracted equal those before
    /// Added, and after Reinstated those after Corrected — except the audit trail (<see cref="ObservationTests.Projection"/>).
    /// </summary>
    [Fact]
    [Trait("Test", "SC-08")]
    public void SC08_retracted_mark_leaves_the_projections_as_before_Added()
    {
        using var rig = RaceControlRig.For("SC-08");
        rig.RunUntilScenarioTime(700);
        AssertNoFaults(rig);
        var e = CarEntry(rig.History.Current, 2);
        var v = Assert.Single(e.Visits);
        var id = Guid.NewGuid();
        var created = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var four = new ObservationMarks { Kinds = ObservationKindSet.FourTyres };
        var jacked = new ObservationMarks { Kinds = ObservationKindSet.JackedUp };

        RaceHistoryState Apply(RaceCommand c)
        {
            Assert.True(rig.History.TryEnqueue(c));
            rig.ApplyCommands();
            return rig.History.Current;
        }

        var beforeAdded = rig.History.Current;
        var afterAdded = Apply(new AddObservation(id, e.EntryId, v.VisitNumber, four, "seen", created));
        var afterCorrected = Apply(new CorrectObservation(id, jacked, "only jacks"));
        var afterRetracted = Apply(new RetractObservation(id));
        var afterReinstated = Apply(new ReinstateObservation(id));

        Assert.NotEqual(ObservationTests.Projection(beforeAdded), ObservationTests.Projection(afterAdded));
        Assert.NotEqual(ObservationTests.Projection(afterAdded), ObservationTests.Projection(afterCorrected));
        Assert.Equal(ObservationTests.Projection(beforeAdded), ObservationTests.Projection(afterRetracted));
        Assert.Equal(ObservationTests.Projection(afterCorrected), ObservationTests.Projection(afterReinstated));
        Assert.Equal(4, afterReinstated.Observations[id].Revisions.Count);   // the audit trail keeps every step

        // The frame shows the mark as the history has it
        var f = rig.Compose();
        var view = Assert.Single(f.Observations);
        Assert.False(view.Retracted);
        Assert.True(view.Edited);
    }

    // ================================================================== SC-09: late join

    /// <summary>
    /// SC-09 (12 §4, 07 §12 «Позднее подключение», оракулы б, в): the first frame comes when the leader is on lap 40.
    /// Coverage PartialStart, a LateJoin gap from the race start, no lap before the join is created, pit and stint counts
    /// are lower bounds ("≥") in the frame — never a plain number and never 0.
    /// </summary>
    [Fact]
    [Trait("Test", "SC-09")]
    public void SC09_late_join_is_partial_start_with_lower_bound_counts()
    {
        var sw = Stopwatch.StartNew();
        using var rig = RaceControlRig.For("SC-09");
        int[]? firstLaps = null, firstDriving = null;
        double joinTime = double.NaN;
        rig.Observe(t =>
        {
            if (firstLaps != null) return;
            firstLaps = Ints(t.Raw, "CarIdxLapCompleted");
            firstDriving = Ints(t.Raw, "CarIdxLap");
            joinTime = t.SessionTime;
        });
        rig.RunUntil(t => t.SessionTime >= joinTime + 900);                // past the stops of laps 41 / 42
        var s = rig.ComputeStrategyNow()!;
        Took(sw, rig);
        AssertNoFaults(rig);
        var h = rig.History.Current;
        var f = rig.Compose();

        Assert.Equal(40, Enumerable.Range(1, 6).Max(c => firstDriving![c]));      // (д) the leader is on lap 40 (CarIdxLap) at the first frame
        var late = Assert.Single(h.Gaps, g => g.Reason == GapReason.LateJoin);
        Assert.True(late.To <= joinTime + TwoTicks);
        int withVisits = 0;
        for (int car = 1; car <= 6; car++)
        {
            var e = CarEntry(h, car);
            Assert.True((e.Coverage.Flags & CoverageFlags.PartialStart) != 0, $"car {car} coverage {e.Coverage.Flags}");
            Assert.All(e.Laps, l => Assert.True(l.LapNumber > firstLaps![car], $"car {car}: lap {l.LapNumber} before the join"));
            AssertLapsUnique(e);
            var row = Row(f, car);
            var pits = row.PitCount;
            if (e.Visits.Count > 0)
            {
                withVisits++;
                Assert.Equal((double)e.Visits.Count, pits.Value);
                Assert.True((pits.Flags & ValueFlags.AtLeast) != 0, $"car {car}: pit count not a lower bound");
            }
            else Assert.False(pits.IsKnown);                               // "≥ 0" says nothing: Unknown, never 0
            Assert.True((row.Quality.Coverage & CoverageFlags.PartialStart) != 0);
        }
        Assert.True(withVisits >= 3);                                      // (д) stops on laps 41 / 42 are seen
    }

    // ================================================================== SC-10: reconnect

    /// <summary>
    /// SC-10 (12 §4, 07 §12 «Переподключение», оракулы б, в, д): the phase 2 <c>reconnect</c> — the sim exits 40–50 s and
    /// freezes 80–100 s (the session clock keeps running). The history has a Reconnect and a SourceStale gap with those
    /// bounds, one timeline, no duplicate laps, and each entry's laps (seen + backfilled) equal the simulator's lap count.
    /// </summary>
    [Fact]
    [Trait("Test", "SC-10")]
    public void SC10_reconnect_gaps_with_bounds_no_duplicate_laps_and_counts_match_the_simulator()
    {
        var sw = Stopwatch.StartNew();
        using var rig = RaceControlRig.For("SC-10", configure: o => o.ScenarioClockSessionTime = true);
        int[]? lastLaps = null;
        rig.Observe(t => lastLaps = Ints(t.Raw, "CarIdxLapCompleted"));
        rig.RunUntilScenarioTime(600);
        long n = rig.Frames;
        rig.RunUntil(t => t.Frame > n);
        Took(sw, rig);
        AssertNoFaults(rig);
        var h = rig.History.Current;

        Assert.Single(rig.History.Timelines);
        var gaps = h.Gaps.Where(g => g.Reason != GapReason.LateJoin).ToList();
        Assert.Equal(2, gaps.Count);
        Assert.Equal(GapReason.Reconnect, gaps[0].Reason);
        Assert.InRange(gaps[0].From, 40 - TwoTicks, 40 + TwoTicks);
        Assert.InRange(gaps[0].To, 50 - TwoTicks, 50 + TwoTicks);
        Assert.Equal(GapReason.SourceStale, gaps[1].Reason);
        Assert.InRange(gaps[1].From, 80 - TwoTicks, 80 + TwoTicks);
        Assert.InRange(gaps[1].To, 100 - TwoTicks, 100 + TwoTicks);

        // lastLaps is the frame before the pause's last one: the history holds frames up to it
        var sim = rig.Simulator!;
        foreach (var car in sim.Cars)
        {
            var e = CarEntry(h, car.Idx);
            AssertLapsUnique(e);
            Assert.Equal(lastLaps![car.Idx], e.Laps.Count + e.Coverage.BackfilledLaps);
        }
        Assert.Equal(0L, h.Counters.UnknownSkipped);
    }

    // ================================================================== SC-11: CarIdx reuse

    /// <summary>
    /// SC-11 (12 §4, оракул д; DL-028): CarIdx 7 is left by its entry from the stall at 320 s (lap-3 stop, stall
    /// 308.1–338.1 s) and taken by another entry at 380 s. The old entry's visit was already closed as Garage (07 §4.1, the
    /// car left the world on pit road), its stint is closed; the new entry is a new EntryId that inherits nothing.
    /// </summary>
    [Fact]
    [Trait("Test", "SC-11")]
    public void SC11_carIdx_reuse_closes_the_old_entry_and_carries_nothing_to_the_new_one()
    {
        var sw = Stopwatch.StartNew();
        using var rig = RaceControlRig.For("SC-11");
        rig.RunUntilScenarioTime(700);
        Took(sw, rig);
        AssertNoFaults(rig);
        var h = rig.History.Current;

        var fresh = CarEntry(h, 7);
        Assert.Equal("70", fresh.Identity.CarNumber);                                    // (д) the new entry
        var old = h.Entries.Single(e => e.EntryId != fresh.EntryId && e.Identity.CarNumber == "7");
        Assert.Contains(h.EventLog, l => l.Kind == RaceEventKind.EntryIdentityChanged);

        // Old entry: its visit of lap 3 (entered before 320 s) closed as Garage, nothing open
        var ov = Assert.Single(old.Visits);
        Assert.Equal(3, ov.EntryLap);
        Assert.Equal(VisitKind.Garage, ov.Kind);
        Assert.NotEqual(VisitEnd.Open, ov.End);
        Assert.All(old.Stints, st => Assert.False(StintReducer.IsOpen(st), "the old entry's stint is still open"));
        Assert.All(old.Laps, l => Assert.True(l.CrossingTime < 320));

        // New entry: nothing carried over
        Assert.Empty(fresh.Visits);
        Assert.All(fresh.Laps, l => Assert.True(l.CrossingTime > 380));
        Assert.True(fresh.FirstSeenSessionTime >= 380 - TwoTicks);
        var spell = Assert.Single(fresh.DriverSpells);
        Assert.Equal(EnduranceScenarios.DriverUserId(70, 0), h.Drivers[spell.DriverId].Identity.UserId);
        Assert.DoesNotContain(old.DriverSpells, sp => sp.DriverId == spell.DriverId);
        Assert.True(fresh.Tires.Visits.IsEmpty);
    }

    // ================================================================== SC-16: channel overflow

    /// <summary>Every dropped ExtractorSeq is inside exactly one ChannelOverflow gap and every delivered one outside all.</summary>
    private static void AssertOverflowGapsCoverDrops(IReadOnlyList<TapWrite> writes, IEnumerable<GapPeriod> gaps)
    {
        var overflow = gaps.Where(g => g.Reason == GapReason.ChannelOverflow).ToList();
        var dropped = writes.Where(w => !w.Delivered).Select(w => w.ExtractorSeq).ToHashSet();
        var covered = new HashSet<uint>();
        foreach (var g in overflow)
        {
            Assert.True(g.FromExtractorSeq <= g.ToExtractorSeq);
            for (uint q = g.FromExtractorSeq; q <= g.ToExtractorSeq; q++) Assert.True(covered.Add(q), $"seq {q} in two gaps");
            ulong inGap = (ulong)writes.Count(w => !w.Delivered && w.ExtractorSeq >= g.FromExtractorSeq && w.ExtractorSeq <= g.ToExtractorSeq);
            Assert.Equal(inGap, g.Dropped);
        }
        Assert.Equal(dropped.OrderBy(x => x), covered.OrderBy(x => x));
    }

    /// <summary>
    /// SC-16 (12 §4, AC-M-02, оракул в): a 16-slot channel and a reader that drains only every 30th frame. Every loss is
    /// closed by TelemetryGapDetected{ChannelOverflow} whose ExtractorSeq bounds are exactly the dropped drafts (counted
    /// independently by the rig's tap), the history never sees a jump without a marker, and after completion nothing is
    /// pending.
    /// </summary>
    [Fact]
    [Trait("Test", "SC-16")]
    public void SC16_every_channel_loss_is_a_gap_with_the_exact_ExtractorSeq_bounds()
    {
        var sw = Stopwatch.StartNew();
        using var rig = RaceControlRig.For("SC-16", configure: o =>
        {
            o.ChannelCapacity = 16;
            o.ReaderEveryFrames = 60 * 240;                                       // the reader wakes every 4 min
            o.TapWrites = true;
        });
        rig.RunUntilScenarioTime(1800);
        rig.Complete();
        Took(sw, rig);
        AssertNoFaults(rig);

        var writes = rig.Tap.Writes;
        int dropped = writes.Count(w => !w.Delivered);
        output.WriteLine($"offered {writes.Count}, dropped {dropped}");
        Assert.True(dropped > 0, "the scenario did not overflow the channel");
        Assert.Equal(rig.Tap.OfferedSeq, rig.Channel.State.LastExtractorSeq);   // the tap counts as the channel stamps
        Assert.Equal((ulong)dropped, rig.Channel.DroppedTotal);

        var h = rig.History.Current;
        AssertOverflowGapsCoverDrops(writes, h.Gaps);
        var d = rig.History.Diagnostics;
        Assert.Equal(0L, d.ExtractorSeqJumps);
        Assert.Equal(0L, d.ExtractorSeqRegressions);
        Assert.False(rig.Channel.State.PendingGap.Dropped > 0, "a loss is still pending after completion");
    }

    // ================================================================== SC-18: lapping at the line

    /// <summary>
    /// SC-18 (12 §4, 07 §3.2, 07 §12 «Круговое отставание», оракулы б, в): the 90.909 s/lap leader laps the 100 s/lap car
    /// at t = 1000 s, 0.5 s before the line. The progress difference is t/1000 laps (both start on 0.995), so the frame's
    /// "+n кр." is 0 before 1000 s and 1 after — even while the lap counters already differ by one before 1000 s.
    /// </summary>
    [Fact]
    [Trait("Test", "SC-18")]
    public void SC18_laps_behind_follow_the_progress_difference_not_the_lap_counters()
    {
        var sw = Stopwatch.StartNew();
        using var rig = RaceControlRig.For("SC-18");
        int checkedBefore = 0, checkedAfter = 0, countersAheadButZero = 0;
        int prevA = -1, prevB = -1;
        rig.Observe(t =>
        {
            // Lap counters of the frame the live sample was built from (frame N − 1)
            int a = prevA, b = prevB;
            var laps = Ints(t.Raw, "CarIdxLapCompleted");
            prevA = laps[1];
            prevB = laps[2];
            if (t.Composed is not { } f || f.Live is not { } live) return;
            double st = live.SessionTime;
            if (st < 900 || st > 1010 || Math.Abs(st - 1000) < 0.2) return;
            int lapsBehind = Row(f, 2).GapToClassLeader.LapsBehind;
            int expected = st < 1000 ? 0 : 1;                                   // floor(t/1000)
            Assert.True(expected == lapsBehind, $"t = {st:0.000}: +{lapsBehind} laps, expected +{expected}");
            if (expected == 0) checkedBefore++; else checkedAfter++;
            if (expected == 0 && a - b == 1) countersAheadButZero++;
        });
        rig.RunUntilScenarioTime(1010);
        Took(sw, rig);
        AssertNoFaults(rig);
        Assert.True(checkedBefore > 100 && checkedAfter > 10, $"{checkedBefore} / {checkedAfter} frames checked");
        Assert.True(countersAheadButZero > 100, "no frame where the counters differ by one but the gap is under a lap");
    }

    // ================================================================== SC-19: iRacing replay frames

    /// <summary>
    /// SC-19 (12 §4 as refined by DL-049, 05 §5, §9.4, оракулы в, д): replay frames (60–70 s 600 frames behind, 90–95 s at
    /// the live edge, 120–125 s 1800 behind) on a Live source. Until LV-01 only a frame without replay is live (05 §9.4), so
    /// the live timeline gets a ReplayNotLive gap for each window, with the window's bounds ± 2 ticks — written by the
    /// service from the viewing window (TEL-04-f1, DL-048), although no window holds an event (first crossings at 140.3 s).
    /// Events of replay frames going to IracingReplay are checked by the variant below (140–170 s); an empty IracingReplay
    /// timeline is not created for windows without events (12 §4, DL-049).
    /// </summary>
    [Fact]
    [Trait("Test", "SC-19")]
    public void SC19_replay_frames_go_to_IracingReplay_and_the_live_timeline_gets_ReplayNotLive_gaps()
    {
        var sw = Stopwatch.StartNew();
        using var rig = RaceControlRig.For("SC-19");
        rig.RunUntilScenarioTime(140);
        Took(sw, rig);
        AssertNoFaults(rig);

        var timelines = rig.History.Timelines;
        var live = Assert.Single(timelines, t => t.Timeline.Space == HistorySpace.Live);
        Assert.DoesNotContain(timelines, t => t.Timeline.Space == HistorySpace.IracingReplay); // no events in the windows
        Assert.Equal(HistorySpace.Live, rig.History.Current.Timeline.Space);

        var replayGaps = live.Gaps.Where(g => g.Reason == GapReason.ReplayNotLive).ToList();
        Assert.Equal(3, replayGaps.Count);
        foreach (var (g, (from, to)) in replayGaps.Zip(new[] { (60.0, 70.0), (90.0, 95.0), (120.0, 125.0) }))
        {
            output.WriteLine($"ReplayNotLive {g.From:0.000}–{g.To:0.000}");
            Assert.InRange(g.From, from - TwoTicks, from + TwoTicks);
            Assert.InRange(g.To, to - TwoTicks, to + TwoTicks);
        }
        foreach (var e in live.Entries) AssertLapsUnique(e);
        // The live timeline's clock never went back into the replayed past (the last window replays 90–95 s). Until the first
        // crossings at 140.3 s its latest event is the third gap, whose header time is its start (as every gap's, 05 §9.3), so ≈ 120 s.
        Assert.InRange(live.LastSessionTime, 120 - TwoTicks, 125 + TwoTicks);
    }

    /// <summary>
    /// SC-19 variant (QA-04, 12 §4 SC-19, 05 §9.4, оракул в): SC-19's field with one replay window, 140–170 s at 600
    /// frames behind, which holds the field's first line crossings. Events of replay frames go to IracingReplay; the live
    /// timeline gets one ReplayNotLive gap that covers the whole viewing time and no lap crossed inside it; Live stays
    /// the primary space.
    /// </summary>
    [Fact]
    [Trait("Test", "SC-19")]
    public void SC19_variant_events_of_replay_frames_go_to_IracingReplay_and_the_live_gap_covers_the_viewing()
    {
        var sw = Stopwatch.StartNew();
        using var rig = RaceControlRig.For(() =>
        {
            var sim = EnduranceScenarios.Get("SC-19").Create();
            sim.Events.Clear();
            sim.Events.Add(new SimEvent { Kind = SimEventKind.ReplayPlaying, At = 140, Until = 170, Value = 600 });
            return sim;
        });
        int replayFrames = 0;
        rig.Observe(t => { if (t.Raw.ReadBool("IsReplayPlaying")) replayFrames++; });
        rig.RunUntilScenarioTime(300);
        Took(sw, rig);
        AssertNoFaults(rig);
        Assert.InRange(replayFrames, 30 * 60 - 2, 30 * 60 + 2);

        var timelines = rig.History.Timelines;
        var live = Assert.Single(timelines, t => t.Timeline.Space == HistorySpace.Live);
        var replay = Assert.Single(timelines, t => t.Timeline.Space == HistorySpace.IracingReplay);
        Assert.Equal(HistorySpace.Live, rig.History.Current.Timeline.Space);
        Assert.Equal(8, replay.Entries.Length);
        Assert.All(replay.Entries, e => Assert.NotEmpty(e.Laps));

        var g = Assert.Single(live.Gaps, x => x.Reason == GapReason.ReplayNotLive);
        output.WriteLine($"ReplayNotLive {g.From:0.000}–{g.To:0.000}");
        Assert.True(g.From <= 140 && g.To >= 170, $"gap {g.From}–{g.To} does not cover 140–170");
        foreach (var e in live.Entries)
        {
            AssertLapsUnique(e);
            Assert.DoesNotContain(e.Laps, l => l.CrossingTime >= 140 && l.CrossingTime <= 170);
        }
        Assert.True(live.LastSessionTime >= 170);
    }

    // ================================================================== SC-20: spectator

    /// <summary>SC-20 (12 §4, 05 §3.2, оракул в): a spectator's PlayerCarIdx is not a participant — OwnEntryId stays unset.</summary>
    [Fact]
    [Trait("Test", "SC-20")]
    public void SC20_spectator_gets_no_automatic_own_entry()
    {
        var sw = Stopwatch.StartNew();
        using var rig = RaceControlRig.For("SC-20");
        int framesWithEntries = 0;
        rig.Observe(t =>
        {
            if (t.History.Entries.Length == 0) return;
            framesWithEntries++;
            Assert.Null(t.History.OwnEntryId);
            if (t.Composed is { } f) Assert.Null(f.Summary.OwnEntryId);
        });
        rig.RunUntilScenarioTime(220);
        Took(sw, rig);
        AssertNoFaults(rig);
        Assert.True(framesWithEntries > 60 * 200);
        Assert.Equal(OwnEntrySource.Unknown, rig.History.Current.OwnEntrySource);
        Assert.Equal(16, rig.History.Current.Entries.Count(StrategyCompetitor));
        Assert.True(rig.Service.LiveSample!.CameraCarIdx >= 0);
    }

    private static bool StrategyCompetitor(EntryHistory e) => Core.RaceControl.Strategy.StrategyCalculator.IsCompetitor(e);

    // ================================================================== SC-21: camera

    /// <summary>
    /// SC-21 (12 §4, 05 §3.2, оракул в): the player drives car 3 while the camera switches to another car every 5 s.
    /// OwnEntryId is car 3's entry from the first frame on and never follows the camera; the focus of the window
    /// (<see cref="ChartSelection"/>, the only selection model the MVP has) stays on the own entry.
    /// </summary>
    [Fact]
    [Trait("Test", "SC-21")]
    public void SC21_camera_changes_never_move_the_own_entry_or_the_focus()
    {
        var sw = Stopwatch.StartNew();
        using var rig = RaceControlRig.For("SC-21");
        var cameras = new HashSet<int>();
        var selection = new ChartSelection();
        int? own = null;
        rig.Observe(t =>
        {
            if (t.Live is { } l) cameras.Add(l.CameraCarIdx);
            if (t.History.OwnEntryId is not { } o) return;
            own ??= o;
            Assert.Equal(own, o);
            if (t.Composed is { } f)
            {
                selection.SetOwnEntry(f.Summary.OwnEntryId);
                Assert.Equal(own, selection.SelectedEntryId);
            }
        });
        rig.RunUntilScenarioTime(62);
        Took(sw, rig);
        AssertNoFaults(rig);
        var h = rig.History.Current;
        Assert.Equal(CarEntry(h, 3).EntryId, own);
        Assert.Equal(OwnEntrySource.Auto, h.OwnEntrySource);
        // (д) the camera showed car 3 and then 1, 2, 4, 5, 6, 7, 8 (QA-03 Sc21_CameraFollowsOtherCars_PlayerCarStays)
        Assert.Superset(new HashSet<int> { 1, 2, 3, 4, 5, 6, 7, 8 }, cameras);
    }

    // ================================================================== SC-22: source change and loop

    /// <summary>A recording of the SC-22 race (<paramref name="seconds"/> at 60 Hz), written by the test, SessionTime k/60.</summary>
    private static string WriteSc22Recording(string path, double seconds)
    {
        var sim = EnduranceScenarios.Get("SC-22").Create();
        using var w = new RecordingFileWriter(path);
        TelemetryFrame? own = null;
        int yamlVersion = int.MinValue;
        int count = (int)Math.Round(seconds * RaceSimulator.Hz);
        for (int k = 0; k < count; k++)
        {
            sim.Step();
            var f = sim.Frame;
            if (own == null || !ReferenceEquals(own.Layout, f.Layout))
            {
                own = new TelemetryFrame(f.Layout);
                w.WriteLayout(f.Layout);
            }
            if (sim.SessionInfoVersion != yamlVersion)
            {
                yamlVersion = sim.SessionInfoVersion;
                Assert.True(w.WriteYaml(yamlVersion, sim.Yaml));
            }
            System.Buffer.BlockCopy(f.Buffer, 0, own.Buffer, 0, own.Buffer.Length);
            w.WriteFrame(k + 1, f.ReadDouble("SessionTime"), own.Buffer);
        }
        return w.Finish();
    }

    /// <summary>
    /// SC-22 (12 §4, 05 §3.3, оракул в): Live → Playback (looping) → Simulation. Each source has its own timeline in its
    /// own space and generation; no timeline holds another's events; the playback loop starts a new PlaybackEpoch and the
    /// repeated pass adds no duplicate lap.
    /// </summary>
    [Fact]
    [Trait("Test", "SC-22")]
    public void SC22_sources_keep_their_timelines_apart_and_a_loop_adds_no_duplicates()
    {
        var sw = Stopwatch.StartNew();
        using var tmp = new TempDir();
        string recording = WriteSc22Recording(tmp.File("sc22.ahtel"), 160);   // 160 s: every car completes lap 1
        using var rig = RaceControlRig.For("SC-22", configure: o =>
        {
            o.Sources["playback"] = cfg => new TelemetryPlaybackSource(cfg.PlaybackFile) { Unpaced = true };
            o.Sources["scenario:SC-22"] = _ => new RigSimSource(EnduranceScenarios.Get("SC-22").Create(), DataSourceKind.Simulation);
        });
        rig.RunUntilScenarioTime(30);
        rig.Configure(new TelemetryConfig { Source = SourceChoice.Playback, PlaybackFile = recording, PlaybackLoop = true, EmitRaceEvents = true });
        int epochs = 0, lastEpoch = -1;
        rig.RunUntil(t =>
        {
            if (t.Live is not { Space: HistorySpace.FilePlayback } l) return false;
            if (l.PlaybackEpoch != lastEpoch) { epochs++; lastEpoch = l.PlaybackEpoch; }
            return epochs >= 2 && l.SessionTime > 150;                         // second pass past the lap-1 crossings
        });
        rig.Configure(new TelemetryConfig { Source = SourceChoice.Scenario, ScenarioId = "SC-22", EmitRaceEvents = true });
        rig.RunUntil(t => t.Live is { Space: HistorySpace.Simulation } l && l.SessionTime > 30);
        Took(sw, rig);
        AssertNoFaults(rig);

        var timelines = rig.History.Timelines;
        foreach (var t in timelines)
            output.WriteLine($"{t.Timeline.Space} gen {t.Timeline.SourceGeneration} status {t.Timeline.Status} last {t.LastSessionTime:0.00} dup {t.Counters.DuplicatesSkipped}");
        var live = Assert.Single(timelines, t => t.Timeline.Space == HistorySpace.Live);
        var playback = Assert.Single(timelines, t => t.Timeline.Space == HistorySpace.FilePlayback);
        var simulation = Assert.Single(timelines, t => t.Timeline.Space == HistorySpace.Simulation);
        Assert.Equal(new long[] { 1, 2, 3 }, new[] { live, playback, simulation }.Select(t => t.Timeline.SourceGeneration));
        Assert.True(live.LastSessionTime <= 30 + TwoTicks);                    // nothing of the later sources in the live line
        Assert.True(simulation.LastSessionTime <= 31);
        Assert.True(playback.LastSessionTime >= 150);
        Assert.Equal(HistorySpace.Simulation, rig.History.Current.Timeline.Space);

        // The loop: one timeline, every lap once (the second pass is suppressed as a repetition)
        Assert.True(playback.Entries.Sum(e => e.Laps.Count) >= 6, "the recording should contain lap-1 crossings");
        foreach (var e in playback.Entries)
        {
            AssertLapsUnique(e);
            Assert.True(e.Laps.Count <= 1, $"entry {e.EntryId} has {e.Laps.Count} laps in a 160 s recording");
        }
        Assert.True(playback.Counters.DuplicatesSkipped > 0 || playback.Gaps.Any(), "the second pass left no trace");
    }

    // ================================================================== SC-23: losses at boundaries

    /// <summary>
    /// SC-23 (12 §4, 05 §7.5, AC-M-21, оракул в): 40 cars cross the line together on every lap (60 s each) and stop on
    /// lap 2 in the same tick; the 3-lap race ends. With a 16-slot channel every burst overflows it inside one frame (the
    /// reader drains every frame). Before the finish the reader stops, so the channel is full when it completes, with the
    /// finish frame's losses still pending. Every loss is a ChannelOverflow gap with the exact ExtractorSeq bounds
    /// (counted independently by the tap), the history never sees an ExtractorSeq jump without a marker, and the final
    /// gap is applied at completion — or the line is Incomplete (05 §7.5).
    /// </summary>
    [Fact]
    [Trait("Test", "SC-23")]
    public void SC23_losses_inside_a_frame_and_with_a_full_channel_at_completion_are_all_marked()
    {
        var sw = Stopwatch.StartNew();
        using var rig = RaceControlRig.For("SC-23", configure: o =>
        {
            o.ChannelCapacity = 16;
            o.TapWrites = true;
        });
        rig.RunUntilScenarioTime(180);                                     // 3 laps of 60 s plus the stop: the finish is later
        rig.ReaderPaused = true;
        rig.RunUntil(t => t.Sim!.SessionState >= 5);                       // checkered (irsdk_StateCheckered = 5)
        long n = rig.Frames;
        rig.RunUntil(t => t.Frame > n + 60);
        var st = rig.Channel.State;
        output.WriteLine($"before completion: count {st.Count}, pending {st.PendingGap}");
        Assert.Equal(16, st.Count);                                        // full at Complete
        Assert.True(st.PendingGap.Dropped > 0, "no loss pending at completion");
        rig.Complete();
        Took(sw, rig);
        AssertNoFaults(rig);

        var h = rig.History.Current;
        var writes = rig.Tap.Writes;
        var lostKinds = writes.Where(w => !w.Delivered).GroupBy(w => w.Kind).Select(g => $"{g.Key}×{g.Count()}");
        output.WriteLine($"offered {writes.Count}, dropped {writes.Count(w => !w.Delivered)} ({string.Join(", ", lostKinds)}), timeline {h.Timeline.Status}");
        output.WriteLine($"RaceSessionEnded applied: {h.EventLog.Any(l => l.Kind == RaceEventKind.RaceSessionEnded)}");
        Assert.True(writes.Count(w => !w.Delivered) > 0);
        if (h.Timeline.Status != TimelineStatus.Incomplete)
            AssertOverflowGapsCoverDrops(writes, h.Gaps);   // 05 §7.5: the final gap applied, or the line marked Incomplete

        // A burst of one frame: drafts of the lap-1 crossing frame (40 cars) were dropped inside that frame
        var lap1 = writes.Where(w => w.Kind == RaceEventKind.LapCompleted).GroupBy(w => w.SessionTime).First(g => g.Count() >= 40);
        Assert.Contains(lap1, w => !w.Delivered);
        Assert.Contains(lap1, w => w.Delivered);
        Assert.Equal(0L, rig.History.Diagnostics.ExtractorSeqJumps);
        Assert.Equal(0L, rig.History.Diagnostics.ExtractorSeqRegressions);
    }

    /// <summary>
    /// SC-23 (12 §4, 05 §7.5 «конец гонки после переполнения», оракул в): with a 64-slot channel only the 80-draft burst of
    /// the pit exit overflows; the finish frame (flag, 40 laps, results, race end) fits. The pending gap is applied
    /// before RaceSessionEnded, and every entry's coverage shows the gap.
    /// </summary>
    [Fact]
    [Trait("Test", "SC-23")]
    public void SC23_race_end_after_an_overflow_comes_after_its_gap()
    {
        var sw = Stopwatch.StartNew();
        using var rig = RaceControlRig.For("SC-23", configure: o =>
        {
            o.ChannelCapacity = 64;
            o.TapWrites = true;
        });
        rig.RunUntil(t => t.History.Session is { EndedSessionTime: > 0 });
        Took(sw, rig);
        AssertNoFaults(rig);

        var h = rig.History.Current;
        var writes = rig.Tap.Writes;
        output.WriteLine($"offered {writes.Count}, dropped {writes.Count(w => !w.Delivered)}");
        Assert.True(writes.Count(w => !w.Delivered) > 0, "no overflow before the race end");
        Assert.Contains(writes, w => w.Kind == RaceEventKind.RaceSessionEnded && w.Delivered);
        var endSeq = h.EventLog.Single(l => l.Kind == RaceEventKind.RaceSessionEnded).Seq;
        var overflow = h.Gaps.Where(g => g.Reason == GapReason.ChannelOverflow).ToList();
        Assert.NotEmpty(overflow);
        Assert.All(overflow, g => Assert.True(g.Seq < endSeq, $"gap Seq {g.Seq} after RaceSessionEnded {endSeq}"));
        AssertOverflowGapsCoverDrops(writes, h.Gaps);
        Assert.Equal(40, h.Entries.Length);
        Assert.All(h.Entries, e => Assert.True(e.Coverage.Flags.HasFlag(CoverageFlags.Gap), $"entry {e.EntryId}: {e.Coverage}"));
        Assert.Equal(0L, rig.History.Diagnostics.ExtractorSeqJumps);
    }

    /// <summary>
    /// SC-23 (12 §4, 05 §7.5 «конец гонки после переполнения», TEL-04-f1 / DL-051, results/qa04-findings.md §9.6, оракулы в,
    /// д): a 16-slot channel whose reader stops before the finish, so the finish frame finds the ring full and its race end
    /// is refused. The service holds it; while the reader is stopped nothing is offered again (one refused offer of the
    /// end in the tap). The reader then reads again without Complete: within one frame after room appears the history has
    /// the end with the finish frame's session time (the simulator's own frame where SessionState turns CoolDown) and reason
    /// Checkered, after a ChannelOverflow gap that covers the refused offer (smaller Seq); every entry whose lap 3 of the
    /// 3-lap race was lost is PartialEnd; no ExtractorSeq jump.
    /// </summary>
    [Fact]
    [Trait("Test", "SC-23")]
    public void SC23_a_race_end_refused_by_a_full_channel_is_held_and_comes_after_its_gap_once_the_reader_reads_again()
    {
        const int CoolDown = 6;                                            // irsdk_StateCoolDown
        var sw = Stopwatch.StartNew();
        using var rig = RaceControlRig.For("SC-23", configure: o =>
        {
            o.ChannelCapacity = 16;
            o.TapWrites = true;
        });
        double finishTime = double.NaN;
        int previousState = -1;
        rig.Observe(t =>
        {
            int state = t.Raw.ReadInt("SessionState");
            if (double.IsNaN(finishTime) && state >= CoolDown && previousState is > 0 and < CoolDown) finishTime = t.SessionTime;
            previousState = state;
        });
        rig.RunUntilScenarioTime(180);
        rig.ReaderPaused = true;
        rig.RunUntil(_ => !double.IsNaN(finishTime));                     // paused before the finish frame is transferred
        long n = rig.Frames;
        rig.RunUntil(t => t.Frame > n + 60);                               // a second of frames with the end held

        var st = rig.Channel.State;
        var held = rig.Tap.Writes;
        output.WriteLine($"finish {finishTime:0.000} s; before reading again: count {st.Count}, pending {st.PendingGap}");
        Assert.Equal(16, st.Count);
        var refused = Assert.Single(held, w => w.Kind == RaceEventKind.RaceSessionEnded);
        Assert.False(refused.Delivered);
        Assert.Equal(finishTime, refused.SessionTime);
        Assert.False(rig.History.Current.Session is { EndedSessionTime: > 0 });

        rig.ReaderPaused = false;
        long m = rig.Frames;
        rig.RunUntil(t => t.Frame >= m + 2);                               // frame m+1 makes room and offers the end, m+2 reads it
        Took(sw, rig);
        AssertNoFaults(rig);

        var h = rig.History.Current;
        var writes = rig.Tap.Writes;
        var ends = writes.Where(w => w.Kind == RaceEventKind.RaceSessionEnded).ToList();
        Assert.Equal(2, ends.Count);                                       // the refused offer and the one that went through
        Assert.True(ends[1].Delivered);
        Assert.Equal(finishTime, ends[1].SessionTime);

        Assert.NotNull(h.Session);
        Assert.Equal(finishTime, h.Session!.EndedSessionTime);
        Assert.Equal(SessionEndReason.Checkered, h.Session.EndReason);
        var endSeq = h.EventLog.Single(l => l.Kind == RaceEventKind.RaceSessionEnded).Seq;
        var covering = Assert.Single(h.Gaps, g => g.Reason == GapReason.ChannelOverflow
            && g.FromExtractorSeq <= refused.ExtractorSeq && refused.ExtractorSeq <= g.ToExtractorSeq);
        Assert.True(covering.Seq < endSeq, $"gap Seq {covering.Seq} after RaceSessionEnded {endSeq}");
        AssertOverflowGapsCoverDrops(writes, h.Gaps);

        // (д) a 3-lap race: an entry without lap 3 lost its last lap in the gap, so its end was not seen
        var lostLast = h.Entries.Where(e => e.Laps.Count == 0 || e.Laps[^1].LapNumber < 3).ToList();
        output.WriteLine($"entries without lap 3: {lostLast.Count} of {h.Entries.Length}");
        Assert.NotEmpty(lostLast);
        Assert.All(lostLast, e => Assert.True(e.Coverage.Flags.HasFlag(CoverageFlags.PartialEnd), $"entry {e.EntryId}: {e.Coverage}"));
        Assert.Equal(0L, rig.History.Diagnostics.ExtractorSeqJumps);
        Assert.Equal(0L, rig.History.Diagnostics.ExtractorSeqRegressions);
    }

    /// <summary>
    /// SC-23 (05 §7.5): a source switch while losses are pending closes them in the old generation, before any event of
    /// the new one; the new timeline never gets the old generation's gap.
    /// </summary>
    [Fact]
    [Trait("Test", "SC-23")]
    public void SC23_a_generation_change_with_a_pending_loss_closes_it_in_the_old_generation()
    {
        using var rig = RaceControlRig.For("SC-23", configure: o =>
        {
            o.ChannelCapacity = 16;
            o.TapWrites = true;
            o.Sources["scenario:SC-23"] = _ => new RigSimSource(EnduranceScenarios.Get("SC-23").Create(), DataSourceKind.Simulation);
        });
        rig.RunUntilScenarioTime(30);
        rig.ReaderPaused = true;
        long n = rig.Frames;
        rig.RunUntil(t => t.Frame > n + 40 * 60);                           // over the lap-1 burst at 60 s with no reader
        Assert.True(rig.Channel.State.PendingGap.Dropped > 0, "no loss pending before the switch");
        rig.Configure(new TelemetryConfig { Source = SourceChoice.Scenario, ScenarioId = "SC-23", EmitRaceEvents = true });
        rig.ReaderPaused = false;
        rig.RunUntil(t => t.Live is { Space: HistorySpace.Simulation } l && l.SessionTime > 10);
        AssertNoFaults(rig);

        var timelines = rig.History.Timelines;
        var live = Assert.Single(timelines, t => t.Timeline.Space == HistorySpace.Live);
        var sim = Assert.Single(timelines, t => t.Timeline.Space == HistorySpace.Simulation);
        var g1 = live.Gaps.Where(g => g.Reason == GapReason.ChannelOverflow).ToList();
        Assert.NotEmpty(g1);
        Assert.All(g1, g => Assert.Equal(1L, g.SourceGeneration));
        Assert.DoesNotContain(sim.Gaps, g => g.Reason == GapReason.ChannelOverflow && g.SourceGeneration == 1);
        AssertOverflowGapsCoverDrops(rig.Tap.Writes.Where(w => w.Generation != 2).ToList(), live.Gaps);
        Assert.Equal(0L, rig.History.Diagnostics.ExtractorSeqJumps);
    }
}
