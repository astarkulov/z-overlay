using System;
using System.Collections.Generic;

namespace ApexHUD.Core.Telemetry;

/// <summary>
/// Minimum speed per corner, from the player's own laps only, measured with the car's Speed channel.
/// <list type="bullet">
/// <item>Why only own laps: for other cars the SDK gives lap distance, not speed. On the user's real recordings (own
/// car, the best case) a corner minimum taken from lap distance was more than 2 km/h off at 35 % of 4 901 corners
/// on 602 clean laps (p10 −3.3, p90 +2.7 km/h; REPORT_PHASE2.md §4): as large as the differences this comparison
/// exists to show.</item>
/// <item>Corners are found on the reference lap — the fastest clean lap of the event: the lowest point between two
/// speed peaks, at least <see cref="CornerDropMps"/> below the peak before it and <see cref="CornerRiseMps"/> below
/// the peak after it. A double apex, or a chicane without real acceleration between its parts, is one corner.
/// Corners are numbered C1…Cn from the start/finish line: they are not the circuit's official turn numbers (the
/// SDK has none). A faster clean lap becomes the new reference and the corners are found again on it.</item>
/// <item>A corner's stretch runs from the speed peak before it (where braking starts) to just after the point where
/// the reference lap has picked up <see cref="CornerRiseMps"/> again. A pass's minimum is the lowest Speed there.</item>
/// <item>A pass is comparable only if its stretch was driven almost completely (≥ <see cref="MinCornerCoverage"/>),
/// on the track, not on pit road, not under a yellow or caution, without a tow/reset and without a gap in the data.
/// A lap is clean when all of that holds from line to line with ≥ <see cref="MinLapCoverage"/> of the lap seen;
/// only a clean lap can become the reference.</item>
/// </list>
/// Thread model: telemetry thread only.
/// </summary>
public sealed class CornerSpeedTracker
{
    public const float BinMeters = 5f;
    public const float CornerDropMps = 4f;   // ≈ 14 km/h
    public const float CornerRiseMps = 3f;   // ≈ 11 km/h
    public const float MinLapCoverage = 0.95f;
    public const float MinCornerCoverage = 0.8f;
    public const int MaxRecent = 4;
    public const double MaxFrameGapSeconds = 0.5;
    /// <summary>Stretch kept after the exit point, so a later apex on another lap is still inside.</summary>
    public const float ExitMarginMeters = 20f;

    private sealed class Corner
    {
        public int Number;
        public int Start, End;      // bins, inclusive, may wrap past the line
        public float RefMin;
    }

    private sealed class Pass
    {
        public float Min = float.MaxValue;
        public int MinBin = -1;
        public int Visited;
        public bool Clean = true;
        public int CornerSpan;
        public bool Comparable => Clean && MinBin >= 0 && Visited >= CornerSpan * MinCornerCoverage;
    }

    private float _trackLen;
    private int _bins;
    private float[] _cur = Array.Empty<float>();   // this lap: lowest speed per bin (NaN = not seen)
    private float[] _ref = Array.Empty<float>();   // reference lap
    private int[] _binCorner = Array.Empty<int>(); // bin → corner index, −1 between corners
    private readonly List<Corner> _corners = new();
    private double _refLapTime = double.PositiveInfinity;

    private float _prevPct = -1f;
    private double _prevTime = double.NaN;
    private int _prevBin = -1;
    private bool _lapFromLine, _lapClean;
    private int _lapSeen;
    private double _lapStart;

    private int _liveCorner = -1;
    private Pass? _live;
    private readonly List<Pass> _done = new(MaxRecent); // completed passes, newest first

    public double ReferenceLapSeconds => _refLapTime;
    public int CornerCount => _corners.Count;

    /// <summary>For tests: each corner's stretch as bins [Start, End] (End &lt; Start: across the line).</summary>
    internal IReadOnlyList<(string Label, int Start, int End)> CornerStretches
    {
        get
        {
            var res = new List<(string, int, int)>(_corners.Count);
            foreach (var c in _corners) res.Add(($"C{c.Number}", c.Start, c.End));
            return res;
        }
    }

    /// <summary>For tests: the bin a lap fraction falls in (the tracker's own float arithmetic).</summary>
    internal int BinOfPct(float pct) => BinOf(pct);
    internal int BinCount => _bins;

    public CornerSpeedTracker()
    {
        Reset();
    }

    /// <summary>Forgets everything (new event, new track).</summary>
    public void Reset()
    {
        _trackLen = 0f;
        _bins = 0;
        _cur = Array.Empty<float>();
        _ref = Array.Empty<float>();
        _binCorner = Array.Empty<int>();
        _corners.Clear();
        _refLapTime = double.PositiveInfinity;
        _done.Clear();
        // A pass in progress belongs to the corners just forgotten: keeping it made Output() index the empty corner
        // list (crash on every frame after a track change or a seek in the middle of a corner)
        _live = null;
        _liveCorner = -1;
        _lapSeen = 0;
        _lapStart = 0;
        Break();
    }

