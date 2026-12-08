using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.Telemetry;
using ApexHUD.Core.Theme;
using ApexHUD.Windows.RaceControl.Views.LiveTiming;

namespace ApexHUD.Windows.RaceControl.Controls;

/// <summary>Background of a row (09 §6.1). Selected + own uses <see cref="Own"/> with the selection edge.</summary>
public enum RowSurface : byte
{
    Row = 0,
    RowAlt = 1,
    Hover = 2,
    Selected = 3,
    Own = 4,
}

/// <summary>
/// Cell style table of the hand-drawn grid (09 §2, §6.1, §6.3; UX-07 asks for a unit test of exactly this table): text
/// tone → brush per row background, so every text stays ≥ 4.5:1 on the background it is drawn on. Where a token fails on
/// a highlighted row (09 §11: <c>Muted</c> on <c>Selected</c> 4.50, on <c>OwnRow</c> 4.24; <c>Red</c> on <c>OwnRow</c>
/// 4.42) the table switches to <c>TextSecondary</c> / <c>RedOnHighlight</c>, as 09 §6.1 prescribes.
/// </summary>
public static class TimingGridStyle
{
    public static SolidColorBrush Surface(RowSurface surface) => surface switch
    {
        RowSurface.RowAlt => LabWorkspace.RowAlt,
        RowSurface.Hover => LabWorkspace.Hover,
        RowSurface.Selected => LabWorkspace.Selected,
        RowSurface.Own => LabWorkspace.OwnRow,
        _ => LabWorkspace.Row,
    };

    /// <summary>Own row wins over selection (selection keeps its edge), selection over hover, hover over the stripes.</summary>
    public static RowSurface SurfaceOf(bool own, bool selected, bool hover, int displayIndex) =>
        own ? RowSurface.Own
        : selected ? RowSurface.Selected
        : hover ? RowSurface.Hover
        : (displayIndex & 1) == 1 ? RowSurface.RowAlt : RowSurface.Row;

    private static bool Highlighted(RowSurface s) => s is RowSurface.Selected or RowSurface.Own;

    /// <summary>Brush of a text tone on a row background (≥ 4.5:1, AC-UX-05).</summary>
    public static SolidColorBrush Text(CellTone tone, RowSurface surface) => tone switch
    {
        CellTone.Secondary => LabWorkspace.TextSecondary,
        CellTone.Muted => Highlighted(surface) ? LabWorkspace.TextSecondary : LabTheme.Muted,
        CellTone.Gold => LabTheme.Gold,
        CellTone.GoldText => LabTheme.GoldText,
        CellTone.Green => LabTheme.Green,
        CellTone.Purple => LabTheme.Purple,
        CellTone.Warning => LabWorkspace.Warning,
        CellTone.Red => surface == RowSurface.Own ? LabWorkspace.RedOnHighlight : LabTheme.Red,
        CellTone.Manual => LabWorkspace.Manual,
        CellTone.BlueText => LabTheme.BlueText,
        _ => LabTheme.Text,
    };

    /// <summary>Secondary part of a cell («(3–5)», «расчёт»): <c>Muted</c>, <c>TextSecondary</c> on highlighted rows (09 §6.1, §6.4).</summary>
    public static SolidColorBrush SecondaryText(RowSurface surface) => Text(CellTone.Muted, surface);

    /// <summary>Geometry sign of origin or state (09 §8): ✎ Manual, ◆ Purple, ⚠ Warning.</summary>
    public static SolidColorBrush Sign(CellSign sign) => sign switch
    {
        CellSign.ClassBest => LabTheme.Purple,
        CellSign.Anomaly => LabWorkspace.Warning,
        _ => LabWorkspace.Manual,
    };

    /// <summary>Position cell LT-01 / LT-02 (10 §4.1): <c>LabTheme.Cell</c>; ours — <c>Gold</c> with <c>PlayerCellText</c>.</summary>
    public static (SolidColorBrush Fill, SolidColorBrush Text) PositionCell(bool own) =>
        own ? (LabTheme.Gold, LabTheme.PlayerCellText) : (LabTheme.Cell, LabTheme.Text);

    /// <summary>3 px status bar at the left of the row (09 §6.1).</summary>
    public static SolidColorBrush? StatusBar(RowStatus status) => status switch
    {
        RowStatus.PitLane or RowStatus.InStall => LabTheme.Gold,
        RowStatus.PitExit => LabTheme.Blue,
        RowStatus.Garage or RowStatus.NotInWorld => LabTheme.Muted,
        _ => null,
    };

    /// <summary>Status tag LT-28 (09 §6.3): fill, outline, text, dashed outline.</summary>
    public static (SolidColorBrush? Fill, SolidColorBrush Outline, SolidColorBrush Text, bool Dashed) StatusTag(RowStatus status, RowSurface surface) => status switch
    {
        RowStatus.PitLane => (null, LabTheme.Gold, LabTheme.Gold, false),
        RowStatus.InStall => (LabTheme.Gold, LabTheme.Gold, LabTheme.PlayerCellText, false),
        RowStatus.PitExit => (null, LabTheme.Blue, LabTheme.BlueText, false),
        RowStatus.Garage => (null, LabTheme.Muted, Text(CellTone.Muted, surface), false),
        RowStatus.NotInWorld or RowStatus.Left => (null, LabTheme.Muted, Text(CellTone.Muted, surface), true),
        RowStatus.Finished => (null, LabWorkspace.TextSecondary, LabWorkspace.TextSecondary, false),
        _ => (null, LabTheme.Muted, Text(CellTone.Muted, surface), false),
    };

    /// <summary>Every text pair the grid draws: (what, text brush, background brush), for the contrast test (UX-07).</summary>
    public static IEnumerable<(string Name, SolidColorBrush Text, SolidColorBrush Background)> TextPairs()
    {
        foreach (RowSurface s in Enum.GetValues<RowSurface>())
        {
            var bg = Surface(s);
            foreach (CellTone t in Enum.GetValues<CellTone>())
                yield return (t + " on " + s, Text(t, s), bg);
            yield return ("secondary on " + s, SecondaryText(s), bg);
            foreach (RowStatus st in Enum.GetValues<RowStatus>())
            {
                var tag = StatusTag(st, s);
                yield return ("tag " + st + " on " + s, tag.Text, tag.Fill ?? bg);
            }
        }
        foreach (bool own in new[] { false, true })
        {
            var p = PositionCell(own);
            yield return ("position cell" + (own ? " (own)" : ""), p.Text, p.Fill);
        }
        yield return ("position cell «—»", LabTheme.Muted, LabTheme.Cell);
        yield return ("header caption", LabWorkspace.TextSecondary, LabWorkspace.PanelHeader);
        yield return ("header frozen badge", LabTheme.Muted, LabWorkspace.PanelHeader);
    }
}

