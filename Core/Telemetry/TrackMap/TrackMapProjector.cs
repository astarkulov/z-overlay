using System.Collections.ObjectModel;

namespace ApexHUD.Core.Telemetry.TrackMap;

/// <summary>
/// Pure math that fits a <see cref="TrackMapData"/> into a target rectangle (device-independent pixels, Y down)
/// and places cars on it by lap fraction. Orientation = base orientation + <c>rotationDegrees</c> (0/90/180/270,
/// clockwise on screen). The base orientation is geographic north-up when <c>northUp</c> is set; otherwise
/// "best fit": the minimum-area bounding rectangle of the outline is aligned with the target's long side
/// (independent of the exact target size, so the map does not spin while a widget is being resized).
/// Never mirrors (a mirrored map would be a lie). The screen outline is cached and only rebuilt by
/// <see cref="Update"/> when map, size, rotation, north-up or padding change.
/// </summary>
public sealed class TrackMapProjector
{
    private TrackMapData? _map;
    private double _width = double.NaN, _height = double.NaN, _padding = double.NaN;
    private int _rotation;
    private bool _northUp;
    private TrackMapPoint[] _outline = Array.Empty<TrackMapPoint>();
    private ReadOnlyCollection<TrackMapPoint> _outlineView = new(Array.Empty<TrackMapPoint>());
    private double _cos = 1, _sin, _scale, _ox, _oy;
    private TrackMapData? _bestFitFor;
    private double _bestFitAngle;

    /// <summary>A map is set and the target is large enough: outline and positions are available.</summary>
    public bool IsReady { get; private set; }
    public TrackMapData? Map => _map;
    /// <summary>Screen outline: point k at lap fraction k / Bins; the loop closes from the last point to point 0.</summary>
    public IReadOnlyList<TrackMapPoint> Outline => _outlineView;
    public ReadOnlySpan<TrackMapPoint> OutlineSpan => _outline;
    /// <summary>Screen position of the start/finish line (lap fraction 0).</summary>
    public TrackMapPoint StartFinish { get; private set; }
    /// <summary>Unit vector of the direction of travel at the start/finish line (screen space).</summary>
    public TrackMapPoint StartFinishDirection { get; private set; }
    /// <summary>Pixels per metre.</summary>
    public double Scale => _scale;
    /// <summary>Total clockwise screen rotation applied to the north-up map, degrees.</summary>
    public double EffectiveRotationDegrees { get; private set; }

    /// <summary>Snaps any angle to 0, 90, 180 or 270.</summary>
    public static int NormalizeRotation(int degrees)
    {
        int d = ((degrees % 360) + 360) % 360;
        return (d + 45) / 90 % 4 * 90;
    }

    /// <summary>Recomputes the projection when an input changed. Returns true when the outline was rebuilt.</summary>
    public bool Update(TrackMapData? map, double width, double height, int rotationDegrees = 0, bool northUp = false, double padding = 8)
    {
        int rot = NormalizeRotation(rotationDegrees);
        double pad = double.IsFinite(padding) ? Math.Max(0, padding) : 0;
        if (ReferenceEquals(map, _map) && width.Equals(_width) && height.Equals(_height) && rot == _rotation
            && northUp == _northUp && pad.Equals(_padding))
            return false;

        _map = map;
        _width = width;
        _height = height;
        _rotation = rot;
        _northUp = northUp;
        _padding = pad;
        Rebuild();
        return true;
    }

    /// <summary>Screen position of a car at <paramref name="lapFraction"/> (wraps at S/F, linear between bins). False for −1/NaN or without a map.</summary>
    public bool TryProject(double lapFraction, out TrackMapPoint point)
    {
        point = default;
        if (!IsReady || !double.IsFinite(lapFraction) || lapFraction < 0) return false;
        point = TrackMapData.Interpolate(_outline, lapFraction);
        return true;
    }

    /// <summary>Screen position of a map point (metres, X east, Y north).</summary>
    public TrackMapPoint ToScreen(TrackMapPoint world)
    {
        double sx = world.X, sy = -world.Y; // north up, Y down on screen
        return new TrackMapPoint(_ox + (sx * _cos - sy * _sin) * _scale, _oy + (sx * _sin + sy * _cos) * _scale);
    }

