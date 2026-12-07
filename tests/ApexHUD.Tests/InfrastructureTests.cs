using System.IO;
using System.Text.Json;
using ApexHUD.Core.Settings;
using ApexHUD.Core.Telemetry;
using ApexHUD.Core.Telemetry.Replay;
using ApexHUD.Core.Telemetry.Sdk;
using ApexHUD.Core.Telemetry.Simulation;

namespace ApexHUD.Tests;

public class TelemetryFrameTests
{
    [Fact]
    public void Roundtrip_all_types_and_missing_fallbacks()
    {
        var layout = new VarLayout.Builder()
            .Add("B", IrVarType.Bool).Add("I", IrVarType.Int).Add("F", IrVarType.Float)
            .Add("D", IrVarType.Double).Add("Arr", IrVarType.Float, 64).Add("Flags", IrVarType.BitField).Build();
        var f = new TelemetryFrame(layout);
        f.Write("B", true); f.Write("I", 42); f.Write("F", 1.5f); f.Write("D", 123.25); f.Write("Arr", 0.75f, 63);
        f.Write("Flags", unchecked((int)0x80000004u));

        Assert.True(f.ReadBool("B"));
        Assert.Equal(42, f.ReadInt("I"));
        Assert.Equal(1.5f, f.ReadFloat("F"));
        Assert.Equal(123.25, f.ReadDouble("D"));
        Assert.Equal(0x80000004u, f.ReadUInt("Flags"));
        var arr = new float[64];
        Assert.True(f.ReadFloatArray("Arr", arr));
        Assert.Equal(0.75f, arr[63]);

        Assert.Equal(-7, f.ReadInt("Nope", -7));
        Assert.True(float.IsNaN(f.ReadFloat("Nope", float.NaN)));
        Assert.False(f.ReadFloatArray("Nope", arr));
        Assert.All(arr, v => Assert.Equal(-1f, v));
        Assert.False(f.Has("Nope"));
    }

    [Fact]
    public void Out_of_range_header_never_throws()
    {
        var vars = new Dictionary<string, VarHeader> { ["X"] = new(IrVarType.Float, 1000, 4) };
        var f = new TelemetryFrame(new VarLayout(vars, 16), new byte[16]);
        Assert.Equal(9f, f.ReadFloat("X", 9f));
        var a = new float[4];
        f.ReadFloatArray("X", a);
        Assert.All(a, v => Assert.Equal(-1f, v));
    }
}

public class YamlParserTests
{
    private const string Yaml = """
---
WeekendInfo:
 TrackLength: 3.27 mi
 TrackDisplayName: Road America
 TrackID: 18
 TrackConfigName: Full Course
 SessionID: 111
 SubSessionID: 222
 TeamRacing: 1
 WeekendOptions:
  IncidentLimit: unlimited

SessionInfo:
 Sessions:
 - SessionNum: 0
   SessionType: Race
   ResultsPositions:
   - Position: 1
     ClassPosition: 0
     CarIdx: 3
     FastestTime: 132.5000
     LastTime: 133.1000
     LapsComplete: 4
   ResultsFastestLap:

DriverInfo:
 DriverCarIdx: 3
 DriverCarFuelMaxLtr: 120.000
 DriverCarMaxFuelPct: 0.850
 DriverCarEstLapTime: 131.5000
 Drivers:
 - CarIdx: 3
   UserName: Jane Doe
   TeamName: Team Blue
   CarNumber: "17"
   CarClassID: 4
   CarClassShortName: GT3
   CarClassColor: 0xffda59
   CarClassEstLapTime: 131.5000
   IRating: 0
   LicString: A 4.99
   LicColor: 0x0153db
 - CarIdx: 5
   UserName: AI Driver
   CarNumber: "5"
...
""";

    [Fact]
    public void Parses_identity_track_and_missing_values_as_unknown()
    {
        var m = IRacingYamlParser.Parse(Yaml);
        Assert.Equal(222, m.SubSessionId);
        Assert.Equal(111, m.SessionId);
        Assert.Equal(18, m.TrackId);
        Assert.Equal("Full Course", m.TrackConfigName);
        Assert.True(m.IsTeamRacing);
        Assert.Equal(0, m.IncidentLimit); // unlimited
        Assert.Equal(3.27f * 1609.344f, m.TrackLengthMeters, 1);
        Assert.Equal(0.85f, m.DriverCarMaxFuelPct, 3);
        Assert.Equal("RACE", m.SessionTypesByNum[0]);
        Assert.Equal(132.5f, m.SessionResultsByNum[0][3].FastestTime);

        var me = m.DriversByIdx[3];
        Assert.Equal(0, me.IRating);            // never a made-up 1350
        Assert.Equal("A 4.99", me.LicString);   // never rounded up to 5.00
        Assert.Equal("Team Blue", me.TeamName);
        Assert.Equal("#FFDA59", me.CarClassColorHex);

        var ai = m.DriversByIdx[5];
        Assert.Equal(0, ai.IRating);
        Assert.Equal("", ai.LicString);
        Assert.Equal(0f, ai.CarClassEstLapTime);
    }

