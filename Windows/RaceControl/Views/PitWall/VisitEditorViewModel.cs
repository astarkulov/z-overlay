using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text;
using System.Windows.Input;
using ApexHUD.Core.RaceControl.Contracts;

namespace ApexHUD.Windows.RaceControl.Views.PitWall;

/// <summary>A pit visit of an entry: what a mark is bound to (04 §6.1 — to the visit, not to the time).</summary>
public readonly record struct VisitKey(int EntryId, int VisitNumber)
{
    public bool IsValid => EntryId >= 0 && VisitNumber >= 1;
}

/// <summary>Open second step of a mark (10 §5.3): 2 tyres, wheels, repair, partial. Esc cancels it.</summary>
public enum MarkStep : byte
{
    None = 0,
    TwoTyres = 1,
    Wheels = 2,
    Repair = 3,
    Partial = 4,
}

/// <summary>What the editor needs from the Pit Wall: the current marks of a visit and the one way to change them.</summary>
internal interface IVisitMarkCommitter
{
    /// <summary>Effective marks of the visit (local accepted commands over the frame); default when the visit has none.</summary>
    ObservationMarks MarksOf(VisitKey visit);

    /// <summary>
    /// Turns the new marks of the visit into one <see cref="RaceCommand"/> through <see cref="IRaceCommandSink"/>
    /// (add, correct or retract). False when the queue refused it: nothing changed, the error is shown (10 §5.3).
    /// </summary>
    bool Commit(VisitKey visit, ObservationMarks marks);

    /// <summary>Any click or key of the editor (10 §5.2: focus does not move by itself 1.5 s after input).</summary>
    void NoteInput();

    /// <summary>The second step opened or closed (focus does not move while it is open, 10 §5.2).</summary>
    void StepChanged();
}

/// <summary>
/// The mark panel of one visit (10 §5.3, 09 §6.7): buttons PW-01…PW-10, keys 1…0, second steps for 2 tyres (PW-03),
/// wheels (PW-04), repair (PW-08) and a partial observation (PW-09). The same panel serves the focused queue card and
/// "Изменить / Дополнить / Отметить" of a past visit (10 §5.4). Every public method is one user action; a finished
/// action becomes one command, so the action counts of 10 §8 (UX-02, UX-03) are counted in calls.
/// <para>Rules (04 §6.2, 10 §5.3): «Поднимали» is not «4 шины» — PW-01 records only that the car was jacked up;
/// tyre marks PW-02…PW-05 exclude each other (the new one replaces the old, the old goes to the undo stack); PW-10
/// replaces everything; the rest add up. Pressing a mark that is set takes it off. «Не меняли» is written only by PW-05,
/// «Пропущено» only by PW-10: a visit without marks stays «не наблюдался».</para>
/// </summary>
public sealed class VisitEditorViewModel : INotifyPropertyChanged
{
    /// <summary>Hint of the tyre group (09 §6.7, 04 §6.2).</summary>
    public const string JackedUpHint = "«Поднимали» не значит «4 шины»";

    /// <summary>Hint for a visit without marks (10 §5.4, 07 §5.4): «не видели ≠ не делали».</summary>
    public const string UnobservedHint =
        "Без отметок визит станет «не наблюдался»: возраст шин после него — диапазон «a–b» или «≥ n», а не продолжение старого счёта.";

    private readonly IVisitMarkCommitter _owner;
    private VisitKey? _target;
    private MarkStep _step;
    private WheelSet _draftWheels;
    private ObservationKindSet _draftOthers;

