using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ApexHUD.Core.Settings;
using ApexHUD.Core.Telemetry;
using ApexHUD.Core.Telemetry.Replay;
using ApexHUD.Core.Telemetry.Sdk;
using ApexHUD.Core.Telemetry.Simulation;
using ApexHUD.Core.Telemetry.TrackMap;
using ApexHUD.Windows;

namespace ApexHUD.Core.Diagnostics;

/// <summary>
/// Visual-test mode: renders every overlay from the deterministic race simulator, passed through the
/// production <see cref="SnapshotBuilder"/>, at fixed points of several scenarios. Unlike the README
/// showcase this uses no hand-made snapshots, so the images show what the real pipeline produces.
/// Triggered via: ApexHUD.exe --capture-scenarios "path\to\dir" (exit code 1 when a check of the Hub pages failed).
/// With the key <see cref="RaceControlCapture.SectionsFlag"/> (read from <see cref="Environment.GetCommandLineArgs"/>, so
/// App.xaml.cs is unchanged) it draws the Race Control sections instead (<see cref="RaceControlCapture"/>, QA-13).
/// With the key <see cref="RaceControlCapture.WindowFlag"/> (QA-05, same way) it draws the whole Race Control window
/// (<see cref="RaceControlCapture.CaptureWindow"/>, 12 §8) and then measures the UI cost of the overlays without and with
/// the window open for PERF-03 (<see cref="MeasureOverlayCostWithRaceControl"/>, <c>ui-cost-racecontrol.txt</c>).
/// The simulator has no XY geometry, so the track map panel uses a fixed test outline (<see cref="FixtureOutline"/>)
/// written to a temporary map store and loaded through the production store → learner → builder path. The cars on
/// it are the simulator's cars placed by the builder; the outline itself is a rendering fixture, not a learned map.
/// </summary>
public static class ScenarioScreenshots
{
    private sealed record Shot(string Name, string Scenario, double Seconds, Func<TelemetrySnapshot, bool>? Until = null,
        Action<AppSettings>? Settings = null);

