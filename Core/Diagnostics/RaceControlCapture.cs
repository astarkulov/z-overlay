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
using ApexHUD.Core.RaceControl;
using ApexHUD.Core.RaceControl.Composition;
using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.RaceControl.Extraction;
using ApexHUD.Core.RaceControl.History;
using ApexHUD.Core.RaceControl.Storage;
using ApexHUD.Core.RaceControl.Strategy;
using ApexHUD.Core.Settings;
using ApexHUD.Core.Telemetry;
using ApexHUD.Core.Telemetry.Replay;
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
using ApexHUD.Windows.RaceControl.Views.Recording;
using ApexHUD.Windows.RaceControl.Views.Stints;
using ApexHUD.Windows.RaceControl.Views.Strategy;
using ApexHUD.Windows.RaceControl.Views.TrackMap;
using RecordingStatusPanel = ApexHUD.Windows.RaceControl.Views.Recording.RecordingStatusView;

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
/// <para>QA-05 (12 §8, 10 §8, 01 §3.4): <c>--capture-scenarios &lt;dir&gt; --racecontrol</c> (<see cref="WindowFlag"/>,
/// <see cref="CaptureWindow"/>) draws the whole Race Control window the way the host builds it
/// (<c>RaceControlWindowFactory</c>: shell from <see cref="RaceControlSettings"/>, Pit Wall, the Strategist workspace of
/// UI-04, the recording status of UI-09), on the simulator through the same pipeline plus the strategy engine of MATH-02
/// (manual simulator clock) and the automatic «наша команда» of DL-042. Besides the checks of QA-13 it checks tabular
/// digits, the text sizes of UX-07, the answers Q1–Q8 of UX-01 and the decimation of B-11 (<see cref="CaptureChecks"/>).
/// The user's folders are replaced by a temporary one for the run (<see cref="HarnessDirectories"/>); time is the
/// simulator's, every UI and journal clock is fixed or derived from it. Images: <c>rcw-*.png</c>, check list
/// <see cref="WindowCheckFileName"/>.</para>
/// </summary>
public static class RaceControlCapture
{
    /// <summary>The key next to <c>--capture-scenarios &lt;dir&gt;</c> (read from <see cref="Environment.GetCommandLineArgs"/>).</summary>
    public const string SectionsFlag = "--racecontrol-sections";

    /// <summary>QA-05: the whole window (read from <see cref="Environment.GetCommandLineArgs"/>; App.xaml.cs is unchanged).</summary>
    public const string WindowFlag = "--racecontrol";

    /// <summary>Exit code when the simulator runs and nothing was drawn.</summary>
    public const int RefusedExitCode = 2;

    /// <summary>Name of the list of scenes and checks written next to the images.</summary>
    public const string CheckFileName = "rc-sections-check.txt";

    /// <summary>QA-05: name of the list of scenes and checks of the whole window.</summary>
    public const string WindowCheckFileName = "rc-window-check.txt";

    /// <summary>QA-05: whether <paramref name="args"/> ask for the whole window (exact key, case-insensitive, any position).</summary>
    public static bool IsWindowRequested(IEnumerable<string>? args) =>
        args != null && args.Any(a => string.Equals(a, WindowFlag, StringComparison.OrdinalIgnoreCase));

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
        if (Refused(isRunning)) return RefusedExitCode;

        Directory.CreateDirectory(outputDir);
        Log.FilePath = null; // the harness never writes the user's log
        var report = new CaptureReport();
        report.Line("Race Control sections (QA-13): scenes, automatic checks — signs, not acceptance; the images are judged by the user.");
        report.Line("Data: phase 3 simulator → SnapshotBuilder (EmitRaceEvents) → RaceEventChannel → HistoryEngine → RaceControlComposer (INT-02) → RaceControlWindow.ApplyFrame.");
        report.Line(MachineLine());
        report.Line("");

