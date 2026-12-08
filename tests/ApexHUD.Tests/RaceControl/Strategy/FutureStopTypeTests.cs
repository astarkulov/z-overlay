using System.Collections.Immutable;
using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.RaceControl.Strategy;
using ApexHUD.Tests.RaceControl.Composition;

namespace ApexHUD.Tests.RaceControl.Strategy;

/// <summary>
/// MATH-02-f3 (decision of the user DL-067, 07 §4.3): the type of a future stop — with a driver change or without — and
/// E[S_i | type] in the strategy pass. The type is that of the entry's last comparable stop; without one, the type with
/// more comparable stops in the class; a tie or none — without a driver change. E[S | type] is the entry's median of its
/// typical stops of that type, with fewer than 2 of them the class median of that type; the types never mix; no stop of
/// the type — E[S] and E[L_stop] unknown. A driver change by itself neither drops a stop or a stint from the samples nor
/// proves a full refuel or the end of a full fuel stint: the stints, the capacity and the stops stay what they are
/// without it (07 §5.2, П6, П11 unchanged).
/// <para>Fixture (оракул б, as SC-01, qa04-findings §4.1): 100 s laps, pit lane across the line, entry on CarIdxLap k at
/// 0.94, exit on k + 1 at 0.06; Λ = 19.2 + S, R_sec = 12, so LL = 7.2 + S, OH = 7.2; laps k = 103.6 and k + 1 = 103.6 + S,
/// so N = 7.2 + S and X = 0. Hence E[L_stop] = OH_c + E[S] + X_c = 7.2 + E[S] and its range is E[S] ± σ̂ (OH and X do not
/// spread). Medians and σ̂ = 1.4826·MAD below are hand arithmetic, checked by an independent script (not the code under
/// test). Everything is synthetic.</para>
/// </summary>
public class FutureStopTypeTests
{
    private const double Sigma1 = 1.4826;    // 1.4826·1
    private const double Sigma2 = 2.9652;    // 1.4826·2
    private const double Sigma25 = 3.7065;   // 1.4826·2.5

    /// <summary>A planned stop of the fixture: entered on CarIdxLap <paramref name="Lap"/>, stationary S seconds.</summary>
    internal readonly record struct StopSpec(int Lap, double S, bool Swap, bool Caution = false);

