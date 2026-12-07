using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.RaceControl.Extraction;
using ApexHUD.Core.Telemetry;
using ApexHUD.Core.Telemetry.Engines;
using ApexHUD.Core.Telemetry.Simulation;
using Xunit;

namespace ApexHUD.Tests.RaceControl.Extraction;

/// <summary>
/// TEL-03: <see cref="LiveRaceSample"/> on the heavy tick (05 §5). Expected values by hand from the analytic scenarios
/// (12 §3 (б)): flat 100 s laps, grid 0.995 − 0.004·slot, so at race time t a car of pace 1 in slot s has
/// P = (0.995 − 0.004·s) + t/100 − 1 laps completed + fraction (07 §2.1), and the car behind in the next slot passed
/// the same point 0.4 s later.
/// </summary>
[Collection("AllocationSensitive")] // runs next to the allocation tests of ExtractionTests
public class LiveRaceSampleTests
{
    static LiveRaceSampleTests() => ApexHUD.Core.Diagnostics.Log.FilePath = null;

    private static PipelineHarness Harness(string scenario, int heavyInterval = 1)
    {
        var h = new PipelineHarness(EnduranceScenarios.Get(scenario).Create());
        h.Options.EmitRaceEvents = true;
        h.Options.HeavyIntervalFrames = heavyInterval;
        return h;
    }

    [Fact]
    public void Sample_CarriesProgressOrderGapsAndSessionValues_ByHand()
    {
        var h = Harness("SC-03a"); // car 1 slot 0 (grid 0.995), car 2 slot 1 (grid 0.991); 12 laps
        h.Run(250);
        var s = h.Builder.LiveSample!;
        double t = s.SessionTime;
        Assert.Equal(h.Last!.SessionTimeSeconds, t);
        Assert.InRange(t, 249.9, 250.1);

        Assert.Equal(LiveRaceSample.MaxCars, s.Cars.Length);
        Assert.Equal(SessionKind.Race, s.Session);
        Assert.Equal(RacePhase.Green, s.Phase);
        Assert.Equal(RaceEndRule.Laps, s.EndRule);
        Assert.Equal(1, s.PlayerCarIdx);
        Assert.Equal(ReplayMode.NotReplay, s.Replay);
        Assert.Equal(Freshness.Fresh, s.Freshness);
        Assert.False(s.TimeRemaining.IsKnown);                  // lap race: SessionTimeRemain is "unlimited"
        Assert.Equal(12 - 2, s.LapsRemaining.Value);            // the leader has completed laps 1 and 2 (100.5, 200.5 s)
        Assert.Equal(ValueOrigin.Measured, s.LapsRemaining.Origin);

        var a = s.CarAt(1);
        var b = s.CarAt(2);
        Assert.Equal(0.995 + t / 100 - 1, a.Progress, 1e-3);
        Assert.Equal(0.991 + t / 100 - 1, b.Progress, 1e-3);
        Assert.Equal(2, a.LapCompleted);
        Assert.Equal(2, b.LapCompleted);
        Assert.Equal((1, 1), (a.TrackPosition, a.TrackClassPosition));
        Assert.Equal((2, 2), (b.TrackPosition, b.TrackClassPosition));
        Assert.Equal((0.0, ValueOrigin.Computed), (a.GapToClassLeader, a.GapOrigin));
        Assert.Equal(0.4, b.GapToClassLeader, 0.02);           // 0.004 of a 100 s lap
        Assert.Equal(ValueOrigin.Computed, b.GapOrigin);
        Assert.Equal(0.4, b.IntervalAhead, 0.02);
        Assert.Equal(ValueOrigin.Computed, b.IntervalOrigin);
        Assert.True(double.IsNaN(a.IntervalAhead));
        Assert.Equal(0, b.LapsBehindClassLeader);
        Assert.Equal(100.0, b.LastLapTime, 0.01);
        Assert.Equal(11, b.ClassId);
        Assert.True(b.InWorld);
        Assert.Equal(Freshness.Fresh, b.Freshness);
        Assert.Equal(LivePitPhase.OnTrack, b.PitPhase);
        Assert.Equal(-1, b.VisitNumber);
        Assert.Equal(3, b.TrackSurface);
        Assert.InRange(b.OfficialPosition, 1, 2);

        var empty = s.CarAt(10); // no car in this slot
        Assert.Equal(10, empty.CarIdx);
        Assert.Equal(Freshness.Lost, empty.Freshness);
        Assert.True(double.IsNaN(empty.Progress));
        Assert.Equal(0, empty.TrackPosition);

        // Own fuel is a value copy of FuelTelemetry
        Assert.True(s.OwnFuel.Available);
        Assert.Equal(h.Last.Fuel.FuelLevelLiters, s.OwnFuel.FuelLevelLiters, 1e-6);
        Assert.Equal(120.0, s.OwnFuel.TankLiters, 1e-6); // analytic scenarios: 120 L tank, no restriction
    }

