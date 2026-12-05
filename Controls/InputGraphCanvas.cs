using System;
using System.Windows;
using System.Windows.Media;

namespace ApexHUD.Controls;

/// <summary>
/// Rolling input trace (Throttle / Brake / Clutch / ABS bands) over a time window of 1.0 .. 12.0 seconds, with an
/// adjustable translucent backdrop. The x axis is time, not sample count: each sample is placed at its own time, so
/// a source slower or faster than 60 Hz, or frames that never arrived, do not stretch or squeeze the window.
/// </summary>
public sealed class InputGraphCanvas : FrameworkElement
{
    private const int MaxCapacity = 1024; // 12 s at 60 Hz, with headroom for faster sources
    /// <summary>Samples further apart than this are not joined by a line (a drawn ramp would be invented data).</summary>
    internal const double MaxJoinGapSeconds = 0.25;

    private readonly float[] _throttle = new float[MaxCapacity];
    private readonly float[] _brake = new float[MaxCapacity];
    private readonly float[] _clutch = new float[MaxCapacity];
    private readonly bool[] _abs = new bool[MaxCapacity];
    private readonly double[] _time = new double[MaxCapacity];
    private int _head;
    private int _count;
    private double _windowSeconds = 3.5;

    private SolidColorBrush _bgBrush;
    private static readonly Pen GridPen;
    private static readonly Pen ThrottlePen;
    private static readonly Pen BrakePen;
    private static readonly Pen ClutchPen;
    private static readonly SolidColorBrush AbsBandBrush;

    static InputGraphCanvas()
    {
        GridPen = new Pen(new SolidColorBrush(Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF)), 1.0);
        GridPen.Freeze();

        ThrottlePen = new Pen(new SolidColorBrush(Color.FromRgb(0x22, 0xC5, 0x5E)), 2.1)
        {
            LineJoin = PenLineJoin.Round
        };
        ThrottlePen.Freeze();

