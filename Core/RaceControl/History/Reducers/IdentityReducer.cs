using System.Collections.Immutable;
using ApexHUD.Core.RaceControl.Contracts;

namespace ApexHUD.Core.RaceControl.History.Reducers;

/// <summary>
/// Identity (05 §3): <c>EntryKey → EntryId</c>, <c>DriverKey → DriverId</c>, the <c>CarIdx</c> slot map with its history,
/// "our team" and the watchlist.
/// <list type="bullet">
/// <item><c>EntryId</c> = order of first registration in the timeline (index in <see cref="RaceHistoryState.Entries"/>).</item>
/// <item><c>CarIdx</c> is a slot, not an identity: when another key appears in a slot, the old holder's open visit and
/// stint are closed with "end unknown" and its slot span ends (05 §3.3).</item>
/// <item>A known key in a different slot moves the entry to that slot (rejoin); a known key in the same slot is a duplicate.</item>
/// <item><c>OwnEntryId</c> (05 §3.2): set once per timeline by the router (Auto, real participants only — not spectator,
/// not pace car) or at any time by the user. After any user decision, including an explicit clear, Auto is ignored.
/// Nothing else, in particular no camera, changes it.</item>
/// </list>
/// </summary>
internal static class IdentityReducer
{
    public static RaceHistoryState? EntryRegistered(RaceHistoryState s, in RaceEvent e)
    {
        var h = e.Header;
        var identity = e.AttachmentAs<EntryIdentity>() ?? throw new InvalidOperationException("EntryRegistered without EntryIdentity");
        int carIdx = SlotOf(h.CarIdx, identity.CarIdx);
        identity = StampSlotKey(s, identity, carIdx, h.Seq);

        int existing = FindEntry(s, identity.Key);
        if (existing >= 0)
        {
            if (carIdx < 0 || s.EntryIdByCarIdx[carIdx] == existing) return null;
            return MoveToSlot(s, existing, carIdx, in h);
        }

        if (carIdx >= 0 && s.EntryIdByCarIdx[carIdx] >= 0) s = CloseSlotHolder(s, carIdx, in h);
        return Register(s, identity, carIdx, in h);
    }

    public static RaceHistoryState? EntryIdentityChanged(RaceHistoryState s, in RaceEvent e)
    {
        var h = e.Header;
        var identity = e.AttachmentAs<EntryIdentity>() ?? throw new InvalidOperationException("EntryIdentityChanged without EntryIdentity");
        int carIdx = SlotOf(h.CarIdx, identity.CarIdx);
        if (carIdx < 0) return s;
        identity = StampSlotKey(s, identity, carIdx, h.Seq);

        int existing = FindEntry(s, identity.Key);
        // The slot already belongs to that key: the change is in the projection already.
        if (existing >= 0 && s.EntryIdByCarIdx[carIdx] == existing) return null;

        if (s.EntryIdByCarIdx[carIdx] >= 0) s = CloseSlotHolder(s, carIdx, in h);
        s = existing >= 0 ? MoveToSlot(s, existing, carIdx, in h) : Register(s, identity, carIdx, in h);
        return ReducerCommon.Log(s, in h, s.EntryIdByCarIdx[carIdx], 0);
    }

