using System.Globalization;

namespace ApexHUD.Core.RaceControl.Contracts;

/// <summary>
/// History space (05 §3.1, §9.1). Timelines of different spaces never merge; only <see cref="Live"/> may be written
/// to disk in the MVP (06 §14, D-13).
/// </summary>
public enum HistorySpace : byte
{
    Unknown = 0,
    /// <summary>Live iRacing session on the live edge.</summary>
    Live = 1,
    /// <summary>iRacing replay away from the live edge: memory only, own timeline (05 §9.4).</summary>
    IracingReplay = 2,
    /// <summary>Playback of an ApexHUD .ahtel recording (group of parts in Hardening, 05 §9.2).</summary>
    FilePlayback = 3,
    /// <summary>RaceSimulator scenario (tests may enable disk in a temp folder).</summary>
    Simulation = 4,
    /// <summary>Demo provider: memory only.</summary>
    Demo = 5,
}

/// <summary>
/// Replay state of a frame (05 §5, 05 §9.4). Only <see cref="NotReplay"/> is live until LV-01 fixes the live-edge
/// threshold (03 §4); <see cref="LiveEdge"/> is reserved for that threshold.
/// </summary>
public enum ReplayMode : byte
{
    NotReplay = 0,
    LiveEdge = 1,
    Replay = 2,
}

/// <summary>
/// Stable race identity per history space (05 §3.1, table "RaceKey по пространствам"). Value semantics: two keys are
/// the same race iff all fields are equal. Build only through the factories, which enforce the per-space shape.
/// </summary>
public readonly record struct RaceKey
{
    public HistorySpace Space { get; init; }
    /// <summary>iRacing SubSessionId; 0 for offline sessions and for spaces without one.</summary>
    public long SubSessionId { get; init; }
    public int SessionNum { get; init; }
    /// <summary>Offline live only: track id (05 §3.1).</summary>
    public int TrackId { get; init; }
    /// <summary>Offline live only: hash of the roster (05 §3.1). Computed by the extractor, opaque here.</summary>
    public ulong RosterHash { get; init; }
    /// <summary>Offline live only: session time of the first frame of the timeline.</summary>
    public double FirstFrameSessionTime { get; init; }
    /// <summary>FilePlayback only: recording group (05 §9.2).</summary>
    public Guid RecordingGroupId { get; init; }
    /// <summary>Simulation only: scenario id.</summary>
    public string? ScenarioId { get; init; }
    /// <summary>Simulation only: run number of the scenario.</summary>
    public int RunNumber { get; init; }

    /// <summary>True for a key built by a factory (the default value has no space).</summary>
    public bool IsDefined => Space != HistorySpace.Unknown;

    /// <summary>Live online race: (SubSessionId, SessionNum). Same race → same timeline after reconnect.</summary>
    public static RaceKey LiveOnline(long subSessionId, int sessionNum)
    {
        if (subSessionId <= 0) throw new ArgumentOutOfRangeException(nameof(subSessionId), "online race needs SubSessionId > 0");
        return new RaceKey { Space = HistorySpace.Live, SubSessionId = subSessionId, SessionNum = sessionNum };
    }

    /// <summary>
    /// Live offline session (SubSessionId = 0): (0, SessionNum, TrackId, roster hash, first frame time).
    /// Continuity is not guaranteed (05 §3.1).
    /// </summary>
    public static RaceKey LiveOffline(int sessionNum, int trackId, ulong rosterHash, double firstFrameSessionTime)
    {
        if (double.IsNaN(firstFrameSessionTime)) throw new ArgumentOutOfRangeException(nameof(firstFrameSessionTime));
        return new RaceKey
        {
            Space = HistorySpace.Live, SubSessionId = 0, SessionNum = sessionNum, TrackId = trackId,
            RosterHash = rosterHash, FirstFrameSessionTime = firstFrameSessionTime,
        };
    }

    /// <summary>File playback: (RecordingGroupId, SubSessionId, SessionNum).</summary>
    public static RaceKey FilePlayback(Guid recordingGroupId, long subSessionId, int sessionNum)
    {
        if (recordingGroupId == Guid.Empty) throw new ArgumentOutOfRangeException(nameof(recordingGroupId));
        return new RaceKey { Space = HistorySpace.FilePlayback, RecordingGroupId = recordingGroupId, SubSessionId = subSessionId, SessionNum = sessionNum };
    }

    /// <summary>iRacing replay: (SubSessionId, SessionNum, "replay"); memory only.</summary>
    public static RaceKey IracingReplay(long subSessionId, int sessionNum)
        => new() { Space = HistorySpace.IracingReplay, SubSessionId = subSessionId, SessionNum = sessionNum };

    /// <summary>Simulation: (ScenarioId, run number).</summary>
    public static RaceKey Simulation(string scenarioId, int runNumber)
    {
        if (string.IsNullOrEmpty(scenarioId)) throw new ArgumentException("scenario id required", nameof(scenarioId));
        return new RaceKey { Space = HistorySpace.Simulation, ScenarioId = scenarioId, RunNumber = runNumber };
    }

    /// <summary>Demo: a constant key.</summary>
    public static RaceKey Demo => new() { Space = HistorySpace.Demo };
}

