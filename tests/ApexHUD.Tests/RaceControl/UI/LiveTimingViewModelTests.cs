using System.Collections.Immutable;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.Theme;
using ApexHUD.Windows.RaceControl.Controls;
using ApexHUD.Windows.RaceControl.Shell;
using ApexHUD.Windows.RaceControl.Views.LiveTiming;
using Xunit.Abstractions;

namespace ApexHUD.Tests.RaceControl.UI;

/// <summary>
/// UI-02 Advanced Live Timing (04 §5, 10 §4, §12; 09 §3–6): T-UI-04 (frame diff keeps selection and scroll, UX-08),
/// T-UI-05 (frozen order, UX-09), T-UI-08 («—» or «?» instead of 0 for Unknown, UX-13); columns, presets, filters,
/// sorting, the user's own columns and density (amendment E, UX-16), UX-10 (tabular digits), UX-12 (Net header).
/// Expected values are literals of 04 §5, 09 §4.4 / §5 and 10 §4.1–4.2 (captions, widths, formats, presets), invariants
/// (no reorder while frozen, Unknown never «0») and WCAG computed by the formula of <see cref="ThemeTokenTests"/>-style
/// code implemented here, never output of the code under test.
/// Three layers (DL-024): pure view-model and formatting (no WPF); the grid on an STA thread without a window
/// (Measure/Arrange only, nothing is shown, no monitor involved); no test depends on the developer's monitor.
/// The one machine parameter that reaches a detached grid is the system scale of layout rounding: row heights are
/// checked against the density token passed through an independent rounding at the scale WPF reports for the row (and,
/// separately, exactly against the token with rounding off), with the rounding itself checked against a hand
/// calculation at 100–200 % (DL-034). Tabular digits are checked on whatever face the chain resolves to; their negative
/// control does not need Bahnschrift. All data is synthetic.
/// </summary>
public class LiveTimingViewModelTests
{
    // ================================================================ synthetic data

    internal static ValueCell M(double v, ValueFlags f = ValueFlags.None) => ValueCell.Known(v, ValueOrigin.Measured, Freshness.Fresh, f);

    internal static ValueCell Cv(double v, ValueOrigin o, ValueFlags f = ValueFlags.None) => ValueCell.Known(v, o, Freshness.Fresh, f);

    internal static RangeCell R(double lo, double mid, double hi, ValueOrigin o = ValueOrigin.Estimated, Strength s = Strength.Medium, ValueFlags f = ValueFlags.None) =>
        RangeCell.Known(lo, mid, hi, o, Freshness.Fresh, s, f);

    internal static readonly (int Id, string Name, uint Color)[] Classes = [(10, "GTP", 0xFF5888), (20, "LMP2", 0x33CEFF), (30, "GT3", 0xFFDA59)];

    /// <summary>A row with every M value known (synthetic team "Team 07" etc.).</summary>
    internal static RowModel Row(int entry, int track, int classPos, int classIndex = 2, bool own = false, bool watched = false, long seq = 0) => new()
    {
        EntryId = entry,
        CarIdx = entry,
        IsOwn = own,
        IsWatched = watched,
        ClassId = Classes[classIndex].Id,
        ClassColorRgb = Classes[classIndex].Color,
        ClassName = Classes[classIndex].Name,
        TrackPosition = M(track),
        ClassPosition = M(classPos),
        OfficialPosition = M(track),
        NetPosition = R(Math.Max(1, classPos - 1), classPos, classPos + 1),
        CarNumber = entry.ToString(CultureInfo.InvariantCulture),
        TeamName = "Team " + entry.ToString("00", CultureInfo.InvariantCulture),
        DriverName = "Driver " + entry.ToString("00", CultureInfo.InvariantCulture),
        CarName = "Car " + Classes[classIndex].Name,
        Laps = M(100 + seq / 40),
        GapToClassLeader = new GapCell(Cv(classPos * 4.5, ValueOrigin.Computed), 0),
        Interval = Cv(classPos == 1 ? 0 : 4.5, ValueOrigin.Computed),
        LastLap = M(139.42 + (entry * 7 + seq) % 50 / 100.0),
        BestLap = M(138.233),
        CleanPace = Cv(139.05, ValueOrigin.Computed),
        Average5 = Cv(139.18, ValueOrigin.Computed),
        StintLaps = Cv(22, ValueOrigin.Computed),
        StintSeconds = Cv(22 * 139.0, ValueOrigin.Computed),
        PitCount = Cv(13, ValueOrigin.Observed),
        PitLaneSeconds = Cv(68.9, ValueOrigin.Observed),
        StationarySeconds = Cv(31.8, ValueOrigin.Observed),
        PitLoss = Cv(56.4, ValueOrigin.Computed),
        StopsRemaining = R(9, 9, 10),
        PitWindowLaps = R(364, 365, 367, ValueOrigin.Predicted),
        TireAgeLaps = R(14, 14, 14, ValueOrigin.Manual, Strength.Strong),
        TireCompound = M(0),
        Status = RowStatus.OnTrack,
        Quality = new RowQuality(Freshness.Fresh, default, 0, RowWarnings.None),
        LastVisitLap = Cv(338, ValueOrigin.Observed),
        TypicalStationary = Cv(31.0, ValueOrigin.Computed),
        Observations = new ObservationCoverage(7, 1, 13),
    };

    /// <summary>A frame of <paramref name="n"/> cars; <paramref name="order"/>[i] = EntryId at track position i + 1.</summary>
    internal static RaceControlFrame Frame(long seq, int[] order, int ownEntry = 7, ISet<int>? watched = null)
    {
        var classPos = new int[Classes.Length];
        var rows = ImmutableArray.CreateBuilder<RowModel>(order.Length);
        for (int i = 0; i < order.Length; i++)
        {
            int e = order[i];
            int c = e % Classes.Length;
            rows.Add(Row(e, i + 1, ++classPos[c], c, own: e == ownEntry, watched: watched?.Contains(e) == true, seq: seq));
        }
        // rows arrive in EntryId order, not display order (the diff key is EntryId)
        var sorted = rows.OrderBy(r => r.EntryId).ToImmutableArray();
        return new RaceControlFrame
        {
            FrameSeq = seq,
            SessionTime = 1000 + seq * 0.25,
            Rows = sorted,
            Summary = new RaceSummary { OwnEntryId = ownEntry, OwnClassId = Classes[ownEntry % Classes.Length].Id },
        };
    }

    internal static int[] Identity(int n) => Enumerable.Range(1, n).ToArray();

    /// <summary>Deterministic reshuffle: a few neighbour swaps per frame (seeded).</summary>
    internal static int[] Shuffle(int[] order, Random rng, int swaps)
    {
        var o = (int[])order.Clone();
        for (int k = 0; k < swaps; k++)
        {
            int i = rng.Next(o.Length - 1);
            (o[i], o[i + 1]) = (o[i + 1], o[i]);
        }
        return o;
    }

    private sealed class FakeClock
    {
        public TimeSpan Now = TimeSpan.FromSeconds(100);
        public Func<TimeSpan> Func => () => Now;
    }

    private sealed class FakeSink : IRaceCommandSink
    {
        public bool Accept = true;
        public readonly List<RaceCommand> Sent = new();

        public bool TryEnqueue(RaceCommand command)
        {
            if (!Accept) return false;
            command.Validate();
            Sent.Add(command);
            return true;
        }
    }

    private static List<string> Ids(IEnumerable<TimingColumn> cols) => cols.Select(c => c.Id).ToList();

    // ================================================================ columns of 04 §5 and 10 §4.1

    /// <summary>M columns of 04 §5 (LT-03: M as a tooltip only, the column is O; LT-17: Ср. 5 is M).</summary>
    private static readonly string[] MvpColumns =
    [
        "LT-01", "LT-02", "LT-04", "LT-06", "LT-07", "LT-08", "LT-09", "LT-10", "LT-11", "LT-12", "LT-13", "LT-14", "LT-15",
        "LT-16", "LT-17", "LT-19", "LT-20", "LT-21", "LT-22", "LT-23", "LT-24", "LT-25", "LT-26", "LT-27", "LT-28", "LT-29",
        "LT-33", "LT-34", "LT-35",
    ];

