using System.Collections.Immutable;
using System.Windows;
using System.Windows.Media;
using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.Theme;

namespace ApexHUD.Windows.RaceControl.Controls.Charts;

/// <summary>Tyre sign under a pit mark (09 §6.8).</summary>
public enum TyreMark : byte
{
    /// <summary>«?» — the visit was not observed (no mark, no SDK data): «не видели ≠ не делали» (04 §6.2).</summary>
    Unknown = 0,
    /// <summary>Square filled <c>Manual</c> — changed, by a Pit Wall mark ✎.</summary>
    ChangedManual = 1,
    /// <summary>Square outlined <c>Manual</c> — not changed, by a mark ✎.</summary>
    NotChangedManual = 2,
    /// <summary>Square filled grey — own car, by SDK data.</summary>
    OwnSdk = 3,
    /// <summary>Outline with «?» — only «поднимали» or a partial mark: possibly changed (07 §5.4).</summary>
    Possibly = 4,
}

/// <summary>
/// An observed piece of a stint bar. A stint that spans an observation gap is drawn as several pieces with the same
/// <see cref="StintNumber"/>; the gap between them has no bar (05 §7.3, DL-027).
/// </summary>
public readonly record struct StintBar(int StintNumber, double Start, double End, CoverageFlags Coverage, string Initials, bool Open)
{
    public double Duration => End - Start;
}

/// <summary>
/// A pit mark: only from an observed visit (<see cref="PitVisit"/>), never from a stint boundary — a stint split by a
/// gap has no pit mark (DL-027). <see cref="ServiceUnknown"/>: what was done is unknown (visit kind or end unknown,
/// tyres «?»).
/// </summary>
public readonly record struct PitMarker(
    int VisitNumber, double Time, double EndTime, VisitKind Kind, VisitEnd End, bool DriverChange, TyreMark Tyres, bool ServiceUnknown)
{
    /// <summary>The visit is still open: drawn as a gold block up to «сейчас» (09 §6.8).</summary>
    public bool InProgress => End == VisitEnd.Open;
}

/// <summary>A driver change on the lane: the triangle over a pit mark, or alone when no visit explains it.</summary>
public readonly record struct DriverChangeMark(double Time, int DriverId, bool AtVisit);

/// <summary>«?» of service uncertainty on a lane (DL-027): fuel, tyres, repairs in a gap are not known either way.</summary>
public readonly record struct UnknownServiceMark(double Time, string Reason);

/// <summary>One lane of the stint timeline (S-06, 10 §3): one team, its stints, pits, driver changes and signs.</summary>
public sealed record StintLane
{
    public required int EntryId { get; init; }
    public string CarNumber { get; init; } = "";
    public string TeamName { get; init; } = "";
    public string ClassName { get; init; } = "";
    public bool IsOwn { get; init; }
    public bool IsSelected { get; init; }
    public bool IsWatched { get; init; }
    public ImmutableArray<StintBar> Bars { get; init; } = ImmutableArray<StintBar>.Empty;
    public ImmutableArray<PitMarker> Pits { get; init; } = ImmutableArray<PitMarker>.Empty;
    public ImmutableArray<DriverChangeMark> DriverChanges { get; init; } = ImmutableArray<DriverChangeMark>.Empty;
    public ImmutableArray<UnknownServiceMark> UnknownService { get; init; } = ImmutableArray<UnknownServiceMark>.Empty;
    /// <summary>First observed time of the lane, NaN when nothing is known.</summary>
    public double Start { get; init; } = double.NaN;
    /// <summary>«Сейчас», or the last seen time of a car that left or finished.</summary>
    public double End { get; init; } = double.NaN;

    /// <summary>Lane caption in the label field: «#17 Team».</summary>
    public string Caption => (IsWatched ? "★ " : "") + (string.IsNullOrEmpty(CarNumber) ? "" : "#" + CarNumber + " ") + TeamName;
}

