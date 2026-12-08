using System.Diagnostics;
using System.Globalization;
using System.IO;
using ApexHUD.Core.Diagnostics;
using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.RaceControl.Strategy;
using ApexHUD.Core.Telemetry.Simulation;
using Xunit;
using Xunit.Abstractions;

namespace ApexHUD.Tests.RaceControl.Scenarios;

/// <summary>
/// QA-11-f3 (DL-065 p.4, AC-M-23 "стратегия пересчитана без улучшения позиций за счёт неизвестного"): unknown data by
/// itself gives no unjustified advantage in the net position (07 §7). Oracle (12 §3 в): metamorphic relations between
/// two observations of the same deterministic race at the same simulator tick —
/// <list type="bullet">
/// <item>F, full facts: ApexHUD watches the race without a break;</item>
/// <item>G, unknown data: the SC-25 situation (06 §14.4) — 4 h watched, normal exit, 7 h without ApexHUD (every car makes
/// 3–4 stops nobody sees), a new process continues the line; the fuel age of every current stint is known only from
/// below.</item>
/// </list>
/// The race is built so that the unknown is the only difference that matters: every car stops every S_k laps (scenario
/// literals <see cref="StintOf"/>), so both observations see the same stint capacity S_k; the stops have no driver change
/// so the expected stop loss E[L] (07 §4.3) is known; our car's fuel is measured in both (07 §5.1), so its own net time
/// is the reference. Relations (from 07 §13 general rules, П5, П7, 06 §14.4, DL-058), checked by <see cref="Check"/>:
/// <list type="number">
/// <item>R1, stops of a rival: the value justified by the facts lies inside the range shown with the unknown
/// (n_F ∈ [n_G,lo, n_G,hi]) — the unknown widens, it does not move away from the facts;</item>
/// <item>R2, the rival's own centre is not better than the facts: n_G,mid ≥ n_F,mid (П7, 06 §14.4: the centre does not
/// assume a refuel that was not seen; n(Ŝ, a) does not decrease with a), and its net time relative to our car is not
/// smaller than with the facts, within ε≈ = 1.0 s (07 П4: closer is "practically equal");</item>
/// <item>R3, every car including ours: the position justified by the facts lies inside the position range shown with the
/// unknown — if the unknown moves a centre to a better place, the worse place stays visible as the bound: a range, never
/// an improved point (П5: the absence of data does not artificially improve the forecast of our team or the others);
/// "?" (no number) is also allowed;</item>
/// <item>R4, the marks of incomplete data stay (DL-058: Lo = Hi is not high confidence): less data never gives a stronger
/// class; a rival whose current stint start was not seen is never Strong, in its stops or its position.</item>
/// </list>
/// Expected values are relations and scenario literals, never a number read back from the code under test as its own
/// expectation. All identities are synthetic (sub-session 900 000 331, "Sim Driver"/"Sim Team").
/// </summary>
[Trait("Category", "Scenario")]
public sealed class UnknownDataNetPositionTests(ITestOutputHelper output) : IDisposable
{
    /// <summary>ε≈ of 07 §13 П4 (1.0 s, the default of the display setting): net times closer than it are practically equal.</summary>
    private const double PracticallyEqual = 1.0;

    /// <summary>
    /// Stint length S_k in laps of car k (index = CarIdx 1…6); every stop on a multiple of it. Scenario literals: no stop
    /// within 5 laps of the end of observation (≈ lap 142) or of the comparison (≈ laps 389–396); the absence hides
    /// 3 stops of the cars with S_k ≥ 82 and 4 of the cars with S_k ≤ 62.
    /// </summary>
    private static readonly int[] StintOf = { 0, 86, 62, 94, 60, 90, 82 };

    /// <summary>
    /// Our car is slower than in <see cref="QaSims"/> (1.0105 instead of 1.002) so that it is not the runaway leader: its
    /// net time then lies among the rivals', where a rival's unknown could move our place.
    /// </summary>
    private const float OwnPace = 1.0105f;

    private readonly string _base = Path.Combine(Path.GetTempPath(), "ApexHUD.Tests", "qa11f3-" + Guid.NewGuid().ToString("N"));
    private readonly List<IDisposable> _owned = new();

    static UnknownDataNetPositionTests() => Log.FilePath = null;