    [Fact]
    public void Garbage_input_does_not_throw()
    {
        var m = IRacingYamlParser.Parse("::::\n - - -\n\tDriverInfo:\n  Drivers:\n  - CarIdx: x\n");
        Assert.Empty(m.DriversByIdx);
        Assert.Equal(0f, m.TrackLengthMeters);
    }
}

public class SettingsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "apexhud-tests-" + Guid.NewGuid().ToString("N"));
    private readonly string _oldPath = AppSettings.SettingsPath;

    public SettingsTests()
    {
        ApexHUD.Core.Diagnostics.Log.FilePath = null;
        Directory.CreateDirectory(_dir);
        AppSettings.SettingsPath = Path.Combine(_dir, "settings.json");
    }

    public void Dispose()
    {
        AppSettings.SettingsPath = _oldPath;
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    [Fact]
    public void Save_and_load_roundtrip_preserves_layout()
    {
        var s = new AppSettings { DemoMode = false, StandingsMaxRows = 14, FuelCalcMode = "Max" };
        s.GetWidget("Relative").Left = 1234;
        s.GetWidget("Relative").Scale = 1.3;
        s.Save();
        var l = AppSettings.Load();
        Assert.False(l.DemoMode);
        Assert.Equal(14, l.StandingsMaxRows);
        Assert.Equal("Max", l.FuelCalcMode);
        Assert.Equal(1234, l.GetWidget("Relative").Left);
        Assert.Equal(1.3, l.GetWidget("Relative").Scale, 3);
        Assert.Null(AppSettings.LastLoadProblem);
    }

    [Fact]
    public void Corrupt_file_is_backed_up_not_lost()
    {
        File.WriteAllText(AppSettings.SettingsPath, "{ \"Widgets\": { \"Relative\": { \"Left\": 1");
        var l = AppSettings.Load();
        Assert.NotNull(l);
        Assert.NotNull(AppSettings.LastLoadProblem);
        Assert.Single(Directory.GetFiles(_dir, "settings.corrupt-*.json"));
    }

    [Fact]
    public void Invalid_values_are_sanitized()
    {
        File.WriteAllText(AppSettings.SettingsPath,
            "{\"GlobalScale\": 0, \"StandingsMaxRows\": 999, \"FuelCalcMode\": \"Bogus\", \"Widgets\": {\"Fuel\": {\"Scale\": 0, \"Opacity\": -3, \"AnchorX\": 9}}}");
        var l = AppSettings.Load();
        Assert.InRange(l.GlobalScale, 0.6, 2.5);
        Assert.Equal(40, l.StandingsMaxRows);
        Assert.Equal("Avg", l.FuelCalcMode);
        var f = l.GetWidget("Fuel");
        Assert.InRange(f.Scale, 0.4, 3.0);
        Assert.Equal(0.25, f.Opacity);
        Assert.Equal(2, f.AnchorX);
        Assert.True(l.Widgets.ContainsKey("Relative")); // missing widgets restored from defaults
    }

    [Fact]
    public void Sanitize_clamps_graph_and_rejects_network_playback_path()
    {
        var s = new AppSettings { InputsGraphSeconds = double.NaN, InputsGraphWidth = 9999, PlaybackFile = @"\\attacker\share\x.ahtel" };
        s.Sanitize();
        Assert.Equal(3.5, s.InputsGraphSeconds);
        Assert.Equal(460.0, s.InputsGraphWidth);
        Assert.Equal("", s.PlaybackFile);

        var t = new AppSettings { PlaybackFile = @"C:\Users\me\AppData\Roaming\ApexHUD\recordings\a.ahtel" };
        t.Sanitize();
        Assert.EndsWith("a.ahtel", t.PlaybackFile); // local recordings are kept
        t.PlaybackFile = @"C:\Windows\notepad.exe";
        t.Sanitize();
        Assert.Equal("", t.PlaybackFile);
    }

    [Fact]
    public void Old_v122_file_without_new_keys_keeps_user_values()
    {
        // Shape of a v1.2.2 settings.json (no DemoSource / SimulationSpeed / RecordLiveTelemetry)
        File.WriteAllText(AppSettings.SettingsPath,
            "{\"DemoMode\": false, \"Locked\": true, \"RelativeCarsEachSide\": 3, \"Widgets\": {\"Relative\": {\"Enabled\": false, \"Left\": 77, \"Top\": 88, \"Scale\": 1.1, \"Opacity\": 0.9}}}");
        var l = AppSettings.Load();
        Assert.False(l.DemoMode);
        Assert.True(l.Locked);
        Assert.Equal(3, l.RelativeCarsEachSide);
        Assert.False(l.GetWidget("Relative").Enabled);
        Assert.Equal(77, l.GetWidget("Relative").Left);
        Assert.Equal("Showcase", l.DemoSource);
        Assert.False(l.RecordLiveTelemetry);
    }
}

