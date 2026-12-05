using System;

namespace ApexHUD.Core.Telemetry.Engines;

/// <summary>How a displayed timing value was obtained.</summary>
public enum TimingQuality
{
    /// <summary>No usable value: show "--".</summary>
    Unavailable = 0,
    /// <summary>Measured by ApexHUD from the cars' own recorded positions (see <see cref="RaceTimingTracker"/>).</summary>
    Measured = 1,
    /// <summary>Taken from values that refer to different moments or from a model (iRacing F2Time, EstTime).</summary>
    Estimated = 2,
    /// <summary>Last known value; the data behind it is no longer current.</summary>
    Stale = 3
}

/// <summary>
/// Virtual timing loops: <see cref="Checkpoints"/> equally spaced points per lap (≈5 m on a 5 km track). For every car
/// the session time at which it first reached each point is recorded (linear interpolation between frames) for the
/// last <see cref="LapsKept"/> laps, together with its current progress (laps + lap fraction) and its stops.
///
/// The gap of car B to car A is <c>now − (time A was where B is now)</c>: what timing loops measure, but evaluated
/// at B's current position, so every gap in a snapshot refers to the same instant. For cars ordered by distance the
/// gaps to a common reference car are therefore monotonic by construction — no clamping needed.
///
/// Rules that keep the record honest:
/// <list type="bullet">
/// <item>Progress is a high-water mark: jitter or rolling backwards never re-times a point already reached.</item>
/// <item>A stationary car is "at" its position since it arrived there, not "now"; completed stops are kept so a
/// lookup inside the timing interval that contains a stop (pit box) is exact.</item>
/// <item>Discontinuities (tow, reset, teleport, leaving the world, time jumps, a lap counter that disagrees for too
/// long) are never interpolated across; after a jump backwards the car's "future" records are forgotten.</item>
/// <item>Stretches driven off the racing surface (CarIdxTrackSurface other than "on track": pit road, pit stall,
/// off track) are remembered, so a recorded pass can be checked for being a clean run before it is used to
/// predict how long the car needs for that stretch (<see cref="TryCleanPassSeconds"/>).</item>
/// </list>
/// </summary>
public sealed class RaceTimingTracker
{
    public const int MaxCars = 64;
    public const int Checkpoints = 1000;
    /// <summary>History per car. Time gaps are shown only within one lap (beyond that the UI shows "+nL").</summary>
    public const int LapsKept = 2;
    private const int Ring = LapsKept * Checkpoints;
    private const int StopsKept = 4;
    private const int DirtyKept = 4;
    /// <summary>CarIdxTrackSurface value for "on track" (irsdk_TrkLoc).</summary>
    private const int SurfaceOnTrack = 3;
    /// <summary>A move of more than this (laps) within one update is a teleport, not driving.</summary>
    private const double MaxStepLaps = 0.15;
    /// <summary>Longest gap between two updates that is still interpolated (seconds of session time).</summary>
    private const double MaxUpdateGapSeconds = 2.0;
    /// <summary>Stationary for at least this long = a stop worth remembering (seconds).</summary>
    private const double MinStopSeconds = 0.25;
    /// <summary>
    /// CarIdxLap and CarIdxLapDistPct may change on different ticks at the line: a ±1 lap disagreement is bridged,
    /// but only briefly. If raw and corrected progress still disagree after this many updates, the raw lap count
    /// (which every car shares) wins and continuity restarts.
    /// </summary>
    private const int MaxCorrectedUpdates = 30;

    private readonly double[] _crossTime = new double[MaxCars * Ring];
    private readonly long[] _crossCp = new long[MaxCars * Ring];
    private readonly double[] _prog = new double[MaxCars];
    private readonly double[] _time = new double[MaxCars];
    /// <summary>Time the car reached its current (high-water) progress.</summary>
    private readonly double[] _arrive = new double[MaxCars];
    /// <summary>Time the current continuous segment started.</summary>
    private readonly double[] _segStart = new double[MaxCars];
    private readonly bool[] _tracked = new bool[MaxCars];
    private readonly int[] _corrected = new int[MaxCars];
    private readonly long[] _lastCp = new long[MaxCars];
    private readonly double[] _stopProg = new double[MaxCars * StopsKept];
    private readonly double[] _stopArrive = new double[MaxCars * StopsKept];
    private readonly double[] _stopDepart = new double[MaxCars * StopsKept];
    private readonly int[] _stopNext = new int[MaxCars];
    private readonly double[] _dirtyFrom = new double[MaxCars * DirtyKept];
    private readonly double[] _dirtyTo = new double[MaxCars * DirtyKept];
    private readonly int[] _dirtyNext = new int[MaxCars];
    /// <summary>Progress where the current stretch off the racing surface began (NaN = on the racing surface).</summary>
    private readonly double[] _dirtyOpen = new double[MaxCars];