    /// <summary>10 §4.1: header as read, px (a range «152–158» as min..max), alignment.</summary>
    public static TheoryData<string, string, double, double, CellAlign> Captions => new()
    {
        { "LT-01", "Поз.", 34, 34, CellAlign.Center },
        { "LT-02", "Кл", 34, 34, CellAlign.Center },
        { "WATCH", "★", 20, 20, CellAlign.Center },
        { "LT-06", "№", 50, 50, CellAlign.Left },
        { "LT-07", "Команда", 152, 158, CellAlign.Left },
        { "LT-08", "Пилот", 90, 90, CellAlign.Left },
        { "LT-04", "NET ≈ / с учётом питов", 82, 82, CellAlign.Left },
        { "LT-05", "Финиш ≈", 82, 82, CellAlign.Left },
        { "LT-03", "Офиц.", 40, 40, CellAlign.Center },
        { "LT-09", "Машина", 120, 120, CellAlign.Left },
        { "LT-10", "Класс", 50, 50, CellAlign.Left },
        { "LT-11", "Кр", 40, 40, CellAlign.Right },
        { "LT-12", "Отрыв", 66, 66, CellAlign.Right },
        { "LT-13", "Инт.", 56, 56, CellAlign.Right },
        { "LT-14", "Посл.", 68, 68, CellAlign.Right },
        { "LT-15", "Лучш.", 68, 68, CellAlign.Right },
        { "LT-16", "Чист. темп", 66, 66, CellAlign.Right },
        { "LT-17", "Ср. 5", 60, 60, CellAlign.Right },
        { "LT-18", "Тренд", 66, 66, CellAlign.Right },
        { "LT-19", "Стинт", 50, 50, CellAlign.Right },
        { "LT-20", "Питы", 40, 40, CellAlign.Right },
        { "LT-21", "Пит-лейн", 64, 64, CellAlign.Right },
        { "LT-22", "Стоянка ○", 70, 70, CellAlign.Right },
        { "LT-23", "Потеря", 58, 58, CellAlign.Right },
        { "LT-24", "Ост. пит ≈", 70, 70, CellAlign.Left },
        { "LT-25", "Окно ≈", 72, 72, CellAlign.Left },
        { "LT-26", "Шины ✎", 84, 86, CellAlign.Left },
        { "LT-27", "Состав", 50, 50, CellAlign.Left },
        { "LT-28", "Статус", 84, 92, CellAlign.Left },
        { "LT-29", "Кач", 24, 24, CellAlign.Center },
        { "LT-30", "Δ поз.", 44, 44, CellAlign.Right },
        { "LT-31", "Ремонты", 50, 50, CellAlign.Right },
        { "LT-32", "Время пилота", 76, 76, CellAlign.Right },
        { "LT-33", "Посл. виз.", 66, 66, CellAlign.Right },
        { "LT-34", "Обычно ○", 66, 66, CellAlign.Right },
        { "LT-35", "Наблюдения", 104, 104, CellAlign.Left },
    };

    [Theory]
    [MemberData(nameof(Captions))]
    public void Column_caption_width_and_alignment_are_those_of_10_4_1(string id, string header, double minPx, double maxPx, CellAlign align)
    {
        var c = TimingColumns.Get(id);
        Assert.Equal(header, c.HeaderText);
        Assert.InRange(c.Width, minPx, maxPx);
        Assert.Equal(align, c.Align);
    }

    [Fact]
    public void Every_column_of_04_5_is_in_the_catalog_and_exactly_the_M_ones_are_available()
    {
        var all = TimingColumns.All.Where(c => c.Id != TimingColumns.Watch).Select(c => c.Id).ToList();
        var expectedAll = Enumerable.Range(1, 35).Select(i => "LT-" + i.ToString("00", CultureInfo.InvariantCulture)).ToList();
        Assert.Equal(expectedAll, all); // 04 §5 order
        var available = TimingColumns.All.Where(TimingColumns.IsAvailable).Select(c => c.Id).Where(id => id != TimingColumns.Watch).ToList();
        Assert.Equal(MvpColumns, available);
    }

    [Fact]
    public void Every_M_column_reads_a_RowModel_value_marked_with_its_id()
    {
        // The contract (CORE-01) marks the data of each column with [TimingColumn("LT-xx")]
        var marked = typeof(RowModel).GetProperties()
            .SelectMany(p => p.GetCustomAttributes<TimingColumnAttribute>())
            .Select(a => a.ColumnId).ToHashSet();
        foreach (var id in MvpColumns) Assert.Contains(id, marked);
    }

    // ================================================================ presets (10 §4.2)

    private static readonly string[] PinnedClass = ["LT-02", "WATCH", "LT-06", "LT-07"];
    private static readonly string[] PinnedAll = ["LT-01", "LT-02", "WATCH", "LT-06", "LT-07"];

    public static TheoryData<ColumnPresetId, string[]> PresetLiterals => new()
    {
        // 10 §4.2 «Колонки после закреплённых», Advanced columns (Ср. 10, Тренд, Время пилота) not in the MVP
        { ColumnPresetId.Compact, ["LT-04", "LT-12", "LT-13", "LT-14", "LT-24", "LT-28", "LT-29"] },
        { ColumnPresetId.Strategy, ["LT-08", "LT-04", "LT-11", "LT-12", "LT-13", "LT-14", "LT-16", "LT-17", "LT-19", "LT-20", "LT-24", "LT-25", "LT-26", "LT-28", "LT-29"] },
        { ColumnPresetId.Pits, ["LT-08", "LT-28", "LT-20", "LT-33", "LT-21", "LT-22", "LT-23", "LT-34", "LT-19", "LT-26", "LT-35", "LT-25", "LT-29"] },
        { ColumnPresetId.Pace, ["LT-08", "LT-11", "LT-14", "LT-15", "LT-16", "LT-17", "LT-19", "LT-26", "LT-28", "LT-29"] },
        // «Полный»: every M column in the order of 04 §5
        { ColumnPresetId.Full, ["LT-01", "LT-04", "LT-08", "LT-09", "LT-10", "LT-11", "LT-12", "LT-13", "LT-14", "LT-15", "LT-16", "LT-17",
            "LT-19", "LT-20", "LT-21", "LT-22", "LT-23", "LT-24", "LT-25", "LT-26", "LT-27", "LT-28", "LT-29", "LT-33", "LT-34", "LT-35"] },
    };

    [Theory]
    [MemberData(nameof(PresetLiterals))]
    public void Built_in_presets_are_the_pinned_group_and_the_columns_of_10_4_2(ColumnPresetId preset, string[] rest)
    {
        Assert.Equal(PinnedClass.Concat(rest).ToList(), Ids(TimingColumns.PresetColumns(preset, allClasses: false)));
        // «Все»: Поз. pinned in front of Кл; the rest unchanged
        Assert.Equal(PinnedAll.Concat(rest.Where(id => id != "LT-01")).ToList(), Ids(TimingColumns.PresetColumns(preset, allClasses: true)));
    }

    [Fact]
    public void Full_preset_shows_all_M_columns()
    {
        var shown = Ids(TimingColumns.PresetColumns(ColumnPresetId.Full, false));
        foreach (var id in MvpColumns) Assert.Contains(id, shown);
        Assert.Equal(MvpColumns.Length + 1, shown.Count); // + ★
    }

    // ================================================================ UX-12: Net header and place

    [Fact]
    public void Net_header_is_two_lines_and_never_takes_the_place_of_LT01_LT02()
    {
        Assert.Equal("NET ≈ / с учётом питов", TimingColumns.Get("LT-04").HeaderText);
        Assert.Equal("NET ≈", TimingColumns.Get("LT-04").Caption);
        Assert.Equal("с учётом питов", TimingColumns.Get("LT-04").Caption2);
        foreach (var preset in new[] { ColumnPresetId.Compact, ColumnPresetId.Strategy, ColumnPresetId.Pits, ColumnPresetId.Pace, ColumnPresetId.Full })
            foreach (bool all in new[] { false, true })
            {
                var ids = Ids(TimingColumns.PresetColumns(preset, all));
                int net = ids.IndexOf("LT-04");
                int pos = Math.Max(ids.IndexOf("LT-01"), ids.IndexOf("LT-02"));
                Assert.True(net < 0 || net > pos, preset + " / all=" + all);
                Assert.NotEqual("LT-04", ids[0]);
                Assert.NotEqual("LT-04", ids[1]);
            }

        // The user cannot move Net there either
        var vm = new LiveTimingViewModel(ColumnPresetId.Strategy);
        Assert.True(vm.MoveColumn("LT-04", -100));
        Assert.Equal(vm.PinnedCount, Ids(vm.Columns).ToList().IndexOf("LT-04"));
        Assert.Equal(PinnedAll, Ids(vm.Columns).Take(vm.PinnedCount)); // no frame yet: our class unknown, mode «Все»
    }

