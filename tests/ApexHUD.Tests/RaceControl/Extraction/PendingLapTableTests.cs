using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.RaceControl.Extraction;

namespace ApexHUD.Tests.RaceControl.Extraction;

/// <summary>
/// TEL-02 / T-EXT-02 (table level): the pending lap of 05 §5 and the lap time source of 07 §2.3. A lap is released
/// once: by a CarIdxLastLapTime update (SdkLastLap), 3 s after the crossing, or at the next crossing (CrossingDelta
/// τ(k) − τ(k−1), Unknown without the previous crossing). Crossing times and SDK values are scenario literals; the
/// expected lap times are those literals or their hand differences (12 §3 (а), (б)), never the table's output.
/// </summary>
public class PendingLapTableTests
{
    private const double Hz = 60.0;

    private static float[] Laps(float fill = -1f)
    {
        var a = new float[64];
        Array.Fill(a, fill);
        return a;
    }

    private static PendingLapRelease Single(PendingLapTable t)
    {
        Assert.Equal(1, t.Released.Length);
        var r = t.Released[0];
        t.ClearReleased();
        return r;
    }

    [Fact]
    public void Lap_is_released_when_CarIdxLastLapTime_updates_after_the_crossing()
    {
        var t = new PendingLapTable();
        var last = Laps();
        last[3] = 99.25f;                  // lap 4 time, already shown before the crossing
        t.Update(469.9, last);
        Assert.True(t.OnCrossing(3, 5, 470.0));
        t.Update(470.0 + 1 / Hz, last);    // unchanged: lap 4's value is not lap 5's
        t.Update(471.0, last);
        Assert.Equal(0, t.Released.Length);
        Assert.True(t.IsPending(3));

        last[3] = 100.5f;                  // SDK update 1.2 s after the line
        t.Update(471.2, last);
        var r = Single(t);
        Assert.Equal(new PendingLapRelease(3, 5, 470.0, 100.5, LapTimeSource.SdkLastLap, PendingLapReleaseReason.SdkLastLapUpdated), r);
        Assert.False(t.IsPending(3));

        // A later change of the same value does not release lap 5 again
        last[3] = 100.75f;
        t.Update(472.0, last);
        t.Update(480.0, last);
        Assert.Equal(0, t.Released.Length);
    }

    [Fact]
    public void Update_in_the_crossing_frame_itself_counts()
    {
        var t = new PendingLapTable();
        var last = Laps();
        last[7] = 101.0f;
        t.Update(199.98, last);
        t.OnCrossing(7, 2, 199.99);
        last[7] = 98.0f;                   // changed in the same frame as the crossing
        t.Update(200.0, last);
        Assert.Equal(new PendingLapRelease(7, 2, 199.99, 98.0, LapTimeSource.SdkLastLap, PendingLapReleaseReason.SdkLastLapUpdated), Single(t));
    }

    [Fact]
    public void Without_update_the_lap_is_released_3_s_after_the_crossing_with_CrossingDelta()
    {
        // Constant pace 100 s from fraction 0.30 (12 §3 (б)): τ(1) = 70, τ(2) = 170; LapTime = 170 − 70 = 100
        var t = new PendingLapTable();
        var last = Laps();
        t.Update(69.0, last);
        t.OnCrossing(0, 1, 70.0);
        t.Update(73.0, last);
        Assert.Equal(new PendingLapRelease(0, 1, 70.0, double.NaN, LapTimeSource.Unknown, PendingLapReleaseReason.Timeout), Single(t));

        t.OnCrossing(0, 2, 170.0);
        t.Update(172.99, last);
        Assert.Equal(0, t.Released.Length);
        t.Update(173.0, last);
        Assert.Equal(new PendingLapRelease(0, 2, 170.0, 100.0, LapTimeSource.CrossingDelta, PendingLapReleaseReason.Timeout), Single(t));
    }

    [Fact]
    public void Next_crossing_releases_the_pending_lap_first()
    {
        // Timeout far away so that only the crossings release (laps of 100 s, constant pace)
        var t = new PendingLapTable(timeoutSeconds: 1000);
        Assert.True(t.OnCrossing(4, 1, 70.0));
        Assert.True(t.OnCrossing(4, 2, 170.0));
        Assert.Equal(new PendingLapRelease(4, 1, 70.0, double.NaN, LapTimeSource.Unknown, PendingLapReleaseReason.NextCrossing), Single(t));
        Assert.True(t.OnCrossing(4, 3, 270.0));
        Assert.Equal(new PendingLapRelease(4, 2, 170.0, 100.0, LapTimeSource.CrossingDelta, PendingLapReleaseReason.NextCrossing), Single(t));
        Assert.True(t.IsPending(4));
    }

