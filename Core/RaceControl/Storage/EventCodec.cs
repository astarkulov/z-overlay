using System.Buffers;
using System.Collections.Immutable;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using ApexHUD.Core.RaceControl.Contracts;

namespace ApexHUD.Core.RaceControl.Storage;

/// <summary>Outcome of decoding one journal event (06 §14.3).</summary>
public enum EventDecodeStatus : byte
{
    /// <summary>The event was decoded and passed the catalog checks.</summary>
    Ok = 0,
    /// <summary>Unknown kind, newer schema version <c>v</c>, or an origin / quality name this build does not know:
    /// the event is skipped and counted, the batch stays valid (06 §14.3).</summary>
    SkippedUnknown = 1,
    /// <summary>Broken event (missing or wrong <c>s</c>, bad envelope, undecodable payload of a known kind): the batch
    /// is invalid (06 §3, §14.3).</summary>
    Invalid = 2,
}

/// <summary>An event the reader skipped as unknown (06 §14.3): enough to mark a quality gap (<see cref="GapReason.SkippedUnknownEvents"/>).</summary>
/// <param name="Seq">Its <c>Seq</c> (checked like any other event: the skipped event still occupies its number).</param>
/// <param name="Kind">The kind name as stored.</param>
/// <param name="SchemaVersion">Its <c>v</c>.</param>
/// <param name="SessionTime">Its <c>t</c>, NaN when absent.</param>
public readonly record struct SkippedJournalEvent(long Seq, string Kind, int SchemaVersion, double SessionTime);

