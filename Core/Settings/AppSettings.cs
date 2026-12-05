using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace ApexHUD.Core.Settings;

public sealed class WidgetLayout
{
    public bool Enabled { get; set; } = true;
    public bool HideWhenNotDriving { get; set; } = false;
    public double Left { get; set; }
    public double Top { get; set; }
    public double Scale { get; set; } = 1.0;
    public double Opacity { get; set; } = 1.0;

    /// <summary>Which edge stays fixed when the widget's content changes size (0 = left/top, 1 = center, 2 = right/bottom).</summary>
    public int AnchorX { get; set; }
    public int AnchorY { get; set; }
    /// <summary>Gap (DIP) between the anchored edge and the monitor edge it is anchored to.</summary>
    public double AnchorGapX { get; set; }
    public double AnchorGapY { get; set; }
    /// <summary>False for layouts saved before edge anchoring existed: the anchor is then derived once on load.</summary>
    public bool AnchorSet { get; set; }
}

public sealed class AppSettings
{
    // Core mode
    public bool DemoMode { get; set; } = true;
    public bool Locked { get; set; } = false;
    public bool AutoHideOutOfSim { get; set; } = false;
    public bool ShowOnlyWhenIRacingFocused { get; set; } = true;
    public bool AutoCheckUpdates { get; set; } = true;

    // Offline data sources (used when DemoMode = true). Showcase = classic demo; Scenario = deterministic
    // simulation through the real pipeline; Playback = recorded *.ahtel file.
    public string DemoSource { get; set; } = "Showcase";
    public string DemoScenario { get; set; } = "multiclass";
    public string PlaybackFile { get; set; } = "";
    /// <summary>Record live iRacing telemetry to %AppData%\ApexHUD\recordings (opt-in, ~100+ MB per hour).</summary>
    public bool RecordLiveTelemetry { get; set; }

    // Appearance & Typography
    public string UiSkin { get; set; } = "IRacingNative"; // IRacingNative | ApexCarbon
    public double GlobalScale { get; set; } = DefaultGlobalScale();
    public double HudFontScale { get; set; } = 1.05;      // 0.80 .. 1.35 internal font size multiplier
    public double BackgroundOpacity { get; set; } = 0.82;
    public string ThemePreset { get; set; } = "IRacingNative";
    public const string DefaultUiFont = "Bahnschrift";
    public const string DefaultMonoFont = "Bahnschrift";
    /// <summary>Overlay design generation. 2 = "Lab" redesign (Bahnschrift, charcoal rows, chips).</summary>
    public const int CurrentDesignVersion = 2;
    public int DesignVersion { get; set; } = CurrentDesignVersion;
    public string UiFontFamily { get; set; } = DefaultUiFont;
    public string MonoFontFamily { get; set; } = DefaultMonoFont;

    // Units & Fuel Strategy
    public bool UseImperialUnits { get; set; } = false;
    public double FuelSafetyMarginLaps { get; set; } = 0.5;
    public string FuelCalcMode { get; set; } = "Avg"; // Avg | Last | Max

    // Relative toggles
    public bool ShowCarBrandIcons { get; set; } = true;
    public int RelativeCarsEachSide { get; set; } = 4;
    public bool ShowRelativeHeader { get; set; } = true;
    public bool ShowRelativeCarNumber { get; set; } = true;
    public bool ShowRelativeIRating { get; set; } = true;
    public bool ShowRelativeLicense { get; set; } = true;
    public bool ShowRelativePaceDelta { get; set; } = true;

    // Standings toggles
    public int StandingsMaxRows { get; set; } = 10;
    public bool ShowStandingsHeader { get; set; } = true;
    /// <summary>Hide Standings while a qualifying session is running; show classification once it has finished.</summary>
    public bool HideStandingsDuringQualify { get; set; } = true;
    public bool ShowStandingsCarNumber { get; set; } = true;
    public bool ShowStandingsPosDelta { get; set; } = true;
    public bool ShowStandingsTireCompound { get; set; } = true;
    public bool ShowStandingsIRating { get; set; } = true;
    public bool ShowStandingsDeltaIR { get; set; } = true;
    public bool ShowStandingsInterval { get; set; } = false;
    public bool ShowStandingsLastLap { get; set; } = true;
    public bool ShowStandingsPits { get; set; } = true;

