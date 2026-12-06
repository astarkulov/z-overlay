using System.Collections.Immutable;
using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.RaceControl.Strategy;
using ApexHUD.Core.Telemetry;
using ApexHUD.Core.Telemetry.Engines;

namespace ApexHUD.Tests.RaceControl.Pit;

/// <summary>
/// PIT-03: pit loss and stationary anomalies (07 §4.2–§4.4, §5.1, §7, 07 §13 cases 2, 9, 14). Expected values are the
/// literals of 07 E2, E7, E10, E16 (oracle (а): hand calculation recomputed by tools/Verify-Oracles.ps1), closed-form
/// numbers of a synthetic constant-pace drive worked out by hand in the comments (б), invariants (в), and the phase 2
/// trackers as the existing verified implementations of Λ, S, R_sec and the fuel to add (г). None is taken from the
/// code under test.
/// </summary>
public class PitLossModelTests
{
    private static LapRecord Lap(int number, double time, LapFlags flags = LapFlags.Clean) => new()
    {
        LapNumber = number, LapTime = time, Source = LapTimeSource.SdkLastLap, Flags = flags,
    };

    private static void AssertRange(RangeCell cell, double lo, double mid, double hi, int precision = 9)
    {
        Assert.True(cell.IsKnown);
        Assert.Equal(lo, cell.Lo, precision);
        Assert.Equal(mid, cell.Mid, precision);
        Assert.Equal(hi, cell.Hi, precision);
    }

    // ------------------------------------------------------------------ E2 (07 §4.3)

    // P̂ = 104.20; entry at 6000.00, p_in = 57.9520; exit at 6065.80, p_out = 58.0480; stall 6014.20…6042.00;
    // R_sec = 14.60; lap 58 (entry) 117.70, lap 59 (exit) 145.90.
    private static readonly VisitLossInput E2 = new()
    {
        VisitNumber = 12,
        LaneSeconds = 65.80,        // 6065.80 − 6000.00
        StationarySeconds = 27.80,  // 6042.00 − 6014.20
        ReferencePassSeconds = 14.60,
        EntryProgress = 57.9520,
        ExitProgress = 58.0480,
        Pace = 104.20,
    };

    private static List<LapRecord> E2Laps(int cleanLapsAfter = 3)
    {
        var laps = new List<LapRecord> { Lap(57, 104.20), Lap(58, 117.70, LapFlags.PitIn), Lap(59, 145.90, LapFlags.PitOut) };
        for (int k = 1; k <= cleanLapsAfter; k++) laps.Add(Lap(59 + k, 104.20));
        return laps;
    }

    [Fact]
    [Trait("Test", "T-MATH-07")]
    public void E2_lane_loss_overhead_net_loss_and_extra()
    {
        var b = PitLossModel.Breakdown(E2, E2Laps());
        Assert.Equal(12, b.VisitNumber);
        Assert.Equal(51.20, b.LaneLoss, 9);   // LL = 65.80 − 14.60
        Assert.Equal(23.40, b.Overhead, 9);   // OH = 51.20 − 27.80
        Assert.Equal(55.20, b.NetLoss, 9);    // N = 117.70 + 145.90 − 2·104.20
        Assert.Equal(4.00, b.Extra, 9);       // X = 55.20 − 51.20
        Assert.Equal(ValueOrigin.Computed, b.ReferenceOrigin);
        Assert.False(b.Provisional);          // 3 clean laps after the exit
        Assert.False(b.UnderCaution);
        // 07 E2 check: OH + S + X = 23.40 + 27.80 + 4.00 = 55.20 = N
        Assert.Equal(b.NetLoss, b.Overhead + E2.StationarySeconds + b.Extra, 9);
    }

    [Fact]
    [Trait("Test", "T-MATH-07")]
    public void E2_from_a_history_visit_gives_the_same_numbers()
    {
        var visit = new PitVisit
        {
            VisitNumber = 12, Kind = VisitKind.Stop, End = VisitEnd.Completed,
            EntryTime = 6000.00, ExitTime = 6065.80, StallStart = 6014.20, StallEnd = 6042.00,
            LaneSeconds = 65.80, StationarySeconds = 27.80, ReferencePassSeconds = 14.60,
        };
        var b = PitLossModel.Breakdown(visit, 57.9520, 58.0480, E2Laps(), 104.20);
        Assert.Equal(51.20, b.LaneLoss, 9);
        Assert.Equal(23.40, b.Overhead, 9);
        Assert.Equal(55.20, b.NetLoss, 9);
        Assert.Equal(4.00, b.Extra, 9);
    }

    [Fact]
    [Trait("Test", "T-MATH-07")]
    public void Visit_laps_are_the_entry_lap_and_the_exit_lap()
    {
        Assert.Equal((58, 59), PitLossModel.VisitLaps(57.9520, 58.0480)); // E2: across the line
        Assert.Equal((58, 58), PitLossModel.VisitLaps(57.84, 57.96));     // before the line: one lap
    }

    [Fact]
    [Trait("Test", "T-MATH-07")]
    public void Net_loss_is_provisional_until_three_clean_laps_after_the_exit()
    {
        Assert.True(PitLossModel.Breakdown(E2, E2Laps(cleanLapsAfter: 2)).Provisional);
        var dirty = E2Laps(cleanLapsAfter: 2);
        dirty.Add(Lap(62, 130.0, LapFlags.Caution)); // not clean: still 2
        Assert.True(PitLossModel.Breakdown(E2, dirty).Provisional);
        Assert.False(PitLossModel.Breakdown(E2, E2Laps(cleanLapsAfter: 3)).Provisional);
        // N itself does not depend on the laps after the exit
        Assert.Equal(55.20, PitLossModel.Breakdown(E2, E2Laps(cleanLapsAfter: 2)).NetLoss, 9);
    }

