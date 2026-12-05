using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.Telemetry.Engines;
using Xunit;

namespace ApexHUD.Tests.RaceControl.Pit;

/// <summary>
/// PIT-01 (T-EXT-03, T-EXT-04, B-02): PitStateTracker writes the transitions of a pit visit into the frame buffer
/// (01 §3.2, 05 §5, 07 §4.1). Expected values are scenario parameters and hand arithmetic on them (12 §3 (б), (д)):
/// the script runs at 60 Hz, update k is at <c>T0 + k/60</c>, a rolling car advances 0.0002 of a lap per update
/// (1 m on a 5000 m lap), and the lap number is the integer part of its progress. Nothing is taken from the tracker.
/// Every script also drives a twin tracker through the overload without a buffer and checks after each update that
/// phases, counters and the visit record are identical (12 §3 (в)): the buffer does not change behaviour.
/// Surfaces: -1 not in world, 1 in pit stall, 2 approaching pits / pit road, 3 on track.
/// </summary>
[Collection("AllocationSensitive")] // DL-020, QA-12: zero-allocation assertions run without parallel tests
public class PitVisitEventsTests
{
    private const int Car = 5;
    private const double T0 = 1000.0;
    private const double Hz = 60.0;
    private const double TrackMeters = 5000.0;
    private const double Step = 0.0002;  // lap fraction per rolling update
    private const int SessionNum = 2;
    private const double TimeTol = 1e-6;
    private const double PctTol = 1e-6;  // CarIdxLapDistPct is a float

    /// <summary>Session time of update k.</summary>
    private static double At(int k) => T0 + k / Hz;

    /// <summary>One scripted car (slot <see cref="Car"/>) at 60 Hz; the other slots are not in the world.</summary>
    private sealed class Run
    {
        public readonly PitStateTracker T = new();
        public readonly PitStateTracker Twin = new();
        public readonly RaceEventBuffer Buffer = new();
        public readonly List<RaceEventDraft> Events = new();
        /// <summary>Update index at which each entry of <see cref="Events"/> was written.</summary>
        public readonly List<int> EmittedAt = new();
        private readonly int[] _surface = new int[64];
        private readonly bool[] _pit = new bool[64];
        private readonly int[] _lap = new int[64];
        private readonly float[] _pct = new float[64];
        public int K;          // last update index
        private int _rolled;   // rolling updates so far
        public bool Player;

        public Run()
        {
            Array.Fill(_surface, -1);
            Array.Fill(_pct, -1f);
        }

        /// <summary>Progress = 3.85 + rolled·0.0002: lap 3 at fraction 0.85 before the first update.</summary>
        private double Progress => 3.85 + _rolled * Step;

        /// <summary>
        /// <paramref name="frames"/> updates in one state. The car rolls unless it stands in the box (surface 1);
        /// <paramref name="moving"/> overrides that.
        /// </summary>
        public void Hold(int surface, bool onPitRoad, int frames, bool? moving = null, bool service = false,
            float tow = 0f, bool garage = false, bool? inStall = null)
        {
            var inputs = new PlayerPitInputs(Player ? Car : -1, garage, service, tow, inStall);
            bool rolls = moving ?? surface != 1;
            for (int f = 0; f < frames; f++)
            {
                K++;
                if (rolls) _rolled++;
                double p = Progress;
                _surface[Car] = surface;
                _pit[Car] = onPitRoad;
                _lap[Car] = (int)Math.Floor(p);
                _pct[Car] = (float)(p - Math.Floor(p));
                double now = At(K);

                Buffer.Clear(); // start of a frame, as in SnapshotBuilder.Build
                T.Update(now, _surface, _pit, _lap, _pct, TrackMeters, inputs, Buffer, SessionNum);
                foreach (var e in Buffer.Items)
                {
                    Events.Add(e);
                    EmittedAt.Add(K);
                }
                Twin.Update(now, _surface, _pit, _lap, _pct, TrackMeters, inputs);
                AssertSameAsTwin();
            }
        }

        /// <summary>No updates for <paramref name="frames"/> sixtieths of a second.</summary>
        public void Gap(int frames) => K += frames;

