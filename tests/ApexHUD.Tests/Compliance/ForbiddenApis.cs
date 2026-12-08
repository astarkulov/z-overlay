using System.Diagnostics;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace ApexHUD.Tests.Compliance;

/// <summary>A forbidden name from 02 §7.1 (C-02) and the exact-name pattern that finds it.</summary>
internal sealed record ForbiddenApi(string Name, Regex Pattern);

/// <summary>
/// The source of truth for the compliance gate's rules (02 §7.1): lists copied from 02 §4 and §7.1 and the pure
/// check functions. Every check takes its input as a parameter, so the tests can feed it a seeded violation
/// (negative example) as well as the real code. Patterns match exact API names with word boundaries — never the
/// substring "hook": SetWinEventHook in ForegroundWatcher is allowed (02 §4.2).
/// </summary>
internal static class ForbiddenApis
{
    private static Regex Rx(string pattern, RegexOptions extra = RegexOptions.None) =>
        new(pattern, RegexOptions.CultureInvariant | RegexOptions.Compiled | extra);

    // ---------------------------------------------------------------- C-02

    /// <summary>02 §7.1 C-02, in the document's order. A/W/Ex variants of the same API are included.</summary>
    public static readonly IReadOnlyList<ForbiddenApi> C02 =
    [
        new("WriteProcessMemory", Rx(@"\bWriteProcessMemory\b")),
        new("ReadProcessMemory", Rx(@"\bReadProcessMemory\b")),
        new("VirtualAllocEx", Rx(@"\bVirtualAllocEx(?:Numa)?\b")),
        new("VirtualProtectEx", Rx(@"\bVirtualProtectEx\b")),
        new("CreateRemoteThread", Rx(@"\bCreateRemoteThread(?:Ex)?\b")),
        new("NtCreateThreadEx", Rx(@"\bNtCreateThreadEx\b")),
        new("QueueUserAPC", Rx(@"\bQueueUserAPC2?\b")),
        new("OpenProcess", Rx(@"\bOpenProcess\b")),
        new("DebugActiveProcess", Rx(@"\bDebugActiveProcess\b")),
        new("SetWindowsHookEx", Rx(@"\bSetWindowsHookEx[AW]?\b")),
        new("WINEVENT_INCONTEXT", Rx(@"\bWINEVENT_INCONTEXT\b")),
        new("LoadLibrary", Rx(@"\bLoadLibrary(?:Ex)?[AW]?\b")),
        new("GetProcAddress", Rx(@"\bGetProcAddress\b")),
        new("NativeLibrary.", Rx(@"\bNativeLibrary\s*\.")),
        new("GetDelegateForFunctionPointer", Rx(@"\bGetDelegateForFunctionPointer\b")),
        new("delegate* unmanaged", Rx(@"\bdelegate\s*\*\s*unmanaged\b")),
        new("IRSDK_BROADCASTMSG", Rx(@"\bIRSDK_BROADCASTMSG\b")),
        new("RegisterWindowMessage", Rx(@"\bRegisterWindowMessage[AW]?\b")),
        new("HWND_BROADCAST", Rx(@"\bHWND_BROADCAST\b")),
        new("BroadcastSystemMessage", Rx(@"\bBroadcastSystemMessage(?:Ex)?[AW]?\b")),
        new("PostMessage", Rx(@"\bPostMessage[AW]?\b")),
        new("SendMessage", Rx(@"\bSendMessage(?:Timeout|Callback)?[AW]?\b")),
        new("SendNotifyMessage", Rx(@"\bSendNotifyMessage[AW]?\b")),
        new("SendInput", Rx(@"\bSendInput\b")),
        new("keybd_event", Rx(@"\bkeybd_event\b")),
        new("mouse_event", Rx(@"\bmouse_event\b")),
        new("CopyFromScreen", Rx(@"\bCopyFromScreen\b")),
        new("BitBlt", Rx(@"\bBitBlt\b")),
        new("PrintWindow", Rx(@"\bPrintWindow\b")),
        new("Windows.Graphics.Capture", Rx(@"\bWindows\s*\.\s*Graphics\s*\.\s*Capture\b")),
        new("IDXGIOutputDuplication", Rx(@"\bIDXGIOutputDuplication\b")),
    ];