    public RaceTimingTracker() => Reset();

    /// <summary>Discontinuities seen (diagnostics / tests).</summary>
    public long Discontinuities { get; private set; }

    public void Reset()
    {
        for (int i = 0; i < MaxCars; i++) ResetCar(i);
    }

    /// <summary>Forgets one car (CarIdx reassigned to another driver or team).</summary>
    public void ResetCar(int idx)
    {
        if ((uint)idx >= MaxCars) return;
        Array.Fill(_crossCp, long.MinValue, idx * Ring, Ring);
        Array.Fill(_stopProg, double.NaN, idx * StopsKept, StopsKept);
        Array.Fill(_dirtyFrom, double.NaN, idx * DirtyKept, DirtyKept);
        _dirtyOpen[idx] = double.NaN;
        _dirtyNext[idx] = 0;
        _tracked[idx] = false;
        _corrected[idx] = 0;
        _lastCp[idx] = long.MinValue;
        _stopNext[idx] = 0;
    }

    /// <summary>
    /// Feeds one frame. <paramref name="lap"/> = CarIdxLap (laps started), <paramref name="pct"/> = CarIdxLapDistPct
    /// (negative = not in world), <paramref name="surface"/> = CarIdxTrackSurface (-1 = not in world).
    /// </summary>
    public void Update(double sessionTime, ReadOnlySpan<int> lap, ReadOnlySpan<float> pct, ReadOnlySpan<int> surface)
    {
        int n = Math.Min(MaxCars, Math.Min(lap.Length, pct.Length));
        for (int i = n; i < MaxCars; i++) _tracked[i] = false;
        for (int i = 0; i < n; i++)
        {
            float p = pct[i];
            bool inWorld = p >= 0f && p <= 1f && lap[i] >= 0 && (surface.Length <= i || surface[i] != -1);
            if (!inWorld || !double.IsFinite(sessionTime))
            {
                _tracked[i] = false;
                continue;
            }

            double raw = lap[i] + (double)p;
            bool clean = surface.Length <= i || surface[i] == SurfaceOnTrack;
            if (!_tracked[i])
            {
                Restart(i, raw, sessionTime);
                MarkSurface(i, clean, raw);
                continue;
            }

            double prev = _prog[i];
            double prog = raw;
            double step = prog - prev;
            if (Math.Abs(step) > 0.5)
            {
                if (Math.Abs(step - 1) < MaxStepLaps) { prog -= 1; step -= 1; }
                else if (Math.Abs(step + 1) < MaxStepLaps) { prog += 1; step += 1; }
            }
            _corrected[i] = prog != raw ? _corrected[i] + 1 : 0;

            double dt = sessionTime - _time[i];
            if (step < -MaxStepLaps || step > MaxStepLaps || dt <= 0 || dt > MaxUpdateGapSeconds
                || _corrected[i] > MaxCorrectedUpdates)
            {
                Discontinuities++;
                Restart(i, raw, sessionTime);
                MarkSurface(i, clean, raw);
                continue;
            }

            if (step > 0)
            {
                // Leaving a position where the car stood still: remember the stop
                if (_time[i] - _arrive[i] >= MinStopSeconds)
                {
                    int s = i * StopsKept + _stopNext[i];
                    _stopProg[s] = prev;
                    _stopArrive[s] = _arrive[i];
                    _stopDepart[s] = _time[i];
                    _stopNext[i] = (_stopNext[i] + 1) % StopsKept;
                }
                long from = (long)Math.Floor(prev * Checkpoints) + 1;
                long to = (long)Math.Floor(prog * Checkpoints);
                for (long cp = from; cp <= to; cp++)
                {
                    double f = (cp / (double)Checkpoints - prev) / step;
                    int slot = Slot(i, cp);
                    _crossTime[slot] = _time[i] + f * dt;
                    _crossCp[slot] = cp;
                    _lastCp[i] = cp;
                }
                _prog[i] = prog;
                _arrive[i] = sessionTime;
            }
            // step <= 0: standing still or rolling back a little — the high-water mark stays where it is
            _time[i] = sessionTime;
            // Left the racing surface somewhere after the previous position: the whole step counts as not clean
            MarkSurface(i, clean, prev);
        }
    }

