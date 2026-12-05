using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using ApexHUD.Core.Telemetry;
using ApexHUD.Core.Telemetry.Replay;
using ApexHUD.Core.Telemetry.Sdk;
using ApexHUD.Core.Telemetry.Simulation;
using ApexHUD.Windows;

namespace ApexHUD.Tests;

/// <summary>
/// Controllable source backed by a real <see cref="RaceSimulator"/> (so the production SnapshotBuilder gets
/// genuine frames). Records which threads touched it and how often it was disposed.
/// </summary>
internal sealed class FakeSource : ITelemetrySource
{
    private readonly RaceSimulator _sim = ScenarioLibrary.Create("gt3-race").Create();
    private readonly ConcurrentDictionary<int, byte> _threads = new();
    private int _disposeCalls;

    public FakeSource(string name, DataSourceKind kind = DataSourceKind.Simulation) { Description = name; Kind = kind; }

    public DataSourceKind Kind { get; }
    public string Description { get; }
    public bool IsConnected { get; private set; }
    public int SessionInfoVersion => _sim.SessionInfoVersion;

    public volatile bool FailConnect;
    public volatile bool BlockInRead;
    public volatile bool Frozen;
    public volatile bool ThrowOnDispose;
    public int DisposeDelayMs;
    public int ConnectCalls;
    public int ReadCalls;
    public int DisposeCalls => Volatile.Read(ref _disposeCalls);
    public bool UsedByOneThread => _threads.Count <= 1;
    public readonly ManualResetEventSlim Disposed = new(false);

    private void Touch() => _threads.TryAdd(Environment.CurrentManagedThreadId, 0);

    public bool TryConnect()
    {
        Touch();
        Interlocked.Increment(ref ConnectCalls);
        if (FailConnect) return false;
        IsConnected = true;
        return true;
    }

    public void Disconnect() { Touch(); IsConnected = false; }

    public FrameReadResult ReadNext(int timeoutMs, out TelemetryFrame? frame) => ReadNext(timeoutMs, out frame, CancellationToken.None);

    public FrameReadResult ReadNext(int timeoutMs, out TelemetryFrame? frame, CancellationToken cancel)
    {
        Touch();
        Interlocked.Increment(ref ReadCalls);
        frame = null;
        if (BlockInRead)
        {
            cancel.WaitHandle.WaitOne(); // a source whose wait only ends on cancellation
            return FrameReadResult.NoNewData;
        }
        if (cancel.WaitHandle.WaitOne(2)) return FrameReadResult.NoNewData;
        if (Frozen) return FrameReadResult.NoNewData;
        _sim.Step();
        frame = _sim.Frame;
        return FrameReadResult.NewFrame;
    }

    /// <summary>When set, the next GetSessionInfoYaml call signals <see cref="InYaml"/> and blocks until released.</summary>
    public ManualResetEventSlim? BlockYaml;
    public readonly ManualResetEventSlim InYaml = new(false);

    public string GetSessionInfoYaml()
    {
        Touch();
        var gate = Interlocked.Exchange(ref BlockYaml, null);
        if (gate != null)
        {
            InYaml.Set();
            gate.Wait();
        }
        return _sim.Yaml;
    }

    public void Dispose()
    {
        Touch();
        Interlocked.Increment(ref _disposeCalls);
        if (DisposeDelayMs > 0) Thread.Sleep(DisposeDelayMs);
        Disposed.Set();
        if (ThrowOnDispose) throw new IOException("close failed (test)");
    }
}

public class LifecycleTests
{
    static LifecycleTests() => ApexHUD.Core.Diagnostics.Log.FilePath = null;

    private static TelemetryConfig Sim(string id) => new() { Source = SourceChoice.Scenario, ScenarioId = id };

    private static void WaitFor(Func<bool> cond, double seconds, string what)
    {
        var sw = Stopwatch.StartNew();
        while (!cond())
        {
            if (sw.Elapsed.TotalSeconds > seconds) throw new Xunit.Sdk.XunitException("Timed out waiting for " + what);
            Thread.Sleep(5);
        }
    }

