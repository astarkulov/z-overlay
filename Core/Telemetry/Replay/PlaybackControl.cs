using System;
using System.Diagnostics;
using System.Threading;
using ApexHUD.Core.Telemetry.Sdk;

namespace ApexHUD.Core.Telemetry.Replay;

public enum PlaybackCommandKind
{
    Play,
    Pause,
    TogglePause,
    /// <summary>Back to the start, paused.</summary>
    Stop,
    /// <summary>Back to the start, playing.</summary>
    Restart,
    /// <summary>To <see cref="PlaybackCommand.Seconds"/> since the recording's first frame.</summary>
    Seek
}

public readonly record struct PlaybackCommand(PlaybackCommandKind Kind, double Seconds = 0);

/// <summary>State of a FILE PLAYBACK source for the UI (immutable copy in each of its snapshots).</summary>
/// <param name="Duration">NaN while unknown (no metadata and the background scan is still running).</param>
/// <param name="SeekCount">Incremented by every finished seek: widgets that keep their own history (input trace) clear it.</param>
/// <param name="Complete">From the metadata file; null when there is none.</param>
/// <param name="Problem">Why playback stopped early (damaged / unfinished file), or why the file cannot be opened.</param>
/// <param name="Frames">Frames read since the file was (re)opened — a backward seek reopens it.</param>
/// <param name="GapFrames">Frames the recorder dropped, as far as the file has been read.</param>
/// <param name="FileFrames">Frames in the whole file, from its metadata (null without one).</param>
/// <param name="FileDroppedFrames">Frames the recorder dropped in the whole file, from its metadata (null without one).</param>
public sealed record PlaybackStatus(
    string FileName,
    double Position,
    double Duration,
    bool Paused,
    bool Ended,
    bool Loop,
    double Speed,
    bool Seeking,
    double SeekTarget,
    long SeekCount,
    long Frames,
    long GapFrames,
    int FormatVersion,
    bool? Complete,
    string? Problem,
    bool Anonymized,
    long? FileFrames = null,
    long? FileDroppedFrames = null);

/// <summary>
/// Seeking in a recording. The pipeline is stateful (fuel history, pit counts, start positions, best laps, lap
/// relations, session state, driver metadata), so a seek never just moves the file pointer: the state at the
/// target is rebuilt by running every frame up to it through the same <see cref="SnapshotBuilder"/> — forward from
/// the current position, or from the first frame after a reset when going backwards. The result is identical to
/// playing sequentially to that point (tested), at the cost of processing the frames in between (each recording
/// file is at most <see cref="RecordingLimits.MaxSegmentSeconds"/> long).
/// </summary>
public static class PlaybackSeek
{
    /// <summary>
    /// Builds frames, ignoring pause and pacing, until the next frame lies after <paramref name="target"/> or the
    /// recording ends (returns true), or until <paramref name="budget"/> is used up (returns false: call again).
    /// <paramref name="last"/> receives the snapshot of the last frame built. To seek backwards, reset the builder and
    /// <see cref="TelemetryPlaybackSource.Restart"/> first.
    /// </summary>
    public static bool Advance(TelemetryPlaybackSource pb, SnapshotBuilder builder, BuildOptions options, double target,
        TimeSpan budget, ref TelemetrySnapshot? last, CancellationToken token = default)
    {
        var sw = Stopwatch.StartNew();
        while (true)
        {
            if (token.IsCancellationRequested) return false;
            if (!pb.TryPeekPosition(out double next) || next > target) return true;
            if (pb.ReadNextImmediate(out var frame) != FrameReadResult.NewFrame || frame == null) continue;
            builder.UpdateSessionInfo(pb.SessionInfoVersion, pb.GetSessionInfoYaml);
            var s = builder.Build(frame, options);
            if (s != null) last = s;
            if (sw.Elapsed >= budget) return false;
        }
    }
}
