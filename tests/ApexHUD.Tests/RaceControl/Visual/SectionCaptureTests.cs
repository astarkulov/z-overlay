using System.Collections.Immutable;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using ApexHUD.Core.Diagnostics;
using ApexHUD.Core.Native;
using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.Telemetry.TrackMap;
using ApexHUD.Tests.RaceControl.UI;
using ApexHUD.Windows.RaceControl.Controls;
using ApexHUD.Windows.RaceControl.Shell;
using ApexHUD.Windows.RaceControl.Views.LiveTiming;
using ApexHUD.Windows.RaceControl.Views.PitWall;
using ApexHUD.Windows.RaceControl.Views.Stints;

namespace ApexHUD.Tests.RaceControl.Visual;

/// <summary>
/// QA-13, layer 1 of DL-024 — pure rules of the Race Control capture harness, no WPF: scene sizes and the 150 % rule
/// (12 §8: 3840 × 2160 at 150 % is 2560 × 1440 DIP drawn at 144 dpi — arithmetic by hand), the command-line key, the
/// refusal while the iRacing simulator runs, the geometry predicates of the layout checks.
/// </summary>
public class SectionCaptureGeometryTests
{
    [Fact]
    public void Scene_sizes_of_12_8_in_DIP_and_dpi()
    {
        var hd = new CaptureSize(1920, 1080);
        Assert.Equal((1920.0, 1080.0, 96.0), (hd.DipWidth, hd.DipHeight, hd.Dpi));
        Assert.Equal("1920x1080", hd.Label);

        var qhd = new CaptureSize(2560, 1440);
        Assert.Equal((2560.0, 1440.0, 96.0), (qhd.DipWidth, qhd.DipHeight, qhd.Dpi));

        // 150 %: 3840 / 1.5 = 2560, 2160 / 1.5 = 1440, 96 · 1.5 = 144
        var uhd = new CaptureSize(3840, 2160, 150);
        Assert.Equal((2560.0, 1440.0, 144.0), (uhd.DipWidth, uhd.DipHeight, uhd.Dpi));
        Assert.Equal("3840x2160@150", uhd.Label);
    }

    [Fact]
    public void Key_is_read_anywhere_in_the_arguments_case_insensitively()
    {
        Assert.Equal("--racecontrol-sections", RaceControlCapture.SectionsFlag);
        Assert.True(RaceControlCapture.IsRequested(["ApexHUD.exe", "--capture-scenarios", @"C:\out", "--racecontrol-sections"]));
        Assert.True(RaceControlCapture.IsRequested(["ApexHUD.exe", "--RaceControl-Sections", "--capture-scenarios", @"C:\out"]));
        Assert.False(RaceControlCapture.IsRequested(["ApexHUD.exe", "--capture-scenarios", @"C:\out"]));
        Assert.False(RaceControlCapture.IsRequested(["ApexHUD.exe", "--capture-scenarios", @"C:\out", "--racecontrol"]));
        Assert.False(RaceControlCapture.IsRequested(null));
    }

    [Theory]
    [InlineData("iRacingSim64DX11")]
    [InlineData("iRacingSim64")]
    [InlineData("iRacingUI")]
    public void A_running_simulator_process_blocks_the_harness(string process)
    {
        Assert.Equal([process], RaceControlCapture.FindSimulatorProcesses(n => n == process));
    }

    [Fact]
    public void The_iRacing_service_alone_does_not_block_the_harness()
    {
        Assert.Empty(RaceControlCapture.FindSimulatorProcesses(n => n == "iRacingService64"));
        Assert.Empty(RaceControlCapture.FindSimulatorProcesses(_ => false));
    }

    [Fact]
    public void With_the_simulator_running_nothing_is_drawn_or_written()
    {
        string dir = Path.Combine(Path.GetTempPath(), "ApexHUD.Tests", "qa13-refused-" + Guid.NewGuid().ToString("N"));
        int code = RaceControlCapture.CaptureSections(dir, null, n => n == "iRacingSim64DX11");
        Assert.Equal(2, code);
        Assert.Equal(RaceControlCapture.RefusedExitCode, code);
        Assert.False(Directory.Exists(dir));
    }

    [Fact]
    public void Bounds_and_fit_predicates()
    {
        var slot = new Rect(100, 50, 400, 300);
        Assert.False(LayoutChecks.Exceeds(new Rect(100, 50, 400, 300), slot));
        Assert.False(LayoutChecks.Exceeds(new Rect(100.5, 50, 400, 300), slot)); // within 0.75 DIP of rounding
        Assert.True(LayoutChecks.Exceeds(new Rect(99, 50, 10, 10), slot));
        Assert.True(LayoutChecks.Exceeds(new Rect(480, 60, 21, 10), slot)); // right edge 501
        Assert.True(LayoutChecks.Exceeds(new Rect(120, 345, 10, 6), slot)); // bottom 351
        Assert.True(LayoutChecks.Fits(40, 40));
        Assert.True(LayoutChecks.Fits(40.7, 40));
        Assert.False(LayoutChecks.Fits(41, 40));
    }
}

