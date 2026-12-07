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
| UI-01-f1 | M1 | MERGED (`539c5c1`) | impl:UI-01 f1 (run `wf_bb9de802-30a`) | verify:UI-01 f1 — принято, 4 minor | `b661dad` | `rc/UI-01-f1` `fafb19c` | 1347/1347 + 1 SKIPPED после слияния; один монитор 1920 × 1080 и масштаб ≠ 100 % — NOT RUN | причина 1940: ограничение Windows `SM_CXMAXTRACK`; тесты в три слоя; доработка 2 — тест на откат `CurrentBounds` (DL-025) |
| STOR-01 | M1 | MERGED (`e6d3e48`) | impl:STOR-01 (run `wf_bb9de802-30a`) | verify:STOR-01 (Persistence) — принято, 3 minor | `b661dad` | `rc/STOR-01` `02d8a28` | 67 новых тестов; 1179 после слияния | продолжение линии в новом сегменте; доработка — тест `LastDurableSeq` (DL-025); отличия от 06 §3/§4 — синхронизация документов |
| INT-02 | M1 | MERGED (`34ab535`) | impl:INT-02 (run `wf_bb9de802-30a`) | verify:INT-02 (Telemetry Integration + свежесть) — принято, 4 minor | `b661dad` | `rc/INT-02` `2bc3b75` | у исполнителя 1 FAILED теста фазы 2 `RecorderTests` (нагрузка); у проверяющего и при слиянии — зелёно (1081) | доработка после HIST-02 — возраст шин без дубля (DL-025) |
| PIT-03 | M2 | MERGED (`33421cc`) | impl:PIT-03 (run `wf_bb9de802-30a`) | verify:PIT-03 (математика) — принято, 4 minor | `b661dad` | `rc/PIT-03` `d78ec0b` | 31 новый тест; E2 и E7 пересчитаны проверяющим | ширина диапазона потерь и база класса — в 07 при синхронизации |
| MATH-08 | M2 | MERGED (`0181b77`) | impl:MATH-08, rework:MATH-08 (run `wf_bb9de802-30a`) | verify — отказ (1 blocking: выживал мутант «пит в прошлом»); verify2 — принято, 4 minor | `b661dad` | `rc/MATH-08-r2` `ab563af` | 51 новый случай UserRulesTests; 1004 после слияния | правила П5, П7, П10, П11 по решениям пользователя (DL-017, DL-023) |
| HIST-01-f1 | M1 | MERGED (`e27831a`), PARTIAL | impl:HIST-01 f1 (run `wf_bb9de802-30a`) | verify:HIST-01 f1 — принято, 4 minor | `b661dad` | `rc/HIST-01-f1` `5fea6f8` | 951 + 1 SKIPPED (ждёт поля CORE-02) | доработка 2 — деление стинта долгим разрывом любой причины (DL-025) |
| QA-03 | M0 | MERGED (`d808880`) | impl:QA-03 (run `wf_ecca62f4-c1e`) | verify:QA-03 — принято, 4 minor | `33b3e6d` | `rc/QA-03` `cc8a88c` | 61 SimulatorExtensionTests PASSED; полный прогон 24 ч — NOT RUN (структурная проверка + 120 с) | SC-03a/SC-03b, `telemetry-loss-zero-est` (DL-016) |
| UI-01-f2 | M1 | MERGED (`3b3fa3e`) | impl:UI-01 f2 (run `wf_45eeb8dc-8f3`) | пакетный verify — принято | `57fa171` | `rc/UI-01-f2` `8875997` | 1348 + 1 SKIPPED после слияния | DL-025 |
| STOR-01-f1 | M1 | MERGED (`5420d51`) | impl:STOR-01 f1 (run `wf_45eeb8dc-8f3`) | пакетный verify — принято | `57fa171` | `rc/STOR-01-f1` `5a654b4` | первое слияние остановлено чужим тестом аллокаций (DL-035); после TEL-01-f2: 1358 + 1 SKIPPED | DL-025 |
| QA-02-f1 | M1 | MERGED (`9ab0452`) | impl:QA-02 f1 (run `wf_45eeb8dc-8f3`) | пакетный verify — принято | `57fa171` | `rc/QA-02-f1` `704c979` | 1373 + 1 SKIPPED | DL-010 |
| PERF-06 | M1 | MERGED (`e6efc4a`, вместе с `rc/PERF-06-f1`) | impl:PERF-06 (run `wf_45eeb8dc-8f3`); f1 — run `wf_7c3144af-f76` | verify:PERF-06 — принято, 4 minor; verify:PERF-06-f1 — принято, 3 minor | `57fa171`; f1 `4c68ee7` | `rc/PERF-06` `678a9dc`, `rc/PERF-06-f1` `0a54632` | новый тест отмены: 0 FAILED из 11 000 вызовов (8250 под нагрузкой), старый — 9 из 900 под нагрузкой (класс A) | причины: SdkReader — очередь пула в тесте; аллокации — Enum.IsDefined; A_slow_disk — дефект записи (RPL-05); Saver — гипотеза. f1 — решение пользователя DL-036 |
| TEL-01-f2 | M1 | MERGED (`1d77392`) | impl:TEL-01 f2 (run `wf_45a88d51-24f`) | verify — принято, 2 minor | `cb082f0` | `rc/TEL-01-f2` `2839366` | 32/32 серии теста; 1348 + 1 SKIPPED | DL-035: окна замера в области без сборки мусора |
| CORE-01-f1 | M0 | MERGED (`3d5dd4c`) | impl:CORE-01 f1 (run `wf_45a88d51-24f`) | verify — принято, 2 minor | `cb082f0` | `rc/CORE-01-f1` `f4606ac` | 1350 + 1 SKIPPED | DL-035: Enum.IsDefined снят с горячего пути |
| STOR-05 | M2 | MERGED (`be02d17`), доработка `rc/STOR-05-f1` в B4 | impl:STOR-05 (run `wf_45eeb8dc-8f3`) | verify:STOR-05 — принято | `57fa171` | `rc/STOR-05` `9b471b2` | первое слияние остановлено тестом SdkReader (DL-036); затем 1445 + 1 SKIPPED | |
| HIST-02 | M2 | MERGED (`d0fd958`), доработка `rc/HIST-02-f1` после HIST-01-f2 | impl:HIST-02 (run `wf_45eeb8dc-8f3`) | verify:HIST-02 — принято, 2 minor | `57fa171` | `rc/HIST-02` `6408d09` | 1490 + 2 SKIPPED (один ждёт HIST-01-f2) | |
| HIST-03 | M2 | MERGED (`503399b`) | impl, rework (run `wf_45eeb8dc-8f3`) | verify — отказ; verify2 — принято с minor (маршрутизатор до 06 §14.5 → HIST-06, DL-031) | `57fa171` | `rc/HIST-03-r2` `f9b332f` | 1543 + 2 SKIPPED | |
| MATH-02 | M2 | MERGED (`dddc89a`) | impl, rework (run `wf_45eeb8dc-8f3`) | verify — отказ; verify2 — принято | `57fa171` | `rc/MATH-02-r2` `ef9a671` | 1597 + 2 SKIPPED | |
| TEL-03 | M2 | REWORK: `rc/TEL-03-r2` в B4 | impl:TEL-03 (run `wf_45eeb8dc-8f3`) | — (BLOCKED до проверки на утверждении TEL-01, DL-028) | `57fa171` | `rc/TEL-03` `d67f6e7` | — | расхождения с документами a–h — синхронизация после B4 |
| MATH-07-f1 | M1 | MERGED (`e05905f`) | impl:MATH-07 f1 (run `wf_8b227d6a-420`) | verify — принято, minor (формулировки 07) | `d324556` | `rc/MATH-07-f1` `31096c7` | 1597 + 2 SKIPPED | E22 независимо (DL-027, DL-031); П11 (з3) подтверждено пользователем (DL-032) |
| TEL-04 | M2 | MERGED (`ef9a8b0`) | impl:TEL-04 (run `wf_8b227d6a-420`) | verify — принято | `d324556` | `rc/TEL-04` `e45f7c7` | 1610 + 2 SKIPPED | BuilderLiveSample подключается в TEL-03-r2 (DL-033) |
| UI-02 | M2 | MERGED (`9d9520c`), доработка `rc/UI-02-f1` в B4 | impl:UI-02 (run `wf_8b227d6a-420`) | verify — принято с minor (DL-034) | `d324556` | `rc/UI-02` `97c2a5a` | 1723 + 2 SKIPPED | визуальная приёмка — пользователь по снимкам (QA-13) |
| UI-03 | M2 | MERGED (`46d8861`) | impl:UI-03 (run `wf_8b227d6a-420`) | verify — принято | `d324556` | `rc/UI-03` `09b9f54` | 1781 + 2 SKIPPED | отмена окна — UI-01-f3 (DL-033) |
| VIZ-01 | M2 | MERGED (`e35c44c`) | impl:VIZ-01 (run `wf_8b227d6a-420`) | verify — принято с отклонениями | `d324556` | `rc/VIZ-01` `f4e143d` | 1826 + 2 SKIPPED | визуальная приёмка — пользователь (QA-13) |

