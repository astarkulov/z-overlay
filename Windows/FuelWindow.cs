using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using ApexHUD.Core.Settings;
using ApexHUD.Core.Telemetry;
using ApexHUD.Core.Theme;

namespace ApexHUD.Windows;

/// <summary>
/// Fuel strategy (Lab design).
/// Race: remaining / laps on fuel / laps to the finish (a prediction shows its range and what it is based on),
/// the allowed tank, a burn table (AVG / MAX / LAST / NOW → laps on fuel, fuel to add with the safety margin) and
/// a footer with the MIN / REC / SAFE add, the fill time (only from a measured or configured refuel rate — never an
/// assumed constant) and the saving needed to skip a stop.
/// Practice / qualifying: never "fuel to the end of the session"; time on fuel and a planner for the event's race.
/// </summary>
public sealed class FuelWindow : OverlayWindowBase
{
    private sealed class BigValue
    {
        public TextBlock Caption = null!;
        public TextBlock Value = null!;
        public Run Num = null!;
        public Run Unit = null!;
        public TextBlock Sub = null!;
    }

    private sealed class TableRow
    {
        public Border Container = null!;
        public Border Marker = null!;
        public TextBlock Mode = null!;
        public TextBlock Burn = null!;
        public TextBlock Laps = null!;
        public TextBlock Add = null!;
    }

    private readonly Border _card;
    private readonly StackPanel _root;
    private readonly TextBlock _title, _modeText, _stopsText;
    private readonly Border _statusTag;
    private readonly TextBlock _statusText;

    private readonly BigValue _remain, _laps, _finish;
    private readonly Grid _tankHost;
    private readonly Border _tankFill;
    private readonly TextBlock _tankCap, _tankVal, _roomCap, _roomVal;

    private readonly StackPanel _tableHost;
    private readonly TextBlock _burnCap, _lapsCap, _addCap;
    private readonly TableRow _avgRow, _maxRow, _lastRow, _nowRow;

    private readonly TextBlock _addText, _fillText, _saveText;

    public FuelWindow(AppSettings settings) : base("Fuel", settings)
    {
        _card = new Border { Width = 300, BorderThickness = new Thickness(1), SnapsToDevicePixels = true, ClipToBounds = true };
        _root = new StackPanel();

        // Header bar: FUEL · calc mode · what the burn is based on (trimmed, never overlapping) | stops · status tag
        var header = new Grid { Margin = new Thickness(10, 4, 10, 4) };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _title = new TextBlock { Text = "FUEL", Foreground = LabTheme.Text, FontWeight = FontWeights.Bold, VerticalAlignment = VerticalAlignment.Center };
        header.Children.Add(_title);
        _modeText = new TextBlock
        {
            Foreground = LabTheme.Muted, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 6, 0), TextTrimming = TextTrimming.CharacterEllipsis
        };
        Grid.SetColumn(_modeText, 1);
        header.Children.Add(_modeText);
        var hr = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        _stopsText = new TextBlock { FontWeight = FontWeights.Bold, VerticalAlignment = VerticalAlignment.Center };
        hr.Children.Add(_stopsText);
        (_statusTag, _statusText) = LabTheme.MakeStatusTag();
        _statusTag.Margin = new Thickness(8, 0, 0, 0);
        hr.Children.Add(_statusTag);
        Grid.SetColumn(hr, 2);
        header.Children.Add(hr);
        _root.Children.Add(header);

        // Big numbers
        var big = new Grid { Margin = new Thickness(10, 6, 10, 4) };
        for (int i = 0; i < 3; i++) big.ColumnDefinitions.Add(new ColumnDefinition());
        _remain = AddBig(big, 0, "REMAINING", HorizontalAlignment.Left);
        _laps = AddBig(big, 1, "LAPS ON FUEL", HorizontalAlignment.Center);
        _finish = AddBig(big, 2, "TO FINISH", HorizontalAlignment.Right);
        _root.Children.Add(big);