    public static int CaptureAll(string outputDir)
    {
        // --capture-scenarios <dir> --racecontrol-sections: the Race Control sections only (QA-13, 12 §8)
        var args = Environment.GetCommandLineArgs();
        if (RaceControlCapture.IsRequested(args))
            return RaceControlCapture.CaptureSections(outputDir);
        // --capture-scenarios <dir> --racecontrol: the whole window (QA-05, 12 §8) and the overlay cost with it (PERF-03)
        if (RaceControlCapture.IsWindowRequested(args))
            return CaptureRaceControl(outputDir);

        Directory.CreateDirectory(outputDir);
        Log.FilePath = null;

        var shots = new[]
        {
            new Shot("multiclass-race", "multiclass", 600),
            new Shot("multiclass-start", "multiclass", 8),
            new Shot("multiclass-myclass", "multiclass", 600, Settings: s => { s.StandingsOnlyMyClass = true; s.StandingsAnimations = false; }),
            new Shot("lapped-traffic", "lapped", 900),
            new Shot("pit-stop", "pit-refuel", 900, s => s.State == ConnectionState.InPits && s.Fuel.FuelLevelLiters > 40),
            new Shot("after-pit-stop", "pit-refuel", 1200, s => s.Fuel.RefuelRateSource == RefuelRateSource.MeasuredNow && !s.Standings.SelectMany(g => g.Drivers).Any(d => d.IsPlayer && d.IsOnPitRoad)),
            new Shot("spectator", "spectator", 300),
            new Shot("yellow-flag", "yellow", 150),
            new Shot("finish", "finish", 3000, s => s.Session.IsSessionFinished),
            new Shot("endurance-early", "endurance", 200),
            new Shot("endurance-hour", "endurance", 3600),
            new Shot("practice", "sessions", 300),
            new Shot("radar-alongside", "overtakes", 900, s => s.Radar.Proximity == CarProximityState.CarLeft && s.Radar.Cars.Any(c => c.Side == RadarSide.Left && Math.Abs(c.DistanceMeters) < 2.5f)),
            new Shot("radar-fast-behind", "multiclass", 2400, s => s.Radar.Approach == RadarApproachKind.FastCarBehind && s.Radar.ApproachSeconds < 1.6f),
        };

        string mapDir = Path.Combine(Path.GetTempPath(), "ApexHUD.VisualTest", $"trackmaps-{Environment.ProcessId}");
        var store = new TrackMapStore(mapDir);
        try
        {
            TelemetrySnapshot? race = null;
            foreach (var shot in shots)
            {
                var snap = RunScenario(shot, store);
                if (shot.Name == "multiclass-race") race = snap;
                Render(snap, Path.Combine(outputDir, shot.Name), shot.Settings);
            }

            MeasureWidgetUpdates(outputDir, store);

            // No sim: what the service publishes while iRacing is not running
            Render(new TelemetrySnapshot { IsConnected = false, State = ConnectionState.Disconnected, Source = DataSourceKind.Live },
                Path.Combine(outputDir, "disconnected"));

            // Frames stop arriving from a running sim (paused, loading, hung): the service keeps publishing the last
            // good snapshot marked Stale with its age (TelemetryService.PublishStale). Only live data goes stale, so
            // the race snapshot is relabelled as live here; the widgets first get it fresh, as they had on screen.
            var live = race!.ShallowCopy();
            live.IsDemo = false;
            live.Source = DataSourceKind.Live;
            live.SourceLabel = "iRacing";
            var stale = live.ShallowCopy();
            stale.Freshness = DataFreshness.Stale;
            stale.DataAgeSeconds = 3.0;
            Render(stale, Path.Combine(outputDir, "stale"), before: live);
        }
        finally
        {
            try { Directory.Delete(mapDir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        var checks = new List<string>();
        bool hubOk = CaptureHubPages(outputDir, checks);
        File.WriteAllLines(Path.Combine(outputDir, "hub-pages-check.txt"), checks);
        return hubOk ? 0 : 1;
    }

    /// <summary>
    /// The Hub pages "Записи и воспроизведение" and "Диагностика" with real data: simulator recordings written by the
    /// production recorder into a temporary recordings folder (a long session split into parts, a file cut off
    /// mid-write and recovered the way the app does at startup, an export without personal data), one of them played
    /// by a real <see cref="TelemetryService"/> whose snapshots reach the Hub as in the app. The Hub's own buttons are
    /// then pressed and the worker's answers checked, so the images are not the only evidence; every check is listed
    /// in <paramref name="checks"/>. Nothing of the user's (settings, recordings, track maps, log) is read or written.
    /// </summary>
    private static bool CaptureHubPages(string outputDir, List<string> checks)
    {
        string root = Path.Combine(Path.GetTempPath(), "ApexHUD.VisualTest", $"hub-{Environment.ProcessId}");
        string recDir = Path.Combine(root, "recordings");
        string savedRec = TelemetryRecorder.DefaultDirectory;
        string savedMaps = TrackMapStore.DefaultDirectory;
        string savedRefuel = RefuelRateStore.DefaultDirectory;
        TelemetryRecorder.DefaultDirectory = recDir;
        TrackMapStore.DefaultDirectory = Path.Combine(root, "trackmaps");
        RefuelRateStore.DefaultDirectory = Path.Combine(root, "appdata");
        TelemetryService? svc = null;
        HubWindow? hub = null;
        Input.GlobalHotkeys? hotkeys = null;
        bool allOk = true;
        bool Check(string what, bool ok, string observed)
        {
            checks.Add((ok ? "OK    " : "FAIL  ") + what + " — " + observed);
            allOk &= ok;
            return ok;
        }

        try
        {
            Directory.CreateDirectory(recDir);
            string stamp = DateTime.Now.ToString("yyyyMMdd-HHmm", CultureInfo.InvariantCulture);
            string Name(int n) => Path.Combine(recDir, $"session-{stamp}{n:00}{RecordingFormat.Extension}");

            // A long session split into 60 s parts (the app splits at 30 min / 512 MB)
            RecordScenario(Name(1), "endurance", 150, new RecordingLimits { BlockWhenFull = true, MaxSegmentSeconds = 60 });
            // ApexHUD ended mid-write: the gzip stream stops without its tail, under the temporary ".part" name
            string cut = Name(2);
            RecordScenario(cut, "multiclass", 90, null);
            byte[] whole = File.ReadAllBytes(cut);
            File.WriteAllBytes(cut + RecordingFormat.PartSuffix, whole.AsSpan(0, whole.Length * 3 / 5).ToArray());
            File.Delete(cut);
            File.Delete(RecordingMeta.PathFor(cut));
            // The file that is played, and its export without personal data
            string race = Name(3);
            RecordScenario(race, "gt3-race", 120, null);
            RecordingAnonymizer.Export(race, Path.Combine(recDir, Path.GetFileNameWithoutExtension(race) + "-anonymized" + RecordingFormat.Extension));
            int recovered = RecordingCatalog.RecoverIncomplete(recDir); // what the app does at startup
            Check("recovery of the cut-off file", recovered == 1, $"{recovered} file(s) recovered");
            int files = RecordingCatalog.List(recDir).Count;

            var settings = new AppSettings
            {
                DemoMode = true, DemoSource = "Playback", PlaybackFile = race, SimulationSpeed = 4, PlaybackLoop = false,
                RecordLiveTelemetry = true, RecordingFolderLimitGb = 5,
                UiFontFamily = AppSettings.DefaultUiFont, MonoFontFamily = AppSettings.DefaultMonoFont
            };
            LayoutProfiles.EnsureProfiles(settings); // as after loading settings: the layout becomes profile "Default"
            svc = new TelemetryService(TelemetryConfig.FromSettings(settings), new TelemetryServiceOptions { DisableTrackMap = true });
            TelemetrySnapshot? last = null;
            svc.SnapshotReady += s => Volatile.Write(ref last, s);
            svc.Start();
            var service = svc;

            var sampler = new ProcessSampler();
            sampler.Sample();
            DiagnosticContext Context()
            {
                sampler.Sample();
                int open = 0;
                foreach (Window w in Application.Current.Windows)
                    if (w.IsVisible) open++;
                return new DiagnosticContext
                {
                    Snapshot = Volatile.Read(ref last),
                    OpenWindows = open,
                    VisibleWidgets = 0, // this capture shows no overlay windows
                    EnabledWidgets = settings.Widgets.Values.Count(w => w.Enabled),
                    Monitors = System.Windows.Forms.Screen.AllScreens.Length,
                    HotkeyProblem = hub?.Hotkeys?.Summary(),
                    ActiveProfile = DiagnosticReport.ProfileSummary(settings),
                    RecordLiveEnabled = settings.RecordLiveTelemetry,
                    Process = sampler,
                    Settings = DiagnosticReport.SettingsSummary(settings, settings.Widgets.Keys)
                };
            }

            // "Settings changed" does here what the app does for the hotkeys: re-applies the bindings
            var h = hub = new HubWindow(settings, () => hotkeys?.Apply(settings.Hotkeys), () => { }, (_, _, _) => { }, (_, _, _) => { }, _ => { }, () => { }, () => { },
                onPlaybackCommand: cmd => service.SendPlaybackCommand(cmd), diagnostics: Context);
            h.WindowStartupLocation = WindowStartupLocation.Manual;
            h.Left = -24000;
            h.Top = 0;
            h.ShowActivated = false;
            h.ShowInTaskbar = false;
            h.Show();
            // Hotkeys as the app attaches them, but nothing is registered system-wide here (the user's own ApexHUD may
            // hold the same keys): the registrar answers like Windows, with Ctrl+Shift+H "taken by another program"
            Input.Hotkey.TryParse("Ctrl+Shift+H", out var takenKey);
            hotkeys = new Input.GlobalHotkeys(new SimulatedRegistrar(takenKey));
            hotkeys.Apply(settings.Hotkeys);
            h.Hotkeys = hotkeys;
            void Feed()
            {
                var s = Volatile.Read(ref last);
                if (s != null) h.UpdateConnectionStatus(s);
            }
            PlaybackStatus? Pb() => Volatile.Read(ref last)?.Playback;

            Check("playback starts", WaitFor(() => Pb() is { Position: > 10 }, 20), $"position {Pb()?.Position:0.0} s");
            service.SendPlaybackCommand(new PlaybackCommand(PlaybackCommandKind.Pause));
            service.SendPlaybackCommand(new PlaybackCommand(PlaybackCommandKind.Seek, 75.5));
            Check("pause + seek to 75.5 s", WaitFor(() => Volatile.Read(ref last) is { IsHeld: true, Playback: { SeekCount: 1, Seeking: false, Paused: true } }, 20),
                $"position {Pb()?.Position:0.000} s, seeks {Pb()?.SeekCount}");

            // The page the Hub opens on, filled from the same snapshots
            WaitFor(() => { Feed(); return false; }, 1.2); // a second timer tick: CPU is averaged between samples
            string Ov(string row) => h.OverviewValue(row);
            Check("the Hub opens on the overview", h.PageOverview.Visibility == Visibility.Visible && h.PageTitle.Text == "Обзор", h.PageTitle.Text);
            Check("overview: source, track, car and session from the snapshot",
                Ov("Подключение").StartsWith("ФАЙЛ (пауза)", StringComparison.Ordinal) && Ov("Данные") == "воспроизведение на паузе"
                && Ov("Трасса") is not ("—" or "") && Ov("Автомобиль") is not ("—" or "") && Ov("Сессия").StartsWith("Гонка · круг ", StringComparison.Ordinal),
                $"{Ov("Подключение")} | {Ov("Данные")} | {Ov("Трасса")} | {Ov("Автомобиль")} | {Ov("Сессия")}");
            Check("overview: overlay, recording and health",
                Ov("Виджеты").Contains("Relative", StringComparison.Ordinal) && Ov("Режим").StartsWith("не закреплён", StringComparison.Ordinal)
                && h.OvRecordText.Text.Length > 0 && Ov("Журнал").Length > 0 && Ov("Нагрузка").StartsWith("ЦП ", StringComparison.Ordinal)
                && !Ov("Нагрузка").Contains('…') && Ov("Горячие клавиши").StartsWith("не работают", StringComparison.Ordinal), // Ctrl+Shift+H is "taken"
                $"{Ov("Виджеты")} | {Ov("Режим")} | {h.OvRecordText.Text} | {Ov("Журнал")} | {Ov("Горячие клавиши")} | {Ov("Нагрузка")}");
            Check("overview: source switches and the profile list", h.DemoModeCheck.IsChecked == true && h.RecordTelemetryCheck.IsChecked == true
                && h.OvProfileCombo.Items.Count == settings.Profiles.Count && (h.OvProfileCombo.SelectedItem as ComboBoxItem)?.Tag as string == settings.ActiveProfile,
                $"{h.OvProfileCombo.Items.Count} profile(s), selected {(h.OvProfileCombo.SelectedItem as ComboBoxItem)?.Tag}");
            RenderWindow(h, Path.Combine(outputDir, "hub-overview.png"));

            h.TabRecordings.IsChecked = true;
            Check("recordings list loads", WaitFor(() => { Feed(); return h.RecList.Items.Count == files; }, 15), $"{h.RecList.Items.Count} of {files} files");
            string rows = string.Join(" | ", h.RecList.Items.OfType<ListBoxItem>().Select(i => string.Join(" ", ((Grid)i.Content).Children.OfType<TextBlock>().Skip(1).Select(t => t.Text))));
            Check("list shows parts, recovery and export", rows.Contains("часть 3") && rows.Contains("восстановлена") && rows.Contains("обезличена"), rows);
            foreach (ListBoxItem item in h.RecList.Items)
                if (item.Tag is RecordingEntry e && string.Equals(e.Path, Path.GetFullPath(race), StringComparison.OrdinalIgnoreCase))
                    h.RecList.SelectedItem = item;
            Feed();
            PumpUi();
            Check("panel shows the paused file", h.PbStateText.Text == "ПАУЗА" && h.PbTimeText.Text.StartsWith("01:15", StringComparison.Ordinal)
                && h.PbFileText.Text == Path.GetFileName(race), $"{h.PbStateText.Text} · {h.PbTimeText.Text} · {h.PbFileText.Text}");
            RenderWindow(h, Path.Combine(outputDir, "hub-recordings.png"));

            // The Hub's own buttons, answered by the worker
            h.PbPlayPauseBtn.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Check("Hub ▶ plays", WaitFor(() => { Feed(); return Pb() is { Paused: false, Position: > 76 } && h.PbStateText.Text == "ВОСПРОИЗВЕДЕНИЕ"; }, 10),
                $"{h.PbStateText.Text}, position {Pb()?.Position:0.0} s");
            h.PbPlayPauseBtn.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Check("Hub ❚❚ pauses and holds", WaitFor(() => { Feed(); return Volatile.Read(ref last) is { IsHeld: true, Playback.Paused: true } && h.PbStateText.Text == "ПАУЗА"; }, 10),
                $"{h.PbStateText.Text}, position {Pb()?.Position:0.0} s");
            h.PbSeekSlider.Value = 30;
            var key = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(h.PbSeekSlider)!, 0, Key.Left) { RoutedEvent = Keyboard.KeyUpEvent };
            h.PbSeekSlider.RaiseEvent(key);
            Check("Hub seek bar seeks back to 30 s", WaitFor(() => { Feed(); return Pb() is { SeekCount: 2, Seeking: false, Paused: true } && h.PbTimeText.Text.StartsWith("00:30", StringComparison.Ordinal); }, 15),
                $"position {Pb()?.Position:0.000} s, seeks {Pb()?.SeekCount}, {h.PbTimeText.Text}");
            h.PbStopBtn.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Check("Hub ■ returns to the start", WaitFor(() => { Feed(); return Pb() is { Paused: true, Seeking: false, SeekCount: 3 } && Pb()!.Position < 0.05; }, 15),
                $"position {Pb()?.Position:0.000} s, seeks {Pb()?.SeekCount}");

            // Layout profiles, through the page's own controls (dialogs that ask for confirmation are not pressed here;
            // LayoutProfileTests cover reset, delete, import and export)
            void Click(ButtonBase b) => b.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            void SelectProfile(string name) =>
                h.ProfList.SelectedItem = h.ProfList.Items.OfType<ListBoxItem>().First(i => string.Equals((string)i.Tag, name, StringComparison.Ordinal));
            h.TabLayouts.IsChecked = true;
            Feed();
            PumpUi();
            h.ProfPresetCombo.SelectedItem = h.ProfPresetCombo.Items.OfType<ComboBoxItem>().First(i => (string)i.Tag == "Multiclass");
            Click(h.ProfCreateBtn);
            var multi = LayoutProfiles.Find(settings, "Multiclass");
            Check("profile from a preset", multi is { Preset: "Multiclass" } && settings.ActiveProfile == "Default" && h.ProfList.Items.Count == 2
                && (h.ProfList.SelectedItem as ListBoxItem)?.Tag as string == "Multiclass",
                $"{h.ProfList.Items.Count} profiles, active {settings.ActiveProfile}, selected {(h.ProfList.SelectedItem as ListBoxItem)?.Tag}");
            h.ProfSessRace.IsChecked = true;
            Click(h.ProfSessRace);
            string carNow = Volatile.Read(ref last)?.Session.PlayerCarPath ?? "";
            Feed();
            Click(h.ProfAddCarBtn);
            Check("rule: race session + current car", multi != null && multi.Sessions.SequenceEqual(new[] { "Race" }) && carNow.Length > 0
                && multi.Cars.SequenceEqual(new[] { carNow }) && LayoutProfiles.FindAuto(settings, carNow, "Race") == multi,
                $"sessions [{string.Join(",", multi?.Sessions ?? new())}], cars [{string.Join(",", multi?.Cars ?? new())}], snapshot car {carNow}");
            h.ProfNameBox.Text = "Мультикласс: гонка";
            Click(h.ProfRenameBtn);
            Check("rename strips characters a file name cannot hold", multi?.Name == "Мультикласс гонка" && h.ProfActionText.Text.Contains("убраны", StringComparison.Ordinal),
                $"{multi?.Name} · {h.ProfActionText.Text}");
            SelectProfile("Default");
            Click(h.ProfDuplicateBtn);
            Check("duplicate", LayoutProfiles.Find(settings, "Default — копия") is { Sessions.Count: 0, Cars.Count: 0 } && h.ProfList.Items.Count == 3,
                $"{h.ProfList.Items.Count} profiles");
            var defaultOn = settings.Widgets.Where(kv => kv.Value.Enabled).Select(kv => kv.Key).OrderBy(k => k).ToList();
            var multiOn = multi!.Widgets.Where(kv => kv.Value.Enabled).Select(kv => kv.Key).OrderBy(k => k).ToList();
            SelectProfile(multi.Name);
            Click(h.ProfActivateBtn);
            var liveOn = settings.Widgets.Where(kv => kv.Value.Enabled).Select(kv => kv.Key).OrderBy(k => k).ToList();
            Check("activate makes the profile's layout live", settings.ActiveProfile == multi.Name && liveOn.SequenceEqual(multiOn)
                && !defaultOn.SequenceEqual(multiOn) && settings.StandingsMaxRows == 8 && !h.ProfActivateBtn.IsEnabled && !h.ProfDeleteBtn.IsEnabled,
                $"active {settings.ActiveProfile}; widgets on: {string.Join(",", liveOn)} (Default had {string.Join(",", defaultOn)}); Standings rows {settings.StandingsMaxRows}");
            Check("diagnostics names no profile", DiagnosticReport.ProfileSummary(settings) == "2 из 3 · пресет Multiclass · с правилами · автопереключение вкл.",
                DiagnosticReport.ProfileSummary(settings));
            RenderWindow(h, Path.Combine(outputDir, "hub-layouts.png"));

            // Hotkeys (attached right after the Hub was created, as in the app)
            h.TabHotkeys.IsChecked = true;
            PumpUi();
            (TextBox Box, TextBlock Status) Row(Input.HotkeyAction a)
            {
                var g = h.HotkeyPanel.Children.OfType<Grid>().First(x => x.Children.OfType<TextBox>().Any(b => (Input.HotkeyAction)b.Tag == a));
                return (g.Children.OfType<TextBox>().Single(), g.Children.OfType<TextBlock>().Last());
            }
            Check("a taken combination is shown", Row(Input.HotkeyAction.ToggleOverlays).Status.Text.Contains("другой программой", StringComparison.Ordinal)
                && Row(Input.HotkeyAction.ToggleLock).Status.Visibility != Visibility.Visible, Row(Input.HotkeyAction.ToggleOverlays).Status.Text);
            h.HandleHotkeyKey(Input.HotkeyAction.ToggleRadar, Key.R, ModifierKeys.Control | ModifierKeys.Alt);
            Check("Ctrl+Alt+R assigned and registered", settings.Hotkeys["ToggleRadar"] == "Ctrl+Alt+R" && hotkeys.Active.Contains(Input.HotkeyAction.ToggleRadar)
                && Row(Input.HotkeyAction.ToggleRadar).Box.Text == "Ctrl+Alt+R", $"{settings.Hotkeys["ToggleRadar"]} · {h.HotkeyActionText.Text}");
            h.HandleHotkeyKey(Input.HotkeyAction.OpenHub, Key.L, ModifierKeys.Control | ModifierKeys.Shift);
            Check("a combination of another action is refused", settings.Hotkeys["OpenHub"] == "" && h.HotkeyActionText.Text.Contains("уже назначено", StringComparison.Ordinal),
                h.HotkeyActionText.Text);
            Check("hotkeys are released while a box waits", hotkeys.Active.Count == 0, $"{hotkeys.Active.Count} registered");
            h.HandleHotkeyKey(Input.HotkeyAction.OpenHub, Key.Escape, ModifierKeys.None);
            Check("Esc cancels and registers them again", hotkeys.Active.Count == 2 && settings.Hotkeys["OpenHub"] == "", $"{hotkeys.Active.Count} registered");
            h.HandleHotkeyKey(Input.HotkeyAction.ToggleFuel, Key.F, ModifierKeys.None);
            Check("a bare letter is refused", settings.Hotkeys["ToggleFuel"] == "" && h.HotkeyActionText.Text.Contains("Ctrl или Alt", StringComparison.Ordinal),
                h.HotkeyActionText.Text);
            h.HandleHotkeyKey(Input.HotkeyAction.ToggleFuel, Key.F13, ModifierKeys.None);
            Check("F13 needs no modifier", settings.Hotkeys["ToggleFuel"] == "F13" && hotkeys.Active.Contains(Input.HotkeyAction.ToggleFuel) && hotkeys.Active.Count == 3,
                $"{settings.Hotkeys["ToggleFuel"]} · {hotkeys.Active.Count} registered");
            Check("footer names the lock key", h.FooterHintText.Text.EndsWith("Ctrl+Shift+L", StringComparison.Ordinal), h.FooterHintText.Text);
            RenderWindow(h, Path.Combine(outputDir, "hub-hotkeys.png"));

            // The overview's quick switch: the same path as "Активировать" on the profiles page
            h.TabOverview.IsChecked = true;
            PumpUi();
            int profilesBefore = h.OvProfileCombo.Items.Count;
            h.OvProfileCombo.SelectedItem = h.OvProfileCombo.Items.OfType<ComboBoxItem>().First(i => (string)i.Tag == "Default");
            PumpUi();
            Check("overview switches the layout profile", settings.ActiveProfile == "Default" && profilesBefore == 3 && h.OvProfileCombo.Items.Count == 3
                && (h.OvProfileCombo.SelectedItem as ComboBoxItem)?.Tag as string == "Default"
                && h.ProfList.Items.OfType<ListBoxItem>().Count(i => ((string)i.Tag) == "Default") == 1,
                $"active {settings.ActiveProfile}, {h.OvProfileCombo.Items.Count} in the list");

            // The remaining pages, rendered for review of the look
            foreach (var (tab, file) in new (RadioButton Tab, string File)[]
                     {
                         (h.TabWidgets, "hub-widgets.png"), (h.TabPosition, "hub-position.png"),
                         (h.TabAppearance, "hub-appearance.png"), (h.TabHudPrefs, "hub-hudprefs.png")
                     })
            {
                tab.IsChecked = true;
                PumpUi();
                RenderWindow(h, Path.Combine(outputDir, file));
            }

            // Window events end to end: does Windows deliver a foreground change to the watcher that replaced the
            // 150 ms focus poll? Checkable only when this process may take the foreground (Windows refuses that to a
            // process the user is not working in) — otherwise SKIP. The probe window is off-screen.
            int fgUpdates = 0;
            var watcher = Native.ForegroundWatcher.TryStart(() => fgUpdates++);
            var probe = new Window { Width = 160, Height = 60, Left = -24000, Top = 400, WindowStyle = WindowStyle.ToolWindow, ShowInTaskbar = false, Title = "ApexHUD visual test" };
            try
            {
                Check("window-event hooks install", watcher is { HookCount: 3 }, $"{watcher?.HookCount ?? 0} of 3 hooks");
                probe.Show();
                probe.Activate();
                WaitFor(() => fgUpdates > 0, 2);
                bool probeInFront = Native.Win32.GetForegroundWindow() == new System.Windows.Interop.WindowInteropHelper(probe).Handle;
                if (probeInFront) Check("a foreground change reaches the watcher", fgUpdates > 0, $"{watcher?.Events} events → {fgUpdates} updates");
                else checks.Add("SKIP  a foreground change reaches the watcher — Windows did not give this process the foreground (" + (watcher?.Events ?? 0) + " events seen)");
            }
            finally
            {
                probe.Close();
                watcher?.Dispose();
            }

            h.TabDiagnostics.IsChecked = true;
            WaitFor(() => { Feed(); return false; }, 1.2); // two ticks of the 500 ms refresh: CPU is averaged between samples
            Check("diagnostics page filled", h.DiagPanel.Children.Count > 0, $"{h.DiagPanel.Children.Count / 2} sections");
            RenderWindow(h, Path.Combine(outputDir, "hub-diagnostics.png"));
            h.Height = 1180; // the whole page, for review (the default window scrolls)
            WaitFor(() => { Feed(); return false; }, 0.6);
            RenderWindow(h, Path.Combine(outputDir, "hub-diagnostics-full.png"));
        }
        catch (Exception ex)
        {
            Check("capture", false, ex.GetType().Name + ": " + ex.Message);
        }
        finally
        {
            svc?.Dispose();
            hub?.Hide();
            hotkeys?.Dispose();
            TelemetryRecorder.DefaultDirectory = savedRec;
            TrackMapStore.DefaultDirectory = savedMaps;
            RefuelRateStore.DefaultDirectory = savedRefuel;
            try { Directory.Delete(root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        return allOk;
    }

    /// <summary>Stands in for RegisterHotKey in the visual test: nothing is registered system-wide, and one combination
    /// answers as if another program held it (Win32 error 1409, ERROR_HOTKEY_ALREADY_REGISTERED).</summary>
    private sealed class SimulatedRegistrar : Input.IHotkeyRegistrar
    {
        private readonly Input.Hotkey _taken;
        public SimulatedRegistrar(Input.Hotkey taken) => _taken = taken;

        public bool Register(int id, Input.Hotkey hotkey, out int error)
        {
            error = hotkey == _taken ? 1409 : 0;
            return error == 0;
        }

        public void Unregister(int id) { }
    }

    /// <summary>Every frame of a scenario through the production recorder (never dropping), 60 Hz timestamps.</summary>
    private static void RecordScenario(string path, string scenario, double seconds, RecordingLimits? limits)
    {
        var sim = ScenarioLibrary.Create(scenario).Create();
        var rec = TelemetryRecorder.CreateAt(path, limits ?? new RecordingLimits { BlockWhenFull = true });
        int n = (int)Math.Round(seconds * RaceSimulator.Hz), written = 0;
        for (int i = 0; i < n; i++)
        {
            sim.Step();
            if (sim.IsSimExited || sim.IsFrozen) continue;
            rec.Write(sim.Frame, sim.SessionInfoVersion, () => sim.Yaml, written++ / RaceSimulator.Hz);
        }
        rec.Stop("stopped");
        if (!rec.WaitForExit(TimeSpan.FromSeconds(30)) || rec.State != RecorderState.Stopped)
            throw new InvalidOperationException($"recording {scenario} did not finish: {rec.State} {rec.Reason}");
    }

    private static bool WaitFor(Func<bool> condition, double seconds)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.Elapsed.TotalSeconds < seconds)
        {
            if (condition()) return true;
            PumpUi();
            Thread.Sleep(15);
        }
        return condition();
    }

    private static void PumpUi()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background,
            new DispatcherOperationCallback(_ => { frame.Continue = false; return null; }), null);
        Dispatcher.PushFrame(frame);
    }

    private static void RenderWindow(Window w, string file)
    {
        w.UpdateLayout();
        var rtb = new RenderTargetBitmap((int)Math.Ceiling(w.ActualWidth * 1.5), (int)Math.Ceiling(w.ActualHeight * 1.5), 144, 144,
            System.Windows.Media.PixelFormats.Pbgra32);
        rtb.Render(w);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(rtb));
        using var fs = File.Create(file);
        enc.Save(fs);
    }

