using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using ApexHUD.Controls;
using ApexHUD.Core.Settings;
using ApexHUD.Core.Telemetry;
using ApexHUD.Core.Theme;

namespace ApexHUD.Windows;

/// <summary>
/// Minimal proximity radar. The callout under it says where its information comes from: a solid red badge is the
/// iRacing spotter (measured); an outlined badge with "≈" is an estimate from the change in along-track distance;
/// REAR / AHEAD give the along-track distance to the nearest car in the same lane. Auto-hides when clear.
/// </summary>
public sealed class RadarWindow : OverlayWindowBase
{
    private readonly RadarCanvas _radar;
    private readonly Border _calloutBadge;
    private readonly TextBlock _calloutText;

    private static readonly SolidColorBrush SlateBg = FormatHelpers.GetFrozenBrush("#E01E2026");
    private static readonly SolidColorBrush GoldBg = FormatHelpers.GetFrozenBrush("#FFF0B90B");
    private static readonly SolidColorBrush RedBg = FormatHelpers.GetFrozenBrush("#EBDC2626");
    private static readonly SolidColorBrush DarkText = FormatHelpers.GetFrozenBrush("#FF111318");
    private static readonly SolidColorBrush WhiteText = FormatHelpers.GetFrozenBrush("#FFF8FAFC");
    private static readonly SolidColorBrush EstimateBg = FormatHelpers.GetFrozenBrush("#D0111318");

    public RadarWindow(AppSettings settings) : base("Radar", settings)
    {
        var host = new Grid
        {
            Width = 192,
            Height = 166,
            Background = Brushes.Transparent
        };

        _radar = new RadarCanvas
        {
            Width = 192,
            Height = 144,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top
        };
        host.Children.Add(_radar);

        _calloutText = new TextBlock
        {
            Text = "CLEAR",
            FontSize = 10,
            FontWeight = FontWeights.ExtraBold,
            Foreground = DarkText
        };
        _calloutBadge = new Border
        {
            Background = GoldBg,
            CornerRadius = new CornerRadius(3),
            Padding = new Thickness(7, 1, 7, 1),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Visibility = Visibility.Collapsed,
            Effect = HudTextShadow,
            Child = _calloutText
        };
        host.Children.Add(_calloutBadge);

        AttachOverlayRoot(host, "Radar");
    }

    protected override void OnAppearanceUpdated()
    {
        _radar?.SetBackdropOpacity(Settings.BackgroundOpacity);
        if (_calloutText != null) _calloutText.FontFamily = GetMonoFont();
    }

    public void UpdateData(TelemetrySnapshot snap)
    {
        var r = snap.Radar;
        _radar.UpdateRadar(r);

        switch (r.Proximity)
        {
            case CarProximityState.CarLeft:
                SetCallout("CAR LEFT", RedBg, WhiteText);
                break;
            case CarProximityState.CarRight:
                SetCallout("CAR RIGHT", RedBg, WhiteText);
                break;
            case CarProximityState.CarLeftRight:
                SetCallout("3 WIDE", RedBg, WhiteText);
                break;
            case CarProximityState.TwoCarsLeft:
                SetCallout("2 LEFT", RedBg, WhiteText);
                break;
            case CarProximityState.TwoCarsRight:
                SetCallout("2 RIGHT", RedBg, WhiteText);
                break;
            default:
                if (r.Approach == RadarApproachKind.FastCarBehind)
                    SetCallout($"FAST CAR BEHIND ≈{r.ApproachSeconds:0.0}s", EstimateBg, LabTheme.Gold, estimate: true);
                else if (r.Approach == RadarApproachKind.SlowCarAhead)
                    SetCallout($"SLOW CAR AHEAD ≈{r.ApproachSeconds:0.0}s", EstimateBg, LabTheme.Gold, estimate: true);
                else if (r.NearestBehindMeters < 12f)
                    SetCallout($"REAR {r.NearestBehindMeters:0.0}m", GoldBg, DarkText);
                else if (r.NearestAheadMeters < 10f)
                    SetCallout($"AHEAD {r.NearestAheadMeters:0.0}m", SlateBg, WhiteText);
                else
                    _calloutBadge.Visibility = Visibility.Collapsed;
                break;
        }

        var layout = Settings.GetWidget(WidgetKey);
        if (!IsEditMode && Settings.RadarAutoHideWhenClear && !r.HasActiveThreat)
            Opacity = 0.0;
        else
            Opacity = layout.Opacity;
    }

    private void SetCallout(string text, Brush bg, Brush fg, bool estimate = false)
    {
        _calloutText.Text = text;
        _calloutText.Foreground = fg;
        _calloutBadge.Background = bg;
        // Estimates are outlined, never a solid block like a spotter call
        _calloutBadge.BorderBrush = estimate ? fg : null;
        _calloutBadge.BorderThickness = estimate ? new Thickness(1) : new Thickness(0);
        _calloutBadge.Visibility = Visibility.Visible;
    }
}
