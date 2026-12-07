using System.Collections.Immutable;
using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.Theme;

namespace ApexHUD.Windows.RaceControl.Controls.Charts;

/// <summary>Visible range presets of the shared time axis (10 §6.1). <see cref="Custom"/> after Ctrl + wheel.</summary>
public enum TimeRangePreset : byte
{
    Minutes30 = 1,
    Hours2 = 2,
    Hours6 = 3,
    /// <summary>From the start of the reference stint (ours, else the selected team's) to now.</summary>
    Stint = 4,
    /// <summary>The whole history: from the race start (or the history start) to now.</summary>
    Race = 5,
    Custom = 6,
}

/// <summary>What the axis labels count (10 §6.1): session time or laps of the reference car.</summary>
public enum TimeAxisMode : byte
{
    Time = 1,
    Laps = 2,
}

/// <summary>A closed time interval of session seconds; <see cref="From"/> may be −∞ and <see cref="To"/> +∞ (open gap).</summary>
public readonly record struct TimeRange(double From, double To)
{
    public double Duration => To - From;

    public bool Contains(double t) => t >= From && t <= To;

    /// <summary>True when the open interiors overlap (touching ends do not count).</summary>
    public bool Overlaps(double from, double to) => from < To && to > From;
}

/// <summary>
/// One observation gap on the axis (05 §7.3, DL-027): a range of session time without data. Values inside are never
/// drawn (not as 0, not as a line through it). Built from <see cref="RaceHistoryState.Gaps"/>; an unknown start is −∞,
/// an unknown end +∞ (as <c>GapReducer</c> reads them), so a gap still open reaches the live edge.
/// </summary>
public readonly record struct GapBand(double From, double To, GapReason Reason)
{
    public TimeRange Range => new(From, To);

    public double Duration => To - From;

    /// <summary>LateJoin is the time before the history began, not a loss inside it (05 §3.3).</summary>
    public bool IsHistoryStart => Reason == GapReason.LateJoin;

    /// <summary>Caption on the axis: «⚠ разрыв данных 7 ч 00 мин» (09 §2.6), or «до начала истории» for a late join.</summary>
    public string Caption => IsHistoryStart
        ? "нет данных: до начала истории"
        : double.IsFinite(Duration) ? "⚠ разрыв данных " + TimelineGaps.FormatDuration(Duration) : "⚠ разрыв данных · идёт";
}

/// <summary>Observation gaps on the shared axis (05 §7.3, 06 §14.4): normalisation and «observed minus gaps».</summary>
public static class TimelineGaps
{
    /// <summary>Gaps of the history sorted by start; NaN ends become ±∞; reversed or empty ranges are dropped.</summary>
    public static ImmutableArray<GapBand> FromHistory(RaceHistoryState? history)
    {
        if (history == null || history.Gaps.IsEmpty) return ImmutableArray<GapBand>.Empty;
        var list = new List<GapBand>(history.Gaps.Count);
        foreach (var g in history.Gaps)
        {
            double from = double.IsNaN(g.From) ? double.NegativeInfinity : g.From;
            double to = double.IsNaN(g.To) ? double.PositiveInfinity : g.To;
            if (!(to > from)) continue;
            list.Add(new GapBand(from, to, g.Reason));
        }
        list.Sort((a, b) => a.From.CompareTo(b.From));
        return list.ToImmutableArray();
    }

    /// <summary>
    /// The parts of [<paramref name="from"/>, <paramref name="to"/>] outside every gap, in order. Their durations plus
    /// the covered gap time equal the interval: nothing is dropped and nothing is drawn inside a gap.
    /// </summary>
    public static List<TimeRange> Observed(double from, double to, IReadOnlyList<GapBand> gaps)
    {
        var result = new List<TimeRange>(2);
        if (!(to > from)) return result;
        double cursor = from;
        foreach (var g in gaps)
        {
            if (g.To <= cursor) continue;
            if (g.From >= to) break;
            if (g.From > cursor) result.Add(new TimeRange(cursor, g.From));
            cursor = Math.Max(cursor, g.To);
            if (cursor >= to) break;
        }
        if (cursor < to) result.Add(new TimeRange(cursor, to));
        return result;
    }

    /// <summary>True when a gap lies strictly between two observed times (a line must not join them).</summary>
    public static bool GapBetween(double a, double b, IReadOnlyList<GapBand> gaps)
    {
        double lo = Math.Min(a, b), hi = Math.Max(a, b);
        foreach (var g in gaps)
            if (g.From < hi && g.To > lo) return true;
        return false;
    }

    /// <summary>True when <paramref name="t"/> is strictly inside a gap.</summary>
    public static bool IsInsideGap(double t, IReadOnlyList<GapBand> gaps)
    {
        foreach (var g in gaps)
            if (t > g.From && t < g.To) return true;
        return false;
    }

    /// <summary>
    /// «⚠ 1 разрыв данных · 7 ч 00 мин» for the chart header (the S-01 chip says the same, 10 §3); empty without gaps.
    /// A late join is the start of the history, not a gap inside it, so it is not counted. An open gap counts as «идёт».
    /// </summary>
    public static string Summary(IReadOnlyList<GapBand> gaps)
    {
        int n = 0;
        double total = 0;
        bool open = false;
        foreach (var g in gaps)
        {
            if (g.IsHistoryStart) continue;
            n++;
            if (double.IsFinite(g.Duration)) total += g.Duration;
            else open = true;
        }
        if (n == 0) return "";
        string head = "⚠ " + n.ToString(CultureInfo.InvariantCulture) + " " + Plural(n, "разрыв", "разрыва", "разрывов") + " данных";
        return head + " · " + FormatDuration(total) + (open ? " · идёт" : "");
    }

    /// <summary>Russian plural: 1 круг, 2 круга, 5 кругов, 11 кругов, 21 круг.</summary>
    public static string Plural(int n, string one, string few, string many)
    {
        int a = Math.Abs(n) % 100, b = a % 10;
        if (a is >= 11 and <= 14) return many;
        return b == 1 ? one : b is >= 2 and <= 4 ? few : many;
    }

    /// <summary>«23 с», «4 мин 05 с», «7 ч 02 мин» (09 §4.4: units after a space).</summary>
    public static string FormatDuration(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds < 0) return "?";
        long s = (long)Math.Round(seconds, MidpointRounding.AwayFromZero);
        if (s < 60) return s.ToString(CultureInfo.InvariantCulture) + " с";
        if (s < 3600)
            return (s / 60).ToString(CultureInfo.InvariantCulture) + " мин " + (s % 60).ToString("00", CultureInfo.InvariantCulture) + " с";
        long m = (s + 30) / 60; // whole minutes
        return (m / 60).ToString(CultureInfo.InvariantCulture) + " ч " + (m % 60).ToString("00", CultureInfo.InvariantCulture) + " мин";
    }
}

