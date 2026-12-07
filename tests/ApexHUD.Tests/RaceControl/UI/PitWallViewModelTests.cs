using System.Collections.Immutable;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using WpfPath = System.Windows.Shapes.Path;
using ApexHUD.Core.Diagnostics;
using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.Telemetry.TrackMap;
using ApexHUD.Core.Theme;
using ApexHUD.Windows.RaceControl.Shell;
using ApexHUD.Windows.RaceControl.Views.PitWall;

namespace ApexHUD.Tests.RaceControl.UI;

/// <summary>
/// Pit Wall S-04 (UI-03): T-UI-06 — action counts of a mark (10 §8 UX-02, UX-03; AC-UX-02, AC-UX-10); T-UI-07 — queue
/// focus (UX-15), undo and redo (UX-04), a refused command, the rules «поднимали ≠ 4 шины» and «не видели ≠ не делали»,
/// durability signs (06 §14.2, AC-M-20), «—» for unknown; SC-08 (UI) — add, correct, retract, reinstate go through
/// <see cref="IRaceCommandSink"/> only. HistoryEngine (HIST-03) is not wired yet: a fake sink records the commands.
/// <para>
/// Layers (DL-024): view-model logic and pure geometry run without WPF windows; the view is built on an STA thread and
/// laid out at a fixed literal size without a window or a monitor. Expected values are literals from 04 §6, 10 §5, §8,
/// 09 §6.7 or hand computations written next to them — never the output of the code under test.
/// </para>
/// <para>
/// Action counting: every public call of <see cref="PitWallViewModel"/> / <see cref="VisitEditorViewModel"/> the test
/// makes is one user action (a click or a key): that is how the view wires them (one Command or one key handler each).
/// </para>
/// </summary>
public class PitWallViewModelTests
{
    // ================================================================== fixtures (synthetic data only)

    private sealed class FakeSink : IRaceCommandSink
    {
        public readonly List<RaceCommand> Accepted = new();
        public int Attempts;
        public bool Refuse;

        public bool TryEnqueue(RaceCommand command)
        {
            Attempts++;
            command.Validate(); // a command the UI sends always obeys the contract (10 §5.3 rules)
            if (Refuse) return false;
            Accepted.Add(command);
            return true;
        }
    }

    /// <summary>Clock under test control: timestamps in ticks (10⁷ per second) and a UTC time.</summary>
    private sealed class ManualClock : TimeProvider
    {
        private long _ticks = 50_000_000;
        private DateTimeOffset _utc = new(2026, 1, 1, 11, 12, 27, TimeSpan.Zero);
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public override DateTimeOffset GetUtcNow() => _utc;
        public void Advance(double seconds)
        {
            long d = (long)Math.Round(seconds * TimeSpan.TicksPerSecond);
            _ticks += d;
            _utc = _utc.AddTicks(d);
        }
    }

    private static Guid Id(int n) => new($"00000000-0000-0000-0000-{n:D12}");

    private static (PitWallViewModel Vm, FakeSink Sink, ManualClock Clock) Make()
    {
        var sink = new FakeSink();
        var clock = new ManualClock();
        int next = 0;
        var vm = new PitWallViewModel(sink, clock, () => Id(++next), TimeZoneInfo.Utc);
        return (vm, sink, clock);
    }

    private static RowModel Row(int entryId, string number, ValueCell? typical = null, uint color = 0x3399FF) => new()
    {
        EntryId = entryId,
        CarIdx = entryId,
        CarNumber = number,
        TeamName = "Team " + number,
        ClassName = "GT3",
        CarName = "Car X",
        ClassColorRgb = color,
        TypicalStationary = typical ?? ValueCell.Unknown,
    };

    private static ObservationCard Card(int entryId, int visit, CardPhase phase, double entry = 100, double stall = double.NaN,
        int priority = 20, PriorityReasons reasons = PriorityReasons.SameClass) => new()
    {
        EntryId = entryId,
        VisitNumber = visit,
        Phase = phase,
        EntryTime = entry,
        StallStart = stall,
        Priority = priority,
        Reasons = reasons,
    };

    private static readonly RowModel[] Rows = [Row(0, "77"), Row(1, "55"), Row(2, "2"), Row(3, "12")];

    private static RaceControlFrame Frame(double t, ObservationCard[] active, ObservationView[]? obs = null,
        ObservationCard[]? more = null, ObservationCard[]? closed = null, RaceHistoryState? history = null, LiveRaceSample? live = null) => new()
    {
        SessionTime = t,
        Rows = [.. Rows],
        Queue = new ObservationQueueView
        {
            Active = [.. active],
            More = more is null ? ImmutableArray<ObservationCard>.Empty : [.. more],
            RecentlyClosed = closed is null ? ImmutableArray<ObservationCard>.Empty : [.. closed],
        },
        Observations = obs is null ? ImmutableArray<ObservationView>.Empty : [.. obs],
        History = history,
        Live = live,
    };

    /// <summary>One car (#77, entry 0) on its 14th visit, in its box: the card is focused automatically.</summary>
    private static (PitWallViewModel Vm, FakeSink Sink, ManualClock Clock, VisitKey Visit) OneCard()
    {
        var (vm, sink, clock) = Make();
        vm.ApplyFrame(Frame(1000, [Card(0, 14, CardPhase.InStall, entry: 980, stall: 990)]));
        return (vm, sink, clock, new VisitKey(0, 14));
    }

    /// <summary>Counts user actions until the first command is accepted.</summary>
    private sealed class Actions(FakeSink sink)
    {
        public int Count;
        public int CommandsBefore = sink.Accepted.Count;
        public void Do(Action action) { Count++; action(); }
        public int Written => sink.Accepted.Count - CommandsBefore;
    }

    // ================================================================== T-UI-06: action counts (10 §8 UX-02, UX-03)

    [Theory]
    [Trait("Test", "T-UI-06")]
    [InlineData(ObservationKind.JackedUp, 1, (ushort)0x0002)]
    [InlineData(ObservationKind.FourTyres, 2, (ushort)0x0004)]
    [InlineData(ObservationKind.TyresNotChanged, 5, (ushort)0x0020)]
    [InlineData(ObservationKind.RefuelSeen, 6, (ushort)0x0040)]
    [InlineData(ObservationKind.DriverChangeSeen, 7, (ushort)0x0080)]
    [InlineData(ObservationKind.Missed, 0, (ushort)0x0400)]
    public void PW_01_02_05_06_07_10_take_one_action(ObservationKind kind, int key, ushort expectedKinds)
    {
        // UX-02: «PW-01, 02, 05, 06, 07, 10 — 1» from a visible card; by the button and by the key 1…0 (10 §5.3)
        var (vm, sink, _, visit) = OneCard();
        var byButton = new Actions(sink);
        byButton.Do(() => vm.PressOnCard(visit, kind));
        Assert.Equal(1, byButton.Count);
        Assert.Equal(1, byButton.Written);
        var add = Assert.IsType<AddObservation>(sink.Accepted[^1]);
        Assert.Equal((ObservationKindSet)expectedKinds, add.Marks.Kinds);
        Assert.Equal(0, add.EntryId);
        Assert.Equal(14, add.VisitNumber);

        var (vm2, sink2, _, _) = OneCard();
        var byKey = new Actions(sink2);
        byKey.Do(() => vm2.PressDigit(key));
        Assert.Equal(1, byKey.Count);
        Assert.Equal(1, byKey.Written);
        Assert.Equal((ObservationKindSet)expectedKinds, Assert.IsType<AddObservation>(sink2.Accepted[^1]).Marks.Kinds);
    }

    [Fact]
    [Trait("Test", "T-UI-06")]
    public void A_click_on_a_card_out_of_focus_is_still_one_action_and_marks_that_car()
    {
        // Two cards: #55 in its box has the focus; a click on «4 шины» of #77 (in the lane) focuses it and marks — 1 action
        var (vm, sink, _) = Make();
        vm.ApplyFrame(Frame(1000, [Card(0, 14, CardPhase.PitLane, priority: 120, reasons: PriorityReasons.Watchlist | PriorityReasons.SameClass),
                                   Card(1, 13, CardPhase.InStall, stall: 995, priority: 50)]));
        Assert.Equal(new VisitKey(1, 13), vm.FocusedVisit);
        var a = new Actions(sink);
        a.Do(() => vm.PressOnCard(new VisitKey(0, 14), ObservationKind.FourTyres));
        Assert.Equal(1, a.Count);
        var add = Assert.IsType<AddObservation>(Assert.Single(sink.Accepted));
        Assert.Equal((0, 14), (add.EntryId, add.VisitNumber));
        Assert.Equal(new VisitKey(0, 14), vm.FocusedVisit);
    }

