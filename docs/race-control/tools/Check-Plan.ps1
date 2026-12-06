<#
.SYNOPSIS
  One gate for the phase 3 plan: New-Backlog, Test-Workflow and Verify-Oracles, with an exit code you can trust.

.DESCRIPTION
  Runs each validator as a child process and checks its exit code. The full output goes to a log file;
  the console gets one line per validator and a last line "PLAN CHECK OK" or "PLAN CHECK FAILED".
  Exit code: 0 only if every validator exited 0.

  Use it as the last command before a commit, without a pipe:
    powershell -NoProfile -ExecutionPolicy Bypass -File docs/race-control/tools/Check-Plan.ps1 && git commit ...
  A pipe such as "| tail -1" makes the shell report the exit code of tail, not of the check, unless the shell
  has pipefail. The console output is short so it does not need a pipe; if it is piped anyway, the last line
  still says FAILED.

  -SelfTest is the negative control (DL-027): it breaks copies of workflow.json and 07 in a temporary folder
  and proves that the gate exits non-zero for each, also when called through a PowerShell pipeline and
  through a bash pipeline with pipefail. It also proves the documented trap: a bash pipeline without pipefail
  returns 0, while the last printed line still says FAILED. The real plan files are never modified by -SelfTest.

.PARAMETER WorkflowPath
  workflow.json to check (default: the plan's own).
.PARAMETER DocPath
  07-STRATEGY-MATHEMATICS.md for Verify-Oracles (default: the plan's own).
.PARAMETER BacklogOutPath
  Where New-Backlog writes 14 (default: the plan's own 14). Self-test writes to a temporary file.
#>
param(
    [string]$WorkflowPath = (Join-Path $PSScriptRoot '..\workflow.json'),
    [string]$DocPath = (Join-Path $PSScriptRoot '..\07-STRATEGY-MATHEMATICS.md'),
    [string]$BacklogOutPath = (Join-Path $PSScriptRoot '..\14-IMPLEMENTATION-BACKLOG.md'),
    [string]$LogPath = (Join-Path ([IO.Path]::GetTempPath()) 'apexhud-plan-check.log'),
    [switch]$SelfTest
)

$ErrorActionPreference = 'Stop'
$ps = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'

function Invoke-Validator([string]$Name, [string[]]$ScriptArgs) {
    # Under 'Stop', PowerShell 5.1 turns the child's stderr (2>&1) into a terminating NativeCommandError and the
    # gate would die before it prints FAILED. Here the exit code is the only verdict, so stderr is just log text.
    $ErrorActionPreference = 'Continue'
    $out =& $ps -NoProfile -ExecutionPolicy Bypass -File @ScriptArgs 2>&1 | Out-String
    $code = $LASTEXITCODE
    Add-Content -Path $LogPath -Encoding UTF8 -Value ("===== $Name (exit $code)`r`n" + $out)
    return [pscustomobject]@{ Name = $Name; Exit = $code }
}

function Invoke-Gate {
    Set-Content -Path $LogPath -Encoding UTF8 -Value "plan check $(Get-Date -Format s)"
    $results = @(
        Invoke-Validator 'New-Backlog' @((Join-Path $PSScriptRoot 'New-Backlog.ps1'), '-WorkflowPath', $WorkflowPath, '-OutPath', $BacklogOutPath)
        Invoke-Validator 'Test-Workflow' @((Join-Path $PSScriptRoot 'Test-Workflow.ps1'), '-WorkflowPath', $WorkflowPath)
        Invoke-Validator 'Verify-Oracles' @((Join-Path $PSScriptRoot 'Verify-Oracles.ps1'), '-DocPath', $DocPath)
    )
    foreach ($r in $results) { Write-Output ("{0,-15} {1}" -f $r.Name, $(if ($r.Exit -eq 0) { 'OK' } else { "FAILED (exit $($r.Exit))" })) }
    $failed = @($results | Where-Object { $_.Exit -ne 0 })
    Write-Output "log: $LogPath"
    # The verdict goes to $script:GateExit, not to the pipeline: a PowerShell function returns ALL its output,
    # so "return 1" after Write-Output would hand the caller an array and "exit <array>" exits 0 (found by -SelfTest).
    if ($failed.Count -gt 0) { $script:GateExit = 1; Write-Output 'PLAN CHECK FAILED' }
    else { $script:GateExit = 0; Write-Output 'PLAN CHECK OK' }
}

if (-not $SelfTest) {
    $script:GateExit = 1
    Invoke-Gate
    exit $script:GateExit
}

# ---------------- negative control ----------------
$tmp = Join-Path ([IO.Path]::GetTempPath()) ('apexhud-plan-selftest-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $tmp | Out-Null
$self = $MyInvocation.MyCommand.Path
$bash = @('C:\Program Files\Git\bin\bash.exe', 'C:\Program Files\Git\usr\bin\bash.exe') | Where-Object { Test-Path $_ } | Select-Object -First 1
$fail = New-Object System.Collections.Generic.List[string]
function Check([bool]$ok, [string]$what) { if ($ok) { Write-Output "  PASS  $what" } else { Write-Output "  FAIL  $what"; $script:fail.Add($what) } }

try {
    $wfText = [IO.File]::ReadAllText($WorkflowPath, [Text.Encoding]::UTF8)
    $utf8 = New-Object Text.UTF8Encoding $false
    $good = Join-Path $tmp 'workflow.good.json'
    [IO.File]::WriteAllText($good, $wfText, $utf8)
    $badEscape = Join-Path $tmp 'workflow.bad-escape.json'
    [IO.File]::WriteAllText($badEscape, $wfText.Replace('"schemaVersion": 1,', '"schemaVersion": 1, "broken": "a\x27b",'), $utf8)
    $truncated = Join-Path $tmp 'workflow.truncated.json'
    [IO.File]::WriteAllText($truncated, $wfText.Substring(0, [int]($wfText.Length / 2)), $utf8)
    $badDoc = Join-Path $tmp '07.bad.md'
    $docText = [IO.File]::ReadAllText($DocPath, [Text.Encoding]::UTF8)
    # change one oracle literal that Verify-Oracles checks: the E16/a pit window "116–117:" in section 13 becomes "116–118:"
    $sec = $docText.IndexOf('## 13.')
    $lit = '116' + [char]0x2013 + '117:'
    $at = if ($sec -ge 0) { $docText.IndexOf($lit, $sec) } else { -1 }
    if ($at -lt 0) { throw "self-test setup: oracle literal '$lit' not found in section 13 of $DocPath" }
    [IO.File]::WriteAllText($badDoc, $docText.Remove($at, $lit.Length).Insert($at, '116' + [char]0x2013 + '118:'), $utf8)
    $tmp14 = Join-Path $tmp '14.md'
    $log = Join-Path $tmp 'check.log'

    # from here on, the children are expected to fail and write to stderr; only their exit codes count
    $ErrorActionPreference = 'Continue'
    Write-Output 'Negative control of the plan gate (DL-027)'
    $common = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $self, '-BacklogOutPath', $tmp14, '-LogPath', $log)

    & $ps @common -WorkflowPath $good -DocPath $DocPath | Out-Null
    Check ($LASTEXITCODE -eq 0) 'positive control: intact copies -> exit 0'

    foreach ($case in @(@{ n = 'invalid JSON escape'; wf = $badEscape; doc = $DocPath }, @{ n = 'truncated JSON'; wf = $truncated; doc = $DocPath }, @{ n = 'changed oracle number in 07'; wf = $good; doc = $badDoc })) {
        $lines = & $ps @common -WorkflowPath $case.wf -DocPath $case.doc
        Check ($LASTEXITCODE -ne 0) "$($case.n): gate exit code != 0"
        Check (($lines | Select-Object -Last 1) -eq 'PLAN CHECK FAILED') "$($case.n): last line says PLAN CHECK FAILED"
        & $ps @common -WorkflowPath $case.wf -DocPath $case.doc | Select-Object -Last 1 | Out-Null
        Check ($LASTEXITCODE -ne 0) "$($case.n): PowerShell pipeline (| Select-Object -Last 1) keeps exit != 0"
    }

    foreach ($case in @(@{ n = 'invalid JSON escape'; wf = $badEscape }, @{ n = 'truncated JSON'; wf = $truncated })) {
        $code = & $ps -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'Test-Workflow.ps1') -WorkflowPath $case.wf *> $null; $code = $LASTEXITCODE
        Check ($code -ne 0) "$($case.n): Test-Workflow alone exit != 0"
        & $ps -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'New-Backlog.ps1') -WorkflowPath $case.wf -OutPath $tmp14 *> $null
        Check ($LASTEXITCODE -ne 0) "$($case.n): New-Backlog alone exit != 0"
    }

    if ($bash) {
        $toBash = { param($p) ($p -replace '\\', '/') }
        $cmd = "'$(& $toBash $ps)' -NoProfile -ExecutionPolicy Bypass -File '$(& $toBash $self)' -WorkflowPath '$(& $toBash $badEscape)' -DocPath '$(& $toBash $DocPath)' -BacklogOutPath '$(& $toBash $tmp14)' -LogPath '$(& $toBash $log)' < /dev/null"
        & $bash -c "$cmd > /dev/null"
        Check ($LASTEXITCODE -ne 0) 'bash: gate without a pipe -> exit != 0'
        & $bash -c "set -o pipefail; $cmd | tail -1 > /dev/null"
        Check ($LASTEXITCODE -ne 0) 'bash: gate | tail -1 with pipefail -> exit != 0'
        # output goes to a file, not to a PowerShell capture: capturing bash stdout here hung the self-test
        $lastFile = Join-Path $tmp 'last.txt'
        & $bash -c "$cmd | tail -1 > '$(& $toBash $lastFile)'"
        $noPipefail = $LASTEXITCODE
        $last = ([IO.File]::ReadAllText($lastFile)).Trim()
        Check ($noPipefail -eq 0 -and $last -eq 'PLAN CHECK FAILED') 'bash: gate | tail -1 WITHOUT pipefail returns 0 (documented trap) but the printed line still says PLAN CHECK FAILED'
    } else {
        Write-Output '  SKIPPED  bash pipeline checks: Git Bash not found'
    }

    Check ((Get-FileHash $WorkflowPath).Hash -eq (Get-FileHash $good).Hash) 'the real workflow.json was not modified'
}
finally {
    Remove-Item -Recurse -Force $tmp -ErrorAction SilentlyContinue
}

if ($fail.Count -gt 0) { Write-Output "SELF-TEST FAILED: $($fail.Count)"; exit 1 }
Write-Output 'SELF-TEST OK'
exit 0
