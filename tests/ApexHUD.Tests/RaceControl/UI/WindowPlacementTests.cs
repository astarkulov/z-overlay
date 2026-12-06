using System.Windows;
using ApexHUD.Windows.RaceControl;

namespace ApexHUD.Tests.RaceControl.UI;

/// <summary>
/// T-UI-03 (12 §5, 10 §7.3–7.4, 05 §11.1): placement of the Race Control window as a pure function. Expected rectangles
/// are worked out by hand from the rules (monitor by DeviceName, else primary; clamp to the work area; never off screen)
/// and written as literals. The invariant test checks "never outside the screens" on seeded random inputs.
/// </summary>
public class WindowPlacementTests
{
    // Synthetic layout: primary 1920×1080 with a 40 px taskbar, a 2560×1440 monitor to the right and 200 DIP higher,
    // a 1280×1024 monitor to the left.
    internal static readonly MonitorInfo M1 = new(@"\\.\DISPLAY1", new Rect(0, 0, 1920, 1080), new Rect(0, 0, 1920, 1040), true, 1920, 1080);
    internal static readonly MonitorInfo M2 = new(@"\\.\DISPLAY2", new Rect(1920, -200, 2560, 1440), new Rect(1920, -200, 2560, 1400), false, 2560, 1440);
    internal static readonly MonitorInfo M3 = new(@"\\.\DISPLAY3", new Rect(-1280, 0, 1280, 1024), new Rect(-1280, 0, 1280, 984), false, 1280, 1024);
    internal static readonly IReadOnlyList<MonitorInfo> Three = [M1, M2, M3];

    private static void AssertRect(Rect expected, Rect actual, double tol = 1e-9)
    {
        Assert.Equal(expected.X, actual.X, tol);
        Assert.Equal(expected.Y, actual.Y, tol);
        Assert.Equal(expected.Width, actual.Width, tol);
        Assert.Equal(expected.Height, actual.Height, tol);
    }

    [Fact]
    public void First_start_is_the_primary_monitor_maximized()
    {
        // 04 §10: primary monitor, maximized; normal bounds 1600×900 centred in (0,0,1920,1040) → (160,70)
        var r = WindowPlacement.Resolve(null, Three);
        Assert.Same(M1, r.Monitor);
        Assert.Equal(RaceControlWindowMode.Maximized, r.Mode);
        Assert.True(r.ReturnToMaximized);
        AssertRect(new Rect(160, 70, 1600, 900), r.NormalBounds);
    }

    [Fact]
    public void Saved_placement_comes_back_on_the_same_monitor_unchanged()
    {
        // UX-14: same monitor ± 1 DIP; inside the work area nothing moves
        var saved = new SavedWindowPlacement(@"\\.\DISPLAY2", new Rect(2100, 0, 1600, 900), Maximized: false, Fullscreen: false);
        var r = WindowPlacement.Resolve(saved, Three);
        Assert.Same(M2, r.Monitor);
        Assert.Equal(RaceControlWindowMode.Normal, r.Mode);
        AssertRect(new Rect(2100, 0, 1600, 900), r.NormalBounds, 1.0);
        AssertRect(new Rect(2100, 0, 1600, 900), r.NormalBounds);
    }

    [Fact]
    public void Device_name_matches_case_insensitively()
    {
        var saved = new SavedWindowPlacement(@"\\.\display3", new Rect(-1200, 40, 1000, 700), false, false);
        var r = WindowPlacement.Resolve(saved, Three);
        Assert.Same(M3, r.Monitor);
        AssertRect(new Rect(-1200, 40, 1000, 700), r.NormalBounds);
    }

