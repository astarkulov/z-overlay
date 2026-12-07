using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.RaceControl.Storage;
using Xunit;

namespace ApexHUD.Tests.RaceControl.Storage;

/// <summary>
/// Test kit of the STOR-05 tests: storage IO that fails on demand, synthetic timelines in a temporary folder, literal
/// times. No real names or ids: SubSessionIds and team / user ids are synthetic (900000000+ ranges, 06 §9.2).
/// </summary>
internal static class StorageKit
{
    public static readonly Guid TimelineA = new("5a17c0de-0000-4000-8000-0000000000a1");
    public static readonly Guid TimelineB = new("6b28d1ef-0000-4000-8000-0000000000b2");

    /// <summary>Synthetic SubSessionId (not a real session).</summary>
    public const long SubSession = 900_000_123;

    public static readonly RaceKey OnlineKey = RaceKey.LiveOnline(SubSession, 2);

    public static readonly DateTime Created = new(2026, 12, 5, 11, 50, 0, DateTimeKind.Utc);

    /// <summary>ERROR_DISK_FULL (112) as an HRESULT.</summary>
    public static IOException DiskFull() => new("There is not enough space on the disk.", unchecked((int)0x80070070));

    public static UnauthorizedAccessException Denied() => new("Access to the path is denied.");

    public static JournalWriterOptions WriterOptions() => new() { Time = new FakeTime() };

    public static RaceEvent SessionStarted(long seq, double timeTotal = 86400, long sub = SubSession) =>
        RaceEvent.Create(seq, RaceEventKind.RaceSessionStarted, 0.0, 2, -1, -1, ValueOrigin.Measured, EventQuality.None,
            new SessionStartedPayload { SubSessionId = sub, TimeTotalSeconds = timeTotal, TrackId = 111, Session = SessionKind.Race, EndRule = RaceEndRule.Time, IsTeamRace = true },
            new SessionDescriptor { TrackName = "Synthetic Ring", SessionTypeName = "Race" });

    /// <summary>A manual mark with its own id (marks are idempotent by ObservationId, 05 §7.3).</summary>
    public static RaceEvent Mark(long seq, double t, int n) =>
        RaceEvent.Create(seq, RaceEventKind.ManualObservationAdded, t, 2, 3, -1, ValueOrigin.Manual, EventQuality.None,
            new ObservationAddedPayload
            {
                ObservationId = new Guid(n, 0, 0x4000, 0x80, 0, 0, 0, 0, 0, 0, 0x0b), CreatedUtcTicks = 638_700_000_000_000_000 + n, VisitNumber = n,
                Marks = new ObservationMarks { Kinds = ObservationKindSet.JackedUp },
            }, "synthetic mark " + n);

    /// <summary>Creates a timeline folder under <paramref name="root"/> and journals <paramref name="events"/> in one segment.</summary>
    public static string MakeLine(string root, Guid timeline, RaceKey key, IEnumerable<RaceEvent> events, DateTime? created = null,
        DateTime? sessionStartedUtc = null, double sessionLength = double.NaN, string track = "Synthetic Ring")
    {
        var r = RaceDirectory.CreateLine(root, timeline, key, track, created ?? Created, sessionStartedUtc, sessionLength);
        Assert.True(r.Ok, r.Detail);
        using var w = JournalWriter.CreateNew(r.Directory!, timeline, WriterOptions());
        foreach (var e in events) Assert.False(w.Append(e).HasFailed);
        Assert.False(w.Flush().HasFailed);
        return r.Directory!;
    }

    /// <summary>Appends events to a timeline in a new segment, as after a restart (06 §8.2 p.5).</summary>
    public static void Continue(string dir, Guid timeline, long nextSeq, IEnumerable<RaceEvent> events)
    {
        using var w = JournalWriter.ContinueInNewSegment(dir, timeline, nextSeq, WriterOptions());
        foreach (var e in events) Assert.False(w.Append(e).HasFailed);
        Assert.False(w.Flush().HasFailed);
    }

    /// <summary>Sets the last write time of every segment (the "last event" of the closing rule).</summary>
    public static void SetLastWrite(string dir, DateTime utc)
    {
        foreach (var (_, path) in JournalFormat.ListSegments(dir)) File.SetLastWriteTimeUtc(path, utc);
    }

    /// <summary>Name → SHA-256 of every file of a folder: a second recovery must leave all of them as they are.</summary>
    public static SortedDictionary<string, string> Snapshot(string dir)
    {
        var map = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (string f in Directory.EnumerateFiles(dir))
            map[Path.GetFileName(f)] = Convert.ToHexString(SHA256.HashData(JournalKit.ReadShared(f))) + ":" + File.GetLastWriteTimeUtc(f).Ticks;
        return map;
    }
}

