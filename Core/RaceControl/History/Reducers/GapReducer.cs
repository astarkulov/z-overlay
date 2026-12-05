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

        var entries = s.Entries;
        for (int i = 0; i < entries.Length; i++)
        {
            var en = entries[i];
            if (en.Status == EntryStatus.Left) continue;
            en = p.Reason == GapReason.LateJoin ? ApplyLateJoin(en) : ApplyGap(en, p.FromSessionTime, p.ToSessionTime);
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

    private static EntryHistory ApplyLateJoin(EntryHistory en)
    {
        var cov = en.Coverage;
        if ((cov.Flags & CoverageFlags.PartialStart) != 0) return en;
        // Laps already seen bound the base from above; without them the base comes from ResultsSnapshotObserved.
        int startLap = en.Laps.IsEmpty ? -1 : en.Laps[0].LapNumber - 1;
        en = en with { Coverage = cov with { Flags = cov.Flags | CoverageFlags.PartialStart, StartLap = startLap } };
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
}