    [Fact]
    public void Disconnected_monitor_falls_back_to_primary_and_is_clamped_on_screen()
    {
        // DISPLAY9 is gone → primary; x = clamp(2100, 0, 1920−1600 = 320) = 320, y = clamp(0, 0, 1040−900 = 140) = 0
        var saved = new SavedWindowPlacement(@"\\.\DISPLAY9", new Rect(2100, 0, 1600, 900), Maximized: true, Fullscreen: false);
        var r = WindowPlacement.Resolve(saved, Three);
        Assert.Same(M1, r.Monitor);
        Assert.Equal(RaceControlWindowMode.Maximized, r.Mode);
        AssertRect(new Rect(320, 0, 1600, 900), r.NormalBounds);
    }

    [Fact]
    public void Missing_device_name_falls_back_to_primary()
    {
        var saved = new SavedWindowPlacement(null, new Rect(100, 100, 1200, 800), false, false);
        Assert.Same(M1, WindowPlacement.Resolve(saved, Three).Monitor);
        var empty = new SavedWindowPlacement("", new Rect(100, 100, 1200, 800), false, false);
        Assert.Same(M1, WindowPlacement.Resolve(empty, Three).Monitor);
    }

    [Fact]
    public void Too_large_bounds_shrink_to_the_work_area()
    {
        // w = min(3000, 1920) = 1920, h = min(2000, 1040) = 1040, then moved to (0, 0)
        var saved = new SavedWindowPlacement(@"\\.\DISPLAY1", new Rect(-500, -300, 3000, 2000), false, false);
        AssertRect(new Rect(0, 0, 1920, 1040), WindowPlacement.Resolve(saved, Three).NormalBounds);
    }

    [Fact]
    public void Too_small_bounds_grow_to_the_minimum()
    {
        // minimum 960 × 600 (WindowPlacement.MinWidth/MinHeight); position kept
        var saved = new SavedWindowPlacement(@"\\.\DISPLAY1", new Rect(10, 10, 100, 50), false, false);
        AssertRect(new Rect(10, 10, 960, 600), WindowPlacement.Resolve(saved, Three).NormalBounds);
    }

    [Fact]
    public void Minimum_never_exceeds_a_small_work_area()
    {
        var small = new MonitorInfo("S", new Rect(0, 0, 800, 600), new Rect(0, 0, 800, 560), true, 800, 600);
        AssertRect(new Rect(0, 0, 800, 560), WindowPlacement.ClampToWorkArea(new Rect(0, 0, 1600, 900), small.WorkArea));
        AssertRect(new Rect(0, 0, 800, 560), WindowPlacement.ClampToWorkArea(new Rect(-50, 300, 100, 100), small.WorkArea));
    }

    [Fact]
    public void Unusable_saved_bounds_use_the_default_on_that_monitor()
    {
        // DISPLAY3 work area (−1280, 0, 1280, 984): w = min(1600, 1280) = 1280, h = 900, x = −1280, y = (984 − 900)/2 = 42
        foreach (var bad in new[] { Rect.Empty, new Rect(double.NaN, 0, 100, 100), new Rect(0, 0, 0, 0) })
        {
            var saved = new SavedWindowPlacement(@"\\.\DISPLAY3", bad, false, false);
            var r = WindowPlacement.Resolve(saved, Three);
            Assert.Same(M3, r.Monitor);
            AssertRect(new Rect(-1280, 42, 1280, 900), r.NormalBounds);
        }
        var inf = new SavedWindowPlacement(@"\\.\DISPLAY3", new Rect(0, 0, double.PositiveInfinity, 100), false, false);
        AssertRect(new Rect(-1280, 42, 1280, 900), WindowPlacement.Resolve(inf, Three).NormalBounds);
    }

    [Fact]
    public void Fullscreen_is_restored_with_the_state_to_return_to()
    {
        var saved = new SavedWindowPlacement(@"\\.\DISPLAY2", new Rect(2000, 0, 1600, 900), Maximized: true, Fullscreen: true);
        var r = WindowPlacement.Resolve(saved, Three);
        Assert.Equal(RaceControlWindowMode.Fullscreen, r.Mode);
        Assert.True(r.ReturnToMaximized);
        // 10 §7.2: full screen = monitor Bounds (taskbar included), not the work area
        AssertRect(new Rect(1920, -200, 2560, 1440), WindowPlacement.FullscreenBounds(r.Monitor));
        AssertRect(new Rect(0, 0, 1920, 1080), WindowPlacement.FullscreenBounds(M1));
    }

