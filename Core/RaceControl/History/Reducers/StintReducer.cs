using System.Collections.Immutable;
using ApexHUD.Core.RaceControl.Contracts;

namespace ApexHUD.Core.RaceControl.History.Reducers;

/// <summary>
/// Stints are derived from visits (05 §6.2, 06 §5.1): stint k runs from the exit of visit k−1 (or the start / the join)
/// to the entry of visit k. Not an event handler of its own: the pit, lap, identity and gap reducers call it, so the
/// stint list is updated incrementally (R-03) and always equals that derivation.
/// <list type="bullet">
/// <item>open: no end visit, no end time, no "end unknown" mark;</item>
/// <item>a lap belongs to the stint running at its crossing; a lap completed inside the pit lane (in-lap) belongs to the
/// stint the visit just closed;</item>
/// <item>"end unknown" (identity change, race end after a gap, an entry or a gap not seen) = <see cref="CoverageFlags.PartialEnd"/> without an end time.</item>
/// <item>A stint boundary is a visit, a process restart or a gap not shorter than Λ_min with the car on the track
/// (<see cref="GapReducer"/>, DL-025): the last one is a heuristic, not a stop, and creates no visit (05 §7.3).</item>
/// </list>
/// </summary>
internal static class StintReducer
{
    public static bool IsOpen(StintRecord st) =>
        st.EndVisit == 0 && double.IsNaN(st.EndTime) && (st.Coverage & CoverageFlags.PartialEnd) == 0;

    public static int OpenIndex(EntryHistory en) => !en.Stints.IsEmpty && IsOpen(en.Stints[^1]) ? en.Stints.Count - 1 : -1;

    /// <summary>Opens the next stint (numbering 1, 2, …) with the current driver.</summary>
    public static EntryHistory Open(EntryHistory en, int startVisit, double startTime, int startLap, CoverageFlags coverage)
    {
        int number = en.Stints.IsEmpty ? 1 : en.Stints[^1].StintNumber + 1;
        var stint = new StintRecord
        {
            StintNumber = number,
            StartVisit = startVisit,
            StartTime = startTime,
            StartLap = startLap,
            DriverIds = en.CurrentDriverId >= 0 ? ImmutableList.Create(en.CurrentDriverId) : ImmutableList<int>.Empty,
            TyresAtStart = TyreChangeOutcome.Unknown,
            Coverage = coverage,
        };
        return en with { Stints = en.Stints.Add(stint) };
    }

    /// <summary>Ends the open stint at the entry of visit <paramref name="endVisit"/> (end time NaN when the entry was not seen).</summary>
    public static EntryHistory CloseAtVisit(EntryHistory en, int endVisit, double endTime, int endLap)
    {
        int i = OpenIndex(en);
        if (i < 0) return en;
        var st = en.Stints[i];
        var closed = st with
        {
            EndVisit = endVisit,
            EndTime = endTime,
            EndLap = endLap,
            Coverage = double.IsNaN(endTime) ? st.Coverage | CoverageFlags.PartialEnd : st.Coverage,
        };
        return en with { Stints = en.Stints.SetItem(i, closed) };
    }

    /// <summary>
    /// The car was found on pit road after a gap ending at <paramref name="gapEnd"/> (entry not seen, 05 §7.3): the stint
    /// before ends at visit <paramref name="endVisit"/> with an unknown end. If a long gap had just split the stint at its
    /// end (an empty <see cref="CoverageFlags.PartialStart"/> stint without a start visit opened at
    /// <paramref name="gapEnd"/>), the visit — not the gap — is the boundary: that empty stint is dropped and the stint
    /// before the gap ends at the visit.
    /// </summary>
    public static EntryHistory CloseAtUnseenEntry(EntryHistory en, int endVisit, double gapEnd)
    {
        int i = OpenIndex(en);
        if (i > 0 && !double.IsNaN(gapEnd))
        {
            var st = en.Stints[i];
            var before = en.Stints[i - 1];
            bool splitByGap = st.StartVisit == 0 && st.Laps == 0 && (st.Coverage & CoverageFlags.PartialStart) != 0
                && st.StartTime == gapEnd
                && before.EndVisit == 0 && double.IsNaN(before.EndTime) && (before.Coverage & CoverageFlags.PartialEnd) != 0;
            if (splitByGap)
                return en with { Stints = en.Stints.RemoveAt(i).SetItem(i - 1, before with { EndVisit = endVisit }) };
        }
        return CloseAtVisit(en, endVisit, double.NaN, -1);
    }

    /// <summary>Ends the open stint at a known time without a visit (race end).</summary>
    public static EntryHistory CloseAtTime(EntryHistory en, double endTime, int endLap)
    {
        int i = OpenIndex(en);
        if (i < 0) return en;
        return en with { Stints = en.Stints.SetItem(i, en.Stints[i] with { EndTime = endTime, EndLap = endLap }) };
    }

    /// <summary>Closes the open stint with "end unknown" (05 §3.3).</summary>
    public static EntryHistory CloseUnknown(EntryHistory en)
    {
        int i = OpenIndex(en);
        if (i < 0) return en;
        return en with { Stints = en.Stints.SetItem(i, en.Stints[i] with { Coverage = en.Stints[i].Coverage | CoverageFlags.PartialEnd }) };
    }

    /// <summary>Number of the stint a lap crossing at <paramref name="crossing"/> belongs to; 0 when the entry has no stint.</summary>
    public static int StintFor(EntryHistory en, double crossing)
    {
        if (en.Stints.IsEmpty) return 0;
        for (int i = en.Stints.Count - 1; i >= 0; i--)
        {
            var st = en.Stints[i];
            if (double.IsNaN(st.StartTime) || double.IsNaN(crossing) || st.StartTime <= crossing) return st.StintNumber;
        }
        return en.Stints[0].StintNumber;
    }