    [Fact]
    public void Dispose_during_a_blocking_wait_returns_promptly_and_is_idempotent()
    {
        var src = new FakeSource("A") { BlockInRead = true };
        var svc = new TelemetryService(Sim("a"), new TelemetryServiceOptions
        {
            SourceFactory = _ => src,
            ShutdownWait = TimeSpan.FromSeconds(10) // promptness must come from cancellation, not this timeout
        });
        svc.Start();
        WaitFor(() => Volatile.Read(ref src.ReadCalls) > 0, 5, "the worker to block in ReadNext");

        var sw = Stopwatch.StartNew();
        svc.Dispose();
        sw.Stop();
        Assert.True(sw.ElapsedMilliseconds < 1000, $"Dispose took {sw.ElapsedMilliseconds} ms");
        Assert.True(src.Disposed.IsSet, "source not disposed by the worker before Dispose returned");
        svc.Dispose();
        svc.Dispose();
        Assert.Equal(1, src.DisposeCalls);
        Assert.True(src.UsedByOneThread, "source touched by more than one thread");
    }

    [Fact]
    public void No_snapshot_is_raised_after_Dispose_returns()
    {
        var src = new FakeSource("A");
        var svc = new TelemetryService(Sim("a"), new TelemetryServiceOptions { SourceFactory = _ => src });
        int count = 0;
        int afterDispose = 0;
        bool disposed = false;
        svc.SnapshotReady += _ =>
        {
            Interlocked.Increment(ref count);
            if (Volatile.Read(ref disposed)) Interlocked.Increment(ref afterDispose);
            Thread.Sleep(1); // widen the race window
        };
        svc.Start();
        WaitFor(() => Volatile.Read(ref count) > 20, 10, "snapshots");
        svc.Dispose();
        Volatile.Write(ref disposed, true);
        Thread.Sleep(300);
        Assert.Equal(0, Volatile.Read(ref afterDispose));
    }

    [Fact]
    public void Frame_in_processing_when_Dispose_returns_is_never_published()
    {
        // The worker is past its cancellation check (inside frame processing) when Dispose runs and returns;
        // the snapshot it then builds must be dropped.
        var gate = new ManualResetEventSlim(false);
        var src = new FakeSource("A") { BlockYaml = gate };
        var svc = new TelemetryService(Sim("a"), new TelemetryServiceOptions { SourceFactory = _ => src, ShutdownWait = TimeSpan.FromMilliseconds(100) });
        bool disposeReturned = false;
        int publishedAfterDispose = 0;
        svc.SnapshotReady += s =>
        {
            if (s.IsConnected && Volatile.Read(ref disposeReturned)) Interlocked.Increment(ref publishedAfterDispose);
        };
        svc.Start();
        Assert.True(src.InYaml.Wait(TimeSpan.FromSeconds(10)), "worker never reached frame processing");
        svc.Dispose(); // join times out: the worker is still blocked inside processing
        Volatile.Write(ref disposeReturned, true);
        gate.Set();    // let the worker finish building and try to publish
        Assert.True(src.Disposed.Wait(TimeSpan.FromSeconds(5)));
        Assert.Equal(0, Volatile.Read(ref publishedAfterDispose));
    }

    [Fact]
    public void Slow_closing_source_does_not_hang_shutdown_and_is_closed_once_by_the_worker()
    {
        var src = new FakeSource("A") { DisposeDelayMs = 1500 };
        var svc = new TelemetryService(Sim("a"), new TelemetryServiceOptions
        {
            SourceFactory = _ => src,
            ShutdownWait = TimeSpan.FromMilliseconds(200)
        });
        int published = 0;
        svc.SnapshotReady += _ => Interlocked.Increment(ref published);
        svc.Start();
        WaitFor(() => Volatile.Read(ref published) > 5, 10, "snapshots");

        var sw = Stopwatch.StartNew();
        svc.Dispose();
        Assert.True(sw.ElapsedMilliseconds < 1000, $"Dispose blocked {sw.ElapsedMilliseconds} ms on a slow source");
        int atDispose = Volatile.Read(ref published);
        Assert.True(src.Disposed.Wait(TimeSpan.FromSeconds(5)), "slow source was never closed");
        Thread.Sleep(100);
        Assert.Equal(1, src.DisposeCalls);
        Assert.Equal(atDispose, Volatile.Read(ref published));
        Assert.True(src.UsedByOneThread);
    }

