using System.Buffers;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using ApexHUD.Core.Diagnostics;

namespace ApexHUD.Core.Telemetry.TrackMap;

public enum TrackMapLoadStatus
{
    Loaded = 0,
    /// <summary>No map stored for this track configuration yet.</summary>
    NotFound,
    /// <summary>A file exists but failed validation (corrupt, foreign, other version, other track): ignored.</summary>
    Invalid,
    /// <summary>The file could not be read (locked, no permission).</summary>
    IoError
}

/// <summary>Outcome of <see cref="TrackMapStore.Load"/>. <see cref="Map"/> is non-null only for <see cref="TrackMapLoadStatus.Loaded"/>.</summary>
public sealed record TrackMapLoadResult(TrackMapLoadStatus Status, TrackMapData? Map, string Message, string Path);

/// <summary>
/// Local storage of learned maps: one JSON file per track configuration,
/// <c>{directory}\{trackId}-{sanitized config}.json</c> (default directory %AppData%\ApexHUD\trackmaps).
/// Writes are atomic (temporary file + move), loads are strictly validated (format id, version, track identity,
/// point count, finite numbers, bounds; see <see cref="TrackMapData.TryCreate"/>). A bad file is ignored and
/// reported (result + log), and is replaced by the next good save. No method throws.
/// </summary>
public sealed class TrackMapStore
{
    public const string FormatId = "apexhud-trackmap";
    /// <summary>A 1000-bin map is ~25 KB; anything far larger is not ours.</summary>
    public const long MaxFileBytes = 2 * 1024 * 1024;

    private readonly object _gate = new();

    public TrackMapStore(string? directory = null)
    {
        DirectoryPath = string.IsNullOrWhiteSpace(directory) ? DefaultDirectory : directory;
    }

    private static string? _defaultDirectory;

    /// <summary>%AppData%\ApexHUD\trackmaps. Settable so tests never touch the user's real maps.</summary>
    public static string DefaultDirectory
    {
        get => _defaultDirectory ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ApexHUD", "trackmaps");
        set => _defaultDirectory = value;
    }

    public string DirectoryPath { get; }

    public string GetPath(int trackId, string? trackConfig) => Path.Combine(DirectoryPath, FileName(trackId, trackConfig));

    public static string FileName(int trackId, string? trackConfig)
        => trackId.ToString(CultureInfo.InvariantCulture) + "-" + SanitizeConfig(trackConfig) + ".json";

