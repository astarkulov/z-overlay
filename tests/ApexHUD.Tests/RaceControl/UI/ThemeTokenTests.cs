using System.Windows;
using System.Windows.Media;
using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.Theme;

namespace ApexHUD.Tests.RaceControl.UI;

/// <summary>
/// Race Control tokens (09 §2, §11, 10 §12; UI-01). Expected values are literals from 09: the hex values of 09 §2 and
/// the contrast table of 09 §11 (computed there by an independent script). Contrast here uses the WCAG 2.x formula
/// implemented in this test, not in the product. Also: existing LabTheme tokens unchanged (D-27), UX-07 minimums in
/// every density mode, icons frozen on the 12 px grid (09 §8).
/// </summary>
public class ThemeTokenTests
{
    // ---------------- WCAG 2.x, implemented here (12 §8) ----------------

    private static double Channel(byte c)
    {
        double s = c / 255.0;
        return s <= 0.04045 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
    }

    private static double Luminance(Color c) => 0.2126 * Channel(c.R) + 0.7152 * Channel(c.G) + 0.0722 * Channel(c.B);

    private static double Contrast(Color a, Color b)
    {
        double la = Luminance(a), lb = Luminance(b);
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
    }

    private static Color C(SolidColorBrush b) => b.Color;

    private static Color Hex(string hex) => (Color)ColorConverter.ConvertFromString(hex);

    [Fact]
    public void Wcag_formula_matches_the_reference_points()
    {
        // Known WCAG values: black/white 21:1, equal colours 1:1, #767676 on white 4.54:1
        Assert.Equal(21.0, Contrast(Colors.Black, Colors.White), 3);
        Assert.Equal(1.0, Contrast(Hex("#336699"), Hex("#336699")), 6);
        Assert.Equal(4.54, Contrast(Hex("#767676"), Colors.White), 2);
    }

    // ---------------- Token values (09 §2.1–2.6) ----------------

    public static TheoryData<string, string> WorkspaceTokens => new()
    {
        { nameof(LabWorkspace.Canvas), "#FF0E0F11" },
        { nameof(LabWorkspace.Panel), "#FF141417" },
        { nameof(LabWorkspace.PanelHeader), "#FF1A1B1F" },
        { nameof(LabWorkspace.Row), "#FF17181B" },
        { nameof(LabWorkspace.RowAlt), "#FF1A1B1F" },
        { nameof(LabWorkspace.Hover), "#FF202127" },
        { nameof(LabWorkspace.Selected), "#FF1B2638" },
        { nameof(LabWorkspace.SelectedEdge), "#FF4C8DFF" },
        { nameof(LabWorkspace.OwnRow), "#FF33290F" },
        { nameof(LabWorkspace.Line), "#FF24252B" },
        { nameof(LabWorkspace.LineStrong), "#FF2E2F36" },
        { nameof(LabWorkspace.Grid), "#FF222329" },
        { nameof(LabWorkspace.Tooltip), "#FF0B0B0D" },
        { nameof(LabWorkspace.TooltipBorder), "#FF3A3B42" },
        { nameof(LabWorkspace.TextSecondary), "#FFB4B4BC" },
        { nameof(LabWorkspace.RedOnHighlight), "#FFFF5F6D" },
        { nameof(LabWorkspace.Warning), "#FFFF8C42" },
        { nameof(LabWorkspace.Manual), "#FF22D3EE" },
        { nameof(LabWorkspace.ManualBg), "#FF0F2226" },
        { nameof(LabWorkspace.ManualLine), "#FF23474F" },
        { nameof(LabWorkspace.ManualText), "#FFBDF3FB" },
        { nameof(LabWorkspace.FlagYellow), "#FFFFDA59" },
        { nameof(LabWorkspace.FlagGreenBg), "#FF12301F" },
        { nameof(LabWorkspace.FlagGreenLine), "#FF1F5A38" },
        { nameof(LabWorkspace.FlagGreenText), "#FF7BE7A8" },
        { nameof(LabWorkspace.SeriesOwn), "#FFF0B90B" },
        { nameof(LabWorkspace.SeriesA), "#FF4C8DFF" },
        { nameof(LabWorkspace.SeriesB), "#FFE24D8B" },
        { nameof(LabWorkspace.SeriesContext), "#FF5D5D66" },
        { nameof(LabWorkspace.NightBand), "#0D7FB0FF" },
        { nameof(LabWorkspace.ClassBand), "#298B8B93" },
        { nameof(LabWorkspace.FcyHatch), "#52FFDA59" },
        { nameof(LabWorkspace.GapHatch), "#FFFF8C42" },
        { nameof(LabWorkspace.ForecastHatch), "#59F4F4F5" },
        { nameof(LabWorkspace.FutureShade), "#800E0F11" },
        { nameof(LabWorkspace.LaneFill), "#FF2C2D33" },
        { nameof(LabWorkspace.LaneStroke), "#FF3A3B42" },
        { nameof(LabWorkspace.LaneSelected), "#FF24406E" },
        { nameof(LabWorkspace.LaneOwnBg), "#FF241E0C" },
    };

