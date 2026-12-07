using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.Theme;
using ApexHUD.Windows.RaceControl.Controls.Charts;
using ApexHUD.Windows.RaceControl.Shell;
using ApexHUD.Windows.RaceControl.Views.Strategy;
using K = ApexHUD.Core.Theme.LabWorkspace.SizeKeys;

namespace ApexHUD.Windows.RaceControl.Views.Teams;

/// <summary>
/// S-05 Teams (10 §3): the card of the focused team — header with ★ and ✕, tabs Обзор / Стинты / Визиты / Пилоты /
/// Заметки, the overview tiles, the last visits with marks (Q4, <c>rc-q4</c>), the observation coverage, the last note
/// and the drivers. Lines that do not fit the slot are dropped from the end (no scroll bar, 10 §12).
/// </summary>
public sealed class TeamCardView : UserControl
{
    private static readonly string[] TabTitles = ["Обзор", "Стинты", "Визиты", "Пилоты", "Заметки"];

    private readonly TeamCardViewModel _vm;
    private readonly TextBlock _title, _subtitle, _positions, _pinned;
    private readonly Button _star, _clear;
    private readonly TextBlock _starText;
    private readonly Button[] _tabs = new Button[TabTitles.Length];
    private readonly PriorityPanel _body;
    private readonly (TextBlock Value, TextBlock Detail, TextBlock Title)[] _tiles = new (TextBlock, TextBlock, TextBlock)[4];
    private readonly UniformGrid _tileGrid;
    private readonly StackPanel _visits;
    private readonly PriorityPanel _visitLines;
    private readonly TextBlock _coverage, _note, _drivers;

    public TeamCardView(ShellViewModel? shell, ChartWorkspace charts, IRaceCommandSink? commands = null)
        : this(shell, new TeamCardViewModel(charts.Selection, charts.Axis, commands))
    {
    }

    public TeamCardView(ShellViewModel? shell, TeamCardViewModel viewModel)
    {
        _vm = viewModel;
        PanelUi.Id(this, "rc-section-s05", "Команды");
        var root = new DockPanel { Margin = new Thickness(10, 4, 10, 4), LastChildFill = true };

        // Header: №, team, class · car, «на трассе P3 · Net P4 (P3–P5)», ★, ✕ (10 §3)
        var header = new DockPanel { LastChildFill = true };
        _clear = PanelUi.FlatButton(PanelUi.Text(K.TextFontSize, LabWorkspace.TextSecondary, text: "✕"), "Вернуться к нашей команде");
        _clear.ToolTip = "Вернуться к нашей команде";
        _clear.Click += (_, _) => _vm.ClearSelection();
        DockPanel.SetDock(_clear, Dock.Right);
        header.Children.Add(_clear);
        _starText = PanelUi.Text(K.TextFontSize, LabTheme.Gold, text: "☆");
        _star = PanelUi.FlatButton(_starText, "Watchlist");
        _star.ToolTip = "Добавить в watchlist или убрать";
        _star.Click += (_, _) => _vm.ToggleWatch();
        DockPanel.SetDock(_star, Dock.Right);
        header.Children.Add(_star);
        var names = new StackPanel();
        _title = PanelUi.Text(K.DataFontSize, LabTheme.Text, bold: true);
        _subtitle = PanelUi.Text(K.CaptionFontSize, LabWorkspace.TextSecondary);
        _positions = PanelUi.Number(K.SecondaryFontSize, LabTheme.Text);
        names.Children.Add(_title);
        names.Children.Add(_subtitle);
        names.Children.Add(_positions);
        header.Children.Add(names);
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);

        _pinned = PanelUi.Text(K.CaptionFontSize, LabWorkspace.SeriesA);
        PanelUi.Id(_pinned, "rc-s05-pinned", "Команда в момент курсора времени");
        DockPanel.SetDock(_pinned, Dock.Top);
        root.Children.Add(_pinned);

