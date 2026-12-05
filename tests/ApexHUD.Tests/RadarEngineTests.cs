using ApexHUD.Core.Telemetry;
using ApexHUD.Core.Telemetry.Engines;

namespace ApexHUD.Tests;

/// <summary>
/// Radar engine. Positions are given in metres along a 5 000 m track; every expected value is worked out by hand in
/// the comments.
/// </summary>
public class RadarEngineTests
{
    private const float L = 5000f;
    private const int Me = 0;

    private sealed record Car(int Idx, float Meters, int Surface = 3, bool Pit = false, bool Eligible = true);

    private sealed class Rig
    {
        public readonly RadarEngine E = new();
        public double T = 100;
        public bool PlayerOnPit;
        public float TrackLength = L;
        public bool Driving = true;
        public int MySurface = 3;

        public RadarTelemetry Frame(CarProximityState spotter, float meMeters, params Car[] cars)
        {
            E.Begin(T, Me, Driving, PlayerOnPit, spotter, TrackLength);
            E.AddCar(Me, Pct(meMeters), MySurface, PlayerOnPit, true, "#FFFFFF");
            foreach (var c in cars) E.AddCar(c.Idx, Pct(c.Meters), c.Surface, c.Pit, c.Eligible, "#F5A623");
            return E.End();
        }

        private static float Pct(float m) => ((m % L) + L) % L / L;
    }

    private static RadarCar Get(RadarTelemetry r, int idx) => Assert.Single(r.Cars, c => c.CarIdx == idx);

    // ---------------------------------------------------------------- sides: only what the spotter allows

    [Fact]
    public void One_car_alongside_and_the_spotter_says_left_is_on_the_left()
    {
        var r = new Rig().Frame(CarProximityState.CarLeft, 1000, new Car(1, 1002));
        var c = Get(r, 1);
        Assert.Equal(RadarSide.Left, c.Side);
        Assert.InRange(c.DistanceMeters, 2f - 0.01f, 2f + 0.01f);
        Assert.Equal(CarProximityState.CarLeft, r.Proximity);
    }

    [Fact]
    public void Three_wide_takes_both_sides_but_puts_no_car_on_a_side()
    {
        // One car left and one right, but nothing says which is which: both stay unknown
        var r = new Rig().Frame(CarProximityState.CarLeftRight, 1000, new Car(1, 1001), new Car(2, 999));
        Assert.Equal(CarProximityState.CarLeftRight, r.Proximity);
        Assert.All(r.Cars, c => Assert.Equal(RadarSide.Unknown, c.Side));
    }

    [Fact]
    public void A_second_car_in_line_makes_the_side_ambiguous()
    {
        // Spotter: one car on the left. Two cars within the alongside window (2 m ahead, 4 m behind): either could be it.
        var r = new Rig().Frame(CarProximityState.CarLeft, 1000, new Car(1, 1002), new Car(2, 996));
        Assert.All(r.Cars, c => Assert.Equal(RadarSide.Unknown, c.Side));
    }

    [Fact]
    public void Two_cars_left_with_exactly_two_alongside_are_both_left()
    {
        var r = new Rig().Frame(CarProximityState.TwoCarsLeft, 1000, new Car(1, 1003), new Car(2, 998), new Car(3, 1030));
        Assert.Equal(RadarSide.Left, Get(r, 1).Side);
        Assert.Equal(RadarSide.Left, Get(r, 2).Side);
        Assert.Equal(RadarSide.Unknown, Get(r, 3).Side); // 30 m ahead: not alongside
    }

    [Fact]
    public void Spotter_call_without_a_car_in_the_window_assigns_nothing()
    {
        // Lap distance and the spotter disagree (car 8 m back on the inside of a corner): no side is invented
        var r = new Rig().Frame(CarProximityState.CarRight, 1000, new Car(1, 992));
        Assert.Equal(RadarSide.Unknown, Get(r, 1).Side);
        Assert.Equal(CarProximityState.CarRight, r.Proximity); // the spotter call itself is still shown
    }

    // ---------------------------------------------------------------- lanes, distances

    [Fact]
    public void Pit_lane_car_is_not_next_to_a_track_car_and_vice_versa()
    {
        var rig = new Rig();
        var r = rig.Frame(CarProximityState.Clear, 1000, new Car(1, 1000.5f, Surface: 2, Pit: true));
        Assert.Empty(r.Cars);
        Assert.Equal(999f, r.NearestAheadMeters);

        rig.PlayerOnPit = true;
        rig.T += 1.0 / 60;
        r = rig.Frame(CarProximityState.Clear, 1000, new Car(1, 1004, Surface: 2, Pit: true), new Car(2, 1001));
        var c = Get(r, 1); // the other pit-lane car is listed
        Assert.InRange(c.DistanceMeters, 4f - 0.01f, 4f + 0.01f);
        Assert.DoesNotContain(r.Cars, x => x.CarIdx == 2); // the track car beside the pit lane is not
    }

