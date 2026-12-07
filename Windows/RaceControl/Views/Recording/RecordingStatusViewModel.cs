using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Windows.RaceControl.Views.Overview;
using ApexHUD.Windows.RaceControl.Views.Strategy;

namespace ApexHUD.Windows.RaceControl.Views.Recording;

/// <summary>Is the history written to disk now (06 §14, AC-M-20).</summary>
public enum RecordingIndicator : byte
{
    /// <summary><c>HistoryRecording = Off</c> (default, 04 §10): the history lives in memory only.</summary>
    Off = 0,
    /// <summary>Recording is on but nothing is written yet: no live race, or the history thread has not taken the mode yet.</summary>
    Waiting = 1,
    /// <summary>The journal is written.</summary>
    Recording = 2,
    /// <summary>Recording is wanted but impossible: memory only, with a reason (06 §14.3).</summary>
    MemoryOnly = 3,
}

/// <summary>What happened to the timeline the window shows (06 §14.4, §14.5, DL-027).</summary>
public enum RecordingContinuity : byte
{
    None = 0,
    /// <summary>Restored from the journal after a restart; its race has not come back yet («восстановлено с разрывом»).</summary>
    Recovered = 1,
    /// <summary>A saved race came back and its timeline continues after a gap («продолжена сохранённая гонка»).</summary>
    Continued = 2,
    /// <summary>The race was closed (another race, source change, the user); closing never deletes the history.</summary>
    Closed = 3,
}

/// <summary>Sign before a status text (09 §6.5, §8): ● ○ are text; ⚠ ✕ are geometry of <c>LabWorkspaceIcons</c>.</summary>
public enum RecordingSign : byte
{
    None = 0,
    /// <summary>● — written to disk.</summary>
    Dot = 1,
    /// <summary>○ — memory only by design (recording off).</summary>
    Circle = 2,
    /// <summary>⚠ — not saved yet, or memory only against the user's wish.</summary>
    Warning = 3,
    /// <summary>✕ — the write failed.</summary>
    Cross = 4,
}

/// <summary>
/// UI-09: the recording status of the window's status line and the recording switch (04 §10, 06 §14, amendment A).
/// No WPF: the state comes only from <see cref="RaceControlFrame"/> (<see cref="RaceControlFrame.Recording"/>, the
/// timeline and its gaps, the durability of the marks); the switch changes the setting only through the existing paths —
/// the history command <see cref="SetHistoryRecording"/> through <see cref="IRaceCommandSink"/> and, when given, the
/// setting <c>RaceControl.HistoryRecording</c>. Off by default. Runs on the UI thread.
/// <list type="bullet">
/// <item>Status: off / waiting / writing / memory only (reason); continuity: restored with a gap, continued saved race
/// with the gap length, closed race «история сохраняется» (06 §14.4, §14.5).</item>
/// <item>A mark is never shown as saved unless it is Durable (06 §14.2): Pending and Failed marks are counted and shown
/// with a sign and a caption, not by colour alone (AC-UX-06).</item>
/// <item>No first-open dialog (UI-08, Hardening). Nothing is sent to iRacing; nothing leaves the computer.</item>
/// </list>
/// </summary>
public sealed class RecordingStatusViewModel
{
    /// <summary>Text of the switch (04 §10).</summary>
    public const string SwitchTitle = "Записывать историю живых гонок на диск";

    /// <summary>What is written and where (04 §10, 06 §2, §14.1). The folder is local; nothing is sent anywhere.</summary>
    public const string SwitchDescription =
        "Что пишется: события гонки — круги, питы, стинты, разрывы данных — и ваши отметки Pit Wall. " +
        "Куда: в локальную папку ApexHUD на этом компьютере (%AppData%\\ApexHUD\\racecontrol\\live). " +
        "Только живые гонки iRacing: реплей, демо, симуляция и воспроизведение файла не пишутся. " +
        "Ничего не отправляется ни в сеть, ни в iRacing. По умолчанию выключено.";

    /// <summary>Closing a race or ApexHUD never deletes the written history (06 §14.5, DL-027).</summary>
    public const string KeepNotice = "Закрытие гонки или ApexHUD не удаляет записанную историю: она сохраняется и продолжится, если гонка вернётся.";

