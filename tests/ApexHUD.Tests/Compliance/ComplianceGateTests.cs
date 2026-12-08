using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using ApexHUD.Core.Native;
using ApexHUD.Core.Telemetry.Sdk;
using ApexHUD.Core.Updates;

namespace ApexHUD.Tests.Compliance;

/// <summary>
/// Compliance gate C-01…C-05, C-07…C-10 (02 §7.1; C-06 is in <see cref="RaceControlWindowGateTests"/>, COMP-02M). Every test first
/// feeds its check a seeded violation and requires it to be caught (negative example), then runs it on the real code
/// and requires no finding. A green gate only means the known forbidden mechanisms are absent (02 §7.3): it is not
/// proof of compliance with iRacing's rules. Never weaken a check to make it pass; a new allowlist entry needs the
/// user's consent and the same change in 02 §4 (AGENTS.md §1).
/// </summary>
[Trait("Category", "Compliance")]
public sealed class ComplianceGateTests
{
    private static readonly Assembly AppAssembly = typeof(ApexHUD.App).Assembly;
    private static readonly Lazy<List<IlUse>> AppIl = new(() =>
    {
        var problems = new List<string>();
        var uses = IlScanner.Uses(AppAssembly.GetTypes(), problems);
        if (problems.Count > 0) throw new InvalidOperationException("IL scan incomplete:" + Environment.NewLine + string.Join(Environment.NewLine, problems));
        return uses;
    });

    private static List<IlUse> SampleIl()
    {
        var problems = new List<string>();
        var uses = IlScanner.Uses(IlScanner.WithNested(typeof(IlViolationSamples)), problems);
        Assert.Empty(problems);
        return uses;
    }

    private static readonly string SampleType = typeof(IlViolationSamples).FullName!;

    private static void AssertNone(IEnumerable<Finding> findings)
    {
        var list = findings.ToList();
        if (list.Count > 0)
            Assert.Fail("Compliance gate (02 §7.1) found " + list.Count + ":" + Environment.NewLine + string.Join(Environment.NewLine, list));
    }

    private static void AssertCaught(IEnumerable<Finding> findings, string check, string what)
    {
        var list = findings.ToList();
        if (!list.Any(f => f.Check == check && f.What.Contains(what, StringComparison.Ordinal)))
            Assert.Fail($"Negative example not caught: expected {check} \"{what}\", got:" + Environment.NewLine + string.Join(Environment.NewLine, list));
    }

    private static SourceFile Snippet(string code, string path = "Core/RaceControl/Sample.cs") =>
        SourceFile.FromText(path, "namespace Sample;\ninternal static class S\n{\n" + code + "\n}\n");

    // ------------------------------------------------------------------ scanner

    [Theory]
    [InlineData(".claude/worktrees/wf/Core/Native/Win32.cs", true)]
    [InlineData(@".claude\worktrees\wf\App.xaml.cs", true)]
    [InlineData("bin/Release/net10.0-windows/Generated.cs", true)]
    [InlineData("obj/Release/net10.0-windows/App.g.cs", true)]
    [InlineData("Core/obj/Debug/X.cs", true)]
    [InlineData("tools/ApexHUD.ReleaseTool/bin/Debug/X.cs", true)]
    [InlineData("tests/ApexHUD.Tests/Compliance/ComplianceGateTests.cs", true)]
    [InlineData("Core/Native/Win32.cs", false)]
    [InlineData("App.xaml.cs", false)]
    [InlineData("Core/binary/X.cs", false)]
    [InlineData("Core/RaceControl/tests/X.cs", false)]
    [InlineData("tools/ApexHUD.ReleaseTool/Program.cs", false)]
    public void Scanner_skips_claude_bin_obj_and_tests(string relativePath, bool excluded) =>
        Assert.Equal(excluded, SourceScanner.IsExcluded(relativePath));

