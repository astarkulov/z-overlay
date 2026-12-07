using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.Telemetry;
using ApexHUD.Core.Telemetry.Engines;

namespace ApexHUD.Core.RaceControl.Extraction;

/// <summary>
/// One telemetry frame as the extractor sees it: views of <see cref="SnapshotBuilder"/>'s per-car arrays, valid for one
/// <see cref="RaceEventExtractor.Extract"/> call. Nothing is copied.
/// </summary>
public readonly ref struct ExtractionFrame
{
    public required double SessionTime { get; init; }
    public required int SessionNum { get; init; }
    /// <summary>SDK SessionState (1 get in car … 4 racing, 5 checkered, 6 cool down).</summary>
    public required int SessionState { get; init; }
    /// <summary>Raw SDK SessionFlags of this client (SDK-17).</summary>
    public required uint SessionFlags { get; init; }
    public required bool IsRaceSession { get; init; }
    /// <summary>PlayerCarIdx; −1 unknown.</summary>
    public required int PlayerCarIdx { get; init; }
    public required ReadOnlySpan<int> LapCompleted { get; init; }
    public required ReadOnlySpan<int> TrackSurface { get; init; }
    public required ReadOnlySpan<float> LapDistPct { get; init; }
    public required ReadOnlySpan<float> LastLapTime { get; init; }
    public required ReadOnlySpan<int> Position { get; init; }
    public required ReadOnlySpan<int> ClassPosition { get; init; }
}

/// <summary>
/// Race Control event extraction (docs/race-control/05 §5, TEL-03): the extension of <see cref="SnapshotBuilder"/> that
/// turns what the phase 2 engines already compute into the domain events of 05 §4.2. Owned by one builder, telemetry
/// thread only; no IO, no waiting, no logging. Timing, pit and fuel rules are not repeated here (AGENTS.md §6):
/// <list type="bullet">
/// <item><b>Laps.</b> A lap is completed when <c>CarIdxLapCompleted</c> grows. The crossing time τ(k) is
/// <see cref="RaceTimingTracker.TryTimeAt"/> at the whole-lap progress point the car has just passed (07 §2.3); the lap is
/// held by <see cref="PendingLapTable"/> and released once (SDK value, 3 s timeout or next crossing) with its time source.
/// Header time = τ(k), quality <see cref="EventQuality.Interpolated"/>. A jump of more than one lap (data gap) releases
/// only the last lap, as <see cref="EventQuality.AfterGap"/>; the laps in between are left to the results reconciliation
/// (05 §7.3). The first sighting of a car only sets the baseline: laps before the timeline are never created (SC-09).</item>
/// <item><b>Pit visits.</b> <see cref="PitStateTracker"/> (PIT-01) writes its transitions into <see cref="PitScratch"/>;
/// they are copied to the frame buffer in order. At <c>PitExited</c> the reference pass R_sec of 07 §4.3 —
/// <see cref="RaceTimingTracker.TryCleanPassSeconds"/> over [p_in − 1, p_out − 1] — is filled into <c>PitExited</c> and
/// <c>PitVisitCompleted</c>, and LL = Λ − R_sec into the latter. Not a clean pass → NaN (never a guess).</item>
/// <item><b>Refuel.</b> Own car only: <see cref="FuelTracker.TryTakeRefuelObservation"/> (PIT-02) → <c>RefuelObserved</c>.</item>
/// <item><b>Identity.</b> <c>EntryRegistered</c>, <c>EntryIdentityChanged</c>, <c>DriverChanged</c> come from
/// <c>SnapshotBuilder.ApplyIdentityChanges</c> with the phase 2 rule <c>IdentityOf</c> (01 §3.1). They are queued when
/// SessionInfo is applied and written at the start of the next frame, after the laps of a slot that changed hands.</item>
/// <item><b>Session and flags.</b> <c>RaceSessionStarted</c> when the timeline begins (first frame with SessionInfo,
/// new session key, or Race Control switched on), <c>RaceSessionEnded</c> on a session change or the cool-down after
/// the checkered flag, <c>RaceFlagChanged</c> on a change of the race-level flags or phase, <c>ResultsSnapshotObserved</c>
/// after a SessionInfo update but not more often than every <see cref="ResultsMinIntervalSeconds"/> of session time.
/// A timeline that begins in a running race starts with <c>TelemetryGapDetected{LateJoin}</c> (05 §3.3).</item>
/// <item><b>Our team</b> (05 §3.2, DL-040, DL-041). <c>OwnEntryAssigned{Auto}</c> at most once per timeline, for the slot
/// <c>PlayerCarIdx</c> = SessionInfo <c>DriverInfo.DriverCarIdx</c>, once that slot is registered in the timeline and only
/// when it is a real participant (not a spectator, not the pace car); written in a live (not replay) frame so that it
/// reaches the live timeline. The draft carries the slot (<c>CarIdx</c>), <c>EntryId</c> −1: the history resolves the
/// entry. The camera (<c>CamCarIdx</c>) is not part of <see cref="ExtractionFrame"/>: what the broadcast shows never
/// decides our team, and nothing here writes to the simulator. The user's choice (<c>OwnEntryAssigned{User}</c>) wins
/// over Auto by the rule of the history reducer (HIST-01).</item>
/// </list>
/// Allocation: none per frame; only on a new SessionInfo (identity objects, results copy, 11 §3.1 / B-02).
/// </summary>
public sealed class RaceEventExtractor
{
    public const int MaxCars = 64;
    /// <summary>05 §5: <c>ResultsSnapshotObserved</c> at most once per 10 s of session time.</summary>
    public const double ResultsMinIntervalSeconds = 10.0;
    /// <summary>
    /// <see cref="PitStateTracker"/> writes at most 5 drafts per car and update (entered, stall reached, stall left,
    /// exited, completed), so 8 per car can never overflow.
    /// </summary>
    public const int PitScratchCapacity = 8 * MaxCars;
    /// <summary>A crossing whose progress point the timing tracker has not reached yet is retried this long, then timed by the frame.</summary>
    public const double CrossingRetrySeconds = 2.0;

