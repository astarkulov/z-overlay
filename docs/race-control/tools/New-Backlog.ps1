<#
.SYNOPSIS
  Генерирует docs/race-control/14-IMPLEMENTATION-BACKLOG.md из workflow.json.

.DESCRIPTION
  14 не правится вручную: правится workflow.json, затем запускаются этот скрипт
  и Test-Workflow.ps1. Файл сохранён в UTF-8 с BOM, чтобы Windows PowerShell 5.1
  правильно читал русские строки.

.EXAMPLE
  powershell -NoProfile -ExecutionPolicy Bypass -File docs/race-control/tools/New-Backlog.ps1
#>
param(
    [string]$WorkflowPath = (Join-Path $PSScriptRoot '..\workflow.json'),
    [string]$OutPath = (Join-Path $PSScriptRoot '..\14-IMPLEMENTATION-BACKLOG.md')
)

Set-StrictMode -Version 2
$ErrorActionPreference = 'Stop'

$wf = Get-Content -Raw -Encoding UTF8 $WorkflowPath | ConvertFrom-Json
$docsDir = Split-Path -Parent $WorkflowPath
$docNames = @{}
foreach ($f in Get-ChildItem -Path $docsDir -Filter '*.md' -File) { $docNames[$f.Name.Substring(0, 2)] = $f.Name }

function Format-Ref([string]$s) {
    # «05 §3.1» и «09» → ссылки на документы, если файл есть
    return [regex]::Replace($s, '^(0\d|1[0-7])\b(.*)$', {
            param($m)
            $nn = $m.Groups[1].Value
            if ($docNames.ContainsKey($nn)) { return '[' + $m.Value + '](' + $docNames[$nn] + ')' }
            return $m.Value
        })
}
function Format-List($items, [switch]$Code, [switch]$Refs) {
    $arr = @($items)
    if ($arr.Count -eq 0) { return '—' }
    $out = foreach ($i in $arr) {
        if ($Code) { '`' + $i + '`' } elseif ($Refs) { Format-Ref $i } else { $i }
    }
    return ($out -join ', ')
}

$tasksByWave = @{}
foreach ($t in $wf.tasks) {
    if (-not $tasksByWave.ContainsKey($t.wave)) { $tasksByWave[$t.wave] = New-Object System.Collections.Generic.List[object] }
    $tasksByWave[$t.wave].Add($t)
}
$stageNames = @{ 'MVP' = 'MVP'; 'Advanced' = 'Advanced'; 'Hardening' = 'Hardening' }

$sb = New-Object System.Text.StringBuilder
function Line([string]$s = '') { [void]$script:sb.AppendLine($s) }

Line '# 14. Бэклог реализации'
Line ''
Line 'Статус: **ПЛАН**. Файл сгенерирован из [workflow.json](workflow.json) скриптом `tools/New-Backlog.ps1`. Вручную не правится: меняйте workflow.json, затем запустите генератор и проверку `tools/Test-Workflow.ps1`.'
Line ''
Line 'Порядок запуска, владение файлами, слияние и критический путь — [13](13-WORKFLOW-DAG.md). Готовность любой задачи — DoD в [15 §1](15-ACCEPTANCE-CRITERIA.md), в дополнение к пунктам «Готово, когда» ниже. Размеры: S = 1, M = 2, L = 3 условных единицы.'
Line ''
Line '## Сводка'
Line ''
Line '| Задача | Название | Поток | Волна | Размер | Зависит от | Пользователь |'
Line '|---|---|---|---|---|---|---|'
foreach ($w in ($wf.waves | Sort-Object order)) {
    if (-not $tasksByWave.ContainsKey($w.id)) { continue }
    foreach ($t in $tasksByWave[$w.id]) {
        $user = '—'
        if ($null -ne $t.needsUser) { $user = $t.needsUser.question }
        $cond = ''
        if (@($t.PSObject.Properties | ForEach-Object { $_.Name }) -contains 'condition') { $cond = ' (условная)' }
        Line ('| [{0}](#{1}) | {2}{3} | {4} | {5} | {6} | {7} | {8} |' -f $t.id, $t.id.ToLowerInvariant(), $t.title, $cond, $t.stream, $t.wave, $t.size, (Format-List $t.deps), $user)
    }
}
Line ''

$sizes = @{}
foreach ($p in $wf.sizes.PSObject.Properties) { $sizes[$p.Name] = [int]$p.Value }
$waveOrder = @{}
foreach ($w in $wf.waves) { $waveOrder[$w.id] = [int]$w.order }
$taskById = @{}
foreach ($t in $wf.tasks) { $taskById[$t.id] = $t }
function Get-CriticalSet($stageTasks) {
    $set = @{}; foreach ($t in $stageTasks) { $set[$t.id] = $true }
    $len = @{}; $prev = @{}
    foreach ($t in ($stageTasks | Sort-Object { $waveOrder[$_.wave] })) {
        $best = 0; $bp = $null
        foreach ($d in @($t.deps)) { if ($set.ContainsKey($d) -and $len[$d] -gt $best) { $best = $len[$d]; $bp = $d } }
        $len[$t.id] = $best + $sizes[$t.size]; $prev[$t.id] = $bp
    }
    $end = $null; $max = -1
    foreach ($t in $stageTasks) { if ($len[$t.id] -gt $max) { $max = $len[$t.id]; $end = $t.id } }
    $path = New-Object System.Collections.Generic.List[string]
    while ($null -ne $end) { $path.Insert(0, $end); $end = $prev[$end] }
    return @{ Length = $max; Path = $path }
}
function NodeId([string]$id) { return ($id -replace '-', '_') }

