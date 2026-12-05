using ApexHUD.Core.Telemetry.TrackMap;

namespace ApexHUD.Tests.Support;

/// <summary>
/// A closed test layout given by a parametric curve (metres, X east, Y north), re-parameterised by arc length so
/// that lap fraction = distance / length, exactly like iRacing's LapDistPct.
/// </summary>
internal sealed class SyntheticTrack
{
    private readonly double[] _s;
    private readonly double[] _x;
    private readonly double[] _y;

    public SyntheticTrack(Func<double, (double X, double Y)> curve, int table = 40000)
    {
        _s = new double[table + 1];
        _x = new double[table + 1];
        _y = new double[table + 1];
        for (int i = 0; i <= table; i++)
        {
            var p = curve(2 * Math.PI * i / table);
            _x[i] = p.X;
            _y[i] = p.Y;
            if (i > 0) _s[i] = _s[i - 1] + Math.Sqrt((_x[i] - _x[i - 1]) * (_x[i] - _x[i - 1]) + (_y[i] - _y[i - 1]) * (_y[i] - _y[i - 1]));
        }
        Length = _s[table];
    }

    public double Length { get; }

    /// <summary>Clockwise circle; S/F at the north point.</summary>
    public static SyntheticTrack Circle(double radius) => new(t => (radius * Math.Sin(t), radius * Math.Cos(t)));

    /// <summary>Ellipse with semi-axes a (east) and b (north); S/F at the north point.</summary>
    public static SyntheticTrack Ellipse(double a, double b) => new(t => (a * Math.Sin(t), b * Math.Cos(t)));

    /// <summary>
    /// Figure-8 (lemniscate of Gerono): x = a·cos t, y = b·sin t·cos t. S/F at (a, 0); the layout crosses itself
    /// at the origin, at lap fractions ≈ 0.25 and ≈ 0.75, in two different directions.
    /// </summary>
    public static SyntheticTrack FigureEight(double a, double b) => new(t => (a * Math.Cos(t), b * Math.Sin(t) * Math.Cos(t)));

    /// <summary>Exact position and compass heading (clockwise from north) at a lap fraction.</summary>
    public (double X, double Y, double Heading) At(double lapFraction)
    {
        double s = (lapFraction - Math.Floor(lapFraction)) * Length;
        int lo = 0, hi = _s.Length - 1;
        while (hi - lo > 1)
        {
            int mid = (lo + hi) >> 1;
            if (_s[mid] <= s) lo = mid; else hi = mid;
        }
        double seg = _s[hi] - _s[lo];
        double t = seg > 0 ? (s - _s[lo]) / seg : 0;
        double x = _x[lo] + (_x[hi] - _x[lo]) * t;
        double y = _y[lo] + (_y[hi] - _y[lo]) * t;
        double heading = Math.Atan2(_x[hi] - _x[lo], _y[hi] - _y[lo]);
        return (x, y, heading);
    }

    public TrackMapPoint PointAt(double lapFraction)
    {
        var p = At(lapFraction);
        return new TrackMapPoint(p.X, p.Y);
    }
}

/// <summary>Drives a <see cref="SyntheticTrack"/> at constant speed and produces 60 Hz player samples.</summary>
internal static class SyntheticDriver
{
    public const double Hz = 60;

    /// <summary>
    /// Samples for <paramref name="laps"/> laps starting at <paramref name="startPct"/>. Lap counter = whole laps
    /// from S/F (starting at <paramref name="firstLap"/>). With <paramref name="withVelocity"/> the car-frame
    /// velocity is filled (no slip), otherwise VelocityX/Y stay NaN.
    /// </summary>
    public static List<TrackMapSample> Drive(SyntheticTrack track, double laps, double startPct = 0.95, double speed = 50,
        bool withVelocity = false, int firstLap = 1, double startTime = 100)
    {
        double total = laps * track.Length;
        int n = (int)Math.Floor(total / speed * Hz);
        var list = new List<TrackMapSample>(n + 1);
        double s0 = startPct * track.Length;
        for (int i = 0; i <= n; i++)
        {
            double s = s0 + speed * i / Hz;
            double u = s / track.Length;
            double frac = u - Math.Floor(u);
            var p = track.At(frac);
            list.Add(new TrackMapSample
            {
                SessionTime = startTime + i / Hz,
                LapDistPct = (float)frac,
                Lap = firstLap + (int)Math.Floor(u) - (int)Math.Floor(startPct),
                Speed = (float)speed,
                YawNorth = (float)p.Heading,
                VelocityX = withVelocity ? (float)speed : float.NaN,
                VelocityY = withVelocity ? 0f : float.NaN,
                OnPitRoad = false,
                TrackSurface = 3,
                IsOnTrack = true,
                TowTime = 0
            });
        }
        return list;
    }

    /// <summary>Index range [from, to) of samples whose unwrapped lap position lies in [lapFrom, lapTo) laps from the start.</summary>
    public static (int From, int To) Range(List<TrackMapSample> samples, SyntheticTrack track, double startPct, double speed, double lapFrom, double lapTo)
    {
        int from = (int)Math.Ceiling((lapFrom - startPct) * track.Length / speed * Hz);
        int to = (int)Math.Ceiling((lapTo - startPct) * track.Length / speed * Hz);
        return (Math.Clamp(from, 0, samples.Count), Math.Clamp(to, 0, samples.Count));
    }

    public static List<(TrackMapLapOutcome Outcome, TrackMapLapResult Result)> Feed(TrackMapRecorder rec, IEnumerable<TrackMapSample> samples)
    {
        var results = new List<(TrackMapLapOutcome, TrackMapLapResult)>();
        foreach (var s in samples)
        {
            var o = rec.Add(s);
            if (o != TrackMapLapOutcome.None) results.Add((o, rec.LastResult));
        }
        return results;
    }
}