    /// <summary>
    /// Rendering fixture for the track map panel: a closed polar curve r(θ) (always simple, never crosses itself)
    /// scaled so that its length equals the session track length, sampled at equal arc-length steps from the
    /// start/finish line, clockwise, centred on the origin. Not derived from any real track.
    /// </summary>
    internal static TrackMapPoint[] FixtureOutline(double lengthMeters, int bins = 1000)
    {
        const int Fine = 20000;
        var fx = new double[Fine + 1];
        var fy = new double[Fine + 1];
        var fs = new double[Fine + 1];
        for (int i = 0; i <= Fine; i++)
        {
            double t = 2 * Math.PI * i / Fine;
            double r = 1 + 0.22 * Math.Cos(3 * t) + 0.12 * Math.Sin(2 * t + 0.6) + 0.05 * Math.Cos(5 * t);
            fx[i] = r * Math.Sin(t);
            fy[i] = r * Math.Cos(t);
            if (i > 0) fs[i] = fs[i - 1] + Math.Sqrt((fx[i] - fx[i - 1]) * (fx[i] - fx[i - 1]) + (fy[i] - fy[i - 1]) * (fy[i] - fy[i - 1]));
        }
        double scale = lengthMeters / fs[Fine];
        var pts = new TrackMapPoint[bins];
        double cx = 0, cy = 0;
        int j = 0;
        for (int k = 0; k < bins; k++)
        {
            double s = fs[Fine] * k / bins;
            while (j < Fine - 1 && fs[j + 1] < s) j++;
            double seg = fs[j + 1] - fs[j];
            double u = seg > 0 ? (s - fs[j]) / seg : 0;
            pts[k] = new TrackMapPoint((fx[j] + (fx[j + 1] - fx[j]) * u) * scale, (fy[j] + (fy[j + 1] - fy[j]) * u) * scale);
            cx += pts[k].X; cy += pts[k].Y;
        }
        cx /= bins; cy /= bins;
        for (int k = 0; k < bins; k++) pts[k] = new TrackMapPoint(pts[k].X - cx, pts[k].Y - cy);
        return pts;
    }

