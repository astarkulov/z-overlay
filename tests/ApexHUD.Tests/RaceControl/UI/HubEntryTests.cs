using System.IO;
using System.Xml.Linq;
using ApexHUD.Core.RaceControl;
using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.RaceControl.Extraction;
using ApexHUD.Core.Telemetry;
using ApexHUD.Windows;
using ApexHUD.Windows.RaceControl;

namespace ApexHUD.Tests.RaceControl.UI;

/// <summary>
/// UI-05 — the Hub entry to Race Control (05 §10, 10 §7.1, 04 §10) and the iRacing rules text on the About page (02 §8,
/// COMP-03). No window is created or shown (DL-024): the button's open path goes through the real
/// <see cref="RaceControlWindowLauncher"/> with a fake window, the history line is a pure function checked with literals
/// and against a real <see cref="RaceControlHost"/> (no telemetry started), and the layout is checked in the XAML itself.
/// The comparison of the other Hub pages with the phase 2 screenshots belongs to the harness run (Q-04), not to these tests.
/// </summary>
[Collection("RaceControlHost")]
public class HubEntryTests
{
    public HubEntryTests() => ApexHUD.Core.Diagnostics.Log.FilePath = null;

    // ------------------------------------------------------------------ button: the same window as the tray and the hotkey

    private sealed class FakeWindow : IRaceControlWindowHost
    {
        public readonly List<bool> Shows = new();
        public int Restores;
        public bool IsMinimized { get; set; }
        public void ShowWindow(bool activate) => Shows.Add(activate);
        public void RestoreIfMinimized() { Restores++; IsMinimized = false; }
        public event EventHandler? Closed;
        public void Close() => Closed?.Invoke(this, EventArgs.Empty);
    }

    [Fact]
    public void Without_an_open_path_the_button_does_nothing()
    {
        Assert.False(HubWindow.RequestRaceControl(null));
    }

    [Fact]
    public void The_button_asks_for_the_window_as_the_Hub_button()
    {
        var reasons = new List<RaceControlOpenReason>();
        Assert.True(HubWindow.RequestRaceControl(reasons.Add));
        Assert.Equal([RaceControlOpenReason.HubButton], reasons);
    }

    [Fact]
    public void The_button_opens_the_window_once_and_activates_it()
    {
        var created = new List<FakeWindow>();
        var launcher = new RaceControlWindowLauncher(() => { var w = new FakeWindow(); created.Add(w); return w; });
        Action<RaceControlOpenReason> open = r => launcher.Open(r);

        HubWindow.RequestRaceControl(open);
        HubWindow.RequestRaceControl(open);

        var window = Assert.Single(created);                // one window (10 §7.1)
        Assert.Equal([true], window.Shows);                  // shown once, activated: ApexHUD itself is in front
        Assert.Same(window, launcher.Current);
    }

    [Fact]
    public void The_button_shows_the_window_the_tray_or_the_hotkey_opened_and_restores_it()
    {
        var created = new List<FakeWindow>();
        var launcher = new RaceControlWindowLauncher(() => { var w = new FakeWindow(); created.Add(w); return w; });
        launcher.Open(RaceControlOpenReason.Hotkey);
        var window = Assert.Single(created);
        Assert.Equal([false], window.Shows);                 // the hotkey never activates

        window.IsMinimized = true;
        launcher.Open(RaceControlOpenReason.Tray);
        Assert.Equal(0, window.Restores);                    // the tray leaves a minimized window minimized

        HubWindow.RequestRaceControl(r => launcher.Open(r));
        Assert.Single(created);                              // no second instance
        Assert.Equal(1, window.Restores);                    // only the Hub button restores it
        Assert.False(window.IsMinimized);
    }

    [Fact]
    public void After_the_window_is_closed_the_button_opens_a_new_one()
    {
        var created = new List<FakeWindow>();
        var launcher = new RaceControlWindowLauncher(() => { var w = new FakeWindow(); created.Add(w); return w; });
        HubWindow.RequestRaceControl(r => launcher.Open(r));
        created[0].Close();
        HubWindow.RequestRaceControl(r => launcher.Open(r));
        Assert.Equal(2, created.Count);
        Assert.Equal([true], created[1].Shows);
    }

    // ------------------------------------------------------------------ the history line (literals, 04 §10)