/// <summary>
/// JSON form of one <see cref="RaceEvent"/> in the journal (06 §4). Envelope with the short names of 06 §4
/// (<c>s k v t sn e c o q p</c>); the payload object <c>p</c> has short names chosen here (Payloads.cs leaves them to
/// this codec) and, for kinds with an attachment, the attachment as a nested field of <c>p</c>
/// (<c>desc</c>, <c>identity</c>, <c>driver</c>, <c>results</c>, <c>note</c>).
/// <list type="bullet">
/// <item>All (de)serialization of objects goes through the source-generated <see cref="RaceJournalJsonContext"/>; the
/// envelope is written field by field with <see cref="Utf8JsonWriter"/>. No reflection-based JSON.</item>
/// <item>Numbers are invariant (JSON). Unknown doubles (NaN) are omitted and read back as NaN; missing fields get the
/// contract defaults (<c>e</c>, <c>c</c> → −1; <c>q</c> → none) and unknown fields are ignored (06 §4).</item>
/// <item>Enums are stored by name (catalog values are frozen and append-only). An undefined enum value is refused when
/// writing, so the writer never produces an event the reader rejects.</item>
/// <item><see cref="RaceEventHeader.ExtractorSeq"/> is transport only (05 §7.2) and is not stored: read back as 0.</item>
/// </list>
/// For the history thread and tools; never the telemetry thread (it allocates).
/// </summary>
public static class EventCodec
{
    private static readonly JsonWriterOptions WriterOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, // a file, not HTML: keep names readable and compact
        Indented = false,
        SkipValidation = false,
    };

    private static readonly Dictionary<string, RaceEventKind> KindByName =
        RaceEventCatalog.All.ToDictionary(k => k.ToString(), k => k, StringComparer.Ordinal);

    private static readonly Dictionary<string, ValueOrigin> OriginByName =
        Enum.GetValues<ValueOrigin>().ToDictionary(o => o.ToString(), o => o, StringComparer.Ordinal);

    private static readonly EventQuality[] QualityFlags =
        Enum.GetValues<EventQuality>().Where(q => q != EventQuality.None).ToArray();

    private static readonly Dictionary<string, EventQuality> QualityByName =
        QualityFlags.ToDictionary(q => q.ToString(), q => q, StringComparer.Ordinal);

    private const EventQuality AllQuality = EventQuality.Interpolated | EventQuality.AfterGap | EventQuality.Backfilled
        | EventQuality.Inferred | EventQuality.Partial;

    // ================================================================== encode

    /// <summary>UTF-8 JSON of <paramref name="e"/> (one object, no trailing separator).</summary>
    /// <exception cref="ArgumentException">An enum field holds an undefined value or <c>Seq</c> &lt; 1: such an event
    /// would make the journal unreadable from here on, so it is refused before anything is written.</exception>
    public static byte[] Encode(in RaceEvent e)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var w = new Utf8JsonWriter(buffer, WriterOptions))
            Write(w, in e);
        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>Writes <paramref name="e"/> as one JSON object.</summary>
    public static void Write(Utf8JsonWriter w, in RaceEvent e)
    {
        ArgumentNullException.ThrowIfNull(w);
        var h = e.Header;
        if (h.Seq < 1) throw new ArgumentException("journal events need Seq ≥ 1", nameof(e));
        if (h.Kind == RaceEventKind.None || !Enum.IsDefined(h.Kind)) throw new ArgumentException("undefined kind", nameof(e));
        if (!Enum.IsDefined(h.Origin)) throw new ArgumentException("undefined origin " + (int)h.Origin, nameof(e));
        if ((h.Quality & ~AllQuality) != 0) throw new ArgumentException("undefined quality bits " + (int)h.Quality, nameof(e));
        if (double.IsNaN(h.SessionTime)) throw new ArgumentException("session time must be a number", nameof(e));

        w.WriteStartObject();
        w.WriteNumber("s", h.Seq);
        w.WriteString("k", h.Kind.ToString());
        w.WriteNumber("v", h.SchemaVersion);
        WriteDouble(w, "t", h.SessionTime);
        w.WriteNumber("sn", h.SessionNum);
        if (h.EntryId != -1) w.WriteNumber("e", h.EntryId);
        if (h.CarIdx != -1) w.WriteNumber("c", h.CarIdx);
        w.WriteString("o", h.Origin.ToString());
        if (h.Quality != EventQuality.None)
        {
            w.WriteStartArray("q");
            foreach (var q in QualityFlags)
                if ((h.Quality & q) != 0) w.WriteStringValue(q.ToString());
            w.WriteEndArray();
        }
        w.WritePropertyName("p");
        WritePayload(w, in e);
        w.WriteEndObject();
    }

    private static void WriteDouble(Utf8JsonWriter w, string name, double value)
    {
        if (double.IsFinite(value)) w.WriteNumber(name, value);
        else w.WriteString(name, double.IsPositiveInfinity(value) ? "Infinity" : "-Infinity"); // AllowNamedFloatingPointLiterals form
    }

    private static void WritePayload(Utf8JsonWriter w, in RaceEvent e)
    {
        var ctx = RaceJournalJsonContext.Default;
        switch (e.Kind)
        {
            case RaceEventKind.RaceSessionStarted:
                JsonSerializer.Serialize(w, Dto.From(e.PayloadAs<SessionStartedPayload>(), e.AttachmentAs<SessionDescriptor>()), ctx.SessionStartedDto);
                break;
            case RaceEventKind.RaceSessionEnded:
                JsonSerializer.Serialize(w, Dto.From(e.PayloadAs<SessionEndedPayload>()), ctx.SessionEndedDto);
                break;
            case RaceEventKind.EntryRegistered:
                JsonSerializer.Serialize(w, Dto.From(e.PayloadAs<EntryRegisteredPayload>(), e.AttachmentAs<EntryIdentity>()), ctx.EntryRegisteredDto);
                break;
            case RaceEventKind.EntryIdentityChanged:
                JsonSerializer.Serialize(w, Dto.From(e.PayloadAs<EntryIdentityChangedPayload>(), e.AttachmentAs<EntryIdentity>()), ctx.EntryIdentityChangedDto);
                break;
            case RaceEventKind.DriverChanged:
                JsonSerializer.Serialize(w, Dto.From(e.PayloadAs<DriverChangedPayload>(), e.AttachmentAs<DriverIdentity>()), ctx.DriverChangedDto);
                break;
            case RaceEventKind.LapCompleted:
                JsonSerializer.Serialize(w, Dto.From(e.PayloadAs<LapCompletedPayload>()), ctx.LapCompletedDto);
                break;
            case RaceEventKind.PitEntered:
            case RaceEventKind.PitStallReached:
            case RaceEventKind.PitStallLeft:
            case RaceEventKind.PitExited:
                JsonSerializer.Serialize(w, Dto.From(e.PayloadAs<PitTransitionPayload>()), ctx.PitTransitionDto);
                break;
            case RaceEventKind.PitVisitCompleted:
                JsonSerializer.Serialize(w, Dto.From(e.PayloadAs<PitVisitCompletedPayload>()), ctx.PitVisitCompletedDto);
                break;
            case RaceEventKind.RefuelObserved:
                JsonSerializer.Serialize(w, Dto.From(e.PayloadAs<RefuelObservedPayload>()), ctx.RefuelObservedDto);
                break;
            case RaceEventKind.OwnPitServiceObserved:
                JsonSerializer.Serialize(w, Dto.From(e.PayloadAs<OwnPitServicePayload>()), ctx.OwnPitServiceDto);
                break;
            case RaceEventKind.RaceFlagChanged:
                JsonSerializer.Serialize(w, Dto.From(e.PayloadAs<RaceFlagChangedPayload>()), ctx.RaceFlagChangedDto);
                break;
            case RaceEventKind.CarFlagChanged:
                JsonSerializer.Serialize(w, Dto.From(e.PayloadAs<CarFlagChangedPayload>()), ctx.CarFlagChangedDto);
                break;
            case RaceEventKind.TelemetryGapDetected:
                JsonSerializer.Serialize(w, Dto.From(e.PayloadAs<TelemetryGapPayload>()), ctx.TelemetryGapDto);
                break;
            case RaceEventKind.ResultsSnapshotObserved:
                JsonSerializer.Serialize(w, Dto.From(e.PayloadAs<ResultsSnapshotPayload>(), e.AttachmentAs<ResultsSnapshot>()), ctx.ResultsSnapshotPayloadDto);
                break;
            case RaceEventKind.ManualObservationAdded:
                JsonSerializer.Serialize(w, Dto.From(e.PayloadAs<ObservationAddedPayload>(), e.AttachmentAs<string>()), ctx.ObservationAddedDto);
                break;
            case RaceEventKind.ManualObservationCorrected:
                JsonSerializer.Serialize(w, Dto.From(e.PayloadAs<ObservationCorrectedPayload>(), e.AttachmentAs<string>()), ctx.ObservationCorrectedDto);
                break;
            case RaceEventKind.ManualObservationRetracted:
            case RaceEventKind.ManualObservationReinstated:
                JsonSerializer.Serialize(w, Dto.From(e.PayloadAs<ObservationRefPayload>()), ctx.ObservationRefDto);
                break;
            case RaceEventKind.OwnEntryAssigned:
                JsonSerializer.Serialize(w, Dto.From(e.PayloadAs<OwnEntryAssignedPayload>()), ctx.OwnEntryAssignedDto);
                break;
            case RaceEventKind.WatchlistChanged:
                JsonSerializer.Serialize(w, Dto.From(e.PayloadAs<WatchlistChangedPayload>()), ctx.WatchlistChangedDto);
                break;
            case RaceEventKind.StrategySnapshotRecorded:
                JsonSerializer.Serialize(w, Dto.From(e.PayloadAs<StrategySnapshotRecordedPayload>()), ctx.StrategySnapshotRecordedDto);
                break;
            default:
                throw new ArgumentException("kind without a journal form: " + e.Kind, nameof(e));
        }
    }

    // ================================================================== decode

    /// <summary>
    /// Decodes one event object. <paramref name="expectedSeq"/> (when given) must equal its <c>s</c>, otherwise the
    /// event is <see cref="EventDecodeStatus.Invalid"/>. Never throws for bad input.
    /// </summary>
    public static EventDecodeStatus Decode(ReadOnlySpan<byte> json, long? expectedSeq, out RaceEvent decoded, out SkippedJournalEvent skipped)
    {
        decoded = default;
        skipped = default;
        JournalEventDto? dto;
        try
        {
            dto = JsonSerializer.Deserialize(json, RaceJournalJsonContext.Default.JournalEventDto);
        }
        catch (JsonException)
        {
            return EventDecodeStatus.Invalid;
        }
        return Decode(dto, expectedSeq, out decoded, out skipped);
    }

    /// <summary>
    /// Decodes the JSON array of a batch (06 §3): exactly <paramref name="count"/> elements with <c>s</c> =
    /// <paramref name="firstSeq"/> + index. Decoded events go to <paramref name="events"/>, skipped unknown ones to
    /// <paramref name="skipped"/>; on failure nothing is added and the reason is returned. Never throws for bad input.
    /// </summary>
    public static BatchDecodeStatus DecodeBatch(ReadOnlySpan<byte> json, long firstSeq, int count,
        List<RaceEvent> events, List<SkippedJournalEvent> skipped)
    {
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(skipped);
        JournalEventDto?[]? items;
        try
        {
            items = JsonSerializer.Deserialize(json, RaceJournalJsonContext.Default.JournalEventDtoArray);
        }
        catch (JsonException)
        {
            return BatchDecodeStatus.MalformedJson;
        }
        if (items is null) return BatchDecodeStatus.MalformedJson;
        if (items.Length != count) return BatchDecodeStatus.CountMismatch;

        int eventsBefore = events.Count, skippedBefore = skipped.Count;
        for (int i = 0; i < items.Length; i++)
        {
            long expected = firstSeq + i; // firstSeq + count was checked for overflow by the caller (06 §14.3)
            switch (Decode(items[i], expected, out var ev, out var sk))
            {
                case EventDecodeStatus.Ok:
                    events.Add(ev);
                    break;
                case EventDecodeStatus.SkippedUnknown:
                    skipped.Add(sk);
                    break;
                default:
                    events.RemoveRange(eventsBefore, events.Count - eventsBefore);
                    skipped.RemoveRange(skippedBefore, skipped.Count - skippedBefore);
                    return BatchDecodeStatus.InvalidEvent;
            }
        }
        return BatchDecodeStatus.Ok;
    }

    /// <summary>Result of <see cref="DecodeBatch"/>.</summary>
    public enum BatchDecodeStatus : byte
    {
        Ok = 0,
        MalformedJson = 1,
        CountMismatch = 2,
        InvalidEvent = 3,
    }

    private static EventDecodeStatus Decode(JournalEventDto? d, long? expectedSeq, out RaceEvent decoded, out SkippedJournalEvent skipped)
    {
        decoded = default;
        skipped = default;
        if (d is null || d.S is not long seq || seq < 1) return EventDecodeStatus.Invalid;
        if (expectedSeq is long exp && seq != exp) return EventDecodeStatus.Invalid;
        if (string.IsNullOrEmpty(d.K) || d.V is not int v || v < 1) return EventDecodeStatus.Invalid;
        double t = d.T ?? double.NaN;

        // Forward compatibility (06 §14.3): unknown kind, newer schema, unknown origin / quality names → skip and count.
        bool known = KindByName.TryGetValue(d.K, out var kind) && v <= RaceEventCatalog.CurrentSchemaVersion;
        var origin = ValueOrigin.Unknown;
        if (known && d.O is not null) known = OriginByName.TryGetValue(d.O, out origin);
        var quality = EventQuality.None;
        if (known && d.Q is not null)
        {
            foreach (string? name in d.Q)
            {
                if (name is null || !QualityByName.TryGetValue(name, out var flag)) { known = false; break; }
                quality |= flag;
            }
        }
        if (!known)
        {
            skipped = new SkippedJournalEvent(seq, d.K, v, t);
            return EventDecodeStatus.SkippedUnknown;
        }

        if (double.IsNaN(t)) return EventDecodeStatus.Invalid;
        int entryId = d.E ?? -1;
        int carIdx = d.C ?? -1;
        var header = new RaceEventHeader(seq, 0, kind, (byte)v, t, d.Sn ?? 0, entryId, carIdx, origin, quality);
        try
        {
            if (d.P is JsonElement p && p.ValueKind != JsonValueKind.Object) return EventDecodeStatus.Invalid;
            var (payload, payloadType, attachment) = ReadPayload(kind, d.P);
            RaceEventContract.Validate(kind, payloadType, t, entryId, carIdx, attachment);
            decoded = new RaceEvent(header, payload, attachment);
            return EventDecodeStatus.Ok;
        }
        catch (Exception ex) when (ex is JsonException or FormatException or ArgumentException or InvalidOperationException)
        {
            return EventDecodeStatus.Invalid;
        }
    }

    private static (RaceEventPayload Payload, Type PayloadType, object? Attachment) ReadPayload(RaceEventKind kind, JsonElement? p)
    {
        var ctx = RaceJournalJsonContext.Default;
        switch (kind)
        {
            case RaceEventKind.RaceSessionStarted:
            {
                var d = Read(p, ctx.SessionStartedDto);
                return Pack(d.ToPayload(), d.Desc?.ToAttachment());
            }
            case RaceEventKind.RaceSessionEnded:
                return Pack(Read(p, ctx.SessionEndedDto).ToPayload(), null);
            case RaceEventKind.EntryRegistered:
            {
                var d = Read(p, ctx.EntryRegisteredDto);
                return Pack(d.ToPayload(), d.Identity?.ToAttachment());
            }
            case RaceEventKind.EntryIdentityChanged:
            {
                var d = Read(p, ctx.EntryIdentityChangedDto);
                return Pack(d.ToPayload(), d.Identity?.ToAttachment());
            }
            case RaceEventKind.DriverChanged:
            {
                var d = Read(p, ctx.DriverChangedDto);
                return Pack(d.ToPayload(), d.Driver?.ToAttachment());
            }
            case RaceEventKind.LapCompleted:
                return Pack(Read(p, ctx.LapCompletedDto).ToPayload(), null);
            case RaceEventKind.PitEntered:
            case RaceEventKind.PitStallReached:
            case RaceEventKind.PitStallLeft:
            case RaceEventKind.PitExited:
                return Pack(Read(p, ctx.PitTransitionDto).ToPayload(), null);
            case RaceEventKind.PitVisitCompleted:
                return Pack(Read(p, ctx.PitVisitCompletedDto).ToPayload(), null);
            case RaceEventKind.RefuelObserved:
                return Pack(Read(p, ctx.RefuelObservedDto).ToPayload(), null);
            case RaceEventKind.OwnPitServiceObserved:
                return Pack(Read(p, ctx.OwnPitServiceDto).ToPayload(), null);
            case RaceEventKind.RaceFlagChanged:
                return Pack(Read(p, ctx.RaceFlagChangedDto).ToPayload(), null);
            case RaceEventKind.CarFlagChanged:
                return Pack(Read(p, ctx.CarFlagChangedDto).ToPayload(), null);
            case RaceEventKind.TelemetryGapDetected:
                return Pack(Read(p, ctx.TelemetryGapDto).ToPayload(), null);
            case RaceEventKind.ResultsSnapshotObserved:
            {
                var d = Read(p, ctx.ResultsSnapshotPayloadDto);
                return Pack(d.ToPayload(), d.Results?.ToAttachment());
            }
            case RaceEventKind.ManualObservationAdded:
            {
                var d = Read(p, ctx.ObservationAddedDto);
                return Pack(d.ToPayload(), d.Note);
            }
            case RaceEventKind.ManualObservationCorrected:
            {
                var d = Read(p, ctx.ObservationCorrectedDto);
                return Pack(d.ToPayload(), d.Note);
            }
            case RaceEventKind.ManualObservationRetracted:
            case RaceEventKind.ManualObservationReinstated:
                return Pack(Read(p, ctx.ObservationRefDto).ToPayload(), null);
            case RaceEventKind.OwnEntryAssigned:
                return Pack(Read(p, ctx.OwnEntryAssignedDto).ToPayload(), null);
            case RaceEventKind.WatchlistChanged:
                return Pack(Read(p, ctx.WatchlistChangedDto).ToPayload(), null);
            case RaceEventKind.StrategySnapshotRecorded:
                return Pack(Read(p, ctx.StrategySnapshotRecordedDto).ToPayload(), null);
            default:
                throw new FormatException("kind without a journal form: " + kind);
        }
    }

    private static (RaceEventPayload, Type, object?) Pack<T>(in T payload, object? attachment) where T : unmanaged
        => (RaceEventPayload.From(in payload), typeof(T), attachment);

    // A missing "p" decodes as an empty object: every field takes its contract default (06 §4).
    private static T Read<T>(JsonElement? p, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> info) where T : new()
        => p is JsonElement el ? el.Deserialize(info) ?? throw new FormatException("payload is null") : new T();
}

