using System.Collections.Immutable;
using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.RaceControl.History;
using Xunit;

namespace ApexHUD.Tests.RaceControl.History;

/// <summary>
/// HIST-03: <see cref="TimelineRouter"/> — history spaces and timelines (05 §3.1, §3.3, §9; 06 §8.2 p.5–6, §14.4).
/// T-HIST-08, SC-19, SC-20, SC-21, SC-22 at router level. Oracles (12 §3): (в) invariants — every routed event lands in
/// exactly one timeline of its own space and generation, Seq is 1…n without holes — and (д) scenario parameters: the
/// times, ids and counts below are the literals of the event scripts, never values read back from the router.
/// All identities are synthetic.
/// </summary>
public class TimelineRouterTests
{
    // ================================================================ T-HIST-08: spaces and generations never mix

    [Fact]
    public void T_HIST_08_every_event_lands_only_in_a_timeline_of_its_own_space_and_generation()
    {
        var sink = new SinkRecorder();
        var router = new TimelineRouter(sink, Ids.Sequential());

        // Flag ids encode the expected space: 1xx Live, 2xx IracingReplay, 3xx FilePlayback, 4xx Simulation, 5xx Demo.
        var live = Drafts.Src(1);
        var replay = Drafts.Src(1, replay: ReplayMode.Replay);
        var liveEdge = Drafts.Src(1, replay: ReplayMode.LiveEdge);
        router.Route(Drafts.Session(live, 100, 5001));
        router.Route(Drafts.Entry(live, 100, 1001, 3));
        router.Route(Drafts.Flag(live, 110, 101));
        router.Route(Drafts.Flag(replay, 40, 201));
        router.Route(Drafts.Flag(liveEdge, 41, 202)); // TEL-02 until LV-01: the live edge is not live
        router.Route(Drafts.Flag(live, 300, 102));
        var playback = Drafts.Src(2, HistorySpace.FilePlayback);
        router.Route(Drafts.Session(playback, 10, 7001, sessionNum: 0));
        router.Route(Drafts.Flag(playback, 20, 301, sessionNum: 0));
        var sim = Drafts.Src(3, HistorySpace.Simulation);
        router.Route(Drafts.Session(sim, 0, 0, sessionNum: 1));
        router.Route(Drafts.Flag(sim, 5, 401, sessionNum: 1));
        var demo = Drafts.Src(4, HistorySpace.Demo);
        router.Route(Drafts.Flag(demo, 1, 501, sessionNum: 0)); // Demo needs no RaceSessionStarted
        router.Route(Drafts.Flag(demo, 2, 502, sessionNum: 0));

        var timelines = router.Timelines;
        Assert.Equal(5, timelines.Length);
        Assert.Equal(5, timelines.Select(t => t.Timeline.TimelineId).Distinct().Count());
        var bySpace = timelines.ToDictionary(t => t.Timeline.Space);
        Assert.Equal(new[] { HistorySpace.Live, HistorySpace.IracingReplay, HistorySpace.FilePlayback, HistorySpace.Simulation, HistorySpace.Demo },
            timelines.Select(t => t.Timeline.Space).ToArray());

        var expected = new Dictionary<HistorySpace, uint[]>
        {
            [HistorySpace.Live] = new uint[] { 101, 102 },
            [HistorySpace.IracingReplay] = new uint[] { 201, 202 },
            [HistorySpace.FilePlayback] = new uint[] { 301 },
            [HistorySpace.Simulation] = new uint[] { 401 },
            [HistorySpace.Demo] = new uint[] { 501, 502 },
        };
        foreach (var (space, ids) in expected)
        {
            var id = bySpace[space].Timeline.TimelineId;
            Assert.Equal(ids, sink.Of(id).Where(a => a.Kind == RaceEventKind.RaceFlagChanged).Select(a => a.FlagId).ToArray());
        }

        // Generations: 1 (Live + replay), 2, 3, 4 — each timeline holds its own generation; the older ones are closed.
        Assert.Equal(1, bySpace[HistorySpace.Live].Timeline.SourceGeneration);
        Assert.Equal(1, bySpace[HistorySpace.IracingReplay].Timeline.SourceGeneration);
        Assert.Equal(2, bySpace[HistorySpace.FilePlayback].Timeline.SourceGeneration);
        Assert.Equal(3, bySpace[HistorySpace.Simulation].Timeline.SourceGeneration);
        Assert.Equal(4, bySpace[HistorySpace.Demo].Timeline.SourceGeneration);
        foreach (var space in new[] { HistorySpace.Live, HistorySpace.IracingReplay, HistorySpace.FilePlayback, HistorySpace.Simulation })
            Assert.Equal(TimelineStatus.Closed, bySpace[space].Timeline.Status);
        Assert.Equal(TimelineStatus.Active, bySpace[HistorySpace.Demo].Timeline.Status);

        foreach (var t in timelines) SinkRecorder.AssertSeqContinuous(sink.Of(t.Timeline.TimelineId), t.LastSeq);
    }

    [Fact]
    public void T_HIST_08_new_generation_closes_the_old_timeline_even_for_the_same_race()
    {
        // DL-040 (06 §14.5, DL-027, DL-031 (а)): converted from HIST-03, the name kept for traceability. Contradicted and
        // changed: the same online race in the new generation (reliable match: same RaceKey, track, session type, time not
        // back) no longer opens a second timeline — the closed one continues after TelemetryGapDetected{SourceChanged}.
        // Kept: the old generation is closed first (RaceSessionEnded{SourceChanged} before any event of the new one), no event
        // of the new generation is folded before that, Seq has no holes.
        var sink = new SinkRecorder();
        var router = new TimelineRouter(sink, Ids.Sequential());
        router.Route(Drafts.Session(Drafts.Src(1), 100, 5001));
        router.Route(Drafts.Flag(Drafts.Src(1), 110, 1));
        router.Route(Drafts.Session(Drafts.Src(2), 120, 5001));
        router.Route(Drafts.Flag(Drafts.Src(2), 130, 2));

        var tl = Assert.Single(router.Timelines);
        Assert.Equal(RaceKey.LiveOnline(5001, 2), tl.Timeline.RaceKey);

        var all = sink.Of(tl.Timeline.TimelineId);
        Assert.Equal(new[]
            {
                RaceEventKind.RaceSessionStarted, RaceEventKind.RaceFlagChanged, RaceEventKind.RaceSessionEnded,
                RaceEventKind.TelemetryGapDetected, RaceEventKind.RaceFlagChanged,
            },
            all.Select(a => a.Kind).ToArray());
        Assert.Equal(SessionEndReason.SourceChanged, tl.Session!.EndReason);
        var gap = Assert.Single(tl.Gaps);
        Assert.Equal((GapReason.SourceChanged, 110.0, 120.0), (gap.Reason, gap.From, gap.To));
        Assert.Equal(TimelineStatus.Active, tl.Timeline.Status);
        Assert.Equal(2, tl.Timeline.SourceGeneration);
        Assert.Equal(new uint[] { 1, 2 }, all.Where(a => a.Kind == RaceEventKind.RaceFlagChanged).Select(a => a.FlagId).ToArray());
        Assert.Contains(sink.Changes, c => c.TimelineId == tl.Timeline.TimelineId && c.Change == TimelineChange.Resumed);
        SinkRecorder.AssertSeqContinuous(all, 5);
        Assert.Same(tl, router.Primary);
    }

    [Fact]
    public void Same_race_in_a_new_generation_with_time_going_back_opens_a_new_timeline_and_leaves_the_old_one()
    {
        // 06 §14.5, DL-028: SubSessionId equal but the session time went back (admin restart of the session) → no reliable match.
        var sink = new SinkRecorder();
        var router = new TimelineRouter(sink, Ids.Sequential());
        router.Route(Drafts.Session(Drafts.Src(1), 100, 5001));
        router.Route(Drafts.Flag(Drafts.Src(1), 110, 1));
        router.Route(Drafts.Session(Drafts.Src(2), 50, 5001));
        router.Route(Drafts.Flag(Drafts.Src(2), 60, 2));

        var tl = router.Timelines;
        Assert.Equal(2, tl.Length);
        var old = sink.Of(tl[0].Timeline.TimelineId);
        Assert.Equal(new[] { RaceEventKind.RaceSessionStarted, RaceEventKind.RaceFlagChanged, RaceEventKind.RaceSessionEnded },
            old.Select(a => a.Kind).ToArray());
        Assert.Equal(TimelineStatus.Closed, tl[0].Timeline.Status);
        Assert.Equal(3, tl[0].LastSeq);
        Assert.Equal(new uint[] { 2 }, sink.Of(tl[1].Timeline.TimelineId).Where(a => a.Kind == RaceEventKind.RaceFlagChanged).Select(a => a.FlagId).ToArray());
        Assert.Empty(tl[1].Gaps);
    }

