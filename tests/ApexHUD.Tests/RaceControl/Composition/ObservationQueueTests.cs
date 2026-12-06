using System.Collections.Immutable;
using ApexHUD.Core.RaceControl.Composition;
using ApexHUD.Core.RaceControl.Contracts;

namespace ApexHUD.Tests.RaceControl.Composition;

/// <summary>
/// INT-02: the Pit Wall observation queue (04 §6.3, 10 §5.2). Expected priorities are the 04 §6.3 weights as literals
/// (+100, +50, +20, +30, −200) summed by hand, and the 10 §5.2 example (watchlist car on pit road 120 above a standing
/// rival 100). Own car: entry 0, class 1. All identities are synthetic.
/// </summary>
public class ObservationQueueTests
{
    private const double Now = 1000;

    /// <summary>Own entry 0 plus <paramref name="others"/>; the own car is on track.</summary>
    private static RaceHistoryState History(EntryHistory[] others, ImmutableHashSet<int>? watchlist = null,
        ImmutableDictionary<Guid, ManualObservation>? observations = null)
    {
        var all = new[] { Fx.Entry(0) }.Concat(others).ToArray();
        return Fx.History(Now, all) with
        {
            OwnEntryId = 0,
            Watchlist = watchlist ?? ImmutableHashSet<int>.Empty,
            Observations = observations ?? ImmutableDictionary<Guid, ManualObservation>.Empty,
        };
    }

    private static EntryHistory InPit(int id, int classId, double entryTime = 990, int visit = 1) =>
        Fx.Entry(id, classId) with { Visits = ImmutableList.Create(Fx.OpenVisit(visit, entryTime)) };

    private static EntryHistory InStall(int id, int classId, double entryTime = 980) =>
        Fx.Entry(id, classId) with { Visits = ImmutableList.Create(Fx.OpenVisit(1, entryTime) with { StallStart = entryTime + 15 }) };

    private static IEnumerable<ObservationCard> All(ObservationQueueView q) => q.Active.Concat(q.More);

    private static ObservationCard CardOf(ObservationQueueView q, int entryId) => All(q).Single(c => c.EntryId == entryId);

    // ================================================================ weights of 04 §6.3

    [Fact]
    public void Weight_watchlist_is_plus_100()
    {
        var q = ObservationQueue.Build(History([InPit(1, Fx.OtherClass)], watchlist: [1]), null, null, Now);
        var c = CardOf(q, 1);
        Assert.Equal(100, c.Priority);
        Assert.Equal(PriorityReasons.Watchlist, c.Reasons);
    }

    [Fact]
    public void Weight_strategic_rival_is_plus_50_on_top_of_same_class_plus_20()
    {
        // Our net P4, theirs P6 (within ±2) → +50 +20 = 70; P7 (3 away) → only +20.
        var strategy = Fx.Strategy(
            new EntryStrategy { EntryId = 0, NetPosition = Fx.Net(4) },
            new EntryStrategy { EntryId = 1, NetPosition = Fx.Net(6) },
            new EntryStrategy { EntryId = 2, NetPosition = Fx.Net(7) });
        var q = ObservationQueue.Build(History([InPit(1, Fx.OwnClass), InPit(2, Fx.OwnClass)]), null, strategy, Now);
        Assert.Equal(70, CardOf(q, 1).Priority);
        Assert.Equal(PriorityReasons.StrategicRival | PriorityReasons.SameClass, CardOf(q, 1).Reasons);
        Assert.Equal(20, CardOf(q, 2).Priority);
        Assert.Equal(PriorityReasons.SameClass, CardOf(q, 2).Reasons);
    }

    [Fact]
    public void Weight_same_class_is_plus_20_and_other_class_is_0()
    {
        var q = ObservationQueue.Build(History([InPit(1, Fx.OwnClass), InPit(2, Fx.OtherClass)]), null, null, Now);
        Assert.Equal(20, CardOf(q, 1).Priority);
        Assert.Equal(0, CardOf(q, 2).Priority);
        Assert.Equal(PriorityReasons.None, CardOf(q, 2).Reasons);
    }

    [Fact]
    public void Weight_in_stall_is_plus_30_from_history_or_from_the_live_phase()
    {
        var q = ObservationQueue.Build(History([InStall(1, Fx.OtherClass)]), null, null, Now);
        Assert.Equal(30, CardOf(q, 1).Priority);
        Assert.Equal(CardPhase.InStall, CardOf(q, 1).Phase);

        // The history has no stall yet; the live sample says the car stands in its box now.
        var live = Fx.Live(Now, (Fx.SlotOf(1), Fx.Car(LivePitPhase.InStall, visitNumber: 1)));
        var q2 = ObservationQueue.Build(History([InPit(1, Fx.OtherClass)]), live, null, Now);
        Assert.Equal(30, CardOf(q2, 1).Priority);
        Assert.Equal(PriorityReasons.InStall, CardOf(q2, 1).Reasons);
    }

