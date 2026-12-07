using System.Collections.Immutable;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;
using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.Telemetry.TrackMap;
using ApexHUD.Core.Theme;
using ApexHUD.Tests.Compliance;
using ApexHUD.Tests.RaceControl.UI;
using ApexHUD.Windows.RaceControl;
using ApexHUD.Windows.RaceControl.Controls.Charts;
using ApexHUD.Windows.RaceControl.Shell;
using ApexHUD.Windows.RaceControl.Views.Pace;
using ApexHUD.Windows.RaceControl.Views.Stints;
using ApexHUD.Windows.RaceControl.Views.TrackMap;

namespace ApexHUD.Tests.RaceControl.Charts;

/// <summary>
/// Synthetic history for the chart tests (VIZ-01). Every number is a literal of the scenario; no real names or ids.
/// Times are session seconds; the race starts at 0.
/// </summary>
internal static class ChartData
{
    public static EntryIdentity Identity(int carIdx, string number, string team, int classId = 1, bool paceCar = false) => new()
    {
        Key = new EntryKey { CarIdx = carIdx },
        CarIdx = carIdx,
        CarNumber = number,
        TeamName = team,
        ClassId = classId,
        ClassName = classId == 1 ? "GT3" : "LMP2",
        IsPaceCar = paceCar,
    };

    public static EntryHistory Entry(
        int id, string number, string team,
        IEnumerable<StintRecord>? stints = null,
        IEnumerable<PitVisit>? visits = null,
        IEnumerable<LapRecord>? laps = null,
        IEnumerable<DriverSpell>? spells = null,
        TireHistory? tires = null,
        int classId = 1,
        bool paceCar = false) =>
        new(id, Identity(id, number, team, classId, paceCar), EntryStatus.Running,
            (laps ?? []).ToImmutableList(), (visits ?? []).ToImmutableList(), (stints ?? []).ToImmutableList(),
            (spells ?? []).ToImmutableList(), tires ?? TireHistory.Empty, HistoryCoverage.Full)
        {
            FirstSeenSessionTime = 0,
        };

    public static RaceHistoryState History(
        IEnumerable<EntryHistory> entries, IEnumerable<GapPeriod>? gaps = null, int? own = 0,
        IEnumerable<int>? watch = null, double lastTime = 36000, int trackId = 0)
    {
        var list = entries.ToImmutableArray();
        var slots = Enumerable.Repeat(-1, LiveRaceSample.MaxCars).ToArray();
        foreach (var e in list) slots[e.Identity.CarIdx] = e.EntryId;
        var timeline = new TimelineInfo { TimelineId = Guid.Empty, RaceKey = RaceKey.Simulation("viz-01", 1), CoverageStartSessionTime = 0 };
        return new RaceHistoryState(timeline, 100, lastTime, list, ImmutableArray<DriverRecord>.Empty,
            ImmutableList<FlagPeriod>.Empty, (gaps ?? []).ToImmutableList(), ImmutableDictionary<Guid, ManualObservation>.Empty,
            own, (watch ?? []).ToImmutableHashSet())
        {
            EntryIdByCarIdx = slots.ToImmutableArray(),
            Session = new RaceSessionRecord
            {
                StartedSessionTime = 0,
                Start = new SessionStartedPayload { TrackId = trackId },
                Names = new SessionDescriptor { TrackConfig = "" },
            },
        };
    }

    public static GapPeriod Gap(GapReason reason, double from, double to) => new(reason, from, to, 0, 0, 0, 1, 1);

    public static RaceControlFrame Frame(RaceHistoryState h, long version = 1, double now = 36000, LiveRaceSample? live = null) => new()
    {
        HistoryVersion = version,
        SessionTime = now,
        History = h,
        Live = live,
    };

    public static LapRecord Lap(int number, double crossing, double time, LapFlags flags = LapFlags.None) => new()
    {
        LapNumber = number,
        CrossingTime = crossing,
        LapTime = time,
        Source = LapTimeSource.SdkLastLap,
        Flags = flags,
    };

    /// <summary>Walks a drawing and returns every leaf drawing (geometry, glyph run).</summary>
    public static IEnumerable<Drawing> Leaves(Drawing? d)
    {
        if (d == null) yield break;
        if (d is DrawingGroup g)
        {
            foreach (var c in g.Children)
                foreach (var leaf in Leaves(c))
                    yield return leaf;
        }
        else yield return d;
    }
}

/// <summary>
/// StintTimelineTests (VIZ-01, 14): lanes from stints, the sum of durations equals the interval, history gaps are
/// visible on the axis. The three notions of 05 §7.3 (DL-027) stay apart: an observation gap is a range without data
/// (bars are cut, nothing is drawn inside, no line joins its sides); a stint boundary at a gap is not a pit visit (no
/// pit mark); service uncertainty is a «?» on the lane. Pure geometry and builders here; WPF drawing below in
/// <see cref="StintTimelineRenderTests"/>.
/// </summary>
public class StintTimelineTests
{
    // ---------------- Lanes from stints ----------------

    [Fact]
    public void Bars_come_from_stints_and_bars_plus_pit_lane_time_equal_the_lane_interval()
    {
        // Stint 1: 600 → entry of visit 1 at 2400; visit 1: 2400 → exit 2460; stint 2: 2460 → open; now 4000
        var e = ChartData.Entry(0, "17", "Team A",
            stints:
            [
                new StintRecord { StintNumber = 1, StartTime = 600, EndTime = 2400, EndVisit = 1 },
                new StintRecord { StintNumber = 2, StartVisit = 1, StartTime = 2460 },
            ],
            visits: [new PitVisit { VisitNumber = 1, EntryTime = 2400, ExitTime = 2460, Kind = VisitKind.Stop, End = VisitEnd.Completed }]);
        var h = ChartData.History([e]);
        var lane = StintLaneBuilder.Build(h, e, TimelineGaps.FromHistory(h), now: 4000, isOwn: true);

        Assert.Equal(2, lane.Bars.Length);
        Assert.Equal(new StintBar(1, 600, 2400, CoverageFlags.Full, "", false), lane.Bars[0]);
        Assert.Equal(new StintBar(2, 2460, 4000, CoverageFlags.Full, "", true), lane.Bars[1]);
        // 1800 + 1540 of stints + 60 of pit lane = 3400 = 4000 − 600
        Assert.Equal(3340, lane.Bars.Sum(b => b.Duration), 9);
        Assert.Equal(3400, lane.Bars.Sum(b => b.Duration) + 60, 9);
        Assert.Equal(3400, lane.End - lane.Start, 9);

        var pit = Assert.Single(lane.Pits);
        Assert.Equal(2400, pit.Time);
        Assert.Equal(2460, pit.EndTime);
        Assert.False(pit.InProgress);
        Assert.True(pit.ServiceUnknown); // tyres not observed: «?», not «not changed» (04 §6.2)
        Assert.Equal(TyreMark.Unknown, pit.Tyres);
    }

