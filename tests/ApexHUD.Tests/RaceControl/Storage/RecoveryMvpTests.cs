using System.Collections.Immutable;
using System.IO;
using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.RaceControl.History;
using ApexHUD.Core.RaceControl.History.Reducers;
using ApexHUD.Core.RaceControl.Storage;
using Xunit;

namespace ApexHUD.Tests.RaceControl.Storage;

/// <summary>
/// STOR-05, T-STOR-14 and T-STOR-15 (06 §8.2, §14.2–§14.4, AC-M-20, AC-M-23 storage part): basic recovery without
/// checkpoints. Oracles (12 §3): (а) literals of 06 §8.2 and §14.3 (1 MiB, 2 GiB, + 1 h, 48 h, <c>*.corrupt-tail</c>) and
/// times computed by hand in the comments; (в) invariants — batch boundaries are the file lengths observed on disk after
/// each flush (never computed by the recovery), the saved tail equals the bytes the test appended, a second recovery
/// leaves every file as it was and folds to the same canonical hash. Everything runs in a temporary folder of the test.
/// </summary>
public class RecoveryMvpTests
{
    private static readonly DateTime SessionStart = new(2026, 12, 5, 12, 0, 0, DateTimeKind.Utc);

    /// <summary>A timeline whose every event is its own batch; returns the folder and the segment length after each batch.</summary>
    private static (string Dir, List<long> Boundaries) LineWithBoundaries(string root, IReadOnlyList<RaceEvent> events,
        DateTime? sessionStartedUtc = null, double sessionLength = double.NaN)
    {
        var r = RaceDirectory.CreateLine(root, StorageKit.TimelineA, StorageKit.OnlineKey, "Synthetic Ring", StorageKit.Created, sessionStartedUtc, sessionLength);
        Assert.True(r.Ok, r.Detail);
        var bounds = new List<long>();
        string seg = Path.Combine(r.Directory!, "events-000001.rcj");
        using (var w = JournalWriter.CreateNew(r.Directory!, StorageKit.TimelineA, StorageKit.WriterOptions()))
        {
            bounds.Add(new FileInfo(seg).Length);
            foreach (var e in events)
            {
                Assert.False(w.Append(e).HasFailed);
                Assert.False(w.Flush().HasFailed);
                bounds.Add(new FileInfo(seg).Length); // observed on disk
            }
        }
        return (r.Directory!, bounds);
    }

    private static List<RaceEvent> SixEvents() =>
    [
        StorageKit.SessionStarted(1),
        JournalKit.Lap(2, 3600.0),
        StorageKit.Mark(3, 3610.0, 1),
        JournalKit.Lap(4, 7200.0, lap: 2),
        StorageKit.Mark(5, 7210.0, 2),
        JournalKit.Flag(6, 7300.0, 9),
    ];

    private static string Fold(RecoveryResult r)
    {
        var info = new TimelineInfo { TimelineId = r.Line!.TimelineId, RaceKey = r.Line.RaceKey };
        return CanonicalHash.Compute(RaceReducer.ApplyAll(RaceHistoryState.Empty(info), r.Events));
    }

    private static void AssertSameEvents(IReadOnlyList<RaceEvent> expected, IReadOnlyList<RaceEvent> actual)
    {
        Assert.Equal(expected.Count, actual.Count);
        for (int i = 0; i < expected.Count; i++) JournalKit.AssertSame(expected[i], actual[i]);
    }

    private static readonly DateTime Now = new(2026, 12, 5, 22, 0, 0, DateTimeKind.Utc);

    // ================================================================ return after a long absence (06 §14.4)

    [Fact]
    public void A_timeline_written_before_and_after_a_long_absence_is_read_across_segments()
    {
        using var t = new TempLine();
        var before = SixEvents();
        string dir = StorageKit.MakeLine(t.Dir, StorageKit.TimelineA, StorageKit.OnlineKey, before, sessionStartedUtc: SessionStart, sessionLength: 86400);
        // The user came back 7 h of session time later (PC off): a new segment continues the Seq (06 §8.2 p.5).
        List<RaceEvent> after =
        [
            JournalKit.Gap(7, 7300.0, 32500.0),
            JournalKit.Lap(8, 32600.0, lap: 3),
            StorageKit.Mark(9, 32610.0, 3),
        ];
        StorageKit.Continue(dir, StorageKit.TimelineA, 7, after);
        File.SetLastWriteTimeUtc(Path.Combine(dir, "events-000001.rcj"), new DateTime(2026, 12, 5, 14, 5, 0, DateTimeKind.Utc));
        File.SetLastWriteTimeUtc(Path.Combine(dir, "events-000002.rcj"), new DateTime(2026, 12, 5, 21, 5, 0, DateTimeKind.Utc));

        // Back 8 h after the last write; the 24 h session runs until 2026-12-06 12:00 + 1 h margin.
        var now = new DateTime(2026, 12, 6, 5, 5, 0, DateTimeKind.Utc);
        var r = Recovery.RecoverActive(t.Dir, now);

        Assert.Equal(RecoveryOutcome.Recovered, r.Outcome);
        Assert.True(r.CanContinueWriting);
        Assert.Equal(MemoryOnlyReason.None, r.MemoryOnlyReason);
        Assert.Equal(dir, r.LineDirectory);
        Assert.Equal(JournalStopReason.None, r.StopReason);
        AssertSameEvents([.. before, .. after], r.Events);
        Assert.Equal([1L, 2, 3, 4, 5, 6, 7, 8, 9], r.Events.Select(e => e.Seq).ToArray()); // no hole across the segments
        Assert.Equal(10, r.NextSeq);
        Assert.Equal(32610.0, r.LastSessionTime);
        Assert.Equal(new DateTime(2026, 12, 5, 21, 5, 0, DateTimeKind.Utc), r.LastEventUtc);
        Assert.Equal(new DateTime(2026, 12, 6, 13, 0, 0, DateTimeKind.Utc), r.CloseDeadlineUtc); // 12:00 + 24 h + 1 h
        Assert.Equal(TimelineStatus.Recovered, r.Line!.Status);
        Assert.Equal(TimelineStatus.Recovered, RaceManifestFile.Read(dir).Line!.Status);
        Assert.Empty(r.ClosedLines);

        // First event of the continuation: the ProcessRestart gap from the last journal time to the first new frame.
        var gap = r.CreateRestartGap(33000.0, 2);
        Assert.Equal(10, gap.Seq);
        Assert.Equal(RaceEventKind.TelemetryGapDetected, gap.Kind);
        Assert.Equal(33000.0, gap.Header.SessionTime);
        var p = gap.PayloadAs<TelemetryGapPayload>();
        Assert.Equal(GapReason.ProcessRestart, p.Reason);
        Assert.Equal(32610.0, p.FromSessionTime);
        Assert.Equal(33000.0, p.ToSessionTime);

        // The continuation is a new segment and is read by the next recovery.
        StorageKit.Continue(dir, StorageKit.TimelineA, r.NextSeq, [gap, JournalKit.Lap(11, 33100.0, lap: 4)]);
        var next = Recovery.RecoverActive(t.Dir, now.AddHours(1));
        Assert.Equal(11, next.Events.Count);
        Assert.Equal(12, next.NextSeq);
        Assert.Equal(3, JournalFormat.ListSegments(dir).Count);
    }

    [Fact]
    public void An_empty_or_missing_live_folder_has_nothing_to_recover_and_is_not_created()
    {
        using var t = new TempLine();
        string missing = Path.Combine(t.Dir, "live");
        var r = Recovery.RecoverActive(missing, Now);
        Assert.Equal(RecoveryOutcome.NothingToRecover, r.Outcome);
        Assert.False(Directory.Exists(missing));
        Assert.Equal(RecoveryOutcome.NothingToRecover, Recovery.RecoverActive(t.Dir, Now).Outcome);
        Assert.Throws<InvalidOperationException>(() => r.CreateRestartGap(1.0, 2));
    }

    // ================================================================ damaged tails (06 §8.2 p.2, §14.3)

    public enum Damage { TornMarkBatch, ZeroFilled, FlippedCrc }