    private static TelemetrySnapshot RunScenario(Shot shot, TrackMapStore store, Action<TelemetrySnapshot>? onSnapshot = null)
    {
        var def = ScenarioLibrary.Create(shot.Scenario);
        var sim = def.Create();
        double lengthMeters = sim.TrackLengthKm * 1000.0;
        var quality = new TrackMapQuality { LapsUsed = 1, LapLengthMeters = lengthMeters };
        if (!TrackMapData.TryCreate(999, "Grand Prix", lengthMeters, FixtureOutline(lengthMeters), quality,
                DateTime.UtcNow, DateTime.UtcNow, out var fixture, out string err) || !store.TrySave(fixture!, out err))
            throw new InvalidOperationException("track map fixture rejected: " + err);
        var builder = new SnapshotBuilder { MapLearner = new TrackMapLearner(store, saveInBackground: false) };
        var opt = new BuildOptions { HeavyIntervalFrames = 1, RelativeCarsEachSide = 4, StandingsMaxRows = 12, LearnTrackMap = false };
        TelemetrySnapshot? last = null;
        int frames = (int)(shot.Seconds * RaceSimulator.Hz);
        for (int i = 0; i < frames; i++)
        {
            sim.Step();
            if (sim.IsSimExited || sim.IsFrozen) continue;
            builder.UpdateSessionInfo(sim.SessionInfoVersion, () => sim.Yaml);
            var s = builder.Build(sim.Frame, opt);
            if (s == null) continue;
            last = s;
            onSnapshot?.Invoke(s);
            if (shot.Until != null && shot.Until(s)) break;
        }
        if (last == null) throw new InvalidOperationException("scenario produced no frames: " + shot.Scenario);
        last.IsDemo = true;
        last.Source = DataSourceKind.Simulation;
        last.SourceLabel = "SIM " + def.Title;
        return last;
    }

