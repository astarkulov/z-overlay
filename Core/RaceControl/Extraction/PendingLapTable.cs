using System;
using ApexHUD.Core.RaceControl.Contracts;

namespace ApexHUD.Core.RaceControl.Extraction;

/// <summary>Why a pending lap was released (05 §5 "ожидающий круг").</summary>
public enum PendingLapReleaseReason : byte
{
    /// <summary><c>CarIdxLastLapTime</c> changed to a positive value after the crossing.</summary>
    SdkLastLapUpdated = 0,
    /// <summary>No update within <see cref="PendingLapTable.TimeoutSeconds"/> of the crossing.</summary>
    Timeout = 1,
    /// <summary>The next crossing of the same car came first.</summary>
    NextCrossing = 2,
    /// <summary>Released on request (<see cref="PendingLapTable.Flush"/>, <see cref="PendingLapTable.FlushAll"/>).</summary>
    Flushed = 3,
}

/// <summary>A lap released by <see cref="PendingLapTable"/>: the data of one <c>LapCompleted</c> (05 §4.2, 07 §2.3).</summary>
/// <param name="CarIdx">Car slot.</param>
/// <param name="LapNumber">Completed lap k, as given to <see cref="PendingLapTable.OnCrossing"/>.</param>
/// <param name="CrossingTime">τ(k): crossing time given to <see cref="PendingLapTable.OnCrossing"/>, s.</param>
/// <param name="LapTime">T(k), s; NaN when <paramref name="Source"/> is <see cref="LapTimeSource.Unknown"/>.</param>
/// <param name="Source">Lap time source (07 §2.3).</param>
/// <param name="Reason">What released the lap.</param>
public readonly record struct PendingLapRelease(
    int CarIdx,
    int LapNumber,
    double CrossingTime,
    double LapTime,
    LapTimeSource Source,
    PendingLapReleaseReason Reason);

/// <summary>
/// Pending laps of every car (docs/race-control/05 §5, 07 §2.3). A crossing opens a pending lap; it is released once:
/// <list type="number">
/// <item>when <c>CarIdxLastLapTime</c> changes to a positive value after the crossing — source
/// <see cref="LapTimeSource.SdkLastLap"/> with that value;</item>
/// <item>otherwise <see cref="TimeoutSeconds"/> (3 s) after the crossing, or at the next crossing of the same car,
/// whichever comes first — source <see cref="LapTimeSource.CrossingDelta"/> = τ(k) − τ(k−1) when the crossing of the
/// previous lap was seen, else <see cref="LapTimeSource.Unknown"/>.</item>
/// </list>
/// The crossing time comes from the caller (RaceTimingTracker.TryTimeAt, 05 §5): timing is not duplicated here.
/// "Updated after the crossing" compares with the value seen by the previous <see cref="Update"/>, so an update in the
/// crossing frame itself counts. Released laps collect in <see cref="Released"/> until <see cref="ClearReleased"/>.
/// No allocations after construction; one instance per extractor (telemetry thread only).
/// </summary>
public sealed class PendingLapTable
{
    public const int MaxCars = 64;
    /// <summary>05 §5: release without a CarIdxLastLapTime update 3 s after the crossing (LV-05 may refine it).</summary>
    public const double DefaultTimeoutSeconds = 3.0;
    /// <summary>Per car and frame at most two releases (next crossing + new lap) when cleared every frame.</summary>
    public const int ReleasedCapacity = 2 * MaxCars;

    private readonly bool[] _pending = new bool[MaxCars];
    private readonly int[] _pendingLap = new int[MaxCars];
    private readonly double[] _pendingTime = new double[MaxCars];
    /// <summary>CarIdxLastLapTime the pending lap must differ from; NaN = not known yet (taken at the next Update).</summary>
    private readonly float[] _baseline = new float[MaxCars];
    /// <summary>CrossingDelta of the pending lap, NaN when the previous crossing is unknown.</summary>
    private readonly double[] _pendingDelta = new double[MaxCars];
    /// <summary>Last crossing seen (pending or released): lap number and τ; lap −1 = none.</summary>
    private readonly int[] _lastLap = new int[MaxCars];
    private readonly double[] _lastTime = new double[MaxCars];
    /// <summary>CarIdxLastLapTime seen by the previous Update; NaN = never seen.</summary>
    private readonly float[] _seen = new float[MaxCars];
    private readonly PendingLapRelease[] _released = new PendingLapRelease[ReleasedCapacity];
    private int _releasedCount;

    public PendingLapTable(double timeoutSeconds = DefaultTimeoutSeconds)
    {
        if (!(timeoutSeconds > 0) || double.IsInfinity(timeoutSeconds))
            throw new ArgumentOutOfRangeException(nameof(timeoutSeconds), timeoutSeconds, "The timeout must be a positive number of seconds.");
        TimeoutSeconds = timeoutSeconds;
        Reset();
    }

    public double TimeoutSeconds { get; }

    /// <summary>Laps released since the last <see cref="ClearReleased"/>, in release order.</summary>
    public ReadOnlySpan<PendingLapRelease> Released => _released.AsSpan(0, _releasedCount);