    /// <summary>Data stopped being continuous (left the car, gap, tow): the lap in progress cannot be clean.</summary>
    private void Break()
    {
        _prevPct = -1f;
        _prevTime = double.NaN;
        _prevBin = -1;
        _lapFromLine = false;
        _lapClean = false;
        if (_live != null) _live.Clean = false;
    }

    /// <param name="clean">On the racing surface (PlayerTrackSurface 3), not on pit road, no yellow or caution.</param>
    public List<CornerSpeedRecord> Update(double sessionTime, float lapDistPct, float speedMps, bool driving, bool clean, float trackLengthMeters)
    {
        if (trackLengthMeters >= 400f && Math.Abs(trackLengthMeters - _trackLen) > 1f) Start(trackLengthMeters);
        if (_bins == 0) return new List<CornerSpeedRecord>();
        if (!driving || lapDistPct is < 0f or > 1f || !float.IsFinite(speedMps))
        {
            Break();
            return Output();
        }

        double dt = double.IsNaN(_prevTime) ? double.NaN : sessionTime - _prevTime;
        if (dt == 0 && _prevPct == lapDistPct) return Output(); // repeated tick
        bool continuous = _prevPct >= 0f && dt > 0 && dt <= MaxFrameGapSeconds;
        float raw = continuous ? lapDistPct - _prevPct : 0f;
        bool crossed = continuous && raw < -0.5f;
        float step = crossed ? raw + 1f : raw;
        if (continuous && (step < -0.002f || step > 0.02f)) continuous = false; // backwards, tow, reset
        if (!continuous)
        {
            Break();
            _prevPct = lapDistPct;
            _prevTime = sessionTime;
            _prevBin = BinOf(lapDistPct);
            return Output();
        }

        int bin = BinOf(lapDistPct);
        if (!clean) _lapClean = false;
        if (crossed)
        {
            // The bins up to the line belong to the lap that ends here; then the new lap starts at bin 0
            for (int b = _prevBin + 1; b < _bins; b++) Sample(b, speedMps, clean, newBin: true, own: false);
            CloseLap(sessionTime);
            if (!clean) _lapClean = false;
            for (int b = 0; b <= bin; b++) Sample(b, speedMps, clean, newBin: true, own: b == bin);
        }
        else if (bin == _prevBin) Sample(bin, speedMps, clean, newBin: false, own: true);
        else for (int b = _prevBin + 1; b <= bin; b++) Sample(b, speedMps, clean, newBin: true, own: b == bin);

        _prevPct = lapDistPct;
        _prevTime = sessionTime;
        _prevBin = bin;
        return Output();
    }

    private void Start(float trackLen)
    {
        Reset();
        _trackLen = trackLen;
        _bins = Math.Clamp((int)Math.Ceiling(trackLen / BinMeters), 64, 8192);
        _cur = new float[_bins];
        Array.Fill(_cur, float.NaN);
        _binCorner = new int[_bins];
        Array.Fill(_binCorner, -1);
    }

    private int BinOf(float pct) => Math.Min(_bins - 1, (int)(pct * _bins));

    /// <param name="own">The bin the car is in on this frame. Bins jumped over in one frame count as seen, but the
    /// frame's speed is not a sample taken there: a pass's minimum only uses speeds measured inside its stretch.</param>
    private void Sample(int b, float speed, bool clean, bool newBin, bool own)
    {
        if (float.IsNaN(_cur[b])) { _cur[b] = speed; _lapSeen++; }
        else if (speed < _cur[b]) _cur[b] = speed;

        int c = _binCorner[b];
        if (c != _liveCorner)
        {
            FinishLivePass();
            if (c >= 0)
            {
                _liveCorner = c;
                _live = new Pass { CornerSpan = Span(_corners[c]) };
            }
        }
        if (_live == null) return;
        if (newBin) _live.Visited++;
        if (!clean) _live.Clean = false;
        if (own && speed < _live.Min)
        {
            _live.Min = speed;
            _live.MinBin = b;
        }
    }

    private void FinishLivePass()
    {
        if (_live != null && _live.MinBin >= 0)
        {
            _done.Insert(0, _live);
            if (_done.Count > MaxRecent) _done.RemoveAt(_done.Count - 1);
        }
        _live = null;
        _liveCorner = -1;
    }

    private void CloseLap(double crossingTime)
    {
        bool cleanLap = _lapFromLine && _lapClean && _lapSeen >= _bins * MinLapCoverage;
        double lapTime = crossingTime - _lapStart;
        if (cleanLap && lapTime > 0 && lapTime < _refLapTime)
        {
            _refLapTime = lapTime;
            _ref = (float[])_cur.Clone();
            FindCorners();
        }
        Array.Fill(_cur, float.NaN);
        _lapSeen = 0;
        _lapStart = crossingTime;
        _lapFromLine = true;
        _lapClean = true;
    }

