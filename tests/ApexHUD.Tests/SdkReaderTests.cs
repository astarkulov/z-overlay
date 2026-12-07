using System.Diagnostics;
using System.Text;
using ApexHUD.Core.Telemetry;
using ApexHUD.Core.Telemetry.Sdk;

namespace ApexHUD.Tests;

/// <summary>
/// A synthetic irsdk shared-memory image laid out exactly like irsdk_header / irsdk_varHeader (offsets written by
/// hand from the irsdk_defines.h layout, not taken from the reader under test).
/// </summary>
internal sealed class SdkImage
{
    public const int HeaderSize = 112;
    public const int VarHeaderSize = 144;
    public const int NumBuf = 3;
    public const int BufLen = 64;
    public const int VarHeaderOffset = HeaderSize;
    public const int NumVars = 3;
    public const int YamlOffset = VarHeaderOffset + NumVars * VarHeaderSize; // 544
    public const int YamlLen = 1024;
    public const int BufBase = YamlOffset + YamlLen;                           // 1568
    public const int Size = BufBase + NumBuf * BufLen;

    public readonly ArraySharedMemory Mem = new(new byte[Size]);
    public byte[] B => Mem.Bytes;

    public SdkImage()
    {
        W(0, 2);            // ver
        W(4, 1);            // status: connected
        W(8, 60);           // tickRate
        W(12, 1);           // sessionInfoUpdate
        W(16, YamlLen);     // sessionInfoLen
        W(20, YamlOffset);  // sessionInfoOffset
        W(24, NumVars);
        W(28, VarHeaderOffset);
        W(32, NumBuf);
        W(36, BufLen);
        for (int i = 0; i < NumBuf; i++) { W(48 + i * 16, 0); W(52 + i * 16, BufBase + i * BufLen); }
        SetVar(0, "Speed", type: 4, offset: 0, count: 1);
        SetVar(1, "RPM", type: 4, offset: 4, count: 1);
        SetVar(2, "Gear", type: 2, offset: 8, count: 1);
        SetYaml("---\nWeekendInfo:\n TrackID: 1\nDriverInfo:\n DriverCarIdx: 0\n...\n", 1);
    }

    public void W(int at, int v) => BitConverter.TryWriteBytes(B.AsSpan(at, 4), v);
    public int R(int at) => BitConverter.ToInt32(B, at);

    public void SetVar(int i, string name, int type, int offset, int count)
    {
        int p = VarHeaderOffset + i * VarHeaderSize;
        Array.Clear(B, p, VarHeaderSize);
        W(p, type); W(p + 4, offset); W(p + 8, count); W(p + 12, 0);
        Encoding.ASCII.GetBytes(name).CopyTo(B, p + 16);
    }

    public void SetYaml(string yaml, int version, Encoding? enc = null)
    {
        Array.Clear(B, YamlOffset, YamlLen);
        (enc ?? Encoding.ASCII).GetBytes(yaml).CopyTo(B, YamlOffset);
        W(12, version);
    }

    /// <summary>Writes a frame into slot <paramref name="slot"/> with the given tick (data first, tick last — like the sim).</summary>
    public void Publish(int slot, int tick, float speed, float rpm = 5000f, int gear = 3)
    {
        int b = R(52 + slot * 16);
        BitConverter.TryWriteBytes(B.AsSpan(b + 0, 4), speed);
        BitConverter.TryWriteBytes(B.AsSpan(b + 4, 4), rpm);
        BitConverter.TryWriteBytes(B.AsSpan(b + 8, 4), gear);
        W(48 + slot * 16, tick);
    }
}

internal sealed class FakeSignal : ISdkDataSignal
{
    public SignalWaitResult Result = SignalWaitResult.Timeout;
    public bool BlockUntilCancelled;
    public int Waits;
    public bool IsDisposed;
    public int LastError => 6; // ERROR_INVALID_HANDLE

    // Used only by the cancellation test (PERF-06-f1, DL-036). Left null, the blocking wait is exactly the old one.
    /// <summary>Set just before a <see cref="BlockUntilCancelled"/> wait blocks: the reader is now in the long wait.</summary>
    public ManualResetEventSlim? EnteredBlockingWait;
    /// <summary>Ends a blocking wait from outside (test cleanup); that wait then reports Timeout unless the token is cancelled too.</summary>
    public ManualResetEventSlim? ReleaseBlockingWait;
    /// <summary>What the last blocking wait returned.</summary>
    public SignalWaitResult? LastBlockingResult;

