using ApexHUD.Core.RaceControl.Contracts;

namespace ApexHUD.Core.RaceControl.History.Reducers;

/// <summary>
/// History gaps and coverage (05 §6.1 <c>GapPeriod</c>, <c>HistoryCoverage</c>; 05 §7.3, §7.4, §7.5).
/// Three notions are kept apart (05 §7.3, DL-027): the observation gap is a fact (bounds and reason, always kept); the
/// stint boundary is a decision of the reducers; whether the car was serviced in the gap stays unknown — no rule here
/// claims that it was or that it was not.
/// <list type="bullet">
/// <item>Natural key (reason, from). Every gap is kept with its bounds, ExtractorSeq range and lost-event count.</item>
/// <item><see cref="GapReason.LateJoin"/> (05 §3.3): the timeline began after the start. Every entry gets
/// <see cref="CoverageFlags.PartialStart"/> (counts are "≥"), its base lap becomes unknown until
/// <c>ResultsSnapshotObserved</c>; it is not counted as a coverage gap. A LateJoin of the source generation that
/// continues a line (after a <see cref="GapReason.ProcessRestart"/> or <see cref="GapReason.SourceChanged"/> gap) does not
/// change the entries the line observed before that gap (HIST-01-f4, DL-056): their base, coverage and Backfilled laps
/// stay, the laps lost in the gap are counted by the next results as Backfilled, without time (06 §14.4).</item>
/// <item>Any other reason: entries present get <see cref="CoverageFlags.Gap"/>, <c>GapCount</c>+1 and the gap length;
/// the stints it overlaps are marked; a visit open at the gap start (the car was on pit road or in the box when the
/// observation stopped) is marked <see cref="EventQuality.AfterGap"/>: what happened to it in the gap is unknown.</item>
/// <item><see cref="GapReason.ProcessRestart"/> (06 §14.4) in addition splits what was open: visit and stint before the
/// gap end with "end unknown", a <see cref="CoverageFlags.PartialStart"/> stint begins at the gap end.</item>
/// <item>Any other reason (DL-025, DL-027), except <see cref="GapReason.SkippedUnknownEvents"/> (journal events this
/// build cannot read — not a loss of observation): a car on the track at the gap start (open stint, no open visit) has
/// its stint split the same way when the gap is not shorter than <see cref="MinLaneSeconds"/> — Λ_min, the shortest pit
/// lane observed in the race, 60 s without one (a signed assumption) — or its length is unknown. The split is only a
/// heuristic of the stint boundary: it creates no visit and is not a stop. A shorter gap only marks the stint
/// (<see cref="CoverageFlags.Gap"/>); that is not a claim that there was no service. A car on pit road or in the box
/// at a gap boundary is split by its visit at any gap length, never by the threshold (<see cref="PitReducer"/>).</item>
/// </list>
/// </summary>
internal static class GapReducer
{
    /// <summary>Λ_min without an observed pit lane in the race (DL-025): a signed assumption, not a measurement.</summary>
    public const double DefaultMinLaneSeconds = 60.0;