    [Fact]
    [Trait("Test", "T-MATH-07")]
    public void Caution_on_a_visit_lap_marks_the_loss()
    {
        var laps = E2Laps();
        laps[1] = Lap(58, 117.70, LapFlags.PitIn | LapFlags.Caution);
        Assert.True(PitLossModel.Breakdown(E2, laps).UnderCaution);
        Assert.True(PitLossModel.Breakdown(E2 with { UnderCaution = true }, E2Laps()).UnderCaution);
    }

    [Fact]
    [Trait("Test", "T-MATH-07")]
    public void Unclean_own_pass_falls_back_to_the_class_median_as_an_estimate()
    {
        // Own pass not clean (yellow, pit, gap) → median of clean class passes 14.20, 14.60, 15.00 = 14.60 (07 §4.3)
        double classRef = PitLossModel.ClassReference(new[] { 15.00, 14.20, 14.60, double.NaN });
        Assert.Equal(14.60, classRef, 9);
        var b = PitLossModel.Breakdown(E2 with { ReferencePassSeconds = double.NaN, ClassReferencePassSeconds = classRef }, E2Laps());
        Assert.Equal(ValueOrigin.Estimated, b.ReferenceOrigin);
        Assert.Equal(51.20, b.LaneLoss, 9);
    }

    [Fact]
    [Trait("Test", "T-MATH-07")]
    public void Unknown_stays_unknown_and_never_becomes_zero()
    {
        // No own pass and no class pass: LL unknown (07 §4.3); OH and X with it. N needs no R_sec.
        var b = PitLossModel.Breakdown(E2 with { ReferencePassSeconds = double.NaN }, E2Laps());
        Assert.Equal(ValueOrigin.Unknown, b.ReferenceOrigin);
        Assert.True(double.IsNaN(b.LaneLoss));
        Assert.True(double.IsNaN(b.Overhead));
        Assert.True(double.IsNaN(b.Extra));
        Assert.Equal(55.20, b.NetLoss, 9);

        // A missing visit lap or pace: N unknown, X unknown; LL still known
        var missing = E2Laps();
        missing.RemoveAt(2); // lap 59
        var m = PitLossModel.Breakdown(E2, missing);
        Assert.True(double.IsNaN(m.NetLoss));
        Assert.True(double.IsNaN(m.Extra));
        Assert.Equal(51.20, m.LaneLoss, 9);
        Assert.True(double.IsNaN(PitLossModel.Breakdown(E2 with { Pace = double.NaN }, E2Laps()).NetLoss));

        // Λ unknown (entry or exit not observed, PitStateTracker leaves it NaN): LL unknown
        Assert.True(double.IsNaN(PitLossModel.Breakdown(E2 with { LaneSeconds = double.NaN }, E2Laps()).LaneLoss));
    }

    // ------------------------------------------------------------------ SC-03: pit lane across the line and before it

    /// <summary>Piecewise-linear drive in 07 §2.1 progress (completed laps + fraction): drive at a speed, or stand.</summary>
    private sealed class Trajectory
    {
        private readonly List<(double T0, double P0, double T1, double P1)> _pieces = new();
        private double _t, _p;

        public double EndTime => _t;

        public Trajectory Drive(double toProgress, double lapsPerSecond)
        {
            double t1 = _t + (toProgress - _p) / lapsPerSecond;
            _pieces.Add((_t, _p, t1, toProgress));
            (_t, _p) = (t1, toProgress);
            return this;
        }

        public Trajectory Stand(double seconds)
        {
            _pieces.Add((_t, _p, _t + seconds, _p));
            _t += seconds;
            return this;
        }

        public double ProgressAt(double t)
        {
            foreach (var (t0, p0, t1, p1) in _pieces)
                if (t <= t1) return t1 > t0 ? p0 + (p1 - p0) * (t - t0) / (t1 - t0) : p0;
            return _p;
        }

        /// <summary>First time the car reaches <paramref name="p"/>.</summary>
        public double TimeAt(double p)
        {
            foreach (var (t0, p0, t1, p1) in _pieces)
                if (p1 > p0 && p <= p1) return t0 + (p - p0) / (p1 - p0) * (t1 - t0);
            throw new ArgumentOutOfRangeException(nameof(p));
        }
    }

    private sealed record Sc03Result(double Lane, double Stationary, double Reference, PitLossBreakdown Loss);

