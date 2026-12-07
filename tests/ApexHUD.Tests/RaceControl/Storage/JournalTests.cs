using System.Buffers.Binary;
using System.Collections.Immutable;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization.Metadata;
using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.RaceControl.Storage;
using ApexHUD.Tests.Compliance;
using Xunit;

namespace ApexHUD.Tests.RaceControl.Storage;

/// <summary>
/// Test kit of the journal tests (STOR-01). Everything here is independent of the code under test: a bit-by-bit CRC,
/// a hand-written batch walker and batch builder that follow the byte layout of 06 §3 directly, a fake clock, and
/// synthetic events (no real names or ids: ids in the pseudonym ranges 900000000+ / 910000000+, 06 §9.2).
/// Journals are written only into a temporary folder of the test, never into %AppData%.
/// </summary>
internal static class JournalKit
{
    public static readonly Guid Timeline = new("5a17c0de-0000-4000-8000-000000000001");

    /// <summary>CRC-32 IEEE 802.3, bit by bit (no table): the independent oracle of <see cref="Crc32"/>.</summary>
    public static uint ReferenceCrc32(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFF;
        foreach (byte b in data)
        {
            crc ^= b;
            for (int k = 0; k < 8; k++)
                crc = (crc >> 1) ^ (0xEDB88320u & (uint)-(int)(crc & 1));
        }
        return ~crc;
    }

