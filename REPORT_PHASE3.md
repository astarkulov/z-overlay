# Отчёт фазы 3: Endurance Race Control

Итоговый отчёт стадий фазы 3 по [12 §10](docs/race-control/12-TEST-PLAN.md). Критерии — [15](docs/race-control/15-ACCEPTANCE-CRITERIA.md). Статусы — только PASSED, FAILED, SKIPPED, BLOCKED, NOT RUN ([12 §1](docs/race-control/12-TEST-PLAN.md)). Ход работ и решения — [PROGRESS](docs/race-control/PROGRESS_RACE_CONTROL.md), [DECISION_LOG](docs/race-control/DECISION_LOG_RACE_CONTROL.md).

## MVP

Задача QA-08M, 2026-12-08. Приёмку проводит пользователь (ACC-M, [14](docs/race-control/14-IMPLEMENTATION-BACKLOG.md)).

### 1. Итог

Правило [15](docs/race-control/15-ACCEPTANCE-CRITERIA.md): стадия принята, когда каждый критерий PASSED или BLOCKED с причиной, которую согласовал пользователь. FAILED и NOT RUN не принимаются.

- **MVP сейчас не может быть принят без действий и решений пользователя.**
- AC-M — FAILED (2):
  - AC-M-15: B-07 нестабилен, решения пользователя нет;
  - AC-M-14: в цитируемом полном прогоне упал тест фазы 2 — известная нестабильность под нагрузкой; снимки фазы 2 не снимались.
- AC-M — NOT RUN (4). AC-UX — NOT RUN (7). Причины: визуальная приёмка снимков, живые проверки, замер UX-05, подпункт SC-25.
- Остальные — PASSED по автоматическим проверкам: 17 из 23 AC-M и 5 из 12 AC-UX.
- Гейт C-01…C-10 — PASSED. C-06: исходники, IL и STA — PASSED, живая часть — NOT RUN. **C-06 не VERIFIED.**
- Зелёный гейт и ревью COMP-02M не доказывают соответствие правилам iRacing. Отчёт не утверждает, что проект одобрен iRacing и что блокировка аккаунта исключена ([AGENTS.md §1](AGENTS.md), [02 §7.3](docs/race-control/02-IRACING-COMPLIANCE.md)).

### 2. Основание

| Что | Значение |
|---|---|
| Код и тесты | `main` `5bb236e`. Код совпадает с `337b7bf` (PNG, PERF-03): между ними только документы |
| Отчёт | текст составлен в задаче QA-08M (`rc/QA-08M-r2`, база `5bb236e`). Записать файл подагенту не позволяет инструмент, поэтому файл записал оркестратор и закоммитил в `main` без изменения выводов ([DL-064](docs/race-control/DECISION_LOG_RACE_CONTROL.md)) |
| Машина | 16 логических CPU (AMD64), Windows NT 10.0.26300, .NET SDK 10.0.404, среда .NET 10.0.15, сборка Release |
| Не запускалось в этой задаче | ApexHUD, харнессы `--capture-*`, iRacing. PNG и PERF-03 — запуск оркестратора с разрешения пользователя ([DL-063](docs/race-control/DECISION_LOG_RACE_CONTROL.md)) |
| Классы замеров | A — ускоренные тесты на машине разработки. B (soak в реальном времени) и C (живой iRacing) не выполнялись ([11 §5](docs/race-control/11-PERFORMANCE-ARCHITECTURE.md)) |

### 3. Прогоны этой задачи

| Проверка | Результат | Статус |
|---|---|---|
| `dotnet build ApexHUD.sln -c Release -warnaserror` | 0 предупреждений, 0 ошибок | PASSED |
| `dotnet test tests/ApexHUD.Tests -c Release`, один полный прогон | 2408 тестов: 2406 PASSED, 1 FAILED, 1 SKIPPED; 6 мин 20 с. Загрузка CPU (`Win32_Processor.LoadPercentage`, каждые 20 с): 88 % в первые 30 с, далее 5–48 %. Других агентов не было: 4–5 процессов `dotnet` — сам этот прогон (MSBuild, `dotnet test`, vstest, testhost) | **FAILED** |
| — упал | `SettingsPersistenceTests.Saver_debounces_a_burst_into_one_write_of_the_latest_values` (фаза 2): ожидалась 1 запись, получено 0 за 3,3 с; на 14-й секунде прогона, при 88 % CPU. Известная нестабильность под нагрузкой: таймер в пуле потоков ([results/sdk-reader-timing-investigation.md](docs/race-control/results/sdk-reader-timing-investigation.md), backlog в PROGRESS). Нагрузку дал сам тестовый процесс на старте | FAILED |
| — пропущен | `ReducerTests.Repeated_snapshot_with_a_pending_tail_after_a_reconnect_changes_nothing` — ждёт поля CORE-02 ([DL-025](docs/race-control/DECISION_LOG_RACE_CONTROL.md)) | SKIPPED |
| Диагностика, **не замена полного прогона** | только упавший тест через `--filter`, CPU 11 % | PASSED (только диагностика) |
| Тесты фазы 2 | `--list-tests`: вне `RaceControl` и `Compliance` 547 имён, из них 15 — `TestStatusTests` (QA-02) → 532 на месте. В полном прогоне 531 прошёл, 1 FAILED (строка выше). Файлы тестов фазы 2 с `ca125a4` менялись только по решениям: QA-02, QA-12, PERF-06-f1 ([DL-036](docs/race-control/DECISION_LOG_RACE_CONTROL.md)), [DL-038](docs/race-control/DECISION_LOG_RACE_CONTROL.md), [DL-047](docs/race-control/DECISION_LOG_RACE_CONTROL.md), PERF-06-f2 ([DL-057](docs/race-control/DECISION_LOG_RACE_CONTROL.md)) | FAILED (1 из 532 в этом прогоне) |
| Тесты `Category=RealData` (`.ibt`) | выполнились, пропусков нет | PASSED |
| `tools/racecontrol/Summarize-Perf.ps1` на `racecontrol-perf.json` этого прогона | код выхода 0, все действующие бюджеты в пределах (§7) | PASSED |
| `docs/race-control/tools/Verify-Oracles.ps1`, только чтение | E10 и далее: 451 проверка совпадает с [07 §13](docs/race-control/07-STRATEGY-MATHEMATICS.md), код выхода 0 | PASSED |

