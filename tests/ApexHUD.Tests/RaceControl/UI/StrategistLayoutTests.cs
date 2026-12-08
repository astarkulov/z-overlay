using System.Collections.Immutable;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using ApexHUD.Core.Diagnostics;
using ApexHUD.Core.RaceControl.Composition;
using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.RaceControl.Strategy;
using ApexHUD.Core.Telemetry;
using ApexHUD.Core.Telemetry.TrackMap;
using ApexHUD.Core.Theme;
using ApexHUD.Tests.RaceControl.Storage;
using ApexHUD.Tests.RaceControl.Strategy;
using ApexHUD.Tests.Support;
using ApexHUD.Windows.RaceControl.Controls.Charts;
using ApexHUD.Windows.RaceControl.Shell;
using ApexHUD.Windows.RaceControl.Views.Events;
using ApexHUD.Windows.RaceControl.Views.LiveTiming;
using ApexHUD.Windows.RaceControl.Views.Overview;
using ApexHUD.Windows.RaceControl.Views.Pace;
using ApexHUD.Windows.RaceControl.Views.Stints;
using ApexHUD.Windows.RaceControl.Views.Strategy;
using ApexHUD.Windows.RaceControl.Views.Teams;
using ApexHUD.Windows.RaceControl.Views.TrackMap;
using Xunit.Abstractions;
using LT = ApexHUD.Tests.RaceControl.UI.LiveTimingViewModelTests;

namespace ApexHUD.Tests.RaceControl.UI;

/// <summary>A command sink that records what the panels sent (they must send nothing for a selection).</summary>
internal sealed class RecordingSink : IRaceCommandSink
{
    public List<RaceCommand> Commands { get; } = new();

    public bool TryEnqueue(RaceCommand command)
    {
        Commands.Add(command);
        return true;
    }
}

/// <summary>
/// UI-04, layer 1 of DL-024 — the focus rule of 05 §3.2 (DL-041, DL-042) without WPF: «SelectedEntryId по умолчанию =
/// OwnEntryId». Each separation of the rule is its own test: the default follows OwnEntryId, also when it is assigned
/// automatically later; the user's choice is not replaced by a new OwnEntryId; clearing the choice returns to ours; the
/// focus never changes OwnEntryId and sends nothing (no camera, no command). Entry ids are literals.
/// </summary>
public class StrategistFocusRuleTests
{
    [Fact]
    public void Without_a_user_choice_the_focus_is_the_own_entry()
    {
        var sel = new ChartSelection();
        Assert.Null(sel.SelectedEntryId);
        int raised = 0;
        sel.SelectionChanged += (_, _) => raised++;

        sel.SetOwnEntry(7);
        Assert.Equal(7, sel.SelectedEntryId);
        Assert.Null(sel.UserSelectedEntryId);
        Assert.Equal(7, sel.OwnEntryId);
        Assert.True(sel.FollowsOwnEntry);
        Assert.Equal(1, raised);
        Assert.Equal(1, sel.Version);
    }

    [Fact]
    public void An_automatic_own_entry_assigned_later_is_followed_while_nothing_is_selected()
    {
        var sel = new ChartSelection();
        sel.SetOwnEntry(null);            // no own entry yet: nothing to follow
        Assert.Null(sel.SelectedEntryId);
        Assert.Equal(0, sel.Version);

        sel.SetOwnEntry(12);              // OwnEntryAssigned{Auto} reaches the frame
        Assert.Equal(12, sel.SelectedEntryId);
        sel.SetOwnEntry(4);               // reassigned
        Assert.Equal(4, sel.SelectedEntryId);
        Assert.Equal(2, sel.Version);
    }

    [Fact]
    public void A_new_own_entry_does_not_replace_the_users_choice()
    {
        var sel = new ChartSelection();
        sel.SetOwnEntry(7);
        sel.Select(21);
        long version = sel.Version;
        int raised = 0;
        sel.SelectionChanged += (_, _) => raised++;

        sel.SetOwnEntry(9);
        Assert.Equal(21, sel.SelectedEntryId);
        Assert.Equal(21, sel.UserSelectedEntryId);
        Assert.Equal(9, sel.OwnEntryId);
        Assert.Equal(0, raised);          // the focus did not move: no panel redraws
        Assert.Equal(version, sel.Version);
    }

    [Fact]
    public void Choosing_our_own_team_explicitly_keeps_it_when_the_own_entry_changes()
    {
        var sel = new ChartSelection();
        sel.SetOwnEntry(7);
        sel.Select(7);                    // the user clicked our row
        Assert.False(sel.FollowsOwnEntry);
        sel.SetOwnEntry(9);
        Assert.Equal(7, sel.SelectedEntryId);
    }

    [Fact]
    public void Clearing_the_users_choice_returns_the_focus_to_the_own_entry()
    {
        var sel = new ChartSelection();
        sel.SetOwnEntry(7);
        sel.Select(21);
        sel.Select(null);
        Assert.Equal(7, sel.SelectedEntryId);
        Assert.True(sel.FollowsOwnEntry);
    }

    [Fact]
    public void Selecting_never_changes_the_own_entry()
    {
        var sel = new ChartSelection();
        sel.SetOwnEntry(7);
        sel.Select(21);
        sel.Select(33);
        sel.Select(null);
        Assert.Equal(7, sel.OwnEntryId);
    }

    [Fact]
    public void The_table_focus_is_the_users_row_else_the_own_entry_of_the_frame()
    {
        var vm = new LiveTimingViewModel();
        int focusChanges = 0;
        vm.FocusChanged += (_, _) => focusChanges++;
        Apply(vm, LT.Frame(1, LT.Identity(12), ownEntry: 7));
        Assert.Null(vm.SelectedEntryId);   // UI-02 semantics kept: no row selected by the user
        Assert.Equal(7, vm.OwnEntryId);
        Assert.Equal(7, vm.FocusedEntryId);
        Assert.Equal(1, focusChanges);

        vm.ClickRow(3);
        Assert.Equal(3, vm.FocusedEntryId);
        Apply(vm, LT.Frame(2, LT.Identity(12), ownEntry: 9)); // a new own entry while the user has a row
        Assert.Equal(3, vm.SelectedEntryId);
        Assert.Equal(3, vm.FocusedEntryId);
        Assert.Equal(9, vm.OwnEntryId);

        vm.ClickRow(3);                    // second click clears (10 §9)
        Assert.Null(vm.SelectedEntryId);
        Assert.Equal(9, vm.FocusedEntryId);
    }

    [Fact]
    public void The_table_follows_an_own_entry_that_appears_only_later()
    {
        var vm = new LiveTimingViewModel();
        Apply(vm, LT.Frame(1, LT.Identity(12), ownEntry: 999) with { Summary = new RaceSummary() }); // 999: no row is ours
        Assert.Null(vm.FocusedEntryId);
        Apply(vm, LT.Frame(2, LT.Identity(12), ownEntry: 5));
        Assert.Equal(5, vm.FocusedEntryId);
    }

    [Fact]
    public void Team_focus_keeps_two_tables_and_the_charts_on_one_selection_and_sends_nothing()
    {
        var shell = new ShellViewModel(WorkspaceId.Strategist, DensityMode.Comfortable);
        var sel = new ChartSelection();
        var focus = new TeamFocus(shell, sel);
        var a = new LiveTimingViewModel();
        var b = new LiveTimingViewModel();
        focus.Attach(a);
        focus.Attach(b);
        var sink = new RecordingSink();

        shell.ApplyFrame(LT.Frame(1, LT.Identity(12), ownEntry: 4));
        Assert.Equal(4, sel.SelectedEntryId);       // default focus = own entry
        Assert.Null(a.SelectedEntryId);
        Assert.Null(b.SelectedEntryId);

        a.ClickRow(10);                              // a click in one table
        Assert.Equal(10, sel.SelectedEntryId);
        Assert.Equal(10, b.SelectedEntryId);         // the other table follows in the same call

        shell.ApplyFrame(LT.Frame(2, LT.Identity(12), ownEntry: 6)); // own entry reassigned
        Assert.Equal(10, sel.SelectedEntryId);
        Assert.Equal(10, a.SelectedEntryId);
        Assert.Equal(6, sel.OwnEntryId);

        sel.Select(2);                               // a chart lane click
        Assert.Equal(2, a.SelectedEntryId);
        Assert.Equal(2, b.SelectedEntryId);

        b.ClickRow(2);                               // second click clears: back to ours
        Assert.Null(a.SelectedEntryId);
        Assert.Equal(6, sel.SelectedEntryId);

        Assert.Empty(sink.Commands);                 // nothing was sent: no SetOwnEntry, no camera
        Assert.Equal(6, shell.Frame.Summary.OwnEntryId);
    }

    [Fact]
    public void Clicking_our_own_row_selects_it_in_every_table_although_the_focus_stays()
    {
        var shell = new ShellViewModel(WorkspaceId.Strategist, DensityMode.Comfortable);
        var sel = new ChartSelection();
        var focus = new TeamFocus(shell, sel);
        var a = new LiveTimingViewModel();
        var b = new LiveTimingViewModel();
        focus.Attach(a);
        focus.Attach(b);
        shell.ApplyFrame(LT.Frame(1, LT.Identity(12), ownEntry: 4));
        a.ClickRow(4);
        Assert.Equal(4, b.SelectedEntryId);
        Assert.False(sel.FollowsOwnEntry);
        a.ClickRow(4);
        Assert.Null(b.SelectedEntryId);
        Assert.True(sel.FollowsOwnEntry);
        Assert.Equal(4, sel.SelectedEntryId);
    }

