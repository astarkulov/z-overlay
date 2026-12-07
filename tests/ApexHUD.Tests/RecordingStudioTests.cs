using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using ApexHUD.Core.Diagnostics;
using ApexHUD.Core.Telemetry;
using ApexHUD.Core.Telemetry.Replay;
using ApexHUD.Core.Telemetry.Sdk;
using ApexHUD.Core.Telemetry.Simulation;

namespace ApexHUD.Tests;

internal sealed class TempDir : IDisposable
{
    public string Dir { get; } = Path.Combine(Path.GetTempPath(), "apexhud-rec-" + Guid.NewGuid().ToString("N"));
    public TempDir() => Directory.CreateDirectory(Dir);
    public string File(string name) => Path.Combine(Dir, name);
    public void Dispose()
    {
        try { Directory.Delete(Dir, true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

internal static class RecUtil
{
    static RecUtil() => Log.FilePath = null;

    /// <summary>Records every frame of a scenario (never dropping) with a 60 Hz timestamp; returns frames written.</summary>
    public static int RecordScenario(string path, string scenario, double seconds, RecordingLimits? limits = null)
    {
        var sim = ScenarioLibrary.Create(scenario).Create();
        using var rec = TelemetryRecorder.CreateAt(path, limits ?? new RecordingLimits { BlockWhenFull = true });
        int n = (int)Math.Round(seconds * RaceSimulator.Hz), written = 0;
        for (int i = 0; i < n; i++)
        {
            sim.Step();
            if (sim.IsSimExited || sim.IsFrozen) continue;
            rec.Write(sim.Frame, sim.SessionInfoVersion, () => sim.Yaml, written++ / 60.0);
        }
        return written;
    }

    private static readonly JsonSerializerOptions FpJson = new() { NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals };

    /// <summary>Hash of the whole snapshot as JSON, minus wall-clock time and diagnostics counters.</summary>
    public static string Fingerprint(TelemetrySnapshot s)
    {
        var c = s.ShallowCopy();
        c.TimestampUtc = default;
        c.Diagnostics = null;
        c.Playback = null;
        c.Recording = null;
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(c, FpJson)));
    }

    /// <summary>Plays a whole file unpaced through a fresh builder; returns (position, fingerprint) per built frame.</summary>
    public static List<(double Pos, string Fp, TelemetrySnapshot Snap)> PlayAll(string path, Func<double, bool>? keep = null)
    {
        var list = new List<(double, string, TelemetrySnapshot)>();
        var builder = new SnapshotBuilder();
        var opt = new BuildOptions();
        using var pb = new TelemetryPlaybackSource(path) { Unpaced = true };
        Assert.True(pb.TryConnect());
        while (pb.ReadNextImmediate(out var f) == FrameReadResult.NewFrame && f != null)
        {
            builder.UpdateSessionInfo(pb.SessionInfoVersion, pb.GetSessionInfoYaml);
            var s = builder.Build(f, opt);
            if (s != null && (keep == null || keep(pb.Position))) list.Add((pb.Position, Fingerprint(s), s));
        }
        return list;
    }

    public static List<RecordKind> Kinds(string path, out RecordingReader? reader)
    {
        var kinds = new List<RecordKind>();
        reader = RecordingReader.Open(path);
        while (true)
        {
            var k = reader.Next();
            kinds.Add(k);
            if (k is RecordKind.End or RecordKind.Truncated) break;
        }
        return kinds;
    }

    public static VarLayout SmallLayout() => new VarLayout.Builder().Add("SessionTime", IrVarType.Double).Add("Speed", IrVarType.Float).Build();
}

public class RecorderTests
{
    public RecorderTests() => Log.FilePath = null;

    [Fact]
    public void A_slow_disk_costs_recorded_frames_never_overlay_time_and_the_gaps_are_marked()
    {
        // RPL-05 (DL-029): synchronized by events instead of sleeping — the writer stands on an item it took
        // ("writerStalled") while the disk is stalled, and each write after recovery waits until the queue is drained.
        // Why each change, and what PERF-06 found: docs/race-control/results/recorder-integrity.md §4.
        using var tmp = new TempDir();
        string path = tmp.File("slow.ahtel");
        using var gate = new ManualResetEventSlim(false);
        using var writerStalled = new ManualResetEventSlim(false);
        var layout = RecUtil.SmallLayout();
        var frame = new TelemetryFrame(layout);
        var rec = TelemetryRecorder.CreateAt(path, new RecordingLimits
        {
            QueueFrames = 4,
            OnWriterItem = () =>
            {
                writerStalled.Set();
                gate.Wait(TimeSpan.FromSeconds(10));
            }
        });

        // Disk stalled: Write must return at once every time; frames beyond the queue are dropped and counted
        var sw = Stopwatch.StartNew();
        double worst = 0;
        for (int i = 0; i < 50; i++)
        {
            frame.Write("SessionTime", i / 60.0);
            var t0 = sw.Elapsed.TotalMilliseconds;
            rec.Write(frame, 1, () => "WeekendInfo:\n TrackDisplayName: Test Track\n", i / 60.0);
            worst = Math.Max(worst, sw.Elapsed.TotalMilliseconds - t0);
            // Liveness limit, not part of any assertion: the writer has taken the first item and stands on the stalled disk
            if (i == 0) Assert.True(writerStalled.Wait(TimeSpan.FromSeconds(10)), "the recorder thread did not take the first item within 10 s");
        }
        Assert.True(worst < 50, $"Write blocked for {worst:0.0} ms while the disk was stalled");
        long dropped = rec.DroppedFrames;
        Assert.InRange(dropped, 50 - 6, 50 - 3); // 4 queued (+1 already taken by the stalled writer, + layout/yaml items)
        Assert.Equal(46, dropped); // the writer stands on the layout item, the queue holds 4 frames: 50 − 4

        gate.Set(); // disk recovers
        for (int i = 50; i < 100; i++)
        {
            // At most 4 frames (the queue size) between two waits for an empty queue (liveness limit 10 s), so no frame
            // is dropped here
            if ((i - 50) % 4 == 0)
                Assert.True(rec.WaitForQueueDrained(TimeSpan.FromSeconds(10)), "the recorder thread did not drain the queue within 10 s");
            frame.Write("SessionTime", i / 60.0);
            rec.Write(frame, 1, () => "", i / 60.0);
        }
        rec.Dispose();
        Assert.Equal(RecorderState.Stopped, rec.State);
        Assert.Equal(100, rec.FramesReceived); // received = written + dropped
        Assert.Equal(100, rec.FramesWritten + rec.DroppedFrames);
        Assert.Equal(46, rec.DroppedFrames);

        var meta = RecordingCatalog.Scan(path);
        Assert.NotNull(meta);
        Assert.True(meta!.Complete);
        Assert.Equal(rec.FramesWritten, meta.Frames);
        Assert.Equal(100 - rec.DroppedFrames, meta.Frames);
        Assert.Equal(rec.DroppedFrames, meta.DroppedFrames); // every dropped frame is marked by a gap record
        Assert.Equal(rec.DroppedFrames, RecordingMeta.TryRead(path)!.DroppedFrames);
        Assert.Equal("Test Track", RecordingMeta.TryRead(path)!.Track);
    }

    [Fact]
    public void Long_sessions_continue_in_further_files_that_each_play_on_their_own()
    {
        using var tmp = new TempDir();
        string path = tmp.File("long.ahtel");
        var limits = new RecordingLimits { BlockWhenFull = true, MaxSegmentSeconds = 40 };
        int written = RecUtil.RecordScenario(path, "gt3-race", 100, limits);

        var files = Directory.GetFiles(tmp.Dir, "*.ahtel").OrderBy(f => f.Length).ThenBy(f => f).ToList();
        Assert.Equal(3, files.Count); // 0–40 s, 40–80 s, 80–100 s
        long total = 0;
        foreach (var f in files)
        {
            var kinds = RecUtil.Kinds(f, out var reader);
            using (reader)
            {
                // Every file starts with the layout and the SessionInfo, so it decodes without the previous one
                int firstFrame = kinds.IndexOf(RecordKind.Frame);
                Assert.True(firstFrame > 0);
                Assert.Contains(RecordKind.Layout, kinds.Take(firstFrame));
                Assert.Contains(RecordKind.Yaml, kinds.Take(firstFrame));
                Assert.Equal(RecordKind.End, kinds[^1]);
            }
            var meta = RecordingMeta.TryRead(f)!;
            Assert.True(meta.Complete);
            Assert.InRange(meta.DurationSeconds, 0, 40);
            total += meta.Frames;
            var played = RecUtil.PlayAll(f);
            Assert.Equal(meta.Frames, played.Count);
            Assert.All(played.TakeLast(1), p => Assert.True(p.Snap.Relative.Count > 0, "a later file decodes on its own"));
        }
        Assert.Equal(written, total);
        Assert.Equal(new[] { 1, 2, 3 }, files.Select(f => RecordingMeta.TryRead(f)!.Segment).OrderBy(x => x));
    }

    [Fact]
    public void A_full_recordings_folder_refuses_to_record_and_deletes_nothing()
    {
        using var tmp = new TempDir();
        string old = tmp.File("old.ahtel");
        File.WriteAllBytes(old, new byte[2_000_000]);
        var rec = TelemetryRecorder.CreateAt(tmp.File("new.ahtel"), new RecordingLimits { MaxDirectoryBytes = 1_000_000 });
        var frame = new TelemetryFrame(RecUtil.SmallLayout());
        for (int i = 0; i < 20; i++) rec.Write(frame, 1, () => "x: 1\n", i / 60.0);
        Assert.True(rec.WaitForExit(TimeSpan.FromSeconds(10)));
        Assert.Equal(RecorderState.Stopped, rec.State);
        Assert.Contains("limit", rec.Reason);
        Assert.True(File.Exists(old)); // never deletes the user's recordings to make room
        Assert.Equal(2_000_000, new FileInfo(old).Length);
        Assert.Single(Directory.GetFiles(tmp.Dir)); // nothing new, not even a .part
    }

    [Fact]
    public void Reaching_the_folder_limit_while_recording_stops_with_a_finished_playable_file()
    {
        using var tmp = new TempDir();
        string path = tmp.File("cap.ahtel");
        var layout = new VarLayout.Builder().Add("Noise", IrVarType.Int, 2048).Build(); // 8 KB of incompressible data per frame
        var frame = new TelemetryFrame(layout);
        var rng = new Random(7);
        var rec = TelemetryRecorder.CreateAt(path, new RecordingLimits { BlockWhenFull = true, MaxDirectoryBytes = 400_000 });
        for (int i = 0; i < 400 && rec.State is RecorderState.Starting or RecorderState.Recording; i++)
        {
            rng.NextBytes(frame.Buffer);
            rec.Write(frame, 1, () => "x: 1\n", i / 60.0);
        }
        Assert.True(rec.WaitForExit(TimeSpan.FromSeconds(10)));
        Assert.Equal(RecorderState.Stopped, rec.State);
        Assert.Contains("limit", rec.Reason);
        var meta = RecordingMeta.TryRead(path)!;
        Assert.True(meta.Complete); // finished properly, with its end marker
        Assert.InRange(meta.Frames, 10, 399);
        Assert.Equal(meta.Frames, RecordingCatalog.Scan(path)!.Frames);
        Assert.InRange(RecordingCatalog.FolderBytes(tmp.Dir), 1, 400_000 + 64 * 1024); // limit + less than one compressor block
    }

    [Fact]
    public void Low_disk_space_refuses_to_start_and_stops_a_running_recording()
    {
        using var tmp = new TempDir();
        var frame = new TelemetryFrame(RecUtil.SmallLayout());

        var refused = TelemetryRecorder.CreateAt(tmp.File("a.ahtel"), new RecordingLimits { FreeSpaceProbe = _ => 100L << 20, MinFreeBytes = 1L << 30 });
        Assert.True(refused.WaitForExit(TimeSpan.FromSeconds(10)));
        Assert.Equal(RecorderState.Stopped, refused.State);
        Assert.Contains("disk space", refused.Reason);

        long free = 10L << 30;
        var rec = TelemetryRecorder.CreateAt(tmp.File("b.ahtel"), new RecordingLimits { FreeSpaceProbe = _ => Interlocked.Read(ref free), MinFreeBytes = 1L << 30 });
        for (int i = 0; i < 30; i++) rec.Write(frame, 1, () => "x: 1\n", i / 60.0);
        SpinWait.SpinUntil(() => rec.FramesWritten == 30, TimeSpan.FromSeconds(10));
        Assert.False(rec.LowDiskSpace);
        Interlocked.Exchange(ref free, 1500L << 20); // below 2× the floor: warning only
        SpinWait.SpinUntil(() => rec.LowDiskSpace, TimeSpan.FromSeconds(10));
        Assert.True(rec.LowDiskSpace);
        Assert.Equal(RecorderState.Recording, rec.State);
        Interlocked.Exchange(ref free, 500L << 20); // below the floor: stops (checked every 2 s)
        Assert.True(rec.WaitForExit(TimeSpan.FromSeconds(10)));
        Assert.Equal(RecorderState.Stopped, rec.State);
        Assert.Contains("disk space", rec.Reason);
        Assert.True(RecordingMeta.TryRead(tmp.File("b.ahtel"))!.Complete);
    }

    [Fact]
    public void Writing_after_stop_neither_queues_nor_counts_drops()
    {
        using var tmp = new TempDir();
        var rec = TelemetryRecorder.CreateAt(tmp.File("s.ahtel"));
        var frame = new TelemetryFrame(RecUtil.SmallLayout());
        for (int i = 0; i < 10; i++) rec.Write(frame, 1, () => "x: 1\n", i / 60.0);
        rec.Stop("test");
        for (int i = 10; i < 100; i++) rec.Write(frame, 1, () => "x: 1\n", i / 60.0);
        Assert.True(rec.WaitForExit(TimeSpan.FromSeconds(10)));
        Assert.Equal(0, rec.DroppedFrames);
        Assert.Equal(10, rec.FramesWritten);
        Assert.Equal("test", RecordingMeta.TryRead(tmp.File("s.ahtel"))!.EndReason);
    }

    [Fact]
    public void Two_recordings_started_in_the_same_second_never_collide()
    {
        using var tmp = new TempDir();
        var frame = new TelemetryFrame(RecUtil.SmallLayout());
        var a = TelemetryRecorder.Create(tmp.Dir);
        var b = TelemetryRecorder.Create(tmp.Dir);
        for (int i = 0; i < 10; i++)
        {
            a.Write(frame, 1, () => "x: 1\n", i / 60.0);
            b.Write(frame, 1, () => "x: 1\n", i / 60.0);
        }
        a.Dispose();
        b.Dispose();
        Assert.Equal(RecorderState.Stopped, a.State);
        Assert.Equal(RecorderState.Stopped, b.State);
        Assert.Equal(2, Directory.GetFiles(tmp.Dir, "*.ahtel").Length);
    }
}

public class RecordingRecoveryTests
{
    public RecordingRecoveryTests() => Log.FilePath = null;

    [Fact]
    public void A_recording_left_unfinished_by_a_crash_is_recovered_at_the_next_start()
    {
        using var tmp = new TempDir();
        string good = tmp.File("source.ahtel");
        RecUtil.RecordScenario(good, "gt3-race", 30);
        var bytes = File.ReadAllBytes(good);

        // What a crash leaves: the ".part" with the data written so far, no end marker
        File.WriteAllBytes(tmp.File("crashed.ahtel.part"), bytes[..(bytes.Length * 2 / 3)]);
        // A crash right after creating the file: header only
        File.WriteAllBytes(tmp.File("empty.ahtel.part"), bytes[..20]);
        // A file a running recorder still writes: must not be touched
        string busy = tmp.File("busy.ahtel.part");
        File.WriteAllBytes(busy, bytes[..(bytes.Length / 2)]);

        int recovered;
        using (new FileStream(busy, FileMode.Open, FileAccess.Write, FileShare.Read))
            recovered = RecordingCatalog.RecoverIncomplete(tmp.Dir);

        Assert.Equal(1, recovered);
        Assert.True(File.Exists(tmp.File("crashed.ahtel")));
        Assert.False(File.Exists(tmp.File("crashed.ahtel.part")));
        Assert.False(File.Exists(tmp.File("empty.ahtel.part"))); // nothing playable in it
        Assert.True(File.Exists(busy));
        var meta = RecordingMeta.TryRead(tmp.File("crashed.ahtel"))!;
        Assert.False(meta.Complete);
        Assert.Contains("recovered", meta.EndReason);
        Assert.InRange(meta.Frames, 1, 30 * 60 - 1);

        var played = RecUtil.PlayAll(tmp.File("crashed.ahtel"));
        Assert.Equal(meta.Frames, played.Count); // plays exactly the frames that reached the disk
        Assert.DoesNotContain(RecordingCatalog.List(tmp.Dir), e => e.FileName.EndsWith(".part"));
    }

    [Fact]
    public void Recovery_leaves_files_written_since_the_app_started()
    {
        // The app passes its start time: a .part this run's recorder has just closed (about to rename it) is not taken
        using var tmp = new TempDir();
        string good = tmp.File("source.ahtel");
        RecUtil.RecordScenario(good, "gt3-race", 5);
        var bytes = File.ReadAllBytes(good);
        string part = tmp.File("fresh.ahtel.part");
        File.WriteAllBytes(part, bytes[..(bytes.Length / 2)]);
        var appStarted = DateTime.UtcNow.AddMinutes(-1);

        Assert.Equal(0, RecordingCatalog.RecoverIncomplete(tmp.Dir, default, appStarted));
        Assert.True(File.Exists(part));

        File.SetLastWriteTimeUtc(part, appStarted.AddMinutes(-10)); // left by an earlier run
        Assert.Equal(1, RecordingCatalog.RecoverIncomplete(tmp.Dir, default, appStarted));
        Assert.False(File.Exists(part));
        Assert.True(File.Exists(tmp.File("fresh.ahtel")));
    }
}

public class RecordingReaderHardeningTests
{
    public RecordingReaderHardeningTests() => Log.FilePath = null;

    private static string Write(TempDir tmp, string name, Action<BinaryWriter> body, byte version = 2)
    {
        string path = tmp.File(name);
        using var fs = File.Create(path);
        using var gz = new GZipStream(fs, CompressionLevel.Fastest);
        using var w = new BinaryWriter(gz, new UTF8Encoding(false));
        w.Write("AHTEL"u8);
        w.Write(version);
        body(w);
        return path;
    }

    private static void Layout(BinaryWriter w, int bufLen = 8, string name = "SessionTime", byte type = (byte)IrVarType.Double, int off = 0, int cnt = 1)
    {
        w.Write(RecordingFormat.KindLayout);
        w.Write(bufLen);
        w.Write(1);
        w.Write(name);
        w.Write(type);
        w.Write(off);
        w.Write(cnt);
    }

    private static InvalidDataException Rejects(string path)
    {
        using var r = RecordingReader.Open(path);
        long before = GC.GetAllocatedBytesForCurrentThread();
        var ex = Assert.Throws<InvalidDataException>(() => { while (r.Next() is not (RecordKind.End or RecordKind.Truncated)) { } });
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(allocated < 16 << 20, $"allocated {allocated / 1048576} MB before rejecting: {ex.Message}");
        return ex;
    }

    /// <summary>A 7-bit encoded length prefix, written raw (BinaryWriter.Write(string) would also write the bytes).</summary>
    private static void Length7(BinaryWriter w, uint len)
    {
        while (len >= 0x80) { w.Write((byte)(len | 0x80)); len >>= 7; }
        w.Write((byte)len);
    }

    [Fact]
    public void Claimed_huge_strings_are_rejected_before_anything_is_allocated()
    {
        using var tmp = new TempDir();
        var name = Write(tmp, "name.ahtel", w => { w.Write(RecordingFormat.KindLayout); w.Write(8); w.Write(1); Length7(w, 1_000_000_000); });
        Assert.Contains("limit", Rejects(name).Message);
        var yaml = Write(tmp, "yaml.ahtel", w => { Layout(w); w.Write(RecordingFormat.KindYaml); w.Write(1); Length7(w, 100_000_000); });
        Assert.Contains("limit", Rejects(yaml).Message);
        var bad7 = Write(tmp, "bad7.ahtel", w => { Layout(w); w.Write(RecordingFormat.KindYaml); w.Write(1); w.Write(new byte[] { 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x01 }); });
        Rejects(bad7);
    }

    [Theory]
    [InlineData("type", 9, 0, 1)]                        // no such irsdk type
    [InlineData("overflow", 5, 4, int.MaxValue / 2)]     // offset + count × 8 overflows 32 bits
    [InlineData("past-end", 4, 6, 1)]                    // a float at 6 ends at 10 > 8
    [InlineData("negative", 2, -4, 1)]
    [InlineData("zero-count", 2, 0, 0)]
    public void Variables_that_do_not_fit_the_buffer_are_rejected(string name, int type, int off, int cnt)
    {
        using var tmp = new TempDir();
        var path = Write(tmp, name + ".ahtel", w => Layout(w, 8, "V", (byte)type, off, cnt));
        Rejects(path);
    }

    [Fact]
    public void Duplicate_names_invalid_utf8_and_unknown_records_are_rejected()
    {
        using var tmp = new TempDir();
        var dup = Write(tmp, "dup.ahtel", w =>
        {
            w.Write(RecordingFormat.KindLayout); w.Write(8); w.Write(2);
            w.Write("A"); w.Write((byte)IrVarType.Int); w.Write(0); w.Write(1);
            w.Write("A"); w.Write((byte)IrVarType.Int); w.Write(4); w.Write(1);
        });
        Assert.Contains("twice", Rejects(dup).Message);
        var utf = Write(tmp, "utf.ahtel", w => { Layout(w); w.Write(RecordingFormat.KindYaml); w.Write(1); Length7(w, 3); w.Write(new byte[] { 0xC3, 0x28, 0xA0 }); });
        Assert.Contains("UTF-8", Rejects(utf).Message);
        var gapV1 = Write(tmp, "gapv1.ahtel", w => { Layout(w); w.Write(RecordingFormat.KindGap); w.Write(5); }, version: 1);
        Assert.Contains("kind", Rejects(gapV1).Message); // gap records do not exist in version 1
        var negGap = Write(tmp, "neggap.ahtel", w => { Layout(w); w.Write(RecordingFormat.KindGap); w.Write(-1); });
        Rejects(negGap);
        var future = Write(tmp, "future.ahtel", _ => { }, version: 9);
        Assert.Throws<InvalidDataException>(() => RecordingReader.Open(future).Dispose());
    }

    [Fact]
    public void A_decompression_bomb_of_records_without_frames_is_cut_off()
    {
        using var tmp = new TempDir();
        // ~100 MB of gap records after the header: compresses to almost nothing
        var path = Write(tmp, "bomb.ahtel", w =>
        {
            Layout(w);
            var chunk = new byte[5 * 4096];
            for (int i = 0; i < chunk.Length; i += 5) { chunk[i] = RecordingFormat.KindGap; chunk[i + 1] = 1; }
            for (int i = 0; i < 100_000_000 / chunk.Length; i++) w.Write(chunk);
        });
        Assert.True(new FileInfo(path).Length < 2_000_000);
        var sw = Stopwatch.StartNew();
        Assert.Contains("non-frame", Rejects(path).Message);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(20), $"took {sw.Elapsed.TotalSeconds:0.0} s");
    }

    [Fact]
    public void Garbage_after_the_end_marker_is_never_read()
    {
        using var tmp = new TempDir();
        var path = Write(tmp, "tail.ahtel", w =>
        {
            Layout(w);
            w.Write(RecordingFormat.KindFrame); w.Write(1); w.Write(0.0); w.Write(8); w.Write(new byte[8]);
            w.Write(RecordingFormat.KindEnd);
            w.Write(new byte[] { 0x42, 0x42, 0x42 });
        });
        var kinds = RecUtil.Kinds(path, out var r);
        r!.Dispose();
        Assert.Equal(new[] { RecordKind.Layout, RecordKind.Frame, RecordKind.End }, kinds);
    }

    [Fact]
    public void Broken_timestamps_play_at_60_Hz_and_a_tiny_looping_file_never_spins()
    {
        using var tmp = new TempDir();
        var path = Write(tmp, "ts.ahtel", w =>
        {
            Layout(w);
            foreach (double t in new[] { 5.0, double.NaN, 1e300, -1e300, 5.0, 4.0, 6.0, double.PositiveInfinity })
            {
                w.Write(RecordingFormat.KindFrame); w.Write(1); w.Write(t); w.Write(8); w.Write(new byte[8]);
            }
            w.Write(RecordingFormat.KindEnd);
        });
        var positions = new List<double>();
        using (var seq = new TelemetryPlaybackSource(path))
        {
            Assert.True(seq.TryConnect());
            while (seq.ReadNextImmediate(out var f) == FrameReadResult.NewFrame) positions.Add(seq.Position);
        }
        Assert.Equal(8, positions.Count);
        Assert.Equal(0, positions[0]);
        for (int i = 1; i < positions.Count; i++) Assert.True(positions[i] > positions[i - 1], $"position {i} does not advance");
        Assert.Equal(1.0, positions[6], 6); // a sane timestamp again (6.0 − 5.0 s)
        Assert.True(positions[^1] - positions[^2] < 0.02); // ∞ → one tick later

        using var pb = new TelemetryPlaybackSource(path) { Loop = true };
        Assert.True(pb.TryConnect());
        var sw = Stopwatch.StartNew();
        int reads = 0;
        while (sw.Elapsed < TimeSpan.FromSeconds(2.5)) { pb.ReadNext(20, out _); reads++; }
        Assert.InRange(pb.LoopCount, 1, 3); // at most one start-over per second
        Assert.True(reads < 2000, $"{reads} reads in 2.5 s: busy loop");
    }

    [Fact]
    public void Frames_before_any_layout_are_skipped_not_misread()
    {
        using var tmp = new TempDir();
        var path = Write(tmp, "nolayout.ahtel", w =>
        {
            w.Write(RecordingFormat.KindFrame); w.Write(1); w.Write(0.0); w.Write(8); w.Write(new byte[8]);
            Layout(w);
            w.Write(RecordingFormat.KindFrame); w.Write(2); w.Write(0.1); w.Write(8); w.Write(BitConverter.GetBytes(12.5));
            w.Write(RecordingFormat.KindEnd);
        });
        using var pb = new TelemetryPlaybackSource(path);
        Assert.True(pb.TryConnect());
        Assert.Equal(FrameReadResult.NoNewData, pb.ReadNextImmediate(out var f0));
        Assert.Null(f0);
        Assert.Equal(FrameReadResult.NewFrame, pb.ReadNextImmediate(out var f1));
        Assert.Equal(12.5, f1!.ReadDouble("SessionTime"));
    }
}

public class PlaybackSeekTests
{
    public PlaybackSeekTests() => Log.FilePath = null;

