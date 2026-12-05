using ApexHUD.Core.Telemetry;
using ApexHUD.Core.Telemetry.Engines;
using ApexHUD.Core.Telemetry.Simulation;
using ApexHUD.Tests.Support;
using Xunit;
using Xunit.Abstractions;

namespace ApexHUD.Tests;

/// <summary>
/// Pit / stint state machine. Expected values come from the scripted sequences themselves (what the car did),
/// or from the simulator's own internal state — never from the tracker's output.
/// Surfaces: -1 not in world, 0 off track, 1 in pit stall, 2 approaching pits / pit road, 3 on track.
/// </summary>
public class PitStateTests
{
    private readonly ITestOutputHelper _out;
    public PitStateTests(ITestOutputHelper output) => _out = output;

    private const int Car = 5;

    /// <summary>One scripted car at 60 Hz.</summary>
    private sealed class Script
    {
        public readonly PitStateTracker T = new();
        private readonly int[] _surface = new int[64];
        private readonly bool[] _pit = new bool[64];
        private readonly int[] _lap = new int[64];
        private readonly float[] _pct = new float[64];
        public double Now = 100;
        public int Lap = 3;
        public const double TrackMeters = 5000;
        public Script() => Array.Fill(_surface, -1);

        /// <summary>
        /// Holds a state for <paramref name="seconds"/> at 60 Hz. The car rolls at pit speed (16 m/s) unless it is
        /// standing in the box (surface 1); <paramref name="moving"/> overrides that.
        /// </summary>
        public void Hold(int surface, bool onPitRoad, double seconds, bool player = false, bool service = false,
            float tow = 0f, bool garage = false, bool? moving = null, bool? inStallFlag = null)
        {
            int frames = Math.Max(1, (int)Math.Round(seconds * 60));
            var inputs = new PlayerPitInputs(player ? Car : -1, garage, service, tow, inStallFlag);
            bool rolls = moving ?? surface != 1;
            for (int k = 0; k < frames; k++)
            {
                Now += 1.0 / 60;
                if (rolls) _pct[Car] = (float)((_pct[Car] + 16.0 / TrackMeters / 60) % 1.0);
                _surface[Car] = surface;
                _pit[Car] = onPitRoad;
                _lap[Car] = Lap;
                T.Update(Now, _surface, _pit, _lap, _pct, TrackMeters, inputs);
            }
        }

        /// <summary>No updates for a while (sim hitch, connection loss).</summary>
        public void Gap(double seconds) => Now += seconds;

        public PitPhase Phase => T.Phase(Car);
        public int Stops => T.Stops(Car);
        public int DriveThroughs => T.DriveThroughs(Car);
        public int Tows => T.TowsOrResets(Car);

        public void DriveIn()
        {
            Hold(3, false, 2);
            Hold(2, false, 1);   // lead-in
            Hold(2, true, 8);    // pit lane
        }

        public void DriveOut()
        {
            Hold(2, true, 6);
            Hold(2, false, 1);   // lead-out
            Hold(3, false, 3);
        }
    }

    [Fact]
    public void Normal_stop_goes_through_every_phase_and_counts_once_after_one_second_in_the_box()
    {
        var c = new Script();
        c.Hold(3, false, 2);
        Assert.Equal(PitPhase.OnTrack, c.Phase);
        c.Hold(2, false, 1);
        Assert.Equal(PitPhase.PitEntry, c.Phase);
        Assert.False(c.T.InPits(Car));
        c.Hold(2, true, 8);
        Assert.Equal(PitPhase.PitLane, c.Phase);
        Assert.True(c.T.InPits(Car));

        c.Hold(1, true, 0.5);
        Assert.Equal(PitPhase.PitStall, c.Phase);
        Assert.Equal(0, c.Stops); // half a second in the box is not a stop yet
        c.Hold(1, true, 24.5);
        Assert.Equal(1, c.Stops); // counted while still standing in the box

        c.Hold(2, true, 6);
        Assert.Equal(PitPhase.PitExit, c.Phase);
        c.Lap = 4;
        c.Hold(2, false, 1);
        Assert.Equal(PitPhase.PitExit, c.Phase);
        c.Hold(3, false, 3);
        Assert.Equal(PitPhase.OnTrack, c.Phase);

        Assert.Equal(1, c.Stops);
        Assert.Equal(0, c.DriveThroughs);
        Assert.Equal(0, c.Tows);
        Assert.Equal(PitVisitKind.Stop, c.T.LastVisit(Car));
        Assert.InRange(c.T.LastStopSeconds(Car), 24.9, 25.0); // 1500 frames in the box: last minus first = 24.983 s
        Assert.True(c.T.StintFromPit(Car));
        Assert.Equal(4, c.T.StintStartLap(Car)); // lap when the car left pit road
    }

