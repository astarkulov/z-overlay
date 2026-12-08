# 13. Граф работ и параллельная реализация

Статус: **ПЛАН**.

Источники:
- задачи, зависимости, файлы, владельцы — [workflow.json](workflow.json);
- каждая задача отдельно и графы стадий — [14](14-IMPLEMENTATION-BACKLOG.md), генерируется из workflow.json;
- готовность задачи — DoD в [15 §1](15-ACCEPTANCE-CRITERIA.md).

Здесь — как исполнять граф: инструменты, волны, владение файлами, цикл задачи, слияние, остановки.

## 1. Инструменты исполнителя

Исполнитель — оркестратор (агент в главной сессии) и его субагенты.

| Инструмент | Что даёт | Ограничения |
|---|---|---|
| `Agent` | Субагент с отдельным контекстом. Типы: `general-purpose` (пишет код), `Explore` и `Plan` (только чтение), `fork` (наследует контекст оркестратора). `isolation: "worktree"` — своё рабочее дерево git. Работает в фоне, о завершении приходит уведомление. `SendMessage` продолжает того же агента | Субагент видит только своё задание. Его отчёт — утверждение, а не доказательство: оркестратор проверяет diff и тесты |
| `Workflow` | Скрипт на JavaScript: `agent()`, `pipeline()` (без барьера между этапами), `parallel()` (барьер), `phase()`, `log()`, `args`, `budget`. Опция `agent(..., {isolation: 'worktree', schema})` возвращает объект по JSON-схеме | Только если пользователь явно попросил workflow («use a workflow») или включён режим ultracode. Одновременно — min(16, CPU − 2) агентов, на этом ПК 14. В скрипте нет файловой системы, `Date.now()`, `Math.random()`, `new Date()`. Возобновление — `resumeFromRunId`. Рекомендованный размер одного запуска в этой установке — меньше 10 агентов (меняется в настройках Claude Code) |

Без согласия на `Workflow` тот же граф исполняется через `Agent` (§9).

## 2. Стадии и волны

Волна — набор задач без общих файлов, все зависимости которых слиты в предыдущих волнах. По умолчанию следующая волна начинается, когда вся текущая слита. Задачу следующей волны можно начать раньше, если её зависимости слиты и её файлы не пересекаются с файлами выполняемых задач (проверить пересечение тем же правилом, что в `Test-Workflow.ps1`).

| Волна | Задачи | Агентов (реализация + проверка) | Запусков по ≤ 10 |
|---|---|---|---|
| M0 | CORE-01, COMP-01, COMP-03, QA-02, QA-03, PIT-02, MATH-06 | 14 | 2 |
| M1 | TEL-01, TEL-02, PIT-01, HIST-01, MATH-01, UI-01, INT-02, STOR-01, MATH-07, PERF-06 | 20 | 2 |
| M2 | TEL-03, HIST-02, HIST-03, PIT-03, UI-02, UI-03, VIZ-01, STOR-05, MATH-08, QA-12, RPL-05 | 22 | 3 |
| M3 | TEL-04, MATH-02, UI-04, HIST-06, QA-13 | 10 | 1 |
| M4 | INT-01, QA-04 | 4 | 1 |
| M5 | UI-05, INT-03, QA-05, QA-07M, PERF-01, INT-08, UI-09 | 14 | 2 |
| M6 | COMP-02M, PERF-03, QA-11 | 6 | 1 |
| M7 | QA-08M, UI-10M | 4 | 1 |
| M8 | ACC-M — приёмка пользователем | — | — |
| A0 | CORE-02 | 2 | 1 |
| A1 | MATH-03, STOR-04, VIZ-02, INT-07 | 8 | 1 |
| A2 | MATH-04, MATH-05, UI-06, UI-07, QA-09 | 10 | 1 |
| A3 | PERF-05, QA-07A, COMP-02A | 6 | 1 |
| A4 | QA-08A | 2 | 1 |
| A5 | ACC-A — приёмка пользователем | — | — |
| H0 | CORE-03 | 2 | 1 |
| H1 | RPL-01, QA-06, DPI-01 | 6 | 1 |
| H2 | STOR-02, RPL-02, HIST-05, PERF-04 (условная) | 8 | 1 |
| H3 | HIST-04, STOR-03, TEL-05, RPL-03 | 8 | 1 |
| H4 | INT-04, RPL-04 | 4 | 1 |
| H5 | UI-08, PERF-02, QA-10, INT-06 | 8 | 1 |
| H6 | QA-07H, DOC-01, COMP-02H | 6 | 1 |
| H7 | QA-08H | 2 | 1 |
| H8 | ACC-H — приёмка пользователем | — | — |

