using System.Collections.Immutable;
using System.Globalization;
using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Windows.RaceControl.Controls.Charts;
using ApexHUD.Windows.RaceControl.Views.PitWall;
using ApexHUD.Windows.RaceControl.Views.Stints;
using ApexHUD.Windows.RaceControl.Views.Strategy;

namespace ApexHUD.Windows.RaceControl.Views.Teams;

/// <summary>Tabs of the team card (10 §3).</summary>
public enum TeamCardTab : byte
{
    Overview = 0,
    Stints = 1,
    Visits = 2,
    Drivers = 3,
    Notes = 4,
}

/// <summary>A tile of the team overview: title, value, line under it.</summary>
public sealed record TeamTile(string Title, string Value, string Detail);

/// <summary>A line of a list of the card; <see cref="Marked"/> — a manual observation exists (✎, 09 §6.4).</summary>
public sealed record TeamLine(string Text, bool Marked = false, bool Muted = false);

/// <summary>
/// S-05 Teams (04 §4, 10 §3): the card of the selected team, else of ours — the focus of the window
/// (<see cref="ChartSelection.SelectedEntryId"/>, 05 §3.2, DL-041, DL-042). ✕ clears the user's choice, so the card
/// returns to our team; the card never changes «наша команда» or the camera. ★ toggles the watchlist through the
/// history command queue (S). With a pinned time cursor the card shows the stint and the driver at that moment
/// (10 §6.2). Texts only; the strategy numbers come from the frame (MATH-02), nothing is computed here.
/// </summary>
public sealed class TeamCardViewModel
{
    public const int RecentVisits = 4;
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    private readonly ChartSelection _selection;
    private readonly ChartTimeAxis? _axis;
    private readonly IRaceCommandSink? _commands;
    private RaceControlFrame _frame = RaceControlFrame.Empty;
    private long _builtHistory = -1, _builtStrategy = -1, _builtSelection = -1;
    private double _builtPinned = double.NaN;
    private int? _builtOwn;

    public TeamCardViewModel(ChartSelection selection, ChartTimeAxis? axis = null, IRaceCommandSink? commands = null)
    {
        _selection = selection;
        _axis = axis;
        _commands = commands;
        _selection.SelectionChanged += OnSelectionChanged;
        if (_axis != null) _axis.CursorChanged += OnCursorChanged;
    }

    public event EventHandler? Changed;

    public long RenderedSelectionVersion { get; private set; } = -1;

    public TeamCardTab Tab { get; private set; } = TeamCardTab.Overview;

    public int? EntryId { get; private set; }
    public bool IsOwn { get; private set; }
    public bool IsWatched { get; private set; }

    /// <summary>✕ is shown: the card shows a team the user chose (not ours by default).</summary>
    public bool CanClear => _selection.UserSelectedEntryId is not null;

    public string Title { get; private set; } = StrategyText.Dash;
    public string Subtitle { get; private set; } = "";
    public string Positions { get; private set; } = "";
    public string Pinned { get; private set; } = "";
    public ImmutableArray<TeamTile> Tiles { get; private set; } = ImmutableArray<TeamTile>.Empty;
    public ImmutableArray<TeamLine> Visits { get; private set; } = ImmutableArray<TeamLine>.Empty;
    public string Coverage { get; private set; } = "";
    public string LastNote { get; private set; } = "";
    public string DriversLine { get; private set; } = "";

    /// <summary>Lines of the active tab other than «Обзор».</summary>
    public ImmutableArray<TeamLine> TabLines { get; private set; } = ImmutableArray<TeamLine>.Empty;

    public void Detach()
    {
        _selection.SelectionChanged -= OnSelectionChanged;
        if (_axis != null) _axis.CursorChanged -= OnCursorChanged;
    }

    private void OnSelectionChanged(object? sender, EventArgs e) => Rebuild();