    // Inputs — 100% modular (every block can be toggled off)
    public bool ShowInputsShiftBar { get; set; } = true;
    public bool ShowInputsGraph { get; set; } = true;
    public double InputsGraphSeconds { get; set; } = 3.5; // 1.0 .. 12.0 seconds
    public double InputsGraphWidth { get; set; } = 240.0; // 140 .. 460 px
    public bool ShowInputsPedalBars { get; set; } = true;
    public bool ShowInputsGearCluster { get; set; } = true;
    public bool ShowInputsSteering { get; set; } = true;
    public bool ShowInputsClutch { get; set; } = true;
    public bool ShowInputsElectronics { get; set; } = true;
    public bool ShowInputsDeltaBar { get; set; } = true;
    public bool ShowInputsCornerSpeed { get; set; } = true; // Racelab 4-corner min speed vs fastest

    public bool RadarAutoHideWhenClear { get; set; } = true;

    // Allowed monitors by DeviceName (empty = Primary screen only)
    public List<string> AllowedMonitorDevices { get; set; } = new();

    public Dictionary<string, WidgetLayout> Widgets { get; set; } = CreateDefaultWidgets();

    /// <summary>Playback / simulation speed multiplier for offline sources (0.25 .. 16).</summary>
    public double SimulationSpeed { get; set; } = 1.0;