    [Fact]
    public void Move_to_monitor_keeps_the_offset_and_clamps()
    {
        // (160,70) from M1's work-area corner → (1920+160, −200+70) on M2
        AssertRect(new Rect(2080, -130, 1600, 900), WindowPlacement.MoveToMonitor(new Rect(160, 70, 1600, 900), M1, M2));
        // From M2 offset (180, 200) → (180, 200) on M1, y clamped to 1040 − 900 = 140
        AssertRect(new Rect(180, 140, 1600, 900), WindowPlacement.MoveToMonitor(new Rect(2100, 0, 1600, 900), M2, M1));
        // To the smaller M3: w = 1280, x = −1280; offset y 70 fits (984 − 900 = 84)
        AssertRect(new Rect(-1280, 70, 1280, 900), WindowPlacement.MoveToMonitor(new Rect(160, 70, 1600, 900), M1, M3));
    }

    [Fact]
    public void Full_screen_and_move_chain_of_the_window_menu()
    {
        // The geometry the window applies in WindowStyleTests' menu test, as pure functions (DL-024 layer 1):
        // full screen is the Bounds of each monitor, never its work area
        AssertRect(new Rect(1920, -200, 2560, 1440), WindowPlacement.FullscreenBounds(M2));
        AssertRect(new Rect(-1280, 0, 1280, 1024), WindowPlacement.FullscreenBounds(M3));
        // M2 → M3: offset from M2's work-area corner (2080 − 1920, −130 + 200) = (160, 70) → (−1120, 70) on M3;
        // w = min(1600, 1280) = 1280, x = clamp(−1120, −1280, 0 − 1280) = −1280, y = clamp(70, 0, 984 − 900 = 84) = 70
        AssertRect(new Rect(-1280, 70, 1280, 900), WindowPlacement.MoveToMonitor(new Rect(2080, -130, 1600, 900), M2, M3));
    }

    [Fact]
    public void Monitor_of_bounds_is_the_largest_overlap_or_the_nearest()
    {
        // Overlap with M1: 120×300 = 36 000; with M2: 280×300 = 84 000 → M2
        Assert.Same(M2, WindowPlacement.MonitorOf(new Rect(1800, 100, 400, 300), Three));
        Assert.Same(M3, WindowPlacement.MonitorOf(new Rect(-900, 100, 400, 300), Three));
        // No overlap: centre (10 050, 10 050); distance to M2 (dx 5570, dy 8810) is the smallest
        Assert.Same(M2, WindowPlacement.MonitorOf(new Rect(10000, 10000, 100, 100), Three));
        Assert.Same(M1, WindowPlacement.MonitorOf(Rect.Empty, Three));
    }

    [Fact]
    public void Primary_is_the_marked_one_or_the_first()
    {
        Assert.Same(M1, WindowPlacement.Primary([M2, M3, M1]));
        var a = M2 with { IsPrimary = false };
        var b = M3 with { IsPrimary = false };
        Assert.Same(a, WindowPlacement.Primary([a, b]));
        Assert.Throws<ArgumentException>(() => WindowPlacement.Primary([]));
    }

    [Fact]
    public void Monitor_menu_labels()
    {
        // 10 §7.3 without the per-monitor scale (needs DPI-01)
        Assert.Equal("Монитор 1 · 1920 × 1080 · основной", WindowPlacement.MonitorLabel(1, M1));
        Assert.Equal("Монитор 2 · 2560 × 1440", WindowPlacement.MonitorLabel(2, M2));
    }

    // ---------------- Show plan: never take focus (10 §7.1) ----------------