    private void OnCursorChanged(object? sender, EventArgs e)
    {
        double p = _axis?.PinnedTime ?? double.NaN;
        if (p.Equals(_builtPinned)) return;
        Rebuild();
    }

    public void SelectTab(TeamCardTab tab)
    {
        if (tab == Tab) return;
        Tab = tab;
        Rebuild();
    }

    /// <summary>✕: back to our team (the user's choice is cleared, «наша команда» is not touched).</summary>
    public void ClearSelection() => _selection.Select(null);

    /// <summary>★: adds or removes the team from the watchlist (a history command, never anything to iRacing).</summary>
    public bool ToggleWatch()
    {
        if (EntryId is not { } id || _commands == null) return false;
        return _commands.TryEnqueue(new SetWatch(id, !IsWatched));
    }

    public void ApplyFrame(RaceControlFrame? frame)
    {
        _frame = frame ?? RaceControlFrame.Empty;
        if (_frame.HistoryVersion == _builtHistory && _frame.StrategyVersion == _builtStrategy
            && StrategySummaryViewModel.OwnOf(_frame) == _builtOwn && _selection.Version == _builtSelection) return;
        Rebuild();
    }

    public void Rebuild()
    {
        var f = _frame;
        _builtHistory = f.HistoryVersion;
        _builtStrategy = f.StrategyVersion;
        _builtOwn = StrategySummaryViewModel.OwnOf(f);
        _builtSelection = _selection.Version;
        _builtPinned = _axis?.PinnedTime ?? double.NaN;

        var h = f.History;
        int? id = _selection.SelectedEntryId ?? _builtOwn;
        EntryId = id;
        var e = id is { } i ? h?.EntryAt(i) : null;
        RowModel? row = null;
        if (id is { } rid && !f.Rows.IsDefault)
            foreach (var r in f.Rows)
                if (r.EntryId == rid) { row = r; break; }
        var strategy = id is { } sid ? f.Strategy?.EntryAt(sid) : null;
        IsOwn = id is not null && id == _builtOwn;
        IsWatched = row?.IsWatched ?? (id is { } w && h?.Watchlist.Contains(w) == true);

        if (e == null)
        {
            Title = id is null ? "Команда не выбрана" : StrategyText.Car(h, id.Value);
            Subtitle = id is null ? "Выберите строку в таблице или выберите свою команду." : "нет данных о команде";
            Positions = "";
            Pinned = "";
            Tiles = ImmutableArray<TeamTile>.Empty;
            Visits = ImmutableArray<TeamLine>.Empty;
            Coverage = LastNote = DriversLine = "";
            TabLines = ImmutableArray<TeamLine>.Empty;
            Finish();
            return;
        }

        var ident = e.Identity;
        Title = StrategyText.Team(ident) + (IsOwn ? " · мы" : "");
        Subtitle = Join(" · ", ident.ClassName, ident.CarName);
        string track = row != null && row.ClassPosition.IsKnown ? "на трассе P" + StrategyText.Int(row.ClassPosition.Value) : "на трассе " + StrategyText.Dash;
        var net = strategy?.NetPosition ?? row?.NetPosition ?? RangeCell.Unknown;
        Positions = track + " · Net " + StrategyText.NetFull(net);
        Pinned = PinnedText(h!, e, _builtPinned);
        Tiles = BuildTiles(e, row, strategy);
        Visits = BuildVisits(h!, e, RecentVisits);
        Coverage = CoverageText(row, e);
        LastNote = LastNoteText(h!, e);
        DriversLine = DriversText(h!, e);
        TabLines = Tab switch
        {
            TeamCardTab.Stints => StintLines(h!, e),
            TeamCardTab.Visits => BuildVisits(h!, e, int.MaxValue),
            TeamCardTab.Drivers => DriverLines(h!, e),
            TeamCardTab.Notes => NoteLines(h!, e),
            _ => ImmutableArray<TeamLine>.Empty,
        };
        Finish();
    }