    /// <summary>
    /// An entry of class <paramref name="cls"/> with <paramref name="lapsDone"/> completed laps and the stops in order.
    /// Drivers: 0 at the start, a swap stop hands over to the next one. Stints follow the visits; the first stint starts
    /// at the observed race start unless <paramref name="firstStartUnseen"/> (a late join: PartialStart).
    /// </summary>
    internal static EntryHistory Car(int id, int cls, int lapsDone, IReadOnlyList<StopSpec> stops, bool firstStartUnseen = false)
    {
        var lapTimes = new double[lapsDone + 1];
        for (int n = 1; n <= lapsDone; n++) lapTimes[n] = 100;
        foreach (var s in stops)
        {
            lapTimes[s.Lap] = 103.6;
            lapTimes[s.Lap + 1] = 103.6 + s.S;
        }
        var crossing = new double[lapsDone + 1];
        for (int n = 1; n <= lapsDone; n++) crossing[n] = crossing[n - 1] + lapTimes[n];

        var visits = ImmutableList.CreateBuilder<PitVisit>();
        var stints = ImmutableList.CreateBuilder<StintRecord>();
        int driver = 0, prevLap = 0, prevVisit = 0;
        double prevExit = 0;
        for (int i = 0; i < stops.Count; i++)
        {
            var s = stops[i];
            double entry = crossing[s.Lap - 1] + 94;
            double exit = entry + 19.2 + s.S;
            int after = s.Swap ? driver + 1 : driver;
            visits.Add(new PitVisit
            {
                VisitNumber = i + 1, Kind = VisitKind.Stop, End = VisitEnd.Completed,
                EntryTime = entry, EntryLap = s.Lap, EntryLapPct = 0.94, StallStart = entry + 11.2, StallEnd = entry + 11.2 + s.S,
                ExitTime = exit, ExitLap = s.Lap + 1, ExitLapPct = 0.06,
                LaneSeconds = 19.2 + s.S, StationarySeconds = s.S, ReferencePassSeconds = 12, LaneLossSeconds = 7.2 + s.S,
                UnderCaution = s.Caution, DriverBefore = driver, DriverAfter = after,
            });
            stints.Add(new StintRecord
            {
                StintNumber = i + 1, StartVisit = prevVisit, StartLap = prevVisit == 0 ? 0 : prevLap + 1, StartTime = prevExit,
                Laps = s.Lap - prevLap, EndVisit = i + 1, EndTime = entry, EndLap = s.Lap,
                Coverage = i == 0 && firstStartUnseen ? CoverageFlags.PartialStart : default(CoverageFlags),
            });
            driver = after;
            prevLap = s.Lap;
            prevVisit = i + 1;
            prevExit = exit;
        }
        stints.Add(new StintRecord
        {
            StintNumber = stops.Count + 1, StartVisit = prevVisit, StartLap = prevVisit == 0 ? 0 : prevLap + 1, StartTime = prevExit,
            Laps = lapsDone - prevLap,
            Coverage = stops.Count == 0 && firstStartUnseen ? CoverageFlags.PartialStart : default(CoverageFlags),
        });

        var laps = ImmutableList.CreateBuilder<LapRecord>();
        int stint = 1;
        for (int n = 1; n <= lapsDone; n++)
        {
            bool pitIn = stops.Any(s => s.Lap == n), pitOut = stops.Any(s => s.Lap + 1 == n);
            if (pitOut) stint++;
            laps.Add(new LapRecord
            {
                LapNumber = n, CrossingTime = crossing[n], LapTime = lapTimes[n], Source = LapTimeSource.SdkLastLap, StintNumber = stint,
                Flags = pitIn ? LapFlags.PitIn : pitOut ? LapFlags.PitOut : LapFlags.Clean,
            });
        }
        return Fx.Entry(id, cls) with { Laps = laps.ToImmutable(), Visits = visits.ToImmutable(), Stints = stints.ToImmutable() };
    }

    private static StopSpec[] Stops(params StopSpec[] s) => s;

    /// <summary>A Green laps race at <paramref name="now"/>: entry i on track at <paramref name="progress"/>[i], 30 laps left.</summary>
    private static LiveRaceSample Live(double now, params (int Id, double Progress, double Gap)[] cars) =>
        Fx.Live(now, cars.Select(c => (Fx.SlotOf(c.Id), Fx.Car() with { Progress = c.Progress, GapToClassLeader = c.Gap, LastLapTime = 100 })).ToArray()) with
        {
            EndRule = RaceEndRule.Laps,
            LapsRemaining = ValueCell.Known(30, ValueOrigin.Measured, Freshness.Fresh),
        };

    private static void AssertRange(RangeCell cell, double lo, double mid, double hi, int digits = 6)
    {
        Assert.True(cell.IsKnown, "unknown");
        Assert.Equal(lo, cell.Lo, digits);
        Assert.Equal(mid, cell.Mid, digits);
        Assert.Equal(hi, cell.Hi, digits);
    }

    // ================================================================== the type of the future stop (PitAnomaly)

    private static PitVisit Visit(int number, double s, bool swap, VisitKind kind = VisitKind.Stop, VisitEnd end = VisitEnd.Completed,
        bool caution = false) => new()
    {
        VisitNumber = number, Kind = kind, End = end, StationarySeconds = s, UnderCaution = caution,
        DriverBefore = 0, DriverAfter = swap ? 1 : 0,
    };

    private static EntryHistory With(int id, params PitVisit[] visits) => Fx.Entry(id) with { Visits = visits.ToImmutableList() };