    /// <summary>
    /// Race-level bits of <c>SessionFlags</c> (SDK-17). Bits about this client's own car (blue, black, repair, crossed,
    /// disqualify …) are not race flags and do not produce <c>RaceFlagChanged</c>.
    /// </summary>
    public const uint RaceFlagMask = (uint)(SessionFlagMask.Checkered | SessionFlagMask.White | SessionFlagMask.Green
        | SessionFlagMask.Yellow | SessionFlagMask.Red | SessionFlagMask.Debris | SessionFlagMask.YellowWaving
        | SessionFlagMask.OneLapToGreen | SessionFlagMask.GreenHeld | SessionFlagMask.Caution | SessionFlagMask.CautionWaving);

    private const int SurfaceNotInWorld = -1;
    private const int SessionStateRacing = 4;
    private const int SessionStateCoolDown = 6;

    private readonly RaceTimingTracker _timing;
    private readonly PitStateTracker _pits;
    private readonly PendingLapTable _laps = new();

    // Timeline
    private bool _open;
    private bool _ended;
    private long _subSessionId;
    private int _sessionNum;
    private double _lastTime = double.NaN;
    private uint _flags;
    private RacePhase _phase;
    private int _sessionState;

    // Per car: laps
    private readonly bool[] _lapSeen = new bool[MaxCars];
    private readonly int[] _prevCompleted = new int[MaxCars];
    private readonly LapFlags[] _lapAcc = new LapFlags[MaxCars];
    private readonly bool[] _everInWorld = new bool[MaxCars];
    private readonly int[] _towsSeen = new int[MaxCars];
    // Crossing seen but its progress point not reached by the timing tracker yet
    private readonly int[] _deferLap = new int[MaxCars];
    private readonly double[] _deferPoint = new double[MaxCars];
    private readonly double[] _deferSince = new double[MaxCars];
    private readonly EventQuality[] _deferQuality = new EventQuality[MaxCars];
    // Lap facts of the last two crossings per car (a release may come after the next crossing)
    private readonly LapFacts[] _facts = new LapFacts[MaxCars * 2];

    // Identity (SessionInfo)
    private readonly long[] _regIdentity = new long[MaxCars];
    private readonly int[] _regUser = new int[MaxCars];
    private readonly List<IdentityNote> _identityQueue = new(2 * MaxCars);
    private readonly PendingLapRelease[] _handOverLaps = new PendingLapRelease[PendingLapTable.ReleasedCapacity];
    private int _handOverCount;
    private bool _resultsPending;
    private double _lastResultsTime = double.NaN;

    private RaceKey _raceKey;

    // Our team (05 §3.2): OwnEntryAssigned{Auto} written for this timeline
    private bool _ownAutoWritten;

    public RaceEventExtractor(RaceTimingTracker timing, PitStateTracker pits)
    {
        _timing = timing ?? throw new ArgumentNullException(nameof(timing));
        _pits = pits ?? throw new ArgumentNullException(nameof(pits));
        Reset();
    }

    /// <summary>Buffer to give <see cref="PitStateTracker.Update(double, ReadOnlySpan{int}, ReadOnlySpan{bool}, ReadOnlySpan{int}, ReadOnlySpan{float}, double, PlayerPitInputs, RaceEventBuffer?, int)"/>; cleared by <see cref="Extract"/>.</summary>
    public RaceEventBuffer PitScratch { get; } = new(PitScratchCapacity);

    /// <summary>A timeline has begun (<c>RaceSessionStarted</c> written) and has not been closed by a session change.</summary>
    public bool TimelineOpen => _open;

    /// <summary><c>RaceSessionEnded{Checkered}</c> has been written for the open timeline.</summary>
    public bool TimelineEnded => _ended;

    /// <summary>
    /// The race key of the open timeline read as a Live session (05 §3.1): online (SubSessionId, SessionNum), offline
    /// (0, SessionNum, TrackId, roster hash, first frame time). Default when no timeline is open. Other spaces are keyed
    /// by the router, which knows the source kind.
    /// </summary>
    public RaceKey LiveRaceKey => _raceKey;

    /// <summary>Drafts lost because a buffer was full, since the last <see cref="Reset"/> (frame buffer losses are also in its own counter).</summary>
    public long PitScratchOverflow { get; private set; }

    /// <summary>Forgets everything without writing events (source switched, Race Control switched off and on).</summary>
    public void Reset()
    {
        _open = false;
        _ended = false;
        _subSessionId = 0;
        _sessionNum = 0;
        _lastTime = double.NaN;
        _flags = 0;
        _phase = RacePhase.Unknown;
        _sessionState = 0;
        _laps.Reset();
        _laps.ClearReleased();
        for (int i = 0; i < MaxCars; i++) ForgetCar(i);
        Array.Clear(_regIdentity);
        Array.Clear(_regUser);
        _identityQueue.Clear();
        _handOverCount = 0;
        _resultsPending = false;
        _lastResultsTime = double.NaN;
        _raceKey = default;
        _ownAutoWritten = false;
        PitScratch.Clear();
    }

    private void ForgetCar(int i)
    {
        _lapSeen[i] = false;
        _prevCompleted[i] = -1;
        _lapAcc[i] = LapFlags.None;
        _everInWorld[i] = false;
        _towsSeen[i] = 0;
        _deferLap[i] = 0;
        _deferPoint[i] = double.NaN;
        _deferSince[i] = double.NaN;
        _deferQuality[i] = EventQuality.None;
    }

    // ------------------------------------------------------------------ SessionInfo (from ApplyIdentityChanges)

