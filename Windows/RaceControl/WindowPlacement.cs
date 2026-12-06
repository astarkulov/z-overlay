using System.Globalization;
using System.Windows;
using System.Windows.Media;
using Forms = System.Windows.Forms;

namespace ApexHUD.Windows.RaceControl;

/// <summary>
/// A monitor in DIP of the process (system-aware in the MVP, 10 §7.5): <see cref="Bounds"/> is the whole screen
/// (full screen covers the taskbar of this monitor), <see cref="WorkArea"/> excludes the taskbar.
/// <see cref="PixelWidth"/> × <see cref="PixelHeight"/> are the sizes Windows reports to the process, for the menu label.
/// </summary>
public sealed record MonitorInfo(string DeviceName, Rect Bounds, Rect WorkArea, bool IsPrimary, int PixelWidth, int PixelHeight);

/// <summary>Window mode of the Race Control window (10 §7.2).</summary>
public enum RaceControlWindowMode : byte
{
    Normal = 0,
    Maximized = 1,
    /// <summary>Borderless on the monitor bounds (F11); left with F11 or Esc.</summary>
    Fullscreen = 2,
}

/// <summary>
/// What is saved for the window (10 §7.4, <c>RaceControlSettings.Window</c>; persistence is INT-01): monitor
/// <see cref="DeviceName"/>, the normal-state bounds in DIP, maximized or not, full screen or not.
/// <see cref="Maximized"/> is the state to return to when full screen ends.
/// </summary>
public sealed record SavedWindowPlacement(string? DeviceName, Rect NormalBounds, bool Maximized, bool Fullscreen);

/// <summary>Where and how to show the window: the monitor found, the clamped normal bounds and the mode.</summary>
public sealed record PlacementResult(MonitorInfo Monitor, Rect NormalBounds, RaceControlWindowMode Mode, bool ReturnToMaximized);

/// <summary>
/// How to show the window (10 §7.1, §7.4): bounds and state before <c>Show</c>, and what to apply after it.
/// <see cref="ShowActivated"/> false never takes focus from iRacing. A maximized show always activates the window in
/// Windows, so without activation the window is shown normal over the work area and maximized on its first activation
/// by the user (<see cref="MaximizeOnFirstActivation"/>).
/// </summary>
public sealed record ShowPlan(
    Rect BoundsBeforeShow,
    bool ShowActivated,
    bool MaximizeAfterShow,
    bool MaximizeOnFirstActivation,
    bool FullscreenAfterShow);

/// <summary>
/// Pure placement rules of the Race Control window (05 §11.1, 10 §7.3–7.4). No WPF window, no Win32: inputs are the
/// saved placement and the monitor list, so every rule is a unit test (T-UI-03).
/// </summary>
public static class WindowPlacement
{
    /// <summary>Smallest normal-state size in DIP; never larger than the work area of the monitor.</summary>
    public const double MinWidth = 960, MinHeight = 600;

    /// <summary>Normal-state size of the first start, centred in the work area (the window opens maximized, 04 §10).</summary>
    public const double DefaultWidth = 1600, DefaultHeight = 900;

    /// <summary>The primary monitor, or the first one when none is marked primary.</summary>
    public static MonitorInfo Primary(IReadOnlyList<MonitorInfo> monitors)
    {
        if (monitors.Count == 0) throw new ArgumentException("at least one monitor", nameof(monitors));
        foreach (var m in monitors)
            if (m.IsPrimary) return m;
        return monitors[0];
    }

    /// <summary>The monitor by <c>DeviceName</c> (case-insensitive, as Windows names it), otherwise the primary one.</summary>
    public static MonitorInfo FindMonitor(string? deviceName, IReadOnlyList<MonitorInfo> monitors)
    {
        if (!string.IsNullOrEmpty(deviceName))
            foreach (var m in monitors)
                if (string.Equals(m.DeviceName, deviceName, StringComparison.OrdinalIgnoreCase))
                    return m;
        return Primary(monitors);
    }