    [Fact]
    public void Weight_already_marked_is_minus_200_and_a_retracted_mark_does_not_count()
    {
        Guid m = new("00000000-0000-0000-0000-0000000000b1"), r = new("00000000-0000-0000-0000-0000000000b2");
        var e1 = Fx.Entry(1, Fx.OtherClass) with { Visits = ImmutableList.Create(Fx.OpenVisit(1, 990) with { ObservationIds = ImmutableList.Create(m) }) };
        var e2 = Fx.Entry(2, Fx.OtherClass) with { Visits = ImmutableList.Create(Fx.OpenVisit(1, 990) with { ObservationIds = ImmutableList.Create(r) }) };
        var obs = ImmutableDictionary<Guid, ManualObservation>.Empty
            .Add(m, Fx.Mark(m, 1, 1, ObservationKindSet.JackedUp))
            .Add(r, Fx.Mark(r, 2, 1, ObservationKindSet.FourTyres, retracted: true));
        var q = ObservationQueue.Build(History([e1, e2], observations: obs), null, null, Now);
        Assert.Equal(-200, CardOf(q, 1).Priority);
        Assert.True(CardOf(q, 1).HasObservation);
        Assert.Equal(0, CardOf(q, 2).Priority);
        Assert.False(CardOf(q, 2).HasObservation);
    }

    [Fact]
    public void All_weights_sum_watchlisted_rival_in_stall_already_marked()
    {
        // 100 + 50 + 20 + 30 − 200 = 0.
        Guid m = new("00000000-0000-0000-0000-0000000000c1");
        var e1 = Fx.Entry(1, Fx.OwnClass) with
        {
            Visits = ImmutableList.Create(Fx.OpenVisit(1, 980) with { StallStart = 995, ObservationIds = ImmutableList.Create(m) }),
        };
        var strategy = Fx.Strategy(new EntryStrategy { EntryId = 0, NetPosition = Fx.Net(3) }, new EntryStrategy { EntryId = 1, NetPosition = Fx.Net(1) });
        var q = ObservationQueue.Build(History([e1], watchlist: [1],
            observations: ImmutableDictionary<Guid, ManualObservation>.Empty.Add(m, Fx.Mark(m, 1, 1, ObservationKindSet.RefuelSeen))), null, strategy, Now);
        var c = CardOf(q, 1);
        Assert.Equal(0, c.Priority);
        Assert.Equal(PriorityReasons.Watchlist | PriorityReasons.StrategicRival | PriorityReasons.SameClass
            | PriorityReasons.InStall | PriorityReasons.AlreadyMarked, c.Reasons);
        Assert.Equal(0, ObservationQueue.PriorityOf(c.Reasons));
    }

    [Fact]
    public void Example_of_10_5_2_watchlist_on_pit_road_120_is_above_standing_rival_100()
    {
        var strategy = Fx.Strategy(new EntryStrategy { EntryId = 0, NetPosition = Fx.Net(5) }, new EntryStrategy { EntryId = 2, NetPosition = Fx.Net(4) });
        var q = ObservationQueue.Build(History([InPit(1, Fx.OwnClass, entryTime: 995), InStall(2, Fx.OwnClass, entryTime: 960)], watchlist: [1]),
            null, strategy, Now);
        Assert.Equal(new[] { 1, 2 }, q.Active.Select(c => c.EntryId));
        Assert.Equal(120, q.Active[0].Priority);
        Assert.Equal(100, q.Active[1].Priority);
    }

    [Fact]
    public void Missing_strategy_gives_no_rival_weight()
    {
        var q = ObservationQueue.Build(History([InPit(1, Fx.OwnClass)]), null, null, Now);
        Assert.Equal(PriorityReasons.SameClass, CardOf(q, 1).Reasons);
    }

    [Fact]
    public void Own_car_card_gets_no_class_or_rival_weight()
    {
        var own = Fx.Entry(0) with { Visits = ImmutableList.Create(Fx.OpenVisit(1, 990)) };
        var history = Fx.History(Now, own) with { OwnEntryId = 0 };
        var strategy = Fx.Strategy(new EntryStrategy { EntryId = 0, NetPosition = Fx.Net(1) });
        var c = Assert.Single(ObservationQueue.Build(history, null, strategy, Now).Active);
        Assert.Equal(0, c.Priority);
    }

    // ================================================================ three active, "ещё N", class filter