    [Fact]
    public void A_restart_gap_of_seven_hours_is_a_range_without_data_and_not_a_pit_stop()
    {
        // 06 §14.4 / SC-25: history 0 → 7200, ApexHUD off for 7 h, back at 32400; the reducer split the stint
        // (PartialEnd before, PartialStart after, HIST-01-f1) and created no visit
        var e = ChartData.Entry(0, "17", "Team A",
            stints:
            [
                new StintRecord { StintNumber = 1, StartTime = 0, Coverage = CoverageFlags.PartialEnd | CoverageFlags.Gap },
                new StintRecord { StintNumber = 2, StartTime = 32400, Coverage = CoverageFlags.PartialStart },
            ]);
        var h = ChartData.History([e], [ChartData.Gap(GapReason.ProcessRestart, 7200, 32400)]);
        var gaps = TimelineGaps.FromHistory(h);
        var lane = StintLaneBuilder.Build(h, e, gaps, now: 36000, isOwn: true);

        var band = Assert.Single(gaps);
        Assert.Equal(7200, band.From);
        Assert.Equal(32400, band.To);
        Assert.Equal("⚠ разрыв данных 7 ч 00 мин", band.Caption);

        // Bars stop at the gap and resume after it: nothing inside (7200, 32400)
        Assert.Equal(new[] { (1, 0.0, 7200.0), (2, 32400.0, 36000.0) }, lane.Bars.Select(b => (b.StintNumber, b.Start, b.End)).ToArray());
        Assert.All(lane.Bars, b => Assert.False(b.Start < 32400 && b.End > 7200));
        // 7200 + 3600 of bars + 25200 of gap = 36000
        Assert.Equal(10800, lane.Bars.Sum(b => b.Duration), 9);
        Assert.Equal(36000, lane.Bars.Sum(b => b.Duration) + band.Duration, 9);

        // Stint boundary by a gap is not a visit: no pit mark, no tyre square (DL-027)
        Assert.Empty(lane.Pits);
        // Service in the gap is unknown: one «?» at the end of the gap
        var q = Assert.Single(lane.UnknownService);
        Assert.Equal(32400, q.Time);
        Assert.Equal("обслуживание в разрыве неизвестно: 7 ч 00 мин", q.Reason);
    }

    [Fact]
    public void A_short_gap_on_track_cuts_the_bar_of_the_same_stint_and_says_service_is_unknown()
    {
        // SourceStale 1000 → 1030 with the car on track: one stint marked Gap, not split (05 §7.3)
        var e = ChartData.Entry(0, "17", "Team A",
            stints: [new StintRecord { StintNumber = 1, StartTime = 0, Coverage = CoverageFlags.Gap }]);
        var h = ChartData.History([e], [ChartData.Gap(GapReason.SourceStale, 1000, 1030)]);
        var lane = StintLaneBuilder.Build(h, e, TimelineGaps.FromHistory(h), now: 2000);

        Assert.Equal(new[] { (1, 0.0, 1000.0), (1, 1030.0, 2000.0) }, lane.Bars.Select(b => (b.StintNumber, b.Start, b.End)).ToArray());
        Assert.Empty(lane.Pits);
        var q = Assert.Single(lane.UnknownService);
        Assert.Equal(1030, q.Time);
        Assert.Equal("обслуживание в разрыве неизвестно: 30 с", q.Reason);
    }

    [Fact]
    public void A_visit_closed_by_a_gap_is_a_pit_mark_with_unknown_service_and_no_second_question_mark()
    {
        // The car was in the pit when ApexHUD stopped: visit «end unknown», stint split by this visit (DL-027)
        var e = ChartData.Entry(0, "17", "Team A",
            stints:
            [
                new StintRecord { StintNumber = 1, StartTime = 0, EndTime = 7000, EndVisit = 1 },
                new StintRecord { StintNumber = 2, StartTime = 32400, Coverage = CoverageFlags.PartialStart },
            ],
            visits: [new PitVisit { VisitNumber = 1, EntryTime = 7000, Kind = VisitKind.Unknown, End = VisitEnd.EndUnknown }]);
        var h = ChartData.History([e], [ChartData.Gap(GapReason.ProcessRestart, 7200, 32400)]);
        var lane = StintLaneBuilder.Build(h, e, TimelineGaps.FromHistory(h), now: 36000);

        var pit = Assert.Single(lane.Pits);
        Assert.Equal(7000, pit.Time);
        Assert.True(double.IsNaN(pit.EndTime));
        Assert.True(pit.ServiceUnknown);
        Assert.False(pit.InProgress);
        Assert.Empty(lane.UnknownService); // the visit already carries the «?»
        Assert.Equal(new[] { (0.0, 7000.0), (32400.0, 36000.0) }, lane.Bars.Select(b => (b.Start, b.End)).ToArray());
    }

    [Fact]
    public void Stint_ending_at_a_visit_whose_entry_was_not_seen_ends_at_the_first_known_moment_of_that_visit()
    {
        var e = ChartData.Entry(0, "17", "Team A",
            stints:
            [
                new StintRecord { StintNumber = 1, StartTime = 0, EndVisit = 1, Coverage = CoverageFlags.PartialEnd },
                new StintRecord { StintNumber = 2, StartVisit = 1, StartTime = 1300 },
            ],
            visits: [new PitVisit { VisitNumber = 1, StallStart = 1250, ExitTime = 1300, Kind = VisitKind.Stop, End = VisitEnd.Completed }]);
        var h = ChartData.History([e]);
        var lane = StintLaneBuilder.Build(h, e, ImmutableArray<GapBand>.Empty, now: 2000);
        Assert.Equal(new[] { (0.0, 1250.0), (1300.0, 2000.0) }, lane.Bars.Select(b => (b.Start, b.End)).ToArray());
        Assert.Equal(1250, Assert.Single(lane.Pits).Time);
    }

    [Fact]
    public void Open_visit_is_the_pit_in_progress_up_to_now()
    {
        var e = ChartData.Entry(0, "17", "Team A",
            stints: [new StintRecord { StintNumber = 1, StartTime = 0, EndTime = 1900, EndVisit = 1 }],
            visits: [new PitVisit { VisitNumber = 1, EntryTime = 1900, Kind = VisitKind.Stop, End = VisitEnd.Open }]);
        var lane = StintLaneBuilder.Build(ChartData.History([e]), e, ImmutableArray<GapBand>.Empty, now: 2000);
        var pit = Assert.Single(lane.Pits);
        Assert.True(pit.InProgress);
        Assert.Equal(2000, pit.EndTime);
        Assert.False(Assert.Single(lane.Bars).Open); // stint 1 ended at the visit
    }

