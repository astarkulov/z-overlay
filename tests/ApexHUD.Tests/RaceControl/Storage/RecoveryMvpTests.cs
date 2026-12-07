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

    // ================================================================ no space, no access, size limit (06 §14.3)

    [Fact]
    public void A_full_disk_while_saving_the_tail_leaves_the_segment_whole_and_reports_memory_only()
    {
        using var t = new TempLine();
        var events = SixEvents();
        var (dir, _) = LineWithBoundaries(t.Dir, events, SessionStart, 86400);
        string seg = Path.Combine(dir, "events-000001.rcj");
        File.WriteAllBytes(seg, [.. File.ReadAllBytes(seg), .. new byte[] { 0x52, 0x43, 0x4A }]);
        var before = StorageKit.Snapshot(dir);

        var io = new FailingIo { CopyRangeFails = StorageKit.DiskFull() };
        var r = Recovery.RecoverActive(t.Dir, Now, new RecoveryOptions { Io = io });

        Assert.Equal(RecoveryOutcome.Recovered, r.Outcome);
        Assert.Equal(MemoryOnlyReason.DiskFull, r.MemoryOnlyReason);
        Assert.False(r.CanContinueWriting);
        AssertSameEvents(events, r.Events);                   // history is still restored, in memory
        Assert.Equal(before, StorageKit.Snapshot(dir));       // no copy → no cut (06 §14.3)
        Assert.DoesNotContain(io.Calls, c => c.StartsWith("Truncate", StringComparison.Ordinal));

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
        Assert.Equal(TimelineStatus.Aborted, c.Status); // recovered, never continued (06 §11)
        var m = RaceManifestFile.Read(dir).Line!;
        Assert.Equal(TimelineStatus.Aborted, m.Status);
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
    public void A_later_race_in_the_same_space_closes_the_older_open_timeline()
    {
        using var t = new TempLine();
        string older = StorageKit.MakeLine(t.Dir, StorageKit.TimelineA, StorageKit.OnlineKey, SixEvents(), sessionStartedUtc: SessionStart, sessionLength: 86400);
        string newer = StorageKit.MakeLine(t.Dir, StorageKit.TimelineB, RaceKey.LiveOnline(900_000_456, 2), [JournalKit.Flag(1, 10.0)],
            created: new DateTime(2026, 12, 5, 21, 0, 0, DateTimeKind.Utc), sessionStartedUtc: new DateTime(2026, 12, 5, 21, 0, 0, DateTimeKind.Utc), sessionLength: 10800);

        var r = Recovery.RecoverActive(t.Dir, Now);
        Assert.Equal(newer, r.LineDirectory);
        Assert.Equal(StorageKit.TimelineB, r.Line!.TimelineId);
        var c = Assert.Single(r.ClosedLines);
        Assert.Equal(older, c.Directory);
        Assert.Equal(LineCloseReason.NewRace, c.Reason);
        Assert.Equal(TimelineStatus.Aborted, RaceManifestFile.Read(older).Line!.Status);
        Assert.Equal(6, JournalReader.ReadLine(older).Events.Count); // data stays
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
