using System.Collections.Immutable;
using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.RaceControl.History.Reducers;

namespace ApexHUD.Core.RaceControl.Composition;

/// <summary>
/// Pit Wall observation queue (04 §6.3, 10 §5.2): one card per pit visit, ordered by the sum of the 04 §6.3 weights;
/// at most three active cards, the rest counted as "ещё N". Built from the history and the live sample on every
/// composer frame, so it keeps no state of its own (a restored history gives the same queue).
/// <list type="bullet">
/// <item>A card appears when the car enters pit road (an open visit) and closes 60 s after the exit; closed cards stay
/// in <see cref="ObservationQueueView.RecentlyClosed"/> for 5 minutes after the exit (10 §5.1).</item>
/// <item>A visit that ended "end unknown" (05 §3.3) gets no card. An open visit that a history gap has overtaken gets a
/// card only while the live sample still shows the car on pit road: the queue never shows a stale visit as current.</item>
/// <item>Cards outside the class filter are never active; they are listed after the others in
/// <see cref="ObservationQueueView.More"/> with <see cref="ObservationCard.OutsideClassFilter"/> (10 §5.2).</item>
/// <item>Order: priority, then the earlier pit entry, then EntryId and visit number — deterministic.</item>
/// </list>
/// </summary>
public static class ObservationQueue
{
    /// <summary>Watchlist (04 §6.3).</summary>
    public const int WatchlistWeight = 100;
    /// <summary>Strategic rival: same class and net position within ±2 of ours (04 §6.3).</summary>
    public const int StrategicRivalWeight = 50;
    /// <summary>Same class (04 §6.3).</summary>
    public const int SameClassWeight = 20;
    /// <summary>The car is in its stall now (04 §6.3).</summary>
    public const int InStallWeight = 30;
    /// <summary>The visit already has a mark (04 §6.3).</summary>
    public const int AlreadyMarkedWeight = -200;

    /// <summary>"Чистая позиция в пределах ±2 от нашей" (04 §6.3).</summary>
    public const int RivalNetPositionWindow = 2;
    /// <summary>The card closes 60 s after the exit (04 §6.3).</summary>
    public const double CloseAfterExitSeconds = 60.0;
    /// <summary>"Закрытые за 5 мин" (10 §5.1).</summary>
    public const double RecentlyClosedSeconds = 300.0;

    /// <summary>Sum of the 04 §6.3 weights of <paramref name="reasons"/>.</summary>
    public static int PriorityOf(PriorityReasons reasons)
    {
        int p = 0;
        if ((reasons & PriorityReasons.Watchlist) != 0) p += WatchlistWeight;
        if ((reasons & PriorityReasons.StrategicRival) != 0) p += StrategicRivalWeight;
        if ((reasons & PriorityReasons.SameClass) != 0) p += SameClassWeight;
        if ((reasons & PriorityReasons.InStall) != 0) p += InStallWeight;
        if ((reasons & PriorityReasons.AlreadyMarked) != 0) p += AlreadyMarkedWeight;
        return p;
    }

    /// <summary>
    /// The queue at <paramref name="sessionTime"/>. <paramref name="strategy"/> may be missing (no strategic-rival weight
    /// then); <paramref name="live"/> may be missing (phases from the history only).
    /// </summary>
    /// <param name="classFilter">Class ids shown by the window; null = all classes.</param>
    public static ObservationQueueView Build(RaceHistoryState history, LiveRaceSample? live, StrategySnapshot? strategy,
        double sessionTime, IReadOnlySet<int>? classFilter = null)
    {
        ArgumentNullException.ThrowIfNull(history);
        if (!double.IsFinite(sessionTime) || history.Entries.IsEmpty) return ObservationQueueView.Empty;

        int[] carIdxByEntry = CarIdxByEntry(history);
        int? own = history.OwnEntryId;
        int ownClass = own is int o && history.EntryAt(o) is { } ownEntry ? ownEntry.Identity.ClassId : -1;
        double ownNet = own is int o2 ? NetMid(strategy, o2) : double.NaN;

        var open = new List<ObservationCard>();
        var closed = new List<ObservationCard>();
        foreach (var en in history.Entries)
        {
            if (en.Visits.IsEmpty || en.Status == EntryStatus.Left) continue;
            int carIdx = en.EntryId >= 0 && en.EntryId < carIdxByEntry.Length ? carIdxByEntry[en.EntryId] : -1;
            LiveCarSample? car = live != null && carIdx >= 0 ? live.CarAt(carIdx) : null;

            // Only the last visit can be open; completed ones are looked at from the end while they are recent.
            for (int i = en.Visits.Count - 1; i >= 0; i--)
            {
                var v = en.Visits[i];
                if (v.End == VisitEnd.Open)
                {
                    if (i != en.Visits.Count - 1) continue;
                    CardPhase? phase = OpenPhase(history, v, car, sessionTime);
                    if (phase is CardPhase p) open.Add(Card(history, en, v, p, double.NaN, own, ownClass, ownNet, strategy, classFilter));
                    continue;
                }
                if (v.End != VisitEnd.Completed || !double.IsFinite(v.ExitTime)) continue;
                double since = sessionTime - v.ExitTime;
                if (since < 0) continue;
                if (since > RecentlyClosedSeconds) break; // older visits are older still
                var card = Card(history, en, v, CardPhase.Closed, v.ExitTime + CloseAfterExitSeconds, own, ownClass, ownNet, strategy, classFilter);
                if (since < CloseAfterExitSeconds) open.Add(card);
                else closed.Add(card);
            }
        }

        open.Sort(CompareCards);
        closed.Sort((a, b) =>
        {
            int c = b.ExitTime.CompareTo(a.ExitTime);
            return c != 0 ? c : CompareKeys(a, b);
        });

        var active = ImmutableArray.CreateBuilder<ObservationCard>(ObservationQueueView.MaxActiveCards);
        var more = ImmutableArray.CreateBuilder<ObservationCard>();
        foreach (var c in open)
        {
            if (c.OutsideClassFilter) continue;
            if (active.Count < ObservationQueueView.MaxActiveCards) active.Add(c);
            else more.Add(c);
        }
        foreach (var c in open)
            if (c.OutsideClassFilter) more.Add(c);

        return new ObservationQueueView
        {
            Active = active.ToImmutable(),
            More = more.ToImmutable(),
            RecentlyClosed = closed.ToImmutableArray(),
        };
    }

