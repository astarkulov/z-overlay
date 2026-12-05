<#
.SYNOPSIS
  Validates docs/race-control/workflow.json.

.DESCRIPTION
  Checks: required fields, unique ids, dependencies exist, no cycles, a dependency
  always sits in an earlier wave, wave/stage agreement, file ownership by stream
  (or a declared shared edit), no two tasks of one wave touch the same file
  (glob-aware), single owner per stage for shared files, cross-references from the
  workflow into the docs (sections and ids). In every docs/race-control/*.md and in
  AGENTS.md: relative links point to existing files, a link labelled "NN ..." points
  to document NN, every "NN <section sign>X(.Y)" is a heading of document NN, ids
  (AC, DOD, SC, B, R, L, Q, LV, C, S, LT, PW, ST, UX, P3-I, T-AREA-NN) are defined
  in their home documents (first cell of a table row; T as a row or a range), task
  ids (CORE-01, QA-07M, ACC-M ...) exist in workflow.json. The hand-written wave
  and critical-path tables in 13 and the task counts per stage in 00 match the
  workflow. Every acceptance criterion AC-* of 15 is in the ac list of a task.
  Prints agents per wave and the critical path per stage and overall (S=1, M=2, L=3).

  Windows PowerShell 5.1 compatible. Read-only: changes nothing.

.EXAMPLE
  powershell -NoProfile -ExecutionPolicy Bypass -File docs/race-control/tools/Test-Workflow.ps1
#>
param(
    [string]$WorkflowPath = (Join-Path $PSScriptRoot '..\workflow.json'),
    [string]$DocsDir = (Join-Path $PSScriptRoot '..')
)

Set-StrictMode -Version 2
$ErrorActionPreference = 'Stop'

$errors = New-Object System.Collections.Generic.List[string]
$warnings = New-Object System.Collections.Generic.List[string]
function Add-Err([string]$m) { $script:errors.Add($m) }
function Add-Warn([string]$m) { $script:warnings.Add($m) }

$wf = Get-Content -Raw -Encoding UTF8 $WorkflowPath | ConvertFrom-Json
$SECT = [string][char]0x00A7   # section sign
$ELL = [string][char]0x2026    # ellipsis

# ---------- glob helpers ----------
function ConvertTo-GlobRegex([string]$glob) {
    $sb = New-Object System.Text.StringBuilder
    $i = 0
    while ($i -lt $glob.Length) {
        $c = $glob[$i]
        if ($c -eq '*') {
            if (($i + 1) -lt $glob.Length -and $glob[$i + 1] -eq '*') { [void]$sb.Append('.*'); $i += 2; continue }
            [void]$sb.Append('[^/]*'); $i++; continue
        }
        [void]$sb.Append([regex]::Escape([string]$c)); $i++
    }
    return '^' + $sb.ToString() + '$'
}
function Test-Glob([string]$glob, [string]$path) { return [regex]::IsMatch($path, (ConvertTo-GlobRegex $glob), 'IgnoreCase') }
function Get-Prefix([string]$p) { $i = $p.IndexOf('*'); if ($i -lt 0) { return $p } return $p.Substring(0, $i) }
function Test-Overlap([string]$a, [string]$b) {
    if ($a -ieq $b) { return $true }
    $aw = $a.Contains('*'); $bw = $b.Contains('*')
    if (-not $aw -and -not $bw) { return $false }
    if ($aw -and -not $bw) { return (Test-Glob $a $b) }
    if ($bw -and -not $aw) { return (Test-Glob $b $a) }
    $pa = (Get-Prefix $a).ToLowerInvariant(); $pb = (Get-Prefix $b).ToLowerInvariant()
    return ($pa.StartsWith($pb) -or $pb.StartsWith($pa))
}
function Get-Owner([string]$path) {
    $probe = ($path -replace '\*\*', 'zz/zz.cs') -replace '\*', 'zz'
    $best = $null; $bestScore = -1
    foreach ($s in $wf.streams) {
        foreach ($g in $s.owns) {
            if (Test-Glob $g $probe) {
                if ($g.Contains('*')) { $score = (Get-Prefix $g).Length } else { $score = 100000 + $g.Length }
                if ($score -gt $bestScore) { $bestScore = $score; $best = $s.id }
            }
        }
    }
    return $best
}
function Get-Files($t) {
    $list = @()
    if ($t.files.create) { $list += @($t.files.create) }
    if ($t.files.modify) { $list += @($t.files.modify) }
    return ,$list
}

# ---------- indexes ----------
$sizes = @{}
foreach ($p in $wf.sizes.PSObject.Properties) { $sizes[$p.Name] = [int]$p.Value }
$streams = @{}
foreach ($s in $wf.streams) { $streams[$s.id] = $s }
$waves = @{}
foreach ($w in $wf.waves) { $waves[$w.id] = $w }
$stageIds = @($wf.stages | ForEach-Object { $_.id })
$tasks = [ordered]@{}
foreach ($t in $wf.tasks) {
    if ($tasks.Contains($t.id)) { Add-Err "duplicate task id $($t.id)"; continue }
    $tasks[$t.id] = $t
}

# ---------- fields ----------
$required = 'id', 'title', 'stream', 'stage', 'wave', 'size', 'mode', 'deps', 'goal', 'inputs', 'files', 'sharedEdits', 'outputs', 'tests', 'ac', 'done', 'risks', 'needsUser'
foreach ($t in $tasks.Values) {
    $names = @($t.PSObject.Properties | ForEach-Object { $_.Name })
    foreach ($f in $required) { if ($names -notcontains $f) { Add-Err "$($t.id): missing field '$f'" } }
    if (-not $streams.ContainsKey($t.stream)) { Add-Err "$($t.id): unknown stream $($t.stream)" }
    if (-not $waves.ContainsKey($t.wave)) { Add-Err "$($t.id): unknown wave $($t.wave)"; continue }
    if ($waves[$t.wave].stage -ne $t.stage) { Add-Err "$($t.id): wave $($t.wave) belongs to $($waves[$t.wave].stage), task says $($t.stage)" }
    if ($stageIds -notcontains $t.stage) { Add-Err "$($t.id): unknown stage $($t.stage)" }
    if (-not $sizes.ContainsKey($t.size)) { Add-Err "$($t.id): unknown size $($t.size)" }
    if (@('agent', 'user', 'orchestrator') -notcontains $t.mode) { Add-Err "$($t.id): unknown mode $($t.mode)" }
    if ($t.mode -eq 'agent' -and @($t.done).Count -eq 0) { Add-Err "$($t.id): empty done list" }
    if ($null -ne $t.needsUser) {
        foreach ($f in 'question', 'what', 'default') {
            if (@($t.needsUser.PSObject.Properties | ForEach-Object { $_.Name }) -notcontains $f) { Add-Err "$($t.id): needsUser.$f missing" }
        }
    }
}

# ---------- deps, wave order ----------
foreach ($t in $tasks.Values) {
    foreach ($d in @($t.deps)) {
        if (-not $tasks.Contains($d)) { Add-Err "$($t.id): unknown dependency $d"; continue }
        $dw = $waves[$tasks[$d].wave].order; $tw = $waves[$t.wave].order
        if ($dw -ge $tw) { Add-Err "$($t.id) ($($t.wave)) depends on $d ($($tasks[$d].wave)) which is not in an earlier wave" }
    }
}

# ---------- cycles (DFS) ----------
$state = @{}
function Visit([string]$id, [System.Collections.Generic.List[string]]$stack) {
    if ($state[$id] -eq 2) { return }
    if ($state[$id] -eq 1) { Add-Err ("cycle: " + (($stack + $id) -join ' -> ')); return }
    $state[$id] = 1; $stack.Add($id)
    foreach ($d in @($tasks[$id].deps)) { if ($tasks.Contains($d)) { Visit $d $stack } }
    $stack.RemoveAt($stack.Count - 1); $state[$id] = 2
}
foreach ($id in $tasks.Keys) { Visit $id (New-Object System.Collections.Generic.List[string]) }

# ---------- ownership ----------
foreach ($t in $tasks.Values) {
    $shared = @($t.sharedEdits)
    foreach ($f in (Get-Files $t)) {
        $owner = Get-Owner $f
        if ($null -eq $owner) { Add-Err "$($t.id): no stream owns $f"; continue }
        if ($owner -eq $t.stream) { continue }
        $decl = @($shared | Where-Object { Test-Overlap $_.path $f })
        if ($decl.Count -eq 0) { Add-Err "$($t.id) ($($t.stream)) edits $f owned by $owner without a sharedEdits entry" }
        elseif ($decl[0].owner -ne $owner) { Add-Warn "$($t.id): sharedEdits names owner $($decl[0].owner) for $f, ownership map says $owner" }
    }
    foreach ($s in $shared) {
        if (@((Get-Files $t) | Where-Object { Test-Overlap $s.path $_ }).Count -eq 0) { Add-Warn "$($t.id): sharedEdits entry $($s.path) is not in files" }
    }
}

# ---------- per-wave conflicts ----------
$byWave = @{}
foreach ($t in $tasks.Values) { if (-not $byWave.ContainsKey($t.wave)) { $byWave[$t.wave] = @() }; $byWave[$t.wave] += $t }
foreach ($w in $byWave.Keys) {
    $list = @($byWave[$w])
    for ($i = 0; $i -lt $list.Count; $i++) {
        for ($j = $i + 1; $j -lt $list.Count; $j++) {
            foreach ($a in (Get-Files $list[$i])) {
                foreach ($b in (Get-Files $list[$j])) {
                    if (Test-Overlap $a $b) { Add-Err "wave ${w}: $($list[$i].id) and $($list[$j].id) both touch $a / $b" }
                }
            }
        }
    }
}

# ---------- shared files: single owner per stage ----------
foreach ($sf in $wf.sharedFiles) {
    foreach ($st in $stageIds) {
        $expected = $sf.owners.$st
        $touching = @($tasks.Values | Where-Object { $_.stage -eq $st } | Where-Object { $tt = $_; @((Get-Files $tt) | Where-Object { Test-Overlap $sf.path $_ }).Count -gt 0 })
        $who = @($touching | ForEach-Object { $_.stream } | Sort-Object -Unique)
        if ($null -eq $expected -and $who.Count -gt 0) { Add-Err "$($sf.path) in ${st}: no owner declared, touched by $($touching.id -join ', ')" }
        elseif ($null -ne $expected) {
            foreach ($x in $who) { if ($x -ne $expected) { Add-Err "$($sf.path) in ${st}: owner $expected, also touched by stream $x" } }
        }
    }
}

# ---------- cross-references into the docs ----------
$docFiles = @{}
foreach ($f in Get-ChildItem -Path $DocsDir -Filter '*.md' -File) { $docFiles[$f.Name.Substring(0, 2)] = $f.FullName }
$docText = @{}
function Get-DocText([string]$nn) {
    if (-not $docFiles.ContainsKey($nn)) { return $null }
    if (-not $docText.ContainsKey($nn)) { $docText[$nn] = Get-Content -Raw -Encoding UTF8 $docFiles[$nn] }
    return $docText[$nn]
}
$raw = Get-Content -Raw -Encoding UTF8 $WorkflowPath
$missingDocs = New-Object System.Collections.Generic.HashSet[string]
foreach ($m in [regex]::Matches($raw, ('(?<![0-9])(0\d|1[0-7]) ' + $SECT + '(\d+(?:\.\d+)?)'))) {
    $nn = $m.Groups[1].Value; $sec = $m.Groups[2].Value
    $text = Get-DocText $nn
    if ($null -eq $text) { [void]$missingDocs.Add($nn); continue }
    if ($sec.Contains('.')) { $pat = '(?m)^###\s+' + [regex]::Escape($sec) + '\.\s' } else { $pat = '(?m)^##\s+' + [regex]::Escape($sec) + '\.\s' }
    if (-not [regex]::IsMatch($text, $pat)) { Add-Err "reference '$nn $SECT$sec' not found as a heading in $([IO.Path]::GetFileName($docFiles[$nn]))" }
}
foreach ($m in [regex]::Matches($raw, '"(0\d|1[0-7])(?: \([^"]*\))?"')) { if ($null -eq (Get-DocText $m.Groups[1].Value)) { [void]$missingDocs.Add($m.Groups[1].Value) } }
foreach ($nn in $missingDocs) { Add-Warn "document $nn-*.md referenced but not present yet" }

# An id is defined when it is the first cell of a table row in its home document.
$idRules = @(
    @{ Pattern = '(?<![A-Za-z0-9-])AC-(?:M|A|H|UX)-\d{2}(?![0-9])'; Doc = '15' },
    @{ Pattern = '(?<![A-Za-z0-9-])DOD-\d{2}(?![0-9])'; Doc = '15' },
    @{ Pattern = '(?<![A-Za-z0-9-])SC-\d{2}(?![0-9])'; Doc = '12' },
    @{ Pattern = '(?<![A-Za-z0-9-])B-\d{2}(?![0-9])'; Doc = '11' },
    @{ Pattern = '(?<![A-Za-z0-9-])(?:R|L|Q)-\d{2}(?![0-9])'; Doc = '16' },
    @{ Pattern = '(?<![A-Za-z0-9-])LV-\d{2}(?![0-9])'; Doc = '03' },
    @{ Pattern = '(?<![A-Za-z0-9-])C-\d{2}(?![0-9])'; Doc = '02' },
    @{ Pattern = '(?<![A-Za-z0-9-])(?:S|LT|PW|ST)-\d{2}(?![0-9])'; Doc = '04' },
    @{ Pattern = '(?<![A-Za-z0-9-])UX-\d{2}(?![0-9])'; Doc = '10' },
    @{ Pattern = '(?<![A-Za-z0-9-])P3-I\d{2}(?![0-9])'; Doc = '01' }
)
$definedIds = @{}
function Get-DefinedIds([string]$nn) {
    if ($definedIds.ContainsKey($nn)) { return , $definedIds[$nn] }
    $set = New-Object System.Collections.Generic.HashSet[string]
    $text = Get-DocText $nn
    if ($null -ne $text) {
        foreach ($m in [regex]::Matches($text, '(?m)^\|\s*\**([A-Z][A-Z0-9]*(?:-[A-Z0-9]+)+)\**\s*\|')) { [void]$set.Add($m.Groups[1].Value) }
    }
    $definedIds[$nn] = $set
    return , $set
}
function Test-Ids([string]$text, [string]$where) {
    foreach ($rule in $idRules) {
        if ($null -eq (Get-DocText $rule.Doc)) { continue }
        $defined = Get-DefinedIds $rule.Doc
        $seen = New-Object System.Collections.Generic.HashSet[string]
        foreach ($m in [regex]::Matches($text, $rule.Pattern)) {
            if (-not $seen.Add($m.Value)) { continue }
            if (-not $defined.Contains($m.Value)) { Add-Err "${where}id $($m.Value) is not defined in document $($rule.Doc)" }
        }
    }
}
Test-Ids $raw ''
$t12 = Get-DocText '12'
if ($null -ne $t12) {
    $seen = New-Object System.Collections.Generic.HashSet[string]
    foreach ($m in [regex]::Matches($raw, '\bT-([A-Z]+)-(\d{2})\b')) {
        if (-not $seen.Add($m.Value)) { continue }
        $area = $m.Groups[1].Value; $n = [int]$m.Groups[2].Value
        if ($t12.Contains('| ' + $m.Value + ' |')) { continue }
        $range = [regex]::Match($t12, 'T-' + $area + '-01' + $ELL + '(\d{2})')
        if (-not $range.Success) { Add-Err "test area T-$area- is not defined in 12"; continue }
        if ($n -gt [int]$range.Groups[1].Value) { Add-Err "$($m.Value) is outside T-$area-01$ELL$($range.Groups[1].Value) in 12" }
    }
}
$t07 = Get-DocText '07'
if ($null -ne $t07) {
    foreach ($m in [regex]::Matches($raw, '(?<![A-Za-z0-9-])E([1-9])(?![0-9])')) {
        if (-not $t07.Contains('**E' + $m.Groups[1].Value)) { Add-Err "oracle E$($m.Groups[1].Value) is not defined in 07" }
    }
}

# ---------- links, sections and ids inside the docs and AGENTS.md ----------
$repoRoot = [IO.Path]::GetFullPath((Join-Path $DocsDir '..\..'))
$docSources = @(Get-ChildItem -Path $DocsDir -Filter '*.md' -File)
$agentsMd = Join-Path $repoRoot 'AGENTS.md'
if (Test-Path -LiteralPath $agentsMd) { $docSources += Get-Item -LiteralPath $agentsMd }
$secPattern = '(?<![0-9.])(0\d|1[0-7]) ' + $SECT + '(\d+(?:\.\d+)?)'
$docMissing = New-Object System.Collections.Generic.HashSet[string]
foreach ($src in $docSources) {
    $name = $src.Name
    $text = Get-Content -Raw -Encoding UTF8 $src.FullName
    $dir = Split-Path -Parent $src.FullName
    # links: fenced code blocks are skipped (code may look like a link)
    $prose = [regex]::Replace($text, '(?ms)^```.*?^```', '')
    foreach ($m in [regex]::Matches($prose, '\[([^\]\r\n]*)\]\(([^)\s]+)\)')) {
        $label = $m.Groups[1].Value; $href = $m.Groups[2].Value
        if ($href -match '^[A-Za-z][A-Za-z0-9+.-]*:') { continue }
        $path = $href.Split('#')[0]
        if ($path -eq '') { continue }
        $full = [IO.Path]::GetFullPath((Join-Path $dir ($path -replace '/', '\')))
        if (-not (Test-Path -LiteralPath $full)) { Add-Err "${name}: link to a missing file '$href'"; continue }
        $lm = [regex]::Match($label, '^(0\d|1[0-7])(?![0-9])')
        $fm = [regex]::Match([IO.Path]::GetFileName($full), '^(0\d|1[0-7])-.*\.md$')
        if ($lm.Success -and $fm.Success -and $lm.Groups[1].Value -ne $fm.Groups[1].Value) {
            Add-Err "${name}: link '$label' points to $([IO.Path]::GetFileName($full))"
        }
    }
    # "NN <section>X(.Y)" must be a heading of document NN
    foreach ($m in [regex]::Matches($text, $secPattern)) {
        $nn = $m.Groups[1].Value; $sec = $m.Groups[2].Value
        $target = Get-DocText $nn
        if ($null -eq $target) { [void]$docMissing.Add($nn); continue }
        if ($sec.Contains('.')) { $pat = '(?m)^###\s+' + [regex]::Escape($sec) + '\.\s' } else { $pat = '(?m)^##\s+' + [regex]::Escape($sec) + '\.\s' }
        if (-not [regex]::IsMatch($target, $pat)) { Add-Err "${name}: reference '$nn $SECT$sec' is not a heading in $([IO.Path]::GetFileName($docFiles[$nn]))" }
    }
    # task ids must exist in workflow.json
    $seenTasks = New-Object System.Collections.Generic.HashSet[string]
    foreach ($m in [regex]::Matches($text, '(?<![A-Za-z0-9-])(?:(?:CORE|COMP|TEL|PIT|HIST|STOR|MATH|INT|UI|VIZ|RPL|QA|PERF|DOC|DPI)-\d{2}[MAH]?|ACC-[MAH])(?![A-Za-z0-9])')) {
        if ($seenTasks.Add($m.Value) -and -not $tasks.Contains($m.Value)) { Add-Err "${name}: task $($m.Value) is not in workflow.json" }
    }
    # ids must be defined in their home documents
    Test-Ids $text ($name + ': ')
    if ($null -ne $t12) {
        $seen = New-Object System.Collections.Generic.HashSet[string]
        foreach ($m in [regex]::Matches($text, '\bT-([A-Z]+)-(\d{2})\b')) {
            if (-not $seen.Add($m.Value)) { continue }
            $area = $m.Groups[1].Value; $n = [int]$m.Groups[2].Value
            if ($t12.Contains('| ' + $m.Value + ' |')) { continue }
            $range = [regex]::Match($t12, 'T-' + $area + '-01' + $ELL + '(\d{2})')
            if (-not $range.Success) { Add-Err "${name}: test area T-$area- is not defined in 12"; continue }
            if ($n -gt [int]$range.Groups[1].Value) { Add-Err "${name}: $($m.Value) is outside T-$area-01$ELL$($range.Groups[1].Value) in 12" }
        }
    }
}
foreach ($nn in $docMissing) { Add-Warn "document $nn-*.md is referenced from the docs but not present yet" }

# ---------- report: waves ----------
$maxAgents = [int]$wf.policy.maxAgentsPerLaunch
$perTask = [int]$wf.policy.agentsPerTask
Write-Output 'Waves (tasks / agents / launches):'
foreach ($w in ($wf.waves | Sort-Object order)) {
    $list = @(); if ($byWave.ContainsKey($w.id)) { $list = @($byWave[$w.id]) }
    $agentTasks = @($list | Where-Object { $_.mode -eq 'agent' }).Count
    $agents = $agentTasks * $perTask
    $launches = 0; if ($agents -gt 0) { $launches = [math]::Ceiling($agents / $maxAgents) }
    Write-Output ('  {0,-3} {1,-9} {2,2} tasks  {3,2} agents  {4} launch(es)  {5}' -f $w.id, $w.stage, $list.Count, $agents, $launches, (($list | ForEach-Object { $_.id }) -join ', '))
}

# ---------- critical path ----------
function Get-CriticalPath($ids) {
    $set = @{}; foreach ($i in $ids) { $set[$i] = $true }
    $len = @{}; $prev = @{}
    $ordered = @($ids | Sort-Object { $waves[$tasks[$_].wave].order })
    foreach ($i in $ordered) {
        $best = 0; $bp = $null
        foreach ($d in @($tasks[$i].deps)) { if ($set.ContainsKey($d) -and $len[$d] -gt $best) { $best = $len[$d]; $bp = $d } }
        $len[$i] = $best + $sizes[$tasks[$i].size]; $prev[$i] = $bp
    }
    $end = $null; $max = -1
    foreach ($i in $ordered) { if ($len[$i] -gt $max) { $max = $len[$i]; $end = $i } }
    $path = New-Object System.Collections.Generic.List[string]
    while ($null -ne $end) { $path.Insert(0, $end); $end = $prev[$end] }
    return @{ Length = $max; Path = $path }
}
Write-Output ''
Write-Output 'Critical path (S=1, M=2, L=3):'
foreach ($st in $stageIds) {
    $cp = Get-CriticalPath @($tasks.Values | Where-Object { $_.stage -eq $st } | ForEach-Object { $_.id })
    Write-Output ('  {0,-9} {1,2}: {2}' -f $st, $cp.Length, ($cp.Path -join ' -> '))
}
$all = Get-CriticalPath @($tasks.Keys)
Write-Output ('  {0,-9} {1,2}: {2}' -f 'overall', $all.Length, ($all.Path -join ' -> '))

# ---------- hand-written tables in 13 and 00 must match the workflow ----------
$ARR = [string][char]0x2192   # right arrow
$t13 = Get-DocText '13'
if ($null -ne $t13) {
    foreach ($w in $wf.waves) {
        $row = [regex]::Match($t13, '(?m)^\|\s*' + [regex]::Escape($w.id) + '\s*\|([^|\r\n]*)\|([^|\r\n]*)\|([^|\r\n]*)\|')
        if (-not $row.Success) { Add-Err "13: wave $($w.id) is missing from the wave table"; continue }
        $listed = @([regex]::Matches($row.Groups[1].Value, '(?<![A-Za-z0-9-])(?:[A-Z]+-\d{2}[MAH]?|ACC-[MAH])(?![A-Za-z0-9])') | ForEach-Object { $_.Value } | Sort-Object)
        $list = @(); if ($byWave.ContainsKey($w.id)) { $list = @($byWave[$w.id]) }
        $actual = @($list | ForEach-Object { $_.id } | Sort-Object)
        if (($listed -join ',') -ne ($actual -join ',')) { Add-Err "13: wave $($w.id) lists [$($listed -join ', ')], workflow.json has [$($actual -join ', ')]" }
        $agents = @($list | Where-Object { $_.mode -eq 'agent' }).Count * $perTask
        if ($agents -gt 0) {
            $launches = [math]::Ceiling($agents / $maxAgents)
            if ($row.Groups[2].Value.Trim() -ne [string]$agents -or $row.Groups[3].Value.Trim() -ne [string]$launches) {
                Add-Err "13: wave $($w.id) shows $($row.Groups[2].Value.Trim()) agents / $($row.Groups[3].Value.Trim()) launches, expected $agents / $launches"
            }
        }
    }
    foreach ($st in $stageIds) {
        $cp = Get-CriticalPath @($tasks.Values | Where-Object { $_.stage -eq $st } | ForEach-Object { $_.id })
        $expected = '| ' + $st + ' | ' + $cp.Length + ' | ' + ($cp.Path -join (' ' + $ARR + ' ')) + ' |'
        if (-not $t13.Contains($expected)) { Add-Err "13: the critical path row for $st must read: $expected" }
    }
}
# every acceptance criterion of 15 is claimed by at least one task
if ($null -ne (Get-DocText '15')) {
    $claimed = New-Object System.Collections.Generic.HashSet[string]
    foreach ($t in $tasks.Values) { foreach ($a in @($t.ac)) { if ($null -ne $a) { [void]$claimed.Add([string]$a) } } }
    foreach ($id in (Get-DefinedIds '15')) {
        if ($id.StartsWith('AC-') -and -not $claimed.Contains($id)) { Add-Err "15: $id is not in the ac list of any task" }
    }
}
$t00 = Get-DocText '00'
if ($null -ne $t00) {
    foreach ($st in $stageIds) {
        $n = @($tasks.Values | Where-Object { $_.stage -eq $st }).Count
        $row = [regex]::Match($t00, '(?m)^\|\s*' + [regex]::Escape($st) + '\s*\|[^|\r\n]*\|\s*(\d+)\s*\|')
        if (-not $row.Success) { Add-Err "00: stage $st is missing from the stage table"; continue }
        if ([int]$row.Groups[1].Value -ne $n) { Add-Err "00: stage $st shows $($row.Groups[1].Value) tasks, workflow.json has $n" }
    }
}

Write-Output ''
Write-Output ("Tasks: {0}; streams: {1}; waves: {2}" -f $tasks.Count, $streams.Count, $waves.Count)
foreach ($w in $warnings) { Write-Output "WARN  $w" }
foreach ($e in $errors) { Write-Output "ERROR $e" }
if ($errors.Count -gt 0) { Write-Output "FAILED: $($errors.Count) error(s)"; exit 1 }
Write-Output 'OK'
exit 0
