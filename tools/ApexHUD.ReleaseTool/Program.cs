using System.Security.Cryptography;
using System.Text;
using ApexHUD.Core.Updates;
using Options = System.Collections.Generic.Dictionary<string, System.Collections.Generic.List<string>>;

// ApexHUD release tool: keygen / manifest / sign / verify for release-manifest.json (docs/RELEASE_SIGNING.md).
// It compiles the app's own UpdateManifest.cs and UpdateVerifier.cs, so what it writes is exactly what the app accepts.

try
{
    var options = ParseOptions(args);
    return args.FirstOrDefault() switch
    {
        "keygen" => Keygen(options),
        "manifest" => Manifest(options),
        "sign" => Sign(options),
        "verify" => Verify(options),
        _ => Usage()
    };
}
catch (Exception e) when (e is ArgumentException or FormatException or IOException or UnauthorizedAccessException or CryptographicException)
{
    Console.Error.WriteLine("error: " + e.Message);
    return 2;
}

static int Keygen(Options o)
{
    Allow(o, "out");
    string dir = Path.GetFullPath(Required(o, "out"));
    for (var d = new DirectoryInfo(dir); d != null; d = d.Parent)
        if (Directory.Exists(Path.Combine(d.FullName, ".git")) || File.Exists(Path.Combine(d.FullName, ".git")))
            throw new ArgumentException($"refusing to write a private key inside a git working tree ({d.FullName}); use a folder outside the repository");

    string privatePath = Path.Combine(dir, "apexhud-update-signing.pem");
    string publicPath = Path.Combine(dir, "apexhud-update-signing.pub.txt");
    if (File.Exists(privatePath) || File.Exists(publicPath))
        throw new IOException($"{dir} already contains a key; refusing to overwrite it");

    using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    string publicKey = Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());
    Directory.CreateDirectory(dir);
    WriteNew(privatePath, key.ExportPkcs8PrivateKeyPem() + "\n");
    WriteNew(publicPath, publicKey + "\n");

    Console.WriteLine($"Private key: {privatePath}");
    Console.WriteLine("  keep it offline and sign locally (docs/RELEASE_SIGNING.md, 6.1); never commit it. A GitHub secret");
    Console.WriteLine("  UPDATE_SIGNING_KEY is the weaker option: a compromised GitHub account could get its own file signed");
    Console.WriteLine($"Public key:  {publicPath}");
    Console.WriteLine("  add this value to UpdateVerifier.TrustedManifestKeys (Core/Updates/UpdateVerifier.cs):");
    Console.WriteLine(publicKey);
    return 0;
}

static int Manifest(Options o)
{
    Allow(o, "version", "tag", "out", "asset", "minimum-version", "authenticode-subject", "authenticode-thumbprint");
    string version = Required(o, "version"), tag = Required(o, "tag"), output = Required(o, "out");
    if (!UpdateManifest.TryParseVersion(version, out var parsedVersion)) throw new ArgumentException($"--version must be X.Y.Z, got '{version}'");
    if (tag != "v" + version) throw new ArgumentException($"--tag must be 'v{version}', got '{tag}'");

    var assets = new List<UpdateManifestAsset>();
    foreach (string spec in Many(o, "asset"))
    {
        int eq = spec.IndexOf('=');
        if (eq <= 0) throw new ArgumentException($"--asset must be name=path, got '{spec}'");
        string name = spec[..eq], path = spec[(eq + 1)..];
        string kind = name == UpdateVerifier.PortableAssetName ? UpdateManifest.KindPortable
            : name == UpdateVerifier.InstallerAssetName(version) ? UpdateManifest.KindInstaller
            : throw new ArgumentException($"asset name '{name}' must be {UpdateVerifier.PortableAssetName} or {UpdateVerifier.InstallerAssetName(version)}");
        using var file = File.OpenRead(path);
        assets.Add(new UpdateManifestAsset(name, kind, file.Length, Convert.ToHexStringLower(SHA256.HashData(file))));
    }
    if (assets.Count == 0) throw new ArgumentException("at least one --asset name=path is required");

    string? subject = Optional(o, "authenticode-subject"), thumbprint = Optional(o, "authenticode-thumbprint");
    if ((subject == null) != (thumbprint == null))
        throw new ArgumentException("--authenticode-subject and --authenticode-thumbprint must be given together");
    Version? minimum = null;
    if (Optional(o, "minimum-version") is { } minimumText)
        minimum = UpdateManifest.TryParseVersion(minimumText, out var m) ? m : throw new ArgumentException($"--minimum-version must be X.Y.Z, got '{minimumText}'");

    byte[] bytes = new UpdateManifest
    {
        Version = parsedVersion,
        Published = DateTimeOffset.UtcNow,
        Assets = assets,
        MinimumVersion = minimum,
        Authenticode = subject != null ? new UpdateManifestAuthenticode(subject, thumbprint!) : null
    }.ToJsonBytes();
    UpdateManifest.Parse(bytes); // the app's strict parser must accept exactly what gets published

    File.WriteAllBytes(output, bytes);
    Console.Write(Encoding.UTF8.GetString(bytes));
    Console.WriteLine($"Wrote {output}");
    return 0;
}

