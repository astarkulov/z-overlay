using System.Globalization;
using System.IO;
using ApexHUD.Core.RaceControl.Contracts;

namespace ApexHUD.Core.RaceControl.Storage;

/// <summary>What <see cref="Recovery.RecoverActive"/> did.</summary>
public enum RecoveryOutcome : byte
{
    /// <summary>No open timeline (or every open one was closed by 06 §8.2 p.6).</summary>
    NothingToRecover = 0,
    /// <summary>An open timeline was folded from its journal. Writing continues only when
    /// <see cref="RecoveryResult.CanContinueWriting"/> (else memory only, with the reason).</summary>
    Recovered = 1,
    /// <summary>A segment has a newer format version: the events before it are returned, nothing on disk was changed,
    /// the timeline is never continued (06 §14.3).</summary>
    ViewOnly = 2,
    /// <summary>The folder could not even be listed: memory only, with the reason; no events.</summary>
    Failed = 3,
}

/// <summary>A timeline that recovery closed by the rules of 06 §8.2 p.6.</summary>
/// <param name="Directory">Timeline folder.</param>
/// <param name="Reason">Another race began later in the space (<see cref="LineCloseReason.NewRace"/>) or the session is
/// over by its rules (<see cref="LineCloseReason.SessionOver"/>).</param>
/// <param name="Status">Status written (Aborted for a recovered timeline that never continued, 06 §11).</param>
/// <param name="Written">The manifest was written; false when the disk refused (it is closed again next time).</param>
public sealed record ClosedLine(string Directory, LineCloseReason Reason, TimelineStatus Status, bool Written);

/// <summary>Limits of <see cref="Recovery"/>; the defaults are the values of 06 §8.2 and §14.3.</summary>
public sealed record RecoveryOptions
{
    /// <summary>All segments of a timeline together (06 §14.3: 2 GiB). At the limit the timeline is not continued on disk.</summary>
    public long MaxLineBytes { get; init; } = JournalFormat.MaxLineBytes;

    /// <summary>Test seam: file operations that change the disk.</summary>
    internal IStorageIo? Io { get; init; }
}

/// <summary>Result of <see cref="Recovery.RecoverActive"/>. Never carries an exception: disk problems are a reason.</summary>
public sealed class RecoveryResult
{
    internal RecoveryResult(RecoveryOutcome outcome) => Outcome = outcome;

    public RecoveryOutcome Outcome { get; internal set; }

    /// <summary>Folder of the recovered timeline; null when none.</summary>
    public string? LineDirectory { get; internal set; }

    /// <summary>Its manifest as it is now on disk (or as it would be when the write failed).</summary>
    public RaceLineManifest? Line { get; internal set; }

    /// <summary>Events of the whole valid batches of all segments, in <c>Seq</c> order, without duplicates by <c>Seq</c>
    /// or natural key (05 §7.3). Unknown kinds are left out (<see cref="SkippedUnknown"/>).</summary>
    public IReadOnlyList<RaceEvent> Events { get; internal set; } = [];

    /// <summary>Events skipped as unknown kind or newer schema (06 §14.3); the projections mark a quality gap.</summary>
    public int SkippedUnknown { get; internal set; }

    /// <summary>Events left out because their <c>Seq</c> or natural key was already restored (05 §7.3).</summary>
    public int DuplicatesDropped { get; internal set; }

    /// <summary>The <c>Seq</c> the first new event of the timeline carries: last valid <c>Seq</c> of the journal + 1.</summary>
    public long NextSeq { get; internal set; } = 1;

    /// <summary>Latest session time in the journal; NaN when it has no event. Start of the <c>ProcessRestart</c> gap.</summary>
    public double LastSessionTime { get; internal set; } = double.NaN;

    /// <summary>Why the valid data of the journal ends (<see cref="JournalStopReason.None"/>: no damage was found).</summary>
    public JournalStopReason StopReason { get; internal set; }

    /// <summary>None, or why history continues in memory only (06 §14.3, 05 §13).</summary>
    public MemoryOnlyReason MemoryOnlyReason { get; internal set; }