    private void Finish()
    {
        RenderedSelectionVersion = _selection.Version;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private static string Join(string sep, params string[] parts) =>
        string.Join(sep, parts.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p.Trim()));

    // ---------------------------------------------------------------- overview

    public static ImmutableArray<TeamTile> BuildTiles(EntryHistory e, RowModel? row, EntryStrategy? s)
    {
        // Stint: current laps and the median of the completed ones
        string stint = row != null && row.StintLaps.IsKnown
            ? ((row.StintLaps.Flags & ValueFlags.AtLeast) != 0 ? "≥ " : "") + StrategyText.Int(row.StintLaps.Value) + " кр"
            : StrategyText.Dash;
        var full = e.Stints.Where(st => st.EndVisit > 0 && st.Laps > 0).Select(st => (double)st.Laps).OrderBy(x => x).ToList();
        string median = full.Count > 0 ? "медиана " + StrategyText.Int(Median(full)) + " кр · n " + full.Count.ToString(Inv) : "медианы ещё нет";

        int visits = e.Visits.Count;
        string lastVisit = visits > 0 && e.Visits[^1].EntryLap >= 0 ? "последний на кр " + e.Visits[^1].EntryLap.ToString(Inv) : "визитов не было";

        var stalls = e.Visits.Where(v => double.IsFinite(v.StationarySeconds) && v.StationarySeconds > 0).ToList();
        string stall = s != null && s.TypicalStationary.IsKnown ? StrategyText.Seconds(s.TypicalStationary.Value) + " с"
            : row != null && row.TypicalStationary.IsKnown ? StrategyText.Seconds(row.TypicalStationary.Value) + " с"
            : StrategyText.Dash;

        string pace = s != null && double.IsFinite(s.Pace.Center) ? LapTime(s.Pace.Center)
            : row != null && row.CleanPace.IsKnown ? LapTime(row.CleanPace.Value) : StrategyText.Dash;
        string spread = s != null && double.IsFinite(s.Pace.Sigma)
            ? "± " + s.Pace.Sigma.ToString("0.00", Inv) + " · " + s.Pace.CleanLaps.ToString(Inv) + " чист. кр"
            : "мало чистых кругов";

        return
        [
            new("Стинт", stint, median),
            new("Визиты", visits.ToString(Inv), lastVisit),
            new("Стоянка ○", stall, "n " + stalls.Count.ToString(Inv)),
            new("Чист. темп", pace, spread),
        ];
    }

    public static double Median(IReadOnlyList<double> sorted) =>
        sorted.Count == 0 ? double.NaN : sorted.Count % 2 == 1 ? sorted[sorted.Count / 2] : (sorted[sorted.Count / 2 - 1] + sorted[sorted.Count / 2]) / 2;