/// <summary>Storage IO whose operations fail on demand; otherwise the real file system.</summary>
internal sealed class FailingIo : IStorageIo
{
    public Exception? CreateDirectoryFails { get; set; }
    public Exception? WriteAtomicFails { get; set; }
    public Exception? CopyRangeFails { get; set; }
    public Exception? TruncateFails { get; set; }
    public Exception? MoveFails { get; set; }
    public List<string> Calls { get; } = new();

    public void CreateDirectory(string path)
    {
        Calls.Add("CreateDirectory");
        if (CreateDirectoryFails is not null) throw CreateDirectoryFails;
        FileStorageIo.Instance.CreateDirectory(path);
    }

    public void WriteAtomic(string path, ReadOnlySpan<byte> bytes)
    {
        Calls.Add("WriteAtomic " + Path.GetFileName(path));
        if (WriteAtomicFails is not null) throw WriteAtomicFails;
        FileStorageIo.Instance.WriteAtomic(path, bytes);
    }

    public void CopyRange(string source, long offset, long count, string destination)
    {
        Calls.Add("CopyRange " + Path.GetFileName(destination));
        if (CopyRangeFails is not null) throw CopyRangeFails;
        FileStorageIo.Instance.CopyRange(source, offset, count, destination);
    }

    public void Truncate(string path, long length)
    {
        Calls.Add("Truncate " + Path.GetFileName(path));
        if (TruncateFails is not null) throw TruncateFails;
        FileStorageIo.Instance.Truncate(path, length);
    }

    public void Move(string from, string to)
    {
        Calls.Add("Move " + Path.GetFileName(from) + " → " + Path.GetFileName(to));
        if (MoveFails is not null) throw MoveFails;
        FileStorageIo.Instance.Move(from, to);
    }
}

/// <summary>
/// STOR-05, T-STOR-13 (06 §2, §8.2, §10, §14.3): atomic manifest, stable ids, damaged manifest, timeline folders.
/// Oracles (12 §3): (а) literals of 06 §2 (folder shape, <c>race.json</c>, <c>race.json.corrupt-&lt;n&gt;</c>) and
/// hand-written JSON documents; (в) invariants — write → read is the identity, a damaged file is kept byte for byte
/// (SHA-256 before and after), ids rebuilt from the segment headers equal the ids the test wrote.
/// All files live in a temporary folder of the test, never in %AppData%.
/// </summary>
public class ManifestTests
{
    // ================================================================ format and round trip

    public static IEnumerable<object[]> Keys()
    {
        yield return [RaceKey.LiveOnline(StorageKit.SubSession, 2)];
        yield return [RaceKey.LiveOffline(0, 111, ulong.MaxValue, 1234.0625)];
        yield return [RaceKey.LiveOffline(3, 0, 0x8000_0000_0000_0001UL, 0.1 + 0.2)]; // 0.30000000000000004 must survive
        yield return [RaceKey.Simulation("scenario-ü \"q\"", 7)];
        yield return [RaceKey.FilePlayback(new Guid("0f000000-0000-4000-8000-0000000000f1"), StorageKit.SubSession, 1)];
    }

    [Theory]
    [MemberData(nameof(Keys))]
    public void Write_then_read_returns_the_same_ids(RaceKey key)
    {
        using var t = new TempLine();
        var line = new RaceLineManifest
        {
            Manifest = new RaceManifest { TimelineId = StorageKit.TimelineA, RaceKey = key, Status = TimelineStatus.Incomplete, IncompleteReason = IncompleteReason.FlushBudgetExceeded },
            CreatedUtc = StorageKit.Created,
            SessionStartedUtc = new DateTime(2026, 12, 5, 12, 0, 0, DateTimeKind.Utc).AddTicks(1),
            SessionLengthSeconds = 86400,
        };
        RaceManifestFile.Write(t.Dir, line);
        var read = RaceManifestFile.Read(t.Dir);
        Assert.Equal(ManifestReadStatus.Ok, read.Status);
        Assert.Equal(line, read.Line);
        Assert.Equal(key, read.Line!.RaceKey); // value equality of every RaceKey field
    }

