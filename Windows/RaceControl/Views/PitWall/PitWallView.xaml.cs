using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.Theme;
using ApexHUD.Windows.RaceControl.Controls;
using ApexHUD.Windows.RaceControl.Shell;

namespace ApexHUD.Windows.RaceControl.Views.PitWall;

/// <summary>Which part of S-04 a view shows (10 §5.1): a slot holds one part, a standalone view all of it.</summary>
public enum PitWallPart : byte
{
    /// <summary>Decided on load from the slot the shell put the view in (<see cref="PitWallView.PartForSlot"/>).</summary>
    Auto = 0,
    /// <summary>Queue column 700 px on the left, monitor and visit history on the right (10 §5.1).</summary>
    Full = 1,
    /// <summary>The left column of the Pit Wall workspace: queue, closed visits, coverage, «скоро в боксы», keys.</summary>
    Queue = 2,
    /// <summary>The queue panel of another workspace («Очередь Pit Wall» in «Стратег», 10 §2.2): cards only.</summary>
    CompactQueue = 3,
    /// <summary>The right part: pit-lane monitor (10 §5.5) and visit history with the undo toast.</summary>
    Monitor = 4,
}

/// <summary>
/// Pit Wall S-04 (04 §6, 10 §5, 09 §6.7, §6.10). One <see cref="PitWallViewModel"/> serves every view of the window;
/// a view shows the part of its slot. User actions go to the view-model only, which turns them into
/// <see cref="RaceCommand"/>s through <see cref="IRaceCommandSink"/>. Race Control never switches the iRacing camera.
/// <para>Keys (10 §9): 1…0, Enter, Tab / Shift+Tab and Esc work while the keyboard focus is in the queue column (never in
/// a text field: the view has none); Ctrl+Z / Ctrl+Y / Ctrl+Shift+Z anywhere in the view. Esc reaches the second step
/// through the window's cascade (<see cref="PitWallViewModel.ConnectTo"/>), and directly when the view is used alone.</para>
/// </summary>
public partial class PitWallView : UserControl
{
    /// <summary>10 §5.1: the queue column is 700 px wide in the full layout.</summary>
    public const double QueueColumnWidth = 700;

    private readonly PitWallViewModel _vm;
    private readonly PitWallPart _requested;
    private readonly DispatcherTimer _timer;
    private PitWallPart _part;

    /// <param name="viewModel">Shared view-model of the window.</param>
    /// <param name="part">Part to show; <see cref="PitWallPart.Auto"/> — by the slot, the full layout outside a slot.</param>
    public PitWallView(PitWallViewModel viewModel, PitWallPart part = PitWallPart.Auto)
    {
        _vm = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        _requested = Enum.IsDefined(part) ? part : PitWallPart.Auto;
        InitializeComponent();
        DataContext = _vm;
        Schematic.Source = _vm;

        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(250) };
        _timer.Tick += (_, _) => _vm.Tick();

        _vm.PropertyChanged += OnViewModelChanged;
        _vm.MonitorChanged += OnMonitorChanged;
        Loaded += OnLoaded;
        Unloaded += (_, _) => _timer.Stop();