    [Fact]
    public void A_gap_marker_of_the_old_generation_goes_to_the_old_timeline_before_it_is_closed()
    {
        // 05 §7.5: the channel writes the gap closed by BeginGeneration before any draft of the new generation.
        // HIST-06 (DL-040, DL-031 (а)): generation 2 is another race (5002) — the same race would now continue the old
        // timeline (see the next test); the expectations below are unchanged.
        var sink = new SinkRecorder();
        var router = new TimelineRouter(sink, Ids.Sequential());
        router.Route(Drafts.Session(Drafts.Src(1), 100, 5001));
        router.Route(Drafts.Flag(Drafts.Src(1), 110, 1));
        router.Route(Drafts.Overflow(Drafts.Src(1), 111, 115, from: 3, to: 7));
        router.Route(Drafts.Session(Drafts.Src(2), 120, 5002));

        var old = router.Timelines[0];
        var kinds = sink.Of(old.Timeline.TimelineId).Select(a => a.Kind).ToArray();
        Assert.Equal(new[] { RaceEventKind.RaceSessionStarted, RaceEventKind.RaceFlagChanged, RaceEventKind.TelemetryGapDetected, RaceEventKind.RaceSessionEnded }, kinds);
        var gap = Assert.Single(old.Gaps);
        Assert.Equal((GapReason.ChannelOverflow, 3u, 7u, 5ul, 1L), (gap.Reason, gap.FromExtractorSeq, gap.ToExtractorSeq, gap.Dropped, gap.SourceGeneration));
        Assert.Empty(router.Timelines[1].Gaps);

        // A marker of generation 1 that arrives after generation 2 began still goes to generation 1 (never mixed in).
        router.Route(Drafts.Overflow(Drafts.Src(1), 116, 117, from: 9, to: 10));
        Assert.Equal(2, router.Timelines[0].Gaps.Count);
        Assert.Empty(router.Timelines[1].Gaps);
        // A data draft of an older generation has no timeline: counted, not applied.
        router.Route(Drafts.Flag(Drafts.Src(1), 118, 3));
        Assert.Equal(1, router.Counters.Orphaned);
        Assert.DoesNotContain(sink.All, a => a.FlagId == 3);
    }

    [Fact]
    public void A_gap_marker_of_the_old_generation_goes_to_the_timeline_that_held_it_also_after_its_race_continued()
    {
        // 05 §7.5 with DL-031 (а): the same race continued the timeline in generation 2; a late marker of generation 1 still
        // goes to it (it held generation 1) — never lost, never into another race; a data draft of generation 1 is orphaned.
        var sink = new SinkRecorder();
        var router = new TimelineRouter(sink, Ids.Sequential());
        router.Route(Drafts.Session(Drafts.Src(1), 100, 5001));
        router.Route(Drafts.Flag(Drafts.Src(1), 110, 1));
        router.Route(Drafts.Overflow(Drafts.Src(1), 111, 115, from: 3, to: 7));
        router.Route(Drafts.Session(Drafts.Src(2), 120, 5001));
        router.Route(Drafts.Session(Drafts.Src(2), 121, 5002)); // another race in generation 2
        router.Route(Drafts.Overflow(Drafts.Src(1), 116, 117, from: 9, to: 10));
        router.Route(Drafts.Flag(Drafts.Src(1), 118, 3));

        var tl = router.Timelines;
        Assert.Equal(2, tl.Length);
        var first = sink.Of(tl[0].Timeline.TimelineId);
        Assert.Equal(new[]
            {
                RaceEventKind.RaceSessionStarted, RaceEventKind.RaceFlagChanged, RaceEventKind.TelemetryGapDetected,
                RaceEventKind.RaceSessionEnded, RaceEventKind.TelemetryGapDetected, RaceEventKind.TelemetryGapDetected,
            },
            first.Select(a => a.Kind).ToArray());
        Assert.Equal(new[] { GapReason.ChannelOverflow, GapReason.SourceChanged, GapReason.ChannelOverflow },
            first.Where(a => a.Kind == RaceEventKind.TelemetryGapDetected).Select(a => a.GapReason).ToArray());
        Assert.Equal((9u, 10u), (first[^1].FromSeq, first[^1].ToSeq));
        Assert.Empty(tl[1].Gaps);
        Assert.Equal(1, router.Counters.Orphaned);
        Assert.DoesNotContain(sink.All, a => a.FlagId == 3);
        SinkRecorder.AssertSeqContinuous(first, tl[0].LastSeq);
    }

    // ================================================================ SC-19: iRacing replay frames

    [Fact]
    public void SC_19_replay_frames_go_to_IracingReplay_and_the_live_timeline_gets_ReplayNotLive()
    {
        var sink = new SinkRecorder();
        var router = new TimelineRouter(sink, Ids.Sequential());
        var live = Drafts.Src(1);
        var replay = Drafts.Src(1, replay: ReplayMode.Replay, epoch: 1);
        router.Route(Drafts.Session(live, 1000, 5001));
        router.Route(Drafts.Entry(live, 1000, 1001, 3));
        router.Route(Drafts.Entry(live, 1000, 1002, 5));
        router.Route(Drafts.Flag(live, 1100, 1));
        router.Route(Drafts.Flag(live, 1200, 2));
        // The user watches a replay of earlier laps: replay session times are in the past.
        router.Route(Drafts.Flag(replay, 400, 3));
        router.Route(Drafts.Lap(replay, 450, carIdx: 3, lap: 4));
        router.Route(Drafts.Flag(replay, 500, 4));
        // Back to live.
        router.Route(Drafts.Flag(live, 1500, 5));

        var liveTl = router.CurrentOf(HistorySpace.Live)!;
        var replayTl = router.CurrentOf(HistorySpace.IracingReplay)!;
        Assert.Equal(RaceKey.LiveOnline(5001, 2), liveTl.Timeline.RaceKey);
        Assert.Equal(RaceKey.IracingReplay(5001, 2), replayTl.Timeline.RaceKey);

        // Live: no replay frame, and one ReplayNotLive gap from the last live event (1200) to the first live frame after (1500).
        var liveFlags = sink.Of(liveTl.Timeline.TimelineId).Where(a => a.Kind == RaceEventKind.RaceFlagChanged).Select(a => a.FlagId);
        Assert.Equal(new uint[] { 1, 2, 5 }, liveFlags.ToArray());
        var gap = Assert.Single(liveTl.Gaps);
        Assert.Equal((GapReason.ReplayNotLive, 1200.0, 1500.0), (gap.Reason, gap.From, gap.To));
        var liveKinds = sink.Of(liveTl.Timeline.TimelineId).Select(a => a.Kind).ToList();
        Assert.Equal(liveKinds.Count - 2, liveKinds.IndexOf(RaceEventKind.TelemetryGapDetected)); // right before flag 5
        Assert.Empty(liveTl.Entries[0].Laps);

        // Replay: its own timeline with the live session and slot holders, so the replay lap resolves to an entry.
        var replayFlags = sink.Of(replayTl.Timeline.TimelineId).Where(a => a.Kind == RaceEventKind.RaceFlagChanged).Select(a => a.FlagId);
        Assert.Equal(new uint[] { 3, 4 }, replayFlags.ToArray());
        Assert.Equal(2, replayTl.Entries.Length);
        var lap = Assert.Single(replayTl.Entries.Single(e => e.Identity.Key == EntryKey.Team(1001)).Laps);
        Assert.Equal(4, lap.LapNumber);
        Assert.Same(liveTl, router.Primary); // the window keeps the live race while a replay is watched
        SinkRecorder.AssertSeqContinuous(sink.Of(replayTl.Timeline.TimelineId), replayTl.LastSeq);
        SinkRecorder.AssertSeqContinuous(sink.Of(liveTl.Timeline.TimelineId), liveTl.LastSeq);
    }

    [Fact]
    public void SC_19_a_replay_jump_back_adds_nothing_twice_to_the_replay_timeline()
    {
        var router = new TimelineRouter(null, Ids.Sequential());
        var live = Drafts.Src(1);
        router.Route(Drafts.Session(live, 1000, 5001));
        router.Route(Drafts.Flag(Drafts.Src(1, replay: ReplayMode.Replay, epoch: 1), 400, 3));
        router.Route(Drafts.Flag(Drafts.Src(1, replay: ReplayMode.Replay, epoch: 1), 500, 4));
        // Jump back (epoch 2): frames up to 500 are already in the replay timeline.
        router.Route(Drafts.Flag(Drafts.Src(1, replay: ReplayMode.Replay, epoch: 2), 400, 3));
        router.Route(Drafts.Flag(Drafts.Src(1, replay: ReplayMode.Replay, epoch: 2), 500, 4));
        router.Route(Drafts.Flag(Drafts.Src(1, replay: ReplayMode.Replay, epoch: 2), 600, 6));

        var replayTl = router.CurrentOf(HistorySpace.IracingReplay)!;
        Assert.Equal(3, replayTl.FlagPeriods.Count); // 400, 500, 600
        Assert.Equal(2, router.Counters.SuppressedBelowHorizon);
        Assert.Equal(0, replayTl.Counters.DuplicatesSkipped);
    }

    // ================================================================ SC-20 / SC-21: own entry

    [Fact]
    public void SC_20_a_spectator_or_the_pace_car_is_never_assigned_automatically()
    {
        foreach (var (spectator, pace) in new[] { (true, false), (false, true) })
        {
            var router = new TimelineRouter(null, Ids.Sequential());
            var src = Drafts.Src(1);
            router.Route(Drafts.Session(src, 100, 5001));
            router.Route(Drafts.Entry(src, 100, 1001, 3));
            router.Route(Drafts.Entry(src, 100, 1007, 7, spectator: spectator, paceCar: pace));
            for (int i = 0; i < 3; i++) router.TryAutoAssignOwnEntry(Drafts.Sample(1, playerCarIdx: 7, cameraCarIdx: 3));
            Assert.Null(router.Primary!.OwnEntryId);
            Assert.Equal(OwnEntrySource.Unknown, router.Primary.OwnEntrySource);
        }
    }

