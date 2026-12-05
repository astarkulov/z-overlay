using System.Collections.Immutable;
using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.RaceControl.Strategy;

namespace ApexHUD.Tests.RaceControl.Strategy;

/// <summary>
/// MATH-01, pace model (07 §6). Expected values are literals: E9 from 07 §6.2 (oracle (а), recomputed by
/// tools/Verify-Oracles.ps1); the §6.4 band of E9 by hand, cross-checked with an independent PowerShell calculation
/// (noted at the test); the rest are invariants (в). Nothing is computed by the model under test.
/// </summary>
public class PaceModelTests
{
    // E9 laps in chronological order (07 §6.2).
    private static readonly double[] E9 = [104.31, 104.05, 104.62, 103.98, 104.20, 109.84, 104.12];

    [Fact]
    [Trait("Test", "T-MATH-04")]
    public void E9_first_pass_centre_mad_sigma_and_band_match_the_document()
    {
        var a = PaceModel.Analyze(E9);
        Assert.Equal(104.20, a.FirstCenter, 9);
        Assert.Equal(0.15, a.FirstMad, 9);
        Assert.Equal(0.222, a.FirstSigma, 3);      // 1.4826 · 0.15 = 0.22239
        Assert.Equal(1.563, a.Band, 3);            // max(0.667, 0.015 · 104.20 = 1.563)
    }

    [Fact]
    [Trait("Test", "T-MATH-04")]
    public void E9_excludes_109_84_and_recomputes_centre_104_16_and_mean_of_five_104_194()
    {
        var a = PaceModel.Analyze(E9);
        Assert.Equal(new[] { 109.84 }, a.Excluded);
        Assert.Equal(104.16, a.Estimate.Center, 9);
        Assert.Equal(104.194, a.Estimate.Average5, 9);
        Assert.Equal(6, a.Estimate.CleanLaps);
    }

    [Fact]
    [Trait("Test", "T-MATH-04")]
    public void E9_scenario_band_is_max_of_0_2_percent_and_sigma()
    {
        // Hand calculation after the exclusion: kept 103.98 104.05 104.12 104.20 104.31 104.62 → c = 104.16;
        // |x − c| sorted 0.04 0.04 0.11 0.15 0.18 0.46 → MAD = 0.13, σ̂ = 1.4826·0.13 = 0.192738;
        // δ = max(0.002·104.16 = 0.20832, 0.192738) = 0.20832 → 103.95168 … 104.36832.
        // Cross-checked by an independent PowerShell calculation (median/MAD by hand, not this model).
        var p = PaceModel.Estimate(E9);
        Assert.Equal(0.192738, p.Sigma, 6);
        Assert.Equal(103.95168, p.Low, 6);
        Assert.Equal(104.36832, p.High, 6);
        // 6 clean laps, σ̂ = 0.185 % ≤ 0.5 % → strong (07 §9)
        Assert.Equal(Strength.Strong, p.Strength);
    }

    [Fact]
    [Trait("Test", "T-MATH-04")]
    public void Band_floor_is_1_5_percent_of_the_centre_when_the_spread_is_zero()
    {
        // Laps 100 ×5, 101.4, 103.0 (by hand): c = 100, MAD = 0 → σ̂ = 0 → band = max(0, 0.015·100) = 1.5.
        // |101.4 − 100| = 1.4 stays; |103 − 100| = 3 is excluded. Recomputed c of 100 ×5 and 101.4 = 100.
        var a = PaceModel.Analyze([100, 100, 100, 100, 100, 101.4, 103.0]);
        Assert.Equal(1.5, a.Band, 9);
        Assert.Equal(new[] { 103.0 }, a.Excluded);       // |101.4 − 100| = 1.4 ≤ 1.5 stays
        Assert.Equal(100, a.Estimate.Center, 9);
        Assert.Equal(6, a.Estimate.CleanLaps);
    }

