using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text;
using ApexHUD.Core.Diagnostics;
using ApexHUD.Core.Telemetry;
using ApexHUD.Core.Telemetry.Replay;
using ApexHUD.Core.Telemetry.Sdk;

namespace ApexHUD.Tests.RaceControl.Replay;

/// <summary>
/// RPL-05 (DL-029): integrity of the phase-2 telemetry recording (*.ahtel).
/// <list type="bullet">
/// <item>defect 1 — frames dropped after the last written frame get a gap record in the file, right before the end marker;</item>
/// <item>defect 2 — frames still queued when the writer stops (a limit, a write error, low disk space) count as dropped;</item>
/// <item>a normal finish keeps received = written + dropped: in the counters, in the file (<see cref="RecordingCatalog.Scan"/>
/// and an independent record parser below) and in the metadata;</item>
/// <item>a write error, a full disk, a killed process or a final gap record that cannot be written leave the recording
/// incomplete in the file, the metadata and the catalog;</item>
/// <item>DL-038: a Dispose that returns at its limit while the writer still works leaves the recording unfinished
/// everywhere until the writer ends; the writer thread ends and no file handle stays open (also after that limit and
/// after a failure inside <c>RecordingFileWriter.Finish</c>); the diagnostic report names what can drop frames.</item>
/// </list>
/// The disk is never really filled: faults are injected at the recorder's write steps
/// (<see cref="RecordingLimits.OnWriterStep"/>), and the writer is held by events, not by sleeping.
/// Expected numbers are worked out by hand from the queue size and the scenario (12 §3 (б), (в));
/// docs/race-control/results/recorder-integrity.md §3 lists each test.
/// </summary>
public class RecorderIntegrityTests
{
    private static readonly TimeSpan Liveness = TimeSpan.FromSeconds(10); // never part of an assertion
    private const string Yaml = "WeekendInfo:\n TrackDisplayName: Synthetic Track\n";
    private const int DiskFullHResult = unchecked((int)0x80070070); // ERROR_DISK_FULL

    public RecorderIntegrityTests() => Log.FilePath = null;

    // ------------------------------------------------------------------ independent oracle

    /// <summary>
    /// Records of an *.ahtel file read by hand from the documented byte layout (RecordingFormat summary: gzip,
    /// "AHTEL" + version, 1 layout, 2 yaml, 3 frame, 4 gap, 0xFF end), without <see cref="RecordingReader"/>.
    /// Kind 0 = the data stops without an end marker. Value: gap size for gaps, frame count before it otherwise.
    /// </summary>
    private static List<(int Kind, long Value)> Records(string path)
    {
        var list = new List<(int, long)>();
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var gz = new GZipStream(fs, CompressionMode.Decompress);
        using var r = new BinaryReader(gz, Encoding.UTF8);
        Assert.Equal("AHTEL", Encoding.ASCII.GetString(r.ReadBytes(5)));
        Assert.Equal(2, r.ReadByte());
        long frames = 0;
        try
        {
            while (true)
            {
                int kind = gz.ReadByte();
                if (kind < 0) { list.Add((0, frames)); return list; }
                switch (kind)
                {
                    case 1:
                        r.ReadInt32();
                        int count = r.ReadInt32();
                        for (int i = 0; i < count; i++) { r.ReadString(); r.ReadByte(); r.ReadInt32(); r.ReadInt32(); }
                        list.Add((1, frames));
                        break;
                    case 2:
                        r.ReadInt32();
                        r.ReadString();
                        list.Add((2, frames));
                        break;
                    case 3:
                        r.ReadInt32();
                        r.ReadDouble();
                        int len = r.ReadInt32();
                        if (r.ReadBytes(len).Length != len) throw new EndOfStreamException();
                        list.Add((3, frames++));
                        break;
                    case 4:
                        list.Add((4, r.ReadInt32()));
                        break;
                    case 0xFF:
                        list.Add((0xFF, frames));
                        return list;
                    default:
                        throw new InvalidDataException($"record kind {kind}");
                }
            }
        }
        catch (EndOfStreamException)
        {
            list.Add((0, frames));
            return list;
        }
        catch (InvalidDataException)
        {
            list.Add((0, frames)); // a cut-off compressed stream: the data stops here
            return list;
        }
    }

    private static long FramesIn(List<(int Kind, long Value)> recs) => recs.Count(x => x.Kind == 3);
    private static long GapsIn(List<(int Kind, long Value)> recs) => recs.Where(x => x.Kind == 4).Sum(x => x.Value);

