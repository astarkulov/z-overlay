using System.Collections.Immutable;
using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.RaceControl.Strategy;
using ApexHUD.Core.Telemetry;
using ApexHUD.Windows.RaceControl.Controls.Charts;
using ApexHUD.Windows.RaceControl.Views.Stints;

namespace ApexHUD.Windows.RaceControl.Views.Strategy;

/// <summary>Role of a row of the Net table of S-03 (10 §3): leader, us, a neighbour of ours, the selected team.</summary>
[Flags]
public enum NetRowRole : byte
{
    None = 0,
    Leader = 1,
    Own = 2,
    Neighbour = 4,
    Selected = 8,
}

/// <summary>One row of the Net table of S-03: texts only, formatted by <see cref="StrategyText"/>.</summary>
public sealed record NetTableRow(int EntryId, NetRowRole Role, string Net, string Team, string Track, string Stops, string Window, string Gap);

/// <summary>A tile of our plan (S-03): a value and the line under it (what limits it, where it comes from).</summary>
public sealed record PlanTile(string Title, string Value, string Detail, PlanTone Tone = PlanTone.Neutral);

/// <summary>Colour meaning of a tile value (09 §2.4): neutral, good (no action), action needed, unknown.</summary>
public enum PlanTone : byte
{
    Neutral = 0,
    Good = 1,
    Action = 2,
    Unknown = 3,
}

/// <summary>What the fuel tile knows of the needed saving of 07 §5.1 (DL-046): see <see cref="StrategySummaryViewModel.CurrentFuelSave"/>.</summary>
public enum FuelSaveState : byte
{
    /// <summary>No FuelSaveNeeded alert for the stint being driven.</summary>
    None = 0,
    /// <summary>The alert of this stint, its target still ahead: s = <see cref="StrategyAlert.Value"/>.</summary>
    Current = 1,
    /// <summary>An alert of this stint that no longer matches the plan: s is unknown.</summary>
    Outdated = 2,
}

/// <summary>The state of the needed saving and the alert it comes from (default when none).</summary>
public readonly record struct FuelSaveFocus(FuelSaveState State, StrategyAlert Alert)
{
    public static FuelSaveFocus None => default;
}

/// <summary>One «почему изменилось» line (07 §10): time, text, sign of the shift (+ good for us).</summary>
public sealed record ChangeLine(string Time, string Text, string Shift, int Sign);

/// <summary>
/// S-03 Strategy, base (04 §4, 10 §3): «Лидер с учётом питов · оценка» (Q1), the Net table with «Окно ≈» (Q1, Q3), the
/// tiles of our plan — stops (Q2), next pit, fuel (Q6) — and «Почему изменилось» (Q8). Only formats
/// <see cref="StrategySnapshot"/> of the frame (05 §8): the strategy is computed by MATH-02 at most once a second, never
/// here and never per frame (04 §3 p.8). The focus of the panel is <see cref="ChartSelection.SelectedEntryId"/> — the
/// user's team, else ours (05 §3.2, DL-041, DL-042).
/// </summary>
public sealed class StrategySummaryViewModel
{
    public const int NetTableRows = 5;
    public const int MaxChanges = 3;

    private readonly ChartSelection _selection;
    private RaceControlFrame _frame = RaceControlFrame.Empty;
    private long _builtStrategy = -1, _builtHistory = -1, _builtSelection = -1;
    private int? _builtOwn;
    private long _changesFromStrategy = -1;
    private readonly List<ChangeLine> _changes = new(MaxChanges);

    public StrategySummaryViewModel(ChartSelection selection)
    {
        _selection = selection;
        _selection.SelectionChanged += OnSelectionChanged;
    }

    /// <summary>Texts changed; the view copies them into its elements in the same call (selection sync, UX-05).</summary>
    public event EventHandler? Changed;

    /// <summary><see cref="ChartSelection.Version"/> the texts were built for (AC-UX-08: every panel shows the same version).</summary>
    public long RenderedSelectionVersion { get; private set; } = -1;

    public int? FocusEntryId { get; private set; }

    public string HeaderText { get; private set; } = "";
    public bool IsStale { get; private set; }

    public string LeaderTeam { get; private set; } = StrategyText.Dash;
    public string LeaderNet { get; private set; } = "";
    public string LeaderExplanation { get; private set; } = "";

