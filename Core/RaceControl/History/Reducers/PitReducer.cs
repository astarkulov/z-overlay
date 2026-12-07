using System.Collections.Immutable;
using ApexHUD.Core.RaceControl.Contracts;

namespace ApexHUD.Core.RaceControl.History.Reducers;

/// <summary>
/// Pit visits (06 §5.1 <c>PitVisit</c>, 07 §4) from <c>PitEntered → PitStallReached → PitStallLeft → PitExited →
/// PitVisitCompleted</c>. Visit numbers and thresholds are PitStateTracker's (07 §4.1); nothing is re-detected here.
/// <list type="bullet">
/// <item>Natural key (EntryId, visit) per kind: a transition already in the visit is a duplicate.</item>
/// <item>Entry of visit k ends stint k; the exit (or the summary when the exit was lost) opens stint k+1 (05 §6.2).</item>
/// <item>A transition of a visit whose entry was not seen (gap) creates the visit with <see cref="EventQuality.Partial"/>
/// and ends the stint with "end unknown".</item>
/// <item>A car on pit road or in the box at a gap boundary (05 §7.3, DL-027; any gap length, the Λ_min threshold of
/// <see cref="GapReducer"/> does not apply): a visit open at the gap start is marked <see cref="EventQuality.AfterGap"/>;
/// an entry found after a gap (Partial, or AfterGap at the gap end) is a visit with an unknown start — the stint before
/// ends at it with "end unknown"; an exit reported at the gap end is an unknown end — the visit is Partial and the
/// stint after it is <see cref="CoverageFlags.PartialStart"/>. Times are the first moments seen after the gap; such a
/// visit has no Λ. Service in the gap stays unknown; the visit kind is the extractor's (Unknown for these).</item>
/// <item>Own car service (<c>RefuelObserved</c>, <c>OwnPitServiceObserved</c>) goes to <see cref="EntryHistory.PitServices"/>.</item>
/// <item>Status InPit / Running / Garage follows the visit, except after the finish: a pit or garage visit of a finished
/// entry keeps <see cref="EntryStatus.Finished"/> (LT-28, DL-051, <see cref="FlagReducer.Keep"/>).</item>
/// </list>
/// </summary>
internal static class PitReducer
{
    public static bool IsOpen(PitVisit v) => v.End == VisitEnd.Open;

    public static int VisitIndex(EntryHistory en, int visitNumber)
    {
        var visits = en.Visits;
        for (int i = visits.Count - 1; i >= 0; i--)
            if (visits[i].VisitNumber == visitNumber) return i;
        return -1;
    }

    public static int OpenVisitIndex(EntryHistory en)
    {
        var visits = en.Visits;
        for (int i = visits.Count - 1; i >= 0; i--)
            if (IsOpen(visits[i])) return i;
        return -1;
    }

    public static RaceHistoryState? PitEntered(RaceHistoryState s, in RaceEvent e)
    {
        var h = e.Header;
        var en = ReducerCommon.EntryOf(s, in h);
        if (en is null) return s;
        var p = e.PayloadAs<PitTransitionPayload>();
        if (p.VisitNumber <= 0) return s;
        if (VisitIndex(en, p.VisitNumber) >= 0) return null;

        double t = h.SessionTime;
        // Entry not seen (05 §7.3, DL-027): the car was found on pit road after a gap — the extractor marks it Partial,
        // or reports it AfterGap at the gap end. Its time is the first moment seen in the pits; the stint before ends at
        // this visit with an unknown end, whatever the gap length (the Λ_min threshold does not apply).
        double gapEnd = GapReducer.GapEndAt(s, h.Quality, t);
        bool unseen = (h.Quality & EventQuality.Partial) != 0 || !double.IsNaN(gapEnd);
        en = CloseOpenVisitUnknown(en);
        var visit = new PitVisit
        {
            VisitNumber = p.VisitNumber,
            EntryTime = t,
            EntryLap = p.Lap,
            EntryLapPct = p.LapDistPct,
            Kind = VisitKind.Unknown,
            Quality = unseen ? h.Quality | EventQuality.AfterGap | EventQuality.Partial : h.Quality,
            End = VisitEnd.Open,
            UnderCaution = FlagReducer.CautionAt(s, t),
            DriverBefore = en.CurrentDriverId,
        };
        en = unseen ? StintReducer.CloseAtUnseenEntry(en, p.VisitNumber, gapEnd) : StintReducer.CloseAtVisit(en, p.VisitNumber, t, p.Lap);
        en = en with { Visits = Insert(en.Visits, visit), Status = FlagReducer.Keep(en.Status, EntryStatus.InPit) };
        s = ReducerCommon.Put(s, en, t);
        return ReducerCommon.Log(s, in h, en.EntryId, p.VisitNumber);
    }