    private void MarkSurface(int i, bool clean, double from)
    {
        if (!clean)
        {
            if (double.IsNaN(_dirtyOpen[i])) _dirtyOpen[i] = from;
        }
        else if (!double.IsNaN(_dirtyOpen[i]))
        {
            CloseDirty(i, _prog[i]);
        }
    }

    private void CloseDirty(int i, double to)
    {
        int s = i * DirtyKept + _dirtyNext[i];
        _dirtyFrom[s] = Math.Min(_dirtyOpen[i], to);
        _dirtyTo[s] = Math.Max(_dirtyOpen[i], to);
        _dirtyNext[i] = (_dirtyNext[i] + 1) % DirtyKept;
        _dirtyOpen[i] = double.NaN;
    }

    private void Restart(int i, double progress, double time)
    {
        if (!double.IsNaN(_dirtyOpen[i])) CloseDirty(i, _prog[i]);
        // After a jump backwards the records ahead of the new position belong to a path the car is no longer on
        long cpNow = (long)Math.Floor(progress * Checkpoints);
        if (_lastCp[i] != long.MinValue && _lastCp[i] > cpNow)
        {
            int baseSlot = i * Ring;
            long newLast = long.MinValue;
            for (int s = 0; s < Ring; s++)
            {
                long cp = _crossCp[baseSlot + s];
                if (cp > cpNow) _crossCp[baseSlot + s] = long.MinValue;
                else if (cp != long.MinValue && cp > newLast) newLast = cp;
            }
            _lastCp[i] = newLast;
            for (int s = i * StopsKept; s < (i + 1) * StopsKept; s++)
                if (_stopProg[s] > progress) _stopProg[s] = double.NaN;
            for (int s = i * DirtyKept; s < (i + 1) * DirtyKept; s++)
                if (_dirtyFrom[s] > progress) _dirtyFrom[s] = double.NaN;
        }
        _prog[i] = progress;
        _time[i] = time;
        _arrive[i] = time;
        _segStart[i] = time;
        _tracked[i] = true;
        _corrected[i] = 0;
    }

    private static int Slot(int idx, long cp) => idx * Ring + (int)(((cp % Ring) + Ring) % Ring);

    /// <summary>Session time at which car <paramref name="idx"/> first reached absolute checkpoint <paramref name="cp"/>.</summary>
    public bool TryCrossTime(int idx, long cp, out double time)
    {
        time = 0;
        if ((uint)idx >= MaxCars || cp < 0) return false;
        int slot = Slot(idx, cp);
        if (_crossCp[slot] != cp) return false;
        time = _crossTime[slot];
        return true;
    }

    /// <summary>Current progress (laps + fraction, high-water mark) of a car in the world, and the frame time.</summary>
    public bool TryProgress(int idx, out double progress, out double time)
    {
        progress = 0;
        time = 0;
        if ((uint)idx >= MaxCars || !_tracked[idx]) return false;
        progress = _prog[idx];
        time = _time[idx];
        return true;
    }

