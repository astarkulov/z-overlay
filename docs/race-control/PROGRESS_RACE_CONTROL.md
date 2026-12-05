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
| COMP-01 | M0 | MERGED (`c4509b9`) | impl:COMP-01 (run `wf_ecca62f4-c1e`) | verify:COMP-01 (compliance) — принято, 3 minor | `33b3e6d` | `rc/COMP-01` `17d5ef5` | гейт после всех слияний M0: 113/113 PASSED | allowlist = 02 §4.1 без расширения; минорные пробелы C-04/C-10 → COMP-02M (DL-016) |
| CORE-01 | M0 | MERGED (`5c88754`) | impl:CORE-01 (run `wf_ecca62f4-c1e`) | verify:CORE-01 (контракты) — принято, 4 minor | `33b3e6d` | `rc/CORE-01` `03e739c` | 26 ContractTests PASSED; 0 аллокаций `RaceEventBuffer` | контракты v1 заморожены до A0 (DL-013, DL-014) |
| MATH-06 | M0 | MERGED (`7caab25`) | impl:MATH-06, rework:MATH-06 (run `wf_ecca62f4-c1e`) | verify:MATH-06 — отказ (2 blocking); verify2 — принято, 2 minor | `33b3e6d` | `rc/MATH-06-r2` `9536871` | Verify-Oracles: E1–E9 и E10–E19 [ok], 0 расхождений; 14 мутаций скрипта ловятся | правила П3, П4, П5, П7, П10, П11 ждут решения пользователя (DL-015) |
| QA-03 | M0 | MERGED (`d808880`) | impl:QA-03 (run `wf_ecca62f4-c1e`) | verify:QA-03 — принято, 4 minor | `33b3e6d` | `rc/QA-03` `cc8a88c` | 61 SimulatorExtensionTests PASSED; полный прогон 24 ч — NOT RUN (структурная проверка + 120 с) | SC-03a/SC-03b, `telemetry-loss-zero-est` (DL-016) |

## Итог волны M0 (2026-12-06)

`main` = `d808880` + документы. Release и Debug `-warnaserror`: 0 предупреждений. `dotnet test`: 744/744 PASSED (532 фазы 2 без изменений + 212 новых). Гейт C-01…C-10 (без C-06): 113/113 PASSED. Test-Workflow: OK. Verify-Oracles: 0 расхождений. Workflow: `wf_ecca62f4-c1e` (10 агентов: 4 реализации, 4 проверки, 1 доработка, 1 повторная проверка), `wf_0a9b64b1-d2a` (5 агентов: 3 реализации, 1 проверка, 1 пакетная проверка). Рабочие деревья `.claude/worktrees/wf_*` не удалялись (Q-08).
