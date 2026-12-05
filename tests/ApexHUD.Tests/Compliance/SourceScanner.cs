using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using System.Text.RegularExpressions;

namespace ApexHUD.Tests.Compliance;

/// <summary>One violation found by the compliance gate (02 §7.1). <see cref="Check"/> is the gate ID (C-01…C-10).</summary>
internal sealed record Finding(string Check, string Where, string What)
{
    public override string ToString() => $"{Check} {Where}: {What}";
}

/// <summary>
/// A C# source file as the gate sees it. <see cref="Code"/> is the text with comments and preprocessor lines blanked
/// (string literals kept: a forbidden name inside a string, e.g. "IRSDK_BROADCASTMSG", still counts).
/// <see cref="Structure"/> additionally blanks the contents of string and char literals, so brackets and names inside
/// strings never confuse call parsing. Both keep the original length and line breaks: offsets map to lines.
/// </summary>
internal sealed class SourceFile
{
    public string RelativePath { get; }
    public string Text { get; }
    public string Code { get; }
    public string Structure { get; }

    private SourceFile(string relativePath, string text)
    {
        RelativePath = relativePath.Replace('\\', '/');
        Text = text;
        (Code, Structure) = CSharpMask.Mask(text);
    }

    /// <summary>For negative examples: a snippet the gate must reject, under a made-up path.</summary>
    public static SourceFile FromText(string relativePath, string text) => new(relativePath, text);

    public static SourceFile Load(string root, string fullPath) =>
        new(Path.GetRelativePath(root, fullPath), File.ReadAllText(fullPath));

    public int LineOf(int index)
    {
        int line = 1;
        for (int i = 0; i < index && i < Text.Length; i++)
            if (Text[i] == '\n') line++;
        return line;
    }

    public string At(int index) => $"{RelativePath}:{LineOf(index)}";
}

/// <summary>A call site found in source: where the name starts and the argument texts (from <see cref="SourceFile.Code"/>).</summary>
internal sealed record CallSite(int Index, IReadOnlyList<string> Args);

/// <summary>
/// The sources the gate scans: every *.cs under the repository root except tests/ (top level) and any .claude/, bin/
/// or obj/ directory at any depth (02 §4 method, AGENTS.md §8). Exclusion is decided on the path relative to the root,
/// so a checkout that itself lives under .claude/worktrees/ is still scanned.
/// </summary>
internal static class SourceScanner
{
    public static readonly IReadOnlyList<string> ExcludedDirectoryNames = [".claude", "bin", "obj", ".git", ".vs"];
    public const string ExcludedTopLevelDirectory = "tests";

    private static readonly Lazy<string> Root = new(FindRepoRoot);
    private static readonly Lazy<IReadOnlyList<SourceFile>> Sources = new(LoadAppSources);

    public static string RepoRoot => Root.Value;

    /// <summary>All scanned sources, loaded once per test run.</summary>
    public static IReadOnlyList<SourceFile> AppSources => Sources.Value;

    public static SourceFile Source(string relativePath) =>
        AppSources.SingleOrDefault(f => string.Equals(f.RelativePath, relativePath, StringComparison.OrdinalIgnoreCase))
        ?? throw new FileNotFoundException("Source not found by the gate scanner: " + relativePath);

    /// <summary>True when the gate must not scan this path (relative to the repository root, either slash).</summary>
    public static bool IsExcluded(string relativePath)
    {
        string[] parts = relativePath.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return true;
        if (parts.Length > 1 && string.Equals(parts[0], ExcludedTopLevelDirectory, StringComparison.OrdinalIgnoreCase)) return true;
        for (int i = 0; i < parts.Length - 1; i++) // directories only, not the file name
            if (ExcludedDirectoryNames.Contains(parts[i], StringComparer.OrdinalIgnoreCase)) return true;
        return false;
    }

