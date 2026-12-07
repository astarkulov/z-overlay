using System.Collections.Immutable;
using ApexHUD.Core.RaceControl.Contracts;

namespace ApexHUD.Core.RaceControl.History.Reducers;

/// <summary>
/// Laps (06 §5.1 <c>LapRecord</c>) and reconciliation with <c>ResultsSnapshotObserved</c> (05 §7.3).
/// <list type="bullet">
/// <item>Natural key (EntryId, lap). A repeat with a better time source (07 §2.3: SdkLastLap &gt; CrossingDelta &gt;
/// Unknown) replaces the lap time; a repeat with the same or a worse source is a duplicate (05 §6.2).</item>
/// <item>Laps are kept sorted by number. A lap belongs to the stint running at its crossing.</item>
/// <item>Flags of the lap window (previous crossing, crossing]: Caution, AfterGap, PitIn/PitOut, FirstLap, Backfilled —
/// and Clean when none of them is set and the time is known (07 §6.1 without the outlier band, which is PaceModel's).</item>
/// <item>Late join: laps up to the base lap are never created; the base comes from the first lap seen or the results.</item>
/// <item>Results never create laps: missing laps are counted in <see cref="HistoryCoverage.BackfilledLaps"/>
/// ("пропущены, время неизвестно"). The projection keeps no list of reconciled SessionInfo versions (contracts v1),
/// so a snapshot that changes nothing is treated as the duplicate it is in effect. The count is monotone per entry:
/// a stale or repeated row never lowers it (the SessionInfo version is not compared — it restarts with iRacing,
/// 06 §14.4); a lost lap seen later lowers it by one.</item>
/// <item>Status "финишировал" (LT-28, DL-051): a new lap that finishes the race (<see cref="Finishes"/>) sets
/// <see cref="EntryStatus.Finished"/>, kept to the end of the session; a repeat of the lap, results and laps before the
/// checkered flag never set it.</item>
/// </list>
/// </summary>
internal static class LapReducer
{
    /// <summary>Flags that make a lap not clean (07 §6.1).</summary>
    public const LapFlags NotClean = LapFlags.PitIn | LapFlags.PitOut | LapFlags.Caution | LapFlags.AfterGap
        | LapFlags.Backfilled | LapFlags.Tow | LapFlags.OffWorld | LapFlags.FirstLap;

    public static RaceHistoryState? LapCompleted(RaceHistoryState s, in RaceEvent e)
    {
        var h = e.Header;
        var en = ReducerCommon.EntryOf(s, in h);
        if (en is null) return s;
        var p = e.PayloadAs<LapCompletedPayload>();
        int k = p.LapNumber;
        if (k <= 0) return s;

        var cov = en.Coverage;
        bool partialStart = (cov.Flags & CoverageFlags.PartialStart) != 0;
        // Late join: laps before the history began are not created (05 §3.3, SC-09).
        if (partialStart && cov.StartLap >= 0 && k <= cov.StartLap) return s;

        int idx = FindLap(en.Laps, k);
        if (idx >= 0) return Upgrade(s, en, idx, in p, in h);
        int at = ~idx;

        double hi = double.IsNaN(p.CrossingTime) ? h.SessionTime : p.CrossingTime;
        double lo = at > 0 ? en.Laps[at - 1].CrossingTime : en.FirstSeenSessionTime;

        var flags = p.Flags & ~LapFlags.Clean;
        if (k == 1) flags |= LapFlags.FirstLap;
        if ((h.Quality & EventQuality.AfterGap) != 0) flags |= LapFlags.AfterGap;
        if ((h.Quality & EventQuality.Backfilled) != 0) flags |= LapFlags.Backfilled;
        // The first lap seen after a late join was not seen whole.
        if (partialStart && en.Laps.IsEmpty) flags |= LapFlags.AfterGap;
        // The previous lap is missing: events were lost between them.
        int previous = at > 0 ? en.Laps[at - 1].LapNumber : cov.StartLap;
        if (previous >= 0 && previous != k - 1) flags |= LapFlags.AfterGap;
        if (FlagReducer.CautionDuring(s, lo, hi)) flags |= LapFlags.Caution;
        if (GapReducer.GapDuring(s, lo, hi)) flags |= LapFlags.AfterGap;
        // Pit flags of the window. When laps were lost before this one, only the part observed after the last gap inside
        // the window counts: a pit transition from before that gap may belong to a lap lost in it (06 §14.4: nothing in a
        // gap is invented). When the previous lap was seen, the window is this lap whole and a pit entry seen before a
        // short gap keeps its PitIn (HIST-01-f2).
        bool previousLapSeen = previous == k - 1;
        flags |= PitReducer.PitFlags(en, GapReducer.ObservedFrom(s, lo, hi, previousLapSeen), hi);

        bool clean = IsClean(p.Source, p.LapTime, flags);
        if (clean) flags |= LapFlags.Clean;

        // A lap the results already counted as lost (Backfilled) is seen now: it is no longer missing. The hole k was
        // counted iff the holes up to k fit in BackfilledLaps (the count is "holes up to the reconciled lap").
        int backfilled = cov.BackfilledLaps;
        if (backfilled > 0 && cov.StartLap >= 0 && k > cov.StartLap
            && k - cov.StartLap - (at - CountUpTo(en.Laps, cov.StartLap)) <= backfilled)
            backfilled--;

        int stint = StintReducer.StintFor(en, hi);
        var record = new LapRecord
        {
            LapNumber = k,
            CrossingTime = p.CrossingTime,
            LapTime = p.LapTime,
            Source = p.Source,
            DriverId = p.DriverId >= 0 ? p.DriverId : en.CurrentDriverId,
            StintNumber = stint,
            Position = p.Position,
            ClassPosition = p.ClassPosition,
            Flags = flags,
            FuelUsedLiters = p.FuelUsedLiters,
            Seq = h.Seq,
        };
        var status = en.Status == EntryStatus.Unknown ? EntryStatus.Running : en.Status;
        if (status != EntryStatus.Left && Finishes(s, en.EntryId, k, hi)) status = EntryStatus.Finished;
        en = en with
        {
            Laps = en.Laps.Insert(at, record),
            Status = status,
            Coverage = backfilled == cov.BackfilledLaps ? cov : cov with { BackfilledLaps = backfilled },
        };
        en = StintReducer.SetUnseenStartLap(en, stint, k - 1);
        en = StintReducer.CountLap(en, stint, clean);
        return ReducerCommon.Put(s, en, h.SessionTime);
    }

