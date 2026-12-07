using System.Globalization;
using System.IO;
using System.Text;
using ApexHUD.Core.RaceControl.Contracts;

namespace ApexHUD.Core.RaceControl.Storage;

/// <summary>
/// The folders of race timelines on disk (06 §2):
/// <code>
/// %AppData%\ApexHUD\racecontrol\live\&lt;yyyyMMdd-HHmmss&gt;_&lt;track&gt;_&lt;subsession|offline&gt;_&lt;8 chars of TimelineId&gt;\
///     race.json          manifest, atomic write (<see cref="RaceManifestFile"/>)
///     events-000001.rcj  journal segments, append only (<see cref="JournalWriter"/>)
/// </code>
/// Folder names carry no names of people: only the creation time (UTC), the track cleaned to <c>[a-z0-9-]</c>, the
/// SubSessionId (or <c>offline</c>) and a prefix of the TimelineId. Every path is under a root the caller passes, so
/// tests use their own temporary folder; <see cref="DefaultLiveRoot"/> is only computed here, never created.
/// History thread or background recovery only — never the telemetry thread (AGENTS.md §6).
/// </summary>
public static class RaceDirectory
{
    /// <summary>Longest cleaned track part of a folder name.</summary>
    public const int MaxTrackChars = 40;

    /// <summary>Track part when the name is empty or has no usable character.</summary>
    public const string UnknownTrack = "track";

    /// <summary>Subsession part of an offline session (SubSessionId = 0, 05 §3.1).</summary>
    public const string OfflinePart = "offline";

    /// <summary><c>%AppData%\ApexHUD\racecontrol</c> (06 §2). Computed, not created.</summary>
    public static string DefaultRoot =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ApexHUD", "racecontrol");

    /// <summary><c>%AppData%\ApexHUD\racecontrol\live</c>: timelines of the live space (06 §2, D-13). Computed, not created.</summary>
    public static string DefaultLiveRoot => Path.Combine(DefaultRoot, "live");

