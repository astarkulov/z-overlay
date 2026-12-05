using System.Windows;
using System.Windows.Controls;
using ApexHUD.Controls;
using ApexHUD.Core.Settings;
using ApexHUD.Core.Telemetry;
using ApexHUD.Core.Theme;

namespace ApexHUD.Windows;

/// <summary>
/// Track map overlay. Shows only geometry learned from the player's own clean laps in live iRacing (stored per
/// track configuration); while none exists it says so instead of drawing a placeholder. Cars are placed by lap
/// fraction, so they are always on the right section even where the layout crosses itself.
/// </summary>
public sealed class TrackMapWindow : OverlayWindowBase
{
    private readonly Border _card;
    private readonly TextBlock _title, _quality;
    private readonly TrackMapCanvas _canvas;
    private object? _lastMap;

    public TrackMapWindow(AppSettings settings) : base("TrackMap", settings)
    {
        _card = new Border { Width = 250, BorderThickness = new Thickness(1), SnapsToDevicePixels = true, ClipToBounds = true };
        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var header = new Grid { Margin = new Thickness(10, 4, 10, 2) };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _title = new TextBlock { Text = "TRACK MAP", Foreground = LabTheme.Text, FontWeight = FontWeights.Bold, VerticalAlignment = VerticalAlignment.Center };
        _quality = new TextBlock { Foreground = LabTheme.Muted, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        header.Children.Add(_title);
        Grid.SetColumn(_quality, 1);
        header.Children.Add(_quality);
        root.Children.Add(header);

        _canvas = new TrackMapCanvas { Height = 220, MapPadding = 14 };
        Grid.SetRow(_canvas, 1);
        root.Children.Add(_canvas);

        _card.Child = root;
        AttachOverlayRoot(_card, "Track Map");
    }

    protected override void OnAppearanceUpdated()
    {
        if (_card == null) return;
        _card.Background = MakeBackdropBrush();
        _card.BorderBrush = MakeBorderBrush();
        _card.CornerRadius = GetCardRadius();
        var ui = GetUiFont();
        _title.FontFamily = ui; _title.FontSize = FontSz(13);
        _quality.FontFamily = ui; _quality.FontSize = FontSz(10);
        _canvas.StateFontFamily = ui;
        _canvas.StateFontSize = FontSz(11);
        _canvas.RotationDegrees = Settings.TrackMapRotation;
        _canvas.NorthUp = Settings.TrackMapNorthUp;
    }

    public void UpdateData(TelemetrySnapshot snap)
    {
        var map = snap.TrackMap;
        _canvas.Update(map, snap.TrackMapCars, snap.TrackMapStatus);
        if (!ReferenceEquals(map, _lastMap))
        {
            _lastMap = map;
            // How much the outline is backed by: laps averaged into it (measured, not a rating)
            _quality.Text = map == null ? "" : map.Quality.LapsUsed == 1 ? "1 LAP" : $"{map.Quality.LapsUsed} LAPS";
        }
    }
}