    [Theory]
    [InlineData(Damage.TornMarkBatch)]
    [InlineData(Damage.ZeroFilled)]
    [InlineData(Damage.FlippedCrc)]
    public void A_damaged_tail_is_saved_then_cut_and_a_second_recovery_changes_nothing(Damage damage)
    {
        using var t = new TempLine();
        var events = SixEvents();
        var (dir, bounds) = LineWithBoundaries(t.Dir, events, SessionStart, 86400);
        string seg = Path.Combine(dir, "events-000001.rcj");
        byte[] original = File.ReadAllBytes(seg);

        byte[] tail;
        long validEnd;
        int expectedCount;
        switch (damage)
        {
            case Damage.TornMarkBatch:
            {
                // A manual mark whose batch was being written when the process died: half of it on disk.
                byte[] batch = JournalKit.Batch(7, 1, System.Text.Encoding.UTF8.GetString(EventCodec.Encode(StorageKit.Mark(7, 7400.0, 3))));
                tail = batch[..(batch.Length / 2)];
                File.WriteAllBytes(seg, [.. original, .. tail]);
                validEnd = bounds[6];
                expectedCount = 6;
                break;
            }
            case Damage.ZeroFilled:
                tail = new byte[4096]; // preallocated, never written
                File.WriteAllBytes(seg, [.. original, .. tail]);
                validEnd = bounds[6];
                expectedCount = 6;
                break;
            default:
            {
                // A flipped byte in the payload of the last batch (event 6): its CRC no longer matches.
                byte[] bytes = (byte[])original.Clone();
                bytes[(int)bounds[5] + 12 + 20] ^= 0x5A;
                File.WriteAllBytes(seg, bytes);
                tail = bytes[(int)bounds[5]..];
                validEnd = bounds[5];
                expectedCount = 5;
                break;
            }
        }
        StorageKit.SetLastWrite(dir, new DateTime(2026, 12, 5, 14, 5, 0, DateTimeKind.Utc));

        var r = Recovery.RecoverActive(t.Dir, Now);

        Assert.Equal(RecoveryOutcome.Recovered, r.Outcome);
        Assert.True(r.CanContinueWriting);
        Assert.NotEqual(JournalStopReason.None, r.StopReason);
        AssertSameEvents(events.Take(expectedCount).ToList(), r.Events); // whole batches only
        Assert.Equal(expectedCount + 1, r.NextSeq);
        string saved = seg + ".corrupt-tail";
        Assert.Equal([saved], r.CorruptTails.ToArray());
        Assert.Equal(tail, File.ReadAllBytes(saved));                 // the tail is kept byte for byte ...
        Assert.Equal(validEnd, new FileInfo(seg).Length);             // ... and the segment ends at the last whole batch
        Assert.Equal(original[..(int)validEnd], File.ReadAllBytes(seg));
        Assert.Equal(new DateTime(2026, 12, 5, 14, 5, 0, DateTimeKind.Utc), File.GetLastWriteTimeUtc(seg)); // the 48 h anchor stays
        if (damage == Damage.TornMarkBatch)
        {
            // Only marks of whole batches come back (06 §14.2): mark 3 was never durable.
            Assert.Equal(2, r.Events.Count(e => e.Kind == RaceEventKind.ManualObservationAdded));
        }

        // Idempotent (06 §14.3): a second recovery repairs nothing, changes no file and folds to the same hash.
        var snapshot = StorageKit.Snapshot(dir);
        var again = Recovery.RecoverActive(t.Dir, Now.AddMinutes(5));
        Assert.Equal(snapshot, StorageKit.Snapshot(dir));
        Assert.Empty(again.CorruptTails);
        Assert.Empty(again.Quarantined);
        Assert.Equal(JournalStopReason.None, again.StopReason);
        AssertSameEvents(r.Events, again.Events);
        Assert.Equal(r.NextSeq, again.NextSeq);
        Assert.Equal(r.LastSessionTime, again.LastSessionTime);
        Assert.Equal(Fold(r), Fold(again));
    }

    [Theory]
    [InlineData(1 << 20, true)]        // exactly 1 MiB: copied and cut
    [InlineData((1 << 20) + 1, false)] // over 1 MiB: a copy would be partial → nothing is cut
    public void Tails_up_to_1_MiB_are_cut_larger_ones_are_kept_and_the_timeline_still_continues(int tailBytes, bool cut)
    {
        using var t = new TempLine();
        var events = SixEvents();
        var (dir, bounds) = LineWithBoundaries(t.Dir, events, SessionStart, 86400);
        string seg = Path.Combine(dir, "events-000001.rcj");
        var tail = new byte[tailBytes]; // zeros: bad batch magic
        File.WriteAllBytes(seg, [.. File.ReadAllBytes(seg), .. tail]);
        StorageKit.SetLastWrite(dir, new DateTime(2026, 12, 5, 14, 5, 0, DateTimeKind.Utc));

        var r = Recovery.RecoverActive(t.Dir, Now);
        Assert.True(r.CanContinueWriting);
        AssertSameEvents(events, r.Events);
        if (cut)
        {
            Assert.Equal(bounds[6], new FileInfo(seg).Length);
            Assert.Equal(tailBytes, new FileInfo(seg + ".corrupt-tail").Length);
            Assert.Empty(r.TailsKept);
        }
        else
        {
            Assert.Equal(bounds[6] + tailBytes, new FileInfo(seg).Length);
            Assert.False(File.Exists(seg + ".corrupt-tail"));
            Assert.Equal([(seg, (long)tailBytes)], r.TailsKept.ToArray());
        }

        // Continuation in a new segment is read past the damaged tail (06 §3: Seq continues across segments).
        StorageKit.Continue(dir, StorageKit.TimelineA, r.NextSeq, [r.CreateRestartGap(8000.0, 2), JournalKit.Lap(8, 8100.0, lap: 3)]);
        var next = Recovery.RecoverActive(t.Dir, Now.AddMinutes(1));
        Assert.Equal([1L, 2, 3, 4, 5, 6, 7, 8], next.Events.Select(e => e.Seq).ToArray());
    }

    [Fact]
    public void A_segment_torn_inside_its_header_is_moved_aside_whole_and_its_number_reused()
    {
        using var t = new TempLine();
        var events = SixEvents();
        string dir = StorageKit.MakeLine(t.Dir, StorageKit.TimelineA, StorageKit.OnlineKey, events, sessionStartedUtc: SessionStart, sessionLength: 86400);
        string seg2 = Path.Combine(dir, "events-000002.rcj");
        byte[] torn = JournalKit.SegmentHeader(2, StorageKit.TimelineA)[..10]; // crash right after creating segment 2
        File.WriteAllBytes(seg2, torn);

        var r = Recovery.RecoverActive(t.Dir, Now);
        Assert.True(r.CanContinueWriting);
        AssertSameEvents(events, r.Events);
        Assert.Equal(JournalStopReason.TruncatedSegmentHeader, r.StopReason);
        Assert.False(File.Exists(seg2));
        Assert.Equal(torn, File.ReadAllBytes(seg2 + ".corrupt-tail"));

        StorageKit.Continue(dir, StorageKit.TimelineA, r.NextSeq, [JournalKit.Lap(7, 8000.0, lap: 3)]);
        Assert.True(File.Exists(seg2)); // the continuation took number 2
        Assert.Equal(7, Recovery.RecoverActive(t.Dir, Now).Events.Count);
    }

    [Fact]
    public void Segments_after_a_missing_one_are_moved_aside_so_the_continuation_is_read()
    {
        using var t = new TempLine();
        string dir = StorageKit.MakeLine(t.Dir, StorageKit.TimelineA, StorageKit.OnlineKey,
            [StorageKit.SessionStarted(1), JournalKit.Lap(2, 100.0)], sessionStartedUtc: SessionStart, sessionLength: 86400);
        StorageKit.Continue(dir, StorageKit.TimelineA, 3, [JournalKit.Lap(3, 200.0, lap: 2), JournalKit.Lap(4, 300.0, lap: 3)]);
        StorageKit.Continue(dir, StorageKit.TimelineA, 5, [JournalKit.Lap(5, 400.0, lap: 4)]);
        string seg3 = Path.Combine(dir, "events-000003.rcj");
        byte[] seg3Bytes = File.ReadAllBytes(seg3);
        File.Delete(Path.Combine(dir, "events-000002.rcj")); // lost outside ApexHUD

        var r = Recovery.RecoverActive(t.Dir, Now);
        Assert.Equal(JournalStopReason.MissingSegment, r.StopReason);
        Assert.Equal([1L, 2], r.Events.Select(e => e.Seq).ToArray());
        Assert.Equal(3, r.NextSeq);
        Assert.Equal([seg3 + ".unread-1"], r.Quarantined.ToArray());
        Assert.Equal(seg3Bytes, File.ReadAllBytes(seg3 + ".unread-1")); // kept, never deleted
        Assert.True(r.CanContinueWriting);

        StorageKit.Continue(dir, StorageKit.TimelineA, 3, [JournalKit.Lap(3, 500.0, lap: 2)]);
        Assert.Equal([1L, 2, 3], Recovery.RecoverActive(t.Dir, Now).Events.Select(e => e.Seq).ToArray());
    }