    [Fact]
    public void Missed_crossing_gives_Unknown_not_a_two_lap_delta()
    {
        var t = new PendingLapTable(timeoutSeconds: 1000);
        t.OnCrossing(2, 1, 70.0);
        t.OnCrossing(2, 3, 270.0);         // lap 2 crossing not seen (gap)
        t.ClearReleased();
        t.FlushAll();
        Assert.Equal(new PendingLapRelease(2, 3, 270.0, double.NaN, LapTimeSource.Unknown, PendingLapReleaseReason.Flushed), Single(t));
    }

    [Fact]
    public void A_lap_is_opened_once()
    {
        var t = new PendingLapTable();
        Assert.True(t.OnCrossing(1, 6, 600.0));
        Assert.False(t.OnCrossing(1, 6, 600.1));   // the same lap again
        Assert.False(t.OnCrossing(1, 5, 600.2));   // backwards
        Assert.False(t.OnCrossing(64, 1, 10.0));   // out of range
        Assert.False(t.OnCrossing(-1, 1, 10.0));
        Assert.False(t.OnCrossing(1, 7, double.NaN));
        Assert.Equal(0, t.Released.Length);
        t.Update(603.0, Laps());
        Assert.Equal(new PendingLapRelease(1, 6, 600.0, double.NaN, LapTimeSource.Unknown, PendingLapReleaseReason.Timeout), Single(t));
        Assert.False(t.OnCrossing(1, 6, 610.0));   // already released: still once
        t.Update(620.0, Laps());
        Assert.Equal(0, t.Released.Length);
    }

    [Fact]
    public void Non_positive_LastLapTime_is_not_a_lap_time()
    {
        var t = new PendingLapTable();
        var last = Laps(50f);
        t.Update(99.0, last);
        t.OnCrossing(9, 3, 100.0);
        last[9] = -1f;                     // reset on disconnect (SDK-04)
        t.Update(100.5, last);
        last[9] = 0f;
        t.Update(101.0, last);
        Assert.Equal(0, t.Released.Length);
        t.Update(103.0, last);
        Assert.Equal(PendingLapReleaseReason.Timeout, Single(t).Reason);
    }

    [Fact]
    public void First_sight_of_a_car_takes_the_value_as_the_baseline()
    {
        // No Update before the crossing: the value of the first Update may be the previous lap's, so it is not taken
        var t = new PendingLapTable();
        var last = Laps();
        last[5] = 97.0f;
        t.OnCrossing(5, 10, 1000.0);
        t.Update(1000.02, last);
        Assert.Equal(0, t.Released.Length);
        last[5] = 96.5f;
        t.Update(1001.0, last);
        Assert.Equal(new PendingLapRelease(5, 10, 1000.0, 96.5, LapTimeSource.SdkLastLap, PendingLapReleaseReason.SdkLastLapUpdated), Single(t));
    }

    [Fact]
    public void Flush_Forget_and_Reset()
    {
        var t = new PendingLapTable(timeoutSeconds: 1000);
        t.OnCrossing(0, 1, 10.0);
        t.OnCrossing(0, 2, 110.0);
        t.OnCrossing(1, 1, 20.0);
        t.ClearReleased();

        Assert.True(t.Flush(0));
        Assert.False(t.Flush(0));
        Assert.Equal(new PendingLapRelease(0, 2, 110.0, 100.0, LapTimeSource.CrossingDelta, PendingLapReleaseReason.Flushed), Single(t));

        // Forget drops the pending lap and the crossing chain without a release
        t.Forget(1);
        Assert.False(t.IsPending(1));
        Assert.Equal(0, t.Released.Length);
        Assert.True(t.OnCrossing(1, 1, 30.0));     // lap numbers start over for a reused CarIdx

        // Reset drops every car without a release
        t.Reset();
        Assert.False(t.IsPending(1));
        Assert.Equal(0, t.Released.Length);
        Assert.True(t.OnCrossing(0, 2, 500.0));
        t.FlushAll();
        Assert.Equal(new PendingLapRelease(0, 2, 500.0, double.NaN, LapTimeSource.Unknown, PendingLapReleaseReason.Flushed), Single(t));
    }

    [Fact]
    public void Released_buffer_overflow_is_counted()
    {
        var t = new PendingLapTable(timeoutSeconds: 1000);
        for (int car = 0; car < 64; car++)
            for (int lap = 1; lap <= 3; lap++)
                t.OnCrossing(car, lap, lap * 100.0 + car);
        Assert.Equal(128, t.Released.Length);      // 64 cars × 2 released by the next crossing
        Assert.Equal(0, t.DroppedReleases);
        t.FlushAll();
        Assert.Equal(128, t.Released.Length);
        Assert.Equal(64, t.DroppedReleases);
        t.ClearReleased();
        Assert.Equal(0, t.Released.Length);
    }

