using System.Collections.ObjectModel;

namespace ApexHUD.Core.Telemetry.TrackMap;

public enum TrackMapLapOutcome
{
    /// <summary>Nothing finished on this sample.</summary>
    None = 0,
    /// <summary>A clean lap was merged: <see cref="TrackMapRecorder.Map"/> changed (save it).</summary>
    Accepted = 1,
    /// <summary>The candidate lap was dropped; <see cref="TrackMapRecorder.LastResult"/> says why.</summary>
    Rejected = 2
}

public enum TrackMapRejectReason
{
    None = 0,
    /// <summary>Car left the world (garage, menus, reset, LapDistPct −1).</summary>
    NotInWorld,
    OffTrack,
    PitRoad,
    Towed,
    /// <summary>Non-finite or impossible value (speed, heading, lap fraction, tow time).</summary>
    BadSample,
    /// <summary>More than <see cref="TrackMapRecorderOptions.MaxSampleGapSeconds"/> between samples.</summary>
    TimeGap,
    /// <summary>SessionTime went backwards (new session, replay).</summary>
    TimeReversed,
    /// <summary>LapDistPct jumped more than <see cref="TrackMapRecorderOptions.MaxPctJump"/> in one step (reset/teleport).</summary>
    LapDistJump,
    /// <summary>Lap fraction went backwards (spin, reversing, crossing the line the wrong way).</summary>
    WentBackwards,
    /// <summary>Lap counter decreased or skipped (iRacing restarts it after a car reset).</summary>
    LapCounterJump,
    /// <summary>Slip angle beyond <see cref="TrackMapRecorderOptions.MaxSlipRadians"/> (needs VelocityX/Y).</summary>
    Spin,
    TooShort,
    /// <summary>Less than <see cref="TrackMapRecorderOptions.MinCoverage"/> of the lap was covered by forward progress.</summary>
    IncompleteCoverage,
    /// <summary>Driven length implausible or too far from the session track length.</summary>
    LengthOutOfRange,
    /// <summary>End point too far from the start point (dead reckoning did not close).</summary>
    ClosureTooLarge,
    /// <summary>Clean on its own but disagrees with the other laps (the consensus kept the others).</summary>
    InconsistentWithMap,
    /// <summary>The averaged outline failed map validation.</summary>
    InvalidGeometry
}

/// <summary>
/// Result of the most recent candidate lap. Metric fields are NaN when the lap was dropped before being measured.
/// <paramref name="EndSessionTime"/> is the SessionTime of the sample that ended the lap (it identifies the lap:
/// irsdk Lap numbers repeat after a car reset). <paramref name="DeviationMeters"/> is the RMS distance from the
/// consensus lap (0 when the lap is the consensus itself).
/// </summary>
public readonly record struct TrackMapLapResult(
    TrackMapLapOutcome Outcome,
    TrackMapRejectReason Reason,
    int Lap,
    double EndSessionTime,
    double LengthMeters,
    double ClosureErrorMeters,
    double Coverage,
    double DeviationMeters);

/// <summary>A lap averaged into a map: irsdk Lap at mid-lap and the SessionTime of its closing S/F crossing (−1/NaN for a seed map).</summary>
public readonly record struct TrackMapLapRef(int Lap, double EndSessionTime);