    /// <summary>
    /// One car, 100 s laps at a constant 0.01 lap/s on track; the pit lane is 0.12 lap long, driven at 0.005 lap/s
    /// (limiter), with a 25 s stop 0.07 lap after the entry (as 07 §12 / 12 SC-03a, SC-03b). 60 Hz frames go through the
    /// phase 2 PitStateTracker (Λ, S) and RaceTimingTracker (R_sec on the previous lap); the model turns them into the loss.
    /// By hand: Λ = 0.12/0.005 + 25 = 49 s, R_sec = 0.12·100 = 12 s, LL = 37 s, OH = 12 s; laps are 100 s except the
    /// visit laps, which together take 37 s more: N = 37, X = 0.
    /// </summary>
    private static Sc03Result RunSc03(double entry)
    {
        const double track = 0.01, lane = 0.005, hz = 60;
        double stall = entry + 0.07, exit = entry + 0.12;
        var drive = new Trajectory().Drive(entry, track).Drive(stall, lane).Stand(25).Drive(exit, lane).Drive(9.5, track);
        double tEntry = drive.TimeAt(entry), tExit = drive.TimeAt(exit);

        var pits = new PitStateTracker();
        var timing = new RaceTimingTracker();
        var player = new PlayerPitInputs(-1, false, false, 0f);
        int[] surface = new int[1], lap = new int[1];
        bool[] onPitRoad = new bool[1];
        float[] pct = new float[1];
        bool wasOpen = false;
        double reference = double.NaN;
        int frames = (int)(drive.EndTime * hz);
        for (int i = 0; i <= frames; i++)
        {
            double t = i / hz;
            double p = drive.ProgressAt(t);
            bool pit = t >= tEntry && t < tExit;
            onPitRoad[0] = pit;
            surface[0] = pit ? (Math.Abs(p - stall) <= 0.002 ? 1 : 2) : 3; // 1 InPitStall, 2 pit road, 3 on track
            lap[0] = (int)Math.Floor(p) + 1;                                // CarIdxLap: the lap being driven
            pct[0] = (float)(p - Math.Floor(p));
            timing.Update(t, lap, pct, surface);
            pits.Update(t, surface, onPitRoad, lap, pct, 5000, player);

            bool open = pits.VisitOpen(0);
            if (wasOpen && !open)
            {
                // PitExited confirmed: R_sec now, on the trackers' CarIdxLap scale (= 07 progress + 1)
                double pIn = drive.ProgressAt(pits.VisitEntryTime(0)) + 1;
                double pOut = drive.ProgressAt(pits.VisitExitTime(0)) + 1;
                Assert.True(PitLossModel.TryReferencePass(timing, 0, pIn, pOut, out reference));
                // Across the line the fractions alone (no lap count) are no stretch: refused, not wrapped into a wrong number
                double fIn = pIn - Math.Floor(pIn), fOut = pOut - Math.Floor(pOut);
                if (fOut < fIn) Assert.False(PitLossModel.TryReferencePass(timing, 0, fIn, fOut, out _));
            }
            wasOpen = open;
        }

        double laneSeconds = pits.VisitExitTime(0) - pits.VisitEntryTime(0);
        double stationary = pits.VisitStationarySeconds(0);
        var laps = new List<LapRecord>();
        var (kIn, kOut) = PitLossModel.VisitLaps(entry, exit);
        for (int k = 1; k <= 9; k++)
        {
            var flags = k == 1 ? LapFlags.FirstLap : LapFlags.Clean;
            if (k == kIn) flags = LapFlags.PitIn;
            if (k == kOut) flags |= LapFlags.PitOut;
            laps.Add(Lap(k, drive.TimeAt(k) - (k == 1 ? 0 : drive.TimeAt(k - 1)), flags));
        }
        var loss = PitLossModel.Breakdown(new VisitLossInput
        {
            VisitNumber = 1,
            LaneSeconds = laneSeconds,
            StationarySeconds = stationary,
            ReferencePassSeconds = reference,
            EntryProgress = drive.ProgressAt(pits.VisitEntryTime(0)),
            ExitProgress = drive.ProgressAt(pits.VisitExitTime(0)),
            Pace = 100.0,
        }, laps);
        return new Sc03Result(laneSeconds, stationary, reference, loss);
    }

    [Fact]
    [Trait("Test", "T-MATH-08")]
    [Trait("Scenario", "SC-03")]
    public void SC03_pit_lane_across_the_line_and_before_it_give_the_same_lane_loss()
    {
        var across = RunSc03(entry: 4.94); // SC-03a: entry 0.94, stall 0.01, exit 0.06 of the next lap
        var before = RunSc03(entry: 4.84); // SC-03b: entry 0.84, stall 0.91, exit 0.96

        // Closed form (б): Λ = 49, R_sec = 12, LL = 37 (60 Hz frames: ±1/60 s on each edge)
        Assert.InRange(across.Lane, 49 - 0.05, 49 + 0.05);
        Assert.InRange(before.Lane, 49 - 0.05, 49 + 0.05);
        Assert.InRange(across.Reference, 12 - 0.05, 12 + 0.05);
        Assert.InRange(before.Reference, 12 - 0.05, 12 + 0.05);
        Assert.InRange(across.Loss.LaneLoss, 37 - 0.05, 37 + 0.05);
        Assert.InRange(before.Loss.LaneLoss, 37 - 0.05, 37 + 0.05);
        Assert.Equal(ValueOrigin.Computed, across.Loss.ReferenceOrigin);

        // Metamorphic (в), 12 SC-03: the same stop gives the same LL within 0.05 s wherever the line is
        Assert.InRange(across.Loss.LaneLoss - before.Loss.LaneLoss, -0.05, 0.05);

        // N over the visit laps: across the line laps 5 and 6 (106 + 131 − 200), before it lap 5 alone (137 − 100)
        Assert.InRange(across.Loss.NetLoss, 37 - 0.05, 37 + 0.05);
        Assert.InRange(before.Loss.NetLoss, 37 - 0.05, 37 + 0.05);
        Assert.InRange(across.Loss.Extra, -0.05, 0.05);
        Assert.InRange(before.Loss.Extra, -0.05, 0.05);
        Assert.InRange(across.Stationary, 25 - 0.05, 25 + 0.05);
        Assert.InRange(across.Loss.Overhead, 12 - 0.1, 12 + 0.1);
        Assert.False(across.Loss.Provisional); // laps 7, 8, 9 clean
    }

    // ------------------------------------------------------------------ E7 (07 §5.1, §4.3): own stop by the service rule

    /// <summary>
    /// FuelTracker with 3.10 L/lap, 20 laps left, margin 1 lap, 3.0 L in the 85 L tank at the line, refuel rate setting
    /// 2.6 L/s: the state of 07 E7. The fuel to add is FuelTracker's (no second formula, 07 §5.1).
    /// </summary>
    private static OwnFuelSample E7Fuel()
    {
        var t = new FuelTracker();
        var o = new FuelOptions(MarginLaps: 1.0, RefuelRateSetting: 2.6f);
        var s = new FuelSample
        {
            FuelLiters = 12.3f, // 3 laps × 3.10 L above 3.0 L
            TankLiters = 85f,
            Lap = 1,
            LapDistPct = 0f,
            IsOnTrack = true,
            SessionState = 4,
            SessionLapsRemain = 20,
            SessionTimeRemain = 604800,
            ReferenceLapSec = 100f,
            IsRaceSession = true,
        };
        t.Update(s, o);
        FuelTelemetry f = null!;
        for (int lap = 0; lap < 3; lap++)
        {
            float start = s.FuelLiters;
            for (int i = 1; i <= 60; i++)
            {
                float p = i / 60f;
                s.LapDistPct = i == 60 ? 0.001f : p;
                if (i == 60) s.Lap++;
                s.FuelLiters = start - 3.10f * p;
                s.SessionTime += 100.0 / 60;
                s.Flags = SessionFlagMask.Green;
                f = t.Update(s, o);
            }
        }
        f = t.Update(s, o);
        return new OwnFuelSample
        {
            FuelLevelLiters = f.FuelLevelLiters,
            TankLiters = f.FuelMaxLiters,
            BurnPerLap = f.BurnUsed,
            FuelToAddLiters = f.FuelToAddLiters,
            RefuelRateLps = f.RefuelRateLps,
            PitStopsRemaining = f.PitStopsRemaining,
            Confidence = f.Confidence,
            Available = true,
        };
    }

