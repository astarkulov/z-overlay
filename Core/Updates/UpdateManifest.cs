using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace ApexHUD.Core.Updates;

/// <summary>One file of a release as listed in release-manifest.json.</summary>
public sealed record UpdateManifestAsset(string Name, string Kind, long Size, string Sha256);

/// <summary>Expected Authenticode signer of the release executables (optional).</summary>
public sealed record UpdateManifestAuthenticode(string Subject, string Thumbprint);

/// <summary>
/// release-manifest.json, schema 1. Trust comes only from the detached signature over the raw file bytes
/// (see <see cref="UpdateVerifier"/>); this type parses strictly and writes the canonical form used by the release tool.
/// Shared with tools/ApexHUD.ReleaseTool: keep it free of WPF and other app dependencies.
/// </summary>
public sealed class UpdateManifest
{
    public const int SchemaVersion = 1;
    public const string ProductName = "ApexHUD";
    public const string FileName = "release-manifest.json";
    public const string SignatureFileName = FileName + ".sig";
    public const int MaxManifestBytes = 64 * 1024;
    public const int MaxSignatureBytes = 4 * 1024;
    public const long MaxAssetBytes = 300L * 1024 * 1024;
    public const int MaxAssets = 8;
    public const string KindPortable = "portable";
    public const string KindInstaller = "installer";

    public required Version Version { get; init; }
    public required DateTimeOffset Published { get; init; }
    public required IReadOnlyList<UpdateManifestAsset> Assets { get; init; }
    /// <summary>Oldest installed version allowed to auto-update to this release (older ones must update manually).</summary>
    public Version? MinimumVersion { get; init; }
    public UpdateManifestAuthenticode? Authenticode { get; init; }

    public string VersionString => FormatVersion(Version);
    public string Tag => "v" + VersionString;

    public UpdateManifestAsset? FindAsset(string kind) => Assets.FirstOrDefault(a => a.Kind == kind);

    private static readonly JsonDocumentOptions JsonOptions = new() { AllowDuplicateProperties = false, MaxDepth = 8 };

