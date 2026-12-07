using System.Buffers;
using System.Globalization;
using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using ApexHUD.Core.RaceControl.Contracts;

namespace ApexHUD.Core.RaceControl.Storage;

/// <summary>
/// What <c>race.json</c> holds (06 §2, 06 §5.1 <c>RaceSession</c>, 06 §8.2): the contract <see cref="RaceManifest"/>
/// (stable ids and status) plus the storage facts the closing rule of 06 §8.2 p.6 needs. No names of people.
/// </summary>
public sealed record RaceLineManifest
{
    /// <summary>Stable ids (<c>TimelineId</c>, <c>RaceKey</c>) and status, as in the contracts.</summary>
    public required RaceManifest Manifest { get; init; }

    /// <summary>When the timeline folder was created (UTC); null when unknown (rebuilt manifest).</summary>
    public DateTime? CreatedUtc { get; init; }

    /// <summary><c>StartedUtc</c> of 06 §5.1: wall time of session time 0 (UTC); null when unknown.</summary>
    public DateTime? SessionStartedUtc { get; init; }

    /// <summary>Length of the session by its rules, s (<c>SessionStartedPayload.TimeTotalSeconds</c>); NaN when unknown or unlimited.</summary>
    public double SessionLengthSeconds { get; init; } = double.NaN;

    /// <summary>Why the timeline was closed; <see cref="LineCloseReason.None"/> while open (06 §8.2 p.6).</summary>
    public LineCloseReason CloseReason { get; init; }

    /// <summary>When it was closed (UTC); null while open.</summary>
    public DateTime? ClosedUtc { get; init; }

    public Guid TimelineId => Manifest.TimelineId;
    public RaceKey RaceKey => Manifest.RaceKey;
    public TimelineStatus Status => Manifest.Status;

    /// <summary>
    /// Open: not closed by any rule of 06 §8.2 p.6, and its status is Active, Recovered or Incomplete. Only an open
    /// timeline is recovered at startup; a closed one keeps its files and can be continued again (06 §14.5,
    /// <see cref="Recovery.Reopen"/>) unless the user gave it up (<see cref="TimelineStatus.Aborted"/>).
    /// </summary>
    public bool IsOpen => CloseReason == LineCloseReason.None
        && Manifest.Status is TimelineStatus.Active or TimelineStatus.Recovered or TimelineStatus.Incomplete;
}

/// <summary>Outcome of <see cref="RaceManifestFile.Read"/>.</summary>
public enum ManifestReadStatus : byte
{
    /// <summary>Read and valid.</summary>
    Ok = 0,
    /// <summary>No <c>race.json</c>.</summary>
    Missing = 1,
    /// <summary>Not JSON, wrong shape, invalid ids or values, too large: recover from the segment headers (06 §14.3).</summary>
    Corrupt = 2,
    /// <summary><c>formatVersion</c> newer than this build: left as it is, never rewritten (06 §10).</summary>
    NewerVersion = 3,
    /// <summary>The file exists but could not be read (IO error, no access).</summary>
    ReadError = 4,
}

/// <summary>Result of <see cref="RaceManifestFile.Read"/>; <see cref="Line"/> is set for Ok (and best effort for NewerVersion).</summary>
public sealed record ManifestReadResult(ManifestReadStatus Status, RaceLineManifest? Line, string? Detail);

/// <summary>
/// Atomic manifest <c>race.json</c> of a timeline (06 §2, 06 §8.1 "WriteAtomic", 06 §14.1). Written as a temporary
/// file → <c>Flush(true)</c> → replace, so a crash leaves either the old or the new manifest, never a mix. Read as
/// untrusted input (06 §14.3): size limit, no duplicate properties, every id and enum checked; a damaged manifest is
/// renamed to <c>race.json.corrupt-&lt;n&gt;</c> and never deleted (<see cref="QuarantineCorrupt"/>).
/// <para>
/// JSON, camelCase, written field by field with <see cref="Utf8JsonWriter"/> and read with <see cref="JsonDocument"/>
/// (no reflection). Unknown fields are ignored, missing optional fields get defaults; fields are only ever added
/// (<c>formatVersion</c>, 06 §10). Enums by name, times ISO 8601 UTC, unknown doubles omitted.
/// </para>
/// </summary>
public static class RaceManifestFile
{
    /// <summary>File name in the timeline folder (06 §2).</summary>
    public const string FileName = "race.json";

