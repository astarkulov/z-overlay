using System.Reflection;

namespace ApexHUD.Tests.Compliance;

/// <summary>One allowed native entry point: DLL (lower case, no ".dll"), entry point, purpose and class from 02 §4.1.</summary>
internal sealed record PInvokeEntry(string Dll, string EntryPoint, string Purpose, string Class)
{
    public string Key => PInvokeAllowlist.Key(Dll, EntryPoint);
}

/// <summary>A P/Invoke method found in ApexHUD.dll by reflection.</summary>
internal sealed record PInvokeImport(string Dll, string EntryPoint, string DeclaredAs)
{
    public string Key => PInvokeAllowlist.Key(Dll, EntryPoint);
}

/// <summary>
/// C-01: the exact set of P/Invoke entry points ApexHUD may declare — the table of 02 §4.1 (v1.4.0 audit, 22 entry
/// points), copied by hand, not generated from the code. The gate compares it with ApexHUD.dll for equality, counting
/// duplicates. A new entry needs the user's consent and the same change in 02 §4 (AGENTS.md §1, 02 §7.1).
/// </summary>
internal static class PInvokeAllowlist
{
    /// <summary>02 §4.1 heading: "P/Invoke — 22 точки входа".</summary>
    public const int DocumentedCount = 22;

    private const string SdkWait = "ожидание события данных SDK Local\\IRSDKDataValidEvent с правом SYNCHRONIZE (0x00100000)";
    private const string Foreground = "ForegroundWatcher (02 §4.2): события окон системы";
    private const string ForeignRead = "узнать, активно ли окно iRacing, и его границы; чужие окна, только чтение";
    private const string OwnOverlay = "стиль и z-порядок своих оверлеев (Win32.SetOverlayWindowStyle, OverlayWindowBase.EnsureTopmost); только свои HWND";
    private const string Hotkeys = "глобальные горячие клавиши (02 §4.3); своё окно сообщений";

    public static readonly IReadOnlyList<PInvokeEntry> Entries =
    [
        new("kernel32", "OpenEvent", SdkWait, "разрешено, только ожидание"),
        new("kernel32", "WaitForMultipleObjects", SdkWait, "разрешено, только ожидание"),

        new("user32", "SetWinEventHook", Foreground, "разрешено, пассивно"),
        new("user32", "UnhookWinEvent", Foreground, "разрешено, пассивно"),

        new("user32", "GetForegroundWindow", ForeignRead, "разрешено"),
        new("user32", "GetWindowThreadProcessId", ForeignRead, "разрешено"),
        new("user32", "GetClassName", ForeignRead, "разрешено"),
        new("user32", "GetWindowRect", ForeignRead, "разрешено"),
        new("user32", "GetWindow", ForeignRead, "разрешено"),
        new("user32", "IsWindow", ForeignRead, "разрешено"),
        new("user32", "IsWindowVisible", ForeignRead, "разрешено"),
        new("user32", "IsIconic", ForeignRead, "разрешено"),

        new("dwmapi", "DwmGetWindowAttribute", "видимые границы окна; чужие окна, только чтение", "разрешено"),

        new("user32", "GetWindowLong", OwnOverlay, "разрешено"),
        new("user32", "SetWindowLong", OwnOverlay, "разрешено"),
        new("user32", "SetWindowPos", OwnOverlay, "разрешено"),

        new("user32", "RegisterHotKey", Hotkeys, "разрешено"),
        new("user32", "UnregisterHotKey", Hotkeys, "разрешено"),

        new("user32", "GetCursorPos", "изменение размера оверлея мышью", "разрешено"),
        new("user32", "DestroyIcon", "освобождение HICON трея; своя иконка", "разрешено"),
        new("shell32", "SHFileOperation", "удаление своих записей в Корзину (FO_DELETE + FOF_ALLOWUNDO); свои файлы", "разрешено"),
        new("wintrust", "WinVerifyTrust", "проверка подписи загруженного обновления; свой файл", "разрешено"),
    ];

    public static string Key(string dll, string entryPoint) => NormalizeDll(dll) + "!" + entryPoint;

    /// <summary>"USER32.DLL" → "user32".</summary>
    public static string NormalizeDll(string dll)
    {
        string d = dll.Trim().ToLowerInvariant();
        return d.EndsWith(".dll", StringComparison.Ordinal) ? d[..^4] : d;
    }

    /// <summary>Every method with <see cref="MethodAttributes.PinvokeImpl"/> in <paramref name="assembly"/>.</summary>
    public static IReadOnlyList<PInvokeImport> Inventory(Assembly assembly)
    {
        const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance |
                                 BindingFlags.Static | BindingFlags.DeclaredOnly;
        var found = new List<PInvokeImport>();
        foreach (Type t in assembly.GetTypes())
        {
            foreach (MethodInfo m in t.GetMethods(all))
            {
                if (!IlScanner.IsPInvoke(m)) continue;
                var import = m.GetCustomAttribute<System.Runtime.InteropServices.DllImportAttribute>()
                             ?? throw new InvalidOperationException($"{t.FullName}.{m.Name}: P/Invoke without DllImport metadata");
                found.Add(new PInvokeImport(NormalizeDll(import.Value), IlScanner.EntryPoint(m), $"{t.FullName}.{m.Name}"));
            }
        }
        return found;
    }

    /// <summary>
    /// Multiset difference between declared imports and the allowlist. Empty means equal. Reports imports not in the
    /// allowlist (or declared more often than listed) and allowlist entries with no import (or fewer than listed).
    /// </summary>
    public static IReadOnlyList<Finding> Compare(IEnumerable<PInvokeImport> actual, IEnumerable<PInvokeEntry> allowed)
    {
        var have = actual.GroupBy(a => a.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        var want = allowed.GroupBy(a => a.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        var findings = new List<Finding>();
        foreach ((string key, List<PInvokeImport> imports) in have)
        {
            int allowedCount = want.GetValueOrDefault(key);
            if (imports.Count > allowedCount)
                findings.Add(new Finding("C-01", key, allowedCount == 0
                    ? "P/Invoke not in the allowlist (02 §4.1): " + string.Join(", ", imports.Select(i => i.DeclaredAs))
                    : $"declared {imports.Count}× but allowlisted {allowedCount}×: " + string.Join(", ", imports.Select(i => i.DeclaredAs))));
        }
        foreach ((string key, int count) in want)
        {
            int declared = have.TryGetValue(key, out var list) ? list.Count : 0;
            if (declared < count)
                findings.Add(new Finding("C-01", key, $"allowlisted {count}× but declared {declared}×: update the allowlist and 02 §4.1 together"));
        }
        return findings;
    }
}
