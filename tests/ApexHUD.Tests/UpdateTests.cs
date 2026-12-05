using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using ApexHUD.Core.Updates;

namespace ApexHUD.Tests;

/// <summary>
/// Auto-update security (audit finding A2-26). Throwaway ECDSA keys are generated per test, the network is a fake
/// HttpMessageHandler, and expected values (hashes, signatures, PE images) are built here with the BCL directly,
/// never with the code under test.
/// </summary>
public sealed class UpdateTests : IDisposable
{
    private const string Tag = "v1.4.0";
    private const string InstallerName = "Z-Overlay-Setup-v1.4.0.exe";
    private const string ReleaseBase = "https://github.com/astarkulov/z-overlay/releases/download/v1.4.0/";
    private static readonly Version Current = new(1, 3, 0);

    private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ApexHUD.UpdateTests-" + Guid.NewGuid().ToString("N"));

    public UpdateTests()
    {
        ApexHUD.Core.Diagnostics.Log.FilePath = null;
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        _key.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private string[] Keys => [Convert.ToBase64String(_key.ExportSubjectPublicKeyInfo())];

    // ---------------------------------------------------------------- end-to-end flow (check + download)

    [Fact]
    public async Task Valid_signed_release_is_auto_installable_and_downloads_the_verified_file()
    {
        var release = Publish();
        var check = await CheckAsync(release.Net);
        Assert.True(check.Success);
        Assert.True(check.UpdateAvailable);
        Assert.True(check.CanAutoInstall, check.VerificationMessage);
        Assert.Null(check.VerificationMessage);
        Assert.Equal(release.Portable.Length, check.PortableSize);

        var progress = new List<double>();
        var staged = await UpdateService.DownloadVerifiedUpdateAsync(new HttpClient(release.Net), Keys, Current, check,
            preferPortable: true, _dir, new SyncProgress<(double Progress, long DownloadedBytes, long TotalBytes)>(p => progress.Add(p.Progress)),
            CancellationToken.None);

        Assert.Equal(UpdateManifest.KindPortable, staged.Kind);
        Assert.Equal(Sha256Hex(release.Portable), Sha256Hex(File.ReadAllBytes(staged.Path)));
        Assert.Equal(Sha256Hex(release.Portable), staged.Sha256);
        Assert.Matches("^[0-9a-f]{32}$", staged.Token);
        Assert.Equal(staged.Path, Assert.Single(Directory.GetFiles(_dir))); // the .part file is gone
        Assert.Equal(1.0, progress[^1]);
        Assert.All(release.Net.Requested, u => Assert.Contains(new Uri(u).Host,
            new[] { "api.github.com", "github.com", "release-assets.githubusercontent.com" }));
    }

    [Fact]
    public async Task Installed_build_gets_the_verified_installer()
    {
        var release = Publish();
        var check = await CheckAsync(release.Net);

        var staged = await DownloadAsync(release.Net, check, preferPortable: false);

        Assert.Equal(UpdateManifest.KindInstaller, staged.Kind);
        Assert.EndsWith("-" + InstallerName, staged.Path);
        Assert.Equal(Sha256Hex(release.Installer), Sha256Hex(File.ReadAllBytes(staged.Path)));
    }

    [Fact]
    public async Task Rate_limited_api_falls_back_to_the_release_redirect_and_still_verifies()
    {
        var release = Publish();
        release.Net.Status(UpdateService.LatestApiUrl, HttpStatusCode.Forbidden);
        release.Net.Redirect(UpdateService.ReleasesPageUrl, "https://github.com/astarkulov/z-overlay/releases/tag/v1.4.0");

        var check = await CheckAsync(release.Net);
        Assert.Equal(Tag, check.LatestTag);
        Assert.True(check.CanAutoInstall, check.VerificationMessage);

        var staged = await DownloadAsync(release.Net, check);
        Assert.Equal(Sha256Hex(release.Portable), Sha256Hex(File.ReadAllBytes(staged.Path)));
    }

    // ---------------------------------------------------------------- signature

    [Fact]
    public async Task Tampered_manifest_byte_fails_the_signature_check()
    {
        // Only one indentation space becomes a tab: same JSON meaning, different bytes.
        var release = Publish(tamper: m =>
        {
            var t = (byte[])m.Clone();
            t[Array.IndexOf(t, (byte)' ')] = (byte)'\t';
            return t;
        });

        var check = await CheckAsync(release.Net);
        Assert.True(check.UpdateAvailable);
        Assert.False(check.CanAutoInstall);
        Assert.False(string.IsNullOrWhiteSpace(check.VerificationMessage));

        Assert.Equal(UpdateFailure.SignatureInvalid, await FailureOf(() => DownloadAsync(release.Net, Info())));
        Assert.DoesNotContain(release.Net.Requested, u => u.Contains("ApexHUD.exe", StringComparison.Ordinal));
        Assert.Empty(Directory.GetFiles(_dir));
    }

    [Fact]
    public async Task Manifest_signed_with_an_untrusted_key_is_rejected()
    {
        using var attacker = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var release = Publish(signer: attacker);

        var check = await CheckAsync(release.Net);
        Assert.False(check.CanAutoInstall);
        Assert.Equal(UpdateFailure.SignatureInvalid, await FailureOf(() => DownloadAsync(release.Net, Info())));
        Assert.Empty(Directory.GetFiles(_dir));
    }

    [Fact]
    public void Signature_check_accepts_any_trusted_key_and_only_p256()
    {
        byte[] manifest = Encoding.UTF8.GetBytes(ManifestText(Asset("ApexHUD.exe", "portable", 100, Sha('a'))));
        byte[] signature = Sign(manifest);
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var p384 = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        using var rsa = RSA.Create(2048);
        string ours = Keys[0], theirs = Convert.ToBase64String(other.ExportSubjectPublicKeyInfo());

        Assert.True(UpdateVerifier.VerifySignature(manifest, signature, [theirs, "not base64!", ours])); // rotation
        Assert.False(UpdateVerifier.VerifySignature(manifest, signature, [theirs]));
        Assert.False(UpdateVerifier.VerifySignature(manifest, signature, []));
        Assert.False(UpdateVerifier.VerifySignature(manifest, Sign(manifest, p384), [Convert.ToBase64String(p384.ExportSubjectPublicKeyInfo())]));
        Assert.False(UpdateVerifier.VerifySignature(manifest, signature, [Convert.ToBase64String(rsa.ExportSubjectPublicKeyInfo())]));
        Assert.False(UpdateVerifier.VerifySignature(manifest, "not-base64"u8, [ours]));
        Assert.False(UpdateVerifier.VerifySignature(manifest, [], [ours]));
        Assert.False(UpdateVerifier.VerifySignature(manifest, new byte[UpdateManifest.MaxSignatureBytes + 1], [ours]));
    }

    [Fact]
    public async Task Empty_trusted_key_list_is_notify_only_and_never_downloads()
    {
        var release = Publish();

        var check = await CheckAsync(release.Net, keys: []);
        Assert.True(check.Success);
        Assert.True(check.UpdateAvailable);
        Assert.False(check.CanAutoInstall);
        Assert.Contains("ключ", check.VerificationMessage);
        Assert.Equal(UpdateService.LatestApiUrl, Assert.Single(release.Net.Requested)); // no manifest, no executable

        // The public entry point used by the Hub refuses before touching the network or the disk.
        var (ready, error) = await UpdateService.DownloadAndLaunchUpdateAsync(check, null);
        Assert.False(ready);
        Assert.Equal(check.VerificationMessage, error);

        Assert.Equal(UpdateFailure.NoTrustedKeys, await FailureOf(() => DownloadAsync(release.Net, Info(), keys: [])));
        Assert.Single(release.Net.Requested);
        Assert.Empty(Directory.GetFiles(_dir));
    }

    [Fact]
    public void Embedded_trusted_keys_are_valid_p256_public_keys()
    {
        // Passes while the list is empty (current state) and catches a malformed key once one is embedded.
        foreach (string key in UpdateVerifier.TrustedManifestKeys)
        {
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportSubjectPublicKeyInfo(Convert.FromBase64String(key), out _);
            Assert.Equal("1.2.840.10045.3.1.7", ecdsa.ExportParameters(false).Curve.Oid.Value);
        }
        Assert.Equal(UpdateVerifier.TrustedManifestKeys.Count, UpdateVerifier.TrustedManifestKeys.Distinct().Count());
    }

    // ---------------------------------------------------------------- release consistency

    [Fact]
    public async Task Release_without_a_manifest_is_notify_only()
    {
        var release = Publish(attachManifest: false);

        var check = await CheckAsync(release.Net);
        Assert.True(check.UpdateAvailable);
        Assert.False(check.CanAutoInstall);
        Assert.NotNull(check.VerificationMessage);
        Assert.Equal(UpdateFailure.ManifestMissing, await FailureOf(() => DownloadAsync(release.Net, check)));
        Assert.DoesNotContain(release.Net.Requested, u => u.Contains("ApexHUD.exe", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Manifest_of_another_release_is_rejected()
    {
        var release = Publish();
        release.Net.Serve(UpdateService.LatestApiUrl, ApiJson("v1.4.1", ["ApexHUD.exe", UpdateManifest.FileName, UpdateManifest.SignatureFileName]));

        var check = await CheckAsync(release.Net);
        Assert.True(check.UpdateAvailable);
        Assert.False(check.CanAutoInstall);
        Assert.Equal(UpdateFailure.TagMismatch, await FailureOf(() => DownloadAsync(release.Net, Info(tag: "v1.4.1"))));
    }

    [Fact]
    public void Manifest_version_must_be_newer_and_match_the_release_tag()
    {
        byte[] manifest = Encoding.UTF8.GetBytes(ManifestText(Asset("ApexHUD.exe", "portable", 100, Sha('a'))));
        byte[] signature = Sign(manifest);
        UpdateFailure Fails(Version current, string tag) => Assert.Throws<UpdateVerificationException>(
            () => UpdateVerifier.VerifyManifest(manifest, signature, Keys, current, tag)).Failure;

        Assert.Equal(UpdateFailure.VersionNotNewer, Fails(new Version(1, 4, 0), Tag)); // same version
        Assert.Equal(UpdateFailure.VersionNotNewer, Fails(new Version(2, 0, 0), Tag)); // downgrade
        Assert.Equal(UpdateFailure.TagMismatch, Fails(Current, "v1.4.1"));
        Assert.Equal(UpdateFailure.TagMismatch, Fails(Current, "v1.4.0-beta"));
        Assert.Equal("1.4.0", UpdateVerifier.VerifyManifest(manifest, signature, Keys, Current, Tag).VersionString);
    }

    [Fact]
    public void Minimum_version_blocks_auto_update_from_older_builds()
    {
        byte[] manifest = Encoding.UTF8.GetBytes(ManifestText(Asset("ApexHUD.exe", "portable", 100, Sha('a')),
            extra: "\n  \"minimumVersion\": \"1.3.5\","));
        byte[] signature = Sign(manifest);

        Assert.Equal(UpdateFailure.VersionTooOld, Assert.Throws<UpdateVerificationException>(
            () => UpdateVerifier.VerifyManifest(manifest, signature, Keys, new Version(1, 3, 0), Tag)).Failure);
        Assert.Equal(new Version(1, 3, 5), UpdateVerifier.VerifyManifest(manifest, signature, Keys, new Version(1, 3, 5), Tag).MinimumVersion);
    }

    [Theory]
    [InlineData("Evil.exe", "portable")]
    [InlineData("Z-Overlay-Setup-v9.9.9.exe", "installer")]
    [InlineData("ApexHUD.exe", "installer")]
    [InlineData(InstallerName, "portable")]
    public void Asset_outside_the_whitelist_is_rejected(string name, string kind)
    {
        byte[] manifest = Encoding.UTF8.GetBytes(ManifestText(Asset(name, kind, 100, Sha('a'))));

        var e = Assert.Throws<UpdateVerificationException>(() => UpdateVerifier.VerifyManifest(manifest, Sign(manifest), Keys, Current, Tag));
        Assert.Equal(UpdateFailure.AssetNotAllowed, e.Failure);
    }

    // ---------------------------------------------------------------- downloaded bytes

    [Fact]
    public async Task Hash_mismatch_is_rejected_and_nothing_is_left_on_disk()
    {
        var release = Publish();
        byte[] evil = (byte[])release.Portable.Clone();
        evil[^1] ^= 0xFF; // same size and PE header, different content
        release.Net.Serve(CdnUrl("ApexHUD.exe"), evil);

        Assert.Equal(UpdateFailure.HashMismatch, await FailureOf(() => DownloadAsync(release.Net, Info())));
        Assert.Empty(Directory.GetFiles(_dir));
    }

    [Theory]
    [InlineData(+1, false)]
    [InlineData(-1, false)]
    [InlineData(+1, true)]
    [InlineData(-1, true)]
    public async Task Size_mismatch_is_rejected(int delta, bool withoutContentLength)
    {
        var release = Publish();
        var served = new byte[release.Portable.Length + delta];
        Array.Copy(release.Portable, served, Math.Min(served.Length, release.Portable.Length));
        release.Net.Serve(CdnUrl("ApexHUD.exe"), () => withoutContentLength ? new StreamContent(new TestStream(served)) : new ByteArrayContent(served));

        Assert.Equal(UpdateFailure.SizeMismatch, await FailureOf(() => DownloadAsync(release.Net, Info())));
        Assert.Empty(Directory.GetFiles(_dir));
    }

    [Fact]
    public async Task Oversized_manifest_or_signature_downloads_are_refused()
    {
        var release = Publish();
        release.Net.Serve(CdnUrl(UpdateManifest.FileName), new byte[UpdateManifest.MaxManifestBytes + 1]);
        Assert.Equal(UpdateFailure.TooLarge, await FailureOf(() => DownloadAsync(release.Net, Info())));

        release.Net.Serve(CdnUrl(UpdateManifest.FileName), () => new StreamContent(new TestStream(new byte[UpdateManifest.MaxManifestBytes + 1])));
        Assert.Equal(UpdateFailure.TooLarge, await FailureOf(() => DownloadAsync(release.Net, Info())));

        release = Publish();
        release.Net.Serve(CdnUrl(UpdateManifest.SignatureFileName), new byte[UpdateManifest.MaxSignatureBytes + 1]);
        Assert.Equal(UpdateFailure.TooLarge, await FailureOf(() => DownloadAsync(release.Net, Info())));
    }

    [Fact]
    public async Task Non_executable_file_is_rejected_even_when_the_manifest_matches()
    {
        var release = Publish(portable: Encoding.UTF8.GetBytes(new string('x', 4096)));

        Assert.Equal(UpdateFailure.NotExecutable, await FailureOf(() => DownloadAsync(release.Net, Info())));
        Assert.Empty(Directory.GetFiles(_dir));
    }

    [Fact]
    public async Task X86_portable_executable_is_rejected()
    {
        var release = Publish(portable: FakePe(machine: 0x014C, magic: 0x10B, characteristics: 0x0102));

        Assert.Equal(UpdateFailure.WrongArchitecture, await FailureOf(() => DownloadAsync(release.Net, Info())));
        Assert.Empty(Directory.GetFiles(_dir));
    }

    [Theory]
    [InlineData(0x8664, 0x20B, 0x0022, "portable", null)]
    [InlineData(0x8664, 0x20B, 0x0022, "installer", null)]
    [InlineData(0x014C, 0x10B, 0x0102, "installer", null)] // Inno Setup builds a 32-bit setup loader by default
    [InlineData(0x014C, 0x10B, 0x0102, "portable", UpdateFailure.WrongArchitecture)]
    [InlineData(0xAA64, 0x20B, 0x0022, "portable", UpdateFailure.WrongArchitecture)] // ARM64
    [InlineData(0xAA64, 0x20B, 0x0022, "installer", UpdateFailure.WrongArchitecture)]
    [InlineData(0x8664, 0x10B, 0x0022, "portable", UpdateFailure.WrongArchitecture)] // AMD64 machine with a PE32 header
    [InlineData(0x8664, 0x20B, 0x2022, "portable", UpdateFailure.NotExecutable)]     // a DLL
    [InlineData(0x8664, 0x20B, 0x0020, "portable", UpdateFailure.NotExecutable)]     // not marked executable
    public void Pe_header_rules(int machine, int magic, int characteristics, string kind, UpdateFailure? expected)
    {
        string path = Path.Combine(_dir, "image.part");
        File.WriteAllBytes(path, FakePe((ushort)machine, (ushort)magic, (ushort)characteristics));

        var error = Record.Exception(() => UpdateVerifier.VerifyExecutable(path, kind));

        Assert.Equal(expected, (error as UpdateVerificationException)?.Failure);
        if (expected == null) Assert.Null(error);
    }

    [Fact]
    public async Task Cancellation_mid_download_leaves_no_part_and_no_final_file()
    {
        var release = Publish();
        using var cts = new CancellationTokenSource();
        release.Net.Serve(CdnUrl("ApexHUD.exe"), () => new StreamContent(
            new TestStream(release.Portable, chunk: 4096, beforeRead: n => { if (n == 3) cts.Cancel(); })));
        var received = new List<long>();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => UpdateService.DownloadVerifiedUpdateAsync(
            new HttpClient(release.Net), Keys, Current, Info(), preferPortable: true, _dir,
            new SyncProgress<(double Progress, long DownloadedBytes, long TotalBytes)>(p => received.Add(p.DownloadedBytes)), cts.Token));

        Assert.Equal(new long[] { 4096, 8192 }, received); // really stopped in the middle
        Assert.Empty(Directory.GetFiles(_dir));
    }

    [Fact]
    public async Task Manifest_requiring_authenticode_rejects_an_unsigned_download()
    {
        byte[] portable = FakePe();
        string text = ManifestText(Asset("ApexHUD.exe", "portable", portable.Length, Sha256Hex(portable)),
            extra: $"\n  \"authenticode\": {{ \"subject\": \"CN=Z-Overlay\", \"thumbprint\": \"{new string('A', 40)}\" }},");
        var release = Publish(portable: portable, manifestText: text);

        Assert.Equal(UpdateFailure.AuthenticodeFailed, await FailureOf(() => DownloadAsync(release.Net, Info())));
        Assert.Empty(Directory.GetFiles(_dir));
    }

    [Fact]
    public void Authenticode_check_matches_the_exact_signer()
    {
        // A Microsoft-signed runtime file, copied to a .part name like a real download. Expected signer values come
        // from the BCL; revocation is off because tests must not use the network.
        string signedFile = Path.Combine(_dir, "signed.part");
        File.Copy(typeof(object).Assembly.Location, signedFile);
#pragma warning disable SYSLIB0057 // the only BCL API that reads an Authenticode signer
        using var signer = X509Certificate.CreateFromSignedFile(signedFile);
#pragma warning restore SYSLIB0057
        var expected = new UpdateManifestAuthenticode(signer.Subject, signer.GetCertHashString());

        UpdateVerifier.VerifyAuthenticode(signedFile, expected, checkRevocation: false);
        UpdateVerifier.VerifyAuthenticode(signedFile, expected with { Thumbprint = signer.GetCertHashString(HashAlgorithmName.SHA256) }, checkRevocation: false);

        string unsignedFile = Path.Combine(_dir, "unsigned.part");
        File.WriteAllBytes(unsignedFile, FakePe());
        var cases = new (string File, UpdateManifestAuthenticode Expected)[]
        {
            (signedFile, expected with { Thumbprint = new string('0', 40) }),
            (signedFile, expected with { Subject = "CN=Someone Else" }),
            (unsignedFile, expected)
        };
        foreach (var (file, wanted) in cases)
            Assert.Equal(UpdateFailure.AuthenticodeFailed, Assert.Throws<UpdateVerificationException>(
                () => UpdateVerifier.VerifyAuthenticode(file, wanted, checkRevocation: false)).Failure);
    }

    // ---------------------------------------------------------------- URLs and redirects

    [Theory]
    [InlineData("https://evil.example.com/ApexHUD.exe")]
    [InlineData("http://github.com/astarkulov/z-overlay/releases/download/v1.4.0/ApexHUD.exe")]
    [InlineData("https://github.com:8443/astarkulov/z-overlay/releases/download/v1.4.0/ApexHUD.exe")]
    [InlineData("https://user@github.com/astarkulov/z-overlay/releases/download/v1.4.0/ApexHUD.exe")]
    [InlineData("https://github.com.evil.example/ApexHUD.exe")]
    [InlineData("file:///C:/Windows/System32/calc.exe")]
    [InlineData("not a url")]
    public async Task Disallowed_download_url_is_refused_before_any_request(string url)
    {
        var release = Publish();

        Assert.Equal(UpdateFailure.UrlNotAllowed, await FailureOf(() => DownloadAsync(release.Net, Info(portableUrl: url))));
        Assert.DoesNotContain(release.Net.Requested, u => u.EndsWith("ApexHUD.exe", StringComparison.Ordinal));
        Assert.Empty(Directory.GetFiles(_dir));
    }

    [Theory]
    [InlineData("https://evil.example.com/ApexHUD.exe")]
    [InlineData("http://release-assets.githubusercontent.com/ApexHUD.exe")]
    [InlineData("https://release-assets.githubusercontent.com.evil.example/ApexHUD.exe")]
    public async Task Redirect_hop_to_a_disallowed_url_is_not_followed(string target)
    {
        var release = Publish();
        release.Net.Redirect(ReleaseBase + "ApexHUD.exe", "https://objects.githubusercontent.com/hop");
        release.Net.Redirect("https://objects.githubusercontent.com/hop", target);
        release.Net.Serve(target, release.Portable); // would even match the manifest

        Assert.Equal(UpdateFailure.UrlNotAllowed, await FailureOf(() => DownloadAsync(release.Net, Info())));
        Assert.Contains("https://objects.githubusercontent.com/hop", release.Net.Requested);
        Assert.DoesNotContain(target, release.Net.Requested);
        Assert.Empty(Directory.GetFiles(_dir));
    }

    [Theory]
    [InlineData(5, true)]
    [InlineData(6, false)]
    public async Task Redirect_chain_is_limited_to_five_hops(int hops, bool allowed)
    {
        var release = Publish();
        string previous = ReleaseBase + "ApexHUD.exe";
        for (int i = 1; i <= hops; i++)
        {
            string next = $"https://objects.githubusercontent.com/hop{i}";
            release.Net.Redirect(previous, next);
            previous = next;
        }
        release.Net.Serve(previous, release.Portable);

        if (allowed)
        {
            var staged = await DownloadAsync(release.Net, Info());
            Assert.Equal(Sha256Hex(release.Portable), Sha256Hex(File.ReadAllBytes(staged.Path)));
        }
        else
        {
            Assert.Equal(UpdateFailure.TooManyRedirects, await FailureOf(() => DownloadAsync(release.Net, Info())));
            Assert.DoesNotContain(previous, release.Net.Requested);
        }
    }

    [Fact]
    public async Task Release_page_from_the_api_must_be_an_https_github_page()
    {
        var release = Publish();
        release.Net.Serve(UpdateService.LatestApiUrl, ApiJson(Tag, ["ApexHUD.exe"], htmlUrl: "file:///C:/Windows/System32/calc.exe"));

        var check = await CheckAsync(release.Net);
        Assert.Equal(UpdateService.ReleasesPageUrl, check.ReleaseUrl);
    }

    // ---------------------------------------------------------------- manifest parser

    [Theory]
    [InlineData("../ApexHUD.exe")]
    [InlineData("..\\ApexHUD.exe")]
    [InlineData("sub/ApexHUD.exe")]
    [InlineData("C:\\Windows\\ApexHUD.exe")]
    [InlineData("C:ApexHUD.exe")]
    [InlineData("ApexHUD.exe:payload")]
    [InlineData("ApexHUD..exe")]
    [InlineData(".ApexHUD.exe")]
    [InlineData("ApexHUD.exe ")]
    [InlineData("ApexHUD.zip")]
    [InlineData("ApexHUD.exe.zip")]
    [InlineData("Apex\u202EHUD.exe")]
    public void Parser_rejects_unsafe_asset_names(string name)
    {
        byte[] json = Encoding.UTF8.GetBytes(ManifestText(Asset(name, "portable", 100, Sha('a'))));

        Assert.Throws<FormatException>(() => UpdateManifest.Parse(json));
    }

    public static TheoryData<string, string> MalformedManifests()
    {
        string ok = Asset("ApexHUD.exe", "portable", 100, Sha('a'));
        string valid = ManifestText(ok);
        return new TheoryData<string, string>
        {
            { "empty", "" },
            { "truncated JSON", valid[..^5] },
            { "not an object", "[]" },
            { "comment", valid + "\n// signed" },
            { "trailing comma", valid.Replace("]", "],", StringComparison.Ordinal) },
            { "missing fields", "{ \"schema\": 1 }" },
            { "unknown schema", valid.Replace("\"schema\": 1", "\"schema\": 2", StringComparison.Ordinal) },
            { "schema as string", valid.Replace("\"schema\": 1", "\"schema\": \"1\"", StringComparison.Ordinal) },
            { "duplicate property", valid.Replace("\"schema\": 1,", "\"schema\": 1, \"schema\": 1,", StringComparison.Ordinal) },
            { "unknown property", valid.Replace("\"product\"", "\"channel\": \"beta\", \"product\"", StringComparison.Ordinal) },
            { "other product", valid.Replace("\"ApexHUD\"", "\"Other\"", StringComparison.Ordinal) },
            { "two-part version", valid.Replace("\"version\": \"1.4.0\"", "\"version\": \"1.4\"", StringComparison.Ordinal) },
            { "leading zero", valid.Replace("\"version\": \"1.4.0\"", "\"version\": \"01.4.0\"", StringComparison.Ordinal) },
            { "tag mismatch", valid.Replace("\"tag\": \"v1.4.0\"", "\"tag\": \"v1.4.1\"", StringComparison.Ordinal) },
            { "bad date", valid.Replace("2026-12-01T10:00:00Z", "yesterday", StringComparison.Ordinal) },
            { "minimumVersion above version", ManifestText(ok, extra: "\n  \"minimumVersion\": \"2.0.0\",") },
            { "bad thumbprint", ManifestText(ok, extra: "\n  \"authenticode\": { \"subject\": \"CN=x\", \"thumbprint\": \"abc\" },") },
            { "no assets", ManifestText("") },
            { "too many assets", ManifestText(string.Join(", ", Enumerable.Repeat(ok, 9))) },
            { "duplicate name", ManifestText(ok + ", " + Asset("APEXHUD.exe", "installer", 100, Sha('b'))) },
            { "duplicate kind", ManifestText(ok + ", " + Asset(InstallerName, "portable", 100, Sha('b'))) },
            { "unknown kind", ManifestText(Asset("ApexHUD.exe", "updater", 100, Sha('a'))) },
            { "size 0", ManifestText(Asset("ApexHUD.exe", "portable", 0, Sha('a'))) },
            { "negative size", ManifestText(Asset("ApexHUD.exe", "portable", -5, Sha('a'))) },
            { "size over 300 MB", ManifestText(Asset("ApexHUD.exe", "portable", 300L * 1024 * 1024 + 1, Sha('a'))) },
            { "fractional size", valid.Replace("\"size\": 100", "\"size\": 100.5", StringComparison.Ordinal) },
            { "huge size", valid.Replace("\"size\": 100", "\"size\": 1e300", StringComparison.Ordinal) },
            { "short sha256", ManifestText(Asset("ApexHUD.exe", "portable", 100, Sha('a')[..63])) },
            { "non-hex sha256", ManifestText(Asset("ApexHUD.exe", "portable", 100, new string('g', 64))) },
            { "oversized file", new string(' ', UpdateManifest.MaxManifestBytes) + valid }
        };
    }

    [Theory]
    [MemberData(nameof(MalformedManifests))]
    public void Parser_rejects_malformed_manifests(string reason, string json)
    {
        var e = Assert.Throws<FormatException>(() => UpdateManifest.Parse(Encoding.UTF8.GetBytes(json)));
        Assert.StartsWith(UpdateManifest.FileName, e.Message);
        Assert.False(string.IsNullOrEmpty(reason));
    }

    [Fact]
    public void Canonical_manifest_round_trips_through_the_strict_parser()
    {
        var manifest = new UpdateManifest
        {
            Version = new Version(1, 4, 0),
            Published = new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero),
            MinimumVersion = new Version(1, 2, 0),
            Authenticode = new UpdateManifestAuthenticode("CN=Example, O=Example", new string('A', 40)),
            Assets = [new UpdateManifestAsset("ApexHUD.exe", "portable", 123, Sha('b')), new UpdateManifestAsset(InstallerName, "installer", 456, Sha('c'))]
        };

        byte[] bytes = manifest.ToJsonBytes();
        var parsed = UpdateManifest.Parse(bytes);

        Assert.NotEqual((byte)0xEF, bytes[0]); // no UTF-8 BOM
        Assert.DoesNotContain((byte)'\r', bytes);
        Assert.Equal(Tag, parsed.Tag);
        Assert.Equal(manifest.Published, parsed.Published);
        Assert.Equal(manifest.MinimumVersion, parsed.MinimumVersion);
        Assert.Equal(manifest.Authenticode, parsed.Authenticode);
        Assert.Equal(manifest.Assets, parsed.Assets);
        Assert.Equal(bytes, parsed.ToJsonBytes());
    }

    // ---------------------------------------------------------------- post-update health marker

    [Fact]
    public void Healthy_startup_marker_is_written_only_for_a_valid_token()
    {
        string token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        Assert.True(UpdateService.ReportHealthyStartup(["--post-update", token], _dir));
        Assert.True(File.Exists(Path.Combine(_dir, token + ".ok")));

        string[][] rejected =
        [
            [],
            ["--post-update"],
            ["--other", token],
            ["--post-update", token[..31]],
            ["--post-update", token + "0"],
            ["--post-update", new string('g', 32)],
            ["--post-update", "..\\..\\" + token[..26]],
            ["--post-update", "C:\\Windows\\System32\\x.ok"]
        ];
        foreach (string[] args in rejected)
            Assert.False(UpdateService.ReportHealthyStartup(args, _dir));

        Assert.Single(Directory.GetFiles(_dir));
        Assert.Empty(Directory.GetDirectories(_dir));
    }

    // ---------------------------------------------------------------- helpers

    private sealed record Release(FakeNetwork Net, byte[] Portable, byte[] Installer);

    /// <summary>Publishes a signed v1.4.0 release behind the fake network: API JSON plus assets that 302 to the CDN.</summary>
    private Release Publish(byte[]? portable = null, string? manifestText = null, ECDsa? signer = null,
        Func<byte[], byte[]>? tamper = null, bool attachManifest = true)
    {
        portable ??= FakePe();
        byte[] installer = FakePe(machine: 0x014C, magic: 0x10B, characteristics: 0x0102, size: 40 * 1024);
        manifestText ??= ManifestText(
            Asset("ApexHUD.exe", "portable", portable.Length, Sha256Hex(portable)) + ", " +
            Asset(InstallerName, "installer", installer.Length, Sha256Hex(installer)));
        byte[] manifest = Encoding.UTF8.GetBytes(manifestText);
        byte[] signature = Sign(manifest, signer);
        if (tamper != null) manifest = tamper(manifest);

        var net = new FakeNetwork();
        net.Asset("ApexHUD.exe", portable);
        net.Asset(InstallerName, installer);
        List<string> names = ["ApexHUD.exe", InstallerName];
        if (attachManifest)
        {
            net.Asset(UpdateManifest.FileName, manifest);
            net.Asset(UpdateManifest.SignatureFileName, signature);
            names.AddRange([UpdateManifest.FileName, UpdateManifest.SignatureFileName]);
        }
        net.Serve(UpdateService.LatestApiUrl, ApiJson(Tag, names));
        return new Release(net, portable, installer);
    }

    private Task<UpdateCheckResult> CheckAsync(FakeNetwork net, IReadOnlyList<string>? keys = null) =>
        UpdateService.CheckForUpdateAsync(new HttpClient(net), keys ?? Keys, Current, CancellationToken.None);

    private Task<UpdateService.StagedUpdate> DownloadAsync(FakeNetwork net, UpdateCheckResult info, bool preferPortable = true,
        IReadOnlyList<string>? keys = null) =>
        UpdateService.DownloadVerifiedUpdateAsync(new HttpClient(net), keys ?? Keys, Current, info, preferPortable, _dir, null, CancellationToken.None);

    private static UpdateCheckResult Info(string? portableUrl = null, string tag = Tag) => new()
    {
        Success = true,
        UpdateAvailable = true,
        CanAutoInstall = true,
        LatestTag = tag,
        ManifestUrl = ReleaseBase + UpdateManifest.FileName,
        SignatureUrl = ReleaseBase + UpdateManifest.SignatureFileName,
        PortableUrl = portableUrl ?? ReleaseBase + "ApexHUD.exe",
        InstallerUrl = ReleaseBase + InstallerName
    };

    private static async Task<UpdateFailure> FailureOf(Func<Task> action) =>
        (await Assert.ThrowsAsync<UpdateVerificationException>(action)).Failure;

    private byte[] Sign(byte[] manifest, ECDsa? key = null) => Encoding.ASCII.GetBytes(
        Convert.ToBase64String((key ?? _key).SignData(manifest, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence)) + "\n");

    private static string Sha256Hex(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));

    private static string Sha(char c) => new(c, 64);

    private static string CdnUrl(string name) => $"https://release-assets.githubusercontent.com/github-production-release-asset/{name}?sp=r&sig=abc";

    private static string ManifestText(string assetsJson, string extra = "") => $$"""
        {
          "schema": 1,
          "product": "ApexHUD",
          "version": "1.4.0",
          "tag": "v1.4.0",
          "published": "2026-12-01T10:00:00Z",{{extra}}
          "assets": [{{assetsJson}}]
        }
        """;

    private static string Asset(string name, string kind, long size, string sha256) =>
        $$"""{ "name": {{JsonSerializer.Serialize(name)}}, "kind": "{{kind}}", "size": {{size}}, "sha256": "{{sha256}}" }""";

    private static byte[] ApiJson(string tag, IEnumerable<string> assetNames, string htmlUrl = "https://github.com/astarkulov/z-overlay/releases/tag/v1.4.0") =>
        JsonSerializer.SerializeToUtf8Bytes(new
        {
            tag_name = tag,
            html_url = htmlUrl,
            body = "Release notes",
            assets = assetNames.Select(n => new { name = n, browser_download_url = ReleaseBase + n, size = 1 }).ToArray()
        });

    /// <summary>Minimal PE image: MZ, e_lfanew = 0x80, "PE\0\0", COFF header, optional header magic; random filler.</summary>
    private static byte[] FakePe(ushort machine = 0x8664, ushort magic = 0x20B, ushort characteristics = 0x0022, int size = 48 * 1024)
    {
        var pe = new byte[size];
        new Random(size).NextBytes(pe);
        "MZ"u8.CopyTo(pe);
        BinaryPrimitives.WriteInt32LittleEndian(pe.AsSpan(0x3C), 0x80);
        "PE\0\0"u8.CopyTo(pe.AsSpan(0x80));
        BinaryPrimitives.WriteUInt16LittleEndian(pe.AsSpan(0x84), machine);
        BinaryPrimitives.WriteUInt16LittleEndian(pe.AsSpan(0x94), magic == 0x20B ? (ushort)0xF0 : (ushort)0xE0); // SizeOfOptionalHeader
        BinaryPrimitives.WriteUInt16LittleEndian(pe.AsSpan(0x96), characteristics);
        BinaryPrimitives.WriteUInt16LittleEndian(pe.AsSpan(0x98), magic);
        return pe;
    }

    private sealed class SyncProgress<T>(Action<T> onReport) : IProgress<T>
    {
        public void Report(T value) => onReport(value);
    }

    /// <summary>Fake GitHub: exact-URL routes, records every request; unknown URLs answer 404. Never auto-redirects.</summary>
    private sealed class FakeNetwork : HttpMessageHandler
    {
        private readonly Dictionary<string, Func<HttpResponseMessage>> _routes = new(StringComparer.Ordinal);
        public List<string> Requested { get; } = [];

        public void Serve(string url, byte[] body) => Serve(url, () => new ByteArrayContent(body));
        public void Serve(string url, Func<HttpContent> content) => _routes[url] = () => new HttpResponseMessage(HttpStatusCode.OK) { Content = content() };
        public void Status(string url, HttpStatusCode code) => _routes[url] = () => new HttpResponseMessage(code);

        public void Redirect(string url, string location) => _routes[url] = () =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.Found);
            response.Headers.Location = new Uri(location, UriKind.RelativeOrAbsolute);
            return response;
        };

        /// <summary>Like a real release asset: github.com/.../download/{name} redirects to the asset CDN.</summary>
        public void Asset(string name, byte[] body)
        {
            Redirect(ReleaseBase + name, CdnUrl(name));
            Serve(CdnUrl(name), body);
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string url = request.RequestUri!.AbsoluteUri;
            lock (Requested) Requested.Add(url);
            return Task.FromResult(_routes.TryGetValue(url, out var respond) ? respond() : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    /// <summary>Non-seekable body (so no Content-Length) served in chunks; beforeRead(n) runs before the n-th read.</summary>
    private sealed class TestStream(byte[] data, int chunk = 16 * 1024, Action<int>? beforeRead = null) : Stream
    {
        private int _position, _reads;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            beforeRead?.Invoke(++_reads);
            int n = Math.Min(Math.Min(chunk, buffer.Length), data.Length - _position);
            data.AsSpan(_position, n).CopyTo(buffer);
            _position += n;
            return n;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int n = Read(buffer.Span);
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(n);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }
}
