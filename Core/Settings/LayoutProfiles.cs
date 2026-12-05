using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using ApexHUD.Core.Diagnostics;

namespace ApexHUD.Core.Settings;

/// <summary>
/// A named layout: which widgets are shown, where, at what size and opacity, and their display options (rows,
/// columns, graph length…), plus the cars / session kinds it is chosen for automatically. Values only — no paths,
/// commands or anything that is run.
/// </summary>
public sealed class LayoutProfile
{
    public string Name { get; set; } = "";
    /// <summary>Built-in preset it was created from ("" = none): "Reset" goes back to it.</summary>
    public string Preset { get; set; } = "";
    public Dictionary<string, WidgetLayout> Widgets { get; set; } = new();
    /// <summary>Display options: <see cref="LayoutProfiles.OptionKeys"/> → invariant text.</summary>
    public Dictionary<string, string> Options { get; set; } = new();
    /// <summary>Chosen automatically for these cars (iRacing CarPath, e.g. "porsche992rgt3")…</summary>
    public List<string> Cars { get; set; } = new();
    /// <summary>…and / or these session kinds: <see cref="LayoutProfiles.SessionKinds"/>.</summary>
    public List<string> Sessions { get; set; } = new();
}

public sealed record ProfileImportResult(LayoutProfile? Profile, string? Error, IReadOnlyList<string> Warnings);

/// <summary>
/// Layout profiles. The active profile is the live state of <see cref="AppSettings.Widgets"/> and the option
/// properties (every window reads those); the stored copy of the active profile is refreshed from them before each
/// save (<see cref="CaptureActive"/>) and on every switch, so nothing edited is lost. Switching copies the target
/// profile into the live state.
/// </summary>
public static class LayoutProfiles
{
    public const string ExportFormat = "ApexHUD.LayoutProfile";
    public const int ExportVersion = 1;
    public const int MaxNameLength = 40;
    public const int MaxImportBytes = 256 * 1024;
    public const string DefaultName = "Default";
    public static readonly string[] SessionKinds = { "Practice", "Qualify", "Race" };

    /// <summary>AppSettings properties that belong to a layout (bool / int / double only). Appearance (theme, fonts,
    /// global scale, background), units, fuel strategy, recording and the data source stay global.</summary>
    public static readonly string[] OptionKeys =
    {
        nameof(AppSettings.ShowCarBrandIcons),
        nameof(AppSettings.RelativeCarsEachSide), nameof(AppSettings.ShowRelativeHeader), nameof(AppSettings.ShowRelativeCarNumber),
        nameof(AppSettings.ShowRelativeIRating), nameof(AppSettings.ShowRelativeLicense), nameof(AppSettings.ShowRelativePaceDelta),
        nameof(AppSettings.StandingsMaxRows), nameof(AppSettings.ShowStandingsHeader), nameof(AppSettings.HideStandingsDuringQualify),
        nameof(AppSettings.ShowStandingsCarNumber), nameof(AppSettings.ShowStandingsPosDelta), nameof(AppSettings.ShowStandingsTireCompound),
        nameof(AppSettings.ShowStandingsIRating), nameof(AppSettings.ShowStandingsDeltaIR), nameof(AppSettings.ShowStandingsInterval),
        nameof(AppSettings.ShowStandingsLastLap), nameof(AppSettings.ShowStandingsPits),
        nameof(AppSettings.StandingsOnlyMyClass), nameof(AppSettings.StandingsAnimations),
        nameof(AppSettings.ShowInputsShiftBar), nameof(AppSettings.ShowInputsGraph), nameof(AppSettings.InputsGraphSeconds),
        nameof(AppSettings.InputsGraphWidth), nameof(AppSettings.ShowInputsPedalBars), nameof(AppSettings.ShowInputsGearCluster),
        nameof(AppSettings.ShowInputsSteering), nameof(AppSettings.ShowInputsClutch), nameof(AppSettings.ShowInputsElectronics),
        nameof(AppSettings.ShowInputsDeltaBar), nameof(AppSettings.ShowInputsCornerSpeed),
        nameof(AppSettings.RadarAutoHideWhenClear),
        nameof(AppSettings.TrackMapRotation), nameof(AppSettings.TrackMapNorthUp),
    };

    private static readonly Dictionary<string, PropertyInfo> OptionProps = OptionKeys.ToDictionary(
        k => k, k => typeof(AppSettings).GetProperty(k) ?? throw new InvalidOperationException("unknown option " + k), StringComparer.Ordinal);