        BrakePen = new Pen(new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44)), 2.2)
        {
            LineJoin = PenLineJoin.Round
        };
        BrakePen.Freeze();

        ClutchPen = new Pen(new SolidColorBrush(Color.FromRgb(0x38, 0xBD, 0xF8)), 1.5)
        {
            LineJoin = PenLineJoin.Round
        };
        ClutchPen.Freeze();

        AbsBandBrush = new SolidColorBrush(Color.FromArgb(0x42, 0xF5, 0x9E, 0x0B));
        AbsBandBrush.Freeze();
    }

    public InputGraphCanvas()
    {
        _bgBrush = MakeBg(0.45);
        ClipToBounds = true;
        SnapsToDevicePixels = true;
    }

    public bool ShowClutch { get; set; } = true;

    public double WindowSeconds
    {
        get => _windowSeconds;
        set
        {
            double clamped = Math.Clamp(value, 1.0, 12.0);
            if (Math.Abs(clamped - _windowSeconds) > 0.01)
            {
                _windowSeconds = clamped;
                InvalidateVisual();
            }
        }
    }

    public void SetBackdropOpacity(double opacity)
    {
        byte r = 0x0F; // LabTheme cell charcoal
        byte g = 0x0F;
        byte b = 0x11;
        byte a = (byte)Math.Round(Math.Clamp(opacity * 0.72, 0.0, 0.92) * 255.0);
        var br = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        br.Freeze();
        _bgBrush = br;
        InvalidateVisual();
    }

    private static SolidColorBrush MakeBg(double alpha)
    {
        byte a = (byte)Math.Round(Math.Clamp(alpha, 0.0, 0.92) * 255.0);
        var b = new SolidColorBrush(Color.FromArgb(a, 0x08, 0x0B, 0x10));
        b.Freeze();
        return b;
    }

    /// <summary>Samples held (tests).</summary>
    internal int SampleCount => _count;

    /// <summary>
    /// Adds a sample taken at <paramref name="timeSeconds"/> (the sim's session time, or any clock that only moves
    /// forward). The same time again adds nothing (a paused sim repeats its frame); an earlier time — a seek, a new
    /// session, another source — starts a new trace.
    /// </summary>
    public void PushSample(float throttle, float brake, float clutch, bool absActive, double timeSeconds)
    {
        if (!double.IsFinite(timeSeconds)) return;
        if (_count > 0)
        {
            double last = _time[(_head - 1 + MaxCapacity) % MaxCapacity];
            if (timeSeconds == last) return;
            if (timeSeconds < last) ClearBuffers();
        }
        _throttle[_head] = Math.Clamp(throttle, 0f, 1f);
        _brake[_head] = Math.Clamp(brake, 0f, 1f);
        _clutch[_head] = Math.Clamp(clutch, 0f, 1f);
        _abs[_head] = absActive;
        _time[_head] = timeSeconds;
        _head = (_head + 1) % MaxCapacity;
        if (_count < MaxCapacity) _count++;
        InvalidateVisual();
    }

    public void Clear()
    {
        ClearBuffers();
        InvalidateVisual();
    }

    private void ClearBuffers()
    {
        Array.Clear(_throttle);
        Array.Clear(_brake);
        Array.Clear(_clutch);
        Array.Clear(_abs);
        Array.Clear(_time);
        _head = 0;
        _count = 0;
    }

    /// <summary>
    /// The samples on screen, oldest first: those within the window before the newest sample, plus the one just
    /// before it (so the trace reaches the left edge). x = 0 is the window's start, x = 1 the newest sample.
    /// </summary>
    internal int VisibleSamples(Span<(int Index, double X)> into)
    {
        if (_count == 0) return 0;
        int newest = (_head - 1 + MaxCapacity) % MaxCapacity;
        double tNow = _time[newest];
        double t0 = tNow - _windowSeconds;
        int n = 0;
        while (n < _count && n < into.Length)
        {
            int idx = (newest - n + MaxCapacity) % MaxCapacity;
            n++;
            if (_time[idx] < t0) break;
        }
        for (int i = 0; i < n; i++)
        {
            int idx = (newest - (n - 1 - i) + MaxCapacity) % MaxCapacity;
            into[i] = (idx, (_time[idx] - t0) / _windowSeconds);
        }
        return n;
    }

    private readonly (int Index, double X)[] _visible = new (int, double)[MaxCapacity];

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth;
        double h = ActualHeight;
        if (w <= 2 || h <= 2) return;

        dc.DrawRoundedRectangle(_bgBrush, null, new Rect(0, 0, w, h), 3, 3);

        for (int i = 1; i <= 3; i++)
        {
            double gy = Math.Floor(h * (i * 0.25)) + 0.5;
            dc.DrawLine(GridPen, new Point(0, gy), new Point(w, gy));
        }

        int n = VisibleSamples(_visible);
        if (n == 0) return;
        var samples = _visible.AsSpan(0, n);

        double padY = 5.0;
        double usableH = Math.Max(4.0, h - padY * 2.0);

        // ABS: a band from each flagged sample to the next one (a lone last sample gets a thin band)
        for (int i = 0; i < n; i++)
        {
            if (!_abs[samples[i].Index]) continue;
            double x = samples[i].X * w;
            double next = i + 1 < n && _time[samples[i + 1].Index] - _time[samples[i].Index] <= MaxJoinGapSeconds ? samples[i + 1].X * w : x;
            dc.DrawRectangle(AbsBandBrush, null, new Rect(x, 0, Math.Max(1.6, next - x + 0.5), h));
        }

        if (ShowClutch)
            DrawTrace(dc, _clutch, ClutchPen, samples, w, h, padY, usableH, skipIfAllZero: true);
        DrawTrace(dc, _throttle, ThrottlePen, samples, w, h, padY, usableH, skipIfAllZero: false);
        DrawTrace(dc, _brake, BrakePen, samples, w, h, padY, usableH, skipIfAllZero: false);
    }

    private void DrawTrace(
        DrawingContext dc,
        float[] buffer,
        Pen pen,
        ReadOnlySpan<(int Index, double X)> samples,
        double w,
        double h,
        double padY,
        double usableH,
        bool skipIfAllZero)
    {
        if (skipIfAllZero)
        {
            bool any = false;
            foreach (var s in samples)
            {
                if (buffer[s.Index] > 0.01f) { any = true; break; }
            }
            if (!any) return;
        }

        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            for (int i = 0; i < samples.Length; i++)
            {
                int idx = samples[i].Index;
                var p = new Point(samples[i].X * w, (h - padY) - buffer[idx] * usableH);
                // A gap in the data starts a new line instead of a ramp across it
                if (i == 0 || _time[idx] - _time[samples[i - 1].Index] > MaxJoinGapSeconds)
                    ctx.BeginFigure(p, false, false);
                else
                    ctx.LineTo(p, true, false);
            }
        }
        geo.Freeze();
        dc.DrawGeometry(null, pen, geo);
    }
}
