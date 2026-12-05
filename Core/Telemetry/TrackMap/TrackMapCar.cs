namespace ApexHUD.Core.Telemetry.TrackMap;

/// <summary>
/// One car to draw on the track map (input of <c>Controls.TrackMapCanvas</c>). Cars are placed by lap fraction only,
/// so a car is always drawn on the right section, even where the layout crosses itself.
/// </summary>
public readonly record struct TrackMapCar
{
    public int CarIdx { get; init; }

    /// <summary>irsdk <c>CarIdxLapDistPct</c>: 0..1. Negative/NaN (−1 = not in world) is not drawn.</summary>
    public float LapDistPct { get; init; }

    /// <summary>Class colour "#RRGGBB" (same value as Relative/Standings <c>ClassColorHex</c>).</summary>
    public string? ClassColorHex { get; init; }

    /// <summary>The player's own car: drawn last, with the gold ring.</summary>
    public bool IsPlayer { get; init; }

    /// <summary>Leads its class.</summary>
    public bool IsLeader { get; init; }

    /// <summary>irsdk <c>CarIdxOnPitRoad</c>: drawn hollow.</summary>
    public bool IsOnPitRoad { get; init; }

    /// <summary>Relative to the player: −1 = a lap (or more) down (dimmed), 0 = same lap, +1 = a lap (or more) ahead (marked).</summary>
    public int LapRelation { get; init; }
}