    /// <summary>
    /// Cleans a track name from SessionInfo to <c>[a-z0-9-]</c> (06 §2): accents are dropped (<c>ü</c> → <c>u</c>),
    /// letters lower-cased, every other run of characters becomes one <c>-</c>, no <c>-</c> at either end, at most
    /// <see cref="MaxTrackChars"/> characters. Empty result → <see cref="UnknownTrack"/>.
    /// </summary>
    public static string SanitizeTrack(string? trackName)
    {
        if (string.IsNullOrWhiteSpace(trackName)) return UnknownTrack;
        string decomposed = trackName.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(Math.Min(decomposed.Length, MaxTrackChars));
        bool dash = false;
        foreach (char raw in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(raw) == UnicodeCategory.NonSpacingMark) continue;
            char c = char.ToLowerInvariant(raw);
            if ((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9'))
            {
                if (dash && sb.Length > 0)
                {
                    if (sb.Length + 2 > MaxTrackChars) break; // never end on a dash
                    sb.Append('-');
                }
                dash = false;
                sb.Append(c);
                if (sb.Length >= MaxTrackChars) break;
            }
            else
            {
                dash = true;
            }
        }
        string s = sb.ToString();
        return s.Length == 0 ? UnknownTrack : s;
    }

    /// <summary>
    /// Folder name of a timeline (06 §2): <c>yyyyMMdd-HHmmss_track_subsession_xxxxxxxx</c>. The time is the creation
    /// time in UTC; the last part is the first 8 hex digits of <paramref name="timelineId"/>.
    /// </summary>
    public static string FolderName(DateTime createdUtc, string? trackName, RaceKey raceKey, Guid timelineId)
    {
        if (createdUtc.Kind != DateTimeKind.Utc) throw new ArgumentException("UTC time expected", nameof(createdUtc));
        if (timelineId == Guid.Empty) throw new ArgumentOutOfRangeException(nameof(timelineId));
        string sub = raceKey.SubSessionId > 0 ? raceKey.SubSessionId.ToString(CultureInfo.InvariantCulture) : OfflinePart;
        return createdUtc.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "_" + SanitizeTrack(trackName) + "_" + sub
            + "_" + timelineId.ToString("N", CultureInfo.InvariantCulture)[..8];
    }

    /// <summary>
    /// Parses the SubSessionId part of a folder name made by <see cref="FolderName"/>: the number, 0 for
    /// <see cref="OfflinePart"/>, null when the name has another shape. Used only to rebuild a lost manifest.
    /// </summary>
    public static long? SubSessionIdOf(string folderName)
    {
        if (string.IsNullOrEmpty(folderName)) return null;
        string[] parts = folderName.Split('_');
        if (parts.Length < 4) return null;
        string sub = parts[^2];
        if (sub == OfflinePart) return 0;
        return long.TryParse(sub, NumberStyles.None, CultureInfo.InvariantCulture, out long id) && id > 0 ? id : null;
    }

    /// <summary>
    /// Creates the folder of a new timeline under <paramref name="liveRoot"/> and writes its manifest (status
    /// <see cref="TimelineStatus.Active"/>) atomically. The journal itself is started by the caller
    /// (<see cref="JournalWriter.CreateNew"/>). Never throws for disk problems: no space or no access →
    /// <see cref="LineCreateResult.MemoryOnly"/> with the reason (06 §14.3, 05 §13).
    /// </summary>
    public static LineCreateResult CreateLine(string liveRoot, Guid timelineId, RaceKey raceKey, string? trackName, DateTime createdUtc,
        DateTime? sessionStartedUtc = null, double sessionLengthSeconds = double.NaN)
        => CreateLine(liveRoot, timelineId, raceKey, trackName, createdUtc, sessionStartedUtc, sessionLengthSeconds, FileStorageIo.Instance);

    internal static LineCreateResult CreateLine(string liveRoot, Guid timelineId, RaceKey raceKey, string? trackName, DateTime createdUtc,
        DateTime? sessionStartedUtc, double sessionLengthSeconds, IStorageIo io)
    {
        GuardThread();
        ArgumentException.ThrowIfNullOrEmpty(liveRoot);
        ArgumentNullException.ThrowIfNull(io);
        var line = new RaceLineManifest
        {
            Manifest = new RaceManifest { TimelineId = timelineId, RaceKey = raceKey, Status = TimelineStatus.Active },
            CreatedUtc = createdUtc,
            SessionStartedUtc = sessionStartedUtc,
            SessionLengthSeconds = sessionLengthSeconds,
        };
        RaceManifestFile.Validate(line); // programming errors (bad ids, local times) are not disk problems: they throw
        string name = FolderName(createdUtc, trackName, raceKey, timelineId);
        try
        {
            io.CreateDirectory(liveRoot);
            string dir = Path.Combine(liveRoot, name);
            for (int n = 2; Directory.Exists(dir); n++) dir = Path.Combine(liveRoot, name + "-" + n.ToString(CultureInfo.InvariantCulture));
            io.CreateDirectory(dir);
            RaceManifestFile.Write(dir, line, io);
            return new LineCreateResult(dir, line, MemoryOnlyReason.None, null);
        }
        catch (Exception ex) when (IsDiskProblem(ex))
        {
            var reason = JournalWriteResult.ToMemoryOnlyReason(JournalWriter.Classify(ex));
            return new LineCreateResult(null, line, reason, ex.GetType().Name + ": " + ex.Message);
        }
    }

    /// <summary>
    /// Closes a timeline (06 §8.2 p.6): only when another race began in the same space, when the session is over by its
    /// own rules, or when the user closed it — there is no timer after the start of ApexHUD (06 §14.4). Closing changes
    /// only the manifest, written atomically: <see cref="LineCloseReason"/> and the time are recorded and the status is
    /// mapped by <see cref="Closed"/>. Journal files are never touched or deleted (06 §9.3, §14.5); the timeline can be
    /// continued later (<see cref="Recovery.Reopen"/>). Never throws for disk problems.
    /// </summary>
    /// <param name="lineDirectory">Timeline folder.</param>
    /// <param name="reason">Why it closes.</param>
    /// <param name="closedUtc">When.</param>
    /// <param name="journalIncomplete">None when the caller's final <c>Flush</c> succeeded without failed ranges; otherwise
    /// the reason, and the timeline closes <see cref="TimelineStatus.Incomplete"/> (DL-029).</param>
    public static LineUpdateResult CloseLine(string lineDirectory, LineCloseReason reason, DateTime closedUtc,
        IncompleteReason journalIncomplete = IncompleteReason.None)
        => CloseLine(lineDirectory, reason, closedUtc, journalIncomplete, FileStorageIo.Instance);

    internal static LineUpdateResult CloseLine(string lineDirectory, LineCloseReason reason, DateTime closedUtc,
        IncompleteReason journalIncomplete, IStorageIo io)
    {
        if (reason == LineCloseReason.None || !Enum.IsDefined(reason)) throw new ArgumentOutOfRangeException(nameof(reason));
        if (closedUtc.Kind != DateTimeKind.Utc) throw new ArgumentException("UTC time expected", nameof(closedUtc));
        if (!Enum.IsDefined(journalIncomplete)) throw new ArgumentOutOfRangeException(nameof(journalIncomplete));
        return Update(lineDirectory, line => Closed(line, reason, closedUtc, journalIncomplete), io);
    }

    /// <summary>
    /// The manifest of <paramref name="line"/> after closing it for <paramref name="reason"/> (pure). Closing never makes a
    /// timeline Aborted (06 §14.5): Active → Closed (the final <c>Flush</c> succeeded) or Incomplete with
    /// <paramref name="journalIncomplete"/>; Recovered and Incomplete keep their status (a recovered timeline was never
    /// closed correctly, DL-030). A timeline that is not open stays as it is.
    /// </summary>
    public static RaceLineManifest Closed(RaceLineManifest line, LineCloseReason reason, DateTime closedUtc,
        IncompleteReason journalIncomplete = IncompleteReason.None)
    {
        ArgumentNullException.ThrowIfNull(line);
        if (!line.IsOpen) return line;
        var m = line.Manifest;
        if (journalIncomplete != IncompleteReason.None && m.Status != TimelineStatus.Incomplete)
            m = m with { Status = TimelineStatus.Incomplete, IncompleteReason = journalIncomplete };
        else if (m.Status == TimelineStatus.Active)
            m = m with { Status = TimelineStatus.Closed };
        return line with { Manifest = m, CloseReason = reason, ClosedUtc = closedUtc };
    }

    /// <summary>
    /// The user's explicit refusal of a saved timeline (06 §14.5): status <see cref="TimelineStatus.Aborted"/>, closed by
    /// the user. Only the manifest changes: the journal stays on disk (deleting is a separate user action through the
    /// Recycle Bin, not in the MVP, 06 §9.3). An aborted timeline is not continued. Never throws for disk problems.
    /// </summary>
    public static LineUpdateResult AbortLine(string lineDirectory, DateTime closedUtc) => AbortLine(lineDirectory, closedUtc, FileStorageIo.Instance);

    internal static LineUpdateResult AbortLine(string lineDirectory, DateTime closedUtc, IStorageIo io)
    {
        if (closedUtc.Kind != DateTimeKind.Utc) throw new ArgumentException("UTC time expected", nameof(closedUtc));
        return Update(lineDirectory, line => line.Status == TimelineStatus.Aborted ? line : line with
        {
            Manifest = line.Manifest with { Status = TimelineStatus.Aborted, IncompleteReason = IncompleteReason.None },
            CloseReason = line.CloseReason == LineCloseReason.None ? LineCloseReason.User : line.CloseReason,
            ClosedUtc = line.ClosedUtc ?? closedUtc,
        }, io);
    }

    /// <summary>
    /// Marks the journal of a timeline incomplete (05 §7.5, DL-029) without closing it: Active, Recovered or Closed →
    /// <see cref="TimelineStatus.Incomplete"/> with <paramref name="reason"/>; an Incomplete one keeps its first reason;
    /// Aborted stays. When this write is refused the manifest stays as it was and the next start decides from the
    /// segments (DL-030). Never throws for disk problems.
    /// </summary>
    public static LineUpdateResult MarkIncomplete(string lineDirectory, IncompleteReason reason) => MarkIncomplete(lineDirectory, reason, FileStorageIo.Instance);

    internal static LineUpdateResult MarkIncomplete(string lineDirectory, IncompleteReason reason, IStorageIo io)
    {
        if (reason == IncompleteReason.None || !Enum.IsDefined(reason)) throw new ArgumentOutOfRangeException(nameof(reason));
        return Update(lineDirectory, line => line.Status is TimelineStatus.Incomplete or TimelineStatus.Aborted ? line
            : line with { Manifest = line.Manifest with { Status = TimelineStatus.Incomplete, IncompleteReason = reason } }, io);
    }

    private static LineUpdateResult Update(string lineDirectory, Func<RaceLineManifest, RaceLineManifest> change, IStorageIo io)
    {
        GuardThread();
        ArgumentException.ThrowIfNullOrEmpty(lineDirectory);
        ArgumentNullException.ThrowIfNull(io);
        var read = RaceManifestFile.Read(lineDirectory);
        if (read.Status != ManifestReadStatus.Ok || read.Line is null)
            return new LineUpdateResult(false, read.Line, MemoryOnlyReason.None, "manifest not readable: " + read.Status);
        var changed = change(read.Line);
        if (changed == read.Line) return new LineUpdateResult(true, changed, MemoryOnlyReason.None, null);
        try
        {
            RaceManifestFile.Write(lineDirectory, changed, io);
            return new LineUpdateResult(true, changed, MemoryOnlyReason.None, null);
        }
        catch (Exception ex) when (IsDiskProblem(ex))
        {
            return new LineUpdateResult(false, read.Line, JournalWriteResult.ToMemoryOnlyReason(JournalWriter.Classify(ex)), ex.GetType().Name + ": " + ex.Message);
        }
    }

    /// <summary>
    /// Saved timelines of the live space (06 §14.5): every folder of <paramref name="liveRoot"/> with a valid manifest of
    /// space Live — <c>RaceKey</c>, <c>TimelineId</c>, status and the time of the last event (last write time of the newest
    /// segment) — in folder order. Reads the manifests and file times only: no journal is read or folded. Folders without a
    /// readable manifest are counted in <see cref="SavedCatalog.Unlisted"/> (the startup recovery rebuilds them). Never
    /// throws for disk problems.
    /// </summary>
    public static SavedCatalog ListSaved(string liveRoot)
    {
        GuardThread();
        ArgumentException.ThrowIfNullOrEmpty(liveRoot);
        IReadOnlyList<string> dirs;
        try
        {
            dirs = ListLines(liveRoot);
        }
        catch (Exception ex) when (IsDiskProblem(ex))
        {
            return new SavedCatalog([], 0, JournalWriteResult.ToMemoryOnlyReason(JournalWriter.Classify(ex)));
        }
        var lines = new List<SavedLine>(dirs.Count);
        int unlisted = 0;
        foreach (string dir in dirs)
        {
            var read = RaceManifestFile.Read(dir);
            if (read.Status == ManifestReadStatus.Ok && read.Line!.RaceKey.Space == HistorySpace.Live)
                lines.Add(new SavedLine(dir, read.Line, LastWriteUtc(dir)));
            else if (read.Status != ManifestReadStatus.Ok)
                unlisted++;
        }
        return new SavedCatalog(lines, unlisted, MemoryOnlyReason.None);
    }

    /// <summary>
    /// Wall time of the last journal write of a timeline: the latest last write time of its segments (kept when a damaged
    /// tail is cut, never moved by a manifest write); null when it has no segment or the times cannot be read.
    /// </summary>
    internal static DateTime? LastWriteUtc(string lineDirectory)
    {
        try
        {
            DateTime? last = null;
            foreach (var (_, path) in JournalFormat.ListSegments(lineDirectory))
            {
                var t = File.GetLastWriteTimeUtc(path);
                if (t.Year > 1601 && (last is null || t > last)) last = t;
            }
            return last;
        }
        catch (Exception ex) when (IsDiskProblem(ex))
        {
            return null;
        }
    }

    /// <summary>
    /// Timeline folders under <paramref name="liveRoot"/> in creation order (ordinal folder name: it starts with the
    /// UTC time). Only folders with a manifest or journal segments. Empty when the root does not exist.
    /// </summary>
    /// <exception cref="IOException">The root cannot be listed.</exception>
    /// <exception cref="UnauthorizedAccessException">No access to the root.</exception>
    public static IReadOnlyList<string> ListLines(string liveRoot)
    {
        GuardThread();
        ArgumentException.ThrowIfNullOrEmpty(liveRoot);
        var list = new List<string>();
        if (!Directory.Exists(liveRoot)) return list;
        foreach (string dir in Directory.EnumerateDirectories(liveRoot, "*", SearchOption.TopDirectoryOnly))
        {
            if (File.Exists(Path.Combine(dir, RaceManifestFile.FileName)) || File.Exists(Path.Combine(dir, RaceManifestFile.FileName + ".tmp"))
                || JournalFormat.ListSegments(dir).Count > 0
                || Directory.EnumerateFiles(dir, RaceManifestFile.FileName + ".corrupt-*").Any())
                list.Add(dir);
        }
        list.Sort((a, b) => string.CompareOrdinal(Path.GetFileName(a), Path.GetFileName(b)));
        return list;
    }

    /// <summary>Errors of the disk (no space, no access, IO), as opposed to programming errors.</summary>
    internal static bool IsDiskProblem(Exception ex) => ex is IOException or UnauthorizedAccessException or System.Security.SecurityException;

    internal static void GuardThread()
    {
        if (Thread.CurrentThread.Name == JournalWriter.TelemetryThreadName)
            throw new InvalidOperationException("storage IO on the telemetry thread (AGENTS.md §6, 05 §2)");
    }
}

/// <summary>Why a timeline was closed (06 §8.2 p.6). There is deliberately no "timer" reason (06 §14.4).</summary>
public enum LineCloseReason : byte
{
    /// <summary>Open.</summary>
    None = 0,
    /// <summary>Another race began in the same history space.</summary>
    NewRace = 1,
    /// <summary>The session is over by its own rules: ended, or <c>StartedUtc</c> + session length + 1 h passed, or
    /// 48 h after the last event when the length is unknown.</summary>
    SessionOver = 2,
    /// <summary>The user closed it.</summary>
    User = 3,
}

/// <summary>Result of <see cref="RaceDirectory.CreateLine(string, Guid, RaceKey, string?, DateTime, DateTime?, double)"/>.</summary>
/// <param name="Directory">The timeline folder; null when it could not be created.</param>
/// <param name="Line">The manifest written (or that would have been written).</param>
/// <param name="MemoryOnlyReason">None on success; otherwise history continues in memory only (06 §14.3).</param>
/// <param name="Detail">Diagnostic text of the failure (no names of people).</param>
public sealed record LineCreateResult(string? Directory, RaceLineManifest Line, MemoryOnlyReason MemoryOnlyReason, string? Detail)
{
    public bool Ok => Directory is not null && MemoryOnlyReason == MemoryOnlyReason.None;
    public bool MemoryOnly => !Ok;
}

/// <summary>Result of a manifest change (<see cref="RaceDirectory.CloseLine(string, LineCloseReason, DateTime, IncompleteReason)"/>,
/// <see cref="RaceDirectory.AbortLine(string, DateTime)"/>, <see cref="RaceDirectory.MarkIncomplete(string, IncompleteReason)"/>).</summary>
/// <param name="Ok">The manifest on disk holds <paramref name="Line"/>.</param>
/// <param name="Line">The manifest now on disk (the previous one when the write failed); null when it was not readable.</param>
/// <param name="MemoryOnlyReason">None, or why the disk refused the write.</param>
/// <param name="Detail">Diagnostic text (no names of people).</param>
public sealed record LineUpdateResult(bool Ok, RaceLineManifest? Line, MemoryOnlyReason MemoryOnlyReason, string? Detail);

/// <summary>A saved timeline of the live space (06 §14.5): its folder, its manifest and the time of its last event.</summary>
/// <param name="Directory">Timeline folder.</param>
/// <param name="Line">Manifest: <c>TimelineId</c>, <c>RaceKey</c>, status, close reason.</param>
/// <param name="LastEventUtc">Last write time of the newest segment; null when it has no segment.</param>
public sealed record SavedLine(string Directory, RaceLineManifest Line, DateTime? LastEventUtc)
{
    public Guid TimelineId => Line.TimelineId;
    public RaceKey RaceKey => Line.RaceKey;
    public TimelineStatus Status => Line.Status;
    public bool IsOpen => Line.IsOpen;
}

/// <summary>Result of <see cref="RaceDirectory.ListSaved"/>.</summary>
/// <param name="Lines">Saved timelines of the live space, in folder order.</param>
/// <param name="Unlisted">Timeline folders without a readable manifest of this format version.</param>
/// <param name="Failure">None, or why the live folder could not be listed.</param>
public sealed record SavedCatalog(IReadOnlyList<SavedLine> Lines, int Unlisted, MemoryOnlyReason Failure);

/// <summary>The file operations of the storage that change the disk (test seam for full disks and denied access).</summary>
internal interface IStorageIo
{
    void CreateDirectory(string path);
    /// <summary>Writes <paramref name="bytes"/> to a temporary file, <c>Flush(true)</c>, then replaces <paramref name="path"/>.</summary>
    void WriteAtomic(string path, ReadOnlySpan<byte> bytes);
    /// <summary>Copies <paramref name="count"/> bytes from <paramref name="offset"/> of <paramref name="source"/> into a
    /// new file <paramref name="destination"/> (never overwrites) and flushes it to the disk.</summary>
    void CopyRange(string source, long offset, long count, string destination);
    /// <summary>Cuts <paramref name="path"/> to <paramref name="length"/> bytes, flushes, keeps its last write time.</summary>
    void Truncate(string path, long length);
    /// <summary>Renames a file; never overwrites.</summary>
    void Move(string from, string to);
}

/// <summary>The real file system.</summary>
internal sealed class FileStorageIo : IStorageIo
{
    public static readonly FileStorageIo Instance = new();

