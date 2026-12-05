using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using ApexHUD.Core.Telemetry;

namespace ApexHUD.Core.Theme;

/// <summary>
/// Design tokens + shared building blocks of the Z-Overlay "Lab" design (v2):
/// big bold Bahnschrift typography, dark charcoal rows separated by hairline gaps,
/// dark position cell, slanted class stripe, white iRating chip, split licence chip,
/// muted rows for cars in pits / on out-lap. Every widget takes colours from here.
/// See docs/design/redesign-mockup.html (variant A) for the reference mockup.
/// </summary>
public static class LabTheme
{
    // Surfaces (RGB only; alpha comes from Settings.BackgroundOpacity)
    public const byte PanelR = 0x14, PanelG = 0x14, PanelB = 0x17;     // card / header & footer bars
    public const byte RowR = 0x1D, RowG = 0x1D, RowB = 0x21;           // row
    public const byte Row2R = 0x20, Row2G = 0x20, Row2B = 0x25;        // alternate row
    public const byte LineR = 0x0A, LineG = 0x0A, LineB = 0x0B;        // 2px gaps between rows
    public static readonly SolidColorBrush Cell = B("#FF0F0F11");      // position cell
    public static readonly SolidColorBrush CardEdge = B("#80000000");

    // Text
    public static readonly SolidColorBrush Text = B("#F4F4F5");
    public static readonly SolidColorBrush Muted = B("#8B8B93");
    public static readonly SolidColorBrush Dim = B("#5D5D66");
    public const string MutedHex = "#8B8B93";

    // Accents
    public static readonly SolidColorBrush Gold = B("#F0B90B");
    public static readonly SolidColorBrush GoldText = B("#F3E3A8");
    public static readonly SolidColorBrush PlayerRow = B("#FF6E5A17");
    public static readonly SolidColorBrush PlayerCellText = B("#1B1500");
    public static readonly SolidColorBrush Green = B("#3DDC84");
    public static readonly SolidColorBrush Red = B("#FF4D5E");
    public static readonly SolidColorBrush Purple = B("#C86BFF");
    public static readonly SolidColorBrush Blue = B("#2F7BFF");
    public static readonly SolidColorBrush BlueText = B("#7FB0FF");
    public static readonly SolidColorBrush AheadLap = B("#FF8A95");   // car a lap (or more) ahead of you
    public static readonly SolidColorBrush BehindLap = B("#7FB0FF");  // car you have lapped

    // Chips
    public static readonly SolidColorBrush IrChipBg = B("#ECECEF");
    public static readonly SolidColorBrush IrChipText = B("#111114");
    public static readonly SolidColorBrush IrChipUp = B("#119B4F");
    public static readonly SolidColorBrush IrChipDown = B("#D4283B");
    public static readonly SolidColorBrush LicSrBg = B("#24304A");
    public static readonly SolidColorBrush LicSrText = B("#DBE6FF");

    public const double FadedOpacity = 0.45;
    public const double StripeSkew = -18;

    public static SolidColorBrush Rgb(byte r, byte g, byte b, double alpha)
    {
        var br = new SolidColorBrush(Color.FromArgb((byte)System.Math.Round(System.Math.Clamp(alpha, 0, 1) * 255), r, g, b));
        br.Freeze();
        return br;
    }

    public static SolidColorBrush Brush(string hex) => FormatHelpers.GetFrozenBrush(hex);

