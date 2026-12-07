using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using System.Windows.Media;
using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.Theme;
using ApexHUD.Windows.RaceControl.Shell;

namespace ApexHUD.Windows.RaceControl.Views.PitWall;

/// <summary>
/// Pit Wall S-04 (04 §6, 10 §5): the observation queue (cards from the frame), the pit-lane monitor, the visit history
/// with editing, coverage and «Скоро в боксы». Runs on the UI thread; frames arrive at 4 Hz (05 §8).
/// <list type="bullet">
/// <item>User actions are <see cref="RaceCommand"/>s through <see cref="IRaceCommandSink"/> only (05 §6.3, §12). A refused
/// command changes nothing and shows «Отметка не записана — повторите» (10 §5.3, §10).</item>
/// <item>An accepted command is applied at once to the buttons and texts through a local overlay of the visit's
/// observation, so the next action builds on it before the history thread answers; the frame stays the source of truth:
/// the overlay entry goes when the frame shows the same observation, at the latest after
/// <see cref="OverlaySeconds"/>.</item>
/// <item>Undo / redo (Ctrl+Z / Ctrl+Y, 10 §5.4): a stack of inverse commands in UI memory; only accepted commands enter it
/// (10 §11.4). Undo of a new mark is <see cref="RetractObservation"/>, its redo <see cref="ReinstateObservation"/>.</item>
/// <item>Focus (10 §5.2, UX-15): one card; auto-focus goes to the car that is in its box now, but never within
/// <see cref="InputHoldSeconds"/> after a click or key in the queue, never while a second step is open, and never within
/// <see cref="ManualHoldSeconds"/> after a manual choice (Tab, click).</item>
/// <item>A mark is never shown as saved on disk unless its <see cref="DurabilityState"/> is Durable (06 §14.2, AC-M-20):
/// Pending and Failed are shown as unsaved with a sign and a caption.</item>
/// <item>Race Control never switches the iRacing camera (04 §6.2, 02): the user picks the car in the broadcast.</item>
/// </list>
/// </summary>
public sealed class PitWallViewModel : INotifyPropertyChanged, IVisitMarkCommitter
{
    /// <summary>10 §5.2: focus does not move by itself for 1.5 s after any click or key in the queue.</summary>
    public const double InputHoldSeconds = 1.5;

    /// <summary>10 §5.2: after a manual choice (Tab, click) auto-focus is silent for 10 s.</summary>
    public const double ManualHoldSeconds = 10;

    /// <summary>09 §6.10: the undo toast lives 8 s.</summary>
    public const double ToastSeconds = 8;

    /// <summary>Longest time a local accepted command is shown before the frame confirms it (then the frame wins).</summary>
    public const double OverlaySeconds = 5;

    /// <summary>04 §6.3: the card closes 60 s after the exit.</summary>
    public const double CardCloseSeconds = 60;

    /// <summary>Visit history rows kept on screen (newest first).</summary>
    public const int MaxHistoryRows = 300;

    /// <summary>Undo depth.</summary>
    public const int MaxUndo = 100;

    /// <summary>10 §5.3, §10: the queue refused the command.</summary>
    public const string EnqueueFailedText = "Отметка не записана — повторите";
    public const string UndoFailedText = "Отмена не записана — повторите";
    public const string RedoFailedText = "Повтор не записан — повторите";

    /// <summary>10 §5.1: the permanent line of the queue column.</summary>
    public const string CameraNotice = "Race Control не переключает камеру iRacing — выберите машину в трансляции сами.";

    /// <summary>10 §5.5: origin of the monitor values.</summary>
    public const string MonitorOriginCaption = "фаза — измерение SDK, положение — расчёт по дистанции круга";

    /// <summary>10 §5.5: lane entry and exit are seen on the first visit of the session.</summary>
    public const string MonitorNoGeometryCaption = "положение на схеме — после первого визита в сессии; пока только фазы";

    /// <summary>10 §5.1: low coverage widens the ranges.</summary>
    public const string CoverageExplanation = "Чем ниже покрытие, тем шире диапазоны «Шины» и окна соперников (07).";

    private readonly IRaceCommandSink _sink;
    private readonly TimeProvider _time;
    private readonly Func<Guid> _newId;
    private readonly TimeZoneInfo _zone;

    private RaceControlFrame _frame = RaceControlFrame.Empty;
    private readonly Dictionary<int, RowModel> _rows = new();
    private readonly Dictionary<VisitKey, ObservationView> _frameActive = new();
    private readonly Dictionary<Guid, ObservationView> _frameById = new();
    private readonly Dictionary<VisitKey, LocalObservation> _overlay = new();
    private readonly Dictionary<VisitKey, QueueCardViewModel> _cardsByKey = new();
    private readonly Dictionary<VisitKey, ObservationCard> _allCards = new();
    private readonly List<UndoEntry> _undo = new();
    private readonly Stack<UndoEntry> _redo = new();

    private VisitKey? _focused;
    private long _inputHoldUntil = long.MinValue;
    private long _manualHoldUntil = long.MinValue;
    private long _toastUntil = long.MinValue;
    private long _errorUntil = long.MinValue;
    private int _overlayVersion;
    private (long History, ImmutableArrayRef Observations, int Overlay, VisitFilter Filter) _historySignature;
    private VisitFilter _filter = VisitFilter.All;
    private VisitEditorViewModel? _pastEditor;
    private string? _toastText;
    private bool _toastIsError;
    private string? _errorText;
    private double _ownBoxPosition = double.NaN;