    public void CreateDirectory(string path) => Directory.CreateDirectory(path);

    public void WriteAtomic(string path, ReadOnlySpan<byte> bytes)
    {
        string tmp = path + ".tmp";
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 0, FileOptions.None))
        {
            fs.Write(bytes);
            fs.Flush(flushToDisk: true);
        }
        try
        {
            if (File.Exists(path)) File.Replace(tmp, path, destinationBackupFileName: null, ignoreMetadataErrors: true);
            else File.Move(tmp, path, overwrite: false);
        }
        catch
        {
            // The replace was refused (no access, read-only target): the previous file stays; our own temporary copy is
            // removed so a repeated attempt at the next start leaves the folder as it was. Best effort only.
            try { File.Delete(tmp); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }

    public void CopyRange(string source, long offset, long count, string destination)
    {
        if (count < 0 || count > int.MaxValue) throw new ArgumentOutOfRangeException(nameof(count));
        var buffer = new byte[(int)count];
        using (var src = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 0))
        {
            src.Seek(offset, SeekOrigin.Begin);
            src.ReadExactly(buffer);
        }
        using var dst = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 0);
        dst.Write(buffer);
        dst.Flush(flushToDisk: true);
    }

    public void Truncate(string path, long length)
    {
        DateTime lastWrite = File.GetLastWriteTimeUtc(path);
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.Read, bufferSize: 0))
        {
            fs.SetLength(length);
            fs.Flush(flushToDisk: true);
        }
        // The last write time of the newest segment dates the last event (48 h rule of 06 §8.2 p.6): cutting the
        // damaged tail must not move it.
        File.SetLastWriteTimeUtc(path, lastWrite);
    }

    public void Move(string from, string to) => File.Move(from, to, overwrite: false);
}
