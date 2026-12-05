using System.IO;
using System.Text.Json.Nodes;
using ApexHUD.Core.Settings;

namespace ApexHUD.Tests;

public class SettingsPersistenceTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "apexhud-settings-" + Guid.NewGuid().ToString("N"));
    private string PathJson => Path.Combine(_dir, "settings.json");

    public SettingsPersistenceTests()
    {
        ApexHUD.Core.Diagnostics.Log.FilePath = null;
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    [Fact]
    public void Atomic_write_keeps_the_previous_file_as_last_known_good()
    {
        SettingsPersistence.WriteAtomic(PathJson, SettingsPersistence.Serialize(new AppSettings { StandingsMaxRows = 12 }));
        SettingsPersistence.WriteAtomic(PathJson, SettingsPersistence.Serialize(new AppSettings { StandingsMaxRows = 20 }));
        Assert.Equal(20, SettingsPersistence.Load(PathJson).Settings.StandingsMaxRows);
        Assert.Equal(12, SettingsPersistence.Load(SettingsPersistence.BackupPath(PathJson)).Settings.StandingsMaxRows);
        Assert.False(File.Exists(PathJson + ".tmp"));
    }

    [Fact]
    public void Corrupt_file_is_kept_and_last_known_good_is_restored()
    {
        SettingsPersistence.WriteAtomic(PathJson, SettingsPersistence.Serialize(new AppSettings { StandingsMaxRows = 13 }));
        SettingsPersistence.WriteAtomic(PathJson, SettingsPersistence.Serialize(new AppSettings { StandingsMaxRows = 14 }));
        File.WriteAllText(PathJson, "{ \"StandingsMaxRows\": 1"); // truncated by a crash / disk error

        var r = SettingsPersistence.Load(PathJson);
        Assert.Equal("backup", r.Source);
        Assert.Equal(13, r.Settings.StandingsMaxRows); // the .bak holds the save before the last one
        Assert.NotNull(r.Problem);
        Assert.Contains("restored", r.Problem);
        var kept = Directory.GetFiles(_dir, "settings.corrupt-*.json");
        Assert.Single(kept);
        Assert.Equal("{ \"StandingsMaxRows\": 1", File.ReadAllText(kept[0])); // user's file never deleted
    }

    [Fact]
    public void Schema_1_file_is_migrated_with_a_backup_and_user_values_kept()
    {
        // v1.3.0 shape: no SchemaVersion, Inputs without HideWhenNotDriving, old default font
        const string v1 = "{\"DemoMode\": false, \"RelativeCarsEachSide\": 3, \"UiFontFamily\": \"Segoe UI Variable Text\", \"DesignVersion\": 1," +
                          "\"Widgets\": {\"Inputs\": {\"Enabled\": true, \"Left\": 300, \"Top\": 400, \"Scale\": 1.2, \"Opacity\": 0.8}}}";
        File.WriteAllText(PathJson, v1);
        var r = SettingsPersistence.Load(PathJson);
        var s = r.Settings;
        Assert.Null(r.Problem);
        Assert.Equal(AppSettings.CurrentSchemaVersion, s.SchemaVersion);
        Assert.False(s.DemoMode);
        Assert.Equal(3, s.RelativeCarsEachSide);
        Assert.Equal(300, s.GetWidget("Inputs").Left);
        Assert.Equal(1.2, s.GetWidget("Inputs").Scale, 3);
        Assert.True(s.GetWidget("Inputs").HideWhenNotDriving);
        Assert.Equal(AppSettings.DefaultUiFont, s.UiFontFamily);
        Assert.Equal(v1, File.ReadAllText(Path.Combine(_dir, "settings.v1.backup.json")));
    }

    [Fact]
    public void Migration_does_not_override_an_explicit_user_choice()
    {
        const string v1 = "{\"Widgets\": {\"Inputs\": {\"HideWhenNotDriving\": false, \"Left\": 5}}, \"UiFontFamily\": \"Consolas\"}";
        File.WriteAllText(PathJson, v1);
        var s = SettingsPersistence.Load(PathJson).Settings;
        Assert.False(s.GetWidget("Inputs").HideWhenNotDriving);
        Assert.Equal("Consolas", s.UiFontFamily);
    }

    [Fact]
    public void File_from_a_newer_version_is_copied_before_anything_can_overwrite_it()
    {
        const string future = "{\"SchemaVersion\": 99, \"StandingsMaxRows\": 15, \"SomeFutureSetting\": {\"x\": 1}}";
        File.WriteAllText(PathJson, future);
        var r = SettingsPersistence.Load(PathJson);
        Assert.Equal(15, r.Settings.StandingsMaxRows);
        Assert.Equal(future, File.ReadAllText(Path.Combine(_dir, "settings.v99.backup.json")));
    }

    [Fact]
    public void Missing_file_falls_back_to_backup_then_defaults()
    {
        Assert.Equal("defaults", SettingsPersistence.Load(PathJson).Source);
        File.WriteAllText(SettingsPersistence.BackupPath(PathJson), SettingsPersistence.Serialize(new AppSettings { StandingsMaxRows = 16 }));
        var r = SettingsPersistence.Load(PathJson);
        Assert.Equal("backup", r.Source);
        Assert.Equal(16, r.Settings.StandingsMaxRows);
    }

    [Fact]
    public void Saver_debounces_a_burst_into_one_write_of_the_latest_values()
    {
        using var saver = new SettingsSaver(PathJson, TimeSpan.FromMilliseconds(150));
        var s = new AppSettings();
        for (int i = 0; i < 50; i++)
        {
            s.StandingsMaxRows = 4 + i % 30;
            saver.RequestSave(s);
        }
        s.StandingsMaxRows = 33;
        saver.RequestSave(s);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (saver.WritesCompleted == 0 && sw.ElapsedMilliseconds < 3000) Thread.Sleep(20);
        Thread.Sleep(300);
        Assert.Equal(1, saver.WritesCompleted);
        Assert.Equal(33, SettingsPersistence.Load(PathJson).Settings.StandingsMaxRows);
    }

    [Fact]
    public void Saver_snapshot_is_taken_at_request_time_and_flushed_on_dispose()
    {
        var saver = new SettingsSaver(PathJson, TimeSpan.FromMinutes(5));
        var s = new AppSettings { StandingsMaxRows = 21 };
        saver.RequestSave(s);
        s.StandingsMaxRows = 5; // changed after the request without a new request: not part of the snapshot
        saver.Dispose();
        Assert.Equal(21, SettingsPersistence.Load(PathJson).Settings.StandingsMaxRows);
        saver.RequestSave(s); // after dispose: ignored
        Assert.Equal(21, SettingsPersistence.Load(PathJson).Settings.StandingsMaxRows);
    }

    [Fact]
    public void Single_setting_and_single_widget_can_be_reset()
    {
        var s = new AppSettings { StandingsMaxRows = 30, FuelCalcMode = "Max" };
        s.GetWidget("Fuel").Left = 999;
        Assert.True(s.ResetToDefault(nameof(AppSettings.StandingsMaxRows)));
        Assert.Equal(new AppSettings().StandingsMaxRows, s.StandingsMaxRows);
        Assert.Equal("Max", s.FuelCalcMode);
        Assert.False(s.ResetToDefault("NoSuchSetting"));
        Assert.False(s.ResetToDefault(nameof(AppSettings.Widgets)));
        s.ResetWidget("Fuel");
        Assert.NotEqual(999, s.GetWidget("Fuel").Left);
    }

    [Fact]
    public void Saved_file_carries_the_schema_version()
    {
        SettingsPersistence.WriteAtomic(PathJson, SettingsPersistence.Serialize(new AppSettings()));
        var root = JsonNode.Parse(File.ReadAllText(PathJson))!.AsObject();
        Assert.Equal(AppSettings.CurrentSchemaVersion, root["SchemaVersion"]!.GetValue<int>());
    }
}
