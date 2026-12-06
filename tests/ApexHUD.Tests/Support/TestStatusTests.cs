using System.Buffers.Binary;
using System.IO;
using System.Reflection;
using System.Text;
using ApexHUD.Tests.Support;
using Xunit.Abstractions;
using Xunit.Sdk;

namespace ApexHUD.Tests;

/// <summary>
/// The honest SKIPPED of QA-02 (docs/race-control/12-TEST-PLAN.md §1, DL-010): only a <see cref="TestSkippedException"/>
/// becomes Skipped; every other failure stays FAILED; a folder without usable recordings is SKIPPED, not an empty PASSED.
/// Every expected outcome here is a literal: the runner's own messages are compared with what each target method does.
/// Nothing here writes to the run's <c>TestResults/status.json</c>: the bus gets its own recorder.
/// </summary>
public sealed class TestStatusTests : IDisposable
{
    private readonly ITestOutputHelper _out;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ApexHUD.Tests", $"qa02-{Environment.ProcessId}-{Guid.NewGuid():N}");

    public TestStatusTests(ITestOutputHelper output)
    {
        _out = output;
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* a temp folder left behind is harmless */ }
    }

    // ---------------- TestStatus itself

    [Fact]
    public void Skip_throws_the_skip_exception_with_the_reason()
    {
        var ex = Assert.Throws<TestSkippedException>(() => TestStatus.Skip("no input data"));
        Assert.Equal("no input data", ex.Message);
    }

    [Fact]
    public void SkipIf_skips_only_when_the_condition_holds()
    {
        TestStatus.SkipIf(false, "must not skip");
        var ex = Assert.Throws<TestSkippedException>(() => TestStatus.SkipIf(true, "skipped"));
        Assert.Equal("skipped", ex.Message);
    }

    // ---------------- SkipReportingMessageBus on a fake bus, with xunit's real test runner producing the messages

    /// <summary>
    /// Methods the runner below executes. xunit's test case reads their [Fact]; the class is private, and xunit 2
    /// discovers tests only in exported types, so they never run as tests of this assembly. That is exactly what the
    /// analyzer rule below warns about, so it is off for this class only.
    /// </summary>
#pragma warning disable xUnit1000 // private on purpose: these facts must not be discovered
    private sealed class Targets