    [Fact]
    public void The_word_factual_appears_nowhere_in_the_table()
    {
        // 09 §3.1, UX-12: «фактическая» is not used for the net position
        var row = Row(1, 1, 1);
        foreach (var c in TimingColumns.All)
        {
            Assert.DoesNotContain("фактическ", c.HeaderText, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("фактическ", c.Description, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("фактическ", TimingColumns.Tooltip(c, row), StringComparison.OrdinalIgnoreCase);
        }
    }

    // ================================================================ T-UI-08 / UX-13: Unknown is «—» or «?», never 0

    [Fact]
    public void Unknown_row_shows_dash_or_question_mark_in_every_column()
    {
        var unknown = new RowModel { EntryId = 1 };
        foreach (var c in TimingColumns.All)
        {
            var cell = TimingColumns.Format(c, unknown);
            switch (c.Id)
            {
                case TimingColumns.Watch:
                    Assert.Equal(CellDecor.Star, cell.Decor); // ☆ drawn, no text
                    Assert.Equal("", cell.Text);
                    break;
                case "LT-29":
                    // RowQuality default = Fresh: «Кач» is empty for fresh rows (09 §3.2) — not a number
                    Assert.Equal("", cell.Text);
                    break;
                case "LT-26":
                case "LT-34":
                    Assert.Equal("?", cell.Display); // not seen (10 §4.1, 04 §5)
                    break;
                default:
                    Assert.Equal("—", cell.Display);
                    break;
            }
            Assert.DoesNotContain("0", cell.Display);
        }
    }

    /// <summary>Single-value columns and how to put a value into them.</summary>
    private static readonly (string Id, Func<RowModel, ValueCell, RowModel> Set)[] ValueColumns =
    [
        ("LT-11", (r, v) => r with { Laps = v }),
        ("LT-13", (r, v) => r with { Interval = v }),
        ("LT-14", (r, v) => r with { LastLap = v }),
        ("LT-15", (r, v) => r with { BestLap = v }),
        ("LT-16", (r, v) => r with { CleanPace = v }),
        ("LT-17", (r, v) => r with { Average5 = v }),
        ("LT-19", (r, v) => r with { StintLaps = v }),
        ("LT-20", (r, v) => r with { PitCount = v }),
        ("LT-21", (r, v) => r with { PitLaneSeconds = v }),
        ("LT-22", (r, v) => r with { StationarySeconds = v }),
        ("LT-23", (r, v) => r with { PitLoss = v }),
        ("LT-27", (r, v) => r with { TireCompound = v }),
        ("LT-33", (r, v) => r with { LastVisitLap = v }),
        ("LT-34", (r, v) => r with { TypicalStationary = v }),
        ("LT-01", (r, v) => r with { TrackPosition = v }),
        ("LT-02", (r, v) => r with { ClassPosition = v }),
        ("LT-12", (r, v) => r with { GapToClassLeader = new GapCell(v, 0) }),
    ];

    private static readonly (string Id, Func<RowModel, RangeCell, RowModel> Set)[] RangeColumns =
    [
        ("LT-04", (r, v) => r with { NetPosition = v }),
        ("LT-24", (r, v) => r with { StopsRemaining = v }),
        ("LT-25", (r, v) => r with { PitWindowLaps = v }),
        ("LT-26", (r, v) => r with { TireAgeLaps = v }),
    ];

    [Fact]
    public void Property_random_rows_unknown_cells_never_read_as_zero_and_zero_reads_as_zero()
    {
        // UX-13 on properties: random known values, random cells Unknown; seed fixed (12 §2)
        var rng = new Random(20261207);
        var origins = new[] { ValueOrigin.Measured, ValueOrigin.Observed, ValueOrigin.Computed, ValueOrigin.Estimated, ValueOrigin.Predicted, ValueOrigin.Manual, ValueOrigin.UserAssumption };
        for (int iter = 0; iter < 400; iter++)
        {
            var row = Row(1, 1 + rng.Next(40), 1 + rng.Next(20), rng.Next(3), own: rng.Next(4) == 0);
            var unknownIds = new HashSet<string>();
            var zeroIds = new HashSet<string>();
            foreach (var (id, set) in ValueColumns)
            {
                int pick = rng.Next(3);
                if (pick == 0) { row = set(row, ValueCell.Unknown); unknownIds.Add(id); }
                else if (pick == 1) { row = set(row, Cv(0, origins[rng.Next(origins.Length)])); zeroIds.Add(id); }
                else row = set(row, Cv(1 + rng.NextDouble() * 200, origins[rng.Next(origins.Length)]));
            }
            foreach (var (id, set) in RangeColumns)
                if (rng.Next(2) == 0) { row = set(row, RangeCell.Unknown); unknownIds.Add(id); }

            foreach (var id in unknownIds)
            {
                string text = TimingColumns.Format(id, row).Display;
                Assert.True(text is "—" or "?", id + ": «" + text + "»");
            }
            foreach (var id in zeroIds)
            {
                string text = TimingColumns.Format(id, row).Display;
                Assert.Matches("0", text); // 09 §3.1: 0 means zero, shown as a number
                Assert.DoesNotContain("—", text);
            }
        }
    }

    [Fact]
    public void Estimate_without_strength_is_a_question_mark()
    {
        // 09 §3.1, §6.4: strength «нет» → «?» instead of a range
        var row = Row(1, 1, 1) with { NetPosition = R(1, 2, 5, ValueOrigin.Estimated, Strength.None) };
        Assert.Equal("?", TimingColumns.Format("LT-04", row).Display);
        row = row with { StopsRemaining = R(1, 2, 5, ValueOrigin.Estimated, Strength.None), PitWindowLaps = R(1, 2, 5, ValueOrigin.Predicted, Strength.None) };
        Assert.Equal("?", TimingColumns.Format("LT-24", row).Display);
        Assert.Equal("?", TimingColumns.Format("LT-25", row).Display);
    }

    // ================================================================ formats of 09 §4.4 and 10 §4.1

    public static TheoryData<string, Func<RowModel, RowModel>, string> FormatExamples => new()
    {
        { "LT-14", r => r with { LastLap = M(139.42) }, "2:19.420" },
        { "LT-15", r => r with { BestLap = M(138.233) }, "2:18.233" },
        { "LT-16", r => r with { CleanPace = Cv(139.05, ValueOrigin.Computed) }, "2:19.05" },
        { "LT-12", r => r with { GapToClassLeader = new GapCell(Cv(38.9, ValueOrigin.Computed), 0) }, "+38.9" },
        { "LT-12", r => r with { GapToClassLeader = new GapCell(Cv(74.3, ValueOrigin.Computed), 0) }, "+1:14.3" },
        { "LT-12", r => r with { GapToClassLeader = new GapCell(Cv(150, ValueOrigin.Computed), 1) }, "+1 кр" },
        { "LT-13", r => r with { Interval = Cv(27.5, ValueOrigin.Computed) }, "+27.5" },
        { "LT-04", r => r with { NetPosition = R(3, 4, 5) }, "P4 (3–5)" },
        { "LT-04", r => r with { NetPosition = R(3, 3, 3) }, "P3" },
        { "LT-24", r => r with { StopsRemaining = R(9, 9, 10) }, "9 (9–10)" },
        { "LT-24", r => r with { StopsRemaining = R(9, 9, 9, ValueOrigin.Computed, Strength.Strong) }, "9 расчёт" },
        { "LT-25", r => r with { PitWindowLaps = R(364, 365, 367, ValueOrigin.Predicted) }, "364–367" },
        { "LT-26", r => r with { TireAgeLaps = R(14, 14, 14, ValueOrigin.Observed, Strength.Strong) }, "14" },
        { "LT-26", r => r with { TireAgeLaps = R(22, 30, 49, ValueOrigin.Observed, Strength.Medium) }, "22–49" },
        { "LT-26", r => r with { TireAgeLaps = R(13, 13, double.PositiveInfinity, ValueOrigin.Observed, Strength.Weak, ValueFlags.AtLeast) }, "≥13" },
        { "LT-26", r => r with { TireAgeLaps = R(0, 0, 0, ValueOrigin.Observed, Strength.Weak, ValueFlags.AwaitingMark) }, "ждёт" },
        { "LT-19", r => r with { StintLaps = Cv(19, ValueOrigin.Computed, ValueFlags.AtLeast) }, "≥19" },
        { "LT-20", r => r with { PitCount = Cv(3, ValueOrigin.Observed, ValueFlags.AtLeast) }, "≥3" },
        { "LT-21", r => r with { PitLaneSeconds = Cv(68.9, ValueOrigin.Observed) }, "68.9" },
        { "LT-22", r => r with { StationarySeconds = Cv(41.2, ValueOrigin.Observed, ValueFlags.Anomaly) }, "41.2" },
        { "LT-28", r => r with { Status = RowStatus.PitLane, StatusSeconds = M(6) }, "ПИТ 0:06" },
        { "LT-28", r => r with { Status = RowStatus.InStall, StatusSeconds = M(21) }, "БОКС 0:21" },
        { "LT-28", r => r with { Status = RowStatus.PitExit }, "ВЫЕЗД" },
        { "LT-28", r => r with { Status = RowStatus.Garage, StatusSeconds = M(252) }, "ГАРАЖ 4:12" },
        { "LT-28", r => r with { Status = RowStatus.NotInWorld }, "НЕТ В МИРЕ" },
        { "LT-28", r => r with { Status = RowStatus.Finished }, "ФИНИШ" },
        { "LT-28", r => r with { Status = RowStatus.OnTrack }, "" },
        { "LT-33", r => r with { LastVisitLap = Cv(338, ValueOrigin.Observed) }, "338" },
        { "LT-35", r => r with { Observations = new ObservationCoverage(7, 1, 13) }, "7+1/13" },
        { "LT-06", r => r with { CarNumber = "17" }, "#17" },
        { "LT-11", r => r with { Laps = M(360) }, "360" },
    };

    [Theory]
    [MemberData(nameof(FormatExamples))]
    public void Cell_text_is_the_example_of_10_4_1(string id, Func<RowModel, RowModel> setup, string expected)
    {
        Assert.Equal(expected, TimingColumns.Format(id, setup(Row(1, 1, 1))).Display);
    }

    [Fact]
    public void Numbers_use_a_decimal_point_and_an_ascii_minus_whatever_the_culture()
    {
        var saved = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("ru-RU"); // comma decimal separator
            Assert.Equal("2:19.420", TimingColumns.Format("LT-14", Row(1, 1, 1) with { LastLap = M(139.42) }).Display);
            Assert.Equal("-0.5", TimingColumns.Format("LT-13", Row(1, 1, 1) with { Interval = Cv(-0.5, ValueOrigin.Computed) }).Display);
        }
        finally { CultureInfo.CurrentCulture = saved; }
    }

    // ================================================================ AC-UX-06: origin not only by colour

    [Fact]
    public void Origin_is_carried_by_a_sign_or_a_word_not_only_by_colour()
    {
        var row = Row(1, 1, 1);
        // Estimate or prediction in a single-value column: ≈ before the value
        Assert.StartsWith("≈", TimingColumns.Format("LT-13", row with { Interval = Cv(4.2, ValueOrigin.Estimated) }).Display);
        Assert.StartsWith("≈", TimingColumns.Format("LT-21", row with { PitLaneSeconds = Cv(70, ValueOrigin.Predicted) }).Display);
        // Manual: ✎ geometry sign
        Assert.Equal(CellSign.Manual, TimingColumns.Format("LT-22", row with { StationarySeconds = Cv(30, ValueOrigin.Manual) }).Sign);
        Assert.Equal(CellSign.Manual, TimingColumns.Format("LT-26", row with { TireAgeLaps = R(3, 3, 3, ValueOrigin.Manual, Strength.Strong) }).Sign);
        // User assumption: * after the value
        Assert.EndsWith("*", TimingColumns.Format("LT-21", row with { PitLaneSeconds = Cv(70, ValueOrigin.UserAssumption) }).Display);
        // Computed own stops: the word «расчёт» (09 §3.1)
        Assert.Contains("расчёт", TimingColumns.Format("LT-24", row with { StopsRemaining = R(2, 2, 2, ValueOrigin.Computed, Strength.Strong) }).Display);
        // Estimate columns carry ≈ in the header, observation columns ○, tyres ✎ (09 §3.1)
        foreach (var id in new[] { "LT-04", "LT-24", "LT-25" }) Assert.Contains("≈", TimingColumns.Get(id).HeaderText);
        foreach (var id in new[] { "LT-22", "LT-34" }) Assert.Contains("○", TimingColumns.Get(id).HeaderText);
        Assert.Equal(CellSign.Manual, TimingColumns.Get("LT-26").HeaderSign);
        // State signs: ◆ class best, ⚠ anomaly; freshness: ○ ● ✕ markers
        Assert.Equal(CellSign.ClassBest, TimingColumns.Format("LT-15", row with { BestLap = M(138.2, ValueFlags.ClassBest) }).Sign);
        Assert.Equal(CellSign.Anomaly, TimingColumns.Format("LT-22", row with { StationarySeconds = Cv(41.2, ValueOrigin.Observed, ValueFlags.Anomaly) }).Sign);
        Assert.Equal("○", TimingColumns.Format("LT-29", row with { Quality = new RowQuality(Freshness.Aging, default, 0, default) }).Text);
        Assert.Equal("●", TimingColumns.Format("LT-29", row with { Quality = new RowQuality(Freshness.Stale, default, 0, default) }).Text);
        Assert.Equal("✕", TimingColumns.Format("LT-29", row with { Quality = new RowQuality(Freshness.Lost, default, 0, default) }).Text);
    }

    [Fact]
    public void Tooltip_names_origin_and_freshness_and_LT03_is_in_the_position_tooltip()
    {
        var row = Row(1, 5, 3) with { OfficialPosition = M(6), LastLap = ValueCell.Known(139.4, ValueOrigin.Measured, Freshness.Stale) };
        string pos = TimingColumns.Tooltip(TimingColumns.Get("LT-02"), row);
        Assert.Contains("Офиц.", pos);
        Assert.Contains(": 6", pos);
        string last = TimingColumns.Tooltip(TimingColumns.Get("LT-14"), row);
        Assert.Contains("измерение SDK", last);
        Assert.Contains("устарело", last);
        string net = TimingColumns.Tooltip(TimingColumns.Get("LT-04"), row);
        Assert.Contains("оценка", net);
        Assert.Contains("устойчивость: средняя", net);
    }

    // ================================================================ T-UI-04 / UX-08: frame diff keeps selection and scroll

    [Fact]
    public void T_UI_04_frame_diff_keeps_rows_selection_and_offsets_over_10_minutes_of_60_cars()
    {
        // UX-08: 10 min at 4 Hz = 2400 frames, 60 cars, reorders every frame; the full preset shows ≥ 20 columns
        var clock = new FakeClock();
        var vm = new LiveTimingViewModel(ColumnPresetId.Full, clock: clock.Func);
        var rng = new Random(42);
        var order = Identity(60);
        vm.ApplyFrame(Frame(0, order));
        vm.SetClassFilter(null);
        Assert.True(vm.Columns.Length >= 20);
        Assert.Equal(60, vm.Rows.Count);

        var byId = vm.Rows.ToDictionary(r => r.EntryId);
        vm.Select(33);
        vm.VerticalOffset = 17;
        vm.HorizontalOffset = 240;
        var actions = new List<NotifyCollectionChangedAction>();
        vm.Rows.CollectionChanged += (_, e) => actions.Add(e.Action);
        int selectionEvents = 0;
        vm.SelectionChanged += (_, _) => selectionEvents++;

        for (int seq = 1; seq <= 2400; seq++)
        {
            clock.Now += TimeSpan.FromSeconds(0.25);
            order = Shuffle(order, rng, 3);
            vm.ApplyFrame(Frame(seq, order));

            Assert.Equal(33, vm.SelectedEntryId);
            Assert.True(vm.Find(33)!.IsSelected);
            Assert.Equal(1, vm.Rows.Count(r => r.IsSelected));
            Assert.Equal(17, vm.VerticalOffset);
            Assert.Equal(240, vm.HorizontalOffset);
            Assert.Equal(60, vm.Rows.Count);
            // stable objects by EntryId: no row view-model is ever replaced
            foreach (var r in vm.Rows) Assert.Same(byId[r.EntryId], r);
        }
        Assert.Equal(0, selectionEvents);
        Assert.DoesNotContain(NotifyCollectionChangedAction.Reset, actions);
        Assert.Contains(NotifyCollectionChangedAction.Move, actions);
        // the displayed order is the track order of the last frame (overall mode «Все»)
        Assert.Equal(order, vm.Rows.Select(r => r.EntryId).ToArray());
    }

    [Fact]
    public void Unchanged_row_is_not_redrawn_and_a_changed_one_is()
    {
        var vm = new LiveTimingViewModel();
        var f = Frame(1, Identity(6));
        vm.ApplyFrame(f);
        var row = vm.Find(4)!;
        long v = row.Version;
        vm.ApplyFrame(f with { FrameSeq = 2 }); // same rows (record equality)
        Assert.Equal(v, row.Version);
        var changed = f.Rows.Select(r => r.EntryId == 4 ? r with { LastLap = M(141.0) } : r).ToImmutableArray();
        vm.ApplyFrame(f with { FrameSeq = 3, Rows = changed });
        Assert.True(row.Version > v);
        Assert.Equal("2:21.000", row.Cell(TimingColumns.Get("LT-14")).Display);
    }

    [Fact]
    public void Frame_is_applied_in_chunks_with_the_same_result()
    {
        // B-10: with a zero budget a chunk stops after 8 rows; the end state equals a whole apply
        var a = new LiveTimingViewModel();
        var b = new LiveTimingViewModel();
        var f = Frame(1, Identity(60));
        a.ApplyFrame(f);
        b.BeginFrame(f);
        int steps = 1;
        while (!b.ApplyStep(TimeSpan.Zero)) steps++;
        Assert.Equal(8, steps); // ceil(60 / 8)
        Assert.Equal(a.Rows.Select(r => r.EntryId), b.Rows.Select(r => r.EntryId));
        Assert.False(b.HasPendingFrame);
    }

    [Fact]
    public void Newer_frame_replaces_one_in_progress()
    {
        var vm = new LiveTimingViewModel();
        vm.BeginFrame(Frame(1, Identity(30)));
        Assert.False(vm.ApplyStep(TimeSpan.Zero));
        var latest = Frame(2, Identity(30).Reverse().ToArray());
        vm.BeginFrame(latest);
        while (!vm.ApplyStep(TimeSpan.Zero)) { }
        Assert.Equal(2, vm.AppliedFrameSeq);
        Assert.Equal(latest.Rows.Single(r => r.EntryId == 30).TrackPosition, vm.Find(30)!.Model.TrackPosition);
    }

    // ================================================================ T-UI-05 / UX-09: frozen order

    [Fact]
    public void T_UI_05_no_reorder_while_the_pointer_is_over_the_table_values_still_update()
    {
        var clock = new FakeClock();
        var vm = new LiveTimingViewModel(clock: clock.Func);
        var order = Identity(30);
        vm.ApplyFrame(Frame(0, order));
        var shown = vm.Rows.ToList();
        int reorders = vm.ReorderCount;

        vm.SetPointerOver(true);
        var rng = new Random(7);
        for (int seq = 1; seq <= 40; seq++)
        {
            clock.Now += TimeSpan.FromSeconds(0.25);
            order = Shuffle(order, rng, 4);
            vm.ApplyFrame(Frame(seq, order));
            Assert.Equal(shown, vm.Rows.ToList()); // 0 reorders
            Assert.True(vm.IsOrderFrozen);
        }
        Assert.Equal(reorders, vm.ReorderCount);
        Assert.True(vm.IsOrderPending);
        // values were updated in place
        Assert.Equal(1, vm.Find(order[0])!.Model.TrackPosition.Value); // the leader of the last frame, still where it was
        Assert.Equal(40, vm.AppliedFrameSeq);

        // Pointer leaves: the new order in one step, not later than the next frame
        vm.SetPointerOver(false);
        Assert.False(vm.IsOrderPending);
        Assert.Equal(reorders + 1, vm.ReorderCount);
        var expectedOwnClass = order.Where(e => e % 3 == 7 % 3).ToArray();
        Assert.Equal(expectedOwnClass, vm.Rows.Select(r => r.EntryId).ToArray());
    }

    [Fact]
    public void T_UI_05_order_stays_frozen_1_5_s_after_input_and_applies_after()
    {
        var clock = new FakeClock();
        var vm = new LiveTimingViewModel(clock: clock.Func);
        var order = Identity(30);
        vm.ApplyFrame(Frame(0, order));
        var shown = vm.Rows.Select(r => r.EntryId).ToList();

        vm.NoteInput(); // a click or a key at t0
        var reversed = order.Reverse().ToArray();
        clock.Now += TimeSpan.FromSeconds(0.25);
        vm.ApplyFrame(Frame(1, reversed));
        Assert.Equal(shown, vm.Rows.Select(r => r.EntryId).ToList());

        clock.Now += TimeSpan.FromSeconds(1.24); // t0 + 1.49 s
        vm.Tick();
        Assert.True(vm.IsOrderFrozen);
        Assert.Equal(shown, vm.Rows.Select(r => r.EntryId).ToList());

        clock.Now += TimeSpan.FromSeconds(0.02); // t0 + 1.51 s
        Assert.False(vm.IsOrderFrozen);
        vm.Tick();
        Assert.Equal(reversed.Where(e => e % 3 == 1).ToList(), vm.Rows.Select(r => r.EntryId).ToList());
    }

    [Fact]
    public void T_UI_05_open_context_menu_freezes_and_new_rows_wait_too()
    {
        var clock = new FakeClock();
        var vm = new LiveTimingViewModel(clock: clock.Func);
        vm.ApplyFrame(Frame(0, Identity(30)));
        vm.SetClassFilter(null);
        clock.Now += TimeSpan.FromSeconds(5);
        var shown = vm.Rows.ToList();

        vm.SetContextMenuOpen(true);
        clock.Now += TimeSpan.FromSeconds(10);
        vm.ApplyFrame(Frame(1, Identity(31))); // a new car joins
        Assert.Equal(shown, vm.Rows.ToList());
        Assert.NotNull(vm.Find(31)); // known, values kept, not inserted yet

        vm.SetContextMenuOpen(false); // closing the menu is input: 1.5 s more
        Assert.Equal(shown, vm.Rows.ToList());
        clock.Now += TimeSpan.FromSeconds(1.6);
        vm.Tick();
        Assert.Equal(31, vm.Rows.Count);
    }

    [Fact]
    public void Users_own_sort_and_filter_apply_at_once()
    {
        var clock = new FakeClock();
        var vm = new LiveTimingViewModel(clock: clock.Func);
        vm.ApplyFrame(Frame(0, Identity(30)));
        vm.SetPointerOver(true);
        vm.SortBy("LT-06"); // the user's click on the header
        Assert.Equal(vm.Rows.Select(r => r.EntryId).OrderBy(e => e), vm.Rows.Select(r => r.EntryId));
        vm.SetClassFilter(null);
        Assert.Equal(30, vm.Rows.Count);
    }

    // ================================================================ sorting (10 §4.4)

    [Fact]
    public void Default_sort_is_class_position_and_header_clicks_toggle_direction()
    {
        var vm = new LiveTimingViewModel();
        vm.ApplyFrame(Frame(0, Identity(30)));
        Assert.Equal("LT-02", vm.SortColumnId);
        Assert.False(vm.SortDescending);
        Assert.Equal(Enumerable.Range(1, 10).Select(i => (double)i), vm.Rows.Select(r => r.Model.ClassPosition.Value));
        vm.SortBy("LT-02");
        Assert.True(vm.SortDescending);
        Assert.Equal(Enumerable.Range(1, 10).Reverse().Select(i => (double)i), vm.Rows.Select(r => r.Model.ClassPosition.Value));
    }

    [Fact]
    public void Estimates_sort_by_centre_then_lower_bound_and_unknown_stays_at_the_bottom_both_ways()
    {
        var a = Row(1, 1, 1) with { NetPosition = R(2, 3, 5) };
        var b = Row(2, 2, 2) with { NetPosition = R(3, 3, 4) };
        var c = Row(3, 3, 3) with { NetPosition = R(1, 2, 2) };
        var d = Row(4, 4, 4) with { NetPosition = RangeCell.Unknown };
        var frame = new RaceControlFrame { FrameSeq = 1, Rows = [d, c, b, a], Summary = new RaceSummary { OwnClassId = Classes[2].Id } };
        var vm = new LiveTimingViewModel();
        vm.ApplyFrame(frame);
        vm.SortBy("LT-04");
        Assert.Equal(new[] { 3, 1, 2, 4 }, vm.Rows.Select(r => r.EntryId));
        vm.SortBy("LT-04");
        Assert.Equal(new[] { 2, 1, 3, 4 }, vm.Rows.Select(r => r.EntryId));
    }

    // ================================================================ filters (10 §4.4)

    [Fact]
    public void Class_filter_defaults_to_our_class_and_segments_count_rows()
    {
        var vm = new LiveTimingViewModel();
        vm.ApplyFrame(Frame(0, Identity(45), ownEntry: 7));
        // EntryId % 3: 1 → class index 1 (LMP2), 2 → GT3, 0 → GTP; our car 7 → LMP2
        Assert.Equal(20, vm.ClassFilter);
        Assert.Equal(15, vm.Rows.Count);
        Assert.All(vm.Rows, r => Assert.Equal(20, r.Model.ClassId));
        Assert.Equal(PinnedClass, Ids(vm.Columns).Take(vm.PinnedCount));

        var segs = vm.ClassSegments;
        Assert.Equal("Все", segs[0].Name);
        Assert.Equal(45, segs[0].Count);
        Assert.Equal(new[] { "LMP2", "GT3", "GTP" }, segs.Skip(1).Select(s => s.Name)); // by best track position
        Assert.All(segs.Skip(1), s => Assert.Equal(15, s.Count));

        vm.SetClassFilter(null);
        Assert.Equal(45, vm.Rows.Count);
        Assert.True(vm.AllClasses);
        Assert.Equal(PinnedAll, Ids(vm.Columns).Take(vm.PinnedCount)); // «Поз.» pinned in «Все»
        Assert.Equal(Identity(45), vm.Rows.Select(r => r.EntryId)); // overall order
    }

    [Fact]
    public void Watchlist_only_shows_starred_rows_and_star_goes_through_the_command_sink()
    {
        var sink = new FakeSink();
        var vm = new LiveTimingViewModel(commands: sink);
        vm.ApplyFrame(Frame(0, Identity(30), watched: new HashSet<int> { 4 }));
        Assert.Equal(1, vm.WatchlistCount);

        Assert.True(vm.ToggleWatch(10));
        var cmd = Assert.IsType<SetWatch>(Assert.Single(sink.Sent));
        Assert.Equal(new SetWatch(10, true), cmd);
        Assert.True(vm.Find(10)!.IsWatched);
        Assert.True(vm.Find(10)!.HasPendingWatch);
        Assert.Equal(2, vm.WatchlistCount);

        vm.SetWatchlistOnly(true);
        Assert.Equal(new[] { 4, 10 }, vm.Rows.Select(r => r.EntryId).OrderBy(e => e));

        // History confirms: the override ends
        vm.ApplyFrame(Frame(1, Identity(30), watched: new HashSet<int> { 4, 10 }));
        Assert.False(vm.Find(10)!.HasPendingWatch);
        Assert.True(vm.Find(10)!.IsWatched);
    }

    [Fact]
    public void Rejected_watch_command_changes_nothing_and_says_so()
    {
        var sink = new FakeSink { Accept = false };
        var vm = new LiveTimingViewModel(commands: sink);
        vm.ApplyFrame(Frame(0, Identity(10)));
        Assert.False(vm.ToggleWatch(4));
        Assert.False(vm.Find(4)!.IsWatched);
        Assert.NotNull(vm.LastError);

        var readOnly = new LiveTimingViewModel();
        readOnly.ApplyFrame(Frame(0, Identity(10)));
        Assert.False(readOnly.ToggleWatch(4));
        Assert.False(readOnly.Find(4)!.IsWatched);
    }

    // ================================================================ selection (10 §4.5, §9)

    [Fact]
    public void Selection_is_an_EntryId_click_again_clears_it_keys_move_it()
    {
        var vm = new LiveTimingViewModel();
        vm.ApplyFrame(Frame(0, Identity(30)));
        vm.ClickRow(10);
        Assert.Equal(10, vm.SelectedEntryId);
        vm.ClickRow(10);
        Assert.Null(vm.SelectedEntryId);
        Assert.Equal(0, vm.MoveSelection(1)); // ↓ with nothing selected → first row
        Assert.Equal(vm.Rows[0].EntryId, vm.SelectedEntryId);
        Assert.Equal(vm.Rows.Count - 1, vm.MoveSelection(int.MaxValue / 2)); // End
    }

    [Fact]
    public void Position_change_arrow_shows_for_10_seconds()
    {
        var clock = new FakeClock();
        var vm = new LiveTimingViewModel(clock: clock.Func);
        vm.ApplyFrame(Frame(0, Identity(30)));
        // car 4 overtakes car 1 (both LMP2, class positions 1 and 2)
        var order = Identity(30);
        (order[0], order[3]) = (order[3], order[0]);
        vm.ApplyFrame(Frame(1, order));
        var gained = vm.Find(4)!;
        Assert.Equal(1, gained.PositionDelta);
        Assert.True(gained.ShowsPositionChange(clock.Now));
        Assert.Equal(-1, vm.Find(1)!.PositionDelta);
        clock.Now += TimeSpan.FromSeconds(9.9);
        vm.Tick();
        Assert.Equal(1, gained.PositionDelta);
        clock.Now += TimeSpan.FromSeconds(0.2);
        vm.Tick();
        Assert.Equal(0, gained.PositionDelta);
    }

    // ================================================================ amendment E: user columns, density (10 §12, UX-16)

    [Fact]
    public void Editing_a_built_in_preset_makes_a_user_preset_and_built_ins_never_change()
    {
        var before = TimingColumns.PresetDefinition(ColumnPresetId.Strategy).ToList();
        var vm = new LiveTimingViewModel(ColumnPresetId.Strategy);
        Assert.Equal("Стратегия", vm.PresetCaption);

        Assert.True(vm.HideColumn("LT-08"));
        Assert.Equal(ColumnPresetId.User, vm.Preset);
        Assert.Equal(ColumnPresetId.Strategy, vm.UserBase);
        Assert.Equal("Свой (на основе Стратегии)", vm.PresetCaption);
        Assert.DoesNotContain("LT-08", Ids(vm.Columns));

        Assert.True(vm.ShowColumn("LT-15", 0));
        Assert.Equal("LT-15", vm.Columns[vm.PinnedCount].Id);
        Assert.True(vm.MoveColumn("LT-15", 3));
        Assert.Equal("LT-15", vm.UserColumns[3]);

        Assert.False(vm.HideColumn("LT-07"));  // pinned
        Assert.False(vm.ShowColumn("LT-18"));  // Advanced: not in the MVP
        Assert.False(vm.ShowColumn("LT-03"));  // Optional
        Assert.Equal(before, TimingColumns.PresetDefinition(ColumnPresetId.Strategy).ToList());

        // Saved user columns are restored as given; reset goes back to the base
        var saved = vm.UserColumns.ToList();
        var restored = new LiveTimingViewModel(ColumnPresetId.User, userColumns: saved, userBase: ColumnPresetId.Strategy);
        Assert.Equal(Ids(vm.Columns), Ids(restored.Columns));
        restored.ResetColumns();
        Assert.Equal(ColumnPresetId.Strategy, restored.Preset);
        Assert.Equal(PinnedAll.Concat(before).ToList(), Ids(restored.Columns)); // no frame yet: mode «Все»
    }

    [Fact]
    public void Saved_user_columns_drop_unknown_and_unavailable_ids()
    {
        var vm = new LiveTimingViewModel(ColumnPresetId.User, userColumns: ["LT-14", "LT-99", "LT-18", "LT-14", "LT-07", "LT-12"]);
        Assert.Equal(new[] { "LT-14", "LT-07", "LT-12" }, vm.UserColumns);
        Assert.Equal(PinnedAll.Concat(["LT-14", "LT-12"]).ToList(), Ids(vm.Columns)); // LT-07 is pinned; mode «Все» before a frame
    }

    [Theory]
    [InlineData(DensityMode.Compact, 24, 13, 6)]
    [InlineData(DensityMode.Comfortable, 28, 14, 8)]
    [InlineData(DensityMode.Large, 34, 16, 10)]
    public void Density_sets_row_height_and_data_font_of_09_5(DensityMode mode, double row, double font, double padding)
    {
        var vm = new LiveTimingViewModel(density: mode);
        Assert.Equal(row, vm.Sizes.RowHeight);
        Assert.Equal(font, vm.Sizes.DataFontSize);
        Assert.Equal(padding, vm.Sizes.CellPaddingX);
        Assert.True(vm.Sizes.DataFontSize >= 12 && vm.Sizes.SecondaryFontSize >= 11 && vm.Sizes.LabelFontSize >= 10); // UX-07
        // Compact = the widths of 10 §4.1 (Команда 156 = the upper end within 152–158)
        if (mode == DensityMode.Compact)
        {
            Assert.Equal(34, vm.ColumnWidth(TimingColumns.Get("LT-02")));
            Assert.Equal(82, vm.ColumnWidth(TimingColumns.Get("LT-04")));
        }
        else
            Assert.True(vm.ColumnWidth(TimingColumns.Get("LT-04")) > 82);
    }

    [Fact]
    public void Changing_density_keeps_selection_scroll_and_frozen_order()
    {
        var clock = new FakeClock();
        var vm = new LiveTimingViewModel(ColumnPresetId.Full, clock: clock.Func, density: DensityMode.Compact);
        vm.ApplyFrame(Frame(0, Identity(45)));
        vm.Select(10);
        vm.VerticalOffset = 3;
        vm.HorizontalOffset = 300;
        vm.SetPointerOver(true);
        var shown = vm.Rows.ToList();
        vm.ApplyFrame(Frame(1, Identity(45).Reverse().ToArray()));
        Assert.True(vm.IsOrderPending);
        double scrollingBefore = vm.ColumnWidths().Scrolling;

        foreach (var mode in new[] { DensityMode.Large, DensityMode.Comfortable, DensityMode.Compact })
        {
            vm.SetDensity(mode);
            Assert.Equal(10, vm.SelectedEntryId);
            Assert.True(vm.Find(10)!.IsSelected);
            Assert.Equal(3, vm.VerticalOffset);
            Assert.True(vm.IsOrderFrozen);
            Assert.True(vm.IsOrderPending);
            Assert.Equal(shown, vm.Rows.ToList());
        }
        // back at Compact: the horizontal offset has the same share of the scrolling width
        Assert.Equal(scrollingBefore, vm.ColumnWidths().Scrolling);
        Assert.Equal(300, vm.HorizontalOffset, 0);
    }

    // ================================================================ WPF: style table, tabular digits, the grid (STA, no window)

    private static double Channel(byte c)
    {
        double s = c / 255.0;
        return s <= 0.04045 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
    }

    private static double Contrast(Color a, Color b)
    {
        double la = 0.2126 * Channel(a.R) + 0.7152 * Channel(a.G) + 0.0722 * Channel(a.B);
        double lb = 0.2126 * Channel(b.R) + 0.7152 * Channel(b.G) + 0.0722 * Channel(b.B);
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
    }

    [Fact]
    public void Contrast_formula_of_this_test_matches_09_11()
    {
        // 09 §11 (independent script): Muted on Selected 4.50, on OwnRow 4.24; Text on Row 16.15
        Assert.Equal(4.50, Contrast(LabTheme.Muted.Color, LabWorkspace.Selected.Color), 2);
        Assert.Equal(4.24, Contrast(LabTheme.Muted.Color, LabWorkspace.OwnRow.Color), 2);
        Assert.Equal(16.15, Contrast(LabTheme.Text.Color, LabWorkspace.Row.Color), 2);
    }

    [Fact]
    public void Every_text_the_grid_draws_has_at_least_4_5_to_1_on_its_background()
    {
        // UX-07 / AC-UX-05: the style table of hand-drawn cells (10 §8 UX-07)
        foreach (var (name, text, bg) in TimingGridStyle.TextPairs())
            Assert.True(Contrast(text.Color, bg.Color) >= 4.5, name + ": " + Contrast(text.Color, bg.Color).ToString("0.00", CultureInfo.InvariantCulture));
    }

    [Fact]
    public void UX_10_digits_have_one_width_in_the_cell_renderer()
    {
        Sta.Run(() =>
        {
            foreach (var weight in new[] { FontWeights.SemiBold, FontWeights.Bold, FontWeights.Medium })
            {
                var t = TabularText.Get(weight);
                foreach (double size in new[] { 13.0, 14.0, 16.0, 11.5 })
                {
                    Assert.Equal(t.Width("0000", size), t.Width("1111", size), 9);
                    Assert.Equal(t.Width("2:19.420", size), t.Width("1:11.111", size), 9);
                    Assert.Equal(t.Prepare("0000", size, 1f).Width, t.Prepare("1111", size, 1f).Width, 9);
                }
            }

            var tab = TabularText.Get(FontWeights.SemiBold);
            var face = tab.Primary;

            // Every digit advances by the face's own «0» (09 §4.2), read from the font metrics here, whatever the face's
            // advance of that digit is (on Bahnschrift «1» is 40 % narrower; on a face with tabular digits it is equal)
            double zeroEm = face.AdvanceWidths[face.CharacterToGlyphMap['0']];
            foreach (char d in "0123456789")
                foreach (double size in new[] { 13.0, 14.0, 16.0 })
                {
                    Assert.Equal(zeroEm * size, tab.Width(d.ToString(), size), 9);
                    Assert.Equal(zeroEm * size, tab.Prepare(d.ToString(), size, 1f).Width, 9);
                }

            // Negative control that needs no particular font (DL-034): the same measurements tell different advances
            // apart, so equal digit widths above come from the tabular rule, not from a width that ignores the glyphs.
            // The pair is the narrowest and the widest ASCII letter of the face that is actually in use (any
            // proportional face — Bahnschrift, Segoe UI, the system UI font of the fallback — has such a pair).
            var (narrow, wide) = NarrowestAndWidestLetter(face);
            Assert.True(face.AdvanceWidths[face.CharacterToGlyphMap[narrow]] < face.AdvanceWidths[face.CharacterToGlyphMap[wide]] * 0.9,
                $"{string.Join("/", face.FamilyNames.Values)}: «{narrow}» vs «{wide}»");
            string narrowText = new(narrow, 4), wideText = new(wide, 4);
            Assert.True(tab.Width(narrowText, 14) < tab.Width(wideText, 14) * 0.9, $"TabularText «{narrowText}» vs «{wideText}»");
            Assert.True(tab.Prepare(narrowText, 14, 1f).Width < tab.Prepare(wideText, 14, 1f).Width * 0.9);
            // ... and WPF's own text layout (no tabular rule) tells them apart too: on the chain (its letters come from
            // the face above) and on the system UI font, the face TabularText falls back to when the chain is missing
            var chainTypeface = new Typeface(new FontFamily(LabWorkspace.FontFamilyChain), FontStyles.Normal, FontWeights.SemiBold, FontStretches.SemiCondensed);
            Assert.True(FormattedWidth(narrowText, chainTypeface) < FormattedWidth(wideText, chainTypeface) * 0.9, "chain");
            var systemTypeface = new Typeface(SystemFonts.MessageFontFamily, FontStyles.Normal, FontWeights.SemiBold, FontStretches.SemiCondensed);
            Assert.True(systemTypeface.TryGetGlyphTypeface(out var systemFace), SystemFonts.MessageFontFamily.Source);
            var (n, w) = NarrowestAndWidestLetter(systemFace);
            Assert.True(FormattedWidth(new string(n, 4), systemTypeface) < FormattedWidth(new string(w, 4), systemTypeface) * 0.9,
                $"{SystemFonts.MessageFontFamily.Source}: «{n}» vs «{w}»");

            // Bahnschrift itself (09 §4.2, measured): its digits are proportional and FormattedText, which applies no
            // tnum, shows it. Checked whenever the face in use is Bahnschrift; the control above does not depend on it.
            if (face.FamilyNames.Values.Any(n => n.Contains("Bahnschrift", StringComparison.OrdinalIgnoreCase)))
            {
                double one = face.AdvanceWidths[face.CharacterToGlyphMap['1']];
                Assert.True(one < zeroEm * 0.9, $"Bahnschrift «1» {one} vs «0» {zeroEm}");
                var chain = new Typeface(new FontFamily(LabWorkspace.FontFamilyChain), FontStyles.Normal, FontWeights.SemiBold, FontStretches.SemiCondensed);
                Assert.NotEqual(FormattedWidth("0000", chain), FormattedWidth("1111", chain), 3);
            }
        });
    }

    private static double FormattedWidth(string text, Typeface typeface) =>
        new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, 100, Brushes.White, 1)
            .WidthIncludingTrailingWhitespace;

