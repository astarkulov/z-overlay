using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using ApexHUD.Core.Diagnostics;
using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.RaceControl.Extraction;
using ApexHUD.Core.RaceControl.History;
using ApexHUD.Core.RaceControl.Storage;
using ApexHUD.Tests.RaceControl.Storage;
using Xunit;

namespace ApexHUD.Tests.RaceControl.History;

/// <summary>
/// HIST-06: the journal in the history thread (MVP) — <see cref="HistoryEngine"/> with <see cref="HistoryJournalOptions"/>
/// (06 §2, §7, §8.2, §14.2–§14.5; 05 §7.5; DL-022, DL-027…DL-031). AC-M-20…AC-M-23 at engine level.
/// Oracles (12 §3): (а) literals of 06 §7 (1 s, 256 events, immediate flush of user input) and 06 §14.3 (30 s retry);
/// (в) invariants — Seq of a timeline 1…n without holes or repeats as read back from the disk by <see cref="JournalReader"/>
/// (an independent reader, not the engine), files of a saved timeline byte for byte unchanged (SHA-256); (д) script
/// literals: session times, ids and counts are the script's, never read back from the engine.
/// Every file lives in a temporary folder of the test (never %AppData%); disk failures come from fake segment files
/// (<see cref="IJournalFile"/>) and a fake storage IO. All identities are synthetic.
/// </summary>
public sealed class HistoryJournalMvpTests : IDisposable
{
    private static readonly TimeSpan Patience = TimeSpan.FromMinutes(2);
    private static readonly Guid MarkA = new("7c0a0000-0000-4000-8000-0000000000a1");
    private static readonly Guid MarkA2 = new("7c0a0000-0000-4000-8000-0000000000a2");
    private static readonly Guid MarkB = new("7c0a0000-0000-4000-8000-0000000000b1");
    private static readonly DateTime Created = new(2026, 12, 5, 12, 0, 0, DateTimeKind.Utc);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "ApexHUD.Tests", "hist06-" + Guid.NewGuid().ToString("N"));
    private readonly List<DiskFiles> _files = new();
    private readonly List<IDisposable> _owned = new();

    public HistoryJournalMvpTests() => Log.FilePath = null; // warnings of the journal never go into the user's log

    public void Dispose()
    {
        foreach (var f in _files) f.KillAll();
        foreach (var d in _owned)
        {
            try { d.Dispose(); } catch (ObjectDisposedException) { }
        }
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch (IOException) { /* left for the OS */ }
        catch (UnauthorizedAccessException) { }
    }

    // ================================================================ rig

    private sealed class Rig
    {
        public required HistoryEngine Engine { get; init; }
        public required RaceEventChannel Channel { get; init; }
        public required DiskFiles Files { get; init; }

        public void Write(params RaceEventDraft[] drafts)
        {
            foreach (var d in drafts) Assert.True(Channel.TryWrite(d));
        }

        public void Process() => Engine.ProcessAvailable();
    }

    private Rig Start(HistoryRecordingMode mode = HistoryRecordingMode.LiveRaces, FakeTime? time = null, IStorageIo? io = null,
        long generation = 1, int capacity = 1024, bool thread = false, TimeSpan? budget = null, IAppliedEventSink? sink = null,
        DiskFiles? files = null)
    {
        files ??= new DiskFiles();
        _files.Add(files);
        var ch = new RaceEventChannel(capacity);
        _owned.Add(ch);
        var engine = new HistoryEngine(ch, new HistoryEngineOptions
        {
            Sink = sink,
            NewTimelineId = Ids.Sequential(1 + 100 * _files.Count),
            OnFault = (_, _) => { },
            RestartDelay = TimeSpan.FromMilliseconds(50),
            Priority = ThreadPriority.Normal,
            DisposeBudget = budget ?? TimeSpan.FromSeconds(3),
            Journal = new HistoryJournalOptions
            {
                LiveRoot = _root,
                InitialMode = mode,
                Time = time ?? new FakeTime(),
                Io = io,
                Writer = new JournalWriterOptions { OpenFile = files.Open },
            },
        });
        if (!thread) _owned.Add(engine);
        ch.BeginGeneration(generation);
        if (thread) engine.Start();
        return new Rig { Engine = engine, Channel = ch, Files = files };
    }

    private static void Until(Func<bool> condition, string what)
    {
        var sw = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(sw.Elapsed < Patience, "timed out waiting for: " + what);
            Thread.Sleep(5);
        }
    }

    private IReadOnlyList<string> Lines() => RaceDirectory.ListLines(_root);

    private string LineOf(Guid timelineId) => Lines().Single(d => RaceManifestFile.Read(d).Line!.TimelineId == timelineId);

    private static RaceLineManifest Manifest(string dir) => RaceManifestFile.Read(dir).Line!;

    private static IReadOnlyList<RaceEvent> Journal(string dir) => JournalReader.ReadLine(dir).Events;

    /// <summary>Seq read back from the disk is 1…n: no hole, no repeat (05 §7.2).</summary>
    private static void AssertSeq1ToN(IReadOnlyList<RaceEvent> events, long n)
    {
        Assert.Equal(n, events.Count);
        for (int i = 0; i < events.Count; i++) Assert.Equal(i + 1, events[i].Seq);
    }

    private static uint[] FlagsOf(IEnumerable<RaceEvent> events) =>
        events.Where(e => e.Kind == RaceEventKind.RaceFlagChanged).Select(e => e.PayloadAs<RaceFlagChangedPayload>().NewFlags).ToArray();

    private static Guid[] MarksOf(IEnumerable<RaceEvent> events) =>
        events.Where(e => e.Kind == RaceEventKind.ManualObservationAdded).Select(e => e.PayloadAs<ObservationAddedPayload>().ObservationId).ToArray();

    private static SortedDictionary<string, string> SegmentHashes(string dir)
    {
        var map = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var (_, path) in JournalFormat.ListSegments(dir)) map[Path.GetFileName(path)] = Convert.ToHexString(SHA256.HashData(JournalKit.ReadShared(path)));
        return map;
    }

    private static AddObservation Mark(Guid id, int entry = 1) =>
        new(id, entry, 1, new ObservationMarks { Kinds = ObservationKindSet.TyresNotChanged }, null, Created);

    /// <summary>Race <paramref name="sub"/>/2 at <paramref name="t"/>: session start and teams 1001 (slot 3, entry 0), 1002 (slot 5, entry 1).</summary>
    private static RaceEventDraft[] RaceStart(long gen, double t, long sub, int sessionNum = 2, int track = 42, SessionKind kind = SessionKind.Race) =>
        new[]
        {
            Drafts.Session(Drafts.Src(gen), t, sub, sessionNum, track, kind),
            Drafts.Entry(Drafts.Src(gen), t, 1001, 3, sessionNum: sessionNum),
            Drafts.Entry(Drafts.Src(gen), t, 1002, 5, sessionNum: sessionNum),
        };

    // ================================================================ what is written (D-13) and when (06 §7)

    [Fact]
    public void Recording_off_writes_nothing_and_switched_on_during_the_race_writes_it_from_Seq_1()
    {
        var rig = Start(HistoryRecordingMode.Off);
        rig.Write(RaceStart(1, 1000, 900_000_001));
        rig.Write(Drafts.Flag(Drafts.Src(1), 1010, 1));
        rig.Process();
        Assert.True(rig.Engine.TryEnqueue(Mark(MarkA)));
        rig.Process();

        Assert.Empty(Lines());
        Assert.Empty(rig.Files.Opened);
        Assert.Equal(RecordingState.Off, rig.Engine.Current.Runtime.Recording);
        Assert.Equal(DurabilityState.MemoryOnly, rig.Engine.Current.Runtime.DurabilityOf(MarkA));

        Assert.True(rig.Engine.TryEnqueue(new SetHistoryRecording(HistoryRecordingMode.LiveRaces)));
        rig.Process();
        Assert.Equal(RecordingState.Recording, rig.Engine.Current.Runtime.Recording);
        rig.Write(Drafts.Flag(Drafts.Src(1), 1020, 2));
        rig.Process();
        Assert.True(rig.Engine.TryEnqueue(Mark(MarkA2)));
        rig.Process();

        var dir = Assert.Single(Lines());
        var events = Journal(dir);
        AssertSeq1ToN(events, 7); // session, 2 entries, flag 1, mark A, flag 2, mark A2
        Assert.Equal(new uint[] { 1, 2 }, FlagsOf(events));
        Assert.Equal(new[] { MarkA, MarkA2 }, MarksOf(events));
        Assert.Equal(DurabilityState.Durable, rig.Engine.Current.Runtime.DurabilityOf(MarkA2));
        Assert.Equal(7, rig.Engine.Current.Runtime.DurableSeq);

        // Off again: flushed and closed; later events stay in memory.
        Assert.True(rig.Engine.TryEnqueue(new SetHistoryRecording(HistoryRecordingMode.Off)));
        rig.Process();
        rig.Write(Drafts.Flag(Drafts.Src(1), 1030, 3));
        rig.Process();
        Assert.Equal(RecordingState.Off, rig.Engine.Current.Runtime.Recording);
        Assert.Equal(7, Journal(dir).Count);
    }

    [Fact]
    public void Only_the_Live_space_is_written_other_spaces_are_MemoryOnly_NotLiveSpace()
    {
        var rig = Start();
        rig.Write(RaceStart(1, 1000, 900_000_001));
        rig.Write(Drafts.Flag(Drafts.Src(1), 1010, 1));
        rig.Write(Drafts.Flag(Drafts.Src(1, replay: ReplayMode.Replay), 500, 2)); // iRacing replay: not live
        rig.Write(Drafts.Flag(Drafts.Src(1), 1020, 3));
        rig.Process();
        rig.Channel.BeginGeneration(2);
        var playback = Drafts.Src(2, HistorySpace.FilePlayback);
        rig.Write(Drafts.Session(playback, 10, 900_000_001), Drafts.Flag(playback, 20, 4));
        rig.Process();
        rig.Engine.Dispose();

        var dir = Assert.Single(Lines());
        var events = Journal(dir);
        Assert.Equal(new uint[] { 1, 3 }, FlagsOf(events)); // flag 2 (replay) and 4 (playback) are never on disk
        Assert.DoesNotContain(events, e => e.Kind == RaceEventKind.RaceSessionStarted && e.Header.SessionTime == 10);
        var byKey = rig.Engine.Timelines.ToDictionary(t => t.Timeline.Space);
        Assert.Equal(RecordingState.Recording, byKey[HistorySpace.Live].Runtime.Recording);
        foreach (var space in new[] { HistorySpace.IracingReplay, HistorySpace.FilePlayback })
        {
            Assert.Equal(RecordingState.MemoryOnly, byKey[space].Runtime.Recording);
            Assert.Equal(MemoryOnlyReason.NotLiveSpace, byKey[space].Runtime.MemoryOnlyReason);
        }
        Assert.Equal(byKey[HistorySpace.Live].Timeline.TimelineId, Manifest(dir).TimelineId);
    }

    [Fact]
    public void A_mark_is_flushed_at_once_and_Durable_only_after_the_writer_confirms_it()
    {
        var sink = new DurabilitySink();
        var time = new FakeTime();
        var rig = Start(time: time, sink: sink);
        rig.Write(RaceStart(1, 1000, 900_000_001));
        rig.Write(Drafts.Flag(Drafts.Src(1), 1010, 1));
        rig.Process();
        Assert.Equal(0, rig.Files.Flushes); // automatic events wait for their batch (06 §7)
        Assert.Equal(0, rig.Engine.Current.Runtime.DurableSeq);

        Assert.True(rig.Engine.TryEnqueue(Mark(MarkA)));
        rig.Process();
        Assert.Equal(1, rig.Files.Flushes); // the pending automatic events and the mark, one Flush(true) at once
        Assert.Equal(DurabilityState.Pending, Assert.Single(sink.AtApply)); // not Durable before the writer confirmed it
        Assert.Equal(DurabilityState.Durable, rig.Engine.Current.Runtime.DurabilityOf(MarkA));
        Assert.Equal(5, rig.Engine.Current.Runtime.DurableSeq);
        Assert.Equal(new[] { MarkA }, MarksOf(Journal(Assert.Single(Lines())))); // on disk without any timer

        // A flush that fails: the mark is Failed, never Durable.
        rig.Files.FailFlush = new IOException("synthetic flush failure");
        Assert.True(rig.Engine.TryEnqueue(Mark(MarkA2)));
        rig.Process();
        Assert.Equal(DurabilityState.Failed, rig.Engine.Current.Runtime.DurabilityOf(MarkA2));
        Assert.Equal(DurabilityState.Durable, rig.Engine.Current.Runtime.DurabilityOf(MarkA));
        Assert.Equal(5, rig.Engine.Current.Runtime.DurableSeq);
    }

    [Fact]
    public void Automatic_events_are_written_after_1_s_or_at_256_events()
    {
        var time = new FakeTime();
        var rig = Start(time: time);
        rig.Write(RaceStart(1, 1000, 900_000_001));
        rig.Process();
        time.Advance(TimeSpan.FromMilliseconds(999));
        rig.Process();
        Assert.Equal(0, rig.Files.Flushes);
        time.Advance(TimeSpan.FromMilliseconds(1));
        rig.Process();
        Assert.Equal(1, rig.Files.Flushes); // 1 s after the oldest pending event (06 §7)
        Assert.Equal(3, rig.Engine.Current.Runtime.DurableSeq);

        for (uint i = 1; i <= 255; i++) rig.Write(Drafts.Flag(Drafts.Src(1), 1000 + i, i));
        rig.Process();
        Assert.Equal(1, rig.Files.Flushes); // 255 pending
        rig.Write(Drafts.Flag(Drafts.Src(1), 1256, 256));
        rig.Process();
        Assert.Equal(2, rig.Files.Flushes); // the 256th fills the batch
        Assert.Equal(259, rig.Engine.Current.Runtime.DurableSeq);
        AssertSeq1ToN(Journal(Assert.Single(Lines())), 259);
    }

    [Fact]
    public void Dispose_drains_the_channel_applies_the_accumulated_gap_and_flushes_the_journal()
    {
        var rig = Start(capacity: 16);
        rig.Process(); // the engine runs (recording on), nothing in the channel yet
        rig.Write(Drafts.Session(Drafts.Src(1), 0, 900_000_001));       // 1
        for (uint i = 1; i <= 15; i++) rig.Write(Drafts.Flag(Drafts.Src(1), i, i)); // 2…16
        Assert.False(rig.Channel.TryWrite(Drafts.Flag(Drafts.Src(1), 16, 16)));      // 17 lost
        Assert.False(rig.Channel.TryWrite(Drafts.Flag(Drafts.Src(1), 17, 17)));      // 18 lost
        Assert.Empty(Lines());
        rig.Engine.Dispose(); // the final pass does it all (05 §7.5)

        var dir = Assert.Single(Lines());
        var events = Journal(dir);
        AssertSeq1ToN(events, 17);
        Assert.Equal(Enumerable.Range(1, 15).Select(i => (uint)i), FlagsOf(events));
        var gap = events[^1].PayloadAs<TelemetryGapPayload>();
        Assert.Equal((RaceEventKind.TelemetryGapDetected, GapReason.ChannelOverflow, 2ul), (events[^1].Kind, gap.Reason, gap.Dropped));
        Assert.Equal(TimelineStatus.Active, Manifest(dir).Status); // a complete exit is not a closing rule (06 §8.2 p.6)
        Assert.All(rig.Files.Opened, f => Assert.True(f.Closed));
    }

    [Fact]
    public void Disposed_before_Start_the_journal_does_no_IO_on_the_disposing_thread()
    {
        var io = new ThreadIo();
        var rig = Start(io: io);
        rig.Write(RaceStart(1, 1000, 900_000_001));
        rig.Engine.Dispose(); // never started, never processed: the final pass runs here, in memory only

        Assert.Equal(TimelineStatus.Active, rig.Engine.Current.Timeline.Status); // the drafts were applied
        Assert.False(Directory.Exists(_root));
        Assert.Empty(rig.Files.Threads);
        Assert.Empty(io.Threads);
    }

    // ================================================================ restore and continuation (06 §8.2, §14.4, DL-022)

    [Fact]
    public void After_a_restart_the_Active_line_is_folded_and_continues_with_ProcessRestart_own_entry_and_marks_kept()
    {
        var first = Start();
        first.Write(RaceStart(1, 1000, 900_000_001));
        first.Write(Drafts.Flag(Drafts.Src(1), 1100, 1));
        first.Process();
        Assert.True(first.Engine.TryEnqueue(new SetOwnEntry(1)));
        Assert.True(first.Engine.TryEnqueue(Mark(MarkA)));
        first.Process();
        var id = first.Engine.Current.Timeline.TimelineId;
        first.Engine.Dispose();
        var dir = LineOf(id);
        Assert.Equal(TimelineStatus.Active, Manifest(dir).Status);

        // A new process; the race comes back 7 h of session time later (06 §14.4: no maximum absence).
        var second = Start(generation: 1);
        second.Process();
        var restored = second.Engine.Current;
        Assert.Equal(id, restored.Timeline.TimelineId);
        Assert.Equal(TimelineStatus.Recovered, restored.Timeline.Status);
        Assert.Equal(6, restored.LastSeq);
        Assert.Equal((1, OwnEntrySource.User), (restored.OwnEntryId, restored.OwnEntrySource));
        Assert.Equal(DurabilityState.Durable, restored.Runtime.DurabilityOf(MarkA));

        second.Write(Drafts.Flag(Drafts.Src(1), 26300, 2)); // before the session start: waits
        second.Write(RaceStart(1, 26310, 900_000_001));
        second.Write(Drafts.Flag(Drafts.Src(1), 26400, 3));
        second.Process();
        var now = second.Engine.Current;
        Assert.Equal(id, now.Timeline.TimelineId);
        Assert.Equal(TimelineStatus.Active, now.Timeline.Status);
        Assert.True(now.Runtime.Recovered);
        Assert.Equal((1, OwnEntrySource.User), (now.OwnEntryId, now.OwnEntrySource));
        Assert.True(now.Observations.ContainsKey(MarkA));
        second.Engine.Dispose();

        Assert.Equal(new[] { dir }, Lines());
        var events = Journal(dir);
        AssertSeq1ToN(events, 9); // 6 before, then ProcessRestart, flag 2, flag 3 (session and teams are duplicates)
        var restart = events[6].PayloadAs<TelemetryGapPayload>();
        Assert.Equal((RaceEventKind.TelemetryGapDetected, GapReason.ProcessRestart, 1100.0, 26300.0),
            (events[6].Kind, restart.Reason, restart.FromSessionTime, restart.ToSessionTime));
        Assert.Single(events, e => e.Kind == RaceEventKind.TelemetryGapDetected); // journaled once (DL-031 (в))
        Assert.Equal(new uint[] { 1, 2, 3 }, FlagsOf(events));
        Assert.Equal(2, JournalFormat.ListSegments(dir).Count); // continued in a new segment (06 §8.2 p.5)
        Assert.Equal(TimelineStatus.Active, Manifest(dir).Status);
    }

    [Fact]
    public void Offline_after_a_restart_is_a_new_line_and_the_saved_one_is_not_changed()
    {
        var first = Start();
        first.Write(Drafts.Session(Drafts.Src(1), 100, 0, sessionNum: 0, trackId: 42), Drafts.Flag(Drafts.Src(1), 200, 1, sessionNum: 0));
        first.Process();
        var savedId = first.Engine.Current.Timeline.TimelineId;
        first.Engine.Dispose();
        var savedDir = LineOf(savedId);
        var before = SegmentHashes(savedDir);

        var second = Start();
        second.Write(Drafts.Session(Drafts.Src(1), 300, 0, sessionNum: 0, trackId: 42), Drafts.Flag(Drafts.Src(1), 310, 2, sessionNum: 0));
        second.Process();
        Assert.NotEqual(savedId, second.Engine.Current.Timeline.TimelineId);
        second.Engine.Dispose();

        Assert.Equal(2, Lines().Count);
        Assert.Equal(before, SegmentHashes(savedDir));
        Assert.Equal(new uint[] { 1 }, FlagsOf(Journal(savedDir)));
        Assert.Equal(new uint[] { 2 }, FlagsOf(Journal(LineOf(second.Engine.Current.Timeline.TimelineId))));
        var saved = Manifest(savedDir);
        Assert.Equal((TimelineStatus.Recovered, LineCloseReason.NewRace), (saved.Status, saved.CloseReason)); // closed unchanged (SC-25)
    }

    // ================================================================ return to a saved race (06 §14.5, DL-027, DL-031)

    [Fact]
    public void A_then_B_then_A_without_restart_keeps_one_line_per_race_with_both_marks()
    {
        var rig = Start();
        rig.Write(RaceStart(1, 1000, 900_000_001));
        rig.Write(Drafts.Flag(Drafts.Src(1), 1010, 1));
        rig.Process();
        Assert.True(rig.Engine.TryEnqueue(Mark(MarkA)));
        rig.Process();
        var a = rig.Engine.Current.Timeline.TimelineId;
        rig.Write(RaceStart(1, 200, 900_000_002));
        rig.Process();
        Assert.True(rig.Engine.TryEnqueue(Mark(MarkB)));
        rig.Process();
        var b = rig.Engine.Current.Timeline.TimelineId;
        Assert.Equal(LineCloseReason.NewRace, Manifest(LineOf(a)).CloseReason);
        rig.Write(RaceStart(1, 1500, 900_000_001));
        rig.Write(Drafts.Flag(Drafts.Src(1), 1510, 2));
        rig.Process();
        Assert.True(rig.Engine.TryEnqueue(Mark(MarkA2)));
        rig.Process();
        Assert.Equal(a, rig.Engine.Current.Timeline.TimelineId);
        rig.Engine.Dispose();

        Assert.Equal(2, Lines().Count);
        var aEvents = Journal(LineOf(a));
        var bEvents = Journal(LineOf(b));
        AssertSeq1ToN(aEvents, aEvents.Count);
        AssertSeq1ToN(bEvents, bEvents.Count);
        Assert.Equal(new uint[] { 1, 2 }, FlagsOf(aEvents));
        Assert.Equal(new[] { MarkA, MarkA2 }, MarksOf(aEvents));
        Assert.Equal(new[] { MarkB }, MarksOf(bEvents));
        Assert.Single(aEvents, e => e.Kind == RaceEventKind.TelemetryGapDetected && e.PayloadAs<TelemetryGapPayload>().Reason == GapReason.SourceChanged);
        Assert.DoesNotContain(aEvents, e => e.Kind == RaceEventKind.TelemetryGapDetected && e.PayloadAs<TelemetryGapPayload>().Reason == GapReason.ProcessRestart);
        Assert.Equal(TimelineStatus.Active, Manifest(LineOf(a)).Status);
        Assert.Equal((TimelineStatus.Closed, LineCloseReason.NewRace), (Manifest(LineOf(b)).Status, Manifest(LineOf(b)).CloseReason));
    }

    [Fact]
    public void A_generation_change_of_the_same_race_keeps_one_line_the_old_gap_first_and_the_manifest_open()
    {
        // SC-23 order (05 §7.5) with DL-031 (а): the gap closed in generation 1 comes before RaceSessionEnded{SourceChanged},
        // then the SourceChanged gap and the events of generation 2 — one line on disk, Seq 1…n.
        var rig = Start(capacity: 16);
        rig.Write(Drafts.Session(Drafts.Src(1), 0, 900_000_001));                   // 1
        for (uint i = 1; i <= 15; i++) rig.Write(Drafts.Flag(Drafts.Src(1), i, i)); // 2…16
        Assert.False(rig.Channel.TryWrite(Drafts.Flag(Drafts.Src(1), 16, 16)));      // 17 lost
        Assert.False(rig.Channel.TryWrite(Drafts.Flag(Drafts.Src(1), 17, 17)));      // 18 lost
        rig.Channel.BeginGeneration(2);
        rig.Process();
        rig.Write(Drafts.Session(Drafts.Src(2), 500, 900_000_001), Drafts.Flag(Drafts.Src(2), 510, 100));
        rig.Process();
        var dir = Assert.Single(Lines());
        Assert.Equal(TimelineStatus.Active, Manifest(dir).Status); // a source change is not a closing rule (06 §8.2 p.6)
        rig.Engine.Dispose();

        var events = Journal(dir);
        AssertSeq1ToN(events, 20); // session, 15 flags, overflow gap, RaceSessionEnded, SourceChanged gap, flag 100
        Assert.Equal((RaceEventKind.TelemetryGapDetected, GapReason.ChannelOverflow, 2ul),
            (events[16].Kind, events[16].PayloadAs<TelemetryGapPayload>().Reason, events[16].PayloadAs<TelemetryGapPayload>().Dropped));
        Assert.Equal((RaceEventKind.RaceSessionEnded, SessionEndReason.SourceChanged), (events[17].Kind, events[17].PayloadAs<SessionEndedPayload>().Reason));
        Assert.Equal((RaceEventKind.TelemetryGapDetected, GapReason.SourceChanged), (events[18].Kind, events[18].PayloadAs<TelemetryGapPayload>().Reason));
        Assert.Equal(100u, FlagsOf(events)[^1]);
        Assert.Equal(TimelineStatus.Active, Manifest(dir).Status);
    }

    [Fact]
    public void A_then_B_restart_then_A_continues_the_saved_closed_line_with_ProcessRestart()
    {
        var first = Start();
        first.Write(RaceStart(1, 1000, 900_000_001));
        first.Write(Drafts.Flag(Drafts.Src(1), 1010, 1));
        first.Process();
        Assert.True(first.Engine.TryEnqueue(Mark(MarkA)));
        first.Process();
        var a = first.Engine.Current.Timeline.TimelineId;
        first.Write(RaceStart(1, 200, 900_000_002));
        first.Process();
        Assert.True(first.Engine.TryEnqueue(Mark(MarkB)));
        first.Process();
        var b = first.Engine.Current.Timeline.TimelineId;
        first.Engine.Dispose();
        var aDir = LineOf(a);
        var bDir = LineOf(b);
        Assert.Equal(TimelineStatus.Closed, Manifest(aDir).Status);
        var bBefore = SegmentHashes(bDir);
        long aLast = Journal(aDir).Count;

        var second = Start();
        second.Process(); // B is the open line: restored, waits for its race
        Assert.Equal(b, second.Engine.Current.Timeline.TimelineId);
        second.Write(RaceStart(1, 1500, 900_000_001));
        second.Write(Drafts.Flag(Drafts.Src(1), 1510, 2));
        second.Process();
        Assert.Equal(a, second.Engine.Current.Timeline.TimelineId);
        Assert.Equal(DurabilityState.Durable, second.Engine.Current.Runtime.DurabilityOf(MarkA));
        Assert.True(second.Engine.TryEnqueue(Mark(MarkA2)));
        second.Process();
        second.Engine.Dispose();

        Assert.Equal(2, Lines().Count);
        var aEvents = Journal(aDir);
        AssertSeq1ToN(aEvents, aLast + 3); // ProcessRestart, flag 2, mark A2
        var restart = aEvents[(int)aLast].PayloadAs<TelemetryGapPayload>();
        Assert.Equal((GapReason.ProcessRestart, 1010.0, 1500.0), (restart.Reason, restart.FromSessionTime, restart.ToSessionTime));
        Assert.Equal(new[] { MarkA, MarkA2 }, MarksOf(aEvents));
        Assert.Equal(new[] { MarkB }, MarksOf(Journal(bDir)));
        Assert.Equal(bBefore, SegmentHashes(bDir));
        Assert.Equal((TimelineStatus.Recovered, LineCloseReason.NewRace), (Manifest(bDir).Status, Manifest(bDir).CloseReason));
        Assert.Equal(TimelineStatus.Active, Manifest(aDir).Status);
        Assert.Equal(1, second.Engine.Diagnostics.Journal.CatalogLookups);
    }

    // ================================================================ HIST-06-f4 (DL-056): QA-11 findings F1 and F3

    [Fact]
    public void F1_after_a_restart_the_ProcessRestart_gap_starts_at_the_last_SessionTime_in_the_journal_and_every_lap_is_restored()
    {
        // Extractor events name the car by its slot (EntryId −1, 05 §3.1). Laps 1 and 2 of slot 3 and slot 5: the last
        // event of the journal is the lap 2 of slot 5 at 1203.25 s (QA-11 F1: SC-24 — 6997.317 s, not 6988.117 s).
        var first = Start();
        var src = Drafts.Src(1);
        first.Write(RaceStart(1, 1000, 900_000_011));
        first.Write(Drafts.Lap(src, 1100, 3, 1), Drafts.Lap(src, 1101.5, 5, 1), Drafts.Lap(src, 1200, 3, 2), Drafts.Lap(src, 1203.25, 5, 2));
        first.Process();
        var id = first.Engine.Current.Timeline.TimelineId;
        first.Engine.Dispose();
        var dir = LineOf(id);
        AssertSeq1ToN(Journal(dir), 7); // session, 2 teams, 4 laps

        var second = Start();
        second.Process();
        var restored = second.Engine.Current;
        Assert.Equal(id, restored.Timeline.TimelineId);
        Assert.Equal(7, restored.LastSeq);
        Assert.Equal(1203.25, restored.LastSessionTime);
        Assert.Equal(new[] { 1, 2 }, restored.Entries[0].Laps.Select(l => l.LapNumber).ToArray()); // team 1001, slot 3
        Assert.Equal(new[] { 1, 2 }, restored.Entries[1].Laps.Select(l => l.LapNumber).ToArray()); // team 1002, slot 5

        second.Write(RaceStart(1, 26310, 900_000_011));
        second.Write(Drafts.Flag(src, 26400, 1));
        second.Process();
        Assert.Equal(id, second.Engine.Current.Timeline.TimelineId);
        second.Engine.Dispose();

        var events = Journal(dir);
        AssertSeq1ToN(events, 9); // 7 before, ProcessRestart, flag 1 (session and teams are duplicates)
        var restart = events[7].PayloadAs<TelemetryGapPayload>();
        Assert.Equal((RaceEventKind.TelemetryGapDetected, GapReason.ProcessRestart, 1203.25, 26310.0),
            (events[7].Kind, restart.Reason, restart.FromSessionTime, restart.ToSessionTime)); // 06 §8.2 p.5
    }

    [Fact]
    public void F1_the_fold_ends_at_the_last_SessionTime_of_the_journal_also_when_the_reducers_skip_that_event()
    {
        // 06 §8.2 p.5: the continuation starts at the last time in the journal. The last journal event here is the same
        // team in the same slot again (1150 s) — a duplicate for the reducers (05 §7.3), so it moves no projection.
        var src = Drafts.Src(1);
        var timeline = new Guid("7c0a0000-0000-4000-8000-0000000000f1");
        var key = RaceKey.LiveOnline(900_000_012, 2);
        var events = new[]
        {
            RaceEvent.FromDraft(Drafts.Session(src, 1000, 900_000_012), 1),
            RaceEvent.FromDraft(Drafts.Entry(src, 1000, 1001, 3), 2),
            RaceEvent.FromDraft(Drafts.Flag(src, 1100, 1), 3),
            RaceEvent.FromDraft(Drafts.Entry(src, 1150, 1001, 3), 4),
        };

        var state = HistoryJournal.Fold(timeline, key, events, 4, journalLastSessionTime: 1150);
        Assert.Equal((4L, 1150.0), (state.LastSeq, state.LastSessionTime));
        Assert.Equal(1, state.Counters.DuplicatesSkipped);
        var plain = HistoryJournal.Fold(timeline, key, events, 4);
        Assert.Equal(1100.0, plain.LastSessionTime); // the reducers alone stop at the last applied event
        Assert.Equal(1100.0, HistoryJournal.Fold(timeline, key, events, 4, journalLastSessionTime: 900).LastSessionTime); // never back
    }

    [Fact]
    public void F3_A_gen1_then_B_gen2_then_A_gen3_continues_A_first_with_one_SourceChanged_gap_that_has_an_end()
    {
        // DL-043 (в), 06 §14.5: each source generation ends with TelemetryGapDetected{SourceChanged} from its last
        // transferred frame, end unknown (05 §7.5, TelemetryService). Race A (gen 1) ends at 1015 s; B is gen 2; A comes
        // back in gen 3 at 1300 s. A's journal: no gap with an unknown end; first after the return — SourceChanged
        // 1015 → 1300 s of generation 3.
        var rig = Start();
        rig.Write(RaceStart(1, 1000, 900_000_021));
        rig.Write(Drafts.Flag(Drafts.Src(1), 1010, 1));
        rig.Write(Drafts.Gap(Drafts.Src(1), GapReason.SourceChanged, 1015, double.NaN));
        rig.Process();
        var a = rig.Engine.Current.Timeline.TimelineId;

        rig.Channel.BeginGeneration(2);
        rig.Write(RaceStart(2, 200, 900_000_022));
        rig.Write(Drafts.Flag(Drafts.Src(2), 210, 2));
        rig.Process();
        Assert.True(rig.Engine.TryEnqueue(Mark(MarkB)));
        rig.Process();
        var b = rig.Engine.Current.Timeline.TimelineId;
        Assert.NotEqual(a, b);
        rig.Write(Drafts.Gap(Drafts.Src(2), GapReason.SourceChanged, 215, double.NaN));
        rig.Process();
        var aDir = LineOf(a);
        var aBefore = Journal(aDir);
        AssertSeq1ToN(aBefore, 5); // session, 2 teams, flag 1, RaceSessionEnded{SourceChanged}
        Assert.Equal((RaceEventKind.RaceSessionEnded, 1015.0), (aBefore[4].Kind, aBefore[4].Header.SessionTime)); // the last frame of gen 1

        rig.Channel.BeginGeneration(3);
        rig.Write(RaceStart(3, 1300, 900_000_021));
        rig.Write(Drafts.Flag(Drafts.Src(3), 1310, 3));
        rig.Process();
        Assert.Equal(a, rig.Engine.Current.Timeline.TimelineId);
        Assert.Equal(3, rig.Engine.Current.Timeline.SourceGeneration);
        rig.Engine.Dispose();

        Assert.Equal(2, Lines().Count);
        var events = Journal(aDir);
        AssertSeq1ToN(events, 7); // 5 before, SourceChanged, flag 3
        var gap = events[5].PayloadAs<TelemetryGapPayload>();
        Assert.Equal((RaceEventKind.TelemetryGapDetected, GapReason.SourceChanged, 1015.0, 1300.0, 3L),
            (events[5].Kind, gap.Reason, gap.FromSessionTime, gap.ToSessionTime, gap.SourceGeneration));
        Assert.Single(events, e => e.Kind == RaceEventKind.TelemetryGapDetected);
        Assert.Equal(new uint[] { 1, 3 }, FlagsOf(events));
        Assert.Equal(TimelineStatus.Active, Manifest(aDir).Status);
        var bDir = LineOf(b);
        Assert.Equal(new[] { MarkB }, MarksOf(Journal(bDir)));
        Assert.DoesNotContain(Journal(bDir), e => e.Kind == RaceEventKind.TelemetryGapDetected); // B was not continued
        Assert.Equal((TimelineStatus.Closed, LineCloseReason.NewRace), (Manifest(bDir).Status, Manifest(bDir).CloseReason));
    }

    // ================================================================ no wrong merge (06 §14.5, DL-028)

    [Theory]
    [InlineData(900_000_003, 2, 42, SessionKind.Race, 1500)]    // another SubSessionId, same track, time going on
    [InlineData(900_000_001, 3, 42, SessionKind.Race, 1500)]    // same SubSessionId, another SessionNum
    [InlineData(900_000_001, 2, 42, SessionKind.Qualify, 1500)] // same SubSessionId, another session type
    [InlineData(900_000_001, 2, 43, SessionKind.Race, 1500)]    // same SubSessionId, another track
    [InlineData(900_000_001, 2, 42, SessionKind.Race, 500)]     // admin restart: the session time went back
    public void After_a_restart_a_start_without_a_reliable_match_opens_a_new_line_and_the_saved_one_is_not_changed(
        long sub, int sessionNum, int track, SessionKind kind, double t)
    {
        var first = Start();
        first.Write(RaceStart(1, 1000, 900_000_001));
        first.Write(Drafts.Flag(Drafts.Src(1), 1010, 1));
        first.Process();
        var savedId = first.Engine.Current.Timeline.TimelineId;
        first.Engine.Dispose();
        var savedDir = LineOf(savedId);
        var before = SegmentHashes(savedDir);

        var second = Start();
        second.Write(RaceStart(1, t, sub, sessionNum, track, kind));
        second.Write(Drafts.Flag(Drafts.Src(1), t + 10, 2, sessionNum));
        second.Process();
        var newId = second.Engine.Current.Timeline.TimelineId;
        second.Engine.Dispose();

        Assert.NotEqual(savedId, newId);
        Assert.Equal(2, Lines().Count);
        Assert.Equal(before, SegmentHashes(savedDir));
        Assert.Equal(new uint[] { 1 }, FlagsOf(Journal(savedDir)));
        var fresh = Journal(LineOf(newId));
        Assert.Equal(new uint[] { 2 }, FlagsOf(fresh));
        Assert.DoesNotContain(fresh, e => e.Kind == RaceEventKind.TelemetryGapDetected);
        AssertSeq1ToN(fresh, fresh.Count);
    }

    [Fact]
    public void A_saved_closed_race_is_not_continued_when_its_session_time_went_back()
    {
        var first = Start();
        first.Write(RaceStart(1, 1000, 900_000_001));
        first.Write(Drafts.Flag(Drafts.Src(1), 1010, 1));
        first.Process();
        var a = first.Engine.Current.Timeline.TimelineId;
        first.Write(RaceStart(1, 200, 900_000_002));
        first.Process();
        first.Engine.Dispose();
        var aDir = LineOf(a);
        var before = SegmentHashes(aDir);
        var manifestBefore = Manifest(aDir);

        var second = Start();
        second.Write(RaceStart(1, 50, 900_000_001)); // the same SubSessionId restarted by an admin
        second.Write(Drafts.Flag(Drafts.Src(1), 60, 2));
        second.Process();
        Assert.NotEqual(a, second.Engine.Current.Timeline.TimelineId);
        second.Engine.Dispose();

        Assert.Equal(3, Lines().Count);
        Assert.Equal(before, SegmentHashes(aDir));
        Assert.Equal(manifestBefore, Manifest(aDir));
        Assert.Equal(1, second.Engine.Diagnostics.Journal.CatalogLookups);
        Assert.Equal(1, second.Engine.Diagnostics.Journal.LinesRestored); // B at start only; A was looked at, not taken
        Assert.Equal(new uint[] { 2 }, FlagsOf(Journal(LineOf(second.Engine.Current.Timeline.TimelineId))));
    }

    [Fact]
    public void Two_offline_drives_on_one_track_in_one_process_are_two_lines()
    {
        var rig = Start();
        rig.Write(Drafts.Session(Drafts.Src(1), 100, 0, sessionNum: 0, trackId: 42), Drafts.Flag(Drafts.Src(1), 200, 1, sessionNum: 0));
        rig.Write(Drafts.Session(Drafts.Src(1), 300, 0, sessionNum: 0, trackId: 42), Drafts.Flag(Drafts.Src(1), 310, 2, sessionNum: 0));
        rig.Process();
        rig.Engine.Dispose();

        var lines = Lines();
        Assert.Equal(2, lines.Count);
        var flags = lines.Select(d => FlagsOf(Journal(d))).OrderBy(f => f[0]).ToArray();
        Assert.Equal(new uint[] { 1 }, flags[0]);
        Assert.Equal(new uint[] { 2 }, flags[1]);
    }

    [Fact]
    public void A_restore_after_the_race_is_already_followed_is_refused_and_the_saved_line_is_not_merged()
    {
        var first = Start();
        first.Write(RaceStart(1, 1000, 900_000_001));
        first.Process();
        var savedId = first.Engine.Current.Timeline.TimelineId;
        first.Engine.Dispose();
        var savedDir = LineOf(savedId);
        var before = SegmentHashes(savedDir);

        // Recording off at start: the race is followed before recording (and the startup recovery) is switched on.
        var second = Start(HistoryRecordingMode.Off);
        second.Write(RaceStart(1, 1100, 900_000_001));
        second.Process();
        Assert.True(second.Engine.TryEnqueue(new SetHistoryRecording(HistoryRecordingMode.LiveRaces)));
        second.Process();
        Assert.Equal(1, second.Engine.Diagnostics.Router.RestoresRefused);
        Assert.NotEqual(savedId, second.Engine.Current.Timeline.TimelineId);
        second.Engine.Dispose();

        Assert.Equal(2, Lines().Count);
        Assert.Equal(before, SegmentHashes(savedDir));
    }

    // ================================================================ completeness (DL-029, DL-030)

    [Fact]
    public void Closed_only_after_a_final_flush_without_failed_ranges()
    {
        var rig = Start();
        rig.Write(RaceStart(1, 1000, 900_000_001));
        rig.Process();
        var a = rig.Engine.Current.Timeline.TimelineId;
        rig.Write(RaceStart(1, 200, 900_000_002));
        rig.Process();
        var aLine = Manifest(LineOf(a));
        Assert.Equal((TimelineStatus.Closed, LineCloseReason.NewRace, IncompleteReason.None), (aLine.Status, aLine.CloseReason, aLine.Manifest.IncompleteReason));
        Assert.Equal(4, Journal(LineOf(a)).Count); // session, 2 teams, RaceSessionEnded — flushed before the close
    }

    [Theory]
    [InlineData(false, MemoryOnlyReason.IoError)]
    [InlineData(true, MemoryOnlyReason.DiskFull)]
    public void A_write_error_or_a_full_disk_makes_the_line_MemoryOnly_the_marks_Failed_and_the_manifest_Incomplete(bool diskFull, MemoryOnlyReason expected)
    {
        var time = new FakeTime();
        var rig = Start(time: time);
        rig.Write(RaceStart(1, 1000, 900_000_001));
        rig.Process();
        rig.Files.FailWrites = diskFull ? StorageKit.DiskFull() : new IOException("synthetic write failure");
        Assert.True(rig.Engine.TryEnqueue(Mark(MarkA)));
        rig.Process();

        var st = rig.Engine.Current;
        Assert.Equal((RecordingState.MemoryOnly, expected), (st.Runtime.Recording, st.Runtime.MemoryOnlyReason));
        Assert.Equal(DurabilityState.Failed, st.Runtime.DurabilityOf(MarkA));
        Assert.True(st.Observations.ContainsKey(MarkA)); // history goes on in memory
        var m = Manifest(Assert.Single(Lines()));
        Assert.Equal((TimelineStatus.Incomplete, IncompleteReason.JournalWriteFailed), (m.Status, m.Manifest.IncompleteReason));
        Assert.Equal(1, rig.Engine.Diagnostics.Journal.WriteFailures);

        // A mark made while the disk refuses is Failed at once (06 §14.2).
        Assert.True(rig.Engine.TryEnqueue(Mark(MarkA2)));
        rig.Process();
        Assert.Equal(DurabilityState.Failed, rig.Engine.Current.Runtime.DurabilityOf(MarkA2));
    }

    [Fact]
    public void After_a_disk_error_a_new_segment_is_tried_at_most_once_per_30_s_and_then_everything_is_written()
    {
        var time = new FakeTime();
        var rig = Start(time: time);
        rig.Write(RaceStart(1, 1000, 900_000_001));
        rig.Process();
        rig.Files.FailWrites = new IOException("synthetic write failure");
        time.Advance(TimeSpan.FromSeconds(1));
        rig.Process();
        Assert.Equal(RecordingState.MemoryOnly, rig.Engine.Current.Runtime.Recording);
        Assert.True(rig.Engine.TryEnqueue(Mark(MarkA)));
        rig.Process();
        Assert.Equal(DurabilityState.Failed, rig.Engine.Current.Runtime.DurabilityOf(MarkA));

        rig.Files.FailWrites = null; // the disk is back
        time.Advance(TimeSpan.FromSeconds(29));
        rig.Write(Drafts.Flag(Drafts.Src(1), 1010, 1));
        rig.Process();
        Assert.Equal(0, rig.Engine.Diagnostics.Journal.Retries);
        Assert.Equal(RecordingState.MemoryOnly, rig.Engine.Current.Runtime.Recording);
        Assert.Single(rig.Files.Opened);

        time.Advance(TimeSpan.FromSeconds(1)); // 30 s after the failure (06 §14.3)
        rig.Process();
        Assert.Equal(1, rig.Engine.Diagnostics.Journal.Retries);
        Assert.Equal(2, rig.Files.Opened.Count); // a new segment
        Assert.Equal(RecordingState.Recording, rig.Engine.Current.Runtime.Recording);
        Assert.Equal(DurabilityState.Durable, rig.Engine.Current.Runtime.DurabilityOf(MarkA));
        rig.Engine.Dispose();

        var dir = Assert.Single(Lines());
        var events = Journal(dir);
        AssertSeq1ToN(events, 5); // session, 2 teams, mark, flag
        Assert.Equal(new[] { MarkA }, MarksOf(events));
        Assert.Equal(TimelineStatus.Incomplete, Manifest(dir).Status); // a failed range happened: never Closed/clean (DL-029)
    }

    [Fact]
    public void A_failed_final_flush_at_exit_makes_the_manifest_Incomplete()
    {
        var rig = Start();
        rig.Write(RaceStart(1, 1000, 900_000_001));
        rig.Process();
        Assert.Equal(TimelineStatus.Active, Manifest(Assert.Single(Lines())).Status);
        rig.Files.FailFlush = new IOException("synthetic flush failure");
        rig.Engine.Dispose();

        var m = Manifest(Assert.Single(Lines()));
        Assert.Equal((TimelineStatus.Incomplete, IncompleteReason.JournalWriteFailed), (m.Status, m.Manifest.IncompleteReason));
    }

    [Fact]
    public void An_exit_over_the_budget_marks_the_manifest_Incomplete_from_the_history_thread()
    {
        var files = new DiskFiles();
        var rig = Start(thread: true, budget: TimeSpan.FromMilliseconds(200), files: files);
        rig.Write(RaceStart(1, 1000, 900_000_001));
        Until(() => rig.Engine.Current.Timeline.TimelineId != Guid.Empty && Lines().Count == 1, "the line on disk");
        var dir = Lines()[0];
        files.Gate = new ManualResetEventSlim(false);
        Assert.True(rig.Engine.TryEnqueue(Mark(MarkA))); // its immediate flush hangs
        Until(() => files.Blocked, "the history thread in Flush(true)");

        rig.Engine.Dispose();
        Assert.Equal((TimelineStatus.Incomplete, IncompleteReason.FlushBudgetExceeded),
            (rig.Engine.Current.Timeline.Status, rig.Engine.Current.Timeline.IncompleteReason));
        Assert.Equal(TimelineStatus.Active, Manifest(dir).Status); // no IO on the disposing thread

        files.Gate.Set();
        Until(() => !rig.Engine.IsRunning, "the history thread to end");
        var m = Manifest(dir);
        Assert.Equal((TimelineStatus.Incomplete, IncompleteReason.FlushBudgetExceeded), (m.Status, m.Manifest.IncompleteReason));
        Assert.All(files.Threads, name => Assert.Equal("ApexHUD-History", name));
    }

    [Fact]
    public void A_crash_leaves_the_manifest_Active_and_the_next_start_recovers_the_line()
    {
        var first = Start();
        first.Write(RaceStart(1, 1000, 900_000_001));
        first.Write(Drafts.Flag(Drafts.Src(1), 1010, 1));
        first.Process();
        Assert.True(first.Engine.TryEnqueue(Mark(MarkA)));
        first.Process();
        var id = first.Engine.Current.Timeline.TimelineId;
        first.Files.KillAll(); // the process dies: no final pass, no manifest change
        var dir = LineOf(id);
        Assert.Equal(TimelineStatus.Active, Manifest(dir).Status);

        var second = Start();
        second.Process();
        var st = second.Engine.Current;
        Assert.Equal((id, TimelineStatus.Recovered), (st.Timeline.TimelineId, st.Timeline.Status));
        Assert.True(st.Runtime.Recovered);
        Assert.Equal(5, st.LastSeq);
        Assert.Equal(DurabilityState.Durable, st.Runtime.DurabilityOf(MarkA));
        Assert.Equal(TimelineStatus.Recovered, Manifest(dir).Status); // not correctly closed (06 §8.2 p.4, DL-030)
    }

    [Fact]
    public void If_Incomplete_cannot_be_written_the_manifest_stays_Active_and_the_next_start_decides_from_the_segments()
    {
        var io = new FailingIo();
        var time = new FakeTime();
        var first = Start(time: time, io: io);
        first.Write(RaceStart(1, 1000, 900_000_001));
        first.Process();
        var id = first.Engine.Current.Timeline.TimelineId;
        Assert.True(first.Engine.TryEnqueue(Mark(MarkA)));
        first.Process(); // durable batch: session, teams, mark
        io.WriteAtomicFails = StorageKit.Denied();
        first.Files.TearNextWrite = true;
        first.Write(Drafts.Flag(Drafts.Src(1), 1010, 1));
        first.Process();
        time.Advance(TimeSpan.FromSeconds(1));
        first.Process(); // half a batch reaches the disk, then the write fails; the manifest write is refused
        Assert.Equal(RecordingState.MemoryOnly, first.Engine.Current.Runtime.Recording);
        first.Engine.Dispose();
        var dir = LineOf(id);
        Assert.Equal(TimelineStatus.Active, Manifest(dir).Status);
        Assert.True(first.Engine.Diagnostics.Journal.ManifestWriteFailures >= 1);

        var second = Start(time: time);
        second.Process();
        var m = Manifest(dir);
        Assert.Equal((TimelineStatus.Incomplete, IncompleteReason.JournalWriteFailed), (m.Status, m.Manifest.IncompleteReason));
        Assert.Equal(id, second.Engine.Current.Timeline.TimelineId);
        Assert.Equal(4, second.Engine.Current.LastSeq); // the whole batches only
        Assert.Equal(DurabilityState.Durable, second.Engine.Current.Runtime.DurabilityOf(MarkA));
    }

    // ================================================================ T-STOR-15 at engine level, threads

    [Fact]
    public void Recovery_at_start_is_idempotent_same_state_and_same_files()
    {
        var first = Start();
        first.Write(RaceStart(1, 1000, 900_000_001));
        first.Write(Drafts.Flag(Drafts.Src(1), 1010, 1));
        first.Process();
        Assert.True(first.Engine.TryEnqueue(Mark(MarkA)));
        first.Process();
        first.Engine.Dispose();
        var dir = Assert.Single(Lines());

        var second = Start();
        second.Process();
        string hash2 = CanonicalHash.Compute(second.Engine.Current);
        second.Engine.Dispose();
        var files2 = StorageKit.Snapshot(dir);

        var third = Start();
        third.Process();
        string hash3 = CanonicalHash.Compute(third.Engine.Current);
        third.Engine.Dispose();

        Assert.Equal(hash2, hash3);
        Assert.Equal(files2, StorageKit.Snapshot(dir));
        Assert.Equal(TimelineStatus.Recovered, Manifest(dir).Status);
    }

    [Fact]
    public void Journal_IO_runs_only_on_the_history_thread_and_the_writer_of_the_channel_never_waits_for_it()
    {
        var files = new DiskFiles();
        var io = new ThreadIo();
        var rig = Start(thread: true, files: files, io: io, budget: Patience);
        rig.Write(RaceStart(1, 1000, 900_000_001));
        Until(() => rig.Engine.Current.Timeline.TimelineId != Guid.Empty && Lines().Count == 1, "the line on disk");
        files.Gate = new ManualResetEventSlim(false);
        Assert.True(rig.Engine.TryEnqueue(Mark(MarkA)));
        Until(() => files.Blocked, "the history thread in Flush(true)");

        // While the history thread hangs in Flush(true), the channel still takes drafts at once (05 §7.1).
        int written = 0;
        var telemetry = new Thread(() =>
        {
            for (uint i = 1; i <= 100; i++)
                if (rig.Channel.TryWrite(Drafts.Flag(Drafts.Src(1), 1000 + i, i))) written++;
        }) { Name = JournalWriter.TelemetryThreadName, IsBackground = true };
        telemetry.Start();
        Assert.True(telemetry.Join(Patience));
        Assert.Equal(100, written);

        files.Gate.Set();
        rig.Engine.Dispose();
        Assert.False(rig.Engine.IsRunning);
        Assert.NotEmpty(files.Threads);
        Assert.NotEmpty(io.Threads);
        Assert.All(files.Threads, name => Assert.Equal("ApexHUD-History", name));
        Assert.All(io.Threads, name => Assert.Equal("ApexHUD-History", name));
        AssertSeq1ToN(Journal(Assert.Single(Lines())), 104); // session, 2 teams, mark, 100 flags
    }
}

