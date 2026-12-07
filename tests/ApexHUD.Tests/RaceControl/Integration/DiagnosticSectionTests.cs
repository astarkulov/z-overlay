using System.Collections.Immutable;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using ApexHUD.Core.Diagnostics;
using ApexHUD.Core.RaceControl;
using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.RaceControl.Extraction;
using ApexHUD.Core.RaceControl.History;
using ApexHUD.Core.Telemetry;
using ApexHUD.Core.Telemetry.Simulation;
using ApexHUD.Core.Telemetry.TrackMap;
using Xunit;

namespace ApexHUD.Tests.RaceControl.Integration;

/// <summary>
/// INT-03: the «Race Control» section of the diagnostics dashboard and the exported report (01 §3.4). Expected strings are
/// literals written by hand from the formats of the section (no output of the code under test is reused as an oracle);
/// version numbers are the ones of the documents: event schema v1 and journal / manifest format v1 (06 §10, contracts v1),
/// settings schema v4 (DL-047). Privacy (AGENTS.md §2, 06 §9): no names, ids or user paths in the section.
/// INT-08-f2 (DL-054): p50 / p99 of the strategy pass and the compositor frame — exact values on known durations given
/// to <see cref="DurationWindow"/> (hand-computed nearest ranks), invariants (≥ the time a seam spins) on the real engine.
/// </summary>
public class DiagnosticSectionTests
{
    private const string Nb = " "; // the group separator of DiagnosticReport.Count (no-break space)

    public DiagnosticSectionTests() => Log.FilePath = null;

    private static Dictionary<string, string> Section(DiagnosticContext c) =>
        DiagnosticReport.Rows(c).Where(r => r.Section == DiagnosticReport.RaceControlSection).ToDictionary(r => r.Label, r => r.Value);

    // ------------------------------------------------------------------ formats (hand-written literals)

    [Fact]
    public void Without_Race_Control_in_the_context_the_section_is_left_out()
    {
        var rows = DiagnosticReport.Rows(new DiagnosticContext());
        Assert.DoesNotContain(rows, r => r.Section == DiagnosticReport.RaceControlSection);
        Assert.DoesNotContain("## Race Control", DiagnosticReport.Build(new DiagnosticContext()));
    }

    [Fact]
    public void An_idle_host_shows_its_state_and_says_there_is_no_timing_data_yet()
    {
        var s = Section(new DiagnosticContext { RaceControl = new RaceControlDiagnostics() });

        Assert.Equal(
        [
            "Хост", "Запись истории", "Пространство и линия", "Потери канала", "Стратегия", "Проход стратегии",
            "Кадр компоновщика", "Версии",
        ], s.Keys);
        Assert.Equal("сбор истории не идёт (начнётся при открытии окна) · запусков сбора 0 · остановок 0", s["Хост"]);
        Assert.Equal("выключена в настройках (история только в памяти)", s["Запись истории"]);
        Assert.Equal("—", s["Пространство и линия"]);
        Assert.Equal("— (нет данных канала)", s["Потери канала"]);
        Assert.Equal("—", s["Стратегия"]);
        // INT-08-f2 (DL-054): measured now; before the first pass / frame an honest «нет данных», never a made-up number
        Assert.Equal("нет данных (опубликованных проходов ещё не было)", s["Проход стратегии"]);
        Assert.Equal("нет данных (кадров ещё не было) · кадров 0 · сбоев компоновки 0", s["Кадр компоновщика"]);
        Assert.Equal("схема событий v1 · журнал v1 · манифест v1 · настройки v4", s["Версии"]);
    }

