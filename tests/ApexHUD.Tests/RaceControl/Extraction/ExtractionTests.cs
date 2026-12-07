using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.RaceControl.Extraction;
using ApexHUD.Core.RaceControl.History.Reducers;
using ApexHUD.Core.Telemetry;
using ApexHUD.Core.Telemetry.Sdk;
using ApexHUD.Core.Telemetry.Simulation;
using Xunit;

namespace ApexHUD.Tests.RaceControl.Extraction;

/// <summary>
/// TEL-03: event extraction in <see cref="SnapshotBuilder"/> (05 §5) through the production pipeline (PipelineHarness).
/// Expected values are scenario parameters and hand arithmetic on them (12 §3 (б), (д)), never values of the code under
/// test. Analytic scenarios (EnduranceScenarios.Analytic): no lap noise, no pre-race wait, flat speed profile with
/// 100 s laps, grid 0.995 − 0.004·slot (slot = order by CarIdx). So car 2 of SC-03a (slot 1, grid 0.991, pace 1)
/// crosses the line every 100 s at <c>100·k + 0.9</c>: the crossing at 0.9 starts lap 1, the one at 100k + 0.9 completes
/// lap k in 100.0 s.
/// </summary>
[Collection("AllocationSensitive")] // DL-020, QA-12: zero-allocation assertions run without parallel tests
public class ExtractionTests
{
    private const double CrossingTol = 0.02;   // > one 60 Hz frame of interpolation error is a failure
    private const double LapTimeTol = 0.01;    // CarIdxLastLapTime is a float
    private const double AnalyticLap = EnduranceScenarios.AnalyticLapSeconds;

    static ExtractionTests() => ApexHUD.Core.Diagnostics.Log.FilePath = null;

    // ------------------------------------------------------------------ helpers

    /// <summary>A pipeline run with Race Control on; every draft of every frame is kept in order.</summary>
    internal sealed class Recorder
    {
        public readonly PipelineHarness H;
        public readonly List<RaceEventDraft> Events = new();

        public Recorder(RaceSimulator sim, int heavyInterval = 1)
        {
            H = new PipelineHarness(sim);
            H.Options.EmitRaceEvents = true;
            H.Options.HeavyIntervalFrames = heavyInterval;
        }

        public Recorder(string scenarioId, int heavyInterval = 1) : this(EnduranceScenarios.Get(scenarioId).Create(), heavyInterval) { }

        public SnapshotBuilder B => H.Builder;

        public void Run(double seconds) => H.Run(seconds, _ => Collect());

        /// <summary>One step with a SessionInfo version of the caller's choice (the YAML is the simulator's).</summary>
        public void StepWithVersion(int version)
        {
            H.Sim.Step();
            B.UpdateSessionInfo(version, () => H.Sim.Yaml);
            if (B.Build(H.Sim.Frame, H.Options) != null) Collect();
        }

        private void Collect()
        {
            foreach (var d in B.Events.Items) Events.Add(d);
        }

        public IEnumerable<RaceEventDraft> Of(RaceEventKind kind, int carIdx = int.MinValue)
            => Events.Where(e => e.Kind == kind && (carIdx == int.MinValue || e.Header.CarIdx == carIdx));

        public List<(RaceEventDraft D, LapCompletedPayload P)> Laps(int carIdx)
            => Of(RaceEventKind.LapCompleted, carIdx).Select(d => (d, d.PayloadAs<LapCompletedPayload>())).ToList();

        public RaceHistoryState Fold()
        {
            var state = RaceHistoryState.Empty(new TimelineInfo { TimelineId = Guid.NewGuid(), RaceKey = B.Extractor!.LiveRaceKey });
            long seq = 0;
            foreach (var d in Events) state = RaceReducer.Apply(state, RaceEvent.FromDraft(d, ++seq));
            return state;
        }
    }

    private static EntryHistory EntryOfSlot(RaceHistoryState s, int carIdx)
    {
        int id = s.EntryIdByCarIdx[carIdx];
        Assert.True(id >= 0, $"no entry in slot {carIdx}");
        return s.Entries[id];
    }

    // ------------------------------------------------------------------ T-EXT-01: laps

    [Fact]
    public void TEXT01_LapCompleted_OncePerLap_AtInterpolatedCrossing_WithSdkLapTime()
    {
        var r = new Recorder("SC-03a");
        r.Run(650); // laps 1…6 of car 2 complete at 100.9 … 600.9 s

        var laps = r.Laps(2);
        Assert.Equal(new[] { 1, 2, 3, 4, 5, 6 }, laps.Select(l => l.P.LapNumber).ToArray()); // once per lap, in order
        foreach (var (d, p) in laps)
        {
            double expected = AnalyticLap * p.LapNumber + 0.9;
            Assert.Equal(expected, d.Header.SessionTime, CrossingTol);   // header time = crossing time τ(k)
            Assert.Equal(expected, p.CrossingTime, CrossingTol);
            Assert.Equal(AnalyticLap, p.LapTime, LapTimeTol);
            // Lap 1 changes CarIdxLastLapTime from −1 to 100: the SDK value. Every later lap is again exactly 100.000,
            // bit for bit, so the SDK value does not change and the lap is timed by the crossings (05 §5, TEL-02 rule).
            var source = p.LapNumber == 1 ? LapTimeSource.SdkLastLap : LapTimeSource.CrossingDelta;
            Assert.Equal(source, p.Source);
            Assert.Equal(p.LapNumber == 1 ? ValueOrigin.Measured : ValueOrigin.Computed, d.Header.Origin);
            Assert.True((d.Header.Quality & EventQuality.Interpolated) != 0, $"lap {p.LapNumber}: {d.Header.Quality}");
            Assert.Equal(-1, d.Header.EntryId); // resolved by the history thread
            Assert.Equal(p.LapNumber == 1 ? LapFlags.FirstLap : LapFlags.None, p.Flags);
            Assert.InRange(p.Position, 1, 2);
        }
    }

    [Fact]
    public void TEXT01_WithoutCarIdxLastLapTime_LapIsTimedByCrossingDelta()
    {
        var sim = EnduranceScenarios.Get("SC-03a").Create();
        sim.MissingVars.Add("CarIdxLastLapTime"); // the frame reads −1: the SDK value never updates
        var r = new Recorder(sim);
        r.Run(450);

        var laps = r.Laps(2);
        Assert.Equal(new[] { 1, 2, 3, 4 }, laps.Select(l => l.P.LapNumber).ToArray());
        foreach (var (d, p) in laps)
        {
            Assert.Equal(AnalyticLap * p.LapNumber + 0.9, p.CrossingTime, CrossingTol);
            Assert.Equal(LapTimeSource.CrossingDelta, p.Source);
            Assert.Equal(ValueOrigin.Computed, d.Header.Origin);
            Assert.Equal(AnalyticLap, p.LapTime, 2 * CrossingTol); // τ(k) − τ(k−1), both interpolated
        }
    }

