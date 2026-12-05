using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace ApexHUD.Core.Telemetry.Replay;

/// <summary>
/// Copies a recording for sharing (bug reports, diagnostics) with the personal data in SessionInfo replaced:
/// driver and team names, abbreviations and initials become "Driver N" / "Team N", member / team / club IDs become
/// stable fake numbers, setup file names, paint scheme strings and team radio channel names are cleared, and the
/// session / subsession / league IDs that would lead to the official results page are zeroed.
/// The replacement is consistent within the file (the same person is the same "Driver N" in every SessionInfo
/// version), so the copy replays through the pipeline exactly like the original: frames are copied byte for byte.
/// Telemetry variables hold no names. What stays: track, cars, classes, iRating / licence values, car numbers.
/// </summary>
public static class RecordingAnonymizer
{
    /// <summary>Where the copy was written (a free name next to the requested one if that was taken) and its metadata.</summary>
    public sealed record ExportResult(string Path, RecordingMeta Meta);

    private static readonly Regex Line = new(
        @"^(?<pre>[ \t]*(?:-[ \t]+)?)(?<key>[A-Za-z_][A-Za-z0-9_]*):(?<sp>[ \t]*)(?<val>.*?)[ \t]*$",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    /// <summary>Consistent pseudonyms for one export.</summary>
    public sealed class Pseudonyms
    {
        private readonly Dictionary<(string Kind, string Value), string> _map = new();
        private readonly Dictionary<string, int> _next = new();

        public string Get(string kind, string value, Func<int, string> make)
        {
            if (_map.TryGetValue((kind, value), out var s)) return s;
            int n = _next.TryGetValue(kind, out int k) ? k + 1 : 1;
            _next[kind] = n;
            return _map[(kind, value)] = make(n);
        }
    }

    /// <summary>Returns <paramref name="yaml"/> with every personal value replaced (line based, structure untouched).</summary>
    public static string ScrubYaml(string yaml, Pseudonyms map)
    {
        var sb = new StringBuilder(yaml.Length + 256);
        int start = 0;
        while (start <= yaml.Length)
        {
            int nl = yaml.IndexOf('\n', start);
            int end = nl < 0 ? yaml.Length : nl;
            int lineEnd = end > start && yaml[end - 1] == '\r' ? end - 1 : end;
            string line = yaml.Substring(start, lineEnd - start);
            sb.Append(ScrubLine(line, map));
            sb.Append(yaml, lineEnd, end - lineEnd); // keep "\r"
            if (nl < 0) break;
            sb.Append('\n');
            start = nl + 1;
        }
        return sb.ToString();
    }

    private static string ScrubLine(string line, Pseudonyms map)
    {
        if (line.IndexOf(':') < 0) return line;
        Match m;
        try { m = Line.Match(line); }
        catch (RegexMatchTimeoutException) { return ""; } // never let an odd line through unscrubbed
        if (!m.Success) return line;
        string key = m.Groups["key"].Value;
        string raw = m.Groups["val"].Value;
        string val = Unquote(raw);
        string? repl = key switch
        {
            "UserName" => val == "Pace Car" || val.Length == 0 ? null : map.Get("driver", val, n => $"Driver {n}"),
            "AbbrevName" => val.Length == 0 ? null : map.Get("abbrev", val, n => $"Driver {n}"),
            "Initials" => val.Length == 0 ? null : map.Get("initials", val, n => $"D{n}"),
            "TeamName" => val == "Pace Car" || val.Length == 0 ? null : map.Get("team", val, n => $"Team {n}"),
            "UserID" or "DriverUserID" => Id(map, "user", val, 900_000_000),
            "TeamID" => Id(map, "team", val, 910_000_000),
            "ClubID" => Id(map, "club", val, 9_000),
            "ClubName" => val.Length == 0 ? null : map.Get("club", val, n => $"Club {n}"),
            "SessionID" or "SubSessionID" or "LeagueID" or "HostID" => val == "0" || val.Length == 0 ? null : "0",
            "DriverSetupName" => val.Length == 0 ? null : "setup.sto",
            "CarDesignStr" or "HelmetDesignStr" or "SuitDesignStr" or "CarNumberDesignStr" => val.Length == 0 ? null : "\"\"",
            "FrequencyName" => val.Length == 0 || val.StartsWith('@') ? null : map.Get("radio", val, n => $"Channel {n}"),
            _ => null
        };
        return repl == null ? line : m.Groups["pre"].Value + key + ":" + (m.Groups["sp"].Length > 0 ? m.Groups["sp"].Value : " ") + repl;
    }

    /// <summary>Real member IDs become stable fake ones; 0 / -1 (none, pace car) stay.</summary>
    private static string? Id(Pseudonyms map, string kind, string val, int baseId)
    {
        if (!long.TryParse(val, out long id) || id <= 0) return null;
        return map.Get(kind, val, n => (baseId + n).ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    private static string Unquote(string v) =>
        v.Length >= 2 && ((v[0] == '"' && v[^1] == '"') || (v[0] == '\'' && v[^1] == '\'')) ? v[1..^1] : v;

    /// <summary>
    /// Writes an anonymized copy of <paramref name="source"/> to <paramref name="destination"/> (via ".part", never
    /// over an existing file: a taken name becomes "name (2).ahtel"). A damaged source is copied up to the damage.
    /// Throws on IO errors / cancellation (nothing is left behind then).
    /// </summary>
    public static ExportResult Export(string source, string destination, CancellationToken token = default)
    {
        using var r = RecordingReader.Open(source);
        var map = new Pseudonyms();
        using var w = RecordingFileWriter.CreateUnique(destination);
        var clock = new PlayClock();
        long frames = 0;
        double last = 0;
        bool complete = false;
        string reason = "";
        try
        {
            bool done = false;
            while (!done)
            {
                if ((frames & 1023) == 0) token.ThrowIfCancellationRequested();
                switch (r.Next())
                {
                    case RecordKind.Layout:
                        w.WriteLayout(r.Layout!);
                        break;
                    case RecordKind.Yaml:
                        if (!w.WriteYaml(r.YamlVersion, ScrubYaml(r.Yaml, map)))
                            throw new InvalidOperationException("SessionInfo too large after anonymizing");
                        break;
                    case RecordKind.Frame:
                        w.WriteFrame(r.Tick, r.Seconds, r.FrameData.AsSpan(0, r.FrameLength));
                        last = clock.Next(r.Seconds);
                        frames++;
                        break;
                    case RecordKind.Gap:
                        w.WriteGap(r.GapFrames);
                        break;
                    case RecordKind.End:
                        complete = true;
                        done = true;
                        break;
                    case RecordKind.Truncated:
                        reason = "the original was not finished";
                        done = true;
                        break;
                }
            }
        }
        catch (InvalidDataException ex)
        {
            reason = $"the original is damaged after {frames} frames ({ex.Message})";
        }

        string final = w.Finish();
        var meta = new RecordingMeta
        {
            FormatVersion = RecordingFormat.Version,
            AppVersion = Updates.UpdateService.CurrentVersionString,
            DurationSeconds = last,
            Frames = frames,
            DroppedFrames = w.GapFrames,
            Complete = complete,
            EndReason = reason,
            Track = RecordingMeta.TryRead(source)?.Track ?? "",
            Anonymized = true
        };
        meta.Write(final);
        return new ExportResult(final, meta);
    }
}