    [Fact]
    public void The_team_card_clear_button_returns_to_ours_without_touching_the_own_entry()
    {
        var sel = new ChartSelection();
        var sink = new RecordingSink();
        var card = new TeamCardViewModel(sel, commands: sink);
        sel.SetOwnEntry(7);
        card.ApplyFrame(LT.Frame(1, LT.Identity(12), ownEntry: 7));
        Assert.Equal(7, card.EntryId);
        Assert.False(card.CanClear);
        sel.Select(11);
        Assert.Equal(11, card.EntryId);
        Assert.True(card.CanClear);
        card.ClearSelection();
        Assert.Equal(7, card.EntryId);
        Assert.Equal(7, sel.OwnEntryId);
        Assert.Empty(sink.Commands);
    }

    internal static void Apply(LiveTimingViewModel vm, RaceControlFrame f)
    {
        vm.BeginFrame(f);
        while (!vm.ApplyStep(TimeSpan.Zero)) { }
    }
}

/// <summary>
/// UI-04, layer 1 — texts and rules of S-01, S-03, S-05, S-10 on synthetic contracts, expectations are literals of the
/// documents (10 §3, 09 §4.4, 07 §10, 04 §7.4) or hand-written; and the workspace template (10 §2.2, §12).
/// </summary>
public class StrategistPanelRuleTests
{
    private static RangeCell R(double lo, double mid, double hi, ValueOrigin o = ValueOrigin.Estimated) =>
        RangeCell.Known(lo, mid, hi, o, Freshness.Fresh, Strength.Medium);

    [Fact]
    public void Texts_follow_the_examples_of_the_documents()
    {
        Assert.Equal("P1 (P1–P2)", StrategyText.NetFull(R(1, 1, 2)));      // 10 §3 «Net P1 (P1–P2)»
        Assert.Equal("P3 (P3–P5)", StrategyText.NetFull(R(3, 3, 5)));      // 10 §3 «Net P3 (P3–P5)»
        Assert.Equal("P4 (3–5)", StrategyText.NetShort(R(3, 4, 5)));       // 09 §4.4 table cell
        Assert.Equal("2 (2–3)", StrategyText.Count(R(2, 2, 3)));           // 04 §3 p.3 «2 (2–3)»
        Assert.Equal("54–57", StrategyText.Laps(R(54, 55, 57, ValueOrigin.Predicted))); // 04 §3 p.3 «54–57»
        Assert.Equal(StrategyText.Dash, StrategyText.NetFull(RangeCell.Unknown));        // unknown ≠ 0
        Assert.Equal("-2.1", StrategyText.SignedSeconds(-2.1));            // 09 §4.2: ASCII minus
        Assert.Equal("▲ 4.8", StrategyText.ExplanationShift(new ChangeExplanation { Contribution = 4.8 }));
        Assert.Equal("▼ 2.1", StrategyText.ExplanationShift(new ChangeExplanation { Contribution = -2.1 }));
        Assert.Equal("23 с", StrategyText.Duration(23));
        Assert.Equal("0.1 с", StrategyText.Age(0.1));                       // 10 §3 «данные свежие · 0.1 с»
    }

    [Fact]
    public void A_stall_alert_reads_as_the_hint_of_07_4_4()
    {
        var a = new StrategyAlert { Kind = AlertKind.StationaryLonger, EntryId = -1, Value = 41.2, Reference = 31.1 };
        string text = StrategyText.AlertText(in a, null);
        // 07 §4.4: «Стоянка #63 41.2 с при обычных 31.1 с — возможно шины или пилот, проверьте» (car unknown here: «#?»)
        Assert.StartsWith("Стоянка #? 41.2 с при обычных 31.1 с", text);
        Assert.Contains("проверьте", text);
        Assert.Equal("ПИТ ⚠", StrategyText.AlertTag(AlertKind.StationaryLonger));
    }

    private static LiveRaceSample Fuel(OwnFuelSample fuel) => new() { OwnFuel = fuel };

    // 07 §5.1 E7b (b = 3.10 л/круг, F_now = 40.0 л, m = 1): s = 3.10 − 40/15 = 0.4333 to the planned stop (D = 14),
    // s = 3.10 − 40/13 = 0.0231 to the finish (D = 12). The values are the literals of the document, not computed here.
    private const double E7bToStop = 0.4333, E7bToFinish = 0.0231;
    private const int OwnId = 7;

    private static StrategyAlert SaveAlert(double value, double stopLap, double time = 1000, int entry = OwnId) => new()
    {
        Kind = AlertKind.FuelSaveNeeded, Severity = AlertSeverity.Warning, EntryId = entry, SessionTime = time,
        Value = value, Reference = stopLap,
    };

    private static OwnFuelSample E7bFuel(int stopsLeft, double phase2Save = double.NaN) => new()
    {
        Available = true, Confidence = FuelConfidence.Good, BurnPerLap = 3.10, FuelLevelLiters = 40.0,
        PitStopsRemaining = stopsLeft, RaceLapsRemaining = 12, LapsOnFuel = 40.0 / 3.10, SaveNeededPerLap = phase2Save,
    };

    private static RowModel OwnRow(int lapsDone) =>
        LT.Row(OwnId, 3, 2) with { Laps = ValueCell.Known(lapsDone, ValueOrigin.Observed, Freshness.Fresh) };

    /// <summary>History with entries 0…7 (index = EntryId), our entry 7 with the given pit visits.</summary>
    private static RaceHistoryState OwnHistory(params PitVisit[] ownVisits) =>
        ApexHUD.Tests.RaceControl.Charts.ChartData.History(
            Enumerable.Range(0, OwnId + 1).Select(i => ApexHUD.Tests.RaceControl.Charts.ChartData.Entry(
                i, (10 + i).ToString(System.Globalization.CultureInfo.InvariantCulture), "Team " + (char)('A' + i),
                visits: i == OwnId ? ownVisits : null)),
            own: OwnId);