        /// <summary>Track 2 s, lead-in 1 s, pit lane 5 s: the first update on pit road is k + 181.</summary>
        public void DriveIn()
        {
            Hold(3, false, 120);
            Hold(2, false, 60);
            Hold(2, true, 300);
        }

        public RaceEventKind[] Kinds() => Events.Select(e => e.Kind).ToArray();
        public RaceEventDraft Single(RaceEventKind kind) => Assert.Single(Events, e => e.Kind == kind);

        private void AssertSameAsTwin()
        {
            for (int i = 0; i < PitStateTracker.MaxCars; i++)
            {
                Assert.Equal(Twin.Phase(i), T.Phase(i));
                Assert.Equal(Twin.Stops(i), T.Stops(i));
                Assert.Equal(Twin.DriveThroughs(i), T.DriveThroughs(i));
                Assert.Equal(Twin.TowsOrResets(i), T.TowsOrResets(i));
                Assert.Equal(Twin.LastVisit(i), T.LastVisit(i));
                Assert.Equal(Twin.LastStopSeconds(i), T.LastStopSeconds(i));
                Assert.Equal(Twin.InPits(i), T.InPits(i));
                Assert.Equal(Twin.StintStartLap(i), T.StintStartLap(i));
                Assert.Equal(Twin.StintStartTime(i), T.StintStartTime(i));
                Assert.Equal(Twin.StintFromPit(i), T.StintFromPit(i));
                Assert.Equal(Twin.VisitNumber(i), T.VisitNumber(i));
                Assert.Equal(Twin.VisitOpen(i), T.VisitOpen(i));
                Assert.Equal(Twin.VisitEntryTime(i), T.VisitEntryTime(i));
                Assert.Equal(Twin.VisitStallStart(i), T.VisitStallStart(i));
                Assert.Equal(Twin.VisitStallEnd(i), T.VisitStallEnd(i));
                Assert.Equal(Twin.VisitStationarySeconds(i), T.VisitStationarySeconds(i));
                Assert.Equal(Twin.VisitExitTime(i), T.VisitExitTime(i));
            }
        }
    }

    private static void AssertHeader(in RaceEventDraft e, double time, ValueOrigin origin, EventQuality quality)
    {
        Assert.Equal(time, e.Header.SessionTime, TimeTol);
        Assert.Equal(SessionNum, e.Header.SessionNum);
        Assert.Equal(-1, e.Header.EntryId); // resolved by the history thread
        Assert.Equal(Car, e.Header.CarIdx);
        Assert.Equal(origin, e.Header.Origin);
        Assert.Equal(quality, e.Header.Quality);
        Assert.Equal(0, e.Header.Seq);
        Assert.Equal(RaceEventCatalog.CurrentSchemaVersion, e.Header.SchemaVersion);
    }

    private static readonly RaceEventKind[] FullOrder =
    [
        RaceEventKind.PitEntered, RaceEventKind.PitStallReached, RaceEventKind.PitStallLeft,
        RaceEventKind.PitExited, RaceEventKind.PitVisitCompleted,
    ];

    // ---------------------------------------------------------------- thresholds (07 §4.1 literals)

    [Fact]
    public void Thresholds_are_the_phase_2_values()
    {
        Assert.Equal(1.0, PitStateTracker.MinStopSeconds);
        Assert.Equal(0.5, PitStateTracker.StillToleranceMeters);
        Assert.Equal(0.5, PitStateTracker.ExitConfirmSeconds);
        Assert.Equal(2.0, PitStateTracker.MaxUpdateGapSeconds);
    }

    // ---------------------------------------------------------------- T-EXT-03: order and fields

