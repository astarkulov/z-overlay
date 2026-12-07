using System.Collections.Immutable;
using System.Globalization;
using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Windows.RaceControl.Controls.Charts;
using ApexHUD.Windows.RaceControl.Views.Overview;
using ApexHUD.Windows.RaceControl.Views.PitWall;
using ApexHUD.Windows.RaceControl.Views.Stints;
using ApexHUD.Windows.RaceControl.Views.Strategy;

namespace ApexHUD.Windows.RaceControl.Views.Events;

/// <summary>Filters of the feed (10 §3): Все, Питы, Пилоты, Флаги, Данные, ✎ — and «Алерты» (04 §7.4).</summary>
public enum EventFilter : byte
{
    All = 0,
    Pits = 1,
    Drivers = 2,
    Flags = 3,
    Data = 4,
    Marks = 5,
    Alerts = 6,
}

/// <summary>Category of a feed item; an item shows under «Все» and under its category (alerts also under «Алерты»).</summary>
public enum EventCategory : byte
{
    Other = 0,
    Pits = 1,
    Drivers = 2,
    Flags = 3,
    Data = 4,
    Marks = 5,
}

/// <summary>
/// One line of the feed: time, tag, text with the reason, the team and the moment it points at (a click selects the
/// team and pins the time cursor, 10 §3). <see cref="Repeat"/> &gt; 1 — identical consecutive lines folded «×N».
/// </summary>
public sealed record EventItem(
    string Key,
    double SessionTime,
    string Time,
    string Tag,
    string Text,
    int EntryId,
    EventCategory Category,
    bool IsAlert,
    AlertSeverity Severity = AlertSeverity.Info,
    bool IsPause = false,
    int Repeat = 1,
    bool IsAtPinned = false,
    long Seq = 0);

/// <summary>
/// S-10 Race Events (04 §4, 10 §3): the feed of notable events of the history (pits, drivers, flags, gaps, marks) and
/// the strategy alerts with their reasons (04 §7.4, AC-M-11). Built from <see cref="RaceHistoryState.EventLog"/> and
/// <see cref="RaceControlFrame.Alerts"/>; alerts are kept by their <see cref="StrategyAlert.DedupKey"/>, so a repeat is
/// never shown twice. Rebuilt at most once a second on a new version (10 §11.1), newest first, at most
/// <see cref="MaxItems"/> lines. A click selects the team and pins the time (10 §3, §6.2).
/// </summary>
public sealed class RaceEventsViewModel
{
    public const int MaxItems = 200;
    public const double RebuildSeconds = 1.0;
    private const int MaxAlertsKept = 400;
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    private readonly ChartSelection _selection;
    private readonly ChartTimeAxis? _axis;
    private readonly Func<TimeSpan> _clock;
    private readonly Dictionary<ulong, StrategyAlert> _alerts = new();
    private readonly List<ulong> _alertOrder = new();
    private RaceControlFrame _frame = RaceControlFrame.Empty;
    private long _builtHistory = -1, _builtStrategy = -1;
    private TimeSpan _builtAt = TimeSpan.MinValue;
    private bool _dirty = true;
    private Guid _timeline;

    public RaceEventsViewModel(ChartSelection selection, ChartTimeAxis? axis = null, Func<TimeSpan>? clock = null,
        EventFilter filter = EventFilter.All)
    {
        _selection = selection;
        _axis = axis;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        _clock = clock ?? (() => sw.Elapsed);
        Filter = filter;
        if (_axis != null) _axis.CursorChanged += OnCursor;
    }

    public event EventHandler? Changed;

    public EventFilter Filter { get; private set; }

    /// <summary>The user picked a filter (then the slot default no longer applies).</summary>
    public bool FilterChosen { get; private set; }

    public ImmutableArray<EventItem> Items { get; private set; } = ImmutableArray<EventItem>.Empty;

    /// <summary>Alerts kept so far (deduplicated).</summary>
    public int AlertCount => _alerts.Count;

    public int RebuildCount { get; private set; }

    public string EmptyText { get; private set; } = "Событий ещё нет";

    public void Detach()
    {
        if (_axis != null) _axis.CursorChanged -= OnCursor;
    }

