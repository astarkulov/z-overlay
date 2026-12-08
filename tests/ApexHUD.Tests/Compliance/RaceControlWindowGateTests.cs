using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Interop;
using ApexHUD.Core.Native;
using ApexHUD.Core.RaceControl;
using ApexHUD.Core.RaceControl.Extraction;
using ApexHUD.Core.Settings;
using ApexHUD.Core.Telemetry;
using ApexHUD.Tests.RaceControl.UI;
using ApexHUD.Windows.RaceControl;

namespace ApexHUD.Tests.Compliance;

/// <summary>What C-06 reads from a created window and its HWND (never shown).</summary>
internal sealed record WindowFacts(bool Topmost, bool ShowInTaskbar, bool AllowsTransparency, bool HasOwner, WindowStyle Style, int ExStyle);

/// <summary>
/// C-06 of 02 §7.1 (COMP-02M): the Race Control window is a normal window that does not take the focus from iRacing.
/// Three independent checks, each with its own negative examples in <see cref="RaceControlWindowGateTests"/>:
/// <list type="number">
/// <item>sources of <c>Windows/RaceControl/**</c> (*.cs without comments, *.xaml without &lt;!-- --&gt;): none of the
/// mechanisms of 02 §7.1 C-06 and 10 §7.1;</item>
/// <item>IL of every type in <c>ApexHUD.Windows.RaceControl*</c> and <c>ApexHUD.Core.RaceControl*</c> (the window factory
/// lives there): no call that makes a window topmost, transparent, owned, hidden from the taskbar, activated, the main
/// window, or that ends the application; no P/Invoke at all;</item>
/// <item>STA: the window as the App creates it (<see cref="RaceControlWindowFactory"/>), with an HWND but never shown —
/// properties and the extended style read back from the HWND.</item>
/// </list>
/// The live part of C-06 ("does not take the focus from a running iRacing") is not provable here: only the user checks it
/// live. A green gate is not proof of compliance (02 §7.3).
/// </summary>
internal static class RaceControlWindowGate
{
    public const string WindowFolder = "Windows/RaceControl/";

    // winuser.h, extended window styles
    public const int WS_EX_TOPMOST = 0x00000008;
    public const int WS_EX_TRANSPARENT = 0x00000020;
    public const int WS_EX_TOOLWINDOW = 0x00000080;
    public const int WS_EX_LAYERED = 0x00080000;
    public const int WS_EX_NOACTIVATE = 0x08000000;