/// <summary>A point of a chart series: session time and value.</summary>
public readonly record struct ChartPoint(double T, double V);

/// <summary>
/// Decimation for drawing (11 §3.5, B-11, 10 §6.3): at most <see cref="MaxPointsPerSeries"/> points per series.
/// Min/max per pixel column keeps outliers visible. Gaps are respected by the caller: decimate each observed segment.
/// </summary>
public static class ChartDecimation
{
    /// <summary>B-11: ≤ 2 000 points per series after decimation.</summary>
    public const int MaxPointsPerSeries = 2000;

    /// <summary>
    /// Points of a time-sorted series inside [<paramref name="from"/>, <paramref name="to"/>] (plus one neighbour on each
    /// side so a line reaches the edge), reduced to the first, minimum and maximum of each of <paramref name="columns"/>
    /// columns in time order. At most <see cref="MaxPointsPerSeries"/> points whatever the column count.
    /// </summary>
    public static List<ChartPoint> MinMaxPerColumn(IReadOnlyList<ChartPoint> points, double from, double to, int columns)
    {
        var result = new List<ChartPoint>();
        if (points.Count == 0 || !(to > from)) return result;

        int lo = 0, hi = points.Count - 1;
        while (lo < points.Count && points[lo].T < from) lo++;
        while (hi >= 0 && points[hi].T > to) hi--;
        if (lo > 0) lo--;
        if (hi < points.Count - 1) hi++;
        if (lo > hi) return result;

        int count = hi - lo + 1;
        // Two points per column at most (min and max), the neighbours count too
        int cols = Math.Clamp(columns, 1, (MaxPointsPerSeries - 2) / 2);
        if (count <= MaxPointsPerSeries && count <= cols * 2)
        {
            for (int i = lo; i <= hi; i++) result.Add(points[i]);
            return result;
        }

        double width = (to - from) / cols;
        int idx = lo;
        if (points[idx].T < from) result.Add(points[idx++]);
        int last = hi;
        bool tailNeighbour = points[hi].T > to;
        if (tailNeighbour) last = hi - 1;

        while (idx <= last)
        {
            int col = (int)Math.Min(cols - 1, Math.Max(0, Math.Floor((points[idx].T - from) / width)));
            int minI = idx, maxI = idx;
            int j = idx + 1;
            while (j <= last && (int)Math.Min(cols - 1, Math.Max(0, Math.Floor((points[j].T - from) / width))) == col)
            {
                if (points[j].V < points[minI].V) minI = j;
                if (points[j].V > points[maxI].V) maxI = j;
                j++;
            }
            if (minI == maxI) result.Add(points[minI]);
            else if (minI < maxI) { result.Add(points[minI]); result.Add(points[maxI]); }
            else { result.Add(points[maxI]); result.Add(points[minI]); }
            idx = j;
        }
        if (tailNeighbour) result.Add(points[hi]);
        return result;
    }

    /// <summary>
    /// Largest-Triangle-Three-Buckets (Steinarsson 2013) for smooth series (rolling means, gaps — 10 §6.3): keeps the
    /// first and the last point and one point per bucket, the one that spans the largest triangle with the point kept
    /// before it and the mean of the next bucket. At most <paramref name="threshold"/> points (clamped to
    /// <see cref="MaxPointsPerSeries"/>); a series that already fits is returned as is.
    /// </summary>
    public static List<ChartPoint> Lttb(IReadOnlyList<ChartPoint> points, int threshold)
    {
        int n = points.Count;
        int target = Math.Clamp(threshold, 3, MaxPointsPerSeries);
        var result = new List<ChartPoint>(Math.Min(n, target));
        if (n <= target)
        {
            for (int i = 0; i < n; i++) result.Add(points[i]);
            return result;
        }

        double every = (double)(n - 2) / (target - 2);
        int a = 0;
        result.Add(points[0]);
        for (int b = 0; b < target - 2; b++)
        {
            // Mean of the next bucket (the last point for the last bucket)
            int nextStart = (int)Math.Floor((b + 1) * every) + 1;
            int nextEnd = Math.Min((int)Math.Floor((b + 2) * every) + 1, n);
            if (nextStart >= n - 1) { nextStart = n - 1; nextEnd = n; }
            double avgT = 0, avgV = 0;
            for (int i = nextStart; i < nextEnd; i++) { avgT += points[i].T; avgV += points[i].V; }
            int cnt = Math.Max(1, nextEnd - nextStart);
            avgT /= cnt;
            avgV /= cnt;

            int start = (int)Math.Floor(b * every) + 1;
            int end = Math.Min((int)Math.Floor((b + 1) * every) + 1, n - 1);
            var pa = points[a];
            double best = -1;
            int bestI = start;
            for (int i = start; i < end; i++)
            {
                double area = Math.Abs((pa.T - avgT) * (points[i].V - pa.V) - (pa.T - points[i].T) * (avgV - pa.V));
                if (area > best) { best = area; bestI = i; }
            }
            result.Add(points[bestI]);
            a = bestI;
        }
        result.Add(points[n - 1]);
        return result;
    }
}

/// <summary>
/// Chart selection shared by the chart sections (S-06, S-08, S-09): the selected team and the hovered one (10 §6.2).
/// A minimal stand-in for <c>SelectionModel</c> of 10 §11.4, which no task of the backlog creates yet; the host passes
/// one instance to every chart view (<see cref="ChartWorkspace"/>), so the selection survives maximize and workspace
/// switches. UI thread only.
/// <para>Focus rule of 05 §3.2 (DL-041, DL-042): <see cref="SelectedEntryId"/> is the user's choice, and while the user
/// has not chosen a team it is <see cref="OwnEntryId"/> — including an automatic assignment of the own entry. The own
/// entry only arrives through <see cref="SetOwnEntry"/> (from frames); a later change of it never replaces the user's
/// choice, and nothing here changes the own entry or the iRacing camera: the focus is an interface state only.</para>
/// </summary>
public sealed class ChartSelection
{
    private int? _user;
    private int? _own;
    private int? _hover;
    private long _version;

    /// <summary>
    /// Focused team (EntryId): the user's choice, else <see cref="OwnEntryId"/> (05 §3.2: by default
    /// <c>SelectedEntryId = OwnEntryId</c>); null when neither is known.
    /// </summary>
    public int? SelectedEntryId => _user ?? _own;

    /// <summary>The team the user chose (a row, a lane, an event, Ctrl+K), or null while the focus follows the own entry.</summary>
    public int? UserSelectedEntryId => _user;

    /// <summary>«Наша команда» as the frames report it (<c>OwnEntryId</c>); read only for the focus rule.</summary>
    public int? OwnEntryId => _own;

    /// <summary>True while the focus follows <see cref="OwnEntryId"/> (the user has not chosen a team).</summary>
    public bool FollowsOwnEntry => _user is null;

