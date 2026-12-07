using System.Diagnostics;
using ApexHUD.Core.Diagnostics;
using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.RaceControl.Extraction;
using ApexHUD.Core.RaceControl.History;
using Xunit;

namespace ApexHUD.Tests.RaceControl.History;

/// <summary>
/// HIST-03: <see cref="HistoryEngine"/> — the history thread (05 §2, §6.3, §7, §7.5, §13). SC-16 with the thread, SC-23 at
/// history-thread level, fault injection (AC-M-17), command queue, waiting and publication.
/// Oracles (12 §3): (в) invariants — every offered draft is applied once or counted inside exactly one gap, Seq has no
/// holes — and (д) script literals: ExtractorSeq values follow from the channel numbering 1, 2, 3 … of the drafts offered
/// below; times and counts are the script's. Nothing expected is read back from the engine.
/// </summary>
public class HistoryEngineTests
{
    /// <summary>
    /// Upper bound for a wait that normally takes milliseconds. Generous on purpose: the tests run next to other agents and
    /// builds at 100 % CPU. It only turns a hang into a failure; no assertion depends on it.
    /// </summary>
    private static readonly TimeSpan Patience = TimeSpan.FromMinutes(2);

    public HistoryEngineTests() => Log.FilePath = null; // subscriber errors are logged; never into the user's log

    /// <summary>
    /// Options of the thread tests. The thread runs at Normal priority here: at BelowNormal (production, 05 §2) a fully
    /// loaded machine starves it for seconds — the restart wait after a fault never got the CPU (review of HIST-03).
    /// The production priority is checked by <see cref="The_history_thread_runs_below_normal_by_default"/>.
    /// </summary>
    private static HistoryEngineOptions Options(SinkRecorder? sink = null, Action<string, Exception>? onFault = null,
        ILiveRaceSampleView? sample = null) => new()
    {
        Sink = sink,
        NewTimelineId = Ids.Sequential(),
        OnFault = onFault ?? ((_, _) => { }),
        RestartDelay = TimeSpan.FromMilliseconds(50),
        LiveSample = sample,
        Priority = ThreadPriority.Normal,
    };

