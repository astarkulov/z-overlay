using System.Reflection;
using ApexHUD.Core.Telemetry;
using ApexHUD.Core.Telemetry.Sdk;
using ApexHUD.Tests.Compliance;

namespace ApexHUD.Tests.RaceControl.Mutations;

/// <summary>
/// QA-07M (12 §6), against the mutation <c>sec-second-sdk-reader</c> of tools/mutation/phase3.json: AGENTS.md §6 — one SDK
/// reader, <see cref="IRacingSdkReader"/>, created only by <c>TelemetryService</c> for the Live source; nothing else opens
/// the SDK memory or its data-valid event. Read from the compiled IL with the compliance gate's <see cref="IlScanner"/>,
/// so a reader created in a lambda, a field initialiser or a method nobody calls yet is seen too. Each check is first fed
/// a seeded violation (negative example) and must catch it. A green test only means no second reader is constructed in
/// ApexHUD.dll; it is not proof of compliance with iRacing's rules (02 §7.3).
/// </summary>
[Trait("Category", "Compliance")]
public sealed class SingleSdkReaderTests
{
    private const string TelemetryService = "ApexHUD.Core.Telemetry.TelemetryService";
    private static readonly string Reader = typeof(IRacingSdkReader).FullName!;
    private static readonly string Sample = typeof(SecondReaderSample).FullName!;

    private static List<IlUse> Il(IEnumerable<Type> types)
    {
        var problems = new List<string>();
        var uses = IlScanner.Uses(types, problems);
        Assert.Empty(problems); // an unreadable method would be "nothing found", not a pass
        return uses;
    }

    private static readonly Lazy<List<IlUse>> AppIl = new(() => Il(typeof(ApexHUD.App).Assembly.GetTypes()));

    /// <summary>
    /// Types whose code creates an <see cref="IRacingSdkReader"/> (any constructor). The reader's own constructor chaining
    /// (<c>: this(...)</c>) creates nothing new and is not counted.
    /// </summary>
    private static List<string> ReaderCreators(IEnumerable<IlUse> uses) =>
        uses.Where(u => u.Callee is ConstructorInfo && u.Callee.DeclaringType == typeof(IRacingSdkReader) && u.CallerType != Reader)
            .Select(u => u.CallerType).Distinct().Order(StringComparer.Ordinal).ToList();

    /// <summary>Types whose code opens the SDK shared memory or its data-valid event.</summary>
    private static List<string> SdkOpeners(IEnumerable<IlUse> uses) =>
        uses.Where(u => u.Callee.Name == "TryOpen"
                        && (u.Callee.DeclaringType == typeof(MappedSharedMemory) || u.Callee.DeclaringType == typeof(NativeEventSignal)))
            .Select(u => u.CallerType).Distinct().Order(StringComparer.Ordinal).ToList();

    [Fact]
    public void Only_TelemetryService_creates_the_SDK_reader()
    {
        // Negative: a type that makes its own reader is caught
        Assert.Contains(Sample, ReaderCreators(Il(IlScanner.WithNested(typeof(SecondReaderSample)))));

        Assert.Equal(new[] { TelemetryService }, ReaderCreators(AppIl.Value));
    }

    [Fact]
    public void Only_the_SDK_reader_opens_the_SDK_memory_and_its_event()
    {
        Assert.Contains(Sample, SdkOpeners(Il(IlScanner.WithNested(typeof(SecondReaderSample)))));

        Assert.Equal(new[] { Reader }, SdkOpeners(AppIl.Value));
    }

    /// <summary>Seeded violations for the negative examples. Never called: the IL is only read.</summary>
    private static class SecondReaderSample
    {
        public static IDisposable OwnReader() => new IRacingSdkReader();
        public static IDisposable? OwnMemory() => MappedSharedMemory.TryOpen("Sample.Memory");
        public static IDisposable? OwnSignal() => NativeEventSignal.TryOpen("Sample.Event");
    }
}