Критический путь (S = 1, M = 2, L = 3; графы с выделенным путём — в [14](14-IMPLEMENTATION-BACKLOG.md)):

| Стадия | Длина | Путь |
|---|---|---|
| MVP | 20 | CORE-01 → MATH-01 → MATH-08 → MATH-02 → INT-01 → INT-08 → QA-11 → QA-08M → ACC-M |
| Advanced | 12 | CORE-02 → MATH-03 → MATH-04 → PERF-05 → QA-08A → ACC-A |
| Hardening | 18 | CORE-03 → RPL-01 → RPL-02 → RPL-03 → INT-04 → QA-10 → QA-07H → QA-08H → ACC-H |

Путь MVP идёт через математику: решения пользователя по 07 §13 добавили MATH-07 и MATH-08 (DL-017). Путь через HIST-01 → HIST-03 короче на 2, через UI-01 → UI-02 → UI-04 и QA-05 — на 3. Хранение в MVP (поправка A, [06 §14](06-DATA-MODEL-AND-STORAGE.md)) удлинило путь MVP на 1 и укоротило Hardening на 2. Задержка задачи на любом из этих путей сдвигает приёмку MVP.

Стадии идут строго по очереди: Advanced начинается после приёмки MVP, Hardening — после приёмки Advanced ([16](16-RISKS-AND-LIMITATIONS.md), R-10).

## 3. Владение файлами

Каждый файл принадлежит одному потоку. Точные пути — `streams` в workflow.json. Если путь подходит под несколько правил, владелец — самое точное правило.

| Поток | Владеет |
|---|---|
| CORE | `Core/RaceControl/Contracts/**` и тесты контрактов |
| COMP | `tests/ApexHUD.Tests/Compliance/**`, `ComplianceText.cs`, документ [02](02-IRACING-COMPLIANCE.md) |
| TEL | `SnapshotBuilder.cs`, `TelemetryService.cs`, `TelemetryConfig.cs`, `IRacingYamlParser.cs`, `Core/RaceControl/Extraction/**` |
| PIT | `PitStateTracker.cs`, `FuelTracker.cs`, `Strategy/PitLossModel.cs`, `Strategy/PitAnomaly.cs` |
| HIST | `Core/RaceControl/History/**` |
| STOR | `Core/RaceControl/Storage/**`, `tests/ApexHUD.CrashHelper/**` |
| MATH | `Core/RaceControl/Strategy/**`, кроме файлов PIT |
| INT | `App.xaml.cs`, `Program.cs`, `ApexHUD.csproj`, `ApexHUD.sln`, `RaceControlHost.cs`, `Composition/**`, `Core/Settings/**`, `Hotkeys.cs`, `DiagnosticReport.cs`, `Win32.cs`, `OverlayWindowBase.cs` |
| UI | `Windows/RaceControl/**`, кроме частей VIZ; `Windows/HubWindow*`; `Core/Theme/LabWorkspace.cs`, `Core/Theme/LabWorkspaceIcons.cs` |
| VIZ | `Windows/RaceControl/Controls/Charts/**`, `Views/Stints/**`, `Views/Pace/**`, `Views/TrackMap/**` |
| RPL | `Core/Telemetry/Replay/**`, `Core/RaceControl/Replay/**`, `RecordingStudioTests.cs` (тесты записи фазы 2), `InfrastructureTests.cs` (только RecordingTests.Truncated_recording_plays_up_to_the_cut, DL-038) |
| QA | `Core/Telemetry/Simulation/**`, `ScenarioScreenshots.cs`, `RaceControlCapture.cs`, тестовый `.csproj`, `*RealDataTests.cs`, `tests/.../Support/**`, сценарные, визуальные и мутационные тесты, `tools/mutation/phase3*.json`, `REPORT_PHASE3.md` |
| PERF | нагрузочные тесты, `SdkReaderTests.cs` (только тест отмены, DL-036), `tools/racecontrol/**`, `docs/race-control/results/**` |
| DOC | `docs/*.md`, `README.md` |
| ORCH | `docs/race-control/**`, `AGENTS.md` |