/// <summary>Thresholds of <see cref="TrackMapRecorder"/>. Defaults were checked against real iRacing laps (see TrackMapRealDataTests).</summary>
public sealed record TrackMapRecorderOptions
{
    /// <summary>Equal lap-fraction bins of the produced map.</summary>
    public int Bins { get; init; } = TrackMapData.DefaultBins;
    /// <summary>Samples further apart than this break the lap (dt &lt;= 0 is never integrated).</summary>
    public double MaxSampleGapSeconds { get; init; } = 0.25;
    /// <summary>Largest LapDistPct step between consecutive samples (except the S/F wrap). 2 % of a lap in one frame is a teleport.</summary>
    public double MaxPctJump { get; init; } = 0.02;
    /// <summary>How far the lap fraction may fall back below its running maximum before the lap is dropped.</summary>
    public double BackwardTolerance { get; init; } = 0.002;
    /// <summary>Fraction of [0, 1) that must be covered by forward progress.</summary>
    public double MinCoverage { get; init; } = 0.99;
    /// <summary>A forward step larger than this (lap fraction) counts as a hole unless the driven distance explains it.</summary>
    public double CoverageMaxStep { get; init; } = 0.005;
    /// <summary>Closure error (end vs start point) must stay below this fraction of the driven length.</summary>
    public double MaxClosureRatio { get; init; } = 0.03;
    public double MinLapLengthMeters { get; init; } = 150;
    public double MaxLapLengthMeters { get; init; } = 40_000;
    /// <summary>
    /// Allowed relative difference between the driven length and the session track length (when known).
    /// Real clean laps measured 99.2–100.8 % of the official length on 15 tracks (racing line vs centre line, elevation).
    /// </summary>
    public double MaxLengthDeviation { get; init; } = 0.05;
    /// <summary>Slip angle that marks a spin/slide (only evaluated when VelocityX/Y are fed).</summary>
    public double MaxSlipRadians { get; init; } = 0.5;
    public double MinSlipSpeed { get; init; } = 8;
    /// <summary>Speeds above this are treated as garbage, m/s.</summary>
    public double MaxSpeed { get; init; } = 200;
    /// <summary>
    /// A fed pitch beyond this is a crash or a flip, not a slope (the steepest real climbs are ~10°; clean laps
    /// measured |pitch| p99 2.4–7.6°): such samples are not trusted.
    /// </summary>
    public double MaxPitchRadians { get; init; } = 0.5;
    /// <summary>The map is complete (recording stops) once this many mutually consistent laps are averaged.</summary>
    public int TargetLaps { get; init; } = 5;
    /// <summary>Clean laps kept in memory for the consensus.</summary>
    public int MaxStoredLaps { get; init; } = 8;
    /// <summary>
    /// Two laps agree when their RMS distance is below max(ConsistencyMinMeters, ConsistencyRatio × lap length).
    /// Real clean laps of the same driver differ by 0.5–4.5 m RMS (different lines, traffic on ovals).
    /// </summary>
    public double ConsistencyMinMeters { get; init; } = 10;
    public double ConsistencyRatio { get; init; } = 0.001;
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;
}

/// <summary>
/// Learns a track outline from the PLAYER car's own clean laps by dead reckoning (iRacing exposes no world
/// coordinates): x += v·sin(heading)·dt, y += v·cos(heading)·dt with the real dt from SessionTime, heading =
/// YawNorth (minus the slip angle when VelocityX/Y are fed) and v = Speed (times cos(Pitch) when Pitch is fed:
/// the horizontal part of the 3-D speed). Each lap runs from S/F crossing to S/F crossing and
/// is accepted only if it is clean (on track the whole lap, no pit road, no tow, no LapDistPct jump, no going
/// backwards, ≥ 99 % forward coverage, plausible length, closure error &lt; 3 % of the driven length). The closure
/// error is spread linearly over the lap, the lap is resampled onto equal lap-fraction bins, centred, and merged
/// with the other clean laps by consensus (largest group of mutually consistent laps, averaged bin by bin).
/// Nothing geometric is assumed about the layout, so crossing/overlapping sections cannot break it.
/// Not thread-safe: feed it from one thread. <see cref="Map"/> is immutable and may be read from anywhere.
/// </summary>
public sealed class TrackMapRecorder
{
    private readonly record struct LapPoint(double U, double X, double Y, double D);

    private sealed class LapEntry
    {
        public required TrackMapPoint[] Points { get; init; }
        public required double Weight { get; init; }
        public required double ClosureMeters { get; init; }
        public required double LengthMeters { get; init; }
        public required TrackMapLapRef Ref { get; init; }
        public double ClosureRatio => LengthMeters > 0 ? ClosureMeters / LengthMeters : 0;
    }

    private const int MinLapSamples = 20;

    private readonly TrackMapRecorderOptions _o;
    private readonly List<LapPoint> _lap = new(8192);
    private readonly List<LapEntry> _entries = new();
    private readonly DateTime _createdUtc;

    // Integration state (continuous across laps; each lap is re-centred, so the absolute origin is irrelevant)
    private bool _hasPrev;
    private double _prevTime;
    private float _prevPct;
    private int _prevLap;
    private TrackMapRejectReason _prevReason;
    private bool _prevKinematicsOk;
    private double _prevVe, _prevVn, _prevSpeed;
    private double _x, _y, _dist;

    // Candidate lap
    private bool _lapActive;
    private double _lapMaxU;
    private int _lapNumber = -1;

