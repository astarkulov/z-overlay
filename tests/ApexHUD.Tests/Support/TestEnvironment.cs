using System.IO;
using System.Runtime.CompilerServices;
using ApexHUD.Core.Telemetry.TrackMap;

namespace ApexHUD.Tests.Support;

/// <summary>Runs once when the test assembly loads: nothing in the tests may read or write the user's real data.</summary>
internal static class TestEnvironment
{
#pragma warning disable CA2255 // a module initializer is exactly what is needed here: before any test touches a store
    [ModuleInitializer]
#pragma warning restore CA2255
    internal static void Init()
    {
        TrackMapStore.DefaultDirectory = Path.Combine(Path.GetTempPath(), "ApexHUD.Tests", $"trackmaps-{Environment.ProcessId}");
        ApexHUD.Core.Telemetry.RefuelRateStore.DefaultDirectory = Path.Combine(Path.GetTempPath(), "ApexHUD.Tests", $"appdata-{Environment.ProcessId}");
        ApexHUD.Core.Telemetry.Replay.TelemetryRecorder.DefaultDirectory = Path.Combine(Path.GetTempPath(), "ApexHUD.Tests", $"recordings-{Environment.ProcessId}");
    }
}
