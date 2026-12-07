using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using ApexHUD.Core.RaceControl;
using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.RaceControl.History;
using ApexHUD.Core.RaceControl.Storage;
using ApexHUD.Core.RaceControl.Strategy;
using ApexHUD.Core.Settings;
using ApexHUD.Core.Telemetry;
using ApexHUD.Core.Telemetry.Replay;
using ApexHUD.Core.Telemetry.Sdk;

namespace ApexHUD.Core.Diagnostics;

/// <summary>Process resource usage, sampled on demand (CPU is averaged since the previous sample).</summary>
public sealed class ProcessSampler
{
    private readonly Process _proc = Process.GetCurrentProcess();
    private TimeSpan _lastCpu;
    private long _lastTicks;

    public double CpuPercent { get; private set; } = double.NaN;
    public long WorkingSetBytes { get; private set; }
    public long PrivateBytes { get; private set; }
    public long ManagedBytes { get; private set; }
    public int Threads { get; private set; }
    public TimeSpan Uptime { get; private set; }

    public void Sample()
    {
        _proc.Refresh();
        long now = Stopwatch.GetTimestamp();
        TimeSpan cpu = _proc.TotalProcessorTime;
        if (_lastTicks != 0)
        {
            double wall = (now - _lastTicks) / (double)Stopwatch.Frequency;
            if (wall > 0) CpuPercent = (cpu - _lastCpu).TotalSeconds / wall / Environment.ProcessorCount * 100.0;
        }
        _lastCpu = cpu;
        _lastTicks = now;
        WorkingSetBytes = _proc.WorkingSet64;
        PrivateBytes = _proc.PrivateMemorySize64;
        ManagedBytes = GC.GetTotalMemory(false);
        Threads = _proc.Threads.Count;
        Uptime = DateTime.Now - _proc.StartTime;
    }
}

/// <summary>The last N samples of a latency in milliseconds: mean and maximum. UI thread only.</summary>
public sealed class LatencyWindow
{
    private readonly double[] _samples;
    private int _count, _next;

    public LatencyWindow(int capacity) => _samples = new double[Math.Max(1, capacity)];

    public int Count => _count;

    public void Add(double ms)
    {
        if (!double.IsFinite(ms)) return;
        _samples[_next] = ms;
        _next = (_next + 1) % _samples.Length;
        if (_count < _samples.Length) _count++;
    }

    /// <summary>(NaN, NaN) before the first sample.</summary>
    public (double Avg, double Max) Stats()
    {
        if (_count == 0) return (double.NaN, double.NaN);
        double sum = 0, max = double.MinValue;
        for (int i = 0; i < _count; i++)
        {
            sum += _samples[i];
            if (_samples[i] > max) max = _samples[i];
        }
        return (sum / _count, max);
    }
}

/// <summary>What the app knows besides the telemetry snapshot (UI side).</summary>
public sealed class DiagnosticContext
{
    public TelemetrySnapshot? Snapshot { get; init; }
    public double UiLatencyMsAvg { get; init; } = double.NaN;
    public double UiLatencyMsMax { get; init; } = double.NaN;
    public int OpenWindows { get; init; }
    public int VisibleWidgets { get; init; }
    public int EnabledWidgets { get; init; }
    /// <summary>Why every widget is hidden right now (null = they may show; single widgets can still hide themselves,
    /// e.g. outside the car or the radar on a clear track).</summary>
    public string? OverlaysHiddenReason { get; init; }
    public int Monitors { get; init; }
    public string ActiveProfile { get; init; } = "";
    /// <summary>"Record live telemetry" is on (the snapshot has no recorder while the source is not live iRacing).</summary>
    public bool RecordLiveEnabled { get; init; }
    public string? HotkeyProblem { get; init; }
    public ProcessSampler? Process { get; init; }
    /// <summary>Non-personal settings summary (no paths, no names).</summary>
    public IReadOnlyList<KeyValuePair<string, string>> Settings { get; init; } = Array.Empty<KeyValuePair<string, string>>();
    /// <summary>
    /// The Race Control section (INT-03, 01 §3.4): <see cref="RaceControlSampler.Sample"/> of the app's host. Null = the
    /// section is left out (the context was built without Race Control).
    /// </summary>
    public RaceControlDiagnostics? RaceControl { get; init; }
}

/// <summary>One history line (timeline) for the report: its space, status and size. No ids, no names.</summary>
public readonly record struct RaceControlLineDiagnostics(
    HistorySpace Space, TimelineStatus Status, RecordingState Recording, long Events, int Gaps);

/// <summary>
/// Race Control values for the diagnostics dashboard and the report (INT-03, 01 §3.4): states, counters and version
/// numbers only. It never holds a driver or team name, a user or team id, a SubSessionId, a race key, a timeline id or
/// a path (AGENTS.md §2, 06 §9: whatever leaves the machine is anonymous by default). Built on the UI thread from what
/// the Race Control threads already published (<see cref="From"/>): no IO, no locks the telemetry thread could wait on
/// (the channel state is a seqlock read, 05 §7.1).
/// </summary>
public sealed record RaceControlDiagnostics
{
    // ---- host (05 §2, INT-01)
    public bool Collecting { get; init; }
    public bool WindowOpen { get; init; }
    public HistoryRecordingMode RecordingRequested { get; init; }
    public long SessionsStarted { get; init; }
    public long SessionsStopped { get; init; }
    public long ComposeFaults { get; init; }
    /// <summary>Number of the latest composed frame (0 = none yet or collection stopped).</summary>
    public long LastFrameSeq { get; init; }

