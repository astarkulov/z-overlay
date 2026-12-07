using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using ApexHUD.Core.Diagnostics;
using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.RaceControl.Extraction;
using ApexHUD.Core.Telemetry;
using ApexHUD.Core.Telemetry.Replay;
using ApexHUD.Core.Telemetry.Sdk;
using ApexHUD.Core.Telemetry.Simulation;

namespace ApexHUD.Tests.RaceControl.Extraction;

/// <summary>
/// TEL-04: <see cref="TelemetryService"/> hands the frame events to the Race Control channel and adds its own gap events
/// (01 §3.1, 05 §2, §5, §9). The tests put marker drafts into <see cref="SnapshotBuilder.Events"/> through the
/// <c>AfterBuild</c> seam: one per frame, payload <c>NewFlags</c> = frame tick, header time = the frame's SessionTime.
/// Since TEL-03 the builder extracts real events from the frame (RaceSessionStarted, EntryRegistered, RaceFlagChanged…).
/// The <see cref="OnePerFrame"/> seam and the seams of the frame-order and overflow tests clear the builder's own drafts
/// before adding the markers (DL-037; in the overflow test on every frame), so the same TEL-04 transfer logic is checked
/// with the same expected values. That builder events and seam markers travel together is checked separately
/// (<see cref="With_extraction_the_builders_events_and_the_seam_markers_go_to_the_channel_together_in_order_with_the_service_stamp"/>).
/// <para>Oracles (12 §3): (д) scenario parameters — SC-10 boundaries 40/50 s and 80/100 s (12 §4), recording frames
/// written by the test with SessionTime k/60; (в) invariants — order, stamps, continuity of <c>ExtractorSeq</c>, no
/// generation mixing; observed values of the frames themselves (the time of the frame the gap ends at). Expected values are
/// never read back from the service.</para>
/// <para>Phase 2 behaviour without a channel stays covered by LifecycleTests and ServiceAndSoakTests (unchanged).</para>
/// </summary>
public class TelemetryServiceEventsTests
{
    /// <summary>Two 60 Hz simulator steps: a frame at a scenario boundary lies within this of it (RaceSimulator.Step).</summary>
    private const double TwoTicks = 2.0 / 60 + 1e-9;

    public TelemetryServiceEventsTests() => Log.FilePath = null;

    // ------------------------------------------------------------------ helpers

    private static RaceEventDraft Marker(double sessionTime, int sessionNum, uint id, ReplayMode replay = ReplayMode.NotReplay) =>
        RaceEventDraft.Create(RaceEventKind.RaceFlagChanged, sessionTime, sessionNum, -1, -1, ValueOrigin.Measured,
            EventQuality.None, new RaceFlagChangedPayload { NewFlags = id },
            // A stamp the service must overwrite (all but the replay mode)
            source: new RaceEventSource(999, 999, 999, HistorySpace.Demo, replay));

    /// <summary>
    /// AfterBuild seam: one marker per transferred frame while the builder is asked to emit. The builder's own drafts of
    /// the frame are cleared first (DL-037), so only the markers reach the channel.
    /// </summary>
    private static Action<SnapshotBuilder, BuildOptions, TelemetryFrame> OnePerFrame(ConcurrentQueue<bool>? optionsSeen = null) =>
        (b, o, f) =>
        {
            optionsSeen?.Enqueue(o.EmitRaceEvents);
            if (!o.EmitRaceEvents) return;
            b.Events.Clear();
            b.Events.TryAdd(Marker(f.ReadDouble("SessionTime"), f.ReadInt("SessionNum"), (uint)f.Tick));
        };

    private static bool IsGap(RaceEventDraft d) => d.Kind == RaceEventKind.TelemetryGapDetected;
    private static bool IsData(RaceEventDraft d) => d.Kind == RaceEventKind.RaceFlagChanged;
    private static TelemetryGapPayload Gap(RaceEventDraft d) => d.PayloadAs<TelemetryGapPayload>();

    /// <summary>Gaps of the service itself (not the channel's overflow markers).</summary>
    private static List<(int Index, RaceEventDraft Draft)> ServiceGaps(List<RaceEventDraft> all) =>
        all.Select((d, i) => (i, d)).Where(x => IsGap(x.d) && Gap(x.d).Reason != GapReason.ChannelOverflow).ToList();

    private static void WaitFor(Func<bool> cond, double seconds, string what)
    {
        var sw = Stopwatch.StartNew();
        while (!cond())
        {
            if (sw.Elapsed.TotalSeconds > seconds) throw new Xunit.Sdk.XunitException("Timed out waiting for " + what);
            Thread.Sleep(5);
        }
    }

    /// <summary>Reader rule of 05 §7.1 (DL-021): data seq == expected; a marker has From == expected and seq == To.</summary>
    private static void AssertExtractorSeqContinuous(List<RaceEventDraft> all)
    {
        uint expected = 1;
        foreach (var d in all)
        {
            if (IsGap(d) && Gap(d).Reason == GapReason.ChannelOverflow)
            {
                var g = Gap(d);
                Assert.Equal(expected, g.FromExtractorSeq);
                Assert.Equal(g.ToExtractorSeq, d.Header.ExtractorSeq);
                expected = g.ToExtractorSeq + 1;
            }
            else
            {
                Assert.Equal(expected, d.Header.ExtractorSeq);
                expected++;
            }
        }
    }

    /// <summary>The history thread in miniature: drains the channel on its own thread into a list.</summary>
    private sealed class Collector : IDisposable
    {
        private readonly RaceEventChannel _ch;
        private readonly List<RaceEventDraft> _items = new();
        private readonly object _gate = new();
        private readonly Thread _thread;
        private volatile bool _stop;

        public Collector(RaceEventChannel ch)
        {
            _ch = ch;
            _thread = new Thread(Run) { IsBackground = true, Name = "test-history" };
            _thread.Start();
        }

