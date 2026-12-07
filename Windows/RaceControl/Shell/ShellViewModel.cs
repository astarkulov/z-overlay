using System.ComponentModel;
using System.Runtime.CompilerServices;
using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.Theme;
using ApexHUD.Windows.RaceControl.Views.Recording;

namespace ApexHUD.Windows.RaceControl.Shell;

/// <summary>Kind of one user action of the shell (UX-11 counts these).</summary>
public enum ShellActionKind : byte
{
    /// <summary>Ctrl+1…6 or a rail button.</summary>
    SwitchWorkspace = 1,
    /// <summary>A click on a slot tab; expands the slot if it was collapsed.</summary>
    ActivateTab = 2,
    /// <summary>Esc or the restore button: a maximized panel goes back to the grid.</summary>
    RestorePanel = 3,
}

/// <summary>One user action: what <see cref="ShellViewModel.PlanRoute"/> returns and <see cref="ShellViewModel.Execute"/> runs.</summary>
public readonly record struct ShellAction(ShellActionKind Kind, WorkspaceId Workspace, string? SlotKey = null, SectionId Section = default);

/// <summary>
/// State of the Race Control shell (10 §2, §9, §12) without WPF elements: active workspace, active tabs, collapsed and
/// maximized panels, density and UI scale, the latest <see cref="RaceControlFrame"/> and the recording status of the
/// status line (UI-09, <see cref="Recording"/>). Runs on the UI thread.
/// Layout changes raise <see cref="LayoutChanged"/>; frames raise <see cref="FrameApplied"/> (never per telemetry tick:
/// the composer publishes at 4 Hz, 05 §8).
/// </summary>
public sealed class ShellViewModel : INotifyPropertyChanged
{
    private readonly Dictionary<string, SectionId> _activeTabs = new(StringComparer.Ordinal);
    private readonly HashSet<string> _collapsed = new(StringComparer.Ordinal);
    private readonly List<Func<bool>> _escapeSteps = new();
    private WorkspaceId _workspace;
    private string? _maximizedSlot;
    private DensityMode _density;
    private int _uiScalePercent;
    private RaceControlFrame _frame = RaceControlFrame.Empty;

