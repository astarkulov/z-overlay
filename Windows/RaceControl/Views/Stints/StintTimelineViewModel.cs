using System.Collections.Immutable;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Windows.RaceControl.Controls.Charts;

namespace ApexHUD.Windows.RaceControl.Views.Stints;

/// <summary>Which teams get a lane (menu «Полосы ▾», 10 §3 S-06).</summary>
public enum StintLaneSet : byte
{
    /// <summary>8 lanes: us, the selected team, ★, ±2 Net around us.</summary>
    Default = 1,
    /// <summary>Every team of our class, by class position.</summary>
    OwnClass = 2,
    /// <summary>Every team, by track position.</summary>
    All = 3,
}

/// <summary>
/// State of the Stint Timeline (S-06, 10 §3, §6; 09 §6.8). Takes <see cref="RaceControlFrame"/>s (4 Hz) on the UI thread:
/// the shared <see cref="ChartTimeAxis"/> follows the live edge every frame, lanes are rebuilt from history at most once
/// per <see cref="HistoryRebuildSeconds"/> (B-11: history ≤ 1 Hz) and at once when the selection or the lane set changes
/// (selection never waits for a frame, 10 §11.1). Observation gaps come from <see cref="RaceHistoryState.Gaps"/> and are
/// drawn as ranges without data; a gap of several hours after a restart is one such range (06 §14.4, DL-022).
/// </summary>
public sealed class StintTimelineViewModel : INotifyPropertyChanged
{
    public const int DefaultLaneCount = 8;

    /// <summary>History layer rhythm (10 §6.3): not more often than once a second.</summary>
    public const double HistoryRebuildSeconds = 1.0;

    /// <summary>Net positions on each side of ours in the default set (10 §3: «±2 Net»).</summary>
    public const int NetNeighbours = 2;

    private readonly ChartTimeAxis _axis;
    private readonly ChartSelection _selection;
    private readonly Func<double> _clock;
    private RaceControlFrame _frame = RaceControlFrame.Empty;
    private long _builtHistoryVersion = -1;
    private double _builtAt = double.NegativeInfinity;
    private bool _dirty = true;
    private StintLaneSet _laneSet = StintLaneSet.Default;

    /// <param name="clock">Monotonic seconds for the 1 Hz rhythm; a Stopwatch by default (tests pass a fake).</param>
    public StintTimelineViewModel(ChartTimeAxis axis, ChartSelection selection, Func<double>? clock = null)
    {
        _axis = axis;
        _selection = selection;
        _clock = clock ?? StopwatchSeconds;
        _selection.SelectionChanged += OnSelectionChanged;
    }

    public StintTimelineViewModel(ChartWorkspace charts, Func<double>? clock = null)
        : this(charts.Axis, charts.Selection, clock)
    {
    }

    public ChartTimeAxis Axis => _axis;

    public ChartSelection Selection => _selection;

    /// <summary>
    /// False while the view is hidden (another tab, a collapsed panel, 11 §3.4): a selection change then only marks
    /// the lanes stale; they are rebuilt when the view is shown again.
    /// </summary>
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

    private bool _active = true;

    /// <summary>Stops following the shared selection (the view is discarded).</summary>
    public void Detach() => _selection.SelectionChanged -= OnSelectionChanged;

    private void OnSelectionChanged(object? sender, EventArgs e)
    {
        _dirty = true;
        if (_active) Rebuild(); // selection never waits for a frame (10 §11.1)
    }

    public ImmutableArray<StintLane> Lanes { get; private set; } = ImmutableArray<StintLane>.Empty;

    public ImmutableArray<GapBand> Gaps { get; private set; } = ImmutableArray<GapBand>.Empty;

    public ImmutableList<FlagPeriod> Flags { get; private set; } = ImmutableList<FlagPeriod>.Empty;

    /// <summary>Text instead of lanes when there is nothing to draw (10 §10); empty when lanes exist.</summary>
    public string EmptyText { get; private set; } = NoHistoryText;