    [Fact]
    public void Driver_changes_sit_over_their_visit_or_alone_when_no_visit_explains_them()
    {
        var e = ChartData.Entry(0, "17", "Team A",
            stints:
            [
                new StintRecord { StintNumber = 1, StartTime = 0, EndTime = 1000, EndVisit = 1 },
                new StintRecord { StintNumber = 2, StartVisit = 1, StartTime = 1080 },
            ],
            visits: [new PitVisit { VisitNumber = 1, EntryTime = 1000, ExitTime = 1080, DriverBefore = 0, DriverAfter = 1, Kind = VisitKind.Stop, End = VisitEnd.Completed }],
            spells:
            [
                new DriverSpell { DriverId = 0, StartTime = 0 },
                new DriverSpell { DriverId = 1, StartTime = 1100 }, // SessionInfo lag after the visit: same change
                new DriverSpell { DriverId = 2, StartTime = 3000 }, // no visit explains it
            ]);
        var lane = StintLaneBuilder.Build(ChartData.History([e]), e, ImmutableArray<GapBand>.Empty, now: 4000);
        Assert.Equal(new[] { new DriverChangeMark(1000, 1, true), new DriverChangeMark(3000, 2, false) }, lane.DriverChanges.ToArray());
        Assert.True(Assert.Single(lane.Pits).DriverChange);
    }

    [Theory]
    [InlineData(TyreChangeOutcome.Changed, TyreChangeOutcome.Changed, ValueOrigin.Manual, TyreMark.ChangedManual)]
    [InlineData(TyreChangeOutcome.NotChanged, TyreChangeOutcome.NotChanged, ValueOrigin.Manual, TyreMark.NotChangedManual)]
    [InlineData(TyreChangeOutcome.NotChanged, TyreChangeOutcome.PossiblyChanged, ValueOrigin.Manual, TyreMark.Possibly)]
    [InlineData(TyreChangeOutcome.NotChanged, TyreChangeOutcome.Unknown, ValueOrigin.Manual, TyreMark.Possibly)]
    [InlineData(TyreChangeOutcome.Changed, TyreChangeOutcome.Changed, ValueOrigin.Measured, TyreMark.OwnSdk)]
    [InlineData(TyreChangeOutcome.Unknown, TyreChangeOutcome.Unknown, ValueOrigin.Manual, TyreMark.Unknown)]
    public void Tyre_sign_follows_09_6_8(TyreChangeOutcome front, TyreChangeOutcome rear, ValueOrigin origin, TyreMark expected)
    {
        var tires = TireHistory.Empty with
        {
            Visits = [new TireVisitOutcome(1, 20, front, front, rear, rear, origin)],
        };
        var e = ChartData.Entry(0, "17", "Team A", tires: tires);
        Assert.Equal(expected, StintLaneBuilder.TyresOf(e, 1));
        Assert.Equal(TyreMark.Unknown, StintLaneBuilder.TyresOf(e, 2)); // not observed: «?»
    }

    // ---------------- Gaps on the axis ----------------

    [Fact]
    public void Gaps_are_sorted_open_ends_reach_infinity_and_observed_parts_plus_gaps_equal_the_interval()
    {
        var h = ChartData.History([ChartData.Entry(0, "1", "A")],
        [
            ChartData.Gap(GapReason.SourceLost, 5000, double.NaN),
            ChartData.Gap(GapReason.ChannelOverflow, 1000, 1010),
            ChartData.Gap(GapReason.LateJoin, double.NaN, 100),
            ChartData.Gap(GapReason.Reconnect, 3000, 3000), // empty: dropped
        ]);
        var gaps = TimelineGaps.FromHistory(h);
        Assert.Equal(3, gaps.Length);
        Assert.Equal(new[] { double.NegativeInfinity, 1000, 5000 }, gaps.Select(g => g.From).ToArray());
        Assert.Equal(new[] { 100, 1010, double.PositiveInfinity }, gaps.Select(g => g.To).ToArray());
        Assert.True(gaps[0].IsHistoryStart);
        Assert.Equal("нет данных: до начала истории", gaps[0].Caption);
        Assert.Equal("⚠ разрыв данных · идёт", gaps[2].Caption);

        var observed = TimelineGaps.Observed(0, 6000, gaps);
        Assert.Equal(new[] { new TimeRange(100, 1000), new TimeRange(1010, 5000) }, observed.ToArray());
        // 900 + 3990 observed + 100 + 10 + 1000 in gaps = 6000
        Assert.Equal(4890, observed.Sum(r => r.Duration), 9);

        Assert.True(TimelineGaps.GapBetween(990, 1020, gaps));
        Assert.False(TimelineGaps.GapBetween(1020, 4990, gaps));
        Assert.True(TimelineGaps.IsInsideGap(1005, gaps));
        Assert.False(TimelineGaps.IsInsideGap(1010, gaps));
        Assert.Equal("⚠ 2 разрыва данных · 10 с · идёт", TimelineGaps.Summary(gaps));
    }

    [Theory]
    [InlineData(23, "23 с")]
    [InlineData(59.4, "59 с")]
    [InlineData(245, "4 мин 05 с")]
    [InlineData(3600, "1 ч 00 мин")]
    [InlineData(25200, "7 ч 00 мин")]
    [InlineData(25229, "7 ч 00 мин")]
    [InlineData(25231, "7 ч 01 мин")]
    public void Gap_durations_read_as_in_09_2_6(double seconds, string expected) =>
        Assert.Equal(expected, TimelineGaps.FormatDuration(seconds));

    [Theory]
    [InlineData(1, "круг")]
    [InlineData(2, "круга")]
    [InlineData(5, "кругов")]
    [InlineData(11, "кругов")]
    [InlineData(21, "круг")]
    [InlineData(104, "круга")]
    public void Russian_plural(int n, string expected) => Assert.Equal(expected, TimelineGaps.Plural(n, "круг", "круга", "кругов"));

    // ---------------- Shared time axis (10 §6.1) ----------------

