using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Xunit.Abstractions;
using Xunit.Sdk;

namespace ApexHUD.Tests.Support;

/// <summary>
/// Honest SKIPPED for a test whose input data is not on this machine (QA-02, docs/race-control/12-TEST-PLAN.md §1).
/// Without it such a test could only <c>return</c> and be counted as passed.
/// <para>
/// xunit 2.9 has no dynamic skip of its own (<c>Assert.Skip</c> is xunit v3), and no test package is added for it:
/// a test marked <see cref="SkippableFactAttribute"/> or <see cref="SkippableTheoryAttribute"/> calls
/// <see cref="Skip"/>; the runner then reports it as Skipped (trx outcome NotExecuted), never as Passed, and the
/// skip is also recorded in <c>TestResults/status.json</c> next to the test assembly.
/// </para>
/// <para>
/// Only for missing input data. A check that ran and found something wrong is a failure, never a skip.
/// </para>
/// </summary>
public static class TestStatus
{
    /// <summary>Ends the running test as SKIPPED with the reason. Only in a [SkippableFact] / [SkippableTheory].</summary>
    [DoesNotReturn]
    public static void Skip(string reason) => throw new TestSkippedException(reason);

    /// <summary>Ends the running test as SKIPPED when the condition holds.</summary>
    public static void SkipIf([DoesNotReturnIf(true)] bool condition, string reason)
    {
        if (condition) Skip(reason);
    }

    /// <summary>The file the skips of this test run are recorded in.</summary>
    public static string StatusFilePath { get; } = Path.Combine(AppContext.BaseDirectory, "TestResults", "status.json");

    private static readonly object Gate = new();
    private static readonly List<StatusEntry> Skipped = new();
    private static readonly DateTimeOffset RunStarted = DateTimeOffset.Now;

    private sealed record StatusEntry(string Test, string Status, string Reason);

