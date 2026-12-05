using System;
using System.Collections.Generic;

namespace ApexHUD.Core.Telemetry.Engines;

/// <summary>Where a relative interval came from, best first. Every one of them is a prediction, not a measurement.</summary>
public enum RelativeGapSource : byte
{
    /// <summary>No interval: the focus row itself, or nothing known about the cars.</summary>
    None = 0,
    /// <summary>The trailing car's own clean pass over the same stretch one lap ago.</summary>
    OwnLap = 1,
    /// <summary>Both cars in one class: how long the leading car took for that stretch just now.</summary>
    SameClassPass = 2,
    /// <summary>iRacing's reference profile of the trailing car's class (CarIdxEstTime), learned per track position.</summary>
    ClassReference = 3,
    /// <summary>
    /// The trailing car's class has not been where the leading car is yet (race start): the leading car's class
    /// profile over the stretch, scaled to the trailing class's reference lap time. Rough.
    /// </summary>
    ScaledClassReference = 4,
    /// <summary>Distance × the class reference lap time: assumes one constant speed around the whole lap. Rough.</summary>
    Distance = 5
}

/// <summary>A relative interval: seconds the trailing car needs to reach the point where the leading car is now.</summary>
public readonly struct RelativeGap
{
    public readonly float Seconds;
    public readonly RelativeGapSource Source;
    /// <summary>
    /// The prediction's assumption does not hold right now (the trailing car is stopped, on pit road or much slower
    /// than it drove there last lap) or the source is <see cref="RelativeGapSource.Distance"/>: show it as rough.
    /// </summary>
    public readonly bool Rough;

    public RelativeGap(float seconds, RelativeGapSource source, bool rough)
    {
        Seconds = seconds;
        Source = source;
        Rough = rough;
    }
}

/// <summary>One car as the relative model needs it.</summary>
public readonly record struct GapCar(int Idx, int ClassId, float ClassLap, float Pct, bool OnPitRoad);

/// <summary>
/// The relative interval between two cars near each other on track: the time the TRAILING car will need to reach
/// the point where the LEADING car is now. That is exactly the interval a timing loop at the leading car's current
/// position will measure once the trailing car gets there, so every prediction can be checked afterwards — the
/// tests do that against the simulator's own car motion (never against this code or iRacing's EstTime).
///
/// It is predicted from the best data available for that stretch, in this order:
/// <list type="number">
/// <item><see cref="RelativeGapSource.OwnLap"/>: the trailing car's own clean pass over the same stretch one lap
/// ago (<see cref="RaceTimingTracker.TryCleanPassSeconds"/>): its own speed profile, driver and car.</item>
/// <item><see cref="RelativeGapSource.SameClassPass"/>: both cars in one class — how long the leading car took for
/// the stretch just now (= how long ago it was where the trailing car is).</item>
/// <item><see cref="RelativeGapSource.ClassReference"/>: iRacing documents CarIdxEstTime as the "estimated time to
/// reach current location on track" for the car's class, so the EstTime values seen at each track position by the
/// cars of one class form that class's time-vs-position profile; the travel time between two points is the
/// difference of the profile at the two points. Values of different classes are never mixed: a GTP and a GT3 at the
/// same spot have different EstTime, and converting one into the other's time base by the ratio of the lap times
/// (what ApexHUD did up to v1.3) is wrong by seconds wherever the classes are fast in different places.</item>
/// <item><see cref="RelativeGapSource.ScaledClassReference"/>: the trailing car's class has not been at the leading
/// car's position yet (the first part of a race): the leading car's class profile over the stretch, scaled by the
/// ratio of the reference lap times. Both classes slow down for the same corners, so this beats a constant speed,
/// but their profiles differ: rough.</item>
/// <item><see cref="RelativeGapSource.Distance"/>: wrapped distance × the class reference lap time. Rough.</item>
/// </list>
/// The trailing car's speed right now is never extrapolated ("distance / current speed" explodes for slow or stopped
/// cars). Instead the interval is flagged <see cref="RelativeGap.Rough"/> when the trailing car does not drive as the
/// prediction assumes: stopped, on pit road, or at less than half the speed it had at that point last lap.
/// </summary>
public sealed class RelativeGapModel
{
    public const int ProfileBins = 1000;
    private const int MaxClasses = 16;
    /// <summary>Furthest a missing profile point is bridged by interpolation (bins on each side).</summary>
    private const int MaxBridgeBins = 8;
    /// <summary>Stationary for this long = stopped (seconds).</summary>
    public const double StoppedSeconds = 1.0;
    /// <summary>Taking more than this many times as long as last lap over the last few metres = much slower than last lap.</summary>
    public const double SlowFactor = 2.0;
    /// <summary>Stretch (laps) over which the current speed is compared with last lap's (≈ 20 m on a 5 km track).</summary>
    private const double SpeedWindowLaps = 0.004;