    [Theory]
    [MemberData(nameof(WorkspaceTokens))]
    public void Workspace_token_has_the_value_of_09(string name, string argb)
    {
        var field = typeof(LabWorkspace).GetField(name);
        Assert.NotNull(field);
        var brush = Assert.IsType<SolidColorBrush>(field!.GetValue(null));
        Assert.True(brush.IsFrozen, name + " must be frozen (usable from any thread)");
        Assert.Equal(Hex(argb), brush.Color);
    }

    [Fact]
    public void Every_workspace_brush_is_listed_and_frozen()
    {
        var listed = WorkspaceTokens.Select(r => (string)r[0]).ToHashSet();
        var fields = typeof(LabWorkspace).GetFields().Where(f => f.FieldType == typeof(SolidColorBrush)).ToList();
        Assert.Equal(39, fields.Count);
        foreach (var f in fields)
        {
            Assert.Contains(f.Name, listed);
            Assert.True(((SolidColorBrush)f.GetValue(null)!).IsFrozen, f.Name);
        }
    }

    [Fact]
    public void Repeated_values_point_to_LabTheme()
    {
        // 09 §2.7: repeated values reference LabTheme instead of copying
        Assert.Same(LabTheme.Gold, LabWorkspace.SeriesOwn);
        Assert.Same(LabTheme.Dim, LabWorkspace.SeriesContext);
    }

    [Fact]
    public void Mockup_size_constants_are_those_of_09()
    {
        Assert.Equal(24, LabWorkspace.RowHeight);
        Assert.Equal(26, LabWorkspace.HeaderHeight);
        Assert.Equal(36, LabWorkspace.ToolbarHeight);
        Assert.Equal(44, LabWorkspace.WindowHeaderHeight);
        Assert.Equal(3, LabWorkspace.StatusBarWidth);
        Assert.Equal(2, LabWorkspace.SelectedEdgeWidth);
        Assert.Equal(2, LabWorkspace.PanelGap);
        Assert.Equal(4, LabWorkspace.MaxCornerRadius);
        Assert.Equal(3, LabWorkspace.MaxCompareSeries);
    }

    // ---------------- Existing LabTheme tokens unchanged (D-27, 01 §3.4) ----------------

