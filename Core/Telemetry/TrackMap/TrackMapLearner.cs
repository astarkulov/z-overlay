using ApexHUD.Core.Diagnostics;

namespace ApexHUD.Core.Telemetry.TrackMap;

/// <summary>
/// Pipeline glue around <see cref="TrackMapRecorder"/> and <see cref="TrackMapStore"/>: per track configuration it
/// loads the stored map, keeps learning from the player's clean laps until the map is complete, saves every
/// improvement, and offers a short state text for the canvas. Call <see cref="SetTrack"/>, <see cref="Add"/> and
/// <see cref="ResetLap"/> from the telemetry thread; <see cref="Map"/> and <see cref="StatusText"/> are immutable
/// snapshots that may be read from any thread.
/// </summary>
public sealed class TrackMapLearner
{
    /// <summary>A stored map whose track length differs more than this from the session's is ignored (layout changed).</summary>
    public const double StoredLengthTolerance = 0.02;
    public const string WaitingText = "Waiting for track info…";
    public const string LearningText = "Learning track… drive one clean lap";

    private readonly TrackMapStore _store;
    private readonly TrackMapRecorderOptions? _options;
    private readonly bool _saveInBackground;
    private readonly object _saveGate = new();
    private TrackMapRecorder? _recorder;
    private volatile TrackMapData? _map;
    private volatile string _status = WaitingText;
    private int _statusKey = int.MinValue;
    private bool _showRejection; // the latest lap was rejected and nothing has happened since (no reset, no new lap)
    private Task _lastSave = Task.CompletedTask;

    public TrackMapLearner(TrackMapStore store, TrackMapRecorderOptions? options = null, bool saveInBackground = true)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _options = options;
        _saveInBackground = saveInBackground;
    }

    public int TrackId { get; private set; }
    public string TrackConfig { get; private set; } = "";
    public double TrackLengthMeters { get; private set; }
    /// <summary>Best map for the current track (stored or learned), null while none exists. Immutable.</summary>
    public TrackMapData? Map => _map;
    /// <summary>Text for the canvas while <see cref="Map"/> is null ("" once a map exists).</summary>
    public string StatusText => _status;
    public TrackMapLoadResult? LastLoad { get; private set; }
    public TrackMapRecorder? Recorder => _recorder;
    /// <summary>Completes when the most recent save finished (tests, shutdown).</summary>
    public Task LastSave { get { lock (_saveGate) return _lastSave; } }

    /// <summary>
    /// Sets the track from session info (WeekendInfo.TrackID, TrackConfigName, TrackLength in metres).
    /// Cheap when nothing changed; on a change the stored map is loaded and learning restarts for that track.
    /// </summary>
    public void SetTrack(int trackId, string? trackConfig, double trackLengthMeters)
    {
        string config = trackConfig ?? "";
        double length = double.IsFinite(trackLengthMeters) && trackLengthMeters > 0 ? trackLengthMeters : 0;
        if (trackId == TrackId && string.Equals(config, TrackConfig, StringComparison.Ordinal) && length.Equals(TrackLengthMeters))
            return;

        TrackId = trackId;
        TrackConfig = config;
        TrackLengthMeters = length;
        _recorder = null;
        _map = null;
        _showRejection = false;
        LastLoad = null;
        if (trackId > 0)
        {
            var load = _store.Load(trackId, config);
            var seed = load.Map;
            if (seed != null && length > 0 && seed.TrackLengthMeters > 0
                && Math.Abs(seed.TrackLengthMeters / length - 1.0) > StoredLengthTolerance)
            {
                string msg = $"stored map is for a {seed.TrackLengthMeters:0} m layout, session says {length:0} m";
                Log.Warn("TrackMap", $"Ignoring stored map of track {trackId}: {msg}");
                load = load with { Status = TrackMapLoadStatus.Invalid, Map = null, Message = msg };
                seed = null;
            }
            LastLoad = load;
            _recorder = new TrackMapRecorder(trackId, config, length, seed, _options);
            _map = _recorder.Map;
        }
        RefreshStatus(force: true);
    }

    /// <summary>
    /// Feeds one player sample (every telemetry frame while the player drives live; not in replays or while
    /// spectating). Saves the map when it improved.
    /// </summary>
    public TrackMapLapOutcome Add(in TrackMapSample sample)
    {
        var rec = _recorder;
        if (rec == null) return TrackMapLapOutcome.None;
        var outcome = rec.Add(sample);
        if (outcome != TrackMapLapOutcome.None) _showRejection = outcome == TrackMapLapOutcome.Rejected;
        if (outcome == TrackMapLapOutcome.Accepted && rec.Map != null)
        {
            _map = rec.Map;
            Save(rec.Map);
        }
        RefreshStatus(force: outcome != TrackMapLapOutcome.None);
        return outcome;
    }

    /// <summary>Drops the lap in progress (e.g. the player left the car or the session changed). Learned laps are kept.</summary>
    public void ResetLap()
    {
        _recorder?.Reset();
        _showRejection = false;
        RefreshStatus(force: true);
    }

    private void Save(TrackMapData map)
    {
        if (!_saveInBackground)
        {
            _store.TrySave(map, out _);
            return;
        }
        lock (_saveGate)
        {
            // Chained so saves land in order; TrySave never throws
            _lastSave = _lastSave.ContinueWith(_ => _store.TrySave(map, out string _), CancellationToken.None,
                TaskContinuationOptions.None, TaskScheduler.Default);
        }
    }

    private void RefreshStatus(bool force)
    {
        var rec = _recorder;
        int key;
        if (rec == null) key = -1;
        else if (rec.Map != null) key = -2;
        else if (rec.IsRecordingLap) key = (int)(rec.CurrentLapProgress * 100);
        else if (_showRejection && rec.LastResult.Outcome == TrackMapLapOutcome.Rejected) key = -3;
        else key = -4;
        if (!force && key == _statusKey) return;
        _statusKey = key;

        _status = key switch
        {
            -1 => WaitingText,
            -2 => "",
            -3 => $"Lap not usable ({Describe(rec!.LastResult.Reason)}) — drive one clean lap",
            -4 => LearningText,
            _ => $"Learning track… {key}% of a clean lap"
        };
    }

    /// <summary>Short human reason for a rejected lap.</summary>
    public static string Describe(TrackMapRejectReason reason) => reason switch
    {
        TrackMapRejectReason.NotInWorld => "left the track",
        TrackMapRejectReason.OffTrack => "off track",
        TrackMapRejectReason.PitRoad => "pit lane",
        TrackMapRejectReason.Towed => "tow",
        TrackMapRejectReason.BadSample => "bad data",
        TrackMapRejectReason.TimeGap => "telemetry gap",
        TrackMapRejectReason.TimeReversed => "session changed",
        TrackMapRejectReason.LapDistJump or TrackMapRejectReason.LapCounterJump => "reset",
        TrackMapRejectReason.WentBackwards => "went backwards",
        TrackMapRejectReason.Spin => "spin",
        TrackMapRejectReason.TooShort or TrackMapRejectReason.IncompleteCoverage => "incomplete lap",
        TrackMapRejectReason.LengthOutOfRange => "lap length mismatch",
        TrackMapRejectReason.ClosureTooLarge => "lap did not close",
        TrackMapRejectReason.InconsistentWithMap => "differs from other laps",
        TrackMapRejectReason.InvalidGeometry => "invalid shape",
        _ => "not clean"
    };
}