/// <summary>
/// QA-13, layer 2 of DL-024 — the capture stage with its own fake monitor: the window is laid out and drawn at the
/// scene's literal size, whatever the screens of this machine are, and never shown. Each test runs on its own STA thread.
/// </summary>
public class SectionCaptureStageTests
{
    private sealed class Refuse : IRaceCommandSink
    {
        public bool TryEnqueue(RaceCommand command) => false;
    }

    [Theory]
    [InlineData(3840, 2160, 100, 3840.0, 2160.0)]
    [InlineData(3840, 2160, 150, 2560.0, 1440.0)]
    [InlineData(1920, 1080, 100, 1920.0, 1080.0)]
    public void The_window_is_drawn_at_the_scene_size_and_never_shown(int pw, int ph, int scale, double dipW, double dipH) => Sta.Run(() =>
    {
        string dir = Path.Combine(Path.GetTempPath(), "ApexHUD.Tests", "qa13-stage-" + Guid.NewGuid().ToString("N"));
        var stage = new CaptureStage(new CaptureSize(pw, ph, scale), DensityMode.Comfortable, WorkspaceId.Strategist, new Refuse(), new TrackMapStore(dir));
        try
        {
            stage.Attach(null);
            Assert.Equal(dipW, stage.Host.ActualWidth, 6);
            Assert.Equal(dipH, stage.Host.ActualHeight, 6);
            var image = stage.Render();
            Assert.Equal(pw, image.PixelWidth);
            Assert.Equal(ph, image.PixelHeight);
            Assert.Equal(96.0 * scale / 100, image.DpiX, 6);

            // Never on screen: neither the hidden presentation source nor the Race Control window
            Assert.NotEqual(IntPtr.Zero, stage.SourceHandle);
            Assert.False(Win32.IsWindowVisible(stage.SourceHandle));
            Assert.False(stage.Window.IsVisible);
            Assert.True(stage.Window.TargetBounds.IsEmpty); // never placed on a monitor

            // The shell is the window's own: the empty state of 10 §10 and the slots of «Стратег»
            Assert.Equal(Visibility.Visible, stage.Window.EmptyState.Visibility);
            Assert.Equal("Нет гонки", stage.Window.EmptyStateTitle.Text);
        }
        finally
        {
            stage.Dispose();
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    });
}

/// <summary>
/// QA-13, layer 3 of DL-024 — real WPF views on simulator data through the phase 3 pipeline, and negative controls: a
/// planted clipped text, a planted element outside its section and a planted number wider than its Live Timing cell must
/// be caught by the automatic checks. Expectations are the planted defects themselves, never values of the code under test.
/// </summary>
public class SectionCaptureSceneTests
{
    private sealed class Refuse : IRaceCommandSink
    {
        public bool TryEnqueue(RaceCommand command) => false;
    }

