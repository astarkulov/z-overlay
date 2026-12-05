using ApexHUD.Core.Telemetry;

namespace ApexHUD.Tests.RaceControl.Pit;

/// <summary>
/// PIT-02: completed refuels of the player's car as a one-shot queue of <see cref="RefuelObservation"/>, separate from
/// <see cref="FuelTracker.TakeNewRefuelMeasurement"/>. Expected values are scenario parameters and hand calculations
/// written as literals (12 §3 (а), (д)); none is taken from the tracker.
/// </summary>
[Collection("AllocationSensitive")] // DL-020, QA-12: zero-allocation assertions run without parallel tests
public class RefuelObservationTests
{
    private const double T0 = 1000.0;
    private const double Hz = 60.0;

    private static FuelSample InPitBox(float fuel, int session = 2) => new()
    {
        FuelLiters = fuel,
        TankLiters = 100f,
        Lap = 7,
        LapDistPct = 0.05f,
        IsOnTrack = true,
        IsOnPitRoad = true,
        SessionNum = session,
        SessionState = 4,
        Flags = SessionFlagMask.Green,
        SessionLapsRemain = 20,
        SessionTimeRemain = double.NaN,
        IsRaceSession = true,
    };

    private static void Feed(FuelTracker t, ref FuelSample s, double time, float fuel, bool service)
    {
        s.SessionTime = time;
        s.FuelLiters = fuel;
        s.PitServiceActive = service;
        t.Update(s, 0.5);
    }

    /// <summary>
    /// Box sample at <paramref name="t0"/> with <paramref name="fuel0"/>, then <paramref name="frames"/> rising samples
    /// at 60 Hz (fuel = fuel0 + rate·k/60, capped at <paramref name="cap"/>), then one sample with service over.
    /// </summary>
    private static void Fill(FuelTracker t, ref FuelSample s, double t0, float fuel0, double rate, int frames,
        double cap = double.MaxValue, bool endService = true)
    {
        Feed(t, ref s, t0, fuel0, service: true);
        float f = fuel0;
        for (int k = 1; k <= frames; k++)
        {
            f = (float)Math.Min(fuel0 + rate * k / Hz, cap);
            Feed(t, ref s, t0 + k / Hz, f, service: true);
        }
        if (endService) Feed(t, ref s, t0 + (frames + 1) / Hz, f, service: false);
    }

    [Fact]
    public void E7_short_final_fill_is_observed_with_start_end_litres_and_rate()
    {
        // 07 E7: 20 laps left + 1 margin at 3.10 L/lap, 3.0 L in the tank -> 21 * 3.10 - 3.0 = 62.1 L.
        // At 2.6 L/s: 62.1 / 2.6 = 23.88 s; on 60 Hz samples the level reaches 65.1 L at k = ceil(62.1 * 60 / 2.6) = 1434,
        // i.e. 1434 / 60 = 23.9 s after the last sample before the rise.
        var t = new FuelTracker();
        var s = InPitBox(3.0f);
        Fill(t, ref s, T0, 3.0f, 2.6, frames: 1434, cap: 65.1);

        Assert.True(t.TryTakeRefuelObservation(out var o));
        Assert.Equal(2, o.SessionNum);
        Assert.Equal(1000.0, o.StartSessionTime, 9);
        Assert.Equal(1023.9, o.EndSessionTime, 6);
        Assert.Equal(23.9, o.Seconds, 6);
        Assert.Equal(3.0f, o.FuelBeforeLiters);
        Assert.Equal(65.1f, o.FuelAfterLiters);
        Assert.InRange(o.Liters, 62.099f, 62.101f);
        Assert.True(o.HasRate);
        Assert.InRange(o.RateLps, 2.595f, 2.605f);
    }

    [Fact]
    public void Observation_is_not_queued_while_the_fill_is_in_progress()
    {
        var t = new FuelTracker();
        var s = InPitBox(10f);
        Fill(t, ref s, T0, 10f, 2.5, frames: 300, endService: false); // 5 s of rising fuel, service still active
        Assert.False(t.TryTakeRefuelObservation(out _));
        Assert.Equal(0, t.PendingRefuelObservations);
    }

    [Fact]
    public void Observation_is_taken_once()
    {
        var t = new FuelTracker();
        var s = InPitBox(10f);
        Fill(t, ref s, T0, 10f, 2.5, frames: 480); // 8 s, 20 L
        Assert.Equal(1, t.PendingRefuelObservations);
        Assert.True(t.TryTakeRefuelObservation(out _));
        Assert.False(t.TryTakeRefuelObservation(out _));
        Assert.Equal(0, t.PendingRefuelObservations);

        // Later samples without a fill do not bring it back
        Feed(t, ref s, T0 + 20, 30f, service: false);
        Assert.False(t.TryTakeRefuelObservation(out _));
    }