Тесты каждого потока лежат в `tests/ApexHUD.Tests/RaceControl/<Область>/` и принадлежат ему же.

Точки связи с одним владельцем на стадию (`sharedFiles` в workflow.json):

| Файл | MVP | Advanced | Hardening |
|---|---|---|---|
| `App.xaml.cs` | INT (INT-01) | — | INT (DPI-01) |
| `SnapshotBuilder.cs` | TEL (TEL-01, TEL-03) | — | — |
| `TelemetryService.cs` | TEL (TEL-04) | — | TEL (TEL-05) |
| `TelemetryConfig.cs` | TEL (TEL-04) | — | — |
| `AppSettings.cs`, `SettingsPersistence.cs`, `RaceControlSettings.cs` | INT (INT-01) | — | INT (DPI-01, INT-04) |
| `Core/RaceControl/Contracts/**` | CORE-01 | CORE-02 | CORE-03 |
| `ApexHUD.csproj` | — | — | INT (DPI-01) |
| `ApexHUD.sln` | — | — | STOR (STOR-02) |
| тестовый `.csproj` | QA (QA-02, только с пакетом) | — | STOR (STOR-02) |
| `README.md` | COMP (COMP-03) | — | DOC (DOC-01) |
| `REPORT_PHASE3.md` | QA | QA | QA |

Правила:
1. Задача меняет только файлы из своего списка в workflow.json (DOD-05).
2. Чужой файл — только если он объявлен в `sharedEdits` задачи.
3. Нужна правка, которой нет в списке, — задача останавливается и сообщает оркестратору. Оркестратор меняет workflow.json (новая задача или правка списка), запускает проверку графа и только потом продолжает.
4. Контракты меняют только задачи CORE. Исполнителю не хватает поля — запрос оркестратору, а не правка.

## 4. Цикл одной задачи

1. **Перед запуском.** Зависимости слиты в `main`. Рабочее дерево `main` чистое (`git status`). Сборка и тесты на `main` зелёные.
2. **Реализация.** Агент в своём рабочем дереве от текущего `main`. Задание — по шаблону §7. Агент пишет код и тесты, запускает сборку с `-warnaserror` и все тесты, возвращает отчёт по схеме `RESULT` (§8).
3. **Проверка.** Новый агент без контекста реализации — в своём рабочем дереве, на ветке задачи. Проверяет:
   - DoD из [15 §1](15-ACCEPTANCE-CRITERIA.md) и пункты «Готово, когда» задачи;
   - изменённые файлы ⊆ файлов задачи (`git diff --name-only main...<ветка>`);
   - ожидаемые значения тестов не посчитаны проверяемым кодом ([12 §3](12-TEST-PLAN.md));
   - в diff нет реальных имён, ID и записей;
   - гейт C-01…C-10 зелёный.
   
   Возвращает вердикт по схеме `VERDICT`.