    [Fact]
    public void A_hand_written_manifest_reads_to_its_literals()
    {
        const string json = """
            {
              "formatVersion": 1,
              "timelineId": "5a17c0de-0000-4000-8000-0000000000a1",
              "raceKey": { "space": "Live", "subSessionId": 900000123, "sessionNum": 2 },
              "status": "Active",
              "sessionLengthSeconds": 86400,
              "createdUtc": "2026-12-05T11:50:00.0000000Z",
              "someFutureField": { "x": [1, 2, 3] }
            }
            """;
        var r = RaceManifestFile.Parse(Encoding.UTF8.GetBytes(json));
        Assert.Equal(ManifestReadStatus.Ok, r.Status);
        var line = r.Line!;
        Assert.Equal(new Guid("5a17c0de-0000-4000-8000-0000000000a1"), line.TimelineId);
        Assert.Equal(RaceKey.LiveOnline(900000123, 2), line.RaceKey); // missing optional key fields → 0 (06 §10)
        Assert.Equal(TimelineStatus.Active, line.Status);
        Assert.Equal(IncompleteReason.None, line.Manifest.IncompleteReason);
        Assert.Equal(86400, line.SessionLengthSeconds);
        Assert.Equal(new DateTime(2026, 12, 5, 11, 50, 0, DateTimeKind.Utc), line.CreatedUtc);
        Assert.Null(line.SessionStartedUtc);
        Assert.Equal(LineCloseReason.None, line.CloseReason);
        Assert.True(line.IsOpen);
    }

    [Fact]
    public void Written_json_uses_names_iso_times_and_no_people()
    {
        using var t = new TempLine();
        RaceManifestFile.Write(t.Dir, new RaceLineManifest
        {
            Manifest = new RaceManifest { TimelineId = StorageKit.TimelineA, RaceKey = StorageKit.OnlineKey },
            CreatedUtc = StorageKit.Created,
        });
        string text = File.ReadAllText(Path.Combine(t.Dir, "race.json"), Encoding.UTF8);
        Assert.Contains("\"formatVersion\": 1", text);
        Assert.Contains("\"timelineId\": \"5a17c0de-0000-4000-8000-0000000000a1\"", text);
        Assert.Contains("\"space\": \"Live\"", text);
        Assert.Contains("\"subSessionId\": 900000123", text);
        Assert.Contains("\"status\": \"Active\"", text);
        Assert.Contains("\"createdUtc\": \"2026-12-05T11:50:00.0000000Z\"", text);
        Assert.DoesNotContain("sessionLengthSeconds", text); // NaN is omitted, never written as a number
        Assert.DoesNotContain("NaN", text);
    }

    [Fact]
    public void Atomic_write_replaces_the_file_and_leaves_no_temporary_file()
    {
        using var t = new TempLine();
        var first = new RaceLineManifest { Manifest = new RaceManifest { TimelineId = StorageKit.TimelineA, RaceKey = StorageKit.OnlineKey } };
        RaceManifestFile.Write(t.Dir, first);
        var second = first with { Manifest = first.Manifest with { Status = TimelineStatus.Recovered } };
        RaceManifestFile.Write(t.Dir, second);
        Assert.Equal(second, RaceManifestFile.Read(t.Dir).Line);
        Assert.Equal(new[] { "race.json" }, Directory.GetFiles(t.Dir).Select(f => Path.GetFileName(f)).ToArray());
    }

    [Fact]
    public void A_crash_before_the_replace_leaves_the_previous_manifest()
    {
        // 06 §8.1: temporary file → Flush(true) → replace. A crash between the steps leaves race.json.tmp beside the
        // old race.json: the old manifest is what is read, the stray temporary file changes nothing.
        using var t = new TempLine();
        var old = new RaceLineManifest { Manifest = new RaceManifest { TimelineId = StorageKit.TimelineA, RaceKey = StorageKit.OnlineKey } };
        RaceManifestFile.Write(t.Dir, old);
        File.WriteAllBytes(Path.Combine(t.Dir, "race.json.tmp"), Encoding.UTF8.GetBytes("{\"formatVersion\":1,\"timel")); // torn
        Assert.Equal(old, RaceManifestFile.Read(t.Dir).Line);
        RaceManifestFile.Write(t.Dir, old with { Manifest = old.Manifest with { Status = TimelineStatus.Closed } });
        Assert.Equal(TimelineStatus.Closed, RaceManifestFile.Read(t.Dir).Line!.Status);
        Assert.False(File.Exists(Path.Combine(t.Dir, "race.json.tmp")));
    }