    [Fact]
    public void SC_20_a_real_participant_in_PlayerCarIdx_is_assigned_once_with_source_Auto()
    {
        var sink = new SinkRecorder();
        var router = new TimelineRouter(sink, Ids.Sequential());
        var src = Drafts.Src(1);
        router.Route(Drafts.Session(src, 100, 5001));
        router.Route(Drafts.Entry(src, 100, 1001, 3));
        router.Route(Drafts.Entry(src, 100, 1002, 5));
        for (int i = 0; i < 5; i++) router.TryAutoAssignOwnEntry(Drafts.Sample(1, playerCarIdx: 5, cameraCarIdx: 3));

        Assert.Equal(1, router.Primary!.OwnEntryId); // team 1002 registered second → EntryId 1
        Assert.Equal(OwnEntrySource.Auto, router.Primary.OwnEntrySource);
        Assert.Single(sink.All, a => a.Kind == RaceEventKind.OwnEntryAssigned);

        // A sample of another generation, session or a replay frame never assigns.
        var fresh = new TimelineRouter(null, Ids.Sequential());
        fresh.Route(Drafts.Session(src, 100, 5001));
        fresh.Route(Drafts.Entry(src, 100, 1001, 3));
        fresh.TryAutoAssignOwnEntry(Drafts.Sample(2, playerCarIdx: 3));
        fresh.TryAutoAssignOwnEntry(Drafts.Sample(1, playerCarIdx: 3, sessionNum: 1));
        fresh.TryAutoAssignOwnEntry(Drafts.Sample(1, playerCarIdx: 3, replay: ReplayMode.Replay));
        Assert.Null(fresh.Primary!.OwnEntryId);
    }

    [Fact]
    public void SC_21_the_camera_never_changes_the_own_entry()
    {
        var sink = new SinkRecorder();
        var router = new TimelineRouter(sink, Ids.Sequential());
        var src = Drafts.Src(1);
        router.Route(Drafts.Session(src, 100, 5001));
        router.Route(Drafts.Entry(src, 100, 1001, 3));
        router.Route(Drafts.Entry(src, 100, 1002, 5));
        router.Route(Drafts.Entry(src, 100, 1003, 9));

        // Camera cycles every "5 s" over all cars; the player sits in slot 3.
        int[] cameras = { 5, 9, 3, 5, 9, 3, 5, 9 };
        double t = 100;
        foreach (int cam in cameras)
        {
            t += 5;
            router.Route(Drafts.Flag(src, t, (uint)t));
            router.TryAutoAssignOwnEntry(Drafts.Sample(1, playerCarIdx: 3, cameraCarIdx: cam));
            Assert.Equal(0, router.Primary!.OwnEntryId);
        }
        Assert.Single(sink.All, a => a.Kind == RaceEventKind.OwnEntryAssigned);

        // No player car known: the camera alone assigns nothing.
        var noPlayer = new TimelineRouter(null, Ids.Sequential());
        noPlayer.Route(Drafts.Session(src, 100, 5001));
        noPlayer.Route(Drafts.Entry(src, 100, 1001, 3));
        foreach (int cam in cameras) noPlayer.TryAutoAssignOwnEntry(Drafts.Sample(1, playerCarIdx: -1, cameraCarIdx: cam));
        Assert.Null(noPlayer.Primary!.OwnEntryId);
    }

    [Fact]
    public void SC_21_after_the_users_choice_automatic_assignment_is_ignored()
    {
        var router = new TimelineRouter(null, Ids.Sequential());
        var src = Drafts.Src(1);
        router.Route(Drafts.Session(src, 100, 5001));
        router.Route(Drafts.Entry(src, 100, 1001, 3));
        router.Route(Drafts.Entry(src, 100, 1002, 5));
        Assert.True(router.ApplyCommand(new SetOwnEntry(1)));
        router.TryAutoAssignOwnEntry(Drafts.Sample(1, playerCarIdx: 3, cameraCarIdx: 3));
        Assert.Equal(1, router.Primary!.OwnEntryId);
        Assert.Equal(OwnEntrySource.User, router.Primary.OwnEntrySource);
    }

    // ================================================================ SC-22: source change and playback loop

    [Fact]
    public void SC_22_live_then_playback_with_a_loop_then_simulation_without_mixing_or_duplicates()
    {
        var sink = new SinkRecorder();
        var router = new TimelineRouter(sink, Ids.Sequential());
        router.Route(Drafts.Session(Drafts.Src(1), 100, 5001));
        router.Route(Drafts.Flag(Drafts.Src(1), 110, 101));

        // Playback, epoch 0: session at 10, flags 20…50.
        var p0 = Drafts.Src(2, HistorySpace.FilePlayback, epoch: 0);
        router.Route(Drafts.Session(p0, 10, 7001, sessionNum: 0));
        for (uint i = 0; i < 4; i++) router.Route(Drafts.Flag(p0, 20 + 10 * i, 201 + i, sessionNum: 0));
        // Loop: PlaybackEpoch++ and the same frames again, then new ones past the horizon (50).
        var p1 = Drafts.Src(2, HistorySpace.FilePlayback, epoch: 1);
        router.Route(Drafts.Session(p1, 10, 7001, sessionNum: 0));
        for (uint i = 0; i < 4; i++) router.Route(Drafts.Flag(p1, 20 + 10 * i, 201 + i, sessionNum: 0));
        router.Route(Drafts.Flag(p1, 60, 205, sessionNum: 0));
        router.Route(Drafts.Flag(p1, 70, 206, sessionNum: 0));

        var s0 = Drafts.Src(3, HistorySpace.Simulation);
        router.Route(Drafts.Session(s0, 0, 0, sessionNum: 1));
        router.Route(Drafts.Flag(s0, 5, 301, sessionNum: 1));

        var tl = router.Timelines;
        Assert.Equal(new[] { HistorySpace.Live, HistorySpace.FilePlayback, HistorySpace.Simulation }, tl.Select(t => t.Timeline.Space).ToArray());
        var playback = tl[1];
        Assert.Equal(new uint[] { 201, 202, 203, 204, 205, 206 },
            sink.Of(playback.Timeline.TimelineId).Where(a => a.Kind == RaceEventKind.RaceFlagChanged).Select(a => a.FlagId).ToArray());
        Assert.Equal(5, router.Counters.SuppressedBelowHorizon); // session + 4 flags of the second pass
        Assert.Equal(0, playback.Counters.DuplicatesSkipped);
        Assert.Equal(new uint[] { 101 }, sink.Of(tl[0].Timeline.TimelineId).Where(a => a.Kind == RaceEventKind.RaceFlagChanged).Select(a => a.FlagId).ToArray());
        Assert.Equal(new uint[] { 301 }, sink.Of(tl[2].Timeline.TimelineId).Where(a => a.Kind == RaceEventKind.RaceFlagChanged).Select(a => a.FlagId).ToArray());
        Assert.Equal(TimelineStatus.Closed, tl[0].Timeline.Status);
        Assert.Equal(TimelineStatus.Closed, tl[1].Timeline.Status);
        Assert.Equal(TimelineStatus.Active, tl[2].Timeline.Status);
        foreach (var t in tl) SinkRecorder.AssertSeqContinuous(sink.Of(t.Timeline.TimelineId), t.LastSeq);
    }

    [Fact]
    public void SC_22_a_playback_loop_over_two_sessions_returns_to_the_same_timelines()
    {
        var router = new TimelineRouter(null, Ids.Sequential());
        var e0 = Drafts.Src(2, HistorySpace.FilePlayback, epoch: 0);
        router.Route(Drafts.Session(e0, 10, 7001, sessionNum: 0));
        router.Route(Drafts.Flag(e0, 20, 1, sessionNum: 0));
        router.Route(Drafts.Session(e0, 30, 7001, sessionNum: 1));
        router.Route(Drafts.Flag(e0, 40, 2, sessionNum: 1));
        var e1 = Drafts.Src(2, HistorySpace.FilePlayback, epoch: 1);
        router.Route(Drafts.Session(e1, 10, 7001, sessionNum: 0));
        router.Route(Drafts.Flag(e1, 20, 1, sessionNum: 0));
        router.Route(Drafts.Session(e1, 30, 7001, sessionNum: 1));
        router.Route(Drafts.Flag(e1, 40, 2, sessionNum: 1));

        Assert.Equal(2, router.Timelines.Length);
        Assert.All(router.Timelines, t => Assert.Single(t.FlagPeriods));
    }

    // ================================================================ races, reconnects, offline

    [Fact]
    public void Reconnect_to_the_same_online_race_keeps_the_timeline_and_Seq_has_no_holes()
    {
        var sink = new SinkRecorder();
        var router = new TimelineRouter(sink, Ids.Sequential());
        var c1 = Drafts.Src(1, connection: 1);
        router.Route(Drafts.Session(c1, 100, 5001));
        router.Route(Drafts.Entry(c1, 100, 1001, 3));
        router.Route(Drafts.Flag(c1, 110, 1));
        // Reconnect (05 §3.3): ConnectionId++, gap, the extractor re-sends session and identity.
        var c2 = Drafts.Src(1, connection: 2);
        router.Route(Drafts.Gap(c2, GapReason.Reconnect, 110, 160));
        router.Route(Drafts.Session(c2, 160, 5001));
        router.Route(Drafts.Entry(c2, 160, 1001, 3));
        router.Route(Drafts.Flag(c2, 170, 2));

        var tl = Assert.Single(router.Timelines);
        Assert.Equal(TimelineStatus.Active, tl.Timeline.Status);
        Assert.Equal(2, tl.Counters.DuplicatesSkipped); // session and entry seen again
        Assert.Equal(5, tl.LastSeq); // session, entry, flag 1, gap, flag 2
        SinkRecorder.AssertSeqContinuous(sink.Of(tl.Timeline.TimelineId), 5);
    }

    [Fact]
    public void Another_online_race_in_Live_closes_the_current_timeline()
    {
        var sink = new SinkRecorder();
        var router = new TimelineRouter(sink, Ids.Sequential());
        var src = Drafts.Src(1);
        router.Route(Drafts.Session(src, 100, 5001));
        router.Route(Drafts.Flag(src, 110, 1));
        router.Route(Drafts.Session(src, 50, 5002));
        router.Route(Drafts.Flag(src, 60, 2));

        var tl = router.Timelines;
        Assert.Equal(2, tl.Length);
        Assert.Equal(TimelineStatus.Closed, tl[0].Timeline.Status);
        Assert.Equal(SessionEndReason.SessionChanged, tl[0].Session!.EndReason);
        Assert.Equal(RaceKey.LiveOnline(5002, 2), tl[1].Timeline.RaceKey);
        Assert.Equal(new uint[] { 2 }, sink.Of(tl[1].Timeline.TimelineId).Where(a => a.Kind == RaceEventKind.RaceFlagChanged).Select(a => a.FlagId).ToArray());
    }