    public static RaceHistoryState? TelemetryGapDetected(RaceHistoryState s, in RaceEvent e)
    {
        var h = e.Header;
        var p = e.PayloadAs<TelemetryGapPayload>();
        var gaps = s.Gaps;
        for (int i = gaps.Count - 1; i >= 0; i--)
            if (gaps[i].Reason == p.Reason && ReducerCommon.SameTime(gaps[i].From, p.FromSessionTime)) return null;

        // Λ_min from the visits folded before this gap (the fold order is the order of observation).
        double minLane = MinLaneSeconds(s);
        // A LateJoin after the line was continued (HIST-01-f4): start of the latest continuation gap, NaN when none.
        double continuedFrom = p.Reason == GapReason.LateJoin ? ContinuationFrom(s) : double.NaN;
        s = s with
        {
            Gaps = gaps.Add(new GapPeriod(p.Reason, p.FromSessionTime, p.ToSessionTime, p.FromExtractorSeq, p.ToExtractorSeq,
                p.Dropped, p.SourceGeneration, h.Seq)),
        };

        // After the race end nothing is open any more: a gap then only marks.
        bool raceOn = s.Session is null || double.IsNaN(s.Session.EndedSessionTime);
        bool restart = p.Reason == GapReason.ProcessRestart && raceOn;
        bool split = !restart && raceOn && p.Reason is not (GapReason.LateJoin or GapReason.SkippedUnknownEvents)
            && IsLong(p.FromSessionTime, p.ToSessionTime, minLane);
        var entries = s.Entries;
        for (int i = 0; i < entries.Length; i++)
        {
            var en = entries[i];
            if (en.Status == EntryStatus.Left) continue;
            if (p.Reason == GapReason.LateJoin)
            {
                if (!SeenBefore(en, continuedFrom)) en = ApplyLateJoin(en);
            }
            else en = ApplyGap(en, p.FromSessionTime, p.ToSessionTime);
            if (restart) en = ApplyRestart(en, p.ToSessionTime);
            else if (split) en = ApplySplit(en, p.ToSessionTime);
            if (!ReferenceEquals(en, entries[i])) entries = entries.SetItem(i, en);
        }
        s = s with { Entries = entries };
        return ReducerCommon.Log(s, in h, -1, 0);
    }

    /// <summary>
    /// Λ_min (DL-025, 07 §13 П11 а): the shortest pit lane Λ of a stop observed whole in the race so far — a completed
    /// <see cref="VisitKind.Stop"/> of any entry whose entry and exit were both seen (no <see cref="EventQuality.AfterGap"/>
    /// or <see cref="EventQuality.Partial"/>); <see cref="DefaultMinLaneSeconds"/> when there is none.
    /// </summary>
    public static double MinLaneSeconds(RaceHistoryState s)
    {
        double min = double.NaN;
        foreach (var en in s.Entries)
        {
            foreach (var v in en.Visits)
            {
                if (v.Kind != VisitKind.Stop || v.End != VisitEnd.Completed) continue;
                if ((v.Quality & (EventQuality.AfterGap | EventQuality.Partial)) != 0) continue;
                double lane = v.LaneSeconds;
                if (!double.IsFinite(lane) || lane <= 0) continue;
                if (double.IsNaN(min) || lane < min) min = lane;
            }
        }
        return double.IsNaN(min) ? DefaultMinLaneSeconds : min;
    }

    /// <summary>A gap not shorter than <paramref name="minLane"/>, or of unknown length (it could hide a stop).</summary>
    public static bool IsLong(double from, double to, double minLane)
    {
        if (!double.IsFinite(from) || !double.IsFinite(to)) return true;
        return to - from >= minLane;
    }

    /// <summary>True when the timeline started after the race start (a LateJoin gap was applied).</summary>
    public static bool HasLateJoin(RaceHistoryState s)
    {
        foreach (var g in s.Gaps)
            if (g.Reason == GapReason.LateJoin) return true;
        return false;
    }

    /// <summary>
    /// Start of the latest continuation gap of the line (<see cref="GapReason.ProcessRestart"/> or
    /// <see cref="GapReason.SourceChanged"/>: the line was observed, lost and continued, 06 §14.4, §14.5); NaN when the
    /// line was never continued. A continuation gap with an unknown start counts from −∞.
    /// </summary>
    private static double ContinuationFrom(RaceHistoryState s)
    {
        var gaps = s.Gaps;
        for (int i = gaps.Count - 1; i >= 0; i--)
        {
            var g = gaps[i];
            if (g.Reason is GapReason.ProcessRestart or GapReason.SourceChanged)
                return double.IsNaN(g.From) ? double.NegativeInfinity : g.From;
        }
        return double.NaN;
    }

