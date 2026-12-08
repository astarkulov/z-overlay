using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using ApexHUD.Core.Theme;

namespace ApexHUD.Windows.RaceControl.Views.Strategy;

/// <summary>
/// Small builders for the code-built panels of UI-04 (S-01, S-03, S-05, S-10). Sizes come from the density tokens of
/// the window (<see cref="LabWorkspace.SizeKeys"/>) through resource references, so a density change re-lays the panels
/// out without rebuilding them (10 §12). Colours are LabTheme / LabWorkspace tokens only (09 §2).
/// </summary>
internal static class PanelUi
{
    /// <summary>A text line with a font size token; trimmed with «…» instead of wrapping (09 §4.4).</summary>
    public static TextBlock Text(string sizeKey, Brush? foreground = null, bool bold = false, string text = "")
    {
        var t = new TextBlock
        {
            Text = text,
            Foreground = foreground ?? LabTheme.Text,
            FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };
        t.SetResourceReference(TextBlock.FontSizeProperty, sizeKey);
        return t;
    }

    /// <summary>A caption in capitals (section headings inside a panel: «ЛИДЕР С УЧЁТОМ ПИТОВ · ОЦЕНКА»).</summary>
    public static TextBlock Caption(string text)
    {
        var t = Text(LabWorkspace.SizeKeys.LabelFontSize, LabWorkspace.TextSecondary, bold: true, text: text.ToUpperInvariant());
        return t;
    }

    /// <summary>Tabular digits for numeric cells (10 §11.2, UX-10).</summary>
    public static TextBlock Number(string sizeKey, Brush? foreground = null, bool bold = false)
    {
        var t = Text(sizeKey, foreground, bold);
        System.Windows.Documents.Typography.SetNumeralAlignment(t, FontNumeralAlignment.Tabular);
        return t;
    }

    /// <summary>A bordered chip (S-01 chips, 09 §6.2).</summary>
    public static Border Chip(UIElement child, Brush? border = null, Brush? background = null) => new()
    {
        Style = Shell.StrategistWorkspace.ChipStyle,
        Child = child,
        BorderBrush = border ?? LabWorkspace.LineStrong,
        Background = background ?? Brushes.Transparent,
    };

    /// <summary>A tile of a panel (S-03 plan tiles, S-05 overview tiles).</summary>
    public static Border Tile(UIElement child) => new()
    {
        Style = Shell.StrategistWorkspace.TileStyle,
        Child = child,
    };

    /// <summary>A flat button with the window's <c>RcFlatButton</c> style when the window provides it.</summary>
    public static Button FlatButton(UIElement content, string name)
    {
        var b = new Button { Content = content, Padding = new Thickness(6, 0, 6, 0), Focusable = true };
        b.SetResourceReference(FrameworkElement.StyleProperty, "RcFlatButton");
        AutomationProperties.SetName(b, name);
        return b;
    }

    /// <summary>
    /// A fixed column that grows with the font of the density (UI-10M, 10 §12): its width is
    /// <paramref name="width"/> × the font size of <paramref name="fontSource"/> / <paramref name="baseFontSize"/>, so a
    /// column drawn for Compact still holds its numbers in Comfortable and Large.
    /// </summary>
    public static void ScaleWidth(ColumnDefinition column, TextBlock fontSource, double width, double baseFontSize) =>
        System.Windows.Data.BindingOperations.SetBinding(column, ColumnDefinition.WidthProperty,
            new System.Windows.Data.Binding(nameof(TextBlock.FontSize)) { Source = fontSource, Converter = new FontScaledWidth(width / baseFontSize) });

    /// <summary>Font size (DIP) → a pixel <see cref="GridLength"/> of <c>size × factor</c>, rounded up to whole DIP.</summary>
    private sealed class FontScaledWidth(double factor) : System.Windows.Data.IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) =>
            new GridLength(Math.Ceiling((value is double size && double.IsFinite(size) ? size : 0) * factor));

        public object ConvertBack(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) =>
            throw new NotSupportedException();
    }

    public static void Id(FrameworkElement e, string automationId, string name)
    {
        AutomationProperties.SetAutomationId(e, automationId);
        AutomationProperties.SetName(e, name);
    }

    /// <summary>The key of the window slot an element is in (AutomationId «rc-slot-…», set by the shell), or null.</summary>
    public static string? SlotKey(DependencyObject element)
    {
        const string prefix = "rc-slot-";
        for (DependencyObject? d = element; d != null; d = (d is Visual v ? VisualTreeHelper.GetParent(v) : null) ?? LogicalTreeHelper.GetParent(d))
            if (d is FrameworkElement fe && AutomationProperties.GetAutomationId(fe) is { } id && id.StartsWith(prefix, StringComparison.Ordinal))
                return id[prefix.Length..];
        return null;
    }
}

