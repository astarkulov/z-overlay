using System.Collections.Immutable;
using ApexHUD.Core.RaceControl.Composition;
using ApexHUD.Core.RaceControl.Contracts;

namespace ApexHUD.Core.RaceControl.Strategy;

/// <summary>Alert settings (04 §7.4, §10). Thresholds here are display heuristics, not measurements.</summary>
public sealed record AlertSettings
{
    public static AlertSettings Default { get; } = new();

    /// <summary>"Тихий режим" (04 §7.4): Info alerts are consumed (and deduplicated) but not shown.</summary>
    public bool Quiet { get; init; }
    /// <summary>Alerts kept in the snapshot, newest last.</summary>
    public int MaxRecent { get; init; } = 50;
    /// <summary>Dedup keys remembered; the oldest are forgotten first.</summary>
    public int MaxKeys { get; init; } = 4096;
    /// <summary>
    /// A net-position change is announced at most once per this many seconds of session time, so a position that
    /// flips back and forth between two values is not repeated every second (heuristic). A change inside the interval
    /// is not dropped: it is compared with the last announced position and announced when the interval has passed,
    /// if it still holds.
    /// </summary>
    public double NetChangeMinIntervalSeconds { get; init; } = 10.0;
    /// <summary>The own pit window "closes" when the fuel lasts at most this many laps: pit this lap (heuristic).</summary>
    public double WindowClosingLaps { get; init; } = 1.0;
}

/// <summary>Everything one alert pass looks at. All of it is immutable or owned by the strategy thread.</summary>
public sealed record AlertContext
{
    public required RaceHistoryState History { get; init; }
    public LiveRaceSample? Live { get; init; }
    /// <summary>Entries of the snapshot being built (index = EntryId).</summary>
    public ImmutableArray<EntryStrategy?> Entries { get; init; } = ImmutableArray<EntryStrategy?>.Empty;
    /// <summary>Own entry of the previous snapshot, for the net-position change.</summary>
    public EntryStrategy? PreviousOwn { get; init; }
    /// <summary>07 §4.4 verdict of a visit (entry, visit number), or null when the stop was not evaluated (PIT-03).</summary>
    public Func<int, int, StationaryVerdict?>? Verdict { get; init; }
    /// <summary>Event behind the net-position change (the largest contribution of 07 §10), 0 when none.</summary>
    public long NetChangeRelatedSeq { get; init; }
    /// <summary>
    /// The next planned stop of the own car (07 §5.1, DL-044): K_next and its mark from the stop model,
    /// <see cref="PlannedStop.None"/> when there is no reliable plan (<see cref="StrategyComputation.OwnPlannedStop"/>).
    /// </summary>
    public PlannedStop OwnPlannedStop { get; init; } = PlannedStop.None;
    /// <summary>Progress_own (07 §2.1) the plan was made from; NaN unknown.</summary>
    public double OwnProgress { get; init; } = double.NaN;
    /// <summary>The own car is on pit road: the stop being made is the planned one, its fuel is changing (no alert).</summary>
    public bool OwnOnPitRoad { get; init; }
    /// <summary>The reserve m of 07 §5.1, laps: the existing fuel margin setting (<see cref="StrategySettings.FuelMarginLaps"/>).</summary>
    public double FuelMarginLaps { get; init; } = StrategySettings.Default.FuelMarginLaps;
}