    /// <param name="sink">Command entry of the history (05 §12); a fake in tests until HistoryEngine (HIST-03) is wired.</param>
    /// <param name="time">Clock for the focus holds, the toast and the mark time; system clock by default.</param>
    /// <param name="newId">New observation ids; <see cref="Guid.NewGuid"/> by default.</param>
    /// <param name="zone">Zone of the confirmation time «Записано 14:12:27»; local by default.</param>
    public PitWallViewModel(IRaceCommandSink sink, TimeProvider? time = null, Func<Guid>? newId = null, TimeZoneInfo? zone = null)
    {
        _sink = sink ?? throw new ArgumentNullException(nameof(sink));
        _time = time ?? TimeProvider.System;
        _newId = newId ?? Guid.NewGuid;
        _zone = zone ?? TimeZoneInfo.Local;
        Editor = new VisitEditorViewModel(this);

        FocusCardCommand = new RelayCommand(p => { if (p is VisitKey k) FocusCard(k); });
        TabCommand = new RelayCommand(p => FocusNext(p is true or "back"));
        UndoCommand = new RelayCommand(_ => Undo());
        RedoCommand = new RelayCommand(_ => Redo());
        EditVisitCommand = new RelayCommand(p => { if (p is VisitKey k) OpenVisitEditor(k); });
        CloseVisitEditorCommand = new RelayCommand(_ => CloseVisitEditor());
        FilterCommand = new RelayCommand(p =>
        {
            if (p is VisitFilter f) Filter = f;
            else if (p is string s && Enum.TryParse<VisitFilter>(s, out var g)) Filter = g;
        });
        DismissToastCommand = new RelayCommand(_ => DismissToast());
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Raised after a frame or an action changed the monitor (the view redraws its schematic).</summary>
    public event EventHandler? MonitorChanged;

    /// <summary>
    /// Wires the view-model into the window shell (UI-01): applies every frame the shell takes, and adds the Esc step
    /// «отменить второй шаг отметки» to the cascade of 10 §9.
    /// </summary>
    public void ConnectTo(ShellViewModel shell)
    {
        ArgumentNullException.ThrowIfNull(shell);
        shell.FrameApplied += (_, _) => ApplyFrame(shell.Frame);
        shell.AddEscapeStep(HandleEscape);
        ApplyFrame(shell.Frame);
    }

    // ================================================================== state for the view

    /// <summary>Mark panel of the card in focus.</summary>
    public VisitEditorViewModel Editor { get; }

    /// <summary>Mark panel of a past visit opened by «Изменить / Дополнить / Отметить» (10 §5.4); null when closed.</summary>
    public VisitEditorViewModel? PastEditor => _pastEditor;

    public bool IsPastEditorOpen => _pastEditor != null;

    public string PastEditorTitle { get; private set; } = "";

    /// <summary>Active cards, at most three (04 §6.3), in the order of the queue.</summary>
    public ObservableCollection<QueueCardViewModel> Cards { get; } = new();

    /// <summary>The visit in focus (keys 1…0 go to it); null without cards.</summary>
    public VisitKey? FocusedVisit => _focused;

    public QueueCardViewModel? FocusedCard => _focused is { } f && _cardsByKey.TryGetValue(f, out var c) ? c : null;

    /// <summary>Auto-focus moves made so far (UX-15 counts these after input).</summary>
    public int AutoFocusMoves { get; private set; }

    /// <summary>«Ещё N» (04 §6.3): the cards beyond three and those outside the class filter.</summary>
    public ObservableCollection<MoreCardRow> More { get; } = new();

    public string MoreText { get; private set; } = "";

    public bool HasMore => More.Count > 0;

    public bool HasCards => Cards.Count > 0;

    /// <summary>«Закрытые за 5 мин» (10 §5.1).</summary>
    public ObservableCollection<VisitRow> RecentlyClosed { get; } = new();

    public bool HasRecentlyClosed => RecentlyClosed.Count > 0;

    /// <summary>«Покрытие наблюдений» (10 §5.1).</summary>
    public string CoverageText { get; private set; } = "—";

    public double CoverageMarkedFraction { get; private set; }

    public double CoveragePartialFraction { get; private set; }

    /// <summary>«Скоро в боксы ≈» by the pit windows (10 §5.1).</summary>
    public ObservableCollection<SoonRow> Soon { get; } = new();

    public bool HasSoon => Soon.Count > 0;

    /// <summary>Pit-lane monitor list (10 §5.5).</summary>
    public ObservableCollection<MonitorRow> MonitorRows { get; } = new();

    /// <summary>Markers of the schematic (position 0…1 between entry and exit; NaN before the first visit).</summary>
    public IReadOnlyList<MonitorMarker> MonitorMarkers { get; private set; } = Array.Empty<MonitorMarker>();

    /// <summary>Lane entry and exit seen (10 §5.5); false → the schematic shows phases only.</summary>
    public bool HasLaneGeometry { get; private set; }

    /// <summary>Position of our box on the schematic (seen while our car stood in it); NaN unknown.</summary>
    public double OwnBoxPosition => _ownBoxPosition;

    public string MonitorCaption { get; private set; } = MonitorOriginCaption;

    public bool HasMonitorRows => MonitorRows.Count > 0;

    /// <summary>Visit history rows after the filter, newest first (10 §5.1).</summary>
    public ObservableCollection<VisitRow> History { get; } = new();

    public VisitFilter Filter
    {
        get => _filter;
        set
        {
            if (!Enum.IsDefined(value) || value == _filter) return;
            _filter = value;
            OnPropertyChanged();
            RebuildHistory(force: true);
        }
    }

    /// <summary>Filter buttons with counts: «Все 307», «Не наблюдались 101», …</summary>
    public string FilterAllText { get; private set; } = "Все";
    public string FilterUnobservedText { get; private set; } = "Не наблюдались";
    public string FilterPartialText { get; private set; } = "Частично";
    public string FilterEditedText { get; private set; } = "Изменённые";
    public string FilterWatchText { get; private set; } = "Watchlist";

    public bool CanUndo => _undo.Count > 0;

    public bool CanRedo => _redo.Count > 0;

    /// <summary>The toast of 09 §6.10 (confirmation with «Отменить Ctrl Z», or the error).</summary>
    public string? ToastText => _toastText;

    public bool IsToastVisible => _toastText != null;

    public bool IsToastError => _toastIsError;

    /// <summary>Error of the last action (the queue refused it): visible until the next accepted action or 8 s.</summary>
    public string? ErrorText => _errorText;

    public bool HasError => _errorText != null;

    public double SessionTime => _frame.SessionTime;

    public ICommand FocusCardCommand { get; }
    public ICommand TabCommand { get; }
    public ICommand UndoCommand { get; }
    public ICommand RedoCommand { get; }
    public ICommand EditVisitCommand { get; }
    public ICommand CloseVisitEditorCommand { get; }
    public ICommand FilterCommand { get; }
    public ICommand DismissToastCommand { get; }

    // ================================================================== frames

    /// <summary>Takes a frame on the UI thread: cards, focus, lists. Cheap enough for 4 Hz; the history list is rebuilt only when it changed.</summary>
    public void ApplyFrame(RaceControlFrame? frame)
    {
        _frame = frame ?? RaceControlFrame.Empty;
        IndexFrame();
        PruneOverlay();
        UpdateCards();
        UpdateFocus();
        UpdateMore();
        UpdateClosed();
        UpdateCoverage();
        UpdateSoon();
        UpdateMonitor();
        RebuildHistory(force: false);
        Editor.Refresh();
        _pastEditor?.Refresh();
        ExpireMessages();
        OnPropertyChanged(nameof(SessionTime));
    }

    /// <summary>Timer tick of the view (≈ 4 Hz): expires holds, the toast and the error; may move the auto-focus.</summary>
    public void Tick()
    {
        ExpireMessages();
        UpdateFocus();
    }

    private void IndexFrame()
    {
        _rows.Clear();
        foreach (var r in _frame.Rows) _rows[r.EntryId] = r;
        _frameActive.Clear();
        _frameById.Clear();
        foreach (var o in _frame.Observations)
        {
            _frameById[o.ObservationId] = o;
            if (!o.Retracted && o.Marks.Kinds != ObservationKindSet.None)
                _frameActive[new VisitKey(o.EntryId, o.VisitNumber)] = o;
        }
        _allCards.Clear();
        foreach (var c in _frame.Queue.Active) _allCards[new VisitKey(c.EntryId, c.VisitNumber)] = c;
        foreach (var c in _frame.Queue.More) _allCards[new VisitKey(c.EntryId, c.VisitNumber)] = c;
    }

    private void PruneOverlay()
    {
        if (_overlay.Count == 0) return;
        long now = _time.GetTimestamp();
        List<VisitKey>? drop = null;
        foreach (var (key, local) in _overlay)
        {
            bool confirmed = _frameById.TryGetValue(local.Id, out var v) && v.Marks == local.Marks && v.Retracted == local.Retracted;
            if (confirmed || _time.GetElapsedTime(local.SetAt, now).TotalSeconds >= OverlaySeconds)
                (drop ??= new()).Add(key);
        }
        if (drop == null) return;
        foreach (var k in drop) _overlay.Remove(k);
        _overlayVersion++;
    }

    // ================================================================== observations of a visit

    /// <summary>The observation the UI shows for a visit: local accepted command first, then the frame; null — none.</summary>
    public ObservationState? ObservationOf(VisitKey visit)
    {
        if (_overlay.TryGetValue(visit, out var local))
        {
            if (local.Retracted) return null;
            return new ObservationState(local.Id, local.Marks, local.Note, DurabilityState.Pending, local.Edited, IsLocal: true);
        }
        if (_frameActive.TryGetValue(visit, out var v))
            return new ObservationState(v.ObservationId, v.Marks, v.Note, v.Durability, v.Edited, IsLocal: false);
        return null;
    }

    ObservationMarks IVisitMarkCommitter.MarksOf(VisitKey visit) => ObservationOf(visit)?.Marks ?? default;

    bool IVisitMarkCommitter.Commit(VisitKey visit, ObservationMarks marks) => Commit(visit, marks);

    void IVisitMarkCommitter.NoteInput() => NoteInput();

    void IVisitMarkCommitter.StepChanged() => UpdateFocus();

    /// <summary>
    /// One user change of a visit's marks → one command (05 §6.3): <see cref="AddObservation"/> for a visit without an
    /// active mark, <see cref="CorrectObservation"/> for new marks, <see cref="RetractObservation"/> when nothing is left.
    /// </summary>
    private bool Commit(VisitKey visit, ObservationMarks marks)
    {
        if (!visit.IsValid) return false;
        var cur = ObservationOf(visit);
        RaceCommand doCmd, undoCmd, redoCmd;
        LocalObservation before, after;
        long now = _time.GetTimestamp();
        if (marks.Kinds == ObservationKindSet.None)
        {
            if (cur is not { } c) return true;
            doCmd = new RetractObservation(c.Id);
            undoCmd = new ReinstateObservation(c.Id);
            redoCmd = doCmd;
            before = new LocalObservation(c.Id, c.Marks, c.Note, false, c.Edited, now);
            after = before with { Retracted = true };
        }
        else if (cur is not { } c)
        {
            var id = _newId();
            doCmd = new AddObservation(id, visit.EntryId, visit.VisitNumber, marks, null, _time.GetUtcNow().UtcDateTime);
            undoCmd = new RetractObservation(id);
            redoCmd = new ReinstateObservation(id);
            after = new LocalObservation(id, marks, null, false, false, now);
            before = after with { Retracted = true };
        }
        else
        {
            if (c.Marks == marks) return true;
            doCmd = new CorrectObservation(c.Id, marks, c.Note);
            undoCmd = new CorrectObservation(c.Id, c.Marks, c.Note);
            redoCmd = doCmd;
            before = new LocalObservation(c.Id, c.Marks, c.Note, false, c.Edited, now);
            after = new LocalObservation(c.Id, marks, c.Note, false, true, now);
        }

        if (!TryEnqueue(doCmd))
        {
            ShowError(EnqueueFailedText);
            return false;
        }

        _overlay[visit] = after;
        _overlayVersion++;
        _undo.Add(new UndoEntry(visit, undoCmd, redoCmd, before, after, Describe(after)));
        if (_undo.Count > MaxUndo) _undo.RemoveAt(0);
        _redo.Clear();
        ClearError();
        string time = LocalTime();
        string what = after.Retracted ? "отметка снята" : VisitEditorViewModel.Describe(after.Marks);
        SetConfirmation(visit, "Записано " + time + " · «" + what + "» · визит " + visit.VisitNumber.ToString(CultureInfo.InvariantCulture), redo: false);
        ShowToast(CarText(visit.EntryId) + " · визит " + visit.VisitNumber.ToString(CultureInfo.InvariantCulture) + ": «" + what + "» записано " + time, error: false);
        AfterChange(visit);
        return true;
    }

    private static string Describe(LocalObservation o) => o.Retracted ? "отметка снята" : VisitEditorViewModel.Describe(o.Marks);

    private bool TryEnqueue(RaceCommand command)
    {
        try { command.Validate(); }
        catch (ArgumentException) { return false; }
        return _sink.TryEnqueue(command);
    }

    // ================================================================== undo / redo (10 §5.4)

    /// <summary>Ctrl+Z or «Отменить» in the toast or the card: one action; the visit returns to its state before the mark (UX-04).</summary>
    public bool Undo() => Undo(null);

    /// <summary>Undo restricted to <paramref name="only"/>: does nothing when the latest action was on another visit.</summary>
    public bool Undo(VisitKey? only)
    {
        NoteInput();
        if (_undo.Count == 0) return false;
        var e = _undo[^1];
        if (only is { } o && e.Visit != o) return false;
        if (!TryEnqueue(e.Undo))
        {
            ShowError(UndoFailedText);
            return false;
        }
        _undo.RemoveAt(_undo.Count - 1);
        _redo.Push(e);
        _overlay[e.Visit] = e.Before with { SetAt = _time.GetTimestamp() };
        _overlayVersion++;
        ClearError();
        SetConfirmation(e.Visit, "Отменено: «" + e.Label + "» · визит " + e.Visit.VisitNumber.ToString(CultureInfo.InvariantCulture), redo: true);
        ShowToast(CarText(e.Visit.EntryId) + " · визит " + e.Visit.VisitNumber.ToString(CultureInfo.InvariantCulture) + ": отменено «" + e.Label + "»", error: false);
        AfterChange(e.Visit);
        return true;
    }

    /// <summary>Ctrl+Y / Ctrl+Shift+Z: one action.</summary>
    public bool Redo() => Redo(null);

    /// <summary>Redo restricted to <paramref name="only"/>: does nothing when the next redo is of another visit.</summary>
    public bool Redo(VisitKey? only)
    {
        NoteInput();
        if (_redo.Count == 0) return false;
        var e = _redo.Peek();
        if (only is { } o && e.Visit != o) return false;
        if (!TryEnqueue(e.Redo))
        {
            ShowError(RedoFailedText);
            return false;
        }
        _redo.Pop();
        _undo.Add(e);
        _overlay[e.Visit] = e.After with { SetAt = _time.GetTimestamp() };
        _overlayVersion++;
        ClearError();
        string time = LocalTime();
        SetConfirmation(e.Visit, "Записано " + time + " · «" + e.Label + "» · визит " + e.Visit.VisitNumber.ToString(CultureInfo.InvariantCulture), redo: false);
        ShowToast(CarText(e.Visit.EntryId) + " · визит " + e.Visit.VisitNumber.ToString(CultureInfo.InvariantCulture) + ": «" + e.Label + "» записано " + time, error: false);
        AfterChange(e.Visit);
        return true;
    }

    private void AfterChange(VisitKey visit)
    {
        if (_cardsByKey.TryGetValue(visit, out var card)) UpdateCard(card, _allCards.GetValueOrDefault(visit));
        Editor.Refresh();
        _pastEditor?.Refresh();
        UpdateClosed();
        UpdateMonitor();
        RebuildHistory(force: false);
        OnPropertyChanged(nameof(CanUndo));
        OnPropertyChanged(nameof(CanRedo));
    }

    // ================================================================== keys and focus (10 §5.2, §9)

    /// <summary>Digit 0…9 with the focus in the queue (10 §9): marks of the card in focus or its open step.</summary>
    public bool PressDigit(int digit) => Editor.PressDigit(digit);

    /// <summary>Enter in the queue: finishes the open step.</summary>
    public bool PressEnter() => Editor.Enter();

    /// <summary>A mark button of any visible card: focuses the card (if needed) and presses — one user action.</summary>
    public bool PressOnCard(VisitKey card, ObservationKind kind)
    {
        if (_focused != card) FocusCard(card);
        return Editor.Press(kind);
    }

    /// <summary>Click on a card: manual focus (auto-focus silent for 10 s).</summary>
    public void FocusCard(VisitKey card)
    {
        NoteInput();
        if (!_cardsByKey.ContainsKey(card)) return;
        _manualHoldUntil = After(ManualHoldSeconds);
        SetFocus(card);
    }

    /// <summary>Tab / Shift+Tab: next / previous card (10 §5.2); manual choice.</summary>
    public void FocusNext(bool back = false)
    {
        NoteInput();
        if (Cards.Count == 0) return;
        int i = -1;
        for (int k = 0; k < Cards.Count; k++)
            if (_focused == Cards[k].Key) { i = k; break; }
        int n = Cards.Count;
        int next = i < 0 ? (back ? n - 1 : 0) : ((i + (back ? -1 : 1)) % n + n) % n;
        _manualHoldUntil = After(ManualHoldSeconds);
        SetFocus(Cards[next].Key);
    }

    /// <summary>Esc step of the window cascade (10 §9): a second step of a mark, then the past-visit panel.</summary>
    public bool HandleEscape()
    {
        if (_pastEditor is { IsStepOpen: true }) return _pastEditor.Escape();
        if (Editor.IsStepOpen) return Editor.Escape();
        if (_pastEditor != null)
        {
            CloseVisitEditor();
            return true;
        }
        return false;
    }

    /// <summary>Any click or key in the queue (10 §5.2): auto-focus waits 1.5 s.</summary>
    public void NoteInput() => _inputHoldUntil = After(InputHoldSeconds);

    /// <summary>True while auto-focus may not move: input hold, open second step, manual hold (10 §5.2, UX-15).</summary>
    public bool IsFocusHeld
    {
        get
        {
            long now = _time.GetTimestamp();
            return now < _inputHoldUntil || now < _manualHoldUntil || Editor.IsStepOpen || _pastEditor is { IsStepOpen: true };
        }
    }

    private void UpdateFocus()
    {
        if (IsFocusHeld)
        {
            // No automatic move: even a vanished card keeps the target, so a pressed key cannot hit another car
            RefreshFocusFlags();
            return;
        }
        VisitKey? target = _focused is { } f && _cardsByKey.ContainsKey(f) ? f : null;
        QueueCardViewModel? stall = null;
        foreach (var c in Cards)
            if (c.Phase == CardPhase.InStall) { stall = c; break; }
        if (stall != null && (target is not { } t || _cardsByKey[t].Phase != CardPhase.InStall))
            target = stall.Key;
        if (target == null && Cards.Count > 0) target = Cards[0].Key;
        if (target != _focused)
        {
            AutoFocusMoves++;
            OnPropertyChanged(nameof(AutoFocusMoves));
            SetFocus(target);
        }
        else RefreshFocusFlags();
    }

    private void SetFocus(VisitKey? key)
    {
        if (_focused != key)
        {
            _focused = key;
            Editor.Retarget(key);
            OnPropertyChanged(nameof(FocusedVisit));
            OnPropertyChanged(nameof(FocusedCard));
            UpdateMonitor();
        }
        RefreshFocusFlags();
    }

    private void RefreshFocusFlags()
    {
        foreach (var c in Cards) c.IsFocused = _focused == c.Key;
    }

    // ================================================================== past visits (10 §5.4)

    /// <summary>
    /// «Изменить», «Дополнить», «Отметить»: the same mark panel for that visit. <paramref name="host"/> is the view that
    /// asked (several views share this view-model: the panel is shown where the user clicked).
    /// </summary>
    public void OpenVisitEditor(VisitKey visit, object? host = null)
    {
        NoteInput();
        if (!visit.IsValid) return;
        _pastEditor = new VisitEditorViewModel(this, visit);
        PastEditorHost = host;
        PastEditorTitle = CarText(visit.EntryId) + " " + TeamText(visit.EntryId) + " · визит " + visit.VisitNumber.ToString(CultureInfo.InvariantCulture);
        OnPropertyChanged(nameof(PastEditor));
        OnPropertyChanged(nameof(PastEditorHost));
        OnPropertyChanged(nameof(IsPastEditorOpen));
        OnPropertyChanged(nameof(PastEditorTitle));
    }

    /// <summary>The view that opened the past-visit panel; null — any view may show it.</summary>
    public object? PastEditorHost { get; private set; }

    public void CloseVisitEditor()
    {
        if (_pastEditor == null) return;
        _pastEditor = null;
        PastEditorHost = null;
        UpdateFocus();
        OnPropertyChanged(nameof(PastEditor));
        OnPropertyChanged(nameof(PastEditorHost));
        OnPropertyChanged(nameof(IsPastEditorOpen));
    }

    // ================================================================== queue cards

    private void UpdateCards()
    {
        var active = _frame.Queue.Active;
        var keys = new List<VisitKey>(active.Length);
        foreach (var c in active)
        {
            var key = new VisitKey(c.EntryId, c.VisitNumber);
            keys.Add(key);
            if (!_cardsByKey.TryGetValue(key, out var vm))
            {
                vm = new QueueCardViewModel(this, key);
                _cardsByKey[key] = vm;
            }
            UpdateCard(vm, c);
        }
        // Remove cards that left, keep the instances of those that stay (no flicker, 10 §4.5)
        for (int i = Cards.Count - 1; i >= 0; i--)
            if (!keys.Contains(Cards[i].Key))
            {
                _cardsByKey.Remove(Cards[i].Key);
                Cards.RemoveAt(i);
            }
        foreach (var k in _cardsByKey.Keys.Where(k => !keys.Contains(k)).ToList()) _cardsByKey.Remove(k);
        for (int i = 0; i < keys.Count; i++)
        {
            var vm = _cardsByKey[keys[i]];
            int at = Cards.IndexOf(vm);
            if (at < 0) Cards.Insert(i, vm);
            else if (at != i) Cards.Move(at, i);
        }
        OnPropertyChanged(nameof(HasCards));
    }

    private void UpdateCard(QueueCardViewModel vm, ObservationCard? card)
    {
        var key = vm.Key;
        double now = _frame.SessionTime;
        _rows.TryGetValue(key.EntryId, out var row);
        if (card != null)
        {
            vm.Phase = card.Phase;
            (vm.PhaseCaption, vm.TimerText) = card.Phase switch
            {
                CardPhase.PitLane => ("ПИТ-ЛЕЙН", Duration(now - card.EntryTime)),
                CardPhase.InStall => ("В БОКСЕ", Duration(now - card.StallStart)),
                CardPhase.PitExit => ("ВЫЕЗД", Duration(now - card.EntryTime)),
                _ => ("ЗАКРОЕТСЯ ЧЕРЕЗ", Duration(card.ClosesAt - now)),
            };
            vm.ReasonChips = ReasonChips(card.Reasons, row);
            vm.PriorityText = "приоритет " + card.Priority.ToString(CultureInfo.InvariantCulture);
            vm.InfoText = "визит " + key.VisitNumber.ToString(CultureInfo.InvariantCulture) + " · въезд " + Clock(card.EntryTime)
                          + (row is { DriverName.Length: > 0 } ? " · пилот " + row.DriverName + " ○" : "")
                          + " · обычная стоянка ○ " + Seconds(row?.TypicalStationary ?? ValueCell.Unknown);
        }
        vm.CarText = CarText(key.EntryId);
        vm.TeamText = TeamText(key.EntryId);
        vm.ClassText = row == null ? "" : string.IsNullOrEmpty(row.CarName) ? row.ClassName : row.ClassName + " · " + row.CarName;
        vm.ClassBrush = ClassBrush(row?.ClassColorRgb ?? 0);
        var obs = ObservationOf(key);
        vm.HasMarks = obs != null;
        vm.MarksText = obs is { } o ? VisitEditorViewModel.Describe(o.Marks) : "ждёт отметки";
        vm.IsEdited = obs is { Edited: true };
        vm.Save = SaveOf(obs);
        vm.SaveText = SaveText(vm.Save);
        vm.Raise();
    }

    private static IReadOnlyList<string> ReasonChips(PriorityReasons reasons, RowModel? row)
    {
        var chips = new List<string>(5);
        if ((reasons & PriorityReasons.Watchlist) != 0) chips.Add("WATCHLIST +100");
        if ((reasons & PriorityReasons.StrategicRival) != 0) chips.Add("СОПЕРНИК ±2 NET +50");
        if ((reasons & PriorityReasons.SameClass) != 0)
            chips.Add((row is { ClassName.Length: > 0 } ? row.ClassName.ToUpperInvariant() : "ТОТ ЖЕ КЛАСС") + " +20");
        if ((reasons & PriorityReasons.InStall) != 0) chips.Add("В БОКСЕ +30");
        if ((reasons & PriorityReasons.AlreadyMarked) != 0) chips.Add("ОТМЕЧЕН −200");
        return chips;
    }

    private void UpdateMore()
    {
        var rows = new List<MoreCardRow>();
        foreach (var c in _frame.Queue.More)
        {
            var key = new VisitKey(c.EntryId, c.VisitNumber);
            string phase = c.Phase switch
            {
                CardPhase.PitLane => "ПИТ-ЛЕЙН " + Duration(_frame.SessionTime - c.EntryTime),
                CardPhase.InStall => "В БОКСЕ " + Duration(_frame.SessionTime - c.StallStart),
                CardPhase.PitExit => "ВЫЕЗД " + Duration(_frame.SessionTime - c.EntryTime),
                _ => "закроется через " + Duration(c.ClosesAt - _frame.SessionTime),
            };
            string cls = _rows.TryGetValue(c.EntryId, out var r) && r.ClassName.Length > 0 ? " (" + r.ClassName + ")" : "";
            rows.Add(new MoreCardRow(key, CarText(c.EntryId) + " " + TeamText(c.EntryId) + cls + " · " + phase
                                           + (c.OutsideClassFilter ? " — вне фильтра класса" : ""), c.OutsideClassFilter));
        }
        Sync(More, rows);
        int n = _frame.Queue.MoreCount;
        string moreText = n == 0 ? "" : "Ещё " + n.ToString(CultureInfo.InvariantCulture) + " в пит-лейне";
        if (moreText != MoreText)
        {
            MoreText = moreText;
            OnPropertyChanged(nameof(MoreText));
        }
        OnPropertyChanged(nameof(HasMore));
    }

    private void UpdateClosed()
    {
        var rows = new List<VisitRow>();
        foreach (var c in _frame.Queue.RecentlyClosed)
        {
            var key = new VisitKey(c.EntryId, c.VisitNumber);
            var visit = FindVisit(key);
            rows.Add(BuildVisitRow(key, visit, c.EntryTime));
        }
        Sync(RecentlyClosed, rows);
        OnPropertyChanged(nameof(HasRecentlyClosed));
    }

    // ================================================================== coverage and «скоро в боксы»

    private void UpdateCoverage()
    {
        int marked = 0, partial = 0, total = 0;
        foreach (var r in _frame.Rows)
        {
            marked += r.Observations.Marked;
            partial += r.Observations.Partial;
            total += r.Observations.Total;
        }
        string text;
        double fm = 0, fp = 0;
        if (total <= 0) text = "визитов пока нет";
        else
        {
            int unobserved = Math.Max(0, total - marked - partial);
            fm = marked / (double)total;
            fp = partial / (double)total;
            text = Percent(marked, total) + " визитов отмечено ✎ · " + Percent(partial, total) + " частично · "
                   + Percent(unobserved, total) + " не наблюдались (из " + total.ToString(CultureInfo.InvariantCulture) + ")";
        }
        if (text != CoverageText)
        {
            CoverageText = text;
            CoverageMarkedFraction = fm;
            CoveragePartialFraction = fp;
            OnPropertyChanged(nameof(CoverageText));
            OnPropertyChanged(nameof(CoverageMarkedFraction));
            OnPropertyChanged(nameof(CoveragePartialFraction));
        }
    }

    /// <summary>Whole percent, rounded half away from zero: «61 %».</summary>
    public static string Percent(int part, int total) =>
        total <= 0 ? "—" : Math.Round(100.0 * part / total, MidpointRounding.AwayFromZero).ToString(CultureInfo.InvariantCulture) + " %";

    private void UpdateSoon()
    {
        var list = new List<(double Lo, SoonRow Row)>();
        int? own = OwnEntryId;
        foreach (var r in _frame.Rows)
        {
            if (!r.PitWindowLaps.IsKnown || !r.Laps.IsKnown) continue;
            if (r.Status is RowStatus.PitLane or RowStatus.InStall or RowStatus.PitExit or RowStatus.Finished or RowStatus.Left) continue;
            double lo = r.PitWindowLaps.Lo - r.Laps.Value, hi = r.PitWindowLaps.Hi - r.Laps.Value;
            if (!(hi >= 0)) continue;
            string window = Laps(r.PitWindowLaps.Lo) + "–" + (double.IsPositiveInfinity(r.PitWindowLaps.Hi) ? "…" : Laps(r.PitWindowLaps.Hi));
            string eta = "через " + Laps(Math.Max(0, lo)) + "–" + (double.IsPositiveInfinity(hi) ? "…" : Laps(hi)) + " кр";
            bool isOwn = own == r.EntryId;
            list.Add((lo, new SoonRow(r.EntryId, CarText(r.EntryId) + " " + (isOwn ? "мы" : TeamText(r.EntryId)) + " · окно " + window, eta, isOwn)));
        }
        list.Sort((a, b) => a.Lo.CompareTo(b.Lo) is var c && c != 0 ? c : a.Row.EntryId.CompareTo(b.Row.EntryId));
        Sync(Soon, list.Take(4).Select(x => x.Row).ToList());
        OnPropertyChanged(nameof(HasSoon));
    }

    // ================================================================== pit-lane monitor (10 §5.5)

    private void UpdateMonitor()
    {
        var live = _frame.Live;
        var history = _frame.History;
        double now = _frame.SessionTime;
        var (entryPct, exitPct, hasGeometry) = LaneGeometry(history);
        int? own = OwnEntryId;
        var rows = new List<MonitorRow>();
        var markers = new List<MonitorMarker>();

        // CarIdx → EntryId from the rows (current slots), the history map as a fallback
        var entryOfCar = new Dictionary<int, int>();
        foreach (var r in _frame.Rows) if (r.CarIdx >= 0) entryOfCar[r.CarIdx] = r.EntryId;
        if (history != null)
            for (int i = 0; i < history.EntryIdByCarIdx.Length; i++)
                if (history.EntryIdByCarIdx[i] >= 0) entryOfCar.TryAdd(i, history.EntryIdByCarIdx[i]);

        if (live != null && !live.Cars.IsDefaultOrEmpty)
        {
            for (int carIdx = 0; carIdx < live.Cars.Length; carIdx++)
            {
                var car = live.Cars[carIdx];
                if (car.PitPhase is not (LivePitPhase.PitLane or LivePitPhase.InStall or LivePitPhase.PitExit)) continue;
                if (!entryOfCar.TryGetValue(carIdx, out int entryId)) continue;
                var visit = OpenVisit(history, entryId);
                AddMonitor(rows, markers, entryId, car.PitPhase, visit, car.LapDistPct, entryPct, exitPct, hasGeometry, now, own);
                if (own == entryId && car.PitPhase == LivePitPhase.InStall && hasGeometry && double.IsFinite(car.LapDistPct))
                    _ownBoxPosition = PitLaneGeometry.Position(car.LapDistPct, entryPct, exitPct);
            }
        }
        else
        {
            // No live sample: phases from the queue (history), no positions
            foreach (var c in _allCards.Values)
            {
                if (c.Phase == CardPhase.Closed) continue;
                var phase = c.Phase switch
                {
                    CardPhase.PitLane => LivePitPhase.PitLane,
                    CardPhase.InStall => LivePitPhase.InStall,
                    _ => LivePitPhase.PitExit,
                };
                AddMonitor(rows, markers, c.EntryId, phase, FindVisit(new VisitKey(c.EntryId, c.VisitNumber)), double.NaN,
                    entryPct, exitPct, false, now, own);
            }
        }
        rows.Sort((a, b) => a.Order.CompareTo(b.Order) is var c && c != 0 ? c : a.EntryId.CompareTo(b.EntryId));
        markers.Sort((a, b) => a.EntryId.CompareTo(b.EntryId));
        Sync(MonitorRows, rows);
        MonitorMarkers = markers;
        HasLaneGeometry = hasGeometry;
        string caption = MonitorOriginCaption + (hasGeometry ? "" : " · " + MonitorNoGeometryCaption);
        if (live != null && live.Freshness != Freshness.Fresh)
            caption += live.Freshness == Freshness.Lost ? " · нет данных" : " · данные устарели";
        MonitorCaption = caption;
        OnPropertyChanged(nameof(MonitorMarkers));
        OnPropertyChanged(nameof(HasLaneGeometry));
        OnPropertyChanged(nameof(MonitorCaption));
        OnPropertyChanged(nameof(HasMonitorRows));
        OnPropertyChanged(nameof(OwnBoxPosition));
        MonitorChanged?.Invoke(this, EventArgs.Empty);
    }

    private void AddMonitor(List<MonitorRow> rows, List<MonitorMarker> markers, int entryId, LivePitPhase phase, PitVisit? visit,
        double lapPct, double entryPct, double exitPct, bool hasGeometry, double now, int? own)
    {
        _rows.TryGetValue(entryId, out var row);
        double entryTime = visit?.EntryTime ?? double.NaN;
        double stall = double.NaN;
        if (visit != null)
        {
            if (phase == LivePitPhase.InStall) stall = now - visit.StallStart;
            else if (double.IsFinite(visit.StallEnd) && double.IsFinite(visit.StallStart)) stall = visit.StallEnd - visit.StallStart;
        }
        var typical = row?.TypicalStationary ?? ValueCell.Unknown;
        string delta = phase == LivePitPhase.PitExit && double.IsFinite(stall) && typical.IsKnown
            ? SignedSeconds(stall - typical.Value) : "—";
        var key = visit != null ? new VisitKey(entryId, visit.VisitNumber) : new VisitKey(entryId, -1);
        string obsText;
        if (_focused == key && key.IsValid) obsText = "в фокусе · " + (ObservationOf(key) is { } o ? VisitEditorViewModel.Describe(o.Marks) : "ждёт отметки");
        else obsText = key.IsValid && ObservationOf(key) is { } o2 ? VisitEditorViewModel.Describe(o2.Marks) : "ждёт отметки";
        string phaseText = phase switch
        {
            LivePitPhase.PitLane => "ПИТ",
            LivePitPhase.InStall => "БОКС",
            _ => "ВЫЕЗД",
        };
        int order = phase switch { LivePitPhase.InStall => 0, LivePitPhase.PitLane => 1, _ => 2 };
        rows.Add(new MonitorRow(entryId, order, CarText(entryId), TeamText(entryId), row?.ClassName ?? "", phase, phaseText,
            Clock(entryTime), Duration(now - entryTime), phase == LivePitPhase.InStall ? Duration(stall) : Seconds(stall),
            Seconds(typical), delta, obsText, own == entryId, _focused == key && key.IsValid));
        double pos = hasGeometry && double.IsFinite(lapPct) ? PitLaneGeometry.Position(lapPct, entryPct, exitPct) : double.NaN;
        markers.Add(new MonitorMarker(entryId, CarText(entryId), pos, phase, row?.ClassColorRgb ?? 0, own == entryId));
    }

    /// <summary>
    /// Lane entry and exit as fractions of the lap, seen at the pit-road edges of the latest completed visit with both
    /// points (10 §5.5). None before the first such visit of the session.
    /// </summary>
    internal static (double Entry, double Exit, bool Known) LaneGeometry(RaceHistoryState? history)
    {
        if (history == null) return (double.NaN, double.NaN, false);
        PitVisit? best = null;
        foreach (var e in history.Entries)
        {
            if (e == null) continue;
            foreach (var v in e.Visits)
            {
                if (v.End != VisitEnd.Completed || !double.IsFinite(v.EntryLapPct) || !double.IsFinite(v.ExitLapPct)) continue;
                if (best == null || v.ExitTime > best.ExitTime) best = v;
            }
        }
        return best == null ? (double.NaN, double.NaN, false) : (best.EntryLapPct, best.ExitLapPct, true);
    }

    // ================================================================== visit history (10 §5.1, §5.4)

    private void RebuildHistory(bool force)
    {
        var sig = (_frame.HistoryVersion, new ImmutableArrayRef(_frame.Observations), _overlayVersion, _filter);
        if (!force && sig == _historySignature && History.Count > 0) return;
        _historySignature = sig;
        var history = _frame.History;
        var all = new List<(double Time, VisitRow Row, bool Unobserved, bool Partial, bool Edited, bool Watched)>();
        if (history != null)
        {
            foreach (var e in history.Entries)
            {
                if (e == null) continue;
                bool watched = history.Watchlist.Contains(e.EntryId) || (_rows.TryGetValue(e.EntryId, out var r) && r.IsWatched);
                foreach (var v in e.Visits)
                {
                    if (v.VisitNumber < 1) continue;
                    var key = new VisitKey(e.EntryId, v.VisitNumber);
                    var row = BuildVisitRow(key, v, v.EntryTime);
                    var obs = ObservationOf(key);
                    bool unobserved = obs == null || obs.Value.Marks.Has(ObservationKind.Missed);
                    bool partial = obs is { } o && o.Marks.Has(ObservationKind.Partial);
                    all.Add((v.EntryTime, row, unobserved, partial, obs is { Edited: true }, watched));
                }
            }
        }
        all.Sort((a, b) =>
        {
            // Newest first; unknown times last
            int c = (double.IsNaN(b.Time) ? double.NegativeInfinity : b.Time).CompareTo(double.IsNaN(a.Time) ? double.NegativeInfinity : a.Time);
            return c != 0 ? c : a.Row.Key.EntryId.CompareTo(b.Row.Key.EntryId);
        });
        int nAll = all.Count, nUnobs = 0, nPartial = 0, nEdited = 0, nWatch = 0;
        foreach (var x in all)
        {
            if (x.Unobserved) nUnobs++;
            if (x.Partial) nPartial++;
            if (x.Edited) nEdited++;
            if (x.Watched) nWatch++;
        }
        var shown = all.Where(x => _filter switch
        {
            VisitFilter.Unobserved => x.Unobserved,
            VisitFilter.Partial => x.Partial,
            VisitFilter.Edited => x.Edited,
            VisitFilter.Watchlist => x.Watched,
            _ => true,
        }).Take(MaxHistoryRows).Select(x => x.Row).ToList();
        Sync(History, shown);
        SetFilterText(nameof(FilterAllText), "Все " + nAll.ToString(CultureInfo.InvariantCulture), v => FilterAllText = v, FilterAllText);
        SetFilterText(nameof(FilterUnobservedText), "Не наблюдались " + nUnobs.ToString(CultureInfo.InvariantCulture), v => FilterUnobservedText = v, FilterUnobservedText);
        SetFilterText(nameof(FilterPartialText), "Частично " + nPartial.ToString(CultureInfo.InvariantCulture), v => FilterPartialText = v, FilterPartialText);
        SetFilterText(nameof(FilterEditedText), "Изменённые " + nEdited.ToString(CultureInfo.InvariantCulture), v => FilterEditedText = v, FilterEditedText);
        SetFilterText(nameof(FilterWatchText), "Watchlist " + nWatch.ToString(CultureInfo.InvariantCulture), v => FilterWatchText = v, FilterWatchText);
    }

    private void SetFilterText(string name, string value, Action<string> set, string old)
    {
        if (value == old) return;
        set(value);
        OnPropertyChanged(name);
    }

    private VisitRow BuildVisitRow(VisitKey key, PitVisit? v, double entryTime)
    {
        var obs = ObservationOf(key);
        string marks = obs is { } o ? VisitEditorViewModel.Describe(o.Marks) : "не наблюдался";
        if (v is { Kind: VisitKind.DriveThrough }) marks = "проезд · " + marks;
        string action = obs == null || obs.Value.Marks.Has(ObservationKind.Missed) ? "Отметить"
            : obs.Value.Marks.Has(ObservationKind.Partial) ? "Дополнить" : "Изменить";
        bool open = v is { End: VisitEnd.Open };
        var save = SaveOf(obs);
        _rows.TryGetValue(key.EntryId, out var row);
        return new VisitRow(
            key,
            Clock(double.IsFinite(entryTime) ? entryTime : v?.EntryTime ?? double.NaN),
            CarText(key.EntryId),
            TeamText(key.EntryId),
            key.VisitNumber.ToString(CultureInfo.InvariantCulture),
            v is { EntryLap: >= 0 } ? v.EntryLap.ToString(CultureInfo.InvariantCulture) : "—",
            open ? "идёт" : Seconds(v?.LaneSeconds ?? double.NaN),
            open && v is { } ov && double.IsFinite(ov.StallStart) && !double.IsFinite(ov.StallEnd) ? "идёт" : Seconds(v?.StationarySeconds ?? double.NaN),
            Seconds(v?.LaneLossSeconds ?? double.NaN),
            marks,
            obs != null && !obs.Value.Marks.Has(ObservationKind.Missed),
            obs is { Edited: true },
            action,
            save,
            SaveText(save),
            ClassBrush(row?.ClassColorRgb ?? 0));
    }

    private PitVisit? FindVisit(VisitKey key)
    {
        var e = _frame.History?.EntryAt(key.EntryId);
        if (e == null) return null;
        for (int i = e.Visits.Count - 1; i >= 0; i--)
            if (e.Visits[i].VisitNumber == key.VisitNumber) return e.Visits[i];
        return null;
    }

    private static PitVisit? OpenVisit(RaceHistoryState? history, int entryId)
    {
        var e = history?.EntryAt(entryId);
        if (e == null || e.Visits.Count == 0) return null;
        var last = e.Visits[^1];
        return last.End == VisitEnd.Open ? last : null;
    }

    // ================================================================== durability (06 §14.2)

    /// <summary>Saved only when Durable; the overlay (not yet confirmed by the history) is Pending.</summary>
    public static SaveSign SaveOf(ObservationState? obs) => obs is not { } o
        ? SaveSign.None
        : o.IsLocal ? SaveSign.Pending
        : o.Durability switch
        {
            DurabilityState.Durable => SaveSign.Saved,
            DurabilityState.Failed => SaveSign.Failed,
            DurabilityState.MemoryOnly => SaveSign.MemoryOnly,
            _ => SaveSign.Pending,
        };

    /// <summary>Caption next to the sign; Pending and Failed say «не сохранено» (06 §14.2, AC-M-20).</summary>
    public static string SaveText(SaveSign sign) => sign switch
    {
        SaveSign.Saved => "сохранено на диск",
        SaveSign.Pending => "не сохранено · ждёт записи на диск",
        SaveSign.Failed => "не сохранено · ошибка записи, только в памяти",
        SaveSign.MemoryOnly => "только в памяти · запись выкл",
        _ => "",
    };

    // ================================================================== texts and helpers

    private int? OwnEntryId => _frame.Summary.OwnEntryId ?? _frame.History?.OwnEntryId;

    private string CarText(int entryId)
    {
        if (_rows.TryGetValue(entryId, out var r) && r.CarNumber.Length > 0) return "#" + r.CarNumber;
        var e = _frame.History?.EntryAt(entryId);
        if (e != null && e.Identity.CarNumber.Length > 0) return "#" + e.Identity.CarNumber;
        return "#?";
    }

    private string TeamText(int entryId) => _rows.TryGetValue(entryId, out var r) ? r.TeamName : "";

    private string LocalTime() =>
        TimeZoneInfo.ConvertTimeFromUtc(_time.GetUtcNow().UtcDateTime, _zone).ToString("HH:mm:ss", CultureInfo.InvariantCulture);

    private long After(double seconds) => _time.GetTimestamp() + (long)(seconds * _time.TimestampFrequency);

    /// <summary>Card line of 10 §5.3: the text, then the action «Отменить Ctrl Z» (after an undo: «Повторить Ctrl Y»).</summary>
    private void SetConfirmation(VisitKey visit, string text, bool redo)
    {
        if (_cardsByKey.TryGetValue(visit, out var card))
        {
            card.Confirmation = text;
            card.ConfirmationIsRedo = redo;
            card.Raise();
        }
    }

    private void ShowToast(string text, bool error)
    {
        _toastText = text;
        _toastIsError = error;
        _toastUntil = After(ToastSeconds);
        OnPropertyChanged(nameof(ToastText));
        OnPropertyChanged(nameof(IsToastVisible));
        OnPropertyChanged(nameof(IsToastError));
    }

    private void DismissToast()
    {
        if (_toastText == null) return;
        _toastText = null;
        OnPropertyChanged(nameof(ToastText));
        OnPropertyChanged(nameof(IsToastVisible));
    }

    private void ShowError(string text)
    {
        _errorText = text;
        _errorUntil = After(ToastSeconds);
        OnPropertyChanged(nameof(ErrorText));
        OnPropertyChanged(nameof(HasError));
        ShowToast(text, error: true);
    }

    private void ClearError()
    {
        if (_errorText == null) return;
        _errorText = null;
        OnPropertyChanged(nameof(ErrorText));
        OnPropertyChanged(nameof(HasError));
    }

    private void ExpireMessages()
    {
        long now = _time.GetTimestamp();
        if (_toastText != null && now >= _toastUntil) DismissToast();
        if (_errorText != null && now >= _errorUntil) ClearError();
    }

    private static readonly Dictionary<uint, SolidColorBrush> ClassBrushes = new();

    /// <summary>Frozen class colour brush (09 §2.5); unknown class → Muted.</summary>
    internal static Brush ClassBrush(uint rgb)
    {
        if (rgb == 0) return LabTheme.Muted;
        lock (ClassBrushes)
        {
            if (!ClassBrushes.TryGetValue(rgb, out var b))
            {
                b = new SolidColorBrush(Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
                b.Freeze();
                ClassBrushes[rgb] = b;
            }
            return b;
        }
    }

    /// <summary>Session clock «2:14:05»; «—» when unknown.</summary>
    public static string Clock(double sessionSeconds)
    {
        if (!double.IsFinite(sessionSeconds) || sessionSeconds < 0) return "—";
        long s = (long)Math.Floor(sessionSeconds);
        return (s / 3600).ToString(CultureInfo.InvariantCulture) + ":" + (s / 60 % 60).ToString("00", CultureInfo.InvariantCulture)
               + ":" + (s % 60).ToString("00", CultureInfo.InvariantCulture);
    }

    /// <summary>Timer «0:21», «1:01»; «—» when unknown; negative values clamp to 0:00.</summary>
    public static string Duration(double seconds)
    {
        if (!double.IsFinite(seconds)) return "—";
        long s = (long)Math.Floor(Math.Max(0, seconds));
        return (s / 60).ToString(CultureInfo.InvariantCulture) + ":" + (s % 60).ToString("00", CultureInfo.InvariantCulture);
    }

    /// <summary>Seconds with one decimal «31.6»; «—» when unknown.</summary>
    public static string Seconds(double seconds) =>
        double.IsFinite(seconds) ? seconds.ToString("0.0", CultureInfo.InvariantCulture) : "—";

    public static string Seconds(ValueCell cell) => cell.IsKnown ? Seconds(cell.Value) : "—";

    private static string SignedSeconds(double seconds) =>
        !double.IsFinite(seconds) ? "—" : (seconds >= 0 ? "+" : "−") + Math.Abs(seconds).ToString("0.0", CultureInfo.InvariantCulture);

    private static string Laps(double laps) =>
        Math.Round(laps, MidpointRounding.AwayFromZero).ToString("0", CultureInfo.InvariantCulture);

    /// <summary>Applies a new list to a collection by item equality: unchanged items stay, so their containers are kept.</summary>
    private static void Sync<T>(ObservableCollection<T> target, IReadOnlyList<T> items)
    {
        for (int i = 0; i < items.Count; i++)
        {
            if (i < target.Count)
            {
                if (!EqualityComparer<T>.Default.Equals(target[i], items[i])) target[i] = items[i];
            }
            else target.Add(items[i]);
        }
        while (target.Count > items.Count) target.RemoveAt(target.Count - 1);
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    private readonly record struct LocalObservation(Guid Id, ObservationMarks Marks, string? Note, bool Retracted, bool Edited, long SetAt);

    private sealed record UndoEntry(VisitKey Visit, RaceCommand Undo, RaceCommand Redo, LocalObservation Before, LocalObservation After, string Label);

    /// <summary>Reference identity of an immutable array (a new frame list ⇒ rebuild the history list).</summary>
    private readonly record struct ImmutableArrayRef(object? Array)
    {
        public ImmutableArrayRef(System.Collections.Immutable.ImmutableArray<ObservationView> a) : this(a.IsDefault ? null : (object)a) { }
        public bool Equals(ImmutableArrayRef other) => Array is System.Collections.Immutable.ImmutableArray<ObservationView> x
            && other.Array is System.Collections.Immutable.ImmutableArray<ObservationView> y ? x == y : ReferenceEquals(Array, other.Array);
        public override int GetHashCode() => 0;
    }
}

/// <summary>The observation the UI shows for a visit (frame or a local accepted command).</summary>
public readonly record struct ObservationState(Guid Id, ObservationMarks Marks, string? Note, DurabilityState Durability, bool Edited, bool IsLocal);

/// <summary>Sign of a mark's durability (06 §14.2): saved only when Durable; Pending and Failed are unsaved.</summary>
public enum SaveSign : byte
{
    None = 0,
    /// <summary>✓ — Durable.</summary>
    Saved = 1,
    /// <summary>⚠ — not saved yet (Pending, or a local command the history has not shown yet).</summary>
    Pending = 2,
    /// <summary>✕ — the write failed, memory only.</summary>
    Failed = 3,
    /// <summary>Recording off: memory only by design.</summary>
    MemoryOnly = 4,
}

/// <summary>Filters of the visit history (10 §5.1).</summary>
public enum VisitFilter : byte
{
    All = 0,
    Unobserved = 1,
    Partial = 2,
    Edited = 3,
    Watchlist = 4,
}

/// <summary>A queue card (09 §6.7): stable per visit, updated from frames.</summary>
public sealed class QueueCardViewModel : INotifyPropertyChanged
{
    private readonly PitWallViewModel _owner;
    private bool _isFocused;

    internal QueueCardViewModel(PitWallViewModel owner, VisitKey key)
    {
        _owner = owner;
        Key = key;
        PressCommand = new RelayCommand(p =>
        {
            if (p is ObservationKind k) _owner.PressOnCard(Key, k);
            else if (p is string s && Enum.TryParse<ObservationKind>(s, out var kind)) _owner.PressOnCard(Key, kind);
        });
        FocusCommand = new RelayCommand(_ => _owner.FocusCard(Key));
        ConfirmationCommand = new RelayCommand(_ =>
        {
            // The card's own action only: never undoes a later action on another car
            if (ConfirmationIsRedo) _owner.Redo(Key);
            else _owner.Undo(Key);
        });
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public VisitKey Key { get; }
    public CardPhase Phase { get; internal set; }
    public bool IsInStall => Phase == CardPhase.InStall;
    public bool IsClosing => Phase == CardPhase.Closed;
    public string PhaseCaption { get; internal set; } = "";
    public string TimerText { get; internal set; } = "—";
    public string CarText { get; internal set; } = "";
    public string TeamText { get; internal set; } = "";
    public string ClassText { get; internal set; } = "";
    public Brush ClassBrush { get; internal set; } = LabTheme.Muted;
    public string InfoText { get; internal set; } = "";
    public IReadOnlyList<string> ReasonChips { get; internal set; } = Array.Empty<string>();
    public string PriorityText { get; internal set; } = "";
    public bool HasMarks { get; internal set; }
    public string MarksText { get; internal set; } = "";
    public bool IsEdited { get; internal set; }
    public SaveSign Save { get; internal set; }
    public string SaveText { get; internal set; } = "";
    public bool IsUnsaved => Save is SaveSign.Pending or SaveSign.Failed;

    /// <summary>«Записано 14:12:27 · «4 шины» · визит 14» after an action on this visit (10 §5.3); null before any.</summary>
    public string? Confirmation { get; internal set; }

    public bool HasConfirmation => Confirmation != null;

    /// <summary>The confirmation follows an undo: its action is redo.</summary>
    public bool ConfirmationIsRedo { get; internal set; }

    /// <summary>Action of the confirmation line: «Отменить Ctrl Z» or «Повторить Ctrl Y» (10 §5.3, §5.4).</summary>
    public string ConfirmationAction => ConfirmationIsRedo ? "Повторить Ctrl Y" : "Отменить Ctrl Z";

    /// <summary>The whole line as 10 §5.3 writes it: «✎ Записано 14:12:27 · «4 шины» · визит 14 · Отменить Ctrl Z».</summary>
    public string ConfirmationLine => Confirmation == null ? "" : "✎ " + Confirmation + " · " + ConfirmationAction;

    /// <summary>Undo or redo, as <see cref="ConfirmationAction"/> says.</summary>
    public ICommand ConfirmationCommand { get; }

    /// <summary>«не видели ≠ не делали»: shown on the focused card while the visit has no marks (10 §5.4).</summary>
    public bool ShowUnobservedHint => IsFocused && !HasMarks;

    public string UnobservedHint => VisitEditorViewModel.UnobservedHint;

    public bool IsFocused
    {
        get => _isFocused;
        internal set
        {
            if (_isFocused == value) return;
            _isFocused = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsFocused)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ShowUnobservedHint)));
        }
    }