    [Fact]
    public void A_failed_write_keeps_the_previous_manifest()
    {
        using var t = new TempLine();
        var old = new RaceLineManifest { Manifest = new RaceManifest { TimelineId = StorageKit.TimelineA, RaceKey = StorageKit.OnlineKey } };
        RaceManifestFile.Write(t.Dir, old);
        var io = new FailingIo { WriteAtomicFails = StorageKit.DiskFull() };
        Assert.Throws<IOException>(() => RaceManifestFile.Write(t.Dir, old with { Manifest = old.Manifest with { Status = TimelineStatus.Closed } }, io));
        Assert.Equal(old, RaceManifestFile.Read(t.Dir).Line);
    }

    [Fact]
    public void Invalid_manifests_are_refused_before_anything_is_written()
    {
        using var t = new TempLine();
        var ok = new RaceLineManifest { Manifest = new RaceManifest { TimelineId = StorageKit.TimelineA, RaceKey = StorageKit.OnlineKey } };
        Assert.Throws<ArgumentException>(() => RaceManifestFile.Write(t.Dir, ok with { Manifest = ok.Manifest with { TimelineId = Guid.Empty } }));
        Assert.Throws<ArgumentException>(() => RaceManifestFile.Write(t.Dir, ok with { Manifest = ok.Manifest with { RaceKey = default } }));
        Assert.Throws<ArgumentException>(() => RaceManifestFile.Write(t.Dir, ok with { Manifest = ok.Manifest with { Status = TimelineStatus.Incomplete } })); // no reason
        Assert.Throws<ArgumentException>(() => RaceManifestFile.Write(t.Dir, ok with { CreatedUtc = new DateTime(2026, 12, 5, 0, 0, 0, DateTimeKind.Local) }));
        Assert.Throws<ArgumentException>(() => RaceManifestFile.Write(t.Dir, ok with { CloseReason = LineCloseReason.User })); // no close time
        Assert.Throws<ArgumentException>(() => RaceManifestFile.Write(t.Dir, ok with { SessionLengthSeconds = -1 }));
        Assert.Empty(Directory.GetFiles(t.Dir));
    }

    // ================================================================ damaged manifests (06 §14.3)

    public static IEnumerable<object[]> DamagedManifests()
    {
        const string head = "\"formatVersion\":1,\"timelineId\":\"5a17c0de-0000-4000-8000-0000000000a1\"";
        const string key = "\"raceKey\":{\"space\":\"Live\",\"subSessionId\":900000123,\"sessionNum\":2}";
        yield return ["empty", ""];
        yield return ["not json", "race"];
        yield return ["torn", "{" + head + "," + key + ",\"stat"];
        yield return ["array root", "[1,2]"];
        yield return ["no version", "{\"timelineId\":\"5a17c0de-0000-4000-8000-0000000000a1\"," + key + ",\"status\":\"Active\"}"];
        yield return ["version 0", "{\"formatVersion\":0,\"timelineId\":\"5a17c0de-0000-4000-8000-0000000000a1\"," + key + ",\"status\":\"Active\"}"];
        yield return ["empty guid", "{\"formatVersion\":1,\"timelineId\":\"00000000-0000-0000-0000-000000000000\"," + key + ",\"status\":\"Active\"}"];
        yield return ["bad guid", "{\"formatVersion\":1,\"timelineId\":\"5a17c0de\"," + key + ",\"status\":\"Active\"}"];
        yield return ["no race key", "{" + head + ",\"status\":\"Active\"}"];
        yield return ["unknown space", "{" + head + ",\"raceKey\":{\"space\":\"Moon\",\"subSessionId\":1,\"sessionNum\":2},\"status\":\"Active\"}"];
        yield return ["numeric enum", "{" + head + "," + key + ",\"status\":\"1\"}"];
        yield return ["unknown status", "{" + head + "," + key + ",\"status\":\"Paused\"}"];
        yield return ["Unknown status", "{" + head + "," + key + ",\"status\":\"Unknown\"}"];
        yield return ["incomplete without reason", "{" + head + "," + key + ",\"status\":\"Incomplete\"}"];
        yield return ["duplicate property", "{" + head + "," + key + ",\"status\":\"Active\",\"status\":\"Closed\"}"];
        yield return ["string number", "{" + head + ",\"raceKey\":{\"space\":\"Live\",\"subSessionId\":\"900000123\",\"sessionNum\":2},\"status\":\"Active\"}"];
        yield return ["local time", "{" + head + "," + key + ",\"status\":\"Active\",\"createdUtc\":\"2026-12-05T11:50:00\"}"];
        yield return ["negative length", "{" + head + "," + key + ",\"status\":\"Active\",\"sessionLengthSeconds\":-5}"];
        yield return ["closed without time", "{" + head + "," + key + ",\"status\":\"Closed\",\"closeReason\":\"User\"}"];
        yield return ["too large", "{" + head + "," + key + ",\"status\":\"Active\",\"pad\":\"" + new string('x', 70_000) + "\"}"];
    }

