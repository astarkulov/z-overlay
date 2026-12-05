# Прогресс фазы 3: Race Control

Состояние выполнения графа [workflow.json](workflow.json). Решения — [DECISION_LOG_RACE_CONTROL.md](DECISION_LOG_RACE_CONTROL.md). Итоговый отчёт стадии — `REPORT_PHASE3.md` (QA-08M).

Статусы задач: NOT STARTED, IN PROGRESS, IN REVIEW, MERGED, BLOCKED, REWORK. Статусы проверок — [12 §1](12-TEST-PLAN.md).

## Предполётная проверка (2026-12-06)

| Проверка | Результат | Статус |
|---|---|---|
| `git status` | чисто, кроме неотслеживаемого `docs/race-control.zip` (не трогается) | PASSED |
| Документы и AGENTS.md закоммичены (Q-01) | да, `ac30f9c` | PASSED |
| Тег `v1.4.0` на `ca125a4` | локально тегов нет (как в [01 §1](01-PHASE2-INTEGRATION.md)); `git fetch` не выполнялся | SKIPPED |
| `git worktree list` | два старых дерева от `121785a` (v1.3.0), одно заблокировано; не трогаются (Q-02) | PASSED |
| `git diff --check` | пусто | PASSED |
| `dotnet --version` | 10.0.404 | PASSED |
| `dotnet build ApexHUD.sln -c Release -warnaserror` | 0 предупреждений, 0 ошибок | PASSED |
| `dotnet test tests/ApexHUD.Tests -c Release` | 532 из 532 | PASSED |
| `Test-Workflow.ps1` (до поправок) | OK, 73 задачи | PASSED |
| `Verify-Oracles.ps1` | E1–E9 напечатаны, совпадают с 07 | PASSED |

## Задачи

| Задача | Волна | Статус | Исполнитель | Проверяющий | Baseline | Ветка | Тесты | Примечания |
|---|---|---|---|---|---|---|---|---|
| COMP-03 | M0 | MERGED (`286699e`) | workflow agent impl:COMP-03 (run `wf_0a9b64b1-d2a`) | пакетный verify:batch(COMP-03, QA-02) — принято, 2 minor | `33b3e6d` | `rc/COMP-03` `3875554` | 585/585 после слияния; гейт C — NOT RUN (появится с COMP-01) | README только RU; пробелы детектора → COMP-02M (DL-010) |
| PIT-02 | M0 | MERGED (`d582ad8`) | impl:PIT-02 (run `wf_0a9b64b1-d2a`) | verify:PIT-02 (Pit/Fuel) — принято, 3 minor | `33b3e6d` | `rc/PIT-02` `cfd7457` | 597/597 после слияния (одно падение таймингового теста фазы 2 под нагрузкой, DL-011); аллокации `Update` без заправки — NOT RUN (только чтение кода) | детали очереди внесены в [01 §3.2](01-PHASE2-INTEGRATION.md) |
| QA-02 | M0 | MERGED (`d7111c5`), доработка в M1 | impl:QA-02 (run `wf_0a9b64b1-d2a`) | пакетный verify — принято, 4 minor | `33b3e6d` | `rc/QA-02` `ccddaec` | без каталога .ibt: 522 PASSED + 10 SKIPPED; с каталогом: 532 PASSED | пакет не нужен (DL-012); доработка DL-010 |