    [Fact]
    public void Drive_through_is_not_a_stop()
    {
        var c = new Script();
        c.DriveIn();
        c.Hold(2, true, 12);
        c.DriveOut();
        Assert.Equal(0, c.Stops);
        Assert.Equal(1, c.DriveThroughs);
        Assert.Equal(PitVisitKind.DriveThrough, c.T.LastVisit(Car));
        Assert.True(c.T.StintFromPit(Car));
    }

    [Fact]
    public void Touching_the_box_for_less_than_a_second_is_a_drive_through()
    {
        var c = new Script();
        c.DriveIn();
        c.Hold(1, true, 0.5);
        c.DriveOut();
        Assert.Equal(0, c.Stops);
        Assert.Equal(1, c.DriveThroughs);
    }

    /// <summary>
    /// Found on real recordings: iRacing reports the box area (InPitStall) while a car is still rolling, so a slow
    /// pass through it could last over a second. Only standing still makes a stop.
    /// </summary>
    [Fact]
    public void Rolling_through_the_box_area_without_stopping_is_a_drive_through()
    {
        var c = new Script();
        c.DriveIn();
        c.Hold(1, true, 2.5, moving: true);
        Assert.Equal(PitPhase.PitStall, c.Phase);
        c.DriveOut();
        Assert.Equal(0, c.Stops);
        Assert.Equal(1, c.DriveThroughs);
    }

    [Fact]
    public void Stop_counts_from_the_moment_the_car_stands_still()
    {
        var c = new Script();
        c.DriveIn();
        c.Hold(1, true, 2.0, moving: true);  // rolls into the box area
        c.Hold(1, true, 0.9);                // stands still, not a second yet
        Assert.Equal(0, c.Stops);
        c.Hold(1, true, 0.2);
        Assert.Equal(1, c.Stops);
        c.Hold(1, true, 10);
        c.Hold(1, true, 1.5, moving: true);  // rolls out of the area
        c.DriveOut();
        // Standing time only (11.1 s), not the rolling in and out; the first rolling frame is within the tolerance
        Assert.InRange(c.T.LastStopSeconds(Car), 11.0, 11.15);
    }

    [Fact]
    public void Player_stall_flag_marks_the_box_even_where_the_surface_does_not()
    {
        var c = new Script();
        c.DriveIn();
        c.Hold(2, true, 5, player: true, inStallFlag: true, moving: false);
        Assert.Equal(PitPhase.PitStall, c.Phase);
        Assert.Equal(1, c.Stops);
        c.DriveOut();
        Assert.Equal(PitVisitKind.Stop, c.T.LastVisit(Car));
    }

    [Fact]
    public void Reset_frame_followed_by_the_tow_timer_is_one_tow()
    {
        var c = new Script();
        c.Hold(3, false, 5, player: true);
        c.Hold(1, true, 1.0 / 60, player: true);           // car already in the box ...
        c.Hold(1, true, 20, player: true, tow: 30f);        // ... and then the tow timer starts
        Assert.Equal(PitPhase.Tow, c.Phase);
        c.Hold(1, true, 3, player: true);
        c.DriveOut();
        Assert.Equal(1, c.Tows);
        Assert.Equal(0, c.Stops);

        c.Hold(3, false, 5, player: true);                  // drove on the track again: a new tow counts
        c.Hold(3, false, 10, player: true, tow: 20f);
        Assert.Equal(2, c.Tows);
    }

    [Fact]
    public void Pit_start_is_not_counted_but_starts_a_stint()
    {
        var c = new Script();
        c.Hold(1, true, 30);   // first seen in the box
        Assert.Equal(PitPhase.PitStall, c.Phase);
        c.Lap = 1;
        c.DriveOut();
        Assert.Equal(0, c.Stops);
        Assert.Equal(0, c.DriveThroughs);
        Assert.Equal(0, c.Tows);
        Assert.Equal(PitVisitKind.None, c.T.LastVisit(Car));
        Assert.True(c.T.StintFromPit(Car));
        Assert.Equal(1, c.T.StintStartLap(Car));
    }