// ====================================================================== enum names

/// <summary>Enum ↔ name for the journal: names only (never numbers), defined values only, canonical spelling.</summary>
internal static class EnumName
{
    public static string Of<T>(T value) where T : struct, Enum
    {
        if (!Enum.IsDefined(value)) throw new ArgumentException("undefined " + typeof(T).Name + " value " + value);
        return value.ToString();
    }

    public static string Flags<T>(T value) where T : struct, Enum
    {
        if ((Convert.ToUInt64(value) & ~FlagMask<T>.Value) != 0) throw new ArgumentException("undefined " + typeof(T).Name + " bits " + value);
        return value.ToString();
    }

    public static T Parse<T>(string? name, T missing = default) where T : struct, Enum
    {
        if (name is null) return missing;
        if (name.Length == 0 || !char.IsLetter(name[0]) || !Enum.TryParse(name, ignoreCase: false, out T value)
            || !Enum.IsDefined(value) || value.ToString() != name)
            throw new FormatException("unknown " + typeof(T).Name + " name");
        return value;
    }

    public static T ParseFlags<T>(string? names) where T : struct, Enum
    {
        if (names is null) return default;
        if (names.Length == 0 || !char.IsLetter(names[0]) || !Enum.TryParse(names, ignoreCase: false, out T value)
            || (Convert.ToUInt64(value) & ~FlagMask<T>.Value) != 0 || value.ToString() != names)
            throw new FormatException("unknown " + typeof(T).Name + " flags");
        return value;
    }

