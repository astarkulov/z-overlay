using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.Settings;
using ApexHUD.Core.Theme;
using ApexHUD.Windows.RaceControl.Shell;
using ApexHUD.Windows.RaceControl.Views.Overview;

namespace ApexHUD.Windows.RaceControl.Views.Recording;

/// <summary>
/// UI-09: the recording status in the window's status line (the S-01 strip, 10 §3, §10) and the recording switch in
/// its popup (04 §10). Shows off / waiting / writing / memory only (reason), a restored or continued saved race with the
/// gap length, a closed race «история сохраняется», and the marks that are not on disk yet (Pending ⚠, Failed ✕) with a
/// sign and a caption (AC-UX-06). No first-open dialog (UI-08, Hardening). Nothing is sent to iRacing.
/// </summary>
public partial class RecordingStatusView : UserControl
{
    private readonly RecordingStatusViewModel _vm;

    /// <param name="shell">The window's shell: its <see cref="ShellViewModel.Recording"/> is shown and Esc closes the popup.</param>
    /// <param name="viewModel">The state to show when there is no shell (tests); ignored with a shell.</param>
    public RecordingStatusView(ShellViewModel? shell, RecordingStatusViewModel? viewModel = null)
    {
        _vm = shell?.Recording ?? viewModel ?? new RecordingStatusViewModel();
        InitializeComponent();
        StatusButton.SetResourceReference(StyleProperty, "RcFlatButton");
        DetailsPopup.PlacementTarget = StatusButton;
        SwitchTitleText.Text = RecordingStatusViewModel.SwitchTitle;
        DescriptionText.Text = RecordingStatusViewModel.SwitchDescription;
        KeepText.Text = RecordingStatusViewModel.KeepNotice;
        shell?.AddEscapeStep(ClosePopup);
        _vm.Changed += (_, _) => Render();
        Render();
    }

    public RecordingStatusViewModel ViewModel => _vm;

    public bool IsDetailsOpen => DetailsPopup.IsOpen;

    /// <summary>The chip's click (also Enter on the focused chip; tests call it).</summary>
    public void ToggleDetails() => DetailsPopup.IsOpen = !DetailsPopup.IsOpen;

    /// <summary>The switch as the user clicks it (tests call it): through the view model only.</summary>
    public void ClickSwitch()
    {
        RecordSwitch.IsChecked = !(RecordSwitch.IsChecked == true);
        ApplySwitch();
    }

    /// <summary>
    /// Puts the status into the window's status line (the right part of the S-01 strip, before the key hints) and wires
    /// the switch: <paramref name="commands"/> is the window's command path (<see cref="SetHistoryRecording"/>),
    /// <paramref name="settings"/> gives the initial value of <c>RaceControl.HistoryRecording</c> (Off by default) and
    /// receives the user's choice after the history accepted it. The window factory calls it once (INT-01 / INT-08);
    /// a second call returns the installed view and rewires it. Null when the strip has no place for it.
    /// </summary>
    public static RecordingStatusView? Install(RaceControlWindow window, IRaceCommandSink? commands, RaceControlSettings? settings = null)
    {
        ArgumentNullException.ThrowIfNull(window);
        var shell = window.Shell;
        var requested = settings?.HistoryRecordingMode ?? HistoryRecordingMode.Off;
        Action<HistoryRecordingMode>? persist = settings == null ? null : m => settings.HistoryRecordingMode = m;
        shell.Recording.Connect(commands, requested, persist);

        if (window.OverviewStrip.Child is not DockPanel dock) return null;
        StackPanel? right = null;
        foreach (UIElement c in dock.Children)
            if (c is StackPanel sp && DockPanel.GetDock(sp) == Dock.Right) { right = sp; break; }
        if (right == null) return null;
        foreach (UIElement c in right.Children)
            if (c is RecordingStatusView existing) return existing;
        var view = new RecordingStatusView(shell) { Margin = new Thickness(0, 0, 12, 0) };
        right.Children.Insert(0, view);
        return view;
    }