    /// <summary>
    /// One SessionInfo driver row, called from <c>SnapshotBuilder.ApplyIdentityChanges</c> with the phase 2 identity
    /// <paramref name="identity"/> (<c>IdentityOf</c>). Decides against what this timeline registered:
    /// an unknown slot → <c>EntryRegistered</c>; another identity in the same event → <c>EntryIdentityChanged</c> (the
    /// pending lap of the old holder is released first and the slot's lap state is forgotten, as phase 2 resets the car);
    /// the same team with another user → <c>DriverChanged</c>. Nothing is decided while no timeline is open: the timeline
    /// start registers the whole roster.
    /// </summary>
    public void OnSessionInfoRow(YamlDriverMeta d, long identity, bool sameEvent, bool teamRacing, int version)
    {
        int i = d.CarIdx;
        if (!_open || (uint)i >= MaxCars) return;
        long reg = _regIdentity[i];
        if (reg == 0)
        {
            Register(i, d, identity);
            _identityQueue.Add(new IdentityNote(RaceEventKind.EntryRegistered, i, Identity(d, teamRacing, version), null, 0, version));
            return;
        }
        if (reg != identity)
        {
            if (!sameEvent) return; // another event: the session key changes and the next timeline registers everyone
            if (_laps.Flush(i)) HandOverReleased();
            _laps.Forget(i);
            ForgetCar(i);
            Register(i, d, identity);
            _identityQueue.Add(new IdentityNote(RaceEventKind.EntryIdentityChanged, i, Identity(d, teamRacing, version), null, 0, version));
            return;
        }
        if (_regUser[i] != d.UserId)
        {
            _regUser[i] = d.UserId;
            _identityQueue.Add(new IdentityNote(RaceEventKind.DriverChanged, i, null, Driver(d, EntryKeyOf(d, teamRacing)), d.UserId, version));
        }
    }

    /// <summary>A SessionInfo version was accepted: the results reconciliation becomes due (05 §5).</summary>
    public void OnSessionInfoApplied() => _resultsPending = true;

    private void Register(int i, YamlDriverMeta d, long identity)
    {
        _regIdentity[i] = identity;
        _regUser[i] = d.UserId;
    }

    private void HandOverReleased()
    {
        foreach (var r in _laps.Released)
            if (_handOverCount < _handOverLaps.Length) _handOverLaps[_handOverCount++] = r;
        _laps.ClearReleased();
    }

    // ------------------------------------------------------------------ session change (from BuildCore, before the reset)

    /// <summary>
    /// The builder's session key changed: pending laps of the old session are released, <c>RaceSessionEnded{SessionChanged}</c>
    /// is written with the old session's last time, and the timeline closes. The next <see cref="Extract"/> begins a new one.
    /// </summary>
    public void OnSessionChanging(RaceEventBuffer events, in RaceEventSource source, ReadOnlySpan<int> position, ReadOnlySpan<int> classPosition)
    {
        if (!_open) return;
        if (!_ended)
        {
            _laps.FlushAll();
            WriteReleased(events, in source, _sessionNum, position, classPosition, positionsKnown: true);
            Write(events, in source, RaceEventKind.RaceSessionEnded, _lastTime, _sessionNum, -1, ValueOrigin.Observed, EventQuality.None,
                new SessionEndedPayload { SubSessionId = _subSessionId, Reason = SessionEndReason.SessionChanged });
        }
        Reset();
    }

    // ------------------------------------------------------------------ frame

    /// <summary>
    /// Extracts the events of one frame into <paramref name="events"/>; call after the engines were updated with
    /// <see cref="PitScratch"/>. <paramref name="meta"/> is the SessionInfo in use; nothing happens before the first one.
    /// </summary>
    public void Extract(in ExtractionFrame f, YamlSessionMeta meta, bool metaValid, int metaVersion, FuelTracker fuel,
        RaceEventBuffer events, in RaceEventSource source)
    {
        try
        {
            // No timeline before the first SessionInfo; an open one goes on while SessionInfo is re-read (reconnect)
            if (!_open && !metaValid) return;
            double t = f.SessionTime;
            bool gap = !double.IsNaN(_lastTime) && (t < _lastTime || t - _lastTime > PitStateTracker.MaxUpdateGapSeconds);

            if (!_open)
            {
                Begin(in f, meta, metaVersion, events, in source);
            }
            else
            {
                // Laps of slots that changed hands belong to the old holders: before the identity events
                WriteHandOver(events, in source, f.SessionNum);
                WriteIdentityQueue(events, in source, t, f.SessionNum);
            }
            _identityQueue.Clear();
            _handOverCount = 0;

            // After the registrations: the history resolves the slot of PlayerCarIdx to its entry
            if (!_ownAutoWritten && metaValid && source.Replay == ReplayMode.NotReplay)
                WriteOwnEntryAuto(meta, t, f.SessionNum, events, in source);

            WriteFlags(in f, events, in source);

            if (!_ended)
            {
                WritePits(events, in source);
                WriteRefuel(fuel, f.PlayerCarIdx, events, in source);
                TrackLaps(in f, gap);
                _laps.Update(t, f.LastLapTime);
                WriteReleased(events, in source, f.SessionNum, f.Position, f.ClassPosition, positionsKnown: true);
            }
            else
            {
                while (fuel.TryTakeRefuelObservation(out _)) { }
            }

            if (metaValid) WriteResults(meta, metaVersion, t, f.SessionNum, events, in source);

            if (!_ended && f.SessionState >= SessionStateCoolDown && _sessionState < SessionStateCoolDown && _sessionState > 0)
            {
                // Cool-down after the checkered flag: every car has finished (or the sim gave up waiting)
                _laps.FlushAll();
                WriteReleased(events, in source, f.SessionNum, f.Position, f.ClassPosition, positionsKnown: true);
                Write(events, in source, RaceEventKind.RaceSessionEnded, t, f.SessionNum, -1, ValueOrigin.Measured, EventQuality.None,
                    new SessionEndedPayload { SubSessionId = _subSessionId, Reason = SessionEndReason.Checkered });
                _ended = true;
            }
            _sessionState = f.SessionState;
            _lastTime = t;
            _sessionNum = f.SessionNum;
        }
        finally
        {
            PitScratch.Clear();
            _laps.ClearReleased();
        }
    }

