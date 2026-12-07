using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using ApexHUD.Core.Telemetry.TrackMap;
using ApexHUD.Core.Theme;
using ApexHUD.Windows.RaceControl.Controls.Charts;
using ApexHUD.Windows.RaceControl.Shell;

namespace ApexHUD.Windows.RaceControl.Views.TrackMap;

/// <summary>
/// S-09 Track Map (10 §3, 01 §3.2): a new Race Control control over the phase 2 map engine. The outline comes from
/// <see cref="TrackMapStore"/> through <see cref="RaceTrackMapViewModel"/>, positions from
/// <see cref="TrackMapProjector"/> (best fit, never mirrored); <c>TrackMapWindow</c> (an overlay) is not used and the
/// map is never learned here. We are <c>Gold</c>, the selected team <c>SeriesA</c>, ★ have a ring; a click on a car
/// selects its team (12 px hit zone, 09 §7). Two layers: the outline (on map or size change) and the cars (every
/// frame, 4 Hz). Geometries, brushes and pens are frozen. Frames come only while loaded (11 §3.4).
/// </summary>
public sealed class RaceTrackMapView : FrameworkElement
{
    public const double Padding = 18;
    public const double CarRadius = 4.5;
    public const double HighlightRadius = 6;
    public const double HitRadius = 12;

    private static readonly Pen OutlinePen = Frozen(new Pen(LabWorkspace.LineStrong, 6) { LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round });
    private static readonly Pen OutlineInnerPen = Frozen(new Pen(LabWorkspace.Grid, 2) { LineJoin = PenLineJoin.Round });
    private static readonly Pen StartFinishPen = Frozen(new Pen(LabTheme.Text, 2));
    private static readonly Pen WatchRing = Frozen(new Pen(LabTheme.Text, 1.5));
    private static readonly Pen OwnRing = Frozen(new Pen(LabTheme.Gold, 2));
    private static readonly Pen SelectedRing = Frozen(new Pen(LabWorkspace.SeriesA, 2));
    private static readonly Brush OtherFill = LabWorkspace.SeriesContext;
    private static readonly Brush PitFill = LabWorkspace.TextSecondary;

    private readonly ShellViewModel? _shell;
    private readonly ChartWorkspace _charts;
    private readonly VisualCollection _visuals;
    private readonly DrawingVisual _outline = new(), _cars = new();
    private readonly TrackMapProjector _projector = new();
    private StreamGeometry? _outlineGeometry;
    private bool _attached;

    public RaceTrackMapView(ShellViewModel? shell, ChartWorkspace charts, RaceTrackMapViewModel viewModel)
    {
        _shell = shell;
        _charts = charts;
        ViewModel = viewModel;
        _visuals = new VisualCollection(this) { _outline, _cars };
        ClipToBounds = true;
        Focusable = false;
        ViewModel.MapChanged += (_, _) => { RebuildOutline(); DrawCars(); };
        ViewModel.CarsChanged += (_, _) => DrawCars();
        Loaded += (_, _) => Attach();
        Unloaded += (_, _) => Detach();
    }

    public RaceTrackMapViewModel ViewModel { get; }

    public TrackMapProjector Projector => _projector;

    /// <summary>Screen position of each car of the last drawing (for hit tests and checks).</summary>
    public IReadOnlyList<(MapCar Car, Point At)> DrawnCars { get; private set; } = Array.Empty<(MapCar, Point)>();

    /// <summary>Drawing of a layer: 0 — outline and state text, 1 — cars.</summary>
    public DrawingGroup LayerDrawing(int layer) => VisualTreeHelper.GetDrawing(layer == 0 ? _outline : _cars);

    /// <summary>Takes the shell frame now.</summary>
    public void ApplyFrame()
    {
        if (_shell != null) ViewModel.ApplyFrame(_shell.Frame);
    }

    /// <summary>Redraws both layers at the current size (tests, first layout).</summary>
    public void RenderNow()
    {
        RebuildOutline();
        DrawCars();
    }

    protected override int VisualChildrenCount => _visuals.Count;

    protected override Visual GetVisualChild(int index) => _visuals[index];

    protected override Size MeasureOverride(Size availableSize) => new(
        double.IsInfinity(availableSize.Width) ? 320 : availableSize.Width,
        double.IsInfinity(availableSize.Height) ? 240 : availableSize.Height);

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        RenderNow();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (CarAt(e.GetPosition(this)) is { EntryId: >= 0 } car)
        {
            _charts.Selection.Select(car.EntryId);
            e.Handled = true;
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var car = CarAt(e.GetPosition(this));
        _charts.Selection.Hover(car is { EntryId: >= 0 } c ? c.EntryId : null);
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        _charts.Selection.Hover(null);
    }