    private void Rebuild()
    {
        IsReady = false;
        _outline = Array.Empty<TrackMapPoint>();
        _outlineView = new ReadOnlyCollection<TrackMapPoint>(_outline);
        var map = _map;
        if (map == null || !double.IsFinite(_width) || !double.IsFinite(_height)) return;
        double availW = _width - 2 * _padding, availH = _height - 2 * _padding;
        if (availW < 4 || availH < 4) return;

        var pts = map.PointSpan;
        double baseAngle = 0;
        if (!_northUp)
        {
            if (!ReferenceEquals(_bestFitFor, map))
            {
                _bestFitAngle = BestFitAngle(pts);
                _bestFitFor = map;
            }
            baseAngle = _bestFitAngle + (availH > availW ? Math.PI / 2 : 0);
        }
        double angle = baseAngle + _rotation * Math.PI / 180.0;
        _cos = Math.Cos(angle);
        _sin = Math.Sin(angle);
        EffectiveRotationDegrees = ((angle * 180.0 / Math.PI) % 360 + 360) % 360;

        double minX = double.MaxValue, maxX = double.MinValue, minY = double.MaxValue, maxY = double.MinValue;
        foreach (var p in pts)
        {
            double sx = p.X, sy = -p.Y;
            double rx = sx * _cos - sy * _sin, ry = sx * _sin + sy * _cos;
            if (rx < minX) minX = rx;
            if (rx > maxX) maxX = rx;
            if (ry < minY) minY = ry;
            if (ry > maxY) maxY = ry;
        }
        double bw = Math.Max(maxX - minX, 1e-6), bh = Math.Max(maxY - minY, 1e-6);
        _scale = Math.Min(availW / bw, availH / bh);
        _ox = _width / 2 - (minX + maxX) / 2 * _scale;
        _oy = _height / 2 - (minY + maxY) / 2 * _scale;

        var outline = new TrackMapPoint[pts.Length];
        for (int k = 0; k < pts.Length; k++) outline[k] = ToScreen(pts[k]);
        _outline = outline;
        _outlineView = new ReadOnlyCollection<TrackMapPoint>(outline);

        StartFinish = outline[0];
        var ahead = outline[1];
        var behind = outline[^1];
        double tx = ahead.X - behind.X, ty = ahead.Y - behind.Y;
        double len = Math.Sqrt(tx * tx + ty * ty);
        StartFinishDirection = len > 1e-9 ? new TrackMapPoint(tx / len, ty / len) : new TrackMapPoint(1, 0);
        IsReady = true;
    }

    /// <summary>
    /// Clockwise screen angle (radians) that aligns the minimum-area bounding rectangle of the north-up outline
    /// with the axes, long side horizontal. 1° search over [0°, 180°); ties keep the smaller angle (deterministic).
    /// </summary>
    public static double BestFitAngle(ReadOnlySpan<TrackMapPoint> pts)
    {
        double bestArea = double.MaxValue, bestAngle = 0;
        bool bestWide = true;
        for (int deg = 0; deg < 180; deg++)
        {
            double a = deg * Math.PI / 180.0, c = Math.Cos(a), s = Math.Sin(a);
            double minX = double.MaxValue, maxX = double.MinValue, minY = double.MaxValue, maxY = double.MinValue;
            foreach (var p in pts)
            {
                double sx = p.X, sy = -p.Y;
                double rx = sx * c - sy * s, ry = sx * s + sy * c;
                if (rx < minX) minX = rx;
                if (rx > maxX) maxX = rx;
                if (ry < minY) minY = ry;
                if (ry > maxY) maxY = ry;
            }
            double w = maxX - minX, h = maxY - minY;
            double area = w * h;
            if (area < bestArea * (1 - 1e-9))
            {
                bestArea = area;
                bestAngle = a;
                bestWide = w >= h;
            }
        }
        return bestWide ? bestAngle : bestAngle + Math.PI / 2;
    }
}