    /// <summary>Incremented on every change of <see cref="SelectedEntryId"/>: panels report which version they show (UX-05).</summary>
    public long Version => _version;

    /// <summary>Hovered team (a row of the table, a lane); highlights but does not select.</summary>
    public int? HoverEntryId => _hover;

    /// <summary>The selected team changed. Raised synchronously on the UI thread (UX-05).</summary>
    public event EventHandler? SelectionChanged;

    /// <summary>The hovered team changed: panels redraw a highlight only, data is not rebuilt.</summary>
    public event EventHandler? HoverChanged;

    /// <summary>
    /// The user's choice of a team; null clears it (a second click on the selected row, ✕ of the team card), and the
    /// focus goes back to the own entry. Raises <see cref="SelectionChanged"/> whenever the user's choice changed — also
    /// when the focused team stays the same (our own row clicked or cleared), so every table re-syncs its selected row.
    /// </summary>
    public void Select(int? entryId)
    {
        if (entryId == _user) return;
        _user = entryId;
        _version++;
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// The own entry from the latest frame (<c>RaceSummary.OwnEntryId</c> / <c>RaceHistoryState.OwnEntryId</c>,
    /// automatic or chosen by the user). Moves the focus only while the user has not chosen a team (DL-041).
    /// </summary>
    public void SetOwnEntry(int? ownEntryId)
    {
        if (ownEntryId == _own) return;
        int? before = SelectedEntryId;
        _own = ownEntryId;
        RaiseIfChanged(before);
    }

    private void RaiseIfChanged(int? before)
    {
        if (SelectedEntryId == before) return;
        _version++;
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Hover(int? entryId)
    {
        if (entryId == _hover) return;
        _hover = entryId;
        HoverChanged?.Invoke(this, EventArgs.Empty);
    }
}

/// <summary>
/// What the chart sections of one window share (10 §6.1, §11.4): one <see cref="ChartTimeAxis"/> and one
/// <see cref="ChartSelection"/>. Every chart view of every slot gets the same instance, so a maximized chart and the
/// chart it came from show the same range, the same pinned time and the same selected team (10 §12).
/// </summary>
public sealed class ChartWorkspace
{
    private bool _escapeAttached;

    public ChartWorkspace(ChartTimeAxis? axis = null, ChartSelection? selection = null)
    {
        Axis = axis ?? new ChartTimeAxis();
        Selection = selection ?? new ChartSelection();
    }

    public ChartTimeAxis Axis { get; }

    public ChartSelection Selection { get; }

    /// <summary>
    /// Adds the chart Esc step to the shell once (10 §9: the pinned time cursor is a step of the section; after it the
    /// shell restores a maximized panel).
    /// </summary>
    public void AttachEscape(Shell.ShellViewModel shell)
    {
        if (_escapeAttached) return;
        _escapeAttached = true;
        shell.AddEscapeStep(Axis.ClearPinned);
    }
}

/// <summary>
/// The one time axis of a workspace (10 §6.1, §11.4 <c>ChartTimeAxis</c>): every chart (S-06, S-08, the gap chart in A)
/// shows the same visible range, so one moment is one x. A left label field of <see cref="LabelFieldWidth"/> px is
/// the same in every chart. Ranges: 30 мин / 2 ч / 6 ч / Стинт / Гонка; Ctrl + wheel zooms, drag pans, double click
/// resets; «● Сейчас» follows the live edge until the user moves the axis (End or the button turns it back on).
/// The cursor (hover) and the pinned time only raise <see cref="CursorChanged"/>: data is not recomputed for them.
/// Pure state on the UI thread; no WPF elements.
/// </summary>
public sealed class ChartTimeAxis
{
    /// <summary>Label field on the left of every chart, px (10 §6.1).</summary>
    public const double LabelFieldWidth = 150;

    /// <summary>Narrowest zoom: one minute.</summary>
    public const double MinSpanSeconds = 60;

    /// <summary>Widest zoom: 72 h (a 48 h race with margin).</summary>
    public const double MaxSpanSeconds = 72 * 3600;

    /// <summary>Minimum distance between two axis labels, px.</summary>
    public const double MinTickSpacing = 80;

    private static readonly double[] TickSteps =
        [60, 120, 300, 600, 900, 1800, 3600, 7200, 10800, 21600, 43200, 86400];

    private static readonly int[] LapSteps = [1, 2, 5, 10, 20, 25, 50, 100, 200, 250, 500, 1000];

    private double _start = double.NaN, _end = double.NaN;
    private double _liveEdge = double.NaN, _raceStart = double.NaN, _stintStart = double.NaN;
    private double _cursor = double.NaN, _pinned = double.NaN;
    private ImmutableArray<(double Time, int Lap)> _lapReference = ImmutableArray<(double, int)>.Empty;

    public ChartTimeAxis(TimeRangePreset preset = TimeRangePreset.Race)
    {
        Preset = Enum.IsDefined(preset) && preset != TimeRangePreset.Custom ? preset : TimeRangePreset.Race;
    }

    /// <summary>Visible range start, session seconds (NaN until the first live edge).</summary>
    public double Start => _start;

    public double End => _end;

    public double Span => _end - _start;

    public bool HasRange => double.IsFinite(_start) && double.IsFinite(_end) && _end > _start;

    /// <summary>Session time of the latest frame («сейчас»).</summary>
    public double LiveEdge => _liveEdge;

    /// <summary>Start of the race or of the history, whichever is known first.</summary>
    public double RaceStart => _raceStart;

    public double StintStart => _stintStart;

    public bool FollowLive { get; private set; } = true;

    public TimeRangePreset Preset { get; private set; }

    public TimeAxisMode Mode { get; private set; } = TimeAxisMode.Time;

    /// <summary>«круги #17» in lap mode (10 §6.1).</summary>
    public string LapReferenceCaption { get; private set; } = "";

    /// <summary>Hover time, NaN when the mouse is outside every chart.</summary>
    public double CursorTime => _cursor;

    /// <summary>Pinned time cursor (click), NaN when none. Seen by S-10 and S-05 (10 §6.2).</summary>
    public double PinnedTime => _pinned;

    /// <summary>Visible range, mode or follow-live changed: charts redraw their layers.</summary>
    public event EventHandler? RangeChanged;

    /// <summary>Hover or pinned cursor changed: charts redraw only the cursor layer.</summary>
    public event EventHandler? CursorChanged;

    /// <summary>Preset span in seconds; NaN for Stint, Race and Custom (they depend on data).</summary>
    public static double PresetSpan(TimeRangePreset preset) => preset switch
    {
        TimeRangePreset.Minutes30 => 1800,
        TimeRangePreset.Hours2 => 7200,
        TimeRangePreset.Hours6 => 21600,
        _ => double.NaN,
    };

    /// <summary>Caption of a preset button.</summary>
    public static string PresetCaption(TimeRangePreset preset) => preset switch
    {
        TimeRangePreset.Minutes30 => "30 мин",
        TimeRangePreset.Hours2 => "2 ч",
        TimeRangePreset.Hours6 => "6 ч",
        TimeRangePreset.Stint => "Стинт",
        TimeRangePreset.Race => "Гонка",
        _ => "Свой",
    };

    /// <summary>
    /// A new frame (≤ 4 Hz): the live edge and the race start. While following, the range moves with the live edge;
    /// otherwise it stays where the user left it. A first edge always sets the range.
    /// </summary>
    public void UpdateLive(double raceStart, double liveEdge)
    {
        bool changed = false;
        if (double.IsFinite(raceStart) && !raceStart.Equals(_raceStart)) { _raceStart = raceStart; changed = true; }
        if (double.IsFinite(liveEdge) && !liveEdge.Equals(_liveEdge)) { _liveEdge = liveEdge; changed = true; }
        if (!changed) return;
        if (FollowLive || !HasRange) Apply();
        else RangeChanged?.Invoke(this, EventArgs.Empty); // live layer: the «сейчас» line moved
    }

    /// <summary>Start of the reference stint for the Stint preset (set by the stint timeline from history).</summary>
    public void SetStintStart(double stintStart)
    {
        if (stintStart.Equals(_stintStart) || (double.IsNaN(stintStart) && double.IsNaN(_stintStart))) return;
        _stintStart = stintStart;
        if (Preset == TimeRangePreset.Stint && FollowLive) Apply();
    }

    /// <summary>A range button: the preset, following the live edge.</summary>
    public void SetPreset(TimeRangePreset preset)
    {
        if (!Enum.IsDefined(preset) || preset == TimeRangePreset.Custom) return;
        Preset = preset;
        FollowLive = true;
        Apply();
    }

    /// <summary>«● Сейчас» or End: follow the live edge again, keeping the span.</summary>
    public void GoLive()
    {
        FollowLive = true;
        Apply();
    }

    /// <summary>Double click: back to the preset (Race after a custom zoom) and following the live edge.</summary>
    public void Reset()
    {
        if (Preset == TimeRangePreset.Custom) Preset = TimeRangePreset.Race;
        FollowLive = true;
        Apply();
    }

    /// <summary>Drag: shifts the range by <paramref name="seconds"/>; turns «● Сейчас» off. Kept inside [race start, now].</summary>
    public void Pan(double seconds)
    {
        if (!HasRange || !double.IsFinite(seconds) || seconds == 0) return;
        double span = Span;
        double start = _start + seconds, end = _end + seconds;
        double max = double.IsFinite(_liveEdge) ? _liveEdge : end;
        double min = double.IsFinite(_raceStart) ? _raceStart : start;
        if (end > max) { end = max; start = end - span; }
        if (start < min) { start = min; end = start + span; }
        FollowLive = false;
        SetRange(start, end);
    }

    /// <summary>
    /// Ctrl + wheel: span × <paramref name="factor"/> around <paramref name="anchorTime"/> (the time under the mouse),
    /// which keeps its x. While following, the right edge stays on the live edge.
    /// </summary>
    public void Zoom(double factor, double anchorTime)
    {
        if (!HasRange || !double.IsFinite(factor) || factor <= 0) return;
        double span = Math.Clamp(Span * factor, MinSpanSeconds, MaxSpanSeconds);
        Preset = TimeRangePreset.Custom;
        if (FollowLive || !double.IsFinite(anchorTime))
        {
            double end = FollowLive && double.IsFinite(_liveEdge) ? _liveEdge : _end;
            SetRange(end - span, end);
            return;
        }
        double rel = (anchorTime - _start) / Span;
        rel = Math.Clamp(rel, 0, 1);
        double start = anchorTime - rel * span;
        SetRange(start, start + span);
    }

    /// <summary>x of a time in a plot <paramref name="plotWidth"/> px wide (0 = left edge of the plot).</summary>
    public double TimeToX(double time, double plotWidth) =>
        HasRange ? (time - _start) / Span * plotWidth : double.NaN;

    public double XToTime(double x, double plotWidth) =>
        HasRange && plotWidth > 0 ? _start + x / plotWidth * Span : double.NaN;

    /// <summary>Mouse over a chart: crosshair on every chart (10 §6.2).</summary>
    public void SetCursor(double time)
    {
        if (time.Equals(_cursor) || (double.IsNaN(time) && double.IsNaN(_cursor))) return;
        _cursor = time;
        CursorChanged?.Invoke(this, EventArgs.Empty);
    }

    public void ClearCursor() => SetCursor(double.NaN);

    /// <summary>A click pins the time cursor; a second click (or Esc) removes it (10 §6.2).</summary>
    public void TogglePinned(double time)
    {
        _pinned = double.IsNaN(_pinned) && double.IsFinite(time) ? time : double.NaN;
        CursorChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Esc step of the charts (10 §9): true when a pinned cursor was removed.</summary>
    public bool ClearPinned()
    {
        if (double.IsNaN(_pinned)) return false;
        _pinned = double.NaN;
        CursorChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    /// <summary>
    /// Lap mode (10 §6.1): labels count laps of the reference car (ours by default); <paramref name="crossings"/> are
    /// its line crossings (time, lap number) in time order. An empty reference falls back to time labels.
    /// </summary>
    public void SetLapReference(string carNumber, IEnumerable<(double Time, int Lap)> crossings)
    {
        _lapReference = crossings.Where(c => double.IsFinite(c.Time)).OrderBy(c => c.Time).ToImmutableArray();
        LapReferenceCaption = string.IsNullOrEmpty(carNumber) ? "круги" : "круги #" + carNumber;
        if (Mode == TimeAxisMode.Laps) RangeChanged?.Invoke(this, EventArgs.Empty);
    }

    public void SetMode(TimeAxisMode mode)
    {
        if (!Enum.IsDefined(mode) || mode == Mode) return;
        Mode = mode;
        RangeChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Laps completed by the reference car at <paramref name="time"/>; −1 when unknown.</summary>
    public int LapAt(double time)
    {
        int lap = -1;
        foreach (var (t, l) in _lapReference)
        {
            if (t > time) break;
            lap = l;
        }
        return lap;
    }

    /// <summary>Axis labels (time, caption) for a plot <paramref name="plotWidth"/> px wide, at least <see cref="MinTickSpacing"/> apart.</summary>
    public IReadOnlyList<(double Time, string Label)> Ticks(double plotWidth)
    {
        var ticks = new List<(double, string)>();
        if (!HasRange || plotWidth <= 0) return ticks;

        if (Mode == TimeAxisMode.Laps && !_lapReference.IsEmpty)
        {
            var visible = _lapReference.Where(c => c.Time >= _start && c.Time <= _end).ToList();
            if (visible.Count == 0) return ticks;
            double pxPerLap = visible.Count > 1
                ? (TimeToX(visible[^1].Time, plotWidth) - TimeToX(visible[0].Time, plotWidth)) / Math.Max(1, visible[^1].Lap - visible[0].Lap)
                : plotWidth;
            int step = LapSteps[^1];
            foreach (var s in LapSteps)
                if (s * pxPerLap >= MinTickSpacing) { step = s; break; }
            foreach (var (t, l) in visible)
                if (l % step == 0) ticks.Add((t, "кр " + l.ToString(CultureInfo.InvariantCulture)));
            return ticks;
        }

        double origin = double.IsFinite(_raceStart) ? _raceStart : 0;
        double stepS = TickSteps[^1];
        foreach (var s in TickSteps)
            if (s / Span * plotWidth >= MinTickSpacing) { stepS = s; break; }
        double first = origin + Math.Ceiling((_start - origin) / stepS) * stepS;
        for (double t = first; t <= _end + 1e-6 && ticks.Count < 200; t += stepS)
            ticks.Add((t, FormatElapsed(t - origin)));
        return ticks;
    }

    /// <summary>Elapsed race time as «h:mm» («-0:05» before the start).</summary>
    public static string FormatElapsed(double seconds)
    {
        if (!double.IsFinite(seconds)) return "—";
        string sign = seconds < 0 ? "-" : "";
        long m = (long)Math.Round(Math.Abs(seconds) / 60, MidpointRounding.AwayFromZero);
        return sign + (m / 60).ToString(CultureInfo.InvariantCulture) + ":" + (m % 60).ToString("00", CultureInfo.InvariantCulture);
    }

    private void Apply()
    {
        if (!double.IsFinite(_liveEdge)) return;
        double end = FollowLive || !HasRange ? _liveEdge : _end;
        double start;
        switch (Preset)
        {
            case TimeRangePreset.Minutes30:
            case TimeRangePreset.Hours2:
            case TimeRangePreset.Hours6:
                start = end - PresetSpan(Preset);
                break;
            case TimeRangePreset.Stint:
                start = double.IsFinite(_stintStart) && _stintStart < end ? _stintStart
                    : double.IsFinite(_raceStart) ? _raceStart : end - PresetSpan(TimeRangePreset.Minutes30);
                break;
            case TimeRangePreset.Custom:
                start = end - (HasRange ? Span : PresetSpan(TimeRangePreset.Minutes30));
                break;
            default:
                start = double.IsFinite(_raceStart) && _raceStart < end ? _raceStart : end - PresetSpan(TimeRangePreset.Minutes30);
                break;
        }
        if (end - start < MinSpanSeconds) start = end - MinSpanSeconds;
        SetRange(start, end);
    }

    private void SetRange(double start, double end)
    {
        _start = start;
        _end = end;
        RangeChanged?.Invoke(this, EventArgs.Empty);
    }
}

/// <summary>
/// Text for charts with tabular digits (09 §4.2, §7: axis labels are tabular): a <see cref="GlyphRun"/> where every
/// digit advances by the width of «0». Glyph runs are cached by (text, size, DPI). Text with characters Bahnschrift
/// lacks (⚠, ≈, ●) falls back to <see cref="FormattedText"/> on the font chain.
/// </summary>
public static class ChartText
{
    private const int MaxCache = 1024;
    private static readonly Typeface Face = new(new FontFamily("Bahnschrift"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
    private static readonly Typeface FallbackFace = new(new FontFamily(LabWorkspace.FontFamilyChain), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
    // Per thread: the window may live on its own STA thread (PERF-04 fallback, 10 §11.5)
    [ThreadStatic] private static Dictionary<(string, double, double), (GlyphRun? Run, double Width)>? _cache;
    [ThreadStatic] private static GlyphTypeface? _glyphs;
    [ThreadStatic] private static bool _glyphsResolved;

    private static Dictionary<(string, double, double), (GlyphRun? Run, double Width)> Cache => _cache ??= new();

    /// <summary>Draws <paramref name="text"/> with its top-left at <paramref name="origin"/>; returns the width.</summary>
    public static double Draw(DrawingContext dc, string text, Point origin, double size, Brush brush, double pixelsPerDip)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        var (run, width) = Get(text, size, pixelsPerDip);
        if (run != null)
        {
            var shift = new TranslateTransform(origin.X, origin.Y);
            shift.Freeze();
            dc.PushTransform(shift);
            dc.DrawGlyphRun(brush, run);
            dc.Pop();
            return width;
        }
        var ft = new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, FallbackFace, size, brush, pixelsPerDip);
        dc.DrawText(ft, origin);
        return ft.WidthIncludingTrailingWhitespace;
    }

    /// <summary>Width of <paramref name="text"/> as <see cref="Draw"/> would draw it.</summary>
    public static double Measure(string text, double size, double pixelsPerDip)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        var (run, width) = Get(text, size, pixelsPerDip);
        if (run != null) return width;
        var ft = new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, FallbackFace, size, Brushes.White, pixelsPerDip);
        return ft.WidthIncludingTrailingWhitespace;
    }

    private static (GlyphRun? Run, double Width) Get(string text, double size, double pixelsPerDip)
    {
        var key = (text, size, pixelsPerDip);
        if (Cache.TryGetValue(key, out var hit)) return hit;
        var made = Make(text, size, pixelsPerDip);
        if (Cache.Count >= MaxCache) Cache.Clear();
        Cache[key] = made;
        return made;
    }

    private static (GlyphRun? Run, double Width) Make(string text, double size, double pixelsPerDip)
    {
        if (!_glyphsResolved)
        {
            _glyphsResolved = true;
            if (!Face.TryGetGlyphTypeface(out _glyphs)) _glyphs = null;
        }
        var gt = _glyphs;
        if (gt == null) return (null, 0);
        var map = gt.CharacterToGlyphMap;
        if (!map.TryGetValue('0', out ushort zero)) return (null, 0);
        double digitAdvance = gt.AdvanceWidths[zero] * size;
        var indices = new ushort[text.Length];
        var advances = new double[text.Length];
        double width = 0;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (!map.TryGetValue(c, out ushort g)) return (null, 0);
            indices[i] = g;
            advances[i] = char.IsAsciiDigit(c) ? digitAdvance : gt.AdvanceWidths[g] * size;
            width += advances[i];
        }
        var baseline = new Point(0, gt.Baseline * size);
        var run = new GlyphRun(gt, 0, false, size, (float)pixelsPerDip, indices, baseline, advances,
            null, null, null, null, null, null);
        return (run, width);
    }
}

/// <summary>Layers of a <see cref="ChartSurface"/> (10 §11.3), redrawn at different rhythms.</summary>
[Flags]
public enum ChartLayers : byte
{
    None = 0,
    /// <summary>Bands (gaps, FCY), grid — on range or size change.</summary>
    Background = 1,
    /// <summary>Points, lines, bars — on a new data version, ≤ 1 Hz.</summary>
    Series = 2,
    /// <summary>«Сейчас», the pit in progress — 4 Hz.</summary>
    Live = 4,
    /// <summary>Crosshair and pinned cursor — on mouse movement only.</summary>
    Cursor = 8,
    All = Background | Series | Live | Cursor,
}

/// <summary>
/// Base of the Race Control charts (10 §11.3): a <see cref="FrameworkElement"/> with four <see cref="DrawingVisual"/>
/// layers. The plot starts at <see cref="ChartTimeAxis.LabelFieldWidth"/>, so every chart puts one time at one x.
/// Requests to redraw are collected into one <see cref="CompositionTarget.Rendering"/> (10 §11.4). Pointer: hover sets
/// the axis cursor, Ctrl + wheel zooms, drag pans, double click resets, a click pins the cursor and reports the point.
/// A chart that is not loaded (hidden tab, collapsed panel) is unsubscribed from the axis (11 §3.4).
/// Pens and brushes are frozen; subclasses freeze the geometries they build.
/// </summary>
public abstract class ChartSurface : FrameworkElement
{
    protected static readonly Pen GridPen = Frozen(new Pen(LabWorkspace.Grid, 1));
    protected static readonly Pen NowPen = Frozen(new Pen(LabTheme.Gold, 1.5));
    protected static readonly Pen CursorPen = Frozen(new Pen(Frozen(new SolidColorBrush(Color.FromArgb(0x80, 0xF4, 0xF4, 0xF5))), 1)
    {
        DashStyle = Frozen(new DashStyle([3, 3], 0)),
    });
    protected static readonly Pen PinnedPen = Frozen(new Pen(LabTheme.Text, 1) { DashStyle = Frozen(new DashStyle([4, 2], 0)) });
    protected static readonly Pen GapEdgePen = Frozen(new Pen(LabWorkspace.Warning, 1));

    /// <summary>Gap hatch: dense 135° lines in <c>GapHatch</c> (09 §2.6).</summary>
    public static readonly Brush GapHatchBrush = Hatch(LabWorkspace.GapHatch.Color, 4, rising: false, thickness: 1);

    /// <summary>FCY hatch: sparser 45° lines in <c>FcyHatch</c> (09 §2.6). Angle, density and caption differ from a gap.</summary>
    public static readonly Brush FcyHatchBrush = Hatch(LabWorkspace.FcyHatch.Color, 8, rising: true, thickness: 1);

    /// <summary>Under the gap hatch: the data is not there, so the band is darker than the plot.</summary>
    public static readonly Brush GapUnderBrush = Frozen(new SolidColorBrush(Color.FromArgb(0x59, 0x0E, 0x0F, 0x11)));

    private readonly VisualCollection _visuals;
    private readonly DrawingVisual _background = new(), _series = new(), _live = new(), _cursorLayer = new();
    private ChartTimeAxis? _axis;
    private ChartLayers _dirty = ChartLayers.All;
    private bool _renderingHooked;
    private bool _subscribed;
    private Point? _pressAt;
    private double _pressTime = double.NaN;
    private bool _dragged;

    protected ChartSurface()
    {
        _visuals = new VisualCollection(this) { _background, _series, _live, _cursorLayer };
        ClipToBounds = true;
        Focusable = false;
        Loaded += (_, _) => { Subscribe(); Invalidate(ChartLayers.All); };
        Unloaded += (_, _) => Unsubscribe();
    }

    /// <summary>The shared axis of the workspace.</summary>
    public ChartTimeAxis? Axis
    {
        get => _axis;
        set
        {
            if (ReferenceEquals(value, _axis)) return;
            Unsubscribe();
            _axis = value;
            if (IsLoaded) Subscribe();
            Invalidate(ChartLayers.All);
        }
    }

    /// <summary>Plot width in px (the label field is excluded).</summary>
    public double PlotWidth => Math.Max(0, ActualWidth - ChartTimeAxis.LabelFieldWidth);

    /// <summary>
    /// Size of axis labels and captions: the label token of the density mode (10 §12, 09 §5), never below the UX-07
    /// label minimum. Signs inside lanes use the same size.
    /// </summary>
    public double LabelFontSize
    {
        get => _labelFontSize;
        set
        {
            double v = double.IsFinite(value) ? Math.Max(LabWorkspace.MinLabelFontSize, value) : LabWorkspace.CompactSizes.LabelFontSize;
            if (v.Equals(_labelFontSize)) return;
            _labelFontSize = v;
            InvalidateMeasure();
            Invalidate(ChartLayers.All);
        }
    }

    private double _labelFontSize = LabWorkspace.CompactSizes.LabelFontSize;

    /// <summary>A click without drag inside the plot: the time and the y of the click (selection is the subclass's job).</summary>
    public event Action<double, double>? PlotClicked;

    /// <summary>Requests a redraw of <paramref name="layers"/>; all requests of a frame are drawn once.</summary>
    public void Invalidate(ChartLayers layers)
    {
        _dirty |= layers;
        if (_renderingHooked || !IsLoaded) return;
        _renderingHooked = true;
        CompositionTarget.Rendering += OnRendering;
    }

    /// <summary>Draws all dirty layers now (tests and the first layout).</summary>
    public void RenderNow()
    {
        var dirty = _dirty;
        _dirty = ChartLayers.None;
        var size = new Size(ActualWidth, ActualHeight);
        double ppd = PixelsPerDip;
        if ((dirty & ChartLayers.Background) != 0) Draw(_background, dc => RenderBackground(dc, size, ppd));
        if ((dirty & ChartLayers.Series) != 0) Draw(_series, dc => RenderSeries(dc, size, ppd));
        if ((dirty & ChartLayers.Live) != 0) Draw(_live, dc => RenderLive(dc, size, ppd));
        if ((dirty & ChartLayers.Cursor) != 0) Draw(_cursorLayer, dc => RenderCursor(dc, size, ppd));
    }

    /// <summary>The drawing of one layer (tests read it to check what is drawn and that resources are frozen).</summary>
    public DrawingGroup LayerDrawing(ChartLayers layer) => VisualTreeHelper.GetDrawing(layer switch
    {
        ChartLayers.Background => _background,
        ChartLayers.Series => _series,
        ChartLayers.Live => _live,
        _ => _cursorLayer,
    });

    protected double PixelsPerDip => VisualTreeHelper.GetDpi(this).PixelsPerDip;

    /// <summary>x in the element of a time (NaN without a range).</summary>
    protected double X(double time) => _axis == null ? double.NaN : ChartTimeAxis.LabelFieldWidth + _axis.TimeToX(time, PlotWidth);

    /// <summary>Same as <see cref="X"/>, clamped to the plot (for bands that extend past the visible range).</summary>
    protected double XClamped(double time)
    {
        if (_axis is not { HasRange: true }) return double.NaN;
        double x = double.IsNegativeInfinity(time) ? double.NegativeInfinity
            : double.IsPositiveInfinity(time) ? double.PositiveInfinity : X(time);
        return Math.Clamp(x, ChartTimeAxis.LabelFieldWidth, ChartTimeAxis.LabelFieldWidth + PlotWidth);
    }

    protected abstract void RenderBackground(DrawingContext dc, Size size, double pixelsPerDip);

    protected abstract void RenderSeries(DrawingContext dc, Size size, double pixelsPerDip);

    /// <summary>Live layer: the «сейчас» line by default.</summary>
    protected virtual void RenderLive(DrawingContext dc, Size size, double pixelsPerDip)
    {
        if (_axis is not { HasRange: true } || !double.IsFinite(_axis.LiveEdge)) return;
        double x = X(_axis.LiveEdge);
        if (x < ChartTimeAxis.LabelFieldWidth || x > size.Width + 0.5) return;
        x = Math.Min(x, size.Width - 1);
        dc.DrawLine(NowPen, new Point(x, 0), new Point(x, size.Height));
    }

    /// <summary>Cursor layer: hover crosshair and pinned cursor (09 §7).</summary>
    protected virtual void RenderCursor(DrawingContext dc, Size size, double pixelsPerDip)
    {
        if (_axis == null) return;
        if (double.IsFinite(_axis.PinnedTime))
        {
            double x = X(_axis.PinnedTime);
            if (x >= ChartTimeAxis.LabelFieldWidth && x <= size.Width) dc.DrawLine(PinnedPen, new Point(x, 0), new Point(x, size.Height));
        }
        if (double.IsFinite(_axis.CursorTime))
        {
            double x = X(_axis.CursorTime);
            if (x >= ChartTimeAxis.LabelFieldWidth && x <= size.Width) dc.DrawLine(CursorPen, new Point(x, 0), new Point(x, size.Height));
        }
    }

    /// <summary>Hatched no-data bands of observation gaps (values inside are never drawn) and FCY bands.</summary>
    protected void DrawBands(DrawingContext dc, IReadOnlyList<GapBand> gaps, IReadOnlyList<FlagPeriod> flags, double top, double height)
    {
        if (_axis is not { HasRange: true } || height <= 0) return;
        foreach (var f in flags)
        {
            if (f.Phase != RacePhase.Caution) continue;
            double end = double.IsNaN(f.End) ? _axis.LiveEdge : f.End;
            if (!(end > _axis.Start) || !(f.Start < _axis.End)) continue;
            double x0 = XClamped(f.Start), x1 = XClamped(end);
            if (x1 - x0 >= 0.5) dc.DrawRectangle(FcyHatchBrush, null, new Rect(x0, top, x1 - x0, height));
        }
        foreach (var g in gaps)
        {
            if (!(g.To > _axis.Start) || !(g.From < _axis.End)) continue;
            double x0 = XClamped(g.From), x1 = XClamped(double.IsPositiveInfinity(g.To) ? _axis.LiveEdge : g.To);
            if (!(x1 - x0 >= 0.5)) x1 = x0 + 1; // a gap shorter than a pixel stays visible
            var r = new Rect(x0, top, x1 - x0, height);
            dc.DrawRectangle(GapUnderBrush, null, r);
            dc.DrawRectangle(GapHatchBrush, null, r);
            dc.DrawLine(GapEdgePen, new Point(x0 + 0.5, top), new Point(x0 + 0.5, top + height));
            dc.DrawLine(GapEdgePen, new Point(x1 - 0.5, top), new Point(x1 - 0.5, top + height));
        }
    }

    protected override int VisualChildrenCount => _visuals.Count;

    protected override Visual GetVisualChild(int index) => _visuals[index];

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        Invalidate(ChartLayers.All);
    }

    protected override Size MeasureOverride(Size availableSize) => new(
        double.IsInfinity(availableSize.Width) ? ChartTimeAxis.LabelFieldWidth + 200 : availableSize.Width,
        double.IsInfinity(availableSize.Height) ? 120 : availableSize.Height);

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_axis is not { HasRange: true }) return;
        var p = e.GetPosition(this);
        if (_pressAt is { } start && e.LeftButton == MouseButtonState.Pressed)
        {
            if (!_dragged && Math.Abs(p.X - start.X) < SystemParameters.MinimumHorizontalDragDistance) return;
            _dragged = true;
            double t = _axis.XToTime(p.X - ChartTimeAxis.LabelFieldWidth, PlotWidth);
            if (double.IsFinite(t) && double.IsFinite(_pressTime)) _axis.Pan(_pressTime - t);
            return;
        }
        _axis.SetCursor(p.X >= ChartTimeAxis.LabelFieldWidth ? _axis.XToTime(p.X - ChartTimeAxis.LabelFieldWidth, PlotWidth) : double.NaN);
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        _axis?.ClearCursor();
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (_axis is not { HasRange: true }) return;
        if (e.ClickCount == 2)
        {
            _axis.Reset();
            _pressAt = null;
            e.Handled = true;
            return;
        }
        var p = e.GetPosition(this);
        _pressAt = p;
        _dragged = false;
        _pressTime = _axis.XToTime(p.X - ChartTimeAxis.LabelFieldWidth, PlotWidth);
        CaptureMouse();
        e.Handled = true;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (IsMouseCaptured) ReleaseMouseCapture();
        if (_pressAt is { } p && !_dragged && _axis is { HasRange: true })
        {
            if (p.X >= ChartTimeAxis.LabelFieldWidth)
            {
                double t = _axis.XToTime(p.X - ChartTimeAxis.LabelFieldWidth, PlotWidth);
                _axis.TogglePinned(t);
                PlotClicked?.Invoke(t, p.Y);
            }
            else
            {
                PlotClicked?.Invoke(double.NaN, p.Y);
            }
        }
        _pressAt = null;
        _dragged = false;
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        if (_axis is not { HasRange: true } || (Keyboard.Modifiers & ModifierKeys.Control) == 0) return;
        var p = e.GetPosition(this);
        double anchor = _axis.XToTime(p.X - ChartTimeAxis.LabelFieldWidth, PlotWidth);
        _axis.Zoom(e.Delta > 0 ? 0.8 : 1.25, anchor);
        e.Handled = true;
    }

