using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using ApexHUD.Core.Theme;
using ApexHUD.Windows.RaceControl.Shell;
using ApexHUD.Windows.RaceControl.Views.Strategy;
using K = ApexHUD.Core.Theme.LabWorkspace.SizeKeys;

namespace ApexHUD.Windows.RaceControl.Views.Overview;

/// <summary>
/// S-01 Race Overview (10 §3): the content of the window strip — track · type · time, the overall leader, chips of the
/// flag, the source, the freshness (with the age) and the history, and our summary. A click on the history chip opens
/// the coverage and the list of gaps; a click on the freshness chip opens the source diagnostics (10 §3).
/// </summary>
public sealed class RaceOverviewView : UserControl
{
    private readonly RaceOverviewViewModel _vm;
    private readonly TextBlock _clock, _track, _leader, _flag, _source, _fresh, _history, _own;
    private readonly Border _flagChip, _sourceChip, _freshChip, _historyChip;
    private readonly DispatcherTimer _timer;
    private readonly Popup _historyPopup, _sourcePopup;
    private readonly StackPanel _gapList;
    private readonly TextBlock _coverageText, _sourceText;

    public RaceOverviewView(ShellViewModel? shell, Func<TimeSpan>? clock = null)
        : this(shell, new RaceOverviewViewModel(clock))
    {
    }

