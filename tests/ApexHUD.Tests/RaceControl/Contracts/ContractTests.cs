using System.Collections.Immutable;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.Telemetry;
using Xunit;

namespace ApexHUD.Tests.RaceControl.Contracts;

/// <summary>
/// CORE-01: contracts v1 of Race Control. Expected values are literals taken from the documents
/// (docs/race-control/03 §2, 04 §5, 04 §6.1, 05 §4, 05 §7.5, 06 §14, 10 §12) or sizes computed by hand
/// from the declared field layout (comments show the arithmetic) — never from the code under test.
/// </summary>
[Collection("AllocationSensitive")] // DL-020, QA-12: zero-allocation assertions run without parallel tests
public class ContractTests
{
    // ---------------------------------------------------------------- fixed size (05 §7.1)

    [Fact]
    public void EventStructs_HaveFixedSizes()
    {
        // RaceEventHeader, sequential: Seq long @0 (8) | ExtractorSeq uint @8 (4) | Kind ushort @12 (2) | SchemaVersion byte @14
        // | pad @15 | SessionTime double @16 (8) | SessionNum @24 | EntryId @28 | CarIdx @32 | Origin byte @36 | Quality byte @37
        // = 38 → rounded to the 8-byte alignment = 40.
        Assert.Equal(40, Unsafe.SizeOf<RaceEventHeader>());
        // RaceEventSource: long 8 + int 4 + int 4 + byte + byte = 18 → 24.
        Assert.Equal(24, Unsafe.SizeOf<RaceEventSource>());
        // Payload union: declared Size = 96 (the largest payload, PitVisitCompleted: 10 doubles + 3 ints + 2 bytes = 94 → 96).
        Assert.Equal(96, Unsafe.SizeOf<RaceEventPayload>());
        Assert.Equal(96, Unsafe.SizeOf<PitVisitCompletedPayload>());
        // RaceEventDraft: header 40 + source 24 + payload 96 + one object reference 8 = 168.
        Assert.Equal(168, Unsafe.SizeOf<RaceEventDraft>());
        // RaceEvent: header 40 + payload 96 + reference 8 = 144.
        Assert.Equal(144, Unsafe.SizeOf<RaceEvent>());
    }

    [Fact]
    public void EveryPayload_IsUnmanaged_AndFitsTheUnion()
    {
        var sizeOf = typeof(Unsafe).GetMethod(nameof(Unsafe.SizeOf))!;
        var hasRefs = typeof(RuntimeHelpers).GetMethod(nameof(RuntimeHelpers.IsReferenceOrContainsReferences))!;
        foreach (var kind in RaceEventCatalog.All)
        {
            var type = RaceEventCatalog.PayloadTypeOf(kind);
            Assert.True(type.IsValueType, $"{kind}: payload must be a struct");
            Assert.False((bool)hasRefs.MakeGenericMethod(type).Invoke(null, null)!, $"{kind}: payload must not hold references");
            int size = (int)sizeOf.MakeGenericMethod(type).Invoke(null, null)!;
            Assert.True(size <= 96, $"{kind}: payload {size} B > union 96 B");
        }
    }

    [Fact]
    public void LiveRaceSample_CarsFitBudgetB02()
    {
        // B-02 (11 §2): LiveRaceSample ≤ 8 KB per heavy tick → 64 cars × LiveCarSample ≤ 8192 B.
        Assert.True(64 * Unsafe.SizeOf<LiveCarSample>() <= 8192, $"LiveCarSample = {Unsafe.SizeOf<LiveCarSample>()} B");
        // Slots of the pipeline (01 P3-I05): the same 64 as phase 2.
        Assert.Equal(64, LiveRaceSample.MaxCars);
        Assert.Equal(SnapshotBuilder.MaxCars, LiveRaceSample.MaxCars);
    }

    // ---------------------------------------------------------------- explicit enum values

    [Fact]
    public void Catalog_KindsAndNumbers_AreFrozen()
    {
        // 05 §4.2, in catalog order; numbers frozen in contracts v1.
        var expected = new (string Name, int Value)[]
        {
            ("None", 0), ("RaceSessionStarted", 1), ("RaceSessionEnded", 2), ("EntryRegistered", 3), ("EntryIdentityChanged", 4),
            ("DriverChanged", 5), ("LapCompleted", 6), ("PitEntered", 7), ("PitStallReached", 8), ("PitStallLeft", 9),
            ("PitExited", 10), ("PitVisitCompleted", 11), ("RefuelObserved", 12), ("OwnPitServiceObserved", 13),
            ("RaceFlagChanged", 14), ("CarFlagChanged", 15), ("TelemetryGapDetected", 16), ("ResultsSnapshotObserved", 17),
            ("ManualObservationAdded", 18), ("ManualObservationCorrected", 19), ("ManualObservationRetracted", 20),
            ("ManualObservationReinstated", 21), ("OwnEntryAssigned", 22), ("WatchlistChanged", 23), ("StrategySnapshotRecorded", 24),
        };
        AssertEnum<RaceEventKind>(expected);
        Assert.Equal(typeof(ushort), Enum.GetUnderlyingType(typeof(RaceEventKind))); // 05 §4.1: ushort
    }

    [Fact]
    public void ValueOriginAndFreshness_AreAsIn03Section2()
    {
        AssertEnum<ValueOrigin>(new[]
        {
            ("Unknown", 0), ("Measured", 1), ("Observed", 2), ("Computed", 3), ("Estimated", 4), ("Predicted", 5),
            ("Manual", 6), ("UserAssumption", 7),
        });
        AssertEnum<Freshness>(new[] { ("Fresh", 0), ("Aging", 1), ("Stale", 2), ("Lost", 3) });
        Assert.Equal(typeof(byte), Enum.GetUnderlyingType(typeof(ValueOrigin)));
        Assert.Equal(typeof(byte), Enum.GetUnderlyingType(typeof(Freshness)));
        // 05 §4.1 / 03 §2.3: event quality flags.
        AssertEnum<EventQuality>(new[] { ("None", 0), ("Interpolated", 1), ("AfterGap", 2), ("Backfilled", 4), ("Inferred", 8), ("Partial", 16) });
    }

