namespace ApexHUD.Core.RaceControl.Contracts;

/// <summary>
/// Disk recording of the history (04 §10 <c>HistoryRecording</c>): <see cref="Off"/> by default; writing needs the user's
/// explicit action (06 §14.1, UI-09).
/// </summary>
public enum HistoryRecordingMode : byte
{
    Off = 0,
    /// <summary>MVP: the history the window keeps is written to disk (04 §10, 06 §14.1). Hardening: every live race.</summary>
    LiveRaces = 1,
}

/// <summary>
/// User command from the UI to the history thread (05 §6.3). The history thread turns it into an event, assigns
/// <c>Seq</c>, reduces it and flushes the journal at once. Immutable; created and enqueued on the UI thread only.
/// Undo is a new command (inverse event), events are never deleted (05 §6.3 p.3).
/// </summary>
public abstract record RaceCommand
{
    /// <summary>Checks the command's own invariants (no state needed). Throws <see cref="ArgumentException"/>.</summary>
    public abstract void Validate();

    private protected static void RequireEntry(int entryId)
    {
        if (entryId < 0) throw new ArgumentOutOfRangeException(nameof(entryId), "entry id ≥ 0 required");
    }

    private protected static void RequireObservation(Guid observationId)
    {
        if (observationId == Guid.Empty) throw new ArgumentException("observation id required", nameof(observationId));
    }

    private protected static void RequireMarks(ObservationMarks marks)
    {
        if (!marks.IsConsistent) throw new ArgumentException("marks break the rules of 10 §5.3", nameof(marks));
    }
}

/// <summary>New Pit Wall mark on a visit (→ <c>ManualObservationAdded</c>). <paramref name="CreatedUtc"/> is supplied by the UI.</summary>
public sealed record AddObservation(Guid ObservationId, int EntryId, int VisitNumber, ObservationMarks Marks, string? Note, DateTime CreatedUtc)
    : RaceCommand
{
    public override void Validate()
    {
        RequireObservation(ObservationId);
        RequireEntry(EntryId);
        if (VisitNumber < 1) throw new ArgumentOutOfRangeException(nameof(VisitNumber), "visits are numbered from 1");
        RequireMarks(Marks);
        if (CreatedUtc.Kind != DateTimeKind.Utc) throw new ArgumentException("UTC time required", nameof(CreatedUtc));
    }
}

/// <summary>New marks for an existing observation (→ <c>ManualObservationCorrected</c>); also the undo of a correction.</summary>
public sealed record CorrectObservation(Guid ObservationId, ObservationMarks Marks, string? Note) : RaceCommand
{
    public override void Validate()
    {
        RequireObservation(ObservationId);
        RequireMarks(Marks);
    }
}

/// <summary>Retract an observation (→ <c>ManualObservationRetracted</c>); the undo of <see cref="AddObservation"/>.</summary>
public sealed record RetractObservation(Guid ObservationId) : RaceCommand
{
    public override void Validate() => RequireObservation(ObservationId);
}

/// <summary>Reinstate a retracted observation (→ <c>ManualObservationReinstated</c>); the redo after an undo.</summary>
public sealed record ReinstateObservation(Guid ObservationId) : RaceCommand
{
    public override void Validate() => RequireObservation(ObservationId);
}

/// <summary>User picks "our team" (→ <c>OwnEntryAssigned{User}</c>, 05 §3.2).</summary>
public sealed record SetOwnEntry(int EntryId) : RaceCommand
{
    public override void Validate() => RequireEntry(EntryId);
}

/// <summary>Watchlist star on or off (→ <c>WatchlistChanged</c>); stored in the race history, not in settings (04 §5).</summary>
public sealed record SetWatch(int EntryId, bool Watched) : RaceCommand
{
    public override void Validate() => RequireEntry(EntryId);
}

/// <summary>
/// Turn disk recording on or off (06 §14.1, amendment A). Not a race event: changes <see cref="HistoryRuntimeStatus.Recording"/>
/// and the persisted setting (INT-08). Only the live timeline is ever written (D-13).
/// </summary>
public sealed record SetHistoryRecording(HistoryRecordingMode Mode) : RaceCommand
{
    public override void Validate()
    {
        if (!Enum.IsDefined(Mode)) throw new ArgumentOutOfRangeException(nameof(Mode));
    }
}
