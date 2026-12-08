using System.Collections.Immutable;
using ApexHUD.Core.Theme;

namespace ApexHUD.Windows.RaceControl.Shell;

/// <summary>Sections of the window (04 §4). Values match the IDs S-01…S-11.</summary>
public enum SectionId : byte
{
    RaceOverview = 1,
    LiveTiming = 2,
    Strategy = 3,
    PitWall = 4,
    Teams = 5,
    Stints = 6,
    Drivers = 7,
    PaceAnalysis = 8,
    TrackMap = 9,
    RaceEvents = 10,
    PostRace = 11,
}

/// <summary>Stage of a section (04 §4): M — MVP, A — Advanced.</summary>
public enum SectionStage : byte
{
    Mvp = 1,
    Advanced = 2,
}

/// <summary>A section: ID «S-xx», title, stage. MVP parts of a mixed section count as M (04 §4).</summary>
public sealed record SectionInfo(SectionId Id, string Code, string Title, SectionStage Stage);

/// <summary>Workspaces of the rail, in rail order; the value is the Ctrl+digit shortcut (10 §2.1, §9).</summary>
public enum WorkspaceId : byte
{
    Engineer = 1,
    Strategist = 2,
    PitWall = 3,
    Manager = 4,
    Timing = 5,
    Analysis = 6,
}

/// <summary>A tab of a slot: a section shown under a title (a section may have different views in two slots).</summary>
public sealed record SlotTab(SectionId Section, string Title);

/// <summary>
/// A fixed slot of a workspace (10 §2.1): one section or a group of tabs, no free docking.
/// <see cref="Key"/> is unique over all workspaces and is what <c>CollapsedPanels</c> stores (04 §10).
/// <see cref="Collapsible"/>: secondary panels only, never the slot of S-03 (10 §12, §2.4).
/// <see cref="Maximizable"/>: chart slots expand to the whole workspace and back (10 §12).
/// </summary>
public sealed record SlotDefinition(
    string Key,
    ImmutableArray<SlotTab> Tabs,
    double Weight,
    bool Collapsible = false,
    bool Maximizable = false)
{
    /// <summary>
    /// A tab of the slot whose view stays beside the active tab when another tab is active (not when maximized): an
    /// answer of UX-01 that must not disappear behind a tab (DL-065: the Strategist's «Карта» keeps the pace chart, Q5).
    /// </summary>
    public SectionId? Companion { get; init; }

    public bool Contains(SectionId section) => IndexOf(section) >= 0;

    public int IndexOf(SectionId section)
    {
        for (int i = 0; i < Tabs.Length; i++)
            if (Tabs[i].Section == section) return i;
        return -1;
    }
}

/// <summary>An answer of the Strategist to a question of 04 §2 (UX-01): AutomationId «rc-qN», slot, section, stage.</summary>
public sealed record AnswerAnchor(string Question, string AutomationId, string SlotKey, SectionId Section, SectionStage Stage, string Element);

/// <summary>A column of a workspace grid: relative width and its slots from top to bottom.</summary>
public sealed record ColumnDefinitionSpec(double Weight, ImmutableArray<SlotDefinition> Slots);

/// <summary>A workspace: rail caption and icon, and a fixed grid of slots (10 §2.2–2.3, 04 §8).</summary>
public sealed record WorkspaceDefinition(
    WorkspaceId Id,
    string Title,
    string RailCaption,
    LabWorkspaceIcon Icon,
    ImmutableArray<ColumnDefinitionSpec> Columns)
{
    public IEnumerable<SlotDefinition> Slots => Columns.SelectMany(c => c.Slots);

    public SlotDefinition? FindSlot(string key) => Slots.FirstOrDefault(s => s.Key == key);
}

/// <summary>
/// Built-in workspace templates (10 §2, 04 §8). The grids follow the 1920 × 1080 layouts of 10 §2.2–2.3 as relative
/// weights; sizes and active tabs the user changes are stored by <c>WorkspaceLayout</c> (10 §11.4), not here.
/// S-01 is the window strip and is visible in every workspace (10 §2.1). Every other section is in at least one slot,
/// so it is reachable in at most two actions: Ctrl+1…6 and a tab (UX-11).
/// </summary>
public static class Workspaces
{
    public const WorkspaceId Default = WorkspaceId.Strategist; // 04 §10: Workspace = Strategist

