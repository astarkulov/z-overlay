using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace ApexHUD.Core.Diagnostics;

/// <summary>
/// Small thread-safe file logger (%AppData%\ApexHUD\apexhud.log, rotated at 2 MB to apexhud.log.1).
/// <list type="bullet">
/// <item>Lines carry a timestamp, a level (INFO / WARN / ERROR) and an area (category).</item>
/// <item>Repeats are rate-limited at every level: messages that differ only in their numbers count as the same
/// message, so a per-frame failure (60 per second) writes one line per window plus "(+N similar suppressed)".
/// The table of recent messages is bounded.</item>
/// <item>The user's profile path (which contains the Windows user name) is written as %USERPROFILE%, so a log can be
/// shared. Driver names never reach the log.</item>
/// <item>Logging never throws; failed writes are counted (<see cref="WriteFailures"/>).</item>
/// </list>
/// </summary>
public static class Log
{
    private const long MaxBytes = 2 * 1024 * 1024;
    private const int MaxRateKeys = 512;
    private const int TailLines = 200;
    private static readonly object Gate = new();
    private struct RateEntry
    {
        public long LastMs;
        public long WindowMs;
        public int Suppressed;
    }

    private static readonly Dictionary<string, RateEntry> RateLimit = new(StringComparer.Ordinal);
    private static readonly Queue<string> Tail = new();
    private static readonly Regex Digits = new(@"\d+", RegexOptions.CultureInvariant);
    private static readonly Regex UsersPath = new(@"(?i)([A-Z]:)?[\\/]Users[\\/][^\\/:*?""<>|\r\n]+", RegexOptions.CultureInvariant);
    private static readonly string Profile = SafeProfile();
    private static int _errors, _warnings, _writeFailures;

    /// <summary>Set to null to disable file output (tests). Defaults to %AppData%\ApexHUD\apexhud.log.</summary>
    public static string? FilePath { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ApexHUD", "apexhud.log");

    /// <summary>Optional sink (diagnostics UI / tests). Receives the sanitized line.</summary>
    public static event Action<string>? MessageLogged;

    public static int ErrorCount => Volatile.Read(ref _errors);
    public static int WarningCount => Volatile.Read(ref _warnings);
    /// <summary>Lines that could not be written to the file (disk full, file locked).</summary>
    public static int WriteFailures => Volatile.Read(ref _writeFailures);

    public static void Info(string area, string message, double rateLimitSeconds = 10) =>
        Write("INFO", area, message, rateLimitSeconds, null);

    public static void Warn(string area, string message, double rateLimitSeconds = 30)
    {
        Interlocked.Increment(ref _warnings);
        Write("WARN", area, message, rateLimitSeconds, null);
    }

    public static void Error(string area, string message, Exception? ex = null, double rateLimitSeconds = 30)
    {
        Interlocked.Increment(ref _errors);
        Write("ERROR", area, ex == null ? message : $"{message}: {ex}", rateLimitSeconds, "ERROR|" + area + "|" + message + "|" + ex?.GetType().Name);
    }

    /// <summary>The last lines logged (sanitized), oldest first.</summary>
    public static string[] RecentLines()
    {
        lock (Gate) return Tail.ToArray();
    }

    /// <summary>Replaces user profile paths ("C:\Users\name\…") with %USERPROFILE% / "\Users\&lt;user&gt;".</summary>
    public static string Sanitize(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        if (Profile.Length > 3) text = text.Replace(Profile, "%USERPROFILE%", StringComparison.OrdinalIgnoreCase);
        return UsersPath.Replace(text, m => (m.Groups[1].Success ? m.Groups[1].Value : "") + "\\Users\\<user>");
    }

    private static string SafeProfile()
    {
        try { return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile).TrimEnd('\\', '/'); }
        catch (PlatformNotSupportedException) { return ""; }
    }

    private static void Write(string level, string area, string message, double rateLimitSeconds, string? key)
    {
        message = Sanitize(message);
        long nowMs = Environment.TickCount64;
        string suffix = "";
        lock (Gate)
        {
            if (rateLimitSeconds > 0)
            {
                key ??= level + "|" + area + "|" + Digits.Replace(message.Length > 300 ? message[..300] : message, "#");
                long windowMs = (long)Math.Ceiling(rateLimitSeconds * 1000);
                if (RateLimit.TryGetValue(key, out var st) && nowMs - st.LastMs < windowMs)
                {
                    st.Suppressed++;
                    RateLimit[key] = st;
                    return;
                }
                if (st.Suppressed > 0) suffix = $" (+{st.Suppressed} similar suppressed)";
                if (RateLimit.Count >= MaxRateKeys && !RateLimit.ContainsKey(key)) PruneRateLimit(nowMs);
                RateLimit[key] = new RateEntry { LastMs = nowMs, WindowMs = windowMs };
            }
        }

        string line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {level,-5} {area}: {message}{suffix}";
        lock (Gate)
        {
            Tail.Enqueue(line);
            while (Tail.Count > TailLines) Tail.Dequeue();
        }
        try { MessageLogged?.Invoke(line); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Interlocked.Increment(ref _writeFailures); // a faulty sink must not break logging
        }

        var path = FilePath;
        if (string.IsNullOrEmpty(path)) return;
        lock (Gate)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var fi = new FileInfo(path);
                if (fi.Exists && fi.Length > MaxBytes) File.Move(path, path + ".1", overwrite: true);
                File.AppendAllText(path, line + Environment.NewLine, Encoding.UTF8);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Disk full / file locked: logging must never take the overlay down; counted for diagnostics
                Interlocked.Increment(ref _writeFailures);
            }
        }
    }

    /// <summary>
    /// Keeps the table bounded without losing pending "(+N similar suppressed)" counts while it can: entries whose
    /// window ended with nothing suppressed go first (they carry no information); if a flood of distinct messages
    /// still fills the table, the oldest entries go, those without suppressed repeats first.
    /// </summary>
    private static void PruneRateLimit(long nowMs)
    {
        var drop = new List<string>();
        foreach (var kv in RateLimit)
            if (kv.Value.Suppressed == 0 && nowMs - kv.Value.LastMs >= kv.Value.WindowMs) drop.Add(kv.Key);
        foreach (var k in drop) RateLimit.Remove(k);
        if (RateLimit.Count < MaxRateKeys) return;

        var oldest = RateLimit
            .OrderBy(kv => kv.Value.Suppressed > 0)
            .ThenBy(kv => kv.Value.LastMs)
            .Take(RateLimit.Count - MaxRateKeys / 2)
            .Select(kv => kv.Key)
            .ToList();
        foreach (var k in oldest) RateLimit.Remove(k);
    }

    /// <summary>Entries in the rate-limit table (tests: it must stay bounded).</summary>
    internal static int RateLimitEntries
    {
        get { lock (Gate) return RateLimit.Count; }
    }

    /// <summary>Forgets rate-limit history (tests).</summary>
    internal static void ResetForTests()
    {
        lock (Gate)
        {
            RateLimit.Clear();
            Tail.Clear();
        }
    }
}