        var tabs = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(-6, 2, 0, 2) };
        for (int i = 0; i < TabTitles.Length; i++)
        {
            var tab = (TeamCardTab)i;
            var b = PanelUi.FlatButton(PanelUi.Text(K.LabelFontSize, bold: true, text: TabTitles[i].ToUpperInvariant()), TabTitles[i]);
            PanelUi.Id(b, "rc-s05-tab-" + i, TabTitles[i]);
            b.Click += (_, _) => _vm.SelectTab(tab);
            tabs.Children.Add(b);
            _tabs[i] = b;
        }
        DockPanel.SetDock(tabs, Dock.Top);
        root.Children.Add(tabs);

        _body = new PriorityPanel { Orientation = Orientation.Vertical };
        root.Children.Add(_body);

        // Overview parts, kept and re-filled
        _tileGrid = new UniformGrid { Columns = 4, Rows = 1, Margin = new Thickness(0, 2, -6, 4) };
        string[] tileNames = ["Стинт", "Визиты", "Стоянка ○", "Чист. темп"];
        for (int i = 0; i < 4; i++)
        {
            var stack = new StackPanel();
            var t = PanelUi.Caption(tileNames[i]);
            var v = PanelUi.Number(K.DataFontSize, LabTheme.Text, bold: true);
            var d = PanelUi.Text(K.CaptionFontSize, LabWorkspace.TextSecondary);
            stack.Children.Add(t);
            stack.Children.Add(v);
            stack.Children.Add(d);
            _tileGrid.Children.Add(PanelUi.Tile(stack));
            _tiles[i] = (v, d, t);
        }
        PriorityPanel.SetPriority(_tileGrid, 80);

        _visits = new StackPanel { Margin = new Thickness(0, 0, 0, 4) };
        _visits.Children.Add(PanelUi.Caption("Последние визиты"));
        _visitLines = new PriorityPanel { Orientation = Orientation.Vertical };
        _visits.Children.Add(_visitLines);
        PanelUi.Id(_visits, "rc-q4", "Q4 · последние визиты с отметками");
        PriorityPanel.SetPriority(_visits, 90);

        _coverage = PanelUi.Text(K.SecondaryFontSize, LabWorkspace.TextSecondary);
        PriorityPanel.SetPriority(_coverage, 30);
        _drivers = PanelUi.Text(K.SecondaryFontSize, LabWorkspace.TextSecondary);
        PriorityPanel.SetPriority(_drivers, 25);
        _note = PanelUi.Text(K.SecondaryFontSize, LabWorkspace.ManualText);
        PriorityPanel.SetPriority(_note, 20);

        Content = root;
        _vm.Changed += (_, _) => Render();
        if (shell != null)
        {
            shell.FrameApplied += (_, _) => _vm.ApplyFrame(shell.Frame);
            _vm.ApplyFrame(shell.Frame);
        }
        Render();
    }

    public TeamCardViewModel ViewModel => _vm;

    private void Render()
    {
        _title.Text = _vm.Title;
        _title.Foreground = _vm.IsOwn ? LabTheme.GoldText : LabTheme.Text;
        _subtitle.Text = _vm.Subtitle;
        _positions.Text = _vm.Positions;
        _pinned.Text = _vm.Pinned;
        _pinned.Visibility = _vm.Pinned.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        _starText.Text = _vm.IsWatched ? "★" : "☆";
        _star.Visibility = _vm.EntryId is null ? Visibility.Collapsed : Visibility.Visible;
        _clear.Visibility = _vm.CanClear ? Visibility.Visible : Visibility.Collapsed;
        for (int i = 0; i < _tabs.Length; i++)
            if (_tabs[i].Content is TextBlock t) t.Foreground = (int)_vm.Tab == i ? LabTheme.Text : LabWorkspace.TextSecondary;

        _body.Children.Clear();
        if (_vm.EntryId is null || _vm.Tiles.IsEmpty && _vm.Tab == TeamCardTab.Overview)
            return;
        if (_vm.Tab == TeamCardTab.Overview)
        {
            for (int i = 0; i < _tiles.Length && i < _vm.Tiles.Length; i++)
            {
                _tiles[i].Value.Text = _vm.Tiles[i].Value;
                _tiles[i].Detail.Text = _vm.Tiles[i].Detail;
            }
            Fill(_visitLines, _vm.Visits);
            _coverage.Text = _vm.Coverage;
            _drivers.Text = _vm.DriversLine;
            _note.Text = _vm.LastNote;
            _body.Children.Add(_tileGrid);
            _body.Children.Add(_visits);
            _body.Children.Add(_coverage);
            _body.Children.Add(_drivers);
            if (_vm.LastNote.Length > 0) _body.Children.Add(_note);
        }
        else
            Fill(_body, _vm.TabLines); // one line per child, so the lines that do not fit are dropped from the end
    }

    private static void Fill(PriorityPanel panel, IReadOnlyList<TeamLine> lines)
    {
        panel.Children.Clear();
        for (int i = 0; i < lines.Count && i < 60; i++)
        {
            var l = lines[i];
            var t = PanelUi.Text(K.SecondaryFontSize, l.Muted ? LabTheme.Muted : l.Marked ? LabWorkspace.ManualText : LabTheme.Text, text: l.Text);
            t.ToolTip = l.Text;
            PriorityPanel.SetPriority(t, 1000 - i);
            panel.Children.Add(t);
        }
    }
}
