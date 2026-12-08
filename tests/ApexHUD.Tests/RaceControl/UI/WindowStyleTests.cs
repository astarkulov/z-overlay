using System.IO;
using System.Runtime.ExceptionServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using ApexHUD.Core.Native;
using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.Theme;
using ApexHUD.Tests.Compliance;
using ApexHUD.Windows.RaceControl;
using ApexHUD.Windows.RaceControl.Shell;
using ApexHUD.Windows.RaceControl.Views.PitWall;
using Forms = System.Windows.Forms;

namespace ApexHUD.Tests.RaceControl.UI;

/// <summary>
/// Runs WPF code on a fresh STA thread with its own dispatcher (as the other WPF tests do), one body at a time.
/// </summary>
/// <remarks>
/// DL-055: WPF keeps one process-wide BAML schema context (<c>XamlReader.BamlSharedSchemaContext</c>) whose known types
/// fill their member caches lazily and without a lock: <c>WpfXamlType.Members</c> creates its dictionary with a plain
/// check-then-store, and <c>CacheAndReturnXamlMember</c> reads it twice (<c>TryAdd</c>, then the indexer). When several
/// STA threads load BAML for the first time at once, one of them can replace the dictionary between the two reads and the
/// indexer throws <c>KeyNotFoundException</c> (seen as «The given key 'RowDefinitions' was not present» in
/// <c>InitializeComponent</c>). The application has one UI thread and never meets it; parallel test classes do. So the
/// bodies run under one process-wide lock.
/// <para>A <see cref="Run"/> called from inside a body (directly, or from a thread or task the body started) must not wait
/// for the lock its own caller holds — that would wait for itself forever. The lock is taken only by a caller outside every
/// body: the body's thread sets <see cref="InBody"/>, and an <see cref="AsyncLocal{T}"/> flows with the execution context
/// into the threads and tasks the body starts, while the caller's own context never sees it. A nested body runs while the
/// outer one waits for it in <c>Join</c>, so bodies still never overlap. Phase-2 tests with their own STA threads
/// (<c>InputGraphTests</c>, <c>TrackMapCanvasTests</c>, <c>WindowEventTests</c>) do not take the lock.</para>
/// </remarks>
internal static class Sta
{
    private static readonly object Gate = new();
    private static readonly AsyncLocal<bool> InBody = new();

    /// <summary>Whether the current code runs inside a body of <see cref="Run"/> (or a thread or task it started).</summary>
    internal static bool IsInBody => InBody.Value;

    public static void Run(Action action)
    {
        if (InBody.Value)
        {
            RunOnSta(action);
            return;
        }
        lock (Gate) RunOnSta(action);
    }

    private static void RunOnSta(Action action)
    {
        Exception? error = null;
        var t = new Thread(() =>
        {
            InBody.Value = true;
            try { action(); }
            catch (Exception ex) { error = ex; }
            finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();
        if (error != null) ExceptionDispatchInfo.Capture(error).Throw();
    }
}

/// <summary>
/// DL-055 — <see cref="Sta.Run"/> itself: bodies from parallel callers never overlap, and a <see cref="Sta.Run"/> nested in
/// a body (directly, from a thread the body started, from a task) runs instead of waiting for itself. Each call that could
/// hang if the lock were wrong runs on a helper thread joined with a deadline, so a regression fails instead of stopping
/// the run. The deadlines are long: the lock is shared with every UI test of the run, so a caller may wait behind them.
/// </summary>
public class StaTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromMinutes(5);

    /// <summary>Runs <paramref name="call"/> on a background thread; fails if it has not returned by the deadline.</summary>
    private static void WithinDeadline(string what, Action call)
    {
        Exception? error = null;
        var t = new Thread(() =>
        {
            try { call(); }
            catch (Exception ex) { error = ex; }
        }) { IsBackground = true, Name = "StaTests " + what };
        t.Start();
        Assert.True(t.Join(Deadline), what + ": not finished in " + Deadline + " (a Sta.Run waits for itself?)");
        if (error != null) ExceptionDispatchInfo.Capture(error).Throw();
    }

    [Fact]
    public void Bodies_of_parallel_callers_never_overlap()
    {
        const int callers = 8;
        int active = 0, maxActive = 0, ran = 0;
        var errors = new System.Collections.Concurrent.ConcurrentBag<Exception>();
        var start = new Barrier(callers);
        WithinDeadline("parallel callers", () =>
        {
            var threads = Enumerable.Range(0, callers).Select(_ => new Thread(() =>
            {
                try
                {
                    int caller = Environment.CurrentManagedThreadId;
                    start.SignalAndWait();
                    Sta.Run(() =>
                    {
                        int now = Interlocked.Increment(ref active);
                        int seen;
                        while ((seen = Volatile.Read(ref maxActive)) < now && Interlocked.CompareExchange(ref maxActive, now, seen) != seen) { }
                        Assert.Equal(ApartmentState.STA, Thread.CurrentThread.GetApartmentState());
                        Assert.NotEqual(caller, Environment.CurrentManagedThreadId); // the body runs on its own STA thread
                        Assert.True(Sta.IsInBody);
                        Thread.Sleep(20); // long enough for the other callers to arrive at the lock
                        Interlocked.Increment(ref ran);
                        Interlocked.Decrement(ref active);
                    });
                    Assert.False(Sta.IsInBody); // the caller's context never sees the flag of the body
                }
                catch (Exception ex) { errors.Add(ex); }
            }) { IsBackground = true }).ToList();
            threads.ForEach(t => t.Start());
            threads.ForEach(t => t.Join());
        });
        Assert.Empty(errors);
        Assert.Equal(callers, ran);
        Assert.Equal(1, maxActive);
    }

    [Fact]
    public void A_second_caller_waits_until_the_first_body_ends()
    {
        using var firstInside = new ManualResetEventSlim();
        using var releaseFirst = new ManualResetEventSlim();
        using var secondRan = new ManualResetEventSlim();
        var errors = new System.Collections.Concurrent.ConcurrentBag<Exception>();
        Thread Caller(Action body)
        {
            var t = new Thread(() =>
            {
                try { Sta.Run(body); }
                catch (Exception ex) { errors.Add(ex); }
            }) { IsBackground = true };
            t.Start();
            return t;
        }
        Thread? first = null, second = null;
        try
        {
            first = Caller(() =>
            {
                firstInside.Set();
                releaseFirst.Wait();
            });
            Assert.True(firstInside.Wait(Deadline), "the first body never started");

            second = Caller(secondRan.Set);
            // The first body holds the lock: the second must not start while it runs (a working lock never lets it)
            Assert.False(secondRan.Wait(TimeSpan.FromMilliseconds(300)), "the second body ran while the first was running");
        }
        finally
        {
            releaseFirst.Set();
        }
        Assert.True(first.Join(Deadline));
        Assert.True(secondRan.Wait(Deadline), "the second body never ran after the first ended");
        Assert.True(second!.Join(Deadline));
        Assert.Empty(errors);
    }

    [Fact]
    public void A_nested_call_from_the_body_its_threads_and_its_tasks_runs_and_does_not_wait_for_itself()
    {
        var outerThread = 0;
        var nested = new System.Collections.Concurrent.ConcurrentBag<(string Where, int Thread, ApartmentState State, bool InBody)>();
        void Record(string where) => nested.Add((where, Environment.CurrentManagedThreadId, Thread.CurrentThread.GetApartmentState(), Sta.IsInBody));

        WithinDeadline("nested calls", () =>
        {
            Assert.False(Sta.IsInBody);
            Sta.Run(() =>
            {
                outerThread = Environment.CurrentManagedThreadId;
                // 1. directly from the body
                Sta.Run(() => Record("direct"));
                // 2. twice nested
                Sta.Run(() => Sta.Run(() => Record("twice")));
                // 3. from a plain thread the body started and joins
                Exception? helperError = null;
                var helper = new Thread(() =>
                {
                    try { Sta.Run(() => Record("thread")); }
                    catch (Exception ex) { helperError = ex; }
                }) { IsBackground = true };
                helper.Start();
                Assert.True(helper.Join(Deadline), "the nested call from a thread of the body waited for itself");
                Assert.Null(helperError);
                // 4. from a task the body waits for
                Assert.True(Task.Run(() => Sta.Run(() => Record("task"))).Wait(Deadline), "the nested call from a task waited for itself");
                // 5. an exception of a nested body reaches the outer body, and the next nested call still runs
                Assert.Throws<InvalidOperationException>(() => Sta.Run(() => throw new InvalidOperationException("nested")));
                Sta.Run(() => Record("after-throw"));
            });
            Assert.False(Sta.IsInBody); // the caller's context is unchanged after the body
        });

        Assert.Equal(["after-throw", "direct", "task", "thread", "twice"], nested.Select(n => n.Where).Order().ToArray());
        Assert.All(nested, n =>
        {
            Assert.Equal(ApartmentState.STA, n.State);
            Assert.True(n.InBody);
            Assert.NotEqual(outerThread, n.Thread); // every nested body has its own STA thread
        });

        // The lock was released by the outer call: a new top-level call runs
        var ranAfter = false;
        WithinDeadline("call after the nested ones", () => Sta.Run(() => ranAfter = true));
        Assert.True(ranAfter);
    }
}

/// <summary>
/// T-UI-01 and T-UI-02 (window part) — 10 §7, 05 §11.1, 02 §7.1 C-06, AC-M-12, AC-M-13. The window is never shown:
/// it is created on an STA thread, its HWND is made with <c>WindowInteropHelper.EnsureHandle</c> (no Show), styles are
/// read back from the HWND, then the window is closed. Each test also checks that the HWND stayed invisible.
/// </summary>
/// <remarks>
/// Three layers of window geometry tests (DL-024):
/// 1. pure rules with literals — <see cref="WindowPlacementTests"/>;
/// 2. this class: the window with fake monitors (<see cref="WindowPlacementTests.Three"/>) and the bounds it commands,
///    <see cref="RaceControlWindow.TargetBounds"/>, against the literal monitor rectangles. The size of the real HWND is
///    not checked here: Windows caps a window at <see cref="SystemParameters.MaximumWindowTrackWidth"/> ×
///    <see cref="SystemParameters.MaximumWindowTrackHeight"/> (the virtual screen of this machine plus the frame), so a
///    fake 2560 × 1440 monitor on a 1920 × 1080 machine gives an HWND 1940 wide — a fact about the machine, not the code;
/// 3. <see cref="RealDisplayWindowTests"/>: the real monitors of this machine; expectations come from display parameters
///    the test reads itself (WPF <see cref="SystemParameters"/>, WinForms <c>Screen</c>), and the real HWND is checked.
/// </remarks>
public class WindowStyleTests
{
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_LAYERED = 0x00080000;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const uint GW_OWNER = 4;