    public ICommand PressCommand { get; }
    public ICommand FocusCommand { get; }

    internal void Raise() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
}

/// <summary>A line of «ещё N» (10 §5.2).</summary>
public sealed record MoreCardRow(VisitKey Key, string Text, bool OutsideClassFilter);

/// <summary>A visit in the history or in «Закрытые за 5 мин» (10 §5.1, §5.4).</summary>
public sealed record VisitRow(
    VisitKey Key,
    string TimeText,
    string CarText,
    string TeamText,
    string VisitText,
    string LapText,
    string LaneText,
    string StallText,
    string LossText,
    string MarksText,
    bool IsObserved,
    bool IsEdited,
    string ActionText,
    SaveSign Save,
    string SaveText,
    Brush ClassBrush)
{
    public bool IsUnsaved => Save is SaveSign.Pending or SaveSign.Failed;
}

/// <summary>A line of «Скоро в боксы ≈» (10 §5.1).</summary>
public sealed record SoonRow(int EntryId, string Text, string EtaText, bool IsOwn);

/// <summary>A line of the pit-lane monitor list (10 §5.5).</summary>
public sealed record MonitorRow(
    int EntryId,
    int Order,
    string CarText,
    string TeamText,
    string ClassText,
    LivePitPhase Phase,
    string PhaseText,
    string EntryText,
    string LaneText,
    string StallText,
    string TypicalText,
    string DeltaText,
    string ObservationText,
    bool IsOwn,
    bool IsFocused);