    [Fact]
    public void Rival_stop_writes_entry_stall_exit_and_summary_in_order_with_times_and_lap_fractions()
    {
        var r = new Run();
        r.DriveIn();                 // entry at k = 181: progress 3.85 + 181·0.0002 = 3.8862
        r.Hold(1, true, 1500);       // k 481…1980 standing at 3.85 + 480·0.0002 = 3.946
        r.Hold(2, true, 360);        // k 1981…2340, rolled 481…840
        r.Hold(2, false, 60);        // exit at k = 2341: 3.85 + 841·0.0002 = 4.0182 → lap 4, fraction 0.0182
        r.Hold(3, false, 120);

        Assert.Equal(FullOrder, r.Kinds());
        Assert.All(r.Events, e => Assert.Equal(Car, e.Header.CarIdx));

        var entered = r.Events[0];
        AssertHeader(entered, At(181), ValueOrigin.Observed, EventQuality.None); // 1003.016667
        var pe = entered.PayloadAs<PitTransitionPayload>();
        Assert.Equal(1, pe.VisitNumber);
        Assert.Equal(3, pe.Lap);
        Assert.Equal(0.8862, pe.LapDistPct, PctTol);
        Assert.Equal(181, r.EmittedAt[0]);

        var reached = r.Events[1];
        AssertHeader(reached, At(481), ValueOrigin.Observed, EventQuality.None); // stall start 1008.016667
        var pr = reached.PayloadAs<PitTransitionPayload>();
        Assert.Equal(1, pr.VisitNumber);
        Assert.Equal(3, pr.Lap);
        Assert.Equal(0.946, pr.LapDistPct, PctTol);
        Assert.Equal(StallDetection.StationaryInferred, pr.Stall);
        // Written once standing still reached MinStopSeconds = 1 s (60 updates; one more if the float sum rounds down)
        Assert.InRange(r.EmittedAt[1], 481 + 60, 481 + 61);

        var left = r.Events[2];
        AssertHeader(left, At(1980), ValueOrigin.Observed, EventQuality.None); // last still update: 1033.0
        var pl = left.PayloadAs<PitTransitionPayload>();
        Assert.Equal(1, pl.VisitNumber);
        Assert.Equal(1499 / Hz, pl.StationarySeconds, TimeTol); // 24.983333 s
        Assert.Equal(StallDetection.StationaryInferred, pl.Stall);
        Assert.Equal(1981, r.EmittedAt[2]); // the first update out of the box

        var exited = r.Events[3];
        AssertHeader(exited, At(2341), ValueOrigin.Observed, EventQuality.None); // 1039.016667, first moment off pit road
        var px = exited.PayloadAs<PitTransitionPayload>();
        Assert.Equal(1, px.VisitNumber);
        Assert.Equal(4, px.Lap);
        Assert.Equal(0.0182, px.LapDistPct, PctTol);
        Assert.True(double.IsNaN(px.ReferencePassSeconds)); // R_sec is the extractor's (TEL-03)
        // Confirmed after ExitConfirmSeconds = 0.5 s off pit road (30 updates; one more if the float sum rounds down)
        Assert.InRange(r.EmittedAt[3], 2341 + 30, 2341 + 31);

        var done = r.Events[4];
        AssertHeader(done, At(2341), ValueOrigin.Observed, EventQuality.None);
        Assert.Equal(r.EmittedAt[3], r.EmittedAt[4]);
        var c = done.PayloadAs<PitVisitCompletedPayload>();
        Assert.Equal(1, c.VisitNumber);
        Assert.Equal(VisitKind.Stop, c.Kind);
        Assert.Equal(StallDetection.StationaryInferred, c.Stall);
        Assert.Equal(1003.0166667, c.EntryTime, TimeTol);
        Assert.Equal(0.8862, c.EntryLapPct, PctTol);
        Assert.Equal(3, c.EntryLap);
        Assert.Equal(1008.0166667, c.StallStart, TimeTol);
        Assert.Equal(1033.0, c.StallEnd, TimeTol);
        Assert.Equal(24.9833333, c.StationarySeconds, TimeTol);
        Assert.Equal(1039.0166667, c.ExitTime, TimeTol);
        Assert.Equal(0.0182, c.ExitLapPct, PctTol);
        Assert.Equal(4, c.ExitLap);
        Assert.Equal(36.0, c.LaneSeconds, TimeTol); // Λ = (2341 − 181) / 60
        Assert.True(double.IsNaN(c.ReferencePassSeconds));
        Assert.True(double.IsNaN(c.LaneLossSeconds));

        // Phase 2 view of the same visit is unchanged
        Assert.Equal(1, r.T.Stops(Car));
        Assert.Equal(0, r.T.DriveThroughs(Car));
        Assert.Equal(PitVisitKind.Stop, r.T.LastVisit(Car));
        Assert.Equal(1, r.T.VisitNumber(Car));
        Assert.False(r.T.VisitOpen(Car));
        Assert.Equal(1039.0166667, r.T.VisitExitTime(Car), TimeTol);
    }

