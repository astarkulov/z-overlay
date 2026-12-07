using System.Globalization;
using System.IO;
using ApexHUD.Core.RaceControl.Contracts;

namespace ApexHUD.Core.RaceControl.Storage;

/// <summary>What <see cref="Recovery.RecoverActive"/> or <see cref="Recovery.Reopen"/> did.</summary>
public enum RecoveryOutcome : byte
{
    /// <summary>No open timeline (or every open one is over by the session rules, 06 §8.2 p.6).</summary>
    NothingToRecover = 0,
    /// <summary>A timeline was folded from its journal. Writing continues only when
    /// <see cref="RecoveryResult.CanContinueWriting"/> (else memory only, with the reason).</summary>
    Recovered = 1,
    /// <summary>A segment has a newer format version: the events before it are returned, nothing on disk was changed,
    /// the timeline is never continued (06 §14.3).</summary>
    ViewOnly = 2,
    /// <summary>The folder or the manifest could not be read: memory only, with the reason; no events.</summary>
    Failed = 3,
    /// <summary><see cref="Recovery.Reopen"/> of a timeline the user gave up (<see cref="TimelineStatus.Aborted"/>): nothing
    /// was changed (06 §14.5: Aborted only by the user's explicit refusal).</summary>
    Refused = 4,
}

/// <summary>
/// State of a timeline's journal as determined from its segments at startup (06 §8.2, DL-030). The manifest status is
/// not taken on trust: it is checked against the segment headers, the CRC and the <c>Seq</c> continuity. Correct
/// completion of the journal and completeness of the observation are independent: a complete journal may hold
/// explicitly recorded observation gaps.
/// </summary>
public enum JournalState : byte
{
    /// <summary>Not determined: newer segment version or the files could not be read; nothing was changed.</summary>
    Unknown = 0,
    /// <summary>No damage and the timeline was closed correctly (<see cref="TimelineStatus.Closed"/>: the final
    /// <c>Flush</c> was recorded, DL-029).</summary>
    Complete = 1,
    /// <summary>No damage, but no correct completion was ever recorded (the manifest was Active, Recovered or Aborted):
    /// the timeline is not considered correctly closed. Whole batches are restored; what the crash lost (≤ 1 s of
    /// automatic events, 06 §7) is bounded by the <c>ProcessRestart</c> gap of the continuation.</summary>
    NotClosed = 2,
    /// <summary>Journal incomplete: a torn or damaged tail, a <c>Seq</c> gap, an unusable or missing segment was found, or
    /// the manifest already said <see cref="TimelineStatus.Incomplete"/>. The whole batches are restored.</summary>
    Incomplete = 3,
}

/// <summary>A timeline that recovery closed by the session rules (06 §8.2 p.6).</summary>
/// <param name="Directory">Timeline folder.</param>
/// <param name="Reason">Always <see cref="LineCloseReason.SessionOver"/> at startup: recovery never closes a timeline
/// because another one exists (06 §14.5).</param>
/// <param name="Status">Status kept (closing changes only the close reason and time; never Aborted, 06 §14.5).</param>
/// <param name="Written">The manifest was written; false when the disk refused (it is closed again next time).</param>
public sealed record ClosedLine(string Directory, LineCloseReason Reason, TimelineStatus Status, bool Written);

/// <summary>What the startup check found in one timeline folder and what it decided (06 §8.2, DL-030).</summary>
/// <param name="Directory">Timeline folder.</param>
/// <param name="TimelineId">From the manifest or, when it was rebuilt, from the segment headers.</param>
/// <param name="StatusFound">Status of the manifest as read; <see cref="TimelineStatus.Unknown"/> when it was missing or damaged.</param>
/// <param name="Line">The manifest as decided (in memory). Equals the manifest on disk when <see cref="ManifestUpToDate"/>.</param>
/// <param name="Journal">State of the journal (<see cref="JournalState"/>).</param>
/// <param name="StopReason">Why the valid data of the checked part ends (<see cref="JournalStopReason.None"/>: no damage).</param>
/// <param name="FullRead">All segments were read; otherwise the segment headers and the whole last segment.</param>
/// <param name="ManifestUpToDate">The manifest on disk holds <paramref name="Line"/>; false when the write was refused
/// (the same decision is made again at the next start: the damage is left in place as evidence).</param>
/// <param name="Failure">None, or why a change could not be made on disk.</param>
public sealed record LineCheck(string Directory, Guid TimelineId, TimelineStatus StatusFound, RaceLineManifest Line,
    JournalState Journal, JournalStopReason StopReason, bool FullRead, bool ManifestUpToDate, MemoryOnlyReason Failure);

