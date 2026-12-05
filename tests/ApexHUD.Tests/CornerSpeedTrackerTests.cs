using ApexHUD.Core.Telemetry;

namespace ApexHUD.Tests;

/// <summary>
/// Corner minimum speeds from the player's own laps. Every lap is a designed speed profile on a 1 000 m track
/// (piecewise linear between the points given), driven at 60 Hz; the expected corners and minimums are the designed
/// ones, never values taken from the tracker. Sampling at 60 Hz misses an exact apex by at most one frame of travel,
/// so minimums are checked to ±0.25 m/s.
/// </summary>
public class CornerSpeedTrackerTests
{
    private const float L = 1000f;
    private const float Tol = 0.25f;

    /// <summary>Five corners: C1 at 250 m (20 m/s); a double apex at 420–460 m (22 → 23.5 → 21: one corner, 21);
    /// C3 at 600 m (25); a chicane at 740 m (24) and 780 m (22) with a real rise to 32 between them: two corners.</summary>
    private static readonly (double X, double V)[] Track =
    {
        (0, 50), (200, 50), (250, 20), (320, 50), (380, 50), (420, 22), (440, 23.5), (460, 21), (520, 50),
        (560, 50), (600, 25), (660, 50), (700, 50), (740, 24), (760, 32), (780, 22), (840, 50), (1000, 50)
    };

    private static Func<double, double> Profile((double X, double V)[] pts) => x =>
    {
        for (int i = 1; i < pts.Length; i++)
            if (x <= pts[i].X)
            {
                var (x0, v0) = pts[i - 1];
                var (x1, v1) = pts[i];
                return v0 + (v1 - v0) * (x - x0) / (x1 - x0);
            }
        return pts[^1].V;
    };

    /// <summary>Same track, one corner changed: <paramref name="apexX"/> gets <paramref name="apexV"/>.</summary>
    private static Func<double, double> With(double apexX, double apexV)
        => Profile(Track.Select(p => p.X == apexX ? (p.X, apexV) : p).ToArray());

    private sealed class Rig
    {
        public readonly CornerSpeedTracker T = new();
        public double Time = 100;
        public double Dist;
        public List<CornerSpeedRecord> Last = new();
        public float TrackLength = L;

        public Rig(double startMeters = 900) { Dist = startMeters; }

        /// <summary>Drives <paramref name="meters"/>; <paramref name="dirty"/> marks stretches (lap metres) as not clean.</summary>
        public void Drive(Func<double, double> v, double meters, Func<double, bool>? dirty = null)
        {
            double end = Dist + meters;
            while (Dist < end)
            {
                double x = Dist % L;
                Time += 1.0 / 60;
                Dist += v(x) / 60.0;
                double nx = Dist % L;
                Last = T.Update(Time, (float)(nx / L), (float)v(nx), true, dirty == null || !dirty(nx), TrackLength);
            }
        }

        /// <summary>Drives to the line (unless just past it), then <paramref name="laps"/> full laps.</summary>
        public void Laps(Func<double, double> v, int laps, Func<double, bool>? dirty = null)
        {
            double past = Dist % L;
            if (past > 1.0) Drive(v, L - past + 0.01, dirty);
            Drive(v, laps * L, dirty);
        }
    }

    private static CornerSpeedRecord ByLabel(Rig r, string label) => Assert.Single(r.Last, c => c.Label == label);

    [Fact]
    public void No_corners_before_a_clean_lap_from_the_line()
    {
        var r = new Rig(startMeters: 300);
        r.Drive(Profile(Track), 650); // to 950 m: never crossed the line
        Assert.Empty(r.Last);
        Assert.Equal(0, r.T.CornerCount);
        Assert.True(double.IsPositiveInfinity(r.T.ReferenceLapSeconds));
    }

    [Fact]
    public void Corners_come_from_the_reference_lap_merging_a_double_apex_and_splitting_a_real_chicane()
    {
        var r = new Rig();
        r.Laps(Profile(Track), 1);  // the reference lap
        Assert.Equal(5, r.T.CornerCount);
        r.Drive(Profile(Track), 1000); // a second, identical lap: its last four passes are listed, newest first
        Assert.Equal(new[] { "C5", "C4", "C3", "C2" }, r.Last.Select(c => c.Label));
        float[] designed = { 22f, 24f, 25f, 21f }; // C5 chicane part 2, C4 chicane part 1, C3, C2 (double apex)
        for (int i = 0; i < 4; i++)
        {
            Assert.InRange(r.Last[i].PlayerMinMs, designed[i] - Tol, designed[i] + Tol);
            Assert.InRange(r.Last[i].RefMinMs, designed[i] - Tol, designed[i] + Tol);
            Assert.True(r.Last[i].Comparable);
            Assert.True(r.Last[i].HasRef);
            Assert.False(r.Last[i].IsLiveCorner);
        }
    }