    /// <summary>Lower-case letters and digits, everything else collapsed to single dashes, at most 48 chars; empty → "default".</summary>
    public static string SanitizeConfig(string? config)
    {
        if (string.IsNullOrWhiteSpace(config)) return "default";
        var sb = new StringBuilder(config.Length);
        foreach (char ch in config.Trim().ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(ch) && ch < 0x2000) sb.Append(ch);
            else if (sb.Length > 0 && sb[^1] != '-') sb.Append('-');
            if (sb.Length >= 48) break;
        }
        string s = sb.ToString().Trim('-');
        return s.Length == 0 ? "default" : s;
    }

    /// <summary>Loads and validates the map of a track configuration. Never throws.</summary>
    public TrackMapLoadResult Load(int trackId, string? trackConfig)
    {
        string path = "";
        try
        {
            path = GetPath(trackId, trackConfig);
            var fi = new FileInfo(path);
            if (!fi.Exists) return new TrackMapLoadResult(TrackMapLoadStatus.NotFound, null, "no stored map", path);
            if (fi.Length > MaxFileBytes) return Invalid(path, $"file too large ({fi.Length} bytes)");

            string json;
            try
            {
                json = File.ReadAllText(path, Encoding.UTF8);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Warn("TrackMap", $"Could not read {Path.GetFileName(path)}: {ex.Message}");
                return new TrackMapLoadResult(TrackMapLoadStatus.IoError, null, ex.Message, path);
            }

            if (!TryDeserialize(json, out var map, out string error)) return Invalid(path, error);
            if (map!.TrackId != trackId || !string.Equals(map.TrackConfig, trackConfig ?? "", StringComparison.OrdinalIgnoreCase))
                return Invalid(path, $"file belongs to track {map.TrackId} '{map.TrackConfig}'");
            return new TrackMapLoadResult(TrackMapLoadStatus.Loaded, map, "ok", path);
        }
        catch (Exception ex)
        {
            // Last line of defence (e.g. an invalid directory path): loading a map must never take the overlay down
            Log.Warn("TrackMap", $"Loading track map failed: {ex.Message}");
            return new TrackMapLoadResult(TrackMapLoadStatus.IoError, null, ex.Message, path);
        }
    }

    private static TrackMapLoadResult Invalid(string path, string error)
    {
        Log.Warn("TrackMap", $"Ignoring {Path.GetFileName(path)}: {error}");
        return new TrackMapLoadResult(TrackMapLoadStatus.Invalid, null, error, path);
    }

    /// <summary>Writes the map atomically (temporary file in the same folder, flushed, then moved over the old one). Never throws.</summary>
    public bool TrySave(TrackMapData map, out string error)
    {
        string tmp = "";
        lock (_gate)
        {
            try
            {
                string path = GetPath(map.TrackId, map.TrackConfig);
                Directory.CreateDirectory(DirectoryPath);
                tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                byte[] bytes = SerializeUtf8(map);
                using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    fs.Write(bytes, 0, bytes.Length);
                    fs.Flush(flushToDisk: true);
                }
                File.Move(tmp, path, overwrite: true);
                error = "";
                return true;
            }
            catch (Exception ex)
            {
                try
                {
                    if (tmp.Length > 0 && File.Exists(tmp)) File.Delete(tmp);
                }
                catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
                {
                    // A stray .tmp file is harmless: it is never read
                }
                error = ex.Message;
                Log.Warn("TrackMap", $"Saving track map {map.TrackId} failed: {ex.Message}");
                return false;
            }
        }
    }

    public static string Serialize(TrackMapData map) => Encoding.UTF8.GetString(SerializeUtf8(map));

    private static byte[] SerializeUtf8(TrackMapData map)
    {
        var buffer = new ArrayBufferWriter<byte>(32 * 1024);
        using (var w = new Utf8JsonWriter(buffer))
        {
            var q = map.Quality;
            w.WriteStartObject();
            w.WriteString("format", FormatId);
            w.WriteNumber("version", map.Version);
            w.WriteNumber("trackId", map.TrackId);
            w.WriteString("trackConfig", map.TrackConfig);
            w.WriteNumber("trackLengthM", Math.Round(map.TrackLengthMeters, 2));
            w.WriteNumber("bins", map.Bins);
            w.WriteString("createdUtc", map.CreatedUtc.ToString("O", CultureInfo.InvariantCulture));
            w.WriteString("updatedUtc", map.UpdatedUtc.ToString("O", CultureInfo.InvariantCulture));
            w.WriteStartObject("quality");
            w.WriteNumber("lapsUsed", q.LapsUsed);
            w.WriteNumber("closureErrorM", Math.Round(q.ClosureErrorMeters, 3));
            w.WriteNumber("closureErrorRatio", Math.Round(q.ClosureErrorRatio, 7));
            w.WriteNumber("lapLengthM", Math.Round(q.LapLengthMeters, 2));
            w.WriteNumber("lapSpreadM", Math.Round(q.LapSpreadMeters, 3));
            w.WriteEndObject();
            // [x, y] pairs in metres (x east, y north), centimetre precision
            w.WriteStartArray("points");
            foreach (var p in map.PointSpan)
            {
                w.WriteStartArray();
                w.WriteNumberValue(Math.Round(p.X, 2));
                w.WriteNumberValue(Math.Round(p.Y, 2));
                w.WriteEndArray();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }
        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>Parses and strictly validates a map file. Never throws.</summary>
    public static bool TryDeserialize(string json, out TrackMapData? map, out string error)
    {
        map = null;
        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 8 });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) { error = "root is not an object"; return false; }
            if (!TryString(root, "format", out string format) || format != FormatId) { error = "not an ApexHUD track map"; return false; }
            if (!TryInt(root, "version", out int version)) { error = "missing version"; return false; }
            if (version != TrackMapData.CurrentVersion) { error = $"unsupported version {version}"; return false; }
            if (!TryInt(root, "trackId", out int trackId)) { error = "missing trackId"; return false; }
            if (!TryString(root, "trackConfig", out string config)) { error = "missing trackConfig"; return false; }
            if (!TryDouble(root, "trackLengthM", out double trackLength)) { error = "missing trackLengthM"; return false; }
            if (!TryInt(root, "bins", out int bins)) { error = "missing bins"; return false; }
            if (!TryDate(root, "createdUtc", out var created) || !TryDate(root, "updatedUtc", out var updated)) { error = "missing or invalid dates"; return false; }

            if (!root.TryGetProperty("quality", out var qe) || qe.ValueKind != JsonValueKind.Object) { error = "missing quality"; return false; }
            if (!TryInt(qe, "lapsUsed", out int lapsUsed) || !TryDouble(qe, "closureErrorM", out double closure)
                || !TryDouble(qe, "closureErrorRatio", out double closureRatio) || !TryDouble(qe, "lapLengthM", out double lapLength)
                || !TryDouble(qe, "lapSpreadM", out double spread))
            { error = "incomplete quality"; return false; }

            if (bins < TrackMapData.MinBins || bins > TrackMapData.MaxBins) { error = $"invalid bins {bins}"; return false; }
            if (!root.TryGetProperty("points", out var pe) || pe.ValueKind != JsonValueKind.Array) { error = "missing points"; return false; }
            if (pe.GetArrayLength() != bins) { error = $"point count {pe.GetArrayLength()} does not match bins {bins}"; return false; }

            var points = new TrackMapPoint[bins];
            int i = 0;
            foreach (var pt in pe.EnumerateArray())
            {
                if (pt.ValueKind != JsonValueKind.Array || pt.GetArrayLength() != 2) { error = $"point {i} is not an [x, y] pair"; return false; }
                var xe = pt[0];
                var ye = pt[1];
                if (xe.ValueKind != JsonValueKind.Number || ye.ValueKind != JsonValueKind.Number
                    || !xe.TryGetDouble(out double x) || !ye.TryGetDouble(out double y))
                { error = $"point {i} is not numeric"; return false; }
                points[i++] = new TrackMapPoint(x, y);
            }

            var quality = new TrackMapQuality
            {
                LapsUsed = lapsUsed,
                ClosureErrorMeters = closure,
                ClosureErrorRatio = closureRatio,
                LapLengthMeters = lapLength,
                LapSpreadMeters = spread
            };
            return TrackMapData.TryCreate(trackId, config, trackLength, points, quality, created, updated, out map, out error);
        }
        catch (JsonException ex)
        {
            error = "malformed JSON: " + ex.Message;
            return false;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or FormatException)
        {
            error = "invalid content: " + ex.Message;
            return false;
        }
    }

    private static bool TryString(JsonElement o, string name, out string value)
    {
        value = "";
        if (!o.TryGetProperty(name, out var e) || e.ValueKind != JsonValueKind.String) return false;
        value = e.GetString() ?? "";
        return true;
    }

    private static bool TryInt(JsonElement o, string name, out int value)
    {
        value = 0;
        return o.TryGetProperty(name, out var e) && e.ValueKind == JsonValueKind.Number && e.TryGetInt32(out value);
    }

    private static bool TryDouble(JsonElement o, string name, out double value)
    {
        value = 0;
        return o.TryGetProperty(name, out var e) && e.ValueKind == JsonValueKind.Number && e.TryGetDouble(out value) && double.IsFinite(value);
    }

    private static bool TryDate(JsonElement o, string name, out DateTime value)
    {
        value = default;
        // (RoundtripKind may not be combined with AdjustToUniversal: that combination throws ArgumentException)
        return TryString(o, name, out string s)
            && DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out value);
    }
}