4. **Решение оркестратора.** Вердикт «принять» и отчёт без FAILED → слияние (§5). Иначе — второй заход того же агента-исполнителя (`SendMessage`) со списком замечаний. Второй отказ — остановка и вопрос пользователю.
5. **Статусы.** В отчёт стадии попадают статусы из `RESULT` и вердикта. SKIPPED и BLOCKED не превращаются в PASSED.

## 5. Слияние

Порядок — по зависимостям, внутри волны — по `id`. Ветки сливаются локально в `main`, без push.

Для каждой ветки:
1. `git status` — рабочее дерево `main` чистое.
2. `git merge --no-ff --no-commit <ветка>`.
3. `dotnet build ApexHUD.sln -c Release -warnaserror` и `dotnet test tests/ApexHUD.Tests -c Release`.
4. Зелёное — коммит слияния по политике Q-08 ([16 §3](16-RISKS-AND-LIMITATIONS.md)). Красное — `git merge --abort`: `main` возвращается в состояние до слияния, задача уходит на доработку. Автоматических повторных прогонов нет: падение известного нестабильного теста тоже останавливает слияние и разбирается вручную (DL-024).
5. Конфликт слияния — `git merge --abort` и остановка. Конфликт означает ошибку в графе: файлы двух задач пересеклись.

После последнего слияния волны — полный прогон тестов и гейта. Рабочие деревья не удаляются без согласия пользователя (решение Q-08, [16 §3](16-RISKS-AND-LIMITATIONS.md)); слитые перечисляются в [PROGRESS_RACE_CONTROL.md](PROGRESS_RACE_CONTROL.md).

Ресурсы (решение пользователя 2026-12-07, DL-028): одновременно не больше 3–4 агентов, которые собирают и тестируют. Слияния, проверка гейта после волны и замеры производительности — в отдельном окне, когда не идёт ни одна сборка агентов; машина без внешней нагрузки подтверждается перед окном (загрузка CPU, нет процессов `dotnet`/`testhost` агентов). Замер под нагрузкой проводится только как отдельный, явно названный контролируемый замер. Результат прогона под неконтролируемой нагрузкой не считается ни PASSED, ни доказательством нестабильности кода.

Если коммиты не разрешены (Q-08 = «нет»): агент не коммитит, оркестратор переносит изменения из рабочего дерева задачи в `main` (`git -C <дерево> diff --binary HEAD`, затем `git apply --index`), проверяет сборку и тесты и оставляет изменения незакоммиченными для пользователя. Следующая волна тогда ждёт, пока пользователь закоммитит.

## 6. Проверка графа

После любой правки workflow.json или документов `docs/race-control/` — одна проверка, последней командой перед коммитом и без конвейера:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File docs/race-control/tools/Check-Plan.ps1
```

`Check-Plan.ps1` запускает `New-Backlog.ps1`, `Test-Workflow.ps1` и `Verify-Oracles.ps1` отдельными процессами, полный вывод пишет в журнал, в консоль — строку на каждую проверку и последнюю строку `PLAN CHECK OK` или `PLAN CHECK FAILED`. Код выхода 0 — только если все три вышли с 0. Конвейер вида `| tail -1` в bash без `pipefail` возвращает код `tail`, а не проверки (так в `4c207d6` попал некорректный JSON, DL-027), поэтому вывод проверки короткий и конвейер не нужен.

Негативный контроль (DL-027) — после правки самих проверок:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File docs/race-control/tools/Check-Plan.ps1 -SelfTest
```

Он портит копии во временной папке (некорректная escape-последовательность и обрезанный JSON в workflow.json, изменённое число оракула в 07) и проверяет: ненулевой код выхода проверки напрямую, через конвейер PowerShell и через конвейер bash с `pipefail`; последнюю строку `PLAN CHECK FAILED`; ненулевой код `Test-Workflow.ps1` и `New-Backlog.ps1` по отдельности; положительный контроль на целых копиях. Ловушка конвейера bash без `pipefail` проверяется как документированная: код 0, но последняя строка всё равно `PLAN CHECK FAILED`. Настоящие файлы плана не меняются.

