using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.Telemetry;
using ApexHUD.Core.Telemetry.Engines;

namespace ApexHUD.Core.RaceControl.Composition;

/// <summary>Origin and freshness of one value, the two independent properties of 03 §2.1.</summary>
public readonly record struct OriginFreshness(ValueOrigin Origin, Freshness Freshness);

/// <summary>
/// Mapping of phase 2 quality types to Race Control origin and freshness (03 §2.3) and the freshness rules of 03 §2.2.
/// Pure functions over enum values: nothing here reads or calls a telemetry engine (INT-02).
/// </summary>
public static class OriginMapping
{
    /// <summary>Expected cadence of a per-frame value (03 §2.2): 1/60 s.</summary>
    public const double FrameCadenceSeconds = 1.0 / 60.0;

    /// <summary>Expected cadence of a per-lap value is this many laps of the entry's pace (03 §2.2).</summary>
    public const double LapCadenceFactor = 1.5;

    /// <summary>Expected cadence of a SessionInfo value until LV-11 is checked (03 §2.2): 30 s.</summary>
    public const double SessionInfoCadenceSeconds = 30.0;

    /// <summary>A value ages when it is older than this many expected intervals (03 §2.2).</summary>
    public const double AgingIntervals = 2.0;

    /// <summary>03 §2.3: snapshot <c>DataFreshness.Fresh / Stale / Lost</c> → <c>Freshness.Fresh / Stale / Lost</c>.</summary>
    public static Freshness FromDataFreshness(DataFreshness freshness) => freshness switch
    {
        DataFreshness.Fresh => Freshness.Fresh,
        DataFreshness.Stale => Freshness.Stale,
        _ => Freshness.Lost,
    };

    /// <summary>
    /// 03 §2.3: <c>TimingQuality.Measured</c> (from the cars' positions) → Computed, Fresh; <c>Estimated</c> → Estimated,
    /// Fresh; <c>Stale</c> → the origin of the previous value, Stale; <c>Unavailable</c> → Unknown.
    /// </summary>
    /// <param name="previousOrigin">Origin of the value shown before it went stale; Unknown when there was none.</param>
    public static OriginFreshness FromTimingQuality(TimingQuality quality, ValueOrigin previousOrigin = ValueOrigin.Unknown) => quality switch
    {
        TimingQuality.Measured => new(ValueOrigin.Computed, Freshness.Fresh),
        TimingQuality.Estimated => new(ValueOrigin.Estimated, Freshness.Fresh),
        TimingQuality.Stale => new(previousOrigin, Freshness.Stale),
        _ => new(ValueOrigin.Unknown, Freshness.Fresh),
    };

    /// <summary>
    /// 03 §2.3: <c>OwnLap</c>, <c>SameClassPass</c> → Computed; <c>ClassReference</c> → Estimated; <c>None</c> → Unknown.
    /// <c>ScaledClassReference</c> and <c>Distance</c> are not in the 03 §2.3 table: both are rough derivations of the
    /// class reference (phase 2 marks them so), therefore Estimated, never better than <c>ClassReference</c>.
    /// </summary>
    public static ValueOrigin FromRelativeGapSource(RelativeGapSource source) => source switch
    {
        RelativeGapSource.OwnLap or RelativeGapSource.SameClassPass => ValueOrigin.Computed,
        RelativeGapSource.ClassReference or RelativeGapSource.ScaledClassReference or RelativeGapSource.Distance => ValueOrigin.Estimated,
        _ => ValueOrigin.Unknown,
    };

    /// <summary>
    /// 03 §2.3: <c>FuelConfidence.Good / Low</c> → Computed, <c>Estimate</c> → Estimated, <c>None</c> → Unknown. The
    /// confidence level itself stays with the value as a hint (it is not folded into the origin).
    /// </summary>
    public static ValueOrigin FromFuelConfidence(FuelConfidence confidence) => confidence switch
    {
        FuelConfidence.Good or FuelConfidence.Low => ValueOrigin.Computed,
        FuelConfidence.Estimate => ValueOrigin.Estimated,
        _ => ValueOrigin.Unknown,
    };

    /// <summary>The worse of two freshness values (Fresh &lt; Aging &lt; Stale &lt; Lost).</summary>
    public static Freshness Worst(Freshness a, Freshness b) => a >= b ? a : b;

    /// <summary>The worst of three freshness values.</summary>
    public static Freshness Worst(Freshness a, Freshness b, Freshness c) => Worst(Worst(a, b), c);

    /// <summary>
    /// Freshness of a value with an expected cadence (03 §2.2): a non-Fresh source decides; with a Fresh source the value
    /// is Aging when it is older than two expected intervals, otherwise Fresh. Unknown age or cadence → the source decides.
    /// </summary>
    public static Freshness ForCadence(Freshness source, double ageSeconds, double expectedIntervalSeconds)
    {
        if (source != Freshness.Fresh) return source;
        if (!double.IsFinite(ageSeconds) || !double.IsFinite(expectedIntervalSeconds) || expectedIntervalSeconds <= 0) return source;
        return ageSeconds > AgingIntervals * expectedIntervalSeconds ? Freshness.Aging : Freshness.Fresh;
    }

    /// <summary>Expected cadence of a per-lap value for an entry with lap time <paramref name="paceSeconds"/>: 1.5 × pace (03 §2.2).</summary>
    public static double LapCadenceSeconds(double paceSeconds) =>
        double.IsFinite(paceSeconds) && paceSeconds > 0 ? LapCadenceFactor * paceSeconds : double.NaN;

    /// <summary>
    /// A cell for <paramref name="value"/>: Unknown when the origin is Unknown or the number is not finite — never 0
    /// (04 §3 p.2, AC-M-05).
    /// </summary>
    public static ValueCell Cell(double value, ValueOrigin origin, Freshness freshness, ValueFlags flags = ValueFlags.None) =>
        origin == ValueOrigin.Unknown || !double.IsFinite(value)
            ? ValueCell.Unknown
            : ValueCell.Known(value, origin, freshness, flags);

    /// <summary>A cell for <paramref name="value"/> with origin and freshness from <paramref name="of"/>.</summary>
    public static ValueCell Cell(double value, OriginFreshness of, ValueFlags flags = ValueFlags.None) =>
        Cell(value, of.Origin, of.Freshness, flags);

    /// <summary>
    /// The same cell with its freshness made no better than <paramref name="atMost"/>. A cell that is not known becomes
    /// <see cref="ValueCell.Unknown"/> (NaN, never a stray 0 such as <c>default</c>) and keeps its display flags.
    /// </summary>
    public static ValueCell Degrade(ValueCell cell, Freshness atMost) =>
        cell.IsKnown ? cell with { Freshness = Worst(cell.Freshness, atMost) } : ValueCell.Unknown with { Flags = cell.Flags };

    /// <summary>The same range with its freshness made no better than <paramref name="atMost"/>; not known → <see cref="RangeCell.Unknown"/> with its flags.</summary>
    public static RangeCell Degrade(RangeCell cell, Freshness atMost) =>
        cell.IsKnown ? cell with { Freshness = Worst(cell.Freshness, atMost) } : RangeCell.Unknown with { Flags = cell.Flags };
}