    /// <summary>The narrowest and the widest ASCII letter of a face by its own advance widths (font metrics, not the code under test).</summary>
    private static (char Narrow, char Wide) NarrowestAndWidestLetter(GlyphTypeface face)
    {
        var letters = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ".Where(c => face.CharacterToGlyphMap.ContainsKey(c)).ToList();
        Assert.NotEmpty(letters);
        double Advance(char c) => face.AdvanceWidths[face.CharacterToGlyphMap[c]];
        return (letters.MinBy(Advance), letters.MaxBy(Advance));
    }

    // ---------------------------------------------------------------- row height and layout rounding (DL-034)

    /// <summary>
    /// Row heights of the density tokens of 09 §5 (Compact 24, Comfortable 28, Large 34 DIP) — literals, not read from
    /// the code under test.
    /// </summary>
    private static readonly (DensityMode Mode, double Row)[] DensityRows =
        [(DensityMode.Compact, 24), (DensityMode.Comfortable, 28), (DensityMode.Large, 34)];

    /// <summary>
    /// Independent implementation of the rule WPF documents for <c>UseLayoutRounding</c>: a DIP length is snapped to whole
    /// device pixels at the device scale (DIP × scale rounded with <see cref="Math.Round(double)"/>, i.e. a midpoint goes
    /// to the even pixel), then converted back to DIP. At 100 % every whole DIP stays as it is; at 125 % and 175 % a
    /// length whose pixel size ends in .5 moves (34 DIP → 42.5 px → 42 px → 33.6 DIP at 125 %).
    /// </summary>
    internal static double LayoutRounded(double dip, double scale) => Math.Round(dip * scale, MidpointRounding.ToEven) / scale;

