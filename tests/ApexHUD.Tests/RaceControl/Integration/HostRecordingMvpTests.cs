using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Interop;
using ApexHUD.Core.Diagnostics;
using ApexHUD.Core.RaceControl;
using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.RaceControl.Extraction;
using ApexHUD.Core.RaceControl.History;
using ApexHUD.Core.RaceControl.Storage;
using ApexHUD.Core.Settings;
using ApexHUD.Core.Telemetry;
using ApexHUD.Core.Telemetry.Sdk;
using ApexHUD.Core.Telemetry.Simulation;
using ApexHUD.Core.Telemetry.TrackMap;
using ApexHUD.Core.Theme;
using ApexHUD.Tests.Compliance;
using ApexHUD.Tests.RaceControl.History;
using ApexHUD.Tests.RaceControl.Storage;
using ApexHUD.Tests.RaceControl.UI;
using ApexHUD.Windows.RaceControl;
using Xunit;
using StatusView = ApexHUD.Windows.RaceControl.Views.Recording.RecordingStatusView;
using Xunit.Abstractions;

namespace ApexHUD.Tests.RaceControl.Integration;

/// <summary>
/// The test assembly never lets the host read or write the user's %AppData%: before any test runs, the host's default
/// journal folder (<see cref="RaceControlHost.DefaultJournalRoot"/>, in the app <see cref="RaceDirectory.DefaultLiveRoot"/>)
/// points at a temporary folder of this process. This matters for host tests that switch recording on without their own
/// journal options (INT-01 <c>With_LiveRaces_collection_does_not_stop_at_the_end_of_the_race</c>). It lives here and not in
/// <c>Support/TestEnvironment.cs</c> because INT-08 owns only this test file.
/// </summary>
internal static class HostJournalRootForTests
{
    public static readonly string Root = Path.Combine(Path.GetTempPath(), "ApexHUD.Tests", $"racecontrol-live-{Environment.ProcessId}");

#pragma warning disable CA2255 // a module initializer is exactly what is needed here: before any test creates a host
    [ModuleInitializer]
#pragma warning restore CA2255
    internal static void Init() => RaceControlHost.DefaultJournalRoot = Root;
}

