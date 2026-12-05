using System.Linq;
using ApexHUD.Core.Input;
using ApexHUD.Core.Settings;

namespace ApexHUD.Tests;

public class HotkeyTests
{
    public HotkeyTests() => ApexHUD.Core.Diagnostics.Log.FilePath = null;

    private sealed class FakeRegistrar : IHotkeyRegistrar
    {
        public readonly Dictionary<int, Hotkey> Registered = new();
        public readonly HashSet<Hotkey> TakenElsewhere = new();
        public int RegisterCalls, UnregisterCalls;

        public bool Register(int id, Hotkey hotkey, out int error)
        {
            RegisterCalls++;
            if (TakenElsewhere.Contains(hotkey)) { error = 1409; return false; }
            Assert.DoesNotContain(id, Registered.Keys); // never registered twice without unregistering
            Registered[id] = hotkey;
            error = 0;
            return true;
        }

        public void Unregister(int id)
        {
            UnregisterCalls++;
            Assert.True(Registered.Remove(id), "unregistered an id that was not registered");
        }
    }

    private static Hotkey H(string text)
    {
        Assert.True(Hotkey.TryParse(text, out var h), text);
        return h;
    }

    [Theory]
    [InlineData("ctrl+shift+l", "Ctrl+Shift+L")]
    [InlineData("Shift+Ctrl+F5", "Ctrl+Shift+F5")]
    [InlineData(" Alt + NumPad3 ", "Alt+NumPad3")]
    [InlineData("Control+Alt+PageDown", "Ctrl+Alt+PageDown")]
    [InlineData("F13", "F13")]
    [InlineData("Ctrl+1", "Ctrl+1")]
    public void Combinations_parse_and_print_the_same_way(string text, string expected)
    {
        Assert.Equal(expected, H(text).ToString());
        Assert.Equal(H(text), H(expected));
    }

    [Theory]
    [InlineData("")]
    [InlineData("Ctrl+Shift")]
    [InlineData("Ctrl+L+K")]
    [InlineData("Ctrl+Foo")]
    [InlineData("Win+L")]
    [InlineData("Ctrl++")]
    public void Anything_else_does_not_parse(string text) => Assert.False(Hotkey.TryParse(text, out _));

    [Theory]
    [InlineData("L", true)]            // would stop L from typing in every program
    [InlineData("Shift+L", true)]
    [InlineData("F5", true)]           // iRacing black box
    [InlineData("Alt+F4", true)]
    [InlineData("Alt+Space", true)]
    [InlineData("F13", false)]         // button boxes / stream decks
    [InlineData("Ctrl+F5", false)]
    [InlineData("Alt+Shift+R", false)]
    public void Unsafe_combinations_are_refused(string text, bool refused) =>
        Assert.Equal(refused, H(text).Problem() != null);

    [Fact]
    public void Settings_keep_an_unbound_action_unbound_and_drop_junk()
    {
        var stored = new Dictionary<string, string>
        {
            ["ToggleLock"] = "",                 // the user removed the default
            ["OpenHub"] = "ctrl+alt+h",
            ["ToggleRadar"] = "R",               // unsafe → unbound
            ["FormatDisk"] = "Ctrl+Alt+F",       // no such action
        };
        var n = HotkeyMap.Normalize(stored);
        Assert.Equal("", n["ToggleLock"]);
        Assert.Equal("Ctrl+Shift+H", n["ToggleOverlays"]); // missing → default
        Assert.Equal("Ctrl+Alt+H", n["OpenHub"]);
        Assert.Equal("", n["ToggleRadar"]);
        Assert.False(n.ContainsKey("FormatDisk"));
        Assert.Equal(Enum.GetValues<HotkeyAction>().Length, n.Count);

        var s = new AppSettings { Hotkeys = stored };
        s.Sanitize();
        Assert.Equal(n, s.Hotkeys);
    }

    [Fact]
    public void One_combination_bound_twice_is_kept_for_the_first_action_and_reported()
    {
        var n = HotkeyMap.Normalize(new Dictionary<string, string> { ["ToggleRelative"] = "Ctrl+Shift+L" });
        var (bindings, conflicts) = HotkeyMap.Resolve(n);
        Assert.Equal(H("Ctrl+Shift+L"), bindings[HotkeyAction.ToggleLock]);
        Assert.False(bindings.ContainsKey(HotkeyAction.ToggleRelative));
        Assert.Contains("Закрепить", conflicts[HotkeyAction.ToggleRelative]);
    }

    [Fact]
    public void The_manager_registers_reports_dispatches_rebinds_and_releases()
    {
        var reg = new FakeRegistrar();
        reg.TakenElsewhere.Add(H("Ctrl+Shift+H")); // another program holds it
        var hk = new GlobalHotkeys(reg);
        var pressed = new List<HotkeyAction>();
        hk.Pressed += pressed.Add;

        var settings = HotkeyMap.Normalize(new Dictionary<string, string> { ["NextProfile"] = "Ctrl+Alt+P" });
        hk.Apply(settings);
        Assert.Equal(2, reg.Registered.Count); // lock + next profile; show/hide is taken
        Assert.Contains("другой программой", hk.Problems[HotkeyAction.ToggleOverlays]);
        Assert.Contains("Скрыть", hk.Summary());

        // WM_HOTKEY with our id → the action; anything else is not ours
        int lockId = reg.Registered.Single(kv => kv.Value == H("Ctrl+Shift+L")).Key;
        Assert.True(hk.HandleMessage(GlobalHotkeys.WM_HOTKEY, (IntPtr)lockId));
        Assert.False(hk.HandleMessage(GlobalHotkeys.WM_HOTKEY, (IntPtr)12345));
        Assert.False(hk.HandleMessage(0x0100, (IntPtr)lockId));
        Assert.Equal(new[] { HotkeyAction.ToggleLock }, pressed);

        // Same bindings again: nothing re-registered
        int calls = reg.RegisterCalls;
        hk.Apply(new Dictionary<string, string>(settings));
        Assert.Equal(calls, reg.RegisterCalls);

        // Rebinding the lock: the old combination is released, the new one taken
        settings["ToggleLock"] = "Ctrl+Alt+L";
        hk.Apply(settings);
        Assert.DoesNotContain(H("Ctrl+Shift+L"), reg.Registered.Values);
        Assert.Contains(H("Ctrl+Alt+L"), reg.Registered.Values);

        // Capturing a new combination in the Hub: everything released, then the latest bindings taken again
        hk.Suspend();
        Assert.Empty(reg.Registered);
        settings["OpenHub"] = "Ctrl+Alt+O";
        hk.Apply(settings);
        Assert.Empty(reg.Registered);
        hk.Resume();
        Assert.Contains(H("Ctrl+Alt+O"), reg.Registered.Values);
        Assert.Contains(H("Ctrl+Alt+L"), reg.Registered.Values);

        hk.Dispose();
        Assert.Empty(reg.Registered);
        Assert.False(hk.HandleMessage(GlobalHotkeys.WM_HOTKEY, (IntPtr)lockId));
        hk.Apply(settings); // after dispose: nothing
        Assert.Empty(reg.Registered);
    }

    [Fact]
    public void Every_action_has_a_label_and_widget_actions_name_real_widgets()
    {
        var widgets = AppSettings.CreateDefaultWidgets().Keys;
        foreach (var a in Enum.GetValues<HotkeyAction>())
        {
            Assert.NotEqual(a.ToString(), HotkeyMap.Label(a));
            string? w = HotkeyMap.WidgetOf(a);
            if (w != null) Assert.Contains(w, widgets);
        }
    }
}
