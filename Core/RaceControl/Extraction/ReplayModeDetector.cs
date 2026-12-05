using System;
using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.Telemetry.Sdk;

namespace ApexHUD.Core.RaceControl.Extraction;

/// <summary>
/// Replay state of a telemetry frame (docs/race-control/05 §5, §9.4; SDK-18 in 03 §3). Stateless and allocation-free.
/// <list type="bullet">
/// <item><c>IsReplayPlaying = 0</c> → <see cref="ReplayMode.NotReplay"/>, the only live frame (<see cref="IsLive"/>).</item>
/// <item><c>IsReplayPlaying = 1</c> and <c>ReplayFrameNumEnd</c> (frames to the end of the tape) not above
/// <see cref="LiveEdgeFrames"/> → <see cref="ReplayMode.LiveEdge"/>.</item>
/// <item>any other replay frame → <see cref="ReplayMode.Replay"/>, including a missing or negative
/// <c>ReplayFrameNumEnd</c>.</item>
/// </list>
/// The live-edge threshold is undocumented and BLOCKED until LV-01 (03 §4, R-08). It is a parameter with no default:
/// without it no frame is <see cref="ReplayMode.LiveEdge"/>. Even with it, <see cref="ReplayMode.LiveEdge"/> is not
/// live: until LV-01 is answered only <c>IsReplayPlaying = 0</c> counts as live (03 §4, fallback of LV-01).
/// </summary>
public sealed class ReplayModeDetector
{
    public const string IsReplayPlayingVar = "IsReplayPlaying";
    public const string ReplayFrameNumEndVar = "ReplayFrameNumEnd";

    /// <param name="liveEdgeFrames">
    /// Largest <c>ReplayFrameNumEnd</c> still reported as <see cref="ReplayMode.LiveEdge"/>; null = no live edge
    /// (BLOCKED until LV-01). Must not be negative.
    /// </param>
    public ReplayModeDetector(int? liveEdgeFrames = null)
    {
        if (liveEdgeFrames is < 0)
            throw new ArgumentOutOfRangeException(nameof(liveEdgeFrames), liveEdgeFrames, "The live-edge threshold cannot be negative.");
        LiveEdgeFrames = liveEdgeFrames;
    }

    /// <summary>Live-edge threshold in replay frames (60 per second); null until LV-01 fixes it.</summary>
    public int? LiveEdgeFrames { get; }

    /// <summary>
    /// Classifies one frame. <paramref name="replayFrameNumEnd"/> is <c>ReplayFrameNumEnd</c>, null when the frame
    /// does not carry it.
    /// </summary>
    public ReplayMode Classify(bool isReplayPlaying, int? replayFrameNumEnd)
    {
        if (!isReplayPlaying) return ReplayMode.NotReplay;
        if (LiveEdgeFrames is int edge && replayFrameNumEnd is int end && end >= 0 && end <= edge)
            return ReplayMode.LiveEdge;
        return ReplayMode.Replay;
    }

    /// <summary>Classifies a raw frame by <c>IsReplayPlaying</c> and <c>ReplayFrameNumEnd</c>.</summary>
    public ReplayMode Classify(TelemetryFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        bool playing = frame.ReadBool(IsReplayPlayingVar);
        int? end = frame.Has(ReplayFrameNumEndVar) ? frame.ReadInt(ReplayFrameNumEndVar) : null;
        return Classify(playing, end);
    }

    /// <summary>
    /// True only for <see cref="ReplayMode.NotReplay"/>: <see cref="ReplayMode.LiveEdge"/> stays out of the live
    /// history until LV-01 confirms that live-edge frames equal live frames (05 §9.4, R-08).
    /// </summary>
    public static bool IsLive(ReplayMode mode) => mode == ReplayMode.NotReplay;
}
