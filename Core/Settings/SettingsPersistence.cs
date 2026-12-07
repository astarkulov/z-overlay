using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using ApexHUD.Core.Diagnostics;

namespace ApexHUD.Core.Settings;

public sealed record SettingsLoadResult(AppSettings Settings, string? Problem, string Source);

/// <summary>
/// Reading and writing settings.json.
///
///  * Atomic: written to settings.json.tmp (flushed to disk), then swapped in with File.Replace, which keeps the
///    previous file as settings.json.bak (last known good). A crash mid-save never leaves a truncated file.
///  * Versioned: "SchemaVersion" in the file; older files are migrated on the JSON tree, after a one-time copy
///    settings.v{N}.backup.json. A file from a newer app version is never overwritten without a copy either.
///  * Recovering: an unreadable file is copied to settings.corrupt-{time}.json (never deleted), then the
///    last-known-good .bak is tried, then defaults.
///  * Validated: every value is clamped by <see cref="AppSettings.Sanitize"/> after loading.
/// </summary>
public static class SettingsPersistence
{
    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };

    public static string BackupPath(string path) => path + ".bak";

    public static string Serialize(AppSettings s)
    {
        LayoutProfiles.CaptureActive(s); // the active profile's stored copy = what is on screen
        s.SchemaVersion = AppSettings.CurrentSchemaVersion;
        return JsonSerializer.Serialize(s, WriteOptions);
    }

    public static SettingsLoadResult Load(string path)
    {
        if (!File.Exists(path))
        {
            // No main file: a previous save may have been interrupted between steps on a filesystem without
            // File.Replace — the last-known-good copy is better than defaults
            string bak = BackupPath(path);
            if (File.Exists(bak) && TryLoadFile(bak, out var fromBak, out _))
                return new SettingsLoadResult(fromBak!, null, "backup");
            return new SettingsLoadResult(Defaults(), null, "defaults");
        }

        if (TryLoadFile(path, out var loaded, out string? error))
            return new SettingsLoadResult(loaded!, null, "file");

        // Unreadable: keep a copy for the user, then fall back to the last known good file
        string? corruptCopy = CopyAside(path, $"settings.corrupt-{DateTime.Now:yyyyMMdd-HHmmss}.json");
        string problem = $"settings.json unreadable ({error})" + (corruptCopy != null ? $"; kept as {Path.GetFileName(corruptCopy)}" : "");
        string backup = BackupPath(path);
        if (File.Exists(backup) && TryLoadFile(backup, out var recovered, out _))
        {
            Log.Error("Settings", problem + "; restored the last known good settings");
            return new SettingsLoadResult(recovered!, problem + ". The last saved working settings were restored.", "backup");
        }
        Log.Error("Settings", problem + "; defaults loaded");
        return new SettingsLoadResult(Defaults(), problem + ". Default settings are in use.", "defaults");
    }

    private static AppSettings Defaults()
    {
        var s = new AppSettings();
        s.Sanitize();
        LayoutProfiles.EnsureProfiles(s);
        return s;
    }

    private static bool TryLoadFile(string path, out AppSettings? settings, out string? error)
    {
        settings = null;
        error = null;
        try
        {
            string json = File.ReadAllText(path);
            if (JsonNode.Parse(json) is not JsonObject root)
            {
                error = "not a JSON object";
                return false;
            }
            int version = root["SchemaVersion"] is JsonValue v && v.TryGetValue(out int sv) ? sv : 1;
            if (version > AppSettings.CurrentSchemaVersion)
            {
                // Written by a newer ApexHUD: read what we understand, keep the original for that version
                CopyAside(path, $"settings.v{version}.backup.json", onlyIfMissing: true);
                Log.Warn("Settings", $"settings.json has schema {version} (newer than {AppSettings.CurrentSchemaVersion}); a copy was kept");
            }
            else if (version < AppSettings.CurrentSchemaVersion)
            {
                CopyAside(path, $"settings.v{version}.backup.json", onlyIfMissing: true);
                Migrate(root, version);
                Log.Info("Settings", $"settings.json migrated from schema {version} to {AppSettings.CurrentSchemaVersion}");
            }

            IsolateDamagedRaceControl(root);
            var loaded = root.Deserialize<AppSettings>();
            if (loaded == null)
            {
                error = "file contained JSON null";
                return false;
            }
            ApplyFixups(loaded);
            settings = loaded;
            return true;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException or InvalidOperationException or FormatException)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>Schema migrations on the raw JSON tree. Each step only adds or rewrites; user values are kept.</summary>
    internal static void Migrate(JsonObject root, int fromVersion)
    {
        if (fromVersion < 2)
        {
            // v1 (≤ v1.3.0) → v2
            // Inputs hides when not driving by default since v1.2; files from before that never had the key
            bool anyHideKey = root.ToJsonString().Contains("\"HideWhenNotDriving\"", StringComparison.Ordinal);
            if (!anyHideKey && root["Widgets"] is JsonObject widgets && widgets["Inputs"] is JsonObject inputs)
                inputs["HideWhenNotDriving"] = true;

            // Lab redesign: old default fonts → Bahnschrift (only when they were the old defaults)
            int design = root["DesignVersion"] is JsonValue dv && dv.TryGetValue(out int d) ? d : 1;
            if (design < AppSettings.CurrentDesignVersion)
            {
                if (root["UiFontFamily"] is JsonValue uf && uf.TryGetValue(out string? ui) && ui == "Segoe UI Variable Text")
                    root["UiFontFamily"] = AppSettings.DefaultUiFont;
                if (root["MonoFontFamily"] is JsonValue mf && mf.TryGetValue(out string? mono) && mono == "Cascadia Mono")
                    root["MonoFontFamily"] = AppSettings.DefaultMonoFont;
                root["DesignVersion"] = AppSettings.CurrentDesignVersion;
            }
            root["SchemaVersion"] = 2;
        }
        if (fromVersion < 3)
        {
            // v2 → v3: layout profiles. Nothing is rewritten: after loading, EnsureProfiles keeps the current layout
            // as the "Default" profile (LayoutProfiles.EnsureProfiles)
            root["SchemaVersion"] = 3;
        }
        if (fromVersion < 4)
        {
            // v3 → v4: the Race Control section (04 §10, 05 §10, DL-047). Only defaults are added: a file without the
            // section gets the defaults of 04 §10 on deserialization (RaceControlSettings), the new hotkey
            // OpenRaceControl comes unbound (HotkeyMap.Normalize). No value of the user is rewritten or removed.
            root["SchemaVersion"] = 4;
        }
    }

    /// <summary>
    /// The Race Control section (04 §10) is read on its own first: a damaged section (a value of the wrong JSON type) would
    /// otherwise make the whole file unreadable and cost the user every overlay setting. Such a section is dropped and the
    /// defaults of 04 §10 are used for it alone (logged). True when dropped.
    /// A missing section needs nothing: the defaults come with deserialization, the user's values are never rewritten.
    /// </summary>
    internal static bool IsolateDamagedRaceControl(JsonObject root)
    {
        if (!root.TryGetPropertyValue(nameof(AppSettings.RaceControl), out var node) || node is null) return false;
        try
        {
            node.Deserialize<RaceControlSettings>();
            return false;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException or FormatException)
        {
            Log.Warn("Settings", "Race Control settings unreadable (" + ex.Message + "); its defaults are used, other settings are kept");
            root.Remove(nameof(AppSettings.RaceControl));
            return true;
        }
    }

    /// <summary>Repairs that apply to any schema (missing / empty values), then range validation.</summary>
    private static void ApplyFixups(AppSettings s)
    {
        if (string.IsNullOrWhiteSpace(s.UiSkin)) s.UiSkin = "IRacingNative";
        if (string.IsNullOrWhiteSpace(s.UiFontFamily)) s.UiFontFamily = AppSettings.DefaultUiFont;
        if (string.IsNullOrWhiteSpace(s.MonoFontFamily)) s.MonoFontFamily = AppSettings.DefaultMonoFont;
        if (s.HudFontScale < 0.75 || s.HudFontScale > 1.4) s.HudFontScale = 1.05;
        if (string.IsNullOrWhiteSpace(s.FuelCalcMode)) s.FuelCalcMode = "Avg";
        if (s.StandingsMaxRows < 4) s.StandingsMaxRows = 10;
        if (s.RelativeCarsEachSide < 1) s.RelativeCarsEachSide = 4;
        if (s.InputsGraphSeconds < 1.0 || s.InputsGraphSeconds > 12.0) s.InputsGraphSeconds = 3.5;
        if (s.InputsGraphWidth < 140.0 || s.InputsGraphWidth > 460.0) s.InputsGraphWidth = 240.0;
        s.Widgets ??= new Dictionary<string, WidgetLayout>();
        foreach (var kv in AppSettings.CreateDefaultWidgets())
            if (!s.Widgets.TryGetValue(kv.Key, out var existing) || existing == null)
                s.Widgets[kv.Key] = kv.Value;
        s.SchemaVersion = AppSettings.CurrentSchemaVersion;
        s.Sanitize();
        LayoutProfiles.EnsureProfiles(s);
    }

    /// <summary>Copies <paramref name="path"/> next to itself under <paramref name="name"/>. Returns the copy or null.</summary>
    private static string? CopyAside(string path, string name, bool onlyIfMissing = false)
    {
        try
        {
            string target = Path.Combine(Path.GetDirectoryName(path) ?? ".", name);
            if (onlyIfMissing && File.Exists(target)) return target;
            File.Copy(path, target, overwrite: true);
            return target;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn("Settings", $"Could not copy settings to {name}: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Writes <paramref name="json"/> to <paramref name="path"/> atomically: temp file flushed to disk, then
    /// File.Replace (previous file → .bak). Retries briefly when an antivirus or sync tool holds the file.
    /// </summary>
    public static void WriteAtomic(string path, string json)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string tmp = path + ".tmp";
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
                using (var w = new StreamWriter(fs, new System.Text.UTF8Encoding(false)))
                {
                    w.Write(json);
                    w.Flush();
                    fs.Flush(flushToDisk: true);
                }
                if (File.Exists(path))
                {
                    try { File.Replace(tmp, path, BackupPath(path), ignoreMetadataErrors: true); }
                    catch (PlatformNotSupportedException) { File.Copy(path, BackupPath(path), true); File.Move(tmp, path, overwrite: true); }
                }
                else File.Move(tmp, path);
                return;
            }
            catch (IOException) when (attempt < 3)
            {
                Thread.Sleep(100 * attempt);
            }
        }
    }
}

