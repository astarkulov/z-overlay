using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ApexHUD.Tests.RaceControl.Performance;

/// <summary>Direction of a budget: an upper bound (time, bytes, losses) or a lower bound (throughput).</summary>
internal enum BudgetKind
{
    /// <summary>measured ≤ budget.</summary>
    AtMost,
    /// <summary>measured ≥ budget.</summary>
    AtLeast,
}

/// <summary>
/// One measured number against its budget (11 §2). Every number is a class A measurement (11 §5): an accelerated test on
/// the simulator, on this machine, in this run — never an estimate. <see cref="HardLimit"/> is the 50 % violation of
/// 12 §7 at which the test fails (CI machines are noisy); the exact comparison with <see cref="Budget"/> is in the report
/// only (<see cref="InBudget"/>). A zero budget has a zero hard limit: 1.5 × 0 = 0 — such numbers are counts
/// (allocated bytes of a deterministic code path, lost events), not timings, so CI noise does not apply to them.
/// </summary>
internal sealed record PerfMetric(string Name, double Value, string Unit, BudgetKind Kind, double Budget, string? Note = null)
{
    /// <summary>Violation by 50 % of the budget (12 §7): 1.5 × budget for an upper bound, 0.5 × budget for a lower one.</summary>
    public double HardLimit => Kind == BudgetKind.AtMost ? Budget * 1.5 : Budget * 0.5;

    public bool InBudget => Kind == BudgetKind.AtMost ? Value <= Budget : Value >= Budget;

    /// <summary>True when the violation reaches 50 % of the budget: the test fails.</summary>
    public bool OverHardLimit => Kind == BudgetKind.AtMost ? Value > HardLimit : Value <= HardLimit;

    public string Describe() => string.Create(CultureInfo.InvariantCulture,
        $"{Name} = {Value:0.###} {Unit} (budget {(Kind == BudgetKind.AtMost ? "≤" : "≥")} {Budget:0.###}, fails at {(Kind == BudgetKind.AtMost ? ">" : "≤")} {HardLimit:0.###}, class A)");
}

/// <summary>
/// A measured number shown in the report without a budget of its own (class A): context for a budget, never a verdict
/// (for example the B-01 addition on frames with events, DL-061). Summarize-Perf.ps1 lists these rows apart.
/// </summary>
internal sealed record ReportRow(string Name, double Value, string Unit, string? Note = null)
{
    public JsonObject ToJson() => new()
    {
        ["name"] = Name,
        ["value"] = PerfReport.Num(Value),
        ["unit"] = Unit,
        ["class"] = PerfReport.MeasurementClass,
        ["note"] = Note,
    };

    /// <summary>Count, mean, p50, p99 and max of <paramref name="s"/> as rows named "<paramref name="what"/>: …".</summary>
    public static IEnumerable<ReportRow> Of(string what, Stats s, string unit, string? note = null) =>
    [
        new(what + ": count", s.Count, "frames", note),
        new(what + ": mean", s.Mean, unit),
        new(what + ": p50", s.P50, unit),
        new(what + ": p99", s.P99, unit),
        new(what + ": max", s.Max, unit),
    ];
}

/// <summary>
/// Order statistics of a sample of measured values (nearest-rank percentiles: the value at rank ⌈p·n⌉ of the sorted
/// sample). The sample is sorted in place.
/// </summary>
internal readonly record struct Stats(int Count, double Mean, double P50, double P90, double P99, double Max)
{
    public static Stats Of(float[] values, int count)
    {
        if (count <= 0) return new Stats(0, double.NaN, double.NaN, double.NaN, double.NaN, double.NaN);
        double sum = 0;
        for (int i = 0; i < count; i++) sum += values[i];
        Array.Sort(values, 0, count);
        return new Stats(count, sum / count, Rank(values, count, 0.50), Rank(values, count, 0.90), Rank(values, count, 0.99), values[count - 1]);
    }

    public static Stats Of(List<float> values)
    {
        var a = values.ToArray();
        return Of(a, a.Length);
    }

    private static double Rank(float[] sorted, int n, double p) => sorted[Math.Clamp((int)Math.Ceiling(p * n) - 1, 0, n - 1)];

    public JsonObject ToJson(string unit) => new()
    {
        ["unit"] = unit,
        ["count"] = Count,
        ["mean"] = PerfReport.Num(Mean),
        ["p50"] = PerfReport.Num(P50),
        ["p90"] = PerfReport.Num(P90),
        ["p99"] = PerfReport.Num(P99),
        ["max"] = PerfReport.Num(Max),
        ["class"] = "A",
    };
}