    public static TheoryData<string, string> LabThemeBrushes => new()
    {
        { nameof(LabTheme.Cell), "#FF0F0F11" },
        { nameof(LabTheme.CardEdge), "#80000000" },
        { nameof(LabTheme.Text), "#FFF4F4F5" },
        { nameof(LabTheme.Muted), "#FF8B8B93" },
        { nameof(LabTheme.Dim), "#FF5D5D66" },
        { nameof(LabTheme.Gold), "#FFF0B90B" },
        { nameof(LabTheme.GoldText), "#FFF3E3A8" },
        { nameof(LabTheme.PlayerRow), "#FF6E5A17" },
        { nameof(LabTheme.PlayerCellText), "#FF1B1500" },
        { nameof(LabTheme.Green), "#FF3DDC84" },
        { nameof(LabTheme.Red), "#FFFF4D5E" },
        { nameof(LabTheme.Purple), "#FFC86BFF" },
        { nameof(LabTheme.Blue), "#FF2F7BFF" },
        { nameof(LabTheme.BlueText), "#FF7FB0FF" },
        { nameof(LabTheme.AheadLap), "#FFFF8A95" },
        { nameof(LabTheme.BehindLap), "#FF7FB0FF" },
        { nameof(LabTheme.IrChipBg), "#FFECECEF" },
        { nameof(LabTheme.IrChipText), "#FF111114" },
        { nameof(LabTheme.IrChipUp), "#FF119B4F" },
        { nameof(LabTheme.IrChipDown), "#FFD4283B" },
        { nameof(LabTheme.LicSrBg), "#FF24304A" },
        { nameof(LabTheme.LicSrText), "#FFDBE6FF" },
    };

    [Theory]
    [MemberData(nameof(LabThemeBrushes))]
    public void LabTheme_token_is_unchanged(string name, string argb)
    {
        var field = typeof(LabTheme).GetField(name);
        Assert.NotNull(field);
        Assert.Equal(Hex(argb), ((SolidColorBrush)field!.GetValue(null)!).Color);
    }

    [Fact]
    public void LabTheme_constants_are_unchanged()
    {
        Assert.Equal((byte)0x14, LabTheme.PanelR);
        Assert.Equal((byte)0x14, LabTheme.PanelG);
        Assert.Equal((byte)0x17, LabTheme.PanelB);
        Assert.Equal((byte)0x1D, LabTheme.RowR);
        Assert.Equal((byte)0x1D, LabTheme.RowG);
        Assert.Equal((byte)0x21, LabTheme.RowB);
        Assert.Equal((byte)0x20, LabTheme.Row2R);
        Assert.Equal((byte)0x20, LabTheme.Row2G);
        Assert.Equal((byte)0x25, LabTheme.Row2B);
        Assert.Equal((byte)0x0A, LabTheme.LineR);
        Assert.Equal((byte)0x0A, LabTheme.LineG);
        Assert.Equal((byte)0x0B, LabTheme.LineB);
        Assert.Equal("#8B8B93", LabTheme.MutedHex);
        Assert.Equal(0.45, LabTheme.FadedOpacity);
        Assert.Equal(-18, LabTheme.StripeSkew);
    }

    // ---------------- Contrast (09 §11, UX-07, AC-UX-05) ----------------

    private static readonly (string Name, SolidColorBrush Brush)[] RowBackgrounds =
    [
        ("Canvas", LabWorkspace.Canvas), ("Panel", LabWorkspace.Panel), ("PanelHeader", LabWorkspace.PanelHeader),
        ("Row", LabWorkspace.Row), ("RowAlt", LabWorkspace.RowAlt), ("Hover", LabWorkspace.Hover),
        ("Selected", LabWorkspace.Selected), ("OwnRow", LabWorkspace.OwnRow), ("ManualBg", LabWorkspace.ManualBg),
        ("Tooltip", LabWorkspace.Tooltip),
    ];

    /// <summary>
    /// Text tokens and the backgrounds they are allowed on (09 §2.2, §2.4): Muted not on Selected / OwnRow
    /// (TextSecondary there), Red not on OwnRow (RedOnHighlight there). Dim is decoration only and carries no text.
    /// </summary>
    private static IEnumerable<(string Text, SolidColorBrush Brush, string[] Except)> TextTokens()
    {
        yield return ("Text", LabTheme.Text, []);
        yield return ("TextSecondary", LabWorkspace.TextSecondary, []);
        yield return ("Muted", LabTheme.Muted, ["Selected", "OwnRow"]);
        yield return ("Gold", LabTheme.Gold, []);
        yield return ("GoldText", LabTheme.GoldText, []);
        yield return ("Green", LabTheme.Green, []);
        yield return ("Red", LabTheme.Red, ["OwnRow"]);
        yield return ("Purple", LabTheme.Purple, []);
        yield return ("BlueText", LabTheme.BlueText, []);
        yield return ("Warning", LabWorkspace.Warning, []);
        yield return ("Manual", LabWorkspace.Manual, []);
        yield return ("ManualText", LabWorkspace.ManualText, []);
    }

