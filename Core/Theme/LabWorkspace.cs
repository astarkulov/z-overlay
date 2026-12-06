using System.Windows.Media;
using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.Telemetry;

namespace ApexHUD.Core.Theme;

/// <summary>
/// Tokens of the Race Control analytics workspace (docs/race-control/09 §2, D-27). One theme: this continues
/// <see cref="LabTheme"/>, which is not changed. Repeated values point to <see cref="LabTheme"/> instead of copying.
/// Brushes are frozen, so they can be used from any thread (10 §11.5, PERF-04 fallback).
/// Size tokens come per density mode (10 §12, amendment E): <see cref="Sizes(DensityMode)"/>.
/// </summary>
public static class LabWorkspace
{
    // Surfaces and lines (the window is opaque: Settings.BackgroundOpacity does not apply, 09 §2.1)
    public static readonly SolidColorBrush Canvas        = B("#0E0F11");
    public static readonly SolidColorBrush Panel         = B("#141417"); // = LabTheme.Panel*
    public static readonly SolidColorBrush PanelHeader   = B("#1A1B1F");
    public static readonly SolidColorBrush Row           = B("#17181B");
    public static readonly SolidColorBrush RowAlt        = B("#1A1B1F");
    public static readonly SolidColorBrush Hover         = B("#202127");
    public static readonly SolidColorBrush Selected      = B("#1B2638");
    public static readonly SolidColorBrush SelectedEdge  = B("#4C8DFF");
    public static readonly SolidColorBrush OwnRow        = B("#33290F");
    public static readonly SolidColorBrush Line          = B("#24252B");
    public static readonly SolidColorBrush LineStrong    = B("#2E2F36");
    public static readonly SolidColorBrush Grid          = B("#222329");
    public static readonly SolidColorBrush Tooltip       = B("#0B0B0D");
    public static readonly SolidColorBrush TooltipBorder = B("#3A3B42");

    // Text (Text, Muted, Dim, Gold, GoldText come from LabTheme, 09 §2.2)
    public static readonly SolidColorBrush TextSecondary  = B("#B4B4BC");
    /// <summary>Red text on <see cref="OwnRow"/> / <see cref="Selected"/>: LabTheme.Red there is 4.42:1 (09 §2.4).</summary>
    public static readonly SolidColorBrush RedOnHighlight = B("#FF5F6D");

    // Semantics (Green, Red, Purple, Blue, BlueText come from LabTheme, 09 §2.4)
    public static readonly SolidColorBrush Warning       = B("#FF8C42");
    public static readonly SolidColorBrush Manual        = B("#22D3EE");
    public static readonly SolidColorBrush ManualBg      = B("#0F2226");
    public static readonly SolidColorBrush ManualLine    = B("#23474F");
    public static readonly SolidColorBrush ManualText    = B("#BDF3FB");
    public static readonly SolidColorBrush FlagYellow    = B("#FFDA59");
    public static readonly SolidColorBrush FlagGreenBg   = B("#12301F");
    public static readonly SolidColorBrush FlagGreenLine = B("#1F5A38");
    public static readonly SolidColorBrush FlagGreenText = B("#7BE7A8");

    // Charts (09 §2.6)
    public static readonly SolidColorBrush SeriesOwn     = LabTheme.Gold;
    public static readonly SolidColorBrush SeriesA       = B("#4C8DFF");
    public static readonly SolidColorBrush SeriesB       = B("#E24D8B");
    public static readonly SolidColorBrush SeriesContext = LabTheme.Dim;
    public static readonly SolidColorBrush NightBand     = B("#0D7FB0FF"); // ARGB, alpha 0.05
    public static readonly SolidColorBrush ClassBand     = B("#298B8B93"); // 0.16
    public static readonly SolidColorBrush FcyHatch      = B("#52FFDA59"); // 0.32, hatch 45°
    public static readonly SolidColorBrush GapHatch      = B("#FFFF8C42"); // hatch 135°
    public static readonly SolidColorBrush ForecastHatch = B("#59F4F4F5"); // 0.35
    public static readonly SolidColorBrush FutureShade   = B("#800E0F11"); // 0.5
    public static readonly SolidColorBrush LaneFill      = B("#2C2D33");
    public static readonly SolidColorBrush LaneStroke    = B("#3A3B42");
    public static readonly SolidColorBrush LaneSelected  = B("#24406E");
    public static readonly SolidColorBrush LaneOwnBg     = B("#241E0C"); // own lane background; own stint fill is LabTheme.PlayerRow

    // Sizes (DIP) of the mock-ups = DensityMode.Compact (09 §2.7, §5). Per-mode values: Sizes(mode).
    public const double RowHeight = 24, HeaderHeight = 26, ToolbarHeight = 36, WindowHeaderHeight = 44;
    public const double StatusBarWidth = 3, SelectedEdgeWidth = 2, PanelGap = 2, MaxCornerRadius = 4;
    public const int MaxCompareSeries = 3;

    /// <summary>Font family chain (09 §4.1): Bahnschrift, then Segoe UI for ≈ ≥ ○ ●, then Segoe UI Symbol.</summary>
    public const string FontFamilyChain = "Bahnschrift, Segoe UI, Segoe UI Symbol";

    /// <summary>UX-07 / AC-UX-04 minimums in effective pixels (10 §8): data, secondary data, labels.</summary>
    public const double MinDataFontSize = 12, MinSecondaryFontSize = 11, MinLabelFontSize = 10;

