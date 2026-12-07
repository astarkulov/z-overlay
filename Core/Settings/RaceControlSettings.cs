using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Windows.RaceControl;
using ApexHUD.Windows.RaceControl.Controls;
using ApexHUD.Windows.RaceControl.Shell;

namespace ApexHUD.Core.Settings;

/// <summary>
/// Saved placement of the Race Control window (10 §7.4): monitor <see cref="DeviceName"/>, normal-state bounds in DIP,
/// maximized, full screen. Null in <see cref="RaceControlSettings.Window"/> = the window was never closed: first start on
/// the primary monitor, maximized (04 §10). Restoring clamps the bounds to the monitor (<see cref="WindowPlacement.Resolve"/>).
/// </summary>
public sealed class RaceControlWindowSettings
{
    public string? DeviceName { get; set; }
    public double Left { get; set; }
    public double Top { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
    public bool Maximized { get; set; }
    public bool Fullscreen { get; set; }

    /// <summary>The placement the window restores from (<see cref="WindowPlacement.Resolve"/> handles a missing monitor).</summary>
    public SavedWindowPlacement ToPlacement() =>
        new(DeviceName, new System.Windows.Rect(Left, Top, Math.Max(0, Width), Math.Max(0, Height)), Maximized, Fullscreen);

    /// <summary>What the window reported on close (<see cref="RaceControlWindow.CapturePlacement"/>).</summary>
    public static RaceControlWindowSettings From(SavedWindowPlacement p)
    {
        var b = p.NormalBounds;
        bool empty = b.IsEmpty;
        return new RaceControlWindowSettings
        {
            DeviceName = p.DeviceName,
            Left = empty ? 0 : b.X,
            Top = empty ? 0 : b.Y,
            Width = empty ? 0 : b.Width,
            Height = empty ? 0 : b.Height,
            Maximized = p.Maximized,
            Fullscreen = p.Fullscreen,
        };
    }

    /// <summary>Finite coordinates within ±50 000 DIP (as the widgets, <see cref="AppSettings.Sanitize"/>), sizes ≥ 0.</summary>
    public void Sanitize()
    {
        static double Fin(double v) => double.IsFinite(v) ? v : 0;
        Left = Math.Clamp(Fin(Left), -50000, 50000);
        Top = Math.Clamp(Fin(Top), -50000, 50000);
        Width = Math.Clamp(Fin(Width), 0, 50000);
        Height = Math.Clamp(Fin(Height), 0, 50000);
        if (DeviceName != null && (DeviceName.Length == 0 || DeviceName.Length > 256)) DeviceName = null;
    }

    public RaceControlWindowSettings Clone() => (RaceControlWindowSettings)MemberwiseClone();
}

/// <summary>
/// The <c>RaceControl</c> section of the settings (04 §10, settings schema 4 — 05 §10). Every field has the default of
/// 04 §10, so a file without the section (schemas 1–3) gets exactly these values: the migration only adds defaults and
/// never rewrites a value of the user. <see cref="Sanitize"/> clamps the ranges. Enumerations are stored by name.
/// <list type="bullet">
/// <item><see cref="HistoryRecording"/> = Off: writing the history to disk needs the user's consent. Only the user switches it
/// to LiveRaces (UI-09); the App hands it to <c>RaceControlHost.HistoryRecording</c>, which turns the journal of the live
/// history on (INT-08, 06 §14). A missing, unknown or damaged value is Off (<see cref="Sanitize"/>,
/// <see cref="HistoryRecordingMode"/>): nothing ever switches recording on by itself.</item>
/// <item><see cref="Window"/> is never reset by <see cref="ResetToDefault"/> or <see cref="AppSettings.ResetToDefault"/> (05 §10, 10 §7.4).</item>
/// </list>
/// </summary>
public sealed class RaceControlSettings
{
    public const int RetentionMaxRacesMin = 1, RetentionMaxRacesMax = 200, RetentionMaxRacesDefault = 20;
    public const double RetentionMaxGbMin = 0.5, RetentionMaxGbMax = 50, RetentionMaxGbDefault = 2;

    /// <summary>
    /// <c>Off</c> or <c>LiveRaces</c> (<see cref="HistoryRecordingMode"/>); default Off (04 §10). LiveRaces writes the history
    /// the window leads to <c>%AppData%\ApexHUD\racecontrol\live</c> and restores it after a restart (06 §14, INT-08).
    /// </summary>
    public string HistoryRecording { get; set; } = nameof(HistoryRecordingMode.Off);

    /// <summary>Archived races kept, 1…200 (older ones go to the Recycle Bin, 06 §11).</summary>
    public int RetentionMaxRaces { get; set; } = RetentionMaxRacesDefault;

    /// <summary>Space for archived races, 0.5…50 GB.</summary>
    public double RetentionMaxGb { get; set; } = RetentionMaxGbDefault;

    /// <summary>Open the window when a race starts (shown without activation, 10 §7.1).</summary>
    public bool OpenOnRaceStart { get; set; }

    /// <summary>The selected team follows the camera; «наша команда» (OwnEntryId) never does (05 §3.2).</summary>
    public bool FollowCamera { get; set; }

    /// <summary>Names and IDs replaced in exports (06 §9).</summary>
    public bool ExportAnonymize { get; set; } = true;

    /// <summary>Saved window placement; null = never saved (primary monitor, maximized).</summary>
    public RaceControlWindowSettings? Window { get; set; }

    /// <summary>Active workspace by name (<see cref="WorkspaceId"/>); default Strategist (04 §10).</summary>
    public string Workspace { get; set; } = nameof(WorkspaceId.Strategist);

