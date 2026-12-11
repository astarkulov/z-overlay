using ApexHUD.Core.Telemetry;

namespace ApexHUD.Tests;

/// <summary>
/// FFB clipping per lap. Laps are synthetic: a 60 s lap driven at 60 Hz (3 600 frames, lap fraction = frame / 3 600
/// computed from the integer frame), with clipping placed on whole frames. Expected values are counted by hand from
/// that design (frames × 1/60 s), never taken from the tracker.
/// </summary>
public class FfbClipTrackerTests
{
    private const int FramesPerLap = 3600;
    private const double Dt = 1.0 / 60.0;

    /// <summary>Drives frames [from, to) of a run that started at frame 0 on lap fraction <paramref name="startFrame"/>/3600.</summary>
    private static FfbClipTelemetry Drive(FfbClipTracker t, int startFrame, int from, int to, Func<int, float> clipAtLapFrame,
        Func<int, int>? shift = null, bool driving = true)
    {
        FfbClipTelemetry out_ = new();
        for (int k = from; k < to; k++)
        {
            int i = startFrame + k + (shift?.Invoke(k) ?? 0);
            int lapFrame = i % FramesPerLap;
            out_ = t.Update(k * Dt, lapFrame / (float)FramesPerLap, driving, clipAtLapFrame(lapFrame), highRate: true);
        }
        return out_;
    }

    /// <summary>Clipped on lap frames 900…1079: 180 frames = 3.0 s, 5 % of a 60 s lap.</summary>
    private static float Corner(int lapFrame) => lapFrame is >= 900 and < 1080 ? 1f : 0f;

    [Fact]
    public void ClippedFraction_Torque_CountsSamplesAtTheMaximum()
    {
        // max 10 Nm → limit 9.95: 10, −10 and 9.96 clip, 5 and 0 do not, NaN is skipped → 3 of 5
        float[] s = { 10f, -10f, 9.96f, 5f, float.NaN, 0f };
        Assert.Equal(0.6f, FfbClipTracker.ClippedFraction(s, 10f), 5);
        Assert.True(float.IsNaN(FfbClipTracker.ClippedFraction(s, 0f)));
        Assert.True(float.IsNaN(FfbClipTracker.ClippedFraction(s, float.NaN)));
        Assert.True(float.IsNaN(FfbClipTracker.ClippedFraction(new[] { float.NaN, float.NaN }, 10f)));
    }

    [Fact]
    public void ClippedFraction_Percent_IsOneAtTheLimit()
    {
        Assert.Equal(1f, FfbClipTracker.ClippedFraction(1f));
        Assert.Equal(1f, FfbClipTracker.ClippedFraction(-0.999f));
        Assert.Equal(0f, FfbClipTracker.ClippedFraction(0.99f));
        Assert.True(float.IsNaN(FfbClipTracker.ClippedFraction(float.NaN)));
    }

    [Theory]
    [InlineData(0.0, 100.0, FfbClipLevel.None)]
    [InlineData(0.05, 100.0, FfbClipLevel.None)]  // a frame or two on a kerb
    [InlineData(0.1, 100.0, FfbClipLevel.Some)]   // 0.1 %
    [InlineData(1.9, 100.0, FfbClipLevel.Some)]   // 1.9 %
    [InlineData(2.0, 100.0, FfbClipLevel.High)]   // 2 %
    [InlineData(10.0, 100.0, FfbClipLevel.High)]
    public void Classify_GreenYellowRed(double clip, double lap, FfbClipLevel expected)
        => Assert.Equal(expected, FfbClipTracker.Classify(clip, lap));

    [Fact]
    public void FullLap_ClipTimeAndShare_PartialFirstLapIgnored()
    {
        var t = new FfbClipTracker();
        // Start mid-lap (fraction 0.5): the first line crossing is at frame 1800, the next at 5400
        var before = Drive(t, 1800, 0, 5400, Corner);
        Assert.False(before.HasLastLap); // the first lap started mid-lap: not a lap
        Assert.True(before.HasData);

        var after = Drive(t, 1800, 5400, 5401, Corner);
        Assert.True(after.HasLastLap);
        Assert.True(after.HighRate);
        Assert.Equal(60.0, after.LastLapSeconds, 6);
        Assert.Equal(3.0, after.LastLapClipSeconds, 6);
        Assert.Equal(5.0, after.LastLapClipPct, 4);
        Assert.Equal(FfbClipLevel.High, after.LastLapLevel);
    }

    [Fact]
    public void CleanLap_IsGreen_AndStaysShownWhenNotDriving()
    {
        var t = new FfbClipTracker();
        var r = Drive(t, 1800, 0, 5401, _ => 0f);
        Assert.True(r.HasLastLap);
        Assert.Equal(0.0, r.LastLapClipSeconds, 9);
        Assert.Equal(FfbClipLevel.None, r.LastLapLevel);

        var parked = t.Update(5401 * Dt, 0.01f, driving: false, 0f, true);
        Assert.True(parked.HasLastLap);
        Assert.Equal(60.0, parked.LastLapSeconds, 6);
        Assert.Equal(0.0, parked.CurrentLapSeconds);
    }

    [Fact]
    public void Tow_MidLap_LapIsNotCounted()
    {
        var t = new FfbClipTracker();
        Drive(t, 1800, 0, 1801, Corner);                                      // crosses the line: next lap is from the line
        // At frame 3000 the car jumps 600 frames (0.17 of the lap) ahead: a tow / reset
        var r = Drive(t, 1800, 1801, 4801, Corner, shift: k => k >= 3000 ? 600 : 0);
        Assert.False(r.HasLastLap);
    }

    [Fact]
    public void MissingFfbChannel_NeverReportsACleanLap()
    {
        var t = new FfbClipTracker();
        // Data on every frame except lap frames 2000…2009
        var r = Drive(t, 1800, 0, 5401, lf => lf is >= 2000 and < 2010 ? float.NaN : 0f);
        Assert.False(r.HasLastLap);

        var none = new FfbClipTracker().Update(1.0, 0.5f, true, float.NaN, false);
        Assert.False(none.HasData);
        Assert.False(none.HighRate);
    }

    [Fact]
    public void LineCrossing_SplitsTheFrameByDistance()
    {
        var t = new FfbClipTracker();
        // 0.1 s frames, 0.002 of the lap each, starting at 0.999: frame 1 crosses the line (0.999 → 0.001, half of
        // its travel before the line), frame 501 crosses again. Only the two crossing frames clip.
        // Measured lap: 0.05 (after line, frame 1) + 499 × 0.1 + 0.05 (before line, frame 501) = 50.0 s;
        // clipped: 0.05 + 0.05 = 0.1 s.
        FfbClipTelemetry r = new();
        for (int k = 0; k <= 501; k++)
        {
            float pct = (float)((0.999 + 0.002 * k) % 1.0);
            r = t.Update(k * 0.1, pct, true, k is 1 or 501 ? 1f : 0f, true);
        }
        Assert.True(r.HasLastLap);
        Assert.Equal(50.0, r.LastLapSeconds, 3);
        Assert.Equal(0.1, r.LastLapClipSeconds, 3);
        Assert.Equal(0.05, r.CurrentLapClipSeconds, 3); // the part of frame 501 after the line
    }
}
