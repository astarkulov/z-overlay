using System;

namespace ApexHUD.Core.Telemetry.Engines;

/// <summary>
/// Recent lap times of every car, taken from CarIdxLastLapTime: each new positive value is a completed timed lap.
/// Used for the overall leader's pace in the race-end prediction. Laps far from the car's own median (a pit stop,
/// a caution lap, a spin) are left out of the pace range.
/// </summary>
public sealed class LapPaceTracker
{
    public const int MaxCars = 64;
    private const int Keep = 5;

    private readonly float[] _laps = new float[MaxCars * Keep];
    private readonly int[] _count = new int[MaxCars];
    private readonly int[] _next = new int[MaxCars];
    private readonly float[] _prevLast = new float[MaxCars];
    private readonly float[] _scratch = new float[Keep];

    public LapPaceTracker() => Reset();

    public void Reset()
    {
        Array.Clear(_laps);
        Array.Clear(_count);
        Array.Clear(_next);
        Array.Fill(_prevLast, -1f);
    }

    public void ResetCar(int idx)
    {
        if ((uint)idx >= MaxCars) return;
        _count[idx] = 0;
        _next[idx] = 0;
        _prevLast[idx] = -1f;
    }

    public int LapCount(int idx) => (uint)idx < MaxCars ? _count[idx] : 0;

    public void Update(ReadOnlySpan<float> lastLapTime)
    {
        int n = Math.Min(MaxCars, lastLapTime.Length);
        for (int i = 0; i < n; i++)
        {
            float v = lastLapTime[i];
            if (!(v > 10f) || v > 3600f || v == _prevLast[i])
            {
                if (!(v > 10f)) _prevLast[i] = v; // -1 / 0 while there is no timed lap: a later value is new
                continue;
            }
            _prevLast[i] = v;
            _laps[i * Keep + _next[i]] = v;
            _next[i] = (_next[i] + 1) % Keep;
            if (_count[i] < Keep) _count[i]++;
        }
    }

    /// <summary>
    /// Pace range of a car from its recent laps: laps within −20 %/+25 % of their median; with a single lap ±1 %.
    /// False when the car has no timed lap.
    /// </summary>
    public bool TryGetPace(int idx, out float lo, out float mid, out float hi)
    {
        lo = mid = hi = 0f;
        if ((uint)idx >= MaxCars || _count[idx] == 0) return false;
        int c = _count[idx];
        for (int k = 0; k < c; k++) _scratch[k] = _laps[idx * Keep + k];
        Array.Sort(_scratch, 0, c);
        float median = c % 2 == 1 ? _scratch[c / 2] : 0.5f * (_scratch[c / 2 - 1] + _scratch[c / 2]);
        float min = float.MaxValue, max = 0f;
        int kept = 0;
        for (int k = 0; k < c; k++)
        {
            float v = _scratch[k];
            if (v < median * 0.8f || v > median * 1.25f) continue;
            min = Math.Min(min, v);
            max = Math.Max(max, v);
            kept++;
        }
        if (kept == 0) return false;
        mid = median;
        lo = kept == 1 ? median * 0.99f : Math.Min(min, median * 0.995f);
        hi = kept == 1 ? median * 1.01f : Math.Max(max, median * 1.005f);
        return true;
    }
}