    public TrackMapRecorder(int trackId, string? trackConfig, double trackLengthMeters = 0,
        TrackMapData? seed = null, TrackMapRecorderOptions? options = null)
    {
        _o = options ?? new TrackMapRecorderOptions();
        if (trackId <= 0) throw new ArgumentOutOfRangeException(nameof(trackId), "a learned map needs a known track id");
        if (_o.Bins < TrackMapData.MinBins || _o.Bins > TrackMapData.MaxBins) throw new ArgumentOutOfRangeException(nameof(options), "bins");
        TrackId = trackId;
        TrackConfig = trackConfig ?? "";
        TrackLengthMeters = double.IsFinite(trackLengthMeters) && trackLengthMeters > 0 ? trackLengthMeters : 0;
        _createdUtc = _o.TimeProvider.GetUtcNow().UtcDateTime;
        UsedLaps = Array.Empty<TrackMapLapRef>();

        if (seed != null && seed.TrackId == trackId && string.Equals(seed.TrackConfig, TrackConfig, StringComparison.OrdinalIgnoreCase))
        {
            // Continue from a stored map: it votes in the consensus with the weight of the laps it was built from
            var pts = new TrackMapPoint[_o.Bins];
            var src = seed.PointSpan;
            for (int k = 0; k < pts.Length; k++)
                pts[k] = TrackMapData.Interpolate(src, (double)k / pts.Length);
            Center(pts);
            var seedRef = new TrackMapLapRef(-1, double.NaN);
            _entries.Add(new LapEntry
            {
                Points = pts,
                Weight = Math.Max(1, seed.Quality.LapsUsed),
                ClosureMeters = seed.Quality.ClosureErrorMeters,
                LengthMeters = seed.Quality.LapLengthMeters > 0 ? seed.Quality.LapLengthMeters : seed.PerimeterMeters,
                Ref = seedRef
            });
            Map = seed;
            SeedUsed = true;
            _createdUtc = seed.CreatedUtc;
            UsedLaps = new ReadOnlyCollection<TrackMapLapRef>(new[] { seedRef });
            IsComplete = seed.Quality.LapsUsed >= _o.TargetLaps;
        }
    }

    public int TrackId { get; }
    public string TrackConfig { get; }
    public double TrackLengthMeters { get; }
    public TrackMapRecorderOptions Options => _o;

    /// <summary>Current best map (null until the first clean lap unless a seed was given). Immutable.</summary>
    public TrackMapData? Map { get; private set; }
    /// <summary>True when the seed map was accepted as the starting point.</summary>
    public bool SeedUsed { get; }
    /// <summary>Enough consistent laps: further samples are ignored (no work, no saves).</summary>
    public bool IsComplete { get; private set; }
    /// <summary>A candidate lap is being recorded (started at a clean S/F crossing).</summary>
    public bool IsRecordingLap => _lapActive;
    /// <summary>0..1 progress of the candidate lap (0 when none).</summary>
    public double CurrentLapProgress => _lapActive ? Math.Clamp(_lapMaxU, 0.0, 1.0) : 0.0;
    public TrackMapLapResult LastResult { get; private set; }
    public int LapsAccepted { get; private set; }
    public int LapsRejected { get; private set; }
    /// <summary>Laps averaged into <see cref="Map"/>.</summary>
    public IReadOnlyList<TrackMapLapRef> UsedLaps { get; private set; }
    /// <summary>Centred, closure-corrected bins of the latest lap that passed the per-lap checks (diagnostics/tests).</summary>
    public IReadOnlyList<TrackMapPoint>? LastLapPoints { get; private set; }

    /// <summary>Forgets the integration state and any candidate lap (session change). Learned laps are kept.</summary>
    public void Reset()
    {
        _hasPrev = false;
        _lapActive = false;
        _lap.Clear();
    }