/// <summary>Level of an <see cref="EntryKey"/> (05 §3.1, same three levels as SnapshotBuilder.IdentityOf, 01 §3.1).</summary>
public enum EntryKeyKind : byte
{
    Unknown = 0,
    /// <summary>Team race (TeamRacing = 1, TeamID &gt; 0): <c>T{TeamID}</c>, stable across driver changes.</summary>
    Team = 1,
    /// <summary>Single-driver race (UserID &gt; 0, not AI): <c>U{UserID}</c>.</summary>
    User = 2,
    /// <summary>AI / offline: <c>C{CarIdx}:{CarNumber}:{first Seq}</c>, unique only inside one timeline.</summary>
    Slot = 3,
}

/// <summary>
/// Stable participant key (05 §3.1). <see cref="Canonical"/> is the natural key of <c>EntryRegistered</c> (05 §4.2).
/// <c>CarIdx</c> alone is never an identity.
/// </summary>
public readonly record struct EntryKey
{
    public EntryKeyKind Kind { get; init; }
    /// <summary>TeamID for <see cref="EntryKeyKind.Team"/>, UserID for <see cref="EntryKeyKind.User"/>, 0 otherwise.</summary>
    public long Id { get; init; }
    /// <summary>Slot level only: CarIdx at registration.</summary>
    public int CarIdx { get; init; }
    /// <summary>Slot level only: SessionInfo CarNumber string with leading zeros ("07" ≠ "7").</summary>
    public string? CarNumber { get; init; }
    /// <summary>
    /// Slot level only: <c>Seq</c> of the first registration in the timeline (05 §3.1). The extractor does not know
    /// <c>Seq</c> and emits 0; the history thread stamps it before the event is reduced.
    /// </summary>
    public long FirstSeq { get; init; }

    public static EntryKey Team(long teamId)
    {
        if (teamId <= 0) throw new ArgumentOutOfRangeException(nameof(teamId));
        return new EntryKey { Kind = EntryKeyKind.Team, Id = teamId, CarIdx = -1 };
    }

    public static EntryKey User(long userId)
    {
        if (userId <= 0) throw new ArgumentOutOfRangeException(nameof(userId));
        return new EntryKey { Kind = EntryKeyKind.User, Id = userId, CarIdx = -1 };
    }

    public static EntryKey Slot(int carIdx, string carNumber, long firstSeq)
    {
        if (carIdx < 0 || carIdx >= LiveRaceSample.MaxCars) throw new ArgumentOutOfRangeException(nameof(carIdx));
        ArgumentNullException.ThrowIfNull(carNumber);
        if (firstSeq < 0) throw new ArgumentOutOfRangeException(nameof(firstSeq));
        return new EntryKey { Kind = EntryKeyKind.Slot, CarIdx = carIdx, CarNumber = carNumber, FirstSeq = firstSeq };
    }

    /// <summary>Canonical text form of 05 §3.1: <c>T123</c>, <c>U456</c>, <c>C7:07:1234</c>; empty for the default value.</summary>
    public string Canonical => Kind switch
    {
        EntryKeyKind.Team => "T" + Id.ToString(CultureInfo.InvariantCulture),
        EntryKeyKind.User => "U" + Id.ToString(CultureInfo.InvariantCulture),
        EntryKeyKind.Slot => "C" + CarIdx.ToString(CultureInfo.InvariantCulture) + ":" + CarNumber + ":" + FirstSeq.ToString(CultureInfo.InvariantCulture),
        _ => "",
    };

    public override string ToString() => Canonical;
}

