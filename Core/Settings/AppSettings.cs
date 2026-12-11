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
    /// <summary>FILE PLAYBACK starts over at the end (otherwise it stops on the last frame).</summary>
    public bool PlaybackLoop { get; set; } = true;
    /// <summary>Record live iRacing telemetry to %AppData%\ApexHUD\recordings (opt-in).</summary>
    public bool RecordLiveTelemetry { get; set; }
    /// <summary>Recording stops when the recordings folder reaches this size; nothing is ever deleted automatically.</summary>
    public int RecordingFolderLimitGb { get; set; } = 5;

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
    /// <summary>Refuel flow of the user's car, L/s; 0 = automatic (measured in real pit stops, else no fill time).</summary>
    public float FuelRefuelRateLps { get; set; }
    /// <summary>Series rule: one more lap after the leader's first crossing past zero in timed races (iRacing default: no).</summary>
    public bool FuelTimedRaceExtraLap { get; set; }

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
    /// <summary>Multiclass: only the player's class (when the player has a car in the session).</summary>
    public bool StandingsOnlyMyClass { get; set; }
    /// <summary>Rows slide and flash when positions change or a class-best lap is set.</summary>
    public bool StandingsAnimations { get; set; } = true;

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
    public bool ShowInputsCornerSpeed { get; set; } = true; // last 4 corners: own minimum speed vs own reference lap

    public bool RadarAutoHideWhenClear { get; set; } = true;

    // Track map
    /// <summary>Quarter turns applied to the map: 0, 90, 180 or 270 degrees clockwise.</summary>
    public int TrackMapRotation { get; set; }
    /// <summary>True: geographic north up. False: the track's long axis follows the widget's long side.</summary>
    public bool TrackMapNorthUp { get; set; }

    // Allowed monitors by DeviceName (empty = Primary screen only)
    public List<string> AllowedMonitorDevices { get; set; } = new();

    public Dictionary<string, WidgetLayout> Widgets { get; set; } = CreateDefaultWidgets();

    // Layout profiles (see LayoutProfiles): Widgets and the option properties above are the active profile's live
    // state; the list holds every profile (the active one refreshed before each save)
    public List<LayoutProfile> Profiles { get; set; } = new();
    public string ActiveProfile { get; set; } = "";
    /// <summary>Switch to a profile whose car / session rules match when the car or the session kind changes.</summary>
    public bool AutoSwitchProfiles { get; set; } = true;

    /// <summary>Global hotkeys: HotkeyAction name → "Ctrl+Shift+L" ("" = none). See HotkeyMap.</summary>
    public Dictionary<string, string> Hotkeys { get; set; } = ApexHUD.Core.Input.HotkeyMap.Normalize(null);

    /// <summary>Playback / simulation speed multiplier for offline sources (0.25 .. 16).</summary>
    public double SimulationSpeed { get; set; } = 1.0;

    /// <summary>
    /// Race Control (04 §10, 05 §10). A file without this section gets the defaults of 04 §10: nothing of the user's is
    /// rewritten. Not part of the layout profiles.
    /// </summary>
    public RaceControlSettings RaceControl { get; set; } = new();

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
        FuelRefuelRateLps = float.IsFinite(FuelRefuelRateLps) && FuelRefuelRateLps >= 0.3f ? Math.Min(FuelRefuelRateLps, 15f) : 0f;
        SimulationSpeed = Math.Clamp(Fin(SimulationSpeed, 1.0), 0.25, 16.0);
        RecordingFolderLimitGb = Math.Clamp(RecordingFolderLimitGb, 1, 500);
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
        TrackMapRotation = ((TrackMapRotation % 360 + 360) % 360 + 45) / 90 % 4 * 90;
        AllowedMonitorDevices ??= new List<string>();
        Hotkeys = ApexHUD.Core.Input.HotkeyMap.Normalize(Hotkeys);
        Widgets ??= CreateDefaultWidgets();
        foreach (var w in Widgets.Values)
        {
            if (w == null) continue;
            // Far beyond any virtual screen (Windows coordinates stay within ±32k): a damaged or imported value must
            // not reach Window.Left / Top; ClampToMonitorBounds then brings the widget on screen
            w.Left = Math.Clamp(Fin(w.Left, 60), -50000, 50000);
            w.Top = Math.Clamp(Fin(w.Top, 60), -50000, 50000);
            w.Scale = Math.Clamp(Fin(w.Scale, 1.0), 0.4, 3.0);
            w.Opacity = Math.Clamp(Fin(w.Opacity, 1.0), 0.25, 1.0);
            w.AnchorX = Math.Clamp(w.AnchorX, 0, 2);
            w.AnchorY = Math.Clamp(w.AnchorY, 0, 2);
            w.AnchorGapX = Math.Max(0, Fin(w.AnchorGapX, 0));
            w.AnchorGapY = Math.Max(0, Fin(w.AnchorGapY, 0));
        }
        foreach (var k in Widgets.Where(kv => kv.Value == null).Select(kv => kv.Key).ToList())
            Widgets.Remove(k);
        RaceControl ??= new RaceControlSettings();
        RaceControl.Sanitize();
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
            },
            // New in Phase 2: off by default so existing layouts are not covered by a widget nobody placed
            ["TrackMap"] = new()
            {
                Enabled = false,
                Left = Math.Max(24, screenW - 250 * gs - 36),
                Top = Math.Max(24, screenH - 260 * gs - 36),
                Scale = 1.0,
                Opacity = 1.0
            },
            // Off by default, like TrackMap: existing layouts are not covered by a widget nobody placed
            ["FfbClip"] = new()
            {
                Enabled = false,
                HideWhenNotDriving = true,
                Left = Math.Max(24, (screenW - 480 * gs) / 2.0 - 200 * gs),
                Top = Math.Max(24, screenH - 110 * gs - 36),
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

    /// <summary>
    /// Settings schema. 1 = files written before the schema field existed (≤ v1.3.0); 2 = Phase 2; 3 = layout
    /// profiles; 4 = Race Control (<see cref="RaceControl"/>, 05 §10, DL-047: the step 3 → 4 only adds defaults).
    /// Migrations run on the JSON tree before deserialization (<see cref="SettingsPersistence"/>).
    /// </summary>
    public const int CurrentSchemaVersion = 4;
    public int SchemaVersion { get; set; } = CurrentSchemaVersion;

    /// <summary>Loads settings with migration, validation and recovery (see <see cref="SettingsPersistence.Load"/>).</summary>
    public static AppSettings Load()
    {
        var result = SettingsPersistence.Load(SettingsPath);
        LastLoadProblem = result.Problem;
        return result.Settings;
    }

    /// <summary>Synchronous atomic save (shutdown, tests). Interactive changes go through <see cref="SettingsSaver"/>.</summary>
    public void Save()
    {
        try
        {
            SettingsPersistence.WriteAtomic(SettingsPath, SettingsPersistence.Serialize(this));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ApexHUD.Core.Diagnostics.Log.Warn("Settings", "Saving settings failed: " + ex.Message);
        }
    }

    /// <summary>
    /// Restores one setting (by property name) to its default value. False if the name is unknown. Race Control: the whole
    /// section (<c>RaceControl</c>) or one field (<c>RaceControl.Density</c>); the saved window placement
    /// (<see cref="RaceControlSettings.Window"/>) is never reset (05 §10).
    /// </summary>
    public bool ResetToDefault(string propertyName)
    {
        if (propertyName is nameof(Widgets) or nameof(SchemaVersion) or nameof(Profiles) or nameof(ActiveProfile)) return false;
        if (propertyName == nameof(RaceControl))
        {
            RaceControl = (RaceControl ?? new RaceControlSettings()).DefaultsKeepingWindow();
            Sanitize();
            return true;
        }
        const string rcPrefix = nameof(RaceControl) + ".";
        if (propertyName.StartsWith(rcPrefix, StringComparison.Ordinal))
        {
            RaceControl ??= new RaceControlSettings();
            return RaceControl.ResetToDefault(propertyName[rcPrefix.Length..]);
        }
        var p = typeof(AppSettings).GetProperty(propertyName);
        if (p == null || !p.CanWrite || p.GetSetMethod() == null) return false;
        p.SetValue(this, p.GetValue(new AppSettings()));
        Sanitize();
        return true;
    }

    /// <summary>Restores one widget's position/size/visibility to the defaults.</summary>
    public void ResetWidget(string key)
    {
        var defaults = CreateDefaultWidgets();
        if (defaults.TryGetValue(key, out var def)) Widgets[key] = def;
        else Widgets.Remove(key);
    }
}