    [Fact]
    [Trait("Test", "T-MATH-09")]
    public void E7_short_final_fill_takes_23_9_s_and_the_service_rule_decides_the_stop()
    {
        var fuel = E7Fuel();
        Assert.InRange(fuel.FuelLevelLiters, 3.0 - 0.01, 3.0 + 0.01);
        Assert.InRange(fuel.FuelToAddLiters, 62.1 - 0.02, 62.1 + 0.02);   // 21·3.10 − 3.0 = 62.1 L (FuelTracker)
        Assert.Equal(2.6, fuel.RefuelRateLps, 5);

        // 4 tyres, 10 s per pair = 20 s (assumption, 07 E7)
        var seq = PitLossModel.OwnService(fuel, 20, ServiceRule.Sequential);
        var sim = PitLossModel.OwnService(fuel, 20, ServiceRule.Simultaneous);
        Assert.InRange(seq.RefuelSeconds, 23.9 - 0.05, 23.9 + 0.05);       // 62.1 / 2.6
        Assert.InRange(seq.StationarySeconds, 43.9 - 0.05, 43.9 + 0.05);   // 23.9 + 20
        Assert.InRange(sim.StationarySeconds, 23.9 - 0.05, 23.9 + 0.05);   // max(23.9, 20)
        Assert.Equal(ValueOrigin.Estimated, seq.Origin);
        Assert.True(seq.RuleIsAssumption);                                 // 16 L-18
        Assert.True(sim.RuleIsAssumption);

        // A full 85 L fill would take 32.7 s: the short fill saves 8.8 s
        var full = PitLossModel.OwnService(85, 2.6, 0, ServiceRule.Sequential);
        Assert.InRange(full.RefuelSeconds, 32.7 - 0.05, 32.7 + 0.05);
        Assert.InRange(full.RefuelSeconds - seq.RefuelSeconds, 8.8 - 0.05, 8.8 + 0.05);
    }

    [Fact]
    [Trait("Test", "T-MATH-09")]
    public void E7_numbers_without_the_tracker()
    {
        // The same E7 literals straight: F = 62.1 L, r = 2.6 L/s, T_tyres = 20 s
        Assert.InRange(PitLossModel.OwnService(62.1, 2.6, 20, ServiceRule.Sequential).StationarySeconds, 43.85, 43.95);
        Assert.InRange(PitLossModel.OwnService(62.1, 2.6, 20, ServiceRule.Simultaneous).StationarySeconds, 23.85, 23.95);
        // Tyres longer than the fill: simultaneous is the tyre time
        Assert.Equal(20.0, PitLossModel.OwnService(26.0, 2.6, 20, ServiceRule.Simultaneous).StationarySeconds, 9);
        // No fuel needed: tyres only, no rate needed
        Assert.Equal(20.0, PitLossModel.OwnService(0, double.NaN, 20, ServiceRule.Sequential).StationarySeconds, 9);
    }

    [Fact]
    [Trait("Test", "T-MATH-09")]
    public void One_stop_adds_at_most_the_allowed_tank()
    {
        // FuelTracker asks for 150 L over the race; one stop fills at most C_use = 85 L → 85 / 2.6 = 32.7 s
        var fuel = new OwnFuelSample { FuelToAddLiters = 150, TankLiters = 85, RefuelRateLps = 2.6, Available = true };
        var e = PitLossModel.OwnService(fuel, 0, ServiceRule.Sequential);
        Assert.Equal(85.0, e.RefuelLiters, 9);
        Assert.InRange(e.RefuelSeconds, 32.65, 32.75);
    }

    [Fact]
    [Trait("Test", "T-MATH-09")]
    public void Unknown_rate_tyres_or_fuel_leave_the_stop_unknown()
    {
        Assert.True(double.IsNaN(PitLossModel.OwnService(62.1, double.NaN, 20, ServiceRule.Sequential).StationarySeconds));
        Assert.True(double.IsNaN(PitLossModel.OwnService(62.1, 2.6, double.NaN, ServiceRule.Simultaneous).StationarySeconds));
        var crew = new OwnFuelSample { FuelToAddLiters = 62.1, TankLiters = 85, RefuelRateLps = 2.6, Available = false };
        var e = PitLossModel.OwnService(crew, 20, ServiceRule.Sequential);
        Assert.Equal(ValueOrigin.Unknown, e.Origin);
        Assert.True(double.IsNaN(e.StationarySeconds));
    }

    [Theory]
    [Trait("Test", "T-MATH-09")]
    [InlineData("", ServiceRule.Sequential, false)]       // 2026 S3 default: fuel, then tyres (03 SDK-20)
    [InlineData("IMSA", ServiceRule.Simultaneous, true)]
    [InlineData("nec", ServiceRule.Simultaneous, true)]
    [InlineData("DTM", ServiceRule.Simultaneous, true)]
    [InlineData("SomeSeries", ServiceRule.Sequential, true)]
    public void Service_rule_default_from_the_series_tag_is_an_assumption(string tag, ServiceRule rule, bool fromTag)
    {
        var choice = PitLossModel.DefaultServiceRule(tag);
        Assert.Equal(rule, choice.Rule);
        Assert.Equal(fromTag, choice.FromSeriesTag);
        Assert.True(choice.IsAssumption);                        // 16 L-18
        Assert.Equal(ValueOrigin.UserAssumption, choice.Origin);
    }

