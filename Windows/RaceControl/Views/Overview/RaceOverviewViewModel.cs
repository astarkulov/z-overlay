using System.Collections.Immutable;
using System.Globalization;
using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Windows.RaceControl.Shell;
using ApexHUD.Windows.RaceControl.Views.Stints;
using ApexHUD.Windows.RaceControl.Views.Strategy;

namespace ApexHUD.Windows.RaceControl.Views.Overview;

/// <summary>Colour meaning of a chip of S-01 (09 §3.2, §6.2).</summary>
public enum ChipTone : byte
{
    Neutral = 0,
    Good = 1,
    Warning = 2,
    Bad = 3,
    Caution = 4,
}

/// <summary>One history gap for the coverage list of the history chip (10 §3: «покрытие истории и список разрывов»).</summary>
public sealed record GapLine(string From, string Duration, string Reason);

/// <summary>
/// S-01 Race Overview (04 §4, 10 §3): track · race type · elapsed / total · remaining, the overall leader, the flag, the
/// source, the data freshness with its age, the history coverage (start, recording, gaps, late join) and our summary.
/// Pure texts from <see cref="RaceControlFrame"/>; the age of the data is measured with the UI clock, so a frozen source
/// shows a growing age (09 §3.2).
/// </summary>
public sealed class RaceOverviewViewModel
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private readonly Func<TimeSpan> _clock;
    private RaceControlFrame _frame = RaceControlFrame.Empty;
    private double _lastSampleTime = double.NaN;
    private LiveRaceSample? _lastSample;
    private TimeSpan _sampleSeenAt;

    /// <param name="clock">UI clock (monotonic); tests pass a fake.</param>
    public RaceOverviewViewModel(Func<TimeSpan>? clock = null)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        _clock = clock ?? (() => sw.Elapsed);
    }

    public event EventHandler? Changed;

    public string Track { get; private set; } = "";
    public string Clock { get; private set; } = "";
    public string Leader { get; private set; } = "";
    public string Flag { get; private set; } = "";
    public ChipTone FlagTone { get; private set; }
    public string Source { get; private set; } = "";
    public ChipTone SourceTone { get; private set; }
    public string Freshness { get; private set; } = "";
    public ChipTone FreshnessTone { get; private set; }
    public string History { get; private set; } = "";
    public ChipTone HistoryTone { get; private set; }
    public string Own { get; private set; } = "";
    public ImmutableArray<GapLine> Gaps { get; private set; } = ImmutableArray<GapLine>.Empty;
    public string Coverage { get; private set; } = "";
    public string SourceDetails { get; private set; } = "";

    /// <summary>Seconds since the live sample last changed (UI clock); NaN without a sample.</summary>
    public double DataAgeSeconds { get; private set; } = double.NaN;

    public void ApplyFrame(RaceControlFrame? frame)
    {
        _frame = frame ?? RaceControlFrame.Empty;
        var live = _frame.Live;
        if (live != null && (!ReferenceEquals(live, _lastSample) && !live.SessionTime.Equals(_lastSampleTime) || _lastSample == null))
        {
            _lastSample = live;
            _lastSampleTime = live.SessionTime;
            _sampleSeenAt = _clock();
        }
        Rebuild();
    }

    /// <summary>Only the age of the data moves between frames (UI timer).</summary>
    public void Tick()
    {
        string before = Freshness;
        UpdateFreshness();
        if (Freshness != before) Changed?.Invoke(this, EventArgs.Empty);
    }

    private void Rebuild()
    {
        var f = _frame;
        var s = f.Summary;
        var h = f.History;
        Track = TrackText(h, s);
        Clock = ClockText(f);
        Leader = LeaderText(f);
        (Flag, FlagTone) = FlagText(s.Phase, f.Live is null && h is null);
        Source = StrategyText.Source(s.Space, s.Replay);
        SourceTone = s.Space == HistorySpace.Live && s.Replay != ReplayMode.Replay ? ChipTone.Good : ChipTone.Warning;
        UpdateFreshness();
        (History, HistoryTone, Coverage, Gaps) = HistoryText(f);
        Own = OwnText(f);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void UpdateFreshness()
    {
        var f = _frame;
        if (f.Live == null)
        {
            DataAgeSeconds = double.NaN;
            Freshness = ShellViewModel.FreshnessText(Core.RaceControl.Contracts.Freshness.Lost);
            FreshnessTone = ChipTone.Bad;
            SourceDetails = "Источник не передаёт данные.";
            return;
        }
        DataAgeSeconds = Math.Max(0, (_clock() - _sampleSeenAt).TotalSeconds);
        var fr = f.Summary.DataFreshness;
        Freshness = ShellViewModel.FreshnessText(fr) + " · " + StrategyText.Age(DataAgeSeconds);
        FreshnessTone = fr switch
        {
            Core.RaceControl.Contracts.Freshness.Fresh => ChipTone.Good,
            Core.RaceControl.Contracts.Freshness.Aging => ChipTone.Warning,
            _ => ChipTone.Bad,
        };
        SourceDetails = string.Create(Inv,
            $"{StrategyText.Source(f.Live.Space, f.Live.Replay)} · соединение {f.Live.ConnectionId} · время сессии {StrategyText.RaceClock(f.Live.SessionTime)} · кадр #{f.FrameSeq} · история v{f.HistoryVersion} · стратегия v{f.StrategyVersion}");
    }

    // ---------------------------------------------------------------- texts

    public static string TrackText(RaceHistoryState? h, RaceSummary s)
    {
        var names = h?.Session?.Names;
        string track = names is null || string.IsNullOrWhiteSpace(names.TrackName) ? "трасса ?" : names.TrackName.Trim();
        if (names != null && !string.IsNullOrWhiteSpace(names.TrackConfig)) track += " " + names.TrackConfig.Trim();
        var start = h?.Session?.Start;
        string kind = s.Session switch
        {
            SessionKind.Race => start is { IsTeamRace: true } ? "командная гонка" : "гонка",
            SessionKind.Qualify => "квалификация",
            SessionKind.Practice => "практика",
            SessionKind.Warmup => "разминка",
            _ => "сессия",
        };
        if (start is { } st && double.IsFinite(st.TimeTotalSeconds) && s.EndRule != RaceEndRule.Laps)
            kind += " " + StrategyText.Int(st.TimeTotalSeconds / 3600) + " ч";
        else if (start is { LapsTotal: > 0 } sl)
            kind += " " + sl.LapsTotal.ToString(Inv) + " кр";
        return track + " · " + kind;
    }

    /// <summary>«прошло 2:00:00 / 24:00:00 · осталось 22:00:00» (SDK-02); laps for a lap race.</summary>
    public static string ClockText(RaceControlFrame f)
    {
        var s = f.Summary;
        var start = f.History?.Session?.Start;
        double total = start?.TimeTotalSeconds ?? double.NaN;
        double remaining = s.TimeRemaining.IsKnown ? s.TimeRemaining.Value : double.NaN;
        double elapsed = double.IsFinite(total) && double.IsFinite(remaining)
            ? total - remaining
            : f.SessionTime - StintTimelineViewModel.RaceStartOf(f.History);
        if (s.EndRule == RaceEndRule.Laps && s.LapsRemaining.IsKnown)
            return "прошло " + StrategyText.RaceClock(elapsed) + " · осталось " + StrategyText.Int(s.LapsRemaining.Value) + " кр";
        string text = "прошло " + StrategyText.RaceClock(elapsed);
        if (double.IsFinite(total)) text += " / " + StrategyText.RaceClock(total);
        text += " · осталось " + (double.IsFinite(remaining) ? StrategyText.RaceClock(remaining) : StrategyText.Dash);
        if (s.TimeRemaining.Freshness >= Core.RaceControl.Contracts.Freshness.Stale && double.IsFinite(remaining)) text += " (последнее)";
        return text;
    }

    /// <summary>The overall leader on track: «лидер · круг 63 · GTP · #7».</summary>
    public static string LeaderText(RaceControlFrame f)
    {
        RowModel? best = null;
        if (!f.Rows.IsDefault)
            foreach (var r in f.Rows)
                if (r.TrackPosition.IsKnown && (best == null || r.TrackPosition.Value < best.TrackPosition.Value)) best = r;
        if (best == null) return "лидер " + StrategyText.Dash;
        string lap = best.Laps.IsKnown ? "круг " + StrategyText.Int(best.Laps.Value + 1) : "круг " + StrategyText.Dash;
        string cls = string.IsNullOrWhiteSpace(best.ClassName) ? "" : " · " + best.ClassName;
        return "лидер · " + lap + cls + " · #" + best.CarNumber;
    }

    public static (string Text, ChipTone Tone) FlagText(RacePhase phase, bool noRace)
    {
        if (noRace) return ("флаг " + StrategyText.Dash, ChipTone.Neutral);
        string text = StrategyText.Phase(phase);
        var tone = phase switch
        {
            RacePhase.Green => ChipTone.Good,
            RacePhase.Caution => ChipTone.Caution,
            RacePhase.Red => ChipTone.Bad,
            _ => ChipTone.Neutral,
        };
        return (text, tone);
    }

    /// <summary>
    /// «История с 00:00 · запись вкл · 1 разрыв 23 с» (10 §3); «поздний вход» when the history began after the start
    /// (05 §7.4). The coverage line and the gap list are for the chip's popup.
    /// </summary>
    public static (string Chip, ChipTone Tone, string Coverage, ImmutableArray<GapLine> Gaps) HistoryText(RaceControlFrame f)
    {
        var h = f.History;
        var s = f.Summary;
        if (h == null) return ("История " + StrategyText.Dash, ChipTone.Neutral, "Истории гонки ещё нет.", ImmutableArray<GapLine>.Empty);
        double raceStart = StintTimelineViewModel.RaceStartOf(h);
        double coverage = double.IsFinite(s.CoverageStartSessionTime) ? s.CoverageStartSessionTime : h.Timeline.CoverageStartSessionTime;
        double from = double.IsFinite(coverage) && double.IsFinite(raceStart) ? Math.Max(0, coverage - raceStart) : double.NaN;
        bool lateJoin = false;
        double gapSeconds = 0;
        var gaps = ImmutableArray.CreateBuilder<GapLine>();
        foreach (var g in h.Gaps)
        {
            if (g.Reason == GapReason.LateJoin)
            {
                lateJoin = true;
                continue;
            }
            double d = double.IsFinite(g.To) && double.IsFinite(g.From) ? Math.Max(0, g.To - g.From) : double.NaN;
            if (double.IsFinite(d)) gapSeconds += d;
            gaps.Add(new GapLine(
                double.IsFinite(raceStart) ? StrategyText.RaceClock(g.From - raceStart) : StrategyText.Dash,
                double.IsFinite(d) ? StrategyText.Duration(d) : "идёт",
                GapReasonText(g.Reason)));
        }
        string chip = "История с " + StrategyText.HoursMinutes(from) + (lateJoin ? " (поздний вход)" : "")
                      + " · " + StrategyText.Recording(f.Recording.State);
        int count = s.GapCount;
        if (count > 0)
            chip += " · " + count.ToString(Inv) + " " + StrategyText.Plural(count, "разрыв", "разрыва", "разрывов") + " " + StrategyText.Duration(gapSeconds);
        var tone = h.Timeline.IsIncomplete || h.Runtime.Stopped ? ChipTone.Bad
            : count > 0 || lateJoin || f.Recording.State == RecordingState.MemoryOnly ? ChipTone.Warning
            : ChipTone.Neutral;
        string cov = lateJoin
            ? "История начата после старта: значения до " + StrategyText.HoursMinutes(from) + " неизвестны, счётчики с «≥»."
            : "История с начала гонки.";
        if (h.Timeline.IsIncomplete) cov += " Таймлайн неполный.";
        if (h.Runtime.Stopped) cov += " История остановлена после ошибки.";
        cov += count == 0 ? " Разрывов нет." : " Разрывов: " + count.ToString(Inv) + ", всего " + StrategyText.Duration(gapSeconds) + ".";
        return (chip, tone, cov, gaps.ToImmutable());
    }

    public static string GapReasonText(GapReason reason) => reason switch
    {
        GapReason.ChannelOverflow => "очередь переполнена",
        GapReason.SourceStale => "источник замер",
        GapReason.SourceLost => "источник потерян",
        GapReason.Reconnect => "переподключение",
        GapReason.RecordingGap => "пропуск записи",
        GapReason.SeekForward => "перемотка",
        GapReason.SourceChanged => "смена источника",
        GapReason.ReplayNotLive => "реплей",
        GapReason.ProcessRestart => "перезапуск",
        GapReason.ExtractorSeqJump => "пропуск кадров",
        _ => "причина ?",
    };

    /// <summary>Our summary: «мы · #17 Team · GT3 · P3 · Net P3 (P3–P5)»; «наша команда не выбрана» without one.</summary>
    public static string OwnText(RaceControlFrame f)
    {
        var s = f.Summary;
        int? own = s.OwnEntryId ?? f.History?.OwnEntryId;
        if (own is not { } id) return "мы · команда не выбрана";
        RowModel? row = null;
        if (!f.Rows.IsDefault)
            foreach (var r in f.Rows)
                if (r.EntryId == id) { row = r; break; }
        string team = StrategyText.Team(f.History?.EntryAt(id)?.Identity);
        string cls = row != null && !string.IsNullOrWhiteSpace(row.ClassName) ? " · " + row.ClassName : "";
        string pos = s.OwnClassPosition.IsKnown ? " · P" + StrategyText.Int(s.OwnClassPosition.Value) : " · P" + StrategyText.Dash;
        return "мы · " + team + cls + pos + " · Net " + StrategyText.NetFull(s.OwnNetPosition);
    }
}