/// <summary>
/// Builds a <see cref="StintLane"/> from history (S-06, 09 §6.8). Pure: same inputs, same lane. Three notions stay
/// apart (05 §7.3, DL-027):
/// <list type="bullet">
/// <item>observation gap — a range without data: bars are cut by it, nothing is drawn inside;</item>
/// <item>stint boundary — from the reducer: a stint that ended at a gap has no pit mark, because a pit mark comes only
/// from a <see cref="PitVisit"/>;</item>
/// <item>service uncertainty — «?» at the gap and on tyres of visits that were not observed.</item>
/// </list>
/// </summary>
public static class StintLaneBuilder
{
    /// <summary>A spell start this close after a visit with a driver change is that change (SessionInfo lag, LV-06), s.</summary>
    public const double DriverChangeMatchSeconds = 180;

    public static StintLane Build(
        RaceHistoryState history, EntryHistory entry, IReadOnlyList<GapBand> gaps, double now,
        bool isOwn = false, bool isSelected = false, bool isWatched = false)
    {
        double laneEnd = entry.Status is EntryStatus.Left or EntryStatus.Finished && double.IsFinite(entry.LastSeenSessionTime)
            ? entry.LastSeenSessionTime
            : now;

        // Stint bars, cut by observation gaps
        var bars = ImmutableArray.CreateBuilder<StintBar>();
        var stints = entry.Stints;
        double prevEnd = double.NaN;
        for (int i = 0; i < stints.Count; i++)
        {
            var s = stints[i];
            double start = s.StartTime;
            if (!double.IsFinite(start))
                start = i == 0 ? FirstFinite(entry.Coverage.StartSessionTime, entry.FirstSeenSessionTime) : prevEnd;
            bool last = i == stints.Count - 1;
            double end = s.EndTime;
            // Open: no end visit, no end time, no «end unknown» (as the stint reducer defines it)
            bool open = last && s.EndVisit == 0 && !double.IsFinite(s.EndTime) && (s.Coverage & CoverageFlags.PartialEnd) == 0;
            if (!double.IsFinite(end) && s.EndVisit > 0)
            {
                // Entry of the ending visit not seen: the first known moment of that visit
                var v = VisitByNumber(entry, s.EndVisit);
                if (v != null) end = FirstFinite(v.EntryTime, v.StallStart, v.ExitTime);
            }
            if (!double.IsFinite(end))
                end = last ? laneEnd : stints[i + 1].StartTime;
            prevEnd = end;
            if (!double.IsFinite(start) || !double.IsFinite(end) || !(end > start)) continue;
            string initials = Initials(history, s);
            foreach (var piece in TimelineGaps.Observed(start, end, gaps))
                bars.Add(new StintBar(s.StintNumber, piece.From, piece.To, s.Coverage, initials, open && piece.To >= end));
        }

        // Pit marks: observed visits only
        var pits = ImmutableArray.CreateBuilder<PitMarker>();
        foreach (var v in entry.Visits)
        {
            double t = FirstFinite(v.EntryTime, v.StallStart, v.ExitTime);
            if (!double.IsFinite(t)) continue;
            double endT = double.IsFinite(v.ExitTime) ? v.ExitTime : v.End == VisitEnd.Open ? Math.Max(t, now) : double.NaN;
            bool driverChange = v.DriverBefore >= 0 && v.DriverAfter >= 0 && v.DriverBefore != v.DriverAfter;
            var tyres = TyresOf(entry, v.VisitNumber);
            bool serviceUnknown = v.Kind == VisitKind.Unknown || v.End == VisitEnd.EndUnknown || tyres is TyreMark.Unknown or TyreMark.Possibly;
            pits.Add(new PitMarker(v.VisitNumber, t, endT, v.Kind, v.End, driverChange, tyres, serviceUnknown));
        }

        // Driver changes: over a visit, or alone when no visit explains the spell
        var changes = ImmutableArray.CreateBuilder<DriverChangeMark>();
        foreach (var p in pits)
            if (p.DriverChange)
            {
                var v = entry.Visits.First(x => x.VisitNumber == p.VisitNumber);
                changes.Add(new DriverChangeMark(p.Time, v.DriverAfter, true));
            }
        for (int k = 1; k < entry.DriverSpells.Count; k++)
        {
            var spell = entry.DriverSpells[k];
            if (!double.IsFinite(spell.StartTime)) continue;
            bool explained = false;
            foreach (var p in pits)
            {
                if (!p.DriverChange) continue;
                double hi = (double.IsFinite(p.EndTime) ? p.EndTime : p.Time) + DriverChangeMatchSeconds;
                if (spell.StartTime >= p.Time - 1 && spell.StartTime <= hi) { explained = true; break; }
            }
            if (!explained) changes.Add(new DriverChangeMark(spell.StartTime, spell.DriverId, false));
        }

        double laneStart = bars.Count > 0 ? bars[0].Start : FirstFinite(entry.Coverage.StartSessionTime, entry.FirstSeenSessionTime);

        // Service uncertainty: every gap inside the lane's life, unless a visit with unknown service already covers it
        var unknown = ImmutableArray.CreateBuilder<UnknownServiceMark>();
        if (stints.Count > 0 && (stints[0].Coverage & CoverageFlags.PartialStart) != 0 && bars.Count > 0)
            unknown.Add(new UnknownServiceMark(bars[0].Start, "шины и топливо до начала истории неизвестны"));
        foreach (var g in gaps)
        {
            if (g.IsHistoryStart) continue;
            if (!(g.To > laneStart) || !(g.From < laneEnd)) continue;
            bool covered = false;
            foreach (var p in pits)
            {
                if (!p.ServiceUnknown) continue;
                double pEnd = double.IsFinite(p.EndTime) ? p.EndTime : double.PositiveInfinity;
                if (p.Time <= g.To && pEnd >= g.From) { covered = true; break; }
            }
            if (covered) continue;
            double at = double.IsFinite(g.To) && g.To <= laneEnd ? g.To : g.From;
            if (unknown.Any(u => Math.Abs(u.Time - at) < 1)) continue;
            unknown.Add(new UnknownServiceMark(at, "обслуживание в разрыве неизвестно: " + TimelineGaps.FormatDuration(g.Duration)));
        }

        return new StintLane
        {
            EntryId = entry.EntryId,
            CarNumber = entry.Identity.CarNumber,
            TeamName = entry.Identity.TeamName,
            ClassName = entry.Identity.ClassName,
            IsOwn = isOwn,
            IsSelected = isSelected,
            IsWatched = isWatched,
            Bars = bars.ToImmutable(),
            Pits = pits.ToImmutable(),
            DriverChanges = changes.ToImmutable(),
            UnknownService = unknown.ToImmutable(),
            Start = laneStart,
            End = laneEnd,
        };
    }