    public static RaceHistoryState? DriverChanged(RaceHistoryState s, in RaceEvent e)
    {
        var h = e.Header;
        var en = ReducerCommon.EntryOf(s, in h);
        if (en is null) return s;
        var p = e.PayloadAs<DriverChangedPayload>();
        var identity = e.AttachmentAs<DriverIdentity>();

        int newDriver;
        if (identity is not null)
        {
            (s, newDriver) = RegisterDriver(s, identity, en.EntryId);
        }
        else if (p.NewDriverId >= 0 && p.NewDriverId < s.Drivers.Length)
        {
            newDriver = p.NewDriverId;
        }
        else
        {
            newDriver = p.NewUserId > 0 ? FindDriver(s, DriverKey.User(p.NewUserId)) : -1;
            if (newDriver < 0) return s; // nobody to change to: applied without a projection change
        }

        int visitIndex = p.VisitNumber >= 1 ? PitReducer.VisitIndex(en, p.VisitNumber) : -1;
        double t = h.SessionTime;

        if (en.CurrentDriverId == newDriver)
        {
            // Same driver again: a duplicate, unless it only adds the visit binding (manual PW-07 after SessionInfo).
            if (visitIndex < 0 || en.Visits[visitIndex].DriverAfter == newDriver) return null;
            en = en with { Visits = en.Visits.SetItem(visitIndex, en.Visits[visitIndex] with { DriverAfter = newDriver }) };
            return ReducerCommon.Put(s, en, t);
        }

        int oldDriver = en.CurrentDriverId;
        // A change bound to a visit happened in that visit: when its exit is already known (SessionInfo lag, LV-06),
        // the spells meet at the exit, where the new driver's stint began; otherwise at the event time.
        double boundary = visitIndex >= 0 && double.IsFinite(en.Visits[visitIndex].ExitTime) && en.Visits[visitIndex].ExitTime <= t
            ? en.Visits[visitIndex].ExitTime
            : t;
        int lastLap = LastLapAt(en, boundary);
        var spells = en.DriverSpells;
        if (!spells.IsEmpty && double.IsNaN(spells[^1].EndTime))
            spells = spells.SetItem(spells.Count - 1, spells[^1] with { EndTime = boundary, EndLap = lastLap });
        spells = spells.Add(new DriverSpell { DriverId = newDriver, StartTime = boundary, StartLap = lastLap, Method = p.Method });
        en = en with { DriverSpells = spells, CurrentDriverId = newDriver };

        if (visitIndex >= 0)
        {
            var v = en.Visits[visitIndex];
            en = en with
            {
                Visits = en.Visits.SetItem(visitIndex, v with
                {
                    DriverBefore = v.DriverBefore >= 0 ? v.DriverBefore : oldDriver,
                    DriverAfter = newDriver,
                }),
            };
            en = StintReducer.RebindStintStart(en, p.VisitNumber, oldDriver, newDriver);
        }
        en = StintReducer.AddDriver(en, newDriver);

        s = ReducerCommon.Put(s, en, t);
        return ReducerCommon.Log(s, in h, en.EntryId, Math.Max(0, p.VisitNumber));
    }

    public static RaceHistoryState? OwnEntryAssigned(RaceHistoryState s, in RaceEvent e)
    {
        var h = e.Header;
        var p = e.PayloadAs<OwnEntryAssignedPayload>();
        int entryId = h.EntryId;
        switch (p.Source)
        {
            case OwnEntrySource.Auto:
            {
                // Once per timeline, and only a real participant (05 §3.2, SC-20). Any decision of the user — a choice or
                // an explicit clear (EntryId −1, DL-021) — stands: Auto never overrides it, even when it left no entry.
                if (s.OwnEntryId is not null || s.OwnEntrySource == OwnEntrySource.User) return s;
                // The extractor knows only the CarIdx slot (PlayerCarIdx): resolved through the slot map like every other
                // extractor event (05 §3.1, DL-042); the router's Auto already carries the EntryId.
                entryId = RaceReducer.ResolveEntryId(s, h.EntryId, h.CarIdx);
                if (entryId < 0) return s;
                var identity = s.Entries[entryId].Identity;
                if (identity.IsSpectator || identity.IsPaceCar) return s;
                break;
            }
            case OwnEntrySource.User:
                if (entryId >= s.Entries.Length) return s;
                break;
            default:
                return s;
        }

        int? own = entryId >= 0 ? entryId : null;
        if (own == s.OwnEntryId && s.OwnEntrySource == p.Source) return s;
        s = s with { OwnEntryId = own, OwnEntrySource = p.Source };
        return ReducerCommon.Log(s, in h, entryId, 0);
    }

    public static RaceHistoryState? WatchlistChanged(RaceHistoryState s, in RaceEvent e)
    {
        var h = e.Header;
        if (h.EntryId < 0 || h.EntryId >= s.Entries.Length) return s;
        var watched = e.PayloadAs<WatchlistChangedPayload>().Watched;
        var list = watched ? s.Watchlist.Add(h.EntryId) : s.Watchlist.Remove(h.EntryId);
        return ReferenceEquals(list, s.Watchlist) ? s : s with { Watchlist = list };
    }

