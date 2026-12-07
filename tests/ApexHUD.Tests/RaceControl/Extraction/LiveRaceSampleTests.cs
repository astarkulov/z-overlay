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
