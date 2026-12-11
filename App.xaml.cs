using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using ApexHUD.Core.Native;
using ApexHUD.Core.Settings;
using ApexHUD.Core.Telemetry;
using ApexHUD.Core.Updates;
using ApexHUD.Windows;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace ApexHUD;

public partial class App : Application
{
    private AppSettings _settings = null!;
    /// <summary>Debounced atomic persistence; settings are owned by the UI thread, the saver writes snapshots.</summary>
    private SettingsSaver? _settingsSaver;
    private TelemetryService _telemetry = null!;
    /// <summary>Race Control pipeline (INT-01): created after the telemetry, owns the event channel.</summary>
    private ApexHUD.Core.RaceControl.RaceControlHost? _raceControl;
    private ApexHUD.Windows.RaceControl.RaceControlWindowLauncher? _raceControlLauncher;
    private ApexHUD.Core.Diagnostics.RaceControlSampler? _raceControlSampler;
    private ApexHUD.Windows.RaceControl.RaceControlWindow? _raceControlWindow;
    /// <summary>Latest Race Control frame waiting for the UI thread (drop-stale: only the newest is applied).</summary>
    private ApexHUD.Core.RaceControl.Contracts.RaceControlFrame? _pendingRaceFrame;
    private int _raceFrameScheduled;
    private HubWindow _hub = null!;

    private RelativeWindow _relativeWin = null!;
    private StandingsWindow _standingsWin = null!;
    private InputsWindow _inputsWin = null!;
    private FuelWindow _fuelWin = null!;
    private RadarWindow _radarWin = null!;
    private TrackMapWindow _trackMapWin = null!;
    private FfbClipWindow _ffbClipWin = null!;
    private List<OverlayWindowBase> _overlays = new();

    private Forms.NotifyIcon? _trayIcon;
    private Forms.ToolStripMenuItem? _trayUpdateItem;
    private Forms.ToolStripMenuItem? _trayLockItem;
    private ApexHUD.Core.Native.HotkeyWindow? _hotkeyWindow;
    /// <summary>"Show / hide all" hotkey: hides every widget until pressed again (not saved).</summary>
    private bool _overlaysHiddenByUser;
    private (string Car, string Session) _lastAutoProfileKey = ("", "");
    private ApexHUD.Core.Native.ForegroundWatcher? _foregroundWatcher;
    private DispatcherTimer? _visibilityFallbackTimer;
    private IntPtr _lastForeground;
    private Mutex? _instanceMutex;
    private bool _errorBoxOpen;
    private DateTime _lastErrorBoxUtc = DateTime.MinValue;
    private EventWaitHandle? _showHubEvent;
    private EventWaitHandle? _quitEvent;
    private volatile bool _shuttingDown;
    private Thread? _listenerThread;
    private IntPtr _trayIconHandle;

    private const string InstanceMutexName = "Local\\ApexHUD_SingleInstance_Mutex_v1";
    private const string ShowHubEventName = "Local\\ApexHUD_ShowHub_Event_v1";
    private const string QuitEventName = "Local\\ApexHUD_Quit_Event_v1";

    private TelemetrySnapshot? _pendingSnapshot;
    private int _uiDispatchScheduled;
    private int _frameCounter;
    private bool _lastConnected;
    private bool _lastIsDriving;
    private bool _lastQualifyRunning;
    private ApexHUD.Core.Telemetry.Sdk.DataSourceKind? _lastSource;
    private long _lastSeekCount = -1;

    // Diagnostics page / report
    private TelemetrySnapshot? _lastSnapshot;
    private readonly ApexHUD.Core.Diagnostics.ProcessSampler _processSampler = new();
    private readonly ApexHUD.Core.Diagnostics.LatencyWindow _uiLatency = new(240);
    private DateTime _startedUtc = DateTime.UtcNow;