    public static RaceHistoryState? PitStallReached(RaceHistoryState s, in RaceEvent e)
    {
        var h = e.Header;
        var en = ReducerCommon.EntryOf(s, in h);
        if (en is null) return s;
        var p = e.PayloadAs<PitTransitionPayload>();
        if (p.VisitNumber <= 0) return s;
        int i = VisitIndex(en, p.VisitNumber);
        if (i >= 0 && !double.IsNaN(en.Visits[i].StallStart)) return null;
        (en, i) = Ensure(s, en, p.VisitNumber, i, in h);

        var v = en.Visits[i];
        en = en with { Visits = en.Visits.SetItem(i, v with { StallStart = h.SessionTime, Stall = p.Stall }) };
        return ReducerCommon.Put(s, en, h.SessionTime);
    }

    public static RaceHistoryState? PitStallLeft(RaceHistoryState s, in RaceEvent e)
    {
        var h = e.Header;
        var en = ReducerCommon.EntryOf(s, in h);
        if (en is null) return s;
        var p = e.PayloadAs<PitTransitionPayload>();
        if (p.VisitNumber <= 0) return s;
        int i = VisitIndex(en, p.VisitNumber);
        if (i >= 0 && !double.IsNaN(en.Visits[i].StallEnd)) return null;
        (en, i) = Ensure(s, en, p.VisitNumber, i, in h);

        var v = en.Visits[i];
        double t = h.SessionTime;
        double stationary = double.IsFinite(p.StationarySeconds) ? p.StationarySeconds
            : double.IsFinite(v.StallStart) ? t - v.StallStart : double.NaN;
        en = en with
        {
            Visits = en.Visits.SetItem(i, v with
            {
                StallEnd = t,
                StationarySeconds = stationary,
                Stall = v.Stall != StallDetection.Unknown ? v.Stall : p.Stall,
            }),
        };
        return ReducerCommon.Put(s, en, t);
    }

    public static RaceHistoryState? PitExited(RaceHistoryState s, in RaceEvent e)
    {
        var h = e.Header;
        var en = ReducerCommon.EntryOf(s, in h);
        if (en is null) return s;
        var p = e.PayloadAs<PitTransitionPayload>();
        if (p.VisitNumber <= 0) return s;
        int i = VisitIndex(en, p.VisitNumber);
        if (i >= 0 && !double.IsNaN(en.Visits[i].ExitTime)) return null;
        (en, i) = Ensure(s, en, p.VisitNumber, i, in h);

        double t = h.SessionTime;
        var v = en.Visits[i];
        // Exit not seen (05 §7.3, DL-027): reported at the end of a gap, so it happened somewhere in it. The time is the
        // first moment seen on the track; the visit is Partial and the stint after it starts unseen (PartialStart).
        bool exitUnseen = !double.IsNaN(GapReducer.GapEndAt(s, h.Quality, t));
        // Λ only when the whole lane was observed: not across a gap of the visit (PitStateTracker does the same).
        bool laneSeen = ((v.Quality | h.Quality) & (EventQuality.AfterGap | EventQuality.Partial)) == 0;
        v = v with
        {
            ExitTime = t,
            ExitLap = p.Lap,
            ExitLapPct = p.LapDistPct,
            ReferencePassSeconds = double.IsFinite(p.ReferencePassSeconds) ? p.ReferencePassSeconds : v.ReferencePassSeconds,
            LaneSeconds = double.IsFinite(v.EntryTime) && laneSeen ? t - v.EntryTime : v.LaneSeconds,
            DriverAfter = v.DriverAfter >= 0 ? v.DriverAfter : en.CurrentDriverId,
            UnderCaution = v.UnderCaution || FlagReducer.CautionDuring(s, v.EntryTime, t),
            Quality = exitUnseen ? v.Quality | EventQuality.AfterGap | EventQuality.Partial : v.Quality,
        };
        en = en with { Visits = en.Visits.SetItem(i, v), Status = FlagReducer.Keep(en.Status, EntryStatus.Running) };
        en = OpenStintAfter(en, v, exitUnseen);
        s = ReducerCommon.Put(s, en, t);
        return ReducerCommon.Log(s, in h, en.EntryId, p.VisitNumber);
    }