    [Fact]
    public void Every_text_token_is_at_least_4_5_to_1_on_every_allowed_row_background()
    {
        var failures = new List<string>();
        foreach (var (text, brush, except) in TextTokens())
            foreach (var (bg, bgBrush) in RowBackgrounds)
            {
                if (except.Contains(bg)) continue;
                double c = Contrast(C(brush), C(bgBrush));
                if (c < 4.5) failures.Add($"{text} on {bg}: {c:0.00}");
            }
        Assert.True(failures.Count == 0, string.Join("; ", failures));
    }

    [Fact]
    public void Highlight_replacements_pass_where_the_base_token_does_not()
    {
        // 09 §2.4: RedOnHighlight on OwnRow 4.85 (Red is 4.42); 09 §2.2: TextSecondary on Selected / OwnRow
        Assert.True(Contrast(C(LabWorkspace.RedOnHighlight), C(LabWorkspace.OwnRow)) >= 4.5);
        Assert.True(Contrast(C(LabWorkspace.RedOnHighlight), C(LabWorkspace.Selected)) >= 4.5);
        Assert.True(Contrast(C(LabTheme.Red), C(LabWorkspace.OwnRow)) < 4.5);
        Assert.True(Contrast(C(LabTheme.Muted), C(LabWorkspace.OwnRow)) < 4.5);
        Assert.True(Contrast(C(LabWorkspace.TextSecondary), C(LabWorkspace.OwnRow)) >= 4.5);
    }

    [Fact]
    public void Special_pairs_pass()
    {
        Assert.True(Contrast(C(LabTheme.PlayerCellText), C(LabTheme.Gold)) >= 4.5);        // 10.10
        Assert.True(Contrast(C(LabWorkspace.FlagGreenText), C(LabWorkspace.FlagGreenBg)) >= 4.5); // 9.42
        Assert.True(Contrast(C(LabTheme.BlueText), C(LabWorkspace.Selected)) >= 4.5);      // mode banner 6.92
        // Text on stint lanes (09 §2.6): Text on LaneFill 12.5, on LaneSelected 9.4; GoldText on PlayerRow 5.2
        Assert.True(Contrast(C(LabTheme.Text), C(LabWorkspace.LaneFill)) >= 4.5);
        Assert.True(Contrast(C(LabTheme.Text), C(LabWorkspace.LaneSelected)) >= 4.5);
        Assert.True(Contrast(C(LabTheme.GoldText), C(LabTheme.PlayerRow)) >= 4.5);
    }

    /// <summary>Sample of the 09 §11 table (two decimals): the formula here and the tokens agree with the doc's script.</summary>
    public static TheoryData<string, string, double> Table09 => new()
    {
        { "Text", "Canvas", 17.45 },
        { "Text", "OwnRow", 13.04 },
        { "TextSecondary", "Selected", 7.38 },
        { "TextSecondary", "OwnRow", 6.96 },
        { "Muted", "Row", 5.25 },
        { "Muted", "Hover", 4.75 },
        { "Muted", "Selected", 4.50 },
        { "Muted", "OwnRow", 4.24 },
        { "Dim", "Canvas", 2.94 },
        { "Gold", "Panel", 10.20 },
        { "Red", "OwnRow", 4.42 },
        { "RedOnHighlight", "OwnRow", 4.85 },
        { "Purple", "OwnRow", 4.78 },
        { "Warning", "Selected", 6.58 },
        { "Manual", "Tooltip", 10.88 },
        { "ManualText", "ManualBg", 13.61 },
    };

    private static Color Named(string name) => name switch
    {
        "Text" => C(LabTheme.Text),
        "Muted" => C(LabTheme.Muted),
        "Dim" => C(LabTheme.Dim),
        "Gold" => C(LabTheme.Gold),
        "Red" => C(LabTheme.Red),
        "Purple" => C(LabTheme.Purple),
        _ => C((SolidColorBrush)typeof(LabWorkspace).GetField(name)!.GetValue(null)!),
    };