    [Fact]
    public void A_collecting_host_shows_space_line_events_rate_channel_losses_gaps_strategy_and_timings()
    {
        var gap = AccumulatedGap.Empty(3).AddRange(70, 81, 12, 4000, 4002);
        var d = new RaceControlDiagnostics
        {
            Collecting = true,
            WindowOpen = false,
            RecordingRequested = HistoryRecordingMode.LiveRaces,
            SessionsStarted = 2,
            SessionsStopped = 1,
            ComposeFaults = 1,
            LastFrameSeq = 14520,
            HistoryRunning = true,
            Space = HistorySpace.Live,
            TimelineStatus = TimelineStatus.Active,
            ContinuityNotGuaranteed = true,
            Recording = RecordingState.MemoryOnly,
            MemoryOnlyReason = MemoryOnlyReason.DiskFull,
            DurableSeq = 9800,
            LastSeq = 10234,
            Counters = new HistoryCounters(10230, 4, 0),
            Lines =
            [
                new RaceControlLineDiagnostics(HistorySpace.Live, TimelineStatus.Active, RecordingState.MemoryOnly, 10230, 3),
                new RaceControlLineDiagnostics(HistorySpace.IracingReplay, TimelineStatus.Closed, RecordingState.Off, 57, 0),
            ],
            OverflowGaps = 1,
            OverflowDropped = 1500,
            SeqJumpGaps = 0,
            OtherGaps = 2,
            Engine = new HistoryEngineDiagnostics { Faults = 1, Restarts = 1, DiscardedOnFault = 3, CommandsNotApplied = 0 },
            EventsTotal = 10230,
            EventsPerSecond = 2.5,
            RateWindowSeconds = 0.5,
            Channel = new RaceEventChannelState(8192, 17, 10300, 1512, 3, gap, false),
            HasStrategy = true,
            StrategyStarted = 410,
            StrategyPublished = 400,
            StrategyCancelled = 9,
            StrategyFailed = 1,
            StrategyStale = true,
            StrategyPassMsP50 = 3.24,
            StrategyPassMsP99 = 14.74,
            StrategyPassSamples = 256,
            ComposeMsP50 = 0.8,
            ComposeMsP99 = 2.06,
            ComposeSamples = 37,
        };
        var s = Section(new DiagnosticContext { RaceControl = d });

        Assert.Equal("сбор истории идёт · окно закрыто (сбор продолжается до конца гонки) · запусков сбора 2 · остановок 1", s["Хост"]);
        Assert.Equal("включена в настройках · только память: диск заполнен", s["Запись истории"]);
        Assert.Equal("live iRacing · активна · непрерывность не гарантирована", s["Пространство и линия"]);
        Assert.Equal("2: live iRacing — активна, событий 10" + Nb + "230, разрывов 3; реплей iRacing — закрыта, событий 57, разрывов 0",
            s["Линии истории"]);
        Assert.Equal("применено 10" + Nb + "230 · повторов пропущено 4 · неизвестных пропущено 0 · последний Seq 10" + Nb + "234", s["События"]);
        Assert.Equal("2.5 (за 0.5 с)", s["Событий в секунду"]);
        Assert.Equal("в очереди 17 из 8" + Nb + "192 · потеряно всего 1" + Nb + "512 · ждут отметки разрыва 12", s["Потери канала"]);
        Assert.Equal("переполнение канала 1 (потеряно событий 1" + Nb + "500) · скачков ExtractorSeq 0 · прочих 2", s["Разрывы истории"]);
        Assert.Equal("работает · сбоев 1 · перезапусков 1 · отброшено при сбое 3 · команд не применено 0", s["Поток истории"]);
        Assert.Equal("не пишется (диск заполнен) · подтверждено на диске до Seq 9" + Nb + "800", s["Журнал истории"]);
        Assert.Equal("проходов начато 410 · опубликовано 400 · отменено 9 · ошибок 1 · снимок устарел", s["Стратегия"]);
        // "0.00" (durations, INT-08-f2): 3.24 → 3.24, 14.74 → 14.74, 0.8 → 0.80, 2.06 → 2.06; and how many were measured
        Assert.Equal("p50 3.24 мс · p99 14.74 мс (последних 256)", s["Проход стратегии"]);
        Assert.Equal("p50 0.80 мс · p99 2.06 мс (последних 37) · кадров 14" + Nb + "520 · сбоев компоновки 1", s["Кадр компоновщика"]);
    }

    [Fact]
    public void An_incomplete_recovered_line_says_why()
    {
        var s = Section(new DiagnosticContext
        {
            RaceControl = new RaceControlDiagnostics
            {
                Collecting = true,
                WindowOpen = true,
                Space = HistorySpace.Live,
                TimelineStatus = TimelineStatus.Incomplete,
                IncompleteReason = IncompleteReason.JournalWriteFailed,
                Recovered = true,
            },
        });
        Assert.StartsWith("сбор истории идёт · окно открыто ·", s["Хост"]);
        Assert.Equal("live iRacing · неполная (ошибка записи журнала) · восстановлена из журнала", s["Пространство и линия"]);
        Assert.Equal("0", s["Линии истории"]);
        Assert.Equal("— (нужен второй замер)", s["Событий в секунду"]);
        Assert.Equal("не ведётся (история только в памяти)", s["Журнал истории"]);
        Assert.Equal("не работает", s["Поток истории"]); // the thread was not reported running and no engine counters
    }

    // ------------------------------------------------------------------ events per second

    private sealed class ManualTime : TimeProvider
    {
        public long Ticks;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Ticks;
    }

