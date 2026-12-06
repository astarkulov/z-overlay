using System.Globalization;
using System.Windows;
using System.Windows.Media;
using WpfPath = System.Windows.Shapes.Path;

namespace ApexHUD.Core.Theme;

/// <summary>
/// Icons and meaningful signs of Race Control as geometry, not font glyphs (09 §8): Bahnschrift and Segoe UI miss
/// ✎ ◆ ⚠ ✕ ✓ ★ ☆ ▸ ▾, so the signs are drawn. Grid 12 × 12 DIP, stroke 1.5, frozen (usable from any thread).
/// Mathematical signs ≈ ≥ ○ ● stay text through <see cref="LabWorkspace.FontFamilyChain"/>.
/// </summary>
public static class LabWorkspaceIcons
{
    /// <summary>Design grid of every icon (09 §8).</summary>
    public const double GridSize = 12;

    /// <summary>Stroke width of outlined icons (09 §8).</summary>
    public const double StrokeThickness = 1.5;

    // Rail: six workspaces, export, settings (10 §2.1)
    public static readonly LabWorkspaceIcon Engineer   = Stroke(nameof(Engineer), "M1.5,9 A4.5,4.5 0 1 1 10.5,9 M6,9 L8.5,4.5");
    public static readonly LabWorkspaceIcon Strategist = Stroke(nameof(Strategist), "M2.5,10.5 L2.5,1.5 L9.5,1.5 L8,4 L9.5,6.5 L2.5,6.5");
    public static readonly LabWorkspaceIcon PitWall    = Stroke(nameof(PitWall), "M6,1.5 A4.5,4.5 0 1 1 5.99,1.5 Z M6,4 A2,2 0 1 1 5.99,4 Z");
    public static readonly LabWorkspaceIcon Manager    = Stroke(nameof(Manager), "M6,1.5 A2.25,2.25 0 1 1 5.99,1.5 Z M1.5,10.5 C1.5,7 10.5,7 10.5,10.5");
    public static readonly LabWorkspaceIcon Timing     = Stroke(nameof(Timing), "M1.5,2.5 L10.5,2.5 M1.5,6 L10.5,6 M1.5,9.5 L10.5,9.5");
    public static readonly LabWorkspaceIcon Analysis   = Stroke(nameof(Analysis), "M1.5,10.5 L10.5,10.5 M1.5,8.5 L4.5,5 L7,7 L10.5,2.5");
    public static readonly LabWorkspaceIcon Export     = Stroke(nameof(Export), "M6,1.5 L6,7.5 M3.5,4 L6,1.5 L8.5,4 M1.5,8 L1.5,10.5 L10.5,10.5 L10.5,8");
    public static readonly LabWorkspaceIcon Settings   = Stroke(nameof(Settings), "M1.5,3 L10.5,3 M1.5,9 L10.5,9 M4,1.5 L4,4.5 M8,7.5 L8,10.5");

    // Signs with meaning (09 §8)
    /// <summary>✎ manual mark (<c>LabWorkspace.Manual</c>).</summary>
    public static readonly LabWorkspaceIcon Pencil   = Stroke(nameof(Pencil), "M2,10 L2.5,8 L8.5,2 L10,3.5 L4,9.5 Z");
    /// <summary>◆ best lap of the session or class (<c>LabTheme.Purple</c>).</summary>
    public static readonly LabWorkspaceIcon Diamond  = Fill(nameof(Diamond), "M6,1.5 L10.5,6 L6,10.5 L1.5,6 Z");
    /// <summary>⚠ warning (<c>LabWorkspace.Warning</c>).</summary>
    public static readonly LabWorkspaceIcon Warning  = Stroke(nameof(Warning), "M6,1.5 L10.8,10.5 L1.2,10.5 Z M6,5 L6,7.5 M6,8.7 L6,9.2");
    /// <summary>✕ lost; close.</summary>
    public static readonly LabWorkspaceIcon Cross    = Stroke(nameof(Cross), "M2.5,2.5 L9.5,9.5 M9.5,2.5 L2.5,9.5");
    /// <summary>✓ confirmed; mark chosen.</summary>
    public static readonly LabWorkspaceIcon Check    = Stroke(nameof(Check), "M2,6.5 L4.8,9.2 L10,2.8");
    /// <summary>★ in the watchlist.</summary>
    public static readonly LabWorkspaceIcon StarFilled = Fill(nameof(StarFilled), StarPath);
    /// <summary>☆ not in the watchlist (<c>LabTheme.Dim</c>, decoration only, 09 §10).</summary>
    public static readonly LabWorkspaceIcon StarOutline = Stroke(nameof(StarOutline), StarPath);
    /// <summary>▸ current stint or visit; collapsed panel.</summary>
    public static readonly LabWorkspaceIcon TriangleRight = Fill(nameof(TriangleRight), "M4,2.5 L9,6 L4,9.5 Z");
    /// <summary>▾ menu; expanded panel.</summary>
    public static readonly LabWorkspaceIcon TriangleDown = Fill(nameof(TriangleDown), "M2.5,4 L9.5,4 L6,9 Z");
    /// <summary>▲ sort ascending; position gained.</summary>
    public static readonly LabWorkspaceIcon ArrowUp = Fill(nameof(ArrowUp), "M6,2.5 L10.5,9.5 L1.5,9.5 Z");
    /// <summary>▼ sort descending; position lost.</summary>
    public static readonly LabWorkspaceIcon ArrowDown = Fill(nameof(ArrowDown), "M1.5,2.5 L10.5,2.5 L6,9.5 Z");

