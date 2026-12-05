using ApexHUD.Core.Telemetry;
using ApexHUD.Core.Telemetry.Engines;
using ApexHUD.Tests.Support;
using Xunit;

namespace ApexHUD.Tests;

/// <summary>
/// iRacing reuses a CarIdx when someone leaves and another entry joins. The newcomer must not inherit the previous
/// car's pit stops, timing history or start position; a driver swap inside a team (team racing) must keep them.
/// </summary>
public class CarIdentityTests
{
    // Car 2 drives in at t=110, stands in its box 113–133, leaves pit road at 136. Car 3 runs ~0.46 lap behind
    // car 2's original position, so after the stop car 3 trails car 2 by about 21 s (a measured interval).
    private static double? X(double t, int i) => i switch
    {
        0 => 1.60 + (t - 100) / 90,
        1 => 1.55 + (t - 100) / 90,
        2 => t < 113 ? 1.46 + (t - 100) / 90 : t < 133 ? 1.46 + 13 / 90.0 : 1.46 + (t - 120) / 90,
        3 => 1.00 + (t - 100) / 90,
        _ => null
    };

    private static (int Surface, bool PitRoad) Surface(double t, int i)
    {
        if (i != 2) return (3, false);
        if (t >= 110 && t < 113) return (2, true);
        if (t >= 113 && t < 133) return (1, true);
        if (t >= 133 && t < 136) return (2, true);
        return (3, false);
    }

    private static ManualRace NewRace(bool teamRacing = false)
    {
        var r = new ManualRace(
            new ManualDriver(0, TeamId: 500), new ManualDriver(1, TeamId: 501),
            new ManualDriver(2, TeamId: 502), new ManualDriver(3, TeamId: 503))
        { TeamRacing = teamRacing };
        r.Rebuild();
        return r;
    }

    private static TelemetrySnapshot Advance(ManualRace r, ref double t, double until)
    {
        TelemetrySnapshot? last = null;
        while (t < until)
        {
            t += 1.0 / 60;
            double now = t;
            last = r.Step(now, i => X(now, i), 4, f =>
            {
                for (int i = 0; i < 4; i++)
                {
                    var (s, p) = Surface(now, i);
                    f.Write("CarIdxTrackSurface", s, i);
                    f.Write("CarIdxOnPitRoad", p, i);
                }
            }) ?? last;
        }
        return last!;
    }

    [Fact]
    public void Reassigned_CarIdx_starts_with_a_clean_history()
    {
        var r = NewRace();
        double t = 100;
        var before = Advance(r, ref t, 200);
        Assert.Equal(1, ManualRace.Entry(before, 2).PitStops);
        Assert.Equal(TimingQuality.Measured, ManualRace.Entry(before, 3).IntervalQuality);
        var order = before.Standings[0].Drivers.Select(d => d.CarIdx).ToList();
        Assert.Equal(2, order[order.IndexOf(3) - 1]); // car 2 is directly ahead of car 3

        r.Drivers[2] = r.Drivers[2] with { UserId = 424242, TeamId = 777 }; // someone else now has CarIdx 2
        r.Rebuild();
        var after = Advance(r, ref t, t + 1.0 / 60);

        Assert.Equal(1, r.Builder.Diagnostics.CarIdxReassignments);
        var e2 = ManualRace.Entry(after, 2);
        Assert.Equal(0, e2.PitStops);
        Assert.Equal(PitVisitKind.None, e2.LastPitVisit);
        // Car 3's interval to car 2 used car 2's timing history; that history belonged to the previous entry
        Assert.NotEqual(TimingQuality.Measured, ManualRace.Entry(after, 3).IntervalQuality);
    }

    [Fact]
    public void Driver_swap_in_team_racing_keeps_the_car_history()
    {
        var r = NewRace(teamRacing: true);
        double t = 100;
        Advance(r, ref t, 200);

        r.Drivers[2] = r.Drivers[2] with { UserId = 424242, Name = "Second Driver" }; // same team, new driver
        r.Rebuild();
        var after = Advance(r, ref t, t + 1.0 / 60);

        Assert.Equal(0, r.Builder.Diagnostics.CarIdxReassignments);
        Assert.Equal(1, ManualRace.Entry(after, 2).PitStops);
        Assert.Equal(TimingQuality.Measured, ManualRace.Entry(after, 3).IntervalQuality);
    }

    [Fact]
    public void Republished_SessionInfo_with_the_same_entries_resets_nothing()
    {
        var r = NewRace();
        double t = 100;
        Advance(r, ref t, 200);
        r.Rebuild(); // new version, same content
        var after = Advance(r, ref t, t + 1.0 / 60);
        Assert.Equal(0, r.Builder.Diagnostics.CarIdxReassignments);
        Assert.Equal(1, ManualRace.Entry(after, 2).PitStops);
    }

    [Fact]
    public void Team_change_in_team_racing_is_a_new_entry()
    {
        var r = NewRace(teamRacing: true);
        double t = 100;
        Advance(r, ref t, 200);
        r.Drivers[2] = r.Drivers[2] with { TeamId = 999, UserId = 424242 };
        r.Rebuild();
        var after = Advance(r, ref t, t + 1.0 / 60);
        Assert.Equal(1, r.Builder.Diagnostics.CarIdxReassignments);
        Assert.Equal(0, ManualRace.Entry(after, 2).PitStops);
    }

    [Fact]
    public void New_subsession_is_not_reported_as_a_reassignment()
    {
        var r = NewRace();
        double t = 100;
        Advance(r, ref t, 200);
        r.SubSessionId = 778;
        r.Drivers[2] = r.Drivers[2] with { UserId = 424242 };
        r.Rebuild();
        var after = Advance(r, ref t, t + 1.0 / 60);
        Assert.Equal(0, r.Builder.Diagnostics.CarIdxReassignments);
        Assert.Equal(0, ManualRace.Entry(after, 2).PitStops); // reset anyway: a new session starts from scratch
    }
}