/// <summary>
/// Debounced, off-UI-thread settings persistence. <see cref="RequestSave"/> takes an immutable JSON snapshot
/// immediately (on the caller's thread, which owns the settings object) and writes the newest snapshot once
/// changes have been quiet for <see cref="Delay"/>. A burst of slider events costs one disk write.
/// </summary>
public sealed class SettingsSaver : IDisposable
{
    private readonly string _path;
    private readonly Timer _timer;
    private readonly object _writeLock = new();
    private string? _pending;
    private int _disposed;

    public SettingsSaver(string path, TimeSpan? delay = null)
    {
        _path = path;
        Delay = delay ?? TimeSpan.FromMilliseconds(600);
        _timer = new Timer(_ => WritePending(), null, Timeout.Infinite, Timeout.Infinite);
    }

    public TimeSpan Delay { get; }
    public int WritesCompleted { get; private set; }
    public string? LastError { get; private set; }

    public void RequestSave(AppSettings settings)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        Volatile.Write(ref _pending, SettingsPersistence.Serialize(settings));
        try { _timer.Change(Delay, Timeout.InfiniteTimeSpan); }
        catch (ObjectDisposedException) { }
    }

    /// <summary>Writes a pending snapshot now (shutdown). Safe to call from any thread.</summary>
    public void Flush() => WritePending();

    private void WritePending()
    {
        lock (_writeLock)
        {
            string? json = Interlocked.Exchange(ref _pending, null);
            if (json == null) return;
            try
            {
                SettingsPersistence.WriteAtomic(_path, json);
                WritesCompleted++;
                LastError = null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                LastError = ex.Message;
                Log.Warn("Settings", "Saving settings failed: " + ex.Message);
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _timer.Dispose();
        Flush();
    }
}