    [Theory]
    [Trait("Test", "T-UI-06")]
    [InlineData(1, TwoTyrePreset.Left)]
    [InlineData(2, TwoTyrePreset.Right)]
    [InlineData(3, TwoTyrePreset.Front)]
    [InlineData(4, TwoTyrePreset.Rear)]
    public void PW_03_takes_two_actions(int second, TwoTyrePreset expected)
    {
        // UX-02: «PW-03 — 2»: 3, then 1 Левые / 2 Правые / 3 Перед / 4 Зад (10 §5.3)
        var (vm, sink, _, _) = OneCard();
        var a = new Actions(sink);
        a.Do(() => vm.PressDigit(3));
        Assert.Equal(0, a.Written);
        Assert.True(vm.Editor.StepTwoTyres);
        a.Do(() => vm.PressDigit(second));
        Assert.Equal(2, a.Count);
        Assert.Equal(1, a.Written);
        var add = Assert.IsType<AddObservation>(sink.Accepted[^1]);
        Assert.Equal(ObservationKindSet.TwoTyres, add.Marks.Kinds);
        Assert.Equal(expected, add.Marks.TwoTyres);
        Assert.False(vm.Editor.IsStepOpen);
    }

    [Theory]
    [Trait("Test", "T-UI-06")]
    [InlineData(1, RepairKind.Quick)]
    [InlineData(2, RepairKind.Long)]
    public void PW_08_takes_two_actions(int second, RepairKind expected)
    {
        // UX-02: «PW-08 — 2»: 8, then 1 быстрый / 2 долгий; by the buttons the same two clicks
        var (vm, sink, _, visit) = OneCard();
        var a = new Actions(sink);
        a.Do(() => vm.PressDigit(8));
        Assert.Equal(0, a.Written);
        a.Do(() => vm.PressDigit(second));
        Assert.Equal((2, 1), (a.Count, a.Written));
        var add = Assert.IsType<AddObservation>(sink.Accepted[^1]);
        Assert.Equal(ObservationKindSet.RepairSeen, add.Marks.Kinds);
        Assert.Equal(expected, add.Marks.Repair);

        var (vm2, sink2, _, _) = OneCard();
        var b = new Actions(sink2);
        b.Do(() => vm2.PressOnCard(visit, ObservationKind.RepairSeen));
        b.Do(() => vm2.Editor.RepairCommand.Execute(expected.ToString()));
        Assert.Equal((2, 1), (b.Count, b.Written));
    }

    [Fact]
    [Trait("Test", "T-UI-06")]
    public void PW_04_takes_one_action_per_wheel()
    {
        // UX-02 / 04 §6.1: «PW-04 — 1 на колесо»: each wheel chip of the focused card writes at once
        var (vm, sink, _, _) = OneCard();
        var a = new Actions(sink);
        a.Do(() => vm.Editor.ToggleWheel(WheelSet.FrontLeft));
        Assert.Equal((1, 1), (a.Count, a.Written));
        var add = Assert.IsType<AddObservation>(sink.Accepted[^1]);
        Assert.Equal(ObservationKindSet.Wheels, add.Marks.Kinds);
        Assert.Equal(WheelSet.FrontLeft, add.Marks.Wheels);

        a.Do(() => vm.Editor.ToggleWheel(WheelSet.RearRight));
        Assert.Equal((2, 2), (a.Count, a.Written));
        var corr = Assert.IsType<CorrectObservation>(sink.Accepted[^1]);
        Assert.Equal(add.ObservationId, corr.ObservationId);
        Assert.Equal((WheelSet)(1 | 8), corr.Marks.Wheels); // FL = 1, RR = 8 (PitSvFlags bit order)

        // By the keys: 4, then the wheels, Enter (10 §5.3 «1 на колесо + Enter»)
        var (vm2, sink2, _, _) = OneCard();
        var k = new Actions(sink2);
        k.Do(() => vm2.PressDigit(4));
        k.Do(() => vm2.PressDigit(1));
        k.Do(() => vm2.PressDigit(2));
        Assert.Equal(0, k.Written);
        k.Do(() => vm2.PressEnter());
        Assert.Equal((4, 1), (k.Count, k.Written));
        Assert.Equal((WheelSet)(1 | 2), Assert.IsType<AddObservation>(sink2.Accepted[^1]).Marks.Wheels);
    }

    [Fact]
    [Trait("Test", "T-UI-06")]
    public void PW_09_typical_partial_takes_four_actions()
    {
        // UX-03: «видели передние колёса»: 9, FL, FR, Enter — 4 actions; only what was seen is written (04 §6.1)
        var (vm, sink, _, _) = OneCard();
        var a = new Actions(sink);
        a.Do(() => vm.PressDigit(9));
        a.Do(() => vm.PressDigit(1));
        a.Do(() => vm.PressDigit(2));
        Assert.Equal(0, a.Written);
        a.Do(() => vm.PressEnter());
        Assert.True(a.Count <= 4);
        Assert.Equal(1, a.Written);
        var add = Assert.IsType<AddObservation>(sink.Accepted[^1]);
        Assert.Equal(ObservationKindSet.Partial, add.Marks.Kinds);
        Assert.Equal((WheelSet)(1 | 2), add.Marks.Wheels);
        Assert.Equal("частично: сменили FL FR, остальное ?", VisitEditorViewModel.Describe(add.Marks));

        // The same with the buttons: «Частично…», FL, FR, «Записать»
        var (vm2, sink2, _, visit) = OneCard();
        var b = new Actions(sink2);
        b.Do(() => vm2.PressOnCard(visit, ObservationKind.Partial));
        b.Do(() => vm2.Editor.WheelCommand.Execute("FrontLeft"));
        b.Do(() => vm2.Editor.WheelCommand.Execute("FrontRight"));
        b.Do(() => vm2.Editor.EnterCommand.Execute(null));
        Assert.Equal((4, 1), (b.Count, b.Written));
        Assert.Equal(add.Marks, Assert.IsType<AddObservation>(sink2.Accepted[^1]).Marks);
    }

    [Fact]
    [Trait("Test", "T-UI-06")]
    public void Keys_do_nothing_without_a_card_in_focus()
    {
        var (vm, sink, _) = Make();
        vm.ApplyFrame(Frame(1000, []));
        Assert.Null(vm.FocusedVisit);
        for (int d = 0; d <= 9; d++) vm.PressDigit(d);
        Assert.Empty(sink.Accepted);
        Assert.Equal(0, sink.Attempts);
    }

    // ================================================================== T-UI-07: rules of 04 §6.2 and 10 §5.3

    [Fact]
    [Trait("Test", "T-UI-07")]
    public void Jacked_up_is_not_four_tyres()
    {
        // 04 §6.2: PW-01 without PW-02…PW-04 gives «шины: возможно меняли»; no wheel is reported changed
        var (vm, sink, _, _) = OneCard();
        vm.PressDigit(1);
        var add = Assert.IsType<AddObservation>(Assert.Single(sink.Accepted));
        Assert.Equal(ObservationKindSet.JackedUp, add.Marks.Kinds);
        Assert.False(add.Marks.Has(ObservationKind.FourTyres));
        Assert.Equal(WheelSet.None, add.Marks.ChangedWheels);
        Assert.Equal("поднимали · шины: возможно меняли", vm.Editor.MarksText);
        Assert.DoesNotContain("4 шины", vm.Cards[0].MarksText);
        Assert.Equal("«Поднимали» не значит «4 шины»", VisitEditorViewModel.JackedUpHint);

        // «Поднимали» is compatible with a tyre mark (10 §5.3): then the tyre mark speaks
        vm.PressDigit(2);
        var corr = Assert.IsType<CorrectObservation>(sink.Accepted[^1]);
        Assert.Equal(ObservationKindSet.JackedUp | ObservationKindSet.FourTyres, corr.Marks.Kinds);
        Assert.Equal("поднимали · 4 шины", vm.Editor.MarksText);
    }

    [Fact]
    [Trait("Test", "T-UI-07")]
    public void Tyre_marks_replace_each_other_missed_replaces_all_the_rest_add_up()
    {
        // 10 §5.3 compatibility
        var (vm, sink, _, _) = OneCard();
        vm.PressDigit(2); // 4 шины
        vm.PressDigit(6); // заправка
        Assert.Equal(ObservationKindSet.FourTyres | ObservationKindSet.RefuelSeen, vm.Editor.Marks.Kinds);
        vm.PressDigit(5); // не меняли — replaces «4 шины»
        Assert.Equal(ObservationKindSet.TyresNotChanged | ObservationKindSet.RefuelSeen, vm.Editor.Marks.Kinds);
        vm.PressDigit(0); // пропущено — replaces everything
        Assert.Equal(ObservationKindSet.Missed, vm.Editor.Marks.Kinds);
        vm.PressDigit(7); // пилот — «пропущено» goes
        Assert.Equal(ObservationKindSet.DriverChangeSeen, vm.Editor.Marks.Kinds);
        Assert.Equal(5, sink.Accepted.Count);
        Assert.All(sink.Accepted.Skip(1), c => Assert.IsType<CorrectObservation>(c));
    }