/// <summary>
/// The next planned stop of the own car for the fuel-save alert (07 §5.1, DL-044), from the existing stop model (П11 и)
/// over the own representative stints:
/// <list type="bullet">
/// <item><see cref="Lap"/> — K_next, the first of <see cref="StopsEstimate.PlannedStopLaps"/>: the crossing the stop is
/// shown at («пит на круге K»);</item>
/// <item><see cref="Mark"/> — where the centre stint ends on the scale of P (07 §13, «Временная шкала стинта»):
/// p_exit + Ŝ_mid' = P + f_mid, f_mid = Ŝ_mid' − min(a_hi, Ŝ_mid') — K_next before it is rounded up to a crossing.</item>
/// </list>
/// D is measured to <see cref="Mark"/>: fractions of a lap are not rounded (07 §13 П9). Stint lengths are counted in
/// crossings and the exit is a fraction past the line, so the crossing K_next = ceil(Mark) lies up to one lap past
/// the stop: D = K_next − P would add up to a lap of fuel the car does not have to carry (MATH-02-f1 review).
/// </summary>
public readonly record struct PlannedStop(int Lap, double Mark)
{
    public static PlannedStop None { get; } = new(-1, double.NaN);
    public bool IsKnown => Lap > 0 && double.IsFinite(Mark);

    /// <summary>
    /// The planned stop of <paramref name="plan"/> at progress <paramref name="progress"/>; <see cref="None"/> unless the
    /// plan is built from the car's own representative stints (a plan from other cars, П5, is not ours) and has a stop.
    /// </summary>
    public static PlannedStop Of(StopsEstimate plan, double progress)
    {
        if (plan.Basis != StopsBasis.OwnStints || plan.PlannedStopLaps.Count == 0 || !double.IsFinite(progress)) return None;
        var cap = plan.StintCapacity;
        if (!cap.IsKnown || !(cap.Mid > 0) || !double.IsFinite(plan.AgeHi)) return None;
        double ageMid = Math.Min(plan.AgeHi, cap.Mid);   // П7: the age of the centre, as in n_mid and k_j
        return new PlannedStop(plan.PlannedStopLaps[0], progress + Math.Max(0, cap.Mid - ageMid));
    }
}

/// <summary>What the fuel saving of 07 §5.1 (DL-044) is measured to.</summary>
public enum FuelSaveTarget : byte
{
    /// <summary>No reliable target distance D: no alert.</summary>
    None = 0,
    /// <summary>n_own ≥ 1: to the next planned stop (lap <see cref="FuelSaveEstimate.StopLap"/>).</summary>
    PlannedStop = 1,
    /// <summary>n_own = 0 (last stint): to the finish, D = L_rem.</summary>
    Finish = 2,
}

/// <summary>
/// The needed fuel saving of 07 §5.1 (DL-044): s = b − F_now / (D + m), l/lap. An estimate of what is <b>needed</b>,
/// never a promise that it can be achieved. <see cref="IsAlert"/> when s &gt; 0 with a reliable D.
/// </summary>
public readonly record struct FuelSaveEstimate(FuelSaveTarget Target, double SavePerLap, double Distance, int StopLap)
{
    public static FuelSaveEstimate None { get; } = new(FuelSaveTarget.None, double.NaN, double.NaN, -1);
    public bool IsAlert => Target != FuelSaveTarget.None && SavePerLap > 0;
}

/// <summary>
/// Strategy alerts of 04 §7.4: a short line with the reason (kind + numbers, the UI chooses the text) and a link to
/// the event (<see cref="StrategyAlert.RelatedSeq"/>). Repeats are suppressed: each alert has a deterministic
/// <see cref="StrategyAlert.DedupKey"/> (kind, entry, visit, event or episode) and is raised once. Conditions
/// (stale data, recording in memory only, fuel saving …) raise once per episode: again only after the condition
/// cleared and came back. Not thread-safe: owned by the strategy thread (05 §2). No IO.
/// </summary>
public sealed class AlertTracker
{
    private readonly HashSet<ulong> _seen = new();
    private readonly Queue<ulong> _seenOrder = new();
    private readonly List<StrategyAlert> _recent = new();
    private readonly Dictionary<AlertKind, (bool Active, long Episode)> _conditions = new();
    private long _lastSeq;
    private double _lastNetChangeTime = double.NegativeInfinity;
    private int _netEntry = -1;
    private double _announcedNet = double.NaN;
    private long _netAnnouncements;

    public AlertTracker(AlertSettings? settings = null) => Settings = settings ?? AlertSettings.Default;

