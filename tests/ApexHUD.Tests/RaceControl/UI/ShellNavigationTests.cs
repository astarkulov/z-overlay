using System.Collections.Immutable;
using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Windows.RaceControl.Shell;

namespace ApexHUD.Tests.RaceControl.UI;

/// <summary>
/// Shell of the Race Control window (10 §2, §9, §12; UX-11 / AC-UX-03, UX-16 / AC-UX-11) on the view-model level:
/// every section S-01…S-11 in at most two user actions from any workspace and any panel state; collapse and maximize;
/// density and scale; frames and the empty state. The route length is checked against the literal bound 2 (10 §8),
/// and every route is executed to see the section on screen.
/// </summary>
public class ShellNavigationTests
{
    private static readonly SectionId[] AllSections = Enum.GetValues<SectionId>();
    private static readonly WorkspaceId[] AllWorkspaces = Enum.GetValues<WorkspaceId>();

    [Fact]
    public void Sections_and_workspaces_are_those_of_04_and_10()
    {
        Assert.Equal(11, AllSections.Length);
        Assert.Equal(new[] { "S-01", "S-02", "S-03", "S-04", "S-05", "S-06", "S-07", "S-08", "S-09", "S-10", "S-11" },
            Workspaces.Sections.Select(s => s.Code).ToArray());
        // 04 §4: S-07 and S-11 are Advanced
        Assert.Equal(new[] { SectionId.Drivers, SectionId.PostRace },
            Workspaces.Sections.Where(s => s.Stage == SectionStage.Advanced).Select(s => s.Id).ToArray());

        // 10 §9: Ctrl+1…6 = Инженер, Стратег, Пит-уолл, Менеджер, Тайминг, Анализ
        Assert.Equal(new[] { "Инженер", "Стратег", "Пит-уолл", "Менеджер", "Тайминг", "Анализ" },
            Workspaces.All.Select(w => w.RailCaption).ToArray());
        for (int i = 0; i < Workspaces.All.Length; i++)
            Assert.Equal(i + 1, (int)Workspaces.All[i].Id);
        Assert.Equal(WorkspaceId.Strategist, Workspaces.Default);
    }

    [Fact]
    public void Slot_keys_are_unique_and_every_section_but_S01_has_a_slot()
    {
        var keys = Workspaces.All.SelectMany(w => w.Slots).Select(s => s.Key).ToList();
        Assert.Equal(keys.Count, keys.Distinct(StringComparer.Ordinal).Count());
        foreach (var s in AllSections.Where(s => s != SectionId.RaceOverview))
            Assert.Contains(Workspaces.All.SelectMany(w => w.Slots), slot => slot.Contains(s));
        // S-01 is the window strip, not a slot (10 §2.1)
        Assert.DoesNotContain(Workspaces.All.SelectMany(w => w.Slots), slot => slot.Contains(SectionId.RaceOverview));
    }

    [Fact]
    public void Workspace_contents_follow_04_section_8()
    {
        static ImmutableHashSet<SectionId> In(WorkspaceId id) =>
            Workspaces.Get(id).Slots.SelectMany(s => s.Tabs).Select(t => t.Section).ToImmutableHashSet();

        Assert.Superset(ImmutableHashSet.Create(SectionId.Strategy, SectionId.LiveTiming, SectionId.Stints, SectionId.PaceAnalysis, SectionId.PitWall, SectionId.Teams), In(WorkspaceId.Strategist));
        Assert.Superset(ImmutableHashSet.Create(SectionId.PitWall, SectionId.LiveTiming, SectionId.Stints, SectionId.RaceEvents), In(WorkspaceId.PitWall));
        Assert.Superset(ImmutableHashSet.Create(SectionId.Drivers, SectionId.Stints, SectionId.Teams), In(WorkspaceId.Manager));
        Assert.Equal(ImmutableHashSet.Create(SectionId.LiveTiming), In(WorkspaceId.Timing));
        Assert.Superset(ImmutableHashSet.Create(SectionId.PaceAnalysis, SectionId.Stints, SectionId.PostRace), In(WorkspaceId.Analysis));
        Assert.Superset(ImmutableHashSet.Create(SectionId.LiveTiming, SectionId.PaceAnalysis), In(WorkspaceId.Engineer));
        // 10 §3 S-09: tab «Карта» in the chart slot of Стратег and Инженер and in the pit-lane monitor slot of Пит-уолл
        Assert.True(Workspaces.FindSlot("strategist.charts")!.Value.Slot.Contains(SectionId.TrackMap));
        Assert.True(Workspaces.FindSlot("engineer.charts")!.Value.Slot.Contains(SectionId.TrackMap));
        Assert.True(Workspaces.FindSlot("pitwall.monitor")!.Value.Slot.Contains(SectionId.TrackMap));
    }