    /// <summary>
    /// The core claim of seeking: the state after a seek is the state sequential playback has at that point —
    /// fuel history, pit counts, best laps, positions, lap relations, session state — and it stays identical for
    /// every following frame (hidden state included). Backward seeks, forward seeks and chained seeks.
    /// </summary>
    [Fact]
    public void Seeking_rebuilds_exactly_the_state_of_sequential_playback()
    {
        using var tmp = new TempDir();
        string path = tmp.File("seek.ahtel");
        RecUtil.RecordScenario(path, "pit-refuel", 560);

        // Reference: sequential playback, fingerprints kept around each seek target (and the last frame)
        double[] targets = { 330, 120, 250, 520, 335, 0 };
        var seq = RecUtil.PlayAll(path, pos => pos >= 555 || targets.Any(t => pos >= t - 0.05 && pos <= t + 5.2));
        Assert.True(seq[^1].Pos > 555);
        var bestPit = seq[^1].Snap.Standings.SelectMany(g => g.Drivers).Max(d => d.PitStops);
        Assert.True(bestPit >= 1, "the recording must contain a pit stop for the test to cover pit state");
        Assert.True(seq[^1].Snap.Fuel.CleanLaps > 0);

        var builder = new SnapshotBuilder();
        var opt = new BuildOptions();
        using var pb = new TelemetryPlaybackSource(path);
        Assert.True(pb.TryConnect());
        pb.Pause(); // seeking works the same while paused

        void Seek(double target, bool backwards)
        {
            if (backwards)
            {
                builder.Reset();
                pb.Restart();
            }
            TelemetrySnapshot? last = null;
            while (!PlaybackSeek.Advance(pb, builder, opt, target, TimeSpan.FromMilliseconds(20), ref last)) { }
            pb.SetPlayhead(target);
            int idx = seq.FindLastIndex(p => p.Pos <= target);
            Assert.True(last != null || !backwards);
            if (last != null) Assert.Equal(seq[idx].Fp, RecUtil.Fingerprint(last));
            // …and every following frame matches too (no state from the future, nothing missing from the past)
            for (int k = 1; k <= 300 && idx + k < seq.Count; k++)
            {
                Assert.Equal(FrameReadResult.NewFrame, pb.ReadNextImmediate(out var f));
                builder.UpdateSessionInfo(pb.SessionInfoVersion, pb.GetSessionInfoYaml);
                var s = builder.Build(f!, opt)!;
                if (seq[idx + k].Fp != RecUtil.Fingerprint(s))
                    Assert.Fail($"after seeking to {target:0.0} s the frame at {seq[idx + k].Pos:0.000} s differs from sequential playback");
            }
        }

        Seek(330, backwards: false);   // forward from the start, past the player's stop (lap 3)
        Seek(120, backwards: true);    // back before it
        Seek(250, backwards: false);   // forward from 130 s
        Seek(520, backwards: false);   // across the player's and car 2's stops
        Seek(335, backwards: true);    // back into the middle of the stop sequence
        Seek(0, backwards: true);      // the very first frame
    }

