using System.Collections.ObjectModel;

namespace ApexHUD.Core.Telemetry.TrackMap;

/// <summary>
/// 2-D point. In a <see cref="TrackMapData"/>: metres, X = east, Y = north, centroid at the origin.
/// From <see cref="TrackMapProjector"/>: device-independent pixels, Y pointing down.
/// </summary>
public readonly record struct TrackMapPoint(double X, double Y);

/// <summary>How trustworthy a learned map is. All values are measured, none are estimated.</summary>
public sealed record TrackMapQuality
{
    /// <summary>Clean laps averaged into the map.</summary>
    public int LapsUsed { get; init; }

    /// <summary>Mean closure error of the used laps before correction (distance between where the dead-reckoned lap ended and where it started), metres.</summary>
    public double ClosureErrorMeters { get; init; }

    /// <summary><see cref="ClosureErrorMeters"/> relative to the driven lap length (0.003 = 0.3 %).</summary>
    public double ClosureErrorRatio { get; init; }

    /// <summary>Mean driven (integrated) lap length of the used laps, metres.</summary>
    public double LapLengthMeters { get; init; }

    /// <summary>RMS distance of the used laps from the averaged map, metres (0 with a single lap).</summary>
    public double LapSpreadMeters { get; init; }
}

/// <summary>
/// A learned track outline for one track configuration. Immutable (safe to hand to the UI thread).
/// Point k is the car position at lap fraction k / <see cref="Bins"/>; point 0 is the start/finish line and the
/// polyline closes from the last point back to point 0. No geometric assumption is made: crossings and
/// overlaps (figure-8 layouts, bridges) are fine because cars are placed by lap fraction, never by geometry.
/// </summary>
public sealed class TrackMapData
{
    public const int CurrentVersion = 1;
    public const int DefaultBins = 1000;
    public const int MinBins = 100;
    public const int MaxBins = 10000;
    /// <summary>Sanity bound for any coordinate (metres from the centroid). The largest real layouts span ~10 km.</summary>
    public const double MaxCoordinateMeters = 100_000;
    public const double MaxTrackLengthMeters = 100_000;

    private readonly TrackMapPoint[] _points;

    private TrackMapData(int trackId, string trackConfig, double trackLengthMeters, TrackMapPoint[] points,
        TrackMapQuality quality, DateTime createdUtc, DateTime updatedUtc, double perimeter)
    {
        TrackId = trackId;
        TrackConfig = trackConfig;
        TrackLengthMeters = trackLengthMeters;
        _points = points;
        Points = new ReadOnlyCollection<TrackMapPoint>(_points);
        Quality = quality;
        CreatedUtc = createdUtc;
        UpdatedUtc = updatedUtc;
        PerimeterMeters = perimeter;
    }

    public int Version => CurrentVersion;
    /// <summary>iRacing WeekendInfo.TrackID.</summary>
    public int TrackId { get; }
    /// <summary>iRacing WeekendInfo.TrackConfigName (may be empty).</summary>
    public string TrackConfig { get; }
    /// <summary>Track length from the session info, metres (0 = unknown).</summary>
    public double TrackLengthMeters { get; }
    public int Bins => _points.Length;
    /// <summary>Point k = position at lap fraction k / Bins (metres, X east, Y north, centroid at origin).</summary>
    public IReadOnlyList<TrackMapPoint> Points { get; }
    /// <summary>Same as <see cref="Points"/>, without the interface indirection (hot paths). Not serializable
    /// (a span); <see cref="Points"/> carries the same data.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public ReadOnlySpan<TrackMapPoint> PointSpan => _points;
    public TrackMapQuality Quality { get; }
    public DateTime CreatedUtc { get; }
    public DateTime UpdatedUtc { get; }
    /// <summary>Length of the closed polyline, metres.</summary>
    public double PerimeterMeters { get; }