/// <summary>Records the durability of each mark in the state the router applied it to (before the journal saw it).</summary>
internal sealed class DurabilitySink : IAppliedEventSink
{
    public List<DurabilityState> AtApply { get; } = new();

    public void OnApplied(RaceHistoryState state, in RaceEvent e)
    {
        if (e.Kind == RaceEventKind.ManualObservationAdded)
            AtApply.Add(state.Runtime.DurabilityOf(e.PayloadAs<ObservationAddedPayload>().ObservationId));
    }

    public void OnTimelineChanged(RaceHistoryState state, TimelineChange change) { }
}

/// <summary>
/// Segment files on the real disk of the test folder, with failures on demand (write error, full disk, torn write, failed
/// flush, a hanging flush) and the names of the threads that touched them.
/// </summary>
internal sealed class DiskFiles
{
    private readonly object _gate = new();
    private readonly List<DiskFile> _opened = new();
    private int _flushes;
    private volatile bool _blocked;

    public Exception? FailWrites { get; set; }
    public bool TearNextWrite { get; set; }
    public Exception? FailFlush { get; set; }
    public ManualResetEventSlim? Gate { get; set; }
    public bool Blocked => _blocked;
    public int Flushes => Volatile.Read(ref _flushes);
    public ConcurrentQueue<string?> Threads { get; } = new();