    /// <summary>
    /// Pure geometry, no WPF (DL-024 layer 1): the independent rounding against a hand calculation (verified by a
    /// separate PowerShell <c>[Math]::Round</c> script) for the three density tokens at the usual Windows scales.
    /// </summary>
    [Theory]
    [InlineData(24, 1.00, 24.0)] // 24 px
    [InlineData(28, 1.00, 28.0)] // 28 px
    [InlineData(34, 1.00, 34.0)] // 34 px
    [InlineData(24, 1.25, 24.0)] // 30 px
    [InlineData(28, 1.25, 28.0)] // 35 px
    [InlineData(34, 1.25, 33.6)] // 42.5 px → 42 px (to even) → 42 / 1.25
    [InlineData(24, 1.50, 24.0)] // 36 px
    [InlineData(28, 1.50, 28.0)] // 42 px
    [InlineData(34, 1.50, 34.0)] // 51 px
    [InlineData(24, 1.75, 24.0)] // 42 px
    [InlineData(28, 1.75, 28.0)] // 49 px
    [InlineData(34, 1.75, 34.285714285714285)] // 59.5 px → 60 px (to even) → 60 / 1.75 = 240 / 7
    [InlineData(24, 2.00, 24.0)] // 48 px
    [InlineData(28, 2.00, 28.0)] // 56 px
    [InlineData(34, 2.00, 34.0)] // 68 px
    public void Layout_rounding_of_the_density_row_heights_matches_the_hand_calculation(double row, double scale, double expected)
    {
        double rounded = LayoutRounded(row, scale);
        Assert.Equal(expected, rounded, 9);
        // invariants: whole device pixels, at most half a pixel from the token
        Assert.Equal(Math.Round(rounded * scale), rounded * scale, 9);
        Assert.True(Math.Abs(rounded - row) * scale <= 0.5 + 1e-9, $"{row} DIP at {scale}: {rounded}");
    }