    public SignalWaitResult Wait(int timeoutMs, CancellationToken cancel)
    {
        Waits++;
        if (BlockUntilCancelled)
        {
            EnteredBlockingWait?.Set();
            bool cancelled = ReleaseBlockingWait == null
                ? cancel.WaitHandle.WaitOne(timeoutMs)
                : WaitHandle.WaitAny(new[] { cancel.WaitHandle, ReleaseBlockingWait.WaitHandle }, timeoutMs) == 0;
            LastBlockingResult = cancelled ? SignalWaitResult.Cancelled : SignalWaitResult.Timeout;
            return LastBlockingResult.Value;
        }
        return Result;
    }

    public void Dispose() => IsDisposed = true;
}

public class SdkReaderTests
{
    static SdkReaderTests() => ApexHUD.Core.Diagnostics.Log.FilePath = null;

    private sealed class Rig
    {
        public readonly SdkImage Img = new();
        public FakeSignal Signal = new();
        public int SignalOpens;
        public bool ProducerAlive = true;
        public int ProducerChecks;
        public double Clock;
        public readonly IRacingSdkReader Reader;

        public Rig()
        {
            Reader = new IRacingSdkReader(() => Img.Mem, () => { SignalOpens++; Signal = new FakeSignal { Result = Signal.Result }; return Signal; },
                () => { ProducerChecks++; return ProducerAlive; }, () => Clock);
        }

        public FrameReadResult Read(out TelemetryFrame? f) => Reader.ReadNext(1, out f);
    }

    [Fact]
    public void Publishes_only_when_the_tick_advances_and_not_the_tick_present_at_connect()
    {
        var r = new Rig();
        r.Img.Publish(0, 100, speed: 10f);
        Assert.True(r.Reader.TryConnect());
        Assert.Equal(FrameReadResult.NoNewData, r.Read(out _)); // section present at connect = baseline, not published

        r.Img.Publish(1, 101, speed: 20f);
        Assert.Equal(FrameReadResult.NewFrame, r.Read(out var f));
        Assert.Equal(20f, f!.ReadFloat("Speed"));
        Assert.Equal(101, f.Tick);
        Assert.Equal(FrameReadResult.NoNewData, r.Read(out _)); // same tick again
    }

    [Fact]
    public void Tick_overflow_keeps_publishing()
    {
        var r = new Rig();
        r.Img.Publish(0, int.MaxValue - 1, 1f);
        Assert.True(r.Reader.TryConnect());
        r.Img.Publish(1, int.MaxValue, 2f);
        Assert.Equal(FrameReadResult.NewFrame, r.Read(out var f1));
        Assert.Equal(2f, f1!.ReadFloat("Speed"));

        // The next tick wraps to int.MinValue: still "newer" in serial-number arithmetic
        r.Img.Publish(2, int.MinValue, 3f);
        Assert.Equal(FrameReadResult.NewFrame, r.Read(out var f2));
        Assert.Equal(3f, f2!.ReadFloat("Speed"));
        Assert.Equal(int.MinValue, f2.Tick);

        r.Img.Publish(0, int.MinValue + 1, 4f);
        Assert.Equal(FrameReadResult.NewFrame, r.Read(out var f3));
        Assert.Equal(4f, f3!.ReadFloat("Speed"));
        Assert.Equal(0, r.Reader.Stats.TickResets);
    }

    [Fact]
    public void Tick_going_backwards_rebases_then_resumes()
    {
        var r = new Rig();
        r.Img.Publish(0, 100_000, 1f);
        Assert.True(r.Reader.TryConnect());
        // Sim restarted on the same mapping: all slots restart near zero
        r.Img.Publish(0, 5, 7f);
        r.Img.W(48 + 16, 4); r.Img.W(48 + 32, 3);
        Assert.Equal(FrameReadResult.NoNewData, r.Read(out _));
        Assert.Equal(1, r.Reader.Stats.TickResets);
        r.Img.Publish(1, 6, 8f);
        Assert.Equal(FrameReadResult.NewFrame, r.Read(out var f));
        Assert.Equal(8f, f!.ReadFloat("Speed"));
    }