    [Fact]
    [Trait("Test", "MATH-02-f3")]
    public void The_type_is_that_of_the_entrys_last_comparable_stop_by_visit_number()
    {
        var none = Array.Empty<EntryHistory>();
        Assert.True(PitAnomaly.FutureStopHasDriverChange(With(0, Visit(1, 20, false), Visit(2, 40, true)), none));
        Assert.False(PitAnomaly.FutureStopHasDriverChange(With(0, Visit(1, 40, true), Visit(2, 24, false)), none));
        // Visit order, not list order
        Assert.True(PitAnomaly.FutureStopHasDriverChange(With(0, Visit(2, 40, true), Visit(1, 20, false)), none));
        // Not comparable (07 §4.4: a completed Stop with a known S): a drive-through, an open visit, an unknown S — skipped
        Assert.True(PitAnomaly.FutureStopHasDriverChange(With(0, Visit(1, 40, true), Visit(2, double.NaN, false, VisitKind.DriveThrough),
            Visit(3, 20, false, end: VisitEnd.Open), Visit(4, double.NaN, false)), none));
        // A stop under caution is still a comparable stop of its type (its S stays out of the medians)
        Assert.True(PitAnomaly.FutureStopHasDriverChange(With(0, Visit(1, 20, false), Visit(2, 45, true, caution: true)), none));
        // Drivers not known on both sides: no driver change is seen (PitAnomaly.HasDriverChange)
        Assert.False(PitAnomaly.FutureStopHasDriverChange(With(0, Visit(1, 40, true) with { DriverBefore = -1 }), none));
    }

    [Fact]
    [Trait("Test", "MATH-02-f3")]
    public void Without_own_stops_the_type_with_more_class_stops_wins_and_a_tie_or_none_is_without_a_change()
    {
        var fresh = Fx.Entry(9);
        // 2 with : 1 without → with
        Assert.True(PitAnomaly.FutureStopHasDriverChange(fresh, new[] { With(0, Visit(1, 40, true), Visit(2, 22, false)), With(1, Visit(1, 44, true)), fresh }));
        // 1 with : 2 without → without
        Assert.False(PitAnomaly.FutureStopHasDriverChange(fresh, new[] { With(0, Visit(1, 40, true), Visit(2, 22, false)), With(1, Visit(1, 20, false)) }));
        // 1 : 1 → without
        Assert.False(PitAnomaly.FutureStopHasDriverChange(fresh, new[] { With(0, Visit(1, 40, true)), With(1, Visit(1, 20, false)) }));
        // no comparable stop in the class → without
        Assert.False(PitAnomaly.FutureStopHasDriverChange(fresh, new[] { With(0, Visit(1, double.NaN, true, VisitKind.DriveThrough)), fresh }));
        Assert.False(PitAnomaly.FutureStopHasDriverChange(fresh, Array.Empty<EntryHistory>()));
        // A driver change counts as one stop of its type, never more
        Assert.True(PitAnomaly.FutureStopHasDriverChange(fresh, new[] { With(0, Visit(1, 40, true), Visit(2, 41, true)), With(1, Visit(1, 20, false)) }));
    }

    // ================================================================== E[S | type] in the pass (07 §4.3)

    /// <summary>
    /// Mixed race, one class, 30 laps done, stops (S, type; «с» = with a driver change):
    /// A 20, 22, 45с; B 40с, 24; C 20, 20; D 50с, 46с; E none.
    /// Class stops with a change: 45, 40, 50, 46 → S̃ 45.5, |dev| 0.5, 0.5, 4.5, 5.5 → MAD 2.5, σ̂ 3.7065.
    /// Without: 20, 22, 24, 20, 20 → S̃ 20, MAD 0, σ̂ 0. No anomaly (07 §4.4): every stop with a change is ≥ 30 s, the
    /// others are within 5 s of 20, nobody has 3 own normal stops.
    /// <list type="bullet">
    /// <item>A: last stop 45с → type «with»; own typical of that type [45] (&lt; 2) → class 45.5 ± 3.7065:
    /// E[L] 52.7 [48.9935..56.4065]; typical stationary shown 45.</item>
    /// <item>B: last stop 24 → «without»; own [24] (&lt; 2) → class 20 ± 0: E[L] 27.2; shown 24.</item>
    /// <item>C: «without», own [20, 20] → 20 ± 0: E[L] 27.2; shown 20.</item>
    /// <item>D: «with», own [50, 46] → 48, MAD 2, σ̂ 2.9652: E[L] 55.2 [52.2348..58.1652]; shown 48.</item>
    /// <item>E: no stop; class 4 with : 5 without → «without» → class 20: E[L] 27.2; shown unknown.</item>
    /// </list>
    /// Mixing the types would give one median 24 (σ̂ 5.9304) for everyone without 2 own stops: A, B, E 31.2.
    /// 9 class visits with a known OH → strong (07 §9).
    /// </summary>
    internal static RaceHistoryState MixedRace() => Fx.History(3200,
        Car(0, Fx.OwnClass, 30, Stops(new StopSpec(8, 20, false), new StopSpec(16, 22, false), new StopSpec(24, 45, true))),
        Car(1, Fx.OwnClass, 30, Stops(new StopSpec(8, 40, true), new StopSpec(16, 24, false))),
        Car(2, Fx.OwnClass, 30, Stops(new StopSpec(8, 20, false), new StopSpec(16, 20, false))),
        Car(3, Fx.OwnClass, 30, Stops(new StopSpec(8, 50, true), new StopSpec(16, 46, true))),
        Car(4, Fx.OwnClass, 30, Stops())) with { OwnEntryId = null };