/// <summary>
/// Text for cells drawn in <c>OnRender</c> with tabular digits (09 §4.2, 10 §11.2, UX-10): <c>FormattedText</c> does not
/// apply <c>tnum</c> and Bahnschrift digits are proportional, so text is laid out as <see cref="GlyphRun"/>s in which
/// every digit 0–9 advances by the width of «0» of the face (centred in that width). Characters Bahnschrift lacks
/// (≈ ≥ ○ ● …) come from the fallback chain Segoe UI, Segoe UI Symbol (09 §4.1). Layouts are cached by
/// (text, size, DPI) per UI thread; glyph runs are immutable once built.
/// </summary>
public sealed class TabularText
{
    // One set per thread: the layout cache is not shared between UI threads (PERF-04 fallback, parallel STA tests)
    [ThreadStatic] private static Dictionary<(ushort Weight, ushort Stretch), TabularText>? t_instances;
    private const int MaxCache = 8192;

    private readonly GlyphTypeface[] _faces;
    private readonly double _digitAdvanceEm;
    private readonly Dictionary<(string Text, double Size, float Dpi), Prepared> _cache = new();

    /// <summary>A laid out string: runs with origins relative to (0, baseline), total advance width.</summary>
    public sealed record Prepared(GlyphRun[] Runs, double Width);

    private TabularText(FontWeight weight, FontStretch stretch)
    {
        var faces = new List<GlyphTypeface>(3);
        foreach (var family in LabWorkspace.FontFamilyChain.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var tf = new Typeface(new FontFamily(family), FontStyles.Normal, weight, stretch);
            if (tf.TryGetGlyphTypeface(out var gt)) faces.Add(gt);
        }
        if (faces.Count == 0)
        {
            // No font of the chain on this machine: the UI font of the system
            var tf = new Typeface(SystemFonts.MessageFontFamily, FontStyles.Normal, weight, stretch);
            if (!tf.TryGetGlyphTypeface(out var gt)) throw new InvalidOperationException("No glyph typeface available");
            faces.Add(gt);
        }
        _faces = [.. faces];
        Primary = _faces[0];
        _digitAdvanceEm = Primary.CharacterToGlyphMap.TryGetValue('0', out ushort zero) ? Primary.AdvanceWidths[zero] : 0.55;
    }

    /// <summary>The first face of the chain that exists (Bahnschrift on Windows 10+).</summary>
    public GlyphTypeface Primary { get; }

    /// <summary>The fixed advance of every digit, in em.</summary>
    public double DigitAdvanceEm => _digitAdvanceEm;

    /// <summary>Text of the table: SemiCondensed (09 §4.1) at a weight; one instance per weight and UI thread.</summary>
    public static TabularText Get(FontWeight weight) => Get(weight, FontStretches.SemiCondensed);

    /// <summary>Tabular text at a weight and a stretch (drawn labels outside the table, UI-10M); one instance per pair and UI thread.</summary>
    public static TabularText Get(FontWeight weight, FontStretch stretch)
    {
        var key = ((ushort)weight.ToOpenTypeWeight(), (ushort)stretch.ToOpenTypeStretch());
        var instances = t_instances ??= new();
        if (!instances.TryGetValue(key, out var t))
        {
            t = new TabularText(weight, stretch);
            instances[key] = t;
        }
        return t;
    }

    /// <summary>Distance from the vertical centre of the text to its baseline: half the caps height.</summary>
    public double CenterToBaseline(double size) => Primary.CapsHeight * size / 2;

    /// <summary>Advance width of <paramref name="text"/> at <paramref name="size"/> DIP (digits tabular).</summary>
    public double Width(string text, double size)
    {
        double w = 0;
        foreach (char c in text)
        {
            if (char.IsAsciiDigit(c)) { w += _digitAdvanceEm * size; continue; }
            foreach (var face in _faces)
                if (face.CharacterToGlyphMap.TryGetValue(c, out ushort g))
                {
                    w += face.AdvanceWidths[g] * size;
                    break;
                }
        }
        return w;
    }

    /// <summary>The longest prefix of <paramref name="text"/> + «…» that fits (names only; numbers are never cut, 09 §6.1).</summary>
    public string Fit(string text, double size, double maxWidth)
    {
        if (Width(text, size) <= maxWidth) return text;
        const string ellipsis = "…";
        int lo = 0, hi = text.Length;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) / 2;
            if (Width(text.AsSpan(0, mid).TrimEnd().ToString() + ellipsis, size) <= maxWidth) lo = mid;
            else hi = mid - 1;
        }
        return lo == 0 ? ellipsis : text.AsSpan(0, lo).TrimEnd().ToString() + ellipsis;
    }

    /// <summary>Builds (or takes from the cache) the glyph runs of a string.</summary>
    public Prepared Prepare(string text, double size, float pixelsPerDip)
    {
        var key = (text, size, pixelsPerDip);
        if (_cache.TryGetValue(key, out var p)) return p;
        if (_cache.Count >= MaxCache) _cache.Clear();

        var runs = new List<GlyphRun>(1);
        double x = 0;
        int i = 0;
        while (i < text.Length)
        {
            var face = FaceOf(text[i]);
            var glyphs = new List<ushort>();
            var advances = new List<double>();
            var offsets = new List<Point>();
            double runX = x;
            while (i < text.Length && ReferenceEquals(FaceOf(text[i]), face))
            {
                char c = text[i++];
                if (face is null || !face.CharacterToGlyphMap.TryGetValue(c, out ushort g)) continue;
                double adv = face.AdvanceWidths[g] * size;
                if (char.IsAsciiDigit(c) && ReferenceEquals(face, Primary))
                {
                    double tab = _digitAdvanceEm * size;
                    offsets.Add(new Point((tab - adv) / 2, 0));
                    adv = tab;
                }
                else
                    offsets.Add(new Point(0, 0));
                glyphs.Add(g);
                advances.Add(adv);
                x += adv;
            }
            if (face != null && glyphs.Count > 0)
                runs.Add(new GlyphRun(face, 0, false, size, pixelsPerDip, glyphs, new Point(runX, 0), advances, offsets,
                    null, null, null, null, null));
        }
        p = new Prepared([.. runs], x);
        _cache[key] = p;
        return p;
    }

    private GlyphTypeface? FaceOf(char c)
    {
        foreach (var f in _faces)
            if (f.CharacterToGlyphMap.ContainsKey(c)) return f;
        return null;
    }

    /// <summary>Draws a prepared string with its left end at x and its baseline at y.</summary>
    public static void Draw(DrawingContext dc, Prepared text, Brush brush, double x, double baseline)
    {
        if (text.Runs.Length == 0) return;
        dc.PushTransform(new TranslateTransform(x, baseline));
        foreach (var run in text.Runs) dc.DrawGlyphRun(brush, run);
        dc.Pop();
    }
}

