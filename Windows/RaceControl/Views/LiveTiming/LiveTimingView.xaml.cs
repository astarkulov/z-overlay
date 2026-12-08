using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.Telemetry;
using ApexHUD.Core.Theme;
using ApexHUD.Windows.RaceControl.Controls;
using ApexHUD.Windows.RaceControl.Shell;

namespace ApexHUD.Windows.RaceControl.Views.LiveTiming;

/// <summary>
/// S-02 Advanced Live Timing (04 §5, 10 §4): toolbar (class segments, «Только watchlist N», preset, column chooser),
/// the <see cref="TimingGrid"/>, the legend of signs. Frames come from <see cref="ShellViewModel.FrameApplied"/> and are
/// applied as a diff in chunks of ≤ 4 ms at <see cref="DispatcherPriority.Background"/> (B-10); a hidden view does
/// not apply frames until it is shown again (11 §3.4). Density follows the window (10 §12). Registered in the window
/// with <c>RaceControlWindow.SetSectionView(SectionId.LiveTiming, …)</c>; the preset defaults to the one of its slot
/// (10 §4.2: Инженер — Компактный, Стратег — Стратегия, Пит-уолл — Питы, Тайминг — Полный).
/// </summary>
public partial class LiveTimingView : UserControl
{
    private readonly LiveTimingViewModel _vm;
    private readonly ShellViewModel? _shell;
    private readonly TimingGrid _grid;
    private readonly DispatcherTimer _timer;
    private readonly bool _presetGiven;
    private bool _presetResolved;
    private bool _chunkScheduled;
    private Popup? _chooser;
    private TextBox? _chooserSearch;
    private StackPanel? _chooserList;

    /// <param name="shell">Shell state of the window: frames, density, navigation. Null in isolation (tests).</param>
    /// <param name="commands">Command entry for the watchlist (05 §12).</param>
    /// <param name="preset">Column preset; null = the default of the slot the view is placed in.</param>
    /// <param name="userColumns">Saved user columns (<c>UserColumns</c>).</param>
    /// <param name="userBase">The built-in preset the user columns came from.</param>
    /// <param name="clock">UI clock for the freeze and ▲/▼ (tests pass a fake).</param>
    public LiveTimingView(
        ShellViewModel? shell = null,
        IRaceCommandSink? commands = null,
        ColumnPresetId? preset = null,
        IReadOnlyList<string>? userColumns = null,
        ColumnPresetId userBase = ColumnPresetId.Strategy,
        Func<TimeSpan>? clock = null)
    {
        InitializeComponent();
        _shell = shell;
        _presetGiven = preset.HasValue;
        _vm = new LiveTimingViewModel(preset ?? ColumnPresetId.Strategy, commands, clock,
            shell?.Density ?? DensityMode.Comfortable, userColumns, userBase);
        _grid = new TimingGrid(_vm);
        GridHost.Child = _grid;

        _grid.RowContextMenuRequested += (_, e) => OpenRowMenu(e.Row, e.Element);
        _grid.TeamCardRequested += (_, e) => OpenTeamCard(e.Row.EntryId);
        _vm.PropertyChanged += OnViewModelChanged;
        _vm.SelectionChanged += (_, _) => SelectionChanged?.Invoke(this, EventArgs.Empty);

        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(250) };
        _timer.Tick += (_, _) => { if (IsVisible) _vm.Tick(); };
        Loaded += OnLoaded;
        Unloaded += (_, _) => _timer.Stop();
        IsVisibleChanged += (_, _) => { if (IsVisible && _vm.HasPendingFrame) ScheduleChunk(); };

        if (shell != null)
        {
            shell.FrameApplied += (_, _) => OnFrame(shell.Frame);
            shell.AppearanceChanged += (_, _) => _vm.SetDensity(shell.Density);
            if (!ReferenceEquals(shell.Frame, RaceControlFrame.Empty)) OnFrame(shell.Frame);
        }