    public const string NoHistoryText = "Стинты · нет данных: история гонки ещё не началась";
    public const string NoLanesText = "Стинты · нет машин для показа";

    /// <summary>History version of the lanes now shown.</summary>
    public long BuiltHistoryVersion => _builtHistoryVersion;

    /// <summary>Count of lane rebuilds (for the rhythm tests).</summary>
    public int RebuildCount { get; private set; }

    public StintLaneSet LaneSet
    {
        get => _laneSet;
        set
        {
            if (!Enum.IsDefined(value) || value == _laneSet) return;
            _laneSet = value;
            OnPropertyChanged();
            _dirty = true;
            Rebuild();
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Lanes or bands changed: the view redraws its series and background layers.</summary>
    public event EventHandler? LanesChanged;

    /// <summary>
    /// A frame on the UI thread: moves the axis live edge; rebuilds lanes when history changed and the last rebuild is
    /// at least <see cref="HistoryRebuildSeconds"/> old. Returns true when the lanes were rebuilt.
    /// </summary>
    public bool ApplyFrame(RaceControlFrame? frame)
    {
        _frame = frame ?? RaceControlFrame.Empty;
        var h = _frame.History;
        _axis.UpdateLive(RaceStartOf(h), LiveEdgeOf(_frame));
        long version = h == null ? -1 : _frame.HistoryVersion;
        if (version != _builtHistoryVersion) _dirty = true;
        if (!_dirty) return false;
        if (_clock() - _builtAt < HistoryRebuildSeconds && _builtHistoryVersion >= 0 && h != null) return false;
        Rebuild();
        return true;
    }

    /// <summary>Rebuilds lanes from the last frame now (selection, lane set, or the 1 Hz tick).</summary>
    public void Rebuild()
    {
        var h = _frame.History;
        _builtAt = _clock();
        _builtHistoryVersion = h == null ? -1 : _frame.HistoryVersion;
        _dirty = false;
        RebuildCount++;

        if (h == null)
        {
            Lanes = ImmutableArray<StintLane>.Empty;
            Gaps = ImmutableArray<GapBand>.Empty;
            Flags = ImmutableList<FlagPeriod>.Empty;
            EmptyText = NoHistoryText;
            Raise();
            return;
        }

        Gaps = TimelineGaps.FromHistory(h);
        Flags = h.FlagPeriods;
        double now = LiveEdgeOf(_frame);
        int? own = h.OwnEntryId ?? _frame.Summary.OwnEntryId;
        int? selected = _selection.SelectedEntryId;
        var ids = LaneEntries(h, _frame.Rows, own, selected, _laneSet);
        var lanes = ImmutableArray.CreateBuilder<StintLane>(ids.Count);
        foreach (int id in ids)
        {
            var e = h.EntryAt(id);
            if (e == null) continue;
            lanes.Add(StintLaneBuilder.Build(h, e, Gaps, now, id == own, id == selected, h.Watchlist.Contains(id)));
        }
        Lanes = lanes.ToImmutable();
        EmptyText = Lanes.IsEmpty ? NoLanesText : "";

        // Stint preset and lap mode follow our car, else the selected team (10 §6.1)
        var reference = h.EntryAt(own ?? selected ?? -1);
        _axis.SetStintStart(reference is { Stints.Count: > 0 } ? reference.Stints[^1].StartTime : double.NaN);
        if (reference != null)
            _axis.SetLapReference(reference.Identity.CarNumber,
                reference.Laps.Where(l => double.IsFinite(l.CrossingTime)).Select(l => (l.CrossingTime, l.LapNumber)));
        Raise();
    }

    /// <summary>A click on a lane selects that team (10 §6.2).</summary>
    public void SelectLane(int entryId) => _selection.Select(entryId);

    /// <summary>
    /// Entries that get a lane, in lane order. Default: us, the selected team, the watchlist (★), then ±2 Net of our
    /// class around us — at most <see cref="DefaultLaneCount"/>. Pace car and spectators never get a lane.
    /// Net position is the strategy's centre; without it the class position on track is used.
    /// </summary>
    public static IReadOnlyList<int> LaneEntries(
        RaceHistoryState history, ImmutableArray<RowModel> rows, int? own, int? selected, StintLaneSet set)
    {
        var result = new List<int>();
        void Add(int? id)
        {
            if (id is not { } v || result.Contains(v)) return;
            var e = history.EntryAt(v);
            if (e == null || e.Identity.IsPaceCar || e.Identity.IsSpectator) return;
            result.Add(v);
        }

        var rowById = new Dictionary<int, RowModel>();
        if (!rows.IsDefaultOrEmpty)
            foreach (var r in rows) rowById[r.EntryId] = r;
        int ownClass = own is { } o && history.EntryAt(o) is { } oe ? oe.Identity.ClassId : -1;

        switch (set)
        {
            case StintLaneSet.All:
                Add(own);
                Add(selected);
                if (!rows.IsDefaultOrEmpty)
                    foreach (var r in rows.OrderBy(r => Pos(r.TrackPosition)).ThenBy(r => r.EntryId))
                        Add(r.EntryId);
                foreach (var e in history.Entries) Add(e.EntryId);
                return result;

            case StintLaneSet.OwnClass:
                Add(own);
                Add(selected);
                foreach (var e in history.Entries
                             .Where(e => ownClass < 0 || e.Identity.ClassId == ownClass)
                             .OrderBy(e => rowById.TryGetValue(e.EntryId, out var r) ? Pos(r.ClassPosition) : double.MaxValue)
                             .ThenBy(e => e.EntryId))
                    Add(e.EntryId);
                return result;
        }

        Add(own);
        Add(selected);
        foreach (int w in history.Watchlist.OrderBy(x => x)) Add(w);
        if (own is { } ownId && rowById.TryGetValue(ownId, out var ownRow) && NetOrClass(ownRow) is { } ownPos)
        {
            var neighbours = rowById.Values
                .Where(r => r.EntryId != ownId && history.EntryAt(r.EntryId) is { } e && e.Identity.ClassId == ownClass)
                .Select(r => (r.EntryId, Pos: NetOrClass(r)))
                .Where(x => x.Pos is { } p && Math.Abs(p - ownPos) <= NetNeighbours)
                .OrderBy(x => x.Pos)
                .ThenBy(x => x.EntryId);
            foreach (var n in neighbours) Add(n.EntryId);
        }
        return result.Count > DefaultLaneCount ? result.GetRange(0, DefaultLaneCount) : result;
    }

    /// <summary>Start of the race, else of the history coverage (the left end of «Гонка»).</summary>
    public static double RaceStartOf(RaceHistoryState? h)
    {
        if (h == null) return double.NaN;
        if (h.Session is { } s && double.IsFinite(s.StartedSessionTime)) return s.StartedSessionTime;
        return h.Timeline.CoverageStartSessionTime;
    }

    /// <summary>«Сейчас»: the frame's session time, else the last history time.</summary>
    public static double LiveEdgeOf(RaceControlFrame frame)
    {
        if (double.IsFinite(frame.SessionTime)) return frame.SessionTime;
        return frame.History?.LastSessionTime ?? double.NaN;
    }

    private static double? NetOrClass(RowModel r) =>
        r.NetPosition.IsKnown ? r.NetPosition.Mid : r.ClassPosition.IsKnown ? r.ClassPosition.Value : null;

    private static double Pos(ValueCell c) => c.IsKnown ? c.Value : double.MaxValue;

    private void Raise()
    {
        OnPropertyChanged(nameof(Lanes));
        OnPropertyChanged(nameof(EmptyText));
        LanesChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    private static double StopwatchSeconds() => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
}