    // Shell panel controls (10 §12)
    /// <summary>Maximize a panel to the whole workspace.</summary>
    public static readonly LabWorkspaceIcon Maximize = Stroke(nameof(Maximize), "M1.5,1.5 L10.5,1.5 L10.5,10.5 L1.5,10.5 Z");
    /// <summary>Restore a maximized panel.</summary>
    public static readonly LabWorkspaceIcon Restore = Stroke(nameof(Restore), "M3.5,1.5 L10.5,1.5 L10.5,8.5 M1.5,3.5 L8.5,3.5 L8.5,10.5 L1.5,10.5 Z");

    private const string StarPath =
        "M6,1.5 L7.18,4.68 L10.57,4.82 L7.9,6.92 L8.82,10.18 L6,8.3 L3.18,10.18 L4.1,6.92 L1.43,4.82 L4.82,4.68 Z";

    /// <summary>Every icon, for checks and the help page.</summary>
    public static IReadOnlyList<LabWorkspaceIcon> All { get; } =
    [
        Engineer, Strategist, PitWall, Manager, Timing, Analysis, Export, Settings,
        Pencil, Diamond, Warning, Cross, Check, StarFilled, StarOutline,
        TriangleRight, TriangleDown, ArrowUp, ArrowDown, Maximize, Restore,
    ];

    /// <summary>
    /// A WPF element that draws <paramref name="icon"/> at <paramref name="size"/> DIP in <paramref name="brush"/>:
    /// filled icons fill, outlined icons stroke 1.5 on the 12 px grid (scaled with the size).
    /// </summary>
    public static FrameworkElement Create(LabWorkspaceIcon icon, Brush brush, double size = GridSize)
    {
        var path = new WpfPath
        {
            Data = icon.Geometry,
            Width = GridSize,
            Height = GridSize,
            Stretch = Stretch.None,
            SnapsToDevicePixels = true,
        };
        if (Math.Abs(size - GridSize) > 1e-9)
        {
            var scale = new ScaleTransform(size / GridSize, size / GridSize);
            scale.Freeze();
            path.LayoutTransform = scale;
        }
        if (icon.Filled)
            path.Fill = brush;
        else
        {
            path.Stroke = brush;
            path.StrokeThickness = StrokeThickness;
            path.StrokeLineJoin = PenLineJoin.Round;
            path.StrokeStartLineCap = PenLineCap.Round;
            path.StrokeEndLineCap = PenLineCap.Round;
        }
        return path;
    }

    private static LabWorkspaceIcon Stroke(string name, string data) => new(name, Parse(data), Filled: false);
    private static LabWorkspaceIcon Fill(string name, string data) => new(name, Parse(data), Filled: true);

    private static Geometry Parse(string data)
    {
        var g = Geometry.Parse(data);
        if (g.CanFreeze) g.Freeze();
        return g;
    }

    /// <summary>Path data with invariant numbers (for diagnostics).</summary>
    public static string Describe(LabWorkspaceIcon icon) =>
        string.Create(CultureInfo.InvariantCulture, $"{icon.Name} {(icon.Filled ? "fill" : "stroke")} {icon.Geometry.Bounds}");
}

/// <summary>One icon: frozen geometry on the 12 × 12 grid; <see cref="Filled"/> = filled shape, otherwise a 1.5 stroke.</summary>
public sealed record LabWorkspaceIcon(string Name, Geometry Geometry, bool Filled);
