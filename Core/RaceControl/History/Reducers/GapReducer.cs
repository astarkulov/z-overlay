using ApexHUD.Core.RaceControl.Contracts;

namespace ApexHUD.Core.RaceControl.History.Reducers;

/// <summary>
/// History gaps and coverage (05 §6.1 <c>GapPeriod</c>, <c>HistoryCoverage</c>; 05 §7.4, §7.5).
/// <list type="bullet">
/// <item>Natural key (reason, from). Every gap is kept with its bounds, ExtractorSeq range and lost-event count.</item>
/// <item><see cref="GapReason.LateJoin"/> (05 §3.3): the timeline began after the start. Every entry gets
/// <see cref="CoverageFlags.PartialStart"/> (counts are "≥"), its base lap becomes unknown until
/// <c>ResultsSnapshotObserved</c>; it is not counted as a coverage gap.</item>
/// <item>Any other reason: entries present get <see cref="CoverageFlags.Gap"/>, <c>GapCount</c>+1 and the gap length;
/// the stints it overlaps are marked.</item>
/// <item><see cref="GapReason.ProcessRestart"/> (06 §14.4) in addition splits what was open: visit and stint before the
/// gap end with "end unknown", a <see cref="CoverageFlags.PartialStart"/> stint begins at the gap end.</item>
/// </list>
/// </summary>
internal static class GapReducer
{
    public static RaceHistoryState? TelemetryGapDetected(RaceHistoryState s, in RaceEvent e)
    {
        var h = e.Header;
        var p = e.PayloadAs<TelemetryGapPayload>();
        var gaps = s.Gaps;
        for (int i = gaps.Count - 1; i >= 0; i--)
            if (gaps[i].Reason == p.Reason && ReducerCommon.SameTime(gaps[i].From, p.FromSessionTime)) return null;

        s = s with
        {
            Gaps = gaps.Add(new GapPeriod(p.Reason, p.FromSessionTime, p.ToSessionTime, p.FromExtractorSeq, p.ToExtractorSeq,
                p.Dropped, p.SourceGeneration, h.Seq)),
        };

        // After the race end nothing is open any more: a restart then only marks the gap.
        bool restart = p.Reason == GapReason.ProcessRestart && (s.Session is null || double.IsNaN(s.Session.EndedSessionTime));
        var entries = s.Entries;
        for (int i = 0; i < entries.Length; i++)
        {
            var en = entries[i];
            if (en.Status == EntryStatus.Left) continue;
            en = p.Reason == GapReason.LateJoin ? ApplyLateJoin(en) : ApplyGap(en, p.FromSessionTime, p.ToSessionTime);
            if (restart) en = ApplyRestart(en, p.ToSessionTime);
            if (!ReferenceEquals(en, entries[i])) entries = entries.SetItem(i, en);
        }
        s = s with { Entries = entries };
        return ReducerCommon.Log(s, in h, -1, 0);
    }

    /// <summary>True when the timeline started after the race start (a LateJoin gap was applied).</summary>
    public static bool HasLateJoin(RaceHistoryState s)
    {
        foreach (var g in s.Gaps)
            if (g.Reason == GapReason.LateJoin) return true;
        return false;
    }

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
    /// Start of the observed part of the lap window (<paramref name="lo"/>, <paramref name="hi"/>]: the end of the
    /// latest gap other than LateJoin that ended inside it, else <paramref name="lo"/>.
    /// </summary>
    public static double ObservedFrom(RaceHistoryState s, double lo, double hi)
    {
        if (double.IsNaN(hi)) return lo;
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
}