Другие полные прогоны на `5bb236e`, для сравнения (не этот отчёт):
- при слиянии — 2407 PASSED / 0 FAILED / 1 SKIPPED;
- у проверяющего QA-08M — так же, B-02 0 Б;
- в первом прогоне QA-08M под нагрузкой — 1 FAILED: B-02 +32 Б на одном тихом кадре (по отчёту исполнителя; его `racecontrol-perf.json` перезаписан более поздним прогоном).

### 4. Сводка по категориям

| Категория | Всего | PASSED | FAILED | SKIPPED | BLOCKED | NOT RUN |
|---|---|---|---|---|---|---|
| AC-M, функции (AC-M-01…14), §5 | 14 | 10 | 1 | 0 | 0 | 3 |
| AC-M, производительность и надёжность (15…17, 20…23), §6 | 7 | 5 | 1 | 0 | 0 | 1 |
| AC-M, соответствие правилам (18, 19), §8 | 2 | 2 | 0 | 0 | 0 | 0 |
| AC-UX (01…12), §9 | 12 | 5 | 0 | 0 | 0 | 7 |
| Бюджеты B-xx, строки замеров, §7 | 22 | 7 | 3 (одна — исходное определение B-03, заменено DL-061) | 0 | 0 | 12 |
| Гейт C-01…C-10, §8 | 11 | 10 | 0 | 0 | 0 | 1 (живая часть C-06) |
| Живые проверки LV-01…LV-17 ([03 §4](docs/race-control/03-SDK-CAPABILITY-MATRIX.md)) | 17 | 0 | 0 | 0 | 0 | 17 |
| Визуальные снимки (117 PNG), §10 | 117 | 0 | 0 | 0 | 0 | 117 (ждут пользователя) |
| `dotnet test`, полный прогон, §3 | 2408 | 2406 | 1 | 1 | 0 | 0 |

Итог критерия из нескольких частей — худший статус частей. Порядок: FAILED, NOT RUN, BLOCKED, SKIPPED, PASSED.

### 5. AC-M: функции

Названные тесты прошли в полном прогоне §3, кроме оговорённого.

