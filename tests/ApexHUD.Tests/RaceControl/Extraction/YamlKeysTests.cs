using System.Text;
using ApexHUD.Core.Telemetry;
using ApexHUD.Core.Telemetry.Simulation;

namespace ApexHUD.Tests.RaceControl.Extraction;

/// <summary>
/// TEL-02: the SessionInfo keys of docs/race-control/01 §3.1 (YamlSessionMeta and ResultsPositions). Documents are
/// synthetic, in the iRacing layout; expected values are the literals written in them. A missing key is null, the
/// keys read in phase 2 do not change, and SessionInfo stays cp1252 (LV-12, 01 P3-I06).
/// </summary>
public class YamlKeysTests
{
    private const string Full = """
        ---
        WeekendInfo:
         TrackName: synthetic_track
         TrackID: 101
         TrackLength: 5.00 km
         TrackDisplayName: Synthetic Ring
         SessionID: 11
         SubSessionID: 22
         TeamRacing: 1
         MinDrivers: 2
         MaxDrivers: 4
         DCRuleSet: Timed
         NumCarClasses: 3
         AltAssetTag: IMSA
         WeekendOptions:
          IncidentLimit: 25

        SessionInfo:
         Sessions:
         - SessionNum: 0
           SessionLaps: unlimited
           SessionTime: 21600.0000 sec
           SessionType: Race
           ResultsPositions:
           - Position: 1
             ClassPosition: 0
             CarIdx: 5
             Lap: 12
             Time: 1234.5670
             FastestLap: 7
             FastestTime: 98.1234
             LastTime: 99.5000
             LapsComplete: 12
             LapsDriven: 12.500
             ReasonOutId: 0
           - Position: 2
             ClassPosition: 1
             CarIdx: 9
             Lap: 11
             Time: -1.0000
             FastestLap: -1
             FastestTime: -1.0000
             LastTime: -1.0000
             LapsComplete: 10
             LapsDriven: 0.000
             ReasonOutId: 32
           ResultsFastestLap:
           - CarIdx: 5
             FastestLap: 7

        DriverInfo:
         DriverCarIdx: 5
         DriverCarFuelMaxLtr: 120.000
         DriverCarFuelKgPerLtr: 0.750
         DriverCarMaxFuelPct: 1.000
         DriverCarEstLapTime: 98.5000
         Drivers:
         - CarIdx: 5
           UserName: Driver One
           UserID: 1001
           TeamID: 501
           TeamName: Team One
           CarNumber: "5"
         - CarIdx: 9
           UserName: Driver Two
           UserID: 1002
           TeamID: 502
           TeamName: Team Two
           CarNumber: "9"
        ...

        """;

    /// <summary>The same document without any key of 01 §3.1.</summary>
    private const string Bare = """
        ---
        WeekendInfo:
         TrackID: 101
         TrackLength: 5.00 km
         TeamRacing: 1
         WeekendOptions:
          IncidentLimit: 25

        SessionInfo:
         Sessions:
         - SessionNum: 0
           SessionLaps: unlimited
           SessionTime: 21600.0000 sec
           SessionType: Race
           ResultsPositions:
           - Position: 1
             ClassPosition: 0
             CarIdx: 5
             FastestTime: 98.1234
             LastTime: 99.5000
             LapsComplete: 12

        DriverInfo:
         DriverCarIdx: 5
         DriverCarFuelMaxLtr: 120.000
         Drivers:
         - CarIdx: 5
           UserName: Driver One
           UserID: 1001
        ...

        """;

    [Fact]
    public void WeekendInfo_and_DriverInfo_keys_are_read()
    {
        var m = IRacingYamlParser.Parse(Full);
        Assert.Equal("IMSA", m.AltAssetTag);
        Assert.Equal("Timed", m.DCRuleSet);
        Assert.Equal(2, m.MinDrivers);
        Assert.Equal(4, m.MaxDrivers);
        Assert.Equal(3, m.NumCarClasses);
        Assert.Equal(0.75f, m.DriverCarFuelKgPerLtr);
    }

    [Fact]
    public void ResultsPositions_keys_are_read_per_car_as_written()
    {
        var res = IRacingYamlParser.Parse(Full).SessionResultsByNum[0];

        var a = res[5];
        Assert.Equal(12, a.Lap);
        Assert.Equal(1234.567f, a.Time);
        Assert.Equal(7, a.FastestLap);
        Assert.Equal(12.5f, a.LapsDriven);
        Assert.Equal(0, a.ReasonOutId);

        // Values that iRacing sets only after the session stay as written (-1), they are not "absent"
        var b = res[9];
        Assert.Equal(11, b.Lap);
        Assert.Equal(-1f, b.Time);
        Assert.Equal(-1, b.FastestLap);
        Assert.Equal(0f, b.LapsDriven);
        Assert.Equal(32, b.ReasonOutId);
    }

    [Fact]
    public void Missing_keys_are_null()
    {
        var m = IRacingYamlParser.Parse(Bare);
        Assert.Null(m.AltAssetTag);
        Assert.Null(m.DCRuleSet);
        Assert.Null(m.MinDrivers);
        Assert.Null(m.MaxDrivers);
        Assert.Null(m.NumCarClasses);
        Assert.Null(m.DriverCarFuelKgPerLtr);

        var r = m.SessionResultsByNum[0][5];
        Assert.Null(r.Lap);
        Assert.Null(r.Time);
        Assert.Null(r.FastestLap);
        Assert.Null(r.LapsDriven);
        Assert.Null(r.ReasonOutId);
    }