    private void Begin(in ExtractionFrame f, YamlSessionMeta meta, int metaVersion, RaceEventBuffer events, in RaceEventSource source)
    {
        double t = f.SessionTime;
        int num = f.SessionNum;
        _open = true;
        _ended = false;
        _subSessionId = meta.SubSessionId;
        _sessionNum = num;
        _laps.Reset();
        _laps.ClearReleased();
        for (int i = 0; i < MaxCars; i++) ForgetCar(i);
        Array.Clear(_regIdentity);
        Array.Clear(_regUser);
        _handOverCount = 0;

        var rows = SortedRows(meta);
        ulong rosterHash = RosterHash(rows);
        _raceKey = meta.SubSessionId > 0
            ? RaceKey.LiveOnline(meta.SubSessionId, num)
            : RaceKey.LiveOffline(num, meta.TrackId, rosterHash, t);

        string type = meta.SessionTypesByNum.TryGetValue(num, out var st) ? st : "";
        int laps = LapsLimit(meta, num);
        double secs = TimeLimit(meta, num);
        var payload = new SessionStartedPayload
        {
            SubSessionId = meta.SubSessionId,
            TimeTotalSeconds = secs > 0 ? secs : double.NaN,
            TrackLengthMeters = meta.TrackLengthMeters > 0 ? meta.TrackLengthMeters : double.NaN,
            TrackId = meta.TrackId,
            LapsTotal = laps > 0 ? laps : -1,
            Session = KindOf(type),
            EndRule = EndRuleOf(meta, num),
            IsTeamRace = meta.IsTeamRacing,
        };
        var names = new SessionDescriptor
        {
            TrackName = meta.TrackDisplayName ?? "",
            TrackConfig = meta.TrackConfigName ?? "",
            SessionTypeName = type,
            AltAssetTag = meta.AltAssetTag ?? "",
            DcRuleSet = meta.DCRuleSet ?? "",
        };
        Write(events, in source, RaceEventKind.RaceSessionStarted, t, num, -1, ValueOrigin.Measured, EventQuality.None, in payload, names);

        foreach (var d in rows)
        {
            long id = SnapshotBuilder.IdentityOf(d, meta.IsTeamRacing);
            Register(d.CarIdx, d, id);
            var reg = new EntryRegisteredPayload
            {
                TeamId = meta.IsTeamRacing && d.TeamId > 0 ? d.TeamId : 0,
                UserId = d.UserId,
                ClassId = d.CarClassId,
                SessionInfoVersion = metaVersion,
                KeyKind = EntryKeyOf(d, meta.IsTeamRacing).Kind,
                IsAi = d.IsAi,
                IsPaceCar = d.CarIsPaceCar == 1,
                IsSpectator = d.IsSpectator == 1,
            };
            Write(events, in source, RaceEventKind.EntryRegistered, t, num, d.CarIdx, ValueOrigin.Measured, EventQuality.None, in reg,
                Identity(d, meta.IsTeamRacing, metaVersion));
        }

        // Late join (05 §3.3): the race is already running and laps were completed before the first frame
        if (f.IsRaceSession && f.SessionState >= SessionStateRacing)
        {
            bool lapsDone = false;
            for (int i = 0; i < MaxCars && i < f.LapCompleted.Length; i++)
                if (f.LapCompleted[i] >= 1) { lapsDone = true; break; }
            if (lapsDone)
            {
                Write(events, in source, RaceEventKind.TelemetryGapDetected, 0, num, -1, ValueOrigin.Observed, EventQuality.None,
                    new TelemetryGapPayload
                    {
                        Reason = GapReason.LateJoin, FromSessionTime = 0, ToSessionTime = t, SourceGeneration = source.SourceGeneration,
                    });
            }
        }

        // Baselines: what the cars have done so far is not this timeline's to report
        for (int i = 0; i < MaxCars; i++)
        {
            int c = i < f.LapCompleted.Length ? f.LapCompleted[i] : -1;
            bool inWorld = i < f.TrackSurface.Length && f.TrackSurface[i] != SurfaceNotInWorld && i < f.LapDistPct.Length && f.LapDistPct[i] >= 0f;
            if (inWorld)
            {
                _lapSeen[i] = true;
                _prevCompleted[i] = c;
                _everInWorld[i] = true;
            }
            _towsSeen[i] = _pits.TowsOrResets(i);
        }

        _flags = 0;
        _phase = RacePhase.Unknown;
        _sessionState = f.SessionState;
        _resultsPending = true;
        _lastResultsTime = double.NaN;
        _identityQueue.Clear();
        _ownAutoWritten = false;
    }

    // ------------------------------------------------------------------ our team (05 §3.2)

