using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using ApexHUD.Core.Native;
using ApexHUD.Core.RaceControl;
using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.Settings;
using ApexHUD.Core.Telemetry;
using ApexHUD.Core.Updates;
using Forms = System.Windows.Forms;
using HistoryRecordingState = ApexHUD.Core.RaceControl.Contracts.RecordingState;
using RaceControlOpenReason = ApexHUD.Windows.RaceControl.RaceControlOpenReason;

namespace ApexHUD.Windows;

public partial class HubWindow : Window
{

    private readonly AppSettings _settings;
    private readonly Action _onSettingsChanged;
    private readonly Action _onResetLayout;
    private readonly Action<string, WidgetAnchor, double> _onSnapWidget;
    private readonly Action<string, double, double> _onNudgeWidget;
    private readonly Action<string> _onSelectWidget;
    private readonly Action _onMinimizeToTray;
    private readonly Action _onExitApp;

    private bool _syncingUi = true;
    private string _selectedWidgetKey = "Relative";
    private double _nudgeStepPx = 5.0;
    private UpdateCheckResult? _availableUpdate;
    private bool _updateBusy;
    private readonly Dictionary<string, Button> _selectButtons = new();
    private readonly Dictionary<string, (CheckBox Enable, CheckBox HideNotDriving, Slider Scale, TextBlock ScaleVal, Slider Opacity, TextBlock OpacityVal)> _widgetRows = new();

    private static readonly (string Key, string Label, string Desc)[] WidgetDefs =
    {
        ("Relative",  "Relative",      "Дистанции до машин, классы, iR/SR, круговые, флаги"),
        ("Standings", "Standings",     "Таблица мультикласса, SOF, прогноз ±iR, пит-стопы"),
        ("Inputs",    "Inputs",        "60Hz график педалей + ABS, руль, передача и RPM"),
        ("Fuel",      "Fuel Strategy", "Расход/круг, запас кругов, точный расчёт долива"),
        ("Radar",     "Radar",         "Боковые дуги приближения, автоскрытие на чистой трассе"),
        ("TrackMap",  "Track Map",     "Контур из ваших чистых кругов в live iRacing, машины по позиции на круге"),
        ("FfbClip",   "FFB Clip",      "Сколько руль был в клиппинге FFB за прошлый круг: зелёный / жёлтый / красный")
    };

    public HubWindow(
        AppSettings settings,
        Action onSettingsChanged,
        Action onResetLayout,
        Action<string, WidgetAnchor, double> onSnapWidget,
        Action<string, double, double> onNudgeWidget,
        Action<string> onSelectWidget,
        Action onMinimizeToTray,
        Action onExitApp,
        Action<Core.Telemetry.Replay.PlaybackCommand>? onPlaybackCommand = null,
        Func<Core.Diagnostics.DiagnosticContext>? diagnostics = null,
        Action<string, string>? onSwitchProfile = null)
    {
        _settings = settings;
        _onSettingsChanged = onSettingsChanged;
        _onResetLayout = onResetLayout;
        _onSnapWidget = onSnapWidget;
        _onNudgeWidget = onNudgeWidget;
        _onSelectWidget = onSelectWidget;
        _onMinimizeToTray = onMinimizeToTray;
        _onExitApp = onExitApp;

        InitializeComponent();
        InitTelemetryPages(onPlaybackCommand, diagnostics);
        InitProfilePages(onSwitchProfile);
        InitOverviewPage();
        InitAboutPage();
        IsVisibleChanged += (_, _) => UpdateRaceControlEntry();

        FooterVersionText.Text = $"ApexHUD {UpdateService.CurrentVersionString}";
        UpdateStatusText.Text = $"Текущая версия: v{UpdateService.CurrentVersionString}";

        BuildWidgetControls();
        BuildWidgetSelectorButtons();
        BuildMonitorSelectorCheckboxes();
        PopulateFontCombos();
        SyncUiFromSettings();
        SelectWidget("Relative", notifyHost: false);

        Closing += (_, e) =>
        {
            e.Cancel = true;
            _onMinimizeToTray();
        };
    }

    private void NavTab_Checked(object sender, RoutedEventArgs e)
    {
        // Raised while InitializeComponent is still creating the later elements
        if (PageOverview == null || PageWidgets == null || PagePosition == null || PageAppearance == null || PageHudPrefs == null
            || PageRecordings == null || PageDiagnostics == null || PageLayouts == null || PageHotkeys == null
            || TabRecordings == null || TabDiagnostics == null || TabLayouts == null || TabHotkeys == null
            || PageAbout == null || TabAbout == null) return;

        var pages = new (RadioButton Tab, ScrollViewer Page, string Title)[]
        {
            (TabOverview, PageOverview, "Обзор"),
            (TabWidgets, PageWidgets, "Виджеты оверлея"),
            (TabPosition, PagePosition, "Позиция и привязка"),
            (TabLayouts, PageLayouts, "Профили раскладок"),
            (TabAppearance, PageAppearance, "Внешний вид и масштаб"),
            (TabHudPrefs, PageHudPrefs, "Настройки HUD"),
            (TabRecordings, PageRecordings, "Записи и воспроизведение"),
            (TabHotkeys, PageHotkeys, "Горячие клавиши"),
            (TabDiagnostics, PageDiagnostics, "Диагностика"),
            (TabAbout, PageAbout, "О программе")
        };
        foreach (var (tab, page, title) in pages)
        {
            bool on = tab.IsChecked == true;
            page.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
            if (on) PageTitle.Text = title;
        }
        OnTelemetryPagesShown();
        OnProfilePagesShown();
        OnOverviewShown();
    }

    private void PopulateFontCombos()
    {
        var installed = Fonts.SystemFontFamilies
            .Select(f => f.Source)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .ToList();

        string[] priorityUi = { "Bahnschrift", "Segoe UI Variable Text", "Rajdhani", "Exo 2", "Segoe UI", "Calibri", "Arial", "Trebuchet MS", "Verdana" };
        string[] priorityMono = { "Bahnschrift", "Cascadia Mono", "Consolas", "Rajdhani", "Exo 2", "Orbitron", "Cascadia Code", "Lucida Console" };

        var uiList = priorityUi.Where(p => installed.Contains(p, StringComparer.OrdinalIgnoreCase))
            .Concat(installed.Where(f => !priorityUi.Contains(f, StringComparer.OrdinalIgnoreCase)))
            .ToList();
        var monoList = priorityMono.Where(p => installed.Contains(p, StringComparer.OrdinalIgnoreCase))
            .Concat(installed.Where(f => !priorityMono.Contains(f, StringComparer.OrdinalIgnoreCase)))
            .ToList();

        UiFontCombo.ItemsSource = uiList;
        MonoFontCombo.ItemsSource = monoList;
    }