    [Fact]
    [Trait("Test", "T-MATH-04")]
    public void Window_is_the_last_seven_laps()
    {
        // 9 laps: the first two (200, 200) are outside the window, so they are neither centre nor outliers.
        var a = PaceModel.Analyze([200, 200, 100, 100, 100, 100, 100, 100, 100]);
        Assert.Equal(7, a.Window.Count);
        Assert.Empty(a.Excluded);
        Assert.Equal(100, a.Estimate.Center, 9);
    }

    [Fact]
    [Trait("Test", "T-MATH-06")]
    public void No_clean_laps_is_unknown_not_zero()
    {
        var p = PaceModel.Estimate([]);
        Assert.True(double.IsNaN(p.Center));
        Assert.True(double.IsNaN(p.Sigma));
        Assert.True(double.IsNaN(p.Average5));
        Assert.True(double.IsNaN(p.Low));
        Assert.Equal(Strength.None, p.Strength);
        Assert.Equal(0, p.CleanLaps);

        // Invalid times are not laps.
        var q = PaceModel.Estimate([double.NaN, 0, -3]);
        Assert.True(double.IsNaN(q.Center));
        Assert.Equal(Strength.None, q.Strength);
    }

    [Fact]
    [Trait("Test", "T-MATH-06")]
    public void Mean_of_five_is_unknown_below_five_laps()
    {
        var p = PaceModel.Estimate([100, 101, 102]);
        Assert.Equal(101, p.Center, 9);
        Assert.True(double.IsNaN(p.Average5));
        Assert.Equal(Strength.Medium, p.Strength);   // 3–4 laps (07 §9)
    }

    [Theory]
    [Trait("Test", "T-MATH-04")]
    [InlineData(0, 0.0, Strength.None)]
    [InlineData(1, 0.0, Strength.Weak)]
    [InlineData(2, 0.0, Strength.Weak)]
    [InlineData(3, 0.0, Strength.Medium)]
    [InlineData(4, 0.0, Strength.Medium)]
    [InlineData(5, 0.5, Strength.Strong)]   // 0.5 / 100 = 0.5 % — the limit
    [InlineData(5, 0.6, Strength.Medium)]   // 0.6 % — too wide for strong
    public void Strength_follows_the_table_of_07_9(int laps, double sigma, Strength expected)
        => Assert.Equal(expected, PaceModel.StrengthOf(laps, sigma, 100));

    // ------------------------------------------------------------------ clean laps (07 §6.1)

    private static LapRecord Lap(int n, double time, LapFlags flags = LapFlags.None,
        LapTimeSource source = LapTimeSource.SdkLastLap, int stint = 1, int driver = 0) => new()
    {
        LapNumber = n,
        CrossingTime = 1000 + n * 100,
        LapTime = time,
        Source = source,
        Flags = flags,
        StintNumber = stint,
        DriverId = driver,
    };

    [Theory]
    [Trait("Test", "T-MATH-04")]
    [InlineData(LapFlags.PitIn)]
    [InlineData(LapFlags.PitOut)]
    [InlineData(LapFlags.Caution)]
    [InlineData(LapFlags.AfterGap)]
    [InlineData(LapFlags.Backfilled)]
    [InlineData(LapFlags.Tow)]
    [InlineData(LapFlags.OffWorld)]
    [InlineData(LapFlags.FirstLap)]
    public void A_lap_with_any_disqualifying_flag_is_not_clean(LapFlags flag)
    {
        Assert.True(PaceModel.IsClean(Lap(5, 100)));
        Assert.False(PaceModel.IsClean(Lap(5, 100, flag)));
        Assert.False(PaceModel.IsClean(Lap(5, 100, flag | LapFlags.Clean)));
    }