    private static class FlagMask<T> where T : struct, Enum
    {
        public static readonly ulong Value = Enum.GetValues<T>().Aggregate(0UL, (m, v) => m | Convert.ToUInt64(v));
    }
}

// ====================================================================== JSON context and DTOs

/// <summary>
/// Source-generated JSON context of the journal (06 §4: <c>RaceJournalJsonContext</c>, no reflection). Duplicate
/// properties are refused, depth is bounded, NaN never appears (omitted), ±Infinity as named literals.
/// </summary>
[JsonSourceGenerationOptions(
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
    AllowDuplicateProperties = false,
    MaxDepth = 16,
    GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(JournalEventDto))]
[JsonSerializable(typeof(JournalEventDto[]))]
[JsonSerializable(typeof(SessionStartedDto))]
[JsonSerializable(typeof(SessionEndedDto))]
[JsonSerializable(typeof(EntryRegisteredDto))]
[JsonSerializable(typeof(EntryIdentityChangedDto))]
[JsonSerializable(typeof(DriverChangedDto))]
[JsonSerializable(typeof(LapCompletedDto))]
[JsonSerializable(typeof(PitTransitionDto))]
[JsonSerializable(typeof(PitVisitCompletedDto))]
[JsonSerializable(typeof(RefuelObservedDto))]
[JsonSerializable(typeof(OwnPitServiceDto))]
[JsonSerializable(typeof(RaceFlagChangedDto))]
[JsonSerializable(typeof(CarFlagChangedDto))]
[JsonSerializable(typeof(TelemetryGapDto))]
[JsonSerializable(typeof(ResultsSnapshotPayloadDto))]
[JsonSerializable(typeof(ObservationAddedDto))]
[JsonSerializable(typeof(ObservationCorrectedDto))]
[JsonSerializable(typeof(ObservationRefDto))]
[JsonSerializable(typeof(OwnEntryAssignedDto))]
[JsonSerializable(typeof(WatchlistChangedDto))]
[JsonSerializable(typeof(StrategySnapshotRecordedDto))]
internal sealed partial class RaceJournalJsonContext : JsonSerializerContext
{
}

/// <summary>Envelope as read (06 §4). Everything nullable: presence is checked by the decoder.</summary>
internal sealed class JournalEventDto
{
    [JsonPropertyName("s")] public long? S { get; set; }
    [JsonPropertyName("k")] public string? K { get; set; }
    [JsonPropertyName("v")] public int? V { get; set; }
    [JsonPropertyName("t")] public double? T { get; set; }
    [JsonPropertyName("sn")] public int? Sn { get; set; }
    [JsonPropertyName("e")] public int? E { get; set; }
    [JsonPropertyName("c")] public int? C { get; set; }
    [JsonPropertyName("o")] public string? O { get; set; }
    [JsonPropertyName("q")] public string?[]? Q { get; set; }
    [JsonPropertyName("p")] public JsonElement? P { get; set; }
}

/// <summary>Contract → DTO conversions (write side). NaN → null (omitted).</summary>
internal static class Dto
{
    public static double? N(double x) => double.IsNaN(x) ? null : x;
    public static double D(double? x) => x ?? double.NaN;

    public static SessionStartedDto From(in SessionStartedPayload p, SessionDescriptor? a) => new()
    {
        Sub = p.SubSessionId, Total = N(p.TimeTotalSeconds), TrackLength = N(p.TrackLengthMeters), Track = p.TrackId,
        Laps = p.LapsTotal, Session = EnumName.Of(p.Session), End = EnumName.Of(p.EndRule), Team = p.IsTeamRace,
        Desc = a is null ? null : new SessionDescriptorDto
        {
            Track = a.TrackName, Config = a.TrackConfig, Type = a.SessionTypeName, Alt = a.AltAssetTag, Rules = a.DcRuleSet,
        },
    };

    public static SessionEndedDto From(in SessionEndedPayload p) => new() { Sub = p.SubSessionId, Reason = EnumName.Of(p.Reason) };

    public static EntryRegisteredDto From(in EntryRegisteredPayload p, EntryIdentity? a) => new()
    {
        Team = p.TeamId, User = p.UserId, Class = p.ClassId, Car = p.CarId, Siv = p.SessionInfoVersion,
        Key = EnumName.Of(p.KeyKind), Ai = p.IsAi, Pace = p.IsPaceCar, Spectator = p.IsSpectator, Identity = Identity(a),
    };

    public static EntryIdentityChangedDto From(in EntryIdentityChangedPayload p, EntryIdentity? a) => new()
    {
        Old = p.OldEntryId, New = p.NewEntryId, Siv = p.SessionInfoVersion, Identity = Identity(a),
    };

    public static DriverChangedDto From(in DriverChangedPayload p, DriverIdentity? a) => new()
    {
        User = p.NewUserId, OldDriver = p.OldDriverId, NewDriver = p.NewDriverId, Visit = p.VisitNumber,
        Siv = p.SessionInfoVersion, Method = EnumName.Of(p.Method), Driver = Driver(a),
    };

