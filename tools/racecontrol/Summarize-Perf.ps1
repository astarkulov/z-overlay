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

  With -Run the script first runs the performance tests (dotnet test, filter RaceControl.Performance) and samples the
  machine load before and after: Win32_Processor.LoadPercentage (average over processors) and the number of dotnet and
  testhost processes. The test process cannot read the system-wide load itself (no WMI, no new system call in tests).
  Running ApexHUD, the capture harnesses or iRacing is never part of this script.

  Exit code: 0 - all required sections present and every metric in budget; 1 - a metric outside its budget or a
  required section missing; 2 - the file is missing or unreadable.

  The script is plain ASCII and reads the JSON as UTF-8, so Windows PowerShell 5.1 does not garble it.

.EXAMPLE
  powershell -NoProfile -ExecutionPolicy Bypass -File tools/racecontrol/Summarize-Perf.ps1
  powershell -NoProfile -ExecutionPolicy Bypass -File tools/racecontrol/Summarize-Perf.ps1 -Run -Out C:\temp\perf.md
  (-ExecutionPolicy Bypass applies to this one process only; it does not change the machine's policy.)
#>
param(
    [string]$Path = "",
    [string]$Configuration = "Release",
    [switch]$Run,
    [string]$Out = ""
)

$ErrorActionPreference = "Stop"
$root = Resolve-Path (Join-Path $PSScriptRoot "../..")
$inv = [System.Globalization.CultureInfo]::InvariantCulture
$required = @("B-01", "B-02", "B-03", "B-04", "B-07", "B-16")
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
    return [pscustomobject]@{ When = $when; CpuLoadPercent = $load; Dotnet = $dotnet; Testhost = $testhost; Utc = [DateTime]::UtcNow.ToString("o", $inv) }
}

$lines = New-Object System.Collections.Generic.List[string]
$loads = @()
if ($Run) {
    $loads += Get-Load "before the test run"
    $testProject = Join-Path $root "tests/ApexHUD.Tests"
    $ErrorActionPreference = "Continue" # dotnet writes to stderr
    & dotnet test $testProject -c $Configuration --filter "FullyQualifiedName~ApexHUD.Tests.RaceControl.Performance" | Out-Host
    $testExit = $LASTEXITCODE
    $ErrorActionPreference = "Stop"
    $loads += Get-Load "after the test run"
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
foreach ($id in $required) {
    if ($names -notcontains $id) {
        $lines.Add("| $id | - | - | - | - | - | A | NOT RUN |")
        $outside++
    }
}
foreach ($id in $names) {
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
foreach ($id in $names) {
    $c = $json.budgets.$id.conditions
    $sc = $c.sc14Run
    $text = "$id ($($json.budgets.$id.test)): started $($c.startedUtc), dotnet processes $($c.dotnetProcessesAtStart), testhost $($c.testhostProcessesAtStart)"
    if ($null -ne $sc) { $text += "; SC-14 run: $($sc.simulatedSeconds) s simulated in $($sc.telemetryLoopWallSeconds) s ($($sc.timesRealTime)x real time), $($sc.cars) cars" }
    $lines.Add($text)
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
