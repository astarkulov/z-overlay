using System.Diagnostics;
using System.Globalization;
using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.RaceControl.Strategy;
using ApexHUD.Core.Telemetry.Simulation;
using ApexHUD.Tests.RaceControl.Scenarios;
using Xunit.Abstractions;

namespace ApexHUD.Tests.RaceControl.Strategy;

/// <summary>
/// MATH-02-f3 (decision of the user DL-067, 07 §4.3) through the whole pipeline: simulator → telemetry → history →
/// strategy (<see cref="RaceControlRig"/>). Two synthetic team races built here from the public simulator fields (the
/// simulator code is only used): one where every stop is a driver change, one with stops of both types.
/// <para>Oracles (12 §3): (б) analytics of the constant-pace scenario, as SC-01 (results/qa04-findings.md §4.1): one
/// class at 100 s/lap, a flat profile, the pit lane across the line at 1/1.6 of the speed — 12.0 s of normal pass,
/// 19.2 s + S on pit road, so OH = 7.2 s and X = 0 for every visit, and E[L_stop] = 7.2 + E[S | type] with the range
/// E[S] ± σ̂; (д) the scenario parameters (stop laps, stop lengths, which stops carry a swap); (в) the relation between
/// the race with the swaps and the identical race without them. Medians and σ̂ = 1.4826·MAD are hand arithmetic checked
/// by an independent script, never read back from the code under test. The tolerance 0.05 s covers the 60 Hz tick of
/// the measured S (qa04-findings §4.5). All identities are synthetic ("Sim Driver"/"Sim Team").</para>
/// </summary>
[Trait("Category", "Scenario")]
public class FutureStopTypeScenarioTests(ITestOutputHelper output)
{
    private const double Tol = 0.05;

    /// <summary>Stop lap → (S, with a driver change) per car index.</summary>
    private static RaceSimulator Race(int seed, int laps, Dictionary<int, (int Lap, float S, bool Swap)[]> stops)
    {
        var cls = new SimClass { Id = 11, ShortName = "LMP", ColorHex = "0x33ceff", EstLap = EnduranceScenarios.AnalyticLapSeconds, Shape = 0f };
        var sim = new RaceSimulator
        {
            Seed = seed,
            TrackName = "Simulated Analytic Circuit",
            LapTimeNoise = 0,
            PreRaceSeconds = 0,
            TankLiters = 120f,
            PlayerStartFuel = 110f,
            RefuelTo = 110f,
            PlayerBurnPerLap = 1.0f,
            TeamRacing = true,
        };
        foreach (var (idx, list) in stops.OrderBy(p => p.Key))
        {
            var car = new SimCar
            {
                Idx = idx,
                Name = EnduranceScenarios.DriverName(idx, 0),
                UserId = EnduranceScenarios.DriverUserId(idx, 0),
                Number = idx.ToString(CultureInfo.InvariantCulture),
                CarScreenName = "Sim Prototype",
                Class = cls,
                Pace = 1f,
                IRating = 2000 + idx,
                Team = new SimTeam { TeamId = EnduranceScenarios.TeamId(idx), Name = EnduranceScenarios.TeamName(idx) },
            };
            int driver = 0;
            foreach (var (lap, s, swap) in list)
            {
                car.PitOnLaps.Add(lap);
                car.PitStopSecondsOnLap[lap] = s;
                if (!swap) continue;
                driver = (driver + 1) % 3;
                sim.DriverSwaps.Add(new SimDriverSwap
                {
                    CarIdx = idx, OnLap = lap, NewName = EnduranceScenarios.DriverName(idx, driver), NewUserId = EnduranceScenarios.DriverUserId(idx, driver),
                });
            }
            sim.Cars.Add(car);
        }
        sim.PlayerIdx = 1;
        sim.Sessions.Add(new SimSession { Type = "Race", Laps = laps });
        return sim;
    }

