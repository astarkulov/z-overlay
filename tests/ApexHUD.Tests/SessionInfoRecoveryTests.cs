using ApexHUD.Core.Telemetry;
using ApexHUD.Core.Telemetry.Simulation;

namespace ApexHUD.Tests;

/// <summary>SessionInfo versions: observed / parsed / active, bounded retry, never replacing good metadata with bad.</summary>
public class SessionInfoRecoveryTests
{
    static SessionInfoRecoveryTests() => ApexHUD.Core.Diagnostics.Log.FilePath = null;

    private static (SnapshotBuilder Builder, string Yaml, string Track) Parsed()
    {
        var sim = ScenarioLibrary.Create("gt3-race").Create();
        sim.Step(); // the scenario writes its SessionInfo on the first step
        var b = new SnapshotBuilder();
        b.UpdateSessionInfo(1, () => sim.Yaml);
        Assert.Equal(1, b.Diagnostics.YamlActiveVersion);
        return (b, sim.Yaml, b.Meta.TrackDisplayName);
    }

    [Fact]
    public void Truncated_yaml_never_replaces_good_metadata_and_retries_are_bounded()
    {
        var (b, yaml, track) = Parsed();
        string truncated = yaml.Substring(0, yaml.Length * 2 / 3); // cut inside DriverInfo: no "..." end marker
        int calls = 0;
        for (int frame = 0; frame < 600; frame++)
            b.UpdateSessionInfo(2, () => { calls++; return truncated; });

        Assert.Equal(track, b.Meta.TrackDisplayName);
        Assert.Equal(1, b.Diagnostics.YamlActiveVersion);
        Assert.Equal(1, b.Diagnostics.YamlParsedVersion);
        Assert.Equal(2, b.Diagnostics.YamlObservedVersion);
        Assert.True(b.Diagnostics.YamlParseFailures >= 1);
        Assert.Contains("truncated", b.Diagnostics.YamlLastError);
        // Retried with backoff, then given up for this version: not once per frame for 600 frames
        Assert.InRange(calls, 2, 8);

        // The next version is good again: accepted at once
        string other = yaml.Replace(track, "Other Raceway");
        b.UpdateSessionInfo(3, () => other);
        Assert.Equal("Other Raceway", b.Meta.TrackDisplayName);
        Assert.Equal(3, b.Diagnostics.YamlActiveVersion);
    }

    [Fact]
    public void Torn_read_is_retried_until_the_same_version_reads_cleanly()
    {
        var (b, yaml, track) = Parsed();
        string next = yaml.Replace(track, "Next Circuit");
        int calls = 0;
        // The reader returns "" while the sim rewrites SessionInfo; the third attempt is clean
        Func<string> get = () => ++calls < 3 ? "" : next;
        for (int frame = 0; frame < 30 && b.Diagnostics.YamlActiveVersion != 2; frame++)
            b.UpdateSessionInfo(2, get);

        Assert.Equal(2, b.Diagnostics.YamlActiveVersion);
        Assert.Equal("Next Circuit", b.Meta.TrackDisplayName);
        Assert.Equal(3, calls);
        Assert.Equal(2, b.Diagnostics.YamlTornReads);
    }

    [Fact]
    public void Yaml_without_driver_info_is_rejected()
    {
        var (b, yaml, track) = Parsed();
        int idx = yaml.IndexOf("DriverInfo:", StringComparison.Ordinal);
        string noDrivers = yaml.Substring(0, idx) + "...\n";
        b.UpdateSessionInfo(2, () => noDrivers);
        Assert.Equal(1, b.Diagnostics.YamlActiveVersion);
        Assert.Equal(track, b.Meta.TrackDisplayName);
        Assert.Contains("DriverInfo", b.Diagnostics.YamlLastError);
    }

    [Fact]
    public void Validate_accepts_real_framing_and_rejects_partial_documents()
    {
        var meta = new YamlSessionMeta { DriverCarIdx = 0 };
        const string ok = "---\nWeekendInfo:\n TrackID: 1\nDriverInfo:\n DriverCarIdx: 0\n...\n";
        Assert.Null(IRacingYamlParser.Validate(ok, meta));
        Assert.Null(IRacingYamlParser.Validate(ok.Replace("\n", "\r\n"), meta));
        Assert.NotNull(IRacingYamlParser.Validate(ok.Replace("...\n", ""), meta));
        Assert.NotNull(IRacingYamlParser.Validate("", meta));
        Assert.NotNull(IRacingYamlParser.Validate(ok, new YamlSessionMeta()));
    }
}