    [Fact]
    public void A_newer_segment_version_opens_view_only_and_changes_no_file()
    {
        using var t = new TempLine();
        var events = SixEvents();
        string dir = StorageKit.MakeLine(t.Dir, StorageKit.TimelineA, StorageKit.OnlineKey, events, sessionStartedUtc: SessionStart, sessionLength: 86400);
        File.WriteAllBytes(Path.Combine(dir, "events-000002.rcj"),
            [.. JournalKit.SegmentHeader(2, StorageKit.TimelineA, version: 2), .. new byte[100]]);
        StorageKit.SetLastWrite(dir, new DateTime(2026, 12, 5, 14, 5, 0, DateTimeKind.Utc));
        var before = StorageKit.Snapshot(dir);

        var r = Recovery.RecoverActive(t.Dir, Now);
        Assert.Equal(RecoveryOutcome.ViewOnly, r.Outcome);
        Assert.Equal(MemoryOnlyReason.UnsupportedJournalVersion, r.MemoryOnlyReason);
        Assert.False(r.CanContinueWriting);
        AssertSameEvents(events, r.Events);
        Assert.Equal(before, StorageKit.Snapshot(dir));
    }

    // ================================================================ duplicates (05 §7.3, 06 §14.4)

    [Fact]
    public void Duplicates_by_natural_key_are_not_restored_twice()
    {
        using var t = new TempLine();
        var results = new ResultsSnapshot(6, ImmutableArray.Create(new ResultsRow { CarIdx = 7, Position = 1, LapsComplete = 12 }));
        RaceEvent Res(long seq, double time) => RaceEvent.Create(seq, RaceEventKind.ResultsSnapshotObserved, time, 2, -1, -1,
            ValueOrigin.Measured, EventQuality.Backfilled, new ResultsSnapshotPayload { SessionInfoVersion = 6, RowCount = 1 }, results);
        List<RaceEvent> journal =
        [
            StorageKit.SessionStarted(1),
            Res(2, 500.0),
            Res(3, 900.0),                  // the same snapshot again after a gap: same natural key
            StorageKit.Mark(4, 950.0, 1),
            StorageKit.Mark(5, 960.0, 1),   // the same ObservationId again
            JournalKit.Lap(6, 1000.0),
        ];
        string dir = StorageKit.MakeLine(t.Dir, StorageKit.TimelineA, StorageKit.OnlineKey, journal, sessionStartedUtc: SessionStart, sessionLength: 86400);

        var r = Recovery.RecoverActive(t.Dir, Now);
        Assert.Equal([1L, 2, 4, 6], r.Events.Select(e => e.Seq).ToArray());
        Assert.Equal(2, r.DuplicatesDropped);
        Assert.Equal(7, r.NextSeq); // the journal itself is not changed
        var again = Recovery.RecoverActive(t.Dir, Now);
        Assert.Equal([1L, 2, 4, 6], again.Events.Select(e => e.Seq).ToArray());
        Assert.Equal(Fold(r), Fold(again));

        // Two recoveries of the same journal build restart gaps with the same natural key: a repeated one is a duplicate.
        Assert.Equal(RaceEventKeys.Of(r.CreateRestartGap(2000.0, 2)), RaceEventKeys.Of(again.CreateRestartGap(2500.0, 2)));
        Assert.Single(Directory.GetDirectories(t.Dir)); // and no second timeline
    }

    // ================================================================ several cars, extractor events (STOR-05-f2, DL-057)

    // Synthetic entries of three cars in slots 0, 1, 2 (synthetic team ids, not real ones).
    private static EntryIdentity Car(int idx) => new()
    {
        Key = EntryKey.Team(910000100 + idx), CarIdx = idx, CarNumber = (10 + idx).ToString(System.Globalization.CultureInfo.InvariantCulture),
        CarNumberRaw = 10 + idx, ClassId = 4029, ClassName = "GT3 Class", CarId = 132, CarPath = "synthcar gt3", CarName = "Synthetic GT3",
        TeamId = 910000100 + idx, TeamName = "Synthetic Team " + idx, SessionInfoVersion = 1,
        Driver = new DriverIdentity(DriverKey.User(900000100 + idx), 900000100 + idx, "Synthetic Driver " + idx, "SD" + idx),
    };

    // As the extractor journals them: EntryId −1, the slot in CarIdx (05 §7.3: the history thread resolves the entry).
    private static RaceEvent Registered(long seq, int car) =>
        RaceEvent.Create(seq, RaceEventKind.EntryRegistered, 1.0, 2, -1, car, ValueOrigin.Measured, EventQuality.None,
            new EntryRegisteredPayload { TeamId = 910000100 + car, KeyKind = EntryKeyKind.Team, ClassId = 4029, CarId = 132, SessionInfoVersion = 1 }, Car(car));

    private static RaceEvent CarLap(long seq, int car, int lap, double crossing, int entry = -1) =>
        RaceEvent.Create(seq, RaceEventKind.LapCompleted, crossing + 0.5, 2, entry, car, ValueOrigin.Measured, EventQuality.Interpolated,
            new LapCompletedPayload { CrossingTime = crossing, LapTime = 100.0, LapNumber = lap, Position = car + 1, ClassPosition = car + 1, Source = LapTimeSource.SdkLastLap });

    private static RaceEvent CarPit(long seq, RaceEventKind kind, int car, int visit, double t) =>
        RaceEvent.Create(seq, kind, t, 2, -1, car, ValueOrigin.Observed, EventQuality.None,
            new PitTransitionPayload { VisitNumber = visit, Lap = 2, LapDistPct = 0.95 });

    private static RaceEvent CarVisit(long seq, int car, int visit, double entry, double exit) =>
        RaceEvent.Create(seq, RaceEventKind.PitVisitCompleted, exit, 2, -1, car, ValueOrigin.Observed, EventQuality.None,
            new PitVisitCompletedPayload { VisitNumber = visit, EntryTime = entry, ExitTime = exit, LaneSeconds = exit - entry, EntryLap = 2, ExitLap = 2 });

    private static RaceEvent CarDriver(long seq, int car, int visit, double t) =>
        RaceEvent.Create(seq, RaceEventKind.DriverChanged, t, 2, -1, car, ValueOrigin.Observed, EventQuality.None,
            new DriverChangedPayload { NewUserId = 900000200 + car, VisitNumber = visit, SessionInfoVersion = 2, Method = DriverChangeMethod.SessionInfo },
            new DriverIdentity(DriverKey.User(900000200 + car), 900000200 + car, "Synthetic Relief " + car, "SR" + car));

    private static RaceEvent CarFlag(long seq, int car, double t) =>
        RaceEvent.Create(seq, RaceEventKind.CarFlagChanged, t, 2, -1, car, ValueOrigin.Measured, EventQuality.None,
            new CarFlagChangedPayload { OldFlags = 0, NewFlags = 0x0010 });