    [Fact]
    public void Events_per_second_come_from_two_samples_of_the_same_collection_and_start_over_on_a_new_one()
    {
        var time = new ManualTime { Ticks = 10_000 };
        var next = new RaceControlDiagnostics { Collecting = true, SessionsStarted = 1, EventsTotal = 100 };
        var sampler = new RaceControlSampler(() => next, time);

        var first = sampler.Sample();
        Assert.True(double.IsNaN(first.EventsPerSecond)); // one sample: no rate yet

        // 250 events in 2.5 s → 100 events/s (hand: (350 − 100) / 2.5)
        time.Ticks = 12_500;
        next = next with { EventsTotal = 350 };
        var second = sampler.Sample();
        Assert.Equal(100.0, second.EventsPerSecond, 9);
        Assert.Equal(2.5, second.RateWindowSeconds, 9);
        Assert.Equal("100.0 (за 2.5 с)", Section(new DiagnosticContext { RaceControl = second })["Событий в секунду"]);

        // A new collection (its counter starts over): no rate across the two
        time.Ticks = 13_000;
        next = next with { SessionsStarted = 2, EventsTotal = 5 };
        Assert.True(double.IsNaN(sampler.Sample().EventsPerSecond));
        // 45 events in 0.5 s → 90 events/s
        time.Ticks = 13_500;
        next = next with { EventsTotal = 50 };
        Assert.Equal(90.0, sampler.Sample().EventsPerSecond, 9);

        // Collection stopped: no rate, and the next start does not reuse the old baseline
        time.Ticks = 14_000;
        next = new RaceControlDiagnostics { Collecting = false, SessionsStarted = 2 };
        Assert.True(double.IsNaN(sampler.Sample().EventsPerSecond));
        time.Ticks = 15_000;
        next = new RaceControlDiagnostics { Collecting = true, SessionsStarted = 2, EventsTotal = 60 };
        Assert.True(double.IsNaN(sampler.Sample().EventsPerSecond));
    }

    // ------------------------------------------------------------------ timings: p50 / p99 of the last durations (INT-08-f2)

    // Durations are given in ms with a window of frequency 1 000 ticks/s, so a tick is exactly 1 ms. Percentile =
    // nearest rank: the ⌈q·n⌉-th of the n ascending values (hand: n = 100 → p50 the 50th, p99 the 99th).
    private static DurationWindow MsWindow(int capacity = DurationWindow.DefaultCapacity) => new(capacity, 1000);

    [Fact]
    public void A_duration_window_without_values_has_no_data()
    {
        var w = MsWindow();
        var none = w.Read();
        Assert.Equal(0, none.Samples);
        Assert.True(double.IsNaN(none.P50Ms));
        Assert.True(double.IsNaN(none.P99Ms));
        Assert.Equal(0, w.Count);
    }

    [Fact]
    public void P50_and_p99_of_1_to_100_ms_in_any_order_are_50_and_99_ms()
    {
        var w = MsWindow();
        // 1…100 ms in a fixed scrambled order (37 is coprime to 100: i·37 mod 100 visits every residue once)
        for (int i = 0; i < 100; i++) w.Add((i * 37) % 100 + 1);
        var s = w.Read();
        Assert.Equal(100, s.Samples);
        Assert.Equal(50.0, s.P50Ms, 12);
        Assert.Equal(99.0, s.P99Ms, 12);
    }

    [Theory]
    // values (ms) → p50, p99 by hand: n = 1: the value; n = 3: ⌈1.5⌉ = 2nd and ⌈2.97⌉ = 3rd; n = 4: 2nd and 4th
    [InlineData(new long[] { 7 }, 7.0, 7.0)]
    [InlineData(new long[] { 30, 10, 20 }, 20.0, 30.0)]
    [InlineData(new long[] { 4, 1, 3, 2 }, 2.0, 4.0)]
    [InlineData(new long[] { -5, 2 }, 0.0, 2.0)] // a negative duration (clock step) counts as 0
    public void Small_windows_take_the_nearest_rank(long[] ms, double p50, double p99)
    {
        var w = MsWindow();
        foreach (long v in ms) w.Add(v);
        var s = w.Read();
        Assert.Equal(ms.Length, s.Samples);
        Assert.Equal(p50, s.P50Ms, 12);
        Assert.Equal(p99, s.P99Ms, 12);
    }

    [Fact]
    public void Only_the_last_values_of_a_full_window_count()
    {
        var w = MsWindow(capacity: 8);
        for (int i = 0; i < 20; i++) w.Add(1000);            // old and slow: pushed out
        foreach (long v in new long[] { 8, 1, 7, 2, 6, 3, 5, 4 }) w.Add(v);
        var s = w.Read();
        Assert.Equal(8, s.Samples);
        Assert.Equal(28, w.Count);                           // 20 + 8 added in all
        Assert.Equal(4.0, s.P50Ms, 12);                      // ⌈0.5·8⌉ = 4th of 1…8
        Assert.Equal(8.0, s.P99Ms, 12);                      // ⌈0.99·8⌉ = 8th
    }