    public static IEnumerable<Finding> CheckForbiddenApis(SourceFile f)
    {
        foreach (ForbiddenApi api in C02)
            foreach (Match m in api.Pattern.Matches(f.Code))
                yield return new Finding("C-02", f.At(m.Index), "forbidden API " + api.Name);
    }

    private static readonly Regex SetWinEventHookName = Rx(@"\bSetWinEventHook\b");

    /// <summary>
    /// 02 §4.2: SetWinEventHook stays allowed only out of context with hmod = NULL. Every call must pass
    /// IntPtr.Zero as hmodWinEventProc (3rd argument) and WINEVENT_OUTOFCONTEXT (a const equal to 0 in the same file)
    /// or the literal 0 as dwFlags (7th argument).
    /// </summary>
    public static IEnumerable<Finding> CheckWinEventHookCalls(SourceFile f)
    {
        foreach (CallSite call in SourceScanner.FindCalls(f, SetWinEventHookName))
        {
            if (call.Args.Count != 7)
            {
                yield return new Finding("C-02", f.At(call.Index), $"SetWinEventHook with {call.Args.Count} arguments: cannot prove out-of-context");
                continue;
            }
            if (call.Args[2] is not ("IntPtr.Zero" or "nint.Zero"))
                yield return new Finding("C-02", f.At(call.Index), "SetWinEventHook hmodWinEventProc must be IntPtr.Zero, was: " + call.Args[2]);
            string flags = call.Args[6];
            bool outOfContext = IsZeroLiteral(flags) ||
                (flags == "WINEVENT_OUTOFCONTEXT" && Regex.IsMatch(f.Code, @"\bconst\s+u?int\s+WINEVENT_OUTOFCONTEXT\s*=\s*(?:0x0*|0+)[uU]?\s*;"));
            if (!outOfContext)
                yield return new Finding("C-02", f.At(call.Index), "SetWinEventHook dwFlags must be WINEVENT_OUTOFCONTEXT (0), was: " + flags);
        }
    }

    private static bool IsZeroLiteral(string s) => Regex.IsMatch(s, @"^(?:0x0+|0+)[uU]?$");

    /// <summary>02 §4.1: SetWinEventHook is ForegroundWatcher's. IL callers of it anywhere else are findings.</summary>
    public static readonly IReadOnlyList<string> WinEventHookCallerTypes = ["ApexHUD.Core.Native.ForegroundWatcher"];

    // ---------------------------------------------------------------- C-03

    private static readonly string[] DependencyItems =
        ["PackageReference", "PackageVersion", "GlobalPackageReference", "Reference", "NativeReference", "COMReference",
         "COMFileReference", "ProjectReference"];

    /// <summary>C-03: no NuGet packages, assembly or project references, no native DLLs pulled in by an item.</summary>
    public static IEnumerable<Finding> CheckProjectFile(string name, XDocument project)
    {
        foreach (XElement e in project.Descendants())
        {
            string local = e.Name.LocalName;
            string include = (string?)e.Attribute("Include") ?? (string?)e.Attribute("Update") ?? "";
            if (DependencyItems.Contains(local, StringComparer.OrdinalIgnoreCase))
                yield return new Finding("C-03", name, $"<{local} Include=\"{include}\"> — a dependency needs a review of 02 first");
            else if (Regex.IsMatch(include, @"\.(?:dll|so|dylib)$", RegexOptions.IgnoreCase))
                yield return new Finding("C-03", name, $"<{local} Include=\"{include}\"> — native library");
            if (local.Equals("HintPath", StringComparison.OrdinalIgnoreCase))
                yield return new Finding("C-03", name, "<HintPath>" + e.Value + "</HintPath>");
        }
    }

    /// <summary>MSBuild files that would apply to ApexHUD.csproj from the repository root if they existed.</summary>
    public static readonly IReadOnlyList<string> ImplicitMsBuildFiles =
        ["Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props"];

    // ---------------------------------------------------------------- C-04

