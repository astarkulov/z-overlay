using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Tests.RaceControl.History;

namespace ApexHUD.Tests.RaceControl.Mutations;

/// <summary>
/// QA-07M (12 §6 "первое пересечение ≥ → >"), against the mutation <c>finish-crossing-ge-to-gt</c> of
/// tools/mutation/phase3.json: a car finishes at its first line crossing at or after the checkered flag time (07 §8.1,
/// LT-28, DL-051). A crossing exactly at the flag time is "at or after" — it finishes even when the car is lapped.
/// </summary>
public sealed class FinishCrossingBoundaryTests
{
    private const uint Checkered = 0x0001; // irsdk_checkered (SDK-17)

    /// <summary>
    /// Synthetic race (Script of ReducerTests, slots 3 and 5): A laps at 90 s (lap k at 90·k), B at 100 s (lap k at
    /// 100·k). The checkered period begins at 1000.0; A crosses for lap 11 and B, a lap down, for lap 10, both exactly at
    /// 1000.0 (A laps B on the line). By 07 §8.1 both crossings are the first at or after the flag (оракул в): A and B
    /// finish. With "&gt;" B's crossing would fall to the "crossing that gave the flag" rule, which a lapped car never
    /// meets (A has more laps), and B would stay running.
    /// </summary>
    [Fact]
    public void A_lapped_car_crossing_exactly_at_the_flag_time_finishes()
    {
        var s = new Script();
        s.SessionStart(0);
        s.Register(Script.TeamA, 0);
        s.Register(Script.TeamB, 0);
        for (int k = 1; k <= 10; k++)
        {
            s.Lap(3, k, 90 * k, 90);
            if (k <= 9) s.Lap(5, k, 100 * k, 100);
        }
        s.Flag(1000.0, RacePhase.Checkered, Checkered);
        s.Lap(3, 11, 1000.0, 100);
        s.Lap(5, 10, 1000.0, 100);

        var h = s.Fold();

        Assert.Equal(1000.0, h.FlagPeriods[^1].Start);
        Assert.Equal(EntryStatus.Finished, h.Entries[h.EntryIdByCarIdx[3]].Status);
        Assert.Equal(EntryStatus.Finished, h.Entries[h.EntryIdByCarIdx[5]].Status);
    }
}