    private static void WriteFrames(TelemetryRecorder rec, TelemetryFrame frame, int from, int to)
    {
        for (int i = from; i < to; i++)
        {
            frame.Write("SessionTime", i / 60.0);
            rec.Write(frame, 1, () => Yaml, i / 60.0);
        }
    }

    /// <summary>Holds the recorder thread on its <paramref name="stallAt"/>-th item until released (a stalled disk);
    /// optionally throws <paramref name="fault"/> at a step.</summary>
    private sealed class Disk : IDisposable
    {
        public readonly ManualResetEventSlim Stalled = new(false), Released = new(false);
        private int _items;
        public int StallAt { get; init; } = 1;
        public int FailAtItem { get; init; } = -1;
        public RecorderStep? FailStep { get; init; }
        public Func<Exception> Fault { get; init; } = () => new IOException("injected write error");

        public void OnStep(RecorderStep step)
        {
            if (step == RecorderStep.Item)
            {
                int n = Interlocked.Increment(ref _items);
                if (n == FailAtItem) throw Fault();
                if (n == StallAt)
                {
                    Stalled.Set();
                    Released.Wait(Liveness);
                }
                return;
            }
            if (step == FailStep) throw Fault();
        }

        public void Dispose()
        {
            Released.Set();
            Stalled.Dispose();
            Released.Dispose();
        }
    }

    /// <summary>Stalls the writer on the layout item, offers 50 frames (4 fit the queue), then stops before the disk
    /// recovers: frames 4…49 are dropped after frame 3, the last one written.</summary>
    private static TelemetryRecorder TrailingDropScenario(string path, Disk disk)
    {
        var frame = new TelemetryFrame(RecUtil.SmallLayout());
        var rec = TelemetryRecorder.CreateAt(path, new RecordingLimits { QueueFrames = 4, OnWriterStep = disk.OnStep });
        WriteFrames(rec, frame, 0, 1);
        Assert.True(disk.Stalled.Wait(Liveness), "the recorder thread did not take the first item");
        WriteFrames(rec, frame, 1, 50);
        rec.Stop("test stop");
        WriteFrames(rec, frame, 50, 60); // refused: the recorder is closing (neither received nor dropped)
        disk.Released.Set();
        Assert.True(rec.WaitForExit(Liveness), "the recorder thread did not finish");
        return rec;
    }

    // ------------------------------------------------------------------ defect 1 and the normal finish

    [Fact]
    public void Frames_dropped_after_the_last_written_frame_get_a_gap_record_right_before_the_end_marker()
    {
        using var tmp = new TempDir();
        using var disk = new Disk();
        string path = tmp.File("trailing.ahtel");
        var rec = TrailingDropScenario(path, disk);

        Assert.Equal(RecorderState.Stopped, rec.State);
        Assert.Equal(50, rec.FramesReceived);
        Assert.Equal(4, rec.FramesWritten);
        Assert.Equal(46, rec.DroppedFrames);

        // The file itself: layout, SessionInfo, 4 frames, one gap of 46, end marker
        var recs = Records(path);
        Assert.Equal(new[] { 1, 2, 3, 3, 3, 3, 4, 0xFF }, recs.Select(x => x.Kind));
        Assert.Equal(46, recs[^2].Value);

        var scan = RecordingCatalog.Scan(path)!;
        Assert.True(scan.Complete);
        Assert.Equal(4, scan.Frames);
        Assert.Equal(46, scan.DroppedFrames);
        var meta = RecordingMeta.TryRead(path)!;
        Assert.True(meta.Complete);
        Assert.Equal(4, meta.Frames);
        Assert.Equal(46, meta.DroppedFrames);
        Assert.Equal("Synthetic Track", meta.Track);
        Assert.True(Assert.Single(RecordingCatalog.List(tmp.Dir)).Meta!.Complete);

        // Playback sees the same loss
        using var pb = new TelemetryPlaybackSource(path) { Unpaced = true };
        Assert.True(pb.TryConnect());
        while (pb.ReadNextImmediate(out _) == FrameReadResult.NewFrame) { }
        Assert.True(pb.TryPeekPosition(out _) == false);
        Assert.Equal(46, pb.GapFrames);
        Assert.Null(pb.Problem);
    }

