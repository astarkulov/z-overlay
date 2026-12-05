using System;
using System.Collections.Concurrent;
using System.IO;
using System.Text;

namespace ApexHUD.Core.Diagnostics;

/// <summary>
/// Small thread-safe file logger (%AppData%\ApexHUD\apexhud.log, rotated at 2 MB).
/// Repeated identical messages are rate-limited so a per-frame failure cannot flood the disk during a race.
/// Never logs personal data beyond what the user sees on screen; no secrets exist in this app.
/// </summary>
public static class Log
{
    private static readonly object Gate = new();
    private static readonly ConcurrentDictionary<string, (DateTime LastUtc, int Suppressed)> RateLimit = new();
    private const long MaxBytes = 2 * 1024 * 1024;

    /// <summary>Set to null to disable file output (tests). Defaults to %AppData%\ApexHUD\apexhud.log.</summary>
    public static string? FilePath { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ApexHUD", "apexhud.log");

    /// <summary>Optional sink (diagnostics UI / tests).</summary>
    public static event Action<string>? MessageLogged;

    public static int ErrorCount { get; private set; }
    public static int WarningCount { get; private set; }

    public static void Info(string area, string message) => Write("INFO", area, message, rateLimitSeconds: 0);
    public static void Warn(string area, string message, double rateLimitSeconds = 30) { WarningCount++; Write("WARN", area, message, rateLimitSeconds); }
    public static void Error(string area, string message, Exception? ex = null, double rateLimitSeconds = 30)
    {
        ErrorCount++;
        Write("ERROR", area, ex == null ? message : $"{message}: {ex}", rateLimitSeconds, key: area + message + ex?.GetType().Name);
    }

    private static void Write(string level, string area, string message, double rateLimitSeconds, string? key = null)
    {
        var now = DateTime.UtcNow;
        string suffix = "";
        if (rateLimitSeconds > 0)
        {
            key ??= level + area + message;
            if (RateLimit.TryGetValue(key, out var st) && (now - st.LastUtc).TotalSeconds < rateLimitSeconds)
            {
                RateLimit[key] = (st.LastUtc, st.Suppressed + 1);
                return;
            }
            if (st.Suppressed > 0) suffix = $" (+{st.Suppressed} identical suppressed)";
            RateLimit[key] = (now, 0);
        }

        string line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {level,-5} {area}: {message}{suffix}";
        MessageLogged?.Invoke(line);

        var path = FilePath;
        if (string.IsNullOrEmpty(path)) return;
        lock (Gate)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var fi = new FileInfo(path);
                if (fi.Exists && fi.Length > MaxBytes)
                {
                    string old = path + ".1";
                    File.Move(path, old, overwrite: true);
                }
                File.AppendAllText(path, line + Environment.NewLine, Encoding.UTF8);
            }
            catch (IOException)
            {
                // Disk full / file locked: logging must never take the overlay down. Nothing else to do here.
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }
}