        string mapDir = Path.Combine(Path.GetTempPath(), "ApexHUD.VisualTest", $"rc-trackmaps-{Environment.ProcessId}");
        try
        {
            var maps = new TrackMapStore(mapDir);
            var ctx = new CaptureContext(outputDir, maps, report, only);
            RunGroups(ctx, Scenes.All);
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

    /// <summary>
    /// QA-05: draws every scene of <see cref="WindowScenes"/> (the whole window, 12 §8) into <paramref name="outputDir"/> as
    /// <c>rcw-*.png</c> and writes <see cref="WindowCheckFileName"/>. Returns 0 when every check passed, 1 when one failed,
    /// <see cref="RefusedExitCode"/> when the simulator runs (nothing drawn, nothing written). The default folders of the
    /// stores are replaced by a temporary folder for the run and restored afterwards (<see cref="HarnessDirectories"/>).
    /// Must be called on an STA thread with a dispatcher.
    /// </summary>
    /// <param name="only">Names (prefixes) of the scenes to draw; null = all.</param>
    /// <param name="isRunning">Process probe for tests; the real process list by default.</param>
    public static int CaptureWindow(string outputDir, IReadOnlyCollection<string>? only = null, Func<string, bool>? isRunning = null)
    {
        if (Refused(isRunning)) return RefusedExitCode;

        Directory.CreateDirectory(outputDir);
        Log.FilePath = null; // the harness never writes the user's log
        var report = new CaptureReport();
        report.Line("Race Control window (QA-05): scenes of 12 §8, automatic checks — signs, not acceptance; the images are judged by the user (AC-H-06).");
        report.Line("Window: RaceControlWindow from RaceControlSettings.CreateShell, PitWallView.Register, StrategistWorkspace.Register, RecordingStatusView.Install — the registration of RaceControlWindowFactory (INT-01).");
        report.Line("Data: phase 3 simulator → SnapshotBuilder (EmitRaceEvents) → RaceEventChannel → HistoryEngine (live sample: automatic OwnEntryId, DL-042) → StrategyEngine (MATH-02, simulator clock) → RaceControlComposer (INT-02) → RaceControlWindow.ApplyFrame.");
        report.Line("Not checked here: token contrast (ThemeTokenTests, UI-01), empty areas > 25 % (UX-17) and whether the images look right — the user decides.");
        report.Line(MachineLine());
        report.Line("");

        using var dirs = HarnessDirectories.Redirect("rcw");
        report.Line("User folders replaced for the run: track maps, refuel rates, recordings, live history → " + Path.GetFileName(dirs.Root) + " (temporary, deleted)");
        report.Line("");
        try
        {
            var maps = new TrackMapStore(Path.Combine(dirs.Root, "rc-trackmaps"));
            var ctx = new CaptureContext(outputDir, maps, report, only, CaptureMode.Window, dirs.Root);
            RunGroups(ctx, WindowScenes.All);
        }
        catch (Exception ex)
        {
            report.Check(false, "capture", ex.GetType().Name + ": " + ex.Message);
        }

        report.Line("");
        report.Line(report.Summary());
        File.WriteAllLines(Path.Combine(outputDir, WindowCheckFileName), report.Lines);
        return report.Failed ? 1 : 0;
    }

    /// <summary>True (and a line on stderr) when an iRacing simulator process runs: the harness must not start.</summary>
    internal static bool Refused(Func<string, bool>? isRunning)
    {
        var running = FindSimulatorProcesses(isRunning);
        if (running.Count == 0) return false;
        // Refusal: nothing is drawn and nothing is written (the harness opens WPF and costs CPU, 12 §8)
        Console.Error.WriteLine("ApexHUD: Race Control capture refused — the iRacing simulator is running (" + string.Join(", ", running) + ").");
        return true;
    }

    internal static string MachineLine() => string.Create(CultureInfo.InvariantCulture,
        $"Machine: {Environment.ProcessorCount} logical CPUs, {System.Runtime.InteropServices.RuntimeInformation.OSDescription}, {System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription}");

    private static void RunGroups(CaptureContext ctx, IReadOnlyList<Action<CaptureContext>> groups)
    {
        var report = ctx.Report;
        foreach (var group in groups)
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

/// <summary>Which harness runs: the sections of QA-13 or the whole window of QA-05.</summary>
internal enum CaptureMode : byte
{
    /// <summary>QA-13 (<c>--racecontrol-sections</c>): the sections of UI-02, UI-03, VIZ-01; no strategy.</summary>
    Sections = 1,
    /// <summary>QA-05 (<c>--racecontrol</c>): the window as the host builds it, with the strategy and the recording status.</summary>
    Window = 2,
}

/// <summary>What one scene shows: pixel size and Windows scale, density, workspace, UI scale (10 §12), recording setting.</summary>
internal readonly record struct ViewSpec(CaptureSize Size, DensityMode Density, WorkspaceId Workspace, int UiScale = 100,
    HistoryRecordingMode Recording = HistoryRecordingMode.Off)
{
    public override string ToString() => Workspaces.Get(Workspace).Title + " · " + Density + " · " + Size
        + (UiScale == 100 ? "" : string.Create(CultureInfo.InvariantCulture, $" · UiScale {UiScale} %"))
        + (Recording == HistoryRecordingMode.Off ? "" : " · запись " + Recording);
}

/// <summary>What the scene groups share: output folder, map store, report, scene filter, mode.</summary>
internal sealed class CaptureContext(string outputDir, TrackMapStore maps, CaptureReport report, IReadOnlyCollection<string>? only,
    CaptureMode mode = CaptureMode.Sections, string? scratch = null)
{
    public string OutputDir { get; } = outputDir;
    public TrackMapStore Maps { get; } = maps;
    public CaptureReport Report { get; } = report;
    public CaptureMode Mode { get; } = mode;

    /// <summary>Temporary folder of the run (journal of the recording scenes); null in the sections mode.</summary>
    public string? Scratch { get; } = scratch;

    /// <summary>File name prefix of the images: <c>rc-</c> (sections), <c>rcw-</c> (window).</summary>
    public string FilePrefix => Mode == CaptureMode.Window ? "rcw-" : "rc-";

    /// <summary>
    /// The simulator pipeline of a scene group. The window mode adds what the host gives: the strategy engine and the live
    /// sample of the history (automatic OwnEntryId, DL-042) instead of the harness's own SetOwnEntry.
    /// </summary>
    public RaceControlPipeline Pipeline(string scenarioId, PipelineOptions? options = null) => Mode == CaptureMode.Window
        ? new RaceControlPipeline(scenarioId, (options ?? new PipelineOptions()) with { Strategy = true, AutoOwnEntry = true }) { PickOwnEntry = false }
        : new RaceControlPipeline(scenarioId, options);

    /// <summary>The stage of a scene: the sections of QA-13 or the whole window of QA-05.</summary>
    public CaptureStage Stage(ViewSpec view, IRaceCommandSink sink) => Mode == CaptureMode.Window
        ? CaptureStage.ForWindow(view, sink, Maps)
        : new CaptureStage(view.Size, view.Density, view.Workspace, sink, Maps);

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
/// QA-05: the clock of the strategy schedule and of the journal in the harness — simulator time, not the wall clock, so
/// a run gives the same result however fast the machine is: the timestamp is the frame count in microseconds of simulator
/// time (<see cref="RaceSimulator.Hz"/> frames a second), the date is <paramref name="start"/> plus that time.
/// </summary>
internal sealed class SimClock(Func<long> frames, DateTimeOffset start) : TimeProvider
{
    public const long Frequency = 1_000_000;

    public override long TimestampFrequency => Frequency;
    public override long GetTimestamp() => (long)Math.Round(frames() * (Frequency / RaceSimulator.Hz));
    public override DateTimeOffset GetUtcNow() => start + TimeSpan.FromSeconds(frames() / RaceSimulator.Hz);
    public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
}

/// <summary>What the pipeline adds for the window mode (QA-05); all off by default (QA-13 and UI-04 use none).</summary>
internal sealed record PipelineOptions
{
    /// <summary>The strategy engine of MATH-02 on the <see cref="SimClock"/>, stepped every <see cref="StrategyEverySeconds"/>.</summary>
    public bool Strategy { get; init; }

    /// <summary>Simulator seconds between strategy steps inside a run (the app's 1 Hz tick costs too much over 24 h).</summary>
    public double StrategyEverySeconds { get; init; } = 30;

    /// <summary>The history gets the live sample, so the router assigns OwnEntryId from PlayerCarIdx (DL-042), as in the host.</summary>
    public bool AutoOwnEntry { get; init; }

    /// <summary>History space of the stamp: Simulation (never written) or Live (the journal writes it, D-13).</summary>
    public HistorySpace Space { get; init; } = HistorySpace.Simulation;

    /// <summary>The journal of the live history (HIST-06) on the pipeline's clock; null — none, as in QA-13.</summary>
    public Func<TimeProvider, HistoryJournalOptions>? Journal { get; init; }
}

/// <summary>
/// QA-05: journal segment files of the recording scenes kept in memory, never on a disk (the manifests go to the run's
/// temporary folder). <see cref="Failing"/> makes every open, write and flush fail like a full disk (06 §14.3).
/// </summary>
internal sealed class HarnessJournalFiles
{
    public bool Failing { get; set; }
    public int Opened { get; private set; }
    public long BytesWritten { get; private set; }

    public IJournalFile Open(string path)
    {
        if (Failing) throw new IOException("There is not enough space on the disk (harness).");
        Opened++;
        return new MemoryFile(this);
    }

    private sealed class MemoryFile(HarnessJournalFiles owner) : IJournalFile
    {
        private long _length;

        public long Length => _length;

        public void Write(ReadOnlySpan<byte> bytes)
        {
            if (owner.Failing) throw new IOException("There is not enough space on the disk (harness).");
            _length += bytes.Length;
            owner.BytesWritten += bytes.Length;
        }

        public void FlushToDisk()
        {
            if (owner.Failing) throw new IOException("There is not enough space on the disk (harness).");
        }

        public void Dispose() { }
    }
}

/// <summary>
/// QA-05 (01 §3.4): the default folders of the stores replaced by one temporary folder for a harness run — the technique
/// of the phase 2 harness (<c>ScenarioScreenshots.CaptureHubPages</c>) — so nothing of the user's is read or written even
/// by a code path that falls back to a default: <see cref="TrackMapStore.DefaultDirectory"/>,
/// <see cref="RefuelRateStore.DefaultDirectory"/>, <see cref="TelemetryRecorder.DefaultDirectory"/> and the live history
/// folder of the host (<see cref="RaceControlHost.DefaultJournalRoot"/>). <see cref="Dispose"/> restores the previous values
/// and deletes the folder. Process-wide: one run at a time.
/// </summary>
internal sealed class HarnessDirectories : IDisposable
{
    private readonly string _maps, _refuel, _recordings, _journal;
    private bool _disposed;

    private HarnessDirectories(string root)
    {
        Root = root;
        _maps = TrackMapStore.DefaultDirectory;
        _refuel = RefuelRateStore.DefaultDirectory;
        _recordings = TelemetryRecorder.DefaultDirectory;
        _journal = RaceControlHost.DefaultJournalRoot;
        TrackMapStore.DefaultDirectory = Path.Combine(root, "trackmaps");
        RefuelRateStore.DefaultDirectory = Path.Combine(root, "appdata");
        TelemetryRecorder.DefaultDirectory = Path.Combine(root, "recordings");
        RaceControlHost.DefaultJournalRoot = Path.Combine(root, "live");
    }

    /// <summary>The temporary folder of the run (under %TEMP%\ApexHUD.VisualTest).</summary>
    public string Root { get; }

    public static HarnessDirectories Redirect(string tag)
    {
        string root = Path.Combine(Path.GetTempPath(), "ApexHUD.VisualTest", $"{tag}-{Environment.ProcessId}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        return new HarnessDirectories(root);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        TrackMapStore.DefaultDirectory = _maps;
        RefuelRateStore.DefaultDirectory = _refuel;
        TelemetryRecorder.DefaultDirectory = _recordings;
        RaceControlHost.DefaultJournalRoot = _journal;
        try { Directory.Delete(Root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}

/// <summary>
/// The phase 3 data path of the harness, deterministic and on the caller's thread: simulator frames at 60 Hz →
/// <see cref="SnapshotBuilder.Build"/> with <see cref="BuildOptions.EmitRaceEvents"/> (default heavy interval of the app)
/// → drafts and gaps into the <see cref="RaceEventChannel"/> with the service's stamp (the static parts of
/// <see cref="TelemetryService"/>: <c>WriteFrameEvents</c>, <c>CreateGapDraft</c>) → <see cref="HistoryEngine"/>
/// processed synchronously (its thread is never started) → <see cref="RaceControlComposer"/>. What the service does on an
/// outage is mirrored: a frozen source turns the live sample Stale after <see cref="StaleAfterSeconds"/>, an exited one
/// Lost; the first frame after it closes the gap (SourceStale, or Reconnect with a new connection id).
/// Without <see cref="PipelineOptions.Strategy"/> there is no strategy engine (QA-13): strategy columns stay «—». With it
/// (QA-05) the <see cref="StrategyEngine"/> of MATH-02 runs on the caller's thread on a <see cref="SimClock"/> (its own
/// debounce and minimum interval decide when it computes, 05 §8), stepped every
/// <see cref="PipelineOptions.StrategyEverySeconds"/> of simulator time and before a scene frame (<see cref="Frame"/>).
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
    private readonly PipelineOptions _options;
    private readonly StrategyEngine? _strategy;
    private readonly long _strategyEvery;
    private long _frames;
    private int _connection = 1;
    private LiveRaceSample? _sample, _lastBuilderSample;
    private double _lastTx = double.NaN;
    private int _lastTxSessionNum, _lastTxConnection = 1;
    private bool _outageStale, _outageLost, _exited;
    private double _frozenSince = double.NaN;

    public RaceControlPipeline(string scenarioId) : this(scenarioId, null) { }

    public RaceControlPipeline(string scenarioId, PipelineOptions? options)
    {
        _options = options ?? new PipelineOptions();
        var def = scenarioId.StartsWith("SC-", StringComparison.Ordinal) ? EnduranceScenarios.Get(scenarioId) : ScenarioLibrary.Create(scenarioId);
        ScenarioId = scenarioId;
        Sim = def.Create();
        Clock = new SimClock(() => _frames, CaptureContext.FixedWallClock);
        var live = new LiveView(this);
        History = new HistoryEngine(_channel, new HistoryEngineOptions
        {
            OnFault = (m, ex) => Faults.Add(m + ": " + ex.Message),
            LiveSample = _options.AutoOwnEntry ? live : null,
            Journal = _options.Journal?.Invoke(Clock),
        });
        if (_options.Strategy)
        {
            _strategy = new StrategyEngine(History, live, StrategySettings.Default, Clock, logError: (m, ex) => Faults.Add("strategy: " + m + ": " + ex.Message));
            _strategyEvery = Math.Max(1, (long)Math.Round(_options.StrategyEverySeconds * RaceSimulator.Hz));
        }
        _channel.BeginGeneration(Generation);
    }

    public string ScenarioId { get; }
    public RaceSimulator Sim { get; }
    public HistoryEngine History { get; }

    /// <summary>The strategy engine (null without <see cref="PipelineOptions.Strategy"/>).</summary>
    public StrategyEngine? Strategy => _strategy;

    /// <summary>Simulator time as a <see cref="TimeProvider"/> (strategy schedule, journal).</summary>
    public SimClock Clock { get; }

    public HistorySpace Space => _options.Space;
    public List<string> Faults { get; } = new();
    public double SimSeconds => _frames / RaceSimulator.Hz;
    public long Frames => _frames;
    public LiveRaceSample? Sample => _sample;
    public ulong ChannelDropped => _channel.DroppedTotal;

    /// <summary>Runs <paramref name="frames"/> more simulator frames (the UI load of PERF-03 steps one at a time).</summary>
    public void Advance(int frames) => RunTo((_frames + frames) / RaceSimulator.Hz);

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
            if (_strategy != null && _frames % _strategyEvery == 0)
            {
                Drain();
                _strategy.Step();
            }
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

    /// <summary>The harness picked the own entry with the user command <see cref="SetOwnEntry"/> (false: the router did, DL-042).</summary>
    public bool OwnPickedByCommand { get; private set; }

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
            if (History.Current?.OwnEntryId == e.EntryId)
            {
                OwnPickedAt = SimSeconds;
                OwnPickedByCommand = true;
            }
            return;
        }
    }

    /// <summary>A frame of the history and the strategy as they are now (no strategy step: cheap, for run conditions).</summary>
    public RaceControlFrame Compose() => _composer.Compose(_sample, History.Current, _strategy?.Current, History.Version);

    /// <summary>
    /// The frame of a scene: the channel drained and, with the strategy, one strategy step first (it computes when its
    /// schedule allows: at most once a second of simulator time, 05 §8), then <see cref="Compose"/>.
    /// </summary>
    public RaceControlFrame Frame()
    {
        Drain();
        _strategy?.Step();
        return Compose();
    }

    private RaceEventSource Stamp => new(Generation, _connection, 0, _options.Space, ReplayMode.NotReplay);

    /// <summary>The live sample slot as the host gives it to the history and the strategy (05 §2).</summary>
    private sealed class LiveView(RaceControlPipeline owner) : ILiveRaceSampleView
    {
        public LiveRaceSample? Current => owner._sample;
    }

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
        _strategy?.Dispose();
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

    /// <summary>The UI clock of the views in the harness (freeze, focus holds, S-01 ages): fixed.</summary>
    public static readonly TimeSpan UiClock = TimeSpan.FromHours(1);

    public CaptureStage(CaptureSize size, DensityMode density, WorkspaceId workspace, IRaceCommandSink sink, TrackMapStore maps)
    {
        _size = size;
        Shell = new ShellViewModel(workspace, density);
        Window = new RaceControlWindow(Shell, () => null, null, _ => [MonitorOf(size)]);
        PitWall = new PitWallViewModel(sink, new FixedTimeProvider(CaptureContext.FixedWallClock), zone: TimeZoneInfo.Utc);
        var uiClock = UiClock;

        // The registration INT-01 will do in RaceControlHost (05 §12): the same three calls
        Window.SetSectionView(SectionId.LiveTiming, () => new LiveTimingView(Window.Shell, sink, clock: () => uiClock));
        PitWallView.Register(Window, PitWall);
        Charts = RaceChartViews.Register(Window, maps);
    }

    private CaptureStage(CaptureSize size, RaceControlSettings settings, IRaceCommandSink sink, TrackMapStore maps)
    {
        _size = size;
        Settings = settings;
        // As RaceControlWindowFactory.Create (INT-01): the shell from the settings, Pit Wall, the Strategist workspace with one
        // ChartWorkspace, the track maps and the UI clock, the recording status with its switch on the command path. The
        // placement callbacks are not wired: nothing of the user's is read or saved.
        Shell = settings.CreateShell();
        Window = new RaceControlWindow(Shell, () => null, null, _ => [MonitorOf(size)]);
        PitWall = new PitWallViewModel(sink, new FixedTimeProvider(CaptureContext.FixedWallClock), zone: TimeZoneInfo.Utc);
        PitWallView.Register(Window, PitWall);
        Charts = new ChartWorkspace();
        Focus = StrategistWorkspace.Register(Window, Charts, sink, maps, () => UiClock);
        Recording = RecordingStatusPanel.Install(Window, sink, settings);
    }

    /// <summary>
    /// QA-05: the whole window as the host builds it (<c>RaceControlWindowFactory.Create</c>, INT-01) for <paramref name="view"/>:
    /// workspace, density, UI scale and recording setting go through <see cref="RaceControlSettings"/>.
    /// </summary>
    public static CaptureStage ForWindow(ViewSpec view, IRaceCommandSink sink, TrackMapStore maps)
    {
        var settings = new RaceControlSettings
        {
            WorkspaceId = view.Workspace,
            DensityMode = view.Density,
            UiScale = view.UiScale,
            HistoryRecordingMode = view.Recording,
        };
        return new CaptureStage(view.Size, settings, sink, maps);
    }

    /// <summary>The fake monitor of the scene: its size in DIP, whatever the screens of this machine are (DL-024).</summary>
    private static MonitorInfo MonitorOf(CaptureSize size) =>
        new("CAPTURE", new Rect(0, 0, size.DipWidth, size.DipHeight), new Rect(0, 0, size.DipWidth, size.DipHeight), true, size.PixelWidth, size.PixelHeight);

    public RaceControlWindow Window { get; }
    public ShellViewModel Shell { get; }
    public PitWallViewModel PitWall { get; }
    public ChartWorkspace Charts { get; }

    /// <summary>QA-05 window: the settings the shell was made from; null for the sections stage.</summary>
    public RaceControlSettings? Settings { get; }

    /// <summary>QA-05 window: the focus of UI-04 (S-01 in the strip); null for the sections stage.</summary>
    public TeamFocus? Focus { get; }

    /// <summary>QA-05 window: the recording status of UI-09 in the status line; null for the sections stage.</summary>
    public RecordingStatusPanel? Recording { get; }

    /// <summary>The scene size.</summary>
    public CaptureSize Size => _size;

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

    internal sealed record StateCheck(string What, Func<CaptureStage, bool> Ok, Func<CaptureStage, string> Observed);

    internal static StateCheck State(string what, Func<CaptureStage, bool> ok, Func<CaptureStage, string> observed) => new(what, ok, observed);

    /// <summary>Draws one scene and writes its checks. Returns false when the scene was skipped by the filter.</summary>
    internal static bool Shot(CaptureContext ctx, string name, string description, RaceControlPipeline? p, RaceControlFrame? frame,
        CaptureSize size, DensityMode density, WorkspaceId workspace, Action<CaptureStage>? setup = null, params StateCheck[] states) =>
        Shot(ctx, name, description, p, frame, new ViewSpec(size, density, workspace), setup, states);

    /// <summary>Draws one scene of <paramref name="view"/> and writes its checks. False when the filter skipped it.</summary>
    internal static bool Shot(CaptureContext ctx, string name, string description, RaceControlPipeline? p, RaceControlFrame? frame,
        ViewSpec view, Action<CaptureStage>? setup = null, params StateCheck[] states)
    {
        if (!ctx.Wants(name)) return false;
        var r = ctx.Report;
        r.Line("SCENE " + name + " — " + description);
        r.Line("  data: " + DataLine(p, frame));
        if (ctx.Mode == CaptureMode.Window && p != null && frame != null) r.Line("  strategy: " + StrategyLine(frame));
        r.Line("  view: " + view);
        if (p != null && frame != null) ctx.EnsureTrackMap(p, frame);

        using var stage = ctx.Stage(view, p?.History ?? (IRaceCommandSink)new NoHistory());
        stage.Attach(frame);
        if (setup != null)
        {
            setup(stage);
            stage.Settle();
        }
        var image = stage.Render();
        string file = Path.Combine(ctx.OutputDir, ctx.FilePrefix + name + ".png");
        CaptureStage.Save(image, file);
        var size = view.Size;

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
        if (ctx.Mode == CaptureMode.Window) WindowScenes.Checks(ctx, stage, view, frame);
        r.Line("");
        return true;
    }

    private static string DataLine(RaceControlPipeline? p, RaceControlFrame? frame)
    {
        if (p == null) return "none (no race)";
        string own = frame?.History?.OwnEntryId is { } id
            ? "#" + frame.History.EntryAt(id)?.Identity.CarNumber + (p.OwnPickedByCommand
                ? string.Create(CultureInfo.InvariantCulture, $" picked by the user command SetOwnEntry at {p.OwnPickedAt:0.0} s")
                : " assigned automatically from PlayerCarIdx (OwnEntryAssigned, DL-042)")
            : "not known";
        return string.Create(CultureInfo.InvariantCulture,
            $"{p.ScenarioId} «{p.Sim.GetType().Name}» at {p.SimSeconds:0} s simulator time, space {p.Space}, session time {frame?.SessionTime:0.0} s, frame #{frame?.FrameSeq}, history v{frame?.HistoryVersion}, {frame?.Rows.Length} rows, our team {own}");
    }

    private static string StrategyLine(RaceControlFrame f)
    {
        if (f.Strategy is not { } s) return "no snapshot yet";
        int entries = s.Entries.Count(e => e != null), net = s.Entries.Count(e => e is { NetPosition.IsKnown: true });
        int alerts = f.Alerts.IsDefault ? 0 : f.Alerts.Length;
        return string.Create(CultureInfo.InvariantCulture,
            $"v{f.StrategyVersion} at session time {s.SessionTime:0.0} s{(s.IsStale ? " (stale)" : "")}, {entries} entries, net position known for {net}, {alerts} alert(s)");
    }

    internal static void Report(CaptureReport r, IReadOnlyList<LayoutFinding> all, LayoutFindingKind kind, string what)
    {
        var list = all.Where(f => f.Kind == kind).ToList();
        r.Check(list.Count == 0, what, list.Count == 0 ? "none found" :
            list.Count + ": " + string.Join(" | ", list.Take(8).Select(f => f.Where + " " + f.Detail)) + (list.Count > 8 ? " | …" : ""));
    }

    /// <summary>The freshness text of the status line: the S-01 chip in the whole window (UI-04), the shell's chip otherwise.</summary>
    internal static string StatusText(CaptureStage s) => s.Focus?.Overview is { } overview ? overview.ViewModel.Freshness : s.Window.StatusChipText.Text;

    internal static bool AnyText(CaptureStage s, string text) =>
        s.Find<TextBlock>().Any(t => t.Text.Contains(text, StringComparison.Ordinal));

    // ---------------------------------------------------------------- scenes

    /// <summary>10 §10: no race — the empty state, no zeros.</summary>
    internal static void Empty(CaptureContext ctx)
    {
        Shot(ctx, "empty-no-race", "пустое состояние: нет гонки (12 §8)", null, null, FullHd, DensityMode.Comfortable, WorkspaceId.Strategist, null,
            State("empty state «Нет гонки» shown", s => s.Window.EmptyState.Visibility == Visibility.Visible && s.Window.EmptyStateTitle.Text == ShellViewModel.NoRaceTitle,
                s => s.Window.EmptyStateTitle.Text));
    }

    /// <summary>12 §8 «качество данных: устарело, потеряно, разрыв истории» on SC-10 (exit 40–50 s, freeze 80–100 s).</summary>
    internal static void Quality(CaptureContext ctx)
    {
        if (!ctx.WantsAny("quality-")) return;
        using var p = ctx.Pipeline("SC-10");
        p.RunTo(45);
        var lost = p.Frame();
        Shot(ctx, "quality-lost", "источник потерян: iRacing закрыт (SC-10, 40–50 с)", p, lost, FullHd, DensityMode.Comfortable, WorkspaceId.Strategist, null,
            State("data freshness Lost", _ => lost.Summary.DataFreshness == Freshness.Lost, _ => lost.Summary.DataFreshness.ToString()),
            State("status strip says the data are lost", s => StatusText(s).Length > 0, StatusText));
        p.RunTo(95);
        var stale = p.Frame();
        Shot(ctx, "quality-stale", "данные устарели: источник завис (SC-10, 80–100 с)", p, stale, FullHd, DensityMode.Comfortable, WorkspaceId.Strategist, null,
            State("data freshness Stale", _ => stale.Summary.DataFreshness == Freshness.Stale, _ => stale.Summary.DataFreshness.ToString()),
            State("status strip", s => StatusText(s).Length > 0, StatusText));
        p.RunTo(300);
        var gaps = p.Frame();
        Shot(ctx, "quality-gaps", "разрывы наблюдения в истории после обоих сбоев (SC-10, 300 с)", p, gaps, FullHd, DensityMode.Comfortable, WorkspaceId.Strategist, null,
            State("two observation gaps in the history", _ => gaps.Summary.GapCount >= 2, _ => gaps.Summary.GapCount + " gap(s), freshness " + gaps.Summary.DataFreshness),
            State("rows carry the history-gap warning", _ => gaps.Rows.Any(r => (r.Quality.Warnings & RowWarnings.HistoryGap) != 0),
                _ => gaps.Rows.Count(r => (r.Quality.Warnings & RowWarnings.HistoryGap) != 0) + " of " + gaps.Rows.Length + " rows"));
        Shot(ctx, "quality-gaps-analysis", "разрывы на графиках стинтов и темпа (Анализ)", p, gaps, FullHd, DensityMode.Comfortable, WorkspaceId.Analysis);
    }

    /// <summary>12 §8 «поздний вход с частичной историей» on SC-09 (first frame when the leader is on lap 40).</summary>
    internal static void LateJoin(CaptureContext ctx)
    {
        if (!ctx.WantsAny("late-join")) return;
        using var p = ctx.Pipeline("SC-09");
        p.RunTo(900);
        var f = p.Frame();
        Shot(ctx, "late-join", "поздний вход: история с середины гонки, «≥» и «—» (SC-09)", p, f, FullHd, DensityMode.Comfortable, WorkspaceId.Strategist, null,
            State("coverage starts after the race start", _ => double.IsFinite(f.Summary.CoverageStartSessionTime) && f.Summary.CoverageStartSessionTime > 0,
                _ => string.Create(CultureInfo.InvariantCulture, $"coverage from {f.Summary.CoverageStartSessionTime:0.0} s")),
            State("rows marked partial history", _ => f.Rows.Any(r => (r.Quality.Warnings & RowWarnings.PartialHistory) != 0),
                _ => f.Rows.Count(r => (r.Quality.Warnings & RowWarnings.PartialHistory) != 0) + " of " + f.Rows.Length + " rows"));
        Shot(ctx, "late-join-timing", "поздний вход: полный тайминг", p, f, FullHd, DensityMode.Comfortable, WorkspaceId.Timing);
    }

    /// <summary>12 §8 «ручные отметки всех видов» and the Pending mark (10 §5.3) on SC-24 (2-hour team race with stops).</summary>
    internal static void Marks(CaptureContext ctx)
    {
        if (!ctx.WantsAny("mark-", "marks-")) return;
        using var p = ctx.Pipeline("SC-24");
        bool found = p.RunTo(7200, f => f.Queue.Active.Any(c => c.Phase == CardPhase.InStall && !c.HasObservation));
        if (!found)
            ctx.Report.NotRunScene("mark-pending", "SC-24 had no car in its stall before 2 h");
        else
        {
            var f = p.Frame();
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
            p.Drain(); // the history applies it: memory only — the Simulation space is never written (D-13)
            var applied = p.Frame();
            Shot(ctx, "mark-memory-only", "та же отметка после применения историей: только в памяти (пространство Simulation не пишется, D-13)", p, applied, FullHd,
                DensityMode.Comfortable, WorkspaceId.PitWall, null,
                State("the history holds the mark", _ => applied.Observations.Any(o => o.EntryId == key.EntryId && o.VisitNumber == key.VisitNumber),
                    _ => applied.Observations.Length + " observation(s)"));
        }

        if (!ctx.WantsAny("marks-all")) return;
        p.RunTo(5400);
        var before = p.Frame();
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
        using (var input = ctx.Stage(new ViewSpec(FullHd, DensityMode.Comfortable, WorkspaceId.PitWall), p.History))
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
        var after = p.Frame();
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
    internal static void Endurance(CaptureContext ctx)
    {
        if (!ctx.WantsAny("no-data", "pitwall", "strategist", "timing", "analysis", "engineer", "maximized", "stints-24h")) return;
        using var p = ctx.Pipeline("SC-14");
        var sw = Stopwatch.StartNew();
        p.RunTo(20);
        var early = p.Frame();
        Shot(ctx, "no-data-start", "данных ещё нет: первые 20 с гонки, «—» вместо нулей", p, early, FullHd, DensityMode.Comfortable, WorkspaceId.Strategist, null,
            State("no row has a last lap yet (shown «—»)", _ => early.Rows.Length > 0 && early.Rows.All(r => !r.LastLap.IsKnown),
                _ => early.Rows.Count(r => r.LastLap.IsKnown) + " of " + early.Rows.Length + " rows with a last lap"));

        if (ctx.WantsAny("pitwall-queue"))
        {
            bool queue = p.RunTo(7200, f => f.Queue.Active.Length == ObservationQueueView.MaxActiveCards && f.Queue.MoreCount >= 1);
            if (!queue) ctx.Report.NotRunScene("pitwall-queue-more", "SC-14 had no moment with three active cards and more before 2 h");
            else
            {
                var q = p.Frame();
                Shot(ctx, "pitwall-queue-more", "Pit Wall: очередь из трёх машин и «ещё N» (SC-14)", p, q, FullHd, DensityMode.Comfortable, WorkspaceId.PitWall, null,
                    State("three cards and «ещё N»", s => s.PitWall.Cards.Count == 3 && s.PitWall.HasMore, s => s.PitWall.Cards.Count + " cards, «" + s.PitWall.MoreText + "»"));
            }
        }

        p.RunTo(7200);
        var h2 = p.Frame();
        ctx.Report.Line(string.Create(CultureInfo.InvariantCulture, $"(SC-14 to 2 h: {sw.Elapsed.TotalSeconds:0} s wall time, channel losses {p.ChannelDropped}, history faults {p.Faults.Count})"));
        ctx.Report.Line("");
        if (ctx.Mode == CaptureMode.Window)
        {
            // QA-05: 12 §8, 10 §12, UX-17 — every size and density, 150 % both ways, the maximized window of UX-01
            foreach (var (name, view, what) in WindowScenes.StrategistViews)
                Shot(ctx, name, "Стратег, SC-14 на 2 ч · " + what, p, h2, view);
        }
        else
        {
            foreach (var size in DensitySizes)
                foreach (var density in new[] { DensityMode.Compact, DensityMode.Comfortable, DensityMode.Large })
                    Shot(ctx, $"strategist-{size.Label}-{density.ToString().ToLowerInvariant()}", "Стратег, SC-14 на 2 ч", p, h2, size, density, WorkspaceId.Strategist);
            Shot(ctx, "strategist-3440x1440-comfortable", "Стратег на 3440 × 1440 (12 §8)", p, h2, UltraWide, DensityMode.Comfortable, WorkspaceId.Strategist);
        }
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
        var d24 = p.Frame();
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
    internal static void NotRunYet(CaptureContext ctx)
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

/// <summary>
/// QA-05: the scenes of 12 §8 in the whole window. The groups of QA-13 run again in <see cref="CaptureMode.Window"/>
/// (the real registration, the strategy, the automatic own entry), plus the recording status with an unsaved mark
/// (<see cref="Recording"/>) and the Strategist at every size and density of 12 §8 and 10 §12
/// (<see cref="StrategistViews"/>). Every scene gets the window checks (<see cref="Checks"/>).
/// </summary>
internal static class WindowScenes
{
    public static readonly CaptureSize Uhd = new(3840, 2160);

    /// <summary>1920 × 1080 minus the taskbar and the caption: the maximized window of UX-01 (10 §2.4, ≈ 1001 DIP).</summary>
    public static readonly CaptureSize FullHdMaximized = new(1920, 1001);

    public static readonly IReadOnlyList<Action<CaptureContext>> All =
        [Scenes.Empty, Scenes.Quality, Scenes.LateJoin, Scenes.Marks, Recording, Scenes.Endurance];

    /// <summary>
    /// The Strategist scenes (12 §8, 10 §12, UX-16, UX-17): 1920 × 1080, 2560 × 1440 and 3840 × 2160 in Compact,
    /// Comfortable and Large; 3840 × 2160 at Windows 150 % in each density (2560 × 1440 DIP at 144 dpi, no system DPI
    /// change); 3840 × 2160 with the window's own UI scale 150 % (the hint of 10 §12 for 4K at Windows 100 %); 3440 × 1440;
    /// the maximized 1920 × 1001 of UX-01 in Compact and Comfortable.
    /// </summary>
    public static readonly IReadOnlyList<(string Name, ViewSpec View, string What)> StrategistViews = BuildStrategistViews();

    private static List<(string, ViewSpec, string)> BuildStrategistViews()
    {
        var list = new List<(string, ViewSpec, string)>();
        DensityMode[] densities = [DensityMode.Compact, DensityMode.Comfortable, DensityMode.Large];
        foreach (var size in new[] { Scenes.FullHd, Scenes.Qhd, Uhd })
            foreach (var d in densities)
                list.Add(($"strategist-{size.Label}-{Lower(d)}", new ViewSpec(size, d, WorkspaceId.Strategist), "разрешение и плотность (12 §8)"));
        foreach (var d in densities)
            list.Add(($"strategist-{Scenes.Uhd150.Label}-{Lower(d)}", new ViewSpec(Scenes.Uhd150, d, WorkspaceId.Strategist), "4K, масштаб Windows 150 %"));
        list.Add(("strategist-3840x2160-comfortable-ui150", new ViewSpec(Uhd, DensityMode.Comfortable, WorkspaceId.Strategist, UiScale: 150),
            "4K при Windows 100 %, масштаб окна 150 % (10 §12)"));
        list.Add(("strategist-3440x1440-comfortable", new ViewSpec(Scenes.UltraWide, DensityMode.Comfortable, WorkspaceId.Strategist), "3440 × 1440 (12 §8)"));
        foreach (var d in new[] { DensityMode.Compact, DensityMode.Comfortable })
            list.Add(($"strategist-{FullHdMaximized.Label}-{Lower(d)}", new ViewSpec(FullHdMaximized, d, WorkspaceId.Strategist), "развёрнутое окно 1920 × 1080 (UX-01)"));
        return list;
    }

    private static string Lower(DensityMode d) => d.ToString().ToLowerInvariant();

    /// <summary>
    /// UX-01 (10 §8, AC-UX-01) is a threshold only for the Strategist at 1920 × 1080 fullscreen or maximized (1001 DIP) in
    /// Compact or Comfortable at 100 %: there a missing answer fails the scene; elsewhere it is listed as a warning.
    /// </summary>
    public static bool Ux01Applies(ViewSpec v) =>
        v.Workspace == WorkspaceId.Strategist && v.Size.PixelWidth == 1920 && v.Size.PixelHeight is 1080 or 1001
        && v.Size.ScalePercent == 100 && v.UiScale == 100 && v.Density is DensityMode.Compact or DensityMode.Comfortable;

    /// <summary>
    /// UX-01 of a scene with the panel <paramref name="maximizedSlot"/> maximized: never — a chart the user deliberately
    /// maximized may hide the other panels (DL-065, 10 §12); the window sizes of <see cref="Ux01Applies(ViewSpec)"/> otherwise.
    /// </summary>
    public static bool Ux01Applies(ViewSpec v, string? maximizedSlot) => maximizedSlot == null && Ux01Applies(v);

    /// <summary>The window checks of a scene (signs, not acceptance; AGENTS.md §5).</summary>
    internal static void Checks(CaptureContext ctx, CaptureStage stage, ViewSpec view, RaceControlFrame? frame)
    {
        var r = ctx.Report;
        var text = CaptureChecks.InspectText(stage.Host, out var stats);
        Scenes.Report(r, text, LayoutFindingKind.ProportionalDigits, "numbers have tabular digits (one advance for 0–9, UX-10)");
        Scenes.Report(r, text, LayoutFindingKind.SmallText, string.Create(CultureInfo.InvariantCulture,
            $"text ≥ {CaptureChecks.MinLabelPx:0} px with the UI scale (UX-07)"));
        r.Line(string.Create(CultureInfo.InvariantCulture,
            $"           text: {stats.Runs} glyph runs, smallest {stats.MinPx:0.##} px; numbers: {stats.NumericRuns} runs, {stats.DecidedRuns} with two or more different digits checked"));

        var grids = stage.Find<TimingGrid>();
        if (grids.Count > 0)
        {
            var tokens = grids.Select(g => CaptureChecks.GridSizes(g, stage.Host)).ToList();
            r.Check(tokens.All(t => t.Ok), "Live Timing sizes: data ≥ 12, secondary ≥ 11, captions ≥ 10 px (UX-07, AC-UX-04)",
                string.Join("; ", tokens.Select(t => t.Text)));
        }

        var answers = CaptureChecks.Answers(stage.Host);
        if (view.Workspace == WorkspaceId.Strategist && frame != null)
        {
            if (stage.Shell.MaximizedSlot is { } maximized)
                r.Line("           answers Q1–Q8: not checked — chart deliberately maximized (" + maximized + ", DL-065)");
            else if (Ux01Applies(view, stage.Shell.MaximizedSlot))
                Scenes.Report(r, answers, LayoutFindingKind.AnswerHidden, "answers Q1–Q8 visible without scrolling (UX-01; Q7 absent in the MVP)");
            else if (answers.Count > 0)
                r.Warn("answers Q1–Q8 at this size (UX-01 is measured at 1920 × 1080)", string.Join(" | ", answers.Take(8).Select(f => f.Where + " " + f.Detail)));
            else
                r.Line("           answers Q1–Q8 (Q7 absent): all visible without scrolling");
        }

        var charts = stage.Find<PaceChart>();
        if (charts.Count > 0)
        {
            int max = charts.SelectMany(c => c.DrawnPointCounts).DefaultIfEmpty(0).Max();
            r.Check(max <= ChartDecimation.MaxPointsPerSeries, "pace chart ≤ 2 000 points per series (B-11)",
                string.Create(CultureInfo.InvariantCulture, $"largest series {max} points in {charts.Count} chart(s)"));
        }

        bool strip = stage.Focus?.Overview != null && stage.Recording != null;
        r.Check(strip, "S-01 and the recording status in the window strip (UI-04, UI-09)",
            (stage.Focus?.Overview != null ? "S-01 «" + stage.Focus.Overview.ViewModel.Freshness + "»" : "no S-01")
            + " · " + (stage.Recording != null ? "запись «" + stage.Shell.Recording.StatusText + "»" : "no recording status"));
    }

    /// <summary>
    /// 12 §8 «статус записи и несохранённая отметка (Pending, Failed)» on SC-24 in the Live space with the journal of HIST-06
    /// (recording on, the manifests in the run's temporary folder, segment files in memory): first the journal writes; then
    /// the «disk» fails (<see cref="HarnessJournalFiles.Failing"/>), a mark is pressed on a car in its stall and the history
    /// applies it — the mark is Failed and the timeline is memory-only (06 §14.2, §14.3). Nothing is drawn as a mock-up.
    /// </summary>
    internal static void Recording(CaptureContext ctx)
    {
        if (!ctx.WantsAny("recording-", "mark-failed")) return;
        var files = new HarnessJournalFiles();
        string root = Path.Combine(ctx.Scratch ?? Path.Combine(Path.GetTempPath(), "ApexHUD.VisualTest"), "live-" + Guid.NewGuid().ToString("N"));
        using var p = ctx.Pipeline("SC-24", new PipelineOptions
        {
            Space = HistorySpace.Live,
            Journal = clock => new HistoryJournalOptions
            {
                LiveRoot = root,
                InitialMode = HistoryRecordingMode.LiveRaces,
                Time = clock,
                Writer = new JournalWriterOptions { OpenFile = files.Open },
            },
        });
        var full = new ViewSpec(Scenes.FullHd, DensityMode.Comfortable, WorkspaceId.Strategist, Recording: HistoryRecordingMode.LiveRaces);
        p.RunTo(1800);
        var on = p.Frame();
        Scenes.Shot(ctx, "recording-on", "статус записи: запись вкл, журнал пишется (Live, SC-24, 30 мин)", p, on, full, null,
            Scenes.State("the history records (RecordingState.Recording)", _ => on.Recording.State == RecordingState.Recording,
                _ => on.Recording.State + " " + on.Recording.MemoryOnlyReason + string.Create(CultureInfo.InvariantCulture, $", journal {files.BytesWritten} bytes in {files.Opened} segment(s)")),
            Scenes.State("status line «пишется на диск»", s => s.Shell.Recording.StatusText == RecordingStatusViewModel.RecordingText, s => s.Shell.Recording.StatusText),
            Scenes.State("the switch is on", s => s.Shell.Recording.IsRecordingRequested, s => s.Shell.Recording.RequestedMode.ToString()));

        if (!ctx.WantsAny("mark-failed", "recording-memory-only")) return;
        bool found = p.RunTo(7200, f => f.Queue.Active.Any(c => c.Phase == CardPhase.InStall && !c.HasObservation));
        if (!found)
        {
            ctx.Report.NotRunScene("mark-failed", "SC-24 had no car in its stall between 30 min and 2 h");
            return;
        }
        var before = p.Frame();
        var card = before.Queue.Active.First(c => c.Phase == CardPhase.InStall && !c.HasObservation);
        var key = new VisitKey(card.EntryId, card.VisitNumber);
        files.Failing = true; // the disk is full from now on
        using (var input = ctx.Stage(new ViewSpec(Scenes.FullHd, DensityMode.Comfortable, WorkspaceId.PitWall, Recording: HistoryRecordingMode.LiveRaces), p.History))
        {
            input.Attach(before);
            input.PitWall.FocusCard(key);
            input.PitWall.PressOnCard(key, ObservationKind.FourTyres); // the user's path: the command goes to the history
        }
        p.Drain(); // the history applies it, the journal fails to write it
        var failed = p.Frame();
        var mark = failed.Observations.FirstOrDefault(o => o.EntryId == key.EntryId && o.VisitNumber == key.VisitNumber);
        Scenes.Shot(ctx, "mark-failed", "диск отказал: отметка Failed «не сохранено», история только в памяти (06 §14.2, §14.3)", p, failed,
            full with { Workspace = WorkspaceId.PitWall }, null,
            Scenes.State("the history holds the mark", _ => mark != null, _ => failed.Observations.Length + " observation(s)"),
            Scenes.State("the mark is Failed in the history", _ => mark != null && failed.History?.Runtime.DurabilityOf(mark.ObservationId) == DurabilityState.Failed,
                _ => mark == null ? "no mark" : (failed.History?.Runtime.DurabilityOf(mark.ObservationId).ToString() ?? "no history")),
            Scenes.State("Pit Wall shows it Failed", s => PitWallViewModel.SaveOf(s.PitWall.ObservationOf(key)) == SaveSign.Failed,
                s => PitWallViewModel.SaveOf(s.PitWall.ObservationOf(key)).ToString()),
            Scenes.State("the caption says it is not saved", s => Scenes.AnyText(s, "не сохранено"), s => Scenes.AnyText(s, "не сохранено") ? "«не сохранено …» on screen" : "caption not found"),
            Scenes.State("the timeline is memory-only with a disk reason", _ => failed.Recording.State == RecordingState.MemoryOnly && failed.Recording.MemoryOnlyReason != MemoryOnlyReason.NotLiveSpace,
                _ => failed.Recording.State + " " + failed.Recording.MemoryOnlyReason + ", unsaved " + failed.Recording.UnsavedObservations));
        Scenes.Shot(ctx, "recording-memory-only", "статус записи после отказа диска: «только память · …» и несохранённые отметки (Стратег)", p, failed, full, null,
            Scenes.State("status line «только память · …»", s => s.Shell.Recording.StatusText.StartsWith(RecordingStatusViewModel.MemoryOnlyPrefix, StringComparison.Ordinal),
                s => s.Shell.Recording.StatusText),
            Scenes.State("unsaved marks counted", _ => failed.Recording.UnsavedObservations >= 1, _ => failed.Recording.UnsavedObservations + " unsaved"));
    }
}

/// <summary>Counts of <see cref="CaptureChecks.InspectText"/>.</summary>
public readonly record struct TextStats(int Runs, int NumericRuns, int DecidedRuns, double MinPx);

/// <summary>
/// QA-05: the window checks of 12 §8 and 10 §8 on what is really drawn — the glyph runs of every visual (TextBlocks,
/// the cells of the table drawn in <c>OnRender</c>, chart labels):
/// <list type="bullet">
/// <item>tabular digits (UX-10, AC-UX-07): in a run that is mostly digits, every digit 0–9 has one advance width;</item>
/// <item>text size (UX-07, AC-UX-04): every run ≥ 10 px in effective pixels — em size times the scale of the visual
/// within the window (UI scale 80…200 % included); the table's own tokens: data ≥ 12, secondary ≥ 11, captions ≥ 10;</item>
/// <item>the answers Q1–Q8 of UX-01 (AC-UX-01): visible, inside the window and their slot, not in a scroll viewer, no
/// scroll viewer scrolled; Q7 (Advanced) absent.</item>
/// </list>
/// Contrast is a unit test of the tokens (ThemeTokenTests, UI-01), not a harness check.
/// </summary>
public static class CaptureChecks
{
    /// <summary>UX-07 (10 §8): labels ≥ 10 px, secondary ≥ 11 px, data ≥ 12 px at 100 %.</summary>
    public const double MinLabelPx = 10, MinSecondaryPx = 11, MinDataPx = 12;

    /// <summary>Rounding of em sizes and advances.</summary>
    public const double SizeTolerance = 0.05, AdvanceToleranceEm = 0.005;

    /// <summary>Whether digit advances (in em) are one width: max − min ≤ <paramref name="toleranceEm"/>.</summary>
    public static bool AdvancesAreTabular(IReadOnlyCollection<double> advancesEm, double toleranceEm = AdvanceToleranceEm) =>
        advancesEm.Count == 0 || advancesEm.Max() - advancesEm.Min() <= toleranceEm;

    /// <summary>A run is a number when more than half of its non-space characters are digits.</summary>
    public static bool LooksNumeric(int digits, int nonSpace) => digits > 0 && digits * 2 > nonSpace;

    /// <summary>Effective pixel size of text of <paramref name="emSize"/> DIP drawn at <paramref name="scale"/>.</summary>
    public static double EffectivePx(double emSize, double scale) => emSize * scale;

    /// <summary>Whether text of <paramref name="px"/> effective pixels reaches <paramref name="minimum"/>.</summary>
    public static bool BigEnough(double px, double minimum) => px >= minimum - SizeTolerance;

    /// <summary>Proportional digits and too small text under <paramref name="root"/> (laid out, in a presentation source).</summary>
    public static IReadOnlyList<LayoutFinding> InspectText(FrameworkElement root, out TextStats stats)
    {
        var findings = new List<LayoutFinding>();
        var acc = new Acc();
        Walk(root, root, null, findings, acc);
        stats = new TextStats(acc.Runs, acc.Numeric, acc.Decided, acc.Runs == 0 ? double.NaN : acc.MinPx);
        return findings;
    }

    private sealed class Acc
    {
        public int Runs, Numeric, Decided;
        public double MinPx = double.PositiveInfinity;
    }

    private static void Walk(DependencyObject d, FrameworkElement root, string? slot, List<LayoutFinding> findings, Acc acc)
    {
        if (d is UIElement u && !u.IsVisible) return;
        if (d is FrameworkElement fe && AutomationProperties.GetAutomationId(fe) is { } id && id.StartsWith(LayoutChecks.SlotPrefix, StringComparison.Ordinal))
            slot = id[LayoutChecks.SlotPrefix.Length..];
        if (d is Visual v && !ReferenceEquals(v, root) && VisualTreeHelper.GetDrawing(v) is { } drawing)
        {
            Matrix toRoot;
            try { toRoot = v.TransformToAncestor(root) is Transform t ? t.Value : Matrix.Identity; }
            catch (InvalidOperationException) { toRoot = Matrix.Identity; }
            var runs = new List<(GlyphRun Run, Matrix M)>();
            CollectRuns(drawing, Matrix.Identity, runs);
            double smallest = double.PositiveInfinity;
            string? smallText = null;
            foreach (var (run, m) in runs)
            {
                acc.Runs++;
                double px = EffectivePx(run.FontRenderingEmSize, ScaleY(m * toRoot));
                acc.MinPx = Math.Min(acc.MinPx, px);
                if (px < smallest) { smallest = px; smallText = TextOf(run); }
                var (digits, nonSpace, advances, distinct, digitText) = Digits(run);
                if (!LooksNumeric(digits, nonSpace)) continue;
                acc.Numeric++;
                if (distinct < 2) continue;
                acc.Decided++;
                if (!AdvancesAreTabular(advances))
                    findings.Add(new LayoutFinding(LayoutFindingKind.ProportionalDigits, Describe(v, slot), string.Create(CultureInfo.InvariantCulture,
                        $"«{digitText}» digit advances {advances.Min():0.###}–{advances.Max():0.###} em")));
            }
            if (!BigEnough(smallest, MinLabelPx))
                findings.Add(new LayoutFinding(LayoutFindingKind.SmallText, Describe(v, slot), string.Create(CultureInfo.InvariantCulture,
                    $"«{smallText}» {smallest:0.##} px < {MinLabelPx:0} px")));
        }
        int n = VisualTreeHelper.GetChildrenCount(d);
        for (int i = 0; i < n; i++) Walk(VisualTreeHelper.GetChild(d, i), root, slot, findings, acc);
    }

    /// <summary>Every glyph run of a drawing with the transform of the drawing groups around it.</summary>
    public static void CollectRuns(Drawing drawing, Matrix transform, List<(GlyphRun Run, Matrix M)> into)
    {
        switch (drawing)
        {
            case DrawingGroup g:
                var m = g.Transform is { } t ? t.Value * transform : transform;
                foreach (var child in g.Children) CollectRuns(child, m, into);
                break;
            case GlyphRunDrawing gr when gr.GlyphRun is { } run:
                into.Add((run, transform));
                break;
        }
    }

    private static double ScaleY(Matrix m) => Math.Sqrt(m.M21 * m.M21 + m.M22 * m.M22);

    [ThreadStatic] private static Dictionary<GlyphTypeface, Dictionary<ushort, char>>? t_reverse;

    /// <summary>Glyph → character for the digits and the space of a face (runs without characters, as the table draws them).</summary>
    private static Dictionary<ushort, char> Reverse(GlyphTypeface face)
    {
        var cache = t_reverse ??= new();
        if (cache.TryGetValue(face, out var map)) return map;
        map = new Dictionary<ushort, char>();
        foreach (char c in "0123456789 ")
            if (face.CharacterToGlyphMap.TryGetValue(c, out ushort g)) map.TryAdd(g, c);
        cache[face] = map;
        return map;
    }

    /// <summary>
    /// Digits of a run with their advances in em: by its characters and cluster map when it has them (TextBlock), else by
    /// the face's glyphs of 0–9 (the table's <c>TabularText</c> and the chart labels draw glyphs without characters).
    /// </summary>
    internal static (int Digits, int NonSpace, List<double> Advances, int Distinct, string Text) Digits(GlyphRun run)
    {
        var advances = new List<double>();
        var seen = new HashSet<char>();
        var text = new System.Text.StringBuilder();
        int digits = 0, nonSpace = 0;
        double em = run.FontRenderingEmSize;
        var glyphs = run.GlyphIndices;
        var widths = run.AdvanceWidths;
        if (run.Characters is { Count: > 0 } chars)
        {
            var map = run.ClusterMap;
            for (int i = 0; i < chars.Count; i++)
            {
                char c = chars[i];
                text.Append(c);
                if (char.IsWhiteSpace(c)) continue;
                nonSpace++;
                if (!char.IsAsciiDigit(c)) continue;
                int g = map is { Count: > 0 } ? map[i] : i;
                // A digit is its own cluster; a ligature of several characters is not measured
                bool single = map is not { Count: > 0 } || ((i == 0 || map[i - 1] != map[i]) && (i + 1 >= map.Count || map[i + 1] != map[i]));
                digits++;
                if (!single || g >= widths.Count) continue;
                seen.Add(c);
                advances.Add(widths[g] / em);
            }
        }
        else
        {
            var rev = Reverse(run.GlyphTypeface);
            for (int i = 0; i < glyphs.Count; i++)
            {
                if (rev.TryGetValue(glyphs[i], out char c))
                {
                    text.Append(c);
                    if (c == ' ') continue;
                    nonSpace++;
                    digits++;
                    seen.Add(c);
                    advances.Add(widths[i] / em);
                }
                else
                {
                    text.Append('·');
                    nonSpace++;
                }
            }
        }
        string s = text.ToString();
        return (digits, nonSpace, advances, seen.Count, s.Length <= 40 ? s : s[..39] + "…");
    }

    private static string TextOf(GlyphRun run) => Digits(run).Text;

    private static string Describe(Visual v, string? slot)
    {
        string name = v is FrameworkElement fe ? (!string.IsNullOrEmpty(fe.Name) ? fe.Name : AutomationProperties.GetAutomationId(fe) ?? "") : "";
        string text = v is TextBlock tb ? " «" + (tb.Text.Length <= 40 ? tb.Text : tb.Text[..39] + "…") + "»" : "";
        return (slot ?? "window") + " · " + v.GetType().Name + (name.Length > 0 ? " " + name : "") + text;
    }

    /// <summary>
    /// The size tokens of a Live Timing table at its scale in the window (UX-07): data ≥ 12, secondary ≥ 11, captions ≥ 10
    /// effective pixels.
    /// </summary>
    public static (bool Ok, string Text) GridSizes(TimingGrid grid, Visual root)
    {
        double scale = 1;
        try { if (grid.TransformToAncestor(root) is Transform t) scale = ScaleY(t.Value); }
        catch (InvalidOperationException) { }
        var s = grid.ViewModel.Sizes;
        double data = EffectivePx(s.DataFontSize, scale), secondary = EffectivePx(s.SecondaryFontSize, scale), caption = EffectivePx(s.CaptionFontSize, scale);
        bool ok = BigEnough(data, MinDataPx) && BigEnough(secondary, MinSecondaryPx) && BigEnough(caption, MinLabelPx);
        return (ok, string.Create(CultureInfo.InvariantCulture, $"data {data:0.##}, secondary {secondary:0.##}, captions {caption:0.##} px"));
    }

    /// <summary>
    /// UX-01 (10 §8): each MVP answer of <see cref="Workspaces.StrategistAnswers"/> is a visible element with its
    /// AutomationId, of non-zero size, inside the window and inside its slot, with no scroll viewer around it; the Advanced
    /// answer (Q7) is absent; no scroll viewer of the window is scrolled. A finding per broken rule.
    /// </summary>
    public static IReadOnlyList<LayoutFinding> Answers(FrameworkElement root)
    {
        var findings = new List<LayoutFinding>();
        var window = new Rect(0, 0, root.ActualWidth, root.ActualHeight);
        foreach (var a in Workspaces.StrategistAnswers)
        {
            var e = ById(root, a.AutomationId);
            string where = a.Question + " " + a.AutomationId;
            if (a.Stage == SectionStage.Advanced)
            {
                if (e != null) findings.Add(new LayoutFinding(LayoutFindingKind.AnswerHidden, where, "Advanced answer present in the MVP"));
                continue;
            }
            if (e == null)
            {
                findings.Add(new LayoutFinding(LayoutFindingKind.AnswerHidden, where, "not found or not visible"));
                continue;
            }
            if (e.ActualWidth <= 0 || e.ActualHeight <= 0)
            {
                findings.Add(new LayoutFinding(LayoutFindingKind.AnswerHidden, where, "no size (dropped for lack of room)"));
                continue;
            }
            var b = e.TransformToAncestor(root).TransformBounds(new Rect(e.RenderSize));
            if (LayoutChecks.Exceeds(b, window))
                findings.Add(new LayoutFinding(LayoutFindingKind.AnswerHidden, where, "outside the window " + Fmt(b)));
            if (ById(root, LayoutChecks.SlotPrefix + a.SlotKey) is { } slot)
            {
                var sb = slot.TransformToAncestor(root).TransformBounds(new Rect(slot.RenderSize));
                if (LayoutChecks.Exceeds(b, sb)) findings.Add(new LayoutFinding(LayoutFindingKind.AnswerHidden, where, "outside its slot " + a.SlotKey + " " + Fmt(b)));
            }
            else
                findings.Add(new LayoutFinding(LayoutFindingKind.AnswerHidden, where, "slot " + a.SlotKey + " not visible"));
            for (DependencyObject? p = VisualTreeHelper.GetParent(e); p != null && !ReferenceEquals(p, root); p = VisualTreeHelper.GetParent(p))
                if (p is ScrollViewer)
                {
                    findings.Add(new LayoutFinding(LayoutFindingKind.AnswerHidden, where, "inside a scroll viewer"));
                    break;
                }
        }
        foreach (var sv in Find<ScrollViewer>(root))
            if (sv.VerticalOffset != 0 || sv.HorizontalOffset != 0)
                findings.Add(new LayoutFinding(LayoutFindingKind.AnswerHidden, "ScrollViewer " + sv.Name,
                    string.Create(CultureInfo.InvariantCulture, $"scrolled to ({sv.HorizontalOffset:0.#}, {sv.VerticalOffset:0.#})")));
        return findings;
    }

    private static FrameworkElement? ById(DependencyObject d, string id)
    {
        if (d is UIElement u && !u.IsVisible) return null;
        if (d is FrameworkElement fe && AutomationProperties.GetAutomationId(fe) == id) return fe;
        int n = VisualTreeHelper.GetChildrenCount(d);
        for (int i = 0; i < n; i++)
            if (ById(VisualTreeHelper.GetChild(d, i), id) is { } found) return found;
        return null;
    }

    private static IEnumerable<T> Find<T>(DependencyObject d) where T : DependencyObject
    {
        if (d is UIElement u && !u.IsVisible) yield break;
        if (d is T t) yield return t;
        int n = VisualTreeHelper.GetChildrenCount(d);
        for (int i = 0; i < n; i++)
            foreach (var x in Find<T>(VisualTreeHelper.GetChild(d, i)))
                yield return x;
    }

    private static string Fmt(Rect r) => string.Create(CultureInfo.InvariantCulture, $"[{r.Left:0.#},{r.Top:0.#} {r.Width:0.#}×{r.Height:0.#}]");
}

/// <summary>
/// QA-05 output for PERF-03 (T-PERF-10, B-09, B-10, B-11): the Race Control window as a load on the UI thread while the
/// overlays are measured (<c>ScenarioScreenshots</c> with <c>--racecontrol</c>). The whole window
/// (<see cref="CaptureStage.ForWindow"/>, hidden presentation source, DL-024) is fed a composed frame every
/// <see cref="FramesPerCompose"/> overlay snapshots (4 Hz at 60 Hz) from SC-14 after <c>warmSeconds</c> of race. What the app
/// does on other threads (simulator, history, strategy, composition) runs here untimed; the UI work is timed: the
/// <see cref="RaceControlWindow.ApplyFrame"/> call and every dispatcher operation the window then runs (layout and render
/// passes included) — the chunks of B-10. The window is not on screen, so composition by DWM and the GPU are not in it.
/// </summary>
internal sealed class RaceControlUiLoad : IDisposable
{
    public const int FramesPerCompose = 15;

    private readonly RaceControlPipeline _p;
    private readonly CaptureStage _stage;
    private int _n;

    private RaceControlUiLoad(RaceControlPipeline p, CaptureStage stage)
    {
        _p = p;
        _stage = stage;
    }

    /// <summary>The window, Strategist at 1920 × 1080 Comfortable, on <paramref name="scenarioId"/> run to <paramref name="warmSeconds"/>.</summary>
    public static RaceControlUiLoad Start(TrackMapStore maps, string scenarioId = "SC-14", double warmSeconds = 3600)
    {
        var p = new RaceControlPipeline(scenarioId, new PipelineOptions { Strategy = true, AutoOwnEntry = true }) { PickOwnEntry = false };
        try
        {
            p.RunTo(warmSeconds);
            var f = p.Frame();
            var stage = CaptureStage.ForWindow(new ViewSpec(Scenes.FullHd, DensityMode.Comfortable, WorkspaceId.Strategist), p.History, maps);
            stage.Attach(f);
            return new RaceControlUiLoad(p, stage);
        }
        catch
        {
            p.Dispose();
            throw;
        }
    }

    /// <summary>µs of each <see cref="RaceControlWindow.ApplyFrame"/> call.</summary>
    public List<double> ApplyMicroseconds { get; } = new();

    /// <summary>µs of each dispatcher operation run after a frame was applied (the chunks of B-10).</summary>
    public List<double> OperationMicroseconds { get; } = new();

    /// <summary>Frames applied.</summary>
    public int Applied => ApplyMicroseconds.Count;

    /// <summary>Largest series of the pace chart after decimation (B-11), 0 when no chart drew.</summary>
    public int MaxChartPoints => _stage.Find<PaceChart>().SelectMany(c => c.DrawnPointCounts).DefaultIfEmpty(0).Max();

    public CaptureStage Stage => _stage;

    /// <summary>One overlay snapshot passed: one simulator frame; every <see cref="FramesPerCompose"/>th a frame is applied.</summary>
    public void Frame()
    {
        _p.Advance(1);
        if (++_n % FramesPerCompose != 0) return;
        var frame = _p.Frame();
        var dispatcher = Dispatcher.CurrentDispatcher;
        long started = 0;
        void OnStart(object? s, DispatcherHookEventArgs e) => started = Stopwatch.GetTimestamp();
        void OnDone(object? s, DispatcherHookEventArgs e)
        {
            if (started != 0) OperationMicroseconds.Add((Stopwatch.GetTimestamp() - started) * 1e6 / Stopwatch.Frequency);
            started = 0;
        }
        long t0 = Stopwatch.GetTimestamp();
        _stage.Window.ApplyFrame(frame);
        ApplyMicroseconds.Add((Stopwatch.GetTimestamp() - t0) * 1e6 / Stopwatch.Frequency);
        dispatcher.Hooks.OperationStarted += OnStart;
        dispatcher.Hooks.OperationCompleted += OnDone;
        try
        {
            // The views apply the frame in their own Background chunks; pumped until the table took it (≤ 50 rounds)
            for (int i = 0; i < 50; i++)
            {
                RaceControlCapture.PumpUi();
                if (i >= 1 && !_stage.Find<LiveTimingView>().Any(v => v.ViewModel.HasPendingFrame)) break;
            }
        }
        finally
        {
            dispatcher.Hooks.OperationStarted -= OnStart;
            dispatcher.Hooks.OperationCompleted -= OnDone;
        }
    }

    public void Dispose()
    {
        _stage.Dispose();
        _p.Dispose();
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
    /// <summary>QA-05: a number drawn with digits of different widths (UX-10: tabular digits).</summary>
    ProportionalDigits = 6,
    /// <summary>QA-05: text below 10 effective pixels (UX-07).</summary>
    SmallText = 7,
    /// <summary>QA-05: an answer Q1–Q8 of the Strategist not visible without scrolling (UX-01).</summary>
    AnswerHidden = 8,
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
