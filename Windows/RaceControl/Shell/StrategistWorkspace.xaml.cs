using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.Telemetry.TrackMap;
using ApexHUD.Windows.RaceControl.Controls.Charts;
using ApexHUD.Windows.RaceControl.Views.Events;
using ApexHUD.Windows.RaceControl.Views.LiveTiming;
using ApexHUD.Windows.RaceControl.Views.Overview;
using ApexHUD.Windows.RaceControl.Views.Pace;
using ApexHUD.Windows.RaceControl.Views.Stints;
using ApexHUD.Windows.RaceControl.Views.Strategy;
using ApexHUD.Windows.RaceControl.Views.Teams;

namespace ApexHUD.Windows.RaceControl.Shell;

/// <summary>
/// UI-04: the Strategist workspace from all M sections (10 §2.2) — S-01 in the window strip, S-02, S-03, S-04, S-05,
/// S-06, S-08 (S-09 as a tab) — and S-10 for the workspaces that have it. <see cref="Register"/> is the registration
/// the host does (05 §12, INT-01): one <see cref="ChartWorkspace"/> per window, so every panel shares one time axis and
/// one selection; one <see cref="TeamFocus"/> keeps the selection of every Live Timing view and of the charts in sync.
/// The XAML part holds the shared styles of the panels of UI-04.
/// </summary>
public partial class StrategistWorkspace : ResourceDictionary
{
    [ThreadStatic] private static StrategistWorkspace? t_shared;

    public StrategistWorkspace() => InitializeComponent();

    /// <summary>The styles of the UI-04 panels, one instance per UI thread (styles belong to a dispatcher).</summary>
    public static StrategistWorkspace Shared => t_shared ??= new StrategistWorkspace();

    public static Style TileStyle => (Style)Shared["rc.Ui04.Tile"];

    public static Style ChipStyle => (Style)Shared["rc.Ui04.Chip"];

    /// <summary>AutomationId of the pace chart of the Strategist (Q5, UX-01).</summary>
    public const string PaceAnswerId = "rc-q5";

    /// <summary>
    /// Registers the sections of UI-02…UI-04 in <paramref name="window"/> with one shared <paramref name="charts"/>:
    /// Live Timing with the synchronized selection, S-03, S-05, S-10, the pace chart with its Q5 anchor in the
    /// Strategist, and S-01 in the window strip. With <paramref name="trackMaps"/> the chart sections of VIZ-01 (S-06, S-08,
    /// S-09) are registered first on the same <paramref name="charts"/>. Never sends anything to iRacing; the only
    /// commands are the history commands of the user's own actions (watchlist ★).
    /// </summary>
    public static TeamFocus Register(RaceControlWindow window, ChartWorkspace charts, IRaceCommandSink? commands = null,
        TrackMapStore? trackMaps = null, Func<TimeSpan>? uiClock = null)
    {
        var shell = window.Shell;
        if (trackMaps != null) RaceChartViews.Register(window, trackMaps, charts);
        charts.AttachEscape(shell);
        var focus = new TeamFocus(shell, charts.Selection);

        window.SetSectionView(SectionId.LiveTiming, () =>
        {
            var view = new LiveTimingView(shell, commands, clock: uiClock);
            focus.Attach(view.ViewModel);
            return view;
        });
        window.SetSectionView(SectionId.PaceAnalysis, () =>
        {
            var view = new PaceView(shell, charts);
            view.Loaded += (_, _) => MarkAnswer(view);
            return view;
        });
        window.SetSectionView(SectionId.Strategy, () => new StrategySummaryView(shell, charts.Selection));
        window.SetSectionView(SectionId.Teams, () => new TeamCardView(shell, charts, commands));
        window.SetSectionView(SectionId.RaceEvents, () => new RaceEventsView(shell, charts, uiClock));
        focus.Overview = InstallOverview(window, uiClock);
        return focus;
    }