    /// <summary>A manifest larger than this is not read (untrusted input, 06 §14.3).</summary>
    public const int MaxFileBytes = 64 * 1024;

    /// <summary>Prefix of a quarantined manifest: <c>race.json.corrupt-&lt;n&gt;</c> (06 §14.3).</summary>
    public const string CorruptPrefix = FileName + ".corrupt-";

    private static readonly JsonWriterOptions WriterOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Indented = true,
    };

    private static readonly JsonDocumentOptions ReaderOptions = new()
    {
        AllowTrailingCommas = false,
        CommentHandling = JsonCommentHandling.Disallow,
        MaxDepth = 8,
        AllowDuplicateProperties = false,
    };

    public static string PathIn(string lineDirectory) => Path.Combine(lineDirectory, FileName);

    // ================================================================== write

    /// <summary>Writes <paramref name="line"/> atomically into <paramref name="lineDirectory"/> (which must exist).</summary>
    /// <exception cref="ArgumentException">The manifest is not valid (<see cref="Validate"/>).</exception>
    /// <exception cref="IOException">Disk full or IO error; the previous manifest stays as it was.</exception>
    /// <exception cref="UnauthorizedAccessException">No access.</exception>
    public static void Write(string lineDirectory, RaceLineManifest line) => Write(lineDirectory, line, FileStorageIo.Instance);

    internal static void Write(string lineDirectory, RaceLineManifest line, IStorageIo io)
    {
        RaceDirectory.GuardThread();
        ArgumentException.ThrowIfNullOrEmpty(lineDirectory);
        byte[] bytes = Serialize(line);
        io.WriteAtomic(PathIn(lineDirectory), bytes);
    }

    /// <summary>
    /// Checks what the file format needs: the contract invariants (<see cref="RaceManifest.IsValid"/>), defined enums,
    /// UTC times, a finite or NaN length ≥ 0, a finite first-frame time, closed ⇔ a close time.
    /// </summary>
    /// <exception cref="ArgumentException">The manifest cannot be stored as it is.</exception>
    public static void Validate(RaceLineManifest line)
    {
        ArgumentNullException.ThrowIfNull(line);
        var m = line.Manifest ?? throw new ArgumentException("manifest required", nameof(line));
        if (!m.IsValid) throw new ArgumentException("manifest violates its invariants (ids, space, status/reason)", nameof(line));
        if (m.FormatVersion > RaceManifest.CurrentFormatVersion) throw new ArgumentException("newer format version is never written", nameof(line));
        if (!Enum.IsDefined(m.Status) || !Enum.IsDefined(m.IncompleteReason) || !Enum.IsDefined(m.RaceKey.Space) || !Enum.IsDefined(line.CloseReason))
            throw new ArgumentException("undefined enum value", nameof(line));
        if (!double.IsFinite(m.RaceKey.FirstFrameSessionTime)) throw new ArgumentException("first frame time must be finite", nameof(line));
        if (!double.IsNaN(line.SessionLengthSeconds) && !(double.IsFinite(line.SessionLengthSeconds) && line.SessionLengthSeconds > 0))
            throw new ArgumentException("session length must be > 0 or NaN", nameof(line));
        foreach (var t in new[] { line.CreatedUtc, line.SessionStartedUtc, line.ClosedUtc })
            if (t is DateTime d && d.Kind != DateTimeKind.Utc) throw new ArgumentException("times must be UTC", nameof(line));
        if ((line.CloseReason == LineCloseReason.None) != (line.ClosedUtc is null))
            throw new ArgumentException("closed ⇔ close time", nameof(line));
    }

    /// <summary>UTF-8 JSON of <paramref name="line"/>.</summary>
    public static byte[] Serialize(RaceLineManifest line)
    {
        Validate(line);
        var m = line.Manifest;
        var k = m.RaceKey;
        var buffer = new ArrayBufferWriter<byte>(512);
        using (var w = new Utf8JsonWriter(buffer, WriterOptions))
        {
            w.WriteStartObject();
            w.WriteNumber("formatVersion", m.FormatVersion);
            w.WriteString("timelineId", m.TimelineId.ToString("D", CultureInfo.InvariantCulture));
            w.WriteStartObject("raceKey");
            w.WriteString("space", k.Space.ToString());
            w.WriteNumber("subSessionId", k.SubSessionId);
            w.WriteNumber("sessionNum", k.SessionNum);
            w.WriteNumber("trackId", k.TrackId);
            w.WriteNumber("rosterHash", k.RosterHash);
            w.WriteNumber("firstFrameSessionTime", k.FirstFrameSessionTime);
            if (k.RecordingGroupId != Guid.Empty) w.WriteString("recordingGroupId", k.RecordingGroupId.ToString("D", CultureInfo.InvariantCulture));
            if (k.ScenarioId is not null) w.WriteString("scenarioId", k.ScenarioId);
            w.WriteNumber("runNumber", k.RunNumber);
            w.WriteEndObject();
            w.WriteString("status", m.Status.ToString());
            w.WriteString("incompleteReason", m.IncompleteReason.ToString());
            WriteTime(w, "createdUtc", line.CreatedUtc);
            WriteTime(w, "sessionStartedUtc", line.SessionStartedUtc);
            if (!double.IsNaN(line.SessionLengthSeconds)) w.WriteNumber("sessionLengthSeconds", line.SessionLengthSeconds);
            w.WriteString("closeReason", line.CloseReason.ToString());
            WriteTime(w, "closedUtc", line.ClosedUtc);
            w.WriteEndObject();
        }
        return buffer.WrittenSpan.ToArray();
    }

    private static void WriteTime(Utf8JsonWriter w, string name, DateTime? t)
    {
        if (t is DateTime d) w.WriteString(name, d.ToString("O", CultureInfo.InvariantCulture));
    }

    // ================================================================== read

    /// <summary>Reads <c>race.json</c> of <paramref name="lineDirectory"/>. Never throws for missing, damaged or unreadable files.</summary>
    public static ManifestReadResult Read(string lineDirectory)
    {
        RaceDirectory.GuardThread();
        ArgumentException.ThrowIfNullOrEmpty(lineDirectory);
        string path = PathIn(lineDirectory);
        byte[] bytes;
        try
        {
            if (!File.Exists(path)) return new ManifestReadResult(ManifestReadStatus.Missing, null, null);
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 0);
            long length = fs.Length;
            if (length > MaxFileBytes) return new ManifestReadResult(ManifestReadStatus.Corrupt, null, "larger than " + MaxFileBytes + " bytes");
            bytes = new byte[length];
            fs.ReadExactly(bytes);
        }
        catch (FileNotFoundException)
        {
            return new ManifestReadResult(ManifestReadStatus.Missing, null, null);
        }
        catch (EndOfStreamException)
        {
            return new ManifestReadResult(ManifestReadStatus.ReadError, null, "file shrank while read");
        }
        catch (Exception ex) when (RaceDirectory.IsDiskProblem(ex))
        {
            return new ManifestReadResult(ManifestReadStatus.ReadError, null, ex.GetType().Name + ": " + ex.Message);
        }
        return Parse(bytes);
    }

    /// <summary>Parses manifest bytes (untrusted input). Never throws.</summary>
    public static ManifestReadResult Parse(ReadOnlySpan<byte> utf8)
    {
        if (utf8.Length > MaxFileBytes) return new ManifestReadResult(ManifestReadStatus.Corrupt, null, "too large");
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(utf8.ToArray(), ReaderOptions);
        }
        catch (JsonException ex)
        {
            return new ManifestReadResult(ManifestReadStatus.Corrupt, null, "not JSON: " + ex.Message);
        }
        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return Corrupt("root is not an object");
            if (!TryInt(root, "formatVersion", out int version) || version < 1) return Corrupt("formatVersion");
            bool newer = version > RaceManifest.CurrentFormatVersion;
            var line = TryBuild(root, version, out string? why);
            if (newer) return new ManifestReadResult(ManifestReadStatus.NewerVersion, line, "formatVersion " + version);
            return line is null ? Corrupt(why ?? "invalid") : new ManifestReadResult(ManifestReadStatus.Ok, line, null);
        }

        static ManifestReadResult Corrupt(string why) => new(ManifestReadStatus.Corrupt, null, why);
    }

    private static RaceLineManifest? TryBuild(JsonElement root, int version, out string? why)
    {
        why = null;
        if (!TryGuid(root, "timelineId", out Guid timeline) || timeline == Guid.Empty) { why = "timelineId"; return null; }
        if (!root.TryGetProperty("raceKey", out var rk) || rk.ValueKind != JsonValueKind.Object) { why = "raceKey"; return null; }
        if (!TryEnum(rk, "space", out HistorySpace space) || space == HistorySpace.Unknown) { why = "raceKey.space"; return null; }
        if (!TryLong(rk, "subSessionId", out long sub) || !TryInt(rk, "sessionNum", out int sessionNum)) { why = "raceKey ids"; return null; }
        if (!TryOptionalInt(rk, "trackId", out int trackId) || !TryOptionalULong(rk, "rosterHash", out ulong roster)
            || !TryOptionalDouble(rk, "firstFrameSessionTime", 0, out double firstFrame) || !double.IsFinite(firstFrame)
            || !TryOptionalInt(rk, "runNumber", out int run))
        {
            why = "raceKey fields";
            return null;
        }
        Guid group = Guid.Empty;
        if (rk.TryGetProperty("recordingGroupId", out _) && !TryGuid(rk, "recordingGroupId", out group)) { why = "recordingGroupId"; return null; }
        string? scenario = null;
        if (rk.TryGetProperty("scenarioId", out var sc))
        {
            if (sc.ValueKind != JsonValueKind.String) { why = "scenarioId"; return null; }
            scenario = sc.GetString();
        }
        if (!TryEnum(root, "status", out TimelineStatus status) || status == TimelineStatus.Unknown) { why = "status"; return null; }
        var incomplete = IncompleteReason.None;
        if (root.TryGetProperty("incompleteReason", out _) && !TryEnum(root, "incompleteReason", out incomplete)) { why = "incompleteReason"; return null; }
        var close = LineCloseReason.None;
        if (root.TryGetProperty("closeReason", out _) && !TryEnum(root, "closeReason", out close)) { why = "closeReason"; return null; }
        if (!TryOptionalTime(root, "createdUtc", out var created) || !TryOptionalTime(root, "sessionStartedUtc", out var started)
            || !TryOptionalTime(root, "closedUtc", out var closed))
        {
            why = "times";
            return null;
        }
        if (!TryOptionalDouble(root, "sessionLengthSeconds", double.NaN, out double length)) { why = "sessionLengthSeconds"; return null; }

        var key = new RaceKey
        {
            Space = space, SubSessionId = sub, SessionNum = sessionNum, TrackId = trackId, RosterHash = roster,
            FirstFrameSessionTime = firstFrame, RecordingGroupId = group, ScenarioId = scenario, RunNumber = run,
        };
        var line = new RaceLineManifest
        {
            Manifest = new RaceManifest
            {
                FormatVersion = Math.Min(version, RaceManifest.CurrentFormatVersion), TimelineId = timeline, RaceKey = key,
                Status = status, IncompleteReason = incomplete,
            },
            CreatedUtc = created, SessionStartedUtc = started, SessionLengthSeconds = length, CloseReason = close, ClosedUtc = closed,
        };
        try
        {
            Validate(line);
        }
        catch (ArgumentException ex)
        {
            why = ex.Message;
            return null;
        }
        return line with { Manifest = line.Manifest with { FormatVersion = version } };
    }

    private static bool TryInt(JsonElement o, string name, out int value)
    {
        value = 0;
        return o.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out value);
    }

    private static bool TryLong(JsonElement o, string name, out long value)
    {
        value = 0;
        return o.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt64(out value);
    }

    private static bool TryOptionalInt(JsonElement o, string name, out int value)
    {
        value = 0;
        return !o.TryGetProperty(name, out _) || TryInt(o, name, out value);
    }

    private static bool TryOptionalULong(JsonElement o, string name, out ulong value)
    {
        value = 0;
        if (!o.TryGetProperty(name, out var p)) return true;
        return p.ValueKind == JsonValueKind.Number && p.TryGetUInt64(out value);
    }

    private static bool TryOptionalDouble(JsonElement o, string name, double absent, out double value)
    {
        value = absent;
        if (!o.TryGetProperty(name, out var p)) return true;
        return p.ValueKind == JsonValueKind.Number && p.TryGetDouble(out value);
    }

    private static bool TryGuid(JsonElement o, string name, out Guid value)
    {
        value = Guid.Empty;
        return o.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String
            && Guid.TryParseExact(p.GetString(), "D", out value);
    }

    private static bool TryEnum<T>(JsonElement o, string name, out T value) where T : struct, Enum
    {
        value = default;
        if (!o.TryGetProperty(name, out var p) || p.ValueKind != JsonValueKind.String) return false;
        string? s = p.GetString();
        // Names only: digits ("1") and combined names are not accepted.
        if (string.IsNullOrEmpty(s) || !char.IsLetter(s[0]) || s.Contains(',')) return false;
        return Enum.TryParse(s, ignoreCase: false, out value) && Enum.IsDefined(value);
    }

    private static bool TryOptionalTime(JsonElement o, string name, out DateTime? value)
    {
        value = null;
        if (!o.TryGetProperty(name, out var p)) return true;
        if (p.ValueKind != JsonValueKind.String) return false;
        if (!DateTime.TryParseExact(p.GetString(), "O", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var d)
            || d.Kind != DateTimeKind.Utc)
            return false;
        value = d;
        return true;
    }

    // ================================================================== quarantine

    /// <summary>
    /// Renames a damaged <c>race.json</c> to <c>race.json.corrupt-&lt;n&gt;</c> with the smallest free n ≥ 1 (06 §14.3).
    /// The file is never deleted. Returns the new path.
    /// </summary>
    /// <exception cref="IOException">Rename failed.</exception>
    /// <exception cref="UnauthorizedAccessException">No access.</exception>
    public static string QuarantineCorrupt(string lineDirectory) => QuarantineCorrupt(lineDirectory, FileStorageIo.Instance);

    internal static string QuarantineCorrupt(string lineDirectory, IStorageIo io)
    {
        RaceDirectory.GuardThread();
        string target = FreeName(PathIn(lineDirectory), ".corrupt-", 1);
        io.Move(PathIn(lineDirectory), target);
        return target;
    }

    /// <summary><paramref name="path"/> + <paramref name="infix"/> + n for the smallest n ≥ <paramref name="first"/> no file has.</summary>
    internal static string FreeName(string path, string infix, int first)
    {
        for (int n = first; ; n++)
        {
            string candidate = path + infix + n.ToString(CultureInfo.InvariantCulture);
            if (!File.Exists(candidate) && !Directory.Exists(candidate)) return candidate;
        }
    }
}
