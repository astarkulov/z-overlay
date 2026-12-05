namespace ApexHUD.Core.RaceControl.Contracts;

/// <summary>
/// Event envelope, exactly the fields of 05 §4.1. Serialized with short JSON names (06 §4: s, k, v, t, sn, e, c, o, q).
/// </summary>
/// <param name="Seq">Assigned by the history thread when applied; continuous in a timeline (05 §7.2). 0 in drafts.</param>
/// <param name="ExtractorSeq">Assigned on the telemetry thread by the channel writer; monotonic in the process, for loss detection only (05 §7.2).</param>
/// <param name="Kind">Catalog kind (05 §4.2).</param>
/// <param name="SchemaVersion">Payload schema version of the kind (06 §10); <see cref="RaceEventCatalog.CurrentSchemaVersion"/>.</param>
/// <param name="SessionTime">Sim session seconds of the event (interpolated where possible, 05 §5); for manual events the session time at creation.</param>
/// <param name="SessionNum">SDK SessionNum.</param>
/// <param name="EntryId">−1 when not about an entry or not resolved yet.</param>
/// <param name="CarIdx">−1 when not applicable. Never an identity (05 §3.1).</param>
/// <param name="Origin">How the event was obtained (03 §2).</param>
/// <param name="Quality">Event quality flags (05 §4.1).</param>
public readonly record struct RaceEventHeader(
    long Seq,
    uint ExtractorSeq,
    RaceEventKind Kind,
    byte SchemaVersion,
    double SessionTime,
    int SessionNum,
    int EntryId,
    int CarIdx,
    ValueOrigin Origin,
    EventQuality Quality);

/// <summary>
/// Transport stamp of a draft: which source produced it (05 §3.1). Not persisted in the journal (a journal belongs to
/// one timeline); the history router uses it to keep generations, connections, epochs and spaces apart (05 §3.3, §9).
/// </summary>
/// <param name="SourceGeneration"><c>TelemetryService.Generation</c>.</param>
/// <param name="ConnectionId">SDK connection counter (TEL-04).</param>
/// <param name="PlaybackEpoch">Playback epoch counter (TEL-04).</param>
/// <param name="Space">Space implied by the source kind (Live for the SDK; the router moves non-live-edge frames to IracingReplay).</param>
/// <param name="Replay">Replay state of the frame (05 §5).</param>
public readonly record struct RaceEventSource(
    long SourceGeneration,
    int ConnectionId,
    int PlaybackEpoch,
    HistorySpace Space,
    ReplayMode Replay);

/// <summary>
/// Fixed-size event as it travels from the telemetry thread to the history thread (05 §7.1): header + source stamp +
/// payload union + one reference to an immutable attachment. A mutable struct so the buffer and the channel fill slots
/// in place without allocation (11 §3.1). Build with <see cref="Create{T}"/>.
/// </summary>
public struct RaceEventDraft
{
    public RaceEventHeader Header;
    public RaceEventSource Source;
    public RaceEventPayload Payload;
    /// <summary>Immutable attachment of the kind (<see cref="RaceEventCatalog.AttachmentTypeOf"/>) or null.</summary>
    public object? Attachment;

    public readonly RaceEventKind Kind => Header.Kind;

    /// <summary>
    /// Creates a draft with <c>Seq = 0</c>, <c>ExtractorSeq = 0</c> and the current schema version. Checks the catalog
    /// invariants: <typeparamref name="T"/> is the payload of <paramref name="kind"/>, the attachment has the kind's type,
    /// a required attachment is present, <c>CarIdx</c> ∈ [−1, 63], <c>EntryId</c> ≥ −1, session time is a number.
    /// Allocation-free unless it throws.
    /// </summary>
    public static RaceEventDraft Create<T>(
        RaceEventKind kind, double sessionTime, int sessionNum, int entryId, int carIdx,
        ValueOrigin origin, EventQuality quality, in T payload, object? attachment = null, RaceEventSource source = default)
        where T : unmanaged
    {
        RaceEventContract.Validate(kind, typeof(T), sessionTime, entryId, carIdx, attachment);
        return new RaceEventDraft
        {
            Header = new RaceEventHeader(0, 0, kind, RaceEventCatalog.CurrentSchemaVersion, sessionTime, sessionNum, entryId, carIdx, origin, quality),
            Source = source,
            Payload = RaceEventPayload.From(in payload),
            Attachment = attachment,
        };
    }

    /// <summary>The payload of this draft's kind; throws when <typeparamref name="T"/> is not the kind's payload.</summary>
    public readonly T PayloadAs<T>() where T : unmanaged
    {
        RaceEventContract.CheckPayloadType(Header.Kind, typeof(T));
        return Payload.Get<T>();
    }
}