    /// <summary>Feeds one sample. Returns <see cref="TrackMapLapOutcome.Accepted"/> when <see cref="Map"/> changed.</summary>
    public TrackMapLapOutcome Add(in TrackMapSample s)
    {
        if (IsComplete) return TrackMapLapOutcome.None;

        var outcome = TrackMapLapOutcome.None;
        if (!double.IsFinite(s.SessionTime))
        {
            outcome = Abort(TrackMapRejectReason.BadSample, s);
            _hasPrev = false;
            return outcome;
        }

        if (_hasPrev)
        {
            double gap = s.SessionTime - _prevTime;
            if (gap == 0) return TrackMapLapOutcome.None; // duplicate frame or paused sim: nothing to integrate
            if (gap < 0 || gap > _o.MaxSampleGapSeconds)
            {
                outcome = Abort(gap < 0 ? TrackMapRejectReason.TimeReversed : TrackMapRejectReason.TimeGap, s);
                _hasPrev = false; // never integrate across a gap: restart from this sample
            }
        }

        var reason = Classify(s, out bool kinematicsOk, out double ve, out double vn);
        if (!_hasPrev)
        {
            Remember(s, reason, kinematicsOk, ve, vn);
            return outcome;
        }

        double dt = s.SessionTime - _prevTime;
        double px = _x, py = _y, pd = _dist;
        if (kinematicsOk && _prevKinematicsOk)
        {
            // Trapezoid on the world velocity components (wrap-safe, unlike averaging angles)
            _x += 0.5 * (_prevVe + ve) * dt;
            _y += 0.5 * (_prevVn + vn) * dt;
            _dist += 0.5 * (_prevSpeed + s.Speed) * dt;
        }

        if (reason != TrackMapRejectReason.None)
        {
            outcome = Strongest(outcome, Abort(reason, s));
        }
        else if (_prevReason != TrackMapRejectReason.None)
        {
            // Just became usable (left the pits, rejoined...): a lap can only start at a clean S/F crossing
        }
        else if (s.Lap < _prevLap || s.Lap > _prevLap + 1)
        {
            outcome = Strongest(outcome, Abort(TrackMapRejectReason.LapCounterJump, s));
        }
        else
        {
            outcome = Strongest(outcome, Progress(s, px, py, pd));
        }

        Remember(s, reason, kinematicsOk, ve, vn);
        return outcome;
    }

    /// <summary>Lap-fraction bookkeeping for two consecutive clean samples (previous one in the _prev* fields).</summary>
    private TrackMapLapOutcome Progress(in TrackMapSample s, double px, double py, double pd)
    {
        double p0 = _prevPct, p1 = s.LapDistPct;
        bool crossing = p0 > 0.9 && p1 < 0.1;
        if (!crossing && p0 < 0.1 && p1 > 0.9)
            return Abort(TrackMapRejectReason.WentBackwards, s); // over the line the wrong way

        double du = crossing ? p1 + 1.0 - p0 : p1 - p0;
        if (Math.Abs(du) > _o.MaxPctJump)
            return Abort(TrackMapRejectReason.LapDistJump, s);

        var outcome = TrackMapLapOutcome.None;
        if (crossing)
        {
            if (_lapActive)
            {
                Append(p1 + 1.0, _x, _y, _dist);
                outcome = FinishLap(s.SessionTime);
            }
            StartLap(p0 - 1.0, px, py, pd, p1, _x, _y, _dist);
        }
        else if (_lapActive)
        {
            if (p1 < _lapMaxU - _o.BackwardTolerance)
                return Abort(TrackMapRejectReason.WentBackwards, s);
            Append(p1, _x, _y, _dist);
            if (_lapNumber < 0 && p1 >= 0.5) _lapNumber = s.Lap; // Lap may lag the pct wrap by a tick: read it mid-lap
        }
        return outcome;
    }