    public const string OffText = "запись выкл · история только в памяти";
    public const string WaitingNoRaceText = "запись вкл · ждём живую гонку";
    public const string WaitingText = "запись вкл · на диск ещё не пишется";
    public const string RecordingText = "пишется на диск";
    public const string MemoryOnlyPrefix = "только память · ";
    public const string RecoveredText = "восстановлено с разрывом · ждём ту же гонку";
    public const string ContinuedPrefix = "продолжена сохранённая гонка · разрыв ";
    public const string ClosedSavedText = "гонка закрыта · история сохраняется";
    public const string ClosedMemoryText = "гонка закрыта · история только в памяти";
    public const string RefusedText = "Запись не переключена: история ещё не собирается — повторите, когда появится гонка";

    private IRaceCommandSink? _commands;
    private Action<HistoryRecordingMode>? _persist;
    private RaceControlFrame _frame = RaceControlFrame.Empty;

    /// <param name="requested">The setting <c>RaceControl.HistoryRecording</c> (04 §10); Off by default.</param>
    /// <param name="commands">History commands of the window (05 §6.3); null — the switch is refused.</param>
    /// <param name="persist">Writes the setting after the history accepted the command (null — the host persists it).</param>
    public RecordingStatusViewModel(HistoryRecordingMode requested = HistoryRecordingMode.Off,
        IRaceCommandSink? commands = null, Action<HistoryRecordingMode>? persist = null)
    {
        RequestedMode = Enum.IsDefined(requested) ? requested : HistoryRecordingMode.Off;
        _commands = commands;
        _persist = persist;
        Recompute();
    }

    /// <summary>The state changed (frame, switch, error).</summary>
    public event EventHandler? Changed;