    protected static T Frozen<T>(T f) where T : Freezable
    {
        f.Freeze();
        return f;
    }

    /// <summary>A frozen tiled hatch: one line per <paramref name="spacing"/> px tile, rising (45°) or falling (135°).</summary>
    protected static Brush Hatch(Color color, double spacing, bool rising, double thickness)
    {
        var pen = Frozen(new Pen(Frozen(new SolidColorBrush(color)), thickness));
        var g = new StreamGeometry();
        using (var ctx = g.Open())
        {
            if (rising)
            {
                ctx.BeginFigure(new Point(0, spacing), false, false);
                ctx.LineTo(new Point(spacing, 0), true, false);
                ctx.BeginFigure(new Point(-1, 1), false, false);
                ctx.LineTo(new Point(1, -1), true, false);
                ctx.BeginFigure(new Point(spacing - 1, spacing + 1), false, false);
                ctx.LineTo(new Point(spacing + 1, spacing - 1), true, false);
            }
            else
            {
                ctx.BeginFigure(new Point(0, 0), false, false);
                ctx.LineTo(new Point(spacing, spacing), true, false);
                ctx.BeginFigure(new Point(spacing - 1, -1), false, false);
                ctx.LineTo(new Point(spacing + 1, 1), true, false);
                ctx.BeginFigure(new Point(-1, spacing - 1), false, false);
                ctx.LineTo(new Point(1, spacing + 1), true, false);
            }
        }
        g.Freeze();
        var drawing = Frozen(new GeometryDrawing(null, pen, g));
        var brush = new DrawingBrush(drawing)
        {
            TileMode = TileMode.Tile,
            Viewport = new Rect(0, 0, spacing, spacing),
            ViewportUnits = BrushMappingMode.Absolute,
            Viewbox = new Rect(0, 0, spacing, spacing),
            ViewboxUnits = BrushMappingMode.Absolute,
            Stretch = Stretch.None,
        };
        brush.Freeze();
        return brush;
    }