    [Fact]
    public void Queue_and_rate_measurement_do_not_consume_each_other()
    {
        var t = new FuelTracker();
        var s = InPitBox(10f);

        // Measurement taken first: the observation is still there
        Fill(t, ref s, T0, 10f, 2.5, frames: 480);                  // 8 s at 2.5 L/s
        Assert.True(t.TakeNewRefuelMeasurement(out float rate1));
        Assert.InRange(rate1, 2.49f, 2.51f);
        Assert.True(t.TryTakeRefuelObservation(out var o1));
        Assert.InRange(o1.Liters, 19.99f, 20.01f);                  // 2.5 * 8 = 20 L

        // Observation taken first: the measurement is still reported
        Fill(t, ref s, T0 + 100, 30f, 3.0, frames: 600);            // 10 s at 3.0 L/s
        Assert.True(t.TryTakeRefuelObservation(out var o2));
        Assert.InRange(o2.Liters, 29.99f, 30.01f);                  // 3.0 * 10 = 30 L
        Assert.True(t.TakeNewRefuelMeasurement(out float rate2));
        Assert.InRange(rate2, 2.99f, 3.01f);
        Assert.False(t.TakeNewRefuelMeasurement(out _));
        Assert.False(t.TryTakeRefuelObservation(out _));
    }

    [Fact]
    public void Short_top_up_is_observed_without_a_rate()
    {
        // 1.5 s at 2.7 L/s = 4.05 L: under the 2 s needed for a rate measurement, still a completed fill
        var t = new FuelTracker();
        var s = InPitBox(20f);
        Fill(t, ref s, T0, 20f, 2.7, frames: 90);

        Assert.False(t.TakeNewRefuelMeasurement(out _));
        Assert.True(t.TryTakeRefuelObservation(out var o));
        Assert.Equal(1000.0, o.StartSessionTime, 9);
        Assert.Equal(1001.5, o.EndSessionTime, 6);
        Assert.InRange(o.Liters, 4.049f, 4.051f);
        Assert.False(o.HasRate);
        Assert.Equal(0f, o.RateLps);
    }

    [Fact]
    public void Fill_that_stops_while_service_continues_ends_half_a_second_after_the_last_rise()
    {
        // 10 s at 2.5 L/s (10 -> 35 L), then the level stays while tyres are still being changed
        var t = new FuelTracker();
        var s = InPitBox(10f);
        Fill(t, ref s, T0, 10f, 2.5, frames: 600, endService: false);
        for (int j = 1; j <= 29; j++) Feed(t, ref s, T0 + 10 + j / Hz, 35f, service: true); // 0.48 s after the last rise
        Assert.False(t.TryTakeRefuelObservation(out _));
        for (int j = 30; j <= 60; j++) Feed(t, ref s, T0 + 10 + j / Hz, 35f, service: true); // 1.0 s after
        Assert.True(t.TryTakeRefuelObservation(out var o));
        Assert.Equal(1010.0, o.EndSessionTime, 6);
        Assert.InRange(o.Liters, 24.99f, 25.01f);
        Assert.InRange(o.RateLps, 2.49f, 2.51f);

        Feed(t, ref s, T0 + 12, 35f, service: false); // service ends later: no second observation
        Assert.False(t.TryTakeRefuelObservation(out _));
    }

    [Fact]
    public void No_observation_without_a_fill_in_pit_service()
    {
        var t = new FuelTracker();
        var s = InPitBox(40f);
        s.IsOnPitRoad = false;

        // Driving: fuel only goes down
        for (int k = 0; k <= 600; k++)
        {
            s.LapDistPct = (float)(k / 600.0 * 0.9);
            Feed(t, ref s, T0 + k / Hz, 40f - 3f * k / 600f, service: false);
        }
        // Fuel rises without pit service (reset / fast repair): not a refuel observation
        for (int k = 1; k <= 300; k++) Feed(t, ref s, T0 + 10 + k / Hz, 37f + k * 0.1f, service: false);
        // Float jitter during pit service: one rise of 0.01 L
        s.IsOnPitRoad = true;
        Feed(t, ref s, T0 + 20, 50f, service: true);
        Feed(t, ref s, T0 + 20 + 1 / Hz, 50.01f, service: true);
        Feed(t, ref s, T0 + 20 + 2 / Hz, 50.01f, service: false);

        Assert.False(t.TryTakeRefuelObservation(out _));
        Assert.Equal(0, t.PendingRefuelObservations);
        Assert.Equal(0, t.DroppedRefuelObservations);
    }