    [Fact]
    public void Drive_through_writes_entry_exit_and_summary_without_stall_events()
    {
        var r = new Run();
        r.DriveIn();                 // entry at k = 181
        r.Hold(2, true, 600);        // k 481…1080, rolling through
        r.Hold(2, false, 60);        // exit at k = 1081
        r.Hold(3, false, 60);

        Assert.Equal(new[] { RaceEventKind.PitEntered, RaceEventKind.PitExited, RaceEventKind.PitVisitCompleted }, r.Kinds());
        var c = r.Single(RaceEventKind.PitVisitCompleted).PayloadAs<PitVisitCompletedPayload>();
        Assert.Equal(VisitKind.DriveThrough, c.Kind);
        Assert.Equal(StallDetection.Unknown, c.Stall);
        Assert.True(double.IsNaN(c.StallStart));
        Assert.True(double.IsNaN(c.StallEnd));
        Assert.Equal(0.0, c.StationarySeconds);
        Assert.Equal(15.0, c.LaneSeconds, TimeTol); // (1081 − 181) / 60
        Assert.Equal(1, r.T.DriveThroughs(Car));
        Assert.Equal(0, r.T.Stops(Car));
    }

    [Fact]
    public void Own_service_stop_is_measured_and_maps_ServiceStop_to_Stop()
    {
        var r = new Run { Player = true };
        r.DriveIn();
        r.Hold(1, true, 600, service: true, inStall: true); // k 481…1080
        r.Hold(2, true, 120);
        r.Hold(2, false, 60);                               // exit at k = 1201
        r.Hold(3, false, 60);

        Assert.Equal(FullOrder, r.Kinds());
        Assert.Equal(ValueOrigin.Observed, r.Events[0].Header.Origin);
        Assert.Equal(ValueOrigin.Measured, r.Events[1].Header.Origin);
        Assert.Equal(StallDetection.OwnStallMeasured, r.Events[1].PayloadAs<PitTransitionPayload>().Stall);
        Assert.Equal(ValueOrigin.Measured, r.Events[2].Header.Origin);
        Assert.Equal(ValueOrigin.Observed, r.Events[3].Header.Origin);
        var done = r.Events[4];
        Assert.Equal(ValueOrigin.Measured, done.Header.Origin);
        var c = done.PayloadAs<PitVisitCompletedPayload>();
        Assert.Equal(VisitKind.Stop, c.Kind);
        Assert.Equal(StallDetection.OwnStallMeasured, c.Stall);
        Assert.Equal(599 / Hz, c.StationarySeconds, TimeTol); // 9.983333 s
        Assert.Equal(PitVisitKind.ServiceStop, r.T.LastVisit(Car));
    }

    [Fact]
    public void Two_still_intervals_in_one_visit_give_one_stall_pair_and_their_sum()
    {
        var r = new Run();
        r.DriveIn();                               // entry at k = 181
        r.Hold(1, true, 180);                      // k 481…660 still: interval (660 − 481)/60 = 179/60
        r.Hold(1, true, 30, moving: true);         // k 661…690 creeping in the box: each update moves 1 m > 0.5 m
        r.Hold(1, true, 120);                      // k 691…810 still at the position of k 690: (810 − 690)/60 = 2 s
        r.Hold(2, true, 60);
        r.Hold(2, false, 60);
        r.Hold(3, false, 60);

        Assert.Equal(FullOrder, r.Kinds());
        var left = r.Single(RaceEventKind.PitStallLeft);
        Assert.Equal(At(810), left.Header.SessionTime, TimeTol);
        Assert.Equal(299 / Hz, left.PayloadAs<PitTransitionPayload>().StationarySeconds, TimeTol); // 179/60 + 120/60
        var c = r.Single(RaceEventKind.PitVisitCompleted).PayloadAs<PitVisitCompletedPayload>();
        Assert.Equal(At(481), c.StallStart, TimeTol);
        Assert.Equal(At(810), c.StallEnd, TimeTol);
        Assert.Equal(4.9833333, c.StationarySeconds, TimeTol);
        Assert.Equal(VisitKind.Stop, c.Kind);
        Assert.Equal(1, r.T.Stops(Car)); // phase 2: still one stop
    }