    private void Subscribe()
    {
        if (_subscribed || _axis == null) return;
        _axis.RangeChanged += OnRangeChanged;
        _axis.CursorChanged += OnCursorChanged;
        _subscribed = true;
        OnAttached();
    }

    private void Unsubscribe()
    {
        if (_renderingHooked)
        {
            CompositionTarget.Rendering -= OnRendering;
            _renderingHooked = false;
        }
        if (!_subscribed || _axis == null) return;
        _axis.RangeChanged -= OnRangeChanged;
        _axis.CursorChanged -= OnCursorChanged;
        _subscribed = false;
        OnDetached();
    }

    /// <summary>Loaded with an axis: subclasses subscribe to their data here.</summary>
    protected virtual void OnAttached() { }

    /// <summary>Unloaded: subclasses drop their subscriptions here (hidden tabs do not update, 11 §3.4).</summary>
    protected virtual void OnDetached() { }

    private void OnRangeChanged(object? sender, EventArgs e) => Invalidate(ChartLayers.All);

    private void OnCursorChanged(object? sender, EventArgs e) => Invalidate(ChartLayers.Cursor);

    private void OnRendering(object? sender, EventArgs e)
    {
        CompositionTarget.Rendering -= OnRendering;
        _renderingHooked = false;
        RenderNow();
    }