    private static readonly Regex MmfCreate = Rx(@"\bMemoryMappedFile\s*\.\s*(?:CreateNew|CreateOrOpen)\b");
    private static readonly Regex MmfOpenExisting = Rx(@"\bMemoryMappedFile\s*\.\s*OpenExisting\b");
    private static readonly Regex CreateView = Rx(@"\.\s*CreateView(?:Accessor|Stream)\b");
    private static readonly Regex OpenEventName = Rx(@"\bOpenEvent[AW]?\b");
    private static readonly Regex EventOpenExisting = Rx(@"\bEventWaitHandle\s*\.\s*(?:Try)?OpenExisting\b");
    private static readonly Regex EventAcl = Rx(@"\bEventWaitHandleAcl\b");
    // COMP-02M: the constructor opens an existing named event with EVENT_ALL_ACCESS (or creates it) — explicit
    // "new EventWaitHandle(" and the target-typed form "EventWaitHandle x = new(".
    private static readonly Regex EventCtor = Rx(@"\bnew\s+(?:global::)?(?:System\s*\.\s*Threading\s*\.\s*)?EventWaitHandle\b");
    private static readonly Regex EventCtorTargetTyped = Rx(@"\bEventWaitHandle\s*\??\s+\w+\s*=\s*new\b");
    // An object name: "IRSDK" glued to the rest of a name (IRSDKMemMapFileName, IRSDKDataValidEvent, IRSDK_…), any case
    // (kernel object names are matched case-insensitively). A label such as "Протокол irsdk" is not a name.
    private static readonly Regex SdkNameLiteral = Rx(@"""[^""\r\n]*IRSDK[A-Za-z0-9_][^""\r\n]*""", RegexOptions.IgnoreCase);

    /// <summary>
    /// COMP-02M: the only source that may hold an SDK object name ("…IRSDK…" string literal): the single SDK reader
    /// (AGENTS.md §6) with its two read-only names. Anywhere else such a literal is a second way into the SDK objects.
    /// </summary>
    public static readonly IReadOnlyList<string> SdkNameSources = ["Core/Telemetry/IRacingSdkReader.cs"];

    /// <summary>
    /// C-04 (sources): the SDK mapping is opened with MemoryMappedFileRights.Read and viewed with
    /// MemoryMappedFileAccess.Read; no mapping is created; OpenEvent asks for SYNCHRONIZE only; the SDK event is not
    /// opened through EventWaitHandle (whose rights include EVENT_MODIFY_STATE) — neither by OpenExisting/TryOpenExisting
    /// nor by the constructor with a name (COMP-02M); SDK object names live only in <see cref="SdkNameSources"/>.
    /// </summary>
    public static IEnumerable<Finding> CheckSdkReadOnly(SourceFile f)
    {
        foreach (Finding finding in CheckSdkReadOnlyCore(f)) yield return finding;
        foreach (Regex ctor in new[] { EventCtor, EventCtorTargetTyped })
            foreach (CallSite c in SourceScanner.FindCalls(f, ctor))
            {
                if (c.Args.Count < 3) continue; // (initialState, mode): an unnamed event of ApexHUD's own
                string? name = ConstString(f, c.Args[2]);
                if (name == null)
                    yield return new Finding("C-04", f.At(c.Index), "named EventWaitHandle constructor: name not resolvable to a literal: " + c.Args[2]);
                else if (name.Contains("IRSDK", StringComparison.OrdinalIgnoreCase))
                    yield return new Finding("C-04", f.At(c.Index), "SDK event opened through the EventWaitHandle constructor (EVENT_ALL_ACCESS): " + name);
            }
        if (!SdkNameSources.Contains(f.RelativePath, StringComparer.OrdinalIgnoreCase))
            foreach (Match m in SdkNameLiteral.Matches(f.Code))
                yield return new Finding("C-04", f.At(m.Index), "SDK object name outside the SDK reader: " + m.Value);
    }