    [Fact]
    public void Off_track_car_is_listed_but_is_not_the_nearest_car_in_the_lane()
    {
        var r = new Rig().Frame(CarProximityState.Clear, 1000, new Car(1, 1005, Surface: 0), new Car(2, 1020));
        Assert.True(Get(r, 1).OffTrack);
        Assert.InRange(r.NearestAheadMeters, 20f - 0.01f, 20f + 0.01f);
    }

    [Fact]
    public void Distance_wraps_around_the_line()
    {
        // Me 3 m before the line (4997 m), the other car 2 m after it: 5 m ahead, not 4995 m behind
        var r = new Rig().Frame(CarProximityState.Clear, L - 3, new Car(1, 2));
        Assert.InRange(Get(r, 1).DistanceMeters, 5f - 0.02f, 5f + 0.02f);
        Assert.InRange(r.NearestAheadMeters, 5f - 0.02f, 5f + 0.02f);
    }

    [Fact]
    public void Pace_car_and_spectators_are_ignored()
    {
        var r = new Rig().Frame(CarProximityState.Clear, 1000, new Car(1, 1003, Eligible: false));
        Assert.Empty(r.Cars);
        Assert.Equal(999f, r.NearestAheadMeters);
    }

    [Fact]
    public void Not_driving_is_off_and_lists_nothing()
    {
        var rig = new Rig { Driving = false };
        var r = rig.Frame(CarProximityState.CarLeft, 1000, new Car(1, 1002));
        Assert.Equal(CarProximityState.Off, r.Proximity);
        Assert.Empty(r.Cars);
        Assert.False(r.HasActiveThreat);
    }

    [Fact]
    public void Without_a_track_length_only_the_spotter_is_shown()
    {
        var rig = new Rig { TrackLength = 0f };
        var r = rig.Frame(CarProximityState.CarRight, 1000, new Car(1, 1002));
        Assert.Equal(CarProximityState.CarRight, r.Proximity);
        Assert.Empty(r.Cars);
        Assert.Equal(999f, r.NearestBehindMeters);
    }

    // ---------------------------------------------------------------- closing speed and time to contact (estimates)

    /// <summary>Runs <paramref name="seconds"/> at 60 Hz with constant speeds; returns the last frame.</summary>
    private static RadarTelemetry Drive(Rig rig, ref float me, float meMps, ref float other, float otherMps, double seconds,
        int otherIdx = 1, CarProximityState spotter = CarProximityState.Clear)
    {
        RadarTelemetry r = null!;
        int frames = (int)Math.Round(seconds * 60);
        for (int i = 0; i < frames; i++)
        {
            rig.T += 1.0 / 60;
            me += meMps / 60f;
            other += otherMps / 60f;
            r = rig.Frame(spotter, me, new Car(otherIdx, other));
        }
        return r;
    }

    [Fact]
    public void Car_closing_from_behind_gets_a_time_to_contact_and_a_warning_only_when_near()
    {
        // Me 60 m/s, the car behind 70 m/s, 50 m back: closing 10 m/s.
        var rig = new Rig();
        float me = 1000, other = 950;
        var r = Drive(rig, ref me, 60, ref other, 70, 1.0);
        // After 1 s: 40 m back. Time to contact = (40 − 3 m half window) / 10 = 3.7 s → no warning yet (limit 2.5 s)
        var c = Get(r, 1);
        Assert.InRange(c.DistanceMeters, -40f - 0.1f, -40f + 0.1f);
        Assert.InRange(c.ClosingMps, 10f - 0.05f, 10f + 0.05f);
        Assert.InRange(c.TimeToContactSec, 3.7f - 0.02f, 3.7f + 0.02f);
        Assert.Equal(RadarApproachKind.None, r.Approach);

        // 1.5 s later: 25 m back → (25 − 3) / 10 = 2.2 s → fast car behind (estimate)
        r = Drive(rig, ref me, 60, ref other, 70, 1.5);
        Assert.Equal(RadarApproachKind.FastCarBehind, r.Approach);
        Assert.InRange(r.ApproachSeconds, 2.2f - 0.03f, 2.2f + 0.03f);
        Assert.Equal(1, r.ApproachCarIdx);
        Assert.True(r.HasActiveThreat);
    }

    [Fact]
    public void Car_pulling_away_is_not_closing()
    {
        var rig = new Rig();
        float me = 1000, other = 1010;
        var r = Drive(rig, ref me, 60, ref other, 65, 1.0);
        var c = Get(r, 1);
        Assert.InRange(c.ClosingMps, -5f - 0.05f, -5f + 0.05f);
        Assert.True(float.IsPositiveInfinity(c.TimeToContactSec));
        Assert.Equal(RadarApproachKind.None, r.Approach);
    }

