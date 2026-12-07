using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ApexHUD.Core.RaceControl.Composition;
using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.RaceControl.Extraction;
using ApexHUD.Core.RaceControl.History;
using ApexHUD.Core.Telemetry;
using ApexHUD.Core.Telemetry.Simulation;
using ApexHUD.Core.Telemetry.TrackMap;
using ApexHUD.Core.Theme;
using ApexHUD.Windows.RaceControl;
using ApexHUD.Windows.RaceControl.Controls;
using ApexHUD.Windows.RaceControl.Controls.Charts;
using ApexHUD.Windows.RaceControl.Shell;
using ApexHUD.Windows.RaceControl.Views.LiveTiming;
using ApexHUD.Windows.RaceControl.Views.Pace;
using ApexHUD.Windows.RaceControl.Views.PitWall;
using ApexHUD.Windows.RaceControl.Views.Stints;
using ApexHUD.Windows.RaceControl.Views.TrackMap;

namespace ApexHUD.Core.Diagnostics;

/// <summary>
/// QA-13 (DL-033, 12 §8, 01 §3.4): <c>ApexHUD.exe --capture-scenarios &lt;dir&gt; --racecontrol-sections</c> draws the real
/// WPF sections of UI-02 (Live Timing), UI-03 (Pit Wall) and VIZ-01 (stints, pace, map) on simulator data and saves PNG
/// for the user's review, with a list of scenes and automatic layout checks (<c>rc-sections-check.txt</c>).
/// <list type="bullet">
/// <item>Data: only the phase 3 simulator (<see cref="EnduranceScenarios"/>, <see cref="ScenarioLibrary"/>), frame by frame
/// through the production pipeline — <see cref="SnapshotBuilder"/> with <see cref="BuildOptions.EmitRaceEvents"/>, the
/// <see cref="RaceEventChannel"/>, the <see cref="HistoryEngine"/> and the INT-02 <see cref="RaceControlComposer"/>
/// (<see cref="RaceControlPipeline"/>). Views get the composed frame through <see cref="RaceControlWindow.ApplyFrame"/>;
/// nothing in a view is set by hand. Time is the simulator's session time; the UI clocks of the views are fixed.</item>
/// <item>Sections are registered in a <see cref="RaceControlWindow"/> with the API the host gives (INT-01):
/// <see cref="RaceControlWindow.SetSectionView"/>, <see cref="PitWallView.Register"/>, <see cref="RaceChartViews.Register"/>.
/// The host wiring itself (RaceControlHost) stays INT-01.</item>
/// <item>The window is never shown (DL-024): its root element is laid out at the exact size in DIP of the scene inside a
/// hidden, never shown <see cref="HwndSource"/> (WPF needs a presentation source for Loaded and IsVisible) and rendered by
/// <see cref="RenderTargetBitmap"/> at the DPI of the scale; Windows does not cap that size to the developer's screen.
/// 150 % is drawn as 2/3 of the pixel size in DIP at 144 dpi — no system DPI change, no new system call
/// (<see cref="CaptureSize"/>); layout rounding stays at the process DPI, which the check file states.</item>
/// <item>Nothing of the user's is read or written: no settings, no journal (the history keeps memory only), the track map
/// fixture of the phase 2 harness (<see cref="ScenarioScreenshots.FixtureOutline"/>) goes to a temporary folder that is
/// deleted, the log file is off.</item>
/// <item>Refuses to start when the iRacing simulator runs (<see cref="FindSimulatorProcesses"/>): exit code
/// <see cref="RefusedExitCode"/>, nothing drawn.</item>
/// </list>
/// Automatic checks are signs, not acceptance: whether the images look right is decided by the user (AGENTS.md §5).
/// </summary>
public static class RaceControlCapture
{
    /// <summary>The key next to <c>--capture-scenarios &lt;dir&gt;</c> (read from <see cref="Environment.GetCommandLineArgs"/>).</summary>
    public const string SectionsFlag = "--racecontrol-sections";

    /// <summary>Exit code when the simulator runs and nothing was drawn.</summary>
    public const int RefusedExitCode = 2;

    /// <summary>Name of the list of scenes and checks written next to the images.</summary>
    public const string CheckFileName = "rc-sections-check.txt";

    /// <summary>
    /// Processes of the iRacing simulator and its UI. <c>iRacingService64</c> is a background service, not the simulator,
    /// and does not block the harness.
    /// </summary>
    public static IReadOnlyList<string> SimulatorProcessNames { get; } = ["iRacingSim64DX11", "iRacingSim64", "iRacingUI"];

    /// <summary>Whether <paramref name="args"/> ask for the Race Control sections (case-insensitive, any position).</summary>
    public static bool IsRequested(IEnumerable<string>? args) =>
        args != null && args.Any(a => string.Equals(a, SectionsFlag, StringComparison.OrdinalIgnoreCase));

    /// <summary>Running simulator processes of <see cref="SimulatorProcessNames"/>; <paramref name="isRunning"/> for tests.</summary>
    public static IReadOnlyList<string> FindSimulatorProcesses(Func<string, bool>? isRunning = null)
    {
        isRunning ??= ProcessIsRunning;
        return SimulatorProcessNames.Where(isRunning).ToList();
    }

    private static bool ProcessIsRunning(string name)
    {
        var found = Process.GetProcessesByName(name);
        try { return found.Length > 0; }
        finally { foreach (var p in found) p.Dispose(); }
    }

    /// <summary>
    /// Draws every scene of <see cref="Scenes"/> into <paramref name="outputDir"/> and writes <see cref="CheckFileName"/>.
    /// Returns 0 when every check passed, 1 when one failed, <see cref="RefusedExitCode"/> when the simulator runs.
    /// Must be called on an STA thread with a dispatcher (the app's UI thread or a test's).
    /// </summary>
    /// <param name="only">Names (prefixes) of the scenes to draw; null = all. For tests and partial runs.</param>
    /// <param name="isRunning">Process probe for tests; the real process list by default.</param>
    public static int CaptureSections(string outputDir, IReadOnlyCollection<string>? only = null, Func<string, bool>? isRunning = null)
    {
        var running = FindSimulatorProcesses(isRunning);
        if (running.Count > 0)
        {
            // Refusal: nothing is drawn and nothing is written (the harness opens WPF and costs CPU, 12 §8)
            Console.Error.WriteLine("ApexHUD: Race Control capture refused — the iRacing simulator is running (" + string.Join(", ", running) + ").");
            return RefusedExitCode;
        }

        Directory.CreateDirectory(outputDir);
        Log.FilePath = null; // the harness never writes the user's log
        var report = new CaptureReport();
        report.Line("Race Control sections (QA-13): scenes, automatic checks — signs, not acceptance; the images are judged by the user.");
        report.Line("Data: phase 3 simulator → SnapshotBuilder (EmitRaceEvents) → RaceEventChannel → HistoryEngine → RaceControlComposer (INT-02) → RaceControlWindow.ApplyFrame.");
        report.Line(string.Create(CultureInfo.InvariantCulture,
            $"Machine: {Environment.ProcessorCount} logical CPUs, {System.Runtime.InteropServices.RuntimeInformation.OSDescription}, {System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription}"));
        report.Line("");

        string mapDir = Path.Combine(Path.GetTempPath(), "ApexHUD.VisualTest", $"rc-trackmaps-{Environment.ProcessId}");
        try
        {
            var maps = new TrackMapStore(mapDir);
            var ctx = new CaptureContext(outputDir, maps, report, only);
            foreach (var group in Scenes.All)
            {
                // One failing simulator run does not take the other scenes with it
                try { group(ctx); }
                catch (Exception ex)
                {
                    report.Check(false, "capture of " + group.Method.Name, ex.GetType().Name + ": " + ex.Message + " @ "
                        + string.Join(" ← ", (ex.StackTrace ?? "").Split('\n').Take(3).Select(l => l.Trim())));
                    report.Line("");
                }
            }
        }
        catch (Exception ex)
        {
            report.Check(false, "capture", ex.GetType().Name + ": " + ex.Message);
        }
        finally
        {
            try { Directory.Delete(mapDir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        report.Line("");
        report.Line(report.Summary());
        File.WriteAllLines(Path.Combine(outputDir, CheckFileName), report.Lines);
        return report.Failed ? 1 : 0;
    }

    /// <summary>Pumps the dispatcher of the calling thread once (Background priority).</summary>
    internal static void PumpUi()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background,
            new DispatcherOperationCallback(_ => { frame.Continue = false; return null; }), null);
        Dispatcher.PushFrame(frame);
    }
}

/// <summary>
/// Pixel size of a scene and its Windows scale (12 §8). The window is laid out in DIP = pixels × 100 / scale and drawn at
/// 96 × scale / 100 dpi, so 3840 × 2160 at 150 % is 2560 × 1440 DIP drawn at 144 dpi into 3840 × 2160 pixels.
/// </summary>
public readonly record struct CaptureSize(int PixelWidth, int PixelHeight, int ScalePercent = 100)
{
    public double DipWidth => PixelWidth * 100.0 / ScalePercent;
    public double DipHeight => PixelHeight * 100.0 / ScalePercent;
    public double Dpi => 96.0 * ScalePercent / 100.0;
    public Size Dip => new(DipWidth, DipHeight);

    public string Label => ScalePercent == 100
        ? string.Create(CultureInfo.InvariantCulture, $"{PixelWidth}x{PixelHeight}")
        : string.Create(CultureInfo.InvariantCulture, $"{PixelWidth}x{PixelHeight}@{ScalePercent}");

    public override string ToString() => string.Create(CultureInfo.InvariantCulture,
        $"{PixelWidth}×{PixelHeight} px at {ScalePercent} % ({DipWidth:0.#}×{DipHeight:0.#} DIP, {Dpi:0.#} dpi)");
}

/// <summary>Scene list and check log of one harness run.</summary>
internal sealed class CaptureReport
{
    public List<string> Lines { get; } = new();
    public int Passed { get; private set; }
    public int FailedCount { get; private set; }
    public int Warnings { get; private set; }
    public int NotRun { get; private set; }
    public bool Failed => FailedCount > 0;