        private void Run()
        {
            var buf = new RaceEventDraft[256];
            while (!_stop)
            {
                DrainOnce(buf);
                _ch.DataAvailable.WaitOne(20);
            }
            DrainOnce(buf);
        }

        private void DrainOnce(RaceEventDraft[] buf)
        {
            int n;
            while ((n = _ch.Drain(buf)) > 0)
                lock (_gate)
                    for (int i = 0; i < n; i++) _items.Add(buf[i]);
        }

        public List<RaceEventDraft> Items { get { lock (_gate) return new List<RaceEventDraft>(_items); } }

        public List<RaceEventDraft> Stop()
        {
            _stop = true;
            _thread.Join();
            return Items;
        }

        public void Dispose()
        {
            if (!_stop) Stop();
        }
    }

    /// <summary>
    /// SC-10 source: the phase 2 <c>reconnect</c> scenario (sim exits 40–50 s, frozen 80–100 s), one 60 Hz step per read
    /// (no wall-clock pacing). SessionTime is the scenario clock, which keeps running while the sim is closed or frozen —
    /// like the server clock of an online race; reconnecting skips the closed part at once.
    /// </summary>
    private sealed class ReconnectScenarioSource : ITelemetrySource
    {
        private readonly RaceSimulator _sim = ScenarioLibrary.Create("reconnect").Create();
        private TelemetryFrame? _out;
        private int _lastTick = -1;
        private double _time;
        public int ConnectCalls;

        public DataSourceKind Kind => DataSourceKind.Live;
        public string Description => "SC-10";
        public bool IsConnected { get; private set; }
        public int SessionInfoVersion => _sim.SessionInfoVersion;
        public double ScenarioTime => Volatile.Read(ref _time);

        public bool TryConnect()
        {
            Interlocked.Increment(ref ConnectCalls);
            while (_sim.IsSimExited) _sim.Step(); // the sim was away; it is back once its exit window has passed
            Volatile.Write(ref _time, _sim.Time);
            IsConnected = true;
            return true;
        }

        public void Disconnect() => IsConnected = false;

        public FrameReadResult ReadNext(int timeoutMs, out TelemetryFrame? frame) => ReadNext(timeoutMs, out frame, CancellationToken.None);

        public FrameReadResult ReadNext(int timeoutMs, out TelemetryFrame? frame, CancellationToken cancel)
        {
            frame = null;
            if (!IsConnected) return FrameReadResult.Disconnected;
            _sim.Step();
            Volatile.Write(ref _time, _sim.Time);
            if (_sim.IsSimExited)
            {
                IsConnected = false;
                return FrameReadResult.Disconnected;
            }
            var f = _sim.Frame;
            if (f.Tick == _lastTick) return FrameReadResult.NoNewData; // frozen
            _lastTick = f.Tick;
            if (_out == null || !ReferenceEquals(_out.Layout, f.Layout)) _out = new TelemetryFrame(f.Layout);
            System.Buffer.BlockCopy(f.Buffer, 0, _out.Buffer, 0, _out.Buffer.Length);
            _out.Write("SessionTime", _sim.Time);
            _out.Tick = f.Tick;
            frame = _out;
            return FrameReadResult.NewFrame;
        }

        public string GetSessionInfoYaml() => _sim.Yaml;
        public void Dispose() => IsConnected = false;
    }

    /// <summary>
    /// Writes a recording of <paramref name="count"/> frames k = 0…count−1 of the gt3-race scenario with SessionTime = k/60
    /// and position k/60 s. Frames k ∈ [<paramref name="skipFrom"/>, skipFrom + skipCount) are left out and replaced by
    /// one recorder gap record of skipCount frames before the next frame (as the recorder marks dropped frames).
    /// </summary>
    private static string WriteRecording(string path, int count, int skipFrom = -1, int skipCount = 0)
    {
        var sim = ScenarioLibrary.Create("gt3-race").Create();
        using var w = new RecordingFileWriter(path);
        TelemetryFrame? own = null;
        int yamlVersion = int.MinValue, pendingGap = 0;
        for (int k = 0; k < count; k++)
        {
            sim.Step();
            if (k >= skipFrom && k < skipFrom + skipCount)
            {
                pendingGap++;
                continue;
            }
            var f = sim.Frame;
            if (own == null || !ReferenceEquals(own.Layout, f.Layout))
            {
                own = new TelemetryFrame(f.Layout);
                w.WriteLayout(f.Layout);
            }
            if (sim.SessionInfoVersion != yamlVersion)
            {
                yamlVersion = sim.SessionInfoVersion;
                Assert.True(w.WriteYaml(yamlVersion, sim.Yaml));
            }
            System.Buffer.BlockCopy(f.Buffer, 0, own.Buffer, 0, own.Buffer.Length);
            own.Write("SessionTime", k / 60.0);
            if (pendingGap > 0)
            {
                w.WriteGap(pendingGap);
                pendingGap = 0;
            }
            w.WriteFrame(k + 1, k / 60.0, own.Buffer);
        }
        return w.Finish();
    }

    private static TelemetryConfig Sim(string id, bool emit = true) =>
        new() { Source = SourceChoice.Scenario, ScenarioId = id, EmitRaceEvents = emit };

    // ------------------------------------------------------------------ without Race Control: v1.4.0 (R-01)

    [Fact]
    public void Without_a_channel_the_builder_never_extracts_and_the_slot_stays_empty()
    {
        var options = new ConcurrentQueue<bool>();
        var sample = new LiveRaceSample { SessionNum = 7 };
        var src = new FakeSource("A");
        using var svc = new TelemetryService(Sim("a", emit: true), new TelemetryServiceOptions
        {
            SourceFactory = _ => src,
            AfterBuild = OnePerFrame(options),
            LiveSampleSource = _ => sample,
        });
        int published = 0;
        svc.SnapshotReady += s => { if (s.IsConnected) Interlocked.Increment(ref published); };
        svc.Start();
        WaitFor(() => Volatile.Read(ref published) > 30, 10, "frames");
        svc.Dispose();

        Assert.True(options.Count > 30);
        Assert.All(options, emit => Assert.False(emit)); // EmitRaceEvents without a channel changes nothing
        Assert.Null(svc.LiveSample);
        Assert.Equal(1, svc.Generation);
        Assert.Equal(1, svc.ConnectionId);
        Assert.Equal(0, svc.PlaybackEpoch);
    }