`Test-Workflow.ps1` проверяет:
- поля и уникальность id;
- зависимости существуют, циклов нет, зависимость всегда в более ранней волне;
- владение файлами и объявленные чужие правки;
- в одной волне нет двух задач с общими файлами (с учётом шаблонов `**`);
- один владелец точек связи на стадию;
- в workflow.json, во всех документах `docs/race-control/` и в AGENTS.md: ссылки ведут на существующие файлы, «NN §X» — на существующий раздел документа NN, ID (AC, SC, B, R, L, Q, LV, C, T) определены в своих документах, ID задач есть в workflow.json.

Скрипт печатает агентов по волнам и критические пути. Выход с ошибкой — граф нельзя исполнять. `New-Backlog.ps1` пересобирает [14](14-IMPLEMENTATION-BACKLOG.md).

## 7. Шаблон задания агенту-исполнителю

```text
Ты реализуешь задачу <ID> фазы 3 ApexHUD (Race Control) в своём рабочем дереве git.

Сначала прочитай: AGENTS.md в корне репозитория; задачу <ID> в docs/race-control/14-IMPLEMENTATION-BACKLOG.md; документы из поля «Входы».

Задача (из workflow.json): <JSON задачи>

Правила:
- Меняй только файлы из files.create, files.modify и sharedEdits. Нужен другой файл — остановись и верни status BLOCKED с причиной.
- Контракты Core/RaceControl/Contracts/** не меняй, если задача не CORE.
- Ожидаемые значения тестов — литералы из документов (оракулы 12 §3), не результат проверяемого кода.
- Тесты фазы 2 не меняй и не ослабляй.
- Не запускай ApexHUD, харнесс --capture-* и iRacing.
- Не коммить, если в задании не сказано commitInWorktree = true. Не делай push.
- Перед отчётом: dotnet build ApexHUD.sln -c Release -warnaserror и dotnet test tests/ApexHUD.Tests -c Release в своём дереве.

Верни отчёт по схеме RESULT. Статусы тестов — PASSED, FAILED, SKIPPED, BLOCKED, NOT RUN, без округления в лучшую сторону.
```

Агент-проверяющий получает: id задачи, ветку, отчёт `RESULT`, путь к DoD ([15 §1](15-ACCEPTANCE-CRITERIA.md)). Контекст и рассуждения исполнителя он не получает: проверка не должна опираться на его выводы.

## 8. Скелет скрипта Workflow

Один запуск — одна волна (или половина волны, если агентов больше 10). Оркестратор читает задачи волны из workflow.json и передаёт их в `args`.