    private static LiveRaceSample MixedLive() => Live(3200, (0, 30.5, 0), (1, 30.4, 10), (2, 30.3, 20), (3, 30.2, 30), (4, 30.1, 40));

    [Fact]
    [Trait("Test", "MATH-02-f3")]
    public void Mixed_race_each_entry_gets_the_expected_stop_of_its_own_type_and_the_types_never_mix()
    {
        var r = StrategyCalculator.Compute(MixedRace(), MixedLive(), StrategySettings.Default, default);
        EntryStrategy E(int id) => r.Entries[id]!;

        AssertRange(E(0).ExpectedStopLoss, 52.7 - Sigma25, 52.7, 52.7 + Sigma25);
        AssertRange(E(1).ExpectedStopLoss, 27.2, 27.2, 27.2);
        AssertRange(E(2).ExpectedStopLoss, 27.2, 27.2, 27.2);
        AssertRange(E(3).ExpectedStopLoss, 55.2 - Sigma2, 55.2, 55.2 + Sigma2);
        AssertRange(E(4).ExpectedStopLoss, 27.2, 27.2, 27.2);
        for (int id = 0; id < 5; id++) Assert.Equal(Strength.Strong, E(id).ExpectedStopLoss.Strength);

        Assert.Equal(45.0, E(0).TypicalStationary.Value, 9);
        Assert.Equal(24.0, E(1).TypicalStationary.Value, 9);
        Assert.Equal(20.0, E(2).TypicalStationary.Value, 9);
        Assert.Equal(48.0, E(3).TypicalStationary.Value, 9);
        Assert.False(E(4).TypicalStationary.IsKnown);

        // Nothing is anomalous: the driver change stops are exempt (≥ 30 s), the others within 5 s of the class median
        Assert.All(r.Verdicts.Values, v => Assert.False(v.IsAnomaly));
        for (int id = 0; id < 5; id++) Assert.True(E(id).NetPosition.IsKnown, $"entry {id}: net position unknown");
    }

    /// <summary>
    /// The same mixed race with the last stop of A (the only one of its type for A) flipped: A 20, 22, 45 without a
    /// change. A's type is now «without». The 45 s stop is first checked as an anomaly (07 §4.4): class without a change
    /// 20, 22, 45, 24, 20, 20 → sorted 20, 20, 20, 22, 24, 45, S̃ 21, |dev| 1, 1, 1, 1, 3, 24 → MAD 1, σ̂ 1.4826, threshold
    /// max(5, 4.4478) = 5 (A has only 2 own normal stops before it, so the class is the basis): 45 − 21 = 24 &gt; 5 — an
    /// anomaly (longer), out of A's typical stops → own [20, 22], median 21, MAD 1, σ̂ 1.4826: E[L] 28.2 [26.7174..29.6826].
    /// D keeps its own stops with a change (55.2 ± 2.9652): a stop's type, not the entry, decides which sample it joins.
    /// </summary>
    [Fact]
    [Trait("Test", "MATH-02-f3")]
    public void Flipping_the_type_of_the_last_stop_moves_the_entry_to_the_other_sample()
    {
        var h = MixedRace();
        h = h with { Entries = h.Entries.SetItem(0, Car(0, Fx.OwnClass, 30, Stops(new StopSpec(8, 20, false), new StopSpec(16, 22, false), new StopSpec(24, 45, false)))) };
        var r = StrategyCalculator.Compute(h, MixedLive(), StrategySettings.Default, default);

        Assert.True(r.Verdicts[(0, 3)].IsAnomaly);
        AssertRange(r.Entries[0]!.ExpectedStopLoss, 28.2 - Sigma1, 28.2, 28.2 + Sigma1);
        AssertRange(r.Entries[3]!.ExpectedStopLoss, 55.2 - Sigma2, 55.2, 55.2 + Sigma2);
    }