    /// <summary>
    /// Tyre sign of a visit from the tyre history (05 §6.2): no outcome → «?»; SDK-backed (own car) → grey; marks →
    /// changed if any wheel changed, not changed only if all four are confirmed, otherwise possibly.
    /// </summary>
    public static TyreMark TyresOf(EntryHistory entry, int visitNumber)
    {
        TireVisitOutcome? found = null;
        foreach (var o in entry.Tires.Visits)
            if (o.VisitNumber == visitNumber) found = o;
        if (found is not { } t) return TyreMark.Unknown;
        TyreChangeOutcome[] w = [t.FrontLeft, t.FrontRight, t.RearLeft, t.RearRight];
        if (w.All(x => x == TyreChangeOutcome.Unknown)) return TyreMark.Unknown;
        if (t.Origin is ValueOrigin.Measured or ValueOrigin.Observed or ValueOrigin.Computed) return TyreMark.OwnSdk;
        if (w.Any(x => x == TyreChangeOutcome.Changed)) return TyreMark.ChangedManual;
        if (w.All(x => x == TyreChangeOutcome.NotChanged)) return TyreMark.NotChangedManual;
        return TyreMark.Possibly;
    }

    private static PitVisit? VisitByNumber(EntryHistory entry, int visitNumber)
    {
        foreach (var v in entry.Visits)
            if (v.VisitNumber == visitNumber) return v;
        return null;
    }

    private static string Initials(RaceHistoryState history, StintRecord s)
    {
        if (s.DriverIds.IsEmpty) return "";
        int id = s.DriverIds[0];
        return id >= 0 && id < history.Drivers.Length ? history.Drivers[id].Identity.Abbreviation : "";
    }

    private static double FirstFinite(params double[] values)
    {
        foreach (var v in values)
            if (double.IsFinite(v)) return v;
        return double.NaN;
    }
}