    /// <summary>
    /// Validates and builds a map. Never throws: invalid input returns false with a reason. Points are copied.
    /// Rules: positive track id, MinBins..MaxBins points, every number finite and within bounds, a non-degenerate
    /// closed outline without a single segment longer than 10 % of the lap, and (when the session track length
    /// is known) a perimeter within 50–150 % of it.
    /// </summary>
    public static bool TryCreate(int trackId, string? trackConfig, double trackLengthMeters, ReadOnlySpan<TrackMapPoint> points,
        TrackMapQuality? quality, DateTime createdUtc, DateTime updatedUtc, out TrackMapData? map, out string error)
    {
        map = null;
        if (trackId <= 0) { error = $"invalid track id {trackId}"; return false; }
        if (trackConfig == null || trackConfig.Length > 200) { error = "invalid track configuration name"; return false; }
        if (!double.IsFinite(trackLengthMeters) || trackLengthMeters < 0 || trackLengthMeters > MaxTrackLengthMeters)
        { error = $"invalid track length {trackLengthMeters}"; return false; }
        if (points.Length < MinBins || points.Length > MaxBins) { error = $"invalid point count {points.Length}"; return false; }
        if (quality == null) { error = "missing quality"; return false; }
        if (quality.LapsUsed < 1 || quality.LapsUsed > 100_000) { error = $"invalid laps used {quality.LapsUsed}"; return false; }
        if (!FiniteNonNegative(quality.ClosureErrorMeters) || !FiniteNonNegative(quality.ClosureErrorRatio)
            || !FiniteNonNegative(quality.LapLengthMeters) || !FiniteNonNegative(quality.LapSpreadMeters))
        { error = "invalid quality values"; return false; }

        double minX = double.MaxValue, maxX = double.MinValue, minY = double.MaxValue, maxY = double.MinValue;
        foreach (var p in points)
        {
            if (!double.IsFinite(p.X) || !double.IsFinite(p.Y)) { error = "non-finite coordinate"; return false; }
            if (Math.Abs(p.X) > MaxCoordinateMeters || Math.Abs(p.Y) > MaxCoordinateMeters) { error = "coordinate out of bounds"; return false; }
            minX = Math.Min(minX, p.X); maxX = Math.Max(maxX, p.X);
            minY = Math.Min(minY, p.Y); maxY = Math.Max(maxY, p.Y);
        }
        if (Math.Max(maxX - minX, maxY - minY) < 30) { error = "degenerate outline (extent below 30 m)"; return false; }

        double perimeter = 0, maxStep = 0;
        for (int i = 0; i < points.Length; i++)
        {
            var a = points[i];
            var b = points[i + 1 == points.Length ? 0 : i + 1];
            double step = Math.Sqrt((b.X - a.X) * (b.X - a.X) + (b.Y - a.Y) * (b.Y - a.Y));
            perimeter += step;
            maxStep = Math.Max(maxStep, step);
        }
        if (perimeter < 100) { error = $"outline too short ({perimeter:0} m)"; return false; }
        if (maxStep > 0.1 * perimeter) { error = "outline has a jump longer than 10 % of the lap"; return false; }
        if (trackLengthMeters > 0 && (perimeter < 0.5 * trackLengthMeters || perimeter > 1.5 * trackLengthMeters))
        { error = $"outline length {perimeter:0} m does not match the track length {trackLengthMeters:0} m"; return false; }

        map = new TrackMapData(trackId, trackConfig, trackLengthMeters, points.ToArray(), quality,
            DateTime.SpecifyKind(createdUtc, DateTimeKind.Utc), DateTime.SpecifyKind(updatedUtc, DateTimeKind.Utc), perimeter);
        error = "";
        return true;
    }

    /// <summary>Position at a lap fraction (wraps; linear between bins). Metres, X east, Y north.</summary>
    public TrackMapPoint PositionAt(double lapFraction) => Interpolate(_points, lapFraction);

    internal static TrackMapPoint Interpolate(ReadOnlySpan<TrackMapPoint> pts, double lapFraction)
    {
        int n = pts.Length;
        double f = lapFraction - Math.Floor(lapFraction);
        double idx = f * n;
        int i0 = (int)idx;
        if (i0 >= n) i0 = n - 1;
        if (i0 < 0) i0 = 0;
        double t = Math.Clamp(idx - i0, 0.0, 1.0);
        int i1 = i0 + 1 == n ? 0 : i0 + 1;
        var a = pts[i0];
        var b = pts[i1];
        return new TrackMapPoint(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t);
    }

    private static bool FiniteNonNegative(double v) => double.IsFinite(v) && v >= 0;
}
