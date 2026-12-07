using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Interop;
using System.Windows.Media;
using System.Xml.Linq;
using ApexHUD.Core.RaceControl;
using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.RaceControl.Extraction;
using ApexHUD.Core.RaceControl.History;
using ApexHUD.Core.RaceControl.Strategy;
using ApexHUD.Core.Settings;
using ApexHUD.Core.Telemetry;
using ApexHUD.Core.Telemetry.Simulation;
using ApexHUD.Core.Telemetry.TrackMap;
using ApexHUD.Core.Theme;
using ApexHUD.Tests.Compliance;
using ApexHUD.Tests.RaceControl.Extraction;
using ApexHUD.Tests.RaceControl.UI;
using ApexHUD.Windows.RaceControl;
using ApexHUD.Windows.RaceControl.Shell;
using ApexHUD.Windows.RaceControl.Views.Events;
using ApexHUD.Windows.RaceControl.Views.Overview;
using ApexHUD.Windows.RaceControl.Views.PitWall;
using ApexHUD.Windows.RaceControl.Views.Strategy;
using ApexHUD.Windows.RaceControl.Views.Teams;
using Xunit;

namespace ApexHUD.Tests.RaceControl.Integration;

/// <summary>
/// INT-01 / T-UI-02 (host): <see cref="RaceControlHost"/> over the real <see cref="TelemetryService"/> and the simulator
/// (05 §2, §7.5, §10, §13; 04 §10; AC-M-12, AC-M-13, AC-M-14, AC-M-17). The timer is replaced by explicit ticks; the
/// telemetry, history and strategy threads are the real ones. No window is ever shown: the window test lays the real
/// window out in a hidden presentation source (DL-024).
/// </summary>
/// <summary>
/// The host tests run alone, after the parallel collections (xUnit <c>DisableParallelization</c>): they drive the real
/// telemetry, history and strategy threads, and one of them builds the real Race Control window. WPF's
/// <c>Application.LoadComponent</c> is not safe while another test thread loads the same XAML part (INT-01 review:
/// <c>ArgumentOutOfRangeException</c> in <c>PackagePart.CleanUpRequestedStreamsList</c>), so these tests add no parallel
/// window creator.
/// </summary>
[CollectionDefinition("RaceControlHost", DisableParallelization = true)]
public sealed class RaceControlHostCollection
{
}

[Collection("RaceControlHost")]
public class HostLifecycleTests
{
    public HostLifecycleTests() => ApexHUD.Core.Diagnostics.Log.FilePath = null;

    // ------------------------------------------------------------------ harness

    /// <summary>The channel with a record of the shutdown order (05 §7.5).</summary>
    private sealed class RecordingChannel(TelemetryService? telemetryProbe = null) : IRaceEventChannel, IDisposable
    {
        private readonly RaceEventChannel _inner = new();
        private int _completed;
        public TelemetryService? Telemetry { get; set; } = telemetryProbe;
        public int CompleteCalls;
        public bool TelemetryRunningAtComplete;
        public int DrainsAfterComplete, FinalGapPollsAfterComplete;
        public bool LastFinalGapPollEmpty;
        public bool Disposed;

        public RaceEventChannel Inner => _inner;
        public bool TryWrite(in RaceEventDraft draft) => _inner.TryWrite(in draft);
        public void AccountDropped(int count, double fromSessionTime, double toSessionTime) => _inner.AccountDropped(count, fromSessionTime, toSessionTime);
        public void BeginGeneration(long sourceGeneration) => _inner.BeginGeneration(sourceGeneration);

        public void Complete()
        {
            Interlocked.Increment(ref CompleteCalls);
            TelemetryRunningAtComplete = Telemetry?.IsRunning ?? false;
            _inner.Complete();
            Volatile.Write(ref _completed, 1);
        }

        public int Drain(Span<RaceEventDraft> into)
        {
            if (Volatile.Read(ref _completed) != 0) Interlocked.Increment(ref DrainsAfterComplete);
            return _inner.Drain(into);
        }

        public bool TryTakeFinalGap(out AccumulatedGap gap)
        {
            bool taken = _inner.TryTakeFinalGap(out gap);
            if (Volatile.Read(ref _completed) != 0)
            {
                Interlocked.Increment(ref FinalGapPollsAfterComplete);
                LastFinalGapPollEmpty = !taken;
            }
            return taken;
        }

        public WaitHandle DataAvailable => _inner.DataAvailable;
        public ulong DroppedTotal => _inner.DroppedTotal;
        public RaceEventChannelState State => _inner.State;

        public void Dispose()
        {
            Disposed = true;
            _inner.Dispose();
        }
    }