    public static LapCompletedDto From(in LapCompletedPayload p) => new()
    {
        Cross = N(p.CrossingTime), Time = N(p.LapTime), Fuel = N(p.FuelUsedLiters), Lap = p.LapNumber, Pos = p.Position,
        ClassPos = p.ClassPosition, Driver = p.DriverId, Src = EnumName.Of(p.Source), Flags = EnumName.Flags(p.Flags),
    };

    public static PitTransitionDto From(in PitTransitionPayload p) => new()
    {
        Pct = N(p.LapDistPct), Stationary = N(p.StationarySeconds), Ref = N(p.ReferencePassSeconds), Visit = p.VisitNumber,
        Lap = p.Lap, Stall = EnumName.Of(p.Stall),
    };

    public static PitVisitCompletedDto From(in PitVisitCompletedPayload p) => new()
    {
        Entry = N(p.EntryTime), EntryPct = N(p.EntryLapPct), Stall = N(p.StallStart), StallLeft = N(p.StallEnd),
        Exit = N(p.ExitTime), ExitPct = N(p.ExitLapPct), Lane = N(p.LaneSeconds), Stationary = N(p.StationarySeconds),
        Ref = N(p.ReferencePassSeconds), LaneLoss = N(p.LaneLossSeconds), Visit = p.VisitNumber, EntryLap = p.EntryLap,
        ExitLap = p.ExitLap, Kind = EnumName.Of(p.Kind), Detection = EnumName.Of(p.Stall),
    };

    public static RefuelObservedDto From(in RefuelObservedPayload p) => new()
    {
        Start = N(p.StartTime), End = N(p.EndTime), Liters = N(p.Liters), Rate = N(p.RateLps), Visit = p.VisitNumber,
    };

    public static OwnPitServiceDto From(in OwnPitServicePayload p) => new()
    {
        Fuel = N(p.RequestedFuelLiters), Service = N(p.ServiceSeconds), Repair = N(p.RepairSeconds),
        OptRepair = N(p.OptionalRepairSeconds), Visit = p.VisitNumber, Tires = p.TireSetsUsed, FastRepairs = p.FastRepairsUsed,
        Available = EnumName.Flags(p.Available), Tyres = EnumName.Flags(p.RequestedTyres), Compound = p.RequestedCompound,
    };

    public static RaceFlagChangedDto From(in RaceFlagChangedPayload p) => new()
    {
        Old = p.OldFlags, New = p.NewFlags, OldPhase = EnumName.Of(p.OldPhase), NewPhase = EnumName.Of(p.NewPhase),
    };

    public static CarFlagChangedDto From(in CarFlagChangedPayload p) => new() { Old = p.OldFlags, New = p.NewFlags };

    public static TelemetryGapDto From(in TelemetryGapPayload p) => new()
    {
        From = N(p.FromSessionTime), To = N(p.ToSessionTime), Dropped = p.Dropped, Generation = p.SourceGeneration,
        FromX = p.FromExtractorSeq, ToX = p.ToExtractorSeq, Reason = EnumName.Of(p.Reason),
    };

    public static ResultsSnapshotPayloadDto From(in ResultsSnapshotPayload p, ResultsSnapshot? a) => new()
    {
        Siv = p.SessionInfoVersion, N = p.RowCount,
        Results = a is null ? null : new ResultsSnapshotDto
        {
            Siv = a.SessionInfoVersion,
            Rows = a.Rows.IsDefault ? null : a.Rows.Select(r => new ResultsRowDto
            {
                Car = r.CarIdx, Entry = r.EntryId, Pos = r.Position, ClassPos = r.ClassPosition, Laps = r.LapsComplete,
                Last = N(r.LastLapTime), Best = N(r.FastestLapTime), Out = r.ReasonOutId,
            }).ToArray(),
        },
    };

    public static ObservationAddedDto From(in ObservationAddedPayload p, string? note) => new()
    {
        Id = p.ObservationId, Created = p.CreatedUtcTicks, Visit = p.VisitNumber, Marks = Marks(p.Marks), Note = note,
    };

    public static ObservationCorrectedDto From(in ObservationCorrectedPayload p, string? note) => new()
    {
        Id = p.ObservationId, Marks = Marks(p.Marks), Note = note,
    };

    public static ObservationRefDto From(in ObservationRefPayload p) => new() { Id = p.ObservationId };

    public static OwnEntryAssignedDto From(in OwnEntryAssignedPayload p) => new() { Previous = p.PreviousEntryId, Src = EnumName.Of(p.Source) };

    public static WatchlistChangedDto From(in WatchlistChangedPayload p) => new() { Watched = p.Watched };

    public static StrategySnapshotRecordedDto From(in StrategySnapshotRecordedPayload p) => new() { Hash = p.AssumptionsHash, Lap = p.OwnLap };

    private static MarksDto Marks(in ObservationMarks m) => new()
    {
        Kinds = EnumName.Flags(m.Kinds), Wheels = EnumName.Flags(m.Wheels), Two = EnumName.Of(m.TwoTyres), Repair = EnumName.Of(m.Repair),
    };

    private static EntryIdentityDto? Identity(EntryIdentity? a) => a is null ? null : new EntryIdentityDto
    {
        Key = new EntryKeyDto { Kind = EnumName.Of(a.Key.Kind), Id = a.Key.Id, Car = a.Key.CarIdx, Number = a.Key.CarNumber, First = a.Key.FirstSeq },
        CarIdx = a.CarIdx, Number = a.CarNumber, NumberRaw = a.CarNumberRaw, Class = a.ClassId, ClassName = a.ClassName,
        Color = a.ClassColorRgb, Car = a.CarId, CarPath = a.CarPath, CarName = a.CarName, Team = a.TeamId, TeamName = a.TeamName,
        Driver = Driver(a.Driver), Ai = a.IsAi, Pace = a.IsPaceCar, Spectator = a.IsSpectator, Siv = a.SessionInfoVersion,
    };

    private static DriverIdentityDto? Driver(DriverIdentity? a) => a is null ? null : new DriverIdentityDto
    {
        Key = new DriverKeyDto { Kind = EnumName.Of(a.Key.Kind), User = a.Key.UserId, Entry = a.Key.EntryKey, Name = a.Key.Name },
        User = a.UserId, Name = a.DisplayName, Abbr = a.Abbreviation,
    };
}

// Payload DTOs (read side converts back with the contract defaults for missing fields).

internal sealed class SessionDescriptorDto
{
    [JsonPropertyName("track")] public string? Track { get; set; }
    [JsonPropertyName("config")] public string? Config { get; set; }
    [JsonPropertyName("type")] public string? Type { get; set; }
    [JsonPropertyName("alt")] public string? Alt { get; set; }
    [JsonPropertyName("rules")] public string? Rules { get; set; }

    public SessionDescriptor ToAttachment() => new()
    {
        TrackName = Track ?? "", TrackConfig = Config ?? "", SessionTypeName = Type ?? "", AltAssetTag = Alt ?? "", DcRuleSet = Rules ?? "",
    };
}