        ApplyPart(_requested == PitWallPart.Auto ? PitWallPart.Full : _requested);
    }

    public PitWallViewModel ViewModel => _vm;

    /// <summary>The part shown now.</summary>
    public PitWallPart Part => _part;

    /// <summary>
    /// Registers S-04 in the window (05 §12: views of UI-02…UI-04 go through <see cref="RaceControlWindow.SetSectionView"/>):
    /// the view-model takes the shell's frames and Esc step; every slot of S-04 gets its own view of the same view-model.
    /// </summary>
    public static void Register(RaceControlWindow window, PitWallViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(viewModel);
        viewModel.ConnectTo(window.Shell);
        window.SetSectionView(SectionId.PitWall, () => new PitWallView(viewModel));
    }

    /// <summary>
    /// Part for a slot key of <see cref="Workspaces"/> (10 §2.2, §2.3, §5.1): «*.monitor» — monitor and history; another
    /// slot of the Pit Wall workspace — the queue column; a slot of another workspace — the compact queue; none — all.
    /// </summary>
    public static PitWallPart PartForSlot(string? slotKey)
    {
        if (string.IsNullOrEmpty(slotKey)) return PitWallPart.Full;
        if (slotKey.EndsWith(".monitor", StringComparison.Ordinal)) return PitWallPart.Monitor;
        var found = Workspaces.FindSlot(slotKey);
        if (found is { } f && f.Workspace.Id == WorkspaceId.PitWall) return PitWallPart.Queue;
        return PitWallPart.CompactQueue;
    }

    /// <summary>
    /// The slot key of the shell panel around this view: the window marks each slot with the automation id
    /// «rc-slot-&lt;key&gt;» (UI-01); read only, null outside a slot.
    /// </summary>
    public string? FindSlotKey()
    {
        const string prefix = "rc-slot-";
        DependencyObject? d = this;
        while (d != null)
        {
            if (d is FrameworkElement fe && AutomationProperties.GetAutomationId(fe) is { } id
                && id.StartsWith(prefix, StringComparison.Ordinal))
                return id[prefix.Length..];
            d = (d is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : null) ?? LogicalTreeHelper.GetParent(d);
        }
        return null;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_requested == PitWallPart.Auto) ApplyPart(PartForSlot(FindSlotKey()));
        _timer.Start();
        _vm.Tick();
        Schematic.InvalidateVisual();
    }

    /// <summary>Shows the columns and blocks of <paramref name="part"/>.</summary>
    public void ApplyPart(PitWallPart part)
    {
        if (part == PitWallPart.Auto) part = PitWallPart.Full;
        _part = part;
        bool left = part is PitWallPart.Full or PitWallPart.Queue or PitWallPart.CompactQueue;
        bool right = part is PitWallPart.Full or PitWallPart.Monitor;
        QueueRoot.Visibility = left ? Visibility.Visible : Visibility.Collapsed;
        RightRoot.Visibility = right ? Visibility.Visible : Visibility.Collapsed;
        ColumnGap.Width = new GridLength(left && right ? LabWorkspace.PanelGap : 0);
        QueueColumn.Width = part == PitWallPart.Full ? new GridLength(QueueColumnWidth) : left ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        RightColumn.Width = right ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        QueueDetails.Visibility = part == PitWallPart.CompactQueue ? Visibility.Collapsed : Visibility.Visible;
        QueueHeader.Visibility = part == PitWallPart.CompactQueue ? Visibility.Collapsed : Visibility.Visible;
        // The toast lives at the bottom of the history panel (09 §6.10); the compact queue has none, so it shows its own
        QueueToast.Visibility = part == PitWallPart.CompactQueue ? Visibility.Visible : Visibility.Collapsed;
        UpdatePastEditor();
    }

    // ---------------- Past-visit panel (10 §5.4) ----------------

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(PitWallViewModel.IsPastEditorOpen) or nameof(PitWallViewModel.PastEditorHost))
            UpdatePastEditor();
    }

    private void UpdatePastEditor()
    {
        bool mine = _vm.IsPastEditorOpen && (_vm.PastEditorHost == null || ReferenceEquals(_vm.PastEditorHost, this));
        bool inLeft = _part is PitWallPart.Full or PitWallPart.Queue or PitWallPart.CompactQueue;
        PastEditorLeft.Visibility = mine && inLeft ? Visibility.Visible : Visibility.Collapsed;
        PastEditorRight.Visibility = mine && !inLeft ? Visibility.Visible : Visibility.Collapsed;
    }

    private void EditVisit_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: VisitRow row }) _vm.OpenVisitEditor(row.Key, this);
        else if (sender is FrameworkElement { DataContext: MoreCardRow more }) _vm.OpenVisitEditor(more.Key, this);
    }

    private void HistoryList_KeyDown(object sender, KeyEventArgs e)
    {
        // 10 §9: Enter — the visit in the history
        if (e.Key == Key.Enter && HistoryList.SelectedItem is VisitRow row)
        {
            _vm.OpenVisitEditor(row.Key, this);
            e.Handled = true;
        }
    }

    private void HistoryList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (HistoryList.SelectedItem is VisitRow row) _vm.OpenVisitEditor(row.Key, this);
    }

    // ---------------- Queue input (10 §5.2, §9) ----------------

    private void QueueRoot_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        // Any click in the queue holds the auto-focus for 1.5 s (10 §5.2) and gives the queue the keys 1…0
        _vm.NoteInput();
        if (!QueueRoot.IsKeyboardFocusWithin) Keyboard.Focus(QueueRoot);
    }

    private void Card_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        // Buttons of the card handle their own clicks; a click elsewhere on the card is a manual focus
        if (sender is FrameworkElement { DataContext: QueueCardViewModel card })
        {
            _vm.FocusCard(card.Key);
            e.Handled = true;
        }
    }

    private void QueueRoot_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.OriginalSource is TextBoxBase) return;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (HandleQueueKey(key, Keyboard.Modifiers)) e.Handled = true;
    }

    private void View_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.OriginalSource is TextBoxBase) return;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (HandleUndoKey(key, Keyboard.Modifiers)) e.Handled = true;
    }

    /// <summary>Ctrl+Z, Ctrl+Y, Ctrl+Shift+Z (10 §5.4, §9). True when the key was one of them.</summary>
    public bool HandleUndoKey(Key key, ModifierKeys modifiers)
    {
        if ((modifiers & ModifierKeys.Control) == 0 || (modifiers & ModifierKeys.Alt) != 0) return false;
        bool shift = (modifiers & ModifierKeys.Shift) != 0;
        if (key == Key.Z)
        {
            if (shift) _vm.Redo();
            else _vm.Undo();
            return true;
        }
        if (key == Key.Y && !shift)
        {
            _vm.Redo();
            return true;
        }
        return false;
    }

    /// <summary>Keys of the queue (10 §9): 1…0 marks, Enter finishes a step, Tab / Shift+Tab next card, Esc cancels a step.</summary>
    public bool HandleQueueKey(Key key, ModifierKeys modifiers)
    {
        if (HandleUndoKey(key, modifiers)) return true;
        bool shift = (modifiers & ModifierKeys.Shift) != 0;
        if (key == Key.Tab && (modifiers & ~ModifierKeys.Shift) == 0)
        {
            _vm.FocusNext(back: shift);
            return true;
        }
        if (modifiers != ModifierKeys.None) return false;
        int digit = key switch
        {
            >= Key.D0 and <= Key.D9 => key - Key.D0,
            >= Key.NumPad0 and <= Key.NumPad9 => key - Key.NumPad0,
            _ => -1,
        };
        if (digit >= 0)
        {
            _vm.PressDigit(digit);
            return true;
        }
        if (key == Key.Enter) return _vm.PressEnter();
        if (key == Key.Escape) return _vm.HandleEscape();
        return false;
    }

    // ---------------- Monitor ----------------

    private void OnMonitorChanged(object? sender, EventArgs e)
    {
        if (RightRoot.Visibility == Visibility.Visible) Schematic.InvalidateVisual();
    }

    private void MonitorScroll_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        // The header keeps its columns over the rows: when the rows show a scroll bar, the header leaves the same width
        if (e.ViewportWidthChange == 0 && e.ExtentHeightChange == 0 && e.ViewportHeightChange == 0) return;
        double bar = Math.Max(0, MonitorScroll.ActualWidth - MonitorScroll.ViewportWidth);
        var m = MonitorHeader.Margin;
        if (Math.Abs(m.Right - bar) > 0.01) MonitorHeader.Margin = new Thickness(m.Left, m.Top, bar, m.Bottom);
    }
}