    /// <summary>
    /// The entry was observed by the line before its continuation gap starting at <paramref name="continuedFrom"/>
    /// (HIST-01-f4). The new source generation that continues the line joins a running race and reports
    /// <see cref="GapReason.LateJoin"/>, but the line itself began at the entry's first observation: its base lap, the
    /// laps counted as Backfilled and its coverage are the line's own and stay. The time not observed is the continuation
    /// gap, already applied; its laps are counted by the results as Backfilled, without time (06 §14.4).
    /// </summary>
    private static bool SeenBefore(EntryHistory en, double continuedFrom) =>
        !double.IsNaN(continuedFrom) && double.IsFinite(en.FirstSeenSessionTime)
        && (double.IsNegativeInfinity(continuedFrom) || en.FirstSeenSessionTime <= continuedFrom);

    /// <summary>A gap other than LateJoin overlaps (<paramref name="lo"/>, <paramref name="hi"/>]; with an unknown <paramref name="lo"/> — contains <paramref name="hi"/>.</summary>
    public static bool GapDuring(RaceHistoryState s, double lo, double hi)
    {
        if (double.IsNaN(hi)) return false;
        var gaps = s.Gaps;
        for (int i = gaps.Count - 1; i >= 0; i--)
        {
            var g = gaps[i];
            if (g.Reason == GapReason.LateJoin) continue;
            double from = double.IsNaN(g.From) ? double.NegativeInfinity : g.From;
            double to = double.IsNaN(g.To) ? double.PositiveInfinity : g.To;
            bool overlaps = double.IsNaN(lo) ? from <= hi && to >= hi : from < hi && to > lo;
            if (overlaps) return true;
        }
        return false;
    }

    /// <summary>Latest end of a gap other than LateJoin, NaN when none.</summary>
    public static double LastGapEnd(RaceHistoryState s)
    {
        double end = double.NaN;
        foreach (var g in s.Gaps)
            if (g.Reason != GapReason.LateJoin) end = RaceReducer.MaxTime(end, double.IsNaN(g.To) ? g.From : g.To);
        return end;
    }

    /// <summary>
    /// End of the gap (other than LateJoin, with a known end) that a pit transition at <paramref name="t"/> closes: the
    /// extractor reported it <see cref="EventQuality.AfterGap"/> at the first moment after the gap (from &lt; t ≤ to), so
    /// it happened somewhere in the gap and was not seen (PitStateTracker: "exit / entry in an update gap"). NaN when the
    /// transition is not at a gap end.
    /// </summary>
    public static double GapEndAt(RaceHistoryState s, EventQuality quality, double t)
    {
        if ((quality & EventQuality.AfterGap) == 0 || !double.IsFinite(t)) return double.NaN;
        var gaps = s.Gaps;
        for (int i = gaps.Count - 1; i >= 0; i--)
        {
            var g = gaps[i];
            if (g.Reason == GapReason.LateJoin || !double.IsFinite(g.To)) continue;
            if ((double.IsNaN(g.From) || g.From < t) && t <= g.To) return g.To;
        }
        return double.NaN;
    }

    /// <summary>
    /// Start of the part of the lap window (<paramref name="lo"/>, <paramref name="hi"/>] whose pit transitions belong to
    /// this lap. When the lap before this one is known (<paramref name="previousLapSeen"/>: seen, or the coverage base) and
    /// <paramref name="lo"/> is known, the whole window is this lap, gaps or not: no lap crossing was lost in it, so a pit
    /// entry seen before a short gap keeps its lap's PitIn (HIST-01-f2).
    /// Otherwise laps were lost or the base is unknown: a transition before the latest gap other than LateJoin that
    /// ended inside the window may belong to a lap lost in it (06 §14.4), so only the part after that gap counts.
    /// </summary>
    public static double ObservedFrom(RaceHistoryState s, double lo, double hi, bool previousLapSeen)
    {
        if (double.IsNaN(hi) || (previousLapSeen && !double.IsNaN(lo))) return lo;
        double from = lo;
        foreach (var g in s.Gaps)
        {
            if (g.Reason == GapReason.LateJoin || double.IsNaN(g.To)) continue;
            if (g.To < hi && (double.IsNaN(from) || g.To > from)) from = g.To;
        }
        return from;
    }

