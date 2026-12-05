namespace ApexHUD.Core.RaceControl.Contracts;

// Persistence contracts of the MVP (06 §14, amendment A). Types only: the writer, reader, manifest IO and recovery are
// STOR-01, STOR-05 and HIST-06. Checkpoints and playback stay in Hardening (CORE-03).

/// <summary>
/// Status of a timeline and of its manifest <c>race.json</c> (06 §5.1 <c>RaceSession</c>, 06 §8.2, 05 §7.5).
/// </summary>
public enum TimelineStatus : byte
{
    Unknown = 0,
    /// <summary>Being written / kept.</summary>
    Active = 1,
    /// <summary>Session ended normally and the journal was flushed.</summary>
    Closed = 2,
    /// <summary>Restored from the journal after a restart (06 §8.2 p.4).</summary>
    Recovered = 3,
    /// <summary>Given up (recovered race did not continue, or discarded).</summary>
    Aborted = 4,
    /// <summary>Shutdown could not flush within the budget, or the journal failed: some applied events may be missing on disk (05 §7.5).</summary>
    Incomplete = 5,
}

/// <summary>Why a timeline is <see cref="TimelineStatus.Incomplete"/> (05 §7.5, 06 §14.3).</summary>
public enum IncompleteReason : byte
{
    None = 0,
    /// <summary><c>Dispose</c> could not drain and flush within the budget (≤ 5 s, 05 §10).</summary>
    FlushBudgetExceeded = 1,
    /// <summary>Journal write or flush failed (disk full, access denied, I/O error).</summary>
    JournalWriteFailed = 2,
    /// <summary>The history thread stopped on an exception and was not restarted before shutdown (05 §13).</summary>
    HistoryThreadFault = 3,
    /// <summary>The timeline reached the size limit of 2 GiB; history continued in memory only (06 §14.3).</summary>
    SizeLimitReached = 4,
    /// <summary>The worker was cancelled before the pending batch was written (05 §7.5).</summary>
    Cancelled = 5,
}

/// <summary>
/// Durability of a manual observation (06 §14.2): <see cref="Pending"/> → <see cref="Durable"/> only after the
/// <c>Flush(true)</c> of the batch containing it returned. The UI never shows a mark as saved on disk unless it is
/// <see cref="Durable"/> (UI-03, UI-09, AC-M-20). The default value is <see cref="Pending"/>, so it never claims durability.
/// </summary>
public enum DurabilityState : byte
{
    /// <summary>Applied in memory, journal batch not confirmed yet.</summary>
    Pending = 0,
    /// <summary>The batch with the mark was flushed to disk.</summary>
    Durable = 1,
    /// <summary>The write failed; the mark lives in memory only (06 §14.3).</summary>
    Failed = 2,
    /// <summary>Recording is off or the timeline is not written (non-live space): memory only by design.</summary>
    MemoryOnly = 3,
}

/// <summary>
/// A position in the journal of one timeline (06 §3): segment number (1-based, <c>events-000001.rcj</c>) and byte offset
/// of a batch header in that segment. Ordering: by segment, then offset.
/// </summary>
public readonly record struct JournalPosition(uint Segment, long Offset) : IComparable<JournalPosition>
{
    /// <summary>Start of the first segment's data (after the 32-byte segment header, 06 §3).</summary>
    public static JournalPosition Start => new(1, SegmentHeaderBytes);

    /// <summary>Segment header size, 06 §3.</summary>
    public const int SegmentHeaderBytes = 32;

    public bool IsValid => Segment >= 1 && Offset >= SegmentHeaderBytes;

    public int CompareTo(JournalPosition other)
    {
        int c = Segment.CompareTo(other.Segment);
        return c != 0 ? c : Offset.CompareTo(other.Offset);
    }

    public static bool operator <(JournalPosition a, JournalPosition b) => a.CompareTo(b) < 0;
    public static bool operator >(JournalPosition a, JournalPosition b) => a.CompareTo(b) > 0;
    public static bool operator <=(JournalPosition a, JournalPosition b) => a.CompareTo(b) <= 0;
    public static bool operator >=(JournalPosition a, JournalPosition b) => a.CompareTo(b) >= 0;
}

/// <summary>
/// Minimal manifest <c>race.json</c> of the MVP (06 §2, 06 §14.1, amendment A): stable ids and status. Written
/// atomically by STOR-05; fields are only ever added (06 §10, <see cref="FormatVersion"/>). No names of people.
/// </summary>
public sealed record RaceManifest
{
    /// <summary>Format version written by this build.</summary>
    public const int CurrentFormatVersion = 1;

    public int FormatVersion { get; init; } = CurrentFormatVersion;
    public required Guid TimelineId { get; init; }
    public required RaceKey RaceKey { get; init; }
    public TimelineStatus Status { get; init; } = TimelineStatus.Active;
    /// <summary>Set only when <see cref="Status"/> is <see cref="TimelineStatus.Incomplete"/>.</summary>
    public IncompleteReason IncompleteReason { get; init; }

    /// <summary>Invariants: version ≥ 1, ids set, space defined, Incomplete ⇔ a reason.</summary>
    public bool IsValid =>
        FormatVersion >= 1 && TimelineId != Guid.Empty && RaceKey.IsDefined && Status != TimelineStatus.Unknown
        && (Status == TimelineStatus.Incomplete) == (IncompleteReason != IncompleteReason.None);
}