    protected override void OnStartup(StartupEventArgs e)
    {
        _startedUtc = DateTime.UtcNow;
        // Always format telemetry numbers with crisp motorsport dots (e.g. 54.4%, 36.7 L, +0.26)
        Thread.CurrentThread.CurrentCulture = System.Globalization.CultureInfo.InvariantCulture;
        Thread.CurrentThread.CurrentUICulture = System.Globalization.CultureInfo.InvariantCulture;
        System.Globalization.CultureInfo.DefaultThreadCurrentCulture = System.Globalization.CultureInfo.InvariantCulture;
        System.Globalization.CultureInfo.DefaultThreadCurrentUICulture = System.Globalization.CultureInfo.InvariantCulture;

        DispatcherUnhandledException += (_, exArgs) =>
        {
            exArgs.Handled = true;
            LogCrash(exArgs.Exception);
            // A per-frame exception must not stack modal boxes over iRacing: show at most one, then rate-limit.
            if (_errorBoxOpen || (DateTime.UtcNow - _lastErrorBoxUtc).TotalSeconds < 60) return;
            _errorBoxOpen = true;
            try
            {
                MessageBox.Show($"ApexHUD error:\n{exArgs.Exception.Message}\n\nLog: %AppData%\\ApexHUD\\crash.log",
                    "ApexHUD", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                _errorBoxOpen = false;
                _lastErrorBoxUtc = DateTime.UtcNow;
            }
        };
        AppDomain.CurrentDomain.UnhandledException += (_, exArgs) =>
        {
            if (exArgs.ExceptionObject is Exception ex) LogCrash(ex);
            // The process is going down: do not lose a debounced settings change
            try { _settingsSaver?.Flush(); } catch (Exception flushEx) { LogCrash(flushEx); }
        };
        // Windows sign-out / shutdown ends the process without CleanShutdown: write pending settings now
        SessionEnding += (_, _) => _settingsSaver?.Flush();

        base.OnStartup(e);

        // Headless high-DPI screenshot capture mode for README / docs
        if (e.Args.Length >= 2 && string.Equals(e.Args[0], "--capture-screenshots", StringComparison.OrdinalIgnoreCase))
        {
            ApexHUD.Core.Diagnostics.ScreenshotExporter.CaptureAll(e.Args[1]);
            Shutdown(0);
            return;
        }

        // Visual test mode: render all overlays from the race simulator through the production pipeline
        if (e.Args.Length >= 2 && string.Equals(e.Args[0], "--capture-scenarios", StringComparison.OrdinalIgnoreCase))
        {
            Shutdown(ApexHUD.Core.Diagnostics.ScenarioScreenshots.CaptureAll(e.Args[1]));
            return;
        }

        if (!EnsureSingleInstance())
        {
            Shutdown(0);
            return;
        }

        _settings = AppSettings.Load();
        _settingsSaver = new SettingsSaver(AppSettings.SettingsPath);

        _relativeWin = new RelativeWindow(_settings);
        _standingsWin = new StandingsWindow(_settings);
        _inputsWin = new InputsWindow(_settings);
        _fuelWin = new FuelWindow(_settings);
        _radarWin = new RadarWindow(_settings);
        _trackMapWin = new TrackMapWindow(_settings);
        _ffbClipWin = new FfbClipWindow(_settings);

        _overlays = new List<OverlayWindowBase>
        {
            _relativeWin,
            _standingsWin,
            _inputsWin,
            _fuelWin,
            _radarWin,
            _trackMapWin,
            _ffbClipWin
        };

        foreach (var ov in _overlays)
        {
            ov.LayoutChangedByUser += () =>
            {
                _hub?.SyncUiFromSettings();
                _settingsSaver?.RequestSave(_settings);
            };
            ov.WidgetSelected += key =>
            {
                HighlightSelectedWidget(key);
                _hub?.SelectWidget(key, notifyHost: false);
            };
        }

        _hub = new HubWindow(
            _settings,
            onSettingsChanged: ApplyAllSettingsAndSave,
            onResetLayout: ResetLayoutToDefaults,
            onSnapWidget: (key, anchor, margin) =>
            {
                var target = _overlays.Find(o => o.WidgetKey == key);
                target?.SnapTo(anchor, margin);
            },
            onNudgeWidget: (key, dx, dy) =>
            {
                var target = _overlays.Find(o => o.WidgetKey == key);
                target?.Nudge(dx, dy);
            },
            onSelectWidget: HighlightSelectedWidget,
            onMinimizeToTray: MinimizeHubToTray,
            onExitApp: CleanShutdown,
            onPlaybackCommand: cmd => _telemetry?.SendPlaybackCommand(cmd),
            diagnostics: BuildDiagnosticContext,
            onSwitchProfile: SwitchProfile);

        // Global hotkeys on their own message-only window (RegisterHotKey, no keyboard hook)
        try
        {
            _hotkeyWindow = new ApexHUD.Core.Native.HotkeyWindow();
            _hotkeyWindow.Hotkeys.Pressed += OnHotkey;
            _hotkeyWindow.Hotkeys.Apply(_settings.Hotkeys);
            _hub.Hotkeys = _hotkeyWindow.Hotkeys;
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            // Without the window there are no hotkeys; everything they do is also in the Hub and the tray menu
            ApexHUD.Core.Diagnostics.Log.Error("Hotkey", "Could not create the hotkey window", ex);
        }

        MainWindow = _hub;
        SetupTrayIcon();
        _hub.Show();
        _hub.Activate();
        ApplyAllSettingsAndSave();

        // Window events instead of polling: Alt+Tab, minimize / restore and moves update "only while iRacing is in
        // front" at once, and the overlays go back to the top of the always-on-top band when iRacing comes to the
        // front (without being activated). No timer re-asserts "topmost".
        _foregroundWatcher = ApexHUD.Core.Native.ForegroundWatcher.TryStart(OnWindowEvent);
        if (_foregroundWatcher == null)
        {
            ApexHUD.Core.Diagnostics.Log.Warn("Visibility", "WinEvent hooks unavailable: checking the foreground window every 250 ms instead");
            _visibilityFallbackTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
            _visibilityFallbackTimer.Tick += (_, _) => OnWindowEvent();
            _visibilityFallbackTimer.Start();
        }

        // Monitor unplugged / resolution or DPI changed / resumed from sleep: bring every widget back on screen
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnDisplayOrPowerChanged;
        Microsoft.Win32.SystemEvents.PowerModeChanged += OnPowerModeChanged;

        if (AppSettings.LastLoadProblem != null)
            MessageBox.Show(AppSettings.LastLoadProblem + "\n\nThe damaged file was kept next to settings.json (nothing was deleted).",
                "ApexHUD", MessageBoxButton.OK, MessageBoxImage.Warning);

        // Race Control (INT-01): the channel goes to the telemetry, the host is created after it and owns the channel.
        // Nothing is collected until the window is first opened (04 §10).
        var raceEvents = new ApexHUD.Core.RaceControl.Extraction.RaceEventChannel();
        _telemetry = new TelemetryService(TelemetryConfig.FromSettings(_settings), new TelemetryServiceOptions { RaceEvents = raceEvents });
        _raceControl = new ApexHUD.Core.RaceControl.RaceControlHost(_telemetry, raceEvents);
        _raceControl.HistoryRecording = _settings.RaceControl.HistoryRecordingMode;
        _raceControl.FrameReady += OnRaceControlFrame;
        _raceControlLauncher = new ApexHUD.Windows.RaceControl.RaceControlWindowLauncher(CreateRaceControlWindow);
        // The diagnostics section (INT-03, INT-08-f2): samples the host's published state on the UI thread, on demand
        _raceControlSampler = new ApexHUD.Core.Diagnostics.RaceControlSampler(_raceControl, raceEvents);
        // The Hub's entry (UI-05, 05 §10): the same open path as the tray and the hotkey, reason HubButton from the Hub
        _hub.RaceControlHost = _raceControl;
        _hub.OpenRaceControl = OpenRaceControl;
        _telemetry.SnapshotReady += OnTelemetrySnapshot;
        _telemetry.Start();
        StartRecordingRecovery();

        // Started by the portable updater ("--post-update <token>"): report a healthy start once the first frame has
        // rendered, otherwise the updater restores the previous version after 30 s.
        string[] startArgs = e.Args;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ApplicationIdle,
            () => UpdateService.ReportHealthyStartup(startArgs));

        if (_settings.AutoCheckUpdates)
        {
            _ = RunStartupUpdateCheckAsync();
        }
    }