    private static void Draw(DrawingVisual visual, Action<DrawingContext> render)
    {
        using var dc = visual.RenderOpen();
        render(dc);
    }
}

/// <summary>
/// Range bar of the shared axis (10 §6.1): 30 мин / 2 ч / 6 ч / Стинт / Гонка, «● Сейчас» (follow the live edge) and
/// Время / Круги. Every chart view shows one; all of them drive the same <see cref="ChartTimeAxis"/>. Subscribed to
/// the axis only while loaded. Text uses the label size of the density mode (10 §12).
/// </summary>
public sealed class ChartAxisToolbar : System.Windows.Controls.StackPanel
{
    private static readonly TimeRangePreset[] Presets =
        [TimeRangePreset.Minutes30, TimeRangePreset.Hours2, TimeRangePreset.Hours6, TimeRangePreset.Stint, TimeRangePreset.Race];

    private readonly ChartTimeAxis _axis;
    private readonly Dictionary<TimeRangePreset, System.Windows.Controls.Button> _presetButtons = new();
    private readonly System.Windows.Controls.Button _live, _mode;

    public ChartAxisToolbar(ChartTimeAxis axis)
    {
        _axis = axis;
        Orientation = System.Windows.Controls.Orientation.Horizontal;
        foreach (var p in Presets)
        {
            var preset = p;
            var b = MakeButton(ChartTimeAxis.PresetCaption(p), "Диапазон оси времени: " + ChartTimeAxis.PresetCaption(p), () => _axis.SetPreset(preset));
            _presetButtons[p] = b;
            Children.Add(b);
        }
        _live = MakeButton("● Сейчас", "Следовать за живым краем (End)", _axis.GoLive);
        _live.Margin = new Thickness(8, 0, 0, 0);
        Children.Add(_live);
        _mode = MakeButton("Время", "Подписи оси: время гонки или круги эталонной машины", () =>
            _axis.SetMode(_axis.Mode == TimeAxisMode.Time ? TimeAxisMode.Laps : TimeAxisMode.Time));
        Children.Add(_mode);
        Loaded += (_, _) => { _axis.RangeChanged += OnRangeChanged; Refresh(); };
        Unloaded += (_, _) => _axis.RangeChanged -= OnRangeChanged;
        Refresh();
    }

