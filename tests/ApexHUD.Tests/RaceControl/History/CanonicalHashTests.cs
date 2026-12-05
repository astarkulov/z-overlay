using System.Collections.Immutable;
using System.IO;
using System.Reflection;
using System.Text;
using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.RaceControl.History;
using Xunit;

namespace ApexHUD.Tests.RaceControl.History;

/// <summary>
/// HIST-01: CanonicalHash (05 §9.3). Oracles are invariants (12 §3 в): equal projections → equal hash whatever the
/// insertion order of sets and dictionaries; any changed field → another hash; the runtime status is outside the hash;
/// the hash code does not depend on the reducers.
/// </summary>
public class CanonicalHashTests
{
    private static readonly Guid G1 = new("00000000-0000-4000-8000-000000000011");
    private static readonly Guid G2 = new("00000000-0000-4000-8000-000000000022");
    private static readonly Guid G3 = new("00000000-0000-4000-8000-000000000033");

    private static ManualObservation Obs(Guid id, int entry, int visit, string? note) => new()
    {
        ObservationId = id,
        EntryId = entry,
        VisitNumber = visit,
        Marks = new ObservationMarks { Kinds = ObservationKindSet.FourTyres },
        Note = note,
        CreatedUtc = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc),
        CreatedSessionTime = 600,
        Revisions = ImmutableList.Create(new ObservationRevision(30, ObservationRevisionKind.Added, new ObservationMarks { Kinds = ObservationKindSet.FourTyres }, note, 600)),
    };

    /// <summary>A state with every kind of projection filled: the fold of the rich script plus observations.</summary>
    private static RaceHistoryState Populated(params Guid[] order)
    {
        var st = Script.RichRace().Fold();
        var obs = ImmutableDictionary<Guid, ManualObservation>.Empty;
        foreach (var id in order.Length == 0 ? new[] { G1, G2, G3 } : order)
            obs = obs.Add(id, Obs(id, id == G2 ? 1 : 0, 1, id == G3 ? null : "note " + id.ToString("N")[^2..]));
        return st with { Observations = obs };
    }

    [Fact]
    public void Hash_is_64_lower_case_hex_digits_and_stable_across_calls()
    {
        var st = Populated();
        var h = CanonicalHash.Compute(st);
        Assert.Matches("^[0-9a-f]{64}$", h);
        Assert.Equal(h, CanonicalHash.Compute(st));
    }

    [Fact]
    public void Equal_projections_built_separately_have_equal_hashes()
    {
        Assert.Equal(CanonicalHash.Compute(Populated()), CanonicalHash.Compute(Populated()));
        Assert.Equal(CanonicalHash.Compute(Script.Empty), CanonicalHash.Compute(RaceHistoryState.Empty(Script.Timeline)));
    }

    [Fact]
    public void Hash_does_not_depend_on_dictionary_or_set_order()
    {
        var a = Populated(G1, G2, G3);
        var b = Populated(G3, G1, G2);
        // Another route to the same dictionary: a comparer with inverted hash codes enumerates in another order.
        var builder = ImmutableDictionary.CreateBuilder<Guid, ManualObservation>(EqualityComparer<Guid>.Create((x, y) => x == y, x => ~x.GetHashCode()));
        foreach (var id in new[] { G2, G3, G1 }) builder.Add(id, a.Observations[id]);
        var c = a with { Observations = builder.ToImmutable() };
        Assert.NotEqual(a.Observations.Keys.ToArray(), c.Observations.Keys.ToArray());   // precondition: orders differ

        var wa = a with { Watchlist = ImmutableHashSet.Create(1, 5, 9) };
        var wb = b with { Watchlist = ImmutableHashSet.Create(9, 1).Add(5) };
        var wc = c with { Watchlist = ImmutableHashSet.Create(EqualityComparer<int>.Create((x, y) => x == y, x => -x), 5, 9, 1) };
        Assert.NotEqual(wa.Watchlist.ToArray(), wc.Watchlist.ToArray());                // precondition: orders differ

        string ha = CanonicalHash.Compute(wa);
        Assert.Equal(ha, CanonicalHash.Compute(wb));
        Assert.Equal(ha, CanonicalHash.Compute(wc));
    }

    [Fact]
    public void Runtime_status_is_not_part_of_the_hash()
    {
        var st = Populated();
        var rt = st with
        {
            Runtime = new HistoryRuntimeStatus
            {
                Recording = RecordingState.MemoryOnly,
                MemoryOnlyReason = MemoryOnlyReason.DiskFull,
                DurableSeq = 99,
                Stopped = true,
                Recovered = true,
                ObservationDurability = ImmutableDictionary<Guid, DurabilityState>.Empty.Add(G1, DurabilityState.Durable),
            },
        };
        Assert.Equal(CanonicalHash.Compute(st), CanonicalHash.Compute(rt));
        Assert.DoesNotContain("HistoryRuntimeStatus", Encoding.UTF8.GetString(CanonicalHash.Serialize(rt)));
    }

    [Fact]
    public void Any_changed_field_changes_the_hash()
    {
        var st = Populated();
        var en0 = st.Entries[0];
        var lap = en0.Laps[2];
        var variants = new (string Name, RaceHistoryState State)[]
        {
            ("LastSeq", st with { LastSeq = st.LastSeq + 1 }),
            ("LastSessionTime", st with { LastSessionTime = st.LastSessionTime + 0.001 }),
            ("TimelineId", st with { Timeline = st.Timeline with { TimelineId = G1 } }),
            ("RaceKey.RunNumber", st with { Timeline = st.Timeline with { RaceKey = RaceKey.Simulation("hist-01", 2) } }),
            ("OwnEntryId", st with { OwnEntryId = 1 }),
            ("OwnEntryId null", st with { OwnEntryId = null }),
            ("OwnEntrySource", st with { OwnEntrySource = OwnEntrySource.User }),
            ("Watchlist", st with { Watchlist = st.Watchlist.Add(0) }),
            ("EntryIdByCarIdx", st with { EntryIdByCarIdx = st.EntryIdByCarIdx.SetItem(63, 0) }),
            ("Counters", st with { Counters = st.Counters with { DuplicatesSkipped = 1 } }),
            ("Session.Names", st with { Session = st.Session! with { Names = new SessionDescriptor { TrackName = "Other" } } }),
            ("Session.Start", st with { Session = st.Session! with { Start = st.Session.Start with { LapsTotal = 99 } } }),
            ("FlagPeriods", st with { FlagPeriods = st.FlagPeriods.SetItem(0, st.FlagPeriods[0] with { Flags = 1 }) }),
            ("Gaps", st with { Gaps = st.Gaps.SetItem(0, st.Gaps[0] with { Dropped = 1 }) }),
            ("EventLog", st with { EventLog = st.EventLog.RemoveAt(0) }),
            ("Drivers", st with { Drivers = st.Drivers.SetItem(0, st.Drivers[0] with { EntryId = 1 }) }),
            ("Driver name", st with { Drivers = st.Drivers.SetItem(0, st.Drivers[0] with { Identity = st.Drivers[0].Identity with { DisplayName = "X" } }) }),
            ("Lap time", Replace(st, en0 with { Laps = en0.Laps.SetItem(2, lap with { LapTime = lap.LapTime + 1e-9 }) })),
            ("Lap flags", Replace(st, en0 with { Laps = en0.Laps.SetItem(2, lap with { Flags = lap.Flags ^ LapFlags.Tow }) })),
            ("Lap source", Replace(st, en0 with { Laps = en0.Laps.SetItem(2, lap with { Source = LapTimeSource.CrossingDelta }) })),
            ("Visit", Replace(st, en0 with { Visits = en0.Visits.SetItem(0, en0.Visits[0] with { LaneLossSeconds = 12.5 }) })),
            ("Stint", Replace(st, en0 with { Stints = en0.Stints.SetItem(0, en0.Stints[0] with { CleanLaps = 0 }) })),
            ("Spell", Replace(st, en0 with { DriverSpells = en0.DriverSpells.SetItem(0, en0.DriverSpells[0] with { Method = DriverChangeMethod.Manual }) })),
            ("Coverage", Replace(st, en0 with { Coverage = en0.Coverage with { BackfilledLaps = 7 } })),
            ("Status", Replace(st, en0 with { Status = EntryStatus.Garage })),
            ("Slots", Replace(st, en0 with { Slots = en0.Slots.Add(new SlotSpan(9, 50)) })),
            ("PitServices", Replace(st, en0 with { PitServices = ImmutableList<PitServiceObservation>.Empty })),
            ("Tires", Replace(st, en0 with { Tires = TireHistory.Empty with { FrontLeft = new WheelAgeBasis(1, -1, -1) } })),
            ("Identity number", Replace(st, en0 with { Identity = en0.Identity with { CarNumber = "7" } })),
            ("LastSeen", Replace(st, en0 with { LastSeenSessionTime = en0.LastSeenSessionTime + 1 })),
            ("Observation note", st with { Observations = st.Observations.SetItem(G1, st.Observations[G1] with { Note = "other" }) }),
            ("Observation marks", st with { Observations = st.Observations.SetItem(G1, st.Observations[G1] with { Marks = new ObservationMarks { Kinds = ObservationKindSet.Missed } }) }),
            ("Observation revisions", st with { Observations = st.Observations.SetItem(G1, st.Observations[G1] with { Revisions = ImmutableList<ObservationRevision>.Empty }) }),
            ("Observation removed", st with { Observations = st.Observations.Remove(G3) }),
        };

        var hashes = new HashSet<string> { CanonicalHash.Compute(st) };
        foreach (var (name, state) in variants)
            Assert.True(hashes.Add(CanonicalHash.Compute(state)), name + ": hash did not change (or collided)");
    }

    [Fact]
    public void List_order_is_part_of_the_projection()
    {
        var st = Populated();
        var two = st with
        {
            Gaps = ImmutableList.Create(
                new GapPeriod(GapReason.SourceLost, 1, 2, 0, 0, 0, 0, 1),
                new GapPeriod(GapReason.Reconnect, 3, 4, 0, 0, 0, 0, 2)),
        };
        var swapped = two with { Gaps = ImmutableList.Create(two.Gaps[1], two.Gaps[0]) };
        Assert.NotEqual(CanonicalHash.Compute(two), CanonicalHash.Compute(swapped));
    }

    [Fact]
    public void Doubles_are_canonical_all_nans_equal_and_negative_zero_equals_zero()
    {
        var st = Populated();
        var en0 = st.Entries[0];
        double otherNan = BitConverter.Int64BitsToDouble(unchecked((long)0xFFF8000000000123UL));
        Assert.True(double.IsNaN(otherNan));
        var nanA = Replace(st, en0 with { Coverage = en0.Coverage with { StartSessionTime = double.NaN } });
        var nanB = Replace(st, en0 with { Coverage = en0.Coverage with { StartSessionTime = otherNan } });
        var zero = Replace(st, en0 with { Coverage = en0.Coverage with { StartSessionTime = 0.0 } });
        var negZero = Replace(st, en0 with { Coverage = en0.Coverage with { StartSessionTime = -0.0 } });

        Assert.Equal(CanonicalHash.Compute(nanA), CanonicalHash.Compute(nanB));
        Assert.Equal(CanonicalHash.Compute(zero), CanonicalHash.Compute(negZero));
        Assert.NotEqual(CanonicalHash.Compute(nanA), CanonicalHash.Compute(zero));   // unknown is not 0 (04 §3)
    }

    [Fact]
    public void Serialization_names_every_stored_property_of_the_projection_types()
    {
        // Independent walk over the contract types: every public settable instance property must appear by name.
        var text = Encoding.UTF8.GetString(CanonicalHash.Serialize(Populated()));
        var types = new[]
        {
            typeof(RaceHistoryState), typeof(TimelineInfo), typeof(RaceKey), typeof(RaceSessionRecord), typeof(SessionStartedPayload),
            typeof(SessionDescriptor), typeof(EntryHistory), typeof(EntryIdentity), typeof(EntryKey), typeof(DriverIdentity),
            typeof(DriverKey), typeof(LapRecord), typeof(PitVisit), typeof(StintRecord), typeof(DriverSpell), typeof(DriverRecord),
            typeof(TireHistory), typeof(WheelAgeBasis), typeof(HistoryCoverage), typeof(SlotSpan), typeof(PitServiceObservation),
            typeof(RefuelObservedPayload), typeof(OwnPitServicePayload), typeof(FlagPeriod), typeof(GapPeriod), typeof(ManualObservation),
            typeof(ObservationMarks), typeof(ObservationRevision), typeof(EventLogEntry), typeof(HistoryCounters),
        };
        foreach (var t in types)
        {
            Assert.Contains(t.FullName!, text);
            foreach (var p in t.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (p.SetMethod is null) continue;                                 // computed
                if (t == typeof(RaceHistoryState) && p.Name == nameof(RaceHistoryState.Runtime)) continue;
                Assert.True(text.Contains(p.Name, StringComparison.Ordinal), t.Name + "." + p.Name + " is not serialized");
            }
        }
    }

    [Fact]
    public void CanonicalHash_source_does_not_use_reducer_code()
    {
        var path = Path.Combine(Script.RepoRoot(), "Core", "RaceControl", "History", "CanonicalHash.cs");
        var code = ReducerTests.StripComments(File.ReadAllText(path));
        Assert.DoesNotContain("Reducer", code, StringComparison.Ordinal);
        Assert.DoesNotContain("Apply", code, StringComparison.Ordinal);
        // Not via reflection either: the namespace of the reducers is never named.
        Assert.DoesNotMatch(@"History\s*\.\s*Reducers", code);
    }

    private static RaceHistoryState Replace(RaceHistoryState st, EntryHistory en) => st with { Entries = st.Entries.SetItem(en.EntryId, en) };
}