    [Fact]
    public void Fuel_tile_answers_Q6_with_save_or_no_save()
    {
        // 07 §5.1, DL-046: the tile shows the needed saving s of the strategy alert, as an estimate, to the stop or the finish
        var current = new FuelSaveFocus(FuelSaveState.Current, SaveAlert(E7bToStop, 100));
        var save = StrategySummaryViewModel.FuelTile(Fuel(E7bFuel(stopsLeft: 1)), hasOwn: true, hasStrategy: true, current);
        Assert.Equal("экономить 0.43 л/кр", save.Value);
        Assert.Equal("до пита на круге 100 · оценка", save.Detail);
        Assert.Equal(PlanTone.Action, save.Tone);

        var finish = new FuelSaveFocus(FuelSaveState.Current, SaveAlert(E7bToFinish, double.NaN));
        var last = StrategySummaryViewModel.FuelTile(Fuel(E7bFuel(stopsLeft: 0)), hasOwn: true, hasStrategy: true, finish);
        Assert.Equal("экономить 0.02 л/кр", last.Value);
        Assert.Equal("до финиша · оценка", last.Detail);
        Assert.Equal(PlanTone.Action, last.Tone);

        // the phase-2 SaveNeededPerLap is not the answer: 0.12 without a strategy alert is «✓ не экономить», not «экономить 0.12»
        // (last stint, usable fuel data with tank and F_now: the alert had a reliable D = L_rem and was not raised)
        var phase2Only = StrategySummaryViewModel.FuelTile(Fuel(new OwnFuelSample
        {
            Available = true, Confidence = FuelConfidence.Good, BurnPerLap = 2.62, PitStopsRemaining = 0, TankLiters = 80, FuelLevelLiters = 30.1,
            SaveNeededPerLap = 0.12, RaceLapsRemaining = 12, LapsOnFuel = 11.5,
        }), hasOwn: true, hasStrategy: true, FuelSaveFocus.None);
        Assert.Equal("✓ не экономить", phase2Only.Value);
        Assert.Equal("до финиша хватает", phase2Only.Detail);
        Assert.DoesNotContain("0.12", phase2Only.Value + phase2Only.Detail);

        var enough = StrategySummaryViewModel.FuelTile(Fuel(new OwnFuelSample
        {
            Available = true, Confidence = FuelConfidence.Good, BurnPerLap = 2.62, PitStopsRemaining = 0, TankLiters = 80, FuelLevelLiters = 40,
            SaveNeededPerLap = 0, RaceLapsRemaining = 12,
        }), hasOwn: true, hasStrategy: true, FuelSaveFocus.None);
        Assert.Equal("✓ не экономить", enough.Value);
        Assert.Equal("до финиша хватает", enough.Detail);
        Assert.Equal(PlanTone.Good, enough.Tone);

        // UI-10M (DL-065, 10 §2.2 Q6): no alert is not «✓» where the alert could not be raised — neutral «—», no conclusion.
        // Stops still ahead: D needs the planned stop K_next, unknown to the tile (DL-044 is not changed)
        var beforePit = StrategySummaryViewModel.FuelTile(Fuel(new OwnFuelSample
        {
            Available = true, Confidence = FuelConfidence.Good, BurnPerLap = 2.62, PitStopsRemaining = 2, TankLiters = 80, FuelLevelLiters = 36.7,
            SaveNeededPerLap = 1.3, RaceLapsRemaining = 40, LapsOnFuel = 14.0,
        }), hasOwn: true, hasStrategy: true, FuelSaveFocus.None);
        Assert.Equal(StrategyText.Dash, beforePit.Value);
        Assert.Equal("нет данных о плановом пите", beforePit.Detail);
        Assert.Equal(PlanTone.Unknown, beforePit.Tone);

        // fuel data not usable (07 §5.1 StopsModel.IsUsable): unknown tank, unknown race end, unknown F_now
        foreach (var poor in new[]
        {
            new OwnFuelSample { Available = true, Confidence = FuelConfidence.Good, BurnPerLap = 2.62, PitStopsRemaining = 0, FuelLevelLiters = 40, RaceLapsRemaining = 12 },
            new OwnFuelSample { Available = true, Confidence = FuelConfidence.Good, BurnPerLap = 2.62, PitStopsRemaining = 0, TankLiters = 80, FuelLevelLiters = 40 },
            new OwnFuelSample { Available = true, Confidence = FuelConfidence.Good, BurnPerLap = 2.62, PitStopsRemaining = 0, TankLiters = 80, RaceLapsRemaining = 12 },
        })
        {
            var tile = StrategySummaryViewModel.FuelTile(Fuel(poor), hasOwn: true, hasStrategy: true, FuelSaveFocus.None);
            Assert.Equal(StrategyText.Dash, tile.Value);
            Assert.Equal("мало данных для вывода", tile.Detail);
            Assert.Equal(PlanTone.Unknown, tile.Tone);
        }

        // our car on pit road: the stop being made is the planned one, its fuel is changing (07 §5.1): no conclusion
        var cars = Enumerable.Range(0, LiveRaceSample.MaxCars).Select(i => new LiveCarSample { OnPitRoad = i == 3 }).ToImmutableArray();
        var inPits = StrategySummaryViewModel.FuelTile(new LiveRaceSample
        {
            PlayerCarIdx = 3, Cars = cars,
            OwnFuel = new OwnFuelSample
            {
                Available = true, Confidence = FuelConfidence.Good, BurnPerLap = 2.62, PitStopsRemaining = 0, TankLiters = 80, FuelLevelLiters = 40, RaceLapsRemaining = 12,
            },
        }, hasOwn: true, hasStrategy: true, FuelSaveFocus.None);
        Assert.Equal(StrategyText.Dash, inPits.Value);
        Assert.Equal(PlanTone.Unknown, inPits.Tone);

        // an alert that no longer matches the plan: unknown «—», never «✓» (the episode may still be on)
        var outdated = StrategySummaryViewModel.FuelTile(Fuel(E7bFuel(stopsLeft: 1)), hasOwn: true, hasStrategy: true,
            new FuelSaveFocus(FuelSaveState.Outdated, SaveAlert(E7bToStop, 100)));
        Assert.Equal(StrategyText.Dash, outdated.Value);
        Assert.Equal(PlanTone.Unknown, outdated.Tone);

        // before the first strategy computation there is no answer to Q6
        var noStrategy = StrategySummaryViewModel.FuelTile(Fuel(E7bFuel(stopsLeft: 0, phase2Save: 0.12)), hasOwn: true, hasStrategy: false, FuelSaveFocus.None);
        Assert.Equal(StrategyText.Dash, noStrategy.Value);
        Assert.Equal("стратегия ещё не посчитана", noStrategy.Detail);

        // a crew member or a spectator: no fuel data, «—» with the reason, never 0 (L-05)
        var crew = StrategySummaryViewModel.FuelTile(Fuel(new OwnFuelSample { Available = false }), hasOwn: true, hasStrategy: true, current);
        Assert.Equal(StrategyText.Dash, crew.Value);
        Assert.Equal(PlanTone.Unknown, crew.Tone);
        Assert.Equal(StrategyText.Dash, StrategySummaryViewModel.FuelTile(null, hasOwn: false, hasStrategy: true, FuelSaveFocus.None).Value);

        foreach (var tile in new[] { save, last })
        {
            string text = tile.Value + " " + tile.Detail;
            Assert.DoesNotContain("гарант", text);
            Assert.DoesNotContain("достиж", text);
            Assert.DoesNotContain("доехать", text);
        }
    }

    [Fact]
    public void The_fuel_alert_text_is_the_needed_saving_to_the_stop_or_the_finish()
    {
        // 07 §5.1: «нужно ≈ s л/круг до планового пита на круге K» or «… до финиша» with «оценка»; Alerts.FuelSaveText (DL-046)
        var toStop = SaveAlert(E7bToStop, 100);
        Assert.Equal("Топливо: нужно ≈ 0.43 л/круг до планового пита на круге 100 (оценка)", StrategyText.AlertText(in toStop, null));
        var toFinish = SaveAlert(E7bToFinish, double.NaN);
        Assert.Equal("Топливо: нужно ≈ 0.02 л/круг до финиша (оценка)", StrategyText.AlertText(in toFinish, null));
        foreach (var text in new[] { StrategyText.AlertText(in toStop, null), StrategyText.AlertText(in toFinish, null) })
        {
            Assert.DoesNotContain("без ещё одной остановки", text);
            Assert.DoesNotContain("гарант", text);
            Assert.DoesNotContain("достиж", text);
        }
        Assert.Equal("СТРАТ", StrategyText.AlertTag(AlertKind.FuelSaveNeeded));
    }

    [Fact]
    public void The_fuel_tile_takes_s_from_the_newest_alert_of_our_stint_only()
    {
        var rival = new StrategyAlert { Kind = AlertKind.RivalPitEntry, EntryId = 3, SessionTime = 1100, Value = 2 };
        var snapshot = new StrategySnapshot { Version = 1, Alerts = [SaveAlert(0.5, 50, time: 400), SaveAlert(E7bToStop, 100), rival] };
        var fuel = E7bFuel(stopsLeft: 1);

        // the newest FuelSaveNeeded of ours, its stop lap 100 still ahead (90 laps done), no pit after it
        var current = StrategySummaryViewModel.CurrentFuelSave(snapshot, OwnHistory(new PitVisit { VisitNumber = 1, EntryTime = 500, ExitTime = 560 }),
            OwnId, fuel, OwnRow(90));
        Assert.Equal(FuelSaveState.Current, current.State);
        Assert.Equal(E7bToStop, current.Alert.Value);
        Assert.Equal(100, current.Alert.Reference);

        // we pitted after the alert: its stint is over, the condition cleared on pit road — no saving known for this stint
        var pitted = StrategySummaryViewModel.CurrentFuelSave(snapshot, OwnHistory(new PitVisit { VisitNumber = 2, EntryTime = 1200 }), OwnId, fuel, OwnRow(99));
        Assert.Equal(FuelSaveState.None, pitted.State);

        // lap K completed without a pit, or the stops left no longer match the target: outdated (unknown), not «✓»
        Assert.Equal(FuelSaveState.Outdated, StrategySummaryViewModel.CurrentFuelSave(snapshot, OwnHistory(), OwnId, fuel, OwnRow(100)).State);
        Assert.Equal(FuelSaveState.Outdated, StrategySummaryViewModel.CurrentFuelSave(snapshot, OwnHistory(), OwnId, E7bFuel(stopsLeft: 0), OwnRow(90)).State);
        // the alert of another own entry is not ours
        Assert.Equal(FuelSaveState.Outdated, StrategySummaryViewModel.CurrentFuelSave(snapshot, OwnHistory(), 5, fuel, null).State);

        // to the finish: current while no stop is left
        var last = new StrategySnapshot { Version = 2, Alerts = [SaveAlert(E7bToFinish, double.NaN)] };
        var toFinish = StrategySummaryViewModel.CurrentFuelSave(last, OwnHistory(), OwnId, E7bFuel(stopsLeft: 0), OwnRow(388));
        Assert.Equal(FuelSaveState.Current, toFinish.State);
        Assert.Equal(E7bToFinish, toFinish.Alert.Value);
        Assert.Equal(FuelSaveState.Outdated, StrategySummaryViewModel.CurrentFuelSave(last, OwnHistory(), OwnId, fuel, OwnRow(388)).State);

        // no alert, no strategy: none
        Assert.Equal(FuelSaveState.None, StrategySummaryViewModel.CurrentFuelSave(new StrategySnapshot { Alerts = [rival] }, OwnHistory(), OwnId, fuel, OwnRow(90)).State);
        Assert.Equal(FuelSaveState.None, StrategySummaryViewModel.CurrentFuelSave(null, OwnHistory(), OwnId, fuel, OwnRow(90)).State);
    }

    [Fact]
    public void The_fuel_tile_of_S03_shows_the_same_s_as_the_alert()
    {
        var history = OwnHistory();
        var alert = SaveAlert(E7bToStop, 100);
        var frame = new RaceControlFrame
        {
            FrameSeq = 1, HistoryVersion = 1, StrategyVersion = 1, SessionTime = 1001,
            Summary = new RaceSummary { OwnEntryId = OwnId },
            Rows = [OwnRow(90)],
            // the phase-2 SaveNeededPerLap differs (0.90): the tile must not show it
            Live = Fuel(E7bFuel(stopsLeft: 1, phase2Save: 0.90)),
            History = history,
            Strategy = new StrategySnapshot { Version = 1, HistoryVersion = 1, SessionTime = 1000, Alerts = [alert] },
        };
        var vm = new StrategySummaryViewModel(new ChartSelection());
        vm.ApplyFrame(frame);
        Assert.Equal("экономить 0.43 л/кр", vm.Fuel.Value);
        Assert.Equal("до пита на круге 100 · оценка", vm.Fuel.Detail);
        Assert.Equal(PlanTone.Action, vm.Fuel.Tone);
        // the feed line of the same alert carries the same number and lap
        Assert.Equal("Топливо: нужно ≈ 0.43 л/круг до планового пита на круге 100 (оценка)", StrategyText.AlertText(in alert, history));

        // after our pit the alert of the old stint no longer drives the tile
        vm.ApplyFrame(frame with
        {
            FrameSeq = 2, HistoryVersion = 2,
            History = OwnHistory(new PitVisit { VisitNumber = 1, EntryTime = 1300 }),
        });
        // … and, with a stop still ahead, no alert is no conclusion either (UI-10M, DL-065): neutral «—», not «✓»
        Assert.Equal(StrategyText.Dash, vm.Fuel.Value);
        Assert.Equal(PlanTone.Unknown, vm.Fuel.Tone);
        vm.Detach();
    }