    private static TimingGrid LaidOut(LiveTimingViewModel vm, double width = 1000, double height = 400, bool layoutRounding = true)
    {
        var grid = new TimingGrid(vm);
        Assert.True(grid.UseLayoutRounding); // 10 §11.2: the grid rounds layout itself
        grid.UseLayoutRounding = layoutRounding;
        grid.Measure(new Size(width, height));
        grid.Arrange(new Rect(0, 0, width, height));
        grid.UpdateLayout();
        return grid;
    }

    [Fact]
    public void Grid_uses_a_recycling_virtualizing_stack_panel_with_item_scrolling_and_fixed_row_height()
    {
        Sta.Run(() =>
        {
            var vm = new LiveTimingViewModel(ColumnPresetId.Full, density: DensityMode.Comfortable);
            vm.ApplyFrame(Frame(0, Identity(60)));
            vm.SetClassFilter(null);
            var grid = LaidOut(vm);

            Assert.True(VirtualizingPanel.GetIsVirtualizing(grid.Items));
            Assert.Equal(VirtualizationMode.Recycling, VirtualizingPanel.GetVirtualizationMode(grid.Items));
            Assert.Equal(ScrollUnit.Item, VirtualizingPanel.GetScrollUnit(grid.Items));
            Assert.True(grid.RowsScroll.CanContentScroll);
            Assert.NotEmpty(grid.RealizedRows);
            Assert.True(grid.RealizedRows.Count < 60, "rows are virtualised: " + grid.RealizedRows.Count);
            // Comfortable row height (09 §5): the token, snapped to device pixels by the independent rounding at the scale
            // WPF lays this row out with (VisualTreeHelper.GetDpi, not the code under test) — 28 on any usual scale
            Assert.Equal(28, grid.RowHeight);
            Assert.All(grid.RealizedRows, r => Assert.Equal(LayoutRounded(28, VisualTreeHelper.GetDpi(r).DpiScaleY), r.ActualHeight));
            Assert.Same(vm.Rows, grid.Items.ItemsSource);
        });
    }