    private static Regex Rx(string pattern) =>
        new(pattern, RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>02 §7.1 C-06 first (document order), then the stricter COMP-02M additions.</summary>
    public static readonly IReadOnlyList<(string Name, Regex Pattern)> ForbiddenInWindowSources =
    [
        ("Topmost = true", Rx(@"\bTopmost\s*=\s*""?\s*true\b")),
        ("SetOverlayWindowStyle", Rx(@"\bSetOverlayWindowStyle\b")),
        ("WS_EX_TRANSPARENT", Rx(@"\bWS_EX_TRANSPARENT\b")),
        ("WS_EX_LAYERED", Rx(@"\bWS_EX_LAYERED\b")),
        ("WS_EX_NOACTIVATE", Rx(@"\bWS_EX_NOACTIVATE\b")),
        ("AllowsTransparency = true", Rx(@"\bAllowsTransparency\s*=\s*""?\s*true\b")),
        ("SetForegroundWindow", Rx(@"\bSetForegroundWindow\b")),
        // COMP-02M: other ways to be on top, out of the taskbar / Alt+Tab, or to take the focus
        ("ShowInTaskbar = false", Rx(@"\bShowInTaskbar\s*=\s*""?\s*false\b")),
        ("ToolWindow", Rx(@"\b(?:WS_EX_)?TOOLWINDOW\b")),
        ("WS_EX_TOPMOST / HWND_TOPMOST", Rx(@"\b(?:WS_EX|HWND)_TOPMOST\b")),
        ("focus-stealing API", Rx(@"\b(?:BringWindowToTop|SwitchToThisWindow|SetActiveWindow|AttachThreadInput|AllowSetForegroundWindow|LockSetForegroundWindow)\b")),
        ("Activate()", Rx(@"\bActivate\s*\(")),
        ("Owner =", Rx(@"\bOwner\s*=(?!=)")),
        ("MainWindow =", Rx(@"\bMainWindow\s*=(?!=)")),
        ("Shutdown(", Rx(@"\bShutdown\s*\(")),
        ("SetWindowLong / SetWindowPos", Rx(@"\bSetWindow(?:Long(?:Ptr)?[AW]?|Pos)\b")),
        ("native import", Rx(@"\b(?:DllImport|LibraryImport)\b")),
    ];

    /// <summary>The text the static check sees: C# without comments (strings kept), XAML without &lt;!-- --&gt;.</summary>
    public static string Masked(string relativePath, string text)
    {
        if (relativePath.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            return SourceFile.FromText(relativePath, text).Code;
        return Regex.Replace(text, "<!--.*?-->", m => Regex.Replace(m.Value, @"[^\r\n]", " "), RegexOptions.Singleline);
    }

    public static IEnumerable<Finding> CheckWindowSource(string relativePath, string text)
    {
        string masked = Masked(relativePath, text);
        foreach ((string name, Regex pattern) in ForbiddenInWindowSources)
            foreach (Match m in pattern.Matches(masked))
            {
                int line = 1 + masked.AsSpan(0, m.Index).Count('\n');
                yield return new Finding("C-06", relativePath + ":" + line, name + ": " + m.Value);
            }
    }

    /// <summary>Every *.cs and *.xaml under <see cref="WindowFolder"/> (relative paths, '/'), bin/ and obj/ skipped.</summary>
    public static IReadOnlyList<(string RelativePath, string Text)> WindowSources()
    {
        string root = SourceScanner.RepoRoot;
        string dir = Path.Combine(root, WindowFolder.TrimEnd('/').Replace('/', Path.DirectorySeparatorChar));
        if (!Directory.Exists(dir)) throw new DirectoryNotFoundException("C-06: Race Control window sources not found: " + dir);
        return Directory.EnumerateFiles(dir, "*.*", SearchOption.AllDirectories)
            .Where(f => f.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".xaml", StringComparison.OrdinalIgnoreCase))
            .Select(f => Path.GetRelativePath(root, f).Replace('\\', '/'))
            .Where(p => !SourceScanner.IsExcluded(p))
            .OrderBy(p => p, StringComparer.Ordinal)
            .Select(p => (p, File.ReadAllText(Path.Combine(root, p))))
            .ToList();
    }

    // ---------------------------------------------------------------- IL

    public static readonly IReadOnlyList<string> RaceControlNamespaces = ["ApexHUD.Windows.RaceControl", "ApexHUD.Core.RaceControl"];

    public static bool InRaceControl(Type t)
    {
        string ns = t.Namespace ?? "";
        return RaceControlNamespaces.Any(r => ns == r || ns.StartsWith(r + ".", StringComparison.Ordinal));
    }

    /// <summary>Callee members that make a window topmost, transparent, owned, hidden from the taskbar, activated, the
    /// main window, or end the application (declaring type, member name).</summary>
    public static readonly IReadOnlyList<(Type Type, string Member)> ForbiddenWindowCalls =
    [
        (typeof(Window), "set_Topmost"),
        (typeof(Window), "set_AllowsTransparency"),
        (typeof(Window), "set_Owner"),
        (typeof(Window), "set_ShowInTaskbar"),
        (typeof(Window), "Activate"),
        (typeof(Application), "set_MainWindow"),
        (typeof(Application), "Shutdown"),
        (typeof(Application), "set_ShutdownMode"),
        (typeof(Win32), nameof(Win32.SetOverlayWindowStyle)),
    ];

    public static IEnumerable<Finding> CheckWindowCalls(IEnumerable<IlUse> uses)
    {
        foreach (IlUse u in uses)
        {
            MethodBase c = u.Callee;
            if (IlScanner.IsPInvoke(c))
                yield return new Finding("C-06", u.Caller, "P/Invoke from Race Control code: " + IlScanner.EntryPoint(c));
            else if (ForbiddenWindowCalls.Any(f => f.Type == c.DeclaringType && f.Member == c.Name))
                yield return new Finding("C-06", u.Caller, "calls " + c.DeclaringType!.Name + "." + c.Name);
        }
    }

    // ---------------------------------------------------------------- STA

    /// <summary>Reads the facts of a window with an HWND (UI thread). The extended style comes from the HWND itself.</summary>
    public static WindowFacts Read(Window w, IntPtr hwnd) =>
        new(w.Topmost, w.ShowInTaskbar, w.AllowsTransparency, w.Owner != null, w.WindowStyle, Win32.GetWindowLong(hwnd, Win32.GWL_EXSTYLE));

    public static IEnumerable<Finding> CheckWindow(string where, WindowFacts f)
    {
        if (f.Topmost) yield return new Finding("C-06", where, "Topmost");
        if (!f.ShowInTaskbar) yield return new Finding("C-06", where, "ShowInTaskbar false");
        if (f.AllowsTransparency) yield return new Finding("C-06", where, "AllowsTransparency");
        if (f.HasOwner) yield return new Finding("C-06", where, "has an owner");
        if (f.Style == WindowStyle.ToolWindow) yield return new Finding("C-06", where, "WindowStyle.ToolWindow");
        foreach ((int bit, string name) in new[]
                 {
                     (WS_EX_TRANSPARENT, "WS_EX_TRANSPARENT"), (WS_EX_LAYERED, "WS_EX_LAYERED"), (WS_EX_NOACTIVATE, "WS_EX_NOACTIVATE"),
                     (WS_EX_TOPMOST, "WS_EX_TOPMOST"), (WS_EX_TOOLWINDOW, "WS_EX_TOOLWINDOW"),
                 })
            if ((f.ExStyle & bit) != 0) yield return new Finding("C-06", where, name + " in the extended style 0x" + f.ExStyle.ToString("X8"));
    }
}

/// <summary>
/// T-COMP-06 — 02 §7.1 C-06 (COMP-02M, AC-M-18): the Race Control window is a normal window (not topmost, in the taskbar,
/// not click-through, not non-activating) and nothing in its code takes the focus. Every test first feeds its check seeded
/// violations and requires them caught, then runs it on the real code. Statically and on STA only: whether the window
/// takes the focus from a running iRacing is checked by the user live (NOT RUN here). The window is never shown.
/// </summary>
[Trait("Category", "Compliance")]
public sealed class RaceControlWindowGateTests
{
    private static readonly Assembly AppAssembly = typeof(ApexHUD.App).Assembly;