    /// <summary>Default filter of a slot (Инженер «Алерты», 10 §2.3); ignored after the user picked one.</summary>
    public void SetDefaultFilter(EventFilter filter)
    {
        if (FilterChosen || filter == Filter) return;
        Filter = filter;
        Rebuild();
    }

    public void SetFilter(EventFilter filter)
    {
        FilterChosen = true;
        if (filter == Filter) return;
        Filter = filter;
        Rebuild();
    }

    public void ApplyFrame(RaceControlFrame? frame)
    {
        _frame = frame ?? RaceControlFrame.Empty;
        var h = _frame.History;
        if (h != null && h.Timeline.TimelineId != _timeline)
        {
            _timeline = h.Timeline.TimelineId;
            _alerts.Clear();
            _alertOrder.Clear();
        }
        if (!_frame.Alerts.IsDefaultOrEmpty)
            foreach (var a in _frame.Alerts) Keep(a);
        if (_frame.HistoryVersion != _builtHistory || _frame.StrategyVersion != _builtStrategy) _dirty = true;
        Tick();
    }

    /// <summary>UI timer and frames: a pending rebuild runs once a second at most.</summary>
    public void Tick()
    {
        if (!_dirty) return;
        if (_builtAt != TimeSpan.MinValue && (_clock() - _builtAt).TotalSeconds < RebuildSeconds) return;
        Rebuild();
    }

    private void Keep(in StrategyAlert a)
    {
        ulong key = a.DedupKey != 0 ? a.DedupKey
            : (ulong)HashCode.Combine(a.Kind, a.EntryId, a.RelatedSeq, a.SessionTime);
        if (_alerts.ContainsKey(key)) return;
        _alerts[key] = a;
        _alertOrder.Add(key);
        _dirty = true;
        if (_alertOrder.Count > MaxAlertsKept)
        {
            _alerts.Remove(_alertOrder[0]);
            _alertOrder.RemoveAt(0);
        }
    }