    [Fact]
    public void Net_table_has_the_leader_us_one_neighbour_each_side_and_the_selected_team()
    {
        // 9 entries of one class, net positions 1…9 by EntryId 101…109; we are 105 (P5), the user selected 108 (P8)
        var entries = new EntryStrategy?[110];
        var rows = new Dictionary<int, RowModel>();
        for (int p = 1; p <= 9; p++)
        {
            int id = 100 + p;
            entries[id] = new EntryStrategy { EntryId = id, NetPosition = R(p, p, p), NetGap = R(p * 10, p * 10, p * 10) };
            rows[id] = LT.Row(id, p, p, classIndex: 2);
        }
        var s = new StrategySnapshot { Version = 1, Entries = [.. entries] };
        var order = StrategySummaryViewModel.NetOrder(s, rows, LT.Classes[2].Id);
        var table = StrategySummaryViewModel.BuildTable(order, s, null, rows, own: 105, selected: 108);

        Assert.Equal(new[] { 101, 104, 105, 106, 108 }, table.Select(r => r.EntryId));
        Assert.Equal(NetRowRole.Leader, table[0].Role);
        Assert.Equal(NetRowRole.Own, table[2].Role);
        Assert.Equal(NetRowRole.Selected, table[4].Role);
        Assert.Equal("мы", table[2].Gap);
        Assert.Equal("-40.0", table[0].Gap);  // 10 − 50 s: the leader is 40 s ahead of us after the pits
        Assert.Equal("+30.0", table[4].Gap);  // 80 − 50
        Assert.Equal("P1", table[0].Net);
    }

    [Fact]
    public void History_chip_reads_as_the_example_of_10_3()
    {
        // Race from session time 100 s, history from the start, one gap of 23 s, recording on:
        // 10 §3 «История с 00:00 · запись вкл · 1 разрыв 23 с»
        var timeline = new TimelineInfo
        {
            TimelineId = Guid.NewGuid(), RaceKey = new RaceKey { Space = HistorySpace.Live, SubSessionId = 1 }, CoverageStartSessionTime = 100,
        };
        var h = RaceHistoryState.Empty(timeline) with
        {
            Session = new RaceSessionRecord { StartedSessionTime = 100 },
            Gaps = [new GapPeriod(GapReason.SourceStale, 1300, 1323, 0, 0, 0, 1, 50)],
        };
        var f = new RaceControlFrame
        {
            History = h,
            Summary = new RaceSummary { CoverageStartSessionTime = 100, GapCount = 1 },
            Recording = new RecordingStatusView { State = RecordingState.Recording },
        };
        var (chip, tone, _, gaps) = RaceOverviewViewModel.HistoryText(f);
        Assert.Equal("История с 00:00 · запись вкл · 1 разрыв 23 с", chip);
        Assert.Equal(ChipTone.Warning, tone);
        var g = Assert.Single(gaps);
        Assert.Equal("20:00", g.From);       // 1300 − 100 = 1200 s
        Assert.Equal("23 с", g.Duration);
    }

    [Fact]
    public void Freshness_chip_shows_the_age_of_the_data_measured_by_the_ui_clock()
    {
        var now = TimeSpan.FromSeconds(50);
        var vm = new RaceOverviewViewModel(() => now);
        var live = new LiveRaceSample { Freshness = Freshness.Fresh, SessionTime = 1000 };
        vm.ApplyFrame(new RaceControlFrame { Live = live, Summary = new RaceSummary { DataFreshness = Freshness.Fresh } });
        now += TimeSpan.FromSeconds(0.1);
        vm.Tick();
        Assert.Equal("данные свежие · 0.1 с", vm.Freshness);   // 10 §3
        now += TimeSpan.FromSeconds(41);                         // the source froze: the same sample, the age grows
        vm.ApplyFrame(new RaceControlFrame { Live = live, Summary = new RaceSummary { DataFreshness = Freshness.Stale } });
        Assert.Equal("данные устарели · 41 с", vm.Freshness);
    }

    [Fact]
    public void Events_fold_repeats_filter_by_kind_and_mark_the_pinned_moment()
    {
        EventItem I(double t, string tag, string text, EventCategory c, bool alert = false) =>
            new("k" + t, t, "", tag, text, 3, c, alert);
        var list = new List<EventItem>
        {
            I(30, "ФЛАГ", "Флаг: жёлтый · FCY", EventCategory.Flags),
            I(20, "ФЛАГ", "Флаг: жёлтый · FCY", EventCategory.Flags),
            I(10, "ПИТ", "#3 въехал на пит-лейн · визит 1", EventCategory.Pits),
            I(5, "ПИТ ⚠", "Стоянка #3 41.2 с при обычных 31.1 с", EventCategory.Pits, alert: true),
        };
        var folded = RaceEventsViewModel.Fold(list);
        Assert.Equal(3, folded.Count);
        Assert.Equal(2, folded[0].Repeat);                               // «×2»
        Assert.True(RaceEventsViewModel.Passes(folded[2], EventFilter.Alerts));
        Assert.False(RaceEventsViewModel.Passes(folded[1], EventFilter.Alerts));
        Assert.True(RaceEventsViewModel.Passes(folded[1], EventFilter.Pits));
        Assert.False(RaceEventsViewModel.Passes(folded[0], EventFilter.Pits));

        var marked = RaceEventsViewModel.MarkPinned([.. folded], 12);   // pinned at 12 s: the line of 10 s
        Assert.Equal(new[] { false, true, false }, marked.Select(x => x.IsAtPinned));
    }

    [Fact]
    public void Alerts_in_the_feed_keep_their_reason_and_are_not_repeated()
    {
        var sel = new ChartSelection();
        var now = TimeSpan.Zero;
        var vm = new RaceEventsViewModel(sel, clock: () => now, filter: EventFilter.Alerts);
        var timeline = new TimelineInfo { TimelineId = Guid.NewGuid(), RaceKey = new RaceKey { Space = HistorySpace.Simulation, ScenarioId = "synthetic" } };
        var h = RaceHistoryState.Empty(timeline);
        var alert = new StrategyAlert { Kind = AlertKind.StationaryShorter, EntryId = 2, SessionTime = 500, Value = 18.4, Reference = 31.0, DedupKey = 77 };
        var f1 = new RaceControlFrame { HistoryVersion = 1, StrategyVersion = 1, History = h, Alerts = [alert] };
        vm.ApplyFrame(f1);
        now += TimeSpan.FromSeconds(2);
        vm.ApplyFrame(f1 with { HistoryVersion = 2, StrategyVersion = 2 });   // the same alert again
        var item = Assert.Single(vm.Items);
        Assert.Equal(1, vm.AlertCount);
        Assert.True(item.IsAlert);
        Assert.Contains("при обычных 31.0 с", item.Text);                    // the reason: the usual stall (07 §4.4)
        Assert.Contains("проверьте", item.Text);

        vm.GoToEvent(item);                                                    // a click selects the team
        Assert.Equal(2, sel.SelectedEntryId);
    }

    [Fact]
    public void Events_are_rebuilt_at_most_once_a_second()
    {
        var now = TimeSpan.Zero;
        var vm = new RaceEventsViewModel(new ChartSelection(), clock: () => now);
        var timeline = new TimelineInfo { TimelineId = Guid.NewGuid(), RaceKey = new RaceKey { Space = HistorySpace.Simulation, ScenarioId = "synthetic" } };
        var h = RaceHistoryState.Empty(timeline);
        for (int i = 1; i <= 4; i++)                  // four frames in one second (4 Hz)
        {
            vm.ApplyFrame(new RaceControlFrame { HistoryVersion = i, History = h });
            now += TimeSpan.FromSeconds(0.25);
        }
        Assert.Equal(1, vm.RebuildCount);
        vm.Tick();                                      // 1 s after the first build: the pending version is built
        Assert.Equal(2, vm.RebuildCount);
    }

    [Fact]
    public void Strategist_answers_are_where_10_2_2_puts_them()
    {
        var ws = Workspaces.Get(WorkspaceId.Strategist);
        Assert.Equal(new[] { "Q1", "Q2", "Q3", "Q4", "Q5", "Q6", "Q7", "Q8" }, Workspaces.StrategistAnswers.Select(a => a.Question));
        Assert.Equal(Enumerable.Range(1, 8).Select(i => "rc-q" + i), Workspaces.StrategistAnswers.Select(a => a.AutomationId));
        foreach (var a in Workspaces.StrategistAnswers)
        {
            var slot = ws.FindSlot(a.SlotKey);
            Assert.NotNull(slot);
            Assert.True(slot!.Contains(a.Section), a.Question);
        }
        // Q7 is Advanced (04 §2): absent from the MVP; all others are M
        Assert.Equal(new[] { "Q7" }, Workspaces.StrategistAnswers.Where(a => a.Stage == SectionStage.Advanced).Select(a => a.Question));
    }

