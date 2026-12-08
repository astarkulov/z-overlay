<#
.SYNOPSIS
  PERF-01: summary of the class A measurements of Race Control (TestResults/racecontrol-perf.json, written by
  tests/ApexHUD.Tests/RaceControl/Performance) - every measured number against its budget of
  docs/race-control/11-PERFORMANCE-ARCHITECTURE.md section 2, compared exactly.

.DESCRIPTION
  The tests fail only on a violation of 50 % or more (12 section 7, noisy CI machines). This script makes the exact
  comparison and prints one row per metric:

    IN BUDGET       measured value within the budget
    OVER BUDGET     outside the budget by less than 50 % (the test passed)
    VIOLATION       outside the budget by 50 % or more (the test failed)
    NOT RUN         a required budget section (B-01, B-02, B-03, B-04, B-07, B-16) is not in the file

  Every number in the file is class A (11 section 5): accelerated simulator tests on this machine. Class B (real-time
  soak) and class C (live iRacing) are never in this file and are not implied by it.

  With -Run the script first runs the performance tests (dotnet test, filter RaceControl.Performance; with -All the
  whole test project, one full run) and samples the machine load before, during (every -SampleSeconds) and after:
  Win32_Processor.LoadPercentage (average over processors) and the number of dotnet and testhost processes. The test
  process cannot read the system-wide load itself (no WMI, no new system call in tests), so after the run the script
  writes the samples that fall into each section's measurement (conditions.startedUtc + wallSeconds, and the SC-14 run
  of conditions.sc14Run) into conditions.systemCpuLoadPercent of that section in racecontrol-perf.json, together with
  the last sample before it. Running ApexHUD, the capture harnesses or iRacing is never part of this script.

  A section may carry "gate": the state of its xunit gate when it is not the plain fail-on->=50 % test. The verdict
  rows still come from the numbers.

  A section may carry "reportOnly": measured numbers without a budget of their own (class A; for example the B-01
  addition on frames with events, DL-061). They are listed in a separate table and decide nothing.

  A section with "supersededBy" is history: a budget by a definition that a decision replaced (B-03-original: TryWrite
  with the wake-up on SC-14, replaced by DL-061). It is listed in its own table, with the verdict by the original
  budget (FAILED or PASSED, marked as history), and is not counted in the exit code: the exit code follows the budgets
  in force (11 section 2).

  Exit code: 0 - all required sections present and every metric of the budgets in force in budget; 1 - such a metric
  outside its budget or a required section missing; 2 - the file is missing or unreadable.

  The script is plain ASCII and reads the JSON as UTF-8, so Windows PowerShell 5.1 does not garble it.