    // ------------------------------------------------------------------ §4.4 thresholds (E16 visits)

    // 07 E16: class S̃_c = 28.0, σ̂_c = 1.0; Y's visits (lap, kind, S): 27 Stop 28.4; 34 Stop 27.9; 62 Stop 27.6;
    // 89 Stop 28.2; 105 Stop 61.0; 108 DriveThrough; 111 Stop 8.0. All green, no driver change.
    private static readonly StationaryBaseline E16Class = new(28.0, 1.0, 20);

    private static readonly (int Lap, VisitKind Kind, double S)[] E16Visits =
    [
        (27, VisitKind.Stop, 28.4), (34, VisitKind.Stop, 27.9), (62, VisitKind.Stop, 27.6), (89, VisitKind.Stop, 28.2),
        (105, VisitKind.Stop, 61.0), (108, VisitKind.DriveThrough, 0.0), (111, VisitKind.Stop, 8.0),
    ];

    private static EntryHistory E16Entry()
    {
        var visits = ImmutableList.CreateBuilder<PitVisit>();
        var stints = ImmutableList.CreateBuilder<StintRecord>();
        int prevLap = 0;
        for (int i = 0; i < E16Visits.Length; i++)
        {
            var (lap, kind, s) = E16Visits[i];
            visits.Add(new PitVisit
            {
                VisitNumber = i + 1, Kind = kind, End = VisitEnd.Completed, EntryLap = lap, StationarySeconds = s,
            });
            stints.Add(new StintRecord { StintNumber = i + 1, StartVisit = i, EndVisit = i + 1, StartLap = prevLap, EndLap = lap, Laps = lap - prevLap });
            prevLap = lap;
        }
        // Open stint: Y has finished 114 laps → 3 laps since the exit at 111
        stints.Add(new StintRecord { StintNumber = E16Visits.Length + 1, StartVisit = E16Visits.Length, StartLap = prevLap, Laps = 114 - prevLap });
        return new EntryHistory(0, new EntryIdentity { Key = new EntryKey { CarIdx = 4 } }, EntryStatus.Running,
            ImmutableList<LapRecord>.Empty, visits.ToImmutable(), stints.ToImmutable(), ImmutableList<DriverSpell>.Empty,
            TireHistory.Empty, HistoryCoverage.Full);
    }

    [Fact]
    [Trait("Test", "T-MATH-10")]
    public void E16_thresholds_at_the_moment_of_each_stop()
    {
        var v = PitAnomaly.Classify(E16Entry(), E16Class);
        Assert.Equal(6, v.Count); // the drive-through is not a stop: no verdict

        // Laps 27, 34, 62: fewer than 3 own stops → class median 28.0, threshold max(5, 3·1.0) = 5; deviations 0.4, 0.1, 0.4
        for (int i = 0; i < 3; i++)
        {
            Assert.Equal(StationaryBasis.Class, v[i].Basis);
            Assert.Equal(28.0, v[i].Reference, 9);
            Assert.Equal(5.0, v[i].Threshold, 9);
            Assert.False(v[i].IsAnomaly);
        }
        Assert.Equal(0.4, Math.Abs(v[0].Deviation), 9);
        Assert.Equal(0.1, Math.Abs(v[1].Deviation), 9);
        Assert.Equal(0.4, Math.Abs(v[2].Deviation), 9);

        // Lap 89: own 28.4, 27.9, 27.6 → S̃ = 27.9, MAD = 0.3, σ̂ = 0.445, threshold max(3, 1.33) = 3; |28.2 − 27.9| = 0.3
        Assert.Equal(StationaryBasis.Entry, v[3].Basis);
        Assert.Equal(27.9, v[3].Reference, 9);
        Assert.Equal(0.445, v[3].Sigma, 3);
        Assert.Equal(3.0, v[3].Threshold, 9);
        Assert.Equal(0.3, v[3].Deviation, 9);
        Assert.False(v[3].IsAnomaly);

        // Lap 105: own 28.4, 27.9, 27.6, 28.2 → S̃ = 28.05, MAD = 0.25, σ̂ = 0.371, threshold 3; 61.0 − 28.05 = 32.95 → longer
        Assert.Equal(5, v[4].VisitNumber);
        Assert.Equal(28.05, v[4].Reference, 9);
        Assert.Equal(0.371, v[4].Sigma, 3);
        Assert.Equal(3.0, v[4].Threshold, 9);
        Assert.Equal(32.95, v[4].Deviation, 9);
        Assert.Equal(StationaryDeviation.Longer, v[4].Kind);
        Assert.Equal(AlertKind.StationaryLonger, v[4].AlertKind);

        // Lap 111: 61.0 stays out of the median (П6) → still 28.05, threshold 3; 8.0 − 28.05 = −20.05 → shorter
        Assert.Equal(7, v[5].VisitNumber);
        Assert.Equal(28.05, v[5].Reference, 9);
        Assert.Equal(3.0, v[5].Threshold, 9);
        Assert.Equal(-20.05, v[5].Deviation, 9);
        Assert.Equal(StationaryDeviation.Shorter, v[5].Kind);
        Assert.Equal(AlertKind.StationaryShorter, v[5].AlertKind);
    }

    [Fact]
    [Trait("Test", "T-MATH-10")]
    public void E16_if_the_repair_entered_the_median_the_splash_would_still_be_an_anomaly()
    {
        // 07 E16 (b): "если бы 61.0 входила в медиану, вышло бы S̃ = 28.2, порог 3 — тоже аномалия"
        var with61 = PitAnomaly.Baseline(new[] { 28.4, 27.9, 27.6, 28.2, 61.0 });
        Assert.Equal(28.2, with61.Median, 9);
        var v = PitAnomaly.Evaluate(7, 8.0, false, with61, E16Class);
        Assert.Equal(3.0, v.Threshold, 9);
        Assert.True(v.IsAnomaly);
    }