    // ---- history (null / zero while not collecting)
    public bool HistoryRunning { get; init; }
    /// <summary>"История остановлена" after an exception until the restart (05 §13).</summary>
    public bool HistoryStopped { get; init; }
    public HistorySpace Space { get; init; }
    public TimelineStatus TimelineStatus { get; init; }
    public IncompleteReason IncompleteReason { get; init; }
    public bool ContinuityNotGuaranteed { get; init; }
    public RecordingState Recording { get; init; }
    public MemoryOnlyReason MemoryOnlyReason { get; init; }
    public bool Recovered { get; init; }
    /// <summary>Highest Seq confirmed on disk (0 = none).</summary>
    public long DurableSeq { get; init; }
    public long LastSeq { get; init; }
    public HistoryCounters Counters { get; init; }
    public IReadOnlyList<RaceControlLineDiagnostics> Lines { get; init; } = Array.Empty<RaceControlLineDiagnostics>();
    /// <summary>Gaps of the current line caused by channel overflow (05 §7.1) and the drafts they lost.</summary>
    public int OverflowGaps { get; init; }
    public ulong OverflowDropped { get; init; }
    /// <summary>Gaps of the current line from an ExtractorSeq jump without a marker (05 §7.1).</summary>
    public int SeqJumpGaps { get; init; }
    /// <summary>All other gaps of the current line (source lost, reconnect, late join…).</summary>
    public int OtherGaps { get; init; }
    public HistoryEngineDiagnostics? Engine { get; init; }
    /// <summary>Events the history thread applied since this collection started (monotonic per collection).</summary>
    public long EventsTotal { get; init; }
    /// <summary>Events per second between the last two samples (<see cref="RaceControlSampler"/>); NaN = not known yet.</summary>
    public double EventsPerSecond { get; init; } = double.NaN;
    /// <summary>Length of the window <see cref="EventsPerSecond"/> was measured over, seconds; NaN with it.</summary>
    public double RateWindowSeconds { get; init; } = double.NaN;

    // ---- channel (05 §7.1, §7.5); null when the channel was not given
    public RaceEventChannelState? Channel { get; init; }

    // ---- strategy (05 §8)
    public bool HasStrategy { get; init; }
    public int StrategyStarted { get; init; }
    public int StrategyPublished { get; init; }
    public int StrategyCancelled { get; init; }
    public int StrategyFailed { get; init; }
    public bool StrategyStale { get; init; }

    /// <summary>
    /// Duration of a strategy pass, ms, p50 / p99 of the last published passes (11 B-07,
    /// <see cref="StrategyEngine.PassTimes"/>). NaN = no data: no strategy, or no pass published yet.
    /// </summary>
    public double StrategyPassMsP50 { get; init; } = double.NaN;
    public double StrategyPassMsP99 { get; init; } = double.NaN;
    /// <summary>How many passes the percentiles are taken over (0 = no data).</summary>
    public int StrategyPassSamples { get; init; }
    /// <summary>
    /// Duration of one composition of the 4 Hz compositor, ms, p50 / p99 of the last frames
    /// (<see cref="RaceControlHost.ComposeTimes"/>). NaN = no data: no frame composed yet.
    /// </summary>
    public double ComposeMsP50 { get; init; } = double.NaN;
    public double ComposeMsP99 { get; init; } = double.NaN;
    /// <summary>How many frames the percentiles are taken over (0 = no data).</summary>
    public int ComposeSamples { get; init; }

    /// <summary>
    /// Reads what the host and its threads published (UI thread). <paramref name="channel"/> is the host's event channel
    /// (the app creates it; the host does not expose it) — null leaves the channel row without live values.
    /// </summary>
    public static RaceControlDiagnostics From(RaceControlHost host, IRaceEventChannel? channel = null)
    {
        ArgumentNullException.ThrowIfNull(host);
        var compose = host.ComposeTimes; // the percentiles are computed here, on the reader's thread
        var d = new RaceControlDiagnostics
        {
            Collecting = host.IsCollecting,
            WindowOpen = host.IsWindowOpen,
            RecordingRequested = host.HistoryRecording,
            SessionsStarted = host.SessionsStarted,
            SessionsStopped = host.SessionsStopped,
            ComposeFaults = host.ComposeFaults,
            LastFrameSeq = host.LatestFrame?.FrameSeq ?? 0,
            ComposeMsP50 = compose.P50Ms,
            ComposeMsP99 = compose.P99Ms,
            ComposeSamples = compose.Samples,
            Channel = channel?.State,
        };
        return WithViews(d, host.History, host.Strategy);
    }

