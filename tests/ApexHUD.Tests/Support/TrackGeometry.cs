using ApexHUD.Core.Telemetry.TrackMap;

namespace ApexHUD.Tests.Support;

/// <summary>Result of a best rigid (rotation + translation, no scale, no mirror) 2-D alignment of A onto B.</summary>
internal readonly record struct RigidFit(double RotationDegrees, double RmsMeters, double MaxMeters, double BestScale);

/// <summary>2-D Kabsch/Procrustes: the rotation and translation that best map point set A onto B (same indexing).</summary>
internal static class Procrustes2D
{
    public static RigidFit Fit(IReadOnlyList<TrackMapPoint> a, IReadOnlyList<TrackMapPoint> b)
    {
        if (a.Count != b.Count || a.Count == 0) throw new ArgumentException("point sets must have the same non-zero length");
        int n = a.Count;
        double ax = 0, ay = 0, bx = 0, by = 0;
        for (int i = 0; i < n; i++) { ax += a[i].X; ay += a[i].Y; bx += b[i].X; by += b[i].Y; }
        ax /= n; ay /= n; bx /= n; by /= n;

        double sCos = 0, sSin = 0, aa = 0;
        for (int i = 0; i < n; i++)
        {
            double px = a[i].X - ax, py = a[i].Y - ay, qx = b[i].X - bx, qy = b[i].Y - by;
            sCos += px * qx + py * qy;
            sSin += px * qy - py * qx;
            aa += px * px + py * py;
        }
        double theta = Math.Atan2(sSin, sCos);
        double c = Math.Cos(theta), s = Math.Sin(theta);

        double sum = 0, max = 0, dot = 0;
        for (int i = 0; i < n; i++)
        {
            double px = a[i].X - ax, py = a[i].Y - ay;
            double rx = c * px - s * py, ry = s * px + c * py;
            double dx = rx - (b[i].X - bx), dy = ry - (b[i].Y - by);
            double d2 = dx * dx + dy * dy;
            sum += d2;
            max = Math.Max(max, Math.Sqrt(d2));
            dot += rx * (b[i].X - bx) + ry * (b[i].Y - by);
        }
        return new RigidFit(theta * 180.0 / Math.PI, Math.Sqrt(sum / n), max, aa > 0 ? dot / aa : double.NaN);
    }

    public static IReadOnlyList<TrackMapPoint> Mirror(IReadOnlyList<TrackMapPoint> a)
        => a.Select(p => new TrackMapPoint(-p.X, p.Y)).ToArray();
}

/// <summary>How <see cref="GpsLapCollector"/> turns latitude/longitude into metres.</summary>
internal enum GpsProjection
{
    /// <summary>Spherical equirectangular around the first fix (R = 6 378 137 m, cosine of the first latitude).</summary>
    SphericalEquirectangular,
    /// <summary>WGS84 ellipsoid → ECEF → local east/north tangent plane at the first fix (on the ellipsoid surface).</summary>
    Wgs84Enu,
    /// <summary>Like <see cref="Wgs84Enu"/> but at the recorded altitude (Alt channel) instead of on the ellipsoid.</summary>
    Wgs84EnuWithAltitude
}

/// <summary>
/// Independent geometry reference from the GPS channels (Lat/Lon, degrees) recorded in .ibt files:
/// projection to metres around a fixed origin (see <see cref="GpsProjection"/>), then each lap (S/F crossing to
/// S/F crossing) resampled onto the same lap-fraction bins. Laps are keyed by the SessionTime of the sample that
/// closed them, exactly like <see cref="TrackMapLapRef.EndSessionTime"/> (irsdk Lap numbers repeat after a car
/// reset). No dead reckoning and no closure correction are involved.
/// </summary>
internal sealed class GpsLapCollector
{
    private const double A = 6_378_137.0;            // WGS84 semi-major axis (also the sphere radius)
    private const double E2 = 6.69437999014e-3;      // WGS84 first eccentricity squared
    private const double Deg = Math.PI / 180.0;
    private readonly int _bins;
    private readonly GpsProjection _projection;
    private readonly Dictionary<double, TrackMapPoint[]> _laps = new();
    private double _lat0 = double.NaN, _lon0, _cosLat0;
    private double _x0, _y0, _z0, _sinPhi0, _cosPhi0, _sinLam0, _cosLam0;
    private bool _hasPrev;
    private double _prevPct, _prevE, _prevN;
    private List<(double U, double E, double N)>? _cur;

    public GpsLapCollector(int bins, GpsProjection projection = GpsProjection.Wgs84Enu)
    {
        _bins = bins;
        _projection = projection;
    }

    public IReadOnlyDictionary<double, TrackMapPoint[]> LapsByEndTime => _laps;

    private void SetOrigin(double latDeg, double lonDeg, double alt)
    {
        _lat0 = latDeg;
        _lon0 = lonDeg;
        _cosLat0 = Math.Cos(latDeg * Deg);
        double phi = latDeg * Deg, lam = lonDeg * Deg;
        _sinPhi0 = Math.Sin(phi);
        _cosPhi0 = Math.Cos(phi);
        _sinLam0 = Math.Sin(lam);
        _cosLam0 = Math.Cos(lam);
        (_x0, _y0, _z0) = Ecef(latDeg, lonDeg, alt);
    }

