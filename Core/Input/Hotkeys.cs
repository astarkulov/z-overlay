using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ApexHUD.Core.Input;

/// <summary>What a global hotkey does. Names are stored in settings: never rename a member.</summary>
public enum HotkeyAction
{
    ToggleLock,
    ToggleOverlays,
    OpenHub,
    /// <summary>
    /// Opens the Race Control window, or shows the open one, without activation (10 §7.1). Not bound by default
    /// (05 §10, 01 §3.5). Settings store the name; the numeric value is only a registration id at run time.
    /// </summary>
    OpenRaceControl,
    NextProfile,
    ToggleRecording,
    ToggleStandingsInterval,
    ToggleRelative,
    ToggleStandings,
    ToggleFuel,
    ToggleInputs,
    ToggleRadar,
    ToggleTrackMap,
    ToggleFfbClip,
}

/// <summary>A key combination for RegisterHotKey: MOD_* flags and a virtual-key code.</summary>
public readonly record struct Hotkey(uint Modifiers, uint Key)
{
    public const uint Alt = 0x0001, Ctrl = 0x0002, Shift = 0x0004;

    private static readonly Dictionary<string, uint> Keys = BuildKeys();
    private static readonly Dictionary<uint, string> Names = Keys.GroupBy(kv => kv.Value).ToDictionary(g => g.Key, g => g.First().Key);

    private static Dictionary<string, uint> BuildKeys()
    {
        var k = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase);
        for (char c = 'A'; c <= 'Z'; c++) k[c.ToString()] = c;
        for (char c = '0'; c <= '9'; c++) k[c.ToString()] = c;
        for (int i = 1; i <= 24; i++) k["F" + i.ToString(CultureInfo.InvariantCulture)] = (uint)(0x6F + i);
        for (int i = 0; i <= 9; i++) k["NumPad" + i.ToString(CultureInfo.InvariantCulture)] = (uint)(0x60 + i);
        k["Insert"] = 0x2D; k["Delete"] = 0x2E; k["Home"] = 0x24; k["End"] = 0x23; k["PageUp"] = 0x21; k["PageDown"] = 0x22;
        k["Up"] = 0x26; k["Down"] = 0x28; k["Left"] = 0x25; k["Right"] = 0x27; k["Space"] = 0x20; k["Pause"] = 0x13;
        return k;
    }

    /// <summary>Parses "Ctrl+Shift+L" (any order of modifiers, case-insensitive). False for anything else.</summary>
    public static bool TryParse(string? text, out Hotkey hotkey)
    {
        hotkey = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        uint mods = 0;
        uint? key = null;
        foreach (string raw in text.Split('+'))
        {
            string part = raw.Trim();
            switch (part.ToUpperInvariant())
            {
                case "CTRL": case "CONTROL": mods |= Ctrl; continue;
                case "ALT": mods |= Alt; continue;
                case "SHIFT": mods |= Shift; continue;
            }
            if (key != null || !Keys.TryGetValue(part, out uint vk)) return false; // two keys, or an unknown one
            key = vk;
        }
        if (key == null) return false;
        hotkey = new Hotkey(mods, key.Value);
        return true;
    }

    /// <summary>The key's name ("L", "F5", "NumPad3"), or null when it cannot be a hotkey.</summary>
    public static string? KeyName(uint vk) => Names.TryGetValue(vk, out var n) ? n : null;

    /// <summary>
    /// Why this combination cannot be used, or null. A hotkey is taken from every program while ApexHUD runs, so it
    /// needs Ctrl or Alt (a bare "L" would stop L from typing anywhere; F1–F12 alone are iRacing's black boxes) —
    /// except F13–F24, which only extra hardware (button boxes, stream decks) sends.
    /// </summary>
    public string? Problem()
    {
        if (KeyName(Key) == null) return "эту клавишу нельзя назначить";
        bool extraF = Key is >= 0x7C and <= 0x87;
        if ((Modifiers & (Ctrl | Alt)) == 0 && !extraF) return "нужен Ctrl или Alt (кроме F13–F24)";
        if (Modifiers == Alt && Key is 0x73 or 0x20) return "Alt+F4 и Alt+Space заняты Windows";
        return null;
    }

    public override string ToString()
    {
        var sb = new StringBuilder();
        if ((Modifiers & Ctrl) != 0) sb.Append("Ctrl+");
        if ((Modifiers & Alt) != 0) sb.Append("Alt+");
        if ((Modifiers & Shift) != 0) sb.Append("Shift+");
        sb.Append(KeyName(Key) ?? "?");
        return sb.ToString();
    }
}