public class RecordingTests
{
    /// <summary>How long a test waits for the recorder thread to finish its file: a liveness bound, never an assertion
    /// about speed. Measured worst case under full CPU load: 17.0 s from Dispose to the finished file
    /// (docs/race-control/results/recorder-integrity.md §5, §8).</summary>
    private static readonly TimeSpan RecorderExitLimit = TimeSpan.FromSeconds(60);

    [Fact]
    public void Recording_replays_through_the_pipeline_identically()
    {
        ApexHUD.Core.Diagnostics.Log.FilePath = null;
        string path = Path.Combine(Path.GetTempPath(), $"apexhud-rec-{Guid.NewGuid():N}.ahtel");
        try
        {
            // Record 90 s of the multiclass scenario and collect the direct pipeline output
            var direct = new List<string>();
            var h = new PipelineHarness("multiclass");
            using (var rec = TelemetryRecorder.CreateAt(path, new RecordingLimits { BlockWhenFull = true }))
            {
                int frame = 0;
                h.Run(90, s =>
                {
                    rec.Write(h.Sim.Frame, h.Sim.SessionInfoVersion, () => h.Sim.Yaml, frame++ / 60.0);
                    direct.Add(Fingerprint(s));
                });
            }

            // Play it back unpaced through a fresh builder
            var replayed = new List<string>();
            var builder = new SnapshotBuilder();
            var opt = new BuildOptions { HeavyIntervalFrames = 1, StandingsMaxRows = 40 };
            using var src = new TelemetryPlaybackSource(path) { Unpaced = true };
            Assert.True(src.TryConnect());
            // A finished playback (no loop) holds its last frame: Ended, not Disconnected
            while (!src.Ended && src.ReadNext(10, out var f) != FrameReadResult.Disconnected)
            {
                if (f == null) continue;
                builder.UpdateSessionInfo(src.SessionInfoVersion, src.GetSessionInfoYaml);
                var s = builder.Build(f, opt);
                if (s != null) replayed.Add(Fingerprint(s));
            }

            Assert.Equal(direct.Count, replayed.Count);
            Assert.Equal(direct, replayed);
            Assert.Null(src.Problem); // played to the end marker
        }
        finally
        {
            File.Delete(path);
            File.Delete(RecordingMeta.PathFor(path));
        }
    }

    [Fact]
    public void Truncated_recording_plays_up_to_the_cut()
    {
        ApexHUD.Core.Diagnostics.Log.FilePath = null;
        string path = Path.Combine(Path.GetTempPath(), $"apexhud-rec-{Guid.NewGuid():N}.ahtel");
        try
        {
            var h = new PipelineHarness("gt3-race");
            using (var rec = TelemetryRecorder.CreateAt(path, new RecordingLimits { BlockWhenFull = true }))
            {
                int frame = 0;
                h.Run(20, _ => rec.Write(h.Sim.Frame, h.Sim.SessionInfoVersion, () => h.Sim.Yaml, frame++ / 60.0));
                // DL-038: Dispose alone waits for the recorder thread only up to its own limit and then returns while the
                // file may still be ".part". Wait for the end explicitly (bounded, never forever) and check the final
                // state before the file is read, so an unfinished recording fails here and says so.
                rec.Stop();
                Assert.True(rec.WaitForExit(RecorderExitLimit),
                    $"the recorder thread did not finish the file within {RecorderExitLimit.TotalSeconds:0} s (state {rec.State}): the recording is not finished, so it cannot be read");
                Assert.Equal(RecorderState.Stopped, rec.State);
                Assert.True(File.Exists(path), "the recorder stopped but the finished file is missing under its final name");
            }
            var bytes = File.ReadAllBytes(path);
            File.WriteAllBytes(path, bytes[..(bytes.Length * 2 / 3)]);

            using var src = new TelemetryPlaybackSource(path) { Unpaced = true };
            Assert.True(src.TryConnect());
            int n = 0;
            // No exception may escape: a cut-off file (app crashed while recording) plays up to the cut and ends
            while (!src.Ended && src.ReadNext(10, out var f) != FrameReadResult.Disconnected) if (f != null) n++;
            Assert.InRange(n, 1, 20 * 60 - 1);
            Assert.NotNull(src.Problem); // says why it stopped early
        }
        finally
        {
            File.Delete(path);
            File.Delete(RecordingMeta.PathFor(path));
        }
    }