/// <summary>Limits of <see cref="Recovery"/>; the defaults are the values of 06 §8.2 and §14.3.</summary>
public sealed record RecoveryOptions
{
    /// <summary>All segments of a timeline together (06 §14.3: 2 GiB). At the limit the timeline is not continued on disk.</summary>
    public long MaxLineBytes { get; init; } = JournalFormat.MaxLineBytes;

    /// <summary>Test seam: file operations that change the disk.</summary>
    internal IStorageIo? Io { get; init; }
}

/// <summary>Result of <see cref="Recovery.RecoverActive"/> and <see cref="Recovery.Reopen"/>. Never carries an exception: disk problems are a reason.</summary>
public sealed class RecoveryResult
{
    internal RecoveryResult(RecoveryOutcome outcome) => Outcome = outcome;

    public RecoveryOutcome Outcome { get; internal set; }

    /// <summary>Folder of the recovered timeline; null when none.</summary>
    public string? LineDirectory { get; internal set; }

    /// <summary>Its manifest as decided: on disk, or — when the disk refused — in memory only (<see cref="MemoryOnlyReason"/>).</summary>
    public RaceLineManifest? Line { get; internal set; }

    /// <summary>State of the recovered timeline's journal (DL-030).</summary>
    public JournalState Journal { get; internal set; }

    /// <summary>Events of the whole valid batches of all segments, in <c>Seq</c> order, without duplicates by <c>Seq</c>
    /// or natural key (05 §7.3); the natural key is used only where it does not depend on an unresolved <c>EntryId</c>
    /// (−1 of extractor events: those are kept, STOR-05-f2). Unknown kinds are left out (<see cref="SkippedUnknown"/>).</summary>
    public IReadOnlyList<RaceEvent> Events { get; internal set; } = [];

    /// <summary>Events skipped as unknown kind or newer schema (06 §14.3); the projections mark a quality gap.</summary>
    public int SkippedUnknown { get; internal set; }

    /// <summary>Events left out because their <c>Seq</c> or natural key was already restored (05 §7.3).</summary>
    public int DuplicatesDropped { get; internal set; }

    /// <summary>The <c>Seq</c> the first new event of the timeline carries: last valid <c>Seq</c> of the journal + 1.</summary>
    public long NextSeq { get; internal set; } = 1;

    /// <summary>Latest session time in the journal (every event read, duplicates and skipped unknown ones included); NaN
    /// when it has no event. Start of the continuation gap.</summary>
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

    /// <summary>Timelines closed by this run (06 §8.2 p.6: only by the session rules).</summary>
    public IReadOnlyList<ClosedLine> ClosedLines => _closed;
    internal readonly List<ClosedLine> _closed = new();

    /// <summary>Every timeline folder looked at, in folder order, with the decision (06 §8.2, DL-030).</summary>
    public IReadOnlyList<LineCheck> Lines => _lines;
    internal readonly List<LineCheck> _lines = new();

    /// <summary>
    /// Saved timelines of the live space after this run (06 §14.5): <c>RaceKey</c>, <c>TimelineId</c>, status (as decided,
    /// also when the disk refused the write) and the time of the last event — from the manifests and the file times, the
    /// journals of the timelines that were not recovered are not folded.
    /// </summary>
    public IReadOnlyList<SavedLine> Catalog => _catalog;
    internal readonly List<SavedLine> _catalog = new();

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
        => CreateContinuationGap(firstFrameSessionTime, sessionNum, GapReason.ProcessRestart, sourceGeneration);

    /// <summary>
    /// The first event of a continuation (06 §14.5): the gap from the last session time in the journal to the first new
    /// frame, <c>ProcessRestart</c> after a restart or <c>SourceChanged</c> without one (no other reason, DL-027).
    /// </summary>
    public RaceEvent CreateContinuationGap(double firstFrameSessionTime, int sessionNum, GapReason reason, long sourceGeneration = 0)
    {
        if (Outcome != RecoveryOutcome.Recovered) throw new InvalidOperationException("no recovered timeline");
        if (!double.IsFinite(firstFrameSessionTime)) throw new ArgumentOutOfRangeException(nameof(firstFrameSessionTime));
        if (reason is not (GapReason.ProcessRestart or GapReason.SourceChanged)) throw new ArgumentOutOfRangeException(nameof(reason));
        return RaceEvent.Create(NextSeq, RaceEventKind.TelemetryGapDetected, firstFrameSessionTime, sessionNum, -1, -1,
            ValueOrigin.Observed, EventQuality.None,
            new TelemetryGapPayload
            {
                FromSessionTime = LastSessionTime, ToSessionTime = firstFrameSessionTime, Reason = reason,
                SourceGeneration = sourceGeneration,
            });
    }
}

