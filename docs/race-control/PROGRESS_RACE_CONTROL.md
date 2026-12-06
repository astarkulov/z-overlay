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
| HIST-01 | M1 | MERGED (`afc91fc`), доработка `rc/HIST-01-f1` в запуске B1 | impl:HIST-01 (run `wf_4f0e6512-e5f`) | verify:HIST-01 (Race History + Session Identity) — принято, 5 minor | `ccaec28` | `rc/HIST-01` `f339694` | 792/792 после слияния; 8 ручных мутаций убиты | очистка OwnEntryId перекрывается Auto; монотонность снимка результатов → доработка (DL-021) |
| MATH-01 | M1 | MERGED (`953076c`) | impl:MATH-01 (run `wf_4f0e6512-e5f`) | verify:MATH-01 (математика) — принято, 3 minor | `ccaec28` | `rc/MATH-01` `8739924` | 873/873 после слияния | реализована по правилам до решения пользователя; приведение — MATH-08 (DL-017, DL-021) |
| PIT-01 | M1 | MERGED (`d5ba7c8`) | impl:PIT-01 (run `wf_4f0e6512-e5f`) | verify:PIT-01 (Pit State Tracking) — принято, 4 minor | `ccaec28` | `rc/PIT-01` `46ff1f0` | 891/891 после слияния; тесты PitState* без правок | 01 §3.2 обновлён; 07 §4.1 — правка оркестратора ждёт (DL-021) |
| QA-12 | M2 | MERGED (`3155e10`) | оркестратор | независимый агент-проверяющий — принято, 3 minor | `8e97cc1` | `rc/QA-12` `eea306f` | 891/891 ×7 прогонов | изоляция тестов аллокаций, утверждения не менялись (DL-020) |
| TEL-01 | M1 | MERGED (`774fa9b`, через `rc/TEL-01-f1`) | impl:TEL-01 (run `wf_4f0e6512-e5f`); f1 — оркестратор | verify:TEL-01 (многопоточность) — принято, 4 minor; f1 — тот же проверяющий, что QA-12 | `ccaec28` | `rc/TEL-01` `1f8b55e`, `rc/TEL-01-f1` `b9ea615` | без QA-12: тесты аллокаций падали в 5 из 6 полных прогонов; после — 915/915 ×6; в одном из прогонов упал DL-011 (FAILED, разбирается в PERF-06) | правила канала внесены в 05 §7.1 |
| MATH-07 | M1 | MERGED (`e49c04c`) | impl:MATH-07 (run `wf_11daab58-688`) | verify:MATH-07 (математика, третий способ) — принято, 4 minor | `602f992` | `rc/MATH-07` `d9347eb` | Verify-Oracles 360/360; 8 мутаций скрипта пойманы; 915/915 после слияния | эвристики ε≈, П11 (в), П3 решены пользователем (DL-023) |
| TEL-02 | M1 | MERGED (`63acb57`) | impl:TEL-02 (run `wf_4f0e6512-e5f`) | verify:TEL-02 (Telemetry Integration) — принято, 3 minor | `ccaec28` | `rc/TEL-02` `6437bbe` | 942/942 после слияния | порог живого края — BLOCKED до LV-01; правила внесены в 05 §5, §9.4 |
| UI-01 | M1 | REWORK: `rc/UI-01-f1` в запуске B1 | impl:UI-01 (run `wf_4f0e6512-e5f`) | verify:UI-01 — принято, 5 minor; слияние остановлено тестами | `ccaec28` | `rc/UI-01` `36a79d0` | на ветке 908/908; при слиянии 2 FAILED: `WindowStyleTests` зависят от физического монитора (DL-024) | масштаб «125 %» отложен до DPI-01 (DL-023) |
| QA-03 | M0 | MERGED (`d808880`) | impl:QA-03 (run `wf_ecca62f4-c1e`) | verify:QA-03 — принято, 4 minor | `33b3e6d` | `rc/QA-03` `cc8a88c` | 61 SimulatorExtensionTests PASSED; полный прогон 24 ч — NOT RUN (структурная проверка + 120 с) | SC-03a/SC-03b, `telemetry-loss-zero-est` (DL-016) |

## Итог волны M0 (2026-12-06)

`main` = `d808880` + документы. Release и Debug `-warnaserror`: 0 предупреждений. `dotnet test`: 744/744 PASSED (532 фазы 2 без изменений + 212 новых). Гейт C-01…C-10 (без C-06): 113/113 PASSED. Test-Workflow: OK. Verify-Oracles: 0 расхождений. Workflow: `wf_ecca62f4-c1e` (10 агентов: 4 реализации, 4 проверки, 1 доработка, 1 повторная проверка), `wf_0a9b64b1-d2a` (5 агентов: 3 реализации, 1 проверка, 1 пакетная проверка). Рабочие деревья `.claude/worktrees/wf_*` не удалялись (Q-08).

## Волна M1, запуск A (2026-12-06)

`main` = `63acb57`. Release `-warnaserror`: 0 предупреждений. `dotnet test`: 942/942 PASSED. Test-Workflow: OK. Verify-Oracles: 360/360. Гейт C-01…C-10 без C-06 — C-06 NOT RUN до COMP-02M. Workflow: `wf_4f0e6512-e5f` (12 агентов: 6 реализаций, 6 проверок, доработок нет), `wf_11daab58-688` (2 агента: MATH-07). Нестабильные тесты: тесты аллокаций — изолированы QA-12; `SdkReaderTests.Cancellation_ends_a_long_wait_immediately` — FAILED в 1 из 6 прогонов после слияния TEL-01, причина не установлена (PERF-06). Автоматические повторы при слиянии убраны (DL-024).

Запуск B1 (`wf_bb9de802-30a`, baseline `b661dad`): UI-01-f1, STOR-01, INT-02, PIT-03, MATH-08, HIST-01-f1. Запуск B2 после него: PERF-06, доработка QA-02.