    [Fact]
    [Trait("Test", "T-UI-07")]
    public void Unseen_visit_stays_not_observed_and_nothing_is_written_for_it()
    {
        // 04 §6.2, §6.3: without a mark the visit is «не наблюдался»; «Пропущено» is written only explicitly
        var (vm, sink, clock) = Make();
        vm.ApplyFrame(Frame(1000, [Card(0, 14, CardPhase.InStall, stall: 990)]));
        var card = vm.Cards[0];
        Assert.True(card.ShowUnobservedHint);
        Assert.Contains("не наблюдался", card.UnobservedHint);
        Assert.Contains("«≥ n»", card.UnobservedHint);
        Assert.Contains("а не продолжение старого счёта", card.UnobservedHint);
        Assert.Equal("ждёт отметки", card.MarksText);

        // The car leaves, the card closes (frames without it), time passes: no command at all
        var history = HistoryWith(Visit(14, 980, 1040));
        clock.Advance(70);
        vm.ApplyFrame(Frame(1110, [], closed: [Card(0, 14, CardPhase.Closed)], history: history));
        clock.Advance(300);
        vm.ApplyFrame(Frame(1410, [], history: history));
        Assert.Empty(sink.Accepted);
        Assert.Equal(0, sink.Attempts);

        var row = Assert.Single(vm.History);
        Assert.Equal("не наблюдался", row.MarksText);
        Assert.False(row.IsObserved);
        Assert.Equal("Отметить", row.ActionText);
        Assert.Equal(SaveSign.None, row.Save);
        Assert.Equal("Не наблюдались 1", vm.FilterUnobservedText);
    }

    // ================================================================== T-UI-07: queue focus (10 §5.2, UX-15)

    [Fact]
    [Trait("Test", "T-UI-07")]
    public void Auto_focus_goes_to_the_car_in_its_box_not_to_the_top_card()
    {
        // 10 §5.2: order by weights and focus by the stall may differ — watchlist car in the lane (120) above the stall (100)
        var (vm, _, _) = Make();
        vm.ApplyFrame(Frame(1000, [Card(0, 14, CardPhase.PitLane, priority: 120, reasons: PriorityReasons.Watchlist | PriorityReasons.SameClass),
                                   Card(1, 13, CardPhase.InStall, stall: 990, priority: 100)]));
        Assert.Equal(new[] { new VisitKey(0, 14), new VisitKey(1, 13) }, vm.Cards.Select(c => c.Key).ToArray());
        Assert.Equal(new VisitKey(1, 13), vm.FocusedVisit);
        Assert.True(vm.Cards[1].IsFocused);
        Assert.False(vm.Cards[0].IsFocused);
    }

    [Fact]
    [Trait("Test", "T-UI-07")]
    public void UX15_focus_does_not_move_by_itself_for_1_5_s_after_input()
    {
        // UX-15 scenario: three entries in a row and key presses; 0 auto moves within 1.5 s after input (10 §5.2)
        var (vm, _, clock) = Make();
        vm.ApplyFrame(Frame(1000, [Card(0, 14, CardPhase.PitLane)]));
        Assert.Equal(new VisitKey(0, 14), vm.FocusedVisit);
        int movesBefore = vm.AutoFocusMoves;

        clock.Advance(0.2);
        vm.PressDigit(6); // input at t0
        clock.Advance(0.5);
        vm.ApplyFrame(Frame(1000.7, [Card(0, 14, CardPhase.PitLane), Card(1, 13, CardPhase.InStall, stall: 1000.6)]));
        clock.Advance(0.5);
        vm.ApplyFrame(Frame(1001.2, [Card(0, 14, CardPhase.PitLane), Card(1, 13, CardPhase.InStall, stall: 1000.6),
                                     Card(2, 9, CardPhase.InStall, stall: 1001.1)]));
        clock.Advance(0.49); // t0 + 1.49 s
        vm.Tick();
        Assert.Equal(new VisitKey(0, 14), vm.FocusedVisit);
        Assert.Equal(movesBefore, vm.AutoFocusMoves);

        clock.Advance(0.01); // t0 + 1.5 s: the hold is over
        vm.Tick();
        Assert.Equal(new VisitKey(1, 13), vm.FocusedVisit); // first card in its box
        Assert.Equal(movesBefore + 1, vm.AutoFocusMoves);
    }

    [Fact]
    [Trait("Test", "T-UI-07")]
    public void UX15_focus_does_not_move_while_a_second_step_is_open()
    {
        var (vm, sink, clock) = Make();
        vm.ApplyFrame(Frame(1000, [Card(0, 14, CardPhase.PitLane)]));
        int movesBefore = vm.AutoFocusMoves;
        vm.PressDigit(3); // «2 шины ▾» opens the second step
        Assert.True(vm.Editor.IsStepOpen);
        for (int i = 1; i <= 40; i++) // 10 s of frames at 4 Hz with a car in its box
        {
            clock.Advance(0.25);
            vm.ApplyFrame(Frame(1000 + i * 0.25, [Card(0, 14, CardPhase.PitLane), Card(1, 13, CardPhase.InStall, stall: 1000.1)]));
            vm.Tick();
        }
        Assert.Equal(new VisitKey(0, 14), vm.FocusedVisit);
        Assert.Equal(movesBefore, vm.AutoFocusMoves);

        // The step finishes on the car it was opened for
        vm.PressDigit(1);
        var add = Assert.IsType<AddObservation>(Assert.Single(sink.Accepted));
        Assert.Equal((0, 14), (add.EntryId, add.VisitNumber));
        Assert.Equal(TwoTyrePreset.Left, add.Marks.TwoTyres);
    }

    [Fact]
    [Trait("Test", "T-UI-07")]
    public void Escape_cancels_the_second_step_without_writing()
    {
        var (vm, sink, _, _) = OneCard();
        vm.PressDigit(8);
        Assert.True(vm.Editor.StepRepair);
        Assert.True(vm.HandleEscape());
        Assert.False(vm.Editor.IsStepOpen);
        Assert.False(vm.HandleEscape()); // nothing left for Esc in the Pit Wall: the window cascade goes on (10 §9)
        Assert.Empty(sink.Accepted);
    }

    [Fact]
    [Trait("Test", "T-UI-07")]
    public void Tab_is_a_manual_choice_and_silences_auto_focus_for_10_s()
    {
        var (vm, _, clock) = Make();
        var two = new[] { Card(0, 14, CardPhase.PitLane), Card(1, 13, CardPhase.PitLane) };
        vm.ApplyFrame(Frame(1000, two));
        Assert.Equal(new VisitKey(0, 14), vm.FocusedVisit);
        vm.FocusNext();
        Assert.Equal(new VisitKey(1, 13), vm.FocusedVisit);
        vm.FocusNext(back: true);
        Assert.Equal(new VisitKey(0, 14), vm.FocusedVisit);

        var stall = new[] { Card(0, 14, CardPhase.PitLane), Card(1, 13, CardPhase.InStall, stall: 1001) };
        clock.Advance(9.99);
        vm.ApplyFrame(Frame(1010, stall));
        Assert.Equal(new VisitKey(0, 14), vm.FocusedVisit);
        clock.Advance(0.01); // 10 s after the last manual choice (10 §5.2)
        vm.Tick();
        Assert.Equal(new VisitKey(1, 13), vm.FocusedVisit);
    }

    // ================================================================== T-UI-07: undo, redo, refusal (10 §5.3, §5.4)

    [Fact]
    [Trait("Test", "T-UI-07")]
    public void UX04_undo_is_one_action_and_the_visit_returns_to_its_state_before_the_mark()
    {
        var (vm, sink, _, visit) = OneCard();
        var before = (vm.ObservationOf(visit), vm.Editor.Marks, vm.Cards[0].MarksText);
        vm.PressDigit(2);
        var id = Assert.IsType<AddObservation>(sink.Accepted[^1]).ObservationId;
        Assert.True(vm.Editor.FourTyresOn);

        var a = new Actions(sink);
        a.Do(() => vm.Undo()); // Ctrl+Z
        Assert.Equal((1, 1), (a.Count, a.Written));
        Assert.Equal(new RetractObservation(id), sink.Accepted[^1]);
        Assert.Equal(before, (vm.ObservationOf(visit), vm.Editor.Marks, vm.Cards[0].MarksText));
        Assert.False(vm.Editor.FourTyresOn);
        Assert.True(vm.CanRedo);

        vm.Redo(); // Ctrl+Y
        Assert.Equal(new ReinstateObservation(id), sink.Accepted[^1]);
        Assert.True(vm.Editor.FourTyresOn);

        // Undo of a correction is the correction back (05 §6.3: undo is a new command)
        vm.PressDigit(5);
        var corr = Assert.IsType<CorrectObservation>(sink.Accepted[^1]);
        Assert.Equal(ObservationKindSet.TyresNotChanged, corr.Marks.Kinds);
        vm.Undo();
        var back = Assert.IsType<CorrectObservation>(sink.Accepted[^1]);
        Assert.Equal(id, back.ObservationId);
        Assert.Equal(ObservationKindSet.FourTyres, back.Marks.Kinds);
        Assert.Equal("4 шины", vm.Editor.MarksText);
    }