    // ------------------------------------------------------------------ pit visits: R_sec at the exit (07 §4.3)

    [Theory]
    [InlineData("SC-03a")] // pit lane across the line: entry 0.94, exit 0.06
    [InlineData("SC-03b")] // before the line: entry 0.84, exit 0.96
    public void PitExit_CarriesReferencePass_OfTheLaneSection(string scenario)
    {
        var r = new Recorder(scenario);
        r.Run(700); // car 1 stops 25 s on lap 5

        var kinds = r.Events.Where(e => e.Header.CarIdx == 1 && e.Kind is RaceEventKind.PitEntered or RaceEventKind.PitStallReached
            or RaceEventKind.PitStallLeft or RaceEventKind.PitExited or RaceEventKind.PitVisitCompleted).Select(e => e.Kind).ToArray();
        Assert.Equal(new[] { RaceEventKind.PitEntered, RaceEventKind.PitStallReached, RaceEventKind.PitStallLeft,
            RaceEventKind.PitExited, RaceEventKind.PitVisitCompleted }, kinds);

        // Lane section 0.12 of a lap, driven one lap earlier at full speed on the flat profile: 0.12 · 100 s = 12.0 s
        const double R = 0.12 * AnalyticLap;
        var exited = r.Of(RaceEventKind.PitExited, 1).Single().PayloadAs<PitTransitionPayload>();
        Assert.Equal(R, exited.ReferencePassSeconds, 0.05);
        var done = r.Of(RaceEventKind.PitVisitCompleted, 1).Single().PayloadAs<PitVisitCompletedPayload>();
        Assert.Equal(R, done.ReferencePassSeconds, 0.05);
        Assert.Equal(done.LaneSeconds - done.ReferencePassSeconds, done.LaneLossSeconds, 1e-9); // LL = Λ − R_sec
        Assert.True(done.LaneLossSeconds > 25.0, $"LL {done.LaneLossSeconds} must exceed the 25 s stop");
        Assert.Equal(VisitKind.Stop, done.Kind);
        Assert.Equal(1, done.VisitNumber);

        // The twin car 2 never pits
        Assert.Empty(r.Of(RaceEventKind.PitEntered, 2));
    }

    [Fact]
    public void Refuel_OfTheOwnCar_IsBoundToItsVisit()
    {
        var r = new Recorder("SC-06"); // player car 1 refuels in a 24 s stop on lap 6 (after 5 laps)
        r.Run(650);
        var refuel = Assert.Single(r.Of(RaceEventKind.RefuelObserved));
        Assert.Equal(1, refuel.Header.CarIdx);
        Assert.Equal(ValueOrigin.Measured, refuel.Header.Origin);
        var p = refuel.PayloadAs<RefuelObservedPayload>();
        Assert.Equal(1, p.VisitNumber);
        Assert.Equal(EventQuality.None, refuel.Header.Quality);
        var visit = r.Of(RaceEventKind.PitVisitCompleted, 1).Single().PayloadAs<PitVisitCompletedPayload>();
        Assert.InRange(p.StartTime, visit.EntryTime, visit.ExitTime);
        Assert.InRange(p.EndTime, p.StartTime, visit.ExitTime);
        // E7: 2.6 L/s adds 62.1 L in 23.9 s of the 24 s stop
        Assert.Equal(62.1, p.Liters, 0.5);
    }

    // ------------------------------------------------------------------ T-EXT-05: driver change

    [Fact]
    public void TEXT05_DriverChanged_IsBoundToTheVisitOfTheSwap()
    {
        var r = new Recorder("SC-07"); // car 2 swaps on lap 4 (35 s stop), car 5 on lap 6 (20 s planned, 30 s timer)
        r.Run(1000);

        foreach (int car in new[] { 2, 5 })
        {
            var d = Assert.Single(r.Of(RaceEventKind.DriverChanged, car));
            var p = d.PayloadAs<DriverChangedPayload>();
            Assert.Equal(EnduranceScenarios.DriverUserId(car, 1), p.NewUserId);
            Assert.Equal(1, p.VisitNumber);
            Assert.Equal(EventQuality.None, d.Header.Quality);
            Assert.Equal(DriverChangeMethod.SessionInfo, p.Method);
            var identity = Assert.IsType<DriverIdentity>(d.Attachment);
            Assert.Equal(EnduranceScenarios.DriverUserId(car, 1), identity.UserId);
            var visit = r.Of(RaceEventKind.PitVisitCompleted, car).Single().PayloadAs<PitVisitCompletedPayload>();
            Assert.InRange(d.Header.SessionTime, visit.EntryTime, visit.ExitTime);
        }
        Assert.Empty(r.Of(RaceEventKind.DriverChanged, 4)); // stop without a swap
        Assert.Empty(r.Of(RaceEventKind.EntryIdentityChanged)); // team racing: a swap keeps the entry
    }

    // ------------------------------------------------------------------ T-EXT-06: identity

    [Fact]
    public void TEXT06_RosterIsRegisteredOnce_AndCarIdxReuseChangesTheIdentity()
    {
        var r = new Recorder("SC-11"); // 10 team cars; slot 7 leaves at 320 s, another entry takes it at 380 s
        r.Run(450);

        Assert.Single(r.Of(RaceEventKind.RaceSessionStarted));
        Assert.Equal(RaceEventKind.RaceSessionStarted, r.Events[0].Kind); // the timeline begins with the session
        var registered = r.Of(RaceEventKind.EntryRegistered).ToList();
        Assert.Equal(Enumerable.Range(1, 10).ToArray(), registered.Select(e => e.Header.CarIdx).ToArray());
        foreach (var e in registered)
        {
            var id = Assert.IsType<EntryIdentity>(e.Attachment);
            Assert.Equal(EntryKey.Team(EnduranceScenarios.TeamId(e.Header.CarIdx)), id.Key);
            Assert.Equal(EnduranceScenarios.TeamId(e.Header.CarIdx), e.PayloadAs<EntryRegisteredPayload>().TeamId);
        }

        var changed = Assert.Single(r.Of(RaceEventKind.EntryIdentityChanged));
        Assert.Equal(7, changed.Header.CarIdx);
        Assert.InRange(changed.Header.SessionTime, 380.0, 380.5);
        var newcomer = Assert.IsType<EntryIdentity>(changed.Attachment);
        Assert.Equal(EntryKey.Team(EnduranceScenarios.TeamId(70)), newcomer.Key);
        Assert.Equal("70", newcomer.CarNumber);
        Assert.Empty(r.Of(RaceEventKind.DriverChanged));

        // The fold: slot 7 now belongs to a new entry; the old one keeps its own laps and its visit
        var s = r.Fold();
        var neu = EntryOfSlot(s, 7);
        Assert.Equal(EntryKey.Team(EnduranceScenarios.TeamId(70)), neu.Identity.Key);
        var old = s.Entries.Single(e => e.Identity.Key == EntryKey.Team(EnduranceScenarios.TeamId(7)));
        Assert.NotEqual(old.EntryId, neu.EntryId);
        Assert.Equal(3, old.Laps.Count); // laps 1…3 before the stop on lap 3 (car 7 at pace 1, grid 0.971)
        var visit = Assert.Single(old.Visits);
        Assert.Equal(VisitKind.Garage, visit.Kind); // left the world from its stall at 320 s (PIT-01 rule)
        Assert.All(neu.Laps, l => Assert.True(l.CrossingTime > 380.0));
    }