    /// <summary>Runs to the first frame where car 1 has completed <paramref name="lap"/> laps, one frame more, then a strategy pass.</summary>
    private (RaceControlRig Rig, StrategySnapshot Strategy) RunTo(Func<RaceSimulator> scenario, int lap)
    {
        var sw = Stopwatch.StartNew();
        var rig = RaceControlRig.For(scenario);
        rig.RunUntil(t => t.Sim!.Cars.First(c => c.Idx == 1).LapCompleted >= lap);
        long n = rig.Frames;
        rig.RunUntil(t => t.Frame > n);
        var s = rig.ComputeStrategyNow();
        Assert.NotNull(s);
        Assert.Empty(rig.Faults);
        Assert.Equal(0, rig.History.Diagnostics.Faults);
        Assert.Equal(0, rig.Strategy.ComputationsFailed);
        output.WriteLine($"wall {sw.Elapsed.TotalSeconds:0.0} s, {rig.Frames} frames, scenario time {rig.Simulator?.Time:0.0} s");
        return (rig, s!);
    }

    private static EntryHistory Entry(RaceHistoryState h, int carIdx) => h.Entries[h.EntryIdByCarIdx[carIdx]];

    private void Print(RaceHistoryState h, StrategySnapshot s, IEnumerable<int> cars)
    {
        foreach (int car in cars)
        {
            var e = Entry(h, car);
            var es = s.EntryAt(e.EntryId)!;
            string visits = string.Join(", ", e.Visits.Select(v =>
                $"{v.EntryLap}:{v.StationarySeconds:0.000}{(PitAnomaly.HasDriverChange(v) ? " swap" : "")}"));
            output.WriteLine($"car {car}: visits [{visits}], E[L] {Cell(es.ExpectedStopLoss)}, typical S {(es.TypicalStationary.IsKnown ? es.TypicalStationary.Value.ToString("0.000", CultureInfo.InvariantCulture) : "?")}, " +
                $"stops {Cell(es.StopsRemaining)}, capacity {Cell(es.StintCapacity)}, net {Cell(es.NetPosition)}");
        }
    }

    private static string Cell(RangeCell c) => c.IsKnown
        ? string.Create(CultureInfo.InvariantCulture, $"{c.Lo:0.000}/{c.Mid:0.000}/{c.Hi:0.000} {c.Strength}")
        : "?";

    private static void AssertLoss(RangeCell cell, double lo, double mid, double hi, string what)
    {
        Assert.True(cell.IsKnown, $"{what}: E[L_stop] unknown");
        Assert.InRange(cell.Lo, lo - Tol, lo + Tol);
        Assert.InRange(cell.Mid, mid - Tol, mid + Tol);
        Assert.InRange(cell.Hi, hi - Tol, hi + Tol);
    }

    // ================================================================== every stop a driver change

    /// <summary>
    /// Team race of 40 laps, 4 cars at 100 s/lap, every stop a driver change (swap): car 1 laps 8 and 16 (40 s each),
    /// car 2 laps 8 (36 s) and 16 (44 s), car 3 lap 10 (50 s), car 4 lap 30 (40 s, after the observation).
    /// <paramref name="swaps"/> = false: the same stops, no swap (the twin).
    /// </summary>
    private static RaceSimulator AllSwaps(bool swaps) => Race(seed: 6301, laps: 40, new()
    {
        [1] = new[] { (8, 40f, swaps), (16, 40f, swaps) },
        [2] = new[] { (8, 36f, swaps), (16, 44f, swaps) },
        [3] = new[] { (10, 50f, swaps) },
        [4] = new[] { (30, 40f, swaps) },
    });