    private readonly RaceTimingTracker _timing;
    private readonly Dictionary<int, ClassProfile> _profiles = new();

    private sealed class ClassProfile
    {
        public readonly float[] Pct = new float[ProfileBins];
        public readonly float[] Est = new float[ProfileBins];
        public float Lap;
        public ClassProfile() => Array.Fill(Pct, float.NaN);
    }

    public RelativeGapModel(RaceTimingTracker timing) => _timing = timing;

    /// <summary>Profile points learned so far for a class (diagnostics / tests).</summary>
    public int ProfilePoints(int classId)
    {
        if (!_profiles.TryGetValue(classId, out var p)) return 0;
        int n = 0;
        foreach (float x in p.Pct) if (!float.IsNaN(x)) n++;
        return n;
    }

    public void Reset() => _profiles.Clear();

    /// <summary>
    /// Feeds one car's CarIdxEstTime at its CarIdxLapDistPct. Values that do not roughly agree with the position
    /// (0 / stale values iRacing reports for cars being reset) are ignored.
    /// </summary>
    public void Learn(int classId, float classLap, float pct, float est)
    {
        if (!(classLap > 1f) || !float.IsFinite(classLap) || !(pct >= 0f && pct < 1f) || !IsEstConsistent(pct, est, classLap))
            return;
        // Keep the profile continuous in position: EstTime may wrap at the line a tick before or after LapDistPct
        if (pct > 0.5f && est < classLap * 0.25f) est += classLap;
        else if (pct < 0.5f && est > classLap * 0.75f) est -= classLap;
        if (!_profiles.TryGetValue(classId, out var p))
        {
            if (_profiles.Count >= MaxClasses) return;
            _profiles[classId] = p = new ClassProfile();
        }
        if (p.Lap != classLap)
        {
            Array.Fill(p.Pct, float.NaN); // another reference lap (track or car class changed): start again
            p.Lap = classLap;
        }
        int b = Math.Min(ProfileBins - 1, (int)(pct * ProfileBins));
        p.Pct[b] = pct;
        p.Est[b] = est;
    }

    /// <summary>EstTime must roughly agree with the position (iRacing reports 0 / stale values for cars being reset).</summary>
    public static bool IsEstConsistent(float pct, float est, float classLap)
    {
        if (!(est > 0f) || !float.IsFinite(est) || !(pct >= 0f) || !(classLap > 1f)) return false;
        float diff = Math.Abs(est - pct * classLap);
        diff = Math.Min(diff, Math.Abs(classLap - diff)); // across S/F
        return diff <= classLap * 0.2f;
    }

    /// <summary>Travel time between two track positions on the reference profile of one class.</summary>
    public bool TryClassTravel(int classId, double fromPct, double toPct, out double seconds)
    {
        seconds = 0;
        if (!_profiles.TryGetValue(classId, out var p) || !(p.Lap > 1f)) return false;
        if (!TryEstAt(p, fromPct, out double a) || !TryEstAt(p, toPct, out double b)) return false;
        double s = b - a;
        if (toPct < fromPct) s += p.Lap; // across the line
        if (s < 0 || s > p.Lap * 0.6) return false;
        seconds = s;
        return true;
    }