    private static readonly IReadOnlyList<MonitorInfo> Monitors = WindowPlacementTests.Three;

    /// <summary>A hidden window with fake monitors and an HWND; never shown.</summary>
    private static (RaceControlWindow Window, IntPtr Hwnd) Hidden(ShellViewModel? shell = null, SavedWindowPlacement? saved = null,
        Action<SavedWindowPlacement>? save = null)
    {
        var w = new RaceControlWindow(shell, () => saved, save, _ => Monitors);
        var hwnd = new WindowInteropHelper(w).EnsureHandle();
        return (w, hwnd);
    }

    private static void AssertNeverShown(RaceControlWindow w, IntPtr hwnd)
    {
        Assert.False(w.IsVisible);
        Assert.False(Win32.IsWindowVisible(hwnd));
    }

    /// <summary>The bounds the window commanded (placement rules applied by the window), not the HWND Windows made of them.</summary>
    private static void AssertBounds(Rect expected, RaceControlWindow w)
    {
        var t = w.TargetBounds;
        Assert.False(t.IsEmpty, "no bounds commanded");
        Assert.Equal(expected.X, t.X, 6);
        Assert.Equal(expected.Y, t.Y, 6);
        Assert.Equal(expected.Width, t.Width, 6);
        Assert.Equal(expected.Height, t.Height, 6);
    }

    // ---------------- T-UI-01: a normal window (C-06) ----------------

    [Fact]
    public void Window_is_a_normal_window_in_the_taskbar_and_not_click_through() => Sta.Run(() =>
    {
        var (w, hwnd) = Hidden();
        try
        {
            Assert.NotEqual(IntPtr.Zero, hwnd);
            Assert.False(w.Topmost);
            Assert.True(w.ShowInTaskbar);
            Assert.False(w.AllowsTransparency);
            Assert.Equal(WindowStyle.SingleBorderWindow, w.WindowStyle);
            Assert.Equal(ResizeMode.CanResize, w.ResizeMode);
            Assert.Null(w.Owner);
            Assert.Equal(IntPtr.Zero, Win32.GetWindow(hwnd, GW_OWNER));
            Assert.True(w.Focusable);
            Assert.NotSame(w, Application.Current?.MainWindow);

            int ex = Win32.GetWindowLong(hwnd, Win32.GWL_EXSTYLE);
            Assert.Equal(0, ex & WS_EX_TRANSPARENT);
            Assert.Equal(0, ex & WS_EX_LAYERED);
            Assert.Equal(0, ex & WS_EX_NOACTIVATE);
            Assert.Equal(0, ex & WS_EX_TOOLWINDOW); // a tool window is not in the taskbar / Alt+Tab
            AssertNeverShown(w, hwnd);
        }
        finally { w.Close(); }
    });

    [Fact]
    public void Window_sources_contain_no_forbidden_window_mechanisms()
    {
        // 02 §7.1 C-06 and 10 §7.1 on the raw text (comments included) of Windows/RaceControl/**: nothing that makes the
        // window topmost, click-through or non-activating, steals focus, owns it, makes it MainWindow or ends the app
        var dir = Path.Combine(SourceScanner.RepoRoot, "Windows", "RaceControl");
        var files = Directory.EnumerateFiles(dir, "*.*", SearchOption.AllDirectories)
            .Where(f => f.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".xaml", StringComparison.OrdinalIgnoreCase))
            .ToList();
        Assert.True(files.Count >= 6, "Race Control window sources not found under " + dir);
        var forbidden = new[]
        {
            @"Topmost\s*=\s*""?\s*true", "SetOverlayWindowStyle", "WS_EX_TRANSPARENT", "WS_EX_LAYERED", "WS_EX_NOACTIVATE",
            "AllowsTransparency", "SetForegroundWindow", @"\.Activate\s*\(", @"\bShutdown\s*\(", @"MainWindow\s*=",
            @"\bOwner\s*=", "SetWindowLong", "SetWindowPos", "DllImport", "LibraryImport",
        };
        var hits = new List<string>();
        foreach (var f in files)
        {
            string text = File.ReadAllText(f);
            foreach (var p in forbidden)
                if (Regex.IsMatch(text, p, RegexOptions.IgnoreCase))
                    hits.Add(Path.GetFileName(f) + ": " + p);
        }
        Assert.True(hits.Count == 0, string.Join("; ", hits));
    }

