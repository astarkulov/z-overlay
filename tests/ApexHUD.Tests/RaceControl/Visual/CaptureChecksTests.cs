using System.Collections.Immutable;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ApexHUD.Core.Diagnostics;
using ApexHUD.Core.Native;
using ApexHUD.Core.RaceControl;
using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.Telemetry;
using ApexHUD.Core.Telemetry.Replay;
using ApexHUD.Core.Telemetry.TrackMap;
using ApexHUD.Tests.RaceControl.UI;
using ApexHUD.Windows.RaceControl.Shell;
using Xunit.Abstractions;

namespace ApexHUD.Tests.RaceControl.Visual;

/// <summary>
/// QA-05, layer 1 of DL-024 — pure rules of the window harness, no WPF: the command-line key, the scene plan of 12 §8 and
/// 10 §12 (sizes, densities, both kinds of 150 %), where UX-01 is a threshold, the predicates of the text checks (tabular
/// digits, effective size), the simulator clock and the in-memory journal files. Expectations are literals of the documents
/// or arithmetic by hand, never values of the code under test.
/// </summary>
public class CaptureChecksRuleTests
{
    [Fact]
    public void The_window_key_is_its_own_and_read_anywhere_case_insensitively()
    {
        Assert.Equal("--racecontrol", RaceControlCapture.WindowFlag);
        Assert.True(RaceControlCapture.IsWindowRequested(["ApexHUD.exe", "--capture-scenarios", @"C:\out", "--racecontrol"]));
        Assert.True(RaceControlCapture.IsWindowRequested(["ApexHUD.exe", "--RaceControl", "--capture-scenarios", @"C:\out"]));
        // The sections key of QA-13 is another harness: neither key answers for the other
        Assert.False(RaceControlCapture.IsWindowRequested(["ApexHUD.exe", "--capture-scenarios", @"C:\out", "--racecontrol-sections"]));
        Assert.False(RaceControlCapture.IsRequested(["ApexHUD.exe", "--capture-scenarios", @"C:\out", "--racecontrol"]));
        Assert.False(RaceControlCapture.IsWindowRequested(["ApexHUD.exe", "--capture-scenarios", @"C:\out"]));
        Assert.False(RaceControlCapture.IsWindowRequested(null));
        Assert.Equal("rc-window-check.txt", RaceControlCapture.WindowCheckFileName);
    }

    [Fact]
    public void Strategist_scenes_cover_the_sizes_densities_and_scales_of_12_8_and_10_12()
    {
        // (pixel width, height, Windows scale %, density, window UI scale %) — 12 §8, 10 §12, UX-17, UX-01
        var expected = new HashSet<(int, int, int, DensityMode, int)>
        {
            (1920, 1080, 100, DensityMode.Compact, 100), (1920, 1080, 100, DensityMode.Comfortable, 100), (1920, 1080, 100, DensityMode.Large, 100),
            (2560, 1440, 100, DensityMode.Compact, 100), (2560, 1440, 100, DensityMode.Comfortable, 100), (2560, 1440, 100, DensityMode.Large, 100),
            (3840, 2160, 100, DensityMode.Compact, 100), (3840, 2160, 100, DensityMode.Comfortable, 100), (3840, 2160, 100, DensityMode.Large, 100),
            (3840, 2160, 150, DensityMode.Compact, 100), (3840, 2160, 150, DensityMode.Comfortable, 100), (3840, 2160, 150, DensityMode.Large, 100),
            (3840, 2160, 100, DensityMode.Comfortable, 150),
            (3440, 1440, 100, DensityMode.Comfortable, 100),
            (1920, 1001, 100, DensityMode.Compact, 100), (1920, 1001, 100, DensityMode.Comfortable, 100),
        };
        var plan = WindowScenes.StrategistViews;
        Assert.Equal(16, plan.Count);
        Assert.Equal(expected, plan.Select(s => (s.View.Size.PixelWidth, s.View.Size.PixelHeight, s.View.Size.ScalePercent, s.View.Density, s.View.UiScale)).ToHashSet());
        Assert.All(plan, s => Assert.Equal(WorkspaceId.Strategist, s.View.Workspace));
        Assert.All(plan, s => Assert.StartsWith("strategist-", s.Name, StringComparison.Ordinal));
        Assert.Equal(plan.Count, plan.Select(s => s.Name).Distinct().Count());
        Assert.Contains(plan, s => s.Name == "strategist-3840x2160@150-large");
        Assert.Contains(plan, s => s.Name == "strategist-3840x2160-comfortable-ui150");
    }

