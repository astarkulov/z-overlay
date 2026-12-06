using ApexHUD.Core.RaceControl.Composition;
using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.Telemetry;
using ApexHUD.Core.Telemetry.Engines;

namespace ApexHUD.Tests.RaceControl.Composition;

/// <summary>
/// INT-02: phase 2 quality types → <see cref="ValueOrigin"/> and <see cref="Freshness"/>. Expected values are the rows of
/// the 03 §2.3 table and the 03 §2.2 rules written out as literals; ScaledClassReference and Distance are outside that
/// table and are pinned to "no better than ClassReference" (Estimated).
/// </summary>
public class OriginMappingTests
{
    [Theory]
    [InlineData(DataFreshness.Fresh, Freshness.Fresh)]
    [InlineData(DataFreshness.Stale, Freshness.Stale)]
    [InlineData(DataFreshness.Lost, Freshness.Lost)]
    public void DataFreshness_maps_one_to_one(DataFreshness input, Freshness expected) =>
        Assert.Equal(expected, OriginMapping.FromDataFreshness(input));

    [Theory]
    [InlineData(TimingQuality.Measured, ValueOrigin.Unknown, ValueOrigin.Computed, Freshness.Fresh)]
    [InlineData(TimingQuality.Estimated, ValueOrigin.Unknown, ValueOrigin.Estimated, Freshness.Fresh)]
    [InlineData(TimingQuality.Stale, ValueOrigin.Computed, ValueOrigin.Computed, Freshness.Stale)]
    [InlineData(TimingQuality.Stale, ValueOrigin.Estimated, ValueOrigin.Estimated, Freshness.Stale)]
    [InlineData(TimingQuality.Unavailable, ValueOrigin.Computed, ValueOrigin.Unknown, Freshness.Fresh)]
    public void TimingQuality_maps_to_origin_and_freshness(TimingQuality q, ValueOrigin previous, ValueOrigin origin, Freshness freshness) =>
        Assert.Equal(new OriginFreshness(origin, freshness), OriginMapping.FromTimingQuality(q, previous));

    [Fact]
    public void TimingQuality_measured_by_positions_is_computed_not_measured()
    {
        // 03 §2.3: RaceTimingTracker "Measured" is a computation from the cars' positions, not a direct SDK value.
        Assert.NotEqual(ValueOrigin.Measured, OriginMapping.FromTimingQuality(TimingQuality.Measured).Origin);
    }

    [Theory]
    [InlineData(RelativeGapSource.OwnLap, ValueOrigin.Computed)]
    [InlineData(RelativeGapSource.SameClassPass, ValueOrigin.Computed)]
    [InlineData(RelativeGapSource.ClassReference, ValueOrigin.Estimated)]
    [InlineData(RelativeGapSource.ScaledClassReference, ValueOrigin.Estimated)]
    [InlineData(RelativeGapSource.Distance, ValueOrigin.Estimated)]
    [InlineData(RelativeGapSource.None, ValueOrigin.Unknown)]
    public void RelativeGapSource_maps_to_origin(RelativeGapSource source, ValueOrigin expected) =>
        Assert.Equal(expected, OriginMapping.FromRelativeGapSource(source));

    [Theory]
    [InlineData(FuelConfidence.Good, ValueOrigin.Computed)]
    [InlineData(FuelConfidence.Low, ValueOrigin.Computed)]
    [InlineData(FuelConfidence.Estimate, ValueOrigin.Estimated)]
    [InlineData(FuelConfidence.None, ValueOrigin.Unknown)]
    public void FuelConfidence_maps_to_origin(FuelConfidence confidence, ValueOrigin expected) =>
        Assert.Equal(expected, OriginMapping.FromFuelConfidence(confidence));

    [Fact]
    public void Every_value_of_every_phase_2_type_is_covered_by_a_row_above()
    {
        // Invariant: a new phase 2 value must get its own decision (and a row of 03 §2.3), not fall through silently.
        Assert.Equal(3, Enum.GetValues<DataFreshness>().Length);
        Assert.Equal(4, Enum.GetValues<TimingQuality>().Length);
        Assert.Equal(6, Enum.GetValues<RelativeGapSource>().Length);
        Assert.Equal(4, Enum.GetValues<FuelConfidence>().Length);
        // Only "no value" maps to Unknown.
        foreach (var s in Enum.GetValues<RelativeGapSource>())
            Assert.Equal(s == RelativeGapSource.None, OriginMapping.FromRelativeGapSource(s) == ValueOrigin.Unknown);
        foreach (var c in Enum.GetValues<FuelConfidence>())
            Assert.Equal(c == FuelConfidence.None, OriginMapping.FromFuelConfidence(c) == ValueOrigin.Unknown);
    }

    // ================================================================ 03 §2.2 rules