    // ---------------- No focus taken from iRacing (10 §7.1) ----------------

    private sealed class FakeHost : IRaceControlWindowHost
    {
        public bool? ShownActivated;
        public int Shows;
        public bool Minimized;
        public int Restores;
        public event EventHandler? Closed;
        public void ShowWindow(bool activate) { ShownActivated = activate; Shows++; }
        public void RestoreIfMinimized() { Restores++; Minimized = false; }
        public bool IsMinimized => Minimized;
        public void Close() => Closed?.Invoke(this, EventArgs.Empty);
    }

    [Theory]
    [InlineData(RaceControlOpenReason.Hotkey, false)]
    [InlineData(RaceControlOpenReason.Tray, false)]
    [InlineData(RaceControlOpenReason.RaceStart, false)]
    [InlineData(RaceControlOpenReason.HubButton, true)]
    public void Hotkey_tray_and_race_start_show_without_activation(RaceControlOpenReason reason, bool activates)
    {
        Assert.Equal(activates, RaceControlWindowLauncher.ShouldActivate(reason));
        var host = new FakeHost();
        var launcher = new RaceControlWindowLauncher(() => host);
        Assert.Same(host, launcher.Open(reason));
        Assert.Equal(activates, host.ShownActivated);
    }

    [Fact]
    public void Launcher_keeps_one_window_and_creates_a_new_one_after_close()
    {
        // 10 §7.1: one window; reopening shows the existing one. T-UI-02: closing only closes the window
        var created = new List<FakeHost>();
        var launcher = new RaceControlWindowLauncher(() => { var h = new FakeHost(); created.Add(h); return h; });

        var first = (FakeHost)launcher.Open(RaceControlOpenReason.Hotkey);
        Assert.Same(first, launcher.Open(RaceControlOpenReason.Tray));
        Assert.Same(first, launcher.Open(RaceControlOpenReason.HubButton));
        Assert.Single(created);
        Assert.Equal(1, first.Shows);

        // A minimized window comes back only from the Hub button, never from hotkey / tray / race start
        first.Minimized = true;
        launcher.Open(RaceControlOpenReason.Hotkey);
        launcher.Open(RaceControlOpenReason.RaceStart);
        Assert.Equal(0, first.Restores);
        launcher.Open(RaceControlOpenReason.HubButton);
        Assert.Equal(1, first.Restores);

        first.Close();
        Assert.False(launcher.IsOpen);
        Assert.Null(launcher.Current);
        var second = (FakeHost)launcher.Open(RaceControlOpenReason.RaceStart);
        Assert.NotSame(first, second);
        Assert.Equal(2, created.Count);
        Assert.False(second.ShownActivated);
        first.Close(); // a late event of the old window does not drop the new one
        Assert.Same(second, launcher.Current);
    }

    [Fact]
    public void Non_activating_show_preparation_does_not_activate_or_maximize() => Sta.Run(() =>
    {
        // First start (maximized) opened by the hotkey: ShowActivated false, normal bounds over the primary work area
        var (w, hwnd) = Hidden();
        try
        {
            var plan = w.PrepareShow(activate: false);
            Assert.False(w.ShowActivated);
            Assert.False(plan.ShowActivated);
            Assert.True(plan.MaximizeOnFirstActivation);
            Assert.Equal(WindowState.Normal, w.WindowState);
            AssertBounds(new Rect(0, 0, 1920, 1040), w);
            Assert.Equal(RaceControlWindowMode.Maximized, w.Mode);
            Assert.Same(WindowPlacementTests.M1, w.CurrentMonitor);
            AssertNeverShown(w, hwnd);
        }
        finally { w.Close(); }
    });

    [Fact]
    public void Activating_show_preparation_places_the_saved_normal_bounds() => Sta.Run(() =>
    {
        var saved = new SavedWindowPlacement(@"\\.\DISPLAY2", new Rect(2100, 0, 1600, 900), Maximized: false, Fullscreen: false);
        var (w, hwnd) = Hidden(saved: saved);
        try
        {
            var plan = w.PrepareShow(activate: true);
            Assert.True(w.ShowActivated);
            Assert.False(plan.MaximizeAfterShow);
            AssertBounds(new Rect(2100, 0, 1600, 900), w);
            Assert.Equal(RaceControlWindowMode.Normal, w.Mode);
            AssertNeverShown(w, hwnd);
        }
        finally { w.Close(); }
    });

    // ---------------- Full screen F11 / Esc (10 §7.2) ----------------

    [Fact]
    public void F11_is_borderless_full_screen_on_the_monitor_bounds_and_Esc_leaves_it() => Sta.Run(() =>
    {
        var saved = new SavedWindowPlacement(@"\\.\DISPLAY2", new Rect(2100, 0, 1600, 900), false, false);
        var (w, hwnd) = Hidden(saved: saved);
        try
        {
            w.PrepareShow(activate: false);
            Assert.True(w.HandleKey(Key.F11, ModifierKeys.None));
            Assert.Equal(RaceControlWindowMode.Fullscreen, w.Mode);
            Assert.Equal(WindowStyle.None, w.WindowStyle);
            Assert.Equal(ResizeMode.NoResize, w.ResizeMode);
            Assert.Equal(WindowState.Normal, w.WindowState);
            AssertBounds(new Rect(1920, -200, 2560, 1440), w); // Bounds of DISPLAY2, not its work area
            Assert.False(w.Topmost);

            Assert.True(w.HandleKey(Key.Escape, ModifierKeys.None));
            Assert.Equal(RaceControlWindowMode.Normal, w.Mode);
            Assert.Equal(WindowStyle.SingleBorderWindow, w.WindowStyle);
            Assert.Equal(ResizeMode.CanResize, w.ResizeMode);
            AssertBounds(new Rect(2100, 0, 1600, 900), w);
            Assert.False(w.HandleKey(Key.Escape, ModifierKeys.None)); // nothing left to leave

            Assert.True(w.HandleKey(Key.F11, ModifierKeys.None));
            Assert.True(w.HandleKey(Key.F11, ModifierKeys.None)); // F11 again leaves too
            Assert.Equal(RaceControlWindowMode.Normal, w.Mode);
            AssertBounds(new Rect(2100, 0, 1600, 900), w);
            AssertNeverShown(w, hwnd);
        }
        finally { w.Close(); }
    });

    [Fact]
    public void Esc_first_restores_a_maximized_panel_then_leaves_full_screen() => Sta.Run(() =>
    {
        var (w, hwnd) = Hidden(saved: new SavedWindowPlacement(@"\\.\DISPLAY1", new Rect(100, 100, 1200, 800), false, false));
        try
        {
            w.PrepareShow(activate: true);
            w.EnterFullscreen(null);
            Assert.True(w.Shell.ToggleMaximize("strategist.charts"));
            Assert.True(w.HandleKey(Key.Escape, ModifierKeys.None));
            Assert.Null(w.Shell.MaximizedSlot);
            Assert.Equal(RaceControlWindowMode.Fullscreen, w.Mode);
            Assert.True(w.HandleKey(Key.Escape, ModifierKeys.None));
            Assert.Equal(RaceControlWindowMode.Normal, w.Mode);
            AssertNeverShown(w, hwnd);
        }
        finally { w.Close(); }
    });