    [Fact]
    [Trait("Test", "T-UI-07")]
    public void Confirmation_line_and_toast_follow_10_5_3_and_09_6_10()
    {
        // Clock 11:12:27 UTC, zone UTC
        var (vm, _, clock, _) = OneCard();
        vm.PressDigit(2);
        var card = vm.Cards[0];
        Assert.Equal("✎ Записано 11:12:27 · «4 шины» · визит 14 · Отменить Ctrl Z", card.ConfirmationLine);
        Assert.Equal("#77 · визит 14: «4 шины» записано 11:12:27", vm.ToastText);
        Assert.False(vm.IsToastError);

        vm.Undo();
        Assert.Equal("✎ Отменено: «4 шины» · визит 14 · Повторить Ctrl Y", card.ConfirmationLine);

        // 09 §6.10: the toast lives 8 s
        clock.Advance(7.9);
        vm.Tick();
        Assert.True(vm.IsToastVisible);
        clock.Advance(0.1);
        vm.Tick();
        Assert.False(vm.IsToastVisible);
    }

    [Fact]
    [Trait("Test", "T-UI-07")]
    public void A_refused_command_changes_nothing_and_the_error_is_visible()
    {
        // 10 §5.3, §10: TryEnqueue = false → the button keeps its old state, «Отметка не записана — повторите»
        var (vm, sink, _, visit) = OneCard();
        sink.Refuse = true;
        Assert.False(vm.PressDigit(2));
        Assert.Equal(1, sink.Attempts);
        Assert.Empty(sink.Accepted);
        Assert.Null(vm.ObservationOf(visit));
        Assert.False(vm.Editor.FourTyresOn);
        Assert.False(vm.CanUndo); // only an accepted command enters the undo stack (10 §11.4)
        Assert.Equal("Отметка не записана — повторите", vm.ErrorText);
        Assert.True(vm.HasError);
        Assert.True(vm.IsToastError);
        Assert.Equal("Отметка не записана — повторите", vm.ToastText);

        sink.Refuse = false;
        Assert.True(vm.PressDigit(2));
        Assert.False(vm.HasError);

        // A refused undo keeps the mark and says so
        sink.Refuse = true;
        Assert.False(vm.Undo());
        Assert.True(vm.Editor.FourTyresOn);
        Assert.True(vm.CanUndo);
        Assert.Equal("Отмена не записана — повторите", vm.ErrorText);
    }

    [Fact]
    [Trait("Test", "T-UI-07")]
    public void Card_undo_never_undoes_an_action_on_another_car()
    {
        var (vm, sink, _) = Make();
        vm.ApplyFrame(Frame(1000, [Card(0, 14, CardPhase.InStall, stall: 990), Card(1, 13, CardPhase.PitLane)]));
        vm.PressOnCard(new VisitKey(0, 14), ObservationKind.FourTyres);
        vm.PressOnCard(new VisitKey(1, 13), ObservationKind.RefuelSeen);
        int n = sink.Accepted.Count;
        var first = vm.Cards.Single(c => c.Key == new VisitKey(0, 14));
        first.ConfirmationCommand.Execute(null); // «Отменить» on #77: the last action was on #55
        Assert.Equal(n, sink.Accepted.Count);
        Assert.Equal("4 шины", first.MarksText);
    }

    // ================================================================== SC-08 (UI)

    [Fact]
    [Trait("Test", "SC-08")]
    public void SC08_add_correct_retract_reinstate_go_through_the_sink_and_retract_restores_the_visit()
    {
        // 12 §4 SC-08: Added → Corrected → Retracted → Reinstated; after Retracted the visit is as before Added
        var (vm, sink, _, visit) = OneCard();
        var before = (vm.ObservationOf(visit), vm.Editor.Marks, vm.Cards[0].MarksText, vm.Cards[0].Save);

        vm.PressDigit(2);           // Added: 4 шины
        vm.PressDigit(5);           // Corrected: не меняли
        vm.PressDigit(5);           // the only mark taken off → Retracted
        Assert.Equal(before, (vm.ObservationOf(visit), vm.Editor.Marks, vm.Cards[0].MarksText, vm.Cards[0].Save));
        vm.Undo();                  // Reinstated
        Assert.Equal(ObservationKindSet.TyresNotChanged, vm.Editor.Marks.Kinds);

        Assert.Equal(new[] { typeof(AddObservation), typeof(CorrectObservation), typeof(RetractObservation), typeof(ReinstateObservation) },
            sink.Accepted.Select(c => c.GetType()).ToArray());
        var id = ((AddObservation)sink.Accepted[0]).ObservationId;
        Assert.Equal(id, ((CorrectObservation)sink.Accepted[1]).ObservationId);
        Assert.Equal(new RetractObservation(id), sink.Accepted[2]);
        Assert.Equal(new ReinstateObservation(id), sink.Accepted[3]);
    }

    // ================================================================== durability (06 §14.2, AC-M-20)

    [Theory]
    [Trait("Test", "T-UI-07")]
    [InlineData(DurabilityState.Pending, SaveSign.Pending, true)]
    [InlineData(DurabilityState.Failed, SaveSign.Failed, true)]
    [InlineData(DurabilityState.Durable, SaveSign.Saved, false)]
    [InlineData(DurabilityState.MemoryOnly, SaveSign.MemoryOnly, false)]
    public void A_mark_is_shown_saved_only_when_durable(DurabilityState durability, SaveSign sign, bool unsaved)
    {
        var (vm, _, _) = Make();
        var obs = new ObservationView
        {
            ObservationId = Id(500),
            EntryId = 0,
            VisitNumber = 14,
            Marks = new ObservationMarks { Kinds = ObservationKindSet.FourTyres },
            Durability = durability,
        };
        vm.ApplyFrame(Frame(1100, [Card(0, 14, CardPhase.PitExit)], [obs], history: HistoryWith(Visit(14, 980, double.NaN))));
        var card = vm.Cards[0];
        var row = Assert.Single(vm.History);
        Assert.Equal(sign, card.Save);
        Assert.Equal(sign, row.Save);
        Assert.Equal(unsaved, card.IsUnsaved);
        Assert.Equal(unsaved, row.IsUnsaved);
        // Caption next to the sign: an unsaved mark says «не сохранено»; a saved one never does
        Assert.Equal(unsaved, card.SaveText.StartsWith("не сохранено", StringComparison.Ordinal));
        Assert.Equal(card.SaveText, row.SaveText);
        if (durability == DurabilityState.Durable) Assert.Equal("сохранено на диск", card.SaveText);
    }

    [Fact]
    [Trait("Test", "T-UI-07")]
    public void A_new_mark_is_unsaved_until_the_frame_says_durable()
    {
        var (vm, sink, _, visit) = OneCard();
        vm.PressDigit(2);
        var add = Assert.IsType<AddObservation>(sink.Accepted[^1]);
        Assert.Equal(SaveSign.Pending, vm.Cards[0].Save);

        ObservationView View(DurabilityState d) => new()
        {
            ObservationId = add.ObservationId, EntryId = 0, VisitNumber = 14, Marks = add.Marks, Durability = d,
        };
        vm.ApplyFrame(Frame(1000.25, [Card(0, 14, CardPhase.InStall, stall: 990)], [View(DurabilityState.Pending)]));
        Assert.Equal(SaveSign.Pending, vm.Cards[0].Save);
        vm.ApplyFrame(Frame(1000.5, [Card(0, 14, CardPhase.InStall, stall: 990)], [View(DurabilityState.Durable)]));
        Assert.Equal(SaveSign.Saved, vm.Cards[0].Save);
        Assert.False(vm.ObservationOf(visit)!.Value.IsLocal);
    }

    // ================================================================== queue, history, monitor from the frame