    [Fact]
    public void Throwing_close_is_contained_on_switch_and_shutdown()
    {
        var created = new ConcurrentQueue<FakeSource>();
        var svc = new TelemetryService(Sim("a"), new TelemetryServiceOptions
        {
            SourceFactory = cfg =>
            {
                var s = new FakeSource(cfg.ScenarioId) { ThrowOnDispose = true };
                created.Enqueue(s);
                return s;
            }
        });
        TelemetrySnapshot? last = null;
        svc.SnapshotReady += s => Volatile.Write(ref last, s);
        svc.Start();
        WaitFor(() => Volatile.Read(ref last)?.SourceLabel == "a", 10, "source a");
        svc.Configure(Sim("b"));
        WaitFor(() => Volatile.Read(ref last)?.SourceLabel == "b" && Volatile.Read(ref last)!.IsConnected, 10, "source b after a throwing close");
        svc.Dispose();
        Assert.All(created, s => Assert.Equal(1, s.DisposeCalls));
    }

    [Fact]
    public void Hundred_source_switches_never_mix_generations()
    {
        var sources = new ConcurrentQueue<FakeSource>();
        int n = 0;
        var svc = new TelemetryService(Sim("s0"), new TelemetryServiceOptions
        {
            SourceFactory = cfg =>
            {
                var s = new FakeSource($"{cfg.ScenarioId}#{Interlocked.Increment(ref n)}");
                sources.Enqueue(s);
                return s;
            }
        });
        var seen = new ConcurrentQueue<(string Label, long Gen, long SvcGenAtPublish)>();
        svc.SnapshotReady += s => seen.Enqueue((s.SourceLabel, s.Generation, svc.Generation));
        svc.Start();

        var rnd = new Random(7);
        for (int i = 1; i <= 100; i++)
        {
            svc.Configure(Sim("s" + i));
            if (rnd.Next(3) == 0) Thread.Sleep(rnd.Next(0, 4));
        }
        long finalGen = svc.Generation;
        WaitFor(() => seen.Any(x => x.Gen == finalGen && x.Label.StartsWith("s100#")), 10, "final source to publish");
        svc.Dispose();

        Assert.Equal(101, finalGen); // generation 1 + 100 switches
        var byLabel = seen.Where(x => x.Label.Length > 0).GroupBy(x => x.Label).ToList();
        foreach (var g in byLabel)
        {
            // One source instance = exactly one generation, and it is the generation of its own configuration
            Assert.Single(g.Select(x => x.Gen).Distinct());
            long gen = g.First().Gen;
            Assert.Equal("s" + (gen - 1), g.Key.Split('#')[0]);
        }
        // A snapshot is never tagged with a generation newer than the service had requested
        Assert.All(seen, x => Assert.True(x.Gen <= x.SvcGenAtPublish));
        // Every source the worker created was closed exactly once, by one thread
        Assert.All(sources, s => { Assert.Equal(1, s.DisposeCalls); Assert.True(s.UsedByOneThread); });
    }

    [Fact]
    public void Shutdown_during_reconnect_backoff_is_prompt()
    {
        var src = new FakeSource("A") { FailConnect = true };
        var svc = new TelemetryService(Sim("a"), new TelemetryServiceOptions { SourceFactory = _ => src, ShutdownWait = TimeSpan.FromSeconds(10) });
        var states = new ConcurrentQueue<ConnectionState>();
        svc.SnapshotReady += s => states.Enqueue(s.State);
        svc.Start();
        WaitFor(() => Volatile.Read(ref src.ConnectCalls) >= 2, 10, "a few reconnect attempts");
        var sw = Stopwatch.StartNew();
        svc.Dispose();
        Assert.True(sw.ElapsedMilliseconds < 1000, $"Dispose took {sw.ElapsedMilliseconds} ms during backoff");
        Assert.All(states, s => Assert.Equal(ConnectionState.Disconnected, s));
    }