    [Fact]
    public void Saved_fullscreen_placement_is_captured_with_its_return_state() => Sta.Run(() =>
    {
        SavedWindowPlacement? captured = null;
        var saved = new SavedWindowPlacement(@"\\.\DISPLAY2", new Rect(2100, 0, 1600, 900), false, false);
        var (w, hwnd) = Hidden(saved: saved, save: p => captured = p);
        w.PrepareShow(activate: false);
        w.EnterFullscreen(WindowPlacementTests.M1);
        AssertBounds(new Rect(0, 0, 1920, 1080), w);
        var p = w.CapturePlacement();
        Assert.True(p.Fullscreen);
        Assert.False(p.Maximized);
        Assert.Equal(@"\\.\DISPLAY1", p.DeviceName);
        AssertNeverShown(w, hwnd);

        // T-UI-02 (window): closing saves the placement and only closes this window
        bool closed = false;
        w.Closed += (_, _) => closed = true;
        w.Close();
        Assert.True(closed);
        Assert.NotNull(captured);
        Assert.True(captured!.Fullscreen);
    });

    // ---------------- "Переместить на монитор…" (10 §7.3) ----------------

    [Fact]
    public void Window_menu_lists_monitors_and_moves_the_window() => Sta.Run(() =>
    {
        var (w, hwnd) = Hidden(saved: new SavedWindowPlacement(@"\\.\DISPLAY1", new Rect(160, 70, 1600, 900), false, false));
        try
        {
            w.PrepareShow(activate: true);
            var menu = w.BuildWindowMenu(Monitors);
            var move = menu.Items.OfType<MenuItem>().Single(i => (string)i.Header == RaceControlWindow.MoveToMonitorHeader);
            Assert.Equal("Переместить на монитор…", RaceControlWindow.MoveToMonitorHeader);
            var items = move.Items.OfType<MenuItem>().ToList();
            Assert.Equal(new[] { "Монитор 1 · 1920 × 1080 · основной", "Монитор 2 · 2560 × 1440", "Монитор 3 · 1280 × 1024" },
                items.Select(i => (string)i.Header).ToArray());
            Assert.True(items[0].IsChecked);

            items[1].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Assert.Same(WindowPlacementTests.M2, w.CurrentMonitor);
            AssertBounds(new Rect(2080, -130, 1600, 900), w); // offset (160, 70) kept on DISPLAY2

            // Full screen re-stretches to the new monitor
            w.EnterFullscreen(null);
            AssertBounds(new Rect(1920, -200, 2560, 1440), w);
            w.MoveToMonitor(WindowPlacementTests.M3);
            AssertBounds(new Rect(-1280, 0, 1280, 1024), w);
            Assert.Equal(RaceControlWindowMode.Fullscreen, w.Mode);
            w.ExitFullscreen();
            Assert.Same(WindowPlacementTests.M3, w.CurrentMonitor);
            // Offset (160, 70) from DISPLAY2's work-area corner → (−1120, 70) on DISPLAY3, then clamped to its work area
            // (−1280, 0, 1280, 984): w = 1280, x = −1280, y = 70 (≤ 984 − 900 = 84)
            AssertBounds(new Rect(-1280, 70, 1280, 900), w);
            var nb = w.TargetBounds;
            Assert.True(WindowPlacementTests.M3.WorkArea.Contains(nb), nb.ToString());
            AssertNeverShown(w, hwnd);
        }
        finally { w.Close(); }
    });

    [Fact]
    public void Window_menu_has_density_scale_and_full_screen() => Sta.Run(() =>
    {
        var (w, _) = Hidden();
        try
        {
            var headers = w.BuildWindowMenu(Monitors).Items.OfType<MenuItem>().Select(i => (string)i.Header).ToList();
            Assert.Contains("Плотность", headers);
            Assert.Contains("Масштаб · 100 %", headers);
            Assert.Contains(RaceControlWindow.FullscreenHeader, headers);
            Assert.Contains(RaceControlWindow.MoveToMonitorHeader, headers);

            var density = w.BuildWindowMenu(Monitors).Items.OfType<MenuItem>().Single(i => (string)i.Header == "Плотность");
            var large = density.Items.OfType<MenuItem>().Single(i => (string)i.Header == "Крупная");
            large.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Assert.Equal(DensityMode.Large, w.Shell.Density);
        }
        finally { w.Close(); }
    });

    // ---------------- Density and scale in the window (10 §12, UX-07, UX-16) ----------------

    private static double RootScale(RaceControlWindow w)
    {
        var t = Assert.IsType<ScaleTransform>(w.ShellRoot.LayoutTransform);
        Assert.Equal(t.ScaleX, t.ScaleY);
        return t.ScaleX;
    }

    [Fact]
    public void Ctrl_plus_minus_zero_scale_the_root_layout_transform() => Sta.Run(() =>
    {
        var (w, hwnd) = Hidden();
        try
        {
            Assert.Equal(1.0, RootScale(w), 9);
            Assert.True(w.HandleKey(Key.OemPlus, ModifierKeys.Control));
            Assert.Equal(1.1, RootScale(w), 9);
            Assert.True(w.HandleKey(Key.Add, ModifierKeys.Control));
            Assert.Equal(1.2, RootScale(w), 9);
            for (int i = 0; i < 20; i++) w.HandleKey(Key.OemPlus, ModifierKeys.Control);
            Assert.Equal(2.0, RootScale(w), 9);
            Assert.True(w.HandleKey(Key.D0, ModifierKeys.Control));
            Assert.Equal(1.0, RootScale(w), 9);
            for (int i = 0; i < 20; i++) w.HandleKey(Key.OemMinus, ModifierKeys.Control);
            Assert.Equal(0.8, RootScale(w), 9);
            Assert.True(w.HandleKey(Key.Subtract, ModifierKeys.Control));
            Assert.Equal(0.8, RootScale(w), 9);
            Assert.True(w.HandleKey(Key.NumPad0, ModifierKeys.Control));
            Assert.Equal(1.0, RootScale(w), 9);
            // The scale is on the root inside the window, not the window size: DPI of Windows is not involved
            Assert.Null(w.LayoutTransform as ScaleTransform);
            AssertNeverShown(w, hwnd);
        }
        finally { w.Close(); }
    });

    [Fact]
    public void Ctrl_digits_switch_workspaces_and_Ctrl_Alt_digits_switch_density() => Sta.Run(() =>
    {
        var (w, _) = Hidden();
        try
        {
            for (int d = 1; d <= 6; d++)
            {
                Assert.True(w.HandleKey(Key.D0 + d, ModifierKeys.Control));
                Assert.Equal((WorkspaceId)d, w.Shell.ActiveWorkspace);
                Assert.Equal(Workspaces.Get((WorkspaceId)d).Title, w.WorkspaceTitleText.Text);
            }
            Assert.True(w.HandleKey(Key.NumPad2, ModifierKeys.Control));
            Assert.Equal(WorkspaceId.Strategist, w.Shell.ActiveWorkspace);
            Assert.False(w.HandleKey(Key.D7, ModifierKeys.Control));

            Assert.True(w.HandleKey(Key.D1, ModifierKeys.Control | ModifierKeys.Alt));
            Assert.Equal(DensityMode.Compact, w.Shell.Density);
            Assert.Equal(13.0, (double)w.Resources[LabWorkspace.SizeKeys.DataFontSize]);
            Assert.True(w.HandleKey(Key.D3, ModifierKeys.Control | ModifierKeys.Alt));
            Assert.Equal(DensityMode.Large, w.Shell.Density);
            Assert.Equal(LabWorkspace.LargeSizes.DataFontSize, (double)w.Resources[LabWorkspace.SizeKeys.DataFontSize]);
            Assert.Equal(LabWorkspace.LargeSizes.RowHeight, (double)w.Resources[LabWorkspace.SizeKeys.RowHeight]);
            Assert.True(w.HandleKey(Key.D2, ModifierKeys.Control | ModifierKeys.Alt));
            Assert.Equal(DensityMode.Comfortable, w.Shell.Density);
            Assert.False(w.HandleKey(Key.D4, ModifierKeys.Control | ModifierKeys.Alt));
            // Ctrl+Alt+digit does not switch the workspace
            Assert.Equal(WorkspaceId.Strategist, w.Shell.ActiveWorkspace);
            Assert.False(w.HandleKey(Key.A, ModifierKeys.None));
        }
        finally { w.Close(); }
    });