    /// <summary>Q5 is the pace chart of the Strategist's chart slot; the same chart elsewhere carries no answer id.</summary>
    private static void MarkAnswer(PaceView view)
    {
        string? slot = PanelUi.SlotKey(view);
        var anchor = Workspaces.StrategistAnswers.First(a => a.AutomationId == PaceAnswerId);
        if (slot == anchor.SlotKey) PanelUi.Id(view, PaceAnswerId, "Q5 · кто быстрее: график темпа");
        else if (AutomationProperties.GetAutomationId(view) == PaceAnswerId) view.ClearValue(AutomationProperties.AutomationIdProperty);
    }

    /// <summary>
    /// S-01 lives in the window strip (10 §2.1, §3): its content goes into the free part of the strip, between the
    /// product and workspace on the left and the hints on the right. The shell's freshness chip is replaced by the S-01
    /// chip, which adds the age of the data (09 §3.2).
    /// </summary>
    public static RaceOverviewView? InstallOverview(RaceControlWindow window, Func<TimeSpan>? uiClock = null)
    {
        if (window.OverviewStrip.Child is not DockPanel dock || dock.Children.Count == 0) return null;
        if (dock.Children[^1] is not Border host) return null;
        if (host.Child is RaceOverviewView existing) return existing;
        var view = new RaceOverviewView(window.Shell, uiClock);
        host.Child = view;
        if (window.StatusChipText.Parent is Border shellChip) shellChip.Visibility = Visibility.Collapsed;
        return view;
    }
}

/// <summary>
/// The focus of the window (05 §3.2, DL-041, DL-042): <see cref="ChartSelection.SelectedEntryId"/> is the team the user
/// selected, else «наша команда» — so until the user picks a team every panel follows OwnEntryId, also when it is
/// assigned automatically. A new OwnEntryId never replaces the user's selection; the focus never changes OwnEntryId
/// and never the camera (nothing is sent anywhere). The selection is synchronous on the UI thread: a click on a row
/// updates every panel before the call returns (UX-05), it does not wait for the 4 Hz frame.
/// </summary>
public sealed class TeamFocus
{
    private readonly ShellViewModel _shell;
    private readonly ChartSelection _selection;
    private readonly List<LiveTimingViewModel> _tables = new();
    private bool _syncing;

    public TeamFocus(ShellViewModel shell, ChartSelection selection)
    {
        _shell = shell;
        _selection = selection;
        _shell.FrameApplied += (_, _) => FollowOwn(_shell.Frame);
        _selection.SelectionChanged += (_, _) => PushToTables();
        FollowOwn(_shell.Frame);
    }

    public ChartSelection Selection => _selection;

    /// <summary>The S-01 view installed in the window strip (null when the strip has no free part).</summary>
    public RaceOverviewView? Overview { get; internal set; }

    public IReadOnlyList<LiveTimingViewModel> Tables => _tables;

    /// <summary>OwnEntryId of a frame: the summary's, else the history's (05 §3.2).</summary>
    public static int? OwnOf(RaceControlFrame frame) => frame.Summary.OwnEntryId ?? frame.History?.OwnEntryId;

    private void FollowOwn(RaceControlFrame frame) => _selection.SetOwnEntry(OwnOf(frame));

    /// <summary>A Live Timing view: its row selection becomes the user's selection of the window, and back.</summary>
    public void Attach(LiveTimingViewModel table)
    {
        _tables.Add(table);
        table.SelectionChanged += (_, _) =>
        {
            if (_syncing) return;
            _selection.Select(table.SelectedEntryId);
        };
        Sync(table);
    }

    private void PushToTables()
    {
        foreach (var t in _tables) Sync(t);
    }

    private void Sync(LiveTimingViewModel table)
    {
        if (table.SelectedEntryId == _selection.UserSelectedEntryId) return;
        _syncing = true;
        try { table.Select(_selection.UserSelectedEntryId); }
        finally { _syncing = false; }
    }
}
