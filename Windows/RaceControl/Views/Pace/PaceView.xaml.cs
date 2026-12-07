using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.Theme;
using ApexHUD.Windows.RaceControl.Controls.Charts;
using ApexHUD.Windows.RaceControl.Shell;

namespace ApexHUD.Windows.RaceControl.Views.Pace;

/// <summary>
/// S-08 pace chart, MVP part (04 §4, 10 §3): our clean laps and the selected team's on the shared axis, with «Ср. 5»
/// lines. Frames come from the shell only while loaded (11 §3.4). Created once per slot and moved, not rebuilt, when
/// its panel is maximized: axis and selection stay (10 §12).
/// </summary>
public partial class PaceView : UserControl
{
    private readonly ShellViewModel _shell;
    private readonly ChartWorkspace _charts;
    private bool _attached;

    public PaceView(ShellViewModel shell, ChartWorkspace charts, Func<double>? clock = null)
    {
        _shell = shell;
        _charts = charts;
        ViewModel = new PaceViewModel(charts, clock);
        InitializeComponent();

        Chart = new PaceChart { Axis = charts.Axis };
        ChartHost.Content = Chart;
        AxisBar = new ChartAxisToolbar(charts.Axis);
        AxisBarHost.Content = AxisBar;
        DecimationCaption.SetResourceReference(TextBlock.FontSizeProperty, LabWorkspace.SizeKeys.LabelFontSize);
        EmptyText.SetResourceReference(TextBlock.FontSizeProperty, LabWorkspace.SizeKeys.TextFontSize);

        ViewModel.SeriesChanged += (_, _) => ShowSeries();
        Chart.Rendered += () => DecimationCaption.Text = Chart.DecimationCaption;
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.End && Keyboard.Modifiers == ModifierKeys.None)
            {
                _charts.Axis.GoLive();
                e.Handled = true;
            }
        };
        Loaded += (_, _) => Attach();
        Unloaded += (_, _) => Detach();
        Chart.LabelFontSize = _shell.Sizes.LabelFontSize;
        ShowSeries();
    }

    public PaceViewModel ViewModel { get; }

    public PaceChart Chart { get; }

    public ChartAxisToolbar AxisBar { get; }

    public void ApplyFrame() => ViewModel.ApplyFrame(_shell.Frame);

    private void Attach()
    {
        if (_attached) return;
        _attached = true;
        _shell.FrameApplied += OnFrame;
        _shell.AppearanceChanged += OnAppearance;
        ViewModel.IsActive = true;
        Chart.LabelFontSize = _shell.Sizes.LabelFontSize;
        ApplyFrame();
    }

    private void Detach()
    {
        if (!_attached) return;
        _attached = false;
        _shell.FrameApplied -= OnFrame;
        _shell.AppearanceChanged -= OnAppearance;
        ViewModel.IsActive = false;
    }

    private void OnFrame(object? sender, EventArgs e) => ApplyFrame();

    private void OnAppearance(object? sender, EventArgs e) => Chart.LabelFontSize = _shell.Sizes.LabelFontSize;

    private void ShowSeries()
    {
        Chart.SetData(ViewModel.Series, ViewModel.Gaps, ViewModel.Flags);
        EmptyText.Text = ViewModel.EmptyText;
        EmptyText.Visibility = ViewModel.Series.IsEmpty ? Visibility.Visible : Visibility.Collapsed;
    }
}

/// <summary>
/// Lap-time chart on the shared axis (09 §7, 10 §6): one Y axis (lap time, s), horizontal grid only, clean laps as
/// points (r 2.5), «Ср. 5» as a line per segment (2 px ours, 1.5 px the selected), legend in the label field, end
/// labels «#8 1:42.3», gaps hatched with nothing drawn inside, «сейчас» line. Every series is decimated to
/// ≤ 2 000 points before drawing (B-11). Pens, brushes and geometries are frozen. Values outside the Y range are drawn
/// on its edge, so outliers stay visible.
/// </summary>
public sealed class PaceChart : ChartSurface
{
    public const double TopPadding = 6;
    public const double DotRadius = 2.5;

    private static readonly Pen OwnLine = Frozen(new Pen(LabWorkspace.SeriesOwn, 2) { LineJoin = PenLineJoin.Round });
    private static readonly Pen SelectedLine = Frozen(new Pen(LabWorkspace.SeriesA, 1.5) { LineJoin = PenLineJoin.Round });
    private static readonly double[] YSteps = [0.1, 0.2, 0.5, 1, 2, 5, 10, 20, 30, 60, 120];

    private IReadOnlyList<PaceSeries> _series = Array.Empty<PaceSeries>();
    private IReadOnlyList<GapBand> _gaps = Array.Empty<GapBand>();
    private IReadOnlyList<FlagPeriod> _flags = Array.Empty<FlagPeriod>();

    public IReadOnlyList<PaceSeries> Series => _series;

    /// <summary>Y range of the last drawing (lap seconds), NaN before one.</summary>
    public (double Min, double Max) YRange { get; private set; } = (double.NaN, double.NaN);

