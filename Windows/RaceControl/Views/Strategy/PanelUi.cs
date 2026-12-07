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
/// </summary>
public sealed class PriorityPanel : Panel
{
    public static readonly DependencyProperty PriorityProperty = DependencyProperty.RegisterAttached(
        "Priority", typeof(int), typeof(PriorityPanel), new FrameworkPropertyMetadata(0, FrameworkPropertyMetadataOptions.AffectsParentMeasure));

    public static void SetPriority(UIElement e, int value) => e.SetValue(PriorityProperty, value);
    public static int GetPriority(UIElement e) => (int)e.GetValue(PriorityProperty);

    private readonly HashSet<UIElement> _dropped = new();

    public Orientation Orientation { get; set; } = Orientation.Horizontal;

    /// <summary>Children dropped at the last measure (for the layout tests).</summary>
    public IReadOnlyCollection<UIElement> Dropped => _dropped;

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
        if (double.IsFinite(room))
            foreach (var c in children.OrderBy(GetPriority))
            {
                if (along <= room) break;
                _dropped.Add(c);
                along -= h ? c.DesiredSize.Width : c.DesiredSize.Height;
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
                c.Arrange(h ? new Rect(at, 0, 0, 0) : new Rect(0, at, 0, 0));
                continue;
            }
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