    /// <summary>Current CarIdx of every entry, −1 when it holds no slot (inverse of <see cref="RaceHistoryState.EntryIdByCarIdx"/>).</summary>
    internal static int[] CarIdxByEntry(RaceHistoryState history)
    {
        var map = new int[history.Entries.Length];
        Array.Fill(map, -1);
        var slots = history.EntryIdByCarIdx;
        for (int carIdx = 0; carIdx < slots.Length; carIdx++)
        {
            int id = slots[carIdx];
            if (id >= 0 && id < map.Length) map[id] = carIdx;
        }
        return map;
    }

    /// <summary>True when the visit has at least one mark that is not retracted (04 §6.3 "отметка по визиту уже есть").</summary>
    internal static bool HasActiveObservation(RaceHistoryState history, PitVisit v)
    {
        foreach (var id in v.ObservationIds)
            if (history.Observations.TryGetValue(id, out var o) && !o.Retracted) return true;
        return false;
    }

    private static double NetMid(StrategySnapshot? strategy, int entryId)
    {
        var es = strategy?.EntryAt(entryId);
        return es != null && es.EntryId == entryId && es.NetPosition.IsKnown ? es.NetPosition.Mid : double.NaN;
    }

    /// <summary>
    /// Phase of an open visit: the live sample when it shows this visit on pit road (measured now), otherwise the
    /// history's stall marks. Null when a history gap overtook the visit and the live sample does not confirm it.
    /// </summary>
    private static CardPhase? OpenPhase(RaceHistoryState history, PitVisit v, LiveCarSample? car, double now)
    {
        if (car is { } c && c.Freshness != Freshness.Lost && c.VisitNumber == v.VisitNumber)
        {
            switch (c.PitPhase)
            {
                case LivePitPhase.PitLane: return CardPhase.PitLane;
                case LivePitPhase.InStall: return CardPhase.InStall;
                case LivePitPhase.PitExit: return CardPhase.PitExit;
            }
        }
        double since = double.IsFinite(v.EntryTime) ? v.EntryTime : double.NaN;
        if (GapReducer.GapDuring(history, since, now)) return null;
        if (double.IsFinite(v.StallStart) && !double.IsFinite(v.StallEnd)) return CardPhase.InStall;
        if (double.IsFinite(v.StallEnd)) return CardPhase.PitExit;
        return CardPhase.PitLane;
    }

    private static ObservationCard Card(RaceHistoryState history, EntryHistory en, PitVisit v, CardPhase phase, double closesAt,
        int? own, int ownClass, double ownNet, StrategySnapshot? strategy, IReadOnlySet<int>? classFilter)
    {
        var reasons = PriorityReasons.None;
        if (history.Watchlist.Contains(en.EntryId)) reasons |= PriorityReasons.Watchlist;
        int classId = en.Identity.ClassId;
        bool isOwn = own == en.EntryId;
        if (!isOwn && ownClass >= 0 && classId == ownClass)
        {
            reasons |= PriorityReasons.SameClass;
            double net = NetMid(strategy, en.EntryId);
            if (double.IsFinite(net) && double.IsFinite(ownNet) && Math.Abs(net - ownNet) <= RivalNetPositionWindow)
                reasons |= PriorityReasons.StrategicRival;
        }
        if (phase == CardPhase.InStall) reasons |= PriorityReasons.InStall;
        bool marked = HasActiveObservation(history, v);
        if (marked) reasons |= PriorityReasons.AlreadyMarked;

        return new ObservationCard
        {
            EntryId = en.EntryId,
            VisitNumber = v.VisitNumber,
            Phase = phase,
            EntryTime = v.EntryTime,
            StallStart = v.StallStart,
            ExitTime = v.ExitTime,
            ClosesAt = closesAt,
            Priority = PriorityOf(reasons),
            Reasons = reasons,
            HasObservation = marked,
            OutsideClassFilter = classFilter != null && !classFilter.Contains(classId),
        };
    }

    private static int CompareCards(ObservationCard a, ObservationCard b)
    {
        int c = b.Priority.CompareTo(a.Priority);
        if (c != 0) return c;
        // NaN entry time (visit began before the timeline) sorts first: it has waited longest.
        c = (double.IsNaN(a.EntryTime) ? double.NegativeInfinity : a.EntryTime)
            .CompareTo(double.IsNaN(b.EntryTime) ? double.NegativeInfinity : b.EntryTime);
        return c != 0 ? c : CompareKeys(a, b);
    }

    private static int CompareKeys(ObservationCard a, ObservationCard b)
    {
        int c = a.EntryId.CompareTo(b.EntryId);
        return c != 0 ? c : a.VisitNumber.CompareTo(b.VisitNumber);
    }
}