    /// <summary>
    /// Restore (10 §7.4): monitor by DeviceName, else primary; bounds clamped to its work area, so the window cannot be
    /// outside the screens; nothing saved (first start) → primary monitor, maximized.
    /// </summary>
    public static PlacementResult Resolve(SavedWindowPlacement? saved, IReadOnlyList<MonitorInfo> monitors)
    {
        if (saved is null)
        {
            var primary = Primary(monitors);
            return new PlacementResult(primary, DefaultBounds(primary.WorkArea), RaceControlWindowMode.Maximized, ReturnToMaximized: true);
        }

        var monitor = FindMonitor(saved.DeviceName, monitors);
        var bounds = IsUsable(saved.NormalBounds) ? ClampToWorkArea(saved.NormalBounds, monitor.WorkArea) : DefaultBounds(monitor.WorkArea);
        var mode = saved.Fullscreen ? RaceControlWindowMode.Fullscreen
            : saved.Maximized ? RaceControlWindowMode.Maximized
            : RaceControlWindowMode.Normal;
        return new PlacementResult(monitor, bounds, mode, saved.Maximized);
    }

    /// <summary>
    /// Normal-state bounds inside a work area: size reduced to fit (never below the minimum unless the area is smaller),
    /// then moved by the least amount so the whole window is inside.
    /// </summary>
    public static Rect ClampToWorkArea(Rect bounds, Rect workArea)
    {
        double w = Math.Min(Math.Max(bounds.Width, Math.Min(MinWidth, workArea.Width)), workArea.Width);
        double h = Math.Min(Math.Max(bounds.Height, Math.Min(MinHeight, workArea.Height)), workArea.Height);
        double x = Math.Clamp(bounds.X, workArea.Left, workArea.Right - w);
        double y = Math.Clamp(bounds.Y, workArea.Top, workArea.Bottom - h);
        return new Rect(x, y, w, h);
    }

    /// <summary>Default normal bounds: 1600 × 900 (or the work area if smaller), centred.</summary>
    public static Rect DefaultBounds(Rect workArea)
    {
        double w = Math.Min(DefaultWidth, workArea.Width);
        double h = Math.Min(DefaultHeight, workArea.Height);
        return new Rect(workArea.Left + (workArea.Width - w) / 2, workArea.Top + (workArea.Height - h) / 2, w, h);
    }

    /// <summary>Full screen without a frame covers the monitor bounds, taskbar included (10 §7.2).</summary>
    public static Rect FullscreenBounds(MonitorInfo monitor) => monitor.Bounds;

    /// <summary>
    /// "Переместить на монитор…" (10 §7.3): the same offset from the work-area corner on the new monitor, then clamped
    /// to its work area. The mode is kept by the window; full screen re-stretches to the new bounds.
    /// </summary>
    public static Rect MoveToMonitor(Rect normalBounds, MonitorInfo from, MonitorInfo to)
    {
        var moved = new Rect(
            to.WorkArea.Left + (normalBounds.X - from.WorkArea.Left),
            to.WorkArea.Top + (normalBounds.Y - from.WorkArea.Top),
            normalBounds.Width,
            normalBounds.Height);
        return ClampToWorkArea(moved, to.WorkArea);
    }

    /// <summary>The monitor with the largest overlap with the bounds; nearest centre if none overlaps; primary for empty bounds.</summary>
    public static MonitorInfo MonitorOf(Rect bounds, IReadOnlyList<MonitorInfo> monitors)
    {
        if (!IsUsable(bounds)) return Primary(monitors);
        MonitorInfo? best = null;
        double bestArea = 0;
        foreach (var m in monitors)
        {
            var i = Rect.Intersect(bounds, m.Bounds);
            double area = i.IsEmpty ? 0 : i.Width * i.Height;
            if (area > bestArea)
            {
                bestArea = area;
                best = m;
            }
        }
        if (best != null) return best;

        var c = new Point(bounds.X + bounds.Width / 2, bounds.Y + bounds.Height / 2);
        double bestDist = double.MaxValue;
        foreach (var m in monitors)
        {
            double dx = c.X - Math.Clamp(c.X, m.Bounds.Left, m.Bounds.Right);
            double dy = c.Y - Math.Clamp(c.Y, m.Bounds.Top, m.Bounds.Bottom);
            double d = dx * dx + dy * dy;
            if (d < bestDist)
            {
                bestDist = d;
                best = m;
            }
        }
        return best ?? Primary(monitors);
    }