    [Fact]
    [Trait("Test", "T-MATH-10")]
    public void Threshold_is_the_larger_of_the_floor_and_three_sigma()
    {
        // Own 20, 25, 30: median 25, MAD 5, σ̂ = 1.4826·5 = 7.413, threshold 3·7.413 = 22.239 (> 3)
        var own = PitAnomaly.Baseline(new[] { 20.0, 25.0, 30.0 });
        Assert.Equal(25.0, own.Median, 9);
        Assert.Equal(7.413, own.Sigma, 9);
        var inside = PitAnomaly.Evaluate(1, 47.0, false, own, StationaryBaseline.None);    // 22 ≤ 22.239
        Assert.Equal(22.239, inside.Threshold, 9);
        Assert.False(inside.IsAnomaly);
        Assert.True(PitAnomaly.Evaluate(1, 47.5, false, own, StationaryBaseline.None).IsAnomaly); // 22.5
        Assert.True(PitAnomaly.Evaluate(1, 2.5, false, own, StationaryBaseline.None).IsAnomaly);  // −22.5: shorter

        // Class σ̂_c = 2: threshold max(5, 6) = 6; exactly 6 is not over it, 6.5 is
        var cls = new StationaryBaseline(28.0, 2.0, 10);
        Assert.Equal(6.0, PitAnomaly.Evaluate(1, 34.0, false, StationaryBaseline.None, cls).Threshold, 9);
        Assert.False(PitAnomaly.Evaluate(1, 34.0, false, StationaryBaseline.None, cls).IsAnomaly);
        Assert.True(PitAnomaly.Evaluate(1, 34.5, false, StationaryBaseline.None, cls).IsAnomaly);
        // Class σ̂_c = 1: the 5 s floor wins
        Assert.Equal(5.0, PitAnomaly.Evaluate(1, 34.0, false, StationaryBaseline.None, E16Class).Threshold, 9);
    }

    [Fact]
    [Trait("Test", "T-MATH-10")]
    public void Two_own_stops_are_not_enough_for_the_own_median()
    {
        var two = PitAnomaly.Baseline(new[] { 40.0, 40.0 });
        var v = PitAnomaly.Evaluate(3, 40.0, false, two, E16Class);
        Assert.Equal(StationaryBasis.Class, v.Basis);              // < 3 own stops → class
        Assert.Equal(12.0, v.Deviation, 9);
        Assert.True(v.IsAnomaly);
    }

    [Fact]
    [Trait("Test", "T-MATH-10")]
    public void Driver_change_stop_of_30_s_or_more_is_not_an_anomaly()
    {
        // 07 §12: DriverChanged attached to the visit, stop ≥ 30 s — not an anomaly (03 SDK-10: 30 s timer)
        var exempt = PitAnomaly.Evaluate(4, 35.0, true, StationaryBaseline.None, E16Class);   // 7 s over 28.0
        Assert.False(exempt.IsAnomaly);
        Assert.Equal(StationaryBasis.DriverChange, exempt.Basis);
        Assert.True(exempt.DriverChanged);
        Assert.False(PitAnomaly.Evaluate(4, 30.0, true, StationaryBaseline.None, new StationaryBaseline(20.0, 0.5, 9)).IsAnomaly);
        // The same 35 s without a driver change is an anomaly
        Assert.True(PitAnomaly.Evaluate(4, 35.0, false, StationaryBaseline.None, E16Class).IsAnomaly);
        // Under 30 s with a driver change: compared as usual; the change is named as the probable cause
        var shortSwap = PitAnomaly.Evaluate(4, 20.0, true, StationaryBaseline.None, E16Class);
        Assert.True(shortSwap.IsAnomaly);
        Assert.True(shortSwap.DriverChanged);
    }

    [Fact]
    [Trait("Test", "T-MATH-10")]
    public void Driver_change_stops_stay_out_of_the_own_median_and_close_the_stint()
    {
        // Double stint (07 §12): stops of 28, 28, 28, then a 36 s stop with a driver change, then 28.
        var visits = ImmutableList.Create(
            new PitVisit { VisitNumber = 1, Kind = VisitKind.Stop, End = VisitEnd.Completed, StationarySeconds = 28, DriverBefore = 0, DriverAfter = 0 },
            new PitVisit { VisitNumber = 2, Kind = VisitKind.Stop, End = VisitEnd.Completed, StationarySeconds = 28, DriverBefore = 0, DriverAfter = 0 },
            new PitVisit { VisitNumber = 3, Kind = VisitKind.Stop, End = VisitEnd.Completed, StationarySeconds = 28, DriverBefore = 0, DriverAfter = 0 },
            new PitVisit { VisitNumber = 4, Kind = VisitKind.Stop, End = VisitEnd.Completed, StationarySeconds = 36, DriverBefore = 0, DriverAfter = 1 },
            new PitVisit { VisitNumber = 5, Kind = VisitKind.Stop, End = VisitEnd.Completed, StationarySeconds = 28, DriverBefore = 1, DriverAfter = 1 });
        var stints = ImmutableList.Create(
            new StintRecord { StintNumber = 1, EndVisit = 1, Laps = 27 },
            new StintRecord { StintNumber = 2, StartVisit = 1, EndVisit = 2, Laps = 27 },
            new StintRecord { StintNumber = 3, StartVisit = 2, EndVisit = 3, Laps = 27 },
            new StintRecord { StintNumber = 4, StartVisit = 3, EndVisit = 4, Laps = 27 },
            new StintRecord { StintNumber = 5, StartVisit = 4, EndVisit = 5, Laps = 27 },
            new StintRecord { StintNumber = 6, StartVisit = 5, Laps = 4 });
        var entry = new EntryHistory(0, new EntryIdentity { Key = new EntryKey { CarIdx = 2 } }, EntryStatus.Running,
            ImmutableList<LapRecord>.Empty, visits, stints, ImmutableList<DriverSpell>.Empty, TireHistory.Empty, HistoryCoverage.Full);

        var v = PitAnomaly.Classify(entry, E16Class);
        Assert.Equal(StationaryBasis.DriverChange, v[3].Basis);
        Assert.False(v[3].IsAnomaly);
        Assert.Equal(StationaryBasis.Entry, v[4].Basis);
        Assert.Equal(28.0, v[4].Reference, 9); // own median without the 36 s swap
        Assert.Equal(new[] { 28.0, 28.0, 28.0, 28.0 }, PitAnomaly.TypicalStops(entry, v, driverChange: false));
        Assert.Equal(new[] { 36.0 }, PitAnomaly.TypicalStops(entry, v, driverChange: true));

        var completed = StopsModel.CompletedStintsFrom(entry, PitAnomaly.AnomalyTest(v), out _);
        Assert.All(completed, s => Assert.Equal(StintEndKind.NormalStop, s.End)); // the swap stop closes a stint: 5 stints
        Assert.Equal(5, StopsModel.Analyze(completed, true, 4).FullStints.Count);
    }

