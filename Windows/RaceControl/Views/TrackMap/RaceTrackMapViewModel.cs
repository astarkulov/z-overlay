using System.Collections.Immutable;
using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.Telemetry.TrackMap;
using ApexHUD.Windows.RaceControl.Controls.Charts;

namespace ApexHUD.Windows.RaceControl.Views.TrackMap;

/// <summary>Highlight of a car on the map (10 §3 S-09): we are Gold, the selected team SeriesA, ★ highlighted.</summary>
public enum MapCarRole : byte
{
    Other = 0,
    Watched = 1,
    Selected = 2,
    Own = 3,
}

/// <summary>A car on the map: where it is (lap fraction) and how it is highlighted.</summary>
public readonly record struct MapCar(int CarIdx, int EntryId, string CarNumber, double LapFraction, MapCarRole Role, bool OnPitRoad);

/// <summary>What the map shows instead of an outline.</summary>
public enum MapState : byte
{
    /// <summary>No race (no session in history yet).</summary>
    NoRace = 0,
    /// <summary>A load is in progress.</summary>
    Loading = 1,
    /// <summary>The outline is loaded.</summary>
    Ready = 2,
    /// <summary>No stored map for this track configuration.</summary>
    NotFound = 3,
    /// <summary>The stored file is invalid or could not be read.</summary>
    Unavailable = 4,
}

/// <summary>
/// State of S-09 Track Map (10 §3, 01 §3.2 ADAPTER). The outline comes from <see cref="TrackMapStore"/> (read only, once
/// per track configuration, off the UI thread); cars are placed by lap fraction with <see cref="TrackMapProjector"/>
/// in the view. Race Control never learns or saves a map: no <c>TrackMapLearner</c>, no <c>TrackMapRecorder</c>, no
/// <c>TrySave</c>; the overlay <c>TrackMapWindow</c> is not used (it is topmost and click-through). Without a map the
/// view says so instead of drawing a placeholder.
/// </summary>
public sealed class RaceTrackMapViewModel
{
    public const string NoRaceText = "Карта · нет гонки";
    public const string LoadingText = "Карта · загрузка…";
    public const string NotFoundText =
        "Карты этой трассы ещё нет. Её строит оверлей Track Map по вашим чистым кругам в живой сессии; Race Control карту не обучает.";
    public const string UnavailableText = "Карта этой трассы не читается: файл повреждён или недоступен.";

    private readonly Func<int, string, Task<TrackMapLoadResult>> _load;
    private readonly ChartSelection _selection;
    private (int TrackId, string Config)? _track;
    private int _loadToken;

    /// <param name="store">The map store of the application (read only here).</param>
    /// <param name="load">Loader; by default <see cref="TrackMapStore.Load"/> on the thread pool. Tests pass a synchronous one.</param>
    public RaceTrackMapViewModel(TrackMapStore store, ChartSelection selection, Func<int, string, Task<TrackMapLoadResult>>? load = null)
    {
        _selection = selection;
        _load = load ?? ((id, cfg) => Task.Run(() => store.Load(id, cfg)));
    }

    public MapState State { get; private set; } = MapState.NoRace;

    public TrackMapData? Map { get; private set; }

    public ImmutableArray<MapCar> Cars { get; private set; } = ImmutableArray<MapCar>.Empty;

    /// <summary>Text instead of the map; empty when the outline is shown.</summary>
    public string StateText => State switch
    {
        MapState.Ready => "",
        MapState.Loading => LoadingText,
        MapState.NotFound => NotFoundText,
        MapState.Unavailable => UnavailableText,
        _ => NoRaceText,
    };

    /// <summary>The outline changed (map loaded or gone).</summary>
    public event EventHandler? MapChanged;

    /// <summary>Cars moved (every frame, 4 Hz: the live layer).</summary>
    public event EventHandler? CarsChanged;

    /// <summary>A frame: loads the map when the track changes, places the cars of the live sample.</summary>
    public void ApplyFrame(RaceControlFrame? frame)
    {
        frame ??= RaceControlFrame.Empty;
        var h = frame.History;
        (int, string)? track = h?.Session is { } s && s.Start.TrackId > 0 ? (s.Start.TrackId, s.Names?.TrackConfig ?? "") : null;
        if (track != _track) BeginLoad(track);
        Cars = PlaceCars(frame, _selection.SelectedEntryId);
        CarsChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Cars in the world with a known lap fraction, in drawing order (others first, then ★, the selected, us on top).
    /// Pace car and spectators are not drawn. A car without a fraction is not placed at 0 (unknown is not 0).
    /// </summary>
    public static ImmutableArray<MapCar> PlaceCars(RaceControlFrame frame, int? selected)
    {
        var live = frame.Live;
        var h = frame.History;
        if (live == null || live.Cars.IsDefaultOrEmpty) return ImmutableArray<MapCar>.Empty;
        int? own = h?.OwnEntryId ?? frame.Summary.OwnEntryId;
        var list = new List<MapCar>();
        for (int idx = 0; idx < live.Cars.Length; idx++)
        {
            var c = live.Cars[idx];
            if (!c.InWorld || !double.IsFinite(c.LapDistPct) || c.LapDistPct < 0) continue;
            int entryId = h != null && idx < h.EntryIdByCarIdx.Length ? h.EntryIdByCarIdx[idx] : -1;
            var e = h?.EntryAt(entryId);
            if (e != null && (e.Identity.IsPaceCar || e.Identity.IsSpectator)) continue;
            var role = entryId >= 0 && entryId == own ? MapCarRole.Own
                : entryId >= 0 && entryId == selected ? MapCarRole.Selected
                : entryId >= 0 && h!.Watchlist.Contains(entryId) ? MapCarRole.Watched
                : MapCarRole.Other;
            list.Add(new MapCar(idx, entryId, e?.Identity.CarNumber ?? "", c.LapDistPct, role, c.OnPitRoad));
        }
        list.Sort((a, b) => a.Role != b.Role ? a.Role.CompareTo(b.Role) : a.CarIdx.CompareTo(b.CarIdx));
        return list.ToImmutableArray();
    }

    private async void BeginLoad((int TrackId, string Config)? track)
    {
        _track = track;
        int token = ++_loadToken;
        Map = null;
        if (track is not { } t)
        {
            State = MapState.NoRace;
            MapChanged?.Invoke(this, EventArgs.Empty);
            return;
        }
        State = MapState.Loading;
        MapChanged?.Invoke(this, EventArgs.Empty);
        TrackMapLoadResult result;
        try
        {
            result = await _load(t.TrackId, t.Config);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // TrackMapStore.Load never throws; a custom loader might
            result = new TrackMapLoadResult(TrackMapLoadStatus.IoError, null, ex.Message, "");
        }
        if (token != _loadToken) return; // the track changed meanwhile
        Map = result.Status == TrackMapLoadStatus.Loaded ? result.Map : null;
        State = result.Status switch
        {
            TrackMapLoadStatus.Loaded when result.Map != null => MapState.Ready,
            TrackMapLoadStatus.NotFound => MapState.NotFound,
            _ => MapState.Unavailable,
        };
        MapChanged?.Invoke(this, EventArgs.Empty);
    }
}