    /// <summary>Built-in presets (id → Russian description).</summary>
    public static readonly IReadOnlyList<(string Id, string Description)> Presets = new[]
    {
        ("GT3 Sprint", "Relative, Standings, Inputs, Radar; без топлива и карты"),
        ("GT3 Endurance", "Все виджеты, интервалы в Standings, длинный график педалей"),
        ("Multiclass", "Классы в Standings, карта трассы, топливо, радар"),
        ("Formula", "Relative ±3, Standings с шинами, Inputs со шкалой передач"),
        ("Oval", "Relative ±5, радар без автоскрытия, карта, Standings"),
        ("Minimal", "Только Relative ±3 и радар, без заголовков"),
        ("Full Telemetry", "Все виджеты и колонки, график педалей 6 с"),
        ("Custom", "Копия текущей раскладки"),
    };

    private static readonly JsonSerializerOptions ExportJson = new() { WriteIndented = true };

    // ------------------------------------------------------------------ live state ↔ profile

    /// <summary>Copies the live layout and options into <paramref name="p"/>.</summary>
    public static void Capture(AppSettings s, LayoutProfile p)
    {
        p.Widgets = s.Widgets.ToDictionary(kv => kv.Key, kv => Clone(kv.Value), StringComparer.Ordinal);
        p.Options = OptionKeys.ToDictionary(k => k, k => Format(OptionProps[k].GetValue(s)), StringComparer.Ordinal);
    }

    /// <summary>Makes <paramref name="p"/> the live layout: widgets it lacks get their defaults, options it lacks keep
    /// their current values; then everything is range-checked.</summary>
    public static void Apply(LayoutProfile p, AppSettings s)
    {
        var widgets = AppSettings.CreateDefaultWidgets();
        foreach (var kv in p.Widgets)
            if (kv.Value != null && widgets.ContainsKey(kv.Key)) widgets[kv.Key] = Clone(kv.Value);
        s.Widgets = widgets;
        foreach (var kv in p.Options)
            if (OptionProps.TryGetValue(kv.Key, out var prop) && TryParse(kv.Value, prop.PropertyType, out object? v))
                prop.SetValue(s, v);
        s.Sanitize();
    }

    /// <summary>Refreshes the stored copy of the active profile from the live state (before saving).</summary>
    public static void CaptureActive(AppSettings s)
    {
        var active = Find(s, s.ActiveProfile);
        if (active != null) Capture(s, active);
    }