    /// <summary>A 32-byte segment header written by hand from the table of 06 §3.</summary>
    public static byte[] SegmentHeader(uint number, Guid timeline, ushort version = 1, ushort flags = 0)
    {
        var h = new byte[32];
        Encoding.ASCII.GetBytes("AHRCJ").CopyTo(h, 0); // + three zero bytes
        BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(8), version);
        BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(10), flags);
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(12), number);
        timeline.TryWriteBytes(h.AsSpan(16));
        return h;
    }

    /// <summary>A batch written by hand (06 §3). Overrides produce broken batches with an otherwise valid shape.</summary>
    public static byte[] Batch(ulong firstSeq, uint count, string json, byte encoding = 1, uint? lengthOverride = null,
        uint? crcOverride = null, uint magic = 0x464A4352u)
    {
        byte[] js = Encoding.UTF8.GetBytes(json);
        var payload = new byte[13 + js.Length];
        BinaryPrimitives.WriteUInt64LittleEndian(payload, firstSeq);
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(8), count);
        payload[12] = encoding;
        js.CopyTo(payload, 13);
        var b = new byte[12 + payload.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(b, magic);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(4), lengthOverride ?? (uint)payload.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(8), crcOverride ?? ReferenceCrc32(payload));
        payload.CopyTo(b, 12);
        return b;
    }

    public static byte[] Concat(params byte[][] parts) => parts.SelectMany(p => p).ToArray();

    /// <summary>One batch as found by <see cref="WalkBatches"/>.</summary>
    public readonly record struct WalkedBatch(long Offset, uint Length, ulong FirstSeq, uint Count);

    /// <summary>
    /// Walks the batches of a well-formed segment by the byte layout of 06 §3 (test-side parser; CRC checked with
    /// <see cref="ReferenceCrc32"/>). Stops at the first byte that is not a complete valid batch.
    /// </summary>
    public static List<WalkedBatch> WalkBatches(byte[] file)
    {
        var list = new List<WalkedBatch>();
        long at = 32;
        while (at + 12 <= file.Length)
        {
            uint magic = BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan((int)at));
            uint len = BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan((int)at + 4));
            uint crc = BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan((int)at + 8));
            if (magic != 0x464A4352u || len < 13 || at + 12 + len > file.Length) break;
            var payload = file.AsSpan((int)at + 12, (int)len);
            if (ReferenceCrc32(payload) != crc) break;
            list.Add(new WalkedBatch(at, len, BinaryPrimitives.ReadUInt64LittleEndian(payload), BinaryPrimitives.ReadUInt32LittleEndian(payload[8..])));
            at += 12 + len;
        }
        return list;
    }

    /// <summary>Content of a file without keeping it open (FileShare.ReadWrite: the writer may hold it).</summary>
    public static byte[] ReadShared(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var bytes = new byte[fs.Length];
        fs.ReadExactly(bytes);
        return bytes;
    }

    /// <summary>Fingerprint of a file: the reader must leave it exactly as it was.</summary>
    public readonly record struct FileFingerprint(long Length, string Sha256, DateTime LastWriteUtc);

    public static FileFingerprint Fingerprint(string path)
    {
        var fi = new FileInfo(path);
        return new FileFingerprint(fi.Length, Convert.ToHexString(SHA256.HashData(ReadShared(path))), fi.LastWriteTimeUtc);
    }

    // ------------------------------------------------------------------ synthetic events

    public static RaceEvent Flag(long seq, double t, uint id = 0) =>
        RaceEvent.Create(seq, RaceEventKind.RaceFlagChanged, t, 2, -1, -1, ValueOrigin.Measured, EventQuality.None,
            new RaceFlagChangedPayload { OldFlags = id, NewFlags = id + 1, OldPhase = RacePhase.Green, NewPhase = RacePhase.Caution });

    public static RaceEvent Lap(long seq, double t, int entry = 3, int lap = 1) =>
        RaceEvent.Create(seq, RaceEventKind.LapCompleted, t, 2, entry, 5, ValueOrigin.Observed, EventQuality.Interpolated,
            new LapCompletedPayload { CrossingTime = t, LapTime = 105.25, LapNumber = lap, Position = 4, ClassPosition = 2, Source = LapTimeSource.SdkLastLap, Flags = LapFlags.Clean });

    public static readonly Guid ObservationA = new("0b5e0000-0000-4000-8000-00000000000a");

    public static RaceEvent Manual(long seq, double t, string? note = "synthetic note") =>
        RaceEvent.Create(seq, RaceEventKind.ManualObservationAdded, t, 2, 3, -1, ValueOrigin.Manual, EventQuality.None,
            new ObservationAddedPayload
            {
                ObservationId = ObservationA, CreatedUtcTicks = 638_700_000_000_000_000 + seq, VisitNumber = 2,
                Marks = new ObservationMarks { Kinds = ObservationKindSet.JackedUp | ObservationKindSet.FourTyres },
            }, note);

    public static RaceEvent Gap(long seq, double from, double to, GapReason reason = GapReason.ProcessRestart) =>
        RaceEvent.Create(seq, RaceEventKind.TelemetryGapDetected, to, 2, -1, -1, ValueOrigin.Observed, EventQuality.None,
            new TelemetryGapPayload { FromSessionTime = from, ToSessionTime = to, Reason = reason });

    private static readonly DriverIdentity DriverA = new(DriverKey.User(900000001), 900000001, "Driver A \"Quoted\" \\ Ω", "DRA");
    private static readonly DriverIdentity DriverB = new(DriverKey.User(900000002), 900000002, "Driver B", "DRB");

    public static readonly EntryIdentity TeamEntry = new()
    {
        Key = EntryKey.Team(910000001), CarIdx = 7, CarNumber = "07", CarNumberRaw = 7, ClassId = 4029, ClassName = "GT3 Class",
        ClassColorRgb = 0xFFDA59, CarId = 132, CarPath = "synthcar gt3", CarName = "Synthetic GT3", TeamId = 910000001,
        TeamName = "Synthetic Team Юникод", Driver = DriverA, SessionInfoVersion = 3,
    };

    public static readonly EntryIdentity AiEntry = new()
    {
        Key = EntryKey.Slot(12, "012", 4), CarIdx = 12, CarNumber = "012", CarNumberRaw = 12, ClassId = 1, ClassName = "Proto",
        CarId = 7, CarPath = "synthcar proto", CarName = "Synthetic Proto", IsAi = true, SessionInfoVersion = 4,
    };

    public static readonly ResultsSnapshot Results = new(6, ImmutableArray.Create(
        new ResultsRow { CarIdx = 7, EntryId = 0, Position = 1, ClassPosition = 1, LapsComplete = 12, LastLapTime = 105.5, FastestLapTime = 104.25, ReasonOutId = 0 },
        new ResultsRow { CarIdx = 12, Position = 2, ClassPosition = 1, LapsComplete = 11 }));

    /// <summary>One synthetic event of every catalog kind (05 §4.2), with NaN fields, flags, attachments, escapes.</summary>
    public static List<RaceEvent> AllKinds(long firstSeq = 1)
    {
        long s = firstSeq;
        var obs = ObservationA;
        return
        [
            RaceEvent.Create(s++, RaceEventKind.RaceSessionStarted, 0.0, 2, -1, -1, ValueOrigin.Measured, EventQuality.None,
                new SessionStartedPayload { SubSessionId = 123456, TimeTotalSeconds = 86400, TrackId = 111, Session = SessionKind.Race, EndRule = RaceEndRule.Time, IsTeamRace = true },
                new SessionDescriptor { TrackName = "Synthetic Ring", TrackConfig = "GP", SessionTypeName = "Race", DcRuleSet = "Standard" }),
            RaceEvent.Create(s++, RaceEventKind.RaceSessionEnded, 86400.25, 2, -1, -1, ValueOrigin.Measured, EventQuality.None,
                new SessionEndedPayload { SubSessionId = 123456, Reason = SessionEndReason.Checkered }),
            RaceEvent.Create(s++, RaceEventKind.EntryRegistered, 1.5, 2, 0, 7, ValueOrigin.Measured, EventQuality.None,
                new EntryRegisteredPayload { TeamId = 910000001, UserId = 900000001, ClassId = 4029, CarId = 132, SessionInfoVersion = 3, KeyKind = EntryKeyKind.Team },
                TeamEntry),
            RaceEvent.Create(s++, RaceEventKind.EntryIdentityChanged, 2.5, 2, 1, 12, ValueOrigin.Observed, EventQuality.None,
                new EntryIdentityChangedPayload { OldEntryId = 0, NewEntryId = 1, SessionInfoVersion = 4 }, AiEntry),
            RaceEvent.Create(s++, RaceEventKind.DriverChanged, 3600.125, 2, 0, 7, ValueOrigin.Observed, EventQuality.Inferred,
                new DriverChangedPayload { NewUserId = 900000002, OldDriverId = 0, NewDriverId = 1, VisitNumber = 2, SessionInfoVersion = 5, Method = DriverChangeMethod.SessionInfo },
                DriverB),
            RaceEvent.Create(s++, RaceEventKind.LapCompleted, 1234.5678, 2, 0, 7, ValueOrigin.Observed, EventQuality.Interpolated | EventQuality.AfterGap,
                new LapCompletedPayload { CrossingTime = 1234.5678, LapTime = 105.123, LapNumber = 12, Position = 3, ClassPosition = 2, DriverId = 1, Source = LapTimeSource.SdkLastLap, Flags = LapFlags.PitOut | LapFlags.Caution }),
            RaceEvent.Create(s++, RaceEventKind.PitEntered, 1300.0, 2, 0, 7, ValueOrigin.Observed, EventQuality.None,
                new PitTransitionPayload { LapDistPct = 0.93, VisitNumber = 2, Lap = 12 }),
            RaceEvent.Create(s++, RaceEventKind.PitStallReached, 1310.0, 2, 0, 7, ValueOrigin.Observed, EventQuality.None,
                new PitTransitionPayload { LapDistPct = 0.05, VisitNumber = 2, Lap = 13, Stall = StallDetection.StationaryInferred }),
            RaceEvent.Create(s++, RaceEventKind.PitStallLeft, 1337.82, 2, 0, 7, ValueOrigin.Observed, EventQuality.None,
                new PitTransitionPayload { LapDistPct = 0.05, StationarySeconds = 27.82, VisitNumber = 2, Lap = 13, Stall = StallDetection.StationaryInferred }),
            RaceEvent.Create(s++, RaceEventKind.PitExited, 1345.0, 2, 0, 7, ValueOrigin.Observed, EventQuality.None,
                new PitTransitionPayload { LapDistPct = 0.12, ReferencePassSeconds = 7.3, VisitNumber = 2, Lap = 13 }),
            RaceEvent.Create(s++, RaceEventKind.PitVisitCompleted, 1345.0, 2, 0, 7, ValueOrigin.Observed, EventQuality.Partial,
                new PitVisitCompletedPayload
                {
                    EntryTime = 1300.0, EntryLapPct = 0.93, StallStart = 1310.0, StallEnd = 1337.82, ExitTime = 1345.0, LaneSeconds = 45.0,
                    StationarySeconds = 27.82, ReferencePassSeconds = 8.1, LaneLossSeconds = 36.9, VisitNumber = 2, EntryLap = 12, ExitLap = 13,
                    Kind = VisitKind.Stop, Stall = StallDetection.StationaryInferred,
                }),
            RaceEvent.Create(s++, RaceEventKind.RefuelObserved, 1336.0, 2, 0, 7, ValueOrigin.Measured, EventQuality.None,
                new RefuelObservedPayload { StartTime = 1312.0, EndTime = 1336.0, Liters = 72.5, RateLps = 3.02, VisitNumber = 2 }),
            RaceEvent.Create(s++, RaceEventKind.OwnPitServiceObserved, 1337.0, 2, 0, 7, ValueOrigin.Measured, EventQuality.None,
                new OwnPitServicePayload { RequestedFuelLiters = 72.5, ServiceSeconds = 26.0, VisitNumber = 2, Available = ServiceFields.RequestedFuel | ServiceFields.ServiceTime, RequestedTyres = WheelSet.FrontLeft | WheelSet.RearRight, RequestedCompound = 1 }),
            RaceEvent.Create(s++, RaceEventKind.RaceFlagChanged, 2000.0, 2, -1, -1, ValueOrigin.Measured, EventQuality.None,
                new RaceFlagChangedPayload { OldFlags = 0x4, NewFlags = 0x4000, OldPhase = RacePhase.Green, NewPhase = RacePhase.Caution }),
            RaceEvent.Create(s++, RaceEventKind.CarFlagChanged, 2001.0, 2, 0, 7, ValueOrigin.Measured, EventQuality.None,
                new CarFlagChangedPayload { OldFlags = 0x10000, NewFlags = 0 }),
            RaceEvent.Create(s++, RaceEventKind.TelemetryGapDetected, 29100.5, 2, -1, -1, ValueOrigin.Observed, EventQuality.None,
                new TelemetryGapPayload { FromSessionTime = 100.5, ToSessionTime = 29100.5, Dropped = ulong.MaxValue, SourceGeneration = 3, FromExtractorSeq = 10, ToExtractorSeq = uint.MaxValue, Reason = GapReason.ProcessRestart }),
            RaceEvent.Create(s++, RaceEventKind.ResultsSnapshotObserved, 29200.0, 2, -1, -1, ValueOrigin.Measured, EventQuality.Backfilled,
                new ResultsSnapshotPayload { SessionInfoVersion = 6, RowCount = 2 }, Results),
            RaceEvent.Create(s++, RaceEventKind.ManualObservationAdded, 1340.0, 2, 0, -1, ValueOrigin.Manual, EventQuality.None,
                new ObservationAddedPayload
                {
                    ObservationId = obs, CreatedUtcTicks = 638_700_000_000_000_000, VisitNumber = 2,
                    Marks = new ObservationMarks { Kinds = ObservationKindSet.JackedUp | ObservationKindSet.TwoTyres | ObservationKindSet.RepairSeen, TwoTyres = TwoTyrePreset.Left, Repair = RepairKind.Quick },
                }, "line 1\nline 2 \"quoted\" \\ tab\t Ω"),
            RaceEvent.Create(s++, RaceEventKind.ManualObservationCorrected, 1341.0, 2, 0, -1, ValueOrigin.Manual, EventQuality.None,
                new ObservationCorrectedPayload { ObservationId = obs, Marks = new ObservationMarks { Kinds = ObservationKindSet.Wheels, Wheels = WheelSet.FrontLeft | WheelSet.RearRight } }),
            RaceEvent.Create(s++, RaceEventKind.ManualObservationRetracted, 1342.0, 2, 0, -1, ValueOrigin.Manual, EventQuality.None,
                new ObservationRefPayload { ObservationId = obs }),
            RaceEvent.Create(s++, RaceEventKind.ManualObservationReinstated, 1343.0, 2, 0, -1, ValueOrigin.Manual, EventQuality.None,
                new ObservationRefPayload { ObservationId = obs }),
            RaceEvent.Create(s++, RaceEventKind.OwnEntryAssigned, 5.0, 2, 0, -1, ValueOrigin.UserAssumption, EventQuality.None,
                new OwnEntryAssignedPayload { PreviousEntryId = -1, Source = OwnEntrySource.User }),
            RaceEvent.Create(s++, RaceEventKind.WatchlistChanged, 6.0, 2, 1, -1, ValueOrigin.UserAssumption, EventQuality.None,
                new WatchlistChangedPayload { Watched = true }),
            RaceEvent.Create(s++, RaceEventKind.StrategySnapshotRecorded, 3000.0, 2, -1, -1, ValueOrigin.Predicted, EventQuality.None,
                new StrategySnapshotRecordedPayload { AssumptionsHash = 0xDEADBEEFCAFEF00DUL, OwnLap = 12 }),
        ];
    }

    // ------------------------------------------------------------------ comparison

    private static readonly Dictionary<Type, Func<RaceEvent, RaceEvent, bool>> PayloadEq = new()
    {
        [typeof(SessionStartedPayload)] = Eq<SessionStartedPayload>,
        [typeof(SessionEndedPayload)] = Eq<SessionEndedPayload>,
        [typeof(EntryRegisteredPayload)] = Eq<EntryRegisteredPayload>,
        [typeof(EntryIdentityChangedPayload)] = Eq<EntryIdentityChangedPayload>,
        [typeof(DriverChangedPayload)] = Eq<DriverChangedPayload>,
        [typeof(LapCompletedPayload)] = Eq<LapCompletedPayload>,
        [typeof(PitTransitionPayload)] = Eq<PitTransitionPayload>,
        [typeof(PitVisitCompletedPayload)] = Eq<PitVisitCompletedPayload>,
        [typeof(RefuelObservedPayload)] = Eq<RefuelObservedPayload>,
        [typeof(OwnPitServicePayload)] = Eq<OwnPitServicePayload>,
        [typeof(RaceFlagChangedPayload)] = Eq<RaceFlagChangedPayload>,
        [typeof(CarFlagChangedPayload)] = Eq<CarFlagChangedPayload>,
        [typeof(TelemetryGapPayload)] = Eq<TelemetryGapPayload>,
        [typeof(ResultsSnapshotPayload)] = Eq<ResultsSnapshotPayload>,
        [typeof(ObservationAddedPayload)] = Eq<ObservationAddedPayload>,
        [typeof(ObservationCorrectedPayload)] = Eq<ObservationCorrectedPayload>,
        [typeof(ObservationRefPayload)] = Eq<ObservationRefPayload>,
        [typeof(OwnEntryAssignedPayload)] = Eq<OwnEntryAssignedPayload>,
        [typeof(WatchlistChangedPayload)] = Eq<WatchlistChangedPayload>,
        [typeof(StrategySnapshotRecordedPayload)] = Eq<StrategySnapshotRecordedPayload>,
    };

    private static bool Eq<T>(RaceEvent a, RaceEvent b) where T : unmanaged
        => EqualityComparer<T>.Default.Equals(a.PayloadAs<T>(), b.PayloadAs<T>());

    /// <summary>Equal as stored in the journal: header (ExtractorSeq is transport only → 0), payload, attachment.</summary>
    public static void AssertSame(RaceEvent expected, RaceEvent actual)
    {
        Assert.Equal(expected.Header with { ExtractorSeq = 0 }, actual.Header);
        Assert.True(PayloadEq[RaceEventCatalog.PayloadTypeOf(expected.Kind)](expected, actual), "payload differs: " + expected.Kind);
        if (expected.Attachment is ResultsSnapshot rs)
        {
            var other = Assert.IsType<ResultsSnapshot>(actual.Attachment);
            Assert.Equal(rs.SessionInfoVersion, other.SessionInfoVersion);
            Assert.Equal(rs.Rows.ToArray(), other.Rows.ToArray());
        }
        else
        {
            Assert.Equal(expected.Attachment, actual.Attachment);
        }
    }
}