    /// <summary>Slanted class-colour stripe (RaceLab-style parallelogram).</summary>
    public static Border MakeClassStripe(double height = 15)
        => new()
        {
            Width = 5,
            Height = height,
            CornerRadius = new CornerRadius(1),
            Margin = new Thickness(6, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center,
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = new SkewTransform(StripeSkew, 0)
        };

    /// <summary>Dark full-height position cell.</summary>
    public static (Border Cell, TextBlock Text) MakePosCell(double width = 28)
    {
        var tb = new TextBlock
        {
            FontWeight = FontWeights.Bold,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var cell = new Border { Width = width, Background = Cell, Child = tb };
        return (cell, tb);
    }

    /// <summary>White iRating chip: "3.9k" + optional coloured ±iR projection.</summary>
    public static (Border Chip, TextBlock Ir, TextBlock Delta) MakeIrChip()
    {
        var ir = new TextBlock { FontWeight = FontWeights.Bold, Foreground = IrChipText, VerticalAlignment = VerticalAlignment.Center };
        var delta = new TextBlock { FontWeight = FontWeights.Bold, Margin = new Thickness(4, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        var sp = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        sp.Children.Add(ir);
        sp.Children.Add(delta);
        var chip = new Border
        {
            Background = IrChipBg,
            CornerRadius = new CornerRadius(3),
            Padding = new Thickness(5, 0, 5, 0),
            Margin = new Thickness(5, 3, 0, 3),
            MinWidth = 44,
            Child = sp
        };
        return (chip, ir, delta);
    }

    /// <summary>Split licence chip: [ 3.8 | A ] (safety rating on navy, letter on licence colour).</summary>
    public static (Border Chip, TextBlock Sr, Border LetterBox, TextBlock Letter) MakeLicenseChip()
    {
        var sr = new TextBlock { FontWeight = FontWeights.Bold, Foreground = LicSrText, VerticalAlignment = VerticalAlignment.Center };
        var srBox = new Border { Background = LicSrBg, Padding = new Thickness(4, 0, 4, 0), Child = sr };
        var letter = new TextBlock { FontWeight = FontWeights.Bold, Foreground = Text, VerticalAlignment = VerticalAlignment.Center };
        var letterBox = new Border { Padding = new Thickness(4, 0, 4, 0), Child = letter };
        var sp = new StackPanel { Orientation = Orientation.Horizontal };
        sp.Children.Add(srBox);
        sp.Children.Add(letterBox);
        var chip = new Border
        {
            CornerRadius = new CornerRadius(3),
            Margin = new Thickness(5, 3, 0, 3),
            ClipToBounds = true,
            Child = sp
        };
        return (chip, sr, letterBox, letter);
    }

    /// <summary>Outlined status tag (PIT gold / OUT blue / OFF red).</summary>
    public static (Border Tag, TextBlock Text) MakeStatusTag()
    {
        var tb = new TextBlock { FontWeight = FontWeights.Bold, VerticalAlignment = VerticalAlignment.Center };
        var tag = new Border
        {
            BorderThickness = new Thickness(1.5),
            CornerRadius = new CornerRadius(3),
            Padding = new Thickness(4, 0, 4, 0),
            Margin = new Thickness(6, 3, 0, 3),
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
            Child = tb
        };
        return (tag, tb);
    }

    public static void SetStatus(Border tag, TextBlock text, string? kind)
    {
        switch (kind)
        {
            case "PIT":
                tag.BorderBrush = Gold; text.Foreground = Gold; text.Text = "PIT"; tag.Visibility = Visibility.Visible; break;
            case "OUT":
                tag.BorderBrush = Blue; text.Foreground = BlueText; text.Text = "OUT"; tag.Visibility = Visibility.Visible; break;
            case "OFF":
                tag.BorderBrush = Red; text.Foreground = Red; text.Text = "OFF"; tag.Visibility = Visibility.Visible; break;
            default:
                tag.Visibility = Visibility.Collapsed; break;
        }
    }

    /// <summary>"A 3.8" → ("A", "3.8").</summary>
    public static (string Letter, string Sr) SplitLicense(string lic)
    {
        if (string.IsNullOrWhiteSpace(lic)) return ("-", "--"); // unknown: never invent a licence class
        var parts = lic.Trim().Split(' ', 2, System.StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 2 ? (parts[0], parts[1]) : (parts[0], "");
    }

    /// <summary>Caption label used in header/footer bars ("SOF", "LAP"...).</summary>
    public static TextBlock MakeCaption(string text)
        => new()
        {
            Text = text,
            Foreground = Muted,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 4, 0)
        };

    private static SolidColorBrush B(string hex) => FormatHelpers.GetFrozenBrush(hex);

    /// <summary>Short uppercase label for a connection state (overlay headers, empty states).</summary>
    public static string StateLabel(ConnectionState s) => s switch
    {
        ConnectionState.Disconnected => "NO SIM",
        ConnectionState.WaitingForTelemetry => "WAITING",
        ConnectionState.Reconnecting => "RECONNECTING",
        ConnectionState.InSession => "IN SESSION",
        ConnectionState.InGarage => "GARAGE",
        ConnectionState.InPits => "PITS",
        ConnectionState.OnTrack => "ON TRACK",
        ConnectionState.Spectating => "SPECTATING",
        ConnectionState.Replay => "REPLAY",
        ConnectionState.ProcessingError => "DATA ERROR",
        _ => "--"
    };

    /// <summary>Mode badge for non-live data. Empty for live iRacing.</summary>
    /// <summary>
    /// Source badge. Live driving shows no badge (no clutter); everything that is not the live present says so:
    /// DEMO, SIMULATION, FILE PLAYBACK (an ApexHUD recording), IRACING REPLAY (the sim's own replay) and STALE.
    /// </summary>
    public static string ModeLabel(TelemetrySnapshot s) => s.Source switch
    {
        Telemetry.Sdk.DataSourceKind.Simulation => "SIMULATION",
        Telemetry.Sdk.DataSourceKind.Playback => "FILE PLAYBACK",
        Telemetry.Sdk.DataSourceKind.Demo => "DEMO",
        _ when s.IsDemo => "DEMO",
        _ when s.Freshness == DataFreshness.Stale => "STALE",
        _ when s.State == ConnectionState.Replay => "IRACING REPLAY",
        _ => ""
    };

    /// <summary>The corner badge of every overlay: <see cref="ModeLabel"/>, plus whether a file playback is paused or
    /// at its end (the widgets then show a held moment, not moving data).</summary>
    public static string ModeBadge(TelemetrySnapshot s)
    {
        string label = ModeLabel(s);
        if (s.Source != Telemetry.Sdk.DataSourceKind.Playback || s.Playback == null) return label;
        if (s.Playback.Seeking) return label + " · SEEK";
        if (s.Playback.Ended) return label + " · END";
        return s.Playback.Paused ? label + " · PAUSED" : label;
    }

    /// <summary>Human sentence for an overlay empty state.</summary>
    public static string EmptyStateText(TelemetrySnapshot s) => s.State switch
    {
        ConnectionState.Disconnected => "Waiting for iRacing...",
        ConnectionState.WaitingForTelemetry => "iRacing found — waiting for telemetry...",
        ConnectionState.Reconnecting => "Telemetry stopped — reconnecting...",
        ConnectionState.ProcessingError => "Telemetry could not be processed (see log)",
        ConnectionState.Spectating => "No car in focus",
        _ => "No cars on track"
    };
}