    [Fact]
    public void With_a_channel_but_Race_Control_off_the_channel_is_never_touched()
    {
        using var ch = new RaceEventChannel();
        var options = new ConcurrentQueue<bool>();
        var src = new FakeSource("A");
        using var svc = new TelemetryService(Sim("a", emit: false), new TelemetryServiceOptions
        {
            SourceFactory = _ => src,
            RaceEvents = ch,
            AfterBuild = OnePerFrame(options),
            LiveSampleSource = _ => new LiveRaceSample(),
        });
        svc.Start();
        WaitFor(() => options.Count > 30, 10, "frames");
        svc.Configure(Sim("b", emit: false)); // a source switch with Race Control off: no SourceChanged, no BeginGeneration
        WaitFor(() => options.Count > 60, 10, "frames of the second source");
        svc.Dispose();

        Assert.All(options, emit => Assert.False(emit));
        var st = ch.State;
        Assert.Equal(0, st.Count);
        Assert.Equal(0u, st.LastExtractorSeq);
        Assert.Equal(0L, st.SourceGeneration);
        Assert.Equal(0UL, st.DroppedTotal);
        Assert.Null(svc.LiveSample);
    }

    // ------------------------------------------------------------------ transfer after Build

    [Fact]
    public void After_Build_the_frame_buffer_goes_to_the_channel_in_order_with_the_service_stamp()
    {
        using var ch = new RaceEventChannel();
        using var col = new Collector(ch);
        var src = new FakeSource("A");
        // Three drafts per frame; the second one carries a replay mode, which the service keeps
        Action<SnapshotBuilder, BuildOptions, TelemetryFrame> inject = (b, o, f) =>
        {
            if (!o.EmitRaceEvents) return;
            b.Events.Clear(); // only the markers (DL-037)
            double t = f.ReadDouble("SessionTime");
            int sn = f.ReadInt("SessionNum");
            b.Events.TryAdd(Marker(t, sn, (uint)f.Tick * 10 + 0));
            b.Events.TryAdd(Marker(t, sn, (uint)f.Tick * 10 + 1, ReplayMode.Replay));
            b.Events.TryAdd(Marker(t, sn, (uint)f.Tick * 10 + 2));
        };
        using var svc = new TelemetryService(Sim("a"), new TelemetryServiceOptions { SourceFactory = _ => src, RaceEvents = ch, AfterBuild = inject });
        svc.Start();
        WaitFor(() => col.Items.Count >= 90, 10, "drafts");
        svc.Dispose();
        var all = col.Stop();

        Assert.DoesNotContain(all, d => IsGap(d));
        Assert.Equal(0, all.Count % 3);
        for (int i = 0; i < all.Count; i += 3)
        {
            uint tick = all[i].PayloadAs<RaceFlagChangedPayload>().NewFlags / 10;
            for (int j = 0; j < 3; j++)
            {
                var d = all[i + j];
                Assert.Equal(tick * 10 + (uint)j, d.PayloadAs<RaceFlagChangedPayload>().NewFlags); // frame order kept
                Assert.Equal(new RaceEventSource(1, 1, 0, HistorySpace.Simulation, j == 1 ? ReplayMode.Replay : ReplayMode.NotReplay), d.Source);
            }
            if (i > 0) Assert.True(all[i].Header.SessionTime > all[i - 1].Header.SessionTime); // one transfer per frame
        }
        AssertExtractorSeqContinuous(all);
        Assert.Equal(1L, ch.State.SourceGeneration);
    }

    /// <summary>
    /// DL-037: with extraction on (TEL-03) the builder's own drafts of a frame and the drafts the seam adds after Build
    /// leave the frame buffer together: per frame first the builder's drafts in their order, then the markers, all with the
    /// service's stamp (generation 1, connection 1, epoch 0, Simulation; the draft's replay mode kept).
    /// <para>Oracles (12 §3): (в) invariants — what reaches the channel is, draft by draft, what the frame buffer held after
    /// the seam (header without <c>ExtractorSeq</c>, payload bytes, attachment reference), the stamp literals above, the
    /// continuity of <c>ExtractorSeq</c>; the builder's drafts are the observed input of the transfer and are recorded in
    /// the seam, never read back from the channel or the service. Literal from DL-028: the first event of the first frame
    /// is RaceSessionStarted.</para>
    /// </summary>
    [Fact]
    public void With_extraction_the_builders_events_and_the_seam_markers_go_to_the_channel_together_in_order_with_the_service_stamp()
    {
        using var ch = new RaceEventChannel();
        using var col = new Collector(ch);
        var src = new FakeSource("A");
        // Per transferred frame, in frame order (one telemetry thread): the builder's drafts as Build left them, then the markers
        var frames = new ConcurrentQueue<RaceEventDraft[]>();
        int refused = 0;
        Action<SnapshotBuilder, BuildOptions, TelemetryFrame> inject = (b, o, f) =>
        {
            if (!o.EmitRaceEvents) return;
            var own = b.Events.Items.ToArray();
            double t = f.ReadDouble("SessionTime");
            int sn = f.ReadInt("SessionNum");
            var m0 = Marker(t, sn, (uint)f.Tick * 10 + 0);
            var m1 = Marker(t, sn, (uint)f.Tick * 10 + 1, ReplayMode.Replay);
            if (!b.Events.TryAdd(m0)) Interlocked.Increment(ref refused);
            if (!b.Events.TryAdd(m1)) Interlocked.Increment(ref refused);
            frames.Enqueue([.. own, m0, m1]);
        };
        using var svc = new TelemetryService(Sim("a"), new TelemetryServiceOptions { SourceFactory = _ => src, RaceEvents = ch, AfterBuild = inject });
        svc.Start();
        WaitFor(() => frames.Count >= 30, 10, "frames");
        svc.Dispose();
        var all = col.Stop();
        var perFrame = frames.ToList();

        Assert.Equal(0, Volatile.Read(ref refused));
        Assert.True(perFrame[0].Length > 2, "the builder extracted nothing on the first frame");
        Assert.Equal(RaceEventKind.RaceSessionStarted, all[0].Kind);          // DL-028: the builder's event comes first

        var expected = perFrame.SelectMany(x => x).ToList();
        Assert.Equal(expected.Count, all.Count);                             // nothing lost, nothing added (no gap)
        int k = 0;
        foreach (var frame in perFrame)
        {
            for (int j = 0; j < frame.Length; j++, k++)
            {
                var want = frame[j];
                var got = all[k];
                bool marker = j >= frame.Length - 2;
                Assert.Equal(want.Header with { ExtractorSeq = 0 }, got.Header with { ExtractorSeq = 0 });
                Assert.Equal(PayloadBytes(want.Payload), PayloadBytes(got.Payload));
                Assert.Same(want.Attachment, got.Attachment);
                var replay = marker ? (j == frame.Length - 1 ? ReplayMode.Replay : ReplayMode.NotReplay) : want.Source.Replay;
                Assert.Equal(new RaceEventSource(1, 1, 0, HistorySpace.Simulation, replay), got.Source);
            }
        }
        AssertExtractorSeqContinuous(all);
        Assert.Equal(0UL, ch.DroppedTotal);
        Assert.Equal(1L, ch.State.SourceGeneration);
    }