    private TrackMapRejectReason Classify(in TrackMapSample s, out bool kinematicsOk, out double ve, out double vn)
    {
        ve = 0;
        vn = 0;
        kinematicsOk = float.IsFinite(s.Speed) && s.Speed >= 0 && s.Speed <= _o.MaxSpeed && float.IsFinite(s.YawNorth)
            && !(Math.Abs(s.Pitch) > _o.MaxPitchRadians); // NaN = pitch not fed (fine); ±∞ or a flip = not trusted
        double slip = 0;
        bool hasSlip = false;
        if (kinematicsOk)
        {
            double heading = s.YawNorth;
            if (float.IsFinite(s.VelocityX) && float.IsFinite(s.VelocityY))
            {
                double vx = s.VelocityX, vy = s.VelocityY;
                if (vx * vx + vy * vy > 0.25)
                {
                    // VelocityY is positive to the left and YawNorth turns clockwise: travel direction = heading − slip
                    slip = Math.Atan2(vy, vx);
                    heading -= slip;
                    hasSlip = true;
                }
            }
            // Speed is 3-D: on a slope only Speed·cos(Pitch) is covered over the ground (the driven length stays 3-D)
            double horizontal = float.IsFinite(s.Pitch) ? s.Speed * Math.Cos(s.Pitch) : s.Speed;
            ve = horizontal * Math.Sin(heading);
            vn = horizontal * Math.Cos(heading);
        }

        if (float.IsNaN(s.TowTime)) return TrackMapRejectReason.BadSample;
        if (s.TowTime > 0) return TrackMapRejectReason.Towed;
        if (!s.IsOnTrack || s.TrackSurface == -1) return TrackMapRejectReason.NotInWorld;
        if (!float.IsFinite(s.LapDistPct) || s.LapDistPct > 1.0001f) return TrackMapRejectReason.BadSample;
        if (s.LapDistPct < 0) return TrackMapRejectReason.NotInWorld;
        if (!kinematicsOk) return TrackMapRejectReason.BadSample;
        if (s.OnPitRoad || s.TrackSurface is 1 or 2) return TrackMapRejectReason.PitRoad;
        if (s.TrackSurface == 0) return TrackMapRejectReason.OffTrack;
        if (s.TrackSurface != 3) return TrackMapRejectReason.BadSample;
        if (hasSlip && s.Speed >= _o.MinSlipSpeed && Math.Abs(slip) > _o.MaxSlipRadians) return TrackMapRejectReason.Spin;
        return TrackMapRejectReason.None;
    }

    private void Remember(in TrackMapSample s, TrackMapRejectReason reason, bool kinematicsOk, double ve, double vn)
    {
        _hasPrev = true;
        _prevTime = s.SessionTime;
        _prevPct = s.LapDistPct;
        _prevLap = s.Lap;
        _prevReason = reason;
        _prevKinematicsOk = kinematicsOk;
        _prevVe = ve;
        _prevVn = vn;
        _prevSpeed = kinematicsOk ? s.Speed : 0;
    }

    private void StartLap(double u0, double x0, double y0, double d0, double u1, double x1, double y1, double d1)
    {
        _lap.Clear();
        _lap.Add(new LapPoint(u0, x0, y0, d0));
        _lapMaxU = u0;
        Append(u1, x1, y1, d1);
        _lapActive = true;
        _lapNumber = -1;
    }

    private void Append(double u, double x, double y, double d)
    {
        // Keep u strictly increasing: a stationary car or a tiny slide back (within tolerance) adds nothing
        if (u <= _lapMaxU) return;
        _lap.Add(new LapPoint(u, x, y, d));
        _lapMaxU = u;
    }

    private TrackMapLapOutcome Abort(TrackMapRejectReason reason, in TrackMapSample s)
    {
        if (!_lapActive) return TrackMapLapOutcome.None;
        _lapActive = false;
        _lap.Clear();
        var r = new TrackMapLapRef(_lapNumber >= 0 ? _lapNumber : s.Lap, s.SessionTime);
        return Reject(reason, r, double.NaN, double.NaN, double.NaN, double.NaN);
    }

    private TrackMapLapOutcome Reject(TrackMapRejectReason reason, TrackMapLapRef lap, double length, double closure, double coverage, double deviation)
    {
        LapsRejected++;
        LastResult = new TrackMapLapResult(TrackMapLapOutcome.Rejected, reason, lap.Lap, lap.EndSessionTime, length, closure, coverage, deviation);
        return TrackMapLapOutcome.Rejected;
    }

