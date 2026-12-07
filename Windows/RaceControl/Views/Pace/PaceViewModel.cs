using System.Collections.Immutable;
using System.Diagnostics;
using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.RaceControl.Strategy;
using ApexHUD.Windows.RaceControl.Controls.Charts;

namespace ApexHUD.Windows.RaceControl.Views.Pace;

/// <summary>Whose series it is (09 §2.6: the colour belongs to the team, not to the place in the list).</summary>
public enum PaceSeriesRole : byte
{
    /// <summary>Our car: <c>SeriesOwn</c> (Gold), 2 px.</summary>
    Own = 1,
    /// <summary>The selected team: <c>SeriesA</c>, 1.5 px.</summary>
    Selected = 2,
}

/// <summary>
/// One team's pace on the shared axis (S-08, 10 §3): points are clean laps (07 §6.1, <see cref="PaceModel.IsClean"/>)
/// at their crossing time; the line is «Ср. 5» as LT-17 computes it (<see cref="PaceModel.Estimate"/>), split into
/// segments at every observation gap — a line never joins two sides of a gap and nothing is drawn inside one
/// (05 §7.3, 06 §14.4). With fewer than <see cref="PaceModel.AverageLaps"/> clean laps there is no line, only
/// <see cref="Note"/> «мало данных: 2 круга» (09 §7). Unknown is never 0: a lap without a time is not a point.
/// </summary>
public sealed record PaceSeries
{
    public required int EntryId { get; init; }
    public required PaceSeriesRole Role { get; init; }
    public string CarNumber { get; init; } = "";
    public string TeamName { get; init; } = "";
    /// <summary>Clean laps in time order (T = crossing, V = lap time, s).</summary>
    public ImmutableArray<ChartPoint> Laps { get; init; } = ImmutableArray<ChartPoint>.Empty;
    /// <summary>«Ср. 5» segments; each lies between two gaps.</summary>
    public ImmutableArray<ImmutableArray<ChartPoint>> AverageSegments { get; init; } = ImmutableArray<ImmutableArray<ChartPoint>>.Empty;
    /// <summary>«мало данных: N кругов» when there is no line; empty otherwise.</summary>
    public string Note { get; init; } = "";

    public int CleanLaps => Laps.Length;

    /// <summary>Legend caption: «#17 мы», «#8 Team».</summary>
    public string Caption => (string.IsNullOrEmpty(CarNumber) ? "" : "#" + CarNumber + " ") + (Role == PaceSeriesRole.Own ? "мы" : TeamName);
}

/// <summary>
/// State of the pace chart S-08 in the MVP (04 §4: own pace and the selected team, 10 §3). Takes frames on the UI
/// thread: the shared axis follows the live edge every frame; series are rebuilt from history at most once per
/// <see cref="HistoryRebuildSeconds"/> (B-11) and at once when the selection changes. Drawing decimates every series
/// to ≤ 2 000 points (<see cref="Decimate"/>, B-11, 10 §6.3).
/// </summary>
public sealed class PaceViewModel
{
    public const double HistoryRebuildSeconds = 1.0;

    public const string NoHistoryText = "Темп · нет данных: история гонки ещё не началась";
    public const string NoSeriesText = "Темп · нет своей и выбранной машины: выберите команду в таблице или на дорожках";

    private readonly ChartTimeAxis _axis;
    private readonly ChartSelection _selection;
    private readonly Func<double> _clock;
    private RaceControlFrame _frame = RaceControlFrame.Empty;
    private long _builtVersion = -1;
    private double _builtAt = double.NegativeInfinity;
    private bool _dirty = true;
    private bool _active = true;

    public PaceViewModel(ChartWorkspace charts, Func<double>? clock = null)
    {
        _axis = charts.Axis;
        _selection = charts.Selection;
        _clock = clock ?? (() => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency);
        _selection.SelectionChanged += OnSelectionChanged;
    }

    public ChartTimeAxis Axis => _axis;

    public ImmutableArray<PaceSeries> Series { get; private set; } = ImmutableArray<PaceSeries>.Empty;

    public ImmutableArray<GapBand> Gaps { get; private set; } = ImmutableArray<GapBand>.Empty;

    public ImmutableList<FlagPeriod> Flags { get; private set; } = ImmutableList<FlagPeriod>.Empty;

    /// <summary>Text instead of the chart (10 §10); empty when there is a series.</summary>
    public string EmptyText { get; private set; } = NoHistoryText;

    public int RebuildCount { get; private set; }

    public event EventHandler? SeriesChanged;

    /// <summary>False while hidden: a selection change only marks the series stale (11 §3.4).</summary>
    public bool IsActive
    {
        get => _active;
        set
        {
            if (value == _active) return;
            _active = value;
            if (_active && _dirty) Rebuild();
        }
    }

    public void Detach() => _selection.SelectionChanged -= OnSelectionChanged;

    /// <summary>A frame: moves the live edge; rebuilds series on a new history version at most once a second.</summary>
    public bool ApplyFrame(RaceControlFrame? frame)
    {
        _frame = frame ?? RaceControlFrame.Empty;
        var h = _frame.History;
        _axis.UpdateLive(StintTimelineStart(h), LiveEdge(_frame));
        long version = h == null ? -1 : _frame.HistoryVersion;
        if (version != _builtVersion) _dirty = true;
        if (!_dirty) return false;
        if (_clock() - _builtAt < HistoryRebuildSeconds && _builtVersion >= 0 && h != null) return false;
        Rebuild();
        return true;
    }