    [Fact]
    public void Gaps_in_the_middle_and_at_the_end_of_a_multi_file_recording_account_for_every_received_frame()
    {
        // 60 Hz timestamps i/60, a new file every 0.25 s of recorded time (15 frames):
        //   frames 0–3 written, 4–9 dropped (writer stalled on the layout), 10–29 written 4 at a time (queue drained),
        //   frame 30 taken by the writer and stalled, 31–34 queued, 35–40 dropped, stop.
        // File 1: frames 0–3, gap 6, frames 10–14 → 9 frames, 6 dropped; file 2: frames 15–29 → 15 frames;
        // file 3: frames 30–34, gap 6 → 5 frames, 6 dropped. Total received 41 = 29 written + 12 dropped.
        using var tmp = new TempDir();
        string path = tmp.File("multi.ahtel");
        using var gate = new ManualResetEventSlim(false);
        using var stalled = new ManualResetEventSlim(false);
        int stallOnItem = 1, items = 0;
        var frame = new TelemetryFrame(RecUtil.SmallLayout());
        var rec = TelemetryRecorder.CreateAt(path, new RecordingLimits
        {
            QueueFrames = 4,
            MaxSegmentSeconds = 0.25,
            OnWriterStep = step =>
            {
                if (step != RecorderStep.Item) return;
                if (Interlocked.Increment(ref items) != Volatile.Read(ref stallOnItem)) return;
                stalled.Set();
                gate.Wait(Liveness);
            }
        });

        WriteFrames(rec, frame, 0, 1);
        Assert.True(stalled.Wait(Liveness));
        WriteFrames(rec, frame, 1, 10);
        Assert.Equal(6, rec.DroppedFrames);
        // Items so far: layout, yaml, frames 0–3 (6). Frames 10–29 are items 7–26; frame 30 is item 27: stall there again
        Volatile.Write(ref stallOnItem, 27);
        stalled.Reset();
        gate.Set();
        for (int i = 10; i < 30; i += 4) // at most 4 frames (the queue size) between two waits for an empty queue
        {
            Assert.True(rec.WaitForQueueDrained(Liveness));
            WriteFrames(rec, frame, i, Math.Min(i + 4, 30));
        }
        Assert.True(rec.WaitForQueueDrained(Liveness));
        Assert.Equal(6, rec.DroppedFrames);
        gate.Reset();
        WriteFrames(rec, frame, 30, 31);
        Assert.True(stalled.Wait(Liveness));
        WriteFrames(rec, frame, 31, 41);
        rec.Stop("test stop");
        gate.Set();
        Assert.True(rec.WaitForExit(Liveness));

        Assert.Equal(RecorderState.Stopped, rec.State);
        Assert.Equal(41, rec.FramesReceived);
        Assert.Equal(29, rec.FramesWritten);
        Assert.Equal(12, rec.DroppedFrames);

        string[] files = { path, tmp.File("multi_2.ahtel"), tmp.File("multi_3.ahtel") };
        Assert.Equal(files.Order(), Directory.GetFiles(tmp.Dir, "*.ahtel").Order());
        (long Frames, long Dropped)[] expected = { (9, 6), (15, 0), (5, 6) };
        for (int k = 0; k < 3; k++)
        {
            var recs = Records(files[k]);
            Assert.Equal(0xFF, recs[^1].Kind);
            Assert.Equal(expected[k], (FramesIn(recs), GapsIn(recs)));
            var scan = RecordingCatalog.Scan(files[k])!;
            Assert.True(scan.Complete);
            Assert.Equal(expected[k], (scan.Frames, scan.DroppedFrames));
            var meta = RecordingMeta.TryRead(files[k])!;
            Assert.True(meta.Complete);
            Assert.Equal(expected[k], (meta.Frames, meta.DroppedFrames));
            Assert.Equal(k + 1, meta.Segment);
        }
        Assert.Equal(new[] { 1, 2, 3, 3, 3, 3, 4, 3, 3, 3, 3, 3, 0xFF }, Records(files[0]).Select(x => x.Kind));
        Assert.Equal(4, Records(files[2])[^2].Kind); // the trailing gap right before the end marker
    }

    // ------------------------------------------------------------------ defect 2

