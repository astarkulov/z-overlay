using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using ApexHUD.Core.Diagnostics;
using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.RaceControl.Extraction;
using ApexHUD.Core.RaceControl.History;
using ApexHUD.Core.RaceControl.History.Reducers;
using ApexHUD.Core.RaceControl.Storage;
using ApexHUD.Core.RaceControl.Strategy;
using ApexHUD.Core.Telemetry;
using ApexHUD.Core.Telemetry.Sdk;
using ApexHUD.Core.Telemetry.Simulation;
using ApexHUD.Tests.RaceControl.History;
using ApexHUD.Tests.RaceControl.Storage;
using Xunit;
using Xunit.Abstractions;

namespace ApexHUD.Tests.RaceControl.Scenarios;

/// <summary>
/// QA-11: end-to-end storage scenarios of the MVP (12 §4 SC-24, SC-25, SC-26; 06 §14; 05 §7.5; amendments A and D) and
/// the tests recommended by the HIST-06 review (DL-043), through the whole pipeline: <c>RaceSimulator</c> →
/// <see cref="TelemetryService"/> (production builder and extraction) → channel → <see cref="HistoryEngine"/> with the
/// journal switched on explicitly (<see cref="HistoryRecordingMode.LiveRaces"/>) → files. The rig is
/// <see cref="JournalRig"/>: the QA-04 lockstep (<see cref="RaceControlRig"/>) with the history journal on, its IO on the
/// test thread (never on the telemetry thread, 05 §7.4). Every file is in a temporary folder of the test, never
/// %AppData%; all identities are synthetic (sub-sessions 900 000 3xx, "Sim Driver"/"Sim Team" names of
/// <see cref="EnduranceScenarios"/>).
/// <para>Oracles (12 §3): (в) invariants — Seq 1…n read back from the disk by <see cref="JournalReader"/> and the
/// test-side batch parser <see cref="JournalKit.WalkBatches"/> (independent of the engine), SHA-256 of files that must
/// not change, laps seen + laps backfilled = laps the simulator drove; (д) scenario literals — the absence of 7 h, the cut
/// points, the sub-session ids, the switch times — and the simulator's own truth (where each car was at a gap
/// boundary), never a value read back from the code under test as its own expectation.</para>
/// <para>B-14 (11 §3): recovery of a synthetic 24 h journal (06 §5.3 sizes) is measured here, class A (11 §5).</para>
/// </summary>
[Trait("Category", "Scenario")]
public sealed class PersistenceScenarioTests(ITestOutputHelper output) : IDisposable
{
    private static readonly DateTime Created = new(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);
    private readonly string _base = Path.Combine(Path.GetTempPath(), "ApexHUD.Tests", "qa11-" + Guid.NewGuid().ToString("N"));
    private readonly List<IDisposable> _owned = new();

    static PersistenceScenarioTests() => Log.FilePath = null;

