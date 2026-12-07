using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using ApexHUD.Core.Telemetry.TrackMap;
using ApexHUD.Core.Theme;
using ApexHUD.Windows.RaceControl.Controls.Charts;
using ApexHUD.Windows.RaceControl.Shell;
using ApexHUD.Windows.RaceControl.Views.Pace;
using ApexHUD.Windows.RaceControl.Views.TrackMap;

namespace ApexHUD.Windows.RaceControl.Views.Stints;

/// <summary>
/// S-06 Stint Timeline (10 §3, §6; 09 §6.8): the range bar of the shared axis, the lane set menu «Полосы ▾», the gap
/// summary and the lanes (<see cref="StintBars"/>). Frames come from <see cref="ShellViewModel.FrameApplied"/> only
/// while the view is loaded; a hidden tab or a collapsed panel does not update (11 §3.4). The view is created once per
/// slot by the window (<see cref="RaceChartViews.Register"/>) and moved, not rebuilt, when its panel is maximized, so
/// the axis, the pinned time and the selection stay (10 §12).
/// </summary>
public partial class StintTimelineView : UserControl
{
    /// <summary>Lane height in «Анализ» (09 §6.8).</summary>
    public const double AnalysisLaneHeight = 18;

    /// <summary>Lane height elsewhere, «Стратег» (09 §6.8).</summary>
    public const double DefaultLaneHeight = 14;

    private readonly ShellViewModel _shell;
    private readonly ChartWorkspace _charts;
    private bool _attached;

    public StintTimelineView(ShellViewModel shell, ChartWorkspace charts, Func<double>? clock = null)
    {
        _shell = shell;
        _charts = charts;
        ViewModel = new StintTimelineViewModel(charts, clock);
        InitializeComponent();

        Bars = new StintBars { Axis = charts.Axis };
        LanesScroll.Content = Bars;
        AxisBar = new ChartAxisToolbar(charts.Axis);
        AxisBarHost.Content = AxisBar;
        LaneSetButton.SetResourceReference(StyleProperty, "RcFlatButton");
        LaneSetButton.SetResourceReference(FontSizeProperty, LabWorkspace.SizeKeys.LabelFontSize);
        GapSummary.SetResourceReference(TextBlock.FontSizeProperty, LabWorkspace.SizeKeys.LabelFontSize);
        EmptyText.SetResourceReference(TextBlock.FontSizeProperty, LabWorkspace.SizeKeys.TextFontSize);
        LaneSetButton.Click += (_, _) => OpenLaneSetMenu();

        ViewModel.LanesChanged += (_, _) => ShowLanes();
        Bars.LaneClicked += ViewModel.SelectLane;
        Bars.LaneHovered += id => _charts.Selection.Hover(id);
        PreviewKeyDown += OnPreviewKeyDown;

        Loaded += (_, _) => Attach();
        Unloaded += (_, _) => Detach();
        ApplyAppearance();
        ApplyLayout();
        ShowLanes();
    }

    public StintTimelineViewModel ViewModel { get; }

    public StintBars Bars { get; }

    public ChartAxisToolbar AxisBar { get; }

    /// <summary>Takes a frame now (the shell calls this through <see cref="ShellViewModel.FrameApplied"/> while loaded).</summary>
    public void ApplyFrame() => ViewModel.ApplyFrame(_shell.Frame);

    private void Attach()
    {
        if (_attached) return;
        _attached = true;
        _shell.FrameApplied += OnFrame;
        _shell.AppearanceChanged += OnAppearance;
        _shell.LayoutChanged += OnLayout;
        _charts.Selection.HoverChanged += OnHover;
        ViewModel.IsActive = true;
        ApplyAppearance();
        ApplyLayout();
        ApplyFrame();
    }

    private void Detach()
    {
        if (!_attached) return;
        _attached = false;
        _shell.FrameApplied -= OnFrame;
        _shell.AppearanceChanged -= OnAppearance;
        _shell.LayoutChanged -= OnLayout;
        _charts.Selection.HoverChanged -= OnHover;
        ViewModel.IsActive = false;
    }

    private void OnFrame(object? sender, EventArgs e) => ApplyFrame();

    private void OnAppearance(object? sender, EventArgs e) => ApplyAppearance();

    private void OnLayout(object? sender, EventArgs e) => ApplyLayout();

    private void OnHover(object? sender, EventArgs e) => Bars.HoverEntryId = _charts.Selection.HoverEntryId;

    private void ApplyAppearance() => Bars.LabelFontSize = _shell.Sizes.LabelFontSize;

    private void ApplyLayout() =>
        Bars.LaneHeight = _shell.ActiveWorkspace == WorkspaceId.Analysis ? AnalysisLaneHeight : DefaultLaneHeight;

    private void ShowLanes()
    {
        Bars.SetData(ViewModel.Lanes, ViewModel.Gaps, ViewModel.Flags);
        bool empty = ViewModel.Lanes.IsEmpty;
        EmptyText.Text = ViewModel.EmptyText;
        EmptyText.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        GapSummary.Text = TimelineGaps.Summary(ViewModel.Gaps);
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.End && Keyboard.Modifiers == ModifierKeys.None)
        {
            _charts.Axis.GoLive();
            e.Handled = true;
        }
    }

    private void OpenLaneSetMenu()
    {
        var menu = new ContextMenu { PlacementTarget = LaneSetButton, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        foreach (var (set, caption) in new[]
                 {
                     (StintLaneSet.Default, "Мы, выбранная, ★, ±2 Net"),
                     (StintLaneSet.OwnClass, "Весь наш класс"),
                     (StintLaneSet.All, "Все машины"),
                 })
        {
            var item = new MenuItem { Header = caption, IsCheckable = true, IsChecked = ViewModel.LaneSet == set };
            var s = set;
            item.Click += (_, _) => ViewModel.LaneSet = s;
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }
}

/// <summary>
/// Registers the chart sections in a Race Control window (S-06, S-08, S-09): one <see cref="ChartWorkspace"/> for all
/// of them, so every slot and a maximized panel share the axis and the selection (10 §6.1, §12). The host wiring calls
/// this once after creating the window.
/// </summary>
public static class RaceChartViews
{
    public static ChartWorkspace Register(RaceControlWindow window, TrackMapStore trackMaps, ChartWorkspace? charts = null)
    {
        var shared = charts ?? new ChartWorkspace();
        shared.AttachEscape(window.Shell);
        window.SetSectionView(SectionId.Stints, () => new StintTimelineView(window.Shell, shared));
        window.SetSectionView(SectionId.PaceAnalysis, () => new PaceView(window.Shell, shared));
        window.SetSectionView(SectionId.TrackMap, () => new RaceTrackMapView(window.Shell, shared, new RaceTrackMapViewModel(trackMaps, shared.Selection)));
        return shared;
    }
}