    [Fact]
    public void LappedCar_ShowsWholeLapsAndTheSamePointGap()
    {
        var h = Harness("SC-18"); // A (car 1) 90.909 s laps, B (car 2) 100 s; both from 0.995; A laps B at 1000 s
        h.Run(1100);
        var s = h.Builder.LiveSample!;
        double t = s.SessionTime;
        var a = s.CarAt(1);
        var b = s.CarAt(2);
        Assert.Equal(-0.005 + t / (1000.0 / 11.0), a.Progress, 2e-3);
        Assert.Equal(-0.005 + t / 100.0, b.Progress, 2e-3);
        Assert.Equal(1, b.LapsBehindClassLeader); // floor(12.095 − 10.995) at 1100 s
        // A was where B is now at (P_B + 0.005)·90.909 s: gap = t − that = t·(1 − 0.90909)
        Assert.Equal(t - t / 100.0 * (1000.0 / 11.0), b.GapToClassLeader, 0.05);
        Assert.Equal(ValueOrigin.Computed, b.GapOrigin);
        Assert.Equal((2, 2), (b.TrackPosition, b.TrackClassPosition)); // a lap down: second by progress
    }

    [Fact]
    public void PitPhaseSeconds_CountFromThePhaseStart_AndTheOpenVisitIsShown()
    {
        var h = Harness("SC-03a"); // car 1 stops 25 s on lap 5
        double stallSince = double.NaN;
        h.RunUntil(_ =>
        {
            var c = h.Builder.LiveSample!.CarAt(1);
            if (c.PitPhase == LivePitPhase.InStall && double.IsNaN(stallSince)) stallSince = h.Builder.LiveSample.SessionTime;
            return !double.IsNaN(stallSince) && h.Builder.LiveSample.SessionTime >= stallSince + 6.0;
        }, 700);
        var s = h.Builder.LiveSample!;
        var car = s.CarAt(1);
        Assert.Equal(LivePitPhase.InStall, car.PitPhase);
        Assert.Equal(s.SessionTime - stallSince, car.PitPhaseSeconds, 1e-6); // "БОКС 0:06"
        Assert.InRange(car.PitPhaseSeconds, 6.0, 6.05);
        Assert.Equal(1, car.VisitNumber);
        Assert.True(car.OnPitRoad);

        h.RunUntil(_ => h.Builder.LiveSample!.CarAt(1).PitPhase == LivePitPhase.PitExit, 60);
        Assert.Equal(0.0, h.Builder.LiveSample!.CarAt(1).PitPhaseSeconds, 1e-6);
        h.RunUntil(_ => h.Builder.LiveSample!.CarAt(1).PitPhase == LivePitPhase.OnTrack, 60);
        Assert.Equal(-1, h.Builder.LiveSample!.CarAt(1).VisitNumber); // visit closed
        Assert.True(double.IsNaN(h.Builder.LiveSample.CarAt(1).PitPhaseSeconds)); // no status on track
    }