    public AlertSettings Settings { get; set; }

    /// <summary>History events up to this Seq were already looked at.</summary>
    public long LastSeq => _lastSeq;

    /// <summary>Alerts raised so far that are shown (quiet mode hides Info), newest last, at most <see cref="AlertSettings.MaxRecent"/>.</summary>
    public ImmutableArray<StrategyAlert> Recent => _recent.ToImmutableArray();

    /// <summary>Forget everything (new timeline).</summary>
    public void Reset()
    {
        _seen.Clear();
        _seenOrder.Clear();
        _recent.Clear();
        _conditions.Clear();
        _lastSeq = 0;
        _lastNetChangeTime = double.NegativeInfinity;
        _netEntry = -1;
        _announcedNet = double.NaN;
        _netAnnouncements = 0;
    }

    /// <summary>
    /// One pass over new history events and the current state; returns the alerts to show. A history that went
    /// backwards (rewind, new timeline) restarts the event scan without repeating alerts already raised.
    /// </summary>
    public ImmutableArray<StrategyAlert> Evaluate(AlertContext ctx, CancellationToken cancellation = default)
    {
        var h = ctx.History;
        if (h.LastSeq < _lastSeq) _lastSeq = 0;
        long from = _lastSeq;

        var rivals = Alerts.StrategicRivals(h, ctx.Entries);
        foreach (var a in Alerts.RivalPitEntries(h, from, rivals)) Raise(a);
        cancellation.ThrowIfCancellationRequested();
        foreach (var a in Alerts.StationaryAnomalies(h, from, ctx.Verdict, Alerts.RivalsOfOwnClass(h))) Raise(a);
        foreach (var a in Alerts.HistoryGaps(h, from)) Raise(a);

        // Conditions, once per episode.
        var live = ctx.Live;
        double now = live?.SessionTime ?? h.LastSessionTime;
        Condition(AlertKind.DataStale, live is { Freshness: Freshness.Stale }, AlertSeverity.Warning, now);
        Condition(AlertKind.DataLost, live is { Freshness: Freshness.Lost }, AlertSeverity.Critical, now);
        Condition(AlertKind.HistoryStopped, h.Runtime.Stopped, AlertSeverity.Critical, now);
        Condition(AlertKind.RecordingMemoryOnly, h.Runtime.Recording == RecordingState.MemoryOnly, AlertSeverity.Warning, now,
            value: (double)h.Runtime.MemoryOnlyReason);

        if (live is not null)
        {
            var fuel = live.OwnFuel;
            var w = Alerts.OwnWindow(fuel, Settings.WindowClosingLaps);
            Condition(AlertKind.OwnPitWindowOpens, w == OwnWindowState.Open || w == OwnWindowState.Closing, AlertSeverity.Info, now,
                h.OwnEntryId ?? -1, fuel.RaceLapsRemaining);
            Condition(AlertKind.OwnPitWindowCloses, w == OwnWindowState.Closing, AlertSeverity.Warning, now,
                h.OwnEntryId ?? -1, fuel.LapsOnFuel);
            // 07 §5.1, DL-044: to the next planned stop, on the last stint to the finish; no reliable D → no alert.
            bool onPitRoad = ctx.OwnOnPitRoad || live.CarAt(live.PlayerCarIdx).OnPitRoad;
            var save = Alerts.FuelSave(fuel, ctx.OwnProgress, ctx.OwnPlannedStop, ctx.FuelMarginLaps, onPitRoad);
            Condition(AlertKind.FuelSaveNeeded, save.IsAlert, AlertSeverity.Warning, now, h.OwnEntryId ?? -1, save.SavePerLap,
                save.Target == FuelSaveTarget.PlannedStop ? save.StopLap : double.NaN);
        }

        NetChange(ctx, h.OwnEntryId ?? -1, now);

        _lastSeq = h.LastSeq;
        return Recent;
    }