internal sealed class SessionStartedDto
{
    [JsonPropertyName("sub")] public long? Sub { get; set; }
    [JsonPropertyName("total")] public double? Total { get; set; }
    [JsonPropertyName("trackLen")] public double? TrackLength { get; set; }
    [JsonPropertyName("track")] public int? Track { get; set; }
    [JsonPropertyName("laps")] public int? Laps { get; set; }
    [JsonPropertyName("session")] public string? Session { get; set; }
    [JsonPropertyName("end")] public string? End { get; set; }
    [JsonPropertyName("team")] public bool? Team { get; set; }
    [JsonPropertyName("desc")] public SessionDescriptorDto? Desc { get; set; }

    public SessionStartedPayload ToPayload() => new()
    {
        SubSessionId = Sub ?? 0, TimeTotalSeconds = Dto.D(Total), TrackLengthMeters = Dto.D(TrackLength), TrackId = Track ?? 0,
        LapsTotal = Laps ?? -1, Session = EnumName.Parse<SessionKind>(Session), EndRule = EnumName.Parse<RaceEndRule>(End), IsTeamRace = Team ?? false,
    };
}

internal sealed class SessionEndedDto
{
    [JsonPropertyName("sub")] public long? Sub { get; set; }
    [JsonPropertyName("reason")] public string? Reason { get; set; }

    public SessionEndedPayload ToPayload() => new() { SubSessionId = Sub ?? 0, Reason = EnumName.Parse<SessionEndReason>(Reason) };
}

internal sealed class EntryKeyDto
{
    [JsonPropertyName("kind")] public string? Kind { get; set; }
    [JsonPropertyName("id")] public long? Id { get; set; }
    [JsonPropertyName("car")] public int? Car { get; set; }
    [JsonPropertyName("num")] public string? Number { get; set; }
    [JsonPropertyName("first")] public long? First { get; set; }

    public EntryKey ToKey() => new()
    {
        Kind = EnumName.Parse<EntryKeyKind>(Kind), Id = Id ?? 0, CarIdx = Car ?? 0, CarNumber = Number, FirstSeq = First ?? 0,
    };
}

internal sealed class DriverKeyDto
{
    [JsonPropertyName("kind")] public string? Kind { get; set; }
    [JsonPropertyName("user")] public long? User { get; set; }
    [JsonPropertyName("entry")] public string? Entry { get; set; }
    [JsonPropertyName("name")] public string? Name { get; set; }

    public DriverKey ToKey() => new() { Kind = EnumName.Parse<DriverKeyKind>(Kind), UserId = User ?? 0, EntryKey = Entry, Name = Name };
}

internal sealed class DriverIdentityDto
{
    [JsonPropertyName("key")] public DriverKeyDto? Key { get; set; }
    [JsonPropertyName("user")] public long? User { get; set; }
    [JsonPropertyName("name")] public string? Name { get; set; }
    [JsonPropertyName("abbr")] public string? Abbr { get; set; }

    public DriverIdentity ToAttachment() => new(Key?.ToKey() ?? default, User ?? 0, Name ?? "", Abbr ?? "");
}

internal sealed class EntryIdentityDto
{
    [JsonPropertyName("key")] public EntryKeyDto? Key { get; set; }
    [JsonPropertyName("idx")] public int? CarIdx { get; set; }
    [JsonPropertyName("num")] public string? Number { get; set; }
    [JsonPropertyName("numRaw")] public int? NumberRaw { get; set; }
    [JsonPropertyName("cls")] public int? Class { get; set; }
    [JsonPropertyName("clsName")] public string? ClassName { get; set; }
    [JsonPropertyName("color")] public uint? Color { get; set; }
    [JsonPropertyName("car")] public int? Car { get; set; }
    [JsonPropertyName("carPath")] public string? CarPath { get; set; }
    [JsonPropertyName("carName")] public string? CarName { get; set; }
    [JsonPropertyName("team")] public long? Team { get; set; }
    [JsonPropertyName("teamName")] public string? TeamName { get; set; }
    [JsonPropertyName("driver")] public DriverIdentityDto? Driver { get; set; }
    [JsonPropertyName("ai")] public bool? Ai { get; set; }
    [JsonPropertyName("pace")] public bool? Pace { get; set; }
    [JsonPropertyName("spec")] public bool? Spectator { get; set; }
    [JsonPropertyName("siv")] public int? Siv { get; set; }

    public EntryIdentity ToAttachment() => new()
    {
        Key = Key?.ToKey() ?? default, CarIdx = CarIdx ?? -1, CarNumber = Number ?? "", CarNumberRaw = NumberRaw ?? 0,
        ClassId = Class ?? 0, ClassName = ClassName ?? "", ClassColorRgb = Color ?? 0, CarId = Car ?? 0, CarPath = CarPath ?? "",
        CarName = CarName ?? "", TeamId = Team ?? 0, TeamName = TeamName ?? "", Driver = Driver?.ToAttachment(), IsAi = Ai ?? false,
        IsPaceCar = Pace ?? false, IsSpectator = Spectator ?? false, SessionInfoVersion = Siv ?? 0,
    };
}

internal sealed class EntryRegisteredDto
{
    [JsonPropertyName("team")] public long? Team { get; set; }
    [JsonPropertyName("user")] public long? User { get; set; }
    [JsonPropertyName("cls")] public int? Class { get; set; }
    [JsonPropertyName("car")] public int? Car { get; set; }
    [JsonPropertyName("siv")] public int? Siv { get; set; }
    [JsonPropertyName("key")] public string? Key { get; set; }
    [JsonPropertyName("ai")] public bool? Ai { get; set; }
    [JsonPropertyName("pace")] public bool? Pace { get; set; }
    [JsonPropertyName("spec")] public bool? Spectator { get; set; }
    [JsonPropertyName("identity")] public EntryIdentityDto? Identity { get; set; }

    public EntryRegisteredPayload ToPayload() => new()
    {
        TeamId = Team ?? 0, UserId = User ?? 0, ClassId = Class ?? 0, CarId = Car ?? 0, SessionInfoVersion = Siv ?? 0,
        KeyKind = EnumName.Parse<EntryKeyKind>(Key), IsAi = Ai ?? false, IsPaceCar = Pace ?? false, IsSpectator = Spectator ?? false,
    };
}

internal sealed class EntryIdentityChangedDto
{
    [JsonPropertyName("old")] public int? Old { get; set; }
    [JsonPropertyName("new")] public int? New { get; set; }
    [JsonPropertyName("siv")] public int? Siv { get; set; }
    [JsonPropertyName("identity")] public EntryIdentityDto? Identity { get; set; }

    public EntryIdentityChangedPayload ToPayload() => new() { OldEntryId = Old ?? -1, NewEntryId = New ?? -1, SessionInfoVersion = Siv ?? 0 };
}