    /// <summary>
    /// Session time at which car <paramref name="idx"/> was at absolute <paramref name="progress"/>: interpolated
    /// between the two surrounding checkpoint records (or the last record and the car's current position), split
    /// exactly at a stop recorded inside that interval.
    /// </summary>
    public bool TryTimeAt(int idx, double progress, out double time)
    {
        time = 0;
        if ((uint)idx >= MaxCars || !(progress >= 0) || !double.IsFinite(progress)) return false;
        long lo = (long)Math.Floor(progress * Checkpoints);
        if (!TryCrossTime(idx, lo, out double tLo)) return false;
        double pLo = lo / (double)Checkpoints;
        double pHi, tHi;
        if (TryCrossTime(idx, lo + 1, out double tNext))
        {
            pHi = (lo + 1) / (double)Checkpoints;
            tHi = tNext;
        }
        else if (_tracked[idx] && _lastCp[idx] == lo && _prog[idx] >= progress && tLo >= _segStart[idx])
        {
            // Between its last record and where it is now, on the same continuous segment
            if (progress >= _prog[idx]) { time = _time[idx]; return true; } // it is there right now
            pHi = _prog[idx];
            tHi = _arrive[idx]; // a car standing still reached its position when it arrived there
        }
        else return false;
        if (tHi < tLo) return false; // two different passes: not one continuous path

        // A stop inside the interval: before the stop point the car got there by its arrival, at and after the
        // stop point it was there until it left. "When was the car here" = the last moment it had not passed it.
        for (int s = idx * StopsKept; s < (idx + 1) * StopsKept; s++)
        {
            double sp = _stopProg[s];
            if (!(sp >= pLo && sp <= pHi) || _stopArrive[s] < tLo || _stopDepart[s] > tHi) continue;
            if (progress < sp) { pHi = sp; tHi = _stopArrive[s]; }
            else { pLo = sp; tLo = _stopDepart[s]; }
            break;
        }
        time = pHi > pLo ? tLo + (progress - pLo) / (pHi - pLo) * (tHi - tLo) : tLo;
        return true;
    }

    /// <summary>
    /// Seconds since <paramref name="ahead"/> was where <paramref name="behind"/> is now. False when either car is
    /// not in the world, <paramref name="ahead"/> is not further along, or its path at that point is not in the
    /// kept history (more than <see cref="LapsKept"/> laps ago, or interrupted by a discontinuity).
    /// </summary>
    public bool TryTimeBehind(int ahead, int behind, out double seconds)
    {
        seconds = 0;
        if (!TryProgress(behind, out double pb, out double tb)) return false;
        if (!TryProgress(ahead, out double pa, out _) || pa < pb) return false;
        if (!TryTimeAt(ahead, pb, out double ta)) return false;
        seconds = tb - ta;
        return seconds >= 0;
    }

    /// <summary>Seconds since car <paramref name="idx"/> last moved forward (0 while moving; false = not tracked).</summary>
    public bool TrySecondsStationary(int idx, out double seconds)
    {
        seconds = 0;
        if ((uint)idx >= MaxCars || !_tracked[idx]) return false;
        seconds = Math.Max(0, _time[idx] - _arrive[idx]);
        return true;
    }

    /// <summary>
    /// Seconds car <paramref name="idx"/> took from absolute progress <paramref name="from"/> to <paramref name="to"/>,
    /// only if that was one clean run: recorded on the current continuous segment (no tow, reset, seek or data gap
    /// since), on the racing surface all the way (no pit road, no off-track), and without a stop. A stretch that
    /// ends at the car's current position also requires the car to be moving now. False when any of that is not
    /// known to hold — never a guess.
    /// </summary>
    public bool TryCleanPassSeconds(int idx, double from, double to, out double seconds)
    {
        seconds = 0;
        if ((uint)idx >= MaxCars || !_tracked[idx] || !double.IsFinite(from) || !double.IsFinite(to) || to < from || from < 0)
            return false;
        if (!TryTimeAt(idx, from, out double tFrom) || !TryTimeAt(idx, to, out double tTo)) return false;
        if (tFrom < _segStart[idx] || tTo < tFrom) return false;
        // Standing at the end of the stretch now (1e-6 lap ≈ 5 mm absorbs float rounding of the position)
        if (to >= _prog[idx] - 1e-6 && _time[idx] - _arrive[idx] >= MinStopSeconds) return false;
        for (int s = idx * StopsKept; s < (idx + 1) * StopsKept; s++)
            if (_stopProg[s] >= from && _stopProg[s] <= to) return false;
        for (int s = idx * DirtyKept; s < (idx + 1) * DirtyKept; s++)
            if (_dirtyFrom[s] <= to && _dirtyTo[s] >= from) return false;
        if (_dirtyOpen[idx] <= to) return false; // off the racing surface since a point before the end
        seconds = tTo - tFrom;
        return true;
    }
}