/// <summary>A temporary timeline folder of one test; deleted afterwards. Never under %AppData%.</summary>
internal sealed class TempLine : IDisposable
{
    public static readonly string Root = Path.Combine(Path.GetTempPath(), "ApexHUD.Tests", $"journal-{Environment.ProcessId}");

    public TempLine()
    {
        Dir = Path.Combine(Root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Dir);
    }

    public string Dir { get; }

    public string Segment(uint n) => Path.Combine(Dir, JournalFormat.SegmentFileName(n));

    public void Dispose()
    {
        try { Directory.Delete(Dir, recursive: true); }
        catch (IOException) { /* a file still open by a failed test: the temp folder is left for the OS */ }
        catch (UnauthorizedAccessException) { }
    }
}

/// <summary>Monotonic fake clock for the batching timer.</summary>
internal sealed class FakeTime : TimeProvider
{
    private long _ticks = 1_000_000;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => _ticks;
    public void Advance(TimeSpan d) => _ticks += d.Ticks;
}

/// <summary>Segment file whose writes or flushes fail on demand (disk full, access denied, IO error).</summary>
internal sealed class FailingFile : IJournalFile
{
    private readonly MemoryStream _data = new();
    public Exception? FailWrite { get; set; }
    public Exception? FailFlush { get; set; }
    public int Flushes { get; private set; }
    public long Length => _data.Length;
    public void Write(ReadOnlySpan<byte> bytes)
    {
        if (FailWrite is not null) throw FailWrite;
        _data.Write(bytes);
    }
    public void FlushToDisk()
    {
        if (FailFlush is not null) throw FailFlush;
        Flushes++;
    }
    public void Dispose() { }
}

/// <summary>
/// In-memory segment file that lets a test look at the writer at the moment <c>Flush(true)</c> runs (DL-025): the hook
/// runs first, then the flush fails on demand. Records the file length after each write.
/// </summary>
internal sealed class ProbeFile : IJournalFile
{
    private long _length;
    public Exception? FailFlush { get; set; }
    public Action? OnFlush { get; set; }
    public List<long> LengthAfterWrite { get; } = new();
    public long Length => _length;
    public void Write(ReadOnlySpan<byte> bytes)
    {
        _length += bytes.Length;
        LengthAfterWrite.Add(_length);
    }
    public void FlushToDisk()
    {
        OnFlush?.Invoke();
        if (FailFlush is not null) throw FailFlush;
    }
    public void Dispose() { }
}

/// <summary>
/// STOR-01: journal writer, codec and multi-segment reading (06 §3, §4, §7, §8.2 p.5, §14.2, §14.4). T-STOR-01 (format),
/// AC-M-20 (durability, restart). Oracles (12 §3): (а) literals of 06 §3, §4, §7 (the example event of 06 §4, 256 events,
/// 1 s, 6 h); (в) invariants — continuity of <c>Seq</c>, write = read, file sizes observed on disk; a hand-written
/// batch walker (<see cref="JournalKit.WalkBatches"/>) instead of the reader where the batch structure is checked.
/// </summary>
public class JournalTests
{
    private static JournalWriterOptions Opts(FakeTime? time = null) => new() { Time = time ?? new FakeTime() };

    // ================================================================ codec (06 §4)

    [Fact]
    public void Every_catalog_kind_round_trips()
    {
        var all = JournalKit.AllKinds();
        Assert.Equal(RaceEventCatalog.All.OrderBy(k => k), all.Select(e => e.Kind).OrderBy(k => k)); // covers 05 §4.2
        foreach (var e in all)
        {
            byte[] json = EventCodec.Encode(e);
            Assert.Equal(EventDecodeStatus.Ok, EventCodec.Decode(json, e.Seq, out var back, out _));
            JournalKit.AssertSame(e, back);
        }
    }