    [Fact]
    public void Strategy_and_the_table_never_collapse_and_secondary_panels_do()
    {
        foreach (var slot in Workspaces.All.SelectMany(w => w.Slots))
        {
            // 10 §12, §2.4: S-03 never collapses; the main table is not a secondary panel
            if (slot.Contains(SectionId.Strategy)) Assert.False(slot.Collapsible, slot.Key);
            if (slot.Tabs.All(t => t.Section == SectionId.LiveTiming) && !slot.Key.StartsWith("pitwall.", StringComparison.Ordinal))
                Assert.False(slot.Collapsible, slot.Key);
            // S-06, S-08, S-10 are secondary panels (10 §12)
            if (slot.Tabs.Any(t => t.Section is SectionId.Stints or SectionId.PaceAnalysis or SectionId.RaceEvents))
                Assert.True(slot.Collapsible, slot.Key);
            // Any chart can be expanded to the whole workspace (10 §12)
            if (slot.Tabs.Any(t => t.Section is SectionId.Stints or SectionId.PaceAnalysis))
                Assert.True(slot.Maximizable, slot.Key);
        }
        // 10 §12: the right column of «Пит-уолл» collapses
        foreach (var slot in Workspaces.Get(WorkspaceId.PitWall).Columns[1].Slots)
            Assert.True(slot.Collapsible, slot.Key);

        var vm = new ShellViewModel();
        Assert.False(vm.ToggleCollapsed("strategist.strategy"));
        Assert.False(vm.ToggleCollapsed("strategist.timing"));
        Assert.False(vm.ToggleCollapsed("no.such.slot"));
        Assert.Empty(vm.CollapsedPanels);
    }

    /// <summary>Panel states a user can leave a workspace in before navigating.</summary>
    private static IEnumerable<(string Name, Action<ShellViewModel> Setup)> States(WorkspaceId start)
    {
        yield return ("default", _ => { });
        yield return ("all collapsed", vm =>
        {
            foreach (var slot in Workspaces.All.SelectMany(w => w.Slots).Where(s => s.Collapsible))
                vm.ToggleCollapsed(slot.Key);
        });
        yield return ("last tabs", vm =>
        {
            foreach (var slot in Workspaces.All.SelectMany(w => w.Slots))
                vm.ActivateTab(slot.Key, slot.Tabs[^1].Section);
        });
        foreach (var slot in Workspaces.Get(start).Slots.Where(s => s.Maximizable))
        {
            var key = slot.Key;
            yield return ("maximized " + key, vm => vm.ToggleMaximize(key));
            yield return ("maximized last tab " + key, vm =>
            {
                foreach (var s in Workspaces.All.SelectMany(w => w.Slots))
                    vm.ActivateTab(s.Key, s.Tabs[^1].Section);
                foreach (var s in Workspaces.All.SelectMany(w => w.Slots).Where(s => s.Collapsible))
                    vm.ToggleCollapsed(s.Key);
                vm.ToggleMaximize(key);
            });
        }
    }

