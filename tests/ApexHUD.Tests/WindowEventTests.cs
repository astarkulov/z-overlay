using System.Runtime.ExceptionServices;
using System.Threading;
using System.Windows.Threading;
using ApexHUD.Core.Native;

namespace ApexHUD.Tests;

/// <summary>
/// The WinEvent watcher that replaced polling the foreground window (150 ms) and re-asserting "topmost" (2 s).
/// Whether Windows delivers the events while iRacing runs can only be seen live; here: what one event burst does,
/// which events are ignored, that nothing runs after Dispose, and that the real hooks install and come off again.
/// </summary>
public class WindowEventTests
{
    public WindowEventTests() => ApexHUD.Core.Diagnostics.Log.FilePath = null;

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

    private static void Pump()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background,
            new DispatcherOperationCallback(_ => { frame.Continue = false; return null; }), null);
        Dispatcher.PushFrame(frame);
    }

    [Fact]
    public void A_burst_of_window_events_is_one_update_after_the_burst() => OnSta(() =>
    {
        int calls = 0;
        var w = new ForegroundWatcher(() => calls++, install: false);
        var hwnd = new IntPtr(0x1234);
        void Raise(uint e, IntPtr h, int obj = 0) => w.OnWinEvent(IntPtr.Zero, e, h, obj, 0, 0, 0);

        // Alt+Tab away from a minimized window: minimize-end, foreground, foreground
        Raise(ForegroundWatcher.EVENT_SYSTEM_MINIMIZEEND, hwnd);
        Raise(ForegroundWatcher.EVENT_SYSTEM_FOREGROUND, hwnd);
        Raise(ForegroundWatcher.EVENT_SYSTEM_FOREGROUND, hwnd);
        Assert.Equal(0, calls); // never inside the WinEvent callback itself
        Pump();
        Assert.Equal(1, calls);
        Assert.Equal(3, w.Events);

        // Not about a window (OBJID_CARET = -8) or about no window: ignored
        Raise(ForegroundWatcher.EVENT_SYSTEM_FOREGROUND, hwnd, obj: -8);
        Raise(ForegroundWatcher.EVENT_SYSTEM_MOVESIZEEND, IntPtr.Zero);
        Pump();
        Assert.Equal(1, calls);

        // The next event is a new update
        Raise(ForegroundWatcher.EVENT_SYSTEM_MOVESIZEEND, hwnd);
        Pump();
        Assert.Equal(2, calls);

        // Disposed with an update already queued: it does not run, and later events do nothing
        Raise(ForegroundWatcher.EVENT_SYSTEM_FOREGROUND, hwnd);
        w.Dispose();
        Pump();
        Raise(ForegroundWatcher.EVENT_SYSTEM_FOREGROUND, hwnd);
        Pump();
        Assert.Equal(2, calls);
        Assert.Equal(2, w.Callbacks);
    });

    [Fact]
    public void The_hooks_install_on_a_ui_thread_and_come_off_again() => OnSta(() =>
    {
        var w = ForegroundWatcher.TryStart(() => { });
        Assert.NotNull(w);
        Assert.Equal(3, w!.HookCount); // foreground, move/size end, minimize start..end
        w.Dispose();
        Assert.Equal(0, w.HookCount);
        w.Dispose(); // twice is harmless
    });
}