    // ---------------- Ctrl+Z / Ctrl+Y anywhere in the window → the Pit Wall undo stack (DL-033, UI-01-f3) ----------------

    /// <summary>Accepts every command and keeps it (HistoryEngine is not wired: 05 §12 command entry, as in UI-03 tests).</summary>
    private sealed class RecordingSink : IRaceCommandSink
    {
        public readonly List<RaceCommand> Accepted = new();
        public bool TryEnqueue(RaceCommand command)
        {
            Accepted.Add(command);
            return true;
        }
    }

    /// <summary>Synthetic frame: one car (#77, entry 0) on its 14th visit, in its box — its card takes the focus by itself.</summary>
    private static RaceControlFrame OneCarInItsBox() => new()
    {
        FrameSeq = 1,
        SessionTime = 1000,
        Rows = [new RowModel { EntryId = 0, CarIdx = 0, CarNumber = "77", ClassName = "GT3" }],
        Queue = new ObservationQueueView
        {
            Active = [new ObservationCard { EntryId = 0, VisitNumber = 14, Phase = CardPhase.InStall, EntryTime = 980, StallStart = 990 }],
        },
    };

    [Fact]
    public void Ctrl_Z_and_Ctrl_Y_anywhere_in_the_window_go_to_the_Pit_Wall_undo_stack() => Sta.Run(() =>
    {
        // DL-033: until a common undo service exists, the window keys of 10 §9 («Ctrl+Z / Ctrl+Y (Ctrl+Shift+Z) — окно»)
        // drive the Pit Wall stack of UI-03, also from a workspace without Pit Wall. Registered the way a host does it.
        var (w, hwnd) = Hidden();
        try
        {
            var sink = new RecordingSink();
            var pitWall = new PitWallViewModel(sink);
            Assert.Null(w.UndoTarget);
            PitWallView.Register(w, pitWall);
            Assert.Same(pitWall, w.UndoTarget); // «Стратег» shows «Очередь Pit Wall»
            w.ApplyFrame(OneCarInItsBox());

            Assert.True(pitWall.PressDigit(2)); // «4 шины» on the card in focus: one accepted command
            var add = Assert.IsType<AddObservation>(Assert.Single(sink.Accepted));
            Guid id = add.ObservationId;

            // «Тайминг» has no Pit Wall panel; the keyboard focus is on an ordinary control
            Assert.True(w.HandleKey(Key.D5, ModifierKeys.Control));
            Assert.Equal(WorkspaceId.Timing, w.Shell.ActiveWorkspace);
            var button = new Button();

            Assert.True(w.HandleKey(Key.Z, ModifierKeys.Control, button));
            Assert.Equal(new RetractObservation(id), sink.Accepted[^1]);
            Assert.Equal(2, sink.Accepted.Count);
            Assert.False(pitWall.CanUndo);
            Assert.True(pitWall.CanRedo);

            Assert.True(w.HandleKey(Key.Y, ModifierKeys.Control, button));
            Assert.Equal(new ReinstateObservation(id), sink.Accepted[^1]);
            Assert.Equal(3, sink.Accepted.Count);

            Assert.True(w.HandleKey(Key.Z, ModifierKeys.Control)); // no focus information: not a text field
            Assert.Equal(new RetractObservation(id), sink.Accepted[^1]);
            Assert.True(w.HandleKey(Key.Z, ModifierKeys.Control | ModifierKeys.Shift, button)); // Ctrl+Shift+Z = redo
            Assert.Equal(new ReinstateObservation(id), sink.Accepted[^1]);
            Assert.Equal(5, sink.Accepted.Count);

            // The same keys in the Pit Wall workspace (the view is there): still one command per key
            Assert.True(w.HandleKey(Key.D3, ModifierKeys.Control));
            Assert.Equal(WorkspaceId.PitWall, w.Shell.ActiveWorkspace);
            Assert.True(w.HandleKey(Key.Z, ModifierKeys.Control, button));
            Assert.Equal(new RetractObservation(id), sink.Accepted[^1]);
            Assert.Equal(6, sink.Accepted.Count);

            // Not undo keys: Ctrl+Alt+Z (AltGr on some layouts), Ctrl+Shift+Y, a plain Z
            Assert.False(w.HandleKey(Key.Z, ModifierKeys.Control | ModifierKeys.Alt, button));
            Assert.False(w.HandleKey(Key.Y, ModifierKeys.Control | ModifierKeys.Shift, button));
            Assert.False(w.HandleKey(Key.Z, ModifierKeys.None, button));
            Assert.Equal(6, sink.Accepted.Count);

            // Empty redo side after the last undo was redone and undone again: the key is still the window's, nothing is sent
            Assert.True(w.HandleKey(Key.Y, ModifierKeys.Control, button));
            Assert.Equal(new ReinstateObservation(id), sink.Accepted[^1]);
            Assert.True(w.HandleKey(Key.Y, ModifierKeys.Control, button));
            Assert.Equal(7, sink.Accepted.Count);

            AssertNeverShown(w, hwnd);
        }
        finally { w.Close(); }
    });

    [Fact]
    public void In_a_text_field_Ctrl_Z_and_Ctrl_Y_stay_the_fields_own_undo() => Sta.Run(() =>
    {
        // DL-033: «фокус в поле ввода текста — штатная отмена поля»: the window does not take the key, nothing is sent
        var (w, hwnd) = Hidden();
        try
        {
            var sink = new RecordingSink();
            var pitWall = new PitWallViewModel(sink);
            PitWallView.Register(w, pitWall);
            w.ApplyFrame(OneCarInItsBox());
            Assert.True(pitWall.PressDigit(2));
            Assert.Single(sink.Accepted);

            foreach (var field in new object[] { new TextBox(), new RichTextBox() })
            {
                Assert.False(w.HandleKey(Key.Z, ModifierKeys.Control, field));
                Assert.False(w.HandleKey(Key.Y, ModifierKeys.Control, field));
                Assert.False(w.HandleKey(Key.Z, ModifierKeys.Control | ModifierKeys.Shift, field));
            }
            Assert.Single(sink.Accepted);
            Assert.True(pitWall.CanUndo);
            Assert.False(pitWall.CanRedo);

            // Outside the field the same key is the window's again
            Assert.True(w.HandleKey(Key.Z, ModifierKeys.Control, new Button()));
            Assert.IsType<RetractObservation>(sink.Accepted[^1]);
            AssertNeverShown(w, hwnd);
        }
        finally { w.Close(); }
    });