    public List<DiskFile> Opened
    {
        get { lock (_gate) return _opened.ToList(); }
    }

    public IJournalFile Open(string path)
    {
        Threads.Enqueue(Thread.CurrentThread.Name);
        var f = new DiskFile(path, this);
        lock (_gate) _opened.Add(f);
        return f;
    }

    public void KillAll()
    {
        Gate?.Set();
        foreach (var f in Opened) f.Dispose();
    }

    internal void OnWrite(FileStream s, ReadOnlySpan<byte> bytes)
    {
        Threads.Enqueue(Thread.CurrentThread.Name);
        if (TearNextWrite)
        {
            TearNextWrite = false;
            s.Write(bytes[..(bytes.Length / 2)]);
            s.Flush(flushToDisk: true);
            throw new IOException("synthetic torn write");
        }
        if (FailWrites is { } ex) throw ex;
        s.Write(bytes);
    }

    internal void OnFlush(FileStream s)
    {
        Threads.Enqueue(Thread.CurrentThread.Name);
        if (Gate is { } gate)
        {
            _blocked = true;
            gate.Wait();
        }
        if (FailFlush is { } ex) throw ex;
        s.Flush(flushToDisk: true);
        Interlocked.Increment(ref _flushes);
    }
}

internal sealed class DiskFile : IJournalFile
{
    private readonly FileStream _stream;
    private readonly DiskFiles _owner;