    private static string FindRepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "ApexHUD.sln")) && File.Exists(Path.Combine(dir.FullName, "ApexHUD.csproj")))
                return dir.FullName;
        }
        // A gate that cannot see the sources must fail, never pass silently
        throw new InvalidOperationException("Compliance gate: repository root (ApexHUD.sln + ApexHUD.csproj) not found above " + AppContext.BaseDirectory);
    }

    private static IReadOnlyList<SourceFile> LoadAppSources()
    {
        string root = RepoRoot;
        var files = new List<SourceFile>();
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            string dir = pending.Pop();
            foreach (string sub in Directory.EnumerateDirectories(dir))
            {
                // Directories are pruned here so a main checkout never walks into .claude/worktrees copies
                if (!IsExcluded(Path.GetRelativePath(root, Path.Combine(sub, "x.cs")))) pending.Push(sub);
            }
            foreach (string file in Directory.EnumerateFiles(dir, "*.cs"))
            {
                if (!IsExcluded(Path.GetRelativePath(root, file))) files.Add(SourceFile.Load(root, file));
            }
        }
        files.Sort((a, b) => string.CompareOrdinal(a.RelativePath, b.RelativePath));
        return files;
    }

    /// <summary>
    /// Call sites of <paramref name="name"/> (a regex matched on <see cref="SourceFile.Structure"/>, so names inside
    /// strings and comments are ignored) that are followed by an argument list. Extern declarations are skipped;
    /// any other declaration with that name is reported as a call (conservative).
    /// </summary>
    public static IReadOnlyList<CallSite> FindCalls(SourceFile f, Regex name)
    {
        var calls = new List<CallSite>();
        string s = f.Structure;
        foreach (Match m in name.Matches(s))
        {
            int p = m.Index + m.Length;
            while (p < s.Length && char.IsWhiteSpace(s[p])) p++;
            if (p >= s.Length || s[p] != '(') continue;
            if (IsExternDeclaration(s, m.Index)) continue;
            calls.Add(new CallSite(m.Index, SplitArgs(f, p)));
        }
        return calls;
    }

    private static bool IsExternDeclaration(string structure, int index)
    {
        int start = structure.LastIndexOfAny([';', '{', '}'], Math.Max(0, index - 1));
        string head = structure.Substring(start + 1, index - start - 1);
        return Regex.IsMatch(head, @"\bextern\b");
    }

    /// <summary>Top-level arguments of the list that opens at <paramref name="open"/>, trimmed, whitespace collapsed.</summary>
    private static IReadOnlyList<string> SplitArgs(SourceFile f, int open)
    {
        string s = f.Structure;
        var args = new List<string>();
        int depth = 0, argStart = open + 1;
        for (int i = open; i < s.Length; i++)
        {
            char c = s[i];
            if (c is '(' or '[' or '{') depth++;
            else if (c is ')' or ']' or '}')
            {
                depth--;
                if (depth == 0)
                {
                    string last = Normalize(f.Code.Substring(argStart, i - argStart));
                    if (last.Length > 0 || args.Count > 0) args.Add(last);
                    return args;
                }
            }
            else if (c == ',' && depth == 1)
            {
                args.Add(Normalize(f.Code.Substring(argStart, i - argStart)));
                argStart = i + 1;
            }
        }
        args.Add(Normalize(f.Code.Substring(argStart)));
        return args;
    }

    private static string Normalize(string arg) => Regex.Replace(arg, @"\s+", " ").Trim();
}

/// <summary>
/// Blanks comments and preprocessor lines (→ Code), then also string/char literal contents (→ Structure).
/// Handles regular, verbatim, interpolated (holes are code) and raw string literals, and char literals.
/// </summary>
internal static class CSharpMask
{
    public static (string Code, string Structure) Mask(string text)
    {
        char[] code = text.ToCharArray();
        char[] structure = text.ToCharArray();
        int i = 0;
        LexCode(text, ref i, code, structure, stopAtUnmatchedBrace: false);
        return (new string(code), new string(structure));
    }

    private static void Blank(char[] a, int from, int to)
    {
        for (int k = Math.Max(0, from); k < to && k < a.Length; k++)
            if (a[k] != '\n' && a[k] != '\r') a[k] = ' ';
    }

