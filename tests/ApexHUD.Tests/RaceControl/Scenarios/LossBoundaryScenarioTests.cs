using System.Diagnostics;
using System.IO;
using ApexHUD.Core.Diagnostics;
using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.RaceControl.History.Reducers;
using ApexHUD.Core.RaceControl.Storage;
using ApexHUD.Core.Telemetry.Simulation;
using Xunit;
using Xunit.Abstractions;

namespace ApexHUD.Tests.RaceControl.Scenarios;

/// <summary>
/// QA-11: losses at gap boundaries with the journal on, through the whole pipeline (<see cref="JournalRig"/>: simulator →
/// telemetry service → channel → history with recording → files in a temporary folder of the test).
/// <para>SC-27 (12 §4, 05 §7.3, 07 §13 П11 з, DL-027, AC-M-23): a telemetry gap while cars stand in their stalls, a short
/// gap with a car on track and a long one. Oracles: (б) the analytic 100 s lap and the scenario's stop lengths
/// (Λ = 19.2 s + stop; the 5.8 s stop gives Λ_min = 25 s), (в) where every car was at each gap boundary is the
/// simulator's own truth, recorded by the source, never read back from the history.</para>
/// <para>SC-23 (12 §4, 05 §7.5, amendment C, AC-M-21) with recording: every loss is closed by a marker in its generation
/// and that marker is on the disk, or the line is Incomplete. Oracle (в): the tap counts every offered draft itself.</para>
/// </summary>
[Trait("Category", "Scenario")]
public sealed class LossBoundaryScenarioTests(ITestOutputHelper output) : IDisposable
{
    private readonly string _base = Path.Combine(Path.GetTempPath(), "ApexHUD.Tests", "qa11-loss-" + Guid.NewGuid().ToString("N"));
    private readonly List<IDisposable> _owned = new();

    static LossBoundaryScenarioTests() => Log.FilePath = null;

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

    private JournalRig Rig(string name, FeedSource feed, JournalRigOptions? options = null)
    {
        string root = Path.Combine(_base, name);
        Directory.CreateDirectory(root);
        var rig = new JournalRig(root, _ => feed, options);
        _owned.Add(rig);
        return rig;
    }

    private readonly record struct CarAt(int Surface, bool OnPitRoad, double StopRemaining, int Lap);

    private static Dictionary<int, CarAt> States(RaceSimulator sim) =>
        sim.Cars.ToDictionary(c => c.Idx, c => new CarAt(c.Surface, c.OnPitRoad, c.StopRemaining, c.Lap));

    // ================================================================ SC-27