    /// <summary>Releases lost because <see cref="Released"/> was full (never reset; the caller reports a gap).</summary>
    public long DroppedReleases { get; private set; }

    public void ClearReleased() => _releasedCount = 0;

    public bool IsPending(int carIdx) => (uint)carIdx < MaxCars && _pending[carIdx];

    /// <summary>
    /// Car <paramref name="carIdx"/> completed lap <paramref name="lapNumber"/> at <paramref name="crossingTime"/>.
    /// A lap still pending for the car is released first (<see cref="PendingLapReleaseReason.NextCrossing"/>).
    /// Returns false (nothing changes) for an index out of range, a non-finite time, or a lap number not above the
    /// last crossing of the car: a lap is opened once.
    /// </summary>
    public bool OnCrossing(int carIdx, int lapNumber, double crossingTime)
    {
        if ((uint)carIdx >= MaxCars || !double.IsFinite(crossingTime)) return false;
        if (_lastLap[carIdx] >= 0 && lapNumber <= _lastLap[carIdx]) return false;

        if (_pending[carIdx]) ReleaseFallback(carIdx, PendingLapReleaseReason.NextCrossing);

        double delta = double.NaN;
        if (_lastLap[carIdx] >= 0 && lapNumber == _lastLap[carIdx] + 1)
        {
            double d = crossingTime - _lastTime[carIdx];
            if (d > 0) delta = d;
        }

        _pending[carIdx] = true;
        _pendingLap[carIdx] = lapNumber;
        _pendingTime[carIdx] = crossingTime;
        _pendingDelta[carIdx] = delta;
        _baseline[carIdx] = _seen[carIdx];
        _lastLap[carIdx] = lapNumber;
        _lastTime[carIdx] = crossingTime;
        return true;
    }

    /// <summary>
    /// One frame: releases pending laps whose <c>CarIdxLastLapTime</c> changed to a positive value, then those whose
    /// crossing is <see cref="TimeoutSeconds"/> or more before <paramref name="sessionTime"/>. Call after the
    /// crossings of the frame.
    /// </summary>
    public void Update(double sessionTime, ReadOnlySpan<float> lastLapTimes)
    {
        int n = Math.Min(MaxCars, lastLapTimes.Length);
        for (int i = 0; i < MaxCars; i++)
        {
            float current = i < n ? lastLapTimes[i] : float.NaN;
            if (_pending[i])
            {
                if (float.IsNaN(_baseline[i]))
                {
                    _baseline[i] = current; // first sight of the car: nothing to compare with yet
                }
                else if (current > 0f && float.IsFinite(current) && current != _baseline[i])
                {
                    Release(i, current, LapTimeSource.SdkLastLap, PendingLapReleaseReason.SdkLastLapUpdated);
                }
            }
            if (_pending[i] && sessionTime - _pendingTime[i] >= TimeoutSeconds)
                ReleaseFallback(i, PendingLapReleaseReason.Timeout);
            _seen[i] = current;
        }
    }

    /// <summary>Releases the pending lap of the car now (CrossingDelta or Unknown); false when none is pending.</summary>
    public bool Flush(int carIdx)
    {
        if (!IsPending(carIdx)) return false;
        ReleaseFallback(carIdx, PendingLapReleaseReason.Flushed);
        return true;
    }

    /// <summary>Releases every pending lap (CrossingDelta or Unknown), in CarIdx order.</summary>
    public void FlushAll()
    {
        for (int i = 0; i < MaxCars; i++)
            if (_pending[i]) ReleaseFallback(i, PendingLapReleaseReason.Flushed);
    }

    /// <summary>
    /// Drops everything known about the car without a release (CarIdx reused by another entry, car left the world):
    /// its next crossing has no previous crossing and no baseline. Flush first to keep a pending lap.
    /// </summary>
    public void Forget(int carIdx)
    {
        if ((uint)carIdx >= MaxCars) return;
        _pending[carIdx] = false;
        _pendingLap[carIdx] = 0;
        _pendingTime[carIdx] = double.NaN;
        _pendingDelta[carIdx] = double.NaN;
        _baseline[carIdx] = float.NaN;
        _lastLap[carIdx] = -1;
        _lastTime[carIdx] = double.NaN;
        _seen[carIdx] = float.NaN;
    }

    /// <summary>Drops every car without a release (new source, seek, session change); keeps <see cref="Released"/>.</summary>
    public void Reset()
    {
        for (int i = 0; i < MaxCars; i++) Forget(i);
    }

    private void ReleaseFallback(int carIdx, PendingLapReleaseReason reason)
    {
        double delta = _pendingDelta[carIdx];
        if (double.IsNaN(delta)) Release(carIdx, double.NaN, LapTimeSource.Unknown, reason);
        else Release(carIdx, delta, LapTimeSource.CrossingDelta, reason);
    }

    private void Release(int carIdx, double lapTime, LapTimeSource source, PendingLapReleaseReason reason)
    {
        _pending[carIdx] = false;
        if (_releasedCount >= ReleasedCapacity)
        {
            DroppedReleases++;
            return;
        }
        _released[_releasedCount++] = new PendingLapRelease(
            carIdx, _pendingLap[carIdx], _pendingTime[carIdx], lapTime, source, reason);
    }
}
