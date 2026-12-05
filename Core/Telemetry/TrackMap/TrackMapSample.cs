namespace ApexHUD.Core.Telemetry.TrackMap;

/// <summary>
/// One telemetry sample of the PLAYER car, used to learn the track geometry. Feed every frame (~60 Hz) while
/// the player is driving live. Every field maps 1:1 to an irsdk variable; nothing here is derived or guessed.
/// </summary>
public readonly struct TrackMapSample
{
    /// <summary>
    /// The optional channels default to "not available" (NaN): without velocity the recorder integrates along
    /// <see cref="YawNorth"/>, without pitch it uses <see cref="Speed"/> as the horizontal speed.
    /// </summary>
    public TrackMapSample()
    {
        VelocityX = float.NaN;
        VelocityY = float.NaN;
        Pitch = float.NaN;
    }

    /// <summary>irsdk <c>SessionTime</c>, seconds. Integration uses the real dt between samples.</summary>
    public double SessionTime { get; init; }

    /// <summary>irsdk <c>LapDistPct</c>, 0..1 along the lap (−1 when the car is not in the world).</summary>
    public float LapDistPct { get; init; }

    /// <summary>irsdk <c>Lap</c> (only used to detect counter resets/jumps).</summary>
    public int Lap { get; init; }

    /// <summary>irsdk <c>Speed</c>, m/s.</summary>
    public float Speed { get; init; }

    /// <summary>
    /// irsdk <c>YawNorth</c>, radians. A compass heading: clockwise from north (verified against GPS on real
    /// laps: 0.4–2.6° mean difference, versus 65–97° with the opposite sign).
    /// </summary>
    public float YawNorth { get; init; }

    /// <summary>
    /// Optional irsdk <c>VelocityX</c> (car frame, forward), m/s. With <see cref="VelocityY"/> it gives the slip
    /// angle, so the car is integrated along its real direction of travel instead of where its nose points.
    /// NaN = not available.
    /// </summary>
    public float VelocityX { get; init; }

    /// <summary>Optional irsdk <c>VelocityY</c> (car frame, positive to the left), m/s. NaN = not available.</summary>
    public float VelocityY { get; init; }

    /// <summary>
    /// Optional irsdk <c>Pitch</c>, radians. <see cref="Speed"/> is the 3-D speed, so on slopes it overstates the
    /// distance covered over the ground; with pitch the outline integrates the horizontal part Speed·cos(Pitch)
    /// (measured on real laps: Spa 1.0 → 0.3 m RMS, Nürburgring 24 km 4.3 → 0.8 m). NaN = not available.
    /// </summary>
    public float Pitch { get; init; }

    /// <summary>irsdk <c>OnPitRoad</c>.</summary>
    public bool OnPitRoad { get; init; }

    /// <summary>
    /// irsdk <c>PlayerTrackSurface</c> (irsdk_TrkLoc): −1 not in world, 0 off track, 1 in pit stall,
    /// 2 approaching pits, 3 on track.
    /// </summary>
    public int TrackSurface { get; init; }

    /// <summary>irsdk <c>IsOnTrack</c>.</summary>
    public bool IsOnTrack { get; init; }

    /// <summary>irsdk <c>PlayerCarTowTime</c>, seconds (&gt; 0 while the car is being towed).</summary>
    public float TowTime { get; init; }
}