    /// <summary>
    /// "Чистая позиция изменилась" (04 §7.4) against the last announced position, not the previous snapshot: a flip
    /// back to the announced value is not a change, and a real change that arrives inside
    /// <see cref="AlertSettings.NetChangeMinIntervalSeconds"/> is deferred and announced on the first pass after the
    /// interval if it still holds — never dropped. The baseline is the previous snapshot (else the first known value,
    /// without an alert); an unknown position is not a change and keeps the baseline.
    /// </summary>
    private void NetChange(AlertContext ctx, int own, double now)
    {
        if (own != _netEntry)
        {
            _netEntry = own;
            _announcedNet = double.NaN;
        }
        var after = own >= 0 ? EntryAt(ctx.Entries, own) : null;
        if (double.IsNaN(_announcedNet))
        {
            if (ctx.PreviousOwn is { NetPosition.IsKnown: true } before && before.EntryId == own)
                _announcedNet = before.NetPosition.Mid;
            else
            {
                if (after is { NetPosition.IsKnown: true }) _announcedNet = after.NetPosition.Mid;
                return;
            }
        }
        if (after is not { NetPosition.IsKnown: true }) return;
        double current = after.NetPosition.Mid;
        if (current == _announcedNet) return;
        if (now < _lastNetChangeTime) _lastNetChangeTime = double.NegativeInfinity;   // the session time went back
        if (now - _lastNetChangeTime < Settings.NetChangeMinIntervalSeconds) return;  // deferred to a later pass
        Raise(Alerts.NetPositionChange(own, _announcedNet, current, now, ctx.NetChangeRelatedSeq, ++_netAnnouncements));
        _announcedNet = current;
        _lastNetChangeTime = now;
    }

    private static EntryStrategy? EntryAt(ImmutableArray<EntryStrategy?> entries, int id) =>
        id >= 0 && id < entries.Length ? entries[id] : null;

    private void Condition(AlertKind kind, bool active, AlertSeverity severity, double time, int entryId = -1, double value = double.NaN,
        double reference = double.NaN)
    {
        _conditions.TryGetValue(kind, out var c);
        if (active && !c.Active)
        {
            long episode = c.Episode + 1;
            _conditions[kind] = (true, episode);
            Raise(new StrategyAlert
            {
                Kind = kind, Severity = severity, EntryId = entryId, SessionTime = time, Value = value, Reference = reference,
                DedupKey = Alerts.Key(kind, entryId, episode, 0),
            });
        }
        else if (!active && c.Active) _conditions[kind] = (false, c.Episode);
    }

    /// <summary>Raises <paramref name="alert"/> unless its key was seen. Returns true when it is new.</summary>
    public bool Raise(StrategyAlert alert)
    {
        if (!_seen.Add(alert.DedupKey)) return false;
        _seenOrder.Enqueue(alert.DedupKey);
        while (_seenOrder.Count > Math.Max(1, Settings.MaxKeys)) _seen.Remove(_seenOrder.Dequeue());
        if (Settings.Quiet && alert.Severity == AlertSeverity.Info) return true;
        _recent.Add(alert);
        int max = Math.Max(1, Settings.MaxRecent);
        if (_recent.Count > max) _recent.RemoveRange(0, _recent.Count - max);
        return true;
    }
}

/// <summary>State of the own pit window from the FuelTracker values (07 §5.1, 04 §7.4).</summary>
public enum OwnWindowState : byte
{
    /// <summary>Fuel data not usable, or no stop left.</summary>
    Unknown = 0,
    /// <summary>A stop now would need an extra stop later.</summary>
    NotYet = 1,
    Open = 2,
    /// <summary>Open and the fuel lasts at most <see cref="AlertSettings.WindowClosingLaps"/>: pit this lap.</summary>
    Closing = 3,
}