    /// <summary>
    /// Recordings a crash or power loss left as ".part" are finished in the background (renamed, marked incomplete).
    /// Only files last written before this run started: a file this run's recorder is finishing is never touched.
    /// </summary>
    private void StartRecordingRecovery()
    {
        DateTime before = _startedUtc;
        _ = Task.Run(() =>
        {
            try
            {
                int n = ApexHUD.Core.Telemetry.Replay.RecordingCatalog.RecoverIncomplete(
                    ApexHUD.Core.Telemetry.Replay.TelemetryRecorder.DefaultDirectory, CancellationToken.None, before);
                if (n > 0) ApexHUD.Core.Diagnostics.Log.Info("Recorder", $"Recovered {n} unfinished recording(s) at startup");
            }
            catch (Exception ex)
            {
                ApexHUD.Core.Diagnostics.Log.Error("Recorder", "Recovering unfinished recordings failed", ex);
            }
        });
    }

    /// <summary>What the diagnostics page and the exported report show besides the snapshot (UI thread).</summary>
    private ApexHUD.Core.Diagnostics.DiagnosticContext BuildDiagnosticContext()
    {
        _processSampler.Sample();
        var (avg, max) = _uiLatency.Stats();
        int enabled = 0, visible = 0, open = 0;
        foreach (var ov in _overlays)
        {
            if (_settings.GetWidget(ov.WidgetKey).Enabled) enabled++;
            if (ov.IsVisible) visible++;
        }
        foreach (Window w in Windows)
            if (w.IsVisible) open++;
        return new ApexHUD.Core.Diagnostics.DiagnosticContext
        {
            Snapshot = _lastSnapshot,
            UiLatencyMsAvg = avg,
            UiLatencyMsMax = max,
            OpenWindows = open,
            VisibleWidgets = visible,
            EnabledWidgets = enabled,
            OverlaysHiddenReason = OverlayHideReason(_lastConnected),
            Monitors = Forms.Screen.AllScreens.Length,
            ActiveProfile = ApexHUD.Core.Diagnostics.DiagnosticReport.ProfileSummary(_settings),
            RecordLiveEnabled = _settings.RecordLiveTelemetry,
            HotkeyProblem = _hotkeyWindow == null ? "горячие клавиши недоступны (см. журнал)" : _hotkeyWindow.Hotkeys.Summary(),
            Process = _processSampler,
            Settings = SettingsSummary(),
            RaceControl = SampleRaceControl()
        };
    }

    /// <summary>The Race Control section (INT-03): null (section left out) before the host exists or if sampling failed.</summary>
    private ApexHUD.Core.Diagnostics.RaceControlDiagnostics? SampleRaceControl()
    {
        var sampler = _raceControlSampler;
        if (sampler == null) return null;
        try
        {
            return sampler.Sample();
        }
        catch (Exception ex)
        {
            ApexHUD.Core.Diagnostics.Log.Warn("RaceControl", "Diagnostics sample failed: " + ex.Message);
            return null;
        }
    }

    /// <summary>Settings that explain overlay behaviour. No paths, monitor names or anything personal.</summary>
    private List<KeyValuePair<string, string>> SettingsSummary()
    {
        var keys = new List<string>(_overlays.Count);
        foreach (var ov in _overlays) keys.Add(ov.WidgetKey);
        return ApexHUD.Core.Diagnostics.DiagnosticReport.SettingsSummary(_settings, keys);
    }

    private async Task RunStartupUpdateCheckAsync()
    {
        try
        {
            // Small delay so startup and first overlay frames are instant
            await Task.Delay(1800);
            if (_shuttingDown) return;

            var result = await UpdateService.CheckForUpdateAsync();
            if (_shuttingDown || !result.Success) return;

            await Dispatcher.InvokeAsync(() =>
            {
                _hub?.ApplyUpdateCheckResult(result, silent: true);
                if (result.UpdateAvailable && _trayUpdateItem != null)
                {
                    _trayUpdateItem.Text = $"Доступно обновление {result.LatestTag}...";
                }
            });
        }
        catch (Exception ex) { ApexHUD.Core.Diagnostics.Log.Warn("Update", "Startup update check failed: " + ex.Message); }
    }