    private static void AssertNone(IEnumerable<Finding> findings)
    {
        var list = findings.ToList();
        if (list.Count > 0)
            Assert.Fail("Compliance gate C-06 (02 §7.1) found " + list.Count + ":" + Environment.NewLine + string.Join(Environment.NewLine, list));
    }

    private static void AssertCaught(IEnumerable<Finding> findings, string what)
    {
        var list = findings.ToList();
        if (!list.Any(f => f.Check == "C-06" && f.What.Contains(what, StringComparison.Ordinal)))
            Assert.Fail($"Negative example not caught: expected C-06 \"{what}\", got:" + Environment.NewLine + string.Join(Environment.NewLine, list));
    }

    // ------------------------------------------------------------------ static

    public static TheoryData<string, string, string> ForbiddenSourceSamples => new()
    {
        { "Topmost = true", "Windows/RaceControl/S.xaml", "<Window x:Class=\"S\" Topmost=\"True\"/>" },
        { "Topmost = true", "Windows/RaceControl/S.cs", "class S : Window { void M() { Topmost = true; } }" },
        { "SetOverlayWindowStyle", "Windows/RaceControl/S.cs", "class S { void M(IntPtr h) { Win32.SetOverlayWindowStyle(h, clickThrough: true); } }" },
        { "WS_EX_TRANSPARENT", "Windows/RaceControl/S.cs", "class S { const int WS_EX_TRANSPARENT = 0x20; }" },
        { "WS_EX_LAYERED", "Windows/RaceControl/S.cs", "class S { int M(int ex) => ex | WS_EX_LAYERED; }" },
        { "WS_EX_NOACTIVATE", "Windows/RaceControl/S.cs", "class S { const int WS_EX_NOACTIVATE = 0x08000000; }" },
        { "AllowsTransparency = true", "Windows/RaceControl/S.xaml", "<Window x:Class=\"S\" WindowStyle=\"None\" AllowsTransparency=\"True\"/>" },
        { "SetForegroundWindow", "Windows/RaceControl/S.cs", "class S { void M(IntPtr h) { SetForegroundWindow(h); } }" },
        { "ShowInTaskbar = false", "Windows/RaceControl/S.xaml", "<Window x:Class=\"S\" ShowInTaskbar=\"False\"/>" },
        { "ToolWindow", "Windows/RaceControl/S.cs", "class S : Window { void M() { WindowStyle = WindowStyle.ToolWindow; } }" },
        { "WS_EX_TOPMOST / HWND_TOPMOST", "Windows/RaceControl/S.cs", "class S { static readonly IntPtr HWND_TOPMOST = new(-1); }" },
        { "focus-stealing API", "Windows/RaceControl/S.cs", "class S { void M(IntPtr h) { BringWindowToTop(h); } }" },
        { "Activate()", "Windows/RaceControl/S.cs", "class S : Window { void M() { Activate(); } }" },
        { "Owner =", "Windows/RaceControl/S.cs", "class S : Window { void M(Window hub) { Owner = hub; } }" },
        { "MainWindow =", "Windows/RaceControl/S.cs", "class S : Window { void M() { Application.Current.MainWindow = this; } }" },
        { "Shutdown(", "Windows/RaceControl/S.cs", "class S : Window { void M() { Application.Current.Shutdown(); } }" },
        { "SetWindowLong / SetWindowPos", "Windows/RaceControl/S.cs", "class S { void M(IntPtr h) { Win32.SetWindowPos(h, IntPtr.Zero, 0, 0, 0, 0, 0); } }" },
        { "native import", "Windows/RaceControl/S.cs", "class S { [DllImport(\"user32.dll\")] static extern bool SetActiveWindowX(IntPtr h); }" },
    };