    /// <summary>
    /// SC-11 by the refined text of 12 §4 (DL-028 (3)): slot 7 left the world from its stall before the change, so its
    /// visit is already closed as <c>Garage</c> (07 §4.1, PIT-01) and the service in it is unknown; the old entry's stint is
    /// closed; nothing is carried over to the newcomer.
    /// </summary>
    [Fact]
    public void SC11_CarIdxReuse_OldVisitIsGarageWithUnknownService_OldStintClosed_NothingCarriedOver()
    {
        var r = new Recorder("SC-11");
        r.Run(450);
        var s = r.Fold();

        var old = s.Entries.Single(e => e.Identity.Key == EntryKey.Team(EnduranceScenarios.TeamId(7)));
        var neu = EntryOfSlot(s, 7);
        Assert.NotEqual(old.EntryId, neu.EntryId);

        // The visit open when the car left the world: closed as Garage at the exit from the world, service unknown
        var visit = Assert.Single(old.Visits);
        Assert.Equal(VisitKind.Garage, visit.Kind);
        Assert.Equal(VisitEnd.Completed, visit.End);
        Assert.True(double.IsNaN(visit.ServiceSeconds), $"service {visit.ServiceSeconds}");
        Assert.Empty(old.PitServices);                         // no refuel or service observation (not the own car)
        Assert.InRange(visit.EntryTime, 0.0, 320.0);            // the stop began before the car left at 320 s

        // Every stint of the old entry is closed (none open after the identity change)
        Assert.NotEmpty(old.Stints);
        Assert.All(old.Stints, st => Assert.True(st.EndVisit != 0 || !double.IsNaN(st.EndTime) || (st.Coverage & CoverageFlags.PartialEnd) != 0,
            $"stint {st.StintNumber} still open"));

        // The newcomer starts empty: no visit, no service, no lap or stint before it took the slot at 380 s
        Assert.Empty(neu.Visits);
        Assert.Empty(neu.PitServices);
        Assert.All(neu.Laps, l => Assert.True(l.CrossingTime > 380.0));
        Assert.All(neu.Stints, st => Assert.True(double.IsNaN(st.StartTime) || st.StartTime >= 380.0, $"stint from {st.StartTime}"));
        Assert.DoesNotContain(r.Of(RaceEventKind.PitVisitCompleted, 7), e => e.Header.SessionTime >= 380.0);
    }

    // ------------------------------------------------------------------ 06 §14.5: race identity from the journal (DL-028 (2))

    [Fact]
    public void RaceSessionStarted_FromTheJournal_GivesTheOnlineKeyAndTheMatchAttributes_WithoutRosterHash()
    {
        var r = new Recorder(PracticeThenRace());
        r.Run(60 + 30);

        // Journal round trip (06 §3): the events as STOR writes and reads them
        var decoded = new List<RaceEvent>();
        long seq = 0;
        foreach (var d in r.Of(RaceEventKind.RaceSessionStarted))
        {
            var json = ApexHUD.Core.RaceControl.Storage.EventCodec.Encode(RaceEvent.FromDraft(d, ++seq));
            Assert.DoesNotContain("roster", System.Text.Encoding.UTF8.GetString(json), StringComparison.OrdinalIgnoreCase);
            Assert.Equal(ApexHUD.Core.RaceControl.Storage.EventDecodeStatus.Ok,
                ApexHUD.Core.RaceControl.Storage.EventCodec.Decode(json, seq, out var e, out _));
            decoded.Add(e);
        }
        Assert.Equal(2, decoded.Count); // practice, then race

        // Scenario parameters (12 §3 (д)): simulator SessionInfo SubSessionID 9001, TrackID 999; practice = session 0,
        // race = session 1; the race began at the first frame after the practice's 60 s
        var p = decoded.Select(e => e.PayloadAs<SessionStartedPayload>()).ToList();
        Assert.Equal(new long[] { 9001, 9001 }, p.Select(x => x.SubSessionId).ToArray());
        Assert.Equal(new[] { 999, 999 }, p.Select(x => x.TrackId).ToArray());
        Assert.Equal(new[] { SessionKind.Practice, SessionKind.Race }, p.Select(x => x.Session).ToArray());
        Assert.Equal(new[] { 0, 1 }, decoded.Select(e => e.Header.SessionNum).ToArray());
        Assert.All(decoded, e => Assert.True(double.IsFinite(e.Header.SessionTime)));
        Assert.InRange(decoded[1].Header.SessionTime, 0.0, 0.1);

        // The online key of 05 §3.1 is rebuilt from the journal alone and is the key the extractor holds for the race
        var raceKey = RaceKey.LiveOnline(p[1].SubSessionId, decoded[1].Header.SessionNum);
        Assert.Equal(r.B.Extractor!.LiveRaceKey, raceKey);
        Assert.Equal(HistorySpace.Live, raceKey.Space);
        // Practice and race of one subsession are different races (SessionNum), never merged
        Assert.NotEqual(RaceKey.LiveOnline(p[0].SubSessionId, decoded[0].Header.SessionNum), raceKey);
        // DL-028 (2): the contract carries no roster hash
        Assert.Null(typeof(SessionStartedPayload).GetProperty("RosterHash"));
    }

    // ------------------------------------------------------------------ T-EXT-07: flags, sessions, results

    /// <summary>
    /// Two flat-profile cars, practice for 60 s then a 3-lap race with a full-course caution from 150 to 170 s.
    /// Synthetic names (12 §3: no real data).
    /// </summary>
    private static RaceSimulator PracticeThenRace()
    {
        var sim = new RaceSimulator { Seed = 7301, TrackName = "Simulated Analytic Circuit", LapTimeNoise = 0, PreRaceSeconds = 0 };
        var cls = new SimClass { Id = 11, ShortName = "LMP", ColorHex = "0x33ceff", EstLap = 100f, Shape = 0f };
        for (int i = 1; i <= 2; i++)
            sim.Cars.Add(new SimCar
            {
                Idx = i, Name = EnduranceScenarios.DriverName(i, 0), UserId = EnduranceScenarios.DriverUserId(i, 0),
                Number = i.ToString(System.Globalization.CultureInfo.InvariantCulture), Class = cls, Pace = 1f, IRating = 1500,
            });
        sim.PlayerIdx = 1;
        sim.Sessions.Add(new SimSession { Type = "Practice", DurationSec = 60 });
        sim.Sessions.Add(new SimSession { Type = "Race", Laps = 3 });
        sim.Events.Add(new SimEvent { Kind = SimEventKind.Caution, At = 60 + 150, Until = 60 + 170 }); // simulator time: after the practice
        return sim;
    }

