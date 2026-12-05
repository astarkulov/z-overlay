using System.Collections.Generic;
using ApexHUD.Core.Telemetry;
using ApexHUD.Core.Telemetry.TrackMap;

namespace ApexHUD.Windows;

/// <summary>
/// What each overlay is given for one snapshot. Relative, Standings and Fuel take every snapshot and show data that is
/// no longer fresh under the STALE badge. Inputs, Radar and the car dots of the Track Map show the present moment only:
/// a snapshot that is not fresh never reaches Inputs (its trace freezes) and reaches Radar and Track Map without cars.
/// A paused or finished file playback re-sends its held moment, which must not fill the pedal trace with copies.
/// Shared by the app and the visual harness, so the screenshots follow the same rules as the screen.
/// </summary>
public static class OverlayFeed
{
    /// <summary>Whether Inputs takes this snapshot.</summary>
    public static bool FeedsInputs(TelemetrySnapshot s) => s.Freshness == DataFreshness.Fresh && !s.IsHeld;

    /// <summary>The snapshot as Radar gets it: a copy without cars when the data is not fresh.</summary>
    public static TelemetrySnapshot ForRadar(TelemetrySnapshot s)
    {
        if (s.Freshness == DataFreshness.Fresh) return s;
        var blank = s.ShallowCopy();
        blank.Radar = new RadarTelemetry();
        return blank;
    }

    /// <summary>The snapshot as the Track Map gets it: the outline stays, the car dots go when the data is not fresh.</summary>
    public static TelemetrySnapshot ForTrackMap(TelemetrySnapshot s)
    {
        if (s.Freshness == DataFreshness.Fresh) return s;
        var noCars = s.ShallowCopy();
        noCars.TrackMapCars = new List<TrackMapCar>();
        return noCars;
    }
}