#pragma warning restore xUnit1000
    {
        [Fact] public void Passes() { }
        [Fact] public void Skips() => TestStatus.Skip("no input data on this machine");
        [Fact] public void FailsAnAssertion() => Assert.Equal(1, 2);
        [Fact] public void ThrowsAnError() => throw new InvalidOperationException("broken");
        [Fact] public void WrapsASkipInAnError() => throw new InvalidOperationException("outer", new TestSkippedException("inner"));
        [Fact] public void ThrowsADecoyWithTheSameShortName() => throw new Decoy.TestSkippedException("same short name, other type");
    }

    public static class Decoy
    {
        public sealed class TestSkippedException : Exception
        {
            public TestSkippedException(string message) : base(message) { }
        }
    }

    /// <summary>Records every message; the real runner would report them.</summary>
    private sealed class FakeMessageBus : IMessageBus
    {
        public List<IMessageSinkMessage> Messages { get; } = new();
        public bool QueueMessage(IMessageSinkMessage message) { lock (Messages) Messages.Add(message); return true; }
        public void Dispose() { }
    }

    private sealed record RunResult(RunSummary Summary, List<IMessageSinkMessage> Messages, List<(string Test, string Reason)> Recorded);

    private static XunitTestCase TestCaseFor(string method)
    {
        var assembly = new TestAssembly(Reflector.Wrap(typeof(Targets).Assembly));
        var collection = new TestCollection(assembly, null, "QA-02 targets");
        var testClass = new TestClass(collection, Reflector.Wrap(typeof(Targets)));
        var testMethod = new TestMethod(testClass, Reflector.Wrap(typeof(Targets).GetMethod(method, BindingFlags.Public | BindingFlags.Instance)!));
        return new XunitTestCase(new NullMessageSink(), TestMethodDisplay.ClassAndMethod, TestMethodDisplayOptions.None, testMethod);
    }

    /// <summary>The same steps as <see cref="SkippableTestCase.RunAsync"/>, with a fake bus and a local recorder.</summary>
    private static async Task<RunResult> RunThroughSkipBus(string method)
    {
        var testCase = TestCaseFor(method);
        var fake = new FakeMessageBus();
        var recorded = new List<(string, string)>();
        var bus = new SkipReportingMessageBus(fake, (test, reason) => { lock (recorded) recorded.Add((test, reason)); });
        var summary = await testCase.RunAsync(new NullMessageSink(), bus, Array.Empty<object>(), new ExceptionAggregator(), new CancellationTokenSource());
        return new RunResult(bus.Correct(summary), fake.Messages, recorded);
    }

    [Fact]
    public async Task A_skip_exception_becomes_skipped_with_its_reason_and_is_recorded()
    {
        var r = await RunThroughSkipBus(nameof(Targets.Skips));

        Assert.Equal(1, r.Summary.Total);
        Assert.Equal(0, r.Summary.Failed);
        Assert.Equal(1, r.Summary.Skipped);
        Assert.Empty(r.Messages.OfType<ITestFailed>());
        Assert.Empty(r.Messages.OfType<ITestPassed>());
        var skipped = Assert.Single(r.Messages.OfType<ITestSkipped>());
        Assert.Equal("no input data on this machine", skipped.Reason);
        var rec = Assert.Single(r.Recorded);
        Assert.Equal("no input data on this machine", rec.Reason);
        Assert.Equal(skipped.Test.DisplayName, rec.Test);
    }

    /// <summary>
    /// The mutation "any failure → Skipped" (or "a skip anywhere in the exception chain", or "a type with the same
    /// short name") turns one of these into Skipped and fails this test.
    /// </summary>
    [Theory]
    [InlineData(nameof(Targets.FailsAnAssertion), "Xunit.Sdk.EqualException")]
    [InlineData(nameof(Targets.ThrowsAnError), "System.InvalidOperationException")]
    [InlineData(nameof(Targets.WrapsASkipInAnError), "System.InvalidOperationException")]
    [InlineData(nameof(Targets.ThrowsADecoyWithTheSameShortName), "ApexHUD.Tests.TestStatusTests+Decoy+TestSkippedException")]
    public async Task Any_other_exception_stays_failed(string method, string exceptionType)
    {
        var r = await RunThroughSkipBus(method);

        Assert.Equal(1, r.Summary.Total);
        Assert.Equal(1, r.Summary.Failed);
        Assert.Equal(0, r.Summary.Skipped);
        Assert.Empty(r.Messages.OfType<ITestSkipped>());
        Assert.Empty(r.Recorded);
        var failed = Assert.Single(r.Messages.OfType<ITestFailed>());
        Assert.Equal(exceptionType, failed.ExceptionTypes[0]);
    }

    [Fact]
    public async Task A_passing_test_stays_passed()
    {
        var r = await RunThroughSkipBus(nameof(Targets.Passes));

        Assert.True(r.Summary.Failed == 0, string.Join(" | ", r.Messages.OfType<ITestFailed>().SelectMany(f => f.Messages.Concat(f.StackTraces))));
        Assert.Equal(1, r.Summary.Total);
        Assert.Equal(0, r.Summary.Failed);
        Assert.Equal(0, r.Summary.Skipped);
        Assert.Single(r.Messages.OfType<ITestPassed>());
        Assert.Empty(r.Messages.OfType<ITestFailed>());
        Assert.Empty(r.Messages.OfType<ITestSkipped>());
        Assert.Empty(r.Recorded);
    }

    [Fact]
    public void Correct_moves_only_the_converted_failures_to_skipped()
    {
        var fake = new FakeMessageBus();
        var recorded = new List<string>();
        var bus = new SkipReportingMessageBus(fake, (test, _) => recorded.Add(test));
        var test = new XunitTest(TestCaseFor(nameof(Targets.Passes)), "fake test");

        var passed = new TestPassed(test, 0.5m, "out");
        var assertion = new TestFailed(test, 0.5m, "out", new XunitException("assertion"));
        var skip = new TestFailed(test, 0.25m, "written before the skip", new TestSkippedException("no data"));
        Assert.True(bus.QueueMessage(passed));
        Assert.True(bus.QueueMessage(assertion));
        Assert.True(bus.QueueMessage(skip));

        // Others pass through as the very same objects; the skip is replaced and keeps its output and time
        Assert.Same(passed, fake.Messages[0]);
        Assert.Same(assertion, fake.Messages[1]);
        var converted = Assert.IsAssignableFrom<ITestSkipped>(fake.Messages[2]);
        Assert.Equal("no data", converted.Reason);
        Assert.Equal("written before the skip", converted.Output);
        Assert.Equal(0.25m, converted.ExecutionTime);
        Assert.Equal(new[] { "fake test" }, recorded);

        // The base runner counted 2 failures out of 3 tests; one of them was the skip
        var summary = bus.Correct(new RunSummary { Total = 3, Failed = 2, Skipped = 0, Time = 1.25m });
        Assert.Equal(3, summary.Total);
        Assert.Equal(1, summary.Failed);
        Assert.Equal(1, summary.Skipped);
    }

    // ---------------- FuelRealDataTests on a folder without usable recordings (DL-010)

    /// <summary>
    /// A minimal synthetic .ibt (no real data): one Float channel FuelLevel, constant, 250 000 rows (≥ 1 MB, the
    /// test's lower size bound), session info with DriverCarFuelMaxLtr = <paramref name="tankLiters"/> and
    /// DriverCarMaxFuelPct = 1.000. Layout as documented in <see cref="IbtFile"/>.
    /// </summary>
    private static void WriteSyntheticIbt(string path, float fuelLiters, string tankLiters)
    {
        const int header = 144, varHeader = 144, rows = 250_000, bufLen = 4;
        byte[] yaml = Encoding.ASCII.GetBytes($"---\nDriverInfo:\n DriverCarFuelMaxLtr: {tankLiters}\n DriverCarMaxFuelPct: 1.000\n...\n\0");
        int sessionInfoOffset = header + varHeader, dataOffset = sessionInfoOffset + yaml.Length;

        var head = new byte[header + varHeader];
        void I(int offset, int value) => BinaryPrimitives.WriteInt32LittleEndian(head.AsSpan(offset, 4), value);
        I(0, 2); I(8, 60); I(16, yaml.Length); I(20, sessionInfoOffset); I(24, 1); I(28, header); I(32, 1);
        I(36, bufLen); I(52, dataOffset); I(140, rows);
        I(header + 0, 4); I(header + 4, 0); I(header + 8, 1); // Float at offset 0, one element
        Encoding.ASCII.GetBytes("FuelLevel").CopyTo(head, header + 16);
        Encoding.ASCII.GetBytes("l").CopyTo(head, header + 112);

        var data = new byte[rows * bufLen];
        for (int r = 0; r < rows; r++) BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(r * bufLen, bufLen), fuelLiters);
        using var fs = File.Create(path);
        fs.Write(head);
        fs.Write(yaml);
        fs.Write(data);
    }

    private FuelRealDataTests Fuel() => new(_out);

    [Fact]
    public void Fuel_tests_skip_without_the_folder()
    {
        string missing = Path.Combine(_dir, "does-not-exist");
        Assert.Throws<TestSkippedException>(() => Fuel().CheckSessionEndRules(missing));
        Assert.Throws<TestSkippedException>(() => Fuel().CheckBurnPrediction(missing));
    }

    [Fact]
    public void Fuel_tests_skip_on_a_folder_without_ibt_files()
    {
        File.WriteAllText(Path.Combine(_dir, "notes.txt"), "not a recording");
        Assert.Throws<TestSkippedException>(() => Fuel().CheckSessionEndRules(_dir));
        Assert.Throws<TestSkippedException>(() => Fuel().CheckBurnPrediction(_dir));
    }

    [Fact]
    public void Fuel_tests_skip_when_every_ibt_is_too_small()
    {
        File.WriteAllBytes(Path.Combine(_dir, "tiny.ibt"), new byte[999_999]); // MinBytes is 1 000 000
        Assert.Throws<TestSkippedException>(() => Fuel().CheckSessionEndRules(_dir));
        Assert.Throws<TestSkippedException>(() => Fuel().CheckBurnPrediction(_dir));
    }

    [Fact]
    public void Fuel_tests_skip_when_every_ibt_is_unreadable()
    {
        File.WriteAllBytes(Path.Combine(_dir, "damaged.ibt"), new byte[1_000_000]); // irsdk version 0: InvalidDataException
        Assert.Throws<TestSkippedException>(() => Fuel().CheckSessionEndRules(_dir));
        Assert.Throws<TestSkippedException>(() => Fuel().CheckBurnPrediction(_dir));
    }

    /// <summary>
    /// The skip is not unconditional: a readable recording that shows one rule is checked. 40 L in a 50 L tank is
    /// under the "filled to the cap" band (50 × 0.995 − 0.05 = 49.70 L): the check runs and holds.
    /// </summary>
    [Fact]
    public void Fuel_session_rules_run_on_a_usable_recording_within_the_cap()
    {
        WriteSyntheticIbt(Path.Combine(_dir, "synthetic.ibt"), 40f, "50.000");
        Fuel().CheckSessionEndRules(_dir); // PASSED: neither skipped nor failed
    }

    /// <summary>
    /// And a recording that breaks a rule fails, it is not skipped: 60 L seen in a 50 L tank is above
    /// 50 × 1.005 + 0.05 = 50.30 L, so "the allowed tank is never exceeded" (capExceeded = 0) is violated.
    /// </summary>
    [Fact]
    public void Fuel_session_rules_fail_on_a_usable_recording_over_the_cap()
    {
        WriteSyntheticIbt(Path.Combine(_dir, "synthetic.ibt"), 60f, "50.000");
        var ex = Assert.ThrowsAny<XunitException>(() => Fuel().CheckSessionEndRules(_dir));
        Assert.IsType<EqualException>(ex);
    }
}