    /// <summary>Diagnostics (no names of people).</summary>
    public IReadOnlyList<string> Notes => _notes;
    internal readonly List<string> _notes = new();

    /// <summary><c>*.corrupt-tail</c> files written by this run (a copy is always written before a cut).</summary>
    public IReadOnlyList<string> CorruptTails => _corruptTails;
    internal readonly List<string> _corruptTails = new();

    /// <summary>Files moved aside by this run (damaged manifest, unusable or unreachable segments). Never deleted.</summary>
    public IReadOnlyList<string> Quarantined => _quarantined;
    internal readonly List<string> _quarantined = new();

    /// <summary>Damaged tails left in place: larger than 1 MiB (a copy would be partial, so nothing is cut) or not cut
    /// because the disk refused.</summary>
    public IReadOnlyList<(string Segment, long Bytes)> TailsKept => _tailsKept;
    internal readonly List<(string, long)> _tailsKept = new();

    /// <summary>The manifest was missing, damaged or disagreed with the segment headers and was rebuilt from the journal.</summary>
    public bool ManifestRebuilt { get; internal set; }

    /// <summary>Timelines closed by this run (06 §8.2 p.6).</summary>
    public IReadOnlyList<ClosedLine> ClosedLines => _closed;
    internal readonly List<ClosedLine> _closed = new();

    /// <summary>Wall time of the last journal write (last write time of the newest segment); null when unknown.</summary>
    public DateTime? LastEventUtc { get; internal set; }

    /// <summary>When the session is over by its rules (06 §8.2 p.6); the timeline stays open until then.</summary>
    public DateTime? CloseDeadlineUtc { get; internal set; }

    /// <summary>Bytes of the journal segments of the timeline after recovery.</summary>
    public long JournalBytes { get; internal set; }

    /// <summary>Recovered and writing may continue in a new segment (<see cref="JournalWriter.ContinueInNewSegment"/>).</summary>
    public bool CanContinueWriting => Outcome == RecoveryOutcome.Recovered && MemoryOnlyReason == MemoryOnlyReason.None;

    /// <summary>
    /// The first event after recovery when the same race is connected again (06 §8.2 p.5, 06 §14.4):
    /// <c>TelemetryGapDetected{ProcessRestart}</c> from the last session time in the journal to the first new frame,
    /// with <c>Seq</c> = <see cref="NextSeq"/>. Its natural key (reason, start) is the same for every recovery of the same
    /// journal, so a repeated recovery cannot add a second copy (05 §7.3).
    /// </summary>
    public RaceEvent CreateRestartGap(double firstFrameSessionTime, int sessionNum, long sourceGeneration = 0)
    {
        if (Outcome != RecoveryOutcome.Recovered) throw new InvalidOperationException("no recovered timeline");
        if (!double.IsFinite(firstFrameSessionTime)) throw new ArgumentOutOfRangeException(nameof(firstFrameSessionTime));
        return RaceEvent.Create(NextSeq, RaceEventKind.TelemetryGapDetected, firstFrameSessionTime, sessionNum, -1, -1,
            ValueOrigin.Observed, EventQuality.None,
            new TelemetryGapPayload
            {
                FromSessionTime = LastSessionTime, ToSessionTime = firstFrameSessionTime, Reason = GapReason.ProcessRestart,
                SourceGeneration = sourceGeneration,
            });
    }
}