    private static IEnumerable<Finding> CheckSdkReadOnlyCore(SourceFile f)
    {
        foreach (Match m in MmfCreate.Matches(f.Structure))
            yield return new Finding("C-04", f.At(m.Index), "creates a memory-mapped file: " + m.Value);
        foreach (CallSite c in SourceScanner.FindCalls(f, MmfOpenExisting))
            if (c.Args.Count < 2 || c.Args[1] != "MemoryMappedFileRights.Read")
                yield return new Finding("C-04", f.At(c.Index), "MemoryMappedFile.OpenExisting without MemoryMappedFileRights.Read: (" + string.Join(", ", c.Args) + ")");
        foreach (CallSite c in SourceScanner.FindCalls(f, CreateView))
            if (c.Args.Count < 3 || c.Args[2] != "MemoryMappedFileAccess.Read")
                yield return new Finding("C-04", f.At(c.Index), "view without MemoryMappedFileAccess.Read: (" + string.Join(", ", c.Args) + ")");
        foreach (CallSite c in SourceScanner.FindCalls(f, OpenEventName))
            if (c.Args.Count == 0 || !IsSynchronize(f, c.Args[0]))
                yield return new Finding("C-04", f.At(c.Index), "OpenEvent access must be SYNCHRONIZE (0x00100000), was: " + (c.Args.Count == 0 ? "(none)" : c.Args[0]));
        foreach (Match m in EventAcl.Matches(f.Structure))
            yield return new Finding("C-04", f.At(m.Index), "named event opened with explicit rights outside OpenEvent(SYNCHRONIZE): " + m.Value);
        foreach (CallSite c in SourceScanner.FindCalls(f, EventOpenExisting))
        {
            // EventWaitHandle.OpenExisting asks for SYNCHRONIZE | EVENT_MODIFY_STATE: fine for ApexHUD's own
            // single-instance events, never for the SDK's. The name must resolve to a literal in the same file.
            string? name = c.Args.Count == 0 ? null : ConstString(f, c.Args[0]);
            if (name == null)
                yield return new Finding("C-04", f.At(c.Index), "EventWaitHandle.OpenExisting name not resolvable to a literal: " + (c.Args.Count == 0 ? "(none)" : c.Args[0]));
            else if (name.Contains("IRSDK", StringComparison.OrdinalIgnoreCase))
                yield return new Finding("C-04", f.At(c.Index), "SDK event opened through EventWaitHandle (rights include EVENT_MODIFY_STATE): " + name);
        }
    }

    /// <summary>A string literal argument, or a const string of that name in the same file; null otherwise.</summary>
    private static string? ConstString(SourceFile f, string arg)
    {
        Match literal = Regex.Match(arg, @"^@?""([^""]*)""$");
        if (literal.Success) return literal.Groups[1].Value;
        if (!Regex.IsMatch(arg, @"^[A-Za-z_]\w*$")) return null;
        Match decl = Regex.Match(f.Code, @"\bconst\s+string\s+" + Regex.Escape(arg) + @"\s*=\s*@?""([^""]*)""\s*;");
        return decl.Success ? decl.Groups[1].Value : null;
    }

    /// <summary>02 §4.1: SYNCHRONIZE = 0x00100000, as a literal or a const of that value in the same file.</summary>
    private static bool IsSynchronize(SourceFile f, string arg)
    {
        const string value = @"0x0*100000[uU]?";
        if (Regex.IsMatch(arg, "^" + value + "$", RegexOptions.IgnoreCase)) return true;
        if (!Regex.IsMatch(arg, @"^[A-Za-z_]\w*$")) return false;
        return Regex.IsMatch(f.Code, @"\bconst\s+u?int\s+" + Regex.Escape(arg) + @"\s*=\s*" + value + @"\s*;", RegexOptions.IgnoreCase);
    }

    /// <summary>
    /// COMP-02M, C-04 in IL (backstop for names the source check cannot resolve): a named event through
    /// EventWaitHandle — a constructor with a string parameter, OpenExisting, TryOpenExisting — only in ApexHUD.App
    /// (its own single-instance events, 02 §4.4). The SDK event is opened only by OpenEvent(SYNCHRONIZE).
    /// </summary>
    public static readonly IReadOnlyList<string> NamedEventCallerTypes = ["ApexHUD.App"];

    public static IEnumerable<Finding> CheckNamedEvents(IEnumerable<IlUse> uses)
    {
        foreach (IlUse u in uses)
        {
            Type? t = u.Callee.DeclaringType;
            if (t == null || !typeof(System.Threading.EventWaitHandle).IsAssignableFrom(t)) continue;
            bool named = u.Callee switch
            {
                ConstructorInfo ctor => ctor.GetParameters().Any(p => p.ParameterType == typeof(string)),
                _ => u.Callee.Name is "OpenExisting" or "TryOpenExisting",
            };
            if (named && !NamedEventCallerTypes.Contains(u.CallerType))
                yield return new Finding("C-04", u.Caller, "named EventWaitHandle (" + (u.Callee is ConstructorInfo ? ".ctor" : u.Callee.Name) + ") outside App single-instance logic");
        }
    }