    [Fact]
    public void Ticks_are_converted_with_the_window_frequency()
    {
        var w = new DurationWindow(16, 10_000_000);          // 100 ns ticks (the usual Stopwatch.Frequency)
        w.Add(25_000);                                       // 25 000 × 100 ns = 2.5 ms
        Assert.Equal(2.5, w.Read().P50Ms, 12);
        Assert.Equal(DurationWindow.DefaultCapacity, new DurationWindow().Capacity);
    }

    [Fact]
    public void Adding_a_duration_allocates_nothing()
    {
        var w = new DurationWindow();
        w.Add(1);
        w.AddSince(Stopwatch.GetTimestamp()); // JIT both paths before measuring
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 10_000; i++)
        {
            w.Add(i);
            w.AddSince(Stopwatch.GetTimestamp());
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0, allocated);
        Assert.Equal(20_002, w.Count);
    }

    /// <summary>Busy-waits at least <paramref name="ms"/> on the Stopwatch (Thread.Sleep may wake early on some timers).</summary>
    internal static void SpinAtLeast(double ms)
    {
        long t0 = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(t0).TotalMilliseconds < ms) Thread.SpinWait(50);
    }

    [Fact]
    public void A_strategy_pass_is_timed_only_when_it_is_published_and_the_section_shows_it()
    {
        var time = new ApexHUD.Tests.RaceControl.Storage.FakeTime();
        int call = 0;
        using var engine = new ApexHUD.Core.RaceControl.Strategy.StrategyEngine(
            new StaticHistory(SyntheticRace(RaceKey.LiveOnline(SubSession, 2))), new ApexHUD.Tests.RaceControl.Strategy.FakeLiveView(),
            time: time, logError: (_, _) => { },
            compute: (_, _, _, _) =>
            {
                call++;
                SpinAtLeast(2.0); // every pass lasts ≥ 2 ms (invariant: the measured time cannot be shorter)
                if (call == 2) throw new InvalidOperationException("synthetic failure");
                return new ApexHUD.Core.RaceControl.Strategy.StrategyComputation();
            });

        // Before the first pass: no data, and the section says so
        Assert.Equal(0, engine.PassTimes.Samples);
        var before = RaceControlDiagnostics.WithViews(new RaceControlDiagnostics(), null, engine);
        Assert.Equal(0, before.StrategyPassSamples);
        Assert.Equal("нет данных (опубликованных проходов ещё не было)", Section(new DiagnosticContext { RaceControl = before })["Проход стратегии"]);

        // Pass 1 (published) after the 250 ms debounce of 05 §8
        engine.Step();
        time.Advance(TimeSpan.FromMilliseconds(250));
        engine.Step();
        Assert.Equal(1, engine.SnapshotsPublished);
        var one = engine.PassTimes;
        Assert.Equal(1, one.Samples);
        Assert.True(one.P50Ms >= 2.0, $"p50 {one.P50Ms} ms < the 2 ms the pass spun");
        Assert.Equal(one.P50Ms, one.P99Ms); // one value: both percentiles are it

        // Pass 2 fails: counted as failed, not timed
        engine.Trigger();
        engine.Step();
        time.Advance(TimeSpan.FromSeconds(2));
        engine.Step();
        Assert.Equal(2, call);
        Assert.Equal(1, engine.ComputationsFailed);
        Assert.Equal(1, engine.PassTimes.Samples);

        var d = RaceControlDiagnostics.WithViews(new RaceControlDiagnostics(), null, engine);
        Assert.Equal(1, d.StrategyPassSamples);
        Assert.True(d.StrategyPassMsP50 >= 2.0 && d.StrategyPassMsP99 >= d.StrategyPassMsP50);
        Assert.Matches(new Regex(@"^p50 [\d ]+\.\d\d мс · p99 [\d ]+\.\d\d мс \(последних 1\)$"),
            Section(new DiagnosticContext { RaceControl = d })["Проход стратегии"]);
    }

    // ------------------------------------------------------------------ privacy and ScrubPaths

    [Fact]
    public void Every_value_of_the_section_goes_through_ScrubPaths_in_the_dashboard_and_the_report()
    {
        var d = new RaceControlDiagnostics { Collecting = true, Space = HistorySpace.FilePlayback, TimelineStatus = TimelineStatus.Active };
        var rows = DiagnosticReport.Rows(new DiagnosticContext { RaceControl = d })
            .Where(r => r.Section == DiagnosticReport.RaceControlSection).ToList();
        Assert.NotEmpty(rows);
        foreach (var r in rows) Assert.Equal(DiagnosticReport.ScrubPaths(r.Value), r.Value);

        string report = DiagnosticReport.Build(new DiagnosticContext { RaceControl = d });
        Assert.Contains("## Race Control", report);
        Assert.Contains("Пространство и линия: запись ApexHUD · активна", report);
    }

    // ------------------------------------------------------------------ privacy: race keys that hold a SubSessionId

    // Synthetic values only (AGENTS.md §2): 8- and 9-digit ids no counter of the test reaches, made-up names.
    private const long SubSession = 87_654_321;
    private const long UserA = 712_345_678, UserB = 712_345_679;
    private const long Team = 723_456_789;
    private const int TrackId = 4_321;
    private static readonly Guid RecordingGroup = new("0f1e2d3c-4b5a-6978-8796-a5b4c3d2e1f0");
    private static readonly Guid Timeline = new("1a2b3c4d-5e6f-7081-92a3-b4c5d6e7f809");

    private sealed class StaticHistory(RaceHistoryState state) : IHistoryView
    {
        public RaceHistoryState Current => state;
        public long Version => 1;
        public event Action<long>? VersionChanged { add { } remove { } }
    }

    private static RaceHistoryState SyntheticRace(RaceKey key)
    {
        var driverA = new DriverIdentity(DriverKey.User(UserA), UserA, "Synthetic Pilot Qa", "QXA");
        var driverB = new DriverIdentity(DriverKey.User(UserB), UserB, "Synthetic Pilot Qb", "QXB");
        var entry = new EntryHistory(0, new EntryIdentity
            {
                Key = new EntryKey { CarIdx = 4 }, CarIdx = 4, TeamId = Team, TeamName = "Synthetic Squad Q", Driver = driverA,
                CarName = "Synthetic Coupe Q", CarPath = "synthcoupeq", ClassName = "Synthetic Class Q",
            }, EntryStatus.Running,
            ImmutableList<LapRecord>.Empty, ImmutableList<PitVisit>.Empty, ImmutableList<StintRecord>.Empty,
            ImmutableList<DriverSpell>.Empty, TireHistory.Empty, HistoryCoverage.Full);
        var timeline = new TimelineInfo { TimelineId = Timeline, RaceKey = key, Status = TimelineStatus.Active };
        return RaceHistoryState.Empty(timeline) with
        {
            LastSeq = 12_350,
            Entries = ImmutableArray.Create(entry),
            Drivers = ImmutableArray.Create(new DriverRecord(0, driverA, 0), new DriverRecord(1, driverB, 0)),
            Gaps = ImmutableList.Create(new GapPeriod(GapReason.ChannelOverflow, 100, 101, 5000, 5100, 99, 1, 6000)),
            Counters = new HistoryCounters(12_345, 0, 0),
            Session = new RaceSessionRecord
            {
                Start = new SessionStartedPayload { SubSessionId = SubSession, TrackId = TrackId, IsTeamRace = true },
                Names = new SessionDescriptor { TrackName = "Synthetic Ring Q", TrackConfig = "Synthetic Loop Q" },
            },
            Runtime = HistoryRuntimeStatus.Initial with { Recording = RecordingState.Recording, DurableSeq = 12_000 },
        };
    }

    /// <summary>A number as a person would see it grouped: no-break space, space, comma (independent of the code under test).</summary>
    internal static IEnumerable<string> GroupedForms(long n)
    {
        foreach (string sep in new[] { "\u00A0", " ", "," })
            yield return n.ToString("#,0", new System.Globalization.NumberFormatInfo { NumberGroupSeparator = sep, NumberGroupSizes = [3] });
    }

    [Theory]
    [InlineData(HistorySpace.Live, "live iRacing · активна")]
    [InlineData(HistorySpace.FilePlayback, "запись ApexHUD · активна")]
    [InlineData(HistorySpace.IracingReplay, "реплей iRacing · активна")]
    public void A_race_key_with_a_SubSessionId_leaves_no_id_or_name_in_the_section(HistorySpace space, string expectedLine)
    {
        var key = space switch
        {
            HistorySpace.Live => RaceKey.LiveOnline(SubSession, 2),
            HistorySpace.FilePlayback => RaceKey.FilePlayback(RecordingGroup, SubSession, 2),
            _ => RaceKey.IracingReplay(SubSession, 2),
        };
        var state = SyntheticRace(key);
        Assert.Equal(SubSession, state.Timeline.RaceKey.SubSessionId); // the key really holds the id

        // The strategy of the same race with a published, timed pass (INT-08-f2): its rows are checked for leaks too
        var time = new ApexHUD.Tests.RaceControl.Storage.FakeTime();
        using var strategy = new ApexHUD.Core.RaceControl.Strategy.StrategyEngine(new StaticHistory(state),
            new ApexHUD.Tests.RaceControl.Strategy.FakeLiveView(), time: time, logError: (_, _) => { },
            compute: (_, _, _, _) => new ApexHUD.Core.RaceControl.Strategy.StrategyComputation());
        strategy.Step();
        time.Advance(TimeSpan.FromMilliseconds(250));
        strategy.Step();
        Assert.Equal(1, strategy.PassTimes.Samples);

        var d = RaceControlDiagnostics.WithViews(
            new RaceControlDiagnostics
            {
                Collecting = true, WindowOpen = true, SessionsStarted = 1, RecordingRequested = HistoryRecordingMode.LiveRaces,
                LastFrameSeq = 12, ComposeMsP50 = 0.42, ComposeMsP99 = 1.37, ComposeSamples = 12,
            },
            new StaticHistory(state), strategy);
        var ctx = new DiagnosticContext { RaceControl = d };
        var s = Section(ctx);
        // The history did reach the section (hand-written literals)
        Assert.Equal(expectedLine, s["Пространство и линия"]);
        Assert.Equal("проходов начато 1 · опубликовано 1 · отменено 0 · ошибок 0", s["Стратегия"]);
        Assert.EndsWith(" мс (последних 1)", s["Проход стратегии"]);
        Assert.Equal("p50 0.42 мс · p99 1.37 мс (последних 12) · кадров 12 · сбоев компоновки 0", s["Кадр компоновщика"]);
        Assert.Equal("применено 12" + Nb + "345 · повторов пропущено 0 · неизвестных пропущено 0 · последний Seq 12" + Nb + "350", s["События"]);
        Assert.Equal("переполнение канала 1 (потеряно событий 99) · скачков ExtractorSeq 0 · прочих 0", s["Разрывы истории"]);
        Assert.Equal("пишется · подтверждено на диске до Seq 12" + Nb + "000", s["Журнал истории"]);

        string report = DiagnosticReport.Build(ctx);
        int start = report.IndexOf("## Race Control", StringComparison.Ordinal);
        Assert.True(start >= 0);
        int end = report.IndexOf("\n## ", start + 3, StringComparison.Ordinal);
        string text = string.Join("\n", s.Select(r => r.Key + ": " + r.Value)) + "\n" + (end < 0 ? report[start..] : report[start..end]);

        var secrets = new List<string>
        {
            "Synthetic", "QXA", "QXB", "synthcoupeq",
            Timeline.ToString(), Timeline.ToString("N"), RecordingGroup.ToString(), RecordingGroup.ToString("N"),
        };
        foreach (long n in new long[] { SubSession, UserA, UserB, Team, TrackId })
        {
            secrets.Add(n.ToString(System.Globalization.CultureInfo.InvariantCulture));
            secrets.AddRange(GroupedForms(n));
        }
        foreach (string secret in secrets.Distinct())
            Assert.DoesNotContain(secret, text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotMatch(new Regex(@"\d{4,}"), text); // every number of the section is grouped: 4+ digits in a row = a raw id
    }
}