    /// <summary>
    /// The fixed row height without layout rounding (DL-034): with <c>UseLayoutRounding = false</c> no device scale takes
    /// part, so every realized row is exactly the density token of 09 §5 on any monitor; the density change resizes
    /// every row to the new token.
    /// </summary>
    [Fact]
    public void Grid_rows_without_layout_rounding_are_exactly_the_density_token_on_any_scale()
    {
        Sta.Run(() =>
        {
            foreach (var (mode, row) in DensityRows)
            {
                var vm = new LiveTimingViewModel(ColumnPresetId.Full, density: mode);
                vm.ApplyFrame(Frame(0, Identity(60)));
                vm.SetClassFilter(null);
                var grid = LaidOut(vm, layoutRounding: false);
                Assert.NotEmpty(grid.RealizedRows);
                Assert.All(grid.RealizedRows, r => Assert.Equal(row, r.ActualHeight));

                foreach (var (other, otherRow) in DensityRows)
                {
                    vm.SetDensity(other);
                    grid.UpdateLayout();
                    Assert.NotEmpty(grid.RealizedRows);
                    Assert.All(grid.RealizedRows, r => Assert.Equal(otherRow, r.ActualHeight));
                }
            }
        });
    }

    [Fact]
    public void T_UI_04_grid_keeps_vertical_and_horizontal_offsets_and_selection_while_frames_reorder()
    {
        Sta.Run(() =>
        {
            var clock = new FakeClock();
            var vm = new LiveTimingViewModel(ColumnPresetId.Full, clock: clock.Func);
            var order = Identity(60);
            vm.ApplyFrame(Frame(0, order));
            vm.SetClassFilter(null);
            var grid = LaidOut(vm);

            grid.RowsScroll.ScrollToVerticalOffset(10);
            grid.ScrollHorizontally(120);
            grid.UpdateLayout();
            vm.Select(25);
            clock.Now += TimeSpan.FromSeconds(5); // past the input freeze of the setup
            Assert.Equal(10, grid.RowsScroll.VerticalOffset);
            Assert.Equal(120, grid.HorizontalBar.Value);

            var rng = new Random(11);
            int reorders = vm.ReorderCount;
            for (int seq = 1; seq <= 200; seq++)
            {
                clock.Now += TimeSpan.FromSeconds(0.25);
                order = Shuffle(order, rng, 3);
                vm.ApplyFrame(Frame(seq, order));
                grid.UpdateLayout();
                Assert.Equal(10, grid.RowsScroll.VerticalOffset);
                Assert.Equal(120, grid.HorizontalBar.Value);
                Assert.Equal(120, vm.HorizontalOffset);
                Assert.Equal(25, vm.SelectedEntryId);
                Assert.True(vm.Find(25)!.IsSelected);
            }
            Assert.True(vm.ReorderCount > reorders, "frames did reorder the rows");
        });
    }