    [Fact]
    public void EveryPitWallMark_HasAnObservationKind()
    {
        // 04 §6.1: PW-01…PW-10; the value equals the PW number.
        var expected = new (string Name, int Value)[]
        {
            ("None", 0), ("JackedUp", 1), ("FourTyres", 2), ("TwoTyres", 3), ("Wheels", 4), ("TyresNotChanged", 5),
            ("RefuelSeen", 6), ("DriverChangeSeen", 7), ("RepairSeen", 8), ("Partial", 9), ("Missed", 10),
        };
        AssertEnum<ObservationKind>(expected);
        for (int pw = 1; pw <= 10; pw++)
            Assert.True(Enum.IsDefined((ObservationKind)pw), $"PW-{pw:00} has no ObservationKind");
    }

    [Fact]
    public void AmendmentEnums_AreAsSpecified()
    {
        // 06 §14.2 / amendment A.
        AssertEnum<DurabilityState>(new[] { ("Pending", 0), ("Durable", 1), ("Failed", 2), ("MemoryOnly", 3) });
        Assert.Equal(DurabilityState.Pending, default(DurabilityState)); // the default never claims "saved"
        // Manifest statuses (amendment A): Active, Closed, Recovered, Aborted, Incomplete.
        AssertEnum<TimelineStatus>(new[] { ("Unknown", 0), ("Active", 1), ("Closed", 2), ("Recovered", 3), ("Aborted", 4), ("Incomplete", 5) });
        // Recording state in HistoryState: Off, Recording, MemoryOnly.
        AssertEnum<RecordingState>(new[] { ("Off", 0), ("Recording", 1), ("MemoryOnly", 2) });
        // 04 §10 HistoryRecording: Off (default), LiveRaces.
        AssertEnum<HistoryRecordingMode>(new[] { ("Off", 0), ("LiveRaces", 1) });
        // 10 §12 / amendment E: Compact, Comfortable, Large (Ctrl+Alt+1…3).
        AssertEnum<DensityMode>(new[] { ("Compact", 1), ("Comfortable", 2), ("Large", 3) });
        // 05 §3.1 history spaces.
        AssertEnum<HistorySpace>(new[] { ("Unknown", 0), ("Live", 1), ("IracingReplay", 2), ("FilePlayback", 3), ("Simulation", 4), ("Demo", 5) });
        // 05 §5 replay mode.
        AssertEnum<ReplayMode>(new[] { ("NotReplay", 0), ("LiveEdge", 1), ("Replay", 2) });
        // 07 §2.3: priority order SdkLastLap > CrossingDelta > Unknown is the numeric order.
        Assert.True(LapTimeSource.SdkLastLap > LapTimeSource.CrossingDelta && LapTimeSource.CrossingDelta > LapTimeSource.Unknown);
        // 10 §12: UiScale 80…200 % in steps of 10, default 100 %.
        Assert.Equal(80, UiScaleLimits.MinPercent);
        Assert.Equal(200, UiScaleLimits.MaxPercent);
        Assert.Equal(10, UiScaleLimits.StepPercent);
        Assert.Equal(100, UiScaleLimits.DefaultPercent);
    }

    [Fact]
    public void EveryContractEnumMember_HasAnExplicitNumber()
    {
        int enums = 0;
        foreach (var (file, code) in ContractSources())
        {
            foreach (Match m in Regex.Matches(code, @"\benum\s+(\w+)\s*(?::\s*\w+\s*)?\{(?<body>[^}]*)\}"))
            {
                enums++;
                foreach (var raw in m.Groups["body"].Value.Split(','))
                {
                    var member = Regex.Replace(raw, @"\[[^\]]*\]", "").Trim();
                    if (member.Length == 0) continue;
                    Assert.True(Regex.IsMatch(member, @"^\w+\s*=\s*\S"),
                        $"{Path.GetFileName(file)}: enum {m.Groups[1].Value} member '{member}' has no explicit value");
                }
            }
        }
        Assert.True(enums >= 30, $"found only {enums} enums — the scan does not see the contracts");
    }

    // ---------------------------------------------------------------- catalog and natural keys (05 §4.2, §7.3)

    [Fact]
    public void EveryCatalogKind_HasPayloadStageAndNaturalKey()
    {
        // 05 §4.2: stage A for CarFlagChanged and StrategySnapshotRecorded, M for the rest.
        var advanced = new[] { RaceEventKind.CarFlagChanged, RaceEventKind.StrategySnapshotRecorded };
        Assert.Equal(24, RaceEventCatalog.All.Count);
        foreach (var kind in RaceEventCatalog.All)
        {
            Assert.NotNull(RaceEventCatalog.PayloadTypeOf(kind));
            Assert.Equal(advanced.Contains(kind) ? RaceStage.Advanced : RaceStage.Mvp, RaceEventCatalog.StageOf(kind));
            var e = Sample(kind, seq: 7, entryId: 3, carIdx: 5);
            var key = RaceEventKeys.Of(e);
            Assert.Equal(kind, key.Kind);
        }
    }

    [Fact]
    public void NaturalKeys_TreatRepeatsAsDuplicates()
    {
        // Same lap of the same entry, extracted again after a reconnect with a better time source and another Seq:
        // a duplicate by (EntryId, lap number) (05 §6.2, §7.3).
        var a = Lap(seq: 10, entryId: 4, lap: 37, lapTime: 104.31, LapTimeSource.CrossingDelta);
        var b = Lap(seq: 55, entryId: 4, lap: 37, lapTime: 104.28, LapTimeSource.SdkLastLap);
        Assert.Equal(RaceEventKeys.Of(a), RaceEventKeys.Of(b));

        // Pit events: (EntryId, visit) per kind.
        Assert.Equal(RaceEventKeys.Of(Pit(RaceEventKind.PitEntered, 11, 4, visit: 3)), RaceEventKeys.Of(Pit(RaceEventKind.PitEntered, 90, 4, visit: 3)));
        // Manual observation: ObservationId.
        var id = new Guid("0f0e0d0c-0b0a-0908-0706-050403020100");
        Assert.Equal(RaceEventKeys.Of(Added(1, id)), RaceEventKeys.Of(Added(2, id)));
        // Results reconciliation: SessionInfo version.
        Assert.Equal(RaceEventKeys.Of(Results(3, version: 12)), RaceEventKeys.Of(Results(9, version: 12)));
        // Entry registration: EntryKey — same team after a driver change.
        Assert.Equal(RaceEventKeys.Of(Registered(1, EntryKey.Team(910000001))), RaceEventKeys.Of(Registered(2, EntryKey.Team(910000001))));
        // Gap: (reason, from).
        Assert.Equal(RaceEventKeys.Of(Gap(1, GapReason.Reconnect, 40.0)), RaceEventKeys.Of(Gap(2, GapReason.Reconnect, 40.0)));
    }