    private static byte[] PayloadBytes(RaceEventPayload p) =>
        System.Runtime.InteropServices.MemoryMarshal.AsBytes(new ReadOnlySpan<RaceEventPayload>(new[] { p })).ToArray();

    [Fact]
    public void Frame_buffer_overflow_joins_the_channels_accumulated_gap()
    {
        using var ch = new RaceEventChannel();
        var src = new FakeSource("A");
        int frames = 0;
        // Frame 5: 300 drafts into a buffer of 256 (05 §5) — 44 are refused and must not be lost silently (05 §7.5)
        Action<SnapshotBuilder, BuildOptions, TelemetryFrame> inject = (b, o, f) =>
        {
            if (!o.EmitRaceEvents) return;
            b.Events.Clear(); // every frame: only the markers, and no overflow of the builder's own drafts (DL-037)
            if (Interlocked.Increment(ref frames) != 5) return;
            for (uint i = 0; i < 300; i++) b.Events.TryAdd(Marker(1000 + i, 0, i));
        };
        using var svc = new TelemetryService(Sim("a"), new TelemetryServiceOptions { SourceFactory = _ => src, RaceEvents = ch, AfterBuild = inject });
        svc.Start();
        WaitFor(() => Volatile.Read(ref frames) > 10, 10, "frames");
        svc.Dispose();

        var all = new List<RaceEventDraft>();
        var buf = new RaceEventDraft[512];
        int n;
        while ((n = ch.Drain(buf)) > 0) all.AddRange(buf.Take(n));

        Assert.Equal(257, all.Count);
        for (int i = 0; i < 256; i++) Assert.Equal((uint)i, all[i].PayloadAs<RaceFlagChangedPayload>().NewFlags);
        var marker = Gap(all[256]);
        Assert.Equal(GapReason.ChannelOverflow, marker.Reason);
        Assert.Equal(44UL, marker.Dropped);              // 300 − 256
        Assert.Equal(257u, marker.FromExtractorSeq);      // drafts 1…256 were delivered
        Assert.Equal(300u, marker.ToExtractorSeq);
        Assert.Equal(1256.0, marker.FromSessionTime);     // draft i = 256 has time 1000 + 256
        Assert.Equal(1299.0, marker.ToSessionTime);       // draft i = 299
        AssertExtractorSeqContinuous(all);
    }

    [Fact]
    public void A_failed_frame_counts_its_drafts_as_lost_and_the_Lost_interval_is_a_SourceLost_gap()
    {
        using var ch = new RaceEventChannel();
        using var col = new Collector(ch);
        var src = new FakeSource("A");
        var times = new ConcurrentQueue<double>();
        int frames = 0;
        Action<SnapshotBuilder, BuildOptions, TelemetryFrame> inject = (b, o, f) =>
        {
            if (!o.EmitRaceEvents) return;
            double t = f.ReadDouble("SessionTime");
            int k = Interlocked.Increment(ref frames);
            if (k == 20)
            {
                for (uint i = 0; i < 5; i++) b.Events.TryAdd(Marker(t, 0, 9000 + i));
                throw new InvalidOperationException("frame processing failed (test)");
            }
            times.Enqueue(t);
            b.Events.TryAdd(Marker(t, f.ReadInt("SessionNum"), (uint)f.Tick));
        };
        using var svc = new TelemetryService(Sim("a"), new TelemetryServiceOptions
        {
            SourceFactory = _ => src,
            RaceEvents = ch,
            AfterBuild = inject,
            StaleAfterSeconds = 0, // one failed frame is reported as ProcessingError (Lost) at once
        });
        svc.Start();
        WaitFor(() => Volatile.Read(ref frames) > 30, 10, "frames after the failure");
        svc.Dispose();
        var all = col.Stop();
        var t = times.ToList();

        Assert.DoesNotContain(all, d => IsData(d) && d.PayloadAs<RaceFlagChangedPayload>().NewFlags >= 9000);
        var overflow = all.Where(d => IsGap(d) && Gap(d).Reason == GapReason.ChannelOverflow).ToList();
        Assert.Single(overflow);
        Assert.Equal(5UL, Gap(overflow[0]).Dropped);

        var gaps = ServiceGaps(all);
        Assert.Single(gaps);
        var g = Gap(gaps[0].Draft);
        Assert.Equal(GapReason.SourceLost, g.Reason);
        Assert.Equal(t[18], g.FromSessionTime); // frame 19: the last transferred before the failure
        Assert.Equal(t[19], g.ToSessionTime);   // frame 21: the first after it
        Assert.Equal(t[19], all[gaps[0].Index + 1].Header.SessionTime); // the gap precedes the frame that ends it
        AssertExtractorSeqContinuous(all);
    }

