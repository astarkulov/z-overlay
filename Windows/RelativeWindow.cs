using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using ApexHUD.Controls;
using ApexHUD.Core.Settings;
using ApexHUD.Core.Telemetry;
using ApexHUD.Core.Telemetry.Engines;
using ApexHUD.Core.Theme;

namespace ApexHUD.Windows;

/// <summary>
/// Relative (Lab design): header bar (SOF / incidents / track / flag), pooled rows with dark position cell,
/// slanted class stripe, car number, driver + PIT/OUT/OFF tag, split licence chip, white iRating chip with
/// projected ±iR, pace delta and gap; footer bar with session clock and lap counter.
/// Column widths are shared across rows (SharedSizeGroup) so names never truncate and nothing jumps.
/// </summary>
public sealed class RelativeWindow : OverlayWindowBase
{
    private const int MaxRowPool = 13;

    private readonly Border _card;
    private readonly StackPanel _root;
    private readonly Grid _header;
    private readonly Grid _footer;
    private readonly StackPanel _rowsHost;
    private readonly TextBlock _emptyText;
    private readonly List<RowVisual> _rows = new(MaxRowPool);

    private readonly TextBlock _sofCap, _sofVal, _incCap, _incVal, _trackCap, _trackVal, _wetTag, _flagText;
    private readonly TextBlock _sessCap, _sessVal, _lapCap, _lapVal;

    private sealed class RowVisual
    {
        public Border Container = null!;
        public Grid Grid = null!;
        public Border PosCell = null!;
        public TextBlock Pos = null!;
        public Border Stripe = null!;
        public TextBlock CarNum = null!;
        public CarBrandIcon Brand = null!;
        public TextBlock Name = null!;
        public Border Tag = null!;
        public TextBlock TagText = null!;
        public Border LicChip = null!;
        public TextBlock LicSr = null!;
        public Border LicLetterBox = null!;
        public TextBlock LicLetter = null!;
        public Border IrChip = null!;
        public TextBlock Ir = null!;
        public TextBlock IrDelta = null!;
        public TextBlock Pace = null!;
        public TextBlock Gap = null!;
    }

    public RelativeWindow(AppSettings settings) : base("Relative", settings)
    {
        _card = new Border { BorderThickness = new Thickness(1), SnapsToDevicePixels = true, ClipToBounds = true };
        _root = new StackPanel();
        Grid.SetIsSharedSizeScope(_root, true);

        // Header bar: SOF · INC ........ TRACK · WET · FLAG
        _header = MakeBar();
        var hl = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        (_sofCap, _sofVal) = AddMetric(hl, "SOF");
        (_incCap, _incVal) = AddMetric(hl, "INC");
        Grid.SetColumn(hl, 0);
        _header.Children.Add(hl);

        var hr = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        (_trackCap, _trackVal) = AddMetric(hr, "TRACK");
        _wetTag = new TextBlock { Text = "WET", Foreground = LabTheme.BlueText, FontWeight = FontWeights.Bold, Margin = new Thickness(0, 0, 10, 0), Visibility = Visibility.Collapsed, VerticalAlignment = VerticalAlignment.Center };
        hr.Children.Add(_wetTag);
        _flagText = new TextBlock { FontWeight = FontWeights.Bold, VerticalAlignment = VerticalAlignment.Center };
        hr.Children.Add(_flagText);
        Grid.SetColumn(hr, 2);
        _header.Children.Add(hr);
        _root.Children.Add(_header);

        _emptyText = new TextBlock { Foreground = LabTheme.Muted, FontWeight = FontWeights.SemiBold, Margin = new Thickness(10, 6, 10, 6), Visibility = Visibility.Collapsed };
        _root.Children.Add(_emptyText);

        _rowsHost = new StackPanel();
        for (int i = 0; i < MaxRowPool; i++)
        {
            var rv = CreateRow();
            _rows.Add(rv);
            _rowsHost.Children.Add(rv.Container);
        }
        _root.Children.Add(_rowsHost);

        // Footer bar: RACE 37:16 ........ LAP 11 / 27
        _footer = MakeBar();
        var fl = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        (_sessCap, _sessVal) = AddMetric(fl, "RACE");
        Grid.SetColumn(fl, 0);
        _footer.Children.Add(fl);
        var fr = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        (_lapCap, _lapVal) = AddMetric(fr, "LAP", last: true);
        Grid.SetColumn(fr, 2);
        _footer.Children.Add(fr);
        _root.Children.Add(_footer);

        _card.Child = _root;
        AttachOverlayRoot(_card, "Relative");
    }