    [Fact]
    public void Without_a_Pit_Wall_the_window_leaves_Ctrl_Z_and_follows_a_re_registered_one() => Sta.Run(() =>
    {
        var (w, _) = Hidden();
        try
        {
            // No S-04 views: nothing to undo, the key is not taken
            Assert.Null(w.UndoTarget);
            Assert.False(w.HandleKey(Key.Z, ModifierKeys.Control, new Button()));
            Assert.False(w.HandleKey(Key.Y, ModifierKeys.Control, new Button()));

            var first = new PitWallViewModel(new RecordingSink());
            PitWallView.Register(w, first);
            Assert.Same(first, w.UndoTarget);

            // A host that registers Pit Wall again (new view-model): the keys follow the new stack, not the old one
            var secondSink = new RecordingSink();
            var second = new PitWallViewModel(secondSink);
            PitWallView.Register(w, second);
            Assert.Same(second, w.UndoTarget);
            w.ApplyFrame(OneCarInItsBox());
            Assert.True(second.PressDigit(2));
            Assert.True(w.HandleKey(Key.Z, ModifierKeys.Control, new Button()));
            Assert.IsType<RetractObservation>(secondSink.Accepted[^1]);
            Assert.Equal(2, secondSink.Accepted.Count);
        }
        finally { w.Close(); }
    });

    private static IEnumerable<TextBlock> TextBlocks(DependencyObject root)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            if (child is TextBlock tb) yield return tb;
            foreach (var t in TextBlocks(child)) yield return t;
        }
    }

    [Theory]
    [InlineData(DensityMode.Compact)]
    [InlineData(DensityMode.Comfortable)]
    [InlineData(DensityMode.Large)]
    public void Shell_text_is_never_below_10px_in_any_density(DensityMode mode) => Sta.Run(() =>
    {
        // UX-07 at 100 %: labels ≥ 10 px; every TextBlock of the shell (strip, rail, tabs, placeholders, empty state)
        var (w, _) = Hidden(new ShellViewModel(density: mode));
        try
        {
            foreach (var ws in Enum.GetValues<WorkspaceId>())
            {
                w.Shell.SwitchWorkspace(ws);
                var blocks = TextBlocks(w).ToList();
                Assert.True(blocks.Count >= 10, "shell text not found");
                foreach (var tb in blocks)
                    Assert.True(tb.FontSize >= 10, $"{mode} {ws}: \"{tb.Text}\" {tb.FontSize}px");
                Assert.Equal(LabWorkspace.Sizes(mode).CaptionFontSize,
                    blocks.Where(b => b.Text == "Стратег").Select(b => b.FontSize).Min());
            }
        }
        finally { w.Close(); }
    });

    // ---------------- Empty state (10 §10) ----------------

    [Fact]
    public void Empty_window_shows_no_race_and_no_zeros() => Sta.Run(() =>
    {
        var (w, hwnd) = Hidden();
        try
        {
            Assert.Equal(Visibility.Visible, w.EmptyState.Visibility);
            Assert.Equal("Нет гонки", w.EmptyStateTitle.Text);
            Assert.Equal("Нет гонки", w.StatusChipText.Text);
            foreach (var ws in Enum.GetValues<WorkspaceId>())
            {
                w.Shell.SwitchWorkspace(ws);
                foreach (var tb in TextBlocks(w))
                    Assert.DoesNotMatch(@"(?<![\w.,:])0(?![\w.,:])", tb.Text);
            }

            w.ApplyFrame(new RaceControlFrame { FrameSeq = 1, Rows = [new RowModel { EntryId = 3 }], Summary = new RaceSummary { DataFreshness = Freshness.Fresh } });
            Assert.Equal(Visibility.Collapsed, w.EmptyState.Visibility);
            Assert.Equal("данные свежие", w.StatusChipText.Text);
            w.ApplyFrame(RaceControlFrame.Empty);
            Assert.Equal(Visibility.Visible, w.EmptyState.Visibility);
            AssertNeverShown(w, hwnd);
        }
        finally { w.Close(); }
    });

    [Fact]
    public void Section_views_survive_layout_changes() => Sta.Run(() =>
    {
        var (w, _) = Hidden();
        try
        {
            int created = 0;
            w.SetSectionView(SectionId.Strategy, () => { created++; return new Border { Tag = "strategy" }; });
            Assert.Equal(1, created); // Стратег shows S-03
            w.Shell.ToggleMaximize("strategist.charts");
            w.Shell.RestoreMaximized();
            w.Shell.SwitchWorkspace(WorkspaceId.Timing);
            w.Shell.SwitchWorkspace(WorkspaceId.Strategist);
            w.Shell.Density = DensityMode.Large;
            Assert.Equal(1, created); // the same instance is moved, so its state (selection, scroll) is kept
            w.Shell.SwitchWorkspace(WorkspaceId.Engineer);
            Assert.Equal(2, created); // another slot (Инженер, «Топливо и стинт») has its own view
        }
        finally { w.Close(); }
    });

    // ---------------- UI-10M: scroll bars of the dark theme (09 §6.13, DL-065) ----------------

    private static Brush? ThumbBrush(ScrollBar bar)
    {
        bar.ApplyTemplate();
        var thumb = bar.Track?.Thumb;
        if (thumb == null) return null;
        thumb.ApplyTemplate();
        return VisualTreeHelper.GetChildrenCount(thumb) > 0 && VisualTreeHelper.GetChild(thumb, 0) is Border b ? b.Background : null;
    }

    private static IEnumerable<ScrollBar> Bars(DependencyObject root)
    {
        if (root is UIElement { IsVisible: false }) yield break;
        if (root is ScrollBar bar) yield return bar;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            foreach (var b in Bars(VisualTreeHelper.GetChild(root, i))) yield return b;
    }

    [Fact]
    public void Scroll_bars_of_the_window_are_dark_and_the_rest_of_the_app_keeps_its_own() => Sta.Run(() =>
    {
        // 09 §6.13: 10 px, track Panel, thumb LineStrong, no arrow buttons; in the window's resources only (overlays and
        // the Hub of phase 2 are not touched)
        var data = StrategistScenario.Data;
        string dir = Path.Combine(Path.GetTempPath(), "ApexHUD.Tests", "ui10m-bars-" + Guid.NewGuid().ToString("N"));
        Style windowStyle;
        try
        {
            using var stage = ApexHUD.Core.Diagnostics.CaptureStage.ForWindow(
                new ApexHUD.Core.Diagnostics.ViewSpec(new ApexHUD.Core.Diagnostics.CaptureSize(1920, 1080), DensityMode.Comfortable, WorkspaceId.Timing),
                new RecordingSink(), new ApexHUD.Core.Telemetry.TrackMap.TrackMapStore(dir));
            stage.Attach(data.Final);
            windowStyle = Assert.IsType<Style>(stage.Window.Resources[typeof(ScrollBar)]);
            var bars = Bars(stage.Host).ToList();
            Assert.True(bars.Count > 0, "no visible scroll bar in «Тайминг» with the rows of SC-14: the check saw nothing");
            foreach (var bar in bars)
            {
                string what = bar.Orientation + " scroll bar " + bar.ActualWidth + " × " + bar.ActualHeight;
                Assert.True(ReferenceEquals(windowStyle, bar.Style), what + ": not the window's style");
                Assert.True(ReferenceEquals(LabWorkspace.Panel, bar.Background), what + ": track is not Panel");
                Assert.True(Math.Abs((bar.Orientation == Orientation.Vertical ? bar.ActualWidth : bar.ActualHeight) - 10) < 0.5, what + ": not 10 px thick");
                Assert.True(ReferenceEquals(LabWorkspace.LineStrong, ThumbBrush(bar)), what + ": thumb is not LineStrong");
                Assert.False(Descendants(bar).Any(d => d is RepeatButton { Content: not null }), what + ": has arrow buttons");
            }
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }

        // A scroll bar outside the window (an overlay, the Hub) does not get the style of the window
        var outside = new ScrollBar { Orientation = Orientation.Vertical };
        var host = new Border { Child = outside, Width = 20, Height = 200 };
        host.Measure(new Size(20, 200));
        host.Arrange(new Rect(0, 0, 20, 200));
        Assert.NotSame(windowStyle, outside.Style);
        Assert.NotSame(LabWorkspace.Panel, outside.Background);
    });

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var c = VisualTreeHelper.GetChild(root, i);
            yield return c;
            foreach (var d in Descendants(c)) yield return d;
        }
    }
}