    /// <summary>Column preset per Live Timing slot (slot key → <see cref="ColumnPresetId"/> name); empty = built-in presets.</summary>
    public Dictionary<string, string> ColumnPresets { get; set; } = new(StringComparer.Ordinal);

    /// <summary><c>Compact</c>, <c>Comfortable</c> or <c>Large</c> (<see cref="DensityMode"/>); default Comfortable (10 §12).</summary>
    public string Density { get; set; } = nameof(DensityMode.Comfortable);

    /// <summary>UI scale of the window, 80…200 % in steps of 10; default 100 % (10 §12).</summary>
    public int UiScale { get; set; } = UiScaleLimits.DefaultPercent;

    /// <summary>Collapsed secondary panels (slot keys of <see cref="Workspaces"/>); default none.</summary>
    public List<string> CollapsedPanels { get; set; } = new();

    /// <summary>The user's own Live Timing columns (column IDs, 10 §12); empty = the columns of the preset.</summary>
    public List<string> UserColumns { get; set; } = new();

    [JsonIgnore]
    public HistoryRecordingMode HistoryRecordingMode
    {
        get => Enum.TryParse<HistoryRecordingMode>(HistoryRecording, out var m) && Enum.IsDefined(m) ? m : HistoryRecordingMode.Off;
        set => HistoryRecording = (Enum.IsDefined(value) ? value : HistoryRecordingMode.Off).ToString();
    }

    [JsonIgnore]
    public DensityMode DensityMode
    {
        get => Enum.TryParse<DensityMode>(Density, out var d) && Enum.IsDefined(d) ? d : DensityMode.Comfortable;
        set => Density = (Enum.IsDefined(value) ? value : DensityMode.Comfortable).ToString();
    }

    [JsonIgnore]
    public WorkspaceId WorkspaceId
    {
        get => Enum.TryParse<WorkspaceId>(Workspace, out var w) && Enum.IsDefined(w) ? w : Workspaces.Default;
        set => Workspace = (Enum.IsDefined(value) ? value : Workspaces.Default).ToString();
    }

    /// <summary>Clamps every value into its range (04 §10); unknown names fall back to the defaults.</summary>
    public void Sanitize()
    {
        HistoryRecording = IsName<HistoryRecordingMode>(HistoryRecording) ? HistoryRecording : nameof(HistoryRecordingMode.Off);
        Density = IsName<DensityMode>(Density) ? Density : nameof(DensityMode.Comfortable);
        Workspace = IsName<WorkspaceId>(Workspace) ? Workspace : Workspaces.Default.ToString();
        RetentionMaxRaces = Math.Clamp(RetentionMaxRaces, RetentionMaxRacesMin, RetentionMaxRacesMax);
        RetentionMaxGb = double.IsFinite(RetentionMaxGb)
            ? Math.Clamp(RetentionMaxGb, RetentionMaxGbMin, RetentionMaxGbMax)
            : RetentionMaxGbDefault;
        UiScale = ShellViewModel.ClampScale(UiScale);

        // Only collapsible panels; S-03 and the tables never collapse (10 §12)
        CollapsedPanels = (CollapsedPanels ?? new())
            .Where(k => !string.IsNullOrEmpty(k) && Workspaces.FindSlot(k) is { Slot.Collapsible: true })
            .Distinct(StringComparer.Ordinal)
            .ToList();
        // Only known columns, each once, order kept
        UserColumns = (UserColumns ?? new())
            .Where(id => !string.IsNullOrEmpty(id) && TimingColumns.TryGet(id, out _))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var presets = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var kv in ColumnPresets ?? new Dictionary<string, string>())
            if (!string.IsNullOrEmpty(kv.Key) && Workspaces.FindSlot(kv.Key) is not null && IsName<ColumnPresetId>(kv.Value))
                presets[kv.Key] = kv.Value;
        ColumnPresets = presets;
        Window?.Sanitize();
    }

    /// <summary>
    /// Restores one field (by property name) to its default. <see cref="Window"/> is never reset (05 §10): false, as for an
    /// unknown name.
    /// </summary>
    public bool ResetToDefault(string propertyName)
    {
        if (propertyName == nameof(Window)) return false;
        var p = typeof(RaceControlSettings).GetProperty(propertyName);
        if (p == null || !p.CanWrite || p.GetSetMethod() == null || p.GetCustomAttributes(typeof(JsonIgnoreAttribute), true).Length > 0) return false;
        p.SetValue(this, p.GetValue(new RaceControlSettings()));
        Sanitize();
        return true;
    }

    /// <summary>The whole section back to the defaults of 04 §10, except <see cref="Window"/> (05 §10).</summary>
    public RaceControlSettings DefaultsKeepingWindow() => new() { Window = Window?.Clone() };

    /// <summary>The shell state the window had when it closed (workspace, density, scale, collapsed panels).</summary>
    public void CaptureShell(ShellViewModel shell)
    {
        ArgumentNullException.ThrowIfNull(shell);
        WorkspaceId = shell.ActiveWorkspace;
        DensityMode = shell.Density;
        UiScale = shell.UiScalePercent;
        CollapsedPanels = shell.CollapsedPanels.OrderBy(k => k, StringComparer.Ordinal).ToList();
    }

    /// <summary>A shell with this section's workspace, density, scale and collapsed panels.</summary>
    public ShellViewModel CreateShell() => new(WorkspaceId, DensityMode, UiScale, CollapsedPanels);

    private static bool IsName<T>(string? name) where T : struct, Enum =>
        !string.IsNullOrEmpty(name) && Enum.GetNames<T>().Contains(name, StringComparer.Ordinal);
}