    [Fact]
    public void Car_first_seen_on_pit_road_is_not_counted()
    {
        var c = new Script();
        c.Hold(2, true, 5);
        c.Hold(1, true, 20);
        c.DriveOut();
        Assert.Equal(0, c.Stops);
        Assert.Equal(0, c.DriveThroughs);
    }

    [Fact]
    public void Player_getting_in_the_car_from_the_garage_is_not_a_stop()
    {
        var c = new Script();
        c.Hold(-1, false, 5, player: true, garage: true);
        Assert.Equal(PitPhase.Garage, c.Phase);
        c.Hold(1, true, 10, player: true);
        Assert.Equal(PitPhase.PitStall, c.Phase);
        c.DriveOut();
        Assert.Equal(0, c.Stops);
        Assert.Equal(0, c.Tows);
    }

    [Fact]
    public void One_update_dropout_of_OnPitRoad_does_not_split_a_visit()
    {
        var c = new Script();
        c.DriveIn();
        c.Hold(2, false, 1.0 / 60);  // one update with CarIdxOnPitRoad = false
        c.Hold(2, true, 4);
        c.Hold(1, true, 20);
        c.DriveOut();
        Assert.Equal(1, c.Stops);
        Assert.Equal(0, c.DriveThroughs);
    }

    [Fact]
    public void Leaving_the_world_from_the_track_and_reappearing_in_the_box_is_a_tow_not_a_stop()
    {
        var c = new Script();
        c.Hold(3, false, 5);
        c.Hold(-1, false, 30);
        Assert.Equal(PitPhase.Garage, c.Phase);
        c.Hold(1, true, 10);
        Assert.Equal(1, c.Tows);
        Assert.Equal(PitVisitKind.TowOrReset, c.T.LastVisit(Car));
        c.DriveOut();
        Assert.Equal(0, c.Stops);
        Assert.Equal(0, c.DriveThroughs);
        Assert.Equal(1, c.Tows);
    }

    [Fact]
    public void Leaving_the_world_from_pit_road_is_not_a_tow()
    {
        var c = new Script();
        c.DriveIn();
        c.Hold(-1, false, 20);
        c.Hold(1, true, 5);
        Assert.Equal(0, c.Tows);
        Assert.Equal(0, c.Stops);
    }

    [Fact]
    public void Appearing_in_the_box_straight_from_the_track_is_a_reset()
    {
        var c = new Script();
        c.Hold(3, false, 5);
        c.Hold(1, true, 10);
        Assert.Equal(1, c.Tows);
        c.DriveOut();
        Assert.Equal(0, c.Stops); // standing in the box after a reset is not a pit stop
        Assert.Equal(0, c.DriveThroughs);
    }

    [Theory]
    [InlineData(3)]   // car still reported on track while the tow timer runs
    [InlineData(-1)]  // car removed from the world while towed
    public void Player_tow_is_counted_once(int surfaceWhileTowed)
    {
        var c = new Script();
        c.Hold(3, false, 5, player: true);
        c.Hold(surfaceWhileTowed, false, 20, player: true, tow: 15f);
        Assert.Equal(PitPhase.Tow, c.Phase);
        Assert.Equal(1, c.Tows);
        c.Hold(-1, false, 1, player: true);
        c.Hold(1, true, 10, player: true);
        c.DriveOut();
        Assert.Equal(1, c.Tows);
        Assert.Equal(0, c.Stops);
        Assert.Equal(0, c.DriveThroughs);
    }

    [Fact]
    public void Player_service_is_a_service_stop_and_a_box_stop_without_service_is_a_plain_stop()
    {
        var c = new Script();
        c.DriveIn();
        c.Hold(1, true, 2, player: true);
        c.Hold(1, true, 20, player: true, service: true);
        Assert.Equal(PitPhase.PitService, c.Phase);
        c.Hold(1, true, 2, player: true);
        Assert.Equal(PitPhase.PitStall, c.Phase);
        c.DriveOut();
        Assert.Equal(PitVisitKind.ServiceStop, c.T.LastVisit(Car));

        c.DriveIn(); // stop-and-go: stands in the box, no service
        c.Hold(1, true, 10, player: true);
        c.DriveOut();
        Assert.Equal(PitVisitKind.Stop, c.T.LastVisit(Car));
        Assert.Equal(2, c.Stops);
    }