    [Theory]
    [MemberData(nameof(Table09))]
    public void Contrast_matches_the_table_of_09(string text, string background, double expected)
    {
        Assert.InRange(Contrast(Named(text), Named(background)), expected - 0.006, expected + 0.006);
    }

    [Fact]
    public void Indicators_are_at_least_3_to_1()
    {
        // 09 §10–11: non-text indicators ≥ 3:1 on Panel, Row, Selected, OwnRow
        var indicators = new[] { LabWorkspace.SeriesOwn, LabWorkspace.SeriesA, LabWorkspace.SeriesB, LabTheme.Blue, LabWorkspace.SelectedEdge };
        var backgrounds = new[] { LabWorkspace.Panel, LabWorkspace.Row, LabWorkspace.Selected, LabWorkspace.OwnRow };
        foreach (var i in indicators)
            foreach (var bg in backgrounds)
                Assert.True(Contrast(C(i), C(bg)) >= 3.0, $"{i.Color} on {bg.Color}");
        Assert.InRange(Contrast(C(LabWorkspace.SelectedEdge), C(LabWorkspace.Selected)), 4.75 - 0.006, 4.75 + 0.006);
    }

    // ---------------- Density modes (10 §12, UX-07, UX-16, AC-UX-11) ----------------

    [Fact]
    public void Compact_is_the_density_of_the_mockups()
    {
        // 09 §4.3 and §5: row 24, table header 26, toolbar 36, window header 44, data 13, secondary 11.5,
        // labels 10.5, rail caption 10, explanations 12, cell padding 6, rail 56, rail button 52
        var s = LabWorkspace.Sizes(DensityMode.Compact);
        Assert.Equal(DensityMode.Compact, s.Mode);
        Assert.Equal(24, s.RowHeight);
        Assert.Equal(26, s.TableHeaderHeight);
        Assert.Equal(36, s.ToolbarHeight);
        Assert.Equal(44, s.WindowHeaderHeight);
        Assert.Equal(13, s.DataFontSize);
        Assert.Equal(11.5, s.SecondaryFontSize);
        Assert.Equal(10.5, s.LabelFontSize);
        Assert.Equal(10, s.CaptionFontSize);
        Assert.Equal(12, s.TextFontSize);
        Assert.Equal(6, s.CellPaddingX);
        Assert.Equal(56, s.RailWidth);
        Assert.Equal(52, s.RailButtonHeight);
    }

    [Theory]
    [InlineData(DensityMode.Compact)]
    [InlineData(DensityMode.Comfortable)]
    [InlineData(DensityMode.Large)]
    public void Every_density_keeps_the_UX07_minimums_at_100_percent(DensityMode mode)
    {
        // UX-07 (10 §8): data ≥ 12 px, secondary ≥ 11 px, labels ≥ 10 px
        var s = LabWorkspace.Sizes(mode);
        Assert.Equal(mode, s.Mode);
        Assert.True(s.DataFontSize >= 12, "data " + s.DataFontSize);
        Assert.True(s.SecondaryFontSize >= 11, "secondary " + s.SecondaryFontSize);
        Assert.True(s.LabelFontSize >= 10, "label " + s.LabelFontSize);
        Assert.True(s.CaptionFontSize >= 10, "caption " + s.CaptionFontSize);
        Assert.True(s.TextFontSize >= 12, "text " + s.TextFontSize);
        foreach (var (name, size, min) in s.FontSizes())
            Assert.True(size >= min, $"{mode} {name} {size} < {min}");
        // A row holds a data line
        Assert.True(s.RowHeight >= s.DataFontSize * 1.5, "row height " + s.RowHeight);
    }