    [Fact]
    public void Offline_session_continues_only_on_the_same_track_and_session_with_time_not_going_back()
    {
        // DL-040 (06 §14.5, DL-031 (б)): converted from HIST-03, the name kept for traceability. Contradicted and changed: an
        // offline RaceSessionStarted carries no roster hash, so "same track and session, time not going back" is not enough —
        // every new offline session start opens a new timeline (continuity not guaranteed); before, the one at 500 continued.
        // Kept: time going back and another track open a new timeline, the previous one is closed, nothing is merged.
        var router = new TimelineRouter(null, Ids.Sequential());
        var src = Drafts.Src(1);
        router.Route(Drafts.Session(src, 100, 0, sessionNum: 0, trackId: 42));
        router.Route(Drafts.Flag(src, 200, 1, sessionNum: 0));
        // Same offline track and session seen again later (time 500 ≥ 200): a new timeline (was: continues).
        router.Route(Drafts.Session(src, 500, 0, sessionNum: 0, trackId: 42));
        Assert.Equal(2, router.Timelines.Length);
        Assert.True(router.Timelines[0].Timeline.ContinuityNotGuaranteed);
        Assert.True(router.Timelines[1].Timeline.ContinuityNotGuaranteed);
        Assert.Equal(3, router.Timelines[0].LastSeq); // session start, flag, RaceSessionEnded{SessionChanged}; nothing of the later one
        Assert.Equal(TimelineStatus.Closed, router.Timelines[0].Timeline.Status);

        // iRacing restarted: session time back to 5 → another session, a new timeline.
        router.Route(Drafts.Session(src, 5, 0, sessionNum: 0, trackId: 42));
        Assert.Equal(3, router.Timelines.Length);
        Assert.Equal(TimelineStatus.Closed, router.Timelines[1].Timeline.Status);
        Assert.True(router.Timelines[2].Timeline.ContinuityNotGuaranteed);

        // Another track: a new timeline too.
        router.Route(Drafts.Session(src, 600, 0, sessionNum: 0, trackId: 43));
        Assert.Equal(4, router.Timelines.Length);
    }

    [Fact]
    public void Offline_events_without_a_new_session_start_continue_the_timeline_in_the_same_generation()
    {
        // DL-031 (б): continuation only inside one source generation without a new RaceSessionStarted or RaceSessionEnded.
        var sink = new SinkRecorder();
        var router = new TimelineRouter(sink, Ids.Sequential());
        var src = Drafts.Src(1);
        router.Route(Drafts.Session(src, 100, 0, sessionNum: 0, trackId: 42));
        router.Route(Drafts.Flag(src, 200, 1, sessionNum: 0));
        router.Route(Drafts.Session(src, 100, 0, sessionNum: 0, trackId: 42)); // the same start repeated: no new timeline
        router.Route(Drafts.Flag(src, 300, 2, sessionNum: 0));

        var tl = Assert.Single(router.Timelines);
        Assert.Equal(RaceKey.LiveOffline(0, 42, 0, 100), tl.Timeline.RaceKey);
        Assert.Equal(new uint[] { 1, 2 }, sink.Of(tl.Timeline.TimelineId).Where(a => a.Kind == RaceEventKind.RaceFlagChanged).Select(a => a.FlagId).ToArray());
        Assert.Equal(1, tl.Counters.DuplicatesSkipped);
        SinkRecorder.AssertSeqContinuous(sink.Of(tl.Timeline.TimelineId), 3);
    }

    [Fact]
    public void Two_offline_drives_on_one_track_in_a_row_or_through_a_reconnect_are_never_merged()
    {
        // DL-028, DL-031 (б): offline (SubSessionId 0), same track and session number.
        var sink = new SinkRecorder();
        var router = new TimelineRouter(sink, Ids.Sequential());
        // Drive 1 ends, drive 2 starts in the same generation.
        router.Route(Drafts.Session(Drafts.Src(1), 100, 0, sessionNum: 0, trackId: 42));
        router.Route(Drafts.Flag(Drafts.Src(1), 200, 1, sessionNum: 0));
        router.Route(Drafts.Ended(Drafts.Src(1), 250, 0, SessionEndReason.SessionChanged, sessionNum: 0));
        router.Route(Drafts.Session(Drafts.Src(1), 300, 0, sessionNum: 0, trackId: 42));
        router.Route(Drafts.Flag(Drafts.Src(1), 310, 2, sessionNum: 0));
        // Reconnect with a new generation, the same track and session number, time going on: drive 3, still new.
        router.Route(Drafts.Session(Drafts.Src(2), 400, 0, sessionNum: 0, trackId: 42));
        router.Route(Drafts.Flag(Drafts.Src(2), 410, 3, sessionNum: 0));

        var tl = router.Timelines;
        Assert.Equal(3, tl.Length);
        for (int i = 0; i < 3; i++)
        {
            var applied = sink.Of(tl[i].Timeline.TimelineId);
            Assert.Equal(new uint[] { (uint)(i + 1) }, applied.Where(a => a.Kind == RaceEventKind.RaceFlagChanged).Select(a => a.FlagId).ToArray());
            Assert.True(tl[i].Timeline.ContinuityNotGuaranteed);
            Assert.DoesNotContain(applied, a => a.GapReason == GapReason.SourceChanged && a.Kind == RaceEventKind.TelemetryGapDetected);
            SinkRecorder.AssertSeqContinuous(applied, tl[i].LastSeq);
        }
        Assert.Equal(TimelineStatus.Closed, tl[0].Timeline.Status);
        Assert.Equal(TimelineStatus.Closed, tl[1].Timeline.Status);
        Assert.Equal(TimelineStatus.Active, tl[2].Timeline.Status);
        Assert.DoesNotContain(sink.Changes, c => c.Change == TimelineChange.Resumed);
    }

    // ================================================================ return to a race (06 §14.5, DL-027, DL-028, DL-031)

    [Fact]
    public void A_then_B_then_A_without_restart_continues_A_with_a_SourceChanged_gap()
    {
        var sink = new SinkRecorder();
        var router = new TimelineRouter(sink, Ids.Sequential());
        var src = Drafts.Src(1);
        router.Route(Drafts.Session(src, 1000, 5001));
        router.Route(Drafts.Flag(src, 1010, 1));
        router.Route(Drafts.Session(src, 200, 5002));
        router.Route(Drafts.Flag(src, 210, 2));
        router.Route(Drafts.Session(src, 1500, 5001)); // A again, its session time went on
        router.Route(Drafts.Flag(src, 1510, 3));

        var tl = router.Timelines;
        Assert.Equal(2, tl.Length);
        var a = sink.Of(tl[0].Timeline.TimelineId);
        var b = sink.Of(tl[1].Timeline.TimelineId);
        Assert.Equal(new uint[] { 1, 3 }, a.Where(x => x.Kind == RaceEventKind.RaceFlagChanged).Select(x => x.FlagId).ToArray());
        Assert.Equal(new uint[] { 2 }, b.Where(x => x.Kind == RaceEventKind.RaceFlagChanged).Select(x => x.FlagId).ToArray());
        Assert.Equal(new[] { RaceEventKind.RaceSessionStarted, RaceEventKind.RaceFlagChanged, RaceEventKind.RaceSessionEnded,
                RaceEventKind.TelemetryGapDetected, RaceEventKind.RaceFlagChanged },
            a.Select(x => x.Kind).ToArray());
        Assert.Equal((GapReason.SourceChanged, 1010.0, 1500.0), (tl[0].Gaps[0].Reason, tl[0].Gaps[0].From, tl[0].Gaps[0].To));
        Assert.Equal(TimelineStatus.Active, tl[0].Timeline.Status);
        Assert.Equal(TimelineStatus.Closed, tl[1].Timeline.Status);
        Assert.Same(tl[0], router.Primary);
        SinkRecorder.AssertSeqContinuous(a, 5);
        SinkRecorder.AssertSeqContinuous(b, tl[1].LastSeq);
        Assert.DoesNotContain(sink.Changes, c => c.Change == TimelineChange.Adopted);
    }

    [Fact]
    public void Live_then_playback_then_the_same_live_race_continues_through_the_generation_change()
    {
        var sink = new SinkRecorder();
        var router = new TimelineRouter(sink, Ids.Sequential());
        router.Route(Drafts.Session(Drafts.Src(1), 1000, 5001));
        router.Route(Drafts.Flag(Drafts.Src(1), 1010, 1));
        var playback = Drafts.Src(2, HistorySpace.FilePlayback);
        router.Route(Drafts.Session(playback, 10, 5001)); // the same race played back: another space, never merged
        router.Route(Drafts.Flag(playback, 20, 2));
        router.Route(Drafts.Session(Drafts.Src(3), 1200, 5001));
        router.Route(Drafts.Flag(Drafts.Src(3), 1210, 3));

        var live = router.Timelines.Where(t => t.Timeline.Space == HistorySpace.Live).ToArray();
        var a = Assert.Single(live);
        Assert.Equal(3, a.Timeline.SourceGeneration);
        var applied = sink.Of(a.Timeline.TimelineId);
        Assert.Equal(new uint[] { 1, 3 }, applied.Where(x => x.Kind == RaceEventKind.RaceFlagChanged).Select(x => x.FlagId).ToArray());
        Assert.Equal((GapReason.SourceChanged, 1010.0, 1200.0), (a.Gaps[^1].Reason, a.Gaps[^1].From, a.Gaps[^1].To));
        var pb = router.Timelines.Single(t => t.Timeline.Space == HistorySpace.FilePlayback);
        Assert.Equal(new uint[] { 2 }, sink.Of(pb.Timeline.TimelineId).Where(x => x.Kind == RaceEventKind.RaceFlagChanged).Select(x => x.FlagId).ToArray());
        SinkRecorder.AssertSeqContinuous(applied, a.LastSeq);
    }

