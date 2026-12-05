using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ApexHUD.Core.Diagnostics;

namespace ApexHUD.Core.Telemetry;

/// <summary>
/// Refuel flow rates measured during the player's real pit stops, per car (iRacing CarPath, e.g. "bmwm4gt3"; no
/// personal data), in %AppData%\ApexHUD\refuel-rates.json. The fuel strategy uses them for the fill time before
/// the first stop of a new session; nothing is assumed for a car that was never refuelled. Writes are atomic
/// (temporary file + move) and in the background; the file is strictly validated on load (size, format id, key
/// characters, finite rates in 0.3–15 L/s) and a bad file is ignored. No method throws.
/// </summary>
public sealed class RefuelRateStore
{
    public const string FormatId = "apexhud-refuel-rates";
    public const long MaxFileBytes = 256 * 1024;
    public const int MaxEntries = 1000;
    public const float MinRate = 0.3f, MaxRate = 15f;

    private static string? _defaultDirectory;

    /// <summary>%AppData%\ApexHUD. Settable so tests never touch the user's real data.</summary>
    public static string DefaultDirectory
    {
        get => _defaultDirectory ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ApexHUD");
        set => _defaultDirectory = value;
    }

    private readonly object _gate = new();
    private Dictionary<string, Entry>? _cache;
    private Task _lastSave = Task.CompletedTask;

    public RefuelRateStore(string? directory = null)
    {
        FilePath = Path.Combine(string.IsNullOrWhiteSpace(directory) ? DefaultDirectory : directory, "refuel-rates.json");
    }

    public string FilePath { get; }

    /// <summary>Completes when the last scheduled save has finished.</summary>
    public Task LastSave { get { lock (_gate) return _lastSave; } }

    public sealed class Entry
    {
        public float RateLps { get; set; }
        public int Fills { get; set; }
        public DateTime UpdatedUtc { get; set; }
    }

    private sealed class FileModel
    {
        public string Format { get; set; } = "";
        public int Version { get; set; }
        public Dictionary<string, Entry> Cars { get; set; } = new();
    }

    /// <summary>Lower-case letters, digits, '_' and '-', 1–64 characters; anything else is not a car path.</summary>
    public static bool IsValidKey(string? key)
    {
        if (string.IsNullOrEmpty(key) || key.Length > 64) return false;
        foreach (char c in key)
            if (!(c is >= 'a' and <= 'z' or >= '0' and <= '9' or '_' or '-')) return false;
        return true;
    }

    public static string NormalizeKey(string? carPath) => (carPath ?? "").Trim().ToLowerInvariant();

    /// <summary>Stored rate for a car, L/s; 0 when none is known.</summary>
    public float Get(string? carPath)
    {
        string key = NormalizeKey(carPath);
        if (!IsValidKey(key)) return 0f;
        lock (_gate)
        {
            _cache ??= Load();
            return _cache.TryGetValue(key, out var e) ? e.RateLps : 0f;
        }
    }

    /// <summary>Remembers a measured rate (the latest measurement wins) and saves in the background.</summary>
    public void Record(string? carPath, float rateLps)
    {
        string key = NormalizeKey(carPath);
        if (!IsValidKey(key) || !float.IsFinite(rateLps) || rateLps < MinRate || rateLps > MaxRate) return;
        lock (_gate)
        {
            _cache ??= Load();
            if (!_cache.TryGetValue(key, out var e) && _cache.Count >= MaxEntries) return;
            e ??= new Entry();
            e.RateLps = rateLps;
            e.Fills = Math.Min(e.Fills + 1, 1_000_000);
            e.UpdatedUtc = DateTime.UtcNow;
            _cache[key] = e;
            string json = Serialize(_cache);
            _lastSave = _lastSave.ContinueWith(_ => Save(json), CancellationToken.None,
                TaskContinuationOptions.None, TaskScheduler.Default);
        }
    }

    private static string Serialize(Dictionary<string, Entry> cars)
        => JsonSerializer.Serialize(new FileModel { Format = FormatId, Version = 1, Cars = new Dictionary<string, Entry>(cars) },
            new JsonSerializerOptions { WriteIndented = true });

    private Dictionary<string, Entry> Load()
    {
        var result = new Dictionary<string, Entry>(StringComparer.Ordinal);
        try
        {
            var fi = new FileInfo(FilePath);
            if (!fi.Exists) return result;
            if (fi.Length > MaxFileBytes)
            {
                Log.Warn("Fuel", "Ignoring refuel-rates.json: file too large");
                return result;
            }
            var model = JsonSerializer.Deserialize<FileModel>(File.ReadAllText(FilePath, Encoding.UTF8));
            if (model == null || model.Format != FormatId || model.Version != 1 || model.Cars == null)
            {
                Log.Warn("Fuel", "Ignoring refuel-rates.json: unknown format");
                return result;
            }
            foreach (var kv in model.Cars)
            {
                if (result.Count >= MaxEntries) break;
                if (!IsValidKey(kv.Key) || kv.Value == null || !float.IsFinite(kv.Value.RateLps)
                    || kv.Value.RateLps < MinRate || kv.Value.RateLps > MaxRate) continue;
                result[kv.Key] = kv.Value;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            Log.Warn("Fuel", $"Ignoring refuel-rates.json: {ex.Message}");
            result.Clear();
        }
        return result;
    }

    private void Save(string json)
    {
        string tmp = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            byte[] bytes = Encoding.UTF8.GetBytes(json);
            using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(flushToDisk: true);
            }
            File.Move(tmp, FilePath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn("Fuel", $"Could not save refuel rates: {ex.Message}");
            try { File.Delete(tmp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