    /// <summary>"No write methods" on the SDK memory types: no method named *Write*, no public property setter.</summary>
    public static IEnumerable<Finding> CheckNoWriteMembers(Type t)
    {
        const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance |
                                 BindingFlags.Static | BindingFlags.DeclaredOnly;
        foreach (MethodInfo m in t.GetMethods(all))
        {
            if (m.Name.Contains("Write", StringComparison.OrdinalIgnoreCase))
                yield return new Finding("C-04", t.FullName!, "write method " + m.Name);
            else if (m.IsPublic && m.Name.StartsWith("set_", StringComparison.Ordinal))
                yield return new Finding("C-04", t.FullName!, "public setter " + m.Name);
        }
    }

    // ---------------------------------------------------------------- C-05

    private static readonly IReadOnlyList<(string Name, Regex Pattern)> IRacingPathPatterns =
    [
        (@"\iRacing\ or /iRacing/", Rx(@"[\\/]+iRacing[\\/]+", RegexOptions.IgnoreCase)),
        ("app.ini", Rx(@"\bapp\.ini\b", RegexOptions.IgnoreCase)),
        ("core.ini", Rx(@"\bcore\.ini\b", RegexOptions.IgnoreCase)),
        ("rendererDX11.ini", Rx(@"\brendererDX11\.ini\b", RegexOptions.IgnoreCase)),
        ("Path.Combine(…, \"iRacing\", …)", Rx(@"\bPath\s*\.\s*Combine\s*\([^;]*?""iRacing""", RegexOptions.IgnoreCase)),
    ];

    /// <summary>
    /// 02 §7.1 C-05: sources allowed to hold read-only iRacing paths (future .ibt import). Empty in v1.4.0; an entry
    /// needs the user's consent and a 02 §4 update.
    /// </summary>
    public static readonly IReadOnlyList<string> ReadOnlyIRacingPathAllowlist = [];

    public static IEnumerable<Finding> CheckIRacingPaths(SourceFile f, IReadOnlyList<string> allowlist)
    {
        if (allowlist.Contains(f.RelativePath, StringComparer.OrdinalIgnoreCase)) yield break;
        foreach ((string name, Regex pattern) in IRacingPathPatterns)
            foreach (Match m in pattern.Matches(f.Code))
                yield return new Finding("C-05", f.At(m.Index), "iRacing path or config literal " + name + ": " + m.Value);
    }

    // ---------------------------------------------------------------- C-07

    /// <summary>Native entry points that change a window's style or position (C-07).</summary>
    public static readonly IReadOnlyList<string> WindowChangingEntryPoints =
        ["SetWindowLong", "SetWindowLongA", "SetWindowLongW", "SetWindowLongPtr", "SetWindowLongPtrA", "SetWindowLongPtrW", "SetWindowPos"];

    /// <summary>02 §7.1 C-07: the only callers, both acting on ApexHUD's own overlay HWNDs.</summary>
    public static readonly IReadOnlyList<string> WindowChangingCallers =
        ["ApexHUD.Core.Native.Win32.SetOverlayWindowStyle", "ApexHUD.Windows.OverlayWindowBase.EnsureTopmost"];

    public static IEnumerable<Finding> CheckWindowChanges(IEnumerable<IlUse> uses) =>
        uses.Where(u => IlScanner.IsPInvoke(u.Callee) && WindowChangingEntryPoints.Contains(IlScanner.EntryPoint(u.Callee)))
            .Where(u => !WindowChangingCallers.Contains(u.Caller))
            .Select(u => new Finding("C-07", u.Caller, "calls " + IlScanner.EntryPoint(u.Callee)));

    public static IEnumerable<Finding> CheckWinEventHookCallers(IEnumerable<IlUse> uses) =>
        uses.Where(u => IlScanner.IsPInvoke(u.Callee) && IlScanner.EntryPoint(u.Callee) == "SetWinEventHook")
            .Where(u => !WinEventHookCallerTypes.Contains(u.CallerType))
            .Select(u => new Finding("C-02", u.Caller, "SetWinEventHook outside ForegroundWatcher (02 §4.2)"));

    // ---------------------------------------------------------------- C-08