    public ShellViewModel(
        WorkspaceId workspace = Workspaces.Default,
        DensityMode density = DensityMode.Comfortable,
        int uiScalePercent = UiScaleLimits.DefaultPercent,
        IEnumerable<string>? collapsedPanels = null,
        HistoryRecordingMode historyRecording = HistoryRecordingMode.Off)
    {
        Recording = new RecordingStatusViewModel(historyRecording);
        _workspace = Enum.IsDefined(workspace) ? workspace : Workspaces.Default;
        _density = Enum.IsDefined(density) ? density : DensityMode.Comfortable;
        _uiScalePercent = ClampScale(uiScalePercent);
        if (collapsedPanels != null)
            foreach (var key in collapsedPanels)
                if (Workspaces.FindSlot(key) is { Slot.Collapsible: true })
                    _collapsed.Add(key);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Workspace, tab, collapse or maximize changed: the window rebuilds the slot grid (not per frame).</summary>
    public event EventHandler? LayoutChanged;

    /// <summary>Density or UI scale changed: the window rewrites size resources and the root LayoutTransform.</summary>
    public event EventHandler? AppearanceChanged;

    /// <summary>A frame was applied; sections update from <see cref="Frame"/>.</summary>
    public event EventHandler? FrameApplied;

    // ---------------- Workspaces and navigation (10 §2.1, §9, UX-11) ----------------

    public WorkspaceId ActiveWorkspace => _workspace;

    public WorkspaceDefinition ActiveDefinition => Workspaces.Get(_workspace);

    /// <summary>Ctrl+1…6. Leaving a workspace restores its maximized panel (maximize is a transient view, 10 §12).</summary>
    public void SwitchWorkspace(WorkspaceId workspace)
    {
        if (!Enum.IsDefined(workspace)) return;
        bool changed = workspace != _workspace || _maximizedSlot != null;
        _workspace = workspace;
        _maximizedSlot = null;
        if (changed)
        {
            OnPropertyChanged(nameof(ActiveWorkspace));
            OnPropertyChanged(nameof(ActiveDefinition));
            OnPropertyChanged(nameof(MaximizedSlot));
            LayoutChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>Active tab of a slot (the first tab until the user picks another).</summary>
    public SectionId ActiveTab(string slotKey)
    {
        if (_activeTabs.TryGetValue(slotKey, out var s)) return s;
        var slot = Workspaces.FindSlot(slotKey)?.Slot;
        return slot is { Tabs.Length: > 0 } ? slot.Tabs[0].Section : default;
    }

    /// <summary>A click on a tab: makes it active and expands a collapsed slot, in one action.</summary>
    public bool ActivateTab(string slotKey, SectionId section)
    {
        var found = Workspaces.FindSlot(slotKey);
        if (found is null || !found.Value.Slot.Contains(section)) return false;
        _activeTabs[slotKey] = section;
        _collapsed.Remove(slotKey);
        OnPropertyChanged(nameof(CollapsedPanels));
        LayoutChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    /// <summary>True when the section is on screen now: S-01 always; others when their slot is shown, expanded and the tab active.</summary>
    public bool IsSectionVisible(SectionId section)
    {
        if (section == SectionId.RaceOverview) return true;
        foreach (var slot in ActiveDefinition.Slots)
            if (IsSlotShown(slot.Key) && !IsCollapsed(slot.Key) && ActiveTab(slot.Key) == section)
                return true;
        return false;
    }

    /// <summary>The slot is laid out: no panel is maximized, or this is the maximized one.</summary>
    public bool IsSlotShown(string slotKey) => _maximizedSlot == null || _maximizedSlot == slotKey;

    /// <summary>
    /// The shortest sequence of user actions that brings <paramref name="section"/> on screen (UX-11, AC-UX-03):
    /// at most two from any state. In the current workspace: restore a maximized panel if it hides the slot, then the
    /// tab if needed. Elsewhere: Ctrl+digit (which also restores) and the tab if needed. Empty when already visible.
    /// </summary>
    public IReadOnlyList<ShellAction> PlanRoute(SectionId section)
    {
        if (IsSectionVisible(section)) return Array.Empty<ShellAction>();

        List<ShellAction>? best = null;
        bool bestHere = false;
        foreach (var ws in Workspaces.All)
        {
            foreach (var slot in ws.Slots)
            {
                if (!slot.Contains(section)) continue;
                var route = new List<ShellAction>(2);
                bool here = ws.Id == _workspace;
                if (!here)
                    route.Add(new ShellAction(ShellActionKind.SwitchWorkspace, ws.Id));
                else if (!IsSlotShown(slot.Key))
                    route.Add(new ShellAction(ShellActionKind.RestorePanel, ws.Id));
                if (ActiveTab(slot.Key) != section || IsCollapsed(slot.Key))
                    route.Add(new ShellAction(ShellActionKind.ActivateTab, ws.Id, slot.Key, section));
                // Shorter wins; on a tie the current workspace wins (the user stays where they are)
                if (best == null || route.Count < best.Count || (route.Count == best.Count && here && !bestHere))
                {
                    best = route;
                    bestHere = here;
                }
            }
        }
        return best ?? (IReadOnlyList<ShellAction>)Array.Empty<ShellAction>();
    }

    /// <summary>Runs one action of <see cref="PlanRoute"/> as the user would.</summary>
    public void Execute(ShellAction action)
    {
        switch (action.Kind)
        {
            case ShellActionKind.SwitchWorkspace:
                SwitchWorkspace(action.Workspace);
                break;
            case ShellActionKind.ActivateTab:
                if (action.SlotKey != null) ActivateTab(action.SlotKey, action.Section);
                break;
            case ShellActionKind.RestorePanel:
                RestoreMaximized();
                break;
        }
    }

    /// <summary>Navigation from the command palette or a link: runs the planned route.</summary>
    public void NavigateTo(SectionId section)
    {
        foreach (var a in PlanRoute(section)) Execute(a);
    }

    // ---------------- Collapse and maximize (10 §12) ----------------

    /// <summary>Collapsed slot keys over all workspaces (setting <c>CollapsedPanels</c>, 04 §10).</summary>
    public IReadOnlyCollection<string> CollapsedPanels => _collapsed.ToArray();

    public bool IsCollapsed(string slotKey) => _collapsed.Contains(slotKey);

    /// <summary>Collapses a secondary panel to its header or expands it; false for a panel that never collapses (S-03, the table).</summary>
    public bool ToggleCollapsed(string slotKey)
    {
        var found = Workspaces.FindSlot(slotKey);
        if (found is null || !found.Value.Slot.Collapsible) return false;
        if (!_collapsed.Remove(slotKey))
        {
            _collapsed.Add(slotKey);
            if (_maximizedSlot == slotKey) _maximizedSlot = null;
        }
        OnPropertyChanged(nameof(CollapsedPanels));
        LayoutChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    /// <summary>Slot key of the panel expanded to the whole workspace, or null.</summary>
    public string? MaximizedSlot => _maximizedSlot;

    /// <summary>Double click on the header: a chart panel of the active workspace fills the workspace, or goes back.</summary>
    public bool ToggleMaximize(string slotKey)
    {
        var slot = ActiveDefinition.FindSlot(slotKey);
        if (slot is null || !slot.Maximizable) return false;
        if (_maximizedSlot == slotKey)
            _maximizedSlot = null;
        else
        {
            _maximizedSlot = slotKey;
            _collapsed.Remove(slotKey);
        }
        OnPropertyChanged(nameof(MaximizedSlot));
        LayoutChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    public bool RestoreMaximized()
    {
        if (_maximizedSlot == null) return false;
        _maximizedSlot = null;
        OnPropertyChanged(nameof(MaximizedSlot));
        LayoutChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    // ---------------- Escape cascade (10 §9) ----------------

    /// <summary>
    /// Adds an Esc step of a section (second step of a mark, search, pinned time cursor — 10 §9). Steps run in the
    /// order added; the first that returns true consumes Esc. After them the shell restores a maximized panel; the
    /// window then leaves full screen. Esc never clears the selected team (10 §9).
    /// </summary>
    public void AddEscapeStep(Func<bool> step) => _escapeSteps.Add(step);

    /// <summary>True when Esc was consumed before the window level (full screen).</summary>
    public bool HandleEscape()
    {
        foreach (var step in _escapeSteps)
            if (step()) return true;
        return RestoreMaximized();
    }

    // ---------------- Density and scale (10 §12, UX-16) ----------------

    public DensityMode Density
    {
        get => _density;
        set
        {
            if (!Enum.IsDefined(value) || value == _density) return;
            _density = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(Sizes));
            AppearanceChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public LabWorkspaceSizes Sizes => LabWorkspace.Sizes(_density);

    /// <summary>UI scale 80…200 % in steps of 10 (04 §10), applied as the root LayoutTransform.</summary>
    public int UiScalePercent
    {
        get => _uiScalePercent;
        set
        {
            int v = ClampScale(value);
            if (v == _uiScalePercent) return;
            _uiScalePercent = v;
            OnPropertyChanged();
            OnPropertyChanged(nameof(UiScale));
            AppearanceChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public double UiScale => _uiScalePercent / 100.0;

    /// <summary>Ctrl+=.</summary>
    public void ZoomIn() => UiScalePercent = _uiScalePercent + UiScaleLimits.StepPercent;

    /// <summary>Ctrl+−.</summary>
    public void ZoomOut() => UiScalePercent = _uiScalePercent - UiScaleLimits.StepPercent;

    /// <summary>Ctrl+0.</summary>
    public void ResetZoom() => UiScalePercent = UiScaleLimits.DefaultPercent;

    /// <summary>Clamps to 80…200 and snaps to the 10 % grid (Sanitize of 04 §10 does the same for settings).</summary>
    public static int ClampScale(int percent)
    {
        double snapped = Math.Round(percent / (double)UiScaleLimits.StepPercent, MidpointRounding.AwayFromZero) * UiScaleLimits.StepPercent;
        return (int)Math.Clamp(snapped, UiScaleLimits.MinPercent, UiScaleLimits.MaxPercent);
    }

    // ---------------- Frames (05 §8, 10 §11.1) ----------------

    public RaceControlFrame Frame => _frame;

    /// <summary>
    /// UI-09: recording status and switch of the window's status line (04 §10, 06 §14). Follows every applied frame;
    /// the switch is wired to the command path by <see cref="RecordingStatusView.Install"/>. Off by default.
    /// </summary>
    public RecordingStatusViewModel Recording { get; }

    /// <summary>A race is known: live sample, history or rows. Otherwise the empty state "Нет гонки" (10 §10), no zeros.</summary>
    public bool HasRace { get; private set; }

    /// <summary>S-01 status: "Нет гонки" or the data freshness in words (09 §3.2).</summary>
    public string StatusText { get; private set; } = NoRaceTitle;

    public const string NoRaceTitle = "Нет гонки";

    public const string NoRaceExplanation =
        "Race Control покажет гонку, когда iRacing передаст данные сессии. Демо-режим и записи открываются в Hub. " +
        "Race Control только читает данные и ничего не отправляет в iRacing.";

    /// <summary>
    /// Takes the latest immutable frame on the UI thread. Cheap: stores it and raises <see cref="FrameApplied"/>;
    /// sections apply it as a diff by EntryId (10 §11.1). A null frame is the empty state.
    /// </summary>
    public void ApplyFrame(RaceControlFrame? frame)
    {
        _frame = frame ?? RaceControlFrame.Empty;
        bool hasRace = _frame.Live != null || _frame.History != null || !_frame.Rows.IsDefaultOrEmpty;
        string status = hasRace ? FreshnessText(_frame.Summary.DataFreshness) : NoRaceTitle;
        if (hasRace != HasRace)
        {
            HasRace = hasRace;
            OnPropertyChanged(nameof(HasRace));
        }
        if (status != StatusText)
        {
            StatusText = status;
            OnPropertyChanged(nameof(StatusText));
        }
        Recording.ApplyFrame(_frame);
        OnPropertyChanged(nameof(Frame));
        FrameApplied?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Freshness in words for the S-01 chip (09 §3.2); the age in seconds is added by S-01 (UI-04).</summary>
    public static string FreshnessText(Freshness freshness) => freshness switch
    {
        Freshness.Fresh => "данные свежие",
        Freshness.Aging => "данные стареют",
        Freshness.Stale => "данные устарели",
        _ => "нет данных",
    };

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