    [Fact]
    public void At_most_three_active_cards_the_rest_counted_as_more()
    {
        // Priorities: 1 → 100 (watchlist, other class), 2 → 20, 3 → 30 (stall, other class), 4 → 0, 5 → 0 (later entry).
        var q = ObservationQueue.Build(History(
            [InPit(1, Fx.OtherClass), InPit(2, Fx.OwnClass), InStall(3, Fx.OtherClass), InPit(4, Fx.OtherClass, entryTime: 990), InPit(5, Fx.OtherClass, entryTime: 995)],
            watchlist: [1]), null, null, Now);
        Assert.Equal(3, q.Active.Length);
        Assert.Equal(new[] { 1, 3, 2 }, q.Active.Select(c => c.EntryId));
        Assert.Equal(new[] { 100, 30, 20 }, q.Active.Select(c => c.Priority));
        Assert.Equal(2, q.MoreCount);
        Assert.Equal(new[] { 4, 5 }, q.More.Select(c => c.EntryId)); // equal priority: earlier pit entry first
    }

    [Fact]
    public void Cards_outside_the_class_filter_are_never_active_and_listed_last()
    {
        var q = ObservationQueue.Build(History([InPit(1, Fx.OtherClass), InPit(2, Fx.OwnClass)], watchlist: [1]), null, null, Now,
            classFilter: new HashSet<int> { Fx.OwnClass });
        Assert.Equal(new[] { 2 }, q.Active.Select(c => c.EntryId));
        var outside = Assert.Single(q.More);
        Assert.Equal(1, outside.EntryId);
        Assert.True(outside.OutsideClassFilter);
        Assert.Equal(100, outside.Priority);
        Assert.Equal(1, q.MoreCount);
    }

    // ================================================================ lifetime of a card

    [Fact]
    public void Card_closes_60_s_after_the_exit_and_stays_in_recently_closed_for_5_minutes()
    {
        var en = Fx.Entry(1, Fx.OtherClass) with { Visits = ImmutableList.Create(Fx.DoneVisit(1, 900, 1000, 10)) };
        var history = History([en]);

        var at1059 = ObservationQueue.Build(history, null, null, 1059);
        var c = Assert.Single(at1059.Active);
        Assert.Equal(CardPhase.Closed, c.Phase);
        Assert.Equal(1060, c.ClosesAt);
        Assert.Empty(at1059.RecentlyClosed);

        var at1061 = ObservationQueue.Build(history, null, null, 1061);
        Assert.Empty(at1061.Active);
        Assert.Equal(1, Assert.Single(at1061.RecentlyClosed).EntryId);

        var at1301 = ObservationQueue.Build(history, null, null, 1301);
        Assert.Empty(at1301.Active);
        Assert.Empty(at1301.RecentlyClosed);
    }

    [Fact]
    public void Visit_with_end_unknown_gets_no_card()
    {
        var en = Fx.Entry(1, Fx.OtherClass) with { Visits = ImmutableList.Create(Fx.OpenVisit(1, 990) with { End = VisitEnd.EndUnknown }) };
        var q = ObservationQueue.Build(History([en]), null, null, Now);
        Assert.Empty(q.Active);
        Assert.Empty(q.More);
    }

    [Fact]
    public void Open_visit_overtaken_by_a_gap_is_shown_only_while_live_confirms_it()
    {
        // 06 §14.4: the visit opened before a 7 h gap; without live confirmation it is not a current card.
        var en = Fx.Entry(1, Fx.OtherClass) with { Visits = ImmutableList.Create(Fx.OpenVisit(1, 14350)) };
        var history = History([en]) with
        {
            LastSessionTime = 39850,
            Gaps = ImmutableList.Create(new GapPeriod(GapReason.ProcessRestart, 14400, 39600, 0, 0, 0, 1, 90)),
        };
        Assert.Empty(ObservationQueue.Build(history, null, null, 39850).Active);

        var onTrack = Fx.Live(39850, (Fx.SlotOf(1), Fx.Car(LivePitPhase.OnTrack)));
        Assert.Empty(ObservationQueue.Build(history, onTrack, null, 39850).Active);

        var inPit = Fx.Live(39850, (Fx.SlotOf(1), Fx.Car(LivePitPhase.PitLane, visitNumber: 1)));
        var c = Assert.Single(ObservationQueue.Build(history, inPit, null, 39850).Active);
        Assert.Equal(CardPhase.PitLane, c.Phase);
    }

    [Fact]
    public void Composer_frame_carries_the_queue_with_its_class_filter()
    {
        var composer = new RaceControlComposer { ClassFilter = new HashSet<int> { Fx.OwnClass } };
        var frame = composer.Compose(Fx.Live(Now), History([InPit(1, Fx.OtherClass), InPit(2, Fx.OwnClass)]), null);
        Assert.Equal(new[] { 2 }, frame.Queue.Active.Select(c => c.EntryId));
        Assert.True(Assert.Single(frame.Queue.More).OutsideClassFilter);
    }
}