    [Fact]
    public void The_frame_rate_falls_to_zero_while_paused()
    {
        using var tmp = new TempDir();
        string path = tmp.File("fps.ahtel");
        RecUtil.RecordScenario(path, "gt3-race", 30);
        var svc = new TelemetryService(new TelemetryConfig { Source = SourceChoice.Playback, PlaybackFile = path, SimulationSpeed = 1, PlaybackLoop = false },
            new TelemetryServiceOptions { DisableTrackMap = true, IdlePublishSeconds = 0.05 });
        TelemetrySnapshot? last = null;
        svc.SnapshotReady += s => Volatile.Write(ref last, s);
        try
        {
            svc.Start();
            bool Wait(Func<TelemetrySnapshot, bool> cond, double seconds)
            {
                var sw = Stopwatch.StartNew();
                while (sw.Elapsed.TotalSeconds < seconds)
                {
                    var s = Volatile.Read(ref last);
                    if (s != null && cond(s)) return true;
                    Thread.Sleep(10);
                }
                return false;
            }

            // A real rate first (a 60 Hz file at 1×), so a stuck value cannot pass as zero
            Assert.True(Wait(s => s.Diagnostics is { SourceFps: > 40 and < 80 }, 6), $"no frame rate while playing: {Volatile.Read(ref last)?.Diagnostics?.SourceFps}");
            svc.SendPlaybackCommand(new PlaybackCommand(PlaybackCommandKind.Pause));
            // Nothing is delivered while paused: the dashboard must say so, not keep the last busy second
            Assert.True(Wait(s => s.IsHeld && s.Diagnostics is { SourceFps: 0 }, 4), $"the frame rate stayed at {Volatile.Read(ref last)?.Diagnostics?.SourceFps} while paused");
        }
        finally
        {
            svc.Dispose();
        }
    }