/// <summary>
/// Applied event (05 §4.1): header with <c>Seq</c> assigned, payload, attachment. Input of the reducers
/// (<c>Apply(RaceHistoryState, in RaceEvent)</c>, 05 §6.2) and the journal (06 §3–4).
/// </summary>
public readonly struct RaceEvent
{
    public RaceEvent(in RaceEventHeader header, in RaceEventPayload payload, object? attachment)
    {
        if (header.Kind == RaceEventKind.None || !Enum.IsDefined(header.Kind)) throw new ArgumentOutOfRangeException(nameof(header));
        Header = header;
        Payload = payload;
        Attachment = attachment;
    }

    public RaceEventHeader Header { get; }
    public RaceEventPayload Payload { get; }
    public object? Attachment { get; }

    public RaceEventKind Kind => Header.Kind;
    public long Seq => Header.Seq;

    /// <summary>Turns a draft into an applied event with the history-assigned <paramref name="seq"/> (05 §7.2).</summary>
    public static RaceEvent FromDraft(in RaceEventDraft draft, long seq)
    {
        if (seq <= 0) throw new ArgumentOutOfRangeException(nameof(seq), "Seq starts at 1 in a timeline");
        return new RaceEvent(draft.Header with { Seq = seq }, draft.Payload, draft.Attachment);
    }

    /// <summary>Creates an applied event directly (manual commands, journal reading, tests). Same checks as <see cref="RaceEventDraft.Create{T}"/>.</summary>
    public static RaceEvent Create<T>(
        long seq, RaceEventKind kind, double sessionTime, int sessionNum, int entryId, int carIdx,
        ValueOrigin origin, EventQuality quality, in T payload, object? attachment = null, uint extractorSeq = 0)
        where T : unmanaged
    {
        if (seq < 0) throw new ArgumentOutOfRangeException(nameof(seq));
        RaceEventContract.Validate(kind, typeof(T), sessionTime, entryId, carIdx, attachment);
        var header = new RaceEventHeader(seq, extractorSeq, kind, RaceEventCatalog.CurrentSchemaVersion, sessionTime, sessionNum, entryId, carIdx, origin, quality);
        return new RaceEvent(header, RaceEventPayload.From(in payload), attachment);
    }

    /// <summary>The payload of this event's kind; throws when <typeparamref name="T"/> is not the kind's payload.</summary>
    public T PayloadAs<T>() where T : unmanaged
    {
        RaceEventContract.CheckPayloadType(Header.Kind, typeof(T));
        return Payload.Get<T>();
    }

    /// <summary>The attachment as <typeparamref name="T"/>, or null.</summary>
    public T? AttachmentAs<T>() where T : class => Attachment as T;
}

/// <summary>
/// Natural key of an event (05 §4.2, §7.3): two events with equal keys are duplicates; a duplicate is not applied and
/// not journaled, only counted. Components not used by a kind are 0 / empty.
/// </summary>
public readonly record struct NaturalKey(RaceEventKind Kind, long A, long B, long C, Guid Id, string? Text);