    // ================================================================ HIST-06-f4 (DL-056, QA-11 F3): the end of a generation

    /// <summary>
    /// QA-11 F3, DL-043 (в): every generation ends with TelemetryGapDetected{SourceChanged} from its last transferred frame,
    /// end unknown (05 §7.5). A (gen 1, last frame 115 s) → B (gen 2) → A (gen 3 at 330 s): A continues, its first event
    /// after the return is one SourceChanged gap 115 → 330 s of generation 3; no gap of A keeps an unknown end. With
    /// <paramref name="otherRaces"/> = 2, a third race C (gen 3) comes between B and A (A then returns in gen 4 at 450 s).
    /// </summary>
    [Theory]
    [InlineData(1, 330.0, 3L)]
    [InlineData(2, 450.0, 4L)]
    public void F3_A_then_other_generations_then_A_continues_with_one_SourceChanged_gap_from_the_last_frame_of_A(int otherRaces, double back, long backGen)
    {
        var sink = new SinkRecorder();
        var router = new TimelineRouter(sink, Ids.Sequential());
        router.Route(Drafts.Session(Drafts.Src(1), 100, 5001));
        router.Route(Drafts.Flag(Drafts.Src(1), 110, 1));
        router.Route(Drafts.Gap(Drafts.Src(1), GapReason.SourceChanged, 115, double.NaN)); // the end of generation 1
        for (int i = 0; i < otherRaces; i++)
        {
            var g = Drafts.Src(2 + i);
            router.Route(Drafts.Session(g, 200 + 100 * i, 5002 + i));
            router.Route(Drafts.Flag(g, 210 + 100 * i, (uint)(10 + i)));
            router.Route(Drafts.Gap(g, GapReason.SourceChanged, 215 + 100 * i, double.NaN));
        }
        router.Route(Drafts.Session(Drafts.Src(backGen), back, 5001)); // A again, its session time went on
        router.Route(Drafts.Flag(Drafts.Src(backGen), back + 10, 3));

        var tl = router.Timelines;
        Assert.Equal(1 + otherRaces, tl.Length);
        var a = sink.Of(tl[0].Timeline.TimelineId);
        Assert.Equal(new[]
            {
                RaceEventKind.RaceSessionStarted, RaceEventKind.RaceFlagChanged, RaceEventKind.RaceSessionEnded,
                RaceEventKind.TelemetryGapDetected, RaceEventKind.RaceFlagChanged,
            },
            a.Select(x => x.Kind).ToArray());
        Assert.Equal(115.0, a[2].SessionTime); // the session of gen 1 ends at its last transferred frame
        Assert.Equal(GapReason.SourceChanged, a[3].GapReason);
        var gap = Assert.Single(tl[0].Gaps);
        Assert.Equal((GapReason.SourceChanged, 115.0, back, backGen), (gap.Reason, gap.From, gap.To, gap.SourceGeneration));
        Assert.Equal((TimelineStatus.Active, backGen), (tl[0].Timeline.Status, tl[0].Timeline.SourceGeneration));
        Assert.Contains(sink.Changes, c => c.TimelineId == tl[0].Timeline.TimelineId && c.Change == TimelineChange.Resumed);
        SinkRecorder.AssertSeqContinuous(a, 5);
        // The other races were closed by a source change and not continued: their own end is not applied to them.
        for (int i = 1; i < tl.Length; i++)
        {
            Assert.Equal(TimelineStatus.Closed, tl[i].Timeline.Status);
            Assert.Empty(tl[i].Gaps);
            SinkRecorder.AssertSeqContinuous(sink.Of(tl[i].Timeline.TimelineId), tl[i].LastSeq);
        }
        Assert.Equal(0, router.FlushOpenGapsAtEnd());
    }

    [Fact]
    public void F3_the_end_of_a_generation_is_applied_with_an_unknown_end_when_the_stream_ends_with_the_timeline_open()
    {
        var router = new TimelineRouter(null, Ids.Sequential());
        router.Route(Drafts.Session(Drafts.Src(1), 100, 5001));
        router.Route(Drafts.Flag(Drafts.Src(1), 110, 1));
        router.Route(Drafts.Gap(Drafts.Src(1), GapReason.SourceChanged, 115, double.NaN));
        Assert.Empty(router.Primary!.Gaps); // held: the same race may continue the timeline in the next generation
        Assert.Equal(2, router.Primary!.LastSeq); // session, flag 1

        Assert.Equal(1, router.FlushOpenGapsAtEnd()); // 05 §7.4: no loss stays invisible
        var gap = Assert.Single(router.Primary!.Gaps);
        Assert.Equal((GapReason.SourceChanged, 115.0, double.NaN, 1L), (gap.Reason, gap.From, gap.To, gap.SourceGeneration));
        Assert.Equal(3, router.Primary!.LastSeq);
        Assert.Equal(0, router.FlushOpenGapsAtEnd()); // nothing twice
    }

    [Fact]
    public void F3_the_end_of_a_generation_is_applied_at_once_when_the_user_closes_the_timeline()
    {
        var router = new TimelineRouter(null, Ids.Sequential());
        router.Route(Drafts.Session(Drafts.Src(1), 100, 5001));
        router.Route(Drafts.Flag(Drafts.Src(1), 110, 1));
        router.Route(Drafts.Gap(Drafts.Src(1), GapReason.SourceChanged, 115, double.NaN));
        Assert.True(router.CloseTimeline(router.Primary!.Timeline.TimelineId));

        var st = router.Timelines[0];
        var gap = Assert.Single(st.Gaps);
        Assert.Equal((GapReason.SourceChanged, 115.0, double.NaN), (gap.Reason, gap.From, gap.To));
        Assert.Equal(TimelineStatus.Closed, st.Timeline.Status);
    }

    [Fact]
    public void F3_an_offline_timeline_gets_the_end_of_its_generation_at_once()
    {
        // DL-031 (б): an offline timeline never continues after a source change, so nothing is held for it.
        var router = new TimelineRouter(null, Ids.Sequential());
        router.Route(Drafts.Session(Drafts.Src(1), 100, 0, sessionNum: 0));
        router.Route(Drafts.Flag(Drafts.Src(1), 110, 1, sessionNum: 0));
        router.Route(Drafts.Gap(Drafts.Src(1), GapReason.SourceChanged, 115, double.NaN, sessionNum: 0));

        var gap = Assert.Single(router.Primary!.Gaps);
        Assert.Equal((GapReason.SourceChanged, 115.0, double.NaN), (gap.Reason, gap.From, gap.To));
        Assert.Equal(0, router.FlushOpenGapsAtEnd());
    }

    [Theory]
    [InlineData(5003, 2, 42, SessionKind.Race, 1500)]     // another SubSessionId, same track and time going on
    [InlineData(5001, 3, 42, SessionKind.Race, 1500)]     // same SubSessionId, another SessionNum
    [InlineData(5001, 2, 42, SessionKind.Qualify, 1500)]  // same SubSessionId and SessionNum, another session type
    [InlineData(5001, 2, 43, SessionKind.Race, 1500)]     // another track
    [InlineData(5001, 2, 42, SessionKind.Race, 900)]      // admin restart: the session time went back
    public void Without_a_reliable_match_a_new_timeline_opens_and_the_old_one_is_not_changed(long sub, int sessionNum, int track, SessionKind kind, double t)
    {
        var sink = new SinkRecorder();
        var router = new TimelineRouter(sink, Ids.Sequential());
        var src = Drafts.Src(1);
        router.Route(Drafts.Session(src, 1000, 5001));
        router.Route(Drafts.Flag(src, 1010, 1));
        router.Route(Drafts.Session(src, 200, 5002));    // A closed by another race
        router.Route(Drafts.Flag(src, 210, 2));
        var aBefore = router.Timelines[0];
        router.Route(Drafts.Session(src, t, sub, sessionNum, track, kind));
        router.Route(Drafts.Flag(src, t + 10, 3, sessionNum));

        var tl = router.Timelines;
        Assert.Equal(3, tl.Length);
        Assert.Same(aBefore, tl[0]); // not changed at all
        Assert.Equal(new uint[] { 1 }, sink.Of(tl[0].Timeline.TimelineId).Where(x => x.Kind == RaceEventKind.RaceFlagChanged).Select(x => x.FlagId).ToArray());
        Assert.Equal(new uint[] { 3 }, sink.Of(tl[2].Timeline.TimelineId).Where(x => x.Kind == RaceEventKind.RaceFlagChanged).Select(x => x.FlagId).ToArray());
        Assert.Empty(tl[2].Gaps);
        Assert.DoesNotContain(sink.Changes, c => c.Change is TimelineChange.Resumed or TimelineChange.Adopted);
    }