    /// <summary>
    /// At car 1's lap 21 every stop so far is a driver change: class stops with a change 40, 40, 36, 44, 50 → S̃ 40,
    /// |dev| 0, 0, 4, 4, 10 → MAD 4, σ̂ 5.9304. All ≥ 30 s: none is an anomaly (07 §12).
    /// <list type="bullet">
    /// <item>car 1: type «with», own [40, 40] → 40 ± 0: E[L] 47.2 [47.2..47.2];</item>
    /// <item>car 2: own [36, 44] → 40, MAD 4, σ̂ 5.9304: E[L] 47.2 [41.2696..53.1304];</item>
    /// <item>car 3: own [50] (&lt; 2) → class 40 ± 5.9304: E[L] 47.2 [41.2696..53.1304], typical S shown 50;</item>
    /// <item>car 4: no stop; class 5 with : 0 without → «with» → class: E[L] 47.2 [41.2696..53.1304], typical S unknown.</item>
    /// </list>
    /// Before DL-067 E[S] only took stops without a change: E[L] and the net position were "?" for the whole class
    /// (QA-11-f3, SC-25: 0 of 6). Now the net position is known for every car.
    /// </summary>
    [Fact]
    [Trait("Test", "MATH-02-f3")]
    public void Team_race_where_every_stop_is_a_driver_change_has_the_expected_stop_and_the_net_position()
    {
        var (rig, s) = RunTo(() => AllSwaps(swaps: true), lap: 21);
        using (rig)
        {
            var h = rig.History.Current;
            Print(h, s, new[] { 1, 2, 3, 4 });
            // (д) the visits of the scenario, every one with a driver change, none open
            Assert.Equal(new[] { 8, 16 }, Entry(h, 1).Visits.Select(v => v.EntryLap));
            Assert.Equal(new[] { 8, 16 }, Entry(h, 2).Visits.Select(v => v.EntryLap));
            Assert.Equal(new[] { 10 }, Entry(h, 3).Visits.Select(v => v.EntryLap));
            Assert.Empty(Entry(h, 4).Visits);
            foreach (int car in new[] { 1, 2, 3 })
                Assert.All(Entry(h, car).Visits, v =>
                {
                    Assert.True(PitAnomaly.HasDriverChange(v), $"car {car}: visit {v.VisitNumber} without a driver change");
                    Assert.Equal(VisitEnd.Completed, v.End);
                });

            EntryStrategy E(int car) => s.EntryAt(Entry(h, car).EntryId)!;
            AssertLoss(E(1).ExpectedStopLoss, 47.2, 47.2, 47.2, "car 1");
            AssertLoss(E(2).ExpectedStopLoss, 41.2696, 47.2, 53.1304, "car 2");
            AssertLoss(E(3).ExpectedStopLoss, 41.2696, 47.2, 53.1304, "car 3");
            AssertLoss(E(4).ExpectedStopLoss, 41.2696, 47.2, 53.1304, "car 4");
            Assert.InRange(E(1).TypicalStationary.Value, 40 - Tol, 40 + Tol);
            Assert.InRange(E(2).TypicalStationary.Value, 40 - Tol, 40 + Tol);
            Assert.InRange(E(3).TypicalStationary.Value, 50 - Tol, 50 + Tol);
            Assert.False(E(4).TypicalStationary.IsKnown);

            // The net position is known for every car, a valid range in the class of 4
            for (int car = 1; car <= 4; car++)
            {
                var p = E(car).NetPosition;
                Assert.True(p.IsKnown, $"car {car}: net position unknown");
                Assert.True(1 <= p.Lo && p.Lo <= p.Mid && p.Mid <= p.Hi && p.Hi <= 4, $"car {car}: P{p.Lo}…P{p.Mid}…P{p.Hi}");
            }
        }
    }