    [Fact]
    [Trait("Test", "T-UI-07")]
    public void Cards_follow_the_frame_queue_and_keep_their_instances()
    {
        var (vm, _, _) = Make();
        var more = new[] { Card(3, 2, CardPhase.PitLane) with { OutsideClassFilter = true }, Card(2, 5, CardPhase.PitLane) };
        vm.ApplyFrame(Frame(1000, [Card(0, 14, CardPhase.PitLane, entry: 1000, priority: 120, reasons: PriorityReasons.Watchlist | PriorityReasons.SameClass)],
            more: more));
        var card = Assert.Single(vm.Cards);
        Assert.Equal(new[] { "WATCHLIST +100", "GT3 +20" }, card.ReasonChips.ToArray());
        Assert.Equal("приоритет 120", card.PriorityText);
        Assert.Equal("#77", card.CarText);
        Assert.Equal("ПИТ-ЛЕЙН", card.PhaseCaption);
        Assert.Equal("Ещё 2 в пит-лейне", vm.MoreText);
        Assert.EndsWith("— вне фильтра класса", vm.More[0].Text);

        vm.ApplyFrame(Frame(1006, [Card(0, 14, CardPhase.PitLane, entry: 1000, priority: 120)]));
        Assert.Same(card, vm.Cards[0]); // stable per visit (no flicker, 10 §4.5)
        Assert.Equal("0:06", card.TimerText); // 1006 − 1000 s since the entry (09 §6.7 «ПИТ-ЛЕЙН 0:06»)
        Assert.Equal("", vm.MoreText);
    }

    [Fact]
    [Trait("Test", "T-UI-07")]
    public void Unknown_values_read_as_a_dash_never_zero()
    {
        // AC-M-05, UX-13: «—» for Unknown
        Assert.Equal("—", PitWallViewModel.Clock(double.NaN));
        Assert.Equal("—", PitWallViewModel.Duration(double.NaN));
        Assert.Equal("—", PitWallViewModel.Seconds(ValueCell.Unknown));
        Assert.Equal("—", PitWallViewModel.Seconds(double.PositiveInfinity));
        Assert.Equal("2:14:05", PitWallViewModel.Clock(8045)); // 2 h 14 min 5 s
        Assert.Equal("31.6", PitWallViewModel.Seconds(31.6));

        var (vm, _, _) = Make();
        vm.ApplyFrame(Frame(1000, [Card(0, 14, CardPhase.InStall, stall: 990)]));
        Assert.EndsWith("обычная стоянка ○ —", vm.Cards[0].InfoText);
        Assert.DoesNotContain(" 0.0", vm.Cards[0].InfoText);
        Assert.Equal("визитов пока нет", vm.CoverageText);
    }

    [Fact]
    [Trait("Test", "T-UI-07")]
    public void Coverage_reads_marked_partial_and_unobserved_shares()
    {
        // Row #77: 6 marked, 1 partial of 10; row #55: 1 marked of 2 → 7 / 1 / 4 of 12; 7/12 = 58.3 % → 58 %, 1/12 → 8 %, 4/12 → 33 %
        var (vm, _, _) = Make();
        var frame = Frame(1000, []) with
        {
            Rows = [Rows[0] with { Observations = new ObservationCoverage(6, 1, 10) }, Rows[1] with { Observations = new ObservationCoverage(1, 0, 2) }],
        };
        vm.ApplyFrame(frame);
        Assert.Equal("58 % визитов отмечено ✎ · 8 % частично · 33 % не наблюдались (из 12)", vm.CoverageText);
    }

    [Fact]
    [Trait("Test", "T-UI-07")]
    public void A_past_visit_is_edited_with_the_same_panel()
    {
        // 10 §5.4: «Отметить» on a visit without marks adds; «Изменить» on a marked one corrects and shows ИЗМ.
        var (vm, sink, _) = Make();
        var obs = new ObservationView
        {
            ObservationId = Id(700), EntryId = 1, VisitNumber = 3,
            Marks = new ObservationMarks { Kinds = ObservationKindSet.TwoTyres, TwoTyres = TwoTyrePreset.Left },
            Durability = DurabilityState.Durable,
        };
        var history = HistoryWith(Visit(12, 500, 560), Visit(13, 900, 960)) with { };
        history = history with { Entries = history.Entries.Add(EntryWith(1, Visit(3, 300, 330))) };
        vm.ApplyFrame(Frame(1000, [], [obs], history: history));
        Assert.Equal(3, vm.History.Count);
        Assert.Equal(new[] { 13, 12, 3 }, vm.History.Select(r => r.Key.VisitNumber).ToArray()); // newest first
        Assert.Equal("Изменить", vm.History.Single(r => r.Key == new VisitKey(1, 3)).ActionText);

        vm.OpenVisitEditor(new VisitKey(0, 12));
        Assert.Equal("#77 Team 77 · визит 12", vm.PastEditorTitle);
        vm.PastEditor!.Press(ObservationKind.FourTyres);
        var add = Assert.IsType<AddObservation>(sink.Accepted[^1]);
        Assert.Equal((0, 12), (add.EntryId, add.VisitNumber));

        vm.OpenVisitEditor(new VisitKey(1, 3));
        vm.PastEditor!.Press(ObservationKind.FourTyres);
        var corr = Assert.IsType<CorrectObservation>(sink.Accepted[^1]);
        Assert.Equal(Id(700), corr.ObservationId);
        Assert.Equal(ObservationKindSet.FourTyres, corr.Marks.Kinds);
        var row = vm.History.Single(r => r.Key == new VisitKey(1, 3));
        Assert.True(row.IsEdited);
        Assert.Equal("4 шины", row.MarksText);
        Assert.True(vm.HandleEscape()); // Esc closes the panel
        Assert.False(vm.IsPastEditorOpen);
    }

    [Theory]
    [Trait("Test", "T-UI-07")]
    // Lane across the start/finish line: entry 0.9, exit 0.1, length 0.2 of the lap
    [InlineData(0.95, 0.9, 0.1, 0.25)] // 0.05 of 0.2
    [InlineData(0.05, 0.9, 0.1, 0.75)] // 0.15 of 0.2
    [InlineData(0.30, 0.9, 0.1, 1.0)]  // after the exit, nearer to it → the exit
    [InlineData(0.85, 0.9, 0.1, 0.0)]  // before the entry → the entry
    // Lane inside the lap: entry 0.4, exit 0.6
    [InlineData(0.50, 0.4, 0.6, 0.5)]
    [InlineData(0.45, 0.4, 0.6, 0.25)]
    public void Lane_position_is_the_fraction_between_entry_and_exit(double lapPct, double entry, double exit, double expected)
    {
        Assert.Equal(expected, PitLaneGeometry.Position(lapPct, entry, exit), 9);
    }

    [Fact]
    [Trait("Test", "T-UI-07")]
    public void Lane_position_is_unknown_without_finite_input()
    {
        Assert.True(double.IsNaN(PitLaneGeometry.Position(double.NaN, 0.9, 0.1)));
        Assert.True(double.IsNaN(PitLaneGeometry.Position(0.5, 0.3, 0.3)));
    }

    [Fact]
    [Trait("Test", "T-UI-07")]
    public void Monitor_shows_phases_only_before_the_first_visit_then_positions()
    {
        // 10 §5.5: positions are a computation between entry and exit seen at the first visit of the session
        var (vm, _, _) = Make();
        var live = Live((0, new LiveCarSample { PitPhase = LivePitPhase.PitLane, OnPitRoad = true, LapDistPct = 0.95, InWorld = true }));
        var open = HistoryWith(Visit(14, 980, double.NaN) with { End = VisitEnd.Open, EntryLapPct = 0.9 });
        vm.ApplyFrame(Frame(1000, [Card(0, 14, CardPhase.PitLane, entry: 980)], history: open, live: live));
        Assert.False(vm.HasLaneGeometry);
        Assert.Contains(PitWallViewModel.MonitorNoGeometryCaption, vm.MonitorCaption);
        Assert.StartsWith("фаза — измерение SDK, положение — расчёт по дистанции круга", vm.MonitorCaption);
        var marker = Assert.Single(vm.MonitorMarkers);
        Assert.True(double.IsNaN(marker.Position));
        var row = Assert.Single(vm.MonitorRows);
        Assert.Equal("ПИТ", row.PhaseText);
        Assert.Equal("0:16:20", row.EntryText); // 980 s
        Assert.Equal("0:20", row.LaneText);     // 1000 − 980
        Assert.Equal("—", row.TypicalText);
        Assert.Equal("—", row.DeltaText);

        var withLane = HistoryWith(
            Visit(13, 500, 560) with { End = VisitEnd.Completed, EntryLapPct = 0.9, ExitLapPct = 0.1 },
            Visit(14, 980, double.NaN) with { End = VisitEnd.Open, EntryLapPct = 0.9 });
        vm.ApplyFrame(Frame(1000.25, [Card(0, 14, CardPhase.PitLane, entry: 980)], history: withLane, live: live));
        Assert.True(vm.HasLaneGeometry);
        Assert.Equal(0.25, Assert.Single(vm.MonitorMarkers).Position, 9); // 0.95 between 0.9 and 0.1 (hand: 0.05 / 0.2)
        Assert.DoesNotContain(PitWallViewModel.MonitorNoGeometryCaption, vm.MonitorCaption);
    }