    public void Line(string s) => Lines.Add(s);

    public bool Check(bool ok, string what, string observed)
    {
        Lines.Add((ok ? "  OK       " : "  FAIL     ") + what + " — " + observed);
        if (ok) Passed++;
        else FailedCount++;
        return ok;
    }

    public void Warn(string what, string observed)
    {
        Lines.Add("  WARN     " + what + " — " + observed);
        Warnings++;
    }

    public void NotRunScene(string scene, string reason)
    {
        Lines.Add("SCENE " + scene);
        Lines.Add("  NOT RUN  " + reason);
        NotRun++;
    }

    public string Summary() => string.Create(CultureInfo.InvariantCulture,
        $"Checks: {Passed} OK, {FailedCount} FAIL, {Warnings} WARN; scenes NOT RUN: {NotRun}.");
}

/// <summary>What the scene groups share: output folder, map store, report, scene filter.</summary>
internal sealed class CaptureContext(string outputDir, TrackMapStore maps, CaptureReport report, IReadOnlyCollection<string>? only)
{
    public string OutputDir { get; } = outputDir;
    public TrackMapStore Maps { get; } = maps;
    public CaptureReport Report { get; } = report;

    /// <summary>The UI clock of the views (freeze, ▲▼, focus holds, toasts): fixed, so the images do not depend on when the harness ran.</summary>
    public static readonly DateTimeOffset FixedWallClock = new(2026, 6, 13, 14, 0, 0, TimeSpan.Zero);

    public bool Wants(string scene) => only == null || only.Any(o => scene.StartsWith(o, StringComparison.Ordinal));

    /// <summary>Whether a scene of a group (name prefixes) is wanted: the filter names a scene of it, or the whole group.</summary>
    public bool WantsAny(params string[] prefixes) =>
        only == null || only.Any(o => prefixes.Any(p => o.StartsWith(p, StringComparison.Ordinal) || p.StartsWith(o, StringComparison.Ordinal)));

    /// <summary>Writes the fixture outline for the track of <paramref name="frame"/> (once per track) so S-09 can load it.</summary>
    public void EnsureTrackMap(RaceControlPipeline pipeline, RaceControlFrame frame)
    {
        if (frame.History?.Session is not { } s || s.Start.TrackId <= 0) return;
        string config = s.Names?.TrackConfig ?? "";
        double length = pipeline.Sim.TrackLengthKm * 1000.0;
        if (Maps.Load(s.Start.TrackId, config).Status == TrackMapLoadStatus.Loaded) return;
        var quality = new TrackMapQuality { LapsUsed = 1, LapLengthMeters = length };
        if (!TrackMapData.TryCreate(s.Start.TrackId, config, length, ScenarioScreenshots.FixtureOutline(length), quality,
                FixedWallClock.UtcDateTime, FixedWallClock.UtcDateTime, out var map, out string err) || !Maps.TrySave(map!, out err))
            throw new InvalidOperationException("track map fixture rejected: " + err);
    }
}

/// <summary>A clock that never moves (the views' UI clock in the harness).</summary>
internal sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => now;
    public override long GetTimestamp() => 0;
    public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
}

/// <summary>
/// The phase 3 data path of the harness, deterministic and on the caller's thread: simulator frames at 60 Hz →
/// <see cref="SnapshotBuilder.Build"/> with <see cref="BuildOptions.EmitRaceEvents"/> (default heavy interval of the app)
/// → drafts and gaps into the <see cref="RaceEventChannel"/> with the service's stamp (the static parts of
/// <see cref="TelemetryService"/>: <c>WriteFrameEvents</c>, <c>CreateGapDraft</c>) → <see cref="HistoryEngine"/>
/// processed synchronously (its thread is never started) → <see cref="RaceControlComposer"/>. What the service does on an
/// outage is mirrored: a frozen source turns the live sample Stale after <see cref="StaleAfterSeconds"/>, an exited one
/// Lost; the first frame after it closes the gap (SourceStale, or Reconnect with a new connection id).
/// No strategy engine (INT-01 wires it): strategy columns stay «—».
/// </summary>
internal sealed class RaceControlPipeline : IDisposable
{
    /// <summary>As <see cref="TelemetryServiceOptions.StaleAfterSeconds"/> (default), measured in simulator time.</summary>
    public const double StaleAfterSeconds = 0.5;

    private const long Generation = 1;
    private readonly SnapshotBuilder _builder = new();
    private readonly BuildOptions _opt = new() { EmitRaceEvents = true };
    private readonly RaceEventChannel _channel = new();
    private readonly RaceControlComposer _composer = new();
    private long _frames;
    private int _connection = 1;
    private LiveRaceSample? _sample, _lastBuilderSample;
    private double _lastTx = double.NaN;
    private int _lastTxSessionNum, _lastTxConnection = 1;
    private bool _outageStale, _outageLost, _exited;
    private double _frozenSince = double.NaN;

    public RaceControlPipeline(string scenarioId)
    {
        var def = scenarioId.StartsWith("SC-", StringComparison.Ordinal) ? EnduranceScenarios.Get(scenarioId) : ScenarioLibrary.Create(scenarioId);
        ScenarioId = scenarioId;
        Sim = def.Create();
        History = new HistoryEngine(_channel, new HistoryEngineOptions { OnFault = (m, ex) => Faults.Add(m + ": " + ex.Message) });
        _channel.BeginGeneration(Generation);
    }