        // Tank meter
        _tankHost = new Grid { Height = 5, Margin = new Thickness(10, 2, 10, 4), Background = LabTheme.Brush("#33FFFFFF") };
        _tankFill = new Border { HorizontalAlignment = HorizontalAlignment.Left, Width = 0, Background = LabTheme.Text };
        _tankHost.Children.Add(_tankFill);
        _root.Children.Add(_tankHost);

        // Allowed tank (series restriction applied; the physical size next to it when restricted) + room right now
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

        // Burn table
        _tableHost = new StackPanel();
        Grid.SetIsSharedSizeScope(_tableHost, true);
        var capsGrid = MakeTableGrid();
        capsGrid.Margin = new Thickness(0, 0, 0, 2);
        _burnCap = AddCell(capsGrid, 2, "BURN / LAP", true);
        _lapsCap = AddCell(capsGrid, 3, "LAPS", true);
        _addCap = AddCell(capsGrid, 4, "ADD", true);
        _tableHost.Children.Add(capsGrid);
        _avgRow = MakeTableRow("AVG");
        _maxRow = MakeTableRow("MAX");
        _lastRow = MakeTableRow("LAST");
        _nowRow = MakeTableRow("NOW");
        foreach (var r in new[] { _avgRow, _maxRow, _lastRow, _nowRow }) _tableHost.Children.Add(r.Container);
        _root.Children.Add(_tableHost);

        // Footer: add summary / race plan, refuel, saving
        var footer = new StackPanel { Margin = new Thickness(10, 4, 10, 5) };
        _addText = MakeFooterLine();
        _fillText = MakeFooterLine();
        _saveText = MakeFooterLine();
        footer.Children.Add(_addText);
        footer.Children.Add(_fillText);
        footer.Children.Add(_saveText);
        _root.Children.Add(footer);