.EXAMPLE
  powershell -NoProfile -ExecutionPolicy Bypass -File tools/racecontrol/Summarize-Perf.ps1
  powershell -NoProfile -ExecutionPolicy Bypass -File tools/racecontrol/Summarize-Perf.ps1 -Run -Out C:\temp\perf.md
  powershell -NoProfile -ExecutionPolicy Bypass -File tools/racecontrol/Summarize-Perf.ps1 -Run -All
  (-ExecutionPolicy Bypass applies to this one process only; it does not change the machine's policy.)
#>
param(
    [string]$Path = "",
    [string]$Configuration = "Release",
    [switch]$Run,
    [switch]$All,
    [int]$SampleSeconds = 2,
    [string]$Out = ""
)

$ErrorActionPreference = "Stop"
$root = Resolve-Path (Join-Path $PSScriptRoot "../..")
$inv = [System.Globalization.CultureInfo]::InvariantCulture
$required = @("B-01", "B-02", "B-03", "B-04", "B-07", "B-16")
# History sections expected next to them (shown as NOT RUN (history) when absent; never counted in the exit code).
$expectedHistory = @("B-03-original")
if ($Path -eq "") {
    $Path = Join-Path $root ("tests/ApexHUD.Tests/bin/" + $Configuration + "/net10.0-windows/TestResults/racecontrol-perf.json")
}

function Format-Num($v) {
    if ($null -eq $v) { return "-" }
    return [string]::Format($inv, "{0:0.###}", [double]$v)
}

function Get-Load([string]$when) {
    $load = $null
    try {
        $load = (Get-CimInstance -ClassName Win32_Processor | Measure-Object -Property LoadPercentage -Average).Average
    } catch {
        $load = $null
    }
    $dotnet = @(Get-Process -Name dotnet -ErrorAction SilentlyContinue).Count
    $testhost = @(Get-Process -Name testhost -ErrorAction SilentlyContinue).Count
    $now = [DateTime]::UtcNow
    return [pscustomobject]@{ When = $when; CpuLoadPercent = $load; Dotnet = $dotnet; Testhost = $testhost; Utc = $now.ToString("o", $inv); At = $now }
}

function ConvertTo-Utc($v) {
    if ($null -eq $v) { return $null }
    if ($v -is [DateTime]) { return $v.ToUniversalTime() }
    return [DateTime]::Parse([string]$v, $inv, [System.Globalization.DateTimeStyles]::RoundtripKind).ToUniversalTime()
}

# The load samples of one measurement window: those inside it and the last one before it.
function Get-WindowLoad($startedUtc, $wallSeconds, $samples) {
    $start = ConvertTo-Utc $startedUtc
    if ($null -eq $start -or $null -eq $wallSeconds) { return $null }
    $end = $start.AddSeconds([double]$wallSeconds)
    $picked = @($samples | Where-Object { $null -ne $_.CpuLoadPercent -and $_.At -ge $start -and $_.At -le $end })
    $before = @($samples | Where-Object { $null -ne $_.CpuLoadPercent -and $_.At -lt $start } | Sort-Object At | Select-Object -Last 1)
    $all = @($before + $picked)
    if ($all.Count -eq 0) { return $null }
    $values = @($all | ForEach-Object { [double]$_.CpuLoadPercent })
    $stat = $values | Measure-Object -Minimum -Maximum -Average
    return [pscustomobject]@{
        source = "Win32_Processor.LoadPercentage (average over processors), sampled by Summarize-Perf.ps1 -Run every $SampleSeconds s"
        samplesInWindow = $picked.Count
        lastSampleBefore = if ($before.Count -gt 0) { [double]$before[0].CpuLoadPercent } else { $null }
        min = $stat.Minimum
        mean = [Math]::Round($stat.Average, 1)
        max = $stat.Maximum
        maxDotnetProcesses = ($all | Measure-Object -Property Dotnet -Maximum).Maximum
        maxTesthostProcesses = ($all | Measure-Object -Property Testhost -Maximum).Maximum
        class = "A"
    }
}

$lines = New-Object System.Collections.Generic.List[string]
$loads = @()
$samples = New-Object System.Collections.Generic.List[object]
if ($Run) {
    $first = Get-Load "before the test run"
    $loads += $first
    $samples.Add($first)
    $testProject = Join-Path $root "tests/ApexHUD.Tests"
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = "dotnet"
    $psi.Arguments = "test `"$testProject`" -c $Configuration"
    if (-not $All) { $psi.Arguments += " --filter `"FullyQualifiedName~ApexHUD.Tests.RaceControl.Performance`"" }
    $psi.UseShellExecute = $false # same console: the test output is shown as it comes
    $proc = [System.Diagnostics.Process]::Start($psi)
    while (-not $proc.WaitForExit([Math]::Max(1, $SampleSeconds) * 1000)) {
        $samples.Add((Get-Load "during the test run"))
    }
    $proc.WaitForExit()
    $testExit = $proc.ExitCode
    $last = Get-Load "after the test run"
    $loads += $last
    $samples.Add($last)
    $during = @($samples | Where-Object { $_.When -eq "during the test run" -and $null -ne $_.CpuLoadPercent } | ForEach-Object { [double]$_.CpuLoadPercent })
    if ($during.Count -gt 0) {
        $d = $during | Measure-Object -Minimum -Maximum -Average
        $lines.Add([string]::Format($inv, "Load during the test run: {0} samples every {1} s, Win32_Processor.LoadPercentage min {2} %, mean {3:0.0} %, max {4} %", $during.Count, $SampleSeconds, $d.Minimum, $d.Average, $d.Maximum))
    }
    $lines.Add("dotnet test exit code: $testExit")
}

if (-not (Test-Path $Path)) {
    Write-Output "racecontrol-perf.json not found: $Path"
    exit 2
}
try {
    $json = [System.IO.File]::ReadAllText($Path, [System.Text.Encoding]::UTF8) | ConvertFrom-Json
} catch {
    Write-Output "racecontrol-perf.json is not readable: $($_.Exception.Message)"
    exit 2
}

if ($Run -and $null -ne $json.budgets) {
    # The system load of each measurement, written next to its numbers (the test process cannot read it).
    foreach ($p in $json.budgets.PSObject.Properties) {
        $c = $p.Value.conditions
        if ($null -eq $c) { continue }
        $w = Get-WindowLoad $c.startedUtc $c.wallSeconds $samples
        if ($null -ne $w) { $c | Add-Member -NotePropertyName systemCpuLoadPercent -NotePropertyValue $w -Force }
        $sc = $c.sc14Run
        if ($null -ne $sc) {
            $ws = Get-WindowLoad $sc.startedUtc $sc.wallSeconds $samples
            if ($null -ne $ws) { $sc | Add-Member -NotePropertyName systemCpuLoadPercent -NotePropertyValue $ws -Force }
        }
    }
    $json | Add-Member -NotePropertyName systemLoadDuringLastRun -NotePropertyValue ([pscustomobject]@{
        source = "Summarize-Perf.ps1 -Run"; all = [bool]$All; sampleSeconds = $SampleSeconds
        samples = @($samples | ForEach-Object { [pscustomobject]@{ utc = $_.Utc; cpuLoadPercent = $_.CpuLoadPercent; dotnet = $_.Dotnet; testhost = $_.Testhost } })
        class = "A"
    }) -Force
    [System.IO.File]::WriteAllText($Path, ($json | ConvertTo-Json -Depth 32), (New-Object System.Text.UTF8Encoding($false)))
}

$lines.Add("# Race Control performance, class A (PERF-01)")
$lines.Add("")
$lines.Add("File: $Path")
$lines.Add("Updated (UTC): $($json.updatedUtc); measurement class: $($json.measurementClass)")
$m = $json.machine
$lines.Add("Machine: $($m.processorCount) logical processors; $($m.cpu); $($m.os); $($m.runtime); build $($m.build); Stopwatch $($m.stopwatchFrequencyHz) Hz")
foreach ($l in $loads) {
    $lines.Add("Load $($l.When): Win32_Processor.LoadPercentage $(Format-Num $l.CpuLoadPercent) %, dotnet processes $($l.Dotnet), testhost processes $($l.Testhost) ($($l.Utc))")
}
$lines.Add("")
$lines.Add("| Budget | Metric | Measured | Unit | Budget | Fails at | Class | Verdict |")
$lines.Add("|---|---|---|---|---|---|---|---|")

$outside = 0
$names = @()
if ($null -ne $json.budgets) { $names = @($json.budgets.PSObject.Properties | ForEach-Object { $_.Name } | Sort-Object) }
$current = @($names | Where-Object { $null -eq $json.budgets.$_.supersededBy })
$history = @($names | Where-Object { $null -ne $json.budgets.$_.supersededBy })
foreach ($id in $required) {
    if ($current -notcontains $id) {
        $lines.Add("| $id | - | - | - | - | - | A | NOT RUN |")
        $outside++
    }
}
foreach ($id in $current) {
    $section = $json.budgets.$id
    foreach ($metric in $section.metrics) {
        $cmp = $metric.comparison
        $failCmp = if ($cmp -eq "<=") { ">" } else { "<=" }
        if ($metric.inBudget) {
            $verdict = "IN BUDGET"
        } elseif ($metric.overHardLimit) {
            $verdict = "VIOLATION (>= 50 %)"
            $outside++
        } else {
            $verdict = "OVER BUDGET (< 50 %)"
            $outside++
        }
        $lines.Add("| $id | $($metric.name) | $(Format-Num $metric.value) | $($metric.unit) | $cmp $(Format-Num $metric.budget) | $failCmp $(Format-Num $metric.hardLimit) | $($metric.class) | $verdict |")
    }
}
$lines.Add("")

# Measured numbers without a budget of their own: context, never a verdict.
$reportRows = @()
foreach ($id in $current) {
    foreach ($r in @($json.budgets.$id.reportOnly)) {
        if ($null -ne $r) { $reportRows += [pscustomobject]@{ Id = $id; Row = $r } }
    }
}
if ($reportRows.Count -gt 0) {
    $lines.Add("Report only (no budget of their own; not counted in the exit code):")
    $lines.Add("")
    $lines.Add("| Section | Number | Measured | Unit | Class |")
    $lines.Add("|---|---|---|---|---|")
    foreach ($x in $reportRows) {
        $lines.Add("| $($x.Id) | $($x.Row.name) | $(Format-Num $x.Row.value) | $($x.Row.unit) | $($x.Row.class) |")
    }
    $lines.Add("")
}

# History: budgets by a definition a decision replaced. Verdict by the original budget; not counted in the exit code.
$missingHistory = @($expectedHistory | Where-Object { $history -notcontains $_ })
if ($history.Count -gt 0 -or $missingHistory.Count -gt 0) {
    $lines.Add("History (superseded definitions; verdict by the original budget; not counted in the exit code):")
    $lines.Add("")
    $lines.Add("| Section | Metric | Measured | Unit | Original budget | Class | Status (history) |")
    $lines.Add("|---|---|---|---|---|---|---|")
    foreach ($id in $missingHistory) { $lines.Add("| $id | - | - | - | - | A | NOT RUN (history) |") }
    foreach ($id in $history) {
        $section = $json.budgets.$id
        foreach ($metric in $section.metrics) {
            $status = if ($metric.inBudget) { "PASSED (history)" } else { "FAILED (history)" }
            $lines.Add("| $id | $($metric.name) | $(Format-Num $metric.value) | $($metric.unit) | $($metric.comparison) $(Format-Num $metric.budget) | $($metric.class) | $status, superseded by $($section.supersededBy) |")
        }
        foreach ($r in @($section.reportOnly)) {
            if ($null -ne $r) { $lines.Add("| $id | $($r.name) | $(Format-Num $r.value) | $($r.unit) | - | $($r.class) | report only |") }
        }
    }
    $lines.Add("")
}
foreach ($id in $names) {
    $c = $json.budgets.$id.conditions
    $sc = $c.sc14Run
    $text = "$id ($($json.budgets.$id.test)): started $($c.startedUtc), dotnet processes $($c.dotnetProcessesAtStart), testhost $($c.testhostProcessesAtStart)"
    $l = $c.systemCpuLoadPercent
    if ($null -ne $l -and $null -ne $l.mean) { $text += "; system CPU load $(Format-Num $l.min)-$(Format-Num $l.max) % (mean $(Format-Num $l.mean) %, $($l.samplesInWindow) samples in the window + last before)" }
    if ($null -ne $sc) {
        $text += "; SC-14 run: $($sc.simulatedSeconds) s simulated in $($sc.telemetryLoopWallSeconds) s ($($sc.timesRealTime)x real time), $($sc.cars) cars"
        $ls = $sc.systemCpuLoadPercent
        if ($null -ne $ls -and $null -ne $ls.mean) { $text += ", system CPU load during it $(Format-Num $ls.min)-$(Format-Num $ls.max) % (mean $(Format-Num $ls.mean) %)" }
    }
    $lines.Add($text)
    if ($null -ne $json.budgets.$id.gate) { $lines.Add("  gate of $($id): $($json.budgets.$id.gate)") }
}
$lines.Add("")
$lines.Add("Class A only: accelerated simulator tests. Not a real-time soak (class B), not live iRacing (class C).")

$text = [string]::Join([Environment]::NewLine, $lines)
Write-Output $text
if ($Out -ne "") {
    [System.IO.File]::WriteAllText($Out, $text, (New-Object System.Text.UTF8Encoding($false)))
}
if ($outside -gt 0) { exit 1 }
exit 0