## Итог волны M0 (2026-12-06)

`main` = `d808880` + документы. Release и Debug `-warnaserror`: 0 предупреждений. `dotnet test`: 744/744 PASSED (532 фазы 2 без изменений + 212 новых). Гейт C-01…C-10 (без C-06): 113/113 PASSED. Test-Workflow: OK. Verify-Oracles: 0 расхождений. Workflow: `wf_ecca62f4-c1e` (10 агентов: 4 реализации, 4 проверки, 1 доработка, 1 повторная проверка), `wf_0a9b64b1-d2a` (5 агентов: 3 реализации, 1 проверка, 1 пакетная проверка). Рабочие деревья `.claude/worktrees/wf_*` не удалялись (Q-08).

## Волна M1, запуск A (2026-12-06)

`main` = `63acb57`. Release `-warnaserror`: 0 предупреждений. `dotnet test`: 942/942 PASSED. Test-Workflow: OK. Verify-Oracles: 360/360. Гейт C-01…C-10 без C-06 — C-06 NOT RUN до COMP-02M. Workflow: `wf_4f0e6512-e5f` (12 агентов: 6 реализаций, 6 проверок, доработок нет), `wf_11daab58-688` (2 агента: MATH-07). Нестабильные тесты: тесты аллокаций — изолированы QA-12; `SdkReaderTests.Cancellation_ends_a_long_wait_immediately` — FAILED в 1 из 6 прогонов после слияния TEL-01, причина не установлена (PERF-06). Автоматические повторы при слиянии убраны (DL-024).