    /// <summary>
    /// <c>OwnEntryAssigned{Auto}</c> for the slot <c>DriverInfo.DriverCarIdx</c> (PlayerCarIdx), once per timeline. Not
    /// written while the slot is unknown or not yet registered in this timeline (tried again on later frames), nor for a
    /// spectator or the pace car (05 §3.2, SC-20: the window asks the user instead). A draft the full frame buffer drops
    /// (counted in its overflow, 05 §7.5) does not count as written: it is tried again on the next frame, so at most one
    /// Auto per timeline leaves the extractor and an overflow does not lose it. No allocation.
    /// </summary>
    private void WriteOwnEntryAuto(YamlSessionMeta meta, double t, int sessionNum, RaceEventBuffer events, in RaceEventSource source)
    {
        int i = meta.DriverCarIdx;
        if ((uint)i >= MaxCars || _regIdentity[i] == 0) return;
        if (!meta.DriversByIdx.TryGetValue(i, out var d) || d.CarIdx != i) return;
        if (d.IsSpectator == 1 || d.CarIsPaceCar == 1) return;
        _ownAutoWritten = Write(events, in source, RaceEventKind.OwnEntryAssigned, t, sessionNum, i, ValueOrigin.Computed,
            EventQuality.Inferred, new OwnEntryAssignedPayload { Source = OwnEntrySource.Auto });
    }

    // ------------------------------------------------------------------ flags

    private void WriteFlags(in ExtractionFrame f, RaceEventBuffer events, in RaceEventSource source)
    {
        uint flags = f.SessionFlags & RaceFlagMask;
        var phase = PhaseOf(f.SessionState, flags);
        if (flags == _flags && phase == _phase) return;
        Write(events, in source, RaceEventKind.RaceFlagChanged, f.SessionTime, f.SessionNum, -1, ValueOrigin.Measured, EventQuality.None,
            new RaceFlagChangedPayload { OldFlags = _flags, NewFlags = flags, OldPhase = _phase, NewPhase = phase });
        _flags = flags;
        _phase = phase;
    }

    /// <summary>Race phase from SessionState and the race-level flags (SDK-02, SDK-17). Local yellows stay Green.</summary>
    public static RacePhase PhaseOf(int sessionState, uint flags)
    {
        if (sessionState <= 0) return RacePhase.Unknown;
        if (sessionState < SessionStateRacing) return RacePhase.PreRace;
        if (sessionState == 5) return RacePhase.Checkered;
        if (sessionState >= SessionStateCoolDown) return RacePhase.CoolDown;
        var m = (SessionFlagMask)flags;
        if ((m & SessionFlagMask.Red) != 0) return RacePhase.Red;
        if ((m & (SessionFlagMask.Caution | SessionFlagMask.CautionWaving)) != 0) return RacePhase.Caution;
        if ((m & SessionFlagMask.Checkered) != 0) return RacePhase.Checkered;
        if ((m & SessionFlagMask.White) != 0) return RacePhase.White;
        return RacePhase.Green;
    }

    /// <summary>End rule of session <paramref name="sessionNum"/> from SessionInfo (SDK-02): laps, time, both, or unknown.</summary>
    public static RaceEndRule EndRuleOf(YamlSessionMeta meta, int sessionNum)
    {
        int laps = LapsLimit(meta, sessionNum);
        double secs = TimeLimit(meta, sessionNum);
        return laps > 0 && secs > 0 ? RaceEndRule.LapsOrTime : laps > 0 ? RaceEndRule.Laps : secs > 0 ? RaceEndRule.Time : RaceEndRule.Unknown;
    }

    private static int LapsLimit(YamlSessionMeta meta, int num) => meta.SessionLapsByNum.TryGetValue(num, out int l) ? l : 0;

    private static double TimeLimit(YamlSessionMeta meta, int num) => meta.SessionTimeSecByNum.TryGetValue(num, out double s) ? s : 0;

    /// <summary>Session kind from SessionInfo <c>SessionType</c>.</summary>
    public static SessionKind KindOf(string? sessionType)
    {
        if (string.IsNullOrWhiteSpace(sessionType)) return SessionKind.Unknown;
        if (sessionType.Contains("RACE", StringComparison.OrdinalIgnoreCase)) return SessionKind.Race;
        if (sessionType.Contains("QUALIF", StringComparison.OrdinalIgnoreCase)) return SessionKind.Qualify;
        if (sessionType.Contains("PRACTICE", StringComparison.OrdinalIgnoreCase)) return SessionKind.Practice;
        if (sessionType.Contains("WARM", StringComparison.OrdinalIgnoreCase)) return SessionKind.Warmup;
        return SessionKind.Other;
    }

    // ------------------------------------------------------------------ pits and refuel

    private void WritePits(RaceEventBuffer events, in RaceEventSource source)
    {
        PitScratchOverflow += PitScratch.OverflowCount;
        var items = PitScratch.Items;
        for (int k = 0; k < items.Length; k++)
        {
            var d = items[k];
            d.Source = source;
            if (d.Kind == RaceEventKind.PitExited)
            {
                var p = d.PayloadAs<PitTransitionPayload>();
                double r = ReferenceFor(items, k, d.Header.CarIdx, p.VisitNumber);
                if (!double.IsNaN(r))
                {
                    p = p with { ReferencePassSeconds = r };
                    d.Payload = RaceEventPayload.From(in p);
                }
            }
            else if (d.Kind == RaceEventKind.PitVisitCompleted)
            {
                var p = d.PayloadAs<PitVisitCompletedPayload>();
                if (double.IsFinite(p.ExitTime))
                {
                    double r = CleanPass(d.Header.CarIdx, p.EntryLap, p.EntryLapPct, p.ExitLap, p.ExitLapPct);
                    if (!double.IsNaN(r))
                    {
                        p = p with
                        {
                            ReferencePassSeconds = r,
                            LaneLossSeconds = double.IsFinite(p.LaneSeconds) ? p.LaneSeconds - r : double.NaN,
                        };
                        d.Payload = RaceEventPayload.From(in p);
                    }
                }
                if (p.Kind == VisitKind.TowOrReset && (uint)d.Header.CarIdx < MaxCars) _lapAcc[d.Header.CarIdx] |= LapFlags.Tow;
            }
            events.TryAdd(in d);
        }
    }