    [Fact]
    public void TEXT07_SessionsAndFlags_FollowTheSessionKeyAndTheRaceFlags()
    {
        var r = new Recorder(PracticeThenRace());
        r.Run(60 + 400);

        // Practice timeline, then the race timeline after the session key changed
        var started = r.Of(RaceEventKind.RaceSessionStarted).Select(e => e.PayloadAs<SessionStartedPayload>()).ToList();
        Assert.Equal(new[] { SessionKind.Practice, SessionKind.Race }, started.Select(p => p.Session).ToArray());
        Assert.Equal(3, started[1].LapsTotal);
        Assert.Equal(RaceEndRule.Laps, started[1].EndRule);
        Assert.Equal(new[] { 0, 1 }, r.Of(RaceEventKind.RaceSessionStarted).Select(e => e.Header.SessionNum).ToArray());

        var ended = r.Of(RaceEventKind.RaceSessionEnded).ToList();
        Assert.Equal(2, ended.Count);
        Assert.Equal(SessionEndReason.SessionChanged, ended[0].PayloadAs<SessionEndedPayload>().Reason);
        Assert.Equal(0, ended[0].Header.SessionNum);
        Assert.InRange(ended[0].Header.SessionTime, 59.9, 60.1); // the practice's last frame
        Assert.Equal(SessionEndReason.Checkered, ended[1].PayloadAs<SessionEndedPayload>().Reason);
        Assert.Equal(1, ended[1].Header.SessionNum);
        // Order: practice ended before the race started
        Assert.True(r.Events.IndexOf(ended[0]) < r.Events.FindIndex(e => e.Kind == RaceEventKind.RaceSessionStarted && e.Header.SessionNum == 1));

        // Race flags: green at the start, caution 150…170 s, green again, checkered; one event per change
        var race = r.Of(RaceEventKind.RaceFlagChanged).Where(e => e.Header.SessionNum == 1)
            .Select(e => (T: e.Header.SessionTime, P: e.PayloadAs<RaceFlagChangedPayload>())).ToList();
        // The race session starts in SessionState 1 (get in car) for one frame, then races (PreRaceSeconds 0)
        Assert.Equal((RacePhase.Unknown, RacePhase.PreRace), (race[0].P.OldPhase, race[0].P.NewPhase));
        Assert.Equal((RacePhase.PreRace, RacePhase.Green), (race[1].P.OldPhase, race[1].P.NewPhase));
        Assert.InRange(race[1].T, 0.0, 0.05);
        var caution = Assert.Single(race, f => f.P.NewPhase == RacePhase.Caution);
        Assert.InRange(caution.T, 149.95, 150.05); // simulator time 210 s = race time 150 s within a frame
        Assert.Contains(race, f => f.P.OldPhase == RacePhase.Caution && f.P.NewPhase == RacePhase.Green && f.T is >= 169.95 and <= 170.05);
        Assert.Contains(race, f => f.P.NewPhase == RacePhase.Checkered);
        for (int i = 1; i < race.Count; i++)
        {
            Assert.Equal(race[i - 1].P.NewFlags, race[i].P.OldFlags);
            Assert.Equal(race[i - 1].P.NewPhase, race[i].P.OldPhase);
            Assert.True(race[i].P.NewFlags != race[i].P.OldFlags || race[i].P.NewPhase != race[i].P.OldPhase);
        }

        // Nothing but flags and results after the race ended
        int endIdx = r.Events.IndexOf(ended[1]);
        Assert.All(r.Events.Skip(endIdx + 1), e => Assert.Contains(e.Kind, new[] { RaceEventKind.RaceFlagChanged, RaceEventKind.ResultsSnapshotObserved }));
    }

    [Fact]
    public void TEXT07_ResultsSnapshot_AtMostOncePer10Seconds_EvenWhenSessionInfoChangesEveryFrame()
    {
        var r = new Recorder(PracticeThenRace());
        r.Run(60 + 400); // race over: SessionInfo carries the race results
        Assert.True(r.H.Sim.SessionState >= 6);
        int countBefore = r.Of(RaceEventKind.ResultsSnapshotObserved).Count();

        int version = r.H.Sim.SessionInfoVersion + 1000;
        double from = r.H.Last!.SessionTimeSeconds;
        for (int i = 0; i < 35 * 60; i++) r.StepWithVersion(++version); // a new version on every frame for 35 s

        var results = r.Of(RaceEventKind.ResultsSnapshotObserved).Skip(countBefore).ToList();
        // At 0, 10, 20, 30 s after the first new version (12 §3 (д): the 10 s rule by hand): 4 snapshots
        Assert.Equal(4, results.Count);
        for (int i = 1; i < results.Count; i++)
            Assert.True(results[i].Header.SessionTime - results[i - 1].Header.SessionTime >= 10.0 - 1e-9);
        Assert.True(results[0].Header.SessionTime >= from);
        var snap = Assert.IsType<ResultsSnapshot>(results[^1].Attachment);
        Assert.Equal(new[] { 1, 2 }, snap.Rows.Select(x => x.CarIdx).ToArray());
        Assert.Equal(new[] { 1, 2 }, snap.Rows.OrderBy(x => x.Position).Select(x => x.Position).ToArray());
        Assert.All(snap.Rows, x => Assert.InRange(x.ClassPosition, 1, 2)); // 1-based (SessionInfo is 0-based)
        Assert.All(snap.Rows, x => Assert.Equal(3, x.LapsComplete));
        Assert.Equal(snap.Rows.Length, results[^1].PayloadAs<ResultsSnapshotPayload>().RowCount);
    }

    // ------------------------------------------------------------------ SC-09: late join

    [Fact]
    public void SC09_LateJoin_StartsWithAGap_AndCreatesNoLapBeforeTheJoin()
    {
        var r = new Recorder("SC-09"); // the first frame comes when the leader is on lap 40
        r.Run(400);

        Assert.Equal(RaceEventKind.RaceSessionStarted, r.Events[0].Kind);
        double joinTime = r.Events[0].Header.SessionTime; // first frame seen
        Assert.True(joinTime > 39 * 90, $"join at {joinTime}");
        var gap = Assert.Single(r.Of(RaceEventKind.TelemetryGapDetected));
        var gp = gap.PayloadAs<TelemetryGapPayload>();
        Assert.Equal(GapReason.LateJoin, gp.Reason);
        Assert.Equal(0, gp.FromSessionTime);
        Assert.InRange(gp.ToSessionTime, joinTime, joinTime + 0.1);

        var s = r.Fold();
        foreach (var en in s.Entries)
        {
            Assert.True((en.Coverage.Flags & CoverageFlags.PartialStart) != 0, $"entry {en.EntryId}: {en.Coverage.Flags}");
            if (en.Laps.IsEmpty) continue;
            Assert.True(en.Laps[0].CrossingTime > joinTime, "no lap completed before the first frame");
            Assert.True(en.Laps[0].LapNumber >= 38, $"first lap {en.Laps[0].LapNumber}");
        }
        Assert.Contains(s.Gaps, g => g.Reason == GapReason.LateJoin);
        // Every lap number exactly once per entry
        Assert.All(s.Entries, en => Assert.Equal(en.Laps.Count, en.Laps.Select(l => l.LapNumber).Distinct().Count()));
    }