    [Fact]
    public void Example_event_of_06_4_decodes_to_its_literals()
    {
        // 06 §4, the example as printed (line break removed).
        const string json = "{\"s\":48213,\"k\":\"PitVisitCompleted\",\"v\":1,\"t\":51234.62,\"sn\":2,\"e\":17,\"c\":23,\"o\":\"Observed\","
            + "\"p\":{\"visit\":19,\"entry\":51190.40,\"stall\":51203.88,\"stallLeft\":51231.70,\"exit\":51234.62,"
            + "\"lane\":44.22,\"stationary\":27.82,\"laneLoss\":36.9,\"kind\":\"Stop\"}}";
        Assert.Equal(EventDecodeStatus.Ok, EventCodec.Decode(Encoding.UTF8.GetBytes(json), null, out var e, out _));
        Assert.Equal(48213, e.Seq);
        Assert.Equal(RaceEventKind.PitVisitCompleted, e.Kind);
        Assert.Equal(1, e.Header.SchemaVersion);
        Assert.Equal(51234.62, e.Header.SessionTime);
        Assert.Equal(2, e.Header.SessionNum);
        Assert.Equal(17, e.Header.EntryId);
        Assert.Equal(23, e.Header.CarIdx);
        Assert.Equal(ValueOrigin.Observed, e.Header.Origin);
        Assert.Equal(EventQuality.None, e.Header.Quality); // no "q" = empty (06 §4)
        var p = e.PayloadAs<PitVisitCompletedPayload>();
        Assert.Equal(19, p.VisitNumber);
        Assert.Equal(51190.40, p.EntryTime);
        Assert.Equal(51203.88, p.StallStart);
        Assert.Equal(51231.70, p.StallEnd);
        Assert.Equal(51234.62, p.ExitTime);
        Assert.Equal(44.22, p.LaneSeconds);
        Assert.Equal(27.82, p.StationarySeconds);
        Assert.Equal(36.9, p.LaneLossSeconds);
        Assert.Equal(VisitKind.Stop, p.Kind);
        // Fields absent from the example take the contract defaults (06 §4).
        Assert.True(double.IsNaN(p.EntryLapPct));
        Assert.True(double.IsNaN(p.ReferencePassSeconds));
        Assert.Equal(0, p.EntryLap);
        Assert.Equal(StallDetection.Unknown, p.Stall);
    }

    [Fact]
    public void Envelope_uses_the_short_names_of_06_4()
    {
        var e = RaceEvent.Create(48213, RaceEventKind.PitVisitCompleted, 51234.62, 2, 17, 23, ValueOrigin.Observed, EventQuality.None,
            new PitVisitCompletedPayload { VisitNumber = 19, EntryTime = 51190.40, StallStart = 51203.88, StallEnd = 51231.70, ExitTime = 51234.62,
                LaneSeconds = 44.22, StationarySeconds = 27.82, LaneLossSeconds = 36.9, Kind = VisitKind.Stop }, extractorSeq: 777);
        string json = Encoding.UTF8.GetString(EventCodec.Encode(e));
        Assert.StartsWith("{\"s\":48213,\"k\":\"PitVisitCompleted\",\"v\":1,\"t\":51234.62,\"sn\":2,\"e\":17,\"c\":23,\"o\":\"Observed\",\"p\":{", json);
        foreach (string part in new[] { "\"visit\":19", "\"entry\":51190.4", "\"stall\":51203.88", "\"stallLeft\":51231.7", "\"exit\":51234.62",
                     "\"lane\":44.22", "\"stationary\":27.82", "\"laneLoss\":36.9", "\"kind\":\"Stop\"" })
            Assert.Contains(part, json);
        Assert.DoesNotContain("\"q\"", json);      // empty quality is omitted
        Assert.DoesNotContain("entryPct", json);   // NaN is omitted, never written as a number
        Assert.DoesNotContain("NaN", json);
        Assert.DoesNotContain("777", json);        // ExtractorSeq is transport only (05 §7.2)
    }

    [Fact]
    public void Missing_entry_and_car_mean_minus_one_and_quality_is_an_array_of_names()
    {
        string json = Encoding.UTF8.GetString(EventCodec.Encode(JournalKit.Flag(5, 10.0)));
        Assert.DoesNotContain("\"e\":", json);
        Assert.DoesNotContain("\"c\":", json);
        var lap = RaceEvent.Create(6, RaceEventKind.LapCompleted, 11.0, 2, 3, 5, ValueOrigin.Observed, EventQuality.Interpolated | EventQuality.Backfilled,
            new LapCompletedPayload { LapNumber = 2 });
        Assert.Contains("\"q\":[\"Interpolated\",\"Backfilled\"]", Encoding.UTF8.GetString(EventCodec.Encode(lap)));
    }

    [Fact]
    public void Infinite_payload_values_survive_as_named_literals()
    {
        var e = RaceEvent.Create(1, RaceEventKind.LapCompleted, 10.0, 0, 1, 2, ValueOrigin.Observed, EventQuality.None,
            new LapCompletedPayload { LapTime = double.PositiveInfinity, CrossingTime = double.NegativeInfinity, LapNumber = 1 });
        Assert.Equal(EventDecodeStatus.Ok, EventCodec.Decode(EventCodec.Encode(e), 1, out var back, out _));
        JournalKit.AssertSame(e, back);
    }

    [Fact]
    public void Undefined_enum_values_are_refused_before_anything_is_written()
    {
        var bad = RaceEvent.Create(1, RaceEventKind.PitVisitCompleted, 10.0, 0, 1, 2, ValueOrigin.Observed, EventQuality.None,
            new PitVisitCompletedPayload { Kind = (VisitKind)99 });
        Assert.Throws<ArgumentException>(() => EventCodec.Encode(bad));
        var badFlags = RaceEvent.Create(1, RaceEventKind.LapCompleted, 10.0, 0, 1, 2, ValueOrigin.Observed, EventQuality.None,
            new LapCompletedPayload { Flags = (LapFlags)0x8000 });
        Assert.Throws<ArgumentException>(() => EventCodec.Encode(badFlags));
        var badOrigin = RaceEvent.Create(1, RaceEventKind.RaceFlagChanged, 10.0, 0, -1, -1, (ValueOrigin)200, EventQuality.None, new RaceFlagChangedPayload());
        Assert.Throws<ArgumentException>(() => EventCodec.Encode(badOrigin));

        using var line = new TempLine();
        using var w = JournalWriter.CreateNew(line.Dir, JournalKit.Timeline, Opts());
        Assert.Throws<ArgumentException>(() => w.Append(bad));
        Assert.Equal(1, w.NextSeq); // nothing consumed
        Assert.Equal(0, w.PendingCount);
    }

    [Fact]
    public void Json_is_source_generated_and_strict()
    {
        var options = RaceJournalJsonContext.Default.Options;
        Assert.IsType<RaceJournalJsonContext>(options.TypeInfoResolver); // no reflection resolver in the chain
        Assert.False(options.AllowDuplicateProperties);
        Assert.NotNull(RaceJournalJsonContext.Default.GetTypeInfo(typeof(JournalEventDto)) as JsonTypeInfo<JournalEventDto>);

        string dup = "{\"s\":1,\"s\":2,\"k\":\"RaceFlagChanged\",\"v\":1,\"t\":1.0,\"o\":\"Measured\",\"p\":{}}";
        Assert.Equal(EventDecodeStatus.Invalid, EventCodec.Decode(Encoding.UTF8.GetBytes(dup), null, out _, out _));
    }

    // ================================================================ batching and durability (06 §7, §14.2)