    [Theory]
    [MemberData(nameof(DamagedManifests))]
    public void A_damaged_manifest_reads_as_corrupt_without_throwing(string name, string content)
    {
        using var t = new TempLine();
        File.WriteAllBytes(Path.Combine(t.Dir, "race.json"), Encoding.UTF8.GetBytes(content));
        var r = RaceManifestFile.Read(t.Dir);
        Assert.True(r.Status == ManifestReadStatus.Corrupt, name + ": " + r.Status + " " + r.Detail);
        Assert.Null(r.Line);
    }

    [Fact]
    public void Missing_and_newer_manifests_are_told_apart()
    {
        using var t = new TempLine();
        Assert.Equal(ManifestReadStatus.Missing, RaceManifestFile.Read(t.Dir).Status);
        File.WriteAllText(Path.Combine(t.Dir, "race.json"),
            "{\"formatVersion\":2,\"timelineId\":\"5a17c0de-0000-4000-8000-0000000000a1\",\"raceKey\":{\"space\":\"Live\",\"subSessionId\":900000123,\"sessionNum\":2},\"status\":\"Active\",\"newThing\":1}");
        var r = RaceManifestFile.Read(t.Dir);
        Assert.Equal(ManifestReadStatus.NewerVersion, r.Status);
        Assert.Equal(StorageKit.TimelineA, r.Line!.TimelineId);
    }