    /// <summary>Corners of the reference lap (see the class remarks); rebuilds the bin → corner map.</summary>
    private void FindCorners()
    {
        int n = _bins;
        // Bins the reference lap did not see take the speed of the bin before them
        var v = new float[n];
        float last = float.NaN;
        for (int i = 0; i < n; i++) if (!float.IsNaN(_ref[i])) last = _ref[i];
        for (int i = 0; i < n; i++)
        {
            if (!float.IsNaN(_ref[i])) last = _ref[i];
            v[i] = last;
        }

        // Scan one lap starting at the fastest point, so no corner is cut in two by the start of the scan
        int top = 0;
        for (int i = 1; i < n; i++) if (v[i] > v[top]) top = i;
        var found = new List<(int PeakBefore, int Apex, int Exit, int PeakAfter)>();
        int peakAt = top, minAt = -1;
        float peak = v[top], min = float.MaxValue;
        int exitAt = -1;
        for (int k = 1; k <= n; k++)
        {
            int i = (top + k) % n;
            float s = v[i];
            if (minAt < 0)
            {
                if (s >= peak) { peak = s; peakAt = i; }
                else if (peak - s >= CornerDropMps) { minAt = i; min = s; exitAt = -1; }
            }
            else
            {
                if (s < min) { min = s; minAt = i; exitAt = -1; }
                else if (s - min >= CornerRiseMps)
                {
                    if (exitAt < 0) exitAt = i;
                    // The corner ends at the next peak: keep rising until the speed starts to fall again
                    int j = i;
                    float best = s;
                    int bestAt = i;
                    int guard = 0;
                    while (guard++ < n)
                    {
                        int nx = (j + 1) % n;
                        if (v[nx] < best - CornerDropMps * 0.25f || nx == top) break;
                        j = nx;
                        if (v[j] > best) { best = v[j]; bestAt = j; }
                    }
                    found.Add((peakAt, minAt, exitAt, bestAt));
                    peakAt = bestAt;
                    peak = best;
                    minAt = -1;
                    min = float.MaxValue;
                    int adv = (bestAt - top + n) % n;
                    if (adv > k) k = adv;
                }
            }
        }

        _corners.Clear();
        Array.Fill(_binCorner, -1);
        int marginBins = (int)Math.Ceiling(ExitMarginMeters / BinMeters);
        found.Sort((a, b) => a.Apex.CompareTo(b.Apex));
        foreach (var f in found)
        {
            int start = (f.PeakBefore + 1) % n;
            int toPeakAfter = (f.PeakAfter - f.Exit + n) % n;
            int end = (f.Exit + Math.Min(marginBins, toPeakAfter)) % n;
            var corner = new Corner { Number = _corners.Count + 1, Start = start, End = end, RefMin = float.MaxValue };
            int idx = _corners.Count;
            _corners.Add(corner);
            for (int b = start, guard = 0; guard < n; b = (b + 1) % n, guard++)
            {
                if (_binCorner[b] < 0) _binCorner[b] = idx;
                if (!float.IsNaN(_ref[b]) && _ref[b] < corner.RefMin) corner.RefMin = _ref[b];
                if (b == end) break;
            }
        }
        // Corners are found again only at the line (the end of a clean lap). A pass in progress there — through a
        // corner across the line — continues in the new corner at the line; the recent passes are matched to the
        // new corners by where their minimum was.
        var carried = _live;
        _live = null;
        _liveCorner = -1;
        int here = _binCorner[n - 1];
        if (carried != null && here >= 0)
        {
            carried.CornerSpan = Span(_corners[here]);
            _live = carried;
            _liveCorner = here;
        }
    }

    private int Span(Corner c) => (c.End - c.Start + _bins) % _bins + 1;

    private CornerSpeedRecord? ToRecord(Pass p, bool live)
    {
        if (p.MinBin < 0) return null;
        int c = live ? _liveCorner : _binCorner[p.MinBin];
        if (c < 0) return null;
        var corner = _corners[c];
        return new CornerSpeedRecord
        {
            Label = $"C{corner.Number}",
            PlayerMinMs = p.Min,
            Comparable = live ? p.Clean : p.Comparable,
            RefMinMs = corner.RefMin < float.MaxValue ? corner.RefMin : 0f,
            HasRef = corner.RefMin < float.MaxValue,
            IsLiveCorner = live
        };
    }

    /// <summary>Newest first: the corner being driven, then the last completed passes.</summary>
    private List<CornerSpeedRecord> Output()
    {
        var list = new List<CornerSpeedRecord>(MaxRecent);
        if (_live != null && ToRecord(_live, live: true) is { } liveRec) list.Add(liveRec);
        foreach (var p in _done)
        {
            if (list.Count >= MaxRecent) break;
            if (ToRecord(p, live: false) is { } r) list.Add(r);
        }
        return list;
    }
}
