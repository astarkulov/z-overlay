using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using ApexHUD.Core.Settings;
using ApexHUD.Core.Telemetry;
using ApexHUD.Core.Telemetry.Sdk;
using ApexHUD.Core.Telemetry.Simulation;
using ApexHUD.Windows;

namespace ApexHUD.Core.Diagnostics;

/// <summary>
/// Visual-test mode: renders every overlay from the deterministic race simulator, passed through the
/// production <see cref="SnapshotBuilder"/>, at fixed points of several scenarios. Unlike the README
/// showcase this uses no hand-made snapshots, so the images show what the real pipeline produces.
/// Triggered via: ApexHUD.exe --capture-scenarios "path\to\dir"
/// </summary>
public static class ScenarioScreenshots
{
    private sealed record Shot(string Name, string Scenario, double Seconds, Func<TelemetrySnapshot, bool>? Until = null);

    public static void CaptureAll(string outputDir)
    {
        Directory.CreateDirectory(outputDir);
        Log.FilePath = null;

        var shots = new[]
        {
            new Shot("multiclass-race", "multiclass", 600),
            new Shot("multiclass-start", "multiclass", 8),
            new Shot("lapped-traffic", "lapped", 900),
            new Shot("pit-stop", "pit-refuel", 900, s => s.State == ConnectionState.InPits && s.Fuel.FuelLevelLiters > 40),
            new Shot("spectator", "spectator", 300),
            new Shot("yellow-flag", "yellow", 150),
            new Shot("finish", "finish", 3000, s => s.Session.IsSessionFinished),
            new Shot("endurance-early", "endurance", 200),
            new Shot("endurance-hour", "endurance", 3600),
        };

        foreach (var shot in shots)
        {
            var snap = RunScenario(shot);
            Render(snap, Path.Combine(outputDir, shot.Name));
        }

        // No-data states: never connected, and a disconnected live source
        Render(new TelemetrySnapshot { IsConnected = false, State = ConnectionState.Disconnected, Source = DataSourceKind.Live },
            Path.Combine(outputDir, "disconnected"));
        Render(new TelemetrySnapshot { IsConnected = false, State = ConnectionState.Reconnecting, Source = DataSourceKind.Live },
            Path.Combine(outputDir, "reconnecting"));
    }

    private static TelemetrySnapshot RunScenario(Shot shot)
    {
        var def = ScenarioLibrary.Create(shot.Scenario);
        var sim = def.Create();
        var builder = new SnapshotBuilder();
        var opt = new BuildOptions { HeavyIntervalFrames = 1, RelativeCarsEachSide = 4, StandingsMaxRows = 12 };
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
            if (shot.Until != null && shot.Until(s)) break;
        }
        if (last == null) throw new InvalidOperationException("scenario produced no frames: " + shot.Scenario);
        last.IsDemo = true;
        last.Source = DataSourceKind.Simulation;
        last.SourceLabel = "SIM " + def.Title;
        return last;
    }

    private static void Render(TelemetrySnapshot snap, string prefix)
    {
        var settings = new AppSettings
        {
            DemoMode = true, Locked = true, UiSkin = "IRacingNative", BackgroundOpacity = 0.9,
            UiFontFamily = AppSettings.DefaultUiFont, MonoFontFamily = AppSettings.DefaultMonoFont,
            StandingsMaxRows = 12, ShowStandingsHeader = true, ShowRelativeHeader = true, RadarAutoHideWhenClear = false
        };

        var windows = new (string Key, OverlayWindowBase Win)[]
        {
            ("relative", new RelativeWindow(settings)),
            ("standings", new StandingsWindow(settings)),
            ("fuel", new FuelWindow(settings)),
            ("inputs", new InputsWindow(settings)),
            ("radar", new RadarWindow(settings)),
        };

        var stage = new StackPanel { Orientation = Orientation.Horizontal, Background = FormatHelpers.GetFrozenBrush("#FF0F1218") };
        var hosts = new Border[windows.Length];
        for (int i = 0; i < windows.Length; i++)
        {
            var w = windows[i].Win;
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

    private static void UpdateWindow(OverlayWindowBase w, TelemetrySnapshot s)
    {
        switch (w)
        {
            case RelativeWindow r: r.UpdateData(s); break;
            case StandingsWindow st: st.UpdateData(s); break;
            case FuelWindow f: f.UpdateData(s); break;
            case InputsWindow i: i.UpdateData(s); break;
            case RadarWindow rd: rd.UpdateData(s); break;
        }
    }
}