    [Fact]
    public void Service_commands_pause_seek_stop_and_play_a_finished_file_again()
    {
        using var tmp = new TempDir();
        string path = tmp.File("svc.ahtel");
        RecUtil.RecordScenario(path, "gt3-race", 60);

        var svc = new TelemetryService(new TelemetryConfig { Source = SourceChoice.Playback, PlaybackFile = path, SimulationSpeed = 16, PlaybackLoop = false },
            new TelemetryServiceOptions { DisableTrackMap = true, IdlePublishSeconds = 0.05 });
        TelemetrySnapshot? last = null;
        svc.SnapshotReady += s => Volatile.Write(ref last, s);
        try
        {
            svc.Start();
            bool Wait(Func<TelemetrySnapshot, bool> cond, double seconds = 10)
            {
                var sw = Stopwatch.StartNew();
                while (sw.Elapsed.TotalSeconds < seconds)
                {
                    var s = Volatile.Read(ref last);
                    if (s != null && cond(s)) return true;
                    Thread.Sleep(10);
                }
                return false;
            }

            Assert.True(Wait(s => s.Playback is { Position: > 5 }), "playback did not start");
            Assert.Equal("FILE PLAYBACK", ApexHUD.Core.Theme.LabTheme.ModeLabel(Volatile.Read(ref last)!));
            Assert.Equal("FILE PLAYBACK", ApexHUD.Core.Theme.LabTheme.ModeBadge(Volatile.Read(ref last)!));

            svc.SendPlaybackCommand(new PlaybackCommand(PlaybackCommandKind.Pause));
            Assert.True(Wait(s => s.IsHeld && s.Playback!.Paused), "pause not reflected");
            double held = Volatile.Read(ref last)!.Playback!.Position;
            Thread.Sleep(300);
            var p = Volatile.Read(ref last)!;
            Assert.True(p.IsHeld);
            Assert.Equal(held, p.Playback!.Position); // frozen, not advancing and not stale
            Assert.Equal(DataFreshness.Fresh, p.Freshness);
            Assert.Equal("FILE PLAYBACK · PAUSED", ApexHUD.Core.Theme.LabTheme.ModeBadge(p)); // the overlays say why nothing moves

            svc.SendPlaybackCommand(new PlaybackCommand(PlaybackCommandKind.Seek, 2.0));
            Assert.True(Wait(s => s.Playback is { SeekCount: 1, Seeking: false }), "seek did not finish");
            Assert.InRange(Volatile.Read(ref last)!.Playback!.Position, 1.9, 2.0001);
            Assert.True(Volatile.Read(ref last)!.Playback!.Paused, "a seek keeps the pause");

            svc.SendPlaybackCommand(new PlaybackCommand(PlaybackCommandKind.Play));
            Assert.True(Wait(s => s.Playback is { Ended: true }, 15), "did not reach the end"); // 60 s at 16× ≈ 4 s
            Assert.True(Wait(s => s.IsHeld), "the end holds the last frame");
            Assert.Equal("FILE PLAYBACK · END", ApexHUD.Core.Theme.LabTheme.ModeBadge(Volatile.Read(ref last)!));

            svc.SendPlaybackCommand(new PlaybackCommand(PlaybackCommandKind.Play)); // at the end: starts over
            Assert.True(Wait(s => s.Playback is { Ended: false, Position: < 30 } && !s.IsHeld), "play at the end did not start over");

            svc.SendPlaybackCommand(new PlaybackCommand(PlaybackCommandKind.Stop));
            Assert.True(Wait(s => s.Playback is { Paused: true, Seeking: false } && s.Playback.Position < 0.05 && s.Playback.SeekCount >= 3), "stop did not return to the start");
        }
        finally
        {
            svc.Dispose();
        }
    }
}

public class RecordingAnonymizerTests
{
    public RecordingAnonymizerTests() => Log.FilePath = null;