    [Fact]
    [Trait("Test", "T-MATH-04")]
    public void Unknown_time_source_or_time_is_not_clean()
    {
        Assert.True(PaceModel.IsClean(Lap(5, 100, source: LapTimeSource.CrossingDelta)));
        Assert.False(PaceModel.IsClean(Lap(5, 100, source: LapTimeSource.Unknown)));
        Assert.False(PaceModel.IsClean(Lap(5, double.NaN)));
        Assert.False(PaceModel.IsClean(Lap(5, 0)));
    }

    private static EntryHistory Entry(IEnumerable<LapRecord> laps, int currentDriver, params StintRecord[] stints) =>
        new(0, new EntryIdentity { Key = new EntryKey { CarIdx = 1 } }, EntryStatus.Running,
            laps.ToImmutableList(), ImmutableList<PitVisit>.Empty, stints.ToImmutableList(),
            ImmutableList<DriverSpell>.Empty, TireHistory.Empty, HistoryCoverage.Full)
        { CurrentDriverId = currentDriver };

    [Fact]
    [Trait("Test", "T-MATH-04")]
    public void Window_prefers_the_current_stint_then_the_same_driver_then_the_entry()
    {
        // Stint 1: driver 7, laps 1–6 at 101 s. Stint 2: driver 8, laps 7–10 at 103 s. Stint 3 (current): driver 7,
        // laps 11–13 at 100 s (lap 11 is PitOut → not clean). Current stint gives 12, 13 (2 laps); same driver adds
        // 6, 5, 4, 3, 2 (5 laps, most recent first) → window = laps 2–6 (101) and 12–13 (100): no lap of driver 8.
        var laps = new List<LapRecord>();
        for (int n = 1; n <= 6; n++) laps.Add(Lap(n, 101, stint: 1, driver: 7));
        for (int n = 7; n <= 10; n++) laps.Add(Lap(n, 103, stint: 2, driver: 8));
        laps.Add(Lap(11, 130, LapFlags.PitOut, stint: 3, driver: 7));
        laps.Add(Lap(12, 100, stint: 3, driver: 7));
        laps.Add(Lap(13, 100, stint: 3, driver: 7));
        var entry = Entry(laps, 7, new StintRecord { StintNumber = 1 }, new StintRecord { StintNumber = 2 }, new StintRecord { StintNumber = 3 });

        var window = PaceModel.SelectWindow(entry);
        Assert.Equal(new[] { 2, 3, 4, 5, 6, 12, 13 }, window.Select(l => l.LapNumber));
        // Median of 101 ×5 and 100 ×2 = 101.
        Assert.Equal(101, PaceModel.ForEntry(entry).Center, 9);
    }

    [Fact]
    [Trait("Test", "T-MATH-04")]
    public void Window_falls_back_to_other_drivers_when_the_driver_has_too_few_laps()
    {
        // Current stint 2 (driver 8): laps 5–6. Driver 8 has nothing else; entry adds 4, 3, 2, 1 (driver 7) → 6 laps.
        var laps = new List<LapRecord>();
        for (int n = 1; n <= 4; n++) laps.Add(Lap(n, 102, stint: 1, driver: 7));
        laps.Add(Lap(5, 100, stint: 2, driver: 8));
        laps.Add(Lap(6, 100, stint: 2, driver: 8));
        var entry = Entry(laps, 8, new StintRecord { StintNumber = 1 }, new StintRecord { StintNumber = 2 });

        Assert.Equal(new[] { 1, 2, 3, 4, 5, 6 }, PaceModel.SelectWindow(entry).Select(l => l.LapNumber));
    }

    [Fact]
    [Trait("Test", "T-MATH-06")]
    public void Entry_without_clean_laps_has_unknown_pace()
    {
        var entry = Entry([Lap(1, 120, LapFlags.FirstLap), Lap(2, 140, LapFlags.Caution)], 0, new StintRecord { StintNumber = 1 });
        var p = PaceModel.ForEntry(entry);
        Assert.True(double.IsNaN(p.Center));
        Assert.Equal(Strength.None, p.Strength);
    }
}