/// <summary>
/// Basic recovery of the MVP (06 §8.2 p.1, 2, 4, 5 and p.6; 06 §14; amendment A): no checkpoints — the open timeline is
/// folded from the start of its journal. Hardening extends this with checkpoints (STOR-02), it does not replace it.
/// <list type="number">
/// <item>Find the open timelines in the live folder (06 §2): manifest status Active, Recovered or Incomplete and not
/// closed. A missing or damaged manifest is rebuilt from the segment headers (<c>TimelineId</c>) and the journal; the
/// damaged file is renamed <c>race.json.corrupt-&lt;n&gt;</c>, never deleted (06 §14.3).</item>
/// <item>Close what 06 §8.2 p.6 closes: older open timelines (another race began later in the same space) and a
/// timeline whose session is over by its rules — <c>StartedUtc</c> + session length + 1 h, or 48 h after the last event
/// when the length is unknown. There is no timer after the start of ApexHUD: a user may come back after many hours
/// (06 §14.4).</item>
/// <item>Read all segments in order with <c>Seq</c> continuous across segment boundaries (<see cref="JournalReader"/>);
/// how long the timeline was not written does not matter. Only whole valid batches count.</item>
/// <item>A damaged tail of ≤ 1 MiB is copied to <c>&lt;segment&gt;.corrupt-tail</c> and flushed, then the segment is cut
/// at the last valid batch. Larger tails are kept uncut (no data is removed without a full copy). A segment without a
/// usable header is renamed to <c>.corrupt-tail</c> as a whole; segments after the end of the valid data are renamed
/// <c>.unread-&lt;n&gt;</c>, so the continuation in a new segment is read next time.</item>
/// <item>The manifest becomes Recovered (06 §8.2 p.4); continuation is a new segment with <see cref="RecoveryResult.NextSeq"/>
/// and the <c>ProcessRestart</c> gap first (<see cref="RecoveryResult.CreateRestartGap"/>, HIST-06).</item>
/// </list>
/// Idempotent: a second recovery of the same folder finds nothing to repair and returns the same events, the same
/// <c>NextSeq</c> and leaves the files as they are (06 §14.3). Disk problems never escape as exceptions: the result is
/// "memory only" with the reason (06 §14.3, 05 §13). History thread or background — never the telemetry thread.
/// </summary>
public static class Recovery
{
    /// <summary>A damaged tail up to this size is copied to <c>*.corrupt-tail</c> and then cut (06 §8.2 p.2, §14.3).</summary>
    public const int MaxTailCopyBytes = 1 << 20;

    /// <summary>Margin after the session length (06 §8.2 p.6: + 1 h).</summary>
    public static readonly TimeSpan SessionEndMargin = TimeSpan.FromHours(1);

    /// <summary>Without a known session length the timeline closes this long after its last event (06 §8.2 p.6: 48 h).</summary>
    public static readonly TimeSpan UnknownLengthTimeout = TimeSpan.FromHours(48);

    /// <summary>Suffix of a saved damaged tail.</summary>
    public const string CorruptTailSuffix = ".corrupt-tail";

    /// <summary>Infix of a segment after the end of the valid data: <c>events-000003.rcj.unread-1</c>.</summary>
    public const string UnreadInfix = ".unread-";

    /// <summary>
    /// When an open timeline is over by the rules of its session (06 §8.2 p.6): with a known length,
    /// <c>StartedUtc</c> + length + 1 h, where <c>StartedUtc</c> is the manifest's, or else the wall time of the last
    /// event minus its session time; without a known length, 48 h after the last event. Pure.
    /// </summary>
    /// <param name="line">Manifest (start and length when known).</param>
    /// <param name="journalSessionLength">Length from the journal's <c>RaceSessionStarted</c>; NaN when none.</param>
    /// <param name="lastSessionTime">Latest session time in the journal; NaN when none.</param>
    /// <param name="lastEventUtc">Wall time of the last journal write.</param>
    public static DateTime CloseDeadlineUtc(RaceLineManifest line, double journalSessionLength, double lastSessionTime, DateTime lastEventUtc)
    {
        ArgumentNullException.ThrowIfNull(line);
        double length = IsLength(line.SessionLengthSeconds) ? line.SessionLengthSeconds : journalSessionLength;
        if (IsLength(length))
        {
            DateTime? start = line.SessionStartedUtc;
            if (start is null && double.IsFinite(lastSessionTime) && lastSessionTime >= 0)
                start = lastEventUtc - TimeSpan.FromSeconds(lastSessionTime);
            if (start is DateTime s) return s + TimeSpan.FromSeconds(length) + SessionEndMargin;
        }
        return lastEventUtc + UnknownLengthTimeout;
    }