    /// <summary>
    /// Adds what the published history and strategy views hold (the part of <see cref="From"/> after the host's own
    /// counters). Only spaces, statuses, reasons and counters are copied: the race key (SubSessionId, RecordingGroupId,
    /// ScenarioId), the session record, the identities and the timeline id are never read into the result. Tests drive it
    /// with views of any space (a Live key with a SubSessionId) without a running host.
    /// </summary>
    internal static RaceControlDiagnostics WithViews(RaceControlDiagnostics d, IHistoryView? historyView, IStrategyView? strategyView)
    {
        if (historyView is HistoryEngine history) d = WithHistory(d, history, history.Current, history.Timelines);
        else if (historyView is { } view) d = WithHistory(d, null, view.Current, ImmutableArray.Create(view.Current));
        if (strategyView is StrategyEngine strategy)
        {
            var passes = strategy.PassTimes; // the percentiles are computed here, on the reader's thread
            d = d with
            {
                HasStrategy = true,
                StrategyStarted = strategy.ComputationsStarted,
                StrategyPublished = strategy.SnapshotsPublished,
                StrategyCancelled = strategy.ComputationsCancelled,
                StrategyFailed = strategy.ComputationsFailed,
                StrategyStale = strategy.Current?.IsStale ?? false,
                StrategyPassMsP50 = passes.P50Ms,
                StrategyPassMsP99 = passes.P99Ms,
                StrategyPassSamples = passes.Samples,
            };
        }
        else if (strategyView is { } sv)
            d = d with { HasStrategy = true, StrategyStale = sv.Current?.IsStale ?? false };
        return d;
    }

    private static RaceControlDiagnostics WithHistory(RaceControlDiagnostics d, HistoryEngine? engine, RaceHistoryState current,
        ImmutableArray<RaceHistoryState> timelines)
    {
        int overflow = 0, jumps = 0, other = 0;
        ulong dropped = 0;
        foreach (var g in current.Gaps)
        {
            switch (g.Reason)
            {
                case GapReason.ChannelOverflow:
                    overflow++;
                    dropped = unchecked(dropped + g.Dropped);
                    break;
                case GapReason.ExtractorSeqJump:
                    jumps++;
                    break;
                default:
                    other++;
                    break;
            }
        }
        var lines = new List<RaceControlLineDiagnostics>(timelines.Length);
        foreach (var t in timelines)
        {
            if (t.Timeline.TimelineId == Guid.Empty) continue; // the placeholder before the first event
            lines.Add(new RaceControlLineDiagnostics(t.Timeline.Space, t.Timeline.Status, t.Runtime.Recording,
                t.Counters.EventsApplied, t.Gaps.Count));
        }
        var diag = engine?.Diagnostics;
        var runtime = current.Runtime;
        bool defined = current.Timeline.TimelineId != Guid.Empty;
        return d with
        {
            HistoryRunning = engine?.IsRunning ?? true,
            HistoryStopped = runtime.Stopped,
            Space = defined ? current.Timeline.Space : HistorySpace.Unknown,
            TimelineStatus = defined ? current.Timeline.Status : TimelineStatus.Unknown,
            IncompleteReason = current.Timeline.IncompleteReason,
            ContinuityNotGuaranteed = current.Timeline.ContinuityNotGuaranteed,
            Recording = runtime.Recording,
            MemoryOnlyReason = runtime.MemoryOnlyReason,
            Recovered = runtime.Recovered,
            DurableSeq = runtime.DurableSeq,
            LastSeq = current.LastSeq,
            Counters = current.Counters,
            Lines = lines,
            OverflowGaps = overflow,
            OverflowDropped = dropped,
            SeqJumpGaps = jumps,
            OtherGaps = other,
            Engine = diag,
            EventsTotal = diag?.Router.Applied ?? current.Counters.EventsApplied,
        };
    }
}

/// <summary>
/// Samples the Race Control host for the diagnostics, like <see cref="ProcessSampler"/> (UI thread, on demand): adds the
/// events per second between two samples of the same collection. A new collection or a stop starts the rate over.
/// </summary>
public sealed class RaceControlSampler
{
    private readonly Func<RaceControlDiagnostics> _source;
    private readonly TimeProvider _time;
    private bool _have;
    private long _session, _events, _timestamp;

    public RaceControlSampler(RaceControlHost host, IRaceEventChannel? channel = null, TimeProvider? time = null)
        : this(() => RaceControlDiagnostics.From(host, channel), time ?? TimeProvider.System)
    {
        ArgumentNullException.ThrowIfNull(host);
    }

    internal RaceControlSampler(Func<RaceControlDiagnostics> source, TimeProvider time)
    {
        _source = source;
        _time = time;
    }

    public RaceControlDiagnostics Sample()
    {
        var d = _source();
        long now = _time.GetTimestamp();
        double rate = double.NaN, window = double.NaN;
        if (d.Collecting && _have && _session == d.SessionsStarted && d.EventsTotal >= _events)
        {
            double seconds = (now - _timestamp) / (double)_time.TimestampFrequency;
            if (seconds > 0)
            {
                rate = (d.EventsTotal - _events) / seconds;
                window = seconds;
            }
        }
        if (d.Collecting)
        {
            _have = true;
            _session = d.SessionsStarted;
            _events = d.EventsTotal;
            _timestamp = now;
        }
        else _have = false;
        return d with { EventsPerSecond = rate, RateWindowSeconds = window };
    }
}

public readonly record struct DiagnosticRow(string Section, string Label, string Value);