/// <summary>The bindings: defaults, labels, and validation of what settings hold.</summary>
public static class HotkeyMap
{
    /// <summary>Bound out of the box: the lock key ApexHUD always had, and show / hide. Everything else is the user's choice.</summary>
    public static readonly IReadOnlyDictionary<HotkeyAction, string> Defaults = new Dictionary<HotkeyAction, string>
    {
        [HotkeyAction.ToggleLock] = "Ctrl+Shift+L",
        [HotkeyAction.ToggleOverlays] = "Ctrl+Shift+H",
    };

    public static string Label(HotkeyAction a) => a switch
    {
        HotkeyAction.ToggleLock => "Закрепить / открепить виджеты",
        HotkeyAction.ToggleOverlays => "Скрыть / показать все виджеты",
        HotkeyAction.OpenHub => "Открыть Hub",
        HotkeyAction.NextProfile => "Следующий профиль раскладки",
        HotkeyAction.ToggleRecording => "Включить / выключить запись телеметрии",
        HotkeyAction.ToggleStandingsInterval => "Standings: интервал ↔ отрыв от лидера",
        HotkeyAction.ToggleRelative => "Виджет Relative",
        HotkeyAction.ToggleStandings => "Виджет Standings",
        HotkeyAction.ToggleFuel => "Виджет Fuel",
        HotkeyAction.ToggleInputs => "Виджет Inputs",
        HotkeyAction.ToggleRadar => "Виджет Radar",
        HotkeyAction.ToggleTrackMap => "Виджет Track Map",
        HotkeyAction.ToggleFfbClip => "Виджет FFB Clip",
        HotkeyAction.OpenRaceControl => "Открыть Race Control",
        _ => a.ToString()
    };

    /// <summary>Widget key toggled by an action, or null.</summary>
    public static string? WidgetOf(HotkeyAction a) => a switch
    {
        HotkeyAction.ToggleRelative => "Relative",
        HotkeyAction.ToggleStandings => "Standings",
        HotkeyAction.ToggleFuel => "Fuel",
        HotkeyAction.ToggleInputs => "Inputs",
        HotkeyAction.ToggleRadar => "Radar",
        HotkeyAction.ToggleTrackMap => "TrackMap",
        HotkeyAction.ToggleFfbClip => "FfbClip",
        _ => null
    };

    /// <summary>A settings dictionary with every action: unknown names and unparsable or unusable combinations are
    /// dropped (logged by the caller as needed); missing actions get their default; "" = unbound.</summary>
    public static Dictionary<string, string> Normalize(Dictionary<string, string>? stored)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (HotkeyAction a in Enum.GetValues<HotkeyAction>())
        {
            string name = a.ToString();
            string? text = stored != null && stored.TryGetValue(name, out var t) ? t : (Defaults.TryGetValue(a, out var d) ? d : "");
            result[name] = Hotkey.TryParse(text, out var hk) && hk.Problem() == null ? hk.ToString() : "";
        }
        return result;
    }

    /// <summary>Bound actions; a combination bound to two actions is kept for the first (enum order) and reported.</summary>
    public static (Dictionary<HotkeyAction, Hotkey> Bindings, Dictionary<HotkeyAction, string> Conflicts) Resolve(Dictionary<string, string> settings)
    {
        var bindings = new Dictionary<HotkeyAction, Hotkey>();
        var conflicts = new Dictionary<HotkeyAction, string>();
        var owner = new Dictionary<Hotkey, HotkeyAction>();
        foreach (HotkeyAction a in Enum.GetValues<HotkeyAction>())
        {
            if (!settings.TryGetValue(a.ToString(), out var text) || !Hotkey.TryParse(text, out var hk) || hk.Problem() != null) continue;
            if (owner.TryGetValue(hk, out var first))
            {
                conflicts[a] = hk + " уже назначено на «" + Label(first) + "»";
                continue;
            }
            owner[hk] = a;
            bindings[a] = hk;
        }
        return (bindings, conflicts);
    }
}