    [Fact]
    public void IsReliableMatch_needs_every_condition_of_06_14_5()
    {
        var a = new TimelineRouter(null, Ids.Sequential());
        a.Route(Drafts.Session(Drafts.Src(1), 1000, 5001));
        a.Route(Drafts.Flag(Drafts.Src(1), 1010, 1));
        var saved = a.Primary!;
        var start = new SessionStartedPayload { SubSessionId = 5001, TrackId = 42, Session = SessionKind.Race };
        var key = RaceKey.LiveOnline(5001, 2);

        Assert.True(TimelineRouter.IsReliableMatch(saved, key, in start, 1010));          // equal time is not going back
        Assert.False(TimelineRouter.IsReliableMatch(saved, key, in start, 1009.5));       // time back
        Assert.False(TimelineRouter.IsReliableMatch(saved, RaceKey.LiveOnline(5001, 3), in start, 2000));
        Assert.False(TimelineRouter.IsReliableMatch(saved, RaceKey.LiveOnline(5002, 2), start with { SubSessionId = 5002 }, 2000));
        Assert.False(TimelineRouter.IsReliableMatch(saved, key, start with { TrackId = 43 }, 2000));
        Assert.False(TimelineRouter.IsReliableMatch(saved, key, start with { Session = SessionKind.Practice }, 2000));
        Assert.False(TimelineRouter.IsReliableMatch(saved, RaceKey.LiveOffline(2, 42, 0, 1000), start with { SubSessionId = 0 }, 2000));
        Assert.False(TimelineRouter.IsReliableMatch(saved, key, in start, double.NaN));
    }

    // ================================================================ restored timelines (06 §14.4, API for HIST-06)

    [Fact]
    public void Restored_online_race_is_adopted_by_its_RaceKey_with_ProcessRestart_first_and_Seq_continued()
    {
        var restored = RestoredOnlineRace(out var restoredId);
        Assert.Equal(6, restored.LastSeq);
        Assert.Equal(1100, restored.LastSessionTime);

        var sink = new SinkRecorder();
        var router = new TimelineRouter(sink, Ids.Sequential(100));
        Assert.True(router.Restore(restored));
        Assert.False(router.Restore(restored)); // same TimelineId twice
        Assert.Equal(TimelineStatus.Recovered, router.Primary!.Timeline.Status);

        // A new process: the first frames come 7 h of session time later (06 §14.4).
        var src = Drafts.Src(1, connection: 1);
        router.Route(Drafts.Flag(src, 26300, 30)); // before the session start: waits
        Assert.Single(router.Timelines);
        Assert.Equal(TimelineStatus.Recovered, router.Timelines[0].Timeline.Status);
        router.Route(Drafts.Session(src, 26310, 5001));
        router.Route(Drafts.Flag(src, 26400, 31));

        var tl = Assert.Single(router.Timelines);
        Assert.Equal(restoredId, tl.Timeline.TimelineId);
        Assert.Equal(TimelineStatus.Active, tl.Timeline.Status);
        Assert.True(tl.Runtime.Recovered);
        Assert.Equal(1, tl.OwnEntryId);
        Assert.Equal(OwnEntrySource.User, tl.OwnEntrySource);

        var applied = sink.Of(restoredId);
        Assert.Equal(new long[] { 7, 8, 9 }, applied.Select(a => a.Seq).ToArray());
        Assert.Equal((RaceEventKind.TelemetryGapDetected, GapReason.ProcessRestart), (applied[0].Kind, applied[0].GapReason));
        var gap = Assert.Single(tl.Gaps);
        Assert.Equal((GapReason.ProcessRestart, 1100.0, 26300.0), (gap.Reason, gap.From, gap.To));
        Assert.Equal(new uint[] { 30, 31 }, applied.Skip(1).Select(a => a.FlagId).ToArray());
        Assert.Equal(1, tl.Counters.DuplicatesSkipped - restored.Counters.DuplicatesSkipped); // the session start again
        Assert.Contains(sink.Changes, c => c.TimelineId == restoredId && c.Change == TimelineChange.Adopted);
    }

    [Fact]
    public void Restored_race_is_closed_unchanged_when_another_race_appears_in_Live()
    {
        var restored = RestoredOnlineRace(out var restoredId);
        var sink = new SinkRecorder();
        var router = new TimelineRouter(sink, Ids.Sequential(100));
        router.Restore(restored);
        router.Route(Drafts.Session(Drafts.Src(1), 300, 5002));
        router.Route(Drafts.Flag(Drafts.Src(1), 310, 40));

        var tl = router.Timelines;
        Assert.Equal(2, tl.Length);
        var old = tl.Single(t => t.Timeline.TimelineId == restoredId);
        Assert.Equal(TimelineStatus.Closed, old.Timeline.Status);
        Assert.Equal(restored.LastSeq, old.LastSeq);
        Assert.Equal(restored.Entries.Length, old.Entries.Length);
        for (int i = 0; i < old.Entries.Length; i++) Assert.Same(restored.Entries[i], old.Entries[i]);
        Assert.Empty(sink.Of(restoredId));
        Assert.NotEqual(restoredId, tl[1].Timeline.TimelineId);
        Assert.Equal(RaceKey.LiveOnline(5002, 2), tl[1].Timeline.RaceKey);
    }

    [Fact]
    public void Restored_offline_session_is_never_continued()
    {
        var a = new TimelineRouter(null, Ids.Sequential());
        a.Route(Drafts.Session(Drafts.Src(1), 100, 0, sessionNum: 0, trackId: 42));
        a.Route(Drafts.Flag(Drafts.Src(1), 200, 1, sessionNum: 0));
        var restored = a.Primary!;

        var router = new TimelineRouter(null, Ids.Sequential(100));
        router.Restore(restored);
        // Same track and session number, time not going back — still another session after a restart (06 §14.4).
        router.Route(Drafts.Session(Drafts.Src(1), 300, 0, sessionNum: 0, trackId: 42));
        Assert.Equal(2, router.Timelines.Length);
        Assert.Equal(TimelineStatus.Closed, router.Timelines[0].Timeline.Status);
        Assert.NotEqual(restored.Timeline.TimelineId, router.Primary!.Timeline.TimelineId);
    }

    [Fact]
    public void Restored_race_is_not_closed_by_waiting_or_by_other_spaces()
    {
        var restored = RestoredOnlineRace(out var restoredId);
        var router = new TimelineRouter(null, Ids.Sequential(100));
        router.Restore(restored);
        var demo = Drafts.Src(1, HistorySpace.Demo);
        for (int i = 0; i < 50; i++) router.Route(Drafts.Flag(demo, i, (uint)i, sessionNum: 0));
        router.Route(Drafts.Gap(Drafts.Src(2), GapReason.SourceStale, 29990, 29995)); // Live, no race known yet: waits

        var restoredNow = router.Timelines.Single(t => t.Timeline.TimelineId == restoredId);
        Assert.Equal(TimelineStatus.Recovered, restoredNow.Timeline.Status);
        Assert.Equal(1, router.PendingCount(HistorySpace.Live));

        // Later the same race appears (generation 2): adopted.
        router.Route(Drafts.Session(Drafts.Src(2), 30000, 5001));
        restoredNow = router.Timelines.Single(t => t.Timeline.TimelineId == restoredId);
        Assert.Equal(TimelineStatus.Active, restoredNow.Timeline.Status);
        Assert.Equal(2, restoredNow.Timeline.SourceGeneration);
        Assert.Equal((GapReason.ProcessRestart, 1100.0, 29990.0), (restoredNow.Gaps[0].Reason, restoredNow.Gaps[0].From, restoredNow.Gaps[0].To));
        Assert.Equal(GapReason.SourceStale, restoredNow.Gaps[1].Reason);
    }

    // ================================================================ user close, pending, commands

    [Fact]
    public void User_close_ends_the_timeline_and_later_events_of_the_race_start_a_new_one()
    {
        // DL-040 (06 §14.5, DL-027 (3)): converted from HIST-03, the name kept for traceability. Contradicted and changed:
        // closing does not delete, and a race is not split in two — later events of the same race in the same generation
        // continue the closed timeline after TelemetryGapDetected{SourceChanged} (before: a second timeline of the race).
        // Kept: the close itself (Closed, a second close refused), Seq without holes, nothing of another race mixed in.
        var sink = new SinkRecorder();
        var router = new TimelineRouter(sink, Ids.Sequential());
        var src = Drafts.Src(1);
        router.Route(Drafts.Session(src, 100, 5001));
        router.Route(Drafts.Flag(src, 110, 1));
        var first = router.Primary!.Timeline.TimelineId;
        Assert.True(router.CloseTimeline(first));
        Assert.False(router.CloseTimeline(first));
        Assert.Equal(TimelineStatus.Closed, router.Timelines[0].Timeline.Status);

        router.Route(Drafts.Flag(src, 120, 2));
        var tl = Assert.Single(router.Timelines);
        Assert.Equal(first, tl.Timeline.TimelineId);
        Assert.Equal(RaceKey.LiveOnline(5001, 2), tl.Timeline.RaceKey);
        Assert.Equal(TimelineStatus.Active, tl.Timeline.Status);
        var applied = sink.Of(first);
        Assert.Equal(new uint[] { 1, 2 }, applied.Where(a => a.Kind == RaceEventKind.RaceFlagChanged).Select(a => a.FlagId).ToArray());
        var gap = Assert.Single(tl.Gaps);
        Assert.Equal((GapReason.SourceChanged, 110.0, 120.0), (gap.Reason, gap.From, gap.To));
        Assert.Contains(sink.Changes, c => c.TimelineId == first && c.Change == TimelineChange.Resumed);
        SinkRecorder.AssertSeqContinuous(applied, 4); // session, flag 1, SourceChanged gap, flag 2
    }