    [Fact]
    public void Every_section_is_reachable_in_at_most_two_actions_from_any_workspace_and_state()
    {
        // UX-11 / AC-UX-03: any of S-01…S-11 from any workspace ≤ 2 actions (Ctrl+1…6, tab)
        int routes = 0;
        foreach (var start in AllWorkspaces)
            foreach (var (name, setup) in States(start))
                foreach (var section in AllSections)
                {
                    var vm = new ShellViewModel(workspace: start);
                    setup(vm);
                    var route = vm.PlanRoute(section);
                    Assert.True(route.Count <= 2, $"{start} / {name} → {section}: {route.Count} actions");
                    foreach (var action in route) vm.Execute(action);
                    Assert.True(vm.IsSectionVisible(section), $"{start} / {name} → {section}: not visible after the route");
                    Assert.Empty(vm.PlanRoute(section));
                    routes++;
                }
        Assert.True(routes >= 6 * 3 * 11);
    }

    [Fact]
    public void Routes_for_typical_cases()
    {
        var vm = new ShellViewModel(); // Стратег
        Assert.Empty(vm.PlanRoute(SectionId.RaceOverview)); // S-01 strip is always on screen
        Assert.Empty(vm.PlanRoute(SectionId.Strategy));

        // Карта: one tab click in the chart slot
        var map = vm.PlanRoute(SectionId.TrackMap);
        Assert.Equal(new[] { new ShellAction(ShellActionKind.ActivateTab, WorkspaceId.Strategist, "strategist.charts", SectionId.TrackMap) }, map);

        // From Тайминг to Пилоты (A): Ctrl+4, first tab
        vm.SwitchWorkspace(WorkspaceId.Timing);
        var drivers = vm.PlanRoute(SectionId.Drivers);
        Assert.Single(drivers);
        Assert.Equal(ShellActionKind.SwitchWorkspace, drivers[0].Kind);

        // Maximized chart hides the table: one restore
        vm.SwitchWorkspace(WorkspaceId.Strategist);
        Assert.True(vm.ToggleMaximize("strategist.stints"));
        Assert.False(vm.IsSectionVisible(SectionId.LiveTiming));
        var back = vm.PlanRoute(SectionId.LiveTiming);
        Assert.Equal(new[] { new ShellAction(ShellActionKind.RestorePanel, WorkspaceId.Strategist) }, back);
    }

    [Fact]
    public void Tab_click_expands_a_collapsed_panel()
    {
        var vm = new ShellViewModel();
        Assert.True(vm.ToggleCollapsed("strategist.charts"));
        Assert.True(vm.IsCollapsed("strategist.charts"));
        Assert.False(vm.IsSectionVisible(SectionId.PaceAnalysis));
        Assert.Contains("strategist.charts", vm.CollapsedPanels);

        Assert.True(vm.ActivateTab("strategist.charts", SectionId.PaceAnalysis));
        Assert.False(vm.IsCollapsed("strategist.charts"));
        Assert.True(vm.IsSectionVisible(SectionId.PaceAnalysis));
        // A section that is not in the slot is refused
        Assert.False(vm.ActivateTab("strategist.charts", SectionId.Strategy));
    }

    [Fact]
    public void Maximize_toggles_restores_with_escape_and_ends_on_workspace_switch()
    {
        var vm = new ShellViewModel();
        int layouts = 0;
        vm.LayoutChanged += (_, _) => layouts++;

        Assert.False(vm.ToggleMaximize("strategist.strategy")); // not a chart
        Assert.False(vm.ToggleMaximize("pitwall.monitor"));     // not in the active workspace
        Assert.True(vm.ToggleMaximize("strategist.charts"));
        Assert.Equal("strategist.charts", vm.MaximizedSlot);
        Assert.True(vm.IsSlotShown("strategist.charts"));
        Assert.False(vm.IsSlotShown("strategist.strategy"));
        Assert.True(vm.IsSectionVisible(SectionId.PaceAnalysis));
        Assert.True(vm.IsSectionVisible(SectionId.RaceOverview));

        Assert.True(vm.HandleEscape());
        Assert.Null(vm.MaximizedSlot);
        Assert.False(vm.HandleEscape()); // nothing left: the window level (full screen) gets Esc

        Assert.True(vm.ToggleMaximize("strategist.charts"));
        Assert.True(vm.ToggleMaximize("strategist.charts")); // double click again → back
        Assert.Null(vm.MaximizedSlot);

        vm.ToggleMaximize("strategist.charts");
        vm.SwitchWorkspace(WorkspaceId.Engineer);
        Assert.Null(vm.MaximizedSlot);
        Assert.True(layouts >= 5);
    }