    /// <summary>
    /// Polls with a sleep, never a busy spin: a spinning test thread must not take the CPU from the thread it waits for.
    /// </summary>
    private static void Until(Func<bool> condition, string what)
    {
        var sw = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(sw.Elapsed < Patience, "timed out waiting for: " + what);
            Thread.Sleep(5);
        }
    }

    private static uint FlagIdOf(in RaceEventDraft d) =>
        d.Kind == RaceEventKind.RaceFlagChanged ? d.PayloadAs<RaceFlagChangedPayload>().NewFlags : 0;

    // ================================================================ waiting and publication

    [Fact]
    public void Waiting_for_data_is_at_most_250_ms()
    {
        using var ch = new RaceEventChannel(16);
        using (var e = new HistoryEngine(ch)) Assert.Equal(250, e.WaitMilliseconds);
        using (var e = new HistoryEngine(ch, new HistoryEngineOptions { WaitMilliseconds = 10_000 })) Assert.Equal(250, e.WaitMilliseconds);
        using (var e = new HistoryEngine(ch, new HistoryEngineOptions { WaitMilliseconds = 0 })) Assert.Equal(1, e.WaitMilliseconds);
        Assert.Equal(250, HistoryEngineOptions.MaxWaitMilliseconds);
    }

    [Fact]
    public void The_history_thread_runs_below_normal_by_default()
    {
        // 05 §2: "ApexHUD-History (BelowNormal)". Default options, nothing overridden.
        Assert.Equal(ThreadPriority.BelowNormal, new HistoryEngineOptions().Priority);
        using var ch = new RaceEventChannel(16);
        using var engine = new HistoryEngine(ch, new HistoryEngineOptions { OnFault = (_, _) => { } });
        int seen = -1;
        string? name = null;
        engine.VersionChanged += _ =>
        {
            name = Thread.CurrentThread.Name;
            Volatile.Write(ref seen, (int)Thread.CurrentThread.Priority);
        };
        engine.Start();
        Assert.True(ch.TryWrite(Drafts.Session(Drafts.Src(1), 100, 5001)));
        Until(() => Volatile.Read(ref seen) >= 0, "a publication from the history thread");
        Assert.Equal(ThreadPriority.BelowNormal, (ThreadPriority)Volatile.Read(ref seen));
        Assert.Equal("ApexHUD-History", name);
    }

    [Fact]
    public void Without_a_signal_the_thread_still_polls_and_picks_up_data()
    {
        // DataAvailable never signals: only the bounded wait can bring the reader back (05 §7.1).
        var ch = new ScriptedChannel();
        using var engine = new HistoryEngine(ch, Options());
        engine.Start();
        Until(() => Volatile.Read(ref ch.DrainCalls) >= 8, "8 polls (≈ 2 s at 250 ms)");
        ch.Add(Drafts.Session(Drafts.Src(1), 100, 5001), 1);
        ch.Add(Drafts.Flag(Drafts.Src(1), 110, 1), 2);
        Until(() => engine.Current.LastSeq == 2, "both drafts applied");
    }

    [Fact]
    public void State_is_published_per_batch_and_VersionChanged_comes_from_the_history_thread()
    {
        using var ch = new RaceEventChannel();
        using var engine = new HistoryEngine(ch, Options());
        var names = new List<string?>();
        var versions = new List<long>();
        engine.VersionChanged += v =>
        {
            lock (names)
            {
                names.Add(Thread.CurrentThread.Name);
                versions.Add(v);
            }
        };
        Assert.Same(HistoryEngine.NoTimeline, engine.Current);
        engine.Start();
        Assert.True(engine.IsRunning);

        var src = Drafts.Src(1);
        Assert.True(ch.TryWrite(Drafts.Session(src, 100, 5001)));
        for (uint i = 1; i <= 20; i++) Assert.True(ch.TryWrite(Drafts.Flag(src, 100 + i, i)));
        Until(() => engine.Current.LastSeq == 21, "21 events applied");

        lock (names)
        {
            Assert.NotEmpty(names);
            Assert.All(names, n => Assert.Equal("ApexHUD-History", n));
            for (int i = 1; i < versions.Count; i++) Assert.True(versions[i] > versions[i - 1]);
            Assert.Equal(versions[^1], engine.Version);
        }
        Assert.Equal(RaceKey.LiveOnline(5001, 2), engine.Current.Timeline.RaceKey);
        Assert.Single(engine.Timelines);
    }

    [Fact]
    public void A_throwing_subscriber_does_not_stop_the_history()
    {
        using var ch = new RaceEventChannel(64);
        using var engine = new HistoryEngine(ch, Options());
        engine.VersionChanged += _ => throw new InvalidOperationException("subscriber bug");
        ch.TryWrite(Drafts.Session(Drafts.Src(1), 100, 5001));
        engine.ProcessAvailable();
        ch.TryWrite(Drafts.Flag(Drafts.Src(1), 110, 1));
        engine.ProcessAvailable();
        Assert.Equal(2, engine.Current.LastSeq);
        Assert.True(engine.Diagnostics.SubscriberErrors >= 2);
    }

    // ================================================================ commands (05 §6.3)

    [Fact]
    public void Command_queue_holds_1024_and_a_refused_command_is_never_applied()
    {
        using var ch = new RaceEventChannel(64);
        using var engine = new HistoryEngine(ch, Options());
        var src = Drafts.Src(1);
        ch.TryWrite(Drafts.Session(src, 100, 5001));
        ch.TryWrite(Drafts.Entry(src, 100, 1001, 3));
        ch.TryWrite(Drafts.Entry(src, 100, 1002, 5));
        engine.ProcessAvailable();
        Assert.Equal(3, engine.Current.LastSeq);

        Assert.Equal(1024, HistoryEngine.CommandQueueCapacity);
        for (int i = 0; i < 1023; i++) Assert.True(engine.TryEnqueue(new SetWatch(0, i % 2 == 0)));
        Assert.True(engine.TryEnqueue(new SetOwnEntry(0)));     // the 1024th
        Assert.False(engine.TryEnqueue(new SetOwnEntry(1)));    // the 1025th: refused
        engine.ProcessAvailable();

        Assert.Equal(3 + 1024, engine.Current.LastSeq);
        Assert.Equal(0, engine.Current.OwnEntryId);              // the refused command left no trace
        Assert.True(engine.TryEnqueue(new SetWatch(1, true)));   // room again after the drain

        // Invalid commands are refused and nothing is applied.
        long before = engine.Current.LastSeq + 1; // the SetWatch above
        Assert.False(engine.TryEnqueue(new SetOwnEntry(-1)));
        Assert.False(engine.TryEnqueue(new RetractObservation(Guid.Empty)));
        Assert.False(engine.TryEnqueue(new AddObservation(Guid.NewGuid(), 0, 1, new ObservationMarks(), null, DateTime.UtcNow)));
        Assert.False(engine.TryEnqueue(null!));
        engine.ProcessAvailable();
        Assert.Equal(before, engine.Current.LastSeq);

        engine.Dispose();
        Assert.False(engine.TryEnqueue(new SetWatch(0, true)));
    }

    [Fact]
    public void A_race_command_without_a_timeline_is_refused_and_nothing_is_applied()
    {
        var sink = new SinkRecorder();
        using var ch = new RaceEventChannel(64);
        using var engine = new HistoryEngine(ch, Options(sink));
        Assert.False(engine.TryEnqueue(new SetWatch(0, true)));     // no timeline published yet
        Assert.False(engine.TryEnqueue(new SetOwnEntry(0)));
        Assert.True(engine.TryEnqueue(new SetHistoryRecording(HistoryRecordingMode.LiveRaces))); // not a race event
        engine.ProcessAvailable();
        Assert.Empty(sink.All);
        Assert.Equal(0, engine.Diagnostics.CommandsNotApplied);

        ch.TryWrite(Drafts.Session(Drafts.Src(1), 100, 5001));
        engine.ProcessAvailable();
        Assert.True(engine.TryEnqueue(new SetWatch(0, true)));
        engine.ProcessAvailable();
        Assert.Equal(new[] { RaceEventKind.RaceSessionStarted, RaceEventKind.WatchlistChanged }, sink.All.Select(a => a.Kind).ToArray());
        Assert.Equal(0, engine.Diagnostics.CommandsNotApplied);
    }

    [Fact]
    public void Every_command_accepted_while_Dispose_runs_is_applied()
    {
        // IRaceCommandSink: true means it will be applied. A writer keeps enqueuing while another thread disposes; the
        // final pass closes the queue under the TryEnqueue lock before its last drain. Invariant (12 §3 в): accepted = applied.
        for (int round = 0; round < 10; round++)
        {
            var sink = new SinkRecorder();
            using var ch = new RaceEventChannel(64);
            // The budget is not under test here: a loaded machine must not turn this into an Incomplete case.
            var engine = new HistoryEngine(ch, Options(sink) with { DisposeBudget = Patience });
            ch.TryWrite(Drafts.Session(Drafts.Src(1), 100, 5001));
            engine.Start();
            Until(() => engine.Current.LastSeq == 1, "the session applied");

            int accepted = 0;
            bool done = false;
            using var started = new ManualResetEventSlim(false);
            var writer = new Thread(() =>
            {
                for (int i = 0; !Volatile.Read(ref done); i++)
                {
                    if (engine.TryEnqueue(new SetWatch(0, i % 2 == 0))) accepted++; // false: queue full or disposing
                    if (i == 50) started.Set();
                }
            });
            writer.Start();
            Assert.True(started.Wait(Patience));
            engine.Dispose();
            Volatile.Write(ref done, true);
            writer.Join();
            Assert.False(engine.TryEnqueue(new SetWatch(0, true)));

            var watch = sink.All.Count(a => a.Kind == RaceEventKind.WatchlistChanged);
            Assert.Equal(accepted, watch);
            Assert.Equal(TimelineStatus.Active, engine.Current.Timeline.Status);
            Assert.Equal(0, engine.Diagnostics.CommandsLostAtShutdown);
        }
    }

    [Fact]
    public void SetHistoryRecording_is_kept_but_HIST_03_stays_in_memory()
    {
        using var ch = new RaceEventChannel(64);
        using var engine = new HistoryEngine(ch, Options());
        ch.TryWrite(Drafts.Session(Drafts.Src(1), 100, 5001));
        Assert.True(engine.TryEnqueue(new SetHistoryRecording(HistoryRecordingMode.LiveRaces)));
        engine.ProcessAvailable();
        Assert.Equal(HistoryRecordingMode.LiveRaces, engine.RecordingRequested);
        Assert.Equal(RecordingState.Off, engine.Current.Runtime.Recording);
        Assert.Equal(1, engine.Current.LastSeq); // not a race event
    }

    [Fact]
    public void Live_sample_assigns_our_team_automatically_and_the_camera_does_not()
    {
        var slot = new SampleSlot();
        using var ch = new RaceEventChannel(64);
        using var engine = new HistoryEngine(ch, Options(sample: slot));
        var src = Drafts.Src(1);
        ch.TryWrite(Drafts.Session(src, 100, 5001));
        ch.TryWrite(Drafts.Entry(src, 100, 1001, 3));
        ch.TryWrite(Drafts.Entry(src, 100, 1002, 5));
        slot.Current = Drafts.Sample(1, playerCarIdx: 5, cameraCarIdx: 3);
        engine.ProcessAvailable();
        Assert.Equal(1, engine.Current.OwnEntryId);
        Assert.Equal(OwnEntrySource.Auto, engine.Current.OwnEntrySource);

        for (int cam = 0; cam < 8; cam++)
        {
            slot.Current = Drafts.Sample(1, playerCarIdx: 5, cameraCarIdx: cam);
            ch.TryWrite(Drafts.Flag(src, 200 + cam, (uint)cam + 1));
            engine.ProcessAvailable();
            Assert.Equal(1, engine.Current.OwnEntryId);
        }
    }

    // ================================================================ continuity of ExtractorSeq (05 §7.1)

    [Fact]
    public void A_jump_without_a_marker_becomes_an_ExtractorSeqJump_gap_before_the_draft()
    {
        var sink = new SinkRecorder();
        var ch = new ScriptedChannel();
        using var engine = new HistoryEngine(ch, Options(sink));
        var src = Drafts.Src(1);
        ch.Add(Drafts.Session(src, 100, 5001), 1);
        ch.Add(Drafts.Flag(src, 110, 1), 2);
        ch.Add(Drafts.Flag(src, 130, 2), 5);                       // 3 and 4 missing, no marker
        ch.Add(Drafts.Overflow(src, 131, 133, from: 6, to: 8), 8);  // a proper marker: From = expected
        ch.Add(Drafts.Flag(src, 140, 3), 9);
        ch.Add(Drafts.Overflow(src, 150, 151, from: 12, to: 14), 14); // marker, but 10 and 11 missing before it
        ch.Add(Drafts.Flag(src, 141, 4), 3);                       // backwards: a regression, no gap
        ch.Add(Drafts.Flag(src, 160, 5), 15);                      // continues after the marker 12…14: no gap
        engine.ProcessAvailable();

        var applied = sink.All;
        var gaps = applied.Where(a => a.Kind == RaceEventKind.TelemetryGapDetected).ToList();
        Assert.Equal(4, gaps.Count);
        Assert.Equal((GapReason.ExtractorSeqJump, 3u, 4u, 2ul), (gaps[0].GapReason, gaps[0].FromSeq, gaps[0].ToSeq, gaps[0].Dropped));
        Assert.Equal((GapReason.ChannelOverflow, 6u, 8u, 3ul), (gaps[1].GapReason, gaps[1].FromSeq, gaps[1].ToSeq, gaps[1].Dropped));
        Assert.Equal((GapReason.ExtractorSeqJump, 10u, 11u, 2ul), (gaps[2].GapReason, gaps[2].FromSeq, gaps[2].ToSeq, gaps[2].Dropped));
        Assert.Equal((GapReason.ChannelOverflow, 12u, 14u, 3ul), (gaps[3].GapReason, gaps[3].FromSeq, gaps[3].ToSeq, gaps[3].Dropped));

        // Order: each jump gap right before the draft that revealed it.
        int jump1 = applied.IndexOf(gaps[0]);
        Assert.Equal(2u, applied[jump1 + 1].FlagId);
        int jump2 = applied.IndexOf(gaps[2]);
        Assert.Equal(gaps[3], applied[jump2 + 1]);
        // Bounds by session time: from the last draft seen (110) to the revealing draft (130).
        var g0 = engine.Current.Gaps.Single(g => g.Reason == GapReason.ExtractorSeqJump && g.FromExtractorSeq == 3);
        Assert.Equal((110.0, 130.0), (g0.From, g0.To));

        Assert.Equal(2, engine.Diagnostics.ExtractorSeqJumps);
        Assert.Equal(1, engine.Diagnostics.ExtractorSeqRegressions);
        Assert.Contains(applied, a => a.FlagId == 4); // the regressed draft is still applied (natural keys decide)
        Assert.Contains(applied, a => a.FlagId == 5);
        SinkRecorder.AssertSeqContinuous(applied, engine.Current.LastSeq);
    }

    // ================================================================ SC-16 with the thread

    [Fact]
    public void SC_16_ring_of_16_with_a_slow_reader_every_loss_is_closed_by_a_marker_with_exact_bounds()
    {
        const uint N = 3000;
        var sink = new SinkRecorder();
        using var ch = new RaceEventChannel(16);
        using var engine = new HistoryEngine(ch, Options(sink));
        // Artificial reader delay (12 §4 SC-16).
        engine.BeforeDraft = d =>
        {
            if (FlagIdOf(d) % 32 == 0) Thread.Sleep(1);
        };
        engine.Start();

        var src = Drafts.Src(1);
        ch.BeginGeneration(1); // gaps carry the channel's generation, which the writer sets (TEL-04)
        Assert.True(ch.TryWrite(Drafts.Session(src, 0, 5001))); // ExtractorSeq 1 → flag i has ExtractorSeq i + 1
        int written = 0;
        for (uint i = 1; i <= N; i++)
            if (ch.TryWrite(Drafts.Flag(src, i, i))) written++;
        ch.Complete();

        Func<(ulong applied, ulong inGaps)> account = () =>
        {
            var all = sink.All;
            ulong applied = (ulong)all.Count(a => a.Kind == RaceEventKind.RaceFlagChanged);
            ulong inGaps = 0;
            foreach (var g in all.Where(a => a.Kind == RaceEventKind.TelemetryGapDetected)) inGaps += g.Dropped;
            return (applied, inGaps);
        };
        Until(() => { var (a, g) = account(); return a + g == N; }, "every draft applied or inside a gap");

        Assert.True(ch.DroppedTotal > 0, "the scenario must overflow");
        Assert.Equal((ulong)written, account().applied);
        var all = sink.All;
        var seen = new int[N + 2];
        foreach (var a in all)
        {
            if (a.Kind == RaceEventKind.RaceFlagChanged) seen[a.FlagId + 1]++;
            if (a.Kind != RaceEventKind.TelemetryGapDetected) continue;
            Assert.Equal(GapReason.ChannelOverflow, a.GapReason); // never an unexplained jump
            Assert.Equal((ulong)(a.ToSeq - a.FromSeq) + 1, a.Dropped);
            for (uint s = a.FromSeq; s <= a.ToSeq; s++) seen[s]++;
        }
        for (uint s = 2; s <= N + 1; s++) Assert.True(seen[s] == 1, "ExtractorSeq " + s + " accounted " + seen[s] + " times");
        Assert.Equal(0, engine.Diagnostics.ExtractorSeqJumps);
        Assert.Equal(ch.DroppedTotal, (ulong)account().inGaps);
        SinkRecorder.AssertSeqContinuous(all, engine.Current.LastSeq);
    }

    // ================================================================ SC-23 at history-thread level (05 §7.5)

    [Fact]
    public void SC_23_frame_buffer_overflow_is_one_gap_before_the_next_event()
    {
        var sink = new SinkRecorder();
        using var ch = new RaceEventChannel(16);
        using var engine = new HistoryEngine(ch, Options(sink));
        var src = Drafts.Src(1);
        ch.BeginGeneration(1);
        ch.TryWrite(Drafts.Session(src, 0, 5001));   // 1
        ch.TryWrite(Drafts.Flag(src, 9, 1));         // 2
        ch.AccountDropped(5, 10, 12);                // 3…7: lost inside the frame buffer
        ch.TryWrite(Drafts.Flag(src, 13, 2));        // 8
        engine.ProcessAvailable();

        var applied = sink.All;
        Assert.Equal(new[] { RaceEventKind.RaceSessionStarted, RaceEventKind.RaceFlagChanged, RaceEventKind.TelemetryGapDetected, RaceEventKind.RaceFlagChanged },
            applied.Select(a => a.Kind).ToArray());
        Assert.Equal((GapReason.ChannelOverflow, 3u, 7u, 5ul), (applied[2].GapReason, applied[2].FromSeq, applied[2].ToSeq, applied[2].Dropped));
        var gap = Assert.Single(engine.Current.Gaps);
        Assert.Equal((10.0, 12.0), (gap.From, gap.To));
    }

    [Fact]
    public void SC_23_channel_full_at_Complete_the_final_gap_is_applied_after_the_ring()
    {
        var sink = new SinkRecorder();
        using var ch = new RaceEventChannel(16);
        using var engine = new HistoryEngine(ch, Options(sink));
        var src = Drafts.Src(1);
        ch.BeginGeneration(1);
        Assert.True(ch.TryWrite(Drafts.Session(src, 0, 5001)));                    // 1
        for (uint i = 1; i <= 15; i++) Assert.True(ch.TryWrite(Drafts.Flag(src, i, i))); // 2…16: ring full
        for (uint i = 16; i <= 18; i++) Assert.False(ch.TryWrite(Drafts.Flag(src, i, i))); // 17…19 lost
        ch.Complete();
        engine.ProcessAvailable();

        var applied = sink.All;
        Assert.Equal(17, applied.Count);
        var last = applied[^1];
        Assert.Equal((RaceEventKind.TelemetryGapDetected, GapReason.ChannelOverflow, 17u, 19u, 3ul),
            (last.Kind, last.GapReason, last.FromSeq, last.ToSeq, last.Dropped));
        Assert.Equal(1, engine.Diagnostics.FinalGapsApplied);
        Assert.Equal(0, engine.Diagnostics.ExtractorSeqJumps);
        var gap = Assert.Single(engine.Current.Gaps);
        Assert.Equal((16.0, 18.0), (gap.From, gap.To));
        engine.Dispose();
        Assert.Equal(TimelineStatus.Active, engine.Current.Timeline.Status); // applied, not Incomplete
    }

    [Fact]
    public void SC_23_generation_change_closes_the_gap_in_the_old_generation_before_any_new_event()
    {
        var sink = new SinkRecorder();
        using var ch = new RaceEventChannel(16);
        using var engine = new HistoryEngine(ch, Options(sink));
        var g1 = Drafts.Src(1);
        ch.BeginGeneration(1);
        ch.TryWrite(Drafts.Session(g1, 0, 5001));                         // 1
        for (uint i = 1; i <= 15; i++) ch.TryWrite(Drafts.Flag(g1, i, i)); // 2…16
        ch.TryWrite(Drafts.Flag(g1, 16, 16));                             // 17 lost
        ch.TryWrite(Drafts.Flag(g1, 17, 17));                             // 18 lost
        ch.BeginGeneration(2);
        engine.ProcessAvailable();                                        // reads the 16, ring empty
        var g2 = Drafts.Src(2);
        // DL-031 (а), DL-042: the second generation carries another race (5002); the same race
        // after a generation change continues its line, which HIST-06 checks separately.
        Assert.True(ch.TryWrite(Drafts.Session(g2, 500, 5002)));          // marker of gen 1 first, then 19
        ch.TryWrite(Drafts.Flag(g2, 510, 100));                           // 20
        engine.ProcessAvailable();

        var tls = engine.Timelines;
        Assert.Equal(2, tls.Length);
        var old = sink.Of(tls[0].Timeline.TimelineId);
        Assert.Equal(RaceEventKind.TelemetryGapDetected, old[^2].Kind);
        Assert.Equal((GapReason.ChannelOverflow, 17u, 18u, 2ul), (old[^2].GapReason, old[^2].FromSeq, old[^2].ToSeq, old[^2].Dropped));
        Assert.Equal(RaceEventKind.RaceSessionEnded, old[^1].Kind);
        Assert.Equal(1, Assert.Single(tls[0].Gaps).SourceGeneration);
        Assert.Empty(tls[1].Gaps);
        Assert.Equal(new uint[] { 100 }, sink.Of(tls[1].Timeline.TimelineId).Where(a => a.Kind == RaceEventKind.RaceFlagChanged).Select(a => a.FlagId).ToArray());
        Assert.Equal(0, engine.Diagnostics.ExtractorSeqJumps);
    }

    [Fact]
    public void SC_23_race_end_after_overflow_gap_comes_first_and_the_end_is_marked_partial()
    {
        var sink = new SinkRecorder();
        using var ch = new RaceEventChannel(16);
        using var engine = new HistoryEngine(ch, Options(sink));
        var src = Drafts.Src(1);
        ch.BeginGeneration(1);
        ch.TryWrite(Drafts.Session(src, 0, 5001));                        // 1
        ch.TryWrite(Drafts.Entry(src, 0, 1001, 3));                       // 2
        for (uint i = 1; i <= 14; i++) ch.TryWrite(Drafts.Flag(src, i, i)); // 3…16
        for (uint i = 15; i <= 18; i++) ch.TryWrite(Drafts.Flag(src, i, i)); // 17…20 lost
        engine.ProcessAvailable();
        Assert.True(ch.TryWrite(Drafts.Ended(src, 500, 5001, SessionEndReason.Checkered))); // marker, then 21
        engine.ProcessAvailable();

        var applied = sink.All;
        Assert.Equal(RaceEventKind.TelemetryGapDetected, applied[^2].Kind);
        Assert.Equal((17u, 20u, 4ul), (applied[^2].FromSeq, applied[^2].ToSeq, applied[^2].Dropped));
        Assert.Equal(RaceEventKind.RaceSessionEnded, applied[^1].Kind);
        var entry = engine.Current.Entries.Single();
        Assert.True((entry.Coverage.Flags & CoverageFlags.PartialEnd) != 0);
    }

    [Fact]
    public void SC_23_Dispose_applies_the_pending_gap_when_the_channel_was_not_completed()
    {
        var sink = new SinkRecorder();
        using var ch = new RaceEventChannel(16);
        var engine = new HistoryEngine(ch, Options(sink));
        var src = Drafts.Src(1);
        ch.BeginGeneration(1);
        ch.TryWrite(Drafts.Session(src, 0, 5001));                         // 1
        for (uint i = 1; i <= 15; i++) ch.TryWrite(Drafts.Flag(src, i, i));  // 2…16
        for (uint i = 16; i <= 18; i++) ch.TryWrite(Drafts.Flag(src, i, i)); // 17…19 lost
        engine.Dispose(); // the writer has stopped; no Complete

        var last = sink.All[^1];
        Assert.Equal((RaceEventKind.TelemetryGapDetected, 17u, 19u, 3ul), (last.Kind, last.FromSeq, last.ToSeq, last.Dropped));
        Assert.Equal(17, engine.Current.LastSeq);
        Assert.Equal(TimelineStatus.Active, engine.Current.Timeline.Status);
        Assert.Equal(1, engine.Diagnostics.FinalGapsApplied);
    }

    [Fact]
    public void SC_23_Dispose_over_budget_publishes_Incomplete_and_keeps_every_applied_event()
    {
        using var ch = new RaceEventChannel();
        using var gate = new ManualResetEventSlim(false);
        using var entered = new ManualResetEventSlim(false);
        var engine = new HistoryEngine(ch, Options() with { DisposeBudget = TimeSpan.FromMilliseconds(200) });
        engine.BeforeDraft = d =>
        {
            if (FlagIdOf(d) != 5) return;
            entered.Set();
            gate.Wait(); // the thread hangs in the middle of a batch
        };
        var src = Drafts.Src(1);
        ch.TryWrite(Drafts.Session(src, 0, 5001));
        engine.Start();
        Until(() => engine.Current.LastSeq == 1, "the session published");
        for (uint i = 1; i <= 10; i++) ch.TryWrite(Drafts.Flag(src, i, i));
        Assert.True(entered.Wait(Patience));
        // Accepted while the thread hangs: the final pass will not reach them.
        for (int i = 0; i < 3; i++) Assert.True(engine.TryEnqueue(new SetWatch(0, true)));

        var sw = Stopwatch.StartNew();
        engine.Dispose();
        sw.Stop();
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), "Dispose must respect its budget");

        var st = engine.Current;
        Assert.Equal(TimelineStatus.Incomplete, st.Timeline.Status);
        Assert.Equal(IncompleteReason.FlushBudgetExceeded, st.Timeline.IncompleteReason);
        Assert.Equal(5, st.LastSeq); // session + flags 1…4: applied before the hang, not lost
        // Both published views agree (05 §7.5): the timeline list holds the same Incomplete state.
        Assert.Same(st, Assert.Single(engine.Timelines));
        Assert.Equal(3, engine.Diagnostics.CommandsLostAtShutdown);
        Assert.False(engine.TryEnqueue(new SetWatch(0, true)));

        gate.Set();
        Until(() => !engine.IsRunning, "the abandoned thread ends");
        Assert.Equal(TimelineStatus.Incomplete, engine.Current.Timeline.Status); // later publications are ignored
        Assert.Same(engine.Current, Assert.Single(engine.Timelines));
    }

    [Fact]
    public void SC_23_a_failure_in_the_final_pass_publishes_Incomplete_HistoryThreadFault()
    {
        using var ch = new RaceEventChannel(64);
        var faults = new List<Exception>();
        var engine = new HistoryEngine(ch, Options(onFault: (_, ex) => faults.Add(ex)));
        engine.BeforeDraft = d =>
        {
            if (FlagIdOf(d) == 2) throw new InvalidOperationException("injected in the final pass");
        };
        var src = Drafts.Src(1);
        ch.TryWrite(Drafts.Session(src, 0, 5001));
        ch.TryWrite(Drafts.Flag(src, 1, 1));
        engine.ProcessAvailable();
        ch.TryWrite(Drafts.Flag(src, 2, 2));
        engine.Dispose();

        Assert.Single(faults);
        Assert.Equal(TimelineStatus.Incomplete, engine.Current.Timeline.Status);
        Assert.Equal(IncompleteReason.HistoryThreadFault, engine.Current.Timeline.IncompleteReason);
        Assert.Equal(2, engine.Current.LastSeq);
        Assert.Same(engine.Current, Assert.Single(engine.Timelines)); // the list agrees with Current
    }

    [Fact]
    public void Incomplete_marks_every_timeline_still_active_and_leaves_closed_ones()
    {
        using var ch = new RaceEventChannel(64);
        var engine = new HistoryEngine(ch, Options());
        engine.BeforeDraft = d =>
        {
            if (FlagIdOf(d) == 99) throw new InvalidOperationException("injected in the final pass");
        };
        var live = Drafts.Src(1);
        ch.TryWrite(Drafts.Session(live, 0, 5001));
        ch.TryWrite(Drafts.Session(live, 50, 5002));                     // another race: the first timeline is closed
        ch.TryWrite(Drafts.Flag(live, 60, 1));
        ch.TryWrite(Drafts.Flag(Drafts.Src(1, replay: ReplayMode.Replay), 30, 2)); // IracingReplay timeline, active
        engine.ProcessAvailable();
        Assert.Equal(3, engine.Timelines.Length);
        ch.TryWrite(Drafts.Flag(live, 70, 99));
        engine.Dispose();

        var tls = engine.Timelines;
        Assert.Equal(3, tls.Length);
        Assert.Equal((TimelineStatus.Closed, IncompleteReason.None), (tls[0].Timeline.Status, tls[0].Timeline.IncompleteReason));
        Assert.Equal((TimelineStatus.Incomplete, IncompleteReason.HistoryThreadFault), (tls[1].Timeline.Status, tls[1].Timeline.IncompleteReason));
        Assert.Equal((TimelineStatus.Incomplete, IncompleteReason.HistoryThreadFault), (tls[2].Timeline.Status, tls[2].Timeline.IncompleteReason));
        Assert.Same(engine.Current, tls[1]);
        Assert.Equal(RaceKey.LiveOnline(5002, 2), engine.Current.Timeline.RaceKey);
    }

    // ================================================================ fault injection (05 §13, AC-M-17)

    [Fact]
    public void Fault_in_the_history_thread_is_logged_shown_as_stopped_and_restarted_with_a_gap()
    {
        var sink = new SinkRecorder();
        var faults = new List<(string Message, Exception Ex)>();
        bool sawStopped = false;
        using var ch = new RaceEventChannel();
        using var engine = new HistoryEngine(ch, Options(sink, (m, ex) => { lock (faults) faults.Add((m, ex)); }));
        int thrown = 0;
        engine.BeforeDraft = d =>
        {
            if (FlagIdOf(d) == 7 && Interlocked.Exchange(ref thrown, 1) == 0) throw new InvalidOperationException("injected fault");
        };
        engine.VersionChanged += _ =>
        {
            if (engine.Current.Runtime.Stopped) Volatile.Write(ref sawStopped, true);
        };

        var src = Drafts.Src(1);
        ch.TryWrite(Drafts.Session(src, 0, 5001));                         // ExtractorSeq 1
        for (uint i = 1; i <= 10; i++) ch.TryWrite(Drafts.Flag(src, i, i));  // flag i = ExtractorSeq i + 1
        engine.Start();
        Until(() => engine.Diagnostics.Restarts == 1, "restart after the fault");

        // Telemetry never waits on the history (05 §1 p.3): writing goes on, and the next event lands after the gap.
        Assert.True(ch.TryWrite(Drafts.Flag(src, 11, 11)));
        Until(() => sink.All.Any(a => a.FlagId == 11), "flag 11 applied after the restart");

        Assert.True(engine.IsRunning);
        lock (faults)
        {
            var f = Assert.Single(faults);
            Assert.Equal("injected fault", f.Ex.Message);
        }
        Assert.True(Volatile.Read(ref sawStopped), "«история остановлена» must be published");
        Assert.False(engine.Current.Runtime.Stopped);
        Assert.Equal(1, engine.Diagnostics.Faults);
        Assert.Equal(4, engine.Diagnostics.DiscardedOnFault);

        var flags = sink.All.Where(a => a.Kind == RaceEventKind.RaceFlagChanged).Select(a => a.FlagId).ToArray();
        Assert.Equal(new uint[] { 1, 2, 3, 4, 5, 6, 11 }, flags);
        var gap = Assert.Single(engine.Current.Gaps);
        Assert.Equal((GapReason.HistoryRestart, 6.0, 11.0, 4ul, 8u, 11u),
            (gap.Reason, gap.From, gap.To, gap.Dropped, gap.FromExtractorSeq, gap.ToExtractorSeq));
        var applied = sink.All;
        Assert.Equal(RaceEventKind.TelemetryGapDetected, applied[^2].Kind); // the gap right before flag 11
        Assert.Equal(0, engine.Diagnostics.ExtractorSeqJumps);              // the discarded drafts are not a second gap
        SinkRecorder.AssertSeqContinuous(applied, engine.Current.LastSeq);
    }

    /// <summary>
    /// Script for the completion faults: generation 1 delivers the session (ExtractorSeq 1, t 0) and flag 1 (2, t 10), then
    /// loses 3…4 (t 11…12); generation 2 begins while the ring is full and loses 5…7; Complete. The channel hands over two
    /// final gaps (05 §7.1: several only after a generation change at a full ring).
    /// </summary>
    private static ScriptedChannel CompletedWithTwoFinalGaps()
    {
        var ch = new ScriptedChannel();
        ch.Add(Drafts.Session(Drafts.Src(1), 0, 5001), 1);
        ch.Add(Drafts.Flag(Drafts.Src(1), 10, 1), 2);
        ch.CompleteWith(new AccumulatedGap(3, 4, 11, 12, 2, 1), new AccumulatedGap(5, 7, 13, 14, 3, 2));
        return ch;
    }

    [Fact]
    public void A_fault_while_taking_the_final_gaps_repeats_the_completion_and_loses_nothing()
    {
        var sink = new SinkRecorder();
        var ch = CompletedWithTwoFinalGaps();
        ch.ThrowOnTakeCall = 1; // the very first TryTakeFinalGap fails: nothing was taken yet
        using var engine = new HistoryEngine(ch, Options(sink));
        engine.ProcessAvailable(); // fault inside the completion block, restart
        engine.ProcessAvailable(); // the block runs again

        Assert.Equal((1L, 1L), (engine.Diagnostics.Faults, engine.Diagnostics.Restarts));
        var overflow = Assert.Single(engine.Current.Gaps, g => g.Reason == GapReason.ChannelOverflow);
        Assert.Equal((3u, 4u, 2ul, 1L), (overflow.FromExtractorSeq, overflow.ToExtractorSeq, overflow.Dropped, overflow.SourceGeneration));
        Assert.Equal(1, engine.Diagnostics.FinalGapsApplied);
        // Generation 2 left no trace (no timeline, no event): its gap has no space and is counted, not put into Live.
        Assert.Equal((1L, 3ul), (engine.Diagnostics.FinalGapsUnplaced, engine.Diagnostics.FinalGapsUnplacedDropped));
        Assert.Equal(0, engine.Diagnostics.Router.Waiting);
        // The restart itself is visible: from the last time seen (10) to the next event, the overflow marker at 11.
        var restart = Assert.Single(engine.Current.Gaps, g => g.Reason == GapReason.HistoryRestart);
        Assert.Equal((10.0, 11.0, 0ul), (restart.From, restart.To, restart.Dropped));
        Assert.Equal(0, engine.Diagnostics.ExtractorSeqJumps);
        SinkRecorder.AssertSeqContinuous(sink.All, engine.Current.LastSeq);
    }

    [Fact]
    public void A_fault_while_applying_a_final_gap_puts_its_losses_into_the_restart_gap()
    {
        var sink = new SinkRecorder();
        var ch = CompletedWithTwoFinalGaps();
        using var engine = new HistoryEngine(ch, Options(sink));
        int thrown = 0;
        engine.BeforeDraft = d =>
        {
            if (d.Kind == RaceEventKind.TelemetryGapDetected && Interlocked.Exchange(ref thrown, 1) == 0)
                throw new InvalidOperationException("injected while applying the final gap");
        };
        engine.ProcessAvailable(); // the gap 3…4 was taken from the channel, then the fault
        engine.ProcessAvailable(); // completion again: the gap of generation 2, then the end of the stream

        Assert.Equal(1, engine.Diagnostics.Faults);
        Assert.DoesNotContain(engine.Current.Gaps, g => g.Reason == GapReason.ChannelOverflow);
        var restart = Assert.Single(engine.Current.Gaps, g => g.Reason == GapReason.HistoryRestart);
        Assert.Equal((10.0, 2ul, 3u, 4u, 1L), (restart.From, restart.Dropped, restart.FromExtractorSeq, restart.ToExtractorSeq, restart.SourceGeneration));
        Assert.True(double.IsNaN(restart.To)); // nothing came after it: end unknown
        Assert.Equal(1, engine.Diagnostics.OpenGapsClosedAtEnd);
        Assert.Equal((1L, 3ul), (engine.Diagnostics.FinalGapsUnplaced, engine.Diagnostics.FinalGapsUnplacedDropped));
        SinkRecorder.AssertSeqContinuous(sink.All, engine.Current.LastSeq);
    }

    [Fact]
    public void A_final_gap_of_a_generation_without_a_timeline_stays_in_its_own_space()
    {
        // Simulation, generation 3: events wait for a RaceSessionStarted that was lost; the final gap joins them in
        // Simulation (05 §9.1), never the Live queue.
        var ch = new ScriptedChannel();
        var sim = Drafts.Src(3, HistorySpace.Simulation);
        ch.Add(Drafts.Flag(sim, 20, 1, sessionNum: 1), 1);
        ch.Add(Drafts.Flag(sim, 21, 2, sessionNum: 1), 2);
        ch.CompleteWith(new AccumulatedGap(3, 9, 22, 30, 7, 3));
        using var engine = new HistoryEngine(ch, Options());
        engine.ProcessAvailable();

        Assert.Equal(1, engine.Diagnostics.FinalGapsApplied);
        Assert.Equal(0, engine.Diagnostics.FinalGapsUnplaced);
        Assert.Equal(3, engine.Diagnostics.Router.Waiting); // 2 flags + the gap, all in Simulation
        Assert.Empty(engine.Timelines);
    }

    [Fact]
    public void A_fault_on_a_final_gap_that_no_timeline_can_carry_is_counted_not_lost()
    {
        // Same script as above, but applying the final gap (ExtractorSeq 3…9, 7 lost) fails. It is already taken from the
        // channel and generation 3 has no open timeline for a HistoryRestart gap: it must still be counted (05 §7.4).
        var ch = new ScriptedChannel();
        var sim = Drafts.Src(3, HistorySpace.Simulation);
        ch.Add(Drafts.Flag(sim, 20, 1, sessionNum: 1), 1);
        ch.Add(Drafts.Flag(sim, 21, 2, sessionNum: 1), 2);
        ch.CompleteWith(new AccumulatedGap(3, 9, 22, 30, 7, 3));
        using var engine = new HistoryEngine(ch, Options());
        int thrown = 0;
        engine.BeforeDraft = d =>
        {
            if (d.Kind == RaceEventKind.TelemetryGapDetected && Interlocked.Exchange(ref thrown, 1) == 0)
                throw new InvalidOperationException("injected while applying the final gap");
        };
        engine.ProcessAvailable(); // fault on the gap
        engine.ProcessAvailable(); // completion again: the channel has no final gap left

        Assert.Equal((1L, 1L), (engine.Diagnostics.Faults, engine.Diagnostics.Restarts));
        Assert.Equal(0, engine.Diagnostics.FinalGapsApplied);
        Assert.Equal((1L, 7ul), (engine.Diagnostics.FinalGapsUnplaced, engine.Diagnostics.FinalGapsUnplacedDropped));
        Assert.Equal(2, engine.Diagnostics.Router.Waiting); // the 2 flags still wait in Simulation
        Assert.Empty(engine.Timelines);
    }

    // ================================================================ Seq after reconnection; restored timeline

    [Fact]
    public void Seq_has_no_holes_and_is_not_reused_after_a_reconnect()
    {
        var sink = new SinkRecorder();
        using var ch = new RaceEventChannel(64);
        using var engine = new HistoryEngine(ch, Options(sink));
        var c1 = Drafts.Src(1, connection: 1);
        ch.TryWrite(Drafts.Session(c1, 0, 5001));
        ch.TryWrite(Drafts.Entry(c1, 0, 1001, 3));
        for (int lap = 1; lap <= 3; lap++) ch.TryWrite(Drafts.Lap(c1, 100 * lap, 3, lap));
        engine.ProcessAvailable();
        var c2 = Drafts.Src(1, connection: 2);
        ch.TryWrite(Drafts.Gap(c2, GapReason.Reconnect, 300, 360));
        ch.TryWrite(Drafts.Session(c2, 360, 5001));    // duplicate
        ch.TryWrite(Drafts.Entry(c2, 360, 1001, 3));   // duplicate
        ch.TryWrite(Drafts.Lap(c2, 300, 3, 3));        // duplicate after reconciliation
        ch.TryWrite(Drafts.Lap(c2, 400, 3, 4));
        engine.ProcessAvailable();

        var tl = Assert.Single(engine.Timelines);
        Assert.Equal(7, tl.LastSeq); // session, entry, laps 1–3, gap, lap 4
        Assert.Equal(new long[] { 1, 2, 3, 4, 5, 6, 7 }, sink.All.Select(a => a.Seq).ToArray());
        Assert.Equal(3, tl.Counters.DuplicatesSkipped);
    }

    [Fact]
    public void RestoreTimeline_through_the_engine_continues_the_same_race()
    {
        // The state HIST-06 would fold from the journal (built here by a router; no IO).
        var a = new TimelineRouter(null, Ids.Sequential(50));
        a.Route(Drafts.Session(Drafts.Src(1), 1000, 5001));
        a.Route(Drafts.Flag(Drafts.Src(1), 1100, 1));
        var restored = a.Primary!;

        var sink = new SinkRecorder();
        using var ch = new RaceEventChannel(64);
        using var engine = new HistoryEngine(ch, Options(sink));
        engine.RestoreTimeline(restored);
        engine.ProcessAvailable();
        Assert.Equal(TimelineStatus.Recovered, engine.Current.Timeline.Status);
        Assert.Equal(restored.Timeline.TimelineId, engine.Current.Timeline.TimelineId);

        ch.TryWrite(Drafts.Session(Drafts.Src(1), 26310, 5001));
        ch.TryWrite(Drafts.Flag(Drafts.Src(1), 26400, 2));
        engine.ProcessAvailable();
        var st = engine.Current;
        Assert.Equal(restored.Timeline.TimelineId, st.Timeline.TimelineId);
        Assert.Equal(TimelineStatus.Active, st.Timeline.Status);
        Assert.Equal(new long[] { 3, 4 }, sink.All.Select(x => x.Seq).ToArray()); // ProcessRestart, flag 2
        Assert.Equal((GapReason.ProcessRestart, 1100.0, 26310.0), (st.Gaps[0].Reason, st.Gaps[0].From, st.Gaps[0].To));

        engine.RequestCloseTimeline(st.Timeline.TimelineId);
        engine.ProcessAvailable();
        Assert.Equal(TimelineStatus.Closed, engine.Current.Timeline.Status);
    }

    [Fact]
    public void RestoreTimeline_queued_before_the_channel_is_read_wins_and_a_late_one_is_refused()
    {
        var a = new TimelineRouter(null, Ids.Sequential(50));
        a.Route(Drafts.Session(Drafts.Src(1), 1000, 5001));
        var restored = a.Primary!;

        // Precondition kept: the restore is queued before the session start is read — the same round takes control
        // requests first, so the restored timeline continues.
        using (var ch = new RaceEventChannel(64))
        using (var engine = new HistoryEngine(ch, Options()))
        {
            ch.TryWrite(Drafts.Session(Drafts.Src(1), 26310, 5001));
            engine.RestoreTimeline(restored);
            engine.ProcessAvailable();
            Assert.Equal(restored.Timeline.TimelineId, Assert.Single(engine.Timelines).Timeline.TimelineId);
            Assert.Equal(0, engine.Diagnostics.Router.RestoresRefused);
        }

        // Precondition broken: the race is already followed — refused and counted, never merged.
        using (var ch = new RaceEventChannel(64))
        using (var engine = new HistoryEngine(ch, Options()))
        {
            ch.TryWrite(Drafts.Session(Drafts.Src(1), 26310, 5001));
            engine.ProcessAvailable();
            engine.RestoreTimeline(restored);
            engine.ProcessAvailable();
            Assert.NotEqual(restored.Timeline.TimelineId, Assert.Single(engine.Timelines).Timeline.TimelineId);
            Assert.Equal(1, engine.Diagnostics.Router.RestoresRefused);
        }
    }

    // ================================================================ helpers

    private sealed class SampleSlot : ILiveRaceSampleView
    {
        private LiveRaceSample? _current;
        public LiveRaceSample? Current
        {
            get => Volatile.Read(ref _current);
            set => Volatile.Write(ref _current, value);
        }
    }

    /// <summary>
    /// A channel that delivers exactly the drafts the test gives it, with the given ExtractorSeq, and never signals
    /// <see cref="DataAvailable"/> (to prove the bounded wait, and to forge writer bugs for the continuity check).
    /// </summary>
    private sealed class ScriptedChannel : IRaceEventChannel
    {
        private readonly object _gate = new();
        private readonly Queue<RaceEventDraft> _queue = new();
        private readonly ManualResetEvent _never = new(false);
        public int DrainCalls;

        public void Add(RaceEventDraft draft, uint extractorSeq)
        {
            draft.Header = draft.Header with { ExtractorSeq = extractorSeq };
            lock (_gate) _queue.Enqueue(draft);
        }

        public bool TryWrite(in RaceEventDraft draft) => throw new NotSupportedException();
        public void AccountDropped(int count, double fromSessionTime, double toSessionTime) => throw new NotSupportedException();
        public void BeginGeneration(long sourceGeneration) => throw new NotSupportedException();
        public void Complete() => throw new NotSupportedException();

        public int Drain(Span<RaceEventDraft> into)
        {
            Interlocked.Increment(ref DrainCalls);
            lock (_gate)
            {
                int n = 0;
                while (n < into.Length && _queue.Count > 0) into[n++] = _queue.Dequeue();
                return n;
            }
        }

        private readonly Queue<AccumulatedGap> _finalGaps = new();
        private bool _completed;
        private int _takeCalls;

        /// <summary>The TryTakeFinalGap call (1-based) that throws once (fault injection), 0 = never.</summary>
        public int ThrowOnTakeCall;

        /// <summary>Marks the channel completed with these final gaps, handed out one per call, oldest first (05 §7.1).</summary>
        public void CompleteWith(params AccumulatedGap[] finalGaps)
        {
            lock (_gate)
            {
                foreach (var g in finalGaps) _finalGaps.Enqueue(g);
                _completed = true;
            }
        }

        public bool TryTakeFinalGap(out AccumulatedGap gap)
        {
            lock (_gate)
            {
                if (++_takeCalls == ThrowOnTakeCall) throw new InvalidOperationException("injected in TryTakeFinalGap");
                if (_finalGaps.Count > 0)
                {
                    gap = _finalGaps.Dequeue();
                    return true;
                }
            }
            gap = default;
            return false;
        }

        public WaitHandle DataAvailable => _never;
        public ulong DroppedTotal => 0;
        public RaceEventChannelState State
        {
            get
            {
                lock (_gate) return new(1024, _queue.Count, 0, 0, 0, AccumulatedGap.Empty(0), _completed);
            }
        }
    }
}