    [Theory]
    [InlineData(1920, 1080, 100, DensityMode.Comfortable, 100, true)]
    [InlineData(1920, 1080, 100, DensityMode.Compact, 100, true)]
    [InlineData(1920, 1001, 100, DensityMode.Comfortable, 100, true)]
    [InlineData(1920, 1080, 100, DensityMode.Large, 100, false)]   // 10 §12: Large at 1080p uses the compression order of §2.4
    [InlineData(2560, 1440, 100, DensityMode.Comfortable, 100, false)]
    [InlineData(3840, 2160, 150, DensityMode.Comfortable, 100, false)]
    [InlineData(1920, 1080, 100, DensityMode.Comfortable, 150, false)]
    public void UX01_is_a_threshold_only_where_10_8_measures_it(int w, int h, int scale, DensityMode density, int uiScale, bool applies)
    {
        Assert.Equal(applies, WindowScenes.Ux01Applies(new ViewSpec(new CaptureSize(w, h, scale), density, WorkspaceId.Strategist, uiScale)));
        Assert.False(WindowScenes.Ux01Applies(new ViewSpec(new CaptureSize(w, h, scale), density, WorkspaceId.Timing, uiScale)));
    }

    [Fact]
    public void Tabular_digits_and_effective_size_predicates()
    {
        Assert.True(CaptureChecks.AdvancesAreTabular([0.55, 0.55, 0.55]));
        Assert.True(CaptureChecks.AdvancesAreTabular([0.55, 0.554]));        // within 0.005 em
        Assert.False(CaptureChecks.AdvancesAreTabular([0.30, 0.55]));
        Assert.True(CaptureChecks.AdvancesAreTabular(Array.Empty<double>()));

        Assert.True(CaptureChecks.LooksNumeric(2, 3));    // «P12»
        Assert.False(CaptureChecks.LooksNumeric(2, 4));   // «S-03»: half, not more
        Assert.False(CaptureChecks.LooksNumeric(0, 0));

        Assert.Equal(12.0, CaptureChecks.EffectivePx(8, 1.5), 9);   // 8 × 1.5
        Assert.True(CaptureChecks.BigEnough(9.96, 10));
        Assert.False(CaptureChecks.BigEnough(9.9, 10));
        Assert.Equal((10.0, 11.0, 12.0), (CaptureChecks.MinLabelPx, CaptureChecks.MinSecondaryPx, CaptureChecks.MinDataPx)); // UX-07
    }

    [Fact]
    public void Simulator_clock_counts_frames_not_the_wall()
    {
        long frames = 0;
        var start = new DateTimeOffset(2026, 6, 13, 14, 0, 0, TimeSpan.Zero);
        var clock = new SimClock(() => frames, start);
        Assert.Equal(0, clock.GetTimestamp());
        frames = 60;                                       // 60 frames at 60 Hz = 1 s
        Assert.Equal(1_000_000, clock.GetTimestamp());
        Assert.Equal(1_000_000, clock.TimestampFrequency);
        frames = 90;
        Assert.Equal(start.AddSeconds(1.5), clock.GetUtcNow());
    }

    [Fact]
    public void Journal_files_of_the_harness_stay_in_memory_and_fail_like_a_full_disk()
    {
        var files = new HarnessJournalFiles();
        using (var f = files.Open(@"Z:\never\written.rcj"))
        {
            f.Write(new byte[100]);
            f.Write(new byte[23]);
            f.FlushToDisk();
            Assert.Equal(123, f.Length);
            files.Failing = true;
            Assert.Throws<IOException>(() => f.Write(new byte[1]));
            Assert.Throws<IOException>(f.FlushToDisk);
        }
        Assert.Throws<IOException>(() => files.Open(@"Z:\never\second.rcj"));
        Assert.Equal((1, 123L), (files.Opened, files.BytesWritten));
        Assert.False(Directory.Exists(@"Z:\never"));
    }
}