    public string ScenarioId { get; }
    public RaceSimulator Sim { get; }
    public HistoryEngine History { get; }
    public List<string> Faults { get; } = new();
    public double SimSeconds => _frames / RaceSimulator.Hz;
    public long Frames => _frames;
    public LiveRaceSample? Sample => _sample;
    public ulong ChannelDropped => _channel.DroppedTotal;

    /// <summary>
    /// Runs to <paramref name="seconds"/> of simulator time, or until <paramref name="until"/> holds for a frame composed
    /// every <paramref name="checkEverySeconds"/>. True when the end was reached or the condition met.
    /// </summary>
    public bool RunTo(double seconds, Func<RaceControlFrame, bool>? until = null, double checkEverySeconds = 1)
    {
        long end = (long)Math.Round(seconds * RaceSimulator.Hz);
        long every = Math.Max(1, (long)Math.Round(checkEverySeconds * RaceSimulator.Hz));
        while (_frames < end)
        {
            Step();
            if (_frames % 15 == 0 || _channel.Count > _channel.Capacity / 4) Drain();
            if (until != null && _frames % every == 0)
            {
                Drain();
                if (until(Compose())) return true;
            }
        }
        Drain();
        return until == null;
    }

    /// <summary>Applies everything waiting in the channel and in the command queue.</summary>
    public void Drain()
    {
        for (int guard = 0; guard < 100_000 && History.ProcessAvailable(); guard++) { }
        if (PickOwnEntry && OwnPickedAt is null) TryPickOwnEntry();
    }

    /// <summary>
    /// Picks «наша команда» the way the user does in the window (command <see cref="SetOwnEntry"/>, 05 §3.2) as soon as
    /// the simulator's player car has an entry: nothing emits the automatic <c>OwnEntryAssigned{Auto}</c> yet, and the
    /// default stint lanes, Pit Wall «мы» and the own-row highlight need it.
    /// </summary>
    public bool PickOwnEntry { get; init; } = true;

    /// <summary>Simulator time at which the own entry was picked; null while it is not.</summary>
    public double? OwnPickedAt { get; private set; }

    private void TryPickOwnEntry()
    {
        var h = History.Current;
        if (h == null) return;
        if (h.OwnEntryId is not null) { OwnPickedAt = SimSeconds; return; }
        foreach (var e in h.Entries)
        {
            if (e == null || e.Identity.CarIdx != Sim.PlayerIdx || e.Identity.IsSpectator || e.Identity.IsPaceCar) continue;
            if (!History.TryEnqueue(new SetOwnEntry(e.EntryId))) return;
            for (int guard = 0; guard < 100_000 && History.ProcessAvailable(); guard++) { }
            if (History.Current?.OwnEntryId == e.EntryId) OwnPickedAt = SimSeconds;
            return;
        }
    }

    public RaceControlFrame Compose() => _composer.Compose(_sample, History.Current, null, History.Version);

    private RaceEventSource Stamp => new(Generation, _connection, 0, HistorySpace.Simulation, ReplayMode.NotReplay);

    private void Step()
    {
        Sim.Step();
        _frames++;
        if (Sim.IsSimExited)
        {
            if (!_exited)
            {
                // TelemetryService on Disconnected: the builder forgets the connection, the slot goes Lost
                _exited = true;
                _builder.ResetConnection();
                MarkOutage(lost: true);
            }
            return;
        }
        if (_exited)
        {
            _exited = false;
            _connection++; // TryConnect succeeded: a new connection id
        }
        if (Sim.IsFrozen)
        {
            if (double.IsNaN(_frozenSince)) _frozenSince = SimSeconds;
            if (SimSeconds - _frozenSince >= StaleAfterSeconds && !_outageStale) MarkOutage(lost: false);
            return;
        }
        _frozenSince = double.NaN;

        _builder.UpdateSessionInfo(Sim.SessionInfoVersion, () => Sim.Yaml);
        _builder.EventSource = Stamp;
        var built = _builder.Build(Sim.Frame, _opt);
        if (built == null) return;
        Transfer(built.SessionTimeSeconds);
    }

    /// <summary>As <c>TelemetryService.TransferFrame</c>: the gap this frame closes, the frame's drafts, then the slot.</summary>
    private void Transfer(double sessionTime)
    {
        var stamp = Stamp;
        int sessionNum = Sim.Frame.ReadInt("SessionNum");
        if (!double.IsNaN(_lastTx) && TryGapReason(out var reason))
        {
            double to = sessionNum == _lastTxSessionNum && sessionTime >= _lastTx ? sessionTime : double.NaN;
            var gap = TelemetryService.CreateGapDraft(reason, _lastTx, to, _lastTxSessionNum, in stamp);
            _channel.TryWrite(in gap);
        }
        _outageStale = _outageLost = false;
        TelemetryService.WriteFrameEvents(_channel, _builder.Events, in stamp);
        if (double.IsFinite(sessionTime)) _lastTx = sessionTime;
        _lastTxSessionNum = sessionNum;
        _lastTxConnection = _connection;

        var s = _builder.LiveSample;
        if (ReferenceEquals(s, _lastBuilderSample)) return;
        _lastBuilderSample = s;
        _sample = s;
    }

    private bool TryGapReason(out GapReason reason)
    {
        if (_lastTxConnection != _connection) reason = GapReason.Reconnect;
        else if (_outageLost) reason = GapReason.SourceLost;
        else if (_outageStale) reason = GapReason.SourceStale;
        else
        {
            reason = default;
            return false;
        }
        return true;
    }

    /// <summary>As <c>TelemetryService.MarkOutage</c>: remembered for the gap; the slot degrades to Stale or Lost.</summary>
    private void MarkOutage(bool lost)
    {
        if (lost) _outageLost = true;
        else _outageStale = true;
        var f = lost ? Freshness.Lost : Freshness.Stale;
        if (_sample != null && _sample.Freshness < f) _sample = _sample with { Freshness = f };
    }

    public void Dispose()
    {
        History.Dispose();
        _channel.Dispose();
    }
}

/// <summary>
/// One Race Control window for one scene, never shown (DL-024). The window is built with the shell of the scene and its
/// sections are registered with the host's API; then its root is moved into a container of the scene's size in DIP
/// inside a hidden <see cref="HwndSource"/> (never made visible), so the views load, become visible to WPF and apply frames
/// as in the app, while the size is the scene's and not the screen's.
/// </summary>
internal sealed class CaptureStage : IDisposable
{
    private const int WsPopup = unchecked((int)0x80000000); // WS_POPUP without WS_VISIBLE: the HWND is never shown

    private readonly CaptureSize _size;
    private HwndSource? _source;
    private Border? _host;

    public CaptureStage(CaptureSize size, DensityMode density, WorkspaceId workspace, IRaceCommandSink sink, TrackMapStore maps)
    {
        _size = size;
        var monitor = new MonitorInfo("CAPTURE", new Rect(0, 0, size.DipWidth, size.DipHeight), new Rect(0, 0, size.DipWidth, size.DipHeight),
            true, size.PixelWidth, size.PixelHeight);
        Shell = new ShellViewModel(workspace, density);
        Window = new RaceControlWindow(Shell, () => null, null, _ => [monitor]);
        PitWall = new PitWallViewModel(sink, new FixedTimeProvider(CaptureContext.FixedWallClock), zone: TimeZoneInfo.Utc);
        var uiClock = TimeSpan.FromHours(1);

        // The registration INT-01 will do in RaceControlHost (05 §12): the same three calls
        Window.SetSectionView(SectionId.LiveTiming, () => new LiveTimingView(Window.Shell, sink, clock: () => uiClock));
        PitWallView.Register(Window, PitWall);
        Charts = RaceChartViews.Register(Window, maps);
    }

    public RaceControlWindow Window { get; }
    public ShellViewModel Shell { get; }
    public PitWallViewModel PitWall { get; }
    public ChartWorkspace Charts { get; }

