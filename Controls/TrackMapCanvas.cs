using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using ApexHUD.Core.Telemetry.TrackMap;
using ApexHUD.Core.Theme;

namespace ApexHUD.Controls;

/// <summary>
/// Track map surface. Draws only trustworthy geometry: the learned outline (<see cref="TrackMapData"/>), a
/// start/finish tick and the cars placed by lap fraction. Without a valid map it draws nothing but the caller's
/// <see cref="StateText"/> (e.g. "Learning track… drive one clean lap"), never a placeholder shape.
/// Cars: dot in the class colour; the player on top with a gold ring; class leaders with a white ring; cars a lap
/// ahead of the player with a pink ring; cars a lap down dimmed with a faint blue ring; cars on pit road hollow.
/// Brushes and pens are frozen; the outline <see cref="StreamGeometry"/> is rebuilt only when the map, size,
/// rotation, north-up or padding change, so a normal frame only draws the dots.
/// </summary>
public sealed class TrackMapCanvas : FrameworkElement
{
    private sealed record CarPaint(Brush Fill, Brush FillDim, Pen Ring, Pen RingDim);

    private const double CarRadius = 5.0;
    private const double PlayerRadius = 6.0;
    private const double StartFinishHalfLength = 7.5;
    private const int MaxPaints = 64;

    private static readonly Color FallbackCarColor = Color.FromRgb(0xC9, 0xC9, 0xCF);
    private static readonly Pen CasingPen = MakePen(Color.FromArgb(0xE6, 0x08, 0x08, 0x09), 7.5, PenLineCap.Round);
    private static readonly Pen RoadPen = MakePen(Color.FromRgb(0xC3, 0xC3, 0xCA), 3.2, PenLineCap.Round);
    private static readonly Pen StartFinishCasingPen = MakePen(Color.FromArgb(0xE6, 0x08, 0x08, 0x09), 5.0, PenLineCap.Flat);
    private static readonly Pen StartFinishPen = MakePen(Colors.White, 2.6, PenLineCap.Flat);
    private static readonly Pen DotEdgePen = MakePen(Color.FromArgb(0xD9, 0x08, 0x08, 0x09), 1.4, PenLineCap.Flat);
    private static readonly Pen PlayerRingPen = MakePen(LabTheme.Gold.Color, 2.4, PenLineCap.Flat);
    private static readonly Pen LeaderRingPen = MakePen(LabTheme.Text.Color, 1.6, PenLineCap.Flat);
    private static readonly Pen AheadLapPen = MakePen(LabTheme.AheadLap.Color, 1.6, PenLineCap.Flat);
    private static readonly Pen BehindLapPen = MakePen(Color.FromArgb(0xB3, LabTheme.BehindLap.Color.R, LabTheme.BehindLap.Color.G, LabTheme.BehindLap.Color.B), 1.3, PenLineCap.Flat);

    private readonly TrackMapProjector _projector = new();
    private readonly Dictionary<string, CarPaint> _paints = new(StringComparer.OrdinalIgnoreCase);
    private TrackMapData? _map;
    private IReadOnlyList<TrackMapCar> _cars = Array.Empty<TrackMapCar>();
    private string _stateText = "";
    private int _rotation;
    private bool _northUp;
    private double _padding = 12;
    private StreamGeometry? _outline;
    private TrackMapData? _outlineFor;

    private FontFamily _stateFont = new("Bahnschrift");
    private double _stateFontSize = 12;
    private FormattedText? _stateFormatted;
    private string? _stateFormattedText;
    private double _stateFormattedWidth, _stateFormattedHeight, _stateFormattedDip;

    /// <summary>The learned map, or null when none exists (only <see cref="StateText"/> is drawn then).</summary>
    public TrackMapData? Map
    {
        get => _map;
        set
        {
            if (ReferenceEquals(_map, value)) return;
            _map = value;
            InvalidateVisual();
        }
    }

    /// <summary>Short text drawn instead of the map while no valid map exists. Ignored once a map is shown.</summary>
    public string StateText
    {
        get => _stateText;
        set
        {
            value ??= "";
            if (value == _stateText) return;
            _stateText = value;
            if (!_projector.IsReady) InvalidateVisual();
        }
    }