    [Fact]
    public void Scanner_reads_the_app_sources_and_nothing_excluded()
    {
        var paths = SourceScanner.AppSources.Select(f => f.RelativePath).ToList();
        foreach (string known in new[] { "App.xaml.cs", "Core/Native/Win32.cs", "Core/Native/ForegroundWatcher.cs",
                     "Core/Telemetry/Sdk/SharedMemory.cs", "Core/Updates/UpdateService.cs", "Windows/OverlayWindowBase.cs" })
            Assert.Contains(known, paths, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain(paths, SourceScanner.IsExcluded);
        Assert.DoesNotContain(paths, p => Regex.IsMatch(p, @"(^|/)(\.claude|bin|obj)/|^tests/", RegexOptions.IgnoreCase));
    }

    [Fact]
    public void Mask_drops_comments_and_keeps_strings()
    {
        var f = SourceFile.FromText("X.cs", string.Join('\n',
            "// SendInput in a line comment",
            "/* BitBlt in a block comment */ int a = 1;",
            "#region PrintWindow isn't code",
            "string u = \"https://github.com/x\"; // after a URL",
            "string v = @\"C:\\iRacing\\\"\"quoted\"\"\";",
            "string w = $\"{(a > 0 ? \"}\" : \"x\")} OpenProcess\";",
            "string r = \"\"\"",
            "   raw \" SendMessage",
            "   \"\"\";",
            "char c = '\"'; int b = SendNotifyMessage(c);",
            "#endregion"));
        Assert.DoesNotContain("SendInput", f.Code);
        Assert.DoesNotContain("BitBlt", f.Code);
        Assert.DoesNotContain("PrintWindow", f.Code);
        Assert.DoesNotContain("after a URL", f.Code);
        Assert.Contains("https://github.com/x", f.Code);
        Assert.Contains("OpenProcess", f.Code);
        Assert.Contains("SendMessage", f.Code);
        Assert.Contains("SendNotifyMessage(c)", f.Code);
        Assert.Equal(f.Text.Length, f.Code.Length);
        Assert.Equal(f.Text.Length, f.Structure.Length);
        // Structure: string contents gone, code (including interpolation holes and the trailing call) kept
        Assert.DoesNotContain("OpenProcess", f.Structure);
        Assert.DoesNotContain("github", f.Structure);
        Assert.Contains("a > 0", f.Structure);
        Assert.Contains("SendNotifyMessage(c)", f.Structure);
    }

    // ------------------------------------------------------------------ C-01

    [Fact]
    public void C01_PInvoke_entry_points_equal_the_02_4_1_allowlist()
    {
        // The allowlist itself: 22 entries from 02 §4.1, each with purpose and class, no duplicates
        Assert.Equal(PInvokeAllowlist.DocumentedCount, PInvokeAllowlist.Entries.Count);
        Assert.All(PInvokeAllowlist.Entries, e => Assert.False(string.IsNullOrWhiteSpace(e.Purpose) || string.IsNullOrWhiteSpace(e.Class)));
        Assert.Equal(PInvokeAllowlist.Entries.Count, PInvokeAllowlist.Entries.Select(e => e.Key).Distinct().Count());
        Assert.Equal(new[] { "dwmapi", "kernel32", "shell32", "user32", "wintrust" },
            PInvokeAllowlist.Entries.Select(e => e.Dll).Distinct().Order(StringComparer.Ordinal));

        var actual = PInvokeAllowlist.Inventory(AppAssembly);

        // Negative: a new import, a removed import and a second declaration of an allowed import are all caught
        var added = actual.Append(new PInvokeImport("user32", "SendInput", "Sample.Native.SendInput")).ToList();
        AssertCaught(PInvokeAllowlist.Compare(added, PInvokeAllowlist.Entries), "C-01", "not in the allowlist");
        var removed = actual.Where(a => a.EntryPoint != "SetWindowPos").ToList();
        AssertCaught(PInvokeAllowlist.Compare(removed, PInvokeAllowlist.Entries), "C-01", "declared 0×");
        var duplicated = actual.Append(new PInvokeImport("USER32.DLL", "SetWindowPos", "Sample.Native.SetWindowPos")).ToList();
        AssertCaught(PInvokeAllowlist.Compare(duplicated, PInvokeAllowlist.Entries), "C-01", "declared 2×");

        AssertNone(PInvokeAllowlist.Compare(actual, PInvokeAllowlist.Entries));
    }

    // ------------------------------------------------------------------ C-02

    public static TheoryData<string, string> ForbiddenApiSamples => new()
    {
        { "WriteProcessMemory", "[DllImport(\"kernel32.dll\")] static extern bool WriteProcessMemory(IntPtr p, IntPtr a, byte[] b, int n, out int w);" },
        { "ReadProcessMemory", "static void M() { ReadProcessMemory(h, a, buf, n, out _); }" },
        { "VirtualAllocEx", "static void M() { var p = VirtualAllocEx(h, IntPtr.Zero, 4096, 0x3000, 0x40); }" },
        { "VirtualProtectEx", "static void M() { VirtualProtectEx(h, a, 4096, 0x40, out _); }" },
        { "CreateRemoteThread", "static void M() { CreateRemoteThread(h, IntPtr.Zero, 0, start, arg, 0, out _); }" },
        { "NtCreateThreadEx", "static void M() { NtCreateThreadEx(out var t, 0x1FFFFF, IntPtr.Zero, h, start, arg, false, 0, 0, 0, IntPtr.Zero); }" },
        { "QueueUserAPC", "static void M() { QueueUserAPC(fn, thread, IntPtr.Zero); }" },
        { "OpenProcess", "static void M() { IntPtr h = OpenProcess(0x0010, false, pid); }" },
        { "DebugActiveProcess", "static void M() { DebugActiveProcess(pid); }" },
        { "SetWindowsHookEx", "static void M() { SetWindowsHookEx(13, proc, IntPtr.Zero, 0); }" },
        { "WINEVENT_INCONTEXT", "private const uint WINEVENT_INCONTEXT = 0x0004;" },
        { "LoadLibrary", "static void M() { IntPtr m = LoadLibraryW(\"overlay.dll\"); }" },
        { "GetProcAddress", "static void M() { IntPtr f = GetProcAddress(m, \"Present\"); }" },
        { "NativeLibrary.", "static void M() { IntPtr m = NativeLibrary.Load(\"d3d11.dll\"); }" },
        { "GetDelegateForFunctionPointer", "static void M() { var d = Marshal.GetDelegateForFunctionPointer<Action>(f); }" },
        { "delegate* unmanaged", "static unsafe void M(IntPtr f) { var p = (delegate* unmanaged<int, void>)f; }" },
        { "IRSDK_BROADCASTMSG", "private const string Msg = \"IRSDK_BROADCASTMSG\";" },
        { "RegisterWindowMessage", "static void M() { uint id = RegisterWindowMessage(Msg); }" },
        { "HWND_BROADCAST", "private static readonly IntPtr HWND_BROADCAST = new(0xFFFF);" },
        { "BroadcastSystemMessage", "static void M() { BroadcastSystemMessage(0, ref r, id, w, l); }" },
        { "PostMessage", "static void M() { PostMessageW(hwnd, id, w, l); }" },
        { "SendMessage", "static void M() { SendMessageTimeout(hwnd, id, w, l, 0, 100, out _); }" },
        { "SendNotifyMessage", "static void M() { SendNotifyMessage(hwnd, id, w, l); }" },
        { "SendInput", "static void M() { SendInput(1, inputs, size); }" },
        { "keybd_event", "static void M() { keybd_event(0x41, 0, 0, UIntPtr.Zero); }" },
        { "mouse_event", "static void M() { mouse_event(0x0002, 0, 0, 0, UIntPtr.Zero); }" },
        { "CopyFromScreen", "static void M(System.Drawing.Graphics g) { g.CopyFromScreen(0, 0, 0, 0, size); }" },
        { "BitBlt", "static void M() { BitBlt(dst, 0, 0, w, h, src, 0, 0, 0x00CC0020); }" },
        { "PrintWindow", "static void M() { PrintWindow(hwnd, hdc, 2); }" },
        { "Windows.Graphics.Capture", "static object M() => typeof(Windows.Graphics.Capture.GraphicsCaptureItem);" },
        { "IDXGIOutputDuplication", "static void M(IDXGIOutputDuplication dup) { }" },
    };

    [Theory]
    [MemberData(nameof(ForbiddenApiSamples))]
    public void C02_each_forbidden_api_is_caught(string name, string code) =>
        AssertCaught(ForbiddenApis.CheckForbiddenApis(Snippet(code)), "C-02", "forbidden API " + name);

    [Fact]
    public void C02_every_forbidden_api_has_a_negative_example()
    {
        var sampled = ForbiddenApiSamples.Select(row => (string)row[0]).Order(StringComparer.Ordinal);
        Assert.Equal(ForbiddenApis.C02.Select(a => a.Name).Order(StringComparer.Ordinal), sampled);
    }

    [Fact]
    public void C02_no_forbidden_api_in_the_sources()
    {
        // Negative: an input-injection import in Race Control code
        AssertCaught(ForbiddenApis.CheckForbiddenApis(Snippet("[DllImport(\"user32.dll\")] static extern uint SendInput(uint n, IntPtr inputs, int size);")),
            "C-02", "forbidden API SendInput");

        AssertNone(SourceScanner.AppSources.SelectMany(ForbiddenApis.CheckForbiddenApis));
    }

    [Fact]
    public void C02_hook_in_a_name_is_not_a_ban()
    {
        // Exact names: the WinEvent API and words containing "hook" pass, SetWindowsHookEx does not (02 §4.2)
        AssertNone(ForbiddenApis.CheckForbiddenApis(Snippet(
            "static void M() { var h = Win32.SetWinEventHook(3, 3, IntPtr.Zero, cb, 0, 0, 0); Win32.UnhookWinEvent(h); int HookCount = 0; }")));
        AssertCaught(ForbiddenApis.CheckForbiddenApis(Snippet("static void M() { SetWindowsHookExW(13, proc, IntPtr.Zero, 0); }")),
            "C-02", "forbidden API SetWindowsHookEx");

        SourceFile watcher = SourceScanner.Source("Core/Native/ForegroundWatcher.cs");
        Assert.Contains("SetWinEventHook", watcher.Code);
        AssertNone(ForbiddenApis.CheckForbiddenApis(watcher));
    }

    [Fact]
    public void C02_SetWinEventHook_only_out_of_context_with_null_hmod()
    {
        // Negatives: in-context flag through a const, a module handle, flags that are not zero
        AssertCaught(ForbiddenApis.CheckWinEventHookCalls(Snippet(
            "private const uint WINEVENT_OUTOFCONTEXT = 0x0004;\nstatic void M() { Win32.SetWinEventHook(3, 3, IntPtr.Zero, cb, 0, 0, WINEVENT_OUTOFCONTEXT); }")),
            "C-02", "dwFlags must be WINEVENT_OUTOFCONTEXT");
        AssertCaught(ForbiddenApis.CheckWinEventHookCalls(Snippet(
            "static void M() { Win32.SetWinEventHook(3, 3, hmod, cb, 0, 0, 0); }")),
            "C-02", "hmodWinEventProc must be IntPtr.Zero");
        AssertCaught(ForbiddenApis.CheckWinEventHookCalls(Snippet(
            "static void M() { Win32.SetWinEventHook(3, 3, IntPtr.Zero, cb, 0, 0, 0x0004); }")),
            "C-02", "dwFlags must be WINEVENT_OUTOFCONTEXT");

        // Not vacuous: the real watcher's calls are found and pass
        SourceFile watcher = SourceScanner.Source("Core/Native/ForegroundWatcher.cs");
        Assert.NotEmpty(SourceScanner.FindCalls(watcher, new Regex(@"\bSetWinEventHook\b")));
        AssertNone(SourceScanner.AppSources.SelectMany(ForbiddenApis.CheckWinEventHookCalls));
    }

    [Fact]
    public void C02_SetWinEventHook_is_called_only_by_ForegroundWatcher()
    {
        AssertCaught(ForbiddenApis.CheckWinEventHookCallers(SampleIl()), "C-02", "SetWinEventHook outside ForegroundWatcher");

        Assert.Contains(AppIl.Value, u => u.CallerType == "ApexHUD.Core.Native.ForegroundWatcher"
                                          && IlScanner.IsPInvoke(u.Callee) && IlScanner.EntryPoint(u.Callee) == "SetWinEventHook");
        AssertNone(ForbiddenApis.CheckWinEventHookCallers(AppIl.Value));
    }

    // ------------------------------------------------------------------ C-03

    [Fact]
    public void C03_app_project_has_no_runtime_dependencies()
    {
        static XDocument Project(string items) => XDocument.Parse("<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup>" + items + "</ItemGroup></Project>");
        AssertCaught(ForbiddenApis.CheckProjectFile("sample.csproj", Project("<PackageReference Include=\"Some.Package\" Version=\"1.0.0\" />")), "C-03", "PackageReference");
        AssertCaught(ForbiddenApis.CheckProjectFile("sample.csproj", Project("<Reference Include=\"Vendor\"><HintPath>lib\\Vendor.dll</HintPath></Reference>")), "C-03", "Reference");
        AssertCaught(ForbiddenApis.CheckProjectFile("sample.csproj", Project("<Content Include=\"x64\\native.dll\" CopyToOutputDirectory=\"Always\" />")), "C-03", "native library");
        AssertNone(ForbiddenApis.CheckProjectFile("sample.csproj", Project("<Compile Remove=\"tests/**\" /><InternalsVisibleTo Include=\"ApexHUD.Tests\" />")));

        string root = SourceScanner.RepoRoot;
        AssertNone(ForbiddenApis.CheckProjectFile("ApexHUD.csproj", XDocument.Load(Path.Combine(root, "ApexHUD.csproj"))));
        foreach (string name in ForbiddenApis.ImplicitMsBuildFiles)
        {
            string path = Path.Combine(root, name);
            if (File.Exists(path)) AssertNone(ForbiddenApis.CheckProjectFile(name, XDocument.Load(path)));
        }
    }

    // ------------------------------------------------------------------ C-04

    [Fact]
    public void C04_sdk_memory_and_event_are_opened_read_only()
    {
        AssertCaught(ForbiddenApis.CheckSdkReadOnly(Snippet("static void M() { var m = MemoryMappedFile.OpenExisting(name); }")),
            "C-04", "without MemoryMappedFileRights.Read");
        AssertCaught(ForbiddenApis.CheckSdkReadOnly(Snippet("static void M() { var m = MemoryMappedFile.OpenExisting(name, MemoryMappedFileRights.ReadWrite); }")),
            "C-04", "without MemoryMappedFileRights.Read");
        AssertCaught(ForbiddenApis.CheckSdkReadOnly(Snippet("static void M() { var v = mmf.CreateViewAccessor(0, 0); }")),
            "C-04", "without MemoryMappedFileAccess.Read");
        AssertCaught(ForbiddenApis.CheckSdkReadOnly(Snippet("static void M() { var v = mmf.CreateViewAccessor(0, 0, MemoryMappedFileAccess.ReadWrite); }")),
            "C-04", "without MemoryMappedFileAccess.Read");
        AssertCaught(ForbiddenApis.CheckSdkReadOnly(Snippet("static void M() { var m = MemoryMappedFile.CreateOrOpen(name, 1024); }")),
            "C-04", "creates a memory-mapped file");
        AssertCaught(ForbiddenApis.CheckSdkReadOnly(Snippet("static void M() { var m = MemoryMappedFile.CreateNew(name, 1024); }")),
            "C-04", "creates a memory-mapped file");
        AssertCaught(ForbiddenApis.CheckSdkReadOnly(Snippet("private const uint EventAll = 0x001F0003;\nstatic void M() { IntPtr h = OpenEvent(EventAll, false, name); }")),
            "C-04", "OpenEvent access must be SYNCHRONIZE");
        AssertCaught(ForbiddenApis.CheckSdkReadOnly(Snippet("static void M() { IntPtr h = OpenEventW(0x0002, false, name); }")),
            "C-04", "OpenEvent access must be SYNCHRONIZE");
        AssertCaught(ForbiddenApis.CheckSdkReadOnly(Snippet("static void M() { var e = EventWaitHandle.OpenExisting(\"Local\\\\IRSDKDataValidEvent\"); e.Set(); }")),
            "C-04", "SDK event opened through EventWaitHandle");
        AssertCaught(ForbiddenApis.CheckSdkReadOnly(Snippet("private const string Ev = \"Local\\\\IRSDKDataValidEvent\";\nstatic void M() { EventWaitHandle.TryOpenExisting(Ev, out var e); }")),
            "C-04", "SDK event opened through EventWaitHandle");
        AssertCaught(ForbiddenApis.CheckSdkReadOnly(Snippet("static void M(string name) { var e = EventWaitHandle.OpenExisting(name); e.Set(); }")),
            "C-04", "name not resolvable");
        // COMP-02M: the constructor with a name opens an existing event with EVENT_ALL_ACCESS — explicit, qualified and
        // target-typed forms, a literal and a const name; a name the scanner cannot resolve is a finding too
        AssertCaught(ForbiddenApis.CheckSdkReadOnly(Snippet("static void M() { var e = new EventWaitHandle(false, EventResetMode.AutoReset, \"Local\\\\IRSDKDataValidEvent\"); e.Set(); }")),
            "C-04", "SDK event opened through the EventWaitHandle constructor");
        AssertCaught(ForbiddenApis.CheckSdkReadOnly(Snippet("private const string Ev = \"Local\\\\IRSDKDataValidEvent\";\nstatic void M() { var e = new System.Threading.EventWaitHandle(false, EventResetMode.ManualReset, Ev, out bool created); }")),
            "C-04", "SDK event opened through the EventWaitHandle constructor");
        AssertCaught(ForbiddenApis.CheckSdkReadOnly(Snippet("private const string Ev = \"Local\\\\IRSDKDataValidEvent\";\nprivate static EventWaitHandle? _e;\nstatic void M() { EventWaitHandle? e = new(false, EventResetMode.AutoReset, Ev); }")),
            "C-04", "SDK event opened through the EventWaitHandle constructor");
        AssertCaught(ForbiddenApis.CheckSdkReadOnly(Snippet("static void M() { var e = new EventWaitHandle(false, EventResetMode.AutoReset, IRacingSdkReader.DataValidEventName); }")),
            "C-04", "name not resolvable");
        // An SDK object name anywhere but the single reader is a second way into the SDK objects
        AssertCaught(ForbiddenApis.CheckSdkReadOnly(Snippet("private const string Map = \"Local\\\\IRSDKMemMapFileName\";", "Core/RaceControl/Sample.cs")),
            "C-04", "SDK object name outside the SDK reader");
        AssertCaught(ForbiddenApis.CheckSdkReadOnly(Snippet("private const string Ev = \"Local\\\\irsdkDataValidEvent\";", "Core/RaceControl/Sample.cs")),
            "C-04", "SDK object name outside the SDK reader");
        AssertNone(ForbiddenApis.CheckSdkReadOnly(Snippet("private const string Map = \"Local\\\\IRSDKMemMapFileName\";", "Core/Telemetry/IRacingSdkReader.cs")));
        AssertNone(ForbiddenApis.CheckSdkReadOnly(Snippet("private const string Label = \"Протокол irsdk\";", "Core/Diagnostics/Sample.cs")));
        // ApexHUD's own single-instance event, an unnamed event and FileMode.CreateNew (own files) are not SDK access
        AssertNone(ForbiddenApis.CheckSdkReadOnly(Snippet("private const string Own = \"Local\\\\ApexHUD_Sample_Event\";\nstatic void M() { EventWaitHandle.OpenExisting(Own).Set(); }")));
        AssertNone(ForbiddenApis.CheckSdkReadOnly(Snippet("private const string Own = \"Local\\\\ApexHUD_Sample_Event\";\nstatic void M() { var e = new EventWaitHandle(false, EventResetMode.AutoReset, Own); }")));
        AssertNone(ForbiddenApis.CheckSdkReadOnly(Snippet("static void M() { var e = new EventWaitHandle(false, EventResetMode.AutoReset); EventWaitHandle f = new(true, EventResetMode.ManualReset); }")));
        AssertNone(ForbiddenApis.CheckSdkReadOnly(Snippet("static void M() { using var fs = new FileStream(p, FileMode.CreateNew, FileAccess.Write); }")));

        // Not vacuous: the real SDK calls are found and pass
        SourceFile sdk = SourceScanner.Source("Core/Telemetry/Sdk/SharedMemory.cs");
        Assert.NotEmpty(SourceScanner.FindCalls(sdk, new Regex(@"\bMemoryMappedFile\s*\.\s*OpenExisting\b")));
        Assert.NotEmpty(SourceScanner.FindCalls(sdk, new Regex(@"\bOpenEvent\b")));
        // COMP-02M, not vacuous: App's named single-instance events are found by the constructor rule (and pass), the SDK
        // names are found in the reader (and pass there only)
        Assert.Equal(2, SourceScanner.FindCalls(SourceScanner.Source("App.xaml.cs"), new Regex(@"\bnew\s+EventWaitHandle\b")).Count(c => c.Args.Count >= 3));
        Assert.Contains("IRSDKDataValidEvent", SourceScanner.Source("Core/Telemetry/IRacingSdkReader.cs").Code);
        AssertNone(SourceScanner.AppSources.SelectMany(ForbiddenApis.CheckSdkReadOnly));
    }

    [Fact]
    public void C04_named_events_through_EventWaitHandle_only_in_App_single_instance_logic()
    {
        // COMP-02M, IL backstop: a constructor with a name, OpenExisting and TryOpenExisting outside ApexHUD.App
        var caught = ForbiddenApis.CheckNamedEvents(SampleIl()).ToList();
        AssertCaught(caught, "C-04", "named EventWaitHandle (.ctor)");
        AssertCaught(caught, "C-04", "named EventWaitHandle (OpenExisting)");
        AssertCaught(caught, "C-04", "named EventWaitHandle (TryOpenExisting)");
        // The unnamed constructor in the samples is not a finding
        Assert.DoesNotContain(caught, f => f.Where == SampleType + ".CreatesAnUnnamedEvent");

        // Not vacuous: App's named events are seen in ApexHUD.dll
        Assert.Contains(AppIl.Value, u => u.CallerType == "ApexHUD.App" && u.Callee is ConstructorInfo c
                                          && c.DeclaringType == typeof(EventWaitHandle) && c.GetParameters().Any(p => p.ParameterType == typeof(string)));
        AssertNone(ForbiddenApis.CheckNamedEvents(AppIl.Value));
    }

    [Fact]
    public void C04_sdk_memory_types_have_no_write_methods()
    {
        // Negative: the test double has WriteInt32 and a public setter — exactly what the live types must not have
        AssertCaught(ForbiddenApis.CheckNoWriteMembers(typeof(ArraySharedMemory)), "C-04", "write method WriteInt32");

        AssertNone(ForbiddenApis.CheckNoWriteMembers(typeof(ISharedMemory)));
        AssertNone(ForbiddenApis.CheckNoWriteMembers(typeof(MappedSharedMemory)));
    }

    // ------------------------------------------------------------------ C-05

    [Fact]
    public void C05_no_iracing_paths_or_configs_in_the_sources()
    {
        AssertCaught(ForbiddenApis.CheckIRacingPaths(Snippet("static void M() { File.WriteAllText(Path.Combine(docs, \"iRacing\", \"app.ini\"), s); }"), []),
            "C-05", "app.ini");
        AssertCaught(ForbiddenApis.CheckIRacingPaths(Snippet("static void M() { File.WriteAllText(Path.Combine(docs, \"iRacing\", \"x\"), s); }"), []),
            "C-05", "Path.Combine");
        AssertCaught(ForbiddenApis.CheckIRacingPaths(Snippet("private const string Dir = @\"C:\\Users\\u\\Documents\\iRacing\\setups\";"), []),
            "C-05", @"\iRacing\");
        AssertCaught(ForbiddenApis.CheckIRacingPaths(Snippet("private const string Dir = \"Documents/iRacing/\";"), []),
            "C-05", @"\iRacing\");
        AssertCaught(ForbiddenApis.CheckIRacingPaths(Snippet("private const string F = \"rendererDX11.ini\";"), []), "C-05", "rendererDX11.ini");
        AssertCaught(ForbiddenApis.CheckIRacingPaths(Snippet("private const string F = \"core.ini\";"), []), "C-05", "core.ini");
        // The read-only allowlist exempts a listed file, and only that file
        AssertNone(ForbiddenApis.CheckIRacingPaths(Snippet("private const string Dir = \"Documents/iRacing/telemetry\";", "Core/Import/IbtImport.cs"), ["Core/Import/IbtImport.cs"]));
        // A process name or a display label is not a path
        AssertNone(ForbiddenApis.CheckIRacingPaths(Snippet("static bool M(string n) => n.StartsWith(\"iRacingSim\") || n == \"iRacing\";"), []));

        AssertNone(SourceScanner.AppSources.SelectMany(f => ForbiddenApis.CheckIRacingPaths(f, ForbiddenApis.ReadOnlyIRacingPathAllowlist)));
    }

    // ------------------------------------------------------------------ C-07

    [Fact]
    public void C07_window_style_and_position_change_only_for_own_overlays()
    {
        var samples = SampleIl();
        var caught = ForbiddenApis.CheckWindowChanges(samples).ToList();
        AssertCaught(caught, "C-07", "calls SetWindowPos");
        AssertCaught(caught, "C-07", "calls SetWindowLong");
        // Calls hidden in a lambda or after an await are attributed to the method that wrote them
        Assert.Contains(caught, f => f.Where == SampleType + ".MovesLater");
        Assert.Contains(caught, f => f.Where == SampleType + ".MovesAfterAwait");

        // Not vacuous: both allowed callers are seen in ApexHUD.dll
        var callers = AppIl.Value.Where(u => IlScanner.IsPInvoke(u.Callee) && ForbiddenApis.WindowChangingEntryPoints.Contains(IlScanner.EntryPoint(u.Callee)))
                                 .Select(u => u.Caller).Distinct().ToList();
        foreach (string allowed in ForbiddenApis.WindowChangingCallers) Assert.Contains(allowed, callers);
        AssertNone(ForbiddenApis.CheckWindowChanges(AppIl.Value));
    }

    // ------------------------------------------------------------------ C-08

    [Fact]
    public void C08_network_code_only_in_updates_and_none_in_race_control()
    {
        AssertCaught(ForbiddenApis.CheckNetwork(Snippet("private static readonly HttpClient Http = new();")), "C-08", "HttpClient");
        AssertCaught(ForbiddenApis.CheckNetwork(Snippet("static void M() { var a = Dns.GetHostAddresses(host); }", "Windows/RaceControl/Relay.cs")), "C-08", "Dns.");
        AssertCaught(ForbiddenApis.CheckNetwork(Snippet("static void M() { using var c = new TcpClient(host, 9000); }", "Core/Telemetry/Relay.cs")), "C-08", "TcpClient");
        AssertCaught(ForbiddenApis.CheckNetwork(Snippet("static void M() { using var s = new ClientWebSocket(); }")), "C-08", "ClientWebSocket");
        AssertCaught(ForbiddenApis.CheckNetwork(Snippet("static void M() { var l = new UdpClient(9000); }")), "C-08", "UdpClient");
        AssertNone(ForbiddenApis.CheckNetwork(Snippet("private static readonly HttpClient Http = new();", "Core/Updates/UpdateService.cs")));

        var findings = SourceScanner.AppSources.SelectMany(ForbiddenApis.CheckNetwork).ToList();
        // AC-M-19: Race Control code has no network at all (implied by the rule above, asserted on its own)
        AssertNone(findings.Where(f => ForbiddenApis.RaceControlFolders.Any(rc => f.Where.StartsWith(rc, StringComparison.OrdinalIgnoreCase))));
        AssertNone(findings);
    }

    [Fact]
    public void C08_update_hosts_are_the_02_4_5_allowlist()
    {
        AssertCaught(ForbiddenApis.CheckNetworkHosts(Snippet("private const string U = \"https://telemetry.example.com/upload\";", "Core/Updates/X.cs")),
            "C-08", "host not in the allowlist");
        AssertCaught(ForbiddenApis.CheckNetworkHosts(Snippet("private const string U = \"http://github.com/releases\";", "Core/Updates/X.cs")),
            "C-08", "non-https URL");
        AssertCaught(ForbiddenApis.CheckNetworkHosts(Snippet("private const string U = \"https://github.com.evil.example/x\";", "Core/Updates/X.cs")),
            "C-08", "host not in the allowlist");

        // The code's own allowlist equals 02 §4.5 (literal list in ForbiddenApis, not read from the code)
        Assert.Equal(ForbiddenApis.DownloadHosts.Order(StringComparer.Ordinal), UpdateVerifier.AllowedDownloadHosts.Order(StringComparer.Ordinal));

        var updates = SourceScanner.AppSources.Where(f => f.RelativePath.StartsWith(ForbiddenApis.NetworkFolder, StringComparison.OrdinalIgnoreCase)).ToList();
        Assert.Contains(updates, f => f.Code.Contains("https://" + ForbiddenApis.ApiHost + "/", StringComparison.Ordinal));
        AssertNone(updates.SelectMany(ForbiddenApis.CheckNetworkHosts));
    }

    // ------------------------------------------------------------------ C-09

    [Fact]
    public void C09_other_processes_only_in_the_02_4_4_places()
    {
        var caught = ForbiddenApis.CheckProcesses(SampleIl()).ToList();
        AssertCaught(caught, "C-09", "Process.get_MainModule");
        AssertCaught(caught, "C-09", "Process.get_Handle");
        AssertCaught(caught, "C-09", "Process.Kill");
        AssertCaught(caught, "C-09", "Process.Start outside");

        // Not vacuous: every allowlisted Process.Start place still exists, and App reads MainModule
        var starters = AppIl.Value.Where(u => u.Callee.DeclaringType == typeof(Process) && u.Callee.Name == "Start").Select(u => u.Caller).Distinct().ToList();
        foreach (string allowed in ForbiddenApis.ProcessStartCallers) Assert.Contains(allowed, starters);
        Assert.Contains(AppIl.Value, u => u.CallerType == "ApexHUD.App" && u.Callee.DeclaringType == typeof(Process) && u.Callee.Name == "get_MainModule");
        AssertNone(ForbiddenApis.CheckProcesses(AppIl.Value));
    }

    // ------------------------------------------------------------------ C-10

    [Fact]
    public void C10_installer_touches_only_its_run_value_and_its_own_files()
    {
        const string ok = "[Registry]\nRoot: HKCU; Subkey: \"Software\\Microsoft\\Windows\\CurrentVersion\\Run\"; ValueType: string; ValueName: \"ApexHUD\"; ValueData: \"\"\"{app}\\ApexHUD.exe\"\"\"; Flags: uninsdeletevalue\n" +
                          "[UninstallDelete]\nType: files; Name: \"{app}\\*.log\"\n";
        AssertNone(ForbiddenApis.CheckInstaller(ok));
        AssertCaught(ForbiddenApis.CheckInstaller(ok + "[Registry]\nRoot: HKLM; Subkey: \"Software\\Microsoft\\Windows\\CurrentVersion\\Run\"; ValueName: \"ApexHUD\"\n"),
            "C-10", "registry entry other than");
        AssertCaught(ForbiddenApis.CheckInstaller(ok + "[Registry]\nRoot: HKCU; Subkey: \"Software\\iRacing\"; ValueName: \"x\"\n"),
            "C-10", "registry entry other than");
        AssertCaught(ForbiddenApis.CheckInstaller(ok + "[Files]\nSource: \"app.ini\"; DestDir: \"{userdocs}\\iRacing\"\n"), "C-10", "iRacing path");
        AssertCaught(ForbiddenApis.CheckInstaller(ok + "[UninstallDelete]\nType: filesandordirs; Name: \"{userappdata}\\ApexHUD\"\n"), "C-10", "uninstall deletes more");
        AssertCaught(ForbiddenApis.CheckInstaller(ok + "[InstallDelete]\nType: files; Name: \"{app}\\*.dll\"\n"), "C-10", "install-time delete");

        // COMP-02M: the [Code] section (Pascal Script) is parsed too: registry writes and deletes, file deletes and process
        // starts there are findings, wherever they sit in a line; a "//" comment is not code
        const string codeHead = "[Code]\nprocedure CurStepChanged(CurStep: TSetupStep);\nbegin\n  if CurStep = ssPostInstall then\n  begin\n";
        const string codeTail = "  end;\nend;\n";
        AssertCaught(ForbiddenApis.CheckInstaller(ok + codeHead + "    RegWriteStringValue(HKCU, 'Software\\iRacing', 'x', 'y');\n" + codeTail),
            "C-10", "[Code] calls RegWriteStringValue");
        AssertCaught(ForbiddenApis.CheckInstaller(ok + codeHead + "    if not RegWriteDWordValue(HKLM, 'Software\\ApexHUD', 'v', 1) then Log('x');\n" + codeTail),
            "C-10", "[Code] calls RegWriteDWordValue");
        AssertCaught(ForbiddenApis.CheckInstaller(ok + codeHead + "    RegWriteBinaryValue(HKCU, 'Software\\ApexHUD', 'b', '');\n" + codeTail),
            "C-10", "[Code] calls RegWriteBinaryValue");
        AssertCaught(ForbiddenApis.CheckInstaller(ok + codeHead + "    RegDeleteValue(HKCU, 'Software\\Microsoft\\Windows\\CurrentVersion\\Run', 'Other');\n" + codeTail),
            "C-10", "[Code] calls RegDeleteValue");
        AssertCaught(ForbiddenApis.CheckInstaller(ok + codeHead + "    DelTree(ExpandConstant('{localappdata}\\Other'), True, True, True);\n" + codeTail),
            "C-10", "[Code] calls DelTree");
        AssertCaught(ForbiddenApis.CheckInstaller(ok + codeHead + "    Exec('cmd.exe', '/c x', '', SW_HIDE, ewWaitUntilTerminated, R);\n" + codeTail),
            "C-10", "[Code] calls Exec");
        AssertCaught(ForbiddenApis.CheckInstaller(ok + codeHead + "    SaveStringToFile(ExpandConstant('{userdocs}\\iRacing\\app.ini'), 'x', True);\n" + codeTail),
            "C-10", "iRacing path");
        AssertCaught(ForbiddenApis.CheckInstaller(ok + codeHead + "    SaveStringToFile(ExpandConstant('{userdocs}\\iRacing\\app.ini'), 'x', True);\n" + codeTail),
            "C-10", "[Code] calls SaveStringToFile");
        // A [Code] that only reads and a comment that names a write are not findings; a later section is parsed as before
        AssertNone(ForbiddenApis.CheckInstaller(ok + codeHead + "    // RegWriteStringValue is not used here\n    if RegValueExists(HKCU, 'Software\\ApexHUD', 'x') then Log('x');\n" + codeTail));
        AssertCaught(ForbiddenApis.CheckInstaller(ok + codeHead + codeTail + "[InstallDelete]\nType: files; Name: \"{app}\\*.dll\"\n"), "C-10", "install-time delete");

        string iss = File.ReadAllText(Path.Combine(SourceScanner.RepoRoot, "installer", "Z-Overlay.iss"));
        Assert.Contains("[Registry]", iss);
        AssertNone(ForbiddenApis.CheckInstaller(iss));
    }

    /// <summary>
    /// Never called. Compiled only so the IL checks (C-02 callers, C-07, C-09) have known violations to find; the
    /// lambda and the async method prove calls are attributed to the method that wrote them.
    /// </summary>
    private static class IlViolationSamples
    {
        public static bool MovesAWindow() => Win32.SetWindowPos(IntPtr.Zero, IntPtr.Zero, 0, 0, 0, 0, 0);
        public static int RestylesAWindow() => Win32.SetWindowLong(IntPtr.Zero, Win32.GWL_EXSTYLE, 0);
        public static Func<bool> MovesLater() => () => Win32.SetWindowPos(IntPtr.Zero, IntPtr.Zero, 0, 0, 0, 0, 0);
        public static async Task MovesAfterAwait()
        {
            await Task.Yield();
            Win32.SetWindowPos(IntPtr.Zero, IntPtr.Zero, 0, 0, 0, 0, 0);
        }
        public static IntPtr HooksOutsideTheWatcher() => Win32.SetWinEventHook(0, 0, IntPtr.Zero, null!, 0, 0, 0);
        public static string? ReadsAnotherModule(Process p) => p.MainModule?.FileName;
        public static IntPtr ReadsAProcessHandle(Process p) => p.Handle;
        public static void EndsAProcess(Process p) => p.Kill();
        public static Func<ProcessStartInfo, Process?> StartsAProcess() => Process.Start;
        public static EventWaitHandle OpensANamedEvent() => new(false, EventResetMode.AutoReset, "Local\\Sample_Event");
        public static EventWaitHandle OpensAnExistingEvent() => EventWaitHandle.OpenExisting("Local\\Sample_Event");
        public static bool TriesAnExistingEvent() => EventWaitHandle.TryOpenExisting("Local\\Sample_Event", out _);
        public static EventWaitHandle CreatesAnUnnamedEvent() => new(false, EventResetMode.ManualReset);
    }
}