    private static void LexCode(string s, ref int i, char[] code, char[] st, bool stopAtUnmatchedBrace)
    {
        int depth = 0;
        bool lineStart = i == 0;
        while (i < s.Length)
        {
            char c = s[i];
            if (c == '\n') { lineStart = true; i++; continue; }
            if (lineStart && (c == ' ' || c == '\t' || c == '\r')) { i++; continue; }
            if (lineStart && c == '#' && !stopAtUnmatchedBrace)
            {
                int e = s.IndexOf('\n', i);
                if (e < 0) e = s.Length;
                Blank(code, i, e); Blank(st, i, e);
                i = e;
                continue;
            }
            lineStart = false;
            char next = i + 1 < s.Length ? s[i + 1] : '\0';
            if (c == '/' && next == '/')
            {
                int e = s.IndexOf('\n', i);
                if (e < 0) e = s.Length;
                Blank(code, i, e); Blank(st, i, e);
                i = e;
                continue;
            }
            if (c == '/' && next == '*')
            {
                int e = s.IndexOf("*/", i + 2, StringComparison.Ordinal);
                e = e < 0 ? s.Length : e + 2;
                Blank(code, i, e); Blank(st, i, e);
                i = e;
                continue;
            }
            if (c == '\'') { LexChar(s, ref i, st); continue; }
            if ((c == '"' || c == '$' || c == '@') && TryLexString(s, ref i, code, st)) continue;
            if (stopAtUnmatchedBrace)
            {
                if (c == '{') depth++;
                else if (c == '}')
                {
                    if (depth == 0) return; // i stays on the hole's closing brace
                    depth--;
                }
            }
            i++;
        }
    }

    private static void LexChar(string s, ref int i, char[] st)
    {
        int k = i + 1;
        if (k < s.Length && s[k] == '\\') k += 2;
        else k += 1;
        while (k < s.Length && s[k] != '\'' && s[k] != '\n') k++;
        Blank(st, i + 1, k);
        i = Math.Min(s.Length, k + 1);
    }

    private static bool TryLexString(string s, ref int i, char[] code, char[] st)
    {
        int j = i, dollars = 0;
        bool verbatim = false;
        while (j < s.Length && (s[j] == '$' || s[j] == '@'))
        {
            if (s[j] == '$') dollars++;
            else if (verbatim) return false;
            else verbatim = true;
            j++;
        }
        if (j >= s.Length || s[j] != '"') return false;

        int quotes = 0;
        while (j + quotes < s.Length && s[j + quotes] == '"') quotes++;
        if (quotes >= 3 && !verbatim)
        {
            // Raw string literal: ends at the same run of quotes. Interpolation holes in raw strings stay masked as
            // string content — none of the gate's names are expected inside them.
            int contentStart = j + quotes;
            int end = s.IndexOf(new string('"', quotes), contentStart, StringComparison.Ordinal);
            if (end < 0) end = s.Length;
            Blank(st, contentStart, end);
            i = Math.Min(s.Length, end + quotes);
            return true;
        }

        int k = j + 1;
        while (k < s.Length)
        {
            char ch = s[k];
            if (!verbatim && ch == '\\') { Blank(st, k, k + 2); k += 2; continue; }
            if (ch == '"')
            {
                if (verbatim && k + 1 < s.Length && s[k + 1] == '"') { Blank(st, k, k + 2); k += 2; continue; }
                break;
            }
            if (dollars > 0 && ch == '{')
            {
                if (k + 1 < s.Length && s[k + 1] == '{') { Blank(st, k, k + 2); k += 2; continue; }
                k++;
                LexCode(s, ref k, code, st, stopAtUnmatchedBrace: true);
                k++; // the hole's closing brace
                continue;
            }
            if (!verbatim && ch == '\n') break; // unterminated: stop at the line end
            Blank(st, k, k + 1);
            k++;
        }
        i = Math.Min(s.Length, k + 1);
        return true;
    }
}

/// <summary>A method body reference found in compiled IL: who (normalized caller) uses which method.</summary>
internal sealed record IlUse(string CallerType, string CallerMethod, MethodBase Callee)
{
    public string Caller => CallerType + "." + CallerMethod;
}

/// <summary>
/// Reads the IL of compiled methods and reports every method operand (call, callvirt, newobj, ldftn, ldvirtftn, jmp).
/// Callers inside compiler-generated code (lambdas, local functions, async/iterator state machines) are mapped back
/// to the user-written type and method, so "only called from X" checks see through them.
/// </summary>
internal static class IlScanner
{
    private const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance |
                                     BindingFlags.Static | BindingFlags.DeclaredOnly;

    private static readonly OpCode?[] OneByte = new OpCode?[256];
    private static readonly OpCode?[] TwoByte = new OpCode?[256];