| ID | Доказательства | Статус |
|---|---|---|
| AC-M-01 | `MvpScenarioTests`: SC01 (2), SC04 (3), SC05, SC07, SC09, SC10, SC11 — по аналитике сценариев [12 §4](docs/race-control/12-TEST-PLAN.md) | PASSED |
| AC-M-02 | `SC16_every_channel_loss_is_a_gap_with_the_exact_ExtractorSeq_bounds` | PASSED |
| AC-M-03 | `SC19_*` (2), `SC20_spectator_gets_no_automatic_own_entry`, `SC21_camera_changes_never_move_the_own_entry_or_the_focus`, `SC22_sources_keep_their_timelines_apart_and_a_loop_adds_no_duplicates` | PASSED |
| AC-M-04 | Автоматика PASSED: `LiveTimingViewModelTests` — все колонки M из 04 §5, пресет «Полный», закреплённая группа, пресеты 10 §4.2, фильтр класса, watchlist, сортировка. Отклонения от 10 §4 приняты в [DL-034](docs/race-control/DECISION_LOG_RACE_CONTROL.md), [DL-039](docs/race-control/DECISION_LOG_RACE_CONTROL.md). Снимки (`rcw-timing-full.png` и др.) ждут пользователя | NOT RUN |
| AC-M-05 | Автоматика PASSED: `Unknown_row_shows_dash_or_question_mark_in_every_column`, `Property_random_rows_unknown_cells_never_read_as_zero_and_zero_reads_as_zero`, `Tooltip_names_origin_and_freshness…`, `PitWallViewModelTests.Unknown_values_read_as_a_dash_never_zero`, `WindowStyleTests.Empty_window_shows_no_race_and_no_zeros`. Снимки `no-data-start`, `quality-*` ждут пользователя | NOT RUN |
| AC-M-06 | `ObservationQueueTests` (веса 04 §6.3, три карточки и «ещё N»); `PitWallViewModelTests` PW-01…PW-10, `Jacked_up_is_not_four_tyres`, `Unseen_visit_stays_not_observed_and_nothing_is_written_for_it`; `WindowStyleTests.Ctrl_Z_and_Ctrl_Y_anywhere_in_the_window_go_to_the_Pit_Wall_undo_stack`; SC-08 (2 теста) | PASSED |
| AC-M-07 | SC05, SC07; `StintTimelineTests.Driver_changes_sit_over_their_visit_or_alone_when_no_visit_explains_them` | PASSED |
| AC-M-08 | E3, E4 литералами (`NetPositionTests`, `StopsModelTests`); `SC01_net_position_matches_the_scenario_analytics` ([DL-049](docs/race-control/DECISION_LOG_RACE_CONTROL.md), допуск [DL-055](docs/race-control/DECISION_LOG_RACE_CONTROL.md)); SC-04 «2 (2–3)», окно через 15–17 кругов ([results/qa04-findings.md](docs/race-control/results/qa04-findings.md)) | PASSED |
| AC-M-09 | E2 (`PitLossModelTests`), метаморфика SC-03 | PASSED |
| AC-M-10 | `SC06_short_final_top_up_is_62_1_L_in_23_9_s_and_matches_FuelTracker` | PASSED |
| AC-M-11 | `AlertsTests` (ссылка на событие, без повторов, один раз за эпизод, без дребезга); `StrategistLayoutTests.Alerts_in_the_feed_keep_their_reason_and_are_not_repeated`. «Тихий режим» не входит в AC-M-11 ([DL-043](docs/race-control/DECISION_LOG_RACE_CONTROL.md)) | PASSED |
| AC-M-12 | Автоматика PASSED: `WindowStyleTests` (обычное окно, F11/Esc, меню мониторов); `WindowPlacementTests` на подставных мониторах; гейт C-06 (§8). NOT RUN: живая часть C-06 и два реальных монитора (UX-14) | NOT RUN |
| AC-M-13 | `HostLifecycleTests`: `Closing_the_window_keeps_collecting_and_reopening_shows_the_same_history`, `Closing_the_window_cannot_end_ApexHUD…` (мутация [DL-050](docs/race-control/DECISION_LOG_RACE_CONTROL.md)); `HostRecordingMvpTests.With_recording_Off_a_race_that_ended_with_the_window_closed_frees_the_history…`. На настоящем приложении — §12 | PASSED |
| AC-M-14 | 532 теста фазы 2 на месте. В полном прогоне §3 один упал: `Saver_debounces…` под нагрузкой. Отдельно он прошёл; в двух других полных прогонах на `5bb236e` все прошли. Снимки фазы 2 (`--capture-screenshots`) в фазе 3 не снимались — NOT RUN | **FAILED** |

### 6. AC-M: производительность и надёжность

| ID | Доказательства | Статус |
|---|---|---|
| AC-M-15 | Класс A, §7. B-01, B-03 по [DL-061](docs/race-control/DECISION_LOG_RACE_CONTROL.md), B-04, B-16 — PASSED. B-02 — PASSED в этом прогоне, но нестабилен ([PROGRESS](docs/race-control/PROGRESS_RACE_CONTROL.md): «Запуск C16», «Запуск C17», backlog PERF-01-f1; [DL-060](docs/race-control/DECISION_LOG_RACE_CONTROL.md) — кадры с паузой GC или JIT). **B-07 — FAILED (нестабилен):** 17,5 мс в этом прогоне, 17–29 мс в прогонах PERF-01 при бюджете 20 мс; решения пользователя нет | **FAILED** |
| AC-M-16 | B-09: +383 и +464 мкс при бюджете +1000 мкс, класс A ([results/ui-cost-mvp.md](docs/race-control/results/ui-cost-mvp.md)); рендер-поток, DWM, GPU не входят. Классы B, C — NOT RUN | PASSED (класс A) |
| AC-M-17 | `HostLifecycleTests.Faults_of_history_strategy_and_composer_are_isolated_and_the_telemetry_keeps_running`, `A_throwing_frame_subscriber_does_not_stop_the_host`; `HostRecordingMvpTests.A_disk_that_refuses_the_journal_leaves_the_race_in_memory_and_the_overlays_keep_running` | PASSED |
| AC-M-20 | T-STOR-01 (`CBF43926`), T-STOR-02 (300 хвостов), T-STOR-11…15, `HistoryJournalMvpTests` (`Durable` только после подтверждения; ошибка или полный диск → `MemoryOnly`), SC-24 (2); запись выключена по умолчанию (`Recording_is_off_by_default`); «только память» с причиной. Перезапуск настоящего приложения — §12 | PASSED |
| AC-M-21 | T-CHAN-05…08, SC-23 (4 + 2), SC-16; остатки — backlog TEL-04-f1, QA-04-f2 | PASSED |
| AC-M-22 | Оракулы E10, E14–E19, E21–E24 литералами; независимый пересчёт `Verify-Oracles.ps1` — 451 проверка (§3); П5 — `UserRulesTests` | PASSED |
| AC-M-23 | PASSED: SC-25 (2) и SC-26 (варианты 1, 2, Backfilled, третья линия; [DL-058](docs/race-control/DECISION_LOG_RACE_CONTROL.md), [DL-059](docs/race-control/DECISION_LOG_RACE_CONTROL.md)). **NOT RUN:** подпункт «стратегия пересчитана без улучшения позиций за счёт неизвестного» в SC-25 тестом не утверждается: позиция печатается, но не проверяется (backlog PROGRESS: строки QA-11 и MATH-08-f2 о чистой позиции соперников SC-25). Нужно утверждение в SC-25 или решение пользователя считать AC-M-22 достаточным | NOT RUN |