    [Fact]
    public void Invalid_timeout_is_rejected()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new PendingLapTable(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PendingLapTable(-3));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PendingLapTable(double.NaN));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PendingLapTable(double.PositiveInfinity));
        Assert.Equal(3.0, new PendingLapTable().TimeoutSeconds);
    }

    /// <summary>One car of the 60 Hz run: crossing times, SDK lap times and the delay of the SDK update.</summary>
    private sealed record Car(int Idx, double[] Crossings, float[] SdkLapTimes, double SdkDelay);

    [Fact]
    public void Three_cars_at_60_Hz_release_each_lap_once_with_its_source()
    {
        // A: SDK updates 1.2 s after the line → SdkLastLap with the SDK value.
        // B: SDK never updates (-1)          → 3 s timeout; lap 1 Unknown, then CrossingDelta 102.
        // C: SDK updates 4 s after the line  → the 3 s timeout comes first: Unknown, then CrossingDelta;
        //    the late value of lap k must not be taken for lap k+1.
        var cars = new[]
        {
            new Car(2,  new[] { 70.0, 170.25, 270.0, 370.5 }, new[] { 72.5f, 100.25f, 99.75f, 100.5f }, 1.2),
            new Car(11, new[] { 30.0, 132.0, 234.0 },          new[] { -1f, -1f, -1f },                -1),
            new Car(40, new[] { 50.0, 148.5, 247.0 },          new[] { 80.0f, 98.5f, 98.5f },          4.0),
        };

        var t = new PendingLapTable();
        var last = Laps();
        var nextCross = new int[cars.Length];
        var nextSdk = new int[cars.Length];
        var got = new List<(PendingLapRelease R, double At)>();

        for (int frame = 0; frame <= (int)(380 * Hz); frame++)
        {
            double now = frame / Hz;
            for (int c = 0; c < cars.Length; c++)
            {
                var car = cars[c];
                if (nextCross[c] < car.Crossings.Length && now >= car.Crossings[nextCross[c]])
                {
                    Assert.True(t.OnCrossing(car.Idx, nextCross[c] + 1, car.Crossings[nextCross[c]]));
                    nextCross[c]++;
                }
                if (car.SdkDelay >= 0 && nextSdk[c] < car.SdkLapTimes.Length && now >= car.Crossings[nextSdk[c]] + car.SdkDelay)
                    last[car.Idx] = car.SdkLapTimes[nextSdk[c]++];
            }
            t.Update(now, last);
            foreach (var r in t.Released) got.Add((r, now));
            t.ClearReleased();
        }

        var expected = new[]
        {
            new PendingLapRelease(11, 1, 30.0, double.NaN, LapTimeSource.Unknown, PendingLapReleaseReason.Timeout),
            new PendingLapRelease(40, 1, 50.0, double.NaN, LapTimeSource.Unknown, PendingLapReleaseReason.Timeout),
            new PendingLapRelease(2, 1, 70.0, 72.5, LapTimeSource.SdkLastLap, PendingLapReleaseReason.SdkLastLapUpdated),
            new PendingLapRelease(11, 2, 132.0, 102.0, LapTimeSource.CrossingDelta, PendingLapReleaseReason.Timeout),
            new PendingLapRelease(40, 2, 148.5, 98.5, LapTimeSource.CrossingDelta, PendingLapReleaseReason.Timeout),
            new PendingLapRelease(2, 2, 170.25, 100.25, LapTimeSource.SdkLastLap, PendingLapReleaseReason.SdkLastLapUpdated),
            new PendingLapRelease(11, 3, 234.0, 102.0, LapTimeSource.CrossingDelta, PendingLapReleaseReason.Timeout),
            new PendingLapRelease(40, 3, 247.0, 98.5, LapTimeSource.CrossingDelta, PendingLapReleaseReason.Timeout),
            new PendingLapRelease(2, 3, 270.0, 99.75, LapTimeSource.SdkLastLap, PendingLapReleaseReason.SdkLastLapUpdated),
            new PendingLapRelease(2, 4, 370.5, 100.5, LapTimeSource.SdkLastLap, PendingLapReleaseReason.SdkLastLapUpdated),
        };
        Assert.Equal(expected, got.Select(g => g.R));

        // Release moments: the first 60 Hz frame at or after τ + 1.2 s (SDK) or τ + 3 s (timeout)
        foreach (var (r, at) in got)
        {
            double due = r.CrossingTime + (r.Reason == PendingLapReleaseReason.SdkLastLapUpdated ? 1.2 : 3.0);
            Assert.InRange(at, due - 1e-9, due + 1 / Hz + 1e-9);
        }
        Assert.Equal(got.Count, got.Select(g => (g.R.CarIdx, g.R.LapNumber)).Distinct().Count());
        Assert.Equal(0, t.DroppedReleases);
    }
}