    [Fact]
    public void Paused_producer_goes_stale_without_reconnecting_and_recovers()
    {
        var src = new FakeSource("A");
        var svc = new TelemetryService(Sim("a"), new TelemetryServiceOptions { SourceFactory = _ => src, StaleAfterSeconds = 0.2, IdlePublishSeconds = 0.05 });
        var seen = new ConcurrentQueue<TelemetrySnapshot>();
        svc.SnapshotReady += s => seen.Enqueue(s);
        svc.Start();
        WaitFor(() => seen.Count(s => s.Freshness == DataFreshness.Fresh && s.IsConnected) > 10, 10, "fresh data");

        src.Frozen = true;
        WaitFor(() => seen.Any(s => s.Freshness == DataFreshness.Stale), 5, "stale marking");
        Thread.Sleep(300);
        int connectsWhileFrozen = Volatile.Read(ref src.ConnectCalls);
        src.Frozen = false;
        WaitFor(() => seen.Reverse().First().Freshness == DataFreshness.Fresh, 5, "fresh again");
        svc.Dispose();

        var list = seen.ToList();
        int firstStale = list.FindIndex(s => s.Freshness == DataFreshness.Stale);
        var stale = list.Where(s => s.Freshness == DataFreshness.Stale).ToList();
        Assert.True(stale.Count >= 2, "stale snapshots are re-published while frozen");
        Assert.All(stale, s => { Assert.True(s.DataAgeSeconds >= 0.2); Assert.True(s.IsConnected); });
        Assert.DoesNotContain(list, s => s.State is ConnectionState.Disconnected or ConnectionState.Reconnecting);
        Assert.Equal(1, connectsWhileFrozen); // a pause is not a reconnect
        Assert.Equal(1, Volatile.Read(ref src.ConnectCalls));
        Assert.Equal(0, list[^1].Diagnostics!.Reconnects);
        Assert.True(list[^1].Diagnostics!.StaleEpisodes >= 1);
        Assert.True(firstStale > 0);
    }