    [Fact]
    public void Axis_presets_follow_the_live_edge_until_the_user_moves_it()
    {
        var axis = new ChartTimeAxis();
        int ranges = 0;
        axis.RangeChanged += (_, _) => ranges++;
        axis.UpdateLive(0, 36000);
        Assert.Equal((0.0, 36000.0), (axis.Start, axis.End)); // «Гонка»
        Assert.True(axis.FollowLive);

        axis.SetPreset(TimeRangePreset.Hours2);
        Assert.Equal((28800.0, 36000.0), (axis.Start, axis.End));
        axis.UpdateLive(0, 36100);
        Assert.Equal((28900.0, 36100.0), (axis.Start, axis.End));

        axis.Pan(-600); // drag: «● Сейчас» off
        Assert.False(axis.FollowLive);
        Assert.Equal((28300.0, 35500.0), (axis.Start, axis.End));
        axis.UpdateLive(0, 36200); // the range stays where the user left it
        Assert.Equal((28300.0, 35500.0), (axis.Start, axis.End));
        axis.Pan(+5000); // not past now
        Assert.Equal((29000.0, 36200.0), (axis.Start, axis.End));

        axis.GoLive(); // End
        Assert.True(axis.FollowLive);
        Assert.Equal((29000.0, 36200.0), (axis.Start, axis.End));

        axis.Zoom(0.5, 30000); // Ctrl + wheel while following: right edge stays on now
        Assert.Equal(TimeRangePreset.Custom, axis.Preset);
        Assert.Equal((32600.0, 36200.0), (axis.Start, axis.End));
        axis.Reset(); // double click
        Assert.Equal(TimeRangePreset.Race, axis.Preset);
        Assert.Equal((0.0, 36200.0), (axis.Start, axis.End));
        Assert.True(ranges > 0);

        axis.SetStintStart(30000);
        axis.SetPreset(TimeRangePreset.Stint);
        Assert.Equal((30000.0, 36200.0), (axis.Start, axis.End));
        axis.SetPreset(TimeRangePreset.Minutes30);
        Assert.Equal((34400.0, 36200.0), (axis.Start, axis.End));
    }

    [Fact]
    public void One_time_is_one_x_and_labels_are_at_least_80_px_apart()
    {
        var axis = new ChartTimeAxis();
        axis.UpdateLive(0, 36000);
        Assert.Equal(350, axis.TimeToX(18000, 700), 9);
        Assert.Equal(140, axis.TimeToX(7200, 700), 9);
        Assert.Equal(7200, axis.XToTime(140, 700), 9);
        Assert.Equal(150, ChartTimeAxis.LabelFieldWidth); // 10 §6.1: same label field in every chart

        // 10 h on 700 px: the first step with ≥ 80 px is 2 h (3600 s is 70 px)
        var ticks = axis.Ticks(700);
        Assert.Equal(new[] { "0:00", "2:00", "4:00", "6:00", "8:00", "10:00" }, ticks.Select(t => t.Label).ToArray());
        Assert.Equal(new[] { 0.0, 7200, 14400, 21600, 28800, 36000 }, ticks.Select(t => t.Time).ToArray());
    }

    [Fact]
    public void Lap_mode_counts_laps_of_the_reference_car()
    {
        var axis = new ChartTimeAxis();
        axis.UpdateLive(0, 1000);
        axis.SetLapReference("17", [(100, 1), (200, 2), (300, 3), (400, 4), (500, 5), (600, 6)]);
        axis.SetMode(TimeAxisMode.Laps);
        Assert.Equal("круги #17", axis.LapReferenceCaption);
        Assert.Equal(3, axis.LapAt(350));
        Assert.Equal(-1, axis.LapAt(50)); // unknown, not 0
        // 1000 s on 800 px: 80 px per lap → every lap
        Assert.Equal(new[] { "кр 1", "кр 2", "кр 3", "кр 4", "кр 5", "кр 6" }, axis.Ticks(800).Select(t => t.Label).ToArray());
    }

    [Fact]
    public void Pinned_cursor_is_an_Esc_step_before_the_shell_restores_a_maximized_panel()
    {
        var shell = new ShellViewModel();
        var charts = new ChartWorkspace();
        charts.AttachEscape(shell);
        charts.AttachEscape(shell); // once
        charts.Axis.UpdateLive(0, 3600);
        Assert.True(shell.ToggleMaximize("strategist.stints"));
        charts.Axis.TogglePinned(1800);
        Assert.Equal(1800, charts.Axis.PinnedTime);

        Assert.True(shell.HandleEscape()); // 1: the pinned cursor
        Assert.True(double.IsNaN(charts.Axis.PinnedTime));
        Assert.Equal("strategist.stints", shell.MaximizedSlot);
        Assert.True(shell.HandleEscape()); // 2: the maximized panel
        Assert.Null(shell.MaximizedSlot);
        Assert.False(shell.HandleEscape()); // 3: the window leaves full screen
    }

    // ---------------- Decimation (B-11, 10 §6.3) ----------------

    [Fact]
    public void Min_max_per_column_keeps_at_most_2000_points_and_keeps_outliers()
    {
        // 100 000 laps of 100 s with one fast and one slow outlier
        var pts = new List<ChartPoint>(100_000);
        for (int i = 0; i < 100_000; i++) pts.Add(new ChartPoint(i * 100.0, 100 + (i % 7) * 0.1));
        pts[31_337] = new ChartPoint(31_337 * 100.0, 140);
        pts[77_777] = new ChartPoint(77_777 * 100.0, 60);

        foreach (int columns in new[] { 300, 1163, 3840, 100_000 })
        {
            var d = ChartDecimation.MinMaxPerColumn(pts, 0, 99_999 * 100.0, columns);
            Assert.InRange(d.Count, 1, ChartDecimation.MaxPointsPerSeries);
            Assert.Contains(new ChartPoint(31_337 * 100.0, 140), d);
            Assert.Contains(new ChartPoint(77_777 * 100.0, 60), d);
            Assert.True(d.Zip(d.Skip(1)).All(p => p.First.T < p.Second.T)); // time order
        }
        // A series that fits is not changed
        var few = pts.Take(500).ToList();
        Assert.Equal(few, ChartDecimation.MinMaxPerColumn(few, 0, 499 * 100.0, 1000));
    }

    [Fact]
    public void Lttb_keeps_ends_and_a_spike_within_the_threshold()
    {
        var pts = new List<ChartPoint>(10_000);
        for (int i = 0; i < 10_000; i++) pts.Add(new ChartPoint(i, 100 + Math.Sin(i / 300.0)));
        pts[4_321] = new ChartPoint(4_321, 130);
        var d = ChartDecimation.Lttb(pts, 500);
        Assert.Equal(500, d.Count);
        Assert.Equal(pts[0], d[0]);
        Assert.Equal(pts[^1], d[^1]);
        Assert.Contains(new ChartPoint(4_321, 130), d);
        Assert.Equal(2000, ChartDecimation.Lttb(pts, 50_000).Count); // clamped to B-11
        Assert.Equal(10, ChartDecimation.Lttb(pts.Take(10).ToList(), 500).Count);
    }