    /// <summary>
    /// SC-27: own car (1) and rival X (2) stand in their stalls (20 s stops on lap 3) when the telemetry is lost for 20 s
    /// (shorter than Λ_min = 25 s, set by rival W's whole 5.8 s stop on lap 2, and shorter than 60 s); after it both are
    /// on track. Rival Y (3) is on track at both boundaries. Then a 150 s gap while rival Z (4) is on track at both
    /// boundaries (Z makes its lap-6 stop inside it). Expected (12 §4): X and own — a visit with an unknown end, the
    /// stint split by that visit, tyres "?" or a range, a stand of unknown purpose (П7); Y — no visit, the stint not split
    /// but marked Gap, service neither claimed nor denied; Z — the stint split by the gap, no visit, not counted as a stop.
    /// </summary>
    [Fact]
    [Trait("Test", "SC-27")]
    public void SC27_gap_with_cars_in_their_stalls_on_track_short_and_long()
    {
        const int Own = 1, X = 2, Y = 3, Z = 4, W = 5;
        var sw = Stopwatch.StartNew();
        var sim = QaSims.Team(seed: 277, cars: 6, durationSec: 3600,
            stopLaps: k => k switch { Own or X => new[] { 3 }, Z => new[] { 6 }, W => new[] { 2 }, _ => Array.Empty<int>() },
            stopSeconds: 20f, swaps: false,
            stopSecondsOnLap: new Dictionary<(int, int), float> { [(W, 2)] = 5.8f, [(Z, 6)] = 5.8f });
        SimCar C(int idx) => sim.Cars.First(c => c.Idx == idx);
        var feed = new FeedSource(sim, 900_000_327);
        var boundaries = new List<Dictionary<int, CarAt>>();
        bool zPitted = false;
        feed.AtBlackoutBoundary = (s, _) => boundaries.Add(States(s));
        feed.DuringBlackout = s => zPitted |= boundaries.Count >= 3 && C(Z).OnPitRoad;
        // Gap 1: both in their stalls with at most 11.5 s of the stop left, so 8 s of pit exit later they are on track.
        feed.BlackoutWhen = s => C(Own).Surface == 1 && C(X).Surface == 1 && C(Own).StopRemaining <= 11.5 && C(X).StopRemaining <= 11.5
                                 && !C(Y).OnPitRoad && !C(Z).OnPitRoad && !C(W).OnPitRoad;
        feed.BlackoutSeconds = 20;
        var rig = Rig("sc27", feed);

        rig.RunUntil(f => feed.Blackouts.Count == 1 && f.SessionTime >= feed.Blackouts[0].To + 30);
        var (from1, to1) = feed.Blackouts[0];
        var (at1, after1) = (boundaries[0], boundaries[1]);
        output.WriteLine($"gap 1: {from1:0.000}…{to1:0.000} s");
        // Preconditions (simulator truth): own and X in their stalls at the start, on track at the end; Y on track at both.
        Assert.InRange(to1 - from1, 19.9, 20.1);
        Assert.Equal((1, 1), (at1[Own].Surface, at1[X].Surface));
        Assert.False(after1[Own].OnPitRoad || after1[X].OnPitRoad, "own or X still in the pit lane after gap 1");
        Assert.False(at1[Y].OnPitRoad || after1[Y].OnPitRoad);

        var h = rig.History.Current;
        Assert.Contains(h.Gaps, g => g.From == from1 && g.To == to1);
        var w = h.EntryAt(h.EntryIdByCarIdx[W])!;
        Assert.Contains(w.Visits, v => v.End == VisitEnd.Completed && v.Kind == VisitKind.Stop && v.ExitTime < from1); // Λ_min observed

        foreach (int car in new[] { Own, X })
        {
            var en = h.EntryAt(h.EntryIdByCarIdx[car])!;
            var v = en.Visits.Single(v => v.EntryTime < from1);
            output.WriteLine($"car {car}: visit {v.VisitNumber} {v.Kind} end {v.End} quality {v.Quality} Λ {v.LaneLossSeconds}; stints {string.Join(" | ", en.Stints.Select(s => $"{s.StartVisit}->{s.EndVisit} {s.Coverage}"))}");
            Assert.True(v.End == VisitEnd.EndUnknown || v.Quality.HasFlag(EventQuality.AfterGap),
                $"car {car}: the end of the visit is claimed as seen ({v.End}, {v.Quality})");
            Assert.Equal(VisitKind.Unknown, v.Kind);              // П7: a stand of unknown purpose
            Assert.True(double.IsNaN(v.LaneLossSeconds), $"car {car}: a pit loss {v.LaneLossSeconds} from a visit cut by a gap");
            Assert.Contains(en.Stints, s => s.EndVisit == v.VisitNumber);   // the stint is split by this visit
            Assert.Contains(en.Stints, s => s.StartVisit == v.VisitNumber);
            Assert.NotEqual(TireAgeKind.Exact, TireReducer.Age(h, en, C(car).LapCompleted).Kind);
        }

        var y = h.EntryAt(h.EntryIdByCarIdx[Y])!;
        Assert.Empty(y.Visits);
        var yStint = Assert.Single(y.Stints);                     // 20 s < Λ_min: not split
        Assert.True(yStint.Coverage.HasFlag(CoverageFlags.Gap), $"Y stint coverage {yStint.Coverage}");
        var yAge = TireReducer.Age(h, y, C(Y).LapCompleted);
        Assert.True(yAge.Kind != TireAgeKind.Exact || yAge.UnobservedGap, $"Y tyres claimed exact without the gap label ({yAge})");

        var z0 = h.EntryAt(h.EntryIdByCarIdx[Z])!;
        int zVisits = z0.Visits.Count, zStints = z0.Stints.Count;
        Assert.Equal((0, 1), (zVisits, zStints));

        // Gap 2: 150 s with Z on track at both boundaries; Z enters the pit lane ≈ 14 s after the start (0.80 → 0.94).
        feed.BlackoutWhen = s => C(Z).Lap == 6 && C(Z).Pct >= 0.80f && C(Z).Pct < 0.90f && sim.Cars.All(c => !c.OnPitRoad);
        feed.BlackoutSeconds = 150;
        rig.RunUntil(f => feed.Blackouts.Count == 2 && f.SessionTime >= feed.Blackouts[1].To + 60);
        var (from2, to2) = feed.Blackouts[1];
        var (at2, after2) = (boundaries[2], boundaries[3]);
        output.WriteLine($"gap 2: {from2:0.000}…{to2:0.000} s, Z in the pit lane inside it: {zPitted}");
        Assert.InRange(to2 - from2, 149.9, 150.1);
        Assert.False(at2[Z].OnPitRoad || after2[Z].OnPitRoad, "Z not on track at a boundary of gap 2");
        Assert.True(zPitted, "Z made no stop inside gap 2 (precondition)");

        h = rig.History.Current;
        var z = h.EntryAt(h.EntryIdByCarIdx[Z])!;
        output.WriteLine($"Z: visits {z.Visits.Count}; stints {string.Join(" | ", z.Stints.Select(s => $"{s.StartVisit}->{s.EndVisit} {s.Coverage} {s.StartTime:0.0}"))}");
        Assert.Equal(zVisits, z.Visits.Count);                    // no visit, not counted as a stop
        Assert.Equal(zStints + 1, z.Stints.Count);                // split by the gap (150 s ≥ Λ_min = 25 s)
        Assert.Equal(0, z.Stints[^1].StartVisit);
        Assert.True(z.Stints[^1].Coverage.HasFlag(CoverageFlags.PartialStart), $"Z new stint {z.Stints[^1].Coverage}");
        Assert.Equal(0, z.Stints[^2].EndVisit);
        rig.Close();
        Assert.Empty(rig.Faults);

        // Both gaps are on the disk (recording on).
        var events = JournalReader.ReadLine(Assert.Single(RaceDirectory.ListLines(Path.Combine(_base, "sc27")))).Events;
        JournalScenario.AssertSeq1ToN(events);
        var gaps = events.Where(e => e.Kind == RaceEventKind.TelemetryGapDetected).Select(e => e.PayloadAs<TelemetryGapPayload>()).ToList();
        Assert.Contains(gaps, g => (g.FromSessionTime, g.ToSessionTime) == (from1, to1));
        Assert.Contains(gaps, g => (g.FromSessionTime, g.ToSessionTime) == (from2, to2));
        output.WriteLine($"SC-27: {sw.Elapsed.TotalSeconds:0.0} s wall");
    }

