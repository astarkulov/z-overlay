using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.Theme;
using ApexHUD.Windows.RaceControl.Controls;

namespace ApexHUD.Windows.RaceControl.Views.LiveTiming;

/// <summary>A segment of the class filter (10 §4.4, 09 §6.13): class stripe, name, row count. <c>ClassId</c> null = «Все».</summary>
public sealed record ClassSegment(int? ClassId, string Name, uint ColorRgb, int Count);

/// <summary>
/// State of Advanced Live Timing S-02 (04 §5, 10 §4) without WPF elements: stable rows by EntryId, frame diff applied in
/// chunks (B-10), class filter, watchlist, sorting, column presets and the user's own columns, density, frozen order
/// (UX-09) and the selection and scroll offsets that survive any update (UX-08). Runs on the UI thread.
/// Data comes only from <see cref="RaceControlFrame"/> (CORE-01); commands go through <see cref="IRaceCommandSink"/>.
/// </summary>
public sealed class LiveTimingViewModel : INotifyPropertyChanged
{
    /// <summary>Order stays frozen this long after a click or key in the table (10 §4.5, UX-09).</summary>
    public static readonly TimeSpan FreezeAfterInput = TimeSpan.FromSeconds(1.5);

    /// <summary>B-10: one chunk of frame work on the UI thread (11 §2).</summary>
    public static readonly TimeSpan ChunkBudget = TimeSpan.FromMilliseconds(4);

    /// <summary>Default sort (10 §4.4): «Кл ▲».</summary>
    public const string DefaultSortColumn = "LT-02";

    private readonly Dictionary<int, RowViewModel> _byId = new();
    private readonly IRaceCommandSink? _commands;
    private readonly Func<TimeSpan> _clock;
    private readonly List<RowViewModel> _orderScratch = new();

    private RaceControlFrame _frame = RaceControlFrame.Empty;
    private RaceControlFrame? _pending;
    private int _pendingIndex;
    private long _frameStamp;
    private long _completedStamp;

    private int? _classFilter;
    private bool _classFilterChosen;
    private bool _watchlistOnly;
    private string _sortColumn = DefaultSortColumn;
    private bool _sortDescending;

    private ColumnPresetId _preset;
    private ColumnPresetId _userBase = ColumnPresetId.Strategy;
    private ImmutableArray<string> _userColumns = ImmutableArray<string>.Empty;
    private ImmutableArray<TimingColumn> _columns;

    private DensityMode _density;
    private double _horizontalOffset;
    private double _verticalOffset;

    private bool _pointerOver;
    private bool _contextMenuOpen;
    private TimeSpan _lastInput = TimeSpan.MinValue;
    private bool _orderPending;