    /// <summary>
    /// Relation (в): the same race, the same stops, once with a driver change at every stop and once without any. The
    /// stops are all within 17.8 s (3·σ̂ = 3·5.9304) of the class median 40, so without a change no stop is an anomaly
    /// either, and every entry's type is its own type in each race. Then a driver change by itself must change no
    /// strategy value: the fuel stints, the stint capacity, the stops, the window, E[L], the net position and the net
    /// gap are the same — the change neither drops a stop or a stint from the samples nor proves a full refuel, a tyre
    /// change or the end of a full fuel stint (DL-067).
    /// </summary>
    [Fact]
    [Trait("Test", "MATH-02-f3")]
    public void A_driver_change_at_every_stop_changes_no_strategy_value_against_the_same_race_without_them()
    {
        var (rigWith, sWith) = RunTo(() => AllSwaps(swaps: true), lap: 21);
        var (rigWithout, sWithout) = RunTo(() => AllSwaps(swaps: false), lap: 21);
        using (rigWith)
        using (rigWithout)
        {
            var hw = rigWith.History.Current;
            var ho = rigWithout.History.Current;
            Print(hw, sWith, new[] { 1, 2, 3, 4 });
            Print(ho, sWithout, new[] { 1, 2, 3, 4 });
            Assert.All(Entry(ho, 1).Visits.Concat(Entry(ho, 2).Visits).Concat(Entry(ho, 3).Visits), v => Assert.False(PitAnomaly.HasDriverChange(v)));
            for (int car = 1; car <= 4; car++)
            {
                // The fuel stints of the history are those between the stops in both races (05 §4.2): the swap neither
                // opens nor closes one.
                Assert.Equal(Entry(ho, car).Stints.Select(x => (x.StartVisit, x.EndVisit, x.Laps)), Entry(hw, car).Stints.Select(x => (x.StartVisit, x.EndVisit, x.Laps)));
                var a = sWith.EntryAt(Entry(hw, car).EntryId)!;
                var b = sWithout.EntryAt(Entry(ho, car).EntryId)!;
                Assert.True(a.NetPosition.IsKnown, $"car {car}: net position unknown with the swaps");
                Assert.Equal(b.StopsRemaining, a.StopsRemaining);
                Assert.Equal(b.PitWindowLaps, a.PitWindowLaps);
                Assert.Equal(b.StintCapacity, a.StintCapacity);
                Assert.Equal(b.ExpectedStopLoss, a.ExpectedStopLoss);
                Assert.Equal(b.NetPosition, a.NetPosition);
                Assert.Equal(b.NetGap, a.NetGap);
                Assert.Equal(b.TypicalStationary, a.TypicalStationary);
            }
        }
    }

    // ================================================================== stops of both types

    /// <summary>
    /// Team race of 40 laps, 5 cars at 100 s/lap, stops (lap: S, «с» = with a driver change): car 1 8: 20, 16: 22,
    /// 24: 45с; car 2 8: 40с, 16: 24; car 3 8: 20, 16: 20; car 4 8: 50с, 16: 46с; car 5 35: 20 (after the observation).
    /// </summary>
    private static RaceSimulator Mixed() => Race(seed: 6302, laps: 40, new()
    {
        [1] = new[] { (8, 20f, false), (16, 22f, false), (24, 45f, true) },
        [2] = new[] { (8, 40f, true), (16, 24f, false) },
        [3] = new[] { (8, 20f, false), (16, 20f, false) },
        [4] = new[] { (8, 50f, true), (16, 46f, true) },
        [5] = new[] { (35, 20f, false) },
    });

