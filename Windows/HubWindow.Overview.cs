using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using ApexHUD.Core.Diagnostics;
using ApexHUD.Core.Input;
using ApexHUD.Core.Settings;
using ApexHUD.Core.Telemetry;
using ApexHUD.Core.Telemetry.Sdk;

namespace ApexHUD.Windows;

/// <summary>
/// Hub page "Обзор" (the page the Hub opens on): what ApexHUD is doing right now — source and connection, track, car
/// and session; the overlay (layout profile, widgets, lock); recording; the app's health — with the switches that
/// change them. The snapshot rows follow the snapshots; widget counts, log counters and process load are refreshed
/// once a second. Nothing runs while the page is not shown or the Hub is in the tray.
/// </summary>
public partial class HubWindow
{
    private const string OvText = "#FFE4E4E7";
    private const string OvMuted = "#FF9B9BA4";
    private const string OvGood = "#FF86EFAC";
    private const string OvWarn = "#FFFFB067";
    private const string OvBad = "#FFF87171";

    private DispatcherTimer? _ovTimer;
    private readonly Dictionary<string, TextBlock> _ovValues = new();
    private TelemetrySnapshot? _ovSnapshot;
    private (int Visible, int Enabled, string? HiddenReason)? _ovWindows; // from the last diagnostics context
    private bool _ovRefreshFailed;

    private bool OverviewShown => IsVisible && PageOverview.Visibility == Visibility.Visible;

    private void InitOverviewPage()
    {
        BuildOverviewRows(OvNowGrid, "Подключение", "Данные", "Трасса", "Автомобиль", "Сессия");
        BuildOverviewRows(OvOverlayGrid, "Виджеты", "Режим");
        BuildOverviewRows(OvHealthGrid, "Журнал", "Горячие клавиши", "Нагрузка");
        IsVisibleChanged += (_, _) => UpdateOverviewTimer();
    }