    private static readonly Regex NetworkApi = Rx(
        @"\b(?:HttpClient\w*|Socket|SocketsHttpHandler|TcpClient|TcpListener|UdpClient|\w*WebSocket|HttpListener\w*|WebClient|\w*WebRequest|NetworkStream)\b" +
        @"|\bDns\s*\.|\bSystem\s*\.\s*Net\s*\.\s*(?:Sockets|WebSockets|Http)\b");

    /// <summary>02 §7.1 C-08: the only place network code may live.</summary>
    public const string NetworkFolder = "Core/Updates/";

    /// <summary>Race Control code: zero network (AC-M-19).</summary>
    public static readonly IReadOnlyList<string> RaceControlFolders = ["Core/RaceControl/", "Windows/RaceControl/"];

    /// <summary>02 §4.5: download hosts (UpdateVerifier.AllowedDownloadHosts) and the API host.</summary>
    public static readonly IReadOnlyList<string> DownloadHosts = ["github.com", "objects.githubusercontent.com", "release-assets.githubusercontent.com"];
    public const string ApiHost = "api.github.com";

    public static IEnumerable<Finding> CheckNetwork(SourceFile f)
    {
        if (f.RelativePath.StartsWith(NetworkFolder, StringComparison.OrdinalIgnoreCase)) yield break;
        foreach (Match m in NetworkApi.Matches(f.Code))
            yield return new Finding("C-08", f.At(m.Index), "network API outside Core/Updates: " + m.Value);
    }

    private static readonly Regex Url = Rx(@"\b([A-Za-z][A-Za-z0-9+.\-]*)://([A-Za-z0-9.\-]+)");

    /// <summary>C-08 hosts: every URL literal in the network module uses https and an allowed host.</summary>
    public static IEnumerable<Finding> CheckNetworkHosts(SourceFile f)
    {
        foreach (Match m in Url.Matches(f.Code))
        {
            string scheme = m.Groups[1].Value.ToLowerInvariant(), host = m.Groups[2].Value.ToLowerInvariant();
            if (scheme != "https")
                yield return new Finding("C-08", f.At(m.Index), "non-https URL: " + m.Value);
            if (host != ApiHost && !DownloadHosts.Contains(host))
                yield return new Finding("C-08", f.At(m.Index), "host not in the allowlist: " + host);
        }
    }

    // ---------------------------------------------------------------- C-09

    /// <summary>Process members that reach into another process (C-09): only App's single-instance logic (02 §4.4).</summary>
    public static readonly IReadOnlyList<string> ProcessIntrusiveMembers = ["get_MainModule", "get_Modules", "get_Handle", "get_SafeHandle", "Kill"];
    public static readonly IReadOnlyList<string> ProcessIntrusiveCallerTypes = ["ApexHUD.App"];

    /// <summary>02 §4.4: the places that start processes — the update script, the release page, explorer for own folders.</summary>
    public static readonly IReadOnlyList<string> ProcessStartCallers =
    [
        "ApexHUD.Core.Updates.UpdateService.RunDetachedPowerShell",
        "ApexHUD.Core.Updates.UpdateService.OpenReleasesPage",
        "ApexHUD.Windows.HubWindow.RecOpenFolder_Click",
        "ApexHUD.Windows.HubWindow.DiagOpenLog_Click",
    ];

    public static IEnumerable<Finding> CheckProcesses(IEnumerable<IlUse> uses)
    {
        foreach (IlUse u in uses)
        {
            if (u.Callee.DeclaringType != typeof(Process)) continue;
            if (ProcessIntrusiveMembers.Contains(u.Callee.Name) && !ProcessIntrusiveCallerTypes.Contains(u.CallerType))
                yield return new Finding("C-09", u.Caller, "Process." + u.Callee.Name + " outside App single-instance logic");
            if (u.Callee.Name == "Start" && !ProcessStartCallers.Contains(u.Caller))
                yield return new Finding("C-09", u.Caller, "Process.Start outside the 02 §4.4 allowlist");
        }
    }