    [Theory]
    [InlineData(Freshness.Fresh, Freshness.Fresh, Freshness.Fresh)]
    [InlineData(Freshness.Fresh, Freshness.Aging, Freshness.Aging)]
    [InlineData(Freshness.Stale, Freshness.Aging, Freshness.Stale)]
    [InlineData(Freshness.Lost, Freshness.Stale, Freshness.Lost)]
    public void Worst_orders_fresh_aging_stale_lost(Freshness a, Freshness b, Freshness expected)
    {
        Assert.Equal(expected, OriginMapping.Worst(a, b));
        Assert.Equal(expected, OriginMapping.Worst(b, a));
    }

    [Theory]
    // Pace 100 s: interval 1.5 × 100 = 150 s, Aging after 2 intervals = 300 s.
    [InlineData(Freshness.Fresh, 299.0, Freshness.Fresh)]
    [InlineData(Freshness.Fresh, 300.0, Freshness.Fresh)]
    [InlineData(Freshness.Fresh, 301.0, Freshness.Aging)]
    [InlineData(Freshness.Stale, 10.0, Freshness.Stale)]
    [InlineData(Freshness.Lost, 10.0, Freshness.Lost)]
    [InlineData(Freshness.Fresh, double.NaN, Freshness.Fresh)]
    public void Per_lap_value_ages_after_two_intervals_of_one_and_a_half_laps(Freshness source, double age, Freshness expected)
    {
        Assert.Equal(150.0, OriginMapping.LapCadenceSeconds(100));
        Assert.Equal(expected, OriginMapping.ForCadence(source, age, OriginMapping.LapCadenceSeconds(100)));
    }

    [Fact]
    public void Frame_and_session_info_cadences_are_those_of_03()
    {
        Assert.Equal(1.0 / 60.0, OriginMapping.FrameCadenceSeconds);
        Assert.Equal(30.0, OriginMapping.SessionInfoCadenceSeconds);
        // 0.05 s old frame value: 2 × 1/60 ≈ 0.033 s → Aging.
        Assert.Equal(Freshness.Aging, OriginMapping.ForCadence(Freshness.Fresh, 0.05, OriginMapping.FrameCadenceSeconds));
        Assert.Equal(Freshness.Fresh, OriginMapping.ForCadence(Freshness.Fresh, 59, OriginMapping.SessionInfoCadenceSeconds));
        Assert.Equal(Freshness.Aging, OriginMapping.ForCadence(Freshness.Fresh, 61, OriginMapping.SessionInfoCadenceSeconds));
        Assert.True(double.IsNaN(OriginMapping.LapCadenceSeconds(double.NaN)));
        Assert.True(double.IsNaN(OriginMapping.LapCadenceSeconds(-1)));
    }

    // ================================================================ cells: unknown is never 0

    [Fact]
    public void Cell_without_origin_or_number_is_unknown_never_zero()
    {
        Assert.Equal(ValueCell.Unknown, OriginMapping.Cell(double.NaN, ValueOrigin.Measured, Freshness.Fresh));
        Assert.Equal(ValueCell.Unknown, OriginMapping.Cell(5, ValueOrigin.Unknown, Freshness.Fresh));
        Assert.Equal(ValueCell.Unknown, OriginMapping.Cell(double.PositiveInfinity, ValueOrigin.Computed, Freshness.Fresh));
        Assert.Equal(ValueCell.Known(0, ValueOrigin.Measured, Freshness.Fresh), OriginMapping.Cell(0, ValueOrigin.Measured, Freshness.Fresh)); // a measured 0 is a value
        var mapped = OriginMapping.Cell(12.5, OriginMapping.FromTimingQuality(TimingQuality.Unavailable));
        Assert.False(mapped.IsKnown);
        Assert.True(double.IsNaN(mapped.Value));
    }

    [Fact]
    public void Degrade_makes_freshness_no_better_and_normalises_default_to_nan()
    {
        var fresh = ValueCell.Known(10, ValueOrigin.Computed, Freshness.Fresh);
        Assert.Equal(Freshness.Stale, OriginMapping.Degrade(fresh, Freshness.Stale).Freshness);
        Assert.Equal(Freshness.Lost, OriginMapping.Degrade(fresh with { Freshness = Freshness.Lost }, Freshness.Aging).Freshness);

        // default(ValueCell) holds 0 with origin Unknown: it must leave as NaN, flags kept.
        var d = OriginMapping.Degrade(default(ValueCell) with { Flags = ValueFlags.AwaitingMark }, Freshness.Fresh);
        Assert.True(double.IsNaN(d.Value));
        Assert.Equal(ValueOrigin.Unknown, d.Origin);
        Assert.Equal(ValueFlags.AwaitingMark, d.Flags);
        var r = OriginMapping.Degrade(default(RangeCell), Freshness.Fresh);
        Assert.True(double.IsNaN(r.Lo) && double.IsNaN(r.Mid) && double.IsNaN(r.Hi));
    }
}
