using System.IO;
using System.Text;
using ApexHUD.Core.Telemetry.TrackMap;
using ApexHUD.Tests.Support;

namespace ApexHUD.Tests;

public class TrackMapStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "apexhud-trackmap-tests-" + Guid.NewGuid().ToString("N"));

    public TrackMapStoreTests()
    {
        ApexHUD.Core.Diagnostics.Log.FilePath = null;
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public void Round_trip_keeps_geometry_quality_and_identity()
    {
        var map = TrackMapAssert.CircleMap(trackId: 523, config: "Grand Prix");
        var store = new TrackMapStore(_dir);
        Assert.True(store.TrySave(map, out string err), err);
        Assert.Equal(Path.Combine(_dir, "523-grand-prix.json"), store.GetPath(523, "Grand Prix"));
        Assert.True(File.Exists(store.GetPath(523, "Grand Prix")));
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp")); // atomic write leaves nothing behind

        var res = store.Load(523, "grand prix"); // config match is case-insensitive
        Assert.Equal(TrackMapLoadStatus.Loaded, res.Status);
        var back = res.Map;
        Assert.NotNull(back);
        Assert.Equal(map.TrackId, back.TrackId);
        Assert.Equal(map.TrackConfig, back.TrackConfig);
        Assert.Equal(map.TrackLengthMeters, back.TrackLengthMeters, 2);
        Assert.Equal(map.Bins, back.Bins);
        for (int k = 0; k < map.Bins; k++)
            Assert.True(TrackMapAssert.Distance(map.Points[k], back.Points[k]) < 0.01); // centimetre precision on disk
        Assert.Equal(map.Quality.LapsUsed, back.Quality.LapsUsed);
        Assert.Equal(map.Quality.LapLengthMeters, back.Quality.LapLengthMeters, 2);
        Assert.Equal(map.CreatedUtc, back.CreatedUtc);
        Assert.Equal(map.UpdatedUtc, back.UpdatedUtc);
        Assert.Equal(DateTimeKind.Utc, back.CreatedUtc.Kind);
        Assert.True(new FileInfo(store.GetPath(523, "Grand Prix")).Length < 40_000);

        // Overwrite is atomic too and the newest map wins
        var newer = TrackMapAssert.CircleMap(radius: 420, trackId: 523, config: "Grand Prix");
        Assert.True(store.TrySave(newer, out _));
        Assert.Equal(newer.PerimeterMeters, store.Load(523, "Grand Prix").Map!.PerimeterMeters, 1);
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));
    }

    [Fact]
    public void Missing_map_is_reported_as_not_found()
    {
        var res = new TrackMapStore(_dir).Load(1, "Oval");
        Assert.Equal(TrackMapLoadStatus.NotFound, res.Status);
        Assert.Null(res.Map);
    }

    public static TheoryData<string> CorruptFiles()
    {
        var good = TrackMapStore.Serialize(TrackMapAssert.CircleMap(trackId: 77, config: "Full"));
        int firstPoint = good.IndexOf("[[", StringComparison.Ordinal) + 1;
        return new TheoryData<string>
        {
            "",
            "not json at all",
            "{",
            good[..(good.Length / 2)],                                                   // truncated mid-write
            "[]",
            good.Replace("\"apexhud-trackmap\"", "\"something-else\""),                 // foreign file
            good.Replace("\"version\":1", "\"version\":2"),                              // future version
            good.Replace("\"version\":1", "\"version\":\"1\""),                         // wrong type
            good.Replace("\"bins\":1000", "\"bins\":999"),                                // count mismatch
            good.Replace("\"bins\":1000", "\"bins\":5"),
            good.Insert(firstPoint, "[1e300,0],"),                                       // extra (and absurd) point
            good.Remove(firstPoint, good.IndexOf(']', firstPoint) - firstPoint + 2),     // a point missing
            good.Insert(firstPoint + 1, "\"NaN\","),                                    // string in a point
            good.Replace("\"lapsUsed\":", "\"lapsUsedX\":"),                             // incomplete quality
            good.Replace("\"createdUtc\":\"", "\"createdUtc\":\"yesterday"),           // bad date
            good.Replace("\"trackId\":77", "\"trackId\":78"),                            // another track's map under this name
            good.Replace("\"trackConfig\":\"Full\"", "\"trackConfig\":\"Short\""),     // another configuration
            good.Replace("\"trackLengthM\":", "\"trackLengthM\":9") ,                   // length no longer matches the outline
            "{\"format\":\"apexhud-trackmap\",\"version\":1}",
        };
    }

    [Theory]
    [MemberData(nameof(CorruptFiles))]
    public void Corrupt_or_foreign_files_are_ignored_and_reported(string content)
    {
        var store = new TrackMapStore(_dir);
        File.WriteAllText(store.GetPath(77, "Full"), content, new UTF8Encoding(false));
        var res = store.Load(77, "Full");
        Assert.Equal(TrackMapLoadStatus.Invalid, res.Status);
        Assert.Null(res.Map);
        Assert.False(string.IsNullOrWhiteSpace(res.Message));
    }

    [Fact]
    public void Oversized_and_unreadable_files_do_not_throw()
    {
        var store = new TrackMapStore(_dir);
        string path = store.GetPath(9, "");
        File.WriteAllText(path, new string(' ', (int)TrackMapStore.MaxFileBytes + 10));
        Assert.Equal(TrackMapLoadStatus.Invalid, store.Load(9, "").Status);

        // Locked by another process (no sharing): reported as an I/O error
        File.WriteAllText(path, TrackMapStore.Serialize(TrackMapAssert.CircleMap(trackId: 9)));
        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.Equal(TrackMapLoadStatus.IoError, store.Load(9, "").Status);
        Assert.Equal(TrackMapLoadStatus.Loaded, store.Load(9, "").Status);

        // A directory path that cannot exist
        var bad = new TrackMapStore("C:\\bad\0dir");
        Assert.NotEqual(TrackMapLoadStatus.Loaded, bad.Load(9, "").Status);
        Assert.False(bad.TrySave(TrackMapAssert.CircleMap(trackId: 9), out string err));
        Assert.False(string.IsNullOrEmpty(err));
    }

    [Fact]
    public void Failed_save_leaves_the_previous_map_intact()
    {
        var store = new TrackMapStore(_dir);
        var map = TrackMapAssert.CircleMap(trackId: 12, config: "GP");
        Assert.True(store.TrySave(map, out _));
        string path = store.GetPath(12, "GP");
        string before = File.ReadAllText(path);

        // The target is locked: the move fails, the old file stays readable and no temp file is left behind
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.False(store.TrySave(TrackMapAssert.CircleMap(radius: 450, trackId: 12, config: "GP"), out _));
        Assert.Equal(before, File.ReadAllText(path));
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));

        // The store directory is a file: no exception, just false
        string fileAsDir = Path.Combine(_dir, "occupied");
        File.WriteAllText(fileAsDir, "x");
        Assert.False(new TrackMapStore(fileAsDir).TrySave(map, out _));
    }

    [Theory]
    [InlineData("Grand Prix", "grand-prix")]
    [InlineData("", "default")]
    [InlineData(null, "default")]
    [InlineData("   ", "default")]
    [InlineData("../../evil", "evil")]
    [InlineData("A/B:C*?\"<>|D", "a-b-c-d")]
    [InlineData("Nordschleife - Industriefahrt", "nordschleife-industriefahrt")]
    [InlineData("--Oval--", "oval")]
    public void Config_names_become_safe_file_names(string? config, string expected)
    {
        Assert.Equal(expected, TrackMapStore.SanitizeConfig(config));
        Assert.Equal($"5-{expected}.json", TrackMapStore.FileName(5, config));
    }

    [Fact]
    public void Long_config_names_are_truncated()
        => Assert.True(TrackMapStore.SanitizeConfig(new string('x', 500)).Length <= 48);
}