    // ------------------------------------------------------------------ AC-M-01: the history is built from these events

    [Fact]
    public void SC05_DoubleStint_TwoSwapsAtTwoVisits()
    {
        var r = new Recorder("SC-05"); // car 3: swaps on lap 8 and back on lap 16, both in 35 s stops
        r.Run(2700);

        var swaps = r.Of(RaceEventKind.DriverChanged, 3).Select(e => e.PayloadAs<DriverChangedPayload>()).ToList();
        Assert.Equal(new long[] { EnduranceScenarios.DriverUserId(3, 1), EnduranceScenarios.DriverUserId(3, 0) },
            swaps.Select(p => p.NewUserId).ToArray());
        Assert.Equal(new[] { 1, 2 }, swaps.Select(p => p.VisitNumber).ToArray());

        var s = r.Fold();
        var en = EntryOfSlot(s, 3);
        Assert.Equal(2, en.Visits.Count);
        Assert.All(en.Visits, v => Assert.Equal(VisitKind.Stop, v.Kind));
        Assert.Equal(3, en.Stints.Count);
        Assert.Equal(2, en.Visits.Count(v => v.DriverBefore != v.DriverAfter && v.DriverAfter >= 0));
        Assert.Equal(en.Visits[0].DriverBefore, en.Visits[1].DriverAfter); // back to the first driver
        Assert.Equal(en.Laps.Count, en.Laps.Select(l => l.LapNumber).Distinct().Count());
        Assert.Equal(Enumerable.Range(1, en.Laps.Count).ToArray(), en.Laps.Select(l => l.LapNumber).ToArray());

        // With lap-time noise every lap differs, so every lap time is the SDK's (Measured) and equals T(k) of the
        // crossings within the interpolation error
        var laps = r.Laps(3);
        Assert.True(laps.Count >= 17, $"{laps.Count} laps");
        Assert.All(laps, l => Assert.Equal(LapTimeSource.SdkLastLap, l.P.Source));
        for (int i = 1; i < laps.Count; i++)
            Assert.Equal(laps[i].P.CrossingTime - laps[i - 1].P.CrossingTime, laps[i].P.LapTime, 2 * CrossingTol);
    }

    [Fact]
    public void SC07_DriverSwap_FoldsIntoTheVisit()
    {
        var r = new Recorder("SC-07");
        r.Run(1000);
        var s = r.Fold();
        foreach (int car in new[] { 2, 5 })
        {
            var visit = Assert.Single(EntryOfSlot(s, car).Visits);
            Assert.NotEqual(visit.DriverBefore, visit.DriverAfter);
            Assert.True(visit.StationarySeconds >= RaceSimulator.DriverSwapSeconds - 0.5, $"car {car}: {visit.StationarySeconds}");
        }
        var four = Assert.Single(EntryOfSlot(s, 4).Visits);
        Assert.Equal(four.DriverBefore, four.DriverAfter);
        Assert.Equal(6, s.Entries.Length);
        Assert.All(s.Entries, en => Assert.Equal(CoverageFlags.Full, en.Coverage.Flags & CoverageFlags.PartialStart));
    }

    // ------------------------------------------------------------------ overflow of the frame buffer (05 §5, §7.5)

    [Fact]
    public void FrameBufferOverflow_IsCounted_AndBecomesAChannelOverflowGap()
    {
        // A buffer of 4 drafts: the first frame of SC-11 has RaceSessionStarted + 10 EntryRegistered + OwnEntryAssigned{Auto}
        // of the player's car 1 (DL-040) + flags
        var sim = EnduranceScenarios.Get("SC-11").Create();
        var builder = new SnapshotBuilder(eventBufferCapacity: 4);
        var opt = new BuildOptions { HeavyIntervalFrames = 4, EmitRaceEvents = true };
        using var channel = new RaceEventChannel(64);
        sim.Step();
        builder.UpdateSessionInfo(sim.SessionInfoVersion, () => sim.Yaml);
        builder.Build(sim.Frame, opt);

        var buf = builder.Events;
        Assert.Equal(4, buf.Count);
        Assert.Equal(1 + 10 + 1 + 1 - 4, buf.OverflowCount); // 13 drafts by hand, 4 kept
        Assert.Equal(buf.OverflowCount, builder.RaceEventOverflowTotal);
        double t = sim.Time;
        Assert.Equal(t, buf.OverflowFromSessionTime, 1e-6);
        Assert.Equal(t, buf.OverflowToSessionTime, 1e-6);

        // The service's transfer (TEL-04): drafts, then the frame's losses into the channel's gap
        foreach (var d in buf.Items) Assert.True(channel.TryWrite(in d));
        channel.AccountDropped(buf.OverflowCount, buf.OverflowFromSessionTime, buf.OverflowToSessionTime);
        var drained = new RaceEventDraft[16];
        int n = channel.Drain(drained);
        Assert.Equal(5, n);
        var marker = drained[4];
        Assert.Equal(RaceEventKind.TelemetryGapDetected, marker.Kind);
        var gp = marker.PayloadAs<TelemetryGapPayload>();
        Assert.Equal(GapReason.ChannelOverflow, gp.Reason);
        Assert.Equal((ulong)(1 + 10 + 1 + 1 - 4), gp.Dropped);

        // Next frame: the counter keeps the total, the buffer starts empty
        sim.Step();
        builder.UpdateSessionInfo(sim.SessionInfoVersion, () => sim.Yaml);
        builder.Build(sim.Frame, opt);
        Assert.Equal(0, builder.Events.OverflowCount);
        Assert.Equal(9, builder.RaceEventOverflowTotal);
    }