    [Fact]
    [Trait("Test", "T-UI-07")]
    public void The_camera_is_never_switched_and_the_notice_says_so()
    {
        // 04 §6.2, 02: the permanent line of 10 §5.1; the only command types the Pit Wall sends are mark commands
        Assert.Equal("Race Control не переключает камеру iRacing — выберите машину в трансляции сами.", PitWallViewModel.CameraNotice);
        var (vm, sink, _, visit) = OneCard();
        for (int d = 0; d <= 9; d++) { vm.PressDigit(d); vm.PressEnter(); vm.HandleEscape(); }
        vm.Undo();
        vm.Redo();
        Assert.All(sink.Accepted, c => Assert.True(c is AddObservation or CorrectObservation or RetractObservation or ReinstateObservation, c.GetType().Name));
    }

    // ================================================================== the view (STA, no window, literal size)

    [Theory]
    [Trait("Test", "T-UI-07")]
    [InlineData(null, PitWallPart.Full)]
    [InlineData("pitwall.queue", PitWallPart.Queue)]
    [InlineData("pitwall.monitor", PitWallPart.Monitor)]
    [InlineData("strategist.queue", PitWallPart.CompactQueue)]
    public void Each_slot_of_S04_shows_its_part(string? slot, PitWallPart expected)
    {
        Assert.Equal(expected, PitWallView.PartForSlot(slot));
        if (slot != null) Assert.True(Workspaces.FindSlot(slot)!.Value.Slot.Contains(SectionId.PitWall), slot);
    }

    [Fact]
    [Trait("Test", "T-UI-07")]
    public void View_shows_an_unsaved_mark_with_a_sign_and_a_caption() => Sta.Run(() =>
    {
        var (vm, _, _, _) = OneCard();
        vm.PressDigit(2); // local, not yet durable → Pending
        var view = Layout(new PitWallView(vm, PitWallPart.Full));

        var texts = Visuals<TextBlock>(view).Where(t => Shown(t)).Select(t => t.Text).ToList();
        Assert.Contains(PitWallViewModel.CameraNotice, texts);
        Assert.Contains("не сохранено · ждёт записи на диск", texts);
        Assert.Contains("Записано 11:12:27 · «4 шины» · визит 14", texts);
        Assert.Contains("Отменить Ctrl Z", Visuals<Button>(view).Where(b => Shown(b)).Select(b => b.Content as string));

        // The sign is the ⚠ geometry (09 §8), next to the caption — not colour alone
        var warning = LabWorkspaceIcons.Warning.Geometry;
        Assert.Contains(Visuals<WpfPath>(view), p => Shown(p) && ReferenceEquals(p.Data, warning));

        // The pressed mark is Manual with ✓
        var four = Visuals<MarkButton>(view).First(b => Shown(b) && (b.Content as string) == "4 шины" && b.KeyHint == "2");
        Assert.True(four.IsOn);
    });

    [Fact]
    [Trait("Test", "T-UI-07")]
    public void View_shows_a_refused_mark_as_an_error() => Sta.Run(() =>
    {
        var (vm, sink, _, _) = OneCard();
        sink.Refuse = true;
        var view = Layout(new PitWallView(vm, PitWallPart.Queue));
        view.HandleQueueKey(Key.D2, ModifierKeys.None);
        view.UpdateLayout();
        var texts = Visuals<TextBlock>(view).Where(t => Shown(t)).Select(t => t.Text).ToList();
        Assert.Contains("Отметка не записана — повторите", texts);
        var four = Visuals<MarkButton>(view).First(b => Shown(b) && (b.Content as string) == "4 шины" && b.KeyHint == "2");
        Assert.False(four.IsOn);
    });

    [Fact]
    [Trait("Test", "T-UI-07")]
    public void View_keys_go_to_the_view_model() => Sta.Run(() =>
    {
        var (vm, sink, _) = Make();
        vm.ApplyFrame(Frame(1000, [Card(0, 14, CardPhase.InStall, stall: 990), Card(1, 13, CardPhase.PitLane)]));
        var view = new PitWallView(vm, PitWallPart.Queue);
        Assert.True(view.HandleQueueKey(Key.D2, ModifierKeys.None));
        Assert.IsType<AddObservation>(Assert.Single(sink.Accepted));
        Assert.True(view.HandleQueueKey(Key.Z, ModifierKeys.Control));
        Assert.IsType<RetractObservation>(sink.Accepted[^1]);
        Assert.True(view.HandleQueueKey(Key.Y, ModifierKeys.Control));
        Assert.IsType<ReinstateObservation>(sink.Accepted[^1]);
        Assert.True(view.HandleQueueKey(Key.Tab, ModifierKeys.None));
        Assert.Equal(new VisitKey(1, 13), vm.FocusedVisit);
        Assert.True(view.HandleQueueKey(Key.NumPad3, ModifierKeys.None));
        Assert.True(vm.Editor.StepTwoTyres);
        Assert.True(view.HandleQueueKey(Key.Escape, ModifierKeys.None));
        Assert.False(vm.Editor.IsStepOpen);
        // Ctrl+digit belongs to the window (workspaces, 10 §9), not to the queue
        Assert.False(view.HandleQueueKey(Key.D2, ModifierKeys.Control));
        Assert.Equal(3, sink.Accepted.Count);
    });

    [Fact]
    [Trait("Test", "T-UI-07")]
    public void View_parts_show_their_columns() => Sta.Run(() =>
    {
        var (vm, _, _, _) = OneCard();
        var queue = Layout(new PitWallView(vm, PitWallPart.Queue));
        var monitor = Layout(new PitWallView(vm, PitWallPart.Monitor));
        var compact = Layout(new PitWallView(vm, PitWallPart.CompactQueue));
        static bool Shows(FrameworkElement v, string text) => Visuals<TextBlock>(v).Any(t => Shown(t) && t.Text == text);
        Assert.True(Shows(queue, "ПОКРЫТИЕ НАБЛЮДЕНИЙ"));
        Assert.False(Shows(queue, "МОНИТОР ПИТ-ЛЕЙНА"));
        Assert.True(Shows(monitor, "МОНИТОР ПИТ-ЛЕЙНА"));
        Assert.False(Shows(monitor, "ПОКРЫТИЕ НАБЛЮДЕНИЙ"));
        Assert.True(Shows(compact, PitWallViewModel.CameraNotice));
        Assert.False(Shows(compact, "ПОКРЫТИЕ НАБЛЮДЕНИЙ"));
    });

    [Theory]
    [Trait("Test", "T-UI-07")]
    [InlineData(DensityMode.Compact)]
    [InlineData(DensityMode.Comfortable)]
    [InlineData(DensityMode.Large)]
    public void View_text_is_never_below_10px(DensityMode density) => Sta.Run(() =>
    {
        // UX-07 floor with the size resources the window gives in each density (10 §12)
        var (vm, _, _, _) = OneCard();
        var view = new PitWallView(vm, PitWallPart.Full);
        var s = LabWorkspace.Sizes(density);
        view.Resources[LabWorkspace.SizeKeys.RowHeight] = s.RowHeight;
        view.Resources[LabWorkspace.SizeKeys.DataFontSize] = s.DataFontSize;
        view.Resources[LabWorkspace.SizeKeys.SecondaryFontSize] = s.SecondaryFontSize;
        view.Resources[LabWorkspace.SizeKeys.LabelFontSize] = s.LabelFontSize;
        view.Resources[LabWorkspace.SizeKeys.CaptionFontSize] = s.CaptionFontSize;
        view.Resources[LabWorkspace.SizeKeys.TextFontSize] = s.TextFontSize;
        Layout(view);
        var blocks = Visuals<TextBlock>(view).Where(t => Shown(t)).ToList();
        Assert.True(blocks.Count > 20);
        foreach (var tb in blocks) Assert.True(tb.FontSize >= 10, $"{density}: \"{tb.Text}\" {tb.FontSize}px");
    });

    // ================================================================== helpers

    /// <summary>
    /// Effective visibility without a window: the element and every ancestor are <see cref="Visibility.Visible"/>
    /// (<see cref="UIElement.IsVisible"/> needs a presentation source, which these tests never create).
    /// </summary>
    private static bool Shown(DependencyObject e)
    {
        for (var d = e; d != null; d = VisualTreeHelper.GetParent(d))
            if (d is UIElement u && u.Visibility != Visibility.Visible) return false;
        return true;
    }

    private static PitWallView Layout(PitWallView view)
    {
        // A literal size, no window and no monitor (DL-024)
        view.Measure(new Size(1600, 1000));
        view.Arrange(new Rect(0, 0, 1600, 1000));
        view.UpdateLayout();
        return view;
    }