    [Fact]
    public void A_user_closed_timeline_continues_when_its_race_starts_again_but_another_race_opens_its_own()
    {
        // 06 §14.5, DL-027 (3), DL-031 (а): after the user's close, the RaceSessionStarted of the same race (reliable match)
        // continues the timeline; another race never does.
        var sink = new SinkRecorder();
        var router = new TimelineRouter(sink, Ids.Sequential());
        var src = Drafts.Src(1);
        router.Route(Drafts.Session(src, 100, 5001));
        router.Route(Drafts.Flag(src, 110, 1));
        var first = router.Primary!.Timeline.TimelineId;
        router.CloseTimeline(first);
        router.Route(Drafts.Session(src, 130, 5002));
        router.Route(Drafts.Flag(src, 140, 2));
        router.Route(Drafts.Session(src, 150, 5001));
        router.Route(Drafts.Flag(src, 160, 3));

        var tl = router.Timelines;
        Assert.Equal(2, tl.Length);
        Assert.Equal(new uint[] { 1, 3 }, sink.Of(first).Where(a => a.Kind == RaceEventKind.RaceFlagChanged).Select(a => a.FlagId).ToArray());
        Assert.Equal(new uint[] { 2 }, sink.Of(tl[1].Timeline.TimelineId).Where(a => a.Kind == RaceEventKind.RaceFlagChanged).Select(a => a.FlagId).ToArray());
        Assert.Equal((GapReason.SourceChanged, 110.0, 150.0), (tl[0].Gaps[^1].Reason, tl[0].Gaps[^1].From, tl[0].Gaps[^1].To));
        Assert.Equal(TimelineStatus.Active, tl[0].Timeline.Status);
        Assert.Equal(TimelineStatus.Closed, tl[1].Timeline.Status);
        SinkRecorder.AssertSeqContinuous(sink.Of(first), tl[0].LastSeq);
    }

    [Fact]
    public void Events_before_the_race_is_known_wait_and_overflow_becomes_a_gap()
    {
        var sink = new SinkRecorder();
        var router = new TimelineRouter(sink, Ids.Sequential());
        var src = Drafts.Src(1);
        for (uint i = 1; i <= 1030; i++) router.Route(Drafts.Flag(src, i, i, extractorSeq: i));
        Assert.Equal(1024, router.PendingCount(HistorySpace.Live));
        Assert.Equal(6, router.Counters.PendingDropped);

        router.Route(Drafts.Session(src, 2000, 5001));
        var tl = router.Primary!;
        var applied = sink.Of(tl.Timeline.TimelineId);
        // Order: the session start first (the waiting events are folded with the session known), then the 1024 flags in
        // stream order, then the loss gap.
        Assert.Equal(1 + 1024 + 1, applied.Count);
        Assert.Equal(RaceEventKind.RaceSessionStarted, applied[0].Kind);
        Assert.Equal(Enumerable.Range(1, 1024).Select(i => (uint)i), applied.Skip(1).Take(1024).Select(a => a.FlagId));
        var loss = applied[1025];
        Assert.Equal((RaceEventKind.TelemetryGapDetected, GapReason.Unknown, 6ul, 1025u, 1030u), (loss.Kind, loss.GapReason, loss.Dropped, loss.FromSeq, loss.ToSeq));
        var gap = Assert.Single(tl.Gaps);
        Assert.Equal((1025.0, 1030.0), (gap.From, gap.To));
        Assert.Equal(0, router.PendingCount(HistorySpace.Live));
        Assert.NotNull(tl.Session);
        Assert.Equal(1.0, tl.Timeline.CoverageStartSessionTime); // the earliest waiting event (flag 1 at t 1), not 2000
        SinkRecorder.AssertSeqContinuous(applied, tl.LastSeq);
    }

    [Fact]
    public void A_restore_after_the_race_is_already_followed_is_refused_and_never_merged()
    {
        // 06 §14.4 precondition for HIST-06: restore before the race's first RaceSessionStarted.
        var restored = RestoredOnlineRace(out var restoredId);
        var sink = new SinkRecorder();
        var router = new TimelineRouter(sink, Ids.Sequential(100));
        router.Route(Drafts.Session(Drafts.Src(1), 26310, 5001)); // the same race 5001/2, already followed
        router.Route(Drafts.Flag(Drafts.Src(1), 26400, 31));
        var live = router.Primary!.Timeline.TimelineId;

        Assert.False(router.Restore(restored));
        Assert.Equal(1, router.Counters.RestoresRefused);
        var tl = Assert.Single(router.Timelines);
        Assert.Equal(live, tl.Timeline.TimelineId);
        Assert.NotEqual(restoredId, live);
        Assert.Equal(2, tl.LastSeq);

        // Another race's restore is still accepted (it waits for its own race).
        var other = new TimelineRouter(null, Ids.Sequential(200));
        other.Route(Drafts.Session(Drafts.Src(9), 10, 5009));
        Assert.True(router.Restore(other.Primary!));
        Assert.Equal(1, router.Counters.RestoresRefused);
    }

    [Fact]
    public void A_generation_without_a_timeline_is_described_by_its_waiting_events()
    {
        var router = new TimelineRouter(null, Ids.Sequential());
        Assert.False(router.TryDescribeGeneration(3, out _, out _));
        router.Route(Drafts.Flag(Drafts.Src(3, HistorySpace.Simulation), 20, 1, sessionNum: 1)); // waits for its race
        Assert.True(router.TryDescribeGeneration(3, out var space, out int sessionNum));
        Assert.Equal((HistorySpace.Simulation, 1), (space, sessionNum));
        Assert.False(router.TryDescribeGeneration(4, out _, out _));
        Assert.Equal(1, router.Counters.Waiting);
    }

    [Fact]
    public void At_the_end_of_the_stream_open_gaps_are_applied_with_an_unknown_end()
    {
        var router = new TimelineRouter(null, Ids.Sequential());
        var live = Drafts.Src(1);
        router.Route(Drafts.Session(live, 100, 5001));
        router.Route(Drafts.Flag(live, 110, 1));
        router.Route(Drafts.Flag(Drafts.Src(1, replay: ReplayMode.Replay), 50, 2)); // the user watches a replay from 110
        router.NoteHistoryRestart(1, discarded: 3, fromExtractorSeq: 4, toExtractorSeq: 6);
        Assert.Empty(router.Primary!.Gaps); // both wait for the next live event

        // Live: the replay watch and the restart; the replay timeline (same generation): the restart.
        Assert.Equal(3, router.FlushOpenGapsAtEnd());
        Assert.Equal(GapReason.HistoryRestart, Assert.Single(router.CurrentOf(HistorySpace.IracingReplay)!.Gaps).Reason);
        var gaps = router.CurrentOf(HistorySpace.Live)!.Gaps;
        Assert.Equal(2, gaps.Count);
        var replay = gaps.Single(g => g.Reason == GapReason.ReplayNotLive);
        var restart = gaps.Single(g => g.Reason == GapReason.HistoryRestart);
        Assert.Equal(110.0, replay.From);
        Assert.True(double.IsNaN(replay.To));
        Assert.Equal((110.0, 3ul, 4u, 6u), (restart.From, restart.Dropped, restart.FromExtractorSeq, restart.ToExtractorSeq));
        Assert.True(double.IsNaN(restart.To));
        Assert.Equal(0, router.FlushOpenGapsAtEnd()); // nothing twice
    }

    [Fact]
    public void Commands_become_events_of_the_primary_timeline()
    {
        var sink = new SinkRecorder();
        var router = new TimelineRouter(sink, Ids.Sequential());
        Assert.False(router.ApplyCommand(new SetWatch(0, true))); // no timeline yet

        var src = Drafts.Src(1);
        router.Route(Drafts.Session(src, 100, 5001));
        router.Route(Drafts.Entry(src, 100, 1001, 3));
        router.Route(Drafts.PitEntered(src, 120, carIdx: 3, visit: 1, lap: 1));
        router.Route(Drafts.Flag(src, 150, 1));
        var obs = new Guid("7c0a0000-0000-4000-8000-000000000001");
        Assert.True(router.ApplyCommand(new AddObservation(obs, 0, 1, new ObservationMarks { Kinds = ObservationKindSet.FourTyres }, "note",
            new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc))));
        Assert.True(router.ApplyCommand(new RetractObservation(obs)));
        Assert.True(router.ApplyCommand(new SetWatch(0, true)));
        Assert.True(router.ApplyCommand(new SetOwnEntry(0)));
        Assert.False(router.ApplyCommand(new SetHistoryRecording(HistoryRecordingMode.LiveRaces))); // not a race event

        var tl = router.Primary!;
        var applied = sink.Of(tl.Timeline.TimelineId);
        Assert.Equal(new[] { RaceEventKind.ManualObservationAdded, RaceEventKind.ManualObservationRetracted, RaceEventKind.WatchlistChanged, RaceEventKind.OwnEntryAssigned },
            applied.Skip(4).Select(a => a.Kind).ToArray());
        Assert.All(applied.Skip(4), a => Assert.Equal(150, a.SessionTime)); // session time of creation = last known time
        Assert.Equal(8, tl.LastSeq);
        Assert.Contains(0, tl.Watchlist);
        Assert.Equal((0, OwnEntrySource.User), (tl.OwnEntryId!.Value, tl.OwnEntrySource));
        // HIST-03 never writes: a mark is MemoryOnly by design (06 §14.2).
        Assert.Equal(DurabilityState.MemoryOnly, tl.Runtime.DurabilityOf(obs));
        Assert.Equal(2, router.Counters.CommandsRejected); // SetWatch without a timeline, SetHistoryRecording
        Assert.Equal(4, router.Counters.CommandsApplied);
    }

    [Fact]
    public void A_history_restart_gap_covers_the_discarded_drafts_from_the_last_time_to_the_next_event()
    {
        var router = new TimelineRouter(null, Ids.Sequential());
        var src = Drafts.Src(1);
        router.Route(Drafts.Session(src, 100, 5001));
        router.Route(Drafts.Flag(src, 110, 1));
        router.NoteHistoryRestart(1, discarded: 4, fromExtractorSeq: 3, toExtractorSeq: 6);
        router.Route(Drafts.Flag(src, 140, 2));

        var gap = Assert.Single(router.Primary!.Gaps);
        Assert.Equal((GapReason.HistoryRestart, 110.0, 140.0, 4ul, 3u, 6u), (gap.Reason, gap.From, gap.To, gap.Dropped, gap.FromExtractorSeq, gap.ToExtractorSeq));
    }

    // ================================================================ helpers

    /// <summary>
    /// A restored online race (as HIST-06 would fold it): session 5001/2 at 1000, teams 1001 (slot 3) and 1002 (slot 5),
    /// flag at 1100, the user's own entry 1, one mark. Seq 1…6, last session time 1100.
    /// </summary>
    private static RaceHistoryState RestoredOnlineRace(out Guid timelineId)
    {
        var a = new TimelineRouter(null, Ids.Sequential(1));
        var src = Drafts.Src(9);
        a.Route(Drafts.Session(src, 1000, 5001));
        a.Route(Drafts.Entry(src, 1000, 1001, 3));
        a.Route(Drafts.Entry(src, 1000, 1002, 5));
        a.Route(Drafts.Flag(src, 1100, 1));
        a.ApplyCommand(new SetOwnEntry(1));
        a.ApplyCommand(new AddObservation(new Guid("7c0a0000-0000-4000-8000-000000000002"), 1, 1,
            new ObservationMarks { Kinds = ObservationKindSet.TyresNotChanged }, null, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)));
        var s = a.Primary!;
        timelineId = s.Timeline.TimelineId;
        return s;
    }
}