    [Fact]
    [Trait("Test", "T-MATH-10")]
    public void Without_a_baseline_a_stop_is_not_called_normal()
    {
        var v = PitAnomaly.Evaluate(1, 61.0, false, StationaryBaseline.None, StationaryBaseline.None);
        Assert.False(v.Evaluated);
        Assert.False(v.IsAnomaly);
        Assert.Equal(AlertKind.Unknown, v.AlertKind);
        Assert.False(PitAnomaly.Evaluate(1, double.NaN, false, StationaryBaseline.None, E16Class).Evaluated);
    }

    [Fact]
    [Trait("Test", "T-MATH-10")]
    public void Class_baseline_takes_green_stops_without_a_driver_change()
    {
        static EntryHistory Car(int idx, params PitVisit[] v) => new(idx, new EntryIdentity { Key = new EntryKey { CarIdx = idx } },
            EntryStatus.Running, ImmutableList<LapRecord>.Empty, v.ToImmutableList(), ImmutableList<StintRecord>.Empty,
            ImmutableList<DriverSpell>.Empty, TireHistory.Empty, HistoryCoverage.Full);
        static PitVisit Stop(int n, double s, bool caution = false, bool swap = false) => new()
        {
            VisitNumber = n, Kind = VisitKind.Stop, End = VisitEnd.Completed, StationarySeconds = s, UnderCaution = caution,
            DriverBefore = 0, DriverAfter = swap ? 1 : 0,
        };
        var cars = new[]
        {
            Car(0, Stop(1, 27.0), Stop(2, 29.0), Stop(3, 50.0, caution: true)),
            Car(1, Stop(1, 28.0), Stop(2, 40.0, swap: true), new PitVisit { VisitNumber = 3, Kind = VisitKind.DriveThrough, End = VisitEnd.Completed }),
        };
        // Green, no swap: 27, 29, 28 → median 28, MAD 1, σ̂ 1.4826
        var b = PitAnomaly.ClassBaseline(cars);
        Assert.Equal(3, b.Count);
        Assert.Equal(28.0, b.Median, 9);
        Assert.Equal(1.4826, b.Sigma, 9);
        var swaps = PitAnomaly.ClassBaseline(cars, driverChange: true);
        Assert.Equal(1, swaps.Count);
        Assert.Equal(40.0, swaps.Median, 9);
        Assert.Equal(0.0, swaps.Sigma, 9);
    }

    // ------------------------------------------------------------------ expected loss of a future stop (07 §4.3)

    private static PitLossBreakdown Visit(double oh, double x, bool provisional = false, bool caution = false) => new()
    {
        Overhead = oh, Extra = x, Provisional = provisional, UnderCaution = caution,
    };

    [Fact]
    [Trait("Test", "T-MATH-07")]
    public void Expected_stop_loss_is_class_overhead_plus_typical_stop_plus_class_extra()
    {
        // OH 23.4, 22.0, 25.0 → median 23.4, |dev| 0, 1.4, 1.6 → MAD 1.4, σ̂ 2.07564
        // X 4.0, 3.0, 5.0 → median 4.0, MAD 1.0, σ̂ 1.4826; E[S] = 27.8 ± 0.5
        // mid = 23.4 + 27.8 + 4.0 = 55.2; spread = 2.07564 + 0.5 + 1.4826 = 4.05824 → [51.14176 .. 59.25824]
        var cls = new[] { Visit(23.4, 4.0), Visit(22.0, 3.0), Visit(25.0, 5.0), Visit(90.0, 40.0, caution: true) };
        var s = new StationaryBaseline(27.8, 0.5, 5);
        var e = PitLossModel.ExpectedStopLoss(cls, s);
        AssertRange(e, 51.14176, 55.2, 59.25824);
        Assert.Equal(ValueOrigin.Estimated, e.Origin);
        Assert.Equal(Strength.Strong, e.Strength);   // ≥ 3 class visits (07 §9)
        Assert.Equal(ValueFlags.None, e.Flags);

        // E[LL] = OH_c + E[S] = 51.2, spread 2.07564 + 0.5
        AssertRange(PitLossModel.ExpectedLaneLoss(cls, s), 48.62436, 51.2, 53.77564);

        // 1–2 visits: medium; only provisional X: flagged; nothing: unknown
        Assert.Equal(Strength.Medium, PitLossModel.ExpectedStopLoss(new[] { Visit(23.4, 4.0) }, s).Strength);
        Assert.Equal(ValueFlags.Provisional, PitLossModel.ExpectedStopLoss(new[] { Visit(23.4, 4.0, provisional: true) }, s).Flags);
        Assert.False(PitLossModel.ExpectedStopLoss(Array.Empty<PitLossBreakdown>(), s).IsKnown);
        Assert.False(PitLossModel.ExpectedStopLoss(cls, StationaryBaseline.None).IsKnown);
    }

    [Fact]
    [Trait("Test", "T-MATH-07")]
    public void Expected_stop_uses_own_stops_from_two_on()
    {
        var cls = new StationaryBaseline(28.0, 1.0, 20);
        Assert.Equal(28.0, PitLossModel.ExpectedStationary(new[] { 31.0 }, cls).Median, 9);       // 1 own → class
        Assert.Equal(31.5, PitLossModel.ExpectedStationary(new[] { 31.0, 32.0 }, cls).Median, 9); // 2 own → own
    }