    public ImmutableArray<NetTableRow> NetRows { get; private set; } = ImmutableArray<NetTableRow>.Empty;

    public PlanTile Stops { get; private set; } = new("Наши остановки", StrategyText.Dash, "");
    public PlanTile NextPit { get; private set; } = new("Следующий пит", StrategyText.Dash, "");
    public PlanTile Fuel { get; private set; } = new("Топливо", StrategyText.Dash, "");

    public IReadOnlyList<ChangeLine> Changes => _changes;

    public void Detach() => _selection.SelectionChanged -= OnSelectionChanged;

    private void OnSelectionChanged(object? sender, EventArgs e) => Rebuild();

    /// <summary>A frame (≤ 4 Hz): rebuilds the texts when the strategy, the history or the focus changed; else only the header age.</summary>
    public void ApplyFrame(RaceControlFrame? frame)
    {
        _frame = frame ?? RaceControlFrame.Empty;
        int? own = OwnOf(_frame);
        if (_frame.StrategyVersion != _builtStrategy || _frame.HistoryVersion != _builtHistory || own != _builtOwn
            || _selection.Version != _builtSelection)
        {
            Rebuild();
            return;
        }
        string header = Header(_frame);
        if (header == HeaderText) return;
        HeaderText = header;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public static int? OwnOf(RaceControlFrame frame) => frame.Summary.OwnEntryId ?? frame.History?.OwnEntryId;

    public void Rebuild()
    {
        var f = _frame;
        _builtStrategy = f.StrategyVersion;
        _builtHistory = f.HistoryVersion;
        _builtOwn = OwnOf(f);
        _builtSelection = _selection.Version;

        var s = f.Strategy;
        var h = f.History;
        int? own = _builtOwn;
        int? focus = _selection.SelectedEntryId ?? own;
        FocusEntryId = focus;
        IsStale = s?.IsStale ?? false;
        HeaderText = Header(f);

        var rows = new Dictionary<int, RowModel>(f.Rows.IsDefault ? 0 : f.Rows.Length);
        if (!f.Rows.IsDefault)
            foreach (var r in f.Rows) rows[r.EntryId] = r;

        int classId = own is { } o && rows.TryGetValue(o, out var ownRow) ? ownRow.ClassId
            : focus is { } fc && rows.TryGetValue(fc, out var focusRow) ? focusRow.ClassId
            : f.Summary.OwnClassId;
        var order = NetOrder(s, rows, classId);

        BuildLeader(order, s, h);
        NetRows = BuildTable(order, s, h, rows, own, _selection.SelectedEntryId is { } sel && sel != own ? sel : null);
        var ownStrategy = own is { } oid ? s?.EntryAt(oid) : null;
        RowModel? ownModel = own is { } oo && rows.TryGetValue(oo, out var om) ? om : null;
        Stops = StopsTile(ownStrategy, f.Live, own != null, s != null);
        NextPit = NextPitTile(ownStrategy, f.Live, own != null, s != null);
        var save = own is { } so && f.Live != null ? CurrentFuelSave(s, h, so, f.Live.OwnFuel, ownModel) : FuelSaveFocus.None;
        Fuel = FuelTile(f.Live, own != null, s != null, save);
        UpdateChanges(s, h);

        RenderedSelectionVersion = _selection.Version;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    // ---------------------------------------------------------------- header (10 §3: «пересчёт 3 с назад · событие «пит #63»»)

    private static string Header(RaceControlFrame f)
    {
        var s = f.Strategy;
        if (s == null) return "стратегия ещё не посчитана";
        double age = f.SessionTime - s.SessionTime;
        string when = double.IsFinite(age) ? "пересчёт " + StrategyText.Duration(Math.Max(0, age)) + " назад" : "пересчёт ?";
        string evt = LastEvent(f.History, s.SessionTime);
        string text = evt.Length > 0 ? when + " · событие «" + evt + "»" : when;
        return s.IsStale ? "⚠ расчёт не обновился · " + text : text;
    }

    /// <summary>The last notable event at or before the computation (pit, driver, flag, mark), as «пит #63».</summary>
    public static string LastEvent(RaceHistoryState? h, double at)
    {
        if (h == null) return "";
        var log = h.EventLog;
        for (int i = log.Count - 1; i >= 0 && i >= log.Count - 400; i--)
        {
            var e = log[i];
            if (double.IsFinite(at) && e.SessionTime > at) continue;
            string car = StrategyText.Car(h, e.EntryId);
            switch (e.Kind)
            {
                case RaceEventKind.PitEntered:
                case RaceEventKind.PitExited:
                case RaceEventKind.PitVisitCompleted:
                    return "пит " + car;
                case RaceEventKind.DriverChanged:
                    return "пилот " + car;
                case RaceEventKind.RaceFlagChanged:
                    return "флаг";
                case RaceEventKind.ManualObservationAdded:
                case RaceEventKind.ManualObservationCorrected:
                case RaceEventKind.ManualObservationRetracted:
                case RaceEventKind.ManualObservationReinstated:
                    return "отметка ✎ " + car;
                case RaceEventKind.TelemetryGapDetected:
                    return "разрыв данных";
            }
        }
        return "";
    }

    // ---------------------------------------------------------------- Net order, leader, table (Q1, Q3)

    /// <summary>Entries of a class with a known net position, best first (07 §7). Without a class: all entries.</summary>
    public static List<EntryStrategy> NetOrder(StrategySnapshot? s, IReadOnlyDictionary<int, RowModel> rows, int classId)
    {
        var list = new List<EntryStrategy>();
        if (s == null) return list;
        foreach (var e in s.Entries)
        {
            if (e == null || !e.NetPosition.IsKnown) continue;
            if (classId >= 0 && (!rows.TryGetValue(e.EntryId, out var r) || r.ClassId != classId)) continue;
            list.Add(e);
        }
        list.Sort((a, b) =>
        {
            int c = a.NetPosition.Mid.CompareTo(b.NetPosition.Mid);
            if (c != 0) return c;
            double ga = a.NetGap.IsKnown ? a.NetGap.Mid : double.MaxValue, gb = b.NetGap.IsKnown ? b.NetGap.Mid : double.MaxValue;
            c = ga.CompareTo(gb);
            return c != 0 ? c : a.EntryId.CompareTo(b.EntryId);
        });
        return list;
    }

    private void BuildLeader(List<EntryStrategy> order, StrategySnapshot? s, RaceHistoryState? h)
    {
        if (s == null)
        {
            LeaderTeam = StrategyText.Dash;
            LeaderNet = "";
            LeaderExplanation = "Стратегия считается по событиям, не чаще раза в секунду — первый расчёт ещё не готов.";
            return;
        }
        if (order.Count == 0)
        {
            LeaderTeam = StrategyText.NotSeen;
            LeaderNet = "";
            LeaderExplanation = "Мало данных: чистая позиция появится после первых кругов и визитов.";
            return;
        }
        var leader = order[0];
        LeaderTeam = StrategyText.Team(h?.EntryAt(leader.EntryId)?.Identity);
        LeaderNet = "Net " + StrategyText.NetFull(leader.NetPosition);
        string stops = "ост. пит " + StrategyText.Count(leader.StopsRemaining);
        if (order.Count > 1 && order[1].NetGap.IsKnown && leader.NetGap.IsKnown)
        {
            double gap = order[1].NetGap.Mid - leader.NetGap.Mid;
            LeaderExplanation = "Впереди " + StrategyText.Car(h, order[1].EntryId) + " на ≈ " + StrategyText.Seconds(gap) + " с после всех питов · "
                                + stops + " · допущение: обычные стоянки и чистый темп.";
        }
        else
            LeaderExplanation = stops + " · допущение: обычные стоянки и чистый темп.";
    }

    /// <summary>
    /// Five rows (10 §3): the leader, us, one neighbour ahead and one behind, the selected team; when one of them
    /// coincides, the next neighbours fill the table. Rows keep the net order.
    /// </summary>
    public static ImmutableArray<NetTableRow> BuildTable(List<EntryStrategy> order, StrategySnapshot? s, RaceHistoryState? h,
        IReadOnlyDictionary<int, RowModel> rows, int? own, int? selected)
    {
        if (order.Count == 0) return ImmutableArray<NetTableRow>.Empty;
        var pick = new Dictionary<int, NetRowRole>();
        void Add(int index, NetRowRole role)
        {
            if (index < 0 || index >= order.Count) return;
            int id = order[index].EntryId;
            pick[id] = pick.TryGetValue(id, out var r) ? r | role : role;
        }
        int ownAt = own is { } o ? order.FindIndex(e => e.EntryId == o) : -1;
        int selAt = selected is { } sl ? order.FindIndex(e => e.EntryId == sl) : -1;
        Add(0, NetRowRole.Leader);
        if (ownAt >= 0) Add(ownAt, NetRowRole.Own);
        if (selAt >= 0) Add(selAt, NetRowRole.Selected);
        int centre = ownAt >= 0 ? ownAt : selAt >= 0 ? selAt : 0;
        for (int d = 1; pick.Count < NetTableRows && d < order.Count; d++)
        {
            if (pick.Count < NetTableRows) Add(centre - d, NetRowRole.Neighbour);
            if (pick.Count < NetTableRows) Add(centre + d, NetRowRole.Neighbour);
        }

        double reference = ownAt >= 0 && order[ownAt].NetGap.IsKnown ? order[ownAt].NetGap.Mid
            : order[0].NetGap.IsKnown ? order[0].NetGap.Mid : double.NaN;
        var result = ImmutableArray.CreateBuilder<NetTableRow>(pick.Count);
        for (int i = 0; i < order.Count; i++)
        {
            var e = order[i];
            if (!pick.TryGetValue(e.EntryId, out var role)) continue;
            rows.TryGetValue(e.EntryId, out var row);
            string gap = (role & NetRowRole.Own) != 0 ? "мы"
                : e.NetGap.IsKnown && double.IsFinite(reference) ? StrategyText.SignedSeconds(e.NetGap.Mid - reference)
                : StrategyText.Dash;
            result.Add(new NetTableRow(
                e.EntryId, role,
                StrategyText.NetShort(e.NetPosition),
                StrategyText.Team(h?.EntryAt(e.EntryId)?.Identity),
                row != null && row.ClassPosition.IsKnown ? "P" + StrategyText.Int(row.ClassPosition.Value) : StrategyText.Dash,
                StrategyText.Count(e.StopsRemaining),
                StrategyText.Laps(e.PitWindowLaps),
                gap));
        }
        return result.ToImmutable();
    }

    // ---------------------------------------------------------------- tiles of our plan (Q2, Q6)

    public static PlanTile StopsTile(EntryStrategy? own, LiveRaceSample? live, bool hasOwn, bool hasStrategy)
    {
        const string title = "Наши остановки";
        if (!hasOwn) return new(title, StrategyText.Dash, "наша команда не выбрана", PlanTone.Unknown);
        if (own != null && own.StopsRemaining.IsKnown)
        {
            string source = own.StopsRemaining.Origin is ValueOrigin.Computed or ValueOrigin.Measured
                ? "по измеренному расходу"
                : "оценка по стинтам";
            return new(title, StrategyText.Count(own.StopsRemaining), "до финиша · " + source);
        }
        if (live?.OwnFuel is { Available: true, PitStopsRemaining: >= 0 } fuel)
            return new(title, StrategyText.Int(fuel.PitStopsRemaining), "до финиша · по измеренному расходу");
        return new(title, StrategyText.Dash, hasStrategy ? "мало данных о расходе и стинтах" : "стратегия ещё не посчитана", PlanTone.Unknown);
    }

    public static PlanTile NextPitTile(EntryStrategy? own, LiveRaceSample? live, bool hasOwn, bool hasStrategy)
    {
        const string title = "Следующий пит";
        if (!hasOwn) return new(title, StrategyText.Dash, "наша команда не выбрана", PlanTone.Unknown);
        if (own != null && own.StopsRemaining.IsKnown && own.StopsRemaining.Hi == 0)
            return new(title, "без пита", "до финиша хватает");
        if (own != null && own.PitWindowLaps.IsKnown)
        {
            string limit = live?.OwnFuel is { Available: true } fuel && double.IsFinite(fuel.LapsOnFuel)
                ? "топливо: на " + fuel.LapsOnFuel.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " кр"
                : own.StintCapacity.IsKnown ? "стинт ≈ " + StrategyText.Laps(own.StintCapacity) + " кр по прошлым стинтам" : "по прошлым стинтам";
            return new(title, "кр " + StrategyText.Laps(own.PitWindowLaps), limit);
        }
        return new(title, StrategyText.Dash, hasStrategy ? "мало данных о расходе и стинтах" : "стратегия ещё не посчитана", PlanTone.Unknown);
    }

    /// <summary>
    /// Q6 (10 §2.2): «✓ не экономить» or «экономить X л/кр» to the planned stop on lap K or to the finish. X is the
    /// needed saving s of 07 §5.1 (DL-044, DL-046) — the value of the strategy's FuelSaveNeeded alert
    /// (<see cref="CurrentFuelSave"/>), never the phase-2 <c>SaveNeededPerLap</c>: the tile and the alert show one number.
    /// It is an estimate of what is needed, not a promise that it can be achieved. The fuel itself is measured on our car
    /// only (FuelTracker, 01 §3), so a crew member or a spectator sees «—» with the reason (L-05). «✓ не экономить» is
    /// shown only when the alert had a reliable D and was not raised: off pit road, usable fuel data with F_now, last
    /// stint (n_own = 0); otherwise the tile is the neutral «—» without a conclusion (10 §2.2 Q6, DL-065).
    /// </summary>
    public static PlanTile FuelTile(LiveRaceSample? live, bool hasOwn, bool hasStrategy, FuelSaveFocus save)
    {
        const string title = "Топливо";
        if (!hasOwn) return new(title, StrategyText.Dash, "наша команда не выбрана", PlanTone.Unknown);
        if (live == null) return new(title, StrategyText.Dash, "нет данных", PlanTone.Unknown);
        var fuel = live.OwnFuel;
        if (!fuel.Available)
            return new(title, StrategyText.Dash, "расход виден только пилоту за рулём", PlanTone.Unknown);
        if (fuel.Confidence == FuelConfidence.None || !double.IsFinite(fuel.BurnPerLap))
            return new(title, StrategyText.Dash, "мало кругов для расхода", PlanTone.Unknown);
        if (save.State == FuelSaveState.Current)
        {
            var a = save.Alert;
            string to = IsPlannedStopTarget(a)
                ? "до пита на круге " + StrategyText.Int(a.Reference)
                : "до финиша";
            return new(title, "экономить " + StrategyText.LitresPerLap(a.Value) + " л/кр", to + " · оценка", PlanTone.Action);
        }
        // The alert of this stint no longer matches the plan, and the strategy raises it once per episode: unknown, not «✓».
        if (save.State == FuelSaveState.Outdated)
            return new(title, StrategyText.Dash, "план изменился после алерта экономии", PlanTone.Unknown);
        // The saving comes from the strategy only: before its first computation there is no answer to Q6.
        if (!hasStrategy) return new(title, StrategyText.Dash, "стратегия ещё не посчитана", PlanTone.Unknown);
        // «✓ не экономить» only where the alert could have been raised and was not (UI-10M, DL-065; DL-044 unchanged):
        // the needed saving has a reliable D only off pit road, with usable fuel data and F_now
        // (Alerts.FuelSave). Anywhere else the absence of the alert says nothing: neutral «—», no conclusion.
        if (live.CarAt(live.PlayerCarIdx).OnPitRoad)
            return new(title, StrategyText.Dash, "на пит-лейне · расчёт после выезда", PlanTone.Unknown);
        if (!StopsModel.IsUsable(fuel) || !double.IsFinite(fuel.FuelLevelLiters) || fuel.FuelLevelLiters < 0)
            return new(title, StrategyText.Dash, "мало данных для вывода", PlanTone.Unknown);
        if (fuel.PitStopsRemaining == 0)
            return new(title, "✓ не экономить", "до финиша хватает", PlanTone.Good);
        // n_own ≥ 1: D needs the planned stop K_next, which the strategy has only from our own stints, never next to
        // usable fuel data (StopsModel.ForOwnCar), and which the snapshot does not carry: no basis for a «✓»
        return new(title, StrategyText.Dash, "нет данных о плановом пите", PlanTone.Unknown);
    }

    /// <summary>
    /// The needed saving s of 07 §5.1 for the tile (DL-046), read from the snapshot and never recomputed here. The
    /// snapshot carries s only in the FuelSaveNeeded alert, which the strategy raises once per episode (value at that
    /// moment) and keeps in <see cref="StrategySnapshot.Alerts"/>. The newest such alert is:
    /// <list type="bullet">
    /// <item>none — there is no alert, or our car pitted after it (on pit road the alert condition clears, so a saving
    /// needed in the new stint comes as a new alert);</item>
    /// <item>current — it is ours and its target is still ahead: the planned stop lap K (Reference) is not completed
    /// and the target kind matches the stops left (to a stop while n_own ≥ 1, to the finish while n_own = 0);</item>
    /// <item>outdated — otherwise (lap K passed without a pit, the target kind changed, another own entry, unknown
    /// visit time): the episode may still be on without a new alert, so the tile shows «—», not «✓».</item>
    /// </list>
    /// </summary>
    public static FuelSaveFocus CurrentFuelSave(StrategySnapshot? s, RaceHistoryState? h, int own, in OwnFuelSample fuel, RowModel? ownRow)
    {
        if (s == null || s.Alerts.IsDefaultOrEmpty) return FuelSaveFocus.None;
        int at = -1;
        for (int i = s.Alerts.Length - 1; i >= 0; i--)
            if (s.Alerts[i].Kind == AlertKind.FuelSaveNeeded) { at = i; break; }
        if (at < 0) return FuelSaveFocus.None;
        var a = s.Alerts[at];
        if (!double.IsFinite(a.Value) || !(a.Value > 0)) return FuelSaveFocus.None;
        if (!double.IsFinite(a.SessionTime)) return new(FuelSaveState.Outdated, a);
        if (h?.EntryAt(own) is { Visits.Count: > 0 } entry)
        {
            var visit = entry.Visits[^1];
            double t = double.IsFinite(visit.EntryTime) ? visit.EntryTime : visit.ExitTime;
            if (!double.IsFinite(t)) return new(FuelSaveState.Outdated, a);
            if (t > a.SessionTime) return FuelSaveFocus.None;   // we pitted after the alert: its stint is over
        }
        if (a.EntryId != own) return new(FuelSaveState.Outdated, a);
        if (IsPlannedStopTarget(a))
        {
            if (fuel.PitStopsRemaining < 1) return new(FuelSaveState.Outdated, a);
            if (ownRow is { Laps.IsKnown: true } row && row.Laps.Value >= a.Reference) return new(FuelSaveState.Outdated, a);
        }
        else if (fuel.PitStopsRemaining != 0) return new(FuelSaveState.Outdated, a);
        return new(FuelSaveState.Current, a);
    }

    /// <summary>The alert measures the saving to the planned stop on lap K = Reference (07 §5.1), else to the finish.</summary>
    public static bool IsPlannedStopTarget(in StrategyAlert a) => double.IsFinite(a.Reference) && a.Reference > 0;

    // ---------------------------------------------------------------- «почему изменилось» (Q8, 07 §10)

    private void UpdateChanges(StrategySnapshot? s, RaceHistoryState? h)
    {
        if (s == null || s.Version == _changesFromStrategy) return;
        _changesFromStrategy = s.Version;
        if (s.Explanations.IsDefaultOrEmpty) return;
        double start = StintTimelineViewModel.RaceStartOf(h);
        var fresh = new List<ChangeLine>(s.Explanations.Length);
        foreach (var x in s.Explanations)
        {
            double t = TimeOf(h, x.RelatedSeq, s.SessionTime);
            string time = double.IsFinite(start) && double.IsFinite(t) ? StrategyText.RaceClock(t - start) : StrategyText.Dash;
            int sign = double.IsFinite(x.Contribution) ? Math.Sign(Math.Round(x.Contribution, 1)) : 0;
            fresh.Add(new ChangeLine(time, StrategyText.ExplanationText(in x, h), StrategyText.ExplanationShift(in x), sign));
        }
        _changes.InsertRange(0, fresh.Take(MaxChanges));
        if (_changes.Count > MaxChanges) _changes.RemoveRange(MaxChanges, _changes.Count - MaxChanges);
    }

    /// <summary>Session time of the event behind a change, else the time of the computation.</summary>
    public static double TimeOf(RaceHistoryState? h, long seq, double fallback)
    {
        if (h == null || seq <= 0) return fallback;
        var log = h.EventLog;
        for (int i = log.Count - 1; i >= 0 && i >= log.Count - 2000; i--)
        {
            if (log[i].Seq == seq) return log[i].SessionTime;
            if (log[i].Seq < seq) break;
        }
        return fallback;
    }
}