    [Fact]
    public void A_pass_is_compared_with_the_same_corner_on_the_reference_lap()
    {
        var r = new Rig();
        r.Laps(Profile(Track), 1);
        // Next lap: C1 (250 m) at 18 instead of 20 m/s — slower apex; stop at 400 m
        r.Drive(With(250, 18), 400.5);
        var c1 = ByLabel(r, "C1");
        Assert.InRange(c1.PlayerMinMs, 18f - Tol, 18f + Tol);
        Assert.InRange(c1.RefMinMs, 20f - Tol, 20f + Tol);
        Assert.True(c1.Comparable);
    }

    [Fact]
    public void Live_corner_shows_the_minimum_so_far()
    {
        var r = new Rig();
        r.Laps(Profile(Track), 1);
        r.Drive(Profile(Track), 230); // ≈ 230 m: braking for C1, 50 → 20 m/s over 200–250 m
        var live = r.Last[0];
        Assert.True(live.IsLiveCorner);
        Assert.Equal("C1", live.Label);
        // Still slowing down: the minimum so far is the designed speed where the car is now
        double x = r.Dist % L;
        Assert.InRange(x, 225, 240);
        float expected = (float)(50 - 30 * (x - 200) / 50);
        Assert.InRange(live.PlayerMinMs, expected - Tol, expected + Tol);
    }

    [Fact]
    public void Off_track_in_a_corner_makes_that_pass_not_comparable_and_the_lap_never_the_reference()
    {
        var r = new Rig();
        r.Laps(Profile(Track), 1); // reference: C1 at 20
        double refTime = r.T.ReferenceLapSeconds;
        // A faster lap (C1 at 30 m/s) but off track at 240–260 m
        Func<double, bool> offTrack = x => x is > 240 and < 260;
        r.Drive(With(250, 30), 330, offTrack);
        var c1 = ByLabel(r, "C1");
        Assert.False(c1.Comparable);
        Assert.InRange(c1.PlayerMinMs, 30f - Tol, 30f + Tol); // shown as driven ...
        Assert.InRange(c1.RefMinMs, 20f - Tol, 20f + Tol);    // ... but not compared
        r.Laps(With(250, 30), 0, offTrack); // finish the lap
        Assert.Equal(refTime, r.T.ReferenceLapSeconds); // faster, but not clean: no new reference
    }

    [Fact]
    public void A_faster_clean_lap_becomes_the_reference_and_a_slower_one_does_not()
    {
        var r = new Rig();
        r.Laps(Profile(Track), 1);
        double first = r.T.ReferenceLapSeconds;
        r.Laps(With(600, 30), 1); // C3 at 30 instead of 25: faster lap → new reference
        Assert.True(r.T.ReferenceLapSeconds < first);
        r.Laps(With(600, 22), 1); // slower: reference stays
        r.Drive(Profile(Track), 700);
        var c3 = ByLabel(r, "C3");
        Assert.InRange(c3.RefMinMs, 30f - Tol, 30f + Tol);
        Assert.InRange(c3.PlayerMinMs, 25f - Tol, 25f + Tol);
    }

    [Fact]
    public void A_tow_or_reset_breaks_the_lap()
    {
        var r = new Rig();
        r.Laps(Profile(Track), 1);
        double refTime = r.T.ReferenceLapSeconds;
        r.Drive(With(600, 40), 300);
        r.Dist += 150; // towed 150 m forward in one frame
        r.Drive(With(600, 40), 1000 - r.Dist % L + 0.01);
        Assert.Equal(refTime, r.T.ReferenceLapSeconds); // shorter "lap" (skipped 150 m) never becomes the reference
    }

    [Fact]
    public void A_gap_in_the_data_breaks_the_lap()
    {
        var r = new Rig();
        r.Laps(Profile(Track), 1);
        double refTime = r.T.ReferenceLapSeconds;
        r.Drive(With(600, 40), 300);
        r.Time += 2.0; // 2 s without frames
        r.Drive(With(600, 40), 1000 - r.Dist % L + 0.01);
        Assert.Equal(refTime, r.T.ReferenceLapSeconds);
    }