    // ---------------- Lane set and rhythm (10 §3 S-06, §6.3) ----------------

    private static RowModel Row(int id, double net, int classId = 1) => new()
    {
        EntryId = id,
        ClassId = classId,
        NetPosition = RangeCell.Known(net, net, net, ValueOrigin.Estimated, Freshness.Fresh, Strength.Medium),
        TrackPosition = ValueCell.Known(id + 1, ValueOrigin.Computed, Freshness.Fresh),
    };

    [Fact]
    public void Default_lanes_are_us_the_selected_the_watchlist_and_two_net_positions_each_side()
    {
        var entries = Enumerable.Range(0, 11).Select(i => ChartData.Entry(i, (i + 1).ToString(), "Team " + (char)('A' + i),
            classId: i == 9 ? 2 : 1, paceCar: i == 10)).ToList();
        var h = ChartData.History(entries, own: 0, watch: [7, 10]);
        // Net: us 5; #1 3, #2 4, #3 6, #4 7 (inside ±2); #8 8 (outside); #9 4 but another class; #10 pace car
        ImmutableArray<RowModel> rows = [Row(0, 5), Row(1, 3), Row(2, 4), Row(3, 6), Row(4, 7), Row(8, 8), Row(9, 4, 2), Row(10, 5)];
        var ids = StintTimelineViewModel.LaneEntries(h, rows, own: 0, selected: 5, StintLaneSet.Default);
        Assert.Equal(new[] { 0, 5, 7, 1, 2, 3, 4 }, ids.ToArray());

        var all = StintTimelineViewModel.LaneEntries(h, rows, own: 0, selected: 5, StintLaneSet.All);
        Assert.DoesNotContain(10, all); // pace car never gets a lane
        Assert.Equal(10, all.Count);
        var cls = StintTimelineViewModel.LaneEntries(h, rows, own: 0, selected: 9, StintLaneSet.OwnClass);
        Assert.Equal(new[] { 0, 9, 1, 2, 3, 4, 5, 6, 7, 8 }, cls.ToArray()); // the selected first, then class by position
    }

    [Fact]
    public void Lanes_are_rebuilt_at_most_once_a_second_but_at_once_on_selection()
    {
        double now = 0;
        var charts = new ChartWorkspace();
        var vm = new StintTimelineViewModel(charts, () => now);
        var e0 = ChartData.Entry(0, "17", "Team A", stints: [new StintRecord { StintNumber = 1, StartTime = 0 }]);
        var e1 = ChartData.Entry(1, "8", "Team B", stints: [new StintRecord { StintNumber = 1, StartTime = 0 }]);
        var h = ChartData.History([e0, e1]);

        Assert.True(vm.ApplyFrame(ChartData.Frame(h, version: 1, now: 100)));
        Assert.Equal(1, vm.RebuildCount);
        Assert.Equal(new[] { 0 }, vm.Lanes.Select(l => l.EntryId).ToArray());
        Assert.Equal((0.0, 100.0), (charts.Axis.Start, charts.Axis.End)); // the axis follows every frame

        now = 0.25;
        Assert.False(vm.ApplyFrame(ChartData.Frame(h, version: 2, now: 100.25))); // history ≤ 1 Hz
        Assert.Equal(100.25, charts.Axis.End);
        now = 0.5;
        charts.Selection.Select(1); // selection never waits for a frame
        Assert.Equal(2, vm.RebuildCount);
        Assert.Equal(new[] { 0, 1 }, vm.Lanes.Select(l => l.EntryId).ToArray());
        Assert.True(vm.Lanes[1].IsSelected);

        now = 1.2;
        Assert.False(vm.ApplyFrame(ChartData.Frame(h, version: 2, now: 101))); // same version: nothing to do
        Assert.False(vm.ApplyFrame(ChartData.Frame(h, version: 3, now: 101.25))); // 0.7 s after the selection rebuild
        now = 1.5;
        Assert.True(vm.ApplyFrame(ChartData.Frame(h, version: 3, now: 101.5)));
        Assert.Equal(3, vm.RebuildCount);

        vm.IsActive = false; // hidden tab: selection marks stale only
        charts.Selection.Select(null);
        Assert.Equal(3, vm.RebuildCount);
        vm.IsActive = true;
        Assert.Equal(4, vm.RebuildCount);
        Assert.Equal(new[] { 0 }, vm.Lanes.Select(l => l.EntryId).ToArray());

        Assert.True(vm.ApplyFrame(RaceControlFrame.Empty));
        Assert.Empty(vm.Lanes);
        Assert.Equal(StintTimelineViewModel.NoHistoryText, vm.EmptyText);
    }

    // ---------------- Pace (S-08 MVP) ----------------

    [Fact]
    public void Pace_points_are_clean_laps_and_the_line_is_the_mean_of_five_of_LT_17()
    {
        var e = ChartData.Entry(0, "17", "Team A", laps:
        [
            ChartData.Lap(1, 100, 130, LapFlags.FirstLap),
            ChartData.Lap(2, 200, 101.0),
            ChartData.Lap(3, 300, 101.2),
            ChartData.Lap(4, 400, 140, LapFlags.PitIn),
            ChartData.Lap(5, 500, 100.8),
            ChartData.Lap(6, 600, 101.4),
            ChartData.Lap(7, 700, 100.6),
            ChartData.Lap(8, 800, 102.0),
            ChartData.Lap(9, 900, double.NaN), // no time: not a point, never 0
        ]);
        var s = PaceViewModel.Build(e, PaceSeriesRole.Own, ImmutableArray<GapBand>.Empty);
        Assert.Equal(new[] { 200.0, 300, 500, 600, 700, 800 }, s.Laps.Select(p => p.T).ToArray());
        Assert.Equal(new[] { 101.0, 101.2, 100.8, 101.4, 100.6, 102.0 }, s.Laps.Select(p => p.V).ToArray());
        // Hand calculation: (101.0 + 101.2 + 100.8 + 101.4 + 100.6) / 5 = 101.0; then (101.2 + 100.8 + 101.4 + 100.6 + 102.0) / 5 = 101.2
        var seg = Assert.Single(s.AverageSegments);
        Assert.Equal(2, seg.Length);
        Assert.Equal(700, seg[0].T);
        Assert.Equal(101.0, seg[0].V, 9);
        Assert.Equal(800, seg[1].T);
        Assert.Equal(101.2, seg[1].V, 9);
        Assert.Equal("", s.Note);
        Assert.Equal("#17 мы", s.Caption);

        var few = PaceViewModel.Build(ChartData.Entry(1, "8", "Team B", laps: [ChartData.Lap(2, 200, 101), ChartData.Lap(3, 300, 101)]),
            PaceSeriesRole.Selected, ImmutableArray<GapBand>.Empty);
        Assert.Equal("мало данных: 2 круга", few.Note); // 09 §7: a note instead of the line
        Assert.Empty(few.AverageSegments);
    }