    /// <param name="before">What the widgets showed just before <paramref name="snap"/> (for the stale scene).</param>
    private static void Render(TelemetrySnapshot snap, string prefix, Action<AppSettings>? tweak = null,
        TelemetrySnapshot? before = null)
    {
        var settings = new AppSettings
        {
            DemoMode = true, Locked = true, UiSkin = "IRacingNative", BackgroundOpacity = 0.9,
            UiFontFamily = AppSettings.DefaultUiFont, MonoFontFamily = AppSettings.DefaultMonoFont,
            StandingsMaxRows = 12, ShowStandingsHeader = true, ShowRelativeHeader = true, RadarAutoHideWhenClear = false
        };
        tweak?.Invoke(settings);

        var windows = new (string Key, OverlayWindowBase Win)[]
        {
            ("relative", new RelativeWindow(settings)),
            ("standings", new StandingsWindow(settings)),
            ("fuel", new FuelWindow(settings)),
            ("inputs", new InputsWindow(settings)),
            ("radar", new RadarWindow(settings)),
            ("trackmap", new TrackMapWindow(settings)),
            ("ffbclip", new FfbClipWindow(settings)),
        };

        var stage = new StackPanel { Orientation = Orientation.Horizontal, Background = FormatHelpers.GetFrozenBrush("#FF0F1218") };
        var hosts = new Border[windows.Length];
        for (int i = 0; i < windows.Length; i++)
        {
            var w = windows[i].Win;
            if (before != null) for (int k = 0; k < 4; k++) UpdateWindow(w, before);
            for (int k = 0; k < 4; k++) UpdateWindow(w, snap); // settle row pools / animations baseline
            w.UpdateSourceBadge(snap);
            var content = (UIElement)w.Content;
            w.Content = null;
            hosts[i] = new Border { Padding = new Thickness(10), VerticalAlignment = VerticalAlignment.Top, Child = content, Background = FormatHelpers.GetFrozenBrush("#FF0F1218") };
            stage.Children.Add(hosts[i]);
        }

        var stageWin = new Window
        {
            WindowStyle = WindowStyle.None, ShowInTaskbar = false, ShowActivated = false,
            Left = -24000, Top = 0, SizeToContent = SizeToContent.WidthAndHeight, Content = stage
        };
        stageWin.Show();
        stage.UpdateLayout();

        var rtb = new RenderTargetBitmap(
            (int)Math.Ceiling(stage.ActualWidth * 1.5), (int)Math.Ceiling(stage.ActualHeight * 1.5), 144, 144,
            System.Windows.Media.PixelFormats.Pbgra32);
        rtb.Render(stage);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(rtb));
        using (var fs = File.Create(prefix + ".png")) enc.Save(fs);

