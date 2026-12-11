using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using ApexHUD.Core.Settings;
using ApexHUD.Core.Telemetry;
using ApexHUD.Core.Theme;

namespace ApexHUD.Windows;

/// <summary>
/// Small card: how long the steering force feedback was clipped on the last complete lap, in seconds and as a share
/// of the lap, coloured green (none), yellow (some) or red (a lot) — thresholds in <see cref="FfbClipTracker"/>.
/// The lap in progress is shown below. Without an FFB channel the card says so instead of showing zero.
/// </summary>
public sealed class FfbClipWindow : OverlayWindowBase
{
    private readonly Border _card, _stripe;
    private readonly TextBlock _title, _caption, _value, _pct, _current;

    public FfbClipWindow(AppSettings settings) : base("FfbClip", settings)
    {
        _card = new Border { Width = 176, BorderThickness = new Thickness(1), SnapsToDevicePixels = true, ClipToBounds = true };
        var root = new Grid();
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        _stripe = new Border { Width = 4, Background = LabTheme.Dim };
        root.Children.Add(_stripe);

        var body = new StackPanel { Margin = new Thickness(9, 4, 10, 6) };
        Grid.SetColumn(body, 1);
        root.Children.Add(body);

        var header = new Grid();
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _title = new TextBlock { Text = "FFB CLIP", Foreground = LabTheme.Text, FontWeight = FontWeights.Bold, VerticalAlignment = VerticalAlignment.Center };
        _caption = new TextBlock { Text = "LAST LAP", Foreground = LabTheme.Muted, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        header.Children.Add(_title);
        Grid.SetColumn(_caption, 1);
        header.Children.Add(_caption);
        body.Children.Add(header);

        var main = new Grid { Margin = new Thickness(0, 1, 0, 0) };
        main.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        main.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _value = new TextBlock { Text = "—", Foreground = LabTheme.Muted, FontWeight = FontWeights.Bold, VerticalAlignment = VerticalAlignment.Bottom };
        _pct = new TextBlock { Foreground = LabTheme.Muted, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 0, 3) };
        main.Children.Add(_value);
        Grid.SetColumn(_pct, 1);
        main.Children.Add(_pct);
        body.Children.Add(main);

        _current = new TextBlock { Foreground = LabTheme.Muted, FontWeight = FontWeights.SemiBold };
        body.Children.Add(_current);

        _card.Child = root;
        AttachOverlayRoot(_card, "FFB Clip");
    }

    protected override void OnAppearanceUpdated()
    {
        if (_card == null) return;
        _card.Background = MakeBackdropBrush();
        _card.BorderBrush = MakeBorderBrush();
        _card.CornerRadius = GetCardRadius();
        var ui = GetUiFont();
        var mono = GetMonoFont();
        _title.FontFamily = ui; _title.FontSize = FontSz(12);
        _caption.FontFamily = ui; _caption.FontSize = FontSz(9.5);
        _value.FontFamily = mono; _value.FontSize = FontSz(24);
        _pct.FontFamily = mono; _pct.FontSize = FontSz(13);
        _current.FontFamily = ui; _current.FontSize = FontSz(10);
    }

    /// <summary>Colour of a level: green none, yellow some, red a lot.</summary>
    public static SolidColorBrush BrushOf(FfbClipLevel level) => level switch
    {
        FfbClipLevel.High => LabTheme.Red,
        FfbClipLevel.Some => LabTheme.Gold,
        _ => LabTheme.Green,
    };

    public void UpdateData(TelemetrySnapshot snap)
    {
        var c = snap.FfbClip;
        if (!c.HasData && !c.HasLastLap)
        {
            Set(_value, "—", LabTheme.Muted);
            Set(_pct, "", LabTheme.Muted);
            Set(_current, "NO FFB DATA", LabTheme.Muted);
            _stripe.Background = LabTheme.Dim;
            return;
        }

        if (c.HasLastLap)
        {
            var brush = BrushOf(c.LastLapLevel);
            Set(_value, Seconds(c.LastLapClipSeconds), brush);
            Set(_pct, Percent(c.LastLapClipPct), brush);
            _stripe.Background = brush;
        }
        else
        {
            Set(_value, "—", LabTheme.Muted);
            Set(_pct, "", LabTheme.Muted);
            _stripe.Background = LabTheme.Dim;
        }

        if (c.CurrentLapSeconds > 0)
            Set(_current, $"THIS LAP {Seconds(c.CurrentLapClipSeconds)} · {Percent(c.CurrentLapClipPct)}", BrushOf(c.CurrentLapLevel));
        else
            Set(_current, c.HasLastLap ? "THIS LAP —" : "WAITING FOR A FULL LAP", LabTheme.Muted);
    }

    private static string Seconds(double s) => s.ToString("0.0", CultureInfo.InvariantCulture) + " s";
    private static string Percent(double p) => p.ToString("0.0", CultureInfo.InvariantCulture) + "%";

    private static void Set(TextBlock tb, string text, Brush fg)
    {
        if (tb.Text != text) tb.Text = text;
        if (!ReferenceEquals(tb.Foreground, fg)) tb.Foreground = fg;
    }
}