    public static readonly LabWorkspaceSizes CompactSizes = new(
        Mode: DensityMode.Compact,
        RowHeight: 24, TableHeaderHeight: 26, ToolbarHeight: 36, WindowHeaderHeight: 44, PanelHeaderHeight: 28,
        DataFontSize: 13, SecondaryFontSize: 11.5, LabelFontSize: 10.5, CaptionFontSize: 10, TextFontSize: 12,
        CellPaddingX: 6, PanelPadding: 10, RailWidth: 56, RailButtonHeight: 52, IconSize: 18);

    public static readonly LabWorkspaceSizes ComfortableSizes = new(
        Mode: DensityMode.Comfortable,
        RowHeight: 28, TableHeaderHeight: 30, ToolbarHeight: 40, WindowHeaderHeight: 48, PanelHeaderHeight: 30,
        DataFontSize: 14, SecondaryFontSize: 12.5, LabelFontSize: 11, CaptionFontSize: 10.5, TextFontSize: 13,
        CellPaddingX: 8, PanelPadding: 12, RailWidth: 60, RailButtonHeight: 56, IconSize: 20);

    public static readonly LabWorkspaceSizes LargeSizes = new(
        Mode: DensityMode.Large,
        RowHeight: 34, TableHeaderHeight: 36, ToolbarHeight: 44, WindowHeaderHeight: 54, PanelHeaderHeight: 34,
        DataFontSize: 16, SecondaryFontSize: 14, LabelFontSize: 12.5, CaptionFontSize: 11.5, TextFontSize: 15,
        CellPaddingX: 10, PanelPadding: 14, RailWidth: 68, RailButtonHeight: 62, IconSize: 22);

    /// <summary>Size token set of a density mode (10 §12). Unknown values fall back to the default, Comfortable (04 §10).</summary>
    public static LabWorkspaceSizes Sizes(DensityMode mode) => mode switch
    {
        DensityMode.Compact => CompactSizes,
        DensityMode.Large => LargeSizes,
        _ => ComfortableSizes,
    };

    /// <summary>
    /// Keys of the size tokens in the Race Control window resources. The window writes the values of the current
    /// density; views read them with <c>{DynamicResource}</c> / <c>SetResourceReference</c>, so a density change
    /// re-lays out without rebuilding the views.
    /// </summary>
    public static class SizeKeys
    {
        public const string RowHeight = "rc.RowHeight";
        public const string TableHeaderHeight = "rc.TableHeaderHeight";
        public const string ToolbarHeight = "rc.ToolbarHeight";
        public const string WindowHeaderHeight = "rc.WindowHeaderHeight";
        public const string PanelHeaderHeight = "rc.PanelHeaderHeight";
        public const string DataFontSize = "rc.DataFontSize";
        public const string SecondaryFontSize = "rc.SecondaryFontSize";
        public const string LabelFontSize = "rc.LabelFontSize";
        public const string CaptionFontSize = "rc.CaptionFontSize";
        public const string TextFontSize = "rc.TextFontSize";
        public const string CellPaddingX = "rc.CellPaddingX";
        public const string PanelPadding = "rc.PanelPadding";
        public const string RailWidth = "rc.RailWidth";
        public const string RailButtonHeight = "rc.RailButtonHeight";
        public const string IconSize = "rc.IconSize";
    }

    private static SolidColorBrush B(string hex) => FormatHelpers.GetFrozenBrush(hex);
}

/// <summary>
/// One density mode's size tokens in DIP (10 §12): row height, font sizes, paddings. <c>Compact</c> is the density of the
/// mock-ups (09 §4.3, §5). Every mode keeps the UX-07 minimums at 100 % scale: data ≥ 12, secondary ≥ 11, labels ≥ 10.
/// The effective pixel size is the token times the window UI scale (LayoutTransform, 10 §12).
/// Font roles: <c>DataFontSize</c> — value in a table cell or card (09 §4.3: 13 px in the mock-ups);
/// <c>SecondaryFontSize</c> — range, unit (11.5 px); <c>LabelFontSize</c> — column header, field label, panel title
/// (10.5 px); <c>CaptionFontSize</c> — smallest caption: rail icon caption, key hint (10 §2.1: 10 px);
/// <c>TextFontSize</c> — explanations and event feed (12 px).
/// </summary>
public sealed record LabWorkspaceSizes(
    DensityMode Mode,
    double RowHeight,
    double TableHeaderHeight,
    double ToolbarHeight,
    double WindowHeaderHeight,
    double PanelHeaderHeight,
    double DataFontSize,
    double SecondaryFontSize,
    double LabelFontSize,
    double CaptionFontSize,
    double TextFontSize,
    double CellPaddingX,
    double PanelPadding,
    double RailWidth,
    double RailButtonHeight,
    double IconSize)
{
    /// <summary>All font size tokens with their UX-07 class, for checks (UX-07, UX-16).</summary>
    public IEnumerable<(string Name, double Size, double Minimum)> FontSizes()
    {
        yield return (nameof(DataFontSize), DataFontSize, LabWorkspace.MinDataFontSize);
        yield return (nameof(SecondaryFontSize), SecondaryFontSize, LabWorkspace.MinSecondaryFontSize);
        yield return (nameof(LabelFontSize), LabelFontSize, LabWorkspace.MinLabelFontSize);
        yield return (nameof(CaptionFontSize), CaptionFontSize, LabWorkspace.MinLabelFontSize);
        yield return (nameof(TextFontSize), TextFontSize, LabWorkspace.MinDataFontSize);
    }
}