    /// <summary>A file left by an earlier run must not be read as this run's skips.</summary>
#pragma warning disable CA2255 // the stale file has to go before any test of this run can record a skip
    [ModuleInitializer]
#pragma warning restore CA2255
    internal static void ForgetEarlierRun()
    {
        try { File.Delete(StatusFilePath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* the runner's own report still counts the skip */ }
    }

    /// <summary>Called by the runner side (<see cref="SkipReportingMessageBus"/>) for every test it reports as skipped.</summary>
    internal static void Record(string test, string reason)
    {
        lock (Gate)
        {
            Skipped.Add(new StatusEntry(test, "SKIPPED", reason));
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(StatusFilePath)!);
                string tmp = StatusFilePath + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(new { runStarted = RunStarted, skipped = Skipped },
                    new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
                File.Move(tmp, StatusFilePath, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* the runner's own report still counts the skip */ }
        }
    }
}

/// <summary>Thrown by <see cref="TestStatus.Skip"/>; turned into a Skipped result by <see cref="SkipReportingMessageBus"/>.</summary>
public sealed class TestSkippedException : Exception
{
    public TestSkippedException(string reason) : base(reason) { }
}

/// <summary>A [Fact] whose test may end as SKIPPED through <see cref="TestStatus.Skip"/>.</summary>
[XunitTestCaseDiscoverer("ApexHUD.Tests.Support.SkippableFactDiscoverer", "ApexHUD.Tests")]
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
public sealed class SkippableFactAttribute : FactAttribute
{
}

/// <summary>A [Theory] whose data rows may end as SKIPPED through <see cref="TestStatus.Skip"/>.</summary>
[XunitTestCaseDiscoverer("ApexHUD.Tests.Support.SkippableTheoryDiscoverer", "ApexHUD.Tests")]
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
public sealed class SkippableTheoryAttribute : TheoryAttribute
{
}

public sealed class SkippableFactDiscoverer : FactDiscoverer
{
    public SkippableFactDiscoverer(IMessageSink diagnosticMessageSink) : base(diagnosticMessageSink) { }

    protected override IXunitTestCase CreateTestCase(ITestFrameworkDiscoveryOptions discoveryOptions, ITestMethod testMethod, IAttributeInfo factAttribute)
        => new SkippableTestCase(DiagnosticMessageSink, discoveryOptions.MethodDisplayOrDefault(),
            discoveryOptions.MethodDisplayOptionsOrDefault(), testMethod);
}

public sealed class SkippableTheoryDiscoverer : TheoryDiscoverer
{
    public SkippableTheoryDiscoverer(IMessageSink diagnosticMessageSink) : base(diagnosticMessageSink) { }

    protected override IEnumerable<IXunitTestCase> CreateTestCasesForDataRow(ITestFrameworkDiscoveryOptions discoveryOptions,
        ITestMethod testMethod, IAttributeInfo theoryAttribute, object[] dataRow)
        => new IXunitTestCase[]
        {
            new SkippableTestCase(DiagnosticMessageSink, discoveryOptions.MethodDisplayOrDefault(),
                discoveryOptions.MethodDisplayOptionsOrDefault(), testMethod, dataRow),
        };

    protected override IEnumerable<IXunitTestCase> CreateTestCasesForTheory(ITestFrameworkDiscoveryOptions discoveryOptions,
        ITestMethod testMethod, IAttributeInfo theoryAttribute)
        => new IXunitTestCase[]
        {
            new SkippableTheoryTestCase(DiagnosticMessageSink, discoveryOptions.MethodDisplayOrDefault(),
                discoveryOptions.MethodDisplayOptionsOrDefault(), testMethod),
        };
}

/// <summary>A fact, or one pre-enumerated theory data row, run through <see cref="SkipReportingMessageBus"/>.</summary>
public sealed class SkippableTestCase : XunitTestCase
{
    [EditorBrowsable(EditorBrowsableState.Never)]
    [Obsolete("Called by the de-serializer; should only be called by deriving classes for de-serialization purposes")]
    public SkippableTestCase() { }

    public SkippableTestCase(IMessageSink diagnosticMessageSink, TestMethodDisplay defaultMethodDisplay,
        TestMethodDisplayOptions defaultMethodDisplayOptions, ITestMethod testMethod, object[]? testMethodArguments = null)
        : base(diagnosticMessageSink, defaultMethodDisplay, defaultMethodDisplayOptions, testMethod, testMethodArguments) { }

    public override async Task<RunSummary> RunAsync(IMessageSink diagnosticMessageSink, IMessageBus messageBus,
        object[] constructorArguments, ExceptionAggregator aggregator, CancellationTokenSource cancellationTokenSource)
    {
        var bus = new SkipReportingMessageBus(messageBus);
        var summary = await base.RunAsync(diagnosticMessageSink, bus, constructorArguments, aggregator, cancellationTokenSource);
        return bus.Correct(summary);
    }
}

/// <summary>A theory whose data is enumerated at run time, run through <see cref="SkipReportingMessageBus"/>.</summary>
public sealed class SkippableTheoryTestCase : XunitTheoryTestCase
{
    [EditorBrowsable(EditorBrowsableState.Never)]
    [Obsolete("Called by the de-serializer; should only be called by deriving classes for de-serialization purposes")]
    public SkippableTheoryTestCase() { }

    public SkippableTheoryTestCase(IMessageSink diagnosticMessageSink, TestMethodDisplay defaultMethodDisplay,
        TestMethodDisplayOptions defaultMethodDisplayOptions, ITestMethod testMethod)
        : base(diagnosticMessageSink, defaultMethodDisplay, defaultMethodDisplayOptions, testMethod) { }

    public override async Task<RunSummary> RunAsync(IMessageSink diagnosticMessageSink, IMessageBus messageBus,
        object[] constructorArguments, ExceptionAggregator aggregator, CancellationTokenSource cancellationTokenSource)
    {
        var bus = new SkipReportingMessageBus(messageBus);
        var summary = await base.RunAsync(diagnosticMessageSink, bus, constructorArguments, aggregator, cancellationTokenSource);
        return bus.Correct(summary);
    }
}

/// <summary>
/// Passes every message through, except a test failure whose outermost exception is a
/// <see cref="TestSkippedException"/>: that one is reported as Skipped with the exception's message as the reason,
/// and recorded in <see cref="TestStatus.StatusFilePath"/>. Any other failure, assertion failures included, stays a
/// failure.
/// </summary>
internal sealed class SkipReportingMessageBus : IMessageBus
{
    private static readonly string SkipExceptionType = typeof(TestSkippedException).FullName!;

    private readonly IMessageBus _inner;
    private readonly Action<string, string> _record;
    private int _skipped;

    public SkipReportingMessageBus(IMessageBus inner) : this(inner, TestStatus.Record) { }

    /// <summary>
    /// <paramref name="record"/> receives (test display name, reason) of every converted skip. Only the tests of this
    /// bus pass their own, so a fake failure never lands in the run's <see cref="TestStatus.StatusFilePath"/>.
    /// </summary>
    internal SkipReportingMessageBus(IMessageBus inner, Action<string, string> record)
    {
        _inner = inner;
        _record = record;
    }

    public bool QueueMessage(IMessageSinkMessage message)
    {
        if (message is ITestFailed failed && failed.ExceptionTypes.Length > 0 && failed.ExceptionTypes[0] == SkipExceptionType)
        {
            Interlocked.Increment(ref _skipped);
            string reason = failed.Messages.Length > 0 ? failed.Messages[0] : "skipped";
            _record(failed.Test.DisplayName, reason);
            return _inner.QueueMessage(new SkippedWithOutput(failed.Test, failed.ExecutionTime, failed.Output, reason));
        }
        return _inner.QueueMessage(message);
    }

    /// <summary>The base runner counted each converted test as failed; it is skipped.</summary>
    public RunSummary Correct(RunSummary summary)
    {
        int skipped = Volatile.Read(ref _skipped);
        summary.Failed -= skipped;
        summary.Skipped += skipped;
        return summary;
    }

    /// <summary>The inner bus belongs to the caller.</summary>
    public void Dispose() { }
}

/// <summary>Like xunit's <see cref="TestSkipped"/>, but keeps what the test wrote before it skipped.</summary>
internal sealed class SkippedWithOutput : TestResultMessage, ITestSkipped
{
    public SkippedWithOutput(ITest test, decimal executionTime, string output, string reason) : base(test, executionTime, output)
        => Reason = reason;

    public string Reason { get; }
}