/// <summary>Level of a <see cref="DriverKey"/>.</summary>
public enum DriverKeyKind : byte
{
    Unknown = 0,
    /// <summary>Real user: <c>U{UserID}</c>.</summary>
    User = 1,
    /// <summary>AI or offline driver without a UserID: entry key + display name, unique inside one timeline.</summary>
    EntryName = 2,
}

/// <summary>Stable driver key (05 §3.1: <c>DriverKey</c> → <c>int DriverId</c>).</summary>
public readonly record struct DriverKey
{
    public DriverKeyKind Kind { get; init; }
    public long UserId { get; init; }
    /// <summary><see cref="DriverKeyKind.EntryName"/> only: canonical entry key.</summary>
    public string? EntryKey { get; init; }
    /// <summary><see cref="DriverKeyKind.EntryName"/> only: display name from SessionInfo.</summary>
    public string? Name { get; init; }

    public static DriverKey User(long userId)
    {
        if (userId <= 0) throw new ArgumentOutOfRangeException(nameof(userId));
        return new DriverKey { Kind = DriverKeyKind.User, UserId = userId };
    }

    public static DriverKey EntryName(EntryKey entry, string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return new DriverKey { Kind = DriverKeyKind.EntryName, EntryKey = entry.Canonical, Name = name };
    }

    public string Canonical => Kind switch
    {
        DriverKeyKind.User => "U" + UserId.ToString(CultureInfo.InvariantCulture),
        DriverKeyKind.EntryName => "E" + EntryKey + ":" + Name,
        _ => "",
    };

    public override string ToString() => Canonical;
}

/// <summary>
/// Immutable driver identity from SessionInfo (06 §5.1 <c>Driver</c>). Only what identity and the UI need (06 §12):
/// no iRating, licence, club, setup or livery.
/// </summary>
public sealed record DriverIdentity(DriverKey Key, long UserId, string DisplayName, string Abbreviation);

/// <summary>
/// Immutable entry identity from SessionInfo (06 §5.1 <c>RaceEntry</c>, <c>Team</c>). Created by the extractor only
/// when the SessionInfo version changes and passed by reference through the channel (05 §7.1, 11 §3.1), so strings are
/// never copied per event. Attachment of <c>EntryRegistered</c> and <c>EntryIdentityChanged</c>.
/// </summary>
public sealed record EntryIdentity
{
    public required EntryKey Key { get; init; }
    public int CarIdx { get; init; } = -1;
    /// <summary>SessionInfo CarNumber with leading zeros.</summary>
    public string CarNumber { get; init; } = "";
    public int CarNumberRaw { get; init; }
    public int ClassId { get; init; }
    public string ClassName { get; init; } = "";
    /// <summary>Class colour as 0xRRGGBB from SessionInfo.</summary>
    public uint ClassColorRgb { get; init; }
    public int CarId { get; init; }
    public string CarPath { get; init; } = "";
    public string CarName { get; init; } = "";
    /// <summary>TeamID when TeamRacing = 1, else 0.</summary>
    public long TeamId { get; init; }
    /// <summary>Team name (or the driver name outside team races, LT-07).</summary>
    public string TeamName { get; init; } = "";
    /// <summary>Driver in the slot at registration time.</summary>
    public DriverIdentity? Driver { get; init; }
    public bool IsAi { get; init; }
    public bool IsPaceCar { get; init; }
    public bool IsSpectator { get; init; }
    /// <summary>SessionInfo update counter the identity was read from.</summary>
    public int SessionInfoVersion { get; init; }
}

/// <summary>Who assigned "our team" (05 §3.2, event <c>OwnEntryAssigned</c>).</summary>
public enum OwnEntrySource : byte
{
    Unknown = 0,
    /// <summary>Router: entry of PlayerCarIdx when it is a real participant (not spectator, not pace car).</summary>
    Auto = 1,
    /// <summary>User choice in the window. Camera changes never assign (SC-21).</summary>
    User = 2,
}