    public void Rebuild()
    {
        var h = _frame.History;
        _builtAt = _clock();
        _builtVersion = h == null ? -1 : _frame.HistoryVersion;
        _dirty = false;
        RebuildCount++;
        if (h == null)
        {
            Series = ImmutableArray<PaceSeries>.Empty;
            Gaps = ImmutableArray<GapBand>.Empty;
            Flags = ImmutableList<FlagPeriod>.Empty;
            EmptyText = NoHistoryText;
            SeriesChanged?.Invoke(this, EventArgs.Empty);
            return;
        }

        Gaps = TimelineGaps.FromHistory(h);
        Flags = h.FlagPeriods;
        int? own = h.OwnEntryId ?? _frame.Summary.OwnEntryId;
        int? selected = _selection.SelectedEntryId;
        var list = ImmutableArray.CreateBuilder<PaceSeries>(2);
        if (own is { } o && h.EntryAt(o) is { } oe) list.Add(Build(oe, PaceSeriesRole.Own, Gaps));
        if (selected is { } s && s != own && h.EntryAt(s) is { } se) list.Add(Build(se, PaceSeriesRole.Selected, Gaps));
        Series = list.ToImmutable();
        EmptyText = Series.IsEmpty ? NoSeriesText : "";
        SeriesChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Series of one entry. Points: clean laps with a crossing time outside every gap. Line: for each clean lap, «Ср. 5»
    /// of the clean laps of its segment so far (the last <see cref="PaceModel.WindowLaps"/>, as LT-17); the window
    /// starts again after a gap, so the line after a gap never uses laps from before it.
    /// </summary>
    public static PaceSeries Build(EntryHistory entry, PaceSeriesRole role, IReadOnlyList<GapBand> gaps)
    {
        var laps = new List<ChartPoint>();
        foreach (var lap in entry.Laps)
        {
            if (!PaceModel.IsClean(lap) || !double.IsFinite(lap.CrossingTime)) continue;
            if (TimelineGaps.IsInsideGap(lap.CrossingTime, gaps)) continue;
            laps.Add(new ChartPoint(lap.CrossingTime, lap.LapTime));
        }
        laps.Sort((a, b) => a.T.CompareTo(b.T));

        var segments = ImmutableArray.CreateBuilder<ImmutableArray<ChartPoint>>();
        var current = new List<ChartPoint>();
        var window = new List<double>(PaceModel.WindowLaps);
        for (int i = 0; i < laps.Count; i++)
        {
            if (i > 0 && TimelineGaps.GapBetween(laps[i - 1].T, laps[i].T, gaps))
            {
                if (current.Count > 0) segments.Add(current.ToImmutableArray());
                current.Clear();
                window.Clear();
            }
            window.Add(laps[i].V);
            if (window.Count > PaceModel.WindowLaps) window.RemoveAt(0);
            double avg = PaceModel.Estimate(window).Average5;
            if (double.IsFinite(avg)) current.Add(new ChartPoint(laps[i].T, avg));
        }
        if (current.Count > 0) segments.Add(current.ToImmutableArray());

        string note = laps.Count < PaceModel.AverageLaps
            ? "мало данных: " + laps.Count + " " + TimelineGaps.Plural(laps.Count, "круг", "круга", "кругов")
            : "";
        return new PaceSeries
        {
            EntryId = entry.EntryId,
            Role = role,
            CarNumber = entry.Identity.CarNumber,
            TeamName = entry.Identity.TeamName,
            Laps = laps.ToImmutableArray(),
            AverageSegments = segments.ToImmutable(),
            Note = note,
        };
    }

    /// <summary>
    /// Points of a series to draw in [<paramref name="from"/>, <paramref name="to"/>] on <paramref name="columns"/> pixel
    /// columns: lap points by min/max per column (outliers stay visible), «Ср. 5» segments by LTTB (10 §6.3). Each
    /// result has at most <see cref="ChartDecimation.MaxPointsPerSeries"/> points (B-11); the segments together too.
    /// </summary>
    public static (List<ChartPoint> Laps, List<List<ChartPoint>> Average) Decimate(PaceSeries series, double from, double to, int columns)
    {
        var laps = ChartDecimation.MinMaxPerColumn(series.Laps, from, to, columns);
        var avg = new List<List<ChartPoint>>();
        int visibleTotal = 0;
        var visible = new List<List<ChartPoint>>();
        foreach (var seg in series.AverageSegments)
        {
            var part = new List<ChartPoint>();
            for (int i = 0; i < seg.Length; i++)
            {
                // One neighbour outside the range on each side so the line reaches the edge
                bool inside = seg[i].T >= from && seg[i].T <= to;
                bool edge = (i + 1 < seg.Length && seg[i].T < from && seg[i + 1].T >= from)
                            || (i > 0 && seg[i].T > to && seg[i - 1].T <= to);
                if (inside || edge) part.Add(seg[i]);
            }
            if (part.Count == 0) continue;
            visible.Add(part);
            visibleTotal += part.Count;
        }
        int budget = Math.Min(ChartDecimation.MaxPointsPerSeries, Math.Max(3, columns));
        foreach (var part in visible)
        {
            if (visibleTotal <= budget) { avg.Add(part); continue; }
            int share = Math.Max(3, (int)Math.Floor((double)budget * part.Count / visibleTotal) - 1);
            avg.Add(part.Count <= share ? part : ChartDecimation.Lttb(part, share));
        }
        return (laps, avg);
    }

    /// <summary>Left end of «Гонка»: the race start, else the history start.</summary>
    public static double StintTimelineStart(RaceHistoryState? h) => Stints.StintTimelineViewModel.RaceStartOf(h);

    public static double LiveEdge(RaceControlFrame frame) => Stints.StintTimelineViewModel.LiveEdgeOf(frame);

    private void OnSelectionChanged(object? sender, EventArgs e)
    {
        _dirty = true;
        if (_active) Rebuild();
    }
}