/// <summary>How <see cref="MonitorPartPanel"/> sizes a child.</summary>
public enum MonitorPartRole : byte
{
    /// <summary>Its own height (captions, the schematic, headers, the toast).</summary>
    Fixed = 0,
    /// <summary>The monitor rows: their full height while the slot has room, at least <see cref="MonitorPartPanel.ShareMinHeight"/>; the rest scrolls inside.</summary>
    Share = 1,
    /// <summary>The visit history: what is left, at least <see cref="MonitorPartPanel.FillMinHeight"/>.</summary>
    Fill = 2,
}

/// <summary>
/// Vertical layout of the monitor part (10 §5.1, §5.5; DL-040, UI-03-f1): children stack in order; the monitor rows get
/// their full height while the slot has room and keep the history at least <see cref="FillMinHeight"/>, the history
/// fills the rest. Both scroll inside. The panel is as tall as the viewport of the enclosing <see cref="ScrollViewer"/>
/// (<see cref="ViewportHeight"/>), taller only when even the minimums do not fit — then that scroll viewer scrolls the
/// whole part. Nothing is cut silently.
/// </summary>
public sealed class MonitorPartPanel : Panel
{
    /// <summary>Two monitor rows (24 px each, the row of 10 §5.5) stay visible before the part scrolls as a whole.</summary>
    public const double MonitorRowsMinHeight = 48;