    private static bool IsLength(double seconds) => double.IsFinite(seconds) && seconds > 0;

    /// <summary>
    /// Recovers the open timeline of <paramref name="liveRoot"/> (06 §8.2). <paramref name="nowUtc"/> is the wall clock
    /// of the closing rule. Never throws for disk problems.
    /// </summary>
    public static RecoveryResult RecoverActive(string liveRoot, DateTime nowUtc, RecoveryOptions? options = null)
    {
        RaceDirectory.GuardThread();
        ArgumentException.ThrowIfNullOrEmpty(liveRoot);
        if (nowUtc.Kind != DateTimeKind.Utc) throw new ArgumentException("UTC time expected", nameof(nowUtc));
        options ??= new RecoveryOptions();
        var io = options.Io ?? FileStorageIo.Instance;

        IReadOnlyList<string> dirs;
        try
        {
            dirs = RaceDirectory.ListLines(liveRoot);
        }
        catch (Exception ex) when (RaceDirectory.IsDiskProblem(ex))
        {
            var failed = new RecoveryResult(RecoveryOutcome.Failed) { MemoryOnlyReason = Reason(ex) };
            failed._notes.Add("live folder not readable: " + ex.GetType().Name);
            return failed;
        }

        var result = new RecoveryResult(RecoveryOutcome.NothingToRecover);
        var plans = new List<LinePlan>();
        foreach (string dir in dirs)
        {
            var plan = Plan(dir, result);
            if (plan is not null) plans.Add(plan);
        }
        if (plans.Count == 0) return result;

        // 06 §8.2 p.6: another race began later in the same space → the older open timelines are closed.
        for (int i = 0; i < plans.Count - 1; i++)
            Close(plans[i], LineCloseReason.NewRace, nowUtc, io, result);

        var current = plans[^1];
        var (lastEventUtc, deadline) = Deadline(current, nowUtc);
        if (nowUtc >= deadline)
        {
            Close(current, LineCloseReason.SessionOver, nowUtc, io, result);
            return result;
        }

        result.Outcome = RecoveryOutcome.Recovered;
        result.LineDirectory = current.Directory;
        result.LastEventUtc = lastEventUtc;
        result.CloseDeadlineUtc = deadline;
        FillEvents(current.Journal, result);

        if (current.Journal.ViewOnly)
        {
            // 06 §14.3: newer segment version → view only; nothing on disk changes, not even the manifest.
            result.Outcome = RecoveryOutcome.ViewOnly;
            result.MemoryOnlyReason = MemoryOnlyReason.UnsupportedJournalVersion;
            result.Line = current.Line with { Manifest = current.Line.Manifest with { Status = TimelineStatus.Recovered } };
            result._notes.Add("journal has a newer segment version: view only");
            return result;
        }
        if (current.Journal.StopReason == JournalStopReason.ReadError)
        {
            result.MemoryOnlyReason = MemoryOnlyReason.IoError;
            result.Line = current.Line with { Manifest = current.Line.Manifest with { Status = TimelineStatus.Recovered } };
            result._notes.Add("a segment could not be read: nothing repaired, memory only");
            return result;
        }

        try
        {
            RepairJournal(current, io, result);
            var recovered = current.Line.Manifest.Status == TimelineStatus.Active
                ? current.Line with { Manifest = current.Line.Manifest with { Status = TimelineStatus.Recovered } }
                : current.Line;
            result.Line = recovered;
            WriteManifest(current, recovered, io, result);
        }
        catch (Exception ex) when (RaceDirectory.IsDiskProblem(ex))
        {
            result.MemoryOnlyReason = Reason(ex);
            result._notes.Add("repair stopped: " + ex.GetType().Name + ": " + ex.Message);
            result.Line ??= current.Line with { Manifest = current.Line.Manifest with { Status = TimelineStatus.Recovered } };
        }

        try
        {
            long bytes = 0;
            foreach (var (_, path) in JournalFormat.ListSegments(current.Directory)) bytes = checked(bytes + new FileInfo(path).Length);
            result.JournalBytes = bytes;
            if (result.MemoryOnlyReason == MemoryOnlyReason.None && bytes + JournalFormat.SegmentHeaderBytes > options.MaxLineBytes)
            {
                result.MemoryOnlyReason = MemoryOnlyReason.SizeLimit; // 06 §14.3: the line is full, history continues in memory
                result._notes.Add("timeline journal reached its size limit");
            }
        }
        catch (Exception ex) when (RaceDirectory.IsDiskProblem(ex))
        {
            if (result.MemoryOnlyReason == MemoryOnlyReason.None) result.MemoryOnlyReason = Reason(ex);
        }
        return result;
    }