    // ---------------------------------------------------------------- C-10

    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private static readonly Regex Section = Rx(@"^\s*\[([^\]]+)\]\s*$");
    private static readonly Regex Param = Rx(@"(?:^|;)\s*(\w+)\s*:\s*(""(?:[^""]|"""")*""|[^;]*)");
    private static readonly Regex IRacingInstallPath = Rx(@"\{userdocs\}[\\/]*iRacing|[\\/]iRacing(?:[\\/""]|$)", RegexOptions.IgnoreCase | RegexOptions.Multiline);

    /// <summary>
    /// COMP-02M: Inno Setup [Code] (Pascal Script) support functions that write or delete registry values, delete files
    /// or folders, or start processes. The registry may change only through the [Registry] section (checked above), so in
    /// [Code] each of them is a finding. Names follow the Inno Setup 6 support function reference.
    /// </summary>
    private static readonly Regex CodeForbiddenCall = Rx(
        @"\b(?:RegWrite\w*|RegDelete\w*|DelTree|DeleteFile|RemoveDir|DelayDeleteFile|Exec(?:AndCaptureOutput|AsOriginalUser)?|ShellExec(?:AsOriginalUser)?|CreateShellLink|RenameFile|FileCopy|SaveStringToFile|SaveStringsToFile|SaveStringsToUTF8File|SaveStringsToUTF8FileWithoutBOM)\s*\(",
        RegexOptions.IgnoreCase);

    /// <summary>
    /// C-10 (02 §4.5): registry only HKCU\…\Run\ApexHUD; no iRacing paths ({userdocs}\iRacing); uninstall deletes only
    /// {app}\*.log; nothing deleted at install time. COMP-02M: the [Code] section is parsed too — no registry writes or
    /// deletes (RegWrite*, RegDelete*), no file or folder deletes, copies or writes, no process starts there.
    /// </summary>
    public static IEnumerable<Finding> CheckInstaller(string iss)
    {
        foreach (Match m in IRacingInstallPath.Matches(iss))
            yield return new Finding("C-10", "installer", "iRacing path: " + m.Value);

        string section = "";
        string[] lines = iss.Split('\n');
        for (int n = 0; n < lines.Length; n++)
        {
            string line = lines[n].Trim();
            if (section.Equals("Code", StringComparison.OrdinalIgnoreCase))
            {
                // Pascal Script: only "//" line comments are dropped; a name inside { } or (* *) still counts (conservative)
                Match s0 = Section.Match(line);
                if (s0.Success) { section = s0.Groups[1].Value.Trim(); continue; }
                int comment = line.IndexOf("//", StringComparison.Ordinal);
                string code = comment >= 0 ? line[..comment] : line;
                foreach (Match m in CodeForbiddenCall.Matches(code))
                    yield return new Finding("C-10", "installer:" + (n + 1), "[Code] calls " + m.Value.TrimEnd('(', ' ') + ": " + line);
                continue;
            }
            if (line.Length == 0 || line.StartsWith(';') || line.StartsWith('#')) continue;
            Match s = Section.Match(line);
            if (s.Success) { section = s.Groups[1].Value.Trim(); continue; }

            string where = "installer:" + (n + 1);
            if (section.Equals("Registry", StringComparison.OrdinalIgnoreCase))
            {
                var p = Params(line);
                bool ok = p.GetValueOrDefault("Root")?.Equals("HKCU", StringComparison.OrdinalIgnoreCase) == true
                          && p.GetValueOrDefault("Subkey")?.Equals(RunKey, StringComparison.OrdinalIgnoreCase) == true
                          && p.GetValueOrDefault("ValueName")?.Equals("ApexHUD", StringComparison.Ordinal) == true;
                if (!ok) yield return new Finding("C-10", where, "registry entry other than HKCU\\…\\Run\\ApexHUD: " + line);
            }
            else if (section.Equals("UninstallDelete", StringComparison.OrdinalIgnoreCase))
            {
                if (Params(line).GetValueOrDefault("Name") != @"{app}\*.log")
                    yield return new Finding("C-10", where, "uninstall deletes more than {app}\\*.log: " + line);
            }
            else if (section.Equals("InstallDelete", StringComparison.OrdinalIgnoreCase))
            {
                yield return new Finding("C-10", where, "install-time delete: " + line);
            }
        }
    }

    private static Dictionary<string, string> Params(string line)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in Param.Matches(line))
        {
            string v = m.Groups[2].Value.Trim();
            if (v.Length >= 2 && v[0] == '"' && v[^1] == '"') v = v[1..^1].Replace("\"\"", "\"");
            d[m.Groups[1].Value] = v;
        }
        return d;
    }
}