    // ------------------------------------------------------------------ 07 §13 cases 2, 9, 14 (T-MATH-24)

    [Fact]
    [Trait("Test", "T-MATH-24")]
    public void E10_remainder_of_the_current_visit()
    {
        // t_entry = 5000.00, p_in = 47.95, p_out = 48.05 (class median exit), R_sec = 14.60, E[LL] = 51.20 [47.20..55.20];
        // D stands at P = 47.99. At 5030: share 0.4 → 5.84 s of normal driving; lost 30.00 − 5.84 = 24.16;
        // ρ = 51.20 − 24.16 = 27.04 [23.04..31.04].
        var ell = RangeCell.Known(47.20, 51.20, 55.20, ValueOrigin.Estimated, Freshness.Fresh, Strength.Strong);
        var rho = PitLossModel.CurrentVisitRemainder(5030.00, 5000.00, 47.99, 47.95, 48.05, 14.60, ell);
        AssertRange(rho, 23.04, 27.04, 31.04);
        Assert.Equal(ValueOrigin.Estimated, rho.Origin);

        // At 5070 (the stop dragged on): lost 64.16 > 55.20 → ρ = 0 [0.00..0.00], never negative (case 2)
        AssertRange(PitLossModel.CurrentVisitRemainder(5070.00, 5000.00, 47.99, 47.95, 48.05, 14.60, ell), 0, 0, 0);
    }

    [Fact]
    [Trait("Test", "T-MATH-24")]
    public void Remainder_is_never_negative_and_shrinks_while_the_car_stands()
    {
        var ell = RangeCell.Known(47.20, 51.20, 55.20, ValueOrigin.Estimated, Freshness.Fresh, Strength.Strong);
        double previous = double.PositiveInfinity;
        for (double t = 5000; t <= 5300; t += 0.5)
        {
            var rho = PitLossModel.CurrentVisitRemainder(t, 5000.00, 47.99, 47.95, 48.05, 14.60, ell);
            Assert.True(rho.Lo >= 0 && rho.Mid >= rho.Lo && rho.Hi >= rho.Mid);
            Assert.True(rho.Mid <= previous);
            previous = rho.Mid;
        }
        // Beyond p_out the share is capped at 1: the stretch is never counted more than once
        var past = PitLossModel.CurrentVisitRemainder(5060.00, 5000.00, 48.20, 47.95, 48.05, 14.60, ell);
        Assert.Equal(51.20 - (60.00 - 14.60), past.Mid, 9);
        // Unknown inputs → unknown, not 0
        Assert.False(PitLossModel.CurrentVisitRemainder(5030, 5000, 47.99, 47.95, 48.05, double.NaN, ell).IsKnown);
        Assert.False(PitLossModel.CurrentVisitRemainder(5030, 5000, 47.99, 47.95, 48.05, 14.60, RangeCell.Unknown).IsKnown);
    }

    [Fact]
    [Trait("Test", "T-MATH-24")]
    public void E16b_repair_drive_through_and_splash_do_not_close_a_full_stint()
    {
        // 07 §13 cases 9 and 14 end to end: the §4.4 verdicts of this class decide which stops are anomalous; StopsModel
        // (MATH-01) then builds the fuel stints. Stints by visits: 27, 7, 28, 27, 16, 3, 3.
        var entry = E16Entry();
        var verdicts = PitAnomaly.Classify(entry, E16Class);
        var completed = StopsModel.CompletedStintsFrom(entry, PitAnomaly.AnomalyTest(verdicts), out bool startKnown);
        Assert.True(startKnown);
        Assert.Equal(new[]
        {
            new CompletedStint(27, StintEndKind.NormalStop), new CompletedStint(7, StintEndKind.NormalStop),
            new CompletedStint(28, StintEndKind.NormalStop), new CompletedStint(27, StintEndKind.NormalStop),
            new CompletedStint(16, StintEndKind.AnomalousStop),   // repair?
            new CompletedStint(3, StintEndKind.DriveThrough),
            new CompletedStint(3, StintEndKind.AnomalousStop),    // splash or stop-and-go
        }, completed);

        var a = StopsModel.Analyze(completed, startKnown, 3);
        Assert.Equal(new double[] { 27, 28, 27 }, a.FullStints);   // Ŝ lo/mid/hi = 27/27/28
        // П10 as decided by the user: only the 7-lap stint ended by an ordinary Stop is "short"; the repair, drive-through
        // and splash stints are not short stints and do not widen the range through П10 (only through П7)
        Assert.Equal(new double[] { 7 }, a.ShortStints);
        Assert.Equal(3, a.AgeLo, 9);    // 114 − 111: the splash may have refuelled
        Assert.Equal(25, a.AgeHi, 9);   // 114 − 89: the last ordinary stop

        // The typical stop for E[S] leaves the repair and the splash out
        Assert.Equal(new[] { 28.4, 27.9, 27.6, 28.2 }, PitAnomaly.TypicalStops(entry, verdicts, driverChange: false));
    }

    [Fact]
    [Trait("Test", "T-MATH-24")]
    public void E16b_wrong_rule_every_completed_stint_as_a_fuel_stint_is_not_what_the_model_does()
    {
        // 07 E16 (b), error "каждый завершённый стинт — топливный": Ŝ from 27, 7, 28, 27, 16, 3, 3 = 3/16/28.
        // With the anomaly verdicts the 16 and both 3s are not full stints: the minimum stays 27.
        var entry = E16Entry();
        var completed = StopsModel.CompletedStintsFrom(entry, PitAnomaly.AnomalyTest(PitAnomaly.Classify(entry, E16Class)), out _);
        var a = StopsModel.Analyze(completed, true, 3);
        Assert.DoesNotContain(16.0, a.FullStints);
        Assert.DoesNotContain(3.0, a.FullStints);
        Assert.Equal(27.0, a.FullStints.Min());
    }
}