    private void OnCursor(object? sender, EventArgs e)
    {
        var marked = MarkPinned(Items, _axis?.PinnedTime ?? double.NaN);
        if (marked.SequenceEqual(Items)) return;
        Items = marked;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>A click on a line (10 §3): selects its team (when it has one) and pins the time cursor at its moment.</summary>
    public void GoToEvent(EventItem item)
    {
        if (item.EntryId >= 0) _selection.Select(item.EntryId);
        if (_axis != null && double.IsFinite(item.SessionTime))
        {
            _axis.ClearPinned();
            _axis.TogglePinned(item.SessionTime);
        }
    }

    public void Rebuild()
    {
        var f = _frame;
        _builtHistory = f.HistoryVersion;
        _builtStrategy = f.StrategyVersion;
        _builtAt = _clock();
        _dirty = false;
        RebuildCount++;
        var h = f.History;
        if (h == null)
        {
            Items = ImmutableArray<EventItem>.Empty;
            EmptyText = "Событий ещё нет: история гонки не началась";
            Changed?.Invoke(this, EventArgs.Empty);
            return;
        }
        double start = StintTimelineViewModel.RaceStartOf(h);
        var list = new List<EventItem>(MaxItems + 8);

        if (Filter != EventFilter.Alerts)
        {
            var log = h.EventLog;
            for (int i = log.Count - 1; i >= 0 && list.Count < MaxItems; i--)
            {
                var item = Describe(h, log[i], start);
                if (item != null && Passes(item, Filter)) list.Add(item);
            }
        }
        for (int i = _alertOrder.Count - 1; i >= 0; i--)
        {
            var a = _alerts[_alertOrder[i]];
            var item = DescribeAlert(h, a, start);
            if (Passes(item, Filter)) list.Add(item);
        }
        list.Sort((a, b) =>
        {
            int c = b.SessionTime.CompareTo(a.SessionTime);
            return c != 0 ? c : b.Seq.CompareTo(a.Seq);
        });
        var folded = Fold(list);
        if (folded.Count > MaxItems) folded.RemoveRange(MaxItems, folded.Count - MaxItems);
        Items = MarkPinned([.. folded], _axis?.PinnedTime ?? double.NaN);
        EmptyText = Filter switch
        {
            EventFilter.Alerts => "Алертов нет",
            EventFilter.Marks => "Отметок ✎ нет",
            _ => "Событий нет",
        };
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public static bool Passes(EventItem item, EventFilter filter) => filter switch
    {
        EventFilter.All => true,
        EventFilter.Alerts => item.IsAlert,
        EventFilter.Pits => item.Category == EventCategory.Pits,
        EventFilter.Drivers => item.Category == EventCategory.Drivers,
        EventFilter.Flags => item.Category == EventCategory.Flags,
        EventFilter.Data => item.Category == EventCategory.Data,
        EventFilter.Marks => item.Category == EventCategory.Marks,
        _ => true,
    };

    /// <summary>Identical consecutive lines (same tag, text and team) fold into one «×N» (newest kept).</summary>
    public static List<EventItem> Fold(List<EventItem> items)
    {
        var result = new List<EventItem>(items.Count);
        foreach (var it in items)
        {
            if (result.Count > 0 && result[^1] is { } last && last.Tag == it.Tag && last.Text == it.Text && last.EntryId == it.EntryId
                && last.IsAlert == it.IsAlert)
            {
                result[^1] = last with { Repeat = last.Repeat + it.Repeat };
                continue;
            }
            result.Add(it);
        }
        return result;
    }

    /// <summary>The newest line at or before the pinned time is marked (10 §6.2: S-10 sees the pinned cursor).</summary>
    public static ImmutableArray<EventItem> MarkPinned(ImmutableArray<EventItem> items, double pinned)
    {
        int at = -1;
        if (double.IsFinite(pinned))
            for (int i = 0; i < items.Length; i++)
                if (items[i].SessionTime <= pinned) { at = i; break; }
        bool changed = false;
        var b = ImmutableArray.CreateBuilder<EventItem>(items.Length);
        for (int i = 0; i < items.Length; i++)
        {
            bool want = i == at;
            if (items[i].IsAtPinned != want) changed = true;
            b.Add(items[i].IsAtPinned == want ? items[i] : items[i] with { IsAtPinned = want });
        }
        return changed ? b.MoveToImmutable() : items;
    }

    private static string Clock(double t, double start) =>
        double.IsFinite(start) && double.IsFinite(t) ? StrategyText.RaceClock(t - start) : StrategyText.Dash;

    /// <summary>A history event as a line; null for events the feed does not show.</summary>
    public static EventItem? Describe(RaceHistoryState h, EventLogEntry e, double start)
    {
        string car = StrategyText.Car(h, e.EntryId);
        string time = Clock(e.SessionTime, start);
        string key = "e" + e.Seq.ToString(Inv);
        var entry = h.EntryAt(e.EntryId);
        PitVisit? visit = entry != null && e.VisitNumber > 0 ? entry.Visits.FirstOrDefault(v => v.VisitNumber == e.VisitNumber) : null;
        switch (e.Kind)
        {
            case RaceEventKind.PitEntered:
                return new(key, e.SessionTime, time, "ПИТ", car + " въехал на пит-лейн · визит " + e.VisitNumber.ToString(Inv), e.EntryId, EventCategory.Pits, false, Seq: e.Seq);
            case RaceEventKind.PitExited:
            {
                string stall = visit != null && double.IsFinite(visit.StationarySeconds) ? " · стоянка " + StrategyText.Seconds(visit.StationarySeconds) + " с" : "";
                string lane = visit != null && double.IsFinite(visit.LaneSeconds) ? " · пит-лейн " + StrategyText.Seconds(visit.LaneSeconds) + " с" : "";
                return new(key, e.SessionTime, time, "ВЫЕЗД", car + " выехал · визит " + e.VisitNumber.ToString(Inv) + stall + lane, e.EntryId, EventCategory.Pits, false, Seq: e.Seq);
            }
            case RaceEventKind.DriverChanged:
            {
                var spell = entry?.DriverSpells.LastOrDefault(s => s.StartTime <= e.SessionTime + 0.001);
                string who = spell != null && spell.DriverId >= 0 && spell.DriverId < h.Drivers.Length && h.Drivers[spell.DriverId] is { } d
                    && !string.IsNullOrWhiteSpace(d.Identity.DisplayName) ? " → " + d.Identity.DisplayName.Trim() : "";
                return new(key, e.SessionTime, time, "ПИЛОТ", car + ": смена пилота" + who, e.EntryId, EventCategory.Drivers, false, Seq: e.Seq);
            }
            case RaceEventKind.EntryIdentityChanged:
                return new(key, e.SessionTime, time, "ПИЛОТ", car + ": данные команды изменились", e.EntryId, EventCategory.Drivers, false, Seq: e.Seq);
            case RaceEventKind.RaceFlagChanged:
            {
                var phase = h.FlagPeriods.LastOrDefault(p => p.Start <= e.SessionTime + 0.001);
                string text = "Флаг: " + StrategyText.Phase(phase.Phase);
                return new(key, e.SessionTime, time, "ФЛАГ", text, -1, EventCategory.Flags, false, Seq: e.Seq);
            }
            case RaceEventKind.RaceSessionStarted:
                return new(key, e.SessionTime, time, "ФЛАГ", "Сессия началась", -1, EventCategory.Flags, false, Seq: e.Seq);
            case RaceEventKind.RaceSessionEnded:
                return new(key, e.SessionTime, time, "ФЛАГ", "Сессия завершена", -1, EventCategory.Flags, false, Seq: e.Seq);
            case RaceEventKind.TelemetryGapDetected:
            {
                GapPeriod? gap = null;
                foreach (var g in h.Gaps)
                    if (g.Seq == e.Seq) { gap = g; break; }
                if (gap is { Reason: GapReason.LateJoin })
                    return new(key, e.SessionTime, time, "ДАННЫЕ", "История начата после старта (поздний вход) — счётчики с «≥»", -1, EventCategory.Data, false, IsPause: true, Seq: e.Seq);
                string d = gap is { } gp && double.IsFinite(gp.To) && double.IsFinite(gp.From) ? StrategyText.Duration(Math.Max(0, gp.To - gp.From)) : "?";
                string why = gap is { } gr ? " · " + RaceOverviewViewModel.GapReasonText(gr.Reason) : "";
                return new(key, e.SessionTime, time, "⏸", "Разрыв истории " + d + why + " — значения через разрыв с «≥»", -1, EventCategory.Data, false, IsPause: true, Seq: e.Seq);
            }
            case RaceEventKind.OwnEntryAssigned:
                return new(key, e.SessionTime, time, "ДАННЫЕ", "Наша команда: " + StrategyText.Team(entry?.Identity), e.EntryId, EventCategory.Data, false, Seq: e.Seq);
            case RaceEventKind.ManualObservationAdded:
            case RaceEventKind.ManualObservationCorrected:
            case RaceEventKind.ManualObservationRetracted:
            case RaceEventKind.ManualObservationReinstated:
            {
                string marks = h.Observations.TryGetValue(e.ObservationId, out var o) ? VisitEditorViewModel.Describe(o.Marks) : "";
                string verb = e.Kind switch
                {
                    RaceEventKind.ManualObservationCorrected => "правка",
                    RaceEventKind.ManualObservationRetracted => "отменена",
                    RaceEventKind.ManualObservationReinstated => "восстановлена",
                    _ => "",
                };
                string text = car + " визит " + e.VisitNumber.ToString(Inv) + ": " + (verb.Length > 0 ? verb + " · " : "") + marks;
                return new(key, e.SessionTime, time, "✎", text, e.EntryId, EventCategory.Marks, false, Seq: e.Seq);
            }
            default:
                return null;
        }
    }

    /// <summary>An alert as a line with its reason (04 §7.4); its time is the time of the linked event when known.</summary>
    public static EventItem DescribeAlert(RaceHistoryState h, in StrategyAlert a, double start)
    {
        double t = StrategySummaryViewModel.TimeOf(h, a.RelatedSeq, a.SessionTime);
        var category = a.Kind switch
        {
            AlertKind.RivalPitEntry or AlertKind.StationaryLonger or AlertKind.StationaryShorter => EventCategory.Pits,
            AlertKind.DataStale or AlertKind.DataLost or AlertKind.HistoryGap or AlertKind.ChannelOverflow
                or AlertKind.HistoryStopped or AlertKind.RecordingMemoryOnly => EventCategory.Data,
            _ => EventCategory.Other,
        };
        string key = "a" + a.DedupKey.ToString(Inv) + "-" + a.RelatedSeq.ToString(Inv);
        return new(key, t, Clock(t, start), StrategyText.AlertTag(a.Kind), StrategyText.AlertText(in a, h), a.EntryId, category, true,
            a.Severity, Seq: a.RelatedSeq);
    }
}