    /// <summary>0, 90, 180 or 270 (clockwise on top of the base orientation); other values snap to the nearest quarter turn.</summary>
    public int RotationDegrees
    {
        get => _rotation;
        set
        {
            int r = TrackMapProjector.NormalizeRotation(value);
            if (r == _rotation) return;
            _rotation = r;
            InvalidateVisual();
        }
    }

    /// <summary>True: geographic north up. False (default): the track's long axis follows the widget's long side.</summary>
    public bool NorthUp
    {
        get => _northUp;
        set
        {
            if (value == _northUp) return;
            _northUp = value;
            InvalidateVisual();
        }
    }

    /// <summary>Margin between the outline and the control edge, DIPs.</summary>
    public double MapPadding
    {
        get => _padding;
        set
        {
            double p = double.IsFinite(value) ? Math.Max(0, value) : 0;
            if (p.Equals(_padding)) return;
            _padding = p;
            InvalidateVisual();
        }
    }

    public FontFamily StateFontFamily
    {
        get => _stateFont;
        set
        {
            if (value == null || Equals(value, _stateFont)) return;
            _stateFont = value;
            _stateFormatted = null;
            InvalidateVisual();
        }
    }

    public double StateFontSize
    {
        get => _stateFontSize;
        set
        {
            double s = double.IsFinite(value) ? Math.Clamp(value, 6, 48) : 12;
            if (s.Equals(_stateFontSize)) return;
            _stateFontSize = s;
            _stateFormatted = null;
            InvalidateVisual();
        }
    }

    /// <summary>Screen projection in use (read-only; for hit-testing or overlays drawn by the host).</summary>
    public TrackMapProjector Projector => _projector;

    /// <summary>Replaces the cars to draw (the list is read during render only; pass a fresh list per snapshot).</summary>
    public void SetCars(IReadOnlyList<TrackMapCar>? cars)
    {
        _cars = cars ?? Array.Empty<TrackMapCar>();
        InvalidateVisual();
    }

    /// <summary>One call per snapshot: map (or null), cars and the state text shown while there is no map.</summary>
    public void Update(TrackMapData? map, IReadOnlyList<TrackMapCar>? cars, string? stateText)
    {
        _map = map;
        _stateText = stateText ?? "";
        _cars = cars ?? Array.Empty<TrackMapCar>();
        InvalidateVisual();
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w < 24 || h < 24) return;

        bool changed = _projector.Update(_map, w, h, _rotation, _northUp, _padding);
        if (changed || !ReferenceEquals(_outlineFor, _map))
        {
            _outline = _projector.IsReady ? BuildOutline(_projector.OutlineSpan) : null;
            _outlineFor = _map;
        }
        if (!_projector.IsReady || _outline == null)
        {
            DrawStateText(dc, w, h);
            return;
        }

        dc.DrawGeometry(null, CasingPen, _outline);
        dc.DrawGeometry(null, RoadPen, _outline);
        DrawStartFinish(dc);