/// <summary>
/// Stint lanes on the shared time axis (S-06, 09 §6.8): bars with the driver's initials (≥ 24 px), pit marks (2 px),
/// driver-change triangles, tyre squares, «?» of unknown service, hatched observation gaps and FCY. The pit in
/// progress is a gold block at «сейчас» (live layer, 4 Hz). Lane height 14 px («Стратег») or 18 px («Анализ»).
/// Brushes, pens and geometries are frozen. Text sizes follow <see cref="ChartSurface.LabelFontSize"/> (UX-07).
/// </summary>
public sealed class StintBars : ChartSurface
{
    public const double TopPadding = 4;

    /// <summary>Room above a bar for the driver-change triangle, px.</summary>
    public const double TriangleRow = 7;

    /// <summary>Lane caption field is cut to this width (the label field minus padding), px.</summary>
    public const double CaptionWidth = ChartTimeAxis.LabelFieldWidth - 12;

    /// <summary>Signs of the lanes (09 §6.8), shown in the label field (10 §3).</summary>
    public const string Legend = "▮ пит ▲ пилот ■ шины ✎ ? неизв.";

    private static readonly Brush OwnFill = LabTheme.PlayerRow;
    private static readonly Pen OwnStroke = Frozen(new Pen(LabTheme.Gold, 1));
    private static readonly Brush SelectedFill = LabWorkspace.LaneSelected;
    private static readonly Pen SelectedStroke = Frozen(new Pen(LabWorkspace.SeriesA, 1));
    private static readonly Brush OtherFill = LabWorkspace.LaneFill;
    private static readonly Pen OtherStroke = Frozen(new Pen(LabWorkspace.LaneStroke, 1));
    private static readonly Brush PitBrush = LabWorkspace.TextSecondary;
    private static readonly Brush TriangleBrush = LabTheme.Text;
    private static readonly Pen ManualPen = Frozen(new Pen(LabWorkspace.Manual, 1));
    private static readonly Brush SdkTyreBrush = LabTheme.Muted;
    private static readonly Brush InProgressBrush = LabTheme.Gold;

    private IReadOnlyList<StintLane> _lanes = Array.Empty<StintLane>();
    private IReadOnlyList<GapBand> _gaps = Array.Empty<GapBand>();
    private IReadOnlyList<FlagPeriod> _flags = Array.Empty<FlagPeriod>();
    private double _laneHeight = 14;
    private int? _hover;

    public StintBars()
    {
        PlotClicked += (_, y) =>
        {
            int i = LaneAt(y);
            if (i >= 0) LaneClicked?.Invoke(_lanes[i].EntryId);
        };
    }

    /// <summary>A click on a lane: select that team (10 §6.2).</summary>
    public event Action<int>? LaneClicked;

    /// <summary>The mouse is over a lane (EntryId) or left the lanes (null): hover highlight (10 §6.2).</summary>
    public event Action<int?>? LaneHovered;

    public IReadOnlyList<StintLane> Lanes => _lanes;

    public IReadOnlyList<GapBand> Gaps => _gaps;

    /// <summary>14 px in «Стратег», 18 px in «Анализ» (09 §6.8).</summary>
    public double LaneHeight
    {
        get => _laneHeight;
        set
        {
            double v = double.IsFinite(value) ? Math.Clamp(value, 10, 40) : 14;
            if (v.Equals(_laneHeight)) return;
            _laneHeight = v;
            InvalidateMeasure();
            Invalidate(ChartLayers.All);
        }
    }

    /// <summary>Hovered team: its lane gets the hover background (no data is rebuilt).</summary>
    public int? HoverEntryId
    {
        get => _hover;
        set
        {
            if (value == _hover) return;
            _hover = value;
            Invalidate(ChartLayers.Background);
        }
    }

    /// <summary>Vertical pitch of a lane: triangle row, bar, tyre row with its «?».</summary>
    public double LanePitch => TriangleRow + _laneHeight + 2 + Math.Ceiling(LabelFontSize * 1.3);

    /// <summary>Height of the axis label row under the lanes.</summary>
    public double AxisLabelHeight => Math.Ceiling(LabelFontSize * 1.5) + 4;

    /// <summary>New lanes and bands (on a new history version, ≤ 1 Hz).</summary>
    public void SetData(IReadOnlyList<StintLane> lanes, IReadOnlyList<GapBand> gaps, IReadOnlyList<FlagPeriod> flags)
    {
        bool countChanged = lanes.Count != _lanes.Count;
        _lanes = lanes;
        _gaps = gaps;
        _flags = flags;
        if (countChanged) InvalidateMeasure();
        Invalidate(ChartLayers.Background | ChartLayers.Series | ChartLayers.Live);
    }

