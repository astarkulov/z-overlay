using ApexHUD.Core.Input;
using ApexHUD.Core.Settings;
using ApexHUD.Windows.RaceControl;
using Xunit;

namespace ApexHUD.Tests.RaceControl.Integration;

/// <summary>
/// INT-01: the global hotkey «Открыть Race Control» (10 §7.1, 05 §10, AC-UX-11). Not bound by default; when the user binds
/// it, it is registered through the existing <see cref="GlobalHotkeys"/> (RegisterHotKey, no new system call) and opens the
/// window without activation, so iRacing keeps the focus.
/// </summary>
public class OpenRaceControlHotkeyTests
{
    public OpenRaceControlHotkeyTests() => ApexHUD.Core.Diagnostics.Log.FilePath = null;

    private sealed class FakeRegistrar : IHotkeyRegistrar
    {
        public readonly Dictionary<int, Hotkey> Registered = new();

        public bool Register(int id, Hotkey hotkey, out int error)
        {
            error = 0;
            Registered[id] = hotkey;
            return true;
        }

        public void Unregister(int id) => Registered.Remove(id);
    }

    private sealed class FakeWindow : IRaceControlWindowHost
    {
        public readonly List<bool> Shows = new();
        public int Restores;
        public bool IsMinimized { get; set; }
        public event EventHandler? Closed;
        public void ShowWindow(bool activate) => Shows.Add(activate);
        public void RestoreIfMinimized() => Restores++;
        public void Close() => Closed?.Invoke(this, EventArgs.Empty);
    }

    [Fact]
    public void The_action_exists_with_its_label_and_is_not_bound_by_default()
    {
        Assert.True(Enum.IsDefined(HotkeyAction.OpenRaceControl));
        Assert.Equal("Открыть Race Control", HotkeyMap.Label(HotkeyAction.OpenRaceControl)); // 10 §7.1
        Assert.Null(HotkeyMap.WidgetOf(HotkeyAction.OpenRaceControl));                     // not a widget toggle
        Assert.False(HotkeyMap.Defaults.ContainsKey(HotkeyAction.OpenRaceControl));         // 05 §10: no default key

        var fresh = new AppSettings();
        fresh.Sanitize();
        Assert.Equal("", fresh.Hotkeys["OpenRaceControl"]);

        // A settings file of phase 2 (no such key) gets it unbound; the phase-2 defaults are untouched
        var n = HotkeyMap.Normalize(new Dictionary<string, string> { ["OpenHub"] = "Ctrl+Alt+H" });
        Assert.Equal("", n["OpenRaceControl"]);
        Assert.Equal("Ctrl+Shift+L", n["ToggleLock"]);
        Assert.Equal("Ctrl+Shift+H", n["ToggleOverlays"]);
    }

    [Fact]
    public void Unbound_it_registers_nothing()
    {
        var registrar = new FakeRegistrar();
        using var hotkeys = new GlobalHotkeys(registrar);
        var s = new AppSettings();
        s.Sanitize();
        hotkeys.Apply(s.Hotkeys);
        Assert.DoesNotContain(HotkeyAction.OpenRaceControl, hotkeys.Active);
        Assert.Equal(2, registrar.Registered.Count); // ToggleLock and ToggleOverlays only
    }

    [Fact]
    public void Bound_by_the_user_it_is_registered_and_opens_the_window_without_activation()
    {
        var s = new AppSettings();
        s.Hotkeys["OpenRaceControl"] = "ctrl+alt+r";
        s.Sanitize();
        Assert.Equal("Ctrl+Alt+R", s.Hotkeys["OpenRaceControl"]); // stored by name, normalized

        var registrar = new FakeRegistrar();
        using var hotkeys = new GlobalHotkeys(registrar);
        hotkeys.Apply(s.Hotkeys);
        Assert.Contains(HotkeyAction.OpenRaceControl, hotkeys.Active);
        Assert.False(hotkeys.Problems.ContainsKey(HotkeyAction.OpenRaceControl));
        Assert.True(Hotkey.TryParse("Ctrl+Alt+R", out var expected));
        int id = Assert.Single(registrar.Registered, kv => kv.Value == expected).Key;

        // The routing of App.OnHotkey: OpenRaceControl → launcher.Open(Hotkey)
        var windows = new List<FakeWindow>();
        var launcher = new RaceControlWindowLauncher(() => { var w = new FakeWindow(); windows.Add(w); return w; });
        hotkeys.Pressed += a =>
        {
            if (a == HotkeyAction.OpenRaceControl) launcher.Open(RaceControlOpenReason.Hotkey);
        };

        Assert.True(hotkeys.HandleMessage(GlobalHotkeys.WM_HOTKEY, (IntPtr)id));
        var first = Assert.Single(windows);
        Assert.Equal(new[] { false }, first.Shows); // shown, never activated (10 §7.1)

        // Pressed again: the same window, not a second one, not pulled to the front even when minimized
        first.IsMinimized = true;
        Assert.True(hotkeys.HandleMessage(GlobalHotkeys.WM_HOTKEY, (IntPtr)id));
        Assert.Single(windows);
        Assert.Equal(0, first.Restores);

        // Closed: the next press creates a new window (closing never ends anything else)
        first.Close();
        Assert.False(launcher.IsOpen);
        Assert.True(hotkeys.HandleMessage(GlobalHotkeys.WM_HOTKEY, (IntPtr)id));
        Assert.Equal(2, windows.Count);
        Assert.Equal(new[] { false }, windows[1].Shows);
    }

    [Fact]
    public void The_tray_opens_without_activation_too_and_only_the_Hub_button_activates()
    {
        Assert.False(RaceControlWindowLauncher.ShouldActivate(RaceControlOpenReason.Tray));
        Assert.False(RaceControlWindowLauncher.ShouldActivate(RaceControlOpenReason.Hotkey));
        Assert.True(RaceControlWindowLauncher.ShouldActivate(RaceControlOpenReason.HubButton));
    }
}