    private static string TempDir(string tag) => Path.Combine(Path.GetTempPath(), "ApexHUD.Tests", "qa13-" + tag + "-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void Simulator_frames_reach_the_registered_views_through_the_phase3_pipeline()
    {
        string dir = TempDir("pipeline");
        try
        {
            Sta.Run(() =>
            {
                using var p = new RaceControlPipeline("SC-07");
                p.RunTo(240);
                var frame = p.Compose();
                // The history applied the extracted events and the composer made rows of them
                Assert.True(frame.HistoryVersion > 0, "no history version");
                Assert.NotEmpty(frame.Rows);
                Assert.All(frame.Rows, r => Assert.False(string.IsNullOrEmpty(r.CarNumber)));
                Assert.Empty(p.Faults);
                Assert.Equal(0UL, p.ChannelDropped);

                using var stage = new CaptureStage(new CaptureSize(1920, 1080), DensityMode.Comfortable, WorkspaceId.Strategist, p.History, new TrackMapStore(dir));
                stage.Attach(frame);

                // Registered with the host API: the window placed the real views in the slots of «Стратег»
                var timing = Assert.Single(stage.Find<LiveTimingView>());
                Assert.Single(stage.Find<PitWallView>());
                var stints = Assert.Single(stage.Find<StintTimelineView>());
                Assert.Same(stage.PitWall, stage.Window.UndoTarget);

                // Live Timing applied the composed frame (one row per entry, by EntryId)
                Assert.False(timing.ViewModel.HasPendingFrame, $"Live Timing still pending: {timing.ViewModel.Rows.Count} of {frame.Rows.Length} rows, view visible {timing.IsVisible}");
                Assert.Equal(frame.Rows.Select(r => r.EntryId).OrderBy(x => x), timing.ViewModel.Rows.Select(r => r.Model.EntryId).OrderBy(x => x));
                // The stint chart built lanes from the same history
                Assert.True(!stints.ViewModel.Lanes.IsEmpty, $"no lanes: own {frame.History?.OwnEntryId} / {frame.Summary.OwnEntryId}, text «{stints.ViewModel.EmptyText}», built {stints.ViewModel.BuiltHistoryVersion}, set {stints.ViewModel.LaneSet}, own row {string.Join(",", frame.Rows.Where(r => r.EntryId == frame.Summary.OwnEntryId).Select(r => r.ClassPosition + "|" + r.TrackPosition))}");

                var image = stage.Render();
                Assert.Equal((1920, 1080), (image.PixelWidth, image.PixelHeight));
                Assert.False(Win32.IsWindowVisible(stage.SourceHandle));
            });
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public void Clipped_text_and_an_element_outside_its_section_are_caught() => Sta.Run(() =>
    {
        string dir = TempDir("negative");
        var stage = new CaptureStage(new CaptureSize(1920, 1080), DensityMode.Comfortable, WorkspaceId.Strategist, new Refuse(), new TrackMapStore(dir));
        // Planted into the S-05 slot of «Стратег» through the same registration API
        var canvas = new Canvas();
        var clipped = new TextBlock { Text = "Очень длинное название команды без многоточия", Width = 60, TextTrimming = TextTrimming.None };
        var trimmed = new TextBlock { Text = "Очень длинное название команды с многоточием", Width = 60, TextTrimming = TextTrimming.CharacterEllipsis };
        var fits = new TextBlock { Text = "#17", Width = 200 };
        var wrapped = new TextBlock { Text = "Перенос строк в слишком низком блоке текста, который не помещается по высоте", Width = 80, Height = 18, TextWrapping = TextWrapping.Wrap };
        var outside = new Border { Width = 30, Height = 10, Background = System.Windows.Media.Brushes.Red };
        Canvas.SetTop(clipped, 4);
        Canvas.SetTop(trimmed, 30);
        Canvas.SetTop(fits, 56);
        Canvas.SetTop(wrapped, 80);
        Canvas.SetLeft(outside, -50); // 50 DIP left of the panel: clipped by its edge
        canvas.Children.Add(clipped);
        canvas.Children.Add(trimmed);
        canvas.Children.Add(fits);
        canvas.Children.Add(wrapped);
        canvas.Children.Add(outside);
        stage.Window.SetSectionView(SectionId.Teams, () => canvas);
        try
        {
            stage.Attach(new RaceControlFrame { FrameSeq = 1, Rows = [new RowModel { EntryId = 1, CarNumber = "17" }], Summary = new RaceSummary { DataFreshness = Freshness.Fresh } });
            var findings = LayoutChecks.Inspect(stage.Host);

            Assert.Contains(findings, f => f.Kind == LayoutFindingKind.ClippedText && f.Where.Contains("без многоточия", StringComparison.Ordinal) && f.Where.StartsWith("strategist.team", StringComparison.Ordinal));
            Assert.Contains(findings, f => f.Kind == LayoutFindingKind.ClippedText && f.Where.Contains("Перенос строк", StringComparison.Ordinal));
            Assert.Contains(findings, f => f.Kind == LayoutFindingKind.TrimmedText && f.Where.Contains("с многоточием", StringComparison.Ordinal));
            Assert.DoesNotContain(findings, f => f.Where.Contains("«#17»", StringComparison.Ordinal));
            Assert.Contains(findings, f => f.Kind == LayoutFindingKind.OutsideSection && f.Where.StartsWith("strategist.team · Border", StringComparison.Ordinal));

            // The same checks on the clean window: the planted elements are the only findings of their kinds there
            canvas.Children.Clear();
            stage.Settle();
            var clean = LayoutChecks.Inspect(stage.Host);
            Assert.DoesNotContain(clean, f => f.Where.StartsWith("strategist.team", StringComparison.Ordinal));
        }
        finally
        {
            stage.Dispose();
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    });

    [Fact]
    public void A_number_wider_than_its_Live_Timing_cell_is_caught() => Sta.Run(() =>
    {
        string dir = TempDir("cell");
        var stage = new CaptureStage(new CaptureSize(1920, 1080), DensityMode.Comfortable, WorkspaceId.Timing, new Refuse(), new TrackMapStore(dir));
        try
        {
            // Negative control: lap count of nine digits in LT-11 (numbers are never cut, 09 §6.1) next to a normal row
            static RowModel Row(int id, string car, double laps) => new()
            {
                EntryId = id,
                CarNumber = car,
                TeamName = "Team " + car,
                TrackPosition = ValueCell.Known(id, ValueOrigin.Observed, Freshness.Fresh),
                ClassPosition = ValueCell.Known(id, ValueOrigin.Observed, Freshness.Fresh),
                Laps = ValueCell.Known(laps, ValueOrigin.Observed, Freshness.Fresh),
            };
            stage.Attach(new RaceControlFrame
            {
                FrameSeq = 1,
                Rows = [Row(1, "17", 123456789), Row(2, "8", 12)],
                Summary = new RaceSummary { DataFreshness = Freshness.Fresh },
            });
            var grid = Assert.Single(stage.Find<TimingGrid>());
            Assert.Equal(2, grid.ViewModel.Rows.Count);
            var cells = LayoutChecks.CheckGrid(grid);
            Assert.Contains(cells, f => f.Kind == LayoutFindingKind.CellOverflow && f.Where.EndsWith("row #17", StringComparison.Ordinal) && f.Detail.StartsWith("LT-11", StringComparison.Ordinal));
            Assert.DoesNotContain(cells, f => f.Where.EndsWith("row #8", StringComparison.Ordinal) && f.Detail.StartsWith("LT-11", StringComparison.Ordinal));
            // and the whole-window inspection reports it too
            Assert.Contains(LayoutChecks.Inspect(stage.Host), f => f.Kind == LayoutFindingKind.CellOverflow && f.Detail.StartsWith("LT-11", StringComparison.Ordinal));
        }
        finally
        {
            stage.Dispose();
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    });

    [Fact]
    public void Harness_writes_images_and_the_scene_list_and_leaves_user_data_alone()
    {
        string dir = TempDir("harness");
        string appData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ApexHUD");
        var before = Snapshot(appData);
        try
        {
            int code = -1;
            Sta.Run(() => code = RaceControlCapture.CaptureSections(dir, ["empty-no-race", "quality-lost", "mark-failed"], _ => false));
            string checkFile = Path.Combine(dir, RaceControlCapture.CheckFileName);
            string report = File.Exists(checkFile) ? File.ReadAllText(checkFile) : "(no check file)";
            Assert.True(code is 0 or 1, "exit code " + code + Environment.NewLine + report);

            foreach (var name in new[] { "rc-empty-no-race.png", "rc-quality-lost.png" })
            {
                Assert.True(File.Exists(Path.Combine(dir, name)), name + " missing" + Environment.NewLine + report);
                using var fs = File.OpenRead(Path.Combine(dir, name));
                var png = new PngBitmapDecoder(fs, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
                Assert.Equal((1920, 1080), (png.PixelWidth, png.PixelHeight));
            }
            Assert.Equal(2, Directory.GetFiles(dir, "*.png").Length);

            var lines = File.ReadAllLines(Path.Combine(dir, RaceControlCapture.CheckFileName));
            Assert.Contains(lines, l => l.StartsWith("SCENE empty-no-race", StringComparison.Ordinal));
            Assert.Contains(lines, l => l.StartsWith("SCENE quality-lost", StringComparison.Ordinal));
            Assert.Contains(lines, l => l.StartsWith("  OK       data freshness Lost", StringComparison.Ordinal));
            Assert.Contains(lines, l => l.StartsWith("  OK       empty state «Нет гонки» shown", StringComparison.Ordinal));
            Assert.Equal(2, lines.Count(l => l.StartsWith("  OK       drawn at the scene size", StringComparison.Ordinal)));
            Assert.Equal(2, lines.Count(l => l.StartsWith("  OK       no window on screen", StringComparison.Ordinal)));
            // A scene the code cannot show yet is listed as NOT RUN with its reason, not drawn
            int failed = Array.FindIndex(lines, l => l == "SCENE mark-failed");
            Assert.True(failed >= 0);
            Assert.StartsWith("  NOT RUN  ", lines[failed + 1]);
            Assert.False(File.Exists(Path.Combine(dir, "rc-mark-failed.png")));
            // The temporary map folder is gone
            Assert.False(Directory.Exists(Path.Combine(Path.GetTempPath(), "ApexHUD.VisualTest", $"rc-trackmaps-{Environment.ProcessId}")));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
        Assert.Equal(before, Snapshot(appData));
    }

    /// <summary>Files under the user's %AppData%\ApexHUD with their sizes and write times (empty when absent).</summary>
    private static ImmutableSortedDictionary<string, (long, DateTime)> Snapshot(string dir) =>
        Directory.Exists(dir)
            ? Directory.GetFiles(dir, "*", SearchOption.AllDirectories)
                .ToImmutableSortedDictionary(f => f, f => (new FileInfo(f).Length, File.GetLastWriteTimeUtc(f)), StringComparer.OrdinalIgnoreCase)
            : ImmutableSortedDictionary<string, (long, DateTime)>.Empty.WithComparers(StringComparer.OrdinalIgnoreCase);
}