    static IlScanner()
    {
        foreach (FieldInfo f in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
        {
            if (f.GetValue(null) is not OpCode op) continue;
            ushort v = unchecked((ushort)op.Value);
            if (op.Size == 1) OneByte[v] = op;
            else TwoByte[v & 0xFF] = op;
        }
    }

    /// <summary>A type and all types nested in it (including compiler-generated ones).</summary>
    public static IEnumerable<Type> WithNested(Type t)
    {
        yield return t;
        foreach (Type n in t.GetNestedTypes(All))
            foreach (Type x in WithNested(n)) yield return x;
    }

    /// <summary>All method uses in <paramref name="types"/>. IL that cannot be decoded or a token that cannot be
    /// resolved goes to <paramref name="problems"/>: the gate must treat that as a failure, not as "nothing found".</summary>
    public static List<IlUse> Uses(IEnumerable<Type> types, List<string> problems)
    {
        var uses = new List<IlUse>();
        foreach (Type type in types)
        {
            IEnumerable<MethodBase> methods = type.GetMethods(All).Cast<MethodBase>().Concat(type.GetConstructors(All));
            foreach (MethodBase m in methods)
            {
                byte[]? il;
                try { il = m.GetMethodBody()?.GetILAsByteArray(); }
                catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or BadImageFormatException)
                {
                    problems.Add($"{type.FullName}.{m.Name}: IL not readable ({ex.GetType().Name})");
                    continue;
                }
                if (il == null) continue;
                Decode(m, il, uses, problems);
            }
        }
        return uses;
    }

    private static void Decode(MethodBase m, byte[] il, List<IlUse> uses, List<string> problems)
    {
        Type[]? typeArgs = m.DeclaringType is { IsGenericType: true } t ? t.GetGenericArguments() : null;
        Type[]? methodArgs = m is MethodInfo { IsGenericMethod: true } ? m.GetGenericArguments() : null;
        (string callerType, string callerMethod) = Caller(m);
        int pos = 0;
        while (pos < il.Length)
        {
            OpCode? op = il[pos] == 0xFE && pos + 1 < il.Length ? TwoByte[il[pos + 1]] : OneByte[il[pos]];
            if (op == null)
            {
                problems.Add($"{callerType}.{callerMethod}: unknown opcode 0x{il[pos]:X2} at IL_{pos:X4}");
                return;
            }
            pos += op.Value.Size;
            int size = OperandSize(op.Value.OperandType, il, pos);
            if (op.Value.OperandType == OperandType.InlineMethod)
            {
                int token = BitConverter.ToInt32(il, pos);
                try
                {
                    MethodBase? callee = m.Module.ResolveMethod(token, typeArgs, methodArgs);
                    if (callee != null) uses.Add(new IlUse(callerType, callerMethod, callee));
                }
                catch (Exception ex) when (ex is ArgumentException or BadImageFormatException or TypeLoadException or MissingMethodException)
                {
                    problems.Add($"{callerType}.{callerMethod}: method token 0x{token:X8} not resolved ({ex.GetType().Name})");
                }
            }
            pos += size;
        }
    }

    private static int OperandSize(OperandType t, byte[] il, int pos) => t switch
    {
        OperandType.InlineNone => 0,
        OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
        OperandType.InlineVar => 2,
        OperandType.InlineI8 or OperandType.InlineR => 8,
        OperandType.InlineSwitch => 4 + 4 * BitConverter.ToInt32(il, pos),
        _ => 4, // InlineBrTarget, InlineField, InlineI, InlineMethod, InlineSig, InlineString, InlineTok, InlineType, ShortInlineR
    };

    private static bool IsGenerated(Type t) => t.Name.StartsWith('<');

    /// <summary>User-written declaring type (full name, '+' for nested) and method name behind <paramref name="m"/>.</summary>
    public static (string Type, string Method) Caller(MethodBase m)
    {
        string name = m.Name;
        Match lambda = Regex.Match(name, @"^<([^>]+)>[bg]__");
        if (lambda.Success) name = lambda.Groups[1].Value;
        Type? t = m.DeclaringType;
        while (t != null && IsGenerated(t))
        {
            Match machine = Regex.Match(t.Name, @"^<([^>]+)>d__");
            if (machine.Success) name = machine.Groups[1].Value;
            t = t.DeclaringType;
        }
        return (t?.FullName ?? "<global>", name);
    }

    public static bool IsPInvoke(MethodBase m) => (m.Attributes & MethodAttributes.PinvokeImpl) != 0;

    /// <summary>The native entry point of a P/Invoke method: DllImport EntryPoint, else the method name.</summary>
    public static string EntryPoint(MethodBase m) =>
        m.GetCustomAttribute<System.Runtime.InteropServices.DllImportAttribute>()?.EntryPoint is { Length: > 0 } e ? e : m.Name;
}