    [Fact]
    public void Schema_change_with_same_numVars_and_bufLen_is_detected()
    {
        var r = new Rig();
        r.Img.Publish(0, 1, speed: 11f, rpm: 6000f);
        Assert.True(r.Reader.TryConnect());
        r.Img.Publish(1, 2, speed: 12f, rpm: 6100f);
        Assert.Equal(FrameReadResult.NewFrame, r.Read(out var f1));
        Assert.Equal(12f, f1!.ReadFloat("Speed"));

        // New car: Speed and RPM swap offsets — numVars, bufLen and varHeaderOffset are unchanged
        r.Img.SetVar(0, "Speed", 4, offset: 4, count: 1);
        r.Img.SetVar(1, "RPM", 4, offset: 0, count: 1);
        int b = r.Img.R(52 + 2 * 16);
        BitConverter.TryWriteBytes(r.Img.B.AsSpan(b + 0, 4), 6200f); // RPM now at 0
        BitConverter.TryWriteBytes(r.Img.B.AsSpan(b + 4, 4), 13f);   // Speed now at 4
        r.Img.W(48 + 2 * 16, 3);

        Assert.Equal(FrameReadResult.NewFrame, r.Read(out var f2));
        Assert.Equal(13f, f2!.ReadFloat("Speed"));
        Assert.Equal(6200f, f2.ReadFloat("RPM"));
        Assert.Equal(1, r.Reader.Stats.LayoutReloads);
        // The frame handed out before the change keeps a consistent layout/buffer pair
        Assert.NotSame(f1, f2);
        Assert.Equal(12f, f1.ReadFloat("Speed"));
    }

    [Theory]
    [InlineData(0, 3, "unsupported irsdk version")]          // ver
    [InlineData(32, 0, "numBuf")]                             // numBuf 0
    [InlineData(32, 5, "numBuf")]                             // numBuf > IRSDK_MAX_BUFS (no clamping)
    [InlineData(36, 0, "bufLen")]
    [InlineData(36, 100_000_000, "bufLen")]
    [InlineData(24, -1, "numVars")]
    [InlineData(24, 50, "variable headers")]                  // headers would run past the mapping
    [InlineData(28, 40, "variable headers")]                  // headers inside irsdk_header
    [InlineData(28, int.MaxValue - 10, "variable headers")]   // offset + length overflows int
    [InlineData(20, 1_000_000, "session info")]
    [InlineData(52, 1_000_000, "buffer 0")]                   // bufOffset outside the mapping
    [InlineData(52, 8, "buffer 0")]                           // bufOffset inside the header
    [InlineData(8, 0, "tickRate")]
    public void Corrupt_header_is_rejected_without_reading_outside_the_mapping(int field, int value, string expected)
    {
        var r = new Rig();
        r.Img.W(field, value);
        Assert.False(r.Reader.TryConnect());
        Assert.Contains(expected, r.Reader.Status);
        Assert.Equal(1, r.Reader.Stats.HeaderRejects);
    }

    [Fact]
    public void Header_corrupted_while_connected_gives_no_data_then_disconnects()
    {
        var r = new Rig();
        Assert.True(r.Reader.TryConnect());
        r.Img.W(32, 9); // numBuf garbage
        // A transient bad header is tolerated (no data, no exception); a persistent one closes the mapping
        Assert.Equal(FrameReadResult.NoNewData, r.Read(out var f));
        Assert.Null(f);
        int reads = 1;
        while (r.Read(out _) != FrameReadResult.Disconnected)
            Assert.True(++reads < 20, "persistently corrupt header never disconnected");
        Assert.False(r.Reader.IsConnected);
        Assert.True(r.Img.Mem.IsDisposed);
    }

    [Fact]
    public void Variable_header_pointing_outside_the_buffer_is_dropped()
    {
        var r = new Rig();
        r.Img.SetVar(2, "Gear", type: 2, offset: SdkImage.BufLen - 2, count: 1); // 4-byte int at bufLen-2
        r.Img.Publish(0, 1, 5f);
        Assert.True(r.Reader.TryConnect());
        r.Img.Publish(1, 2, 6f);
        Assert.Equal(FrameReadResult.NewFrame, r.Read(out var f));
        Assert.False(f!.Has("Gear"));
        Assert.True(f.Has("Speed"));
        Assert.Equal(1, r.Reader.Stats.DroppedVars);
    }