static int Sign(Options o)
{
    Allow(o, "key", "in", "out");
    string keySource = Required(o, "key"), input = Required(o, "in"), output = Required(o, "out");
    string pem = File.Exists(keySource) ? File.ReadAllText(keySource)
        : Environment.GetEnvironmentVariable(keySource) is { Length: > 0 } fromEnvironment ? fromEnvironment
        : throw new ArgumentException($"--key '{keySource}' is neither a PEM file nor a non-empty environment variable");

    using var key = ECDsa.Create();
    key.ImportFromPem(pem);
    string publicKey = Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());
    using (var publicCheck = UpdateVerifier.TryImportP256(publicKey))
    {
        if (publicCheck == null) throw new ArgumentException("the signing key must be an ECDSA P-256 private key");
    }

    byte[] manifest = File.ReadAllBytes(input);
    UpdateManifest.Parse(manifest); // never sign something the app would reject
    byte[] signature = key.SignData(manifest, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
    byte[] signatureFile = Encoding.ASCII.GetBytes(Convert.ToBase64String(signature) + "\n");
    if (!UpdateVerifier.VerifySignature(manifest, signatureFile, [publicKey]))
        throw new CryptographicException("self-check failed: the new signature does not verify");
    File.WriteAllBytes(output, signatureFile);

    Console.WriteLine($"Signed {input} -> {output}");
    Console.WriteLine($"Signing public key: {publicKey}");
    if (!UpdateVerifier.TrustedManifestKeys.Contains(publicKey))
        Console.WriteLine(Annotation("warning") + "this key is not in UpdateVerifier.TrustedManifestKeys of this source tree, " +
            "so apps built from it will not accept the signature (docs/RELEASE_SIGNING.md)");
    return 0;
}

static int Verify(Options o)
{
    Allow(o, "pub", "in", "sig");
    byte[] manifest = File.ReadAllBytes(Required(o, "in"));
    byte[] signature = File.ReadAllBytes(Required(o, "sig"));
    var keys = Many(o, "pub");
    if (keys.Count == 0) throw new ArgumentException("--pub <base64 SubjectPublicKeyInfo> is required");

    if (!UpdateVerifier.VerifySignature(manifest, signature, keys))
        return Fail("the signature does not verify with the given public key(s)");
    UpdateManifest parsed;
    try { parsed = UpdateManifest.Parse(manifest); }
    catch (FormatException e) { return Fail(e.Message); }
    if (parsed.Assets.FirstOrDefault(a => !UpdateVerifier.IsAllowedAssetName(a, parsed.VersionString)) is { } bad)
        return Fail($"asset '{bad.Name}' ({bad.Kind}) is not an allowed release file");

    Console.WriteLine($"OK: {parsed.Tag}, signature valid, {parsed.Assets.Count} asset(s)");
    foreach (var a in parsed.Assets)
        Console.WriteLine($"  {a.Kind,-9} {a.Name}  {a.Size} bytes  sha256 {a.Sha256}");
    return 0;
}

static int Usage()
{
    Console.Error.WriteLine("""
        ApexHUD release tool (docs/RELEASE_SIGNING.md)
          keygen   --out <folder outside the repository>
          manifest --version X.Y.Z --tag vX.Y.Z --out <release-manifest.json> --asset <name>=<path> [--asset ...]
                   [--minimum-version X.Y.Z] [--authenticode-subject <subject> --authenticode-thumbprint <hex>]
          sign     --key <PEM file | name of an environment variable holding the PEM> --in <manifest> --out <manifest.sig>
          verify   --pub <base64 SubjectPublicKeyInfo> [--pub ...] --in <manifest> --sig <manifest.sig>
        """);
    return 2;
}

static int Fail(string message)
{
    Console.Error.WriteLine("FAIL: " + message);
    return 1;
}

static string Annotation(string level) =>
    Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true" ? $"::{level}::" : level.ToUpperInvariant() + ": ";

static Options ParseOptions(string[] args)
{
    var options = new Options(StringComparer.Ordinal);
    for (int i = 1; i < args.Length; i += 2)
    {
        if (!args[i].StartsWith("--", StringComparison.Ordinal) || i + 1 >= args.Length)
            throw new ArgumentException($"expected '--name value', got '{args[i]}'");
        string name = args[i][2..];
        if (!options.TryGetValue(name, out var values)) options[name] = values = [];
        values.Add(args[i + 1]);
    }
    return options;
}

static void Allow(Options o, params string[] names)
{
    foreach (string name in o.Keys)
        if (Array.IndexOf(names, name) < 0) throw new ArgumentException($"unknown option --{name}");
}

static string Required(Options o, string name) =>
    o.TryGetValue(name, out var v) && v.Count == 1 ? v[0] : throw new ArgumentException($"--{name} is required (once)");

static string? Optional(Options o, string name) =>
    !o.TryGetValue(name, out var v) ? null : v.Count == 1 ? v[0] : throw new ArgumentException($"--{name} may be given only once");

static List<string> Many(Options o, string name) => o.TryGetValue(name, out var v) ? v : [];

static void WriteNew(string path, string text)
{
    using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write); // never overwrite an existing key
    using var writer = new StreamWriter(stream, new UTF8Encoding(false));
    writer.Write(text);
}