    [Fact]
    public void Automatic_events_wait_for_256()
    {
        using var line = new TempLine();
        var time = new FakeTime();
        using var w = JournalWriter.CreateNew(line.Dir, JournalKit.Timeline, Opts(time));
        for (int i = 1; i <= 255; i++)
        {
            var r = w.Append(JournalKit.Flag(i, i * 0.001));
            Assert.False(r.HasDurable);
            Assert.False(r.HasFailed);
        }
        Assert.Equal(255, w.PendingCount);
        Assert.Equal(32, new FileInfo(line.Segment(1)).Length); // header only: nothing written yet
        Assert.Equal(0, w.LastDurableSeq);

        var last = w.Append(JournalKit.Flag(256, 0.256));
        Assert.Equal(new JournalWriteResult(1, 256, 0, 0, JournalFailure.None), last);
        Assert.Equal(256, w.LastDurableSeq);
        var batches = JournalKit.WalkBatches(JournalKit.ReadShared(line.Segment(1)));
        Assert.Equal(new[] { (1UL, 256U) }, batches.Select(b => (b.FirstSeq, b.Count)));
    }

    [Fact]
    public void Automatic_events_are_flushed_one_second_after_the_oldest()
    {
        using var line = new TempLine();
        var time = new FakeTime();
        using var w = JournalWriter.CreateNew(line.Dir, JournalKit.Timeline, Opts(time));
        w.Append(JournalKit.Flag(1, 1.0));
        time.Advance(TimeSpan.FromMilliseconds(400));
        w.Append(JournalKit.Flag(2, 1.4));
        time.Advance(TimeSpan.FromMilliseconds(599));
        Assert.Equal(JournalWriteResult.Nothing, w.Tick()); // 0.999 s
        time.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(new JournalWriteResult(1, 2, 0, 0, JournalFailure.None), w.Tick()); // 1.000 s
        Assert.Equal(JournalWriteResult.Nothing, w.Tick()); // nothing pending

        // A due batch is also written by the next Append.
        w.Append(JournalKit.Flag(3, 3.0));
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(new JournalWriteResult(3, 4, 0, 0, JournalFailure.None), w.Append(JournalKit.Flag(4, 4.0)));
    }

    [Fact]
    public void Manual_marks_get_their_own_batch_and_an_immediate_flush()
    {
        using var line = new TempLine();
        using var w = JournalWriter.CreateNew(line.Dir, JournalKit.Timeline, Opts());
        w.Append(JournalKit.Flag(1, 1.0));
        w.Append(JournalKit.Lap(2, 2.0));
        var r = w.Append(JournalKit.Manual(3, 3.0));
        Assert.Equal(new JournalWriteResult(1, 3, 0, 0, JournalFailure.None), r); // the mark and everything before it
        Assert.True(r.IsDurable(3));
        var r2 = w.Append(JournalKit.Manual(4, 4.0));
        Assert.Equal(new JournalWriteResult(4, 4, 0, 0, JournalFailure.None), r2);

        var batches = JournalKit.WalkBatches(JournalKit.ReadShared(line.Segment(1)));
        Assert.Equal(new[] { (1UL, 2U), (3UL, 1U), (4UL, 1U) }, batches.Select(b => (b.FirstSeq, b.Count)));
    }

    [Fact]
    public void Every_user_input_kind_is_flushed_at_once()
    {
        using var line = new TempLine();
        using var w = JournalWriter.CreateNew(line.Dir, JournalKit.Timeline, Opts());
        long seq = 1;
        foreach (var e in JournalKit.AllKinds(1))
        {
            var r = w.Append(e);
            Assert.Equal(seq++, e.Seq);
            if (RaceEventCatalog.IsUserInput(e.Kind)) Assert.True(r.IsDurable(e.Seq), e.Kind + " must be durable at once (06 §7)");
        }
        w.Flush();
        var read = JournalReader.ReadLine(line.Dir, JournalKit.Timeline);
        Assert.Equal(JournalStopReason.None, read.StopReason);
        var all = JournalKit.AllKinds(1);
        Assert.Equal(all.Count, read.Events.Count);
        for (int i = 0; i < all.Count; i++) JournalKit.AssertSame(all[i], read.Events[i]);
    }

    [Fact]
    public void Seq_must_continue_without_holes()
    {
        using var line = new TempLine();
        using var w = JournalWriter.CreateNew(line.Dir, JournalKit.Timeline, Opts());
        Assert.Throws<ArgumentException>(() => w.Append(JournalKit.Flag(2, 1.0)));
        w.Append(JournalKit.Flag(1, 1.0));
        Assert.Throws<ArgumentException>(() => w.Append(JournalKit.Flag(1, 1.0)));
        Assert.Throws<ArgumentException>(() => w.Append(JournalKit.Flag(3, 1.0)));
        Assert.Equal(2, w.NextSeq);
    }

    [Fact]
    public void Dispose_flushes_what_is_pending()
    {
        using var line = new TempLine();
        using (var w = JournalWriter.CreateNew(line.Dir, JournalKit.Timeline, Opts()))
        {
            for (int i = 1; i <= 5; i++) w.Append(JournalKit.Lap(i, i, lap: i));
        }
        var read = JournalReader.ReadLine(line.Dir);
        Assert.Equal(new long[] { 1, 2, 3, 4, 5 }, read.Events.Select(e => e.Seq));
        Assert.Equal(JournalKit.Timeline, read.TimelineId);
    }

    [Fact]
    public void Large_pending_sets_are_cut_into_batches_of_at_most_1_MiB()
    {
        using var line = new TempLine();
        using var w = JournalWriter.CreateNew(line.Dir, JournalKit.Timeline, Opts() with { AutoBatchEvents = 65_536 });
        // 64 synthetic result rows per snapshot (≈ 6 KB of JSON); 300 snapshots ≈ 2 MB pending: more than one batch.
        var rows = Enumerable.Range(0, 64).Select(i => new ResultsRow
        {
            CarIdx = i, EntryId = i, Position = i + 1, ClassPosition = i + 1, LapsComplete = 500 + i, LastLapTime = 105.123456 + i, FastestLapTime = 104.654321 + i,
        }).ToImmutableArray();
        const int n = 300;
        for (long s = 1; s <= n; s++)
            w.Append(RaceEvent.Create(s, RaceEventKind.ResultsSnapshotObserved, s, 0, -1, -1, ValueOrigin.Measured, EventQuality.None,
                new ResultsSnapshotPayload { SessionInfoVersion = (int)s, RowCount = 64 }, new ResultsSnapshot((int)s, rows)));
        Assert.Equal(n, w.PendingCount);
        Assert.Equal(new JournalWriteResult(1, n, 0, 0, JournalFailure.None), w.Flush());
        var bytes = JournalKit.ReadShared(line.Segment(1));
        var batches = JournalKit.WalkBatches(bytes);
        Assert.True(batches.Count >= 2);
        Assert.All(batches, b => Assert.InRange(b.Length, 13u, (uint)(1 << 20)));
        Assert.Equal(bytes.Length, batches[^1].Offset + 12 + batches[^1].Length); // the whole file is valid batches
        Assert.Equal(n, batches.Sum(b => (long)b.Count));
        for (int i = 1; i < batches.Count; i++) Assert.Equal(batches[i - 1].FirstSeq + batches[i - 1].Count, batches[i].FirstSeq);
        var read = JournalReader.ReadLine(line.Dir);
        Assert.Equal(n, read.LastSeq);
        Assert.Equal(rows.ToArray(), read.Events[^1].AttachmentAs<ResultsSnapshot>()!.Rows.ToArray());
    }

    // ================================================================ failures (06 §14.3)