    [Fact]
    public void Secondary_panels_fold_and_the_strategy_panel_never_does()
    {
        Assert.Equal(new[] { SectionId.Stints, SectionId.PaceAnalysis, SectionId.RaceEvents }, Workspaces.SecondarySections.OrderBy(s => s));
        foreach (var w in Workspaces.All)
            foreach (var slot in w.Slots)
            {
                if (slot.Contains(SectionId.Strategy)) Assert.False(slot.Collapsible, slot.Key);
                else if (slot.Tabs.Any(t => Workspaces.SecondarySections.Contains(t.Section))) Assert.True(slot.Collapsible, slot.Key);
            }
        var shell = new ShellViewModel(WorkspaceId.Strategist, DensityMode.Comfortable);
        Assert.False(shell.ToggleCollapsed("strategist.strategy"));
        Assert.True(shell.ToggleCollapsed("strategist.stints"));
        Assert.True(shell.ToggleCollapsed("strategist.charts"));
        Assert.True(shell.IsCollapsed("strategist.charts"));
    }
}

/// <summary>
/// Synthetic endurance data for the WPF layer (DL-024 layer 3): SC-14 of the phase 3 simulator (60 cars, three classes,
/// 24 h team race, synthetic names «Sim Team NN»), through the production pipeline (<see cref="RaceControlPipeline"/>),
/// with the strategy of MATH-02 (<see cref="StrategyEngine"/>, manual clock, a computation every 30 s of race) and the
/// INT-02 composer. The run goes on (at least <see cref="MinSeconds"/>) until the strategy ranks at least
/// <see cref="MinRanked"/> teams of our class by net position, at most <see cref="MaxSeconds"/>; the last frames are
/// kept. Built once for the class; frames are immutable.
/// </summary>
internal sealed class StrategistScenario
{
    public const string ScenarioId = "SC-14";
    public const double MinSeconds = 3600, MaxSeconds = 6 * 3600, StepSeconds = 30;
    public const int MinRanked = 5, KeptFrames = 10;

    private static readonly Lazy<StrategistScenario> s_data = new(() => new StrategistScenario());

    public static StrategistScenario Data => s_data.Value;

    public ImmutableArray<RaceControlFrame> Frames { get; }
    public RaceControlFrame Final => Frames[^1];
    public double RaceSeconds { get; }
    public double BuildSeconds { get; }
    public int StrategyErrors { get; }
    public ImmutableArray<string> Faults { get; }

    public static int RankedInOwnClass(RaceControlFrame f)
    {
        if (f.Strategy is not { } s || f.Summary.OwnClassId < 0) return 0;
        var cls = f.Rows.Where(r => r.ClassId == f.Summary.OwnClassId).Select(r => r.EntryId).ToHashSet();
        return s.Entries.Count(e => e is { NetPosition.IsKnown: true } && cls.Contains(e.EntryId));
    }

    private StrategistScenario()
    {
        var sw = Stopwatch.StartNew();
        using var p = new RaceControlPipeline(ScenarioId);
        var live = new FakeLiveView();
        var time = new FakeTime();
        int errors = 0;
        using var engine = new StrategyEngine(p.History, live, time: time, logError: (_, _) => errors++);
        var composer = new RaceControlComposer();
        var frames = new Queue<RaceControlFrame>();
        double t = 0;
        while (t < MaxSeconds)
        {
            t += StepSeconds;
            p.RunTo(t);
            live.Current = p.Sample;
            time.Advance(TimeSpan.FromSeconds(1.5));
            engine.Step();
            var f = composer.Compose(p.Sample, p.History.Current, engine.Current, p.History.Version);
            frames.Enqueue(f);
            if (frames.Count > KeptFrames) frames.Dequeue();
            if (t >= MinSeconds && RankedInOwnClass(f) >= MinRanked) break;
        }
        Frames = [.. frames];
        RaceSeconds = t;
        StrategyErrors = errors;
        Faults = [.. p.Faults];
        BuildSeconds = sw.Elapsed.TotalSeconds;
    }
}

/// <summary>
/// UI-04, layer 3 of DL-024 — the real window with the views of UI-02…UI-04 registered by
/// <see cref="StrategistWorkspace.Register"/>, laid out in a hidden, never shown presentation source at the exact size in
/// DIP (<see cref="CaptureStage"/>), on the synthetic endurance data of <see cref="StrategistScenario"/>.
/// UX-01: the answers Q1–Q8 (Q7 absent in the MVP) are visible without scrolling and without clicks at 1920 × 1080
/// fullscreen and maximized (≈ 1001 DIP high, 10 §2.4), in Compact and Comfortable. UX-05: a click on a row updates every
/// panel in the same call. The sizes are the scene's, not the developer's monitor.
/// </summary>
public class StrategistLayoutTests
{
    private readonly ITestOutputHelper _out;

    public StrategistLayoutTests(ITestOutputHelper output) => _out = output;

    private static string TempDir(string tag) => Path.Combine(Path.GetTempPath(), "ApexHUD.Tests", "ui04-" + tag + "-" + Guid.NewGuid().ToString("N"));

    private sealed class Stage : IDisposable
    {
        private readonly string _dir;

        public Stage(CaptureSize size, DensityMode density, WorkspaceId workspace, IReadOnlyList<RaceControlFrame> frames, RecordingSink sink)
        {
            _dir = TempDir("stage");
            Inner = new CaptureStage(size, density, workspace, sink, new TrackMapStore(_dir));
            Focus = StrategistWorkspace.Register(Inner.Window, Inner.Charts, sink, uiClock: () => TimeSpan.FromHours(1));
            for (int i = 0; i < frames.Count - 1; i++) Inner.Window.ApplyFrame(frames[i]);
            Inner.Attach(frames.Count > 0 ? frames[^1] : null);
        }

        public CaptureStage Inner { get; }
        public TeamFocus Focus { get; }

        public void Dispose()
        {
            Inner.Dispose();
            try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
        }
    }