    private static Grid MakeBar()
    {
        var g = new Grid { Margin = new Thickness(9, 3, 9, 3) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 12 });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        return g;
    }

    private static (TextBlock Cap, TextBlock Val) AddMetric(Panel host, string caption, bool last = false)
    {
        var cap = LabTheme.MakeCaption(caption);
        var val = new TextBlock
        {
            Foreground = LabTheme.Text,
            FontWeight = FontWeights.Bold,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, last ? 0 : 12, 0)
        };
        host.Children.Add(cap);
        host.Children.Add(val);
        return (cap, val);
    }

    private static RowVisual CreateRow()
    {
        var rv = new RowVisual();
        var g = new Grid { Height = 26 };
        void Col(string group) => g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto, SharedSizeGroup = group });
        Col("RPos"); Col("RStripe"); Col("RNum"); Col("RBrand"); Col("RName"); Col("RLic"); Col("RIr"); Col("RPace"); Col("RGap");
        rv.Grid = g;

        (rv.PosCell, rv.Pos) = LabTheme.MakePosCell();
        Grid.SetColumn(rv.PosCell, 0);
        g.Children.Add(rv.PosCell);

        rv.Stripe = LabTheme.MakeClassStripe();
        Grid.SetColumn(rv.Stripe, 1);
        g.Children.Add(rv.Stripe);

        rv.CarNum = new TextBlock { Foreground = LabTheme.Muted, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, MinWidth = 30, Margin = new Thickness(0, 0, 4, 0) };
        Grid.SetColumn(rv.CarNum, 2);
        g.Children.Add(rv.CarNum);

        rv.Brand = new CarBrandIcon { Width = 16, Height = 14, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(rv.Brand, 3);
        g.Children.Add(rv.Brand);

        rv.Name = new TextBlock { FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, MaxWidth = 210, TextTrimming = TextTrimming.CharacterEllipsis };
        (rv.Tag, rv.TagText) = LabTheme.MakeStatusTag();
        var nameStack = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
        nameStack.Children.Add(rv.Name);
        nameStack.Children.Add(rv.Tag);
        Grid.SetColumn(nameStack, 4);
        g.Children.Add(nameStack);

        (rv.LicChip, rv.LicSr, rv.LicLetterBox, rv.LicLetter) = LabTheme.MakeLicenseChip();
        Grid.SetColumn(rv.LicChip, 5);
        g.Children.Add(rv.LicChip);

        (rv.IrChip, rv.Ir, rv.IrDelta) = LabTheme.MakeIrChip();
        Grid.SetColumn(rv.IrChip, 6);
        g.Children.Add(rv.IrChip);

        rv.Pace = new TextBlock { FontWeight = FontWeights.Bold, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
        Grid.SetColumn(rv.Pace, 7);
        g.Children.Add(rv.Pace);

        rv.Gap = new TextBlock { FontWeight = FontWeights.Bold, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center, MinWidth = 46, TextAlignment = TextAlignment.Right, Margin = new Thickness(6, 0, 10, 0) };
        Grid.SetColumn(rv.Gap, 8);
        g.Children.Add(rv.Gap);

        rv.Container = new Border { Child = g, Margin = new Thickness(0, 0, 0, 2), Visibility = Visibility.Collapsed };
        return rv;
    }

    protected override void OnAppearanceUpdated()
    {
        if (_card == null) return;

        _card.Background = MakeBackdropBrush();
        _card.BorderBrush = MakeBorderBrush();
        _card.CornerRadius = GetCardRadius();
        _rowsHost.Background = MakeRowGapBrush();
        _rowsHost.Margin = new Thickness(0);

        bool bars = Settings.ShowRelativeHeader;
        _header.Visibility = bars ? Visibility.Visible : Visibility.Collapsed;
        _footer.Visibility = bars ? Visibility.Visible : Visibility.Collapsed;

        var ui = GetUiFont();
        _emptyText.FontFamily = ui;
        _emptyText.FontSize = FontSz(12);
        var num = GetMonoFont();
        foreach (var t in new[] { _sofCap, _incCap, _trackCap, _sessCap, _lapCap })
        {
            t.FontFamily = ui;
            t.FontSize = FontSz(10.5);
        }
        foreach (var t in new[] { _sofVal, _incVal, _trackVal, _sessVal, _lapVal, _flagText, _wetTag })
        {
            t.FontFamily = num;
            t.FontSize = FontSz(12.5);
        }

        double rowH = Math.Round(26 * Math.Max(1.0, Settings.HudFontScale * 0.95));
        var rowA = MakeRowBrush(false);
        var rowB = MakeRowBrush(true);
        for (int i = 0; i < _rows.Count; i++)
        {
            var rv = _rows[i];
            rv.Grid.Height = rowH;
            rv.Container.Tag = i % 2 == 1 ? rowB : rowA;
            rv.CarNum.Visibility = Settings.ShowRelativeCarNumber ? Visibility.Visible : Visibility.Collapsed;
            rv.Brand.Visibility = Settings.ShowCarBrandIcons ? Visibility.Visible : Visibility.Collapsed;
            rv.LicChip.Visibility = Settings.ShowRelativeLicense ? Visibility.Visible : Visibility.Collapsed;
            rv.IrChip.Visibility = Settings.ShowRelativeIRating ? Visibility.Visible : Visibility.Collapsed;
            rv.Pace.Visibility = Settings.ShowRelativePaceDelta ? Visibility.Visible : Visibility.Collapsed;

            rv.Pos.FontFamily = num; rv.Pos.FontSize = FontSz(14);
            rv.CarNum.FontFamily = num; rv.CarNum.FontSize = FontSz(12.5);
            rv.Name.FontFamily = ui; rv.Name.FontSize = FontSz(14.5);
            rv.TagText.FontFamily = ui; rv.TagText.FontSize = FontSz(10.5);
            rv.LicSr.FontFamily = num; rv.LicSr.FontSize = FontSz(11.5);
            rv.LicLetter.FontFamily = ui; rv.LicLetter.FontSize = FontSz(11.5);
            rv.Ir.FontFamily = num; rv.Ir.FontSize = FontSz(12);
            rv.IrDelta.FontFamily = num; rv.IrDelta.FontSize = FontSz(11.5);
            rv.Pace.FontFamily = num; rv.Pace.FontSize = FontSz(12);
            rv.Gap.FontFamily = num; rv.Gap.FontSize = FontSz(15);
        }
    }

    public void UpdateData(TelemetrySnapshot snap)
    {
        var s = snap.Session;
        _sofVal.Text = snap.IsConnected && s.OverallSof > 0 ? (s.OverallSofIsPartial ? "~" : "") + FormatHelpers.FormatIRating(s.OverallSof) : "--";
        _incVal.Text = !snap.IsConnected || snap.State == ConnectionState.Spectating ? "--" : s.IncidentLimit > 0 ? $"{s.Incidents} / {s.IncidentLimit}" : $"{s.Incidents}x";
        _incVal.Foreground = s.IncidentLimit > 0 && s.Incidents >= s.IncidentLimit - 4 ? LabTheme.Red
            : s.Incidents > 0 ? LabTheme.Gold : LabTheme.Text;
        _trackVal.Text = float.IsFinite(s.TrackTempC) && snap.IsConnected ? $"{s.TrackTempC:0}°" : "--";
        _wetTag.Visibility = s.IsWetTrack ? Visibility.Visible : Visibility.Collapsed;
        UpdateFlag(snap);

        _sessCap.Text = string.IsNullOrWhiteSpace(s.SessionType) ? "SESSION" : s.SessionType;
        _sessVal.Text = snap.IsConnected ? FormatHelpers.FormatSessionRemaining(s) : "--";
        _lapVal.Text = !snap.IsConnected ? "--" : s.TotalLaps > 0 ? $"{s.CurrentLap} / {s.TotalLaps}" : $"{s.CurrentLap}";

        int count = Math.Min(MaxRowPool, snap.Relative.Count);
        _emptyText.Visibility = count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (count == 0) _emptyText.Text = snap.IsConnected && snap.State != ConnectionState.Spectating ? "No car in focus" : LabTheme.EmptyStateText(snap);
        for (int i = 0; i < MaxRowPool; i++)
        {
            var rv = _rows[i];
            if (i >= count)
            {
                rv.Container.Visibility = Visibility.Collapsed;
                continue;
            }

            var e = snap.Relative[i];
            rv.Container.Visibility = Visibility.Visible;
            rv.Container.Background = e.IsPlayer ? LabTheme.PlayerRow : (Brush)rv.Container.Tag;
            rv.Container.Opacity = !e.IsPlayer && (e.IsOnPitRoad || e.IsOutLap) ? LabTheme.FadedOpacity : 1.0;

            rv.Pos.Text = e.ClassPosition > 0 ? e.ClassPosition.ToString() : "-";
            rv.PosCell.Background = e.IsPlayer ? LabTheme.Gold : LabTheme.Cell;
            rv.Pos.Foreground = e.IsPlayer ? LabTheme.PlayerCellText : LabTheme.Text;

            rv.Stripe.Background = LabTheme.Brush(e.ClassColorHex);
            rv.CarNum.Text = string.IsNullOrEmpty(e.CarNumber) ? "" : $"#{e.CarNumber}";
            rv.CarNum.Foreground = e.IsPlayer ? LabTheme.GoldText : LabTheme.Muted;
            rv.Brand.Brand = e.Brand;

            Brush nameBrush = e.IsPlayer ? LabTheme.Text : e.LapRelation switch
            {
                LapRelation.LapAhead => LabTheme.AheadLap,
                LapRelation.LapDown => LabTheme.BehindLap,
                _ => LabTheme.Text
            };
            rv.Name.Text = e.DriverName;
            rv.Name.Foreground = nameBrush;
            rv.Name.FontWeight = e.IsPlayer ? FontWeights.Bold : FontWeights.SemiBold;

            LabTheme.SetStatus(rv.Tag, rv.TagText,
                e.IsOnPitRoad ? "PIT" : e.IsOutLap ? "OUT" : e.IsOffTrack ? "OFF" : null);

            var (letter, sr) = LabTheme.SplitLicense(e.LicenseText);
            rv.LicLetter.Text = letter;
            rv.LicSr.Text = sr;
            rv.LicLetterBox.Background = LabTheme.Brush(e.LicenseColorHex);
            rv.LicChip.Opacity = string.IsNullOrWhiteSpace(e.LicenseText) ? 0.35 : 1.0;

            rv.Ir.Text = FormatHelpers.FormatIRating(e.IRating);
            if (e.HasIRDelta && e.ProjectedIRDelta != 0)
            {
                rv.IrDelta.Visibility = Visibility.Visible;
                rv.IrDelta.Text = e.ProjectedIRDelta > 0 ? $"+{e.ProjectedIRDelta}" : e.ProjectedIRDelta.ToString();
                rv.IrDelta.Foreground = e.ProjectedIRDelta > 0 ? LabTheme.IrChipUp : LabTheme.IrChipDown;
            }
            else
            {
                rv.IrDelta.Visibility = Visibility.Collapsed;
            }

            if (e.IsPlayer || !e.HasPaceDelta || Math.Abs(e.PaceDeltaVsPlayerSec) > 15f)
            {
                rv.Pace.Text = "";
            }
            else
            {
                float d = e.PaceDeltaVsPlayerSec; // + slower than you, - faster than you
                rv.Pace.Text = d >= 0 ? $"▲{d:0.0}" : $"▼{Math.Abs(d):0.0}";
                rv.Pace.Foreground = d < -0.15f ? LabTheme.Red : d > 0.15f ? LabTheme.Green : LabTheme.Muted;
            }

            bool noGap = !e.IsPlayer && e.GapSource == RelativeGapSource.None;
            rv.Gap.Text = e.IsPlayer ? "0.0" : noGap ? "--" : (e.GapRough ? "~" : "") + FormatHelpers.FormatGap(e.GapSeconds, signed: true);
            // Position-only fallback (no EstTime from the sim) is shown dimmed: it is a rougher estimate
            // Rough predictions (car stopped / slow / on pit road, or distance only) are muted and marked "~"
            rv.Gap.Foreground = e.IsPlayer ? LabTheme.Text : noGap || e.GapRough ? LabTheme.Muted : nameBrush;
        }
    }

    private void UpdateFlag(TelemetrySnapshot snap)
    {
        if (!snap.IsConnected) { SetFlag(LabTheme.StateLabel(snap.State), LabTheme.Muted); return; }

        var f = snap.Session.Flags;
        if (f.HasFlag(SessionFlagMask.Checkered)) SetFlag("FINISH", LabTheme.Text);
        else if (f.HasFlag(SessionFlagMask.Black) || f.HasFlag(SessionFlagMask.Repair))
            SetFlag(f.HasFlag(SessionFlagMask.Repair) ? "MEATBALL" : "BLACK", LabTheme.Red);
        else if (f.HasFlag(SessionFlagMask.Yellow) || f.HasFlag(SessionFlagMask.YellowWaving) || f.HasFlag(SessionFlagMask.Caution))
            SetFlag("YELLOW", LabTheme.Gold);
        else if (f.HasFlag(SessionFlagMask.Blue)) SetFlag("BLUE", LabTheme.BlueText);
        // Real flags always win; with no flag a non-live source shows its mode (SIM / REPLAY / DEMO) instead of GREEN
        else if (snap.IsDemo) SetFlag(LabTheme.ModeLabel(snap), LabTheme.BlueText);
        else SetFlag("GREEN", LabTheme.Green);
    }

    private void SetFlag(string text, Brush brush)
    {
        _flagText.Text = $"● {text}";
        _flagText.Foreground = brush;
    }
}