    private void OnTelemetrySnapshot(TelemetrySnapshot snapshot)
    {
        // Lock-free drop-stale-frame dispatch so UI never lags behind 60Hz telemetry
        Interlocked.Exchange(ref _pendingSnapshot, snapshot);
        if (Interlocked.Exchange(ref _uiDispatchScheduled, 1) == 0)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Render, ProcessLatestSnapshot);
        }
    }

    private bool ShouldHideOverlays(bool simConnected) => OverlayHideReason(simConnected) != null;

    /// <summary>Why every widget is hidden right now, or null when they may show (the Hub's overview and the
    /// diagnostics say it, so hidden widgets are never a mystery).</summary>
    private string? OverlayHideReason(bool simConnected)
    {
        if (_overlaysHiddenByUser) return "скрыты сочетанием «Скрыть / показать все виджеты» — нажми его снова"; // the hotkey
        if (_settings.DemoMode) return null;

        if (_settings.AutoHideOutOfSim && !simConnected)
            return "сессия iRacing не загружена (так настроено в «Настройки HUD»)";

        if (_settings.ShowOnlyWhenIRacingFocused)
        {
            var (isIRacing, isSelf) = Win32.GetForegroundAppState();
            if (isIRacing) return null;
            // Allow seeing overlays while user is actively editing/dragging in unlocked mode
            if (!_settings.Locked && isSelf) return null;
            return "окно iRacing не видно (так настроено в «Настройки HUD»)";
        }

        return null;
    }

    private bool ShouldShowWidget(string widgetKey, bool hideAll)
    {
        if (hideAll) return false;

        var layout = _settings.GetWidget(widgetKey);
        if (!layout.Enabled) return false;

        // Hide widget when player is not behind the wheel (menu, garage, replay, spectating, disconnected).
        // Keep visible in Demo Mode and Edit (Unlocked) Mode so the user can always position/resize widgets.
        if (layout.HideWhenNotDriving && !_settings.DemoMode && _settings.Locked && !_lastIsDriving)
            return false;

        // Qualifying in progress: no live standings, only the final classification after the session ends.
        if (widgetKey == "Standings" && _settings.HideStandingsDuringQualify && _lastQualifyRunning
            && !_settings.DemoMode && _settings.Locked)
            return false;

        return true;
    }

    private void ProcessLatestSnapshot()
    {
        Interlocked.Exchange(ref _uiDispatchScheduled, 0);
        var snap = Interlocked.Exchange(ref _pendingSnapshot, null);
        if (snap == null || _shuttingDown) return; // windows may already be closing
        // A snapshot of a source the user already switched away from must never be drawn
        if (_telemetry == null || snap.Generation < _telemetry.Generation) return;

        bool wasDriving = _lastIsDriving;
        _lastSnapshot = snap;
        Guarded("Profiles", () => MaybeAutoSwitchProfile(snap));
        _lastConnected = snap.IsConnected;
        _lastIsDriving = snap.IsDriving;
        _lastQualifyRunning = snap.IsConnected && !snap.IsDemo
            && snap.Session.IsQualifySession && !snap.Session.IsSessionFinished;

        if (!wasDriving && snap.IsDriving && !snap.IsDemo)
            _inputsWin.ResetLiveTrace();
        // A seek in a recording jumps to another moment: the pedal trace before it belongs to a different time
        long seekCount = snap.Playback?.SeekCount ?? -1;
        if (seekCount != _lastSeekCount && _lastSeekCount >= 0 && seekCount >= 0)
            _inputsWin.ResetLiveTrace();
        _lastSeekCount = seekCount;

        bool hideAll = ShouldHideOverlays(snap.IsConnected);

        Guarded("Visibility", () => UpdateOverlayVisibility(hideAll));

        if (!hideAll)
        {
            // Cheap: each overlay only touches its badge when the label text changes (source, STALE, replay)
            _lastSource = snap.Source;
            foreach (var ov in _overlays) SafeUpdate(ov, () => ov.UpdateSourceBadge(snap));

            // Inputs & Radar run at full 60Hz. They show the present moment only (OverlayFeed): stale data is never
            // drawn (the input trace freezes, the radar shows no cars) — the badge says STALE.
            if (snap.Freshness == DataFreshness.Fresh)
            {
                if (OverlayFeed.FeedsInputs(snap)) SafeUpdate(_inputsWin, () => _inputsWin.UpdateData(snap));
                SafeUpdate(_radarWin, () => _radarWin.UpdateData(snap));
            }
            else if (_frameCounter % 4 == 0)
            {
                var blank = OverlayFeed.ForRadar(snap);
                SafeUpdate(_radarWin, () => _radarWin.UpdateData(blank));
            }

            // Relative, Fuel & Standings update cleanly at ~15Hz (still instant to human eye, tiny CPU)
            _frameCounter++;
            if (_frameCounter % 4 == 0)
            {
                SafeUpdate(_relativeWin, () => _relativeWin.UpdateData(snap));
                SafeUpdate(_fuelWin, () => _fuelWin.UpdateData(snap));
                SafeUpdate(_standingsWin, () => _standingsWin.UpdateData(snap));
                // Car dots are the present moment: stale data keeps the outline but shows no cars
                SafeUpdate(_trackMapWin, () => _trackMapWin.UpdateData(OverlayFeed.ForTrackMap(snap)));
                SafeUpdate(_ffbClipWin, () => _ffbClipWin.UpdateData(snap));
                Guarded("Hub", () => _hub.UpdateConnectionStatus(snap));
            }
        }
        else if (_frameCounter++ % 15 == 0)
        {
            Guarded("Hub", () => _hub.UpdateConnectionStatus(snap));
        }

        // Snapshot built on the telemetry thread → widgets updated here (WPF's own render pass is not included)
        double latencyMs = (DateTime.UtcNow - snap.TimestampUtc).TotalMilliseconds;
        if (latencyMs >= 0 && latencyMs < 60_000) _uiLatency.Add(latencyMs);
    }

    private readonly Dictionary<string, DateTime> _overlayFaultUntil = new();

    /// <summary>
    /// One faulty widget must not take the others (or the race) down: the exception is logged, that widget
    /// skips updates for 5 s, and no modal dialog is shown over the sim.
    /// </summary>
    private void SafeUpdate(OverlayWindowBase ov, Action update)
    {
        if (!ov.IsVisible) return;
        if (_overlayFaultUntil.TryGetValue(ov.WidgetKey, out var until) && DateTime.UtcNow < until) return;
        try
        {
            update();
        }
        catch (Exception ex)
        {
            _overlayFaultUntil[ov.WidgetKey] = DateTime.UtcNow.AddSeconds(5);
            ApexHUD.Core.Diagnostics.Log.Error("Overlay", $"{ov.WidgetKey} update failed (paused 5 s)", ex);
        }
    }

    /// <summary>Same isolation as SafeUpdate for per-frame UI work that is not a single widget (Hub, visibility).</summary>
    private static void Guarded(string area, Action action)
    {
        try { action(); }
        catch (Exception ex) { ApexHUD.Core.Diagnostics.Log.Error(area, area + " update failed", ex); }
    }

    private void UpdateOverlayVisibility(bool hideAll, bool applyLayout = false)
    {
        foreach (var ov in _overlays)
        {
            bool shouldShow = ShouldShowWidget(ov.WidgetKey, hideAll);
            if (shouldShow)
            {
                if (!ov.IsVisible)
                {
                    ov.Show();
                    ov.ApplyLayoutFromSettings();
                }
                else if (applyLayout)
                {
                    ov.ApplyLayoutFromSettings();
                }
            }
            else if (ov.IsVisible)
            {
                ov.Hide();
            }
        }
    }

    private void ApplyAllSettingsAndSave()
    {
        // The telemetry worker never reads the mutable settings: it gets an immutable copy. With Race Control it goes
        // through the host, which keeps EmitRaceEvents while collecting (same source key: the generation stays).
        if (_raceControl != null)
        {
            _raceControl.HistoryRecording = _settings.RaceControl.HistoryRecordingMode;
            _raceControl.Configure(TelemetryConfig.FromSettings(_settings));
        }
        else
            _telemetry?.Configure(TelemetryConfig.FromSettings(_settings));
        _hotkeyWindow?.Hotkeys.Apply(_settings.Hotkeys); // re-registers only when a binding changed
        UpdateTrayLockText();
        bool hideAll = ShouldHideOverlays(_lastConnected);
        UpdateOverlayVisibility(hideAll, applyLayout: true);
        _settingsSaver?.RequestSave(_settings);
    }

    /// <summary>
    /// The foreground window changed, or a window was moved, minimized or restored (or, without WinEvent hooks, the
    /// 250 ms fallback tick). Overlays are raised only when iRacing has just come to the front: never activated,
    /// never on a timer, and an always-on-top window the user brings to the front over iRacing is left alone.
    /// </summary>
    private void OnWindowEvent()
    {
        if (_shuttingDown || _settings == null) return;
        Guarded("Visibility", () =>
        {
            UpdateOverlayVisibility(ShouldHideOverlays(_lastConnected));
            IntPtr fg = ApexHUD.Core.Native.Win32.GetForegroundWindow();
            if (fg == _lastForeground) return;
            _lastForeground = fg;
            if (!ApexHUD.Core.Native.Win32.IsIRacingForeground()) return;
            foreach (var ov in _overlays)
                ov.EnsureTopmost();
        });
    }

    private void OnPowerModeChanged(object? sender, Microsoft.Win32.PowerModeChangedEventArgs e)
    {
        if (e.Mode == Microsoft.Win32.PowerModes.Resume) OnDisplayOrPowerChanged(sender, EventArgs.Empty);
    }

    private void OnDisplayOrPowerChanged(object? sender, EventArgs e)
    {
        // SystemEvents fire on a background thread
        Dispatcher.BeginInvoke(() =>
        {
            if (_shuttingDown) return;
            ApexHUD.Core.Diagnostics.Log.Info("Display", "Display configuration changed or system resumed: re-applying layout");
            foreach (var ov in _overlays)
                if (ov.IsVisible) ov.ApplyLayoutFromSettings();
        }, DispatcherPriority.Background);
    }

    private void ResetLayoutToDefaults()
    {
        var defaults = AppSettings.CreateDefaultWidgets();
        foreach (var kv in defaults)
        {
            var cur = _settings.GetWidget(kv.Key);
            cur.Left = kv.Value.Left;
            cur.Top = kv.Value.Top;
            cur.Scale = kv.Value.Scale;
            cur.Opacity = kv.Value.Opacity;
            cur.AnchorX = cur.AnchorY = 0;
            cur.AnchorGapX = cur.AnchorGapY = 0;
            cur.AnchorSet = false;
        }
        ApplyAllSettingsAndSave();
        foreach (var ov in _overlays)
            ov.UpdateEdgeAnchorFromPosition();
        _settingsSaver?.RequestSave(_settings);
    }

    private void HighlightSelectedWidget(string key)
    {
        foreach (var ov in _overlays)
            ov.SetSelectedVisual(ov.WidgetKey == key);
    }

    private void MinimizeHubToTray()
    {
        _hub.Hide();
    }

    private void ShowHubFromTray()
    {
        _hub.Show();
        _hub.WindowState = WindowState.Normal;
        _hub.Activate();
    }

    /// <summary>
    /// Opens the Race Control window or shows the open one (10 §7.1). From the tray and the hotkey it is shown without
    /// activation. The first open starts history collection (04 §10). The Hub button (UI-05) calls this same path with
    /// <c>HubButton</c> (<see cref="HubWindow.OpenRaceControl"/>, INT-08-f2).
    /// </summary>
    private void OpenRaceControl(ApexHUD.Windows.RaceControl.RaceControlOpenReason reason)
    {
        if (_shuttingDown || _raceControlLauncher == null) return;
        Guarded("RaceControl", () => _raceControlLauncher.Open(reason));
    }

    /// <summary>The launcher's factory (UI thread): a new real window wired to the host and the settings.</summary>
    private ApexHUD.Windows.RaceControl.IRaceControlWindowHost CreateRaceControlWindow()
    {
        var host = _raceControl!;
        var window = ApexHUD.Core.RaceControl.RaceControlWindowFactory.Create(
            host, _settings.RaceControl, new ApexHUD.Core.Telemetry.TrackMap.TrackMapStore(),
            recordingChosen: OnRaceControlRecordingChosen);
        window.Closed += (_, _) =>
        {
            // Closing the window closes only the window: collection goes on to the end of the race, ApexHUD keeps running
            if (ReferenceEquals(_raceControlWindow, window)) _raceControlWindow = null;
            host.WindowClosed();
            if (!_shuttingDown) _settingsSaver?.RequestSave(_settings); // placement and shell state of RaceControl
        };
        _raceControlWindow = window;
        host.WindowOpened();
        return window;
    }

    /// <summary>
    /// The recording switch of the window (UI-09, INT-08-f1; UI thread): the host already took the mode through its command
    /// path; here the choice is kept in <c>RaceControl.HistoryRecording</c> and saved by the usual settings path (its copy
    /// to the host is the same value, so it changes nothing). The UI writes no file itself.
    /// </summary>
    private void OnRaceControlRecordingChosen(ApexHUD.Core.RaceControl.Contracts.HistoryRecordingMode mode)
    {
        if (_shuttingDown || _settings == null) return;
        _settings.RaceControl.HistoryRecordingMode = mode; // the same section the window writes, unless it was reset meanwhile
        ApplyAllSettingsAndSave();
    }

    /// <summary>Timer thread of the host: only the newest frame goes to the UI thread (05 §12).</summary>
    private void OnRaceControlFrame(ApexHUD.Core.RaceControl.Contracts.RaceControlFrame frame)
    {
        Volatile.Write(ref _pendingRaceFrame, frame);
        if (Interlocked.Exchange(ref _raceFrameScheduled, 1) != 0) return;
        try
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Background, ApplyRaceControlFrame);
        }
        catch (Exception ex)
        {
            Volatile.Write(ref _raceFrameScheduled, 0);
            ApexHUD.Core.Diagnostics.Log.Warn("RaceControl", "Frame dispatch failed: " + ex.Message);
        }
    }

    private void ApplyRaceControlFrame()
    {
        Volatile.Write(ref _raceFrameScheduled, 0);
        var frame = Interlocked.Exchange(ref _pendingRaceFrame, null);
        if (frame == null || _shuttingDown) return;
        var window = _raceControlWindow;
        if (window != null) Guarded("RaceControl", () => window.ApplyFrame(frame));
    }

    private void SetupTrayIcon()
    {
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Открыть ApexHUD", null, (_, _) => Dispatcher.Invoke(ShowHubFromTray));
        _trayLockItem = new Forms.ToolStripMenuItem("Закрепить / открепить виджеты", null, (_, _) => Dispatcher.Invoke(() => _hub.ToggleLock()));
        menu.Items.Add(_trayLockItem);
        UpdateTrayLockText();
        menu.Items.Add("Открыть Race Control", null, (_, _) => Dispatcher.Invoke(() =>
            OpenRaceControl(ApexHUD.Windows.RaceControl.RaceControlOpenReason.Tray)));
        menu.Items.Add("Переключить Demo / Live iRacing", null, (_, _) => Dispatcher.Invoke(() =>
        {
            _settings.DemoMode = !_settings.DemoMode;
            _hub.SyncUiFromSettings();
            ApplyAllSettingsAndSave();
        }));
        _trayUpdateItem = new Forms.ToolStripMenuItem("Проверить обновления...", null, (_, _) => Dispatcher.Invoke(() =>
        {
            ShowHubFromTray();
            _hub.TriggerManualUpdateCheck();
        }));
        menu.Items.Add(_trayUpdateItem);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Выход", null, (_, _) => Dispatcher.Invoke(CleanShutdown));

        _trayIcon = new Forms.NotifyIcon
        {
            Text = "ApexHUD — iRacing Telemetry Overlay",
            Icon = CreateCrispTrayIcon(),
            ContextMenuStrip = menu,
            Visible = true
        };
        _trayIcon.DoubleClick += (_, _) => Dispatcher.Invoke(ShowHubFromTray);
    }

    /// <summary>The tray item names the lock hotkey actually bound (or none).</summary>
    private void UpdateTrayLockText()
    {
        if (_trayLockItem == null || _settings == null) return;
        string key = _settings.Hotkeys.TryGetValue(nameof(ApexHUD.Core.Input.HotkeyAction.ToggleLock), out var k) ? k : "";
        bool works = key.Length > 0 && _hotkeyWindow?.Hotkeys.Problems.ContainsKey(ApexHUD.Core.Input.HotkeyAction.ToggleLock) == false;
        _trayLockItem.Text = "Закрепить / открепить виджеты" + (works ? " (" + key + ")" : "");
    }

    private void OnHotkey(ApexHUD.Core.Input.HotkeyAction action)
    {
        if (_shuttingDown || _settings == null || _hub == null) return;
        ApexHUD.Core.Diagnostics.Log.Info("Hotkey", action.ToString());
        switch (action)
        {
            case ApexHUD.Core.Input.HotkeyAction.ToggleLock:
                _hub.ToggleLock();
                return;
            case ApexHUD.Core.Input.HotkeyAction.ToggleOverlays:
                _overlaysHiddenByUser = !_overlaysHiddenByUser;
                Guarded("Visibility", () => UpdateOverlayVisibility(ShouldHideOverlays(_lastConnected)));
                return;
            case ApexHUD.Core.Input.HotkeyAction.OpenHub:
                ShowHubFromTray();
                return;
            case ApexHUD.Core.Input.HotkeyAction.OpenRaceControl:
                OpenRaceControl(ApexHUD.Windows.RaceControl.RaceControlOpenReason.Hotkey); // shown without activation
                return;
            case ApexHUD.Core.Input.HotkeyAction.NextProfile:
            {
                var list = _settings.Profiles;
                if (list.Count < 2) return;
                int i = list.FindIndex(p => string.Equals(p.Name, _settings.ActiveProfile, StringComparison.OrdinalIgnoreCase));
                SwitchProfile(list[(i + 1) % list.Count].Name, "hotkey");
                return;
            }
            case ApexHUD.Core.Input.HotkeyAction.ToggleRecording:
                _settings.RecordLiveTelemetry = !_settings.RecordLiveTelemetry;
                break;
            case ApexHUD.Core.Input.HotkeyAction.ToggleStandingsInterval:
                _settings.ShowStandingsInterval = !_settings.ShowStandingsInterval;
                break;
            default:
                string? key = ApexHUD.Core.Input.HotkeyMap.WidgetOf(action);
                if (key == null) return;
                var w = _settings.GetWidget(key);
                w.Enabled = !w.Enabled;
                break;
        }
        _hub.SyncUiFromSettings();
        ApplyAllSettingsAndSave();
    }

    /// <summary>
    /// Profile rules act when the car or the session kind changes — not on every frame, so a profile picked by hand
    /// stays until the next change. The showcase demo has no real car or session and never switches.
    /// </summary>
    private void MaybeAutoSwitchProfile(TelemetrySnapshot snap)
    {
        if (!snap.IsConnected || snap.Source == ApexHUD.Core.Telemetry.Sdk.DataSourceKind.Demo) return;
        var key = (snap.Session.PlayerCarPath ?? "",
            LayoutProfiles.SessionKind(snap.Session.SessionType, snap.Session.IsRaceSession, snap.Session.IsQualifySession));
        if (key == _lastAutoProfileKey) return;
        _lastAutoProfileKey = key;
        if (!_settings.AutoSwitchProfiles) return;
        var target = LayoutProfiles.FindAuto(_settings, key.Item1, key.Item2);
        if (target != null && !string.Equals(target.Name, _settings.ActiveProfile, StringComparison.OrdinalIgnoreCase))
            SwitchProfile(target.Name, "rule: " + (key.Item2.Length > 0 ? key.Item2 : "any session") + (key.Item1.Length > 0 ? ", car " + key.Item1 : ""));
    }

    /// <summary>Makes a layout profile live (hotkey, automatic rule or the Hub) and re-applies every window.</summary>
    internal void SwitchProfile(string name, string why)
    {
        if (_settings == null || !LayoutProfiles.Switch(_settings, name)) return;
        ApexHUD.Core.Diagnostics.Log.Info("Profiles", $"Layout profile switched ({why})");
        _hub?.SyncUiFromSettings();
        ApplyAllSettingsAndSave();
    }

    private Drawing.Icon CreateCrispTrayIcon()
    {
        using var bmp = new Drawing.Bitmap(16, 16);
        using var g = Drawing.Graphics.FromImage(bmp);
        g.Clear(Drawing.Color.FromArgb(0x0C, 0x0C, 0x0E));
        using var gold = new Drawing.SolidBrush(Drawing.Color.FromArgb(0xF0, 0xB9, 0x0B)); // the Hub's gold accent
        using var white = new Drawing.SolidBrush(Drawing.Color.FromArgb(0xF8, 0xFA, 0xFC));
        g.FillRectangle(gold, 0, 0, 16, 3);
        g.FillPolygon(gold, new[] { new Drawing.Point(8, 4), new Drawing.Point(14, 14), new Drawing.Point(11, 14), new Drawing.Point(8, 8), new Drawing.Point(5, 14), new Drawing.Point(2, 14) });
        g.FillRectangle(white, 6, 11, 4, 2);
        // GetHicon creates a GDI handle that Icon.FromHandle does not own: keep it and destroy it at shutdown
        _trayIconHandle = bmp.GetHicon();
        return Drawing.Icon.FromHandle(_trayIconHandle);
    }

    private bool EnsureSingleInstance()
    {
        _instanceMutex = new Mutex(true, InstanceMutexName, out bool createdNew);
        if (!createdNew)
        {
            // Check if another running ApexHUD is a different build/path (e.g. user launched a newer version)
            bool isDifferentBuild = IsRunningDifferentApexBuild(out var otherProcs);
            if (!isDifferentBuild)
            {
                // Same build already running -> pop its Control Hub to front instead of spawning duplicate overlays
                try
                {
                    using var showEv = EventWaitHandle.OpenExisting(ShowHubEventName);
                    showEv.Set();
                }
                catch (Exception ex) { ApexHUD.Core.Diagnostics.Log.Warn("SingleInstance", "Could not signal the running instance: " + ex.Message); }

                _instanceMutex.Dispose();
                _instanceMutex = null;
                return false;
            }

            // Newer / different build -> ask old instance to exit cleanly, fallback to terminating it
            try
            {
                using var quitEv = EventWaitHandle.OpenExisting(QuitEventName);
                quitEv.Set();
            }
            catch (Exception ex) { ApexHUD.Core.Diagnostics.Log.Warn("SingleInstance", "Could not ask the old instance to quit: " + ex.Message); }

            try
            {
                if (!_instanceMutex.WaitOne(1500))
                {
                    foreach (var proc in otherProcs)
                    {
                        try { if (!proc.HasExited) proc.Kill(); } catch (Exception ex) { ApexHUD.Core.Diagnostics.Log.Warn("SingleInstance", $"Could not end old instance {proc.Id}: {ex.Message}"); }
                    }
                    if (!_instanceMutex.WaitOne(1500))
                    {
                        // Old instance survived (elevated / hung): never run two overlay sets side by side
                        _instanceMutex.Dispose();
                        _instanceMutex = null;
                        MessageBox.Show("ApexHUD is already running and could not be closed.\nClose it from the tray icon and start again.",
                            "ApexHUD", MessageBoxButton.OK, MessageBoxImage.Warning);
                        return false;
                    }
                }
            }
            catch (AbandonedMutexException)
            {
                // Acquired after old process exited
            }
        }

        StartSingleInstanceListener();
        return true;
    }

    private static bool IsRunningDifferentApexBuild(out List<System.Diagnostics.Process> others)
    {
        others = new List<System.Diagnostics.Process>();
        try
        {
            int selfId = Environment.ProcessId;
            string? selfPath = Environment.ProcessPath;
            DateTime selfWrite = !string.IsNullOrEmpty(selfPath) && System.IO.File.Exists(selfPath)
                ? System.IO.File.GetLastWriteTimeUtc(selfPath)
                : DateTime.MinValue;

            foreach (var p in System.Diagnostics.Process.GetProcessesByName("ApexHUD"))
            {
                if (p.Id == selfId) continue;
                others.Add(p);
                try
                {
                    string? otherPath = p.MainModule?.FileName;
                    if (!string.Equals(selfPath, otherPath, StringComparison.OrdinalIgnoreCase))
                        return true;
                    if (otherPath != null && Math.Abs((System.IO.File.GetLastWriteTimeUtc(otherPath) - selfWrite).TotalSeconds) > 1.0)
                        return true;
                }
                catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException
                                               or System.IO.IOException or UnauthorizedAccessException or NotSupportedException)
                {
                    // Can't inspect it (e.g. elevated, or it exited): assume same build rather than killing it
                }
            }
        }
        catch (Exception ex) { ApexHUD.Core.Diagnostics.Log.Warn("SingleInstance", "Instance scan failed: " + ex.Message); }

        return false;
    }

    private void StartSingleInstanceListener()
    {
        try
        {
            _showHubEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowHubEventName);
            _quitEvent = new EventWaitHandle(false, EventResetMode.AutoReset, QuitEventName);
            var handles = new WaitHandle[] { _showHubEvent, _quitEvent };

            var t = new Thread(() =>
            {
                while (!_shuttingDown)
                {
                    try
                    {
                        int idx = WaitHandle.WaitAny(handles);
                        if (_shuttingDown) break;
                        if (idx == 0)
                            Dispatcher.BeginInvoke(ShowHubFromTray);
                        else if (idx == 1)
                            Dispatcher.BeginInvoke(CleanShutdown);
                    }
                    catch (Exception ex)
                    {
                        ApexHUD.Core.Diagnostics.Log.Warn("SingleInstance", "Listener stopped: " + ex.Message);
                        break;
                    }
                }
            })
            {
                IsBackground = true,
                Name = "ApexHUD-SingleInstance"
            };
            _listenerThread = t;
            t.Start();
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or WaitHandleCannotBeOpenedException)
        {
            // Without the listener a second launch cannot bring this Hub to front; everything else works
            ApexHUD.Core.Diagnostics.Log.Warn("SingleInstance", "Listener not started: " + ex.Message);
        }
    }

    /// <summary>
    /// Ordered shutdown: stop the producer first (no snapshot can arrive afterwards), then timers and system
    /// hooks, persist settings, release UI resources, stop and join the single-instance listener, and only then
    /// release the handles it waits on.
    /// </summary>
    private void CleanShutdown()
    {
        if (_shuttingDown) return;
        _shuttingDown = true;

        Step("telemetry", () => _telemetry?.Dispose()); // returns once SnapshotReady can no longer fire
        // Race Control after the telemetry (05 §7.5): channel Complete → the history reads to the end → strategy ends
        Step("race control", () => _raceControl?.Dispose());
        Step("track map", () => _telemetry?.FlushTrackMap(TimeSpan.FromSeconds(2))); // a map learned just before exit
        _visibilityFallbackTimer?.Stop();
        _foregroundWatcher?.Dispose();
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnDisplayOrPowerChanged;
        Microsoft.Win32.SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        Step("hotkey", () =>
        {
            _hotkeyWindow?.Dispose(); // unregisters every hotkey
            _hotkeyWindow = null;
        });

        // The Race Control window saves its placement and shell state into the settings as it closes
        Step("race control window", () => _raceControlWindow?.Close());

        // Final snapshot, written synchronously: Dispose flushes the pending save before the process exits
        Step("settings", () =>
        {
            if (_settings != null) _settingsSaver?.RequestSave(_settings);
            _settingsSaver?.Dispose();
        });

        Step("tray", () =>
        {
            if (_trayIcon != null)
            {
                _trayIcon.Visible = false;
                _trayIcon.Dispose();
                _trayIcon = null;
            }
            if (_trayIconHandle != IntPtr.Zero)
            {
                Win32.DestroyIcon(_trayIconHandle); // Icon.FromHandle does not own the HICON
                _trayIconHandle = IntPtr.Zero;
            }
        });

        foreach (var ov in _overlays)
            Step("close " + ov.WidgetKey, ov.Close);

        // Wake the listener, wait for it to leave WaitAny, then release what it waited on
        Step("listener", () =>
        {
            _showHubEvent?.Set();
            if (_listenerThread != null && !_listenerThread.Join(1000))
                ApexHUD.Core.Diagnostics.Log.Warn("Shutdown", "Single-instance listener did not stop within 1 s");
        });
        Step("handles", () =>
        {
            _showHubEvent?.Dispose();
            _quitEvent?.Dispose();
            _showHubEvent = null;
            _quitEvent = null;
        });
        Step("mutex", () =>
        {
            if (_instanceMutex != null)
            {
                try { _instanceMutex.ReleaseMutex(); }
                catch (ApplicationException) { } // not owned (e.g. acquired as abandoned on another thread)
                _instanceMutex.Dispose();
                _instanceMutex = null;
            }
        });

        Shutdown();

        static void Step(string what, Action action)
        {
            try { action(); }
            catch (Exception ex) { ApexHUD.Core.Diagnostics.Log.Warn("Shutdown", $"{what}: {ex.Message}"); }
        }
    }

    private static void LogCrash(Exception ex)
    {
        try
        {
            string dir = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ApexHUD");
            System.IO.Directory.CreateDirectory(dir);
            System.IO.File.AppendAllText(
                System.IO.Path.Combine(dir, "crash.log"),
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {ex}\n\n");
        }
        catch { /* crash logging must never throw from the crash handler */ }
    }
}
