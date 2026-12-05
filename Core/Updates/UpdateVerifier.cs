using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace ApexHUD.Core.Updates;

/// <summary>Why an update was refused; lets callers and tests tell failures apart without parsing messages.</summary>
public enum UpdateFailure
{
    NoTrustedKeys,
    ManifestMissing,
    SignatureInvalid,
    ManifestInvalid,
    TagMismatch,
    VersionNotNewer,
    VersionTooOld,
    AssetNotAllowed,
    AssetMissing,
    UrlNotAllowed,
    TooManyRedirects,
    DownloadFailed,
    TooLarge,
    SizeMismatch,
    HashMismatch,
    NotExecutable,
    WrongArchitecture,
    AuthenticodeFailed
}

public sealed class UpdateVerificationException(UpdateFailure failure, string message) : Exception(message)
{
    public UpdateFailure Failure { get; } = failure;
}

/// <summary>
/// Trust decisions for auto-update. A downloaded file is trusted only if it matches release-manifest.json, and the
/// manifest only if its detached ECDSA P-256 signature verifies with a key embedded here (docs/RELEASE_SIGNING.md).
/// Shared with tools/ApexHUD.ReleaseTool: keep it free of WPF and other app dependencies.
/// </summary>
public static class UpdateVerifier
{
    /// <summary>
    /// Base64 SubjectPublicKeyInfo of the ECDSA P-256 keys allowed to sign release-manifest.json (several entries =
    /// key rotation). EMPTY on purpose: no signing key has been generated yet, so every update is notify-only
    /// (CanAutoInstall = false). Generate and embed one as described in docs/RELEASE_SIGNING.md.
    /// </summary>
    public static IReadOnlyList<string> TrustedManifestKeys { get; } = [];

    /// <summary>Hosts a download (and every redirect hop) may use: GitHub release pages and its asset CDNs.</summary>
    public static IReadOnlyList<string> AllowedDownloadHosts { get; } =
        ["github.com", "objects.githubusercontent.com", "release-assets.githubusercontent.com"];

    public const int MaxRedirects = 5;
    public const string PortableAssetName = "ApexHUD.exe";
    public static string InstallerAssetName(string version) => $"Z-Overlay-Setup-v{version}.exe";

    private const string NistP256Oid = "1.2.840.10045.3.1.7";
    private const ushort MachineI386 = 0x014C, MachineAmd64 = 0x8664, MagicPe32 = 0x10B, MagicPe32Plus = 0x20B;
    private const ushort ImageFileExecutable = 0x0002, ImageFileDll = 0x2000;

    /// <summary>
    /// True when the signature file (base64 of a DER/RFC 3279 ECDSA P-256 + SHA-256 signature over the raw manifest
    /// bytes) verifies under at least one trusted key. Malformed keys are skipped.
    /// </summary>
    public static bool VerifySignature(ReadOnlySpan<byte> manifest, ReadOnlySpan<byte> signatureFile, IReadOnlyList<string> trustedKeys)
    {
        if (signatureFile.IsEmpty || signatureFile.Length > UpdateManifest.MaxSignatureBytes) return false;
        string text = Encoding.ASCII.GetString(signatureFile).Trim();
        var signature = new byte[text.Length];
        if (!Convert.TryFromBase64String(text, signature, out int length) || length is < 8 or > 72) return false;

        foreach (string key in trustedKeys)
        {
            using var ecdsa = TryImportP256(key);
            if (ecdsa != null && ecdsa.VerifyData(manifest, signature.AsSpan(0, length), HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence))
                return true;
        }
        return false;
    }

    /// <summary>Imports a base64 SubjectPublicKeyInfo; null unless it is a well-formed ECDSA P-256 public key.</summary>
    public static ECDsa? TryImportP256(string base64Spki)
    {
        var ecdsa = ECDsa.Create();
        try
        {
            byte[] der = Convert.FromBase64String(base64Spki);
            ecdsa.ImportSubjectPublicKeyInfo(der, out int read);
            if (read == der.Length && ecdsa.ExportParameters(false).Curve.Oid?.Value == NistP256Oid) return ecdsa;
        }
        catch (Exception e) when (e is FormatException or CryptographicException) { }
        ecdsa.Dispose();
        return null;
    }