    [Fact]
    public void Visits_are_numbered_per_car_and_each_kind_appears_once_per_visit()
    {
        var r = new Run();
        r.DriveIn();
        r.Hold(1, true, 300);
        r.Hold(2, true, 60);
        r.Hold(2, false, 60);
        r.Hold(3, false, 600);
        r.DriveIn();
        r.Hold(2, true, 300);
        r.Hold(2, false, 60);
        r.Hold(3, false, 60);

        Assert.Equal(FullOrder.Concat(new[] { RaceEventKind.PitEntered, RaceEventKind.PitExited, RaceEventKind.PitVisitCompleted }),
            r.Kinds());
        var keys = r.Events.Select(e => (e.Kind, Visit: e.Kind == RaceEventKind.PitVisitCompleted
            ? e.PayloadAs<PitVisitCompletedPayload>().VisitNumber
            : e.PayloadAs<PitTransitionPayload>().VisitNumber)).ToArray();
        Assert.Equal(keys.Length, keys.Distinct().Count()); // natural keys (EntryId, kind, visit) do not repeat
        Assert.Equal(new[] { 1, 1, 1, 1, 1, 2, 2, 2 }, keys.Select(k => k.Visit).ToArray());
        Assert.Equal(VisitKind.DriveThrough, r.Events[^1].PayloadAs<PitVisitCompletedPayload>().Kind);
        Assert.Equal(2, r.T.VisitNumber(Car));
    }

    [Fact]
    public void Short_exit_dropout_does_not_split_the_visit()
    {
        var r = new Run();
        r.DriveIn();
        r.Hold(1, true, 120);
        r.Hold(2, true, 60);
        r.Hold(2, false, 6);   // 0.1 s off pit road (< ExitConfirmSeconds)
        r.Hold(2, true, 60);
        r.Hold(2, false, 60);
        r.Hold(3, false, 60);

        Assert.Equal(FullOrder, r.Kinds());
        Assert.Equal(1, r.T.VisitNumber(Car));
    }

    // ---------------------------------------------------------------- T-EXT-04: Garage and Unknown

    [Fact]
    public void Rival_leaving_the_world_on_pit_road_completes_the_visit_as_Garage()
    {
        var r = new Run();
        r.DriveIn();                  // entry at k = 181
        r.Hold(1, true, 300);         // k 481…780
        r.Hold(-1, false, 60);        // k 781: not in the world

        Assert.Equal(new[] { RaceEventKind.PitEntered, RaceEventKind.PitStallReached, RaceEventKind.PitStallLeft,
            RaceEventKind.PitVisitCompleted }, r.Kinds());
        var left = r.Single(RaceEventKind.PitStallLeft);
        Assert.Equal(At(780), left.Header.SessionTime, TimeTol);
        Assert.Equal(299 / Hz, left.PayloadAs<PitTransitionPayload>().StationarySeconds, TimeTol);
        var done = r.Single(RaceEventKind.PitVisitCompleted);
        AssertHeader(done, At(781), ValueOrigin.Observed, EventQuality.None);
        var c = done.PayloadAs<PitVisitCompletedPayload>();
        Assert.Equal(VisitKind.Garage, c.Kind);
        Assert.Equal(1003.0166667, c.EntryTime, TimeTol);
        Assert.True(double.IsNaN(c.ExitTime));
        Assert.True(double.IsNaN(c.ExitLapPct));
        Assert.True(double.IsNaN(c.LaneSeconds));
        Assert.Equal(4.9833333, c.StationarySeconds, TimeTol);
        int written = r.Events.Count;

        // Back in the box from the garage and out again: not a visit (07 §4.1), no events
        r.Hold(1, true, 120);
        r.Hold(2, true, 60);
        r.Hold(2, false, 60);
        r.Hold(3, false, 60);
        Assert.Equal(written, r.Events.Count);
        Assert.Equal(1, r.T.VisitNumber(Car));
        Assert.Equal(1, r.T.Stops(Car));
        Assert.Equal(0, r.T.TowsOrResets(Car));
    }