    /// <summary>Parses manifest bytes strictly; throws <see cref="FormatException"/> on anything unexpected.</summary>
    public static UpdateManifest Parse(ReadOnlySpan<byte> utf8Json)
    {
        if (utf8Json.Length == 0 || utf8Json.Length > MaxManifestBytes)
            throw Bad($"size {utf8Json.Length} bytes is outside 1..{MaxManifestBytes}");

        JsonDocument doc;
        try { doc = JsonDocument.Parse(utf8Json.ToArray(), JsonOptions); }
        catch (JsonException e) { throw Bad("malformed JSON: " + e.Message); }

        using (doc)
        {
            var root = doc.RootElement;
            RequireObject(root, "manifest", "schema", "product", "version", "tag", "published", "assets", "minimumVersion", "authenticode");

            long schema = GetInt(root, "schema");
            if (schema != SchemaVersion) throw Bad($"unsupported schema {schema}");
            if (GetString(root, "product") != ProductName) throw Bad($"product must be '{ProductName}'");

            string versionText = GetString(root, "version");
            if (!TryParseVersion(versionText, out var version)) throw Bad($"version '{versionText}' is not X.Y.Z");
            if (GetString(root, "tag") != "v" + versionText) throw Bad($"tag must be 'v{versionText}'");
            if (!Get(root, "published", JsonValueKind.String).TryGetDateTimeOffset(out var published))
                throw Bad("published must be an ISO-8601 date-time");

            Version? minimum = null;
            if (root.TryGetProperty("minimumVersion", out _))
            {
                string text = GetString(root, "minimumVersion");
                if (!TryParseVersion(text, out var parsed) || parsed > version) throw Bad($"invalid minimumVersion '{text}'");
                minimum = parsed;
            }

            UpdateManifestAuthenticode? authenticode = null;
            if (root.TryGetProperty("authenticode", out var ac))
            {
                RequireObject(ac, "authenticode", "subject", "thumbprint");
                string thumbprint = GetString(ac, "thumbprint");
                if (!IsHex(thumbprint, 40) && !IsHex(thumbprint, 64))
                    throw Bad("authenticode.thumbprint must be 40 (SHA-1) or 64 (SHA-256) hex characters");
                authenticode = new UpdateManifestAuthenticode(GetString(ac, "subject", 512), thumbprint.ToUpperInvariant());
            }

            var assetsElement = Get(root, "assets", JsonValueKind.Array);
            if (assetsElement.GetArrayLength() is 0 or > MaxAssets) throw Bad($"assets must have 1..{MaxAssets} entries");
            var assets = new List<UpdateManifestAsset>();
            foreach (var a in assetsElement.EnumerateArray())
            {
                RequireObject(a, "asset", "name", "kind", "size", "sha256");
                string name = GetString(a, "name", 100);
                if (!IsPlainExeName(name)) throw Bad($"asset name '{name}' is not a plain .exe file name");
                string kind = GetString(a, "kind");
                if (kind is not (KindPortable or KindInstaller)) throw Bad($"unknown asset kind '{kind}'");
                long size = GetInt(a, "size");
                if (size is <= 0 or > MaxAssetBytes) throw Bad($"asset '{name}' size {size} is outside 1..{MaxAssetBytes}");
                string sha256 = GetString(a, "sha256");
                if (!IsHex(sha256, 64)) throw Bad($"asset '{name}' sha256 must be 64 hex characters");
                if (assets.Any(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase))) throw Bad($"duplicate asset name '{name}'");
                if (assets.Any(x => x.Kind == kind)) throw Bad($"duplicate asset kind '{kind}'");
                assets.Add(new UpdateManifestAsset(name, kind, size, sha256.ToLowerInvariant()));
            }

            return new UpdateManifest
            {
                Version = version,
                Published = published,
                Assets = assets,
                MinimumVersion = minimum,
                Authenticode = authenticode
            };
        }
    }

    /// <summary>Canonical form written by the release tool: UTF-8 without BOM, fixed property order, LF newlines.</summary>
    public byte[] ToJsonBytes()
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true, NewLine = "\n" }))
        {
            w.WriteStartObject();
            w.WriteNumber("schema", SchemaVersion);
            w.WriteString("product", ProductName);
            w.WriteString("version", VersionString);
            w.WriteString("tag", Tag);
            w.WriteString("published", Published.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture));
            if (MinimumVersion != null) w.WriteString("minimumVersion", FormatVersion(MinimumVersion));
            if (Authenticode != null)
            {
                w.WriteStartObject("authenticode");
                w.WriteString("subject", Authenticode.Subject);
                w.WriteString("thumbprint", Authenticode.Thumbprint);
                w.WriteEndObject();
            }
            w.WriteStartArray("assets");
            foreach (var a in Assets)
            {
                w.WriteStartObject();
                w.WriteString("name", a.Name);
                w.WriteString("kind", a.Kind);
                w.WriteNumber("size", a.Size);
                w.WriteString("sha256", a.Sha256);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }
        ms.WriteByte((byte)'\n');
        return ms.ToArray();
    }

    /// <summary>Strict "X.Y.Z": three decimal parts, no leading zeros, no suffix.</summary>
    public static bool TryParseVersion(string? text, out Version version)
    {
        version = new Version(0, 0, 0);
        string[] parts = (text ?? "").Split('.');
        if (parts.Length != 3) return false;
        var numbers = new int[3];
        for (int i = 0; i < 3; i++)
        {
            string p = parts[i];
            if (p.Length is 0 or > 6 || (p.Length > 1 && p[0] == '0') || !p.All(char.IsAsciiDigit)) return false;
            numbers[i] = int.Parse(p, CultureInfo.InvariantCulture);
        }
        version = new Version(numbers[0], numbers[1], numbers[2]);
        return true;
    }

    public static string FormatVersion(Version v) => $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}";

    /// <summary>ASCII letters, digits, '.', '-', '_' only, ending in ".exe": no separators, drive letters, streams or "..".</summary>
    public static bool IsPlainExeName(string name) =>
        name.Length is > 4 and <= 100 &&
        name.EndsWith(".exe", StringComparison.Ordinal) &&
        char.IsAsciiLetterOrDigit(name[0]) &&
        !name.Contains("..", StringComparison.Ordinal) &&
        name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_');

    private static bool IsHex(string s, int length) => s.Length == length && s.All(char.IsAsciiHexDigit);

    private static void RequireObject(JsonElement e, string what, params string[] allowed)
    {
        if (e.ValueKind != JsonValueKind.Object) throw Bad($"{what} must be a JSON object");
        foreach (var p in e.EnumerateObject())
            if (Array.IndexOf(allowed, p.Name) < 0) throw Bad($"unknown property '{p.Name}' in {what}");
    }

    private static JsonElement Get(JsonElement o, string name, JsonValueKind kind) =>
        o.TryGetProperty(name, out var v) && v.ValueKind == kind ? v : throw Bad($"'{name}' is missing or not a {kind}");

    private static string GetString(JsonElement o, string name, int maxLength = 128)
    {
        string s = Get(o, name, JsonValueKind.String).GetString() ?? "";
        return s.Length > 0 && s.Length <= maxLength ? s : throw Bad($"'{name}' must be 1..{maxLength} characters");
    }

    private static long GetInt(JsonElement o, string name) =>
        Get(o, name, JsonValueKind.Number).TryGetInt64(out long v) ? v : throw Bad($"'{name}' must be an integer");

    private static FormatException Bad(string message) => new($"{FileName}: {message}");
}