    [Fact]
    public void A_failed_write_reports_the_events_failed_and_stops()
    {
        using var line = new TempLine();
        var file = new FailingFile();
        var opts = Opts() with { OpenFile = _ => file };
        using var w = JournalWriter.CreateNew(line.Dir, JournalKit.Timeline, opts);
        Assert.Equal(new JournalWriteResult(1, 1, 0, 0, JournalFailure.None), w.Append(JournalKit.Manual(1, 1.0)));

        w.Append(JournalKit.Flag(2, 2.0));
        file.FailWrite = new IOException("synthetic disk full", unchecked((int)0x80070070)); // ERROR_DISK_FULL
        var r = w.Append(JournalKit.Manual(3, 3.0));
        Assert.Equal(new JournalWriteResult(0, 0, 2, 3, JournalFailure.DiskFull), r);
        Assert.Equal(JournalWriterState.Stopped, w.State);
        Assert.Equal(JournalFailure.DiskFull, w.Failure);
        Assert.Equal(1, w.LastDurableSeq);
        Assert.Equal(MemoryOnlyReason.DiskFull, JournalWriteResult.ToMemoryOnlyReason(w.Failure));

        // Later events fail at once, without IO, and still advance Seq.
        Assert.Equal(new JournalWriteResult(0, 0, 4, 4, JournalFailure.DiskFull), w.Append(JournalKit.Flag(4, 4.0)));
        Assert.Equal(5, w.NextSeq);
    }

    [Fact]
    public void A_failed_flush_is_not_durable()
    {
        using var line = new TempLine();
        var file = new FailingFile { FailFlush = new UnauthorizedAccessException("synthetic") };
        using var w = JournalWriter.CreateNew(line.Dir, JournalKit.Timeline, Opts() with { OpenFile = _ => file });
        var r = w.Append(JournalKit.Manual(1, 1.0));
        Assert.Equal(new JournalWriteResult(0, 0, 1, 1, JournalFailure.AccessDenied), r);
        Assert.False(r.IsDurable(1));
        Assert.Equal(MemoryOnlyReason.AccessDenied, JournalWriteResult.ToMemoryOnlyReason(JournalFailure.AccessDenied));
        Assert.Equal(MemoryOnlyReason.IoError, JournalWriteResult.ToMemoryOnlyReason(JournalWriter.Classify(new IOException("x"))));
    }

    // ================================================================ LastDurableSeq follows a successful Flush(true) (06 §14.2, DL-025)

