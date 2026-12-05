using ApexHUD.Core.Telemetry;
using ApexHUD.Tests.Support;
using Xunit;

namespace ApexHUD.Tests;

/// <summary>
/// A projected iRating change is shown only where iRacing will actually rate the race: an official race event with
/// a full, all-human, all-rated class. Everything else gets no number and an explanation. SOF is computed over the
/// known ratings and flagged as partial when some are missing. Expected values are closed-form properties
/// (equal ratings give that rating; SOF lies between the lowest and highest rating), not production output.
/// </summary>
public class IRatingGatingTests
{
    private static ManualRace Field(params ManualDriver[] drivers) => new(drivers);

    private static ManualDriver D(int idx, int ir, int cls = 1, bool ai = false) => new(idx, ClassId: cls, IRating: ir, IsAi: ai);

    private static TelemetrySnapshot Run(ManualRace r)
    {
        r.Rebuild();
        TelemetrySnapshot? last = null;
        for (int k = 1; k <= 30; k++)
        {
            double t = 100 + k / 60.0;
            last = r.Step(t, i => 2.5 - 0.01 * i + (t - 100) / 90) ?? last;
        }
        return last!;
    }

    private static IEnumerable<StandingsEntry> All(TelemetrySnapshot s) => s.Standings.SelectMany(g => g.Drivers);

    [Fact]
    public void Official_rated_race_with_known_ratings_projects_for_every_driver()
    {
        var s = Run(Field(D(0, 2000), D(1, 2000), D(2, 2000), D(3, 2000)));
        var g = Assert.Single(s.Standings);
        Assert.Null(g.IRatingNote);
        Assert.All(g.Drivers, d => Assert.True(d.HasIRDelta));
        // Equal ratings: the winner gains, the last loses, and the change never grows with a worse position
        Assert.True(g.Drivers[0].ProjectedIRDelta > 0);
        Assert.True(g.Drivers[^1].ProjectedIRDelta < 0);
        for (int i = 1; i < g.Drivers.Count; i++)
            Assert.True(g.Drivers[i].ProjectedIRDelta <= g.Drivers[i - 1].ProjectedIRDelta);
        Assert.Equal(2000, g.Sof);
        Assert.False(g.SofIsPartial);
        Assert.True(s.Session.IsOfficial);
        Assert.All(s.Relative.Where(r => r.CarIdx >= 0), r => Assert.True(r.HasIRDelta));
    }

    [Fact]
    public void Unofficial_race_shows_no_projection_but_keeps_the_SOF()
    {
        var r = Field(D(0, 2000), D(1, 2500), D(2, 1500));
        r.Official = 0;
        var s = Run(r);
        var g = Assert.Single(s.Standings);
        Assert.All(g.Drivers, d => Assert.False(d.HasIRDelta));
        Assert.Contains("unofficial", g.IRatingNote);
        Assert.InRange(g.Sof, 1501, 2499);
        Assert.False(s.Session.IsOfficial);
        Assert.All(s.Relative, e => Assert.False(e.HasIRDelta));
    }

    [Theory]
    [InlineData("Test")]
    [InlineData("Practice")]
    [InlineData("Time Trial")]
    public void Event_that_is_not_a_race_shows_no_projection(string eventType)
    {
        var r = Field(D(0, 2000), D(1, 2000), D(2, 2000));
        r.EventType = eventType;
        var s = Run(r);
        Assert.All(All(s), d => Assert.False(d.HasIRDelta));
        Assert.Contains("event type", s.Standings[0].IRatingNote);
    }

    [Fact]
    public void Practice_session_shows_no_projection()
    {
        var r = Field(D(0, 2000), D(1, 2000), D(2, 2000));
        r.SessionType = "Practice";
        var s = Run(r);
        Assert.All(All(s), d => Assert.False(d.HasIRDelta));
        Assert.Equal("not a race session", s.Standings[0].IRatingNote);
    }

    [Fact]
    public void Unknown_rating_blocks_the_projection_and_marks_the_SOF_partial()
    {
        var s = Run(Field(D(0, 2000), D(1, 2000), D(2, 0), D(3, 2000)));
        var g = Assert.Single(s.Standings);
        Assert.All(g.Drivers, d => Assert.False(d.HasIRDelta));
        Assert.Contains("unknown for 1 of 4", g.IRatingNote);
        Assert.True(g.SofIsPartial);
        Assert.Equal(2000, g.Sof);                 // over the three known (equal) ratings
        Assert.True(s.Session.OverallSofIsPartial);
        Assert.Equal(2000, s.Session.OverallSof);
    }

    [Fact]
    public void AI_in_the_class_blocks_the_projection()
    {
        var s = Run(Field(D(0, 2000), D(1, 2000, ai: true), D(2, 2000)));
        Assert.All(All(s), d => Assert.False(d.HasIRDelta));
        Assert.Contains("AI", s.Standings[0].IRatingNote);
    }

    [Fact]
    public void Single_driver_class_has_nothing_to_project()
    {
        var s = Run(Field(D(0, 2000), D(1, 2000), D(2, 3000, cls: 2)));
        var solo = s.Standings.Single(g => g.ClassId == 2);
        Assert.False(solo.Drivers[0].HasIRDelta);
        Assert.Equal("only one driver in the class", solo.IRatingNote);
        Assert.All(s.Standings.Single(g => g.ClassId == 1).Drivers, d => Assert.True(d.HasIRDelta));
    }

    [Fact]
    public void Each_class_is_gated_on_its_own()
    {
        var s = Run(Field(D(0, 2000), D(1, 2100), D(2, 3000, cls: 2), D(3, 0, cls: 2), D(4, 3100, cls: 2)));
        var c1 = s.Standings.Single(g => g.ClassId == 1);
        var c2 = s.Standings.Single(g => g.ClassId == 2);
        Assert.All(c1.Drivers, d => Assert.True(d.HasIRDelta));
        Assert.Null(c1.IRatingNote);
        Assert.False(c1.SofIsPartial);
        Assert.All(c2.Drivers, d => Assert.False(d.HasIRDelta));
        Assert.True(c2.SofIsPartial);
        Assert.InRange(c2.Sof, 3000, 3100);
    }

    [Fact]
    public void SOF_lies_between_the_lowest_and_the_highest_rating()
    {
        var s = Run(Field(D(0, 1000), D(1, 3000)));
        Assert.InRange(s.Standings[0].Sof, 1001, 2999);
        Assert.InRange(s.Session.OverallSof, 1001, 2999);
    }
}