    [Fact]
    public void NaturalKeys_TellDistinctEventsApart()
    {
        Assert.NotEqual(RaceEventKeys.Of(Lap(1, 4, 37, 104.0, LapTimeSource.SdkLastLap)), RaceEventKeys.Of(Lap(2, 4, 38, 104.0, LapTimeSource.SdkLastLap)));
        Assert.NotEqual(RaceEventKeys.Of(Lap(1, 4, 37, 104.0, LapTimeSource.SdkLastLap)), RaceEventKeys.Of(Lap(2, 5, 37, 104.0, LapTimeSource.SdkLastLap)));
        // Same (EntryId, visit) but a different kind of the visit sequence.
        Assert.NotEqual(RaceEventKeys.Of(Pit(RaceEventKind.PitEntered, 1, 4, 3)), RaceEventKeys.Of(Pit(RaceEventKind.PitExited, 2, 4, 3)));
        Assert.NotEqual(RaceEventKeys.Of(Pit(RaceEventKind.PitEntered, 1, 4, 3)), RaceEventKeys.Of(Pit(RaceEventKind.PitEntered, 2, 4, 4)));
        // Corrections, retractions, watchlist and own-entry changes are keyed by Seq: each one is new.
        var id = new Guid("0f0e0d0c-0b0a-0908-0706-050403020100");
        Assert.NotEqual(RaceEventKeys.Of(Retracted(5, id)), RaceEventKeys.Of(Retracted(6, id)));
        Assert.NotEqual(RaceEventKeys.Of(Added(1, id)), RaceEventKeys.Of(Added(1, new Guid("00000000-0000-0000-0000-000000000001"))));
        // EntryIdentityChanged: (CarIdx, Seq of the change).
        Assert.NotEqual(RaceEventKeys.Of(Sample(RaceEventKind.EntryIdentityChanged, 7, 3, 5)), RaceEventKeys.Of(Sample(RaceEventKind.EntryIdentityChanged, 8, 3, 5)));
        // Different EntryKey levels / ids.
        Assert.NotEqual(RaceEventKeys.Of(Registered(1, EntryKey.Team(910000001))), RaceEventKeys.Of(Registered(1, EntryKey.User(910000001))));
        Assert.NotEqual(RaceEventKeys.Of(Registered(1, EntryKey.Slot(7, "07", 12))), RaceEventKeys.Of(Registered(1, EntryKey.Slot(7, "7", 12))));
        // Gap: reason or start differ.
        Assert.NotEqual(RaceEventKeys.Of(Gap(1, GapReason.Reconnect, 40.0)), RaceEventKeys.Of(Gap(1, GapReason.SourceStale, 40.0)));
        Assert.NotEqual(RaceEventKeys.Of(Gap(1, GapReason.Reconnect, 40.0)), RaceEventKeys.Of(Gap(1, GapReason.Reconnect, 41.0)));
    }