    private void BuildOverviewRows(Grid grid, params string[] labels)
    {
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(118) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (int i = 0; i < labels.Length; i++)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var label = new TextBlock
            {
                Text = labels[i],
                FontSize = 11.5,
                Foreground = FormatHelpers.GetFrozenBrush(OvMuted),
                Margin = new Thickness(0, 3, 10, 3)
            };
            var value = new TextBlock
            {
                Text = "—",
                FontSize = 11.5,
                Foreground = FormatHelpers.GetFrozenBrush(OvText),
                Margin = new Thickness(0, 3, 0, 3),
                TextWrapping = TextWrapping.Wrap
            };
            Grid.SetRow(label, i);
            Grid.SetRow(value, i);
            Grid.SetColumn(value, 1);
            grid.Children.Add(label);
            grid.Children.Add(value);
            _ovValues[labels[i]] = value;
        }
    }

    private void OvSet(string row, string text, string color = OvText)
    {
        if (!_ovValues.TryGetValue(row, out var tb)) return;
        if (tb.Text != text) tb.Text = text;
        var brush = FormatHelpers.GetFrozenBrush(color);
        if (!ReferenceEquals(tb.Foreground, brush)) tb.Foreground = brush;
    }

    /// <summary>The value shown in a row (the visual test reads it).</summary>
    internal string OverviewValue(string row) => _ovValues.TryGetValue(row, out var tb) ? tb.Text : "";

    // ------------------------------------------------------------------ refresh

    /// <summary>Called on navigation.</summary>
    private void OnOverviewShown() => UpdateOverviewTimer();

    private void UpdateOverviewTimer()
    {
        if (!OverviewShown)
        {
            _ovTimer?.Stop();
            return;
        }
        if (_ovTimer == null)
        {
            _ovTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
            _ovTimer.Tick += (_, _) => RefreshOverview();
        }
        if (!_ovTimer.IsEnabled)
        {
            RefreshOverview();
            _ovTimer.Start();
        }
    }

    /// <summary>The whole page: when it is shown, then once a second.</summary>
    internal void RefreshOverview()
    {
        DiagnosticContext? ctx = null;
        try
        {
            ctx = _diagnosticsProvider?.Invoke();
            _ovRefreshFailed = false;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            // Process counters can fail transiently: the rows keep their last values
            if (!_ovRefreshFailed) Log.Warn("Hub", "Overview refresh failed: " + ex.Message);
            _ovRefreshFailed = true;
        }
        if (ctx != null) _ovWindows = (ctx.VisibleWidgets, ctx.EnabledWidgets, ctx.OverlaysHiddenReason);
        if (_ovSnapshot != null) ShowOverviewSnapshot(_ovSnapshot);
        UpdateOverviewOverlay();
        UpdateOverviewHealth(ctx);
    }

    /// <summary>From <see cref="UpdateConnectionStatus"/> (every snapshot).</summary>
    private void UpdateOverviewNow(TelemetrySnapshot snap)
    {
        _ovSnapshot = snap;
        if (OverviewShown) ShowOverviewSnapshot(snap);
    }

    private void ShowOverviewSnapshot(TelemetrySnapshot snap)
    {
        var h = snap.Session;
        OvSet("Подключение", StatusText.Text, snap.State switch
        {
            ConnectionState.ProcessingError => OvBad,
            ConnectionState.Reconnecting => OvWarn,
            _ when snap.IsDemo && snap.IsConnected => "#FFC4B5FD", // as the badge: demo data is never green
            ConnectionState.OnTrack => OvGood,
            _ => OvText
        });

        if (!snap.IsConnected) OvSet("Данные", "нет источника", OvMuted);
        else if (snap.IsHeld) OvSet("Данные", "воспроизведение на паузе");
        else if (snap.Freshness == DataFreshness.Fresh)
        {
            double fps = snap.Diagnostics?.SourceFps ?? 0;
            OvSet("Данные", fps > 0 ? "поступают · " + fps.ToString("0", Inv) + " кадров/с" : "поступают");
        }
        else if (snap.Freshness == DataFreshness.Stale)
            OvSet("Данные", "нет новых кадров " + snap.DataAgeSeconds.ToString("0.0", Inv) + " с — виджеты показывают последние значения", OvWarn);
        else OvSet("Данные", "нет источника", OvMuted);

        bool session = snap.IsConnected;
        OvSet("Трасса", session && !string.IsNullOrWhiteSpace(h.TrackName) ? h.TrackName : "—", session ? OvText : OvMuted);
        string car = h.PlayerCarName ?? "";
        OvSet("Автомобиль", car.Length > 0 ? car : session ? "— (своей машины нет: наблюдение, или данные ещё не пришли)" : "—",
            car.Length > 0 ? OvText : OvMuted);
        OvSet("Сессия", session ? SessionLine(h) : "—", session ? OvText : OvMuted);

        var (state, color, reason) = RecordingState(snap);
        OvRecordText.Text = state;
        OvRecordText.Foreground = FormatHelpers.GetFrozenBrush(color);
        OvRecordReason.Text = reason;
        OvRecordReason.Visibility = reason.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>"Гонка · круг 5 из 20 · осталось 12:34"; laps and the clock only when iRacing gives them.</summary>
    internal static string SessionLine(SessionHeaderTelemetry h)
    {
        string kind = LayoutProfiles.SessionKind(h.SessionType, h.IsRaceSession, h.IsQualifySession);
        if (kind.Length == 0) return "—";
        var parts = new List<string>
        {
            kind switch { "Race" => "Гонка", "Qualify" => "Квалификация", _ => "Практика" }
        };
        if (h.IsSessionFinished) parts.Add("финиш");
        else
        {
            if (h.CurrentLap > 0)
                parts.Add(h.TotalLaps > 0
                    ? "круг " + h.CurrentLap.ToString(Inv) + " из " + h.TotalLaps.ToString(Inv)
                    : "круг " + h.CurrentLap.ToString(Inv));
            if (h.HasTimeLimit && h.TimeRemainingSeconds > 0) parts.Add("осталось " + DiagnosticReport.Clock(h.TimeRemainingSeconds));
        }
        if (h.IsOfficial) parts.Add("официальная");
        return string.Join(" · ", parts);
    }

    private void UpdateOverviewOverlay()
    {
        var on = WidgetDefs.Where(d => _settings.GetWidget(d.Key).Enabled).Select(d => d.Label).ToList();
        if (on.Count == 0) OvSet("Виджеты", "все выключены — включи нужные на странице «Виджеты»", OvWarn);
        else
        {
            string text = string.Join(", ", on);
            bool hidden = false;
            if (_ovWindows is { } w && w.Enabled > 0)
            {
                text += " · на экране " + w.Visible.ToString(Inv) + " из " + w.Enabled.ToString(Inv);
                if (w.HiddenReason != null)
                {
                    text += ": " + w.HiddenReason;
                    hidden = true;
                }
            }
            OvSet("Виджеты", text, hidden ? OvWarn : OvText);
        }

        string key = Binding(HotkeyAction.ToggleLock);
        string keyText = key.Length > 0 && HotkeyProblem(HotkeyAction.ToggleLock) == null ? " · " + key : "";
        if (_settings.Locked) OvSet("Режим", "закреплён — клики проходят в игру" + keyText);
        else OvSet("Режим", "не закреплён — виджеты двигаются мышью" + keyText, "#FFF2C94C");
    }

    private void UpdateOverviewHealth(DiagnosticContext? ctx)
    {
        int errors = Log.ErrorCount, warnings = Log.WarningCount;
        OvSet("Журнал", (errors == 0 ? "ошибок нет" : "ошибок: " + errors.ToString(Inv))
                        + " · предупреждений: " + warnings.ToString(Inv) + " (с запуска)",
            errors > 0 ? OvBad : OvText);

        if (_hotkeys == null) OvSet("Горячие клавиши", "недоступны — не удалось создать окно для них (подробности в журнале)", OvWarn);
        else if (_hotkeys.Summary() is { } problems) OvSet("Горячие клавиши", "не работают: " + problems, OvWarn);
        else
        {
            int active = _hotkeys.Active.Count;
            OvSet("Горячие клавиши", active == 0 ? "не назначены" : "работают: " + active.ToString(Inv), active == 0 ? OvMuted : OvText);
        }

        if (ctx?.Process is not { } p)
        {
            if (ctx != null) OvSet("Нагрузка", "—", OvMuted);
            return;
        }
        string cpu = double.IsNaN(p.CpuPercent) ? "…" : p.CpuPercent.ToString("0.0", Inv) + " %";
        string load = "ЦП " + cpu + " · память " + (p.WorkingSetBytes / 1048576.0).ToString("0", Inv) + " МБ";
        if (!double.IsNaN(ctx.UiLatencyMsAvg))
            load += " · задержка UI " + ctx.UiLatencyMsAvg.ToString("0.0", Inv) + " мс (макс. " + ctx.UiLatencyMsMax.ToString("0.0", Inv) + ")";
        OvSet("Нагрузка", load);
    }

    /// <summary>Part of <see cref="SyncUiFromSettings"/>; also after the demo switch.</summary>
    private void UpdateOverviewSourceHint()
    {
        OvSourceHint.Text = _settings.DemoMode
            ? "Виджеты показывают демо-данные, не iRacing."
            : "Живая телеметрия iRacing. Демо — чтобы настроить виджеты без симулятора.";
        if (OverviewShown) UpdateOverviewOverlay();
    }

    /// <summary>The quick profile switch: the same list as the "Профили раскладок" page, the live profile selected.
    /// Items are rebuilt only when the names change, so a switch started from this combo (which re-syncs the whole Hub)
    /// does not clear the combo inside its own selection change.</summary>
    private void RebuildOverviewProfiles()
    {
        bool was = _syncingUi;
        _syncingUi = true;
        try
        {
            var names = _settings.Profiles.Select(p => p.Name).ToList();
            bool same = OvProfileCombo.Items.Count == names.Count
                        && OvProfileCombo.Items.Cast<ComboBoxItem>().Select(i => (string)i.Tag).SequenceEqual(names, StringComparer.Ordinal);
            if (!same)
            {
                OvProfileCombo.Items.Clear();
                foreach (string name in names)
                    OvProfileCombo.Items.Add(new ComboBoxItem { Content = name, Tag = name });
            }
            foreach (ComboBoxItem item in OvProfileCombo.Items)
            {
                var p = LayoutProfiles.Find(_settings, (string)item.Tag);
                if (p != null) item.ToolTip = ProfileTooltip(p);
                if (p != null && IsActiveProfile(p)) OvProfileCombo.SelectedItem = item;
            }
        }
        finally
        {
            _syncingUi = was;
        }
    }

    private void OvProfile_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingUi || OvProfileCombo.SelectedItem is not ComboBoxItem { Tag: string name }) return;
        if (string.Equals(name, _settings.ActiveProfile, StringComparison.OrdinalIgnoreCase)) return;
        ActivateProfile(name);
        RebuildOverviewProfiles(); // shows the profile in force, also when the switch failed
        if (OverviewShown) UpdateOverviewOverlay();
    }

    private void OvOpenLayouts_Click(object sender, RoutedEventArgs e) => TabLayouts.IsChecked = true;
    private void OvOpenWidgets_Click(object sender, RoutedEventArgs e) => TabWidgets.IsChecked = true;
    private void OvOpenHotkeys_Click(object sender, RoutedEventArgs e) => TabHotkeys.IsChecked = true;
    private void OvOpenRecordings_Click(object sender, RoutedEventArgs e) => TabRecordings.IsChecked = true;
    private void OvOpenDiagnostics_Click(object sender, RoutedEventArgs e) => TabDiagnostics.IsChecked = true;
}