/// <summary>
/// Advanced Live Timing table S-02 (10 §4, §11.2): an <see cref="ItemsControl"/> of stable <see cref="RowViewModel"/>s on
/// a <see cref="VirtualizingStackPanel"/> (<c>Recycling</c>, <c>ScrollUnit = Item</c>, fixed row height of the density),
/// one hand-drawn <see cref="TimingRowElement"/> per row, a header with the same column layout and horizontal offset,
/// pinned columns on the left (10 §4.3) and a horizontal scroll bar for the rest. Only visible columns are drawn
/// (column virtualisation). Reordering is <c>ObservableCollection.Move</c> in the view-model, so containers, selection
/// and both scroll offsets survive every frame (UX-08). All drawing uses frozen brushes and pens.
/// </summary>
public sealed class TimingGrid : Border
{
    /// <summary>Inherited host: row elements inside the items control find their grid through it.</summary>
    internal static readonly DependencyProperty HostProperty = DependencyProperty.RegisterAttached(
        "Host", typeof(TimingGrid), typeof(TimingGrid),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.Inherits, OnHostChanged));

    internal static TimingGrid? GetHost(DependencyObject d) => (TimingGrid?)d.GetValue(HostProperty);

    private readonly LiveTimingViewModel _vm;
    private readonly ItemsControl _items;
    private readonly ScrollViewer _scroll;
    private readonly ScrollBar _hbar;
    private readonly TimingHeaderElement _header;
    private readonly HashSet<TimingRowElement> _rows = new();
    private readonly Dictionary<(Brush Brush, double Thickness, bool Dashed), Pen> _pens = new();

    private double[] _x = [];
    private double[] _w = [];
    private double _pinnedWidth;
    private double _scrollingWidth;
    private RectangleGeometry? _scrollClip;
    private Brush? _shadow;

    public TimingGrid(LiveTimingViewModel viewModel)
    {
        _vm = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        Focusable = true;
        FocusVisualStyle = null;
        BorderThickness = new Thickness(2);
        BorderBrush = Brushes.Transparent;
        Background = LabWorkspace.Panel;
        SnapsToDevicePixels = true;
        UseLayoutRounding = true;
        AutomationProperties.SetAutomationId(this, "rc-s02-grid");
        AutomationProperties.SetName(this, "Тайминг");

        _header = new TimingHeaderElement();
        _header.SetValue(HostProperty, this);
        AutomationProperties.SetAutomationId(_header, "rc-s02-header");

        _items = new ItemsControl { Focusable = false, Background = LabWorkspace.Panel };
        _items.SetValue(HostProperty, this);
        VirtualizingPanel.SetIsVirtualizing(_items, true);
        VirtualizingPanel.SetVirtualizationMode(_items, VirtualizationMode.Recycling);
        VirtualizingPanel.SetScrollUnit(_items, ScrollUnit.Item);
        ScrollViewer.SetCanContentScroll(_items, true);
        _items.ItemsPanel = new ItemsPanelTemplate(new FrameworkElementFactory(typeof(VirtualizingStackPanel)));
        var sv = new FrameworkElementFactory(typeof(ScrollViewer));
        sv.SetValue(ScrollViewer.CanContentScrollProperty, true);
        sv.SetValue(ScrollViewer.HorizontalScrollBarVisibilityProperty, ScrollBarVisibility.Disabled);
        sv.SetValue(ScrollViewer.VerticalScrollBarVisibilityProperty, ScrollBarVisibility.Auto);
        sv.SetValue(FocusableProperty, false);
        sv.AppendChild(new FrameworkElementFactory(typeof(ItemsPresenter)));
        _items.Template = new ControlTemplate(typeof(ItemsControl)) { VisualTree = sv };
        _items.ItemTemplate = new DataTemplate { VisualTree = new FrameworkElementFactory(typeof(TimingRowElement)) };
        _items.ItemsSource = _vm.Rows;
        _items.ApplyTemplate();
        _scroll = (ScrollViewer)VisualTreeHelper.GetChild(_items, 0);
        _scroll.ScrollChanged += OnScrollChanged;

        // Height from the window's scroll bar style (09 §6.13, 10 px, UI-10M)
        _hbar = new ScrollBar { Orientation = Orientation.Horizontal, Minimum = 0, SmallChange = 40, Visibility = Visibility.Collapsed };
        _hbar.ValueChanged += (_, e) => SetHorizontalOffset(e.NewValue);

        var layout = new Grid();
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetRow(_header, 0);
        Grid.SetRow(_items, 1);
        Grid.SetRow(_hbar, 2);
        layout.Children.Add(_header);
        layout.Children.Add(_items);
        layout.Children.Add(_hbar);
        Child = layout;

        _vm.ColumnsChanged += (_, _) => Relayout();
        _vm.DensityChanged += (_, _) => Relayout();
        _vm.FreezeChanged += (_, _) => _header.InvalidateVisual();
        AutomationProperties.SetName(_header, string.Join(" | ", HeaderTexts));
        SizeChanged += (_, _) => UpdateHorizontalBar();
        MouseEnter += (_, _) => _vm.SetPointerOver(true);
        MouseLeave += (_, _) => _vm.SetPointerOver(false);
        IsKeyboardFocusWithinChanged += (_, _) => BorderBrush = IsKeyboardFocusWithin ? LabTheme.Gold : Brushes.Transparent;
        ComputeLayout();
    }

    public LiveTimingViewModel ViewModel => _vm;

    /// <summary>Right click on a row: the view opens the row menu (10 §4.4) and keeps the order frozen while it is open.</summary>
    public event EventHandler<TimingRowEventArgs>? RowContextMenuRequested;

    /// <summary>Enter on the selected row: the team card S-05 (10 §9).</summary>
    public event EventHandler<TimingRowEventArgs>? TeamCardRequested;

    // ---------------------------------------------------------------- layout

    /// <summary>Row height of the density (09 §5): fixed for every row (10 §11.2).</summary>
    public double RowHeight => _vm.Sizes.RowHeight;

    public double PinnedWidth => _pinnedWidth;

    public double ScrollingWidth => _scrollingWidth;

    internal ItemsControl Items => _items;

    internal ScrollViewer RowsScroll => _scroll;

    internal ScrollBar HorizontalBar => _hbar;

    internal TimingHeaderElement Header => _header;

    internal IReadOnlyCollection<TimingRowElement> RealizedRows => _rows;

    /// <summary>Left x and width of each visible column (pinned: from the row start; others: before the offset).</summary>
    internal (double X, double Width) ColumnBounds(int index) => (_x[index], _w[index]);

    private void ComputeLayout()
    {
        var cols = _vm.Columns;
        _x = new double[cols.Length];
        _w = new double[cols.Length];
        int pinned = _vm.PinnedCount;
        double x = 0;
        for (int i = 0; i < cols.Length; i++)
        {
            if (i == pinned) x = 0;
            _w[i] = _vm.ColumnWidth(cols[i]);
            _x[i] = x;
            x += _w[i];
            if (i < pinned) _pinnedWidth = x;
        }
        if (pinned == 0) _pinnedWidth = 0;
        _scrollingWidth = cols.Length > pinned ? x : 0;
        _scrollClip = null;
    }

    private void Relayout()
    {
        ComputeLayout();
        AutomationProperties.SetName(_header, string.Join(" | ", HeaderTexts));
        _header.InvalidateMeasure();
        _header.InvalidateVisual();
        foreach (var r in _rows)
        {
            r.InvalidateMeasure();
            r.InvalidateVisual();
        }
        UpdateHorizontalBar();
    }

    private double ScrollViewport()
    {
        double w = _scroll.ViewportWidth > 0 ? _scroll.ViewportWidth : Math.Max(0, ActualWidth - 4);
        return Math.Max(0, w - _pinnedWidth);
    }

    private void UpdateHorizontalBar()
    {
        double viewport = ScrollViewport();
        double max = Math.Max(0, _scrollingWidth - viewport);
        _hbar.Maximum = max;
        _hbar.ViewportSize = viewport;
        _hbar.LargeChange = Math.Max(40, viewport * 0.8);
        _hbar.Visibility = max > 0.5 ? Visibility.Visible : Visibility.Collapsed;
        double v = Math.Min(_vm.HorizontalOffset, max);
        if (Math.Abs(_hbar.Value - v) > 0.01) _hbar.Value = v;
        else if (Math.Abs(_vm.HorizontalOffset - v) > 0.01) SetHorizontalOffset(v);
    }

    private void SetHorizontalOffset(double value)
    {
        if (Math.Abs(_vm.HorizontalOffset - value) < 0.01) return;
        _vm.HorizontalOffset = value;
        _header.InvalidateVisual();
        foreach (var r in _rows) r.InvalidateVisual();
    }

    protected override Size ArrangeOverride(Size arrangeSize)
    {
        var size = base.ArrangeOverride(arrangeSize);
        UpdateHorizontalBar();
        return size;
    }

    /// <summary>User scrolls the non-pinned columns (←/→, Shift + wheel, the bar).</summary>
    public void ScrollHorizontally(double delta) => _hbar.Value = Math.Clamp(_hbar.Value + delta, 0, _hbar.Maximum);

    private void OnScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        _vm.VerticalOffset = e.VerticalOffset;
        if (e.ViewportWidthChange != 0 || e.ExtentWidthChange != 0) UpdateHorizontalBar();
    }

    /// <summary>The column under an x of a row or the header; −1 outside.</summary>
    internal int HitColumn(double x)
    {
        int pinned = _vm.PinnedCount;
        if (x < _pinnedWidth)
        {
            for (int i = 0; i < pinned && i < _x.Length; i++)
                if (x >= _x[i] && x < _x[i] + _w[i]) return i;
            return -1;
        }
        double sx = x - _pinnedWidth + _vm.HorizontalOffset;
        for (int i = pinned; i < _x.Length; i++)
            if (sx >= _x[i] && sx < _x[i] + _w[i]) return i;
        return -1;
    }

    // ---------------------------------------------------------------- input (10 §9)

    protected override void OnPreviewMouseDown(MouseButtonEventArgs e)
    {
        _vm.NoteInput();
        if (!IsKeyboardFocusWithin) Focus();
        base.OnPreviewMouseDown(e);
    }

    protected override void OnPreviewMouseWheel(MouseWheelEventArgs e)
    {
        _vm.NoteInput();
        if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0)
        {
            ScrollHorizontally(-e.Delta / 2.0);
            e.Handled = true;
        }
        base.OnPreviewMouseWheel(e);
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        _vm.NoteInput();
        base.OnPreviewKeyDown(e);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (HandleKey(e.Key, Keyboard.Modifiers)) e.Handled = true;
        base.OnKeyDown(e);
    }

    /// <summary>Table keys (10 §9): ↑ ↓ PgUp PgDn Home End, ← →, S, Enter.</summary>
    public bool HandleKey(Key key, ModifierKeys modifiers)
    {
        if (modifiers != ModifierKeys.None) return false;
        int page = Math.Max(1, (int)Math.Floor(_scroll.ViewportHeight) - 1);
        switch (key)
        {
            case Key.Up: return Select(-1);
            case Key.Down: return Select(1);
            case Key.PageUp: return Select(-page);
            case Key.PageDown: return Select(page);
            case Key.Home: return Select(int.MinValue / 2);
            case Key.End: return Select(int.MaxValue / 2);
            case Key.Left: ScrollHorizontally(-40); return true;
            case Key.Right: ScrollHorizontally(40); return true;
            case Key.S:
                if (_vm.SelectedEntryId is { } id) _vm.ToggleWatch(id);
                return true;
            case Key.Enter:
                if (_vm.SelectedEntryId is { } sel && _vm.Find(sel) is { } row)
                    TeamCardRequested?.Invoke(this, new TimingRowEventArgs(row, this));
                return true;
        }
        return false;
    }

    private bool Select(int delta)
    {
        int index = _vm.MoveSelection(delta);
        if (index >= 0) ScrollIntoView(index);
        return true;
    }

    /// <summary>Scrolls a row into view: only on the user's own keyboard navigation.</summary>
    internal void ScrollIntoView(int index)
    {
        double top = _scroll.VerticalOffset, height = Math.Max(1, Math.Floor(_scroll.ViewportHeight));
        if (index < top) _scroll.ScrollToVerticalOffset(index);
        else if (index >= top + height) _scroll.ScrollToVerticalOffset(index - height + 1);
    }

    internal void OnRowMouseDown(TimingRowElement element, RowViewModel row, Point position)
    {
        int col = HitColumn(position.X);
        if (col >= 0 && _vm.Columns[col].Id == TimingColumns.Watch)
            _vm.ToggleWatch(row.EntryId);
        else
            _vm.ClickRow(row.EntryId);
    }

    internal void OnRowContextMenu(TimingRowElement element, RowViewModel row) =>
        RowContextMenuRequested?.Invoke(this, new TimingRowEventArgs(row, element));

    private static void OnHostChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not TimingRowElement row) return;
        (e.OldValue as TimingGrid)?._rows.Remove(row);
        (e.NewValue as TimingGrid)?._rows.Add(row);
    }

    // ---------------------------------------------------------------- drawing (09 §6.1–6.12)

    internal Pen PenOf(Brush brush, double thickness, bool dashed = false)
    {
        var key = (brush, thickness, dashed);
        if (!_pens.TryGetValue(key, out var pen))
        {
            pen = new Pen(brush, thickness);
            if (dashed) pen.DashStyle = new DashStyle([2, 1.5], 0);
            pen.Freeze();
            _pens[key] = pen;
        }
        return pen;
    }

    private Brush Shadow()
    {
        if (_shadow is null)
        {
            var b = new LinearGradientBrush(Color.FromArgb(0x80, 0, 0, 0), Color.FromArgb(0, 0, 0, 0), 0);
            b.Freeze();
            _shadow = b;
        }
        return _shadow;
    }

    private static float Dpi(Visual v) => (float)VisualTreeHelper.GetDpi(v).PixelsPerDip;

    internal void RenderRow(DrawingContext dc, RowViewModel? row, double width, double height, bool hover, Visual visual)
    {
        if (row is null || width <= 0 || height <= 0) return;
        var m = row.Model;
        var surface = TimingGridStyle.SurfaceOf(m.IsOwn, row.IsSelected, hover, row.DisplayIndex);
        dc.DrawRectangle(TimingGridStyle.Surface(surface), null, new Rect(0, 0, width, height));

        bool lost = m.Quality.Freshness == Freshness.Lost;
        if (lost) dc.PushOpacity(LabTheme.FadedOpacity); // 09 §3.2: lost row at 0.45

        var cols = _vm.Columns;
        int pinned = _vm.PinnedCount;
        float dpi = Dpi(visual);
        var now = _vm.Now;
        double offset = _vm.HorizontalOffset;

        if (_scrollingWidth > 0)
        {
            if (_scrollClip is null || _scrollClip.Rect.Width != Math.Max(0, width - _pinnedWidth) || _scrollClip.Rect.Height != height)
            {
                _scrollClip = new RectangleGeometry(new Rect(_pinnedWidth, 0, Math.Max(0, width - _pinnedWidth), height));
                _scrollClip.Freeze();
            }
            dc.PushClip(_scrollClip);
            for (int i = pinned; i < cols.Length; i++)
            {
                double x = _pinnedWidth + _x[i] - offset;
                if (x + _w[i] <= _pinnedWidth || x >= width) continue; // column virtualisation
                DrawCell(dc, cols[i], row, x, _w[i], height, surface, dpi, now);
            }
            dc.Pop();
        }
        for (int i = 0; i < pinned && i < cols.Length; i++)
            DrawCell(dc, cols[i], row, _x[i], _w[i], height, surface, dpi, now);

        if (pinned > 0 && _scrollingWidth > 0)
        {
            dc.DrawRectangle(LabWorkspace.LineStrong, null, new Rect(_pinnedWidth - 1, 0, 1, height));
            if (offset > 0) dc.DrawRectangle(Shadow(), null, new Rect(_pinnedWidth, 0, 4, height)); // 09 §6.2: only when scrolled
        }

        if (TimingGridStyle.StatusBar(m.Status) is { } bar)
            dc.DrawRectangle(bar, null, new Rect(0, 0, LabWorkspace.StatusBarWidth, height));
        if (row.IsSelected)
            dc.DrawRectangle(LabWorkspace.SelectedEdge, null, new Rect(LabWorkspace.StatusBarWidth, 0, LabWorkspace.SelectedEdgeWidth, height));
        if (lost) dc.Pop();
    }

    private void DrawCell(DrawingContext dc, TimingColumn column, RowViewModel row, double x, double w, double h,
        RowSurface surface, float dpi, TimeSpan now)
    {
        var s = _vm.Sizes;
        var cell = row.Cell(column);
        double scale = s.DataFontSize / 13.0;
        double pad = s.CellPaddingX;
        double mid = h / 2;
        var data = TabularText.Get(cell.Bold ? FontWeights.Bold : FontWeights.SemiBold);
        var textBrush = TimingGridStyle.Text(cell.Tone, surface);

        switch (cell.Decor)
        {
            case CellDecor.PositionCell:
            {
                var (fill, fg) = TimingGridStyle.PositionCell(cell.DecorValue == 1);
                dc.DrawRectangle(fill, null, new Rect(x + 1, 1, Math.Max(0, w - 2), Math.Max(0, h - 2)));
                // «—» on the dark cell is Muted (5.8:1 on Cell); ours keeps PlayerCellText on Gold
                textBrush = cell.Text == TimingColumns.Dash && cell.DecorValue != 1 ? LabTheme.Muted : fg;
                if (column.Id == "LT-02" && row.ShowsPositionChange(now))
                {
                    double a = 7 * scale;
                    var icon = row.PositionDelta > 0 ? LabWorkspaceIcons.ArrowUp : LabWorkspaceIcons.ArrowDown;
                    var brush = cell.DecorValue == 1 ? LabTheme.PlayerCellText : row.PositionDelta > 0 ? LabTheme.Green : LabTheme.Red;
                    DrawIcon(dc, icon, brush, x + w - a - 2, mid - a / 2, a);
                }
                break;
            }
            case CellDecor.ClassStripe:
            {
                double sh = Math.Round(h * 0.6), sw = 4;
                var brush = row.Model.ClassColorRgb == 0 ? LabTheme.Muted
                    : FormatHelpers.GetFrozenBrush("#" + row.Model.ClassColorRgb.ToString("X6", System.Globalization.CultureInfo.InvariantCulture));
                double skew = Math.Tan(-LabTheme.StripeSkew * Math.PI / 180) * sh;
                var g = new StreamGeometry();
                using (var ctx = g.Open())
                {
                    double top = mid - sh / 2, bottom = mid + sh / 2, left = x + pad;
                    ctx.BeginFigure(new Point(left, bottom), true, true);
                    ctx.LineTo(new Point(left + skew, top), false, false);
                    ctx.LineTo(new Point(left + skew + sw, top), false, false);
                    ctx.LineTo(new Point(left + sw, bottom), false, false);
                }
                g.Freeze();
                dc.DrawGeometry(brush, null, g);
                DrawContent(dc, cell, column, x + sw + skew + 3, w - sw - skew - 3, h, surface, textBrush, data, dpi, CellAlign.Left);
                return;
            }
            case CellDecor.StatusTag:
            {
                if (cell.Text.Length == 0) return; // on track the cell is empty (10 §4.1)
                var status = (RowStatus)cell.DecorValue;
                var tag = TimingGridStyle.StatusTag(status, surface);
                var font = TabularText.Get(FontWeights.SemiBold);
                double fs = s.SecondaryFontSize;
                var text = font.Prepare(cell.Text, fs, dpi);
                double th = Math.Round(17 * scale), tw = text.Width + 12;
                var r = new Rect(x + pad, Math.Round(mid - th / 2), Math.Min(tw, w - 2 * pad + 4), th);
                dc.DrawRoundedRectangle(tag.Fill, PenOf(tag.Outline, 1.5, tag.Dashed), r, 3, 3);
                TabularText.Draw(dc, text, tag.Text, r.X + 6, mid + font.CenterToBaseline(fs));
                return;
            }
            case CellDecor.QualityMarker:
            {
                double d = 8 * scale, cx = x + w / 2;
                switch ((Freshness)cell.DecorValue)
                {
                    case Freshness.Aging:
                        dc.DrawEllipse(null, PenOf(LabWorkspace.TextSecondary, 1.5), new Point(cx, mid), d / 2 - 0.75, d / 2 - 0.75);
                        break;
                    case Freshness.Stale:
                        dc.DrawEllipse(LabWorkspace.Warning, null, new Point(cx, mid), d / 2, d / 2);
                        break;
                    case Freshness.Lost:
                        DrawIcon(dc, LabWorkspaceIcons.Cross, TimingGridStyle.Text(CellTone.Red, surface), cx - d / 2, mid - d / 2, d);
                        break;
                }
                return;
            }
            case CellDecor.Star:
            {
                double d = 12 * scale;
                bool on = cell.DecorValue == 1;
                var icon = on ? LabWorkspaceIcons.StarFilled : LabWorkspaceIcons.StarOutline;
                var brush = on ? LabTheme.Gold : TimingGridStyle.Text(CellTone.Muted, surface);
                if (row.HasPendingWatch) dc.PushOpacity(0.7);
                DrawIcon(dc, icon, brush, x + (w - d) / 2, mid - d / 2, d);
                if (row.HasPendingWatch) dc.Pop();
                return;
            }
            case CellDecor.TyreGlyph:
            {
                double q = 5 * scale, gap = 1 * scale, gw = 2 * q + gap;
                double gx = x + pad, gy = mid - gw / 2;
                var origin = (ValueOrigin)cell.DecorValue;
                for (int k = 0; k < 4; k++)
                {
                    var rr = new Rect(gx + (k % 2) * (q + gap), gy + (k / 2) * (q + gap), q, q);
                    switch (origin)
                    {
                        case ValueOrigin.Manual: dc.DrawRectangle(LabWorkspace.Manual, null, rr); break;
                        case ValueOrigin.Unknown: dc.DrawRectangle(null, PenOf(LabTheme.Dim, 1), Inset(rr)); break;
                        default: dc.DrawRectangle(LabTheme.Muted, null, rr); break;
                    }
                }
                DrawContent(dc, cell, column, gx + gw + 4 - pad, w - gw - 4, h, surface, textBrush, data, dpi, CellAlign.Left, signAfter: true);
                return;
            }
        }
        DrawContent(dc, cell, column, x, w, h, surface, textBrush, data, dpi, column.Align);
    }

    private static Rect Inset(Rect r) => new(r.X + 0.5, r.Y + 0.5, Math.Max(0, r.Width - 1), Math.Max(0, r.Height - 1));

    /// <summary>Sign + value + secondary part, aligned in the cell; names are cut with «…», numbers never.</summary>
    private void DrawContent(DrawingContext dc, CellContent cell, TimingColumn column, double x, double w, double h,
        RowSurface surface, Brush textBrush, TabularText data, float dpi, CellAlign align, bool signAfter = false)
    {
        var s = _vm.Sizes;
        double pad = s.CellPaddingX, mid = h / 2;
        double avail = Math.Max(0, w - 2 * pad);
        double scale = s.DataFontSize / 13.0;
        double signSize = cell.Sign == CellSign.None ? 0 : Math.Round(11 * scale);
        double signGap = signSize > 0 ? 3 : 0;

        string text = cell.Text;
        if (!column.Numeric && text.Length > 0)
            text = data.Fit(text, s.DataFontSize, Math.Max(0, avail - signSize - signGap));
        var main = data.Prepare(text, s.DataFontSize, dpi);
        TabularText.Prepared? sec = null;
        var secFont = TabularText.Get(FontWeights.Medium);
        if (cell.Secondary is { } secondary) sec = secFont.Prepare(secondary, s.SecondaryFontSize, dpi);
        double secGap = sec != null && main.Width > 0 ? 3 : 0;
        double total = signSize + signGap + main.Width + secGap + (sec?.Width ?? 0);

        double left = align switch
        {
            CellAlign.Right => x + pad + Math.Max(0, avail - total),
            CellAlign.Center => x + pad + Math.Max(0, (avail - total) / 2),
            _ => x + pad,
        };
        double baseline = mid + data.CenterToBaseline(s.DataFontSize);
        double cursor = left;
        if (signSize > 0 && !signAfter)
        {
            DrawIcon(dc, SignIcon(cell.Sign), TimingGridStyle.Sign(cell.Sign), cursor, mid - signSize / 2, signSize);
            cursor += signSize + signGap;
        }
        TabularText.Draw(dc, main, textBrush, cursor, baseline);
        cursor += main.Width + secGap;
        if (sec != null)
        {
            TabularText.Draw(dc, sec, TimingGridStyle.SecondaryText(surface), cursor, baseline);
            cursor += sec.Width;
        }
        if (signSize > 0 && signAfter)
            DrawIcon(dc, SignIcon(cell.Sign), TimingGridStyle.Sign(cell.Sign), cursor + signGap, mid - signSize / 2, signSize);
    }

    private static LabWorkspaceIcon SignIcon(CellSign sign) => sign switch
    {
        CellSign.ClassBest => LabWorkspaceIcons.Diamond,
        CellSign.Anomaly => LabWorkspaceIcons.Warning,
        _ => LabWorkspaceIcons.Pencil,
    };

    internal void DrawIcon(DrawingContext dc, LabWorkspaceIcon icon, Brush brush, double x, double y, double size)
    {
        double k = size / LabWorkspaceIcons.GridSize;
        dc.PushTransform(new MatrixTransform(k, 0, 0, k, x, y));
        if (icon.Filled) dc.DrawGeometry(brush, null, icon.Geometry);
        else dc.DrawGeometry(null, PenOf(brush, LabWorkspaceIcons.StrokeThickness), icon.Geometry);
        dc.Pop();
    }

    // ---------------------------------------------------------------- header (09 §6.2)

    /// <summary>Header captions as read, in column order («NET ≈ / с учётом питов»): for UX-12 checks and automation.</summary>
    public IReadOnlyList<string> HeaderTexts => _vm.Columns.Select(c => c.HeaderText).ToList();

    internal void RenderHeader(DrawingContext dc, double width, double height, Visual visual)
    {
        var s = _vm.Sizes;
        dc.DrawRectangle(LabWorkspace.PanelHeader, null, new Rect(0, 0, width, height));
        float dpi = Dpi(visual);
        var cols = _vm.Columns;
        int pinned = _vm.PinnedCount;
        double offset = _vm.HorizontalOffset;

        if (_scrollingWidth > 0)
        {
            var clip = new RectangleGeometry(new Rect(_pinnedWidth, 0, Math.Max(0, width - _pinnedWidth), height));
            clip.Freeze();
            dc.PushClip(clip);
            for (int i = pinned; i < cols.Length; i++)
            {
                double x = _pinnedWidth + _x[i] - offset;
                if (x + _w[i] <= _pinnedWidth || x >= width) continue;
                DrawHeaderCell(dc, cols[i], x, _w[i], height, dpi, s);
            }
            dc.Pop();
        }
        for (int i = 0; i < pinned && i < cols.Length; i++)
            DrawHeaderCell(dc, cols[i], _x[i], _w[i], height, dpi, s);
        if (pinned > 0 && _scrollingWidth > 0)
        {
            dc.DrawRectangle(LabWorkspace.LineStrong, null, new Rect(_pinnedWidth - 1, 0, 1, height));
            if (offset > 0) dc.DrawRectangle(Shadow(), null, new Rect(_pinnedWidth, 0, 4, height));
        }
        dc.DrawRectangle(LabWorkspace.LineStrong, null, new Rect(0, height - 1, width, 1));

        if (_vm.IsOrderFrozen)
        {
            // «⏸ порядок» in the corner (10 §4.5), Muted
            var font = TabularText.Get(FontWeights.SemiBold);
            var text = font.Prepare("порядок", s.CaptionFontSize, dpi);
            double bw = text.Width + 22, bx = Math.Max(0, width - bw - 4);
            dc.DrawRectangle(LabWorkspace.PanelHeader, null, new Rect(bx, 0, bw + 4, height - 1));
            double ph = Math.Round(s.CaptionFontSize * 0.8), py = height / 2 - ph / 2;
            dc.DrawRectangle(LabTheme.Muted, null, new Rect(bx + 6, py, 2, ph));
            dc.DrawRectangle(LabTheme.Muted, null, new Rect(bx + 10, py, 2, ph));
            TabularText.Draw(dc, text, LabTheme.Muted, bx + 16, height / 2 + font.CenterToBaseline(s.CaptionFontSize));
        }
    }

    private void DrawHeaderCell(DrawingContext dc, TimingColumn column, double x, double w, double h, float dpi, LabWorkspaceSizes s)
    {
        var bold = TabularText.Get(FontWeights.Bold);
        var regular = TabularText.Get(FontWeights.Normal);
        double pad = s.CellPaddingX;
        double avail = Math.Max(0, w - 2 * pad);
        bool sorted = _vm.SortColumnId == column.Id;
        double signSize = column.HeaderSign != CellSign.None ? Math.Round(11 * s.LabelFontSize / 10.5) : 0;
        double arrow = sorted ? Math.Round(8 * s.LabelFontSize / 10.5) : 0;

        string caption = column.Caption.ToUpperInvariant();
        caption = bold.Fit(caption, s.LabelFontSize, Math.Max(0, avail - signSize - arrow - (signSize > 0 ? 2 : 0) - (arrow > 0 ? 2 : 0)));
        var line1 = bold.Prepare(caption, s.LabelFontSize, dpi);
        double total = line1.Width + (signSize > 0 ? signSize + 2 : 0) + (arrow > 0 ? arrow + 2 : 0);
        double left = column.Align switch
        {
            CellAlign.Right => x + pad + Math.Max(0, avail - total),
            CellAlign.Center => x + pad + Math.Max(0, (avail - total) / 2),
            _ => x + pad,
        };
        bool twoLines = column.Caption2 != null;
        double y1 = twoLines ? h * 0.40 : h / 2;
        double baseline1 = y1 + bold.CenterToBaseline(s.LabelFontSize);
        TabularText.Draw(dc, line1, LabWorkspace.TextSecondary, left, baseline1);
        double cursor = left + line1.Width;
        if (signSize > 0)
        {
            DrawIcon(dc, LabWorkspaceIcons.Pencil, LabWorkspace.TextSecondary, cursor + 2, y1 - signSize / 2, signSize);
            cursor += signSize + 2;
        }
        if (arrow > 0)
            DrawIcon(dc, _vm.SortDescending ? LabWorkspaceIcons.ArrowDown : LabWorkspaceIcons.ArrowUp, LabTheme.Gold, cursor + 2, y1 - arrow / 2, arrow);
        if (twoLines)
        {
            string c2 = regular.Fit(column.Caption2!, s.CaptionFontSize, avail);
            var line2 = regular.Prepare(c2, s.CaptionFontSize, dpi);
            double l2 = column.Align switch
            {
                CellAlign.Right => x + pad + Math.Max(0, avail - line2.Width),
                CellAlign.Center => x + pad + Math.Max(0, (avail - line2.Width) / 2),
                _ => x + pad,
            };
            TabularText.Draw(dc, line2, LabWorkspace.TextSecondary, l2, h * 0.76 + regular.CenterToBaseline(s.CaptionFontSize));
        }
    }

    internal void OnHeaderMouseDown(Point position)
    {
        int col = HitColumn(position.X);
        if (col >= 0) _vm.SortBy(_vm.Columns[col].Id);
    }
}

