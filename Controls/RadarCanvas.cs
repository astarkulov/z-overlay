using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Media;
using ApexHUD.Core.Telemetry;

namespace ApexHUD.Controls;

/// <summary>
/// Minimal proximity radar. It draws only what is known:
/// - side wings = iRacing's spotter (CarLeftRight); a wing slides along the car only when the spotter's count leaves
///   exactly one car on that side (its along-track offset is then known), otherwise it sits centred;
/// - the rear glow = the nearest car behind in the same lane, by along-track distance (no lateral position);
/// - a dashed chevron = an ESTIMATE (closing speed from the change in distance): a fast car coming from behind or a
///   slow / stopped car ahead. Estimates are always dashed and never filled like a spotter call.
/// No other car is drawn as a 2D shape: the SDK has no lateral positions for other cars.
/// </summary>
public sealed class RadarCanvas : FrameworkElement
{
    private CarProximityState _proximity = CarProximityState.Clear;
    private float _nearestBehindMeters = 999f;
    private float _leftOffset = float.NaN, _rightOffset = float.NaN;
    private RadarApproachKind _approach;
    private float _approachSeconds;

    private static readonly SolidColorBrush PlayerCarBrush;
    private static readonly Pen PlayerCarEdgePen;
    private static readonly Pen EstimatePen;

    static RadarCanvas()
    {
        PlayerCarBrush = new SolidColorBrush(Color.FromRgb(0xFF, 0xFF, 0xFF));
        PlayerCarBrush.Freeze();

        PlayerCarEdgePen = new Pen(new SolidColorBrush(Color.FromArgb(0x55, 0x0B, 0x0E, 0x14)), 0.9);
        PlayerCarEdgePen.Freeze();

        EstimatePen = new Pen(new SolidColorBrush(Color.FromRgb(0xF0, 0xB9, 0x0B)), 2.0)
        {
            DashStyle = new DashStyle(new double[] { 2.2, 1.6 }, 0),
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round
        };
        EstimatePen.Freeze();
    }


    public void SetBackdropOpacity(double opacity)
    {
        // Minimalist floating RaceLab radar has zero heavy disc backdrop — always crystal-clean over track!
        InvalidateVisual();
    }

    public void UpdateRadar(RadarTelemetry radar)
    {
        float left = float.NaN, right = float.NaN;
        foreach (var c in radar.Cars)
        {
            if (c.Side == RadarSide.Left && (float.IsNaN(left) || Math.Abs(c.DistanceMeters) < Math.Abs(left))) left = c.DistanceMeters;
            if (c.Side == RadarSide.Right && (float.IsNaN(right) || Math.Abs(c.DistanceMeters) < Math.Abs(right))) right = c.DistanceMeters;
        }

        // Nothing around and nothing was drawn last frame -> skip the 60 Hz re-render (most of a race)
        bool unchanged = radar.Proximity == _proximity
            && Math.Abs(radar.NearestBehindMeters - _nearestBehindMeters) < 0.05f
            && SameOffset(left, _leftOffset) && SameOffset(right, _rightOffset)
            && radar.Approach == _approach && Math.Abs(radar.ApproachSeconds - _approachSeconds) < 0.05f;

        _proximity = radar.Proximity;
        _nearestBehindMeters = radar.NearestBehindMeters;
        _leftOffset = left;
        _rightOffset = right;
        _approach = radar.Approach;
        _approachSeconds = radar.ApproachSeconds;
        if (!unchanged)
            InvalidateVisual();
    }

    private static bool SameOffset(float a, float b) => float.IsNaN(a) ? float.IsNaN(b) : !float.IsNaN(b) && Math.Abs(a - b) < 0.05f;

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth;
        double h = ActualHeight;
        if (w < 60 || h < 60) return;

        double cx = w * 0.5;
        double cy = h * 0.5;
        double carW = 13.0;
        double carH = 30.0;
        double halfCarW = carW * 0.5;
        double halfCarH = carH * 0.5;

        bool leftWarn = _proximity is CarProximityState.CarLeft or CarProximityState.CarLeftRight or CarProximityState.TwoCarsLeft;
        bool rightWarn = _proximity is CarProximityState.CarRight or CarProximityState.CarLeftRight or CarProximityState.TwoCarsRight;
        bool leftSevere = _proximity is CarProximityState.TwoCarsLeft or CarProximityState.CarLeftRight;
        bool rightSevere = _proximity is CarProximityState.TwoCarsRight or CarProximityState.CarLeftRight;

        // 1) Rear Approaching Dome ("Машина сзади"): soft golden radial half-disc clipped below rival nose
        if (_nearestBehindMeters < 14.0f)
        {
            DrawRearApproachDome(dc, w, h, cx, cy, halfCarH, _nearestBehindMeters);
        }