    [Fact]
    public void OutOfTheWorld_ProgressIsFrozen_AndTheCarIsStale()
    {
        var h = Harness("SC-11"); // car 7 leaves the world from its stall at 320 s
        h.Run(319.5);
        var before = h.Builder.LiveSample!.CarAt(7);
        Assert.True(before.InWorld);
        h.Run(10);
        var after = h.Builder.LiveSample!.CarAt(7);
        Assert.False(after.InWorld);
        Assert.Equal(Freshness.Stale, after.Freshness);
        Assert.Equal(LivePitPhase.NotInWorld, after.PitPhase);
        Assert.Equal(before.Progress, after.Progress);   // 07 §2.1: frozen at the last valid value
        Assert.True(double.IsNaN(after.LapDistPct));
    }

    [Fact]
    public void Sample_IsBuiltOnHeavyTicksOnly_AndNotWithoutRaceControl()
    {
        var h = Harness("SC-03a", heavyInterval: 4);
        h.Run(10);
        var seen = new HashSet<LiveRaceSample>(ReferenceEqualityComparer.Instance);
        int frames = 0;
        h.Run(400.0 / 60.0, _ => { frames++; seen.Add(h.Builder.LiveSample!); });
        Assert.Equal(400, frames);
        Assert.Equal(100, seen.Count); // one sample per 4 frames: HeavyIntervalFrames = 4 does not change

        var off = new PipelineHarness(EnduranceScenarios.Get("SC-03a").Create());
        off.Run(10);
        Assert.Null(off.Builder.LiveSample);
        Assert.Null(off.Builder.Extractor);
    }

    [Fact]
    public void SourceStamp_AndReplayMode_AreCarriedIntoSampleAndEvents()
    {
        var h = Harness("SC-19"); // replay 600 frames behind the live edge from 60 to 70 s
        var stamp = new RaceEventSource(5, 2, 3, HistorySpace.Simulation, ReplayMode.NotReplay);
        h.Builder.EventSource = stamp;
        var sources = new List<RaceEventSource>();
        h.Run(65, _ => { foreach (var e in h.Builder.Events.Items) sources.Add(e.Source); });
        var s = h.Builder.LiveSample!;
        Assert.Equal(ReplayMode.Replay, s.Replay);
        Assert.Equal(ReplayMode.Replay, h.Builder.LastReplayMode);
        Assert.Equal((5L, 2, 3, HistorySpace.Simulation), (s.SourceGeneration, s.ConnectionId, s.PlaybackEpoch, s.Space));
        Assert.NotEmpty(sources);
        Assert.All(sources, x => Assert.Equal((5L, 2, 3, HistorySpace.Simulation), (x.SourceGeneration, x.ConnectionId, x.PlaybackEpoch, x.Space)));
        Assert.Equal(ReplayMode.NotReplay, sources[0].Replay);

        h.Run(10);
        Assert.Equal(ReplayMode.NotReplay, h.Builder.LiveSample!.Replay);
    }

    // ------------------------------------------------------------------ DL-033: the service's slot gets the builder's sample