    /// <summary>Counts a new lap in stint <paramref name="stintNumber"/>.</summary>
    public static EntryHistory CountLap(EntryHistory en, int stintNumber, bool clean)
    {
        int i = IndexOf(en, stintNumber);
        if (i < 0) return en;
        var st = en.Stints[i];
        return en with { Stints = en.Stints.SetItem(i, st with { Laps = st.Laps + 1, CleanLaps = st.CleanLaps + (clean ? 1 : 0) }) };
    }

    /// <summary>Adjusts the clean-lap count when a lap's classification changed (better time source).</summary>
    public static EntryHistory AdjustClean(EntryHistory en, int stintNumber, int delta)
    {
        if (delta == 0) return en;
        int i = IndexOf(en, stintNumber);
        if (i < 0) return en;
        var st = en.Stints[i];
        return en with { Stints = en.Stints.SetItem(i, st with { CleanLaps = Math.Max(0, st.CleanLaps + delta) }) };
    }

    /// <summary>Adds a driver to the open stint (driver change outside a visit).</summary>
    public static EntryHistory AddDriver(EntryHistory en, int driverId)
    {
        int i = OpenIndex(en);
        if (i < 0 || driverId < 0 || en.Stints[i].DriverIds.Contains(driverId)) return en;
        return en with { Stints = en.Stints.SetItem(i, en.Stints[i] with { DriverIds = en.Stints[i].DriverIds.Add(driverId) }) };
    }

    /// <summary>
    /// A driver change bound to visit <paramref name="visit"/> that became known after the exit (SessionInfo lag, LV-06):
    /// the stint that started at that exit belongs to the new driver from its first lap.
    /// </summary>
    public static EntryHistory RebindStintStart(EntryHistory en, int visit, int oldDriver, int newDriver)
    {
        int i = OpenIndex(en);
        if (i < 0 || en.Stints[i].StartVisit != visit || newDriver < 0) return en;
        var st = en.Stints[i];
        var drivers = st.DriverIds.Count == 1 && st.DriverIds[0] == oldDriver
            ? ImmutableList.Create(newDriver)
            : st.DriverIds.Contains(newDriver) ? st.DriverIds : st.DriverIds.Add(newDriver);
        en = en with { Stints = en.Stints.SetItem(i, st with { DriverIds = drivers }) };
        if (oldDriver < 0 || oldDriver == newDriver) return en;

        // Laps of that stint were attributed to the old driver only because SessionInfo was late.
        var laps = en.Laps;
        for (int k = laps.Count - 1; k >= 0 && laps[k].StintNumber >= st.StintNumber; k--)
            if (laps[k].StintNumber == st.StintNumber && laps[k].DriverId == oldDriver)
                laps = laps.SetItem(k, laps[k] with { DriverId = newDriver });
        return en with { Laps = laps };
    }

    /// <summary>Marks stints that overlap the gap (<paramref name="from"/>, <paramref name="to"/>) with <see cref="CoverageFlags.Gap"/>.</summary>
    public static EntryHistory MarkGap(EntryHistory en, double from, double to)
    {
        var stints = en.Stints;
        for (int i = stints.Count - 1; i >= 0; i--)
        {
            var st = stints[i];
            bool endsBefore = !double.IsNaN(st.EndTime) && !double.IsNaN(from) && st.EndTime <= from;
            if (endsBefore) break;
            bool startsAfter = !double.IsNaN(st.StartTime) && !double.IsNaN(to) && st.StartTime >= to;
            if (!startsAfter && (st.Coverage & CoverageFlags.Gap) == 0)
                stints = stints.SetItem(i, st with { Coverage = st.Coverage | CoverageFlags.Gap });
        }
        return ReferenceEquals(stints, en.Stints) ? en : en with { Stints = stints };
    }

    /// <summary>
    /// A stint that began unseen after the first one (06 §14.4: after a process restart) learns its start lap from its
    /// first lap: <paramref name="lapsBefore"/> laps were completed when it began. Other stints are returned unchanged.
    /// </summary>
    public static EntryHistory SetUnseenStartLap(EntryHistory en, int stintNumber, int lapsBefore)
    {
        int i = IndexOf(en, stintNumber);
        if (i <= 0 || lapsBefore < 0) return en;
        var st = en.Stints[i];
        if (st.StartVisit != 0 || st.StartLap >= 0 || st.Laps != 0 || (st.Coverage & CoverageFlags.PartialStart) == 0) return en;
        return en with { Stints = en.Stints.SetItem(i, st with { StartLap = lapsBefore }) };
    }

    /// <summary>Late join learned after the entry was registered: its first stint began before the history.</summary>
    public static EntryHistory MarkPartialStart(EntryHistory en, int startLap)
    {
        if (en.Stints.IsEmpty) return en;
        var first = en.Stints[0];
        var upd = first with
        {
            Coverage = first.Coverage | CoverageFlags.PartialStart,
            StartLap = first.StartVisit == 0 ? startLap : first.StartLap,
        };
        return en with { Stints = en.Stints.SetItem(0, upd) };
    }

    private static int IndexOf(EntryHistory en, int stintNumber)
    {
        // Stints are numbered 1, 2, … in list order.
        int i = stintNumber - 1;
        if (i >= 0 && i < en.Stints.Count && en.Stints[i].StintNumber == stintNumber) return i;
        for (int k = en.Stints.Count - 1; k >= 0; k--)
            if (en.Stints[k].StintNumber == stintNumber) return k;
        return -1;
    }
}
