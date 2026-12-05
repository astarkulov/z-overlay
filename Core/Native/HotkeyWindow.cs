using System;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using ApexHUD.Core.Input;

namespace ApexHUD.Core.Native;

/// <summary>
/// A message-only window (HWND_MESSAGE: never shown, not in Alt+Tab) that owns the global hotkeys, so they work
/// whether the Hub is open, hidden to the tray or reopened. Created and disposed on the UI thread.
/// </summary>
public sealed class HotkeyWindow : IHotkeyRegistrar, IDisposable
{
    private static readonly IntPtr HwndMessage = new(-3);
    private readonly HwndSource _source;
    private bool _disposed;

    public GlobalHotkeys Hotkeys { get; }

    public HotkeyWindow()
    {
        _source = new HwndSource(new HwndSourceParameters("ApexHUD.Hotkeys") { ParentWindow = HwndMessage, WindowStyle = 0 });
        _source.AddHook(WndProc);
        Hotkeys = new GlobalHotkeys(this);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (Hotkeys.HandleMessage(msg, wParam)) handled = true;
        return IntPtr.Zero;
    }

    bool IHotkeyRegistrar.Register(int id, Hotkey hotkey, out int error)
    {
        // MOD_NOREPEAT: holding the keys fires once, not at the keyboard repeat rate
        bool ok = Win32.RegisterHotKey(_source.Handle, id, hotkey.Modifiers | Win32.MOD_NOREPEAT, hotkey.Key);
        error = ok ? 0 : Marshal.GetLastWin32Error();
        return ok;
    }

    void IHotkeyRegistrar.Unregister(int id)
    {
        if (!Win32.UnregisterHotKey(_source.Handle, id))
            Diagnostics.Log.Warn("Hotkey", $"UnregisterHotKey({id}) failed: Win32 error {Marshal.GetLastWin32Error()}");
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Hotkeys.Dispose(); // unregisters while the window still exists
        _source.RemoveHook(WndProc);
        _source.Dispose();
    }
}