        _card.Child = _root;
        AttachOverlayRoot(_card, "Fuel");
    }

    private static TextBlock MakeFooterLine()
        => new()
        {
            Foreground = LabTheme.Muted, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 1, 0, 1)
        };

    private static BigValue AddBig(Grid g, int col, string caption, HorizontalAlignment align)
    {
        var sp = new StackPanel { HorizontalAlignment = align };
        var b = new BigValue
        {
            Caption = new TextBlock { Text = caption, Foreground = LabTheme.Muted, FontWeight = FontWeights.SemiBold, HorizontalAlignment = align },
            Value = new TextBlock { Foreground = LabTheme.Text, FontWeight = FontWeights.Bold, HorizontalAlignment = align },
            Num = new Run("--"),
            Unit = new Run("") { Foreground = LabTheme.Muted },
            Sub = new TextBlock { Foreground = LabTheme.Muted, FontWeight = FontWeights.SemiBold, HorizontalAlignment = align }
        };
        b.Value.Inlines.Add(b.Num);
        b.Value.Inlines.Add(b.Unit);
        sp.Children.Add(b.Caption);
        sp.Children.Add(b.Value);
        sp.Children.Add(b.Sub);
        Grid.SetColumn(sp, col);
        g.Children.Add(sp);
        return b;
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

        foreach (var b in new[] { _remain, _laps, _finish })
        {
            b.Caption.FontFamily = ui; b.Caption.FontSize = FontSz(9.5);
            b.Value.FontFamily = num; b.Value.FontSize = FontSz(22);
            b.Unit.FontFamily = ui; b.Unit.FontSize = FontSz(11);
            b.Sub.FontFamily = ui; b.Sub.FontSize = FontSz(9.5);
        }
        foreach (var c in new[] { _burnCap, _lapsCap, _addCap })
        {
            c.FontFamily = ui;
            c.FontSize = FontSz(9.5);
        }

        var rowA = MakeRowBrush(false);
        foreach (var r in new[] { _avgRow, _maxRow, _lastRow, _nowRow })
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

        _tankCap.FontFamily = ui; _tankCap.FontSize = FontSz(10);
        _roomCap.FontFamily = ui; _roomCap.FontSize = FontSz(10);
        _tankVal.FontFamily = num; _tankVal.FontSize = FontSz(12);
        _roomVal.FontFamily = num; _roomVal.FontSize = FontSz(12);
        foreach (var t in new[] { _addText, _fillText, _saveText })
        {
            t.FontFamily = ui;
            t.FontSize = FontSz(10.5);
        }
    }

    public void UpdateData(TelemetrySnapshot snap)
    {
        var f = snap.Fuel;
        bool imp = Settings.UseImperialUnits;
        float mult = imp ? 0.264172f : 1f;
        string unit = imp ? "gal" : "L";
        string mode = Settings.FuelCalcMode switch { "Max" => "Max", "Last" => "Last", _ => "Avg" };
        double margin = Math.Max(0.0, Settings.FuelSafetyMarginLaps);
        // Fuel is the player car only; while spectating there is no car of ours to show
        bool hasData = snap.IsConnected && snap.State is not (ConnectionState.Spectating or ConnectionState.Replay);
        bool race = f.Mode == FuelMode.Race;
        bool burn = hasData && f.HasBurnEstimate && f.BurnUsed > 0.05f;
        // Anything short of three clean laps is shown as approximate
        string approx = f.Confidence >= FuelConfidence.Good ? "" : "~";

        // ---- header: calc mode and what the burn figure rests on
        string basis = !hasData ? "NO DATA" : f.Confidence switch
        {
            FuelConfidence.Good or FuelConfidence.Low =>
                $"{f.StatsLaps} LAP{(f.StatsLaps == 1 ? "" : "S")}{(f.BurnFromEarlierSession ? " · EARLIER SESSION" : "")}",
            FuelConfidence.Estimate => "PART LAP ESTIMATE",
            _ => "NO CLEAN LAP YET"
        };
        _modeText.Text = $"{(race ? "" : SessionWord(snap.Session) + " · ")}{mode.ToUpperInvariant()} · {basis}";
        UpdateStops(f, race && burn);

        // ---- big numbers
        SetBig(_remain, hasData ? Vol(f.FuelLevelLiters, mult) : "--", hasData ? unit : "");
        SetBig(_laps, burn && f.EstLapsOnFuel > 0f ? approx + f.EstLapsOnFuel.ToString("0.0") : "--", "");
        _remain.Sub.Text = "";
        if (race)
        {
            _finish.Caption.Text = "TO FINISH";
            _laps.Sub.Text = burn && f.MinutesOnFuel > 0.05f ? $"≈ {f.MinutesOnFuel:0} MIN" : "";
            UpdateFinish(f, hasData);
        }
        else
        {
            // No race end in practice: how long the fuel lasts at the own pace instead
            _finish.Caption.Text = "TIME ON FUEL";
            SetBig(_finish, burn && f.MinutesOnFuel > 0.05f ? approx + f.MinutesOnFuel.ToString("0") : "--", burn && f.MinutesOnFuel > 0.05f ? " MIN" : "");
            _laps.Sub.Text = "";
            _finish.Sub.Text = "";
        }
        var subs = race ? Visibility.Visible : Visibility.Collapsed;
        _remain.Sub.Visibility = subs;
        _laps.Sub.Visibility = subs;
        _finish.Sub.Visibility = subs;

        // ---- tank
        double barW = _tankHost.ActualWidth > 10 ? _tankHost.ActualWidth : 278;
        _tankFill.Width = hasData ? Math.Clamp(f.FuelPct, 0f, 1f) * barW : 0;
        bool restricted = f.HasTankCapacity && f.PhysicalTankLiters > f.FuelMaxLiters + 0.5f;
        float room = Math.Max(0f, f.FuelMaxLiters - f.FuelLevelLiters);
        _tankCap.Text = restricted ? "ALLOWED" : "TANK";
        _tankVal.Text = !f.HasTankCapacity || !hasData ? "--"
            : restricted ? $"{Vol(f.FuelMaxLiters, mult)} / {f.PhysicalTankLiters * mult:0} {unit}"
            : $"{Vol(f.FuelMaxLiters, mult)} {unit}";
        _roomVal.Text = f.HasTankCapacity && hasData ? $"{Vol(room, mult)} {unit}" : "--";

        if (hasData && f.IsLowFuel)
        {
            _tankFill.Background = LabTheme.Red;
            _laps.Value.Foreground = LabTheme.Red;
            SetTag("LOW", LabTheme.Red);
        }
        else if (hasData && race && f.IsPitWindowOpen)
        {
            // Everything still needed fits in the tank now: one stop from here reaches the end
            _tankFill.Background = LabTheme.Gold;
            _laps.Value.Foreground = LabTheme.Gold;
            SetTag("WINDOW", LabTheme.Gold);
        }
        else
        {
            _tankFill.Background = LabTheme.Text;
            _laps.Value.Foreground = f.Confidence >= FuelConfidence.Low ? LabTheme.Text : LabTheme.Muted;
            _statusTag.Visibility = Visibility.Collapsed;
        }

        // ---- table: each burn figure → laps on fuel and fuel to add (race) / fuel for the planned race (practice)
        float lapsFactor = !hasData ? 0f
            : race ? f.FinishFuelLapsRec
            : f.HasRacePlan && f.PlanLapsMax > 0f ? (float)(f.PlanLapsMax + margin) : 0f;
        _addCap.Text = race ? $"ADD +{margin:0.0} LAP" : "FOR RACE";
        UpdateRow(_avgRow, hasData ? f.AvgLapBurn : 0f, mode == "Avg", f, mult, lapsFactor, race);
        UpdateRow(_maxRow, hasData ? f.MaxLapBurn : 0f, mode == "Max", f, mult, lapsFactor, race);
        UpdateRow(_lastRow, hasData ? f.LastLapBurn : 0f, mode == "Last", f, mult, lapsFactor, race);
        UpdateRow(_nowRow, hasData ? f.CurrentLapBurn : 0f, false, f, mult, lapsFactor, race);

        // ---- footer
        if (race) UpdateRaceFooter(f, burn, mult, unit);
        else UpdatePracticeFooter(f, hasData, mult, unit);
        _fillText.Text = hasData ? RefuelLine(f, race, mult, unit) : "";
        foreach (var t in new[] { _addText, _fillText, _saveText })
            t.Visibility = t.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateStops(FuelTelemetry f, bool active)
    {
        if (!active || f.RaceEndBasis is RaceEndBasis.None or RaceEndBasis.Finished)
        {
            _stopsText.Text = "";
            return;
        }
        if (f.FuelToAddLiters <= 0.1f)
        {
            _stopsText.Text = "NO STOP";
            _stopsText.Foreground = LabTheme.Green;
        }
        else if (!f.PitRequired)
        {
            // Reaches the expected finish, but not with the safety margin on top
            _stopsText.Text = "TIGHT";
            _stopsText.Foreground = LabTheme.Gold;
        }
        else if (f.PitStopsRemaining < 0)
        {
            _stopsText.Text = "STOP NEEDED"; // tank size unknown: how many cannot be said
            _stopsText.Foreground = LabTheme.Gold;
        }
        else
        {
            _stopsText.Text = $"{f.PitStopsRemaining} STOP{(f.PitStopsRemaining > 1 ? "S" : "")}";
            _stopsText.Foreground = LabTheme.Gold;
        }
    }

    private void UpdateFinish(FuelTelemetry f, bool hasData)
    {
        string range = $"{f.RaceLapsRemainingMin:0.0}–{f.RaceLapsRemainingMax:0.0}";
        // The range collapses to one value when the pace spread cannot change the number of laps
        bool hasRange = f.RaceLapsRemainingMax - f.RaceLapsRemainingMin >= 0.05f;
        switch (hasData ? f.RaceEndBasis : RaceEndBasis.None)
        {
            case RaceEndBasis.Finished:
                SetBig(_finish, "--", "");
                _finish.Sub.Text = "FINISHED";
                break;
            case RaceEndBasis.LastLap:
                SetBig(_finish, f.RaceLapsRemaining.ToString("0.0"), "");
                _finish.Sub.Text = "LAST LAP";
                break;
            case RaceEndBasis.LapCount:
                SetBig(_finish, (f.RaceLapsRemainingIsEstimate ? "~" : "") + f.RaceLapsRemaining.ToString("0.0"), "");
                _finish.Sub.Text = f.RaceLapsRemainingIsEstimate && hasRange ? range : "LAP COUNT";
                break;
            case RaceEndBasis.TimedByLeader:
                SetBig(_finish, "~" + f.RaceLapsRemaining.ToString("0.0"), "");
                _finish.Sub.Text = hasRange ? range + " · LEADER" : "LEADER PACE";
                break;
            case RaceEndBasis.TimedOwnPace:
                SetBig(_finish, "~" + f.RaceLapsRemaining.ToString("0.0"), "");
                _finish.Sub.Text = hasRange ? range + " · OWN PACE" : "OWN PACE";
                break;
            default:
                SetBig(_finish, "--", "");
                _finish.Sub.Text = "";
                break;
        }
    }

    private void UpdateRaceFooter(FuelTelemetry f, bool burn, float mult, string unit)
    {
        _saveText.Text = "";
        if (!burn || f.RaceEndBasis is RaceEndBasis.None or RaceEndBasis.Finished)
        {
            _addText.Text = "";
            return;
        }
        if (f.FuelToAddLiters > 0.1f)
        {
            // MIN: expected laps, average burn, no margin. REC: conservative laps + margin. SAFE: and the highest burn.
            _addText.Text = $"ADD  MIN {Vol(f.FuelToAddMinLiters, mult)} · REC {Vol(f.FuelToAddLiters, mult)} · SAFE {Vol(f.FuelToAddSafeLiters, mult)} {unit}";
            _addText.Foreground = LabTheme.Text;
        }
        else
        {
            _addText.Text = $"NO FUEL NEEDED · ~{Vol(f.FuelAtFinishLiters, mult)} {unit} LEFT AT THE END";
            _addText.Foreground = LabTheme.Green;
        }

        float savePct = f.BurnUsed > 0f ? f.SaveNeededPerLap / f.BurnUsed * 100f : 0f;
        if (f.SaveNeededPerLap > 0.005f && f.HasReliableBurn && savePct <= 20f)
        {
            // The number, not a verdict: whether a saving is achievable depends on car and track. Beyond a fifth
            // of the burn it is no longer a fuel-saving decision, so the line is not shown.
            _saveText.Text = $"NO STOP: {f.TargetBurnPerLap * mult:0.00} {unit}/LAP (SAVE {savePct:0} %)";
            _saveText.Foreground = savePct <= 10f ? LabTheme.Gold : LabTheme.Muted;
        }
    }

    private void UpdatePracticeFooter(FuelTelemetry f, bool hasData, float mult, string unit)
    {
        _saveText.Text = "";
        if (!hasData || !f.HasRacePlan)
        {
            _addText.Text = "";
            return;
        }
        string laps = f.PlanRaceLaps > 0 ? $"RACE {f.PlanRaceLaps} LAPS + PACE LAP"
            : f.PlanLapsMax > 0f ? $"RACE {f.PlanRaceMinutes:0} MIN · {f.PlanLapsMin:0}–{f.PlanLapsMax - 1f:0} LAPS + PACE LAP"
            : $"RACE {f.PlanRaceMinutes:0} MIN · LAPS AFTER A TIMED LAP";
        string stops = f.PlanFuelLiters <= 0f || f.PlanStops < 0 ? ""
            : f.PlanStops == 0 ? " · NO STOP"
            : $" · {f.PlanStops} STOP{(f.PlanStops > 1 ? "S" : "")}";
        _addText.Text = laps + stops;
        _addText.Foreground = LabTheme.Text;
    }

    /// <summary>Refuel flow and where it comes from; the fill time only exists with a known rate.</summary>
    private static string RefuelLine(FuelTelemetry f, bool race, float mult, string unit)
    {
        string source = f.RefuelRateSource switch
        {
            RefuelRateSource.MeasuredNow => "MEASURED",
            RefuelRateSource.MeasuredEarlier => "MEASURED EARLIER",
            RefuelRateSource.UserSetting => "FROM SETTINGS",
            _ => ""
        };
        if (f.RefuelRateSource == RefuelRateSource.None || f.RefuelRateLps <= 0.05f)
            return race && f.FuelToAddLiters > 0.1f ? "PIT FILL -- · REFUEL RATE NOT MEASURED YET" : "REFUEL RATE NOT MEASURED YET";
        string rate = $"{f.RefuelRateLps * mult:0.00} {unit}/s {source}";
        return race && f.EstRefuelSeconds > 0.1f ? $"PIT FILL {f.EstRefuelSeconds:0} s · {rate}" : $"REFUEL {rate}";
    }

    private static string SessionWord(SessionHeaderTelemetry s)
        => s.IsQualifySession || s.SessionType.Contains("QUAL", StringComparison.OrdinalIgnoreCase) ? "QUALIFY"
            : s.SessionType.Contains("WARM", StringComparison.OrdinalIgnoreCase) ? "WARMUP"
            : "PRACTICE";

    private static string Vol(float liters, float mult) => (liters * mult).ToString("0.0");

    private static void SetBig(BigValue b, string num, string unit)
    {
        b.Num.Text = num;
        b.Unit.Text = unit.Length > 0 && !unit.StartsWith(' ') ? " " + unit : unit;
    }

    private void SetTag(string text, Brush brush)
    {
        _statusTag.BorderBrush = brush;
        _statusText.Foreground = brush;
        _statusText.Text = text;
        _statusTag.Visibility = Visibility.Visible;
    }

    /// <param name="lapsFactor">Race: laps' worth of fuel to the conservative finish + margin. Practice: laps of the
    /// planned race + margin. 0 = no figure.</param>
    private static void UpdateRow(TableRow r, float burn, bool active, FuelTelemetry f, float mult, float lapsFactor, bool race)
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
        if (lapsFactor <= 0f)
        {
            r.Add.Text = "--";
            r.Add.Foreground = LabTheme.Muted;
            return;
        }

        float need = lapsFactor * burn;
        if (!race)
        {
            // Fuel the planned race takes at this burn; red when it is more than one allowed tank (a stop)
            r.Add.Text = $"{need * mult:0.0}";
            r.Add.Foreground = f.HasTankCapacity && need > f.FuelMaxLiters + 0.05f ? LabTheme.Red : active ? LabTheme.Gold : LabTheme.Text;
            return;
        }

        float add = Math.Max(0f, need - f.FuelLevelLiters);
        if (add <= 0.1f)
        {
            r.Add.Text = "OK";
            r.Add.Foreground = LabTheme.Green;
            return;
        }
        r.Add.Text = $"+{add * mult:0.0}";
        // Red = more than fits in the tank right now (needs an extra stop)
        bool fits = !f.HasTankCapacity || add <= Math.Max(0f, f.FuelMaxLiters - f.FuelLevelLiters) + 0.05f;
        r.Add.Foreground = !fits ? LabTheme.Red : active ? LabTheme.Gold : LabTheme.Text;
    }
}