    public void Dispose()
    {
        foreach (var d in _owned)
        {
            try { d.Dispose(); } catch (ObjectDisposedException) { }
        }
        try { if (Directory.Exists(_base)) Directory.Delete(_base, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private string Root(string name)
    {
        string root = Path.Combine(_base, name);
        Directory.CreateDirectory(root);
        return root;
    }

    private JournalRig Rig(string root, Func<TelemetryConfig, ITelemetrySource?> factory, JournalRigOptions? options = null)
    {
        var rig = new JournalRig(root, factory, options);
        _owned.Add(rig);
        return rig;
    }

    private JournalRig Rig(string root, FeedSource feed, JournalRigOptions? options = null) => Rig(root, _ => feed, options);

    private static AddObservation Mark(Guid id, int entry, int visit) =>
        new(id, entry, visit, new ObservationMarks { Kinds = ObservationKindSet.TyresNotChanged }, null, Created);

    // ================================================================ SC-24

    /// <summary>
    /// SC-24 (12 §4, 06 §8.2, §14.1–§14.3, AC-M-20): recording on; the 2 h team race "SC-24" with Pit Wall marks; at
    /// 7000 s the process dies (no Dispose, the writer's files are dropped); the last segment is cut at 5 points chosen by
    /// the test-side batch parser; each copy is recovered twice. Expected: only whole batches come back (LastSeq = the
    /// last whole batch before the cut), only marks of whole batches, all Durable; the second recovery gives the same
    /// canonical hash and the same files; a cut inside a batch leaves the damaged tail as <c>*.corrupt-tail</c> (byte for
    /// byte); the race that goes on after the restart continues the line with TelemetryGapDetected{ProcessRestart} first,
    /// From = the last surviving SessionTime, To = the first frame after the restart.
    /// </summary>
    [Fact]
    [Trait("Test", "SC-24")]
    public void SC24_crash_torn_tail_at_5_points_recovers_whole_batches_twice_and_continues_with_ProcessRestart() => RunSc24(strictFrom: false);

    /// <summary>SC-24, the restart gap starts at the last SessionTime in the journal (06 §8.2 p.5).</summary>
    [Fact]
    [Trait("Test", "SC-24")]
    public void SC24_restart_gap_starts_at_the_last_SessionTime_in_the_journal() => RunSc24(strictFrom: true);

    private void RunSc24(bool strictFrom)
    {
        const long Sub = 900_000_324;
        var sw = Stopwatch.StartNew();
        var sim = EnduranceScenarios.Get("SC-24").Create();
        var feed = new FeedSource(sim, Sub);
        string root = Root("sc24");
        var files = new DiskFiles();
        var rig = Rig(root, feed, new JournalRigOptions { Files = files });

        var marks = new List<Guid>();
        foreach (double at in new[] { 1800.0, 3600, 5400, 6900 })
        {
            rig.RunUntil(f => f.SessionTime >= at);
            var h = rig.History.Current;
            var withVisit = h.Entries.FirstOrDefault(e => e.Visits.Count > 0) ?? h.Entries[0];
            var id = new Guid(0x5c240000 + marks.Count, 0, 0x4000, 0x80, 0, 0, 0, 0, 0, 0, 0x24);
            rig.Enqueue(Mark(id, withVisit.EntryId, withVisit.Visits.Count > 0 ? withVisit.Visits[^1].VisitNumber : 1));
            Assert.Equal(DurabilityState.Durable, rig.History.Current.Runtime.DurabilityOf(id)); // a mark is flushed at once (06 §7)
            marks.Add(id);
        }
        // Everything is flushed now (the mark): a recovery of a copy must give the live state's LastSeq and LastSessionTime.
        var live = rig.History.Current;
        string snap = Root("sc24-at-mark");
        string liveDir = JournalScenario.LineOf(root, live.Timeline.TimelineId);
        CopyDirectory(liveDir, Path.Combine(snap, Path.GetFileName(liveDir)));
        var (_, folded) = Recover(snap);
        output.WriteLine($"live: LastSeq {live.LastSeq}, LastSessionTime {live.LastSessionTime:0.000}; recovered copy: LastSeq {folded.LastSeq}, LastSessionTime {folded.LastSessionTime:0.000}, duplicates skipped {folded.Counters.DuplicatesSkipped} (live {live.Counters.DuplicatesSkipped})");
        Assert.Equal(live.LastSeq, folded.LastSeq);
        Assert.Equal(live.LastSessionTime, folded.LastSessionTime);
        rig.RunUntil(f => f.SessionTime >= 7000);
        Assert.Empty(rig.Faults);
        var timeline = rig.History.Current.Timeline.TimelineId;
        rig.Crash();
        output.WriteLine($"race to the crash: {sw.Elapsed.TotalSeconds:0.0} s wall, {rig.Frames} frames");

        string dir = JournalScenario.LineOf(root, timeline);
        Assert.Equal(TimelineStatus.Active, JournalScenario.Manifest(dir).Status); // a crash changes no manifest (06 §8.2 p.4)
        var original = JournalReader.ReadLine(dir).Events;
        JournalScenario.AssertSeq1ToN(original);
        Assert.Equal(marks, JournalScenario.MarksOf(original));
        var segments = JournalFormat.ListSegments(dir);
        string lastName = Path.GetFileName(segments[^1].Path);
        byte[] last = JournalKit.ReadShared(segments[^1].Path);
        var batches = JournalKit.WalkBatches(last);
        Assert.True(batches.Count >= 4, $"the last segment has {batches.Count} batches");
        long End(JournalKit.WalkedBatch b) => b.Offset + 12 + b.Length;
        Assert.Equal(last.Length, End(batches[^1])); // the crash came after whole batches only (the writer's last flush)

        // The 5 cut points (scenario literals relative to the parser's batch layout).
        var cuts = new (string Name, long At)[]
        {
            ("boundary", batches[^2].Offset + 12 + batches[^2].Length),          // the last batch dropped whole
            ("header", batches[^1].Offset + 5),                                   // inside the last batch header
            ("middle", batches[^1].Offset + 12 + batches[^1].Length / 2),          // inside the last payload
            ("one-short", End(batches[^1]) - 1),                                   // one byte short of the end
            ("third-last", batches[^3].Offset + 12 + batches[^3].Length / 2),      // three batches lost
        };

        string? continueRoot = null;
        long continueLastSeq = 0;
        foreach (var (name, at) in cuts)
        {
            string copyRoot = Root("sc24-" + name);
            string copyDir = Path.Combine(copyRoot, Path.GetFileName(dir));
            CopyDirectory(dir, copyDir);
            using (var fs = new FileStream(Path.Combine(copyDir, lastName), FileMode.Open, FileAccess.Write)) fs.SetLength(at);

            var whole = batches.Where(b => End(b) <= at).ToList();
            long expectedLast = (long)whole[^1].FirstSeq + whole[^1].Count - 1;
            long wholeEnd = End(whole[^1]);
            var expectedMarks = original.Where(e => e.Kind == RaceEventKind.ManualObservationAdded && e.Seq <= expectedLast)
                .Select(e => e.PayloadAs<ObservationAddedPayload>().ObservationId).ToList();

            var (hash1, state1) = Recover(copyRoot);
            var files1 = StorageKit.Snapshot(copyDir);
            var (hash2, state2) = Recover(copyRoot);
            var files2 = StorageKit.Snapshot(copyDir);
            output.WriteLine($"cut '{name}' at {at}: LastSeq {state1.LastSeq} (expected {expectedLast}), marks {state1.Observations.Count}, LastSessionTime {state1.LastSessionTime:0.000}, applied {state1.Counters.EventsApplied}, duplicates {state1.Counters.DuplicatesSkipped}, unknown {state1.Counters.UnknownSkipped}");

            Assert.Equal(timeline, state1.Timeline.TimelineId);
            Assert.Equal(expectedLast, state1.LastSeq);
            Assert.Equal(expectedMarks.OrderBy(g => g), state1.Observations.Keys.OrderBy(g => g));
            Assert.All(state1.Observations.Keys, m => Assert.Equal(DurabilityState.Durable, state1.Runtime.DurabilityOf(m)));
            Assert.Equal(hash1, hash2);
            Assert.Equal(files1, files2);
            Assert.Equal(state1.LastSeq, state2.LastSeq);

            string tail = Path.Combine(copyDir, lastName + Recovery.CorruptTailSuffix);
            if (at == wholeEnd)
            {
                Assert.False(File.Exists(tail), $"cut '{name}' on a batch boundary left a corrupt tail");
            }
            else
            {
                Assert.True(File.Exists(tail), $"cut '{name}': no {Path.GetFileName(tail)}");
                Assert.Equal(last.AsSpan((int)wholeEnd, (int)(at - wholeEnd)).ToArray(), File.ReadAllBytes(tail));
            }
            JournalScenario.AssertSeq1ToN(JournalReader.ReadLine(copyDir).Events, expectedLast);
            if (name == "middle")
            {
                continueRoot = copyRoot;
                continueLastSeq = expectedLast;
            }
        }

        // The race goes on: a new process continues the cut line ("middle") from where the sim is now.
        string contDir = Path.Combine(continueRoot!, Path.GetFileName(dir));
        double lastSurviving = JournalReader.ReadLine(contDir).Events.Max(e => e.Header.SessionTime);
        var feed2 = new FeedSource(sim, Sub);
        var rig2 = Rig(continueRoot!, feed2);
        rig2.RunUntil(f => f.SessionTime >= 7120);
        Assert.Equal(timeline, rig2.History.Current.Timeline.TimelineId);
        rig2.Close();
        Assert.Empty(rig2.Faults);
        var events = JournalReader.ReadLine(contDir).Events;
        JournalScenario.AssertSeq1ToN(events);
        var restart = events[(int)continueLastSeq];
        Assert.Equal(RaceEventKind.TelemetryGapDetected, restart.Kind);
        var gap = restart.PayloadAs<TelemetryGapPayload>();
        foreach (var e in events.Take((int)continueLastSeq).Where(e => e.Header.SessionTime > gap.FromSessionTime))
            output.WriteLine($"surviving event after the gap start: Seq {e.Seq} {e.Kind} at {e.Header.SessionTime:0.000} (gap from {gap.FromSessionTime:0.000})");
        Assert.Equal((GapReason.ProcessRestart, feed2.FirstDelivered), (gap.Reason, gap.ToSessionTime));
        Assert.True(gap.FromSessionTime <= lastSurviving, $"gap from {gap.FromSessionTime} after the last journal time {lastSurviving}");
        if (strictFrom) Assert.Equal(lastSurviving, gap.FromSessionTime); // 06 §8.2 p.5: from the last time in the journal
        Assert.Single(events, e => e.Kind == RaceEventKind.TelemetryGapDetected && e.PayloadAs<TelemetryGapPayload>().Reason == GapReason.ProcessRestart);
        output.WriteLine($"SC-24 total {sw.Elapsed.TotalSeconds:0.0} s wall");
    }

    private (string Hash, RaceHistoryState State) Recover(string root)
    {
        using var ch = new RaceEventChannel();
        var engine = new HistoryEngine(ch, new HistoryEngineOptions
        {
            OnFault = (m, ex) => throw new Xunit.Sdk.XunitException(m + ": " + ex),
            Journal = new HistoryJournalOptions { LiveRoot = root, InitialMode = HistoryRecordingMode.LiveRaces, Time = new FakeTime() },
        });
        for (int guard = 0; guard < 1000 && engine.ProcessAvailable(); guard++) { }
        var st = engine.Current;
        string hash = CanonicalHash.Compute(st);
        engine.Dispose();
        return (hash, st);
    }

    private static void CopyDirectory(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (string f in Directory.EnumerateFiles(from)) File.Copy(f, Path.Combine(to, Path.GetFileName(f)));
    }

    // ================================================================ SC-25

    /// <summary>
    /// SC-25 (12 §4, 06 §14.4, AC-M-20, AC-M-23): recording on; 4 h of a synthetic online team race (SubSessionId ≠ 0)
    /// with a Pit Wall mark and the user's own-car choice; normal exit. The source is silent for 7 h of session time
    /// (the simulator drives on: every rival makes 3 stops with a driver change and a compound change). A new process
    /// restores the line (no window: the rig has none) and the same race comes back; separately, in a copy of the same
    /// folder, another race (another SubSessionId) comes.
    /// </summary>
    [Fact]
    [Trait("Test", "SC-25")]
    public void SC25_return_after_7_hours_continues_the_line_and_another_race_is_a_new_line() => RunSc25(backfill: false);

    /// <summary>SC-25, the laps of the 7 h gap only backfilled: laps seen + laps backfilled = laps driven (12 §4).</summary>
    [Fact]
    [Trait("Test", "SC-25")]
    public void SC25_laps_of_the_7_hour_gap_are_counted_as_Backfilled() => RunSc25(backfill: true);

    private void RunSc25(bool backfill)
    {
        const long SubA = 900_000_325, SubOther = 900_000_326;
        const double Observed = 4 * 3600, Absence = 7 * 3600;
        var sw = Stopwatch.StartNew();
        // Stops (scenario literals): car k on laps 90+k (seen), 190+2k, 290+3k, 360+k (in the absence), 470+k (after).
        var sim = QaSims.Team(seed: 251, cars: 6, durationSec: 24 * 3600, stopLaps: k => new[] { 90 + k, 190 + 2 * k, 290 + 3 * k, 360 + k, 470 + k });
        var feed = new FeedSource(sim, SubA) { LiveResults = true };
        string root = Root("sc25");
        var rig = Rig(root, feed);

        rig.RunUntil(f => f.SessionTime >= 600);
        int own = rig.History.Current.EntryIdByCarIdx[sim.PlayerIdx];
        rig.Enqueue(new SetOwnEntry(own));
        rig.RunUntil(f => sim.Player.LapCompleted >= 96);       // own stop on lap 91 is behind it
        var h0 = rig.History.Current;
        var ownVisit = Assert.Single(h0.EntryAt(own)!.Visits);
        var markId = new Guid("5c250000-0000-4000-8000-000000000025");
        rig.Enqueue(Mark(markId, own, ownVisit.VisitNumber));
        rig.RunUntil(f => f.SessionTime >= Observed);
        var timeline = rig.History.Current.Timeline.TimelineId;
        rig.Close();
        Assert.Empty(rig.Faults);
        string dir = JournalScenario.LineOf(root, timeline);
        var before = JournalReader.ReadLine(dir).Events;
        double lastBefore = before.Max(e => e.Header.SessionTime);
        long seqBefore = before.Count;
        var lapsBefore = sim.Cars.ToDictionary(c => c.Idx, c => c.LapCompleted);
        string otherRoot = Root("sc25-other");
        CopyDirectory(dir, Path.Combine(otherRoot, Path.GetFileName(dir)));
        var hashesBefore = JournalScenario.SegmentHashes(dir);

        // 7 h of session time without ApexHUD: the simulator drives on, nothing is delivered.
        var stopsInAbsence = sim.Cars.ToDictionary(c => c.Idx, _ => 0);
        var pitBefore = sim.Cars.ToDictionary(c => c.Idx, c => c.OnPitRoad);
        double until = sim.Time + Absence;
        while (sim.Time < until)
        {
            sim.Step();
            foreach (var c in sim.Cars)
            {
                if (c.OnPitRoad && !pitBefore[c.Idx]) stopsInAbsence[c.Idx]++;
                pitBefore[c.Idx] = c.OnPitRoad;
            }
        }
        output.WriteLine("stops in the absence (simulator truth): " + string.Join(", ", stopsInAbsence.Select(p => $"car {p.Key}: {p.Value}")));
        Assert.All(sim.Cars.Where(c => c.Idx != sim.PlayerIdx), c => Assert.InRange(stopsInAbsence[c.Idx], 2, 3));
        Assert.All(sim.Cars, c => Assert.False(c.OnPitRoad, $"car {c.Idx} on pit road at the end of the absence (precondition)"));

        // A new process: the line is restored, the same race comes back.
        var feed2 = new FeedSource(sim, SubA) { LiveResults = true };
        var rig2 = Rig(root, feed2);
        rig2.RunUntil(f => f.SessionTime >= lastBefore + Absence + 300);
        var h = rig2.History.Current;
        Assert.Equal(timeline, h.Timeline.TimelineId);
        Assert.Equal(RecordingState.Recording, h.Runtime.Recording); // collection and recording go on without a window
        double from = lastBefore, to = feed2.FirstDelivered;
        Assert.True(to - from >= Absence, $"gap {to - from:0.0} s shorter than 7 h");

        foreach (var c in sim.Cars)
        {
            var en = h.EntryAt(h.EntryIdByCarIdx[c.Idx])!;
            // Laps of the gap only backfilled, without time; no visit in the gap.
            Assert.DoesNotContain(en.Laps, l => l.CrossingTime > from && l.CrossingTime < to);
            if (backfill) Assert.True(en.Coverage.BackfilledLaps > 0, $"car {c.Idx}: no backfilled laps");
            Assert.DoesNotContain(en.Visits, v => (v.EntryTime > from && v.EntryTime < to) || (v.ExitTime > from && v.ExitTime < to));
            // The stint before the gap ends PartialEnd, the one after it starts PartialStart (05 §7.3).
            Assert.Contains(en.Stints, s => s.Coverage.HasFlag(CoverageFlags.PartialEnd) && !(s.EndTime > from));
            Assert.Contains(en.Stints, s => s.Coverage.HasFlag(CoverageFlags.PartialStart) && s.StartTime >= from);
            // Tyres: "?" or a range — never an exact age after 3 unseen stops.
            var age = TireReducer.Age(h, en, c.LapCompleted);
            Assert.NotEqual(TireAgeKind.Exact, age.Kind);
        }
        Assert.Equal(DurabilityState.Durable, h.Runtime.DurabilityOf(markId));
        Assert.Equal((own, OwnEntrySource.User), (h.OwnEntryId, h.OwnEntrySource));

        // Strategy: remaining stops of the rivals are an interval Lo…Hi and never 0 (≈ 12.9 h and ≈ 460 laps of the 24 h
        // race remain: at least one more stop by the stint lengths of the scenario, 100…110 laps).
        // DL-058 (user decision, variant 1): Hi ≥ Lo, not Hi > Lo. With one representative stint the 07 П7 interval may
        // collapse to a point (independent calculation in DL-058: car 3 5…5, car 2 5…6); it is not widened for the test.
        // Lo = Hi is not high confidence: the existing marks of an estimate and of incomplete data must stay.
        var comp = StrategyCalculator.Compute(h, rig2.Service.LiveSample, StrategySettings.Default, CancellationToken.None);
        int rivalsKnown = 0;
        foreach (var c in sim.Cars.Where(c => c.Idx != sim.PlayerIdx))
        {
            var es = comp.Entries[h.EntryIdByCarIdx[c.Idx]];
            if (es is null || !es.StopsRemaining.IsKnown) continue;
            rivalsKnown++;
            var n = es.StopsRemaining;
            output.WriteLine($"car {c.Idx}: stops remaining {n.Lo}…{n.Hi} (mid {n.Mid}; {n.Origin}, {n.Strength}, {n.Freshness}, flags {n.Flags}), " +
                $"capacity {es.StintCapacity.Lo}…{es.StintCapacity.Hi} ({es.StintCapacity.Origin}, {es.StintCapacity.Strength}), net position {es.NetPosition.Lo}…{es.NetPosition.Hi}");
            Assert.True(n.Lo >= 1, $"car {c.Idx}: remaining stops {n.Lo}");
            Assert.True(n.Hi >= n.Lo, $"car {c.Idx}: remaining stops {n.Lo}…{n.Hi}, Hi < Lo");
            // An estimate, not a fact: rival stops are a model with assumptions from the past (ValueOrigin, 03 §2.1).
            Assert.Equal(ValueOrigin.Estimated, n.Origin);
            Assert.Equal(ValueOrigin.Estimated, es.StintCapacity.Origin);
            // Not strong (07 §9 p.2): before the gap each rival completed one full stint (the stop on lap 90 + k); the next
            // stint is cut by the end of observation (PartialEnd) and the current one starts after the gap (PartialStart).
            // One full stint is "medium" for the capacity; the stops may be weaker still (the age of the current fuel stint
            // is known only from below after the gap), never stronger.
            Assert.Equal(Strength.Medium, es.StintCapacity.Strength);
            Assert.InRange(n.Strength, Strength.Weak, Strength.Medium);
            // The current stint of the rival is still marked incomplete: open, started after the gap, PartialStart.
            var current = h.EntryAt(h.EntryIdByCarIdx[c.Idx])!.Stints[^1];
            Assert.True(double.IsNaN(current.EndTime), $"car {c.Idx}: the current stint is closed");
            Assert.True(current.Coverage.HasFlag(CoverageFlags.PartialStart) && current.StartTime >= from,
                $"car {c.Idx}: current stint from {current.StartTime:0.000} ({current.Coverage}), gap from {from:0.000}");
        }

        // AC-M-23, QA-11-f3 (DL-065 p.4): the net position after the gap is never an improved number from the unknown.
        // Here every stop is a driver change, so E[S | тип] without one (07 §4.3) has no visit and E[L] may be "?"; then the
        // net position is "?" — no number, nothing improved. Whatever is shown is a valid range in the class, and a rival whose
        // current stint start was not seen is never Strong in it (DL-058). The relation against the full facts (a position
        // with the unknown is never better than the facts allow) is checked where E[L] is known:
        // UnknownDataNetPositionTests (the same 4 h + 7 h situation, watched with and without the gap).
        int classSize = comp.Entries.Count(e => e is not null), netKnown = 0;
        foreach (var es in comp.Entries.Where(e => e is not null))
        {
            var p = es!.NetPosition;
            output.WriteLine($"entry {es.EntryId}: net position {(p.IsKnown ? $"P{p.Lo}…P{p.Mid}…P{p.Hi} ({p.Strength})" : "?")}, " +
                             $"E[L] {(es.ExpectedStopLoss.IsKnown ? es.ExpectedStopLoss.Mid.ToString("0.000", CultureInfo.InvariantCulture) : "?")}");
            if (!p.IsKnown) continue;
            netKnown++;
            Assert.True(1 <= p.Lo && p.Lo <= p.Mid && p.Mid <= p.Hi && p.Hi <= classSize, $"entry {es.EntryId}: net position P{p.Lo}…P{p.Mid}…P{p.Hi} of {classSize}");
            if (es.EntryId != own) Assert.NotEqual(Strength.Strong, p.Strength);
        }
        output.WriteLine($"net positions shown: {netKnown} of {classSize}");
        output.WriteLine($"rivals with known remaining stops: {rivalsKnown} of {sim.Cars.Count - 1}; live sample {(rig2.Service.LiveSample is { } ls ? ls.Session + " at " + ls.SessionTime.ToString("0.0", CultureInfo.InvariantCulture) : "null")}; " +
            $"entries with a strategy: {comp.Entries.Count(e => e is not null)}; " + string.Join(", ", comp.Entries.Where(e => e is not null).Select(e => $"{e!.EntryId}: stops {e.StopsRemaining.Origin}, capacity {e.StintCapacity.Origin}")));
        // DL-059: the checks above are not vacuous. With live results the strategy knows the remaining stops of every
        // rival (5 of 5); without F2 (HIST-01-f4) the LateJoin of the continuation reset the base and none were known.
        Assert.Equal(sim.Cars.Count - 1, rivalsKnown);

        rig2.RunUntil(f => f.SessionTime >= lastBefore + Absence + 3600);
        rig2.Close();
        Assert.Empty(rig2.Faults);
        var events = JournalReader.ReadLine(dir).Events;
        JournalScenario.AssertSeq1ToN(events);
        var restarts = events.Where(e => e.Kind == RaceEventKind.TelemetryGapDetected && e.PayloadAs<TelemetryGapPayload>().Reason == GapReason.ProcessRestart).ToList();
        var restart = Assert.Single(restarts);
        Assert.Equal(seqBefore + 1, restart.Seq); // written first
        var gp = restart.PayloadAs<TelemetryGapPayload>();
        Assert.Equal(to, gp.ToSessionTime);
        Assert.True(gp.FromSessionTime <= from, $"gap from {gp.FromSessionTime} after the last journal time {from}"); // exact start: finding F1
        Assert.Equal(new[] { markId }, JournalScenario.MarksOf(events));
        Assert.Contains(events, e => e.Kind == RaceEventKind.OwnEntryAssigned && e.PayloadAs<OwnEntryAssignedPayload>().Source == OwnEntrySource.User);
        var st = rig2.History.Current;
        AssertSeenFromStartKeepNoPartialStart(events, seqBefore, h0, st, sim.Cars.Select(c => c.Idx), "SC-25");
        foreach (var c in sim.Cars)
        {
            var en = st.EntryAt(st.EntryIdByCarIdx[c.Idx])!;
            if (backfill) Assert.Equal(c.LapCompleted, en.Laps.Count + en.Coverage.BackfilledLaps); // laps seen + laps backfilled = laps driven
            if (backfill) Assert.True(en.Coverage.BackfilledLaps >= c.LapCompleted - lapsBefore[c.Idx] - 3600 / 99,
                $"car {c.Idx}: {en.Coverage.BackfilledLaps} backfilled");
        }

        // Separately: another race after the restart → a new line; the saved one is neither changed nor deleted.
        var other = QaSims.Team(seed: 252, cars: 4, durationSec: 3600, stopLaps: _ => Array.Empty<int>());
        var feed3 = new FeedSource(other, SubOther, versionOffset: 10_000);
        var rig3 = Rig(otherRoot, feed3);
        rig3.RunUntil(f => f.SessionTime >= 120);
        Assert.NotEqual(timeline, rig3.History.Current.Timeline.TimelineId);
        rig3.Close();
        var lines = RaceDirectory.ListLines(otherRoot);
        Assert.Equal(2, lines.Count);
        string savedDir = Path.Combine(otherRoot, Path.GetFileName(dir));
        Assert.True(Directory.Exists(savedDir));
        Assert.Equal(hashesBefore, JournalScenario.SegmentHashes(savedDir));
        Assert.Equal(seqBefore, JournalReader.ReadLine(savedDir).Events.Count);
        output.WriteLine($"SC-25 total {sw.Elapsed.TotalSeconds:0.0} s wall");
    }

    // ================================================================ SC-26

    /// <summary>
    /// SC-26 (12 §4, 06 §14.5, DL-027, AC-M-20): recording on; online race A (sub a) 2 h with marks; the user goes to
    /// race B (sub b) for 40 min; comes back to A, which went on meanwhile. Variant 1 without a restart of ApexHUD
    /// (SourceChanged), variant 2 with a restart between B and A (ProcessRestart). Expected: exactly two lines; while in
    /// B the files of A are there and A is not Aborted; on return the events go to A, the gap first with SessionTime
    /// bounds; Seq of A without holes; marks of A and B kept; laps of the gap only backfilled.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Test", "SC-26")]
    public void SC26_A_then_B_then_back_to_A_continues_A_with_the_gap_first(bool restart) => RunSc26(restart, backfill: false);

    /// <summary>SC-26, the laps of the gap only backfilled: laps seen + laps backfilled = laps driven (12 §4).</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Test", "SC-26")]
    public void SC26_laps_of_the_gap_are_counted_as_Backfilled(bool restart) => RunSc26(restart, backfill: true);

    private void RunSc26(bool restart, bool backfill)
    {
        const long SubA = 900_000_361, SubB = 900_000_362;
        const double TimeA = 2 * 3600, TimeB = 40 * 60;
        var sw = Stopwatch.StartNew();
        var simA = QaSims.Team(seed: 261, cars: 4, durationSec: 6 * 3600, stopLaps: k => new[] { 30 + k, 60 + k, 85 + k, 110 + k });
        var simB = QaSims.Team(seed: 262, cars: 3, durationSec: 3 * 3600, stopLaps: k => new[] { 12 + k });
        string root = Root(restart ? "sc26-restart" : "sc26");
        var feed = new FeedSource(simA, SubA) { LiveResults = true };
        var rig = Rig(root, feed);
        var markA = new Guid("5c260000-0000-4000-8000-0000000000a1");
        var markB = new Guid("5c260000-0000-4000-8000-0000000000b1");

        rig.RunUntil(f => f.SessionTime >= 1800);
        int ownA = rig.History.Current.EntryIdByCarIdx[simA.PlayerIdx];
        rig.Enqueue(Mark(markA, ownA, 1));
        rig.RunUntil(f => f.SessionTime >= TimeA);
        var hA0 = rig.History.Current;
        var a = hA0.Timeline.TimelineId;
        string aDir = JournalScenario.LineOf(root, a);

        feed.SwitchTo(simB, SubB, versionOffset: 10_000);
        rig.RunUntil(f => feed.Sim == simB && f.SessionTime >= 600);
        var b = rig.History.Current.Timeline.TimelineId;
        Assert.NotEqual(a, b);
        rig.Enqueue(Mark(markB, rig.History.Current.EntryIdByCarIdx[simB.PlayerIdx], 1));
        // While in B the files of A are there and A is not Aborted (06 §14.5).
        Assert.True(Directory.Exists(aDir));
        Assert.NotEqual(TimelineStatus.Aborted, JournalScenario.Manifest(aDir).Status);
        Assert.NotEmpty(JournalFormat.ListSegments(aDir));
        rig.RunUntil(f => f.SessionTime >= TimeB);

        // Race A went on meanwhile (the server clock of an online race keeps running).
        double resumeAt = simA.Time + TimeB;
        while (simA.Time < resumeAt) simA.Step();
        long aCountBefore = JournalReader.ReadLine(aDir).Events.Count;
        double lastEventA = JournalReader.ReadLine(aDir).Events.Max(e => e.Header.SessionTime);

        FeedSource feedA;
        JournalRig rigA;
        if (restart)
        {
            rig.Close();
            Assert.Empty(rig.Faults);
            aCountBefore = JournalReader.ReadLine(aDir).Events.Count;
            lastEventA = JournalReader.ReadLine(aDir).Events.Max(e => e.Header.SessionTime);
            feedA = new FeedSource(simA, SubA, versionOffset: 20_000) { LiveResults = true };
            rigA = Rig(root, feedA);
            rigA.RunUntil(f => f.SessionTime >= resumeAt + 600);
        }
        else
        {
            feed.SwitchTo(simA, SubA, versionOffset: 20_000);
            feedA = feed;
            rigA = rig;
            rigA.RunUntil(f => feed.Sim == simA && f.SessionTime >= resumeAt + 600);
        }
        Assert.Equal(a, rigA.History.Current.Timeline.TimelineId);
        double returnedAt = restart ? feedA.FirstDelivered : feedA.FirstAfterSwitch;
        rigA.Close();
        Assert.Empty(rigA.Faults);
        output.WriteLine($"SC-26 ({(restart ? "restart" : "no restart")}): {sw.Elapsed.TotalSeconds:0.0} s wall");

        Assert.Equal(2, RaceDirectory.ListLines(root).Count);
        var bDir = JournalScenario.LineOf(root, b);
        var aEvents = JournalReader.ReadLine(aDir).Events;
        JournalScenario.AssertSeq1ToN(aEvents);
        JournalScenario.AssertSeq1ToN(JournalReader.ReadLine(bDir).Events);
        Assert.Equal(new[] { markA }, JournalScenario.MarksOf(aEvents));
        Assert.Equal(new[] { markB }, JournalScenario.MarksOf(JournalReader.ReadLine(bDir).Events));

        var expected = restart ? GapReason.ProcessRestart : GapReason.SourceChanged;
        var first = aEvents.Skip((int)aCountBefore).First();
        Assert.Equal(RaceEventKind.TelemetryGapDetected, first.Kind);
        var gap = first.PayloadAs<TelemetryGapPayload>();
        Assert.Equal((expected, lastEventA, returnedAt), (gap.Reason, gap.FromSessionTime, gap.ToSessionTime));
        Assert.True(gap.ToSessionTime - gap.FromSessionTime >= TimeB, "the gap is shorter than the time spent in B");

        // Laps of the gap only backfilled (no lap with a crossing in the gap) and laps seen + backfilled = laps driven.
        var st = rigA.History.Current;
        foreach (var c in simA.Cars)
        {
            var en = st.EntryAt(st.EntryIdByCarIdx[c.Idx])!;
            Assert.DoesNotContain(en.Laps, l => l.CrossingTime > gap.FromSessionTime && l.CrossingTime < gap.ToSessionTime);
            if (backfill) Assert.Equal(c.LapCompleted, en.Laps.Count + en.Coverage.BackfilledLaps);
        }
        AssertSeenFromStartKeepNoPartialStart(aEvents, aCountBefore, hA0, st, simA.Cars.Select(c => c.Idx),
            $"SC-26 ({(restart ? "restart" : "no restart")})");
    }

    /// <summary>
    /// DL-059 (05 §7.3, the HIST-01-f4 exception): the source generation that continues the line reports
    /// <see cref="GapReason.LateJoin"/> after the continuation gap (precondition, else nothing is checked), yet the
    /// entries the line saw from the start keep their coverage: no <see cref="CoverageFlags.PartialStart"/> on the entry.
    /// </summary>
    private void AssertSeenFromStartKeepNoPartialStart(IReadOnlyList<RaceEvent> events, long seqBefore, RaceHistoryState before,
        RaceHistoryState after, IEnumerable<int> carIdxs, string label)
    {
        var lateJoins = events.Where(e => e.Seq > seqBefore && e.Kind == RaceEventKind.TelemetryGapDetected
            && e.PayloadAs<TelemetryGapPayload>().Reason == GapReason.LateJoin).ToList();
        output.WriteLine($"{label}: LateJoin of the continuation at Seq {string.Join(", ", lateJoins.Select(e => e.Seq))}");
        Assert.NotEmpty(lateJoins);
        foreach (int idx in carIdxs)
        {
            var b = before.EntryAt(before.EntryIdByCarIdx[idx])!;
            Assert.False(b.Coverage.Flags.HasFlag(CoverageFlags.PartialStart),
                $"{label}, car {idx}: PartialStart before the gap ({b.Coverage.Flags}); not seen from the start (precondition)");
            var en = after.EntryAt(after.EntryIdByCarIdx[idx])!;
            Assert.Equal(b.EntryId, en.EntryId);
            Assert.False(en.Coverage.Flags.HasFlag(CoverageFlags.PartialStart),
                $"{label}, car {idx}: entry coverage {en.Coverage.Flags} after the LateJoin of the continuation");
        }
    }

    /// <summary>
    /// SC-26, the unreliable matches (06 §14.5): the same sub-session a, but with a SessionTime below the last one in A's
    /// journal, or on another track. Each gives a third line; A is not changed (SHA-256 of its segments).
    /// </summary>
    [Theory]
    [InlineData("earlier")]
    [InlineData("other-track")]
    [Trait("Test", "SC-26")]
    public void SC26_same_sub_session_with_an_earlier_time_or_another_track_is_a_third_line_and_A_is_unchanged(string variant)
    {
        const long SubA = 900_000_363, SubB = 900_000_364;
        string root = Root("sc26-" + variant);
        var simA = QaSims.Team(seed: 263, cars: 4, durationSec: 3 * 3600, stopLaps: k => new[] { 4 + k });
        var simB = QaSims.Team(seed: 264, cars: 3, durationSec: 3600, stopLaps: _ => Array.Empty<int>());
        var feed = new FeedSource(simA, SubA) { LiveResults = true };
        var rig = Rig(root, feed);
        rig.RunUntil(f => f.SessionTime >= 900);
        var a = rig.History.Current.Timeline.TimelineId;
        feed.SwitchTo(simB, SubB, versionOffset: 10_000);
        rig.RunUntil(f => feed.Sim == simB && f.SessionTime >= 120);
        var b = rig.History.Current.Timeline.TimelineId;
        string aDir = JournalScenario.LineOf(root, a);
        var aHashes = JournalScenario.SegmentHashes(aDir);
        long aCount = JournalReader.ReadLine(aDir).Events.Count;

        // "earlier": a fresh copy of race A (same sub, same track) whose clock is below A's journal (300 s < 900 s);
        // "other-track": race A's sub on another track (TrackID 998 instead of the simulator's 999).
        var simA2 = QaSims.Team(seed: 263, cars: 4, durationSec: 3 * 3600, stopLaps: k => new[] { 4 + k });
        if (variant == "earlier") feed.SwitchTo(simA2, SubA, versionOffset: 20_000);
        else
        {
            while (simA.Time < 1100) simA.Step();
            feed.SwitchTo(simA, SubA, versionOffset: 20_000, trackId: 998);
        }
        rig.RunUntil(f => feed.Sim != simB && f.SessionTime >= (variant == "earlier" ? 300 : 1200));
        var c = rig.History.Current.Timeline.TimelineId;
        rig.Close();
        Assert.Empty(rig.Faults);

        Assert.NotEqual(a, c);
        Assert.NotEqual(b, c);
        Assert.Equal(3, RaceDirectory.ListLines(root).Count);
        Assert.Equal(aHashes, JournalScenario.SegmentHashes(aDir));
        Assert.Equal(aCount, JournalReader.ReadLine(aDir).Events.Count);
        Assert.NotEqual(TimelineStatus.Aborted, JournalScenario.Manifest(aDir).Status);
    }

    // ================================================================ HIST-06 review (DL-043)

    /// <summary>
    /// DL-043 (а): after a write error of the journal, when Incomplete could not reach the disk at that moment (the
    /// manifest write is refused; in the second case also the buffer of unwritten events overflows), another race closes
    /// the line: its manifest is Incomplete, never Closed (06 §8.2, DL-029, DL-030).
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Test", "HIST-06-review")]
    public void After_a_write_error_another_race_closes_the_line_Incomplete_not_Closed(bool overflow)
    {
        const long SubA = 900_000_371, SubB = 900_000_372;
        string root = Root(overflow ? "rec-a-overflow" : "rec-a");
        var simA = QaSims.Team(seed: 271, cars: 4, durationSec: 3600, stopLaps: k => new[] { 2 + k });
        var simB = QaSims.Team(seed: 272, cars: 3, durationSec: 3600, stopLaps: _ => Array.Empty<int>());
        var feed = new FeedSource(simA, SubA) { LiveResults = true };
        var files = new DiskFiles();
        var io = new FailingIo();
        var rig = Rig(root, feed, new JournalRigOptions { Files = files, Io = io, MaxUnwrittenEvents = overflow ? 64 : 1 << 18 });
        rig.RunUntil(f => f.SessionTime >= 120);
        var a = rig.History.Current.Timeline.TimelineId;
        string aDir = JournalScenario.LineOf(root, a);
        Assert.Equal(TimelineStatus.Active, JournalScenario.Manifest(aDir).Status);

        io.WriteAtomicFails = StorageKit.Denied();
        files.FailWrites = new IOException("synthetic write failure");
        rig.Enqueue(Mark(new Guid("5c2a0000-0000-4000-8000-0000000000a1"), 0, 1)); // flushed at once: the write fails now (06 §7)
        rig.RunUntil(f => f.SessionTime >= (overflow ? 1500 : 125)); // overflow: far more than 64 events pending (laps, results)
        Assert.Equal(RecordingState.MemoryOnly, rig.History.Current.Runtime.Recording);
        Assert.Equal(TimelineStatus.Active, JournalScenario.Manifest(aDir).Status); // Incomplete did not reach the disk
        Assert.True(rig.History.Diagnostics.Journal.ManifestWriteFailures >= 1);

        io.WriteAtomicFails = null;   // the manifest can be written again; the segment writes still fail (< 30 s: no retry)
        feed.SwitchTo(simB, SubB, versionOffset: 10_000);
        rig.RunUntil(f => feed.Sim == simB && f.SessionTime >= 5);
        Assert.NotEqual(a, rig.History.Current.Timeline.TimelineId);
        var m = JournalScenario.Manifest(aDir);
        output.WriteLine($"A: {m.Status}, {m.Manifest.IncompleteReason}, close {m.CloseReason}");
        Assert.Equal(TimelineStatus.Incomplete, m.Status);
        Assert.NotEqual(IncompleteReason.None, m.Manifest.IncompleteReason);
        files.FailWrites = null;
        rig.Close();
        Assert.Equal(TimelineStatus.Incomplete, JournalScenario.Manifest(aDir).Status);
    }

    /// <summary>DL-043 (б), DL-030: a line with a TelemetryGapDetected written into it, closed by another race, is Closed.</summary>
    [Fact]
    [Trait("Test", "HIST-06-review")]
    public void A_line_with_a_recorded_gap_closed_by_another_race_is_Closed()
    {
        const long SubA = 900_000_373, SubB = 900_000_374;
        string root = Root("rec-b");
        var simA = QaSims.Team(seed: 273, cars: 4, durationSec: 3600, stopLaps: _ => Array.Empty<int>());
        var simB = QaSims.Team(seed: 274, cars: 3, durationSec: 3600, stopLaps: _ => Array.Empty<int>());
        var feed = new FeedSource(simA, SubA) { BlackoutWhen = s => s.Time >= 200, BlackoutSeconds = 5 };
        var rig = Rig(root, feed);
        rig.RunUntil(f => f.SessionTime >= 300);
        var a = rig.History.Current.Timeline.TimelineId;
        var (gFrom, gTo) = Assert.Single(feed.Blackouts);
        feed.SwitchTo(simB, SubB, versionOffset: 10_000);
        rig.RunUntil(f => feed.Sim == simB && f.SessionTime >= 30);
        rig.Close();
        Assert.Empty(rig.Faults);

        string aDir = JournalScenario.LineOf(root, a);
        var events = JournalReader.ReadLine(aDir).Events;
        var stale = Assert.Single(events, e => e.Kind == RaceEventKind.TelemetryGapDetected && e.PayloadAs<TelemetryGapPayload>().Reason == GapReason.SourceStale);
        Assert.Equal((gFrom, gTo), (stale.PayloadAs<TelemetryGapPayload>().FromSessionTime, stale.PayloadAs<TelemetryGapPayload>().ToSessionTime));
        var m = JournalScenario.Manifest(aDir);
        Assert.Equal((TimelineStatus.Closed, LineCloseReason.NewRace, IncompleteReason.None), (m.Status, m.CloseReason, m.Manifest.IncompleteReason));
    }

    /// <summary>
    /// DL-043 (в): A in source generation 1 (config Live) → B in generation 2 (another configuration whose source is also a
    /// Live one, another sub-session) → A in generation 3: the line of A goes on with TelemetryGapDetected{SourceChanged}
    /// first; two lines; Seq of A 1…n.
    /// </summary>
    [Fact]
    [Trait("Test", "HIST-06-review")]
    public void A_gen1_then_B_gen2_Live_then_A_gen3_continues_the_line_of_A() => RunGenerations(strict: false);

    /// <summary>DL-043 (в), strict: the first event of the return is the SourceChanged gap with SessionTime bounds.</summary>
    [Fact]
    [Trait("Test", "HIST-06-review")]
    public void A_gen1_then_B_gen2_Live_then_A_gen3_continues_A_with_SourceChanged_first() => RunGenerations(strict: true);

    private void RunGenerations(bool strict)
    {
        const long SubA = 900_000_375, SubB = 900_000_376;
        string root = Root("rec-c");
        var simA = QaSims.Team(seed: 275, cars: 4, durationSec: 3600, stopLaps: k => new[] { 3 + k });
        var simB = QaSims.Team(seed: 276, cars: 3, durationSec: 3600, stopLaps: _ => Array.Empty<int>());
        var feedA = new FeedSource(simA, SubA);
        var feedB = new FeedSource(simB, SubB, versionOffset: 10_000);
        var rig = Rig(root, cfg => cfg.Source == SourceChoice.Scenario ? feedB : feedA);
        rig.RunUntil(f => f.SessionTime >= 600);
        var a = rig.History.Current.Timeline.TimelineId;
        Assert.Equal(1, rig.History.Current.Timeline.SourceGeneration);

        rig.Service.Configure(new TelemetryConfig { Source = SourceChoice.Scenario, ScenarioId = "qa11-b", EmitRaceEvents = true });
        rig.RunUntil(f => feedB.Delivered > 0 && f.SessionTime >= 120);
        var b = rig.History.Current.Timeline.TimelineId;
        Assert.NotEqual(a, b);
        Assert.Equal(2, rig.History.Current.Timeline.SourceGeneration);
        while (simA.Time < 600 + 130) simA.Step(); // A went on meanwhile
        string aDir = JournalScenario.LineOf(root, a);
        long aCount = JournalReader.ReadLine(aDir).Events.Count;
        double lastEventA = JournalReader.ReadLine(aDir).Events.Max(e => e.Header.SessionTime);

        long before = feedA.Delivered;
        rig.Service.Configure(new TelemetryConfig { Source = SourceChoice.Live, EmitRaceEvents = true });
        rig.RunUntil(f => feedA.Delivered > before + 600);
        Assert.Equal(a, rig.History.Current.Timeline.TimelineId);
        Assert.Equal(3, rig.History.Current.Timeline.SourceGeneration);
        double returnedAt = feedA.FirstAfterConnect;
        rig.Close();
        Assert.Empty(rig.Faults);

        Assert.Equal(2, RaceDirectory.ListLines(root).Count);
        var events = JournalReader.ReadLine(aDir).Events;
        JournalScenario.AssertSeq1ToN(events);
        foreach (var e in events.Skip((int)aCount - 2).Take(6))
            output.WriteLine($"A Seq {e.Seq} {e.Kind} at {e.Header.SessionTime:0.000}" + (e.Kind == RaceEventKind.TelemetryGapDetected ? $" {e.PayloadAs<TelemetryGapPayload>().Reason} {e.PayloadAs<TelemetryGapPayload>().FromSessionTime:0.000}…{e.PayloadAs<TelemetryGapPayload>().ToSessionTime:0.000} gen {e.PayloadAs<TelemetryGapPayload>().SourceGeneration}" : ""));
        if (!strict) return;
        var first = events.Skip((int)aCount).First();
        Assert.Equal(RaceEventKind.TelemetryGapDetected, first.Kind);
        var gap = first.PayloadAs<TelemetryGapPayload>();
        Assert.Equal((GapReason.SourceChanged, lastEventA, returnedAt), (gap.Reason, gap.FromSessionTime, gap.ToSessionTime));
        Assert.Equal(3, gap.SourceGeneration);
    }

    // ================================================================ B-14 (class A)

    /// <summary>
    /// B-14 (11 §3): recovery of a 24 h race ≤ 2 s. A synthetic journal of the 06 §5.3 size (60 cars, 1:45 laps: 49 380
    /// laps, 8 400 pit transitions, 5 000 flag changes, 62 841 events) is written by the engine with recording on; then a
    /// new engine recovers it (scan, fold, Active → Recovered) from a fresh copy, 1 warm-up and 5 measured runs. Class A
    /// (11 §5): wall clock on the agent's machine, other agents may load it at the same time.
    /// </summary>
    [Fact]
    [Trait("Test", "B-14")]
    public void B14_recovery_of_a_synthetic_24_h_journal_is_measured_class_A()
    {
        const int Cars = 60, Laps = 823, StopEvery = 23, Stops = 35, Flags = 5000;
        const double Lap = 105;
        string root = Root("b14-source");
        var src = Drafts.Src(1);
        var drafts = new List<(double T, RaceEventDraft D)>(64_000) { (0, Drafts.Session(src, 0, 900_000_314)) };
        for (int c = 0; c < Cars; c++) drafts.Add((0, Drafts.Entry(src, 0, 520_000_000 + c, c)));
        for (int c = 0; c < Cars; c++)
        {
            int visit = 0;
            for (int lap = 1; lap <= Laps; lap++)
            {
                double t = lap * Lap + c * 0.1;
                drafts.Add((t, Drafts.Lap(src, t, c, lap)));
                if (lap % StopEvery == 0 && lap / StopEvery <= Stops)
                {
                    visit++;
                    drafts.Add((t + 1, Pit(src, RaceEventKind.PitEntered, t + 1, c, visit, lap + 1, 0.01)));
                    drafts.Add((t + 9, Pit(src, RaceEventKind.PitStallReached, t + 9, c, visit, lap + 1, 0.08)));
                    drafts.Add((t + 49, Pit(src, RaceEventKind.PitStallLeft, t + 49, c, visit, lap + 1, 0.08)));
                    drafts.Add((t + 57, Pit(src, RaceEventKind.PitExited, t + 57, c, visit, lap + 1, 0.14)));
                }
            }
        }
        for (uint i = 1; i <= Flags; i++) drafts.Add((i * 17.28, Drafts.Flag(src, i * 17.28, i)));
        var ordered = drafts.OrderBy(d => d.T).Select(d => d.D).ToList();
        int n = ordered.Count;
        Assert.Equal(1 + Cars + Cars * Laps + Cars * Stops * 4 + Flags, n); // 62 841 (06 §5.3: ≈ 63 000)

        var time = new FakeTime();
        using (var ch = new RaceEventChannel())
        {
            var writer = new HistoryEngine(ch, new HistoryEngineOptions
            {
                OnFault = (m, ex) => throw new Xunit.Sdk.XunitException(m + ": " + ex),
                Journal = new HistoryJournalOptions { LiveRoot = root, InitialMode = HistoryRecordingMode.LiveRaces, Time = time },
            });
            ch.BeginGeneration(1);
            for (int i = 0; i < n; i += 4096)
            {
                for (int k = i; k < Math.Min(n, i + 4096); k++) Assert.True(ch.TryWrite(ordered[k]));
                for (int g = 0; g < 1000 && writer.ProcessAvailable(); g++) { }
                time.Advance(TimeSpan.FromSeconds(1));
            }
            for (int g = 0; g < 1000 && writer.ProcessAvailable(); g++) { }
            Assert.Equal(n, writer.Current.LastSeq);
            writer.Dispose();
        }
        string dir = Assert.Single(RaceDirectory.ListLines(root));
        long bytes = Directory.EnumerateFiles(dir).Sum(f => new FileInfo(f).Length);

        var runs = new List<double>();
        for (int run = 0; run < 6; run++)
        {
            string copy = Root("b14-run" + run);
            CopyDirectory(dir, Path.Combine(copy, Path.GetFileName(dir)));
            using var ch = new RaceEventChannel();
            var sw = Stopwatch.StartNew();
            var engine = new HistoryEngine(ch, new HistoryEngineOptions
            {
                OnFault = (m, ex) => throw new Xunit.Sdk.XunitException(m + ": " + ex),
                Journal = new HistoryJournalOptions { LiveRoot = copy, InitialMode = HistoryRecordingMode.LiveRaces, Time = new FakeTime() },
            });
            for (int g = 0; g < 1000 && engine.ProcessAvailable() && engine.Current.LastSeq < n; g++) { }
            sw.Stop();
            Assert.Equal(n, engine.Current.LastSeq);
            Assert.Equal(TimelineStatus.Recovered, JournalScenario.Manifest(Path.Combine(copy, Path.GetFileName(dir))).Status);
            engine.Dispose();
            if (run > 0) runs.Add(sw.Elapsed.TotalMilliseconds);
        }
        runs.Sort();
        output.WriteLine($"B-14 class A: recovery of {n} events ({bytes / 1024.0:0} KiB on disk), 5 runs after a warm-up: " +
                         $"min {runs[0]:0} ms, median {runs[2]:0} ms, max {runs[^1]:0} ms (limit 2000 ms); " +
                         $"{Environment.ProcessorCount} logical CPUs, other agents may load the machine");
        Assert.True(runs[2] <= 2000, $"B-14: median recovery {runs[2]:0} ms > 2 s (class A)");
    }

    private static RaceEventDraft Pit(RaceEventSource src, RaceEventKind kind, double t, int carIdx, int visit, int lap, double pct) =>
        RaceEventDraft.Create(kind, t, 2, -1, carIdx, ValueOrigin.Measured, EventQuality.None,
            new PitTransitionPayload { VisitNumber = visit, Lap = lap, LapDistPct = pct }, null, src);

}

// ==================================================================== shared rig (QA-11)

/// <summary>Journal helpers over the files (independent readers, 12 §3 в).</summary>
internal static class JournalScenario
{
    public static string LineOf(string root, Guid timeline) =>
        RaceDirectory.ListLines(root).Single(d => RaceManifestFile.Read(d).Line!.TimelineId == timeline);

    public static RaceLineManifest Manifest(string dir) => RaceManifestFile.Read(dir).Line!;

    /// <summary>Seq read back from the disk is 1…n: no hole, no repeat (05 §7.2).</summary>
    public static void AssertSeq1ToN(IReadOnlyList<RaceEvent> events, long? n = null)
    {
        if (n is { } count) Assert.Equal(count, events.Count);
        for (int i = 0; i < events.Count; i++)
            if (events[i].Seq != i + 1) Assert.Fail($"Seq {events[i].Seq} at position {i + 1}");
    }

    public static Guid[] MarksOf(IEnumerable<RaceEvent> events) =>
        events.Where(e => e.Kind == RaceEventKind.ManualObservationAdded).Select(e => e.PayloadAs<ObservationAddedPayload>().ObservationId).ToArray();

    public static SortedDictionary<string, string> SegmentHashes(string dir)
    {
        var map = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var (_, path) in JournalFormat.ListSegments(dir)) map[Path.GetFileName(path)] = Convert.ToHexString(SHA256.HashData(JournalKit.ReadShared(path)));
        return map;
    }
}

/// <summary>Synthetic online team races built from the public simulator fields (flat 100 s class, no lap noise).</summary>
internal static class QaSims
{
    public static RaceSimulator Team(int seed, int cars, double durationSec, Func<int, IEnumerable<int>> stopLaps,
        float stopSeconds = 40f, bool swaps = true, Dictionary<(int Car, int Lap), float>? stopSecondsOnLap = null)
    {
        var cls = new SimClass { Id = 1, ShortName = "GTP", ColorHex = "0x33ceff", EstLap = EnduranceScenarios.AnalyticLapSeconds, Shape = 0f };
        var sim = new RaceSimulator
        {
            Seed = seed,
            TrackName = "Simulated Analytic Circuit",
            LapTimeNoise = 0,
            PreRaceSeconds = 0,
            TankLiters = 120f,
            PlayerStartFuel = 110f,
            RefuelTo = 110f,
            PlayerBurnPerLap = 1.0f,
            TeamRacing = true,
        };
        for (int idx = 1; idx <= cars; idx++)
        {
            var car = new SimCar
            {
                Idx = idx,
                Name = EnduranceScenarios.DriverName(idx, 0),
                UserId = EnduranceScenarios.DriverUserId(idx, 0),
                Number = idx.ToString(CultureInfo.InvariantCulture),
                CarScreenName = "Sim Prototype",
                Class = cls,
                Pace = 1f + 0.002f * idx,
                IRating = 2000 + idx,
                Team = new SimTeam { TeamId = EnduranceScenarios.TeamId(idx), Name = EnduranceScenarios.TeamName(idx) },
                PitStopSeconds = stopSeconds,
            };
            int n = 0;
            foreach (int lap in stopLaps(idx))
            {
                n++;
                car.PitOnLaps.Add(lap);
                if (stopSecondsOnLap is not null && stopSecondsOnLap.TryGetValue((idx, lap), out float s)) car.PitStopSecondsOnLap[lap] = s;
                if (swaps && stopSeconds >= RaceSimulator.DriverSwapSeconds)
                {
                    sim.DriverSwaps.Add(new SimDriverSwap
                    {
                        CarIdx = idx, OnLap = lap, NewName = EnduranceScenarios.DriverName(idx, n % 3), NewUserId = EnduranceScenarios.DriverUserId(idx, n % 3),
                    });
                    car.TireCompoundOnStop[lap] = n % 2;
                }
            }
            sim.Cars.Add(car);
        }
        sim.PlayerIdx = 1;
        sim.Sessions.Add(new SimSession { Type = "Race", Laps = 0, DurationSec = durationSec });
        return sim;
    }
}

/// <summary>Options of <see cref="JournalRig"/>.</summary>
internal sealed class JournalRigOptions
{
    public DiskFiles? Files { get; init; }
    public IStorageIo? Io { get; init; }
    public int MaxUnwrittenEvents { get; init; } = 1 << 18;
    public int ChannelCapacity { get; init; } = RaceEventChannel.DefaultCapacity;
    /// <summary>The history reads the channel every n-th built frame (1 for the 16-slot SC-23 channel).</summary>
    public int SyncEveryFrames { get; init; } = 30;
    public bool TapWrites { get; init; }
}

/// <summary>A built frame as the rig's stop condition sees it (telemetry thread, before the frame's events go to the channel).</summary>
internal readonly record struct JournalFrame(long Frame, double SessionTime);

/// <summary>
/// The QA-04 lockstep with the history journal on. The service runs on its own thread as in the app; after every built
/// frame (<see cref="TelemetryServiceOptions.AfterBuild"/>, before the frame's events go to the channel) the telemetry
/// thread hands over to the test thread every <see cref="JournalRigOptions.SyncEveryFrames"/> frames or at the stop
/// condition, and waits. The test thread then advances the journal clock to frames / 60 s and drains the channel into the
/// history (<see cref="HistoryEngine.ProcessAvailable"/>): the journal IO runs on the test thread, never on the telemetry
/// thread (05 §7.4, the writer refuses it). So at a stop at frame N the history holds frames ≤ N − 1.
/// <para><see cref="Close"/> is the normal exit of 05 §7.5 (service stops, channel completed, history final pass with the
/// journal); <see cref="Crash"/> is a dying process (no final pass, the segment files dropped).</para>
/// </summary>
internal sealed class JournalRig : IDisposable
{
    public const double Hz = RaceSimulator.Hz;

    private readonly AutoResetEvent _turn = new(false);
    private readonly AutoResetEvent _back = new(false);
    private readonly ManualResetEventSlim _disposing = new(false);
    private readonly string _work;
    private readonly int _syncEvery;
    private readonly FakeTime _time = new();
    private readonly List<FeedSource> _feeds = new();
    private volatile Func<JournalFrame, bool>? _stop;
    private volatile bool _stopHit;
    private Exception? _error;
    private long _frames, _synced;
    private double _clock;
    private bool _started, _ended, _crashed;

    static JournalRig() => Log.FilePath = null;

    public JournalRig(string liveRoot, Func<TelemetryConfig, ITelemetrySource?> factory, JournalRigOptions? options = null)
    {
        var o = options ?? new JournalRigOptions();
        _syncEvery = Math.Max(1, o.SyncEveryFrames);
        _work = Path.Combine(Path.GetTempPath(), "ApexHUD.Tests", "qa11-work-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_work);
        Files = o.Files ?? new DiskFiles();
        Channel = new RaceEventChannel(o.ChannelCapacity);
        Tap = new TapChannel(Channel, o.TapWrites);
        History = new HistoryEngine(Tap, new HistoryEngineOptions
        {
            OnFault = (m, ex) => Faults.Add(m + ": " + ex.Message),
            DisposeBudget = TimeSpan.FromSeconds(60),
            Journal = new HistoryJournalOptions
            {
                LiveRoot = liveRoot,
                InitialMode = HistoryRecordingMode.LiveRaces,
                Time = _time,
                Io = o.Io,
                MaxUnwrittenEvents = o.MaxUnwrittenEvents,
                Writer = new JournalWriterOptions { OpenFile = Files.Open },
            },
        });
        Service = new TelemetryService(new TelemetryConfig { Source = SourceChoice.Live, EmitRaceEvents = true }, new TelemetryServiceOptions
        {
            SourceFactory = cfg =>
            {
                var s = factory(cfg);
                if (s is FeedSource f && !_feeds.Contains(f)) _feeds.Add(f);
                return s;
            },
            RaceEvents = Tap,
            AfterBuild = Gate,
            StaleAfterSeconds = 0,     // unpaced: a withheld frame is stale at once (as RigOptions)
            DisableTrackMap = true,
            RefuelRates = new RefuelRateStore(_work),
        });
    }

    public RaceEventChannel Channel { get; }
    public TapChannel Tap { get; }
    public HistoryEngine History { get; }
    public TelemetryService Service { get; }
    public DiskFiles Files { get; }
    public List<string> Faults { get; } = new();
    public long Frames => Interlocked.Read(ref _frames);

    /// <summary>While set the history does not read the channel (SC-23: losses pending at completion).</summary>
    public bool ReaderPaused { get; set; }

    /// <summary>Runs the pipeline until <paramref name="stop"/> holds at a built frame; the rig is then paused there.</summary>
    public void RunUntil(Func<JournalFrame, bool> stop, TimeSpan? wallTimeout = null)
    {
        if (_ended) throw new InvalidOperationException("the rig has ended");
        ThrowIfFailed();
        _stop = stop;
        if (!_started)
        {
            _started = true;
            Service.Start();
        }
        else
        {
            _back.Set();
        }
        var limit = Stopwatch.StartNew();
        var timeout = wallTimeout ?? TimeSpan.FromMinutes(10);
        while (true)
        {
            var left = timeout - limit.Elapsed;
            if (left <= TimeSpan.Zero || !_turn.WaitOne(left))
                throw new Xunit.Sdk.XunitException($"journal rig: condition not reached (frames {Frames}, faults: {string.Join("; ", Faults)})");
            ThrowIfFailed();
            Sync();
            if (_stopHit)
            {
                _stopHit = false;
                return;
            }
            _back.Set();
        }
    }

    /// <summary>Paused: a Pit Wall command through the engine's queue, applied (and, for a mark, flushed) at once.</summary>
    public void Enqueue(RaceCommand command)
    {
        Assert.True(History.TryEnqueue(command));
        for (int guard = 0; guard < 10_000 && History.ProcessAvailable(); guard++) { }
    }

    /// <summary>The normal exit (05 §7.5): the sources stop, the service ends, the channel is completed, final pass.</summary>
    public void Close()
    {
        if (_ended) return;
        _ended = true;
        foreach (var f in _feeds) f.Halt();
        _disposing.Set();
        Service.Dispose();
        Channel.Complete();
        Sync(drain: false);
        History.Dispose();
    }

    /// <summary>The process dies: no final pass, no manifest change, the open segment files are dropped.</summary>
    public void Crash()
    {
        if (_ended) return;
        _ended = _crashed = true;
        foreach (var f in _feeds) f.Halt();
        _disposing.Set();
        Service.Dispose();
        Files.KillAll();
    }

    public void Dispose()
    {
        if (!_crashed) Close();
        else
        {
            _disposing.Set();
            Service.Dispose();
        }
        Channel.Dispose();
        _turn.Dispose();
        _back.Dispose();
        try { Directory.Delete(_work, true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private void Sync(bool drain = true)
    {
        double target = Interlocked.Read(ref _frames) / Hz;
        if (target > _clock)
        {
            _time.Advance(TimeSpan.FromSeconds(target - _clock));
            _clock = target;
        }
        if (drain && !ReaderPaused)
            for (int guard = 0; guard < 10_000 && History.ProcessAvailable(); guard++) { }
    }

    private void Gate(SnapshotBuilder builder, BuildOptions options, TelemetryFrame frame)
    {
        if (_error is not null || _disposing.IsSet) return;
        try
        {
            long n = Interlocked.Increment(ref _frames);
            var stop = _stop;
            bool hit = stop is not null && stop(new JournalFrame(n, frame.ReadDouble("SessionTime")));
            if (!hit && n - _synced < _syncEvery) return;
            _synced = n;
            if (hit)
            {
                _stop = null;
                _stopHit = true;
            }
            _turn.Set();
            WaitHandle.WaitAny(new[] { _back, _disposing.WaitHandle });
        }
        catch (Exception ex)
        {
            _error = ex;
            try { _turn.Set(); } catch (ObjectDisposedException) { }
        }
    }

    private void ThrowIfFailed()
    {
        if (_error is { } e) throw new Xunit.Sdk.XunitException("journal rig: stop condition or pipeline step failed: " + e);
    }
}

/// <summary>
/// A simulator as an online iRacing source (Kind Live, SubSessionId and TrackID of the test, unpaced: one 60 Hz step per
/// read). It can switch to another race (the user leaves A and joins B: Disconnected, then the other session), withhold
/// frames for a while (a telemetry blackout: the simulator drives on, the service reads NoNewData) and halt (no new
/// frame after the current one). It records the session times it delivered — the simulator's truth for the oracles.
/// </summary>
internal sealed class FeedSource : ITelemetrySource
{
    private readonly object _gate = new();
    private (RaceSimulator Sim, long Sub, int Track, int Offset)? _pending;
    private RaceSimulator _sim;
    private long _sub;
    private int _track;
    private int _offset;
    private int _lastTick = -1;
    private volatile bool _halted;
    private double _blackoutUntil = double.NaN;
    private double _blackoutFrom = double.NaN;
    private bool _afterConnect, _afterSwitch;
    private string? _yaml;
    private int _yamlVersion = int.MinValue;

    public FeedSource(RaceSimulator sim, long subSessionId, int trackId = 999, int versionOffset = 0, DataSourceKind kind = DataSourceKind.Live)
    {
        _sim = sim;
        _sub = subSessionId;
        _track = trackId;
        _offset = versionOffset;
        Kind = kind;
    }

    public RaceSimulator Sim => Volatile.Read(ref _sim);
    public DataSourceKind Kind { get; }
    public string Description => "QA-11 FEED";
    public bool IsConnected { get; private set; }
    public int SessionInfoVersion => _sim.SessionInfoVersion + _offset + _resultsEpoch;

    /// <summary>
    /// Live race results in the session info, as iRacing publishes them during an online race (ResultsPositions with
    /// LapsComplete, refreshed about once a second when a lap count changed); the simulator itself writes results only at
    /// the end of a session. Needed for the laps of a gap to be counted as backfilled (05 §7.3, 06 §14.4).
    /// </summary>
    public bool LiveResults { get; init; }

    /// <summary>Withhold frames for <see cref="BlackoutSeconds"/> of simulator time once this holds (telemetry thread).</summary>
    public Func<RaceSimulator, bool>? BlackoutWhen { get; set; }
    public double BlackoutSeconds { get; set; }
    /// <summary>Called with the simulator at every withheld step (telemetry thread).</summary>
    public Action<RaceSimulator>? DuringBlackout { get; set; }
    /// <summary>Called with the simulator at the start of a blackout (one step after the last delivered frame; true) and at the first frame after it (false).</summary>
    public Action<RaceSimulator, bool>? AtBlackoutBoundary { get; set; }

    /// <summary>Blackouts as (SessionTime of the last frame before, SessionTime of the first frame after).</summary>
    public List<(double From, double To)> Blackouts { get; } = new();
    public double FirstDelivered { get; private set; } = double.NaN;
    public double LastDelivered { get; private set; } = double.NaN;
    /// <summary>SessionTime of the first frame after the latest connect.</summary>
    public double FirstAfterConnect { get; private set; } = double.NaN;
    /// <summary>SessionTime of the first frame after the latest <see cref="SwitchTo"/>.</summary>
    public double FirstAfterSwitch { get; private set; } = double.NaN;
    public long Delivered { get; private set; }

    /// <summary>No new frame after the current one (the rig is ending).</summary>
    public void Halt() => _halted = true;

    /// <summary>The user leaves the current race and joins another one (or comes back): Disconnected, then that session.</summary>
    public void SwitchTo(RaceSimulator sim, long subSessionId, int versionOffset, int trackId = 999)
    {
        lock (_gate) _pending = (sim, subSessionId, trackId, versionOffset);
    }

    public bool TryConnect()
    {
        lock (_gate)
        {
            if (_pending is { } p)
            {
                Volatile.Write(ref _sim, p.Sim);
                _sub = p.Sub;
                _track = p.Track;
                _offset = p.Offset;
                _pending = null;
                _afterSwitch = true;
                _yaml = null;
            }
        }
        _lastTick = -1;
        if (LiveResults) RefreshResults(force: true);
        _afterConnect = true;
        IsConnected = true;
        return true;
    }

    public void Disconnect() => IsConnected = false;

    public FrameReadResult ReadNext(int timeoutMs, out TelemetryFrame? frame) => ReadNext(timeoutMs, out frame, CancellationToken.None);

    public FrameReadResult ReadNext(int timeoutMs, out TelemetryFrame? frame, CancellationToken cancel)
    {
        frame = null;
        if (!IsConnected) return FrameReadResult.Disconnected;
        if (_halted) return FrameReadResult.NoNewData;
        lock (_gate)
        {
            if (_pending is not null)
            {
                IsConnected = false;
                return FrameReadResult.Disconnected;
            }
        }
        _sim.Step();
        bool closing = false;
        if (!double.IsNaN(_blackoutUntil))
        {
            if (_sim.Time < _blackoutUntil)
            {
                DuringBlackout?.Invoke(_sim);
                return FrameReadResult.NoNewData;
            }
            _blackoutUntil = double.NaN;
            closing = true;
        }
        else if (BlackoutWhen is { } when && when(_sim))
        {
            BlackoutWhen = null;
            _blackoutUntil = _sim.Time + BlackoutSeconds;
            _blackoutFrom = LastDelivered;
            AtBlackoutBoundary?.Invoke(_sim, true); // 1/60 s after the last delivered frame
            DuringBlackout?.Invoke(_sim);
            return FrameReadResult.NoNewData;
        }
        var f = _sim.Frame;
        if (f.Tick == _lastTick) return FrameReadResult.NoNewData;
        _lastTick = f.Tick;
        double t = f.ReadDouble("SessionTime");
        if (closing)
        {
            Blackouts.Add((_blackoutFrom, t));
            AtBlackoutBoundary?.Invoke(_sim, false);
        }
        if (double.IsNaN(FirstDelivered)) FirstDelivered = t;
        if (_afterConnect)
        {
            _afterConnect = false;
            FirstAfterConnect = t;
        }
        if (_afterSwitch)
        {
            _afterSwitch = false;
            FirstAfterSwitch = t;
        }
        LastDelivered = t;
        Delivered++;
        if (LiveResults && ++_sinceResults >= 60) RefreshResults(force: false);
        frame = f;
        return FrameReadResult.NewFrame;
    }

    public string GetSessionInfoYaml()
    {
        int v = SessionInfoVersion;
        if (_yaml is null || v != _yamlVersion)
        {
            _yaml = _sim.Yaml
                .Replace(" SubSessionID: 9001\n", " SubSessionID: " + _sub.ToString(CultureInfo.InvariantCulture) + "\n", StringComparison.Ordinal)
                .Replace(" TrackID: 999\n", " TrackID: " + _track.ToString(CultureInfo.InvariantCulture) + "\n", StringComparison.Ordinal);
            // The simulator writes an empty "ResultsPositions: " line for a session without final results, so the race
            // session always has the key: the live block replaces that empty line (DL-057). Final results written by the
            // simulator at the end of the session ("ResultsPositions:" with rows) are left as they are.
            if (LiveResults && _resultsBlock is not null)
            {
                const string RaceType = "   SessionType: Race\n";
                _yaml = _yaml.Replace(RaceType + "   ResultsPositions: \n", RaceType + _resultsBlock, StringComparison.Ordinal);
            }
            _yamlVersion = v;
        }
        return _yaml;
    }

    private int _resultsEpoch, _sinceResults, _lapsSum = -1;
    private string? _resultsBlock;

    private void RefreshResults(bool force)
    {
        _sinceResults = 0;
        int sum = _sim.Cars.Sum(c => c.LapCompleted);
        if (!force && sum == _lapsSum) return;
        _lapsSum = sum;
        var inv = CultureInfo.InvariantCulture;
        var sb = new System.Text.StringBuilder("   ResultsPositions:\n");
        int pos = 1;
        foreach (var c in _sim.Cars.Where(c => !c.IsSpectator).OrderByDescending(c => c.LapCompleted).ThenByDescending(c => c.Pct))
        {
            sb.Append("   - Position: ").Append(pos).Append('\n');
            sb.Append("     ClassPosition: ").Append(pos - 1).Append('\n');
            sb.Append("     CarIdx: ").Append(c.Idx).Append('\n');
            sb.Append("     FastestTime: ").Append(c.BestLap.ToString("0.0000", inv)).Append('\n');
            sb.Append("     LastTime: ").Append(c.LastLap.ToString("0.0000", inv)).Append('\n');
            sb.Append("     LapsComplete: ").Append(Math.Max(0, c.LapCompleted)).Append('\n');
            pos++;
        }
        _resultsBlock = sb.ToString();
        _resultsEpoch++;
        _yaml = null;
    }

    public void Dispose() => IsConnected = false;
}