    public static RaceHistoryState? ResultsSnapshotObserved(RaceHistoryState s, in RaceEvent e)
    {
        var snapshot = e.AttachmentAs<ResultsSnapshot>() ?? throw new InvalidOperationException("ResultsSnapshotObserved without ResultsSnapshot");
        double lastGapEnd = GapReducer.LastGapEnd(s);
        var entries = s.Entries;
        bool changed = false;
        foreach (var row in snapshot.Rows)
        {
            if (row.LapsComplete < 0) continue;
            int id = RaceReducer.ResolveEntryId(s, row.EntryId, row.CarIdx);
            if (id < 0) continue;
            var en = entries[id];
            var upd = Reconcile(en, row.LapsComplete, lastGapEnd);
            if (ReferenceEquals(upd, en)) continue;
            entries = entries.SetItem(id, upd);
            changed = true;
        }
        return changed ? s with { Entries = entries } : null;
    }

    /// <summary>
    /// LT-28 (04 §5, 07 §8.1, DL-051): lap <paramref name="lap"/> of entry <paramref name="entryId"/>, crossing at
    /// <paramref name="crossing"/> and applied to <paramref name="s"/>, finishes the race. Only after the checkered flag
    /// of the session has begun (<see cref="FlagReducer.CheckeredStart"/>): a crossing at or after the flag time finishes.
    /// A crossing timed before it finishes only as the crossing that gave the flag — the flag is seen at the frame after
    /// the leader's interpolated crossing, and that lap is applied after the flag: it is a lap of the lead lap (no other
    /// entry has more laps) and no entry that has not finished completed it earlier. A lead-lap car whose previous lap
    /// is applied late is thus not finished early, and cars that cross after a finisher in the same frame are.
    /// Pace car and spectators are not in the race. Before the flag nothing finishes.
    /// </summary>
    private static bool Finishes(RaceHistoryState s, int entryId, int lap, double crossing)
    {
        double flag = FlagReducer.CheckeredStart(s);
        if (double.IsNaN(flag)) return false;
        if (!(crossing < flag)) return true;
        var entries = s.Entries;
        for (int i = 0; i < entries.Length; i++)
        {
            var o = entries[i];
            if (o.EntryId == entryId || o.Identity.IsPaceCar || o.Identity.IsSpectator) continue;
            if (ReducerCommon.LastLapNumber(o) > lap) return false;
            if (o.Status == EntryStatus.Finished) continue;
            int j = FindLap(o.Laps, lap);
            if (j >= 0 && o.Laps[j].CrossingTime < crossing) return false;
        }
        return true;
    }