    /// <summary>
    /// Three cars, every event as the extractor journals it (EntryId −1). Their natural keys (05 §4.2) contain EntryId,
    /// so before STOR-05-f2 the laps, pit transitions, visits, driver changes and car flags of cars 1 and 2 were dropped as
    /// duplicates of car 0's (C11: SC-25 returned 161 of 900 events). Expected by hand: all 26 events in Seq order, none
    /// dropped; the last session time 500.0 s (Seq 26); per car 2 laps, cars 0 and 1 one visit each, car 0 a second
    /// visit 1 after the restart (the extractor counts visits again from 1, so a CarIdx key would drop it).
    /// </summary>
    [Fact]
    public void Extractor_events_of_different_cars_are_all_restored()
    {
        using var t = new TempLine();
        List<RaceEvent> journal =
        [
            StorageKit.SessionStarted(1),
            Registered(2, 0), Registered(3, 1), Registered(4, 2),
            CarLap(5, 0, 1, 100.0), CarLap(6, 1, 1, 101.0), CarLap(7, 2, 1, 102.0),
            CarPit(8, RaceEventKind.PitEntered, 0, 1, 190.0), CarPit(9, RaceEventKind.PitEntered, 1, 1, 191.0),
            CarPit(10, RaceEventKind.PitStallReached, 0, 1, 200.0), CarPit(11, RaceEventKind.PitStallReached, 1, 1, 201.0),
            CarDriver(12, 0, 1, 210.0), CarDriver(13, 1, 1, 211.0),
            CarPit(14, RaceEventKind.PitStallLeft, 0, 1, 240.0), CarPit(15, RaceEventKind.PitStallLeft, 1, 1, 241.0),
            CarPit(16, RaceEventKind.PitExited, 0, 1, 260.0), CarPit(17, RaceEventKind.PitExited, 1, 1, 261.0),
            CarVisit(18, 0, 1, 190.0, 260.0), CarVisit(19, 1, 1, 191.0, 261.0),
            CarFlag(20, 0, 300.0), CarFlag(21, 1, 300.0), // the same moment, two cars
            CarLap(22, 0, 2, 305.0), CarLap(23, 1, 2, 306.0), CarLap(24, 2, 2, 307.0),
            JournalKit.Gap(25, 307.5, 400.0),
            CarPit(26, RaceEventKind.PitEntered, 0, 1, 500.0), // after the restart: visit 1 of the slot again
        ];
        string dir = StorageKit.MakeLine(t.Dir, StorageKit.TimelineA, StorageKit.OnlineKey, journal, sessionStartedUtc: SessionStart, sessionLength: 86400);

        var r = Recovery.RecoverActive(t.Dir, Now);
        Assert.Equal(RecoveryOutcome.Recovered, r.Outcome);
        Assert.Equal(Enumerable.Range(1, 26).Select(i => (long)i).ToArray(), r.Events.Select(e => e.Seq).ToArray());
        AssertSameEvents(journal, r.Events);
        Assert.Equal(0, r.DuplicatesDropped);
        Assert.Equal(27, r.NextSeq);
        Assert.Equal(500.0, r.LastSessionTime);
        Assert.Equal(2, r.Events.Count(e => e.Kind == RaceEventKind.LapCompleted && e.Header.CarIdx == 1));
        Assert.Equal(2, r.Events.Count(e => e.Kind == RaceEventKind.LapCompleted && e.Header.CarIdx == 2));
        Assert.Equal(2, r.Events.Count(e => e.Kind == RaceEventKind.PitEntered && e.Header.CarIdx == 0));

        // Folded, every car has its own laps and visits (the reducers resolve the entry from the slot).
        var info = new TimelineInfo { TimelineId = r.Line!.TimelineId, RaceKey = r.Line.RaceKey };
        var state = RaceReducer.ApplyAll(RaceHistoryState.Empty(info), r.Events);
        var car1 = state.EntryAt(state.EntryIdByCarIdx[1])!;
        var car2 = state.EntryAt(state.EntryIdByCarIdx[2])!;
        Assert.Equal([1, 2], car1.Laps.Select(l => l.LapNumber).ToArray());
        Assert.Equal([1, 2], car2.Laps.Select(l => l.LapNumber).ToArray());
        Assert.Single(car1.Visits);
        Assert.Empty(car2.Visits);

        // A second recovery restores the same list and folds to the same state; the journal is not changed.
        var again = Recovery.RecoverActive(t.Dir, Now);
        AssertSameEvents(journal, again.Events);
        Assert.Equal(0, again.DuplicatesDropped);
        Assert.Equal(27, again.NextSeq);
        Assert.Equal(500.0, again.LastSessionTime);
        Assert.Equal(Fold(r), Fold(again));
        Assert.Single(Directory.GetDirectories(t.Dir));
    }

    /// <summary>
    /// True duplicates are still dropped (05 §7.3): the same lap of a resolved entry (EntryId 3) again after a gap, and
    /// the same ObservationId again. The last session time is of the journal (06 §8.2 p.5): 900.0 s of the dropped repeat
    /// at Seq 6, not 700.0 s of the last restored event. Expected by hand: Seq 1, 2, 3, 5; 2 dropped.
    /// </summary>
    [Fact]
    public void Duplicates_of_a_resolved_entry_are_dropped_and_the_last_time_is_of_the_journal()
    {
        using var t = new TempLine();
        List<RaceEvent> journal =
        [
            StorageKit.SessionStarted(1),
            CarLap(2, 5, 7, 600.0, entry: 3),
            StorageKit.Mark(3, 650.0, 1),
            StorageKit.Mark(4, 660.0, 1),       // the same ObservationId again
            CarLap(5, 6, 7, 699.5, entry: 4),   // another entry, the same lap number: kept
            CarLap(6, 5, 7, 899.5, entry: 3),   // the same lap of entry 3 again: dropped
        ];
        StorageKit.MakeLine(t.Dir, StorageKit.TimelineA, StorageKit.OnlineKey, journal, sessionStartedUtc: SessionStart, sessionLength: 86400);

        var r = Recovery.RecoverActive(t.Dir, Now);
        Assert.Equal([1L, 2, 3, 5], r.Events.Select(e => e.Seq).ToArray());
        Assert.Equal(2, r.DuplicatesDropped);
        Assert.Equal(7, r.NextSeq);
        Assert.Equal(900.0, r.LastSessionTime);

        var again = Recovery.RecoverActive(t.Dir, Now);
        Assert.Equal([1L, 2, 3, 5], again.Events.Select(e => e.Seq).ToArray());
        Assert.Equal(2, again.DuplicatesDropped);
        Assert.Equal(900.0, again.LastSessionTime);
        Assert.Equal(Fold(r), Fold(again));
    }

    // ================================================================ no space, no access, size limit (06 §14.3)

    [Fact]
    public void A_full_disk_while_saving_the_tail_leaves_the_segment_whole_and_reports_memory_only()
    {
        using var t = new TempLine();
        var events = SixEvents();
        var (dir, _) = LineWithBoundaries(t.Dir, events, SessionStart, 86400);
        string seg = Path.Combine(dir, "events-000001.rcj");
        File.WriteAllBytes(seg, [.. File.ReadAllBytes(seg), .. new byte[] { 0x52, 0x43, 0x4A }]);
        byte[] damaged = File.ReadAllBytes(seg);
        DateTime segTime = File.GetLastWriteTimeUtc(seg);

        var io = new FailingIo { CopyRangeFails = StorageKit.DiskFull() };
        var r = Recovery.RecoverActive(t.Dir, Now, new RecoveryOptions { Io = io });

        Assert.Equal(RecoveryOutcome.Recovered, r.Outcome);
        Assert.Equal(MemoryOnlyReason.DiskFull, r.MemoryOnlyReason);
        Assert.False(r.CanContinueWriting);
        AssertSameEvents(events, r.Events);                   // history is still restored, in memory
        Assert.Equal(damaged, File.ReadAllBytes(seg));        // no copy → no cut (06 §14.3)
        Assert.Equal(segTime, File.GetLastWriteTimeUtc(seg));
        Assert.False(File.Exists(seg + ".corrupt-tail"));
        Assert.DoesNotContain(io.Calls, c => c.StartsWith("Truncate", StringComparison.Ordinal));
        // DL-030: the manifest was written before anything was cut — the torn tail makes the journal incomplete.
        Assert.Equal(TimelineStatus.Incomplete, RaceManifestFile.Read(dir).Line!.Status);

        // With space again the next recovery repairs it.
        var ok = Recovery.RecoverActive(t.Dir, Now);
        Assert.True(ok.CanContinueWriting);
        Assert.Single(ok.CorruptTails);
        AssertSameEvents(events, ok.Events);
    }

    [Fact]
    public void A_read_only_segment_is_copied_but_not_cut_and_reports_access_denied()
    {
        using var t = new TempLine();
        var events = SixEvents();
        var (dir, _) = LineWithBoundaries(t.Dir, events, SessionStart, 86400);
        string seg = Path.Combine(dir, "events-000001.rcj");
        byte[] damaged = [.. File.ReadAllBytes(seg), .. new byte[] { 1, 2, 3, 4, 5 }];
        File.WriteAllBytes(seg, damaged);
        File.SetAttributes(seg, FileAttributes.ReadOnly); // real denied access, no seam
        try
        {
            var r = Recovery.RecoverActive(t.Dir, Now);
            Assert.Equal(MemoryOnlyReason.AccessDenied, r.MemoryOnlyReason);
            Assert.False(r.CanContinueWriting);
            AssertSameEvents(events, r.Events);
            Assert.Equal(damaged, File.ReadAllBytes(seg));                                   // not cut
            Assert.Equal(new byte[] { 1, 2, 3, 4, 5 }, File.ReadAllBytes(seg + ".corrupt-tail")); // the copy was made first
        }
        finally
        {
            File.SetAttributes(seg, FileAttributes.Normal);
        }
    }