    /// <param name="preset">Column preset; <see cref="ColumnPresetId.User"/> needs <paramref name="userColumns"/>.</param>
    /// <param name="commands">Command entry for the watchlist (05 §12); null = watchlist read-only.</param>
    /// <param name="clock">Monotonic UI clock; a <see cref="Stopwatch"/> by default (tests pass a fake).</param>
    /// <param name="density">Window density (10 §12); the default of the settings is Comfortable (04 §10).</param>
    /// <param name="userColumns">Saved user columns (<c>UserColumns</c>, 10 §12) without the pinned group.</param>
    /// <param name="userBase">The built-in preset the user columns were made from («Свой (на основе Стратегии)»).</param>
    public LiveTimingViewModel(
        ColumnPresetId preset = ColumnPresetId.Strategy,
        IRaceCommandSink? commands = null,
        Func<TimeSpan>? clock = null,
        DensityMode density = DensityMode.Comfortable,
        IReadOnlyList<string>? userColumns = null,
        ColumnPresetId userBase = ColumnPresetId.Strategy)
    {
        _commands = commands;
        if (clock is null)
        {
            var sw = Stopwatch.StartNew();
            clock = () => sw.Elapsed;
        }
        _clock = clock;
        _density = Enum.IsDefined(density) ? density : DensityMode.Comfortable;
        _userBase = Enum.IsDefined(userBase) && userBase != ColumnPresetId.User ? userBase : ColumnPresetId.Strategy;
        if (userColumns != null) _userColumns = SanitizeUserColumns(userColumns);
        _preset = Enum.IsDefined(preset) ? preset : ColumnPresetId.Strategy;
        if (_preset == ColumnPresetId.User && _userColumns.IsEmpty) _preset = _userBase;
        _columns = TimingColumns.PresetColumns(_preset, AllClasses, _userColumns);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>The visible column set changed (preset, user columns, pinned group of «Все» / class).</summary>
    public event EventHandler? ColumnsChanged;

    /// <summary>Density changed: row height, fonts and column widths are new; selection, scroll and order are kept.</summary>
    public event EventHandler? DensityChanged;

    /// <summary>The selected EntryId changed (a user action; never a frame).</summary>
    public event EventHandler? SelectionChanged;

    /// <summary>A frame finished applying (all chunks).</summary>
    public event EventHandler? FrameApplied;

    /// <summary>Frozen state changed («⏸ порядок» in the header corner).</summary>
    public event EventHandler? FreezeChanged;

    // ---------------------------------------------------------------- rows

    /// <summary>Displayed rows in display order. Reordering uses <c>Move</c>, never <c>Reset</c> (10 §11.2).</summary>
    public ObservableCollection<RowViewModel> Rows { get; } = new();

    /// <summary>Every known row by EntryId (displayed or filtered out).</summary>
    public RowViewModel? Find(int entryId) => _byId.TryGetValue(entryId, out var r) ? r : null;

    public RaceControlFrame Frame => _frame;

    /// <summary>The UI clock (▲/▼ expiry and the freeze use it).</summary>
    public TimeSpan Now => _clock();

    /// <summary>Sequence number of the last fully applied frame.</summary>
    public long AppliedFrameSeq { get; private set; } = -1;

    /// <summary>Number of times the displayed order or membership changed (UX-09 counts these).</summary>
    public int ReorderCount { get; private set; }

    // ---------------------------------------------------------------- frames (B-10, 10 §11.1)

    /// <summary>A frame is waiting for <see cref="ApplyStep"/>.</summary>
    public bool HasPendingFrame => _pending != null;

    /// <summary>Applies a whole frame now (tests, small tables). The window uses <see cref="BeginFrame"/> + <see cref="ApplyStep"/>.</summary>
    public void ApplyFrame(RaceControlFrame frame)
    {
        BeginFrame(frame);
        while (!ApplyStep(TimeSpan.MaxValue)) { }
    }

    /// <summary>Starts applying a frame. A newer frame replaces one still in progress (the latest frame wins).</summary>
    public void BeginFrame(RaceControlFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        _pending = frame;
        _pendingIndex = 0;
        _frameStamp++;
    }

    /// <summary>
    /// One chunk of frame work: rows are applied by EntryId until <paramref name="budget"/> is used (checked every
    /// 8 rows), then filtering and ordering. Returns true when the frame is fully applied (B-10: chunks ≤ 4 ms at
    /// <c>DispatcherPriority.Background</c>, 11 §3.4).
    /// </summary>
    public bool ApplyStep(TimeSpan budget)
    {
        var frame = _pending;
        if (frame is null) return true;
        long start = Stopwatch.GetTimestamp();
        var rows = frame.Rows.IsDefault ? ImmutableArray<RowModel>.Empty : frame.Rows;
        var now = _clock();
        while (_pendingIndex < rows.Length)
        {
            var model = rows[_pendingIndex++];
            if (model is null) continue;
            if (_byId.TryGetValue(model.EntryId, out var row))
                row.Apply(model, now);
            else
            {
                row = new RowViewModel(model, now);
                if (_selectedEntryId == model.EntryId) row.SetSelected(true);
                _byId.Add(model.EntryId, row);
            }
            row.LastSeenFrame = _frameStamp;
            if ((_pendingIndex & 7) == 0 && _pendingIndex < rows.Length && Stopwatch.GetElapsedTime(start) >= budget)
                return false;
        }
        FinishFrame(frame);
        return true;
    }

    private void FinishFrame(RaceControlFrame frame)
    {
        _pending = null;
        _completedStamp = _frameStamp;
        _frame = frame;
        AppliedFrameSeq = frame.FrameSeq;
        UpdateOwnEntry(frame);

        if (!_classFilterChosen)
        {
            int? own = OwnClassId(frame);
            if (own != _classFilter && own is not null)
            {
                _classFilter = own;
                OnPropertyChanged(nameof(ClassFilter));
                OnPropertyChanged(nameof(AllClasses));
                RebuildColumns();
            }
        }
        UpdateSegments();
        RequestOrder();
        FrameApplied?.Invoke(this, EventArgs.Empty);
    }

    private static int? OwnClassId(RaceControlFrame frame)
    {
        if (frame.Summary.OwnClassId >= 0) return frame.Summary.OwnClassId;
        foreach (var r in frame.Rows.IsDefault ? ImmutableArray<RowModel>.Empty : frame.Rows)
            if (r is { IsOwn: true, ClassId: >= 0 }) return r.ClassId;
        return null;
    }

    // ---------------------------------------------------------------- order and freeze (10 §4.5, UX-09)

    /// <summary>Pointer over the table: the order is frozen while it stays (10 §4.5).</summary>
    public bool IsPointerOver => _pointerOver;

    public bool IsContextMenuOpen => _contextMenuOpen;

    /// <summary>
    /// <c>IsMouseOver || ContextMenuOpen || (now − lastInput) &lt; 1.5 s</c> (10 §11.2). Values keep updating; only the
    /// order and the row set wait.
    /// </summary>
    public bool IsOrderFrozen => _pointerOver || _contextMenuOpen || (_lastInput != TimeSpan.MinValue && _clock() - _lastInput < FreezeAfterInput);

    /// <summary>A new order is waiting for the freeze to end.</summary>
    public bool IsOrderPending => _orderPending;

    /// <summary>When the input part of the freeze ends (for a one-shot timer of the view); null when not waiting on it.</summary>
    public TimeSpan? FreezeEndsAt => _lastInput == TimeSpan.MinValue ? null : _lastInput + FreezeAfterInput;

    public void SetPointerOver(bool over)
    {
        if (_pointerOver == over) return;
        _pointerOver = over;
        AfterFreezeInputChanged();
    }

    public void SetContextMenuOpen(bool open)
    {
        if (_contextMenuOpen == open) return;
        _contextMenuOpen = open;
        if (!open) _lastInput = _clock();
        AfterFreezeInputChanged();
    }

    /// <summary>A click or key in the table (10 §4.5): freezes the order for 1.5 s.</summary>
    public void NoteInput()
    {
        _lastInput = _clock();
        ReportFreeze();
    }

    /// <summary>
    /// Periodic check (the view calls it on a timer and the composer's frames come at 4 Hz): applies a waiting order once
    /// the freeze is over and hides expired ▲/▼.
    /// </summary>
    public void Tick()
    {
        var now = _clock();
        foreach (var row in _byId.Values) row.ExpirePositionChange(now);
        if (_orderPending && !IsOrderFrozen) ApplyOrder();
        ReportFreeze();
    }

    private (bool Frozen, bool Pending) _reportedFreeze;

    /// <summary>Raises <see cref="FreezeChanged"/> only when the frozen or pending state really changed.</summary>
    private void ReportFreeze()
    {
        var state = (IsOrderFrozen, _orderPending);
        if (state == _reportedFreeze) return;
        _reportedFreeze = state;
        FreezeChanged?.Invoke(this, EventArgs.Empty);
    }

    private void AfterFreezeInputChanged()
    {
        if (_orderPending && !IsOrderFrozen) ApplyOrder();
        ReportFreeze();
    }

    /// <summary>A data change wants a new order: now, or after the freeze.</summary>
    private void RequestOrder()
    {
        if (IsOrderFrozen)
        {
            if (!_orderPending)
            {
                _orderPending = true;
                ReportFreeze();
            }
            return;
        }
        ApplyOrder();
    }

    /// <summary>
    /// Recomputes membership (filter) and order and brings <see cref="Rows"/> to it with Remove / Move / Insert only, so
    /// containers, selection and scroll survive (10 §11.2). Rows that left the frame are dropped here, not earlier.
    /// </summary>
    private void ApplyOrder()
    {
        bool wasPending = _orderPending;
        _orderPending = false;

        // Entries that are no longer in the latest frame leave now (never while frozen)
        List<int>? gone = null;
        foreach (var (id, row) in _byId)
            if (row.LastSeenFrame < _completedStamp)
                (gone ??= new()).Add(id);
        if (gone != null)
            foreach (int id in gone)
            {
                _byId[id].SetDisplayIndex(-1);
                _byId.Remove(id);
            }

        var desired = _orderScratch;
        desired.Clear();
        foreach (var row in _byId.Values)
            if (Passes(row)) desired.Add(row);
        desired.Sort(CompareRows);

        bool changed = false;
        var wanted = new HashSet<RowViewModel>(desired);
        for (int i = Rows.Count - 1; i >= 0; i--)
            if (!wanted.Contains(Rows[i]))
            {
                Rows[i].SetDisplayIndex(-1);
                Rows.RemoveAt(i);
                changed = true;
            }
        for (int i = 0; i < desired.Count; i++)
        {
            var row = desired[i];
            if (i < Rows.Count && ReferenceEquals(Rows[i], row)) continue;
            int at = IndexOf(row, i + 1);
            if (at >= 0) Rows.Move(at, i);
            else Rows.Insert(i, row);
            changed = true;
        }
        for (int i = 0; i < Rows.Count; i++) Rows[i].SetDisplayIndex(i);
        desired.Clear();

        if (changed) ReorderCount++;
        if (wasPending) ReportFreeze();
    }

    private int IndexOf(RowViewModel row, int from)
    {
        for (int j = from; j < Rows.Count; j++)
            if (ReferenceEquals(Rows[j], row)) return j;
        return -1;
    }

    private bool Passes(RowViewModel row)
    {
        if (_watchlistOnly && !row.IsWatched) return false;
        if (_classFilter is { } c && row.Model.ClassId != c) return false;
        return true;
    }

    /// <summary>
    /// 10 §4.4: by the sort key; «—» and «?» always at the bottom in both directions; ties by the track position, then
    /// EntryId (a stable order between frames).
    /// </summary>
    private int CompareRows(RowViewModel a, RowViewModel b)
    {
        var ka = TimingColumns.SortKeyOf(_sortColumn, a.Model, a.IsWatched, AllClasses);
        var kb = TimingColumns.SortKeyOf(_sortColumn, b.Model, b.IsWatched, AllClasses);
        if (ka.IsUnknown != kb.IsUnknown) return ka.IsUnknown ? 1 : -1;
        int c = 0;
        if (!ka.IsUnknown)
        {
            c = SortKey.CompareKnown(ka, kb);
            if (_sortDescending) c = -c;
        }
        if (c != 0) return c;
        var ta = a.Model.TrackPosition;
        var tb = b.Model.TrackPosition;
        if (ta.IsKnown != tb.IsKnown) return ta.IsKnown ? -1 : 1;
        if (ta.IsKnown && ta.Value != tb.Value) return ta.Value.CompareTo(tb.Value);
        return a.EntryId.CompareTo(b.EntryId);
    }

    // ---------------------------------------------------------------- selection (10 §4.5, §9)

    private int? _selectedEntryId;
    private int? _ownEntryId;

    /// <summary>
    /// The team the user selected in the table (or that another panel synchronized here), stored as EntryId:
    /// independent of the order (10 §4.5). Null while the user has not chosen a team — then the focus of the window is
    /// the own entry (<see cref="FocusedEntryId"/>).
    /// </summary>
    public int? SelectedEntryId => _selectedEntryId;

    /// <summary>«Наша команда» of the last applied frame (<c>RaceSummary.OwnEntryId</c>, else the row marked own).</summary>
    public int? OwnEntryId => _ownEntryId;

    /// <summary>
    /// The focus rule of 05 §3.2 (DL-041, DL-042): the user's selection, else <see cref="OwnEntryId"/> — so until the user
    /// picks a team the table, like every panel, follows the own entry, also when it is assigned automatically. A new
    /// own entry never replaces the user's selection; the focus never changes the own entry or the camera.
    /// </summary>
    public int? FocusedEntryId => _selectedEntryId ?? _ownEntryId;

    /// <summary><see cref="FocusedEntryId"/> changed (a selection, or a new own entry while nothing is selected).</summary>
    public event EventHandler? FocusChanged;

    public void Select(int? entryId)
    {
        if (_selectedEntryId == entryId) return;
        int? focus = FocusedEntryId;
        if (_selectedEntryId is { } old && _byId.TryGetValue(old, out var o)) o.SetSelected(false);
        _selectedEntryId = entryId;
        if (entryId is { } id && _byId.TryGetValue(id, out var n)) n.SetSelected(true);
        OnPropertyChanged(nameof(SelectedEntryId));
        SelectionChanged?.Invoke(this, EventArgs.Empty);
        if (FocusedEntryId != focus) FocusChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>The own entry of a frame; raises <see cref="FocusChanged"/> when the focus follows it to a new team.</summary>
    private void UpdateOwnEntry(RaceControlFrame frame)
    {
        int? own = frame.Summary.OwnEntryId;
        if (own is null)
            foreach (var r in frame.Rows.IsDefault ? ImmutableArray<RowModel>.Empty : frame.Rows)
                if (r is { IsOwn: true }) { own = r.EntryId; break; }
        if (own == _ownEntryId) return;
        int? focus = FocusedEntryId;
        _ownEntryId = own;
        OnPropertyChanged(nameof(OwnEntryId));
        if (FocusedEntryId != focus) FocusChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>A click on a row: selects it; a click on the selected row clears the selection (10 §9).</summary>
    public void ClickRow(int entryId)
    {
        NoteInput();
        Select(_selectedEntryId == entryId ? null : entryId);
    }

    /// <summary>↑ ↓ PgUp PgDn Home End (10 §9): moves the selection in the displayed order; returns the new index or −1.</summary>
    public int MoveSelection(int delta)
    {
        NoteInput();
        if (Rows.Count == 0) return -1;
        int at = -1;
        if (_selectedEntryId is { } id)
            for (int i = 0; i < Rows.Count; i++)
                if (Rows[i].EntryId == id) { at = i; break; }
        int target = at < 0 ? (delta >= 0 ? 0 : Rows.Count - 1) : Math.Clamp(at + delta, 0, Rows.Count - 1);
        Select(Rows[target].EntryId);
        return target;
    }

    // ---------------------------------------------------------------- filters (10 §4.4)

    /// <summary>Selected class; null = «Все». Default: our class, until the user picks a segment.</summary>
    public int? ClassFilter => _classFilter;

    /// <summary>Mode «Все»: overall order, «Поз.» pinned in front of «Кл» (10 §4.2, §4.4).</summary>
    public bool AllClasses => _classFilter is null;

    public bool WatchlistOnly => _watchlistOnly;

    /// <summary>Segments «Все 45 / GTP 10 / LMP2 12 / GT3 23» (10 §4.4).</summary>
    public IReadOnlyList<ClassSegment> ClassSegments { get; private set; } = [new(null, "Все", 0, 0)];

    /// <summary>Rows on the watchlist («Только watchlist N»).</summary>
    public int WatchlistCount { get; private set; }

    public void SetClassFilter(int? classId)
    {
        NoteInput();
        _classFilterChosen = true;
        if (_classFilter == classId) return;
        bool allBefore = AllClasses;
        _classFilter = classId;
        OnPropertyChanged(nameof(ClassFilter));
        OnPropertyChanged(nameof(AllClasses));
        if (allBefore != AllClasses) RebuildColumns();
        ApplyOrder(); // the user's own action: applied now
    }

    public void SetWatchlistOnly(bool only)
    {
        NoteInput();
        if (_watchlistOnly == only) return;
        _watchlistOnly = only;
        OnPropertyChanged(nameof(WatchlistOnly));
        ApplyOrder();
    }

    private void UpdateSegments()
    {
        var classes = new Dictionary<int, (string Name, uint Color, int Count, double Best)>();
        int total = 0, watched = 0;
        foreach (var row in _byId.Values)
        {
            if (row.LastSeenFrame < _completedStamp) continue;
            total++;
            if (row.IsWatched) watched++;
            var m = row.Model;
            double pos = m.TrackPosition.IsKnown ? m.TrackPosition.Value : double.MaxValue;
            if (classes.TryGetValue(m.ClassId, out var c))
                classes[m.ClassId] = (c.Name.Length == 0 ? m.ClassName : c.Name, c.Color == 0 ? m.ClassColorRgb : c.Color, c.Count + 1, Math.Min(c.Best, pos));
            else
                classes[m.ClassId] = (m.ClassName, m.ClassColorRgb, 1, pos);
        }
        var list = new List<ClassSegment>(classes.Count + 1) { new(null, "Все", 0, total) };
        foreach (var (id, c) in classes.OrderBy(k => k.Value.Best).ThenBy(k => k.Key))
            list.Add(new ClassSegment(id, string.IsNullOrWhiteSpace(c.Name) ? TimingColumns.Dash : c.Name, c.Color, c.Count));
        if (!SameSegments(ClassSegments, list))
        {
            ClassSegments = list;
            OnPropertyChanged(nameof(ClassSegments));
        }
        if (WatchlistCount != watched)
        {
            WatchlistCount = watched;
            OnPropertyChanged(nameof(WatchlistCount));
        }
    }

    private static bool SameSegments(IReadOnlyList<ClassSegment> a, List<ClassSegment> b)
    {
        if (a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
            if (a[i] != b[i]) return false;
        return true;
    }

    // ---------------------------------------------------------------- sorting (10 §4.4)

    public string SortColumnId => _sortColumn;

    public bool SortDescending => _sortDescending;

    /// <summary>A click on a header: ascending, another click — descending (10 §4.4). Applied at once: the user asked.</summary>
    public void SortBy(string columnId)
    {
        NoteInput();
        if (!TimingColumns.TryGet(columnId, out _)) return;
        if (_sortColumn == columnId)
            _sortDescending = !_sortDescending;
        else
        {
            _sortColumn = columnId;
            _sortDescending = false;
        }
        OnPropertyChanged(nameof(SortColumnId));
        OnPropertyChanged(nameof(SortDescending));
        ApplyOrder();
        ColumnsChanged?.Invoke(this, EventArgs.Empty); // the header redraws ▲/▼
    }

    // ---------------------------------------------------------------- watchlist (04 §5)

    /// <summary>The last command that was not accepted (10 §10 «Отметка не записана»); null after a success.</summary>
    public string? LastError { get; private set; }

    /// <summary>
    /// ★ or S on a row: sends <see cref="SetWatch"/> through the command sink (stored in the race history, not in the
    /// settings). On <c>TryEnqueue = false</c> nothing changes and <see cref="LastError"/> says so (10 §10).
    /// </summary>
    public bool ToggleWatch(int entryId)
    {
        NoteInput();
        if (!_byId.TryGetValue(entryId, out var row)) return false;
        bool target = !row.IsWatched;
        if (_commands is null)
            return Fail("Watchlist недоступен: история гонки не подключена");
        bool accepted;
        try { accepted = _commands.TryEnqueue(new SetWatch(entryId, target)); }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { accepted = false; }
        if (!accepted) return Fail("Watchlist не записан: очередь команд не приняла изменение");
        row.SetWatchOverride(target);
        if (LastError != null)
        {
            LastError = null;
            OnPropertyChanged(nameof(LastError));
        }
        UpdateSegments();
        if (_watchlistOnly || _sortColumn == TimingColumns.Watch) RequestOrder();
        return true;

        bool Fail(string message)
        {
            LastError = message;
            OnPropertyChanged(nameof(LastError));
            return false;
        }
    }

    // ---------------------------------------------------------------- columns and presets (10 §4.2, §12)

    public ColumnPresetId Preset => _preset;

    /// <summary>The built-in preset the user columns came from.</summary>
    public ColumnPresetId UserBase => _userBase;

    /// <summary>The user's own columns after the pinned group (<c>UserColumns</c> to save, 10 §12).</summary>
    public IReadOnlyList<string> UserColumns => _userColumns;

    /// <summary>Visible columns: the pinned group, then the preset's columns of the MVP stage.</summary>
    public ImmutableArray<TimingColumn> Columns => _columns;

    /// <summary>Number of pinned columns at the start of <see cref="Columns"/> (10 §4.3).</summary>
    public int PinnedCount => TimingColumns.PinnedIds(AllClasses).Length;

    /// <summary>«Стратегия», «Свой (на основе Стратегии)» (10 §4.2).</summary>
    public string PresetCaption => _preset == ColumnPresetId.User
        ? "Свой (на основе " + TimingColumns.PresetTitleGenitive(_userBase) + ")"
        : TimingColumns.PresetTitle(_preset);

    public void SelectPreset(ColumnPresetId preset)
    {
        if (!Enum.IsDefined(preset) || preset == _preset) return;
        if (preset == ColumnPresetId.User && _userColumns.IsEmpty) return;
        _preset = preset;
        OnPropertyChanged(nameof(Preset));
        OnPropertyChanged(nameof(PresetCaption));
        RebuildColumns();
    }

    /// <summary>Shows a column (column chooser): only MVP columns; a built-in preset becomes «Свой» (built-ins never change).</summary>
    public bool ShowColumn(string columnId, int? index = null)
    {
        if (!TimingColumns.TryGet(columnId, out var c) || !TimingColumns.IsAvailable(c)) return false;
        if (TimingColumns.PinnedIds(AllClasses).Contains(columnId)) return false;
        var list = EditableColumns();
        if (list.Contains(columnId)) return false;
        int at = index is { } i ? Math.Clamp(i, 0, list.Count) : list.Count;
        list.Insert(at, columnId);
        CommitUser(list);
        return true;
    }

    /// <summary>Hides a column; the pinned group cannot be hidden (10 §4.2).</summary>
    public bool HideColumn(string columnId)
    {
        if (TimingColumns.PinnedIds(AllClasses).Contains(columnId)) return false;
        var list = EditableColumns();
        if (!list.Remove(columnId)) return false;
        CommitUser(list);
        return true;
    }

    /// <summary>
    /// Moves a column among the non-pinned ones: <paramref name="index"/> counts after the pinned group, so no column —
    /// Net included — can take the place of LT-01 / LT-02 (UX-12).
    /// </summary>
    public bool MoveColumn(string columnId, int index)
    {
        var list = EditableColumns();
        int from = list.IndexOf(columnId);
        if (from < 0) return false;
        int to = Math.Clamp(index, 0, list.Count - 1);
        if (from == to) return false;
        list.RemoveAt(from);
        list.Insert(to, columnId);
        CommitUser(list);
        return true;
    }

    /// <summary>«Сброс» of the column chooser: back to the built-in preset the user columns came from.</summary>
    public void ResetColumns()
    {
        if (_preset != ColumnPresetId.User) return;
        _preset = _userBase;
        OnPropertyChanged(nameof(Preset));
        OnPropertyChanged(nameof(PresetCaption));
        RebuildColumns();
    }

    /// <summary>Non-pinned visible column ids, as an editable copy.</summary>
    private List<string> EditableColumns()
    {
        int pinned = PinnedCount;
        var list = new List<string>(_columns.Length);
        for (int i = pinned; i < _columns.Length; i++) list.Add(_columns[i].Id);
        return list;
    }

    private void CommitUser(List<string> list)
    {
        if (_preset != ColumnPresetId.User) _userBase = _preset;
        _userColumns = [.. list];
        _preset = ColumnPresetId.User;
        OnPropertyChanged(nameof(Preset));
        OnPropertyChanged(nameof(PresetCaption));
        OnPropertyChanged(nameof(UserColumns));
        RebuildColumns();
    }

    private static ImmutableArray<string> SanitizeUserColumns(IReadOnlyList<string> ids)
    {
        var b = ImmutableArray.CreateBuilder<string>();
        foreach (var id in ids)
            if (id != null && TimingColumns.TryGet(id, out var c) && TimingColumns.IsAvailable(c) && !b.Contains(id))
                b.Add(id);
        return b.ToImmutable();
    }

    private void RebuildColumns()
    {
        var next = TimingColumns.PresetColumns(_preset, AllClasses, _userColumns);
        if (next.SequenceEqual(_columns)) return;
        _columns = next;
        OnPropertyChanged(nameof(Columns));
        OnPropertyChanged(nameof(PinnedCount));
        ColumnsChanged?.Invoke(this, EventArgs.Empty);
    }

    // ---------------------------------------------------------------- density (10 §12) and scroll (10 §4.3)

    public DensityMode Density => _density;

    /// <summary>Size tokens of the density: row height, data font, cell padding (09 §5).</summary>
    public LabWorkspaceSizes Sizes => LabWorkspace.Sizes(_density);

    /// <summary>Width of a column at the current density.</summary>
    public double ColumnWidth(TimingColumn column) => TimingColumns.WidthFor(column, Sizes.DataFontSize, Sizes.CellPaddingX);

    /// <summary>Total width of the pinned group, then of the scrolling part, at the current density.</summary>
    public (double Pinned, double Scrolling) ColumnWidths()
    {
        double pinned = 0, scrolling = 0;
        for (int i = 0; i < _columns.Length; i++)
        {
            double w = ColumnWidth(_columns[i]);
            if (i < PinnedCount) pinned += w;
            else scrolling += w;
        }
        return (pinned, scrolling);
    }

    /// <summary>
    /// Density from the window (Ctrl+Alt+1…3). Keeps the selection, the frozen order and the vertical offset (in rows);
    /// the horizontal offset keeps its share of the scrolling width (UX-16).
    /// </summary>
    public void SetDensity(DensityMode density)
    {
        if (!Enum.IsDefined(density) || density == _density) return;
        double before = ColumnWidths().Scrolling;
        _density = density;
        double after = ColumnWidths().Scrolling;
        if (before > 0) _horizontalOffset = Math.Round(_horizontalOffset * after / before, 2);
        OnPropertyChanged(nameof(Density));
        OnPropertyChanged(nameof(Sizes));
        OnPropertyChanged(nameof(HorizontalOffset));
        DensityChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Horizontal offset of the non-pinned columns in DIP (10 §4.3); changed only by the user.</summary>
    public double HorizontalOffset
    {
        get => _horizontalOffset;
        set
        {
            double v = Math.Max(0, double.IsFinite(value) ? value : 0);
            if (v == _horizontalOffset) return;
            _horizontalOffset = v;
            OnPropertyChanged();
        }
    }

    /// <summary>Vertical offset in rows (<c>ScrollUnit = Item</c>); mirrored from the grid, changed only by the user.</summary>
    public double VerticalOffset
    {
        get => _verticalOffset;
        set
        {
            double v = Math.Max(0, double.IsFinite(value) ? value : 0);
            if (v == _verticalOffset) return;
            _verticalOffset = v;
            OnPropertyChanged();
        }
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