    /// <summary>The container laid out at the scene size (the "window client area" of the image).</summary>
    public FrameworkElement Host => _host ?? throw new InvalidOperationException("not attached");

    /// <summary>The HWND of the hidden presentation source (for the "never shown" check).</summary>
    public IntPtr SourceHandle => _source?.Handle ?? IntPtr.Zero;

    /// <summary>
    /// Applies <paramref name="frame"/> (null — the window without a race) before the views load, so the 1 Hz charts build
    /// from it on their first pass, then lays the window out and lets the views apply it.
    /// </summary>
    public void Attach(RaceControlFrame? frame)
    {
        if (_source != null) throw new InvalidOperationException("already attached");
        if (frame != null) Window.ApplyFrame(frame);

        var root = Window.ShellRoot;
        Window.Content = null;
        var host = new Border
        {
            Width = _size.DipWidth,
            Height = _size.DipHeight,
            Background = Window.Background,
            UseLayoutRounding = true,
            SnapsToDevicePixels = true,
            Child = root,
            // The window's resources (styles, density sizes) and inherited text properties, as inside the window
            Resources = Window.Resources,
        };
        TextOptions.SetTextFormattingMode(host, TextOptions.GetTextFormattingMode(Window));
        host.SetValue(TextElement.FontFamilyProperty, Window.FontFamily);
        host.SetValue(TextElement.ForegroundProperty, Window.Foreground);
        host.SetResourceReference(TextElement.FontSizeProperty, LabWorkspace.SizeKeys.TextFontSize);
        var canvas = new Canvas();
        canvas.Children.Add(host);
        _host = host;

        var p = new HwndSourceParameters("ApexHUD Race Control capture")
        {
            WindowStyle = WsPopup,
            PositionX = -32000,
            PositionY = -32000,
            Width = 1,
            Height = 1,
        };
        _source = new HwndSource(p) { RootVisual = canvas };
        Settle();
    }

    /// <summary>Pumps the dispatcher until Live Timing applied its frame and the map finished loading (≤ 20 s).</summary>
    public void Settle()
    {
        var sw = Stopwatch.StartNew();
        for (int i = 0; ; i++)
        {
            RaceControlCapture.PumpUi();
            _host?.UpdateLayout();
            bool busy = Find<LiveTimingView>().Any(v => v.ViewModel.HasPendingFrame)
                        || Find<RaceTrackMapView>().Any(v => v.ViewModel.State == MapState.Loading);
            if (!busy && i >= 3) break;
            if (sw.Elapsed.TotalSeconds > 20) throw new TimeoutException("the views did not settle in 20 s");
            Thread.Sleep(5);
        }
        foreach (var map in Find<RaceTrackMapView>()) map.RenderNow();
        foreach (var chart in Find<ChartSurface>()) chart.RenderNow();
        _host?.UpdateLayout();
    }

    /// <summary>Visible views of a type in the laid-out window.</summary>
    public IReadOnlyList<T> Find<T>() where T : DependencyObject
    {
        var list = new List<T>();
        if (_host != null) Walk(_host, list);
        return list;

        static void Walk(DependencyObject d, List<T> into)
        {
            if (d is T t && (d is not UIElement u || u.IsVisible)) into.Add(t);
            int n = VisualTreeHelper.GetChildrenCount(d);
            for (int i = 0; i < n; i++) Walk(VisualTreeHelper.GetChild(d, i), into);
        }
    }

    /// <summary>Draws the window at the scene's pixel size.</summary>
    public BitmapSource Render()
    {
        Host.UpdateLayout();
        var rtb = new RenderTargetBitmap(_size.PixelWidth, _size.PixelHeight, _size.Dpi, _size.Dpi, PixelFormats.Pbgra32);
        rtb.Render(Host);
        rtb.Freeze();
        return rtb;
    }

    public static void Save(BitmapSource image, string file)
    {
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(image));
        using var fs = File.Create(file);
        enc.Save(fs);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _source?.Dispose();
        _source = null;
        Window.Close();
    }

    private bool _disposed;
}

/// <summary>
/// The scenes of 12 §8 that the code of UI-02, UI-03 and VIZ-01 can show now, grouped by simulator run (a run is
/// costly; frames are immutable, so one run serves several scenes). Scenes that need code of later tasks are listed as
/// NOT RUN with the reason, never drawn as a mock-up.
/// </summary>
internal static class Scenes
{
    public static readonly CaptureSize FullHd = new(1920, 1080);
    public static readonly CaptureSize Qhd = new(2560, 1440);
    public static readonly CaptureSize Uhd150 = new(3840, 2160, 150);
    public static readonly CaptureSize UltraWide = new(3440, 1440);

    /// <summary>12 §8: densities at 1920 × 1080, 2560 × 1440 and 3840 × 2160 (150 %).</summary>
    public static readonly CaptureSize[] DensitySizes = [FullHd, Qhd, Uhd150];

    public static readonly IReadOnlyList<Action<CaptureContext>> All = [Empty, Quality, LateJoin, Marks, Endurance, NotRunYet];

    /// <summary>A sink that refuses every command (the window without a race has no history to write to).</summary>
    private sealed class NoHistory : IRaceCommandSink
    {
        public bool TryEnqueue(RaceCommand command) => false;
    }

    private sealed record StateCheck(string What, Func<CaptureStage, bool> Ok, Func<CaptureStage, string> Observed);

    private static StateCheck State(string what, Func<CaptureStage, bool> ok, Func<CaptureStage, string> observed) => new(what, ok, observed);