    [Fact]
    public void Personal_values_are_replaced_consistently_and_everything_else_is_kept()
    {
        string yaml = string.Join("\r\n", new[]
        {
            "WeekendInfo:",
            " TrackDisplayName: Spa-Francorchamps",
            " SessionID: 123456",
            " SubSessionID: 654321",
            " LeagueID: 0",
            "DriverInfo:",
            " DriverCarIdx: 1",
            " DriverUserID: 222",
            " DriverSetupName: john_smith_quali.sto",
            " Drivers:",
            " - CarIdx: 0",
            "   UserName: Pace Car",
            "   UserID: -1",
            "   TeamName: Pace Car",
            " - CarIdx: 1",
            "   UserName: \"John Smith\"",
            "   AbbrevName: \"Smith, J\"",
            "   Initials: JS",
            "   UserID: 222",
            "   TeamID: 0",
            "   TeamName: John Smith",
            "   CarNumber: \"7\"",
            "   IRating: 2500",
            "   ClubName: Benelux",
            "   ClubID: 12",
            "   CarDesignStr: 1,ff0000,00ff00",
            " - CarIdx: 2",
            "   UserName: Ann Lee",
            "   UserID: 333",
            "RadioInfo:",
            "   - FrequencyNum: 1",
            "     FrequencyName: \"@DRIVERS\"",
            "   - FrequencyNum: 2",
            "     FrequencyName: Smith Racing Team",
            ""
        });
        var map = new RecordingAnonymizer.Pseudonyms();
        string a = RecordingAnonymizer.ScrubYaml(yaml, map);
        foreach (var personal in new[] { "John Smith", "Smith, J", "JS", "222", "333", "Ann Lee", "123456", "654321", "john_smith", "Benelux", "ff0000", "Smith Racing" })
            Assert.DoesNotContain(personal, a);
        foreach (var kept in new[] { "Spa-Francorchamps", "UserName: Pace Car", "UserID: -1", "TeamID: 0", "LeagueID: 0", "CarNumber: \"7\"", "IRating: 2500", "@DRIVERS", "DriverCarIdx: 1" })
            Assert.Contains(kept, a);
        Assert.Contains("UserName: Driver 1", a);
        Assert.Contains("UserName: Driver 2", a);
        Assert.Equal(yaml.Split("\r\n").Length, a.Split("\r\n").Length); // line structure (and CRLF) kept
        // The same person is the same pseudonym in the next SessionInfo version
        string again = RecordingAnonymizer.ScrubYaml(yaml, map);
        Assert.Equal(a, again);
        Assert.Contains("DriverUserID: 900000001", a);
        Assert.Contains("   UserID: 900000001", a); // the player's own entry maps to the same fake ID
    }