    [Fact]
    public void OwnEntryAuto_DroppedByAFullFrameBuffer_IsWrittenOnTheNextFrame_AndStillOnlyOnce()
    {
        // SC-11, player car 1, a buffer of 4 drafts: the first frame keeps its first 4 drafts, so OwnEntryAssigned{Auto}
        // (written after RaceSessionStarted and the 10 registrations, see above) is dropped and counted. It must not be lost
        // for the timeline: the extractor writes it on the next frame, and never a second time.
        var sim = EnduranceScenarios.Get("SC-11").Create();
        var builder = new SnapshotBuilder(eventBufferCapacity: 4);
        var opt = new BuildOptions { HeavyIntervalFrames = 4, EmitRaceEvents = true };
        var perFrame = new List<List<RaceEventDraft>>();
        for (int k = 0; k < 600; k++)
        {
            sim.Step();
            builder.UpdateSessionInfo(sim.SessionInfoVersion, () => sim.Yaml);
            builder.Build(sim.Frame, opt);
            perFrame.Add(builder.Events.Items.ToArray().ToList());
            if (k == 0) Assert.Equal(1 + 10 + 1 + 1 - 4, builder.Events.OverflowCount); // the Auto was among the dropped
        }
        Assert.DoesNotContain(perFrame[0], e => e.Kind == RaceEventKind.OwnEntryAssigned);
        var auto = Assert.Single(perFrame[1], e => e.Kind == RaceEventKind.OwnEntryAssigned);
        AssertAuto(in auto, 1);
        Assert.Single(perFrame.SelectMany(f => f), e => e.Kind == RaceEventKind.OwnEntryAssigned);
    }

    // ------------------------------------------------------------------ T-EXT-08: switched off = v1.4.0; switched on = 0 B without events

    /// <summary>Phase 2 output of a snapshot that must not depend on Race Control (everything but time stamps).</summary>
    private static string Phase2Print(TelemetrySnapshot s)
    {
        var o = new System.Text.Json.JsonSerializerOptions { WriteIndented = false, NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals };
        return string.Join("|",
            System.Text.Json.JsonSerializer.Serialize(s.Standings, o),
            System.Text.Json.JsonSerializer.Serialize(s.Relative, o),
            System.Text.Json.JsonSerializer.Serialize(s.Fuel, o),
            System.Text.Json.JsonSerializer.Serialize(s.Session, o),
            System.Text.Json.JsonSerializer.Serialize(s.Inputs, o),
            System.Text.Json.JsonSerializer.Serialize(s.Radar, o),
            s.State, s.FocusCarIdx, s.PlayerCarIdx, s.SessionTimeSeconds);
    }

    [Fact]
    public void TEXT08_EmitRaceEventsOn_DoesNotChangePhase2Output()
    {
        // The same frames through a builder with the flag off and one with it on: every snapshot is identical
        var sim = EnduranceScenarios.Get("SC-07").Create();
        var off = new SnapshotBuilder();
        var on = new SnapshotBuilder();
        var optOff = new BuildOptions();
        var optOn = new BuildOptions { EmitRaceEvents = true };
        Assert.Equal(4, optOn.HeavyIntervalFrames); // HeavyIntervalFrames = 4 does not change
        int compared = 0, withEvents = 0;
        for (int i = 0; i < 520 * 60; i++)
        {
            sim.Step();
            off.UpdateSessionInfo(sim.SessionInfoVersion, () => sim.Yaml);
            on.UpdateSessionInfo(sim.SessionInfoVersion, () => sim.Yaml);
            var a = off.Build(sim.Frame, optOff);
            var b = on.Build(sim.Frame, optOn);
            Assert.Equal(a == null, b == null);
            if (a == null) continue;
            if (i % 30 == 0) { Assert.Equal(Phase2Print(a), Phase2Print(b!)); compared++; }
            Assert.Equal(0, off.Events.Count);
            if (on.Events.Count > 0) withEvents++;
        }
        Assert.True(compared > 1000);
        Assert.True(withEvents > 10);
        Assert.Null(off.LiveSample);
        Assert.NotNull(on.LiveSample);
    }

    [Fact]
    public void TEXT08_EmitRaceEventsOn_AllocatesNothing_OnFramesWithoutEvents_AndAtMost8KB_OnHeavyTicks()
    {
        // Twin builders on the same frames (flag off / on). Per frame: extra allocation of "on" over "off".
        var sim = EnduranceScenarios.Get("SC-07").Create();
        const int Warm = 1200, N = 3600;
        var frames = new List<TelemetryFrame>(Warm + N);
        var versions = new List<int>(Warm + N);
        var yamls = new List<string>(Warm + N);
        for (int i = 0; i < Warm + N; i++) { sim.Step(); frames.Add(sim.Frame.Clone()); versions.Add(sim.SessionInfoVersion); yamls.Add(sim.Yaml); }

        var off = new SnapshotBuilder();
        var on = new SnapshotBuilder();
        var optOff = new BuildOptions();
        var optOn = new BuildOptions { EmitRaceEvents = true };
        // One-time JIT and statics on a throwaway pair
        var w1 = new SnapshotBuilder(); var w2 = new SnapshotBuilder();
        for (int i = 0; i < Warm + N; i++)
        {
            string y = yamls[i];
            w1.UpdateSessionInfo(versions[i], () => y); w1.Build(frames[i], optOff);
            w2.UpdateSessionInfo(versions[i], () => y); w2.Build(frames[i], optOn);
        }

        int quiet = 0, heavy = 0;
        long maxHeavyExtra = 0;
        for (int i = 0; i < Warm + N; i++)
        {
            string y = yamls[i];
            bool newInfo = i > 0 && versions[i] != versions[i - 1];
            long t0 = GC.GetAllocatedBytesForCurrentThread();
            off.UpdateSessionInfo(versions[i], () => y);
            off.Build(frames[i], optOff);
            long t1 = GC.GetAllocatedBytesForCurrentThread();
            var sampleBefore = on.LiveSample;
            on.UpdateSessionInfo(versions[i], () => y);
            on.Build(frames[i], optOn);
            long t2 = GC.GetAllocatedBytesForCurrentThread();
            if (i < Warm || newInfo) continue;
            long extra = (t2 - t1) - (t1 - t0);
            bool isHeavy = !ReferenceEquals(sampleBefore, on.LiveSample);
            if (isHeavy)
            {
                heavy++;
                maxHeavyExtra = Math.Max(maxHeavyExtra, extra);
            }
            else if (on.Events.Count == 0)
            {
                quiet++;
                Assert.True(extra == 0, $"frame {i}: {extra} B extra without events");
            }
        }
        Assert.True(quiet > 2000, $"{quiet} quiet frames");
        Assert.True(heavy > 700, $"{heavy} heavy ticks");
        Assert.True(maxHeavyExtra <= 8192, $"LiveRaceSample tick: {maxHeavyExtra} B (B-02: ≤ 8 KB)");
    }

    // ------------------------------------------------------------------ our team (05 §3.2, DL-040, DL-041)
    // OwnTeam = OwnEntryId, PlayerCar = PlayerCarIdx (DriverInfo.DriverCarIdx), CameraCar = CameraCarIdx (read only),
    // SelectedTeam = SelectedEntryId (UI). Only OwnEntryId ← PlayerCarIdx (once per timeline, real participant) is derived here.