    [Fact]
    public void A_manifest_that_cannot_be_written_reports_memory_only_without_an_exception()
    {
        using var t = new TempLine();
        var events = SixEvents();
        StorageKit.MakeLine(t.Dir, StorageKit.TimelineA, StorageKit.OnlineKey, events, sessionStartedUtc: SessionStart, sessionLength: 86400);
        var r = Recovery.RecoverActive(t.Dir, Now, new RecoveryOptions { Io = new FailingIo { WriteAtomicFails = StorageKit.DiskFull() } });
        Assert.Equal(RecoveryOutcome.Recovered, r.Outcome);
        Assert.Equal(MemoryOnlyReason.DiskFull, r.MemoryOnlyReason);
        AssertSameEvents(events, r.Events);
        var denied = Recovery.RecoverActive(t.Dir, Now, new RecoveryOptions { Io = new FailingIo { WriteAtomicFails = StorageKit.Denied() } });
        Assert.Equal(MemoryOnlyReason.AccessDenied, denied.MemoryOnlyReason);
    }

    [Fact]
    public void The_timeline_limit_is_2_GiB_and_a_full_timeline_continues_in_memory_only()
    {
        Assert.Equal(2_147_483_648L, new RecoveryOptions().MaxLineBytes); // 06 §14.3
        Assert.Equal(1_048_576, Recovery.MaxTailCopyBytes);                // 06 §8.2 p.2

        using var t = new TempLine();
        string dir = StorageKit.MakeLine(t.Dir, StorageKit.TimelineA, StorageKit.OnlineKey, SixEvents(), sessionStartedUtc: SessionStart, sessionLength: 86400);
        long bytes = new FileInfo(Path.Combine(dir, "events-000001.rcj")).Length;

        // Room for one more segment header exactly → may continue; one byte less → memory only (06 §14.3).
        var fits = Recovery.RecoverActive(t.Dir, Now, new RecoveryOptions { MaxLineBytes = bytes + 32 });
        Assert.True(fits.CanContinueWriting);
        Assert.Equal(bytes, fits.JournalBytes);
        var full = Recovery.RecoverActive(t.Dir, Now, new RecoveryOptions { MaxLineBytes = bytes + 31 });
        Assert.Equal(MemoryOnlyReason.SizeLimit, full.MemoryOnlyReason);
        Assert.False(full.CanContinueWriting);
        Assert.Equal(6, full.Events.Count);
    }

    // ================================================================ closing (06 §8.2 p.6, §14.4)

    [Fact]
    public void Close_deadline_follows_the_session_rules()
    {
        var line = new RaceLineManifest { Manifest = new RaceManifest { TimelineId = StorageKit.TimelineA, RaceKey = StorageKit.OnlineKey } };
        var lastEvent = new DateTime(2026, 12, 5, 20, 0, 0, DateTimeKind.Utc);
        // Known start and length: 2026-12-05 12:00 + 86400 s + 1 h = 2026-12-06 13:00.
        Assert.Equal(new DateTime(2026, 12, 6, 13, 0, 0, DateTimeKind.Utc),
            Recovery.CloseDeadlineUtc(line with { SessionStartedUtc = SessionStart, SessionLengthSeconds = 86400 }, double.NaN, 30000, lastEvent));
        // Length from the journal, start = last event 20:00 − 30000 s (8 h 20 min) = 11:40 → 11:40 + 24 h + 1 h = 2026-12-06 12:40.
        Assert.Equal(new DateTime(2026, 12, 6, 12, 40, 0, DateTimeKind.Utc), Recovery.CloseDeadlineUtc(line, 86400, 30000, lastEvent));
        // Unknown length: 48 h after the last event → 2026-12-07 20:00.
        Assert.Equal(new DateTime(2026, 12, 7, 20, 0, 0, DateTimeKind.Utc), Recovery.CloseDeadlineUtc(line, double.NaN, 30000, lastEvent));
        Assert.Equal(new DateTime(2026, 12, 7, 20, 0, 0, DateTimeKind.Utc),
            Recovery.CloseDeadlineUtc(line with { SessionStartedUtc = SessionStart }, double.NaN, 30000, lastEvent));
        Assert.Equal(TimeSpan.FromHours(1), Recovery.SessionEndMargin);
        Assert.Equal(TimeSpan.FromHours(48), Recovery.UnknownLengthTimeout);
    }

    [Fact]
    public void There_is_no_30_minute_timer_a_timeline_without_a_known_length_closes_48_h_after_its_last_event()
    {
        using var t = new TempLine();
        var lastWrite = new DateTime(2026, 12, 5, 20, 0, 0, DateTimeKind.Utc);
        string dir = StorageKit.MakeLine(t.Dir, StorageKit.TimelineA, StorageKit.OnlineKey,
            [JournalKit.Flag(1, 100.0), JournalKit.Lap(2, 200.0)]); // no RaceSessionStarted: length unknown
        StorageKit.SetLastWrite(dir, lastWrite);

        foreach (var away in new[] { TimeSpan.FromMinutes(31), TimeSpan.FromHours(8), new TimeSpan(47, 59, 59) })
        {
            var r = Recovery.RecoverActive(t.Dir, lastWrite + away);
            Assert.True(r.Outcome == RecoveryOutcome.Recovered, "closed after " + away);
            Assert.Empty(r.ClosedLines);
        }

        var closed = Recovery.RecoverActive(t.Dir, lastWrite + TimeSpan.FromHours(48));
        Assert.Equal(RecoveryOutcome.NothingToRecover, closed.Outcome);
        var c = Assert.Single(closed.ClosedLines);
        Assert.Equal(LineCloseReason.SessionOver, c.Reason);
        // 06 §14.5 (DL-027): closing changes only the close reason; Aborted only by the user's refusal.
        Assert.Equal(TimelineStatus.Recovered, c.Status);
        var m = RaceManifestFile.Read(dir).Line!;
        Assert.Equal(TimelineStatus.Recovered, m.Status);
        Assert.Equal(LineCloseReason.SessionOver, m.CloseReason);
        Assert.Equal(lastWrite + TimeSpan.FromHours(48), m.ClosedUtc);
        Assert.Equal(2, JournalReader.ReadLine(dir).Events.Count); // closing never touches the journal
        Assert.Equal(RecoveryOutcome.NothingToRecover, Recovery.RecoverActive(t.Dir, lastWrite + TimeSpan.FromHours(49)).Outcome);
    }

    [Fact]
    public void A_timeline_with_a_known_length_stays_open_until_its_end_plus_one_hour()
    {
        using var t = new TempLine();
        StorageKit.MakeLine(t.Dir, StorageKit.TimelineA, StorageKit.OnlineKey, SixEvents(), sessionStartedUtc: SessionStart, sessionLength: 86400);
        StorageKit.SetLastWrite(Path.Combine(t.Dir, Directory.GetDirectories(t.Dir).Select(Path.GetFileName).Single()!), new DateTime(2026, 12, 5, 14, 5, 0, DateTimeKind.Utc));
        Assert.Equal(RecoveryOutcome.Recovered, Recovery.RecoverActive(t.Dir, new DateTime(2026, 12, 6, 12, 59, 59, DateTimeKind.Utc)).Outcome);
        var r = Recovery.RecoverActive(t.Dir, new DateTime(2026, 12, 6, 13, 0, 0, DateTimeKind.Utc));
        Assert.Equal(RecoveryOutcome.NothingToRecover, r.Outcome);
        Assert.Equal(LineCloseReason.SessionOver, Assert.Single(r.ClosedLines).Reason);
    }

    [Fact]
    public void A_later_saved_race_does_not_close_or_abort_the_older_one_at_startup()
    {
        // 06 §14.5 (DL-027): recovery at startup closes no other timeline and marks none Aborted; both stay saved.
        using var t = new TempLine();
        string older = StorageKit.MakeLine(t.Dir, StorageKit.TimelineA, StorageKit.OnlineKey, SixEvents(), sessionStartedUtc: SessionStart, sessionLength: 86400);
        string newer = StorageKit.MakeLine(t.Dir, StorageKit.TimelineB, RaceKey.LiveOnline(900_000_456, 2), [JournalKit.Flag(1, 10.0)],
            created: new DateTime(2026, 12, 5, 21, 0, 0, DateTimeKind.Utc), sessionStartedUtc: new DateTime(2026, 12, 5, 21, 0, 0, DateTimeKind.Utc), sessionLength: 10800);
        var olderSegments = StorageKit.Snapshot(older).Where(kv => kv.Key.EndsWith(".rcj", StringComparison.Ordinal)).ToList();

        var r = Recovery.RecoverActive(t.Dir, Now);
        Assert.Equal(newer, r.LineDirectory);
        Assert.Equal(StorageKit.TimelineB, r.Line!.TimelineId);
        Assert.Empty(r.ClosedLines);
        var o = RaceManifestFile.Read(older).Line!;
        Assert.Equal(TimelineStatus.Recovered, o.Status);   // found Active after a restart (06 §8.2 p.4), not Aborted
        Assert.Equal(LineCloseReason.None, o.CloseReason);
        Assert.True(o.IsOpen);
        Assert.Equal(olderSegments, StorageKit.Snapshot(older).Where(kv => kv.Key.EndsWith(".rcj", StringComparison.Ordinal)).ToList());
        Assert.Equal(6, JournalReader.ReadLine(older).Events.Count); // data stays
        Assert.Equal([StorageKit.TimelineA, StorageKit.TimelineB], r.Catalog.Select(s => s.TimelineId).ToArray());
    }