    // ================================================================== planning (reads only)

    private sealed class LinePlan
    {
        public required string Directory { get; init; }
        public required RaceLineManifest Line { get; init; }
        public required JournalReadResult Journal { get; init; }
        /// <summary>Manifest file state: Ok (as read), or Missing/Corrupt (rebuilt).</summary>
        public required ManifestReadStatus ManifestStatus { get; init; }
        public bool Rebuilt => ManifestStatus != ManifestReadStatus.Ok;
    }

    private static LinePlan? Plan(string dir, RecoveryResult result)
    {
        var read = RaceManifestFile.Read(dir);
        switch (read.Status)
        {
            case ManifestReadStatus.NewerVersion:
                result._notes.Add(Path.GetFileName(dir) + ": newer manifest version, left as it is");
                return null;
            case ManifestReadStatus.ReadError:
                result._notes.Add(Path.GetFileName(dir) + ": manifest not readable, left as it is");
                return null;
            case ManifestReadStatus.Ok when !read.Line!.IsOpen:
                return null;
        }

        var journal = JournalReader.ReadLine(dir); // the segment headers are the authority for TimelineId (06 §14.3)
        var status = read.Status;
        RaceLineManifest? line = read.Line;
        if (status == ManifestReadStatus.Ok && journal.TimelineId != Guid.Empty && journal.TimelineId != line!.TimelineId)
        {
            status = ManifestReadStatus.Corrupt;
            result._notes.Add(Path.GetFileName(dir) + ": manifest TimelineId differs from the segment headers");
        }
        if (status != ManifestReadStatus.Ok)
        {
            if (!journal.HasSegments) return null; // nothing to recover; a damaged manifest alone stays where it is
            line = Rebuild(dir, journal);
            if (line is null)
            {
                result._notes.Add(Path.GetFileName(dir) + ": no usable segment header, left as it is");
                return null;
            }
        }
        return new LinePlan { Directory = dir, Line = line!, Journal = journal, ManifestStatus = status };
    }

    /// <summary>
    /// A manifest from the journal (06 §14.3): TimelineId from the segment headers; RaceKey from the journal's
    /// <c>RaceSessionStarted</c> (SubSessionId) or the folder name, SessionNum from the events; status Recovered.
    /// An offline key cannot be rebuilt exactly (roster hash): such a timeline will not match a new frame and is
    /// closed by the next race, as offline continuity is not guaranteed anyway (05 §3.1).
    /// </summary>
    private static RaceLineManifest? Rebuild(string dir, JournalReadResult journal)
    {
        if (journal.TimelineId == Guid.Empty) return null;
        RaceEvent? started = null;
        foreach (var e in journal.Events)
            if (e.Kind == RaceEventKind.RaceSessionStarted) { started = e; break; }
        var payload = started?.PayloadAs<SessionStartedPayload>();
        int sessionNum = started?.Header.SessionNum ?? (journal.Events.Count > 0 ? journal.Events[0].Header.SessionNum : 0);
        long sub = payload?.SubSessionId > 0 ? payload.Value.SubSessionId : RaceDirectory.SubSessionIdOf(Path.GetFileName(dir)) ?? 0;
        double firstTime = journal.Events.Count > 0 && double.IsFinite(journal.Events[0].Header.SessionTime) ? journal.Events[0].Header.SessionTime : 0;
        var key = sub > 0
            ? RaceKey.LiveOnline(sub, sessionNum)
            : RaceKey.LiveOffline(sessionNum, payload?.TrackId ?? 0, 0, firstTime);
        double length = payload is { } p && IsLength(p.TimeTotalSeconds) ? p.TimeTotalSeconds : double.NaN;
        return new RaceLineManifest
        {
            Manifest = new RaceManifest { TimelineId = journal.TimelineId, RaceKey = key, Status = TimelineStatus.Recovered },
            CreatedUtc = CreatedFromFolderName(Path.GetFileName(dir)),
            SessionLengthSeconds = length,
        };
    }