    [Theory]
    [MemberData(nameof(ForbiddenSourceSamples))]
    public void C06_each_forbidden_window_mechanism_is_caught_in_source(string name, string path, string text) =>
        AssertCaught(RaceControlWindowGate.CheckWindowSource(path, text), name);

    [Fact]
    public void C06_every_forbidden_source_pattern_has_a_negative_example()
    {
        var sampled = ForbiddenSourceSamples.Select(row => (string)row[0]).Distinct().Order(StringComparer.Ordinal);
        Assert.Equal(RaceControlWindowGate.ForbiddenInWindowSources.Select(p => p.Name).Order(StringComparer.Ordinal), sampled);
    }

    [Fact]
    public void C06_window_sources_contain_no_forbidden_window_mechanism()
    {
        // Comments are not mechanisms; the normal values of a normal window are not findings
        AssertNone(RaceControlWindowGate.CheckWindowSource("Windows/RaceControl/S.xaml",
            "<Window x:Class=\"S\" Topmost=\"False\" ShowInTaskbar=\"True\" WindowStyle=\"SingleBorderWindow\">\n<!-- never Topmost=\"True\", never AllowsTransparency=\"True\" -->\n</Window>"));
        AssertNone(RaceControlWindowGate.CheckWindowSource("Windows/RaceControl/S.cs",
            "class S : Window\n{\n    // not Topmost = true, no SetForegroundWindow, no Activate()\n    void M() { Topmost = false; ShowActivated = false; OnActivated(null); }\n}"));
        // ... but a mechanism after a comment on the same line of XAML is still seen
        AssertCaught(RaceControlWindowGate.CheckWindowSource("Windows/RaceControl/S.xaml",
            "<!-- normal window --><Window x:Class=\"S\" Topmost=\"True\"/>"), "Topmost = true");

        // Not vacuous: the window, its code-behind and the launcher are scanned, and the XAML states the normal style
        var sources = RaceControlWindowGate.WindowSources();
        var paths = sources.Select(s => s.RelativePath).ToList();
        foreach (string known in new[] { "Windows/RaceControl/RaceControlWindow.xaml", "Windows/RaceControl/RaceControlWindow.xaml.cs",
                     "Windows/RaceControl/RaceControlWindowLauncher.cs", "Windows/RaceControl/WindowPlacement.cs" })
            Assert.Contains(known, paths);
        Assert.True(sources.Count >= 20, "Race Control window sources: " + sources.Count);
        string xaml = RaceControlWindowGate.Masked("x.xaml", sources.Single(s => s.RelativePath == "Windows/RaceControl/RaceControlWindow.xaml").Text);
        Assert.Matches(@"\bTopmost=""False""", xaml);
        Assert.Matches(@"\bShowInTaskbar=""True""", xaml);
        Assert.Matches(@"\bWindowStyle=""SingleBorderWindow""", xaml);

        AssertNone(sources.SelectMany(s => RaceControlWindowGate.CheckWindowSource(s.RelativePath, s.Text)));
    }

    // ------------------------------------------------------------------ IL