    [Fact]
    public void An_anonymized_copy_replays_identically_and_holds_no_original_names()
    {
        using var tmp = new TempDir();
        string src = tmp.File("orig.ahtel");
        RecUtil.RecordScenario(src, "multiclass", 90);
        string dst = tmp.File("shared.ahtel");
        var export = RecordingAnonymizer.Export(src, dst);
        Assert.Equal(dst, export.Path);
        var meta = export.Meta;
        Assert.True(meta.Anonymized);
        Assert.True(meta.Complete);
        Assert.True(RecordingMeta.TryRead(dst)!.Anonymized);
        // Never over an existing file: a second export of the same name goes next to it
        var second = RecordingAnonymizer.Export(src, dst);
        Assert.Equal(tmp.File("shared (2).ahtel"), second.Path);
        Assert.Equal(new FileInfo(dst).Length, new FileInfo(second.Path).Length);

        var sim = ScenarioLibrary.Create("multiclass").Create();
        var names = sim.Cars.Select(c => c.Name).ToList();
        // Every SessionInfo version in the copy
        using (var r = RecordingReader.Open(dst))
        {
            int yamls = 0;
            RecordKind k;
            while ((k = r.Next()) is not (RecordKind.End or RecordKind.Truncated))
            {
                if (k != RecordKind.Yaml) continue;
                yamls++;
                foreach (var n in names) Assert.DoesNotContain(n, r.Yaml);
                for (int i = 0; i < sim.Cars.Count; i++) Assert.DoesNotContain("UserID: " + (100000 + i), r.Yaml);
            }
            Assert.True(yamls > 0);
        }

        // Identical race data; only the names differ
        var a = RecUtil.PlayAll(src);
        var b = RecUtil.PlayAll(dst);
        Assert.Equal(a.Count, b.Count);
        static string NoNames(TelemetrySnapshot s) => string.Join("|",
            s.Relative.Select(r => $"{r.CarIdx}:{r.GapSeconds:0.000}:{r.LapRelation}:{r.GapSource}"),
            string.Join(",", s.Standings.SelectMany(g => g.Drivers).Select(d => $"{d.CarIdx}:{d.ClassPosition}:{d.GapToLeaderSeconds:0.000}:{d.PitStops}")),
            s.Fuel.FuelLevelLiters, s.Session.CurrentLap, s.State);
        for (int i = 0; i < a.Count; i += 37) Assert.Equal(NoNames(a[i].Snap), NoNames(b[i].Snap));
        Assert.Contains(b[^1].Snap.Standings.SelectMany(g => g.Drivers), d => d.DriverName.StartsWith("Driver ", StringComparison.Ordinal));
        Assert.DoesNotContain(b[^1].Snap.Standings.SelectMany(g => g.Drivers), d => names.Contains(d.DriverName));
    }
}

public class LogAndReportTests
{
    public LogAndReportTests() => Log.FilePath = null;