    [Theory]
    [InlineData("user input")]
    [InlineData("256 events")]
    [InlineData("1 s tick")]
    [InlineData("Flush")]
    [InlineData("Dispose")]
    public void LastDurableSeq_does_not_grow_when_the_flush_fails(string trigger)
    {
        // 06 §14.2: an event is Durable only after Flush(true) of its batch returned. Seq 1 is durable; the next
        // batch is handed to the file but its flush fails, so LastDurableSeq stays 1 whatever wrote the batch.
        using var line = new TempLine();
        var time = new FakeTime();
        var file = new ProbeFile();
        var w = JournalWriter.CreateNew(line.Dir, JournalKit.Timeline, Opts(time) with { OpenFile = _ => file });
        try
        {
            Assert.Equal(new JournalWriteResult(1, 1, 0, 0, JournalFailure.None), w.Append(JournalKit.Manual(1, 1.0)));
            Assert.Equal(1, w.LastDurableSeq);

            JournalWriteResult r;
            switch (trigger)
            {
                case "user input":
                    w.Append(JournalKit.Flag(2, 2.0));
                    w.Append(JournalKit.Flag(3, 3.0));
                    file.FailFlush = new IOException("synthetic flush failure");
                    r = w.Append(JournalKit.Manual(4, 4.0));
                    Assert.Equal(new JournalWriteResult(0, 0, 2, 4, JournalFailure.IoError), r);
                    break;
                case "256 events":
                    for (int s = 2; s <= 256; s++) Assert.Equal(JournalWriteResult.Nothing, w.Append(JournalKit.Flag(s, s * 0.001)));
                    file.FailFlush = new IOException("synthetic flush failure");
                    r = w.Append(JournalKit.Flag(257, 0.257)); // the 256th pending automatic event (06 §7)
                    Assert.Equal(new JournalWriteResult(0, 0, 2, 257, JournalFailure.IoError), r);
                    break;
                case "1 s tick":
                    w.Append(JournalKit.Flag(2, 2.0));
                    w.Append(JournalKit.Flag(3, 3.0));
                    file.FailFlush = new IOException("synthetic flush failure");
                    time.Advance(TimeSpan.FromSeconds(1));
                    r = w.Tick();
                    Assert.Equal(new JournalWriteResult(0, 0, 2, 3, JournalFailure.IoError), r);
                    break;
                case "Flush":
                    w.Append(JournalKit.Flag(2, 2.0));
                    w.Append(JournalKit.Flag(3, 3.0));
                    file.FailFlush = new IOException("synthetic flush failure");
                    r = w.Flush();
                    Assert.Equal(new JournalWriteResult(0, 0, 2, 3, JournalFailure.IoError), r);
                    break;
                case "Dispose":
                    w.Append(JournalKit.Flag(2, 2.0));
                    w.Append(JournalKit.Flag(3, 3.0));
                    file.FailFlush = new IOException("synthetic flush failure");
                    w.Dispose();
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(trigger));
            }
            Assert.Equal(1, w.LastDurableSeq);
            Assert.NotEqual(JournalWriterState.Open, w.State);
        }
        finally
        {
            w.Dispose();
        }
    }

    [Fact]
    public void LastDurableSeq_is_the_old_value_while_the_flush_runs()
    {
        // While Flush(true) of a batch is running, none of its events is durable yet (06 §14.2): the writer must show
        // the value of before the call. Each call below ends with exactly one flush.
        using var line = new TempLine();
        var time = new FakeTime();
        var file = new ProbeFile();
        JournalWriter? w = null;
        var seenAtFlush = new List<long>();
        file.OnFlush = () => seenAtFlush.Add(w!.LastDurableSeq);
        w = JournalWriter.CreateNew(line.Dir, JournalKit.Timeline, Opts(time) with { OpenFile = _ => file });
        var after = new List<long>();

        w.Append(JournalKit.Manual(1, 1.0));                                // user input
        after.Add(w.LastDurableSeq);
        for (int s = 2; s <= 257; s++) w.Append(JournalKit.Flag(s, s * 0.001)); // 256 automatic events
        after.Add(w.LastDurableSeq);
        w.Append(JournalKit.Flag(258, 1.0));
        time.Advance(TimeSpan.FromSeconds(1));
        w.Tick();                                                             // 1 s
        after.Add(w.LastDurableSeq);
        w.Append(JournalKit.Flag(259, 2.0));
        w.Flush();                                                            // Flush
        after.Add(w.LastDurableSeq);
        w.Append(JournalKit.Flag(260, 3.0));
        w.Append(JournalKit.Manual(261, 3.0));                                // pending automatic + user input
        after.Add(w.LastDurableSeq);
        w.Dispose();

        Assert.Equal(new long[] { 0, 1, 257, 258, 259 }, seenAtFlush);
        Assert.Equal(new long[] { 1, 257, 258, 259, 261 }, after);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LastDurableSeq_at_the_size_limit_grows_only_after_the_flush(bool flushFails)
    {
        // 06 §14.3: at the 2 GiB limit what was written in the call is flushed and reported durable, the rest fails.
        // The limit is set so that in the call of Manual(6) the automatic batch of Flag(5) still fits and the batch of
        // Manual(6) does not. Batch sizes are measured on an unlimited line with the same events (setup only).
        RaceEvent[] events =
        [
            JournalKit.Flag(1, 1.0), JournalKit.Manual(2, 2.0),
            JournalKit.Flag(3, 3.0), JournalKit.Manual(4, 4.0),
            JournalKit.Flag(5, 5.0), JournalKit.Manual(6, 6.0),
        ];
        long limit;
        using (var probeLine = new TempLine())
        {
            var probe = new ProbeFile();
            using (var p = JournalWriter.CreateNew(probeLine.Dir, JournalKit.Timeline, Opts() with { OpenFile = _ => probe }))
                foreach (var e in events) p.Append(e);
            Assert.Equal(7, probe.LengthAfterWrite.Count); // segment header + six batches of one event
            limit = probe.LengthAfterWrite[5];             // the line ends right after the batch of Flag(5)
        }

        using var line = new TempLine();
        var file = new ProbeFile();
        JournalWriter? w = null;
        var seenAtFlush = new List<long>();
        file.OnFlush = () => seenAtFlush.Add(w!.LastDurableSeq);
        w = JournalWriter.CreateNew(line.Dir, JournalKit.Timeline, Opts() with { OpenFile = _ => file, MaxLineBytes = limit });
        try
        {
            for (int i = 0; i < 5; i++) w.Append(events[i]);
            Assert.Equal(4, w.LastDurableSeq);
            Assert.Equal(1, w.PendingCount);
            seenAtFlush.Clear();
            if (flushFails) file.FailFlush = new IOException("synthetic flush failure");

            var r = w.Append(events[5]);

            Assert.Equal(new long[] { 4 }, seenAtFlush);
            Assert.Equal(JournalWriterState.Stopped, w.State);
            if (flushFails)
            {
                Assert.Equal(new JournalWriteResult(0, 0, 5, 6, JournalFailure.IoError), r);
                Assert.Equal(4, w.LastDurableSeq);
            }
            else
            {
                Assert.Equal(new JournalWriteResult(5, 5, 6, 6, JournalFailure.SizeLimit), r);
                Assert.Equal(5, w.LastDurableSeq);
            }
        }
        finally
        {
            w.Dispose();
        }
    }

    [Fact]
    public void The_line_stops_at_its_size_limit()
    {
        using var line = new TempLine();
        const long limit = 1500;
        using var w = JournalWriter.CreateNew(line.Dir, JournalKit.Timeline, Opts() with { MaxLineBytes = limit, MaxSegmentBytes = 400 });
        JournalWriteResult r = default;
        long seq = 1;
        while (!r.HasFailed && seq < 1000) r = w.Append(JournalKit.Manual(seq, seq++));
        Assert.True(r.HasFailed);
        Assert.Equal(JournalFailure.SizeLimit, r.Failure);
        Assert.Equal(JournalWriterState.Stopped, w.State);
        Assert.Equal(MemoryOnlyReason.SizeLimit, JournalWriteResult.ToMemoryOnlyReason(w.Failure));

        long onDisk = Directory.EnumerateFiles(line.Dir).Sum(f => new FileInfo(f).Length);
        Assert.InRange(onDisk, 1, limit);
        var read = JournalReader.ReadLine(line.Dir);
        Assert.Equal(w.LastDurableSeq, read.LastSeq); // exactly the durable events are on disk
        Assert.Equal(JournalStopReason.None, read.StopReason);
    }

    [Fact]
    public void An_existing_segment_is_never_overwritten()
    {
        using var line = new TempLine();
        byte[] foreign = JournalKit.Concat(JournalKit.SegmentHeader(1, JournalKit.Timeline), new byte[] { 1, 2, 3 });
        File.WriteAllBytes(line.Segment(1), foreign);
        Assert.Throws<IOException>(() => JournalWriter.CreateNew(line.Dir, JournalKit.Timeline, Opts()));
        Assert.Equal(foreign, File.ReadAllBytes(line.Segment(1)));

        // A continuation takes the next number and leaves segment 1 alone.
        using (var w = JournalWriter.ContinueInNewSegment(line.Dir, JournalKit.Timeline, 1, Opts()))
        {
            Assert.Equal(2u, w.CurrentSegment);
            w.Append(JournalKit.Manual(1, 1.0));
        }
        Assert.Equal(foreign, File.ReadAllBytes(line.Segment(1)));
        Assert.Throws<DirectoryNotFoundException>(() => JournalWriter.CreateNew(Path.Combine(line.Dir, "missing"), JournalKit.Timeline, Opts()));
    }

    // ================================================================ segments (06 §3) and restart (06 §8.2 p.5, §14.4)

    [Fact]
    public void Segments_roll_at_the_size_limit_and_read_back_as_one_line()
    {
        using var line = new TempLine();
        using (var w = JournalWriter.CreateNew(line.Dir, JournalKit.Timeline, Opts() with { MaxSegmentBytes = 600 }))
            for (long s = 1; s <= 40; s++) w.Append(JournalKit.Manual(s, s));
        var segs = JournalFormat.ListSegments(line.Dir);
        Assert.True(segs.Count > 3);
        Assert.Equal(Enumerable.Range(1, segs.Count).Select(i => (uint)i), segs.Select(s => s.Number));
        foreach (var (n, path) in segs)
        {
            byte[] bytes = JournalKit.ReadShared(path);
            Assert.Equal(JournalKit.SegmentHeader(n, JournalKit.Timeline), bytes[..32]);
            Assert.InRange(bytes.Length, 33, 600);
        }
        var read = JournalReader.ReadLine(line.Dir, JournalKit.Timeline);
        Assert.Equal(Enumerable.Range(1, 40).Select(i => (long)i), read.Events.Select(e => e.Seq));
        Assert.Equal(JournalStopReason.None, read.StopReason);
        Assert.False(read.HasDamage);
    }

    [Fact]
    public void Segments_roll_after_6_hours_of_session_time()
    {
        using var line = new TempLine();
        double[] times = [100, 7300, 21699, 21700, 43300];
        using (var w = JournalWriter.CreateNew(line.Dir, JournalKit.Timeline, Opts()))
            for (int i = 0; i < times.Length; i++)
            {
                w.Append(JournalKit.Lap(i + 1, times[i], lap: i + 1));
                w.Flush();
            }
        // 06 §3: 21699 − 100 < 6 h stays; 21700 − 100 = 6 h → segment 2; 43300 − 21700 = 6 h → segment 3.
        var read = JournalReader.ReadLine(line.Dir);
        Assert.Equal(new[] { (1u, 1L, 3L), (2u, 4L, 4L), (3u, 5L, 5L) }, read.Segments.Select(s => (s.Number, s.FirstSeq, s.LastSeq)));
    }

    [Fact]
    public void Restart_continues_the_line_in_a_new_segment_after_any_absence()
    {
        // 06 §8.2 p.5, §14.4 (DL-022): the process ends, the PC is off for hours, the same race is joined again. Each
        // restart writes a new segment that starts with TelemetryGapDetected{ProcessRestart}. Absences of 6 h, 8 h and
        // 30 h of session time: nothing in the journal depends on how long the line was not written.
        using var line = new TempLine();
        long seq = 1;
        double t = 1000;
        using (var w = JournalWriter.CreateNew(line.Dir, JournalKit.Timeline, Opts()))
        {
            for (int i = 0; i < 10; i++) w.Append(JournalKit.Lap(seq++, t += 100, lap: i + 1));
            w.Append(JournalKit.Manual(seq++, t));
        }
        foreach (double absenceHours in new[] { 6.0, 8.0, 30.0 })
        {
            var before = JournalReader.ReadLine(line.Dir, JournalKit.Timeline);
            Assert.Equal(seq - 1, before.LastSeq);
            double resume = t + absenceHours * 3600;
            using var w = JournalWriter.ContinueInNewSegment(line.Dir, JournalKit.Timeline, before.LastSeq + 1, Opts());
            Assert.Equal((uint)before.Segments.Count + 1, w.CurrentSegment);
            w.Append(JournalKit.Gap(seq++, t, resume));
            t = resume;
            for (int i = 0; i < 5; i++) w.Append(JournalKit.Lap(seq++, t += 100, lap: 100 + i));
            w.Append(JournalKit.Manual(seq++, t));
        }

        var read = JournalReader.ReadLine(line.Dir, JournalKit.Timeline);
        Assert.Equal(4, read.Segments.Count);
        Assert.Equal(JournalStopReason.None, read.StopReason);
        Assert.Equal(Enumerable.Range(1, (int)(seq - 1)).Select(i => (long)i), read.Events.Select(e => e.Seq));
        var gaps = read.Events.Where(e => e.Kind == RaceEventKind.TelemetryGapDetected).Select(e => e.PayloadAs<TelemetryGapPayload>()).ToList();
        Assert.Equal(3, gaps.Count);
        Assert.All(gaps, g => Assert.Equal(GapReason.ProcessRestart, g.Reason));
        Assert.Equal(new[] { 6.0, 8.0, 30.0 }, gaps.Select(g => (g.ToSessionTime - g.FromSessionTime) / 3600));
        // Each later segment starts with the restart gap (06 §8.2 p.5).
        foreach (var s in read.Segments.Skip(1))
            Assert.Equal(RaceEventKind.TelemetryGapDetected, read.Events.Single(e => e.Seq == s.FirstSeq).Kind);
    }

    [Fact]
    public void Restart_after_a_torn_tail_continues_from_the_last_whole_batch()
    {
        // Crash in the middle of a batch: the reader stops segment 1 at the last whole batch, the restart continues
        // the Seq from there in segment 2 (cutting the tail of segment 1 is recovery's job, STOR-05).
        using var line = new TempLine();
        using (var w = JournalWriter.CreateNew(line.Dir, JournalKit.Timeline, Opts()))
            for (long s = 1; s <= 6; s++) w.Append(JournalKit.Manual(s, s));
        byte[] seg1 = File.ReadAllBytes(line.Segment(1));
        var whole = JournalKit.WalkBatches(seg1);
        long cut = whole[4].Offset + 20; // inside batch 5
        File.WriteAllBytes(line.Segment(1), seg1[..(int)cut]);

        var before = JournalReader.ReadLine(line.Dir);
        Assert.Equal(4, before.LastSeq);
        Assert.Equal(JournalStopReason.BatchPastEndOfFile, before.StopReason);
        Assert.Equal(new JournalPosition(1, whole[4].Offset), before.StopPosition);

        using (var w = JournalWriter.ContinueInNewSegment(line.Dir, JournalKit.Timeline, before.LastSeq + 1, Opts()))
        {
            w.Append(JournalKit.Gap(5, 4.0, 30000.0));
            w.Append(JournalKit.Manual(6, 30001.0));
        }
        var read = JournalReader.ReadLine(line.Dir);
        Assert.Equal(new long[] { 1, 2, 3, 4, 5, 6 }, read.Events.Select(e => e.Seq));
        Assert.Equal(JournalStopReason.None, read.StopReason);
        Assert.True(read.HasDamage);
        Assert.Equal(JournalStopReason.BatchPastEndOfFile, read.Segments[0].EndReason);
        Assert.Equal(whole[4].Offset, read.Segments[0].ValidEnd);
        Assert.Equal(cut - whole[4].Offset, read.Segments[0].TailBytes);
    }

    [Fact]
    public void A_seq_gap_between_segments_ends_the_line()
    {
        using var line = new TempLine();
        using (var w = JournalWriter.CreateNew(line.Dir, JournalKit.Timeline, Opts()))
            for (long s = 1; s <= 3; s++) w.Append(JournalKit.Manual(s, s));
        using (var w = JournalWriter.ContinueInNewSegment(line.Dir, JournalKit.Timeline, 5, Opts())) // 4 is missing
            w.Append(JournalKit.Manual(5, 5));
        using (var w = JournalWriter.ContinueInNewSegment(line.Dir, JournalKit.Timeline, 6, Opts()))
            w.Append(JournalKit.Manual(6, 6));

        var read = JournalReader.ReadLine(line.Dir);
        Assert.Equal(new long[] { 1, 2, 3 }, read.Events.Select(e => e.Seq));
        Assert.Equal(JournalStopReason.SeqGap, read.StopReason);
        Assert.Equal(new JournalPosition(2, 32), read.StopPosition);
        Assert.Equal(1, read.UnreadSegments);
        Assert.Equal(3, read.LastSeq);
    }

    [Fact]
    public void A_missing_segment_number_ends_the_line()
    {
        using var line = new TempLine();
        using (var w = JournalWriter.CreateNew(line.Dir, JournalKit.Timeline, Opts() with { MaxSegmentBytes = 300 }))
            for (long s = 1; s <= 12; s++) w.Append(JournalKit.Manual(s, s));
        Assert.True(JournalFormat.ListSegments(line.Dir).Count >= 3);
        File.Delete(line.Segment(2)); // test-owned temp file
        var read = JournalReader.ReadLine(line.Dir);
        Assert.Equal(JournalStopReason.MissingSegment, read.StopReason);
        Assert.Equal(new JournalPosition(2, 32), read.StopPosition);
        Assert.Equal(read.Segments[0].LastSeq, read.LastSeq);
        Assert.True(read.UnreadSegments >= 1);
    }

    [Fact]
    public void Reading_a_live_journal_while_the_writer_holds_it()
    {
        using var line = new TempLine();
        using var w = JournalWriter.CreateNew(line.Dir, JournalKit.Timeline, Opts());
        w.Append(JournalKit.Manual(1, 1.0));
        w.Append(JournalKit.Flag(2, 2.0)); // pending, not on disk
        var read = JournalReader.ReadLine(line.Dir, JournalKit.Timeline);
        Assert.Equal(new long[] { 1 }, read.Events.Select(e => e.Seq));
        Assert.Equal(JournalStopReason.None, read.StopReason);
        w.Append(JournalKit.Manual(3, 3.0));
        Assert.Equal(3, JournalReader.ReadLine(line.Dir).LastSeq);
    }

    [Fact]
    public void Segment_file_names()
    {
        Assert.Equal("events-000001.rcj", JournalFormat.SegmentFileName(1)); // 06 §2
        Assert.Equal("events-999999.rcj", JournalFormat.SegmentFileName(999_999));
        Assert.True(JournalFormat.TryParseSegmentFileName("events-000042.rcj", out uint n) && n == 42);
        foreach (string bad in new[] { "events-000000.rcj", "events-00001.rcj", "events-0000001.rcj", "events-+00001.rcj", "events-000001.rcj.corrupt-tail", "Events-000001.rcj", "events-00000a.rcj" })
            Assert.False(JournalFormat.TryParseSegmentFileName(bad, out _), bad);
    }

    // ================================================================ no IO on the telemetry thread (AGENTS.md §6, 05 §2)

    [Fact]
    public void Journal_refuses_the_telemetry_thread()
    {
        using var line = new TempLine();
        using var w = JournalWriter.CreateNew(line.Dir, JournalKit.Timeline, Opts());
        var errors = new List<Exception?>();
        var thread = new Thread(() =>
        {
            errors.Add(Record(() => JournalWriter.CreateNew(line.Dir, Guid.NewGuid(), Opts())));
            errors.Add(Record(() => w.Append(JournalKit.Flag(1, 1.0))));
            errors.Add(Record(() => w.Tick()));
            errors.Add(Record(() => JournalReader.ReadLine(line.Dir)));
        }) { Name = JournalWriter.TelemetryThreadName };
        thread.Start();
        thread.Join();
        Assert.Equal(4, errors.Count);
        Assert.All(errors, e => Assert.IsType<InvalidOperationException>(e));
        Assert.Equal(1, w.NextSeq);
    }

    private static Exception? Record(Action a)
    {
        try { a(); return null; }
        catch (Exception ex) { return ex; }
    }

    [Fact]
    public void Telemetry_code_does_not_use_the_journal()
    {
        // The guard above relies on the thread name of TelemetryService.
        Assert.Contains("\"" + JournalWriter.TelemetryThreadName + "\"", SourceScanner.Source("Core/Telemetry/TelemetryService.cs").Code);
        var offenders = SourceScanner.AppSources
            .Where(f => f.RelativePath.StartsWith("Core/Telemetry/", StringComparison.OrdinalIgnoreCase)
                     || f.RelativePath.StartsWith("Core/RaceControl/Extraction/", StringComparison.OrdinalIgnoreCase))
            .Where(f => f.Code.Contains("RaceControl.Storage", StringComparison.Ordinal)
                     || f.Code.Contains("JournalWriter", StringComparison.Ordinal)
                     || f.Code.Contains("JournalReader", StringComparison.Ordinal))
            .Select(f => f.RelativePath)
            .ToList();
        Assert.Empty(offenders);
    }

    [Fact]
    public void Tests_write_only_into_the_temp_folder()
    {
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        Assert.StartsWith(Path.GetTempPath(), TempLine.Root, StringComparison.OrdinalIgnoreCase);
        Assert.False(TempLine.Root.StartsWith(appData, StringComparison.OrdinalIgnoreCase));
    }
}