/// <summary>Synthetic drafts for the history tests (HIST-03). No real names or ids.</summary>
internal static class Drafts
{
    public static RaceEventSource Src(long gen, HistorySpace space = HistorySpace.Live, ReplayMode replay = ReplayMode.NotReplay,
        int epoch = 0, int connection = 1) => new(gen, connection, epoch, space, replay);

    public static RaceEventDraft Session(RaceEventSource src, double t, long subSessionId, int sessionNum = 2, int trackId = 42,
        SessionKind kind = SessionKind.Race) =>
        RaceEventDraft.Create(RaceEventKind.RaceSessionStarted, t, sessionNum, -1, -1, ValueOrigin.Observed, EventQuality.None,
            new SessionStartedPayload
            {
                SubSessionId = subSessionId, TrackId = trackId, Session = kind, EndRule = RaceEndRule.Time, TimeTotalSeconds = 86400,
            },
            new SessionDescriptor { TrackName = "Synthetic Track" }, src);

    public static RaceEventDraft Ended(RaceEventSource src, double t, long subSessionId, SessionEndReason reason, int sessionNum = 2) =>
        RaceEventDraft.Create(RaceEventKind.RaceSessionEnded, t, sessionNum, -1, -1, ValueOrigin.Observed, EventQuality.None,
            new SessionEndedPayload { SubSessionId = subSessionId, Reason = reason }, null, src);

    /// <summary>A data draft whose identity is <paramref name="id"/> (payload NewFlags) at session time <paramref name="t"/>.</summary>
    public static RaceEventDraft Flag(RaceEventSource src, double t, uint id, int sessionNum = 2, uint extractorSeq = 0)
    {
        var d = RaceEventDraft.Create(RaceEventKind.RaceFlagChanged, t, sessionNum, -1, -1, ValueOrigin.Measured, EventQuality.None,
            new RaceFlagChangedPayload { NewFlags = id, NewPhase = RacePhase.Green }, null, src);
        d.Header = d.Header with { ExtractorSeq = extractorSeq };
        return d;
    }

    public static EntryIdentity Team(long teamId, int carIdx, bool spectator = false, bool paceCar = false) => new()
    {
        Key = EntryKey.Team(teamId),
        CarIdx = carIdx,
        CarNumber = (teamId % 100).ToString("00", System.Globalization.CultureInfo.InvariantCulture),
        TeamId = teamId,
        TeamName = "Team " + teamId,
        ClassId = 1,
        ClassName = "Class 1",
        Driver = new DriverIdentity(DriverKey.User(teamId + 50_000), teamId + 50_000, "Driver " + teamId, "D" + teamId % 10),
        IsSpectator = spectator,
        IsPaceCar = paceCar,
        SessionInfoVersion = 1,
    };

    public static RaceEventDraft Entry(RaceEventSource src, double t, long teamId, int carIdx, bool spectator = false, bool paceCar = false, int sessionNum = 2)
    {
        var identity = Team(teamId, carIdx, spectator, paceCar);
        return RaceEventDraft.Create(RaceEventKind.EntryRegistered, t, sessionNum, -1, carIdx, ValueOrigin.Observed, EventQuality.None,
            new EntryRegisteredPayload
            {
                TeamId = teamId, UserId = identity.Driver!.UserId, ClassId = 1, SessionInfoVersion = 1, KeyKind = EntryKeyKind.Team,
                IsSpectator = spectator, IsPaceCar = paceCar,
            }, identity, src);
    }

    public static RaceEventDraft Lap(RaceEventSource src, double t, int carIdx, int lap, int sessionNum = 2) =>
        RaceEventDraft.Create(RaceEventKind.LapCompleted, t, sessionNum, -1, carIdx, ValueOrigin.Measured, EventQuality.None,
            new LapCompletedPayload { LapNumber = lap, CrossingTime = t, LapTime = 100, Source = LapTimeSource.SdkLastLap }, null, src);

    public static RaceEventDraft Gap(RaceEventSource src, GapReason reason, double from, double to, int sessionNum = 2) =>
        RaceEventDraft.Create(RaceEventKind.TelemetryGapDetected, from, sessionNum, -1, -1, ValueOrigin.Observed, EventQuality.None,
            new TelemetryGapPayload { Reason = reason, FromSessionTime = from, ToSessionTime = to, SourceGeneration = src.SourceGeneration }, null, src);

    public static RaceEventDraft PitEntered(RaceEventSource src, double t, int carIdx, int visit, int lap, int sessionNum = 2) =>
        RaceEventDraft.Create(RaceEventKind.PitEntered, t, sessionNum, -1, carIdx, ValueOrigin.Measured, EventQuality.None,
            new PitTransitionPayload { VisitNumber = visit, Lap = lap, LapDistPct = 0.95 }, null, src);

    /// <summary>A channel marker (05 §7.1): ChannelOverflow, ExtractorSeq = To.</summary>
    public static RaceEventDraft Overflow(RaceEventSource src, double fromTime, double toTime, int sessionNum = 2, uint from = 0, uint to = 0)
    {
        var gap = new AccumulatedGap(from, to, fromTime, toTime, (ulong)(to - from) + 1, src.SourceGeneration);
        var d = gap.ToMarker(sessionNum, src);
        d.Header = d.Header with { ExtractorSeq = to };
        return d;
    }

    public static LiveRaceSample Sample(long gen, int playerCarIdx, int cameraCarIdx = -1, int sessionNum = 2,
        ReplayMode replay = ReplayMode.NotReplay, HistorySpace space = HistorySpace.Live) => new()
    {
        SourceGeneration = gen, Space = space, Replay = replay, SessionNum = sessionNum,
        PlayerCarIdx = playerCarIdx, CameraCarIdx = cameraCarIdx, Freshness = Freshness.Fresh,
    };
}

/// <summary>Deterministic TimelineId factories.</summary>
internal static class Ids
{
    public static Func<Guid> Sequential(int start = 1)
    {
        int n = start;
        return () =>
        {
            Span<byte> b = stackalloc byte[16];
            BitConverter.TryWriteBytes(b, n++);
            b[15] = 0xA3;
            return new Guid(b);
        };
    }
}

/// <summary>Records what the router applies (thread-safe: the engine calls it on the history thread).</summary>
internal sealed class SinkRecorder : IAppliedEventSink
{
    public readonly record struct Applied(
        Guid TimelineId, HistorySpace Space, long Seq, RaceEventKind Kind, double SessionTime, uint FlagId,
        GapReason GapReason, ulong Dropped, uint FromSeq, uint ToSeq, uint ExtractorSeq);

    public readonly record struct Changed(Guid TimelineId, TimelineChange Change, TimelineStatus Status);

    private readonly object _gate = new();
    private readonly List<Applied> _applied = new();
    private readonly List<Changed> _changes = new();

    public void OnApplied(RaceHistoryState state, in RaceEvent e)
    {
        uint flag = e.Kind == RaceEventKind.RaceFlagChanged ? e.PayloadAs<RaceFlagChangedPayload>().NewFlags : 0;
        TelemetryGapPayload gap = e.Kind == RaceEventKind.TelemetryGapDetected ? e.PayloadAs<TelemetryGapPayload>() : new TelemetryGapPayload();
        var a = new Applied(state.Timeline.TimelineId, state.Timeline.Space, e.Seq, e.Kind, e.Header.SessionTime, flag,
            gap.Reason, gap.Dropped, gap.FromExtractorSeq, gap.ToExtractorSeq, e.Header.ExtractorSeq);
        lock (_gate) _applied.Add(a);
    }

    public void OnTimelineChanged(RaceHistoryState state, TimelineChange change)
    {
        lock (_gate) _changes.Add(new Changed(state.Timeline.TimelineId, change, state.Timeline.Status));
    }

    public List<Applied> All
    {
        get { lock (_gate) return _applied.ToList(); }
    }

    public List<Changed> Changes
    {
        get { lock (_gate) return _changes.ToList(); }
    }

    public List<Applied> Of(Guid timelineId)
    {
        lock (_gate) return _applied.Where(a => a.TimelineId == timelineId).ToList();
    }

    /// <summary>05 §7.2 / §7.5: Seq of a timeline is 1…n, no holes, no reuse (from the first applied in this run).</summary>
    public static void AssertSeqContinuous(List<Applied> applied, long lastSeq)
    {
        if (applied.Count == 0) return;
        long first = applied[0].Seq;
        for (int i = 0; i < applied.Count; i++) Assert.Equal(first + i, applied[i].Seq);
        Assert.Equal(lastSeq, applied[^1].Seq);
    }
}