/// <summary>RegisterHotKey / UnregisterHotKey on one window (a fake in tests).</summary>
public interface IHotkeyRegistrar
{
    /// <summary>False with the Win32 error (1409 = taken by another program).</summary>
    bool Register(int id, Hotkey hotkey, out int error);
    void Unregister(int id);
}

/// <summary>
/// Registers the bound actions as system-wide hotkeys (RegisterHotKey — no keyboard hook) and reports, per action,
/// why one could not be registered. <see cref="Apply"/> first unregisters everything it registered before, so a
/// changed binding never leaves the old one behind; <see cref="Dispose"/> unregisters all.
/// </summary>
public sealed class GlobalHotkeys : IDisposable
{
    public const int WM_HOTKEY = 0x0312;
    private const int BaseId = 0xA200;
    private readonly IHotkeyRegistrar _registrar;
    private readonly Dictionary<int, HotkeyAction> _registered = new();
    private readonly Dictionary<HotkeyAction, string> _problems = new();
    private string _applied = "\0";
    private Dictionary<string, string>? _last;
    private bool _suspended;
    private bool _disposed;

    public GlobalHotkeys(IHotkeyRegistrar registrar) => _registrar = registrar;

    public event Action<HotkeyAction>? Pressed;

    /// <summary>Action → Russian message: taken by another program, conflicting binding, or another Win32 error.</summary>
    public IReadOnlyDictionary<HotkeyAction, string> Problems => _problems;
    public IReadOnlyCollection<HotkeyAction> Active => _registered.Values;

    /// <summary>Registers <paramref name="settings"/> (see <see cref="HotkeyMap.Normalize"/>). Unchanged bindings are
    /// not re-registered (settings change often; the hotkeys rarely).</summary>
    public void Apply(Dictionary<string, string> settings)
    {
        if (_disposed) return;
        _last = new Dictionary<string, string>(settings ?? new(), StringComparer.Ordinal);
        if (_suspended) return; // registered on Resume
        var normalized = HotkeyMap.Normalize(settings);
        string signature = string.Join(";", normalized.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => kv.Key + "=" + kv.Value));
        if (signature == _applied) return;
        _applied = signature;

        UnregisterAll();
        _problems.Clear();
        var (bindings, conflicts) = HotkeyMap.Resolve(normalized);
        foreach (var kv in conflicts) _problems[kv.Key] = kv.Value;
        foreach (var (action, hk) in bindings)
        {
            int id = BaseId + (int)action;
            if (_registrar.Register(id, hk, out int error))
            {
                _registered[id] = action;
                continue;
            }
            _problems[action] = error == 1409
                ? hk + " уже занято другой программой — выбери другое сочетание"
                : hk + " не зарегистрировано (ошибка Win32 " + error.ToString(CultureInfo.InvariantCulture) + ")";
            Diagnostics.Log.Warn("Hotkey", HotkeyMap.Label(action) + ": " + _problems[action]);
        }
    }

    /// <summary>
    /// Releases every hotkey until <see cref="Resume"/>: while the Hub's capture box has focus, a combination that is
    /// registered would reach Windows' hotkey handler instead of the box (and could not be re-assigned).
    /// </summary>
    public void Suspend()
    {
        if (_disposed || _suspended) return;
        _suspended = true;
        UnregisterAll();
        _applied = "\0";
    }

    public void Resume()
    {
        if (_disposed || !_suspended) return;
        _suspended = false;
        if (_last != null) Apply(_last);
    }

    /// <summary>From the window procedure. True when the message was one of ours (and was handled).</summary>
    public bool HandleMessage(int msg, IntPtr wParam)
    {
        if (msg != WM_HOTKEY || _disposed) return false;
        if (!_registered.TryGetValue(unchecked((int)wParam.ToInt64()), out var action)) return false;
        Pressed?.Invoke(action);
        return true;
    }

    /// <summary>One line for diagnostics, or null when every bound key works.</summary>
    public string? Summary() => _problems.Count == 0 ? null
        : string.Join("; ", _problems.OrderBy(kv => kv.Key).Select(kv => HotkeyMap.Label(kv.Key) + ": " + kv.Value));

    private void UnregisterAll()
    {
        foreach (int id in _registered.Keys) _registrar.Unregister(id);
        _registered.Clear();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        UnregisterAll();
        Pressed = null;
    }
}