    public DiskFile(string path, DiskFiles owner)
    {
        _owner = owner;
        _stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read | FileShare.Delete, bufferSize: 0, FileOptions.None);
    }

    public bool Closed { get; private set; }
    public long Length => _stream.Length;
    public void Write(ReadOnlySpan<byte> bytes) => _owner.OnWrite(_stream, bytes);
    public void FlushToDisk() => _owner.OnFlush(_stream);

    public void Dispose()
    {
        Closed = true;
        _stream.Dispose();
    }
}

/// <summary>The real storage IO, recording which thread called it.</summary>
internal sealed class ThreadIo : IStorageIo
{
    public ConcurrentQueue<string?> Threads { get; } = new();

    public void CreateDirectory(string path)
    {
        Threads.Enqueue(Thread.CurrentThread.Name);
        FileStorageIo.Instance.CreateDirectory(path);
    }

    public void WriteAtomic(string path, ReadOnlySpan<byte> bytes)
    {
        Threads.Enqueue(Thread.CurrentThread.Name);
        FileStorageIo.Instance.WriteAtomic(path, bytes);
    }

    public void CopyRange(string source, long offset, long count, string destination)
    {
        Threads.Enqueue(Thread.CurrentThread.Name);
        FileStorageIo.Instance.CopyRange(source, offset, count, destination);
    }

    public void Truncate(string path, long length)
    {
        Threads.Enqueue(Thread.CurrentThread.Name);
        FileStorageIo.Instance.Truncate(path, length);
    }

    public void Move(string from, string to)
    {
        Threads.Enqueue(Thread.CurrentThread.Name);
        FileStorageIo.Instance.Move(from, to);
    }
}
