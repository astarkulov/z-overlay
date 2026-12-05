using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace ApexHUD.Core.Native;

internal static class Win32
{
    public const int GWL_EXSTYLE = -20;

    public const int WS_EX_TRANSPARENT = 0x00000020;
    public const int WS_EX_TOOLWINDOW = 0x00000080;
    public const int WS_EX_LAYERED = 0x00080000;
    public const int WS_EX_NOACTIVATE = 0x08000000;

    public const uint SWP_NOSIZE = 0x0001;
    public const uint SWP_NOMOVE = 0x0002;
    public const uint SWP_NOACTIVATE = 0x0010;
    public const uint SWP_FRAMECHANGED = 0x0020;

    public static readonly IntPtr HWND_TOPMOST = new(-1);

    public const int WM_HOTKEY = 0x0312;
    public const uint MOD_ALT = 0x0001;
    public const uint MOD_CONTROL = 0x0002;
    public const uint MOD_SHIFT = 0x0004;
    public const uint MOD_NOREPEAT = 0x4000;


    private const uint GW_HWNDNEXT = 2;
    private const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;

    [DllImport("user32.dll", SetLastError = true)]
    public static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool SetWindowPos(
        IntPtr hWnd,
        IntPtr hWndInsertAfter,
        int x,
        int y,
        int cx,
        int cy,
        uint uFlags);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [StructLayout(LayoutKind.Sequential)]
    public struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;

