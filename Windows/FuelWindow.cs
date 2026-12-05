using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using ApexHUD.Core.Settings;
using ApexHUD.Core.Telemetry;
using ApexHUD.Core.Theme;

namespace ApexHUD.Windows;

/// <summary>
/// Fuel strategy (Lab design): header bar (FUEL · mode · pit stops · status), three big numbers
/// (remaining / laps on fuel / laps to finish), tank meter, and an AVG / MAX / LAST strategy table
/// (burn per lap, laps on fuel, fuel to add incl. safety margin in laps) with the active mode highlighted.
/// Footer: estimated refuel time and the per-lap burn needed to finish without stopping.
/// </summary>
public sealed class FuelWindow : OverlayWindowBase
{
    private readonly Border _card;
    private readonly StackPanel _root;
    private readonly Grid _header;
    private readonly TextBlock _title, _modeText, _stopsText;
    private readonly Border _statusTag;
    private readonly TextBlock _statusText;

    private readonly TextBlock _remainCap, _remainVal, _lapsCap, _lapsVal, _finishCap, _finishVal;
    private readonly Grid _tankHost;
    private readonly Border _tankFill;
    private readonly TextBlock _tankCap, _tankVal, _roomCap, _roomVal;

    private readonly StackPanel _tableHost;
    private readonly TableRow _avgRow, _maxRow, _lastRow;
    private readonly TextBlock[] _tableCaps;

    private readonly Grid _footer;
    private readonly TextBlock _fillText, _saveText;

    private sealed class TableRow
    {
        public Border Container = null!;
        public Border Marker = null!;
        public TextBlock Mode = null!;
        public TextBlock Burn = null!;
        public TextBlock Laps = null!;
        public TextBlock Add = null!;
    }