        // 2) Spotter wings: centred unless the car on that side is known (then they follow its along-track offset)
        if (leftWarn)
        {
            double wingCy = WingCenterY(cy, _leftOffset);
            DrawSideWing(dc, cx - halfCarW, wingCy, carH, wingW: Math.Min(74.0, cx - halfCarW - 4.0), isLeft: true, severe: leftSevere);
        }
        if (rightWarn)
        {
            double wingCy = WingCenterY(cy, _rightOffset);
            DrawSideWing(dc, cx + halfCarW, wingCy, carH, wingW: Math.Min(74.0, w - (cx + halfCarW) - 4.0), isLeft: false, severe: rightSevere);
        }

        // 2b) Estimates: dashed chevrons, more opaque as the time to contact shrinks
        if (_approach == RadarApproachKind.FastCarBehind)
            DrawEstimateChevron(dc, cx, cy + halfCarH + Math.Min(46.0, h * 0.30), pointingUp: true, _approachSeconds);
        else if (_approach == RadarApproachKind.SlowCarAhead)
            DrawEstimateChevron(dc, cx, cy - halfCarH - Math.Min(46.0, h * 0.30), pointingUp: true, _approachSeconds);

        // 3) Tapered Minimalist Crosshair + Front/Rear Bumper Guides (drawn cleanly OVER threat glows)
        double vReach = Math.Min(64.0, h * 0.45);
        double hReach = Math.Min(56.0, w * 0.34);
        double bumperReach = Math.Min(34.0, w * 0.22);

        // Vertical center axis (fades smoothly to transparent at top & bottom tips)
        DrawTaperedVerticalLine(dc, cx, cy - vReach, cy + vReach, thickness: 1.45, peakAlpha: 0xEE);

        // Horizontal center axis
        DrawTaperedHorizontalLine(dc, cx - hReach, cx + hReach, cy, thickness: 1.05, peakAlpha: 0xCC);

        // Front & rear bumper alignment guides (exact RaceLab precision markers)
        DrawTaperedHorizontalLine(dc, cx - bumperReach, cx + bumperReach, cy - halfCarH, thickness: 0.85, peakAlpha: 0x74);
        DrawTaperedHorizontalLine(dc, cx - bumperReach, cx + bumperReach, cy + halfCarH, thickness: 0.85, peakAlpha: 0x74);