internal sealed class DriverChangedDto
{
    [JsonPropertyName("user")] public long? User { get; set; }
    [JsonPropertyName("oldDrv")] public int? OldDriver { get; set; }
    [JsonPropertyName("newDrv")] public int? NewDriver { get; set; }
    [JsonPropertyName("visit")] public int? Visit { get; set; }
    [JsonPropertyName("siv")] public int? Siv { get; set; }
    [JsonPropertyName("method")] public string? Method { get; set; }
    [JsonPropertyName("driver")] public DriverIdentityDto? Driver { get; set; }

    public DriverChangedPayload ToPayload() => new()
    {
        NewUserId = User ?? 0, OldDriverId = OldDriver ?? -1, NewDriverId = NewDriver ?? -1, VisitNumber = Visit ?? -1,
        SessionInfoVersion = Siv ?? 0, Method = EnumName.Parse<DriverChangeMethod>(Method),
    };
}

internal sealed class LapCompletedDto
{
    [JsonPropertyName("cross")] public double? Cross { get; set; }
    [JsonPropertyName("time")] public double? Time { get; set; }
    [JsonPropertyName("fuel")] public double? Fuel { get; set; }
    [JsonPropertyName("lap")] public int? Lap { get; set; }
    [JsonPropertyName("pos")] public int? Pos { get; set; }
    [JsonPropertyName("cpos")] public int? ClassPos { get; set; }
    [JsonPropertyName("drv")] public int? Driver { get; set; }
    [JsonPropertyName("src")] public string? Src { get; set; }
    [JsonPropertyName("flags")] public string? Flags { get; set; }

    public LapCompletedPayload ToPayload() => new()
    {
        CrossingTime = Dto.D(Cross), LapTime = Dto.D(Time), FuelUsedLiters = Dto.D(Fuel), LapNumber = Lap ?? 0, Position = Pos ?? 0,
        ClassPosition = ClassPos ?? 0, DriverId = Driver ?? -1, Source = EnumName.Parse<LapTimeSource>(Src),
        Flags = EnumName.ParseFlags<LapFlags>(Flags),
    };
}

internal sealed class PitTransitionDto
{
    [JsonPropertyName("pct")] public double? Pct { get; set; }
    [JsonPropertyName("stationary")] public double? Stationary { get; set; }
    [JsonPropertyName("ref")] public double? Ref { get; set; }
    [JsonPropertyName("visit")] public int? Visit { get; set; }
    [JsonPropertyName("lap")] public int? Lap { get; set; }
    [JsonPropertyName("stall")] public string? Stall { get; set; }

    public PitTransitionPayload ToPayload() => new()
    {
        LapDistPct = Dto.D(Pct), StationarySeconds = Dto.D(Stationary), ReferencePassSeconds = Dto.D(Ref), VisitNumber = Visit ?? 0,
        Lap = Lap ?? 0, Stall = EnumName.Parse<StallDetection>(Stall),
    };
}

/// <summary>Names follow the example of 06 §4 (<c>visit entry stall stallLeft exit lane stationary laneLoss kind</c>).</summary>
internal sealed class PitVisitCompletedDto
{
    [JsonPropertyName("visit")] public int? Visit { get; set; }
    [JsonPropertyName("entry")] public double? Entry { get; set; }
    [JsonPropertyName("entryPct")] public double? EntryPct { get; set; }
    [JsonPropertyName("stall")] public double? Stall { get; set; }
    [JsonPropertyName("stallLeft")] public double? StallLeft { get; set; }
    [JsonPropertyName("exit")] public double? Exit { get; set; }
    [JsonPropertyName("exitPct")] public double? ExitPct { get; set; }
    [JsonPropertyName("lane")] public double? Lane { get; set; }
    [JsonPropertyName("stationary")] public double? Stationary { get; set; }
    [JsonPropertyName("ref")] public double? Ref { get; set; }
    [JsonPropertyName("laneLoss")] public double? LaneLoss { get; set; }
    [JsonPropertyName("entryLap")] public int? EntryLap { get; set; }
    [JsonPropertyName("exitLap")] public int? ExitLap { get; set; }
    [JsonPropertyName("kind")] public string? Kind { get; set; }
    [JsonPropertyName("det")] public string? Detection { get; set; }

    public PitVisitCompletedPayload ToPayload() => new()
    {
        EntryTime = Dto.D(Entry), EntryLapPct = Dto.D(EntryPct), StallStart = Dto.D(Stall), StallEnd = Dto.D(StallLeft),
        ExitTime = Dto.D(Exit), ExitLapPct = Dto.D(ExitPct), LaneSeconds = Dto.D(Lane), StationarySeconds = Dto.D(Stationary),
        ReferencePassSeconds = Dto.D(Ref), LaneLossSeconds = Dto.D(LaneLoss), VisitNumber = Visit ?? 0, EntryLap = EntryLap ?? 0,
        ExitLap = ExitLap ?? 0, Kind = EnumName.Parse<VisitKind>(Kind), Stall = EnumName.Parse<StallDetection>(Detection),
    };
}

internal sealed class RefuelObservedDto
{
    [JsonPropertyName("start")] public double? Start { get; set; }
    [JsonPropertyName("end")] public double? End { get; set; }
    [JsonPropertyName("liters")] public double? Liters { get; set; }
    [JsonPropertyName("rate")] public double? Rate { get; set; }
    [JsonPropertyName("visit")] public int? Visit { get; set; }

    public RefuelObservedPayload ToPayload() => new()
    {
        StartTime = Dto.D(Start), EndTime = Dto.D(End), Liters = Dto.D(Liters), RateLps = Dto.D(Rate), VisitNumber = Visit ?? 0,
    };
}

internal sealed class OwnPitServiceDto
{
    [JsonPropertyName("fuel")] public double? Fuel { get; set; }
    [JsonPropertyName("service")] public double? Service { get; set; }
    [JsonPropertyName("repair")] public double? Repair { get; set; }
    [JsonPropertyName("optRepair")] public double? OptRepair { get; set; }
    [JsonPropertyName("visit")] public int? Visit { get; set; }
    [JsonPropertyName("tires")] public int? Tires { get; set; }
    [JsonPropertyName("fastRepairs")] public int? FastRepairs { get; set; }
    [JsonPropertyName("avail")] public string? Available { get; set; }
    [JsonPropertyName("tyres")] public string? Tyres { get; set; }
    [JsonPropertyName("compound")] public sbyte? Compound { get; set; }

    public OwnPitServicePayload ToPayload() => new()
    {
        RequestedFuelLiters = Dto.D(Fuel), ServiceSeconds = Dto.D(Service), RepairSeconds = Dto.D(Repair),
        OptionalRepairSeconds = Dto.D(OptRepair), VisitNumber = Visit ?? 0, TireSetsUsed = Tires ?? -1, FastRepairsUsed = FastRepairs ?? -1,
        Available = EnumName.ParseFlags<ServiceFields>(Available), RequestedTyres = EnumName.ParseFlags<WheelSet>(Tyres),
        RequestedCompound = Compound ?? -1,
    };
}