/// <summary>Detection rules of the 04 §7.4 alerts. Pure functions over immutable inputs.</summary>
public static class Alerts
{
    /// <summary>
    /// Strategic rivals (04 §7.4): the watchlist plus the cars of the own class within
    /// <see cref="ObservationQueue.RivalNetPositionWindow"/> net positions of ours (the same rule as the observation
    /// queue, INT-02). Without an own entry — the watchlist only.
    /// </summary>
    public static IReadOnlySet<int> StrategicRivals(RaceHistoryState h, ImmutableArray<EntryStrategy?> entries)
    {
        var set = new HashSet<int>(h.Watchlist);
        if (h.OwnEntryId is not int own || h.EntryAt(own) is not { } ownEntry) return set;
        set.Remove(own);
        var ownStrategy = own < entries.Length ? entries[own] : null;
        if (ownStrategy is null || !ownStrategy.NetPosition.IsKnown) return set;
        double ownNet = ownStrategy.NetPosition.Mid;
        foreach (var e in h.Entries)
        {
            if (e.EntryId == own || e.Identity.ClassId != ownEntry.Identity.ClassId) continue;
            var s = e.EntryId < entries.Length ? entries[e.EntryId] : null;
            if (s is { NetPosition.IsKnown: true } && Math.Abs(s.NetPosition.Mid - ownNet) <= ObservationQueue.RivalNetPositionWindow)
                set.Add(e.EntryId);
        }
        return set;
    }

    /// <summary>Entries of the own class other than ours (all entries when the own entry is unknown): whose stops are compared.</summary>
    public static IReadOnlySet<int>? RivalsOfOwnClass(RaceHistoryState h)
    {
        if (h.OwnEntryId is not int own || h.EntryAt(own) is not { } ownEntry) return null;
        var set = new HashSet<int>(h.Watchlist);
        foreach (var e in h.Entries)
            if (e.EntryId != own && e.Identity.ClassId == ownEntry.Identity.ClassId) set.Add(e.EntryId);
        set.Remove(own);
        return set;
    }

    /// <summary>Rival from the watchlist or a strategic rival entered the pit lane: one alert per visit, linked to <c>PitEntered</c>.</summary>
    public static IEnumerable<StrategyAlert> RivalPitEntries(RaceHistoryState h, long afterSeq, IReadOnlySet<int> rivals)
    {
        foreach (var e in NewEvents(h, afterSeq))
        {
            if (e.Kind != RaceEventKind.PitEntered || !rivals.Contains(e.EntryId)) continue;
            yield return new StrategyAlert
            {
                Kind = AlertKind.RivalPitEntry, Severity = AlertSeverity.Info, EntryId = e.EntryId, SessionTime = e.SessionTime,
                RelatedSeq = e.Seq, Value = e.VisitNumber, DedupKey = Key(AlertKind.RivalPitEntry, e.EntryId, e.VisitNumber, 0),
            };
        }
    }

    /// <summary>
    /// A rival's stop much longer or shorter than usual (07 §4.4 threshold, PIT-03 verdict): Value = S, Reference = the
    /// median compared with; the UI says "возможно шины или пилот — проверьте", never asserts. Linked to
    /// <c>PitVisitCompleted</c>. <paramref name="entries"/> null — all entries.
    /// </summary>
    public static IEnumerable<StrategyAlert> StationaryAnomalies(RaceHistoryState h, long afterSeq,
        Func<int, int, StationaryVerdict?>? verdict, IReadOnlySet<int>? entries)
    {
        if (verdict is null) yield break;
        foreach (var e in NewEvents(h, afterSeq))
        {
            if (e.Kind != RaceEventKind.PitVisitCompleted || e.EntryId < 0) continue;
            if (entries is not null && !entries.Contains(e.EntryId)) continue;
            if (verdict(e.EntryId, e.VisitNumber) is not { IsAnomaly: true } v) continue;
            var kind = v.AlertKind;
            if (kind == AlertKind.Unknown) continue;
            yield return new StrategyAlert
            {
                Kind = kind, Severity = AlertSeverity.Warning, EntryId = e.EntryId, SessionTime = e.SessionTime,
                RelatedSeq = e.Seq, Value = v.Stationary, Reference = v.Reference,
                DedupKey = Key(kind, e.EntryId, e.VisitNumber, 0),
            };
        }
    }