/// <summary>
/// The natural keys of the catalog 05 §4.2, one rule per kind. Pure function. Keys that contain <c>EntryId</c>,
/// <c>DriverId</c> or <c>Seq</c> are computed by the history thread after it has resolved those fields.
/// </summary>
public static class RaceEventKeys
{
    public static NaturalKey Of(in RaceEvent e)
    {
        var h = e.Header;
        var k = h.Kind;
        switch (k)
        {
            // RaceKey: constant inside one timeline, so (SubSessionId, SessionNum) identifies it there.
            case RaceEventKind.RaceSessionStarted:
                return new NaturalKey(k, e.PayloadAs<SessionStartedPayload>().SubSessionId, h.SessionNum, 0, Guid.Empty, null);
            case RaceEventKind.RaceSessionEnded:
                return new NaturalKey(k, e.PayloadAs<SessionEndedPayload>().SubSessionId, h.SessionNum, 0, Guid.Empty, null);
            case RaceEventKind.EntryRegistered:
            {
                var identity = e.AttachmentAs<EntryIdentity>() ?? throw new InvalidOperationException("EntryRegistered without EntryIdentity");
                return new NaturalKey(k, 0, 0, 0, Guid.Empty, identity.Key.Canonical);
            }
            case RaceEventKind.EntryIdentityChanged:
                return new NaturalKey(k, h.CarIdx, h.Seq, 0, Guid.Empty, null);
            case RaceEventKind.DriverChanged:
            {
                var p = e.PayloadAs<DriverChangedPayload>();
                return new NaturalKey(k, h.EntryId, p.NewDriverId, p.VisitNumber, Guid.Empty, null);
            }
            case RaceEventKind.LapCompleted:
                return new NaturalKey(k, h.EntryId, e.PayloadAs<LapCompletedPayload>().LapNumber, 0, Guid.Empty, null);
            case RaceEventKind.PitEntered:
            case RaceEventKind.PitStallReached:
            case RaceEventKind.PitStallLeft:
            case RaceEventKind.PitExited:
                return new NaturalKey(k, h.EntryId, e.PayloadAs<PitTransitionPayload>().VisitNumber, 0, Guid.Empty, null);
            case RaceEventKind.PitVisitCompleted:
                return new NaturalKey(k, h.EntryId, e.PayloadAs<PitVisitCompletedPayload>().VisitNumber, 0, Guid.Empty, null);
            case RaceEventKind.RefuelObserved:
                return new NaturalKey(k, h.EntryId, e.PayloadAs<RefuelObservedPayload>().VisitNumber, 0, Guid.Empty, null);
            case RaceEventKind.OwnPitServiceObserved:
                return new NaturalKey(k, h.EntryId, e.PayloadAs<OwnPitServicePayload>().VisitNumber, 0, Guid.Empty, null);
            case RaceEventKind.RaceFlagChanged:
                return new NaturalKey(k, TimeBits(h.SessionTime), e.PayloadAs<RaceFlagChangedPayload>().NewFlags, 0, Guid.Empty, null);
            case RaceEventKind.CarFlagChanged:
                return new NaturalKey(k, h.EntryId, TimeBits(h.SessionTime), 0, Guid.Empty, null);
            case RaceEventKind.TelemetryGapDetected:
            {
                var p = e.PayloadAs<TelemetryGapPayload>();
                return new NaturalKey(k, (long)p.Reason, TimeBits(p.FromSessionTime), 0, Guid.Empty, null);
            }
            case RaceEventKind.ResultsSnapshotObserved:
                return new NaturalKey(k, e.PayloadAs<ResultsSnapshotPayload>().SessionInfoVersion, 0, 0, Guid.Empty, null);
            case RaceEventKind.ManualObservationAdded:
                return new NaturalKey(k, 0, 0, 0, e.PayloadAs<ObservationAddedPayload>().ObservationId, null);
            case RaceEventKind.ManualObservationCorrected:
                return new NaturalKey(k, h.Seq, 0, 0, e.PayloadAs<ObservationCorrectedPayload>().ObservationId, null);
            case RaceEventKind.ManualObservationRetracted:
            case RaceEventKind.ManualObservationReinstated:
                return new NaturalKey(k, h.Seq, 0, 0, e.PayloadAs<ObservationRefPayload>().ObservationId, null);
            case RaceEventKind.OwnEntryAssigned:
            case RaceEventKind.WatchlistChanged:
                return new NaturalKey(k, h.Seq, 0, 0, Guid.Empty, null);
            case RaceEventKind.StrategySnapshotRecorded:
                return new NaturalKey(k, TimeBits(h.SessionTime), 0, 0, Guid.Empty, null);
            default:
                throw new ArgumentOutOfRangeException(nameof(e), k, "kind without a natural key");
        }
    }

    // +0.0 and −0.0 are the same moment.
    private static long TimeBits(double t) => t == 0 ? 0 : BitConverter.DoubleToInt64Bits(t);
}

/// <summary>Shared validation of the catalog invariants for drafts and events.</summary>
internal static class RaceEventContract
{
    public static void Validate(RaceEventKind kind, Type payloadType, double sessionTime, int entryId, int carIdx, object? attachment)
    {
        CheckPayloadType(kind, payloadType);
        if (double.IsNaN(sessionTime)) throw new ArgumentOutOfRangeException(nameof(sessionTime), "session time must be a number");
        if (entryId < -1) throw new ArgumentOutOfRangeException(nameof(entryId));
        if (carIdx < -1 || carIdx >= LiveRaceSample.MaxCars) throw new ArgumentOutOfRangeException(nameof(carIdx));
        var attachmentType = RaceEventCatalog.AttachmentTypeOf(kind);
        if (attachment is null)
        {
            if (RaceEventCatalog.AttachmentRequired(kind)) throw new ArgumentNullException(nameof(attachment), kind + " needs an attachment");
        }
        else if (attachmentType is null || !attachmentType.IsInstanceOfType(attachment))
        {
            throw new ArgumentException("attachment type does not match " + kind, nameof(attachment));
        }
    }

    public static void CheckPayloadType(RaceEventKind kind, Type payloadType)
    {
        if (kind == RaceEventKind.None || !Enum.IsDefined(kind)) throw new ArgumentOutOfRangeException(nameof(kind));
        if (RaceEventCatalog.PayloadTypeOf(kind) != payloadType)
            throw new InvalidOperationException("payload " + payloadType.Name + " does not belong to " + kind);
    }
}