    /// <summary>
    /// Too few stops of the type keep the uncertainty (07 §9, DL-067): a class of 2 cars, one stop each, both with a
    /// change — 40 and 44. Each has &lt; 2 own stops of the type → class median 42, |dev| 2, 2 → σ̂ 2.9652:
    /// E[L] 49.2 [46.2348..52.1652], and only 2 class visits → medium, not strong.
    /// </summary>
    [Fact]
    [Trait("Test", "MATH-02-f3")]
    public void Few_stops_of_the_type_give_the_class_range_and_a_medium_strength()
    {
        var h = Fx.History(1500,
            Car(0, Fx.OwnClass, 14, Stops(new StopSpec(10, 40, true))),
            Car(1, Fx.OwnClass, 14, Stops(new StopSpec(10, 44, true)))) with { OwnEntryId = null };
        var r = StrategyCalculator.Compute(h, Live(1500, (0, 14.5, 0), (1, 14.3, 20)), StrategySettings.Default, default);
        foreach (int id in new[] { 0, 1 })
        {
            var l = r.Entries[id]!.ExpectedStopLoss;
            AssertRange(l, 49.2 - Sigma2, 49.2, 49.2 + Sigma2);
            Assert.Equal(Strength.Medium, l.Strength);
        }
    }

    /// <summary>
    /// No green stop of the type anywhere → E[S] and E[L_stop] unknown, never borrowed from the other type: H's only stop
    /// (45 s with a change) was under caution — its type is «with», but caution stops stay out of the medians; the
    /// class has only green stops without a change (C 20, 20 → 27.2 for C). H gets no E[L], not 27.2.
    /// </summary>
    [Fact]
    [Trait("Test", "MATH-02-f3")]
    public void No_stop_of_the_type_leaves_the_expected_stop_unknown()
    {
        var h = Fx.History(2000,
            Car(0, Fx.OwnClass, 18, Stops(new StopSpec(8, 20, false), new StopSpec(16, 20, false))),
            Car(1, Fx.OwnClass, 18, Stops(new StopSpec(10, 45, true, Caution: true)))) with { OwnEntryId = null };
        var r = StrategyCalculator.Compute(h, Live(2000, (0, 18.5, 0), (1, 18.3, 20)), StrategySettings.Default, default);
        AssertRange(r.Entries[0]!.ExpectedStopLoss, 27.2, 27.2, 27.2);
        Assert.False(r.Entries[1]!.ExpectedStopLoss.IsKnown);
        Assert.False(r.Entries[1]!.CurrentVisitRemainder.IsKnown);
    }

    // ================================================================== a driver change by itself changes no sample

