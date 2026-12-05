using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ApexHUD.Core.Diagnostics;

namespace ApexHUD.Core.Updates;

public sealed class UpdateCheckResult
{
    public bool Success { get; init; }
    public bool UpdateAvailable { get; init; }
    public string? ErrorMessage { get; init; }
    public Version CurrentVersion { get; init; } = new(1, 0, 0);
    public Version? LatestVersion { get; init; }
    public string LatestTag { get; init; } = "";
    public string ReleaseUrl { get; init; } = UpdateService.ReleasesPageUrl;
    public string ReleaseNotes { get; init; } = "";
    public string? InstallerUrl { get; init; }
    public long InstallerSize { get; init; }
    public string? PortableUrl { get; init; }
    public long PortableSize { get; init; }

    /// <summary>
    /// True only when release-manifest.json is signed by a trusted key and matches this release. When false the UI may
    /// only open the release page: <see cref="UpdateService.DownloadAndLaunchUpdateAsync"/> refuses to download anything.
    /// </summary>
    public bool CanAutoInstall { get; init; }

    /// <summary>Why auto-install is unavailable (Russian, for the UI); null when <see cref="CanAutoInstall"/> is true.</summary>
    public string? VerificationMessage { get; init; }

    internal string? ManifestUrl { get; init; }
    internal string? SignatureUrl { get; init; }
}

/// <summary>
/// GitHub Releases auto-updater secured by a signed release manifest (docs/RELEASE_SIGNING.md).
/// Check: the GitHub API (or the releases/latest redirect when rate-limited) yields the tag and asset URLs; a newer
/// release is auto-installable only if release-manifest.json verifies against <see cref="UpdateVerifier.TrustedManifestKeys"/>.
/// Install: manifest and signature are fetched and verified again, the asset is streamed into a unique *.part file
/// (https + allowed host on every redirect hop, size, SHA-256, PE header, optional Authenticode) and only then moved to
/// its final name and handed to a detached PowerShell script. Portable swaps keep a backup and roll back unless the new
/// build reports a healthy start (<see cref="ReportHealthyStartup"/>).
/// </summary>
public static class UpdateService
{
    public const string RepoOwner = "astarkulov";
    public const string RepoName = "z-overlay";
    public const string LatestApiUrl = $"https://api.github.com/repos/{RepoOwner}/{RepoName}/releases/latest";
    public const string ReleasesPageUrl = $"https://github.com/{RepoOwner}/{RepoName}/releases/latest";

    /// <summary>The portable updater starts the new build with "--post-update &lt;token&gt;".</summary>
    public const string PostUpdateArgument = "--post-update";

    private const string DownloadBaseUrl = $"https://github.com/{RepoOwner}/{RepoName}/releases/download/";
    private const int MaxApiResponseBytes = 1024 * 1024;
    private const string LogArea = "Update";
    private const string ManualOnlyMessage = "Автоустановка недоступна — скачай обновление со страницы релиза.";
    private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(60);

    /// <summary>%TEMP%\ApexHUD-Update: partial downloads, verified files and post-update health markers.</summary>
    public static string StagingDirectory => Path.Combine(Path.GetTempPath(), "ApexHUD-Update");

    private static readonly HttpClient ApiHttp = CreateHttpClient(TimeSpan.FromSeconds(8));
    private static readonly HttpClient DownloadHttp = CreateHttpClient(TimeSpan.FromSeconds(60)); // headers; body reads use StallTimeout