/// <summary>A car on the pit-lane schematic: position 0…1 from entry to exit, NaN when the lane is not known yet.</summary>
public sealed record MonitorMarker(int EntryId, string CarText, double Position, LivePitPhase Phase, uint ClassColorRgb, bool IsOwn);

/// <summary>Position on the pit-lane schematic (10 §5.5): a computation over <c>CarIdxLapDistPct</c>.</summary>
public static class PitLaneGeometry
{
    /// <summary>
    /// Fraction 0…1 of the way from the lane entry to the exit for a lap fraction; the lane may cross the start/finish line
    /// (exit &lt; entry). Points outside the lane clamp to the nearer end. NaN for non-finite input or a zero-length lane.
    /// </summary>
    public static double Position(double lapPct, double entryPct, double exitPct)
    {
        if (!double.IsFinite(lapPct) || !double.IsFinite(entryPct) || !double.IsFinite(exitPct)) return double.NaN;
        double span = Frac(exitPct - entryPct);
        if (span <= 0) return double.NaN;
        double off = Frac(lapPct - entryPct);
        if (off <= span) return off / span;
        // Outside the lane: before the entry → 0, after the exit → 1 (the nearer end along the lap)
        return off - span < 1 - off ? 1 : 0;
    }

    private static double Frac(double x)
    {
        double f = x - Math.Floor(x);
        return f >= 1 ? 0 : f;
    }
}

/// <summary>Minimal ICommand for the view (no framework).</summary>
public sealed class RelayCommand : ICommand
{
    private readonly Action<object?> _run;

    public RelayCommand(Action<object?> run) => _run = run;

    public event EventHandler? CanExecuteChanged { add { } remove { } }

    public bool CanExecute(object? parameter) => true;

    public void Execute(object? parameter) => _run(parameter);
}