    /// <summary>Own laps every 100 s up to 7200, ApexHUD off 7200 → 32400 (7 h), laps again from 32500 to 36000.</summary>
    internal static (RaceHistoryState History, EntryHistory Own) SevenHourGap()
    {
        var laps = new List<LapRecord>();
        for (int n = 1; n <= 72; n++) laps.Add(ChartData.Lap(n, n * 100.0, 100 + (n % 3) * 0.2));
        for (int k = 0; k <= 35; k++)
            laps.Add(ChartData.Lap(400 + k, 32500 + k * 100.0, 99 + (k % 3) * 0.2, k == 0 ? LapFlags.AfterGap : LapFlags.None));
        var own = ChartData.Entry(0, "17", "Team A", laps: laps,
            stints:
            [
                new StintRecord { StintNumber = 1, StartTime = 0, Coverage = CoverageFlags.PartialEnd | CoverageFlags.Gap },
                new StintRecord { StintNumber = 2, StartTime = 32400, Coverage = CoverageFlags.PartialStart },
            ]);
        return (ChartData.History([own], [ChartData.Gap(GapReason.ProcessRestart, 7200, 32400)]), own);
    }

    [Fact]
    public void Pace_after_a_gap_of_several_hours_has_no_values_inside_and_no_line_across_it()
    {
        var (h, own) = SevenHourGap();
        var s = PaceViewModel.Build(own, PaceSeriesRole.Own, TimelineGaps.FromHistory(h));

        Assert.Equal(72 + 35, s.CleanLaps); // the first lap after the gap is not clean
        Assert.DoesNotContain(s.Laps, p => p.T > 7200 && p.T < 32400);
        Assert.DoesNotContain(s.Laps, p => p.V == 0);
        Assert.Equal(2, s.AverageSegments.Length);
        Assert.All(s.AverageSegments[0], p => Assert.InRange(p.T, 0, 7200));
        Assert.All(s.AverageSegments[1], p => Assert.InRange(p.T, 32400, 36000));
        // The mean after the gap starts again: its first value needs five laps after the gap (32600 … 33000)
        Assert.Equal(33000, s.AverageSegments[1][0].T);
        Assert.All(s.AverageSegments.SelectMany(x => x), p => Assert.InRange(p.V, 98.9, 100.5));
    }

    [Fact]
    public void Pace_series_are_decimated_to_at_most_2000_points()
    {
        var laps = Enumerable.Range(1, 5000).Select(n => ChartData.Lap(n, n * 100.0, 100 + (n % 11) * 0.05)).ToList();
        var s = PaceViewModel.Build(ChartData.Entry(0, "17", "Team A", laps: laps), PaceSeriesRole.Own, ImmutableArray<GapBand>.Empty);
        Assert.Equal(5000, s.CleanLaps);
        foreach (int columns in new[] { 700, 1920, 3840 })
        {
            var (pts, avg) = PaceViewModel.Decimate(s, 0, 500_000, columns);
            Assert.InRange(pts.Count, 1, ChartDecimation.MaxPointsPerSeries);
            Assert.InRange(avg.Sum(a => a.Count), 1, ChartDecimation.MaxPointsPerSeries);
        }
    }

    [Fact]
    public void Pace_shows_our_car_and_the_selected_team_only()
    {
        double now = 0;
        var charts = new ChartWorkspace();
        var vm = new PaceViewModel(charts, () => now);
        var e0 = ChartData.Entry(0, "17", "Team A", laps: [ChartData.Lap(2, 200, 101)]);
        var e1 = ChartData.Entry(1, "8", "Team B", laps: [ChartData.Lap(2, 210, 102)]);
        var e2 = ChartData.Entry(2, "5", "Team C", laps: [ChartData.Lap(2, 220, 103)]);
        vm.ApplyFrame(ChartData.Frame(ChartData.History([e0, e1, e2]), now: 300));
        Assert.Equal(new[] { (0, PaceSeriesRole.Own) }, vm.Series.Select(x => (x.EntryId, x.Role)).ToArray());
        charts.Selection.Select(2);
        Assert.Equal(new[] { (0, PaceSeriesRole.Own), (2, PaceSeriesRole.Selected) }, vm.Series.Select(x => (x.EntryId, x.Role)).ToArray());
        charts.Selection.Select(0); // selecting us does not add a second series
        Assert.Single(vm.Series);
    }

    // ---------------- Track map (S-09): reads the store, never learns ----------------

    [Fact]
    public void Map_view_code_never_learns_saves_or_uses_the_overlay_window()
    {
        var forbidden = new Regex(@"\bTrackMap(Learner|Recorder|Window)\b|\bTrySave\s*\(|\bLearnTrackMap\b|\bOverlayWindowBase\b");
        foreach (var rel in new[] { "Windows/RaceControl/Views/TrackMap/RaceTrackMapView.cs", "Windows/RaceControl/Views/TrackMap/RaceTrackMapViewModel.cs" })
        {
            var lines = File.ReadAllLines(Path.Combine(SourceScanner.RepoRoot, rel.Replace('/', Path.DirectorySeparatorChar)));
            var code = lines.Where(l => !l.TrimStart().StartsWith("//", StringComparison.Ordinal)).ToList();
            Assert.NotEmpty(code);
            Assert.DoesNotContain(code, l => forbidden.IsMatch(l));
            Assert.Contains(code, l => l.Contains("TrackMap", StringComparison.Ordinal));
        }
    }

    [Fact]
    public void Map_without_a_stored_outline_says_so_and_creates_no_file()
    {
        string dir = Path.Combine(Path.GetTempPath(), "ApexHUD.Tests", "viz01-map-" + Guid.NewGuid().ToString("N"));
        var store = new TrackMapStore(dir);
        var vm = new RaceTrackMapViewModel(store, new ChartSelection(), (id, cfg) => Task.FromResult(store.Load(id, cfg)));
        Assert.Equal(MapState.NoRace, vm.State);
        vm.ApplyFrame(ChartData.Frame(ChartData.History([ChartData.Entry(0, "17", "Team A")], trackId: 7)));
        Assert.Equal(MapState.NotFound, vm.State);
        Assert.Null(vm.Map);
        Assert.Equal(RaceTrackMapViewModel.NotFoundText, vm.StateText);
        Assert.False(Directory.Exists(dir)); // reading only: nothing written
    }
}