    // ------------------------------------------------------------------ SC-10 reconnect

    /// <summary>
    /// SC-10 (12 §4): existing <c>reconnect</c> — sim exits 40–50 s, frozen 80–100 s → gaps with bounds. Literal bounds
    /// from the scenario, tolerance two 60 Hz steps. Duplicate laps and the reconciliation with ResultsPositions are
    /// history-level (QA-04), not part of this test.
    /// </summary>
    [Fact]
    public void SC10_reconnect_and_freeze_become_gaps_with_bounds_and_a_new_ConnectionId()
    {
        using var tmp = new TempDir();
        using var ch = new RaceEventChannel();
        using var col = new Collector(ch);
        var src = new ReconnectScenarioSource();
        using var svc = new TelemetryService(new TelemetryConfig { Source = SourceChoice.Live, EmitRaceEvents = true }, new TelemetryServiceOptions
        {
            SourceFactory = _ => src,
            RaceEvents = ch,
            AfterBuild = OnePerFrame(),
            StaleAfterSeconds = 0, // the scenario is not paced: a frozen tick is stale at once
            DisableTrackMap = true,
            RefuelRates = new RefuelRateStore(tmp.Dir),
        });
        svc.Start();
        WaitFor(() => src.ScenarioTime > 110, 30, "the scenario to pass 110 s");
        svc.Dispose();
        var all = col.Stop();

        var gaps = ServiceGaps(all);
        Assert.Equal(2, gaps.Count);

        var reconnect = Gap(gaps[0].Draft);
        Assert.Equal(GapReason.Reconnect, reconnect.Reason);
        Assert.InRange(reconnect.FromSessionTime, 40 - TwoTicks, 40 + TwoTicks);
        Assert.InRange(reconnect.ToSessionTime, 50 - TwoTicks, 50 + TwoTicks);
        Assert.Equal(reconnect.FromSessionTime, gaps[0].Draft.Header.SessionTime);
        Assert.Equal(new RaceEventSource(1, 2, 0, HistorySpace.Live, ReplayMode.NotReplay), gaps[0].Draft.Source);
        Assert.Equal(1L, reconnect.SourceGeneration);
        Assert.Equal(0UL, reconnect.Dropped);

        var stale = Gap(gaps[1].Draft);
        Assert.Equal(GapReason.SourceStale, stale.Reason);
        Assert.InRange(stale.FromSessionTime, 80 - TwoTicks, 80 + TwoTicks);
        Assert.InRange(stale.ToSessionTime, 100 - TwoTicks, 100 + TwoTicks);
        Assert.Equal(2, gaps[1].Draft.Source.ConnectionId); // a freeze is not a reconnect

        // Bounds are the frames on both sides: the last draft before the gap and the first after it
        foreach (var (index, draft) in gaps)
        {
            var g = Gap(draft);
            Assert.Equal(g.FromSessionTime, all[index - 1].Header.SessionTime);
            Assert.Equal(g.ToSessionTime, all[index + 1].Header.SessionTime);
        }

        // Drafts before the reconnect belong to connection 1, after it to connection 2
        Assert.All(all.Take(gaps[0].Index), d => Assert.Equal(1, d.Source.ConnectionId));
        Assert.All(all.Skip(gaps[0].Index), d => Assert.Equal(2, d.Source.ConnectionId));
        Assert.Equal(2, svc.ConnectionId);
        Assert.Equal(2, Volatile.Read(ref src.ConnectCalls));
        Assert.Equal(0UL, ch.DroppedTotal);
        AssertExtractorSeqContinuous(all);
    }

    // ------------------------------------------------------------------ SC-22 source switch and loop