    public static bool IsClean(LapTimeSource source, double lapTime, LapFlags flags) =>
        source != LapTimeSource.Unknown && double.IsFinite(lapTime) && lapTime > 0 && (flags & NotClean) == 0;

    /// <summary>Index of lap <paramref name="lapNumber"/>, or the bitwise complement of its insertion index.</summary>
    public static int FindLap(ImmutableList<LapRecord> laps, int lapNumber)
    {
        int n = laps.Count;
        if (n == 0) return ~0;
        int last = laps[n - 1].LapNumber;
        if (last < lapNumber) return ~n;
        if (last == lapNumber) return n - 1;
        int lo = 0, hi = n - 1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            int v = laps[mid].LapNumber;
            if (v == lapNumber) return mid;
            if (v < lapNumber) lo = mid + 1; else hi = mid - 1;
        }
        return ~lo;
    }

    private static RaceHistoryState? Upgrade(RaceHistoryState s, EntryHistory en, int idx, in LapCompletedPayload p, in RaceEventHeader h)
    {
        var old = en.Laps[idx];
        if (p.Source <= old.Source || !double.IsFinite(p.LapTime) || p.LapTime <= 0) return null;

        var flags = old.Flags & ~LapFlags.Clean;
        bool clean = IsClean(p.Source, p.LapTime, flags);
        bool wasClean = (old.Flags & LapFlags.Clean) != 0;
        var upd = old with
        {
            LapTime = p.LapTime,
            Source = p.Source,
            CrossingTime = double.IsNaN(old.CrossingTime) ? p.CrossingTime : old.CrossingTime,
            Flags = clean ? flags | LapFlags.Clean : flags,
            Seq = h.Seq,
        };
        en = en with { Laps = en.Laps.SetItem(idx, upd) };
        en = StintReducer.AdjustClean(en, old.StintNumber, (clean ? 1 : 0) - (wasClean ? 1 : 0));
        return ReducerCommon.Put(s, en, h.SessionTime);
    }

    private static EntryHistory Reconcile(EntryHistory en, int lapsComplete, double lastGapEnd)
    {
        var cov = en.Coverage;
        if ((cov.Flags & CoverageFlags.PartialStart) != 0 && cov.StartLap < 0)
        {
            // Late-join base (05 §3.3): the laps before the first lap seen, or the count at the snapshot.
            int baseLap = en.Laps.IsEmpty ? lapsComplete : en.Laps[0].LapNumber - 1;
            cov = cov with { StartLap = baseLap };
            en = en with { Coverage = cov };
            en = StintReducer.MarkPartialStart(en, baseLap);
            if (!en.DriverSpells.IsEmpty && en.DriverSpells[0].StartLap < 0)
                en = en with { DriverSpells = en.DriverSpells.SetItem(0, en.DriverSpells[0] with { StartLap = baseLap }) };
        }
        if (cov.StartLap < 0) return en;

        // Holes below the last lap seen are lost laps. Above it a lap may still be pending (05 §5), unless a gap began
        // after the last lap seen — then the results' extra laps were lost in the gap.
        int maxSeen = en.Laps.IsEmpty ? cov.StartLap : en.Laps[^1].LapNumber;
        double lastSeen = en.Laps.IsEmpty ? en.FirstSeenSessionTime : en.Laps[^1].CrossingTime;
        int upper = Math.Min(lapsComplete, maxSeen);
        if (lapsComplete > maxSeen && !double.IsNaN(lastGapEnd) && (double.IsNaN(lastSeen) || lastGapEnd > lastSeen))
            upper = lapsComplete;

        int seen = CountUpTo(en.Laps, upper) - CountUpTo(en.Laps, cov.StartLap);
        int missing = Math.Max(0, upper - cov.StartLap - seen);
        // Monotone per entry (DL-021): BackfilledLaps = holes up to the furthest lap reconciled so far, and a lap that
        // exists never stops existing. A row that would lower the count is older than what is known — a stale snapshot
        // (v5 after v6) or a repeat after a gap — and changes nothing. The count goes down only when a lost lap is seen
        // after all (LapCompleted). Not covered without a contract field: a tail above the last lap seen that was still
        // pending at the first reconciliation is not remembered, so its repeat after a later gap counts it (CORE-02).
        return missing <= cov.BackfilledLaps ? en : en with { Coverage = cov with { BackfilledLaps = missing } };
    }

    /// <summary>Number of laps with a number ≤ <paramref name="lapNumber"/>.</summary>
    private static int CountUpTo(ImmutableList<LapRecord> laps, int lapNumber)
    {
        int i = FindLap(laps, lapNumber);
        return i >= 0 ? i + 1 : ~i;
    }
}
