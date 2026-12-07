using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.Theme;
using ApexHUD.Windows.RaceControl.Controls.Charts;
using ApexHUD.Windows.RaceControl.Shell;
using ApexHUD.Windows.RaceControl.Views.Strategy;
using K = ApexHUD.Core.Theme.LabWorkspace.SizeKeys;

namespace ApexHUD.Windows.RaceControl.Views.Events;

/// <summary>
/// S-10 Race Events (10 §3): filter buttons and the feed, newest first. Line visuals are pooled and re-filled, the feed
/// is rebuilt at most once a second (10 §11.1). A click on a line selects the team and pins the time cursor. In the
/// Engineer's «Алерты» slot the default filter is «Алерты» (10 §2.3).
/// </summary>
public sealed class RaceEventsView : UserControl
{
    private static readonly (EventFilter Filter, string Title)[] Filters =
    [
        (EventFilter.All, "Все"), (EventFilter.Pits, "Питы"), (EventFilter.Drivers, "Пилоты"), (EventFilter.Flags, "Флаги"),
        (EventFilter.Data, "Данные"), (EventFilter.Marks, "✎"), (EventFilter.Alerts, "Алерты"),
    ];

    private readonly RaceEventsViewModel _vm;
    private readonly Button[] _filterButtons = new Button[Filters.Length];
    private readonly StackPanel _list;
    private readonly TextBlock _empty;
    private readonly List<Row> _rows = new();
    private readonly DispatcherTimer _timer;
    private bool _slotResolved;

    private sealed class Row
    {
        public required Border Root;
        public required TextBlock Time, Tag, Text, Repeat;
        public EventItem? Item;
    }

    public RaceEventsView(ShellViewModel? shell, ChartWorkspace charts, Func<TimeSpan>? clock = null)
        : this(shell, new RaceEventsViewModel(charts.Selection, charts.Axis, clock))
    {
    }

    public RaceEventsView(ShellViewModel? shell, RaceEventsViewModel viewModel)
    {
        _vm = viewModel;
        PanelUi.Id(this, "rc-section-s10", "События");
        var root = new DockPanel { Margin = new Thickness(6, 2, 6, 2), LastChildFill = true };

        var bar = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 2) };
        for (int i = 0; i < Filters.Length; i++)
        {
            var (filter, title) = Filters[i];
            var b = PanelUi.FlatButton(PanelUi.Text(K.LabelFontSize, bold: true, text: title.ToUpperInvariant()), "Фильтр " + title);
            PanelUi.Id(b, "rc-s10-filter-" + filter.ToString().ToLowerInvariant(), "Фильтр " + title);
            b.Click += (_, _) => _vm.SetFilter(filter);
            bar.Children.Add(b);
            _filterButtons[i] = b;
        }
        DockPanel.SetDock(bar, Dock.Top);
        root.Children.Add(bar);

        _list = new StackPanel();
        _empty = PanelUi.Text(K.TextFontSize, LabTheme.Muted);
        _empty.Margin = new Thickness(4, 6, 4, 0);
        var listHost = new StackPanel { Children = { _empty, _list } };
        var scroll = new ScrollViewer
        {
            Content = listHost,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Focusable = false,
        };
        root.Children.Add(scroll);
        Content = root;

        _vm.Changed += (_, _) => Render();
        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(500) };
        _timer.Tick += (_, _) => { if (IsVisible) _vm.Tick(); };
        Loaded += OnLoaded;
        Unloaded += (_, _) => _timer.Stop();
        if (shell != null)
        {
            shell.FrameApplied += (_, _) => _vm.ApplyFrame(shell.Frame); // alerts are kept even while hidden
            _vm.ApplyFrame(shell.Frame);
        }
        Render();
    }

    public RaceEventsViewModel ViewModel => _vm;

    /// <summary>Default filter of the slot: «Алерты» in the Engineer's alerts slot (10 §2.3), «Все» elsewhere.</summary>
    public static EventFilter DefaultFilterForSlot(string? slotKey) => slotKey == "engineer.alerts" ? EventFilter.Alerts : EventFilter.All;

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _timer.Start();
        if (!_slotResolved)
        {
            _slotResolved = true;
            _vm.SetDefaultFilter(DefaultFilterForSlot(PanelUi.SlotKey(this)));
        }
        _vm.Tick();
    }

    private void Render()
    {
        for (int i = 0; i < Filters.Length; i++)
            if (_filterButtons[i].Content is TextBlock t)
                t.Foreground = Filters[i].Filter == _vm.Filter ? LabTheme.Gold : LabWorkspace.TextSecondary;

        var items = _vm.Items;
        _empty.Text = _vm.EmptyText;
        _empty.Visibility = items.IsEmpty ? Visibility.Visible : Visibility.Collapsed;
        while (_rows.Count < items.Length) NewRow();
        for (int i = 0; i < _rows.Count; i++)
        {
            var r = _rows[i];
            if (i >= items.Length)
            {
                r.Root.Visibility = Visibility.Collapsed;
                r.Item = null;
                continue;
            }
            var it = items[i];
            r.Item = it;
            r.Root.Visibility = Visibility.Visible;
            r.Time.Text = it.Time;
            r.Tag.Text = it.Tag;
            r.Tag.Foreground = it.IsAlert
                ? it.Severity switch
                {
                    AlertSeverity.Critical => LabWorkspace.RedOnHighlight,
                    AlertSeverity.Warning => LabWorkspace.Warning,
                    _ => LabTheme.BlueText,
                }
                : it.Category == EventCategory.Marks ? LabWorkspace.Manual
                : it.IsPause ? LabWorkspace.Warning
                : LabWorkspace.TextSecondary;
            r.Text.Text = it.Text;
            r.Text.ToolTip = it.Text;
            r.Repeat.Text = it.Repeat > 1 ? "×" + it.Repeat : "";
            r.Root.Background = it.IsAtPinned ? LabWorkspace.Selected : Brushes.Transparent;
            r.Root.BorderBrush = it.IsAtPinned ? LabWorkspace.SelectedEdge : Brushes.Transparent;
        }
    }


    private Row NewRow()
    {
        var g = new Grid();
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(62) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(58) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var time = PanelUi.Number(K.CaptionFontSize, LabWorkspace.TextSecondary);
        var tag = PanelUi.Text(K.CaptionFontSize, bold: true);
        var text = PanelUi.Text(K.SecondaryFontSize);
        var repeat = PanelUi.Number(K.CaptionFontSize, LabWorkspace.TextSecondary);
        repeat.Margin = new Thickness(4, 0, 2, 0);
        Grid.SetColumn(tag, 1); Grid.SetColumn(text, 2); Grid.SetColumn(repeat, 3);
        g.Children.Add(time); g.Children.Add(tag); g.Children.Add(text); g.Children.Add(repeat);
        var root = new Border
        {
            Child = g,
            Padding = new Thickness(4, 1, 4, 1),
            BorderThickness = new Thickness(LabWorkspace.SelectedEdgeWidth, 0, 0, 0),
            Cursor = Cursors.Hand,
        };
        var row = new Row { Root = root, Time = time, Tag = tag, Text = text, Repeat = repeat };
        root.MouseLeftButtonUp += (_, e) =>
        {
            if (row.Item is { } item)
            {
                _vm.GoToEvent(item);
                e.Handled = true;
            }
        };
        _list.Children.Add(root);
        _rows.Add(row);
        return row;
    }
}