    private static DateTime? CreatedFromFolderName(string name)
    {
        if (name.Length < 15) return null;
        return DateTime.TryParseExact(name[..15], "yyyyMMdd-HHmmss", CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var t) ? t : null;
    }

    private static (DateTime LastEventUtc, DateTime Deadline) Deadline(LinePlan plan, DateTime nowUtc)
    {
        DateTime? last = null;
        try
        {
            foreach (var info in plan.Journal.Segments)
            {
                var t = File.GetLastWriteTimeUtc(info.Path);
                if (t.Year > 1601 && (last is null || t > last)) last = t;
            }
            if (last is null)
            {
                string manifest = RaceManifestFile.PathIn(plan.Directory);
                if (File.Exists(manifest)) last = File.GetLastWriteTimeUtc(manifest);
            }
        }
        catch (Exception ex) when (RaceDirectory.IsDiskProblem(ex))
        {
            last = null;
        }
        // Unknown → now: keeps the timeline open for the full period rather than closing it early.
        DateTime lastEvent = last ?? plan.Line.CreatedUtc ?? nowUtc;

        double journalLength = double.NaN, lastTime = double.NaN;
        foreach (var e in plan.Journal.Events)
        {
            if (e.Kind == RaceEventKind.RaceSessionStarted)
            {
                double l = e.PayloadAs<SessionStartedPayload>().TimeTotalSeconds;
                if (IsLength(l)) journalLength = l;
            }
            lastTime = RaceMax(lastTime, e.Header.SessionTime);
        }
        foreach (var s in plan.Journal.Skipped) lastTime = RaceMax(lastTime, s.SessionTime);
        return (lastEvent, CloseDeadlineUtc(plan.Line, journalLength, lastTime, lastEvent));
    }

    private static double RaceMax(double a, double b) =>
        !double.IsFinite(b) ? a : double.IsNaN(a) ? b : Math.Max(a, b);

    private static void FillEvents(JournalReadResult journal, RecoveryResult result)
    {
        var events = new List<RaceEvent>(journal.Events.Count);
        var keys = new HashSet<NaturalKey>();
        long lastSeq = 0;
        double lastTime = double.NaN;
        int duplicates = 0;
        foreach (var e in journal.Events)
        {
            if (e.Seq <= lastSeq) { duplicates++; continue; } // the reader guarantees increasing Seq; kept as a guard
            NaturalKey? key = null;
            try
            {
                key = RaceEventKeys.Of(in e);
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentOutOfRangeException)
            {
                key = null; // no key: the event is kept
            }
            if (key is NaturalKey k && !keys.Add(k)) { duplicates++; continue; }
            events.Add(e);
            lastSeq = e.Seq;
            lastTime = RaceMax(lastTime, e.Header.SessionTime);
        }
        foreach (var s in journal.Skipped) lastTime = RaceMax(lastTime, s.SessionTime);
        result.Events = events;
        result.DuplicatesDropped = duplicates;
        result.SkippedUnknown = journal.SkippedUnknown;
        result.NextSeq = journal.LastSeq + 1;
        result.LastSessionTime = lastTime;
        result.StopReason = journal.StopReason;
    }

    // ================================================================== changes (writes)