/// <summary>
/// A stack that drops its least important children when they do not fit (10 §2.4, §12): every child has a priority;
/// while the children need more room than the panel has, the one with the lowest priority is arranged empty (zero
/// size, nothing drawn, nothing clipped half-way). Horizontal for the S-01 strip, vertical for the panels of a slot,
/// so a smaller window or a larger density never cuts a line in half and never needs a scroll bar.
/// <para>A horizontal child with a <see cref="MinLengthProperty"/> (secondary text such as the track name of S-01,
/// UI-10M, DL-065) gives way first: such children are shrunk from the lowest priority up, each down to that width, and
/// trim with «…» (09 §4.4). Only when that is not enough are children dropped, from the lowest priority up.</para>
/// </summary>
public sealed class PriorityPanel : Panel
{
    public static readonly DependencyProperty PriorityProperty = DependencyProperty.RegisterAttached(
        "Priority", typeof(int), typeof(PriorityPanel), new FrameworkPropertyMetadata(0, FrameworkPropertyMetadataOptions.AffectsParentMeasure));

    /// <summary>
    /// The narrowest width (DIP, margin included) a horizontal child may be shrunk to before it is dropped; NaN (default):
    /// the child is shown whole or dropped.
    /// </summary>
    public static readonly DependencyProperty MinLengthProperty = DependencyProperty.RegisterAttached(
        "MinLength", typeof(double), typeof(PriorityPanel), new FrameworkPropertyMetadata(double.NaN, FrameworkPropertyMetadataOptions.AffectsParentMeasure));

    public static void SetPriority(UIElement e, int value) => e.SetValue(PriorityProperty, value);
    public static int GetPriority(UIElement e) => (int)e.GetValue(PriorityProperty);

    public static void SetMinLength(UIElement e, double value) => e.SetValue(MinLengthProperty, value);
    public static double GetMinLength(UIElement e) => (double)e.GetValue(MinLengthProperty);

    private readonly HashSet<UIElement> _dropped = new();
    private readonly HashSet<UIElement> _shrunk = new();
    private readonly HashSet<UIElement> _hidden = new();

    public Orientation Orientation { get; set; } = Orientation.Horizontal;

    /// <summary>Children dropped at the last measure (for the layout tests).</summary>
    public IReadOnlyCollection<UIElement> Dropped => _dropped;

    /// <summary>Children shrunk below their natural width at the last measure (they trim with «…»).</summary>
    public IReadOnlyCollection<UIElement> Shrunk => _shrunk;

    protected override Size MeasureOverride(Size available)
    {
        bool h = Orientation == Orientation.Horizontal;
        double along = 0, across = 0;
        var children = new List<UIElement>(InternalChildren.Count);
        foreach (UIElement c in InternalChildren)
        {
            if (c.Visibility == Visibility.Collapsed) continue;
            children.Add(c);
            c.Measure(h ? new Size(double.PositiveInfinity, available.Height) : new Size(available.Width, double.PositiveInfinity));
            along += h ? c.DesiredSize.Width : c.DesiredSize.Height;
            across = Math.Max(across, h ? c.DesiredSize.Height : c.DesiredSize.Width);
        }
        double room = h ? available.Width : available.Height;
        _dropped.Clear();
        _shrunk.Clear();
        if (double.IsFinite(room) && along > room)
        {
            var order = children.OrderBy(GetPriority).ToList();
            // 1) Children with a MinLength give way first, from the lowest priority up, each down to its MinLength
            foreach (var c in order)
            {
                if (along <= room) break;
                double min = h ? GetMinLength(c) : double.NaN;
                if (!double.IsFinite(min)) continue;
                double natural = c.DesiredSize.Width;
                if (natural <= min) continue;
                double width = Math.Max(min, natural - (along - room));
                c.Measure(new Size(width, available.Height));
                along -= natural - c.DesiredSize.Width;
                _shrunk.Add(c);
            }
            // 2) Still too long: drop children from the lowest priority up
            for (int i = 0; i < order.Count && along > room; i++)
            {
                var c = order[i];
                _shrunk.Remove(c);
                _dropped.Add(c);
                along -= h ? c.DesiredSize.Width : c.DesiredSize.Height;
            }
        }
        if (double.IsFinite(room)) along = Math.Min(along, room);
        return h ? new Size(along, across) : new Size(double.IsFinite(available.Width) ? Math.Min(across, available.Width) : across, along);
    }

