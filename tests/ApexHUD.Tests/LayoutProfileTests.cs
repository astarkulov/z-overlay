using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using ApexHUD.Core.Settings;

namespace ApexHUD.Tests;

public class LayoutProfileTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "apexhud-profiles-" + Guid.NewGuid().ToString("N"));
    private string PathJson => Path.Combine(_dir, "settings.json");

    public LayoutProfileTests()
    {
        ApexHUD.Core.Diagnostics.Log.FilePath = null;
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private static AppSettings Fresh()
    {
        var s = new AppSettings();
        s.Sanitize();
        LayoutProfiles.EnsureProfiles(s);
        return s;
    }

    [Fact]
    public void A_schema_2_file_keeps_its_layout_as_the_Default_profile()
    {
        // A Phase-2 (schema 2) file: the user's own positions, scales and columns
        const string v2 = "{\"SchemaVersion\": 2, \"RelativeCarsEachSide\": 5, \"ShowStandingsIRating\": false, \"InputsGraphSeconds\": 7.5," +
                          "\"Widgets\": {\"Relative\": {\"Enabled\": true, \"Left\": 1234, \"Top\": 567, \"Scale\": 1.3, \"Opacity\": 0.9, \"AnchorSet\": true}," +
                          "\"Fuel\": {\"Enabled\": false, \"Left\": 10, \"Top\": 20}}}";
        File.WriteAllText(PathJson, v2);
        var s = SettingsPersistence.Load(PathJson).Settings;

        Assert.Equal(3, s.SchemaVersion);
        var def = Assert.Single(s.Profiles);
        Assert.Equal("Default", def.Name);
        Assert.Equal("Default", s.ActiveProfile);
        // The live layout is untouched…
        Assert.Equal(1234, s.GetWidget("Relative").Left);
        Assert.Equal(1.3, s.GetWidget("Relative").Scale, 6);
        Assert.False(s.GetWidget("Fuel").Enabled);
        Assert.Equal(5, s.RelativeCarsEachSide);
        // …and the profile holds the same values
        Assert.Equal(1234, def.Widgets["Relative"].Left);
        Assert.Equal(567, def.Widgets["Relative"].Top);
        Assert.False(def.Widgets["Fuel"].Enabled);
        Assert.Equal("5", def.Options["RelativeCarsEachSide"]);
        Assert.Equal("false", def.Options["ShowStandingsIRating"]);
        Assert.Equal("7.5", def.Options["InputsGraphSeconds"]);
        // A pre-migration copy is kept
        Assert.Equal(v2, File.ReadAllText(Path.Combine(_dir, "settings.v2.backup.json")));
    }

    [Fact]
    public void Switching_saves_the_live_edits_and_restores_them_on_the_way_back()
    {
        var s = Fresh();
        LayoutProfiles.Create(s, "Minimal", "Mini");
        s.GetWidget("Relative").Left = 777;          // edited in Default (live)
        s.StandingsMaxRows = 17;

        Assert.True(LayoutProfiles.Switch(s, "Mini"));
        Assert.Equal("Mini", s.ActiveProfile);
        Assert.False(s.GetWidget("Standings").Enabled); // Minimal: Relative + Radar only
        Assert.True(s.GetWidget("Radar").Enabled);
        Assert.Equal(3, s.RelativeCarsEachSide);
        Assert.False(s.ShowRelativeHeader);
        s.GetWidget("Radar").Top = 333;              // edited in Mini

        Assert.True(LayoutProfiles.Switch(s, "Default"));
        Assert.Equal(777, s.GetWidget("Relative").Left);
        Assert.Equal(17, s.StandingsMaxRows);
        Assert.True(s.GetWidget("Standings").Enabled);
        Assert.True(s.ShowRelativeHeader);

        Assert.True(LayoutProfiles.Switch(s, "mini")); // names are case-insensitive
        Assert.Equal(333, s.GetWidget("Radar").Top);
        Assert.False(LayoutProfiles.Switch(s, "nope"));
        Assert.Equal("Mini", s.ActiveProfile);
    }

    /// <summary>
    /// QA checklist item 31: a hundred switches between five profiles. Without edits every profile comes back exactly
    /// as it was (the whole settings file is compared); with an edit on each visit, every profile keeps the last edit
    /// made while it was active and nothing else changes. Expected values are worked out by hand below.
    /// </summary>
    [Fact]
    public void A_hundred_switches_keep_every_profile_exactly_and_keep_only_the_last_edit()
    {
        var s = Fresh();
        string[] names = { "Default", "GT3 Sprint", "Minimal", "Oval", "Full Telemetry" };
        foreach (var preset in names.Skip(1)) LayoutProfiles.Create(s, preset);
        var before = names.ToDictionary(n => n, n =>
        {
            Assert.True(LayoutProfiles.Switch(s, n));
            return SettingsPersistence.Serialize(s);
        });

        for (int i = 0; i < 100; i++) Assert.True(LayoutProfiles.Switch(s, names[(i * 3 + 1) % names.Length]));
        foreach (var n in names)
        {
            Assert.True(LayoutProfiles.Switch(s, n));
            Assert.Equal(before[n], SettingsPersistence.Serialize(s)); // byte for byte: no drift, no growth
        }

        // Visit i edits the profile it lands on: names[i % 5] gets Relative.Left = 1000 + i, StandingsMaxRows = 10 + i % 20
        for (int i = 0; i < 100; i++)
        {
            Assert.True(LayoutProfiles.Switch(s, names[i % names.Length]));
            s.GetWidget("Relative").Left = 1000 + i;
            s.StandingsMaxRows = 10 + i % 20;
        }
        Assert.Equal(names, s.Profiles.Select(p => p.Name));
        // Profile k was last active on visit 95 + k: Left 1095 + k, rows 10 + (95 + k) % 20 = 25 + k
        for (int k = 0; k < names.Length; k++)
        {
            Assert.True(LayoutProfiles.Switch(s, names[k]));
            Assert.Equal(1095 + k, s.GetWidget("Relative").Left);
            Assert.Equal(25 + k, s.StandingsMaxRows);
        }
        // Everything that was not edited is still what the preset made: Minimal and Oval keep their own widgets
        Assert.True(LayoutProfiles.Switch(s, "Minimal"));
        Assert.Equal(3, s.RelativeCarsEachSide);
        Assert.False(s.GetWidget("Standings").Enabled);
        Assert.True(LayoutProfiles.Switch(s, "Oval"));
        Assert.Equal(5, s.RelativeCarsEachSide);
        Assert.False(s.RadarAutoHideWhenClear);
    }

    /// <summary>
    /// A profile that lacks some widgets (imported from an older version, or written by hand) gives them their
    /// defaults: the previous profile's state of those widgets must not leak into it.
    /// </summary>
    [Fact]
    public void Widgets_a_profile_lacks_get_their_defaults_not_the_previous_profiles_state()
    {
        var s = Fresh();
        var partial = LayoutProfiles.Create(s, "Minimal", "Partial");
        Assert.True(partial.Widgets.Remove("TrackMap"));
        Assert.True(partial.Widgets.Remove("Fuel"));
        var defaults = AppSettings.CreateDefaultWidgets();

        var map = s.GetWidget("TrackMap");   // live state of Default
        map.Enabled = !defaults["TrackMap"].Enabled;
        map.Left = 4242;
        s.GetWidget("Fuel").Top = 4343;

        Assert.True(LayoutProfiles.Switch(s, "Partial"));
        Assert.Equal(defaults["TrackMap"].Enabled, s.GetWidget("TrackMap").Enabled);
        Assert.Equal(defaults["TrackMap"].Left, s.GetWidget("TrackMap").Left);
        Assert.Equal(defaults["Fuel"].Top, s.GetWidget("Fuel").Top);
        Assert.True(s.GetWidget("Radar").Enabled); // what the profile has is applied as usual

        Assert.True(LayoutProfiles.Switch(s, "Default")); // and Default still has its own edits
        Assert.Equal(4242, s.GetWidget("TrackMap").Left);
        Assert.Equal(4343, s.GetWidget("Fuel").Top);
    }

    [Fact]
    public void Profiles_survive_save_and_load_with_the_active_one_as_shown()
    {
        var s = Fresh();
        LayoutProfiles.Create(s, "GT3 Endurance");
        LayoutProfiles.Switch(s, "GT3 Endurance");
        s.GetWidget("Fuel").Left = 4321;   // live edit, not yet captured
        var gt3 = LayoutProfiles.Find(s, "GT3 Endurance")!;
        gt3.Cars.Add("porsche992rgt3");
        gt3.Sessions.Add("Race");
        SettingsPersistence.WriteAtomic(PathJson, SettingsPersistence.Serialize(s));

        var r = SettingsPersistence.Load(PathJson).Settings;
        Assert.Equal(new[] { "Default", "GT3 Endurance" }, r.Profiles.Select(p => p.Name));
        Assert.Equal("GT3 Endurance", r.ActiveProfile);
        Assert.Equal(4321, r.GetWidget("Fuel").Left);
        Assert.Equal(4321, LayoutProfiles.Find(r, "GT3 Endurance")!.Widgets["Fuel"].Left); // captured by the save
        Assert.Equal(new[] { "porsche992rgt3" }, LayoutProfiles.Find(r, "GT3 Endurance")!.Cars);
        Assert.Equal(new[] { "Race" }, LayoutProfiles.Find(r, "GT3 Endurance")!.Sessions);
    }

    [Fact]
    public void Rename_delete_duplicate_and_reset_follow_their_rules()
    {
        var s = Fresh();
        var oval = LayoutProfiles.Create(s, "Oval");
        Assert.Equal("Oval", oval.Name);
        Assert.Equal("Oval (2)", LayoutProfiles.Create(s, "Oval").Name); // never a duplicate name

        Assert.NotNull(LayoutProfiles.Rename(s, "Oval (2)", "oval"));     // taken (case-insensitive)
        Assert.NotNull(LayoutProfiles.Rename(s, "Oval (2)", "  \t "));    // empty
        Assert.Null(LayoutProfiles.Rename(s, "Default", "Мой GT3"));
        Assert.Equal("Мой GT3", s.ActiveProfile);                         // renaming the active one follows it
        Assert.Equal("ab", LayoutProfiles.CleanName("a:b"));
        Assert.Equal(LayoutProfiles.MaxNameLength, LayoutProfiles.CleanName(new string('x', 100)).Length);

        Assert.NotNull(LayoutProfiles.Delete(s, "Мой GT3"));               // active
        Assert.Null(LayoutProfiles.Delete(s, "Oval (2)"));
        Assert.Null(LayoutProfiles.Find(s, "Oval (2)"));

        s.GetWidget("Relative").Left = 999;
        LayoutProfiles.Find(s, "Мой GT3")!.Sessions = new() { "Race" };
        LayoutProfiles.Find(s, "Мой GT3")!.Cars = new() { "bmwm4gt3" };
        var copy = LayoutProfiles.Duplicate(s, "Мой GT3")!;                // the live state, not the last save
        Assert.Equal(999, copy.Widgets["Relative"].Left);
        Assert.Equal("Мой GT3 — копия", copy.Name);
        Assert.Empty(copy.Sessions);                                      // same rules twice would be a coin toss
        Assert.Empty(copy.Cars);
        Assert.Equal(new[] { "Race" }, LayoutProfiles.Find(s, "Мой GT3")!.Sessions);

        LayoutProfiles.Switch(s, "Oval");
        s.RelativeCarsEachSide = 2;
        s.GetWidget("TrackMap").Enabled = false;
        LayoutProfiles.Reset(s, "Oval");                                   // back to the preset, applied (active)
        Assert.Equal(5, s.RelativeCarsEachSide);
        Assert.True(s.GetWidget("TrackMap").Enabled);
        Assert.False(s.RadarAutoHideWhenClear);

        var only = Fresh();
        Assert.NotNull(LayoutProfiles.Delete(only, "Default"));            // never the last one
    }

    [Fact]
    public void The_automatic_choice_prefers_car_and_session_then_car_then_session()
    {
        var s = Fresh();
        var anyRace = LayoutProfiles.Create(s, "Minimal", "any race");
        anyRace.Sessions.Add("Race");
        var car = LayoutProfiles.Create(s, "Formula", "car");
        car.Cars.Add("dallaraf3");
        var carRace = LayoutProfiles.Create(s, "Formula", "car race");
        carRace.Cars.Add("DallaraF3");
        carRace.Sessions.Add("Race");

        Assert.Equal("car race", LayoutProfiles.FindAuto(s, "dallaraf3", "Race")?.Name);
        Assert.Equal("car", LayoutProfiles.FindAuto(s, "dallaraf3", "Practice")?.Name);
        Assert.Equal("any race", LayoutProfiles.FindAuto(s, "mx5", "Race")?.Name);
        Assert.Null(LayoutProfiles.FindAuto(s, "mx5", "Qualify"));   // Default has no rules: never chosen
        Assert.Null(LayoutProfiles.FindAuto(s, "", ""));             // nothing known yet
        Assert.Equal("any race", LayoutProfiles.FindAuto(s, "", "Race")?.Name); // unknown car matches no car rule

        Assert.Equal("Race", LayoutProfiles.SessionKind("Race", isRace: true, isQualify: false));
        Assert.Equal("Qualify", LayoutProfiles.SessionKind("Lone Qualify", isRace: false, isQualify: true));
        Assert.Equal("Practice", LayoutProfiles.SessionKind("Offline Testing", isRace: false, isQualify: false));
        Assert.Equal("", LayoutProfiles.SessionKind("WAIT", isRace: true, isQualify: false));
    }

    [Fact]
    public void Export_and_import_round_trip_and_never_replace_a_profile()
    {
        var s = Fresh();
        var p = LayoutProfiles.Create(s, "Multiclass");
        p.Cars.Add("bmwm4gt3");
        string json = LayoutProfiles.Export(s, "Multiclass");

        var r = LayoutProfiles.Import(json);
        Assert.Null(r.Error);
        Assert.Empty(r.Warnings);
        var added = LayoutProfiles.AddImported(s, r.Profile!);
        Assert.Equal("Multiclass (2)", added.Name);
        Assert.Equal(p.Widgets.Keys.OrderBy(k => k), added.Widgets.Keys.OrderBy(k => k));
        Assert.Equal(p.Options, added.Options);
        Assert.Equal(new[] { "bmwm4gt3" }, added.Cars);
        Assert.Equal("Multiclass", added.Preset);
    }

    [Fact]
    public void Import_rejects_foreign_newer_and_damaged_files()
    {
        Assert.NotNull(LayoutProfiles.Import("not json").Error);
        Assert.NotNull(LayoutProfiles.Import("[]").Error);
        Assert.NotNull(LayoutProfiles.Import("{\"Format\":\"Other\",\"Version\":1,\"Profile\":{}}").Error);
        Assert.NotNull(LayoutProfiles.Import("{\"Format\":\"ApexHUD.LayoutProfile\",\"Profile\":{}}").Error);             // no version
        Assert.Contains("более новой", LayoutProfiles.Import("{\"Format\":\"ApexHUD.LayoutProfile\",\"Version\":2,\"Profile\":{}}").Error);
        Assert.NotNull(LayoutProfiles.Import("{\"Format\":\"ApexHUD.LayoutProfile\",\"Version\":1,\"Profile\":{\"Widgets\":5}}").Error);
        Assert.NotNull(LayoutProfiles.Import("{\"Format\":\"ApexHUD.LayoutProfile\",\"Version\":1,\"Profile\":{\"Widgets\":{\"Relative\":{\"Left\":NaN}}}}").Error);
        Assert.NotNull(LayoutProfiles.Import("{\"Format\":\"ApexHUD.LayoutProfile\",\"Version\":1,\"Profile\":"
                                             + new string('[', 40) + new string(']', 40) + "}").Error);                     // nesting bomb
        Assert.NotNull(LayoutProfiles.Import(new string(' ', LayoutProfiles.MaxImportBytes + 1)).Error);                   // size
    }

    [Fact]
    public void Import_keeps_only_known_values_in_range()
    {
        var hostile = new JsonObject
        {
            ["Format"] = "ApexHUD.LayoutProfile",
            ["Version"] = 1,
            ["Profile"] = new JsonObject
            {
                ["Name"] = "evil\u0007\\..\\name",
                ["Preset"] = "rm -rf",
                ["Widgets"] = new JsonObject
                {
                    ["Relative"] = new JsonObject { ["Left"] = 1e300, ["Top"] = -1e300, ["Scale"] = 99, ["Opacity"] = -3, ["AnchorX"] = 42 },
                    ["Explorer"] = new JsonObject { ["Left"] = 1 },
                },
                ["Options"] = new JsonObject
                {
                    ["StandingsMaxRows"] = "9999",
                    ["ShowStandingsIRating"] = "maybe",      // not a bool
                    ["PlaybackFile"] = "C:\\x.ahtel",       // not a layout option (a path)
                    ["UpdateUrl"] = "https://example.invalid",
                },
                ["Cars"] = new JsonArray("porsche992rgt3", "..\\..\\Windows", "a b", new string('x', 65)),
                ["Sessions"] = new JsonArray("Race", "Hack", "Race"),
            }
        };
        var r = LayoutProfiles.Import(hostile.ToJsonString());
        Assert.Null(r.Error);
        var p = r.Profile!;
        Assert.Equal("evil..name", p.Name);
        Assert.Equal("", p.Preset);
        Assert.Equal(new[] { "Relative" }, p.Widgets.Keys);
        Assert.InRange(p.Widgets["Relative"].Left, -50000, 50000);
        Assert.InRange(p.Widgets["Relative"].Top, -50000, 50000);
        Assert.InRange(p.Widgets["Relative"].Scale, 0.4, 3.0);
        Assert.InRange(p.Widgets["Relative"].Opacity, 0.25, 1.0);
        Assert.InRange(p.Widgets["Relative"].AnchorX, 0, 2);
        Assert.Equal(new[] { "StandingsMaxRows" }, p.Options.Keys);
        Assert.Equal(new[] { "porsche992rgt3" }, p.Cars);
        Assert.Equal(new[] { "Race" }, p.Sessions);
        Assert.Contains(r.Warnings, w => w.Contains("Explorer"));
        Assert.Contains(r.Warnings, w => w.Contains("PlaybackFile"));

        // Applied, out-of-range options are clamped like any setting
        var s = Fresh();
        LayoutProfiles.Switch(s, LayoutProfiles.AddImported(s, p).Name);
        Assert.Equal(40, s.StandingsMaxRows);
        Assert.Equal("", s.PlaybackFile);
    }

    [Fact]
    public void An_unknown_active_name_keeps_what_is_shown_as_a_new_profile()
    {
        var s = new AppSettings { ActiveProfile = "gone" };
        s.Sanitize();
        s.GetWidget("Radar").Left = 1500;
        s.Profiles.Add(new LayoutProfile { Name = "Other", Widgets = new() { ["Radar"] = new WidgetLayout { Left = 5 } } });
        s.Profiles.Add(new LayoutProfile { Name = "other" }); // duplicate name (hand-edited file)
        LayoutProfiles.EnsureProfiles(s);

        Assert.Equal(1500, s.GetWidget("Radar").Left);  // nothing overwritten
        Assert.Equal("Восстановленный", s.ActiveProfile);
        Assert.Equal(1500, LayoutProfiles.Find(s, "Восстановленный")!.Widgets["Radar"].Left);
        Assert.Equal(3, s.Profiles.Select(p => p.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    public void Every_layout_option_is_a_plain_setting()
    {
        foreach (string key in LayoutProfiles.OptionKeys)
        {
            var prop = typeof(AppSettings).GetProperty(key);
            Assert.NotNull(prop);
            Assert.Contains(prop!.PropertyType, new[] { typeof(bool), typeof(int), typeof(double) });
        }
        Assert.DoesNotContain(nameof(AppSettings.PlaybackFile), LayoutProfiles.OptionKeys);
        Assert.Equal(8, LayoutProfiles.Presets.Count);
    }
}