    // ================================================================ saved timelines (06 §14.5, DL-027)

    private static readonly RaceKey KeyB = RaceKey.LiveOnline(900_000_456, 2);
    private static readonly DateTime StartB = new(2026, 12, 5, 21, 0, 0, DateTimeKind.Utc);

    /// <summary>Name → SHA-256 and time of the journal segments only (a manifest change is allowed, a journal change is not).</summary>
    private static List<KeyValuePair<string, string>> Segments(string dir) =>
        StorageKit.Snapshot(dir).Where(kv => kv.Key.EndsWith(".rcj", StringComparison.Ordinal)).ToList();

    private static string[] FileNames(string dir) =>
        Directory.GetFiles(dir).Select(f => Path.GetFileName(f)!).OrderBy(n => n, StringComparer.Ordinal).ToArray();

    [Fact]
    public void Closing_by_another_race_changes_only_the_manifest_and_the_timeline_continues_when_reopened()
    {
        using var t = new TempLine();
        string a = StorageKit.MakeLine(t.Dir, StorageKit.TimelineA, StorageKit.OnlineKey, SixEvents(), sessionStartedUtc: SessionStart, sessionLength: 86400);
        var aJournal = Segments(a);

        // Race B begins: the live writer closes A after its final flush succeeded (06 §8.2 p.6).
        var closed = RaceDirectory.CloseLine(a, LineCloseReason.NewRace, new DateTime(2026, 12, 5, 20, 59, 0, DateTimeKind.Utc));
        Assert.True(closed.Ok);
        Assert.Equal(TimelineStatus.Closed, closed.Line!.Status);
        string b = StorageKit.MakeLine(t.Dir, StorageKit.TimelineB, KeyB, [JournalKit.Flag(1, 10.0), JournalKit.Lap(2, 100.0)],
            created: StartB, sessionStartedUtc: StartB, sessionLength: 10800);
        Assert.Equal(aJournal, Segments(a));                                   // the files of A are where they were
        Assert.Equal(["events-000001.rcj", "race.json"], FileNames(a));

        // A restart while B runs: B is recovered, A stays closed and unchanged (its last segment checked, DL-030).
        var start = Recovery.RecoverActive(t.Dir, Now);
        Assert.Equal(b, start.LineDirectory);
        Assert.Equal(TimelineStatus.Closed, RaceManifestFile.Read(a).Line!.Status);
        var checkA = start.Lines.Single(l => l.Directory == a);
        Assert.Equal(JournalState.Complete, checkA.Journal);
        Assert.False(checkA.FullRead);
        Assert.Equal(JournalState.NotClosed, start.Journal); // B was Active: no correct completion was recorded

        // Back to A (06 §14.5): opened again, Seq continues without a hole or a repeat in a new segment.
        var bBefore = StorageKit.Snapshot(b);
        var re = Recovery.Reopen(a);
        Assert.Equal(RecoveryOutcome.Recovered, re.Outcome);
        Assert.True(re.CanContinueWriting);
        AssertSameEvents(SixEvents(), re.Events);
        Assert.Equal(7, re.NextSeq);
        var m = RaceManifestFile.Read(a).Line!;
        Assert.Equal(TimelineStatus.Active, m.Status);
        Assert.Equal(LineCloseReason.None, m.CloseReason);
        Assert.Null(m.ClosedUtc);
        Assert.True(m.IsOpen);
        Assert.Equal(StorageKit.TimelineA, m.TimelineId);
        Assert.Equal(StorageKit.OnlineKey, m.RaceKey);

        var gap = re.CreateContinuationGap(9000.0, 2, GapReason.SourceChanged); // no restart in between
        Assert.Equal(7, gap.Seq);
        var p = gap.PayloadAs<TelemetryGapPayload>();
        Assert.Equal((7300.0, 9000.0, GapReason.SourceChanged), (p.FromSessionTime, p.ToSessionTime, p.Reason));
        Assert.Throws<ArgumentOutOfRangeException>(() => re.CreateContinuationGap(9000.0, 2, GapReason.ChannelOverflow));
        StorageKit.Continue(a, StorageKit.TimelineA, re.NextSeq, [gap, JournalKit.Lap(8, 9100.0, lap: 3)]);
        var read = JournalReader.ReadLine(a);
        Assert.Equal(JournalStopReason.None, read.StopReason);
        Assert.Equal([1L, 2, 3, 4, 5, 6, 7, 8], read.Events.Select(e => e.Seq).ToArray());
        Assert.Equal(2, JournalFormat.ListSegments(a).Count);
        Assert.Equal(aJournal, Segments(a).Take(1).ToList());                  // segment 1 never touched
        Assert.Equal(bBefore, StorageKit.Snapshot(b));                         // B not touched by A's return
    }

    [Fact]
    public void Two_recoveries_with_two_saved_timelines_give_the_same_catalog()
    {
        using var t = new TempLine();
        var aWrite = new DateTime(2026, 12, 5, 14, 5, 0, DateTimeKind.Utc);
        var bWrite = new DateTime(2026, 12, 5, 21, 30, 0, DateTimeKind.Utc);
        string a = StorageKit.MakeLine(t.Dir, StorageKit.TimelineA, StorageKit.OnlineKey, SixEvents(), sessionStartedUtc: SessionStart, sessionLength: 86400);
        Assert.True(RaceDirectory.CloseLine(a, LineCloseReason.NewRace, new DateTime(2026, 12, 5, 20, 59, 0, DateTimeKind.Utc)).Ok);
        StorageKit.SetLastWrite(a, aWrite);
        string b = StorageKit.MakeLine(t.Dir, StorageKit.TimelineB, KeyB, [JournalKit.Flag(1, 10.0), JournalKit.Lap(2, 100.0)],
            created: StartB, sessionStartedUtc: StartB, sessionLength: 10800);
        string segB = Path.Combine(b, "events-000001.rcj");
        File.WriteAllBytes(segB, [.. File.ReadAllBytes(segB), .. new byte[] { 0x52, 0x43, 0x4A, 0x46, 9 }]); // torn batch header
        StorageKit.SetLastWrite(b, bWrite);

        var first = Recovery.RecoverActive(t.Dir, Now);
        var filesA = StorageKit.Snapshot(a);
        var filesB = StorageKit.Snapshot(b);
        var second = Recovery.RecoverActive(t.Dir, Now.AddMinutes(5));

        Assert.Equal(first.Catalog, second.Catalog);
        Assert.Equal(first.Catalog, RaceDirectory.ListSaved(t.Dir).Lines);
        Assert.Equal(filesA, StorageKit.Snapshot(a));
        Assert.Equal(filesB, StorageKit.Snapshot(b));
        Assert.Empty(second.CorruptTails);
        Assert.Empty(first.ClosedLines);

        // Literals: A closed by race B and complete; B recovered, its torn tail made the journal incomplete (DL-030).
        Assert.Equal(2, first.Catalog.Count);
        var ca = first.Catalog[0];
        Assert.Equal((a, StorageKit.TimelineA, StorageKit.OnlineKey, TimelineStatus.Closed, LineCloseReason.NewRace, (DateTime?)aWrite),
            (ca.Directory, ca.TimelineId, ca.RaceKey, ca.Status, ca.Line.CloseReason, ca.LastEventUtc));
        var cb = first.Catalog[1];
        Assert.Equal((b, StorageKit.TimelineB, KeyB, TimelineStatus.Incomplete, IncompleteReason.JournalWriteFailed, LineCloseReason.None, (DateTime?)bWrite),
            (cb.Directory, cb.TimelineId, cb.RaceKey, cb.Status, cb.Line.Manifest.IncompleteReason, cb.Line.CloseReason, cb.LastEventUtc));
        Assert.True(cb.IsOpen);
        Assert.Equal(b, second.LineDirectory);
        Assert.Equal([1L, 2], second.Events.Select(e => e.Seq).ToArray());
        Assert.Equal(first.NextSeq, second.NextSeq);
    }