    // ================================================================ SC-23 with recording

    /// <summary>
    /// SC-23 with the journal on: 40 cars cross the line together (scenario "SC-23") and stop in the same tick. With a 64
    /// slot channel the pit-exit burst overflows inside one frame; the race ends after it. On the disk every dropped
    /// draft is inside exactly one ChannelOverflow gap with the exact ExtractorSeq bounds and count (the tap's own count),
    /// and RaceSessionEnded comes after those gaps.
    /// </summary>
    [Fact]
    [Trait("Test", "SC-23")]
    public void SC23_recorded_overflow_inside_a_frame_is_on_disk_before_the_race_end()
    {
        var feed = new FeedSource(EnduranceScenarios.Get("SC-23").Create(), 900_000_323);
        var rig = Rig("sc23-a", feed, new JournalRigOptions { ChannelCapacity = 64, SyncEveryFrames = 1, TapWrites = true });
        rig.RunUntil(f => rig.History.Current.Session is { EndedSessionTime: > 0 });
        rig.Close();
        Assert.Empty(rig.Faults);

        var writes = rig.Tap.Writes;
        Assert.Contains(writes, w => !w.Delivered);
        string dir = Assert.Single(RaceDirectory.ListLines(Path.Combine(_base, "sc23-a")));
        var events = JournalReader.ReadLine(dir).Events;
        JournalScenario.AssertSeq1ToN(events);
        var overflow = events.Where(e => e.Kind == RaceEventKind.TelemetryGapDetected && e.PayloadAs<TelemetryGapPayload>().Reason == GapReason.ChannelOverflow).ToList();
        Assert.NotEmpty(overflow);
        AssertOverflowOnDiskCoversDrops(writes, overflow.Select(e => e.PayloadAs<TelemetryGapPayload>()));
        long end = events.Single(e => e.Kind == RaceEventKind.RaceSessionEnded).Seq;
        Assert.All(overflow, g => Assert.True(g.Seq < end, $"gap Seq {g.Seq} after RaceSessionEnded {end}"));
        output.WriteLine($"offered {writes.Count}, dropped {writes.Count(w => !w.Delivered)}, gaps on disk {overflow.Count}, manifest {JournalScenario.Manifest(dir).Status}");
    }