    public void Dispose()
    {
        foreach (var d in _owned)
        {
            try { d.Dispose(); } catch (ObjectDisposedException) { }
        }
        try { if (Directory.Exists(_base)) Directory.Delete(_base, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private string Root(string name)
    {
        string root = Path.Combine(_base, name);
        Directory.CreateDirectory(root);
        return root;
    }

    private JournalRig Rig(string root, FeedSource feed)
    {
        var rig = new JournalRig(root, _ => feed);
        _owned.Add(rig);
        return rig;
    }

    private static RaceSimulator Race()
    {
        var sim = QaSims.Team(seed: 331, cars: 6, durationSec: 24 * 3600, swaps: false,
            stopLaps: k => Enumerable.Range(1, 20).Select(j => j * StintOf[k]));
        sim.Cars.Single(c => c.Idx == sim.PlayerIdx).Pace = OwnPace;
        return sim;
    }

    /// <summary>The strategy values of one entry that the relations look at.</summary>
    internal readonly record struct CarView(int EntryId, bool Own, RangeCell Stops, RangeCell Position, RangeCell NetGap);

    // ================================================================ the paired scenario

    [Fact]
    [Trait("Test", "AC-M-23")]
    public void Unknown_data_after_a_7_hour_absence_gives_no_better_net_position_than_the_full_facts()
    {
        const long Sub = 900_000_331;
        const double Observed = 4 * 3600, Absence = 7 * 3600, Compare = Observed + Absence + 300;
        var sw = Stopwatch.StartNew();

        // F: the same race watched without a break up to the comparison tick.
        var simF = Race();
        var rigF = Rig(Root("full"), new FeedSource(simF, Sub) { LiveResults = true });
        rigF.RunUntil(f => f.SessionTime >= Compare);
        var hF = rigF.History.Current;
        var compF = StrategyCalculator.Compute(hF, rigF.Service.LiveSample, StrategySettings.Default, CancellationToken.None);
        Assert.Empty(rigF.Faults);

        // G: watched 4 h, normal exit, 7 h nothing is delivered (the simulator drives on), a new process continues the line.
        var simG = Race();
        string rootG = Root("gap");
        var rig = Rig(rootG, new FeedSource(simG, Sub) { LiveResults = true });
        rig.RunUntil(f => f.SessionTime >= Observed);
        var lapsAtExit = simG.Cars.ToDictionary(c => c.Idx, c => c.LapCompleted);
        rig.Close();
        Assert.Empty(rig.Faults);
        var stopsInAbsence = simG.Cars.ToDictionary(c => c.Idx, _ => 0);
        var pitBefore = simG.Cars.ToDictionary(c => c.Idx, c => c.OnPitRoad);
        while (simG.Time < Observed + Absence)
        {
            simG.Step();
            foreach (var c in simG.Cars)
            {
                if (c.OnPitRoad && !pitBefore[c.Idx]) stopsInAbsence[c.Idx]++;
                pitBefore[c.Idx] = c.OnPitRoad;
            }
        }
        var feed2 = new FeedSource(simG, Sub) { LiveResults = true };
        var rig2 = Rig(rootG, feed2);
        rig2.RunUntil(f => f.SessionTime >= Compare);
        var hG = rig2.History.Current;
        var compG = StrategyCalculator.Compute(hG, rig2.Service.LiveSample, StrategySettings.Default, CancellationToken.None);
        Assert.Empty(rig2.Faults);
        output.WriteLine($"stops in the absence (simulator truth): {string.Join(", ", stopsInAbsence.Select(p => $"car {p.Key}: {p.Value}"))}; " +
                         $"laps at the exit: {string.Join(", ", lapsAtExit.Select(p => $"car {p.Key}: {p.Value}"))}; {sw.Elapsed.TotalSeconds:0.0} s wall");

        // Preconditions: the same race at the same tick; the only difference is what was seen.
        foreach (var c in simF.Cars)
        {
            var g = simG.Cars.Single(x => x.Idx == c.Idx);
            Assert.Equal((c.LapCompleted, c.Pct), (g.LapCompleted, g.Pct));
            Assert.Equal(StintOf[c.Idx] >= 82 ? 3 : 4, stopsInAbsence[c.Idx]); // multiples of S_k between ≈ lap 142 and ≈ 389
        }
        Assert.Equal(hF.EntryIdByCarIdx[simF.PlayerIdx], hF.OwnEntryId);
        Assert.Equal(hG.EntryIdByCarIdx[simG.PlayerIdx], hG.OwnEntryId);
        double gapFrom = Observed, gapTo = feed2.FirstDelivered;
        Assert.True(gapTo - gapFrom >= Absence, $"gap {gapTo - gapFrom:0.0} s shorter than 7 h");

        var full = new List<CarView>();
        var gap = new List<CarView>();
        foreach (var c in simF.Cars)
        {
            int idF = hF.EntryIdByCarIdx[c.Idx], idG = hG.EntryIdByCarIdx[c.Idx];
            var eF = compF.Entries[idF];
            var eG = compG.Entries[idG];
            Assert.NotNull(eF);
            Assert.NotNull(eG);
            bool own = c.Idx == simF.PlayerIdx;
            full.Add(new CarView(c.Idx, own, eF!.StopsRemaining, eF.NetPosition, eF.NetGap));
            gap.Add(new CarView(c.Idx, own, eG!.StopsRemaining, eG.NetPosition, eG.NetGap));
            output.WriteLine($"car {c.Idx}{(own ? " (own)" : "")}, S {StintOf[c.Idx]}: " +
                             $"F stops {Show(eF.StopsRemaining)}, position {Show(eF.NetPosition)}, net gap {Show(eF.NetGap)}, E[L] {Show(eF.ExpectedStopLoss)}, capacity {Show(eF.StintCapacity)} | " +
                             $"G stops {Show(eG.StopsRemaining)}, position {Show(eG.NetPosition)}, net gap {Show(eG.NetGap)}, E[L] {Show(eG.ExpectedStopLoss)}, capacity {Show(eG.StintCapacity)}");

            // Not vacuous: every car has a net position in both observations (E[L] is known: no driver change).
            Assert.True(eF.NetPosition.IsKnown, $"car {c.Idx}: no net position with the full facts");
            Assert.True(eG.NetPosition.IsKnown, $"car {c.Idx}: no net position after the absence");
            if (own)
            {
                // Our fuel is measured in both observations (07 §5.1): our stops are the same — the reference of R2.
                Assert.True(eF.StopsRemaining.IsKnown && eG.StopsRemaining.IsKnown, "own stops unknown");
                Assert.Equal((eF.StopsRemaining.Lo, eF.StopsRemaining.Mid, eF.StopsRemaining.Hi), (eG.StopsRemaining.Lo, eG.StopsRemaining.Mid, eG.StopsRemaining.Hi));
                continue;
            }
            // The same capacity S_k in both (scenario literal): the unknown age is the only difference. With the full
            // facts ≥ 2 full stints of equal length — Strong (07 §9 p.2: ≥ 2 full stints, spread ≤ 2 laps).
            double s = StintOf[c.Idx];
            Assert.Equal((s, s, s), (eF.StintCapacity.Lo, eF.StintCapacity.Mid, eF.StintCapacity.Hi));
            Assert.Equal((s, s, s), (eG.StintCapacity.Lo, eG.StintCapacity.Mid, eG.StintCapacity.Hi));
            Assert.Equal(Strength.Strong, eF.StintCapacity.Strength);
            Assert.True(eF.StopsRemaining.IsKnown, $"car {c.Idx}: stops unknown with the full facts");
            // The unknown is there: the current stint of the rival started after the gap and is marked PartialStart.
            var current = hG.EntryAt(idG)!.Stints[^1];
            Assert.True(double.IsNaN(current.EndTime) && current.StartTime >= gapFrom && current.Coverage.HasFlag(CoverageFlags.PartialStart),
                $"car {c.Idx}: current stint from {current.StartTime:0.000} ({current.Coverage}), gap from {gapFrom:0.000}");
        }

        var violations = Check(full, gap, PracticallyEqual);
        foreach (var v in violations) output.WriteLine("violation: " + v);
        Assert.Empty(violations);
        // The unknown is visible in the result: at least one car shows another range than with the full facts.
        Assert.Contains(gap, g => full.Single(f => f.EntryId == g.EntryId) is var f
            && (g.Position.Lo, g.Position.Hi, g.Stops.Lo, g.Stops.Hi) != (f.Position.Lo, f.Position.Hi, f.Stops.Lo, f.Stops.Hi));
        output.WriteLine("centres moved by the unknown: " + string.Join(", ", gap
            .Select(g => (g, f: full.Single(x => x.EntryId == g.EntryId)))
            .Where(p => p.g.Position.Mid != p.f.Position.Mid)
            .Select(p => $"car {p.g.EntryId}: P{p.f.Position.Mid} → P{p.g.Position.Mid} (range P{p.g.Position.Lo}–P{p.g.Position.Hi})")));
        output.WriteLine($"total {sw.Elapsed.TotalSeconds:0.0} s wall");
    }

    // ================================================================ the relations

    /// <summary>
    /// R1–R4 of the class summary for one class observed with the full facts (<paramref name="full"/>) and with the
    /// unknown (<paramref name="gap"/>), matched by <see cref="CarView.EntryId"/>. Returns the violations (empty = holds).
    /// "?" in the observation with the unknown is never a violation: no number, nothing improved.
    /// </summary>
    internal static List<string> Check(IReadOnlyList<CarView> full, IReadOnlyList<CarView> gap, double epsilon)
    {
        var bad = new List<string>();
        var ownF = full.SingleOrDefault(c => c.Own);
        var ownG = gap.SingleOrDefault(c => c.Own);
        foreach (var g in gap)
        {
            var f = full.Single(c => c.EntryId == g.EntryId);
            string who = $"car {g.EntryId}";

            // R3: the position of the facts inside the range of the unknown.
            if (g.Position.IsKnown)
            {
                if (!f.Position.IsKnown) bad.Add($"{who}: a position with the unknown, none with the full facts");
                else if (f.Position.Mid < g.Position.Lo || f.Position.Mid > g.Position.Hi)
                    bad.Add($"{who}: position with the facts P{f.Position.Mid} outside P{g.Position.Lo}–P{g.Position.Hi} with the unknown");
                // R4: less data never gives a stronger class.
                if (f.Position.IsKnown && g.Position.Strength > f.Position.Strength)
                    bad.Add($"{who}: position {g.Position.Strength} with the unknown, {f.Position.Strength} with the facts");
                if (!g.Own && g.Position.Strength == Strength.Strong)
                    bad.Add($"{who}: position P{g.Position.Lo}–P{g.Position.Hi} Strong although the start of the current stint was not seen");
            }
            if (g.Own) continue;

            // R1, R2: stops of the rival.
            if (g.Stops.IsKnown)
            {
                if (!f.Stops.IsKnown) bad.Add($"{who}: stops with the unknown, none with the full facts");
                else
                {
                    if (f.Stops.Mid < g.Stops.Lo || f.Stops.Mid > g.Stops.Hi)
                        bad.Add($"{who}: stops with the facts {f.Stops.Mid} outside {g.Stops.Lo}…{g.Stops.Hi} with the unknown");
                    if (g.Stops.Mid < f.Stops.Mid)
                        bad.Add($"{who}: centre {g.Stops.Mid} stops with the unknown, fewer than {f.Stops.Mid} with the facts");
                    if (g.Stops.Strength > f.Stops.Strength)
                        bad.Add($"{who}: stops {g.Stops.Strength} with the unknown, {f.Stops.Strength} with the facts");
                }
                if (g.Stops.Strength == Strength.Strong)
                    bad.Add($"{who}: stops {g.Stops.Lo}…{g.Stops.Hi} Strong although the start of the current stint was not seen");
            }

            // R2: net time relative to our car (the same in both) is not smaller with the unknown.
            if (g.NetGap.IsKnown && f.NetGap.IsKnown && ownF.NetGap.IsKnown && ownG.NetGap.IsKnown)
            {
                double withUnknown = g.NetGap.Mid - ownG.NetGap.Mid, withFacts = f.NetGap.Mid - ownF.NetGap.Mid;
                if (withUnknown < withFacts - epsilon)
                    bad.Add(string.Create(CultureInfo.InvariantCulture,
                        $"{who}: net time relative to our car {withUnknown:0.000} s with the unknown, {withFacts:0.000} s with the facts"));
            }
        }
        return bad;
    }

    // ================================================================ negative control of the relations

    /// <summary>
    /// The relations are not vacuous (literal cells, no code under test): each way an unknown could give an advantage is
    /// reported, and a range that only widens around the facts, or "?", is accepted.
    /// </summary>
    [Fact]
    [Trait("Test", "AC-M-23")]
    public void The_relations_reject_an_advantage_from_the_unknown_and_accept_a_range_or_unknown()
    {
        static RangeCell R(double lo, double mid, double hi, Strength s) =>
            RangeCell.Known(lo, mid, hi, ValueOrigin.Estimated, Freshness.Fresh, s);
        static CarView Car(int id, bool own, RangeCell stops, RangeCell pos, RangeCell gap) => new(id, own, stops, pos, gap);
        static CarView[] Class(CarView own, CarView r3, CarView r4) => new[] { own, r3, r4 };

        // Facts: our car P2 (net gap 50 s), rival 3 P1 (0 s, 5 stops), rival 4 P3 (120 s, 6 stops).
        var full = Class(
            Car(1, true, R(4, 4, 4, Strength.Strong), R(2, 2, 2, Strength.Strong), R(50, 50, 50, Strength.Strong)),
            Car(3, false, R(5, 5, 5, Strength.Strong), R(1, 1, 1, Strength.Strong), R(0, 0, 0, Strength.Strong)),
            Car(4, false, R(6, 6, 6, Strength.Strong), R(3, 3, 3, Strength.Strong), R(120, 120, 120, Strength.Strong)));
        // With the unknown: rival 3 may have refuelled (4 stops) or not (6, the centre); our centre moves to P1, P2 stays the bound.
        var ownOk = Car(1, true, R(4, 4, 4, Strength.Medium), R(1, 1, 2, Strength.Medium), R(0, 0, 50, Strength.Medium));
        var r3Ok = Car(3, false, R(4, 6, 6, Strength.Weak), R(1, 2, 2, Strength.Weak), R(0, 97, 97, Strength.Weak));
        var r4Ok = Car(4, false, R(5, 6, 6, Strength.Weak), R(3, 3, 3, Strength.Weak), R(73, 120, 120, Strength.Weak));

        // Accepted: the unknown widens around the facts.
        Assert.Empty(Check(full, Class(ownOk, r3Ok, r4Ok), PracticallyEqual));
        // Accepted: "?" — no number, nothing improved.
        Assert.Empty(Check(full, Class(ownOk with { Position = RangeCell.Unknown, NetGap = RangeCell.Unknown },
            Car(3, false, RangeCell.Unknown, RangeCell.Unknown, RangeCell.Unknown),
            r4Ok with { Position = RangeCell.Unknown, NetGap = RangeCell.Unknown }), PracticallyEqual));

        // Rejected: our place improved as a point (P1, the facts say P2).
        Assert.Single(Check(full, Class(ownOk with { Position = R(1, 1, 1, Strength.Medium) }, r3Ok, r4Ok), PracticallyEqual));
        // Rejected: "unknown → 0 stops" for a rival: outside the range and a centre with fewer stops.
        var zero = Check(full, Class(ownOk, r3Ok with { Stops = R(0, 0, 0, Strength.Weak) }, r4Ok), PracticallyEqual);
        Assert.Contains(zero, v => v.StartsWith("car 3: stops with the facts 5 outside", StringComparison.Ordinal));
        Assert.Contains(zero, v => v.StartsWith("car 3: centre 0 stops", StringComparison.Ordinal));
        // Rejected: the centre of a rival with fewer stops than the facts (a refuel that was not seen assumed).
        Assert.Single(Check(full, Class(ownOk, r3Ok with { Stops = R(4, 4, 6, Strength.Weak) }, r4Ok), PracticallyEqual));
        // Rejected: a rival's net time relative to our car smaller than with the facts by more than ε≈ (60 vs 120 − 50).
        Assert.Single(Check(full, Class(ownOk, r3Ok, r4Ok with { NetGap = R(60, 60, 120, Strength.Weak) }), PracticallyEqual));
        // Accepted: smaller by less than ε≈ (69.5 vs 70) — practically equal.
        Assert.Empty(Check(full, Class(ownOk, r3Ok, r4Ok with { NetGap = R(69.5, 69.5, 120, Strength.Weak) }), PracticallyEqual));
        // Rejected: a point after the gap marked Strong (DL-058: Lo = Hi is not high confidence), in position or stops.
        Assert.Single(Check(full, Class(ownOk, r3Ok, r4Ok with { Position = R(3, 3, 3, Strength.Strong) }), PracticallyEqual));
        Assert.Single(Check(full, Class(ownOk, r3Ok, r4Ok with { Stops = R(6, 6, 6, Strength.Strong) }), PracticallyEqual));
        // Rejected: less data, stronger class (our position Strong with the unknown, Medium with the facts).
        var fullMedium = Class(full[0] with { Position = R(2, 2, 2, Strength.Medium) }, full[1], full[2]);
        Assert.Single(Check(fullMedium, Class(ownOk with { Position = R(1, 1, 2, Strength.Strong) }, r3Ok, r4Ok), PracticallyEqual));
        // Rejected: the position of the facts outside the range of a rival (its worst place hidden).
        Assert.Single(Check(full, Class(ownOk, r3Ok, r4Ok with { Position = R(2, 2, 2, Strength.Weak) }), PracticallyEqual));
    }

    private static string Show(RangeCell c) => c.IsKnown
        ? string.Create(CultureInfo.InvariantCulture, $"{c.Lo:0.###}…{c.Mid:0.###}…{c.Hi:0.###} ({c.Strength})")
        : "?";
}
