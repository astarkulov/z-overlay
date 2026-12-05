using System.IO;
using System.Runtime.ExceptionServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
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

namespace ApexHUD.Tests.RaceControl.UI;

/// <summary>Runs WPF code on a fresh STA thread with its own dispatcher (as the other WPF tests do).</summary>
internal static class Sta
{
    public static void Run(Action action)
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
}

/// <summary>
/// T-UI-01 and T-UI-02 (window part) — 10 §7, 05 §11.1, 02 §7.1 C-06, AC-M-12, AC-M-13. The window is never shown:
/// it is created on an STA thread, its HWND is made with <c>WindowInteropHelper.EnsureHandle</c> (no Show), styles are
/// read back from the HWND, then the window is closed. Each test also checks that the HWND stayed invisible.
/// Expected bounds are the literal monitor rectangles of <see cref="WindowPlacementTests"/>.
/// </summary>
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

    private static void AssertBounds(Rect expected, Window w)
    {
        Assert.Equal(expected.X, w.Left, 6);
        Assert.Equal(expected.Y, w.Top, 6);
        Assert.Equal(expected.Width, w.Width, 6);
        Assert.Equal(expected.Height, w.Height, 6);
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
            var nb = new Rect(w.Left, w.Top, w.Width, w.Height);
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
}