    /// <summary>Lap time «1:42.35».</summary>
    public static string LapTime(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds <= 0) return StrategyText.Dash;
        int m = (int)(seconds / 60);
        double s = seconds - m * 60;
        return m > 0 ? m.ToString(Inv) + ":" + s.ToString("00.00", Inv) : s.ToString("0.00", Inv);
    }

    /// <summary>
    /// Q4 (10 §2.2): the last visits with their marks, newest first — «В7 · кр 54 · стоянка 31.2 с · ✎ 4 шины», or
    /// «ждёт ✎» for a visit nobody marked.
    /// </summary>
    public static ImmutableArray<TeamLine> BuildVisits(RaceHistoryState h, EntryHistory e, int max)
    {
        if (e.Visits.Count == 0) return [new TeamLine("Визитов ещё не было", Muted: true)];
        var list = ImmutableArray.CreateBuilder<TeamLine>(Math.Min(max, e.Visits.Count));
        for (int i = e.Visits.Count - 1; i >= 0 && list.Count < max; i--)
        {
            var v = e.Visits[i];
            string lap = v.EntryLap >= 0 ? " · кр " + v.EntryLap.ToString(Inv) : "";
            string stall = double.IsFinite(v.StationarySeconds) ? " · стоянка " + StrategyText.Seconds(v.StationarySeconds) + " с"
                : v.End == VisitEnd.Open ? " · в пит-лейне" : "";
            var marks = MarksOf(h, v);
            string text = "В" + v.VisitNumber.ToString(Inv) + lap + stall + " · " + (marks ?? "ждёт ✎");
            list.Add(new TeamLine(text, Marked: marks != null));
        }
        return list.ToImmutable();
    }

    /// <summary>Marks of the latest live observation of a visit in words (PW, 04 §6.1), «✎ 4 шины»; null when none.</summary>
    public static string? MarksOf(RaceHistoryState h, PitVisit v)
    {
        for (int i = v.ObservationIds.Count - 1; i >= 0; i--)
            if (h.Observations.TryGetValue(v.ObservationIds[i], out var o) && !o.Retracted)
                return "✎ " + VisitEditorViewModel.Describe(o.Marks);
        return null;
    }

    public static string CoverageText(RowModel? row, EntryHistory e)
    {
        string marks = row is { } r && r.Observations.Total > 0
            ? "Отметки: " + r.Observations.Marked.ToString(Inv) + " из " + r.Observations.Total.ToString(Inv)
              + (r.Observations.Partial > 0 ? " · частично " + r.Observations.Partial.ToString(Inv) : "")
            : "Отметок нет";
        string history = (e.Coverage.Flags & CoverageFlags.PartialStart) != 0 ? " · история с середины гонки" : "";
        if (e.Coverage.GapCount > 0)
            history += " · " + e.Coverage.GapCount.ToString(Inv) + " " + StrategyText.Plural(e.Coverage.GapCount, "разрыв", "разрыва", "разрывов");
        return marks + history;
    }

    public static string LastNoteText(RaceHistoryState h, EntryHistory e)
    {
        ManualObservation? last = null;
        foreach (var o in h.Observations.Values)
            if (o.EntryId == e.EntryId && !o.Retracted && !string.IsNullOrWhiteSpace(o.Note)
                && (last == null || o.CreatedSessionTime > last.CreatedSessionTime)) last = o;
        return last == null ? "" : "✎ В" + last.VisitNumber.ToString(Inv) + ": " + last.Note!.Trim();
    }

    private static string DriverName(RaceHistoryState h, int driverId)
    {
        if (driverId >= 0 && driverId < h.Drivers.Length && h.Drivers[driverId] is { } d)
            return string.IsNullOrWhiteSpace(d.Identity.DisplayName) ? "пилот " + driverId.ToString(Inv) : d.Identity.DisplayName.Trim();
        return "пилот ?";
    }

    public static string DriversText(RaceHistoryState h, EntryHistory e)
    {
        var ids = e.DriverSpells.Select(s => s.DriverId).Where(id => id >= 0).Distinct().ToList();
        if (e.CurrentDriverId >= 0 && !ids.Contains(e.CurrentDriverId)) ids.Add(e.CurrentDriverId);
        if (ids.Count == 0) return "Пилоты: " + StrategyText.Dash;
        return "Пилоты: " + string.Join(", ", ids.Select(id => DriverName(h, id) + (id == e.CurrentDriverId ? " (за рулём)" : "")));
    }

    /// <summary>With a pinned time (10 §6.2): «В 1:23:45 · стинт 3 · пилот X».</summary>
    public static string PinnedText(RaceHistoryState h, EntryHistory e, double pinned)
    {
        if (!double.IsFinite(pinned)) return "";
        double start = StintTimelineViewModel.RaceStartOf(h);
        string at = double.IsFinite(start) ? StrategyText.RaceClock(pinned - start) : StrategyText.Dash;
        StintRecord? stint = null;
        foreach (var s in e.Stints)
            if (s.StartTime <= pinned && (double.IsNaN(s.EndTime) || s.EndTime >= pinned)) { stint = s; break; }
        PitVisit? visit = e.Visits.FirstOrDefault(v => v.EntryTime <= pinned && (double.IsNaN(v.ExitTime) || v.ExitTime >= pinned));
        DriverSpell? spell = e.DriverSpells.LastOrDefault(s => s.StartTime <= pinned && (double.IsNaN(s.EndTime) || s.EndTime >= pinned));
        string what = visit != null ? "на питах · визит " + visit.VisitNumber.ToString(Inv)
            : stint != null ? "стинт " + stint.StintNumber.ToString(Inv)
            : "нет истории на этот момент";
        string driver = spell != null ? " · " + DriverName(h, spell.DriverId) : "";
        return "В " + at + " · " + what + driver;
    }

    // ---------------------------------------------------------------- other tabs

    public static ImmutableArray<TeamLine> StintLines(RaceHistoryState h, EntryHistory e)
    {
        if (e.Stints.Count == 0) return [new TeamLine("Стинтов ещё нет", Muted: true)];
        var list = ImmutableArray.CreateBuilder<TeamLine>(e.Stints.Count);
        for (int i = e.Stints.Count - 1; i >= 0; i--)
        {
            var s = e.Stints[i];
            string laps = s.EndLap >= 0 ? "кр " + s.StartLap.ToString(Inv) + "–" + s.EndLap.ToString(Inv) : "кр " + s.StartLap.ToString(Inv) + "– · идёт";
            string drivers = s.DriverIds.Count > 0 ? " · " + string.Join(", ", s.DriverIds.Select(d => DriverName(h, d))) : "";
            list.Add(new TeamLine("Стинт " + s.StintNumber.ToString(Inv) + " · " + laps + " · " + s.Laps.ToString(Inv) + " кр" + drivers));
        }
        return list.ToImmutable();
    }

    public static ImmutableArray<TeamLine> DriverLines(RaceHistoryState h, EntryHistory e)
    {
        var by = new Dictionary<int, (double Seconds, int Spells)>();
        foreach (var s in e.DriverSpells)
        {
            if (s.DriverId < 0) continue;
            double end = double.IsFinite(s.EndTime) ? s.EndTime : h.LastSessionTime;
            double d = double.IsFinite(end) && double.IsFinite(s.StartTime) ? Math.Max(0, end - s.StartTime) : 0;
            by[s.DriverId] = by.TryGetValue(s.DriverId, out var a) ? (a.Seconds + d, a.Spells + 1) : (d, 1);
        }
        if (by.Count == 0) return [new TeamLine("Смен пилотов ещё не видели", Muted: true)];
        return [.. by.Select(kv => new TeamLine(DriverName(h, kv.Key) + " · " + StrategyText.Duration(kv.Value.Seconds) + " за рулём · "
                                                + kv.Value.Spells.ToString(Inv) + " " + StrategyText.Plural(kv.Value.Spells, "смена", "смены", "смен")
                                                + (kv.Key == e.CurrentDriverId ? " · сейчас" : "")))];
    }

    public static ImmutableArray<TeamLine> NoteLines(RaceHistoryState h, EntryHistory e)
    {
        var notes = h.Observations.Values.Where(o => o.EntryId == e.EntryId && !o.Retracted)
            .OrderByDescending(o => o.CreatedSessionTime).ToList();
        if (notes.Count == 0) return [new TeamLine("Отметок и заметок нет", Muted: true)];
        return [.. notes.Select(o => new TeamLine("В" + o.VisitNumber.ToString(Inv) + " · " + VisitEditorViewModel.Describe(o.Marks)
                                                  + (string.IsNullOrWhiteSpace(o.Note) ? "" : " · «" + o.Note!.Trim() + "»"), Marked: true))];
    }
}