    [Fact]
    public void The_catalog_reads_manifests_and_file_times_only_never_the_journal()
    {
        using var t = new TempLine();
        var aWrite = new DateTime(2026, 12, 5, 14, 5, 0, DateTimeKind.Utc);
        string a = StorageKit.MakeLine(t.Dir, StorageKit.TimelineA, StorageKit.OnlineKey, SixEvents(), sessionStartedUtc: SessionStart, sessionLength: 86400);
        StorageKit.SetLastWrite(a, aWrite);
        string sim = StorageKit.MakeLine(t.Dir, StorageKit.TimelineB, RaceKey.Simulation("synthetic", 1), [JournalKit.Flag(1, 1.0)],
            created: StartB);
        string broken = Path.Combine(t.Dir, "20261205-220000_synthetic-ring_900000789_7c39e2f0");
        Directory.CreateDirectory(broken);
        File.WriteAllText(Path.Combine(broken, "race.json"), "{torn");

        // The journal of A cannot even be opened now; the catalog does not need it (no folding, 06 §14.5).
        using (new FileStream(Path.Combine(a, "events-000001.rcj"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.Equal(JournalStopReason.ReadError, JournalReader.ReadLine(a).StopReason);
            var catalog = RaceDirectory.ListSaved(t.Dir);
            Assert.Equal(MemoryOnlyReason.None, catalog.Failure);
            var only = Assert.Single(catalog.Lines); // the simulation timeline is not of the live space
            Assert.Equal((a, StorageKit.TimelineA, StorageKit.OnlineKey, TimelineStatus.Active, (DateTime?)aWrite, true),
                (only.Directory, only.TimelineId, only.RaceKey, only.Status, only.LastEventUtc, only.IsOpen));
            Assert.Equal(1, catalog.Unlisted);
        }
        Assert.True(Directory.Exists(sim));
        Assert.Empty(RaceDirectory.ListSaved(Path.Combine(t.Dir, "missing")).Lines);
    }

    [Fact]
    public void Aborted_comes_only_from_the_users_refusal_and_the_files_stay()
    {
        using var t = new TempLine();
        string a = StorageKit.MakeLine(t.Dir, StorageKit.TimelineA, StorageKit.OnlineKey, SixEvents(), sessionStartedUtc: SessionStart, sessionLength: 86400);
        Assert.Equal(TimelineStatus.Recovered, Recovery.RecoverActive(t.Dir, Now).Line!.Status);
        var journal = Segments(a);

        var aborted = RaceDirectory.AbortLine(a, new DateTime(2026, 12, 5, 22, 1, 0, DateTimeKind.Utc));
        Assert.True(aborted.Ok);
        var m = RaceManifestFile.Read(a).Line!;
        Assert.Equal(TimelineStatus.Aborted, m.Status);
        Assert.Equal(LineCloseReason.User, m.CloseReason);
        Assert.Equal(new DateTime(2026, 12, 5, 22, 1, 0, DateTimeKind.Utc), m.ClosedUtc);
        Assert.Equal(journal, Segments(a));                                    // nothing deleted (06 §9.3)

        var r = Recovery.RecoverActive(t.Dir, Now.AddHours(1));
        Assert.Equal(RecoveryOutcome.NothingToRecover, r.Outcome);
        Assert.Equal(TimelineStatus.Aborted, Assert.Single(r.Catalog).Status);
        var before = StorageKit.Snapshot(a);
        var re = Recovery.Reopen(a);
        Assert.Equal(RecoveryOutcome.Refused, re.Outcome);
        Assert.False(re.CanContinueWriting);
        Assert.Equal(before, StorageKit.Snapshot(a));
        Assert.Equal(6, JournalReader.ReadLine(a).Events.Count);
    }

    [Fact]
    public void Marking_incomplete_keeps_the_first_reason_and_closing_keeps_it()
    {
        using var t = new TempLine();
        string a = StorageKit.MakeLine(t.Dir, StorageKit.TimelineA, StorageKit.OnlineKey, SixEvents(), sessionStartedUtc: SessionStart, sessionLength: 86400);
        var journal = Segments(a);
        Assert.True(RaceDirectory.MarkIncomplete(a, IncompleteReason.FlushBudgetExceeded).Ok);
        Assert.True(RaceDirectory.MarkIncomplete(a, IncompleteReason.JournalWriteFailed).Ok);
        var m = RaceManifestFile.Read(a).Line!;
        Assert.Equal((TimelineStatus.Incomplete, IncompleteReason.FlushBudgetExceeded, true), (m.Status, m.Manifest.IncompleteReason, m.IsOpen));
        Assert.True(RaceDirectory.CloseLine(a, LineCloseReason.User, Now).Ok);
        m = RaceManifestFile.Read(a).Line!;
        Assert.Equal((TimelineStatus.Incomplete, IncompleteReason.FlushBudgetExceeded, LineCloseReason.User), (m.Status, m.Manifest.IncompleteReason, m.CloseReason));
        Assert.Equal(journal, Segments(a));
        Assert.Throws<ArgumentOutOfRangeException>(() => RaceDirectory.MarkIncomplete(a, IncompleteReason.None));

        var failed = RaceDirectory.MarkIncomplete(a, IncompleteReason.Cancelled, new FailingIo { WriteAtomicFails = StorageKit.DiskFull() });
        Assert.True(failed.Ok); // already Incomplete: nothing to write
        string b = StorageKit.MakeLine(t.Dir, StorageKit.TimelineB, KeyB, [JournalKit.Flag(1, 10.0)], created: StartB);
        var refused = RaceDirectory.CloseLine(b, LineCloseReason.NewRace, Now, IncompleteReason.None, new FailingIo { WriteAtomicFails = StorageKit.DiskFull() });
        Assert.False(refused.Ok);
        Assert.Equal(MemoryOnlyReason.DiskFull, refused.MemoryOnlyReason);
        Assert.Equal(TimelineStatus.Active, RaceManifestFile.Read(b).Line!.Status);
    }

    // ================================================================ conservative journal state (06 §8.2, DL-030)

    public enum Loss { TornTail, SeqGap }

    [Theory]
    [InlineData(Loss.TornTail)]
    [InlineData(Loss.SeqGap)]
    public void An_Active_manifest_whose_Incomplete_was_never_written_is_judged_by_the_segments(Loss loss)
    {
        using var t = new TempLine();
        var events = SixEvents();
        var (dir, bounds) = LineWithBoundaries(t.Dir, events, SessionStart, 86400);
        string seg1 = Path.Combine(dir, "events-000001.rcj");
        string damagedSegment;
        byte[] tail;
        switch (loss)
        {
            case Loss.TornTail:
            {
                // The write of batch 7 failed half way, and so did the write of Incomplete: the manifest still says Active.
                byte[] batch = JournalKit.Batch(7, 1, System.Text.Encoding.UTF8.GetString(EventCodec.Encode(JournalKit.Lap(7, 7400.0, lap: 3))));
                tail = batch[..20];
                File.WriteAllBytes(seg1, [.. File.ReadAllBytes(seg1), .. tail]);
                damagedSegment = seg1;
                break;
            }
            default:
            {
                // Batches 7 and 8 never reached the disk, a later writer went on at Seq 9 in a new segment.
                StorageKit.Continue(dir, StorageKit.TimelineA, 9, [JournalKit.Lap(9, 8000.0, lap: 3)]);
                damagedSegment = Path.Combine(dir, "events-000002.rcj");
                tail = File.ReadAllBytes(damagedSegment)[32..];
                break;
            }
        }
        StorageKit.SetLastWrite(dir, new DateTime(2026, 12, 5, 14, 5, 0, DateTimeKind.Utc));
        Assert.Equal(TimelineStatus.Active, RaceManifestFile.Read(dir).Line!.Status);

        var r = Recovery.RecoverActive(t.Dir, Now);

        Assert.Equal(RecoveryOutcome.Recovered, r.Outcome);
        Assert.True(r.CanContinueWriting);
        Assert.Equal(JournalState.Incomplete, r.Journal);
        Assert.Equal(TimelineStatus.Incomplete, r.Line!.Status);                          // in memory ...
        Assert.Equal(IncompleteReason.JournalWriteFailed, r.Line.Manifest.IncompleteReason);
        var onDisk = RaceManifestFile.Read(dir).Line!;
        Assert.Equal(r.Line, onDisk);                                                       // ... and in the manifest
        Assert.Equal(LineCloseReason.None, onDisk.CloseReason);                             // not closed, never Closed
        Assert.Equal(loss == Loss.SeqGap ? JournalStopReason.SeqGap : JournalStopReason.BatchPastEndOfFile, r.Lines.Single().StopReason);
        AssertSameEvents(events, r.Events);                                                 // the whole batches
        Assert.Equal(7, r.NextSeq);
        Assert.Equal([damagedSegment + ".corrupt-tail"], r.CorruptTails.ToArray());
        Assert.Equal(tail, File.ReadAllBytes(damagedSegment + ".corrupt-tail"));
        Assert.Equal(loss == Loss.SeqGap ? 32 : bounds[6], new FileInfo(damagedSegment).Length);

        var files = StorageKit.Snapshot(dir);
        var again = Recovery.RecoverActive(t.Dir, Now.AddMinutes(5));
        Assert.Equal(files, StorageKit.Snapshot(dir));
        Assert.Equal(r.Line, again.Line);
        Assert.Equal(JournalState.Incomplete, again.Journal);
        AssertSameEvents(r.Events, again.Events);
        Assert.Equal(7, again.NextSeq);

        // The continuation is read past the cut damage: Seq 7 follows 6.
        StorageKit.Continue(dir, StorageKit.TimelineA, 7, [again.CreateRestartGap(9000.0, 2)]);
        Assert.Equal([1L, 2, 3, 4, 5, 6, 7], JournalReader.ReadLine(dir).Events.Select(e => e.Seq).ToArray());
    }

    [Fact]
    public void A_Closed_manifest_over_a_truncated_last_segment_becomes_Incomplete()
    {
        using var t = new TempLine();
        var events = SixEvents();
        var (dir, bounds) = LineWithBoundaries(t.Dir, events, SessionStart, 86400);
        var closedAt = new DateTime(2026, 12, 5, 20, 59, 0, DateTimeKind.Utc);
        Assert.True(RaceDirectory.CloseLine(dir, LineCloseReason.NewRace, closedAt).Ok);
        string seg = Path.Combine(dir, "events-000001.rcj");
        byte[] original = File.ReadAllBytes(seg);
        File.WriteAllBytes(seg, original[..(int)(bounds[6] - 7)]); // the last batch lost its last 7 bytes
        var lastWrite = new DateTime(2026, 12, 5, 14, 5, 0, DateTimeKind.Utc);
        StorageKit.SetLastWrite(dir, lastWrite);

        var r = Recovery.RecoverActive(t.Dir, Now);

        Assert.Equal(RecoveryOutcome.NothingToRecover, r.Outcome); // closed: not recovered, but checked
        Assert.Empty(r.ClosedLines);
        var check = Assert.Single(r.Lines);
        Assert.Equal(TimelineStatus.Closed, check.StatusFound);
        Assert.Equal(JournalState.Incomplete, check.Journal);
        Assert.Equal(JournalStopReason.BatchPastEndOfFile, check.StopReason);
        Assert.True(check.FullRead);
        Assert.True(check.ManifestUpToDate);
        var m = RaceManifestFile.Read(dir).Line!;
        Assert.Equal(check.Line, m);
        Assert.Equal((TimelineStatus.Incomplete, IncompleteReason.JournalWriteFailed, LineCloseReason.NewRace, (DateTime?)closedAt),
            (m.Status, m.Manifest.IncompleteReason, m.CloseReason, m.ClosedUtc));
        Assert.Equal(original[(int)bounds[5]..(int)(bounds[6] - 7)], File.ReadAllBytes(seg + ".corrupt-tail"));
        Assert.Equal(original[..(int)bounds[5]], File.ReadAllBytes(seg));                // five whole batches remain
        Assert.Equal(lastWrite, File.GetLastWriteTimeUtc(seg));
        AssertSameEvents(events.Take(5).ToList(), JournalReader.ReadLine(dir).Events);

        var files = StorageKit.Snapshot(dir);
        var again = Recovery.RecoverActive(t.Dir, Now.AddMinutes(5));
        Assert.Equal(files, StorageKit.Snapshot(dir));
        Assert.Equal(r.Catalog, again.Catalog);
        Assert.Equal(JournalState.Incomplete, Assert.Single(again.Lines).Journal);
        Assert.False(again.Lines[0].FullRead); // nothing found any more: headers and the last segment only

        var re = Recovery.Reopen(dir);
        Assert.Equal(6, re.NextSeq);
        Assert.Equal(TimelineStatus.Active, RaceManifestFile.Read(dir).Line!.Status);
    }

    [Fact]
    public void A_manifest_that_cannot_be_written_keeps_the_damage_and_the_next_start_decides_the_same()
    {
        using var t = new TempLine();
        var events = SixEvents();
        var (dir, bounds) = LineWithBoundaries(t.Dir, events, SessionStart, 86400);
        string seg = Path.Combine(dir, "events-000001.rcj");
        File.WriteAllBytes(seg, [.. File.ReadAllBytes(seg), .. new byte[] { 0x52, 0x43, 0x4A }]);
        StorageKit.SetLastWrite(dir, new DateTime(2026, 12, 5, 14, 5, 0, DateTimeKind.Utc));
        string manifest = Path.Combine(dir, "race.json");
        var before = StorageKit.Snapshot(dir);

        // The seam: access denied on every manifest write.
        var io = new FailingIo { WriteAtomicFails = StorageKit.Denied() };
        var seam = Recovery.RecoverActive(t.Dir, Now, new RecoveryOptions { Io = io });
        Assert.Equal(MemoryOnlyReason.AccessDenied, seam.MemoryOnlyReason);
        Assert.Equal(before, StorageKit.Snapshot(dir));
        Assert.DoesNotContain(io.Calls, c => c.StartsWith("CopyRange", StringComparison.Ordinal) || c.StartsWith("Truncate", StringComparison.Ordinal));

        // The real file system: a read-only race.json.
        File.SetAttributes(manifest, FileAttributes.ReadOnly);
        try
        {
            var results = new[] { Recovery.RecoverActive(t.Dir, Now), Recovery.RecoverActive(t.Dir, Now.AddMinutes(5)) };
            foreach (var r in results)
            {
                Assert.Equal(RecoveryOutcome.Recovered, r.Outcome);
                Assert.NotEqual(MemoryOnlyReason.None, r.MemoryOnlyReason);
                Assert.False(r.CanContinueWriting);
                Assert.Equal(TimelineStatus.Incomplete, r.Line!.Status);           // decided in memory
                Assert.Equal(JournalState.Incomplete, r.Journal);
                Assert.False(Assert.Single(r.Lines).ManifestUpToDate);
                Assert.Equal(TimelineStatus.Incomplete, Assert.Single(r.Catalog).Status);
                AssertSameEvents(events, r.Events);                                 // no data lost
                Assert.Equal(7, r.NextSeq);
                Assert.Empty(r.CorruptTails);
                Assert.Equal(before, StorageKit.Snapshot(dir));                     // nothing cut, no temporary file left
                Assert.Equal(TimelineStatus.Active, RaceManifestFile.Read(dir).Line!.Status);
            }
            Assert.Equal(results[0].MemoryOnlyReason, results[1].MemoryOnlyReason);
        }
        finally
        {
            File.SetAttributes(manifest, FileAttributes.Normal);
        }

        // Writable again: the same decision is written, then the tail is saved and cut.
        var ok = Recovery.RecoverActive(t.Dir, Now.AddMinutes(10));
        Assert.True(ok.CanContinueWriting);
        Assert.Equal(TimelineStatus.Incomplete, RaceManifestFile.Read(dir).Line!.Status);
        Assert.Equal(bounds[6], new FileInfo(seg).Length);
        Assert.Equal(new byte[] { 0x52, 0x43, 0x4A }, File.ReadAllBytes(seg + ".corrupt-tail"));
    }

    [Fact]
    public void A_timeline_closed_by_the_user_is_not_recovered()
    {
        using var t = new TempLine();
        string dir = StorageKit.MakeLine(t.Dir, StorageKit.TimelineA, StorageKit.OnlineKey, SixEvents(), sessionStartedUtc: SessionStart, sessionLength: 86400);
        Assert.True(RaceDirectory.CloseLine(dir, LineCloseReason.User, Now).Ok);
        var r = Recovery.RecoverActive(t.Dir, Now.AddMinutes(1));
        Assert.Equal(RecoveryOutcome.NothingToRecover, r.Outcome);
        Assert.Empty(r.ClosedLines);
        Assert.Equal(TimelineStatus.Closed, RaceManifestFile.Read(dir).Line!.Status);
    }
}