    private static HttpClient CreateHttpClient(TimeSpan timeout)
    {
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = false, // followed by hand so every hop is checked against the host whitelist
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
        };
        var client = new HttpClient(handler) { Timeout = timeout };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"Z-Overlay-ApexHUD/{CurrentVersionString}");
        return client;
    }

    public static Version CurrentVersion
    {
        get
        {
            var v = Assembly.GetExecutingAssembly().GetName().Version;
            if (v == null) return new Version(1, 0, 0);
            return new Version(v.Major, v.Minor, Math.Max(0, v.Build));
        }
    }

    public static string CurrentVersionString =>
        $"{CurrentVersion.Major}.{CurrentVersion.Minor}.{CurrentVersion.Build}";

    public static bool IsInstalledBuild()
    {
        string? exePath = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exePath)) return false;
        string? dir = Path.GetDirectoryName(exePath);
        if (string.IsNullOrEmpty(dir)) return false;
        return File.Exists(Path.Combine(dir, "unins000.exe"));
    }

    public static Task<UpdateCheckResult> CheckForUpdateAsync(CancellationToken ct = default) =>
        CheckForUpdateAsync(ApiHttp, UpdateVerifier.TrustedManifestKeys, CurrentVersion, ct);

    internal static async Task<UpdateCheckResult> CheckForUpdateAsync(HttpClient http, IReadOnlyList<string> trustedKeys,
        Version current, CancellationToken ct)
    {
        try
        {
            var (release, error) = await GetLatestReleaseAsync(http, ct).ConfigureAwait(false);
            if (release == null) return Failed(current, error);
            if (!TryParseTagVersion(release.Tag, out var latest))
                return Failed(current, $"Не удалось распознать версию релиза ({release.Tag})");

            bool newer = latest > current;
            UpdateManifest? manifest = null;
            string? problem = null;
            if (newer)
            {
                try
                {
                    manifest = await FetchVerifiedManifestAsync(http, release.Url(UpdateManifest.FileName),
                        release.Url(UpdateManifest.SignatureFileName), release.Tag, trustedKeys, current, ct).ConfigureAwait(false);
                    if (!manifest.Assets.Any(a => Uri.TryCreate(release.Url(a.Name), UriKind.Absolute, out var u) && UpdateVerifier.IsAllowedDownloadUri(u)))
                        throw new UpdateVerificationException(UpdateFailure.AssetMissing, "no file listed in the manifest is attached to the release");
                }
                catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    manifest = null;
                    problem = ExplainCheckFailure(e);
                }
            }

            return new UpdateCheckResult
            {
                Success = true,
                UpdateAvailable = newer,
                CurrentVersion = current,
                LatestVersion = latest,
                LatestTag = release.Tag,
                ReleaseUrl = SafeReleasePage(release.PageUrl),
                ReleaseNotes = release.Notes,
                CanAutoInstall = manifest != null,
                VerificationMessage = problem,
                ManifestUrl = release.Url(UpdateManifest.FileName),
                SignatureUrl = release.Url(UpdateManifest.SignatureFileName),
                PortableUrl = release.Url(UpdateVerifier.PortableAssetName),
                PortableSize = manifest?.FindAsset(UpdateManifest.KindPortable)?.Size ?? 0,
                InstallerUrl = release.Url(UpdateVerifier.InstallerAssetName(UpdateManifest.FormatVersion(latest))),
                InstallerSize = manifest?.FindAsset(UpdateManifest.KindInstaller)?.Size ?? 0
            };
        }
        catch (OperationCanceledException)
        {
            return Failed(current, "Таймаут подключения к GitHub");
        }
        catch (Exception ex)
        {
            return Failed(current, ex.Message);
        }
    }

    private static UpdateCheckResult Failed(Version current, string? message) =>
        new() { Success = false, CurrentVersion = current, ErrorMessage = message };

    private sealed record ReleaseInfo(string Tag, string PageUrl, string Notes, IReadOnlyDictionary<string, string> Assets)
    {
        public string? Url(string assetName) => Assets.TryGetValue(assetName, out var url) ? url : null;
    }

    private static async Task<(ReleaseInfo? Release, string? Error)> GetLatestReleaseAsync(HttpClient http, CancellationToken ct)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, LatestApiUrl);
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (response.IsSuccessStatusCode)
            return (ParseReleaseJson(await ReadCappedAsync(response.Content, MaxApiResponseBytes, ct).ConfigureAwait(false)), null);

        // Rate-limited API: fall back to the github.com/releases/latest redirect. Asset URLs are then derived from the
        // tag, which is safe because nothing is trusted until the signed manifest verifies.
        if ((response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests) &&
            await GetLatestViaRedirectAsync(http, ct).ConfigureAwait(false) is { } fallback)
            return (fallback, null);

        return (null, $"GitHub HTTP {(int)response.StatusCode}");
    }

    private static ReleaseInfo ParseReleaseJson(byte[] json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var assets = new Dictionary<string, string>(StringComparer.Ordinal);
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("assets", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in list.EnumerateArray())
            {
                string name = Str(asset, "name"), url = Str(asset, "browser_download_url");
                if (name.Length > 0 && url.Length > 0) assets.TryAdd(name, url);
            }
        }
        return new ReleaseInfo(Str(root, "tag_name"), Str(root, "html_url"), Str(root, "body"), assets);

        static string Str(JsonElement e, string name) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
    }

    private static async Task<ReleaseInfo?> GetLatestViaRedirectAsync(HttpClient http, CancellationToken ct)
    {
        try
        {
            using var response = await http.SendAsync(new HttpRequestMessage(HttpMethod.Get, ReleasesPageUrl),
                HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (response.Headers.Location is not { } location) return null;
            if (!location.IsAbsoluteUri) location = new Uri(new Uri(ReleasesPageUrl), location);

            const string tagPath = $"/{RepoOwner}/{RepoName}/releases/tag/";
            if (!UpdateVerifier.IsAllowedDownloadUri(location) || !location.AbsolutePath.StartsWith(tagPath, StringComparison.OrdinalIgnoreCase))
                return null;
            string tag = Uri.UnescapeDataString(location.AbsolutePath[tagPath.Length..].TrimEnd('/'));
            if (!tag.StartsWith('v') || !UpdateManifest.TryParseVersion(tag[1..], out _)) return null;

            string[] names = [UpdateManifest.FileName, UpdateManifest.SignatureFileName, UpdateVerifier.PortableAssetName, UpdateVerifier.InstallerAssetName(tag[1..])];
            return new ReleaseInfo(tag, location.AbsoluteUri, "", names.ToDictionary(n => n, n => DownloadBaseUrl + tag + "/" + n, StringComparer.Ordinal));
        }
        catch (HttpRequestException)
        {
            return null;
        }
    }

    public static bool TryParseTagVersion(string? tag, out Version version)
    {
        version = new Version(0, 0, 0);
        if (string.IsNullOrWhiteSpace(tag)) return false;

        string clean = tag.Trim();
        if (clean.StartsWith("v", StringComparison.OrdinalIgnoreCase))
            clean = clean[1..];

        int dash = clean.IndexOf('-');
        if (dash >= 0) clean = clean[..dash];

        if (!Version.TryParse(clean, out var parsed)) return false;
        version = new Version(parsed.Major, parsed.Minor, Math.Max(0, parsed.Build));
        return true;
    }

    /// <summary>
    /// Downloads the verified update (installer for installed copies, ApexHUD.exe for writable portable copies), hands it
    /// to a detached PowerShell script and returns true when the caller should exit. Refuses to download anything unless
    /// the check result says <see cref="UpdateCheckResult.CanAutoInstall"/>; the manifest is verified again regardless.
    /// </summary>
    public static async Task<(bool ReadyToExit, string? ErrorMessage)> DownloadAndLaunchUpdateAsync(
        UpdateCheckResult info,
        IProgress<(double Progress, long DownloadedBytes, long TotalBytes)>? progress,
        CancellationToken ct = default)
    {
        if (!info.UpdateAvailable || !info.CanAutoInstall)
            return (false, info.VerificationMessage ?? ManualOnlyMessage);

        string? exePath = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exePath) || !File.Exists(exePath))
            return (false, "Не удалось определить путь текущего ApexHUD.exe.");

        string? exeDir = Path.GetDirectoryName(exePath);
        bool preferPortable = !IsInstalledBuild() && !string.IsNullOrEmpty(exeDir) && CanWriteDirectory(exeDir);

        try
        {
            var staged = await DownloadVerifiedUpdateAsync(DownloadHttp, UpdateVerifier.TrustedManifestKeys, CurrentVersion,
                info, preferPortable, StagingDirectory, progress, ct).ConfigureAwait(false);
            RunDetachedPowerShell(staged.Kind == UpdateManifest.KindInstaller ? InstallerScript : PortableScript, staged, exePath);
            return (true, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return (false, "Обновление отменено.");
        }
        catch (UpdateVerificationException e)
        {
            Log.Warn(LogArea, $"update refused ({e.Failure}): {e.Message}");
            return (false, Describe(e.Failure));
        }
        catch (Exception e)
        {
            Log.Error(LogArea, "update failed", e);
            return (false, $"Ошибка обновления: {e.Message}");
        }
    }

    internal sealed record StagedUpdate(string Path, string Kind, string Sha256, string Token);

    /// <summary>Verifies the manifest again (the check result is only a hint), then downloads and verifies one asset.</summary>
    internal static async Task<StagedUpdate> DownloadVerifiedUpdateAsync(HttpClient http, IReadOnlyList<string> trustedKeys,
        Version current, UpdateCheckResult info, bool preferPortable, string stagingDir,
        IProgress<(double Progress, long DownloadedBytes, long TotalBytes)>? progress, CancellationToken ct)
    {
        var manifest = await FetchVerifiedManifestAsync(http, info.ManifestUrl, info.SignatureUrl, info.LatestTag,
            trustedKeys, current, ct).ConfigureAwait(false);
        var asset = (preferPortable ? manifest.FindAsset(UpdateManifest.KindPortable) : null)
            ?? manifest.FindAsset(UpdateManifest.KindInstaller)
            ?? throw new UpdateVerificationException(UpdateFailure.AssetMissing, "the manifest has no file for this kind of installation");
        string url = (asset.Kind == UpdateManifest.KindPortable ? info.PortableUrl : info.InstallerUrl)
            ?? throw new UpdateVerificationException(UpdateFailure.AssetMissing, $"the release has no download URL for {asset.Name}");

        string token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        string path = await DownloadAssetAsync(http, url, asset, manifest.Authenticode, stagingDir, token, progress, ct).ConfigureAwait(false);
        return new StagedUpdate(path, asset.Kind, asset.Sha256, token);
    }

    private static async Task<UpdateManifest> FetchVerifiedManifestAsync(HttpClient http, string? manifestUrl, string? signatureUrl,
        string releaseTag, IReadOnlyList<string> trustedKeys, Version current, CancellationToken ct)
    {
        if (trustedKeys.Count == 0)
            throw new UpdateVerificationException(UpdateFailure.NoTrustedKeys, "no trusted manifest keys are embedded in this build");
        if (manifestUrl == null || signatureUrl == null)
            throw new UpdateVerificationException(UpdateFailure.ManifestMissing, $"the release has no {UpdateManifest.FileName} and {UpdateManifest.SignatureFileName}");

        byte[] manifest = await DownloadSmallAsync(http, manifestUrl, UpdateManifest.MaxManifestBytes, ct).ConfigureAwait(false);
        byte[] signature = await DownloadSmallAsync(http, signatureUrl, UpdateManifest.MaxSignatureBytes, ct).ConfigureAwait(false);
        return UpdateVerifier.VerifyManifest(manifest, signature, trustedKeys, current, releaseTag);
    }

    /// <summary>
    /// Streams the asset into a unique *.part file while hashing it, then checks size, SHA-256, PE header and optional
    /// Authenticode. Only a file that passed everything is moved (atomically) to its final name; otherwise, including on
    /// cancellation, the .part file is deleted.
    /// </summary>
    private static async Task<string> DownloadAssetAsync(HttpClient http, string url, UpdateManifestAsset asset,
        UpdateManifestAuthenticode? authenticode, string stagingDir, string token,
        IProgress<(double Progress, long DownloadedBytes, long TotalBytes)>? progress, CancellationToken ct)
    {
        Directory.CreateDirectory(stagingDir);
        string partPath = Path.Combine(stagingDir, token + ".part");
        string finalPath = Path.Combine(stagingDir, $"{token}-{asset.Name}"); // asset.Name is whitelisted
        bool verified = false;
        try
        {
            using (var response = await GetWithCheckedRedirectsAsync(http, url, ct).ConfigureAwait(false))
            {
                if (response.Content.Headers.ContentLength is long announced && announced != asset.Size)
                    throw new UpdateVerificationException(UpdateFailure.SizeMismatch, $"the server announces {announced} bytes, the manifest {asset.Size}");

                using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                long received = 0;
                await using (var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
                await using (var target = new FileStream(partPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                {
                    var buffer = new byte[81920];
                    int read;
                    while ((read = await ReadWithStallTimeoutAsync(source, buffer, ct).ConfigureAwait(false)) > 0)
                    {
                        received += read;
                        if (received > asset.Size)
                            throw new UpdateVerificationException(UpdateFailure.SizeMismatch, $"the download is larger than the manifest size {asset.Size}");
                        sha256.AppendData(buffer, 0, read);
                        await target.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                        progress?.Report(((double)received / asset.Size, received, asset.Size));
                    }
                }

                if (received != asset.Size)
                    throw new UpdateVerificationException(UpdateFailure.SizeMismatch, $"downloaded {received} bytes, the manifest says {asset.Size}");
                if (Convert.ToHexStringLower(sha256.GetHashAndReset()) != asset.Sha256)
                    throw new UpdateVerificationException(UpdateFailure.HashMismatch, $"the SHA-256 of {asset.Name} does not match the manifest");
            }

            UpdateVerifier.VerifyExecutable(partPath, asset.Kind);
            if (authenticode != null) UpdateVerifier.VerifyAuthenticode(partPath, authenticode);
            File.Move(partPath, finalPath);
            verified = true;
            return finalPath;
        }
        finally
        {
            if (!verified) TryDelete(partPath);
        }
    }

    private static async Task<byte[]> DownloadSmallAsync(HttpClient http, string url, int maxBytes, CancellationToken ct)
    {
        using var response = await GetWithCheckedRedirectsAsync(http, url, ct).ConfigureAwait(false);
        return await ReadCappedAsync(response.Content, maxBytes, ct).ConfigureAwait(false);
    }

    /// <summary>GET with redirects followed by hand (at most 5); every hop must pass <see cref="UpdateVerifier.IsAllowedDownloadUri"/>.</summary>
    private static async Task<HttpResponseMessage> GetWithCheckedRedirectsAsync(HttpClient http, string url, CancellationToken ct)
    {
        Uri.TryCreate(url, UriKind.Absolute, out Uri? uri);
        for (int redirects = 0; ; redirects++)
        {
            if (uri == null || !UpdateVerifier.IsAllowedDownloadUri(uri))
                throw new UpdateVerificationException(UpdateFailure.UrlNotAllowed, $"blocked download URL '{uri?.GetLeftPart(UriPartial.Path) ?? url}'");

            var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.Accept.ParseAdd("application/octet-stream");
            var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308)
            {
                Uri? location = response.Headers.Location;
                response.Dispose();
                if (redirects >= UpdateVerifier.MaxRedirects)
                    throw new UpdateVerificationException(UpdateFailure.TooManyRedirects, $"more than {UpdateVerifier.MaxRedirects} redirects");
                uri = location == null ? null : location.IsAbsoluteUri ? location : new Uri(uri, location);
                continue;
            }
            if (response.IsSuccessStatusCode) return response;

            response.Dispose();
            throw new UpdateVerificationException(UpdateFailure.DownloadFailed, $"HTTP {(int)response.StatusCode} for {uri.GetLeftPart(UriPartial.Path)}");
        }
    }

    private static async Task<byte[]> ReadCappedAsync(HttpContent content, int maxBytes, CancellationToken ct)
    {
        if (content.Headers.ContentLength > maxBytes)
            throw new UpdateVerificationException(UpdateFailure.TooLarge, $"the response is larger than {maxBytes} bytes");
        await using var source = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var result = new MemoryStream();
        var buffer = new byte[16 * 1024];
        int read;
        while ((read = await ReadWithStallTimeoutAsync(source, buffer, ct).ConfigureAwait(false)) > 0)
        {
            if (result.Length + read > maxBytes)
                throw new UpdateVerificationException(UpdateFailure.TooLarge, $"the response is larger than {maxBytes} bytes");
            result.Write(buffer, 0, read);
        }
        return result.ToArray();
    }

    /// <summary>HttpClient.Timeout does not cover reading the body: fail if the connection stalls instead of hanging forever.</summary>
    private static async Task<int> ReadWithStallTimeoutAsync(Stream source, byte[] buffer, CancellationToken ct)
    {
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stall.CancelAfter(StallTimeout);
        try
        {
            return await source.ReadAsync(buffer, stall.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new UpdateVerificationException(UpdateFailure.DownloadFailed, $"no data received for {StallTimeout.TotalSeconds:0} s");
        }
    }

    private static string ExplainCheckFailure(Exception e)
    {
        if (e is UpdateVerificationException v)
        {
            if (v.Failure == UpdateFailure.NoTrustedKeys) Log.Info(LogArea, "auto-install disabled: no trusted manifest key in this build");
            else Log.Warn(LogArea, $"auto-install blocked ({v.Failure}): {v.Message}");
            return Describe(v.Failure);
        }
        Log.Warn(LogArea, $"release manifest check failed: {e.GetType().Name}: {e.Message}");
        return "Не удалось проверить манифест релиза — автоустановка недоступна, открой страницу релиза.";
    }

    private static string Describe(UpdateFailure failure) => failure switch
    {
        UpdateFailure.NoTrustedKeys => "Автоустановка выключена: в эту сборку ещё не встроен ключ проверки подписи релизов. Скачай обновление со страницы релиза.",
        UpdateFailure.ManifestMissing => "В релизе нет подписанного манифеста — автоустановка недоступна, скачай обновление со страницы релиза.",
        UpdateFailure.SignatureInvalid => "Подпись манифеста релиза не прошла проверку — автоустановка заблокирована.",
        UpdateFailure.ManifestInvalid => "Манифест релиза повреждён или имеет неизвестный формат — автоустановка заблокирована.",
        UpdateFailure.TagMismatch or UpdateFailure.VersionNotNewer => "Манифест не соответствует релизу (версия или тег) — автоустановка заблокирована.",
        UpdateFailure.VersionTooOld => "Эта версия слишком старая для автообновления — скачай новую версию со страницы релиза.",
        UpdateFailure.AssetNotAllowed or UpdateFailure.AssetMissing => "В релизе нет подходящего файла обновления — скачай его со страницы релиза.",
        UpdateFailure.UrlNotAllowed or UpdateFailure.TooManyRedirects => "Ссылка на файл обновления ведёт на недоверенный адрес — загрузка остановлена.",
        UpdateFailure.SizeMismatch or UpdateFailure.HashMismatch => "Скачанный файл не совпадает с подписанным манифестом — он удалён и не будет запущен.",
        UpdateFailure.NotExecutable or UpdateFailure.WrongArchitecture => "Скачанный файл не является программой для Windows x64 — он удалён и не будет запущен.",
        UpdateFailure.AuthenticodeFailed => "Цифровая подпись файла обновления не прошла проверку — он удалён и не будет запущен.",
        _ => "Не удалось скачать файл обновления. Проверь подключение или скачай обновление со страницы релиза."
    };

    /// <summary>
    /// Call once the UI is up. When the portable updater started this build with "--post-update &lt;token&gt;", writes
    /// %TEMP%\ApexHUD-Update\&lt;token&gt;.ok so the updater keeps the new version instead of rolling back.
    /// </summary>
    public static void ReportHealthyStartup(string[] args) => ReportHealthyStartup(args, StagingDirectory);

    internal static bool ReportHealthyStartup(string[] args, string stagingDir)
    {
        int i = Array.FindIndex(args, a => string.Equals(a, PostUpdateArgument, StringComparison.OrdinalIgnoreCase));
        if (i < 0 || i + 1 >= args.Length || !IsValidToken(args[i + 1])) return false;
        try
        {
            Directory.CreateDirectory(stagingDir);
            File.WriteAllText(MarkerPath(stagingDir, args[i + 1]), CurrentVersionString);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Warn(LogArea, "could not write the post-update health marker: " + e.Message);
            return false;
        }
    }

    internal static bool IsValidToken(string? token) => token is { Length: 32 } && token.All(char.IsAsciiHexDigit);

    private static string MarkerPath(string stagingDir, string token) => Path.Combine(stagingDir, token.ToLowerInvariant() + ".ok");

    // Detached updater scripts. Values arrive in APEXHUD_UPDATE_* environment variables (no quoting issues), and the
    // SHA-256 is checked again right before use, so only the exact verified file is ever run or copied.
    private const string InstallerScript = """
        $ErrorActionPreference = 'Stop'
        $file = $env:APEXHUD_UPDATE_FILE
        $target = $env:APEXHUD_UPDATE_TARGET
        for ($i = 0; $i -lt 60; $i++) { if (-not (Get-Process -Id ([int]$env:APEXHUD_UPDATE_PID) -ErrorAction SilentlyContinue)) { break }; Start-Sleep -Milliseconds 200 }
        Start-Sleep -Milliseconds 250
        $verified = $false
        try { $verified = (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash -eq $env:APEXHUD_UPDATE_SHA256 } catch { }
        if ($verified) {
          try { Start-Process -FilePath $file -ArgumentList '/SILENT','/SUPPRESSMSGBOXES','/NORESTART','/CLOSEAPPLICATIONS' -Wait } catch { }
        }
        Remove-Item -LiteralPath $file -Force -ErrorAction SilentlyContinue
        if (Test-Path -LiteralPath $target) { try { Start-Process -FilePath $target } catch { } }
        """;

    // Portable swap: back up the current exe, copy the new one over it, start it with --post-update <token> and wait up
    // to 30 s for <token>.ok (ReportHealthyStartup). If it exits early or never reports, restore the backup and start it.
    private const string PortableScript = """
        $ErrorActionPreference = 'Stop'
        $file = $env:APEXHUD_UPDATE_FILE
        $target = $env:APEXHUD_UPDATE_TARGET
        $marker = $env:APEXHUD_UPDATE_MARKER
        $backup = $target + '.bak'
        function Copy-WithRetry([string]$from, [string]$to) {
          for ($i = 0; $i -lt 25; $i++) { try { Copy-Item -LiteralPath $from -Destination $to -Force; return $true } catch { Start-Sleep -Milliseconds 300 } }
          return $false
        }
        function Start-Target([string[]]$arguments) {
          try {
            if ($arguments.Count -gt 0) { return Start-Process -FilePath $target -ArgumentList $arguments -PassThru }
            return Start-Process -FilePath $target -PassThru
          } catch { return $null }
        }
        for ($i = 0; $i -lt 60; $i++) { if (-not (Get-Process -Id ([int]$env:APEXHUD_UPDATE_PID) -ErrorAction SilentlyContinue)) { break }; Start-Sleep -Milliseconds 200 }
        Start-Sleep -Milliseconds 250
        $verified = $false
        try { $verified = (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash -eq $env:APEXHUD_UPDATE_SHA256 } catch { }
        if (-not $verified -or -not (Copy-WithRetry $target $backup)) {
          Remove-Item -LiteralPath $file -Force -ErrorAction SilentlyContinue
          Start-Target @() | Out-Null; exit 1
        }
        if (-not (Copy-WithRetry $file $target)) {
          if (Copy-WithRetry $backup $target) { Remove-Item -LiteralPath $backup -Force -ErrorAction SilentlyContinue }
          Remove-Item -LiteralPath $file -Force -ErrorAction SilentlyContinue
          Start-Target @() | Out-Null; exit 1
        }
        Remove-Item -LiteralPath $marker -Force -ErrorAction SilentlyContinue
        $p = Start-Target @('--post-update', $env:APEXHUD_UPDATE_TOKEN)
        $healthy = $false
        for ($i = 0; $i -lt 120; $i++) {
          if (Test-Path -LiteralPath $marker) { $healthy = $true; break }
          if ($null -eq $p -or $p.HasExited) { break }
          Start-Sleep -Milliseconds 250
        }
        if ($healthy -or (Test-Path -LiteralPath $marker)) {
          Remove-Item -LiteralPath $marker, $backup, $file -Force -ErrorAction SilentlyContinue
          exit 0
        }
        if ($null -ne $p -and -not $p.HasExited) { try { Stop-Process -Id $p.Id -Force; $p.WaitForExit(5000) | Out-Null } catch { } }
        if (Copy-WithRetry $backup $target) { Remove-Item -LiteralPath $backup -Force -ErrorAction SilentlyContinue }
        Remove-Item -LiteralPath $file -Force -ErrorAction SilentlyContinue
        Start-Target @() | Out-Null
        exit 2
        """;

    private static void RunDetachedPowerShell(string script, StagedUpdate staged, string targetExe)
    {
        var psi = new ProcessStartInfo
        {
            // Absolute path: never pick up a planted powershell.exe from the app folder or PATH.
            FileName = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"),
            // -EncodedCommand also works under the Restricted execution policy.
            Arguments = "-NoProfile -NonInteractive -WindowStyle Hidden -EncodedCommand " + Convert.ToBase64String(Encoding.Unicode.GetBytes(script)),
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.Environment["APEXHUD_UPDATE_FILE"] = staged.Path;
        psi.Environment["APEXHUD_UPDATE_SHA256"] = staged.Sha256;
        psi.Environment["APEXHUD_UPDATE_TARGET"] = targetExe;
        psi.Environment["APEXHUD_UPDATE_PID"] = Environment.ProcessId.ToString(CultureInfo.InvariantCulture);
        psi.Environment["APEXHUD_UPDATE_TOKEN"] = staged.Token;
        psi.Environment["APEXHUD_UPDATE_MARKER"] = MarkerPath(Path.GetDirectoryName(staged.Path) ?? StagingDirectory, staged.Token);
        Process.Start(psi)?.Dispose();
    }

    /// <summary>Opens a release page in the browser. Only https://github.com URLs are shell-opened; anything else falls back to the latest release.</summary>
    public static void OpenReleasesPage(string? url = null)
    {
        try
        {
            Process.Start(new ProcessStartInfo { FileName = SafeReleasePage(url), UseShellExecute = true });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or PlatformNotSupportedException)
        {
            Log.Warn("Update", "Could not open the release page in the browser: " + ex.Message);
        }
    }

    private static string SafeReleasePage(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort &&
        string.Equals(uri.IdnHost, "github.com", StringComparison.OrdinalIgnoreCase)
            ? uri.AbsoluteUri
            : ReleasesPageUrl;

    private static bool CanWriteDirectory(string dir)
    {
        try
        {
            string probe = Path.Combine(dir, $".apexhud_write_{Guid.NewGuid():N}.tmp");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or NotSupportedException)
        {
            return false; // the answer: not writable
        }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn("Update", "Could not delete an update file: " + ex.Message);
        }
    }
}
