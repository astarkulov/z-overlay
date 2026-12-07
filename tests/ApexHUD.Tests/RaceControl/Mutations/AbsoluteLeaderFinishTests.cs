using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.RaceControl.Strategy;
using ApexHUD.Tests.RaceControl.Composition;
using Calc = ApexHUD.Tests.RaceControl.Strategy.StrategyEngineTests.Calc;

namespace ApexHUD.Tests.RaceControl.Mutations;

/// <summary>
/// QA-07M (12 §6 "правило клетчатого флага"), against the mutation <c>finish-by-class-leader</c> of
/// tools/mutation/phase3.json: K_fin of every car comes from the checkered flag of the absolute leader by progress over
/// all classes (07 §8.1, 07 §13 case 3, П9), not from the leader of the car's own class.
/// </summary>
public sealed class AbsoluteLeaderFinishTests
{
    /// <summary>
    /// The Calc race of StrategyEngineTests (class 1: A, B, C at 100 s/lap; Q of class 2 leads overall at P = 50.8) with
    /// Q at 80 s/lap and 33 laps left for the leader. Rival B: P = 50.2, representative stints 20 and 22 (Ŝ 20/21/22), age
    /// a = 50.2 − 40.05 = 10.15 (visit 2 exits on CarIdxLap 41 at 0.05).
    /// By hand (оракул а; the same numbers from an independent script that restates the formulas without ApexHUD code):
    /// Q's flag in 0.2·80 + 32·80 = 2576 s; B crosses at 80 + 100·k, first crossing at or after 2576 is k = 25, so
    /// K_fin = 50.2 + 0.8 + 25 = 76, D = 25.8; n(22) = ceil((25.8 − 11.85)/22) = 1, n(21) = ceil((25.8 − 10.85)/21) = 1,
    /// n(20) = ceil((25.8 − 9.85)/20) = 1 → "1 (1–1)".
    /// From the class-1 leader A instead (the defect): flag in 0.5·100 + 32·100 = 3250 s, K_fin = 83, D = 32.8,
    /// n_mid = ceil(21.95/21) = 2, n_hi = ceil(22.95/20) = 2 → "2 (1–2)".
    /// </summary>
    [Fact]
    public void A_rivals_stops_end_at_the_absolute_leaders_flag_not_at_its_class_leaders()
    {
        var baseLive = Calc.Live();
        var cars = baseLive.Cars.SetItem(Fx.SlotOf(Calc.Q), baseLive.Cars[Fx.SlotOf(Calc.Q)] with { LastLapTime = 80 });
        var live = baseLive with
        {
            Cars = cars,
            LapsRemaining = ValueCell.Known(33, ValueOrigin.Measured, Freshness.Fresh),
        };

        var r = StrategyCalculator.Compute(Calc.History(), live, StrategySettings.Default, default);

        var b = r.Entries[Calc.B]!.StopsRemaining;
        Assert.True(b.IsKnown);
        Assert.Equal((1.0, 1.0, 1.0), (b.Lo, b.Mid, b.Hi));
    }
}