/// <summary>A row of the table and the element it is drawn in.</summary>
public sealed class TimingRowEventArgs(RowViewModel row, FrameworkElement element) : EventArgs
{
    public RowViewModel Row { get; } = row;
    public FrameworkElement Element { get; } = element;
}

/// <summary>Header of <see cref="TimingGrid"/>: same column layout and horizontal offset as the rows (10 §11.2).</summary>
internal sealed class TimingHeaderElement : FrameworkElement
{
    public TimingHeaderElement()
    {
        SnapsToDevicePixels = true;
        Cursor = Cursors.Hand;
    }

    private TimingGrid? Host => TimingGrid.GetHost(this);

    protected override Size MeasureOverride(Size availableSize)
    {
        double h = Host?.ViewModel.Sizes.TableHeaderHeight ?? LabWorkspace.HeaderHeight;
        double w = double.IsInfinity(availableSize.Width) ? (Host is { } o ? o.PinnedWidth + o.ScrollingWidth : 0) : availableSize.Width;
        return new Size(w, h);
    }

    protected override void OnRender(DrawingContext dc)
    {
        Host?.RenderHeader(dc, ActualWidth, ActualHeight, this);
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        Host?.OnHeaderMouseDown(e.GetPosition(this));
        e.Handled = true;
        base.OnMouseLeftButtonDown(e);
    }
}