        // Others first, then class leaders, the player always on top
        var cars = _cars;
        for (int pass = 0; pass < 3; pass++)
        {
            for (int i = 0; i < cars.Count; i++)
            {
                var car = cars[i];
                int layer = car.IsPlayer ? 2 : car.IsLeader ? 1 : 0;
                if (layer != pass) continue;
                if (!_projector.TryProject(car.LapDistPct, out var p)) continue;
                DrawCar(dc, car, new Point(p.X, p.Y));
            }
        }
    }

    private static StreamGeometry BuildOutline(ReadOnlySpan<TrackMapPoint> pts)
    {
        var g = new StreamGeometry();
        using (var ctx = g.Open())
        {
            ctx.BeginFigure(new Point(pts[0].X, pts[0].Y), isFilled: false, isClosed: true);
            var rest = new List<Point>(pts.Length - 1);
            for (int k = 1; k < pts.Length; k++) rest.Add(new Point(pts[k].X, pts[k].Y));
            ctx.PolyLineTo(rest, isStroked: true, isSmoothJoin: true);
        }
        g.Freeze();
        return g;
    }

    private void DrawStartFinish(DrawingContext dc)
    {
        var sf = _projector.StartFinish;
        var d = _projector.StartFinishDirection;
        double nx = -d.Y * StartFinishHalfLength, ny = d.X * StartFinishHalfLength;
        var a = new Point(sf.X - nx, sf.Y - ny);
        var b = new Point(sf.X + nx, sf.Y + ny);
        dc.DrawLine(StartFinishCasingPen, a, b);
        dc.DrawLine(StartFinishPen, a, b);
    }

    private void DrawCar(DrawingContext dc, in TrackMapCar car, Point c)
    {
        var paint = GetPaint(car.ClassColorHex);
        bool dim = !car.IsPlayer && car.LapRelation < 0;
        double r = car.IsPlayer ? PlayerRadius : CarRadius;

        if (car.IsOnPitRoad)
        {
            dc.DrawEllipse(null, DotEdgePen, c, r + 0.6, r + 0.6);
            dc.DrawEllipse(null, dim ? paint.RingDim : paint.Ring, c, r - 0.6, r - 0.6);
        }
        else
        {
            dc.DrawEllipse(dim ? paint.FillDim : paint.Fill, DotEdgePen, c, r, r);
        }

        double ring = r + 2.6;
        if (car.IsPlayer)
        {
            dc.DrawEllipse(null, PlayerRingPen, c, ring + 0.4, ring + 0.4);
            ring += 2.8;
        }
        if (car.IsLeader)
        {
            dc.DrawEllipse(null, LeaderRingPen, c, ring, ring);
            ring += 2.2;
        }
        if (!car.IsPlayer)
        {
            if (car.LapRelation > 0) dc.DrawEllipse(null, AheadLapPen, c, ring, ring);
            else if (car.LapRelation < 0) dc.DrawEllipse(null, BehindLapPen, c, ring, ring);
        }
    }

    private CarPaint GetPaint(string? hex)
    {
        string key = hex?.Trim() ?? "";
        if (_paints.TryGetValue(key, out var paint)) return paint;
        if (_paints.Count >= MaxPaints) _paints.Clear(); // garbage input cannot grow the cache without bound

        var color = ParseColor(key);
        var dimColor = Color.FromArgb((byte)Math.Round(color.A * LabTheme.FadedOpacity), color.R, color.G, color.B);
        var fill = new SolidColorBrush(color);
        fill.Freeze();
        var fillDim = new SolidColorBrush(dimColor);
        fillDim.Freeze();
        paint = new CarPaint(fill, fillDim, MakePen(color, 2.2, PenLineCap.Flat), MakePen(dimColor, 2.2, PenLineCap.Flat));
        _paints[key] = paint;
        return paint;
    }

    private static Color ParseColor(string hex)
    {
        if (hex.Length == 0) return FallbackCarColor;
        try
        {
            return ColorConverter.ConvertFromString(hex) is Color c ? Color.FromRgb(c.R, c.G, c.B) : FallbackCarColor;
        }
        catch (FormatException)
        {
            return FallbackCarColor;
        }
        catch (NotSupportedException)
        {
            return FallbackCarColor;
        }
    }

    private void DrawStateText(DrawingContext dc, double w, double h)
    {
        if (string.IsNullOrWhiteSpace(_stateText)) return;
        double dip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        double maxW = Math.Max(10, w - 16);
        double maxH = Math.Max(10, h - 8);
        if (_stateFormatted == null || _stateFormattedText != _stateText || !_stateFormattedDip.Equals(dip)
            || !_stateFormattedWidth.Equals(maxW) || !_stateFormattedHeight.Equals(maxH))
        {
            _stateFormatted = new FormattedText(_stateText, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                new Typeface(_stateFont, FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal), _stateFontSize, LabTheme.Muted, dip)
            {
                TextAlignment = TextAlignment.Center,
                MaxTextWidth = maxW,
                MaxTextHeight = maxH,
                Trimming = TextTrimming.CharacterEllipsis
            };
            _stateFormattedText = _stateText;
            _stateFormattedDip = dip;
            _stateFormattedWidth = maxW;
            _stateFormattedHeight = maxH;
        }
        dc.DrawText(_stateFormatted, new Point((w - maxW) / 2, Math.Max(0, (h - _stateFormatted.Height) / 2)));
    }

    private static Pen MakePen(Color color, double thickness, PenLineCap cap)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        var pen = new Pen(brush, thickness) { StartLineCap = cap, EndLineCap = cap, LineJoin = PenLineJoin.Round };
        pen.Freeze();
        return pen;
    }
}