    internal VisitEditorViewModel(IVisitMarkCommitter owner, VisitKey? target = null)
    {
        _owner = owner;
        _target = target;
        // Commands for the view: each Execute is exactly one call of the method below (one user action)
        PressCommand = new RelayCommand(p => { if (Parse<ObservationKind>(p) is { } k) Press(k); });
        TwoTyresCommand = new RelayCommand(p => { if (Parse<TwoTyrePreset>(p) is { } t) ChooseTwoTyres(t); });
        WheelCommand = new RelayCommand(p => { if (Parse<WheelSet>(p) is { } w) ToggleWheel(w); });
        RepairCommand = new RelayCommand(p => { if (Parse<RepairKind>(p) is { } r) ChooseRepair(r); });
        PartialSeenCommand = new RelayCommand(p => { if (Parse<ObservationKind>(p) is { } k) TogglePartialSeen(k); });
        EnterCommand = new RelayCommand(_ => Enter());
        EscapeCommand = new RelayCommand(_ => Escape());
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>A mark button PW-01…PW-10; parameter: <see cref="ObservationKind"/> or its name.</summary>
    public ICommand PressCommand { get; }

    /// <summary>A PW-03 preset; parameter: <see cref="TwoTyrePreset"/> or its name.</summary>
    public ICommand TwoTyresCommand { get; }

    /// <summary>A wheel chip FL / FR / RL / RR; parameter: a single <see cref="WheelSet"/> wheel or its name.</summary>
    public ICommand WheelCommand { get; }

    /// <summary>A PW-08 kind in the open step; parameter: <see cref="RepairKind"/> or its name.</summary>
    public ICommand RepairCommand { get; }

    /// <summary>Refuel / driver / repair seen in the open partial step; parameter: <see cref="ObservationKind"/> or its name.</summary>
    public ICommand PartialSeenCommand { get; }

    /// <summary>«Записать · Enter» of a second step.</summary>
    public ICommand EnterCommand { get; }

    /// <summary>«Отмена · Esc» of a second step.</summary>
    public ICommand EscapeCommand { get; }

    private static T? Parse<T>(object? p) where T : struct, Enum =>
        p is T v ? v : p is string s && Enum.TryParse<T>(s, out var parsed) ? parsed : null;

    /// <summary>The visit the marks go to; null — no card in focus (keys do nothing).</summary>
    public VisitKey? Target => _target;

    /// <summary>Effective marks of the target.</summary>
    public ObservationMarks Marks => _target is { } t ? _owner.MarksOf(t) : default;

    public bool HasMarks => Marks.Kinds != ObservationKindSet.None;

    /// <summary>Open second step; <see cref="MarkStep.None"/> when none.</summary>
    public MarkStep Step => _step;

    public bool IsStepOpen => _step != MarkStep.None;

    /// <summary>Wheels chosen in the open wheels or partial step (not written until Enter).</summary>
    public WheelSet DraftWheels => _draftWheels;

    /// <summary>Refuel / driver / repair seen in the open partial step.</summary>
    public ObservationKindSet DraftOthers => _draftOthers;

    /// <summary>Text of the marks for a card, the history and the confirmation; «не наблюдался» without marks.</summary>
    public string MarksText => HasMarks ? Describe(Marks) : "не наблюдался";

    public bool IsOn(ObservationKind kind) => Marks.Has(kind);

    // Button states for the view (09 §6.7: a pressed button is Manual with ✓)
    public bool JackedUpOn => IsOn(ObservationKind.JackedUp);
    public bool FourTyresOn => IsOn(ObservationKind.FourTyres);
    public bool TwoTyresOn => IsOn(ObservationKind.TwoTyres);
    public bool WheelsOn => IsOn(ObservationKind.Wheels);
    public bool NotChangedOn => IsOn(ObservationKind.TyresNotChanged);
    public bool RefuelOn => IsOn(ObservationKind.RefuelSeen);
    public bool DriverOn => IsOn(ObservationKind.DriverChangeSeen);
    public bool RepairOn => IsOn(ObservationKind.RepairSeen);
    public bool PartialOn => IsOn(ObservationKind.Partial);
    public bool MissedOn => IsOn(ObservationKind.Missed);

    /// <summary>Wheels lit on the FL / FR / RL / RR chips: the draft of an open wheels or partial step, else the PW-04 wheels.</summary>
    public WheelSet ShownWheels => _step is MarkStep.Wheels or MarkStep.Partial
        ? _draftWheels
        : Marks is var m && m.Has(ObservationKind.Wheels) ? m.Wheels : WheelSet.None;

    public bool FrontLeftOn => (ShownWheels & WheelSet.FrontLeft) != 0;
    public bool FrontRightOn => (ShownWheels & WheelSet.FrontRight) != 0;
    public bool RearLeftOn => (ShownWheels & WheelSet.RearLeft) != 0;
    public bool RearRightOn => (ShownWheels & WheelSet.RearRight) != 0;

    // PW-03 presets and PW-08 kinds as written
    public bool LeftOn => Marks is var m && m.Has(ObservationKind.TwoTyres) && m.TwoTyres == TwoTyrePreset.Left;
    public bool RightOn => Marks is var m && m.Has(ObservationKind.TwoTyres) && m.TwoTyres == TwoTyrePreset.Right;
    public bool FrontOn => Marks is var m && m.Has(ObservationKind.TwoTyres) && m.TwoTyres == TwoTyrePreset.Front;
    public bool RearOn => Marks is var m && m.Has(ObservationKind.TwoTyres) && m.TwoTyres == TwoTyrePreset.Rear;
    public bool RepairQuickOn => Marks is var m && m.Has(ObservationKind.RepairSeen) && m.Repair == RepairKind.Quick;
    public bool RepairLongOn => Marks is var m && m.Has(ObservationKind.RepairSeen) && m.Repair == RepairKind.Long;

    // The open partial step's draft of refuel / driver / repair seen
    public bool DraftRefuelOn => (_draftOthers & ObservationKindSet.RefuelSeen) != 0;
    public bool DraftDriverOn => (_draftOthers & ObservationKindSet.DriverChangeSeen) != 0;
    public bool DraftRepairOn => (_draftOthers & ObservationKindSet.RepairSeen) != 0;

    public bool StepTwoTyres => _step == MarkStep.TwoTyres;
    public bool StepWheels => _step == MarkStep.Wheels;
    public bool StepRepair => _step == MarkStep.Repair;
    public bool StepPartial => _step == MarkStep.Partial;

    /// <summary>Caption of the open step with its keys (10 §5.3, §9).</summary>
    public string StepText => _step switch
    {
        MarkStep.TwoTyres => "2 шины: 1 левые · 2 правые · 3 перед · 4 зад · Esc отмена",
        MarkStep.Wheels => "Колёса: 1 FL · 2 FR · 3 RL · 4 RR, затем Enter · выбрано: " + WheelsText(_draftWheels, "нет"),
        MarkStep.Repair => "Ремонт: 1 быстрый · 2 долгий · Enter без уточнения · Esc отмена",
        MarkStep.Partial => "Частично — отметьте увиденное: 1 FL · 2 FR · 3 RL · 4 RR · 6 заправка · 7 пилот · 8 ремонт, затем Enter. " +
                            "Остальное — «неизвестно». Выбрано: " + PartialDraftText(),
        _ => "",
    };

    // ------------------------------------------------------------------ actions (one call = one user action)

    /// <summary>
    /// A mark button or its key (1…0 → PW-01…PW-10). PW-03, PW-04, PW-08 and PW-09 open their second step; the others
    /// are written at once. Pressing a set mark takes it off. False when there is no target or the queue refused.
    /// </summary>
    public bool Press(ObservationKind kind)
    {
        _owner.NoteInput();
        if (_target is not { } t) return false;
        var m = _owner.MarksOf(t);
        switch (kind)
        {
            case ObservationKind.TwoTyres:
                OpenStep(MarkStep.TwoTyres, WheelSet.None, ObservationKindSet.None);
                return true;
            case ObservationKind.Wheels:
                OpenStep(MarkStep.Wheels, m.Has(ObservationKind.Wheels) ? m.Wheels : WheelSet.None, ObservationKindSet.None);
                return true;
            case ObservationKind.RepairSeen:
                OpenStep(MarkStep.Repair, WheelSet.None, ObservationKindSet.None);
                return true;
            case ObservationKind.Partial:
                OpenStep(MarkStep.Partial, m.Has(ObservationKind.Partial) ? m.Wheels : WheelSet.None,
                    m.Has(ObservationKind.Partial) ? m.Kinds & PartialOthers : ObservationKindSet.None);
                return true;
            case ObservationKind.None:
                return false;
        }
        CloseStep();
        return Write(t, Toggle(m, kind));
    }

    /// <summary>A PW-03 preset: from the open step or from the inline presets of the focused card. Same preset again takes it off.</summary>
    public bool ChooseTwoTyres(TwoTyrePreset preset)
    {
        _owner.NoteInput();
        if (_target is not { } t || preset == TwoTyrePreset.None || !Enum.IsDefined(preset)) return false;
        CloseStep();
        var m = _owner.MarksOf(t);
        if (m.Has(ObservationKind.TwoTyres) && m.TwoTyres == preset)
            return Write(t, Without(m, ObservationKindSet.TwoTyres));
        var n = WithTyreKind(m, ObservationKindSet.TwoTyres) with { TwoTyres = preset };
        return Write(t, n);
    }

    /// <summary>
    /// A wheel chip of the focused card (FL, FR, RL, RR): toggles that wheel of PW-04 and writes at once — one action per
    /// wheel (10 §8 UX-02, 04 §6.1). Inside the open wheels or partial step it only changes the draft.
    /// </summary>
    public bool ToggleWheel(WheelSet wheel)
    {
        _owner.NoteInput();
        if (_target is not { } t || !IsSingleWheel(wheel)) return false;
        if (_step is MarkStep.Wheels or MarkStep.Partial)
        {
            _draftWheels ^= wheel;
            Raise(nameof(DraftWheels), nameof(StepText), nameof(ShownWheels),
                nameof(FrontLeftOn), nameof(FrontRightOn), nameof(RearLeftOn), nameof(RearRightOn));
            return true;
        }
        var m = _owner.MarksOf(t);
        var wheels = (m.Has(ObservationKind.Wheels) ? m.Wheels : WheelSet.None) ^ wheel;
        return Write(t, wheels == WheelSet.None
            ? Without(m, ObservationKindSet.Wheels)
            : WithTyreKind(m, ObservationKindSet.Wheels) with { Wheels = wheels });
    }

    /// <summary>PW-08 repair kind in the open step; <see cref="RepairKind.Unspecified"/> is Enter. Same kind again takes it off.</summary>
    public bool ChooseRepair(RepairKind repair)
    {
        _owner.NoteInput();
        if (_target is not { } t || !Enum.IsDefined(repair)) return false;
        CloseStep();
        var m = _owner.MarksOf(t);
        if (m.Has(ObservationKind.RepairSeen) && m.Repair == repair)
            return Write(t, Without(m, ObservationKindSet.RepairSeen));
        var n = WithoutMissed(m);
        n = n with { Kinds = n.Kinds | ObservationKindSet.RepairSeen, Repair = repair };
        return Write(t, n);
    }

    /// <summary>In the open partial step: refuel, driver change or repair seen (keys 6, 7, 8).</summary>
    public bool TogglePartialSeen(ObservationKind kind)
    {
        _owner.NoteInput();
        if (_step != MarkStep.Partial) return false;
        var bit = KindBit(kind);
        if ((bit & PartialOthers) == 0) return false;
        _draftOthers ^= bit;
        Raise(nameof(DraftOthers), nameof(StepText), nameof(DraftRefuelOn), nameof(DraftDriverOn), nameof(DraftRepairOn));
        return true;
    }

    /// <summary>Digit key 0…9 (10 §9): main level → PW-01…PW-10; in a second step → its choices 1…4 (6, 7, 8 in partial).</summary>
    public bool PressDigit(int digit)
    {
        if (digit is < 0 or > 9) return false;
        switch (_step)
        {
            case MarkStep.TwoTyres:
                if (digit is >= 1 and <= 4) return ChooseTwoTyres((TwoTyrePreset)digit);
                _owner.NoteInput();
                return false;
            case MarkStep.Wheels:
                if (digit is >= 1 and <= 4) return ToggleWheel(WheelOfDigit(digit));
                _owner.NoteInput();
                return false;
            case MarkStep.Repair:
                if (digit is 1 or 2) return ChooseRepair((RepairKind)digit);
                _owner.NoteInput();
                return false;
            case MarkStep.Partial:
                if (digit is >= 1 and <= 4) return ToggleWheel(WheelOfDigit(digit));
                if (digit is 6 or 7 or 8) return TogglePartialSeen((ObservationKind)digit);
                _owner.NoteInput();
                return false;
        }
        return Press(digit == 0 ? ObservationKind.Missed : (ObservationKind)digit);
    }

    /// <summary>Enter: finishes the wheels, repair or partial step (10 §5.3).</summary>
    public bool Enter()
    {
        _owner.NoteInput();
        if (_target is not { } t) return false;
        var m = _owner.MarksOf(t);
        switch (_step)
        {
            case MarkStep.Wheels:
            {
                var wheels = _draftWheels;
                CloseStep();
                return Write(t, wheels == WheelSet.None
                    ? Without(m, ObservationKindSet.Wheels)
                    : WithTyreKind(m, ObservationKindSet.Wheels) with { Wheels = wheels });
            }
            case MarkStep.Repair:
                return ChooseRepair(RepairKind.Unspecified);
            case MarkStep.Partial:
            {
                // Only what was seen is written; the tyre part becomes the seen wheels, the rest stays unknown (04 §6.1 PW-09)
                var wheels = _draftWheels;
                var others = _draftOthers;
                CloseStep();
                var n = WithoutMissed(m);
                n = n with
                {
                    Kinds = (n.Kinds & ~(ObservationMarks.ExclusiveTyreKinds | PartialOthers)) | ObservationKindSet.Partial | others,
                    TwoTyres = TwoTyrePreset.None,
                    Wheels = wheels,
                    Repair = (others & ObservationKindSet.RepairSeen) != 0 ? n.Repair : RepairKind.Unspecified,
                };
                return Write(t, n);
            }
            case MarkStep.TwoTyres:
                CloseStep();
                return true;
        }
        return false;
    }

    /// <summary>Esc: cancels the open second step (10 §5.3, §9). False when no step was open.</summary>
    public bool Escape()
    {
        if (_step == MarkStep.None) return false;
        _owner.NoteInput();
        CloseStep();
        return true;
    }

    // ------------------------------------------------------------------ owner side

    /// <summary>Points the panel at another visit; an open step is closed (its draft belonged to the old visit).</summary>
    internal void Retarget(VisitKey? target)
    {
        if (_target == target) return;
        _target = target;
        CloseStep();
        Refresh();
    }

    /// <summary>The marks of the target may have changed (frame or command): re-reads every button state.</summary>
    internal void Refresh() => Raise(
        nameof(Target), nameof(Marks), nameof(HasMarks), nameof(MarksText),
        nameof(JackedUpOn), nameof(FourTyresOn), nameof(TwoTyresOn), nameof(WheelsOn), nameof(NotChangedOn),
        nameof(RefuelOn), nameof(DriverOn), nameof(RepairOn), nameof(PartialOn), nameof(MissedOn),
        nameof(ShownWheels), nameof(FrontLeftOn), nameof(FrontRightOn), nameof(RearLeftOn), nameof(RearRightOn),
        nameof(LeftOn), nameof(RightOn), nameof(FrontOn), nameof(RearOn), nameof(RepairQuickOn), nameof(RepairLongOn));

    // ------------------------------------------------------------------ rules of 10 §5.3

    private const ObservationKindSet PartialOthers =
        ObservationKindSet.RefuelSeen | ObservationKindSet.DriverChangeSeen | ObservationKindSet.RepairSeen;

    private static ObservationKindSet KindBit(ObservationKind kind) =>
        kind == ObservationKind.None ? ObservationKindSet.None : (ObservationKindSet)(1 << (int)kind);

    /// <summary>A one-action mark (PW-01, 02, 05, 06, 07, 10) pressed: on → off, off → on with the compatibility rules.</summary>
    internal static ObservationMarks Toggle(ObservationMarks m, ObservationKind kind)
    {
        var bit = KindBit(kind);
        if (m.Has(kind)) return Without(m, bit);
        return kind switch
        {
            // «Пропущено» replaces everything (10 §5.3)
            ObservationKind.Missed => new ObservationMarks { Kinds = ObservationKindSet.Missed },
            ObservationKind.FourTyres or ObservationKind.TyresNotChanged => WithTyreKind(m, bit),
            _ => AddKind(WithoutMissed(m), bit),
        };
    }

    private static ObservationMarks AddKind(ObservationMarks m, ObservationKindSet bit) => m with { Kinds = m.Kinds | bit };

    /// <summary>Sets one exclusive tyre mark: the other tyre marks and their details go (10 §5.3); PW-01 stays.</summary>
    private static ObservationMarks WithTyreKind(ObservationMarks m, ObservationKindSet tyreKind)
    {
        var n = WithoutMissed(m);
        return n with
        {
            Kinds = (n.Kinds & ~ObservationMarks.ExclusiveTyreKinds) | tyreKind,
            TwoTyres = TwoTyrePreset.None,
            // The wheels of a partial observation are its tyre part: a full tyre mark replaces them
            Wheels = WheelSet.None,
        };
    }

    private static ObservationMarks WithoutMissed(ObservationMarks m) =>
        m.Has(ObservationKind.Missed) ? default : m;

    /// <summary>Takes marks off together with the details only they use.</summary>
    private static ObservationMarks Without(ObservationMarks m, ObservationKindSet bits)
    {
        var kinds = m.Kinds & ~bits;
        return new ObservationMarks
        {
            Kinds = kinds,
            TwoTyres = (kinds & ObservationKindSet.TwoTyres) != 0 ? m.TwoTyres : TwoTyrePreset.None,
            Wheels = (kinds & (ObservationKindSet.Wheels | ObservationKindSet.Partial)) != 0 ? m.Wheels : WheelSet.None,
            Repair = (kinds & ObservationKindSet.RepairSeen) != 0 ? m.Repair : RepairKind.Unspecified,
        };
    }

    private bool Write(VisitKey visit, ObservationMarks marks)
    {
        bool ok = _owner.Commit(visit, marks);
        Refresh();
        return ok;
    }

    private void OpenStep(MarkStep step, WheelSet wheels, ObservationKindSet others)
    {
        _step = step;
        _draftWheels = wheels;
        _draftOthers = others;
        RaiseStep();
        _owner.StepChanged();
    }

    private void CloseStep()
    {
        if (_step == MarkStep.None) return;
        _step = MarkStep.None;
        _draftWheels = WheelSet.None;
        _draftOthers = ObservationKindSet.None;
        RaiseStep();
        _owner.StepChanged();
    }

    private void RaiseStep() => Raise(nameof(Step), nameof(IsStepOpen), nameof(StepTwoTyres), nameof(StepWheels),
        nameof(StepRepair), nameof(StepPartial), nameof(StepText), nameof(DraftWheels), nameof(DraftOthers),
        nameof(ShownWheels), nameof(FrontLeftOn), nameof(FrontRightOn), nameof(RearLeftOn), nameof(RearRightOn),
        nameof(DraftRefuelOn), nameof(DraftDriverOn), nameof(DraftRepairOn));

    private static bool IsSingleWheel(WheelSet w) =>
        w is WheelSet.FrontLeft or WheelSet.FrontRight or WheelSet.RearLeft or WheelSet.RearRight;

    private static WheelSet WheelOfDigit(int digit) => digit switch
    {
        1 => WheelSet.FrontLeft,
        2 => WheelSet.FrontRight,
        3 => WheelSet.RearLeft,
        _ => WheelSet.RearRight,
    };

    private string PartialDraftText()
    {
        var sb = new StringBuilder();
        sb.Append(_draftWheels == WheelSet.None ? "колёса —" : "сменили " + WheelsText(_draftWheels, ""));
        if ((_draftOthers & ObservationKindSet.RefuelSeen) != 0) sb.Append(" · заправка");
        if ((_draftOthers & ObservationKindSet.DriverChangeSeen) != 0) sb.Append(" · пилот");
        if ((_draftOthers & ObservationKindSet.RepairSeen) != 0) sb.Append(" · ремонт");
        return sb.ToString();
    }

    // ------------------------------------------------------------------ texts

    /// <summary>Wheel names in the order FL FR RL RR.</summary>
    public static string WheelsText(WheelSet wheels, string none)
    {
        if (wheels == WheelSet.None) return none;
        var parts = new List<string>(4);
        if ((wheels & WheelSet.FrontLeft) != 0) parts.Add("FL");
        if ((wheels & WheelSet.FrontRight) != 0) parts.Add("FR");
        if ((wheels & WheelSet.RearLeft) != 0) parts.Add("RL");
        if ((wheels & WheelSet.RearRight) != 0) parts.Add("RR");
        return string.Join(" ", parts);
    }

    /// <summary>
    /// Marks in words (04 §6.1): «4 шины», «2 шины: левые», «пропущено». PW-01 without a tyre mark reads
    /// «поднимали · шины: возможно меняли» — never «4 шины» (04 §6.2). Empty marks: «не наблюдался».
    /// </summary>
    public static string Describe(ObservationMarks m)
    {
        if (m.Kinds == ObservationKindSet.None) return "не наблюдался";
        if (m.Has(ObservationKind.Missed)) return "пропущено · стоянку не видели";
        var parts = new List<string>(6);
        if (m.Has(ObservationKind.JackedUp))
        {
            parts.Add("поднимали");
            if ((m.Kinds & ObservationMarks.ExclusiveTyreKinds) == 0) parts.Add("шины: возможно меняли");
        }
        if (m.Has(ObservationKind.FourTyres)) parts.Add("4 шины");
        if (m.Has(ObservationKind.TwoTyres))
            parts.Add("2 шины: " + m.TwoTyres switch
            {
                TwoTyrePreset.Left => "левые",
                TwoTyrePreset.Right => "правые",
                TwoTyrePreset.Front => "перед",
                TwoTyrePreset.Rear => "зад",
                _ => "?",
            });
        if (m.Has(ObservationKind.Wheels)) parts.Add("колёса " + WheelsText(m.Wheels, "?"));
        if (m.Has(ObservationKind.TyresNotChanged)) parts.Add("шины не меняли");
        if (m.Has(ObservationKind.Partial))
            parts.Add(m.Wheels == WheelSet.None
                ? "частично: шины ?"
                : "частично: сменили " + WheelsText(m.Wheels, "") + ", остальное ?");
        if (m.Has(ObservationKind.RefuelSeen)) parts.Add("заправка");
        if (m.Has(ObservationKind.DriverChangeSeen)) parts.Add("пилот");
        if (m.Has(ObservationKind.RepairSeen))
            parts.Add(m.Repair switch
            {
                RepairKind.Quick => "ремонт быстрый",
                RepairKind.Long => "ремонт долгий",
                _ => "ремонт",
            });
        return string.Join(" · ", parts);
    }

    private void Raise(params string[] names)
    {
        var h = PropertyChanged;
        if (h == null) return;
        foreach (var n in names) h(this, new PropertyChangedEventArgs(n));
    }
}
