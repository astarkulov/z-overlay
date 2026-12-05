using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using ApexHUD.Controls;
using ApexHUD.Core.Settings;
using ApexHUD.Core.Telemetry;
using ApexHUD.Core.Telemetry.Engines;
using ApexHUD.Core.Theme;

namespace ApexHUD.Windows;

/// <summary>
/// Multiclass Standings (Lab design): header bar (track / session clock / lap), caption row, per-class head
/// with slanted class stripe + SOF + car count, and pooled driver rows (dark position cell, ▲▼ positions
/// gained, car number, driver + PIT tag, tyre, white iRating chip with projected ±iR, gap, last/best lap,
/// pit stops). Rows are reused (zero-GC pool) and animate on the GPU: overtake slide, gain/loss flash,
/// purple flash on a new class-best lap. The player's class is always shown, and the player is always
/// visible in it even when outside the top N.
/// </summary>
public sealed class StandingsWindow : OverlayWindowBase
{
    private const int MaxClassesShown = 3;
    private const int OtherClassRows = 3;
    private const double RowGap = 2;

    private readonly Border _card;
    private readonly StackPanel _root;
    private readonly Grid _header;
    private readonly Grid _legendGrid;
    private readonly StackPanel _bodyPanel;
    private readonly TextBlock _emptyText;
    private readonly TextBlock _trackVal, _sessCap, _sessVal, _lapCap, _lapVal;

    private FontFamily _uiFont = new("Bahnschrift, Segoe UI");
    private FontFamily _monoFont = new("Bahnschrift, Consolas");
    private SolidColorBrush _rowA = LabTheme.Rgb(LabTheme.RowR, LabTheme.RowG, LabTheme.RowB, 0.9);
    private SolidColorBrush _rowB = LabTheme.Rgb(LabTheme.Row2R, LabTheme.Row2G, LabTheme.Row2B, 0.9);
    private SolidColorBrush _classHeadBg = LabTheme.Rgb(LabTheme.PanelR, LabTheme.PanelG, LabTheme.PanelB, 0.9);

    // Reusable pooled visuals & animation state
    private readonly Dictionary<int, DriverRowVisual> _rowCache = new();
    private readonly Dictionary<int, ClassHeadVisual> _classCache = new();
    private readonly List<int> _lastLayoutKeys = new();
    private readonly Dictionary<int, int> _prevRowSlot = new();
    private readonly Dictionary<int, int> _prevClassId = new();
    private readonly Dictionary<int, int> _prevClassPos = new();
    private readonly Dictionary<int, (int CarIdx, float BestLap)> _prevClassFastest = new();
    private bool _hasAnimatedBaseline;
    private string _lastSessionType = "";
    private int _renderTick;
    private bool _lastIsRaceSession = true;

    // Animation flash brushes
    private static readonly SolidColorBrush FlashGainBg = FormatHelpers.GetFrozenBrush("#4A22C55E");
    private static readonly SolidColorBrush FlashGainEdge = FormatHelpers.GetFrozenBrush("#FF3DDC84");
    private static readonly SolidColorBrush FlashLossBg = FormatHelpers.GetFrozenBrush("#44EF4444");
    private static readonly SolidColorBrush FlashLossEdge = FormatHelpers.GetFrozenBrush("#FFFF4D5E");
    private static readonly SolidColorBrush FlashPurpleBg = FormatHelpers.GetFrozenBrush("#5EB04CFF");
    private static readonly SolidColorBrush FlashPurpleEdge = FormatHelpers.GetFrozenBrush("#FFC86BFF");

    private static readonly CubicEase SlideEase = CreateEase<CubicEase>(EasingMode.EaseOut);
    private static readonly QuadraticEase FlashEase = CreateEase<QuadraticEase>(EasingMode.EaseOut);

    private static T CreateEase<T>(EasingMode mode) where T : EasingFunctionBase, new()
    {
        var e = new T { EasingMode = mode };
        e.Freeze();
        return e;
    }

    // Column indices (all SharedSizeGroup "Auto" columns, so hidden content collapses the column)
    private const int ColPos = 0, ColDelta = 1, ColStripe = 2, ColNum = 3, ColBrand = 4, ColName = 5,
        ColTire = 6, ColIr = 7, ColGap = 8, ColLap = 9, ColPit = 10, ColCount = 11;

    private sealed class ClassHeadVisual
    {
        public Border Container = null!;
        public Border Stripe = null!;
        public TextBlock NameText = null!;
        public TextBlock MetaText = null!;
    }