    /// <summary>
    /// At car 1's lap 27. Class stops with a change 45, 40, 50, 46 → S̃ 45.5, |dev| 0.5, 0.5, 4.5, 5.5 → MAD 2.5,
    /// σ̂ 3.7065; without 20, 22, 24, 20, 20 → S̃ 20, MAD 0, σ̂ 0. No anomaly (07 §4.4): stops with a change ≥ 30 s, the
    /// others within 5 s of 20.
    /// <list type="bullet">
    /// <item>car 1: last stop 45с → «with», own [45] → class 45.5 ± 3.7065: E[L] 52.7 [48.9935..56.4065], typical S 45;</item>
    /// <item>car 2: last stop 24 → «without», own [24] → class 20: E[L] 27.2, typical S 24;</item>
    /// <item>car 3: «without», own [20, 20]: E[L] 27.2, typical S 20;</item>
    /// <item>car 4: «with», own [50, 46] → 48 ± 2.9652: E[L] 55.2 [52.2348..58.1652], typical S 48;</item>
    /// <item>car 5: no stop; class 4 with : 5 without → «without» → class 20: E[L] 27.2, typical S unknown.</item>
    /// </list>
    /// The types never mix: one sample of all 9 stops would give S̃ 24, σ̂ 5.9304 and E[L] 31.2 for cars 1, 2, 5.
    /// </summary>
    [Fact]
    [Trait("Test", "MATH-02-f3")]
    public void Mixed_team_race_keeps_the_stops_with_and_without_a_driver_change_apart()
    {
        var (rig, s) = RunTo(Mixed, lap: 27);
        using (rig)
        {
            var h = rig.History.Current;
            Print(h, s, new[] { 1, 2, 3, 4, 5 });
            // (д) the visits and their types as in the scenario
            static bool[] Swaps(EntryHistory e) => e.Visits.Select(PitAnomaly.HasDriverChange).ToArray();
            Assert.Equal(new[] { false, false, true }, Swaps(Entry(h, 1)));
            Assert.Equal(new[] { true, false }, Swaps(Entry(h, 2)));
            Assert.Equal(new[] { false, false }, Swaps(Entry(h, 3)));
            Assert.Equal(new[] { true, true }, Swaps(Entry(h, 4)));
            Assert.Empty(Entry(h, 5).Visits);

            EntryStrategy E(int car) => s.EntryAt(Entry(h, car).EntryId)!;
            AssertLoss(E(1).ExpectedStopLoss, 48.9935, 52.7, 56.4065, "car 1");
            AssertLoss(E(2).ExpectedStopLoss, 27.2, 27.2, 27.2, "car 2");
            AssertLoss(E(3).ExpectedStopLoss, 27.2, 27.2, 27.2, "car 3");
            AssertLoss(E(4).ExpectedStopLoss, 52.2348, 55.2, 58.1652, "car 4");
            AssertLoss(E(5).ExpectedStopLoss, 27.2, 27.2, 27.2, "car 5");
            Assert.InRange(E(1).TypicalStationary.Value, 45 - Tol, 45 + Tol);
            Assert.InRange(E(2).TypicalStationary.Value, 24 - Tol, 24 + Tol);
            Assert.InRange(E(3).TypicalStationary.Value, 20 - Tol, 20 + Tol);
            Assert.InRange(E(4).TypicalStationary.Value, 48 - Tol, 48 + Tol);
            Assert.False(E(5).TypicalStationary.IsKnown);

            // No stop is called anomalous (a driver change of ≥ 30 s never is; the rest are within 5 s of 20)
            var pass = StrategyCalculator.Compute(h, rig.Service.LiveSample, StrategySettings.Default, CancellationToken.None);
            Assert.NotEmpty(pass.Verdicts);
            Assert.All(pass.Verdicts.Values, v => Assert.False(v.IsAnomaly, $"visit {v.VisitNumber}: {v.Stationary:0.000} s called anomalous"));

            // A stint closed by a driver change stays a fuel stint of the capacity: car 4 (only swap stops) and car 3 (no
            // swap) both have the stints start → lap 8 → lap 16 of 8 laps: the same class of the capacity, from their own
            // stints (07 §9: not "only class data", weak). Their values differ only by the age of the current stint (П8).
            Assert.True(E(4).StintCapacity.IsKnown);
            Assert.Equal(E(3).StintCapacity.Strength, E(4).StintCapacity.Strength);
            Assert.NotEqual(Strength.Weak, E(4).StintCapacity.Strength);

            for (int car = 1; car <= 5; car++)
            {
                var p = E(car).NetPosition;
                Assert.True(p.IsKnown, $"car {car}: net position unknown");
                Assert.True(1 <= p.Lo && p.Lo <= p.Mid && p.Mid <= p.Hi && p.Hi <= 5, $"car {car}: P{p.Lo}…P{p.Mid}…P{p.Hi}");
            }
        }
    }
}