/// <summary>
/// The diagnostics dashboard rows and the exported diagnostic report. Contains no personal data: no driver or team
/// names, no member IDs, no SessionInfo, no file names or paths (log lines are sanitized by <see cref="Log.Sanitize"/>),
/// no machine or Windows user name.
/// </summary>
public static class DiagnosticReport
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    // A drive / %USERPROFILE% / UNC path. Folders may contain spaces (a folder ends at the next "\"). The last part
    // runs up to a file extension (so "my session 1.ahtel" goes whole) or, without one, up to the next space.
    // Errs on the side of removing too much: a sentence after an extension-less path may lose a word.
    private static readonly System.Text.RegularExpressions.Regex PathLike = new(
        @"(?:%USERPROFILE%|\b[A-Za-z]:|\\\\[^\s\\]+)(?:\\[^\\\r\n""'<>|:*?]+(?=\\))*\\(?:[^\\\r\n""'<>|:*?]*?\.[A-Za-z0-9]{1,8}(?![A-Za-z0-9])|[^\\\r\n""'<>|:*?\s]*)",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(500));

    /// <summary>Replaces file paths (and so file names) with "&lt;path&gt;" — for text that leaves the machine.</summary>
    public static string ScrubPaths(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        try { return PathLike.Replace(Log.Sanitize(text), "<path>"); }
        catch (System.Text.RegularExpressions.RegexMatchTimeoutException)
        {
            return "<text removed: could not be checked for file paths>"; // never let unchecked text out
        }
    }

    public static string SourceName(DataSourceKind kind, bool demo) => kind switch
    {
        DataSourceKind.Live when demo => "DEMO",
        DataSourceKind.Live => "LIVE (iRacing)",
        DataSourceKind.Demo => "DEMO",
        DataSourceKind.Simulation => "SIMULATION",
        DataSourceKind.Playback => "FILE PLAYBACK",
        _ => kind.ToString()
    };

    public static List<DiagnosticRow> Rows(DiagnosticContext c)
    {
        var rows = new List<DiagnosticRow>();
        void Add(string section, string label, string value) => rows.Add(new DiagnosticRow(section, label, value));
        var s = c.Snapshot;
        var d = s?.Diagnostics;

        const string app = "Приложение";
        Add(app, "Версия ApexHUD", Updates.UpdateService.CurrentVersionString);
        Add(app, "Windows", $"{Environment.OSVersion.Version} ({RuntimeInformation.OSArchitecture})");
        Add(app, ".NET", RuntimeInformation.FrameworkDescription);
        if (c.Process != null) Add(app, "Время работы", Uptime(c.Process.Uptime));
        Add(app, "Активный профиль", string.IsNullOrEmpty(c.ActiveProfile) ? "—" : c.ActiveProfile);
        if (!string.IsNullOrEmpty(c.HotkeyProblem)) Add(app, "Горячие клавиши", c.HotkeyProblem!);

        const string src = "Источник телеметрии";
        if (s == null) Add(src, "Источник", "нет данных");
        else
        {
            Add(src, "Источник", SourceName(s.Source, s.IsDemo && s.Source == DataSourceKind.Live));
            Add(src, "Состояние", s.State + (s.IsHeld ? " (пауза)" : ""));
            Add(src, "Свежесть", s.Freshness switch
            {
                DataFreshness.Fresh => "свежие",
                DataFreshness.Stale => $"устарели ({s.DataAgeSeconds.ToString("0.0", Inv)} с без новых кадров)",
                _ => "нет источника"
            });
            Add(src, "Последний кадр", LastFrameAge(s, DateTime.UtcNow));
        }
        if (d != null)
        {
            // The reader accepts only headers with ver == 2 (SdkHeader.SupportedVersion), so a connected live
            // source has been checked to be version 2; the tick rate is the header's own value
            Add(src, "Протокол irsdk", d.SdkTickRate > 0
                ? $"версия {SdkHeader.SupportedVersion.ToString(Inv)} (проверена по заголовку) · tickRate {d.SdkTickRate.ToString(Inv)} Гц"
                : "—");
            Add(src, "Статус источника", d.SourceStatus);
            Add(src, "Частота кадров", d.SourceFps.ToString("0.0", Inv) + " Гц (кадров от источника в секунду)");
            Add(src, "Кадров от источника", Count(d.FramesReceived));
            bool seeked = s?.Playback is { SeekCount: > 0 };
            Add(src, "Кадров обработано", Count(d.FramesProcessed) + (seeked ? " (вместе с перемоткой: при перемотке кадры до нужного момента обрабатываются заново)" : "")
                + $" · повторных пропущено: {Count(d.FramesSkippedDuplicate)}");
            Add(src, "Потеряно кадров", s?.Source == DataSourceKind.Live
                ? $"пропущено тиков iRacing: {Count(d.MissedTicks)} · битых копий: {Count(d.TornFrames)}"
                : "— (не live)");
            Add(src, "Переподключений", d.Reconnects.ToString(Inv) + $" · эпизодов без данных: {d.StaleEpisodes.ToString(Inv)}");
            Add(src, "Ошибок обработки", d.ProcessingErrors.ToString(Inv));
            string yaml = $"отклонено версий: {d.YamlParseFailures.ToString(Inv)} · рваных чтений: {d.YamlTornReads.ToString(Inv)} · активна v{d.YamlActiveVersion.ToString(Inv)}";
            if (!string.IsNullOrEmpty(d.YamlLastError)) yaml += " · последняя: " + Trim(Log.Sanitize(d.YamlLastError), 160);
            Add(src, "SessionInfo (YAML)", yaml);
            Add(src, "Обработка кадра", $"в среднем {d.BuildMicrosAvg.ToString("0", Inv)} мкс, максимум {d.BuildMicrosMax.ToString("0", Inv)} мкс");
            if (s?.Source == DataSourceKind.Live)
                Add(src, "Схема переменных", $"перезагрузок: {d.LayoutReloads.ToString(Inv)} · отброшено переменных: {d.DroppedVars.ToString(Inv)} · сбросов тика: {d.TickResets.ToString(Inv)}");
        }

        const string ui = "Интерфейс и ресурсы";
        Add(ui, "Задержка UI", double.IsNaN(c.UiLatencyMsAvg) ? "—"
            : $"в среднем {c.UiLatencyMsAvg.ToString("0.0", Inv)} мс, максимум {c.UiLatencyMsMax.ToString("0.0", Inv)} мс (от сборки снимка до обновления виджетов, последние 240 снимков; отрисовка WPF не входит)");
        Add(ui, "Окна", $"открыто {c.OpenWindows.ToString(Inv)} · виджетов видно {c.VisibleWidgets.ToString(Inv)} из {c.EnabledWidgets.ToString(Inv)} включённых · мониторов {c.Monitors.ToString(Inv)}");
        if (!string.IsNullOrEmpty(c.OverlaysHiddenReason)) Add(ui, "Все виджеты скрыты", c.OverlaysHiddenReason!);
        if (c.Process != null)
        {
            var p = c.Process;
            Add(ui, "Память", $"рабочий набор {Mb(p.WorkingSetBytes)} · частная {Mb(p.PrivateBytes)} · управляемая куча {Mb(p.ManagedBytes)}");
            Add(ui, "CPU", double.IsNaN(p.CpuPercent) ? "—" : p.CpuPercent.ToString("0.0", Inv) + " % (всех ядер) · потоков " + p.Threads.ToString(Inv));
        }

        const string rec = "Запись и воспроизведение";
        var r = s?.Recording;
        if (r == null) Add(rec, "Запись", RecorderIdleState(c.RecordLiveEnabled, s).Text);
        else
        {
            Add(rec, "Состояние", r.State switch
            {
                RecorderState.Starting => "запускается",
                RecorderState.Recording => "идёт запись" + (r.LowDiskSpace ? " · мало места на диске" : ""),
                RecorderState.Stopping => "завершается",
                RecorderState.Stopped => "остановлена: " + Trim(Log.Sanitize(r.Reason), 160),
                _ => "ошибка: " + Trim(Log.Sanitize(r.Reason), 160)
            });
            Add(rec, "Текущая запись", $"{Mb(r.Bytes)} · {Clock(r.Seconds)} · файл {r.Segment.ToString(Inv)} · кадров {Count(r.Frames)}");
            // DL-038: what can drop frames in each state (a full queue while recording; plus the queue left at a limit stop,
            // or the frame being written and the queue at a write error — then the file is not finished)
            string dropCause = r.State switch
            {
                RecorderState.Failed => "медленный диск или ошибка записи; файл не завершён",
                RecorderState.Stopped => "медленный диск или остановка по пределу; отмечены в файле",
                _ => "запись не успевала: медленный диск или занятый процессор; отмечены в файле"
            };
            Add(rec, "Пропущено записью", r.DroppedFrames == 0 ? "0" : $"{Count(r.DroppedFrames)} кадров ({dropCause})");
        }
        var pb = s?.Playback;
        if (pb != null)
        {
            Add(rec, "Воспроизведение", $"{Clock(pb.Position)} из {(double.IsNaN(pb.Duration) ? "?" : Clock(pb.Duration))} · ×{pb.Speed.ToString("0.##", Inv)}"
                + (pb.Paused ? " · пауза" : "") + (pb.Ended ? " · конец" : "") + (pb.Loop ? " · по кругу" : ""));
            string frames = pb.FileFrames is long total ? Count(total) : "? (нет файла описания .json)";
            string gaps = pb.FileDroppedFrames is long dropped ? Count(dropped) : Count(pb.GapFrames) + " среди прочитанных";
            Add(rec, "Файл записи", $"формат v{pb.FormatVersion.ToString(Inv)} · кадров в файле {frames} · пропущено при записи {gaps}"
                + (pb.Complete == false ? " · не завершён" : "") + (pb.Anonymized ? " · обезличен" : ""));
            if (!string.IsNullOrEmpty(pb.Problem)) Add(rec, "Проблема файла", Trim(Log.Sanitize(pb.Problem!), 200));
        }

        if (c.RaceControl is { } rc)
            foreach (var (label, value) in RaceControlRows(rc))
                Add(RaceControlSection, label, ScrubPaths(value));

        const string log = "Журнал";
        Add(log, "Журнал", $"ошибок {Log.ErrorCount.ToString(Inv)} · предупреждений {Log.WarningCount.ToString(Inv)} · не записано строк {Log.WriteFailures.ToString(Inv)}");
        return rows;
    }

    /// <summary>Title of the Race Control section of the dashboard and the report (INT-03).</summary>
    public const string RaceControlSection = "Race Control";

    /// <summary>
    /// The Race Control rows (01 §3.4): host, space and line, lines, events, events per second, channel losses, gaps,
    /// history thread, disk recording, strategy and its pass time, compositor, versions. Built from numbers and enums
    /// only — nothing here comes from SessionInfo or the user (no names, ids, keys or paths); <see cref="Rows"/> still
    /// passes every value through <see cref="ScrubPaths"/>. Every number of 1 000 and more is grouped (<see cref="Count"/>,
    /// <see cref="Decimal1"/>), so the section never holds a run of 4+ digits and a raw id would stand out (the tests check it).
    /// </summary>
    internal static List<(string Label, string Value)> RaceControlRows(RaceControlDiagnostics d)
    {
        var rows = new List<(string, string)>();
        string host = d.Collecting
            ? "сбор истории идёт · окно " + (d.WindowOpen ? "открыто" : "закрыто (сбор продолжается до конца гонки)")
            : "сбор истории не идёт (начнётся при открытии окна)";
        host += $" · запусков сбора {Count(d.SessionsStarted)} · остановок {Count(d.SessionsStopped)}";
        rows.Add(("Хост", host));
        rows.Add(("Запись истории", d.RecordingRequested == HistoryRecordingMode.Off
            ? "выключена в настройках (история только в памяти)"
            : "включена в настройках · " + RecordingText(d.Recording, d.MemoryOnlyReason)));

        if (!d.Collecting)
        {
            rows.Add(("Пространство и линия", "—"));
        }
        else
        {
            string line = SpaceText(d.Space);
            if (d.Space != HistorySpace.Unknown)
            {
                line += " · " + StatusText(d.TimelineStatus);
                if (d.TimelineStatus == TimelineStatus.Incomplete && d.IncompleteReason != IncompleteReason.None)
                    line += " (" + IncompleteText(d.IncompleteReason) + ")";
                if (d.ContinuityNotGuaranteed) line += " · непрерывность не гарантирована";
                if (d.Recovered) line += " · восстановлена из журнала";
            }
            rows.Add(("Пространство и линия", line));
            rows.Add(("Линии истории", d.Lines.Count == 0 ? "0"
                : Count(d.Lines.Count) + ": " + string.Join("; ", d.Lines.Select(l =>
                    $"{SpaceText(l.Space)} — {StatusText(l.Status)}, событий {Count(l.Events)}, разрывов {Count(l.Gaps)}"))));
            rows.Add(("События", $"применено {Count(d.Counters.EventsApplied)} · повторов пропущено {Count(d.Counters.DuplicatesSkipped)}"
                + $" · неизвестных пропущено {Count(d.Counters.UnknownSkipped)} · последний Seq {Count(d.LastSeq)}"));
            rows.Add(("Событий в секунду", double.IsNaN(d.EventsPerSecond)
                ? "— (нужен второй замер)"
                : Decimal1(d.EventsPerSecond) + $" (за {Decimal1(d.RateWindowSeconds)} с)"));
        }

        if (d.Channel is { } ch)
        {
            string channel = $"в очереди {Count(ch.Count)} из {Count(ch.Capacity)} · потеряно всего {CountU(ch.DroppedTotal)}";
            if (!ch.PendingGap.IsEmpty) channel += $" · ждут отметки разрыва {CountU(ch.PendingGap.Dropped)}";
            if (ch.IsCompleted) channel += " · канал закрыт";
            rows.Add(("Потери канала", channel));
        }
        else rows.Add(("Потери канала", "— (нет данных канала)"));

        if (d.Collecting)
        {
            rows.Add(("Разрывы истории", $"переполнение канала {Count(d.OverflowGaps)} (потеряно событий {CountU(d.OverflowDropped)})"
                + $" · скачков ExtractorSeq {Count(d.SeqJumpGaps)} · прочих {Count(d.OtherGaps)}"));
            string thread = d.HistoryStopped ? "остановлен после сбоя, ждёт перезапуска" : d.HistoryRunning ? "работает" : "не работает";
            if (d.Engine is { } e)
            {
                thread += $" · сбоев {Count(e.Faults)} · перезапусков {Count(e.Restarts)} · отброшено при сбое {Count(e.DiscardedOnFault)}"
                    + $" · команд не применено {Count(e.CommandsNotApplied)}";
                if (e.FinalGapsUnplaced > 0) thread += $" · финальных разрывов без линии {Count(e.FinalGapsUnplaced)}";
            }
            rows.Add(("Поток истории", thread));
            string journal = d.Recording switch
            {
                RecordingState.Recording => $"пишется · подтверждено на диске до Seq {Count(d.DurableSeq)}",
                RecordingState.MemoryOnly => $"не пишется ({MemoryOnlyText(d.MemoryOnlyReason)}) · подтверждено на диске до Seq {Count(d.DurableSeq)}",
                _ => "не ведётся (история только в памяти)",
            };
            if (d.Engine is { } en && (en.Journal.LinesCreated | en.Journal.LinesRestored | en.Journal.WriteFailures) != 0)
                journal += $" · линий создано {Count(en.Journal.LinesCreated)} · восстановлено {Count(en.Journal.LinesRestored)}"
                    + $" · ошибок записи {Count(en.Journal.WriteFailures)}";
            rows.Add(("Журнал истории", journal));
        }

        if (d.HasStrategy)
        {
            string strategy = $"проходов начато {Count(d.StrategyStarted)} · опубликовано {Count(d.StrategyPublished)}"
                + $" · отменено {Count(d.StrategyCancelled)} · ошибок {Count(d.StrategyFailed)}";
            if (d.StrategyStale) strategy += " · снимок устарел";
            rows.Add(("Стратегия", strategy));
        }
        else rows.Add(("Стратегия", "—"));
        rows.Add(("Проход стратегии", Percentiles(d.StrategyPassMsP50, d.StrategyPassMsP99, d.StrategyPassSamples,
            "нет данных (опубликованных проходов ещё не было)")));
        string compose = Percentiles(d.ComposeMsP50, d.ComposeMsP99, d.ComposeSamples, "нет данных (кадров ещё не было)")
            + $" · кадров {Count(d.LastFrameSeq)} · сбоев компоновки {Count(d.ComposeFaults)}";
        rows.Add(("Кадр компоновщика", compose));

        rows.Add(("Версии", $"схема событий v{RaceEventCatalog.CurrentSchemaVersion.ToString(Inv)}"
            + $" · журнал v{JournalFormat.CurrentVersion.ToString(Inv)} · манифест v{RaceManifest.CurrentFormatVersion.ToString(Inv)}"
            + $" · настройки v{AppSettings.CurrentSchemaVersion.ToString(Inv)}"));
        return rows;
    }

    /// <summary>
    /// p50 / p99 of the last measured durations (INT-08-f2, DL-054) and how many they are; <paramref name="noData"/> when
    /// nothing was measured yet (never a made-up value).
    /// </summary>
    private static string Percentiles(double p50, double p99, int samples, string noData) =>
        samples <= 0 || double.IsNaN(p50) || double.IsNaN(p99)
            ? noData
            : $"p50 {Decimal2(p50)} мс · p99 {Decimal2(p99)} мс (последних {Count(samples)})";

    /// <summary>Two decimals for durations in ms (a compositor frame is well under 1 ms), grouped like <see cref="Count"/>.</summary>
    private static string Decimal2(double value) => value.ToString("#,0.00", Grouped);

    /// <summary>One decimal, grouped like <see cref="Count"/>: no number of the Race Control section is a run of 4+ digits.</summary>
    private static string Decimal1(double value) => value.ToString("#,0.0", Grouped);

    private static string CountU(ulong value) => value.ToString("#,0", Grouped);

    internal static string SpaceText(HistorySpace space) => space switch
    {
        HistorySpace.Live => "live iRacing",
        HistorySpace.IracingReplay => "реплей iRacing",
        HistorySpace.FilePlayback => "запись ApexHUD",
        HistorySpace.Simulation => "симулятор",
        HistorySpace.Demo => "демо",
        _ => "линии ещё нет",
    };

    internal static string StatusText(TimelineStatus status) => status switch
    {
        TimelineStatus.Active => "активна",
        TimelineStatus.Closed => "закрыта",
        TimelineStatus.Recovered => "восстановлена",
        TimelineStatus.Aborted => "брошена",
        TimelineStatus.Incomplete => "неполная",
        _ => "—",
    };

    private static string IncompleteText(IncompleteReason reason) => reason switch
    {
        IncompleteReason.FlushBudgetExceeded => "не успела сохраниться при выходе",
        IncompleteReason.JournalWriteFailed => "ошибка записи журнала",
        IncompleteReason.HistoryThreadFault => "сбой потока истории",
        IncompleteReason.SizeLimitReached => "журнал достиг 2 ГиБ",
        IncompleteReason.Cancelled => "запись прервана",
        _ => reason.ToString(),
    };

    private static string RecordingText(RecordingState state, MemoryOnlyReason reason) => state switch
    {
        RecordingState.Recording => "журнал пишется",
        RecordingState.MemoryOnly => "только память: " + MemoryOnlyText(reason),
        _ => "журнал не пишется",
    };

    private static string MemoryOnlyText(MemoryOnlyReason reason) => reason switch
    {
        MemoryOnlyReason.DiskFull => "диск заполнен",
        MemoryOnlyReason.AccessDenied => "нет доступа к папке",
        MemoryOnlyReason.IoError => "ошибка диска",
        MemoryOnlyReason.SizeLimit => "журнал достиг 2 ГиБ",
        MemoryOnlyReason.UnsupportedJournalVersion => "журнал новее этой версии",
        MemoryOnlyReason.NotLiveSpace => "пишется только live",
        _ => "причина неизвестна",
    };

    /// <summary>Plain-text report for bug reports: the dashboard, the settings summary and recent warnings / errors.</summary>
    public static string Build(DiagnosticContext c)
    {
        var sb = new StringBuilder();
        sb.AppendLine("ApexHUD diagnostic report");
        sb.AppendLine("Created (UTC): " + DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss", Inv));
        sb.AppendLine("Contains no driver/team names, member IDs, SessionInfo, file names or paths (paths are shown as <path>).");
        string section = "";
        foreach (var row in Rows(c))
        {
            if (row.Section != section)
            {
                section = row.Section;
                sb.AppendLine().AppendLine("## " + section);
            }
            sb.Append(row.Label).Append(": ").AppendLine(ScrubPaths(row.Value));
        }
        if (c.Settings.Count > 0)
        {
            sb.AppendLine().AppendLine("## Настройки");
            foreach (var kv in c.Settings) sb.Append(kv.Key).Append(": ").AppendLine(ScrubPaths(kv.Value));
        }
        var lines = Log.RecentLines().Where(l => l.Contains(" WARN ", StringComparison.Ordinal) || l.Contains(" ERROR ", StringComparison.Ordinal)).TakeLast(80).ToList();
        sb.AppendLine().AppendLine($"## Последние предупреждения и ошибки ({lines.Count})");
        foreach (var l in lines) sb.AppendLine(Trim(ScrubPaths(l), 2000));
        return sb.ToString();
    }

    /// <summary>
    /// Settings for the dashboard and the report: choices and numbers only. The playback file, monitor device names
    /// and widget positions are left out (a path names the Windows user; positions say nothing useful).
    /// </summary>
    /// <summary>The live layout profile without its name — a name the user typed could identify them in a report:
    /// "2 из 5 · пресет GT3 Sprint · с правилами · автопереключение вкл.".</summary>
    public static string ProfileSummary(AppSettings s)
    {
        int i = s.Profiles.FindIndex(p => string.Equals(p.Name, s.ActiveProfile, StringComparison.OrdinalIgnoreCase));
        if (i < 0) return "—";
        var p = s.Profiles[i];
        string preset = p.Preset.Length > 0 && LayoutProfiles.Presets.Any(x => x.Id == p.Preset) ? "пресет " + p.Preset : "своя раскладка";
        return (i + 1).ToString(Inv) + " из " + s.Profiles.Count.ToString(Inv) + " · " + preset
            + (p.Sessions.Count + p.Cars.Count > 0 ? " · с правилами" : "")
            + (s.AutoSwitchProfiles ? " · автопереключение вкл." : " · автопереключение выкл.");
    }

    public static List<KeyValuePair<string, string>> SettingsSummary(AppSettings s, IEnumerable<string> widgetKeys)
    {
        static string On(bool b) => b ? "да" : "нет";
        var list = new List<KeyValuePair<string, string>>
        {
            new("Источник", s.DemoMode ? "демо: " + (s.DemoSource == "Scenario" ? "сценарий " + s.DemoScenario : s.DemoSource) : "live iRacing"),
            new("Скорость демо / записи", s.SimulationSpeed.ToString("0.##", Inv) + "×, по кругу: " + On(s.PlaybackLoop)),
            new("Закреплён (Lock)", On(s.Locked)),
            new("Масштаб / фон", s.GlobalScale.ToString("0.00", Inv) + " / " + s.BackgroundOpacity.ToString("0.00", Inv)),
            new("Только при окне iRacing", On(s.ShowOnlyWhenIRacingFocused)),
            new("Скрывать вне сессии", On(s.AutoHideOutOfSim)),
            new("Единицы", s.UseImperialUnits ? "имперские" : "метрические"),
            new("Топливо", s.FuelCalcMode + ", запас " + s.FuelSafetyMarginLaps.ToString("0.0", Inv) + " кр"),
            new("Запись live", On(s.RecordLiveTelemetry) + ", лимит папки " + s.RecordingFolderLimitGb.ToString(Inv) + " ГБ"),
            new("Мониторов разрешено", s.AllowedMonitorDevices.Count.ToString(Inv))
        };
        foreach (string key in widgetKeys)
        {
            var w = s.GetWidget(key);
            list.Add(new("Виджет " + key, (w.Enabled ? "включён" : "выключен") + ", масштаб " + w.Scale.ToString("0.00", Inv)
                + (w.HideWhenNotDriving ? ", скрывать вне машины" : "")));
        }
        return list;
    }

    private static string Mb(long bytes) => (bytes / 1048576.0).ToString("0.0", Inv) + " МБ";

    // "4 531": a comma thousands separator ("4,531") reads as a decimal in Russian; the no-break space keeps a
    // number on one line when the text wraps
    private static readonly NumberFormatInfo Grouped = new() { NumberGroupSeparator = " ", NumberGroupSizes = new[] { 3 } };

    /// <summary>A count for the Russian UI and report: digits grouped by a no-break space.</summary>
    public static string Count(long value) => value.ToString("#,0", Grouped);

    /// <summary>How long ago the source delivered the frame shown: the age the snapshot was published with plus the
    /// time since. A paused file delivers nothing on purpose; without a source there is no frame.</summary>
    internal static string LastFrameAge(TelemetrySnapshot s, DateTime nowUtc)
    {
        if (s.IsHeld) return "пауза — новые кадры не читаются";
        if (!s.IsConnected || s.Freshness is not (DataFreshness.Fresh or DataFreshness.Stale)) return "—";
        double age = Math.Max(0, s.DataAgeSeconds + (nowUtc - s.TimestampUtc).TotalSeconds);
        return age.ToString("0.00", Inv) + " с назад";
    }

    /// <summary>"0:00:29", "27:03:15" — hours keep counting past a day.</summary>
    internal static string Uptime(TimeSpan t) =>
        ((long)t.TotalHours).ToString(Inv) + ":" + t.Minutes.ToString("00", Inv) + ":" + t.Seconds.ToString("00", Inv);

    /// <summary>
    /// Recording state while the snapshot has no recorder: off, waiting for live iRacing, or failed to start
    /// (Problem: the user has to switch recording off and on). Shared by the Hub page and the dashboard.
    /// </summary>
    public static (string Text, bool Problem) RecorderIdleState(bool enabled, TelemetrySnapshot? s)
    {
        if (!enabled) return ("выключена", false);
        if (s?.Diagnostics?.RecorderStatus.StartsWith("Recording could not start", StringComparison.Ordinal) == true)
            return ("не запустилась (подробности в журнале)", true);
        if (s != null && (s.Source != DataSourceKind.Live || s.IsDemo))
            return ("включена — ждёт live iRacing (сейчас выбран демо-источник)", false);
        return ("включена — ждёт данных iRacing", false);
    }

    public static string Clock(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds < 0) return "--:--";
        var t = TimeSpan.FromSeconds(seconds);
        return t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss", Inv) : t.ToString(@"mm\:ss", Inv);
    }

    private static string Trim(string s, int max) => s.Length <= max ? s : s[..max] + "…";
}