    private static IEnumerable<T> Visuals<T>(DependencyObject root) where T : DependencyObject
    {
        int n = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < n; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T t) yield return t;
            foreach (var x in Visuals<T>(child)) yield return x;
        }
    }

    private static readonly TimelineInfo Timeline = new()
    {
        TimelineId = new Guid("00000000-0000-0000-0000-0000000000c3"),
        RaceKey = RaceKey.LiveOnline(1001, 2),
    };

    private static PitVisit Visit(int number, double entry, double exit) => new()
    {
        VisitNumber = number,
        EntryTime = entry,
        ExitTime = exit,
        EntryLap = 10 * number,
        End = double.IsFinite(exit) ? VisitEnd.Completed : VisitEnd.Open,
        LaneSeconds = double.IsFinite(exit) ? exit - entry : double.NaN,
    };

    private static EntryHistory EntryWith(int id, params PitVisit[] visits) => new(
        id,
        new EntryIdentity { Key = EntryKey.Slot(id, Rows[id].CarNumber, 1), CarIdx = id, CarNumber = Rows[id].CarNumber },
        EntryStatus.Running,
        ImmutableList<LapRecord>.Empty,
        visits.ToImmutableList(),
        ImmutableList<StintRecord>.Empty,
        ImmutableList<DriverSpell>.Empty,
        TireHistory.Empty,
        HistoryCoverage.Full);

    /// <summary>History with entry 0 (#77) and its visits.</summary>
    private static RaceHistoryState HistoryWith(params PitVisit[] visits)
    {
        var slots = Enumerable.Repeat(-1, LiveRaceSample.MaxCars).ToArray();
        slots[0] = 0;
        return RaceHistoryState.Empty(Timeline) with
        {
            LastSeq = 10,
            Entries = [EntryWith(0, visits)],
            EntryIdByCarIdx = [.. slots],
        };
    }

    private static LiveRaceSample Live(params (int CarIdx, LiveCarSample Car)[] cars)
    {
        var arr = Enumerable.Range(0, LiveRaceSample.MaxCars).Select(_ => new LiveCarSample()).ToArray();
        foreach (var (idx, car) in cars) arr[idx] = car;
        return new LiveRaceSample { Space = HistorySpace.Live, Freshness = Freshness.Fresh, SessionTime = 1000, Cars = [.. arr] };
    }
}

/// <summary>
/// UI-03-f1 (DL-040): the pit-lane monitor of the Pit Wall workspace stays inside its slot; rows that do not fit are
/// reached by scrolling, nothing is cut silently (the QA-13 FAIL sign of the scenes «pitwall» and «pitwall-queue-more»).
/// </summary>
public class PitWallMonitorLayoutTests
{
    private sealed class Refuse : IRaceCommandSink
    {
        public bool TryEnqueue(RaceCommand command) => false;
    }

    /// <summary>Synthetic cars in the lane (more than the slot holds) and their visit history.</summary>
    private const int LaneCars = 12;

    private static RowModel LaneRow(int id) => new()
    {
        EntryId = id,
        CarIdx = id,
        CarNumber = (100 + id).ToString(System.Globalization.CultureInfo.InvariantCulture),
        TeamName = "Team " + (100 + id).ToString(System.Globalization.CultureInfo.InvariantCulture),
        ClassName = "GT3",
        CarName = "Car X",
        ClassColorRgb = 0x3399FF,
    };

    private static PitVisit LaneVisit(int number, double entry, bool open) => new()
    {
        VisitNumber = number,
        EntryTime = entry,
        ExitTime = open ? double.NaN : entry + 60,
        EntryLap = 10 * number,
        End = open ? VisitEnd.Open : VisitEnd.Completed,
        LaneSeconds = open ? double.NaN : 60,
    };

    /// <summary>
    /// <see cref="LaneCars"/> cars on their 3rd visit (3 active cards, the rest «ещё N» — every one a monitor row) and
    /// 3 visits each in the history (two completed and the open one).
    /// </summary>
    internal static RaceControlFrame LaneFrame()
    {
        var rows = Enumerable.Range(0, LaneCars).Select(LaneRow).ToArray();
        var cards = Enumerable.Range(0, LaneCars).Select(i => new ObservationCard
        {
            EntryId = i,
            VisitNumber = 3,
            Phase = i == 0 ? CardPhase.InStall : CardPhase.PitLane,
            EntryTime = 900 + i,
            StallStart = i == 0 ? 950 : double.NaN,
            Priority = 20,
            Reasons = PriorityReasons.SameClass,
        }).ToArray();
        var slots = Enumerable.Repeat(-1, LiveRaceSample.MaxCars).ToArray();
        for (int i = 0; i < LaneCars; i++) slots[i] = i;
        var entries = Enumerable.Range(0, LaneCars).Select(i => new EntryHistory(
            i,
            new EntryIdentity { Key = EntryKey.Slot(i, rows[i].CarNumber, 1), CarIdx = i, CarNumber = rows[i].CarNumber },
            EntryStatus.Running,
            ImmutableList<LapRecord>.Empty,
            ImmutableList.Create(LaneVisit(1, 100 + i, false), LaneVisit(2, 500 + i, false), LaneVisit(3, 900 + i, true)),
            ImmutableList<StintRecord>.Empty,
            ImmutableList<DriverSpell>.Empty,
            TireHistory.Empty,
            HistoryCoverage.Full)).ToImmutableArray();
        var history = RaceHistoryState.Empty(new TimelineInfo
        {
            TimelineId = new Guid("00000000-0000-0000-0000-0000000000f1"),
            RaceKey = RaceKey.LiveOnline(1001, 2),
        }) with
        {
            LastSeq = 10,
            Entries = entries,
            EntryIdByCarIdx = [.. slots],
        };
        return new RaceControlFrame
        {
            FrameSeq = 1,
            SessionTime = 1000,
            Rows = [.. rows],
            Summary = new RaceSummary { DataFreshness = Freshness.Fresh },
            Queue = new ObservationQueueView { Active = [.. cards.Take(3)], More = [.. cards.Skip(3)] },
            History = history,
            HistoryVersion = 1,
        };
    }

    private static string TempDir() => Path.Combine(Path.GetTempPath(), "ApexHUD.Tests", "ui03f1-" + Guid.NewGuid().ToString("N"));

    /// <summary>12 monitor rows of 24 px (the row height of the monitor template, 10 §5.5): 12 × 24 = 288.</summary>
    private const double AllRowsHeight = 288;

    private const double Tol = LayoutChecks.Tolerance;

    // ================================================================== layer 1: pure split, no WPF

    [Theory]
    [Trait("Test", "T-UI-07")]
    // height, fixed, rows wanted, rows min, history min → rows, history, total (hand computation)
    // 1920 × 1080 slot (290): room 290 − 215 = 75; rows max(48, 75 − 56 = 19) = 48; history max(56, 75 − 48 = 27) = 56; 215 + 48 + 56 = 319 > 290 → the part scrolls
    [InlineData(290, 215, 288, 48, 56, 48, 56, 319)]
    // maximized slot (900): room 685; rows min(288, 685 − 56 = 629) = 288; history 685 − 288 = 397; total 900
    [InlineData(900, 215, 288, 48, 56, 288, 397, 900)]
    // room 400: rows min(288, 400 − 56 = 344) = 288; history 400 − 288 = 112; total 615
    [InlineData(615, 215, 288, 48, 56, 288, 112, 615)]
    // room 200: rows 200 − 56 = 144 (scroll inside); history 56; total 415 = the height
    [InlineData(415, 215, 288, 48, 56, 144, 56, 415)]
    // one row wanted (24 < 48): never more than wanted, kept whole; history takes the rest 75 − 24 = 51 → its min 56; total 295
    [InlineData(290, 215, 24, 48, 56, 24, 56, 295)]
    // no rows («Машин на пит-лейне нет» is a fixed child): history 75; total 290
    [InlineData(290, 215, 0, 48, 56, 0, 75, 290)]
    // slot smaller than the fixed children: minimums, total 215 + 48 + 56 = 319
    [InlineData(150, 215, 288, 48, 56, 48, 56, 319)]
    public void The_split_keeps_the_minimums_and_gives_the_rows_their_room(double height, double fixedHeight, double wanted,
        double shareMin, double fillMin, double share, double fill, double total)
    {
        var s = MonitorPartPanel.Split(height, fixedHeight, wanted, shareMin, fillMin);
        Assert.Equal((share, fill, total), s);
        // Invariants: total = fixed + rows + history; total ≥ height; equal to the height whenever the minimums fit
        Assert.Equal(fixedHeight + s.Share + s.Fill, s.Total);
        Assert.True(s.Total >= height);
        if (fixedHeight + Math.Min(wanted, shareMin) + fillMin <= height) Assert.Equal(height, s.Total);
    }