Запуск B1 (`wf_bb9de802-30a`, baseline `b661dad`): UI-01-f1, STOR-01, INT-02, PIT-03, MATH-08, HIST-01-f1. Итог: 14 агентов (6 реализаций, 6 проверок, 1 доработка, 1 повторная проверка); все 6 слиты с первого раза без повторов; `main` = `539c5c1`, 1347 PASSED + 1 SKIPPED, 0 FAILED.

## Запуски B2, B3 и слияния (2026-12-07)

B2 (`wf_45eeb8dc-8f3`, baseline `57fa171`) и B3 (`wf_8b227d6a-420`, baseline `d324556`): все задачи приняты, кроме TEL-03 (BLOCKED, доработка в B4). Слияния — на свободной машине (0,3–0,5 ядра из 16 до начала, iRacingSim не запущен), по одному, один полный прогон без повторов (DL-024). Две остановки разобраны: тест аллокаций (DL-035 → TEL-01-f2, CORE-01-f1) и тест отмены SdkReader (DL-036 → PERF-06-f1 по решению пользователя). Итог: `main` = `e35c44c`, Release `-warnaserror` 0 предупреждений, `dotnet test` 1826 PASSED / 0 FAILED / 2 SKIPPED (DL-025; HIST-02 ждёт HIST-01-f2). На свободной машине до слияний: 20 серий тестов записи фазы 2 — 0 падений (`A_slow_disk` без нагрузки не воспроизводится, дефект реален — RPL-05). C-06 — NOT RUN до COMP-02M; SC-14 (24 ч) — NOT RUN.

