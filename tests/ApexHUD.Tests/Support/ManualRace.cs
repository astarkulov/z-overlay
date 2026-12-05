using System.Globalization;
using System.Text;
using ApexHUD.Core.Telemetry;
using ApexHUD.Core.Telemetry.Sdk;
using ApexHUD.Core.Telemetry.Simulation;

namespace ApexHUD.Tests.Support;

/// <summary>One hand-written driver entry for <see cref="ManualRace"/> SessionInfo.</summary>
internal sealed record ManualDriver(int CarIdx, int ClassId = 1, int IRating = 2000, int UserId = 0, int TeamId = 0,
    string Name = "", bool IsAi = false, bool IsPaceCar = false, float ClassEstLap = 90f);

/// <summary>
/// Hand-built frames and SessionInfo fed through the production <see cref="SnapshotBuilder"/> — for cases the
/// simulator cannot produce on demand (contradicting iRacing values, identity changes, missing data).
/// All names and IDs here are synthetic.
/// </summary>
internal sealed class ManualRace
{
    public TelemetryFrame Frame { get; } = new(RaceSimulator.BuildLayout());
    public SnapshotBuilder Builder { get; } = new();
    public BuildOptions Options { get; } = new() { HeavyIntervalFrames = 1, StandingsMaxRows = 40, RelativeCarsEachSide = 4 };
    public List<ManualDriver> Drivers { get; } = new();
    public string SessionType { get; set; } = "Race";
    public string EventType { get; set; } = "Race";
    public int Official { get; set; } = 1;
    public bool TeamRacing { get; set; }
    public int SubSessionId { get; set; } = 777;
    public int PlayerIdx { get; set; }
    public int YamlVersion { get; private set; } = 1;
    private string _yaml = "";
    private int _tick;

    static ManualRace() => ApexHUD.Core.Diagnostics.Log.FilePath = null;

    public ManualRace(params ManualDriver[] drivers)
    {
        Drivers.AddRange(drivers);
        Rebuild();
    }

    /// <summary>Regenerates SessionInfo (new version) after changing drivers or session fields.</summary>
    public void Rebuild()
    {
        var inv = CultureInfo.InvariantCulture;
        var sb = new StringBuilder();
        sb.Append("---\nWeekendInfo:\n TrackDisplayName: Manual Circuit\n TrackLength: 5.00 km\n TrackID: 1\n");
        sb.Append(" SessionID: 55\n SubSessionID: ").Append(SubSessionId).Append('\n');
        sb.Append(" Official: ").Append(Official).Append('\n');
        sb.Append(" EventType: ").Append(EventType).Append('\n');
        sb.Append(" TeamRacing: ").Append(TeamRacing ? 1 : 0).Append('\n');
        sb.Append("\nSessionInfo:\n Sessions:\n - SessionNum: 0\n   SessionLaps: unlimited\n   SessionTime: 3600.0000 sec\n");
        sb.Append("   SessionType: ").Append(SessionType).Append("\n   ResultsPositions: \n");
        sb.Append("\nDriverInfo:\n DriverCarIdx: ").Append(PlayerIdx).Append("\n DriverCarFuelMaxLtr: 100.000\n DriverCarEstLapTime: 90.0000\n Drivers:\n");
        foreach (var d in Drivers)
        {
            sb.Append(" - CarIdx: ").Append(d.CarIdx).Append('\n');
            sb.Append("   UserName: ").Append(string.IsNullOrEmpty(d.Name) ? $"Driver {d.CarIdx}" : d.Name).Append('\n');
            sb.Append("   UserID: ").Append(d.UserId != 0 ? d.UserId : 1000 + d.CarIdx).Append('\n');
            sb.Append("   TeamID: ").Append(d.TeamId).Append('\n');
            sb.Append("   CarNumber: \"").Append(d.CarIdx).Append("\"\n");
            sb.Append("   CarIsPaceCar: ").Append(d.IsPaceCar ? 1 : 0).Append('\n');
            sb.Append("   CarIsAI: ").Append(d.IsAi ? 1 : 0).Append('\n');
            sb.Append("   IsSpectator: 0\n");
            sb.Append("   CarClassID: ").Append(d.ClassId).Append('\n');
            sb.Append("   CarClassShortName: C").Append(d.ClassId).Append('\n');
            sb.Append("   CarClassEstLapTime: ").Append(d.ClassEstLap.ToString("0.0000", inv)).Append('\n');
            sb.Append("   IRating: ").Append(d.IRating).Append('\n');
            sb.Append("   LicString: A 3.00\n");
        }
        sb.Append("...\n");
        _yaml = sb.ToString();
        YamlVersion++;
    }

    /// <summary>
    /// Writes one frame at <paramref name="sessionTime"/>: every car in <see cref="Drivers"/> gets the progress
    /// (laps + fraction) from <paramref name="progress"/> (null = not in world); <paramref name="extra"/> may
    /// overwrite anything. Returns the published snapshot.
    /// </summary>
    public TelemetrySnapshot? Step(double sessionTime, Func<int, double?> progress, int sessionState = 4,
        Action<TelemetryFrame>? extra = null)
    {
        var f = Frame;
        Array.Clear(f.Buffer);
        f.Tick = ++_tick;
        f.Write("SessionTime", sessionTime);
        f.Write("SessionTick", _tick);
        f.Write("SessionNum", 0);
        f.Write("SessionState", sessionState);
        f.Write("SessionTimeRemain", 3600.0 - sessionTime);
        f.Write("SessionLapsRemainEx", 32767);
        f.Write("SessionLapsTotal", 32767);
        f.Write("PlayerCarIdx", PlayerIdx);
        f.Write("CamCarIdx", PlayerIdx);
        f.Write("IsOnTrack", true);
        for (int i = 0; i < 64; i++)
        {
            double? x = Drivers.Exists(d => d.CarIdx == i) ? progress(i) : null;
            if (x is double v)
            {
                int lap = (int)Math.Floor(v);
                f.Write("CarIdxLap", lap, i);
                f.Write("CarIdxLapCompleted", lap - 1, i);
                f.Write("CarIdxLapDistPct", (float)(v - lap), i);
                f.Write("CarIdxTrackSurface", 3, i);
                f.Write("CarIdxEstTime", (float)((v - lap) * 90.0), i);
            }
            else
            {
                f.Write("CarIdxLap", -1, i);
                f.Write("CarIdxLapCompleted", -1, i);
                f.Write("CarIdxLapDistPct", -1f, i);
                f.Write("CarIdxTrackSurface", -1, i);
            }
            f.Write("CarIdxTireCompound", -1, i);
        }
        if (Drivers.Exists(d => d.CarIdx == PlayerIdx) && progress(PlayerIdx) is double pp)
        {
            f.Write("Lap", (int)Math.Floor(pp));
            f.Write("LapDistPct", (float)(pp - Math.Floor(pp)));
        }
        extra?.Invoke(f);
        Builder.UpdateSessionInfo(YamlVersion, () => _yaml);
        return Builder.Build(f, Options);
    }

    public static StandingsEntry Entry(TelemetrySnapshot s, int carIdx)
        => s.Standings.SelectMany(g => g.Drivers).First(d => d.CarIdx == carIdx);
}