### 7. Замеры против бюджетов B-xx

Бюджеты — [11 §2](docs/race-control/11-PERFORMANCE-ARCHITECTURE.md). «Этот прогон» — `TestResults/racecontrol-perf.json` полного прогона §3 (обновлён 2026-12-08 04:12:25 UTC), сводка `Summarize-Perf.ps1`, код выхода 0. SC-14: 86 400 с за 189,9 с (455× реального времени), 60 машин. У каждого числа — класс.

| Бюджет | Требование | Замер | Класс | Источник | Статус |
|---|---|---|---|---|---|
| B-01 | среднее ≤ +3 мкс, p99 ≤ +10 мкс | +1,583 / +5,2 мкс. Только отчёт (DL-061): кадры с событиями (43 257) — среднее 4,82, p99 18,5 мкс | A | этот прогон; PERF-01: +1,5…1,7 / +4,6…5,5 | PASSED |
| B-02 | 0 Б на тихом кадре; тяжёлый такт ≤ 8 КБ; среднее ≤ 2 КБ | 0 Б на тихих кадрах без паузы GC и JIT (такие кадры показываются отдельно и бюджет не решают); 7392 Б; 1841,9 Б. Нестабилен: +32 Б на одном тихом кадре без паузы GC и JIT в полном прогоне PERF-01-f1 и в первом прогоне QA-08M, оба под нагрузкой; у проверяющих 0 Б | A | этот прогон; [PROGRESS](docs/race-control/PROGRESS_RACE_CONTROL.md): «Запуск C16», «Запуск C17», backlog PERF-01-f1; [DL-060](docs/race-control/DECISION_LOG_RACE_CONTROL.md) — кадры с паузой GC или JIT | PASSED в этом прогоне; нестабилен |
| B-03 (по DL-061) | запись в кольцо ≤ 200 нс p99 | 17,188 нс; в полное кольцо 12,5 нс | A | этот прогон; PERF-01-f1: 17–22 нс | PASSED |
| B-03, исходное определение | `TryWrite` с пробуждением читателя на SC-14 ≤ 200 нс p99 | 5200 нс; в PERF-01 и PERF-01-f1 — 5,2–7,7 мкс | A | этот прогон, `B-03-original` | **FAILED** — бюджет изменён решением пользователя [DL-061](docs/race-control/DECISION_LOG_RACE_CONTROL.md): запись в кольцо и пробуждение потока истории — разные операции; пробуждение (`AutoResetEvent.Set`) учитывается в B-01 |
| B-04 | ≤ 50 мкс p99; ≥ 20 000 событий/с | 11,2 мкс; 84 914 событий/с с журналом | A | этот прогон | PASSED |
| B-07 | ≤ 20 мс p99 | 17,455 мс в этом прогоне; 17–29 мс в PERF-01; растёт с длиной истории | A | этот прогон; [DL-060](docs/race-control/DECISION_LOG_RACE_CONTROL.md) | **FAILED (нестабилен)**, решения пользователя нет |
| B-16 | 0 потерь в SC-14 при 8192 слотах | 0 | A | этот прогон | PASSED |
| B-16 / SC-14 24 ч в реальном времени | то же при темпе 1× | — | B | — | NOT RUN |
| B-09 | p99 снимка оверлеев растёт ≤ 1 мс | +383 и +464 мкс | A | [ui-cost-mvp.md](docs/race-control/results/ui-cost-mvp.md) | PASSED |
| B-09 | то же в soak и с живым iRacing | — | B, C | — | NOT RUN |
| B-10 | ≤ 4 мс p99 на кусок UI-работы | `ApplyFrame` p99 5,64 и 3,09 мс; диспетчер p99 3,0–3,2 мс, отдельные до 14–23 мс (0,7 % > 4 мс) | A | ui-cost-mvp.md | **FAILED (нестабилен)** |
| B-11 | ≤ 2 000 точек на серию | 42 точки | A | ui-cost-mvp.md | PASSED |
| B-11 | частота перерисовки | харнесс не замеряет | A | — | NOT RUN |
| B-05 | пакет журнала ≤ 10 мс p99 | в json нет | A | — | NOT RUN |
| B-06 | чекпоинт (Hardening) | — | A | — | NOT RUN |
| B-08 | стратегия Advanced | — | A | — | NOT RUN |
| B-12 | ≤ 100 МБ при 48 ч | частично: буфер 37,8 МБ на линию, движок 31,6 МБ ([DL-053](docs/race-control/DECISION_LOG_RACE_CONTROL.md)); 48 ч не мерились | A | — | NOT RUN |
| B-13 | диск на гонку (Hardening) | — | A | — | NOT RUN |
| B-14 | восстановление 24 ч ≤ 2 с и др. | частично: медиана 137 мс на 62 841 событие ([DL-056](docs/race-control/DECISION_LOG_RACE_CONTROL.md)); открытие окна не мерилось | A | — | NOT RUN |
| B-15 | индексатор (Hardening) | — | A | — | NOT RUN |
| FPS сима, CPU и GPU ApexHUD | с Race Control и без | — | C | — | NOT RUN |
| Soak ≥ 8 ч | память и дескрипторы без роста | — | B | — | NOT RUN |