    [Fact]
    public void Corner_across_the_line_is_measured_across_it()
    {
        // Braking from 950 m, apex 10 m after the line at 25 m/s, back to speed at 80 m
        var pts = new (double, double)[] { (0, 28), (10, 25), (80, 50), (500, 50), (540, 30), (600, 50), (950, 50), (1000, 28) };
        var r = new Rig(startMeters: 600);
        r.Laps(Profile(pts), 1);
        Assert.Equal(2, r.T.CornerCount);
        // The corners were found at the line, halfway through this corner: that first pass is incomplete
        r.Drive(Profile(pts), 200.5);
        Assert.False(ByLabel(r, "C1").Comparable);
        // A whole pass: from braking at 950 m, across the line, to the exit
        r.Laps(Profile(pts), 1);
        r.Drive(Profile(pts), 200.5);
        var c1 = r.Last.First(c => c.Label == "C1"); // newest pass; apex at 10 m: the first corner from the line
        Assert.InRange(c1.PlayerMinMs, 25f - Tol, 25f + Tol);
        Assert.InRange(c1.RefMinMs, 25f - Tol, 25f + Tol);
        Assert.True(c1.Comparable);
    }

    [Fact]
    public void A_new_reference_set_at_the_line_does_not_cut_the_pass_through_a_corner_across_it()
    {
        var pts = new (double, double)[] { (0, 28), (10, 25), (80, 50), (500, 50), (540, 30), (600, 50), (950, 50), (1000, 28) };
        var faster = pts.Select(p => p.Item1 == 540 ? (540.0, 34.0) : p).ToArray(); // C2 taken faster: a better lap
        var r = new Rig(startMeters: 600);
        r.Laps(Profile(pts), 2);              // reference, then a whole pass through C1 on the next lap
        double first = r.T.ReferenceLapSeconds;
        r.Drive(Profile(faster), 1000 - r.Dist % L + 0.01); // faster lap ends at the line, in the middle of C1
        Assert.True(r.T.ReferenceLapSeconds < first);
        r.Drive(Profile(faster), 200);
        var c1 = r.Last.First(c => c.Label == "C1");
        Assert.True(c1.Comparable); // braking before the line + apex after it: one complete pass
        Assert.InRange(c1.PlayerMinMs, 25f - Tol, 25f + Tol);
    }

    [Fact]
    public void A_new_track_length_forgets_everything()
    {
        var r = new Rig();
        r.Laps(Profile(Track), 1);
        Assert.Equal(5, r.T.CornerCount);
        r.TrackLength = 1200f;
        r.Drive(Profile(Track), 10);
        Assert.Equal(0, r.T.CornerCount);
        Assert.Empty(r.Last);
    }

    [Fact]
    public void A_new_track_length_in_the_middle_of_a_corner_forgets_the_pass_in_progress_too()
    {
        // Regression: the live pass survived the reset and pointed at a corner of the old track (index out of range)
        var r = new Rig();
        r.Laps(Profile(Track), 1);
        r.Drive(Profile(Track), 240); // from the line into C1 (braking from 200 m, apex at 250 m)
        Assert.Contains(r.Last, c => c.IsLiveCorner && c.Label == "C1");
        r.TrackLength = 1200f;
        r.Drive(Profile(Track), 30);
        Assert.Equal(0, r.T.CornerCount);
        Assert.Empty(r.Last);
    }

    [Fact]
    public void Reset_in_the_middle_of_a_corner_leaves_no_pass_behind()
    {
        // What a backward seek in a recording does (SnapshotBuilder.Reset)
        var r = new Rig();
        r.Laps(Profile(Track), 1);
        r.Drive(Profile(Track), 240);
        Assert.Contains(r.Last, c => c.IsLiveCorner);
        r.T.Reset();
        r.Drive(Profile(Track), 30);
        Assert.Equal(0, r.T.CornerCount);
        Assert.Empty(r.Last);
    }

    [Fact]
    public void Not_driving_breaks_the_lap_but_keeps_the_reference()
    {
        var r = new Rig();
        r.Laps(Profile(Track), 1);
        double refTime = r.T.ReferenceLapSeconds;
        r.Drive(Profile(Track), 300);
        r.T.Update(r.Time + 1.0 / 60, 0.3f, 0f, false, false, L); // got out of the car
        Assert.Equal(refTime, r.T.ReferenceLapSeconds);
        Assert.Equal(5, r.T.CornerCount);
    }
}