    private static void AssertAuto(in RaceEventDraft d, int carIdx)
    {
        Assert.Equal(RaceEventKind.OwnEntryAssigned, d.Kind);
        Assert.Equal(carIdx, d.Header.CarIdx);
        Assert.Equal(-1, d.Header.EntryId); // the slot is resolved by the history thread (05 §3.1)
        var p = d.PayloadAs<OwnEntryAssignedPayload>();
        Assert.Equal(OwnEntrySource.Auto, p.Source);
        Assert.Equal(-1, p.PreviousEntryId);
        Assert.Equal(ValueOrigin.Computed, d.Header.Origin);
        Assert.Equal(EventQuality.Inferred, d.Header.Quality);
        Assert.Null(d.Attachment);
    }

    /// <summary>
    /// Hand-built frames (<see cref="ApexHUD.Tests.Support.ManualRace"/>): every car in the world on lap 1 (no crossings);
    /// <paramref name="camera"/> gives CamCarIdx of frame k; optionally every frame is built twice (duplicate tick).
    /// </summary>
    private static List<RaceEventDraft> RunManual(ApexHUD.Tests.Support.ManualRace m, int frames, Func<int, int> camera,
        bool duplicateTicks = false, Func<int, bool>? inWorld = null, Action<int>? before = null)
    {
        m.Options.EmitRaceEvents = true;
        var events = new List<RaceEventDraft>();
        for (int k = 0; k < frames; k++)
        {
            before?.Invoke(k);
            int cam = camera(k);
            int frame = k;
            m.Step(10 + k / 60.0, i => inWorld is null || inWorld(i) ? 1.05 + 0.05 * i + frame / 6000.0 : (double?)null,
                extra: f => f.Write("CamCarIdx", cam));
            foreach (var d in m.Builder.Events.Items) events.Add(d);
            if (!duplicateTicks) continue;
            m.Builder.Build(m.Frame, m.Options); // the same tick again
            foreach (var d in m.Builder.Events.Items) events.Add(d);
        }
        return events;
    }

    [Fact]
    public void OwnEntryAuto_IsWrittenForPlayerCarIdx_NotForTheCamera_EvenWhenTheCameraIsOnAnotherCarFromTheFirstFrame()
    {
        // Player in car 1 (DriverCarIdx 1, PlayerCarIdx 1); the camera shows car 2 from the very first frame
        var m = new ApexHUD.Tests.Support.ManualRace(new(1), new(2), new(3)) { PlayerIdx = 1 };
        m.Rebuild();
        var events = RunManual(m, 120, _ => 2);

        var own = events.Where(e => e.Kind == RaceEventKind.OwnEntryAssigned).ToList();
        var d = Assert.Single(own);
        AssertAuto(in d, 1);
        // Written in the first frame, after the registration of its slot and of the whole roster
        int at = events.IndexOf(d);
        Assert.Equal(RaceEventKind.RaceSessionStarted, events[0].Kind);
        Assert.Equal(events[0].Header.SessionTime, d.Header.SessionTime);
        Assert.Equal(new[] { 1, 2, 3 }, events.Take(at).Where(e => e.Kind == RaceEventKind.EntryRegistered).Select(e => e.Header.CarIdx).ToArray());
        Assert.Equal(2, m.Builder.LiveSample!.CameraCarIdx); // the camera really was elsewhere
        Assert.Equal(1, m.Builder.LiveSample.PlayerCarIdx);
    }

    [Fact]
    public void OwnEntryAuto_CameraChangesAndRepeatedFrames_DoNotWriteASecondOne()
    {
        var m = new ApexHUD.Tests.Support.ManualRace(new(1), new(2), new(3), new(4)) { PlayerIdx = 3 };
        m.Rebuild();
        // The camera moves every 10 frames over all four cars (also onto the player's car and away again); every
        // frame is built twice (duplicate tick)
        var events = RunManual(m, 600, k => 1 + (k / 10) % 4, duplicateTicks: true);
        var d = Assert.Single(events, e => e.Kind == RaceEventKind.OwnEntryAssigned);
        AssertAuto(in d, 3);
    }

    [Fact]
    public void OwnEntryAuto_WaitsUntilThePlayersSlotIsRegistered()
    {
        // DriverCarIdx 3 is not in the roster at first (the row comes with a later SessionInfo version)
        var m = new ApexHUD.Tests.Support.ManualRace(new(1), new(2)) { PlayerIdx = 3 };
        m.Rebuild();
        var events = RunManual(m, 240, _ => 1, before: k =>
        {
            if (k != 120) return;
            m.Drivers.Add(new(3));
            m.Rebuild();
        });
        var d = Assert.Single(events, e => e.Kind == RaceEventKind.OwnEntryAssigned);
        AssertAuto(in d, 3);
        var reg3 = Assert.Single(events, e => e.Kind == RaceEventKind.EntryRegistered && e.Header.CarIdx == 3);
        Assert.True(events.IndexOf(reg3) < events.IndexOf(d), "the slot is registered before our team is assigned");
        Assert.True(d.Header.SessionTime >= 10 + 120 / 60.0 - 1e-9, $"at {d.Header.SessionTime}");
    }

    [Fact]
    public void OwnEntryAuto_IsNotWritten_WhenThePlayerIsThePaceCar()
    {
        var m = new ApexHUD.Tests.Support.ManualRace(new(0, IsPaceCar: true), new(1), new(2)) { PlayerIdx = 0 };
        m.Rebuild();
        var events = RunManual(m, 300, k => 1 + (k / 30) % 2, inWorld: i => i != 0);
        Assert.DoesNotContain(events, e => e.Kind == RaceEventKind.OwnEntryAssigned);
        // The pace car is registered (as such), so the absence is a decision, not a missing roster
        var reg = Assert.Single(events, e => e.Kind == RaceEventKind.EntryRegistered && e.Header.CarIdx == 0);
        Assert.True(reg.PayloadAs<EntryRegisteredPayload>().IsPaceCar);
    }

    [Fact]
    public void OwnEntryAuto_IsNotWritten_ForASpectator_WhileTheCameraCyclesTheField()
    {
        var r = new Recorder("SC-20"); // phase 2 'spectator': the player is spectator slot 40; the camera cycles cars every 10 s
        r.Run(120);
        Assert.DoesNotContain(r.Events, e => e.Kind == RaceEventKind.OwnEntryAssigned);
        var reg = Assert.Single(r.Of(RaceEventKind.EntryRegistered, 40));
        Assert.True(reg.PayloadAs<EntryRegisteredPayload>().IsSpectator);
        Assert.Equal(40, r.B.LiveSample!.PlayerCarIdx);
    }