    private bool ClosePopup()
    {
        if (!DetailsPopup.IsOpen) return false;
        DetailsPopup.IsOpen = false;
        return true;
    }

    private void StatusButton_Click(object sender, RoutedEventArgs e) => ToggleDetails();

    private void RecordSwitch_Click(object sender, RoutedEventArgs e) => ApplySwitch();

    private void ApplySwitch()
    {
        _vm.SetRecording(RecordSwitch.IsChecked == true);
        Render(); // a refused switch goes back to the setting (10 §10)
    }

    private void Render()
    {
        // Status chip: sign + caption; the tone only adds to it
        SignText.Visibility = _vm.IndicatorSign is RecordingSign.Dot or RecordingSign.Circle ? Visibility.Visible : Visibility.Collapsed;
        SignText.Text = _vm.IndicatorSign switch
        {
            RecordingSign.Dot => "●",
            RecordingSign.Circle => "○",
            _ => "",
        };
        SignWarning.Visibility = _vm.IndicatorSign == RecordingSign.Warning ? Visibility.Visible : Visibility.Collapsed;
        StatusTextBlock.Text = _vm.StatusText;
        ContinuityTextBlock.Text = _vm.ContinuityText.Length > 0 ? " · " + _vm.ContinuityText : "";
        ContinuityTextBlock.Visibility = _vm.ContinuityText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        var (border, fore) = ToneBrushes(_vm.Tone);
        Chip.BorderBrush = border;
        SignText.Foreground = fore;
        StatusTextBlock.Foreground = fore;
        ContinuityTextBlock.Foreground = _vm.Continuity == RecordingContinuity.Continued || _vm.Continuity == RecordingContinuity.Recovered
            ? LabWorkspace.Warning
            : LabWorkspace.TextSecondary;
        StatusButton.ToolTip = _vm.Summary + " · нажмите: запись на диск вкл/выкл и подробности";
        System.Windows.Automation.AutomationProperties.SetName(StatusButton, "Запись истории: " + _vm.Summary);

        // Marks not on disk (06 §14.2, AC-UX-06): sign and caption, never colour alone
        PendingBadge.Visibility = _vm.PendingMarks > 0 ? Visibility.Visible : Visibility.Collapsed;
        PendingTextBlock.Text = _vm.PendingText;
        FailedBadge.Visibility = _vm.FailedMarks > 0 ? Visibility.Visible : Visibility.Collapsed;
        FailedTextBlock.Text = _vm.FailedText;

        // Popup
        RecordSwitch.IsChecked = _vm.IsRecordingRequested;
        ErrorText.Text = _vm.LastError ?? "";
        ErrorText.Visibility = _vm.LastError != null ? Visibility.Visible : Visibility.Collapsed;
        DetailsText.Text = _vm.Summary + ". " + _vm.Details;
        string marks = string.Join(" ", new[] { _vm.PendingText, _vm.FailedText }.Where(s => s.Length > 0));
        MarksText.Text = marks.Length > 0 ? "Отметки: " + marks + ". Отметка считается сохранённой только после записи на диск." : "";
        MarksText.Visibility = marks.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        KeepText.Visibility = _vm.IsRecordingRequested || _vm.Continuity != RecordingContinuity.None ? Visibility.Visible : Visibility.Collapsed;
    }

    private static (Brush Border, Brush Text) ToneBrushes(ChipTone tone) => tone switch
    {
        ChipTone.Good => (LabWorkspace.FlagGreenLine, LabWorkspace.FlagGreenText),
        ChipTone.Warning => (LabWorkspace.Warning, LabWorkspace.Warning),
        ChipTone.Bad => (LabTheme.Red, LabWorkspace.RedOnHighlight),
        _ => (LabWorkspace.LineStrong, LabWorkspace.TextSecondary),
    };
}