    [Fact]
    public void Drafting_at_the_same_speed_is_close_but_not_an_approach()
    {
        var rig = new Rig();
        float me = 1000, other = 992;
        var r = Drive(rig, ref me, 60, ref other, 60, 1.0);
        Assert.InRange(r.NearestBehindMeters, 8f - 0.05f, 8f + 0.05f);
        Assert.Equal(RadarApproachKind.None, r.Approach);
        Assert.True(r.HasActiveThreat); // 8 m behind: shown as a close car, not as a closing one
    }

    [Fact]
    public void Stopped_car_ahead_is_a_slow_car_estimate()
    {
        // Me 50 m/s; a stopped car 140 m ahead. After 0.2 s: 130 m, closing 50 → (130 − 3) / 50 = 2.54 s ≤ 3 s
        var rig = new Rig();
        float me = 1000, other = 1140;
        var r = Drive(rig, ref me, 50, ref other, 0, 0.2);
        Assert.Equal(RadarApproachKind.SlowCarAhead, r.Approach);
        Assert.InRange(r.ApproachSeconds, 2.54f - 0.03f, 2.54f + 0.03f);
        Assert.InRange(r.ApproachMeters, 130f - 0.1f, 130f + 0.1f);
        Assert.Equal(1, r.ApproachCarIdx);
        Assert.DoesNotContain(r.Cars, x => x.CarIdx == 1); // 130 m: beyond the listed range, only the estimate
        // 1.8 s later it is 40 m ahead: listed, and flagged as stopped
        r = Drive(rig, ref me, 50, ref other, 0, 1.8);
        var c = Get(r, 1);
        Assert.True(c.Stopped);
        Assert.InRange(c.DistanceMeters, 40f - 0.1f, 40f + 0.1f);
    }

    // ---------------------------------------------------------------- slow for where it is, pit stalls

    /// <summary>
    /// Two other cars (20, 21) drive [from, to) at <paramref name="mps"/> while the player waits at 4 000 m, so each
    /// 25 m stretch in between gets two passes at that speed: its typical speed becomes <paramref name="mps"/>.
    /// </summary>
    private static void Learn(Rig rig, float from, float to, float mps)
    {
        foreach (int idx in new[] { 20, 21 })
        {
            float x = from;
            while (x < to)
            {
                rig.T += 1.0 / 60;
                x += mps / 60f;
                rig.Frame(CarProximityState.Clear, 4000, new Car(idx, x));
            }
        }
    }

    [Fact]
    public void Closing_on_a_car_at_the_normal_speed_for_a_slow_corner_is_not_a_hazard()
    {
        // 1 000–1 250 m is a slow corner: cars do 20 m/s there
        var rig = new Rig();
        Learn(rig, 1000, 1250, 20);
        Assert.InRange(rig.E.TypicalSpeedAt(1140f / L), 20f - 0.01f, 20f + 0.01f);
        // Me 60 m/s at 1 100 m, a car 50 m ahead doing the corner speed. After 0.2 s: me 1 112, other 1 154 → 42 m,
        // closing 40 m/s, (42 − 3) / 40 = 0.975 s — close and closing fast, but it is how fast everybody takes it
        float me = 1100, other = 1150;
        var r = Drive(rig, ref me, 60, ref other, 20, 0.2);
        var c = Get(r, 1);
        Assert.InRange(c.ClosingMps, 40f - 0.1f, 40f + 0.1f);
        Assert.InRange(c.TimeToContactSec, 0.975f - 0.02f, 0.975f + 0.02f);
        Assert.InRange(c.SpeedMps, 20f - 0.05f, 20f + 0.05f);
        Assert.False(c.SlowForPosition);
        Assert.Equal(RadarApproachKind.None, r.Approach);
    }

    [Fact]
    public void Car_at_a_third_of_the_typical_speed_is_a_slow_car()
    {
        // 2 000–2 250 m is fast: cars do 60 m/s there. A car crawling at 20 m/s (below half of 60) is a hazard.
        var rig = new Rig();
        Learn(rig, 2000, 2250, 60);
        float me = 2100, other = 2150;
        var r = Drive(rig, ref me, 60, ref other, 20, 0.2);
        // After 0.2 s: me 2 112, other 2 154 → 42 m, closing 40 → (42 − 3) / 40 = 0.975 s
        Assert.Equal(RadarApproachKind.SlowCarAhead, r.Approach);
        Assert.InRange(r.ApproachSeconds, 0.975f - 0.02f, 0.975f + 0.02f);
        Assert.True(Get(r, 1).SlowForPosition);
        Assert.False(Get(r, 1).Stopped);
    }