    [Fact]
    public void Repeated_messages_differing_only_in_numbers_are_rate_limited()
    {
        string area = "T" + Guid.NewGuid().ToString("N")[..8].Replace('0', 'a').Replace('1', 'b');
        var lines = new List<string>();
        void Sink(string l) { if (l.Contains(area)) lock (lines) lines.Add(l); }
        Log.MessageLogged += Sink;
        try
        {
            for (int i = 0; i < 60; i++) Log.Warn(area, $"frame {i} failed after {i * 3} ms", rateLimitSeconds: 0.3);
            Assert.Single(lines);
            Thread.Sleep(350);
            Log.Warn(area, "frame 99 failed after 1 ms", rateLimitSeconds: 0.3);
            Assert.Equal(2, lines.Count);
            Assert.Contains("+59 similar suppressed", lines[1]);
            for (int i = 0; i < 60; i++) Log.Info(area, $"tick {i}");
            Assert.Equal(3, lines.Count); // INFO is limited too
        }
        finally { Log.MessageLogged -= Sink; }
    }

    [Fact]
    public void The_rate_limit_table_stays_bounded()
    {
        var rng = new Random(1);
        for (int i = 0; i < 3000; i++)
        {
            var letters = new string(Enumerable.Range(0, 12).Select(_ => (char)('a' + rng.Next(26))).ToArray());
            Log.Warn("Bound", "distinct " + letters);
        }
        Assert.True(Log.RateLimitEntries <= 512, $"{Log.RateLimitEntries} entries");
    }

    [Fact]
    public void A_flood_of_distinct_messages_does_not_lose_a_pending_suppressed_count()
    {
        // Regression: a full table used to be cleared, so the "(+N similar suppressed)" of a repeating problem vanished
        string area = "P" + new string(Guid.NewGuid().ToString("N").Where(char.IsLetter).Take(8).ToArray());
        var lines = new List<string>();
        void Sink(string l) { if (l.Contains(area)) lock (lines) lines.Add(l); }
        Log.MessageLogged += Sink;
        try
        {
            for (int i = 0; i < 10; i++) Log.Warn(area, "disk slow", rateLimitSeconds: 0.5);
            var rng = new Random(2);
            for (int i = 0; i < 2000; i++)
                Log.Warn("Flood", "distinct " + new string(Enumerable.Range(0, 12).Select(_ => (char)('a' + rng.Next(26))).ToArray()));
            Thread.Sleep(550);
            Log.Warn(area, "disk slow", rateLimitSeconds: 0.5);
            Assert.Equal(2, lines.Count);
            Assert.Contains("+9 similar suppressed", lines[1]);
        }
        finally { Log.MessageLogged -= Sink; }
    }

    [Fact]
    public void Log_lines_never_contain_the_user_profile_path()
    {
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string? seen = null;
        void Sink(string l) { if (l.Contains("ProfileTest")) seen = l; }
        Log.MessageLogged += Sink;
        try
        {
            Log.Warn("ProfileTest", $"Could not open {profile}\\AppData\\Roaming\\ApexHUD\\x.ahtel and D:\\Users\\someone\\y.txt");
        }
        finally { Log.MessageLogged -= Sink; }
        Assert.NotNull(seen);
        Assert.DoesNotContain(profile, seen!, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("%USERPROFILE%\\AppData", seen);
        Assert.DoesNotContain("someone", seen);
    }

    [Fact]
    public void The_diagnostic_report_contains_no_personal_data()
    {
        using var tmp = new TempDir();
        string path = tmp.File("session-20261205-201500.ahtel");
        RecUtil.RecordScenario(path, "multiclass", 20);
        var played = RecUtil.PlayAll(path);
        var snap = played[^1].Snap.ShallowCopy();
        snap.Source = DataSourceKind.Playback; // as the service marks a played snapshot
        snap.IsDemo = true;
        snap.Diagnostics = new PipelineDiagnostics { YamlLastError = $"v3: parse error in {Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)}\\x" };
        snap.Playback = new PlaybackStatus(Path.GetFileName(path), 12, 20, false, false, true, 1, false, double.NaN, 0, 100, 0, 2, true,
            "damaged in " + path, false);
        snap.Recording = new RecordingStatus(RecorderState.Stopped, Path.GetFileName(path), 1000, 5, 300, 0, 1, false,
            "write error: access denied to " + path);
        Log.Warn("ReportTest", "Cannot open recording " + path);
        var sampler = new ProcessSampler();
        sampler.Sample();
        // The settings as the app summarizes them: the playback file (a path under the user profile) and the monitor
        // device names must not reach the report
        var settings = new ApexHUD.Core.Settings.AppSettings { DemoMode = true, DemoSource = "Playback", PlaybackFile = path, RecordLiveTelemetry = true };
        settings.AllowedMonitorDevices.Add(@"\\.\DISPLAY-PRIVATE-7");
        ApexHUD.Core.Settings.LayoutProfiles.EnsureProfiles(settings);
        ApexHUD.Core.Settings.LayoutProfiles.Rename(settings, settings.ActiveProfile, "Профиль PRIVATE-NAME"); // typed by the user
        ApexHUD.Core.Settings.LayoutProfiles.Create(settings, "GT3 Sprint");
        var summary = DiagnosticReport.SettingsSummary(settings, settings.Widgets.Keys);
        var report = DiagnosticReport.Build(new DiagnosticContext
        {
            Snapshot = snap, Process = sampler, OpenWindows = 7, VisibleWidgets = 3, EnabledWidgets = 5, Monitors = 2,
            ActiveProfile = DiagnosticReport.ProfileSummary(settings),
            Settings = summary
        });
        Assert.Contains("демо: Playback", report);
        Assert.Contains("Виджет Relative", report);
        Assert.DoesNotContain("DISPLAY-PRIVATE", report);
        Assert.DoesNotContain("PRIVATE-NAME", report);
        Assert.Contains("1 из 2 · своя раскладка · автопереключение вкл.", report);
        Assert.DoesNotContain(tmp.Dir, report, StringComparison.OrdinalIgnoreCase);

        var sim = ScenarioLibrary.Create("multiclass").Create();
        foreach (var c in sim.Cars)
        {
            Assert.DoesNotContain(c.Name, report);
            Assert.DoesNotContain((100000 + c.Idx).ToString(), report);
        }
        Assert.DoesNotContain(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), report, StringComparison.OrdinalIgnoreCase);
        if (Environment.UserName.Length >= 3) Assert.DoesNotContain(Environment.UserName, report, StringComparison.OrdinalIgnoreCase);
        if (Environment.MachineName.Length >= 3) Assert.DoesNotContain(Environment.MachineName, report, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("session-20261205", report); // no file names
        Assert.Contains("FILE PLAYBACK", report);
        Assert.Contains("ReportTest", report); // recent warnings are included, sanitized
    }

    /// <summary>
    /// How fast a seek rebuilds a recording (a seek processes every frame from the start up to the target, so its time
    /// grows with the target). Measured, written to TestResults/seek-perf.json; the assertion only catches a collapse
    /// (slower than 10x real time), not a regression of a few per cent.
    /// </summary>
    [Fact]
    public void Seek_rebuild_speed_is_measured()
    {
        using var tmp = new TempDir();
        string path = tmp.File("long.ahtel");
        RecUtil.RecordScenario(path, "endurance", 900); // 15 min at 60 Hz
        var builder = new SnapshotBuilder();
        var opt = new BuildOptions(); // what the service uses for a recording
        using var pb = new TelemetryPlaybackSource(path);
        Assert.True(pb.TryConnect());
        pb.Pause();

        TelemetrySnapshot? last = null;
        long before = pb.FramesRead;
        long alloc0 = GC.GetAllocatedBytesForCurrentThread();
        var sw = Stopwatch.StartNew();
        while (!PlaybackSeek.Advance(pb, builder, opt, 890, TimeSpan.FromMilliseconds(50), ref last)) { }
        sw.Stop();
        long frames = pb.FramesRead - before;
        long allocated = GC.GetAllocatedBytesForCurrentThread() - alloc0;

        Assert.NotNull(last);
        Assert.True(frames > 50_000, $"{frames} frames rebuilt"); // 890 s at 60 Hz = 53 400
        double framesPerSecond = frames / sw.Elapsed.TotalSeconds;
        string dir = Path.Combine(AppContext.BaseDirectory, "TestResults");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "seek-perf.json"), JsonSerializer.Serialize(new
        {
            targetSeconds = 890,
            frames,
            elapsedMs = Math.Round(sw.Elapsed.TotalMilliseconds, 1),
            framesPerSecond = Math.Round(framesPerSecond),
            realTimeFactor = Math.Round(framesPerSecond / 60.0, 1),
            allocBytesPerFrame = allocated / Math.Max(1, frames),
#if DEBUG
            build = "Debug",
#else
            build = "Release",
#endif
        }, new JsonSerializerOptions { WriteIndented = true }));
        Assert.True(framesPerSecond > 600, $"a seek rebuilds {framesPerSecond:0} frames/s — slower than 10x real time");
    }