    [Fact]
    public void Escape_steps_of_sections_run_first_in_order()
    {
        var vm = new ShellViewModel();
        var calls = new List<string>();
        bool secondStepOpen = true;
        vm.AddEscapeStep(() => { calls.Add("mark"); if (!secondStepOpen) return false; secondStepOpen = false; return true; });
        vm.AddEscapeStep(() => { calls.Add("search"); return false; });
        vm.ToggleMaximize("strategist.stints");

        Assert.True(vm.HandleEscape());           // cancels the second step of a mark
        Assert.Equal("strategist.stints", vm.MaximizedSlot);
        Assert.True(vm.HandleEscape());           // then restores the panel
        Assert.Null(vm.MaximizedSlot);
        Assert.False(vm.HandleEscape());
        Assert.Equal(new[] { "mark", "mark", "search", "mark", "search" }, calls);
    }

    [Fact]
    public void Constructor_sanitizes_settings()
    {
        var vm = new ShellViewModel((WorkspaceId)42, (DensityMode)9, 1000,
            ["strategist.charts", "strategist.strategy", "no.such", "pitwall.history"]);
        Assert.Equal(WorkspaceId.Strategist, vm.ActiveWorkspace);
        Assert.Equal(DensityMode.Comfortable, vm.Density);
        Assert.Equal(200, vm.UiScalePercent);
        Assert.Equal(new[] { "pitwall.history", "strategist.charts" }, vm.CollapsedPanels.OrderBy(k => k, StringComparer.Ordinal).ToArray());
    }

    // ---------------- Density and scale (10 §12, UX-16) ----------------

    [Theory]
    [InlineData(100, 100)]
    [InlineData(80, 80)]
    [InlineData(200, 200)]
    [InlineData(75, 80)]
    [InlineData(0, 80)]
    [InlineData(-50, 80)]
    [InlineData(205, 200)]
    [InlineData(104, 100)]
    [InlineData(105, 110)]
    [InlineData(135, 140)]
    [InlineData(int.MaxValue, 200)]
    public void Scale_is_clamped_to_80_200_in_steps_of_10(int input, int expected) =>
        Assert.Equal(expected, ShellViewModel.ClampScale(input));

    [Fact]
    public void Zoom_keys_step_by_10_within_80_200()
    {
        var vm = new ShellViewModel();
        int changes = 0;
        vm.AppearanceChanged += (_, _) => changes++;
        Assert.Equal(100, vm.UiScalePercent);
        vm.ZoomIn();
        Assert.Equal(110, vm.UiScalePercent);
        Assert.Equal(1.1, vm.UiScale, 9);
        for (int i = 0; i < 20; i++) vm.ZoomIn();
        Assert.Equal(200, vm.UiScalePercent);
        for (int i = 0; i < 30; i++) vm.ZoomOut();
        Assert.Equal(80, vm.UiScalePercent);
        Assert.Equal(0.8, vm.UiScale, 9);
        vm.ResetZoom();
        Assert.Equal(100, vm.UiScalePercent);
        // 110, 120…200 (9), 190…80 (12), 100 — no event when nothing changes
        Assert.Equal(1 + 9 + 12 + 1, changes);
    }