    /// <summary>Settings file location. Overridable for tests.</summary>
    public static string SettingsPath { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ApexHUD", "settings.json");

    /// <summary>Set when the last <see cref="Load"/> found an unreadable file (it was backed up, defaults used).</summary>
    public static string? LastLoadProblem { get; private set; }

    /// <summary>Clamps every value into its valid range (protects against hand-edited or damaged files).</summary>
    public void Sanitize()
    {
        static double Fin(double v, double def) => double.IsFinite(v) ? v : def;
        GlobalScale = Math.Clamp(Fin(GlobalScale, 1.0), 0.6, 2.5);
        HudFontScale = Math.Clamp(Fin(HudFontScale, 1.05), 0.75, 1.4);
        BackgroundOpacity = Math.Clamp(Fin(BackgroundOpacity, 0.82), 0.0, 1.0);
        FuelSafetyMarginLaps = Math.Clamp(Fin(FuelSafetyMarginLaps, 0.5), 0.0, 5.0);
        SimulationSpeed = Math.Clamp(Fin(SimulationSpeed, 1.0), 0.25, 16.0);
        RelativeCarsEachSide = Math.Clamp(RelativeCarsEachSide, 1, 6);
        StandingsMaxRows = Math.Clamp(StandingsMaxRows, 4, 40);
        if (FuelCalcMode is not ("Avg" or "Last" or "Max")) FuelCalcMode = "Avg";
        if (DemoSource is not ("Showcase" or "Scenario" or "Playback")) DemoSource = "Showcase";
        DemoScenario ??= "multiclass";
        PlaybackFile ??= "";
        // Only local .ahtel files: a settings file must not make the app open network (UNC) paths at start-up
        if (PlaybackFile.StartsWith(@"\\", StringComparison.Ordinal) || PlaybackFile.StartsWith("//", StringComparison.Ordinal)
            || (PlaybackFile.Length > 0 && !PlaybackFile.EndsWith(".ahtel", StringComparison.OrdinalIgnoreCase)))
            PlaybackFile = "";
        InputsGraphSeconds = Math.Clamp(Fin(InputsGraphSeconds, 3.5), 1.0, 12.0);
        InputsGraphWidth = Math.Clamp(Fin(InputsGraphWidth, 240.0), 140.0, 460.0);
        AllowedMonitorDevices ??= new List<string>();
        Widgets ??= CreateDefaultWidgets();
        foreach (var w in Widgets.Values)
        {
            if (w == null) continue;
            w.Left = Fin(w.Left, 60);
            w.Top = Fin(w.Top, 60);
            w.Scale = Math.Clamp(Fin(w.Scale, 1.0), 0.4, 3.0);
            w.Opacity = Math.Clamp(Fin(w.Opacity, 1.0), 0.25, 1.0);
            w.AnchorX = Math.Clamp(w.AnchorX, 0, 2);
            w.AnchorY = Math.Clamp(w.AnchorY, 0, 2);
            w.AnchorGapX = Math.Max(0, Fin(w.AnchorGapX, 0));
            w.AnchorGapY = Math.Max(0, Fin(w.AnchorGapY, 0));
        }
        foreach (var k in Widgets.Where(kv => kv.Value == null).Select(kv => kv.Key).ToList())
            Widgets.Remove(k);
    }

    private static double DefaultGlobalScale()
    {
        double screenH = System.Windows.SystemParameters.PrimaryScreenHeight;
        if (screenH >= 2000) return 1.35;
        if (screenH >= 1350) return 1.15;
        return 1.0;
    }

    public static Dictionary<string, WidgetLayout> CreateDefaultWidgets()
    {
        double screenW = System.Windows.SystemParameters.PrimaryScreenWidth;
        double screenH = System.Windows.SystemParameters.PrimaryScreenHeight;
        double gs = DefaultGlobalScale();

        return new Dictionary<string, WidgetLayout>
        {
            ["Relative"] = new()
            {
                Enabled = true,
                Left = Math.Max(24, screenW - 440 * gs - 28),
                Top = Math.Max(24, screenH - 290 * gs - 36),
                Scale = 1.0,
                Opacity = 1.0
            },
            ["Standings"] = new()
            {
                Enabled = true,
                Left = 24,
                Top = 28,
                Scale = 1.0,
                Opacity = 1.0
            },
            ["Inputs"] = new()
            {
                Enabled = true,
                HideWhenNotDriving = true,
                Left = Math.Max(24, (screenW - 480 * gs) / 2.0),
                Top = Math.Max(24, screenH - 180 * gs - 36),
                Scale = 1.0,
                Opacity = 1.0
            },
            ["Fuel"] = new()
            {
                Enabled = true,
                Left = 24,
                Top = Math.Max(24, screenH - 220 * gs - 36),
                Scale = 1.0,
                Opacity = 1.0
            },
            ["Radar"] = new()
            {
                Enabled = true,
                Left = Math.Max(24, (screenW - 185 * gs) / 2.0),
                Top = Math.Max(24, (screenH - 185 * gs) / 2.0 + 30),
                Scale = 1.0,
                Opacity = 1.0
            }
        };
    }

    public WidgetLayout GetWidget(string key)
    {
        if (!Widgets.TryGetValue(key, out var layout))
        {
            var defaults = CreateDefaultWidgets();
            layout = defaults.TryGetValue(key, out var def) ? def : new WidgetLayout { Left = 60, Top = 60 };
            Widgets[key] = layout;
        }
        return layout;
    }

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                string json = File.ReadAllText(SettingsPath);
                var loaded = JsonSerializer.Deserialize<AppSettings>(json);
                if (loaded != null)
                {
                    if (string.IsNullOrWhiteSpace(loaded.UiSkin)) loaded.UiSkin = "IRacingNative";
                    if (loaded.GlobalScale < 0.6) loaded.GlobalScale = DefaultGlobalScale();
                    if (loaded.HudFontScale < 0.75 || loaded.HudFontScale > 1.4) loaded.HudFontScale = 1.05;
                    if (loaded.BackgroundOpacity <= 0.0 && !json.Contains("BackgroundOpacity"))
                        loaded.BackgroundOpacity = 0.62;
                    if (!json.Contains("ShowOnlyWhenIRacingFocused")) loaded.ShowOnlyWhenIRacingFocused = true;
                    if (!json.Contains("AutoCheckUpdates")) loaded.AutoCheckUpdates = true;
                    if (!json.Contains("ShowCarBrandIcons")) loaded.ShowCarBrandIcons = true;
                    if (!json.Contains("ShowRelativeHeader")) loaded.ShowRelativeHeader = true;
                    if (!json.Contains("ShowRelativeCarNumber")) loaded.ShowRelativeCarNumber = true;
                    if (!json.Contains("ShowRelativePaceDelta")) loaded.ShowRelativePaceDelta = true;
                    if (!json.Contains("ShowStandingsHeader")) loaded.ShowStandingsHeader = true;
                    if (!json.Contains("HideStandingsDuringQualify")) loaded.HideStandingsDuringQualify = true;
                    if (!json.Contains("ShowStandingsCarNumber")) loaded.ShowStandingsCarNumber = true;
                    if (!json.Contains("ShowStandingsIRating")) loaded.ShowStandingsIRating = true;
                    if (!json.Contains("ShowStandingsPosDelta")) loaded.ShowStandingsPosDelta = true;
                    if (!json.Contains("ShowStandingsTireCompound")) loaded.ShowStandingsTireCompound = true;
                    if (!json.Contains("ShowInputsGraph")) loaded.ShowInputsGraph = true;
                    if (!json.Contains("ShowInputsPedalBars")) loaded.ShowInputsPedalBars = true;
                    if (!json.Contains("ShowInputsGearCluster")) loaded.ShowInputsGearCluster = true;
                    if (!json.Contains("ShowInputsElectronics")) loaded.ShowInputsElectronics = true;
                    if (!json.Contains("ShowInputsDeltaBar")) loaded.ShowInputsDeltaBar = true;
                    if (!json.Contains("ShowInputsCornerSpeed")) loaded.ShowInputsCornerSpeed = true;
                    if (string.IsNullOrWhiteSpace(loaded.UiFontFamily)) loaded.UiFontFamily = DefaultUiFont;
                    if (string.IsNullOrWhiteSpace(loaded.MonoFontFamily)) loaded.MonoFontFamily = DefaultMonoFont;

                    // One-time move to the Lab redesign: old default fonts (Segoe + Cascadia) -> Bahnschrift.
                    if (!json.Contains("DesignVersion") || loaded.DesignVersion < CurrentDesignVersion)
                    {
                        if (loaded.UiFontFamily == "Segoe UI Variable Text") loaded.UiFontFamily = DefaultUiFont;
                        if (loaded.MonoFontFamily == "Cascadia Mono") loaded.MonoFontFamily = DefaultMonoFont;
                        loaded.DesignVersion = CurrentDesignVersion;
                    }
                    if (string.IsNullOrWhiteSpace(loaded.FuelCalcMode)) loaded.FuelCalcMode = "Avg";
                    if (loaded.StandingsMaxRows < 4) loaded.StandingsMaxRows = 10;
                    if (loaded.RelativeCarsEachSide < 1) loaded.RelativeCarsEachSide = 4;
                    if (loaded.InputsGraphSeconds < 1.0 || loaded.InputsGraphSeconds > 12.0) loaded.InputsGraphSeconds = 3.5;
                    if (loaded.InputsGraphWidth < 140.0 || loaded.InputsGraphWidth > 460.0) loaded.InputsGraphWidth = 240.0;

                    loaded.Widgets ??= new Dictionary<string, WidgetLayout>();
                    var defaults = CreateDefaultWidgets();
                    foreach (var kv in defaults)
                    {
                        if (!loaded.Widgets.TryGetValue(kv.Key, out var existing) || existing == null)
                            loaded.Widgets[kv.Key] = kv.Value;
                    }
                    if (!json.Contains("HideWhenNotDriving") && loaded.Widgets.TryGetValue("Inputs", out var inpLayout))
                        inpLayout.HideWhenNotDriving = true;
                    loaded.Sanitize();
                    LastLoadProblem = null;
                    return loaded;
                }
                BackupUnreadable("file contained JSON null");
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException or InvalidOperationException)
        {
            // Never silently overwrite a damaged file: keep a copy for the user, then start from defaults
            BackupUnreadable(ex.Message);
        }
        var fresh = new AppSettings();
        fresh.Sanitize();
        return fresh;
    }

    private static void BackupUnreadable(string reason)
    {
        LastLoadProblem = reason;
        try
        {
            string backup = Path.Combine(Path.GetDirectoryName(SettingsPath)!, $"settings.corrupt-{DateTime.Now:yyyyMMdd-HHmmss}.json");
            File.Copy(SettingsPath, backup, overwrite: true);
            ApexHUD.Core.Diagnostics.Log.Error("Settings", $"settings.json unreadable ({reason}); backed up to {backup}, defaults loaded");
        }
        catch (Exception ex)
        {
            ApexHUD.Core.Diagnostics.Log.Error("Settings", $"settings.json unreadable ({reason}) and backup failed", ex);
        }
    }

    public void Save()
    {
        try
        {
            string? dir = Path.GetDirectoryName(SettingsPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            string json = JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
            // Atomic write: a crash mid-save must never leave truncated JSON (Load() would reset every layout)
            string tmp = SettingsPath + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, SettingsPath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ApexHUD.Core.Diagnostics.Log.Warn("Settings", "Saving settings failed: " + ex.Message);
        }
    }
}