    private void FontCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingUi || _settings == null) return;
        if (UiFontCombo.SelectedItem is string uiFont) _settings.UiFontFamily = uiFont;
        if (MonoFontCombo.SelectedItem is string monoFont) _settings.MonoFontFamily = monoFont;
        _onSettingsChanged();
    }

    private void FontPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string tag)
        {
            var parts = tag.Split('|');
            if (parts.Length == 2)
            {
                _settings.UiFontFamily = parts[0];
                _settings.MonoFontFamily = parts[1];
                SyncUiFromSettings();
                _onSettingsChanged();
            }
        }
    }

    private void FuelMode_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string mode)
        {
            _settings.FuelCalcMode = mode;
            UpdateFuelModeButtons();
            _onSettingsChanged();
        }
    }

    private void GraphSeconds_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_syncingUi || _settings == null) return;
        double val = Math.Round(e.NewValue * 2.0) / 2.0; // 0.5s precision
        _settings.InputsGraphSeconds = Math.Clamp(val, 1.0, 12.0);
        GraphSecondsVal.Text = $"{_settings.InputsGraphSeconds:0.0} сек";
        _onSettingsChanged();
    }

    private void GraphSecondsPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string s &&
            double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double val))
        {
            _settings.InputsGraphSeconds = Math.Clamp(val, 1.0, 12.0);
            SyncUiFromSettings();
            _onSettingsChanged();
        }
    }

    private void GraphWidth_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_syncingUi || _settings == null) return;
        double val = Math.Round(e.NewValue / 10.0) * 10.0;
        _settings.InputsGraphWidth = Math.Clamp(val, 140.0, 460.0);
        GraphWidthVal.Text = $"{(int)_settings.InputsGraphWidth} px";
        _onSettingsChanged();
    }

    private void GraphWidthPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string s &&
            double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double val))
        {
            _settings.InputsGraphWidth = Math.Clamp(val, 140.0, 460.0);
            SyncUiFromSettings();
            _onSettingsChanged();
        }
    }

    private void HudFontScale_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_syncingUi || _settings == null) return;
        double val = Math.Round(e.NewValue, 2);
        _settings.HudFontScale = Math.Clamp(val, 0.80, 1.35);
        HudFontScaleVal.Text = $"{(int)Math.Round(_settings.HudFontScale * 100)}%";
        _onSettingsChanged();
    }

    private void UpdateFuelModeButtons()
    {
        var primary = (Style)FindResource("ModernPrimaryButton");
        var normal = (Style)FindResource("ModernButton");
        FuelModeAvgBtn.Style = _settings.FuelCalcMode == "Avg" ? primary : normal;
        FuelModeLastBtn.Style = _settings.FuelCalcMode == "Last" ? primary : normal;
        FuelModeMaxBtn.Style = _settings.FuelCalcMode == "Max" ? primary : normal;
    }

    private void BuildMonitorSelectorCheckboxes()
    {
        MonitorsPanel.Children.Clear();
        var screens = Forms.Screen.AllScreens;
        var toggleStyle = (Style)FindResource("CleanToggle");

        // Ensure at least primary screen is selected if list is empty
        if (_settings.AllowedMonitorDevices.Count == 0 && screens.Length > 0)
        {
            var primary = Forms.Screen.PrimaryScreen ?? screens[0];
            _settings.AllowedMonitorDevices.Add(primary.DeviceName);
        }

        for (int i = 0; i < screens.Length; i++)
        {
            var sc = screens[i];
            string dev = sc.DeviceName;
            string tag = sc.Primary ? " • Основной" : "";
            string label = $"Монитор {i + 1} ({sc.Bounds.Width}×{sc.Bounds.Height}{tag})";

            var chk = new CheckBox
            {
                Style = toggleStyle,
                Content = label,
                IsChecked = _settings.AllowedMonitorDevices.Contains(dev),
                Margin = new Thickness(0, 3, 18, 3)
            };

            chk.Click += (_, _) =>
            {
                if (_syncingUi) return;
                if (chk.IsChecked == true)
                {
                    if (!_settings.AllowedMonitorDevices.Contains(dev))
                        _settings.AllowedMonitorDevices.Add(dev);
                }
                else
                {
                    // Always keep at least one monitor enabled
                    if (_settings.AllowedMonitorDevices.Count <= 1)
                    {
                        chk.IsChecked = true;
                        return;
                    }
                    _settings.AllowedMonitorDevices.Remove(dev);
                }
                _onSettingsChanged();
                UpdateSelectedCoordsDisplay();
            };

            MonitorsPanel.Children.Add(chk);
        }
    }

    private void BuildWidgetSelectorButtons()
    {
        WidgetSelectPanel.Children.Clear();
        _selectButtons.Clear();

        foreach (var (key, label, _) in WidgetDefs)
        {
            string k = key;
            var btn = new Button
            {
                Content = label,
                Style = (Style)FindResource("ModernButton"),
                Margin = new Thickness(0, 0, 8, 6),
                Padding = new Thickness(12, 6, 12, 6)
            };
            btn.Click += (_, _) => SelectWidget(k, notifyHost: true);
            WidgetSelectPanel.Children.Add(btn);
            _selectButtons[key] = btn;
        }
    }

    public void SelectWidget(string key, bool notifyHost = false)
    {
        _selectedWidgetKey = key;
        var primary = (Style)FindResource("ModernPrimaryButton");
        var normal = (Style)FindResource("ModernButton");
        foreach (var kv in _selectButtons)
            kv.Value.Style = kv.Key == key ? primary : normal;

        UpdateSelectedCoordsDisplay();
        if (notifyHost) _onSelectWidget(key);
    }

    private void UpdateSelectedCoordsDisplay()
    {
        if (SelectedCoordsText == null || _settings == null) return;
        var layout = _settings.GetWidget(_selectedWidgetKey);
        SelectedCoordsText.Text = $"X: {(int)Math.Round(layout.Left)} px   •   Y: {(int)Math.Round(layout.Top)} px";
    }

    private void SnapAnchor_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string tag && Enum.TryParse<WidgetAnchor>(tag, out var anchor))
        {
            double margin = SnapMarginCheck.IsChecked == true ? 12.0 : 0.0;
            _onSnapWidget(_selectedWidgetKey, anchor, margin);
            UpdateSelectedCoordsDisplay();
        }
    }

    private void NudgeArrow_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string tag)
        {
            var parts = tag.Split(',');
            if (parts.Length == 2 &&
                double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double dx) &&
                double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double dy))
            {
                _onNudgeWidget(_selectedWidgetKey, dx * _nudgeStepPx, dy * _nudgeStepPx);
                UpdateSelectedCoordsDisplay();
            }
        }
    }

    private void ToggleNudgeStep_Click(object sender, RoutedEventArgs e)
    {
        _nudgeStepPx = _nudgeStepPx switch
        {
            1.0 => 5.0,
            5.0 => 20.0,
            _ => 1.0
        };
        NudgeStepBtn.Content = $"{(int)_nudgeStepPx} px";
    }

    private void BuildWidgetControls()
    {
        WidgetsPanel.Children.Clear();
        var monoFont = (FontFamily)FindResource("HudMonoFont");
        var uiFont = (FontFamily)FindResource("HudUiFont");
        var toggleStyle = (Style)FindResource("CleanToggle");
        var compactToggleStyle = (Style)FindResource("CompactToggle");
        var sliderStyle = (Style)FindResource("CleanSlider");

        foreach (var (key, label, desc) in WidgetDefs)
        {
            var card = new Border
            {
                Background = FormatHelpers.GetFrozenBrush("#FF18181B"),
                BorderBrush = FormatHelpers.GetFrozenBrush("#FF2A2A30"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(12, 6, 12, 6),
                Margin = new Thickness(0, 0, 0, 5)
            };

            var g = new Grid();
            g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(132) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(122) });

            var enableChk = new CheckBox
            {
                Style = toggleStyle,
                Content = new TextBlock
                {
                    Text = label,
                    FontFamily = uiFont,
                    FontSize = 13,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = FormatHelpers.GetFrozenBrush("#FFF4F4F5")
                }
            };
            string k = key;
            Grid.SetRow(enableChk, 0);
            Grid.SetColumn(enableChk, 0);
            g.Children.Add(enableChk);

            var descTb = new TextBlock
            {
                Text = desc,
                FontFamily = uiFont,
                FontSize = 11,
                Foreground = FormatHelpers.GetFrozenBrush("#FF9B9BA4"),
                Margin = new Thickness(0, 3, 10, 0),
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            Grid.SetRow(descTb, 1);
            Grid.SetColumn(descTb, 0);
            g.Children.Add(descTb);

            var hideNotDrivingChk = new CheckBox
            {
                Style = compactToggleStyle,
                Content = "Скрывать, когда не за рулём",
                ToolTip = "Скрывает виджет в режиме гонки (Lock), пока ты не в машине (меню, реплей, гараж, спектатор). В режиме редактирования и Демо виджет остаётся видимым.",
                Margin = new Thickness(0, 4, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Left
            };
            hideNotDrivingChk.Click += (_, _) =>
            {
                if (_syncingUi) return;
                _settings.GetWidget(k).HideWhenNotDriving = hideNotDrivingChk.IsChecked == true;
                _onSettingsChanged();
            };
            Grid.SetRow(hideNotDrivingChk, 2);
            Grid.SetColumn(hideNotDrivingChk, 0);
            Grid.SetColumnSpan(hideNotDrivingChk, 3);
            g.Children.Add(hideNotDrivingChk);

            enableChk.Click += (_, _) =>
            {
                if (_syncingUi) return;
                bool enabled = enableChk.IsChecked == true;
                _settings.GetWidget(k).Enabled = enabled;
                hideNotDrivingChk.Opacity = enabled ? 1.0 : 0.45;
                _onSettingsChanged();
            };

            // Individual Scale slider (70% .. 200%)
            var scalePanel = new StackPanel { Margin = new Thickness(8, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
            var scaleHeader = new Grid();
            scaleHeader.Children.Add(new TextBlock { Text = "Масштаб", FontSize = 10, Foreground = FormatHelpers.GetFrozenBrush("#FF9B9BA4") });
            var scaleVal = new TextBlock { Text = "100%", FontFamily = monoFont, FontSize = 10.5, FontWeight = FontWeights.SemiBold, Foreground = FormatHelpers.GetFrozenBrush("#FFF2C94C"), HorizontalAlignment = HorizontalAlignment.Right };
            scaleHeader.Children.Add(scaleVal);
            var scaleSlider = new Slider { Style = sliderStyle, Minimum = 0.55, Maximum = 2.50, SmallChange = 0.05, LargeChange = 0.15 };
            scaleSlider.ValueChanged += (_, e) =>
            {
                if (_syncingUi) return;
                _settings.GetWidget(k).Scale = Math.Round(e.NewValue, 2);
                scaleVal.Text = $"{(int)Math.Round(e.NewValue * 100)}%";
                _onSettingsChanged();
            };
            scalePanel.Children.Add(scaleHeader);
            scalePanel.Children.Add(scaleSlider);
            Grid.SetRowSpan(scalePanel, 2);
            Grid.SetColumn(scalePanel, 1);
            g.Children.Add(scalePanel);

            // Individual Overall Opacity slider
            var opPanel = new StackPanel { Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            var opHeader = new Grid();
            opHeader.Children.Add(new TextBlock { Text = "Яркость", FontSize = 10, Foreground = FormatHelpers.GetFrozenBrush("#FF9B9BA4") });
            var opVal = new TextBlock { Text = "100%", FontFamily = monoFont, FontSize = 10.5, FontWeight = FontWeights.SemiBold, Foreground = FormatHelpers.GetFrozenBrush("#FFF2C94C"), HorizontalAlignment = HorizontalAlignment.Right };
            opHeader.Children.Add(opVal);
            var opSlider = new Slider { Style = sliderStyle, Minimum = 0.35, Maximum = 1.0, SmallChange = 0.05, LargeChange = 0.10 };
            opSlider.ValueChanged += (_, e) =>
            {
                if (_syncingUi) return;
                _settings.GetWidget(k).Opacity = Math.Round(e.NewValue, 2);
                opVal.Text = $"{(int)Math.Round(e.NewValue * 100)}%";
                _onSettingsChanged();
            };
            opPanel.Children.Add(opHeader);
            opPanel.Children.Add(opSlider);
            Grid.SetRowSpan(opPanel, 2);
            Grid.SetColumn(opPanel, 2);
            g.Children.Add(opPanel);

            card.Child = g;
            WidgetsPanel.Children.Add(card);
            _widgetRows[key] = (enableChk, hideNotDrivingChk, scaleSlider, scaleVal, opSlider, opVal);
        }
    }

    public void SyncUiFromSettings()
    {
        _syncingUi = true;
        try
        {
            DemoModeCheck.IsChecked = _settings.DemoMode;
            PopulateSourceCombo();
            SelectSourceComboFromSettings();
            DemoSourceCombo.IsEnabled = _settings.DemoMode;
            RecordTelemetryCheck.IsChecked = _settings.RecordLiveTelemetry;
            SyncTelemetryPagesFromSettings();
            SyncProfilePagesFromSettings();
            UpdateOverviewSourceHint();

            double gs = Math.Clamp(_settings.GlobalScale, 0.70, 2.20);
            QuickScaleSlider.Value = gs;
            AppScaleSlider.Value = gs;
            string gsText = $"{(int)Math.Round(gs * 100)}%";
            QuickScaleVal.Text = gsText;
            AppScaleVal.Text = gsText;

            double bg = Math.Clamp(_settings.BackgroundOpacity, 0.0, 0.95);
            QuickBackdropSlider.Value = bg;
            AppBackdropSlider.Value = bg;
            string bgText = $"{(int)Math.Round(bg * 100)}%";
            QuickBackdropVal.Text = bgText;
            AppBackdropVal.Text = bgText;

            ShowBrandIconsCheck.IsChecked = _settings.ShowCarBrandIcons;
            RelShowHeaderCheck.IsChecked = _settings.ShowRelativeHeader;
            RelShowNumCheck.IsChecked = _settings.ShowRelativeCarNumber;
            RelShowPaceCheck.IsChecked = _settings.ShowRelativePaceDelta;
            RelShowIrCheck.IsChecked = _settings.ShowRelativeIRating;
            RelShowLicCheck.IsChecked = _settings.ShowRelativeLicense;

            StdShowHeaderCheck.IsChecked = _settings.ShowStandingsHeader;
            StdHideQualiCheck.IsChecked = _settings.HideStandingsDuringQualify;
            StdShowNumCheck.IsChecked = _settings.ShowStandingsCarNumber;
            StdShowPosDeltaCheck.IsChecked = _settings.ShowStandingsPosDelta;
            StdShowTireCheck.IsChecked = _settings.ShowStandingsTireCompound;
            StdShowIrCheck.IsChecked = _settings.ShowStandingsIRating;
            StdShowIntervalCheck.IsChecked = _settings.ShowStandingsInterval;
            StdShowDeltaIrCheck.IsChecked = _settings.ShowStandingsDeltaIR;
            StdShowLastLapCheck.IsChecked = _settings.ShowStandingsLastLap;
            StdShowPitsCheck.IsChecked = _settings.ShowStandingsPits;
            StdOnlyMyClassCheck.IsChecked = _settings.StandingsOnlyMyClass;
            StdAnimationsCheck.IsChecked = _settings.StandingsAnimations;
            StandingsRowsText.Text = _settings.StandingsMaxRows.ToString();

            InpShowGraphCheck.IsChecked = _settings.ShowInputsGraph;
            InpShowPedalBarsCheck.IsChecked = _settings.ShowInputsPedalBars;
            InpShowGearCheck.IsChecked = _settings.ShowInputsGearCluster;
            InpShowShiftCheck.IsChecked = _settings.ShowInputsShiftBar;
            InpShowWheelCheck.IsChecked = _settings.ShowInputsSteering;
            InpShowClutchCheck.IsChecked = _settings.ShowInputsClutch;
            InpShowElecCheck.IsChecked = _settings.ShowInputsElectronics;
            InpShowDeltaCheck.IsChecked = _settings.ShowInputsDeltaBar;
            InpShowCornerSpeedCheck.IsChecked = _settings.ShowInputsCornerSpeed;

            double gW = Math.Clamp(_settings.InputsGraphWidth, 140.0, 460.0);
            GraphWidthSlider.Value = gW;
            GraphWidthVal.Text = $"{(int)Math.Round(gW)} px";

            double gSec = Math.Clamp(_settings.InputsGraphSeconds, 1.0, 12.0);
            GraphSecondsSlider.Value = gSec;
            GraphSecondsVal.Text = $"{gSec:0.0} сек";

            double fs = Math.Clamp(_settings.HudFontScale, 0.80, 1.35);
            HudFontScaleSlider.Value = fs;
            HudFontScaleVal.Text = $"{(int)Math.Round(fs * 100)}%";

            UpdateSkinButtons();

            RadarAutoHideCheck.IsChecked = _settings.RadarAutoHideWhenClear;
            OnlyIRacingFocusCheck.IsChecked = _settings.ShowOnlyWhenIRacingFocused;
            AutoHideOutOfSimCheck.IsChecked = _settings.AutoHideOutOfSim;
            AutoCheckUpdatesCheck.IsChecked = _settings.AutoCheckUpdates;
            ImperialUnitsCheck.IsChecked = _settings.UseImperialUnits;
            TimedRaceExtraLapCheck.IsChecked = _settings.FuelTimedRaceExtraLap;
            RefuelRateText.Text = RefuelRateLabel(_settings.FuelRefuelRateLps);
            MapNorthUpCheck.IsChecked = _settings.TrackMapNorthUp;
            UpdateMapRotationButtons();
            FuelMarginText.Text = $"+{_settings.FuelSafetyMarginLaps:0.0} кр";
            UpdateFuelModeButtons();

            UiFontCombo.SelectedItem = _settings.UiFontFamily;
            MonoFontCombo.SelectedItem = _settings.MonoFontFamily;

            UpdateLockButtonVisual();

            foreach (var kv in _widgetRows)
            {
                var layout = _settings.GetWidget(kv.Key);
                kv.Value.Enable.IsChecked = layout.Enabled;
                kv.Value.HideNotDriving.IsChecked = layout.HideWhenNotDriving;
                kv.Value.HideNotDriving.Opacity = layout.Enabled ? 1.0 : 0.45;
                kv.Value.Scale.Value = Math.Clamp(layout.Scale, 0.55, 2.50);
                kv.Value.ScaleVal.Text = $"{(int)Math.Round(layout.Scale * 100)}%";
                kv.Value.Opacity.Value = Math.Clamp(layout.Opacity, 0.35, 1.0);
                kv.Value.OpacityVal.Text = $"{(int)Math.Round(layout.Opacity * 100)}%";
            }

            UpdateSelectedCoordsDisplay();
        }
        finally
        {
            _syncingUi = false;
        }
    }

    public void UpdateConnectionStatus(TelemetrySnapshot snap)
    {
        // Colour by state; text names the source for non-live data so demo is never mistaken for live.
        (string accent, string fg) = snap.State switch
        {
            ConnectionState.OnTrack => ("22C55E", "#FFDCFCE7"),
            ConnectionState.InPits or ConnectionState.InGarage or ConnectionState.InSession
                or ConnectionState.Spectating or ConnectionState.Replay => ("38BDF8", "#FFE0F2FE"),
            ConnectionState.ProcessingError => ("EF4444", "#FFFEE2E2"),
            ConnectionState.Reconnecting => ("FF8A3D", "#FFFFE4CC"),
            _ => ("9B9BA4", "#FFE4E4E7"), // waiting for iRacing is not a problem: neutral
        };
        if (snap.IsDemo && snap.IsConnected) (accent, fg) = ("A78BFA", "#FFEDE9FE");

        StatusBadge.Background = FormatHelpers.GetFrozenBrush("#1A" + accent);
        StatusBadge.BorderBrush = FormatHelpers.GetFrozenBrush("#44" + accent);
        StatusDot.Fill = FormatHelpers.GetFrozenBrush("#FF" + accent);
        StatusText.Foreground = FormatHelpers.GetFrozenBrush(fg);

        string state = snap.State switch
        {
            ConnectionState.Disconnected => snap.IsDemo ? "Источник недоступен" : "Ожидание iRacing",
            ConnectionState.WaitingForTelemetry => "Ожидание телеметрии",
            ConnectionState.Reconnecting => "Переподключение…",
            ConnectionState.InSession => "В меню сессии",
            ConnectionState.InGarage => "В гараже",
            ConnectionState.InPits => "На пит-лейне",
            ConnectionState.OnTrack => "За рулём",
            ConnectionState.Spectating => "Наблюдение",
            ConnectionState.Replay => "Повтор",
            ConnectionState.ProcessingError => "Ошибка обработки",
            _ => snap.State.ToString()
        };
        string src = snap.Source switch
        {
            Core.Telemetry.Sdk.DataSourceKind.Live => "iRacing",
            Core.Telemetry.Sdk.DataSourceKind.Demo => "ДЕМО",
            Core.Telemetry.Sdk.DataSourceKind.Simulation => "СИМ",
            Core.Telemetry.Sdk.DataSourceKind.Playback => snap.Playback is { Paused: true } or { Ended: true } ? "ФАЙЛ (пауза)" : "ФАЙЛ",
            _ => ""
        };
        StatusText.Text = $"{src} • {state}";
        UpdateRaceControlEntry();
        UpdateTelemetryPages(snap);
        UpdateProfilePages(snap);
        UpdateOverviewNow(snap);
    }

    private void PopulateSourceCombo()
    {
        if (DemoSourceCombo.Items.Count > 0) return;
        DemoSourceCombo.Items.Add(new ComboBoxItem { Content = "Витрина (анимация для превью)", Tag = "Showcase" });
        foreach (var def in Core.Telemetry.Simulation.ScenarioLibrary.All)
            DemoSourceCombo.Items.Add(new ComboBoxItem { Content = "Сценарий: " + def.Title, Tag = "Scenario:" + def.Id, ToolTip = def.Description });
        DemoSourceCombo.Items.Add(new ComboBoxItem { Content = "Воспроизвести запись…", Tag = "Playback" });
    }

    private void SelectSourceComboFromSettings()
    {
        string want = _settings.DemoSource switch
        {
            "Scenario" => "Scenario:" + _settings.DemoScenario,
            "Playback" => "Playback",
            _ => "Showcase"
        };
        foreach (ComboBoxItem item in DemoSourceCombo.Items)
            if ((string)item.Tag == want) { DemoSourceCombo.SelectedItem = item; return; }
        DemoSourceCombo.SelectedIndex = 0;
    }

    private void DemoSource_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingUi || _settings == null || DemoSourceCombo.SelectedItem is not ComboBoxItem item) return;
        string tag = (string)item.Tag;
        if (tag == "Playback")
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Filter = "ApexHUD telemetry (*.ahtel)|*.ahtel",
                InitialDirectory = Core.Telemetry.Replay.TelemetryRecorder.DefaultDirectory
            };
            if (dlg.ShowDialog(this) != true)
            {
                _syncingUi = true;
                try { SelectSourceComboFromSettings(); } finally { _syncingUi = false; }
                return;
            }
            _settings.PlaybackFile = dlg.FileName;
            _settings.DemoSource = "Playback";
        }
        else if (tag.StartsWith("Scenario:", StringComparison.Ordinal))
        {
            _settings.DemoSource = "Scenario";
            _settings.DemoScenario = tag.Substring("Scenario:".Length);
        }
        else _settings.DemoSource = "Showcase";
        _onSettingsChanged();
    }

    private void RecordTelemetry_Click(object sender, RoutedEventArgs e)
    {
        _settings.RecordLiveTelemetry = RecordTelemetryCheck.IsChecked == true;
        RecordLiveCheck.IsChecked = _settings.RecordLiveTelemetry; // same setting on the recordings page
        _onSettingsChanged();
    }

    public void ToggleLock()
    {
        _settings.Locked = !_settings.Locked;
        UpdateLockButtonVisual();
        _onSettingsChanged();
    }

    private void UpdateLockButtonVisual()
    {
        if (_settings.Locked)
        {
            LockButton.Style = (Style)FindResource("ModernButton");
            LockButton.Content = "Разблокировать HUD";
        }
        else
        {
            LockButton.Style = (Style)FindResource("ModernPrimaryButton");
            LockButton.Content = "Закрепить для гонки";
        }
        if (OverviewShown) UpdateOverviewOverlay();
    }

    private void GlobalScale_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_syncingUi || _settings == null) return;
        double val = Math.Round(e.NewValue, 2);
        _settings.GlobalScale = val;
        SyncUiFromSettings();
        _onSettingsChanged();
    }

    private void BackdropOpacity_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_syncingUi || _settings == null) return;
        double val = Math.Round(e.NewValue, 2);
        _settings.BackgroundOpacity = val;
        SyncUiFromSettings();
        _onSettingsChanged();
    }

    private void QuickScalePreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string s &&
            double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double val))
        {
            _settings.GlobalScale = val;
            SyncUiFromSettings();
            _onSettingsChanged();
        }
    }

    private void UpdateSkinButtons()
    {
        if (SkinIRacingBtn == null || SkinCarbonBtn == null) return;
        var primary = (Style)FindResource("ModernPrimaryButton");
        var normal = (Style)FindResource("ModernButton");
        bool isNative = string.Equals(_settings.UiSkin, "IRacingNative", StringComparison.OrdinalIgnoreCase);
        SkinIRacingBtn.Style = isNative ? primary : normal;
        SkinCarbonBtn.Style = isNative ? normal : primary;
    }

    private void SkinIRacing_Click(object sender, RoutedEventArgs e)
    {
        _settings.UiSkin = "IRacingNative";
        _settings.ThemePreset = "IRacingNative";
        _settings.BackgroundOpacity = 0.90;
        SyncUiFromSettings();
        _onSettingsChanged();
    }

    private void SkinCarbon_Click(object sender, RoutedEventArgs e)
    {
        _settings.UiSkin = "ApexCarbon";
        _settings.ThemePreset = "CarbonGlass";
        _settings.BackgroundOpacity = 0.62;
        SyncUiFromSettings();
        _onSettingsChanged();
    }

    private void PresetCarbon_Click(object sender, RoutedEventArgs e)
    {
        _settings.ThemePreset = "CarbonGlass";
        _settings.BackgroundOpacity = 0.60;
        SyncUiFromSettings();
        _onSettingsChanged();
    }

    private void PresetStealth_Click(object sender, RoutedEventArgs e)
    {
        _settings.ThemePreset = "Stealth";
        _settings.BackgroundOpacity = 0.28;
        SyncUiFromSettings();
        _onSettingsChanged();
    }

    private void PresetBroadcast_Click(object sender, RoutedEventArgs e)
    {
        _settings.ThemePreset = "Broadcast";
        _settings.BackgroundOpacity = 0.82;
        SyncUiFromSettings();
        _onSettingsChanged();
    }

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
            DragMove();
    }

    private void ToggleLock_Click(object sender, RoutedEventArgs e) => ToggleLock();

    private void ResetLayout_Click(object sender, RoutedEventArgs e)
    {
        _onResetLayout();
        SyncUiFromSettings();
    }

    private void DemoMode_Click(object sender, RoutedEventArgs e)
    {
        _settings.DemoMode = DemoModeCheck.IsChecked == true;
        DemoSourceCombo.IsEnabled = _settings.DemoMode;
        UpdateOverviewSourceHint();
        _onSettingsChanged();
    }

    private void PrefsChanged_Click(object sender, RoutedEventArgs e)
    {
        _settings.ShowCarBrandIcons = ShowBrandIconsCheck.IsChecked == true;
        _settings.ShowRelativeHeader = RelShowHeaderCheck.IsChecked == true;
        _settings.ShowRelativeCarNumber = RelShowNumCheck.IsChecked == true;
        _settings.ShowRelativePaceDelta = RelShowPaceCheck.IsChecked == true;
        _settings.ShowRelativeIRating = RelShowIrCheck.IsChecked == true;
        _settings.ShowRelativeLicense = RelShowLicCheck.IsChecked == true;

        _settings.ShowStandingsHeader = StdShowHeaderCheck.IsChecked == true;
        _settings.HideStandingsDuringQualify = StdHideQualiCheck.IsChecked == true;
        _settings.ShowStandingsCarNumber = StdShowNumCheck.IsChecked == true;
        _settings.ShowStandingsPosDelta = StdShowPosDeltaCheck.IsChecked == true;
        _settings.ShowStandingsTireCompound = StdShowTireCheck.IsChecked == true;
        _settings.ShowStandingsIRating = StdShowIrCheck.IsChecked == true;
        _settings.ShowStandingsInterval = StdShowIntervalCheck.IsChecked == true;
        _settings.ShowStandingsDeltaIR = StdShowDeltaIrCheck.IsChecked == true;
        _settings.ShowStandingsLastLap = StdShowLastLapCheck.IsChecked == true;
        _settings.ShowStandingsPits = StdShowPitsCheck.IsChecked == true;
        _settings.StandingsOnlyMyClass = StdOnlyMyClassCheck.IsChecked == true;
        _settings.StandingsAnimations = StdAnimationsCheck.IsChecked == true;

        _settings.ShowInputsGraph = InpShowGraphCheck.IsChecked == true;
        _settings.ShowInputsPedalBars = InpShowPedalBarsCheck.IsChecked == true;
        _settings.ShowInputsGearCluster = InpShowGearCheck.IsChecked == true;
        _settings.ShowInputsShiftBar = InpShowShiftCheck.IsChecked == true;
        _settings.ShowInputsSteering = InpShowWheelCheck.IsChecked == true;
        _settings.ShowInputsClutch = InpShowClutchCheck.IsChecked == true;
        _settings.ShowInputsElectronics = InpShowElecCheck.IsChecked == true;
        _settings.ShowInputsDeltaBar = InpShowDeltaCheck.IsChecked == true;
        _settings.ShowInputsCornerSpeed = InpShowCornerSpeedCheck.IsChecked == true;

        _settings.RadarAutoHideWhenClear = RadarAutoHideCheck.IsChecked == true;
        _settings.ShowOnlyWhenIRacingFocused = OnlyIRacingFocusCheck.IsChecked == true;
        _settings.AutoHideOutOfSim = AutoHideOutOfSimCheck.IsChecked == true;
        _settings.AutoCheckUpdates = AutoCheckUpdatesCheck.IsChecked == true;
        _settings.UseImperialUnits = ImperialUnitsCheck.IsChecked == true;
        _settings.FuelTimedRaceExtraLap = TimedRaceExtraLapCheck.IsChecked == true;
        _settings.TrackMapNorthUp = MapNorthUpCheck.IsChecked == true;
        _onSettingsChanged();
    }

    private void StandingsRowsMinus_Click(object sender, RoutedEventArgs e)
    {
        _settings.StandingsMaxRows = Math.Max(4, _settings.StandingsMaxRows - 1);
        StandingsRowsText.Text = _settings.StandingsMaxRows.ToString();
        _onSettingsChanged();
    }

    private void StandingsRowsPlus_Click(object sender, RoutedEventArgs e)
    {
        _settings.StandingsMaxRows = Math.Min(18, _settings.StandingsMaxRows + 1);
        StandingsRowsText.Text = _settings.StandingsMaxRows.ToString();
        _onSettingsChanged();
    }

    private void FuelMarginMinus_Click(object sender, RoutedEventArgs e)
    {
        _settings.FuelSafetyMarginLaps = Math.Max(0.0, Math.Round(_settings.FuelSafetyMarginLaps - 0.5, 1));
        FuelMarginText.Text = $"+{_settings.FuelSafetyMarginLaps:0.0} кр";
        _onSettingsChanged();
    }

    /// <summary>0 = automatic; a manual rate is 0.3–15 L/s (the range TelemetryConfig accepts).</summary>
    internal static string RefuelRateLabel(float lps) =>
        lps is >= 0.3f and <= 15f ? lps.ToString("0.0", CultureInfo.InvariantCulture) + " л/с" : "авто";

    internal static float RefuelRateStep(float lps, int direction)
    {
        bool manual = lps is >= 0.3f and <= 15f;
        if (direction > 0) return manual ? Math.Min(15f, MathF.Round(lps + 0.1f, 1)) : 2.0f;
        if (!manual) return 0f;
        float down = MathF.Round(lps - 0.1f, 1);
        return down < 0.3f ? 0f : down; // below the range: back to automatic
    }

    private void RefuelRateMinus_Click(object sender, RoutedEventArgs e) => SetRefuelRate(RefuelRateStep(_settings.FuelRefuelRateLps, -1));
    private void RefuelRatePlus_Click(object sender, RoutedEventArgs e) => SetRefuelRate(RefuelRateStep(_settings.FuelRefuelRateLps, +1));

    private void SetRefuelRate(float lps)
    {
        _settings.FuelRefuelRateLps = lps;
        RefuelRateText.Text = RefuelRateLabel(lps);
        _onSettingsChanged();
    }

    private void MapRotation_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag } || !int.TryParse(tag, NumberStyles.Integer, CultureInfo.InvariantCulture, out int deg)) return;
        _settings.TrackMapRotation = deg;
        UpdateMapRotationButtons();
        _onSettingsChanged();
    }

    private void UpdateMapRotationButtons()
    {
        var primary = (Style)FindResource("ModernPrimaryButton");
        var normal = (Style)FindResource("ModernButton");
        int rot = ((_settings.TrackMapRotation % 360) + 360) % 360;
        MapRot0Btn.Style = rot == 0 ? primary : normal;
        MapRot90Btn.Style = rot == 90 ? primary : normal;
        MapRot180Btn.Style = rot == 180 ? primary : normal;
        MapRot270Btn.Style = rot == 270 ? primary : normal;
    }

    private void FuelMarginPlus_Click(object sender, RoutedEventArgs e)
    {
        _settings.FuelSafetyMarginLaps = Math.Min(5.0, Math.Round(_settings.FuelSafetyMarginLaps + 0.5, 1));
        FuelMarginText.Text = $"+{_settings.FuelSafetyMarginLaps:0.0} кр";
        _onSettingsChanged();
    }

    public void ApplyUpdateCheckResult(UpdateCheckResult result, bool silent)
    {
        if (result.UpdateAvailable)
        {
            _availableUpdate = result;
            UpdateBanner.Visibility = Visibility.Visible;
            UpdateBannerTitle.Text = $"Доступна {result.LatestTag}";
            UpdateInstallBtn.IsEnabled = true;
            UpdateProgressBar.Visibility = Visibility.Collapsed;
            UpdateStatusText.Text = $"Доступна новая версия {result.LatestTag} (текущая v{UpdateService.CurrentVersionString})";
            if (result.CanAutoInstall)
            {
                // Only a release whose signed manifest verified against a key built into this app
                UpdateBannerSub.Text = UpdateService.IsInstalledBuild()
                    ? "Установится поверх текущей версии"
                    : "Скачает, проверит подпись и перезапустит ApexHUD";
                UpdateInstallBtn.Content = "Обновить сейчас";
                UpdateDetailText.Text = "Файл будет установлен только после проверки подписанного манифеста релиза";
            }
            else
            {
                // Notify-only: nothing is downloaded or started by the app
                string why = result.VerificationMessage ?? "Автоустановка недоступна — скачай обновление со страницы релиза.";
                UpdateBannerSub.Text = why;
                UpdateInstallBtn.Content = "Открыть страницу релиза";
                UpdateDetailText.Text = why;
            }
        }
        else if (result.Success)
        {
            _availableUpdate = null;
            UpdateBanner.Visibility = Visibility.Collapsed;
            UpdateStatusText.Text = $"Установлена актуальная версия v{UpdateService.CurrentVersionString}";
            UpdateDetailText.Text = $"Последний релиз на GitHub: {result.LatestTag}";
        }
        else if (!silent)
        {
            UpdateStatusText.Text = $"Не удалось проверить обновления ({result.ErrorMessage})";
            UpdateDetailText.Text = "Проверь подключение к интернету или открой GitHub вручную";
        }
    }

    public void TriggerManualUpdateCheck()
    {
        TabHudPrefs.IsChecked = true;
        PageHudPrefs.ScrollToBottom();
        _ = RunManualUpdateCheckAsync();
    }

    private async void CheckUpdates_Click(object sender, RoutedEventArgs e)
    {
        await RunManualUpdateCheckAsync();
    }

    private async Task RunManualUpdateCheckAsync()
    {
        if (_updateBusy) return;
        _updateBusy = true;
        CheckUpdatesBtn.IsEnabled = false;
        CheckUpdatesBtn.Content = "Проверка...";
        UpdateStatusText.Text = "Проверяю GitHub Releases...";
        UpdateDetailText.Text = $"Репозиторий: {UpdateService.RepoOwner}/{UpdateService.RepoName}";

        try
        {
            var result = await UpdateService.CheckForUpdateAsync();
            ApplyUpdateCheckResult(result, silent: false);
        }
        finally
        {
            CheckUpdatesBtn.Content = "Проверить";
            CheckUpdatesBtn.IsEnabled = true;
            _updateBusy = false;
        }
    }

    private async void InstallUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (_updateBusy || _availableUpdate == null) return;
        if (!_availableUpdate.CanAutoInstall)
        {
            UpdateService.OpenReleasesPage(_availableUpdate.ReleaseUrl);
            return;
        }
        _updateBusy = true;
        UpdateInstallBtn.IsEnabled = false;
        CheckUpdatesBtn.IsEnabled = false;
        UpdateInstallBtn.Content = "Скачивание...";
        UpdateBannerSub.Text = "Подключение к GitHub...";
        UpdateProgressBar.Value = 0;
        UpdateProgressBar.Visibility = Visibility.Visible;

        var progress = new Progress<(double Progress, long DownloadedBytes, long TotalBytes)>(p =>
        {
            int pct = (int)Math.Round(p.Progress * 100.0);
            UpdateProgressBar.Value = pct;
            if (p.TotalBytes > 0)
            {
                double doneMb = p.DownloadedBytes / (1024.0 * 1024.0);
                double totMb = p.TotalBytes / (1024.0 * 1024.0);
                UpdateBannerSub.Text = $"Скачивание {pct}% ({doneMb:0.0} / {totMb:0.0} МБ)";
            }
            else
            {
                double doneKb = p.DownloadedBytes / 1024.0;
                UpdateBannerSub.Text = $"Скачивание {doneKb:0} КБ...";
            }
        });

        var (readyToExit, error) = await UpdateService.DownloadAndLaunchUpdateAsync(_availableUpdate, progress);
        if (readyToExit)
        {
            UpdateInstallBtn.Content = "Перезапуск...";
            UpdateBannerSub.Text = "Применение обновления...";
            _onExitApp();
            return;
        }

        UpdateProgressBar.Visibility = Visibility.Collapsed;
        UpdateBannerSub.Text = error ?? "Ошибка загрузки обновления";
        UpdateDetailText.Text = error ?? "Ошибка загрузки обновления";
        UpdateInstallBtn.Content = "Повторить";
        UpdateInstallBtn.IsEnabled = true;
        CheckUpdatesBtn.IsEnabled = true;
        _updateBusy = false;
    }

    private void OpenReleases_Click(object sender, RoutedEventArgs e)
        => UpdateService.OpenReleasesPage(_availableUpdate?.ReleaseUrl);

    // ---- Race Control entry and the About page (UI-05, 05 §10, 02 §8) ----

    private RaceControlHost? _raceControlHost;
    private Action<RaceControlOpenReason>? _openRaceControl;

    /// <summary>
    /// The Race Control host (INT-01), set by the app after it is created. The history line reads only its in-memory
    /// state (volatile fields, no IO). Null: Race Control is not available and the button is disabled.
    /// </summary>
    public RaceControlHost? RaceControlHost
    {
        get => _raceControlHost;
        set { _raceControlHost = value; UpdateRaceControlEntry(); }
    }

    /// <summary>
    /// The app's open path for the Race Control window — the same one the tray and the hotkey use (one window, 10 §7.1).
    /// The Hub passes <see cref="RaceControlOpenReason.HubButton"/>: the only reason that may restore a minimized window.
    /// Null: the button is disabled.
    /// </summary>
    public Action<RaceControlOpenReason>? OpenRaceControl
    {
        get => _openRaceControl;
        set { _openRaceControl = value; UpdateRaceControlEntry(); }
    }

    private void RaceControlButton_Click(object sender, RoutedEventArgs e)
    {
        RequestRaceControl(_openRaceControl);
        UpdateRaceControlEntry(); // the first open starts collection (04 §10)
    }

    /// <summary>The Hub button's request: the open path with <see cref="RaceControlOpenReason.HubButton"/>; false when there is none.</summary>
    internal static bool RequestRaceControl(Action<RaceControlOpenReason>? open)
    {
        if (open == null) return false;
        open(RaceControlOpenReason.HubButton);
        return true;
    }

    /// <summary>UI thread: button state and the history line. Skipped while the Hub is hidden in the tray.</summary>
    private void UpdateRaceControlEntry()
    {
        if (RaceControlButton == null || RaceControlStatusText == null) return;
        bool available = _raceControlHost != null && _openRaceControl != null;
        if (RaceControlButton.IsEnabled != available) RaceControlButton.IsEnabled = available;
        if (!IsVisible) return;

        string line = RaceControlStatusLine(_raceControlHost, canOpen: _openRaceControl != null);
        if (!string.Equals(RaceControlStatusText.Text, line, StringComparison.Ordinal))
            RaceControlStatusText.Text = line;
    }

    /// <summary>The history line from the host's in-memory state only (volatile reads, no IO, no waiting).</summary>
    internal static string RaceControlStatusLine(RaceControlHost? host, bool canOpen) =>
        host == null
            ? RaceControlStatusLine(false, false, false, HistoryRecordingMode.Off, null)
            : RaceControlStatusLine(canOpen, host.IsCollecting, host.IsWindowOpen, host.HistoryRecording,
                host.History?.Current.Runtime.Recording);

    /// <summary>
    /// The history line under the button (05 §10, 04 §10). Collection: off until the window is first opened; on while the
    /// window is open; with the window closed and recording Off it goes on only to the end of the current race. Disk: the
    /// history thread's own recording state while collecting (<paramref name="live"/>), otherwise the setting.
    /// </summary>
    internal static string RaceControlStatusLine(bool available, bool collecting, bool windowOpen,
        HistoryRecordingMode setting, HistoryRecordingState? live)
    {
        if (!available) return "Race Control недоступен";
        string collection = !collecting ? "выкл"
            : windowOpen || setting != HistoryRecordingMode.Off ? "идёт"
            : "идёт до конца гонки";
        string disk = (collecting ? live : null) switch
        {
            HistoryRecordingState.Recording => "вкл",
            HistoryRecordingState.MemoryOnly => "только в памяти",
            HistoryRecordingState.Off => "выкл",
            _ => setting == HistoryRecordingMode.LiveRaces ? "вкл" : "выкл",
        };
        return $"Сбор истории: {collection}\nЗапись на диск: {disk}";
    }

    /// <summary>The About page: version and the iRacing rules text exactly as ComplianceText has it (COMP-03).</summary>
    private void InitAboutPage()
    {
        AboutVersionText.Text = $"ApexHUD v{UpdateService.CurrentVersionString}";
        AboutComplianceTitle.Text = ComplianceText.Ru.Title;
        AboutComplianceShort.Text = ComplianceText.Ru.Short;
        AboutCompliancePanel.Children.Clear();
        foreach (string paragraph in AboutParagraphs)
            AboutCompliancePanel.Children.Add(new TextBlock
            {
                Text = paragraph,
                FontSize = 12,
                Foreground = FormatHelpers.GetFrozenBrush("#FFC9C9CF"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 8)
            });
        AboutRulesReviewedText.Text = $"Дата последней сверки с правилами iRacing: {ComplianceText.RulesReviewedOn}";
    }

    /// <summary>The paragraphs the About page shows: the Russian ComplianceText, unchanged (the Hub is in Russian).</summary>
    internal static IReadOnlyList<string> AboutParagraphs => ComplianceText.Ru.Paragraphs;

    private void MinimizeToTray_Click(object sender, RoutedEventArgs e) => _onMinimizeToTray();
    private void ExitApp_Click(object sender, RoutedEventArgs e) => _onExitApp();
}