    /// <summary>
    /// SC-22 (12 §4): Live → Playback → Simulation and a playback loop. At the service level: generations never mix in the
    /// channel, each ends with a SourceChanged gap in its own generation before the next starts, and the loop starts a new
    /// PlaybackEpoch whose frames are each delivered once.
    /// </summary>
    [Fact]
    public void SC22_source_switches_keep_generations_apart_and_a_loop_starts_a_new_epoch()
    {
        using var tmp = new TempDir();
        string path = WriteRecording(tmp.File("loop.ahtel"), 600);
        using var ch = new RaceEventChannel();
        using var col = new Collector(ch);
        using var svc = new TelemetryService(new TelemetryConfig { Source = SourceChoice.Live, EmitRaceEvents = true }, new TelemetryServiceOptions
        {
            SourceFactory = cfg => cfg.Source switch
            {
                SourceChoice.Live => new FakeSource("LIVE", DataSourceKind.Live),
                SourceChoice.Playback => new TelemetryPlaybackSource(cfg.PlaybackFile) { Unpaced = true },
                _ => new FakeSource("SIM", DataSourceKind.Simulation),
            },
            RaceEvents = ch,
            AfterBuild = OnePerFrame(),
            DisableTrackMap = true,
            RefuelRates = new RefuelRateStore(tmp.Dir),
        });
        svc.Start();
        WaitFor(() => col.Items.Count(d => d.Source.SourceGeneration == 1) >= 10, 10, "live drafts");

        svc.Configure(new TelemetryConfig { Source = SourceChoice.Playback, PlaybackFile = path, PlaybackLoop = true, EmitRaceEvents = true });
        WaitFor(() => col.Items.Where(d => d.Source.SourceGeneration == 2 && IsData(d)).Select(d => d.Source.PlaybackEpoch).Distinct().Count() >= 2,
            15, "the playback to loop");

        svc.Configure(Sim("x"));
        WaitFor(() => col.Items.Count(d => d.Source.SourceGeneration == 3) >= 10, 10, "simulation drafts");
        svc.Dispose();
        var all = col.Stop();

        // Generations in order, never interleaved; spaces by source kind
        var gens = all.Select(d => d.Source.SourceGeneration).ToList();
        Assert.Equal(new long[] { 1, 2, 3 }, gens.Distinct().ToArray());
        for (int i = 1; i < gens.Count; i++) Assert.True(gens[i] >= gens[i - 1], "generations mixed in the channel");
        Assert.All(all.Where(d => d.Source.SourceGeneration == 1), d => Assert.Equal(HistorySpace.Live, d.Source.Space));
        Assert.All(all.Where(d => d.Source.SourceGeneration == 2), d => Assert.Equal(HistorySpace.FilePlayback, d.Source.Space));
        Assert.All(all.Where(d => d.Source.SourceGeneration == 3), d => Assert.Equal(HistorySpace.Simulation, d.Source.Space));

        // Each old generation ends with SourceChanged (its last transferred frame → unknown end), stamped with itself
        var gaps = ServiceGaps(all);
        Assert.Equal(2, gaps.Count);
        for (int k = 0; k < 2; k++)
        {
            long gen = k + 1;
            var (index, draft) = gaps[k];
            var g = Gap(draft);
            Assert.Equal(GapReason.SourceChanged, g.Reason);
            Assert.Equal(gen, draft.Source.SourceGeneration);
            Assert.Equal(gen, g.SourceGeneration);
            Assert.True(double.IsNaN(g.ToSessionTime));
            var lastData = all.Take(index).Last(IsData);
            Assert.Equal(gen, lastData.Source.SourceGeneration);
            Assert.Equal(lastData.Header.SessionTime, g.FromSessionTime);
            Assert.Equal(gen + 1, all[index + 1].Source.SourceGeneration); // nothing of the old generation after it
        }

        // Loop: a new epoch; every frame of the recording delivered once per epoch, in order
        var playback = all.Where(d => d.Source.SourceGeneration == 2 && IsData(d)).ToList();
        var epochs = playback.Select(d => d.Source.PlaybackEpoch).Distinct().ToList();
        Assert.True(epochs.Count >= 2);
        Assert.Equal(epochs[0] + 1, epochs[1]);
        var first = playback.Where(d => d.Source.PlaybackEpoch == epochs[0]).Select(d => d.Header.SessionTime).ToList();
        Assert.Equal(Enumerable.Range(0, 600).Select(k => k / 60.0), first);
        var second = playback.Where(d => d.Source.PlaybackEpoch == epochs[1]).Select(d => d.Header.SessionTime).ToList();
        Assert.Equal(Enumerable.Range(0, second.Count).Select(k => k / 60.0), second);

        // One connection per source; the channel follows the generations
        Assert.Equal(new[] { 1, 2, 3 }, all.Where(IsData).Select(d => d.Source.ConnectionId).Distinct().ToArray());
        Assert.Equal(3L, ch.State.SourceGeneration);
        AssertExtractorSeqContinuous(all);
    }

    // ------------------------------------------------------------------ recording gaps and seeking

    [Fact]
    public void Recorder_gap_records_become_a_RecordingGap_with_the_frames_on_both_sides_as_bounds()
    {
        using var tmp = new TempDir();
        // Frames k = 1200…1319 dropped by the "recorder": last before k = 1199, first after k = 1320
        string path = WriteRecording(tmp.File("gap.ahtel"), 1800, skipFrom: 1200, skipCount: 120);
        using var ch = new RaceEventChannel();
        using var col = new Collector(ch);
        using var svc = new TelemetryService(new TelemetryConfig { Source = SourceChoice.Playback, PlaybackFile = path, PlaybackLoop = false, EmitRaceEvents = true },
            new TelemetryServiceOptions
            {
                SourceFactory = cfg => new TelemetryPlaybackSource(cfg.PlaybackFile) { Unpaced = true },
                RaceEvents = ch,
                AfterBuild = OnePerFrame(),
            });
        svc.Start();
        WaitFor(() => col.Items.Count(IsData) >= 1800 - 120, 20, "the whole recording");
        svc.Dispose();
        var all = col.Stop();

        var gaps = ServiceGaps(all);
        Assert.Single(gaps);
        var g = Gap(gaps[0].Draft);
        Assert.Equal(GapReason.RecordingGap, g.Reason);
        Assert.Equal(1199 / 60.0, g.FromSessionTime);
        Assert.Equal(1320 / 60.0, g.ToSessionTime);
        Assert.Equal(0UL, g.Dropped); // a time gap: recorder frames are not events
        Assert.Equal(1320 / 60.0, all[gaps[0].Index + 1].Header.SessionTime);
        Assert.Equal(HistorySpace.FilePlayback, gaps[0].Draft.Source.Space);
        Assert.Equal(1800 - 120, all.Count(IsData));
        AssertExtractorSeqContinuous(all);
    }