/// <summary>
/// WPF drawing of the charts (DL-024: real WPF objects, never shown; sizes are literals of the test, not of the
/// developer's monitor). Each test runs on its own STA thread.
/// </summary>
public sealed class StintTimelineRenderTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ApexHUD.Tests", "viz01-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static void Layout(FrameworkElement e, double w, double h)
    {
        e.Measure(new Size(w, h));
        e.Arrange(new Rect(0, 0, w, h));
    }

    /// <summary>Brushes, pens and geometries of every leaf drawing are frozen (11 §3.4, 10 §11.3).</summary>
    private static void AssertFrozen(DrawingGroup g)
    {
        foreach (var leaf in ChartData.Leaves(g))
        {
            switch (leaf)
            {
                case GeometryDrawing gd:
                    if (gd.Brush != null) Assert.True(gd.Brush.IsFrozen, "brush not frozen");
                    if (gd.Pen != null) Assert.True(gd.Pen.IsFrozen, "pen not frozen");
                    if (gd.Geometry is StreamGeometry sg) Assert.True(sg.IsFrozen, "geometry not frozen");
                    break;
                case GlyphRunDrawing gr:
                    Assert.True(gr.ForegroundBrush.IsFrozen, "text brush not frozen");
                    break;
            }
        }
    }

    [Fact]
    public void Gap_of_seven_hours_is_hatched_on_the_axis_and_no_bar_is_drawn_inside_it()
    {
        Sta.Run(() =>
        {
            var (h, own) = StintTimelineTests.SevenHourGap();
            var gaps = TimelineGaps.FromHistory(h);
            var lane = StintLaneBuilder.Build(h, own, gaps, 36000, isOwn: true);
            var axis = new ChartTimeAxis();
            axis.UpdateLive(0, 36000);
            var bars = new StintBars { Axis = axis };
            bars.SetData([lane], gaps, ImmutableList<FlagPeriod>.Empty);
            Layout(bars, 850, 200);
            bars.RenderNow();

            // x = 150 + t / 36000 · 700: the gap 7200 → 32400 is 290 → 780
            var bg = bars.LayerDrawing(ChartLayers.Background);
            var hatch = ChartData.Leaves(bg).OfType<GeometryDrawing>().Where(d => ReferenceEquals(d.Brush, ChartSurface.GapHatchBrush)).ToList();
            var r = Assert.Single(hatch).Geometry.Bounds;
            Assert.Equal(290, r.Left, 6);
            Assert.Equal(780, r.Right, 6);
            Assert.Equal(0, r.Top, 6);
            Assert.Equal(bars.LanesHeight, r.Bottom, 6);

            var series = bars.LayerDrawing(ChartLayers.Series);
            var ownBars = ChartData.Leaves(series).OfType<GeometryDrawing>().Where(d => ReferenceEquals(d.Brush, LabTheme.PlayerRow)).ToList();
            Assert.Equal(2, ownBars.Count);
            Assert.All(ownBars, d => Assert.True(d.Geometry.Bounds.Right <= 290 + 1e-6 || d.Geometry.Bounds.Left >= 780 - 1e-6,
                "bar inside the gap: " + d.Geometry.Bounds));
            AssertFrozen(bg);
            AssertFrozen(series);
            AssertFrozen(bars.LayerDrawing(ChartLayers.Live));
        });
    }

    [Fact]
    public void Pace_chart_draws_nothing_inside_a_gap_of_several_hours_and_no_line_across_it()
    {
        Sta.Run(() =>
        {
            var (h, own) = StintTimelineTests.SevenHourGap();
            var gaps = TimelineGaps.FromHistory(h);
            var series = PaceViewModel.Build(own, PaceSeriesRole.Own, gaps);
            var axis = new ChartTimeAxis();
            axis.UpdateLive(0, 36000);
            var chart = new PaceChart { Axis = axis };
            chart.SetData([series], gaps, ImmutableList<FlagPeriod>.Empty);
            Layout(chart, 850, 300);
            chart.RenderNow();

            // Lap times ~99…100.4 s: 0 is not even inside the Y range, so nothing can be drawn as 0
            Assert.InRange(chart.YRange.Min, 90, 100);
            Assert.InRange(chart.YRange.Max, 100, 110);

            var drawing = chart.LayerDrawing(ChartLayers.Series);
            var lines = ChartData.Leaves(drawing).OfType<GeometryDrawing>().Where(d => ReferenceEquals(d.Pen, PaceChart.LineOf(PaceSeriesRole.Own))).ToList();
            Assert.Equal(2, lines.Count); // one per side of the gap
            Assert.All(lines, d => Assert.True(d.Geometry.Bounds.Right <= 290 + 1e-6 || d.Geometry.Bounds.Left >= 780 - 1e-6,
                "line across the gap: " + d.Geometry.Bounds));

            var dots = ChartData.Leaves(drawing).OfType<GeometryDrawing>().Single(d => ReferenceEquals(d.Brush, PaceChart.BrushOf(PaceSeriesRole.Own)) && d.Pen == null && d.Geometry is StreamGeometry);
            var figures = PathGeometry.CreateFromGeometry(dots.Geometry).Figures;
            Assert.Equal(72 + 35, figures.Count);
            Assert.All(figures, f => Assert.False(f.StartPoint.X + PaceChart.DotRadius > 290 + 1e-6 && f.StartPoint.X + PaceChart.DotRadius < 780 - 1e-6,
                "point inside the gap at x " + (f.StartPoint.X + PaceChart.DotRadius)));
            Assert.All(chart.DrawnPointCounts, n => Assert.InRange(n, 1, 2 * ChartDecimation.MaxPointsPerSeries));
            Assert.Equal("107 кругов → 700 px · точки: min/max на пиксель, линии: LTTB", chart.DecimationCaption);
            AssertFrozen(drawing);
            AssertFrozen(chart.LayerDrawing(ChartLayers.Background));

            var gapHatch = ChartData.Leaves(chart.LayerDrawing(ChartLayers.Background)).OfType<GeometryDrawing>()
                .Single(d => ReferenceEquals(d.Brush, ChartSurface.GapHatchBrush)).Geometry.Bounds;
            Assert.Equal(290, gapHatch.Left, 6);
            Assert.Equal(780, gapHatch.Right, 6);
        });
    }

    [Fact]
    public void Map_reads_the_stored_outline_and_places_cars_by_lap_fraction_with_us_on_top()
    {
        // A circle of radius 200 m, 100 bins, point k at angle 2πk/100 (synthetic, written to a temp folder by the test)
        var pts = Enumerable.Range(0, 100).Select(k => new TrackMapPoint(200 * Math.Cos(2 * Math.PI * k / 100), 200 * Math.Sin(2 * Math.PI * k / 100))).ToArray();
        Assert.True(TrackMapData.TryCreate(7, "", 0, pts, new TrackMapQuality { LapsUsed = 3 }, DateTime.UtcNow, DateTime.UtcNow, out var map, out var err), err);
        var store = new TrackMapStore(_dir);
        Assert.True(store.TrySave(map!, out err), err);
        var before = Directory.GetFiles(_dir).Select(f => (f, File.GetLastWriteTimeUtc(f))).ToArray();

        Sta.Run(() =>
        {
            var charts = new ChartWorkspace();
            var vm = new RaceTrackMapViewModel(store, charts.Selection, (id, cfg) => Task.FromResult(store.Load(id, cfg)));
            var view = new RaceTrackMapView(null, charts, vm);
            var entries = new[] { ChartData.Entry(0, "17", "Team A"), ChartData.Entry(1, "8", "Team B"), ChartData.Entry(2, "5", "Team C"), ChartData.Entry(3, "3", "Team D") };
            var h = ChartData.History(entries, own: 0, watch: [2], trackId: 7);
            var cars = Enumerable.Repeat(new LiveCarSample(), LiveRaceSample.MaxCars).ToArray();
            cars[0] = new LiveCarSample { CarIdx = 0, InWorld = true, LapDistPct = 0.25 };
            cars[1] = new LiveCarSample { CarIdx = 1, InWorld = true, LapDistPct = 0.5 };
            cars[2] = new LiveCarSample { CarIdx = 2, InWorld = true, LapDistPct = 0.75 };
            cars[3] = new LiveCarSample { CarIdx = 3, InWorld = true, LapDistPct = double.NaN }; // unknown: not placed at 0
            var live = new LiveRaceSample { Cars = [.. cars] };
            charts.Selection.Select(1);
            Layout(view, 200, 200);
            vm.ApplyFrame(ChartData.Frame(h, live: live));
            view.RenderNow();

            Assert.Equal(MapState.Ready, vm.State);
            Assert.Same(vm.Map, view.Projector.Map);
            Assert.Equal(new[] { (2, MapCarRole.Watched), (1, MapCarRole.Selected), (0, MapCarRole.Own) },
                view.DrawnCars.Select(c => (c.Car.EntryId, c.Car.Role)).ToArray()); // us drawn last, on top
            // Every car sits on the circle: centre (100, 100), radius (200 − 2·18) / 2 = 82 px (±0.1: a 100-gon)
            Assert.All(view.DrawnCars, c => Assert.InRange((c.At - new Point(100, 100)).Length, 81.9, 82.1));
            // Quarter-lap apart along a circle: neighbours are 82·√2 ≈ 115.97 px apart, opposite ones 164
            var at = view.DrawnCars.ToDictionary(c => c.Car.EntryId, c => c.At);
            Assert.InRange((at[0] - at[1]).Length, 115.8, 116.1);
            Assert.InRange((at[0] - at[2]).Length, 163.8, 164.1);

            Assert.Equal(1, view.CarAt(at[1])!.Value.EntryId);
            Assert.Null(view.CarAt(new Point(100, 100)));
            AssertFrozen(view.LayerDrawing(0));
            AssertFrozen(view.LayerDrawing(1));
        });

        // The map was only read
        var after = Directory.GetFiles(_dir).Select(f => (f, File.GetLastWriteTimeUtc(f))).ToArray();
        Assert.Equal(before, after);
    }

    [Fact]
    public void Every_chart_panel_maximizes_and_returns_with_the_same_view_axis_and_selection()
    {
        // 10 §12: every slot that holds S-06, S-08 or S-09 is maximizable
        foreach (var slot in Workspaces.All.SelectMany(w => w.Slots))
            if (slot.Tabs.Any(t => t.Section is SectionId.Stints or SectionId.PaceAnalysis or SectionId.TrackMap))
                Assert.True(slot.Maximizable, slot.Key);

        Sta.Run(() =>
        {
            var shell = new ShellViewModel();
            var window = new RaceControlWindow(shell, () => null, null, _ => WindowPlacementTests.Three);
            try
            {
                var charts = RaceChartViews.Register(window, new TrackMapStore(_dir));
                charts.Axis.UpdateLive(0, 36000);
                charts.Axis.SetPreset(TimeRangePreset.Hours2);
                charts.Axis.Pan(-600);
                charts.Axis.TogglePinned(30000);
                charts.Selection.Select(3);
                var range = (charts.Axis.Start, charts.Axis.End);
                Assert.Equal((28200.0, 35400.0), range);

                foreach (var (slot, section) in new[]
                         {
                             ("strategist.stints", SectionId.Stints),
                             ("strategist.charts", SectionId.PaceAnalysis),
                             ("strategist.charts", SectionId.TrackMap),
                         })
                {
                    Assert.True(shell.ActivateTab(slot, section));
                    var before = Find(window, section);
                    Assert.True(shell.ToggleMaximize(slot));
                    Assert.Equal(slot, shell.MaximizedSlot);
                    Assert.Same(before, Find(window, section)); // moved, not rebuilt
                    Assert.Equal(range, (charts.Axis.Start, charts.Axis.End));
                    Assert.False(charts.Axis.FollowLive);
                    Assert.Equal(30000, charts.Axis.PinnedTime);
                    Assert.Equal(3, charts.Selection.SelectedEntryId);
                    Assert.True(shell.HandleEscape()); // the pinned cursor first …
                    Assert.True(shell.HandleEscape()); // … then the panel goes back
                    Assert.Null(shell.MaximizedSlot);
                    Assert.Same(before, Find(window, section));
                    Assert.Equal(range, (charts.Axis.Start, charts.Axis.End));
                    Assert.Equal(3, charts.Selection.SelectedEntryId);
                    charts.Axis.TogglePinned(30000);
                }

                // Both chart views of the workspace share one axis
                var stints = (StintTimelineView)Find(window, SectionId.Stints)!;
                Assert.Same(charts.Axis, stints.ViewModel.Axis);
                Assert.Same(charts.Axis, stints.Bars.Axis);
            }
            finally
            {
                window.Close();
            }
        });
    }

    private static FrameworkElement? Find(DependencyObject root, SectionId section)
    {
        var type = section switch
        {
            SectionId.Stints => typeof(StintTimelineView),
            SectionId.PaceAnalysis => typeof(PaceView),
            _ => typeof(RaceTrackMapView),
        };
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            if (child.GetType() == type) return (FrameworkElement)child;
            if (Find(child, section) is { } found) return found;
        }
        return null;
    }
}