    /// <summary>Index of the lane at <paramref name="y"/>, −1 outside.</summary>
    public int LaneAt(double y)
    {
        if (y < TopPadding) return -1;
        int i = (int)Math.Floor((y - TopPadding) / LanePitch);
        return i >= 0 && i < _lanes.Count ? i : -1;
    }

    /// <summary>Top of the bar of lane <paramref name="lane"/>.</summary>
    public double BarTop(int lane) => TopPadding + lane * LanePitch + TriangleRow;

    /// <summary>Bottom of the last lane (the axis label row starts here).</summary>
    public double LanesHeight => TopPadding + _lanes.Count * LanePitch;

    protected override Size MeasureOverride(Size availableSize)
    {
        double h = LanesHeight + AxisLabelHeight;
        double w = double.IsInfinity(availableSize.Width) ? ChartTimeAxis.LabelFieldWidth + 200 : availableSize.Width;
        return new Size(w, h);
    }

    protected override void OnMouseMove(System.Windows.Input.MouseEventArgs e)
    {
        base.OnMouseMove(e);
        int i = LaneAt(e.GetPosition(this).Y);
        LaneHovered?.Invoke(i >= 0 ? _lanes[i].EntryId : null);
    }

    protected override void OnMouseLeave(System.Windows.Input.MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        LaneHovered?.Invoke(null);
    }

    protected override void RenderBackground(DrawingContext dc, Size size, double ppd)
    {
        var axis = Axis;
        for (int i = 0; i < _lanes.Count; i++)
        {
            var lane = _lanes[i];
            double top = TopPadding + i * LanePitch;
            Brush? bg = lane.IsOwn ? LabWorkspace.LaneOwnBg
                : lane.IsSelected ? LabWorkspace.Selected
                : lane.EntryId == _hover ? LabWorkspace.Hover
                : null;
            if (bg != null) dc.DrawRectangle(bg, null, new Rect(0, top, size.Width, LanePitch));
        }
        if (axis is not { HasRange: true }) return;
        DrawBands(dc, _gaps, _flags, 0, LanesHeight);

        // Axis labels under the lanes (tabular digits); the legend of lane signs in the label field (10 §3)
        double y = LanesHeight + 1;
        dc.DrawLine(GridPen, new Point(ChartTimeAxis.LabelFieldWidth, y), new Point(size.Width, y));
        foreach (var (t, label) in axis.Ticks(PlotWidth))
        {
            double x = X(t);
            if (x < ChartTimeAxis.LabelFieldWidth || x > size.Width - 20) continue;
            ChartText.Draw(dc, label, new Point(x + 2, y + 1), LabelFontSize, LabTheme.Muted, ppd);
        }
        string left = axis.Mode == TimeAxisMode.Laps ? axis.LapReferenceCaption : Legend;
        ChartText.Draw(dc, Fit(left, CaptionWidth, LabelFontSize, ppd), new Point(6, y + 1), LabelFontSize, LabTheme.Muted, ppd);
    }