    [Fact]
    public void Without_a_typical_speed_only_a_stopped_car_is_slow()
    {
        var rig = new Rig();
        float me = 2100, other = 2150;
        var r = Drive(rig, ref me, 60, ref other, 20, 0.2);
        Assert.True(Get(r, 1).SpeedKnown);
        Assert.False(Get(r, 1).SlowForPosition);
        Assert.Equal(RadarApproachKind.None, r.Approach);
        Assert.True(float.IsNaN(rig.E.TypicalSpeedAt(2140f / L)));
    }

    [Fact]
    public void Stopped_and_crawling_cars_do_not_teach_the_typical_speed()
    {
        var rig = new Rig();
        Learn(rig, 3000, 3250, 2);
        Assert.True(float.IsNaN(rig.E.TypicalSpeedAt(3100f / L)));
    }

    [Fact]
    public void Car_in_its_pit_stall_is_beside_the_pit_lane_not_in_it()
    {
        // Me on pit road at 20 m/s; a car parked in its stall. After 0.5 s it is 20 m ahead and I close at
        // 20 m/s, (20 − 3) / 20 = 0.85 s: a stopped car in the lane would be a warning, a car in its stall is not.
        var rig = new Rig { PlayerOnPit = true };
        float me = 300, other = 330;
        RadarTelemetry r = null!;
        for (int i = 0; i < 30; i++)
        {
            rig.T += 1.0 / 60;
            me += 20f / 60f;
            r = rig.Frame(CarProximityState.Clear, me, new Car(1, other, Surface: 1, Pit: true));
        }
        var c = Get(r, 1);
        Assert.True(c.InPitStall);
        Assert.Equal(RadarSide.Unknown, c.Side);
        Assert.Equal(999f, r.NearestAheadMeters);
        Assert.Equal(RadarApproachKind.None, r.Approach);
        Assert.False(r.HasActiveThreat);
    }

    [Fact]
    public void Parked_in_the_stall_no_closing_warnings()
    {
        // Me parked in my stall; a car comes down pit road at 20 m/s from 40 m behind: (40 − 3 − 20·0.5) / 20 ≈ 1.35 s
        var rig = new Rig { PlayerOnPit = true, MySurface = 1 };
        float me = 300, other = 260;
        RadarTelemetry r = null!;
        for (int i = 0; i < 30; i++)
        {
            rig.T += 1.0 / 60;
            other += 20f / 60f;
            r = rig.Frame(CarProximityState.Clear, me, new Car(1, other, Surface: 2, Pit: true));
        }
        Assert.True(Get(r, 1).SpeedKnown);
        Assert.InRange(Get(r, 1).ClosingMps, 20f - 0.1f, 20f + 0.1f);
        Assert.Equal(RadarApproachKind.None, r.Approach);
    }

    [Fact]
    public void Tow_or_reset_jump_is_not_a_speed()
    {
        var rig = new Rig();
        float me = 1000, other = 980;
        Drive(rig, ref me, 60, ref other, 60, 0.5);
        // The other car is put 800 m further in one frame (tow / reset): no 48 000 m/s, no warning
        rig.T += 1.0 / 60;
        me += 1;
        var r = rig.Frame(CarProximityState.Clear, me, new Car(1, other + 800));
        Assert.DoesNotContain(r.Cars, c => c.CarIdx == 1 && c.SpeedKnown);
        Assert.Equal(RadarApproachKind.None, r.Approach);
    }

    [Fact]
    public void A_gap_in_the_data_forgets_every_speed()
    {
        var rig = new Rig();
        float me = 1000, other = 970;
        Drive(rig, ref me, 60, ref other, 70, 0.5);
        rig.T += 2.0; // 2 s without frames
        me += 120; other += 140;
        var r = rig.Frame(CarProximityState.Clear, me, new Car(1, other));
        Assert.False(Get(r, 1).SpeedKnown);
        Assert.Equal(RadarApproachKind.None, r.Approach);
    }

    [Fact]
    public void A_repeated_tick_keeps_the_estimate()
    {
        var rig = new Rig();
        float me = 1000, other = 960;
        Drive(rig, ref me, 60, ref other, 70, 0.5);
        var r = rig.Frame(CarProximityState.Clear, me, new Car(1, other)); // same session time again
        var c = Get(r, 1);
        Assert.True(c.SpeedKnown);
        Assert.InRange(c.ClosingMps, 10f - 0.05f, 10f + 0.05f);
    }

    [Fact]
    public void Time_going_backwards_forgets_every_speed()
    {
        var rig = new Rig();
        float me = 1000, other = 960;
        Drive(rig, ref me, 60, ref other, 70, 0.5);
        rig.T -= 5; // replay rewind / new session clock
        var r = rig.Frame(CarProximityState.Clear, me, new Car(1, other));
        Assert.False(Get(r, 1).SpeedKnown);
    }
}