    private sealed class Pipeline : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "ApexHUD.Tests", "int01-host-" + Guid.NewGuid().ToString("N"));
        private int _snapshots;

        public Pipeline(string scenario, Func<string, RaceSimulator>? simulators = null, RaceControlHostOptions? options = null, double speed = 0)
        {
            Directory.CreateDirectory(_dir);
            simulators ??= id => EnduranceScenarios.Get(id).Create();
            Channel = new RecordingChannel();
            Config = new TelemetryConfig { Source = SourceChoice.Scenario, ScenarioId = scenario };
            Telemetry = new TelemetryService(Config, new TelemetryServiceOptions
            {
                SourceFactory = cfg => new ScenarioSource(new ScenarioDefinition { Id = cfg.ScenarioId, Title = cfg.ScenarioId, Create = () => simulators(cfg.ScenarioId) })
                {
                    Unpaced = speed <= 0,
                    Speed = speed > 0 ? speed : 1,
                },
                RaceEvents = Channel,
                DisableTrackMap = true,
                RefuelRates = new RefuelRateStore(_dir),
            });
            Channel.Telemetry = Telemetry;
            Telemetry.SnapshotReady += _ => Interlocked.Increment(ref _snapshots);
            Host = new RaceControlHost(Telemetry, Channel, (options ?? new RaceControlHostOptions()) with
            {
                ManualTicks = true,
                OnFault = (what, ex) => { lock (Faults) Faults.Add(what + ": " + ex.Message); },
            });
            Host.FrameReady += _ => Interlocked.Increment(ref FramesRaised);
            Telemetry.Start();
        }

        public TelemetryConfig Config { get; }
        public RecordingChannel Channel { get; }
        public TelemetryService Telemetry { get; }
        public RaceControlHost Host { get; }
        public readonly List<string> Faults = new();
        public int FramesRaised;
        public int Snapshots => Volatile.Read(ref _snapshots);

        public string[] FaultList()
        {
            lock (Faults) return [.. Faults];
        }

        /// <summary>Waits for <paramref name="condition"/>, ticking the host like its timer would.</summary>
        public void WaitFor(Func<bool> condition, string what, double seconds = 30, bool tick = false)
        {
            var sw = Stopwatch.StartNew();
            while (true)
            {
                if (tick) Host.Tick();
                if (condition()) return;
                if (sw.Elapsed.TotalSeconds > seconds) throw new Xunit.Sdk.XunitException($"timed out after {seconds} s waiting for {what}");
                Thread.Sleep(10);
            }
        }

        /// <summary>Waits until the telemetry loop published <paramref name="count"/> more snapshots (its loop went round).</summary>
        public void WaitSnapshots(int count, string what)
        {
            int target = Snapshots + count;
            WaitFor(() => Snapshots >= target, what);
        }

        public void WaitTimeline() =>
            WaitFor(() => Host.History is { } h && h.Current.Timeline.TimelineId != Guid.Empty, "a timeline in the history");

        public void Dispose()
        {
            Telemetry.Dispose();
            Host.Dispose();
            try { Directory.Delete(_dir, true); } catch (IOException) { }
        }
    }

    private static TelemetryConfig Scenario(string id) => new() { Source = SourceChoice.Scenario, ScenarioId = id };

    // ------------------------------------------------------------------ collection and emission (04 §10, 05 §5)

    [Fact]
    public void Nothing_runs_before_the_first_open_then_emission_is_switched_on_with_with_and_the_generation_stays()
    {
        using var p = new Pipeline("SC-21");
        p.WaitSnapshots(30, "telemetry before any window");

        // Created after the telemetry, with no collection: no emission, no sample, nothing in the channel
        Assert.False(p.Host.IsCollecting);
        Assert.Null(p.Host.History);
        Assert.False(p.Telemetry.Config.EmitRaceEvents);
        Assert.Null(p.Telemetry.LiveSample);
        Assert.Equal(0u, p.Channel.State.LastExtractorSeq);
        Assert.False(p.Host.Commands.TryEnqueue(new SetOwnEntry(1)));
        long generation = p.Telemetry.Generation;

        p.Host.WindowOpened();
        Assert.True(p.Host.IsCollecting);
        Assert.True(p.Telemetry.Config.EmitRaceEvents);
        Assert.Equal(generation, p.Telemetry.Generation); // EmitRaceEvents is not part of the source key
        Assert.True(p.Host.HistoryEngine!.IsRunning);
        p.WaitTimeline();
        p.WaitFor(() => p.Telemetry.LiveSample != null, "the live sample slot");

        // A settings change of the app goes through the host: emission stays on, still the same generation
        p.Host.Configure(Scenario("SC-21") with { FuelMarginLaps = 2.5 });
        Assert.True(p.Telemetry.Config.EmitRaceEvents);
        Assert.Equal(2.5, p.Telemetry.Config.FuelMarginLaps);
        Assert.Equal(generation, p.Telemetry.Generation);

        // The open window gets frames from the composer
        p.Host.Tick();
        Assert.NotNull(p.Host.LatestFrame);
        Assert.Equal(1, Volatile.Read(ref p.FramesRaised));
        Assert.Equal(p.Host.History!.Current.Timeline.TimelineId, p.Host.LatestFrame!.History?.Timeline.TimelineId);

        // A second open does not start a second collection
        p.Host.WindowOpened();
        Assert.Equal(1, p.Host.SessionsStarted);
        Assert.Empty(p.FaultList());
    }

    // ------------------------------------------------------------------ strategy assumptions from the settings (DL-046)

    /// <summary>
    /// 07 §5.1, DL-046: the reserve m of the fuel-save alert is <c>AppSettings.FuelSafetyMarginLaps</c> — the same value
    /// FuelTracker gets — and the timed-race rule is <c>AppSettings.FuelTimedRaceExtraLap</c>; a change in the settings
    /// (App: <c>TelemetryConfig.FromSettings</c> → <see cref="RaceControlHost.Configure"/>) reaches the running strategy.
    /// <para>
    /// The alert part: the assumptions the host gave the strategy are run over the synthetic race of
    /// <c>StrategyEngineTests.Calc</c> (MATH-02, hand-computed there): own progress 50.5, planned stop mark 61.05 → D = 10.55,
    /// b = 3.1 l/lap, one stop left, 35 l in the tank. m = 0.5: s = 3.1 − 35/11.05 = −0.0674 → no alert; m = 1:
    /// s = 3.1 − 35/11.55 = 0.0697 l/lap → the alert, to the planned stop on lap 62.
    /// </para>
    /// </summary>
    [Fact]
    public void The_fuel_reserve_and_the_timed_race_rule_of_the_settings_reach_the_strategy_and_its_fuel_save_alert()
    {
        var baseline = StrategySettings.Default with { Debounce = TimeSpan.FromMilliseconds(40) };
        using var p = new Pipeline("SC-21", options: new RaceControlHostOptions { Strategy = baseline });
        // The same scenario as the pipeline: a settings change, not a source change
        var settings = new AppSettings { DemoMode = true, DemoSource = "Scenario", DemoScenario = "SC-21" };

        // Collection starts with the fuel settings of the telemetry it was created with (TelemetryConfig defaults: 1.0, no)
        p.Host.WindowOpened();
        long generation = p.Telemetry.Generation;
        var engine = p.Host.StrategyEngine!;
        Assert.Equal(1.0, engine.Settings.FuelMarginLaps);
        Assert.False(engine.Settings.TimedRaceExtraLap);

        settings.FuelSafetyMarginLaps = 0.5;
        settings.FuelTimedRaceExtraLap = false;
        p.Host.Configure(TelemetryConfig.FromSettings(settings));
        var withHalf = engine.Settings;
        Assert.Equal(0.5, withHalf.FuelMarginLaps);
        Assert.Equal(0.5, p.Telemetry.Config.FuelMarginLaps); // the same m as FuelTracker
        Assert.False(withHalf.TimedRaceExtraLap);
        Assert.Equal(TimeSpan.FromMilliseconds(40), withHalf.Debounce); // the rest of the assumptions stays

        settings.FuelSafetyMarginLaps = 1.0;
        p.Host.Configure(TelemetryConfig.FromSettings(settings));
        var withOne = engine.Settings;
        Assert.Equal(1.0, withOne.FuelMarginLaps);
        Assert.Equal(1.0, p.Telemetry.Config.FuelMarginLaps);

        settings.FuelSafetyMarginLaps = 2.5;
        settings.FuelTimedRaceExtraLap = true;
        p.Host.Configure(TelemetryConfig.FromSettings(settings));
        Assert.Equal(2.5, engine.Settings.FuelMarginLaps);
        Assert.True(engine.Settings.TimedRaceExtraLap);
        Assert.True(p.Telemetry.Config.FuelTimedRaceExtraLap);
        Assert.Equal(generation, p.Telemetry.Generation);
        Assert.Same(engine, p.Host.StrategyEngine); // the running strategy got it, no restart

        // The strategy keeps computing with the new assumptions
        int published = engine.SnapshotsPublished;
        p.WaitFor(() => engine.SnapshotsPublished > published, "a strategy pass after the settings change");
        Assert.Empty(p.FaultList());

        // A new collection takes the current settings too
        p.Host.WindowClosed();
        p.Host.Configure(Scenario("SC-22") with { FuelMarginLaps = 1.5 }); // another race: collection stops
        p.WaitFor(() => !p.Host.IsCollecting, "collection stopped", tick: true);
        p.Host.WindowOpened();
        Assert.Equal(1.5, p.Host.StrategyEngine!.Settings.FuelMarginLaps);
        Assert.False(p.Host.StrategyEngine.Settings.TimedRaceExtraLap);

        // The value of the setting decides the fuel-save alert
        Assert.DoesNotContain(FuelSaveAlerts(withHalf), a => a.Kind == AlertKind.FuelSaveNeeded);
        var save = Assert.Single(FuelSaveAlerts(withOne), a => a.Kind == AlertKind.FuelSaveNeeded);
        Assert.Equal(0.0697, save.Value, 4);
        Assert.Equal(62, save.Reference, 9);
    }

    /// <summary>One strategy pass with <paramref name="settings"/> over the MATH-02 synthetic race (35 l, one stop left).</summary>
    private static IReadOnlyList<StrategyAlert> FuelSaveAlerts(StrategySettings settings)
    {
        var live = ApexHUD.Tests.RaceControl.Strategy.StrategyEngineTests.Calc.Live() with
        {
            LapsRemaining = ValueCell.Known(30, ValueOrigin.Measured, Freshness.Fresh),
            OwnFuel = new OwnFuelSample
            {
                Available = true, Confidence = FuelConfidence.Good, PitStopsRemaining = 1, TankLiters = 85, BurnPerLap = 3.1,
                FuelLevelLiters = 35, RaceLapsRemaining = 29.5,
            },
        };
        var time = new ApexHUD.Tests.RaceControl.Storage.FakeTime();
        using var engine = new StrategyEngine(
            new ApexHUD.Tests.RaceControl.Strategy.FakeHistoryView(ApexHUD.Tests.RaceControl.Strategy.StrategyEngineTests.Calc.History()),
            new ApexHUD.Tests.RaceControl.Strategy.FakeLiveView { Current = live }, settings, time, logError: (_, _) => { });
        engine.Step();
        time.Advance(settings.Debounce);
        engine.Step();
        Assert.NotNull(engine.Current);
        return engine.Current!.Alerts;
    }

    [Fact]
    public void Closing_the_window_keeps_collecting_and_reopening_shows_the_same_history()
    {
        using var p = new Pipeline("SC-21");
        p.Host.WindowOpened();
        p.WaitTimeline();
        var engine = p.Host.HistoryEngine!;
        var timeline = engine.Current.Timeline.TimelineId;

        p.Host.Tick();
        int framesAtClose = Volatile.Read(ref p.FramesRaised);
        p.Host.WindowClosed();
        Assert.False(p.Host.IsWindowOpen);

        // The race goes on: the history keeps growing, the host keeps collecting, no frames while the window is closed
        long version = engine.Version;
        p.WaitFor(() => engine.Version > version + 20, "history growing with the window closed", tick: true);
        for (int i = 0; i < 5; i++) p.Host.Tick();
        Assert.True(p.Host.IsCollecting);
        Assert.True(p.Telemetry.Config.EmitRaceEvents);
        Assert.Equal(framesAtClose, Volatile.Read(ref p.FramesRaised));

        // Reopened: the same history (same engine, same timeline), no second collection
        p.Host.WindowOpened();
        Assert.Same(engine, p.Host.HistoryEngine);
        Assert.Equal(timeline, p.Host.History!.Current.Timeline.TimelineId);
        Assert.Equal(1, p.Host.SessionsStarted);
        Assert.Equal(0, p.Host.SessionsStopped);
        p.Host.Tick();
        Assert.Equal(timeline, p.Host.LatestFrame!.History?.Timeline.TimelineId);
    }

    /// <summary>The body of the method <paramref name="name"/> of <paramref name="f"/>, comments and string contents blanked.</summary>
    private static string MethodBody(SourceFile f, string name)
    {
        var decl = Regex.Matches(f.Structure, @"(?m)^[ \t]*(?:private|public|internal|protected)\b[^\n;={}]*\b" + name + @"\s*\(");
        Assert.True(decl.Count == 1, $"{f.RelativePath}: expected one declaration of {name}, found {decl.Count}");
        int open = f.Structure.IndexOf('{', decl[0].Index + decl[0].Length);
        int arrow = f.Structure.IndexOf("=>", decl[0].Index + decl[0].Length, StringComparison.Ordinal);
        Assert.True(open > 0 && (arrow < 0 || open < arrow), $"{f.RelativePath}: {name} is expected to have a block body");
        int depth = 0;
        for (int i = open; i < f.Structure.Length; i++)
        {
            if (f.Structure[i] == '{') depth++;
            else if (f.Structure[i] == '}' && --depth == 0) return f.Structure[open..(i + 1)];
        }
        throw new Xunit.Sdk.XunitException($"{f.RelativePath}: unbalanced body of {name}");
    }

    /// <summary>
    /// AC-M-13 / T-UI-02 (the App part; INT-01 «закрытие окна не завершает ApexHUD»): the window's own sources are covered
    /// by <c>WindowStyleTests.Window_sources_contain_no_forbidden_window_mechanisms</c>; this covers App. App.xaml keeps
    /// <c>ShutdownMode="OnExplicitShutdown"</c> (closing the last window never ends the app) and App.xaml.cs does not
    /// override it; the Race Control path of App.xaml.cs — open, the window factory with its <c>Closed</c> handler, the
    /// frame hand-off — and the host never call <c>Shutdown</c> / <c>CleanShutdown</c> / <c>Environment.Exit</c> and
    /// never make the window <c>MainWindow</c>. Checked on the code with comments and strings blanked. Mutation from the
    /// review: <c>Shutdown();</c> after <c>host.WindowClosed();</c> in the <c>Closed</c> handler fails this test.
    /// </summary>
    [Fact]
    public void Closing_the_window_cannot_end_ApexHUD_App_shuts_down_only_explicitly_and_the_Race_Control_path_never_ends_it()
    {
        var app = XDocument.Load(Path.Combine(SourceScanner.RepoRoot, "App.xaml"));
        Assert.Equal("OnExplicitShutdown", (string?)app.Root!.Attribute("ShutdownMode"));

        var code = SourceScanner.Source("App.xaml.cs");
        Assert.DoesNotMatch(@"\bShutdownMode\b", code.Structure); // App.xaml alone decides it

        string[] forbidden =
        [
            @"\bShutdown\s*\(", @"\bCleanShutdown\b", @"\bEnvironment\s*\.\s*(?:Exit|FailFast)\b", @"\bMainWindow\s*=(?!=)",
            @"\.\s*Kill\s*\(",
        ];
        var bodies = new Dictionary<string, string>();
        foreach (var name in new[] { "OpenRaceControl", "CreateRaceControlWindow", "OnRaceControlFrame", "ApplyRaceControlFrame" })
            bodies["App." + name] = MethodBody(code, name);
        bodies["RaceControlHost.cs"] = SourceScanner.Source("Core/RaceControl/RaceControlHost.cs").Structure;

        // The close path is where it is expected: the factory subscribes to Closed and tells the host
        Assert.Matches(@"\bwindow\s*\.\s*Closed\s*\+=", bodies["App.CreateRaceControlWindow"]);
        Assert.Matches(@"\bhost\s*\.\s*WindowClosed\s*\(\s*\)", bodies["App.CreateRaceControlWindow"]);

        var hits = (from b in bodies from p in forbidden where Regex.IsMatch(b.Value, p) select b.Key + ": " + p).ToList();
        Assert.True(hits.Count == 0, string.Join("; ", hits));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference Engine, WeakReference State, WeakReference Strategy) Weak(RaceControlHost host) =>
        (new WeakReference(host.HistoryEngine), new WeakReference(host.HistoryEngine!.Current), new WeakReference(host.StrategyEngine));

    private static void Collect()
    {
        for (int i = 0; i < 3; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
    }

    [Fact]
    public void A_source_change_with_the_window_closed_and_recording_Off_stops_collection_and_frees_the_history()
    {
        using var p = new Pipeline("SC-21");
        Assert.Equal(HistoryRecordingMode.Off, p.Host.HistoryRecording); // 04 §10 default
        p.Host.WindowOpened();
        p.WaitTimeline();
        p.Host.Tick();
        var weak = Weak(p.Host);
        p.Host.WindowClosed();
        p.Host.Tick();
        Assert.True(p.Host.IsCollecting); // the same race: nothing ended yet

        long generation = p.Telemetry.Generation;
        p.Host.Configure(Scenario("SC-22")); // another source: the race the window followed ended (05 §3.1)
        Assert.Equal(generation + 1, p.Telemetry.Generation);
        p.Host.Tick();

        Assert.False(p.Host.IsCollecting);
        Assert.Equal(1, p.Host.SessionsStopped);
        Assert.False(p.Telemetry.Config.EmitRaceEvents);
        Assert.Null(p.Host.History);
        Assert.Null(p.Host.LatestFrame);
        Assert.False(p.Host.Commands.TryEnqueue(new SetOwnEntry(1)));
        p.WaitFor(() => p.Telemetry.LiveSample == null, "the slot emptied");
        p.WaitSnapshots(30, "the telemetry going on without Race Control");

        // Memory freed: neither the engines nor the history state are reachable any more (their threads ended)
        Collect();
        Assert.False(weak.Engine.IsAlive, "history engine still reachable");
        Assert.False(weak.Strategy.IsAlive, "strategy engine still reachable");
        Assert.False(weak.State.IsAlive, "history state still reachable");

        // The overlays never stopped: the telemetry runs on
        Assert.True(p.Telemetry.IsRunning);

        // Opened again: a new collection on the new source, continuing the channel's numbering without a jump
        p.Host.WindowOpened();
        Assert.Equal(2, p.Host.SessionsStarted);
        Assert.True(p.Telemetry.Config.EmitRaceEvents);
        p.WaitTimeline();
        var d = p.Host.HistoryEngine!.Diagnostics;
        Assert.Equal(0, d.ExtractorSeqJumps);
        Assert.Equal(0, d.ExtractorSeqRegressions);
        Assert.Empty(p.FaultList());
    }

    [Fact]
    public void A_new_timeline_with_the_window_closed_stops_collection()
    {
        // Practice 30 s → qualifying 30 s → race (ScenarioLibrary "sessions" with short sessions), at 20× real time: every
        // new SessionNum is a new timeline (05 §3.1), so the race the window followed ends without a source change
        static RaceSimulator Short(string _)
        {
            var sim = ScenarioLibrary.Create("sessions").Create();
            sim.Sessions[0].DurationSec = 30;
            sim.Sessions[1].DurationSec = 30;
            return sim;
        }
        using var p = new Pipeline("sessions-short", Short, speed: 20);
        p.Host.WindowOpened();
        p.WaitTimeline();
        long generation = p.Telemetry.Generation;
        var followed = p.Host.History!.Current.Timeline.TimelineId;
        p.Host.WindowClosed();

        p.WaitFor(() => !p.Host.IsCollecting, "collection stopped at the next timeline", seconds: 60, tick: true);
        Assert.Equal(generation, p.Telemetry.Generation); // not a source change
        Assert.Equal(1, p.Host.SessionsStopped);
        Assert.False(p.Telemetry.Config.EmitRaceEvents);
        Assert.NotEqual(Guid.Empty, followed);
        Assert.Empty(p.FaultList());
    }

    [Fact]
    public void With_LiveRaces_collection_does_not_stop_at_the_end_of_the_race()
    {
        using var p = new Pipeline("SC-21");
        p.Host.HistoryRecording = HistoryRecordingMode.LiveRaces;
        p.Host.WindowOpened();
        p.WaitTimeline();
        p.Host.WindowClosed();
        p.Host.Configure(Scenario("SC-22"));
        p.WaitSnapshots(30, "frames of the new source");
        for (int i = 0; i < 5; i++) p.Host.Tick();
        Assert.True(p.Host.IsCollecting);
        Assert.True(p.Telemetry.Config.EmitRaceEvents);
        Assert.Equal(0, p.Host.SessionsStopped);
    }

    [Fact]
    public void Without_a_race_to_follow_closing_stops_and_frees_at_once()
    {
        // The window was open while no source delivered a race: closing leaves nothing to continue
        using var p = new Pipeline("SC-21");
        p.Telemetry.Dispose(); // no frames at all from now on
        p.Host.WindowOpened();
        p.Host.WindowClosed();
        p.Host.Tick();
        Assert.False(p.Host.IsCollecting);
        Assert.Equal(1, p.Host.SessionsStopped);
    }

    // ------------------------------------------------------------------ shutdown (05 §7.5)

    [Fact]
    public void Dispose_after_the_telemetry_completes_the_channel_and_the_history_reads_to_the_end_within_5_s()
    {
        var p = new Pipeline("SC-21");
        try
        {
            p.Host.WindowOpened();
            p.WaitTimeline();
            var engine = p.Host.HistoryEngine!;
            p.WaitFor(() => engine.Version > 50, "events applied");

            // App.CleanShutdown: telemetry first, then the host
            p.Telemetry.Dispose();
            Assert.False(p.Telemetry.IsRunning);
            var sw = Stopwatch.StartNew();
            p.Host.Dispose();
            sw.Stop();

            Assert.True(sw.Elapsed <= TimeSpan.FromSeconds(5), $"Dispose took {sw.Elapsed.TotalMilliseconds:0} ms (class A, wall clock)");
            Assert.True(p.Host.LastDisposeDuration <= TimeSpan.FromSeconds(5));
            Assert.Equal(1, p.Channel.CompleteCalls);
            Assert.False(p.Channel.TelemetryRunningAtComplete);  // 1. telemetry stopped
            Assert.True(p.Channel.State.IsCompleted);            // 2. channel completed
            Assert.True(p.Channel.DrainsAfterComplete >= 1);     // 3. the history drained after Complete…
            Assert.True(p.Channel.FinalGapPollsAfterComplete >= 1);
            Assert.True(p.Channel.LastFinalGapPollEmpty);        // …and took final gaps until there were none
            Assert.False(engine.IsRunning);                      // …and its thread finished
            Assert.Equal(0, p.Channel.State.Count);
            Assert.True(p.Channel.Disposed);                     // no thread uses the channel any more
            Assert.NotEqual(TimelineStatus.Incomplete, engine.Current.Timeline.Status); // within the flush budget
            Assert.Empty(p.FaultList());

            p.Host.Dispose(); // idempotent
            Assert.Equal(1, p.Channel.CompleteCalls);
        }
        finally
        {
            p.Dispose();
        }
    }

    [Fact]
    public void Dispose_without_any_collection_only_completes_the_channel()
    {
        var p = new Pipeline("SC-21");
        p.Telemetry.Dispose();
        p.Host.Dispose();
        Assert.Equal(1, p.Channel.CompleteCalls);
        Assert.True(p.Channel.Disposed);
        Assert.True(p.Host.LastDisposeDuration <= TimeSpan.FromSeconds(5));
        p.Dispose();
    }

    /// <summary>
    /// 05 §7.5 worst case (INT-01 review): a strategy pass that ignores its cancellation used to hold Dispose for the
    /// strategy's own 5 s join on top of the timer and history budgets. Now the strategy ends in parallel with the
    /// history's final pass and Dispose waits for it only for the rest of <see cref="RaceControlHostOptions.DisposeBudget"/>.
    /// Budget 1.5 s here (history 0.5 s); before the change this Dispose took ≥ 5 s. The 4 s bound leaves room for a
    /// loaded machine (class A, wall clock).
    /// </summary>
    [Fact]
    public void Dispose_stays_within_its_budget_when_a_strategy_pass_is_stuck()
    {
        var entered = new ManualResetEventSlim();
        var release = new ManualResetEventSlim(); // not disposed: the stuck thread may still be waking from it
        var options = new RaceControlHostOptions
        {
            DisposeBudget = TimeSpan.FromSeconds(1.5),
            HistoryDisposeBudget = TimeSpan.FromSeconds(0.5),
            StrategyCompute = (h, l, s, c) =>
            {
                entered.Set();
                release.Wait(TimeSpan.FromSeconds(30)); // a pass that does not look at its cancellation
                return StrategyCalculator.Compute(h, l, s, c);
            },
        };
        var p = new Pipeline("SC-21", options: options);
        try
        {
            p.Host.WindowOpened();
            p.WaitFor(() => entered.IsSet, "a strategy pass in progress");
            p.Telemetry.Dispose();
            var sw = Stopwatch.StartNew();
            p.Host.Dispose();
            sw.Stop();

            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(4), $"Dispose took {sw.Elapsed.TotalMilliseconds:0} ms (class A, wall clock)");
            Assert.True(p.Host.LastDisposeDuration < TimeSpan.FromSeconds(4));
            Assert.Equal(1, p.Channel.CompleteCalls);
            Assert.True(p.Channel.State.IsCompleted);
        }
        finally
        {
            release.Set();
            p.Dispose();
        }
    }

    // ------------------------------------------------------------------ faults (05 §13)

    [Fact]
    public void Faults_of_history_strategy_and_composer_are_isolated_and_the_telemetry_keeps_running()
    {
        int drafts = 0, strategyCalls = 0, composeCalls = 0;
        var options = new RaceControlHostOptions
        {
            HistoryRestartDelay = TimeSpan.FromMilliseconds(50),
            HistoryBeforeDraft = _ =>
            {
                if (Interlocked.Increment(ref drafts) == 10) throw new InvalidOperationException("injected history fault");
            },
            StrategyCompute = (h, l, s, c) =>
                Interlocked.Increment(ref strategyCalls) <= 2
                    ? throw new InvalidOperationException("injected strategy fault")
                    : StrategyCalculator.Compute(h, l, s, c),
            BeforeCompose = () =>
            {
                if (Interlocked.Increment(ref composeCalls) <= 2) throw new InvalidOperationException("injected compose fault");
            },
        };
        using var p = new Pipeline("SC-21", options: options);
        p.Host.WindowOpened();
        var engine = p.Host.HistoryEngine!;
        var strategy = p.Host.StrategyEngine!;

        // History: the fault is logged, the thread resumes, events keep being applied
        p.WaitFor(() => engine.Diagnostics.Restarts >= 1, "the history thread restarted after the fault");
        Assert.True(engine.Diagnostics.Faults >= 1);
        long version = engine.Version;
        p.WaitFor(() => engine.Version > version + 5, "history applying after the restart");

        // Strategy: two failed computations, then snapshots again
        p.WaitFor(() => strategy.ComputationsFailed >= 2 && strategy.SnapshotsPublished >= 1, "a strategy snapshot after the failures");

        // Composer: two failed compositions are skipped, then frames again
        for (int i = 0; i < 4; i++) p.Host.Tick();
        Assert.Equal(2, p.Host.ComposeFaults);
        Assert.NotNull(p.Host.LatestFrame);
        Assert.Equal(2, Volatile.Read(ref p.FramesRaised));

        // The telemetry (the overlays' only source) never saw any of it
        int before = p.Snapshots;
        p.WaitSnapshots(30, "snapshots after the faults");
        Assert.True(p.Snapshots > before);
        Assert.True(p.Telemetry.IsRunning);
        Assert.True(p.Host.IsCollecting);

        var faults = p.FaultList();
        Assert.Contains(faults, f => f.Contains("history", StringComparison.Ordinal) && f.Contains("injected history fault", StringComparison.Ordinal));
        Assert.Contains(faults, f => f.Contains("strategy", StringComparison.Ordinal) && f.Contains("injected strategy fault", StringComparison.Ordinal));
        Assert.Equal(2, faults.Count(f => f.Contains("injected compose fault", StringComparison.Ordinal)));
    }

    [Fact]
    public void A_throwing_frame_subscriber_does_not_stop_the_host()
    {
        using var p = new Pipeline("SC-21");
        p.Host.FrameReady += _ => throw new InvalidOperationException("injected subscriber fault");
        p.Host.WindowOpened();
        p.Host.Tick();
        p.Host.Tick();
        Assert.Equal(2, Volatile.Read(ref p.FramesRaised));
        Assert.Equal(0, p.Host.ComposeFaults);
        Assert.Equal(2, p.FaultList().Count(f => f.Contains("injected subscriber fault", StringComparison.Ordinal)));
    }

    // ------------------------------------------------------------------ «наша команда» (TEL-03, DL-041, DL-042)

    [Fact]
    public void OwnEntryId_is_assigned_automatically_from_PlayerCarIdx_and_the_camera_never_moves_it()
    {
        // SC-21: the player drives car 3; the camera is on car 5 from the first frame and then moves every 5 s
        using var p = new Pipeline("SC-21-camera-5", _ => ExtractionTests.Sc21CameraAwayFromTheStart(5));
        p.Host.WindowOpened();
        p.WaitFor(() => p.Host.History?.Current.OwnEntryId != null, "OwnEntryId assigned");

        var state = p.Host.History!.Current;
        int own = state.OwnEntryId!.Value;
        Assert.Equal(OwnEntrySource.Auto, state.OwnEntrySource);
        Assert.Equal(state.EntryIdByCarIdx[3], own);   // PlayerCarIdx = 3
        Assert.NotEqual(state.EntryIdByCarIdx[5], own); // not the car on the camera

        // The camera moves over other cars; our team stays
        var cameras = new HashSet<int>();
        p.WaitFor(() =>
        {
            var s = p.Telemetry.LiveSample;
            if (s == null) return false;
            Assert.Equal(3, s.PlayerCarIdx);
            cameras.Add(s.CameraCarIdx);
            Assert.Equal(own, p.Host.History!.Current.OwnEntryId);
            return cameras.Count(c => c != 3) >= 3;
        }, "the camera on three other cars");

        var after = p.Host.History!.Current;
        Assert.Equal(own, after.OwnEntryId);
        Assert.Equal(OwnEntrySource.Auto, after.OwnEntrySource);
        p.Host.Tick();
        Assert.Equal(own, TeamFocus.OwnOf(p.Host.LatestFrame!)); // the window's focus follows our team, not the camera
    }

    // ------------------------------------------------------------------ the real window (T-UI-02, UI-04, DL-043)

    private const int WsPopup = unchecked((int)0x80000000); // WS_POPUP without WS_VISIBLE: never shown

    private static IReadOnlyList<T> Find<T>(DependencyObject root) where T : DependencyObject
    {
        var list = new List<T>();
        Walk(root);
        return list;

        void Walk(DependencyObject d)
        {
            if (d is T t && (d is not UIElement u || u.IsVisible)) list.Add(t);
            int n = VisualTreeHelper.GetChildrenCount(d);
            for (int i = 0; i < n; i++) Walk(VisualTreeHelper.GetChild(d, i));
        }
    }

    private static void Settle(FrameworkElement host)
    {
        for (int i = 0; i < 10; i++)
        {
            ApexHUD.Core.Diagnostics.RaceControlCapture.PumpUi();
            host.UpdateLayout();
            Thread.Sleep(5);
        }
    }

    [Fact]
    public void The_real_window_from_the_host_shows_S01_S03_S05_in_the_Strategist_and_S10_in_Engineer_and_PitWall()
    {
        using var p = new Pipeline("SC-21");
        p.Host.WindowOpened();
        p.WaitFor(() => p.Host.LatestFrame is { Rows.Length: > 0, Summary.OwnEntryId: not null }, "a frame with rows and our team", tick: true);
        string maps = Path.Combine(Path.GetTempPath(), "ApexHUD.Tests", "int01-maps-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(maps);
        var settings = new RaceControlSettings();
        try
        {
            Sta.Run(() =>
            {
                var monitor = new MonitorInfo("TEST-1", new Rect(0, 0, 1920, 1080), new Rect(0, 0, 1920, 1040), true, 1920, 1080);
                var window = RaceControlWindowFactory.Create(p.Host, settings, new TrackMapStore(maps), _ => [monitor], () => TimeSpan.FromHours(1));
                new WindowInteropHelper(window).EnsureHandle(); // an HWND, never shown
                HwndSource? source = null;
                try
                {
                    // A normal window: not on top, no owner, in the task bar (C-06, 10 §7)
                    Assert.False(window.Topmost);
                    Assert.Null(window.Owner);
                    Assert.True(window.ShowInTaskbar);
                    Assert.Equal(WorkspaceId.Strategist, window.Shell.ActiveWorkspace); // 04 §10 default

                    // Laid out in a hidden presentation source at 1920 × 1001 DIP (maximized, 10 §2.4)
                    var root = window.ShellRoot;
                    window.Content = null;
                    var host = new Border
                    {
                        Width = 1920,
                        Height = 1001,
                        Background = window.Background,
                        Child = root,
                        Resources = window.Resources,
                    };
                    host.SetValue(TextElement.FontFamilyProperty, window.FontFamily);
                    host.SetValue(TextElement.ForegroundProperty, window.Foreground);
                    host.SetResourceReference(TextElement.FontSizeProperty, LabWorkspace.SizeKeys.TextFontSize);
                    var canvas = new Canvas();
                    canvas.Children.Add(host);
                    source = new HwndSource(new HwndSourceParameters("ApexHUD INT-01 test") { WindowStyle = WsPopup, PositionX = -32000, PositionY = -32000, Width = 1, Height = 1 })
                    {
                        RootVisual = canvas,
                    };
                    Settle(host);

                    // Strategist: S-01 in the strip, S-03 and S-05 in their slots; S-10 is not in this workspace
                    Assert.Single(Find<RaceOverviewView>(host));
                    Assert.Single(Find<StrategySummaryView>(host));
                    Assert.Single(Find<TeamCardView>(host));
                    Assert.Empty(Find<RaceEventsView>(host));
                    Assert.True(window.Shell.IsSectionVisible(SectionId.RaceOverview));
                    Assert.True(window.Shell.IsSectionVisible(SectionId.Strategy));
                    Assert.True(window.Shell.IsSectionVisible(SectionId.Teams));
                    Assert.False(window.Shell.IsSectionVisible(SectionId.RaceEvents));

                    // Engineer: S-10 in "engineer.alerts"
                    window.Shell.SwitchWorkspace(WorkspaceId.Engineer);
                    Settle(host);
                    Assert.Single(Find<RaceEventsView>(host));
                    Assert.Single(Find<RaceOverviewView>(host)); // the strip is in every workspace

                    // Pit Wall: S-10 in "pitwall.history", the Pit Wall views registered with the host's commands
                    window.Shell.SwitchWorkspace(WorkspaceId.PitWall);
                    Settle(host);
                    Assert.Single(Find<RaceEventsView>(host));
                    Assert.NotEmpty(Find<PitWallView>(host));
                    Assert.NotNull(window.UndoTarget);

                    // The frames of the host reach the window
                    window.ApplyFrame(p.Host.LatestFrame!);
                    Assert.Same(p.Host.LatestFrame, window.Shell.Frame);
                    Assert.False(window.IsVisible);
                }
                finally
                {
                    window.Close(); // saves placement and shell state into the settings
                    source?.Dispose();
                }
            });

            Assert.Equal("PitWall", settings.Workspace);
            Assert.NotNull(settings.Window);
            Assert.True(p.Host.IsCollecting); // closing the window closed only the window
        }
        finally
        {
            try { Directory.Delete(maps, true); } catch (IOException) { }
        }
    }
}