PERF-04 (отдельный STA-поток окна) по классу A не нужен: B-09 выполнен с запасом. Решение пересматривается после класса B или C у пользователя.

### 8. Соответствие правилам

| Проверка | Доказательства | Статус |
|---|---|---|
| AC-M-18 | гейт `tests/ApexHUD.Tests/Compliance/` прошёл в полном прогоне §3 (161 имя теста по `--list-tests`; в PROGRESS C16 — 163 теста, расхождение счёта не разобрано, упавших нет) | PASSED |
| AC-M-19 | C-02, C-08; ревью COMP-02M ([02 §4.6](docs/race-control/02-IRACING-COMPLIANCE.md)): новых обращений к SDK нет, камера не переключается, `CamCarIdx` только читается | PASSED |
| C-01 | allowlist P/Invoke — 22 точки, равенство в обе стороны | PASSED |
| C-02 | запрещённые API в исходниках и IL | PASSED |
| C-03 | нет пакетов и нативных зависимостей в `ApexHUD.csproj` | PASSED |
| C-04 | SDK только для чтения; именованный `EventWaitHandle` ловится | PASSED |
| C-05 | нет путей и конфигов iRacing на запись | PASSED |
| C-06, исходники, IL, STA | `RaceControlWindowGateTests` (7): окно обычное во всех четырёх состояниях; горячая клавиша, трей и старт гонки показывают окно без активации | PASSED |
| C-06, живая часть | окно не забирает фокус у работающего iRacing — проверяет только пользователь | NOT RUN. **C-06 не VERIFIED** |
| C-07 | `SetWindowLong` / `SetWindowPos` только в `Win32.SetOverlayWindowStyle` и `OverlayWindowBase.EnsureTopmost` | PASSED |
| C-08 | сеть только в `Core/Updates` | PASSED |
| C-09 | процессы — только места 02 §4.4 | PASSED |
| C-10 | установщик не менялся | PASSED |

Ревью COMP-02M (`ca125a4..8af17d5`) запрещённых механизмов 02 §3 не нашло. Новое место записи файлов — только журнал истории в каталоге 06 §2, по согласию пользователя; кроме него — раздел Race Control в существующем `settings.json` и прежние места харнессов (02 §4.5) ([DL-003](docs/race-control/DECISION_LOG_RACE_CONTROL.md)). Данные с компьютера не уходят. Мутации проверяющего роняют гейт ([DL-062](docs/race-control/DECISION_LOG_RACE_CONTROL.md)).

Гейт проверяет только исходники, IL и окно на STA. Он не проверяет:
- поведение на машине с iRacing;
- античит;
- толкование правил ([02 §7.3](docs/race-control/02-IRACING-COMPLIANCE.md)).

Проект не одобрен iRacing; блокировка аккаунта не исключена.

### 9. AC-UX

«Визуально верно» решает пользователь по снимкам. Критерии по снимкам — NOT RUN до его приёмки ([DL-041](docs/race-control/DECISION_LOG_RACE_CONTROL.md)).