    [Fact]
    public void Wait_failure_does_not_spin_and_reopens_the_event()
    {
        var r = new Rig();
        r.Signal.Result = SignalWaitResult.Failed;
        Assert.True(r.Reader.TryConnect());
        int opensAfterConnect = r.SignalOpens;
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < 6; i++) Assert.Equal(FrameReadResult.NoNewData, r.Reader.ReadNext(50, out _));
        sw.Stop();
        // Each failed wait sleeps the poll interval (≥ ~15 ms) instead of returning at once
        Assert.True(sw.ElapsedMilliseconds >= 6 * 12, $"6 failed waits took only {sw.ElapsedMilliseconds} ms (busy loop)");
        Assert.Equal(6, r.Reader.Stats.WaitFailures);
        Assert.True(r.SignalOpens >= opensAfterConnect + 2, "event handle not reopened after repeated failures");
    }

    /// <summary>
    /// The token handed to ReadNext reaches the data wait, and cancelling it ends a 10 s wait at once.
    /// Measured interval: from cts.Cancel() to the return of ReadNext on the reader thread, including the OS waking that
    /// thread — not thread start-up and not thread-pool scheduling (PERF-06-f1, DL-036;
    /// docs/race-control/results/sdk-reader-timing-investigation.md §9). The wait is the fake signal's: the real
    /// WaitForMultipleObjects path and end-to-end frame read latency are not covered here.
    /// </summary>
    [Fact]
    public void Cancellation_ends_a_long_wait_immediately()
    {
        // Liveness only: the reader thread must reach the long wait. Under full CPU load a new thread was seen to need
        // up to 2.6 s to get there (report §9), so the limit is well above that; it is not part of the measured interval.
        const int ReadyLimitMs = 10_000;
        const int EndLimitMs = 2000;   // liveness only: how long to wait for ReadNext after Cancel
        const int JoinLimitMs = 10_000; // cleanup only; a thread exit can be starved like a thread start
        var r = new Rig();
        Assert.True(r.Reader.TryConnect());
        var sig = r.Signal;
        var entered = new ManualResetEventSlim(false);
        var release = new ManualResetEventSlim(false);
        var finished = new ManualResetEventSlim(false);
        var cts = new CancellationTokenSource();
        sig.BlockUntilCancelled = true;
        sig.EnteredBlockingWait = entered;
        sig.ReleaseBlockingWait = release;

        FrameReadResult result = FrameReadResult.NewFrame;
        Exception? readerError = null;
        long returnedAt = 0;
        var reader = new Thread(() =>
        {
            try
            {
                result = r.Reader.ReadNext(10_000, out _, cts.Token);
                returnedAt = Stopwatch.GetTimestamp();
            }
            catch (Exception ex) { readerError = ex; }
            finally { finished.Set(); }
        }) { IsBackground = true, Name = "SdkReaderTests cancellation reader" };

        bool joined = false;
        reader.Start();
        try
        {
            // Ready = the fake wait has been entered; a ReadNext that returns without waiting fails here at once
            int ready = WaitHandle.WaitAny(new[] { entered.WaitHandle, finished.WaitHandle }, ReadyLimitMs);
            Assert.True(ready != WaitHandle.WaitTimeout, $"the reader did not enter the long wait within {ReadyLimitMs} ms");
            Assert.True(entered.IsSet, $"ReadNext ended ({readerError?.Message ?? result.ToString()}) without entering the long wait");

            long cancelAt = Stopwatch.GetTimestamp();
            cts.Cancel();
            bool ended = finished.Wait(EndLimitMs);
            Assert.True(ended, $"ReadNext did not return within {EndLimitMs} ms of Cancel (limit 1500 ms); " +
                               $"fake wait still blocked: {sig.LastBlockingResult == null} (true: the token did not reach the wait)");
            Assert.Null(readerError);
            Assert.Equal(FrameReadResult.NoNewData, result);
            Assert.Equal(SignalWaitResult.Cancelled, sig.LastBlockingResult);
            double ms = Stopwatch.GetElapsedTime(cancelAt, returnedAt).TotalMilliseconds;
            Assert.True(ms < 1500, $"took {ms:0.0} ms from Cancel to the return of ReadNext");
        }
        finally
        {
            release.Set(); // ends the fake wait even if the token never reached it
            cts.Cancel();
            joined = reader.Join(JoinLimitMs);
            if (joined)
            {
                // Only once the reader thread is gone: it uses all of these
                r.Reader.Dispose();
                entered.Dispose();
                release.Dispose();
                finished.Dispose();
                cts.Dispose();
            }
        }
        Assert.True(joined, $"the reader thread did not end within {JoinLimitMs} ms of cleanup");
    }

    [Fact]
    public void Torn_frame_is_retried_and_never_published_torn()
    {
        var r = new Rig();
        r.Img.Publish(0, 1, 1f);
        Assert.True(r.Reader.TryConnect());
        r.Img.Publish(1, 2, 2f);
        int slot1 = r.Img.R(52 + 16);
        bool tearOnce = true;
        r.Img.Mem.BeforeCopy = (off, len) =>
        {
            if (off != slot1 || !tearOnce) return;
            tearOnce = false;
            // The sim overwrites slot 1 with a newer tick while we copy it
            r.Img.Publish(1, 5, 99f);
        };
        Assert.Equal(FrameReadResult.NewFrame, r.Read(out var f));
        Assert.Equal(1, r.Reader.Stats.TornFrames);
        Assert.Equal(5, f!.Tick);
        Assert.Equal(99f, f.ReadFloat("Speed")); // data and tick belong together

        // Torn on every attempt: nothing is published
        r.Img.Mem.BeforeCopy = (off, len) => { if (off == slot1) r.Img.W(48 + 16, r.Img.R(48 + 16) + 1); };
        r.Img.Publish(1, 10, 3f);
        Assert.Equal(FrameReadResult.NoNewData, r.Read(out var torn));
        Assert.Null(torn);
        Assert.True(r.Reader.Stats.TornFrames >= 3);
    }

    [Fact]
    public void Status_bit_cleared_disconnects()
    {
        var r = new Rig();
        Assert.True(r.Reader.TryConnect());
        r.Img.W(4, 0);
        Assert.Equal(FrameReadResult.Disconnected, r.Read(out _));
        Assert.Contains("status bit", r.Reader.Status);
    }

    [Fact]
    public void Stalled_but_alive_producer_stays_connected_gone_producer_disconnects()
    {
        var r = new Rig();
        Assert.True(r.Reader.TryConnect());
        r.Clock = 1.0;
        Assert.Equal(FrameReadResult.NoNewData, r.Read(out _));
        Assert.Equal(0, r.ProducerChecks); // too early to ask

        r.Clock = 30.0; // long pause / loading screen, sim still running
        Assert.Equal(FrameReadResult.NoNewData, r.Read(out _));
        Assert.Equal(1, r.ProducerChecks);
        Assert.True(r.Reader.IsConnected);

        r.ProducerAlive = false; // sim crashed; status bit left set
        r.Clock = 31.0;
        Assert.Equal(FrameReadResult.NoNewData, r.Read(out _)); // checks are rate-limited (2 s)
        r.Clock = 32.5;
        Assert.Equal(FrameReadResult.Disconnected, r.Read(out _));
        Assert.Contains("process is gone", r.Reader.Status);
    }

    [Fact]
    public void SessionInfo_is_read_for_the_current_version_only_and_decoded_as_cp1252()
    {
        var r = new Rig();
        r.Img.Publish(0, 1, 1f);
        Assert.True(r.Reader.TryConnect());
        var cp1252 = CodePagesEncoding();
        r.Img.SetYaml("---\nDriverInfo:\n Drivers:\n - UserName: Tomáš Šœ\n...\n", 2, cp1252);
        r.Img.Publish(1, 2, 1f);
        Assert.Equal(FrameReadResult.NewFrame, r.Read(out _));
        Assert.Equal(2, r.Reader.SessionInfoVersion);
        string yaml = r.Reader.GetSessionInfoYaml();
        Assert.Contains("Tomáš Šœ", yaml); // 0x9A/0x8A/0x9C are cp1252 letters, not C1 controls

        // Version moves on after the frame was read: the old version's text must not be returned for it
        r.Img.W(12, 3);
        Assert.Equal("", r.Reader.GetSessionInfoYaml());

        // Version changes while the YAML is being copied: torn, returns nothing
        r.Img.Publish(2, 3, 1f);
        Assert.Equal(FrameReadResult.NewFrame, r.Read(out _));
        r.Img.Mem.BeforeCopy = (off, len) => { if (off == SdkImage.YamlOffset) r.Img.W(12, 4); };
        Assert.Equal("", r.Reader.GetSessionInfoYaml());
        Assert.Equal(1, r.Reader.Stats.YamlTornReads);
    }

    [Fact]
    public void Dispose_is_idempotent_and_releases_handles()
    {
        var r = new Rig();
        Assert.True(r.Reader.TryConnect());
        var sig = r.Signal;
        r.Reader.Dispose();
        r.Reader.Dispose();
        Assert.True(r.Img.Mem.IsDisposed);
        Assert.True(sig.IsDisposed);
        Assert.Equal(FrameReadResult.Disconnected, r.Read(out _));
        Assert.False(r.Reader.TryConnect());
    }

    private static Encoding CodePagesEncoding()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return Encoding.GetEncoding(1252);
    }
}