    [Fact]
    public void Density_change_keeps_workspace_tabs_collapse_and_maximize()
    {
        // UX-16: a mode change does not change selection, scroll or frozen order — on the shell level: its layout state
        var vm = new ShellViewModel(workspace: WorkspaceId.PitWall);
        vm.ActivateTab("pitwall.monitor", SectionId.TrackMap);
        vm.ToggleCollapsed("pitwall.timing");
        vm.ToggleMaximize("pitwall.history");
        int layouts = 0;
        vm.LayoutChanged += (_, _) => layouts++;

        foreach (var d in new[] { DensityMode.Large, DensityMode.Compact, DensityMode.Comfortable })
        {
            vm.Density = d;
            vm.UiScalePercent = 150;
            Assert.Equal(d, vm.Density);
            Assert.Equal(d, vm.Sizes.Mode);
            Assert.Equal(WorkspaceId.PitWall, vm.ActiveWorkspace);
            Assert.Equal(SectionId.TrackMap, vm.ActiveTab("pitwall.monitor"));
            Assert.True(vm.IsCollapsed("pitwall.timing"));
            Assert.Equal("pitwall.history", vm.MaximizedSlot);
        }
        Assert.Equal(0, layouts);
    }

    // ---------------- Frames and the empty state (10 §10) ----------------

    [Fact]
    public void Empty_frame_is_the_no_race_state()
    {
        var vm = new ShellViewModel();
        Assert.False(vm.HasRace);
        Assert.Equal("Нет гонки", vm.StatusText);
        Assert.Same(RaceControlFrame.Empty, vm.Frame);

        int applied = 0;
        vm.FrameApplied += (_, _) => applied++;
        vm.ApplyFrame(RaceControlFrame.Empty);
        Assert.False(vm.HasRace);
        Assert.Equal("Нет гонки", vm.StatusText);
        vm.ApplyFrame(null);
        Assert.Same(RaceControlFrame.Empty, vm.Frame);
        Assert.Equal(2, applied);
        // No zeros in the empty state texts (10 §10)
        Assert.DoesNotMatch(@"(?<![\w.,:])0(?![\w.,:])", ShellViewModel.NoRaceTitle + " " + ShellViewModel.NoRaceExplanation);
    }

    [Fact]
    public void Frame_with_rows_shows_a_race_and_its_freshness()
    {
        var vm = new ShellViewModel();
        var changed = new List<string?>();
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        var frame = new RaceControlFrame
        {
            FrameSeq = 7,
            Rows = [new RowModel { EntryId = 1 }],
            Summary = new RaceSummary { DataFreshness = Freshness.Stale },
        };
        vm.ApplyFrame(frame);
        Assert.True(vm.HasRace);
        Assert.Same(frame, vm.Frame);
        Assert.Equal("данные устарели", vm.StatusText);
        Assert.Contains(nameof(ShellViewModel.HasRace), changed);
        Assert.Contains(nameof(ShellViewModel.StatusText), changed);

        vm.ApplyFrame(frame with { Summary = new RaceSummary { DataFreshness = Freshness.Fresh } });
        Assert.Equal("данные свежие", vm.StatusText);
        vm.ApplyFrame(RaceControlFrame.Empty);
        Assert.False(vm.HasRace);
        Assert.Equal("Нет гонки", vm.StatusText);
    }

    [Theory]
    [InlineData(Freshness.Fresh, "данные свежие")]
    [InlineData(Freshness.Aging, "данные стареют")]
    [InlineData(Freshness.Stale, "данные устарели")]
    [InlineData(Freshness.Lost, "нет данных")]
    public void Freshness_words(Freshness f, string text) => Assert.Equal(text, ShellViewModel.FreshnessText(f));

    [Fact]
    public void Frames_do_not_touch_the_layout()
    {
        var vm = new ShellViewModel();
        int layouts = 0, appearance = 0;
        vm.LayoutChanged += (_, _) => layouts++;
        vm.AppearanceChanged += (_, _) => appearance++;
        for (int i = 0; i < 100; i++)
            vm.ApplyFrame(new RaceControlFrame { FrameSeq = i, Rows = [new RowModel { EntryId = i }] });
        Assert.Equal(0, layouts);
        Assert.Equal(0, appearance);
    }
}