    [Fact]
    public void Grid_density_change_resizes_rows_and_keeps_offsets()
    {
        Sta.Run(() =>
        {
            var vm = new LiveTimingViewModel(ColumnPresetId.Full, density: DensityMode.Compact);
            vm.ApplyFrame(Frame(0, Identity(60)));
            vm.SetClassFilter(null);
            var grid = LaidOut(vm);
            grid.RowsScroll.ScrollToVerticalOffset(5);
            grid.ScrollHorizontally(200);
            grid.UpdateLayout();
            vm.Select(9);

            vm.SetDensity(DensityMode.Large);
            grid.UpdateLayout();
            // Large row height (09 §5) through the independent rounding at the scale of the row (DL-034): 34 at 100 %,
            // 33.6 at 125 %, 34.29 at 175 % — never ActualHeight read back as its own expectation
            Assert.Equal(34, grid.RowHeight);
            Assert.All(grid.RealizedRows, r => Assert.Equal(LayoutRounded(34, VisualTreeHelper.GetDpi(r).DpiScaleY), r.ActualHeight));
            Assert.Equal(5, grid.RowsScroll.VerticalOffset);
            Assert.Equal(9, vm.SelectedEntryId);
            Assert.True(grid.HorizontalBar.Value > 200); // same share of a wider scrolling part
            Assert.Equal(vm.HorizontalOffset, grid.HorizontalBar.Value, 3);
        });
    }

    [Fact]
    public void Header_reads_NET_with_its_second_line_and_rendering_draws_every_cell_kind()
    {
        Sta.Run(() =>
        {
            var vm = new LiveTimingViewModel(ColumnPresetId.Full);
            var rows = Frame(0, Identity(12)).Rows.Select((r, i) => (i % 6) switch
            {
                0 => r with { Status = RowStatus.PitLane, StatusSeconds = M(6), TireAgeLaps = R(0, 0, 0, ValueOrigin.Observed, Strength.Weak, ValueFlags.AwaitingMark) },
                1 => r with { Status = RowStatus.InStall, StatusSeconds = M(21), Quality = new RowQuality(Freshness.Aging, default, 1, RowWarnings.HistoryGap) },
                2 => r with { Status = RowStatus.NotInWorld, Quality = new RowQuality(Freshness.Lost, default, 0, default), NetPosition = RangeCell.Unknown },
                3 => r with { Status = RowStatus.PitExit, BestLap = M(138.2, ValueFlags.ClassBest), StationarySeconds = Cv(41.2, ValueOrigin.Observed, ValueFlags.Anomaly) },
                4 => r with { Status = RowStatus.Garage, StatusSeconds = M(252), Quality = new RowQuality(Freshness.Stale, default, 0, default), IsWatched = true },
                _ => new RowModel { EntryId = r.EntryId, ClassId = r.ClassId, ClassName = r.ClassName },
            }).ToImmutableArray();
            vm.ApplyFrame(new RaceControlFrame { FrameSeq = 1, Rows = rows, Summary = new RaceSummary { OwnClassId = Classes[2].Id, OwnEntryId = 2 } });
            vm.SetClassFilter(null);
            vm.Select(3);
            var grid = LaidOut(vm, 1400, 500);
            grid.ScrollHorizontally(150);
            vm.SetPointerOver(true); // «⏸ порядок» in the header

            Assert.Contains("NET ≈ / с учётом питов", grid.HeaderTexts);
            Assert.Contains("NET ≈ / с учётом питов", AutomationProperties.GetName(grid.Header));
            Assert.True(grid.HeaderTexts.ToList().IndexOf("NET ≈ / с учётом питов") >= vm.PinnedCount);

            var bmp = new RenderTargetBitmap(1400, 500, 96, 96, PixelFormats.Pbgra32);
            bmp.Render(grid); // smoke: every decor and sign is drawn without an exception
            Assert.Equal(1400, bmp.PixelWidth);
        });
    }

    [Fact]
    public void View_takes_density_from_the_shell_and_default_presets_follow_the_slots()
    {
        Assert.Equal(ColumnPresetId.Compact, LiveTimingView.DefaultPresetForSlot("engineer.timing"));
        Assert.Equal(ColumnPresetId.Strategy, LiveTimingView.DefaultPresetForSlot("strategist.timing"));
        Assert.Equal(ColumnPresetId.Pits, LiveTimingView.DefaultPresetForSlot("pitwall.timing"));
        Assert.Equal(ColumnPresetId.Full, LiveTimingView.DefaultPresetForSlot("timing.full"));
        // every S-02 slot of the workspaces has a default (10 §2.3)
        foreach (var ws in Workspaces.All)
            foreach (var slot in ws.Slots.Where(s => s.Contains(SectionId.LiveTiming)))
                Assert.Contains(slot.Key, new[] { "engineer.timing", "strategist.timing", "pitwall.timing", "timing.full" });

        Sta.Run(() =>
        {
            var shell = new ShellViewModel(density: DensityMode.Large);
            var view = new LiveTimingView(shell);
            Assert.Equal(DensityMode.Large, view.ViewModel.Density);
            shell.Density = DensityMode.Compact;
            Assert.Equal(DensityMode.Compact, view.ViewModel.Density);
            Assert.Same(view.ViewModel, view.Grid.ViewModel);
        });
    }
}

/// <summary>
/// B-10 for the view-model part, class A (11 §5: accelerated test, the developer's machine, not a soak and not live
/// iRacing): 60 cars, the full preset, 2400 frames with reorders, each frame applied in chunks of ≤ 4 ms; the cells of
/// changed rows are formatted as a render would. WPF rendering itself is not measured here (class B, the user's soak).
/// Runs without parallel tests (QA-12 collection) because it measures time and allocations.
/// </summary>
[Collection("AllocationSensitive")]
public class LiveTimingPerformanceTests(ITestOutputHelper output)
{
    [Fact]
    [Trait("Category", "Performance")]
    public void B_10_view_model_chunks_stay_under_4_ms_class_A()
    {
        var vm = new LiveTimingViewModel(ColumnPresetId.Full);
        var order = LiveTimingViewModelTests.Identity(60);
        vm.ApplyFrame(LiveTimingViewModelTests.Frame(0, order));
        vm.SetClassFilter(null);
        var rng = new Random(3);
        var chunks = new List<double>(4096);
        var frames = new List<double>(2400);
        long allocated = 0;
        var versions = vm.Rows.ToDictionary(r => r.EntryId, r => r.Version);

        for (int seq = 1; seq <= 2400; seq++)
        {
            order = LiveTimingViewModelTests.Shuffle(order, rng, 3);
            var frame = LiveTimingViewModelTests.Frame(seq, order);
            long a0 = GC.GetAllocatedBytesForCurrentThread();
            long f0 = Stopwatch.GetTimestamp();
            vm.BeginFrame(frame);
            bool done;
            do
            {
                long c0 = Stopwatch.GetTimestamp();
                done = vm.ApplyStep(LiveTimingViewModel.ChunkBudget);
                chunks.Add(Stopwatch.GetElapsedTime(c0).TotalMilliseconds);
            } while (!done);
            // formatting work of a render: changed rows × visible columns
            foreach (var r in vm.Rows)
                if (r.Version != versions[r.EntryId])
                {
                    foreach (var c in vm.Columns) r.Cell(c);
                    versions[r.EntryId] = r.Version;
                }
            frames.Add(Stopwatch.GetElapsedTime(f0).TotalMilliseconds);
            allocated += GC.GetAllocatedBytesForCurrentThread() - a0;
        }

        static double P(List<double> v, double q)
        {
            var s = v.OrderBy(x => x).ToList();
            return s[Math.Min(s.Count - 1, (int)Math.Ceiling(q * s.Count) - 1)];
        }
        output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"class A, 60 cars x {vm.Columns.Length} columns, 2400 frames: chunk p50 {P(chunks, 0.5):0.000} ms, p99 {P(chunks, 0.99):0.000} ms, max {chunks.Max():0.000} ms; " +
            $"frame incl. formatting p50 {P(frames, 0.5):0.000} ms, p99 {P(frames, 0.99):0.000} ms; allocated {allocated / 2400.0 / 1024:0.0} KB/frame"));
        Assert.True(P(chunks, 0.99) <= 4.0, "B-10 chunk p99 " + P(chunks, 0.99).ToString("0.000", CultureInfo.InvariantCulture) + " ms");
    }
}