    // ------------------------------------------------------------------ helpers

    public static int FindEntry(RaceHistoryState s, EntryKey key)
    {
        if (key.Kind == EntryKeyKind.Unknown) return -1;
        var entries = s.Entries;
        for (int i = 0; i < entries.Length; i++)
            if (entries[i].Identity.Key == key) return i;
        return -1;
    }

    public static int FindDriver(RaceHistoryState s, DriverKey key)
    {
        if (key.Kind == DriverKeyKind.Unknown) return -1;
        var drivers = s.Drivers;
        for (int i = 0; i < drivers.Length; i++)
            if (drivers[i].Identity.Key == key) return i;
        return -1;
    }

    /// <summary><c>DriverKey → DriverId</c>: index of the first registration; a key without a level is never shared.</summary>
    public static (RaceHistoryState, int) RegisterDriver(RaceHistoryState s, DriverIdentity identity, int entryId)
    {
        int id = FindDriver(s, identity.Key);
        if (id >= 0) return (s, id);
        id = s.Drivers.Length;
        return (s with { Drivers = s.Drivers.Add(new DriverRecord(id, identity, entryId)) }, id);
    }

    /// <summary>Number of the last lap completed at or before <paramref name="t"/>; the coverage start lap when none.</summary>
    private static int LastLapAt(EntryHistory en, double t)
    {
        var laps = en.Laps;
        for (int i = laps.Count - 1; i >= 0; i--)
            if (double.IsNaN(laps[i].CrossingTime) || laps[i].CrossingTime <= t) return laps[i].LapNumber;
        return en.Coverage.StartLap;
    }

    private static int SlotOf(int headerCarIdx, int identityCarIdx)
    {
        int c = headerCarIdx >= 0 ? headerCarIdx : identityCarIdx;
        return c >= 0 && c < LiveRaceSample.MaxCars ? c : -1;
    }

    /// <summary>
    /// Slot-level keys carry the Seq of their first registration (05 §3.1). The history thread stamps it; when it did not
    /// (FirstSeq = 0), the current holder with the same slot and number keeps its key, otherwise this event's Seq is used.
    /// </summary>
    private static EntryIdentity StampSlotKey(RaceHistoryState s, EntryIdentity identity, int carIdx, long seq)
    {
        var key = identity.Key;
        if (key.Kind != EntryKeyKind.Slot || key.FirstSeq != 0) return identity;
        int holder = carIdx >= 0 ? s.EntryIdByCarIdx[carIdx] : -1;
        if (holder >= 0)
        {
            var hk = s.Entries[holder].Identity.Key;
            if (hk.Kind == EntryKeyKind.Slot && hk.CarIdx == key.CarIdx && string.Equals(hk.CarNumber, key.CarNumber, StringComparison.Ordinal))
                return identity with { Key = hk };
        }
        return seq == 0 ? identity : identity with { Key = key with { FirstSeq = seq } };
    }

    private static RaceHistoryState Register(RaceHistoryState s, EntryIdentity identity, int carIdx, in RaceEventHeader h)
    {
        int id = s.Entries.Length;
        double t = h.SessionTime;
        bool late = GapReducer.HasLateJoin(s);
        int startLap = late ? -1 : 0;

        int driverId = -1;
        if (identity.Driver is not null) (s, driverId) = RegisterDriver(s, identity.Driver, id);

        var coverage = new HistoryCoverage
        {
            Flags = late ? CoverageFlags.PartialStart : CoverageFlags.Full,
            StartSessionTime = t,
            StartLap = startLap,
        };
        var spells = driverId >= 0
            // The initial driver is not a change: method Unknown.
            ? ImmutableList.Create(new DriverSpell { DriverId = driverId, StartTime = t, StartLap = startLap })
            : ImmutableList<DriverSpell>.Empty;

        var entry = new EntryHistory(
            id, identity, EntryStatus.Unknown,
            ImmutableList<LapRecord>.Empty, ImmutableList<PitVisit>.Empty, ImmutableList<StintRecord>.Empty,
            spells, TireHistory.Empty, coverage)
        {
            Slots = carIdx >= 0 ? ImmutableList.Create(new SlotSpan(carIdx, h.Seq)) : ImmutableList<SlotSpan>.Empty,
            CurrentDriverId = driverId,
            FirstSeenSessionTime = t,
            LastSeenSessionTime = t,
        };
        entry = StintReducer.Open(entry, 0, t, startLap, coverage.Flags);

        s = s with { Entries = s.Entries.Add(entry) };
        return carIdx >= 0 ? s with { EntryIdByCarIdx = s.EntryIdByCarIdx.SetItem(carIdx, id) } : s;
    }