    /// <summary>R_sec for a PitExited: from the PitVisitCompleted the tracker writes right after it for the same visit.</summary>
    private double ReferenceFor(ReadOnlySpan<RaceEventDraft> items, int from, int carIdx, int visit)
    {
        for (int k = from + 1; k < items.Length; k++)
        {
            ref readonly var n = ref items[k];
            if (n.Kind != RaceEventKind.PitVisitCompleted || n.Header.CarIdx != carIdx) continue;
            var p = n.PayloadAs<PitVisitCompletedPayload>();
            if (p.VisitNumber != visit) return double.NaN;
            return CleanPass(carIdx, p.EntryLap, p.EntryLapPct, p.ExitLap, p.ExitLapPct);
        }
        return double.NaN;
    }

    /// <summary>
    /// 07 §4.3: R_sec = the car's clean pass over [p_in − 1, p_out − 1] one lap earlier, with p = CarIdxLap + lap fraction
    /// (the timing tracker's progress). A pit lane that is not shorter than a lap or not after its entry gives NaN.
    /// </summary>
    private double CleanPass(int carIdx, int entryLap, double entryPct, int exitLap, double exitPct)
    {
        if ((uint)carIdx >= MaxCars || !double.IsFinite(entryPct) || !double.IsFinite(exitPct)) return double.NaN;
        double pIn = entryLap + entryPct, pOut = exitLap + exitPct;
        if (!(pOut > pIn) || pOut - pIn >= 1) return double.NaN;
        return _timing.TryCleanPassSeconds(carIdx, pIn - 1, pOut - 1, out double s) ? s : double.NaN;
    }

    private void WriteRefuel(FuelTracker fuel, int playerIdx, RaceEventBuffer events, in RaceEventSource source)
    {
        while (fuel.TryTakeRefuelObservation(out var o))
        {
            if ((uint)playerIdx >= MaxCars) continue;
            // The fill belongs to the open visit, or to the last one if it started before that visit's exit
            int visit = 0;
            if (_pits.VisitOpen(playerIdx)) visit = _pits.VisitNumber(playerIdx);
            else if (_pits.VisitNumber(playerIdx) > 0 && o.StartSessionTime <= _pits.VisitExitTime(playerIdx)) visit = _pits.VisitNumber(playerIdx);
            Write(events, in source, RaceEventKind.RefuelObserved, o.EndSessionTime, o.SessionNum, playerIdx, ValueOrigin.Measured,
                visit > 0 ? EventQuality.None : EventQuality.Inferred,
                new RefuelObservedPayload
                {
                    StartTime = o.StartSessionTime, EndTime = o.EndSessionTime, Liters = o.Liters,
                    RateLps = o.HasRate ? o.RateLps : double.NaN, VisitNumber = visit,
                });
        }
    }

    // ------------------------------------------------------------------ laps

    private void TrackLaps(in ExtractionFrame f, bool frameGap)
    {
        double t = f.SessionTime;
        for (int i = 0; i < MaxCars; i++)
        {
            int surface = i < f.TrackSurface.Length ? f.TrackSurface[i] : SurfaceNotInWorld;
            float pct = i < f.LapDistPct.Length ? f.LapDistPct[i] : -1f;
            bool inWorld = surface != SurfaceNotInWorld && pct >= 0f;
            int tows = _pits.TowsOrResets(i);
            if (tows != _towsSeen[i]) { _towsSeen[i] = tows; _lapAcc[i] |= LapFlags.Tow; }
            if (frameGap) _lapAcc[i] |= LapFlags.AfterGap;

            if (_deferLap[i] > 0) RetryDeferred(i, t);

            if (!inWorld)
            {
                if (_everInWorld[i]) _lapAcc[i] |= LapFlags.OffWorld;
                continue; // CarIdxLapCompleted reads −1 out of the world: keep the last value
            }
            _everInWorld[i] = true;
            int c = i < f.LapCompleted.Length ? f.LapCompleted[i] : -1;
            if (!_lapSeen[i])
            {
                _lapSeen[i] = true;
                _prevCompleted[i] = c; // first sighting: baseline only
                continue;
            }
            int prev = _prevCompleted[i];
            if (c <= prev) continue;
            _prevCompleted[i] = c;
            if (prev < -1) continue;

            var quality = c - prev > 1 || (_lapAcc[i] & LapFlags.AfterGap) != 0 ? EventQuality.AfterGap : EventQuality.None;
            // The whole-lap progress point just passed (timing tracker progress = CarIdxLap + fraction)
            if (_timing.TryProgress(i, out double p, out _))
            {
                double point = Math.Round(p);
                if (_deferLap[i] > 0) FinishDeferred(i, t, interpolated: false);
                if (_timing.TryTimeAt(i, point, out double tau))
                {
                    Cross(i, c, tau, quality | EventQuality.Interpolated);
                }
                else
                {
                    _deferLap[i] = c;
                    _deferPoint[i] = point;
                    _deferSince[i] = t;
                    _deferQuality[i] = quality;
                }
            }
            else
            {
                Cross(i, c, t, quality);
            }
        }
    }

    private void RetryDeferred(int i, double t)
    {
        if (_timing.TryTimeAt(i, _deferPoint[i], out double tau))
        {
            int lap = _deferLap[i];
            _deferLap[i] = 0;
            Cross(i, lap, tau, _deferQuality[i] | EventQuality.Interpolated);
        }
        else if (t - _deferSince[i] >= CrossingRetrySeconds || t < _deferSince[i])
        {
            FinishDeferred(i, t, interpolated: false);
        }
    }

    /// <summary>Gives up waiting for the tracker: the crossing is timed by the frame where it was seen.</summary>
    private void FinishDeferred(int i, double t, bool interpolated)
    {
        int lap = _deferLap[i];
        _deferLap[i] = 0;
        Cross(i, lap, _deferSince[i], _deferQuality[i] | (interpolated ? EventQuality.Interpolated : EventQuality.None));
    }