    private static void WaitFor(Func<bool> cond, double seconds, string what)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!cond())
        {
            if (sw.Elapsed.TotalSeconds > seconds) throw new Xunit.Sdk.XunitException("Timed out waiting for " + what);
            Thread.Sleep(5);
        }
    }

    private static TelemetryConfig Scenario(bool emit) =>
        new() { Source = SourceChoice.Scenario, ScenarioId = "multiclass", EmitRaceEvents = emit };

    [Fact]
    public void TelemetryService_WithRaceControl_PublishesTheBuildersSample_StampedBeforeBuild()
    {
        // The simulator through the real service: the builder's own sample reaches the slot (BuilderLiveSample → builder.LiveSample)
        using var ch = new RaceEventChannel();
        var seen = new HashSet<LiveRaceSample>(ReferenceEqualityComparer.Instance);
        var stamps = new List<RaceEventSource>();
        var gate = new object();
        using var svc = new TelemetryService(Scenario(emit: true), new TelemetryServiceOptions
        {
            RaceEvents = ch,
            DisableTrackMap = true,
            AfterBuild = (b, o, f) =>
            {
                lock (gate)
                {
                    stamps.Add(b.EventSource);
                    if (b.LiveSample != null) seen.Add(b.LiveSample);
                }
            },
        });
        svc.Start();
        WaitFor(() => svc.LiveSample != null, 10, "a sample in the slot");
        // The slot holds the builder's object itself: the builder was stamped with the service's source before Build, so
        // the service did not have to copy it with its own stamp
        WaitFor(() => { var s = svc.LiveSample; lock (gate) return s != null && seen.Contains(s); }, 10, "the builder's sample in the slot");
        var sample = svc.LiveSample!;
        svc.Dispose();

        // Stamp of the service: generation 1, first connection, no playback epoch, simulation space (05 §3.1)
        Assert.Equal((1L, 1, 0, HistorySpace.Simulation), (sample.SourceGeneration, sample.ConnectionId, sample.PlaybackEpoch, sample.Space));
        Assert.Equal(Freshness.Fresh, sample.Freshness);
        Assert.Equal(LiveRaceSample.MaxCars, sample.Cars.Length);
        Assert.Contains(sample.Cars.ToArray(), c => c.InWorld);
        lock (gate)
        {
            Assert.NotEmpty(stamps);
            Assert.All(stamps, x => Assert.Equal((1L, 1, 0, HistorySpace.Simulation), (x.SourceGeneration, x.ConnectionId, x.PlaybackEpoch, x.Space)));
        }

        // The frame events went to the channel: the timeline begins with RaceSessionStarted
        var drained = new RaceEventDraft[64];
        Assert.True(ch.Drain(drained) > 0);
        Assert.Equal(RaceEventKind.RaceSessionStarted, drained[0].Kind);
    }

    [Theory]
    [InlineData(true)]  // a channel, but Race Control switched off
    [InlineData(false)] // no channel at all (v1.4.0)
    public void TelemetryService_WithoutRaceControl_LeavesTheSlotEmpty(bool withChannel)
    {
        using var ch = new RaceEventChannel();
        int frames = 0, samples = 0;
        using var svc = new TelemetryService(Scenario(emit: withChannel ? false : true), new TelemetryServiceOptions
        {
            RaceEvents = withChannel ? ch : null,
            DisableTrackMap = true,
            AfterBuild = (b, o, f) =>
            {
                Interlocked.Increment(ref frames);
                if (b.LiveSample != null || o.EmitRaceEvents) Interlocked.Increment(ref samples);
            },
        });
        svc.Start();
        WaitFor(() => Volatile.Read(ref frames) > 60, 10, "frames");
        svc.Dispose();

        Assert.Equal(0, Volatile.Read(ref samples)); // the builder neither extracted nor built a sample
        Assert.Null(svc.LiveSample);
        Assert.Equal(0, ch.State.Count);
    }

    // ------------------------------------------------------------------ 05 §3.2 (DL-041): CameraCar ≠ PlayerCar ≠ OwnTeam

    /// <summary>
    /// SC-21 / SC-20 through the production pipeline: builder → drafts → <see cref="ApexHUD.Core.RaceControl.History.TimelineRouter"/>
    /// (HIST-03, public API), with the router's own Auto from the sample (<c>TryAutoAssignOwnEntry</c>) on every heavy tick.
    /// <paramref name="onTick"/> sees each sample, the simulator's CamCarIdx of that frame and the live history state.
    /// <paramref name="routerAuto"/> = false leaves the router's own Auto out, so only the extractor's draft can decide;
    /// <paramref name="beforeRoute"/> sees each draft just before it is routed.
    /// </summary>
    private static void RunWithRouter(RaceSimulator sim, double seconds, ApexHUD.Core.RaceControl.History.TimelineRouter router,
        Action<LiveRaceSample, int, RaceHistoryState?> onTick, List<RaceEventDraft>? drafts = null, bool routerAuto = true,
        Action<RaceEventDraft>? beforeRoute = null)
    {
        var h = new PipelineHarness(sim);
        h.Options.EmitRaceEvents = true;
        h.Options.HeavyIntervalFrames = 1;
        h.Builder.EventSource = new RaceEventSource(1, 1, 0, HistorySpace.Live, ReplayMode.NotReplay);
        h.Run(seconds, _ =>
        {
            foreach (var d in h.Builder.Events.Items)
            {
                drafts?.Add(d);
                beforeRoute?.Invoke(d);
                router.Route(in d);
            }
            var s = h.Builder.LiveSample!;
            if (routerAuto) router.TryAutoAssignOwnEntry(s);
            onTick(s, h.Sim.Frame.ReadInt("CamCarIdx", -999), router.CurrentOf(HistorySpace.Live));
        });
    }

    [Fact]
    public void CameraCarIdx_FollowsTheCamera_AndNeverChangesOurTeam()
    {
        // SC-21: the player drives car 3; the camera goes to another car every 5 s (1, 2, 4, 5, 6, 7, 8, …). The camera is
        // on car 5 from the very first frame, so both automatic paths decide while the camera is NOT on the player's car.
        var router = new ApexHUD.Core.RaceControl.History.TimelineRouter();
        var cameras = new HashSet<int>();
        var drafts = new List<RaceEventDraft>();
        int? own = null, cameraWhenOwnSet = null, cameraWhenExtractorAuto = null;
        int ticksWithOwn = 0, scanned = 0;
        RunWithRouter(ExtractionTests.Sc21CameraAwayFromTheStart(5), 120, router, (s, simCamera, st) =>
        {
            Assert.Equal(simCamera, s.CameraCarIdx); // the sample shows the simulator's camera as it is
            Assert.Equal(3, s.PlayerCarIdx);         // the slot of the user does not follow the camera
            cameras.Add(s.CameraCarIdx);
            for (; scanned < drafts.Count; scanned++)
                if (drafts[scanned].Kind == RaceEventKind.OwnEntryAssigned) cameraWhenExtractorAuto ??= s.CameraCarIdx;
            if (st?.OwnEntryId is not int id) return;
            own ??= id;
            cameraWhenOwnSet ??= s.CameraCarIdx;
            Assert.Equal(own, id);                   // the camera never moves our team
            Assert.Equal(st.EntryIdByCarIdx[3], id);
            if (s.CameraCarIdx != 3) Assert.NotEqual(st.EntryIdByCarIdx[s.CameraCarIdx], id); // not the car on screen
            Assert.Equal(OwnEntrySource.Auto, st.OwnEntrySource);
            ticksWithOwn++;
        }, drafts);

        Assert.Equal(5, cameraWhenOwnSet);           // our team was decided while the broadcast showed car 5
        Assert.Equal(5, cameraWhenExtractorAuto);    // and so was the extractor's Auto draft
        Assert.True(cameras.Count(c => c != 3) >= 5, $"camera on {string.Join(",", cameras)}");
        Assert.True(ticksWithOwn > 60 * 100, $"{ticksWithOwn} ticks with our team"); // assigned from the start of the race
        var auto = Assert.Single(drafts, d => d.Kind == RaceEventKind.OwnEntryAssigned); // the extractor's, once
        Assert.Equal(3, auto.Header.CarIdx);
    }

    [Fact]
    public void UiFocus_OurTeam_AndTheCamera_DoNotMoveEachOther()
    {
        // DL-041: SelectedTeam (the UI focus, ChartSelection — the selection shared by the chart sections) and OwnTeam
        // (history OwnEntryId) and CameraCar (CamCarIdx, read only) are independent. The user moves the focus over five
        // other teams and later chooses our team by hand; the camera follows only the simulator's own script.
        var router = new ApexHUD.Core.RaceControl.History.TimelineRouter();
        var focus = new ApexHUD.Windows.RaceControl.Controls.Charts.ChartSelection();
        int[] focusSlots = { 1, 2, 4, 6, 7 };
        int focusMoves = 0, chosenTicks = 0;
        int? focused = null, chosen = null;
        RunWithRouter(ExtractionTests.Sc21CameraAwayFromTheStart(5), 90, router, (s, simCamera, st) =>
        {
            Assert.Equal(simCamera, s.CameraCarIdx); // neither our team nor the focus moves the camera
            if (st?.OwnEntryId is null) return;
            int ownAuto = st.EntryIdByCarIdx[3];

            // Every 10 s of session time between 10 and 50 s: the focus moves to the next team
            int step = (int)Math.Floor(s.SessionTime / 10.0) - 1;
            if (step >= 0 && step < focusSlots.Length && focused != st.EntryIdByCarIdx[focusSlots[step]])
            {
                focused = st.EntryIdByCarIdx[focusSlots[step]];
                focus.Select(focused);
                focusMoves++;
                st = router.CurrentOf(HistorySpace.Live)!;
            }
            // At 60 s: the user chooses team of car 8 as our team (SetOwnEntry); the focus stays where the user put it
            if (chosen is null && s.SessionTime >= 60)
            {
                chosen = st.EntryIdByCarIdx[8];
                Assert.True(router.ApplyCommand(new SetOwnEntry(chosen.Value)));
                st = router.CurrentOf(HistorySpace.Live)!;
            }

            if (chosen is null)
                Assert.Equal(ownAuto, st.OwnEntryId);  // the focus does not change our team
            else
            {
                Assert.Equal(chosen, st.OwnEntryId);
                Assert.Equal(OwnEntrySource.User, st.OwnEntrySource);
                chosenTicks++;
            }
            if (focused is not null) Assert.Equal(focused, focus.SelectedEntryId); // our team does not move the focus
        });
        Assert.Equal(focusSlots.Length, focusMoves);
        Assert.True(chosenTicks > 25 * 60, $"{chosenTicks} ticks after the choice");
    }

    [Fact]
    public void UsersChoice_StandsAgainstTheAutomaticOne_WhileTheCameraMoves()
    {
        var router = new ApexHUD.Core.RaceControl.History.TimelineRouter();
        int? chosen = null;
        int checkedTicks = 0;
        RunWithRouter(ExtractionTests.Sc21CameraAwayFromTheStart(5), 90, router, (s, _, st) =>
        {
            if (st is null || st.Entries.IsEmpty) return;
            if (chosen is null && s.SessionTime >= 30)
            {
                chosen = st.EntryIdByCarIdx[5];
                Assert.True(router.ApplyCommand(new SetOwnEntry(chosen.Value)));
                st = router.CurrentOf(HistorySpace.Live)!;
            }
            if (chosen is null) return;
            Assert.Equal(chosen, st.OwnEntryId);
            Assert.Equal(OwnEntrySource.User, st.OwnEntrySource);
            checkedTicks++;
        });
        Assert.True(checkedTicks > 50 * 60, $"{checkedTicks} ticks after the choice");
    }

    [Fact]
    public void OwnEntryAuto_OfTheExtractorAlone_SetsOurTeamInTheRouter_WhileTheCameraIsElsewhere()
    {
        // DL-042: without the router's own Auto the extractor's draft (CarIdx = PlayerCarIdx 3, EntryId −1) decides; the
        // reducer resolves its slot. The camera is on car 5 from the first frame.
        var router = new ApexHUD.Core.RaceControl.History.TimelineRouter();
        int? own = null, cameraWhenOwnSet = null;
        int ticksWithOwn = 0;
        RunWithRouter(ExtractionTests.Sc21CameraAwayFromTheStart(5), 60, router, (s, simCamera, st) =>
        {
            Assert.Equal(simCamera, s.CameraCarIdx);
            if (st?.OwnEntryId is not int id) return;
            own ??= id;
            cameraWhenOwnSet ??= s.CameraCarIdx;
            Assert.Equal(own, id);
            Assert.Equal(st.EntryIdByCarIdx[3], id);
            Assert.Equal(EntryKey.Team(EnduranceScenarios.TeamId(3)), st.Entries[id].Identity.Key);
            if (s.CameraCarIdx != 3) Assert.NotEqual(st.EntryIdByCarIdx[s.CameraCarIdx], id);
            Assert.Equal(OwnEntrySource.Auto, st.OwnEntrySource);
            ticksWithOwn++;
        }, routerAuto: false);
        Assert.Equal(5, cameraWhenOwnSet);
        Assert.True(ticksWithOwn > 59 * 60, $"{ticksWithOwn} ticks with our team"); // from the first frame of the race
    }

    [Fact]
    public void UsersChoice_MadeBeforeTheExtractorsAuto_StandsInTheRouter()
    {
        // The user chooses the team of car 5 (SetOwnEntry) just before the extractor's Auto for car 3 is routed: the Auto
        // resolves to an entry now, and still does not override the user's choice (HIST-01 rule, DL-042).
        var router = new ApexHUD.Core.RaceControl.History.TimelineRouter();
        int? chosen = null;
        int checkedTicks = 0, autos = 0;
        RunWithRouter(ExtractionTests.Sc21CameraAwayFromTheStart(5), 60, router, (s, _, st) =>
        {
            if (chosen is null) return;
            Assert.Equal(chosen, st!.OwnEntryId);
            Assert.Equal(OwnEntrySource.User, st.OwnEntrySource);
            Assert.Equal(EntryKey.Team(EnduranceScenarios.TeamId(5)), st.Entries[chosen.Value].Identity.Key);
            checkedTicks++;
        }, beforeRoute: d =>
        {
            if (d.Kind != RaceEventKind.OwnEntryAssigned) return;
            autos++;
            var st = router.CurrentOf(HistorySpace.Live)!;
            Assert.Null(st.OwnEntryId);
            chosen = st.EntryIdByCarIdx[5];
            Assert.True(router.ApplyCommand(new SetOwnEntry(chosen.Value)));
        });
        Assert.Equal(1, autos);
        Assert.True(checkedTicks > 59 * 60, $"{checkedTicks} ticks after the choice");
    }

    [Fact]
    public void Spectator_PlayerCarIsNotOurTeam_AndTheCameraDoesNotMakeOne()
    {
        // SC-20: the user is spectator slot 40; the camera cycles the field every 10 s
        var router = new ApexHUD.Core.RaceControl.History.TimelineRouter();
        var cameras = new HashSet<int>();
        int ticks = 0;
        RunWithRouter(EnduranceScenarios.Get("SC-20").Create(), 120, router, (s, simCamera, st) =>
        {
            Assert.Equal(simCamera, s.CameraCarIdx);
            Assert.Equal(40, s.PlayerCarIdx);
            cameras.Add(s.CameraCarIdx);
            if (st is null) return;
            Assert.Null(st.OwnEntryId); // the window asks the user instead (05 §3.2)
            ticks++;
        });
        Assert.True(cameras.Count >= 5, $"camera on {string.Join(",", cameras)}");
        Assert.True(ticks > 100 * 60, $"{ticks} ticks");
    }

    [Fact]
    public void LiveCarSample_PhaseMapping()
    {
        Assert.Equal(LivePitPhase.OnTrack, LiveRaceSampleBuilder.MapPhase(PitPhase.OnTrack, false));
        Assert.Equal(LivePitPhase.OnTrack, LiveRaceSampleBuilder.MapPhase(PitPhase.PitEntry, false));
        Assert.Equal(LivePitPhase.PitLane, LiveRaceSampleBuilder.MapPhase(PitPhase.PitLane, false));
        Assert.Equal(LivePitPhase.InStall, LiveRaceSampleBuilder.MapPhase(PitPhase.PitStall, false));
        Assert.Equal(LivePitPhase.InStall, LiveRaceSampleBuilder.MapPhase(PitPhase.PitService, false));
        Assert.Equal(LivePitPhase.PitExit, LiveRaceSampleBuilder.MapPhase(PitPhase.PitExit, false));
        Assert.Equal(LivePitPhase.NotInWorld, LiveRaceSampleBuilder.MapPhase(PitPhase.Garage, false));
        Assert.Equal(LivePitPhase.Garage, LiveRaceSampleBuilder.MapPhase(PitPhase.Garage, true));
        Assert.Equal(LivePitPhase.NotInWorld, LiveRaceSampleBuilder.MapPhase(PitPhase.Tow, false));
        Assert.Equal(LivePitPhase.Unknown, LiveRaceSampleBuilder.MapPhase(PitPhase.Unknown, false));
    }
}