    private static void Close(LinePlan plan, LineCloseReason reason, DateTime nowUtc, IStorageIo io, RecoveryResult result)
    {
        // Found open at startup and closed now: a recovered race that did not continue (06 §11) → Aborted.
        var found = plan.Line.Manifest.Status == TimelineStatus.Active
            ? plan.Line with { Manifest = plan.Line.Manifest with { Status = TimelineStatus.Recovered } }
            : plan.Line;
        var closed = RaceDirectory.Closed(found, reason, nowUtc);
        bool written;
        try
        {
            if (plan.ManifestStatus == ManifestReadStatus.Corrupt)
                result._quarantined.Add(RaceManifestFile.QuarantineCorrupt(plan.Directory, io));
            RaceManifestFile.Write(plan.Directory, closed, io);
            written = true;
        }
        catch (Exception ex) when (RaceDirectory.IsDiskProblem(ex))
        {
            written = false;
            result._notes.Add(Path.GetFileName(plan.Directory) + ": could not be closed: " + ex.GetType().Name);
        }
        result._closed.Add(new ClosedLine(plan.Directory, reason, closed.Status, written));
    }

    private static void RepairJournal(LinePlan plan, IStorageIo io, RecoveryResult result)
    {
        var journal = plan.Journal;
        var infos = journal.Segments;

        // Segments after the end of the valid data (hole in the numbers, unusable header, Seq gap): moved aside so that
        // the numbers stay continuous and the continuation segment is read next time. Never deleted.
        uint lastNumber = infos.Count > 0 ? infos[^1].Number : 0;
        if (journal.UnreadSegments > 0 || journal.StopReason == JournalStopReason.MissingSegment)
        {
            foreach (var (number, path) in JournalFormat.ListSegments(plan.Directory))
            {
                if (number <= lastNumber) continue;
                string target = RaceManifestFile.FreeName(path, UnreadInfix, 1);
                io.Move(path, target);
                result._quarantined.Add(target);
            }
        }

        foreach (var info in infos)
        {
            if (info.EndReason == JournalStopReason.None) continue;
            bool headerUsable = info.ValidEnd >= JournalPosition.SegmentHeaderBytes;
            if (!headerUsable)
            {
                // No valid data at all: the whole file is the damaged "tail" — renamed, so no byte is lost.
                string target = TailName(info.Path);
                io.Move(info.Path, target);
                result._corruptTails.Add(target);
                continue;
            }
            long tail = info.TailBytes;
            if (tail <= 0) continue;
            if (tail > MaxTailCopyBytes)
            {
                result._tailsKept.Add((info.Path, tail));
                result._notes.Add(Path.GetFileName(info.Path) + ": damaged tail of " + tail + " bytes kept uncut (over 1 MiB)");
                if (info.EndReason == JournalStopReason.SeqGap)
                {
                    // The reader stops at a Seq gap, so a new segment after this one would never be read again.
                    result.MemoryOnlyReason = MemoryOnlyReason.IoError;
                    result._notes.Add("timeline cannot be continued on disk behind an uncut Seq gap");
                }
                continue;
            }
            string copy = TailName(info.Path);
            io.CopyRange(info.Path, info.ValidEnd, tail, copy); // the copy first (06 §14.3) ...
            result._corruptTails.Add(copy);
            io.Truncate(info.Path, info.ValidEnd);              // ... then the cut
        }
    }

    private static string TailName(string segmentPath)
    {
        string first = segmentPath + CorruptTailSuffix;
        return File.Exists(first) ? RaceManifestFile.FreeName(first, "-", 2) : first;
    }

    private static void WriteManifest(LinePlan plan, RaceLineManifest recovered, IStorageIo io, RecoveryResult result)
    {
        if (plan.ManifestStatus == ManifestReadStatus.Corrupt)
            result._quarantined.Add(RaceManifestFile.QuarantineCorrupt(plan.Directory, io));
        if (plan.Rebuilt)
        {
            result.ManifestRebuilt = true;
            RaceManifestFile.Write(plan.Directory, recovered, io);
        }
        else if (recovered != plan.Line)
        {
            RaceManifestFile.Write(plan.Directory, recovered, io);
        }
    }

    private static MemoryOnlyReason Reason(Exception ex) => JournalWriteResult.ToMemoryOnlyReason(JournalWriter.Classify(ex));
}