    public static readonly ImmutableArray<SectionInfo> Sections =
    [
        new(SectionId.RaceOverview, "S-01", "Обзор гонки", SectionStage.Mvp),
        new(SectionId.LiveTiming, "S-02", "Тайминг", SectionStage.Mvp),
        new(SectionId.Strategy, "S-03", "Стратегия", SectionStage.Mvp),
        new(SectionId.PitWall, "S-04", "Пит-уолл", SectionStage.Mvp),
        new(SectionId.Teams, "S-05", "Команды", SectionStage.Mvp),
        new(SectionId.Stints, "S-06", "Стинты", SectionStage.Mvp),
        new(SectionId.Drivers, "S-07", "Пилоты", SectionStage.Advanced),
        new(SectionId.PaceAnalysis, "S-08", "Темп", SectionStage.Mvp),
        new(SectionId.TrackMap, "S-09", "Карта", SectionStage.Mvp),
        new(SectionId.RaceEvents, "S-10", "События", SectionStage.Mvp),
        new(SectionId.PostRace, "S-11", "Итоги гонки", SectionStage.Advanced),
    ];

    public static SectionInfo Section(SectionId id) => Sections[(int)id - 1];

    private static SlotTab T(SectionId s, string? title = null) => new(s, title ?? Section(s).Title);

    private static SlotDefinition Slot(string key, double weight, bool collapsible, bool maximizable, params SlotTab[] tabs) =>
        new(key, [.. tabs], weight, collapsible, maximizable);

    private static ColumnDefinitionSpec Col(double weight, params SlotDefinition[] slots) => new(weight, [.. slots]);

    public static readonly ImmutableArray<WorkspaceDefinition> All =
    [
        // Инженер: центр 1100 — S-02 «Компактный» + S-08; справа 764 — топливо и стинт (S-03), алерты (S-10) (10 §2.3)
        new(WorkspaceId.Engineer, "Инженер", "Инженер", LabWorkspaceIcons.Engineer,
        [
            Col(1100,
                Slot("engineer.timing", 1, false, false, T(SectionId.LiveTiming, "Тайминг · компактный")),
                Slot("engineer.charts", 1, true, true, T(SectionId.PaceAnalysis), T(SectionId.TrackMap))),
            Col(764,
                Slot("engineer.fuel", 1.4, false, false, T(SectionId.Strategy, "Топливо и стинт")),
                Slot("engineer.alerts", 1, true, false, T(SectionId.RaceEvents, "Алерты"))),
        ]),
        // Стратег (главный экран, 10 §2.2): центр 1212 — S-02 578 + S-06/S-08 422; справа 652 — S-03 466, S-04 220, S-05 350
        new(WorkspaceId.Strategist, "Стратег", "Стратег", LabWorkspaceIcons.Strategist,
        [
            Col(1212,
                Slot("strategist.timing", 578, false, false, T(SectionId.LiveTiming, "Тайминг · стратегия")),
                Slot("strategist.stints", 211, true, true, T(SectionId.Stints)),
                // UI-10M, DL-065: in the normal mode «Карта» shows the map beside the pace chart, so Q5 stays visible
                Slot("strategist.charts", 211, true, true, T(SectionId.PaceAnalysis), T(SectionId.TrackMap)) with { Companion = SectionId.PaceAnalysis }),
            Col(652,
                Slot("strategist.strategy", 466, false, false, T(SectionId.Strategy)),
                Slot("strategist.queue", 220, true, false, T(SectionId.PitWall, "Очередь Pit Wall")),
                Slot("strategist.team", 350, true, false, T(SectionId.Teams))),
        ]),
        // Пит-уолл (10 §2.3, §5.1): слева 700 — S-04; справа 1164 — монитор пит-лейна / карта, S-02 «Питы», история и S-10
        new(WorkspaceId.PitWall, "Пит-уолл", "Пит-уолл", LabWorkspaceIcons.PitWall,
        [
            Col(700,
                Slot("pitwall.queue", 1, false, false, T(SectionId.PitWall, "Очередь наблюдений"))),
            Col(1164,
                Slot("pitwall.monitor", 1, true, true, T(SectionId.PitWall, "Монитор пит-лейна"), T(SectionId.TrackMap)),
                Slot("pitwall.timing", 1.2, true, false, T(SectionId.LiveTiming, "Тайминг · питы")),
                Slot("pitwall.history", 1, true, true, T(SectionId.RaceEvents), T(SectionId.Stints))),
        ]),
        // Менеджер (10 §2.3): S-07 (A) слева, S-06 своей команды по центру, S-05 справа
        new(WorkspaceId.Manager, "Менеджер", "Менеджер", LabWorkspaceIcons.Manager,
        [
            Col(560, Slot("manager.drivers", 1, false, false, T(SectionId.Drivers))),
            Col(780, Slot("manager.stints", 1, true, true, T(SectionId.Stints, "Стинты · своя команда"))),
            Col(560, Slot("manager.team", 1, false, false, T(SectionId.Teams))),
        ]),
        // Тайминг (10 §2.3): S-02 на всю область, пресет «Полный»
        new(WorkspaceId.Timing, "Тайминг", "Тайминг", LabWorkspaceIcons.Timing,
        [
            Col(1, Slot("timing.full", 1, false, false, T(SectionId.LiveTiming, "Тайминг · полный"))),
        ]),
        // Анализ (10 §2.3, этап A): слева 1250 — темп, стинты; справа 614 — сравнение команд (S-11), пилоты (S-07)
        new(WorkspaceId.Analysis, "Анализ", "Анализ", LabWorkspaceIcons.Analysis,
        [
            Col(1250,
                Slot("analysis.pace", 1, true, true, T(SectionId.PaceAnalysis)),
                Slot("analysis.stints", 1, true, true, T(SectionId.Stints))),
            Col(614,
                Slot("analysis.compare", 1, false, false, T(SectionId.PostRace, "Сравнение команд"), T(SectionId.Drivers))),
        ]),
    ];