    /// <summary>The topmost car within <see cref="HitRadius"/> of <paramref name="p"/>, or null.</summary>
    public MapCar? CarAt(Point p)
    {
        for (int i = DrawnCars.Count - 1; i >= 0; i--)
        {
            var (car, at) = DrawnCars[i];
            if ((at - p).Length <= HitRadius) return car;
        }
        return null;
    }

    private void Attach()
    {
        if (_attached || _shell == null) return;
        _attached = true;
        _shell.FrameApplied += OnFrame;
        _charts.Selection.SelectionChanged += OnSelection;
        ApplyFrame();
    }

    private void Detach()
    {
        if (!_attached || _shell == null) return;
        _attached = false;
        _shell.FrameApplied -= OnFrame;
        _charts.Selection.SelectionChanged -= OnSelection;
    }

    private void OnFrame(object? sender, EventArgs e) => ApplyFrame();

    private void OnSelection(object? sender, EventArgs e) => ApplyFrame();

    private double FontSize => _shell?.Sizes.LabelFontSize ?? LabWorkspace.CompactSizes.LabelFontSize;

    private void RebuildOutline()
    {
        _projector.Update(ViewModel.Map, ActualWidth, ActualHeight, 0, false, Padding);
        _outlineGeometry = null;
        using var dc = _outline.RenderOpen();
        double ppd = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        if (!_projector.IsReady)
        {
            string text = ViewModel.State == MapState.Ready ? "Карта · мало места" : ViewModel.StateText;
            DrawWrapped(dc, text, ppd);
            return;
        }
        var g = new StreamGeometry();
        using (var ctx = g.Open())
        {
            var pts = _projector.OutlineSpan;
            ctx.BeginFigure(new Point(pts[0].X, pts[0].Y), false, true);
            for (int i = 1; i < pts.Length; i++) ctx.LineTo(new Point(pts[i].X, pts[i].Y), true, true);
        }
        g.Freeze();
        _outlineGeometry = g;
        dc.DrawGeometry(null, OutlinePen, g);
        dc.DrawGeometry(null, OutlineInnerPen, g);

        // Start/finish: a short line across the direction of travel
        var sf = _projector.StartFinish;
        var dir = _projector.StartFinishDirection;
        var n = new Vector(-dir.Y, dir.X) * 7;
        var c = new Point(sf.X, sf.Y);
        dc.DrawLine(StartFinishPen, c - n, c + n);
    }

    private void DrawCars()
    {
        using var dc = _cars.RenderOpen();
        var drawn = new List<(MapCar, Point)>();
        if (!_projector.IsReady)
        {
            DrawnCars = drawn;
            return;
        }
        double ppd = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        double fs = FontSize;
        foreach (var car in ViewModel.Cars)
        {
            if (!_projector.TryProject(car.LapFraction, out var p)) continue;
            var at = new Point(p.X, p.Y);
            drawn.Add((car, at));
            switch (car.Role)
            {
                case MapCarRole.Own:
                    dc.DrawEllipse(LabWorkspace.SeriesOwn, OwnRing, at, HighlightRadius, HighlightRadius);
                    break;
                case MapCarRole.Selected:
                    dc.DrawEllipse(LabWorkspace.SeriesA, SelectedRing, at, HighlightRadius, HighlightRadius);
                    break;
                case MapCarRole.Watched:
                    dc.DrawEllipse(car.OnPitRoad ? PitFill : OtherFill, WatchRing, at, CarRadius + 0.5, CarRadius + 0.5);
                    break;
                default:
                    dc.DrawEllipse(car.OnPitRoad ? PitFill : OtherFill, null, at, CarRadius, CarRadius);
                    break;
            }
            if (car.Role != MapCarRole.Other && car.CarNumber.Length > 0)
            {
                string label = (car.Role == MapCarRole.Watched ? "★" : "") + "#" + car.CarNumber;
                var brush = car.Role == MapCarRole.Own ? LabTheme.GoldText : LabTheme.Text;
                ChartText.Draw(dc, label, new Point(at.X + HighlightRadius + 2, at.Y - fs * 0.7), fs, brush, ppd);
            }
        }
        DrawnCars = drawn;
    }

    private void DrawWrapped(DrawingContext dc, string text, double ppd)
    {
        if (string.IsNullOrEmpty(text) || ActualWidth < 24) return;
        var ft = new FormattedText(text, System.Globalization.CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            new Typeface(LabWorkspace.FontFamilyChain), _shell?.Sizes.TextFontSize ?? LabWorkspace.CompactSizes.TextFontSize, LabTheme.Muted, ppd)
        {
            MaxTextWidth = Math.Max(10, ActualWidth - 24),
        };
        dc.DrawText(ft, new Point(12, 10));
    }

    private static T Frozen<T>(T f) where T : Freezable
    {
        f.Freeze();
        return f;
    }
}