/// <summary>
/// QA-05, layer 2 of DL-024 — the whole window built as the host builds it (<see cref="CaptureStage.ForWindow"/>) with its
/// own fake monitor: laid out and drawn at the scene's literal size whatever the screens of this machine are, never
/// shown; the shell comes from the settings (workspace, density, UI scale, recording). Each test on its own STA thread.
/// </summary>
public class CaptureWindowStageTests
{
    private sealed class Refuse : IRaceCommandSink
    {
        public bool TryEnqueue(RaceCommand command) => false;
    }

    [Theory]
    [InlineData(3840, 2160, 100, 100, 3840.0, 2160.0, 96.0)]
    [InlineData(3840, 2160, 150, 100, 2560.0, 1440.0, 144.0)]   // Windows 150 %: 3840 / 1.5, 2160 / 1.5, 96 × 1.5
    [InlineData(3840, 2160, 100, 150, 3840.0, 2160.0, 96.0)]    // the window's UI scale 150 %: same DIP, root scaled ×1.5
    public void The_whole_window_is_drawn_at_the_scene_size_and_never_shown(int pw, int ph, int scale, int uiScale, double dipW, double dipH, double dpi) => Sta.Run(() =>
    {
        string dir = Path.Combine(Path.GetTempPath(), "ApexHUD.Tests", "qa05-stage-" + Guid.NewGuid().ToString("N"));
        var view = new ViewSpec(new CaptureSize(pw, ph, scale), DensityMode.Large, WorkspaceId.Strategist, uiScale, HistoryRecordingMode.LiveRaces);
        var stage = CaptureStage.ForWindow(view, new Refuse(), new TrackMapStore(dir));
        try
        {
            stage.Attach(null);
            Assert.Equal(dipW, stage.Host.ActualWidth, 6);
            Assert.Equal(dipH, stage.Host.ActualHeight, 6);
            var image = stage.Render();
            Assert.Equal((pw, ph), (image.PixelWidth, image.PixelHeight));
            Assert.Equal(dpi, image.DpiX, 6);

            // The shell from the settings, as RaceControlWindowFactory makes it
            Assert.Equal(DensityMode.Large, stage.Shell.Density);
            Assert.Equal(uiScale, stage.Shell.UiScalePercent);
            var root = Assert.IsType<ScaleTransform>(stage.Window.ShellRoot.LayoutTransform);
            Assert.Equal(uiScale / 100.0, root.ScaleX, 9);
            Assert.Equal(HistoryRecordingMode.LiveRaces, stage.Shell.Recording.RequestedMode);
            // The registration of the factory: S-01 in the strip and the recording status next to it
            Assert.NotNull(stage.Focus?.Overview);
            Assert.NotNull(stage.Recording);

            Assert.NotEqual(IntPtr.Zero, stage.SourceHandle);
            Assert.False(Win32.IsWindowVisible(stage.SourceHandle));
            Assert.False(stage.Window.IsVisible);
            Assert.True(stage.Window.TargetBounds.IsEmpty);
            Assert.Equal(Visibility.Visible, stage.Window.EmptyState.Visibility);
        }
        finally
        {
            stage.Dispose();
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    });
}

/// <summary>
/// QA-05, layer 3 of DL-024 — real WPF on the whole window and negative controls planted through the registration API:
/// a number drawn with proportional digits, text below 10 px, text below 10 px that the UI scale 150 % lifts above it,
/// a clipped text and an element outside the window must be caught; their tabular and big-enough twins must not. Then the
/// checks on the real Strategist with simulator data (UX-01 answers), the window-mode pipeline (automatic own entry,
/// strategy) and the UI load of PERF-03. Expectations are the planted defects or literals of the documents.
/// </summary>
public class CaptureChecksTests
{
    private readonly ITestOutputHelper _out;

    public CaptureChecksTests(ITestOutputHelper output) => _out = output;

    private sealed class Refuse : IRaceCommandSink
    {
        public bool TryEnqueue(RaceCommand command) => false;
    }

    private static string TempDir(string tag) => Path.Combine(Path.GetTempPath(), "ApexHUD.Tests", "qa05-" + tag + "-" + Guid.NewGuid().ToString("N"));

    /// <summary>A planted number drawn as one glyph run «1010» with the given advances of «1» and «0» (in em of 13 DIP).</summary>
    private sealed class PlantedNumber(double oneEm, double zeroEm, string name) : FrameworkElement
    {
        protected override Size MeasureOverride(Size availableSize) => new(80, 20);