        BuildLegend();
        RebuildFilters();
        UpdatePresetText();
    }

    public LiveTimingViewModel ViewModel => _vm;

    public TimingGrid Grid => _grid;

    /// <summary>The selected EntryId changed (for the shared selection of the window, 10 §11.4).</summary>
    public event EventHandler? SelectionChanged;

    /// <summary>Default preset of a slot (10 §4.2 «Где по умолчанию», 10 §2.3).</summary>
    public static ColumnPresetId DefaultPresetForSlot(string? slotKey) => slotKey switch
    {
        "engineer.timing" => ColumnPresetId.Compact,
        "pitwall.timing" => ColumnPresetId.Pits,
        "timing.full" => ColumnPresetId.Full,
        _ => ColumnPresetId.Strategy,
    };

    // ---------------------------------------------------------------- frames (B-10)

    private void OnFrame(RaceControlFrame frame)
    {
        _vm.BeginFrame(frame);
        ScheduleChunk();
    }

    private void ScheduleChunk()
    {
        if (_chunkScheduled) return;
        _chunkScheduled = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, RunChunk);
    }

    private void RunChunk()
    {
        _chunkScheduled = false;
        if (!IsVisible) return; // hidden tab: the latest frame waits (11 §3.4)
        if (!_vm.ApplyStep(LiveTimingViewModel.ChunkBudget)) ScheduleChunk();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _timer.Start();
        if (!_presetResolved && !_presetGiven && _vm.Preset != ColumnPresetId.User)
        {
            _presetResolved = true;
            _vm.SelectPreset(DefaultPresetForSlot(SlotKey()));
        }
        if (_vm.HasPendingFrame) ScheduleChunk();
    }

    /// <summary>The key of the window slot this view is in (its AutomationId «rc-slot-…», set by the shell).</summary>
    private string? SlotKey()
    {
        const string prefix = "rc-slot-";
        for (DependencyObject? d = this; d != null; d = (d is Visual v ? VisualTreeHelper.GetParent(v) : null) ?? LogicalTreeHelper.GetParent(d))
            if (d is FrameworkElement fe && AutomationProperties.GetAutomationId(fe) is { } id && id.StartsWith(prefix, StringComparison.Ordinal))
                return id[prefix.Length..];
        return null;
    }

    // ---------------------------------------------------------------- toolbar

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(LiveTimingViewModel.ClassSegments):
            case nameof(LiveTimingViewModel.ClassFilter):
            case nameof(LiveTimingViewModel.WatchlistOnly):
            case nameof(LiveTimingViewModel.WatchlistCount):
                RebuildFilters();
                break;
            case nameof(LiveTimingViewModel.PresetCaption):
                UpdatePresetText();
                break;
            case nameof(LiveTimingViewModel.Columns):
                if (_chooser is { IsOpen: true }) RebuildChooser();
                break;
            case nameof(LiveTimingViewModel.LastError):
                ErrorText.Text = _vm.LastError ?? "";
                ErrorBar.Visibility = _vm.LastError is null ? Visibility.Collapsed : Visibility.Visible;
                break;
        }
    }

    private void UpdatePresetText() => PresetText.Text = "Пресет: " + _vm.PresetCaption + " ▾";

    /// <summary>Class segments with a stripe and a counter (09 §6.13), then «★ Только watchlist N» (10 §4.4).</summary>
    private void RebuildFilters()
    {
        FilterPanel.Children.Clear();
        foreach (var seg in _vm.ClassSegments)
        {
            bool active = seg.ClassId == _vm.ClassFilter;
            var content = new StackPanel { Orientation = Orientation.Horizontal };
            if (seg.ClassId != null)
            {
                var stripe = new Border
                {
                    Width = 4,
                    Height = 12,
                    Margin = new Thickness(0, 0, 5, 0),
                    Background = seg.ColorRgb == 0 ? LabTheme.Muted
                        : FormatHelpers.GetFrozenBrush("#" + seg.ColorRgb.ToString("X6", CultureInfo.InvariantCulture)),
                    RenderTransform = new SkewTransform(LabTheme.StripeSkew, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                };
                content.Children.Add(stripe);
            }
            // The class name is a name, not a number: proportional digits («GT4»); the counter after it is tabular (UI-10M)
            var name = Label(seg.Name, active ? LabTheme.Text : LabWorkspace.TextSecondary, bold: active);
            System.Windows.Documents.Typography.SetNumeralAlignment(name, FontNumeralAlignment.Normal);
            content.Children.Add(name);
            content.Children.Add(Label(" " + seg.Count.ToString(CultureInfo.InvariantCulture), active ? LabWorkspace.TextSecondary : LabTheme.Muted));
            var b = FlatButton(content, active);
            var classId = seg.ClassId;
            b.Click += (_, _) => _vm.SetClassFilter(classId);
            AutomationProperties.SetAutomationId(b, "rc-s02-class-" + (classId?.ToString(CultureInfo.InvariantCulture) ?? "all"));
            AutomationProperties.SetName(b, seg.Name + " " + seg.Count.ToString(CultureInfo.InvariantCulture));
            FilterPanel.Children.Add(b);
        }

        var watch = new StackPanel { Orientation = Orientation.Horizontal };
        var star = LabWorkspaceIcons.Create(_vm.WatchlistOnly ? LabWorkspaceIcons.StarFilled : LabWorkspaceIcons.StarOutline,
            _vm.WatchlistOnly ? LabTheme.Gold : LabWorkspace.TextSecondary);
        star.Margin = new Thickness(0, 0, 5, 0);
        star.VerticalAlignment = VerticalAlignment.Center;
        watch.Children.Add(star);
        watch.Children.Add(Label("Только watchlist", _vm.WatchlistOnly ? LabTheme.Text : LabWorkspace.TextSecondary, bold: _vm.WatchlistOnly));
        watch.Children.Add(Label(" " + _vm.WatchlistCount.ToString(CultureInfo.InvariantCulture), _vm.WatchlistOnly ? LabWorkspace.TextSecondary : LabTheme.Muted));
        var wb = FlatButton(watch, _vm.WatchlistOnly);
        wb.Margin = new Thickness(8, 0, 4, 0);
        wb.Click += (_, _) => _vm.SetWatchlistOnly(!_vm.WatchlistOnly);
        AutomationProperties.SetAutomationId(wb, "rc-s02-watchlist");
        AutomationProperties.SetName(wb, "Только watchlist");
        FilterPanel.Children.Add(wb);
    }

    private Button FlatButton(object content, bool active)
    {
        var b = new Button { Style = (Style)FindResource("LtFlatButton"), Content = content };
        if (active) b.Background = LabWorkspace.LineStrong; // 09 §6.3: active chip — LineStrong
        return b;
    }

    private static TextBlock Label(string text, Brush brush, bool bold = false)
    {
        var t = new TextBlock
        {
            Text = text,
            Foreground = brush,
            FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
            VerticalAlignment = VerticalAlignment.Center,
        };
        t.SetResourceReference(TextBlock.FontSizeProperty, LabWorkspace.SizeKeys.LabelFontSize);
        return t;
    }

    /// <summary>Legend (10 §2.2): every origin sign with words, so origin is never only a colour (AC-UX-06).</summary>
    private void BuildLegend()
    {
        LegendPanel.Children.Clear();
        AddText("≈", "оценка или прогноз");
        AddText("○", "наблюдение");
        AddIcon(LabWorkspaceIcons.Pencil, LabWorkspace.Manual, "ваша отметка");
        AddText("*", "ваше допущение");
        AddText("≥", "неполная история");
        AddText("—", "нет данных");
        AddText("?", "не видели");
        AddIcon(LabWorkspaceIcons.Diamond, LabTheme.Purple, "лучший круг класса");
        AddIcon(LabWorkspaceIcons.Warning, LabWorkspace.Warning, "отклонение");

        void AddText(string sign, string words)
        {
            var p = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 12, 0) };
            p.Children.Add(Caption(sign, LabTheme.Text, bold: true));
            p.Children.Add(Caption(" " + words, LabWorkspace.TextSecondary));
            LegendPanel.Children.Add(p);
        }

        void AddIcon(LabWorkspaceIcon icon, Brush brush, string words)
        {
            var p = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 12, 0) };
            var el = LabWorkspaceIcons.Create(icon, brush, 11);
            el.VerticalAlignment = VerticalAlignment.Center;
            p.Children.Add(el);
            p.Children.Add(Caption(" " + words, LabWorkspace.TextSecondary));
            LegendPanel.Children.Add(p);
        }

        static TextBlock Caption(string text, Brush brush, bool bold = false)
        {
            var t = new TextBlock { Text = text, Foreground = brush, FontWeight = bold ? FontWeights.Bold : FontWeights.Normal, VerticalAlignment = VerticalAlignment.Center };
            t.SetResourceReference(TextBlock.FontSizeProperty, LabWorkspace.SizeKeys.CaptionFontSize);
            return t;
        }
    }

    // ---------------------------------------------------------------- presets and columns (10 §4.2, §12)

    private void PresetButton_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = PresetButton, Placement = PlacementMode.Bottom };
        foreach (var p in new[] { ColumnPresetId.Compact, ColumnPresetId.Strategy, ColumnPresetId.Pits, ColumnPresetId.Pace, ColumnPresetId.Full })
            menu.Items.Add(PresetItem(p, TimingColumns.PresetTitle(p)));
        if (_vm.UserColumns.Count > 0)
            menu.Items.Add(PresetItem(ColumnPresetId.User, "Свой (на основе " + TimingColumns.PresetTitleGenitive(_vm.UserBase) + ")"));
        menu.IsOpen = true;

        MenuItem PresetItem(ColumnPresetId preset, string header)
        {
            var item = new MenuItem { Header = header, IsCheckable = true, IsChecked = _vm.Preset == preset };
            item.Click += (_, _) => _vm.SelectPreset(preset);
            return item;
        }
    }

    private void ColumnsButton_Click(object sender, RoutedEventArgs e)
    {
        if (_chooser is null)
        {
            _chooserSearch = new TextBox { Margin = new Thickness(0, 0, 0, 6), MinWidth = 220 };
            AutomationProperties.SetName(_chooserSearch, "Поиск колонки");
            _chooserSearch.TextChanged += (_, _) => RebuildChooser();
            var reset = new Button { Style = (Style)FindResource("LtFlatButton"), Content = Label("Сброс", LabWorkspace.TextSecondary) };
            reset.Click += (_, _) => _vm.ResetColumns();
            var top = new DockPanel();
            DockPanel.SetDock(reset, Dock.Right);
            top.Children.Add(reset);
            top.Children.Add(_chooserSearch);
            _chooserList = new StackPanel();
            var root = new DockPanel();
            DockPanel.SetDock(top, Dock.Top);
            root.Children.Add(top);
            root.Children.Add(new ScrollViewer { Content = _chooserList, MaxHeight = 460, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
            _chooser = new Popup
            {
                PlacementTarget = ColumnsButton,
                Placement = PlacementMode.Bottom,
                StaysOpen = false,
                Child = new Border
                {
                    Background = LabWorkspace.Tooltip,
                    BorderBrush = LabWorkspace.TooltipBorder,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(3),
                    Padding = new Thickness(10, 8, 10, 8),
                    Child = root,
                },
            };
        }
        RebuildChooser();
        _chooser.IsOpen = true;
    }

    /// <summary>
    /// Column chooser (10 §4.2): search, groups Позиции / Время / Питы / Стратегия / Шины / Качество; a check shows or
    /// hides, ↑ ↓ reorder; columns of another stage are listed with A or O and cannot be shown; the pinned group is fixed.
    /// </summary>
    private void RebuildChooser()
    {
        if (_chooserList is null) return;
        _chooserList.Children.Clear();
        string q = _chooserSearch?.Text.Trim() ?? "";
        var visible = _vm.Columns.Select(c => c.Id).ToList();
        var pinned = TimingColumns.PinnedIds(_vm.AllClasses);
        foreach (var group in Enum.GetValues<ColumnGroup>())
        {
            var cols = TimingColumns.All.Where(c => c.Group == group && c.Id != TimingColumns.Watch
                && (q.Length == 0 || c.HeaderText.Contains(q, StringComparison.OrdinalIgnoreCase) || c.Id.Contains(q, StringComparison.OrdinalIgnoreCase)))
                .ToList();
            if (cols.Count == 0) continue;
            var title = Label(GroupTitle(group).ToUpperInvariant(), LabTheme.Muted, bold: true);
            title.Margin = new Thickness(0, 6, 0, 2);
            _chooserList.Children.Add(title);
            foreach (var c in cols)
            {
                bool available = TimingColumns.IsAvailable(c);
                bool isPinned = pinned.Contains(c.Id);
                bool shown = visible.Contains(c.Id);
                var row = new DockPanel { Margin = new Thickness(0, 1, 0, 1) };
                if (shown && !isPinned)
                {
                    var id = c.Id;
                    var down = SmallButton("▼", () => _vm.MoveColumn(id, NonPinnedIndex(id) + 1));
                    var up = SmallButton("▲", () => _vm.MoveColumn(id, NonPinnedIndex(id) - 1));
                    DockPanel.SetDock(down, Dock.Right);
                    DockPanel.SetDock(up, Dock.Right);
                    row.Children.Add(down);
                    row.Children.Add(up);
                }
                string suffix = !available ? (c.Stage == ColumnStage.Advanced ? "  A" : "  O") : isPinned ? "  · закреплена" : "";
                var check = new CheckBox
                {
                    IsChecked = shown,
                    IsEnabled = available && !isPinned,
                    Content = Label(c.HeaderText + suffix, available ? LabTheme.Text : LabTheme.Muted),
                    ToolTip = c.Description,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                var columnId = c.Id;
                check.Checked += (_, _) => _vm.ShowColumn(columnId);
                check.Unchecked += (_, _) => _vm.HideColumn(columnId);
                row.Children.Add(check);
                _chooserList.Children.Add(row);
            }
        }
    }

    private int NonPinnedIndex(string id)
    {
        int pinned = _vm.PinnedCount;
        for (int i = pinned; i < _vm.Columns.Length; i++)
            if (_vm.Columns[i].Id == id) return i - pinned;
        return -1;
    }

    private Button SmallButton(string text, Action click)
    {
        var b = new Button { Style = (Style)FindResource("LtFlatButton"), Content = Label(text, LabWorkspace.TextSecondary), Padding = new Thickness(4, 0, 4, 0) };
        b.Click += (_, _) => click();
        return b;
    }

    private static string GroupTitle(ColumnGroup g) => g switch
    {
        ColumnGroup.Positions => "Позиции",
        ColumnGroup.Time => "Время",
        ColumnGroup.Pits => "Питы",
        ColumnGroup.Strategy => "Стратегия",
        ColumnGroup.Tyres => "Шины",
        _ => "Качество",
    };

    // ---------------------------------------------------------------- row menu (10 §4.4)

    /// <summary>
    /// Row menu: «В watchlist», «Сравнить с выбранной» (A), «Карточка команды», «Визиты». No camera item (02).
    /// The order stays frozen while the menu is open (10 §4.5).
    /// </summary>
    private void OpenRowMenu(RowViewModel row, FrameworkElement target)
    {
        var menu = new ContextMenu { PlacementTarget = target, Placement = PlacementMode.MousePoint };
        var watch = new MenuItem { Header = row.IsWatched ? "Убрать из watchlist" : "В watchlist", InputGestureText = "S" };
        watch.Click += (_, _) => _vm.ToggleWatch(row.EntryId);
        menu.Items.Add(watch);
        menu.Items.Add(new MenuItem { Header = "Сравнить с выбранной (этап Advanced)", IsEnabled = false });
        var card = new MenuItem { Header = "Карточка команды", InputGestureText = "Enter" };
        card.Click += (_, _) => OpenTeamCard(row.EntryId);
        menu.Items.Add(card);
        var visits = new MenuItem { Header = "Визиты" };
        visits.Click += (_, _) => OpenTeamCard(row.EntryId);
        menu.Items.Add(visits);
        menu.Opened += (_, _) => _vm.SetContextMenuOpen(true);
        menu.Closed += (_, _) => _vm.SetContextMenuOpen(false);
        menu.IsOpen = true;
    }

    /// <summary>Enter or «Карточка команды»: the row becomes the selected team and S-05 is brought on screen (UX-11).</summary>
    private void OpenTeamCard(int entryId)
    {
        _vm.Select(entryId);
        _shell?.NavigateTo(SectionId.Teams);
    }
}