    /// <summary>
    /// After loading: a file without profiles (≤ v1.3, or new) gets a "Default" profile holding the current layout;
    /// an active name that matches no profile gets a new profile from the live state (never overwrites what is shown).
    /// Damaged entries are repaired or dropped; names are made unique.
    /// </summary>
    public static void EnsureProfiles(AppSettings s)
    {
        s.Profiles ??= new List<LayoutProfile>();
        s.Profiles.RemoveAll(p => p == null);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in s.Profiles)
        {
            Repair(p);
            string name = CleanName(p.Name);
            if (name.Length == 0) name = "Профиль";
            p.Name = Unique(name, seen);
            seen.Add(p.Name);
        }
        if (Find(s, s.ActiveProfile) == null)
        {
            var current = new LayoutProfile { Name = Unique(s.Profiles.Count == 0 ? DefaultName : "Восстановленный", seen) };
            Capture(s, current);
            s.Profiles.Insert(0, current);
            s.ActiveProfile = current.Name;
        }
    }

    public static LayoutProfile? Find(AppSettings s, string? name) =>
        string.IsNullOrEmpty(name) ? null : s.Profiles.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>Saves the live state into the active profile, then makes <paramref name="name"/> live.</summary>
    public static bool Switch(AppSettings s, string name)
    {
        var target = Find(s, name);
        if (target == null) return false;
        CaptureActive(s);
        Apply(target, s);
        s.ActiveProfile = target.Name;
        return true;
    }

    // ------------------------------------------------------------------ editing

    /// <summary>A new profile from a preset (Custom = the current layout). Not activated.</summary>
    public static LayoutProfile Create(AppSettings s, string presetId, string? name = null)
    {
        var p = new LayoutProfile { Preset = presetId == "Custom" ? "" : presetId };
        if (presetId == "Custom") Capture(s, p);
        else FillPreset(p, presetId, s);
        p.Name = Unique(CleanName(name ?? presetId) is { Length: > 0 } n ? n : "Профиль", Names(s));
        s.Profiles.Add(p);
        return p;
    }

    /// <summary>A copy (of the live state when it is the active profile) without automatic-switch rules: two profiles
    /// with the same rules would leave the choice to list order.</summary>
    public static LayoutProfile? Duplicate(AppSettings s, string name)
    {
        var src = Find(s, name);
        if (src == null) return null;
        if (string.Equals(src.Name, s.ActiveProfile, StringComparison.OrdinalIgnoreCase)) Capture(s, src);
        var copy = Clone(src);
        copy.Cars = new List<string>();
        copy.Sessions = new List<string>();
        copy.Name = Unique(CleanName(src.Name + " — копия"), Names(s));
        s.Profiles.Add(copy);
        return copy;
    }

    /// <summary>Null on success, else why not (Russian, for the Hub).</summary>
    public static string? Rename(AppSettings s, string name, string newName)
    {
        var p = Find(s, name);
        if (p == null) return "Профиль не найден.";
        string clean = CleanName(newName);
        if (clean.Length == 0) return "Имя не может быть пустым.";
        if (s.Profiles.Any(o => o != p && string.Equals(o.Name, clean, StringComparison.OrdinalIgnoreCase)))
            return "Профиль «" + clean + "» уже есть.";
        bool active = string.Equals(p.Name, s.ActiveProfile, StringComparison.OrdinalIgnoreCase);
        p.Name = clean;
        if (active) s.ActiveProfile = clean;
        return null;
    }

    /// <summary>Null on success. The active profile and the last profile cannot be deleted.</summary>
    public static string? Delete(AppSettings s, string name)
    {
        var p = Find(s, name);
        if (p == null) return "Профиль не найден.";
        if (string.Equals(p.Name, s.ActiveProfile, StringComparison.OrdinalIgnoreCase))
            return "Активный профиль удалить нельзя — сначала переключись на другой.";
        if (s.Profiles.Count <= 1) return "Это последний профиль.";
        s.Profiles.Remove(p);
        return null;
    }

    /// <summary>Back to the profile's preset (or, without one, the default layout). Applied when it is active.</summary>
    public static void Reset(AppSettings s, string name)
    {
        var p = Find(s, name);
        if (p == null) return;
        var fresh = new LayoutProfile();
        if (Presets.Any(x => x.Id == p.Preset) && p.Preset != "Custom") FillPreset(fresh, p.Preset, s);
        else FillDefaults(fresh);
        p.Widgets = fresh.Widgets;
        p.Options = fresh.Options;
        if (string.Equals(p.Name, s.ActiveProfile, StringComparison.OrdinalIgnoreCase)) Apply(p, s);
    }

    // ------------------------------------------------------------------ automatic choice

    /// <summary>"Practice" / "Qualify" / "Race" for a session, or "" while unknown.</summary>
    public static string SessionKind(string sessionType, bool isRace, bool isQualify)
    {
        if (string.IsNullOrWhiteSpace(sessionType) || sessionType == "WAIT") return "";
        if (isRace) return "Race";
        if (isQualify) return "Qualify";
        return "Practice";
    }

    /// <summary>
    /// The profile chosen for this car and session kind: one whose car list contains the car (when it has one) and
    /// whose session list contains the kind (when it has one); car and session beats car only, which beats session
    /// only. Profiles without rules are never chosen. Null = no rule matches (keep the current one).
    /// </summary>
    public static LayoutProfile? FindAuto(AppSettings s, string carPath, string sessionKind)
    {
        LayoutProfile? best = null;
        int bestScore = 0;
        foreach (var p in s.Profiles)
        {
            bool hasCars = p.Cars.Count > 0, hasSessions = p.Sessions.Count > 0;
            if (!hasCars && !hasSessions) continue;
            if (hasCars && (carPath.Length == 0 || !p.Cars.Any(c => string.Equals(c, carPath, StringComparison.OrdinalIgnoreCase)))) continue;
            if (hasSessions && (sessionKind.Length == 0 || !p.Sessions.Contains(sessionKind, StringComparer.Ordinal))) continue;
            int score = (hasCars ? 2 : 0) + (hasSessions ? 1 : 0);
            if (score > bestScore) { best = p; bestScore = score; }
        }
        return best;
    }

    /// <summary>Car identifiers for a rule: iRacing CarPath characters only, ≤ 64 each, ≤ 50, no duplicates.</summary>
    public static List<string> CleanCars(IEnumerable<string> cars) =>
        cars.Select(c => (c ?? "").Trim())
            .Where(c => c.Length is > 0 and <= 64 && c.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '_' or '-' or '.'))
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(50).ToList();

    // ------------------------------------------------------------------ import / export

    public static string Export(AppSettings s, string name)
    {
        var p = Find(s, name) ?? throw new ArgumentException("no profile " + name, nameof(name));
        if (string.Equals(p.Name, s.ActiveProfile, StringComparison.OrdinalIgnoreCase)) Capture(s, p);
        var doc = new Dictionary<string, object> { ["Format"] = ExportFormat, ["Version"] = ExportVersion, ["Profile"] = p };
        return JsonSerializer.Serialize(doc, ExportJson);
    }

    /// <summary>
    /// Reads an exported profile: format and version are checked first, then every value — unknown widgets and
    /// options are dropped (with a warning), numbers are range-checked, names and car ids cleaned. Nothing is added
    /// to the settings here; the caller adds <see cref="ProfileImportResult.Profile"/> (made unique by
    /// <see cref="AddImported"/>).
    /// </summary>
    public static ProfileImportResult Import(string json)
    {
        var warnings = new List<string>();
        if (json.Length > MaxImportBytes) return new(null, "Файл слишком большой для профиля.", warnings);
        JsonDocument doc;
        try { doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 16 }); }
        catch (JsonException ex) { return new(null, "Это не JSON: " + ex.Message, warnings); }
        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("Format", out var fmt) || fmt.ValueKind != JsonValueKind.String || fmt.GetString() != ExportFormat)
                return new(null, "Это не файл профиля ApexHUD.", warnings);
            if (!root.TryGetProperty("Version", out var ver) || ver.ValueKind != JsonValueKind.Number || !ver.TryGetInt32(out int v) || v < 1)
                return new(null, "В файле нет версии формата.", warnings);
            if (v > ExportVersion) return new(null, $"Профиль сохранён более новой версией ApexHUD (формат {v}).", warnings);
            if (!root.TryGetProperty("Profile", out var pe) || pe.ValueKind != JsonValueKind.Object)
                return new(null, "В файле нет профиля.", warnings);

            LayoutProfile? p;
            try { p = pe.Deserialize<LayoutProfile>(); }
            catch (JsonException ex) { return new(null, "Профиль повреждён: " + ex.Message, warnings); }
            if (p == null) return new(null, "Профиль пуст.", warnings);

            p.Name = CleanName(p.Name);
            if (p.Name.Length == 0) p.Name = "Импорт";
            var known = AppSettings.CreateDefaultWidgets().Keys.ToHashSet(StringComparer.Ordinal);
            foreach (string k in (p.Widgets ?? new()).Keys.Where(k => !known.Contains(k)).ToList())
            {
                warnings.Add("пропущен неизвестный виджет «" + Trim(k) + "»");
                p.Widgets!.Remove(k);
            }
            foreach (var kv in (p.Options ?? new()).ToList())
            {
                if (!OptionProps.TryGetValue(kv.Key, out var prop) || !TryParse(kv.Value, prop.PropertyType, out _))
                {
                    warnings.Add("пропущена настройка «" + Trim(kv.Key) + "»");
                    p.Options!.Remove(kv.Key);
                }
            }
            int cars = p.Cars?.Count ?? 0;
            p.Cars = CleanCars(p.Cars ?? new());
            if (p.Cars.Count != cars) warnings.Add("пропущены недопустимые автомобили: " + (cars - p.Cars.Count).ToString(CultureInfo.InvariantCulture));
            p.Sessions = (p.Sessions ?? new()).Where(x => SessionKinds.Contains(x, StringComparer.Ordinal)).Distinct().ToList();
            if (!Presets.Any(x => x.Id == p.Preset)) p.Preset = "";
            Repair(p);
            return new(p, null, warnings);
        }
    }

    /// <summary>Adds an imported profile under a unique name (never replaces one).</summary>
    public static LayoutProfile AddImported(AppSettings s, LayoutProfile p)
    {
        p.Name = Unique(CleanName(p.Name), Names(s));
        s.Profiles.Add(p);
        return p;
    }

    // ------------------------------------------------------------------ presets

    private static void FillDefaults(LayoutProfile p)
    {
        var d = new AppSettings();
        d.Widgets = AppSettings.CreateDefaultWidgets();
        Capture(d, p);
    }

    /// <summary>Preset layout: default positions (current screen) and options, with the preset's widgets and columns.</summary>
    private static void FillPreset(LayoutProfile p, string presetId, AppSettings current)
    {
        var d = new AppSettings { Widgets = AppSettings.CreateDefaultWidgets() };
        void On(params string[] keys)
        {
            foreach (var w in d.Widgets) w.Value.Enabled = keys.Contains(w.Key);
        }
        switch (presetId)
        {
            case "GT3 Sprint":
                On("Relative", "Standings", "Inputs", "Radar");
                d.StandingsMaxRows = 10;
                break;
            case "GT3 Endurance":
                On("Relative", "Standings", "Inputs", "Radar", "Fuel", "TrackMap");
                d.ShowStandingsInterval = true;
                d.StandingsMaxRows = 12;
                d.InputsGraphSeconds = 5;
                break;
            case "Multiclass":
                On("Relative", "Standings", "Radar", "Fuel", "TrackMap");
                d.StandingsMaxRows = 8;
                d.ShowStandingsInterval = true;
                break;
            case "Formula":
                On("Relative", "Standings", "Inputs", "Radar", "Fuel");
                d.RelativeCarsEachSide = 3;
                d.StandingsMaxRows = 12;
                d.ShowStandingsTireCompound = true;
                d.ShowInputsShiftBar = true;
                break;
            case "Oval":
                On("Relative", "Standings", "Radar", "TrackMap", "Fuel");
                d.RelativeCarsEachSide = 5;
                d.RadarAutoHideWhenClear = false;
                d.StandingsMaxRows = 12;
                break;
            case "Minimal":
                On("Relative", "Radar");
                d.RelativeCarsEachSide = 3;
                d.ShowRelativeHeader = false;
                d.ShowRelativeIRating = false;
                d.ShowRelativeLicense = false;
                break;
            case "Full Telemetry":
                On(d.Widgets.Keys.ToArray());
                d.ShowStandingsInterval = true;
                d.InputsGraphSeconds = 6;
                d.InputsGraphWidth = 320;
                break;
            default:
                Capture(current, p);
                return;
        }
        d.Sanitize();
        Capture(d, p);
    }

    // ------------------------------------------------------------------ helpers

    public static string CleanName(string? name)
    {
        var sb = new StringBuilder();
        foreach (char c in (name ?? "").Trim())
            if (!char.IsControl(c) && c is not ('\\' or '/' or ':' or '*' or '?' or '"' or '<' or '>' or '|')) sb.Append(c);
        string s = sb.ToString().Trim();
        return s.Length > MaxNameLength ? s[..MaxNameLength].TrimEnd() : s;
    }

    private static HashSet<string> Names(AppSettings s) => s.Profiles.Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static string Unique(string name, ISet<string> taken)
    {
        if (!taken.Contains(name)) return name;
        for (int i = 2; ; i++)
        {
            string suffix = " (" + i.ToString(CultureInfo.InvariantCulture) + ")";
            string candidate = (name.Length + suffix.Length > MaxNameLength ? name[..(MaxNameLength - suffix.Length)] : name) + suffix;
            if (!taken.Contains(candidate)) return candidate;
        }
    }

    private static void Repair(LayoutProfile p)
    {
        p.Name ??= "";
        p.Preset ??= "";
        p.Widgets ??= new();
        foreach (var k in p.Widgets.Where(kv => kv.Value == null).Select(kv => kv.Key).ToList()) p.Widgets.Remove(k);
        // Same ranges as the live settings (AppSettings.Sanitize)
        var probe = new AppSettings { Widgets = p.Widgets };
        probe.Sanitize();
        p.Options ??= new();
        p.Cars = CleanCars(p.Cars ?? new());
        p.Sessions = (p.Sessions ?? new()).Where(x => SessionKinds.Contains(x, StringComparer.Ordinal)).Distinct().ToList();
    }

    private static WidgetLayout Clone(WidgetLayout w) => new()
    {
        Enabled = w.Enabled, HideWhenNotDriving = w.HideWhenNotDriving, Left = w.Left, Top = w.Top, Scale = w.Scale, Opacity = w.Opacity,
        AnchorX = w.AnchorX, AnchorY = w.AnchorY, AnchorGapX = w.AnchorGapX, AnchorGapY = w.AnchorGapY, AnchorSet = w.AnchorSet
    };

    private static LayoutProfile Clone(LayoutProfile p) => new()
    {
        Name = p.Name, Preset = p.Preset,
        Widgets = p.Widgets.ToDictionary(kv => kv.Key, kv => Clone(kv.Value), StringComparer.Ordinal),
        Options = new Dictionary<string, string>(p.Options, StringComparer.Ordinal),
        Cars = p.Cars.ToList(), Sessions = p.Sessions.ToList()
    };

    private static string Format(object? v) => v switch
    {
        bool b => b ? "true" : "false",
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => v?.ToString() ?? ""
    };

    private static bool TryParse(string? text, Type type, out object? value)
    {
        value = null;
        if (text == null) return false;
        if (type == typeof(bool) && bool.TryParse(text, out bool b)) { value = b; return true; }
        if (type == typeof(int) && int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int i)) { value = i; return true; }
        if (type == typeof(double) && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) && double.IsFinite(d)) { value = d; return true; }
        return false;
    }

    private static string Trim(string s) => s.Length <= 40 ? s : s[..40] + "…";
}