/// <summary>
/// T-UI-01…03 on the real display configuration of this machine (10 §7.2–7.5, UX-14), with one monitor or several.
/// The window uses its own monitor source (<c>MonitorEnumerator.FromSystem</c>); every expectation is built from display
/// parameters the test reads itself — WPF <see cref="SystemParameters"/> (primary screen, work area, virtual screen,
/// maximum track size) and WinForms <c>Screen</c> (per-monitor rectangles in pixels) — never from the code under test
/// and never from the developer's monitor. The HWND is checked with <c>GetWindowRect</c> (existing interop, 02 §4).
/// The window is never shown.
/// </summary>
public class RealDisplayWindowTests
{
    /// <summary>Pixels per DIP of this system-aware process, from two independent reads of the primary screen.</summary>
    private static double Scale => Forms.Screen.PrimaryScreen!.Bounds.Width / SystemParameters.PrimaryScreenWidth;

    private static Rect Dip(System.Drawing.Rectangle px) =>
        new(px.X / Scale, px.Y / Scale, px.Width / Scale, px.Height / Scale);

    private static (RaceControlWindow Window, IntPtr Hwnd) Real(SavedWindowPlacement? saved = null)
    {
        var w = new RaceControlWindow(null, () => saved, null);
        var hwnd = new WindowInteropHelper(w).EnsureHandle();
        return (w, hwnd);
    }

    private static void AssertNeverShown(RaceControlWindow w, IntPtr hwnd)
    {
        Assert.False(w.IsVisible);
        Assert.False(Win32.IsWindowVisible(hwnd));
    }

    private static void AssertRect(Rect expected, Rect actual, double tol, string what)
    {
        Assert.True(Math.Abs(expected.X - actual.X) <= tol && Math.Abs(expected.Y - actual.Y) <= tol
            && Math.Abs(expected.Width - actual.Width) <= tol && Math.Abs(expected.Height - actual.Height) <= tol,
            $"{what}: expected {expected}, actual {actual}, tolerance {tol}");
    }

    /// <summary>The HWND in pixels.</summary>
    private static System.Drawing.Rectangle WindowRect(IntPtr hwnd)
    {
        Assert.True(Win32.GetWindowRect(hwnd, out var r));
        return System.Drawing.Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
    }

    /// <summary>
    /// The window as WPF reports it back from the HWND. The HWND has whole pixels, so a DIP value that is not a whole
    /// number of pixels comes back within one pixel (1 / <see cref="Scale"/> DIP).
    /// </summary>
    private static void AssertRealBounds(Rect expected, Window w, string what) =>
        AssertRect(expected, new Rect(w.Left, w.Top, w.Width, w.Height), 1 / Scale + 1e-9, what);

    [Fact]
    public void Monitor_list_matches_the_display_parameters_of_this_machine() => Sta.Run(() =>
    {
        var (w, hwnd) = Real();
        try
        {
            var monitors = w.GetMonitors();
            var screens = Forms.Screen.AllScreens;
            Assert.Equal(screens.Length, monitors.Count);
            Assert.Single(monitors, m => m.IsPrimary);

            // Primary: WPF's own reads (SM_CXSCREEN/SM_CYSCREEN, SPI_GETWORKAREA) in DIP; the primary is at (0, 0)
            var primary = monitors.Single(m => m.IsPrimary);
            AssertRect(new Rect(0, 0, SystemParameters.PrimaryScreenWidth, SystemParameters.PrimaryScreenHeight), primary.Bounds, 1e-6, "primary bounds");
            AssertRect(SystemParameters.WorkArea, primary.WorkArea, 1e-6, "primary work area");

            // All monitors together cover exactly the virtual screen
            var union = Rect.Empty;
            foreach (var m in monitors) union.Union(m.Bounds);
            AssertRect(new Rect(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop,
                SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight), union, 1e-6, "virtual screen");

            // Each monitor: the same device, its pixel size, and DIP = pixels / scale
            foreach (var s in screens)
            {
                var m = Assert.Single(monitors, x => x.DeviceName == s.DeviceName);
                Assert.Equal(s.Primary, m.IsPrimary);
                Assert.Equal(s.Bounds.Width, m.PixelWidth);
                Assert.Equal(s.Bounds.Height, m.PixelHeight);
                AssertRect(Dip(s.Bounds), m.Bounds, 1e-6, s.DeviceName + " bounds");
                AssertRect(Dip(s.WorkingArea), m.WorkArea, 1e-6, s.DeviceName + " work area");
            }
            AssertNeverShown(w, hwnd);
        }
        finally { w.Close(); }
    });

    [Fact]
    public void F11_covers_the_bounds_of_each_real_monitor_and_Esc_returns_to_the_saved_bounds() => Sta.Run(() =>
    {
        foreach (var s in Forms.Screen.AllScreens)
        {
            // A normal-state rectangle inside this monitor's work area, so the placement keeps it as is (UX-14):
            // the minimum size 960 × 600 or the whole work area if it is smaller, centred
            var wa = Dip(s.WorkingArea);
            double nw = Math.Min(960, wa.Width), nh = Math.Min(600, wa.Height);
            var normal = new Rect(wa.X + Math.Floor((wa.Width - nw) / 2), wa.Y + Math.Floor((wa.Height - nh) / 2), nw, nh);
            var (w, hwnd) = Real(new SavedWindowPlacement(s.DeviceName, normal, false, false));
            try
            {
                w.PrepareShow(activate: false);
                Assert.Equal(s.DeviceName, w.CurrentMonitor!.DeviceName);
                Assert.Equal(RaceControlWindowMode.Normal, w.Mode);
                AssertRect(normal, w.TargetBounds, 1e-6, s.DeviceName + " normal target");
                AssertRealBounds(normal, w, s.DeviceName + " normal HWND");

                Assert.True(w.HandleKey(Key.F11, ModifierKeys.None));
                Assert.Equal(RaceControlWindowMode.Fullscreen, w.Mode);
                Assert.Equal(WindowStyle.None, w.WindowStyle);
                Assert.False(w.Topmost);
                var bounds = Dip(s.Bounds);
                AssertRect(bounds, w.TargetBounds, 1e-6, s.DeviceName + " full screen target");
                // A real monitor always fits the size Windows allows (the virtual screen plus the frame)
                Assert.True(bounds.Width <= SystemParameters.MaximumWindowTrackWidth && bounds.Height <= SystemParameters.MaximumWindowTrackHeight);
                // The HWND covers exactly the monitor, taskbar included (10 §7.2): Bounds, not the work area
                Assert.Equal(s.Bounds, WindowRect(hwnd));
                AssertRealBounds(bounds, w, s.DeviceName + " full screen HWND");

                Assert.True(w.HandleKey(Key.Escape, ModifierKeys.None));
                Assert.Equal(RaceControlWindowMode.Normal, w.Mode);
                Assert.Equal(WindowStyle.SingleBorderWindow, w.WindowStyle);
                AssertRect(normal, w.TargetBounds, 1e-6, s.DeviceName + " back target");
                AssertRealBounds(normal, w, s.DeviceName + " back HWND");
                AssertNeverShown(w, hwnd);
            }
            finally { w.Close(); }
        }
    });