    [Fact]
    public void Own_car_in_garage_completes_the_visit_as_measured_Garage()
    {
        var r = new Run { Player = true };
        r.DriveIn();
        r.Hold(2, true, 30, garage: true);

        Assert.Equal(new[] { RaceEventKind.PitEntered, RaceEventKind.PitVisitCompleted }, r.Kinds());
        var done = r.Single(RaceEventKind.PitVisitCompleted);
        AssertHeader(done, At(481), ValueOrigin.Measured, EventQuality.None);
        Assert.Equal(VisitKind.Garage, done.PayloadAs<PitVisitCompletedPayload>().Kind);
    }

    [Fact]
    public void Exit_in_an_update_gap_longer_than_2_s_completes_the_visit_as_Unknown()
    {
        var r = new Run();
        r.DriveIn();                  // entry at k = 181
        r.Hold(1, true, 300);         // k 481…780 still
        r.Gap(150);                   // next update k = 931: 151/60 = 2.517 s after k = 780
        r.Hold(3, false, 120);        // on the track at fraction 3.85 + 481·0.0002 = 3.9462

        Assert.Equal(FullOrder, r.Kinds());
        var left = r.Single(RaceEventKind.PitStallLeft);
        AssertHeader(left, At(780), ValueOrigin.Observed, EventQuality.AfterGap);
        Assert.Equal(299 / Hz, left.PayloadAs<PitTransitionPayload>().StationarySeconds, TimeTol);
        var exited = r.Single(RaceEventKind.PitExited);
        AssertHeader(exited, At(931), ValueOrigin.Observed, EventQuality.AfterGap); // first update after the gap
        Assert.Equal(0.9462, exited.PayloadAs<PitTransitionPayload>().LapDistPct, PctTol);
        var done = r.Single(RaceEventKind.PitVisitCompleted);
        AssertHeader(done, At(931), ValueOrigin.Observed, EventQuality.AfterGap);
        var c = done.PayloadAs<PitVisitCompletedPayload>();
        Assert.Equal(VisitKind.Unknown, c.Kind);
        Assert.Equal(1015.5166667, c.ExitTime, TimeTol);
        Assert.True(double.IsNaN(c.LaneSeconds)); // the exit moment is not known
        Assert.Equal(StallDetection.StationaryInferred, c.Stall);

        // Phase 2: the stop counted while standing; the visit is not classified
        Assert.Equal(1, r.T.Stops(Car));
        Assert.Equal(PitVisitKind.None, r.T.LastVisit(Car));
    }

    [Fact]
    public void Exit_after_a_gap_of_at_most_2_s_is_still_an_observed_exit()
    {
        var r = new Run();
        r.DriveIn();                  // entry at k = 181
        r.Hold(1, true, 300);         // k 481…780
        r.Gap(90);                    // next update k = 871: 91/60 = 1.517 s after k = 780
        r.Hold(3, false, 120);

        Assert.Equal(FullOrder, r.Kinds());
        Assert.All(r.Events, e => Assert.Equal(EventQuality.None, e.Header.Quality));
        var c = r.Single(RaceEventKind.PitVisitCompleted).PayloadAs<PitVisitCompletedPayload>();
        Assert.Equal(VisitKind.Stop, c.Kind);
        Assert.Equal(At(871), c.ExitTime, TimeTol);
        Assert.Equal(11.5, c.LaneSeconds, TimeTol); // (871 − 181) / 60
        Assert.Equal(PitVisitKind.Stop, r.T.LastVisit(Car));
    }