/// <summary>
/// The machine and its load at the moment of a measurement. The system-wide CPU load (Win32_Processor.LoadPercentage) is
/// not readable from the test process without WMI or a new system call; it is sampled by
/// <c>tools/racecontrol/Summarize-Perf.ps1 -Run</c> around the test run. Here: the other dotnet and testhost processes
/// (parallel builds and test runs, DL-028) and the CPU time of this process during the measurement.
/// </summary>
internal sealed class PerfEnvironment
{
    private readonly long _start = Stopwatch.GetTimestamp();
    private readonly TimeSpan _cpuStart = Process.GetCurrentProcess().TotalProcessorTime;

    public PerfEnvironment()
    {
        DotnetProcesses = Count("dotnet");
        TesthostProcesses = Count("testhost");
        StartedUtc = DateTime.UtcNow;
    }

    public DateTime StartedUtc { get; }
    public int DotnetProcesses { get; }
    public int TesthostProcesses { get; }

    private static int Count(string name)
    {
        var found = Process.GetProcessesByName(name);
        foreach (var p in found) p.Dispose();
        return found.Length;
    }

    /// <summary>The conditions block of a budget section, closed now (wall time and this process's CPU share).</summary>
    public JsonObject Close()
    {
        double wall = (Stopwatch.GetTimestamp() - _start) / (double)Stopwatch.Frequency;
        double cpu = (Process.GetCurrentProcess().TotalProcessorTime - _cpuStart).TotalSeconds;
        return new JsonObject
        {
            ["startedUtc"] = StartedUtc.ToString("o", CultureInfo.InvariantCulture),
            ["wallSeconds"] = Math.Round(wall, 2),
            ["testProcessCpuSeconds"] = Math.Round(cpu, 2),
            ["testProcessCoresBusy"] = wall > 0 ? PerfReport.Num(cpu / wall, 2) : null,
            ["dotnetProcessesAtStart"] = DotnetProcesses,
            ["testhostProcessesAtStart"] = TesthostProcesses,
            // Filled in by Summarize-Perf.ps1 -Run from Win32_Processor.LoadPercentage samples taken during this section.
            ["systemCpuLoadPercent"] = "not readable in-process: Summarize-Perf.ps1 -Run samples Win32_Processor.LoadPercentage during the run and writes it here",
        };
    }
}

/// <summary>
/// PERF-01: the class A summary <c>TestResults/racecontrol-perf.json</c> next to the test assembly (as <c>perf.json</c> of
/// phase 2). Each test writes its budget section (B-01 … B-16) and keeps the others, then asserts the hard limits; the
/// numbers are written before the assertion, so a failing run still leaves them in the file.
/// <c>tools/racecontrol/Summarize-Perf.ps1</c> reads the file and prints the exact comparison with the budgets.
/// </summary>
internal static class PerfReport
{
    public const string MeasurementClass = "A";
    private static readonly object s_gate = new();

    public static string FilePath { get; } = Path.Combine(AppContext.BaseDirectory, "TestResults", "racecontrol-perf.json");

    /// <summary>
    /// Sections no test writes any more, removed from the file on the next write so a summary never shows a stale number
    /// of an earlier build: "B-03/micro" (before DL-061 the parts of a write; now section B-03 itself and B-03/wake-up).
    /// </summary>
    private static readonly string[] s_retiredSections = ["B-03/micro"];

    /// <summary>Section of B-03 by its original definition (TryWrite with the wake-up, SC-14), kept as history (DL-061).</summary>
    public const string OriginalB03Section = "B-03-original";

    /// <summary>A JSON number rounded to <paramref name="digits"/>, or null when the value is not finite (JSON has no NaN).</summary>
    public static JsonNode? Num(double value, int digits = 4) => double.IsFinite(value) ? JsonValue.Create(Math.Round(value, digits)) : null;