    /// <summary>Draws one scene and writes its checks. Returns false when the scene was skipped by the filter.</summary>
    private static bool Shot(CaptureContext ctx, string name, string description, RaceControlPipeline? p, RaceControlFrame? frame,
        CaptureSize size, DensityMode density, WorkspaceId workspace, Action<CaptureStage>? setup = null, params StateCheck[] states)
    {
        if (!ctx.Wants(name)) return false;
        var r = ctx.Report;
        r.Line("SCENE " + name + " — " + description);
        r.Line(string.Create(CultureInfo.InvariantCulture,
            $"  data: {(p == null ? "none (no race)" : $"{p.ScenarioId} «{p.Sim.GetType().Name}» at {p.SimSeconds:0} s simulator time, session time {frame?.SessionTime:0.0} s, frame #{frame?.FrameSeq}, history v{frame?.HistoryVersion}, {frame?.Rows.Length} rows, our team {(p.OwnPickedAt is { } t ? $"#{frame?.History?.EntryAt(frame.History.OwnEntryId ?? -1)?.Identity.CarNumber} picked by the user command SetOwnEntry at {t:0.0} s" : "not picked")}")}"));
        r.Line("  view: " + Workspaces.Get(workspace).Title + " · " + density + " · " + size);
        if (p != null && frame != null) ctx.EnsureTrackMap(p, frame);

        using var stage = new CaptureStage(size, density, workspace, p?.History ?? (IRaceCommandSink)new NoHistory(), ctx.Maps);
        stage.Attach(frame);
        if (setup != null)
        {
            setup(stage);
            stage.Settle();
        }
        var image = stage.Render();
        string file = Path.Combine(ctx.OutputDir, "rc-" + name + ".png");
        CaptureStage.Save(image, file);

        r.Check(image.PixelWidth == size.PixelWidth && image.PixelHeight == size.PixelHeight
                && Math.Abs(stage.Host.ActualWidth - size.DipWidth) < 0.01 && Math.Abs(stage.Host.ActualHeight - size.DipHeight) < 0.01,
            "drawn at the scene size, not the screen's",
            string.Create(CultureInfo.InvariantCulture, $"{Path.GetFileName(file)} {image.PixelWidth}×{image.PixelHeight} px, laid out {stage.Host.ActualWidth:0.#}×{stage.Host.ActualHeight:0.#} DIP, process DPI {VisualTreeHelper.GetDpi(stage.Host).PixelsPerDip * 96:0}"));
        r.Check(stage.SourceHandle != IntPtr.Zero && !Native.Win32.IsWindowVisible(stage.SourceHandle) && !stage.Window.IsVisible,
            "no window on screen", "the presentation source HWND and the Race Control window were never shown");
        var views = new List<string>();
        if (stage.Find<LiveTimingView>().Count > 0) views.Add("S-02 LiveTimingView");
        if (stage.Find<PitWallView>().Count > 0) views.Add("S-04 PitWallView");
        if (stage.Find<StintTimelineView>().Count > 0) views.Add("S-06 StintTimelineView");
        if (stage.Find<PaceView>().Count > 0) views.Add("S-08 PaceView");
        if (stage.Find<RaceTrackMapView>().Count > 0) views.Add("S-09 RaceTrackMapView");
        r.Check(views.Count > 0, "registered sections on screen", views.Count == 0 ? "none" : string.Join(", ", views));
        if (frame != null)
        {
            var grids = stage.Find<TimingGrid>();
            // Rows the grid must show: the frame's rows of its class tab (our class once our team is known, 10 §4.2)
            static int Expected(TimingGrid g, RaceControlFrame f) =>
                g.ViewModel.ClassFilter is { } c ? f.Rows.Count(x => x.ClassId == c) : f.Rows.Length;
            if (grids.Count > 0)
                r.Check(grids.All(g => g.ViewModel.Rows.Count == Expected(g, frame) && !g.ViewModel.HasPendingFrame),
                    "Live Timing applied the composed frame",
                    string.Join(", ", grids.Select(g => g.ViewModel.Rows.Count + " rows of " + Expected(g, frame)
                        + (g.ViewModel.ClassFilter is { } c ? " in class " + c : "") + (g.ViewModel.HasPendingFrame ? ", pending" : "")))
                    + "; frame " + frame.Rows.Length + " rows");
        }
        foreach (var s in states)
            r.Check(s.Ok(stage), s.What, s.Observed(stage));

        var findings = LayoutChecks.Inspect(stage.Host);
        Report(r, findings, LayoutFindingKind.ClippedText, "no clipped text (TextBlock natural size ≤ arranged size)");
        Report(r, findings, LayoutFindingKind.CellOverflow, "no Live Timing text past its cell");
        Report(r, findings, LayoutFindingKind.OutsideSection, "no element outside its section");
        Report(r, findings, LayoutFindingKind.OutsideWindow, "no element outside the window");
        var trimmed = findings.Where(f => f.Kind == LayoutFindingKind.TrimmedText).ToList();
        if (trimmed.Count > 0)
            r.Warn("text cut with «…» by design (" + trimmed.Count + ")", string.Join(" | ", trimmed.Take(8).Select(f => f.Where + " " + f.Detail)));
        r.Line("");
        return true;
    }

    private static void Report(CaptureReport r, IReadOnlyList<LayoutFinding> all, LayoutFindingKind kind, string what)
    {
        var list = all.Where(f => f.Kind == kind).ToList();
        r.Check(list.Count == 0, what, list.Count == 0 ? "none found" :
            list.Count + ": " + string.Join(" | ", list.Take(8).Select(f => f.Where + " " + f.Detail)) + (list.Count > 8 ? " | …" : ""));
    }

    private static bool AnyText(CaptureStage s, string text) =>
        s.Find<TextBlock>().Any(t => t.Text.Contains(text, StringComparison.Ordinal));

    // ---------------------------------------------------------------- scenes

    /// <summary>10 §10: no race — the empty state, no zeros.</summary>
    private static void Empty(CaptureContext ctx)
    {
        Shot(ctx, "empty-no-race", "пустое состояние: нет гонки (12 §8)", null, null, FullHd, DensityMode.Comfortable, WorkspaceId.Strategist, null,
            State("empty state «Нет гонки» shown", s => s.Window.EmptyState.Visibility == Visibility.Visible && s.Window.EmptyStateTitle.Text == ShellViewModel.NoRaceTitle,
                s => s.Window.EmptyStateTitle.Text));
    }

    /// <summary>12 §8 «качество данных: устарело, потеряно, разрыв истории» on SC-10 (exit 40–50 s, freeze 80–100 s).</summary>
    private static void Quality(CaptureContext ctx)
    {
        if (!ctx.WantsAny("quality-")) return;
        using var p = new RaceControlPipeline("SC-10");
        p.RunTo(45);
        var lost = p.Compose();
        Shot(ctx, "quality-lost", "источник потерян: iRacing закрыт (SC-10, 40–50 с)", p, lost, FullHd, DensityMode.Comfortable, WorkspaceId.Strategist, null,
            State("data freshness Lost", _ => lost.Summary.DataFreshness == Freshness.Lost, _ => lost.Summary.DataFreshness.ToString()),
            State("status strip says the data are lost", s => s.Window.StatusChipText.Text.Length > 0, s => s.Window.StatusChipText.Text));
        p.RunTo(95);
        var stale = p.Compose();
        Shot(ctx, "quality-stale", "данные устарели: источник завис (SC-10, 80–100 с)", p, stale, FullHd, DensityMode.Comfortable, WorkspaceId.Strategist, null,
            State("data freshness Stale", _ => stale.Summary.DataFreshness == Freshness.Stale, _ => stale.Summary.DataFreshness.ToString()),
            State("status strip", s => s.Window.StatusChipText.Text.Length > 0, s => s.Window.StatusChipText.Text));
        p.RunTo(300);
        var gaps = p.Compose();
        Shot(ctx, "quality-gaps", "разрывы наблюдения в истории после обоих сбоев (SC-10, 300 с)", p, gaps, FullHd, DensityMode.Comfortable, WorkspaceId.Strategist, null,
            State("two observation gaps in the history", _ => gaps.Summary.GapCount >= 2, _ => gaps.Summary.GapCount + " gap(s), freshness " + gaps.Summary.DataFreshness),
            State("rows carry the history-gap warning", _ => gaps.Rows.Any(r => (r.Quality.Warnings & RowWarnings.HistoryGap) != 0),
                _ => gaps.Rows.Count(r => (r.Quality.Warnings & RowWarnings.HistoryGap) != 0) + " of " + gaps.Rows.Length + " rows"));
        Shot(ctx, "quality-gaps-analysis", "разрывы на графиках стинтов и темпа (Анализ)", p, gaps, FullHd, DensityMode.Comfortable, WorkspaceId.Analysis);
    }

    /// <summary>12 §8 «поздний вход с частичной историей» on SC-09 (first frame when the leader is on lap 40).</summary>
    private static void LateJoin(CaptureContext ctx)
    {
        if (!ctx.WantsAny("late-join")) return;
        using var p = new RaceControlPipeline("SC-09");
        p.RunTo(900);
        var f = p.Compose();
        Shot(ctx, "late-join", "поздний вход: история с середины гонки, «≥» и «—» (SC-09)", p, f, FullHd, DensityMode.Comfortable, WorkspaceId.Strategist, null,
            State("coverage starts after the race start", _ => double.IsFinite(f.Summary.CoverageStartSessionTime) && f.Summary.CoverageStartSessionTime > 0,
                _ => string.Create(CultureInfo.InvariantCulture, $"coverage from {f.Summary.CoverageStartSessionTime:0.0} s")),
            State("rows marked partial history", _ => f.Rows.Any(r => (r.Quality.Warnings & RowWarnings.PartialHistory) != 0),
                _ => f.Rows.Count(r => (r.Quality.Warnings & RowWarnings.PartialHistory) != 0) + " of " + f.Rows.Length + " rows"));
        Shot(ctx, "late-join-timing", "поздний вход: полный тайминг", p, f, FullHd, DensityMode.Comfortable, WorkspaceId.Timing);
    }

    /// <summary>12 §8 «ручные отметки всех видов» and the Pending mark (10 §5.3) on SC-24 (2-hour team race with stops).</summary>
    private static void Marks(CaptureContext ctx)
    {
        if (!ctx.WantsAny("mark-", "marks-")) return;
        using var p = new RaceControlPipeline("SC-24");
        bool found = p.RunTo(7200, f => f.Queue.Active.Any(c => c.Phase == CardPhase.InStall && !c.HasObservation));
        if (!found)
            ctx.Report.NotRunScene("mark-pending", "SC-24 had no car in its stall before 2 h");
        else
        {
            var f = p.Compose();
            var card = f.Queue.Active.First(c => c.Phase == CardPhase.InStall && !c.HasObservation);
            var key = new VisitKey(card.EntryId, card.VisitNumber);
            Shot(ctx, "mark-pending", "отметка «4 шины» нажата, история её ещё не применила: Pending «не сохранено»", p, f, FullHd,
                DensityMode.Comfortable, WorkspaceId.PitWall,
                s =>
                {
                    s.PitWall.FocusCard(key);
                    s.PitWall.PressOnCard(key, ObservationKind.FourTyres);
                    // no Drain: the command waits in the history queue, as between TryEnqueue and the history thread
                },
                State("the mark is shown as Pending (unsaved)", s => PitWallViewModel.SaveOf(s.PitWall.ObservationOf(key)) == SaveSign.Pending,
                    s => PitWallViewModel.SaveOf(s.PitWall.ObservationOf(key)).ToString()),
                State("the caption says it is not saved", s => AnyText(s, "не сохранено"), s => AnyText(s, "не сохранено") ? "«не сохранено …» on screen" : "caption not found"));
            p.Drain(); // the history applies it: memory only (HIST-03 keeps no journal yet)
            var applied = p.Compose();
            Shot(ctx, "mark-memory-only", "та же отметка после применения историей: только в памяти (журнал — HIST-06)", p, applied, FullHd,
                DensityMode.Comfortable, WorkspaceId.PitWall, null,
                State("the history holds the mark", _ => applied.Observations.Any(o => o.EntryId == key.EntryId && o.VisitNumber == key.VisitNumber),
                    _ => applied.Observations.Length + " observation(s)"));
        }

        if (!ctx.WantsAny("marks-all")) return;
        p.RunTo(5400);
        var before = p.Compose();
        var sequences = new (string Kinds, int[] Digits)[]
        {
            ("4 шины + заправка + пилот", [2, 6, 7]),
            ("2 шины левые + поднимали", [3, 1, 1]),
            ("колёса FL FR", [4, 1, 2, -1]),
            ("не меняли", [5]),
            ("ремонт долгий", [8, 2]),
            ("частично: FL FR + заправка", [9, 1, 2, 6, -1]),
            ("пропущено", [0]),
        };
        // The marks go through the Pit Wall view-model of a stage (the user's path), then the history applies them
        List<VisitKey> marked = new();
        using (var input = new CaptureStage(FullHd, DensityMode.Comfortable, WorkspaceId.PitWall, p.History, ctx.Maps))
        {
            input.Attach(before);
            input.PitWall.Filter = VisitFilter.All;
            var rows = input.PitWall.History.Where(v => !v.IsObserved).Take(sequences.Length).ToList();
            for (int i = 0; i < rows.Count; i++)
            {
                input.PitWall.OpenVisitEditor(rows[i].Key);
                var editor = input.PitWall.PastEditor!;
                foreach (int d in sequences[i].Digits)
                    if (d < 0) editor.Enter();
                    else editor.PressDigit(d);
                input.PitWall.CloseVisitEditor();
                marked.Add(rows[i].Key);
            }
        }
        p.Drain();
        var after = p.Compose();
        var kinds = after.Observations.Where(o => !o.Retracted).Aggregate(ObservationKindSet.None, (k, o) => k | o.Marks.Kinds);
        Shot(ctx, "marks-all-kinds", "ручные отметки всех видов PW-01…PW-10 в истории визитов (SC-24, 1.5 ч)", p, after, FullHd,
            DensityMode.Comfortable, WorkspaceId.PitWall, null,
            State("seven past visits marked", _ => marked.Count == sequences.Length, _ => marked.Count + " visits: " + string.Join(", ", marked.Select(k => $"#{k.EntryId}/{k.VisitNumber}"))),
            State("all ten kinds are in the history", _ => AllKinds(kinds), _ => kinds.ToString()));
        Shot(ctx, "marks-all-kinds-timing", "отметки в колонке «Шины ✎» тайминга (пресет «Питы»)", p, after, FullHd,
            DensityMode.Comfortable, WorkspaceId.Timing, null);
    }

    private static bool AllKinds(ObservationKindSet k)
    {
        foreach (var kind in new[] { ObservationKindSet.JackedUp, ObservationKindSet.FourTyres, ObservationKindSet.TwoTyres, ObservationKindSet.Wheels,
                     ObservationKindSet.TyresNotChanged, ObservationKindSet.RefuelSeen, ObservationKindSet.DriverChangeSeen,
                     ObservationKindSet.RepairSeen, ObservationKindSet.Partial, ObservationKindSet.Missed })
            if ((k & kind) == 0) return false;
        return true;
    }

    /// <summary>
    /// SC-14 (24 h, 60 cars, 3 classes — the scenario of 10 §8): early «—», the queue with «ещё N», the Strategist at
    /// every size and density, the other workspaces, maximized charts at 2 h, and the stint timeline of the full 24 h.
    /// </summary>
    private static void Endurance(CaptureContext ctx)
    {
        if (!ctx.WantsAny("no-data", "pitwall", "strategist", "timing", "analysis", "engineer", "maximized", "stints-24h")) return;
        using var p = new RaceControlPipeline("SC-14");
        var sw = Stopwatch.StartNew();
        p.RunTo(20);
        var early = p.Compose();
        Shot(ctx, "no-data-start", "данных ещё нет: первые 20 с гонки, «—» вместо нулей", p, early, FullHd, DensityMode.Comfortable, WorkspaceId.Strategist, null,
            State("no row has a last lap yet (shown «—»)", _ => early.Rows.Length > 0 && early.Rows.All(r => !r.LastLap.IsKnown),
                _ => early.Rows.Count(r => r.LastLap.IsKnown) + " of " + early.Rows.Length + " rows with a last lap"));

        if (ctx.WantsAny("pitwall-queue"))
        {
            bool queue = p.RunTo(7200, f => f.Queue.Active.Length == ObservationQueueView.MaxActiveCards && f.Queue.MoreCount >= 1);
            if (!queue) ctx.Report.NotRunScene("pitwall-queue-more", "SC-14 had no moment with three active cards and more before 2 h");
            else
            {
                var q = p.Compose();
                Shot(ctx, "pitwall-queue-more", "Pit Wall: очередь из трёх машин и «ещё N» (SC-14)", p, q, FullHd, DensityMode.Comfortable, WorkspaceId.PitWall, null,
                    State("three cards and «ещё N»", s => s.PitWall.Cards.Count == 3 && s.PitWall.HasMore, s => s.PitWall.Cards.Count + " cards, «" + s.PitWall.MoreText + "»"));
            }
        }

        p.RunTo(7200);
        var h2 = p.Compose();
        ctx.Report.Line(string.Create(CultureInfo.InvariantCulture, $"(SC-14 to 2 h: {sw.Elapsed.TotalSeconds:0} s wall time, channel losses {p.ChannelDropped}, history faults {p.Faults.Count})"));
        ctx.Report.Line("");
        foreach (var size in DensitySizes)
            foreach (var density in new[] { DensityMode.Compact, DensityMode.Comfortable, DensityMode.Large })
                Shot(ctx, $"strategist-{size.Label}-{density.ToString().ToLowerInvariant()}", "Стратег, SC-14 на 2 ч", p, h2, size, density, WorkspaceId.Strategist);
        Shot(ctx, "strategist-3440x1440-comfortable", "Стратег на 3440 × 1440 (12 §8)", p, h2, UltraWide, DensityMode.Comfortable, WorkspaceId.Strategist);
        Shot(ctx, "strategist-map", "Стратег, вкладка «Карта» в панели графиков", p, h2, FullHd, DensityMode.Comfortable, WorkspaceId.Strategist,
            s => s.Shell.ActivateTab("strategist.charts", SectionId.TrackMap),
            State("the map loaded the stored outline", s => s.Find<RaceTrackMapView>().Any(v => v.ViewModel.State == MapState.Ready),
                s => string.Join(", ", s.Find<RaceTrackMapView>().Select(v => v.ViewModel.State))));
        Shot(ctx, "timing-full", "Тайминг · полный (пресет «Полный»)", p, h2, FullHd, DensityMode.Comfortable, WorkspaceId.Timing);
        Shot(ctx, "pitwall", "Пит-уолл: очередь, монитор пит-лейна, тайминг «Питы», история", p, h2, FullHd, DensityMode.Comfortable, WorkspaceId.PitWall);
        Shot(ctx, "analysis", "Анализ: темп и стинты", p, h2, FullHd, DensityMode.Comfortable, WorkspaceId.Analysis);
        Shot(ctx, "engineer", "Инженер: компактный тайминг, темп и карта", p, h2, FullHd, DensityMode.Comfortable, WorkspaceId.Engineer);
        foreach (var (name, slot, section) in new[]
                 {
                     ("maximized-stints", "strategist.stints", SectionId.Stints),
                     ("maximized-pace", "strategist.charts", SectionId.PaceAnalysis),
                     ("maximized-map", "strategist.charts", SectionId.TrackMap),
                 })
            Shot(ctx, name, "развёрнутый график (10 §12)", p, h2, FullHd, DensityMode.Comfortable, WorkspaceId.Strategist,
                s =>
                {
                    s.Shell.ActivateTab(slot, section);
                    s.Shell.ToggleMaximize(slot);
                },
                State("the panel is maximized", s => s.Shell.MaximizedSlot == slot, s => s.Shell.MaximizedSlot ?? "none"));

        if (!ctx.WantsAny("stints-24h")) return;
        p.RunTo(24 * 3600);
        var d24 = p.Compose();
        ctx.Report.Line(string.Create(CultureInfo.InvariantCulture, $"(SC-14 to 24 h: {sw.Elapsed.TotalSeconds:0} s wall time, channel losses {p.ChannelDropped}, history faults {p.Faults.Count})"));
        ctx.Report.Line("");
        Shot(ctx, "stints-24h", "Stint Timeline 24 ч: вся гонка (диапазон «Гонка»), Анализ", p, d24, FullHd, DensityMode.Comfortable, WorkspaceId.Analysis,
            s => s.Charts.Axis.SetPreset(TimeRangePreset.Race),
            State("session time ≥ 24 h − 1 min", _ => d24.SessionTime >= 24 * 3600 - 60, _ => string.Create(CultureInfo.InvariantCulture, $"{d24.SessionTime:0} s")));
        Shot(ctx, "stints-24h-maximized", "Stint Timeline 24 ч, развёрнута", p, d24, FullHd, DensityMode.Comfortable, WorkspaceId.Analysis,
            s =>
            {
                s.Charts.Axis.SetPreset(TimeRangePreset.Race);
                s.Shell.ToggleMaximize("analysis.stints");
            },
            State("the panel is maximized", s => s.Shell.MaximizedSlot == "analysis.stints", s => s.Shell.MaximizedSlot ?? "none"));
    }

    /// <summary>Scenes of 12 §8 the current code cannot show, with the task that brings them.</summary>
    private static void NotRunYet(CaptureContext ctx)
    {
        var r = ctx.Report;
        if (ctx.Wants("mark-failed"))
            r.NotRunScene("mark-failed", "отметка Failed: ни один код пути истории ещё не ставит DurabilityState.Failed — журнал и его ошибки записи пишет HIST-06; рисовать подставленное значение запрещено");
        if (ctx.Wants("recording-status"))
            r.NotRunScene("recording-status", "статус записи истории в окне — UI-09 (строка состояния записи); в коде нет вида, а RaceControlFrame.Recording всегда Off без журнала HIST-06");
        if (ctx.Wants("strategy"))
            r.NotRunScene("strategy", "S-03 «Стратегия» и S-01 «Обзор гонки» — UI-04; Net и прогнозы стратегии — движок MATH-02 подключает хост INT-01: колонки стратегии показывают «—»");
    }
}

/// <summary>A finding of the automatic layout checks (a sign for the user, not acceptance).</summary>
public sealed record LayoutFinding(LayoutFindingKind Kind, string Where, string Detail)
{
    public override string ToString() => Kind + " · " + Where + " · " + Detail;
}

public enum LayoutFindingKind : byte
{
    /// <summary>Text wider (or, when wrapping, taller) than its TextBlock, without «…»: part of it is not drawn.</summary>
    ClippedText = 1,
    /// <summary>Text cut with «…» by design (names); listed for the user, not a failure.</summary>
    TrimmedText = 2,
    /// <summary>An element reaches past the panel (slot) it belongs to; the panel clips it.</summary>
    OutsideSection = 3,
    /// <summary>An element reaches past the window.</summary>
    OutsideWindow = 4,
    /// <summary>Text drawn in a Live Timing cell reaches past the cell (numbers are never cut, 09 §6.1).</summary>
    CellOverflow = 5,
}

/// <summary>
/// Automatic layout checks of 12 §8: no clipped text (natural text size against the arranged TextBlock), no element
/// outside its section or the window, no text of a Live Timing cell past its cell (glyph runs of the row drawing against
/// the column bounds). Content of a <see cref="ScrollViewer"/> is skipped for the bounds checks: it is clipped by design.
/// </summary>
public static class LayoutChecks
{
    /// <summary>Tolerance in DIP (layout rounding, ink of glyphs).</summary>
    public const double Tolerance = 0.75;

    /// <summary>Automation id prefix of a window slot (UI-01).</summary>
    public const string SlotPrefix = "rc-slot-";

    /// <summary>Whether <paramref name="inner"/> reaches past <paramref name="outer"/> by more than <paramref name="tolerance"/>.</summary>
    public static bool Exceeds(Rect inner, Rect outer, double tolerance = Tolerance) =>
        inner.Left < outer.Left - tolerance || inner.Top < outer.Top - tolerance
        || inner.Right > outer.Right + tolerance || inner.Bottom > outer.Bottom + tolerance;

    /// <summary>Whether text of natural width <paramref name="textWidth"/> fits a box of <paramref name="available"/> DIP.</summary>
    public static bool Fits(double textWidth, double available, double tolerance = Tolerance) => textWidth <= available + tolerance;

    /// <summary>All findings under <paramref name="root"/> (laid out, in a presentation source).</summary>
    public static IReadOnlyList<LayoutFinding> Inspect(FrameworkElement root)
    {
        var findings = new List<LayoutFinding>();
        var rootRect = new Rect(0, 0, root.ActualWidth, root.ActualHeight);
        Walk(root, root, rootRect, null, Rect.Empty, scrolled: false, findings);
        return findings.Distinct().ToList();
    }

    private static void Walk(DependencyObject d, FrameworkElement root, Rect rootRect, string? slot, Rect slotRect, bool scrolled,
        List<LayoutFinding> findings)
    {
        if (d is UIElement u && !u.IsVisible) return;
        if (d is FrameworkElement fe && !ReferenceEquals(fe, root) && fe.ActualWidth > 0 && fe.ActualHeight > 0)
        {
            Rect bounds;
            try { bounds = fe.TransformToAncestor(root).TransformBounds(new Rect(fe.RenderSize)); }
            catch (InvalidOperationException) { return; }

            string? id = AutomationProperties.GetAutomationId(fe);
            if (id != null && id.StartsWith(SlotPrefix, StringComparison.Ordinal))
            {
                slot = id[SlotPrefix.Length..];
                slotRect = bounds;
                scrolled = false;
            }
            else if (!scrolled)
            {
                if (Exceeds(bounds, rootRect))
                    findings.Add(new LayoutFinding(LayoutFindingKind.OutsideWindow, Describe(fe, slot), Fmt(bounds) + " past " + Fmt(rootRect)));
                else if (slot != null && Exceeds(bounds, slotRect))
                    findings.Add(new LayoutFinding(LayoutFindingKind.OutsideSection, Describe(fe, slot), Fmt(bounds) + " past " + Fmt(slotRect)));
            }

            if (fe is TextBlock tb) CheckText(tb, slot, findings);
            if (fe is TimingGrid grid) CheckGrid(grid, slot, findings);
            if (fe is ScrollContentPresenter) scrolled = true;
        }
        int n = VisualTreeHelper.GetChildrenCount(d);
        for (int i = 0; i < n; i++)
            Walk(VisualTreeHelper.GetChild(d, i), root, rootRect, slot, slotRect, scrolled, findings);
    }

    /// <summary>Natural size of the text (FormattedText with the block's font) against its arranged size.</summary>
    public static LayoutFinding? CheckText(TextBlock tb, string? slot = null)
    {
        var list = new List<LayoutFinding>();
        CheckText(tb, slot, list);
        return list.Count == 0 ? null : list[0];
    }

    private static void CheckText(TextBlock tb, string? slot, List<LayoutFinding> findings)
    {
        string text = tb.Text;
        if (string.IsNullOrEmpty(text) || tb.ActualWidth <= 0) return;
        var ft = new FormattedText(text, CultureInfo.CurrentUICulture, tb.FlowDirection,
            new Typeface(tb.FontFamily, tb.FontStyle, tb.FontWeight, tb.FontStretch), tb.FontSize, Brushes.Black,
            VisualTreeHelper.GetDpi(tb).PixelsPerDip)
        {
            Trimming = TextTrimming.None,
        };
        // A block that does not trim keeps its natural size in RenderSize and is cut by the layout clip
        // (an explicit Width or a narrower slot), so the clip, not ActualWidth, is the room it has.
        double boxW = tb.ActualWidth, boxH = tb.ActualHeight;
        var clip = System.Windows.Controls.Primitives.LayoutInformation.GetLayoutClip(tb);
        if (clip is not null && !clip.Bounds.IsEmpty)
        {
            boxW = Math.Min(boxW, Math.Max(0, clip.Bounds.Right));
            boxH = Math.Min(boxH, Math.Max(0, clip.Bounds.Bottom));
        }
        double availW = boxW - tb.Padding.Left - tb.Padding.Right;
        double availH = boxH - tb.Padding.Top - tb.Padding.Bottom;
        if (tb.TextWrapping == TextWrapping.NoWrap)
        {
            if (Fits(ft.WidthIncludingTrailingWhitespace, availW)) return;
            var kind = tb.TextTrimming == TextTrimming.None ? LayoutFindingKind.ClippedText : LayoutFindingKind.TrimmedText;
            findings.Add(new LayoutFinding(kind, Describe(tb, slot),
                string.Create(CultureInfo.InvariantCulture, $"«{Excerpt(text)}» needs {ft.WidthIncludingTrailingWhitespace:0.#} DIP, has {availW:0.#}")));
        }
        else
        {
            ft.MaxTextWidth = Math.Max(1, availW);
            if (ft.Height <= availH + Tolerance) return;
            var kind = tb.TextTrimming == TextTrimming.None ? LayoutFindingKind.ClippedText : LayoutFindingKind.TrimmedText;
            findings.Add(new LayoutFinding(kind, Describe(tb, slot),
                string.Create(CultureInfo.InvariantCulture, $"«{Excerpt(text)}» wraps to {ft.Height:0.#} DIP, has {availH:0.#}")));
        }
    }

    /// <summary>
    /// Every glyph run a realized row (and the header) of <paramref name="grid"/> drew must end inside the column cell it
    /// starts in (column bounds of the grid, pinned and scrolled parts).
    /// </summary>
    public static IReadOnlyList<LayoutFinding> CheckGrid(TimingGrid grid, string? slot = null)
    {
        var list = new List<LayoutFinding>();
        CheckGrid(grid, slot, list);
        return list;
    }

    private static void CheckGrid(TimingGrid grid, string? slot, List<LayoutFinding> findings)
    {
        var vm = grid.ViewModel;
        var cols = vm.Columns;
        int pinned = vm.PinnedCount;
        var cells = new List<(string Id, double X, double W)>(cols.Length);
        for (int i = 0; i < cols.Length; i++)
        {
            var (x, w) = grid.ColumnBounds(i);
            cells.Add((cols[i].Id, i < pinned ? x : grid.PinnedWidth + x - vm.HorizontalOffset, w));
        }

        void CheckVisual(Visual v, string where)
        {
            if (VisualTreeHelper.GetDrawing(v) is not { } drawing) return;
            var runs = new List<Rect>();
            CollectGlyphs(drawing, Matrix.Identity, runs);
            foreach (var r in runs)
            {
                var cell = cells.FirstOrDefault(c => r.Left >= c.X - Tolerance && r.Left < c.X + c.W);
                if (cell.Id == null) continue;
                if (r.Right > cell.X + cell.W + Tolerance)
                    findings.Add(new LayoutFinding(LayoutFindingKind.CellOverflow, Where(where, slot),
                        string.Create(CultureInfo.InvariantCulture, $"{cell.Id}: text ends at {r.Right:0.#}, cell ends at {cell.X + cell.W:0.#}")));
            }
        }

        CheckVisual(grid.Header, "header");
        foreach (var row in grid.RealizedRows)
            if (row.IsVisible && row.Row is { } rvm)
                CheckVisual(row, "row #" + rvm.Model.CarNumber);
    }

    /// <summary>Bounds of every glyph run of a drawing in the drawing's root coordinates.</summary>
    public static void CollectGlyphs(Drawing drawing, Matrix transform, List<Rect> into)
    {
        switch (drawing)
        {
            case DrawingGroup g:
                var m = g.Transform is { } t ? t.Value * transform : transform;
                foreach (var child in g.Children) CollectGlyphs(child, m, into);
                break;
            case GlyphRunDrawing gr:
                var b = gr.Bounds;
                if (b.IsEmpty) break;
                b.Transform(transform);
                into.Add(b);
                break;
        }
    }

    private static string Where(string what, string? slot) => (slot ?? "window") + " · TimingGrid " + what;

    private static string Describe(FrameworkElement fe, string? slot)
    {
        string name = !string.IsNullOrEmpty(fe.Name) ? fe.Name : AutomationProperties.GetAutomationId(fe) ?? "";
        string text = fe is TextBlock tb ? " «" + Excerpt(tb.Text) + "»" : "";
        return (slot ?? "window") + " · " + fe.GetType().Name + (name.Length > 0 ? " " + name : "") + text;
    }

    private static string Excerpt(string s) => s.Length <= 60 ? s : s[..59] + "…";

    private static string Fmt(Rect r) => string.Create(CultureInfo.InvariantCulture,
        $"[{r.Left:0.#},{r.Top:0.#} {r.Width:0.#}×{r.Height:0.#}]");
}