        protected override void OnRender(DrawingContext dc)
        {
            Assert.True(new Typeface("Segoe UI").TryGetGlyphTypeface(out var face));
            const double em = 13;
            ushort one = face.CharacterToGlyphMap['1'], zero = face.CharacterToGlyphMap['0'];
            var run = new GlyphRun(face, 0, false, em, 1.0f, [one, zero, one, zero], new Point(0, 15),
                [oneEm * em, zeroEm * em, oneEm * em, zeroEm * em], null, null, null, null, null, null);
            dc.DrawGlyphRun(Brushes.White, run);
        }

        public override string ToString() => name;
    }

    private static Canvas Plant(params (UIElement Element, double Left, double Top)[] items)
    {
        var canvas = new Canvas();
        foreach (var (e, left, top) in items)
        {
            Canvas.SetLeft(e, left);
            Canvas.SetTop(e, top);
            canvas.Children.Add(e);
        }
        return canvas;
    }

    private static RaceControlFrame OneRow() =>
        new() { FrameSeq = 1, Rows = [new RowModel { EntryId = 1, CarNumber = "17" }], Summary = new RaceSummary { DataFreshness = Freshness.Fresh } };

    [Fact]
    public void Proportional_digits_small_text_clipped_text_and_an_element_outside_the_window_are_caught() => Sta.Run(() =>
    {
        string dir = TempDir("negative");
        var stage = CaptureStage.ForWindow(new ViewSpec(new CaptureSize(1920, 1080), DensityMode.Comfortable, WorkspaceId.Strategist), new Refuse(), new TrackMapStore(dir));
        var proportional = new PlantedNumber(0.30, 0.60, "proportional") { Name = "PlantedProportional" };
        var tabular = new PlantedNumber(0.55, 0.55, "tabular") { Name = "PlantedTabular" };
        var small = new TextBlock { Text = "Подпись 9", FontSize = 9, Name = "PlantedSmall" };
        var enough = new TextBlock { Text = "Подпись 10", FontSize = 10, Name = "PlantedEnough" };
        var clipped = new TextBlock { Text = "Очень длинное название команды без многоточия", Width = 60, TextTrimming = TextTrimming.None };
        var outside = new Border { Width = 30, Height = 10, Background = Brushes.Red, Name = "PlantedOutside" };
        // Replaces S-05 in the Strategist through the same registration API the host uses
        stage.Window.SetSectionView(SectionId.Teams, () => Plant((proportional, 4, 4), (tabular, 4, 30), (small, 4, 56), (enough, 4, 80), (clipped, 4, 104), (outside, 5000, 4)));
        try
        {
            stage.Attach(OneRow());
            var text = CaptureChecks.InspectText(stage.Host, out var stats);
            foreach (var f in text) _out.WriteLine(f.ToString());

            Assert.Contains(text, f => f.Kind == LayoutFindingKind.ProportionalDigits && f.Where == "strategist.team · PlantedNumber PlantedProportional");
            Assert.DoesNotContain(text, f => f.Where.Contains("PlantedTabular", StringComparison.Ordinal));
            Assert.Contains(text, f => f.Kind == LayoutFindingKind.SmallText && f.Where.Contains("PlantedSmall", StringComparison.Ordinal));
            Assert.DoesNotContain(text, f => f.Where.Contains("PlantedEnough", StringComparison.Ordinal));
            Assert.True(stats.DecidedRuns >= 2, $"{stats}");   // both planted numbers were decided

            var layout = LayoutChecks.Inspect(stage.Host);
            Assert.Contains(layout, f => f.Kind == LayoutFindingKind.ClippedText && f.Where.Contains("без многоточия", StringComparison.Ordinal));
            Assert.Contains(layout, f => f.Kind == LayoutFindingKind.OutsideWindow && f.Where.Contains("PlantedOutside", StringComparison.Ordinal));
        }
        finally
        {
            stage.Dispose();
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    });

    [Fact]
    public void Effective_size_includes_the_window_UI_scale() => Sta.Run(() =>
    {
        string dir = TempDir("uiscale");
        // UI scale 150 %: 6 DIP is drawn at 9 px (caught), 8 DIP at 12 px (not caught) — 10 §12, UX-07
        var stage = CaptureStage.ForWindow(new ViewSpec(new CaptureSize(3840, 2160), DensityMode.Comfortable, WorkspaceId.Strategist, UiScale: 150), new Refuse(), new TrackMapStore(dir));
        var six = new TextBlock { Text = "шесть", FontSize = 6, Name = "PlantedSix" };
        var eight = new TextBlock { Text = "восемь", FontSize = 8, Name = "PlantedEight" };
        stage.Window.SetSectionView(SectionId.Teams, () => Plant((six, 4, 4), (eight, 4, 40)));
        try
        {
            stage.Attach(OneRow());
            var text = CaptureChecks.InspectText(stage.Host, out _);
            var sixFinding = Assert.Single(text, f => f.Where.Contains("PlantedSix", StringComparison.Ordinal));
            Assert.Equal(LayoutFindingKind.SmallText, sixFinding.Kind);
            Assert.Contains("9 px", sixFinding.Detail, StringComparison.Ordinal);
            Assert.DoesNotContain(text, f => f.Where.Contains("PlantedEight", StringComparison.Ordinal));
        }
        finally
        {
            stage.Dispose();
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    });

    [Fact]
    public void Answers_Q1_to_Q8_are_found_in_the_Strategist_and_missing_elsewhere()
    {
        var data = StrategistScenario.Data;
        Assert.Empty(data.Faults);
        Sta.Run(() =>
        {
            string dir = TempDir("answers");
            try
            {
                foreach (var (workspace, missing) in new[] { (WorkspaceId.Strategist, 0), (WorkspaceId.Timing, 7) })
                {
                    using var stage = CaptureStage.ForWindow(new ViewSpec(new CaptureSize(1920, 1080), DensityMode.Comfortable, workspace), new RecordingSink(), new TrackMapStore(dir));
                    for (int i = 0; i < data.Frames.Length - 1; i++) stage.Window.ApplyFrame(data.Frames[i]);
                    stage.Attach(data.Final);
                    var answers = CaptureChecks.Answers(stage.Host);
                    foreach (var f in answers) _out.WriteLine(workspace + ": " + f);
                    var text = CaptureChecks.InspectText(stage.Host, out var stats);
                    _out.WriteLine($"{workspace}: text {stats}");
                    foreach (var f in text) _out.WriteLine(workspace + " text: " + f);
                    // UX-07: no text under 10 px in the real window. Proportional digits found in plain TextBlocks of the
                    // views are UI findings (UX-10) that the harness reports as FAIL; they are printed here, not asserted
                    Assert.DoesNotContain(text, f => f.Kind == LayoutFindingKind.SmallText);
                    // Strategist: every MVP answer visible (UX-01). Timing: the seven MVP answers Q1–Q6, Q8 are not answered
                    // there; Q7 is Advanced and absent everywhere, so it is never reported
                    var questions = answers.Select(f => f.Where[..2]).Distinct().Order().ToArray();
                    Assert.Equal(missing, questions.Length);
                    Assert.DoesNotContain("Q7", questions);
                    if (missing > 0) Assert.Equal(["Q1", "Q2", "Q3", "Q4", "Q5", "Q6", "Q8"], questions);
                }
            }
            finally
            {
                try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
            }
        });
    }

    [Fact]
    public void The_window_pipeline_assigns_the_own_entry_automatically_and_runs_the_strategy() => Sta.Run(() =>
    {
        using var p = new RaceControlPipeline("SC-07", new PipelineOptions { Strategy = true, AutoOwnEntry = true }) { PickOwnEntry = false };
        p.RunTo(240);
        var f = p.Frame();
        Assert.Empty(p.Faults);
        Assert.Equal(0UL, p.ChannelDropped);
        // DL-042: the router assigned «наша команда» from PlayerCarIdx; the harness sent no SetOwnEntry
        Assert.NotNull(f.History?.OwnEntryId);
        Assert.False(p.OwnPickedByCommand);
        Assert.Equal(p.Sim.PlayerIdx, f.History!.EntryAt(f.History.OwnEntryId!.Value)!.Identity.CarIdx);
        // MATH-02 on the simulator clock: a snapshot of the current history exists
        Assert.NotNull(f.Strategy);
        Assert.True(p.Strategy!.SnapshotsPublished >= 1);
        Assert.Equal(0, p.Strategy.ComputationsFailed);
    });

    [Fact]
    public void The_UI_load_applies_a_frame_every_15_snapshots_and_times_the_chunks()
    {
        string dir = TempDir("load");
        try
        {
            Sta.Run(() =>
            {
                using var load = RaceControlUiLoad.Start(new TrackMapStore(dir), "SC-07", warmSeconds: 120);
                for (int i = 0; i < 60; i++) load.Frame();
                Assert.Equal(4, load.Applied);   // 60 snapshots / 15 = 4 frames (4 Hz at 60 Hz)
                Assert.True(load.OperationMicroseconds.Count >= 4, $"{load.OperationMicroseconds.Count} operations timed");
                Assert.All(load.ApplyMicroseconds, us => Assert.True(us >= 0));
                Assert.False(Win32.IsWindowVisible(load.Stage.SourceHandle));
                Assert.False(load.Stage.Window.IsVisible);
                Assert.True(load.MaxChartPoints <= 2000, $"{load.MaxChartPoints} points"); // B-11 literal
                _out.WriteLine($"apply µs: {string.Join(", ", load.ApplyMicroseconds.Select(x => x.ToString("0")))}; ops {load.OperationMicroseconds.Count}, max {load.OperationMicroseconds.Max():0} µs (class A, one short run, not B-10)");
            });
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }
}

/// <summary>Harness runs change the default folders of the process for their duration: alone, after the parallel tests.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class CaptureHarnessCollection
{
    public const string Name = "RaceControlCaptureHarness";
}

/// <summary>
/// QA-05 — the harness end to end on a few scenes (the full run is the user's, 12 §8): images and check list written,
/// the scenes of the recording status with Pending/Failed marks drawn from the real journal path, user folders replaced
/// for the run and restored, %AppData%\ApexHUD untouched, refusal while the simulator runs.
/// </summary>
[Collection(CaptureHarnessCollection.Name)]
public class CaptureHarnessTests
{
    private readonly ITestOutputHelper _out;

    public CaptureHarnessTests(ITestOutputHelper output) => _out = output;

    private static string TempDir(string tag) => Path.Combine(Path.GetTempPath(), "ApexHUD.Tests", "qa05-" + tag + "-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void With_the_simulator_running_nothing_is_drawn_or_written()
    {
        string dir = TempDir("refused");
        int code = RaceControlCapture.CaptureWindow(dir, null, n => n == "iRacingSim64DX11");
        Assert.Equal(2, code);
        Assert.False(Directory.Exists(dir));
    }

    [Fact]
    public void Default_folders_are_replaced_for_a_run_and_restored()
    {
        var before = (TrackMapStore.DefaultDirectory, RefuelRateStore.DefaultDirectory, TelemetryRecorder.DefaultDirectory, RaceControlHost.DefaultJournalRoot);
        string root;
        using (var dirs = HarnessDirectories.Redirect("qa05-test"))
        {
            root = dirs.Root;
            Assert.True(Directory.Exists(root));
            Assert.Equal(Path.Combine(root, "trackmaps"), TrackMapStore.DefaultDirectory);
            Assert.Equal(Path.Combine(root, "appdata"), RefuelRateStore.DefaultDirectory);
            Assert.Equal(Path.Combine(root, "recordings"), TelemetryRecorder.DefaultDirectory);
            Assert.Equal(Path.Combine(root, "live"), RaceControlHost.DefaultJournalRoot);
            Assert.StartsWith(Path.GetTempPath(), root, StringComparison.OrdinalIgnoreCase);
        }
        Assert.Equal(before, (TrackMapStore.DefaultDirectory, RefuelRateStore.DefaultDirectory, TelemetryRecorder.DefaultDirectory, RaceControlHost.DefaultJournalRoot));
        Assert.False(Directory.Exists(root));
    }

    [Fact]
    public void Harness_draws_the_window_scenes_with_recording_and_a_failed_mark_and_leaves_user_data_alone()
    {
        string dir = TempDir("harness");
        string appData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ApexHUD");
        var before = Snapshot(appData);
        var folders = (TrackMapStore.DefaultDirectory, RefuelRateStore.DefaultDirectory, TelemetryRecorder.DefaultDirectory, RaceControlHost.DefaultJournalRoot);
        try
        {
            int code = -1;
            Sta.Run(() => code = RaceControlCapture.CaptureWindow(dir, ["empty-no-race", "quality-lost", "recording-on", "mark-failed"], _ => false));
            string checkFile = Path.Combine(dir, RaceControlCapture.WindowCheckFileName);
            string report = File.Exists(checkFile) ? File.ReadAllText(checkFile) : "(no check file)";
            _out.WriteLine(report);
            Assert.True(code is 0 or 1, "exit code " + code + Environment.NewLine + report);

            foreach (var name in new[] { "rcw-empty-no-race.png", "rcw-quality-lost.png", "rcw-recording-on.png", "rcw-mark-failed.png" })
            {
                Assert.True(File.Exists(Path.Combine(dir, name)), name + " missing" + Environment.NewLine + report);
                using var fs = File.OpenRead(Path.Combine(dir, name));
                var png = new PngBitmapDecoder(fs, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
                Assert.Equal((1920, 1080), (png.PixelWidth, png.PixelHeight));
            }
            Assert.Equal(4, Directory.GetFiles(dir, "*.png").Length);

            var lines = File.ReadAllLines(checkFile);
            foreach (var scene in new[] { "empty-no-race", "quality-lost", "recording-on", "mark-failed" })
                Assert.Contains(lines, l => l.StartsWith("SCENE " + scene + " ", StringComparison.Ordinal));
            Assert.Equal(4, lines.Count(l => l.StartsWith("  OK       no window on screen", StringComparison.Ordinal)));
            Assert.Equal(4, lines.Count(l => l.StartsWith("  OK       drawn at the scene size", StringComparison.Ordinal)));
            // 04 §10, 06 §14.2, §14.3: the journal writes, then the disk fails — the mark is Failed and the line memory-only
            Assert.Contains(lines, l => l.StartsWith("  OK       the history records (RecordingState.Recording)", StringComparison.Ordinal));
            Assert.Contains(lines, l => l.StartsWith("  OK       status line «пишется на диск»", StringComparison.Ordinal));
            Assert.Contains(lines, l => l.StartsWith("  OK       the mark is Failed in the history", StringComparison.Ordinal));
            Assert.Contains(lines, l => l.StartsWith("  OK       Pit Wall shows it Failed", StringComparison.Ordinal));
            Assert.Contains(lines, l => l.StartsWith("  OK       the timeline is memory-only with a disk reason", StringComparison.Ordinal));
            Assert.Contains(lines, l => l.StartsWith("  OK       data freshness Lost", StringComparison.Ordinal));
            // DL-042 in the data lines of the scenes with a race: assigned by the router, not by a harness command
            Assert.Contains(lines, l => l.Contains("assigned automatically from PlayerCarIdx", StringComparison.Ordinal));
            Assert.DoesNotContain(lines, l => l.Contains("picked by the user command", StringComparison.Ordinal));
            // The window checks ran on every scene
            Assert.Equal(4, lines.Count(l => l.Contains("numbers have tabular digits", StringComparison.Ordinal)));
            Assert.Equal(4, lines.Count(l => l.Contains("S-01 and the recording status in the window strip", StringComparison.Ordinal)));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
        Assert.Equal(folders, (TrackMapStore.DefaultDirectory, RefuelRateStore.DefaultDirectory, TelemetryRecorder.DefaultDirectory, RaceControlHost.DefaultJournalRoot));
        Assert.Empty(Directory.Exists(Path.Combine(Path.GetTempPath(), "ApexHUD.VisualTest"))
            ? Directory.GetDirectories(Path.Combine(Path.GetTempPath(), "ApexHUD.VisualTest"), $"rcw-{Environment.ProcessId}-*")
            : []);
        Assert.Equal(before, Snapshot(appData));
    }

    /// <summary>Files under the user's %AppData%\ApexHUD with their sizes and write times (empty when absent).</summary>
    private static ImmutableSortedDictionary<string, (long, DateTime)> Snapshot(string dir) =>
        Directory.Exists(dir)
            ? Directory.GetFiles(dir, "*", SearchOption.AllDirectories)
                .ToImmutableSortedDictionary(f => f, f => (new FileInfo(f).Length, File.GetLastWriteTimeUtc(f)), StringComparer.OrdinalIgnoreCase)
            : ImmutableSortedDictionary<string, (long, DateTime)>.Empty.WithComparers(StringComparer.OrdinalIgnoreCase);
}