```js
export const meta = {
  name: 'race-control-wave',
  description: 'Implement one wave of Race Control tasks in worktrees and verify each one independently',
  phases: [{ title: 'Implement' }, { title: 'Verify' }],
}

const TEST_STATUS = { enum: ['PASSED', 'FAILED', 'SKIPPED', 'BLOCKED', 'NOT RUN'] }
const RESULT = {
  type: 'object',
  required: ['taskId', 'status', 'branch', 'worktree', 'filesChanged', 'tests', 'deviations', 'outsideOwnership'],
  properties: {
    taskId: { type: 'string' },
    status: { enum: ['DONE', 'PARTIAL', 'BLOCKED'] },
    branch: { type: 'string' },
    worktree: { type: 'string' },
    filesChanged: { type: 'array', items: { type: 'string' } },
    tests: { type: 'array', items: { type: 'object', required: ['id', 'status'],
      properties: { id: { type: 'string' }, status: TEST_STATUS, note: { type: 'string' } } } },
    deviations: { type: 'array', items: { type: 'string' } },
    outsideOwnership: { type: 'array', items: { type: 'string' } },
    needsUser: { type: 'array', items: { type: 'string' } },
  },
}
const VERDICT = {
  type: 'object',
  required: ['taskId', 'accept', 'problems'],
  properties: {
    taskId: { type: 'string' },
    accept: { type: 'boolean' },
    problems: { type: 'array', items: { type: 'object', required: ['rule', 'detail'],
      properties: { rule: { type: 'string' }, detail: { type: 'string' } } } },
  },
}

function brief(t) {
  return [
    `Ты реализуешь задачу ${t.id} фазы 3 ApexHUD (Race Control) в своём рабочем дереве git.`,
    'Сначала прочитай AGENTS.md, задачу в docs/race-control/14-IMPLEMENTATION-BACKLOG.md и документы из поля inputs.',
    'Задача: ' + JSON.stringify(t),
    'Правила — docs/race-control/13-WORKFLOW-DAG.md §7.',
    `commitInWorktree = ${args.commitInWorktree === true}.`,
    'Верни отчёт по схеме RESULT.',
  ].join('\n')
}

function verifyBrief(t, r) {
  return [
    `Проверь задачу ${t.id}. Ветка ${r.branch}. В своём рабочем дереве выполни git checkout --detach ${r.branch}.`,
    'Проверь DoD из docs/race-control/15-ACCEPTANCE-CRITERIA.md §1 и список done задачи.',
    'Изменённые файлы (git diff --name-only main...HEAD) должны входить в files и sharedEdits задачи.',
    'Ожидаемые значения тестов не должны вычисляться проверяемым кодом. В diff не должно быть реальных имён и ID.',
    'Запусти сборку с -warnaserror и все тесты. Ничего не исправляй и не коммить.',
    'Задача: ' + JSON.stringify(t),
    'Отчёт исполнителя (утверждение, не доказательство): ' + JSON.stringify(r),
    'Верни вердикт по схеме VERDICT.',
  ].join('\n')
}

const results = await pipeline(
  args.tasks,
  t => agent(brief(t), { label: `impl:${t.id}`, phase: 'Implement', schema: RESULT, isolation: 'worktree' }),
  (r, t) => (r && r.status !== 'BLOCKED')
    ? agent(verifyBrief(t, r), { label: `verify:${t.id}`, phase: 'Verify', schema: VERDICT, isolation: 'worktree' })
        .then(v => ({ taskId: t.id, result: r, verdict: v }))
    : ({ taskId: t.id, result: r, verdict: null }),
)
const missing = args.tasks.filter((t, i) => !results[i]).map(t => t.id)
if (missing.length) log(`no result: ${missing.join(', ')}`)
return results
```

Вызов: `Workflow({ script, args: { wave: 'M0', commitInWorktree: <по Q-08>, tasks: [<объекты задач волны>] } })`. Агенты задач с `mode: "user"` (ACC-x) не запускаются: это решения пользователя.

## 9. Исполнение без Workflow

Если пользователь не просил workflow:
1. Оркестратор отправляет в одном сообщении по одному вызову `Agent` на задачу волны: `subagent_type: "general-purpose"`, `isolation: "worktree"`, задание по шаблону §7.
2. По уведомлениям о завершении — для каждой задачи отдельный `Agent` на проверку (тот же текст, что `verifyBrief`).
3. Дальше — §4 и §5.

## 10. Остановки

Оркестратор останавливается и спрашивает пользователя, когда:
- у задачи есть `needsUser`, и ответа ещё нет. Тогда выполняется только поведение по умолчанию из поля `default`;
- задача затрагивает что-либо из [02 §7.2](02-IRACING-COMPLIANCE.md);
- задача дважды не прошла проверку;
- конфликт слияния или красная сборка после слияния, которую не объясняет одна задача;
- нужен файл вне графа или правка контракта вне задачи CORE;
- бюджет B-xx нарушен больше чем на 50 % ([12 §7](12-TEST-PLAN.md));
- конец стадии: задачи ACC-M, ACC-A, ACC-H.