    [Fact]
    public void Fills_are_queued_in_order()
    {
        var t = new FuelTracker();
        var s = InPitBox(10f);
        Fill(t, ref s, T0, 10f, 2.5, frames: 240);          // 10 -> 20 L
        s.SessionNum = 3;
        Fill(t, ref s, T0 + 50, 20f, 2.5, frames: 120);     // 20 -> 25 L, next session

        Assert.Equal(2, t.PendingRefuelObservations);
        Assert.True(t.TryTakeRefuelObservation(out var a));
        Assert.True(t.TryTakeRefuelObservation(out var b));
        Assert.Equal(2, a.SessionNum);
        Assert.Equal(1000.0, a.StartSessionTime, 9);
        Assert.InRange(a.Liters, 9.99f, 10.01f);
        Assert.Equal(3, b.SessionNum);
        Assert.Equal(1050.0, b.StartSessionTime, 9);
        Assert.InRange(b.Liters, 4.99f, 5.01f);
    }

    [Fact]
    public void Queue_is_bounded_and_drops_the_oldest_fill()
    {
        // Nobody takes observations in phase 2: the queue must not grow without limit
        var t = new FuelTracker();
        var s = InPitBox(10f);
        int capacity = FuelTracker.RefuelObservationCapacity;
        int fills = capacity + 2;
        for (int i = 0; i < fills; i++)
            Fill(t, ref s, T0 + i * 10.0, 10f + 3f * i, 2.0, frames: 90); // 1.5 s at 2 L/s = 3 L each

        Assert.Equal(capacity, t.PendingRefuelObservations);
        Assert.Equal(2, t.DroppedRefuelObservations);
        Assert.True(t.TryTakeRefuelObservation(out var oldest));
        Assert.Equal(1020.0, oldest.StartSessionTime, 9); // the third fill: the first two were dropped
        Assert.Equal(16f, oldest.FuelBeforeLiters);
    }

    [Fact]
    public void Reset_clears_queued_and_unfinished_fills()
    {
        var t = new FuelTracker();
        var s = InPitBox(10f);
        Fill(t, ref s, T0, 10f, 2.5, frames: 240);
        Fill(t, ref s, T0 + 50, 20f, 2.5, frames: 240, endService: false); // in progress
        t.Reset();

        Assert.Equal(0, t.PendingRefuelObservations);
        Assert.Equal(0, t.DroppedRefuelObservations);
        Feed(t, ref s, T0 + 60, 30f, service: false);
        Assert.False(t.TryTakeRefuelObservation(out _));
    }

    [Fact]
    public void Stale_sample_before_the_rise_is_not_used_as_the_start()
    {
        // Last sample 5 s before the first rise (replay jump): the fill starts at the first rising sample
        var t = new FuelTracker();
        var s = InPitBox(10f);
        Feed(t, ref s, T0, 10f, service: true);
        for (int k = 1; k <= 240; k++) Feed(t, ref s, T0 + 5 + k / Hz, 10f + 2.5f * k / 60f, service: true);
        Feed(t, ref s, T0 + 5 + 241 / Hz, 20f, service: false);

        Assert.True(t.TryTakeRefuelObservation(out var o));
        Assert.Equal(1005.0 + 1 / 60.0, o.StartSessionTime, 9);
        Assert.Equal(1009.0, o.EndSessionTime, 6);
        Assert.InRange(o.FuelBeforeLiters, 10.041f, 10.043f); // 10 + 2.5 / 60
    }

    [Fact]
    public void Taking_from_the_queue_does_not_allocate()
    {
        var t = new FuelTracker();
        var s = InPitBox(10f);
        Fill(t, ref s, T0, 10f, 2.5, frames: 240);
        t.TryTakeRefuelObservation(out _); // warm-up (JIT)
        Fill(t, ref s, T0 + 50, 20f, 2.5, frames: 240);

        long before = GC.GetAllocatedBytesForCurrentThread();
        bool got = t.TryTakeRefuelObservation(out _);
        for (int i = 0; i < 1000; i++) t.TryTakeRefuelObservation(out _);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.True(got);
        Assert.Equal(0, allocated);
    }
}
