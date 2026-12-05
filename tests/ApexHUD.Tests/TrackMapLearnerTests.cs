using System.IO;
using ApexHUD.Core.Telemetry.TrackMap;
using ApexHUD.Tests.Support;

namespace ApexHUD.Tests;

public class TrackMapLearnerTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "apexhud-trackmap-learner-" + Guid.NewGuid().ToString("N"));

    public TrackMapLearnerTests() => ApexHUD.Core.Diagnostics.Log.FilePath = null;

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
            // best effort
        }
    }

    [Fact]
    public void Learns_from_clean_laps_saves_and_starts_from_the_stored_map_next_session()
    {
        var track = SyntheticTrack.Circle(400);
        var store = new TrackMapStore(_dir);
        var learner = new TrackMapLearner(store, saveInBackground: false);
        Assert.Equal(TrackMapLearner.WaitingText, learner.StatusText);

        learner.SetTrack(321, "Oval", track.Length);
        Assert.Equal(TrackMapLoadStatus.NotFound, learner.LastLoad!.Status);
        Assert.Null(learner.Map);
        Assert.Equal(TrackMapLearner.LearningText, learner.StatusText);

        var statuses = new List<string>();
        foreach (var s in SyntheticDriver.Drive(track, 2.1))
        {
            learner.Add(s);
            if (statuses.Count == 0 || statuses[^1] != learner.StatusText) statuses.Add(learner.StatusText);
        }
        // Learning -> 0 %, 1 %, ... 99 % of the first complete lap -> map (no text)
        Assert.Equal(TrackMapLearner.LearningText, statuses[0]);
        Assert.Equal("Learning track… 0% of a clean lap", statuses[1]);
        Assert.Equal("Learning track… 50% of a clean lap", statuses[51]);
        Assert.Equal("Learning track… 99% of a clean lap", statuses[100]);
        Assert.Equal("", statuses[101]);
        Assert.Equal(102, statuses.Count);
        var map = learner.Map;
        Assert.NotNull(map);
        Assert.Equal(2, map.Quality.LapsUsed);
        Assert.Equal(2, store.Load(321, "Oval").Map!.Quality.LapsUsed);

        // Next session: the stored map is shown at once and keeps improving
        var next = new TrackMapLearner(store, saveInBackground: false);
        next.SetTrack(321, "Oval", track.Length);
        Assert.Equal(TrackMapLoadStatus.Loaded, next.LastLoad!.Status);
        Assert.True(next.Recorder!.SeedUsed);
        Assert.NotNull(next.Map);
        Assert.Equal("", next.StatusText);
        var outcomes = SyntheticDriver.Drive(track, 1.1).Select(s => next.Add(s)).Where(o => o != TrackMapLapOutcome.None).ToList();
        Assert.Equal(new[] { TrackMapLapOutcome.Accepted }, outcomes);
        Assert.Equal(3, next.Map!.Quality.LapsUsed);
        Assert.Equal(map.CreatedUtc, next.Map.CreatedUtc);
        Assert.Equal(3, store.Load(321, "Oval").Map!.Quality.LapsUsed);
    }

    [Fact]
    public void Status_says_why_a_lap_was_not_used_and_reset_drops_the_lap_in_progress()
    {
        var track = SyntheticTrack.Circle(300);
        var store = new TrackMapStore(_dir);
        var learner = new TrackMapLearner(store, saveInBackground: false);
        learner.SetTrack(55, "", track.Length);

        var samples = SyntheticDriver.Drive(track, 1.1); // exactly one complete lap (S/F at 1.0 and 2.0)
        var (from, to) = SyntheticDriver.Range(samples, track, 0.95, 50, 1.40, 1.45);
        for (int i = from; i < to; i++) samples[i] = samples[i] with { OnPitRoad = true };
        var statuses = new List<string>();
        foreach (var s in samples)
        {
            learner.Add(s);
            if (statuses.Count == 0 || statuses[^1] != learner.StatusText) statuses.Add(learner.StatusText);
        }
        Assert.Contains("Lap not usable (pit lane) — drive one clean lap", statuses);
        Assert.Null(learner.Map);
        Assert.False(File.Exists(store.GetPath(55, "")));

        // Recording again since the last S/F crossing; a reset (e.g. the player left the car) drops that lap
        Assert.True(learner.Recorder!.IsRecordingLap);
        Assert.StartsWith("Learning track… ", learner.StatusText);
        learner.ResetLap();
        Assert.False(learner.Recorder.IsRecordingLap);
        Assert.Equal(TrackMapLearner.LearningText, learner.StatusText);
    }

    [Fact]
    public async Task Background_saves_complete_and_land_on_disk()
    {
        var track = SyntheticTrack.Circle(350);
        var store = new TrackMapStore(_dir);
        var learner = new TrackMapLearner(store);
        learner.SetTrack(8, "Road", track.Length);
        foreach (var s in SyntheticDriver.Drive(track, 2.1)) learner.Add(s);
        await learner.LastSave;
        var res = store.Load(8, "Road");
        Assert.Equal(TrackMapLoadStatus.Loaded, res.Status);
        Assert.Equal(learner.Map!.Quality.LapsUsed, res.Map!.Quality.LapsUsed);
    }

    [Fact]
    public void A_stored_map_of_a_different_layout_length_is_ignored()
    {
        var store = new TrackMapStore(_dir);
        var stored = TrackMapAssert.CircleMap(trackId: 77, config: "GP");
        Assert.True(store.TrySave(stored, out _));

        var learner = new TrackMapLearner(store, saveInBackground: false);
        learner.SetTrack(77, "GP", stored.TrackLengthMeters * 1.05); // the layout was changed
        Assert.Equal(TrackMapLoadStatus.Invalid, learner.LastLoad!.Status);
        Assert.Null(learner.Map);
        Assert.False(learner.Recorder!.SeedUsed);
        Assert.Equal(TrackMapLearner.LearningText, learner.StatusText);

        // Within 2 % it is the same layout (the session length is rounded)
        learner.SetTrack(77, "GP", stored.TrackLengthMeters * 1.01);
        Assert.Equal(TrackMapLoadStatus.Loaded, learner.LastLoad!.Status);
        Assert.NotNull(learner.Map);
        Assert.Equal("", learner.StatusText);
    }

    [Fact]
    public void Track_changes_switch_maps_and_an_unchanged_track_is_not_reloaded()
    {
        var store = new TrackMapStore(_dir);
        var a = TrackMapAssert.CircleMap(trackId: 10, config: "A");
        Assert.True(store.TrySave(a, out _));
        var learner = new TrackMapLearner(store, saveInBackground: false);

        learner.SetTrack(10, "A", a.TrackLengthMeters);
        var load = learner.LastLoad;
        Assert.NotNull(learner.Map);
        learner.SetTrack(10, "A", a.TrackLengthMeters);
        Assert.Same(load, learner.LastLoad);

        learner.SetTrack(10, "B", a.TrackLengthMeters); // another configuration of the same track
        Assert.Null(learner.Map);
        Assert.Equal(TrackMapLoadStatus.NotFound, learner.LastLoad!.Status);
        learner.SetTrack(11, "A", a.TrackLengthMeters);
        Assert.Null(learner.Map);
        learner.SetTrack(10, "A", a.TrackLengthMeters);
        Assert.NotNull(learner.Map);
    }

    [Fact]
    public void Without_track_info_nothing_is_learned_or_written()
    {
        var learner = new TrackMapLearner(new TrackMapStore(_dir), saveInBackground: false);
        learner.SetTrack(0, null, double.NaN);
        Assert.Equal(TrackMapLearner.WaitingText, learner.StatusText);
        Assert.Null(learner.Recorder);
        foreach (var s in SyntheticDriver.Drive(SyntheticTrack.Circle(300), 2.1))
            Assert.Equal(TrackMapLapOutcome.None, learner.Add(s));
        learner.ResetLap();
        Assert.Null(learner.Map);
        Assert.Equal(TrackMapLearner.WaitingText, learner.StatusText);
        Assert.False(Directory.Exists(_dir));
    }

    [Theory]
    [InlineData(TrackMapRejectReason.PitRoad, "pit lane")]
    [InlineData(TrackMapRejectReason.Towed, "tow")]
    [InlineData(TrackMapRejectReason.LapDistJump, "reset")]
    [InlineData(TrackMapRejectReason.Spin, "spin")]
    [InlineData(TrackMapRejectReason.IncompleteCoverage, "incomplete lap")]
    public void Reasons_are_short_and_human(TrackMapRejectReason reason, string text)
        => Assert.Equal(text, TrackMapLearner.Describe(reason));

    [Fact]
    public void Every_reason_has_a_description()
    {
        foreach (var r in Enum.GetValues<TrackMapRejectReason>())
            Assert.False(string.IsNullOrWhiteSpace(TrackMapLearner.Describe(r)));
    }
}