    /// <summary>
    /// The trust decision for a downloaded manifest: signature first (nothing unauthenticated gets parsed), then strict
    /// parsing, release tag, version and the asset whitelist. Throws <see cref="UpdateVerificationException"/>.
    /// </summary>
    public static UpdateManifest VerifyManifest(ReadOnlySpan<byte> manifestBytes, ReadOnlySpan<byte> signatureFile,
        IReadOnlyList<string> trustedKeys, Version currentVersion, string releaseTag)
    {
        if (trustedKeys.Count == 0) throw Fail(UpdateFailure.NoTrustedKeys, "no trusted manifest keys are embedded in this build");
        if (!VerifySignature(manifestBytes, signatureFile, trustedKeys))
            throw Fail(UpdateFailure.SignatureInvalid, "the manifest signature does not verify with any trusted key");

        UpdateManifest manifest;
        try { manifest = UpdateManifest.Parse(manifestBytes); }
        catch (FormatException e) { throw Fail(UpdateFailure.ManifestInvalid, e.Message); }

        var current = new Version(currentVersion.Major, currentVersion.Minor, Math.Max(0, currentVersion.Build));
        if (manifest.Tag != releaseTag)
            throw Fail(UpdateFailure.TagMismatch, $"the manifest is for {manifest.Tag} but the release tag is {releaseTag}");
        if (manifest.Version <= current)
            throw Fail(UpdateFailure.VersionNotNewer, $"manifest version {manifest.VersionString} is not newer than {UpdateManifest.FormatVersion(current)}");
        if (manifest.MinimumVersion != null && current < manifest.MinimumVersion)
            throw Fail(UpdateFailure.VersionTooOld, $"this release requires at least {UpdateManifest.FormatVersion(manifest.MinimumVersion)} to auto-update");
        foreach (var asset in manifest.Assets)
            if (!IsAllowedAssetName(asset, manifest.VersionString))
                throw Fail(UpdateFailure.AssetNotAllowed, $"asset '{asset.Name}' ({asset.Kind}) is not an allowed release file");
        return manifest;
    }

    /// <summary>Whitelist: portable = ApexHUD.exe, installer = Z-Overlay-Setup-v{version}.exe.</summary>
    public static bool IsAllowedAssetName(UpdateManifestAsset asset, string version) => asset.Kind switch
    {
        UpdateManifest.KindPortable => asset.Name == PortableAssetName,
        UpdateManifest.KindInstaller => asset.Name == InstallerAssetName(version),
        _ => false
    };

    /// <summary>https, default port, no user info, host in <see cref="AllowedDownloadHosts"/>. Checked on every hop.</summary>
    public static bool IsAllowedDownloadUri(Uri? uri) =>
        uri is { IsAbsoluteUri: true } &&
        uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort && uri.UserInfo.Length == 0 &&
        AllowedDownloadHosts.Contains(uri.IdnHost, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// PE header sanity check: an executable image (not a DLL). The portable app must be AMD64 PE32+. The installer may
    /// also be x86 PE32, because Inno Setup builds its setup loader as 32-bit by default.
    /// </summary>
    public static void VerifyExecutable(string path, string kind)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        Span<byte> dos = stackalloc byte[64];
        if (fs.ReadAtLeast(dos, dos.Length, throwOnEndOfStream: false) != dos.Length || !dos[..2].SequenceEqual("MZ"u8))
            throw Fail(UpdateFailure.NotExecutable, "no MZ header");

        int peOffset = BinaryPrimitives.ReadInt32LittleEndian(dos[0x3C..]);
        if (peOffset is < 64 or > 0x10000) throw Fail(UpdateFailure.NotExecutable, "invalid PE header offset");
        Span<byte> nt = stackalloc byte[26]; // "PE\0\0" + COFF file header (20) + optional header magic (2)
        fs.Position = peOffset;
        if (fs.ReadAtLeast(nt, nt.Length, throwOnEndOfStream: false) != nt.Length || !nt[..4].SequenceEqual("PE\0\0"u8))
            throw Fail(UpdateFailure.NotExecutable, "no PE signature");

        ushort machine = BinaryPrimitives.ReadUInt16LittleEndian(nt[4..]);
        ushort characteristics = BinaryPrimitives.ReadUInt16LittleEndian(nt[22..]);
        ushort magic = BinaryPrimitives.ReadUInt16LittleEndian(nt[24..]);
        if ((characteristics & ImageFileExecutable) == 0 || (characteristics & ImageFileDll) != 0)
            throw Fail(UpdateFailure.NotExecutable, "the PE image is not an executable");

        bool amd64 = machine == MachineAmd64 && magic == MagicPe32Plus;
        bool x86 = machine == MachineI386 && magic == MagicPe32;
        if (!amd64 && !(x86 && kind == UpdateManifest.KindInstaller))
            throw Fail(UpdateFailure.WrongArchitecture, $"PE machine 0x{machine:X4} / magic 0x{magic:X3} is not allowed for the {kind} file");
    }