    [Fact]
    public void Move_to_monitor_menu_lists_the_real_monitors_and_full_screen_follows() => Sta.Run(() =>
    {
        var (w, hwnd) = Real();
        try
        {
            w.PrepareShow(activate: false);
            var screens = Forms.Screen.AllScreens;
            var move = w.BuildWindowMenu(w.GetMonitors()).Items.OfType<MenuItem>().Single(i => (string)i.Header == RaceControlWindow.MoveToMonitorHeader);
            var items = move.Items.OfType<MenuItem>().ToList();
            // 10 §7.3 label format with the pixel sizes Windows reports for each screen, in the order Windows lists them
            var expected = screens.Select((s, i) => $"Монитор {i + 1} · {s.Bounds.Width} × {s.Bounds.Height}{(s.Primary ? " · основной" : "")}").ToArray();
            Assert.Equal(expected, items.Select(i => (string)i.Header).ToArray());

            w.EnterFullscreen(null); // first start: on the primary monitor
            Assert.Equal(Forms.Screen.PrimaryScreen!.Bounds, WindowRect(hwnd));
            for (int i = 0; i < screens.Length; i++)
            {
                items[i].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                Assert.Equal(screens[i].DeviceName, w.CurrentMonitor!.DeviceName);
                Assert.Equal(RaceControlWindowMode.Fullscreen, w.Mode);
                AssertRect(Dip(screens[i].Bounds), w.TargetBounds, 1e-6, screens[i].DeviceName + " target");
                Assert.Equal(screens[i].Bounds, WindowRect(hwnd));
            }
            AssertNeverShown(w, hwnd);
        }
        finally { w.Close(); }
    });

    [Fact]
    public void Windows_caps_a_window_larger_than_the_virtual_screen_but_the_target_keeps_the_monitor_bounds() => Sta.Run(() =>
    {
        // DL-024: the cause of 1940 instead of 2560. A fake monitor 1000 DIP wider and higher than the whole virtual
        // screen of this machine: the window commands its bounds, Windows makes the HWND only as large as the maximum
        // track size (default WM_GETMINMAXINFO, SM_CXMAXTRACK × SM_CYMAXTRACK) and WPF reports that size back
        var huge = new Rect(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop,
            SystemParameters.VirtualScreenWidth + 1000, SystemParameters.VirtualScreenHeight + 1000);
        var fake = new MonitorInfo(@"\\.\FAKE", huge, huge, true, 1, 1);
        var w = new RaceControlWindow(null, () => null, null, _ => [fake]);
        var hwnd = new WindowInteropHelper(w).EnsureHandle();
        try
        {
            w.EnterFullscreen(fake);
            AssertRect(huge, w.TargetBounds, 1e-6, "target");
            Assert.True(SystemParameters.MaximumWindowTrackWidth < huge.Width && SystemParameters.MaximumWindowTrackHeight < huge.Height);
            var px = WindowRect(hwnd);
            Assert.Equal(SystemParameters.MaximumWindowTrackWidth * Scale, px.Width, 1.0);
            Assert.Equal(SystemParameters.MaximumWindowTrackHeight * Scale, px.Height, 1.0);
            Assert.Equal(SystemParameters.MaximumWindowTrackWidth, w.Width, 1 / Scale + 1e-9);
            Assert.Equal(SystemParameters.MaximumWindowTrackHeight, w.Height, 1 / Scale + 1e-9);
            AssertNeverShown(w, hwnd);
        }
        finally { w.Close(); }
    });

    [Fact]
    public void F11_and_Esc_return_to_saved_bounds_larger_than_the_windows_cap() => Sta.Run(() =>
    {
        // DL-025: catches a rollback of CurrentBounds() to reading the HWND size (Width/Height) on any machine.
        // A fake monitor 1000 DIP wider and higher than the virtual screen of this machine, and saved normal bounds
        // 500 DIP wider and higher than the virtual screen: larger than the size Windows allows (SM_CXMAXTRACK ×
        // SM_CYMAXTRACK, the virtual screen plus the frame), but inside the fake work area, so the placement keeps them.
        // Windows caps the HWND; the window must still return to the saved bounds, not to the capped size.
        double vl = SystemParameters.VirtualScreenLeft, vt = SystemParameters.VirtualScreenTop;
        double vw = SystemParameters.VirtualScreenWidth, vh = SystemParameters.VirtualScreenHeight;
        var huge = new Rect(vl, vt, vw + 1000, vh + 1000);
        var fake = new MonitorInfo(@"\\.\FAKE", huge, huge, true, 1, 1);
        var saved = new Rect(vl + 100, vt + 100, vw + 500, vh + 500);
        var w = new RaceControlWindow(null, () => new SavedWindowPlacement(@"\\.\FAKE", saved, Maximized: false, Fullscreen: false),
            null, _ => [fake]);
        var hwnd = new WindowInteropHelper(w).EnsureHandle();
        try
        {
            w.PrepareShow(activate: false);
            Assert.Equal(RaceControlWindowMode.Normal, w.Mode);
            AssertRect(saved, w.TargetBounds, 1e-6, "normal target");
            // Precondition that makes the test sensitive: the saved size is over the cap, and WPF reports the capped size
            Assert.True(SystemParameters.MaximumWindowTrackWidth < saved.Width && SystemParameters.MaximumWindowTrackHeight < saved.Height,
                $"cap {SystemParameters.MaximumWindowTrackWidth} × {SystemParameters.MaximumWindowTrackHeight}, saved {saved}");
            Assert.True(w.Width < saved.Width - 1 && w.Height < saved.Height - 1, $"HWND not capped: {w.Width} × {w.Height}, saved {saved}");

            Assert.True(w.HandleKey(Key.F11, ModifierKeys.None));
            Assert.Equal(RaceControlWindowMode.Fullscreen, w.Mode);
            AssertRect(huge, w.TargetBounds, 1e-6, "full screen target");

            Assert.True(w.HandleKey(Key.Escape, ModifierKeys.None));
            Assert.Equal(RaceControlWindowMode.Normal, w.Mode);
            AssertRect(saved, w.TargetBounds, 1e-6, "target after Esc");
            // What is saved on close is the same saved rectangle, not the capped HWND size
            AssertRect(saved, w.CapturePlacement().NormalBounds, 1e-6, "captured normal bounds after Esc");

            // F11 twice: the second F11 leaves full screen the same way
            Assert.True(w.HandleKey(Key.F11, ModifierKeys.None));
            AssertRect(huge, w.TargetBounds, 1e-6, "full screen target (second)");
            Assert.True(w.HandleKey(Key.F11, ModifierKeys.None));
            Assert.Equal(RaceControlWindowMode.Normal, w.Mode);
            AssertRect(saved, w.TargetBounds, 1e-6, "target after second F11");
            AssertNeverShown(w, hwnd);
        }
        finally { w.Close(); }
    });
}