    private static bool TryEstAt(ClassProfile p, double pct, out double est)
    {
        est = 0;
        if (!(pct >= 0 && pct < 1)) return false;
        int b = Math.Min(ProfileBins - 1, (int)(pct * ProfileBins));
        if (!TryNeighbour(p, b, pct, -1, out double p0, out double e0) || !TryNeighbour(p, b, pct, +1, out double p1, out double e1))
            return false;
        est = p1 > p0 ? e0 + (pct - p0) / (p1 - p0) * (e1 - e0) : e0;
        return true;
    }

    /// <summary>Nearest learned point at or below (<paramref name="dir"/> −1) / at or above (+1) <paramref name="pct"/>.</summary>
    private static bool TryNeighbour(ClassProfile p, int bin, double pct, int dir, out double at, out double est)
    {
        for (int k = 0; k <= MaxBridgeBins; k++)
        {
            int b = bin + dir * k;
            int wrap = b < 0 ? -1 : b >= ProfileBins ? 1 : 0;
            b -= wrap * ProfileBins;
            float x = p.Pct[b];
            if (float.IsNaN(x)) continue;
            at = x + wrap;
            est = p.Est[b] + wrap * (double)p.Lap;
            if (dir < 0 ? at <= pct : at >= pct) return true;
        }
        at = est = 0;
        return false;
    }

    /// <param name="dLaps">Wrapped distance from the trailing car forward to the leading car, laps (0 ≤ d ≤ 0.5).</param>
    public RelativeGap Predict(GapCar trailer, GapCar leader, double dLaps)
    {
        if (!(dLaps >= 0) || dLaps > 0.5) return default;
        bool tracked = _timing.TryProgress(trailer.Idx, out double pt, out double now);
        bool rough = trailer.OnPitRoad
            || (_timing.TrySecondsStationary(trailer.Idx, out double still) && still >= StoppedSeconds)
            || (tracked && SlowerThanLastLap(trailer.Idx, pt, now));

        if (tracked && _timing.TryCleanPassSeconds(trailer.Idx, pt - 1, pt - 1 + dLaps, out double own))
            return new RelativeGap((float)own, RelativeGapSource.OwnLap, rough);

        if (trailer.ClassId == leader.ClassId && _timing.TryProgress(leader.Idx, out double pl, out _)
            && _timing.TryCleanPassSeconds(leader.Idx, pl - dLaps, pl, out double lead))
            return new RelativeGap((float)lead, RelativeGapSource.SameClassPass, rough);

        if (TryClassTravel(trailer.ClassId, trailer.Pct, leader.Pct, out double cls))
            return new RelativeGap((float)cls, RelativeGapSource.ClassReference, rough);

        if (trailer.ClassId != leader.ClassId && trailer.ClassLap > 1f && leader.ClassLap > 1f
            && TryClassTravel(leader.ClassId, trailer.Pct, leader.Pct, out double other))
            return new RelativeGap((float)(other * trailer.ClassLap / leader.ClassLap), RelativeGapSource.ScaledClassReference, true);

        float lap = trailer.ClassLap > 1f ? trailer.ClassLap : leader.ClassLap;
        return lap > 1f && float.IsFinite(lap)
            ? new RelativeGap((float)(dLaps * lap), RelativeGapSource.Distance, true)
            : default;
    }

    /// <summary>The last few metres took more than <see cref="SlowFactor"/> times as long as the same metres last lap.</summary>
    private bool SlowerThanLastLap(int idx, double progress, double now)
    {
        if (!_timing.TryTimeAt(idx, progress - SpeedWindowLaps, out double t)) return false;
        if (!_timing.TryCleanPassSeconds(idx, progress - 1 - SpeedWindowLaps, progress - 1, out double before)) return false;
        return now - t > before * SlowFactor;
    }
}