| ID | Доказательства | Статус |
|---|---|---|
| AC-UX-01 | Автоматика PASSED: `StrategistLayoutTests.Answers_Q1_to_Q8_are_visible_without_scrolling_at_1920`, `Collapsing_the_secondary_panels_keeps_the_strategy_answers_visible`. Харнесс: признак FAIL в 4 сценах — `maximized-stints`, `maximized-pace`, `maximized-map` (развёрнутый график закрывает ответы, 10 §12) и `strategist-map` (нет Q5). Замысел или дефект — решает пользователь | NOT RUN |
| AC-UX-02 | `PW_01_02_05_06_07_10_take_one_action`, `A_click_on_a_card_out_of_focus_is_still_one_action…`, `PW_03_takes_two_actions`, `PW_08_takes_two_actions` | PASSED |
| AC-UX-03 | `ShellNavigationTests.Every_section_is_reachable_in_at_most_two_actions_from_any_workspace_and_state`, `Routes_for_typical_cases` | PASSED |
| AC-UX-04 | Автоматика PASSED: `Every_density_keeps_the_UX07_minimums_at_100_percent`, `Shell_text_is_never_below_10px_in_any_density`, `View_text_is_never_below_10px`; харнесс: текст ≥ 10 px во всех 42 сценах. Снимки ждут пользователя | NOT RUN |
| AC-UX-05 | Автоматика PASSED: контраст токенов ≥ 4,5:1, индикаторов ≥ 3:1, текста таблицы ≥ 4,5:1. Контраст на картинке харнесс не проверяет. Снимки ждут пользователя | NOT RUN |
| AC-UX-06 | `Origin_is_carried_by_a_sign_or_a_word_not_only_by_colour`, `Estimate_without_strength_is_a_question_mark`, `View_shows_an_unsaved_mark_with_a_sign_and_a_caption`, `Memory_only_shows_its_reason_with_a_sign`, `Signs_with_meaning_are_icons_not_font_glyphs` | PASSED |
| AC-UX-07 | Автоматика PASSED: `UX_10_digits_have_one_width_in_the_cell_renderer`, `T_UI_04_*` (2). Признак FAIL «табличные цифры» — 33 в каждом прогоне харнесса окна: `TextBlock` вне рендерера ячеек (очередь Pit Wall, подпись прореживания, числа над таблицей Стратега). UX-08 опирается и на B-10, а он нестабилен. Решает пользователь | NOT RUN |
| AC-UX-08 | Порог ≤ 100 мс p95 (UX-05) не замерялся. Есть только структурные тесты `A_click_on_a_row_reaches_every_panel_in_the_same_call`, `Team_focus_keeps_two_tables_and_the_charts_on_one_selection_and_sends_nothing` | NOT RUN |
| AC-UX-09 | `Net_header_is_two_lines_and_never_takes_the_place_of_LT01_LT02`, `The_word_factual_appears_nowhere_in_the_table`, `Header_reads_NET_with_its_second_line…` | PASSED |
| AC-UX-10 | `PW_09_typical_partial_takes_four_actions`, `UX04_undo_is_one_action…`, `T_UI_05_*` (3), `UX15_*` (2) | PASSED |
| AC-UX-11 | Автоматика PASSED: масштаб 80–200 %, три плотности, минимумы UX-07, свои колонки. Снимки плотностей ждут пользователя | NOT RUN |
| AC-UX-12 | Снимки 1920 × 1080, 2560 × 1440, 3440 × 1440, 3840 × 2160 (100 %, 150 % Windows, `UiScale` 150 %) — решение пользователя | NOT RUN |

### 10. Визуальные снимки