    private sealed class DriverRowVisual
    {
        public Border Container = null!;
        public TranslateTransform SlideTransform = null!;
        public Grid RowGrid = null!;
        public Border FlashOverlay = null!;
        public Border FlashEdge = null!;

        public Border PosCell = null!;
        public TextBlock PosText = null!;
        public TextBlock PosDeltaText = null!;
        public Border Stripe = null!;
        public TextBlock CarNumText = null!;
        public CarBrandIcon BrandIcon = null!;
        public TextBlock NameText = null!;
        public Border Tag = null!;
        public TextBlock TagText = null!;
        public Border TirePill = null!;
        public TextBlock TireText = null!;
        public Border IrChip = null!;
        public TextBlock IrText = null!;
        public TextBlock IrDeltaText = null!;
        public TextBlock GapText = null!;
        public StackPanel LapPanel = null!;
        public HudMetricIcon FastestBolt = null!;
        public TextBlock LapText = null!;
        public TextBlock PitText = null!;
    }

    public StandingsWindow(AppSettings settings) : base("Standings", settings)
    {
        _card = new Border { BorderThickness = new Thickness(1), SnapsToDevicePixels = true, ClipToBounds = true };
        _root = new StackPanel();
        Grid.SetIsSharedSizeScope(_root, true);

        // Header bar: TRACK ........ RACE 37:16 · LAP 11 / 27
        _header = new Grid { Margin = new Thickness(9, 3, 9, 3) };
        _header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _trackVal = new TextBlock
        {
            Foreground = LabTheme.Text,
            FontWeight = FontWeights.Bold,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 0, 12, 0)
        };
        Grid.SetColumn(_trackVal, 0);
        _header.Children.Add(_trackVal);

        var hr = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        _sessCap = LabTheme.MakeCaption("RACE");
        _sessVal = MakeBarValue(12);
        _lapCap = LabTheme.MakeCaption("LAP");
        _lapVal = MakeBarValue(0);
        hr.Children.Add(_sessCap);
        hr.Children.Add(_sessVal);
        hr.Children.Add(_lapCap);
        hr.Children.Add(_lapVal);
        Grid.SetColumn(hr, 1);
        _header.Children.Add(hr);
        _root.Children.Add(_header);

        _legendGrid = new Grid { Height = 16 };
        _root.Children.Add(_legendGrid);

        _bodyPanel = new StackPanel();
        _root.Children.Add(_bodyPanel);

        _emptyText = new TextBlock
        {
            Text = "Waiting for iRacing session...",
            Foreground = LabTheme.Muted,
            Margin = new Thickness(10, 7, 10, 7)
        };