    [Fact]
    public void Car_found_on_pit_road_after_an_update_gap_is_not_counted()
    {
        var c = new Script();
        c.Hold(3, false, 5);
        c.Gap(10);
        c.Hold(2, true, 3);
        c.Hold(1, true, 20);
        c.DriveOut();
        Assert.Equal(0, c.Stops);
        Assert.Equal(0, c.DriveThroughs);
    }

    [Fact]
    public void Visit_whose_exit_fell_in_an_update_gap_is_not_classified()
    {
        var c = new Script();
        c.DriveIn();
        c.Gap(30);
        c.Hold(3, false, 3);
        Assert.Equal(0, c.Stops);
        Assert.Equal(0, c.DriveThroughs); // it may have stopped: unknown, so neither
        Assert.Equal(PitVisitKind.None, c.T.LastVisit(Car));
        Assert.True(c.T.StintFromPit(Car));
    }

    [Fact]
    public void Overshooting_the_box_and_backing_in_is_one_stop()
    {
        var c = new Script();
        c.DriveIn();
        c.Hold(1, true, 0.5);
        c.Hold(2, true, 0.7);
        c.Hold(1, true, 20);
        c.DriveOut();
        Assert.Equal(1, c.Stops);
        Assert.Equal(0, c.DriveThroughs);
    }

    [Fact]
    public void ResetCar_forgets_the_history()
    {
        var c = new Script();
        c.DriveIn();
        c.Hold(1, true, 20);
        c.DriveOut();
        Assert.Equal(1, c.Stops);
        c.T.ResetCar(Car);
        Assert.Equal(0, c.Stops);
        Assert.Equal(PitPhase.Unknown, c.Phase);
        Assert.False(c.T.StintFromPit(Car));
        Assert.Equal(PitVisitKind.None, c.T.LastVisit(Car));
    }

    /// <summary>
    /// Simulator end-to-end: stops counted by the builder equal the stops the simulated cars made (read from the
    /// simulator's own state, not from the frames), and the phase agrees with where each car really is.
    /// </summary>
    [Fact]
    public void Simulated_pit_stops_are_counted_and_phased_like_the_simulator_ran_them()
    {
        var h = new PipelineHarness("pit-refuel");
        var trueStops = new Dictionary<int, int>();
        var wasStopped = new Dictionary<int, bool>();
        long checkedFrames = 0, phaseErrors = 0;
        h.Run(720, s =>
        {
            foreach (var c in h.Sim.Cars.Where(c => !c.IsSpectator))
            {
                bool stopped = c.StopRemaining > 0;
                if (stopped && !wasStopped.GetValueOrDefault(c.Idx)) trueStops[c.Idx] = trueStops.GetValueOrDefault(c.Idx) + 1;
                wasStopped[c.Idx] = stopped;

                var e = s.Standings.SelectMany(g => g.Drivers).FirstOrDefault(d => d.CarIdx == c.Idx);
                if (e == null) continue;
                checkedFrames++;
                // The simulator publishes PitstopActive while the player's car is serviced (as iRacing does), so
                // the player's stop is the more specific PitService phase; other cars only show the stall.
                var stoppedPhase = c.Idx == h.Sim.PlayerIdx ? PitPhase.PitService : PitPhase.PitStall;
                bool ok = stopped ? e.PitPhase == stoppedPhase
                    : c.OnPitRoad ? e.PitPhase is PitPhase.PitLane or PitPhase.PitExit or PitPhase.PitStall
                    : e.PitPhase is PitPhase.OnTrack or PitPhase.PitExit; // exit is confirmed 0.5 s after leaving pit road
                if (!ok) phaseErrors++;
            }
        });
        var last = h.Last!;
        foreach (var c in h.Sim.Cars.Where(c => !c.IsSpectator))
        {
            var e = ManualRace.Entry(last, c.Idx);
            Assert.Equal(trueStops.GetValueOrDefault(c.Idx), e.PitStops);
            Assert.Equal(0, e.DriveThroughs);
            Assert.Equal(0, e.TowsOrResets);
        }
        _out.WriteLine($"stops: {string.Join(", ", trueStops.Select(kv => $"car {kv.Key}={kv.Value}"))}; phase errors {phaseErrors}/{checkedFrames}");
        Assert.True(trueStops.Values.Sum() >= 2, "scenario should contain at least two stops");
        // The first frame in the box is still PitLane (the stall flag and StopRemaining change on the same tick but
        // the builder sees the stall one update later at most): allow one frame per stop.
        Assert.True(phaseErrors <= trueStops.Values.Sum() * 2, $"phase errors {phaseErrors}");
    }
}