    [Fact]
    public void Dispose_while_recording_finalizes_a_readable_file()
    {
        string dir = Path.Combine(Path.GetTempPath(), "apexhud-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string path = Path.Combine(dir, "rec.ahtel");
            var src = new FakeSource("LIVE", DataSourceKind.Live);
            var svc = new TelemetryService(new TelemetryConfig { Source = SourceChoice.Live, RecordLive = true }, new TelemetryServiceOptions
            {
                SourceFactory = _ => src,
                RecorderFactory = () => TelemetryRecorder.CreateAt(path, new RecordingLimits { BlockWhenFull = true })
            });
            int n = 0;
            svc.SnapshotReady += s => { if (s.IsConnected) Interlocked.Increment(ref n); };
            svc.Start();
            WaitFor(() => Volatile.Read(ref n) > 60, 10, "frames to record");
            svc.Dispose();

            // The file is closed (not locked) and plays back
            using var pb = new TelemetryPlaybackSource(path) { Unpaced = true };
            Assert.True(pb.TryConnect());
            int frames = 0;
            while (!pb.Ended && pb.ReadNext(5, out var f) != FrameReadResult.Disconnected) if (f != null) frames++;
            Assert.True(frames > 30, $"only {frames} frames in the recording");
            Assert.Null(pb.Problem); // finished with its end marker (not a crash leftover)
            Assert.False(File.Exists(path + RecordingFormat.PartSuffix));
            Assert.True(RecordingMeta.TryRead(path)?.Complete, "metadata written and marks the file complete");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    [Fact]
    public void Simulated_exit_and_hang_map_to_lost_and_stale()
    {
        ScenarioSource? scenario = null;
        var svc = new TelemetryService(new TelemetryConfig { Source = SourceChoice.Scenario, ScenarioId = "reconnect", SimulationSpeed = 16 },
            new TelemetryServiceOptions
            {
                StaleAfterSeconds = 0.3,
                SourceFactory = cfg => scenario = new ScenarioSource(ScenarioLibrary.Create(cfg.ScenarioId))
            });
        var seen = new ConcurrentQueue<(ConnectionState State, DataFreshness Fresh, bool Connected, int Rel)>();
        svc.SnapshotReady += s => seen.Enqueue((s.State, s.Freshness, s.IsConnected, s.Relative.Count));
        try
        {
            svc.Start();
            var sw = Stopwatch.StartNew();
            while (sw.Elapsed < TimeSpan.FromSeconds(15))
            {
                Thread.Sleep(100);
                if (Volatile.Read(ref scenario)?.Simulator.Time > 110) break;
            }
        }
        finally
        {
            svc.Dispose();
        }

        // Collapse into phases: fresh -> lost (exit 40–50 s) -> fresh -> stale (hang 80–100 s) -> fresh
        var phases = new List<DataFreshness>();
        foreach (var x in seen)
            if (phases.Count == 0 || phases[^1] != x.Fresh) phases.Add(x.Fresh);
        int a = phases.IndexOf(DataFreshness.Fresh);
        int b = phases.FindIndex(a + 1, p => p == DataFreshness.Lost);
        int c = phases.FindIndex(Math.Max(0, b) + 1, p => p == DataFreshness.Fresh);
        int d = phases.FindIndex(Math.Max(0, c) + 1, p => p == DataFreshness.Stale);
        int e = phases.FindIndex(Math.Max(0, d) + 1, p => p == DataFreshness.Fresh);
        Assert.True(a >= 0 && b > a && c > b && d > c && e > d, "phases: " + string.Join(" > ", phases));

        // Lost snapshots carry no race data; stale ones keep the last data but never claim to be fresh
        Assert.All(seen.Where(x => x.Fresh == DataFreshness.Lost), x => { Assert.False(x.Connected); Assert.Equal(0, x.Rel); });
        Assert.DoesNotContain(seen, x => x.State == ConnectionState.Reconnecting);
    }

    [Fact]
    public void Showcase_demo_is_flagged_as_demo()
    {
        TelemetrySnapshot? got = null;
        using var svc = new TelemetryService(new TelemetryConfig { Source = SourceChoice.Showcase });
        svc.SnapshotReady += s => Interlocked.CompareExchange(ref got, s, null);
        svc.Start();
        WaitFor(() => Volatile.Read(ref got) != null, 3, "a demo snapshot");
        Assert.True(got!.IsDemo);
        Assert.Equal(DataSourceKind.Demo, got.Source);
        Assert.Equal(1, got.Generation);
    }

    [Fact]
    public void Configure_with_equal_config_keeps_the_generation()
    {
        using var svc = new TelemetryService(Sim("a"));
        svc.Configure(Sim("a"));
        Assert.Equal(1, svc.Generation);
        svc.Configure(Sim("a") with { FuelMarginLaps = 2 }); // not a source change
        Assert.Equal(1, svc.Generation);
        svc.Configure(Sim("b"));
        Assert.Equal(2, svc.Generation);
    }

    /// <summary>
    /// What the app hands each overlay (OverlayFeed, also used by the visual harness): data that is no longer fresh
    /// never reaches the pedal trace and reaches Radar and the Track Map without cars, while the snapshot itself (the
    /// one Relative, Standings and Fuel show under the STALE badge) stays as it was.
    /// </summary>
    [Fact]
    public void Data_that_is_not_fresh_reaches_the_present_moment_widgets_without_cars()
    {
        var fresh = new TelemetrySnapshot { Freshness = DataFreshness.Fresh };
        fresh.Radar.Proximity = CarProximityState.CarLeft;
        fresh.Radar.NearestBehindMeters = 5f;
        fresh.Radar.Cars.Add(new RadarCar { CarIdx = 3 });
        fresh.TrackMapCars.Add(default);
        Assert.True(OverlayFeed.FeedsInputs(fresh));
        Assert.Same(fresh, OverlayFeed.ForRadar(fresh));
        Assert.Same(fresh, OverlayFeed.ForTrackMap(fresh));

        var held = fresh.ShallowCopy();
        held.IsHeld = true; // a paused playback re-sends its moment: the trace must not fill with copies
        Assert.False(OverlayFeed.FeedsInputs(held));

        foreach (var freshness in new[] { DataFreshness.Stale, DataFreshness.Lost })
        {
            var old = fresh.ShallowCopy();
            old.Freshness = freshness;
            Assert.False(OverlayFeed.FeedsInputs(old));
            var radar = OverlayFeed.ForRadar(old);
            Assert.Empty(radar.Radar.Cars);
            Assert.False(radar.Radar.HasActiveThreat);
            Assert.Empty(OverlayFeed.ForTrackMap(old).TrackMapCars);
            Assert.Single(old.Radar.Cars);
            Assert.Equal(CarProximityState.CarLeft, old.Radar.Proximity);
            Assert.Single(old.TrackMapCars);
        }
    }

    [Fact]
    public void Dispose_without_Start_is_safe()
    {
        var svc = new TelemetryService(Sim("a"));
        svc.Dispose();
        svc.Dispose();
        svc.Configure(Sim("b")); // after dispose: ignored, no throw
        svc.Start();             // after dispose: ignored
        Assert.False(svc.IsRunning);
    }
}