    [Fact]
    public void Activating_open_shows_normal_bounds_then_maximizes()
    {
        var plan = WindowPlacement.PlanShow(WindowPlacement.Resolve(null, Three), activate: true);
        Assert.True(plan.ShowActivated);
        Assert.True(plan.MaximizeAfterShow);
        Assert.False(plan.MaximizeOnFirstActivation);
        Assert.False(plan.FullscreenAfterShow);
        AssertRect(new Rect(160, 70, 1600, 900), plan.BoundsBeforeShow);
    }

    [Fact]
    public void Non_activating_open_never_maximizes_before_the_user_activates()
    {
        // A maximized show activates in Windows: show over the work area instead, maximize on first activation
        var plan = WindowPlacement.PlanShow(WindowPlacement.Resolve(null, Three), activate: false);
        Assert.False(plan.ShowActivated);
        Assert.False(plan.MaximizeAfterShow);
        Assert.True(plan.MaximizeOnFirstActivation);
        AssertRect(new Rect(0, 0, 1920, 1040), plan.BoundsBeforeShow);
    }

    [Fact]
    public void Non_activating_open_of_normal_and_fullscreen_states()
    {
        var normal = WindowPlacement.Resolve(new SavedWindowPlacement(@"\\.\DISPLAY2", new Rect(2100, 0, 1600, 900), false, false), Three);
        var p1 = WindowPlacement.PlanShow(normal, activate: false);
        Assert.False(p1.ShowActivated);
        Assert.False(p1.MaximizeAfterShow || p1.MaximizeOnFirstActivation || p1.FullscreenAfterShow);
        AssertRect(new Rect(2100, 0, 1600, 900), p1.BoundsBeforeShow);

        var full = WindowPlacement.Resolve(new SavedWindowPlacement(@"\\.\DISPLAY2", new Rect(2100, 0, 1600, 900), false, true), Three);
        var p2 = WindowPlacement.PlanShow(full, activate: false);
        Assert.False(p2.ShowActivated);
        Assert.True(p2.FullscreenAfterShow);
        Assert.False(p2.MaximizeAfterShow);
    }

    // ---------------- Invariant: never outside the screens ----------------

    [Fact]
    public void Restored_window_is_always_inside_the_work_area_of_a_present_monitor()
    {
        var rng = new Random(20261206);
        string[] names = [@"\\.\DISPLAY1", @"\\.\DISPLAY2", @"\\.\DISPLAY3", @"\\.\DISPLAY7", "", null!];
        IReadOnlyList<MonitorInfo>[] layouts = [Three, [M1], [M2 with { IsPrimary = true }], [M3, M2]];
        for (int i = 0; i < 5000; i++)
        {
            var monitors = layouts[rng.Next(layouts.Length)];
            var bounds = new Rect(rng.Next(-8000, 8000), rng.Next(-8000, 8000), rng.Next(1, 6000), rng.Next(1, 4000));
            var saved = new SavedWindowPlacement(names[rng.Next(names.Length)], bounds, rng.Next(2) == 0, rng.Next(4) == 0);
            var r = WindowPlacement.Resolve(saved, monitors);

            Assert.Contains(r.Monitor, monitors);
            var wa = r.Monitor.WorkArea;
            var nb = r.NormalBounds;
            Assert.True(nb.Left >= wa.Left - 1e-9 && nb.Top >= wa.Top - 1e-9 && nb.Right <= wa.Right + 1e-9 && nb.Bottom <= wa.Bottom + 1e-9,
                $"case {i}: {nb} outside {wa}");
            Assert.True(nb.Width > 0 && nb.Height > 0);

            // A present monitor is kept
            var named = monitors.FirstOrDefault(m => string.Equals(m.DeviceName, saved.DeviceName, StringComparison.OrdinalIgnoreCase));
            if (named != null && !string.IsNullOrEmpty(saved.DeviceName)) Assert.Same(named, r.Monitor);

            // Restoring the restored placement changes nothing (idempotent)
            var again = WindowPlacement.Resolve(saved with { NormalBounds = nb, DeviceName = r.Monitor.DeviceName }, monitors);
            AssertRect(nb, again.NormalBounds);
        }
    }
}
