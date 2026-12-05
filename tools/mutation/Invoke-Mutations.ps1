<#
.SYNOPSIS
  Minimal mutation testing for ApexHUD (no external tools): each mutation replaces one exact snippet in a source
  file, runs the given test filter, and restores the file. A mutation that leaves all selected tests green
  "survived" - the tests would not have caught that bug.

.DESCRIPTION
  Verdicts come from the test results file (TRX), not from console text, so they do not depend on the display
  language of the .NET SDK (a localized SDK prints no "Failed"), and a filter that selects no test is not
  mistaken for a surviving mutation (dotnet test exits with 0 when nothing matches):

    KILLED         at least one selected test failed (or the run aborted) with the mutation in place
    SURVIVED       the selected tests ran and all passed with the mutation in place
    INVALID        proves nothing: the snippet is not in the file exactly once, the filter selects no test,
                   or the filter already fails without the mutation (baseline)
    COMPILE_ERROR  the mutated code does not compile
    ERROR          no test results and no compile error (for example a locked output file): run again

  Only KILLED and SURVIVED count towards the score. Before any mutation, every distinct filter runs once on the
  unmodified sources (the baseline). The script is plain ASCII and reads the set as UTF-8, so Windows PowerShell
  5.1 does not garble non-ASCII snippets.

.EXAMPLE
  powershell -NoProfile -ExecutionPolicy Bypass -File tools/mutation/Invoke-Mutations.ps1 -Set tools/mutation/stage1.json -Report tools/mutation/stage1-result.json
  (-ExecutionPolicy Bypass applies to this one process only; it does not change the machine's policy.)
#>
param(
    [Parameter(Mandatory = $true)][string]$Set,
    [string]$Configuration = "Release",
    [string]$Report = ""
)

$ErrorActionPreference = "Continue" # dotnet writes to stderr; verdicts come from the TRX files
$root = Resolve-Path (Join-Path $PSScriptRoot "../..")
$testProject = Join-Path $root "tests/ApexHUD.Tests"
function Resolve-Arg([string]$path) { if ([System.IO.Path]::IsPathRooted($path)) { $path } else { Join-Path $root $path } }
# UTF-8 explicitly: Windows PowerShell 5.1 reads a BOM-less file with Get-Content as ANSI
$mutations = [System.IO.File]::ReadAllText((Resolve-Arg $Set), [System.Text.Encoding]::UTF8) | ConvertFrom-Json
$trxDir = Join-Path ([System.IO.Path]::GetTempPath()) ("apexhud-mutations-" + [guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Path $trxDir | Out-Null
$results = @()

function Invoke-Tests([string]$filter) {
    $name = [guid]::NewGuid().ToString("N") + ".trx"
    $out = & dotnet test $testProject -c $Configuration --filter $filter --logger "trx;LogFileName=$name" --results-directory $trxDir 2>&1 | Out-String
    $exit = $LASTEXITCODE
    $trx = Join-Path $trxDir $name
    $total = 0; $failed = 0
    if (Test-Path $trx) {
        [xml]$x = [System.IO.File]::ReadAllText($trx, [System.Text.Encoding]::UTF8)
        $c = $x.TestRun.ResultSummary.Counters
        $total = [int]$c.total
        $failed = [int]$c.failed + [int]$c.error + [int]$c.timeout + [int]$c.aborted
    }
    [pscustomobject]@{ Exit = $exit; Total = $total; Failed = $failed; CompileError = ($out -match "error CS\d{4}") }
}

function Add-Result($m, [string]$status, [string]$detail, $run) {
    $script:results += [pscustomobject]@{
        id = $m.id; status = $status; detail = $detail
        tests = if ($run) { $run.Total } else { $null }
        failed = if ($run) { $run.Failed } else { $null }
    }
    Write-Host ("{0,-40} {1,-13} {2}" -f $m.id, $status, $(if ($run) { "tests $($run.Total), failed $($run.Failed)" } else { $detail }))
}

try {
    # Baseline: each filter on the unmodified sources. A red or empty baseline makes its mutations prove nothing.
    $baseline = @{}
    foreach ($filter in ($mutations | ForEach-Object { $_.tests } | Sort-Object -Unique)) {
        $baseline[$filter] = Invoke-Tests $filter
        $b = $baseline[$filter]
        Write-Host ("baseline  tests {0,4}, failed {1}, exit {2}  {3}" -f $b.Total, $b.Failed, $b.Exit, $filter)
    }
    Write-Host ""

    foreach ($m in $mutations) {
        $b = $baseline[$m.tests]
        if ($b.CompileError) { Add-Result $m "INVALID" "the unmodified sources do not compile" $null; continue }
        if ($b.Total -le 0) { Add-Result $m "INVALID" "the filter selects no test" $null; continue }
        if ($b.Failed -ne 0 -or $b.Exit -ne 0) { Add-Result $m "INVALID" "the filter fails without the mutation" $null; continue }

        $file = Join-Path $root $m.file
        $bytes = [System.IO.File]::ReadAllBytes($file)
        # Written back with the encoding it had (ReadAllText drops a UTF-8 BOM; restoring without it would be a change)
        $hasBom = $bytes.Length -ge 3 -and $bytes[0] -eq 0xEF -and $bytes[1] -eq 0xBB -and $bytes[2] -eq 0xBF
        $encoding = [System.Text.UTF8Encoding]::new($hasBom)
        $original = [System.IO.File]::ReadAllText($file, [System.Text.Encoding]::UTF8)
        # Snippets are written with \n; match the file's own line endings
        $nl = if ($original.Contains("`r`n")) { "`r`n" } else { "`n" }
        $find = $m.find.Replace("`r`n", "`n").Replace("`n", $nl)
        $replace = $m.replace.Replace("`r`n", "`n").Replace("`n", $nl)
        $count = ([regex]::Matches($original, [regex]::Escape($find))).Count
        if ($count -ne 1) { Add-Result $m "INVALID" "snippet found $count times" $null; continue }

        try {
            [System.IO.File]::WriteAllText($file, $original.Replace($find, $replace), $encoding)
            $r = Invoke-Tests $m.tests
        }
        finally {
            [System.IO.File]::WriteAllText($file, $original, $encoding)
            if (-not [System.Linq.Enumerable]::SequenceEqual([byte[]][System.IO.File]::ReadAllBytes($file), [byte[]]$bytes)) {
                throw "Restoring $($m.file) failed: compare it with git before doing anything else"
            }
        }
        if ($r.CompileError) { Add-Result $m "COMPILE_ERROR" $m.description $r }
        elseif ($r.Total -gt 0 -and ($r.Failed -gt 0 -or $r.Exit -ne 0)) { Add-Result $m "KILLED" $m.description $r }
        elseif ($r.Total -gt 0) { Add-Result $m "SURVIVED" $m.description $r }
        else { Add-Result $m "ERROR" "no test results (exit $($r.Exit)): run again" $r }
    }
}
finally {
    Remove-Item -Recurse -Force $trxDir -ErrorAction SilentlyContinue
}

$killed = @($results | Where-Object status -eq "KILLED").Count
$valid = @($results | Where-Object { $_.status -in "KILLED", "SURVIVED" }).Count
Write-Host ""
Write-Host "Mutation score: $killed / $valid killed ($(@($results).Count) mutations in the set)"
if ($Report) {
    [System.IO.File]::WriteAllText((Resolve-Arg $Report), (ConvertTo-Json -InputObject @($results) -Depth 3), [System.Text.UTF8Encoding]::new($false))
}
$results | Format-Table -AutoSize