        stageWin.Close();
        foreach (var (_, w) in windows) w.Close();
    }

    /// <summary>
    /// The UI thread's cost per snapshot, measured: the multiclass scenario (60 Hz) feeds the six overlays the way the
    /// app does — source badges and Inputs / Radar every snapshot, Relative / Fuel / Standings / Track Map every 4th —
    /// and each snapshot is timed together with WPF measure / arrange (UpdateLayout) of all six. Not included: WPF
    /// rendering on its render thread, the GPU, DWM composition. Writes ui-cost.txt.
    /// </summary>
    private static void MeasureWidgetUpdates(string outputDir, TrackMapStore store) =>
        File.WriteAllLines(Path.Combine(outputDir, "ui-cost.txt"), MeasureOverlays(store, null).Lines());

    /// <summary>
    /// QA-05 for PERF-03: draws the Race Control window (<see cref="RaceControlCapture.CaptureWindow"/>), then measures the
    /// overlays' UI cost per snapshot (<see cref="MeasureOverlays"/>) without the window, with it, and without it again (the
    /// second baseline shows the drift of the machine), and writes <c>ui-cost-racecontrol.txt</c>. Returns the exit code
    /// of the window capture (1 also when the measurement failed). The default folders are replaced for the measurement too.
    /// </summary>
    private static int CaptureRaceControl(string outputDir)
    {
        int code = RaceControlCapture.CaptureWindow(outputDir);
        if (code == RaceControlCapture.RefusedExitCode) return code;
        Log.FilePath = null;
        using var dirs = HarnessDirectories.Redirect("rcw-cost");
        string file = Path.Combine(outputDir, "ui-cost-racecontrol.txt");
        try
        {
            File.WriteAllLines(file, MeasureOverlayCostWithRaceControl(new TrackMapStore(Path.Combine(dirs.Root, "trackmaps"))));
        }
        catch (Exception ex)
        {
            File.WriteAllLines(file, ["FAILED: the measurement did not finish — " + ex.GetType().Name + ": " + ex.Message]);
            code = 1;
        }
        return code;
    }

    /// <summary>
    /// T-PERF-10 (B-09, B-10, B-11), class A on the machine that runs it: the overlay measurement of
    /// <see cref="MeasureOverlays"/> three times — without Race Control, with the whole window fed at 4 Hz on the same UI
    /// thread (<see cref="RaceControlUiLoad"/>), without it again. B-09 is the growth of the overlays' p99; B-10 the
    /// dispatcher chunks of the window; B-11 the largest pace series after decimation.
    /// </summary>
    internal static List<string> MeasureOverlayCostWithRaceControl(TrackMapStore store)
    {
        var before = MeasureOverlays(store, null);
        OverlayCost with;
        int applied, points;
        List<double> apply, ops;
        using (var load = RaceControlUiLoad.Start(store))
        {
            with = MeasureOverlays(store, load);
            applied = load.Applied;
            points = load.MaxChartPoints;
            apply = load.ApplyMicroseconds;
            ops = load.OperationMicroseconds;
        }
        var after = MeasureOverlays(store, null);

        double p99Base = Math.Max(before.P99, after.P99);
        int over4 = ops.Count(x => x > 4000);
        var lines = new List<string>
        {
            "UI cost of the overlays without and with the Race Control window (QA-05 → PERF-03, T-PERF-10). Measured, class A on this machine; not a soak (class B).",
            "Overlays: multiclass scenario, 60 s at 60 Hz after a 10 s warm-up, six overlays, WPF measure/arrange included (as ui-cost.txt).",
            $"Race Control: the whole window (Strategist, 1920 × 1080, Comfortable) on SC-14 after 1 h, a frame every {RaceControlUiLoad.FramesPerCompose} snapshots (4 Hz); simulator, history, strategy and composition run untimed (other threads in the app).",
            "The window is laid out in a hidden presentation source (DL-024): DWM composition, the GPU and the WPF render thread are not in these numbers.",
            "",
            "overlays without the window (1st):  " + Stats(before.All),
            "overlays with the window:           " + Stats(with.All),
            "overlays without the window (2nd):  " + Stats(after.All),
            string.Create(CultureInfo.InvariantCulture, $"B-09: p99 with the window − larger baseline p99 = {with.P99 - p99Base:0} µs (budget +1000 µs)"),
            "",
            $"Race Control frames applied: {applied}",
            "ApplyFrame call:                    " + Stats(apply),
            "dispatcher operations after a frame: " + Stats(ops),
            string.Create(CultureInfo.InvariantCulture, $"B-10: operations over 4 ms: {over4} of {ops.Count} (budget: p99 ≤ 4 ms per chunk)"),
            string.Create(CultureInfo.InvariantCulture, $"B-11: largest pace series after decimation: {points} points (budget ≤ {ApexHUD.Windows.RaceControl.Controls.Charts.ChartDecimation.MaxPointsPerSeries})"),
            "",
            BuildLine(),
        };
        return lines;
    }

    private static string BuildLine()
    {
#if DEBUG
        const string build = "Debug";
#else
        const string build = "Release";
#endif
        return $"build {build}, {Environment.ProcessorCount} logical CPUs, {System.Runtime.InteropServices.RuntimeInformation.OSDescription}, {System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription}";
    }

    private static string Stats(List<double> v)
    {
        if (v.Count == 0) return "no frames";
        var s = v.OrderBy(x => x).ToArray();
        double P(double p) => s[Math.Clamp((int)Math.Ceiling(p * s.Length) - 1, 0, s.Length - 1)];
        return string.Create(CultureInfo.InvariantCulture,
            $"n={s.Length} mean={s.Average():0} p50={P(0.50):0} p95={P(0.95):0} p99={P(0.99):0} max={s[^1]:0} µs");
    }

    /// <summary>The overlays' cost per snapshot of one measurement run.</summary>
    private sealed class OverlayCost
    {
        public List<double> All { get; } = new(4000);
        public List<double> Heavy { get; } = new(1000);
        public List<double> Light { get; } = new(3000);
        public long Allocated { get; set; }
        public Dictionary<string, (double Us, long Bytes, int Calls)> Parts { get; } = new();

        public double P99 => All.Count == 0 ? double.NaN : All.OrderBy(x => x).ElementAt(Math.Max(0, (int)Math.Ceiling(0.99 * All.Count) - 1));

        /// <summary>The lines of <c>ui-cost.txt</c> (phase 2 format).</summary>
        public List<string> Lines()
        {
            var lines = new List<string>
            {
                "UI-thread cost per snapshot (measured): multiclass scenario, 60 s at 60 Hz after a 10 s warm-up, six overlays, WPF measure/arrange included",
                "all snapshots:                       " + Stats(All),
                "with Relative/Fuel/Standings/Map:    " + Stats(Heavy),
                "badges + Inputs + Radar only:        " + Stats(Light),
                string.Create(CultureInfo.InvariantCulture, $"UI allocations: {(All.Count == 0 ? 0 : Allocated / All.Count)} bytes per snapshot (mean)"),
                string.Create(CultureInfo.InvariantCulture, $"p99 = {P99 / 16667.0 * 100:0.0} % of the 16.7 ms frame at 60 Hz"),
                "not included: WPF render thread, GPU, DWM composition, effect on iRacing FPS",
                BuildLine(),
                "per step (mean per call):"
            };
            foreach (var (key, v) in Parts.OrderByDescending(p => p.Value.Bytes))
                lines.Add(string.Create(CultureInfo.InvariantCulture,
                    $"  {key,-30} {v.Us / v.Calls,8:0.0} µs  {v.Bytes / v.Calls,8} B   ({v.Calls} calls)"));
            return lines;
        }
    }

    /// <param name="raceControl">QA-05: the Race Control window fed between the snapshots (its work is not in the overlay times).</param>
    private static OverlayCost MeasureOverlays(TrackMapStore store, RaceControlUiLoad? raceControl)
    {
        var settings = new AppSettings
        {
            DemoMode = true, Locked = true, UiSkin = "IRacingNative", BackgroundOpacity = 0.9,
            UiFontFamily = AppSettings.DefaultUiFont, MonoFontFamily = AppSettings.DefaultMonoFont, RadarAutoHideWhenClear = false
        };
        var relative = new RelativeWindow(settings);
        var standings = new StandingsWindow(settings);
        var fuel = new FuelWindow(settings);
        var inputs = new InputsWindow(settings);
        var radar = new RadarWindow(settings);
        var map = new TrackMapWindow(settings);
        var windows = new OverlayWindowBase[] { relative, standings, fuel, inputs, radar, map };
        var stage = new StackPanel { Orientation = Orientation.Horizontal, Background = FormatHelpers.GetFrozenBrush("#FF0F1218") };
        foreach (var w in windows)
        {
            var content = (UIElement)w.Content!;
            w.Content = null;
            stage.Children.Add(new Border { Padding = new Thickness(10), VerticalAlignment = VerticalAlignment.Top, Child = content });
        }
        var stageWin = new Window
        {
            WindowStyle = WindowStyle.None, ShowInTaskbar = false, ShowActivated = false,
            Left = -24000, Top = 0, SizeToContent = SizeToContent.WidthAndHeight, Content = stage
        };
        stageWin.Show();

        const int warmUp = 600; // 10 s: JIT, row pools, track map
        var cost = new OverlayCost();
        var all = cost.All;
        var heavy = cost.Heavy;
        var light = cost.Light;
        long allocated = 0;
        int n = 0;
        var parts = cost.Parts;
        try
        {
            RunScenario(new Shot("ui-cost", "multiclass", 70), store, s =>
            {
                s.IsDemo = true;
                s.Source = DataSourceKind.Simulation;
                s.SourceLabel = "SIM";
                bool heavyFrame = n % 4 == 0;
                long a0 = GC.GetAllocatedBytesForCurrentThread();
                long t0 = Stopwatch.GetTimestamp();
                long tm = t0, am = a0;
                void Part(string key) // the share of each step (the clock and counter reads cost about 0.1 µs)
                {
                    long t = Stopwatch.GetTimestamp(), a = GC.GetAllocatedBytesForCurrentThread();
                    if (n >= warmUp)
                    {
                        var c = parts.GetValueOrDefault(key);
                        parts[key] = (c.Us + (t - tm) * 1e6 / Stopwatch.Frequency, c.Bytes + (a - am), c.Calls + 1);
                    }
                    tm = t;
                    am = a;
                }
                foreach (var w in windows) w.UpdateSourceBadge(s);
                Part("source badges (6)");
                if (OverlayFeed.FeedsInputs(s)) inputs.UpdateData(s);
                Part("Inputs");
                radar.UpdateData(OverlayFeed.ForRadar(s));
                Part("Radar");
                if (heavyFrame)
                {
                    relative.UpdateData(s);
                    Part("Relative");
                    fuel.UpdateData(s);
                    Part("Fuel");
                    standings.UpdateData(s);
                    Part("Standings");
                    map.UpdateData(OverlayFeed.ForTrackMap(s));
                    Part("Track Map");
                }
                stage.UpdateLayout();
                Part("WPF measure/arrange/OnRender");
                double us = (Stopwatch.GetTimestamp() - t0) * 1e6 / Stopwatch.Frequency;
                long a1 = GC.GetAllocatedBytesForCurrentThread();
                if (n >= warmUp)
                {
                    all.Add(us);
                    (heavyFrame ? heavy : light).Add(us);
                    allocated += a1 - a0;
                }
                n++;
                // QA-05: the Race Control window takes its frames between the overlay snapshots, on the same UI thread
                raceControl?.Frame();
            });
        }
        finally
        {
            stageWin.Close();
            foreach (var w in windows) w.Close();
        }
        cost.Allocated = allocated;
        return cost;
    }

    private static void UpdateWindow(OverlayWindowBase w, TelemetrySnapshot s)
    {
        switch (w)
        {
            case RelativeWindow r: r.UpdateData(s); break;
            case StandingsWindow st: st.UpdateData(s); break;
            case FuelWindow f: f.UpdateData(s); break;
            case InputsWindow i: if (OverlayFeed.FeedsInputs(s)) i.UpdateData(s); break;
            case RadarWindow rd: rd.UpdateData(OverlayFeed.ForRadar(s)); break;
            case TrackMapWindow tm: tm.UpdateData(OverlayFeed.ForTrackMap(s)); break;
            case FfbClipWindow fc: fc.UpdateData(s); break;
        }
    }
}
