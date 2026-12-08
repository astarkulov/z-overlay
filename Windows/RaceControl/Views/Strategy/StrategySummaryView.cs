using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.Theme;
using ApexHUD.Windows.RaceControl.Controls.Charts;
using ApexHUD.Windows.RaceControl.Shell;
using K = ApexHUD.Core.Theme.LabWorkspace.SizeKeys;

namespace ApexHUD.Windows.RaceControl.Views.Strategy;

/// <summary>
/// S-03 Strategy, base (10 §3): the answers Q1, Q2, Q3, Q6 and Q8 of the Strategist (10 §2.2) with the AutomationIds
/// <c>rc-q1</c>, <c>rc-q2</c>, <c>rc-q3</c>, <c>rc-q6</c>, <c>rc-q8</c> (UX-01). Fixed elements, texts replaced in
/// place: no scroll viewer, nothing is created per frame. Built to fit its Strategist slot at 1920 × 1080 in every
/// density without scrolling (10 §2.2, §12); its slot is never collapsible (10 §12).
/// </summary>
public sealed class StrategySummaryView : UserControl
{
    private readonly StrategySummaryViewModel _vm;
    private readonly TextBlock _header;
    private readonly TextBlock _leaderTeam, _leaderNet, _leaderWhy;
    private readonly TextBlock[,] _cells = new TextBlock[StrategySummaryViewModel.NetTableRows, 6];
    private readonly Border[] _rowBacks = new Border[StrategySummaryViewModel.NetTableRows];
    private readonly (TextBlock Value, TextBlock Detail)[] _tiles = new (TextBlock, TextBlock)[3];
    private readonly (TextBlock Time, TextBlock Text, TextBlock Shift)[] _changes = new (TextBlock, TextBlock, TextBlock)[StrategySummaryViewModel.MaxChanges];
    private readonly TextBlock _noChanges;

    public StrategySummaryView(ShellViewModel? shell, ChartSelection selection)
        : this(shell, new StrategySummaryViewModel(selection))
    {
    }