    protected override Size ArrangeOverride(Size final)
    {
        bool h = Orientation == Orientation.Horizontal;
        double at = 0;
        foreach (UIElement c in InternalChildren)
        {
            if (c.Visibility == Visibility.Collapsed) continue;
            if (_dropped.Contains(c))
            {
                // Hidden, not only clipped (UI-10M): a dropped child is not drawn, not visible to UI Automation and keeps
                // no box of its natural size past the panel; Hidden ↔ Visible does not invalidate the layout
                if (c.Visibility == Visibility.Visible)
                {
                    c.SetCurrentValue(VisibilityProperty, Visibility.Hidden);
                    _hidden.Add(c);
                }
                c.Arrange(h ? new Rect(at, 0, 0, 0) : new Rect(0, at, 0, 0));
                continue;
            }
            if (_hidden.Remove(c) && c.Visibility == Visibility.Hidden) c.SetCurrentValue(VisibilityProperty, Visibility.Visible);
            if (h)
            {
                c.Arrange(new Rect(at, 0, c.DesiredSize.Width, final.Height));
                at += c.DesiredSize.Width;
            }
            else
            {
                c.Arrange(new Rect(0, at, final.Width, c.DesiredSize.Height));
                at += c.DesiredSize.Height;
            }
        }
        return final;
    }
}

/// <summary>
/// The window strip (S-01 line, 10 §3): children in one row, those with <see cref="SideProperty"/> = Left packed from the
/// left, the others packed to the right, in their order. When the row is wider than the strip, children give way in the
/// order of <see cref="YieldProperty"/> (1 first, then 2, …; 0 never): each is measured again with the room it may keep,
/// and a <see cref="PriorityPanel"/> child drops or shrinks its own least important items (UI-10M, DL-065). So the hints
/// Ctrl K and F11 give way before the track and the leader of S-01, and the recording status and the window menu keep
/// their room.
/// </summary>
public sealed class StripPanel : Panel
{
    public static readonly DependencyProperty SideProperty = DependencyProperty.RegisterAttached(
        "Side", typeof(Dock), typeof(StripPanel), new FrameworkPropertyMetadata(Dock.Left, FrameworkPropertyMetadataOptions.AffectsParentMeasure));

    public static readonly DependencyProperty YieldProperty = DependencyProperty.RegisterAttached(
        "Yield", typeof(int), typeof(StripPanel), new FrameworkPropertyMetadata(0, FrameworkPropertyMetadataOptions.AffectsParentMeasure));

    public static void SetSide(UIElement e, Dock value) => e.SetValue(SideProperty, value);
    public static Dock GetSide(UIElement e) => (Dock)e.GetValue(SideProperty);
    public static void SetYield(UIElement e, int value) => e.SetValue(YieldProperty, value);
    public static int GetYield(UIElement e) => (int)e.GetValue(YieldProperty);

    protected override Size MeasureOverride(Size available)
    {
        double total = 0, height = 0;
        var children = new List<UIElement>(InternalChildren.Count);
        foreach (UIElement c in InternalChildren)
        {
            if (c.Visibility == Visibility.Collapsed) continue;
            children.Add(c);
            c.Measure(new Size(double.PositiveInfinity, available.Height));
            total += c.DesiredSize.Width;
        }
        if (double.IsFinite(available.Width) && total > available.Width)
            foreach (var c in children.Where(c => GetYield(c) > 0).OrderBy(GetYield))
            {
                if (total <= available.Width) break;
                double before = c.DesiredSize.Width;
                c.Measure(new Size(Math.Max(0, before - (total - available.Width)), available.Height));
                total -= before - c.DesiredSize.Width;
            }
        foreach (var c in children) height = Math.Max(height, c.DesiredSize.Height);
        return new Size(double.IsFinite(available.Width) ? Math.Min(total, available.Width) : total, height);
    }

    protected override Size ArrangeOverride(Size final)
    {
        double left = 0;
        var right = new List<UIElement>();
        foreach (UIElement c in InternalChildren)
        {
            if (c.Visibility == Visibility.Collapsed) continue;
            if (GetSide(c) != Dock.Left) { right.Add(c); continue; }
            c.Arrange(new Rect(left, 0, c.DesiredSize.Width, final.Height));
            left += c.DesiredSize.Width;
        }
        double x = final.Width;
        for (int i = right.Count - 1; i >= 0; i--)
        {
            var c = right[i];
            x -= c.DesiredSize.Width;
            c.Arrange(new Rect(Math.Max(left, x), 0, c.DesiredSize.Width, final.Height));
        }
        return final;
    }
}
