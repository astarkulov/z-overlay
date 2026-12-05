using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.RaceControl.Extraction;
using ApexHUD.Core.Telemetry.Sdk;
using ApexHUD.Core.Telemetry.Simulation;

namespace ApexHUD.Tests.RaceControl.Extraction;

/// <summary>
/// TEL-02: replay mode of a frame (05 §5, §9.4; SDK-18; R-08). Only IsReplayPlaying = 0 is live; the live-edge
/// threshold is a parameter, BLOCKED until LV-01 (03 §4), so the tests use an arbitrary example threshold and never
/// a value claimed to be iRacing's. Expected modes come from the SC-19 parameters (12 §3 (д)) and the rules above.
/// </summary>
public class ReplayModeDetectorTests
{
    /// <summary>An example threshold only; the real one is BLOCKED until LV-01.</summary>
    private const int ExampleEdge = 10;

    [Fact]
    public void Without_a_threshold_every_replay_frame_is_Replay()
    {
        var d = new ReplayModeDetector();
        Assert.Null(d.LiveEdgeFrames);
        Assert.Equal(ReplayMode.NotReplay, d.Classify(false, null));
        Assert.Equal(ReplayMode.NotReplay, d.Classify(false, 0));
        Assert.Equal(ReplayMode.NotReplay, d.Classify(false, 5000));
        Assert.Equal(ReplayMode.Replay, d.Classify(true, 0));
        Assert.Equal(ReplayMode.Replay, d.Classify(true, 1));
        Assert.Equal(ReplayMode.Replay, d.Classify(true, 1800));
        Assert.Equal(ReplayMode.Replay, d.Classify(true, null));
    }

    [Fact]
    public void With_a_threshold_frames_at_or_below_it_are_LiveEdge()
    {
        var d = new ReplayModeDetector(ExampleEdge);
        Assert.Equal(ExampleEdge, d.LiveEdgeFrames);
        Assert.Equal(ReplayMode.NotReplay, d.Classify(false, 0));
        Assert.Equal(ReplayMode.LiveEdge, d.Classify(true, 0));
        Assert.Equal(ReplayMode.LiveEdge, d.Classify(true, 10));
        Assert.Equal(ReplayMode.Replay, d.Classify(true, 11));
        Assert.Equal(ReplayMode.Replay, d.Classify(true, 600));
        // Unknown distance to the end of the tape is never the live edge
        Assert.Equal(ReplayMode.Replay, d.Classify(true, null));
        Assert.Equal(ReplayMode.Replay, d.Classify(true, -1));

        var zero = new ReplayModeDetector(0);
        Assert.Equal(ReplayMode.LiveEdge, zero.Classify(true, 0));
        Assert.Equal(ReplayMode.Replay, zero.Classify(true, 1));
    }

    [Fact]
    public void Only_NotReplay_is_live()
    {
        Assert.True(ReplayModeDetector.IsLive(ReplayMode.NotReplay));
        Assert.False(ReplayModeDetector.IsLive(ReplayMode.LiveEdge));
        Assert.False(ReplayModeDetector.IsLive(ReplayMode.Replay));
    }

    [Fact]
    public void Negative_threshold_is_rejected()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new ReplayModeDetector(-1));
    }

    [Fact]
    public void Frame_without_ReplayFrameNumEnd_is_classified_by_IsReplayPlaying()
    {
        // The phase 2 simulator layout has IsReplayPlaying but no ReplayFrameNumEnd
        var layout = new VarLayout.Builder().Add("IsReplayPlaying", IrVarType.Bool).Build();
        var f = new TelemetryFrame(layout);
        var d = new ReplayModeDetector(ExampleEdge);

        f.Write("IsReplayPlaying", false);
        Assert.Equal(ReplayMode.NotReplay, d.Classify(f));
        f.Write("IsReplayPlaying", true);
        Assert.Equal(ReplayMode.Replay, d.Classify(f));

        // A frame without either variable is not a replay
        var empty = new TelemetryFrame(new VarLayout.Builder().Add("SessionTime", IrVarType.Double).Build());
        Assert.Equal(ReplayMode.NotReplay, d.Classify(empty));
    }

    /// <summary>SC-19 parameters: replay 60–70 s at 600 frames, 90–95 s at 0 frames, 120–125 s at 1800 frames.</summary>
    private static int ScenarioLag(double t)
        => t >= 60 && t < 70 ? 600
         : t >= 90 && t < 95 ? 0
         : t >= 120 && t < 125 ? 1800
         : -1;

    [Fact]
    public void Sc19_frames_follow_the_scenario_without_and_with_a_threshold()
    {
        var sim = EnduranceScenarios.Get("SC-19").Create();
        var noEdge = new ReplayModeDetector();
        var withEdge = new ReplayModeDetector(ExampleEdge);
        var seen = new HashSet<(int Lag, ReplayMode Default, ReplayMode Edge)>();
        int live = 0, notLive = 0;

        int n = (int)Math.Round(130 * RaceSimulator.Hz);
        for (int i = 0; i < n; i++)
        {
            sim.Step();
            int lag = ScenarioLag(sim.Time);
            ReplayMode a = noEdge.Classify(sim.Frame), b = withEdge.Classify(sim.Frame);
            seen.Add((lag, a, b));

            if (lag < 0)
            {
                Assert.Equal(ReplayMode.NotReplay, a);
                Assert.Equal(ReplayMode.NotReplay, b);
            }
            else
            {
                Assert.Equal(ReplayMode.Replay, a);
                Assert.Equal(lag == 0 ? ReplayMode.LiveEdge : ReplayMode.Replay, b);
            }

            if (ReplayModeDetector.IsLive(b)) live++; else notLive++;
            Assert.Equal(lag < 0, ReplayModeDetector.IsLive(a));
            Assert.Equal(lag < 0, ReplayModeDetector.IsLive(b));
        }

        Assert.Equal(new[]
        {
            (-1, ReplayMode.NotReplay, ReplayMode.NotReplay),
            (0, ReplayMode.Replay, ReplayMode.LiveEdge),
            (600, ReplayMode.Replay, ReplayMode.Replay),
            (1800, ReplayMode.Replay, ReplayMode.Replay),
        }, seen.OrderBy(x => x.Lag));
        // 20 s of replay out of 130 s at 60 Hz: about 1200 frames are not live (±1 frame per window edge)
        Assert.InRange(notLive, 1200 - 3, 1200 + 3);
        Assert.Equal(n, live + notLive);
    }
}