    [Fact]
    public void Frames_still_queued_when_the_folder_limit_stops_the_writer_are_counted_and_marked()
    {
        using var tmp = new TempDir();
        string path = tmp.File("limit.ahtel");
        using var disk = new Disk();
        var frame = new TelemetryFrame(new VarLayout.Builder().Add("Noise", IrVarType.Int, 2048).Build()); // 8 KB, incompressible
        var rng = new Random(11);
        var rec = TelemetryRecorder.CreateAt(path, new RecordingLimits { MaxDirectoryBytes = 200_000, OnWriterStep = disk.OnStep });
        for (int i = 0; i < 100; i++)
        {
            rng.NextBytes(frame.Buffer);
            rec.Write(frame, 1, () => "x: 1\n", i / 60.0);
            if (i == 0) Assert.True(disk.Stalled.Wait(Liveness));
        }
        Assert.Equal(100, rec.FramesReceived); // all queued (600 frames / 64 MB fit), nothing dropped yet
        Assert.Equal(0, rec.DroppedFrames);
        disk.Released.Set();
        Assert.True(rec.WaitForExit(Liveness));

        Assert.Equal(RecorderState.Stopped, rec.State);
        Assert.Contains("limit", rec.Reason);
        long written = rec.FramesWritten, dropped = rec.DroppedFrames;
        Assert.InRange(written, 1, 60); // 200 000 B of 8 KB frames (+ less than one 64 KB buffer of lag) ≈ 25–33 frames
        Assert.Equal(100, written + dropped); // the frames left in the queue are dropped, not lost from the count

        var recs = Records(path);
        Assert.Equal(0xFF, recs[^1].Kind);
        Assert.Equal(4, recs[^2].Kind);
        Assert.Equal(dropped, recs[^2].Value);
        Assert.Equal((written, dropped), (FramesIn(recs), GapsIn(recs)));
        var scan = RecordingCatalog.Scan(path)!;
        Assert.True(scan.Complete); // a limit is a normal finish
        Assert.Equal((written, dropped), (scan.Frames, scan.DroppedFrames));
        var meta = RecordingMeta.TryRead(path)!;
        Assert.True(meta.Complete);
        Assert.Equal((written, dropped), (meta.Frames, meta.DroppedFrames));
    }

    [Fact]
    public void Frames_queued_when_low_disk_space_stops_the_writer_before_the_file_opens_are_counted_as_dropped()
    {
        using var tmp = new TempDir();
        using var probing = new ManualResetEventSlim(false);
        using var answer = new ManualResetEventSlim(false);
        var frame = new TelemetryFrame(RecUtil.SmallLayout());
        var rec = TelemetryRecorder.CreateAt(tmp.File("low.ahtel"), new RecordingLimits
        {
            MinFreeBytes = 1L << 30,
            FreeSpaceProbe = _ =>
            {
                probing.Set();
                answer.Wait(Liveness);
                return 100L << 20; // 100 MB: below the floor
            }
        });
        Assert.True(probing.Wait(Liveness));
        WriteFrames(rec, frame, 0, 10); // queued while the writer checks the disk
        Assert.Equal(10, rec.FramesReceived);
        answer.Set();
        Assert.True(rec.WaitForExit(Liveness));

        Assert.Equal(RecorderState.Stopped, rec.State);
        Assert.Contains("disk space", rec.Reason);
        Assert.Equal(0, rec.FramesWritten);
        Assert.Equal(10, rec.DroppedFrames);
        Assert.Empty(Directory.GetFiles(tmp.Dir)); // no file was opened
    }

    // ------------------------------------------------------------------ failures: never marked complete

    [Fact]
    public void A_write_error_counts_the_lost_and_queued_frames_and_leaves_the_recording_incomplete_everywhere()
    {
        // Writer stalled on the layout; 10 frames offered: frames 0–3 queued, 4–9 dropped. Items: 1 layout, 2 yaml,
        // 3 frame 0, 4 frame 1 → the write of frame 1 fails. Frame 0 is written; frame 1 is lost; frames 2–3 stay queued.
        using var tmp = new TempDir();
        string path = tmp.File("ioerror.ahtel");
        using var disk = new Disk { FailAtItem = 4 };
        var frame = new TelemetryFrame(RecUtil.SmallLayout());
        var rec = TelemetryRecorder.CreateAt(path, new RecordingLimits { QueueFrames = 4, OnWriterStep = disk.OnStep });
        WriteFrames(rec, frame, 0, 1);
        Assert.True(disk.Stalled.Wait(Liveness));
        WriteFrames(rec, frame, 1, 10);
        disk.Released.Set();
        Assert.True(rec.WaitForExit(Liveness));

        Assert.Equal(RecorderState.Failed, rec.State);
        Assert.Contains("write error", rec.Reason);
        Assert.Equal(10, rec.FramesReceived);
        Assert.Equal(1, rec.FramesWritten);
        Assert.Equal(9, rec.DroppedFrames); // 6 dropped + 1 lost to the error + 2 still queued
        AssertIncompleteEverywhere(tmp, path, frames: 1, droppedInFile: 0, droppedInMeta: 9);
        Assert.Equal(new[] { 1, 2, 3, 0 }, Records(path).Select(x => x.Kind)); // nothing written after the error
    }