    [Fact]
    public void Forward_seek_is_a_SeekForward_gap_and_every_finished_seek_starts_a_new_epoch()
    {
        using var tmp = new TempDir();
        string path = WriteRecording(tmp.File("seek.ahtel"), 5400); // 90 s
        using var ch = new RaceEventChannel();
        using var col = new Collector(ch);
        TelemetryService? svcRef = null;
        int seekIssued = 0;
        Action<SnapshotBuilder, BuildOptions, TelemetryFrame> inject = (b, o, f) =>
        {
            if (!o.EmitRaceEvents) return;
            double t = f.ReadDouble("SessionTime");
            b.Events.TryAdd(Marker(t, f.ReadInt("SessionNum"), (uint)f.Tick));
            // At exactly frame k = 600 (10 s): pause and seek to 60 s before the next frame is read
            if (t == 600 / 60.0 && Interlocked.Exchange(ref seekIssued, 1) == 0)
            {
                svcRef!.SendPlaybackCommand(new PlaybackCommand(PlaybackCommandKind.Pause));
                svcRef.SendPlaybackCommand(new PlaybackCommand(PlaybackCommandKind.Seek, 60));
            }
        };
        TelemetrySnapshot? last = null;
        using var svc = new TelemetryService(
            new TelemetryConfig { Source = SourceChoice.Playback, PlaybackFile = path, PlaybackLoop = false, SimulationSpeed = 16, EmitRaceEvents = true },
            new TelemetryServiceOptions
            {
                SourceFactory = cfg => new TelemetryPlaybackSource(cfg.PlaybackFile),
                RaceEvents = ch,
                AfterBuild = inject,
            });
        svcRef = svc;
        svc.SnapshotReady += s => Volatile.Write(ref last, s);
        svc.Start();

        WaitFor(() => Volatile.Read(ref last)?.Playback is { SeekCount: 1, Paused: true, Seeking: false }, 20, "the forward seek");
        Assert.Equal(1, svc.PlaybackEpoch);
        Assert.DoesNotContain(col.Items, d => IsData(d) && d.Header.SessionTime > 10.0); // the seek transferred nothing
        svc.SendPlaybackCommand(new PlaybackCommand(PlaybackCommandKind.Play));
        WaitFor(() => col.Items.Any(d => IsData(d) && d.Header.SessionTime > 61), 20, "playback after the seek");

        svc.SendPlaybackCommand(new PlaybackCommand(PlaybackCommandKind.Seek, 30)); // back: rebuilt from the first frame
        WaitFor(() => col.Items.Any(d => IsData(d) && d.Source.PlaybackEpoch == 2 && d.Header.SessionTime > 31), 20, "playback after the seek back");
        svc.Dispose();
        var all = col.Stop();

        var gaps = ServiceGaps(all);
        Assert.Single(gaps); // going back leaves no gap: the history already holds that part
        var g = Gap(gaps[0].Draft);
        Assert.Equal(GapReason.SeekForward, g.Reason);
        Assert.Equal(600 / 60.0, g.FromSessionTime);  // last transferred frame k = 600
        Assert.Equal(3601 / 60.0, g.ToSessionTime);   // first frame after 60 s: k = 3601
        Assert.Equal(1, gaps[0].Draft.Source.PlaybackEpoch);
        Assert.Equal(3601 / 60.0, all[gaps[0].Index + 1].Header.SessionTime);

        var data = all.Where(IsData).ToList();
        Assert.All(data.Where(d => d.Source.PlaybackEpoch == 0), d => Assert.True(d.Header.SessionTime <= 10.0));
        Assert.Equal(0, data.First().Source.PlaybackEpoch);
        Assert.Equal(1, data.First(d => d.Header.SessionTime > 10.0).Source.PlaybackEpoch);
        var afterBack = data.First(d => d.Source.PlaybackEpoch == 2);
        Assert.Equal(1801 / 60.0, afterBack.Header.SessionTime); // first frame after 30 s: k = 1801
        Assert.Equal(2, svc.PlaybackEpoch);
        AssertExtractorSeqContinuous(all);
    }

    // ------------------------------------------------------------------ EmitRaceEvents and the source key

    [Fact]
    public void EmitRaceEvents_is_not_part_of_the_source_key_and_a_pause_in_collection_is_a_gap()
    {
        var off = Sim("a", emit: false);
        Assert.Equal(off.SourceKey, (off with { EmitRaceEvents = true }).SourceKey);

        using var ch = new RaceEventChannel();
        using var col = new Collector(ch);
        int created = 0;
        var src = new FakeSource("A");
        var options = new ConcurrentQueue<bool>();
        using var svc = new TelemetryService(off, new TelemetryServiceOptions
        {
            SourceFactory = _ => { Interlocked.Increment(ref created); return src; },
            RaceEvents = ch,
            AfterBuild = OnePerFrame(options),
        });
        svc.Start();
        WaitFor(() => options.Count > 10, 10, "frames without Race Control");
        Assert.Empty(col.Items);

        svc.Configure(off with { EmitRaceEvents = true });
        Assert.Equal(1, svc.Generation);
        WaitFor(() => col.Items.Count >= 10, 10, "drafts");
        svc.Configure(off);
        int offAt = options.Count;
        WaitFor(() => options.Skip(offAt).Count(e => !e) >= 10, 10, "frames after switching off");
        svc.Configure(off with { EmitRaceEvents = true });
        int onAt = col.Items.Count;
        WaitFor(() => col.Items.Count >= onAt + 10, 10, "drafts after switching on again");
        svc.Dispose();
        var all = col.Stop();

        Assert.Equal(1, svc.Generation);
        Assert.Equal(1, Volatile.Read(ref created)); // never a source switch
        Assert.Equal(1, svc.ConnectionId);
        Assert.All(all, d => Assert.Equal(1L, d.Source.SourceGeneration));

        var gaps = ServiceGaps(all);
        Assert.Single(gaps);
        var g = Gap(gaps[0].Draft);
        Assert.Equal(GapReason.Unknown, g.Reason);
        Assert.Equal(all[gaps[0].Index - 1].Header.SessionTime, g.FromSessionTime);
        Assert.Equal(all[gaps[0].Index + 1].Header.SessionTime, g.ToSessionTime);
        Assert.True(g.ToSessionTime > g.FromSessionTime);
        AssertExtractorSeqContinuous(all);
    }

    // ------------------------------------------------------------------ LiveRaceSample slot