Запуск B4 (`wf_4abbcc63-900`, baseline `e35c44c`, не больше 3 агентов со сборкой): TEL-03-r2, HIST-01-f2, STOR-05-f1, STOR-01-f2, RPL-05, UI-01-f3, UI-02-f1.

## Запуск B4 и слияния (2026-12-07)

B4 (`wf_4abbcc63-900`) и дополнительный запуск `wf_5ed75326-0d5` (повтор пакетной проверки UI после сбоя сервера, TEL-03-r3 по DL-037). Все приняты независимыми проверяющими: STOR-01-f2 (`d8f821d`), STOR-05-f1 (`872c1f0`), HIST-01-f2 (`a225dab`), UI-01-f3 (`ff9f5dc`), UI-02-f1 (`1ffe092`), TEL-03-r3 (`059f9b5`, первая проверка всей TEL-03), RPL-05 (`86cacd0`). Полные прогоны проверяющих UI и TEL-03 шли под нагрузкой эксперимента RPL-05 (CPU 100 %) — для них итог не PASSED; решающий прогон — при слиянии. Слияния на свободной машине по одному, по одному полному прогону, 0 FAILED: `main` = `230195a`, 1923 PASSED / 0 FAILED / 1 SKIPPED (DL-025). Решения пользователя: DL-038 (тест `Truncated_recording`, приоритет писателя не меняется). Документы синхронизированы (DL-039).

Запуск C1 (`wf_dfb5d001-daf`, baseline `a678c56`, не больше 3 агентов со сборкой): QA-13, RPL-05-f1, HIST-06, HIST-02-f1, MATH-08-f1, INT-02-f1.

## Запуск C1 и слияния (2026-12-07)

C1 (`wf_dfb5d001-daf`): приняты QA-13 (`ab00291`), RPL-05-f1 (`6e33065`), HIST-02-f1 (`3c37217`), INT-02-f1 (`ec8a4d1`), MATH-08-f1 (`6e15510`); HIST-06 — BLOCKED (файлы маршрутизатора не попали в план, исправлено в DL-040). Слияния на свободной машине по одному, по одному полному прогону, 0 FAILED: `main` = `1f953cb`, 1989 PASSED / 0 FAILED / 1 SKIPPED. Харнесс QA-13 (агент, симулятор не запущен): 33 PNG, признаки 276 OK / 2 FAIL (монитор пит-лейна, → UI-03-f1) / 30 WARN, 3 сцены NOT RUN. Снимки — предварительные (DL-041); AC-UX-01/04/05/07 — NOT RUN до финальной приёмки.

Запуск C2: HIST-06, TEL-03-f1, UI-03-f1.

## Запуск C2 и слияния (2026-12-07)

C2 (`wf_284e2ea0-fc2`, база `905bf6b`): UI-03-f1 принят и слит (`0ab48f6`, 2005 PASSED / 0 FAILED / 1 SKIPPED). HIST-06 — BLOCKED (тест HIST-03 противоречит DL-031), TEL-03-f1 — не принят (нужны чужие файлы). Решения — DL-042. Запуск C2b: HIST-06-r3, TEL-03-f2. Затем C3: INT-01, UI-04, QA-04.

## Запуск C2b и слияния (2026-12-07)

