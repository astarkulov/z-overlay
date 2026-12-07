using System.IO;
using System.Text.Json.Nodes;
using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.Settings;
using ApexHUD.Windows.RaceControl.Shell;
using Xunit;

namespace ApexHUD.Tests.RaceControl.Integration;

/// <summary>
/// INT-01: the <c>RaceControl</c> section of the settings (04 §10, 05 §10, AC-M-21). Synthetic settings files of schemas
/// 1–3 in a temp folder of the test (never %AppData%). Expected values are the literals of the 04 §10 table: HistoryRecording
/// Off, RetentionMaxRaces 20 (1…200), RetentionMaxGb 2 (0.5…50), OpenOnRaceStart no, FollowCamera no, ExportAnonymize yes,
/// Window — none saved, Workspace Strategist, built-in column presets, Density Comfortable, UiScale 100 (80…200 step 10),
/// CollapsedPanels and UserColumns empty. Slot keys and column IDs are those of 10 §2 / 10 §5.
/// </summary>
public class SettingsMigrationV4Tests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ApexHUD.Tests", "int01-settings-" + Guid.NewGuid().ToString("N"));
    private string PathJson => Path.Combine(_dir, "settings.json");

    public SettingsMigrationV4Tests()
    {
        ApexHUD.Core.Diagnostics.Log.FilePath = null;
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private AppSettings LoadFile(string json)
    {
        File.WriteAllText(PathJson, json);
        var r = SettingsPersistence.Load(PathJson);
        Assert.Null(r.Problem);
        return r.Settings;
    }

    private static void AssertDefaults(RaceControlSettings rc)
    {
        Assert.Equal("Off", rc.HistoryRecording);
        Assert.Equal(HistoryRecordingMode.Off, rc.HistoryRecordingMode);
        Assert.Equal(20, rc.RetentionMaxRaces);
        Assert.Equal(2.0, rc.RetentionMaxGb);
        Assert.False(rc.OpenOnRaceStart);
        Assert.False(rc.FollowCamera);
        Assert.True(rc.ExportAnonymize);
        Assert.Null(rc.Window);
        Assert.Equal("Strategist", rc.Workspace);
        Assert.Empty(rc.ColumnPresets);
        Assert.Equal("Comfortable", rc.Density);
        Assert.Equal(100, rc.UiScale);
        Assert.Empty(rc.CollapsedPanels);
        Assert.Empty(rc.UserColumns);
    }

    public static IEnumerable<object[]> OldSchemas() =>
    [
        // v1: no SchemaVersion at all (≤ v1.3.0)
        ["{\"RelativeCarsEachSide\": 5, \"Widgets\": {\"Relative\": {\"Enabled\": true, \"Left\": 321, \"Top\": 45}}}"],
        ["{\"SchemaVersion\": 2, \"RelativeCarsEachSide\": 5, \"Widgets\": {\"Relative\": {\"Enabled\": true, \"Left\": 321, \"Top\": 45}}}"],
        ["{\"SchemaVersion\": 3, \"RelativeCarsEachSide\": 5, \"Widgets\": {\"Relative\": {\"Enabled\": true, \"Left\": 321, \"Top\": 45}}," +
         "\"Profiles\": [], \"ActiveProfile\": \"Default\"}"],
    ];

    [Theory]
    [MemberData(nameof(OldSchemas))]
    public void An_old_file_gets_the_RaceControl_defaults_and_keeps_every_user_value(string json)
    {
        var s = LoadFile(json);
        AssertDefaults(s.RaceControl);
        // Only defaults were added: the user's own values of phase 2 are untouched
        Assert.Equal(5, s.RelativeCarsEachSide);
        Assert.Equal(321, s.GetWidget("Relative").Left);
        Assert.Equal(45, s.GetWidget("Relative").Top);
        Assert.Equal("", s.Hotkeys["OpenRaceControl"]); // the new hotkey comes unbound
    }

    [Fact]
    public void A_file_with_a_RaceControl_section_keeps_the_users_values()
    {
        const string json = "{\"SchemaVersion\": 3, \"RaceControl\": {" +
                            "\"HistoryRecording\": \"LiveRaces\", \"RetentionMaxRaces\": 50, \"RetentionMaxGb\": 10.5," +
                            "\"OpenOnRaceStart\": true, \"FollowCamera\": true, \"ExportAnonymize\": false," +
                            "\"Window\": {\"DeviceName\": \"\\\\\\\\.\\\\DISPLAY2\", \"Left\": 100, \"Top\": 50, \"Width\": 1600, \"Height\": 900, \"Maximized\": false, \"Fullscreen\": true}," +
                            "\"Workspace\": \"PitWall\", \"ColumnPresets\": {\"strategist.timing\": \"Pits\"}," +
                            "\"Density\": \"Large\", \"UiScale\": 150," +
                            "\"CollapsedPanels\": [\"strategist.team\", \"engineer.alerts\"], \"UserColumns\": [\"LT-01\", \"LT-07\", \"LT-12\"]}}";
        var rc = LoadFile(json).RaceControl;

        Assert.Equal(HistoryRecordingMode.LiveRaces, rc.HistoryRecordingMode);
        Assert.Equal(50, rc.RetentionMaxRaces);
        Assert.Equal(10.5, rc.RetentionMaxGb);
        Assert.True(rc.OpenOnRaceStart);
        Assert.True(rc.FollowCamera);
        Assert.False(rc.ExportAnonymize);
        Assert.NotNull(rc.Window);
        Assert.Equal(@"\\.\DISPLAY2", rc.Window!.DeviceName);
        Assert.Equal((100.0, 50.0, 1600.0, 900.0), (rc.Window.Left, rc.Window.Top, rc.Window.Width, rc.Window.Height));
        Assert.False(rc.Window.Maximized);
        Assert.True(rc.Window.Fullscreen);
        Assert.Equal(WorkspaceId.PitWall, rc.WorkspaceId);
        Assert.Equal("Pits", rc.ColumnPresets["strategist.timing"]);
        Assert.Equal(DensityMode.Large, rc.DensityMode);
        Assert.Equal(150, rc.UiScale);
        Assert.Equal(new[] { "strategist.team", "engineer.alerts" }, rc.CollapsedPanels);
        Assert.Equal(new[] { "LT-01", "LT-07", "LT-12" }, rc.UserColumns);

        // The shell the window opens with
        var shell = rc.CreateShell();
        Assert.Equal(WorkspaceId.PitWall, shell.ActiveWorkspace);
        Assert.Equal(DensityMode.Large, shell.Density);
        Assert.Equal(150, shell.UiScalePercent);
    }

    [Fact]
    public void Saved_and_loaded_again_the_section_is_the_same()
    {
        var s = LoadFile("{\"SchemaVersion\": 3}");
        s.RaceControl.Density = "Compact";
        s.RaceControl.UiScale = 120;
        s.RaceControl.CollapsedPanels = ["strategist.stints"];
        s.RaceControl.UserColumns = ["LT-02", "LT-11"];
        s.RaceControl.Window = new RaceControlWindowSettings { DeviceName = "MON-A", Left = 10, Top = 20, Width = 1200, Height = 700, Maximized = true };
        string json = SettingsPersistence.Serialize(s);
        Assert.NotNull(JsonNode.Parse(json)!["RaceControl"]);

        var rc = LoadFile(json).RaceControl;
        Assert.Equal("Compact", rc.Density);
        Assert.Equal(120, rc.UiScale);
        Assert.Equal(new[] { "strategist.stints" }, rc.CollapsedPanels);
        Assert.Equal(new[] { "LT-02", "LT-11" }, rc.UserColumns);
        Assert.Equal("MON-A", rc.Window!.DeviceName);
        Assert.True(rc.Window.Maximized);
        Assert.Equal("Off", rc.HistoryRecording); // never switched on by a round trip
    }

    [Theory]
    [InlineData(50, 80)]    // below the range
    [InlineData(79, 80)]
    [InlineData(80, 80)]
    [InlineData(134, 130)]  // to the step of 10
    [InlineData(135, 140)]
    [InlineData(200, 200)]
    [InlineData(250, 200)]  // above the range
    public void Sanitize_clamps_UiScale_to_80_200_in_steps_of_10(int stored, int expected)
    {
        var rc = LoadFile("{\"SchemaVersion\": 3, \"RaceControl\": {\"UiScale\": " + stored + "}}").RaceControl;
        Assert.Equal(expected, rc.UiScale);
    }

    [Fact]
    public void Sanitize_clamps_the_ranges_and_drops_unknown_values()
    {
        const string json = "{\"SchemaVersion\": 3, \"RaceControl\": {" +
                            "\"HistoryRecording\": \"Everything\", \"RetentionMaxRaces\": 0, \"RetentionMaxGb\": 0.1," +
                            "\"Workspace\": \"Cockpit\", \"Density\": \"Huge\"," +
                            "\"ColumnPresets\": {\"strategist.timing\": \"Secret\", \"nowhere.slot\": \"Full\", \"timing.full\": \"Full\"}," +
                            "\"CollapsedPanels\": [\"strategist.strategy\", \"strategist.team\", \"strategist.team\", \"nowhere.slot\", \"\"]," +
                            "\"UserColumns\": [\"LT-12\", \"LT-99\", \"LT-12\", \"LT-01\"]," +
                            "\"Window\": {\"Left\": 99999, \"Top\": -99999, \"Width\": -5, \"Height\": 800, \"DeviceName\": \"\"}}}";
        var rc = LoadFile(json).RaceControl;

        Assert.Equal("Off", rc.HistoryRecording);         // unknown mode → Off (never on without consent)
        Assert.Equal(1, rc.RetentionMaxRaces);            // 1…200
        Assert.Equal(0.5, rc.RetentionMaxGb);             // 0.5…50
        Assert.Equal("Strategist", rc.Workspace);
        Assert.Equal("Comfortable", rc.Density);
        Assert.Equal(new Dictionary<string, string> { ["timing.full"] = "Full" }, rc.ColumnPresets);
        Assert.Equal(new[] { "strategist.team" }, rc.CollapsedPanels); // S-03 never collapses (10 §12)
        Assert.Equal(new[] { "LT-12", "LT-01" }, rc.UserColumns);      // known IDs, each once, order kept
        Assert.Equal(50000, rc.Window!.Left);
        Assert.Equal(-50000, rc.Window.Top);
        Assert.Equal(0, rc.Window.Width);
        Assert.Equal(800, rc.Window.Height);
        Assert.Null(rc.Window.DeviceName);

        var high = LoadFile("{\"SchemaVersion\": 3, \"RaceControl\": {\"RetentionMaxRaces\": 500, \"RetentionMaxGb\": 100}}").RaceControl;
        Assert.Equal(200, high.RetentionMaxRaces);
        Assert.Equal(50.0, high.RetentionMaxGb);

        var nan = new RaceControlSettings { RetentionMaxGb = double.NaN };
        nan.Sanitize();
        Assert.Equal(2.0, nan.RetentionMaxGb);
    }

    [Fact]
    public void ResetToDefault_never_touches_the_window_placement()
    {
        var s = LoadFile("{\"SchemaVersion\": 3}");
        var placement = new RaceControlWindowSettings { DeviceName = "MON-B", Left = 5, Top = 6, Width = 1000, Height = 600, Fullscreen = true };
        s.RaceControl.Window = placement;
        s.RaceControl.UiScale = 170;
        s.RaceControl.Density = "Large";
        s.RaceControl.HistoryRecording = "LiveRaces";

        // One field
        Assert.True(s.ResetToDefault("RaceControl.UiScale"));
        Assert.Equal(100, s.RaceControl.UiScale);
        Assert.Equal("Large", s.RaceControl.Density);
        Assert.False(s.ResetToDefault("RaceControl.Window"));
        Assert.Same(placement, s.RaceControl.Window);
        Assert.False(s.ResetToDefault("RaceControl.NoSuchField"));

        // The whole section: every field back to 04 §10, the placement kept
        Assert.True(s.ResetToDefault("RaceControl"));
        Assert.Equal("Comfortable", s.RaceControl.Density);
        Assert.Equal("Off", s.RaceControl.HistoryRecording);
        Assert.NotNull(s.RaceControl.Window);
        Assert.Equal("MON-B", s.RaceControl.Window!.DeviceName);
        Assert.Equal((5.0, 6.0, 1000.0, 600.0), (s.RaceControl.Window.Left, s.RaceControl.Window.Top, s.RaceControl.Window.Width, s.RaceControl.Window.Height));
        Assert.True(s.RaceControl.Window.Fullscreen);
    }

    [Fact]
    public void A_damaged_RaceControl_section_costs_only_that_section()
    {
        const string json = "{\"SchemaVersion\": 3, \"RelativeCarsEachSide\": 6, \"RaceControl\": {\"UiScale\": \"big\", \"CollapsedPanels\": 7}}";
        var s = LoadFile(json); // no Problem: the file is readable
        Assert.Equal(6, s.RelativeCarsEachSide);
        AssertDefaults(s.RaceControl);

        var nullSection = LoadFile("{\"SchemaVersion\": 3, \"RaceControl\": null}");
        AssertDefaults(nullSection.RaceControl);
    }

    [Fact]
    public void Shell_state_is_captured_on_close_and_restored()
    {
        var rc = new RaceControlSettings();
        var shell = new ShellViewModel(WorkspaceId.Engineer, DensityMode.Compact, 90, ["engineer.alerts"]);
        rc.CaptureShell(shell);
        Assert.Equal("Engineer", rc.Workspace);
        Assert.Equal("Compact", rc.Density);
        Assert.Equal(90, rc.UiScale);
        Assert.Equal(new[] { "engineer.alerts" }, rc.CollapsedPanels);

        var again = rc.CreateShell();
        Assert.Equal(WorkspaceId.Engineer, again.ActiveWorkspace);
        Assert.Equal(DensityMode.Compact, again.Density);
        Assert.Equal(90, again.UiScalePercent);
        Assert.Contains("engineer.alerts", again.CollapsedPanels);
    }

    [Fact]
    public void The_file_is_written_as_schema_4()
    {
        var s = LoadFile("{\"SchemaVersion\": 3}");
        Assert.Equal(4, s.SchemaVersion);
        Assert.Equal(4, (int)JsonNode.Parse(SettingsPersistence.Serialize(s))!["SchemaVersion"]!);
    }

    // ------------------------------------------------------------------ DL-047: the user's settings survive 1, 2, 3 → 4

    /// <summary>
    /// Every kind of phase 2 user setting with non-default values: widgets (visibility, position, scale, opacity, anchors),
    /// hotkeys (one rebound, one unbound, one on F13), fuel (reserve, mode, refuel flow, timed-race rule), units, appearance,
    /// Relative / Standings / Inputs / track map options, monitors, recording, the data source. Fonts are not the old
    /// defaults of v1.3 and Inputs has the HideWhenNotDriving key, so the v1 → v2 step has nothing to rewrite (its own
    /// rules are covered by the phase 2 tests). The monitor name, car id and file path are synthetic.
    /// </summary>
    private const string UserBody = """
        "DesignVersion": 2,
        "DemoMode": true, "Locked": true, "AutoHideOutOfSim": true, "ShowOnlyWhenIRacingFocused": false, "AutoCheckUpdates": false,
        "DemoSource": "Playback", "DemoScenario": "multiclass", "PlaybackFile": "C:\\Synthetic\\stint.ahtel", "PlaybackLoop": false,
        "RecordLiveTelemetry": true, "RecordingFolderLimitGb": 20,
        "UiSkin": "ApexCarbon", "GlobalScale": 1.25, "HudFontScale": 0.9, "BackgroundOpacity": 0.6, "ThemePreset": "ApexCarbon",
        "UiFontFamily": "Consolas", "MonoFontFamily": "Verdana",
        "UseImperialUnits": true, "FuelSafetyMarginLaps": 1.5, "FuelCalcMode": "Max", "FuelRefuelRateLps": 2.5, "FuelTimedRaceExtraLap": true,
        "ShowCarBrandIcons": false, "RelativeCarsEachSide": 6, "ShowRelativeHeader": false, "ShowRelativeIRating": false,
        "StandingsMaxRows": 18, "ShowStandingsInterval": true, "StandingsOnlyMyClass": true, "StandingsAnimations": false,
        "ShowInputsGraph": false, "InputsGraphSeconds": 6.5, "InputsGraphWidth": 300, "ShowInputsClutch": false,
        "RadarAutoHideWhenClear": false, "TrackMapRotation": 90, "TrackMapNorthUp": true,
        "AllowedMonitorDevices": ["MON-SYNTH-2"],
        "AutoSwitchProfiles": false, "SimulationSpeed": 2,
        "Hotkeys": {"ToggleLock": "Ctrl+Alt+K", "ToggleOverlays": "", "OpenHub": "Ctrl+Shift+F9", "ToggleFuel": "F13"},
        "Widgets": {
          "Relative": {"Enabled": true, "Left": 1500, "Top": 800, "Scale": 1.2, "Opacity": 0.85,
                       "AnchorX": 2, "AnchorY": 2, "AnchorGapX": 28, "AnchorGapY": 36, "AnchorSet": true},
          "Inputs": {"Enabled": false, "HideWhenNotDriving": false, "Left": 700, "Top": 950, "Scale": 0.8, "Opacity": 0.7},
          "Fuel": {"Enabled": true, "Left": 24, "Top": 600, "Scale": 0.9, "Opacity": 0.75},
          "TrackMap": {"Enabled": true, "Left": 2000, "Top": 100, "Scale": 1.5, "Opacity": 0.95}
        }
        """;

    /// <summary>Schema 3: the layout profiles — the live one and a second one with automatic-switch rules.</summary>
    private const string UserProfiles = """
        "ActiveProfile": "Default",
        "Profiles": [
          {"Name": "Default", "Preset": "",
           "Widgets": {"Relative": {"Enabled": true, "Left": 1500, "Top": 800, "Scale": 1.2, "Opacity": 0.85}},
           "Options": {"RelativeCarsEachSide": "6", "StandingsMaxRows": "18", "InputsGraphSeconds": "6.5"},
           "Cars": [], "Sessions": []},
          {"Name": "Endurance", "Preset": "GT3 Endurance",
           "Widgets": {"Fuel": {"Enabled": true, "Left": 40, "Top": 500, "Scale": 1.1, "Opacity": 0.9}},
           "Options": {"StandingsMaxRows": "14", "ShowStandingsInterval": "true"},
           "Cars": ["synthcar_gt3"], "Sessions": ["Race"]}
        ]
        """;

    public static IEnumerable<object[]> UserFiles() =>
    [
        [1, "{" + UserBody + "}"],                                          // ≤ v1.3.0: no SchemaVersion
        [2, "{\"SchemaVersion\": 2," + UserBody + "}"],
        [3, "{\"SchemaVersion\": 3," + UserBody + "," + UserProfiles + "}"],
    ];

    /// <summary>The values of <see cref="UserBody"/>, literally: nothing of the user is rewritten or lost.</summary>
    private static void AssertUserValues(AppSettings s)
    {
        Assert.True(s.DemoMode);
        Assert.True(s.Locked);
        Assert.True(s.AutoHideOutOfSim);
        Assert.False(s.ShowOnlyWhenIRacingFocused);
        Assert.False(s.AutoCheckUpdates);
        Assert.Equal("Playback", s.DemoSource);
        Assert.Equal("multiclass", s.DemoScenario);
        Assert.Equal(@"C:\Synthetic\stint.ahtel", s.PlaybackFile);
        Assert.False(s.PlaybackLoop);
        Assert.True(s.RecordLiveTelemetry);
        Assert.Equal(20, s.RecordingFolderLimitGb);
        Assert.Equal("ApexCarbon", s.UiSkin);
        Assert.Equal(1.25, s.GlobalScale);
        Assert.Equal(0.9, s.HudFontScale);
        Assert.Equal(0.6, s.BackgroundOpacity);
        Assert.Equal("ApexCarbon", s.ThemePreset);
        Assert.Equal("Consolas", s.UiFontFamily);
        Assert.Equal("Verdana", s.MonoFontFamily);
        Assert.Equal(2, s.DesignVersion);

        // Fuel
        Assert.True(s.UseImperialUnits);
        Assert.Equal(1.5, s.FuelSafetyMarginLaps);
        Assert.Equal("Max", s.FuelCalcMode);
        Assert.Equal(2.5f, s.FuelRefuelRateLps);
        Assert.True(s.FuelTimedRaceExtraLap);

        // Widget options
        Assert.False(s.ShowCarBrandIcons);
        Assert.Equal(6, s.RelativeCarsEachSide);
        Assert.False(s.ShowRelativeHeader);
        Assert.False(s.ShowRelativeIRating);
        Assert.Equal(18, s.StandingsMaxRows);
        Assert.True(s.ShowStandingsInterval);
        Assert.True(s.StandingsOnlyMyClass);
        Assert.False(s.StandingsAnimations);
        Assert.False(s.ShowInputsGraph);
        Assert.Equal(6.5, s.InputsGraphSeconds);
        Assert.Equal(300.0, s.InputsGraphWidth);
        Assert.False(s.ShowInputsClutch);
        Assert.False(s.RadarAutoHideWhenClear);
        Assert.Equal(90, s.TrackMapRotation);
        Assert.True(s.TrackMapNorthUp);
        Assert.Equal(new[] { "MON-SYNTH-2" }, s.AllowedMonitorDevices);
        Assert.False(s.AutoSwitchProfiles);
        Assert.Equal(2.0, s.SimulationSpeed);

        // Hotkeys: rebound, unbound by the user, F13; the new action comes unbound
        Assert.Equal("Ctrl+Alt+K", s.Hotkeys["ToggleLock"]);
        Assert.Equal("", s.Hotkeys["ToggleOverlays"]);
        Assert.Equal("Ctrl+Shift+F9", s.Hotkeys["OpenHub"]);
        Assert.Equal("F13", s.Hotkeys["ToggleFuel"]);
        Assert.Equal("", s.Hotkeys["OpenRaceControl"]);

        // Widgets: visibility, position, size, opacity, anchors
        var rel = s.Widgets["Relative"];
        Assert.True(rel.Enabled);
        Assert.Equal((1500.0, 800.0, 1.2, 0.85), (rel.Left, rel.Top, rel.Scale, rel.Opacity));
        Assert.Equal((2, 2, 28.0, 36.0, true), (rel.AnchorX, rel.AnchorY, rel.AnchorGapX, rel.AnchorGapY, rel.AnchorSet));
        var inputs = s.Widgets["Inputs"];
        Assert.False(inputs.Enabled);
        Assert.False(inputs.HideWhenNotDriving);
        Assert.Equal((700.0, 950.0, 0.8, 0.7), (inputs.Left, inputs.Top, inputs.Scale, inputs.Opacity));
        var fuel = s.Widgets["Fuel"];
        Assert.True(fuel.Enabled);
        Assert.Equal((24.0, 600.0, 0.9, 0.75), (fuel.Left, fuel.Top, fuel.Scale, fuel.Opacity));
        var map = s.Widgets["TrackMap"];
        Assert.True(map.Enabled);
        Assert.Equal((2000.0, 100.0, 1.5, 0.95), (map.Left, map.Top, map.Scale, map.Opacity));
    }

    /// <summary>The layout profiles: v1/v2 get one "Default" holding the live layout; v3 keeps both of its profiles.</summary>
    private static void AssertProfiles(AppSettings s, int schema)
    {
        Assert.Equal("Default", s.ActiveProfile);
        var def = s.Profiles[0];
        Assert.Equal("Default", def.Name);
        Assert.Equal(1500, def.Widgets["Relative"].Left);
        Assert.Equal(800, def.Widgets["Relative"].Top);
        Assert.Equal(1.2, def.Widgets["Relative"].Scale);
        Assert.Equal("6", def.Options["RelativeCarsEachSide"]);
        Assert.Equal("18", def.Options["StandingsMaxRows"]);
        Assert.Equal("6.5", def.Options["InputsGraphSeconds"]);
        Assert.Equal("", def.Preset);  // the live profile has no preset and no automatic-switch rules
        Assert.Empty(def.Cars);
        Assert.Empty(def.Sessions);
        if (schema < 3)
        {
            Assert.Single(s.Profiles);
            return;
        }
        Assert.Equal(2, s.Profiles.Count);
        var endurance = s.Profiles[1];
        Assert.Equal("Endurance", endurance.Name);
        Assert.Equal("GT3 Endurance", endurance.Preset);
        Assert.Equal((40.0, 500.0, 1.1, 0.9), (endurance.Widgets["Fuel"].Left, endurance.Widgets["Fuel"].Top,
            endurance.Widgets["Fuel"].Scale, endurance.Widgets["Fuel"].Opacity));
        Assert.Equal("14", endurance.Options["StandingsMaxRows"]);
        Assert.Equal("true", endurance.Options["ShowStandingsInterval"]);
        Assert.Equal(new[] { "synthcar_gt3" }, endurance.Cars);
        Assert.Equal(new[] { "Race" }, endurance.Sessions);
    }

    [Theory]
    [MemberData(nameof(UserFiles))]
    public void Every_existing_user_setting_survives_the_migration_to_schema_4_and_a_save(int schema, string json)
    {
        var s = LoadFile(json);
        Assert.Equal(4, s.SchemaVersion);
        AssertUserValues(s);
        AssertProfiles(s, schema);
        AssertDefaults(s.RaceControl); // the migration only added the Race Control defaults
        // The pre-migration copy of the user's file is kept as it was
        Assert.Equal(json, File.ReadAllText(Path.Combine(_dir, $"settings.v{schema}.backup.json")));

        // Written as schema 4 and read again: still every value of the user
        string saved = SettingsPersistence.Serialize(s);
        Assert.Equal(4, (int)JsonNode.Parse(saved)!["SchemaVersion"]!);
        var again = LoadFile(saved);
        Assert.Equal(4, again.SchemaVersion);
        AssertUserValues(again);
        AssertProfiles(again, schema);
        AssertDefaults(again.RaceControl);
    }
}