    private TrackMapLapOutcome FinishLap(double endTime)
    {
        _lapActive = false;
        var lapRef = new TrackMapLapRef(_lapNumber, endTime);
        var pts = _lap;
        if (pts.Count < MinLapSamples || pts[0].U > 0 || pts[^1].U < 1)
            return Reject(TrackMapRejectReason.TooShort, lapRef, double.NaN, double.NaN, double.NaN, double.NaN);

        double coverage = Coverage(pts);
        int j = 0;
        var start = At(pts, 0.0, ref j);
        var end = At(pts, 1.0, ref j);
        double length = end.D - start.D;
        double cx = end.X - start.X, cy = end.Y - start.Y;
        double closure = Math.Sqrt(cx * cx + cy * cy);

        if (coverage < _o.MinCoverage)
            return Reject(TrackMapRejectReason.IncompleteCoverage, lapRef, length, closure, coverage, double.NaN);
        if (!(length >= _o.MinLapLengthMeters && length <= _o.MaxLapLengthMeters)
            || (TrackLengthMeters > 0 && Math.Abs(length / TrackLengthMeters - 1.0) > _o.MaxLengthDeviation))
            return Reject(TrackMapRejectReason.LengthOutOfRange, lapRef, length, closure, coverage, double.NaN);
        if (closure >= _o.MaxClosureRatio * length)
            return Reject(TrackMapRejectReason.ClosureTooLarge, lapRef, length, closure, coverage, double.NaN);

        // Resample onto equal lap-fraction bins and spread the closure error linearly along the lap
        var bins = new TrackMapPoint[_o.Bins];
        j = 0;
        for (int k = 0; k < bins.Length; k++)
        {
            double u = (double)k / bins.Length;
            var p = At(pts, u, ref j);
            bins[k] = new TrackMapPoint(p.X - u * cx, p.Y - u * cy);
        }
        Center(bins);
        LastLapPoints = new ReadOnlyCollection<TrackMapPoint>(bins);

        return Merge(new LapEntry { Points = bins, Weight = 1, ClosureMeters = closure, LengthMeters = length, Ref = lapRef }, coverage);
    }

    /// <summary>Share of [0, 1) covered by forward steps that are small or explained by the driven distance.</summary>
    private double Coverage(List<LapPoint> pts)
    {
        double covered = 0;
        for (int i = 1; i < pts.Count; i++)
        {
            var a = pts[i - 1];
            var b = pts[i];
            double lo = Math.Max(a.U, 0.0), hi = Math.Min(b.U, 1.0);
            if (hi <= lo) continue;
            double step = b.U - a.U;
            bool ok = step <= _o.CoverageMaxStep
                || (TrackLengthMeters > 0 && step * TrackLengthMeters <= 2.0 * (b.D - a.D) + 2.0);
            if (ok) covered += hi - lo;
        }
        return covered;
    }

    private static LapPoint At(List<LapPoint> pts, double u, ref int j)
    {
        while (j + 2 < pts.Count && pts[j + 1].U <= u) j++;
        var a = pts[j];
        var b = pts[j + 1];
        double t = Math.Clamp((u - a.U) / (b.U - a.U), 0.0, 1.0);
        return new LapPoint(u, a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t, a.D + (b.D - a.D) * t);
    }

    private TrackMapLapOutcome Merge(LapEntry entry, double coverage)
    {
        _entries.Add(entry);
        int n = _entries.Count;
        int newIdx = n - 1;

        double wSum = 0, lenSum = 0;
        foreach (var e in _entries) { wSum += e.Weight; lenSum += e.Weight * e.LengthMeters; }
        double threshold = Math.Max(_o.ConsistencyMinMeters, _o.ConsistencyRatio * (lenSum / wSum));

        var rms = new double[n, n];
        for (int a = 0; a < n; a++)
            for (int b = a + 1; b < n; b++)
                rms[a, b] = rms[b, a] = Rms(_entries[a].Points, _entries[b].Points);

        // Consensus: the lap supported by the largest total weight of laps within the threshold (ties: better closure)
        int best = 0;
        double bestSupport = -1;
        for (int a = 0; a < n; a++)
        {
            double support = 0;
            for (int b = 0; b < n; b++)
                if (rms[a, b] <= threshold) support += _entries[b].Weight;
            if (support > bestSupport + 1e-9
                || (Math.Abs(support - bestSupport) <= 1e-9 && _entries[a].ClosureRatio < _entries[best].ClosureRatio))
            {
                best = a;
                bestSupport = support;
            }
        }

        var cluster = new List<int>();
        for (int b = 0; b < n; b++)
            if (rms[best, b] <= threshold) cluster.Add(b);

        double deviation = newIdx == best ? 0 : rms[best, newIdx];
        TrackMapLapOutcome outcome;
        if (!cluster.Contains(newIdx))
        {
            outcome = Reject(TrackMapRejectReason.InconsistentWithMap, entry.Ref, entry.LengthMeters, entry.ClosureMeters, coverage, deviation);
        }
        else if (!TryBuildMap(cluster, out var map, out var usedLaps))
        {
            _entries.RemoveAt(newIdx);
            return Reject(TrackMapRejectReason.InvalidGeometry, entry.Ref, entry.LengthMeters, entry.ClosureMeters, coverage, deviation);
        }
        else
        {
            Map = map;
            UsedLaps = usedLaps;
            LapsAccepted++;
            LastResult = new TrackMapLapResult(TrackMapLapOutcome.Accepted, TrackMapRejectReason.None, entry.Ref.Lap,
                entry.Ref.EndSessionTime, entry.LengthMeters, entry.ClosureMeters, coverage, deviation);
            outcome = TrackMapLapOutcome.Accepted;
        }

        double clusterWeight = 0;
        foreach (int c in cluster) clusterWeight += _entries[c].Weight;
        IsComplete = clusterWeight >= _o.TargetLaps;

        // Bounded memory: drop the oldest laps outside the consensus first
        if (_entries.Count > _o.MaxStoredLaps)
        {
            var keep = new HashSet<LapEntry>(cluster.Select(c => _entries[c]));
            for (int i = 0; i < _entries.Count && _entries.Count > _o.MaxStoredLaps; i++)
            {
                if (keep.Contains(_entries[i])) continue;
                _entries.RemoveAt(i);
                i--;
            }
            while (_entries.Count > _o.MaxStoredLaps) _entries.RemoveAt(0);
        }
        return outcome;
    }