Папка вне репозитория: `%USERPROFILE%\Documents\ApexHUD-acceptance\2026-12-08-337b7bf\`. Сборка Release `337b7bf`, код совпадает с `5bb236e`. Подпапки:
- `window`, `window-run2` — харнесс окна `--racecontrol`, два прогона, по 42 PNG `rcw-<сцена>.png` и `rc-window-check.txt`;
- `sections` — харнесс `--racecontrol-sections`: 33 PNG `rc-<сцена>.png`, ещё 3 сцены NOT RUN (без PNG), отчёт `rc-sections-check.txt`.

Автоматические признаки — не приёмка ([12 §8](docs/race-control/12-TEST-PLAN.md)):
- **Окно**, в каждом прогоне: 528 OK, 37 FAIL, 42 WARN, 0 сцен NOT RUN; по сценам прогоны совпадают. FAIL: 33 — UX-10, табличные цифры; 4 — UX-01.
- **Разделы**: 278 OK, 0 FAIL, 30 WARN, 3 сцены NOT RUN — `mark-failed`, `recording-status`, `strategy`. Причины NOT RUN в файле устарели: статус записи (UI-09), стратегия (INT-01, MATH-02) и отметка `Failed` (HIST-06, `DurabilityState.Failed`) уже есть в коде; эти виды показаны в харнессе окна (backlog QA-13).
- **WARN** — обрезанный текст. Харнесс помечает его «по замыслу», но не всё здесь безобидно; решает пользователь:
  - подписи «Настройки», «Менеджер», «до финиша · по измеренному расходу»;
  - **число «+254.4» в панели стратегии обрезано** (нужно 41,4 DIP, есть 40) в 18 сценах окна: все `strategist-*`, `strategist-map`, `engineer`. Обрезанное число касается AC-M-05 и AC-UX-07;
  - `rc-s01-track` (название трассы) и `rc-s01-leader` (лидер, 5 сцен: late-join, late-join-timing, mark-failed, recording-memory-only, strategist-1920x1080-large) шириной 0 DIP.

Статус всех 117 PNG — **ждёт пользователя** (в счёте §4 — NOT RUN). В таблице — число строк FAIL / WARN по сценам, у FAIL указан признак.

| Сцена | `window`, `window-run2` (`rcw-`) | `sections` (`rc-`) | Статус |
|---|---|---|---|
| empty-no-race | 0 / 1 | 0 / 1 | ждёт пользователя |
| no-data-start | 1 UX-10 / 1 | 0 / 1 | ждёт пользователя |
| quality-stale | 0 / 1 | 0 / 1 | ждёт пользователя |
| quality-lost | 0 / 1 | 0 / 1 | ждёт пользователя |
| quality-gaps | 0 / 1 | 0 / 1 | ждёт пользователя |
| quality-gaps-analysis | 0 / 1 | 0 / 1 | ждёт пользователя |
| late-join | 1 UX-10 / 1 | 0 / 1 | ждёт пользователя |
| late-join-timing | 0 / 1 | 0 / 1 | ждёт пользователя |
| mark-pending | 1 UX-10 / 1 | 0 / 1 | ждёт пользователя |
| mark-memory-only | 1 UX-10 / 1 | 0 / 1 | ждёт пользователя |
| mark-failed | 1 UX-10 / 1 | NOT RUN, PNG нет | ждёт пользователя |
| marks-all-kinds | 1 UX-10 / 1 | 0 / 1 | ждёт пользователя |
| marks-all-kinds-timing | 1 UX-10 / 1 | 0 / 1 | ждёт пользователя |
| recording-on | 1 UX-10 / 1 | — (`recording-status` NOT RUN) | ждёт пользователя |
| recording-memory-only | 1 UX-10 / 1 | — | ждёт пользователя |
| strategy | — | NOT RUN, PNG нет | — |
| pitwall | 1 UX-10 / 1 | 0 / 1 | ждёт пользователя |
| pitwall-queue-more | 1 UX-10 / 1 | 0 / 1 | ждёт пользователя |
| timing-full | 1 UX-10 / 1 | 0 / 1 | ждёт пользователя |
| engineer | 1 UX-10 / 1 | 0 / 1 | ждёт пользователя |
| analysis | 1 UX-10 / 1 | 0 / 1 | ждёт пользователя |
| stints-24h | 1 UX-10 / 1 | 0 / 1 | ждёт пользователя |
| stints-24h-maximized | 0 / 1 | 0 / 1 | ждёт пользователя |
| maximized-stints | 1 UX-01 / 1 | 0 / 1 | ждёт пользователя |
| maximized-pace | 2 UX-10, UX-01 / 1 | 0 / 1 | ждёт пользователя |
| maximized-map | 1 UX-01 / 1 | 0 / 1 | ждёт пользователя |
| strategist-map | 2 UX-10, UX-01 / 1 | 0 / 1 | ждёт пользователя |
| strategist-1920x1080-compact | 1 UX-10 / 1 | 0 / 1 | ждёт пользователя |
| strategist-1920x1080-comfortable | 1 UX-10 / 1 | 0 / 1 | ждёт пользователя |
| strategist-1920x1080-large | 1 UX-10 / 1 | 0 / 0 | ждёт пользователя |
| strategist-1920x1001-compact | 1 UX-10 / 1 | — | ждёт пользователя |
| strategist-1920x1001-comfortable | 1 UX-10 / 1 | — | ждёт пользователя |
| strategist-2560x1440-compact | 1 UX-10 / 1 | 0 / 1 | ждёт пользователя |
| strategist-2560x1440-comfortable | 1 UX-10 / 1 | 0 / 1 | ждёт пользователя |
| strategist-2560x1440-large | 1 UX-10 / 1 | 0 / 0 | ждёт пользователя |
| strategist-3440x1440-comfortable | 1 UX-10 / 1 | 0 / 1 | ждёт пользователя |
| strategist-3840x2160-compact | 1 UX-10 / 1 | — | ждёт пользователя |
| strategist-3840x2160-comfortable | 1 UX-10 / 1 | — | ждёт пользователя |
| strategist-3840x2160-large | 1 UX-10 / 1 | — | ждёт пользователя |
| strategist-3840x2160@150-compact | 1 UX-10 / 1 | 0 / 1 | ждёт пользователя |
| strategist-3840x2160@150-comfortable | 1 UX-10 / 1 | 0 / 1 | ждёт пользователя |
| strategist-3840x2160@150-large | 1 UX-10 / 1 | 0 / 0 | ждёт пользователя |
| strategist-3840x2160-comfortable-ui150 | 1 UX-10 / 1 | — | ждёт пользователя |

### 11. SKIPPED, BLOCKED, NOT RUN: причина и что нужно

| Проверка | Статус | Причина | Что нужно |
|---|---|---|---|
| `ReducerTests` pending tail | SKIPPED | ждёт `ResultsLapsComplete` (CORE-02, Advanced, [DL-025](docs/race-control/DECISION_LOG_RACE_CONTROL.md)) | CORE-02 |
| AC-M-04, 05, AC-UX-01, 04, 05, 07, 11, 12 — снимки | NOT RUN | «визуально верно» решает пользователь | приёмка 117 PNG §10, решения по UX-01 и UX-10 |
| AC-M-12 — C-06 вживую, два монитора | NOT RUN | нужен работающий iRacing; агент его не запускает | §12, п. 2 и 6 |
| AC-M-14 — снимки фазы 2 | NOT RUN | `--capture-screenshots` в фазе 3 не запускался | разрешение пользователя, когда он не за рулём; сравнение с v1.4.0 |
| AC-M-23 — подпункт SC-25 | NOT RUN | утверждения в тесте нет | утверждение в тесте SC-25 или решение пользователя |
| AC-UX-08 — UX-05 ≤ 100 мс p95 | NOT RUN | замер не реализован | замер по 10 §8 в харнессе окна и запуск с разрешения пользователя |
| B-16 / SC-14 24 ч в реальном времени, soak ≥ 8 ч | NOT RUN | класс B | разрешение пользователя, ПК на 8–24 ч без заезда |
| B-09 классы B и C, FPS, CPU/GPU | NOT RUN | класс C — только пользователь с живым iRacing | замер пользователя с Race Control и без |
| B-11 частота перерисовки | NOT RUN | харнесс не замеряет | замер в харнессе |
| B-05, B-06, B-08, B-12, B-13, B-14, B-15 | NOT RUN | B-06, B-08, B-13, B-15 — бюджеты Advanced и Hardening; B-12, B-14 замерены частично (§7); B-05 (пакет журнала) не входит в AC-M-15 и не замерялся в PERF-01 | задачи PERF Advanced и Hardening |
| LV-01…LV-17 | NOT RUN | живой iRacing | сессии пользователя по [03 §4](docs/race-control/03-SDK-CAPABILITY-MATRIX.md) |

BLOCKED в отчёте нет. Живые проверки и классы B, C агенту недоступны; по [12 §1](docs/race-control/12-TEST-PLAN.md) их можно было бы назвать BLOCKED. Здесь они NOT RUN, как в PROGRESS, [DL-062](docs/race-control/DECISION_LOG_RACE_CONTROL.md) и [DL-063](docs/race-control/DECISION_LOG_RACE_CONTROL.md). Пользователь может их выполнить или согласовать как BLOCKED для ACC-M.

### 12. Что пользователю проверить вживую в первую очередь

Агент ничего из этого не запускал.

1. **Сборка запускается.** Release из `5bb236e`; оверлеи работают как в v1.4.0.
2. **C-06 вживую.** При запущенном iRacing открыть Race Control кнопкой Hub, горячей клавишей и из трея. Ожидание:
   - окно появляется без активации;
   - фокус и ввод остаются у iRacing;
   - окно не поверх всех и есть в панели задач.
   Пока это не проверено, C-06 не VERIFIED.
3. **Закрытие окна** не завершает ApexHUD и оверлеи. Повторное открытие показывает ту же историю (AC-M-13).
4. **Запись и восстановление.**
   - Включить запись истории (по умолчанию выключена).
   - Перезапустить ApexHUD посреди гонки.
   - Ожидание: та же линия, разрыв с границами, ручные отметки на месте (AC-M-20, AC-M-23).
   - Журнал: `%AppData%\ApexHUD\racecontrol\live`.
5. **LV-17 на финише.** Меняется ли `SessionState` на клетчатый флаг в том же тике, что и пересечение линии лидером ([DL-052](docs/race-control/DECISION_LOG_RACE_CONTROL.md)).
6. **Второй монитор**, если есть: F11 и Esc, перенос окна, восстановление после отключения монитора (AC-M-12, UX-14).
7. **Классы C и B.** Класс C: FPS сима с Race Control на втором мониторе и без него. Класс B: soak ≥ 8 ч.
8. **Визуальная приёмка** PNG §10.

### 13. Открытые решения пользователя

| Вопрос | Варианты | Где |
|---|---|---|
| B-07: p99 17–29 мс при бюджете 20 мс | инкрементальная стратегия или изменение бюджета | [DL-060](docs/race-control/DECISION_LOG_RACE_CONTROL.md), [DL-061](docs/race-control/DECISION_LOG_RACE_CONTROL.md) |
| UX-01: ответы скрыты в развёрнутом графике; Q5 нет во вкладке «Карта» | замысел или дефект | §9, §10 |
| UX-10: 33 признака пропорциональных цифр вне рендерера ячеек | доработка UI или допустимо | §9, §10 |
| Обрезанное число «+254.4» в панели стратегии (18 сцен) и поля S-01 шириной 0 DIP | доработка UI или допустимо | §10 |
| PERF-04 | пересмотреть после класса B или C | [ui-cost-mvp.md](docs/race-control/results/ui-cost-mvp.md) |
| B-02: +32 Б на тихом кадре изредка под нагрузкой | разбор причины; тест не ослабляется | [PROGRESS](docs/race-control/PROGRESS_RACE_CONTROL.md): «Запуск C16», «Запуск C17», backlog PERF-01-f1; [DL-060](docs/race-control/DECISION_LOG_RACE_CONTROL.md) — кадры с паузой GC или JIT |
| B-10: `ApplyFrame` p99 3,1–5,6 мс при 4 мс | нарезка UI-работы | ui-cost-mvp.md |
| Тесты фазы 2 с реальным временем падают под нагрузкой (`Saver_debounces…` в этом отчёте) | как считать DOD-02 для ACC-M; исправление — по backlog | §3, PROGRESS |
| Живые проверки, классы B и C | выполнить или согласовать как BLOCKED | §11 |

### 14. Backlog

Некритические замечания — раздел «Backlog после MVP» в [PROGRESS](docs/race-control/PROGRESS_RACE_CONTROL.md). Здесь он не копируется. На приёмку MVP влияют пункты §13 и подпункт AC-M-23.

### 15. Отклонения и ограничения отчёта

- Полный прогон — один; упавший тест не перезапускался как замена. Прогон через `--filter` — только диагностика.
- 532 посчитано по `--list-tests`.
- Числа B-09…B-11 — из [ui-cost-mvp.md](docs/race-control/results/ui-cost-mvp.md). Признаки снимков — из файлов проверок харнессов; харнессы в этой задаче не запускались.
- Мутации QA-07M (31 из 31) не входят в критерии MVP. Полный `Invoke-Mutations.ps1` у проверяющего — NOT RUN ([DL-059](docs/race-control/DECISION_LOG_RACE_CONTROL.md)).