    /// <summary>
    /// SC-23 with the journal on, the boundary at completion: a 16-slot channel, the reader stops before the finish, so
    /// the channel is full at Complete with losses pending. After the final pass the pending gap is on the disk with the
    /// exact bounds — or the line is Incomplete (05 §7.5).
    /// </summary>
    [Fact]
    [Trait("Test", "SC-23")]
    public void SC23_recorded_losses_pending_at_completion_are_on_disk_or_the_line_is_Incomplete()
    {
        var sim = EnduranceScenarios.Get("SC-23").Create();
        var feed = new FeedSource(sim, 900_000_328);
        var rig = Rig("sc23-b", feed, new JournalRigOptions { ChannelCapacity = 16, SyncEveryFrames = 1, TapWrites = true });
        rig.RunUntil(f => f.SessionTime >= 180);
        rig.ReaderPaused = true;
        rig.RunUntil(f => sim.SessionState >= 5);
        long n = rig.Frames;
        rig.RunUntil(f => f.Frame > n + 60);
        var st = rig.Channel.State;
        Assert.Equal(16, st.Count);
        Assert.True(st.PendingGap.Dropped > 0, "no loss pending at completion");
        rig.Close();
        Assert.Empty(rig.Faults);

        string dir = Assert.Single(RaceDirectory.ListLines(Path.Combine(_base, "sc23-b")));
        var m = JournalScenario.Manifest(dir);
        var events = JournalReader.ReadLine(dir).Events;
        JournalScenario.AssertSeq1ToN(events);
        output.WriteLine($"manifest {m.Status}, events {events.Count}, dropped {rig.Tap.Writes.Count(w => !w.Delivered)}");
        if (m.Status != TimelineStatus.Incomplete)
            AssertOverflowOnDiskCoversDrops(rig.Tap.Writes,
                events.Where(e => e.Kind == RaceEventKind.TelemetryGapDetected && e.PayloadAs<TelemetryGapPayload>().Reason == GapReason.ChannelOverflow)
                      .Select(e => e.PayloadAs<TelemetryGapPayload>()));
    }

    /// <summary>Every dropped ExtractorSeq is in exactly one gap read back from the disk, and each gap's count is exact.</summary>
    private static void AssertOverflowOnDiskCoversDrops(IReadOnlyList<TapWrite> writes, IEnumerable<TelemetryGapPayload> gaps)
    {
        var dropped = writes.Where(w => !w.Delivered).Select(w => w.ExtractorSeq).ToHashSet();
        var covered = new HashSet<uint>();
        foreach (var g in gaps)
        {
            Assert.True(g.FromExtractorSeq <= g.ToExtractorSeq);
            for (uint q = g.FromExtractorSeq; q <= g.ToExtractorSeq; q++) Assert.True(covered.Add(q), $"seq {q} in two gaps");
            ulong inGap = (ulong)writes.Count(w => !w.Delivered && w.ExtractorSeq >= g.FromExtractorSeq && w.ExtractorSeq <= g.ToExtractorSeq);
            Assert.Equal(inGap, g.Dropped);
        }
        Assert.Equal(dropped.OrderBy(x => x), covered.OrderBy(x => x));
    }
}