internal sealed class RaceFlagChangedDto
{
    [JsonPropertyName("old")] public uint? Old { get; set; }
    [JsonPropertyName("new")] public uint? New { get; set; }
    [JsonPropertyName("oldPhase")] public string? OldPhase { get; set; }
    [JsonPropertyName("newPhase")] public string? NewPhase { get; set; }

    public RaceFlagChangedPayload ToPayload() => new()
    {
        OldFlags = Old ?? 0, NewFlags = New ?? 0, OldPhase = EnumName.Parse<RacePhase>(OldPhase), NewPhase = EnumName.Parse<RacePhase>(NewPhase),
    };
}

internal sealed class CarFlagChangedDto
{
    [JsonPropertyName("old")] public uint? Old { get; set; }
    [JsonPropertyName("new")] public uint? New { get; set; }

    public CarFlagChangedPayload ToPayload() => new() { OldFlags = Old ?? 0, NewFlags = New ?? 0 };
}

internal sealed class TelemetryGapDto
{
    [JsonPropertyName("from")] public double? From { get; set; }
    [JsonPropertyName("to")] public double? To { get; set; }
    [JsonPropertyName("dropped")] public ulong? Dropped { get; set; }
    [JsonPropertyName("gen")] public long? Generation { get; set; }
    [JsonPropertyName("fromX")] public uint? FromX { get; set; }
    [JsonPropertyName("toX")] public uint? ToX { get; set; }
    [JsonPropertyName("reason")] public string? Reason { get; set; }

    public TelemetryGapPayload ToPayload() => new()
    {
        FromSessionTime = Dto.D(From), ToSessionTime = Dto.D(To), Dropped = Dropped ?? 0, SourceGeneration = Generation ?? 0,
        FromExtractorSeq = FromX ?? 0, ToExtractorSeq = ToX ?? 0, Reason = EnumName.Parse<GapReason>(Reason),
    };
}

internal sealed class ResultsRowDto
{
    [JsonPropertyName("car")] public int? Car { get; set; }
    [JsonPropertyName("entry")] public int? Entry { get; set; }
    [JsonPropertyName("pos")] public int? Pos { get; set; }
    [JsonPropertyName("cpos")] public int? ClassPos { get; set; }
    [JsonPropertyName("laps")] public int? Laps { get; set; }
    [JsonPropertyName("last")] public double? Last { get; set; }
    [JsonPropertyName("best")] public double? Best { get; set; }
    [JsonPropertyName("out")] public int? Out { get; set; }

    public ResultsRow ToRow() => new()
    {
        CarIdx = Car ?? -1, EntryId = Entry ?? -1, Position = Pos ?? 0, ClassPosition = ClassPos ?? 0, LapsComplete = Laps ?? -1,
        LastLapTime = Dto.D(Last), FastestLapTime = Dto.D(Best), ReasonOutId = Out ?? -1,
    };
}

internal sealed class ResultsSnapshotDto
{
    [JsonPropertyName("siv")] public int? Siv { get; set; }
    [JsonPropertyName("rows")] public ResultsRowDto?[]? Rows { get; set; }

    public ResultsSnapshot ToAttachment()
    {
        var rows = ImmutableArray.CreateBuilder<ResultsRow>(Rows?.Length ?? 0);
        if (Rows is not null)
            foreach (var r in Rows)
                rows.Add((r ?? throw new FormatException("null results row")).ToRow());
        return new ResultsSnapshot(Siv ?? 0, rows.MoveToImmutable());
    }
}

internal sealed class ResultsSnapshotPayloadDto
{
    [JsonPropertyName("siv")] public int? Siv { get; set; }
    [JsonPropertyName("n")] public int? N { get; set; }
    [JsonPropertyName("results")] public ResultsSnapshotDto? Results { get; set; }

    public ResultsSnapshotPayload ToPayload() => new() { SessionInfoVersion = Siv ?? 0, RowCount = N ?? 0 };
}

internal sealed class MarksDto
{
    [JsonPropertyName("kinds")] public string? Kinds { get; set; }
    [JsonPropertyName("wheels")] public string? Wheels { get; set; }
    [JsonPropertyName("two")] public string? Two { get; set; }
    [JsonPropertyName("repair")] public string? Repair { get; set; }

    public ObservationMarks ToMarks() => new()
    {
        Kinds = EnumName.ParseFlags<ObservationKindSet>(Kinds), Wheels = EnumName.ParseFlags<WheelSet>(Wheels),
        TwoTyres = EnumName.Parse<TwoTyrePreset>(Two), Repair = EnumName.Parse<RepairKind>(Repair),
    };
}

internal sealed class ObservationAddedDto
{
    [JsonPropertyName("id")] public Guid? Id { get; set; }
    [JsonPropertyName("created")] public long? Created { get; set; }
    [JsonPropertyName("visit")] public int? Visit { get; set; }
    [JsonPropertyName("marks")] public MarksDto? Marks { get; set; }
    [JsonPropertyName("note")] public string? Note { get; set; }

    public ObservationAddedPayload ToPayload() => new()
    {
        ObservationId = Id ?? Guid.Empty, CreatedUtcTicks = Created ?? 0, VisitNumber = Visit ?? 0, Marks = Marks?.ToMarks() ?? default,
    };
}

internal sealed class ObservationCorrectedDto
{
    [JsonPropertyName("id")] public Guid? Id { get; set; }
    [JsonPropertyName("marks")] public MarksDto? Marks { get; set; }
    [JsonPropertyName("note")] public string? Note { get; set; }

    public ObservationCorrectedPayload ToPayload() => new() { ObservationId = Id ?? Guid.Empty, Marks = Marks?.ToMarks() ?? default };
}

internal sealed class ObservationRefDto
{
    [JsonPropertyName("id")] public Guid? Id { get; set; }

    public ObservationRefPayload ToPayload() => new() { ObservationId = Id ?? Guid.Empty };
}

internal sealed class OwnEntryAssignedDto
{
    [JsonPropertyName("prev")] public int? Previous { get; set; }
    [JsonPropertyName("src")] public string? Src { get; set; }

    public OwnEntryAssignedPayload ToPayload() => new() { PreviousEntryId = Previous ?? -1, Source = EnumName.Parse<OwnEntrySource>(Src) };
}

internal sealed class WatchlistChangedDto
{
    [JsonPropertyName("watched")] public bool? Watched { get; set; }

    public WatchlistChangedPayload ToPayload() => new() { Watched = Watched ?? false };
}

internal sealed class StrategySnapshotRecordedDto
{
    [JsonPropertyName("hash")] public ulong? Hash { get; set; }
    [JsonPropertyName("lap")] public int? Lap { get; set; }

    public StrategySnapshotRecordedPayload ToPayload() => new() { AssumptionsHash = Hash ?? 0, OwnLap = Lap ?? 0 };
}