    public static RaceHistoryState? PitVisitCompleted(RaceHistoryState s, in RaceEvent e)
    {
        var h = e.Header;
        var en = ReducerCommon.EntryOf(s, in h);
        if (en is null) return s;
        var p = e.PayloadAs<PitVisitCompletedPayload>();
        if (p.VisitNumber <= 0) return s;
        int i = VisitIndex(en, p.VisitNumber);
        if (i >= 0 && en.Visits[i].End == VisitEnd.Completed) return null;
        (en, i) = Ensure(s, en, p.VisitNumber, i, in h);

        var v = en.Visits[i];
        double exitTime = Pick(p.ExitTime, v.ExitTime);
        // The exit (lost or not) at the end of a gap was not seen; a summary of a visit across a gap has no Λ (05 §7.3).
        bool exitUnseen = !double.IsNaN(GapReducer.GapEndAt(s, h.Quality, exitTime));
        bool laneUnknown = exitUnseen || (h.Quality & (EventQuality.AfterGap | EventQuality.Partial)) != 0;
        v = v with
        {
            EntryTime = Pick(p.EntryTime, v.EntryTime),
            EntryLapPct = Pick(p.EntryLapPct, v.EntryLapPct),
            EntryLap = v.EntryLap >= 0 ? v.EntryLap : p.EntryLap,
            StallStart = Pick(p.StallStart, v.StallStart),
            StallEnd = Pick(p.StallEnd, v.StallEnd),
            ExitTime = exitTime,
            ExitLapPct = Pick(p.ExitLapPct, v.ExitLapPct),
            ExitLap = v.ExitLap >= 0 ? v.ExitLap : p.ExitLap,
            LaneSeconds = laneUnknown ? double.NaN : Pick(p.LaneSeconds, v.LaneSeconds),
            StationarySeconds = Pick(p.StationarySeconds, v.StationarySeconds),
            ReferencePassSeconds = Pick(p.ReferencePassSeconds, v.ReferencePassSeconds),
            LaneLossSeconds = laneUnknown ? double.NaN : Pick(p.LaneLossSeconds, v.LaneLossSeconds),
            Kind = p.Kind,
            Stall = p.Stall != StallDetection.Unknown ? p.Stall : v.Stall,
            Quality = v.Quality | h.Quality | (exitUnseen ? EventQuality.AfterGap | EventQuality.Partial : EventQuality.None),
            End = VisitEnd.Completed,
            DriverAfter = v.DriverAfter >= 0 ? v.DriverAfter : en.CurrentDriverId,
        };
        v = v with { UnderCaution = v.UnderCaution || FlagReducer.CautionDuring(s, v.EntryTime, v.ExitTime) };

        var status = p.Kind == VisitKind.Garage ? EntryStatus.Garage
            : en.Status == EntryStatus.InPit ? EntryStatus.Running : en.Status;
        en = en with { Visits = en.Visits.SetItem(i, v), Status = FlagReducer.Keep(en.Status, status) };
        // The exit itself may have been lost: the summary still starts the next stint.
        en = OpenStintAfter(en, v, exitUnseen);
        s = ReducerCommon.Put(s, en, h.SessionTime);
        return ReducerCommon.Log(s, in h, en.EntryId, p.VisitNumber);
    }

    public static RaceHistoryState? RefuelObserved(RaceHistoryState s, in RaceEvent e)
    {
        var h = e.Header;
        var en = ReducerCommon.EntryOf(s, in h);
        if (en is null) return s;
        var p = e.PayloadAs<RefuelObservedPayload>();
        int i = ServiceIndex(en, p.VisitNumber);
        if (i >= 0 && en.PitServices[i].Refuel is not null) return null;
        var obs = i >= 0 ? en.PitServices[i] with { Refuel = p } : new PitServiceObservation { VisitNumber = p.VisitNumber, Refuel = p };
        en = en with { PitServices = i >= 0 ? en.PitServices.SetItem(i, obs) : en.PitServices.Add(obs) };
        return ReducerCommon.Put(s, en, h.SessionTime);
    }

    public static RaceHistoryState? OwnPitServiceObserved(RaceHistoryState s, in RaceEvent e)
    {
        var h = e.Header;
        var en = ReducerCommon.EntryOf(s, in h);
        if (en is null) return s;
        var p = e.PayloadAs<OwnPitServicePayload>();
        int i = ServiceIndex(en, p.VisitNumber);
        if (i >= 0 && en.PitServices[i].Service is not null) return null;
        var obs = i >= 0 ? en.PitServices[i] with { Service = p } : new PitServiceObservation { VisitNumber = p.VisitNumber, Service = p };
        en = en with { PitServices = i >= 0 ? en.PitServices.SetItem(i, obs) : en.PitServices.Add(obs) };

        // Service time = PitstopActive duration, own car only (07 §4.2); only when the field was available (LV-02…LV-04).
        int v = VisitIndex(en, p.VisitNumber);
        if (v >= 0 && (p.Available & ServiceFields.ServiceTime) != 0 && double.IsFinite(p.ServiceSeconds))
            en = en with { Visits = en.Visits.SetItem(v, en.Visits[v] with { ServiceSeconds = p.ServiceSeconds }) };
        return ReducerCommon.Put(s, en, h.SessionTime);
    }

    // ------------------------------------------------------------------ helpers