    [Fact]
    public void A_full_disk_while_recording_leaves_the_recording_incomplete_everywhere()
    {
        using var tmp = new TempDir();
        string path = tmp.File("full.ahtel");
        using var disk = new Disk { FailAtItem = 4, Fault = () => new IOException("There is not enough space on the disk.", DiskFullHResult) };
        var frame = new TelemetryFrame(RecUtil.SmallLayout());
        var rec = TelemetryRecorder.CreateAt(path, new RecordingLimits { QueueFrames = 4, OnWriterStep = disk.OnStep });
        WriteFrames(rec, frame, 0, 1);
        Assert.True(disk.Stalled.Wait(Liveness));
        WriteFrames(rec, frame, 1, 10);
        disk.Released.Set();
        Assert.True(rec.WaitForExit(Liveness));

        Assert.Equal(RecorderState.Failed, rec.State);
        Assert.Contains("not enough space", rec.Reason);
        Assert.Equal(10, rec.FramesReceived);
        Assert.Equal(10, rec.FramesWritten + rec.DroppedFrames);
        AssertIncompleteEverywhere(tmp, path, frames: 1, droppedInFile: 0, droppedInMeta: 9);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_final_gap_record_that_cannot_be_written_leaves_the_recording_incomplete_everywhere(bool diskFull)
    {
        using var tmp = new TempDir();
        string path = tmp.File("finalgap.ahtel");
        using var disk = new Disk
        {
            FailStep = RecorderStep.FinalGap,
            Fault = diskFull ? () => new IOException("There is not enough space on the disk.", DiskFullHResult) : () => new IOException("injected write error")
        };
        var rec = TrailingDropScenario(path, disk);

        Assert.Equal(RecorderState.Failed, rec.State);
        Assert.Contains("final gap record", rec.Reason);
        Assert.Equal(50, rec.FramesReceived);
        Assert.Equal((4L, 46L), (rec.FramesWritten, rec.DroppedFrames));
        // The 46 dropped frames are only in the metadata: the file is short of them, so it is not complete
        AssertIncompleteEverywhere(tmp, path, frames: 4, droppedInFile: 0, droppedInMeta: 46);
        Assert.Equal(new[] { 1, 2, 3, 3, 3, 3, 0 }, Records(path).Select(x => x.Kind));
    }

    [Fact]
    public void An_end_marker_that_cannot_be_written_leaves_the_recording_incomplete_everywhere()
    {
        using var tmp = new TempDir();
        string path = tmp.File("endmarker.ahtel");
        using var disk = new Disk { FailStep = RecorderStep.EndMarker };
        var rec = TrailingDropScenario(path, disk);

        Assert.Equal(RecorderState.Failed, rec.State);
        Assert.Equal((50L, 4L, 46L), (rec.FramesReceived, rec.FramesWritten, rec.DroppedFrames));
        AssertIncompleteEverywhere(tmp, path, frames: 4, droppedInFile: 46, droppedInMeta: 46);
        Assert.Equal(new[] { 1, 2, 3, 3, 3, 3, 4, 0 }, Records(path).Select(x => x.Kind));
    }

    [Fact]
    public void A_recording_cut_off_by_a_killed_process_is_recovered_as_incomplete_everywhere()
    {
        // What a killed process leaves: the ".part" bytes the OS already has. Taken from a live recording whose writer
        // stands on frame 40 (incompressible 8 KB frames, so most of them have left the 64 KB buffers).
        using var tmp = new TempDir();
        using var crashed = new TempDir();
        string path = tmp.File("live.ahtel");
        using var disk = new Disk { StallAt = 43 }; // 1 layout, 2 yaml, 3–42 frames 0–39
        var frame = new TelemetryFrame(new VarLayout.Builder().Add("Noise", IrVarType.Int, 2048).Build());
        var rng = new Random(5);
        var rec = TelemetryRecorder.CreateAt(path, new RecordingLimits { OnWriterStep = disk.OnStep });
        for (int i = 0; i < 50; i++)
        {
            rng.NextBytes(frame.Buffer);
            rec.Write(frame, 1, () => Yaml, i / 60.0);
        }
        Assert.True(disk.Stalled.Wait(Liveness));
        string part = path + RecordingFormat.PartSuffix;
        string killed = crashed.File("killed.ahtel" + RecordingFormat.PartSuffix);
        using (var src = new FileStream(part, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var dst = File.Create(killed))
            src.CopyTo(dst);
        disk.Released.Set();
        rec.Dispose();
        Assert.True(RecordingMeta.TryRead(path)!.Complete); // the source recording itself finished normally

        Assert.Equal(1, RecordingCatalog.RecoverIncomplete(crashed.Dir));
        string recovered = crashed.File("killed.ahtel");
        var recs = Records(recovered);
        Assert.Equal(0, recs[^1].Kind); // no end marker
        Assert.InRange(FramesIn(recs), 1, 40);
        var scan = RecordingCatalog.Scan(recovered)!;
        Assert.False(scan.Complete);
        Assert.Equal(FramesIn(recs), scan.Frames);
        var meta = RecordingMeta.TryRead(recovered)!;
        Assert.False(meta.Complete);
        Assert.StartsWith("recovered", meta.EndReason);
        Assert.False(Assert.Single(RecordingCatalog.List(crashed.Dir)).Meta!.Complete);
    }

    [Fact]
    public void Metadata_that_cannot_be_written_leaves_a_complete_self_describing_file_and_no_complete_mark_in_the_catalog()
    {
        using var tmp = new TempDir();
        string path = tmp.File("nometa.ahtel");
        using var disk = new Disk { FailStep = RecorderStep.Metadata };
        var rec = TrailingDropScenario(path, disk);

        Assert.Equal(RecorderState.Stopped, rec.State);
        Assert.Null(RecordingMeta.TryRead(path));
        Assert.Null(Assert.Single(RecordingCatalog.List(tmp.Dir)).Meta); // shown as "no description", never as complete
        var scan = RecordingCatalog.Scan(path)!;
        Assert.True(scan.Complete); // the file holds its whole accounting: 4 frames + a gap of 46 + the end marker
        Assert.Equal((rec.FramesWritten, rec.DroppedFrames), (scan.Frames, scan.DroppedFrames));
        Assert.Equal(rec.FramesReceived, scan.Frames + scan.DroppedFrames);
    }

    // ------------------------------------------------------------------ the telemetry thread is never held

    [Fact]
    public void Write_returns_at_once_while_the_writer_is_stalled_or_finishing_the_file()
    {
        using var tmp = new TempDir();
        using var inFinalGap = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        using var disk = new Disk();
        var frame = new TelemetryFrame(RecUtil.SmallLayout());
        var rec = TelemetryRecorder.CreateAt(tmp.File("w.ahtel"), new RecordingLimits
        {
            QueueFrames = 4,
            OnWriterStep = step =>
            {
                if (step == RecorderStep.FinalGap)
                {
                    inFinalGap.Set();
                    release.Wait(Liveness);
                }
                else disk.OnStep(step);
            }
        });
        var sw = Stopwatch.StartNew();
        double worst = 0;
        void Timed(int from, int to)
        {
            for (int i = from; i < to; i++)
            {
                frame.Write("SessionTime", i / 60.0);
                double t0 = sw.Elapsed.TotalMilliseconds;
                rec.Write(frame, 1, () => Yaml, i / 60.0);
                worst = Math.Max(worst, sw.Elapsed.TotalMilliseconds - t0);
            }
        }
        Timed(0, 1);
        Assert.True(disk.Stalled.Wait(Liveness));
        Timed(1, 50); // writer stalled on the disk: 46 dropped without waiting
        Assert.Equal(46, rec.DroppedFrames);
        rec.Stop("test stop");
        disk.Released.Set();
        Assert.True(inFinalGap.Wait(Liveness)); // writer busy finishing the file
        Timed(50, 100); // refused without waiting
        release.Set();
        Assert.True(rec.WaitForExit(Liveness));
        Assert.True(worst < 50, $"Write blocked for {worst:0.0} ms");
        Assert.Equal((50L, 4L, 46L), (rec.FramesReceived, rec.FramesWritten, rec.DroppedFrames));
    }

    // ------------------------------------------------------------------ DL-038: the stop limit, leaks, Finish, texts

    /// <summary>No other handle holds <paramref name="file"/>: it opens for writing without sharing and can be renamed.</summary>
    private static void AssertNoHandleOpen(string file)
    {
        using (new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
        string moved = file + ".moved";
        File.Move(file, moved);
        File.Move(moved, file);
    }

    private static bool HeldOpenElsewhere(string file)
    {
        try
        {
            using (new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
            return false;
        }
        catch (IOException)
        {
            return true;
        }
    }

    [Fact]
    public void A_dispose_that_returns_at_its_limit_leaves_the_recording_unfinished_until_the_writer_ends()
    {
        // Writer stalled on the layout; 10 frames offered: frames 0–3 queued, 4–9 dropped. Dispose waits 50 ms (its limit,
        // 10 s in the app) and returns while the writer still stands on the layout.
        using var tmp = new TempDir();
        using var disk = new Disk();
        string path = tmp.File("timeout.ahtel"), part = path + RecordingFormat.PartSuffix;
        var frame = new TelemetryFrame(RecUtil.SmallLayout());
        var rec = TelemetryRecorder.CreateAt(path, new RecordingLimits
        {
            QueueFrames = 4, StopWait = TimeSpan.FromMilliseconds(50), OnWriterStep = disk.OnStep
        });
        WriteFrames(rec, frame, 0, 1);
        Assert.True(disk.Stalled.Wait(Liveness), "the recorder thread did not take the first item");
        WriteFrames(rec, frame, 1, 10);
        rec.Dispose();

        // Dispose has returned, the writer has not ended: nothing says the recording is finished
        Assert.False(rec.WaitForExit(TimeSpan.Zero), "Dispose returned only after the writer ended: its limit was not reached");
        Assert.Equal(RecorderState.Stopping, rec.State);
        Assert.Empty(rec.FinishedFiles);
        Assert.True(File.Exists(part)); // file: still ".part", not under its final name
        Assert.False(File.Exists(path));
        Assert.Null(RecordingMeta.TryRead(path)); // metadata: none
        Assert.Empty(RecordingCatalog.List(tmp.Dir)); // catalog: not listed
        Assert.True(HeldOpenElsewhere(part)); // the writer holds it: the handle check used below does see a handle
        Assert.Equal(0, RecordingCatalog.RecoverIncomplete(tmp.Dir)); // a file in use is not "recovered" meanwhile
        Assert.True(File.Exists(part));

        // The writer finishes in the background; then the file, the metadata, the catalog and the counters agree
        disk.Released.Set();
        Assert.True(rec.WaitForExit(Liveness), "the recorder thread did not finish");
        Assert.True(rec.WaitForWriterThread(Liveness), "the recorder thread is still alive");
        Assert.Equal(RecorderState.Stopped, rec.State);
        Assert.Equal("stopped", rec.Reason);
        Assert.Equal((10L, 4L, 6L), (rec.FramesReceived, rec.FramesWritten, rec.DroppedFrames));
        Assert.Equal(new[] { path }, rec.FinishedFiles);
        Assert.False(File.Exists(part));
        var recs = Records(path);
        Assert.Equal(new[] { 1, 2, 3, 3, 3, 3, 4, 0xFF }, recs.Select(x => x.Kind));
        Assert.Equal(6, recs[^2].Value);
        var scan = RecordingCatalog.Scan(path)!;
        Assert.True(scan.Complete);
        Assert.Equal((4L, 6L), (scan.Frames, scan.DroppedFrames));
        var meta = RecordingMeta.TryRead(path)!;
        Assert.True(meta.Complete);
        Assert.Equal((4L, 6L), (meta.Frames, meta.DroppedFrames));
        Assert.True(Assert.Single(RecordingCatalog.List(tmp.Dir)).Meta!.Complete);
        AssertNoHandleOpen(path);
        AssertNoHandleOpen(RecordingMeta.PathFor(path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void After_the_writer_ends_its_thread_is_gone_and_no_file_handle_stays_open(bool writeError)
    {
        using var tmp = new TempDir();
        using var disk = new Disk { FailAtItem = writeError ? 4 : -1 };
        string path = tmp.File(writeError ? "error.ahtel" : "normal.ahtel");
        var rec = TrailingDropScenario(path, disk);
        rec.Dispose(); // already finished: returns at once

        Assert.True(rec.WaitForWriterThread(Liveness), "the recorder thread is still alive");
        Assert.Equal(writeError ? RecorderState.Failed : RecorderState.Stopped, rec.State);
        Assert.Equal(rec.FramesReceived, rec.FramesWritten + rec.DroppedFrames);
        Assert.False(File.Exists(path + RecordingFormat.PartSuffix));
        AssertNoHandleOpen(path);
        AssertNoHandleOpen(RecordingMeta.PathFor(path));
    }

    [Fact]
    public void A_failure_inside_finish_closes_the_file_and_leaves_it_to_recovery()
    {
        // The last flush fails after the end marker went to the compressor (a full disk): the recording is not finished,
        // and the ".part" must be closed at once, or recovery (which skips files still open) could not take it.
        using var tmp = new TempDir();
        using var disk = new Disk
        {
            FailStep = RecorderStep.Closing, Fault = () => new IOException("There is not enough space on the disk.", DiskFullHResult)
        };
        string path = tmp.File("closing.ahtel"), part = path + RecordingFormat.PartSuffix;
        var rec = TrailingDropScenario(path, disk);

        Assert.Equal(RecorderState.Failed, rec.State);
        Assert.StartsWith("the file could not be finished", rec.Reason);
        Assert.Equal((50L, 4L, 46L), (rec.FramesReceived, rec.FramesWritten, rec.DroppedFrames));
        Assert.True(rec.WaitForWriterThread(Liveness), "the recorder thread is still alive");
        Assert.Empty(rec.FinishedFiles);
        Assert.False(File.Exists(path));
        Assert.Null(RecordingMeta.TryRead(path));
        Assert.Empty(RecordingCatalog.List(tmp.Dir));
        Assert.True(File.Exists(part));
        AssertNoHandleOpen(part); // closed by Finish itself, not left to a finalizer

        Assert.Equal(1, RecordingCatalog.RecoverIncomplete(tmp.Dir)); // so recovery can take it
        var entry = Assert.Single(RecordingCatalog.List(tmp.Dir));
        Assert.Equal("closing.ahtel", entry.FileName);
        Assert.False(entry.Meta!.Complete);
        Assert.StartsWith("recovered", entry.Meta.EndReason);
    }

    [Fact]
    public void A_file_writer_whose_finish_fails_is_closed_at_once_and_its_dispose_leaves_nothing_behind()
    {
        using var tmp = new TempDir();
        string path = tmp.File("unit.ahtel"), part = path + RecordingFormat.PartSuffix;
        var layout = RecUtil.SmallLayout();
        var w = new RecordingFileWriter(path);
        w.WriteLayout(layout);
        w.WriteFrame(0, 0, new byte[layout.BufferLength]);

        var ex = Assert.Throws<IOException>(() => w.Finish(() => throw new IOException("injected failure at the last flush")));
        Assert.Equal("injected failure at the last flush", ex.Message);
        Assert.False(File.Exists(path));
        Assert.True(File.Exists(part));
        AssertNoHandleOpen(part); // closed before the exception left Finish

        w.Dispose(); // the anonymizer disposes its writer on a failure: nothing is left behind
        Assert.Empty(Directory.GetFiles(tmp.Dir));
    }

    [Theory]
    [InlineData(RecorderState.Recording, "7 кадров (запись не успевала: медленный диск или занятый процессор; отмечены в файле)")]
    [InlineData(RecorderState.Stopped, "7 кадров (медленный диск или остановка по пределу; отмечены в файле)")]
    [InlineData(RecorderState.Failed, "7 кадров (медленный диск или ошибка записи; файл не завершён)")]
    public void The_diagnostic_report_names_what_can_drop_recorded_frames(RecorderState state, string expected)
    {
        var snap = new TelemetrySnapshot
        {
            IsConnected = true,
            Source = DataSourceKind.Live,
            Diagnostics = new PipelineDiagnostics(),
            Recording = new RecordingStatus(state, "x.ahtel", 1000, 5, 300, 7, 1, false, state == RecorderState.Recording ? "" : "test")
        };
        string row = DiagnosticReport.Rows(new DiagnosticContext { Snapshot = snap }).Single(r => r.Label == "Пропущено записью").Value;
        Assert.Equal(expected, row);
    }

    private static void AssertIncompleteEverywhere(TempDir tmp, string path, long frames, long droppedInFile, long droppedInMeta)
    {
        Assert.False(File.Exists(path + RecordingFormat.PartSuffix)); // kept under its final name, readable up to the cut
        var recs = Records(path);
        Assert.NotEqual(0xFF, recs[^1].Kind); // file: no end marker
        Assert.Equal((frames, droppedInFile), (FramesIn(recs), GapsIn(recs)));
        var scan = RecordingCatalog.Scan(path)!;
        Assert.False(scan.Complete);
        Assert.Equal((frames, droppedInFile), (scan.Frames, scan.DroppedFrames));
        var meta = RecordingMeta.TryRead(path)!; // metadata: incomplete, with the full count of dropped frames
        Assert.False(meta.Complete);
        Assert.Equal((frames, droppedInMeta), (meta.Frames, meta.DroppedFrames));
        Assert.Contains("write error", meta.EndReason);
        var entry = Assert.Single(RecordingCatalog.List(tmp.Dir)); // catalog: not complete
        Assert.False(entry.Meta!.Complete);
    }
}