    [Fact]
    public void EntryKey_CanonicalFormsAre05Section3()
    {
        // 05 §3.1: T{TeamID}, U{UserID}, C{CarIdx}:{CarNumber}:{first Seq}; CarNumber keeps leading zeros.
        Assert.Equal("T910000001", EntryKey.Team(910000001).Canonical);
        Assert.Equal("U900000002", EntryKey.User(900000002).Canonical);
        Assert.Equal("C7:007:1234", EntryKey.Slot(7, "007", 1234).Canonical);
        Assert.Throws<ArgumentOutOfRangeException>(() => EntryKey.Slot(64, "1", 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => EntryKey.Team(0));
    }

    [Fact]
    public void RaceKey_FactoriesKeepSpacesApart()
    {
        Assert.Equal(RaceKey.LiveOnline(12345, 2), RaceKey.LiveOnline(12345, 2));
        Assert.NotEqual(RaceKey.LiveOnline(12345, 2), RaceKey.IracingReplay(12345, 2)); // 05 §9.1: spaces never merge
        Assert.Throws<ArgumentOutOfRangeException>(() => RaceKey.LiveOnline(0, 2)); // offline needs the offline key
        var offline = RaceKey.LiveOffline(0, 77, 0xABCDEF, 12.5);
        Assert.Equal(0, offline.SubSessionId);
        Assert.Equal(HistorySpace.Live, offline.Space);
        Assert.False(default(RaceKey).IsDefined);
        Assert.True(RaceKey.Demo.IsDefined);
    }

    // ---------------------------------------------------------------- payload union and accessors

    [Fact]
    public void Payload_RoundTripsThroughTheUnion_AndChecksTheKind()
    {
        var lap = new LapCompletedPayload
        {
            LapNumber = 40, CrossingTime = 4012.30, LapTime = 100.0, Source = LapTimeSource.SdkLastLap,
            Position = 1, ClassPosition = 1, Flags = LapFlags.Clean,
        };
        var e = RaceEvent.Create(3, RaceEventKind.LapCompleted, 4012.30, 2, 0, 5, ValueOrigin.Measured, EventQuality.Interpolated, lap);
        var back = e.PayloadAs<LapCompletedPayload>();
        Assert.Equal(40, back.LapNumber);
        Assert.Equal(4012.30, back.CrossingTime);
        Assert.Equal(100.0, back.LapTime);
        Assert.Equal(LapTimeSource.SdkLastLap, back.Source);
        Assert.True(double.IsNaN(back.FuelUsedLiters)); // unknown stays NaN, not 0
        Assert.Throws<InvalidOperationException>(() => e.PayloadAs<PitTransitionPayload>());
        // Wrong payload type for the kind, wrong attachment, missing required attachment.
        Assert.Throws<InvalidOperationException>(() => RaceEventDraft.Create(RaceEventKind.PitEntered, 1, 0, 0, 0, ValueOrigin.Observed, EventQuality.None, lap));
        Assert.Throws<ArgumentException>(() => RaceEventDraft.Create(RaceEventKind.LapCompleted, 1, 0, 0, 0, ValueOrigin.Measured, EventQuality.None, lap, "note"));
        Assert.Throws<ArgumentNullException>(() => RaceEventDraft.Create(RaceEventKind.EntryRegistered, 1, 0, -1, 3, ValueOrigin.Measured, EventQuality.None, new EntryRegisteredPayload()));
        Assert.Throws<ArgumentOutOfRangeException>(() => RaceEventDraft.Create(RaceEventKind.LapCompleted, 1, 0, 0, 64, ValueOrigin.Measured, EventQuality.None, lap));
        // FromDraft assigns Seq (05 §7.2): starts at 1.
        var draft = RaceEventDraft.Create(RaceEventKind.LapCompleted, 1, 0, 0, 0, ValueOrigin.Measured, EventQuality.None, lap);
        Assert.Equal(0, draft.Header.Seq);
        Assert.Equal(17, RaceEvent.FromDraft(draft, 17).Seq);
        Assert.Throws<ArgumentOutOfRangeException>(() => RaceEvent.FromDraft(draft, 0));
    }

    // ---------------------------------------------------------------- kind check without allocation (DL-035)

    [Fact]
    public void InvalidKind_IsRejectedEverywhere_WithArgumentOutOfRange()
    {
        // 05 §4.2: the catalog is 1…24; None (0) is never an event. 25 is the first value past the catalog,
        // 9999 and 65535 (ushort.MaxValue) are far outside it.
        var lap = new LapCompletedPayload { LapNumber = 1, LapTime = 100.0 };
        var header = new RaceEventHeader(1, 0, RaceEventKind.LapCompleted, 1, 1.0, 0, 0, 0, ValueOrigin.Measured, EventQuality.None);
        foreach (var kind in new[] { RaceEventKind.None, (RaceEventKind)25, (RaceEventKind)9999, (RaceEventKind)ushort.MaxValue })
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => RaceEventDraft.Create(kind, 1, 0, 0, 0, ValueOrigin.Measured, EventQuality.None, lap));
            Assert.Throws<ArgumentOutOfRangeException>(() => RaceEvent.Create(1, kind, 1, 0, 0, 0, ValueOrigin.Measured, EventQuality.None, lap));
            Assert.Throws<ArgumentOutOfRangeException>(() => new RaceEvent(header with { Kind = kind }, default, null));
            var draft = new RaceEventDraft { Header = header with { Kind = kind } };
            Assert.Throws<ArgumentOutOfRangeException>(() => draft.PayloadAs<LapCompletedPayload>());
        }
        // The first (1) and the last (24) kinds of 05 §4.2 pass the kind check.
        Assert.Equal(RaceEventKind.RaceSessionStarted,
            RaceEventDraft.Create((RaceEventKind)1, 1, 0, -1, -1, ValueOrigin.Measured, EventQuality.None, new SessionStartedPayload()).Kind);
        Assert.Equal(RaceEventKind.StrategySnapshotRecorded,
            RaceEventDraft.Create((RaceEventKind)24, 1, 0, -1, -1, ValueOrigin.Computed, EventQuality.None, new StrategySnapshotRecordedPayload()).Kind);
    }

    [Fact]
    public void EventCreation_AfterGarbageCollection_AllocatesNothing()
    {
        // DL-035: Enum.IsDefined allocated 288 B on its first call after every garbage collection. Each call below is
        // measured alone, right after GC.Collect(), once the paths are warm (JIT, type initializers).
        var lap = new LapCompletedPayload { LapNumber = 40, LapTime = 100.0 };
        var gap = AccumulatedGap.Empty(sourceGeneration: 3).Add(100, 50.0);
        var warm = RaceEventDraft.Create(RaceEventKind.LapCompleted, 1, 0, 0, 0, ValueOrigin.Measured, EventQuality.None, lap);
        var warmEvent = RaceEvent.FromDraft(warm, 1);
        _ = warmEvent.PayloadAs<LapCompletedPayload>();
        _ = RaceEvent.Create(1, RaceEventKind.LapCompleted, 1, 0, 0, 0, ValueOrigin.Measured, EventQuality.None, lap);
        _ = gap.ToMarker(2);

        CollectGarbage();
        long before = GC.GetAllocatedBytesForCurrentThread();
        var draft = RaceEventDraft.Create(RaceEventKind.LapCompleted, 2, 0, 0, 0, ValueOrigin.Measured, EventQuality.None, lap);
        long createBytes = GC.GetAllocatedBytesForCurrentThread() - before;

        CollectGarbage();
        before = GC.GetAllocatedBytesForCurrentThread();
        var applied = RaceEvent.FromDraft(draft, 2);
        long fromDraftBytes = GC.GetAllocatedBytesForCurrentThread() - before;

        CollectGarbage();
        before = GC.GetAllocatedBytesForCurrentThread();
        var back = applied.PayloadAs<LapCompletedPayload>();
        long payloadAsBytes = GC.GetAllocatedBytesForCurrentThread() - before;

        CollectGarbage();
        before = GC.GetAllocatedBytesForCurrentThread();
        var direct = RaceEvent.Create(3, RaceEventKind.LapCompleted, 3, 0, 0, 0, ValueOrigin.Measured, EventQuality.None, lap);
        long eventCreateBytes = GC.GetAllocatedBytesForCurrentThread() - before;

        CollectGarbage();
        before = GC.GetAllocatedBytesForCurrentThread();
        var marker = gap.ToMarker(2);
        long markerBytes = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0, createBytes);
        Assert.Equal(0, fromDraftBytes);
        Assert.Equal(0, payloadAsBytes);
        Assert.Equal(0, eventCreateBytes);
        Assert.Equal(0, markerBytes);
        // The measured calls really produced events.
        Assert.Equal(RaceEventKind.LapCompleted, draft.Kind);
        Assert.Equal(2, applied.Seq);
        Assert.Equal(40, back.LapNumber);
        Assert.Equal(3, direct.Seq);
        Assert.Equal(RaceEventKind.TelemetryGapDetected, marker.Kind);
    }

    private static void CollectGarbage()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    // ---------------------------------------------------------------- RaceEventBuffer (05 §5, 11 §3.1, 05 §7.5)

    [Fact]
    public void RaceEventBuffer_WritesWithoutAllocating()
    {
        var buffer = new RaceEventBuffer();
        Assert.Equal(256, buffer.Capacity); // 05 §5
        var payload = new PitTransitionPayload { VisitNumber = 1, Lap = 12, LapDistPct = 0.95, Stall = StallDetection.StationaryInferred };

        // Warm-up: JIT and first-call paths.
        FillFrame(buffer, payload, 300);
        buffer.Clear();

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int frame = 0; frame < 10; frame++)
        {
            buffer.Clear();
            FillFrame(buffer, payload, 300); // 256 stored + 44 overflow per frame
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0, allocated);
        Assert.Equal(256, buffer.Count);
        Assert.Equal(44, buffer.OverflowCount);
    }

    [Fact]
    public void RaceEventBuffer_RecordsOverflowBounds_AndClearResets()
    {
        var buffer = new RaceEventBuffer(capacity: 2);
        var p = new PitTransitionPayload { VisitNumber = 1 };
        foreach (var t in new[] { 10.0, 11.0, 12.5, 9.5, 12.0 })
            buffer.TryAdd(RaceEventDraft.Create(RaceEventKind.PitEntered, t, 0, 0, 1, ValueOrigin.Observed, EventQuality.None, p));
        // First two stored, three refused with times 12.5, 9.5, 12.0 → bounds [9.5, 12.5].
        Assert.Equal(2, buffer.Count);
        Assert.Equal(3, buffer.OverflowCount);
        Assert.Equal(9.5, buffer.OverflowFromSessionTime);
        Assert.Equal(12.5, buffer.OverflowToSessionTime);
        Assert.Equal(10.0, buffer[0].Header.SessionTime);
        Assert.Equal(11.0, buffer.Items[1].Header.SessionTime);
        buffer.Clear();
        Assert.Equal(0, buffer.Count);
        Assert.Equal(0, buffer.OverflowCount);
        Assert.True(double.IsNaN(buffer.OverflowFromSessionTime));
    }

    // ---------------------------------------------------------------- accumulated gap (05 §7.5, amendment C)

    [Fact]
    public void AccumulatedGap_KeepsMinMaxBounds_AndCountsWithoutSaturation()
    {
        var gap = AccumulatedGap.Empty(sourceGeneration: 3);
        Assert.True(gap.IsEmpty);
        gap = gap.Add(100, 50.0).Add(101, 50.1).AddRange(95, 99, 5, 49.0, 49.9);
        Assert.Equal(95u, gap.FromExtractorSeq);
        Assert.Equal(101u, gap.ToExtractorSeq);
        Assert.Equal(49.0, gap.FromSessionTime);
        Assert.Equal(50.1, gap.ToSessionTime);
        Assert.Equal(7ul, gap.Dropped);
        Assert.Equal(3, gap.SourceGeneration);

        // u64: past uint.MaxValue without wrapping or saturating: 4294967295 + 2 = 4294967297.
        var big = new AccumulatedGap(1, 2, 1.0, 2.0, uint.MaxValue, 3).AddRange(3, 4, 2, 3.0, 4.0);
        Assert.Equal(4294967297ul, big.Dropped);

        // The marker carries the bounds (05 §7.1: TelemetryGapDetected{ChannelOverflow, from, to, dropped}).
        var marker = gap.ToMarker(sessionNum: 2);
        Assert.Equal(RaceEventKind.TelemetryGapDetected, marker.Kind);
        var p = marker.PayloadAs<TelemetryGapPayload>();
        Assert.Equal(GapReason.ChannelOverflow, p.Reason);
        Assert.Equal(95u, p.FromExtractorSeq);
        Assert.Equal(101u, p.ToExtractorSeq);
        Assert.Equal(49.0, p.FromSessionTime);
        Assert.Equal(50.1, p.ToSessionTime);
        Assert.Equal(7ul, p.Dropped);
        Assert.Equal(3, p.SourceGeneration);
        Assert.Equal(3, marker.Source.SourceGeneration);
        Assert.Equal(49.0, marker.Header.SessionTime);
        Assert.Throws<InvalidOperationException>(() => AccumulatedGap.Empty(1).ToMarker(0));
    }

    [Fact]
    public void ChannelState_CarriesTheAccumulatedGap()
    {
        // Amendment C: the channel state holds from/to ExtractorSeq and SessionTime, dropped u64, SourceGeneration.
        var props = typeof(RaceEventChannelState).GetProperties().Select(p => (p.Name, p.PropertyType)).ToList();
        Assert.Contains(("PendingGap", typeof(AccumulatedGap)), props);
        Assert.Contains(("DroppedTotal", typeof(ulong)), props);
        Assert.Contains(("SourceGeneration", typeof(long)), props);
        var gapProps = typeof(AccumulatedGap).GetProperties().Select(p => (p.Name, p.PropertyType)).ToList();
        Assert.Contains(("FromExtractorSeq", typeof(uint)), gapProps);
        Assert.Contains(("ToExtractorSeq", typeof(uint)), gapProps);
        Assert.Contains(("FromSessionTime", typeof(double)), gapProps);
        Assert.Contains(("ToSessionTime", typeof(double)), gapProps);
        Assert.Contains(("Dropped", typeof(ulong)), gapProps);
        Assert.Contains(("SourceGeneration", typeof(long)), gapProps);
        Assert.Equal(typeof(ulong), typeof(IRaceEventChannel).GetProperty(nameof(IRaceEventChannel.DroppedTotal))!.PropertyType);
    }

    // ---------------------------------------------------------------- views: RowModel (04 §5), density (10 §12)

    [Fact]
    public void RowModel_CoversTheMvpColumnsOf04Section5()
    {
        // 04 §5, stage M (LT-03: M as a tooltip). A: 05, 18, 32; O: 30, 31.
        var mvp = new[]
        {
            "LT-01", "LT-02", "LT-03", "LT-04", "LT-06", "LT-07", "LT-08", "LT-09", "LT-10", "LT-11", "LT-12", "LT-13", "LT-14",
            "LT-15", "LT-16", "LT-17", "LT-19", "LT-20", "LT-21", "LT-22", "LT-23", "LT-24", "LT-25", "LT-26", "LT-27", "LT-28",
            "LT-29", "LT-33", "LT-34", "LT-35",
        };
        var covered = typeof(RowModel).GetProperties()
            .SelectMany(p => p.GetCustomAttributes<TimingColumnAttribute>())
            .Select(a => a.ColumnId)
            .ToHashSet();
        foreach (var id in mvp) Assert.True(covered.Contains(id), $"RowModel has no property for {id}");
    }

    [Fact]
    public void RowModel_NumbersAreUnformatted_AndUnknownIsNotZero()
    {
        // Amendment E: numbers in RowModel are not formatted. Only identity texts are strings.
        var stringColumns = new[] { "CarNumber", "TeamName", "DriverName", "CarName", "ClassName" };
        foreach (var p in typeof(RowModel).GetProperties().Where(p => p.PropertyType == typeof(string)))
            Assert.Contains(p.Name, stringColumns);

        var row = new RowModel { EntryId = 0 };
        Assert.False(row.LastLap.IsKnown); // AC-M-05: unknown, not 0
        Assert.False(row.NetPosition.IsKnown);
        Assert.False(default(ValueCell).IsKnown);
        Assert.False(ValueCell.Unknown.IsKnown);
        Assert.Throws<ArgumentOutOfRangeException>(() => ValueCell.Known(0, ValueOrigin.Unknown, Freshness.Fresh));
        Assert.True(ValueCell.Known(0, ValueOrigin.Measured, Freshness.Fresh).IsKnown); // a real measured 0 stays a value
        Assert.Throws<ArgumentOutOfRangeException>(() => RangeCell.Known(3, 2, 4, ValueOrigin.Estimated, Freshness.Fresh, Strength.Weak));
        Assert.True(RangeCell.Known(2, 2, 3, ValueOrigin.Estimated, Freshness.Fresh, Strength.Medium).IsKnown); // E3 "2 (2–3)"
    }

    // ---------------------------------------------------------------- marks (04 §6, 10 §5.3)

    [Fact]
    public void ObservationMarks_FollowTheCompatibilityRules()
    {
        var jackedAndFour = new ObservationMarks { Kinds = ObservationKindSet.JackedUp | ObservationKindSet.FourTyres };
        Assert.True(jackedAndFour.IsConsistent); // PW-01 combines with tyre marks
        Assert.Equal(WheelSet.All, jackedAndFour.ChangedWheels);
        Assert.False(new ObservationMarks { Kinds = ObservationKindSet.FourTyres | ObservationKindSet.TyresNotChanged }.IsConsistent);
        Assert.False(new ObservationMarks { Kinds = ObservationKindSet.Missed | ObservationKindSet.RefuelSeen }.IsConsistent);
        Assert.True(new ObservationMarks { Kinds = ObservationKindSet.Missed }.IsConsistent);
        Assert.False(new ObservationMarks { Kinds = ObservationKindSet.TwoTyres }.IsConsistent); // preset required
        var left = new ObservationMarks { Kinds = ObservationKindSet.TwoTyres, TwoTyres = TwoTyrePreset.Left };
        Assert.Equal(WheelSet.FrontLeft | WheelSet.RearLeft, left.ChangedWheels);
        // PW-01 alone: nothing confirmed changed (04 §6.2 "поднимали ≠ 4 шины").
        Assert.Equal(WheelSet.None, new ObservationMarks { Kinds = ObservationKindSet.JackedUp }.ChangedWheels);
        Assert.False(default(ObservationMarks).IsConsistent);
        Assert.True(new ObservationMarks { Kinds = ObservationKindSet.RefuelSeen | ObservationKindSet.DriverChangeSeen | ObservationKindSet.RepairSeen, Repair = RepairKind.Long }.IsConsistent);
    }

    [Fact]
    public void Commands_ValidateTheirInvariants()
    {
        var marks = new ObservationMarks { Kinds = ObservationKindSet.FourTyres };
        var utc = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        new AddObservation(Guid.Parse("11111111-1111-1111-1111-111111111111"), 3, 14, marks, null, utc).Validate();
        Assert.Throws<ArgumentException>(() => new AddObservation(Guid.Empty, 3, 14, marks, null, utc).Validate());
        Assert.Throws<ArgumentException>(() => new AddObservation(Guid.NewGuid(), 3, 14, default, null, utc).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new AddObservation(Guid.NewGuid(), 3, 0, marks, null, utc).Validate());
        Assert.Throws<ArgumentException>(() => new AddObservation(Guid.NewGuid(), 3, 14, marks, null, new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Local)).Validate());
        new SetHistoryRecording(HistoryRecordingMode.LiveRaces).Validate();
        Assert.Throws<ArgumentOutOfRangeException>(() => new SetHistoryRecording((HistoryRecordingMode)9).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new SetWatch(-1, true).Validate());
    }

    // ---------------------------------------------------------------- persistence and history state (06 §14)

    [Fact]
    public void Persistence_InvariantsOfAmendmentA()
    {
        var key = RaceKey.LiveOnline(12345, 2);
        var ok = new RaceManifest { TimelineId = Guid.Parse("22222222-2222-2222-2222-222222222222"), RaceKey = key };
        Assert.Equal(1, ok.FormatVersion);
        Assert.Equal(TimelineStatus.Active, ok.Status);
        Assert.True(ok.IsValid);
        Assert.False((ok with { Status = TimelineStatus.Incomplete }).IsValid); // Incomplete needs a reason
        Assert.True((ok with { Status = TimelineStatus.Incomplete, IncompleteReason = IncompleteReason.FlushBudgetExceeded }).IsValid);
        Assert.False((ok with { IncompleteReason = IncompleteReason.Cancelled }).IsValid);

        Assert.True(new JournalPosition(1, 32) < new JournalPosition(1, 44));
        Assert.True(new JournalPosition(1, 900) < new JournalPosition(2, 32));
        Assert.Equal(new JournalPosition(1, 32), JournalPosition.Start); // 06 §3: 32-byte segment header

        var runtime = HistoryRuntimeStatus.Initial;
        Assert.Equal(RecordingState.Off, runtime.Recording); // 04 §10: off by default
        Assert.Equal(DurabilityState.Pending, runtime.DurabilityOf(Guid.Parse("33333333-3333-3333-3333-333333333333")));
        Assert.True(runtime.IsValid);
        Assert.False((runtime with { Recording = RecordingState.MemoryOnly }).IsValid); // MemoryOnly needs a reason
        Assert.True((runtime with { Recording = RecordingState.MemoryOnly, MemoryOnlyReason = MemoryOnlyReason.DiskFull }).IsValid);
    }

    [Fact]
    public void HistoryState_EmptyStateAndIncompleteTimeline()
    {
        var timeline = new TimelineInfo { TimelineId = Guid.Parse("44444444-4444-4444-4444-444444444444"), RaceKey = RaceKey.Simulation("sc-01", 1) };
        var s = RaceHistoryState.Empty(timeline);
        Assert.Equal(0, s.LastSeq);
        Assert.Empty(s.Entries);
        Assert.Null(s.OwnEntryId);
        Assert.Equal(64, s.EntryIdByCarIdx.Length);
        Assert.All(s.EntryIdByCarIdx, id => Assert.Equal(-1, id));
        Assert.Equal(HistorySpace.Simulation, s.Timeline.Space);
        Assert.False(s.Timeline.IsIncomplete);
        var incomplete = timeline with { Status = TimelineStatus.Incomplete, IncompleteReason = IncompleteReason.FlushBudgetExceeded };
        Assert.True(incomplete.IsIncomplete);
        Assert.Equal(IncompleteReason.FlushBudgetExceeded, incomplete.IncompleteReason);
    }

    // ---------------------------------------------------------------- no threads, IO, system time; doc references

    [Fact]
    public void Contracts_HaveNoThreadingIoOrSystemTime()
    {
        var forbidden = new[]
        {
            @"\bnew\s+Thread\b", @"\bThreadPool\b", @"\bTask\b", @"\bParallel\b", @"\bTimer\b", @"\block\s*\(", @"\bInterlocked\b",
            @"\bVolatile\.", @"\bMonitor\.", @"\bSystem\.IO\b", @"\bFile\.", @"\bDirectory\.", @"\bFileStream\b",
            @"\bDateTime(Offset)?\.(Now|UtcNow|Today)\b", @"\bStopwatch\b", @"\bEnvironment\.TickCount", @"\bRandom\b",
            @"\bHttpClient\b", @"\bSocket\b", @"\bProcess\b", @"\bDllImport\b", @"\bLibraryImport\b",
        };
        foreach (var (file, code) in ContractSources())
            foreach (var pattern in forbidden)
                Assert.False(Regex.IsMatch(code, pattern), $"{Path.GetFileName(file)} contains {pattern}");
    }

    [Fact]
    public void ContractFiles_ReferToDocumentSections()
    {
        var expectedFiles = new[]
        {
            "RaceEvent.cs", "RaceEventKind.cs", "Payloads.cs", "Identity.cs", "ValueOrigin.cs", "RaceEventBuffer.cs",
            "IRaceEventChannel.cs", "Views.cs", "LiveRaceSample.cs", "Commands.cs", "HistoryState.cs", "StrategySnapshot.cs",
            "RaceControlFrame.cs", "Persistence.cs",
        };
        var raw = Directory.GetFiles(ContractsDirectory(), "*.cs").ToDictionary(f => Path.GetFileName(f), f => File.ReadAllText(f));
        foreach (var name in expectedFiles)
        {
            Assert.True(raw.ContainsKey(name), $"missing {name}");
            Assert.Matches(@"\b\d\d §\d", raw[name]); // e.g. "05 §4.2"
        }
    }

    // ---------------------------------------------------------------- helpers

    private static void AssertEnum<T>(IEnumerable<(string Name, int Value)> expected) where T : struct, Enum
    {
        var actual = Enum.GetValues<T>().Select(v => (Enum.GetName(v)!, Convert.ToInt32(v))).ToList();
        Assert.Equal(expected.ToList(), actual);
    }

    private static void FillFrame(RaceEventBuffer buffer, in PitTransitionPayload payload, int count)
    {
        for (int i = 0; i < count; i++)
        {
            var draft = RaceEventDraft.Create(RaceEventKind.PitEntered, 1000.0 + i, 0, 2, 4, ValueOrigin.Observed, EventQuality.None, payload);
            buffer.TryAdd(in draft);
        }
    }

    private static string ContractsDirectory([CallerFilePath] string thisFile = "")
    {
        // tests/ApexHUD.Tests/RaceControl/Contracts/ContractTests.cs → repository root (4 levels up).
        var root = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", "..", ".."));
        var dir = Path.Combine(root, "Core", "RaceControl", "Contracts");
        Assert.True(Directory.Exists(dir), $"contracts folder not found: {dir}");
        return dir;
    }

    /// <summary>Contract sources with comments and string literals removed.</summary>
    private static IEnumerable<(string File, string Code)> ContractSources()
    {
        foreach (var file in Directory.GetFiles(ContractsDirectory(), "*.cs"))
        {
            var text = File.ReadAllText(file);
            text = Regex.Replace(text, @"/\*.*?\*/", "", RegexOptions.Singleline);
            text = Regex.Replace(text, @"//[^\n]*", "");
            text = Regex.Replace(text, "\"(?:[^\"\\\\]|\\\\.)*\"", "\"\"");
            yield return (file, text);
        }
    }

    private static RaceEvent Lap(long seq, int entryId, int lap, double lapTime, LapTimeSource source) =>
        RaceEvent.Create(seq, RaceEventKind.LapCompleted, 1000 + lap, 0, entryId, 1, ValueOrigin.Measured, EventQuality.None,
            new LapCompletedPayload { LapNumber = lap, LapTime = lapTime, Source = source });

    private static RaceEvent Pit(RaceEventKind kind, long seq, int entryId, int visit) =>
        RaceEvent.Create(seq, kind, 500 + seq, 0, entryId, 1, ValueOrigin.Observed, EventQuality.None, new PitTransitionPayload { VisitNumber = visit });

    private static RaceEvent Added(long seq, Guid id) =>
        RaceEvent.Create(seq, RaceEventKind.ManualObservationAdded, 600 + seq, 0, 2, -1, ValueOrigin.Manual, EventQuality.None,
            new ObservationAddedPayload { ObservationId = id, VisitNumber = 3, Marks = new ObservationMarks { Kinds = ObservationKindSet.FourTyres } });

    private static RaceEvent Retracted(long seq, Guid id) =>
        RaceEvent.Create(seq, RaceEventKind.ManualObservationRetracted, 600 + seq, 0, 2, -1, ValueOrigin.Manual, EventQuality.None,
            new ObservationRefPayload { ObservationId = id });

    private static RaceEvent Results(long seq, int version) =>
        RaceEvent.Create(seq, RaceEventKind.ResultsSnapshotObserved, 700 + seq, 0, -1, -1, ValueOrigin.Measured, EventQuality.None,
            new ResultsSnapshotPayload { SessionInfoVersion = version, RowCount = 0 }, new ResultsSnapshot(version, ImmutableArray<ResultsRow>.Empty));

    private static RaceEvent Registered(long seq, EntryKey key) =>
        RaceEvent.Create(seq, RaceEventKind.EntryRegistered, 10 + seq, 0, -1, 7, ValueOrigin.Measured, EventQuality.None,
            new EntryRegisteredPayload { KeyKind = key.Kind }, new EntryIdentity { Key = key, CarIdx = 7, CarNumber = "07" });

    private static RaceEvent Gap(long seq, GapReason reason, double from) =>
        RaceEvent.Create(seq, RaceEventKind.TelemetryGapDetected, from, 0, -1, -1, ValueOrigin.Observed, EventQuality.None,
            new TelemetryGapPayload { Reason = reason, FromSessionTime = from, ToSessionTime = from + 10 });

    /// <summary>A minimal valid event of any kind (for catalog-wide checks).</summary>
    private static RaceEvent Sample(RaceEventKind kind, long seq, int entryId, int carIdx)
    {
        const double t = 123.0;
        var o = ValueOrigin.Observed;
        var q = EventQuality.None;
        return kind switch
        {
            RaceEventKind.RaceSessionStarted => RaceEvent.Create(seq, kind, t, 0, -1, -1, o, q, new SessionStartedPayload { SubSessionId = 1 }, new SessionDescriptor()),
            RaceEventKind.RaceSessionEnded => RaceEvent.Create(seq, kind, t, 0, -1, -1, o, q, new SessionEndedPayload { Reason = SessionEndReason.Checkered }),
            RaceEventKind.EntryRegistered => Registered(seq, EntryKey.User(900000001)),
            RaceEventKind.EntryIdentityChanged => RaceEvent.Create(seq, kind, t, 0, entryId, carIdx, o, q, new EntryIdentityChangedPayload(),
                new EntryIdentity { Key = EntryKey.User(900000002), CarIdx = carIdx }),
            RaceEventKind.DriverChanged => RaceEvent.Create(seq, kind, t, 0, entryId, carIdx, o, q, new DriverChangedPayload { NewDriverId = 2, VisitNumber = 1 }),
            RaceEventKind.LapCompleted => Lap(seq, entryId, 5, 100, LapTimeSource.SdkLastLap),
            RaceEventKind.PitEntered or RaceEventKind.PitStallReached or RaceEventKind.PitStallLeft or RaceEventKind.PitExited => Pit(kind, seq, entryId, 1),
            RaceEventKind.PitVisitCompleted => RaceEvent.Create(seq, kind, t, 0, entryId, carIdx, o, q, new PitVisitCompletedPayload { VisitNumber = 1, Kind = VisitKind.Stop }),
            RaceEventKind.RefuelObserved => RaceEvent.Create(seq, kind, t, 0, entryId, carIdx, ValueOrigin.Measured, q, new RefuelObservedPayload { VisitNumber = 1 }),
            RaceEventKind.OwnPitServiceObserved => RaceEvent.Create(seq, kind, t, 0, entryId, carIdx, ValueOrigin.Measured, q, new OwnPitServicePayload { VisitNumber = 1 }),
            RaceEventKind.RaceFlagChanged => RaceEvent.Create(seq, kind, t, 0, -1, -1, ValueOrigin.Measured, q, new RaceFlagChangedPayload { NewFlags = 4 }),
            RaceEventKind.CarFlagChanged => RaceEvent.Create(seq, kind, t, 0, entryId, carIdx, ValueOrigin.Measured, q, new CarFlagChangedPayload()),
            RaceEventKind.TelemetryGapDetected => Gap(seq, GapReason.ChannelOverflow, t),
            RaceEventKind.ResultsSnapshotObserved => Results(seq, 3),
            RaceEventKind.ManualObservationAdded => Added(seq, Guid.Parse("55555555-5555-5555-5555-555555555555")),
            RaceEventKind.ManualObservationCorrected => RaceEvent.Create(seq, kind, t, 0, entryId, -1, ValueOrigin.Manual, q,
                new ObservationCorrectedPayload { ObservationId = Guid.Parse("55555555-5555-5555-5555-555555555555") }),
            RaceEventKind.ManualObservationRetracted => Retracted(seq, Guid.Parse("55555555-5555-5555-5555-555555555555")),
            RaceEventKind.ManualObservationReinstated => RaceEvent.Create(seq, kind, t, 0, entryId, -1, ValueOrigin.Manual, q,
                new ObservationRefPayload { ObservationId = Guid.Parse("55555555-5555-5555-5555-555555555555") }),
            RaceEventKind.OwnEntryAssigned => RaceEvent.Create(seq, kind, t, 0, entryId, -1, ValueOrigin.Manual, q, new OwnEntryAssignedPayload { Source = OwnEntrySource.User }),
            RaceEventKind.WatchlistChanged => RaceEvent.Create(seq, kind, t, 0, entryId, -1, ValueOrigin.Manual, q, new WatchlistChangedPayload { Watched = true }),
            RaceEventKind.StrategySnapshotRecorded => RaceEvent.Create(seq, kind, t, 0, -1, -1, ValueOrigin.Computed, q, new StrategySnapshotRecordedPayload { OwnLap = 3 }),
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
    }
}