    [Fact]
    public void C06_race_control_code_makes_no_window_topmost_owned_activated_or_click_through()
    {
        var problems = new List<string>();
        var samples = IlScanner.Uses(IlScanner.WithNested(typeof(IlViolationSamples)), problems);
        Assert.Empty(problems);
        var caught = RaceControlWindowGate.CheckWindowCalls(samples).ToList();
        AssertCaught(caught, "calls Window.set_Topmost");
        AssertCaught(caught, "calls Window.set_AllowsTransparency");
        AssertCaught(caught, "calls Window.set_Owner");
        AssertCaught(caught, "calls Window.set_ShowInTaskbar");
        AssertCaught(caught, "calls Window.Activate");
        AssertCaught(caught, "calls Application.set_MainWindow");
        AssertCaught(caught, "calls Application.Shutdown");
        AssertCaught(caught, "calls Win32.SetOverlayWindowStyle");
        AssertCaught(caught, "P/Invoke from Race Control code: IsWindowVisible");
        // A call inside a lambda is attributed to the method that wrote it
        Assert.Contains(caught, f => f.Where == typeof(IlViolationSamples).FullName + ".ActivatesLater");

        // The real Race Control code: the window, its views and the factory that the App calls
        var types = AppAssembly.GetTypes().Where(RaceControlWindowGate.InRaceControl).ToList();
        Assert.Contains(typeof(RaceControlWindow), types);
        Assert.Contains(typeof(RaceControlWindowFactory), types);
        Assert.Contains(typeof(RaceControlWindowLauncher), types);
        var uses = IlScanner.Uses(types, problems);
        if (problems.Count > 0) Assert.Fail("IL scan incomplete:" + Environment.NewLine + string.Join(Environment.NewLine, problems));
        // Not vacuous: the window's own calls are seen (it sets ShowActivated and WindowStyle itself)
        Assert.Contains(uses, u => u.CallerType == typeof(RaceControlWindow).FullName && u.Callee.DeclaringType == typeof(Window) && u.Callee.Name == "set_ShowActivated");
        Assert.Contains(uses, u => u.CallerType == typeof(RaceControlWindowFactory).FullName && u.Callee is ConstructorInfo { DeclaringType: var t } && t == typeof(RaceControlWindow));
        AssertNone(RaceControlWindowGate.CheckWindowCalls(uses));
    }

    // ------------------------------------------------------------------ STA

    private static WindowFacts Normal => new(false, true, false, false, WindowStyle.SingleBorderWindow, 0x00040100);

    [Fact]
    public void C06_window_facts_check_catches_each_violation()
    {
        // Literal facts (winuser.h values), so the check itself is pinned without a window
        AssertNone(RaceControlWindowGate.CheckWindow("normal", Normal));
        AssertNone(RaceControlWindowGate.CheckWindow("full screen", Normal with { Style = WindowStyle.None }));
        AssertCaught(RaceControlWindowGate.CheckWindow("s", Normal with { Topmost = true }), "Topmost");
        AssertCaught(RaceControlWindowGate.CheckWindow("s", Normal with { ShowInTaskbar = false }), "ShowInTaskbar false");
        AssertCaught(RaceControlWindowGate.CheckWindow("s", Normal with { AllowsTransparency = true }), "AllowsTransparency");
        AssertCaught(RaceControlWindowGate.CheckWindow("s", Normal with { HasOwner = true }), "has an owner");
        AssertCaught(RaceControlWindowGate.CheckWindow("s", Normal with { Style = WindowStyle.ToolWindow }), "WindowStyle.ToolWindow");
        AssertCaught(RaceControlWindowGate.CheckWindow("s", Normal with { ExStyle = Normal.ExStyle | 0x00000020 }), "WS_EX_TRANSPARENT");
        AssertCaught(RaceControlWindowGate.CheckWindow("s", Normal with { ExStyle = Normal.ExStyle | 0x00080000 }), "WS_EX_LAYERED");
        AssertCaught(RaceControlWindowGate.CheckWindow("s", Normal with { ExStyle = Normal.ExStyle | 0x08000000 }), "WS_EX_NOACTIVATE");
        AssertCaught(RaceControlWindowGate.CheckWindow("s", Normal with { ExStyle = Normal.ExStyle | 0x00000008 }), "WS_EX_TOPMOST");
        AssertCaught(RaceControlWindowGate.CheckWindow("s", Normal with { ExStyle = Normal.ExStyle | 0x00000080 }), "WS_EX_TOOLWINDOW");
    }