    [Theory]
    [InlineData(false, false, false, HistoryRecordingMode.Off, null, "Race Control недоступен")]
    [InlineData(false, true, true, HistoryRecordingMode.LiveRaces, RecordingState.Recording, "Race Control недоступен")]
    [InlineData(true, false, false, HistoryRecordingMode.Off, null, "Сбор истории: выкл\nЗапись на диск: выкл")]
    [InlineData(true, false, false, HistoryRecordingMode.LiveRaces, null, "Сбор истории: выкл\nЗапись на диск: вкл")]
    [InlineData(true, false, false, HistoryRecordingMode.Off, RecordingState.Recording, "Сбор истории: выкл\nЗапись на диск: выкл")]
    [InlineData(true, true, true, HistoryRecordingMode.Off, RecordingState.Off, "Сбор истории: идёт\nЗапись на диск: выкл")]
    [InlineData(true, true, false, HistoryRecordingMode.Off, RecordingState.Off, "Сбор истории: идёт до конца гонки\nЗапись на диск: выкл")]
    [InlineData(true, true, false, HistoryRecordingMode.LiveRaces, RecordingState.Recording, "Сбор истории: идёт\nЗапись на диск: вкл")]
    [InlineData(true, true, true, HistoryRecordingMode.LiveRaces, RecordingState.MemoryOnly, "Сбор истории: идёт\nЗапись на диск: только в памяти")]
    [InlineData(true, true, true, HistoryRecordingMode.LiveRaces, null, "Сбор истории: идёт\nЗапись на диск: вкл")]
    [InlineData(true, true, true, HistoryRecordingMode.LiveRaces, RecordingState.Off, "Сбор истории: идёт\nЗапись на диск: выкл")]
    public void History_line(bool available, bool collecting, bool windowOpen, HistoryRecordingMode setting, RecordingState? live, string expected)
    {
        Assert.Equal(expected, HubWindow.RaceControlStatusLine(available, collecting, windowOpen, setting, live));
    }