    /// <summary>
    /// The show sequence (10 §7.4: normal bounds → show → maximize or full screen) for an activating or a
    /// non-activating open (10 §7.1). Full screen is a normal-state window, so it never needs activation.
    /// </summary>
    public static ShowPlan PlanShow(PlacementResult placement, bool activate)
    {
        return placement.Mode switch
        {
            RaceControlWindowMode.Maximized when activate =>
                new ShowPlan(placement.NormalBounds, true, MaximizeAfterShow: true, MaximizeOnFirstActivation: false, FullscreenAfterShow: false),
            RaceControlWindowMode.Maximized =>
                new ShowPlan(placement.Monitor.WorkArea, false, MaximizeAfterShow: false, MaximizeOnFirstActivation: true, FullscreenAfterShow: false),
            RaceControlWindowMode.Fullscreen =>
                new ShowPlan(placement.NormalBounds, activate, MaximizeAfterShow: false, MaximizeOnFirstActivation: false, FullscreenAfterShow: true),
            _ => new ShowPlan(placement.NormalBounds, activate, MaximizeAfterShow: false, MaximizeOnFirstActivation: false, FullscreenAfterShow: false),
        };
    }

    /// <summary>Menu label (10 §7.3): "Монитор 2 · 2560 × 1440 · основной". Index is 1-based.</summary>
    /// <remarks>
    /// 10 §7.3 also shows the monitor scale ("125 %"). Per-monitor scale needs a new Win32 call (GetDpiForMonitor),
    /// which is DPI-01 of the Hardening stage (05 §11.3) and needs the user's consent (02 §7.2); the MVP label omits it.
    /// </remarks>
    public static string MonitorLabel(int index, MonitorInfo monitor) =>
        string.Create(CultureInfo.InvariantCulture,
            $"Монитор {index} · {monitor.PixelWidth} × {monitor.PixelHeight}{(monitor.IsPrimary ? " · основной" : "")}");

    private static bool IsUsable(Rect r) =>
        !r.IsEmpty && double.IsFinite(r.X) && double.IsFinite(r.Y) && double.IsFinite(r.Width) && double.IsFinite(r.Height)
        && r.Width > 0 && r.Height > 0;
}

/// <summary>
/// The only impure part of placement: the monitor list from Windows (<c>Forms.Screen</c>, already used by the Hub and
/// overlays), converted to DIP with the window's device transform. No new Win32 call (02 §7.2).
/// </summary>
public static class MonitorEnumerator
{
    /// <summary>Monitors in DIP; <paramref name="fromDevice"/> is <c>CompositionTarget.TransformFromDevice</c> of the window.</summary>
    public static IReadOnlyList<MonitorInfo> FromSystem(Matrix fromDevice)
    {
        var screens = Forms.Screen.AllScreens;
        var list = new List<MonitorInfo>(screens.Length);
        foreach (var s in screens)
            list.Add(new MonitorInfo(s.DeviceName, ToDip(s.Bounds, fromDevice), ToDip(s.WorkingArea, fromDevice), s.Primary, s.Bounds.Width, s.Bounds.Height));
        if (list.Count == 0)
        {
            // No monitor reported (session without a display): the primary work area WPF knows, so placement still works
            var wa = SystemParameters.WorkArea;
            var full = new Rect(0, 0, SystemParameters.PrimaryScreenWidth, SystemParameters.PrimaryScreenHeight);
            list.Add(new MonitorInfo("", full, wa, true, (int)full.Width, (int)full.Height));
        }
        return list;
    }

    private static Rect ToDip(System.Drawing.Rectangle r, Matrix m)
    {
        var tl = m.Transform(new Point(r.Left, r.Top));
        var br = m.Transform(new Point(r.Right, r.Bottom));
        return new Rect(tl, br);
    }
}