    protected override void RenderSeries(DrawingContext dc, Size size, double ppd)
    {
        var axis = Axis;
        double fs = LabelFontSize;
        for (int i = 0; i < _lanes.Count; i++)
        {
            var lane = _lanes[i];
            double barTop = BarTop(i);

            // Label field: caption, cut to the field
            var captionBrush = lane.IsOwn ? LabTheme.GoldText : lane.IsSelected ? LabTheme.Text : LabWorkspace.TextSecondary;
            ChartText.Draw(dc, Fit(lane.Caption, CaptionWidth, fs, ppd), new Point(6, barTop + (_laneHeight - fs * 1.2) / 2), fs, captionBrush, ppd);

            if (axis is not { HasRange: true }) continue;
            var (fill, stroke) = lane.IsOwn ? (OwnFill, OwnStroke) : lane.IsSelected ? (SelectedFill, SelectedStroke) : (OtherFill, OtherStroke);
            foreach (var bar in lane.Bars)
            {
                if (!(bar.End > axis.Start) || !(bar.Start < axis.End)) continue;
                double x0 = XClamped(bar.Start), x1 = XClamped(bar.End);
                if (x1 - x0 < 0.5) continue;
                dc.DrawRectangle(fill, stroke, new Rect(x0 + 0.5, barTop + 0.5, Math.Max(0.5, x1 - x0 - 1), _laneHeight - 1));
                if (x1 - x0 >= 24 && !string.IsNullOrEmpty(bar.Initials))
                    ChartText.Draw(dc, Fit(bar.Initials, x1 - x0 - 6, fs, ppd), new Point(x0 + 4, barTop + (_laneHeight - fs * 1.2) / 2), fs,
                        lane.IsOwn ? LabTheme.GoldText : LabTheme.Text, ppd);
            }

            var triangles = new StreamGeometry();
            using (var ctx = triangles.Open())
            {
                foreach (var dcm in lane.DriverChanges)
                {
                    double x = X(dcm.Time);
                    if (!InPlot(x, size)) continue;
                    ctx.BeginFigure(new Point(x - 3.5, barTop - TriangleRow + 1), true, true);
                    ctx.LineTo(new Point(x + 3.5, barTop - TriangleRow + 1), true, false);
                    ctx.LineTo(new Point(x, barTop - 1), true, false);
                }
            }
            triangles.Freeze();
            dc.DrawGeometry(TriangleBrush, null, triangles);

            double signTop = barTop + _laneHeight + 1.5;
            foreach (var p in lane.Pits)
            {
                if (p.InProgress) continue; // live layer
                double x = X(p.Time);
                if (!InPlot(x, size)) continue;
                dc.DrawRectangle(PitBrush, null, new Rect(Math.Round(x) - 1, barTop, 2, _laneHeight));
                var sq = new Rect(Math.Round(x) - 3, signTop, 6, 6);
                switch (p.Tyres)
                {
                    case TyreMark.ChangedManual: dc.DrawRectangle(LabWorkspace.Manual, null, sq); break;
                    case TyreMark.NotChangedManual: dc.DrawRectangle(null, ManualPen, new Rect(sq.X + 0.5, sq.Y + 0.5, 5, 5)); break;
                    case TyreMark.OwnSdk: dc.DrawRectangle(SdkTyreBrush, null, sq); break;
                    case TyreMark.Possibly:
                        dc.DrawRectangle(null, ManualPen, new Rect(sq.X + 0.5, sq.Y + 0.5, 5, 5));
                        ChartText.Draw(dc, "?", new Point(sq.Right + 1, signTop - 2), fs, LabWorkspace.ManualText, ppd);
                        break;
                    default: ChartText.Draw(dc, "?", new Point(sq.X, signTop - 2), fs, LabWorkspace.TextSecondary, ppd); break;
                }
            }

            foreach (var u in lane.UnknownService)
            {
                double x = X(u.Time);
                if (!InPlot(x, size)) continue;
                ChartText.Draw(dc, "?", new Point(x + 2, signTop - 2), fs, LabWorkspace.Warning, ppd);
            }
        }
    }

    protected override void RenderLive(DrawingContext dc, Size size, double ppd)
    {
        var axis = Axis;
        if (axis is { HasRange: true })
            for (int i = 0; i < _lanes.Count; i++)
                foreach (var p in _lanes[i].Pits)
                {
                    if (!p.InProgress) continue;
                    double end = double.IsFinite(axis.LiveEdge) ? Math.Max(axis.LiveEdge, p.Time) : p.Time;
                    double x0 = XClamped(p.Time), x1 = XClamped(end);
                    dc.DrawRectangle(InProgressBrush, null, new Rect(x0, BarTop(i), Math.Max(2, x1 - x0), _laneHeight));
                }
        base.RenderLive(dc, size, ppd);
    }

    private static bool InPlot(double x, Size size) => double.IsFinite(x) && x >= ChartTimeAxis.LabelFieldWidth && x <= size.Width;

    /// <summary>The text, or its longest prefix with «…» that fits <paramref name="width"/>.</summary>
    public static string Fit(string text, double width, double fontSize, double ppd)
    {
        if (string.IsNullOrEmpty(text) || ChartText.Measure(text, fontSize, ppd) <= width) return text;
        for (int n = text.Length - 1; n > 0; n--)
        {
            string s = text[..n].TrimEnd() + "…";
            if (ChartText.Measure(s, fontSize, ppd) <= width) return s;
        }
        return "";
    }
}