    [Fact]
    public void Densities_grow_from_compact_to_large_and_default_is_comfortable()
    {
        var c = LabWorkspace.Sizes(DensityMode.Compact);
        var m = LabWorkspace.Sizes(DensityMode.Comfortable);
        var l = LabWorkspace.Sizes(DensityMode.Large);
        Func<LabWorkspaceSizes, double>[] props =
        [
            s => s.RowHeight, s => s.TableHeaderHeight, s => s.PanelHeaderHeight, s => s.DataFontSize,
            s => s.SecondaryFontSize, s => s.LabelFontSize, s => s.CaptionFontSize, s => s.TextFontSize,
            s => s.CellPaddingX, s => s.PanelPadding, s => s.RailWidth,
        ];
        foreach (var p in props)
        {
            Assert.True(p(c) < p(m), "compact < comfortable");
            Assert.True(p(m) < p(l), "comfortable < large");
        }
        // 04 §10: default Comfortable; an unknown value falls back to it
        Assert.Same(m, LabWorkspace.Sizes((DensityMode)0));
        Assert.Same(m, LabWorkspace.Sizes((DensityMode)99));
    }

    [Fact]
    public void Size_resource_keys_are_distinct()
    {
        var keys = typeof(LabWorkspace.SizeKeys).GetFields().Select(f => (string)f.GetValue(null)!).ToList();
        Assert.Equal(15, keys.Count);
        Assert.Equal(keys.Count, keys.Distinct().Count());
    }

    // ---------------- Icons (09 §8) ----------------

    [Fact]
    public void Icons_are_frozen_geometry_on_the_12px_grid()
    {
        Assert.Equal(21, LabWorkspaceIcons.All.Count);
        Assert.Equal(LabWorkspaceIcons.All.Count, LabWorkspaceIcons.All.Select(i => i.Name).Distinct().Count());
        foreach (var icon in LabWorkspaceIcons.All)
        {
            Assert.True(icon.Geometry.IsFrozen, icon.Name);
            var b = icon.Geometry.Bounds;
            Assert.False(b.IsEmpty, icon.Name);
            Assert.True(b.Left >= 0 && b.Top >= 0 && b.Right <= 12 && b.Bottom <= 12, $"{icon.Name} {b}");
            Assert.True(b.Width >= 4 && b.Height >= 4, $"{icon.Name} too small: {b}");
        }
        Assert.Equal(12, LabWorkspaceIcons.GridSize);
        Assert.Equal(1.5, LabWorkspaceIcons.StrokeThickness);
    }

    [Fact]
    public void Signs_with_meaning_are_icons_not_font_glyphs()
    {
        // 09 §8: ✎ ◆ ⚠ ✕ ✓ ★ ☆ ▸ ▾ ▲ ▼ and the rail icons are geometry
        var names = LabWorkspaceIcons.All.Select(i => i.Name).ToHashSet();
        foreach (var n in new[] { "Pencil", "Diamond", "Warning", "Cross", "Check", "StarFilled", "StarOutline",
                     "TriangleRight", "TriangleDown", "ArrowUp", "ArrowDown",
                     "Engineer", "Strategist", "PitWall", "Manager", "Timing", "Analysis", "Export", "Settings" })
            Assert.Contains(n, names);
        Assert.True(LabWorkspaceIcons.Diamond.Filled);
        Assert.False(LabWorkspaceIcons.StarOutline.Filled);
        Assert.True(LabWorkspaceIcons.StarFilled.Filled);
    }

    [Fact]
    public void Icon_element_has_the_requested_size() => Sta.Run(() =>
    {
        var e = LabWorkspaceIcons.Create(LabWorkspaceIcons.Pencil, LabWorkspace.Manual, 18);
        e.Measure(new Size(100, 100));
        Assert.Equal(18, e.DesiredSize.Width, 3);
        Assert.Equal(18, e.DesiredSize.Height, 3);
        var path = Assert.IsType<System.Windows.Shapes.Path>(e);
        Assert.Equal(1.5, path.StrokeThickness);
        Assert.Same(LabWorkspace.Manual, path.Stroke);

        var filled = (System.Windows.Shapes.Path)LabWorkspaceIcons.Create(LabWorkspaceIcons.Diamond, LabTheme.Purple);
        Assert.Same(LabTheme.Purple, filled.Fill);
        Assert.Null(filled.Stroke);
    });
}