    private void Cross(int i, int lap, double tau, EventQuality quality)
    {
        var flags = _lapAcc[i] & (LapFlags.Tow | LapFlags.OffWorld | LapFlags.AfterGap);
        if (lap == 1) flags |= LapFlags.FirstLap;
        _lapAcc[i] = LapFlags.None;
        // Two slots per car: the pending lap may be released by this very crossing
        int s0 = i * 2;
        _facts[s0 + 1] = _facts[s0];
        _facts[s0] = new LapFacts(lap, flags, quality);
        _laps.OnCrossing(i, lap, tau);
    }

    private LapFacts FactsOf(int carIdx, int lap)
    {
        int s0 = carIdx * 2;
        if (_facts[s0].Lap == lap) return _facts[s0];
        if (_facts[s0 + 1].Lap == lap) return _facts[s0 + 1];
        return new LapFacts(lap, LapFlags.None, EventQuality.None);
    }

    private void WriteHandOver(RaceEventBuffer events, in RaceEventSource source, int sessionNum)
    {
        for (int k = 0; k < _handOverCount; k++)
            WriteLap(events, in source, in _handOverLaps[k], sessionNum, 0, 0);
        _handOverCount = 0;
    }

    private void WriteReleased(RaceEventBuffer events, in RaceEventSource source, int sessionNum,
        ReadOnlySpan<int> position, ReadOnlySpan<int> classPosition, bool positionsKnown)
    {
        foreach (var r in _laps.Released)
        {
            int i = r.CarIdx;
            int pos = positionsKnown && (uint)i < (uint)position.Length ? Math.Max(0, position[i]) : 0;
            int cls = positionsKnown && (uint)i < (uint)classPosition.Length ? Math.Max(0, classPosition[i]) : 0;
            WriteLap(events, in source, in r, sessionNum, pos, cls);
        }
        _laps.ClearReleased();
    }

    private void WriteLap(RaceEventBuffer events, in RaceEventSource source, in PendingLapRelease r, int sessionNum, int position, int classPosition)
    {
        if (r.LapNumber <= 0) return; // the crossing that starts lap 1 completes nothing
        var facts = FactsOf(r.CarIdx, r.LapNumber);
        var origin = r.Source switch
        {
            LapTimeSource.SdkLastLap => ValueOrigin.Measured,
            LapTimeSource.CrossingDelta => ValueOrigin.Computed,
            _ => ValueOrigin.Observed,
        };
        Write(events, in source, RaceEventKind.LapCompleted, r.CrossingTime, sessionNum, r.CarIdx, origin, facts.Quality,
            new LapCompletedPayload
            {
                CrossingTime = r.CrossingTime,
                LapTime = r.Source == LapTimeSource.Unknown ? double.NaN : r.LapTime,
                LapNumber = r.LapNumber,
                Position = position,
                ClassPosition = classPosition,
                Source = r.Source,
                Flags = facts.Flags,
            });
    }

    // ------------------------------------------------------------------ identity queue

    private void WriteIdentityQueue(RaceEventBuffer events, in RaceEventSource source, double t, int sessionNum)
    {
        foreach (var n in _identityQueue)
        {
            switch (n.Kind)
            {
                case RaceEventKind.EntryRegistered:
                {
                    var e = n.Entry!;
                    var reg = new EntryRegisteredPayload
                    {
                        TeamId = e.TeamId, UserId = e.Driver?.UserId ?? 0, ClassId = e.ClassId, CarId = e.CarId,
                        SessionInfoVersion = n.Version, KeyKind = e.Key.Kind, IsAi = e.IsAi, IsPaceCar = e.IsPaceCar,
                        IsSpectator = e.IsSpectator,
                    };
                    Write(events, in source, RaceEventKind.EntryRegistered, t, sessionNum, n.CarIdx, ValueOrigin.Measured, EventQuality.None, in reg, e);
                    break;
                }
                case RaceEventKind.EntryIdentityChanged:
                    Write(events, in source, RaceEventKind.EntryIdentityChanged, t, sessionNum, n.CarIdx, ValueOrigin.Observed, EventQuality.None,
                        new EntryIdentityChangedPayload { SessionInfoVersion = n.Version }, n.Entry);
                    break;
                case RaceEventKind.DriverChanged:
                {
                    // SessionInfo shows the new driver: bound to the visit the car is in (the swap happens in the box, LV-06)
                    int visit = _pits.VisitOpen(n.CarIdx) ? _pits.VisitNumber(n.CarIdx) : -1;
                    Write(events, in source, RaceEventKind.DriverChanged, t, sessionNum, n.CarIdx, ValueOrigin.Observed,
                        visit > 0 ? EventQuality.None : EventQuality.Inferred,
                        new DriverChangedPayload
                        {
                            NewUserId = n.UserId, VisitNumber = visit > 0 ? visit : -1, SessionInfoVersion = n.Version,
                            Method = DriverChangeMethod.SessionInfo,
                        }, n.Driver);
                    break;
                }
            }
        }
    }

    // ------------------------------------------------------------------ results