    public FuelWindow(AppSettings settings) : base("Fuel", settings)
    {
        _card = new Border { Width = 300, BorderThickness = new Thickness(1), SnapsToDevicePixels = true, ClipToBounds = true };
        _root = new StackPanel();

        // Header bar
        _header = new Grid { Margin = new Thickness(10, 4, 10, 4) };
        _header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _title = new TextBlock { Text = "FUEL", Foreground = LabTheme.Text, FontWeight = FontWeights.Bold, VerticalAlignment = VerticalAlignment.Center };
        _modeText = new TextBlock { Foreground = LabTheme.Muted, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
        var hl = new StackPanel { Orientation = Orientation.Horizontal };
        hl.Children.Add(_title);
        hl.Children.Add(_modeText);
        _header.Children.Add(hl);

        var hr = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        _stopsText = new TextBlock { FontWeight = FontWeights.Bold, VerticalAlignment = VerticalAlignment.Center };
        hr.Children.Add(_stopsText);
        (_statusTag, _statusText) = LabTheme.MakeStatusTag();
        _statusTag.Margin = new Thickness(8, 0, 0, 0);
        hr.Children.Add(_statusTag);
        Grid.SetColumn(hr, 2);
        _header.Children.Add(hr);
        _root.Children.Add(_header);

        // Big numbers
        var big = new Grid { Margin = new Thickness(10, 6, 10, 4) };
        for (int i = 0; i < 3; i++) big.ColumnDefinitions.Add(new ColumnDefinition());
        (_remainCap, _remainVal) = AddBig(big, 0, "REMAINING", HorizontalAlignment.Left);
        (_lapsCap, _lapsVal) = AddBig(big, 1, "LAPS ON FUEL", HorizontalAlignment.Center);
        (_finishCap, _finishVal) = AddBig(big, 2, "TO FINISH", HorizontalAlignment.Right);
        _root.Children.Add(big);

        // Tank meter
        _tankHost = new Grid { Height = 5, Margin = new Thickness(10, 2, 10, 4), Background = LabTheme.Brush("#33FFFFFF") };
        _tankFill = new Border { HorizontalAlignment = HorizontalAlignment.Left, Width = 0, Background = LabTheme.Text };
        _tankHost.Children.Add(_tankFill);
        _root.Children.Add(_tankHost);

        // Tank capacity (incl. BoP restriction) + how much fits in right now
        var tankInfo = new Grid { Margin = new Thickness(10, 0, 10, 7) };
        tankInfo.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        tankInfo.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var tl = new StackPanel { Orientation = Orientation.Horizontal };
        _tankCap = LabTheme.MakeCaption("TANK");
        _tankVal = new TextBlock { Foreground = LabTheme.Text, FontWeight = FontWeights.Bold, VerticalAlignment = VerticalAlignment.Center };
        tl.Children.Add(_tankCap);
        tl.Children.Add(_tankVal);
        tankInfo.Children.Add(tl);
        var tr = new StackPanel { Orientation = Orientation.Horizontal };
        _roomCap = LabTheme.MakeCaption("CAN ADD");
        _roomVal = new TextBlock { Foreground = LabTheme.Text, FontWeight = FontWeights.Bold, VerticalAlignment = VerticalAlignment.Center };
        tr.Children.Add(_roomCap);
        tr.Children.Add(_roomVal);
        Grid.SetColumn(tr, 1);
        tankInfo.Children.Add(tr);
        _root.Children.Add(tankInfo);

        // Strategy table
        _tableHost = new StackPanel();
        Grid.SetIsSharedSizeScope(_tableHost, true);
        var capsGrid = MakeTableGrid();
        capsGrid.Margin = new Thickness(0, 0, 0, 2);
        _tableCaps = new[]
        {
            AddCell(capsGrid, 2, "BURN / LAP", true),
            AddCell(capsGrid, 3, "LAPS", true),
            AddCell(capsGrid, 4, "ADD", true)
        };
        _tableHost.Children.Add(capsGrid);
        _avgRow = MakeTableRow("AVG");
        _maxRow = MakeTableRow("MAX");
        _lastRow = MakeTableRow("LAST");
        _tableHost.Children.Add(_avgRow.Container);
        _tableHost.Children.Add(_maxRow.Container);
        _tableHost.Children.Add(_lastRow.Container);
        _root.Children.Add(_tableHost);

        // Footer bar
        _footer = new Grid { Margin = new Thickness(10, 4, 10, 5) };
        _footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _fillText = new TextBlock { Foreground = LabTheme.Muted, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        _saveText = new TextBlock { Foreground = LabTheme.Muted, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) };
        _footer.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _footer.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetRow(_saveText, 1);
        Grid.SetColumnSpan(_saveText, 2);
        _footer.Children.Add(_fillText);
        _footer.Children.Add(_saveText);
        _root.Children.Add(_footer);

        _card.Child = _root;
        AttachOverlayRoot(_card, "Fuel");
    }

    private static (TextBlock Cap, TextBlock Val) AddBig(Grid g, int col, string caption, HorizontalAlignment align)
    {
        var sp = new StackPanel { HorizontalAlignment = align };
        var cap = new TextBlock { Text = caption, Foreground = LabTheme.Muted, FontWeight = FontWeights.SemiBold, HorizontalAlignment = align };
        var val = new TextBlock { Text = "--", Foreground = LabTheme.Text, FontWeight = FontWeights.Bold, HorizontalAlignment = align };
        sp.Children.Add(cap);
        sp.Children.Add(val);
        Grid.SetColumn(sp, col);
        g.Children.Add(sp);
        return (cap, val);
    }

    private static Grid MakeTableGrid()
    {
        var g = new Grid();
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3) });                       // marker
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto, SharedSizeGroup = "FMode" });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        return g;
    }

    private static TextBlock AddCell(Grid g, int col, string text, bool caption)
    {
        var tb = new TextBlock
        {
            Text = text,
            Foreground = caption ? LabTheme.Muted : LabTheme.Text,
            FontWeight = caption ? FontWeights.SemiBold : FontWeights.Bold,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, col == 4 ? 10 : 0, 0)
        };
        Grid.SetColumn(tb, col);
        g.Children.Add(tb);
        return tb;
    }

    private static TableRow MakeTableRow(string mode)
    {
        var g = MakeTableGrid();
        g.Height = 24;
        var r = new TableRow { Marker = new Border() };
        g.Children.Add(r.Marker);
        r.Mode = new TextBlock { Text = mode, FontWeight = FontWeights.Bold, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(7, 0, 8, 0) };
        Grid.SetColumn(r.Mode, 1);
        g.Children.Add(r.Mode);
        r.Burn = AddCell(g, 2, "--", false);
        r.Laps = AddCell(g, 3, "--", false);
        r.Add = AddCell(g, 4, "--", false);
        r.Container = new Border { Child = g, Margin = new Thickness(0, 0, 0, 2) };
        return r;
    }

    protected override void OnAppearanceUpdated()
    {
        if (_card == null) return;
        var ui = GetUiFont();
        var num = GetMonoFont();

        _card.Background = MakeBackdropBrush();
        _card.BorderBrush = MakeBorderBrush();
        _card.CornerRadius = GetCardRadius();
        _tableHost.Background = MakeRowGapBrush();

        _title.FontFamily = ui; _title.FontSize = FontSz(13);
        _modeText.FontFamily = ui; _modeText.FontSize = FontSz(10.5);
        _stopsText.FontFamily = ui; _stopsText.FontSize = FontSz(11.5);
        _statusText.FontFamily = ui; _statusText.FontSize = FontSz(10);

        foreach (var c in new[] { _remainCap, _lapsCap, _finishCap })
        {
            c.FontFamily = ui;
            c.FontSize = FontSz(9.5);
        }
        foreach (var v in new[] { _remainVal, _lapsVal, _finishVal })
        {
            v.FontFamily = num;
            v.FontSize = FontSz(22);
        }
        foreach (var c in _tableCaps)
        {
            c.FontFamily = ui;
            c.FontSize = FontSz(9.5);
        }

        var rowA = MakeRowBrush(false);
        foreach (var r in new[] { _avgRow, _maxRow, _lastRow })
        {
            r.Container.Tag = rowA;
            ((Grid)r.Container.Child).Height = Math.Round(24 * Math.Max(1.0, Settings.HudFontScale * 0.95));
            r.Mode.FontFamily = ui; r.Mode.FontSize = FontSz(11.5);
            foreach (var t in new[] { r.Burn, r.Laps, r.Add })
            {
                t.FontFamily = num;
                t.FontSize = FontSz(13);
            }
        }

        _fillText.FontFamily = ui; _fillText.FontSize = FontSz(10.5);
        _tankCap.FontFamily = ui; _tankCap.FontSize = FontSz(10);
        _roomCap.FontFamily = ui; _roomCap.FontSize = FontSz(10);
        _tankVal.FontFamily = num; _tankVal.FontSize = FontSz(12);
        _roomVal.FontFamily = num; _roomVal.FontSize = FontSz(12);
        _saveText.FontFamily = ui; _saveText.FontSize = FontSz(10.5);
    }

    public void UpdateData(TelemetrySnapshot snap)
    {
        var f = snap.Fuel;
        bool imp = Settings.UseImperialUnits;
        float mult = imp ? 0.264172f : 1f;
        string unit = imp ? "gal" : "L";
        string mode = string.IsNullOrWhiteSpace(Settings.FuelCalcMode) ? "Avg" : Settings.FuelCalcMode;
        double margin = Settings.FuelSafetyMarginLaps;
        // Fuel is the player car only; while spectating there is no car of ours to show
        bool hasData = snap.IsConnected && snap.State is not (ConnectionState.Spectating or ConnectionState.Replay);

        // Confidence is part of the header so a 1-lap guess never looks like a solid number
        string conf = f.Confidence switch
        {
            FuelConfidence.Good => $"{f.CleanLaps} LAPS",
            FuelConfidence.Low => $"{f.CleanLaps} LAP{(f.CleanLaps > 1 ? "S" : "")} · LOW CONF",
            FuelConfidence.Estimate => "ESTIMATE",
            _ => "NO DATA"
        };
        _modeText.Text = $"{mode.ToUpperInvariant()} · +{margin:0.0} LAP · {conf}";
        if (!hasData || !f.HasBurnEstimate || f.RaceLapsRemaining <= 0.05f)
        {
            _stopsText.Text = "--";
            _stopsText.Foreground = LabTheme.Muted;
        }
        else if (f.PitStopsRemaining < 0)
        {
            _stopsText.Text = f.PitRequired ? "STOP NEEDED" : "NO STOP";
            _stopsText.Foreground = f.PitRequired ? LabTheme.Gold : LabTheme.Green;
        }
        else
        {
            _stopsText.Text = f.PitStopsRemaining == 0 ? "NO STOP" : $"{f.PitStopsRemaining} STOP{(f.PitStopsRemaining > 1 ? "S" : "")}";
            _stopsText.Foreground = f.PitStopsRemaining == 0 ? LabTheme.Green : LabTheme.Gold;
        }

        string approx = f.Confidence >= FuelConfidence.Good ? "" : "~";
        _remainVal.Text = hasData ? $"{f.FuelLevelLiters * mult:0.0} {unit}" : "--";
        _lapsVal.Text = hasData && f.HasBurnEstimate && f.EstLapsOnFuel > 0f ? $"{approx}{f.EstLapsOnFuel:0.0}" : "--";
        _finishVal.Text = hasData && f.RaceLapsRemaining > 0.05f
            ? $"{(f.RaceLapsRemainingIsEstimate ? "~" : "")}{f.RaceLapsRemaining:0.0}" : "--";

        double barW = _tankHost.ActualWidth > 10 ? _tankHost.ActualWidth : 278;
        _tankFill.Width = hasData ? Math.Clamp(f.FuelPct, 0f, 1f) * barW : 0;

        // FuelMaxLiters already includes the series / BoP tank restriction (DriverCarMaxFuelPct)
        float room = Math.Max(0f, f.FuelMaxLiters - f.FuelLevelLiters);
        _tankVal.Text = f.HasTankCapacity && hasData ? $"{f.FuelMaxLiters * mult:0.0} {unit}" : "--";
        _roomVal.Text = f.HasTankCapacity && hasData ? $"{room * mult:0.0} {unit}" : "--";

        if (hasData && f.IsLowFuel)
        {
            _tankFill.Background = LabTheme.Red;
            _lapsVal.Foreground = LabTheme.Red;
            SetTag("LOW", LabTheme.Red);
        }
        else if (hasData && f.IsPitWindowOpen)
        {
            _tankFill.Background = LabTheme.Gold;
            _lapsVal.Foreground = LabTheme.Gold;
            SetTag("BOX", LabTheme.Gold);
        }
        else
        {
            _tankFill.Background = LabTheme.Text;
            _lapsVal.Foreground = f.Confidence >= FuelConfidence.Low ? LabTheme.Text : LabTheme.Muted;
            _statusTag.Visibility = Visibility.Collapsed;
        }

        UpdateRow(_avgRow, hasData ? f.AvgLapBurn : 0f, mode.Equals("Avg", StringComparison.OrdinalIgnoreCase), f, mult, margin);
        UpdateRow(_maxRow, hasData ? f.MaxLapBurn : 0f, mode.Equals("Max", StringComparison.OrdinalIgnoreCase), f, mult, margin);
        UpdateRow(_lastRow, hasData ? f.LastLapBurn : 0f, mode.Equals("Last", StringComparison.OrdinalIgnoreCase), f, mult, margin);

        _fillText.Text = hasData && f.EstRefuelSeconds > 0.1f ? $"PIT FILL ~{f.EstRefuelSeconds:0}s" : "PIT FILL --";
        if (hasData && f.SaveNeededPerLap > 0.005f && f.HasReliableBurn && f.RaceLapsRemaining > 0.1f)
        {
            // Saving is only realistic up to ~10 % of the normal burn
            bool feasible = f.BurnUsed > 0f && f.SaveNeededPerLap <= f.BurnUsed * 0.10f;
            _saveText.Text = feasible
                ? $"NO-STOP: SAVE {f.SaveNeededPerLap * mult:0.00} {unit}/LAP → {f.TargetBurnPerLap * mult:0.00}"
                : $"NO-STOP NEEDS {f.TargetBurnPerLap * mult:0.00} {unit}/LAP · NOT REALISTIC";
            _saveText.Foreground = feasible ? LabTheme.Gold : LabTheme.Muted;
        }
        else _saveText.Text = "";
        _saveText.Visibility = _saveText.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SetTag(string text, Brush brush)
    {
        _statusTag.BorderBrush = brush;
        _statusText.Foreground = brush;
        _statusText.Text = text;
        _statusTag.Visibility = Visibility.Visible;
    }

    private static void UpdateRow(TableRow r, float burn, bool active, FuelTelemetry f, float mult, double marginLaps)
    {
        r.Container.Background = active ? LabTheme.PlayerRow : (Brush)r.Container.Tag;
        r.Marker.Background = active ? LabTheme.Gold : Brushes.Transparent;
        r.Mode.Foreground = active ? LabTheme.GoldText : LabTheme.Muted;

        if (burn <= 0.05f)
        {
            r.Burn.Text = "--";
            r.Laps.Text = "--";
            r.Add.Text = "--";
            r.Add.Foreground = LabTheme.Muted;
            return;
        }

        r.Burn.Text = $"{burn * mult:0.00}";
        r.Laps.Text = $"{f.FuelLevelLiters / burn:0.0}";

        if (f.RaceLapsRemaining <= 0.05f)
        {
            r.Add.Text = "--";
            r.Add.Foreground = LabTheme.Muted;
            return;
        }

        float add = (float)Math.Max(0.0, (f.RaceLapsRemaining + marginLaps) * burn - f.FuelLevelLiters);
        if (add <= 0.1f)
        {
            r.Add.Text = "OK";
            r.Add.Foreground = LabTheme.Green;
        }
        else
        {
            r.Add.Text = $"+{add * mult:0.0}";
            // Red = more than fits in the tank right now (needs an extra stop)
            bool fits = !f.HasTankCapacity || add <= Math.Max(0f, f.FuelMaxLiters - f.FuelLevelLiters) + 0.05f;
            r.Add.Foreground = !fits ? LabTheme.Red : active ? LabTheme.Gold : LabTheme.Text;
        }
    }
}
