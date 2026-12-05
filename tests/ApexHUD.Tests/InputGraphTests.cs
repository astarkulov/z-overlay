using System.Runtime.ExceptionServices;
using System.Threading;
using System.Windows.Threading;
using ApexHUD.Controls;

namespace ApexHUD.Tests;

/// <summary>
/// The Inputs graph's x axis is time, not sample count. Samples are placed by hand; the expected positions are worked
/// out in the comments (x = (t − (newest − window)) / window).
/// </summary>
public class InputGraphTests
{
    private static void OnSta(Action action)
    {
        Exception? error = null;
        var t = new Thread(() =>
        {
            try { action(); }
            catch (Exception ex) { error = ex; }
            finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();
        if (error != null) ExceptionDispatchInfo.Capture(error).Throw();
    }

    [Fact]
    public void Samples_sit_at_their_own_time() => OnSta(() =>
    {
        var g = new InputGraphCanvas { WindowSeconds = 2.0 };
        // 30 Hz for 3 s: t = 10 + i/30, i = 0..90 (91 samples, the newest at 13.0)
        for (int i = 0; i <= 90; i++) g.PushSample(0.5f, 0f, 0f, false, 10.0 + i / 30.0);
        var vis = new (int Index, double X)[1024];
        int n = g.VisibleSamples(vis);
        // Window 11.0 .. 13.0: i = 30..90 (61 samples) plus i = 29 just before it
        Assert.Equal(62, n);
        Assert.Equal(-1.0 / 60.0, vis[0].X, 9); // t = 10.9667: (10.9667 − 11) / 2, just off the left edge
        Assert.Equal(0.0, vis[1].X, 9);         // t = 11.0 at the left edge
        Assert.Equal(0.5, vis[31].X, 9);        // t = 12.0 in the middle
        Assert.Equal(1.0, vis[61].X, 9);        // t = 13.0, the newest, at the right edge

        // A paused sim repeats its frame: the same time adds nothing
        g.PushSample(1f, 0f, 0f, false, 13.0);
        Assert.Equal(91, g.SampleCount);
        // Not a time: ignored
        g.PushSample(1f, 0f, 0f, false, double.NaN);
        Assert.Equal(91, g.SampleCount);

        // An earlier time (seek, new session, another source) starts a new trace
        g.PushSample(0f, 1f, 0f, false, 5.0);
        Assert.Equal(1, g.SampleCount);
        n = g.VisibleSamples(vis);
        Assert.Equal(1, n);
        Assert.Equal(1.0, vis[0].X, 9);
    });

    [Fact]
    public void The_window_is_the_same_length_at_any_sample_rate() => OnSta(() =>
    {
        foreach (double hz in new[] { 20.0, 60.0, 120.0 })
        {
            var g = new InputGraphCanvas { WindowSeconds = 2.0 };
            for (int i = 0; i <= (int)(hz * 5); i++) g.PushSample(0.3f, 0f, 0f, false, i / hz); // 0 .. 5 s
            var vis = new (int Index, double X)[1024];
            int n = g.VisibleSamples(vis);
            // 3.0 .. 5.0 s inclusive is 2·hz + 1 samples, plus the one before 3.0 s
            Assert.Equal((int)(hz * 2) + 2, n);
            Assert.Equal(0.0, vis[1].X, 9);
            Assert.Equal(1.0, vis[n - 1].X, 9);
        }
    });
}