    public RaceOverviewView(ShellViewModel? shell, RaceOverviewViewModel viewModel)
    {
        _vm = viewModel;
        PanelUi.Id(this, "rc-section-s01", "Обзор гонки");
        VerticalAlignment = VerticalAlignment.Center;
        var strip = new PriorityPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 8, 0) };

        _clock = PanelUi.Number(K.TextFontSize, LabTheme.Text, bold: true);
        _clock.Margin = new Thickness(0, 0, 12, 0);
        Add(strip, _clock, 100, "rc-s01-clock", "Время гонки");

        _track = PanelUi.Text(K.LabelFontSize, LabWorkspace.TextSecondary);
        _track.Margin = new Thickness(0, 0, 12, 0);
        Add(strip, _track, 20, "rc-s01-track", "Трасса и тип гонки");
        // UI-10M (DL-065): the track and the leader trim with «…» before any chip is dropped; full text in the tooltip
        PriorityPanel.SetMinLength(_track, TrackMinLength);

        _leader = PanelUi.Text(K.LabelFontSize, LabWorkspace.TextSecondary);
        _leader.Margin = new Thickness(0, 0, 12, 0);
        Add(strip, _leader, 30, "rc-s01-leader", "Лидер в общем зачёте");
        PriorityPanel.SetMinLength(_leader, LeaderMinLength);

        _flag = PanelUi.Text(K.LabelFontSize, bold: true);
        _flagChip = PanelUi.Chip(_flag);
        Add(strip, _flagChip, 90, "rc-s01-flag", "Флаг");

        _source = PanelUi.Text(K.LabelFontSize);
        _sourceChip = PanelUi.Chip(_source);
        Add(strip, _sourceChip, 70, "rc-s01-source", "Источник");

        _fresh = PanelUi.Text(K.LabelFontSize);
        _freshChip = PanelUi.Chip(_fresh);
        _freshChip.Cursor = Cursors.Hand;
        _freshChip.ToolTip = "Диагностика источника";
        Add(strip, _freshChip, 80, "rc-s01-freshness", "Свежесть данных");

        _history = PanelUi.Text(K.LabelFontSize);
        _historyChip = PanelUi.Chip(_history);
        _historyChip.Cursor = Cursors.Hand;
        _historyChip.ToolTip = "Покрытие истории и разрывы";
        Add(strip, _historyChip, 60, "rc-s01-history", "История");
        PriorityPanel.SetMinLength(_historyChip, HistoryMinLength); // coverage and gaps stay in its popup

        _own = PanelUi.Text(K.TextFontSize, LabTheme.GoldText, bold: true);
        _own.Margin = new Thickness(4, 0, 0, 0);
        Add(strip, _own, 95, "rc-s01-own", "Наша команда");

        // Popups: coverage + gaps (history chip), diagnostics (freshness chip)
        _coverageText = PanelUi.Text(K.TextFontSize);
        _coverageText.TextWrapping = TextWrapping.Wrap;
        _coverageText.TextTrimming = TextTrimming.None;
        _gapList = new StackPanel { Margin = new Thickness(0, 6, 0, 0) };
        _historyPopup = PopupWith(_historyChip, new StackPanel { Children = { PanelUi.Caption("Покрытие истории"), _coverageText, _gapList } });
        _sourceText = PanelUi.Text(K.TextFontSize);
        _sourceText.TextWrapping = TextWrapping.Wrap;
        _sourceText.TextTrimming = TextTrimming.None;
        _sourcePopup = PopupWith(_freshChip, new StackPanel { Children = { PanelUi.Caption("Источник данных"), _sourceText } });
        _historyChip.MouseLeftButtonUp += (_, e) => { _historyPopup.IsOpen = !_historyPopup.IsOpen; e.Handled = true; };
        _freshChip.MouseLeftButtonUp += (_, e) => { _sourcePopup.IsOpen = !_sourcePopup.IsOpen; e.Handled = true; };
        shell?.AddEscapeStep(ClosePopups);

        Content = strip;
        _vm.Changed += (_, _) => Render();
        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(500) };
        _timer.Tick += (_, _) => { if (IsVisible) _vm.Tick(); };
        Loaded += (_, _) => _timer.Start();
        Unloaded += (_, _) => _timer.Stop();
        if (shell != null)
        {
            shell.FrameApplied += (_, _) => _vm.ApplyFrame(shell.Frame);
            _vm.ApplyFrame(shell.Frame);
        }
        Render();
    }

    /// <summary>The narrowest the track text may be trimmed to (DIP, margin included) before it is dropped (UI-10M).</summary>
    public const double TrackMinLength = 120;

    /// <summary>The narrowest the leader text may be trimmed to (DIP, margin included) before it is dropped (UI-10M).</summary>
    public const double LeaderMinLength = 96;

    /// <summary>The narrowest the history chip may be trimmed to (DIP, margin included) before it is dropped (UI-10M).</summary>
    public const double HistoryMinLength = 140;

    public RaceOverviewViewModel ViewModel => _vm;

    public bool IsHistoryOpen => _historyPopup.IsOpen;

    /// <summary>The history chip's click (10 §3); also for tests.</summary>
    public void ToggleHistory() => _historyPopup.IsOpen = !_historyPopup.IsOpen;

    private bool ClosePopups()
    {
        if (!_historyPopup.IsOpen && !_sourcePopup.IsOpen) return false;
        _historyPopup.IsOpen = false;
        _sourcePopup.IsOpen = false;
        return true;
    }

    private static void Add(PriorityPanel strip, FrameworkElement e, int priority, string id, string name)
    {
        PriorityPanel.SetPriority(e, priority);
        PanelUi.Id(e, id, name);
        strip.Children.Add(e);
    }

    private static Popup PopupWith(UIElement target, UIElement content)
    {
        var frame = new Border
        {
            Child = content,
            MaxWidth = 520,
            Padding = new Thickness(12, 8, 12, 8),
            Background = LabWorkspace.Tooltip,
            BorderBrush = LabWorkspace.TooltipBorder,
            BorderThickness = new Thickness(1),
        };
        // A popup is its own visual tree: the window's tabular digits (UI-10M, 09 §4.2) do not reach it by inheritance
        System.Windows.Documents.Typography.SetNumeralAlignment(frame, FontNumeralAlignment.Tabular);
        return new Popup { PlacementTarget = target, Placement = PlacementMode.Bottom, StaysOpen = false, Child = frame };
    }

    private void Render()
    {
        _clock.Text = _vm.Clock;
        _track.Text = _vm.Track;
        _track.ToolTip = string.IsNullOrEmpty(_vm.Track) ? null : _vm.Track;
        _leader.Text = _vm.Leader;
        _leader.ToolTip = string.IsNullOrEmpty(_vm.Leader) ? null : _vm.Leader;
        _flag.Text = _vm.Flag;
        Tone(_flagChip, _flag, _vm.FlagTone);
        _source.Text = _vm.Source;
        Tone(_sourceChip, _source, _vm.SourceTone);
        _fresh.Text = _vm.Freshness;
        Tone(_freshChip, _fresh, _vm.FreshnessTone);
        _history.Text = _vm.History;
        Tone(_historyChip, _history, _vm.HistoryTone);
        _own.Text = _vm.Own;
        _coverageText.Text = _vm.Coverage;
        _sourceText.Text = _vm.SourceDetails;
        _gapList.Children.Clear();
        foreach (var g in _vm.Gaps.Take(12))
            _gapList.Children.Add(PanelUi.Text(K.SecondaryFontSize, LabWorkspace.TextSecondary, text: g.From + " · " + g.Duration + " · " + g.Reason));
        if (_vm.Gaps.Length > 12)
            _gapList.Children.Add(PanelUi.Text(K.SecondaryFontSize, LabTheme.Muted, text: "ещё " + (_vm.Gaps.Length - 12) + " — в ленте событий, фильтр «Данные»"));
    }

    private static void Tone(Border chip, TextBlock text, ChipTone tone)
    {
        (chip.BorderBrush, chip.Background, text.Foreground) = tone switch
        {
            ChipTone.Good => ((Brush)LabWorkspace.FlagGreenLine, (Brush)LabWorkspace.FlagGreenBg, (Brush)LabWorkspace.FlagGreenText),
            ChipTone.Caution => (LabWorkspace.FlagYellow, Brushes.Transparent, LabWorkspace.FlagYellow),
            ChipTone.Warning => (LabWorkspace.Warning, Brushes.Transparent, LabWorkspace.Warning),
            ChipTone.Bad => (LabTheme.Red, Brushes.Transparent, LabWorkspace.RedOnHighlight),
            _ => (LabWorkspace.LineStrong, Brushes.Transparent, LabWorkspace.TextSecondary),
        };
    }
}