    public static WorkspaceDefinition Get(WorkspaceId id) => All[(int)id - 1];

    /// <summary>
    /// Where the Strategist answers the eight questions of 04 §2 (10 §2.2, UX-01): the AutomationId of each answer
    /// element, its slot and section. Q7 is Advanced and absent from the MVP — no element, no stub (10 §1). Q1 is
    /// answered by the leader block of S-03 together with the Net table; Q3 by the «Окно ≈» column of the Net table of
    /// S-03 (the timing columns of the Strategy preset run past the visible width of the table at 1920 × 1080, 10 §4.3);
    /// Q4 by the last visits with marks of S-05; Q5 by the pace chart S-08, which stays beside the map when the tab
    /// «Карта» of its slot is active (<see cref="SlotDefinition.Companion"/>, DL-065).
    /// </summary>
    public static readonly ImmutableArray<AnswerAnchor> StrategistAnswers =
    [
        new("Q1", "rc-q1", "strategist.strategy", SectionId.Strategy, SectionStage.Mvp, "Лидер с учётом питов · оценка"),
        new("Q2", "rc-q2", "strategist.strategy", SectionId.Strategy, SectionStage.Mvp, "плитка «Наши остановки»"),
        new("Q3", "rc-q3", "strategist.strategy", SectionId.Strategy, SectionStage.Mvp, "таблица Net, колонка «Окно ≈»"),
        new("Q4", "rc-q4", "strategist.team", SectionId.Teams, SectionStage.Mvp, "последние визиты с отметками"),
        new("Q5", "rc-q5", "strategist.charts", SectionId.PaceAnalysis, SectionStage.Mvp, "график темпа"),
        new("Q6", "rc-q6", "strategist.strategy", SectionId.Strategy, SectionStage.Mvp, "плитка «Топливо»"),
        new("Q7", "rc-q7", "strategist.strategy", SectionId.Strategy, SectionStage.Advanced, "плитка «Выезд при пите сейчас» (A)"),
        new("Q8", "rc-q8", "strategist.strategy", SectionId.Strategy, SectionStage.Mvp, "Почему изменилось"),
    ];

    /// <summary>
    /// Secondary panels that fold into their header (10 §12): S-06, S-08, S-10. A slot with one of them is
    /// <see cref="SlotDefinition.Collapsible"/>; a slot with S-03 never is (10 §2.4, §12).
    /// </summary>
    public static readonly ImmutableHashSet<SectionId> SecondarySections =
        [SectionId.Stints, SectionId.PaceAnalysis, SectionId.RaceEvents];

    /// <summary>The slot of a key over all workspaces, with its workspace.</summary>
    public static (WorkspaceDefinition Workspace, SlotDefinition Slot)? FindSlot(string key)
    {
        foreach (var w in All)
            if (w.FindSlot(key) is { } s) return (w, s);
        return null;
    }
}