    [Fact]
    public void Entry_in_an_update_gap_opens_a_partial_visit_that_completes_as_Unknown()
    {
        var r = new Run();
        r.Hold(3, false, 120);        // k 1…120 on the track
        r.Gap(150);                   // next update k = 271
        r.Hold(2, true, 300);         // found on pit road at 3.85 + 121·0.0002 = 3.8742
        r.Hold(2, false, 60);         // exit at k = 571
        r.Hold(3, false, 60);

        Assert.Equal(new[] { RaceEventKind.PitEntered, RaceEventKind.PitExited, RaceEventKind.PitVisitCompleted }, r.Kinds());
        const EventQuality partial = EventQuality.AfterGap | EventQuality.Partial;
        var entered = r.Events[0];
        AssertHeader(entered, At(271), ValueOrigin.Observed, partial);
        Assert.Equal(0.8742, entered.PayloadAs<PitTransitionPayload>().LapDistPct, PctTol);
        AssertHeader(r.Events[1], At(571), ValueOrigin.Observed, partial);
        var done = r.Events[2];
        AssertHeader(done, At(571), ValueOrigin.Observed, partial);
        var c = done.PayloadAs<PitVisitCompletedPayload>();
        Assert.Equal(VisitKind.Unknown, c.Kind);
        Assert.True(double.IsNaN(c.LaneSeconds)); // the entry moment is not known
        Assert.Equal(0, r.T.DriveThroughs(Car)); // phase 2 does not count it
    }

    // ---------------------------------------------------------------- tow / reset and non-visits

    [Fact]
    public void Own_tow_to_the_box_is_one_measured_TowOrReset_visit()
    {
        var r = new Run { Player = true };
        r.Hold(3, false, 120);                       // k 1…120
        r.Hold(3, false, 120, tow: 25f);             // k 121…240: tow timer
        r.Hold(1, true, 180, inStall: true);         // k 241…420: in the box
        r.Hold(2, true, 60);
        r.Hold(2, false, 60);                        // exit at k = 481
        r.Hold(3, false, 60);

        Assert.Equal(FullOrder, r.Kinds());
        AssertHeader(r.Events[0], At(241), ValueOrigin.Observed, EventQuality.None);
        var done = r.Single(RaceEventKind.PitVisitCompleted);
        AssertHeader(done, At(481), ValueOrigin.Measured, EventQuality.None);
        var c = done.PayloadAs<PitVisitCompletedPayload>();
        Assert.Equal(VisitKind.TowOrReset, c.Kind);
        Assert.Equal(StallDetection.OwnStallMeasured, c.Stall);
        Assert.Equal(4.0, c.LaneSeconds, TimeTol); // (481 − 241) / 60
        Assert.Equal(1, r.T.TowsOrResets(Car));
        Assert.Equal(0, r.T.Stops(Car));
    }

    [Fact]
    public void Rival_reset_into_the_box_is_one_visit_and_leaving_and_rejoining_there_is_not_another()
    {
        var r = new Run();
        r.Hold(3, false, 120);        // k 1…120
        r.Hold(1, true, 120);         // k 121: in the box one update after the track
        r.Hold(-1, false, 60);        // k 241…300: leaves the world from the box
        r.Hold(1, true, 120);         // k 301…420: back in the box (same return, not counted again)
        r.Hold(2, true, 60);
        r.Hold(2, false, 60);
        r.Hold(3, false, 60);

        Assert.Equal(new[] { RaceEventKind.PitEntered, RaceEventKind.PitStallReached, RaceEventKind.PitStallLeft,
            RaceEventKind.PitVisitCompleted }, r.Kinds());
        AssertHeader(r.Events[0], At(121), ValueOrigin.Observed, EventQuality.None);
        var done = r.Single(RaceEventKind.PitVisitCompleted);
        AssertHeader(done, At(241), ValueOrigin.Observed, EventQuality.None);
        Assert.Equal(VisitKind.TowOrReset, done.PayloadAs<PitVisitCompletedPayload>().Kind);
        Assert.Equal(1, r.T.VisitNumber(Car));
        Assert.Equal(1, r.T.TowsOrResets(Car));

        // Driving on the track again; the next drive-in is visit 2
        r.DriveIn();
        r.Hold(2, false, 60);
        r.Hold(3, false, 60);
        Assert.Equal(2, r.T.VisitNumber(Car));
        Assert.Equal(VisitKind.DriveThrough, r.Events[^1].PayloadAs<PitVisitCompletedPayload>().Kind);
    }

