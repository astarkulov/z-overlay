using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.Telemetry;

namespace ApexHUD.Core.RaceControl.History.Reducers;

/// <summary>
/// Race session and race phase (06 §5.1 <c>RaceSession</c>, 05 §6.1 <c>FlagPeriod</c>).
/// <list type="bullet">
/// <item><c>RaceSessionStarted/Ended</c>: natural key RaceKey — one start and one end per timeline.</item>
/// <item><c>RaceFlagChanged</c>: natural key (SessionTime, flags); the open period ends where the next one begins.</item>
/// <item>Race end: open stints end at the end time (checkered) or with "end unknown" (any other reason, or no data
/// after the last gap — 05 §7.5 "конец гонки после переполнения").</item>
/// <item>Caution for laps and visits: phases Caution and Red.</item>
/// <item>Checkered flag of the session (LT-28, DL-051): the first period with the SDK checkered bit or a phase from
/// Checkered on (CoolDown follows it; the sim may skip straight to it). The timeline is one race session, so its flag
/// periods are the session's own. Whether a crossing finishes the race is <see cref="LapReducer"/>'s rule.</item>
/// </list>
/// </summary>
internal static class FlagReducer
{
    /// <summary>The SDK <c>SessionFlags</c> bit <c>irsdk_checkered</c> (SDK-17).</summary>
    private const uint CheckeredBit = (uint)SessionFlagMask.Checkered;

    /// <summary>Session time where the checkered flag of this timeline's session began, NaN before it (DL-051).</summary>
    public static double CheckeredStart(RaceHistoryState s)
    {
        var periods = s.FlagPeriods;
        for (int i = 0; i < periods.Count; i++)
            if (IsCheckered(periods[i])) return periods[i].Start;
        return double.NaN;
    }

    private static bool IsCheckered(in FlagPeriod fp) =>
        (fp.Flags & CheckeredBit) != 0 || fp.Phase is RacePhase.Checkered or RacePhase.CoolDown;

    /// <summary>
    /// LT-28 (DL-051): "финишировал" holds to the end of the session — a later pit, box or garage status does not replace
    /// it. Only the end of the identity in its slot (Left, 05 §3.3) does: that is about the slot, not the race.
    /// </summary>
    public static EntryStatus Keep(EntryStatus current, EntryStatus next) =>
        current == EntryStatus.Finished ? current : next;

    public static RaceHistoryState? SessionStarted(RaceHistoryState s, in RaceEvent e)
    {
        var h = e.Header;
        var p = e.PayloadAs<SessionStartedPayload>();
        var cur = s.Session;
        if (cur is not null && !double.IsNaN(cur.StartedSessionTime) && cur.Start.SubSessionId == p.SubSessionId) return null;
        var session = (cur ?? new RaceSessionRecord()) with
        {
            Start = p,
            Names = e.AttachmentAs<SessionDescriptor>() ?? cur?.Names,
            StartedSessionTime = h.SessionTime,
        };
        s = s with { Session = session };
        return ReducerCommon.Log(s, in h, -1, 0);
    }

    public static RaceHistoryState? SessionEnded(RaceHistoryState s, in RaceEvent e)
    {
        var h = e.Header;
        var p = e.PayloadAs<SessionEndedPayload>();
        if (s.Session is not null && !double.IsNaN(s.Session.EndedSessionTime)) return null;
        double t = h.SessionTime;
        s = s with { Session = (s.Session ?? new RaceSessionRecord()) with { EndedSessionTime = t, EndReason = p.Reason } };
        s = CloseOpenPeriod(s, t);

        var entries = s.Entries;
        var lastGapTo = GapReducer.LastGapEnd(s);
        for (int i = 0; i < entries.Length; i++)
        {
            var en = entries[i];
            if (en.Status == EntryStatus.Left) continue;
            // The end of this entry's history was not seen: the timeline stopped before the race did, or nothing was
            // observed about the entry after the last gap.
            bool endUnseen = p.Reason != SessionEndReason.Checkered
                || (!double.IsNaN(lastGapTo) && (double.IsNaN(en.LastSeenSessionTime) || en.LastSeenSessionTime <= lastGapTo));
            if (endUnseen)
            {
                en = en with { Coverage = en.Coverage with { Flags = en.Coverage.Flags | CoverageFlags.PartialEnd } };
                en = StintReducer.CloseUnknown(en);
            }
            else
            {
                en = StintReducer.CloseAtTime(en, t, ReducerCommon.LastLapNumber(en));
            }
            if (!ReferenceEquals(en, entries[i])) entries = entries.SetItem(i, en);
        }
        s = s with { Entries = entries };
        return ReducerCommon.Log(s, in h, -1, 0);
    }

    public static RaceHistoryState? RaceFlagChanged(RaceHistoryState s, in RaceEvent e)
    {
        var h = e.Header;
        var p = e.PayloadAs<RaceFlagChangedPayload>();
        double t = h.SessionTime;
        var periods = s.FlagPeriods;
        for (int i = periods.Count - 1; i >= 0; i--)
        {
            if (ReducerCommon.SameTime(periods[i].Start, t) && periods[i].Flags == p.NewFlags) return null;
            if (periods[i].Start < t) break;
        }
        s = CloseOpenPeriod(s, t);
        s = s with { FlagPeriods = s.FlagPeriods.Add(new FlagPeriod(t, double.NaN, p.NewPhase, p.NewFlags)) };
        return ReducerCommon.Log(s, in h, -1, 0);
    }

    /// <summary>Caution (or red) in force at <paramref name="t"/>.</summary>
    public static bool CautionAt(RaceHistoryState s, double t)
    {
        if (double.IsNaN(t)) return false;
        var periods = s.FlagPeriods;
        for (int i = periods.Count - 1; i >= 0; i--)
        {
            var fp = periods[i];
            if (fp.Start > t) continue;
            return IsCaution(fp.Phase) && (double.IsNaN(fp.End) || fp.End > t);
        }
        return false;
    }

    /// <summary>Caution (or red) at any moment of (<paramref name="lo"/>, <paramref name="hi"/>]; with an unknown <paramref name="lo"/> — at <paramref name="hi"/>.</summary>
    public static bool CautionDuring(RaceHistoryState s, double lo, double hi)
    {
        if (double.IsNaN(hi)) return false;
        if (double.IsNaN(lo)) return CautionAt(s, hi);
        var periods = s.FlagPeriods;
        for (int i = periods.Count - 1; i >= 0; i--)
        {
            var fp = periods[i];
            if (!double.IsNaN(fp.End) && fp.End <= lo) break;
            if (IsCaution(fp.Phase) && fp.Start < hi && (double.IsNaN(fp.End) || fp.End > lo)) return true;
        }
        return false;
    }

    private static bool IsCaution(RacePhase phase) => phase is RacePhase.Caution or RacePhase.Red;

    private static RaceHistoryState CloseOpenPeriod(RaceHistoryState s, double t)
    {
        var periods = s.FlagPeriods;
        if (periods.IsEmpty || !double.IsNaN(periods[^1].End)) return s;
        return s with { FlagPeriods = periods.SetItem(periods.Count - 1, periods[^1] with { End = t }) };
    }
}