    /// <summary>Button of a preset (tests read the highlight).</summary>
    public System.Windows.Controls.Button PresetButton(TimeRangePreset preset) => _presetButtons[preset];

    public System.Windows.Controls.Button LiveButton => _live;

    public System.Windows.Controls.Button ModeButton => _mode;

    /// <summary>Highlights the active preset, «● Сейчас» while following, and the mode caption.</summary>
    public void Refresh()
    {
        foreach (var (p, b) in _presetButtons)
        {
            bool on = _axis.Preset == p;
            b.Foreground = on ? LabTheme.Text : LabWorkspace.TextSecondary;
            b.Background = on ? LabWorkspace.Selected : Brushes.Transparent;
        }
        _live.Foreground = _axis.FollowLive ? LabTheme.Gold : LabWorkspace.TextSecondary;
        _mode.Content = _axis.Mode == TimeAxisMode.Time ? "Время" : string.IsNullOrEmpty(_axis.LapReferenceCaption) ? "Круги" : _axis.LapReferenceCaption;
    }

    private void OnRangeChanged(object? sender, EventArgs e) => Refresh();

    private static System.Windows.Controls.Button MakeButton(string text, string tooltip, Action click)
    {
        var b = new System.Windows.Controls.Button
        {
            Content = text,
            ToolTip = tooltip,
            Padding = new Thickness(6, 1, 6, 1),
            Margin = new Thickness(0, 0, 2, 0),
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            Foreground = LabWorkspace.TextSecondary,
            VerticalAlignment = VerticalAlignment.Center,
        };
        b.SetResourceReference(StyleProperty, "RcFlatButton");
        b.SetResourceReference(System.Windows.Controls.Control.FontSizeProperty, LabWorkspace.SizeKeys.LabelFontSize);
        System.Windows.Automation.AutomationProperties.SetName(b, tooltip);
        b.Click += (_, _) => click();
        return b;
    }
}