    [Fact]
    public void C06_reading_a_real_overlay_like_window_finds_its_styles() => Sta.Run(() =>
    {
        // Not vacuous: an overlay-like WPF window (topmost, transparent, not in the taskbar) read back through its HWND
        var w = new Window { Topmost = true, WindowStyle = WindowStyle.None, AllowsTransparency = true, ShowInTaskbar = false };
        var hwnd = new WindowInteropHelper(w).EnsureHandle();
        try
        {
            var found = RaceControlWindowGate.CheckWindow("overlay-like", RaceControlWindowGate.Read(w, hwnd)).ToList();
            AssertCaught(found, "Topmost");
            AssertCaught(found, "AllowsTransparency");
            AssertCaught(found, "ShowInTaskbar false");
            AssertCaught(found, "WS_EX_LAYERED"); // AllowsTransparency makes a layered HWND: the reader sees the real style
            Assert.False(Win32.IsWindowVisible(hwnd));
        }
        finally { w.Close(); }
    });

    /// <summary>
    /// The window exactly as the App makes it (<see cref="RaceControlWindowFactory.Create"/> with a host that never
    /// collects: the telemetry is not started, the window is not reported open), with a fake monitor (DL-024 layer 2).
    /// </summary>
    [Fact]
    public void C06_the_real_window_is_normal_in_every_state_it_is_prepared_in()
    {
        string dir = Path.Combine(Path.GetTempPath(), "ApexHUD.Tests", "comp02m-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var telemetry = new TelemetryService(new TelemetryConfig { Source = SourceChoice.Scenario, ScenarioId = "SC-21" },
            new TelemetryServiceOptions { DisableTrackMap = true, RefuelRates = new RefuelRateStore(dir) });
        var host = new RaceControlHost(telemetry, new RaceEventChannel(), new RaceControlHostOptions { ManualTicks = true });
        try
        {
            Sta.Run(() =>
            {
                var monitor = new MonitorInfo("TEST-1", new Rect(0, 0, 1920, 1080), new Rect(0, 0, 1920, 1040), true, 1920, 1080);
                var window = RaceControlWindowFactory.Create(host, new RaceControlSettings(), trackMaps: null, monitors: _ => [monitor]);
                var hwnd = new WindowInteropHelper(window).EnsureHandle();
                try
                {
                    Assert.NotEqual(IntPtr.Zero, hwnd);
                    void Check(string state)
                    {
                        AssertNone(RaceControlWindowGate.CheckWindow(state, RaceControlWindowGate.Read(window, hwnd)));
                        Assert.False(window.Topmost, state);
                        Assert.True(window.ShowInTaskbar, state);
                        Assert.False(Win32.IsWindowVisible(hwnd), state + ": the gate never shows the window");
                    }

                    Check("created");

                    // 10 §7.1: from the hotkey, the tray and a race start the window is shown without activation
                    foreach (var reason in new[] { RaceControlOpenReason.Hotkey, RaceControlOpenReason.Tray, RaceControlOpenReason.RaceStart })
                        Assert.False(RaceControlWindowLauncher.ShouldActivate(reason), reason.ToString());
                    var plan = window.PrepareShow(activate: false);
                    Assert.False(plan.ShowActivated);
                    Assert.False(window.ShowActivated);
                    Check("prepared without activation");

                    window.EnterFullscreen(null); // borderless on the monitor bounds, still not on top
                    Assert.Equal(WindowStyle.None, window.WindowStyle);
                    Check("full screen");

                    window.ExitFullscreen();
                    Assert.Equal(WindowStyle.SingleBorderWindow, window.WindowStyle);
                    Check("after full screen");
                }
                finally { window.Close(); }
            });
        }
        finally
        {
            telemetry.Dispose();
            host.Dispose();
            try { Directory.Delete(dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// Never called. Compiled only so the IL check has known violations to find (a lambda proves attribution to the
    /// method that wrote the call).
    /// </summary>
    private static class IlViolationSamples
    {
        public static void MakesTopmost(Window w) => w.Topmost = true;
        public static void MakesTransparent(Window w) => w.AllowsTransparency = true;
        public static void Owns(Window w, Window hub) => w.Owner = hub;
        public static void HidesFromTaskbar(Window w) => w.ShowInTaskbar = false;
        public static bool Activates(Window w) => w.Activate();
        public static Func<bool> ActivatesLater(Window w) => () => w.Activate();
        public static void BecomesMain(Window w) => Application.Current.MainWindow = w;
        public static void EndsTheApp() => Application.Current.Shutdown();
        public static void MakesClickThrough(IntPtr h) => Win32.SetOverlayWindowStyle(h, clickThrough: true);
        public static bool CallsNative(IntPtr h) => Win32.IsWindowVisible(h);
    }
}