    /// <summary>
    /// WinVerifyTrust (valid signature chaining to a trusted root; revocation checked unless disabled for tests) plus an
    /// exact match of the signer subject and thumbprint from the manifest. Throws <see cref="UpdateVerificationException"/>.
    /// </summary>
    public static void VerifyAuthenticode(string path, UpdateManifestAuthenticode expected, bool checkRevocation = true)
    {
        if (!OperatingSystem.IsWindows()) throw Fail(UpdateFailure.AuthenticodeFailed, "Authenticode can only be verified on Windows");
        int status = WinTrust.Verify(path, checkRevocation);
        if (status != 0) throw Fail(UpdateFailure.AuthenticodeFailed, $"WinVerifyTrust returned 0x{status:X8}");
        try
        {
#pragma warning disable SYSLIB0057 // X509CertificateLoader cannot read the Authenticode signer of a PE file
            using var signer = X509Certificate.CreateFromSignedFile(path);
#pragma warning restore SYSLIB0057
            string thumbprint = expected.Thumbprint.Length == 64 ? signer.GetCertHashString(HashAlgorithmName.SHA256) : signer.GetCertHashString();
            if (!string.Equals(thumbprint, expected.Thumbprint, StringComparison.OrdinalIgnoreCase) || signer.Subject != expected.Subject)
                throw Fail(UpdateFailure.AuthenticodeFailed, $"signed by '{signer.Subject}' ({thumbprint}), expected '{expected.Subject}' ({expected.Thumbprint})");
        }
        catch (CryptographicException e)
        {
            throw Fail(UpdateFailure.AuthenticodeFailed, "cannot read the signer certificate: " + e.Message);
        }
    }

    private static UpdateVerificationException Fail(UpdateFailure failure, string message) => new(failure, message);

    /// <summary>Minimal wintrust.dll interop: WINTRUST_ACTION_GENERIC_VERIFY_V2 on a file, no UI.</summary>
    private static class WinTrust
    {
        private static readonly Guid GenericVerifyV2 = new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");
        private const uint UiNone = 2, RevokeNone = 0, RevokeWholeChain = 1, ChoiceFile = 1, StateActionIgnore = 0;
        private const uint RevocationCheckNone = 0x10, RevocationCheckChainExcludeRoot = 0x80, DisableMd2Md4 = 0x2000;

        [StructLayout(LayoutKind.Sequential)]
        private struct WintrustFileInfo
        {
            public uint cbStruct;
            public IntPtr pcwszFilePath;
            public IntPtr hFile;
            public IntPtr pgKnownSubject;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WintrustData
        {
            public uint cbStruct;
            public IntPtr pPolicyCallbackData;
            public IntPtr pSIPClientData;
            public uint dwUIChoice;
            public uint fdwRevocationChecks;
            public uint dwUnionChoice;
            public IntPtr pFile;
            public uint dwStateAction;
            public IntPtr hWVTStateData;
            public IntPtr pwszURLReference;
            public uint dwProvFlags;
            public uint dwUIContext;
            public IntPtr pSignatureSettings;
        }

        [DllImport("wintrust.dll", ExactSpelling = true)]
        private static extern int WinVerifyTrust(IntPtr hwnd, ref Guid action, ref WintrustData data);

        public static int Verify(string path, bool checkRevocation)
        {
            IntPtr pathPtr = Marshal.StringToHGlobalUni(path);
            IntPtr filePtr = Marshal.AllocHGlobal(Marshal.SizeOf<WintrustFileInfo>());
            try
            {
                Marshal.StructureToPtr(new WintrustFileInfo { cbStruct = (uint)Marshal.SizeOf<WintrustFileInfo>(), pcwszFilePath = pathPtr }, filePtr, false);
                var data = new WintrustData
                {
                    cbStruct = (uint)Marshal.SizeOf<WintrustData>(),
                    dwUIChoice = UiNone,
                    fdwRevocationChecks = checkRevocation ? RevokeWholeChain : RevokeNone,
                    dwUnionChoice = ChoiceFile,
                    pFile = filePtr,
                    dwStateAction = StateActionIgnore,
                    dwProvFlags = DisableMd2Md4 | (checkRevocation ? RevocationCheckChainExcludeRoot : RevocationCheckNone)
                };
                Guid action = GenericVerifyV2;
                return WinVerifyTrust(new IntPtr(-1), ref action, ref data); // INVALID_HANDLE_VALUE: no interactive user
            }
            finally
            {
                Marshal.FreeHGlobal(filePtr);
                Marshal.FreeHGlobal(pathPtr);
            }
        }
    }
}
