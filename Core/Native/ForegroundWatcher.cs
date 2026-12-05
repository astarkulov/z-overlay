using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows.Threading;

namespace ApexHUD.Core.Native;

/// <summary>
/// Calls back on the UI thread when the foreground window changes, a window finishes moving or resizing, or a window
/// is minimized or restored — the moments when "show only while iRacing is in front" can change, or when another
/// always-on-top window may have been put above the overlays. Out-of-context WinEvent hooks: nothing is loaded into
/// any other process; Windows posts the events to the installing thread's message loop. A burst (Alt+Tab produces
/// several events) becomes one callback. Replaces polling the foreground window every 150 ms and re-asserting
/// "topmost" every 2 s.
/// </summary>
internal sealed class ForegroundWatcher : IDisposable
{
    internal const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
    internal const uint EVENT_SYSTEM_MOVESIZEEND = 0x000B;
    internal const uint EVENT_SYSTEM_MINIMIZESTART = 0x0016;
    internal const uint EVENT_SYSTEM_MINIMIZEEND = 0x0017;
    private const uint WINEVENT_OUTOFCONTEXT = 0x0000;
    private const int OBJID_WINDOW = 0;

    private readonly Action _onChange;
    private readonly Dispatcher _dispatcher;
    private readonly Win32.WinEventDelegate _callback; // must stay referenced while the hooks exist
    private readonly List<IntPtr> _hooks = new();
    private bool _pending;
    private bool _disposed;

    /// <summary>Window events received, and callbacks made after folding bursts (diagnostics, tests).</summary>
    public long Events { get; private set; }
    public long Callbacks { get; private set; }
    public int HookCount => _hooks.Count;

    /// <summary><paramref name="install"/> = false only in tests, which feed <see cref="OnWinEvent"/> directly.</summary>
    internal ForegroundWatcher(Action onChange, bool install)
    {
        _onChange = onChange;
        _dispatcher = Dispatcher.CurrentDispatcher;
        _callback = OnWinEvent;
        if (!install) return;
        Hook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND);
        Hook(EVENT_SYSTEM_MOVESIZEEND, EVENT_SYSTEM_MOVESIZEEND);
        Hook(EVENT_SYSTEM_MINIMIZESTART, EVENT_SYSTEM_MINIMIZEEND);
    }

    /// <summary>Installs the hooks on the calling thread (which must run a message loop: the UI thread). Null when
    /// Windows refused the foreground hook — the caller then has to poll.</summary>
    public static ForegroundWatcher? TryStart(Action onChange)
    {
        var w = new ForegroundWatcher(onChange, install: true);
        if (w._hooks.Count == 3) return w;
        if (w._hooks.Count > 0 && w._foregroundHooked) return w; // minimize / move events missing: still event-driven for focus
        w.Dispose();
        return null;
    }

    private bool _foregroundHooked;

    private void Hook(uint min, uint max)
    {
        IntPtr h = Win32.SetWinEventHook(min, max, IntPtr.Zero, _callback, 0, 0, WINEVENT_OUTOFCONTEXT);
        if (h == IntPtr.Zero)
        {
            Diagnostics.Log.Warn("Visibility", "SetWinEventHook(0x" + min.ToString("X4", CultureInfo.InvariantCulture) + ") failed");
            return;
        }
        _hooks.Add(h);
        if (min == EVENT_SYSTEM_FOREGROUND) _foregroundHooked = true;
    }

    /// <summary>The WinEvent callback (UI thread). Internal for tests.</summary>
    internal void OnWinEvent(IntPtr hook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint eventThread, uint eventTime)
    {
        // System events about windows carry OBJID_WINDOW; anything else (or no window) is not about a window's state
        if (_disposed || idObject != OBJID_WINDOW || hwnd == IntPtr.Zero) return;
        Events++;
        if (_pending) return;
        _pending = true;
        _dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(Flush));
    }

    private void Flush()
    {
        _pending = false;
        if (_disposed) return;
        Callbacks++;
        _onChange();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (IntPtr h in _hooks)
            if (!Win32.UnhookWinEvent(h)) Diagnostics.Log.Warn("Visibility", "UnhookWinEvent failed");
        _hooks.Clear();
    }
}
