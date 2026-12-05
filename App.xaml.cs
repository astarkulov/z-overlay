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
    private TelemetryService _telemetry = null!;
    private HubWindow _hub = null!;

    private RelativeWindow _relativeWin = null!;
    private StandingsWindow _standingsWin = null!;
    private InputsWindow _inputsWin = null!;
    private FuelWindow _fuelWin = null!;
    private RadarWindow _radarWin = null!;
    private List<OverlayWindowBase> _overlays = new();

    private Forms.NotifyIcon? _trayIcon;
    private Forms.ToolStripMenuItem? _trayUpdateItem;
    private DispatcherTimer? _topmostTimer;
    private DispatcherTimer? _focusPollTimer;
    private Mutex? _instanceMutex;
    private bool _errorBoxOpen;
    private DateTime _lastErrorBoxUtc = DateTime.MinValue;
    private EventWaitHandle? _showHubEvent;
    private EventWaitHandle? _quitEvent;
    private volatile bool _shuttingDown;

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

    protected override void OnStartup(StartupEventArgs e)
    {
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
        };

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
            ApexHUD.Core.Diagnostics.ScenarioScreenshots.CaptureAll(e.Args[1]);
            Shutdown(0);
            return;
        }

        if (!EnsureSingleInstance())
        {
            Shutdown(0);
            return;
        }

        _settings = AppSettings.Load();

        _relativeWin = new RelativeWindow(_settings);
        _standingsWin = new StandingsWindow(_settings);
        _inputsWin = new InputsWindow(_settings);
        _fuelWin = new FuelWindow(_settings);
        _radarWin = new RadarWindow(_settings);

        _overlays = new List<OverlayWindowBase>
        {
            _relativeWin,
            _standingsWin,
            _inputsWin,
            _fuelWin,
            _radarWin
        };

        foreach (var ov in _overlays)
        {
            ov.LayoutChangedByUser += () =>
            {
                _hub?.SyncUiFromSettings();
                _settings.Save();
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
            onExitApp: CleanShutdown);

        MainWindow = _hub;
        SetupTrayIcon();
        _hub.Show();
        _hub.Activate();
        ApplyAllSettingsAndSave();

        // Fast foreground check (150ms) so Alt-Tabbing out of iRacing hides overlays instantaneously
        _focusPollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        _focusPollTimer.Tick += (_, _) => UpdateOverlayVisibility(ShouldHideOverlays(_lastConnected));
        _focusPollTimer.Start();

        // Keep overlays reliably above borderless full-screen iRacing
        _topmostTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _topmostTimer.Tick += (_, _) =>
        {
            foreach (var ov in _overlays)
                ov.EnsureTopmost();
        };
        _topmostTimer.Start();

        // Monitor unplugged / resolution or DPI changed / resumed from sleep: bring every widget back on screen
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnDisplayOrPowerChanged;
        Microsoft.Win32.SystemEvents.PowerModeChanged += OnPowerModeChanged;

        if (AppSettings.LastLoadProblem != null)
            MessageBox.Show("Settings file could not be read and was backed up next to settings.json.\nDefault settings are in use.\n\n" + AppSettings.LastLoadProblem,
                "ApexHUD", MessageBoxButton.OK, MessageBoxImage.Warning);

        _telemetry = new TelemetryService(_settings);
        _telemetry.SnapshotReady += OnTelemetrySnapshot;
        _telemetry.Start();

        if (_settings.AutoCheckUpdates)
        {
            _ = RunStartupUpdateCheckAsync();
        }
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
        catch { }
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

    private bool ShouldHideOverlays(bool simConnected)
    {
        if (_settings.DemoMode) return false;

        if (_settings.AutoHideOutOfSim && !simConnected)
            return true;

        if (_settings.ShowOnlyWhenIRacingFocused)
        {
            var (isIRacing, isSelf) = Win32.GetForegroundAppState();
            if (isIRacing) return false;
            // Allow seeing overlays while user is actively editing/dragging in unlocked mode
            if (!_settings.Locked && isSelf) return false;
            return true;
        }

        return false;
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
        if (snap == null) return;

        bool wasDriving = _lastIsDriving;
        _lastConnected = snap.IsConnected;
        _lastIsDriving = snap.IsDriving;
        _lastQualifyRunning = snap.IsConnected && !snap.IsDemo
            && snap.Session.IsQualifySession && !snap.Session.IsSessionFinished;

        if (!wasDriving && snap.IsDriving && !snap.IsDemo)
            _inputsWin.ResetLiveTrace();

        bool hideAll = ShouldHideOverlays(snap.IsConnected);

        Guarded("Visibility", () => UpdateOverlayVisibility(hideAll));

        if (!hideAll)
        {
            if (snap.Source != _lastSource || _frameCounter % 30 == 0)
            {
                _lastSource = snap.Source;
                foreach (var ov in _overlays) SafeUpdate(ov, () => ov.UpdateSourceBadge(snap));
            }

            // Inputs & Radar run at full 60Hz
            SafeUpdate(_inputsWin, () => _inputsWin.UpdateData(snap));
            SafeUpdate(_radarWin, () => _radarWin.UpdateData(snap));

            // Relative, Fuel & Standings update cleanly at ~15Hz (still instant to human eye, tiny CPU)
            _frameCounter++;
            if (_frameCounter % 4 == 0)
            {
                SafeUpdate(_relativeWin, () => _relativeWin.UpdateData(snap));
                SafeUpdate(_fuelWin, () => _fuelWin.UpdateData(snap));
                SafeUpdate(_standingsWin, () => _standingsWin.UpdateData(snap));
                Guarded("Hub", () => _hub.UpdateConnectionStatus(snap));
            }
        }
        else if (_frameCounter++ % 15 == 0)
        {
            Guarded("Hub", () => _hub.UpdateConnectionStatus(snap));
        }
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
        bool hideAll = ShouldHideOverlays(_lastConnected);
        UpdateOverlayVisibility(hideAll, applyLayout: true);
        _settings.Save();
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
        _settings.Save();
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

    private void SetupTrayIcon()
    {
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Открыть ApexHUD", null, (_, _) => Dispatcher.Invoke(ShowHubFromTray));
        menu.Items.Add("Lock / Unlock Overlays (Ctrl+Shift+L)", null, (_, _) => Dispatcher.Invoke(() => _hub.ToggleLock()));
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

    private static Drawing.Icon CreateCrispTrayIcon()
    {
        using var bmp = new Drawing.Bitmap(16, 16);
        using var g = Drawing.Graphics.FromImage(bmp);
        g.Clear(Drawing.Color.FromArgb(0x0B, 0x0E, 0x14));
        using var blue = new Drawing.SolidBrush(Drawing.Color.FromArgb(0x3B, 0x82, 0xF6));
        using var white = new Drawing.SolidBrush(Drawing.Color.FromArgb(0xF8, 0xFA, 0xFC));
        g.FillRectangle(blue, 0, 0, 16, 3);
        g.FillPolygon(blue, new[] { new Drawing.Point(8, 4), new Drawing.Point(14, 14), new Drawing.Point(11, 14), new Drawing.Point(8, 8), new Drawing.Point(5, 14), new Drawing.Point(2, 14) });
        g.FillRectangle(white, 6, 11, 4, 2);
        return Drawing.Icon.FromHandle(bmp.GetHicon());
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
                catch { }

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
            catch { }

            try
            {
                if (!_instanceMutex.WaitOne(1500))
                {
                    foreach (var proc in otherProcs)
                    {
                        try { if (!proc.HasExited) proc.Kill(); } catch { }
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
                catch
                {
                    // Can't inspect it (e.g. elevated): assume same build rather than killing it
                }
            }
        }
        catch { }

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
                    catch
                    {
                        break;
                    }
                }
            })
            {
                IsBackground = true,
                Name = "ApexHUD-SingleInstance"
            };
            t.Start();
        }
        catch { }
    }

    private void CleanShutdown()
    {
        if (_shuttingDown) return;
        _shuttingDown = true;

        _settings?.Save();
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnDisplayOrPowerChanged;
        Microsoft.Win32.SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        _focusPollTimer?.Stop();
        _topmostTimer?.Stop();
        _telemetry?.Dispose();
        _hub?.UnregisterGlobalHotkey();

        if (_trayIcon != null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            _trayIcon = null;
        }

        foreach (var ov in _overlays)
            ov.Close();

        try { _showHubEvent?.Set(); } catch { }
        try { _showHubEvent?.Dispose(); } catch { }
        try { _quitEvent?.Dispose(); } catch { }
        try { _instanceMutex?.ReleaseMutex(); } catch { }
        try { _instanceMutex?.Dispose(); } catch { }
        _showHubEvent = null;
        _quitEvent = null;
        _instanceMutex = null;

        Shutdown();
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
        catch { }
    }
}