/// <summary>
/// One row of <see cref="TimingGrid"/>: one visual, drawn in <c>OnRender</c> (10 §11.2). Reused by the recycling panel:
/// its <c>DataContext</c> is the <see cref="RowViewModel"/>, and it redraws when that row raises <c>Changed</c>.
/// </summary>
internal sealed class TimingRowElement : FrameworkElement
{
    private RowViewModel? _row;
    private int _tipColumn = -1;
    private readonly ToolTip _tip;

    public TimingRowElement()
    {
        SnapsToDevicePixels = true;
        _tip = new ToolTip
        {
            Background = LabWorkspace.Tooltip,
            BorderBrush = LabWorkspace.TooltipBorder,
            Foreground = LabTheme.Text,
            Padding = new Thickness(10, 8, 10, 8),
            FontFamily = new FontFamily(LabWorkspace.FontFamilyChain),
            FontSize = 12,
        };
        ToolTipService.SetInitialShowDelay(this, 300); // 09 §6.9
        DataContextChanged += OnDataContextChanged;
    }

    public RowViewModel? Row => _row;

    private TimingGrid? Host => TimingGrid.GetHost(this);

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_row != null) _row.Changed -= OnRowChanged;
        _row = e.NewValue as RowViewModel;
        if (_row != null) _row.Changed += OnRowChanged;
        _tipColumn = -1;
        ToolTip = null;
        InvalidateVisual();
    }

    private void OnRowChanged(object? sender, EventArgs e)
    {
        _tipColumn = -1;
        InvalidateVisual();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        double h = Host?.RowHeight ?? LabWorkspace.RowHeight;
        double w = double.IsInfinity(availableSize.Width) ? (Host is { } o ? o.PinnedWidth + o.ScrollingWidth : 0) : availableSize.Width;
        return new Size(w, h);
    }

    protected override void OnRender(DrawingContext dc) => Host?.RenderRow(dc, _row, ActualWidth, ActualHeight, IsMouseOver, this);

    protected override void OnMouseEnter(MouseEventArgs e)
    {
        InvalidateVisual();
        base.OnMouseEnter(e);
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        InvalidateVisual();
        base.OnMouseLeave(e);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (Host is not { } o || _row is null) return;
        int col = o.HitColumn(e.GetPosition(this).X);
        if (col == _tipColumn) return;
        _tipColumn = col;
        if (col < 0) { ToolTip = null; return; }
        _tip.Content = TimingColumns.Tooltip(o.ViewModel.Columns[col], _row.Model);
        ToolTip = _tip;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        if (Host is { } o && _row != null) o.OnRowMouseDown(this, _row, e.GetPosition(this));
        base.OnMouseLeftButtonDown(e);
    }

    protected override void OnMouseRightButtonUp(MouseButtonEventArgs e)
    {
        if (Host is { } o && _row != null)
        {
            o.ViewModel.Select(_row.EntryId);
            o.OnRowContextMenu(this, _row);
            e.Handled = true;
        }
        base.OnMouseRightButtonUp(e);
    }
}