    private bool TryBuildMap(List<int> cluster, out TrackMapData? map, out IReadOnlyList<TrackMapLapRef> usedLaps)
    {
        int bins = _o.Bins;
        var mean = new TrackMapPoint[bins];
        double w = 0, closure = 0, closureRatio = 0, length = 0;
        var laps = new List<TrackMapLapRef>();
        foreach (int c in cluster)
        {
            var e = _entries[c];
            w += e.Weight;
            closure += e.Weight * e.ClosureMeters;
            closureRatio += e.Weight * e.ClosureRatio;
            length += e.Weight * e.LengthMeters;
            laps.Add(e.Ref);
        }
        for (int k = 0; k < bins; k++)
        {
            double sx = 0, sy = 0;
            foreach (int c in cluster)
            {
                var e = _entries[c];
                sx += e.Weight * e.Points[k].X;
                sy += e.Weight * e.Points[k].Y;
            }
            mean[k] = new TrackMapPoint(sx / w, sy / w);
        }

        double spread = 0;
        foreach (int c in cluster)
        {
            double r = Rms(_entries[c].Points, mean);
            spread += _entries[c].Weight * r * r;
        }

        var quality = new TrackMapQuality
        {
            LapsUsed = (int)Math.Round(w),
            ClosureErrorMeters = closure / w,
            ClosureErrorRatio = closureRatio / w,
            LapLengthMeters = length / w,
            LapSpreadMeters = Math.Sqrt(spread / w)
        };
        var now = _o.TimeProvider.GetUtcNow().UtcDateTime;
        bool ok = TrackMapData.TryCreate(TrackId, TrackConfig, TrackLengthMeters, mean, quality, _createdUtc, now, out map, out _);
        usedLaps = new ReadOnlyCollection<TrackMapLapRef>(laps);
        return ok;
    }

    private static double Rms(TrackMapPoint[] a, TrackMapPoint[] b)
    {
        double s = 0;
        for (int k = 0; k < a.Length; k++)
        {
            double dx = a[k].X - b[k].X, dy = a[k].Y - b[k].Y;
            s += dx * dx + dy * dy;
        }
        return Math.Sqrt(s / a.Length);
    }

    private static void Center(TrackMapPoint[] pts)
    {
        double cx = 0, cy = 0;
        foreach (var p in pts) { cx += p.X; cy += p.Y; }
        cx /= pts.Length;
        cy /= pts.Length;
        for (int k = 0; k < pts.Length; k++) pts[k] = new TrackMapPoint(pts[k].X - cx, pts[k].Y - cy);
    }

    private static TrackMapLapOutcome Strongest(TrackMapLapOutcome a, TrackMapLapOutcome b)
        => a == TrackMapLapOutcome.Accepted || b == TrackMapLapOutcome.Accepted ? TrackMapLapOutcome.Accepted
            : a == TrackMapLapOutcome.Rejected || b == TrackMapLapOutcome.Rejected ? TrackMapLapOutcome.Rejected
            : TrackMapLapOutcome.None;
}