    [Fact]
    public void Overview_session_line_shows_only_what_iRacing_gives()
    {
        string Line(SessionHeaderTelemetry h) => ApexHUD.Windows.HubWindow.SessionLine(h);
        var race = new SessionHeaderTelemetry { SessionType = "Race", IsRaceSession = true, CurrentLap = 5, TotalLaps = 20, HasTimeLimit = false };
        Assert.Equal("Гонка · круг 5 из 20", Line(race));
        race.TotalLaps = 0; // timed race: iRacing gives no lap total
        race.HasTimeLimit = true;
        race.TimeRemainingSeconds = 754;
        Assert.Equal("Гонка · круг 5 · осталось 12:34", Line(race));
        race.SessionState = 5; // checkered: no lap or clock any more
        Assert.Equal("Гонка · финиш", Line(race));

        var quali = new SessionHeaderTelemetry { SessionType = "Lone Qualify", IsRaceSession = false, IsQualifySession = true, TimeRemainingSeconds = 0, IsOfficial = true };
        Assert.Equal("Квалификация · официальная", Line(quali)); // lap 0, clock 0: nothing invented
        Assert.Equal("Практика · круг 2", Line(new SessionHeaderTelemetry { SessionType = "Practice", IsRaceSession = false, CurrentLap = 2, HasTimeLimit = false }));
        Assert.Equal("—", Line(new SessionHeaderTelemetry())); // "WAIT": no session yet
    }

    [Fact]
    public void Dashboard_rows_say_what_the_numbers_are()
    {
        var playing = new TelemetrySnapshot { IsConnected = true, IsDemo = true, Source = DataSourceKind.Playback, Diagnostics = new PipelineDiagnostics() };
        string Row(DiagnosticContext c, string label) => DiagnosticReport.Rows(c).Single(r => r.Label == label).Value;

        // Recording switched on while a file plays: waiting for live iRacing, not "off"
        Assert.Equal("включена — ждёт live iRacing (сейчас выбран демо-источник)", Row(new DiagnosticContext { Snapshot = playing, RecordLiveEnabled = true }, "Запись"));
        Assert.Equal("выключена", Row(new DiagnosticContext { Snapshot = playing, RecordLiveEnabled = false }, "Запись"));
        var live = new TelemetrySnapshot { IsConnected = true, Source = DataSourceKind.Live, Diagnostics = new PipelineDiagnostics() };
        Assert.Equal("включена — ждёт данных iRacing", Row(new DiagnosticContext { Snapshot = live, RecordLiveEnabled = true }, "Запись"));
        live.Diagnostics.RecorderStatus = "Recording could not start (see log)";
        Assert.Equal(("не запустилась (подробности в журнале)", true), DiagnosticReport.RecorderIdleState(true, live));

        // The file's own totals (metadata), not the frames read since the last reopen
        playing.Playback = new PlaybackStatus("x.ahtel", 0, 120, true, false, false, 1, false, double.NaN, 3, 1, 0, 2, true, null, false,
            FileFrames: 7199, FileDroppedFrames: 12);
        Assert.Equal("формат v2 · кадров в файле 7 199 · пропущено при записи 12", Row(new DiagnosticContext { Snapshot = playing }, "Файл записи"));
        Assert.Contains("вместе с перемоткой", Row(new DiagnosticContext { Snapshot = playing }, "Кадров обработано"));

        // Every widget hidden: the dashboard says why; no row while they may show
        Assert.DoesNotContain(DiagnosticReport.Rows(new DiagnosticContext { Snapshot = playing }), r => r.Label == "Все виджеты скрыты");
        Assert.Equal("окно iRacing не видно", Row(new DiagnosticContext { Snapshot = playing, OverlaysHiddenReason = "окно iRacing не видно" }, "Все виджеты скрыты"));

        // Russian number format: "4,531" would read as a decimal
        Assert.Equal("4 531", DiagnosticReport.Count(4531));
        Assert.Equal("1 234 567", DiagnosticReport.Count(1234567));
        Assert.Equal("0", DiagnosticReport.Count(0));
        Assert.Equal("0:00:29", DiagnosticReport.Uptime(TimeSpan.FromSeconds(29)));

        // Last frame age: the published age plus the time since publishing; a paused file says so
        var t0 = new DateTime(2026, 12, 5, 20, 0, 0, DateTimeKind.Utc);
        var stale = new TelemetrySnapshot { IsConnected = true, Freshness = DataFreshness.Stale, DataAgeSeconds = 3.5, TimestampUtc = t0 };
        Assert.Equal("4.25 с назад", DiagnosticReport.LastFrameAge(stale, t0.AddSeconds(0.75)));
        Assert.Equal("пауза — новые кадры не читаются", DiagnosticReport.LastFrameAge(new TelemetrySnapshot { IsConnected = true, IsHeld = true }, t0));
        Assert.Equal("—", DiagnosticReport.LastFrameAge(new TelemetrySnapshot { IsConnected = false }, t0));
        Assert.Equal("27:04:05", DiagnosticReport.Uptime(new TimeSpan(1, 3, 4, 5)));
    }
}