    [Fact]
    public void Empty_document_and_a_new_result_have_null_keys()
    {
        var m = IRacingYamlParser.Parse("");
        Assert.Null(m.AltAssetTag);
        Assert.Null(m.DCRuleSet);
        Assert.Null(m.MinDrivers);
        Assert.Null(m.MaxDrivers);
        Assert.Null(m.NumCarClasses);
        Assert.Null(m.DriverCarFuelKgPerLtr);

        var r = new YamlSessionResult();
        Assert.Null(r.Lap);
        Assert.Null(r.Time);
        Assert.Null(r.FastestLap);
        Assert.Null(r.LapsDriven);
        Assert.Null(r.ReasonOutId);
    }

    [Fact]
    public void Simulator_SessionInfo_has_none_of_the_keys()
    {
        // The simulator writes no key of 01 §3.1 (RaceSimulator.BuildYaml): every one must come out null.
        // Its ResultsPositions appear only at the end of a session, so this covers the session-wide keys
        var sim = EnduranceScenarios.Get("SC-01").Create();
        for (int i = 0; i < 60; i++) sim.Step();
        var m = IRacingYamlParser.Parse(sim.Yaml);
        Assert.Null(IRacingYamlParser.Validate(sim.Yaml, m));
        Assert.Null(m.AltAssetTag);
        Assert.Null(m.DCRuleSet);
        Assert.Null(m.MinDrivers);
        Assert.Null(m.MaxDrivers);
        Assert.Null(m.NumCarClasses);
        Assert.Null(m.DriverCarFuelKgPerLtr);
    }

    [Fact]
    public void Present_but_empty_AltAssetTag_is_empty_not_null()
    {
        // 03 SDK-20: an empty AltAssetTag is the default service rule set, which differs from "not reported"
        var m = IRacingYamlParser.Parse(Full.Replace(" AltAssetTag: IMSA", " AltAssetTag: "));
        Assert.Equal("", m.AltAssetTag);
    }

    [Fact]
    public void Unreadable_numbers_are_null()
    {
        string yaml = Full.ReplaceLineEndings("\n")
            .Replace(" MinDrivers: 2", " MinDrivers: two")
            .Replace(" NumCarClasses: 3", " NumCarClasses: ")
            .Replace(" DriverCarFuelKgPerLtr: 0.750", " DriverCarFuelKgPerLtr: n/a")
            .Replace("     Lap: 12\n", "     Lap: x\n")
            .Replace("     LapsDriven: 12.500", "     LapsDriven: ");
        var m = IRacingYamlParser.Parse(yaml);
        Assert.Null(m.MinDrivers);
        Assert.Equal(4, m.MaxDrivers);
        Assert.Null(m.NumCarClasses);
        Assert.Null(m.DriverCarFuelKgPerLtr);
        var r = m.SessionResultsByNum[0][5];
        Assert.Null(r.Lap);
        Assert.Null(r.LapsDriven);
        Assert.Equal(7, r.FastestLap);
    }

    [Fact]
    public void Phase_two_keys_read_the_same_with_and_without_the_new_keys()
    {
        var full = IRacingYamlParser.Parse(Full);
        var bare = IRacingYamlParser.Parse(Bare);
        foreach (var m in new[] { full, bare })
        {
            Assert.Equal(101, m.TrackId);
            Assert.Equal(5000f, m.TrackLengthMeters);
            Assert.True(m.IsTeamRacing);
            Assert.Equal(25, m.IncidentLimit);
            Assert.Equal(5, m.DriverCarIdx);
            Assert.Equal(120f, m.DriverCarFuelMaxLtr);
            Assert.Equal("RACE", m.SessionTypesByNum[0]);
            Assert.Equal(0, m.SessionLapsByNum[0]);
            Assert.Equal(21600.0, m.SessionTimeSecByNum[0]);
            var r = m.SessionResultsByNum[0][5];
            Assert.Equal(1, r.Position);
            Assert.Equal(0, r.ClassPosition);
            Assert.Equal(98.1234f, r.FastestTime);
            Assert.Equal(99.5f, r.LastTime);
            Assert.Equal(12, r.LapsComplete);
            Assert.Equal("Driver One", m.DriversByIdx[5].UserName);
        }
        // FastestLap of ResultsFastestLap (after ResultsPositions) does not leak into a result row
        Assert.Equal(2, full.SessionResultsByNum[0].Count);
        Assert.Equal(-1, full.SessionResultsByNum[0][9].FastestLap);
    }

    [Fact]
    public void SessionInfo_encoding_stays_cp1252()
    {
        // LV-12 is BLOCKED: until it is checked live, SessionInfo is decoded as Windows-1252 (01 §3.1, P3-I06)
        Assert.Equal(1252, SdkText.SessionInfoEncoding.CodePage);

        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var cp1252 = Encoding.GetEncoding(1252);
        string yaml = Full.Replace(" DCRuleSet: Timed", " DCRuleSet: Équipe");
        string decoded = SdkText.DecodeSessionInfo(cp1252.GetBytes(yaml));
        Assert.Equal("Équipe", IRacingYamlParser.Parse(decoded).DCRuleSet);
    }
}