/// <summary>
/// INT-08: the host's explicit recording and recovery (MVP) — <see cref="RaceControlHost"/> with the journal of the live
/// history (04 §10, 05 §10, §13, 06 §8.2, §14; DL-022, DL-027, DL-043; AC-M-13, AC-M-20, AC-M-23).
/// Oracles (12 §3): (а) literals of the documents — Off by default (04 §10), Dispose ≤ 5 s (05 §10),
/// <c>MaxUnwrittenEvents</c> = 2^18 (06 §8.2), B-12 = 100 MB (11 §2); (в) invariants — Seq of a timeline 1…n without holes
/// or repeats as read back by <see cref="JournalReader"/> (an independent reader, not the host), files of a saved timeline
/// byte for byte unchanged (SHA-256), every journal IO on the thread "ApexHUD-History"; (д) script literals: session
/// times, ids and counts are this script's, never read back from the code under test.
/// Race events come from the test through the host's channel (the telemetry is created but not started, so it writes
/// nothing into the channel and the history sees only the script), except the two tests of the overlays and of the
/// telemetry start, which run the real telemetry thread. Every file lives in a temporary folder of the test (never
/// %AppData%); all identities are synthetic. Only the INT-08-f1 test creates the real window: on an STA thread, an HWND
/// that is never shown, laid out in a hidden presentation source (DL-024).
/// </summary>
[Collection("RaceControlHost")]
public sealed class HostRecordingMvpTests : IDisposable
{
    private static readonly TimeSpan Patience = TimeSpan.FromMinutes(2);
    private const long RaceA = 900_000_011, RaceB = 900_000_012;
    private static readonly Guid MarkA = new("7c0a0000-0000-4000-8000-0000000008a1");
    private static readonly Guid MarkA2 = new("7c0a0000-0000-4000-8000-0000000008a2");
    private static readonly DateTime Created = new(2026, 12, 5, 12, 0, 0, DateTimeKind.Utc);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "ApexHUD.Tests", "int08-" + Guid.NewGuid().ToString("N"));
    private readonly string _work = Path.Combine(Path.GetTempPath(), "ApexHUD.Tests", "int08-work-" + Guid.NewGuid().ToString("N"));
    private readonly ITestOutputHelper _out;

    public HostRecordingMvpTests(ITestOutputHelper output)
    {
        _out = output;
        Log.FilePath = null; // warnings of the journal never go into the user's log
        Directory.CreateDirectory(_work);
    }

    public void Dispose()
    {
        foreach (var dir in new[] { _root, _work })
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
            catch (IOException) { /* left for the OS */ }
            catch (UnauthorizedAccessException) { }
        }
    }

    // ================================================================ rig

    /// <summary>
    /// A host over a telemetry that is created but (unless <see cref="Started"/> is used with the real one) not started: the
    /// script writes the race events into the channel. Ticks are explicit (<see cref="RaceControlHostOptions.ManualTicks"/>).
    /// </summary>
    private sealed class Rig : IDisposable
    {
        private int _started;
        private bool _disposed;

        public Rig(string work, HistoryJournalOptions journal, bool started = true, RaceControlHostOptions? options = null)
        {
            Channel = new RaceEventChannel();
            Telemetry = new TelemetryService(new TelemetryConfig { Source = SourceChoice.Scenario, ScenarioId = "SC-21" },
                new TelemetryServiceOptions { RaceEvents = Channel, DisableTrackMap = true, RefuelRates = new RefuelRateStore(work) });
            _started = started ? 1 : 0;
            Host = new RaceControlHost(Telemetry, Channel, (options ?? new RaceControlHostOptions()) with
            {
                ManualTicks = true,
                Journal = journal,
                TelemetryStarted = () => Volatile.Read(ref _started) != 0,
                OnFault = (what, ex) => { lock (Faults) Faults.Add(what + ": " + ex.Message); },
            });
            Channel.BeginGeneration(1);
        }

        public RaceEventChannel Channel { get; }
        public TelemetryService Telemetry { get; }
        public RaceControlHost Host { get; }
        public readonly List<string> Faults = new();

        /// <summary>«The telemetry has started» as the host sees it (06 §8.2).</summary>
        public bool Started
        {
            get => Volatile.Read(ref _started) != 0;
            set => Volatile.Write(ref _started, value ? 1 : 0);
        }

        public RaceHistoryState Current => Host.History!.Current;

        public void Write(params RaceEventDraft[] drafts)
        {
            foreach (var d in drafts) Assert.True(Channel.TryWrite(d));
        }

        public void WaitFor(Func<bool> condition, string what, bool tick = false)
        {
            var sw = Stopwatch.StartNew();
            while (true)
            {
                if (tick) Host.Tick();
                if (condition()) return;
                Assert.True(sw.Elapsed < Patience, "timed out waiting for: " + what);
                Thread.Sleep(5);
            }
        }

        public string[] FaultList()
        {
            lock (Faults) return [.. Faults];
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Telemetry.Dispose();
            Host.Dispose();
            try { Channel.Dispose(); } catch (ObjectDisposedException) { }
        }
    }

    private HistoryJournalOptions Journal(DiskFiles? files = null, ThreadIo? io = null, string? root = null) => new()
    {
        LiveRoot = root ?? _root,
        Io = io,
        Writer = files is null ? null : new JournalWriterOptions { OpenFile = files.Open },
    };

    private IReadOnlyList<string> Lines() => RaceDirectory.ListLines(_root);

    private string LineOf(Guid timelineId) => Lines().Single(d => RaceManifestFile.Read(d).Line!.TimelineId == timelineId);

    private static RaceLineManifest Manifest(string dir) => RaceManifestFile.Read(dir).Line!;

    private static IReadOnlyList<RaceEvent> JournalOf(string dir) => JournalReader.ReadLine(dir).Events;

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

    private static TelemetryGapPayload[] GapsOf(IEnumerable<RaceEvent> events, GapReason reason) =>
        events.Where(e => e.Kind == RaceEventKind.TelemetryGapDetected).Select(e => e.PayloadAs<TelemetryGapPayload>())
            .Where(g => g.Reason == reason).ToArray();

    private static SortedDictionary<string, string> SegmentHashes(string dir)
    {
        var map = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var (_, path) in JournalFormat.ListSegments(dir)) map[Path.GetFileName(path)] = Convert.ToHexString(SHA256.HashData(JournalKit.ReadShared(path)));
        return map;
    }

    private static AddObservation Mark(Guid id, int entry = 1) =>
        new(id, entry, 1, new ObservationMarks { Kinds = ObservationKindSet.TyresNotChanged }, null, Created);

    /// <summary>Race <paramref name="sub"/>/2 at <paramref name="t"/>: session start and teams 1001 (slot 3, entry 0), 1002 (slot 5, entry 1).</summary>
    private static RaceEventDraft[] RaceStart(double t, long sub) =>
        new[]
        {
            Drafts.Session(Drafts.Src(1), t, sub),
            Drafts.Entry(Drafts.Src(1), t, 1001, 3),
            Drafts.Entry(Drafts.Src(1), t, 1002, 5),
        };

    private static RaceEventDraft Flag(double t, uint id) => Drafts.Flag(Drafts.Src(1), t, id);

    /// <summary>
    /// First process: the window leads race A with recording on — session and two teams at 1000, flags 1 (1010) and
    /// 2 (1100), then «наша команда» = entry 1 by the user and mark A. Seq 1…7. Closed normally (manifest stays Active).
    /// </summary>
    private Guid FirstProcessWithRaceA(DiskFiles? files = null, ThreadIo? io = null, bool userInput = true)
    {
        using var first = new Rig(_work, Journal(files, io));
        first.Host.HistoryRecording = HistoryRecordingMode.LiveRaces;
        first.Host.WindowOpened();
        first.Write(RaceStart(1000, RaceA));
        first.Write(Flag(1010, 1), Flag(1100, 2));
        first.WaitFor(() => first.Current.LastSeq == 5, "race A applied");
        if (userInput)
        {
            Assert.True(first.Host.Commands.TryEnqueue(new SetOwnEntry(1)));
            Assert.True(first.Host.Commands.TryEnqueue(Mark(MarkA)));
            first.WaitFor(() => first.Current.Runtime.DurabilityOf(MarkA) == DurabilityState.Durable, "mark A on disk");
        }
        var id = first.Current.Timeline.TimelineId;
        first.Host.WindowClosed();
        first.Dispose();
        Assert.Empty(first.FaultList());
        return id;
    }

    // ================================================================ AC-M-20: Off by default, the user switches it on

    [Fact]
    public void Recording_is_Off_by_default_nothing_reaches_the_disk_and_the_users_switch_writes_the_race_from_Seq_1()
    {
        // 04 §10: HistoryRecording = Off by default; an unknown value never switches it on
        Assert.Equal(HistoryRecordingMode.Off, new RaceControlSettings().HistoryRecordingMode);
        var damaged = new RaceControlSettings { HistoryRecording = "Always" };
        damaged.Sanitize();
        Assert.Equal(HistoryRecordingMode.Off, damaged.HistoryRecordingMode);

        using var rig = new Rig(_work, Journal());
        Assert.Equal(HistoryRecordingMode.Off, rig.Host.HistoryRecording);
        rig.Host.Tick();
        Assert.False(rig.Host.IsCollecting); // nothing starts without the window or the user's consent

        rig.Host.WindowOpened();
        rig.Write(RaceStart(1000, RaceA));
        rig.Write(Flag(1010, 1));
        rig.WaitFor(() => rig.Current.LastSeq == 4, "race A applied");
        Assert.True(rig.Host.Commands.TryEnqueue(Mark(MarkA)));
        rig.WaitFor(() => rig.Current.Runtime.DurabilityOf(MarkA) == DurabilityState.MemoryOnly, "mark A in memory");
        Assert.Equal(RecordingState.Off, rig.Current.Runtime.Recording);
        Assert.False(Directory.Exists(_root)); // not even the folder

        // The user's action (UI-09 → RaceControl.HistoryRecording → App → host)
        var settings = new RaceControlSettings { HistoryRecordingMode = HistoryRecordingMode.LiveRaces };
        rig.Host.HistoryRecording = settings.HistoryRecordingMode;
        rig.WaitFor(() => rig.Current.Runtime.Recording == RecordingState.Recording, "recording on");
        rig.Write(Flag(1020, 2));
        Assert.True(rig.Host.Commands.TryEnqueue(Mark(MarkA2)));
        rig.WaitFor(() => rig.Current.Runtime.DurabilityOf(MarkA2) == DurabilityState.Durable, "mark A2 on disk");

        var events = JournalOf(Assert.Single(Lines()));
        AssertSeq1ToN(events, 7); // session, 2 teams, flag 1, mark A, flag 2, mark A2 — the race from Seq 1
        Assert.Equal(new uint[] { 1, 2 }, FlagsOf(events));
        Assert.Equal(new[] { MarkA, MarkA2 }, MarksOf(events));

        // The App copies the setting on every settings save: the same value again changes nothing
        rig.Host.HistoryRecording = HistoryRecordingMode.LiveRaces;
        rig.Host.Tick();
        Assert.Equal(1, rig.Host.SessionsStarted);
        Assert.Empty(rig.FaultList());
    }

    // ================================================================ AC-M-23: return after a long absence (06 §14.4, SC-25 subset)

    [Fact]
    public void After_a_restart_the_saved_race_is_restored_in_the_background_after_the_telemetry_started_and_continues_without_the_window()
    {
        var files1 = new DiskFiles();
        var io1 = new ThreadIo();
        var a = FirstProcessWithRaceA(files1, io1);
        var dir = Assert.Single(Lines());
        Assert.Equal(TimelineStatus.Active, Manifest(dir).Status); // exit is not a closing rule (06 §8.2)
        AssertSeq1ToN(JournalOf(dir), 7);

        // A new process. App: the host is created, recording copied from the settings, then the telemetry starts.
        var files2 = new DiskFiles();
        var io2 = new ThreadIo();
        using var second = new Rig(_work, Journal(files2, io2), started: false);
        second.Host.HistoryRecording = HistoryRecordingMode.LiveRaces;
        second.Host.Tick();
        Assert.False(second.Host.IsCollecting); // waits for the telemetry (06 §8.2)
        Assert.Empty(files2.Threads);
        Assert.Empty(io2.Threads);

        second.Started = true;
        second.Host.Tick();
        Assert.True(second.Host.IsCollecting);
        Assert.True(second.Host.IsFollowingRestoredRace);
        Assert.False(second.Host.IsEmitting); // no race events before the recovery found something to continue
        Assert.False(second.Telemetry.Config.EmitRaceEvents);

        second.WaitFor(() => second.Host.IsEmitting, "the restored race followed", tick: true);
        Assert.True(second.Telemetry.Config.EmitRaceEvents);
        var restored = second.Current;
        Assert.Equal((a, TimelineStatus.Recovered), (restored.Timeline.TimelineId, restored.Timeline.Status));
        Assert.Equal(7, restored.LastSeq);
        Assert.Equal((1, OwnEntrySource.User), (restored.OwnEntryId, restored.OwnEntrySource));
        Assert.Equal(DurabilityState.Durable, restored.Runtime.DurabilityOf(MarkA));

        // The same online race 7 h of session time later; the window is never opened
        second.Write(RaceStart(26300, RaceA));
        second.Write(Flag(26400, 3));
        second.WaitFor(() => second.Current.LastSeq == 9, "race A continued", tick: true);
        var now = second.Current;
        Assert.Equal((a, TimelineStatus.Active), (now.Timeline.TimelineId, now.Timeline.Status));
        Assert.True(now.Runtime.Recovered);
        Assert.Equal((1, OwnEntrySource.User), (now.OwnEntryId, now.OwnEntrySource));
        Assert.True(now.Observations.ContainsKey(MarkA));
        Assert.False(second.Host.IsWindowOpen);
        for (int i = 0; i < 3; i++) second.Host.Tick();
        Assert.True(second.Host.IsCollecting); // still following its race
        Assert.Equal(0, second.Host.SessionsStopped);
        second.Dispose();
        Assert.Empty(second.FaultList());

        Assert.Equal(new[] { dir }, Lines());
        var events = JournalOf(dir);
        AssertSeq1ToN(events, 9); // 7 before, then ProcessRestart, flag 3 (session and teams are duplicates)
        var restart = Assert.Single(GapsOf(events, GapReason.ProcessRestart));
        Assert.Equal((1100.0, 26300.0), (restart.FromSessionTime, restart.ToSessionTime));
        Assert.Equal(RaceEventKind.TelemetryGapDetected, events[7].Kind);
        Assert.Equal(new uint[] { 1, 2, 3 }, FlagsOf(events));
        Assert.Equal(new[] { MarkA }, MarksOf(events));
        var own = Assert.Single(events, e => e.Kind == RaceEventKind.OwnEntryAssigned);
        Assert.Equal((1, OwnEntrySource.User), (own.Header.EntryId, own.PayloadAs<OwnEntryAssignedPayload>().Source));
        Assert.Equal(2, JournalFormat.ListSegments(dir).Count); // continued in a new segment (06 §8.2 p.5)
        Assert.Equal(TimelineStatus.Active, Manifest(dir).Status);

        // No journal IO on the UI or timer threads: every write of both processes ran on the history thread (05 §2)
        foreach (var threads in new[] { files1.Threads, io1.Threads, files2.Threads, io2.Threads })
        {
            Assert.NotEmpty(threads);
            Assert.All(threads, name => Assert.Equal("ApexHUD-History", name));
        }
    }

    [Fact]
    public void After_a_restart_another_race_gets_a_new_line_the_restored_one_is_closed_unchanged_and_the_collection_without_the_window_ends()
    {
        var a = FirstProcessWithRaceA(userInput: false);
        var aDir = LineOf(a);
        var before = SegmentHashes(aDir);

        using var second = new Rig(_work, Journal());
        second.Host.HistoryRecording = HistoryRecordingMode.LiveRaces;
        second.WaitFor(() => second.Host.IsEmitting, "the restored race followed", tick: true);
        Assert.Equal(a, second.Current.Timeline.TimelineId);

        second.Write(RaceStart(500, RaceB)); // another online race (another SubSessionId)
        second.Write(Flag(510, 7));
        second.WaitFor(() => second.Host.History is { } h && h.Current.Timeline.TimelineId != a && h.Current.LastSeq == 4, "race B applied");
        var timelines = second.Host.HistoryEngine!.Timelines;
        var restored = Assert.Single(timelines, t => t.Timeline.TimelineId == a);
        Assert.Equal((TimelineStatus.Closed, 5L), (restored.Timeline.Status, restored.LastSeq)); // closed without a new event
        var b = second.Current.Timeline.TimelineId;
        Assert.NotEqual(a, b);

        // The window never led race B (recording a race without the window is INT-04): the collection ends
        second.WaitFor(() => !second.Host.IsCollecting, "the collection without the window to end", tick: true);
        Assert.Equal(1, second.Host.SessionsStopped);
        Assert.False(second.Host.IsEmitting);
        Assert.False(second.Telemetry.Config.EmitRaceEvents);
        second.Dispose();

        Assert.True(Directory.Exists(aDir)); // closing never deletes (06 §14.5)
        Assert.Equal(before, SegmentHashes(aDir));
        Assert.Equal(new uint[] { 1, 2 }, FlagsOf(JournalOf(aDir)));
        Assert.Equal(LineCloseReason.NewRace, Manifest(aDir).CloseReason);
        Assert.NotEqual(TimelineStatus.Aborted, Manifest(aDir).Status);
        Assert.Empty(second.FaultList());
    }

    [Fact]
    public void Without_a_saved_race_the_startup_recovery_ends_at_once_and_never_switches_emission_on()
    {
        using var rig = new Rig(_work, Journal());
        rig.Host.HistoryRecording = HistoryRecordingMode.LiveRaces;
        rig.Host.Tick();
        Assert.True(rig.Host.IsCollecting);
        rig.WaitFor(() => !rig.Host.IsCollecting, "the empty recovery to end", tick: true);
        Assert.Equal((1L, 1L), (rig.Host.SessionsStarted, rig.Host.SessionsStopped));
        Assert.False(rig.Host.IsEmitting);
        Assert.False(rig.Telemetry.Config.EmitRaceEvents);
        Assert.False(Directory.Exists(_root)); // read only: nothing created

        // Armed once per switch-on: later ticks start nothing; the window still starts its own collection
        for (int i = 0; i < 3; i++) rig.Host.Tick();
        Assert.Equal(1, rig.Host.SessionsStarted);
        rig.Host.WindowOpened();
        Assert.Equal(2, rig.Host.SessionsStarted);
        Assert.True(rig.Host.IsEmitting);
        Assert.Empty(rig.FaultList());
    }

    [Fact]
    public void Switching_recording_off_ends_the_collection_without_the_window_and_the_saved_race_stays_Active()
    {
        var a = FirstProcessWithRaceA(userInput: false);
        var aDir = LineOf(a);
        var before = SegmentHashes(aDir);

        using var second = new Rig(_work, Journal());
        second.Host.HistoryRecording = HistoryRecordingMode.LiveRaces;
        second.WaitFor(() => second.Host.IsEmitting, "the restored race followed", tick: true);
        second.Host.HistoryRecording = HistoryRecordingMode.Off; // the user switched recording off
        second.Host.Tick();
        Assert.False(second.Host.IsCollecting);
        Assert.False(second.Telemetry.Config.EmitRaceEvents);
        second.Dispose();

        Assert.Equal(before, SegmentHashes(aDir));
        Assert.True(Manifest(aDir).IsOpen); // the next start with recording on still finds it
    }

    [Fact]
    public void Opening_the_window_during_the_startup_recovery_makes_it_the_windows_collection()
    {
        var a = FirstProcessWithRaceA(userInput: false);

        using var second = new Rig(_work, Journal());
        second.Host.HistoryRecording = HistoryRecordingMode.LiveRaces;
        second.Host.Tick();
        Assert.True(second.Host.IsFollowingRestoredRace);
        second.Host.WindowOpened();
        Assert.False(second.Host.IsFollowingRestoredRace);
        Assert.True(second.Host.IsEmitting); // the window collects everything from now on
        Assert.Equal(1, second.Host.SessionsStarted); // the same collection, no second reader
        second.WaitFor(() => second.Current.Timeline.TimelineId == a, "the restored race in the window");
        second.Host.Tick();
        Assert.Equal(a, second.Host.LatestFrame!.History!.Timeline.TimelineId);
        Assert.Empty(second.FaultList());
    }

    // ================================================================ switching between races (DL-027, 06 §14.5, SC-26 subset)

    [Fact]
    public void A_then_B_then_A_with_the_window_open_continues_the_line_of_A_and_the_window_follows_the_current_line()
    {
        using var rig = new Rig(_work, Journal());
        rig.Host.HistoryRecording = HistoryRecordingMode.LiveRaces;
        rig.Host.WindowOpened();

        rig.Write(RaceStart(1000, RaceA));
        rig.Write(Flag(1010, 1));
        rig.WaitFor(() => rig.Current.LastSeq == 4, "race A");
        var a = rig.Current.Timeline.TimelineId;
        rig.Host.Tick();
        Assert.Equal(a, rig.Host.LatestFrame!.History!.Timeline.TimelineId);

        rig.Write(RaceStart(200, RaceB));
        rig.Write(Flag(210, 5));
        rig.WaitFor(() => rig.Current.Timeline.TimelineId != a && rig.Current.LastSeq == 4, "race B");
        var b = rig.Current.Timeline.TimelineId;
        rig.Host.Tick();
        Assert.Equal(b, rig.Host.LatestFrame!.History!.Timeline.TimelineId);
        rig.WaitFor(() => Lines().Count == 2, "the line of B next to the line of A"); // A's files stay (06 §14.5)

        rig.Write(RaceStart(1500, RaceA)); // A goes on: reliable match (same race, track, type; time not back)
        rig.Write(Flag(1510, 2));
        rig.WaitFor(() => rig.Current.Timeline.TimelineId == a && rig.Current.LastSessionTime == 1510, "race A continued");
        rig.Host.Tick();
        Assert.Equal(a, rig.Host.LatestFrame!.History!.Timeline.TimelineId); // without a restart of ApexHUD
        Assert.Equal(1, rig.Host.SessionsStarted);
        Assert.True(rig.Telemetry.Config.EmitRaceEvents);
        rig.Dispose();

        Assert.Equal(2, Lines().Count);
        var aEvents = JournalOf(LineOf(a));
        AssertSeq1ToN(aEvents, aEvents.Count);
        Assert.Equal(new uint[] { 1, 2 }, FlagsOf(aEvents));
        var back = Assert.Single(GapsOf(aEvents, GapReason.SourceChanged));
        Assert.Equal((1010.0, 1500.0), (back.FromSessionTime, back.ToSessionTime));
        Assert.Empty(GapsOf(aEvents, GapReason.ProcessRestart));
        var bEvents = JournalOf(LineOf(b));
        AssertSeq1ToN(bEvents, bEvents.Count);
        Assert.Equal(new uint[] { 5 }, FlagsOf(bEvents));
        Assert.Equal(TimelineStatus.Active, Manifest(LineOf(a)).Status); // reopened, never Aborted
        Assert.Equal((TimelineStatus.Closed, LineCloseReason.NewRace), (Manifest(LineOf(b)).Status, Manifest(LineOf(b)).CloseReason));
        Assert.Empty(rig.FaultList());
    }

    [Fact]
    public void A_then_B_restart_then_A_without_the_window_continues_the_saved_line_of_A()
    {
        Guid a, b;
        using (var first = new Rig(_work, Journal()))
        {
            first.Host.HistoryRecording = HistoryRecordingMode.LiveRaces;
            first.Host.WindowOpened();
            first.Write(RaceStart(1000, RaceA));
            first.Write(Flag(1010, 1));
            first.WaitFor(() => first.Current.LastSeq == 4, "race A");
            a = first.Current.Timeline.TimelineId;
            first.Write(RaceStart(200, RaceB));
            first.Write(Flag(210, 5));
            first.WaitFor(() => first.Current.Timeline.TimelineId != a && first.Current.LastSeq == 4, "race B");
            b = first.Current.Timeline.TimelineId;
            first.Host.WindowClosed();
        }
        var aDir = LineOf(a);
        var bDir = LineOf(b);
        long aBefore = JournalOf(aDir).Count;
        var bBefore = SegmentHashes(bDir);

        using var second = new Rig(_work, Journal());
        second.Host.HistoryRecording = HistoryRecordingMode.LiveRaces;
        second.WaitFor(() => second.Host.IsEmitting, "the restored race (B, the open line) followed", tick: true);
        Assert.Equal(b, second.Current.Timeline.TimelineId);

        second.Write(RaceStart(1500, RaceA)); // the saved race A comes back: found in the catalog, continued
        second.Write(Flag(1510, 2));
        second.WaitFor(() => second.Current.Timeline.TimelineId == a && second.Current.LastSessionTime == 1510, "race A continued", tick: true);
        for (int i = 0; i < 3; i++) second.Host.Tick();
        Assert.True(second.Host.IsCollecting); // A is a restored race being continued: followed without the window
        second.Dispose();

        Assert.Equal(2, Lines().Count);
        var aEvents = JournalOf(aDir);
        AssertSeq1ToN(aEvents, aBefore + 2); // ProcessRestart, flag 2
        var restart = Assert.Single(GapsOf(aEvents, GapReason.ProcessRestart));
        Assert.Equal((1010.0, 1500.0), (restart.FromSessionTime, restart.ToSessionTime));
        Assert.Equal(new uint[] { 1, 2 }, FlagsOf(aEvents));
        Assert.Equal(bBefore, SegmentHashes(bDir));
        Assert.Equal(LineCloseReason.NewRace, Manifest(bDir).CloseReason);
        Assert.Equal(TimelineStatus.Active, Manifest(aDir).Status);
        Assert.Empty(second.FaultList());
    }

    // ================================================================ shutdown (05 §7.5, §10)

    [Fact]
    public void Dispose_with_recording_on_flushes_the_journal_within_5_s_and_leaves_the_line_Active()
    {
        var rig = new Rig(_work, Journal());
        try
        {
            rig.Host.HistoryRecording = HistoryRecordingMode.LiveRaces;
            rig.Host.WindowOpened();
            rig.Write(RaceStart(1000, RaceA));
            for (uint i = 1; i <= 300; i++) rig.Write(Flag(1000 + i, i));
            rig.WaitFor(() => rig.Current.LastSeq == 303, "303 events applied");
            var engine = rig.Host.HistoryEngine!;

            rig.Telemetry.Dispose(); // App.CleanShutdown: telemetry first, then the host
            var sw = Stopwatch.StartNew();
            rig.Host.Dispose();
            sw.Stop();
            _out.WriteLine($"Dispose with recording on: {sw.Elapsed.TotalMilliseconds:0} ms (class A, wall clock, 303 events)");
            Assert.True(sw.Elapsed <= TimeSpan.FromSeconds(5), $"Dispose took {sw.Elapsed.TotalMilliseconds:0} ms");
            Assert.False(engine.IsRunning);
            Assert.NotEqual(TimelineStatus.Incomplete, engine.Current.Timeline.Status);

            var dir = Assert.Single(Lines());
            var events = JournalOf(dir);
            AssertSeq1ToN(events, 303); // everything applied is on disk
            Assert.Equal(300, FlagsOf(events).Length);
            Assert.Equal(TimelineStatus.Active, Manifest(dir).Status);
        }
        finally
        {
            rig.Dispose();
        }
    }

    [Fact]
    public void Dispose_over_the_flush_budget_stays_within_5_s_and_the_line_becomes_Incomplete()
    {
        var files = new DiskFiles();
        var rig = new Rig(_work, Journal(files), options: new RaceControlHostOptions
        {
            HistoryDisposeBudget = TimeSpan.FromMilliseconds(300),
            DisposeBudget = TimeSpan.FromSeconds(1),
        });
        try
        {
            rig.Host.HistoryRecording = HistoryRecordingMode.LiveRaces;
            rig.Host.WindowOpened();
            rig.Write(RaceStart(1000, RaceA));
            rig.WaitFor(() => rig.Current.LastSeq == 3 && Lines().Count == 1, "the line on disk");
            var dir = Lines()[0];
            var engine = rig.Host.HistoryEngine!;
            files.Gate = new ManualResetEventSlim(false);
            Assert.True(rig.Host.Commands.TryEnqueue(Mark(MarkA))); // its immediate flush hangs
            rig.WaitFor(() => files.Blocked, "the history thread in Flush(true)");

            var sw = Stopwatch.StartNew();
            rig.Host.Dispose();
            sw.Stop();
            Assert.True(sw.Elapsed <= TimeSpan.FromSeconds(5), $"Dispose took {sw.Elapsed.TotalMilliseconds:0} ms (class A, wall clock)");
            Assert.Equal((TimelineStatus.Incomplete, IncompleteReason.FlushBudgetExceeded),
                (engine.Current.Timeline.Status, engine.Current.Timeline.IncompleteReason));
            Assert.Equal(TimelineStatus.Active, Manifest(dir).Status); // no IO on the disposing (UI) thread

            files.Gate.Set();
            rig.WaitFor(() => !engine.IsRunning, "the history thread to end");
            var m = Manifest(dir);
            Assert.Equal((TimelineStatus.Incomplete, IncompleteReason.FlushBudgetExceeded), (m.Status, m.Manifest.IncompleteReason));
            Assert.All(files.Threads, name => Assert.Equal("ApexHUD-History", name));
        }
        finally
        {
            files.KillAll();
            rig.Dispose();
        }
    }

    // ================================================================ faults are isolated, the overlays keep running (05 §13)

    /// <summary>The scenario simulator presented as the live source (the space Live is what the journal writes, D-13).</summary>
    private sealed class LiveScenarioSource(ITelemetrySource inner) : ITelemetrySource
    {
        public DataSourceKind Kind => DataSourceKind.Live;
        public string Description => inner.Description;
        public bool IsConnected => inner.IsConnected;
        public bool TryConnect() => inner.TryConnect();
        public void Disconnect() => inner.Disconnect();
        public FrameReadResult ReadNext(int timeoutMs, out TelemetryFrame? frame) => inner.ReadNext(timeoutMs, out frame);
        public FrameReadResult ReadNext(int timeoutMs, out TelemetryFrame? frame, CancellationToken cancel) => inner.ReadNext(timeoutMs, out frame, cancel);
        public int SessionInfoVersion => inner.SessionInfoVersion;
        public string GetSessionInfoYaml() => inner.GetSessionInfoYaml();
        public void Dispose() => inner.Dispose();
    }

    private sealed class LivePipeline : IDisposable
    {
        private int _snapshots;

        public LivePipeline(string work, HistoryJournalOptions journal)
        {
            Channel = new RaceEventChannel();
            Telemetry = new TelemetryService(new TelemetryConfig { Source = SourceChoice.Scenario, ScenarioId = "SC-21" }, new TelemetryServiceOptions
            {
                SourceFactory = cfg => new LiveScenarioSource(new ScenarioSource(new ScenarioDefinition
                {
                    Id = cfg.ScenarioId, Title = cfg.ScenarioId, Create = () => EnduranceScenarios.Get(cfg.ScenarioId).Create(),
                }) { Unpaced = true }),
                RaceEvents = Channel,
                DisableTrackMap = true,
                RefuelRates = new RefuelRateStore(work),
            });
            Telemetry.SnapshotReady += _ => Interlocked.Increment(ref _snapshots);
            Host = new RaceControlHost(Telemetry, Channel, new RaceControlHostOptions
            {
                ManualTicks = true,
                Journal = journal, // the real «telemetry has started» (TelemetryService.IsRunning)
                OnFault = (what, ex) => { lock (Faults) Faults.Add(what + ": " + ex.Message); },
            });
        }

        public RaceEventChannel Channel { get; }
        public TelemetryService Telemetry { get; }
        public RaceControlHost Host { get; }
        public readonly List<string> Faults = new();
        public int Snapshots => Volatile.Read(ref _snapshots);

        public void WaitFor(Func<bool> condition, string what, bool tick = false)
        {
            var sw = Stopwatch.StartNew();
            while (true)
            {
                if (tick) Host.Tick();
                if (condition()) return;
                Assert.True(sw.Elapsed < Patience, "timed out waiting for: " + what);
                Thread.Sleep(10);
            }
        }

        public void WaitSnapshots(int count, string what)
        {
            int target = Snapshots + count;
            WaitFor(() => Snapshots >= target, what);
        }

        public void Dispose()
        {
            Telemetry.Dispose();
            Host.Dispose();
        }
    }

    [Fact]
    public void A_disk_that_refuses_the_journal_leaves_the_race_in_memory_and_the_overlays_keep_running()
    {
        // The live folder is a file: the timeline folder cannot be created (06 §14.3 «нет доступа к каталогу»)
        Directory.CreateDirectory(Path.GetDirectoryName(_root)!);
        File.WriteAllText(_root, "not a folder");
        try
        {
            using var p = new LivePipeline(_work, Journal());
            p.Host.HistoryRecording = HistoryRecordingMode.LiveRaces;
            p.Telemetry.Start();
            p.Host.WindowOpened();
            p.WaitFor(() => p.Host.History is { } h && h.Current.Timeline.Space == HistorySpace.Live
                && h.Current.Runtime.Recording == RecordingState.MemoryOnly, "the live race in memory only");
            var rt = p.Host.History!.Current.Runtime;
            Assert.NotEqual(MemoryOnlyReason.None, rt.MemoryOnlyReason);
            Assert.True(p.Host.HistoryEngine!.Diagnostics.Journal.WriteFailures >= 1);

            // History goes on in memory, the window gets frames, the telemetry (the overlays' only source) never stopped
            long seq = p.Host.History.Current.LastSeq;
            p.WaitFor(() => p.Host.History!.Current.LastSeq > seq, "history applying after the failure");
            p.Host.Tick();
            Assert.NotNull(p.Host.LatestFrame);
            p.WaitSnapshots(30, "snapshots after the failure");
            Assert.True(p.Telemetry.IsRunning);
            Assert.True(p.Host.IsCollecting);
            lock (p.Faults) Assert.Empty(p.Faults); // a disk failure is a state («только память»), not a fault
        }
        finally
        {
            File.Delete(_root);
        }
    }

    [Fact]
    public void A_damaged_saved_line_is_handled_by_the_startup_recovery_after_the_real_telemetry_started_and_the_overlays_keep_running()
    {
        // A saved line whose manifest and segment are garbage (06 §14.3: the journal is untrusted input)
        string bad = Path.Combine(_root, "20261205-120000_track_900000011_deadbeef");
        Directory.CreateDirectory(bad);
        File.WriteAllText(Path.Combine(bad, RaceManifestFile.FileName), "{ not json");
        File.WriteAllBytes(Path.Combine(bad, "events-000001.rcj"), new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9 });

        using var p = new LivePipeline(_work, Journal());
        p.Host.HistoryRecording = HistoryRecordingMode.LiveRaces;
        p.Host.Tick();
        Assert.False(p.Host.IsCollecting); // the real telemetry has not started yet
        p.Telemetry.Start();
        p.WaitFor(() => p.Host.SessionsStarted == 1, "the startup recovery after the telemetry started", tick: true);
        p.WaitFor(() => !p.Host.IsCollecting, "the recovery to end (nothing to continue)", tick: true);
        Assert.False(p.Telemetry.Config.EmitRaceEvents);
        p.WaitSnapshots(30, "snapshots after the recovery");
        Assert.True(p.Telemetry.IsRunning);
        Assert.True(Directory.Exists(bad)); // nothing deleted
        lock (p.Faults) Assert.Empty(p.Faults);
    }

    [Fact]
    public void An_exception_in_the_history_thread_while_recording_is_isolated_and_writing_goes_on()
    {
        int drafts = 0;
        using var rig = new Rig(_work, Journal(), options: new RaceControlHostOptions
        {
            HistoryRestartDelay = TimeSpan.FromMilliseconds(50),
            HistoryBeforeDraft = _ =>
            {
                if (Interlocked.Increment(ref drafts) == 5) throw new InvalidOperationException("injected history fault");
            },
        });
        rig.Host.HistoryRecording = HistoryRecordingMode.LiveRaces;
        rig.Host.WindowOpened();
        rig.Write(RaceStart(1000, RaceA));
        rig.Write(Flag(1010, 1)); // 4th draft
        rig.Write(Flag(1020, 2)); // 5th: fails, discarded inside a HistoryRestart gap
        rig.WaitFor(() => rig.Host.HistoryEngine!.Diagnostics.Restarts >= 1, "the history thread restarted");
        rig.Write(Flag(1030, 3));
        rig.WaitFor(() => rig.Current.LastSessionTime == 1030, "applying after the restart");
        Assert.True(rig.Host.IsCollecting);
        rig.Dispose();

        var events = JournalOf(Assert.Single(Lines()));
        AssertSeq1ToN(events, events.Count);
        Assert.Equal(new uint[] { 1, 3 }, FlagsOf(events));
        Assert.Single(GapsOf(events, GapReason.HistoryRestart));
        Assert.Contains(rig.FaultList(), f => f.Contains("injected history fault", StringComparison.Ordinal));
    }

    // ================================================================ AC-M-13 with the journal, DL-043 (memory of the unwritten buffer)

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference WeakEngine(RaceControlHost host) => new(host.HistoryEngine);

    [Fact]
    public void With_recording_Off_a_race_that_ended_with_the_window_closed_frees_the_history_and_its_unwritten_buffer()
    {
        using var rig = new Rig(_work, Journal());
        rig.Host.WindowOpened();
        rig.Write(RaceStart(1000, RaceA));
        for (uint i = 1; i <= 1000; i++) rig.Write(Flag(1000 + i, i));
        rig.WaitFor(() => rig.Current.LastSeq == 1003, "1003 live events kept for the disk in memory");
        var weak = WeakEngine(rig.Host);
        rig.Host.WindowClosed();
        rig.Host.Tick();
        Assert.True(rig.Host.IsCollecting); // the same race goes on

        rig.Write(RaceStart(200, RaceB)); // the race the window followed ended
        rig.WaitFor(() => !rig.Host.IsCollecting, "collection stopped", tick: true);
        for (int i = 0; i < 3; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        Assert.False(weak.IsAlive, "the history engine (and the journal's unwritten buffer) is still reachable");
        Assert.False(Directory.Exists(_root));
    }

    /// <summary>
    /// DL-043, 06 §8.2: with recording off the journal keeps the events of a live timeline in memory, at most
    /// <c>MaxUnwrittenEvents</c> = 2^18 per timeline, so switching recording on during the race writes it from Seq 1. Class A
    /// measurement (11 §5, synthetic, this machine): managed memory retained by an engine with the journal minus the same
    /// engine without it, both after the same 2^18 live events (64 teams, laps), recording Off. Budget B-12 (11 §2): ≤ 100 MB
    /// of managed memory for all of Race Control at 48 h and 64 cars. The numbers go to the test output.
    /// </summary>
    [Fact]
    public void Unwritten_buffer_at_MaxUnwrittenEvents_is_measured_against_B12()
    {
        const int cap = 1 << 18;          // 06 §8.2
        const double b12Bytes = 100e6;    // B-12: 100 MB
        Assert.Equal(cap, new HistoryJournalOptions().MaxUnwrittenEvents);

        long without = Retained(journal: false, cap, out var w);
        long with = Retained(journal: true, cap, out var j);
        Assert.Equal(cap, w.LastSeq);
        Assert.Equal(cap, j.LastSeq); // the buffer is full, not yet overflowed
        Assert.Equal(RecordingState.Off, j.Runtime.Recording);
        long buffer = with - without;
        double perEvent = (double)buffer / cap;
        _out.WriteLine("DL-043 unwritten buffer, class A (managed memory, GC.GetTotalMemory(true), one run on this machine):");
        _out.WriteLine($"  engine with journal   {with / 1e6:0.0} MB retained after {cap} live events (recording Off)");
        _out.WriteLine($"  engine without journal {without / 1e6:0.0} MB retained after the same events");
        _out.WriteLine($"  buffer at MaxUnwrittenEvents = {buffer / 1e6:0.0} MB ({perEvent:0} B per event); B-12 = {b12Bytes / 1e6:0} MB → {buffer / b12Bytes:P0} of B-12");
        Assert.True(buffer > 0, "the journal keeps the events in memory with recording off (06 §8.2)");
        Assert.True(buffer <= b12Bytes, $"one timeline's unwritten buffer {buffer / 1e6:0.0} MB exceeds B-12 (100 MB) on its own");
    }

    /// <summary>Managed memory retained by one engine after <paramref name="events"/> live events (recording Off).</summary>
    private long Retained(bool journal, int events, out RaceHistoryState final)
    {
        using var ch = new RaceEventChannel(8192);
        ch.BeginGeneration(1);
        Collect();
        long before = GC.GetTotalMemory(forceFullCollection: true);
        var engine = new HistoryEngine(ch, new HistoryEngineOptions
        {
            OnFault = (_, _) => { },
            Journal = journal ? new HistoryJournalOptions { LiveRoot = _root } : null,
        });
        var src = Drafts.Src(1);
        Assert.True(ch.TryWrite(Drafts.Session(src, 0, RaceA)));
        for (int car = 0; car < 64; car++) Assert.True(ch.TryWrite(Drafts.Entry(src, 0, 1001 + car, car)));
        engine.ProcessAvailable();
        int written = 65;
        int lap = 0;
        while (written < events)
        {
            int batch = Math.Min(8000, events - written);
            for (int i = 0; i < batch; i++)
            {
                int k = lap++;
                int car = k % 64;
                Assert.True(ch.TryWrite(Drafts.Lap(src, 100 + k * (100.0 / 64), car, k / 64 + 1)));
            }
            written += batch;
            while (engine.ProcessAvailable()) { }
        }
        final = engine.Current;
        Collect();
        long after = GC.GetTotalMemory(forceFullCollection: true);
        GC.KeepAlive(engine);
        engine.Dispose(); // never started: no IO
        return after - before;
    }

    private static void Collect()
    {
        for (int i = 0; i < 3; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
    }

    // ================================================================ the host does no IO itself; the default folder

    [Fact]
    public void The_host_never_touches_the_disk_itself_and_tests_never_use_AppData()
    {
        // Every file operation of the journal and the recovery is HIST-06's, on the history thread; the host only switches
        // it on. Checked on the code with comments and strings blanked.
        var host = SourceScanner.Source("Core/RaceControl/RaceControlHost.cs").Structure;
        string[] io =
        [
            @"\bFile\s*\.", @"\bDirectory\s*\.", @"\bFileStream\b", @"\bFileInfo\b", @"\bDirectoryInfo\b", @"\bPath\s*\.",
            @"\bRecovery\s*\.", @"\bJournalReader\s*\.", @"\bJournalWriter\s*\.", @"\bRaceManifestFile\s*\.",
            @"\bRaceDirectory\s*\.(?!DefaultLiveRoot\b)", @"\bHttpClient\b", @"\bProcess\s*\.\s*Start\b", @"\bDllImport\b", @"\bLibraryImport\b",
        ];
        var hits = io.Where(p => Regex.IsMatch(host, p)).ToList();
        Assert.True(hits.Count == 0, string.Join("; ", hits));

        // The only place the app writes to: the existing live folder of 06 §2
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        Assert.Equal(HostJournalRootForTests.Root, RaceControlHost.DefaultJournalRoot);
        Assert.False(RaceControlHost.DefaultJournalRoot.StartsWith(appData, StringComparison.OrdinalIgnoreCase));
        RaceControlHost.DefaultJournalRoot = null!;
        try
        {
            Assert.Equal(RaceDirectory.DefaultLiveRoot, RaceControlHost.DefaultJournalRoot); // a string, nothing created
        }
        finally
        {
            RaceControlHost.DefaultJournalRoot = HostJournalRootForTests.Root;
        }
    }

    // ================================================================ INT-08-f1: the window's switch (UI-09) in the real window (DL-053)

    private const int WsPopup = unchecked((int)0x80000000); // WS_POPUP without WS_VISIBLE: the HWND is never shown (DL-024)

    private static List<T> LogicalOf<T>(DependencyObject root) where T : DependencyObject
    {
        var list = new List<T>();
        Walk(root);
        return list;

        void Walk(DependencyObject d)
        {
            if (d is T t) list.Add(t);
            foreach (var child in LogicalTreeHelper.GetChildren(d))
                if (child is DependencyObject c) Walk(c);
        }
    }

    [Fact]
    [Trait("Test", "AC-M-20")]
    public void The_real_window_shows_the_recording_status_and_its_switch_reaches_the_host_and_the_App_save_path_once()
    {
        var files = new DiskFiles();
        var io = new ThreadIo();
        using var rig = new Rig(_work, Journal(files, io));
        var settings = new RaceControlSettings(); // 04 §10: HistoryRecording = Off
        var saved = new List<HistoryRecordingMode>(); // what the App's settings save path receives
        string maps = Path.Combine(_work, "maps");
        Directory.CreateDirectory(maps);

        // The App: the window from the factory, then WindowOpened; race A comes (session, teams 1001 and 1002: Seq 1…3)
        Sta.Run(() =>
        {
            var monitor = new MonitorInfo("TEST-1", new Rect(0, 0, 1920, 1080), new Rect(0, 0, 1920, 1040), true, 1920, 1080);
            var window = RaceControlWindowFactory.Create(rig.Host, settings, new TrackMapStore(maps), _ => [monitor],
                () => TimeSpan.FromHours(1), recordingChosen: saved.Add);
            rig.Host.WindowOpened();
            new WindowInteropHelper(window).EnsureHandle(); // an HWND, never shown
            HwndSource? source = null;
            try
            {
                rig.Write(RaceStart(1000, RaceA));
                rig.WaitFor(() => rig.Current.LastSeq == 3, "race A applied");

                // Installed once, in the status line (the S-01 strip), on the shell's state
                var view = Assert.Single(LogicalOf<StatusView>(window));
                Assert.Single(LogicalOf<StatusView>(window.OverviewStrip));
                Assert.Same(window.Shell.Recording, view.ViewModel);

                // Laid out in a hidden presentation source at 1920 × 1001 DIP (as INT-01)
                var root = window.ShellRoot;
                window.Content = null;
                var host = new Border { Width = 1920, Height = 1001, Background = window.Background, Child = root, Resources = window.Resources };
                host.SetValue(TextElement.FontFamilyProperty, window.FontFamily);
                host.SetValue(TextElement.ForegroundProperty, window.Foreground);
                host.SetResourceReference(TextElement.FontSizeProperty, LabWorkspace.SizeKeys.TextFontSize);
                var canvas = new Canvas();
                canvas.Children.Add(host);
                source = new HwndSource(new HwndSourceParameters("ApexHUD INT-08-f1 test")
                {
                    WindowStyle = WsPopup, PositionX = -32000, PositionY = -32000, Width = 1, Height = 1,
                })
                {
                    RootVisual = canvas,
                };
                for (int i = 0; i < 5; i++)
                {
                    RaceControlCapture.PumpUi();
                    host.UpdateLayout();
                }
                Assert.True(view.IsVisible);
                Assert.True(view.ActualWidth > 0 && view.ActualHeight > 0);

                // Off by default: the status says so, the switch is off, nothing sent, saved or written (04 §10)
                Assert.Equal("запись выкл · история только в памяти", view.StatusTextBlock.Text);
                Assert.False(view.RecordSwitch.IsChecked);
                Assert.Equal(HistoryRecordingMode.Off, rig.Host.HistoryRecording);
                Assert.Empty(saved);
                Assert.False(Directory.Exists(_root));

                // The user switches it on: the host's mode (the one path), the setting, one save by the App
                view.ClickSwitch();
                Assert.True(view.RecordSwitch.IsChecked);
                Assert.Equal(HistoryRecordingMode.LiveRaces, rig.Host.HistoryRecording);
                Assert.Equal("LiveRaces", settings.HistoryRecording);
                Assert.Equal(new[] { HistoryRecordingMode.LiveRaces }, saved);
                rig.WaitFor(() => rig.Current.Runtime.Recording == RecordingState.Recording, "recording on", tick: true);
                Assert.True(rig.Host.Commands.TryEnqueue(Mark(MarkA)));
                rig.WaitFor(() => rig.Current.Runtime.DurabilityOf(MarkA) == DurabilityState.Durable, "mark A on disk", tick: true);

                // The host's frame reaches the status in the window
                rig.WaitFor(() => rig.Host.LatestFrame is { Recording.State: RecordingState.Recording }, "a frame that says recording", tick: true);
                window.ApplyFrame(rig.Host.LatestFrame!);
                host.UpdateLayout();
                Assert.Equal("пишется на диск", view.StatusTextBlock.Text);

                // The same choice again — from the switch, the command path or the App's copy — changes nothing
                Assert.True(view.ViewModel.SetRecording(true));
                Assert.True(rig.Host.Commands.TryEnqueue(new SetHistoryRecording(HistoryRecordingMode.LiveRaces)));
                rig.Host.HistoryRecording = settings.HistoryRecordingMode;
                rig.Host.Tick();
                Assert.Equal(new[] { HistoryRecordingMode.LiveRaces }, saved);
                Assert.Equal(HistoryRecordingMode.LiveRaces, rig.Host.HistoryRecording);
                Assert.Equal(RecordingState.Recording, rig.Current.Runtime.Recording);
                Assert.Equal(1, rig.Host.SessionsStarted);

                // Off again: the journal stops, the flag after it stays in memory
                view.ClickSwitch();
                Assert.False(view.RecordSwitch.IsChecked);
                Assert.Equal(HistoryRecordingMode.Off, rig.Host.HistoryRecording);
                Assert.Equal("Off", settings.HistoryRecording);
                Assert.Equal(new[] { HistoryRecordingMode.LiveRaces, HistoryRecordingMode.Off }, saved);
                rig.WaitFor(() => rig.Current.Runtime.Recording == RecordingState.Off, "recording off", tick: true);
                rig.Write(Flag(1010, 1));
                rig.WaitFor(() => rig.Current.LastSeq == 5, "flag 1 applied");

                Assert.False(window.IsVisible);
                Assert.False(ApexHUD.Core.Native.Win32.IsWindowVisible(source.Handle));
            }
            finally
            {
                window.Close();
                rig.Host.WindowClosed();
                source?.Dispose();
            }
        });

        // On disk (an independent reader): race A from Seq 1 up to mark A — session, 2 teams, mark A; nothing after «off»
        var events = JournalOf(Assert.Single(Lines()));
        AssertSeq1ToN(events, 4);
        Assert.Equal(new[] { MarkA }, MarksOf(events));
        Assert.Empty(FlagsOf(events));

        // Every file operation is the journal's, on the history thread: the window and the switch write no file
        Assert.NotEmpty(files.Threads);
        Assert.All(files.Threads.Concat(io.Threads), name => Assert.Equal("ApexHUD-History", name));
        Assert.Empty(rig.FaultList());
    }

    [Fact]
    public void SetHistoryRecording_on_the_window_command_path_sets_the_hosts_mode_with_or_without_a_collection()
    {
        using var rig = new Rig(_work, Journal(), started: false);
        Assert.Equal(HistoryRecordingMode.Off, rig.Host.HistoryRecording); // 04 §10

        // Invalid → refused, nothing changes; other commands need a collection
        Assert.False(rig.Host.Commands.TryEnqueue(new SetHistoryRecording((HistoryRecordingMode)9)));
        Assert.Equal(HistoryRecordingMode.Off, rig.Host.HistoryRecording);
        Assert.False(rig.Host.Commands.TryEnqueue(new SetOwnEntry(1)));

        // Accepted without a collection: the host's mode, so the startup recovery is armed (06 §14.4, DL-053)
        Assert.True(rig.Host.Commands.TryEnqueue(new SetHistoryRecording(HistoryRecordingMode.LiveRaces)));
        Assert.Equal(HistoryRecordingMode.LiveRaces, rig.Host.HistoryRecording);
        rig.Host.Tick();
        Assert.False(rig.Host.IsCollecting); // waits for the telemetry (06 §8.2)
        rig.Started = true;
        rig.Host.Tick();
        Assert.True(rig.Host.IsFollowingRestoredRace);
        rig.WaitFor(() => !rig.Host.IsCollecting, "the startup recovery found nothing and ended", tick: true);
        Assert.Equal((1, 1), (rig.Host.SessionsStarted, rig.Host.SessionsStopped));

        // The same mode again changes nothing: not re-armed
        Assert.True(rig.Host.Commands.TryEnqueue(new SetHistoryRecording(HistoryRecordingMode.LiveRaces)));
        for (int i = 0; i < 3; i++) rig.Host.Tick();
        Assert.False(rig.Host.IsCollecting);
        Assert.Equal(1, rig.Host.SessionsStarted);

        // Off → LiveRaces re-arms it (06 §14.4)
        Assert.True(rig.Host.Commands.TryEnqueue(new SetHistoryRecording(HistoryRecordingMode.Off)));
        Assert.Equal(HistoryRecordingMode.Off, rig.Host.HistoryRecording);
        Assert.True(rig.Host.Commands.TryEnqueue(new SetHistoryRecording(HistoryRecordingMode.LiveRaces)));
        rig.Host.Tick();
        Assert.Equal(2, rig.Host.SessionsStarted);
        rig.WaitFor(() => !rig.Host.IsCollecting, "the second startup recovery ended", tick: true);

        // After Dispose: refused, the mode stays
        rig.Dispose();
        Assert.False(rig.Host.Commands.TryEnqueue(new SetHistoryRecording(HistoryRecordingMode.Off)));
        Assert.Equal(HistoryRecordingMode.LiveRaces, rig.Host.HistoryRecording);
        Assert.Empty(rig.FaultList());
    }

    // ================================================================ INT-08-f2: timings and the App's wiring (DL-054, closes INT-03)

    /// <summary>
    /// The compositor frame is timed on the host's tick (not the telemetry thread) and reaches the diagnostics: no data
    /// before the first frame; one duration per successful composition (invariant: each lasts at least the ≥ 3 ms the
    /// composition seam spins); a failed composition is counted in ComposeFaults, not timed; a closed window composes and
    /// times nothing. The real strategy thread publishes its pass times too. Exact p50 / p99 of known durations are checked
    /// on <see cref="DurationWindow"/> itself (DiagnosticSectionTests, literals).
    /// </summary>
    [Fact]
    public void The_compositor_frame_and_the_strategy_pass_are_timed_and_reach_the_diagnostics()
    {
        int composing = 0, fail = 0;
        using var rig = new Rig(_work, Journal(), options: new RaceControlHostOptions
        {
            BeforeCompose = () =>
            {
                Interlocked.Increment(ref composing);
                if (Volatile.Read(ref fail) != 0) throw new InvalidOperationException("synthetic composition failure");
                DiagnosticSectionTests.SpinAtLeast(3.0);
            },
        });
        var host = rig.Host;

        // Before the first frame: no data, and the section says so
        host.Tick();
        Assert.Equal(0, host.ComposeTimes.Samples);
        var idle = RaceControlDiagnostics.From(host, rig.Channel);
        Assert.Equal(0, idle.ComposeSamples);
        Assert.True(double.IsNaN(idle.ComposeMsP50) && double.IsNaN(idle.ComposeMsP99));
        Assert.StartsWith("нет данных (кадров ещё не было)", Row(idle, "Кадр компоновщика"));

        host.WindowOpened();
        rig.Write(RaceStart(1000, RaceA));
        rig.WaitFor(() => rig.Current.LastSeq == 3, "race A applied");
        for (int i = 0; i < 5; i++) host.Tick();
        Assert.Equal(5, composing);
        var t = host.ComposeTimes;
        Assert.Equal(5, t.Samples);
        Assert.True(t.P50Ms >= 3.0, $"p50 {t.P50Ms} ms < the 3 ms each composition spun");
        Assert.True(t.P99Ms >= t.P50Ms);

        // A failed composition: a fault, not a duration
        Volatile.Write(ref fail, 1);
        host.Tick();
        Assert.Equal(1, host.ComposeFaults);
        Assert.Equal(5, host.ComposeTimes.Samples);
        Volatile.Write(ref fail, 0);
        lock (rig.Faults) rig.Faults.Clear();

        // The real strategy thread: its first published pass is timed
        rig.WaitFor(() => host.Strategy?.Current is { IsStale: false }, "a published strategy snapshot");
        var d = RaceControlDiagnostics.From(host, rig.Channel);
        Assert.Equal(5, d.ComposeSamples);
        Assert.True(d.ComposeMsP50 >= 3.0 && d.ComposeMsP99 >= d.ComposeMsP50);
        Assert.InRange(d.StrategyPassSamples, 1, DurationWindow.DefaultCapacity);
        Assert.True(d.StrategyPassMsP99 >= d.StrategyPassMsP50 && d.StrategyPassMsP50 >= 0);
        Assert.Matches(new Regex(@"^p50 [\d ]+\.\d\d мс · p99 [\d ]+\.\d\d мс \(последних 5\) · кадров "), Row(d, "Кадр компоновщика"));
        Assert.Matches(new Regex(@"^p50 [\d ]+\.\d\d мс · p99 [\d ]+\.\d\d мс \(последних \d+\)$"), Row(d, "Проход стратегии"));

        // A closed window composes nothing: no new duration
        host.WindowClosed();
        host.Tick();
        Assert.Equal(6, composing);
        Assert.Equal(5, host.ComposeTimes.Samples);
        Assert.Empty(rig.FaultList());
    }

    private static string Row(RaceControlDiagnostics d, string label) =>
        DiagnosticReport.Rows(new DiagnosticContext { RaceControl = d })
            .Single(r => r.Section == DiagnosticReport.RaceControlSection && r.Label == label).Value;

    /// <summary>
    /// The App's wiring (05 §10, 01 §3.4; UI-05 and INT-03 in the app): after the host is created the Hub gets the host
    /// and the app's single open path (the Hub passes <see cref="RaceControlOpenReason.HubButton"/>), the diagnostics
    /// sampler is created over the host and its channel, and the diagnostic context carries its sample. App.xaml.cs cannot
    /// run in a test (it starts the application), so this reads its code with comments and strings blanked.
    /// </summary>
    [Fact]
    public void App_gives_the_Hub_the_host_and_the_open_path_and_puts_the_Race_Control_sample_into_the_diagnostics()
    {
        string s = SourceScanner.Source("App.xaml.cs").Structure;
        var host = Regex.Match(s, @"\b_raceControl\s*=\s*new\s+[\w.]*\bRaceControlHost\s*\(\s*_telemetry\s*,\s*raceEvents\s*\)");
        var sampler = Regex.Match(s, @"\b_raceControlSampler\s*=\s*new\s+[\w.]*\bRaceControlSampler\s*\(\s*_raceControl\s*,\s*raceEvents\s*\)");
        var hubHost = Regex.Match(s, @"\b_hub\s*\.\s*RaceControlHost\s*=\s*_raceControl\s*;");
        var hubOpen = Regex.Match(s, @"\b_hub\s*\.\s*OpenRaceControl\s*=\s*OpenRaceControl\s*;");
        Assert.True(host.Success, "the host is created over the telemetry and the channel");
        foreach (var (m, what) in new[] { (sampler, "the sampler"), (hubHost, "Hub.RaceControlHost"), (hubOpen, "Hub.OpenRaceControl") })
        {
            Assert.True(m.Success, what + " is wired");
            Assert.True(m.Index > host.Index, what + " is wired after the host is created");
        }
        Assert.Single(Regex.Matches(s, @"\bnew\s+[\w.]*\bRaceControlSampler\s*\(")); // one sampler: the rate needs its previous sample

        var context = Regex.Match(s, @"DiagnosticContext\s+BuildDiagnosticContext\s*\(\s*\)[\s\S]*?\n    \}");
        Assert.True(context.Success);
        Assert.Matches(@"\bRaceControl\s*=\s*SampleRaceControl\s*\(\s*\)", context.Value);
        var sample = Regex.Match(s, @"RaceControlDiagnostics\?\s+SampleRaceControl\s*\(\s*\)[\s\S]*?\n    \}");
        Assert.True(sample.Success);
        Assert.Matches(@"\b_raceControlSampler\b", sample.Value);
        Assert.Matches(@"\.\s*Sample\s*\(\s*\)", sample.Value);

        // The Hub's button goes through that path with the reason HubButton (UI-05)
        var reasons = new List<RaceControlOpenReason>();
        Assert.True(ApexHUD.Windows.HubWindow.RequestRaceControl(reasons.Add));
        Assert.Equal(new[] { RaceControlOpenReason.HubButton }, reasons);
        Assert.False(ApexHUD.Windows.HubWindow.RequestRaceControl(null));
    }
}