    [Fact]
    public void Car_first_seen_on_pit_road_opens_no_visit()
    {
        var r = new Run();
        r.Hold(1, true, 120);         // pit start: first sighting in the box
        r.Hold(2, true, 120);
        r.Hold(2, false, 60);
        r.Hold(3, false, 60);

        Assert.Empty(r.Events);
        Assert.Equal(0, r.T.VisitNumber(Car));
        Assert.True(double.IsNaN(r.T.VisitEntryTime(Car)));
    }

    [Fact]
    public void ResetCar_forgets_the_visit_record()
    {
        var r = new Run();
        r.DriveIn();
        r.Hold(1, true, 120);
        Assert.Equal(1, r.T.VisitNumber(Car));
        Assert.True(r.T.VisitOpen(Car));

        r.T.ResetCar(Car);
        Assert.Equal(0, r.T.VisitNumber(Car));
        Assert.False(r.T.VisitOpen(Car));
        Assert.True(double.IsNaN(r.T.VisitEntryTime(Car)));
        Assert.True(double.IsNaN(r.T.VisitStallStart(Car)));
        Assert.Equal(0.0, r.T.VisitStationarySeconds(Car));
    }

    [Fact]
    public void Without_a_buffer_the_visit_record_is_kept_but_nothing_is_written()
    {
        var t = new PitStateTracker();
        var surface = new int[64];
        var pit = new bool[64];
        var lap = new int[64];
        var pct = new float[64];
        Array.Fill(surface, 3);
        int k = 0;
        void Step(int s, bool p, int frames)
        {
            for (int f = 0; f < frames; f++)
            {
                k++;
                surface[Car] = s;
                pit[Car] = p;
                t.Update(At(k), surface, pit, lap, pct, TrackMeters, new PlayerPitInputs(-1, false, false, 0f), events: null);
            }
        }
        Step(3, false, 60);
        Step(2, true, 120);   // entry at k = 61
        Step(3, false, 60);   // exit at k = 181
        Assert.Equal(1, t.VisitNumber(Car));
        Assert.Equal(At(61), t.VisitEntryTime(Car), TimeTol);
        Assert.Equal(At(181), t.VisitExitTime(Car), TimeTol);
    }

    // ---------------------------------------------------------------- B-02: no allocation

    [Fact]
    public void Updates_do_not_allocate_without_events_and_with_them()
    {
        var t = new PitStateTracker();
        var buffer = new RaceEventBuffer();
        var surface = new int[64];
        var pit = new bool[64];
        var lap = new int[64];
        var pct = new float[64];
        var none = new PlayerPitInputs(-1, false, false, 0f);
        int k = 0;

        void Frames(int s, bool p, int frames, bool rolls)
        {
            for (int f = 0; f < frames; f++)
            {
                k++;
                for (int i = 0; i < 64; i++)
                {
                    surface[i] = i == Car ? s : 3;
                    pit[i] = i == Car && p;
                    if (rolls || i != Car) pct[i] = (float)((0.01 * i + k * Step) % 1.0);
                    lap[i] = 3;
                }
                buffer.Clear();
                t.Update(At(k), surface, pit, lap, pct, TrackMeters, none, buffer, SessionNum);
            }
        }

        void Visit()
        {
            Frames(3, false, 60, true);
            Frames(2, true, 120, true);
            Frames(1, true, 120, false);
            Frames(2, true, 60, true);
            Frames(3, false, 60, true);
        }

        Visit(); // warm-up: JIT and first-call paths

        // 64 cars on the track, buffer given, no transition
        long before = GC.GetAllocatedBytesForCurrentThread();
        Frames(3, false, 600, true);
        long quiet = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0, buffer.Count);
        Assert.Equal(0, quiet);

        // Same without a buffer
        before = GC.GetAllocatedBytesForCurrentThread();
        for (int f = 0; f < 600; f++)
        {
            k++;
            t.Update(At(k), surface, pit, lap, pct, TrackMeters, none);
        }
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);

        // A full visit with its five events
        int visitsBefore = t.VisitNumber(Car);
        before = GC.GetAllocatedBytesForCurrentThread();
        Visit();
        long withEvents = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(visitsBefore + 1, t.VisitNumber(Car));
        Assert.Equal(0, withEvents);
    }
}