/// <summary>
/// INT-03 over the real host: <see cref="RaceControlHost"/> on the real <see cref="TelemetryService"/>, history and strategy
/// threads with the SC-21 team race (synthetic names "Sim Driver NNx", "Sim Team NN", ids 500 000 000+ / 510 000 000+).
/// The section must not carry any name, user id or team id the history knows, nor the Windows user name or the user's
/// folders. Runs in the host collection (alone): it drives the real threads.
/// </summary>
[Collection("RaceControlHost")]
public class DiagnosticSectionHostTests
{
    public DiagnosticSectionHostTests() => Log.FilePath = null;

    [Fact]
    public void The_section_of_a_real_team_race_has_no_names_ids_or_user_paths()
    {
        string dir = Path.Combine(Path.GetTempPath(), "ApexHUD.Tests", "int03-diag-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var channel = new RaceEventChannel();
        ScenarioSource? source = null;
        // The unpaced race runs as fast as the telemetry thread reads: while the test waits under load (the full suite) it
        // could run to its end, leaving no events for the rate. The test pauses it while it waits for other things.
        void Pause(bool paused)
        {
            if (Volatile.Read(ref source) is { } s) s.Paused = paused;
        }
        var telemetry = new TelemetryService(new TelemetryConfig { Source = SourceChoice.Scenario, ScenarioId = "SC-21" }, new TelemetryServiceOptions
        {
            SourceFactory = cfg =>
            {
                var created = new ScenarioSource(new ScenarioDefinition
                {
                    Id = cfg.ScenarioId, Title = cfg.ScenarioId, Create = () => EnduranceScenarios.Get(cfg.ScenarioId).Create(),
                })
                { Unpaced = true, Speed = 1 };
                Volatile.Write(ref source, created);
                return created;
            },
            RaceEvents = channel,
            DisableTrackMap = true,
            RefuelRates = new RefuelRateStore(dir),
        });
        var faults = new List<string>();
        var host = new RaceControlHost(telemetry, channel, new RaceControlHostOptions
        {
            ManualTicks = true,
            OnFault = (what, ex) => { lock (faults) faults.Add(what + ": " + ex.Message); },
        });
        try
        {
            telemetry.Start();
            var sampler = new RaceControlSampler(host, channel);

            var idle = sampler.Sample();
            Assert.False(idle.Collecting);
            Assert.Equal(8192, idle.Channel!.Value.Capacity);

            host.WindowOpened();
            WaitFor(() => host.History is { } h && h.Current.Drivers.Length > 0 && h.Current.Entries.Length > 0
                && h.Current.Counters.EventsApplied > 50, "a history with entries and drivers", () => host.Tick());
            Pause(true);
            WaitFor(() => host.LatestFrame != null && host.Strategy?.Current != null, "a frame and a strategy snapshot", () => host.Tick());
            sampler.Sample();
            long applied = host.History!.Current.Counters.EventsApplied;
            Pause(false);
            WaitFor(() => host.History!.Current.Counters.EventsApplied > applied, "more events", () => host.Tick());
            Pause(true);
            var d = sampler.Sample();

            Assert.True(d.Collecting);
            Assert.Equal(HistorySpace.Simulation, d.Space);
            Assert.Equal(1, d.SessionsStarted);
            Assert.True(d.EventsPerSecond > 0);
            Assert.NotEmpty(d.Lines);
            Assert.True(d.HasStrategy);
            Assert.True(d.LastFrameSeq > 0);
            // INT-08-f2: the real host and strategy published their timings (the frame and the snapshot exist)
            Assert.InRange(d.ComposeSamples, 1, DurationWindow.DefaultCapacity);
            Assert.InRange(d.StrategyPassSamples, 1, DurationWindow.DefaultCapacity);
            Assert.True(d.ComposeMsP99 >= d.ComposeMsP50 && d.ComposeMsP50 >= 0);
            Assert.True(d.StrategyPassMsP99 >= d.StrategyPassMsP50 && d.StrategyPassMsP50 >= 0);

            var ctx = new DiagnosticContext { RaceControl = d };
            var section = DiagnosticReport.Rows(ctx).Where(r => r.Section == DiagnosticReport.RaceControlSection).ToList();
            Assert.StartsWith("симулятор · активна", section.Single(r => r.Label == "Пространство и линия").Value);
            string report = DiagnosticReport.Build(ctx);
            int start = report.IndexOf("## Race Control", StringComparison.Ordinal);
            Assert.True(start >= 0);
            int end = report.IndexOf("\n## ", start + 3, StringComparison.Ordinal);
            string reportSection = end < 0 ? report[start..] : report[start..end];
            string text = string.Join("\n", section.Select(r => r.Label + ": " + r.Value)) + "\n" + reportSection;

            // Everything personal the history knows (synthetic here): names, abbreviations, user ids, team names and ids
            var state = host.History!.Current;
            var secrets = new List<string>();
            foreach (var dr in state.Drivers)
            {
                secrets.Add(dr.Identity.DisplayName);
                if (dr.Identity.Abbreviation.Length >= 3) secrets.Add(dr.Identity.Abbreviation);
                if (dr.Identity.UserId > 0) secrets.Add(dr.Identity.UserId.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
            foreach (var e in state.Entries)
            {
                if (e.Identity.TeamName.Length > 0) secrets.Add(e.Identity.TeamName);
                if (e.Identity.TeamId > 0) secrets.Add(e.Identity.TeamId.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
            Assert.Contains(secrets, x => x.StartsWith("Sim Driver", StringComparison.Ordinal)); // the check has something to find
            Assert.Contains(secrets, x => x.StartsWith("Sim Team", StringComparison.Ordinal));
            // The race: its SubSessionId whatever the space of the key (the Simulation key holds none, the session record
            // does: SC-21 reads "SubSessionID: 9001" from the simulator's SessionInfo, RaceSimulator.BuildYaml), the
            // track, the scenario and the timeline id.
            var session = state.Session;
            Assert.NotNull(session);
            Assert.Equal(9001, session!.Start.SubSessionId); // the check below has something to find
            var numbers = new List<long> { 9001, session.Start.SubSessionId, state.Timeline.RaceKey.SubSessionId };
            numbers.AddRange(state.Drivers.Select(dr => dr.Identity.UserId));
            numbers.AddRange(state.Entries.Select(e => e.Identity.TeamId));
            if (session.Names is { } names)
            {
                if (names.TrackName.Length >= 3) secrets.Add(names.TrackName);
                if (names.TrackConfig.Length >= 3) secrets.Add(names.TrackConfig);
            }
            if (state.Timeline.RaceKey.ScenarioId is { Length: > 0 } scenario) secrets.Add(scenario);
            secrets.Add(state.Timeline.TimelineId.ToString());
            secrets.Add(state.Timeline.TimelineId.ToString("N"));
            var counters = CountersOf(d);
            foreach (long n in numbers.Where(n => n >= 1000).Distinct())
            {
                secrets.Add(n.ToString(System.Globalization.CultureInfo.InvariantCulture));
                // Grouped forms ("9 001"): only when no counter of the section happens to have the same value
                if (!counters.Contains(n)) secrets.AddRange(DiagnosticSectionTests.GroupedForms(n));
            }
            foreach (string secret in secrets.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct())
                Assert.DoesNotContain(secret, text, StringComparison.OrdinalIgnoreCase);
            // Every number of the section is grouped: a run of 4+ digits can only be a raw id
            Assert.DoesNotMatch(new Regex(@"\d{4,}"), text);
            // Grouped digits of a 9-digit id would read "500 000 001"; no number that large appears in the section
            Assert.DoesNotMatch(new Regex(@"\b5[01]\d(?:[  ]?\d{3}){2}\b"), text);

            // Nothing of the user's machine: user name, profile and temp folders
            string user = Environment.UserName;
            if (user.Length >= 3) Assert.DoesNotContain(user, text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), report, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(Path.GetTempPath().TrimEnd('\\'), report, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotMatch(new Regex(@"[A-Za-z]:\\"), text);
            lock (faults) Assert.Empty(faults);
        }
        finally
        {
            telemetry.Dispose();
            host.Dispose();
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    /// <summary>
    /// The numbers the section prints by design (the rows of 01 §3.4, listed here by hand, not read from the record — a
    /// field a mutation adds to the record must not land here): a counter may by chance equal an id, and then only the
    /// raw form of that id is checked.
    /// </summary>
    private static HashSet<long> CountersOf(RaceControlDiagnostics d)
    {
        var found = new HashSet<long>
        {
            d.SessionsStarted, d.SessionsStopped, d.ComposeFaults, d.LastFrameSeq, d.DurableSeq, d.LastSeq, d.EventsTotal,
            d.Counters.EventsApplied, d.Counters.DuplicatesSkipped, d.Counters.UnknownSkipped, d.Lines.Count,
            d.OverflowGaps, unchecked((long)d.OverflowDropped), d.SeqJumpGaps, d.OtherGaps,
            d.StrategyStarted, d.StrategyPublished, d.StrategyCancelled, d.StrategyFailed,
            d.StrategyPassSamples, d.ComposeSamples,
        };
        foreach (var l in d.Lines) { found.Add(l.Events); found.Add(l.Gaps); }
        if (!double.IsNaN(d.EventsPerSecond)) { found.Add((long)Math.Floor(d.EventsPerSecond)); found.Add((long)Math.Round(d.EventsPerSecond)); }
        if (d.Channel is { } ch)
        {
            found.Add(ch.Count); found.Add(ch.Capacity);
            found.Add(unchecked((long)ch.DroppedTotal)); found.Add(unchecked((long)ch.PendingGap.Dropped));
        }
        if (d.Engine is { } e)
        {
            found.Add(e.Faults); found.Add(e.Restarts); found.Add(e.DiscardedOnFault); found.Add(e.CommandsNotApplied);
            found.Add(e.FinalGapsUnplaced);
            found.Add(e.Journal.LinesCreated); found.Add(e.Journal.LinesRestored); found.Add(e.Journal.WriteFailures);
        }
        return found;
    }

    private static void WaitFor(Func<bool> condition, string what, Action? step = null, double seconds = 30)
    {
        var sw = Stopwatch.StartNew();
        while (true)
        {
            step?.Invoke();
            if (condition()) return;
            if (sw.Elapsed.TotalSeconds > seconds) throw new Xunit.Sdk.XunitException($"timed out after {seconds} s waiting for {what}");
            Thread.Sleep(10);
        }
    }
}