    /// <summary>Closes the open visit with "end unknown" (05 §3.3; also a new visit while one is still open).</summary>
    public static EntryHistory CloseOpenVisitUnknown(EntryHistory en)
    {
        int i = OpenVisitIndex(en);
        if (i < 0) return en;
        var v = en.Visits[i];
        return en with { Visits = en.Visits.SetItem(i, v with { End = VisitEnd.EndUnknown, Quality = v.Quality | EventQuality.Partial }) };
    }

    /// <summary>PitIn / PitOut flags of a lap whose window is (<paramref name="lo"/>, <paramref name="hi"/>].</summary>
    public static LapFlags PitFlags(EntryHistory en, double lo, double hi)
    {
        var flags = LapFlags.None;
        var visits = en.Visits;
        for (int i = visits.Count - 1; i >= 0; i--)
        {
            var v = visits[i];
            if (In(v.EntryTime, lo, hi)) flags |= LapFlags.PitIn;
            if (In(v.ExitTime, lo, hi)) flags |= LapFlags.PitOut;
            // A visit still open at the crossing that began before the lap: the whole lap was in the pit lane.
            if (IsOpen(v) && double.IsNaN(v.ExitTime) && double.IsFinite(v.EntryTime) && v.EntryTime <= hi) flags |= LapFlags.PitIn;
            double before = double.IsFinite(v.ExitTime) ? v.ExitTime : v.EntryTime;
            if (double.IsFinite(before) && double.IsFinite(lo) && before <= lo && !IsOpen(v)) break;
        }
        return flags;
    }

    private static bool In(double t, double lo, double hi) =>
        double.IsFinite(t) && t <= hi && (double.IsNaN(lo) || t > lo);

    /// <summary>The visit, created as partial (entry not seen) when the earlier transitions were lost.</summary>
    private static (EntryHistory, int) Ensure(RaceHistoryState s, EntryHistory en, int visitNumber, int index, in RaceEventHeader h)
    {
        if (index >= 0) return (en, index);
        en = CloseOpenVisitUnknown(en);
        var visit = new PitVisit
        {
            VisitNumber = visitNumber,
            Kind = VisitKind.Unknown,
            Quality = h.Quality | EventQuality.Partial,
            End = VisitEnd.Open,
            UnderCaution = FlagReducer.CautionAt(s, h.SessionTime),
            DriverBefore = en.CurrentDriverId,
        };
        en = StintReducer.CloseAtVisit(en, visitNumber, double.NaN, -1);
        en = en with { Visits = Insert(en.Visits, visit), Status = FlagReducer.Keep(en.Status, EntryStatus.InPit) };
        return (en, VisitIndex(en, visitNumber));
    }

    /// <summary>
    /// Opens the stint that starts at the exit of <paramref name="v"/>, unless it is open already; with
    /// <paramref name="exitUnseen"/> its start was not seen (<see cref="CoverageFlags.PartialStart"/>).
    /// </summary>
    private static EntryHistory OpenStintAfter(EntryHistory en, PitVisit v, bool exitUnseen)
    {
        var stints = en.Stints;
        for (int i = stints.Count - 1; i >= 0; i--)
            if (stints[i].StartVisit == v.VisitNumber) return en;
        if (StintReducer.OpenIndex(en) >= 0) return en;
        return StintReducer.Open(en, v.VisitNumber, v.ExitTime, v.ExitLap, exitUnseen ? CoverageFlags.PartialStart : CoverageFlags.Full);
    }

    /// <summary>
    /// A gap began while this visit was open (the car was on pit road or in the box): what happened in it — service, a
    /// stop, the exit — is unknown, so the visit is <see cref="EventQuality.AfterGap"/> (05 §7.3, DL-027).
    /// </summary>
    public static EntryHistory MarkOpenVisitAfterGap(EntryHistory en)
    {
        int i = OpenVisitIndex(en);
        if (i < 0 || (en.Visits[i].Quality & EventQuality.AfterGap) != 0) return en;
        return en with { Visits = en.Visits.SetItem(i, en.Visits[i] with { Quality = en.Visits[i].Quality | EventQuality.AfterGap }) };
    }

    private static ImmutableList<PitVisit> Insert(ImmutableList<PitVisit> visits, PitVisit v)
    {
        int i = visits.Count;
        while (i > 0 && visits[i - 1].VisitNumber > v.VisitNumber) i--;
        return visits.Insert(i, v);
    }

    private static int ServiceIndex(EntryHistory en, int visitNumber)
    {
        var list = en.PitServices;
        for (int i = list.Count - 1; i >= 0; i--)
            if (list[i].VisitNumber == visitNumber) return i;
        return -1;
    }

    private static double Pick(double fromSummary, double current) => double.IsFinite(fromSummary) ? fromSummary : current;
}