foreach ($stage in $wf.stages) {
    Line ('## {0}' -f $stageNames[$stage.id])
    Line ''
    Line ('Объём — {0}. Приёмка — {1}, задача {2}.' -f (Format-Ref $stage.scope), (Format-Ref $stage.acceptance), $stage.gate)
    Line ''
    $stageTasks = @($wf.tasks | Where-Object { $_.stage -eq $stage.id })
    $cp = Get-CriticalSet $stageTasks
    Line ('Критический путь стадии ({0} ед.): {1}.' -f $cp.Length, ($cp.Path -join ' → '))
    Line ''
    Line '```mermaid'
    Line 'flowchart LR'
    foreach ($w in ($wf.waves | Where-Object { $_.stage -eq $stage.id } | Sort-Object order)) {
        if (-not $tasksByWave.ContainsKey($w.id)) { continue }
        Line ('  subgraph {0}["{0}"]' -f $w.id)
        foreach ($t in $tasksByWave[$w.id]) { Line ('    {0}["{1} · {2}"]' -f (NodeId $t.id), $t.id, $t.size) }
        Line '  end'
    }
    foreach ($t in $stageTasks) {
        foreach ($d in @($t.deps)) {
            if ($taskById.ContainsKey($d) -and $taskById[$d].stage -eq $stage.id) { Line ('  {0} --> {1}' -f (NodeId $d), (NodeId $t.id)) }
        }
    }
    Line '  classDef crit stroke-width:3px'
    Line ('  class {0} crit' -f (($cp.Path | ForEach-Object { NodeId $_ }) -join ','))
    Line '```'
    Line ''
    Line 'Жирная рамка — критический путь. Зависимости от прошлой стадии не показаны: каждая стадия начинается после приёмки предыдущей.'
    Line ''
    foreach ($w in ($wf.waves | Where-Object { $_.stage -eq $stage.id } | Sort-Object order)) {
        if (-not $tasksByWave.ContainsKey($w.id)) { continue }
        $waveTasks = $tasksByWave[$w.id]
        Line ('### Волна {0} — {1}' -f $w.id, $w.title)
        Line ''
        foreach ($t in $waveTasks) {
            $peers = @($waveTasks | Where-Object { $_.id -ne $t.id } | ForEach-Object { $_.id })
            Line ('<a id="{0}"></a>' -f $t.id.ToLowerInvariant())
            Line ''
            Line ('#### {0}. {1}' -f $t.id, $t.title)
            Line ''
            Line ('`{0}` · размер {1} · зависит от: {2} · параллельно с: {3}' -f $t.stream, $t.size, (Format-List $t.deps), (Format-List $peers))
            Line ''
            Line $t.goal
            Line ''
            if (@($t.PSObject.Properties | ForEach-Object { $_.Name }) -contains 'condition') { Line ('- **Условие:** ' + $t.condition) }
            Line ('- **Входы:** ' + (Format-List $t.inputs -Refs))
            Line ('- **Создаёт:** ' + (Format-List $t.files.create -Code))
            Line ('- **Меняет:** ' + (Format-List $t.files.modify -Code))
            $shared = @($t.sharedEdits)
            if ($shared.Count -gt 0) {
                $s = foreach ($e in $shared) { '`' + $e.path + '` (владелец ' + $e.owner + ': ' + $e.why + ')' }
                Line ('- **Чужие файлы:** ' + ($s -join '; '))
            }
            Line ('- **Выходы:** ' + (Format-List $t.outputs))
            Line ('- **Тесты:** ' + (Format-List $t.tests))
            Line ('- **Критерии приёмки:** ' + (Format-List $t.ac))
            Line ('- **Риски:** ' + (Format-List $t.risks))
            if ($null -ne $t.needsUser) {
                Line ('- **Нужен пользователь:** {0} — {1}. Без ответа: {2}' -f $t.needsUser.question, $t.needsUser.what, $t.needsUser.default)
            }
            Line ''
            Line 'Готово, когда:'
            foreach ($d in @($t.done)) { Line ('- ' + $d) }
            Line ''
        }
    }
}

$text = $sb.ToString().TrimEnd() + "`n"
$text = $text -replace "`r`n", "`n"
[IO.File]::WriteAllText($OutPath, $text, (New-Object System.Text.UTF8Encoding $false))
Write-Output ("written {0} ({1} tasks)" -f $OutPath, @($wf.tasks).Count)