        _card.Child = _root;
        AttachOverlayRoot(_card, "Standings");
    }

    private static TextBlock MakeBarValue(double rightMargin) => new()
    {
        Foreground = LabTheme.Text,
        FontWeight = FontWeights.Bold,
        VerticalAlignment = VerticalAlignment.Center,
        Margin = new Thickness(0, 0, rightMargin, 0)
    };

    protected override void OnAppearanceUpdated()
    {
        if (_card == null) return;
        _uiFont = GetUiFont();
        _monoFont = GetMonoFont();

        _card.Background = MakeBackdropBrush();
        _card.BorderBrush = MakeBorderBrush();
        _card.CornerRadius = GetCardRadius();
        _bodyPanel.Background = MakeRowGapBrush();
        _rowA = MakeRowBrush(false);
        _rowB = MakeRowBrush(true);
        _classHeadBg = MakeBackdropBrush(1.1);

        _header.Visibility = Settings.ShowStandingsHeader ? Visibility.Visible : Visibility.Collapsed;
        _trackVal.FontFamily = _uiFont;
        _trackVal.FontSize = FontSz(12.5);
        foreach (var t in new[] { _sessCap, _lapCap })
        {
            t.FontFamily = _uiFont;
            t.FontSize = FontSz(10.5);
        }
        foreach (var t in new[] { _sessVal, _lapVal })
        {
            t.FontFamily = _monoFont;
            t.FontSize = FontSz(12.5);
        }
        _emptyText.FontFamily = _uiFont;
        _emptyText.FontSize = FontSz(12);

        // Clear caches so font/column changes apply cleanly on the next frame
        _rowCache.Clear();
        _classCache.Clear();
        _lastLayoutKeys.Clear();
        _bodyPanel.Children.Clear();
        ResetAnimationBaseline();

        RebuildLegend();
        _renderTick = 0;
    }

    private void ResetAnimationBaseline()
    {
        _prevRowSlot.Clear();
        _prevClassId.Clear();
        _prevClassPos.Clear();
        _prevClassFastest.Clear();
        _hasAnimatedBaseline = false;
    }

    private void RebuildLegend()
    {
        _legendGrid.Children.Clear();
        _legendGrid.ColumnDefinitions.Clear();
        ConfigureRowColumns(_legendGrid);

        AddColHeader(ColPos, "P", HorizontalAlignment.Center);
        if (Settings.ShowStandingsPosDelta && _lastIsRaceSession) AddColHeader(ColDelta, "+/-", HorizontalAlignment.Center);
        AddColHeader(ColName, "DRIVER", HorizontalAlignment.Left);
        if (Settings.ShowStandingsTireCompound) AddColHeader(ColTire, "TYRE", HorizontalAlignment.Center);
        if (Settings.ShowStandingsIRating) AddColHeader(ColIr, Settings.ShowStandingsDeltaIR && _lastIsRaceSession ? "iR  ±" : "iR", HorizontalAlignment.Center);
        AddColHeader(ColGap, Settings.ShowStandingsInterval ? "INT" : "GAP", HorizontalAlignment.Right);
        if (Settings.ShowStandingsLastLap) AddColHeader(ColLap, _lastIsRaceSession ? "LAST" : "BEST", HorizontalAlignment.Right);
        if (Settings.ShowStandingsPits) AddColHeader(ColPit, "PIT", HorizontalAlignment.Center);
    }

    private static void ConfigureRowColumns(Grid g)
    {
        foreach (var group in new[] { "SPos", "SDelta", "SStripe", "SNum", "SBrand", "SName", "STire", "SIr", "SGap", "SLap", "SPit" })
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto, SharedSizeGroup = group });
    }

    private void AddColHeader(int col, string text, HorizontalAlignment align)
    {
        var tb = new TextBlock
        {
            Text = text,
            FontFamily = _uiFont,
            FontSize = FontSz(9.5),
            FontWeight = FontWeights.SemiBold,
            Foreground = LabTheme.Muted,
            HorizontalAlignment = align,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(3, 0, 3, 0)
        };
        Grid.SetColumn(tb, col);
        if (col == ColName) Grid.SetColumnSpan(tb, 1);
        _legendGrid.Children.Add(tb);
    }

    public void UpdateData(TelemetrySnapshot snap)
    {
        _renderTick++;
        if (_renderTick % 4 != 1 && _bodyPanel.Children.Count > 0) return;

        if (!string.Equals(snap.Session.SessionType, _lastSessionType, StringComparison.OrdinalIgnoreCase))
        {
            _lastSessionType = snap.Session.SessionType;
            ResetAnimationBaseline();
        }

        if (snap.Session.IsRaceSession != _lastIsRaceSession)
        {
            _lastIsRaceSession = snap.Session.IsRaceSession;
            RebuildLegend();
            ResetAnimationBaseline();
        }

        var s = snap.Session;
        _trackVal.Text = s.TrackName;
        _sessCap.Text = string.IsNullOrWhiteSpace(s.SessionType) ? "SESSION" : s.SessionType.ToUpperInvariant();
        _sessVal.Text = snap.IsConnected ? FormatHelpers.FormatSessionRemaining(s) : "--";
        _lapVal.Text = !snap.IsConnected ? "--" : s.TotalLaps > 0 ? $"{s.CurrentLap} / {s.TotalLaps}" : $"{s.CurrentLap}";

        if (snap.Standings.Count == 0)
        {
            _emptyText.Text = snap.IsConnected ? "Waiting for grid..." : LabTheme.EmptyStateText(snap);
            if (_bodyPanel.Children.Count != 1 || _bodyPanel.Children[0] != _emptyText)
            {
                _bodyPanel.Children.Clear();
                _bodyPanel.Children.Add(_emptyText);
                _lastLayoutKeys.Clear();
            }
            ResetAnimationBaseline();
            return;
        }

        double rowH = Math.Round(24 * Math.Max(1.0, Settings.HudFontScale * 0.95));
        double slotH = rowH + RowGap;
        bool isRace = s.IsRaceSession;

        var desiredKeys = new List<int>(32);
        var desiredElements = new List<UIElement>(32);
        var newRowSlots = new Dictionary<int, int>(32);
        var newClassIds = new Dictionary<int, int>(32);
        var newClassPos = new Dictionary<int, int>(32);
        var newClassFastest = new Dictionary<int, (int CarIdx, float BestLap)>(4);

        var slideTriggers = new List<(DriverRowVisual Row, double FromY, bool IsGain)>();
        var flashTriggers = new List<(DriverRowVisual Row, Brush Bg, Brush Edge, int DurationMs, double PeakOpacity)>();

        // Which classes: the player's class always, then the others in order, max 3 classes.
        int playerClassIdx = snap.Standings.FindIndex(g => g.Drivers.Exists(d => d.IsPlayer));
        var classOrder = new List<int>(MaxClassesShown);
        for (int c = 0; c < snap.Standings.Count && classOrder.Count < MaxClassesShown; c++)
        {
            if (c == playerClassIdx || classOrder.Count < MaxClassesShown - (playerClassIdx > c || playerClassIdx < 0 ? 0 : 1))
                classOrder.Add(c);
        }
        if (playerClassIdx >= 0 && !classOrder.Contains(playerClassIdx))
        {
            classOrder[^1] = playerClassIdx;
            classOrder.Sort();
        }
        if (Settings.StandingsOnlyMyClass && playerClassIdx >= 0)
        {
            classOrder.Clear();
            classOrder.Add(playerClassIdx);
        }
        int mainClassIdx = playerClassIdx >= 0 ? playerClassIdx : classOrder[0];

        int visualSlot = 0;
        bool alt = false;
        foreach (int c in classOrder)
        {
            var group = snap.Standings[c];
            bool multiClass = snap.Standings.Count > 1;
            if (multiClass || Settings.ShowStandingsHeader)
            {
                int classKey = -10000 - group.ClassId;
                var head = GetOrCreateClassHead(group.ClassId);
                UpdateClassHead(head, group);
                desiredKeys.Add(classKey);
                desiredElements.Add(head.Container);
                visualSlot++;
            }

            int limit = c == mainClassIdx ? Math.Max(4, Settings.StandingsMaxRows) : OtherClassRows;
            foreach (int i in PickRows(group.Drivers, limit))
            {
                var d = group.Drivers[i];
                var rv = GetOrCreateDriverRow(d.CarIdx);
                UpdateDriverRow(rv, d, alt, isRace, rowH);
                alt = !alt;

                desiredKeys.Add(d.CarIdx);
                desiredElements.Add(rv.Container);

                newRowSlots[d.CarIdx] = visualSlot;
                newClassIds[d.CarIdx] = group.ClassId;
                newClassPos[d.CarIdx] = d.ClassPosition;

                if (d.IsClassBestLap && d.BestLapSeconds > 10f)
                    newClassFastest[group.ClassId] = (d.CarIdx, d.BestLapSeconds);

                if (_hasAnimatedBaseline && Settings.StandingsAnimations)
                {
                    bool triggeredPurple = false;
                    if (d.IsClassBestLap && d.BestLapSeconds > 10f)
                    {
                        bool isNewBest = !_prevClassFastest.TryGetValue(group.ClassId, out var prevFast)
                            || prevFast.CarIdx != d.CarIdx
                            || d.BestLapSeconds < prevFast.BestLap - 0.005f;
                        if (isNewBest)
                        {
                            flashTriggers.Add((rv, FlashPurpleBg, FlashPurpleEdge, 1450, 1.0));
                            triggeredPurple = true;
                        }
                    }

                    if (_prevRowSlot.TryGetValue(d.CarIdx, out int oldSlot)
                        && _prevClassId.TryGetValue(d.CarIdx, out int oldCls) && oldCls == group.ClassId
                        && _prevClassPos.TryGetValue(d.CarIdx, out int oldPos))
                    {
                        int slotDiff = oldSlot - visualSlot;
                        if (slotDiff != 0 && Math.Abs(slotDiff) <= 8 && d.ClassPosition != oldPos)
                            slideTriggers.Add((rv, slotDiff * slotH, d.ClassPosition < oldPos));

                        if (!triggeredPurple && d.ClassPosition != oldPos)
                        {
                            if (d.ClassPosition < oldPos)
                                flashTriggers.Add((rv, FlashGainBg, FlashGainEdge, 1050, 0.95));
                            else
                                flashTriggers.Add((rv, FlashLossBg, FlashLossEdge, 950, 0.85));
                        }
                    }
                }

                visualSlot++;
            }
        }

        // Only mutate _bodyPanel.Children when ordering or membership actually changes
        if (!SequenceEquals(_lastLayoutKeys, desiredKeys))
        {
            _bodyPanel.Children.Clear();
            foreach (var el in desiredElements)
                _bodyPanel.Children.Add(el);

            _lastLayoutKeys.Clear();
            _lastLayoutKeys.AddRange(desiredKeys);
        }

        foreach (var (row, fromY, isGain) in slideTriggers)
            TriggerSlideAnimation(row, fromY, isGain);

        foreach (var (row, bg, edge, durMs, peak) in flashTriggers)
            TriggerFlashAnimation(row, bg, edge, durMs, peak);

        _prevRowSlot.Clear();
        foreach (var kv in newRowSlots) _prevRowSlot[kv.Key] = kv.Value;
        _prevClassId.Clear();
        foreach (var kv in newClassIds) _prevClassId[kv.Key] = kv.Value;
        _prevClassPos.Clear();
        foreach (var kv in newClassPos) _prevClassPos[kv.Key] = kv.Value;
        // Merge (don't clear): the class-best holder may scroll out of the player-centred slice and back in;
        // remembering it avoids re-firing the purple flash without a new best lap.
        foreach (var kv in newClassFastest) _prevClassFastest[kv.Key] = kv.Value;
        _hasAnimatedBaseline = true;
    }

    /// <summary>
    /// Top-N rows of a class; if the player sits below the cut, the last rows are replaced by
    /// the player and their direct neighbours (RaceLab-style "always show me").
    /// </summary>
    private static IEnumerable<int> PickRows(List<StandingsEntry> drivers, int limit)
    {
        int n = drivers.Count;
        int take = Math.Min(limit, n);
        int playerIdx = drivers.FindIndex(d => d.IsPlayer);

        if (playerIdx < take || take < 4)
        {
            for (int i = 0; i < take; i++) yield return i;
            yield break;
        }

        // Player is outside the top N: [0 .. take-4] + [player-1, player, player+1]
        int tailStart = Math.Max(playerIdx - 1, 0);
        int tailEnd = Math.Min(playerIdx + 1, n - 1);
        int tailCount = tailEnd - tailStart + 1;
        int head = Math.Max(1, take - tailCount);
        for (int i = 0; i < head && i < tailStart; i++) yield return i;
        for (int i = Math.Max(tailStart, head); i <= tailEnd; i++) yield return i;
    }

    private static bool SequenceEquals(List<int> a, List<int> b)
    {
        if (a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
            if (a[i] != b[i]) return false;
        return true;
    }

    private static void TriggerSlideAnimation(DriverRowVisual row, double fromY, bool isGain)
    {
        Panel.SetZIndex(row.Container, isGain ? 20 : 5);

        var anim = new DoubleAnimation
        {
            From = fromY,
            To = 0.0,
            Duration = TimeSpan.FromMilliseconds(340),
            EasingFunction = SlideEase,
            FillBehavior = FillBehavior.Stop
        };
        anim.Completed += (_, _) =>
        {
            row.SlideTransform.Y = 0.0;
            Panel.SetZIndex(row.Container, 0);
        };
        row.SlideTransform.BeginAnimation(TranslateTransform.YProperty, anim, HandoffBehavior.SnapshotAndReplace);
    }

    private static void TriggerFlashAnimation(DriverRowVisual row, Brush bg, Brush edge, int durationMs, double peakOpacity)
    {
        row.FlashOverlay.Background = bg;
        row.FlashEdge.Background = edge;

        var anim = new DoubleAnimation
        {
            From = peakOpacity,
            To = 0.0,
            Duration = TimeSpan.FromMilliseconds(durationMs),
            EasingFunction = FlashEase,
            FillBehavior = FillBehavior.Stop
        };
        anim.Completed += (_, _) => row.FlashOverlay.Opacity = 0.0;
        row.FlashOverlay.BeginAnimation(UIElement.OpacityProperty, anim, HandoffBehavior.SnapshotAndReplace);
    }

    private ClassHeadVisual GetOrCreateClassHead(int classId)
    {
        if (_classCache.TryGetValue(classId, out var existing))
            return existing;

        var g = new Grid { Height = Math.Round(20 * Math.Max(1.0, Settings.HudFontScale * 0.95)) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var stripe = LabTheme.MakeClassStripe(13);
        stripe.Margin = new Thickness(10, 0, 8, 0);
        Grid.SetColumn(stripe, 0);
        g.Children.Add(stripe);

        var name = new TextBlock
        {
            FontFamily = _uiFont,
            FontSize = FontSz(11.5),
            FontWeight = FontWeights.Bold,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(name, 1);
        g.Children.Add(name);

        var meta = new TextBlock
        {
            FontFamily = _monoFont,
            FontSize = FontSz(10.5),
            FontWeight = FontWeights.SemiBold,
            Foreground = LabTheme.Muted,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(12, 0, 10, 0)
        };
        Grid.SetColumn(meta, 2);
        g.Children.Add(meta);

        var v = new ClassHeadVisual
        {
            Container = new Border { Child = g, Margin = new Thickness(0, 0, 0, RowGap), Background = _classHeadBg },
            Stripe = stripe,
            NameText = name,
            MetaText = meta
        };
        _classCache[classId] = v;
        return v;
    }

    private static void UpdateClassHead(ClassHeadVisual v, StandingsClassGroup group)
    {
        var colorBrush = LabTheme.Brush(group.ClassColorHex);
        v.Stripe.Background = colorBrush;
        v.NameText.Text = string.IsNullOrWhiteSpace(group.ClassName) ? "CLASS" : group.ClassName.ToUpperInvariant();
        v.NameText.Foreground = colorBrush;
        // "~": some ratings unknown, the SOF covers only the known ones
        string sof = group.Sof > 0 ? $"SOF {(group.SofIsPartial ? "~" : "")}{FormatHelpers.FormatIRating(group.Sof)}  ·  " : "";
        v.MetaText.Text = $"{sof}{group.TotalDrivers} {(group.TotalDrivers == 1 ? "CAR" : "CARS")}";
    }

    private DriverRowVisual GetOrCreateDriverRow(int carIdx)
    {
        if (_rowCache.TryGetValue(carIdx, out var existing))
            return existing;

        var rv = new DriverRowVisual { SlideTransform = new TranslateTransform(0, 0) };

        var g = new Grid();
        ConfigureRowColumns(g);
        rv.RowGrid = g;

        // GPU flash overlay spanning the full row (behind content)
        rv.FlashEdge = new Border { Width = 3, HorizontalAlignment = HorizontalAlignment.Left };
        rv.FlashOverlay = new Border { Opacity = 0.0, IsHitTestVisible = false, Child = rv.FlashEdge };
        Grid.SetColumnSpan(rv.FlashOverlay, ColCount);
        g.Children.Add(rv.FlashOverlay);

        (rv.PosCell, rv.PosText) = LabTheme.MakePosCell(28);
        rv.PosText.FontFamily = _monoFont;
        rv.PosText.FontSize = FontSz(13.5);
        Grid.SetColumn(rv.PosCell, ColPos);
        g.Children.Add(rv.PosCell);

        rv.PosDeltaText = new TextBlock
        {
            FontFamily = _monoFont,
            FontSize = FontSz(10.5),
            FontWeight = FontWeights.Bold,
            MinWidth = 22,
            TextAlignment = TextAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(3, 0, 0, 0)
        };
        Grid.SetColumn(rv.PosDeltaText, ColDelta);
        g.Children.Add(rv.PosDeltaText);

        rv.Stripe = LabTheme.MakeClassStripe(14);
        Grid.SetColumn(rv.Stripe, ColStripe);
        g.Children.Add(rv.Stripe);

        rv.CarNumText = new TextBlock
        {
            FontFamily = _monoFont,
            FontSize = FontSz(12),
            FontWeight = FontWeights.SemiBold,
            Foreground = LabTheme.Muted,
            MinWidth = 30,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 4, 0)
        };
        Grid.SetColumn(rv.CarNumText, ColNum);
        g.Children.Add(rv.CarNumText);

        rv.BrandIcon = new CarBrandIcon { Width = 16, Height = 14, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(rv.BrandIcon, ColBrand);
        g.Children.Add(rv.BrandIcon);

        rv.NameText = new TextBlock
        {
            FontFamily = _uiFont,
            FontSize = FontSz(14),
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            MaxWidth = 200,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        (rv.Tag, rv.TagText) = LabTheme.MakeStatusTag();
        rv.TagText.FontFamily = _uiFont;
        rv.TagText.FontSize = FontSz(10);
        var nameStack = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
        nameStack.Children.Add(rv.NameText);
        nameStack.Children.Add(rv.Tag);
        Grid.SetColumn(nameStack, ColName);
        g.Children.Add(nameStack);

        rv.TireText = new TextBlock
        {
            FontFamily = _monoFont,
            FontSize = FontSz(9),
            FontWeight = FontWeights.Bold,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        rv.TirePill = new Border
        {
            Width = 16,
            Height = 16,
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1.6),
            Margin = new Thickness(4, 0, 4, 0),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Child = rv.TireText
        };
        Grid.SetColumn(rv.TirePill, ColTire);
        g.Children.Add(rv.TirePill);

        (rv.IrChip, rv.IrText, rv.IrDeltaText) = LabTheme.MakeIrChip();
        rv.IrText.FontFamily = _monoFont;
        rv.IrText.FontSize = FontSz(11.5);
        rv.IrDeltaText.FontFamily = _monoFont;
        rv.IrDeltaText.FontSize = FontSz(11);
        rv.IrChip.Margin = new Thickness(4, 3, 4, 3);
        Grid.SetColumn(rv.IrChip, ColIr);
        g.Children.Add(rv.IrChip);

        rv.GapText = new TextBlock
        {
            FontFamily = _monoFont,
            FontSize = FontSz(13.5),
            FontWeight = FontWeights.Bold,
            MinWidth = 50,
            TextAlignment = TextAlignment.Right,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 4, 0)
        };
        Grid.SetColumn(rv.GapText, ColGap);
        g.Children.Add(rv.GapText);

        rv.LapPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 4, 0)
        };
        rv.FastestBolt = new HudMetricIcon(HudIconKind.FastestBolt, "#C86BFF", 10)
        {
            Margin = new Thickness(0, 0, 2, 0),
            Visibility = Visibility.Collapsed
        };
        rv.LapText = new TextBlock
        {
            FontFamily = _monoFont,
            FontSize = FontSz(12.5),
            VerticalAlignment = VerticalAlignment.Center
        };
        rv.LapPanel.Children.Add(rv.FastestBolt);
        rv.LapPanel.Children.Add(rv.LapText);
        Grid.SetColumn(rv.LapPanel, ColLap);
        g.Children.Add(rv.LapPanel);

        rv.PitText = new TextBlock
        {
            FontFamily = _monoFont,
            FontSize = FontSz(11.5),
            FontWeight = FontWeights.SemiBold,
            MinWidth = 34,
            TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 8, 0)
        };
        Grid.SetColumn(rv.PitText, ColPit);
        g.Children.Add(rv.PitText);

        rv.Container = new Border
        {
            RenderTransform = rv.SlideTransform,
            Margin = new Thickness(0, 0, 0, RowGap),
            Child = g
        };

        _rowCache[carIdx] = rv;
        return rv;
    }

    private void UpdateDriverRow(DriverRowVisual rv, StandingsEntry d, bool alt, bool isRace, double rowH)
    {
        rv.RowGrid.Height = rowH;
        rv.Container.Background = d.IsPlayer ? LabTheme.PlayerRow : (alt ? _rowB : _rowA);
        rv.Container.Opacity = !d.IsPlayer && d.IsOnPitRoad ? LabTheme.FadedOpacity : 1.0;

        rv.PosText.Text = d.ClassPosition > 0 ? d.ClassPosition.ToString() : "-";
        rv.PosCell.Background = d.IsPlayer ? LabTheme.Gold : LabTheme.Cell;
        rv.PosText.Foreground = d.IsPlayer ? LabTheme.PlayerCellText : LabTheme.Text;

        bool showPosDelta = Settings.ShowStandingsPosDelta && isRace;
        rv.PosDeltaText.Visibility = showPosDelta ? Visibility.Visible : Visibility.Collapsed;
        if (showPosDelta)
        {
            rv.PosDeltaText.Text = d.PosDelta > 0 ? $"▲{d.PosDelta}" : d.PosDelta < 0 ? $"▼{Math.Abs(d.PosDelta)}" : "–";
            rv.PosDeltaText.Foreground = d.PosDelta > 0 ? LabTheme.Green : d.PosDelta < 0 ? LabTheme.Red : LabTheme.Dim;
        }

        rv.Stripe.Background = LabTheme.Brush(d.ClassColorHex);

        rv.CarNumText.Visibility = Settings.ShowStandingsCarNumber ? Visibility.Visible : Visibility.Collapsed;
        rv.CarNumText.Text = string.IsNullOrEmpty(d.CarNumber) ? "" : $"#{d.CarNumber}";
        rv.CarNumText.Foreground = d.IsPlayer ? LabTheme.GoldText : LabTheme.Muted;

        rv.BrandIcon.Visibility = Settings.ShowCarBrandIcons ? Visibility.Visible : Visibility.Collapsed;
        if (Settings.ShowCarBrandIcons)
            rv.BrandIcon.Brand = d.Brand;

        rv.NameText.Text = d.DriverName;
        rv.NameText.Foreground = LabTheme.Text;
        rv.NameText.FontWeight = d.IsPlayer ? FontWeights.Bold : FontWeights.SemiBold;
        LabTheme.SetStatus(rv.Tag, rv.TagText, d.IsOnPitRoad ? "PIT" : null);

        rv.TirePill.Visibility = Settings.ShowStandingsTireCompound ? Visibility.Visible : Visibility.Collapsed;
        if (Settings.ShowStandingsTireCompound)
        {
            var tireColor = FormatHelpers.GetFrozenBrush(d.TireColorHex, "#CBD5E1");
            rv.TirePill.BorderBrush = tireColor;
            rv.TireText.Text = d.TireCode;
            rv.TireText.Foreground = tireColor;
        }

        rv.IrChip.Visibility = Settings.ShowStandingsIRating ? Visibility.Visible : Visibility.Collapsed;
        if (Settings.ShowStandingsIRating)
        {
            rv.IrText.Text = FormatHelpers.FormatIRating(d.IRating);
            bool showDeltaIr = Settings.ShowStandingsDeltaIR && isRace && d.HasIRDelta && d.ProjectedIRDelta != 0;
            rv.IrDeltaText.Visibility = showDeltaIr ? Visibility.Visible : Visibility.Collapsed;
            if (showDeltaIr)
            {
                rv.IrDeltaText.Text = d.ProjectedIRDelta > 0 ? $"+{d.ProjectedIRDelta}" : d.ProjectedIRDelta.ToString();
                rv.IrDeltaText.Foreground = d.ProjectedIRDelta > 0 ? LabTheme.IrChipUp : LabTheme.IrChipDown;
            }
        }

        bool interval = Settings.ShowStandingsInterval;
        float gapVal = interval ? d.IntervalSeconds : d.GapToLeaderSeconds;
        var quality = interval ? d.IntervalQuality : d.GapQuality;
        int lapsBehind = interval ? d.IntervalLaps : d.LapsDown;
        rv.GapText.FontStyle = FontStyles.Normal;
        if (d.ClassPosition == 1)
        {
            rv.GapText.Text = isRace ? "LEADER" : (d.BestLapSeconds > 10f ? "P1" : "--");
            rv.GapText.Foreground = d.IsPlayer ? LabTheme.Text : LabTheme.Gold;
        }
        else if (!d.HasGap)
        {
            // No timing yet (pre-start / no lap): an honest "--", never a fake +0.0
            rv.GapText.Text = "--";
            rv.GapText.Foreground = LabTheme.Muted;
        }
        else if (!isRace)
        {
            rv.GapText.Text = d.BestLapSeconds <= 10f ? "--" : FormatHelpers.FormatQualiGap(gapVal);
            rv.GapText.Foreground = LabTheme.Text;
        }
        else if (lapsBehind > 0)
        {
            rv.GapText.Text = $"+{lapsBehind}L";
            rv.GapText.Foreground = d.IsPlayer ? LabTheme.Text : LabTheme.BehindLap;
        }
        else if (quality == TimingQuality.Unavailable)
        {
            rv.GapText.Text = "--";
            rv.GapText.Foreground = LabTheme.Muted;
        }
        else
        {
            // Measured: normal. Estimated (iRacing F2Time from different moments): dimmed. Stale: dimmed italic.
            rv.GapText.Text = FormatHelpers.FormatGap(gapVal);
            rv.GapText.Foreground = quality == TimingQuality.Measured ? LabTheme.Text : LabTheme.Muted;
            if (quality == TimingQuality.Stale) rv.GapText.FontStyle = FontStyles.Italic;
        }

        rv.LapPanel.Visibility = Settings.ShowStandingsLastLap ? Visibility.Visible : Visibility.Collapsed;
        if (Settings.ShowStandingsLastLap)
        {
            float shownLap = isRace ? d.LastLapSeconds : d.BestLapSeconds;
            // In a race the bolt marks the class-best holder; colour the LAST lap purple only if it *is* that best lap.
            bool lapIsBest = d.IsClassBestLap && (!isRace || Math.Abs(d.LastLapSeconds - d.BestLapSeconds) < 0.0005f);
            rv.FastestBolt.Visibility = d.IsClassBestLap ? Visibility.Visible : Visibility.Collapsed;
            rv.LapText.Text = FormatHelpers.FormatLapTime(shownLap);
            rv.LapText.Foreground = lapIsBest ? LabTheme.Purple : (d.IsPlayer ? LabTheme.Text : LabTheme.Muted);
            rv.LapText.FontWeight = lapIsBest ? FontWeights.Bold : FontWeights.SemiBold;
        }

        rv.PitText.Visibility = Settings.ShowStandingsPits ? Visibility.Visible : Visibility.Collapsed;
        if (Settings.ShowStandingsPits)
        {
            if (d.PitStops > 0)
            {
                rv.PitText.Text = d.StintLaps > 0 ? $"{d.PitStops}·L{d.StintLaps}" : d.PitStops.ToString();
                rv.PitText.Foreground = LabTheme.Text;
            }
            else
            {
                rv.PitText.Text = d.StintLaps > 0 ? $"L{d.StintLaps}" : "-";
                rv.PitText.Foreground = LabTheme.Muted;
            }
        }
    }
}