    /// <summary>
    /// A team race where every stop is a driver change, against the identical race without any change (same laps, same
    /// S). One class, 25 laps done, stops (lap: S): A 10: 40, 20: 40; B 9: 38, 19: 42; C 11: 41, 21: 39; D 10: 40,
    /// 20: 44 with a late join (its first stint's start not seen, PartialStart — not representative, П11 а).
    /// <para>Without a change: class S̃ 40, MAD 1, σ̂ 1.4826, threshold 5 — the largest deviation is 4 (44): no anomaly;
    /// with a change every stop is ≥ 30 s: exempt. So the verdicts let the same stints through, and the type of every
    /// entry is its own type in each race. E[S] own (2 stops each): A 40 ± 0, B 40 ± 2.9652, C 40 ± 1.4826,
    /// D 42 ± 2.9652 → E[L] A 47.2, B 47.2 [44.2348..50.1652], C 47.2 [45.7174..48.6826], D 49.2 [46.2348..52.1652] —
    /// in both races.</para>
    /// <para>Relation: every strategy value of every entry is the same in both races — the change neither drops a stop
    /// or a stint from the samples nor adds one (no proof of a full refuel or of a full fuel stint); D's first stint stays
    /// out of the capacity as unobserved. Before DL-067 the race with the changes had E[L] and the net position unknown
    /// for all.</para>
    /// </summary>
    [Fact]
    [Trait("Test", "MATH-02-f3")]
    public void A_race_with_a_driver_change_at_every_stop_equals_the_same_race_without_them()
    {
        static RaceHistoryState Race(bool swap) => Fx.History(2700,
            Car(0, Fx.OwnClass, 25, Stops(new StopSpec(10, 40, swap), new StopSpec(20, 40, swap))),
            Car(1, Fx.OwnClass, 25, Stops(new StopSpec(9, 38, swap), new StopSpec(19, 42, swap))),
            Car(2, Fx.OwnClass, 25, Stops(new StopSpec(11, 41, swap), new StopSpec(21, 39, swap))),
            Car(3, Fx.OwnClass, 25, Stops(new StopSpec(10, 40, swap), new StopSpec(20, 44, swap)), firstStartUnseen: true)) with { OwnEntryId = null };
        var live = Live(2700, (0, 25.5, 0), (1, 25.3, 20), (2, 25.1, 40), (3, 24.9, 60));

        var with = StrategyCalculator.Compute(Race(true), live, StrategySettings.Default, default);
        var without = StrategyCalculator.Compute(Race(false), live, StrategySettings.Default, default);

        Assert.All(Race(true).Entries, e => Assert.All(e.Visits, v => Assert.True(PitAnomaly.HasDriverChange(v))));
        Assert.All(Race(false).Entries, e => Assert.All(e.Visits, v => Assert.False(PitAnomaly.HasDriverChange(v))));

        AssertRange(with.Entries[0]!.ExpectedStopLoss, 47.2, 47.2, 47.2);
        AssertRange(with.Entries[1]!.ExpectedStopLoss, 47.2 - Sigma2, 47.2, 47.2 + Sigma2);
        AssertRange(with.Entries[2]!.ExpectedStopLoss, 47.2 - Sigma1, 47.2, 47.2 + Sigma1);
        AssertRange(with.Entries[3]!.ExpectedStopLoss, 49.2 - Sigma2, 49.2, 49.2 + Sigma2);

        for (int id = 0; id < 4; id++)
        {
            var a = with.Entries[id]!;
            var b = without.Entries[id]!;
            Assert.True(a.NetPosition.IsKnown, $"entry {id}: net position unknown with the changes");
            Assert.True(a.StopsRemaining.IsKnown && a.StintCapacity.IsKnown, $"entry {id}: stops unknown with the changes");
            Assert.Equal(b.StopsRemaining, a.StopsRemaining);
            Assert.Equal(b.PitWindowLaps, a.PitWindowLaps);
            Assert.Equal(b.StintCapacity, a.StintCapacity);
            Assert.Equal(b.ExpectedStopLoss, a.ExpectedStopLoss);
            Assert.Equal(b.NetPosition, a.NetPosition);
            Assert.Equal(b.NetGap, a.NetGap);
            Assert.Equal(b.TypicalStationary, a.TypicalStationary);
        }

        // The fuel stints are those between the stops whatever the driver: A, B, C have 2 representative stints each
        // (10, 10 / 9, 10 / 11, 10 laps) — strong (07 §9: ≥ 2 full stints, spread ≤ 2 laps); D only its second one
        // (10 laps; the first began before it was seen) — medium, in both races.
        foreach (int id in new[] { 0, 1, 2 }) Assert.Equal(Strength.Strong, with.Entries[id]!.StintCapacity.Strength);
        Assert.Equal(Strength.Medium, with.Entries[3]!.StintCapacity.Strength);
    }
}