    [Fact]
    public void Non_recording_file_is_rejected()
    {
        ApexHUD.Core.Diagnostics.Log.FilePath = null;
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "hello");
            using var src = new TelemetryPlaybackSource(path);
            Assert.False(src.TryConnect());
        }
        finally { File.Delete(path); }
    }

    /// <summary>
    /// Hostile/corrupt records (huge or negative lengths, bad var offsets, absurd timestamps) must end playback
    /// cleanly: no exception, no multi-GB allocation, no busy loop when Loop is on.
    /// </summary>
    [Theory]
    [InlineData("huge-frame")]
    [InlineData("negative-frame")]
    [InlineData("huge-layout")]
    [InlineData("bad-var-offset")]
    [InlineData("unknown-kind")]
    [InlineData("nan-and-huge-time")]
    public void Corrupt_records_end_playback_without_throwing(string kind)
    {
        ApexHUD.Core.Diagnostics.Log.FilePath = null;
        string path = Path.Combine(Path.GetTempPath(), $"apexhud-corrupt-{kind}-{Guid.NewGuid():N}.ahtel");
        try
        {
            using (var fs = File.Create(path))
            using (var gz = new System.IO.Compression.GZipStream(fs, System.IO.Compression.CompressionLevel.Fastest))
            using (var w = new BinaryWriter(gz, System.Text.Encoding.UTF8))
            {
                w.Write(System.Text.Encoding.ASCII.GetBytes("AHTEL"));
                w.Write((byte)1);
                // valid layout: one int var at offset 0, 8-byte buffer
                void Layout(int bufLen, int count, int off)
                {
                    w.Write((byte)1); w.Write(bufLen); w.Write(count);
                    for (int i = 0; i < Math.Min(count, 1); i++) { w.Write("SessionTick"); w.Write((byte)IrVarType.Int); w.Write(off); w.Write(1); }
                }
                void Frame(int tick, double secs, int len, int actualBytes)
                {
                    w.Write((byte)3); w.Write(tick); w.Write(secs); w.Write(len); w.Write(new byte[actualBytes]);
                }
                switch (kind)
                {
                    case "huge-frame": Layout(8, 1, 0); Frame(1, 0, int.MaxValue, 8); break;
                    case "negative-frame": Layout(8, 1, 0); Frame(1, 0, -5, 0); break;
                    case "huge-layout": Layout(int.MaxValue, 1, 0); Frame(1, 0, 8, 8); break;
                    case "bad-var-offset": Layout(8, 1, 1_000_000); Frame(1, 0, 8, 8); break;
                    case "unknown-kind": Layout(8, 1, 0); w.Write((byte)0x42); break;
                    case "nan-and-huge-time": Layout(8, 1, 0); Frame(1, 0, 8, 8); Frame(2, double.NaN, 8, 8); Frame(3, 1e300, 8, 8); Frame(4, -1e300, 8, 8); break;
                }
            }

            using var src = new TelemetryPlaybackSource(path) { Loop = true };
            Assert.True(src.TryConnect());
            var sw = System.Diagnostics.Stopwatch.StartNew();
            int calls = 0;
            FrameReadResult r;
            do { r = src.ReadNext(5, out _); calls++; }
            while (r != FrameReadResult.Disconnected && !src.Ended && sw.Elapsed < TimeSpan.FromSeconds(3) && calls < 10_000);

            if (kind == "nan-and-huge-time")
            {
                // Bad timestamps are placed one 60 Hz tick after the previous frame: all four frames play, then it loops
                Assert.True(src.FramesRead >= 2 || src.LoopCount > 0, "valid frames before the bad timestamps must play");
                Assert.True(src.LoopCount <= 4, $"looped {src.LoopCount} times in 3 s: a short recording must not re-open in a tight loop");
            }
            else
            {
                // Nothing playable: the playback ends (holds) with the reason instead of spinning on re-open
                Assert.True(src.Ended, $"{kind}: playback did not end ({r}, {calls} calls)");
                Assert.NotNull(src.Problem);
                Assert.Equal(0, src.LoopCount);
                Assert.True(calls < 50, $"{kind}: {calls} reads before the end was detected");
            }
        }
        finally { File.Delete(path); }
    }

    private static string Fingerprint(TelemetrySnapshot s) =>
        JsonSerializer.Serialize(new
        {
            s.State, s.FocusCarIdx, s.Session.SessionType, s.Session.CurrentLap,
            Rel = s.Relative.Select(r => $"{r.CarIdx}:{r.GapSeconds:0.000}:{r.LapRelation}"),
            Std = s.Standings.SelectMany(g => g.Drivers).Select(d => $"{d.CarIdx}:{d.ClassPosition}:{d.GapToLeaderSeconds:0.000}"),
            s.Fuel.FuelLevelLiters, s.Fuel.CleanLaps
        });
}