    [Fact]
    public void History_line_follows_the_host()
    {
        string dir = Path.Combine(Path.GetTempPath(), "ApexHUD.Tests", "ui05-hub-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var channel = new RaceEventChannel();
        var telemetry = new TelemetryService(new TelemetryConfig { Source = SourceChoice.Scenario, ScenarioId = "none" },
            new TelemetryServiceOptions { RaceEvents = channel, DisableTrackMap = true, RefuelRates = new RefuelRateStore(dir) });
        var host = new RaceControlHost(telemetry, channel, new RaceControlHostOptions { ManualTicks = true });
        try
        {
            Assert.Equal("Race Control недоступен", HubWindow.RaceControlStatusLine(null, canOpen: true));
            Assert.Equal("Race Control недоступен", HubWindow.RaceControlStatusLine(host, canOpen: false));
            Assert.Equal("Сбор истории: выкл\nЗапись на диск: выкл", HubWindow.RaceControlStatusLine(host, canOpen: true));

            host.HistoryRecording = HistoryRecordingMode.LiveRaces;
            Assert.Equal("Сбор истории: выкл\nЗапись на диск: вкл", HubWindow.RaceControlStatusLine(host, canOpen: true));
            host.HistoryRecording = HistoryRecordingMode.Off;

            host.WindowOpened();                             // the first open starts collection (04 §10)
            Assert.True(host.IsCollecting);
            Assert.Equal("Сбор истории: идёт\nЗапись на диск: выкл", HubWindow.RaceControlStatusLine(host, canOpen: true));

            host.WindowClosed();                             // goes on to the end of the race
            Assert.True(host.IsCollecting);
            Assert.Equal("Сбор истории: идёт до конца гонки\nЗапись на диск: выкл", HubWindow.RaceControlStatusLine(host, canOpen: true));
        }
        finally
        {
            telemetry.Dispose();
            host.Dispose();
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    // ------------------------------------------------------------------ About: the COMP-03 text, unchanged

    [Fact]
    public void About_page_shows_ComplianceText_unchanged()
    {
        Assert.Same(ComplianceText.Ru.Paragraphs, HubWindow.AboutParagraphs);
        string all = string.Join(" ", HubWindow.AboutParagraphs);
        // 02 §8: passive reading, no approval, residual risk (literals from the document)
        Assert.Contains("только читает официальную shared memory iRacing SDK", all);
        Assert.Contains("ApexHUD не одобрен iRacing", all);
        Assert.Contains("снижает риск, но не устраняет его", all);
    }

    [Fact]
    public void About_page_takes_title_short_line_paragraphs_and_review_date_from_ComplianceText()
    {
        string code = ReadRepoFile("Windows/HubWindow.xaml.cs");
        Assert.Contains("AboutComplianceTitle.Text = ComplianceText.Ru.Title;", code);
        Assert.Contains("AboutComplianceShort.Text = ComplianceText.Ru.Short;", code);
        Assert.Contains("internal static IReadOnlyList<string> AboutParagraphs => ComplianceText.Ru.Paragraphs;", code);
        Assert.Contains("ComplianceText.RulesReviewedOn", code);
    }

    [Theory]
    [InlineData("Windows/HubWindow.xaml")]
    [InlineData("Windows/HubWindow.xaml.cs")]
    public void The_Hub_has_no_rules_wording_of_its_own(string file)
    {
        // One source for the wording (COMP-03): approval, ban and risk words appear only in ComplianceText
        string text = ReadRepoFile(file).ToLowerInvariant();
        foreach (string word in new[] { "одобр", "бан ", "бана", "забан", "approved", "endorse", "banned" })
            Assert.DoesNotContain(word, text);
    }

    // ------------------------------------------------------------------ layout (XAML)

    private static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";

    private static XDocument HubXaml() => XDocument.Parse(ReadRepoFile("Windows/HubWindow.xaml"));

    private static XElement Named(XDocument doc, string name) =>
        Assert.Single(doc.Descendants(), e => (string?)e.Attribute(X + "Name") == name);

    [Fact]
    public void The_button_and_the_history_line_are_in_the_sidebar_on_every_page()
    {
        var doc = HubXaml();
        var button = Named(doc, "RaceControlButton");
        Assert.Equal("Button", button.Name.LocalName);
        Assert.Equal("Race Control", (string?)button.Attribute("Content"));
        Assert.Equal("RaceControlButton_Click", (string?)button.Attribute("Click"));
        Assert.Equal("False", (string?)button.Attribute("IsEnabled")); // enabled only once the app gives the open path

        var line = Named(doc, "RaceControlStatusText");
        Assert.Equal("TextBlock", line.Name.LocalName);
        Assert.Equal("Wrap", (string?)line.Attribute("TextWrapping"));

        // Not inside a page: the sidebar is shown with every page
        foreach (var e in new[] { button, line })
            Assert.DoesNotContain(e.Ancestors(), a => ((string?)a.Attribute(X + "Name"))?.StartsWith("Page", StringComparison.Ordinal) == true);
        Assert.Same(button.Parent, line.Parent);
        Assert.Same(button.Parent, Named(doc, "LockButton").Parent);
    }

    [Fact]
    public void About_is_a_new_page_and_the_phase_2_pages_stay()
    {
        var doc = HubXaml();
        string[] phase2 = ["Overview", "Widgets", "Position", "Layouts", "Appearance", "HudPrefs", "Recordings", "Hotkeys", "Diagnostics"];
        foreach (string p in phase2)
        {
            Assert.Equal("ScrollViewer", Named(doc, "Page" + p).Name.LocalName);
            Assert.Equal("RadioButton", Named(doc, "Tab" + p).Name.LocalName);
        }

        var tab = Named(doc, "TabAbout");
        Assert.Equal("О программе", (string?)tab.Attribute("Content"));
        Assert.Equal("NavTab_Checked", (string?)tab.Attribute("Checked"));
        Assert.Same(Named(doc, "TabDiagnostics"), tab.ElementsBeforeSelf().Last()); // last in the list

        var page = Named(doc, "PageAbout");
        Assert.Equal("Collapsed", (string?)page.Attribute("Visibility"));
        foreach (string part in new[] { "AboutVersionText", "AboutComplianceTitle", "AboutComplianceShort", "AboutCompliancePanel", "AboutRulesReviewedText" })
            Assert.Contains(Named(doc, part).Ancestors(), a => ReferenceEquals(a, page));

        string code = ReadRepoFile("Windows/HubWindow.xaml.cs");
        Assert.Contains("(TabAbout, PageAbout, \"О программе\")", code);
    }

    [Fact]
    public void The_Hub_never_creates_a_Race_Control_window_itself()
    {
        // One window (10 §7.1): the Hub only asks the app's open path; the window is made by the launcher's factory
        foreach (string file in Directory.GetFiles(Path.Combine(RepoRoot(), "Windows"), "HubWindow*.cs"))
        {
            string code = File.ReadAllText(file);
            Assert.DoesNotContain("new RaceControlWindow", code);
            Assert.DoesNotContain("RaceControlWindowFactory", code);
            Assert.DoesNotContain("new RaceControlWindowLauncher", code);
            Assert.DoesNotContain("Topmost", code);
        }
    }

    // ------------------------------------------------------------------ helpers

    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "ApexHUD.sln")))
                return dir.FullName;
        throw new InvalidOperationException("ApexHUD.sln not found above " + AppContext.BaseDirectory);
    }

    private static string ReadRepoFile(string relative) =>
        File.ReadAllText(Path.Combine(RepoRoot(), relative.Replace('/', Path.DirectorySeparatorChar)));
}