C2b (`wf_d5017c24-04a`, база `31c194d`): приняты HIST-06, TEL-03-f2, UI-04; слиты по одному без повторов: `main` = `4a1d033`, 2093 PASSED / 0 FAILED / 1 SKIPPED. AC-UX-11 — частично (не PASSED); AC-UX-01, AC-UX-08 — NOT RUN. Решения и открытые пункты — DL-043. Запуск C3: INT-01, QA-04.

## Запуски C3–C4 и слияния (2026-12-07)

C3: QA-04 принят и слит; INT-01 — BLOCKED до решения DL-047. MATH-02-f1 (алерт экономии топлива, DL-044, DL-046) принят и слит. QA-04-f1 (разбор SC-01, SC-04, SC-19) принят, решения — DL-048, DL-049. C4: INT-01 (`6685b3b`) и UI-04-f1 (`0cfb876`) приняты и слиты: `main` = `ad7da3d`, 2167 PASSED / 0 FAILED / 4 SKIPPED; три Skip QA-04 (SC-01, SC-04, SC-19) по 12 §1 — FAILED до доработок MATH-02-f2, TEL-04-f1, QA-04-f3. Идут: MATH-02-f2, QA-04-f2.

## Backlog после MVP (некритические замечания проверяющих, DL-047 (5), DL-049 (3))

На приёмку MVP не влияют; берутся после ACC-M или по решению пользователя.

| Источник | Замечание | Владелец |
|---|---|---|
| HIST-06 | тесты: Closed после сбоя, когда Incomplete ещё не на диске; Closed с явными разрывами; A → B → A через три поколения | QA-11 (уже в задаче) |
| HIST-06 | линию, закрытую сменой поколения, пользователь не может закрыть отдельно | UI-09 / HIST |
| UI-04 | «тихий режим» алертов (04 §7.4) не назначен ни одной задаче | решение пользователя |
| UI-04-f1 | плитка топлива показывает «✓ не экономить», когда стратегия не знает `s` (алерт вытеснен или нет достоверной `D`); нужна величина `s` в `StrategySnapshot` (CORE) | CORE + UI-04 |
| UI-04-f1 | плитка держит `s` момента алерта до круга K, даже если экономия уже не нужна | CORE + UI-04 |
| QA-04-f1 | 07 §4.4/П6: машина, все стоянки которой длиннее порога медианы класса, не получает собственную оценку стоянки | решение пользователя (правило 07) |
| QA-04-f1 | `S` в SC-01 на тик меньше заданной (19.983 против 20 с) | PIT |
| INT-01 | `StopCollecting` держит блокировку во время `History.Dispose` (до 3 с) — краткая задержка UI в конце гонки при закрытом окне | INT |
| INT-01 | `HotkeyAction.OpenRaceControl` вставлен в середину перечисления (меняются числовые id RegisterHotKey; сохранённые настройки не затронуты) | INT |
| INT-01 | проверка «закрытие окна не завершает ApexHUD» — по исходному тексту, не по поведению | INT |
| INT-01 | тест миграции не задаёт нестандартные значения части флагов показа виджетов | INT |
| тесты UI | гонка WPF `LoadComponent` между UI-тестами, создающими окна на параллельных STA-потоках (наблюдалась один раз) | UI / QA |
| INT-01 | `Core` ссылается на типы `Windows.*` (одна сборка) | INT |
| TEL-04-f1 | удержанный конец гонки не доставляется, если после отказа не строится ни одного кадра (Dispose, Complete) или пока EmitRaceEvents выключен; потеря остаётся учтённой в разрыве | TEL |
| TEL-04-f1 | защита «ничто не обгоняет удержанный конец» не покрыта тестом гонки читателя между проверкой места и записью (детерминированный тест её не воспроизводит) | TEL / QA |
| HIST-01-f3 | `LapCompleted` с NaN временем пересечения или поздний Backfilled-круг после флага может дать «финишировал» без реального пересечения после флага | HIST |
| HIST-01-f3 | финишировавший, ставший `Left` и вернувшийся в другой слот, не восстанавливает «финишировал» | HIST |