    [Fact]
    public void Quarantine_renames_to_corrupt_n_with_the_next_free_number_and_keeps_the_bytes()
    {
        using var t = new TempLine();
        string path = Path.Combine(t.Dir, "race.json");
        byte[] first = Encoding.UTF8.GetBytes("{broken 1");
        File.WriteAllBytes(path, first);
        Assert.Equal(Path.Combine(t.Dir, "race.json.corrupt-1"), RaceManifestFile.QuarantineCorrupt(t.Dir));
        byte[] second = Encoding.UTF8.GetBytes("{broken 2");
        File.WriteAllBytes(path, second);
        Assert.Equal(Path.Combine(t.Dir, "race.json.corrupt-2"), RaceManifestFile.QuarantineCorrupt(t.Dir));
        Assert.Equal(first, File.ReadAllBytes(Path.Combine(t.Dir, "race.json.corrupt-1")));
        Assert.Equal(second, File.ReadAllBytes(Path.Combine(t.Dir, "race.json.corrupt-2")));
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void Recovery_rebuilds_a_damaged_manifest_from_the_segment_headers_and_keeps_the_damaged_file()
    {
        using var t = new TempLine();
        string dir = StorageKit.MakeLine(t.Dir, StorageKit.TimelineA, StorageKit.OnlineKey,
            [StorageKit.SessionStarted(1), JournalKit.Lap(2, 120.5), JournalKit.Lap(3, 226.25, lap: 2)]);
        StorageKit.SetLastWrite(dir, new DateTime(2026, 12, 5, 12, 5, 0, DateTimeKind.Utc));
        string manifest = Path.Combine(dir, "race.json");
        byte[] garbage = Encoding.UTF8.GetBytes("{\"formatVersion\":1,\"timelineId\":\"5a17c0de-0000-40"); // torn by a crash
        File.WriteAllBytes(manifest, garbage);

        var r = Recovery.RecoverActive(t.Dir, new DateTime(2026, 12, 5, 13, 0, 0, DateTimeKind.Utc));

        Assert.Equal(RecoveryOutcome.Recovered, r.Outcome);
        Assert.True(r.CanContinueWriting);
        Assert.True(r.ManifestRebuilt);
        Assert.Equal(garbage, File.ReadAllBytes(Path.Combine(dir, "race.json.corrupt-1"))); // renamed, not deleted
        var rebuilt = RaceManifestFile.Read(dir);
        Assert.Equal(ManifestReadStatus.Ok, rebuilt.Status);
        Assert.Equal(new Guid("5a17c0de-0000-4000-8000-0000000000a1"), rebuilt.Line!.TimelineId); // from the segment header
        Assert.Equal(RaceKey.LiveOnline(900_000_123, 2), rebuilt.Line.RaceKey);                    // from RaceSessionStarted
        Assert.Equal(TimelineStatus.Recovered, rebuilt.Line.Status);
        Assert.Equal(86400, rebuilt.Line.SessionLengthSeconds);
        Assert.Equal(new DateTime(2026, 12, 5, 11, 50, 0, DateTimeKind.Utc), rebuilt.Line.CreatedUtc); // from the folder name
        Assert.Equal([1L, 2, 3], r.Events.Select(e => e.Seq).ToArray());

        // Idempotent: the second recovery finds a valid manifest and changes nothing.
        var before = StorageKit.Snapshot(dir);
        var again = Recovery.RecoverActive(t.Dir, new DateTime(2026, 12, 5, 13, 0, 0, DateTimeKind.Utc));
        Assert.False(again.ManifestRebuilt);
        Assert.Equal(before, StorageKit.Snapshot(dir));
        Assert.Equal(rebuilt.Line, again.Line);
    }

    [Fact]
    public void A_missing_manifest_is_rebuilt_from_the_journal_and_the_folder_name()
    {
        using var t = new TempLine();
        // No RaceSessionStarted in the journal: the SubSessionId comes from the folder name (06 §2).
        string dir = StorageKit.MakeLine(t.Dir, StorageKit.TimelineB, StorageKit.OnlineKey, [JournalKit.Flag(1, 50.0), JournalKit.Flag(2, 60.0, 3)]);
        StorageKit.SetLastWrite(dir, new DateTime(2026, 12, 5, 12, 5, 0, DateTimeKind.Utc));
        File.Delete(Path.Combine(dir, "race.json"));
        var r = Recovery.RecoverActive(t.Dir, new DateTime(2026, 12, 5, 13, 0, 0, DateTimeKind.Utc));
        Assert.Equal(RecoveryOutcome.Recovered, r.Outcome);
        Assert.True(r.ManifestRebuilt);
        Assert.Empty(Directory.GetFiles(dir, "race.json.corrupt-*")); // nothing was damaged, nothing to keep
        Assert.Equal(StorageKit.TimelineB, r.Line!.TimelineId);
        Assert.Equal(RaceKey.LiveOnline(900_000_123, 2), r.Line.RaceKey);
    }

    [Fact]
    public void A_manifest_whose_timeline_differs_from_the_segment_headers_loses_to_the_segments()
    {
        using var t = new TempLine();
        string dir = StorageKit.MakeLine(t.Dir, StorageKit.TimelineA, StorageKit.OnlineKey, [StorageKit.SessionStarted(1)]);
        StorageKit.SetLastWrite(dir, new DateTime(2026, 12, 5, 12, 5, 0, DateTimeKind.Utc));
        string manifest = Path.Combine(dir, "race.json");
        byte[] wrong = Encoding.UTF8.GetBytes(File.ReadAllText(manifest).Replace("5a17c0de-0000-4000-8000-0000000000a1", "6b28d1ef-0000-4000-8000-0000000000b2"));
        File.WriteAllBytes(manifest, wrong);
        var r = Recovery.RecoverActive(t.Dir, new DateTime(2026, 12, 5, 13, 0, 0, DateTimeKind.Utc));
        Assert.Equal(StorageKit.TimelineA, r.Line!.TimelineId);
        Assert.Equal(wrong, File.ReadAllBytes(Path.Combine(dir, "race.json.corrupt-1")));
    }

    [Fact]
    public void A_newer_manifest_is_never_touched()
    {
        using var t = new TempLine();
        string dir = StorageKit.MakeLine(t.Dir, StorageKit.TimelineA, StorageKit.OnlineKey, [StorageKit.SessionStarted(1)]);
        StorageKit.SetLastWrite(dir, new DateTime(2026, 12, 5, 12, 5, 0, DateTimeKind.Utc));
        File.WriteAllText(Path.Combine(dir, "race.json"),
            "{\"formatVersion\":9,\"timelineId\":\"5a17c0de-0000-4000-8000-0000000000a1\",\"raceKey\":{\"space\":\"Live\",\"subSessionId\":900000123,\"sessionNum\":2},\"status\":\"Active\"}");
        var before = StorageKit.Snapshot(dir);
        var r = Recovery.RecoverActive(t.Dir, new DateTime(2026, 12, 5, 13, 0, 0, DateTimeKind.Utc));
        Assert.Equal(RecoveryOutcome.NothingToRecover, r.Outcome);
        Assert.Equal(before, StorageKit.Snapshot(dir));
    }

    // ================================================================ stable ids (05 §3.1)

    [Fact]
    public void The_same_race_finds_the_same_timeline_after_a_restart()
    {
        using var t = new TempLine();
        string dir = StorageKit.MakeLine(t.Dir, StorageKit.TimelineA, StorageKit.OnlineKey, [StorageKit.SessionStarted(1), JournalKit.Lap(2, 300)]);
        StorageKit.SetLastWrite(dir, new DateTime(2026, 12, 5, 12, 5, 0, DateTimeKind.Utc));
        var now = new DateTime(2026, 12, 5, 20, 0, 0, DateTimeKind.Utc);
        var first = Recovery.RecoverActive(t.Dir, now);
        var second = Recovery.RecoverActive(t.Dir, now.AddHours(1));
        Assert.Equal(StorageKit.TimelineA, first.Line!.TimelineId);
        Assert.Equal(StorageKit.TimelineA, second.Line!.TimelineId);
        Assert.Equal(first.LineDirectory, second.LineDirectory);
        // The live router compares the key of the first new frame with the recovered one (06 §14.4).
        Assert.Equal(RaceKey.LiveOnline(900_000_123, 2), second.Line.RaceKey);
        Assert.NotEqual(RaceKey.LiveOnline(900_000_123, 3), second.Line.RaceKey);
        Assert.Single(Directory.GetDirectories(t.Dir)); // no second timeline folder
    }

    // ================================================================ folders (06 §2)

    [Theory]
    [InlineData("Nürburgring Combined / 24h", "nurburgring-combined-24h")]
    [InlineData("Circuit de Spa-Francorchamps", "circuit-de-spa-francorchamps")]
    [InlineData("  --Daytona__Road  ", "daytona-road")]
    [InlineData("Autódromo Sintético Ñandú", "autodromo-sintetico-nandu")]
    [InlineData("Сочи Автодром", "track")]
    [InlineData("!!!", "track")]
    [InlineData("", "track")]
    [InlineData(null, "track")]
    [InlineData("a very long track name that goes on and on beyond forty", "a-very-long-track-name-that-goes-on-and")]
    public void Track_names_are_cleaned_to_lowercase_ascii_letters_digits_and_dashes(string? raw, string expected)
    {
        string s = RaceDirectory.SanitizeTrack(raw);
        Assert.Equal(expected, s);
        Assert.Matches("^[a-z0-9-]+$", s);
        Assert.True(s.Length <= 40);
        Assert.False(s.StartsWith('-') || s.EndsWith('-'));
    }

    [Fact]
    public void Folder_name_has_the_shape_of_06_2()
    {
        var created = new DateTime(2026, 12, 6, 10, 20, 30, DateTimeKind.Utc);
        Assert.Equal("20261206-102030_nurburgring-combined-24h_900000123_5a17c0de",
            RaceDirectory.FolderName(created, "Nürburgring Combined / 24h", StorageKit.OnlineKey, StorageKit.TimelineA));
        Assert.Equal("20261206-102030_synthetic-ring_offline_6b28d1ef",
            RaceDirectory.FolderName(created, "Synthetic Ring", RaceKey.LiveOffline(0, 111, 42, 5.0), StorageKit.TimelineB));
        Assert.Throws<ArgumentException>(() => RaceDirectory.FolderName(new DateTime(2026, 12, 6, 10, 20, 30, DateTimeKind.Local), "x", StorageKit.OnlineKey, StorageKit.TimelineA));
        Assert.Equal(900_000_123L, RaceDirectory.SubSessionIdOf("20261206-102030_nurburgring-combined-24h_900000123_5a17c0de"));
        Assert.Equal(0L, RaceDirectory.SubSessionIdOf("20261206-102030_synthetic-ring_offline_6b28d1ef"));
        Assert.Null(RaceDirectory.SubSessionIdOf("something-else"));
    }

    [Fact]
    public void A_new_timeline_folder_holds_only_ids_time_and_track_and_an_active_manifest()
    {
        using var t = new TempLine();
        var r = RaceDirectory.CreateLine(t.Dir, StorageKit.TimelineA, StorageKit.OnlineKey, "Synthetic Ring", StorageKit.Created,
            new DateTime(2026, 12, 5, 12, 0, 0, DateTimeKind.Utc), 86400);
        Assert.True(r.Ok);
        string name = Path.GetFileName(r.Directory!);
        Assert.Equal("20261205-115000_synthetic-ring_900000123_5a17c0de", name);
        Assert.Matches(new Regex("^[0-9]{8}-[0-9]{6}_[a-z0-9-]+_([0-9]+|offline)_[0-9a-f]{8}$"), name);
        Assert.Equal(t.Dir, Path.GetDirectoryName(r.Directory));
        var m = RaceManifestFile.Read(r.Directory!);
        Assert.Equal(TimelineStatus.Active, m.Line!.Status);
        Assert.Equal(StorageKit.TimelineA, m.Line.TimelineId);
        Assert.Equal(new[] { "race.json" }, Directory.GetFiles(r.Directory!).Select(f => Path.GetFileName(f)).ToArray());

        // A second line in the same second with the same id prefix gets its own folder, never shares one.
        var again = RaceDirectory.CreateLine(t.Dir, StorageKit.TimelineA, StorageKit.OnlineKey, "Synthetic Ring", StorageKit.Created);
        Assert.Equal(name + "-2", Path.GetFileName(again.Directory!));
    }

    [Fact]
    public void Default_live_folder_is_racecontrol_live_under_appdata_and_tests_never_use_it()
    {
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        Assert.Equal(Path.Combine(appData, "ApexHUD", "racecontrol", "live"), RaceDirectory.DefaultLiveRoot);
        Assert.StartsWith(Path.GetTempPath(), TempLine.Root, StringComparison.OrdinalIgnoreCase);
        Assert.False(TempLine.Root.StartsWith(appData, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Creating_a_timeline_on_a_full_or_denied_disk_reports_memory_only()
    {
        using var t = new TempLine();
        var full = RaceDirectory.CreateLine(t.Dir, StorageKit.TimelineA, StorageKit.OnlineKey, "Synthetic Ring", StorageKit.Created,
            null, double.NaN, new FailingIo { WriteAtomicFails = StorageKit.DiskFull() });
        Assert.True(full.MemoryOnly);
        Assert.Equal(MemoryOnlyReason.DiskFull, full.MemoryOnlyReason);
        Assert.Null(full.Directory);
        var denied = RaceDirectory.CreateLine(t.Dir, StorageKit.TimelineB, StorageKit.OnlineKey, "Synthetic Ring", StorageKit.Created,
            null, double.NaN, new FailingIo { CreateDirectoryFails = StorageKit.Denied() });
        Assert.Equal(MemoryOnlyReason.AccessDenied, denied.MemoryOnlyReason);
    }

    [Fact]
    public void Closing_records_the_reason_and_maps_the_status()
    {
        using var t = new TempLine();
        var r = RaceDirectory.CreateLine(t.Dir, StorageKit.TimelineA, StorageKit.OnlineKey, "Synthetic Ring", StorageKit.Created);
        var when = new DateTime(2026, 12, 6, 13, 0, 0, DateTimeKind.Utc);
        var closed = RaceDirectory.CloseLine(r.Directory!, LineCloseReason.SessionOver, when);
        Assert.True(closed.Ok);
        var m = RaceManifestFile.Read(r.Directory!).Line!;
        Assert.Equal(TimelineStatus.Closed, m.Status);           // an active timeline that ran to the end
        Assert.Equal(LineCloseReason.SessionOver, m.CloseReason);
        Assert.Equal(when, m.ClosedUtc);
        Assert.False(m.IsOpen);

        var line = m with { Manifest = m.Manifest with { Status = TimelineStatus.Recovered }, CloseReason = LineCloseReason.None, ClosedUtc = null };
        // 06 §14.5 (DL-027): closing never makes a timeline Aborted; a recovered one was never closed correctly (DL-030).
        foreach (var reason in new[] { LineCloseReason.NewRace, LineCloseReason.SessionOver, LineCloseReason.User })
        {
            var c = RaceDirectory.Closed(line, reason, when);
            Assert.Equal(TimelineStatus.Recovered, c.Status);
            Assert.Equal(reason, c.CloseReason);
            Assert.False(c.IsOpen);
        }
        var active = line with { Manifest = line.Manifest with { Status = TimelineStatus.Active } };
        Assert.Equal(TimelineStatus.Closed, RaceDirectory.Closed(active, LineCloseReason.User, when).Status);
        var failedFlush = RaceDirectory.Closed(active, LineCloseReason.NewRace, when, IncompleteReason.JournalWriteFailed); // DL-029
        Assert.Equal(TimelineStatus.Incomplete, failedFlush.Status);
        Assert.Equal(IncompleteReason.JournalWriteFailed, failedFlush.Manifest.IncompleteReason);
        var incomplete = line with { Manifest = line.Manifest with { Status = TimelineStatus.Incomplete, IncompleteReason = IncompleteReason.JournalWriteFailed } };
        var ci = RaceDirectory.Closed(incomplete, LineCloseReason.User, when);
        Assert.Equal(TimelineStatus.Incomplete, ci.Status);       // keeps its reason (05 §7.5)
        Assert.False(ci.IsOpen);
        Assert.Throws<ArgumentOutOfRangeException>(() => RaceDirectory.CloseLine(r.Directory!, LineCloseReason.None, when));
    }
}