    /// <summary>Two history rows of the Compact and Comfortable densities (24, 28 px), 1.6 rows at Large (34 px).</summary>
    public const double HistoryMinHeight = 56;

    public static readonly DependencyProperty RoleProperty = DependencyProperty.RegisterAttached("Role", typeof(MonitorPartRole),
        typeof(MonitorPartPanel), new FrameworkPropertyMetadata(MonitorPartRole.Fixed, FrameworkPropertyMetadataOptions.AffectsParentMeasure));

    public static readonly DependencyProperty ViewportHeightProperty = DependencyProperty.Register(nameof(ViewportHeight), typeof(double),
        typeof(MonitorPartPanel), new FrameworkPropertyMetadata(double.NaN, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public static readonly DependencyProperty ShareMinHeightProperty = DependencyProperty.Register(nameof(ShareMinHeight), typeof(double),
        typeof(MonitorPartPanel), new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public static readonly DependencyProperty FillMinHeightProperty = DependencyProperty.Register(nameof(FillMinHeight), typeof(double),
        typeof(MonitorPartPanel), new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public static MonitorPartRole GetRole(UIElement element) => (MonitorPartRole)element.GetValue(RoleProperty);

    public static void SetRole(UIElement element, MonitorPartRole value) => element.SetValue(RoleProperty, value);

    /// <summary>Viewport height of the enclosing scroll viewer; NaN or 0 — unknown (then the height offered by the parent).</summary>
    public double ViewportHeight
    {
        get => (double)GetValue(ViewportHeightProperty);
        set => SetValue(ViewportHeightProperty, value);
    }

    /// <summary>Height the monitor rows keep (or their full height, when less) before the part scrolls as a whole.</summary>
    public double ShareMinHeight
    {
        get => (double)GetValue(ShareMinHeightProperty);
        set => SetValue(ShareMinHeightProperty, value);
    }

    /// <summary>Height the visit history keeps before the part scrolls as a whole.</summary>
    public double FillMinHeight
    {
        get => (double)GetValue(FillMinHeightProperty);
        set => SetValue(FillMinHeightProperty, value);
    }

    private UIElement? _share, _fill;
    private double _shareHeight, _fillHeight;

    /// <summary>
    /// The split of <paramref name="height"/> (infinite — no limit) after the fixed children took
    /// <paramref name="fixedHeight"/>: the rows get <paramref name="shareWanted"/> while the history keeps
    /// <paramref name="fillMin"/>, never less than min(<paramref name="shareWanted"/>, <paramref name="shareMin"/>); the
    /// history gets the rest, never less than <paramref name="fillMin"/>. Total — the height the part needs: equal to
    /// <paramref name="height"/> when the minimums fit, more when they do not (the part scrolls).
    /// </summary>
    public static (double Share, double Fill, double Total) Split(double height, double fixedHeight, double shareWanted,
        double shareMin, double fillMin)
    {
        shareWanted = Math.Max(0, shareWanted);
        fillMin = Math.Max(0, fillMin);
        double keep = Math.Min(shareWanted, Math.Max(0, shareMin));
        if (!double.IsFinite(height)) return (shareWanted, fillMin, fixedHeight + shareWanted + fillMin);
        double room = Math.Max(0, height - fixedHeight);
        double share = Math.Min(shareWanted, Math.Max(keep, room - fillMin));
        double fill = Math.Max(fillMin, room - share);
        return (share, fill, fixedHeight + share + fill);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        double width = availableSize.Width;
        double viewport = ViewportHeight;
        double height = double.IsFinite(viewport) && viewport > 0 ? viewport : availableSize.Height;
        var free = new Size(width, double.PositiveInfinity);
        _share = _fill = null;
        double fixedHeight = 0, desiredWidth = 0;
        foreach (UIElement child in InternalChildren)
        {
            var role = GetRole(child);
            if (role == MonitorPartRole.Share && _share == null) _share = child;
            else if (role == MonitorPartRole.Fill && _fill == null) _fill = child;
            else
            {
                child.Measure(free);
                fixedHeight += child.DesiredSize.Height;
                desiredWidth = Math.Max(desiredWidth, child.DesiredSize.Width);
            }
        }
        double wanted = 0;
        if (_share != null)
        {
            _share.Measure(free);
            wanted = _share.DesiredSize.Height;
        }
        var (share, fill, total) = Split(height, fixedHeight, wanted, ShareMinHeight, _fill != null ? FillMinHeight : 0);
        _shareHeight = share;
        _fillHeight = _fill != null ? fill : 0;
        if (_share != null)
        {
            _share.Measure(new Size(width, share));
            desiredWidth = Math.Max(desiredWidth, _share.DesiredSize.Width);
        }
        if (_fill != null)
        {
            _fill.Measure(new Size(width, _fillHeight));
            desiredWidth = Math.Max(desiredWidth, _fill.DesiredSize.Width);
        }
        else total -= fill;
        return new Size(desiredWidth, total);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        double used = 0;
        foreach (UIElement child in InternalChildren)
            used += ReferenceEquals(child, _share) ? _shareHeight : ReferenceEquals(child, _fill) ? _fillHeight : child.DesiredSize.Height;
        double extra = Math.Max(0, finalSize.Height - used);
        double y = 0;
        foreach (UIElement child in InternalChildren)
        {
            double h = ReferenceEquals(child, _share) ? _shareHeight
                : ReferenceEquals(child, _fill) ? _fillHeight + extra
                : child.DesiredSize.Height;
            child.Arrange(new Rect(0, y, finalSize.Width, h));
            y += h;
        }
        return finalSize;
    }
}

/// <summary>A mark button (09 §6.7): Manual colours, ✓ when the mark is on, the key hint next to the caption.</summary>
public sealed class MarkButton : Button
{
    public static readonly DependencyProperty IsOnProperty =
        DependencyProperty.Register(nameof(IsOn), typeof(bool), typeof(MarkButton), new PropertyMetadata(false));

    public static readonly DependencyProperty KeyHintProperty =
        DependencyProperty.Register(nameof(KeyHint), typeof(string), typeof(MarkButton), new PropertyMetadata(""));

    /// <summary>The mark is set on the visit: Manual fill with ✓ (not only colour).</summary>
    public bool IsOn
    {
        get => (bool)GetValue(IsOnProperty);
        set => SetValue(IsOnProperty, value);
    }

    /// <summary>Key of the action (10 §9: hints stand next to the actions).</summary>
    public string KeyHint
    {
        get => (string)GetValue(KeyHintProperty);
        set => SetValue(KeyHintProperty, value);
    }
}

/// <summary>Converters of the view (no framework).</summary>
public static class PitWallConverters
{
    /// <summary>true → Collapsed, false → Visible.</summary>
    public static IValueConverter CollapsedWhenTrue { get; } = new Fn((v, _) => v is true ? Visibility.Collapsed : Visibility.Visible);

    /// <summary>A non-empty string or a non-null object → Visible.</summary>
    public static IValueConverter VisibleWhenSet { get; } = new Fn((v, _) => v is null or "" ? Visibility.Collapsed : Visibility.Visible);

    /// <summary>value.ToString() equals the parameter → true (active filter chip).</summary>
    public static IValueConverter EqualsParameter { get; } = new Fn((v, p) => string.Equals(v?.ToString(), p as string, StringComparison.Ordinal));

    private sealed class Fn(Func<object?, object?, object> convert) : IValueConverter
    {
        public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => convert(value, parameter);
        public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
    }
}

/// <summary>«Покрытие наблюдений» bar (10 §5.1): marked, then partial, the rest unobserved.</summary>
public sealed class CoverageBar : FrameworkElement
{
    public static readonly DependencyProperty MarkedProperty = DependencyProperty.Register(nameof(Marked), typeof(double),
        typeof(CoverageBar), new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty PartialProperty = DependencyProperty.Register(nameof(Partial), typeof(double),
        typeof(CoverageBar), new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public double Marked
    {
        get => (double)GetValue(MarkedProperty);
        set => SetValue(MarkedProperty, value);
    }

    public double Partial
    {
        get => (double)GetValue(PartialProperty);
        set => SetValue(PartialProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize) => new(0, 6);

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        dc.DrawRectangle(LabWorkspace.LineStrong, null, new Rect(0, 0, w, h));
        double m = Math.Clamp(double.IsFinite(Marked) ? Marked : 0, 0, 1) * w;
        double p = Math.Clamp(double.IsFinite(Partial) ? Partial : 0, 0, 1) * w;
        dc.DrawRectangle(LabWorkspace.Manual, null, new Rect(0, 0, m, h));
        dc.DrawRectangle(LabWorkspace.ManualLine, null, new Rect(m, 0, Math.Min(p, w - m), h));
    }
}

/// <summary>
/// Pit-lane schematic (10 §5.5): ВЪЕЗД and ВЫЕЗД, the lane between them, our box when seen, car markers with the class
/// stripe. Positions are a computation over <c>CarIdxLapDistPct</c> between the entry and exit seen on the first visit of
/// the session; before it the schematic shows phases only (cars grouped by phase, no positions). The speed-limit line
/// and the boxes of other teams are not observed, so they are not drawn.
/// </summary>
public sealed class PitLaneSchematic : FrameworkElement
{
    private const double Edge = 64, LaneHeight = 26, MarkerHeight = 18;

    public PitWallViewModel? Source { get; set; }

    protected override Size MeasureOverride(Size availableSize) => new(0, 86);

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w < 2 * Edge + 40) return;
        double dip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        double x0 = Edge, x1 = w - Edge, y = (h - LaneHeight) / 2 + 6;
        var lanePen = new Pen(LabWorkspace.LaneStroke, 1);
        dc.DrawRectangle(LabWorkspace.LaneFill, lanePen, new Rect(x0, y, x1 - x0, LaneHeight));
        Text(dc, "ВЪЕЗД", 4, y + 6, LabWorkspace.TextSecondary, 10.5, dip, bold: true);
        Text(dc, "ВЫЕЗД", x1 + 8, y + 6, LabWorkspace.TextSecondary, 10.5, dip, bold: true);

        var vm = Source;
        if (vm == null) return;
        if (vm.HasLaneGeometry && double.IsFinite(vm.OwnBoxPosition))
        {
            double bx = x0 + vm.OwnBoxPosition * (x1 - x0);
            dc.DrawLine(new Pen(LabTheme.Gold, 2), new Point(bx, y - 14), new Point(bx, y + LaneHeight));
            Text(dc, "наш бокс", bx + 4, y - 16, LabTheme.Gold, 10, dip, bold: true);
        }
        if (!vm.HasLaneGeometry)
        {
            // Phases only: three zones, no positions (10 §5.5)
            double third = (x1 - x0) / 3;
            Text(dc, "ПИТ", x0 + 4, y - 16, LabTheme.Muted, 10, dip, bold: false);
            Text(dc, "БОКС", x0 + third + 4, y - 16, LabTheme.Muted, 10, dip, bold: false);
            Text(dc, "ВЫЕЗД", x0 + 2 * third + 4, y - 16, LabTheme.Muted, 10, dip, bold: false);
            var pen = new Pen(LabWorkspace.LaneStroke, 1) { DashStyle = DashStyles.Dash };
            dc.DrawLine(pen, new Point(x0 + third, y), new Point(x0 + third, y + LaneHeight));
            dc.DrawLine(pen, new Point(x0 + 2 * third, y), new Point(x0 + 2 * third, y + LaneHeight));
        }

        var slots = new Dictionary<int, int>();
        foreach (var m in vm.MonitorMarkers)
        {
            double cx;
            if (double.IsFinite(m.Position)) cx = x0 + m.Position * (x1 - x0);
            else
            {
                int zone = m.Phase switch { LivePitPhase.PitLane => 0, LivePitPhase.InStall => 1, _ => 2 };
                slots.TryGetValue(zone, out int n);
                slots[zone] = n + 1;
                double third = (x1 - x0) / 3;
                cx = x0 + zone * third + 30 + n * 52;
                if (cx > x0 + (zone + 1) * third - 20) cx = x0 + (zone + 1) * third - 20;
            }
            DrawMarker(dc, m, cx, y + (LaneHeight - MarkerHeight) / 2, dip);
        }
    }

    private static void DrawMarker(DrawingContext dc, MonitorMarker m, double cx, double top, double dip)
    {
        // Car numbers in tabular digits (09 §4.2, UX-10, UI-10M): drawn with TabularText, as the table
        var font = TabularText.Get(FontWeights.Bold, FontStretches.Normal);
        var number = font.Prepare(m.CarText, MarkerFontSize, (float)dip);
        double width = Math.Max(36, number.Width + 14);
        var rect = new Rect(cx - width / 2, top, width, MarkerHeight);
        // Phase not only by colour: БОКС — Gold fill, ПИТ — Gold outline, ВЫЕЗД — Blue outline (09 §6.3)
        Brush fill = m.Phase == LivePitPhase.InStall ? LabTheme.Gold : LabWorkspace.Row;
        Brush edge = m.Phase == LivePitPhase.PitExit ? LabTheme.Blue : LabTheme.Gold;
        dc.DrawRoundedRectangle(fill, new Pen(edge, 1.5), rect, 3, 3);
        dc.DrawRectangle(PitWallViewModel.ClassBrush(m.ClassColorRgb), null, new Rect(rect.X + 3, rect.Y + 3, 3, rect.Height - 6));
        var brush = m.Phase == LivePitPhase.InStall ? LabTheme.PlayerCellText : LabTheme.Text;
        TabularText.Draw(dc, number, brush, rect.X + 9, rect.Y + MarkerHeight / 2 + font.CenterToBaseline(MarkerFontSize));
    }

    private const double MarkerFontSize = 11;

    private static void Text(DrawingContext dc, string s, double x, double y, Brush brush, double size, double dip, bool bold) =>
        dc.DrawText(Format(s, brush, size, dip, bold), new Point(x, y));

    private static FormattedText Format(string s, Brush brush, double size, double dip, bool bold) =>
        new(s, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            new Typeface(new FontFamily(LabWorkspace.FontFamilyChain), FontStyles.Normal, bold ? FontWeights.Bold : FontWeights.Normal, FontStretches.Normal),
            size, brush, dip);
}