        public int Width => Right - Left;
        public int Height => Bottom - Top;
    }

    [DllImport("user32.dll")]
    public static extern bool GetCursorPos(out POINT lpPoint);

    public delegate void WinEventDelegate(IntPtr hWinEventHook, uint eventType, IntPtr hwnd, int idObject, int idChild,
        uint idEventThread, uint dwmsEventTime);

    [DllImport("user32.dll")]
    public static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr hmodWinEventProc,
        WinEventDelegate lpfnWinEventProc, uint idProcess, uint idThread, uint dwFlags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool UnhookWinEvent(IntPtr hWinEventHook);

    [DllImport("user32.dll")]
    public static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    public static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    public static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out RECT pvAttribute, int cbAttribute);

    private static IntPtr _cachedFgHwnd;
    private static bool _cachedFgIsIRacing;
    private static bool _cachedFgIsSelf;
    private static bool _cachedFgIsDesktop;

    private static IntPtr _cachedIRacingHwnd;
    private static long _lastIRacingScanTick;

    /// <summary>
    /// Returns whether iRacing is currently visible and uncovered on its monitor (even if the user
    /// clicks Discord, Chrome, or the desktop on a secondary monitor!), plus whether the foreground
    /// window belongs to ApexHUD itself.
    /// </summary>
    public static (bool IsIRacingVisible, bool IsSelf) GetForegroundAppState()
    {
        IntPtr fg = GetForegroundWindow();
        bool fgValid = fg != IntPtr.Zero && !IsIconic(fg);

        bool fgIsIRacing = false;
        bool fgIsSelf = false;
        bool fgIsDesktop = false;

        if (fgValid)
        {
            if (fg == _cachedFgHwnd)
            {
                fgIsIRacing = _cachedFgIsIRacing;
                fgIsSelf = _cachedFgIsSelf;
                fgIsDesktop = _cachedFgIsDesktop;
            }
            else
            {
                _cachedFgHwnd = fg;
                _cachedFgIsIRacing = false;
                _cachedFgIsSelf = false;
                _cachedFgIsDesktop = false;

                GetWindowThreadProcessId(fg, out uint pid);
                if (pid == (uint)Environment.ProcessId)
                {
                    _cachedFgIsSelf = true;
                }
                else if (pid != 0)
                {
                    if (IsIRacingProcess(pid))
                    {
                        _cachedFgIsIRacing = true;
                        _cachedIRacingHwnd = fg;
                    }
                    else
                    {
                        _cachedFgIsDesktop = IsDesktopShellWindow(fg);
                    }
                }

                fgIsIRacing = _cachedFgIsIRacing;
                fgIsSelf = _cachedFgIsSelf;
                fgIsDesktop = _cachedFgIsDesktop;
            }
        }

        // Case 1: iRacing itself is the active foreground window
        if (fgIsIRacing)
            return (true, false);

        // Case 2: Check if iRacing is still running, visible, and NOT minimized on its monitor
        IntPtr irHwnd = ResolveIRacingWindow();
        if (irHwnd == IntPtr.Zero || !IsWindowVisible(irHwnd) || IsIconic(irHwnd))
            return (false, fgIsSelf);

        // If nothing is foreground (or foreground window is minimized), iRacing is still visible
        if (!fgValid)
            return (true, fgIsSelf);

        // Case 3: User clicked the Windows Desktop (Progman / WorkerW) on another monitor.
        // Keep visible unless Win+D raised the desktop ABOVE iRacing in Z-order!
        if (fgIsDesktop)
        {
            bool desktopCoversIRacing = IsWindowAbove(fg, irHwnd);
            return (!desktopCoversIRacing, fgIsSelf);
        }

        // Case 4: User clicked another app (Discord, browser, OBS, secondary taskbar, etc.).
        // Compare visible window rectangles: if the active window does NOT overlap iRacing's monitor/area,
        // iRacing is completely uncovered on its monitor -> KEEP overlays visible!
        if (TryGetVisibleRect(irHwnd, out RECT irRect) && TryGetVisibleRect(fg, out RECT fgRect))
        {
            // Deflate foreground rect slightly so invisible resize borders on a maximized secondary-monitor
            // window don't bleed by a few pixels onto the iRacing monitor.
            int padX = Math.Min(14, Math.Max(0, fgRect.Width / 4));
            int padY = Math.Min(14, Math.Max(0, fgRect.Height / 4));
            int fgL = fgRect.Left + padX;
            int fgR = fgRect.Right - padX;
            int fgT = fgRect.Top + padY;
            int fgB = fgRect.Bottom - padY;

            int overlapW = Math.Min(fgR, irRect.Right) - Math.Max(fgL, irRect.Left);
            int overlapH = Math.Min(fgB, irRect.Bottom) - Math.Max(fgT, irRect.Top);

            if (overlapW <= 0 || overlapH <= 0)
            {
                // Foreground window is on another monitor -> iRacing stays completely visible!
                return (true, fgIsSelf);
            }
        }

        // Foreground window overlaps iRacing on the same monitor (user Alt+Tabbed over iRacing)
        return (false, fgIsSelf);
    }

    /// <summary>True when the foreground window belongs to iRacing (the process check is cached per window).</summary>
    public static bool IsIRacingForeground()
    {
        GetForegroundAppState(); // refreshes the cache for the current foreground window
        IntPtr fg = GetForegroundWindow();
        return fg != IntPtr.Zero && fg == _cachedFgHwnd && _cachedFgIsIRacing;
    }

    private static IntPtr ResolveIRacingWindow()
    {
        if (_cachedIRacingHwnd != IntPtr.Zero && IsWindow(_cachedIRacingHwnd))
        {
            GetWindowThreadProcessId(_cachedIRacingHwnd, out uint cachedPid);
            if (cachedPid != 0)
                return _cachedIRacingHwnd;
        }

        _cachedIRacingHwnd = IntPtr.Zero;

        long now = Environment.TickCount64;
        if (now - _lastIRacingScanTick < 1000)
            return IntPtr.Zero;
        _lastIRacingScanTick = now;

        try
        {
            foreach (var proc in Process.GetProcesses())
            {
                try
                {
                    if (proc.ProcessName.StartsWith("iRacingSim", StringComparison.OrdinalIgnoreCase))
                    {
                        IntPtr mainHwnd = proc.MainWindowHandle;
                        if (mainHwnd != IntPtr.Zero
                            && IsWindow(mainHwnd)
                            && IsWindowVisible(mainHwnd)
                            && TryGetVisibleRect(mainHwnd, out RECT r)
                            && r.Width >= 320 && r.Height >= 240)
                        {
                            _cachedIRacingHwnd = mainHwnd;
                            return mainHwnd;
                        }
                    }
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
                {
                    // exited while being looked at, or not ours to inspect: not iRacing's window
                }
                finally
                {
                    proc.Dispose();
                }
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            // Rate-limited: the scan runs at most once a second while iRacing is not found
            ApexHUD.Core.Diagnostics.Log.Warn("Visibility", "Process scan for the iRacing window failed: " + ex.Message);
        }

        return IntPtr.Zero;
    }

    private static bool IsIRacingProcess(uint pid)
    {
        try
        {
            using var proc = Process.GetProcessById((int)pid);
            return proc.ProcessName.StartsWith("iRacingSim", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false; // the process has exited, or its name cannot be read: not iRacing as far as we can tell
        }
    }

    private static bool IsDesktopShellWindow(IntPtr hwnd)
    {
        var sb = new StringBuilder(64);
        int len = GetClassName(hwnd, sb, sb.Capacity);
        if (len <= 0) return false;
        string cls = sb.ToString();
        return string.Equals(cls, "Progman", StringComparison.Ordinal)
            || string.Equals(cls, "WorkerW", StringComparison.Ordinal);
    }

    /// <summary>
    /// Returns true if <paramref name="upper"/> is above <paramref name="lower"/> in Z-order.
    /// </summary>
    private static bool IsWindowAbove(IntPtr upper, IntPtr lower)
    {
        IntPtr cur = GetWindow(upper, GW_HWNDNEXT);
        int guard = 0;
        while (cur != IntPtr.Zero && guard++ < 512)
        {
            if (cur == lower) return true;
            cur = GetWindow(cur, GW_HWNDNEXT);
        }
        return false;
    }

    private static bool TryGetVisibleRect(IntPtr hwnd, out RECT rect)
    {
        if (DwmGetWindowAttribute(hwnd, DWMWA_EXTENDED_FRAME_BOUNDS, out rect, Marshal.SizeOf<RECT>()) == 0
            && rect.Width > 0 && rect.Height > 0)
        {
            return true;
        }
        return GetWindowRect(hwnd, out rect) && rect.Width > 0 && rect.Height > 0;
    }

    public static void SetOverlayWindowStyle(IntPtr hwnd, bool clickThrough)
    {
        if (hwnd == IntPtr.Zero) return;
        int exStyle = GetWindowLong(hwnd, GWL_EXSTYLE);
        exStyle |= WS_EX_TOOLWINDOW | WS_EX_LAYERED;

        if (clickThrough)
        {
            exStyle |= WS_EX_TRANSPARENT | WS_EX_NOACTIVATE;
        }
        else
        {
            exStyle &= ~WS_EX_TRANSPARENT;
            exStyle &= ~WS_EX_NOACTIVATE;
        }

        SetWindowLong(hwnd, GWL_EXSTYLE, exStyle);
        SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0,
            SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_FRAMECHANGED);
    }
}