    private static (double X, double Y, double Z) Ecef(double latDeg, double lonDeg, double h)
    {
        double phi = latDeg * Deg, lam = lonDeg * Deg;
        double sp = Math.Sin(phi), cp = Math.Cos(phi);
        double n = A / Math.Sqrt(1 - E2 * sp * sp);
        return ((n + h) * cp * Math.Cos(lam), (n + h) * cp * Math.Sin(lam), (n * (1 - E2) + h) * sp);
    }

    private (double E, double N) Project(double latDeg, double lonDeg, double alt)
    {
        if (_projection == GpsProjection.SphericalEquirectangular)
            return ((lonDeg - _lon0) * Deg * A * _cosLat0, (latDeg - _lat0) * Deg * A);
        var (x, y, z) = Ecef(latDeg, lonDeg, alt);
        double dx = x - _x0, dy = y - _y0, dz = z - _z0;
        double e = -_sinLam0 * dx + _cosLam0 * dy;
        double n = -_sinPhi0 * _cosLam0 * dx - _sinPhi0 * _sinLam0 * dy + _cosPhi0 * dz;
        return (e, n);
    }

    /// <summary>Adds one sample; returns the lap completed by this sample (if any). <paramref name="altitude"/> is used only by <see cref="GpsProjection.Wgs84EnuWithAltitude"/>.</summary>
    public TrackMapPoint[]? Add(double sessionTime, double lapDistPct, double latDeg, double lonDeg, double altitude = 0)
    {
        double alt = _projection == GpsProjection.Wgs84EnuWithAltitude && double.IsFinite(altitude) ? altitude : 0;
        // iRacing writes Lat/Lon = 0/0 for a few frames around entering the world (after resets too): that is
        // "no fix", not a position (as projection origin it would stretch east-west distances by 1/cos(lat))
        // LapDistPct reads slightly above 1 (e.g. 1.00001) right at the line: same tolerance as the recorder
        bool noFix = Math.Abs(latDeg) < 1e-6 && Math.Abs(lonDeg) < 1e-6;
        if (noFix || !double.IsFinite(latDeg) || !double.IsFinite(lonDeg) || Math.Abs(latDeg) > 89
            || !(lapDistPct >= 0 && lapDistPct <= 1.0001))
        {
            _hasPrev = false;
            _cur = null;
            return null;
        }
        if (double.IsNaN(_lat0)) SetOrigin(latDeg, lonDeg, alt);
        var (e, n) = Project(latDeg, lonDeg, alt);

        TrackMapPoint[]? completed = null;
        if (_hasPrev)
        {
            bool crossing = _prevPct > 0.9 && lapDistPct < 0.1;
            double du = crossing ? lapDistPct + 1 - _prevPct : lapDistPct - _prevPct;
            if (Math.Abs(du) > 0.02 || (_prevPct < 0.1 && lapDistPct > 0.9))
            {
                _cur = null; // teleport / reversing: drop the lap
            }
            else if (crossing)
            {
                if (_cur != null)
                {
                    _cur.Add((lapDistPct + 1, e, n));
                    completed = Resample(_cur);
                    _laps[sessionTime] = completed;
                }
                _cur = new List<(double, double, double)>(8192) { (_prevPct - 1, _prevE, _prevN), (lapDistPct, e, n) };
            }
            else if (_cur != null && lapDistPct > _cur[^1].U)
            {
                _cur.Add((lapDistPct, e, n));
            }
        }
        _hasPrev = true;
        _prevPct = lapDistPct;
        _prevE = e;
        _prevN = n;
        return completed;
    }

    private TrackMapPoint[] Resample(List<(double U, double E, double N)> pts)
    {
        var res = new TrackMapPoint[_bins];
        int j = 0;
        for (int k = 0; k < _bins; k++)
        {
            double u = (double)k / _bins;
            while (j + 2 < pts.Count && pts[j + 1].U <= u) j++;
            var a = pts[j];
            var b = pts[j + 1];
            double t = Math.Clamp((u - a.U) / (b.U - a.U), 0, 1);
            res[k] = new TrackMapPoint(a.E + (b.E - a.E) * t, a.N + (b.N - a.N) * t);
        }
        return res;
    }

    /// <summary>Bin-wise mean of the GPS laps matching the given laps (null if any of them has no GPS lap).</summary>
    public TrackMapPoint[]? Average(IEnumerable<TrackMapLapRef> laps)
    {
        var list = new List<TrackMapPoint[]>();
        foreach (var l in laps)
        {
            if (!_laps.TryGetValue(l.EndSessionTime, out var p)) return null;
            list.Add(p);
        }
        if (list.Count == 0) return null;
        var avg = new TrackMapPoint[_bins];
        for (int k = 0; k < _bins; k++)
        {
            double x = 0, y = 0;
            foreach (var p in list) { x += p[k].X; y += p[k].Y; }
            avg[k] = new TrackMapPoint(x / list.Count, y / list.Count);
        }
        return avg;
    }
}