        // 4) Pure Crisp White Player Car
        var carRect = new Rect(cx - halfCarW, cy - halfCarH, carW, carH);
        dc.DrawRoundedRectangle(PlayerCarBrush, PlayerCarEdgePen, carRect, 2.2, 2.2);
    }

    private static double WingCenterY(double cy, float offsetMeters)
    {
        if (float.IsNaN(offsetMeters)) return cy; // side occupied, but which car / where is not known
        // Along-track offset: + ahead = higher on screen, − behind = lower
        return cy + Math.Clamp(-offsetMeters * 4.2, -20.0, 20.0);
    }

    /// <summary>Dashed chevron (an estimate). <paramref name="seconds"/> = time to contact: closer = more opaque.</summary>
    private static void DrawEstimateChevron(DrawingContext dc, double cx, double tipY, bool pointingUp, float seconds)
    {
        double urgency = Math.Clamp(1.0 - seconds / 3.0, 0.25, 1.0);
        double half = 13.0, depth = 7.0;
        double dir = pointingUp ? 1.0 : -1.0;
        var g = new StreamGeometry();
        using (var ctx = g.Open())
        {
            for (int k = 0; k < 2; k++)
            {
                double y = tipY + dir * k * 7.0;
                ctx.BeginFigure(new Point(cx - half, y + dir * depth), false, false);
                ctx.LineTo(new Point(cx, y), true, true);
                ctx.LineTo(new Point(cx + half, y + dir * depth), true, true);
            }
        }
        g.Freeze();
        dc.PushOpacity(urgency);
        dc.DrawGeometry(null, EstimatePen, g);
        dc.Pop();
    }

    private static void DrawSideWing(DrawingContext dc, double innerX, double wingCy, double wingH, double wingW, bool isLeft, bool severe)
    {
        if (wingW <= 6) return;

        // Vibrant RaceLab crimson red (slightly brighter/hotter for 3-wide / 2-cars)
        byte r = severe ? (byte)0xF0 : (byte)0xDC;
        byte g = severe ? (byte)0x26 : (byte)0x24;
        byte b = severe ? (byte)0x32 : (byte)0x24;
        byte peakA = severe ? (byte)0xEB : (byte)0xDC;
        byte midA = severe ? (byte)0xB8 : (byte)0xA4;

        var startPt = isLeft ? new Point(1, 0.5) : new Point(0, 0.5);
        var endPt = isLeft ? new Point(0, 0.5) : new Point(1, 0.5);

        var grad = new LinearGradientBrush
        {
            StartPoint = startPt,
            EndPoint = endPt
        };
        grad.GradientStops.Add(new GradientStop(Color.FromArgb(peakA, r, g, b), 0.00));
        grad.GradientStops.Add(new GradientStop(Color.FromArgb(midA, r, g, b), 0.52));
        grad.GradientStops.Add(new GradientStop(Color.FromArgb(0x38, r, g, b), 0.80));
        grad.GradientStops.Add(new GradientStop(Color.FromArgb(0x00, r, g, b), 1.00));

        double leftX = isLeft ? innerX - wingW : innerX;
        var rect = new Rect(leftX, wingCy - wingH * 0.5, wingW, wingH);
        dc.DrawRectangle(grad, null, rect);
    }

    private void DrawRearApproachDome(DrawingContext dc, double w, double h, double cx, double cy, double halfCarH, float distMeters)
    {
        // Closeness factor 0 (14m away) -> 1 (<=2m away)
        double closeness = Math.Clamp(1.0 - (distMeters - 1.8) / 12.2, 0.0, 1.0);

        // Flat top cutoff rises smoothly toward the rear bumper as rival approaches
        double maxGapPx = Math.Min(36.0, h * 0.24);
        double minGapPx = 4.0;
        double topY = cy + halfCarH + minGapPx + (1.0 - closeness) * (maxGapPx - minGapPx);

        // Signature iRacing Gold (#F2B830) shifting gently toward warm amber-orange at < 3.5m
        double dangerBlend = Math.Clamp((4.0 - distMeters) / 2.5, 0.0, 1.0);
        byte r0 = 0xF0, g0 = 0xB9, b0 = 0x0B; // LabTheme.Gold
        byte r = (byte)Math.Round(r0 + (0xF9 - r0) * dangerBlend);
        byte g = (byte)Math.Round(g0 + (0x5E - g0) * dangerBlend);
        byte b = (byte)Math.Round(b0 + (0x16 - b0) * dangerBlend);

        byte peakA = (byte)Math.Round((0.36 + 0.48 * closeness) * 255.0);
        byte midA = (byte)Math.Round(peakA * 0.56);

        double rx = 52.0 + 20.0 * closeness;
        double ry = 36.0 + 18.0 * closeness;

        var radial = new RadialGradientBrush
        {
            GradientOrigin = new Point(0.5, 0.0),
            Center = new Point(0.5, 0.0),
            RadiusX = 0.5,
            RadiusY = 1.0
        };
        radial.GradientStops.Add(new GradientStop(Color.FromArgb(peakA, r, g, b), 0.00));
        radial.GradientStops.Add(new GradientStop(Color.FromArgb(midA, r, g, b), 0.48));
        radial.GradientStops.Add(new GradientStop(Color.FromArgb(0x00, r, g, b), 1.00));

        // Clip cleanly at the exact flat horizontal top cutoff line (RaceLab signature!)
        dc.PushClip(new RectangleGeometry(new Rect(0, topY, w, Math.Max(0, h - topY))));
        dc.DrawRectangle(radial, null, new Rect(cx - rx, topY, rx * 2.0, ry));
        dc.Pop();
    }

    private static void DrawTaperedVerticalLine(DrawingContext dc, double x, double y1, double y2, double thickness, byte peakAlpha)
    {
        var grad = new LinearGradientBrush
        {
            StartPoint = new Point(0.5, 0),
            EndPoint = new Point(0.5, 1)
        };
        grad.GradientStops.Add(new GradientStop(Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 0.00));
        grad.GradientStops.Add(new GradientStop(Color.FromArgb(peakAlpha, 0xFF, 0xFF, 0xFF), 0.24));
        grad.GradientStops.Add(new GradientStop(Color.FromArgb(peakAlpha, 0xFF, 0xFF, 0xFF), 0.76));
        grad.GradientStops.Add(new GradientStop(Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 1.00));
        dc.DrawRectangle(grad, null, new Rect(x - thickness * 0.5, y1, thickness, Math.Max(0, y2 - y1)));
    }

    private static void DrawTaperedHorizontalLine(DrawingContext dc, double x1, double x2, double y, double thickness, byte peakAlpha)
    {
        var grad = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0.5),
            EndPoint = new Point(1, 0.5)
        };
        grad.GradientStops.Add(new GradientStop(Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 0.00));
        grad.GradientStops.Add(new GradientStop(Color.FromArgb(peakAlpha, 0xFF, 0xFF, 0xFF), 0.24));
        grad.GradientStops.Add(new GradientStop(Color.FromArgb(peakAlpha, 0xFF, 0xFF, 0xFF), 0.76));
        grad.GradientStops.Add(new GradientStop(Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 1.00));
        dc.DrawRectangle(grad, null, new Rect(x1, y - thickness * 0.5, Math.Max(0, x2 - x1), thickness));
    }
}