    /// <summary>
    /// Writes (replaces) the section of <paramref name="budgetId"/>: its metrics with budget, hard limit and verdicts,
    /// the conditions, extra measured details and notes. Values are rounded to 4 decimals. <paramref name="reportRows"/>:
    /// numbers shown without a budget (<see cref="ReportRow"/>). <paramref name="supersededBy"/>: the decision that
    /// replaced this definition of the budget — the section is history, asserted nowhere, and Summarize-Perf.ps1 shows it
    /// apart without counting it in its exit code.
    /// </summary>
    public static void Write(string budgetId, string testId, string title, IReadOnlyList<PerfMetric> metrics, JsonObject conditions,
        JsonObject? details = null, IEnumerable<string>? notes = null, string? gate = null,
        IEnumerable<ReportRow>? reportRows = null, string? supersededBy = null)
    {
        details ??= new JsonObject();
        details["class"] ??= MeasurementClass; // every number under details is a class A measurement of this run
        var section = new JsonObject
        {
            ["budget"] = budgetId,
            ["title"] = title,
            ["test"] = testId,
            ["class"] = MeasurementClass,
            ["metrics"] = new JsonArray(metrics.Select(m => (JsonNode)new JsonObject
            {
                ["name"] = m.Name,
                ["value"] = Num(m.Value),
                ["unit"] = m.Unit,
                ["comparison"] = m.Kind == BudgetKind.AtMost ? "<=" : ">=",
                ["budget"] = m.Budget,
                ["hardLimit"] = Num(m.HardLimit),
                ["inBudget"] = m.InBudget,
                ["overHardLimit"] = m.OverHardLimit,
                ["class"] = MeasurementClass,
                ["note"] = m.Note,
            }).ToArray()),
            ["reportOnly"] = new JsonArray((reportRows ?? Array.Empty<ReportRow>()).Select(r => (JsonNode)r.ToJson()).ToArray()),
            ["gate"] = gate,
            ["supersededBy"] = supersededBy,
            ["conditions"] = conditions,
            ["details"] = details,
            ["notes"] = new JsonArray((notes ?? Array.Empty<string>()).Select(n => (JsonNode)JsonValue.Create(n)!).ToArray()),
        };

        lock (s_gate)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            JsonObject root;
            try
            {
                root = File.Exists(FilePath) ? JsonNode.Parse(File.ReadAllText(FilePath)) as JsonObject ?? new JsonObject() : new JsonObject();
            }
            catch (JsonException)
            {
                root = new JsonObject(); // a broken file from an interrupted run is replaced
            }
            root["schema"] = 1;
            root["measurementClass"] = MeasurementClass;
            root["about"] = "PERF-01: class A (11 §5) — accelerated simulator tests on this machine; not a real-time soak (class B) and not live iRacing (class C). " +
                            "A test fails only on a violation of >= 50 % (12 §7); the exact comparison with the budget is inBudget.";
            root["machine"] = Machine();
            root["updatedUtc"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
            if (root["budgets"] is not JsonObject budgets)
            {
                budgets = new JsonObject();
                root["budgets"] = budgets;
            }
            foreach (var retired in s_retiredSections) budgets.Remove(retired);
            budgets[budgetId] = section;
            File.WriteAllText(FilePath, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        }
    }

    /// <summary>Fails when a metric reaches its hard limit; the message lists every metric with its numbers.</summary>
    public static void AssertHardLimits(string budgetId, IReadOnlyList<PerfMetric> metrics)
    {
        var over = metrics.Where(m => m.OverHardLimit).ToList();
        Assert.True(over.Count == 0,
            $"{budgetId}: violation of >= 50 % of the budget (class A, {FilePath}):\n" + string.Join("\n", over.Select(m => "  " + m.Describe()))
            + "\nall metrics:\n" + string.Join("\n", metrics.Select(m => "  " + m.Describe())));
    }

    private static JsonObject Machine() => new()
    {
        ["processorCount"] = Environment.ProcessorCount,
        ["cpu"] = Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER"),
        ["os"] = Environment.OSVersion.VersionString,
        ["runtime"] = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
        ["stopwatchFrequencyHz"] = Stopwatch.Frequency,
        ["serverGc"] = System.Runtime.GCSettings.IsServerGC,
        ["build"] =
#if DEBUG
            "Debug",
#else
            "Release",
#endif
    };
}