    [Fact]
    [Trait("Test", "T-UI-07")]
    public void Without_a_height_the_split_gives_the_rows_all_they_want()
    {
        Assert.Equal((288.0, 56.0, 559.0), MonitorPartPanel.Split(double.PositiveInfinity, 215, 288, 48, 56));
    }

    // ================================================================== layer 2: real WPF in memory, no window, no monitor

    /// <summary>
    /// Content of the «pitwall.monitor» slot, by hand from 10 §2.3 and the shell (Comfortable: strip 48, panel header 30,
    /// rail 60, padding 2 + 2, gaps 2): width (W − 60 − 4 − 2) · 1164 / 1864; height (H − 48 − 4 − 4) · 1 / 3.2 − 30.
    /// 1920 × 1080 → 1157.7 × 290.0; 1366 × 768 → 811.8 × 192.5. The maximized slot is the whole workspace: 1854 × (1028 − 30).
    /// </summary>
    [Theory]
    [Trait("Test", "T-UI-07")]
    [InlineData(1157.7, 290.0)]
    [InlineData(811.8, 192.5)]
    public void In_a_slot_of_1920x1080_and_smaller_the_monitor_fits_and_its_rows_scroll(double slotW, double slotH) => Sta.Run(() =>
    {
        var view = LayoutMonitor(slotW, slotH);

        // The part is exactly the slot (within layout rounding): nothing past it
        Assert.Equal(slotW, view.RightRoot.ActualWidth, Tol);
        Assert.Equal(slotH, view.RightRoot.ActualHeight, Tol);
        Assert.False(LayoutChecks.Exceeds(Bounds(view.RightRoot, view), new Rect(0, 0, slotW, slotH)));

        // All twelve rows are in the scroll extent of the monitor, fewer fit: the rest is reached by scrolling
        Assert.Equal(AllRowsHeight, view.MonitorScroll.ExtentHeight, 1);
        Assert.True(view.MonitorScroll.ViewportHeight < AllRowsHeight - Tol, $"rows viewport {view.MonitorScroll.ViewportHeight}");
        Assert.True(view.MonitorScroll.ViewportHeight >= MonitorPartPanel.MonitorRowsMinHeight - Tol, $"rows viewport {view.MonitorScroll.ViewportHeight}");
        Assert.True(view.HistoryList.ActualHeight >= MonitorPartPanel.HistoryMinHeight - Tol, $"history {view.HistoryList.ActualHeight}");

        // Every row comes into the visible part of the slot by scrolling
        AssertEveryRowReachable(view, view, new Rect(0, 0, slotW, slotH), view.UpdateLayout);

        // The part as a whole: its full height is the scroll extent of the slot, so the history below is reachable too
        Assert.Equal(view.RightPanel.ActualHeight, view.RightRoot.ExtentHeight, 1);
        view.RightRoot.ScrollToEnd();
        view.UpdateLayout();
        Assert.False(LayoutChecks.Exceeds(Bounds(view.HistoryList, view), new Rect(0, 0, slotW, slotH)));
    });

    [Fact]
    [Trait("Test", "T-UI-07")]
    public void In_a_maximized_slot_all_rows_show_without_scrolling() => Sta.Run(() =>
    {
        var view = LayoutMonitor(1854, 998);
        Assert.Equal(AllRowsHeight, view.MonitorScroll.ViewportHeight, 1);
        Assert.Equal(AllRowsHeight, view.MonitorScroll.ExtentHeight, 1);
        Assert.True(view.RightRoot.ExtentHeight <= view.RightRoot.ViewportHeight + Tol,
            $"extent {view.RightRoot.ExtentHeight}, viewport {view.RightRoot.ViewportHeight}");
        Assert.Equal(998, view.RightRoot.ActualHeight, 1);
    });

    private static PitWallView LayoutMonitor(double width, double height)
    {
        var vm = new PitWallViewModel(new Refuse(), TimeProvider.System, zone: TimeZoneInfo.Utc);
        vm.ApplyFrame(LaneFrame());
        var view = new PitWallView(vm, PitWallPart.Monitor);
        var s = LabWorkspace.Sizes(DensityMode.Comfortable);
        view.Resources[LabWorkspace.SizeKeys.RowHeight] = s.RowHeight;
        view.Resources[LabWorkspace.SizeKeys.DataFontSize] = s.DataFontSize;
        view.Resources[LabWorkspace.SizeKeys.SecondaryFontSize] = s.SecondaryFontSize;
        view.Resources[LabWorkspace.SizeKeys.LabelFontSize] = s.LabelFontSize;
        view.Resources[LabWorkspace.SizeKeys.CaptionFontSize] = s.CaptionFontSize;
        view.Resources[LabWorkspace.SizeKeys.TextFontSize] = s.TextFontSize;
        // A literal size, no window and no monitor (DL-024); the viewport binding settles in the next passes
        for (int i = 0; i < 3; i++)
        {
            view.Measure(new Size(width, height));
            view.Arrange(new Rect(0, 0, width, height));
            view.UpdateLayout();
        }
        Assert.Equal(LaneCars, view.ViewModel.MonitorRows.Count);
        return view;
    }

    private static Rect Bounds(FrameworkElement e, System.Windows.Media.Visual root) => e.TransformToAncestor(root).TransformBounds(new Rect(e.RenderSize));

    /// <summary>Each monitor row, brought into view, lies inside the rows viewport and inside the visible slot.</summary>
    private static void AssertEveryRowReachable(PitWallView view, System.Windows.Media.Visual root, Rect slot, Action settle)
    {
        for (int i = 0; i < LaneCars; i++)
        {
            var row = Assert.IsAssignableFrom<FrameworkElement>(view.MonitorList.ItemContainerGenerator.ContainerFromIndex(i));
            row.BringIntoView();
            settle();
            var r = Bounds(row, root);
            var rows = Bounds(view.MonitorScroll, root);
            var part = Bounds(view.RightRoot, root);
            Assert.False(LayoutChecks.Exceeds(r, rows), $"row {i}: {r} past the rows viewport {rows}");
            Assert.False(LayoutChecks.Exceeds(r, part), $"row {i}: {r} past the visible part {part}");
            Assert.False(LayoutChecks.Exceeds(part, slot), $"the part {part} past the slot {slot}");
        }
    }

    // ================================================================== layer 3: the real window shell, hidden HWND

    [Theory]
    [Trait("Test", "T-UI-07")]
    [InlineData(1920, 1080, DensityMode.Comfortable)]
    [InlineData(1920, 1080, DensityMode.Compact)]
    [InlineData(1920, 1080, DensityMode.Large)]
    [InlineData(1366, 768, DensityMode.Comfortable)]
    [InlineData(1280, 720, DensityMode.Comfortable)]
    public void The_monitor_stays_inside_its_slot_of_the_Pit_Wall_workspace(int width, int height, DensityMode density) => Sta.Run(() =>
    {
        string dir = TempDir();
        var stage = new CaptureStage(new CaptureSize(width, height), density, WorkspaceId.PitWall, new Refuse(), new TrackMapStore(dir));
        try
        {
            stage.Attach(LaneFrame());
            var monitor = Assert.Single(stage.Find<PitWallView>(), v => v.Part == PitWallPart.Monitor);
            Assert.Equal(LaneCars, monitor.ViewModel.MonitorRows.Count);

            // The QA-13 signs (12 §8) inside the monitor slot: nothing past the slot or the window, no text cut without «…»
            var findings = LayoutChecks.Inspect(stage.Host).Where(f => f.Where.StartsWith("pitwall.monitor", StringComparison.Ordinal)).ToList();
            Assert.DoesNotContain(findings, f => f.Kind is LayoutFindingKind.OutsideSection or LayoutFindingKind.OutsideWindow or LayoutFindingKind.ClippedText);

            // The slot of the shell (automation id «rc-slot-pitwall.monitor», UI-01) and the rows reached by scrolling inside it
            var slotPanel = Assert.Single(stage.Find<FrameworkElement>(), e => System.Windows.Automation.AutomationProperties.GetAutomationId(e) == LayoutChecks.SlotPrefix + "pitwall.monitor");
            var slot = Bounds(slotPanel, stage.Host);
            Assert.Equal(AllRowsHeight, monitor.MonitorScroll.ExtentHeight, 1);
            Assert.True(monitor.MonitorScroll.ViewportHeight >= MonitorPartPanel.MonitorRowsMinHeight - Tol, $"rows viewport {monitor.MonitorScroll.ViewportHeight}");
            Assert.True(monitor.HistoryList.ActualHeight >= MonitorPartPanel.HistoryMinHeight - Tol, $"history {monitor.HistoryList.ActualHeight}");
            AssertEveryRowReachable(monitor, stage.Host, slot, () => stage.Host.UpdateLayout());
        }
        finally
        {
            stage.Dispose();
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    });
}