    [Fact]
    public void OwnEntryAuto_OncePerTimeline_ANewTimelineGetsItsOwn()
    {
        var r = new Recorder(PracticeThenRace()); // player car 1; practice (session 0), then the race (session 1)
        r.Run(60 + 120);
        var own = r.Of(RaceEventKind.OwnEntryAssigned).ToList();
        Assert.Equal(2, own.Count);
        foreach (var d in own) AssertAuto(in d, 1);
        Assert.Equal(new[] { 0, 1 }, own.Select(d => d.Header.SessionNum).ToArray());
        // Each one inside its own timeline: after that timeline's RaceSessionStarted, and the second after the first ended
        var started = r.Of(RaceEventKind.RaceSessionStarted).ToList();
        var ended = r.Of(RaceEventKind.RaceSessionEnded).First();
        Assert.True(r.Events.IndexOf(started[0]) < r.Events.IndexOf(own[0]));
        Assert.True(r.Events.IndexOf(own[0]) < r.Events.IndexOf(ended));
        Assert.True(r.Events.IndexOf(started[1]) < r.Events.IndexOf(own[1]));
    }

    [Fact]
    public void ExtractionFrame_CarriesNoCamera_SoTheCameraCannotDecideOurTeam()
    {
        // Structural separation (DL-041): the extractor's view of a frame has PlayerCarIdx and no camera field
        var names = typeof(ExtractionFrame).GetProperties().Select(p => p.Name).ToList();
        Assert.Contains(nameof(ExtractionFrame.PlayerCarIdx), names);
        Assert.DoesNotContain(names, n => n.Contains("Cam", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Folds the recorded drafts through the HIST-01 reducer (public API). <paramref name="userSlot"/>: the user's
    /// choice (<c>OwnEntryAssigned{User}</c>, as <c>TimelineRouter</c> writes it for <c>SetOwnEntry</c>) placed just before
    /// the extractor's Auto: the entry of that slot, or −1 for an explicit clear (DL-021); null = no choice.
    /// <paramref name="resolveAuto"/>: the Auto draft gets the entry of its <c>CarIdx</c> slot at that moment
    /// (<see cref="RaceReducer.ResolveEntryId"/>), the resolution 05 §3.1 gives every extractor event.
    /// </summary>
    private static RaceHistoryState FoldOwn(Recorder r, int? userSlot, bool resolveAuto)
    {
        var state = RaceHistoryState.Empty(new TimelineInfo { TimelineId = Guid.NewGuid(), RaceKey = r.B.Extractor!.LiveRaceKey });
        long seq = 0;
        foreach (var draft in r.Events)
        {
            var d = draft;
            if (d.Kind == RaceEventKind.OwnEntryAssigned)
            {
                if (userSlot is int slot)
                {
                    int entry = slot >= 0 ? state.EntryIdByCarIdx[slot] : -1;
                    var user = RaceEventDraft.Create(RaceEventKind.OwnEntryAssigned, d.Header.SessionTime, d.Header.SessionNum, entry, -1,
                        ValueOrigin.Manual, EventQuality.None, new OwnEntryAssignedPayload { PreviousEntryId = -1, Source = OwnEntrySource.User },
                        null, d.Source);
                    state = RaceReducer.Apply(state, RaceEvent.FromDraft(user, ++seq));
                }
                if (resolveAuto) d.Header = d.Header with { EntryId = RaceReducer.ResolveEntryId(state, -1, d.Header.CarIdx) };
            }
            state = RaceReducer.Apply(state, RaceEvent.FromDraft(d, ++seq));
        }
        return state;
    }

    /// <summary>
    /// SC-21 (team race, the player drives car 3, the camera goes to another car every 5 s) with one more camera switch,
    /// to car <paramref name="camera"/>, in the very first frame: SC-21 alone starts with the camera on the player's car,
    /// so a test on it cannot tell "Auto from PlayerCarIdx" from "Auto from the camera" when Auto comes in the first frame.
    /// </summary>
    internal static RaceSimulator Sc21CameraAwayFromTheStart(int camera = 5)
    {
        var sim = EnduranceScenarios.Get("SC-21").Create();
        sim.Events.Add(new SimEvent { Kind = SimEventKind.Camera, At = 0.5 / RaceSimulator.Hz, CarIdx = camera });
        return sim;
    }

    [Fact]
    public void OwnEntryAuto_InTheHistoryReducer_IsTheEntryOfPlayerCarIdx_AndNeverOverridesTheUsersChoice()
    {
        var r = new Recorder(Sc21CameraAwayFromTheStart(5)); // player in car 3; the camera on car 5 from the first frame
        r.Run(1.0 / RaceSimulator.Hz);
        Assert.Equal(5, r.B.LiveSample!.CameraCarIdx); // the camera really is elsewhere when the Auto is written
        Assert.Equal(3, r.B.LiveSample.PlayerCarIdx);
        AssertAuto(Assert.Single(r.Of(RaceEventKind.OwnEntryAssigned)), 3);
        r.Run(60);
        AssertAuto(Assert.Single(r.Of(RaceEventKind.OwnEntryAssigned)), 3);

        // Auto alone: our team = the entry in slot 3 — not the entry of car 5 or of any other car the camera showed
        var auto = FoldOwn(r, userSlot: null, resolveAuto: true);
        Assert.Equal(auto.EntryIdByCarIdx[3], auto.OwnEntryId);
        Assert.NotEqual(auto.EntryIdByCarIdx[5], auto.OwnEntryId);
        Assert.Equal(OwnEntrySource.Auto, auto.OwnEntrySource);
        Assert.Equal(EntryKey.Team(EnduranceScenarios.TeamId(3)), auto.Entries[auto.OwnEntryId!.Value].Identity.Key);

        // The user chose car 5 before the Auto arrived: the choice stands (HIST-01 rule), resolved Auto or not
        foreach (bool resolve in new[] { true, false })
        {
            var user = FoldOwn(r, userSlot: 5, resolveAuto: resolve);
            Assert.Equal(user.EntryIdByCarIdx[5], user.OwnEntryId);
            Assert.Equal(OwnEntrySource.User, user.OwnEntrySource);
        }

        // An explicit clear by the user (EntryId −1, DL-021) is a decision too: Auto does not fill it
        var cleared = FoldOwn(r, userSlot: -1, resolveAuto: true);
        Assert.Null(cleared.OwnEntryId);
        Assert.Equal(OwnEntrySource.User, cleared.OwnEntrySource);
    }

    [Fact(Skip = "BLOCKED (TEL-03-f1, outside the task's files): IdentityReducer.OwnEntryAssigned (HIST-01) takes the Auto entry from "
        + "Header.EntryId only and does not resolve the CarIdx slot through RaceReducer.ResolveEntryId as the other extractor events "
        + "are resolved (05 §3.1); the extractor cannot know EntryId. Remove Skip when HIST-01 resolves it.")]
    public void OwnEntryAuto_FromTheExtractor_SetsOwnEntryId_InTheFoldAsWritten()
    {
        var r = new Recorder(Sc21CameraAwayFromTheStart(5));
        r.Run(60);
        var s = r.Fold(); // the drafts exactly as the extractor wrote them
        Assert.Equal(s.EntryIdByCarIdx[3], s.OwnEntryId);
        Assert.Equal(OwnEntrySource.Auto, s.OwnEntrySource);
    }
}