    [Fact]
    public void The_LiveRaceSample_slot_is_stamped_degrades_with_the_source_and_empties_when_Race_Control_stops()
    {
        using var ch = new RaceEventChannel();
        using var col = new Collector(ch);
        var src = new FakeSource("A");
        LiveRaceSample? current = new LiveRaceSample { SessionNum = 7, SourceGeneration = 0 };
        using var svc = new TelemetryService(Sim("a"), new TelemetryServiceOptions
        {
            SourceFactory = _ => src,
            RaceEvents = ch,
            LiveSampleSource = _ => Volatile.Read(ref current),
            StaleAfterSeconds = 0.2,
            IdlePublishSeconds = 0.05,
        });
        svc.Start();

        // The builder's sample does not know the connection: the slot holds a re-stamped copy
        WaitFor(() => svc.LiveSample != null, 10, "a sample");
        var a = svc.LiveSample!;
        Assert.NotSame(Volatile.Read(ref current), a);
        Assert.Equal(7, a.SessionNum);
        Assert.Equal((1L, 1, 0, HistorySpace.Simulation, Freshness.Lost), (a.SourceGeneration, a.ConnectionId, a.PlaybackEpoch, a.Space, a.Freshness));

        // A sample already carrying the service's stamp is published as is
        var stamped = new LiveRaceSample
        {
            SessionNum = 8, SourceGeneration = 1, ConnectionId = 1, PlaybackEpoch = 0, Space = HistorySpace.Simulation, Freshness = Freshness.Fresh,
        };
        Volatile.Write(ref current, stamped);
        WaitFor(() => ReferenceEquals(svc.LiveSample, stamped), 10, "the stamped sample");

        // The source stops delivering: the last sample stays, marked Stale
        src.Frozen = true;
        WaitFor(() => svc.LiveSample?.Freshness == Freshness.Stale, 10, "a stale sample");
        Assert.Equal(8, svc.LiveSample!.SessionNum);
        src.Frozen = false;
        var next = stamped with { SessionNum = 9 };
        Volatile.Write(ref current, next);
        WaitFor(() => ReferenceEquals(svc.LiveSample, next), 10, "a new sample after the freeze");

        // Race Control off: nothing stays published
        svc.Configure(Sim("a", emit: false));
        WaitFor(() => svc.LiveSample == null, 10, "the slot to empty");
        svc.Dispose();
    }
}

/// <summary>
/// TEL-04, 11 §3.1: the per-frame transfer path of the telemetry thread allocates nothing (writing a frame's drafts,
/// folding buffer overflow into the channel's gap, creating a service gap draft). GC allocation counter of this thread,
/// exact 0 bytes (DL-020: in the AllocationSensitive collection).
/// </summary>
[Collection("AllocationSensitive")] // DL-020, QA-12: zero-allocation assertions run without parallel tests
public class TelemetryServiceEventsAllocationTests
{
    private static RaceEventDraft Data(uint id, double t) =>
        RaceEventDraft.Create(RaceEventKind.RaceFlagChanged, t, 0, -1, -1, ValueOrigin.Measured, EventQuality.None,
            new RaceFlagChangedPayload { NewFlags = id });

    [Fact]
    public void Transferring_frames_and_creating_gap_drafts_allocates_nothing()
    {
        using var ch = new RaceEventChannel(1024);
        var frame = new RaceEventBuffer();
        for (uint i = 0; i < 100; i++) frame.TryAdd(Data(i, i));
        var small = new RaceEventBuffer(4); // overflow: 2 of 6 refused
        for (uint i = 0; i < 6; i++) small.TryAdd(Data(i, 500 + i));
        var stamp = new RaceEventSource(3, 2, 1, HistorySpace.Live, ReplayMode.NotReplay);
        var sink = new RaceEventDraft[1024];

        void Round()
        {
            TelemetryService.WriteFrameEvents(ch, frame, in stamp);
            TelemetryService.WriteFrameEvents(ch, small, in stamp);
            var gap = TelemetryService.CreateGapDraft(GapReason.SourceStale, 10, 11, 0, in stamp);
            ch.TryWrite(in gap);
            while (ch.Drain(sink) > 0) { }
        }

        for (int i = 0; i < 10; i++) Round(); // warm-up (JIT, first-use statics)
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++) Round();
        long after = GC.GetAllocatedBytesForCurrentThread();
        Assert.Equal(0, after - before);

        // And what went through is what was meant: stamp applied, overflow folded into a marker
        ch.TryWrite(Data(0, 0));
        TelemetryService.WriteFrameEvents(ch, small, in stamp);
        int n = ch.Drain(sink);
        Assert.Equal(1 + 4 + 1, n);
        for (int i = 1; i <= 4; i++) Assert.Equal(stamp, sink[i].Source);
        var marker = sink[5].PayloadAs<TelemetryGapPayload>();
        Assert.Equal(GapReason.ChannelOverflow, marker.Reason);
        Assert.Equal(2UL, marker.Dropped);
        Assert.Equal(504.0, marker.FromSessionTime);
        Assert.Equal(505.0, marker.ToSessionTime);
    }

    [Fact]
    public void A_service_gap_draft_carries_its_bounds_and_stamp()
    {
        var stamp = new RaceEventSource(5, 3, 2, HistorySpace.FilePlayback, ReplayMode.NotReplay);
        var d = TelemetryService.CreateGapDraft(GapReason.RecordingGap, 12.5, 14.0, 2, in stamp);
        Assert.Equal(RaceEventKind.TelemetryGapDetected, d.Kind);
        Assert.Equal(12.5, d.Header.SessionTime); // header time = start of the gap
        Assert.Equal(2, d.Header.SessionNum);
        Assert.Equal(-1, d.Header.CarIdx);
        Assert.Equal(-1, d.Header.EntryId);
        Assert.Equal(ValueOrigin.Observed, d.Header.Origin);
        Assert.Equal(stamp, d.Source);
        var p = d.PayloadAs<TelemetryGapPayload>();
        Assert.Equal((GapReason.RecordingGap, 12.5, 14.0, 0UL, 5L, 0u, 0u),
            (p.Reason, p.FromSessionTime, p.ToSessionTime, p.Dropped, p.SourceGeneration, p.FromExtractorSeq, p.ToExtractorSeq));
    }
}