    /// <summary>Points drawn per series in the last drawing (laps + line points), for B-11 checks.</summary>
    public IReadOnlyList<int> DrawnPointCounts { get; private set; } = Array.Empty<int>();

    /// <summary>«1 080 кругов → 1 163 px · точки: min/max на пиксель, линии: LTTB» (10 §6.3).</summary>
    public string DecimationCaption { get; private set; } = "";

    /// <summary>The series layer was drawn.</summary>
    public event Action? Rendered;

    public double AxisLabelHeight => Math.Ceiling(LabelFontSize * 1.5) + 4;

    public void SetData(IReadOnlyList<PaceSeries> series, IReadOnlyList<GapBand> gaps, IReadOnlyList<FlagPeriod> flags)
    {
        _series = series;
        _gaps = gaps;
        _flags = flags;
        Invalidate(ChartLayers.Background | ChartLayers.Series | ChartLayers.Live);
    }

    public static Brush BrushOf(PaceSeriesRole role) => role == PaceSeriesRole.Own ? LabWorkspace.SeriesOwn : LabWorkspace.SeriesA;

    public static Pen LineOf(PaceSeriesRole role) => role == PaceSeriesRole.Own ? OwnLine : SelectedLine;

    /// <summary>«1:42.5»; «42.5» under a minute; «—» when unknown.</summary>
    public static string FormatLapTime(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds <= 0) return "—";
        double tenths = Math.Round(seconds * 10, MidpointRounding.AwayFromZero) / 10;
        int m = (int)(tenths / 60);
        double s = tenths - m * 60;
        return m > 0
            ? m.ToString(CultureInfo.InvariantCulture) + ":" + s.ToString("00.0", CultureInfo.InvariantCulture)
            : s.ToString("0.0", CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Y range of lap times: 2nd…98th percentile of the visible clean laps, widened by 10 % (at least 1 s of span), so a
    /// single slow clean lap does not flatten the rest; it is drawn on the edge.
    /// </summary>
    public static (double Min, double Max) RangeOf(IReadOnlyList<double> values)
    {
        var v = values.Where(double.IsFinite).OrderBy(x => x).ToList();
        if (v.Count == 0) return (double.NaN, double.NaN);
        double lo = Percentile(v, 0.02), hi = Percentile(v, 0.98);
        double span = Math.Max(hi - lo, 1.0);
        double mid = (lo + hi) / 2;
        if (hi - lo < 1.0) { lo = mid - span / 2; hi = mid + span / 2; }
        double pad = span * 0.1;
        return (lo - pad, hi + pad);
    }

    private static double Percentile(List<double> sorted, double q)
    {
        double pos = q * (sorted.Count - 1);
        int i = (int)Math.Floor(pos);
        int j = Math.Min(sorted.Count - 1, i + 1);
        return sorted[i] + (sorted[j] - sorted[i]) * (pos - i);
    }

    private double PlotBottom(Size size) => Math.Max(TopPadding + 10, size.Height - AxisLabelHeight);

    private double Y(double v, Size size)
    {
        var (min, max) = YRange;
        double bottom = PlotBottom(size);
        double c = Math.Clamp(v, min, max);
        return TopPadding + (max - c) / (max - min) * (bottom - TopPadding);
    }

    protected override void RenderBackground(DrawingContext dc, Size size, double ppd)
    {
        var axis = Axis;
        double bottom = PlotBottom(size);
        if (axis is not { HasRange: true }) return;
        DrawBands(dc, _gaps, _flags, TopPadding, bottom - TopPadding);

        // Time labels under the plot
        dc.DrawLine(GridPen, new Point(ChartTimeAxis.LabelFieldWidth, bottom), new Point(size.Width, bottom));
        foreach (var (t, label) in axis.Ticks(PlotWidth))
        {
            double x = X(t);
            if (x < ChartTimeAxis.LabelFieldWidth || x > size.Width - 20) continue;
            ChartText.Draw(dc, label, new Point(x + 2, bottom + 1), LabelFontSize, LabTheme.Muted, ppd);
        }
        if (axis.Mode == TimeAxisMode.Laps)
            ChartText.Draw(dc, axis.LapReferenceCaption, new Point(6, bottom + 1), LabelFontSize, LabTheme.Muted, ppd);
    }

    protected override void RenderSeries(DrawingContext dc, Size size, double ppd)
    {
        var axis = Axis;
        double fs = LabelFontSize;
        double rowH = Math.Ceiling(fs * 1.4);

        // Legend in the label field (09 §7: always with ≥ 2 series; with one it names whose line it is)
        double ly = TopPadding;
        foreach (var s in _series)
        {
            var brush = BrushOf(s.Role);
            dc.DrawRectangle(brush, null, new Rect(6, ly + rowH / 2 - 4, 8, 8));
            ChartText.Draw(dc, StintBars.Fit(s.Caption + " · Ср. 5", ChartTimeAxis.LabelFieldWidth - 28, fs, ppd), new Point(18, ly), fs, LabTheme.Text, ppd);
            ly += rowH;
            if (s.Note.Length > 0)
            {
                ChartText.Draw(dc, s.Note, new Point(18, ly), fs, LabTheme.Muted, ppd);
                ly += rowH;
            }
        }

        if (axis is not { HasRange: true } || PlotWidth < 1)
        {
            YRange = (double.NaN, double.NaN);
            DrawnPointCounts = Array.Empty<int>();
            DecimationCaption = "";
            Rendered?.Invoke();
            return;
        }

        int columns = Math.Max(1, (int)Math.Round(PlotWidth));
        var decimated = _series.Select(s => PaceViewModel.Decimate(s, axis.Start, axis.End, columns)).ToList();
        var values = new List<double>();
        foreach (var (laps, avg) in decimated)
        {
            foreach (var p in laps) values.Add(p.V);
            foreach (var seg in avg)
                foreach (var p in seg)
                    values.Add(p.V);
        }
        YRange = RangeOf(values);
        int sourceLaps = _series.Sum(s => s.Laps.Count(p => p.T >= axis.Start && p.T <= axis.End));
        DecimationCaption = sourceLaps == 0 ? ""
            : sourceLaps.ToString("N0", CultureInfo.GetCultureInfo("ru-RU")) + " " + TimelineGaps.Plural(sourceLaps, "круг", "круга", "кругов")
              + " → " + columns.ToString("N0", CultureInfo.GetCultureInfo("ru-RU")) + " px · точки: min/max на пиксель, линии: LTTB";
        var counts = new List<int>(_series.Count);

        if (double.IsFinite(YRange.Min))
        {
            double bottom = PlotBottom(size);
            // Horizontal grid and lap-time labels in the label field
            double span = YRange.Max - YRange.Min;
            double step = YSteps[^1];
            foreach (double st in YSteps)
                if (st / span * (bottom - TopPadding) >= 22) { step = st; break; }
            for (double v = Math.Ceiling(YRange.Min / step) * step; v <= YRange.Max + 1e-9; v += step)
            {
                double y = Math.Round(Y(v, size)) + 0.5;
                dc.DrawLine(GridPen, new Point(ChartTimeAxis.LabelFieldWidth, y), new Point(size.Width, y));
                string label = FormatLapTime(v);
                double w = ChartText.Measure(label, fs, ppd);
                if (y - fs > ly) ChartText.Draw(dc, label, new Point(ChartTimeAxis.LabelFieldWidth - 6 - w, y - fs * 0.7), fs, LabTheme.Muted, ppd);
            }

            for (int k = 0; k < _series.Count; k++)
            {
                var s = _series[k];
                var (laps, avg) = decimated[k];
                var brush = BrushOf(s.Role);
                var dots = new StreamGeometry();
                using (var ctx = dots.Open())
                {
                    foreach (var p in laps)
                    {
                        double x = X(p.T);
                        if (x < ChartTimeAxis.LabelFieldWidth || x > size.Width) continue;
                        double y = Y(p.V, size);
                        ctx.BeginFigure(new Point(x - DotRadius, y), true, true);
                        ctx.ArcTo(new Point(x + DotRadius, y), new Size(DotRadius, DotRadius), 0, false, SweepDirection.Clockwise, true, false);
                        ctx.ArcTo(new Point(x - DotRadius, y), new Size(DotRadius, DotRadius), 0, false, SweepDirection.Clockwise, true, false);
                    }
                }
                dots.Freeze();
                dc.DrawGeometry(brush, null, dots);

                // One geometry per segment: a line never crosses a gap (06 §14.4)
                var pen = LineOf(s.Role);
                int linePoints = 0;
                ChartPoint? lastPoint = null;
                foreach (var seg in avg)
                {
                    if (seg.Count < 2) { linePoints += seg.Count; continue; }
                    var line = new StreamGeometry();
                    using (var ctx = line.Open())
                    {
                        ctx.BeginFigure(new Point(X(seg[0].T), Y(seg[0].V, size)), false, false);
                        for (int i = 1; i < seg.Count; i++) ctx.LineTo(new Point(X(seg[i].T), Y(seg[i].V, size)), true, false);
                    }
                    line.Freeze();
                    dc.DrawGeometry(null, pen, line);
                    linePoints += seg.Count;
                    lastPoint = seg[^1];
                }
                counts.Add(laps.Count + linePoints);

                // End label «#8 1:42.3» (09 §7: ≤ 3 series)
                if (lastPoint is { } lp)
                {
                    double x = X(lp.T);
                    if (x >= ChartTimeAxis.LabelFieldWidth && x <= size.Width)
                    {
                        string text = (string.IsNullOrEmpty(s.CarNumber) ? "" : "#" + s.CarNumber + " ") + FormatLapTime(lp.V);
                        double w = ChartText.Measure(text, fs, ppd);
                        double tx = Math.Min(x + 4, size.Width - w - 2);
                        ChartText.Draw(dc, text, new Point(tx, Y(lp.V, size) - fs * 1.3), fs, LabTheme.Text, ppd);
                    }
                }
            }
        }
        DrawnPointCounts = counts;
        Rendered?.Invoke();
    }
}