    private static FrameworkElement? ById(DependencyObject root, string id)
    {
        if (root is FrameworkElement fe && AutomationProperties.GetAutomationId(fe) == id && fe.IsVisible) return fe;
        int n = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < n; i++)
            if (ById(VisualTreeHelper.GetChild(root, i), id) is { } found) return found;
        return null;
    }

    private static Rect Bounds(FrameworkElement e, System.Windows.Media.Visual root) => e.TransformToAncestor(root).TransformBounds(new Rect(e.RenderSize));

    private void AssertAnswersVisible(Stage stage, string label)
    {
        var host = stage.Inner.Host;
        var window = new Rect(0, 0, host.ActualWidth, host.ActualHeight);
        foreach (var a in Workspaces.StrategistAnswers)
        {
            var e = ById(host, a.AutomationId);
            if (a.Stage == SectionStage.Advanced)
            {
                Assert.True(e == null, $"{label}: {a.Question} is Advanced and must be absent in the MVP");
                continue;
            }
            Assert.True(e != null, $"{label}: {a.Question} «{a.AutomationId}» not found or not visible");
            Assert.True(e!.ActualWidth > 0 && e.ActualHeight > 0, $"{label}: {a.Question} has no size (dropped for lack of room)");
            var b = Bounds(e, host);
            Assert.False(LayoutChecks.Exceeds(b, window), $"{label}: {a.Question} {b} outside the window {window}");
            var slot = ById(host, LayoutChecks.SlotPrefix + a.SlotKey);
            Assert.True(slot != null, $"{label}: slot {a.SlotKey} not visible");
            var sb = Bounds(slot!, host);
            Assert.False(LayoutChecks.Exceeds(b, sb), $"{label}: {a.Question} {b} outside its slot {a.SlotKey} {sb}");
            for (DependencyObject? d = VisualTreeHelper.GetParent(e); d != null; d = VisualTreeHelper.GetParent(d))
                Assert.False(d is ScrollViewer, $"{label}: {a.Question} is inside a scroll viewer");
            _out.WriteLine($"{label}: {a.Question} {a.AutomationId} at {b.Left:0},{b.Top:0} {b.Width:0}×{b.Height:0} in {a.SlotKey}");
        }
        foreach (var sv in stage.Inner.Find<ScrollViewer>())
            Assert.True(sv.VerticalOffset == 0 && sv.HorizontalOffset == 0, $"{label}: a scroll viewer is scrolled ({sv.HorizontalOffset}, {sv.VerticalOffset})");

        // No clipped text and nothing past its panel in the panels of UI-04 (trimmed names with «…» are allowed, 09 §4.4)
        var bad = LayoutChecks.Inspect(host)
            .Where(f => f.Kind is LayoutFindingKind.ClippedText or LayoutFindingKind.OutsideSection or LayoutFindingKind.OutsideWindow)
            .Where(f => f.Where.StartsWith("strategist.strategy", StringComparison.Ordinal) || f.Where.StartsWith("strategist.team", StringComparison.Ordinal))
            .ToList();
        Assert.True(bad.Count == 0, label + ": " + string.Join("\n", bad));
        if (stage.Focus.Overview is { } overview)
        {
            var strip = LayoutChecks.Inspect(overview)
                .Where(f => f.Kind is LayoutFindingKind.ClippedText or LayoutFindingKind.OutsideWindow).ToList();
            Assert.True(strip.Count == 0, label + " S-01: " + string.Join("\n", strip));
        }
    }

    public static IEnumerable<object[]> Layouts()
    {
        foreach (var density in new[] { DensityMode.Comfortable, DensityMode.Compact })
        {
            yield return [1080, density];   // fullscreen 1920 × 1080
            yield return [1001, density];   // maximized: 1080 minus the taskbar and the caption (10 §2.4)
        }
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public void Answers_Q1_to_Q8_are_visible_without_scrolling_at_1920(int height, DensityMode density)
    {
        var data = StrategistScenario.Data;
        _out.WriteLine($"{StrategistScenario.ScenarioId} to {data.RaceSeconds:0} s built in {data.BuildSeconds:0.0} s wall time (class A), "
                       + $"{data.Final.Rows.Length} rows, strategy v{data.Final.StrategyVersion}, errors {data.StrategyErrors}, faults {data.Faults.Length}");
        Assert.Empty(data.Faults);
        Assert.NotNull(data.Final.Strategy);
        Sta.Run(() =>
        {
            using var stage = new Stage(new CaptureSize(1920, height), density, WorkspaceId.Strategist, data.Frames, new RecordingSink());
            AssertAnswersVisible(stage, $"1920×{height} {density}");

            // Panels show data, not placeholders
            var s03 = Assert.Single(stage.Inner.Find<StrategySummaryView>());
            var f = data.Final;
            var known = f.Strategy!.Entries.Where(e => e is { NetPosition.IsKnown: true }).ToList();
            _out.WriteLine($"own {f.Summary.OwnEntryId} class {f.Summary.OwnClassId}; strategy entries {f.Strategy.Entries.Count(e => e != null)}, net known {known.Count} "
                           + $"(own class {known.Count(e => f.Rows.Any(r => r.EntryId == e!.EntryId && r.ClassId == f.Summary.OwnClassId))}); "
                           + $"S-03 «{s03.ViewModel.HeaderText}» leader «{s03.ViewModel.LeaderTeam}» «{s03.ViewModel.LeaderExplanation}»; "
                           + $"Q2 {s03.ViewModel.Stops.Value} / {s03.ViewModel.Stops.Detail}; Q6 {s03.ViewModel.Fuel.Value} / {s03.ViewModel.Fuel.Detail}; "
                           + $"own fuel available {f.Live?.OwnFuel.Available}, stops {f.Live?.OwnFuel.PitStopsRemaining}");
            Assert.NotEmpty(s03.ViewModel.NetRows);
            Assert.Contains(s03.ViewModel.NetRows, r => (r.Role & NetRowRole.Own) != 0);
            Assert.StartsWith("Net P", s03.ViewModel.LeaderNet);
            var team = Assert.Single(stage.Inner.Find<TeamCardView>());
            Assert.Equal(data.Final.Summary.OwnEntryId, team.ViewModel.EntryId);
            var overview = Assert.IsType<RaceOverviewView>(stage.Focus.Overview);
            Assert.StartsWith("История с", overview.ViewModel.History);
            Assert.StartsWith("мы · ", overview.ViewModel.Own);
            _out.WriteLine($"S-03 «{s03.ViewModel.HeaderText}» · Q2 {s03.ViewModel.Stops.Value} · Q6 {s03.ViewModel.Fuel.Value} / {s03.ViewModel.Fuel.Detail} · changes {s03.ViewModel.Changes.Count}");
            _out.WriteLine($"S-01 {overview.ViewModel.Clock} | {overview.ViewModel.Flag} | {overview.ViewModel.Freshness} | {overview.ViewModel.History}");
        });
    }

    [Fact]
    public void Collapsing_the_secondary_panels_keeps_the_strategy_answers_visible()
    {
        var data = StrategistScenario.Data;
        Sta.Run(() =>
        {
            using var stage = new Stage(new CaptureSize(1920, 1001), DensityMode.Comfortable, WorkspaceId.Strategist, data.Frames, new RecordingSink());
            Assert.True(stage.Inner.Shell.ToggleCollapsed("strategist.stints"));
            Assert.False(stage.Inner.Shell.ToggleCollapsed("strategist.strategy"));
            stage.Inner.Settle();
            foreach (var id in new[] { "rc-q1", "rc-q2", "rc-q3", "rc-q6", "rc-q8" })
                Assert.True(ById(stage.Inner.Host, id) is { ActualHeight: > 0 }, id + " after collapsing S-06");
            Assert.Empty(stage.Inner.Find<StintTimelineView>());   // folded into its header
        });
    }

    [Fact]
    public void A_click_on_a_row_reaches_every_panel_in_the_same_call()
    {
        var data = StrategistScenario.Data;
        var sink = new RecordingSink();
        Sta.Run(() =>
        {
            using var stage = new Stage(new CaptureSize(1920, 1080), DensityMode.Comfortable, WorkspaceId.Strategist, data.Frames, sink);
            var sel = stage.Inner.Charts.Selection;
            int own = data.Final.Summary.OwnEntryId ?? throw new InvalidOperationException("no own entry in the scenario");
            var timing = Assert.Single(stage.Inner.Find<LiveTimingView>());
            var s03 = Assert.Single(stage.Inner.Find<StrategySummaryView>());
            var team = Assert.Single(stage.Inner.Find<TeamCardView>());
            var stints = Assert.Single(stage.Inner.Find<StintTimelineView>());
            var pace = Assert.Single(stage.Inner.Find<PaceView>());

            // Default: every panel on our team (05 §3.2, DL-042)
            Assert.Equal(own, sel.SelectedEntryId);
            Assert.Equal(own, s03.ViewModel.FocusEntryId);
            Assert.Equal(own, team.ViewModel.EntryId);
            Assert.Contains(stints.ViewModel.Lanes, l => l.EntryId == own && l.IsSelected);

            int rival = data.Final.Rows.Where(r => r.EntryId != own && r.ClassId == data.Final.Summary.OwnClassId).Select(r => r.EntryId).First();
            var sw = Stopwatch.StartNew();
            timing.ViewModel.ClickRow(rival);
            long version = sel.Version;
            // Same call, no dispatcher pumping: every panel already shows this selection version (UX-05)
            Assert.Equal(rival, sel.SelectedEntryId);
            Assert.Equal(version, s03.ViewModel.RenderedSelectionVersion);
            Assert.Equal(rival, s03.ViewModel.FocusEntryId);
            Assert.Equal(version, team.ViewModel.RenderedSelectionVersion);
            Assert.Equal(rival, team.ViewModel.EntryId);
            Assert.Contains(stints.ViewModel.Lanes, l => l.EntryId == rival && l.IsSelected);
            Assert.Contains(pace.ViewModel.Series, x => x.EntryId == rival && x.Role == PaceSeriesRole.Selected);
            stage.Inner.Host.UpdateLayout();
            _out.WriteLine($"click → all panels updated and laid out: {sw.Elapsed.TotalMilliseconds:0.0} ms (class A, one sample, hidden window; not UX-05)");

            // ✕ in the card: back to ours; the table row is deselected; nothing was sent
            team.ViewModel.ClearSelection();
            Assert.Null(timing.ViewModel.SelectedEntryId);
            Assert.Equal(own, sel.SelectedEntryId);
            Assert.Equal(own, team.ViewModel.EntryId);
            Assert.Equal(sel.Version, s03.ViewModel.RenderedSelectionVersion);
        });
        Assert.Empty(sink.Commands);
    }

    [SkippableFact]
    public void The_engineers_alert_feed_shows_strategy_alerts_with_reasons()
    {
        var data = StrategistScenario.Data;
        int alerts = data.Final.Alerts.IsDefault ? 0 : data.Final.Alerts.Length;
        TestStatus.SkipIf(alerts == 0, $"{StrategistScenario.ScenarioId} to {data.RaceSeconds:0} s raised no strategy alert: no data for this check");
        Sta.Run(() =>
        {
            using var stage = new Stage(new CaptureSize(1920, 1080), DensityMode.Comfortable, WorkspaceId.Engineer, data.Frames, new RecordingSink());
            var feed = Assert.Single(stage.Inner.Find<RaceEventsView>());
            Assert.Equal(EventFilter.Alerts, feed.ViewModel.Filter);       // «Алерты» slot (10 §2.3)
            Assert.NotEmpty(feed.ViewModel.Items);
            Assert.All(feed.ViewModel.Items, i =>
            {
                Assert.True(i.IsAlert);
                Assert.NotEqual("Алерт", i.Text);                         // every kind has its own text with the reason
                Assert.False(string.IsNullOrWhiteSpace(i.Tag));
            });
            int kept = feed.ViewModel.AlertCount;
            stage.Inner.Window.ApplyFrame(data.Final);                    // the same alerts again: not repeated
            stage.Inner.Settle();
            Assert.Equal(kept, feed.ViewModel.AlertCount);
            _out.WriteLine(string.Join("\n", feed.ViewModel.Items.Take(8).Select(i => i.Time + " " + i.Tag + " " + i.Text)));

            // A click on a line with a team selects it and pins the time cursor (10 §3)
            if (feed.ViewModel.Items.FirstOrDefault(i => i.EntryId >= 0) is { } line)
            {
                feed.ViewModel.GoToEvent(line);
                Assert.Equal(line.EntryId, stage.Inner.Charts.Selection.SelectedEntryId);
                Assert.Equal(line.SessionTime, stage.Inner.Charts.Axis.PinnedTime);
            }
        });
    }

    [Fact]
    public void The_history_feed_selects_a_team_and_pins_its_moment()
    {
        var data = StrategistScenario.Data;
        Sta.Run(() =>
        {
            using var stage = new Stage(new CaptureSize(1920, 1080), DensityMode.Comfortable, WorkspaceId.PitWall, data.Frames, new RecordingSink());
            var feed = Assert.Single(stage.Inner.Find<RaceEventsView>());
            Assert.Equal(EventFilter.All, feed.ViewModel.Filter);
            feed.ViewModel.SetFilter(EventFilter.Pits);
            var pit = feed.ViewModel.Items.FirstOrDefault(i => i.EntryId >= 0 && !i.IsAlert);
            Assert.True(pit != null, "no pit event in the feed after 1 h of SC-14");
            feed.ViewModel.GoToEvent(pit!);
            Assert.Equal(pit!.EntryId, stage.Inner.Charts.Selection.SelectedEntryId);
            Assert.Equal(pit.SessionTime, stage.Inner.Charts.Axis.PinnedTime);
            Assert.True(feed.ViewModel.Items.Single(i => i.IsAtPinned).Key == pit.Key);
            Assert.Empty(stage.Inner.Find<TeamCardView>());   // no S-05 in «Пит-уолл»; the card follows in the Strategist
        });
    }

    // ---------------- UI-10M: local UX fixes of the User Preview (DL-065) ----------------
    // The whole window as the host builds it (CaptureStage.ForWindow, INT-01), hidden, at the scene size in DIP (DL-024).

    /// <summary>The late join of the window harness: SC-09 at 15 min, OwnEntryId assigned by the live sample (DL-042).</summary>
    private static readonly Lazy<RaceControlFrame> s_lateJoin = new(() =>
    {
        using var p = new RaceControlPipeline("SC-09", new PipelineOptions { Strategy = true, AutoOwnEntry = true }) { PickOwnEntry = false };
        p.RunTo(900);
        return p.Frame();
    });

    private sealed class Whole : IDisposable
    {
        private readonly string _dir = TempDir("ui10m");

        public Whole(ViewSpec view, RaceControlFrame frame, Action<CaptureStage>? before = null)
        {
            Stage = CaptureStage.ForWindow(view, new RecordingSink(), new TrackMapStore(_dir));
            Stage.Attach(frame);
            if (before == null) return;
            before(Stage);
            Stage.Settle();
        }

        public CaptureStage Stage { get; }

        public void Dispose()
        {
            Stage.Dispose();
            try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
        }
    }

    private static IEnumerable<T> Visible<T>(DependencyObject root) where T : FrameworkElement
    {
        if (root is UIElement { IsVisible: false }) yield break;
        if (root is T t) yield return t;
        int n = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < n; i++)
            foreach (var x in Visible<T>(VisualTreeHelper.GetChild(root, i))) yield return x;
    }

    /// <summary>
    /// The room a text block really has (its box, cut by the layout clip) against its natural width measured two ways,
    /// independently of the view code: <see cref="FormattedText"/> (the harness measure, proportional digits) and a fresh
    /// text block with the same font and numeral alignment measured without limit (tabular digits as drawn).
    /// </summary>
    private static (double Need, double Has) TextRoom(TextBlock tb)
    {
        var ft = new FormattedText(tb.Text, System.Globalization.CultureInfo.CurrentUICulture, tb.FlowDirection,
            new Typeface(tb.FontFamily, tb.FontStyle, tb.FontWeight, tb.FontStretch), tb.FontSize, Brushes.Black,
            VisualTreeHelper.GetDpi(tb).PixelsPerDip);
        var clone = new TextBlock
        {
            Text = tb.Text, FontFamily = tb.FontFamily, FontSize = tb.FontSize, FontWeight = tb.FontWeight,
            FontStretch = tb.FontStretch, FontStyle = tb.FontStyle,
        };
        System.Windows.Documents.Typography.SetNumeralAlignment(clone, System.Windows.Documents.Typography.GetNumeralAlignment(tb));
        clone.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double has = tb.ActualWidth - tb.Padding.Left - tb.Padding.Right;
        if (System.Windows.Controls.Primitives.LayoutInformation.GetLayoutClip(tb) is { Bounds.IsEmpty: false } clip)
            has = Math.Min(has, Math.Max(0, clip.Bounds.Right) - tb.Padding.Left - tb.Padding.Right);
        return (Math.Max(ft.WidthIncludingTrailingWhitespace, clone.DesiredSize.Width), has);
    }

    private static bool IsNumber(string text) =>
        CaptureChecks.LooksNumeric(text.Count(char.IsAsciiDigit), text.Count(c => !char.IsWhiteSpace(c)));

    public static IEnumerable<object[]> Densities() =>
        [[DensityMode.Compact], [DensityMode.Comfortable], [DensityMode.Large]];

    [Theory]
    [MemberData(nameof(Densities))]
    public void Numbers_are_tabular_and_never_cut_in_every_workspace(DensityMode density)
    {
        // 09 §4.2 (UX-10): every number of the window has one advance for 0–9; 09 §6.1, AC-M-05: a number is never cut,
        // only secondary text trims with «…» (09 §4.4). DL-065: «+254.4» of S-03 was cut at 1920 × 1080.
        var data = StrategistScenario.Data;
        Sta.Run(() =>
        {
            foreach (var ws in new[] { WorkspaceId.Strategist, WorkspaceId.Engineer, WorkspaceId.PitWall, WorkspaceId.Manager, WorkspaceId.Timing, WorkspaceId.Analysis })
            {
                using var whole = new Whole(new ViewSpec(Scenes.FullHd, density, ws), data.Final);
                var host = whole.Stage.Host;
                string label = $"{ws} 1920×1080 {density}";
                var digits = CaptureChecks.InspectText(host, out var stats).Where(f => f.Kind == LayoutFindingKind.ProportionalDigits).ToList();
                Assert.True(digits.Count == 0, label + ": " + string.Join("\n", digits));
                Assert.True(stats.DecidedRuns > 0, label + ": no number with two different digits was drawn — the check saw nothing");
                var bad = LayoutChecks.Inspect(host)
                    .Where(f => f.Kind is LayoutFindingKind.ClippedText or LayoutFindingKind.OutsideWindow or LayoutFindingKind.OutsideSection).ToList();
                Assert.True(bad.Count == 0, label + ": " + string.Join("\n", bad));
                int numbers = 0;
                foreach (var tb in Visible<TextBlock>(host).Where(t => t.ActualWidth > 0 && IsNumber(t.Text)))
                {
                    numbers++;
                    var (need, has) = TextRoom(tb);
                    Assert.True(need <= has + LayoutChecks.Tolerance, $"{label}: number «{tb.Text}» needs {need:0.#} DIP, has {has:0.#}");
                }
                _out.WriteLine($"{label}: {stats.DecidedRuns} numeric runs checked for tabular digits, {numbers} numeric text blocks not cut");
            }
        });
    }

    [Theory]
    [MemberData(nameof(Densities))]
    public void The_net_table_of_S03_holds_its_numbers_and_the_tiles_their_labels(DensityMode density)
    {
        // 10 §3 S-03 columns NET ≈ … Отрыв net ≈; 09 §6.1: numbers whole; DL-065: important labels are not cut
        var data = StrategistScenario.Data;
        Sta.Run(() =>
        {
            using var whole = new Whole(new ViewSpec(Scenes.FullHd, density, WorkspaceId.Strategist), data.Final);
            var s03 = Assert.Single(whole.Stage.Find<StrategySummaryView>());
            var table = Assert.IsType<Grid>(ById(s03, "rc-q3"));
            int cells = 0;
            foreach (var tb in Visible<TextBlock>(table).Where(t => t.Text.Length > 0 && Grid.GetColumn(t) != 1))
            {
                cells++;
                var (need, has) = TextRoom(tb);
                Assert.True(need <= has + LayoutChecks.Tolerance, $"{density}: S-03 cell «{tb.Text}» (column {Grid.GetColumn(tb)}) needs {need:0.#} DIP, has {has:0.#}");
                // a cell stays in its column: it never reaches into the next one
                var b = Bounds(tb, table);
                double right = table.ColumnDefinitions.Take(Grid.GetColumn(tb) + 1).Sum(c => c.ActualWidth);
                Assert.True(b.Right <= right + LayoutChecks.Tolerance, $"{density}: «{tb.Text}» ends at {b.Right:0.#}, its column at {right:0.#}");
            }
            Assert.True(cells >= 6, $"{density}: only {cells} cells of the Net table have text");
            foreach (string id in new[] { "rc-q2", "rc-s03-next-pit", "rc-q6" })
                foreach (var tb in Visible<TextBlock>(ById(s03, id)!).Where(t => t.Text.Length > 0))
                {
                    var (need, has) = TextRoom(tb);
                    Assert.True(need <= has + LayoutChecks.Tolerance, $"{density}: tile {id} «{tb.Text}» needs {need:0.#} DIP, has {has:0.#}");
                }
        });
    }

    [Theory]
    [MemberData(nameof(Densities))]
    public void Rail_captions_are_never_cut(DensityMode density)
    {
        // 10 §2.1: a rail icon always has its caption; DL-065: «Настройки» and «Менеджер» were cut
        Sta.Run(() =>
        {
            using var whole = new Whole(new ViewSpec(Scenes.FullHd, density, WorkspaceId.Strategist), StrategistScenario.Data.Final);
            var captions = Visible<TextBlock>(whole.Stage.Window.RailTop).Concat(Visible<TextBlock>(whole.Stage.Window.RailBottom))
                .Where(t => t.Text.Length > 0).ToList();
            Assert.Contains(captions, t => t.Text == "Настройки");
            Assert.Contains(captions, t => t.Text == "Менеджер");
            foreach (var tb in captions)
            {
                var (need, has) = TextRoom(tb);
                Assert.True(need <= has + LayoutChecks.Tolerance, $"{density}: rail «{tb.Text}» needs {need:0.#} DIP, has {has:0.#}");
            }
        });
    }

    public static IEnumerable<object[]> StripScenes() =>
    [
        ["late-join", DensityMode.Comfortable], ["late-join", DensityMode.Large],
        ["sc14", DensityMode.Comfortable], ["sc14", DensityMode.Large],
    ];

    [Theory]
    [MemberData(nameof(StripScenes))]
    public void S01_track_and_leader_are_never_zero_wide_and_the_hints_give_way_first(string scene, DensityMode density)
    {
        // DL-065: rc-s01-track and rc-s01-leader were 0 DIP wide (late-join, 1920 × 1080 Large). 10 §3: the hints give way
        // first, then the track, the leader and the history chip trim with «…» (full text in the tooltip)
        var frame = scene == "late-join" ? s_lateJoin.Value : StrategistScenario.Data.Final;
        Sta.Run(() =>
        {
            foreach (var ws in new[] { WorkspaceId.Strategist, WorkspaceId.PitWall })
            {
                using var whole = new Whole(new ViewSpec(Scenes.FullHd, density, ws), frame);
                string label = $"{scene} {ws} {density}";
                var overview = Assert.IsType<RaceOverviewView>(whole.Stage.Focus?.Overview);
                var strip = Assert.IsType<PriorityPanel>(overview.Content);
                foreach (string id in new[] { "rc-s01-track", "rc-s01-leader" })
                {
                    var tb = Assert.IsType<TextBlock>(ById(overview, id));
                    Assert.False(string.IsNullOrEmpty(tb.Text), $"{label}: {id} has no text");
                    Assert.DoesNotContain((UIElement)tb, strip.Dropped);
                    Assert.True(tb.IsVisible, $"{label}: {id} is not visible");
                    var (need, has) = TextRoom(tb);
                    Assert.True(has >= 40, $"{label}: {id} «{tb.Text}» has {has:0.#} DIP");
                    if (need > has + LayoutChecks.Tolerance)
                    {
                        Assert.Equal(TextTrimming.CharacterEllipsis, tb.TextTrimming);
                        Assert.Equal(tb.Text, tb.ToolTip);
                    }
                }
                // Whatever S-01 gave up, the hints gave up first
                var hints = whole.Stage.Window.StripHints;
                if (strip.Shrunk.Count > 0 || strip.Dropped.Count > 0)
                    Assert.True(hints.ActualWidth == 0 && hints.Children.Cast<UIElement>().All(c => !c.IsVisible),
                        $"{label}: S-01 shrank or dropped items while a hint is shown");
                var findings = LayoutChecks.Inspect(whole.Stage.Window.OverviewStrip)
                    .Where(f => f.Kind is LayoutFindingKind.ClippedText or LayoutFindingKind.OutsideWindow).ToList();
                Assert.True(findings.Count == 0, label + ": " + string.Join("\n", findings));
                _out.WriteLine($"{label}: shrunk {strip.Shrunk.Count}, dropped {strip.Dropped.Count}, hints {hints.ActualWidth:0} DIP");
            }
        });
    }

    [Fact]
    public void Strip_gives_way_in_the_order_of_10_3_on_fixed_widths() => Sta.Run(() =>
    {
        // Layer 1 of DL-024, literal widths in DIP. Strip 1000: left 100; S-01 (yield 2): track 300 (min 120, priority 20),
        // leader 150 (min 96, 30), history 250 (min 140, 60), clock 200 (100); right: recording 200, hints (yield 1)
        // 80 (20) + 100 (30), menu 50. Natural 1430, excess 430: the hints (180) go → excess 250 → S-01 gets 650:
        // track 300 → 120 (−180), leader 150 → 96 (−54), history 250 → 234 (−16); nothing is dropped.
        static Border Box(double w) => new() { Child = new System.Windows.Shapes.Rectangle { Width = w, Height = 10 } };
        var track = Box(300); var leader = Box(150); var history = Box(250); var clock = Box(200);
        PriorityPanel.SetPriority(track, 20); PriorityPanel.SetMinLength(track, 120);
        PriorityPanel.SetPriority(leader, 30); PriorityPanel.SetMinLength(leader, 96);
        PriorityPanel.SetPriority(history, 60); PriorityPanel.SetMinLength(history, 140);
        PriorityPanel.SetPriority(clock, 100);
        var s01 = new PriorityPanel { Children = { clock, track, leader, history } };
        var h1 = Box(80); var h2 = Box(100);
        PriorityPanel.SetPriority(h1, 20); PriorityPanel.SetPriority(h2, 30);
        var hints = new PriorityPanel { Children = { h1, h2 } };
        var left = Box(100); var recording = Box(200); var menu = Box(50);
        StripPanel.SetYield(s01, 2);
        StripPanel.SetSide(recording, Dock.Right); StripPanel.SetSide(hints, Dock.Right); StripPanel.SetSide(menu, Dock.Right);
        StripPanel.SetYield(hints, 1);
        var panel = new StripPanel { Children = { left, s01, recording, hints, menu } };

        void Lay(double width)
        {
            panel.Measure(new Size(width, 30));
            panel.Arrange(new Rect(0, 0, width, 30));
        }

        Lay(1000);
        Assert.Equal(new UIElement[] { h1, h2 }, hints.Dropped.OrderBy(PriorityPanel.GetPriority));
        Assert.Equal(0, hints.DesiredSize.Width, 6);
        Assert.Equal(Visibility.Hidden, h1.Visibility);   // dropped: not drawn, not a box past the strip
        Assert.Equal(Visibility.Hidden, h2.Visibility);
        Assert.Empty(s01.Dropped);
        Assert.Equal(new UIElement[] { track, leader, history }, s01.Shrunk.OrderBy(PriorityPanel.GetPriority));
        Assert.Equal(120, track.DesiredSize.Width, 6);
        Assert.Equal(96, leader.DesiredSize.Width, 6);
        Assert.Equal(234, history.DesiredSize.Width, 6);
        Assert.Equal(200, clock.DesiredSize.Width, 6);
        Assert.Equal(650, s01.DesiredSize.Width, 6);
        Assert.Equal(100, s01.TransformToAncestor(panel).Transform(new Point()).X, 6);
        Assert.Equal(750, recording.TransformToAncestor(panel).Transform(new Point()).X, 6);
        Assert.Equal(950, menu.TransformToAncestor(panel).Transform(new Point()).X, 6);

        // Strip 700: S-01 gets 350; all three shrink to their minimum (120 + 96 + 140 + 200 = 556), still 206 over:
        // the track (20) and then the leader (30) are dropped (340 ≤ 350); the history stays at 140
        Lay(700);
        Assert.Equal(new UIElement[] { track, leader }, s01.Dropped.OrderBy(PriorityPanel.GetPriority));
        Assert.Equal(Visibility.Hidden, track.Visibility);
        Assert.Equal(140, history.DesiredSize.Width, 6);
        Assert.Equal(340, s01.DesiredSize.Width, 6);

        // Wide again (1500): nothing gives way, every child is shown at its natural width
        Lay(1500);
        Assert.Empty(s01.Dropped);
        Assert.Empty(s01.Shrunk);
        Assert.Empty(hints.Dropped);
        Assert.Equal(Visibility.Visible, track.Visibility);
        Assert.Equal(Visibility.Visible, h1.Visibility);
        Assert.Equal(300, track.DesiredSize.Width, 6);
    });

    public static IEnumerable<object[]> MapLayouts() =>
        [[1080, DensityMode.Comfortable], [1080, DensityMode.Compact], [1001, DensityMode.Comfortable], [1001, DensityMode.Compact]];

    [Theory]
    [MemberData(nameof(MapLayouts))]
    public void The_map_tab_keeps_the_pace_chart_and_every_answer_visible(int height, DensityMode density)
    {
        // 10 §3 S-09 (DL-065): in the Strategist the tab «Карта» shows the map beside the pace chart, so Q1–Q8 stay
        // visible (UX-01); a maximized map is alone and UX-01 does not apply to it
        Sta.Run(() =>
        {
            var view = new ViewSpec(new CaptureSize(1920, height), density, WorkspaceId.Strategist);
            using var whole = new Whole(view, StrategistScenario.Data.Final,
                s => s.Shell.ActivateTab("strategist.charts", SectionId.TrackMap));
            var stage = whole.Stage;
            string label = $"map tab 1920×{height} {density}";
            Assert.Single(Visible<RaceTrackMapView>(stage.Host));
            Assert.True(ById(stage.Host, StrategistWorkspace.PaceAnswerId) is PaceView, label + ": no visible pace chart with rc-q5");
            var answers = CaptureChecks.Answers(stage.Host);
            Assert.True(answers.Count == 0, label + ": " + string.Join("\n", answers));
            Assert.True(WindowScenes.Ux01Applies(view, stage.Shell.MaximizedSlot));

            stage.Shell.ToggleMaximize("strategist.charts");
            stage.Settle();
            Assert.Equal("strategist.charts", stage.Shell.MaximizedSlot);
            Assert.Single(Visible<RaceTrackMapView>(stage.Host));
            Assert.Empty(Visible<PaceView>(stage.Host));
            Assert.False(WindowScenes.Ux01Applies(view, stage.Shell.MaximizedSlot));
        });
    }

    [Fact]
    public void UX01_does_not_apply_to_a_deliberately_maximized_chart()
    {
        // DL-065: hiding the other panels in a maximized chart is allowed; the sizes of UX-01 are unchanged otherwise
        var fullHd = new ViewSpec(Scenes.FullHd, DensityMode.Comfortable, WorkspaceId.Strategist);
        Assert.True(WindowScenes.Ux01Applies(fullHd, null));
        foreach (string slot in new[] { "strategist.charts", "strategist.stints" })
            Assert.False(WindowScenes.Ux01Applies(fullHd, slot));
        Assert.False(WindowScenes.Ux01Applies(new ViewSpec(Scenes.FullHd, DensityMode.Large, WorkspaceId.Strategist), null));
    }
}