    /// <summary>A new history gap (05 §7.4): HistoryGap, or ChannelOverflow for a channel overflow. Value = gap length, s.</summary>
    public static IEnumerable<StrategyAlert> HistoryGaps(RaceHistoryState h, long afterSeq)
    {
        foreach (var g in h.Gaps)
        {
            if (g.Seq <= afterSeq) continue;
            var kind = g.Reason == GapReason.ChannelOverflow ? AlertKind.ChannelOverflow : AlertKind.HistoryGap;
            yield return new StrategyAlert
            {
                Kind = kind, Severity = AlertSeverity.Warning, SessionTime = g.From, RelatedSeq = g.Seq,
                Value = double.IsFinite(g.To) && double.IsFinite(g.From) ? g.To - g.From : double.NaN,
                Reference = (double)g.Reason,
                DedupKey = Key(kind, -1, g.Seq, 0),
            };
        }
    }

    /// <summary>
    /// The own pit window from the FuelTracker values only (07 §5.1: REUSE, no second fuel formula): with n stops left
    /// and a full tank lasting C = tank / burn laps, a stop now still reaches the finish with n − 1 more stops when
    /// n·C ≥ laps left — the window is open; it is closing when the fuel lasts at most <paramref name="closingLaps"/>.
    /// Unusable fuel data or no stop left → <see cref="OwnWindowState.Unknown"/>.
    /// </summary>
    public static OwnWindowState OwnWindow(in OwnFuelSample fuel, double closingLaps)
    {
        if (!StopsModel.IsUsable(fuel) || fuel.PitStopsRemaining <= 0) return OwnWindowState.Unknown;
        double tankLaps = fuel.TankLiters / fuel.BurnPerLap;
        if (!(tankLaps > 0)) return OwnWindowState.Unknown;
        if (fuel.PitStopsRemaining * tankLaps < fuel.RaceLapsRemaining) return OwnWindowState.NotYet;
        return double.IsFinite(fuel.LapsOnFuel) && fuel.LapsOnFuel <= closingLaps ? OwnWindowState.Closing : OwnWindowState.Open;
    }

    /// <summary>
    /// "Нужно экономить топливо" (07 §5.1, DL-044) from existing values only — b, F_now, n_own, L_rem of
    /// <c>FuelTracker</c> (<see cref="OwnFuelSample"/>), the reserve m of the fuel settings and K_next from the stop model
    /// (<see cref="StopsEstimate.PlannedStopLaps"/>): no second burn or reserve model.
    /// <code>
    /// D = K_next − Progress_own   if n_own ≥ 1   (K_next not rounded up to its crossing: PlannedStop.Mark, П9)
    /// D = L_rem                   if n_own = 0
    /// s = b − F_now / (D + m)
    /// </code>
    /// No reliable D → <see cref="FuelSaveEstimate.None"/> (no alert): fuel data not usable (<see cref="StopsModel.IsUsable"/>,
    /// which also needs a known race end), no F_now or m, no planned stop while n_own ≥ 1, D ≤ 0 or not a number, or the
    /// car on pit road (the stop being made is the planned one: D = 0, and its fuel is changing).
    /// </summary>
    public static FuelSaveEstimate FuelSave(in OwnFuelSample fuel, double progress, PlannedStop plannedStop, double marginLaps, bool onPitRoad)
    {
        if (onPitRoad || !StopsModel.IsUsable(fuel)) return FuelSaveEstimate.None;
        double f = fuel.FuelLevelLiters;
        if (!double.IsFinite(f) || f < 0 || !double.IsFinite(marginLaps) || marginLaps < 0) return FuelSaveEstimate.None;
        FuelSaveTarget target;
        double d;
        int lap = -1;
        if (fuel.PitStopsRemaining >= 1)
        {
            if (!plannedStop.IsKnown || !double.IsFinite(progress)) return FuelSaveEstimate.None;
            target = FuelSaveTarget.PlannedStop;
            lap = plannedStop.Lap;
            d = plannedStop.Mark - progress;
        }
        else
        {
            target = FuelSaveTarget.Finish;
            d = fuel.RaceLapsRemaining;
        }
        if (!double.IsFinite(d) || d <= 0) return FuelSaveEstimate.None;
        return new FuelSaveEstimate(target, fuel.BurnPerLap - f / (d + marginLaps), d, lap);
    }