    public StrategySummaryView(ShellViewModel? shell, StrategySummaryViewModel viewModel)
    {
        _vm = viewModel;
        PanelUi.Id(this, "rc-section-s03", "Стратегия");
        var root = new PriorityPanel { Orientation = Orientation.Vertical, Margin = new Thickness(10, 4, 10, 4) };

        // Header: «пересчёт 3 с назад · событие «пит #63»» (10 §3)
        _header = PanelUi.Text(K.CaptionFontSize, LabWorkspace.TextSecondary);
        _header.TextAlignment = TextAlignment.Right; // fills the panel width, right-aligned (UI-10M)
        PanelUi.Id(_header, "rc-s03-recalc", "Пересчёт стратегии");
        Put(root, _header, 10);

        // Q1: «Лидер с учётом питов · оценка»
        var leader = new StackPanel();
        leader.Children.Add(PanelUi.Caption("Лидер с учётом питов · оценка"));
        var line = new DockPanel { LastChildFill = true };
        _leaderNet = PanelUi.Number(K.DataFontSize, LabTheme.Gold, bold: true);
        _leaderNet.Margin = new Thickness(8, 0, 0, 0);
        DockPanel.SetDock(_leaderNet, Dock.Right);
        line.Children.Add(_leaderNet);
        _leaderTeam = PanelUi.Text(K.DataFontSize, LabTheme.Text, bold: true);
        line.Children.Add(_leaderTeam);
        leader.Children.Add(line);
        _leaderWhy = PanelUi.Text(K.CaptionFontSize, LabWorkspace.TextSecondary);
        leader.Children.Add(_leaderWhy);
        var leaderBox = new Border { Child = leader, Margin = new Thickness(0, 2, 0, 4) };
        PanelUi.Id(leaderBox, "rc-q1", "Q1 · лидер с учётом питов");
        Put(root, leaderBox, 90);

        // Q1/Q3: Net table with «Окно ≈»
        // Column widths are the Compact widths scaled with the cell font of the density (UI-10M, 10 §12): a number never
        // overlaps the next column and is never cut; only the team name (star column) trims, with a tooltip
        var table = new Grid { Margin = new Thickness(0, 0, 0, 4) };
        double[] widths = [88, -1, 46, 66, 84, 70];
        foreach (double _ in widths) table.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        string[] heads = ["NET ≈", "Команда", "Трасса", "Ост. пит ≈", "Окно ≈ (кр)", "Отрыв net ≈"];
        table.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        for (int c = 0; c < heads.Length; c++)
        {
            var h = PanelUi.Text(K.CaptionFontSize, LabWorkspace.TextSecondary, bold: true, text: heads[c]);
            if (c != 1) h.TextAlignment = TextAlignment.Right;
            h.Margin = new Thickness(c == 1 ? 8 : 0, 0, c == widths.Length - 1 ? 4 : 0, 0);
            Grid.SetColumn(h, c);
            table.Children.Add(h);
        }
        for (int r = 0; r < StrategySummaryViewModel.NetTableRows; r++)
        {
            table.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var back = new Border { Visibility = Visibility.Collapsed };
            Grid.SetRow(back, r + 1);
            Grid.SetColumnSpan(back, widths.Length);
            table.Children.Add(back);
            _rowBacks[r] = back;
            for (int c = 0; c < widths.Length; c++)
            {
                var t = c == 1 ? PanelUi.Text(K.SecondaryFontSize) : PanelUi.Number(K.SecondaryFontSize);
                // The cell fills its column and aligns the text right: its box is the room of the column (UI-10M)
                if (c != 1) t.TextAlignment = TextAlignment.Right;
                t.Margin = new Thickness(c == 1 ? 8 : 0, 1, c == widths.Length - 1 ? 4 : 0, 1);
                Grid.SetRow(t, r + 1);
                Grid.SetColumn(t, c);
                table.Children.Add(t);
                _cells[r, c] = t;
            }
        }
        for (int c = 0; c < widths.Length; c++)
            if (widths[c] > 0) PanelUi.ScaleWidth(table.ColumnDefinitions[c], _cells[0, c], widths[c], CompactCellFontSize);
        PanelUi.Id(table, "rc-q3", "Q1 и Q3 · таблица Net с окнами питов");
        Put(root, table, 80);

        // Q2 / next pit / Q6: tiles of our plan
        var tiles = new UniformGrid { Columns = 3, Rows = 1, Margin = new Thickness(0, 0, -6, 4) };
        string[] ids = ["rc-q2", "rc-s03-next-pit", "rc-q6"];
        string[] names = ["Q2 · наши остановки", "Следующий пит", "Q6 · топливо"];
        for (int i = 0; i < 3; i++)
        {
            var stack = new StackPanel();
            var title = PanelUi.Caption(i == 0 ? "Наши остановки" : i == 1 ? "Следующий пит" : "Топливо");
            stack.Children.Add(title);
            var value = PanelUi.Number(K.DataFontSize, LabTheme.Text, bold: true);
            var detail = PanelUi.Text(K.CaptionFontSize, LabWorkspace.TextSecondary);
            // «до финиша · по измеренному расходу» fits the tile of every density (UI-10M); SemiCondensed as 09 §4.1
            detail.FontStretch = FontStretches.SemiCondensed;
            stack.Children.Add(value);
            stack.Children.Add(detail);
            var tile = PanelUi.Tile(stack);
            PanelUi.Id(tile, ids[i], names[i]);
            tiles.Children.Add(tile);
            _tiles[i] = (value, detail);
        }
        Put(root, tiles, 85);

        // Q8: «Почему изменилось»
        var why = new StackPanel();
        why.Children.Add(PanelUi.Caption("Почему изменилось"));
        var list = new Grid();
        list.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(64) });
        list.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        list.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(58) });
        for (int i = 0; i < StrategySummaryViewModel.MaxChanges; i++)
        {
            list.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var time = PanelUi.Number(K.CaptionFontSize, LabWorkspace.TextSecondary);
            var text = PanelUi.Text(K.SecondaryFontSize);
            text.Margin = new Thickness(4, 0, 4, 0);
            var shift = PanelUi.Number(K.SecondaryFontSize, bold: true);
            shift.TextAlignment = TextAlignment.Right;
            Grid.SetRow(time, i); Grid.SetRow(text, i); Grid.SetRow(shift, i);
            Grid.SetColumn(text, 1); Grid.SetColumn(shift, 2);
            list.Children.Add(time); list.Children.Add(text); list.Children.Add(shift);
            _changes[i] = (time, text, shift);
        }
        PanelUi.ScaleWidth(list.ColumnDefinitions[0], _changes[0].Time, 64, CompactCaptionFontSize);
        PanelUi.ScaleWidth(list.ColumnDefinitions[2], _changes[0].Shift, 58, CompactCellFontSize);
        _noChanges = PanelUi.Text(K.SecondaryFontSize, LabTheme.Muted, text: "изменений ещё не было");
        Grid.SetColumnSpan(_noChanges, 3);
        list.Children.Add(_noChanges);
        why.Children.Add(list);
        var whyBox = new Border { Child = why };
        PanelUi.Id(whyBox, "rc-q8", "Q8 · почему изменилось");
        Put(root, whyBox, 70);

        Content = root;
        _vm.Changed += (_, _) => Render();
        if (shell != null)
        {
            shell.FrameApplied += (_, _) => _vm.ApplyFrame(shell.Frame);
            _vm.ApplyFrame(shell.Frame);
        }
        Render();
    }

    /// <summary>The Compact sizes of the cell and caption fonts (10 §12) the fixed column widths were drawn for.</summary>
    private const double CompactCellFontSize = 11.5, CompactCaptionFontSize = 10;

    public StrategySummaryViewModel ViewModel => _vm;

    private static void Put(PriorityPanel root, UIElement child, int priority)
    {
        PriorityPanel.SetPriority(child, priority);
        root.Children.Add(child);
    }

    private void Render()
    {
        _header.Text = _vm.HeaderText;
        _header.Foreground = _vm.IsStale ? LabWorkspace.Warning : LabWorkspace.TextSecondary;
        _leaderTeam.Text = _vm.LeaderTeam;
        _leaderNet.Text = _vm.LeaderNet;
        _leaderWhy.Text = _vm.LeaderExplanation;
        _leaderWhy.ToolTip = _vm.LeaderExplanation;

        var rows = _vm.NetRows;
        for (int r = 0; r < StrategySummaryViewModel.NetTableRows; r++)
        {
            bool has = r < rows.Length;
            var row = has ? rows[r] : null;
            string[] texts = row == null
                ? (r == 0 ? [StrategyText.Dash, "нет чистых позиций", "", "", "", ""] : ["", "", "", "", "", ""])
                : [row.Net, row.Team, row.Track, row.Stops, row.Window, row.Gap];
            bool own = row != null && (row.Role & NetRowRole.Own) != 0;
            bool selected = row != null && (row.Role & NetRowRole.Selected) != 0;
            bool leader = row != null && (row.Role & NetRowRole.Leader) != 0;
            for (int c = 0; c < 6; c++)
            {
                var t = _cells[r, c];
                t.Text = texts[c];
                if (c == 1) t.ToolTip = string.IsNullOrEmpty(texts[c]) ? null : texts[c];
                t.Foreground = own ? LabTheme.GoldText : row == null ? LabTheme.Muted : LabTheme.Text;
                t.FontWeight = leader || own ? FontWeights.SemiBold : FontWeights.Normal;
            }
            var back = _rowBacks[r];
            back.Visibility = own || selected ? Visibility.Visible : Visibility.Collapsed;
            back.Background = own ? LabWorkspace.OwnRow : LabWorkspace.Selected;
            back.BorderBrush = selected ? LabWorkspace.SelectedEdge : Brushes.Transparent;
            back.BorderThickness = new Thickness(selected ? LabWorkspace.SelectedEdgeWidth : 0, 0, 0, 0);
        }

        SetTile(0, _vm.Stops);
        SetTile(1, _vm.NextPit);
        SetTile(2, _vm.Fuel);

        var changes = _vm.Changes;
        _noChanges.Visibility = changes.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        for (int i = 0; i < StrategySummaryViewModel.MaxChanges; i++)
        {
            var (time, text, shift) = _changes[i];
            bool has = i < changes.Count;
            time.Text = has ? changes[i].Time : "";
            text.Text = has ? changes[i].Text : "";
            text.ToolTip = has ? changes[i].Text : null;
            shift.Text = has ? changes[i].Shift : "";
            shift.Foreground = !has ? LabTheme.Muted : changes[i].Sign > 0 ? LabTheme.Green : changes[i].Sign < 0 ? LabTheme.Red : LabWorkspace.TextSecondary;
        }
    }

    private void SetTile(int index, PlanTile tile)
    {
        var (value, detail) = _tiles[index];
        value.Text = tile.Value;
        value.Foreground = tile.Tone switch
        {
            PlanTone.Good => LabTheme.Green,
            PlanTone.Action => LabWorkspace.Warning,
            PlanTone.Unknown => LabTheme.Muted,
            _ => LabTheme.Text,
        };
        detail.Text = tile.Detail;
        detail.ToolTip = tile.Detail;
    }
}