    private static EntryHistory ApplyLateJoin(EntryHistory en)
    {
        var cov = en.Coverage;
        if ((cov.Flags & CoverageFlags.PartialStart) != 0) return en;
        // Laps already seen bound the base from above; without them the base comes from ResultsSnapshotObserved.
        // Lost laps counted against the old base (lap 0) are recounted by the next results against the new one.
        int startLap = en.Laps.IsEmpty ? -1 : en.Laps[0].LapNumber - 1;
        en = en with { Coverage = cov with { Flags = cov.Flags | CoverageFlags.PartialStart, StartLap = startLap, BackfilledLaps = 0 } };
        en = StintReducer.MarkPartialStart(en, startLap);
        if (!en.DriverSpells.IsEmpty && en.DriverSpells[0].StartLap == 0)
            en = en with { DriverSpells = en.DriverSpells.SetItem(0, en.DriverSpells[0] with { StartLap = startLap }) };
        return en;
    }

    private static EntryHistory ApplyGap(EntryHistory en, double from, double to)
    {
        var cov = en.Coverage;
        double length = double.IsFinite(from) && double.IsFinite(to) && to > from ? to - from : 0;
        en = en with
        {
            Coverage = cov with
            {
                Flags = cov.Flags | CoverageFlags.Gap,
                GapCount = cov.GapCount + 1,
                GapSeconds = cov.GapSeconds + length,
            },
        };
        en = PitReducer.MarkOpenVisitAfterGap(en);
        return StintReducer.MarkGap(en, from, to);
    }

    /// <summary>
    /// ApexHUD was not running (06 §14.4, possibly for hours): pit and lap tracking restarted from nothing, so nothing
    /// open is carried across. An open visit ends with "end unknown", the open stint ends with "end unknown"
    /// (<see cref="CoverageFlags.PartialEnd"/>, no end time or lap), and a stint whose beginning was not seen
    /// (<see cref="CoverageFlags.PartialStart"/>, start lap unknown until the first lap after the gap) starts at the
    /// gap end. Visits and laps of the gap are not created: the lost laps are counted by the results (Backfilled), the
    /// number of visits in the gap stays unknown.
    /// </summary>
    private static EntryHistory ApplyRestart(EntryHistory en, double to)
    {
        // Seen only after the gap (registered after it): nothing of it was open across the gap.
        if (double.IsFinite(en.FirstSeenSessionTime) && double.IsFinite(to) && en.FirstSeenSessionTime >= to) return en;

        en = PitReducer.CloseOpenVisitUnknown(en);
        en = StintReducer.CloseUnknown(en);
        if (en.Status == EntryStatus.InPit) en = en with { Status = EntryStatus.Unknown };
        return StintReducer.Open(en, 0, to, -1, CoverageFlags.PartialStart);
    }

    /// <summary>
    /// A long gap of another reason (DL-025) with the car on the track at its start: the stint before ends with "end
    /// unknown" and a <see cref="CoverageFlags.PartialStart"/> stint without a start visit begins at the gap end, as
    /// after a restart. Nothing else changes: the extractor kept running, so no visit is closed or created and the
    /// status stays. A car in the pits at the gap start (open visit, no open stint) is not split here: its visit divides
    /// the stint (05 §7.3).
    /// </summary>
    private static EntryHistory ApplySplit(EntryHistory en, double to)
    {
        if (double.IsFinite(en.FirstSeenSessionTime) && double.IsFinite(to) && en.FirstSeenSessionTime >= to) return en;
        if (StintReducer.OpenIndex(en) < 0 || PitReducer.OpenVisitIndex(en) >= 0) return en;
        en = StintReducer.CloseUnknown(en);
        return StintReducer.Open(en, 0, to, -1, CoverageFlags.PartialStart);
    }
}