    /// <summary>
    /// Text of the fuel-save alert (07 §5.1, DL-044): the <b>needed</b> saving as an estimate, never as achievable:
    /// «нужно ≈ 0.43 л/круг до планового пита на круге 100 (оценка)» (Reference = K_next) or «… до финиша (оценка)».
    /// </summary>
    public static string FuelSaveText(in StrategyAlert alert)
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        string s = double.IsFinite(alert.Value) ? alert.Value.ToString("0.00", inv) : "?";
        string to = double.IsFinite(alert.Reference) && alert.Reference > 0
            ? "до планового пита на круге " + ((long)Math.Round(alert.Reference)).ToString(inv)
            : "до финиша";
        return $"нужно ≈ {s} л/круг {to} (оценка)";
    }

    /// <summary>
    /// The own net position changed by the centre (07 §7): Value = new, Reference = old, linked to the event behind the
    /// largest contribution of 07 §10. Unknown before or after → no alert (unknown is not a change).
    /// </summary>
    public static StrategyAlert? NetPositionChange(RaceHistoryState h, EntryStrategy? before, EntryStrategy? after, double time, long relatedSeq)
    {
        if (before is null || after is null || before.EntryId != after.EntryId) return null;
        if (!before.NetPosition.IsKnown || !after.NetPosition.IsKnown) return null;
        if (before.NetPosition.Mid == after.NetPosition.Mid) return null;
        return NetPositionChange(after.EntryId, before.NetPosition.Mid, after.NetPosition.Mid, time, relatedSeq, h.LastSeq);
    }

    /// <summary>
    /// The alert "чистая позиция изменилась": Value = <paramref name="after"/>, Reference = <paramref name="before"/>
    /// (centres of the net position). <paramref name="occurrence"/> makes the dedup key of each announcement distinct.
    /// </summary>
    public static StrategyAlert NetPositionChange(int entryId, double before, double after, double time, long relatedSeq, long occurrence) => new()
    {
        Kind = AlertKind.NetPositionChanged, Severity = AlertSeverity.Info, EntryId = entryId, SessionTime = time,
        RelatedSeq = relatedSeq, Value = after, Reference = before,
        DedupKey = Key(AlertKind.NetPositionChanged, entryId, occurrence, (long)after),
    };

    /// <summary>Event-log entries with Seq &gt; <paramref name="afterSeq"/>, oldest first.</summary>
    public static IEnumerable<EventLogEntry> NewEvents(RaceHistoryState h, long afterSeq)
    {
        var log = h.EventLog;
        int i = log.Count;
        while (i > 0 && log[i - 1].Seq > afterSeq) i--;
        for (; i < log.Count; i++) yield return log[i];
    }

    /// <summary>Deterministic dedup key: FNV-1a over the kind and three numbers.</summary>
    public static ulong Key(AlertKind kind, long a, long b, long c)
    {
        ulong hash = 14695981039346656037UL;
        Mix(ref hash, (ulong)kind);
        Mix(ref hash, (ulong)a);
        Mix(ref hash, (ulong)b);
        Mix(ref hash, (ulong)c);
        return hash;
    }

    private static void Mix(ref ulong hash, ulong value)
    {
        for (int i = 0; i < 8; i++)
        {
            hash ^= (byte)(value >> (8 * i));
            hash *= 1099511628211UL;
        }
    }
}