    /// <summary>
    /// The identity in <paramref name="carIdx"/> ended (05 §3.3): open visit → "end unknown", open stint → "end unknown",
    /// driver spell ends at the last time the entry was seen, slot span ends at this Seq, status Left.
    /// </summary>
    private static RaceHistoryState CloseSlotHolder(RaceHistoryState s, int carIdx, in RaceEventHeader h)
    {
        int old = s.EntryIdByCarIdx[carIdx];
        var en = s.Entries[old];

        en = PitReducer.CloseOpenVisitUnknown(en);
        en = StintReducer.CloseUnknown(en);

        var spells = en.DriverSpells;
        if (!spells.IsEmpty && double.IsNaN(spells[^1].EndTime))
            spells = spells.SetItem(spells.Count - 1, spells[^1] with { EndTime = en.LastSeenSessionTime, EndLap = ReducerCommon.LastLapNumber(en) });

        en = en with
        {
            DriverSpells = spells,
            Slots = CloseSpan(en.Slots, carIdx, h.Seq),
            Status = EntryStatus.Left,
            Coverage = en.Coverage with { Flags = en.Coverage.Flags | CoverageFlags.PartialEnd },
        };
        return s with
        {
            Entries = s.Entries.SetItem(old, en),
            EntryIdByCarIdx = s.EntryIdByCarIdx.SetItem(carIdx, -1),
        };
    }

    /// <summary>A known entry appears in another slot (rejoin): its old slot ends, it holds the new one.</summary>
    private static RaceHistoryState MoveToSlot(RaceHistoryState s, int id, int carIdx, in RaceEventHeader h)
    {
        if (s.EntryIdByCarIdx[carIdx] >= 0 && s.EntryIdByCarIdx[carIdx] != id) s = CloseSlotHolder(s, carIdx, in h);

        var map = s.EntryIdByCarIdx;
        var en = s.Entries[id];
        var slots = en.Slots;
        for (int c = 0; c < map.Length; c++)
        {
            if (map[c] != id) continue;
            map = map.SetItem(c, -1);
            slots = CloseSpan(slots, c, h.Seq);
        }
        slots = slots.Add(new SlotSpan(carIdx, h.Seq));
        map = map.SetItem(carIdx, id);

        en = en with { Slots = slots, Status = en.Status == EntryStatus.Left ? EntryStatus.Unknown : en.Status };
        // Its history while away is unknown: a new stint whose beginning was not seen.
        if (StintReducer.OpenIndex(en) < 0 && PitReducer.OpenVisitIndex(en) < 0)
            en = StintReducer.Open(en, 0, h.SessionTime, ReducerCommon.LastLapNumber(en), CoverageFlags.PartialStart);

        s = s with { EntryIdByCarIdx = map };
        return ReducerCommon.Put(s, en, h.SessionTime);
    }

    private static ImmutableList<SlotSpan> CloseSpan(ImmutableList<SlotSpan> slots, int carIdx, long seq)
    {
        for (int i = slots.Count - 1; i >= 0; i--)
            if (slots[i].CarIdx == carIdx && slots[i].ToSeq == long.MaxValue)
                return slots.SetItem(i, slots[i] with { ToSeq = seq });
        return slots;
    }
}