    /// <summary>
    /// Wires the switch to the window's command path and the setting (the window factory does it with
    /// <see cref="RecordingStatusView.Install"/>). Does not send anything.
    /// </summary>
    public void Connect(IRaceCommandSink? commands, HistoryRecordingMode requested, Action<HistoryRecordingMode>? persist = null)
    {
        _commands = commands;
        _persist = persist;
        RequestedMode = Enum.IsDefined(requested) ? requested : HistoryRecordingMode.Off;
        LastError = null;
        Recompute();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    // ---------------------------------------------------------------- the switch

    /// <summary>The user's setting: what the switch shows (not the history's current state, which is <see cref="Indicator"/>).</summary>
    public HistoryRecordingMode RequestedMode { get; private set; }

    public bool IsRecordingRequested => RequestedMode == HistoryRecordingMode.LiveRaces;

    /// <summary>Why the last switch was refused (10 §10: the switch stays as it was); null otherwise.</summary>
    public string? LastError { get; private set; }

    /// <summary>
    /// The user's action on the switch: <see cref="SetHistoryRecording"/> through <see cref="IRaceCommandSink"/>; the
    /// switch and the setting change only when the history accepted it (<c>TryEnqueue</c> = true). On false nothing
    /// changes and <see cref="LastError"/> says so (10 §10). Returns whether the switch now shows <paramref name="on"/>.
    /// </summary>
    public bool SetRecording(bool on)
    {
        var mode = on ? HistoryRecordingMode.LiveRaces : HistoryRecordingMode.Off;
        if (mode == RequestedMode)
        {
            if (LastError == null) return true;
            LastError = null;
            Changed?.Invoke(this, EventArgs.Empty);
            return true;
        }
        bool accepted;
        try { accepted = _commands?.TryEnqueue(new SetHistoryRecording(mode)) ?? false; }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { accepted = false; }
        if (!accepted)
        {
            LastError = RefusedText;
            Changed?.Invoke(this, EventArgs.Empty);
            return false;
        }
        RequestedMode = mode;
        LastError = null;
        _persist?.Invoke(mode);
        Recompute();
        Changed?.Invoke(this, EventArgs.Empty);
        return true;
    }

    public bool Toggle() => SetRecording(!IsRecordingRequested);

    // ---------------------------------------------------------------- the status

    public RecordingIndicator Indicator { get; private set; }
    public RecordingSign IndicatorSign { get; private set; }

    /// <summary>«запись выкл · история только в памяти», «пишется на диск», «только память · нет места на диске», …</summary>
    public string StatusText { get; private set; } = OffText;

    public MemoryOnlyReason MemoryOnlyReason { get; private set; }

    public RecordingContinuity Continuity { get; private set; }

    /// <summary>Restored, continued (with the gap length) or closed; empty for a timeline with nothing to say.</summary>
    public string ContinuityText { get; private set; } = "";

    /// <summary>Length of the gap the saved race continued after, seconds of session time; NaN when unknown or none.</summary>
    public double ContinuationGapSeconds { get; private set; } = double.NaN;

    /// <summary>The reason of that gap (<see cref="GapReason.ProcessRestart"/> or <see cref="GapReason.SourceChanged"/>).</summary>
    public GapReason ContinuationReason { get; private set; }

    /// <summary>Marks applied in memory whose journal batch is not confirmed yet (06 §14.2).</summary>
    public int PendingMarks { get; private set; }

    /// <summary>Marks whose write failed: they live in memory only (06 §14.3).</summary>
    public int FailedMarks { get; private set; }

    /// <summary>«2 отметки не сохранены · ждут записи на диск»; empty when none.</summary>
    public string PendingText { get; private set; } = "";

    /// <summary>«1 отметка не записана · ошибка записи, только в памяти»; empty when none.</summary>
    public string FailedText { get; private set; } = "";

    /// <summary>Tone of the status chip; never the only carrier of the meaning (AC-UX-06).</summary>
    public ChipTone Tone { get; private set; }

    /// <summary>The popup's explanation of the state (one or more sentences).</summary>
    public string Details { get; private set; } = "";

    /// <summary>The whole status in one line (tooltip, diagnostics).</summary>
    public string Summary
    {
        get
        {
            var parts = new List<string>(4) { StatusText };
            if (ContinuityText.Length > 0) parts.Add(ContinuityText);
            if (PendingText.Length > 0) parts.Add(PendingText);
            if (FailedText.Length > 0) parts.Add(FailedText);
            return string.Join(" · ", parts);
        }
    }

    /// <summary>Takes the latest frame (UI thread, 4 Hz; never per telemetry tick).</summary>
    public void ApplyFrame(RaceControlFrame? frame)
    {
        _frame = frame ?? RaceControlFrame.Empty;
        Recompute();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void Recompute()
    {
        var f = _frame;
        var h = f.History;
        var rec = f.Recording;
        bool hasTimeline = h != null && h.Timeline.TimelineId != Guid.Empty;

        // Writing now (the history's runtime is the truth; the switch is the user's wish)
        MemoryOnlyReason = MemoryOnlyReason.None;
        if (hasTimeline && rec.State == RecordingState.Recording)
        {
            Indicator = RecordingIndicator.Recording;
            IndicatorSign = RecordingSign.Dot;
            StatusText = RecordingText;
            Tone = ChipTone.Good;
        }
        else if (hasTimeline && rec.State == RecordingState.MemoryOnly)
        {
            Indicator = RecordingIndicator.MemoryOnly;
            IndicatorSign = RecordingSign.Warning;
            MemoryOnlyReason = rec.MemoryOnlyReason;
            StatusText = MemoryOnlyPrefix + ReasonText(rec.MemoryOnlyReason);
            // A non-live race is never written by design (D-13): not an alarm
            Tone = rec.MemoryOnlyReason == MemoryOnlyReason.NotLiveSpace ? ChipTone.Neutral : ChipTone.Warning;
        }
        else if (IsRecordingRequested)
        {
            Indicator = RecordingIndicator.Waiting;
            IndicatorSign = RecordingSign.None;
            StatusText = hasTimeline ? WaitingText : WaitingNoRaceText;
            Tone = ChipTone.Neutral;
        }
        else
        {
            Indicator = RecordingIndicator.Off;
            IndicatorSign = RecordingSign.Circle;
            StatusText = OffText;
            Tone = ChipTone.Neutral;
        }

        // What happened to the timeline (06 §14.4, §14.5)
        Continuity = RecordingContinuity.None;
        ContinuityText = "";
        ContinuationGapSeconds = double.NaN;
        ContinuationReason = GapReason.Unknown;
        if (hasTimeline)
        {
            var status = h!.Timeline.Status;
            if (status == TimelineStatus.Recovered)
            {
                Continuity = RecordingContinuity.Recovered;
                ContinuityText = RecoveredText;
            }
            else if (status == TimelineStatus.Closed)
            {
                Continuity = RecordingContinuity.Closed;
                bool written = Indicator == RecordingIndicator.Recording || h.Runtime.DurableSeq > 0;
                ContinuityText = written ? ClosedSavedText : ClosedMemoryText;
            }
            else if (ContinuationGap(h) is { } gap)
            {
                Continuity = RecordingContinuity.Continued;
                ContinuationReason = gap.Reason;
                ContinuationGapSeconds = double.IsFinite(gap.From) && double.IsFinite(gap.To) ? Math.Max(0, gap.To - gap.From) : double.NaN;
                ContinuityText = ContinuedPrefix + StrategyText.Duration(ContinuationGapSeconds);
            }
        }

        // Marks not on disk (06 §14.2): counted only while recording is wanted, as the composer does (AC-M-20)
        int pending = 0, failed = 0;
        if (hasTimeline && rec.State != RecordingState.Off && !f.Observations.IsDefault)
            foreach (var o in f.Observations)
            {
                if (o.Durability == DurabilityState.Pending) pending++;
                else if (o.Durability == DurabilityState.Failed) failed++;
            }
        PendingMarks = pending;
        FailedMarks = failed;
        PendingText = pending == 0 ? "" : MarksText(pending, "не сохранена", "не сохранены") + " · ждут записи на диск";
        FailedText = failed == 0 ? "" : MarksText(failed, "не записана", "не записаны") + " · ошибка записи, только в памяти";
        if (failed > 0) Tone = ChipTone.Bad;
        else if (pending > 0 && Tone == ChipTone.Good) Tone = ChipTone.Warning;

        Details = DetailsText();
    }

    private string DetailsText()
    {
        string state = Indicator switch
        {
            RecordingIndicator.Recording => "История этой гонки пишется на диск.",
            RecordingIndicator.MemoryOnly => MemoryOnlyReason == MemoryOnlyReason.NotLiveSpace
                ? "Эта гонка не живая: её история ведётся только в памяти и на диск не пишется."
                : "Запись на диск невозможна (" + ReasonText(MemoryOnlyReason) + "): история продолжается в памяти, повтор записи — не чаще раза в 30 с.",
            RecordingIndicator.Waiting => _frame.History is { } h && h.Timeline.TimelineId != Guid.Empty
                ? "Запись включена, но на диск ещё ничего не записано."
                : "Запись включена: история начнёт писаться, когда появится живая гонка.",
            _ => "Запись выключена: история ведётся только в памяти и пропадёт при закрытии ApexHUD.",
        };
        string continuity = Continuity switch
        {
            RecordingContinuity.Recovered => " Сохранённая гонка восстановлена после перезапуска ApexHUD; она продолжится, когда появится та же гонка. Время без наблюдения — разрыв.",
            RecordingContinuity.Continued => ContinuationReason == GapReason.ProcessRestart
                ? " Сохранённая гонка восстановлена после перезапуска ApexHUD и продолжена; разрыв без наблюдения — " + StrategyText.Duration(ContinuationGapSeconds) + "."
                : " Гонка закрывалась и продолжена; разрыв без наблюдения — " + StrategyText.Duration(ContinuationGapSeconds) + ".",
            RecordingContinuity.Closed => " Гонка закрыта; закрытие не удаляет историю.",
            _ => "",
        };
        return state + continuity;
    }

    /// <summary>The reason of «только память» in words (06 §14.3, 05 §13).</summary>
    public static string ReasonText(MemoryOnlyReason reason) => reason switch
    {
        MemoryOnlyReason.DiskFull => "нет места на диске",
        MemoryOnlyReason.AccessDenied => "нет доступа к папке",
        MemoryOnlyReason.IoError => "ошибка записи",
        MemoryOnlyReason.SizeLimit => "журнал гонки достиг 2 ГиБ",
        MemoryOnlyReason.UnsupportedJournalVersion => "журнал новой версии, только просмотр",
        MemoryOnlyReason.NotLiveSpace => "не живая гонка, не пишется",
        _ => "причина неизвестна",
    };

    /// <summary>
    /// The gap a saved timeline continued after (06 §14.4, §14.5): the latest <see cref="GapReason.ProcessRestart"/>, or a
    /// <see cref="GapReason.SourceChanged"/> with both bounds known — the continuation gap of a closed timeline
    /// (TimelineRouter writes it from the last session time to the first new frame). The marker of a source switch
    /// itself has no end (NaN) and is not a continuation.
    /// </summary>
    public static GapPeriod? ContinuationGap(RaceHistoryState history)
    {
        var gaps = history.Gaps;
        for (int i = gaps.Count - 1; i >= 0; i--)
        {
            var g = gaps[i];
            if (g.Reason == GapReason.ProcessRestart) return g;
            if (g.Reason == GapReason.SourceChanged && double.IsFinite(g.From) && double.IsFinite(g.To)) return g;
        }
        return null;
    }

    private static string MarksText(int n, string one, string many) =>
        n.ToString(System.Globalization.CultureInfo.InvariantCulture) + " "
        + StrategyText.Plural(n, "отметка", "отметки", "отметок") + " " + (n % 10 == 1 && n % 100 != 11 ? one : many);
}