/// <summary>
/// Basic recovery of the MVP (06 §8.2 p.1, 2, 4, 5 and p.6; 06 §14; amendment A; DL-027, DL-030): no checkpoints — a
/// timeline is folded from the start of its journal. Hardening extends this with checkpoints (STOR-02), it does not
/// replace it.
/// <list type="number">
/// <item>Every timeline folder of the live space is checked (06 §2). The manifest status is not taken on trust
/// (DL-030): the segment headers, the CRC and the <c>Seq</c> continuity of the last segment are checked for every
/// timeline; an open one (Active, Recovered or Incomplete and not closed) is read whole. A missing or damaged manifest
/// is rebuilt from the segment headers (<c>TimelineId</c>) and the journal; the damaged file is renamed
/// <c>race.json.corrupt-&lt;n&gt;</c>, never deleted (06 §14.3).</item>
/// <item>A torn or damaged tail, a <c>Seq</c> gap, an unusable or missing segment → the journal is incomplete: status
/// <see cref="TimelineStatus.Incomplete"/> (<see cref="IncompleteReason.JournalWriteFailed"/>) in memory and in the
/// manifest, the whole batches are restored. The manifest is written <b>before</b> anything is cut: when the disk refuses
/// it, nothing is cut and the next start finds the same damage and decides the same (DL-030). An Active manifest of a
/// clean journal becomes Recovered (06 §8.2 p.4): not correctly closed (<see cref="JournalState.NotClosed"/>).</item>
/// <item>A damaged tail of ≤ 1 MiB is copied to <c>&lt;segment&gt;.corrupt-tail</c> and flushed, then the segment is cut
/// at the last valid batch. Larger tails are kept uncut (no data is removed without a full copy). A segment without a
/// usable header is renamed to <c>.corrupt-tail</c> as a whole; segments after the end of the valid data are renamed
/// <c>.unread-&lt;n&gt;</c>, so the continuation in a new segment is read next time.</item>
/// <item>Closing at startup only by the session rules (06 §8.2 p.6): <c>StartedUtc</c> + session length + 1 h, or 48 h
/// after the last event when the length is unknown. No timer after the start of ApexHUD (06 §14.4). Another saved
/// timeline is never closed or aborted because a newer one exists (06 §14.5); closing changes only the close reason and
/// time in the manifest, never a journal file. <see cref="TimelineStatus.Aborted"/> only by the user's refusal
/// (<see cref="RaceDirectory.AbortLine(string, DateTime)"/>).</item>
/// <item>The newest open timeline is returned with its events; continuation is a new segment with
/// <see cref="RecoveryResult.NextSeq"/> and the <c>ProcessRestart</c> gap first (HIST-06). Any saved timeline, also a
/// closed one, can be continued with <see cref="Reopen"/> (06 §14.5).</item>
/// </list>
/// Idempotent: a second run finds nothing to repair, returns the same events, the same <c>NextSeq</c>, the same
/// catalog and leaves the files as they are (06 §14.3). Disk problems never escape as exceptions: the result is "memory
/// only" with the reason (06 §14.3, 05 §13). History thread or background — never the telemetry thread.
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
    /// Checks every timeline of <paramref name="liveRoot"/> and recovers the newest open one (06 §8.2). Other saved
    /// timelines stay as they are apart from the conservative journal check (DL-030); they are listed in
    /// <see cref="RecoveryResult.Catalog"/>. <paramref name="nowUtc"/> is the wall clock of the closing rule. Never throws
    /// for disk problems.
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
            var plan = Plan(dir, result, forceFullRead: false);
            if (plan is not null) plans.Add(plan);
        }

        // 06 §8.2 p.6: at startup a timeline closes only by its session rules. Another (newer) saved timeline does not
        // close it (06 §14.5), and nothing becomes Aborted. View-only or unreadable timelines are not changed at all.
        foreach (var plan in plans)
        {
            if (!plan.Line.IsOpen || plan.Journal is null) continue;
            (plan.LastEventUtc, plan.Deadline) = Deadline(plan, nowUtc);
            if (nowUtc >= plan.Deadline && !plan.ViewOnly && !plan.ReadError) plan.CloseNow = LineCloseReason.SessionOver;
        }

        LinePlan? current = null;
        for (int i = plans.Count - 1; i >= 0; i--)
        {
            if (plans[i].Line.IsOpen && plans[i].CloseNow == LineCloseReason.None && plans[i].Journal is not null)
            {
                current = plans[i];
                break;
            }
        }

        foreach (var plan in plans)
        {
            var target = Decide(plan);
            if (plan.CloseNow != LineCloseReason.None) target = RaceDirectory.Closed(target, plan.CloseNow, nowUtc);
            var applied = Apply(plan, target, io, result);
            if (plan.CloseNow != LineCloseReason.None)
                result._closed.Add(new ClosedLine(plan.Directory, plan.CloseNow, target.Status, applied.ManifestUpToDate));
            if (plan == current) Fill(plan, target, applied, options, result);
        }
        return result;
    }

    /// <summary>
    /// Opens a saved timeline again to continue it (06 §14.5, DL-027): any status but
    /// <see cref="TimelineStatus.Aborted"/> (the user's refusal → <see cref="RecoveryOutcome.Refused"/>, nothing changes).
    /// The journal is read whole and repaired like at startup; the manifest becomes <see cref="TimelineStatus.Active"/>
    /// without a close reason, written atomically before anything is cut; the events and <see cref="RecoveryResult.NextSeq"/>
    /// (last valid <c>Seq</c> of the journal + 1, never from the manifest) are returned. The caller continues in a new
    /// segment (<see cref="JournalWriter.ContinueInNewSegment"/>) with the continuation gap first
    /// (<see cref="RecoveryResult.CreateContinuationGap"/>): <c>Seq</c> has no hole and no repeat. Journal files are
    /// never deleted. Never throws for disk problems.
    /// </summary>
    public static RecoveryResult Reopen(string lineDirectory, RecoveryOptions? options = null)
    {
        RaceDirectory.GuardThread();
        ArgumentException.ThrowIfNullOrEmpty(lineDirectory);
        options ??= new RecoveryOptions();
        var io = options.Io ?? FileStorageIo.Instance;
        var result = new RecoveryResult(RecoveryOutcome.NothingToRecover);

        var plan = Plan(lineDirectory, result, forceFullRead: true);
        if (plan?.Journal is null)
        {
            result.Outcome = RecoveryOutcome.Failed;
            result.MemoryOnlyReason = MemoryOnlyReason.IoError;
            result._notes.Add(Path.GetFileName(lineDirectory) + ": no readable manifest or journal to continue");
            return result;
        }
        if (plan.Line.Status == TimelineStatus.Aborted)
        {
            result.Outcome = RecoveryOutcome.Refused;
            result.LineDirectory = plan.Directory;
            result.Line = plan.Line;
            result._notes.Add(Path.GetFileName(plan.Directory) + ": given up by the user (Aborted), not continued");
            return result;
        }
        plan.LastEventUtc = RaceDirectory.LastWriteUtc(plan.Directory);
        var decided = Decide(plan);
        var reopened = decided with
        {
            Manifest = decided.Manifest with { Status = TimelineStatus.Active, IncompleteReason = IncompleteReason.None },
            CloseReason = LineCloseReason.None,
            ClosedUtc = null,
        };
        // The Active manifest first: a crash before the cut leaves Active + the damage, which the next start finds again.
        var applied = Apply(plan, reopened, io, result);
        Fill(plan, reopened, applied, options, result);
        return result;
    }

    // ================================================================== planning (reads only)

    private sealed class LinePlan
    {
        public required string Directory { get; init; }
        /// <summary>The manifest as found (or rebuilt from the journal).</summary>
        public required RaceLineManifest Line { get; init; }
        /// <summary>Manifest file state: Ok (as read), or Missing/Corrupt (rebuilt).</summary>
        public required ManifestReadStatus ManifestStatus { get; init; }
        /// <summary>All segments read; null when only the headers and the last segment were checked and found clean.</summary>
        public JournalReadResult? Journal { get; init; }
        public JournalStopReason StopReason { get; init; }
        public bool Damaged { get; init; }
        public bool ViewOnly { get; init; }
        public bool ReadError { get; init; }
        public bool Rebuilt => ManifestStatus != ManifestReadStatus.Ok;
        public DateTime? LastEventUtc { get; set; }
        public DateTime? Deadline { get; set; }
        public LineCloseReason CloseNow { get; set; }
    }

    private static LinePlan? Plan(string dir, RecoveryResult result, bool forceFullRead)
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
        }

        var status = read.Status;
        RaceLineManifest? line = read.Line;
        JournalReadResult? journal = null;
        var quick = QuickResult.Clean;
        var quickStop = JournalStopReason.None;
        if (status == ManifestReadStatus.Ok)
        {
            if (forceFullRead || line!.IsOpen)
            {
                journal = JournalReader.ReadLine(dir); // the segment headers are the authority for TimelineId (06 §14.3)
            }
            else
            {
                // DL-030: a timeline that is not recovered now is still checked — headers of all segments, CRC and Seq of
                // the last one. Any finding → the whole journal is read, so the repair is the same as for an open one.
                (quick, quickStop) = QuickCheck(dir, line!.TimelineId);
                if (quick == QuickResult.Issue) journal = JournalReader.ReadLine(dir);
            }
            if (journal is not null && journal.TimelineId != Guid.Empty && journal.TimelineId != line!.TimelineId)
            {
                status = ManifestReadStatus.Corrupt;
                result._notes.Add(Path.GetFileName(dir) + ": manifest TimelineId differs from the segment headers");
            }
        }
        if (status != ManifestReadStatus.Ok)
        {
            journal ??= JournalReader.ReadLine(dir);
            if (!journal.HasSegments) return null; // nothing to recover; a damaged manifest alone stays where it is
            line = Rebuild(dir, journal);
            if (line is null)
            {
                result._notes.Add(Path.GetFileName(dir) + ": no usable segment header, left as it is");
                return null;
            }
        }

        bool viewOnly, readError, damaged;
        JournalStopReason stop;
        if (journal is not null)
        {
            viewOnly = journal.ViewOnly;
            readError = journal.StopReason == JournalStopReason.ReadError || journal.Segments.Any(s => s.EndReason == JournalStopReason.ReadError);
            damaged = !viewOnly && !readError && (journal.HasDamage || journal.StopReason != JournalStopReason.None || journal.UnreadSegments > 0);
            stop = journal.StopReason != JournalStopReason.None ? journal.StopReason : FirstDamage(journal);
        }
        else
        {
            viewOnly = quick == QuickResult.NewerVersion;
            readError = quick == QuickResult.ReadError;
            damaged = false;
            stop = quickStop;
        }
        if (viewOnly) result._notes.Add(Path.GetFileName(dir) + ": journal has a newer segment version: view only");
        else if (readError) result._notes.Add(Path.GetFileName(dir) + ": a segment could not be read: nothing changed");
        return new LinePlan
        {
            Directory = dir, Line = line!, ManifestStatus = status, Journal = journal, StopReason = stop,
            Damaged = damaged, ViewOnly = viewOnly, ReadError = readError,
        };
    }

    private static JournalStopReason FirstDamage(JournalReadResult journal)
    {
        foreach (var s in journal.Segments)
            if (s.EndReason != JournalStopReason.None) return s.EndReason;
        return JournalStopReason.None;
    }

    private enum QuickResult : byte { Clean, Issue, NewerVersion, ReadError }

    /// <summary>
    /// The minimal check of DL-030 without folding: segment numbers 1…n without a hole, the 32-byte header of every
    /// segment (magic, version, number, TimelineId), and the whole last segment (batch lengths, CRC, <c>Seq</c>
    /// continuity inside it; from <c>Seq 1</c> when it is the only segment). The join of the last segment to the one
    /// before it is checked only when the timeline is read whole (open timelines, or after any finding here).
    /// </summary>
    private static (QuickResult Result, JournalStopReason Stop) QuickCheck(string dir, Guid timelineId)
    {
        try
        {
            var segments = JournalFormat.ListSegments(dir);
            if (segments.Count == 0) return (QuickResult.Clean, JournalStopReason.None);
            Span<byte> head = stackalloc byte[JournalFormat.SegmentHeaderBytes];
            for (int i = 0; i < segments.Count; i++)
            {
                var (number, path) = segments[i];
                if (number != (uint)(i + 1)) return (QuickResult.Issue, JournalStopReason.MissingSegment);
                if (i == segments.Count - 1) break;
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 0);
                if (fs.Length < JournalFormat.SegmentHeaderBytes) return (QuickResult.Issue, JournalStopReason.TruncatedSegmentHeader);
                fs.ReadExactly(head);
                if (!JournalFormat.TryReadSegmentHeader(head, out var h) || h.Version == 0) return (QuickResult.Issue, JournalStopReason.BadSegmentHeader);
                if (h.Version > JournalFormat.CurrentVersion) return (QuickResult.NewerVersion, JournalStopReason.UnsupportedVersion);
                if (h.Segment != number) return (QuickResult.Issue, JournalStopReason.SegmentNumberMismatch);
                if (h.TimelineId != timelineId) return (QuickResult.Issue, JournalStopReason.TimelineMismatch);
            }
            // A timeline starts at Seq 1 (06 §3); a later segment's first Seq would need the previous segment read whole.
            long? firstSeq = segments.Count == 1 ? 1 : null;
            var last = JournalReader.ReadSegment(segments[^1].Path, timelineId, firstSeq).Segments[0];
            return last.EndReason switch
            {
                JournalStopReason.None => (QuickResult.Clean, JournalStopReason.None),
                JournalStopReason.UnsupportedVersion => (QuickResult.NewerVersion, last.EndReason),
                JournalStopReason.ReadError => (QuickResult.ReadError, last.EndReason),
                _ => (QuickResult.Issue, last.EndReason),
            };
        }
        catch (Exception ex) when (RaceDirectory.IsDiskProblem(ex))
        {
            return (QuickResult.ReadError, JournalStopReason.ReadError);
        }
    }

    /// <summary>
    /// A manifest from the journal (06 §14.3): TimelineId from the segment headers; RaceKey from the journal's
    /// <c>RaceSessionStarted</c> (SubSessionId) or the folder name, SessionNum from the events; status Recovered.
    /// An offline key cannot be rebuilt exactly (roster hash): such a timeline will not match a new frame, as offline
    /// continuity is not guaranteed anyway (05 §3.1).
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
        // Unknown → the creation time, or now: keeps the timeline open for the full period rather than closing it early.
        DateTime lastEvent = RaceDirectory.LastWriteUtc(plan.Directory) ?? plan.Line.CreatedUtc ?? nowUtc;
        double journalLength = double.NaN, lastTime = double.NaN;
        var journal = plan.Journal!;
        foreach (var e in journal.Events)
        {
            if (e.Kind == RaceEventKind.RaceSessionStarted)
            {
                double l = e.PayloadAs<SessionStartedPayload>().TimeTotalSeconds;
                if (IsLength(l)) journalLength = l;
            }
            lastTime = RaceMax(lastTime, e.Header.SessionTime);
        }
        foreach (var s in journal.Skipped) lastTime = RaceMax(lastTime, s.SessionTime);
        return (lastEvent, CloseDeadlineUtc(plan.Line, journalLength, lastTime, lastEvent));
    }

    private static double RaceMax(double a, double b) =>
        !double.IsFinite(b) ? a : double.IsNaN(a) ? b : Math.Max(a, b);

    /// <summary>
    /// The status the journal supports (DL-030), before any closing: Aborted stays (the user's decision); damage → Incomplete
    /// (an Incomplete keeps its first reason); an Active manifest found at startup → Recovered (06 §8.2 p.4); otherwise as
    /// found. View-only and unreadable journals are never re-judged.
    /// </summary>
    private static RaceLineManifest Decide(LinePlan plan)
    {
        var found = plan.Line;
        if (plan.ViewOnly || plan.ReadError || found.Status == TimelineStatus.Aborted) return found;
        if (plan.Damaged)
        {
            return found.Status == TimelineStatus.Incomplete
                ? found
                : found with { Manifest = found.Manifest with { Status = TimelineStatus.Incomplete, IncompleteReason = IncompleteReason.JournalWriteFailed } };
        }
        return found.Status == TimelineStatus.Active
            ? found with { Manifest = found.Manifest with { Status = TimelineStatus.Recovered } }
            : found;
    }

    private static JournalState StateOf(LinePlan plan, RaceLineManifest decided)
    {
        if (plan.ViewOnly || plan.ReadError) return JournalState.Unknown;
        if (plan.Damaged || decided.Status == TimelineStatus.Incomplete || plan.Line.Status == TimelineStatus.Incomplete) return JournalState.Incomplete;
        return plan.Line.Status == TimelineStatus.Closed ? JournalState.Complete : JournalState.NotClosed;
    }

    // ================================================================== changes (writes)

    private readonly record struct Applied(bool ManifestUpToDate, MemoryOnlyReason Failure);

    /// <summary>
    /// Writes the decision of one timeline: a damaged manifest is renamed aside, the manifest is written atomically, then
    /// the journal is repaired (tail copy → cut, unreachable segments moved aside). When the manifest cannot be written,
    /// nothing is cut: the damage stays as the evidence of the next start (DL-030). Never deletes a file.
    /// </summary>
    private static Applied Apply(LinePlan plan, RaceLineManifest target, IStorageIo io, RecoveryResult result)
    {
        bool manifestOk = !plan.Rebuilt && target == plan.Line;
        var failure = MemoryOnlyReason.None;
        if (!plan.ViewOnly && !plan.ReadError)
        {
            try
            {
                if (!manifestOk)
                {
                    if (plan.ManifestStatus == ManifestReadStatus.Corrupt)
                        result._quarantined.Add(RaceManifestFile.QuarantineCorrupt(plan.Directory, io));
                    if (plan.Rebuilt) result.ManifestRebuilt = true;
                    RaceManifestFile.Write(plan.Directory, target, io);
                    manifestOk = true;
                }
                if (plan.Damaged && plan.Journal is not null) failure = RepairJournal(plan.Directory, plan.Journal, io, result);
            }
            catch (Exception ex) when (RaceDirectory.IsDiskProblem(ex))
            {
                failure = Reason(ex);
                result._notes.Add(Path.GetFileName(plan.Directory) + (manifestOk ? ": repair stopped: " : ": manifest not written, nothing cut: ")
                    + ex.GetType().Name + ": " + ex.Message);
            }
        }

        var found = plan.Rebuilt ? TimelineStatus.Unknown : plan.Line.Status;
        result._lines.Add(new LineCheck(plan.Directory, target.TimelineId, found, target, StateOf(plan, target), plan.StopReason,
            plan.Journal is not null, manifestOk, failure));
        if (target.RaceKey.Space == HistorySpace.Live)
            result._catalog.Add(new SavedLine(plan.Directory, target, RaceDirectory.LastWriteUtc(plan.Directory)));
        return new Applied(manifestOk, failure);
    }

    /// <summary>Fills the result for the timeline that is recovered (or reopened).</summary>
    private static void Fill(LinePlan plan, RaceLineManifest target, Applied applied, RecoveryOptions options, RecoveryResult result)
    {
        result.Outcome = RecoveryOutcome.Recovered;
        result.LineDirectory = plan.Directory;
        result.LastEventUtc = plan.LastEventUtc;
        result.CloseDeadlineUtc = plan.Deadline;
        result.Line = target;
        result.Journal = StateOf(plan, target);
        FillEvents(plan.Journal!, result);

        if (plan.ViewOnly)
        {
            // 06 §14.3: newer segment version → view only; nothing on disk changes, not even the manifest.
            result.Outcome = RecoveryOutcome.ViewOnly;
            result.MemoryOnlyReason = MemoryOnlyReason.UnsupportedJournalVersion;
            result.Line = plan.Line with { Manifest = plan.Line.Manifest with { Status = TimelineStatus.Recovered } };
            return;
        }
        if (plan.ReadError)
        {
            result.MemoryOnlyReason = MemoryOnlyReason.IoError;
            result.Line = plan.Line with { Manifest = plan.Line.Manifest with { Status = TimelineStatus.Recovered } };
            return;
        }
        result.MemoryOnlyReason = applied.Failure;

        try
        {
            long bytes = 0;
            foreach (var (_, path) in JournalFormat.ListSegments(plan.Directory)) bytes = checked(bytes + new FileInfo(path).Length);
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
    }

    /// <summary>
    /// The events of the journal without duplicates (05 §7.3): by <c>Seq</c> always; by natural key only when the key is
    /// complete as written (<see cref="HasResolvedKey"/>). The last session time is of every event read, duplicates and
    /// skipped unknown ones included (06 §8.2 p.5: the continuation gap starts at the last time in the journal).
    /// </summary>
    private static void FillEvents(JournalReadResult journal, RecoveryResult result)
    {
        var events = new List<RaceEvent>(journal.Events.Count);
        var keys = new HashSet<NaturalKey>();
        long lastSeq = 0;
        double lastTime = double.NaN;
        int duplicates = 0;
        foreach (var e in journal.Events)
        {
            lastTime = RaceMax(lastTime, e.Header.SessionTime);
            if (e.Seq <= lastSeq) { duplicates++; continue; } // the reader guarantees increasing Seq; kept as a guard
            NaturalKey? key = null;
            if (HasResolvedKey(in e))
            {
                try
                {
                    key = RaceEventKeys.Of(in e);
                }
                catch (Exception ex) when (ex is InvalidOperationException or ArgumentOutOfRangeException)
                {
                    key = null; // no key: the event is kept
                }
            }
            if (key is NaturalKey k && !keys.Add(k)) { duplicates++; continue; }
            events.Add(e);
            lastSeq = e.Seq;
        }
        foreach (var s in journal.Skipped) lastTime = RaceMax(lastTime, s.SessionTime);
        result.Events = events;
        result.DuplicatesDropped = duplicates;
        result.SkippedUnknown = journal.SkippedUnknown;
        result.NextSeq = journal.LastSeq + 1;
        result.LastSessionTime = lastTime;
        result.StopReason = journal.StopReason;
    }

    /// <summary>
    /// Whether the natural key of <paramref name="e"/> identifies one event as it is written in the journal. The keys of
    /// the kinds below contain <c>EntryId</c>, which the history thread resolves from the slot (05 §7.3); events of the
    /// extractor are journaled with <c>EntryId</c> −1, so their keys would make laps, pit transitions, driver changes and
    /// car flags of different cars equal (STOR-05-f2, DL-057). Such events are deduplicated by <c>Seq</c> only: a key with
    /// <c>CarIdx</c> instead is not used, because a slot can change its entry and the extractor counts visits again from 1
    /// after a restart, so it would also drop events that differ. True duplicates of these events are dropped by the
    /// reducers when the list is folded (05 §7.3).
    /// </summary>
    private static bool HasResolvedKey(in RaceEvent e)
    {
        switch (e.Kind)
        {
            case RaceEventKind.DriverChanged:
            case RaceEventKind.LapCompleted:
            case RaceEventKind.PitEntered:
            case RaceEventKind.PitStallReached:
            case RaceEventKind.PitStallLeft:
            case RaceEventKind.PitExited:
            case RaceEventKind.PitVisitCompleted:
            case RaceEventKind.RefuelObserved:
            case RaceEventKind.OwnPitServiceObserved:
            case RaceEventKind.CarFlagChanged:
                return e.Header.EntryId >= 0;
            default:
                return true;
        }
    }

    /// <summary>Repairs the journal of one timeline; returns None, or why it cannot be continued on disk.</summary>
    private static MemoryOnlyReason RepairJournal(string directory, JournalReadResult journal, IStorageIo io, RecoveryResult result)
    {
        var infos = journal.Segments;
        var outcome = MemoryOnlyReason.None;

        // Segments after the end of the valid data (hole in the numbers, unusable header, Seq gap): moved aside so that
        // the numbers stay continuous and the continuation segment is read next time. Never deleted.
        uint lastNumber = infos.Count > 0 ? infos[^1].Number : 0;
        if (journal.UnreadSegments > 0 || journal.StopReason == JournalStopReason.MissingSegment)
        {
            foreach (var (number, path) in JournalFormat.ListSegments(directory))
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
                    outcome = MemoryOnlyReason.IoError;
                    result._notes.Add("timeline cannot be continued on disk behind an uncut Seq gap");
                }
                continue;
            }
            string copy = TailName(info.Path);
            io.CopyRange(info.Path, info.ValidEnd, tail, copy); // the copy first (06 §14.3) ...
            result._corruptTails.Add(copy);
            io.Truncate(info.Path, info.ValidEnd);              // ... then the cut
        }
        return outcome;
    }

    private static string TailName(string segmentPath)
    {
        string first = segmentPath + CorruptTailSuffix;
        return File.Exists(first) ? RaceManifestFile.FreeName(first, "-", 2) : first;
    }

    private static MemoryOnlyReason Reason(Exception ex) => JournalWriteResult.ToMemoryOnlyReason(JournalWriter.Classify(ex));
}