    private void WriteResults(YamlSessionMeta meta, int version, double t, int sessionNum, RaceEventBuffer events, in RaceEventSource source)
    {
        if (!_resultsPending) return;
        if (!double.IsNaN(_lastResultsTime) && t >= _lastResultsTime && t - _lastResultsTime < ResultsMinIntervalSeconds) return;
        _resultsPending = false;
        if (!meta.SessionResultsByNum.TryGetValue(sessionNum, out var results) || results.Count == 0) return;

        var rows = new ResultsRow[results.Count];
        int n = 0;
        foreach (var r in results.Values)
        {
            rows[n++] = new ResultsRow
            {
                CarIdx = r.CarIdx,
                Position = r.Position > 0 ? r.Position : 0,
                ClassPosition = r.ClassPosition >= 0 ? r.ClassPosition + 1 : 0, // YAML is 0-based
                LapsComplete = r.LapsComplete,
                LastLapTime = r.LastTime > 0 ? r.LastTime : double.NaN,
                FastestLapTime = r.FastestTime > 0 ? r.FastestTime : double.NaN,
                ReasonOutId = r.ReasonOutId ?? -1,
            };
        }
        Array.Sort(rows, static (a, b) => a.CarIdx.CompareTo(b.CarIdx));
        var snapshot = new ResultsSnapshot(version, ImmutableArray.Create(rows));
        Write(events, in source, RaceEventKind.ResultsSnapshotObserved, t, sessionNum, -1, ValueOrigin.Measured, EventQuality.None,
            new ResultsSnapshotPayload { SessionInfoVersion = version, RowCount = rows.Length }, snapshot);
        _lastResultsTime = t;
    }

    // ------------------------------------------------------------------ helpers

    /// <summary>Adds a draft to the frame buffer; false when the full buffer dropped it (counted in its overflow).</summary>
    private static bool Write<T>(RaceEventBuffer events, in RaceEventSource source, RaceEventKind kind, double t, int sessionNum,
        int carIdx, ValueOrigin origin, EventQuality quality, in T payload, object? attachment = null) where T : unmanaged
    {
        var d = RaceEventDraft.Create(kind, t, sessionNum, -1, carIdx, origin, quality, in payload, attachment, source);
        return events.TryAdd(in d);
    }

    private static List<YamlDriverMeta> SortedRows(YamlSessionMeta meta)
    {
        var rows = new List<YamlDriverMeta>(meta.DriversByIdx.Count);
        foreach (var d in meta.DriversByIdx.Values)
            if ((uint)d.CarIdx < MaxCars) rows.Add(d);
        rows.Sort(static (a, b) => a.CarIdx.CompareTo(b.CarIdx));
        return rows;
    }

    /// <summary>
    /// Roster hash of the offline race key (05 §3.1): FNV-1a 64 over the slots, numbers, user and team ids and names of
    /// the participants (pace car and spectators excluded), in CarIdx order. Stable across processes.
    /// </summary>
    public static ulong RosterHash(IReadOnlyList<YamlDriverMeta> rows)
    {
        ulong h = 14695981039346656037UL;
        foreach (var d in rows)
        {
            if (d.CarIsPaceCar == 1 || d.IsSpectator == 1) continue;
            h = Mix(h, d.CarIdx.ToString(CultureInfo.InvariantCulture));
            h = Mix(h, d.UserId.ToString(CultureInfo.InvariantCulture));
            h = Mix(h, d.TeamId.ToString(CultureInfo.InvariantCulture));
            h = Mix(h, d.CarNumber ?? "");
            h = Mix(h, d.UserName ?? "");
        }
        return h;

        static ulong Mix(ulong h, string s)
        {
            foreach (char ch in s)
            {
                h ^= ch;
                h *= 1099511628211UL;
            }
            h ^= 0x1F; // field separator
            h *= 1099511628211UL;
            return h;
        }
    }

    /// <summary>Entry key by the three levels of <c>SnapshotBuilder.IdentityOf</c> (05 §3.1). Slot keys carry FirstSeq 0: the history thread stamps it.</summary>
    public static EntryKey EntryKeyOf(YamlDriverMeta d, bool teamRacing)
    {
        if (teamRacing && d.TeamId > 0) return EntryKey.Team(d.TeamId);
        if (d.UserId > 0 && !d.IsAi) return EntryKey.User(d.UserId);
        return EntryKey.Slot(d.CarIdx, d.CarNumber ?? "", 0);
    }

    private static DriverIdentity Driver(YamlDriverMeta d, EntryKey entry)
    {
        string name = SnapshotBuilder.DisplayName(d);
        var key = d.UserId > 0 && !d.IsAi ? DriverKey.User(d.UserId) : DriverKey.EntryName(entry, name);
        return new DriverIdentity(key, Math.Max(0, d.UserId), name, d.AbbrevName ?? "");
    }

    private static EntryIdentity Identity(YamlDriverMeta d, bool teamRacing, int version)
    {
        var key = EntryKeyOf(d, teamRacing);
        bool team = teamRacing && d.TeamId > 0;
        return new EntryIdentity
        {
            Key = key,
            CarIdx = d.CarIdx,
            CarNumber = d.CarNumber ?? "",
            CarNumberRaw = int.TryParse(d.CarNumber, NumberStyles.Integer, CultureInfo.InvariantCulture, out int raw) ? raw : 0,
            ClassId = d.CarClassId,
            ClassName = d.CarClassShortName ?? "",
            ClassColorRgb = ParseRgb(d.CarClassColorHex),
            CarPath = d.CarPath ?? "",
            CarName = d.CarScreenName ?? "",
            TeamId = team ? d.TeamId : 0,
            TeamName = team && !string.IsNullOrWhiteSpace(d.TeamName) ? d.TeamName : SnapshotBuilder.DisplayName(d),
            Driver = Driver(d, key),
            IsAi = d.IsAi,
            IsPaceCar = d.CarIsPaceCar == 1,
            IsSpectator = d.IsSpectator == 1,
            SessionInfoVersion = version,
        };
    }

    private static uint ParseRgb(string? hex)
    {
        if (string.IsNullOrEmpty(hex)) return 0;
        var s = hex.AsSpan().Trim();
        if (s.StartsWith("#")) s = s[1..];
        else if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) s = s[2..];
        return uint.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint v) ? v & 0xFFFFFF : 0;
    }

    private readonly record struct LapFacts(int Lap, LapFlags Flags, EventQuality Quality);

    private readonly record struct IdentityNote(RaceEventKind Kind, int CarIdx, EntryIdentity? Entry, DriverIdentity? Driver, int UserId, int Version);
}
