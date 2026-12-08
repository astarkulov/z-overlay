# 14. Бэклог реализации

Статус: **ПЛАН**. Файл сгенерирован из [workflow.json](workflow.json) скриптом `tools/New-Backlog.ps1`. Вручную не правится: меняйте workflow.json, затем запустите генератор и проверку `tools/Test-Workflow.ps1`.

Порядок запуска, владение файлами, слияние и критический путь — [13](13-WORKFLOW-DAG.md). Готовность любой задачи — DoD в [15 §1](15-ACCEPTANCE-CRITERIA.md), в дополнение к пунктам «Готово, когда» ниже. Размеры: S = 1, M = 2, L = 3 условных единицы.

## Сводка

| Задача | Название | Поток | Волна | Размер | Зависит от | Пользователь |
|---|---|---|---|---|---|---|
| [CORE-01](#core-01) | Контракты MVP | CORE | M0 | L | — | — |
| [COMP-01](#comp-01) | Гейт соответствия C-01…C-10 (без C-06) | COMP | M0 | M | — | — |
| [COMP-03](#comp-03) | Оговорка о правилах iRacing | COMP | M0 | S | — | — |
| [QA-02](#qa-02) | Честный пропуск RealData-тестов | QA | M0 | S | — | Q-03 |
| [QA-03](#qa-03) | Расширения симулятора | QA | M0 | L | — | — |
| [PIT-02](#pit-02) | Наблюдение заправки своей машины | PIT | M0 | S | — | — |
| [MATH-06](#math-06) | Оракулы пограничных случаев стратегии (поправка B) | MATH | M0 | M | — | — |
| [TEL-01](#tel-01) | Канал событий и поверхность SnapshotBuilder | TEL | M1 | M | CORE-01 | — |
| [TEL-02](#tel-02) | Ключи YAML, ожидающие круги, режим реплея | TEL | M1 | M | CORE-01 | — |
| [PIT-01](#pit-01) | События пит-визитов | PIT | M1 | M | CORE-01 | — |
| [HIST-01](#hist-01) | Редьюсеры истории (ядро) | HIST | M1 | L | CORE-01 | — |
| [MATH-01](#math-01) | Темп, позиция, остановки | MATH | M1 | L | CORE-01, MATH-06 | — |
| [UI-01](#ui-01) | Окно Race Control и оболочка | UI | M1 | L | CORE-01 | — |
| [INT-02](#int-02) | Компоновщик и очередь наблюдений | INT | M1 | M | CORE-01 | — |
| [MATH-07](#math-07) | Правила 07 §13 по решениям пользователя | MATH | M1 | M | MATH-06 | — |
| [PERF-06](#perf-06) | Исследование нестабильного теста SdkReaderTests | PERF | M1 | S | — | — |
| [STOR-01](#stor-01) | Журнал .rcj | STOR | M1 | L | CORE-01 | — |
| [TEL-03](#tel-03) | Извлечение событий в SnapshotBuilder | TEL | M2 | L | TEL-01, TEL-02, PIT-01, PIT-02, QA-03 | — |
| [HIST-02](#hist-02) | Ручные отметки и шины | HIST | M2 | M | HIST-01 | — |
| [HIST-03](#hist-03) | Поток истории и линии времени (в памяти) | HIST | M2 | L | HIST-01, TEL-01 | — |
| [PIT-03](#pit-03) | Потеря на пите и аномалии стоянки | PIT | M2 | M | CORE-01, MATH-06 | — |
| [UI-02](#ui-02) | Advanced Live Timing | UI | M2 | L | UI-01 | — |
| [UI-03](#ui-03) | Pit Wall | UI | M2 | L | UI-01 | — |
| [VIZ-01](#viz-01) | Stint Timeline, карта, темп (MVP) | VIZ | M2 | L | UI-01 | — |
| [MATH-08](#math-08) | Модели MATH-01 по правилам MATH-07 | MATH | M2 | M | MATH-01, MATH-07 | — |
| [STOR-05](#stor-05) | Манифест и базовое восстановление (MVP) | STOR | M2 | M | STOR-01 | — |
| [QA-12](#qa-12) | Изоляция тестов с замером аллокаций | QA | M2 | S | CORE-01, PIT-01, PIT-02 | — |
| [RPL-05](#rpl-05) | Целостность записи .ahtel | RPL | M2 | M | PERF-06 | — |
| [TEL-04](#tel-04) | Интеграция TelemetryService | TEL | M3 | M | TEL-01 | — |
| [MATH-02](#math-02) | Чистая позиция, алерты, поток стратегии | MATH | M3 | L | MATH-01, PIT-03, HIST-01, MATH-06, MATH-07, MATH-08 | — |
| [UI-04](#ui-04) | Overview, Strategy, Teams, Events и Strategist | UI | M3 | L | UI-02, UI-03, VIZ-01 | — |
| [HIST-06](#hist-06) | Журнал в потоке истории (MVP) | HIST | M3 | M | HIST-03, STOR-05 | — |
| [QA-13](#qa-13) | Ранние снимки разделов UI-02, UI-03, VIZ-01 | QA | M3 | M | UI-02, UI-03, VIZ-01, TEL-03, HIST-03, INT-02 | — |
| [INT-01](#int-01) | Хост, настройки, App, горячая клавиша | INT | M4 | L | TEL-03, TEL-04, HIST-02, HIST-03, MATH-02, INT-02, UI-01 | — |
| [QA-04](#qa-04) | Сценарии MVP сквозь конвейер | QA | M4 | L | TEL-03, TEL-04, HIST-02, HIST-03, MATH-02, PIT-03, INT-02, QA-03 | — |
| [UI-05](#ui-05) | Hub: вход в Race Control и оговорка | UI | M5 | S | INT-01, COMP-03 | — |
| [INT-03](#int-03) | Диагностика Race Control | INT | M5 | S | INT-01 | — |
| [QA-05](#qa-05) | Харнесс снимков Race Control | QA | M5 | M | INT-01, UI-04, QA-13 | Q-04 |
| [QA-07M](#qa-07m) | Мутации MVP | QA | M5 | M | TEL-03, TEL-04, HIST-02, HIST-03, MATH-02, PIT-03, INT-02, QA-04 | — |
| [PERF-01](#perf-01) | Бюджеты MVP (класс A) | PERF | M5 | M | QA-04 | — |
| [INT-08](#int-08) | Хост: явная запись и восстановление (MVP) | INT | M5 | M | INT-01, HIST-06 | — |
| [UI-09](#ui-09) | Запись истории и сохранность отметок в окне | UI | M5 | S | UI-04, INT-01, HIST-06 | — |
| [COMP-02M](#comp-02m) | Гейт MVP и C-06 | COMP | M6 | S | UI-05, INT-03, QA-05, QA-07M, PERF-01, INT-08, UI-09 | — |
| [PERF-03](#perf-03) | Стоимость UI: B-09, B-10 | PERF | M6 | S | QA-05 | Q-04 |
| [QA-11](#qa-11) | Сценарии хранения и потерь MVP | QA | M6 | M | INT-08, UI-09, QA-04 | — |
| [QA-08M](#qa-08m) | Отчёт MVP | QA | M7 | S | COMP-02M, PERF-03, QA-07M, PERF-01, QA-04, QA-02, QA-11, PERF-06 | — |
| [UI-10M](#ui-10m) | Локальные UX-исправления User Preview | UI | M7 | M | UI-04, UI-09, QA-05 | — |
| [ACC-M](#acc-m) | Приёмка MVP | ORCH | M8 | S | QA-08M, UI-10M | ACC-M |
| [CORE-02](#core-02) | Контракты Advanced | CORE | A0 | M | ACC-M | — |
| [MATH-03](#math-03) | Прогноз финиша | MATH | A1 | L | CORE-02, MATH-07 | — |
| [STOR-04](#stor-04) | Экспорт CSV и JSON с обезличиванием | STOR | A1 | M | CORE-02 | Q-07 |
| [VIZ-02](#viz-02) | Pace Analysis, графики отрывов, маркер выезда | VIZ | A1 | L | CORE-02 | — |
| [INT-07](#int-07) | Компоновка Advanced | INT | A1 | M | CORE-02 | — |
| [MATH-04](#math-04) | What-If, выезд из боксов, Undercut/Overcut | MATH | A2 | L | MATH-03 | — |
| [MATH-05](#math-05) | Объяснения изменений и тренд темпа | MATH | A2 | M | MATH-03 | — |
| [UI-06](#ui-06) | Экраны стратегии Advanced | UI | A2 | L | INT-07 | — |
| [UI-07](#ui-07) | Drivers, Post-Race и пространства Advanced | UI | A2 | M | STOR-04, VIZ-02 | — |
| [QA-09](#qa-09) | Сценарии Advanced | QA | A2 | M | MATH-03, INT-07 | — |
| [PERF-05](#perf-05) | Бюджеты Advanced | PERF | A3 | M | MATH-04, INT-07, VIZ-02 | — |
| [QA-07A](#qa-07a) | Мутации Advanced | QA | A3 | M | MATH-04, MATH-05, STOR-04, QA-09 | — |
| [COMP-02A](#comp-02a) | Гейт Advanced | COMP | A3 | S | MATH-04, MATH-05, UI-06, UI-07, QA-09 | — |
| [QA-08A](#qa-08a) | Отчёт Advanced | QA | A4 | S | PERF-05, QA-07A, COMP-02A | — |
| [ACC-A](#acc-a) | Приёмка Advanced | ORCH | A5 | S | QA-08A | ACC-A |
| [CORE-03](#core-03) | Контракты Hardening | CORE | H0 | M | ACC-A | — |
| [RPL-01](#rpl-01) | RecordingId и группы записей | RPL | H1 | M | CORE-03 | — |
| [QA-06](#qa-06) | Гонки 24 и 48 часов | QA | H1 | M | CORE-03 | — |
| [DPI-01](#dpi-01) | DPI: проверка режима и opt-in PerMonitorV2 | INT | H1 | L | CORE-03 | Q-06 |
| [STOR-02](#stor-02) | Чекпоинты, манифест, восстановление | STOR | H2 | L | CORE-03, STOR-05 | — |
| [RPL-02](#rpl-02) | RecordingGroupSource | RPL | H2 | M | RPL-01 | — |
| [HIST-05](#hist-05) | Пространство IracingReplay | HIST | H2 | M | CORE-03 | — |
| [PERF-04](#perf-04) | Окно Race Control в отдельном STA-потоке (условная) | PERF | H2 | M | CORE-03, PERF-03 | — |
| [HIST-04](#hist-04) | Журнал и восстановление в потоке истории | HIST | H3 | L | STOR-02, HIST-06 | — |
| [STOR-03](#stor-03) | Архив, хранение, Корзина | STOR | H3 | M | STOR-02 | — |
| [TEL-05](#tel-05) | Группы записей в TelemetryService | TEL | H3 | M | RPL-02 | — |
| [RPL-03](#rpl-03) | Горизонт H и перемотка истории записи | RPL | H3 | L | RPL-02, STOR-02 | — |
| [INT-04](#int-04) | Хост: запись, восстановление, плейбек | INT | H4 | L | HIST-04, STOR-03, RPL-03, TEL-05, HIST-05, INT-08 | — |
| [RPL-04](#rpl-04) | Индексатор записей | RPL | H4 | M | RPL-03 | — |
| [UI-08](#ui-08) | История, справка, индикатор линии времени | UI | H5 | L | INT-04, RPL-04 | — |
| [PERF-02](#perf-02) | Бюджеты 24–48 часов | PERF | H5 | M | INT-04, RPL-04, QA-06 | Q-04 |
| [QA-10](#qa-10) | Сценарии Hardening | QA | H5 | M | INT-04, RPL-04 | — |
| [INT-06](#int-06) | Диагностика Hardening | INT | H5 | S | INT-04 | — |
| [QA-07H](#qa-07h) | Мутации Hardening | QA | H6 | M | INT-04, RPL-04, QA-10 | — |
| [DOC-01](#doc-01) | Документация Race Control | DOC | H6 | S | UI-08, DPI-01 | — |
| [COMP-02H](#comp-02h) | Гейт Hardening и пересмотр правил | COMP | H6 | S | UI-08, INT-06, DPI-01, PERF-04, RPL-04 | — |
| [QA-08H](#qa-08h) | Итоговый отчёт | QA | H7 | S | QA-07H, DOC-01, COMP-02H, PERF-02, QA-06 | — |
| [ACC-H](#acc-h) | Приёмка Hardening | ORCH | H8 | S | QA-08H | ACC-H |

## MVP

Объём — [04 §9 (MVP)](04-PRODUCT-REQUIREMENTS.md). Приёмка — [15 §2, 15 §5](15-ACCEPTANCE-CRITERIA.md), задача ACC-M.

Критический путь стадии (20 ед.): CORE-01 → MATH-01 → MATH-08 → MATH-02 → INT-01 → INT-08 → QA-11 → QA-08M → ACC-M.

```mermaid
flowchart LR
  subgraph M0["M0"]
    CORE_01["CORE-01 · L"]
    COMP_01["COMP-01 · M"]
    COMP_03["COMP-03 · S"]
    QA_02["QA-02 · S"]
    QA_03["QA-03 · L"]
    PIT_02["PIT-02 · S"]
    MATH_06["MATH-06 · M"]
  end
  subgraph M1["M1"]
    TEL_01["TEL-01 · M"]
    TEL_02["TEL-02 · M"]
    PIT_01["PIT-01 · M"]
    HIST_01["HIST-01 · L"]
    MATH_01["MATH-01 · L"]
    UI_01["UI-01 · L"]
    INT_02["INT-02 · M"]
    MATH_07["MATH-07 · M"]
    PERF_06["PERF-06 · S"]
    STOR_01["STOR-01 · L"]
  end
  subgraph M2["M2"]
    TEL_03["TEL-03 · L"]
    HIST_02["HIST-02 · M"]
    HIST_03["HIST-03 · L"]
    PIT_03["PIT-03 · M"]
    UI_02["UI-02 · L"]
    UI_03["UI-03 · L"]
    VIZ_01["VIZ-01 · L"]
    MATH_08["MATH-08 · M"]
    STOR_05["STOR-05 · M"]
    QA_12["QA-12 · S"]
    RPL_05["RPL-05 · M"]
  end
  subgraph M3["M3"]
    TEL_04["TEL-04 · M"]
    MATH_02["MATH-02 · L"]
    UI_04["UI-04 · L"]
    HIST_06["HIST-06 · M"]
    QA_13["QA-13 · M"]
  end
  subgraph M4["M4"]
    INT_01["INT-01 · L"]
    QA_04["QA-04 · L"]
  end
  subgraph M5["M5"]
    UI_05["UI-05 · S"]
    INT_03["INT-03 · S"]
    QA_05["QA-05 · M"]
    QA_07M["QA-07M · M"]
    PERF_01["PERF-01 · M"]
    INT_08["INT-08 · M"]
    UI_09["UI-09 · S"]
  end
  subgraph M6["M6"]
    COMP_02M["COMP-02M · S"]
    PERF_03["PERF-03 · S"]
    QA_11["QA-11 · M"]
  end
  subgraph M7["M7"]
    QA_08M["QA-08M · S"]
    UI_10M["UI-10M · M"]
  end
  subgraph M8["M8"]
    ACC_M["ACC-M · S"]
  end
  CORE_01 --> TEL_01
  CORE_01 --> TEL_02
  CORE_01 --> PIT_01
  CORE_01 --> HIST_01
  CORE_01 --> MATH_01
  MATH_06 --> MATH_01
  CORE_01 --> UI_01
  CORE_01 --> INT_02
  MATH_06 --> MATH_07
  CORE_01 --> STOR_01
  TEL_01 --> TEL_03
  TEL_02 --> TEL_03
  PIT_01 --> TEL_03
  PIT_02 --> TEL_03
  QA_03 --> TEL_03
  HIST_01 --> HIST_02
  HIST_01 --> HIST_03
  TEL_01 --> HIST_03
  CORE_01 --> PIT_03
  MATH_06 --> PIT_03
  UI_01 --> UI_02
  UI_01 --> UI_03
  UI_01 --> VIZ_01
  MATH_01 --> MATH_08
  MATH_07 --> MATH_08
  STOR_01 --> STOR_05
  TEL_01 --> TEL_04
  MATH_01 --> MATH_02
  PIT_03 --> MATH_02
  HIST_01 --> MATH_02
  MATH_06 --> MATH_02
  MATH_07 --> MATH_02
  MATH_08 --> MATH_02
  UI_02 --> UI_04
  UI_03 --> UI_04
  VIZ_01 --> UI_04
  HIST_03 --> HIST_06
  STOR_05 --> HIST_06
  TEL_03 --> INT_01
  TEL_04 --> INT_01
  HIST_02 --> INT_01
  HIST_03 --> INT_01
  MATH_02 --> INT_01
  INT_02 --> INT_01
  UI_01 --> INT_01
  TEL_03 --> QA_04
  TEL_04 --> QA_04
  HIST_02 --> QA_04
  HIST_03 --> QA_04
  MATH_02 --> QA_04
  PIT_03 --> QA_04
  INT_02 --> QA_04
  QA_03 --> QA_04
  INT_01 --> UI_05
  COMP_03 --> UI_05
  INT_01 --> INT_03
  UI_02 --> QA_13
  UI_03 --> QA_13
  VIZ_01 --> QA_13
  TEL_03 --> QA_13
  HIST_03 --> QA_13
  INT_02 --> QA_13
  INT_01 --> QA_05
  UI_04 --> QA_05
  QA_13 --> QA_05
  TEL_03 --> QA_07M
  TEL_04 --> QA_07M
  HIST_02 --> QA_07M
  HIST_03 --> QA_07M
  MATH_02 --> QA_07M
  PIT_03 --> QA_07M
  INT_02 --> QA_07M
  QA_04 --> QA_07M
  QA_04 --> PERF_01
  INT_01 --> INT_08
  HIST_06 --> INT_08
  UI_04 --> UI_09
  INT_01 --> UI_09
  HIST_06 --> UI_09
  UI_05 --> COMP_02M
  INT_03 --> COMP_02M
  QA_05 --> COMP_02M
  QA_07M --> COMP_02M
  PERF_01 --> COMP_02M
  INT_08 --> COMP_02M
  UI_09 --> COMP_02M
  QA_05 --> PERF_03
  CORE_01 --> QA_12
  PIT_01 --> QA_12
  PIT_02 --> QA_12
  PERF_06 --> RPL_05
  INT_08 --> QA_11
  UI_09 --> QA_11
  QA_04 --> QA_11
  COMP_02M --> QA_08M
  PERF_03 --> QA_08M
  QA_07M --> QA_08M
  PERF_01 --> QA_08M
  QA_04 --> QA_08M
  QA_02 --> QA_08M
  QA_11 --> QA_08M
  PERF_06 --> QA_08M
  UI_04 --> UI_10M
  UI_09 --> UI_10M
  QA_05 --> UI_10M
  QA_08M --> ACC_M
  UI_10M --> ACC_M
  classDef crit stroke-width:3px
  class CORE_01,MATH_01,MATH_08,MATH_02,INT_01,INT_08,QA_11,QA_08M,ACC_M crit
```

Жирная рамка — критический путь. Зависимости от прошлой стадии не показаны: каждая стадия начинается после приёмки предыдущей.

### Волна M0 — Контракты, гейт, симулятор

<a id="core-01"></a>

#### CORE-01. Контракты MVP

`CORE` · размер L · зависит от: — · параллельно с: COMP-01, COMP-03, QA-02, QA-03, PIT-02, MATH-06

Зафиксировать типы, через которые работают все потоки: конверт и каталог событий, полезные нагрузки, идентичность, происхождение и свежесть, буфер кадра, канал, представления, команды, состояние истории, снимок стратегии, кадр компоновщика. Только типы и инварианты.

- **Входы:** [05 §3](05-SYSTEM-ARCHITECTURE.md), [05 §4](05-SYSTEM-ARCHITECTURE.md), [05 §6.1](05-SYSTEM-ARCHITECTURE.md), [05 §7](05-SYSTEM-ARCHITECTURE.md), [05 §7.5](05-SYSTEM-ARCHITECTURE.md), [05 §12](05-SYSTEM-ARCHITECTURE.md), [06 §4](06-DATA-MODEL-AND-STORAGE.md), [06 §5](06-DATA-MODEL-AND-STORAGE.md), [06 §14](06-DATA-MODEL-AND-STORAGE.md), [03 §2](03-SDK-CAPABILITY-MATRIX.md), [04 §3](04-PRODUCT-REQUIREMENTS.md), [04 §5](04-PRODUCT-REQUIREMENTS.md), [04 §6.1](04-PRODUCT-REQUIREMENTS.md), [04 §10](04-PRODUCT-REQUIREMENTS.md), [07 §1](07-STRATEGY-MATHEMATICS.md), [10 §12](10-UI-UX-SPECIFICATION.md)
- **Создаёт:** `Core/RaceControl/Contracts/RaceEvent.cs`, `Core/RaceControl/Contracts/RaceEventKind.cs`, `Core/RaceControl/Contracts/Payloads.cs`, `Core/RaceControl/Contracts/Identity.cs`, `Core/RaceControl/Contracts/ValueOrigin.cs`, `Core/RaceControl/Contracts/RaceEventBuffer.cs`, `Core/RaceControl/Contracts/IRaceEventChannel.cs`, `Core/RaceControl/Contracts/Views.cs`, `Core/RaceControl/Contracts/LiveRaceSample.cs`, `Core/RaceControl/Contracts/Commands.cs`, `Core/RaceControl/Contracts/HistoryState.cs`, `Core/RaceControl/Contracts/StrategySnapshot.cs`, `Core/RaceControl/Contracts/RaceControlFrame.cs`, `Core/RaceControl/Contracts/Persistence.cs`, `tests/ApexHUD.Tests/RaceControl/Contracts/ContractTests.cs`
- **Меняет:** —
- **Выходы:** Contracts v1 — заморожены до A0; поле, которого не хватает исполнителю, добавляет только CORE-задача
- **Тесты:** ContractTests: размер RaceEventDraft фиксирован; значения enum заданы явными числами; естественные ключи 05 §4.2 различают дубликаты; RaceEventBuffer не аллоцирует при записи
- **Критерии приёмки:** AC-M-01, AC-M-05, AC-M-20, AC-M-21
- **Риски:** R-09

Готово, когда:
- каждый вид события 05 §4.2 имеет полезную нагрузку и естественный ключ
- ValueOrigin и Freshness — как в 03 §2
- RowModel покрывает M-колонки LT-xx из 04 §5
- каждой отметке PW-01…PW-10 соответствует значение ObservationKind
- нет логики потоков, IO и времени системы
- XML-комментарии ссылаются на разделы документов
- поправка A (06 §14): Persistence.cs — JournalPosition, минимальный RaceManifest (TimelineId, RaceKey, статус Active/Closed/Recovered/Aborted/Incomplete, formatVersion), DurabilityState отметки (Pending, Durable, Failed, MemoryOnly) в представлении отметки, команда SetHistoryRecording, состояние записи в HistoryState (Off, Recording, MemoryOnly с причиной)
- поправка C (05 §7.5): состояние канала содержит накопленный разрыв (from/to ExtractorSeq и SessionTime, dropped u64, SourceGeneration); HistoryState различает линию Incomplete с причиной
- поправка E (10 §12): в Views — DensityMode (Compact, Comfortable, Large); числа в RowModel без форматирования (форматирует UI)
- доработка (DL-035, ветка rc/CORE-01-f1): Enum.IsDefined убран с горячего пути контрактов (конструктор RaceEvent, RaceEventDraft.Create, CheckPayloadType, ToMarker) — после каждой сборки мусора он выделяет 288 Б (отчёт PERF-06, раздел 3.2); проверка допустимого вида события без выделений (диапазон или таблица), поведение для недопустимых значений то же (ArgumentOutOfRangeException); тест: после GC.Collect первый вызов создания события выделяет 0 Б; версия контрактов не меняется (только реализация проверки)

<a id="comp-01"></a>

#### COMP-01. Гейт соответствия C-01…C-10 (без C-06)

`COMP` · размер M · зависит от: — · параллельно с: CORE-01, COMP-03, QA-02, QA-03, PIT-02, MATH-06

Автоматические проверки 02 §7.1 в обычном прогоне CI.

- **Входы:** [02 §4](02-IRACING-COMPLIANCE.md), [02 §7](02-IRACING-COMPLIANCE.md)
- **Создаёт:** `tests/ApexHUD.Tests/Compliance/ComplianceGateTests.cs`, `tests/ApexHUD.Tests/Compliance/PInvokeAllowlist.cs`, `tests/ApexHUD.Tests/Compliance/ForbiddenApis.cs`, `tests/ApexHUD.Tests/Compliance/SourceScanner.cs`
- **Меняет:** —
- **Выходы:** гейт C-01…C-05, C-07…C-10; C-06 добавляет COMP-02M, когда появится окно
- **Тесты:** T-COMP-01…05, T-COMP-07…10
- **Критерии приёмки:** AC-M-18, AC-M-19
- **Риски:** R-12

Готово, когда:
- гейт зелёный на текущем main
- для каждой проверки есть отрицательный пример внутри теста, доказывающий, что нарушение ловится
- allowlist равен набору P/Invoke из 02 §4.1, новых записей нет
- проверки по точным именам API, не по подстроке hook (ForegroundWatcher разрешён, 02 §4.2)
- сканер пропускает .claude/, bin/, obj/
- [Trait("Category","Compliance")]

<a id="comp-03"></a>

#### COMP-03. Оговорка о правилах iRacing

`COMP` · размер S · зависит от: — · параллельно с: CORE-01, COMP-01, QA-02, QA-03, PIT-02, MATH-06

Текст об остаточном риске для README и окна «О программе», без заявлений об одобрении.

- **Входы:** [02 §1](02-IRACING-COMPLIANCE.md), [02 §8](02-IRACING-COMPLIANCE.md)
- **Создаёт:** `Core/RaceControl/ComplianceText.cs`, `tests/ApexHUD.Tests/Compliance/ComplianceTextTests.cs`
- **Меняет:** `README.md`
- **Чужие файлы:** `README.md` (владелец DOC: у DOC нет задач в MVP; владелец README на стадии MVP — COMP)
- **Выходы:** ComplianceText — строки для Hub (UI-05) и справки (UI-08)
- **Тесты:** ComplianceTextTests: в README.md и ComplianceText.cs нет формулировок об одобрении iRacing и о гарантии отсутствия бана (RU и EN)
- **Критерии приёмки:** AC-M-18
- **Риски:** R-12

Готово, когда:
- README: раздел о пассивном чтении SDK и остаточном риске
- текст не обещает одобрения и защиты от бана

<a id="qa-02"></a>

#### QA-02. Честный пропуск RealData-тестов

`QA` · размер S · зависит от: — · параллельно с: CORE-01, COMP-01, COMP-03, QA-03, PIT-02, MATH-06

Тесты Category=RealData без каталога .ibt становятся SKIPPED, а не PASSED.

- **Входы:** [12 §1](12-TEST-PLAN.md)
- **Создаёт:** `tests/ApexHUD.Tests/Support/TestStatus.cs`, `tests/ApexHUD.Tests/Support/TestStatusTests.cs`
- **Меняет:** `tests/ApexHUD.Tests/CornerSpeedRealDataTests.cs`, `tests/ApexHUD.Tests/FuelRealDataTests.cs`, `tests/ApexHUD.Tests/PitStateRealDataTests.cs`, `tests/ApexHUD.Tests/RelativeRealDataTests.cs`, `tests/ApexHUD.Tests/TrackMapRealDataTests.cs`, `tests/ApexHUD.Tests/ApexHUD.Tests.csproj`
- **Выходы:** механизм SKIPPED для всех следующих тестов с отсутствующими входными данными
- **Тесты:** существующие RealData-тесты: с каталогом — выполняются как раньше, без каталога — SKIPPED
- **Критерии приёмки:** AC-M-14
- **Риски:** —
- **Нужен пользователь:** Q-03 — тестовый пакет Xunit.SkippableFact. Без ответа: без пакета: помощник TestStatus, csproj не меняется

Готово, когда:
- доработка (решение оркестратора, DL-010): тест SkipReportingMessageBus с поддельной шиной — только TestSkippedException становится Skipped, любое другое исключение остаётся FAILED; FuelRealDataTests при каталоге без пригодных .ibt — SKIPPED, а не пустой PASSED; docs/TESTING.md описывает новое поведение
- без каталога .ibt — SKIPPED в trx (пакет) или в TestResults/status.json (помощник)
- число тестов фазы 2 не уменьшилось, ни одна проверка не ослаблена
- csproj меняется, только если пользователь разрешил пакет

<a id="qa-03"></a>

#### QA-03. Расширения симулятора

`QA` · размер L · зависит от: — · параллельно с: CORE-01, COMP-01, COMP-03, QA-02, PIT-02, MATH-06

Симулятор порождает всё, что нужно сценариям SC-01…SC-22.

- **Входы:** [01 §3.4](01-PHASE2-INTEGRATION.md), [01 §4 (P3-I10)](01-PHASE2-INTEGRATION.md), [12 §4](12-TEST-PLAN.md)
- **Создаёт:** `Core/Telemetry/Simulation/EnduranceScenarios.cs`, `tests/ApexHUD.Tests/RaceControl/Simulation/SimulatorExtensionTests.cs`
- **Меняет:** `Core/Telemetry/Simulation/RaceSimulator.cs`
- **Выходы:** именованные сценарии SC-xx с параметрами из 12 §4, SimDriverSwap, SimTeam
- **Тесты:** SimulatorExtensionTests: детерминизм по Seed (два прогона — равные кадры), смена пилота в том же CarIdx, переиспользование CarIdx, ScenarioTests — без изменений
- **Критерии приёмки:** AC-M-01, AC-M-03
- **Риски:** R-01

Готово, когда:
- командная гонка (TeamRacing, TeamID, TeamName)
- смена пилота: новый UserID и UserName в том же CarIdx, SessionInfoVersion++, таймер 30 с
- переиспользование CarIdx
- CarIdxTireCompound
- короткие доливы и stop-and-go соперников
- старт записи с середины гонки
- 24 ч без темпа
- существующие 13 сценариев не меняют поведения; расхождение описания telemetry-loss решено правкой описания или новым сценарием

<a id="pit-02"></a>

#### PIT-02. Наблюдение заправки своей машины

`PIT` · размер S · зависит от: — · параллельно с: CORE-01, COMP-01, COMP-03, QA-02, QA-03, MATH-06

Завершённая заправка доступна второму потребителю, не ломая TakeNewRefuelMeasurement.

- **Входы:** [01 §3.2](01-PHASE2-INTEGRATION.md), [01 §4 (P3-I03)](01-PHASE2-INTEGRATION.md)
- **Создаёт:** `tests/ApexHUD.Tests/RaceControl/Pit/RefuelObservationTests.cs`
- **Меняет:** `Core/Telemetry/FuelTracker.cs`
- **Выходы:** RefuelObservation (начало, конец, литры, скорость) — одноразовая очередь
- **Тесты:** RefuelObservationTests, FuelTrackerTests и FuelRealDataTests — без правок
- **Критерии приёмки:** AC-M-10
- **Риски:** R-01

Готово, когда:
- очередь отдельно от TakeNewRefuelMeasurement
- формулы FuelTracker и FuelTelemetry не меняются

<a id="math-06"></a>

#### MATH-06. Оракулы пограничных случаев стратегии (поправка B)

`MATH` · размер M · зависит от: — · параллельно с: CORE-01, COMP-01, COMP-03, QA-02, QA-03, PIT-02

Независимые числовые оракулы E10 и далее для случаев 07 §13 — до появления кода стратегии, чтобы ожидаемые значения не зависели от проверяемых реализаций.

- **Входы:** [07 §2](07-STRATEGY-MATHEMATICS.md), [07 §4](07-STRATEGY-MATHEMATICS.md), [07 §5](07-STRATEGY-MATHEMATICS.md), [07 §7](07-STRATEGY-MATHEMATICS.md), [07 §8](07-STRATEGY-MATHEMATICS.md), [07 §12](07-STRATEGY-MATHEMATICS.md), [07 §13](07-STRATEGY-MATHEMATICS.md), [12 §3](12-TEST-PLAN.md)
- **Создаёт:** —
- **Меняет:** `docs/race-control/07-STRATEGY-MATHEMATICS.md`, `docs/race-control/tools/Verify-Oracles.ps1`
- **Чужие файлы:** `docs/race-control/07-STRATEGY-MATHEMATICS.md` (владелец ORCH: оракулы живут в 07 §13; оркестратор не правит 07, пока идёт задача); `docs/race-control/tools/Verify-Oracles.ps1` (владелец ORCH: независимый пересчёт новых оракулов)
- **Выходы:** оракулы E10 и далее в 07 §13 с входами, ручным расчётом и ожидаемыми числами, Verify-Oracles.ps1 печатает и сверяет их
- **Тесты:** Verify-Oracles.ps1: каждое число E10 и далее совпадает с 07 §13, T-MATH-21…26 — литералы для MATH-01, MATH-02, PIT-03, MATH-03
- **Критерии приёмки:** AC-M-22
- **Риски:** —

Готово, когда:
- каждый из 14 случаев 07 §13 покрыт оракулом или явным инвариантом с числовым примером
- входы каждого примера заданы полностью (темпы, прогресс, длины стинтов, время до конца), расчёт по шагам в тексте
- пересчёт в Verify-Oracles.ps1 написан независимо от текста (не копирует промежуточные числа) и сверяет результат с 07 §13; E1–E9 не меняются
- для «неизвестное не улучшает позицию» — пример, где наивное «0 остановок» дало бы лучшую позицию, и ожидаемый диапазон
- для гонки на время — смена абсолютного лидера в последнем круге и равенство прогнозных времён с правилом ничьей
- не трогает код ApexHUD

### Волна M1 — Канал, движки, редьюсеры, математика, окно

<a id="tel-01"></a>

#### TEL-01. Канал событий и поверхность SnapshotBuilder

`TEL` · размер M · зависит от: CORE-01 · параллельно с: TEL-02, PIT-01, HIST-01, MATH-01, UI-01, INT-02, MATH-07, PERF-06, STOR-01

SPSC-канал с честными разрывами и флаг EmitRaceEvents без извлечения.

- **Входы:** [05 §7.1](05-SYSTEM-ARCHITECTURE.md), [05 §7.2](05-SYSTEM-ARCHITECTURE.md), [05 §7.5](05-SYSTEM-ARCHITECTURE.md), [05 §12](05-SYSTEM-ARCHITECTURE.md), [11 §2 (B-02, B-03, B-16)](11-PERFORMANCE-ARCHITECTURE.md)
- **Создаёт:** `Core/RaceControl/Extraction/RaceEventChannel.cs`, `tests/ApexHUD.Tests/RaceControl/Channel/RaceEventChannelTests.cs`
- **Меняет:** `Core/Telemetry/SnapshotBuilder.cs`
- **Выходы:** RaceEventChannel : IRaceEventChannel, BuildOptions.EmitRaceEvents, SnapshotBuilder.Events (очищается в начале Build, пока пустой)
- **Тесты:** T-CHAN-01…08, SC-16 (уровень канала), SC-23 (уровень канала), T-EXT-08 (0 аллокаций при EmitRaceEvents = false)
- **Критерии приёмки:** AC-M-02, AC-M-14, AC-M-15, AC-M-21
- **Риски:** R-01

Готово, когда:
- кольцо 8192 без блокировок, TryWrite не блокирует
- поправка C (05 §7.5): переполнение RaceEventBuffer внутри кадра попадает в тот же накопленный разрыв; Complete отдаёт накопленный разрыв читателю в обход кольца; смена поколения закрывает разрыв в старом поколении; счётчик потерь u64 без переполнения; ExtractorSeq продолжается после переподключения
- при переполнении — счётчик; первым после освобождения пишется TelemetryGapDetected{ChannelOverflow, from, to, dropped}
- ExtractorSeq монотонен
- при EmitRaceEvents = false поведение и аллокации SnapshotBuilder как в v1.4.0, 532 теста проходят
- доработка (DL-020, ветка rc/TEL-01-f1): классы с замерами аллокаций — в коллекции AllocationSensitive (QA-12)
- доработка 2 (DL-035, ветка rc/TEL-01-f2): EmitRaceEventsOff_AddsNoAllocationPerFrame измеряет окна A и B внутри GC.TryStartNoGCRegion с запасом больше выделений окна (отчёт PERF-06, разделы 3.5 и 7); если область не удержалась (сборка мусора в окне), тест падает с явным сообщением об этом, без повтора; утверждение allocA == allocB и число кадров не меняются; мутация «Build при выключенном флаге выделяет на кадр» по-прежнему ловится

<a id="tel-02"></a>

#### TEL-02. Ключи YAML, ожидающие круги, режим реплея

`TEL` · размер M · зависит от: CORE-01 · параллельно с: TEL-01, PIT-01, HIST-01, MATH-01, UI-01, INT-02, MATH-07, PERF-06, STOR-01

Входные данные экстрактора, которые не зависят от движков.

- **Входы:** [01 §3.1](01-PHASE2-INTEGRATION.md), [05 §5](05-SYSTEM-ARCHITECTURE.md), [07 §2.3](07-STRATEGY-MATHEMATICS.md), [03 §3.1](03-SDK-CAPABILITY-MATRIX.md)
- **Создаёт:** `Core/RaceControl/Extraction/PendingLapTable.cs`, `Core/RaceControl/Extraction/ReplayModeDetector.cs`, `tests/ApexHUD.Tests/RaceControl/Extraction/YamlKeysTests.cs`, `tests/ApexHUD.Tests/RaceControl/Extraction/PendingLapTableTests.cs`, `tests/ApexHUD.Tests/RaceControl/Extraction/ReplayModeDetectorTests.cs`
- **Меняет:** `Core/Telemetry/IRacingYamlParser.cs`
- **Выходы:** новые поля YamlSessionMeta и ResultsPositions, PendingLapTable, ReplayModeDetector (NotReplay, LiveEdge, Replay)
- **Тесты:** T-EXT-02, YamlKeysTests, ReplayModeDetectorTests, SessionInfoRecoveryTests и CarIdentityTests — без правок
- **Критерии приёмки:** AC-M-01, AC-M-03
- **Риски:** R-08

Готово, когда:
- ключи 01 §3.1 читаются, отсутствующий ключ → null
- кодировка cp1252 не меняется (LV-12)
- круг выпускается по обновлению CarIdxLastLapTime, через 3 с или на следующем пересечении, с источником времени
- живым считается только IsReplayPlaying = 0; порог живого края — параметр, BLOCKED до LV-01

<a id="pit-01"></a>

#### PIT-01. События пит-визитов

`PIT` · размер M · зависит от: CORE-01 · параллельно с: TEL-01, TEL-02, HIST-01, MATH-01, UI-01, INT-02, MATH-07, PERF-06, STOR-01

PitStateTracker пишет переходы визита в буфер кадра и классифицирует визиты, которые сейчас закрываются молча.

- **Входы:** [01 §3.2](01-PHASE2-INTEGRATION.md), [01 §4 (P3-I04)](01-PHASE2-INTEGRATION.md), [07 §4.1](07-STRATEGY-MATHEMATICS.md), [05 §5](05-SYSTEM-ARCHITECTURE.md)
- **Создаёт:** `tests/ApexHUD.Tests/RaceControl/Pit/PitVisitEventsTests.cs`
- **Меняет:** `Core/Telemetry/Engines/PitStateTracker.cs`
- **Выходы:** перегрузка Update(..., RaceEventBuffer? events), виды визита Garage и Unknown
- **Тесты:** T-EXT-03, T-EXT-04, PitStateTests и PitStateRealDataTests — без правок
- **Критерии приёмки:** AC-M-01, AC-M-07
- **Риски:** R-01

Готово, когда:
- порядок событий: въезд → стоянка → выезд → итог
- номер визита, время и доля круга въезда и выезда, начало и конец стоянки
- уход из мира → Garage, выезд в разрыве > 2 с → Unknown
- пороги MinStopSeconds, StillToleranceMeters, ExitConfirmSeconds, MaxUpdateGapSeconds и счётчики не меняются
- без событий — без аллокаций

<a id="hist-01"></a>

#### HIST-01. Редьюсеры истории (ядро)

`HIST` · размер L · зависит от: CORE-01 · параллельно с: TEL-01, TEL-02, PIT-01, MATH-01, UI-01, INT-02, MATH-07, PERF-06, STOR-01

Чистые детерминированные редьюсеры: идентичность, круги, визиты, стинты, флаги, разрывы и покрытие.

- **Входы:** [05 §3](05-SYSTEM-ARCHITECTURE.md), [05 §6](05-SYSTEM-ARCHITECTURE.md), [05 §7.3](05-SYSTEM-ARCHITECTURE.md), [06 §5](06-DATA-MODEL-AND-STORAGE.md), [07 §2.3](07-STRATEGY-MATHEMATICS.md)
- **Создаёт:** `Core/RaceControl/History/Reducers/RaceReducer.cs`, `Core/RaceControl/History/Reducers/IdentityReducer.cs`, `Core/RaceControl/History/Reducers/LapReducer.cs`, `Core/RaceControl/History/Reducers/PitReducer.cs`, `Core/RaceControl/History/Reducers/StintReducer.cs`, `Core/RaceControl/History/Reducers/FlagReducer.cs`, `Core/RaceControl/History/Reducers/GapReducer.cs`, `Core/RaceControl/History/CanonicalHash.cs`, `tests/ApexHUD.Tests/RaceControl/History/ReducerTests.cs`, `tests/ApexHUD.Tests/RaceControl/History/IdentityTests.cs`, `tests/ApexHUD.Tests/RaceControl/History/CanonicalHashTests.cs`
- **Меняет:** —
- **Выходы:** RaceReducer.Apply, CanonicalHash — хеш канонической сериализации состояния
- **Тесты:** T-HIST-01, T-HIST-02, T-HIST-03, T-HIST-06, T-HIST-07, T-HIST-09, T-HIST-10
- **Критерии приёмки:** AC-M-01, AC-M-07
- **Риски:** R-03, R-07

Готово, когда:
- Apply без времени системы, случайности и IO
- дубликат по естественному ключу не меняет состояние и считается
- лучший источник времени круга заменяет худший
- стинты выводятся из визитов
- поздний вход: Coverage = PartialStart, счётчики «≥», круги до подключения не создаются
- EntryIdentityChanged закрывает стинт и визит с «конец неизвестен»
- OwnEntryId не зависит от камеры
- CanonicalHash не зависит от порядка словарей и не использует код редьюсеров
- доработка (DL-021, ветка rc/HIST-01-f1): явная очистка OwnEntryId пользователем не перекрывается последующим Auto; повтор ResultsSnapshotObserved после разрыва и устаревший снимок (v5 после v6) не меняют BackfilledLaps и покрытие — монотонность по участнику без правки контрактов, иначе BLOCKED с предложением для CORE-02; разрыв ProcessRestart в несколько часов (06 §14.4): открытый стинт и визит до разрыва — PartialEnd / конец неизвестен, после — PartialStart; круги разрыва — только Backfilled без времени, визиты в разрыве не создаются
- доработка 2 (DL-025, ветка rc/HIST-01-f2): разрыв наблюдения любой причины делит стинт так же, как ProcessRestart, если его длительность по SessionTime не меньше кратчайшего наблюдённого времени пит-лейна Λ_min в гонке (без наблюдений — 60 с, подписанное допущение); деление не создаёт визит и не считается остановкой; GapReducer.ObservedFrom не теряет наблюдённый до короткого разрыва въезд в пит (флаг PitIn круга сохраняется, если въезд наблюдался); RaceReducer.cs не меняется (его меняет HIST-02)
- уточнение доработки 2 (DL-027, решение пользователя): порог Λ_min / 60 с — только эвристика границы стинта, не доказательство отсутствия обслуживания; три понятия раздельно (05 §7.3): разрыв наблюдения (факт с границами и причиной), граница стинта (решение редьюсера), неопределённость обслуживания (было ли топливо, шины, ремонт); машина на пит-лейне или в боксе на любой границе разрыва (в том числе уже стояла в боксе до потери телеметрии) → визит с неизвестным концом или началом, стинт делится этим визитом при любой длине разрыва, обслуживание неизвестно; короткий разрыв с машиной на трассе на обеих границах визит не создаёт и стинт не делит, стинт помечен Gap — это не утверждение «обслуживания не было»; тесты-сценарии с литералами: (1) машина в боксе, разрыв 20 с, после — на трассе; (2) въезд в пит-лейн, разрыв 20 с, после — на трассе; (3) на трассе, разрыв 20 с, после — на пит-лейне; (4) короткий разрыв на трассе с обеих сторон; (5) разрыв ≥ Λ_min на трассе с обеих сторон; (6) Λ_min не наблюдён (60 с, допущение) против Λ_min = 25 с наблюдён — граница по наблюдённому; во всех — визитов-остановок не больше наблюдённых, кругов не выдумано
- доработка 3 (DL-051, ветка rc/HIST-01-f3): статус участника «финишировал» (LT-28, 04 §5) — EntryStatus.Finished ставится, когда участник завершает круг (LapCompleted) после начала клетчатого флага своей сессии (RaceFlagChanged), и сохраняется до конца сессии; до клетчатого флага и у тех, кто не пересёк линию после него, не ставится; тесты редьюсера и через конвейер (финиш SC-01 или SC-23: строки «ФИНИШ» у пересёкших линию после флага)
- доработка 4 (DL-056, ветка rc/HIST-01-f4): находка QA-11 F2 — для линии, наблюдаемой со старта гонки, круги, потерянные в разрыве (SourceChanged, ProcessRestart), считаются Backfilled по снимку результатов (Coverage.BackfilledLaps), без времени круга, как у линии с поздним входом; ProcessRestart не обнуляет учтённые Backfilled; тесты редьюсера в файлах HIST-01; Skip тестов QA-11 снимает QA-11-f1

<a id="math-01"></a>

#### MATH-01. Темп, позиция, остановки

`MATH` · размер L · зависит от: CORE-01, MATH-06 · параллельно с: TEL-01, TEL-02, PIT-01, HIST-01, UI-01, INT-02, MATH-07, PERF-06, STOR-01

Модели темпа, прогресса и фактической позиции, отрывов и оставшихся остановок.

- **Входы:** [07 §2](07-STRATEGY-MATHEMATICS.md), [07 §3](07-STRATEGY-MATHEMATICS.md), [07 §5.1](07-STRATEGY-MATHEMATICS.md), [07 §5.2](07-STRATEGY-MATHEMATICS.md), [07 §6.1](07-STRATEGY-MATHEMATICS.md), [07 §6.2](07-STRATEGY-MATHEMATICS.md), [07 §6.4](07-STRATEGY-MATHEMATICS.md), [07 §12](07-STRATEGY-MATHEMATICS.md), [07 §13](07-STRATEGY-MATHEMATICS.md)
- **Создаёт:** `Core/RaceControl/Strategy/PaceModel.cs`, `Core/RaceControl/Strategy/PositionModel.cs`, `Core/RaceControl/Strategy/StopsModel.cs`, `tests/ApexHUD.Tests/RaceControl/Strategy/PaceModelTests.cs`, `tests/ApexHUD.Tests/RaceControl/Strategy/PositionModelTests.cs`, `tests/ApexHUD.Tests/RaceControl/Strategy/StopsModelTests.cs`
- **Меняет:** —
- **Выходы:** PaceModel, PositionModel, StopsModel
- **Тесты:** T-MATH-01…06, E1, E3, E9 литералами, SC-18 (на уровне модели), T-MATH-21…23
- **Критерии приёмки:** AC-M-08, AC-M-22
- **Риски:** —

Готово, когда:
- E1: A впереди при P 40.012 против 39.995; отрыв 1.70 с
- E3: «2 (2–3)», окно через 15–17; граница 54/27
- E9: 109.84 исключён, c = 104.16, среднее пяти = 104.194
- круговое отставание по разнице прогресса, даже при равных счётчиках
- своя машина — через FuelTelemetry, без новых формул топлива
- неизвестное значение → Unknown, не 0
- поправка B (07 §13, случаи 3, 7, 8, 9, 10, 11, 13, 14): в длину стинта соперника входят только полные стинты; неизвестная причина стоянки сохраняет неопределённость; неизвестная стратегия не даёт «0 остановок»; оракулы E10 и далее литералами

<a id="ui-01"></a>

#### UI-01. Окно Race Control и оболочка

`UI` · размер L · зависит от: CORE-01 · параллельно с: TEL-01, TEL-02, PIT-01, HIST-01, MATH-01, INT-02, MATH-07, PERF-06, STOR-01

Обычное окно с полноэкранным режимом, выбором монитора, восстановлением положения и навигацией по разделам.

- **Входы:** [05 §11.1](05-SYSTEM-ARCHITECTURE.md), [09](09-DESIGN-SYSTEM.md), [10 §4](10-UI-UX-SPECIFICATION.md), [10 §7](10-UI-UX-SPECIFICATION.md), [10 §8](10-UI-UX-SPECIFICATION.md), [04 §4](04-PRODUCT-REQUIREMENTS.md), [04 §8](04-PRODUCT-REQUIREMENTS.md), [15 §5](15-ACCEPTANCE-CRITERIA.md), [10 §12](10-UI-UX-SPECIFICATION.md)
- **Создаёт:** `Windows/RaceControl/RaceControlWindow.xaml`, `Windows/RaceControl/RaceControlWindow.xaml.cs`, `Windows/RaceControl/RaceControlWindowLauncher.cs`, `Windows/RaceControl/WindowPlacement.cs`, `Windows/RaceControl/Shell/ShellViewModel.cs`, `Windows/RaceControl/Shell/Workspaces.cs`, `Core/Theme/LabWorkspace.cs`, `Core/Theme/LabWorkspaceIcons.cs`, `tests/ApexHUD.Tests/RaceControl/UI/WindowStyleTests.cs`, `tests/ApexHUD.Tests/RaceControl/UI/WindowPlacementTests.cs`, `tests/ApexHUD.Tests/RaceControl/UI/ShellNavigationTests.cs`, `tests/ApexHUD.Tests/RaceControl/UI/ThemeTokenTests.cs`
- **Меняет:** —
- **Выходы:** RaceControlWindowLauncher (открыть или активировать; одно окно), ShellViewModel.ApplyFrame(RaceControlFrame), LabWorkspace и LabWorkspaceIcons — токены и значки (09 §2.7, 09 §8)
- **Тесты:** T-UI-01, T-UI-02 (окно), T-UI-03, ThemeTokenTests: контраст текстовых токенов ≥ 4.5:1 к фонам строк по формуле WCAG, реализованной в тесте (09 §11, 12 §8)
- **Критерии приёмки:** AC-M-12, AC-M-13, AC-UX-03, AC-UX-11
- **Риски:** R-02, R-13

Готово, когда:
- в панели задач, активируется, Topmost = false, без WS_EX_TRANSPARENT, WS_EX_LAYERED, WS_EX_NOACTIVATE; не MainWindow; без владельца
- не забирает фокус у iRacing: при открытии горячей клавишей, из трея или по OpenOnRaceStart — ShowActivated = false; SetForegroundWindow не вызывается (10 §7.1)
- F11 и Esc: полноэкранный без рамки на Bounds монитора
- меню «Переместить на монитор…»
- WindowPlacement — чистая функция: монитор по DeviceName, иначе основной; обрезка по рабочей области; окно не вне экранов
- любой раздел S-01…S-11 — не больше 2 действий
- существующие токены LabTheme не меняются
- пустое состояние без данных
- поправка E (10 §12): режимы плотности Compact/Comfortable/Large как наборы токенов размера; масштаб 80…200 % через LayoutTransform корня (Ctrl+= / Ctrl+− / Ctrl+0); UX-07 в каждом режиме; механизм сворачивания панелей и разворота панели на всю область в оболочке
- доработка (DL-024, ветка rc/UI-01-f1): тесты окна не зависят от физических мониторов машины — отдельно чистые тесты геометрии (WindowPlacement и расчёт границ, литералы), тесты с подставными параметрами дисплеев (без реального окна или с проверкой только того, что не ограничивает Windows), и интеграционные тесты WPF/Windows на реальной конфигурации, ожидания которых выводятся из независимо прочитанных параметров дисплея, а не подгоняются под монитор разработчика; ни одно ожидание не ослаблено; окна не показываются
- доработка 2 (DL-025, ветка rc/UI-01-f2): тест, который на любой машине ловит откат CurrentBounds() к чтению размеров HWND (подставной монитор больше виртуального экрана, сохранённые границы больше ограничения, F11 и Esc → TargetBounds равны сохранённым)
- доработка 3 (DL-033, ветка rc/UI-01-f3, решение пользователя): Ctrl+Z и Ctrl+Y в любом месте окна Race Control направляются в стек отмены Pit Wall (UI-03), пока общего сервиса отмены нет; фокус в поле ввода текста — штатная отмена поля; тест на маршрутизацию без открытия окна поверх экрана

<a id="int-02"></a>

#### INT-02. Компоновщик и очередь наблюдений

`INT` · размер M · зависит от: CORE-01 · параллельно с: TEL-01, TEL-02, PIT-01, HIST-01, MATH-01, UI-01, MATH-07, PERF-06, STOR-01

Кадр 4 Гц для UI с происхождением и свежестью каждого значения и очередью карточек Pit Wall.

- **Входы:** [05 §8](05-SYSTEM-ARCHITECTURE.md), [04 §3](04-PRODUCT-REQUIREMENTS.md), [04 §6.3](04-PRODUCT-REQUIREMENTS.md), [03 §2](03-SDK-CAPABILITY-MATRIX.md)
- **Создаёт:** `Core/RaceControl/Composition/RaceControlComposer.cs`, `Core/RaceControl/Composition/ObservationQueue.cs`, `Core/RaceControl/Composition/OriginMapping.cs`, `tests/ApexHUD.Tests/RaceControl/Composition/ComposerTests.cs`, `tests/ApexHUD.Tests/RaceControl/Composition/ObservationQueueTests.cs`, `tests/ApexHUD.Tests/RaceControl/Composition/OriginMappingTests.cs`
- **Меняет:** —
- **Выходы:** RaceControlComposer.Compose(LiveRaceSample, RaceHistoryState, StrategySnapshot?) → RaceControlFrame
- **Тесты:** T-UI-08 (уровень модели), ObservationQueueTests: веса +100, +50, +20, +30, −200 и «ещё N», OriginMappingTests: DataFreshness, TimingQuality, RelativeGapSource, FuelConfidence → ValueOrigin и Freshness
- **Критерии приёмки:** AC-M-05, AC-M-06
- **Риски:** R-17

Готово, когда:
- строки по EntryId — стабильные ключи для разностного применения
- StrategySnapshot может отсутствовать
- Unknown никогда не превращается в 0
- компоновщик не вызывает движки телеметрии
- доработка после HIST-02 (DL-025, ветка rc/INT-02-f1): возраст шин диапазоном берётся из HIST-02, формула 07 §5.4 в компоновщике не дублируется; основа шин, полученная до разрыва истории, понижает свежесть и даёт «?» или диапазон
- доработка 2 (DL-051, ветка rc/INT-02-f2): круги стинта LT-19 в RaceControlComposer.Stint считаются по соглашению 06 §5.1 (StartLap стинта после визита — CarIdxLap, прогресс = круг − 1 + доля; без визита — число завершённых кругов), как StrategyCalculator.VisitProgress (MATH-02-f2), без второй формулы; тест: стинт после визита и стинт от старта дают круги, совпадающие с числом пересечений линии после выезда

<a id="math-07"></a>

#### MATH-07. Правила 07 §13 по решениям пользователя

`MATH` · размер M · зависит от: MATH-06 · параллельно с: TEL-01, TEL-02, PIT-01, HIST-01, MATH-01, UI-01, INT-02, PERF-06, STOR-01

Переписать правила П3, П4, П5, П7, П10, П11 по решениям пользователя 2026-12-06 и обновить оракулы и независимый пересчёт.

- **Входы:** [07 §5](07-STRATEGY-MATHEMATICS.md), [07 §7](07-STRATEGY-MATHEMATICS.md), [07 §8](07-STRATEGY-MATHEMATICS.md), [07 §9](07-STRATEGY-MATHEMATICS.md), [07 §13](07-STRATEGY-MATHEMATICS.md), [12 §3](12-TEST-PLAN.md)
- **Создаёт:** —
- **Меняет:** `docs/race-control/07-STRATEGY-MATHEMATICS.md`, `docs/race-control/tools/Verify-Oracles.ps1`
- **Чужие файлы:** `docs/race-control/07-STRATEGY-MATHEMATICS.md` (владелец ORCH: решения пользователя по правилам 07 §13; оркестратор не правит 07, пока идёт задача); `docs/race-control/tools/Verify-Oracles.ps1` (владелец ORCH: независимый пересчёт изменённых оракулов)
- **Выходы:** П3, П4, П5, П7, П10, П11 в редакции пользователя; новые и изменённые оракулы E10 и далее; Verify-Oracles сверяет их
- **Тесты:** Verify-Oracles.ps1: все E10 и далее совпадают с 07 §13, оракулы на смену лидера перед финишем и на дополнительный круг (П3)
- **Критерии приёмки:** AC-M-22, AC-A-01
- **Риски:** —

Готово, когда:
- решения пользователя записаны в 07 §13 дословно по смыслу, с датой; каждое правило отдельно тестируемо и имеет пояснение для пользователя (07 §10)
- П3: клетчатый — абсолютному лидеру гонки по прогрессу с учётом смены лидера, круговых и пит-стопов лидера; пересечение линии любой другой машиной гонку не заканчивает; правило окончания сессии из SessionInfo, иначе явное допущение и диапазон дистанции (K, K+1)
- П4: порядок последнего достоверного пересечения — только детерминированная сортировка для показа; при практически равных результатах показываются пересекающиеся диапазоны; не выдаётся за прогноз победителя или классификацию
- П5: «?» у неизвестного соперника; он остаётся в расчёте неопределённости; последнее место — только пессимистическая граница, не основной прогноз; лучшие физически возможные сценарии в диапазоне; отсутствие данных не улучшает позицию других
- П7: диапазон — без заправки, частичная, полная; центральный консервативный сценарий не предполагает подтверждённой заправки и подписан как допущение; нет отрицательного топлива и физически невозможной длины стинта
- П10: короткий стинт может расширить только верхнюю границу остановок (+1, эвристика, не гарантия); минимум и центр не растут; начало окна = сейчас только при обоснованном условии на доступных данных, не автоматически
- П11: медиана репрезентативных стинтов; учтены возраст текущего стинта, изменение темпа, экономия топлива, короткий финальный долив, неполные стинты, неизвестный сервис, пропуски наблюдения; возраст больше медианы — прогноз адаптируется, неопределённость растёт; пит в прошлом не показывается
- E1–E9 не меняются; правки старых E10 и далее — только с объяснением, почему изменилось ожидание (решение пользователя), а не ради прохождения
- доработка (DL-026, ветка rc/MATH-07-f1): прочтение MATH-08 «П11 (и) при П7 — выезд от a_eff = min(a_hi, Ŝ_mid')» (E22: круги остановок 329, 353, 378 против буквального 329, 350, 375) проверено по тексту П7 и П11, решение записано в 07 §13 как правило, круги остановок E22 добавлены в Verify-Oracles независимым пересчётом; если верно буквальное прочтение — BLOCKED с описанием расхождения для MATH-08
- порядок доработки (DL-027, решение пользователя): оракул не подгоняется под реализацию MATH-08; сначала в 07 §13 формализуются временная шкала (визиты, выезд, разрывы, возраст стинта по кругам пересечения) и семантика эффективного выезда (что означает p_exit, когда последняя обычная Stop наблюдалась, когда после неё была стоянка неизвестного назначения, когда был разрыв), без ссылки на код MATH-08; затем круги остановок E22 вычисляются вручную по формализации и независимо в Verify-Oracles; расхождение с MATH-08 — отдельная доработка MATH-08, не правка оракула
- П11 (з) (DL-027, решение пользователя): фраза «разрыв короче Λ_min остановку скрыть не может» заменяется: порог — эвристика деления стинта, не доказательство; машина на пит-лейне или в боксе на границе разрыва любой длины → стоянка неизвестного назначения (П7); короткий разрыв на трассе с обеих сторон — центр без обслуживания как подписанное допущение, неопределённость видна в объяснении и учтена в границе по правилу, которое формулирует эта задача; новый оракул (машина в боксе перед потерей телеметрии, короткий разрыв) с независимым пересчётом

<a id="perf-06"></a>

#### PERF-06. Исследование нестабильного теста SdkReaderTests

`PERF` · размер S · зависит от: — · параллельно с: TEL-01, TEL-02, PIT-01, HIST-01, MATH-01, UI-01, INT-02, MATH-07, STOR-01

Найти причину единичного падения Cancellation_ends_a_long_wait_immediately под нагрузкой (DL-011), не ослабляя тест.

- **Входы:** [11 §5](11-PERFORMANCE-ARCHITECTURE.md), [12 §1](12-TEST-PLAN.md)
- **Создаёт:** `docs/race-control/results/sdk-reader-timing-investigation.md`
- **Меняет:** `tests/ApexHUD.Tests/SdkReaderTests.cs`
- **Чужие файлы:** `tests/ApexHUD.Tests/ServiceAndSoakTests.cs` (владелец ORCH: DL-057: тест фазы 2 Endurance_two_hours… меряет память всего процесса при параллельных коллекциях — изоляция без изменения предела и проверок)
- **Выходы:** отчёт: воспроизведение под нагрузкой, причина (тест или IRacingSdkReader), предложение исправления без ослабления
- **Тесты:** воспроизведение под искусственной нагрузкой CPU, ≥ 200 прогонов, частота падений
- **Критерии приёмки:** —
- **Риски:** R-14

Готово, когда:
- в исследовании тест и код не меняются; исправление — отдельной доработкой по решению пользователя (DL-036)
- если причина в коде чтения SDK — оценка влияния на живой конвейер
- числа с классом замера A (11 §5)
- тесты аллокаций (DL-020, указание пользователя 2026-12-06): семантика GC.GetAllocatedBytesForCurrentThread (что считается, точность при сборке мусора и смене контекста выделения), аллокации других потоков, tiered JIT и OSR, прогрев измеряемого кода, влияние параллельного прогона; воспроизведение до и после QA-12
- SdkReaderTests.Cancellation_ends_a_long_wait_immediately: установить фактическую причину (тест или IRacingSdkReader), с измерениями
- без ослабления утверждений и без автоматических повторных прогонов, скрывающих регрессии; предложение исправления — отдельной задачей
- также нестабильные под нагрузкой тесты фазы 2, замеченные в запуске B1: RecorderTests.A_slow_disk_costs_recorded_frames_never_overlay_time_and_the_gaps_are_marked (ожидалось 61, получено 60) и SettingsPersistenceTests.Saver_debounces_a_burst_into_one_write_of_the_latest_values (ожидание 3 с)
- доработка (DL-036, ветка rc/PERF-06-f1, решение пользователя): детерминированное переписывание только SdkReaderTests.Cancellation_ends_a_long_wait_immediately — ReadNext выполняется на выделенном потоке (не в пуле); тест подтверждает вход читателя в длительное ожидание через синхронизацию (событие из подставного сигнала), а не Task.Delay или Thread.Sleep; ожидание готовности ограничено по времени; интервал измеряется от вызова Cancel до завершения ожидания, предел 1500 мс сохраняется; очистка гарантирована при падении (снятие блокировки подставного сигнала, ограниченное ожидание завершения потока); глобальный минимум пула потоков и конфигурация среды выполнения не меняются; код IRacingSdkReader не меняется без доказанной необходимости; мутация «отмена не передаётся в ожидание» ловится тестом за ограниченное время; другие тесты не меняются (дополнение подставного сигнала не меняет их поведения); эксперимент PERF-06 повторён без нагрузки и под контролируемой нагрузкой с сопоставимым числом прогонов; в отчёте описано изменение измеряемого интервала и что тест проверяет задержку отмены, а не задержку чтения от начала до конца
- доработка 2 (DL-057, ветка rc/PERF-06-f2): SoakAndPerformanceTests.Endurance_two_hours_no_errors_and_bounded_memory (фаза 2) остановил два слияния: рост памяти 9–16 МБ при пределе 4 МБ в полном прогоне, 43 КБ отдельно; GC.GetTotalMemory меряет весь процесс, пока параллельно идут другие коллекции. Тест выполняется в коллекции без параллельного выполнения; предел, длительность и проверки не меняются; доказательство — рост памяти в полных прогонах до и после изоляции (класс A, загрузка CPU в отчёте)

<a id="stor-01"></a>

#### STOR-01. Журнал .rcj

`STOR` · размер L · зависит от: CORE-01 · параллельно с: TEL-01, TEL-02, PIT-01, HIST-01, MATH-01, UI-01, INT-02, MATH-07, PERF-06

Журнал событий с CRC и восстановлением целого префикса; чтение журнала как недоверенного ввода (поправки A и D).

- **Входы:** [06 §1…§4](06-DATA-MODEL-AND-STORAGE.md), [06 §7](06-DATA-MODEL-AND-STORAGE.md), [06 §14](06-DATA-MODEL-AND-STORAGE.md)
- **Создаёт:** `Core/RaceControl/Storage/Crc32.cs`, `Core/RaceControl/Storage/JournalFormat.cs`, `Core/RaceControl/Storage/EventCodec.cs`, `Core/RaceControl/Storage/JournalWriter.cs`, `Core/RaceControl/Storage/JournalReader.cs`, `tests/ApexHUD.Tests/RaceControl/Storage/Crc32Tests.cs`, `tests/ApexHUD.Tests/RaceControl/Storage/JournalTests.cs`, `tests/ApexHUD.Tests/RaceControl/Storage/TornTailTests.cs`, `tests/ApexHUD.Tests/RaceControl/Storage/JournalLimitsTests.cs`
- **Меняет:** —
- **Выходы:** JournalWriter, JournalReader
- **Тесты:** T-STOR-01, T-STOR-02, T-STOR-11, T-STOR-12
- **Критерии приёмки:** AC-M-20, AC-H-01
- **Риски:** R-05

Готово, когда:
- CRC32 написан вручную (System.IO.Hashing — пакет NuGet); «123456789» → CBF43926
- 300 порванных и испорченных хвостов → ожидаемый префикс по смещению
- ручные отметки — отдельный пакет и немедленный Flush(true); автоматические — пакетами ≤ 1 с или 256 событий; писатель сообщает, какие Seq стали Durable
- нет IO в потоке телеметрии
- поправка D (06 §14.3): длина и count проверяются до выделения памяти, арифметика checked, неизвестная старшая версия сегмента — отказ без изменения файла, неизвестный вид события — пропуск со счётчиком
- читатель никогда не удаляет и не обрезает файл сам: обрезку делает восстановление (STOR-05) после копии хвоста
- JSON через source-generated контекст, без reflection; тестовые журналы — синтетика
- доработка (DL-025, ветка rc/STOR-01-f1): тест на то, что LastDurableSeq не растёт до успешного Flush (мутация «LastDurableSeq до FlushToDisk» выжила)
- доработка 2 (DL-029, ветка rc/STOR-01-f2, решение пользователя): инварианты учёта журнала .rcj — принятые Append события = durable + failed + ожидающие; после Dispose ожидающих нет: каждое событие либо в диапазоне Durable, либо в диапазоне Failed с причиной (ошибка записи, нехватка места, предел размера, сбой Flush); последний диапазон Failed не теряется, если сбой случился в Dispose; тесты через подставной IJournalFile (внедрённый сбой Write и FlushToDisk, нехватка места, предел размера), без реального заполнения диска; чтение после сбоя возвращает только целые пакеты, Seq без дыр до первого сбоя; в потоке телеметрии IO нет

### Волна M2 — Извлечение, поток истории, Live Timing, Pit Wall

<a id="tel-03"></a>

#### TEL-03. Извлечение событий в SnapshotBuilder

`TEL` · размер L · зависит от: TEL-01, TEL-02, PIT-01, PIT-02, QA-03 · параллельно с: HIST-02, HIST-03, PIT-03, UI-02, UI-03, VIZ-01, MATH-08, STOR-05, QA-12, RPL-05

При EmitRaceEvents кадр телеметрии порождает события истории и LiveRaceSample.

- **Входы:** [05 §5](05-SYSTEM-ARCHITECTURE.md), [01 §3.1](01-PHASE2-INTEGRATION.md), [01 §3.2](01-PHASE2-INTEGRATION.md), [07 §2.3](07-STRATEGY-MATHEMATICS.md), [07 §4.3](07-STRATEGY-MATHEMATICS.md)
- **Создаёт:** `Core/RaceControl/Extraction/RaceEventExtractor.cs`, `Core/RaceControl/Extraction/LiveRaceSampleBuilder.cs`, `tests/ApexHUD.Tests/RaceControl/Extraction/ExtractionTests.cs`, `tests/ApexHUD.Tests/RaceControl/Extraction/LiveRaceSampleTests.cs`
- **Меняет:** `Core/Telemetry/SnapshotBuilder.cs`, `Core/Telemetry/TelemetryService.cs`
- **Чужие файлы:** `tests/ApexHUD.Tests/RaceControl/Channel/RaceEventChannelTests.cs` (владелец TEL-01: DL-028, решение пользователя: одно утверждение Events_ClearedAtStartOfEveryBuild_IncludingDuplicateTick («0 событий после первого Build») противоречит цели TEL-03; инвариант «устаревшие черновики удаляются в начале каждого Build» сохраняется); `tests/ApexHUD.Tests/RaceControl/Extraction/TelemetryServiceEventsTests.cs` (владелец TEL-04: DL-037: тесты передачи TEL-04 написаны при сборщике, который ничего не извлекает; после TEL-03 швы AfterBuild очищают собственные события сборщика перед маркерами теста; ожидаемые значения не меняются); `Core/RaceControl/History/Reducers/IdentityReducer.cs` (владелец HIST-01: DL-042: ветка Auto события OwnEntryAssigned не разрешает EntryId из слота CarIdx (как RaceReducer.ResolveEntryId в других редьюсерах), поэтому Auto экстрактора не действует; правка — только это разрешение слота, правило «выбор пользователя не перекрывается» не меняется)
- **Выходы:** события 05 §4.2 в SnapshotBuilder.Events, LiveRaceSample на тяжёлом такте
- **Тесты:** T-EXT-01, T-EXT-05, T-EXT-06, T-EXT-07, T-EXT-08, SC-05, SC-07, SC-09, SC-11 (PipelineHarness)
- **Критерии приёмки:** AC-M-01, AC-M-14
- **Риски:** R-01, R-07

Готово, когда:
- LapCompleted один раз на круг, время пересечения через TryTimeAt, источник времени записан
- пит-события через PIT-01; RefuelObservation своей машины
- EntryRegistered, EntryIdentityChanged, DriverChanged из ApplyIdentityChanges; IdentityOf → internal static, правило не меняется
- флаги и сессии; ResultsSnapshotObserved не чаще раза в 10 с
- эталон участка пит-лейна через TryCleanPassSeconds при выезде
- HeavyIntervalFrames = 4 не меняется
- переполнение буфера кадра → счётчик и TelemetryGapDetected{ChannelOverflow}
- при EmitRaceEvents = false — поведение и аллокации как в v1.4.0
- доработка r2 (DL-028, ветка rc/TEL-03-r2 от d67f6e7, решение пользователя): в Events_ClearedAtStartOfEveryBuild_IncludingDuplicateTick меняется только утверждение после первого Build — подложенный устаревший черновик (WatchlistChanged) отсутствует, а события TEL-03 этого кадра есть (RaceSessionStarted первым); утверждения дубликата тика и выключенного флага (Count == 0, OverflowCount == 0) не меняются; тест по-прежнему падает, если очистку в начале Build убрать (мутация обязательна); RaceSessionStarted несёт SubSessionId, TrackId и тип сессии в полезной нагрузке и SessionNum в заголовке — из журнала онлайн-ключ гонки и признаки достоверного совпадения 06 §14.5 восстанавливаются без RosterHash (тест); SC-11 — по уточнённому тексту 12 §4; полная независимая проверка TEL-03; после слияния TEL-04 (DL-033, подтверждено пользователем): TelemetryService.BuilderLiveSample возвращает builder.LiveSample (до этого слот LiveSample в рабочем конвейере пуст), источник события проставляется до Build; тест через TelemetryService с симулятором, что LiveSample не пуст при EmitRaceEvents и пуст без него
- доработка r3 (DL-037, ветка rc/TEL-03-r3 от rc/TEL-03-r2): четыре теста TEL-04 в TelemetryServiceEventsTests.cs, рассчитанные на сборщик без извлечения, в швах AfterBuild очищают собственные события сборщика перед подкладыванием маркеров теста (в тесте переполнения — на каждом кадре); ни одно ожидаемое значение, число кадров и проверяемая логика передачи TEL-04 не меняются; мутация в логике передачи TEL-04 по-прежнему ловится; отдельный тест: при включённом извлечении события сборщика и маркеры шва вместе идут в канал по порядку со штампом сервиса
- доработка (DL-040, ветка rc/TEL-03-f1): экстрактор выпускает OwnEntryAssigned{Auto} один раз на линию времени для участника PlayerCarIdx (DriverInfo.DriverCarIdx), если это реальный участник гонки (не зритель и не пейс-кар), по правилу 05 §3.2; иначе не выпускает; выбор пользователя (OwnEntryAssigned{User}) Auto не перекрывает (это правило редьюсера HIST-01, проверяется тестом конвейера); без нового P/Invoke и без записи в iRacing; строгое разделение OwnTeam (OwnEntryId), PlayerCar (PlayerCarIdx), CameraCar (CameraCarIdx, только чтение) и SelectedTeam (SelectedEntryId) по 05 §3.2 (DL-041): камера и фокус интерфейса не меняют OwnEntryId, OwnEntryId не меняет камеру, SelectedEntryId по умолчанию = OwnEntryId (реализует UI-04, DL-042); тесты на каждое разделение в зоне TEL-03
- доработка 2 (DL-042, ветка rc/TEL-03-f2 от rc/TEL-03-f1-r2): IdentityReducer разрешает EntryId из слота CarIdx для OwnEntryAssigned{Auto} так же, как другие редьюсеры; тест реальной свёртки OwnEntryAuto_FromTheExtractor_SetsOwnEntryId_InTheFoldAsWritten без Skip; тесты SC-21 не разрешают слот внутри теста; выбор пользователя {User} не перекрывается Auto в реальной свёртке; мутация «Auto из CameraCarIdx» ловится тестами конвейера

<a id="hist-02"></a>

#### HIST-02. Ручные отметки и шины

`HIST` · размер M · зависит от: HIST-01 · параллельно с: TEL-03, HIST-03, PIT-03, UI-02, UI-03, VIZ-01, MATH-08, STOR-05, QA-12, RPL-05

Отметки Pit Wall с правкой и отменой; возраст шин диапазоном.

- **Входы:** [04 §6.1](04-PRODUCT-REQUIREMENTS.md), [04 §6.2](04-PRODUCT-REQUIREMENTS.md), [05 §6.2](05-SYSTEM-ARCHITECTURE.md), [05 §6.3](05-SYSTEM-ARCHITECTURE.md), [07 §5.4](07-STRATEGY-MATHEMATICS.md)
- **Создаёт:** `Core/RaceControl/History/Reducers/ObservationReducer.cs`, `Core/RaceControl/History/Reducers/TireReducer.cs`, `tests/ApexHUD.Tests/RaceControl/History/ObservationTests.cs`, `tests/ApexHUD.Tests/RaceControl/History/TireAgeTests.cs`
- **Меняет:** `Core/RaceControl/History/Reducers/RaceReducer.cs`
- **Выходы:** проекция ManualObservation, TireHistory
- **Тесты:** T-HIST-04, T-HIST-05, SC-08, E8
- **Критерии приёмки:** AC-M-06
- **Риски:** —

Готово, когда:
- Added, Corrected, Retracted, Reinstated; отмена — обратное событие, события не удаляются
- хеш после Retracted = хеш до Added (кроме журнала аудита)
- «поднимали» → PossiblyChanged; «не видели» → Unknown
- E8: «13–41»; после «4 шины» — точный возраст
- двойной стинт продолжает возраст шин (SC-05)
- возвращение после долгого отсутствия (06 §14.4, DL-022): после разрыва наблюдения шины — «?» или диапазон, пока нет новой отметки или подтверждения; смена шин в разрыве не выдумывается
- доработка (DL-027, ветка rc/HIST-02-f1, после слияния HIST-02 и HIST-01-f2): шины и разрывы по трём понятиям 05 §7.3 — визит с неизвестным концом или началом (машина в боксе или на пит-лейне на границе разрыва любой длины) → смена шин Unknown, возраст диапазоном; разрыв ≥ Λ_min на трассе → как невидимый визит, Unknown; короткий разрыв на трассе с обеих сторон знание о шинах не повышает и смену шин не выдумывает, возраст продолжается с подписью «в разрыве не наблюдалось»; порог не служит доказательством, что шины не меняли; тесты на сценарии (1)–(5) доработки HIST-01-f2

<a id="hist-03"></a>

#### HIST-03. Поток истории и линии времени (в памяти)

`HIST` · размер L · зависит от: HIST-01, TEL-01 · параллельно с: TEL-03, HIST-02, PIT-03, UI-02, UI-03, VIZ-01, MATH-08, STOR-05, QA-12, RPL-05

Поток ApexHUD-History: вычитка канала, Seq, редьюсеры, команды, пространства истории.

- **Входы:** [05 §2](05-SYSTEM-ARCHITECTURE.md), [05 §6.3](05-SYSTEM-ARCHITECTURE.md), [05 §7](05-SYSTEM-ARCHITECTURE.md), [05 §9.1](05-SYSTEM-ARCHITECTURE.md), [05 §13](05-SYSTEM-ARCHITECTURE.md), [05 §7.5](05-SYSTEM-ARCHITECTURE.md)
- **Создаёт:** `Core/RaceControl/History/HistoryEngine.cs`, `Core/RaceControl/History/TimelineRouter.cs`, `tests/ApexHUD.Tests/RaceControl/History/HistoryEngineTests.cs`, `tests/ApexHUD.Tests/RaceControl/History/TimelineRouterTests.cs`
- **Меняет:** —
- **Выходы:** HistoryEngine : IHistoryView, IRaceCommandSink
- **Тесты:** T-HIST-08, SC-16 (с потоком), SC-19, SC-20, SC-21, SC-22 (уровень маршрутизатора), внедрение сбоя в поток, SC-23 (уровень потока истории)
- **Критерии приёмки:** AC-M-02, AC-M-03, AC-M-17, AC-M-21
- **Риски:** R-03, R-08

Готово, когда:
- ожидание DataAvailable ≤ 250 мс; публикация состояния через Volatile; VersionChanged только ставит флаг
- очередь команд 1024, пишет только UI-поток; TryEnqueue = false → ничего не применено
- скачок ExtractorSeq без маркера → разрыв
- Live, FilePlayback, IracingReplay, Simulation, Demo не смешиваются; SourceGeneration разделяет линии
- исключение → лог, «история остановлена», перезапуск с разрывом
- только память; журнал — HIST-04
- поправка C (05 §7.5): накопленный разрыв применяется раньше RaceSessionEnded и до первого события нового поколения; отмена потока не теряет применённые события; Seq линии без дыр и без повторного использования после переподключения

<a id="pit-03"></a>

#### PIT-03. Потеря на пите и аномалии стоянки

`PIT` · размер M · зависит от: CORE-01, MATH-06 · параллельно с: TEL-03, HIST-02, HIST-03, UI-02, UI-03, VIZ-01, MATH-08, STOR-05, QA-12, RPL-05

Потеря времени на визите против обычного проезда участка и время сервиса.

- **Входы:** [07 §4.2](07-STRATEGY-MATHEMATICS.md), [07 §4.3](07-STRATEGY-MATHEMATICS.md), [07 §4.4](07-STRATEGY-MATHEMATICS.md), [07 §5.1](07-STRATEGY-MATHEMATICS.md), [07 §12](07-STRATEGY-MATHEMATICS.md), [07 §13](07-STRATEGY-MATHEMATICS.md)
- **Создаёт:** `Core/RaceControl/Strategy/PitLossModel.cs`, `Core/RaceControl/Strategy/PitAnomaly.cs`, `tests/ApexHUD.Tests/RaceControl/Pit/PitLossModelTests.cs`
- **Меняет:** —
- **Выходы:** PitLossModel, PitAnomaly
- **Тесты:** T-MATH-07…10, E2, E7 литералами, SC-03 (на синтетических данных модели), T-MATH-24
- **Критерии приёмки:** AC-M-09, AC-M-10, AC-M-22
- **Риски:** —

Готово, когда:
- E2: LL = 51.20, OH = 23.40, N = 55.20, X = 4.00
- E7: 62.1 л, 23.9 с; 43.9 с при последовательном и 23.9 с при одновременном сервисе
- пит-лейн через линию и до линии дают одинаковый LL (±0.05 с)
- пороги аномалий 07 §4.4; стоянка со сменой пилота ≥ 30 с — не аномалия
- правило сервиса — допущение (L-18)
- поправка B (07 §13, случаи 2, 9, 14): остаток текущего пита ≥ 0; ремонт, штраф и splash-and-dash соперника не закрывают полный стинт

<a id="ui-02"></a>

#### UI-02. Advanced Live Timing

`UI` · размер L · зависит от: UI-01 · параллельно с: TEL-03, HIST-02, HIST-03, PIT-03, UI-03, VIZ-01, MATH-08, STOR-05, QA-12, RPL-05

Большая таблица с M-колонками, фильтрами, пресетами и устойчивым обновлением.

- **Входы:** [04 §5](04-PRODUCT-REQUIREMENTS.md), [09](09-DESIGN-SYSTEM.md), [10](10-UI-UX-SPECIFICATION.md), [11 §3](11-PERFORMANCE-ARCHITECTURE.md), [10 §12](10-UI-UX-SPECIFICATION.md)
- **Создаёт:** `Windows/RaceControl/Controls/TimingGrid/TimingGrid.cs`, `Windows/RaceControl/Controls/TimingGrid/TimingGridColumns.cs`, `Windows/RaceControl/Views/LiveTiming/LiveTimingView.xaml`, `Windows/RaceControl/Views/LiveTiming/LiveTimingView.xaml.cs`, `Windows/RaceControl/Views/LiveTiming/LiveTimingViewModel.cs`, `Windows/RaceControl/Views/LiveTiming/RowViewModel.cs`, `tests/ApexHUD.Tests/RaceControl/UI/LiveTimingViewModelTests.cs`
- **Меняет:** —
- **Выходы:** LiveTimingView, RowViewModel (стабильный по EntryId)
- **Тесты:** T-UI-04, T-UI-05, T-UI-08
- **Критерии приёмки:** AC-M-04, AC-M-05, AC-UX-04, AC-UX-05, AC-UX-06, AC-UX-07, AC-UX-09, AC-UX-10, AC-UX-11
- **Риски:** R-02, R-17

Готово, когда:
- все M-колонки LT-xx из 04 §5; подписи, ширины и пресеты — 10 §4
- фильтр класса, watchlist, закреплённые колонки, пресеты, сортировка
- VirtualizingStackPanel в режиме Recycling, фиксированная высота строки
- разностное применение кадра сохраняет выделение и прокрутку
- порядок строк заморожен под курсором и 1.5 с после ввода (UX-09)
- «—» или «?» вместо 0
- происхождение не только цветом; табличные цифры фиксированной ширины (09 §4.2)
- шапка «NET ≈ / с учётом питов», колонка не на месте LT-01 / LT-02 (UX-12)
- поправка E: свои колонки (показать, скрыть, переставить) как пресет пользователя; высота строки и кегль из режима плотности; смена режима сохраняет выделение, прокрутку и замороженный порядок
- доработка (DL-034, ветка rc/UI-02-f1): тесты высоты строки не зависят от округления DPI машины — ожидания выводятся из токенов плотности и независимо рассчитанного округления, а не из ActualHeight на мониторе разработчика; отрицательный контроль кегля не зависит от наличия шрифта Bahnschrift; ни одно ожидание не ослаблено

<a id="ui-03"></a>

#### UI-03. Pit Wall

`UI` · размер L · зависит от: UI-01 · параллельно с: TEL-03, HIST-02, HIST-03, PIT-03, UI-02, VIZ-01, MATH-08, STOR-05, QA-12, RPL-05

Очередь наблюдений, монитор пит-лейна и ручные отметки за минимум кликов.

- **Входы:** [04 §6](04-PRODUCT-REQUIREMENTS.md), [09](09-DESIGN-SYSTEM.md), [10](10-UI-UX-SPECIFICATION.md), [06 §14](06-DATA-MODEL-AND-STORAGE.md)
- **Создаёт:** `Windows/RaceControl/Views/PitWall/PitWallView.xaml`, `Windows/RaceControl/Views/PitWall/PitWallView.xaml.cs`, `Windows/RaceControl/Views/PitWall/PitWallViewModel.cs`, `Windows/RaceControl/Views/PitWall/VisitEditorViewModel.cs`, `tests/ApexHUD.Tests/RaceControl/UI/PitWallViewModelTests.cs`
- **Меняет:** —
- **Выходы:** PitWallView
- **Тесты:** T-UI-06, T-UI-07, SC-08 (UI)
- **Критерии приёмки:** AC-M-06, AC-UX-02, AC-UX-10, AC-M-20
- **Риски:** —

Готово, когда:
- очередь карточек из кадра, монитор пит-лейна, история визитов с правкой
- PW-01…PW-10 с числом действий по 10 §8: PW-01, 02, 05, 06, 07, 10 — 1; PW-03, 08 — 2; PW-04 — 1 на колесо; PW-09 — ≤ 4 (UX-02, UX-03)
- фокус очереди не уходит сам 1.5 с после ввода (UX-15)
- отмена и повтор через IRaceCommandSink; отказ очереди виден пользователю
- правила «поднимали ≠ 4 шины» и «не видели ≠ не делали»
- отметка с DurabilityState Pending или Failed показана как несохранённая знаком и подписью (06 §14.2)
- доработка (DL-040, ветка rc/UI-03-f1): монитор пит-лейна в рабочем пространстве Pit Wall при 1920×1080 не выходит за свой слот — строки, которые не помещаются, доступны прокруткой, ничего не обрезается молча (признак FAIL QA-13 в сценах pitwall и pitwall-queue-more); проверка — тест вёрстки без окна поверх экрана и признаки QA-13

<a id="viz-01"></a>

#### VIZ-01. Stint Timeline, карта, темп (MVP)

`VIZ` · размер L · зависит от: UI-01 · параллельно с: TEL-03, HIST-02, HIST-03, PIT-03, UI-02, UI-03, MATH-08, STOR-05, QA-12, RPL-05

Разделы S-06, S-09 и график темпа своей и выбранной машины.

- **Входы:** [04 §4 (S-06, S-08, S-09)](04-PRODUCT-REQUIREMENTS.md), [01 §3.2 (TrackMap)](01-PHASE2-INTEGRATION.md), [09](09-DESIGN-SYSTEM.md), [10](10-UI-UX-SPECIFICATION.md), [11 §2 (B-11)](11-PERFORMANCE-ARCHITECTURE.md), [10 §12](10-UI-UX-SPECIFICATION.md)
- **Создаёт:** `Windows/RaceControl/Controls/Charts/TimeAxis.cs`, `Windows/RaceControl/Controls/Charts/StintBars.cs`, `Windows/RaceControl/Views/Stints/StintTimelineView.xaml`, `Windows/RaceControl/Views/Stints/StintTimelineView.xaml.cs`, `Windows/RaceControl/Views/Stints/StintTimelineViewModel.cs`, `Windows/RaceControl/Views/TrackMap/RaceTrackMapView.cs`, `Windows/RaceControl/Views/TrackMap/RaceTrackMapViewModel.cs`, `Windows/RaceControl/Views/Pace/PaceView.xaml`, `Windows/RaceControl/Views/Pace/PaceView.xaml.cs`, `Windows/RaceControl/Views/Pace/PaceViewModel.cs`, `tests/ApexHUD.Tests/RaceControl/Charts/StintTimelineTests.cs`
- **Меняет:** —
- **Выходы:** TimeAxis — общая ось времени гонки для всех графиков
- **Тесты:** StintTimelineTests: полосы из стинтов, сумма длительностей = интервал, разрывы истории видны на оси
- **Критерии приёмки:** AC-M-07, AC-UX-11
- **Риски:** R-02

Готово, когда:
- полосы стинтов, питы, смены пилотов, отметки шин, разрывы
- карта читает TrackMapStore и TrackMapProjector; TrackMapWindow не используется; карта не обучается
- ≤ 2 000 точек на серию; кисти и геометрии заморожены
- любой график разворачивается на всю рабочую область и обратно; ось времени и выбор сохраняются (10 §12)
- возвращение после долгого отсутствия (06 §14.4, DL-022): разрыв в несколько часов — диапазон без данных, значения в разрыве не рисуются как 0

<a id="math-08"></a>

#### MATH-08. Модели MATH-01 по правилам MATH-07

`MATH` · размер M · зависит от: MATH-01, MATH-07 · параллельно с: TEL-03, HIST-02, HIST-03, PIT-03, UI-02, UI-03, VIZ-01, STOR-05, QA-12, RPL-05

Привести StopsModel, PaceModel и PositionModel к правилам 07 §13 в редакции пользователя.

- **Входы:** [07 §13](07-STRATEGY-MATHEMATICS.md), [07 §5](07-STRATEGY-MATHEMATICS.md), [07 §10](07-STRATEGY-MATHEMATICS.md)
- **Создаёт:** `tests/ApexHUD.Tests/RaceControl/Strategy/UserRulesTests.cs`
- **Меняет:** `Core/RaceControl/Strategy/StopsModel.cs`, `Core/RaceControl/Strategy/PaceModel.cs`, `Core/RaceControl/Strategy/PositionModel.cs`
- **Выходы:** —
- **Тесты:** UserRulesTests: оракулы MATH-07 литералами, по одному набору на правило
- **Критерии приёмки:** AC-M-22
- **Риски:** —

Готово, когда:
- каждое правило П5, П7, П10, П11 — отдельный тест и отдельное объяснение
- П10 не меняет минимум и центр остановок
- окно пита никогда не в прошлом
- тесты MATH-01 меняются только там, где изменилось правило, с ссылкой на решение пользователя
- тест с двумя и более короткими стинтами: верхняя граница растёт на 1 один раз (замечание проверки MATH-01, DL-021)
- решения MATH-01, не описанные в 07 (TowOrReset/Unknown как MaybeFuel, drive-through в топливном стинте, возраст при позднем входе Unknown, окно своей машины Unknown, Average5 = NaN при < 5 кругах), сверены с новыми П5…П11 и записаны в отчёте для оркестратора
- возвращение после долгого отсутствия (06 §14.4, DL-022): стинты, касающиеся разрыва наблюдения, не репрезентативны (П11 з); остановки соперника за время разрыва — диапазон, не 0; позиция не улучшается за счёт неизвестного
- решения пользователя 2026-12-06 (DL-023): ε≈ — настраиваемый параметр (по умолчанию 1.0 с), не константа; расширение П11 (в) — свойства тестами: при a ≤ Ŝ_mid равно Ŝ_hi, не убывает по a, не меньше a, центр и нижняя граница от него не зависят
- доработка (DL-027, ветка rc/MATH-08-f1, после MATH-07-f1 и HIST-01-f2): модели следуют П11 (з) в редакции MATH-07-f1 — машина на пит-лейне или в боксе на границе разрыва любой длины → П7 (a_lo от конца разрыва); короткий разрыв на трассе — по правилу MATH-07-f1, неопределённость видна в объяснении; стинт, на границе разрыва которого машина была на пит-лейне, нерепрезентативен; тесты-сценарии: машина в боксе перед потерей телеметрии (разрыв 20 с), короткий разрыв на трассе, разрыв ≥ Λ_min; ожидания — литералы из 07 и независимый пересчёт, не вывод кода; E22 — по итогу MATH-07-f1 (расхождение → правка модели, не оракула); П11 (з3) подтверждено пользователем (DL-032): центр — без обслуживания с явной подписью «допущение», диапазон — объединение сценариев без обслуживания и с возможным обслуживанием по П7 (a_lo от конца разрыва), E24 (b); диапазон не выдаётся за гарантированную физическую границу (подпись в объяснении); при новых достоверных данных (наблюдённый визит, ручная отметка, топливо своей машины) неопределённость пересчитывается — тест, что после такой отметки диапазон сужается
- доработка 2 (DL-057, ветка rc/MATH-08-f2, поверх rc/HIST-01-f4): при слиянии HIST-01-f4 тест QA-11 SC25_return_after_7_hours… упал: «car 3: remaining stops not a range» (5…5; у car 2 — 5…6), 12 §4 SC-25 требует «оставшиеся остановки соперников — диапазон». Независимо (вручную или скриптом вне проекта) посчитать по 07 П7, П8, П11 (з2) и временной шкале стинта ожидаемые оставшиеся остановки соперников SC-25 после разрыва 7 ч (фаза текущего стинта и топливо на его начале неизвестны); если код расходится с 07 — исправить в файлах MATH-08 с тестом-литералом; если по 07 точка допустима — ничего не менять и описать расчёт для решения оркестратора; тест QA-11 не менять

<a id="stor-05"></a>

#### STOR-05. Манифест и базовое восстановление (MVP)

`STOR` · размер M · зависит от: STOR-01 · параллельно с: TEL-03, HIST-02, HIST-03, PIT-03, UI-02, UI-03, VIZ-01, MATH-08, QA-12, RPL-05

Устойчивые ID гонки, атомарный манифест и восстановление свёрткой журнала без чекпоинтов (поправка A).

- **Входы:** [06 §2](06-DATA-MODEL-AND-STORAGE.md), [06 §8.2](06-DATA-MODEL-AND-STORAGE.md), [06 §10](06-DATA-MODEL-AND-STORAGE.md), [06 §14](06-DATA-MODEL-AND-STORAGE.md), [05 §13](05-SYSTEM-ARCHITECTURE.md)
- **Создаёт:** `Core/RaceControl/Storage/RaceManifestFile.cs`, `Core/RaceControl/Storage/Recovery.cs`, `Core/RaceControl/Storage/RaceDirectory.cs`, `tests/ApexHUD.Tests/RaceControl/Storage/ManifestTests.cs`, `tests/ApexHUD.Tests/RaceControl/Storage/RecoveryMvpTests.cs`
- **Меняет:** —
- **Выходы:** RaceManifestFile — атомарная запись контрактного RaceManifest (имя файла без столкновения с Contracts.RaceManifest), RaceDirectory (каталог 06 §2), Recovery.RecoverActive → события целых пакетов + разрыв ProcessRestart
- **Тесты:** T-STOR-13, T-STOR-14, T-STOR-15
- **Критерии приёмки:** AC-M-20
- **Риски:** R-05

Готово, когда:
- каталог 06 §2 под %AppData%\ApexHUD\racecontrol\live; имя папки без имён людей, трасса очищена до [a-z0-9-]
- манифест: временный файл → Flush(true) → замена; испорченный манифест → восстановление по заголовкам сегментов, файл переименован в race.json.corrupt-<n>, не удалён
- восстановление: целые пакеты, Seq без дыр, хвост до 1 МиБ сохранён как *.corrupt-tail до обрезки; два восстановления подряд дают одинаковый результат
- дубликаты по Seq и естественному ключу при повторном восстановлении не создаются
- нет места или доступа → результат «только память» с причиной, исключение не выходит наружу
- лимит размера линии 2 ГиБ (06 §14.3)
- тесты пишут только во временный каталог теста, не в %AppData%
- возвращение после долгого отсутствия (06 §14.4, DL-022): линия закрывается только по новой гонке, концу сессии по её правилам или действию пользователя — таймера 30 минут нет (06 §8.2, шаг 6)
- доработка (DL-027, ветка rc/STOR-05-f1, решение пользователя): закрытие линии — только статус в манифесте, файлы гонки не удаляются (06 §9.3, §14.5); каталог сохранённых гонок — перечень манифестов пространства Live с RaceKey, TimelineId, статусом и временем последнего события без свёртки журнала; несколько сохранённых линий Live одновременно; восстановление при старте и закрытие по другой гонке не переводят линию в Aborted — Aborted только явным отказом пользователя, и файлы при этом тоже остаются; закрытую линию можно снова открыть на продолжение (новый сегмент, Seq без дыр и повторов, манифест атомарно); тесты: A закрыта по гонке B → файлы A на месте, A открыта снова → Seq продолжен; два восстановления подряд при двух сохранённых линиях дают одинаковый каталог; консервативное определение состояния (DL-030): статус манифеста не принимается на веру — при старте у каждой линии со статусом не Closed проверяются заголовки сегментов, CRC и непрерывность Seq последнего сегмента; у Closed — хотя бы последний сегмент; найден обрезанный хвост, дыра Seq или не записанный финальный Flush → линия считается неполной журнально (Incomplete в памяти и в манифесте, если запись удаётся), доступные целые пакеты восстанавливаются, хвост сохраняется как *.corrupt-tail; отказ записи манифеста при восстановлении не теряет данные и повторяется при следующем старте с тем же результатом; тесты: манифест Active при недописанном Incomplete, манифест Closed при обрезанном последнем сегменте, манифест недоступен для записи
- доработка 2 (DL-057, ветка rc/STOR-05-f2): находка C11 — Recovery.FillEvents отбрасывает события журнала с совпадающим естественным ключом RaceEventKeys.Of до разрешения слота: у событий экстрактора EntryId = −1, поэтому LapCompleted и Pit* разных машин совпадают (SC-25: RecoverActive вернул 161 из 900 событий; SC-24: 90 из 717), а RecoveryResult.LastSessionTime занижен. Исправление в Recovery.cs без изменения контрактов: дедупликация по Seq, а по естественному ключу — только для событий с разрешённым участником (или ключ с CarIdx при EntryId = −1); все события журнала возвращаются, повтор восстановления не меняет состояние; тесты в файлах STOR-05 на синтетическом журнале нескольких машин с литералами

<a id="qa-12"></a>

#### QA-12. Изоляция тестов с замером аллокаций

`QA` · размер S · зависит от: CORE-01, PIT-01, PIT-02 · параллельно с: TEL-03, HIST-02, HIST-03, PIT-03, UI-02, UI-03, VIZ-01, MATH-08, STOR-05, RPL-05

Тесты фазы 3, утверждающие ноль аллокаций через GC.GetAllocatedBytesForCurrentThread, выполняются без параллельных тестов (DL-020); утверждения не меняются.

- **Входы:** [12 §1](12-TEST-PLAN.md), [11 §5](11-PERFORMANCE-ARCHITECTURE.md)
- **Создаёт:** `tests/ApexHUD.Tests/Support/AllocationSensitiveCollection.cs`
- **Меняет:** `tests/ApexHUD.Tests/RaceControl/Contracts/ContractTests.cs`, `tests/ApexHUD.Tests/RaceControl/Pit/PitVisitEventsTests.cs`, `tests/ApexHUD.Tests/RaceControl/Pit/RefuelObservationTests.cs`
- **Чужие файлы:** `tests/ApexHUD.Tests/RaceControl/Contracts/ContractTests.cs` (владелец CORE: только атрибут [Collection]; CORE-01 завершена); `tests/ApexHUD.Tests/RaceControl/Pit/PitVisitEventsTests.cs` (владелец PIT: только атрибут [Collection]; PIT-01 завершена); `tests/ApexHUD.Tests/RaceControl/Pit/RefuelObservationTests.cs` (владелец PIT: только атрибут [Collection]; PIT-02 завершена)
- **Выходы:** коллекция xUnit AllocationSensitive с DisableParallelization = true
- **Тесты:** полный прогон 6 раз подряд без падений тестов аллокаций
- **Критерии приёмки:** —
- **Риски:** R-14

Готово, когда:
- меняются только атрибуты [Collection] и определение коллекции; ни одно утверждение не ослаблено
- тесты фазы 2 не меняются
- новые тесты с замером аллокаций ставятся в эту коллекцию (правило — в docs/TESTING.md, доработка QA-02)

<a id="rpl-05"></a>

#### RPL-05. Целостность записи .ahtel

`RPL` · размер M · зависит от: PERF-06 · параллельно с: TEL-03, HIST-02, HIST-03, PIT-03, UI-02, UI-03, VIZ-01, MATH-08, STOR-05, QA-12

Устранить потерю учёта кадров в записи телеметрии .ahtel фазы 2 и найти причину падения RecorderTests.A_slow_disk без ослабления требований (DL-029).

- **Входы:** [11 §5](11-PERFORMANCE-ARCHITECTURE.md), [12 §1](12-TEST-PLAN.md), [12 §3](12-TEST-PLAN.md), [01 §3.1](01-PHASE2-INTEGRATION.md)
- **Создаёт:** `tests/ApexHUD.Tests/RaceControl/Replay/RecorderIntegrityTests.cs`, `docs/race-control/results/recorder-integrity.md`
- **Меняет:** `Core/Telemetry/Replay/TelemetryRecording.cs`, `Core/Telemetry/Replay/RecordingCatalog.cs`, `tests/ApexHUD.Tests/RecordingStudioTests.cs`, `Core/Telemetry/Replay/RecordingFormat.cs`, `tests/ApexHUD.Tests/InfrastructureTests.cs`
- **Чужие файлы:** `docs/race-control/results/recorder-integrity.md` (владелец PERF: разбор причины падения A_slow_disk и замеры (DL-029), продолжение PERF-06); `Core/Diagnostics/DiagnosticReport.cs` (владелец INT: DL-038: текст причины пропущенных кадров (не только медленный диск)); `Windows/HubWindow.Telemetry.cs` (владелец UI: DL-038: текст причины пропущенных кадров (не только медленный диск))
- **Выходы:** учёт кадров received = written + dropped при штатном завершении; запись не считается полной, если учёт или финальная запись разрыва не сохранены; разбор причины падения A_slow_disk
- **Тесты:** RecorderIntegrityTests, RecorderTests (фаза 2) без ослабления
- **Критерии приёмки:** —
- **Риски:** R-14

Готово, когда:
- дефект 1: кадры, выброшенные после последнего записанного кадра, отмечаются записью разрыва в самом файле перед End, а не только в метаданных
- дефект 2: кадры, оставшиеся в очереди при остановке писателя по пределу, ошибке записи или нехватке места, считаются выброшенными (DroppedFrames и запись разрыва, если её ещё можно записать)
- штатное завершение: received = written + dropped — счётчик принятых Write кадров, проверка по файлу (RecordingCatalog.Scan) и по метаданным
- ошибка записи, нехватка места, аварийное завершение (процесс убит до End) или невозможность записать финальную запись разрыва → запись не помечена полной ни в файле, ни в метаданных, ни в каталоге; тест на каждый случай через подставной файл или внедрённый сбой, без реального заполнения диска
- поток SDK не блокируется ради гарантированной записи: Write без BlockWhenFull по-прежнему не ждёт (утверждение «Write < 50 мс» сохраняется)
- разбор A_slow_disk по списку пользователя: ограниченная очередь, обратное давление, жизненный цикл производителя и потребителя, остановка и сброс, отмена, выброшенные кадры, взаимоблокировки, зависимость от реального времени, целостность записанной истории; гипотеза «запуск писателя медленнее окна теста» подтверждена или опровергнута измерением; результаты на свободной машине и под контролируемой нагрузкой — отдельно, с классом замера (11 §5)
- тест медленного диска: детерминированная синхронизация (событие «писатель взял элемент и стоит», ожидание опустошения очереди) вместо Thread.Sleep; исходные требования теста сохраняются, ни одно утверждение не ослаблено, таймауты не увеличены без доказанного обоснования в recorder-integrity.md
- тесты фазы 2 записи (RecorderTests, LifecycleTests, PlaybackSeekTests) проходят на свободной машине; изменение каждого существующего теста перечислено и обосновано в recorder-integrity.md
- доработка (DL-034): разбор падения RecordingTests.Truncated_recording_plays_up_to_the_cut (InfrastructureTests.cs, FileNotFoundException во временной папке под нагрузкой) — причина подтверждена или опровергнута измерением; правка вне файлов задачи — только после вопроса оркестратору
- доработка (DL-038, ветка rc/RPL-05-f1, решения пользователя): (1) тест фазы 2 RecordingTests.Truncated_recording_plays_up_to_the_cut — детерминированное ожидание завершения записи с ограниченным таймаутом и проверкой конечного состояния записывающего (Stopped) до чтения файла; исходные утверждения сохраняются; ожидание никогда не бесконечное; возврат Dispose до завершения писателя не скрывается, а виден в провале с понятным сообщением; (2) отдельный тест истечения тайм-аута остановки: Dispose вернулся по пределу, а писатель ещё работает — запись не считается завершённой ни в файле, ни в метаданных, ни в каталоге; после фактического завершения писателя состояние согласовано; (3) проверка отсутствия утечек: поток писателя завершён, файловые дескрипторы закрыты (файл можно открыть на запись или переименовать) — в обычном случае и после истечения тайм-аута; (4) RecordingFileWriter.Finish закрывает поток файла и при сбое внутри Finish; (5) тексты DiagnosticReport и HubWindow.Telemetry называют причины пропуска кадров точно (медленный диск, ошибка записи, остановка по пределу), без «диск не успевал» как единственной причины; приоритет потока писателя не меняется (решение пользователя: производительность iRacing важнее скорости завершения фоновой записи; повышение — только после измерений на интегрированной сборке и отдельного решения); другие тесты фазы 2 не меняются

### Волна M3 — Стратегия, Strategist, TelemetryService

<a id="tel-04"></a>

#### TEL-04. Интеграция TelemetryService

`TEL` · размер M · зависит от: TEL-01 · параллельно с: MATH-02, UI-04, HIST-06, QA-13

Сервис телеметрии передаёт события в канал и сам порождает события разрывов.

- **Входы:** [01 §3.1](01-PHASE2-INTEGRATION.md), [05 §2](05-SYSTEM-ARCHITECTURE.md), [05 §5](05-SYSTEM-ARCHITECTURE.md), [05 §9](05-SYSTEM-ARCHITECTURE.md)
- **Создаёт:** `tests/ApexHUD.Tests/RaceControl/Extraction/TelemetryServiceEventsTests.cs`
- **Меняет:** `Core/Telemetry/TelemetryService.cs`, `Core/Telemetry/TelemetryConfig.cs`
- **Чужие файлы:** `Core/RaceControl/History/TimelineRouter.cs` (владелец HIST-06: DL-048: разрыв ReplayNotLive выпускает сервис по окну просмотра; маршрутизатор не добавляет второй); `tests/ApexHUD.Tests/RaceControl/Scenarios/MvpScenarioTests.cs` (владелец QA-04: DL-048: снять Skip с наблюдаемой части SC-19 после исправления, ожидание не меняется; добавить конвейерный тест SC-23 для удержанного конца гонки (DL-051))
- **Выходы:** TelemetryServiceOptions.RaceEvents, ConnectionId, PlaybackEpoch, слот LiveRaceSample, TelemetryConfig.EmitRaceEvents
- **Тесты:** SC-10 (разрыв с границами), SC-22 (эпохи), LifecycleTests и ServiceAndSoakTests — без правок
- **Критерии приёмки:** AC-M-02, AC-M-03, AC-M-14
- **Риски:** R-01

Готово, когда:
- без канала — поведение как в v1.4.0
- после Build буфер кадра вычитывается в канал
- разрывы: Fresh ↔ Stale/Lost, переподключение, рост GapFrames, перемотка вперёд без кадров, смена Generation
- EmitRaceEvents не входит в SourceKey: включение не увеличивает Generation
- в потоке телеметрии нет IO
- доработка (DL-048, ветка rc/TEL-04-f1): дефект из results/qa04-findings.md §5 — TransferFrame выпускает разрыв ReplayNotLive при начале и конце просмотра реплея (границы — окно просмотра, 05 §9.4), даже если в окне нет событий; маршрутизатор не добавляет второй разрыв (общая правка TimelineRouter.cs, владелец HIST-06); тест SC-19 в MvpScenarioTests разделяется по 12 §4: наблюдаемая часть (разрыв по окну просмотра) — без Skip, часть «кадры идут в IracingReplay» без событий не наблюдаема — помечается так в 12 §4 оркестратором
- доработка (DL-051, та же ветка rc/TEL-04-f1, после пункта DL-048): потеря RaceSessionEnded при переполнении канала (results/qa04-findings.md §9.6) — сервис удерживает отвергнутый каналом RaceSessionEnded и предлагает его первым, когда в кольце есть место для него и ожидающего маркера; пока конец удержан, черновики более поздних кадров учитываются как потерянные (ничто не обгоняет конец); при смене поколения удержание сбрасывается после последней попытки; без приоритета в канале, без изменения контрактов и ёмкости, без аллокаций на кадр; модульные тесты TEL-04 и конвейерный тест SC-23 (конец с исходным временем и причиной Checkered после разрыва переполнения) по §9.6

<a id="math-02"></a>

#### MATH-02. Чистая позиция, алерты, поток стратегии

`MATH` · размер L · зависит от: MATH-01, PIT-03, HIST-01, MATH-06, MATH-07, MATH-08 · параллельно с: TEL-04, UI-04, HIST-06, QA-13

Базовая чистая позиция, алерты и поток ApexHUD-Strategy с ограниченной частотой.

- **Входы:** [07 §7](07-STRATEGY-MATHEMATICS.md), [07 §9](07-STRATEGY-MATHEMATICS.md), [07 §10](07-STRATEGY-MATHEMATICS.md), [04 §7.3](04-PRODUCT-REQUIREMENTS.md), [04 §7.4](04-PRODUCT-REQUIREMENTS.md), [05 §8](05-SYSTEM-ARCHITECTURE.md), [07 §13](07-STRATEGY-MATHEMATICS.md)
- **Создаёт:** `Core/RaceControl/Strategy/NetPositionModel.cs`, `Core/RaceControl/Strategy/Alerts.cs`, `Core/RaceControl/Strategy/Explanations.cs`, `Core/RaceControl/Strategy/StrategyEngine.cs`, `tests/ApexHUD.Tests/RaceControl/Strategy/NetPositionTests.cs`, `tests/ApexHUD.Tests/RaceControl/Strategy/AlertsTests.cs`, `tests/ApexHUD.Tests/RaceControl/Strategy/StrategyEngineTests.cs`
- **Меняет:** —
- **Чужие файлы:** `tests/ApexHUD.Tests/RaceControl/Scenarios/MvpScenarioTests.cs` (владелец QA-04: DL-048: снять Skip с SC04 после исправления перевода круга визита; ожидание не меняется); `Core/RaceControl/Strategy/PitAnomaly.cs` (владелец PIT: DL-067: базовая стоянка и типичные стоянки по типу будущей остановки (со сменой пилота или без), 07 §4.3; DL-069, DL-070: предикат стинтов для стоянок со сменой пилота, 07 П6)
- **Выходы:** StrategyEngine : IStrategyView, StrategySnapshot (MVP)
- **Тесты:** T-MATH-11…14, E4 литералами, StrategyEngineTests: частота, отмена, ошибка, T-MATH-25, T-MATH-26
- **Критерии приёмки:** AC-M-08, AC-M-11, AC-M-17, AC-M-22
- **Риски:** R-17

Готово, когда:
- E4: порядок B, A, D, C; диапазоны P1–P2, P1–P2, P3, P4
- инварианты: без остановок = фактическая позиция в классе; лишняя остановка не улучшает позицию; общий сдвиг R не меняет порядок
- алерты 04 §7.4 с причиной и ссылкой на событие, повторы гасятся
- debounce 250 мс, не чаще раза в секунду, отмена между участниками; не пересчитывается на каждом кадре
- ошибка → прошлый снимок с пометкой «устарел»
- «почему изменилось» (MVP): какие входы изменились
- поправка B (07 §13, случаи 1, 2, 5, 6, 7, 12): текущий пит учитывается один раз; неизвестные данные не улучшают чистую позицию соперников; детерминированное правило ничьей; пересекающиеся диапазоны; только внутри класса
- доработка (DL-044, ветка rc/MATH-02-f1, решение пользователя): алерт FuelSaveNeeded по 07 §5.1 — целевая дистанция до следующей запланированной остановки, на последнем стинте до финиша; s = b − F_now / (D + m) из существующих величин FuelTracker и модели остановок, без второй модели расхода и резерва; без достоверной D алерта нет; текст — необходимая экономия «оценка», не гарантированно достижимая; тесты по E7b (оба случая, отсутствие плана, неизвестный конец гонки, непригодные данные топлива, 24-часовая гонка с остановками впереди не даёт постоянного алерта)
- доработка 2 (DL-048, ветка rc/MATH-02-f2): дефект из results/qa04-findings.md §2–§3 — номер круга визита (CarIdxLap, RaceEventExtractor) переводится в прогресс 07 §2.1 (круг − 1 + доля) во всех местах StrategyEngine (LapProgress и места использования отметок визита, включая запасной путь начала стинта StintStartProgress и PartialStart после разрыва); фикстуры StrategyEngineTests выражаются в CarIdxLap; тесты: E3 через конвейер даёт окно 107–109, E[L_stop] сценария SC-01 = 27.2 с (B 25.9 с) по аналитике сценария; Skip с MvpScenarioTests.SC04 снимается (общая правка, владелец QA-04), ожидание не меняется
- доработка 3 (DL-067, DL-068, ветка rc/MATH-02-f3-r2): тип будущей остановки (последняя сравнимая остановка; без своих — преобладающий тип класса; при равенстве или без остановок — без смены пилота), E[S | тип] — медиана участника этого типа, при < 2 визитах — медиана класса этого типа, типы не смешиваются, без данных типа — неизвестно (07 §4.3); П6, П11 и базовая линия аномалии §4.4 не меняются; тесты: командная гонка со сменой пилота на каждой остановке, смешанная гонка, та же гонка со сменами и без (метаморфный), короткая аномальная смена пилота не закрывает полный стинт
- доработка 4 (DL-069, DL-070, DL-071, ветка rc/MATH-02-f4-r3): для правил стинтов (П6, П7, П10, П11) стоянка со сменой пилота сравнивается с базой сравнимых стоянок со сменой пилота класса, включая саму стоянку, при хотя бы одной другой такой стоянке, иначе с базой класса без смены пилота, порог max(5 с, 3·σ̂), без базы — не подтверждена; исключение 30 с — только для вердикта и алерта §4.4; сила E[L_stop] ограничена числом стоянок типа (0/1/2/≥ 3); тесты: 35 с среди ≈ 60 с, без других смен пилота, единственная смена пилота, малая выборка 35/60 с, командная и смешанная гонки, эквивалентность со сменами пилота и без

<a id="ui-04"></a>

#### UI-04. Overview, Strategy, Teams, Events и Strategist

`UI` · размер L · зависит от: UI-02, UI-03, VIZ-01 · параллельно с: TEL-04, MATH-02, HIST-06, QA-13

Разделы S-01, S-03 (база), S-05, S-10 и рабочее пространство Strategist из всех M-разделов.

- **Входы:** [04 §2](04-PRODUCT-REQUIREMENTS.md), [04 §4](04-PRODUCT-REQUIREMENTS.md), [04 §7](04-PRODUCT-REQUIREMENTS.md), [04 §8](04-PRODUCT-REQUIREMENTS.md), [09](09-DESIGN-SYSTEM.md), [10](10-UI-UX-SPECIFICATION.md), [10 §12](10-UI-UX-SPECIFICATION.md)
- **Создаёт:** `Windows/RaceControl/Views/Overview/**`, `Windows/RaceControl/Views/Strategy/**`, `Windows/RaceControl/Views/Teams/**`, `Windows/RaceControl/Views/Events/**`, `Windows/RaceControl/Shell/StrategistWorkspace.xaml`, `Windows/RaceControl/Shell/StrategistWorkspace.xaml.cs`, `tests/ApexHUD.Tests/RaceControl/UI/StrategistLayoutTests.cs`
- **Меняет:** `Windows/RaceControl/Shell/Workspaces.cs`
- **Чужие файлы:** `Windows/RaceControl/Controls/Charts/TimeAxis.cs` (владелец VIZ-01: DL-042: правило «SelectedEntryId по умолчанию = OwnEntryId» (05 §3.2, DL-041) для общего выбора ChartSelection); `Windows/RaceControl/Views/LiveTiming/LiveTimingViewModel.cs` (владелец UI-02: DL-042: то же правило для выбора в Live Timing и синхронизация выбора между панелями)
- **Выходы:** Strategist и остальные M-пространства из 04 §8
- **Тесты:** StrategistLayoutTests, AC-UX-01 и AC-UX-08 — через харнесс QA-05
- **Критерии приёмки:** AC-M-11, AC-UX-01, AC-UX-08, AC-UX-11
- **Риски:** R-02, R-17

Готово, когда:
- S-01, S-03 (база), S-05, S-10 с алертами и причинами
- Q1–Q8 при 1920×1080 без прокрутки (Q7 — Advanced)
- выбор команды синхронизирован во всех панелях за ≤ 250 мс
- покрытие истории и свежесть видны
- второстепенные панели S-06, S-08, S-10 сворачиваются в заголовок; S-03 не сворачивается (10 §12)
- SelectedEntryId по умолчанию = OwnEntryId (05 §3.2, DL-041, DL-042): пока пользователь не выбрал команду, фокус всех панелей следует за OwnEntryId, в том числе за его автоматическим назначением; выбор пользователя не перекрывается сменой OwnEntryId; фокус не меняет OwnEntryId и камеру; тесты на каждое разделение
- доработка (DL-046, ветка rc/UI-04-f1): текст алерта FuelSaveNeeded — через Alerts.FuelSaveText (необходимая экономия до планового пита на круге K или до финиша, «оценка», без обещания достижимости); плитка топлива S-03 показывает ту же величину s по 07 §5.1, а не SaveNeededPerLap фазы 2; тесты текста и плитки

<a id="hist-06"></a>

#### HIST-06. Журнал в потоке истории (MVP)

`HIST` · размер M · зависит от: HIST-03, STOR-05 · параллельно с: TEL-04, MATH-02, UI-04, QA-13

Поток истории пишет журнал при включённой записи и восстанавливает линию после перезапуска свёрткой журнала (поправка A).

- **Входы:** [05 §6.3](05-SYSTEM-ARCHITECTURE.md), [05 §7.5](05-SYSTEM-ARCHITECTURE.md), [05 §13](05-SYSTEM-ARCHITECTURE.md), [06 §7](06-DATA-MODEL-AND-STORAGE.md), [06 §14](06-DATA-MODEL-AND-STORAGE.md)
- **Создаёт:** `tests/ApexHUD.Tests/RaceControl/History/HistoryJournalMvpTests.cs`
- **Меняет:** `Core/RaceControl/History/HistoryEngine.cs`, `Core/RaceControl/History/TimelineRouter.cs`, `tests/ApexHUD.Tests/RaceControl/History/TimelineRouterTests.cs`
- **Чужие файлы:** `tests/ApexHUD.Tests/RaceControl/History/HistoryEngineTests.cs` (владелец HIST-03: DL-042: SC_23_generation_change_closes_the_gap_in_the_old_generation_before_any_new_event подаёт во второе поколение ту же гонку 5001, что по DL-031 (а) продолжает линию; меняется только SubSessionId второго поколения на другую гонку (5002), ни одно утверждение не меняется; продолжение той же гонки проверяет отдельный тест HIST-06)
- **Выходы:** HistoryEngine: SetHistoryRecording, восстановление при старте, DurabilityState отметок
- **Тесты:** HistoryJournalMvpTests, T-STOR-15 (с потоком истории)
- **Критерии приёмки:** AC-M-20, AC-M-21, AC-M-23
- **Риски:** R-05

Готово, когда:
- пишется только живая линия (D-13) и только при включённой записи
- ручные отметки — сразу, автоматические — пакетами ≤ 1 с; отметка Durable только после подтверждения писателя
- восстановление Active-линии свёрткой журнала; первым после восстановления — разрыв ProcessRestart
- Dispose: дочитать канал, применить накопленный разрыв, сбросить журнал; не успели — манифест Incomplete (05 §7.5)
- ошибка диска → «только память», алерт, отметки Failed; повтор не чаще раза в 30 с
- IO только в потоке истории; телеметрия не ждёт
- возвращение после долгого отсутствия (06 §14.4, DL-022): тот же RaceKey (SubSessionId, SessionNum) в Live → события идут в восстановленную линию, не в новую; первым — ProcessRestart с границами по SessionTime; OwnEntryAssigned{User} и отметки восстановлены; офлайн-сессия после перезапуска — новая линия
- возврат к сохранённой гонке (DL-027, решение пользователя, 06 §14.5): при достоверном совпадении идентичности (пространство Live, SubSessionId ≠ 0, тот же SessionNum, та же трасса и тип сессии, SessionTime нового кадра не меньше последнего в журнале) события идут в сохранённую линию любого статуса — Active, Recovered, Closed (по другой гонке, по сроку сессии или пользователем), Incomplete; линия снова Active, первым — разрыв с границами по SessionTime (причина из существующих: ProcessRestart после перезапуска, SourceChanged без перезапуска; новая причина — только через CORE-02); совпадение недостоверно → новая линия, сохранённая не меняется и не сливается; тесты: A → B → A без перезапуска и с перезапуском — одна линия A, одна линия B, Seq без дыр и повторов, отметки обеих на месте; та же SubSessionId, но SessionTime назад или другая трасса → новая линия
- без ошибочного объединения (DL-028): ключ онлайн-гонки при восстановлении собирается из журнала (SubSessionId и TrackId из RaceSessionStarted, SessionNum из заголовка), RosterHash для онлайн-гонки не нужен; тесты на необъединение: разные SubSessionId при одной трассе и одном времени; та же SubSessionId, другой SessionNum (квалификация и гонка); та же SubSessionId, другой тип сессии; рестарт сессии администратором (SessionTime назад); офлайн-сессия с тем же составом и трассой после перезапуска ApexHUD; офлайн внутри одного процесса — по полному ключу экстрактора (TrackId, RosterHash, время первого кадра); в каждом — сохранённая линия не изменена, события не попали в чужую линию
- полнота журнала (DL-029, решение пользователя): манифест Closed — только после успешного финального Flush без диапазонов Failed; ошибка записи, нехватка места, сбой финального Flush или незавершённый Dispose → Incomplete с причиной (05 §7.5), не Closed; аварийное завершение (процесс убит) оставляет Active и при следующем старте идёт восстановление, а не чтение как полной; тесты на каждый случай с подставным журналом; корректное завершение журнала и полнота наблюдения независимы (DL-030): Closed может содержать явно записанные разрывы наблюдения, а Incomplete говорит только о журнале; если статус Incomplete не удалось записать из-за отказа диска, манифест остаётся прежним (Active), и следующий старт определяет состояние консервативно — по самому журналу (STOR-05-f1), восстанавливая доступные целые пакеты
- согласование маршрутизатора HIST-03 с 06 §14.5 и DL-028 (DL-031; HIST-03 сделан от базы до этих решений): (а) закрытая линия Live — по другой гонке, по смене поколения источника, по сроку или пользователем — снова принимает события при достоверном совпадении идентичности, в том числе без перезапуска (A → B → A, Live → запись → Live), с разрывом SourceChanged; сейчас маршрутизатор принимает только восстановленную при старте линию; (б) офлайн (SubSessionId = 0): без RosterHash в событиях совпадение SessionNum + TrackId + неубывающий SessionTime недостаточно — продолжение только внутри одного поколения источника без промежуточного RaceSessionEnded или нового RaceSessionStarted, иначе новая линия; (в) ProcessRestart при принятии восстановленной линии пишет маршрутизатор (HIST-03), HIST-06 его только записывает в журнал — без второго события; (г) восстановление — до Start или до первого RaceSessionStarted Live (условие HIST-03), иначе отказ без слияния; тесты: A → B → A без перезапуска и через смену поколения, два офлайн-заезда на одной трассе подряд и через переподключение — без слияния
- уточнение (DL-040): маршрутизатор HIST-03 меняется в этой задаче (TimelineRouter.cs, TimelineRouterTests.cs); три теста HIST-03, утверждающие поведение до DL-027 и DL-031 (T_HIST_08_new_generation_closes_the_old_timeline_even_for_the_same_race, Offline_session_continues_only_on_the_same_track_and_session_with_time_not_going_back, User_close_ends_the_timeline_and_later_events_of_the_race_start_a_new_one), переводятся на 06 §14.5 с сохранением инвариантов: пространства не смешиваются, разные гонки не сливаются, Seq без дыр; каждое изменение ожидания объяснено ссылкой на решение пользователя; офлайн-ключ гонки согласован между экстрактором, маршрутизатором и восстановлением
- доработка (DL-042, ветка rc/HIST-06-r3 от rc/HIST-06-r2): в SC_23_generation_change… второе поколение получает другую гонку (5002), утверждения не меняются; политика манифеста (Active после чистого Dispose для восстановления, открытая линия после SourceChanged до другой гонки, отказ применяется в потоке истории) сверена с 06 §8.2, §14.4, §14.5 и описана оркестратором в 06; полная независимая проверка HIST-06
- доработка 4 (DL-056, ветка rc/HIST-06-f4): находки QA-11 F1 и F3. F1: разрыв продолжения после восстановления (ProcessRestart, SourceChanged) начинается с последнего SessionTime в журнале (06 §8.2, шаг 5), а не с LastSessionTime свёрнутого состояния (SC-24: 6997.317, а не 6988.117 с). F3: A (поколение 1) → B (поколение 2, Live) → A (поколение 3) продолжает A первым событием SourceChanged с границами по SessionTime, а не LateJoin 0…730 с; SourceChanged поколения 1 получает конец (DL-043 (в)). Тесты — в файлах HIST-06; Skip тестов QA-11 снимает QA-11-f1

<a id="qa-13"></a>

#### QA-13. Ранние снимки разделов UI-02, UI-03, VIZ-01

`QA` · размер M · зависит от: UI-02, UI-03, VIZ-01, TEL-03, HIST-03, INT-02 · параллельно с: TEL-04, MATH-02, UI-04, HIST-06

Часть QA-05 раньше срока по решению пользователя (DL-033): --capture-scenarios <dir> --racecontrol-sections рисует настоящие WPF-разделы Live Timing, Pit Wall, стинты, карту и темп на данных симулятора через конвейер фазы 3 и сохраняет PNG для приёмки.

- **Входы:** [12 §8](12-TEST-PLAN.md), [10 §8](10-UI-UX-SPECIFICATION.md), [10 §5](10-UI-UX-SPECIFICATION.md), [09 §5](09-DESIGN-SYSTEM.md), [01 §3.4](01-PHASE2-INTEGRATION.md)
- **Создаёт:** `Core/Diagnostics/RaceControlCapture.cs`, `tests/ApexHUD.Tests/RaceControl/Visual/SectionCaptureTests.cs`
- **Меняет:** `Core/Diagnostics/ScenarioScreenshots.cs`
- **Выходы:** PNG разделов UI-02, UI-03, VIZ-01 по сценам 12 §8, список сцен и проверок
- **Тесты:** SectionCaptureTests: сцены строятся без окна поверх экрана, обрезанный текст и выход за пределы раздела ловятся автоматически
- **Критерии приёмки:** AC-UX-01, AC-UX-04, AC-UX-05, AC-UX-07
- **Риски:** R-02

Готово, когда:
- ключ читается через Environment.GetCommandLineArgs(); App.xaml.cs не меняется
- данные — только симулятор фазы 3 или локальные синтетические записи; поток кадров через SnapshotBuilder (EmitRaceEvents), канал, HistoryEngine и компоновщик INT-02, без подмены значений в видах; фиксированное время; данные пользователя и %AppData% не трогаются
- разделы регистрируются в RaceControlWindow тем же API, что даст хост (SetSectionView, PitWallView.Register, RaceChartViews.Register); проводка хоста остаётся INT-01
- разрешения 1920×1080, 2560×1440, 3840×2160 и плотности Compact, Comfortable, Large (09 §5); снимок рендерится в заданный размер без зависимости от монитора разработчика (окно Windows не растягивается сверх экрана, DL-024); масштаб 150 % — только если это возможно без смены системного DPI и без новых системных вызовов, иначе NOT RUN с причиной
- состояния: данные есть, данных нет («—»/«?»), разрыв наблюдения, отметка Pending/Failed, развёрнутый график
- автоматические проверки вёрстки — признаки, а не приёмка: «визуально верно» решает пользователь (AGENTS.md §5)
- запуск харнесса — только когда iRacing не запущен (проверка процесса перед стартом, иначе отказ)
- PNG не коммитятся

### Волна M4 — Хост и сквозные сценарии

<a id="int-01"></a>

#### INT-01. Хост, настройки, App, горячая клавиша

`INT` · размер L · зависит от: TEL-03, TEL-04, HIST-02, HIST-03, MATH-02, INT-02, UI-01 · параллельно с: QA-04

Race Control работает внутри ApexHUD: хост потоков, настройки v4, открытие окна, завершение.

- **Входы:** [05 §2](05-SYSTEM-ARCHITECTURE.md), [05 §10](05-SYSTEM-ARCHITECTURE.md), [05 §13](05-SYSTEM-ARCHITECTURE.md), [04 §10](04-PRODUCT-REQUIREMENTS.md), [01 §3.5](01-PHASE2-INTEGRATION.md), [05 §7.5](05-SYSTEM-ARCHITECTURE.md), [10 §12](10-UI-UX-SPECIFICATION.md)
- **Создаёт:** `Core/RaceControl/RaceControlHost.cs`, `Core/Settings/RaceControlSettings.cs`, `tests/ApexHUD.Tests/RaceControl/Integration/HostLifecycleTests.cs`, `tests/ApexHUD.Tests/RaceControl/Integration/SettingsMigrationV4Tests.cs`, `tests/ApexHUD.Tests/RaceControl/Integration/OpenRaceControlHotkeyTests.cs`
- **Меняет:** `App.xaml.cs`, `Core/Settings/AppSettings.cs`, `Core/Settings/SettingsPersistence.cs`, `Core/Input/Hotkeys.cs`
- **Чужие файлы:** `tests/ApexHUD.Tests/LayoutProfileTests.cs` (владелец ORCH: DL-047, решение пользователя: в тесте фазы 2 A_schema_2_file_keeps_its_layout_as_the_Default_profile ожидаемый номер схемы меняется литералом 3 → 4 (не через CurrentSchemaVersion); остальные утверждения и проверка миграции старой схемы не меняются)
- **Выходы:** RaceControlHost, настройки RaceControl (схема 4), HotkeyAction.OpenRaceControl
- **Тесты:** T-UI-02 (хост), HostLifecycleTests: внедрение сбоя в потоки, SettingsMigrationV4Tests на синтетических копиях схем v1–v3
- **Критерии приёмки:** AC-M-12, AC-M-13, AC-M-14, AC-M-17, AC-M-21, AC-UX-11
- **Риски:** R-01, R-02, R-06

Готово, когда:
- хост создаётся после TelemetryService без IO; при старте сбора включает EmitRaceEvents через with (Generation не растёт)
- окно открывается из трея и горячей клавиши (по умолчанию не назначена); кнопка Hub — UI-05
- сбор истории начинается при первом открытии окна и после закрытия идёт до конца текущей гонки; если гонка закончилась при закрытом окне и выключенной записи, сбор останавливается и память освобождается (04 §10)
- закрытие окна не завершает ApexHUD
- CleanShutdown → Dispose ≤ 5 с после остановки телеметрии
- исключения потоков изолированы, оверлеи работают
- схема 3 → 4 только добавляет значения по умолчанию; Sanitize ограничивает диапазоны; ResetToDefault не трогает RaceControl.Window
- HistoryRecording = Off; запись на диск — INT-04
- порядок завершения: телеметрия остановлена → канал Complete с накопленным разрывом → поток истории дочитал (05 §7.5)
- настройки v4 содержат Density, UiScale, CollapsedPanels, UserColumns (10 §12) со значениями по умолчанию; Sanitize ограничивает UiScale 80…200
- в рабочем конвейере OwnEntryId назначается автоматически по PlayerCarIdx (TEL-03, DL-042) — тест через хост с симулятором; камера (CamCarIdx) только читается и на OwnEntryId не влияет
- рабочее пространство Strategist регистрируется в настоящем окне (StrategistWorkspace.Register с графиками, командами, картами и часами интерфейса, UI-04, DL-043) — тест через хост, что панели S-01, S-03, S-05, S-10 видны в окне
- запас топлива стратегии StrategySettings.FuelMarginLaps передаётся из AppSettings.FuelSafetyMarginLaps (тот же m, что у FuelTracker, 07 §5.1, DL-046), как и TimedRaceExtraLap; тест, что изменение настройки доходит до алерта
- доработка (DL-047, ветка rc/INT-01-r2 от rc/INT-01): номер схемы настроек 4 (CurrentSchemaVersion = 4, шаг миграции 3 → 4 только добавляет значения по умолчанию); в LayoutProfileTests.cs только литерал 3 → 4; Skip снят с SettingsMigrationV4Tests.The_file_is_written_as_schema_4; тест, что все существующие настройки пользователя (виджеты, профили, горячие клавиши, топливо, раскладки) сохраняются при миграции 1, 2, 3 → 4; полная независимая проверка INT-01

<a id="qa-04"></a>

#### QA-04. Сценарии MVP сквозь конвейер

`QA` · размер L · зависит от: TEL-03, TEL-04, HIST-02, HIST-03, MATH-02, PIT-03, INT-02, QA-03 · параллельно с: INT-01

Симулятор → TelemetryService → канал → история → стратегия → кадр, ожидания из 12 §4.

- **Входы:** [12 §3](12-TEST-PLAN.md), [12 §4](12-TEST-PLAN.md), [07 §12](07-STRATEGY-MATHEMATICS.md)
- **Создаёт:** `tests/ApexHUD.Tests/RaceControl/Scenarios/RaceControlRig.cs`, `tests/ApexHUD.Tests/RaceControl/Scenarios/MvpScenarioTests.cs`
- **Меняет:** —
- **Чужие файлы:** `docs/race-control/results/qa04-findings.md` (владелец PERF: DL-045: отчёт разбора расхождений QA-04 с 12 §4 — новый файл в results/, рядом с отчётами PERF-06 и RPL-05)
- **Выходы:** RaceControlRig — стенд без App для сценарных и нагрузочных тестов
- **Тесты:** SC-01, SC-03, SC-04, SC-05, SC-06, SC-07, SC-08, SC-09, SC-10, SC-11, SC-16, SC-18, SC-19, SC-20, SC-21, SC-22, SC-23
- **Критерии приёмки:** AC-M-01, AC-M-02, AC-M-03, AC-M-07, AC-M-08, AC-M-09, AC-M-10, AC-M-21
- **Риски:** R-07

Готово, когда:
- ожидания — литералы из 12 §4 и 07 §12 (оракулы а, б, в, д)
- ни одно ожидаемое значение не вычислено проверяемым кодом
- разбор расхождений (DL-045, ветка rc/QA-04-f1, только анализ): SC-01 (E4: порядок net и E[L_stop] стратегии 22.3–23.6 с против аналитики сценария, исключение стоянок C 30 с из E[S_C]), SC-04 (окно 108–110 против 107–109 E3: отсчёт возраста стинта по П9 и шкале MATH-07-f1 против линии конца круга), SC-19 (окно реплея без событий не даёт разрыва ReplayNotLive, 05 §9.4); для каждого — независимый пересчёт и вывод: дефект кода (владелец, точное место, предлагаемая правка), устаревший или неоднозначный документ (какое ожидание, пересчёт) или сценарий не воспроизводит входы оракула; код, тесты и документы не меняются; отчёт — docs/race-control/results/qa04-findings.md; исправления — отдельными доработками по решению оркестратора или пользователя
- разбор (DL-047, ветка rc/QA-04-f2, только анализ): потеря RaceSessionEnded при переполнении канала не считается решённой ёмкостью 8192 — проверить покрытие существующими механизмами восстановления после потери событий (разрыв ChannelOverflow, ResultsSnapshotObserved из SessionInfo, состояние сессии в LiveRaceSample, закрытие линии по сроку 06 §8.2, восстановление и продолжение линии 06 §14.4–14.5): что восстанавливается (конец гонки, итоги, статус линии, прогноз финиша), что нет и с каким следствием для пользователя; вывод — достаточно ли существующих механизмов или нужна минимальная правка (владелец, место) без расширения архитектуры; дополнение в docs/race-control/results/qa04-findings.md
- доработка 3 (DL-049, ветка rc/QA-04-f3, после MATH-02-f2, решение пользователя): тест SC-01 в MvpScenarioTests проверяет новое ожидание 12 §4 литералами (E[L_stop] A, C, D 27.2 [25.27..29.13], B 25.9, X 0; n A 2, B 2, C 3 (2–3), D 2; ρ_D 0; чистая A P1, B P2, D P3 (P3–P4), C P4 (P3–P4)) и снимает Skip; T-MATH-11 (E4) не меняется

### Волна M5 — Hub, харнесс, мутации, бюджеты

<a id="ui-05"></a>

#### UI-05. Hub: вход в Race Control и оговорка

`UI` · размер S · зависит от: INT-01, COMP-03 · параллельно с: INT-03, QA-05, QA-07M, PERF-01, INT-08, UI-09

Кнопка «Race Control», строка состояния истории и текст ComplianceText в Hub.

- **Входы:** [05 §10](05-SYSTEM-ARCHITECTURE.md), [02 §8](02-IRACING-COMPLIANCE.md)
- **Создаёт:** `tests/ApexHUD.Tests/RaceControl/UI/HubEntryTests.cs`
- **Меняет:** `Windows/HubWindow.xaml`, `Windows/HubWindow.xaml.cs`
- **Выходы:** —
- **Тесты:** HubEntryTests
- **Критерии приёмки:** AC-M-12, AC-M-14
- **Риски:** —

Готово, когда:
- кнопка открывает или активирует окно
- строка состояния истории
- оговорка в «О программе»
- остальные страницы Hub не меняются; сравнение со снимками фазы 2 — при запуске харнесса (Q-04)

<a id="int-03"></a>

#### INT-03. Диагностика Race Control

`INT` · размер S · зависит от: INT-01 · параллельно с: UI-05, QA-05, QA-07M, PERF-01, INT-08, UI-09

Раздел «Race Control» в диагностическом отчёте.

- **Входы:** [01 §3.4](01-PHASE2-INTEGRATION.md)
- **Создаёт:** `tests/ApexHUD.Tests/RaceControl/Integration/DiagnosticSectionTests.cs`
- **Меняет:** `Core/Diagnostics/DiagnosticReport.cs`
- **Выходы:** —
- **Тесты:** DiagnosticSectionTests: нет имён и путей пользователя
- **Критерии приёмки:** —
- **Риски:** —

Готово, когда:
- состояние хоста, пространство и линия времени, событий в секунду, потери канала, стратегия p50 и p99, время кадра компоновщика
- ScrubPaths применяется
- доработка (DL-054): выполняется в ветке rc/INT-08-f2 (подключение и замеры — в файлах INT-08; DiagnosticReport.cs — sharedEdit INT-08); задача закрывается после принятия INT-08-f2; размера журнала и последнего чекпоинта в MVP нет (чекпоинты — Hardening, STOR-02/HIST-04), раздел показывает DurableSeq и счётчики журнала

<a id="qa-05"></a>

#### QA-05. Харнесс снимков Race Control

`QA` · размер M · зависит от: INT-01, UI-04, QA-13 · параллельно с: UI-05, INT-03, QA-07M, PERF-01, INT-08, UI-09

--capture-scenarios <dir> --racecontrol рисует настоящее окно на данных симулятора и проверяет вёрстку автоматически.

- **Входы:** [12 §8](12-TEST-PLAN.md), [10 §8](10-UI-UX-SPECIFICATION.md), [01 §3.4](01-PHASE2-INTEGRATION.md), [10 §12](10-UI-UX-SPECIFICATION.md)
- **Создаёт:** `tests/ApexHUD.Tests/RaceControl/Visual/CaptureChecksTests.cs`
- **Меняет:** `Core/Diagnostics/ScenarioScreenshots.cs`, `Core/Diagnostics/RaceControlCapture.cs`
- **Чужие файлы:** `tests/ApexHUD.Tests/RaceControl/UI/WindowStyleTests.cs` (владелец UI-01: DL-055: Sta.Run сериализует тела UI-тестов общей блокировкой — гонка WPF при параллельной загрузке BAML остановила слияние QA-05)
- **Выходы:** сцены 12 §8, режим замера стоимости снимка оверлеев с окном и без (для PERF-03)
- **Тесты:** CaptureChecksTests: обрезанный текст, моноширинные цифры, элементы в пределах окна (контраст токенов — ThemeTokenTests в UI-01)
- **Критерии приёмки:** AC-UX-01, AC-UX-04, AC-UX-05, AC-UX-07, AC-H-06, AC-UX-12
- **Риски:** R-02
- **Нужен пользователь:** Q-04 — запуск харнесса: открывает окна WPF. Без ответа: харнесс написан и собран; запуск и снимки — BLOCKED

Готово, когда:
- ключ читается через Environment.GetCommandLineArgs(); App.xaml.cs не меняется
- фиксированное время; подмена DefaultDirectory — данные пользователя не трогаются
- PNG прикладываются к отчёту; «визуально верно» агент не объявляет
- запуск — только с разрешения пользователя, иначе BLOCKED
- сцены при 1920×1080, 2560×1440, 3840×2160 в режимах Compact, Comfortable, Large и с масштабом 150 % (12 §8, UX-17)
- доработка (DL-055, ветка rc/QA-05-f1): слияние QA-05 остановлено гонкой WPF при одновременной загрузке BAML на параллельных STA-потоках (XamlParseException «RowDefinitions» в RecordingStatusTests, KeyNotFoundException в кеше типов WPF); Sta.Run сериализует тела тестов общей блокировкой без вложенного захвата (вложенный Sta.Run не ждёт сам себя), утверждения и таймауты не меняются; причина и проверка — в отчёте

<a id="qa-07m"></a>

#### QA-07M. Мутации MVP

`QA` · размер M · зависит от: TEL-03, TEL-04, HIST-02, HIST-03, MATH-02, PIT-03, INT-02, QA-04 · параллельно с: UI-05, INT-03, QA-05, PERF-01, INT-08, UI-09

Набор phase3.json для кода MVP; каждая мутация убита.

- **Входы:** [12 §6](12-TEST-PLAN.md)
- **Создаёт:** `tools/mutation/phase3.json`, `tools/mutation/phase3-mvp-result.json`, `tests/ApexHUD.Tests/RaceControl/Mutations/**`
- **Меняет:** —
- **Выходы:** phase3.json (часть MVP)
- **Тесты:** tools/mutation/Invoke-Mutations.ps1 с phase3.json
- **Критерии приёмки:** —
- **Риски:** —

Готово, когда:
- ≥ 20 мутаций из 12 §6, которые относятся к коду MVP
- каждая убита или есть обоснование эквивалентности
- тест против выжившей мутации — в tests/.../RaceControl/Mutations/

<a id="perf-01"></a>

#### PERF-01. Бюджеты MVP (класс A)

`PERF` · размер M · зависит от: QA-04 · параллельно с: UI-05, INT-03, QA-05, QA-07M, INT-08, UI-09

Замеры B-01…B-04, B-07, B-16 и сводка в TestResults/racecontrol-perf.json.

- **Входы:** [11 §2](11-PERFORMANCE-ARCHITECTURE.md), [11 §5](11-PERFORMANCE-ARCHITECTURE.md), [12 §7](12-TEST-PLAN.md)
- **Создаёт:** `tests/ApexHUD.Tests/RaceControl/Performance/RaceControlPerfTests.cs`, `tests/ApexHUD.Tests/RaceControl/Performance/PerfReport.cs`, `tools/racecontrol/Summarize-Perf.ps1`
- **Меняет:** —
- **Выходы:** TestResults/racecontrol-perf.json
- **Тесты:** T-PERF-01, T-PERF-02, T-PERF-03 (B-04), T-PERF-05 (B-07)
- **Критерии приёмки:** AC-M-15
- **Риски:** R-14

Готово, когда:
- класс A указан у каждого числа
- тест падает только при нарушении ≥ 50 %; точное сравнение — в отчёте
- числа — замеры, а не оценки
- итоги (DL-060, rc/PERF-01-r2): B-01, B-02, B-04, B-16 в бюджете; B-03 нарушен (p99 5,2–5,5 мкс против 200 нс: AutoResetEvent.Set внутри TryWrite при пробуждении читателя), шлюз T_PERF_02_B03 — Skip с честным статусом FAILED до решения пользователя; B-07 нестабилен (17–29 мс против 20 мс, рост с длиной истории) — решение пользователя
- доработка (DL-061, rc/PERF-01-f1): шлюз B-03 без Skip — запись в кольцо (микробенчмарк, кольцо не пустое) p99 ≤ 200 нс; раздел отчёта по исходному определению B-03 (TryWrite с пробуждением на SC-14) остаётся с честным статусом FAILED и замерами; B-01 показывает добавку на кадрах с событиями (среднее, p99, максимум) — только отчёт

<a id="int-08"></a>

#### INT-08. Хост: явная запись и восстановление (MVP)

`INT` · размер M · зависит от: INT-01, HIST-06 · параллельно с: UI-05, INT-03, QA-05, QA-07M, PERF-01, UI-09

Пользователь явно включает запись; история живой гонки переживает перезапуск ApexHUD (поправка A).

- **Входы:** [04 §10](04-PRODUCT-REQUIREMENTS.md), [05 §10](05-SYSTEM-ARCHITECTURE.md), [06 §14](06-DATA-MODEL-AND-STORAGE.md)
- **Создаёт:** `tests/ApexHUD.Tests/RaceControl/Integration/HostRecordingMvpTests.cs`
- **Меняет:** `Core/RaceControl/RaceControlHost.cs`, `Core/Settings/RaceControlSettings.cs`, `App.xaml.cs`
- **Чужие файлы:** `Core/RaceControl/Strategy/StrategyEngine.cs` (владелец MATH-02: только замер времени прохода для p50/p99 (INT-03, 11 B-07), без изменения логики стратегии (DL-054)); `Core/Diagnostics/DiagnosticReport.cs` (владелец INT-03: INT-03 закрывается в ветке rc/INT-08-f2: заполнение p50/p99 из замеров хоста (DL-054)); `tests/ApexHUD.Tests/RaceControl/Integration/DiagnosticSectionTests.cs` (владелец INT-03: тесты раздела для замеров и подключения (DL-054))
- **Выходы:** —
- **Тесты:** HostRecordingMvpTests
- **Критерии приёмки:** AC-M-20, AC-M-13, AC-M-23
- **Риски:** R-05, R-06

Готово, когда:
- HistoryRecording = Off по умолчанию; включение — только действием пользователя (UI-09)
- при LiveRaces пишется история, которую ведёт окно; запись при закрытом окне без открытия — INT-04 (H)
- при старте ApexHUD найденная Active-линия восстанавливается в фоне после старта телеметрии, без IO на UI-потоке
- закрытие ApexHUD: Dispose хоста ≤ 5 с, журнал сброшен или линия Incomplete
- исключения записи и восстановления изолированы; оверлеи работают
- возвращение после долгого отсутствия (06 §14.4, DL-022): при включённой записи и восстановленной Active-линии сбор и запись продолжаются при появлении той же гонки, даже если окно не открывали или закрыли (подмножество INT-04 перенесено в MVP); другая гонка → новая линия, восстановленная закрыта без изменений
- переключение между гонками (DL-027, 06 §14.5): закрытие по другой гонке не удаляет историю; при возврате к сохранённой гонке с достоверным совпадением идентичности (HIST-06) сбор и запись продолжают её линию, а не создают новую; окно и оверлеи переходят на текущую линию без перезапуска ApexHUD
- расход памяти буфера незаписанных событий при выключенной записи (до MaxUnwrittenEvents на линию, 06 §8.2, DL-043) измерен против B-12 с классом замера; закрытые линии не держат буфер дольше нужного или это обосновано замером
- доработка (DL-053, ветка rc/INT-08-f1): после слияния rc/INT-08 и rc/UI-09 в ветку — RaceControlWindowFactory ставит RecordingStatusView.Install(window, host.Commands, settings) в окно (вывод UI-09 «RecordingStatusView в строке состояния окна» в реальном приложении); переключатель записи в окне одним путём доходит до RaceControlHost.HistoryRecording и сохраняется существующим путём сохранения настроек App; из UI файлы не пишутся; повторный SetHistoryRecording не меняет состояние; по умолчанию Off
- доработка 2 (DL-054, ветка rc/INT-08-f2): после слияния rc/INT-03-r2 в ветку — App.xaml.cs подключает Hub (HubWindow.RaceControlHost, HubWindow.OpenRaceControl с причиной HubButton, UI-05) и диагностику (RaceControlSampler после хоста, DiagnosticContext.RaceControl в BuildDiagnosticContext); RaceControlHost публикует p50/p99 времени кадра компоновщика, StrategyEngine — p50/p99 прохода (Stopwatch.GetTimestamp, окно последних значений, без IO и без аллокаций на проход, не в потоке телеметрии); RaceControlDiagnostics заполняет эти поля вместо «не измеряется»; закрывает done INT-03

<a id="ui-09"></a>

#### UI-09. Запись истории и сохранность отметок в окне

`UI` · размер S · зависит от: UI-04, INT-01, HIST-06 · параллельно с: UI-05, INT-03, QA-05, QA-07M, PERF-01, INT-08

Пользователь видит, пишется ли история на диск, и не путает несохранённую отметку с сохранённой (поправка A).

- **Входы:** [04 §10](04-PRODUCT-REQUIREMENTS.md), [06 §14](06-DATA-MODEL-AND-STORAGE.md), [09](09-DESIGN-SYSTEM.md), [10 §10](10-UI-UX-SPECIFICATION.md)
- **Создаёт:** `Windows/RaceControl/Views/Recording/RecordingStatusView.xaml`, `Windows/RaceControl/Views/Recording/RecordingStatusView.xaml.cs`, `Windows/RaceControl/Views/Recording/RecordingStatusViewModel.cs`, `tests/ApexHUD.Tests/RaceControl/UI/RecordingStatusTests.cs`
- **Меняет:** `Windows/RaceControl/Shell/ShellViewModel.cs`
- **Выходы:** RecordingStatusView в строке состояния окна
- **Тесты:** RecordingStatusTests
- **Критерии приёмки:** AC-M-20
- **Риски:** —

Готово, когда:
- переключатель записи с текстом, что и куда пишется; по умолчанию выключено
- статус: выкл / пишется / только память (причина) / восстановлено с разрывом
- отметки Pending и Failed видны знаком и подписью, не только цветом (AC-UX-06)
- без нового диалога при первом открытии — это UI-08 (H)
- после возврата к сохранённой гонке (DL-027, 06 §14.5) статус показывает «продолжена сохранённая гонка» с длительностью разрыва; закрытие гонки в окне подписано «история сохраняется»

### Волна M6 — Гейт MVP и стоимость UI

<a id="comp-02m"></a>

#### COMP-02M. Гейт MVP и C-06

`COMP` · размер S · зависит от: UI-05, INT-03, QA-05, QA-07M, PERF-01, INT-08, UI-09 · параллельно с: PERF-03, QA-11

Гейт на объединённом MVP и ревью кода по 02 §6 и §7.2.

- **Входы:** [02 §6](02-IRACING-COMPLIANCE.md), [02 §7](02-IRACING-COMPLIANCE.md)
- **Создаёт:** `tests/ApexHUD.Tests/Compliance/RaceControlWindowGateTests.cs`
- **Меняет:** `docs/race-control/02-IRACING-COMPLIANCE.md`, `tests/ApexHUD.Tests/Compliance/ForbiddenApis.cs`, `tests/ApexHUD.Tests/Compliance/ComplianceGateTests.cs`, `tests/ApexHUD.Tests/Compliance/ComplianceTextTests.cs`
- **Выходы:** C-06: статическая проверка и STA-проверка стилей окна
- **Тесты:** T-COMP-06, T-COMP-01…10
- **Критерии приёмки:** AC-M-18, AC-M-19
- **Риски:** R-12

Готово, когда:
- C-04 ловит и конструктор new EventWaitHandle(..., "…IRSDK…"); C-10 разбирает и секцию [Code] установщика (RegWrite*); метод IL-скана C-07 и C-09 и более строгие проверки COMP-01 описаны в 02 §7.1 (замечания проверки COMP-01)
- детектор заявлений ComplianceText ловит и формы «ApexHUD безопасен», «your account is safe», «approved for use in iRacing» (замечание проверки COMP-03)
- C-01…C-10 зелёные
- нет команд в iRacing, сети, новых P/Invoke, новых мест записи файлов
- 02 меняется, только если найдено расхождение
- журнал MVP пишет только в каталог 06 §2 (поправка A, согласовано пользователем 2026-12-06); место записи внесено в 02 §4
- итоги (DL-062, rc/COMP-02M): C-01…C-10 зелёные (163 теста Compliance); C-06 — исходники, IL-скан и STA-проверка окна PASSED, живая проверка фокуса — NOT RUN (пользователь), C-06 не VERIFIED; ревью ca125a4..8af17d5: команд в iRacing, сети, новых P/Invoke, запуска процессов в продукте нет, места записи — только из 02 §4.5

<a id="perf-03"></a>

#### PERF-03. Стоимость UI: B-09, B-10

`PERF` · размер S · зависит от: QA-05 · параллельно с: COMP-02M, QA-11

Замерить влияние открытого окна на оверлеи и решить, нужен ли PERF-04.

- **Входы:** [11 §2](11-PERFORMANCE-ARCHITECTURE.md), [11 §3](11-PERFORMANCE-ARCHITECTURE.md), [12 §7](12-TEST-PLAN.md)
- **Создаёт:** `docs/race-control/results/ui-cost-mvp.md`
- **Меняет:** —
- **Выходы:** решение по PERF-04: нужен, не нужен или BLOCKED
- **Тесты:** T-PERF-10 (B-09, B-10)
- **Критерии приёмки:** AC-M-16
- **Риски:** R-02, R-14
- **Нужен пользователь:** Q-04 — запуск харнесса. Без ответа: BLOCKED; PERF-04 не выполняется

Готово, когда:
- замер класса A на машине агента; класс B — у пользователя
- решение по PERF-04 записано с числами
- итоги (DL-063): харнесс запущен оркестратором (DL-033), результат — results/ui-cost-mvp.md: B-09 +383/+464 мкс — PASSED (класс A); B-10 нестабилен (ApplyFrame p99 5,6 и 3,1 мс); B-11 42 точки; PERF-04 не нужен по классу A

<a id="qa-11"></a>

#### QA-11. Сценарии хранения и потерь MVP

`QA` · размер M · зависит от: INT-08, UI-09, QA-04 · параллельно с: COMP-02M, PERF-03

Сквозные проверки поправок A, C, D через симулятор и стенд QA-04.

- **Входы:** [12 §4](12-TEST-PLAN.md), [06 §14](06-DATA-MODEL-AND-STORAGE.md), [05 §7.5](05-SYSTEM-ARCHITECTURE.md)
- **Создаёт:** `tests/ApexHUD.Tests/RaceControl/Scenarios/PersistenceScenarioTests.cs`, `tests/ApexHUD.Tests/RaceControl/Scenarios/LossBoundaryScenarioTests.cs`, `tests/ApexHUD.Tests/RaceControl/Scenarios/UnknownDataNetPositionTests.cs`
- **Меняет:** —
- **Выходы:** —
- **Тесты:** SC-24, SC-23 (сквозь конвейер), SC-25, SC-26, SC-27
- **Критерии приёмки:** AC-M-20, AC-M-21, AC-M-23
- **Риски:** R-05

Готово, когда:
- ожидания — литералы и инварианты 12 §4, не результат проверяемого кода
- время восстановления 24 ч синтетики измерено (класс A) и сравнено с B-14
- все файлы — во временном каталоге теста
- SC-25 (06 §14.4): возвращение через 7 ч — ожидания литералами и инвариантами 12 §4
- SC-26 и SC-27 (DL-027): переключение A → B → A и разрыв при машине в боксе — ожидания литералами и инвариантами 12 §4
- тесты, рекомендованные проверкой HIST-06 (DL-043): линия закрывается другой гонкой после ошибки записи, когда Incomplete ещё не на диске (отказ манифеста в момент сбоя, переполнение буфера) — манифест Incomplete, не Closed; линия с записанным TelemetryGapDetected, закрытая другой гонкой, — Closed (DL-030); A (поколение 1) → B (поколение 2, Live) → A (поколение 3) продолжает линию A с разрывом SourceChanged
- доработка (DL-056, ветка rc/QA-11-f1): после слияния HIST-06-f4 и HIST-01-f4 сняты Skip находок F1, F2, F3 (SC24_restart_gap_starts_at_the_last_SessionTime_in_the_journal, SC25_laps_of_the_7_hour_gap_are_counted_as_Backfilled, SC26_laps_of_the_gap_are_counted_as_Backfilled, A_gen1_then_B_gen2_Live_then_A_gen3_continues_A_with_SourceChanged_first) без изменения тестов; стенд FeedSource вставляет живые ResultsPositions (RaceSimulator пишет пустую строку «ResultsPositions:», из-за которой условие вставки всегда ложно; DL-057) — это правка стенда, не ожиданий; по решению пользователя DL-058 проверка оставшихся остановок соперников SC-25 — Hi ≥ Lo и Lo ≥ 1 (вместо Hi > Lo); при Lo = Hi тест проверяет, что существующие признаки неполноты и оценки сохранены (без новых контрактов); проверки восстановления истории, разрыва и отсутствия выдуманных событий не ослабляются; ветка включает rc/HIST-01-f4 (F2), слияние которого остановил прежний Hi > Lo
- доработка 2 (DL-059, ветка rc/QA-11-f2): проверки SC-25 не проходят впустую — тест утверждает, что при живых результатах сценария стратегия знает оставшиеся остановки всех соперников (без F2 их 0 из 5, и проверки DL-058 не выполнялись бы), и что участники, увиденные со старта, после LateJoin продолжения не получают PartialStart на уровне участника (05 §7.3, исключение HIST-01-f4); тест падает на GapReducer без F2; прочие проверки не меняются
- доработка 3 (DL-065, DL-066, rc/QA-11-f3): AC-M-23 — парный сценарий UnknownDataNetPositionTests (полные факты и 7 ч отсутствия), метаморфические отношения 07 П5, П7, 06 §14.4, DL-058 и отрицательный контроль; в SC-25 — утверждения диапазона и силы оценки

### Волна M7 — Отчёт MVP

<a id="qa-08m"></a>

#### QA-08M. Отчёт MVP

`QA` · размер S · зависит от: COMP-02M, PERF-03, QA-07M, PERF-01, QA-04, QA-02, QA-11, PERF-06 · параллельно с: UI-10M

REPORT_PHASE3.md: статус каждого AC-M и AC-UX с доказательствами.

- **Входы:** [12 §10](12-TEST-PLAN.md), [15 §2](15-ACCEPTANCE-CRITERIA.md), [15 §5](15-ACCEPTANCE-CRITERIA.md)
- **Создаёт:** `REPORT_PHASE3.md`
- **Меняет:** —
- **Выходы:** раздел MVP в REPORT_PHASE3.md
- **Тесты:** —
- **Критерии приёмки:** —
- **Риски:** —

Готово, когда:
- PASSED, FAILED, SKIPPED, BLOCKED, NOT RUN по категориям
- у SKIPPED и BLOCKED — причина и что нужно для запуска
- замеры против B-xx с классом
- список PNG со статусом «ждёт пользователя»
- итоги (DL-064): текст составлен в rc/QA-08M и rc/QA-08M-r2, файл REPORT_PHASE3.md записан оркестратором (подагенту запись отчёта недоступна); AC-M: 17 PASSED, 2 FAILED (AC-M-14 — тест фазы 2 под нагрузкой в цитируемом прогоне, AC-M-15 — B-07), 4 NOT RUN; AC-UX: 5 PASSED, 7 NOT RUN

<a id="ui-10m"></a>

#### UI-10M. Локальные UX-исправления User Preview

`UI` · размер M · зависит от: UI-04, UI-09, QA-05 · параллельно с: QA-08M

Исправить находки визуальной проверки User Preview без переделки дизайна (DL-065).

- **Входы:** [09](09-DESIGN-SYSTEM.md), [10](10-UI-UX-SPECIFICATION.md), [10 §12](10-UI-UX-SPECIFICATION.md), DL-044, DL-065, REPORT_PHASE3.md §10
- **Создаёт:** —
- **Меняет:** `Windows/RaceControl/**`, `tests/ApexHUD.Tests/RaceControl/UI/**`
- **Чужие файлы:** `Core/Diagnostics/RaceControlCapture.cs` (владелец QA: признак UX-01 не применяется к сценам намеренно развёрнутого графика (решение пользователя, DL-065); признаки обрезки чисел и табличных цифр не ослабляются); `docs/race-control/09-DESIGN-SYSTEM.md` (владелец ORCH: полосы прокрутки тёмной темы, если меняется спецификация); `docs/race-control/10-UI-UX-SPECIFICATION.md` (владелец ORCH: состояние «недостаточно данных» вместо «не экономить», вкладка «Карта», если меняется спецификация)
- **Выходы:** исправленные виды окна Race Control
- **Тесты:** STA-тесты UI на каждый пункт done
- **Критерии приёмки:** AC-M-05, AC-UX-01, AC-UX-07
- **Риски:** —

Готово, когда:
- числовые значения не обрезаются (например «+254.4» в панели стратегии)
- поля трассы и лидера в S-01 не нулевой ширины
- динамические числовые показатели — табличными цифрами (09 §4.2)
- важные подписи не обрезаются; многоточие — только у второстепенного текста
- при недостатке данных нет положительного заключения «не экономить» — нейтральное состояние без вывода (DL-044 не меняется)
- в обычном режиме вкладки «Карта» ключевые стратегические показатели (Q1–Q8 MVP) видны
- в намеренно развёрнутом графике скрытие других панелей допустимо (DL-065)
- полосы прокрутки окна Race Control в тёмной теме, без изменения оверлеев и Hub фазы 2
- без переделки дизайна, без новых пакетов, P/Invoke и изменения математики
- итоги (DL-066): STA-тесты на каждый пункт, признак UX-01 харнесса не применяется к развёрнутому графику; плитка топлива при оставшихся остановках показывает нейтральное «—», пока снимок стратегии не несёт K_next (UI-04-f1)

### Волна M8 — Приёмка MVP

<a id="acc-m"></a>

#### ACC-M. Приёмка MVP

`ORCH` · размер S · зависит от: QA-08M, UI-10M · параллельно с: —

Пользователь принимает MVP по 15 §2 и §5; BLOCKED согласованы.

- **Входы:** [15 §2](15-ACCEPTANCE-CRITERIA.md), [15 §5](15-ACCEPTANCE-CRITERIA.md), REPORT_PHASE3.md
- **Создаёт:** —
- **Меняет:** —
- **Выходы:** решение пользователя: принято или список доработок
- **Тесты:** —
- **Критерии приёмки:** —
- **Риски:** R-10
- **Нужен пользователь:** ACC-M — приёмка стадии. Без ответа: Advanced не начинается

Готово, когда:
- каждый AC-M и AC-UX — PASSED или BLOCKED с согласованной причиной

## Advanced

Объём — [04 §9 (Advanced)](04-PRODUCT-REQUIREMENTS.md). Приёмка — [15 §3](15-ACCEPTANCE-CRITERIA.md), задача ACC-A.

Критический путь стадии (12 ед.): CORE-02 → MATH-03 → MATH-04 → PERF-05 → QA-08A → ACC-A.

```mermaid
flowchart LR
  subgraph A0["A0"]
    CORE_02["CORE-02 · M"]
  end
  subgraph A1["A1"]
    MATH_03["MATH-03 · L"]
    STOR_04["STOR-04 · M"]
    VIZ_02["VIZ-02 · L"]
    INT_07["INT-07 · M"]
  end
  subgraph A2["A2"]
    MATH_04["MATH-04 · L"]
    MATH_05["MATH-05 · M"]
    UI_06["UI-06 · L"]
    UI_07["UI-07 · M"]
    QA_09["QA-09 · M"]
  end
  subgraph A3["A3"]
    PERF_05["PERF-05 · M"]
    QA_07A["QA-07A · M"]
    COMP_02A["COMP-02A · S"]
  end
  subgraph A4["A4"]
    QA_08A["QA-08A · S"]
  end
  subgraph A5["A5"]
    ACC_A["ACC-A · S"]
  end
  CORE_02 --> MATH_03
  CORE_02 --> STOR_04
  CORE_02 --> VIZ_02
  CORE_02 --> INT_07
  MATH_03 --> MATH_04
  MATH_03 --> MATH_05
  INT_07 --> UI_06
  STOR_04 --> UI_07
  VIZ_02 --> UI_07
  MATH_03 --> QA_09
  INT_07 --> QA_09
  MATH_04 --> PERF_05
  INT_07 --> PERF_05
  VIZ_02 --> PERF_05
  MATH_04 --> QA_07A
  MATH_05 --> QA_07A
  STOR_04 --> QA_07A
  QA_09 --> QA_07A
  MATH_04 --> COMP_02A
  MATH_05 --> COMP_02A
  UI_06 --> COMP_02A
  UI_07 --> COMP_02A
  QA_09 --> COMP_02A
  PERF_05 --> QA_08A
  QA_07A --> QA_08A
  COMP_02A --> QA_08A
  QA_08A --> ACC_A
  classDef crit stroke-width:3px
  class CORE_02,MATH_03,MATH_04,PERF_05,QA_08A,ACC_A crit
```

Жирная рамка — критический путь. Зависимости от прошлой стадии не показаны: каждая стадия начинается после приёмки предыдущей.

### Волна A0 — Контракты Advanced

<a id="core-02"></a>

#### CORE-02. Контракты Advanced

`CORE` · размер M · зависит от: ACC-M · параллельно с: —

Типы прогноза финиша, What-If, выезда, Undercut/Overcut, объяснений и серий графиков.

- **Входы:** [07 §8](07-STRATEGY-MATHEMATICS.md), [07 §9](07-STRATEGY-MATHEMATICS.md), [07 §10](07-STRATEGY-MATHEMATICS.md), [07 §11](07-STRATEGY-MATHEMATICS.md), [04 §7.3](04-PRODUCT-REQUIREMENTS.md)
- **Создаёт:** `Core/RaceControl/Contracts/AdvancedStrategy.cs`, `tests/ApexHUD.Tests/RaceControl/Contracts/AdvancedContractTests.cs`
- **Меняет:** `Core/RaceControl/Contracts/StrategySnapshot.cs`, `Core/RaceControl/Contracts/RaceControlFrame.cs`, `Core/RaceControl/Contracts/Commands.cs`
- **Выходы:** Contracts v2
- **Тесты:** AdvancedContractTests
- **Критерии приёмки:** AC-A-02
- **Риски:** R-09

Готово, когда:
- инвариант TimelineInfo: Status = Incomplete ⇔ IncompleteReason задан, с тестом (замечание проверки CORE-01)
- прогноз — центр и огибающая, без поля вероятности
- WhatIfAssumptions, RejoinPrediction, UndercutTable (m = 1…3), ExplanationContribution
- серии графиков в кадре
- код MVP компилируется без правок

### Волна A1 — Прогноз финиша, экспорт, графики, компоновка

<a id="math-03"></a>

#### MATH-03. Прогноз финиша

`MATH` · размер L · зависит от: CORE-02, MATH-07 · параллельно с: STOR-04, VIZ-02, INT-07

Дискретно-событийная модель пересечений линии с правилами окончания и огибающей сценариев.

- **Входы:** [07 §8](07-STRATEGY-MATHEMATICS.md), [07 §9](07-STRATEGY-MATHEMATICS.md), [11 §2 (B-08)](11-PERFORMANCE-ARCHITECTURE.md), [07 §13](07-STRATEGY-MATHEMATICS.md)
- **Создаёт:** `Core/RaceControl/Strategy/FinishModel.cs`, `tests/ApexHUD.Tests/RaceControl/Strategy/FinishModelTests.cs`
- **Меняет:** `Core/RaceControl/Strategy/StrategyEngine.cs`
- **Выходы:** FinishPrediction в StrategySnapshot
- **Тесты:** E11, E12, E13 литералами (07 §13, П3, П4, П11), T-MATH-15…18, E5 литералами, сверка с RaceEndModel без остановок (оракул г)
- **Критерии приёмки:** AC-A-01, AC-A-02
- **Риски:** —

Готово, когда:
- E5: A, C, B; G — 34 круга; с «+1 круг» — 37 кругов у A
- клетчатый флаг — по абсолютному лидеру
- модель сужена до класса и абсолютного лидера
- огибающая — не чаще раза в 10 с на значимых событиях
- нигде нет процентов вероятности
- поправка B (07 §13, случаи 3, 4, 5, 12): абсолютный лидер по прогрессу; смена лидера в последнем круге; правило ничьей; оракулы E10 и далее литералами
- П3 (DL-023): если заданы и круги, и время, «раньше наступившее» — допущение модели, не правило iRacing; пока не подтверждено, диапазон дистанции — огибающая финиша по каждому ограничению

<a id="stor-04"></a>

#### STOR-04. Экспорт CSV и JSON с обезличиванием

`STOR` · размер M · зависит от: CORE-02 · параллельно с: MATH-03, VIZ-02, INT-07

Экспорт гонки из памяти с обезличиванием по умолчанию.

- **Входы:** [06 §9.1](06-DATA-MODEL-AND-STORAGE.md), [06 §9.2](06-DATA-MODEL-AND-STORAGE.md), [02 §5](02-IRACING-COMPLIANCE.md), [02 §7.2](02-IRACING-COMPLIANCE.md)
- **Создаёт:** `Core/RaceControl/Storage/RaceExport.cs`, `Core/RaceControl/Storage/RaceExportAnonymizer.cs`, `tests/ApexHUD.Tests/RaceControl/Storage/ExportTests.cs`
- **Меняет:** —
- **Выходы:** RaceExport.WriteCsv, RaceExport.WriteJson
- **Тесты:** T-STOR-09, T-STOR-10
- **Критерии приёмки:** AC-A-10
- **Риски:** R-11
- **Нужен пользователь:** Q-07 — экспорт данных других участников (02 §7.2). Без ответа: только обезличенный экспорт

Готово, когда:
- файлы 06 §9.1; единицы в заголовках; запятая — разделитель, точка — десятичная; UTC ISO 8601
- обезличивание через RecordingAnonymizer.Pseudonyms, без копии логики
- номера, классы, трассы и времена сохраняются
- запись только в выбранную пользователем папку или exports\ (06 §2)

<a id="viz-02"></a>

#### VIZ-02. Pace Analysis, графики отрывов, маркер выезда

`VIZ` · размер L · зависит от: CORE-02 · параллельно с: MATH-03, STOR-04, INT-07

Раздел S-08 полностью и маркер прогноза выезда на карте S-09.

- **Входы:** [04 §4 (S-08, S-09)](04-PRODUCT-REQUIREMENTS.md), [07 §6.3](07-STRATEGY-MATHEMATICS.md), [09](09-DESIGN-SYSTEM.md), [10](10-UI-UX-SPECIFICATION.md), [11 §2 (B-11)](11-PERFORMANCE-ARCHITECTURE.md)
- **Создаёт:** `Windows/RaceControl/Controls/Charts/LineChart.cs`, `Windows/RaceControl/Views/Pace/PaceAnalysisView.xaml`, `Windows/RaceControl/Views/Pace/PaceAnalysisView.xaml.cs`, `Windows/RaceControl/Views/Pace/PaceAnalysisViewModel.cs`, `Windows/RaceControl/Views/Pace/GapChartView.xaml`, `Windows/RaceControl/Views/Pace/GapChartView.xaml.cs`, `Windows/RaceControl/Views/Pace/GapChartViewModel.cs`, `tests/ApexHUD.Tests/RaceControl/Charts/PaceAnalysisTests.cs`
- **Меняет:** `Windows/RaceControl/Views/TrackMap/RaceTrackMapView.cs`, `Windows/RaceControl/Views/TrackMap/RaceTrackMapViewModel.cs`
- **Выходы:** PaceAnalysisView, GapChartView
- **Тесты:** PaceAnalysisTests: общая ось, синхронный выбор
- **Критерии приёмки:** AC-A-06
- **Риски:** R-02

Готово, когда:
- время круга, скользящие средние, тренд с подписью «тренд темпа» и причинами (L-14), сравнение двух машин
- графики отрывов на общей оси времени
- выбор команды синхронизирован
- ≤ 2 000 точек на серию

<a id="int-07"></a>

#### INT-07. Компоновка Advanced

`INT` · размер M · зависит от: CORE-02 · параллельно с: MATH-03, STOR-04, VIZ-02

Кадр несёт результаты Advanced и прореженные серии.

- **Входы:** [05 §8](05-SYSTEM-ARCHITECTURE.md), [11 §2 (B-11)](11-PERFORMANCE-ARCHITECTURE.md)
- **Создаёт:** `Core/RaceControl/Composition/SeriesDecimator.cs`, `tests/ApexHUD.Tests/RaceControl/Composition/AdvancedComposerTests.cs`, `tests/ApexHUD.Tests/RaceControl/Composition/SeriesDecimatorTests.cs`
- **Меняет:** `Core/RaceControl/Composition/RaceControlComposer.cs`
- **Выходы:** кадр с прогнозом финиша, What-If, выездом, Undercut/Overcut и сериями
- **Тесты:** SeriesDecimatorTests: ≤ 2 000 точек, экстремумы сохраняются
- **Критерии приёмки:** AC-A-06
- **Риски:** —

Готово, когда:
- прореживание сохраняет минимумы и максимумы; выбранный алгоритм указан в отчёте
- компоновщик не считает стратегию сам

### Волна A2 — What-If, выезд, объяснения, экраны

<a id="math-04"></a>

#### MATH-04. What-If, выезд из боксов, Undercut/Overcut

`MATH` · размер L · зависит от: MATH-03 · параллельно с: MATH-05, UI-06, UI-07, QA-09

Сценарии пользователя поверх базового плана и таблица чувствительности.

- **Входы:** [07 §11](07-STRATEGY-MATHEMATICS.md)
- **Создаёт:** `Core/RaceControl/Strategy/WhatIf.cs`, `Core/RaceControl/Strategy/RejoinModel.cs`, `Core/RaceControl/Strategy/UndercutModel.cs`, `tests/ApexHUD.Tests/RaceControl/Strategy/WhatIfTests.cs`, `tests/ApexHUD.Tests/RaceControl/Strategy/RejoinModelTests.cs`, `tests/ApexHUD.Tests/RaceControl/Strategy/UndercutModelTests.cs`
- **Меняет:** `Core/RaceControl/Strategy/StrategyEngine.cs`
- **Выходы:** WhatIfResult, RejoinPrediction, UndercutTable в StrategySnapshot
- **Тесты:** T-MATH-19, T-MATH-20, E6 литералами
- **Критерии приёмки:** AC-A-03, AC-A-04, AC-A-05
- **Риски:** —

Готово, когда:
- E6: X впереди на 35.1 с, Y позади на 18.3 с
- What-If меняет только свой план и показывает разницу с базовым
- Undercut/Overcut: m = 1…3, допущения показаны, «рекомендации» нет

<a id="math-05"></a>

#### MATH-05. Объяснения изменений и тренд темпа

`MATH` · размер M · зависит от: MATH-03 · параллельно с: MATH-04, UI-06, UI-07, QA-09

Три крупнейших вклада в изменение прогноза и тренд темпа без выводов об износе.

- **Входы:** [07 §6.3](07-STRATEGY-MATHEMATICS.md), [07 §10](07-STRATEGY-MATHEMATICS.md)
- **Создаёт:** `Core/RaceControl/Strategy/PaceTrend.cs`, `tests/ApexHUD.Tests/RaceControl/Strategy/ExplanationsTests.cs`, `tests/ApexHUD.Tests/RaceControl/Strategy/PaceTrendTests.cs`
- **Меняет:** `Core/RaceControl/Strategy/Explanations.cs`, `Core/RaceControl/Strategy/PaceModel.cs`
- **Выходы:** ExplanationContribution × 3, тренд в PaceModel
- **Тесты:** ExplanationsTests, PaceTrendTests
- **Критерии приёмки:** AC-A-07
- **Риски:** —

Готово, когда:
- три крупнейших вклада по 07 §10
- тренд подписан и не выдаётся за износ шин (L-14)
- StrategyEngine.cs не меняется

<a id="ui-06"></a>

#### UI-06. Экраны стратегии Advanced

`UI` · размер L · зависит от: INT-07 · параллельно с: MATH-04, MATH-05, UI-07, QA-09

Прогноз финиша, What-If, Undercut/Overcut и выезд из боксов в разделе S-03.

- **Входы:** [04 §7.3](04-PRODUCT-REQUIREMENTS.md), [09](09-DESIGN-SYSTEM.md), [10](10-UI-UX-SPECIFICATION.md)
- **Создаёт:** `Windows/RaceControl/Views/Strategy/Advanced/**`, `tests/ApexHUD.Tests/RaceControl/UI/AdvancedStrategyViewTests.cs`
- **Меняет:** `Windows/RaceControl/Views/Strategy/StrategyViewModel.cs`
- **Выходы:** —
- **Тесты:** AdvancedStrategyViewTests
- **Критерии приёмки:** AC-A-02, AC-A-03, AC-A-05
- **Риски:** —

Готово, когда:
- диапазоны — огибающие без процентов
- What-If показывает базовый план и разницу
- Undercut/Overcut — таблица m = 1…3 с допущениями

<a id="ui-07"></a>

#### UI-07. Drivers, Post-Race и пространства Advanced

`UI` · размер M · зависит от: STOR-04, VIZ-02 · параллельно с: MATH-04, MATH-05, UI-06, QA-09

Разделы S-07 и S-11, экспорт из Post-Race, регистрация разделов Advanced.

- **Входы:** [04 §4 (S-07, S-11)](04-PRODUCT-REQUIREMENTS.md), [04 §8](04-PRODUCT-REQUIREMENTS.md), [06 §9](06-DATA-MODEL-AND-STORAGE.md), [10](10-UI-UX-SPECIFICATION.md)
- **Создаёт:** `Windows/RaceControl/Views/Drivers/**`, `Windows/RaceControl/Views/PostRace/**`, `tests/ApexHUD.Tests/RaceControl/UI/PostRaceTests.cs`
- **Меняет:** `Windows/RaceControl/Shell/Workspaces.cs`
- **Выходы:** —
- **Тесты:** PostRaceTests
- **Критерии приёмки:** AC-A-10
- **Риски:** R-11

Готово, когда:
- S-07: время за рулём, стинты, темп по пилоту
- S-11: итоги, сравнение команд, экспорт через STOR-04 с предупреждением об именах
- S-08 и S-11 доступны из пространств 04 §8

<a id="qa-09"></a>

#### QA-09. Сценарии Advanced

`QA` · размер M · зависит от: MATH-03, INT-07 · параллельно с: MATH-04, MATH-05, UI-06, UI-07

SC-02 сквозь конвейер и сверка с RaceEndModel.

- **Входы:** [12 §4](12-TEST-PLAN.md), [07 §12](07-STRATEGY-MATHEMATICS.md)
- **Создаёт:** `tests/ApexHUD.Tests/RaceControl/Scenarios/AdvancedScenarioTests.cs`
- **Меняет:** —
- **Выходы:** —
- **Тесты:** SC-02
- **Критерии приёмки:** AC-A-01
- **Риски:** —

Готово, когда:
- A, C, B; G — 34; «+1 круг» — 37
- лидер без остановок совпадает с RaceEndModel
- огибающая содержит центральный прогноз

### Волна A3 — Бюджеты, мутации, гейт

<a id="perf-05"></a>

#### PERF-05. Бюджеты Advanced

`PERF` · размер M · зависит от: MATH-04, INT-07, VIZ-02 · параллельно с: QA-07A, COMP-02A

Замеры B-08 и B-11.

- **Входы:** [11 §2](11-PERFORMANCE-ARCHITECTURE.md), [12 §7](12-TEST-PLAN.md)
- **Создаёт:** `tests/ApexHUD.Tests/RaceControl/Performance/AdvancedPerfTests.cs`
- **Меняет:** —
- **Выходы:** —
- **Тесты:** T-PERF-05 (B-08), T-PERF-10 (B-11)
- **Критерии приёмки:** AC-A-08
- **Риски:** R-14

Готово, когда:
- DES: центр ≤ 10 мс, огибающая ≤ 250 мс, ≤ 2 % ядра
- ≤ 2 000 точек на серию
- класс A указан

<a id="qa-07a"></a>

#### QA-07A. Мутации Advanced

`QA` · размер M · зависит от: MATH-04, MATH-05, STOR-04, QA-09 · параллельно с: PERF-05, COMP-02A

Мутации прогноза, What-If, экспорта.

- **Входы:** [12 §6](12-TEST-PLAN.md)
- **Создаёт:** `tools/mutation/phase3-advanced-result.json`
- **Меняет:** `tools/mutation/phase3.json`
- **Выходы:** —
- **Тесты:** Invoke-Mutations.ps1
- **Критерии приёмки:** AC-A-09
- **Риски:** —

Готово, когда:
- в том числе: правило клетчатого флага, ≥ → > при первом пересечении
- каждая убита или есть обоснование эквивалентности

<a id="comp-02a"></a>

#### COMP-02A. Гейт Advanced

`COMP` · размер S · зависит от: MATH-04, MATH-05, UI-06, UI-07, QA-09 · параллельно с: PERF-05, QA-07A

Гейт и ревью экспорта по 02 §5 и §7.2.

- **Входы:** [02 §5](02-IRACING-COMPLIANCE.md), [02 §7](02-IRACING-COMPLIANCE.md)
- **Создаёт:** —
- **Меняет:** `docs/race-control/02-IRACING-COMPLIANCE.md`
- **Выходы:** —
- **Тесты:** T-COMP-01…10
- **Критерии приёмки:** AC-M-18, AC-M-19
- **Риски:** R-11, R-12

Готово, когда:
- гейт зелёный
- экспорт обезличен по умолчанию, сети нет
- 02 меняется, только если найдено расхождение

### Волна A4 — Отчёт Advanced

<a id="qa-08a"></a>

#### QA-08A. Отчёт Advanced

`QA` · размер S · зависит от: PERF-05, QA-07A, COMP-02A · параллельно с: —

Раздел Advanced в REPORT_PHASE3.md.

- **Входы:** [12 §10](12-TEST-PLAN.md), [15 §3](15-ACCEPTANCE-CRITERIA.md)
- **Создаёт:** —
- **Меняет:** `REPORT_PHASE3.md`
- **Выходы:** —
- **Тесты:** —
- **Критерии приёмки:** —
- **Риски:** —

Готово, когда:
- статус каждого AC-A с доказательствами
- замеры с классом

### Волна A5 — Приёмка Advanced

<a id="acc-a"></a>

#### ACC-A. Приёмка Advanced

`ORCH` · размер S · зависит от: QA-08A · параллельно с: —

Пользователь принимает Advanced по 15 §3.

- **Входы:** [15 §3](15-ACCEPTANCE-CRITERIA.md), REPORT_PHASE3.md
- **Создаёт:** —
- **Меняет:** —
- **Выходы:** —
- **Тесты:** —
- **Критерии приёмки:** —
- **Риски:** R-10
- **Нужен пользователь:** ACC-A — приёмка стадии. Без ответа: Hardening не начинается

Готово, когда:
- каждый AC-A — PASSED или BLOCKED с согласованной причиной

## Hardening

Объём — [04 §9 (Hardening)](04-PRODUCT-REQUIREMENTS.md). Приёмка — [15 §4](15-ACCEPTANCE-CRITERIA.md), задача ACC-H.

Критический путь стадии (18 ед.): CORE-03 → RPL-01 → RPL-02 → RPL-03 → INT-04 → QA-10 → QA-07H → QA-08H → ACC-H.

```mermaid
flowchart LR
  subgraph H0["H0"]
    CORE_03["CORE-03 · M"]
  end
  subgraph H1["H1"]
    RPL_01["RPL-01 · M"]
    QA_06["QA-06 · M"]
    DPI_01["DPI-01 · L"]
  end
  subgraph H2["H2"]
    STOR_02["STOR-02 · L"]
    RPL_02["RPL-02 · M"]
    HIST_05["HIST-05 · M"]
    PERF_04["PERF-04 · M"]
  end
  subgraph H3["H3"]
    HIST_04["HIST-04 · L"]
    STOR_03["STOR-03 · M"]
    TEL_05["TEL-05 · M"]
    RPL_03["RPL-03 · L"]
  end
  subgraph H4["H4"]
    INT_04["INT-04 · L"]
    RPL_04["RPL-04 · M"]
  end
  subgraph H5["H5"]
    UI_08["UI-08 · L"]
    PERF_02["PERF-02 · M"]
    QA_10["QA-10 · M"]
    INT_06["INT-06 · S"]
  end
  subgraph H6["H6"]
    QA_07H["QA-07H · M"]
    DOC_01["DOC-01 · S"]
    COMP_02H["COMP-02H · S"]
  end
  subgraph H7["H7"]
    QA_08H["QA-08H · S"]
  end
  subgraph H8["H8"]
    ACC_H["ACC-H · S"]
  end
  CORE_03 --> RPL_01
  CORE_03 --> QA_06
  CORE_03 --> DPI_01
  CORE_03 --> STOR_02
  RPL_01 --> RPL_02
  CORE_03 --> HIST_05
  CORE_03 --> PERF_04
  STOR_02 --> HIST_04
  STOR_02 --> STOR_03
  RPL_02 --> TEL_05
  RPL_02 --> RPL_03
  STOR_02 --> RPL_03
  HIST_04 --> INT_04
  STOR_03 --> INT_04
  RPL_03 --> INT_04
  TEL_05 --> INT_04
  HIST_05 --> INT_04
  RPL_03 --> RPL_04
  INT_04 --> UI_08
  RPL_04 --> UI_08
  INT_04 --> PERF_02
  RPL_04 --> PERF_02
  QA_06 --> PERF_02
  INT_04 --> QA_10
  RPL_04 --> QA_10
  INT_04 --> INT_06
  INT_04 --> QA_07H
  RPL_04 --> QA_07H
  QA_10 --> QA_07H
  UI_08 --> DOC_01
  DPI_01 --> DOC_01
  UI_08 --> COMP_02H
  INT_06 --> COMP_02H
  DPI_01 --> COMP_02H
  PERF_04 --> COMP_02H
  RPL_04 --> COMP_02H
  QA_07H --> QA_08H
  DOC_01 --> QA_08H
  COMP_02H --> QA_08H
  PERF_02 --> QA_08H
  QA_06 --> QA_08H
  QA_08H --> ACC_H
  classDef crit stroke-width:3px
  class CORE_03,RPL_01,RPL_02,RPL_03,INT_04,QA_10,QA_07H,QA_08H,ACC_H crit
```

Жирная рамка — критический путь. Зависимости от прошлой стадии не показаны: каждая стадия начинается после приёмки предыдущей.

### Волна H0 — Контракты Hardening

<a id="core-03"></a>

#### CORE-03. Контракты Hardening

`CORE` · размер M · зависит от: ACC-A · параллельно с: —

Типы журнала, чекпоинтов, манифеста, групп записей и линий времени плейбека.

- **Входы:** [06 §2…§8](06-DATA-MODEL-AND-STORAGE.md), [05 §9.2](05-SYSTEM-ARCHITECTURE.md)
- **Создаёт:** `Core/RaceControl/Contracts/Playback.cs`, `tests/ApexHUD.Tests/RaceControl/Contracts/HardeningContractTests.cs`
- **Меняет:** `Core/RaceControl/Contracts/Persistence.cs`, `Core/RaceControl/Contracts/Commands.cs`, `Core/RaceControl/Contracts/Views.cs`, `Core/RaceControl/Contracts/Identity.cs`
- **Выходы:** Contracts v3
- **Тесты:** HardeningContractTests
- **Критерии приёмки:** —
- **Риски:** R-09

Готово, когда:
- JournalPosition, CheckpointInfo, RaceManifest
- RecordingGroupId, PlaybackPosition (часть, локальная позиция), TimelineDescriptor
- команды открытия линии, перемотки, архива
- код MVP и Advanced компилируется без правок

### Волна H1 — Журнал, группы записей, 24–48 ч, DPI

<a id="rpl-01"></a>

#### RPL-01. RecordingId и группы записей

`RPL` · размер M · зависит от: CORE-03 · параллельно с: QA-06, DPI-01

Части одной записи связаны идентификатором; старые записи группируются эвристикой.

- **Входы:** [01 §3.3](01-PHASE2-INTEGRATION.md), [05 §9.2](05-SYSTEM-ARCHITECTURE.md)
- **Создаёт:** `tests/ApexHUD.Tests/RaceControl/Replay/RecordingGroupTests.cs`
- **Меняет:** `Core/Telemetry/Replay/RecordingFormat.cs`, `Core/Telemetry/Replay/TelemetryRecording.cs`, `Core/Telemetry/Replay/RecordingCatalog.cs`, `Core/Telemetry/Replay/RecordingAnonymizer.cs`
- **Выходы:** RecordingMeta.RecordingId, Segment, RecordingCatalog.ListGroups
- **Тесты:** RecordingGroupTests, RecordingStudioTests — без правок
- **Критерии приёмки:** AC-H-03
- **Риски:** R-15

Готово, когда:
- один RecordingId во всех частях
- старые записи: имя, суффикс _N, непрерывность сырых секунд
- RecoverIncomplete берёт номер части из _N
- обезличенный экспорт сохраняет Segment и RecordingId
- формат кадров и лимиты записи не меняются

<a id="qa-06"></a>

#### QA-06. Гонки 24 и 48 часов

`QA` · размер M · зависит от: CORE-03 · параллельно с: RPL-01, DPI-01

Инварианты длинных гонок на ускоренном симуляторе.

- **Входы:** [12 §4 (SC-14, SC-15)](12-TEST-PLAN.md), [07 §12](07-STRATEGY-MATHEMATICS.md)
- **Создаёт:** `tests/ApexHUD.Tests/RaceControl/Scenarios/LongRaceTests.cs`
- **Меняет:** —
- **Выходы:** —
- **Тесты:** SC-14, SC-15
- **Критерии приёмки:** AC-H-05
- **Риски:** R-03

Готово, когда:
- круги монотонны; стинты разбивают круги без пересечений; Σ кругов стинтов = круги участника; визиты = запланированным
- Category=Long; включение в CI — по времени прогона, решение в отчёте

<a id="dpi-01"></a>

#### DPI-01. DPI: проверка режима и opt-in PerMonitorV2

`INT` · размер L · зависит от: CORE-03 · параллельно с: RPL-01, QA-06

Проверить режим DPI во время выполнения и добавить выключенную по умолчанию настройку PerMonitorV2.

- **Входы:** [05 §11.2](05-SYSTEM-ARCHITECTURE.md), [05 §11.3](05-SYSTEM-ARCHITECTURE.md), [01 §4 (P3-I07)](01-PHASE2-INTEGRATION.md), [02 §7.2](02-IRACING-COMPLIANCE.md)
- **Создаёт:** `Program.cs`, `tests/ApexHUD.Tests/RaceControl/Integration/DpiTests.cs`
- **Меняет:** `ApexHUD.csproj`, `App.xaml.cs`, `Core/Native/Win32.cs`, `Windows/OverlayWindowBase.cs`, `Core/Settings/AppSettings.cs`, `Core/Settings/SettingsPersistence.cs`, `tests/ApexHUD.Tests/Compliance/PInvokeAllowlist.cs`, `docs/race-control/02-IRACING-COMPLIANCE.md`
- **Чужие файлы:** `tests/ApexHUD.Tests/Compliance/PInvokeAllowlist.cs` (владелец COMP: новые P/Invoke — только с согласием пользователя (02 §7)); `docs/race-control/02-IRACING-COMPLIANCE.md` (владелец COMP: §4.1 описывает каждую точку P/Invoke)
- **Выходы:** настройка PerMonitorDpi (по умолчанию выкл.), отчёт о режиме процесса
- **Тесты:** DpiTests, матрица 05 §11.3 — BLOCKED без мониторов пользователя
- **Критерии приёмки:** AC-H-08
- **Риски:** R-13
- **Нужен пользователь:** Q-06 — новые P/Invoke и матрица мониторов. Без ответа: только проверка режима и отчёт; P/Invoke не добавляются, PMv2 не включается

Готово, когда:
- режим проверен через GetAwarenessFromDpiAwarenessContext(GetThreadDpiAwarenessContext())
- собственный Main вызывает SetProcessDpiAwarenessContext до Application и любого HWND
- оверлеи позиционируются по DPI монитора; сохранённые позиции мигрируют
- исправлены одинаковые ветки ClampToMonitorBounds
- при выключенной настройке поведение как в v1.4.0

### Волна H2 — Чекпоинты, источник группы, реплей iRacing

<a id="stor-02"></a>

#### STOR-02. Чекпоинты, манифест, восстановление

`STOR` · размер L · зависит от: CORE-03, STOR-05 · параллельно с: RPL-02, HIST-05, PERF-04

Быстрое восстановление после сбоя и проверка убийством процесса.

- **Входы:** [06 §7](06-DATA-MODEL-AND-STORAGE.md), [06 §8](06-DATA-MODEL-AND-STORAGE.md), [11 §2 (B-06, B-14)](11-PERFORMANCE-ARCHITECTURE.md), [06 §14](06-DATA-MODEL-AND-STORAGE.md)
- **Создаёт:** `Core/RaceControl/Storage/Checkpoints.cs`, `tests/ApexHUD.CrashHelper/ApexHUD.CrashHelper.csproj`, `tests/ApexHUD.CrashHelper/Program.cs`, `tests/ApexHUD.Tests/RaceControl/Storage/CheckpointTests.cs`, `tests/ApexHUD.Tests/RaceControl/Storage/CrashRecoveryTests.cs`
- **Меняет:** `Core/RaceControl/Storage/RaceManifestFile.cs`, `Core/RaceControl/Storage/Recovery.cs`, `tests/ApexHUD.Tests/ApexHUD.Tests.csproj`, `ApexHUD.sln`
- **Чужие файлы:** `tests/ApexHUD.Tests/ApexHUD.Tests.csproj` (владелец QA: ссылка на помощник сбоя; у QA нет правок csproj в Hardening); `ApexHUD.sln` (владелец INT: CI собирает решение и запускает тесты с --no-build)
- **Выходы:** Checkpoints, RaceManifest, Recovery
- **Тесты:** T-STOR-03…06, SC-17, T-STOR-16
- **Критерии приёмки:** AC-H-01
- **Риски:** R-05

Готово, когда:
- gzip JSON с SHA-256; неверный хеш → предыдущий чекпоинт
- ProjectionVersion → пересборка из журнала
- манифест пишется атомарно
- SC-17: 15 убийств → префикс целых пакетов, Seq без дыр, разрыв ProcessRestart
- помощник без пакетов NuGet, net10.0-windows, входит в ApexHUD.sln
- восстановление MVP (STOR-05) расширяется чекпоинтами, а не заменяется
- поправка D: чекпоинт ≤ 64 МиБ, распаковка gzip ≤ 256 МиБ с подсчётом байт (06 §14.3)

<a id="rpl-02"></a>

#### RPL-02. RecordingGroupSource

`RPL` · размер M · зависит от: RPL-01 · параллельно с: STOR-02, HIST-05, PERF-04

Многочастная запись читается как одна.

- **Входы:** [01 §3.3](01-PHASE2-INTEGRATION.md), [05 §9.2](05-SYSTEM-ARCHITECTURE.md)
- **Создаёт:** `Core/Telemetry/Replay/RecordingGroupSource.cs`, `tests/ApexHUD.Tests/RaceControl/Replay/RecordingGroupSourceTests.cs`
- **Меняет:** `Core/Telemetry/Replay/PlaybackControl.cs`
- **Выходы:** RecordingGroupSource : ITelemetrySource, PlaybackStatus.PartIndex, PartCount, длительность группы
- **Тесты:** T-SEEK-05, SC-13 (уровень источника)
- **Критерии приёмки:** AC-H-03
- **Риски:** R-15

Готово, когда:
- по одному TelemetryPlaybackSource на часть
- перемотка → часть + локальная позиция; петля в конце группы
- PlaybackSeek.Advance внутри части без изменений

<a id="hist-05"></a>

#### HIST-05. Пространство IracingReplay

`HIST` · размер M · зависит от: CORE-03 · параллельно с: STOR-02, RPL-02, PERF-04

Кадры реплея iRacing идут в свою линию с чекпоинтами в памяти.

- **Входы:** [05 §9.4](05-SYSTEM-ARCHITECTURE.md), [03 §4 (LV-01)](03-SDK-CAPABILITY-MATRIX.md)
- **Создаёт:** `tests/ApexHUD.Tests/RaceControl/History/IracingReplaySpaceTests.cs`
- **Меняет:** `Core/RaceControl/History/TimelineRouter.cs`
- **Выходы:** —
- **Тесты:** SC-19
- **Критерии приёмки:** AC-M-03
- **Риски:** R-08

Готово, когда:
- чекпоинты каждые 2 минуты времени сессии; скачок назад → чекпоинт, вперёд → разрыв
- живая линия получает ReplayNotLive
- порог живого края — параметр, BLOCKED до LV-01

<a id="perf-04"></a>

#### PERF-04. Окно Race Control в отдельном STA-потоке

`PERF` · размер M · зависит от: CORE-03, PERF-03 · параллельно с: STOR-02, RPL-02, HIST-05

Изолировать UI Race Control от UI-потока оверлеев.

- **Условие:** только если PERF-03 показал нарушение B-09 и оптимизация 11 §3 не помогла; иначе статус «не требуется»
- **Входы:** [11 §3](11-PERFORMANCE-ARCHITECTURE.md)
- **Создаёт:** `tests/ApexHUD.Tests/RaceControl/Performance/SeparateDispatcherTests.cs`
- **Меняет:** `Windows/RaceControl/RaceControlWindowLauncher.cs`
- **Чужие файлы:** `Windows/RaceControl/RaceControlWindowLauncher.cs` (владелец UI: у UI нет задач в H2)
- **Выходы:** —
- **Тесты:** SeparateDispatcherTests, повторный T-PERF-10
- **Критерии приёмки:** AC-M-16
- **Риски:** R-02

Готово, когда:
- окно в своём STA-потоке со своим Dispatcher
- между потоками — только замороженные ресурсы
- открытие и закрытие через Dispatcher.InvokeAsync

### Волна H3 — Журнал в потоке истории, архив, горизонт H

<a id="hist-04"></a>

#### HIST-04. Журнал и восстановление в потоке истории

`HIST` · размер L · зависит от: STOR-02, HIST-06 · параллельно с: STOR-03, TEL-05, RPL-03

Поток истории пишет журнал и чекпоинты и восстанавливает линию после сбоя.

- **Входы:** [05 §6.3](05-SYSTEM-ARCHITECTURE.md), [05 §13](05-SYSTEM-ARCHITECTURE.md), [06 §7](06-DATA-MODEL-AND-STORAGE.md), [06 §8](06-DATA-MODEL-AND-STORAGE.md)
- **Создаёт:** `tests/ApexHUD.Tests/RaceControl/History/HistoryPersistenceTests.cs`
- **Меняет:** `Core/RaceControl/History/HistoryEngine.cs`
- **Выходы:** —
- **Тесты:** HistoryPersistenceTests, T-PERF-03 (B-05) — PERF-02
- **Критерии приёмки:** AC-H-01
- **Риски:** R-05

Готово, когда:
- чекпоинты вне потока телеметрии
- ошибка диска → режим «только память», алерт, новый сегмент после освобождения места
- журнал и базовое восстановление — уже в MVP (HIST-06); здесь — чекпоинты и восстановление с чекпоинта

<a id="stor-03"></a>

#### STOR-03. Архив, хранение, Корзина

`STOR` · размер M · зависит от: STOR-02 · параллельно с: HIST-04, TEL-05, RPL-03

Закрытая гонка упаковывается и хранится по правилам удержания.

- **Входы:** [06 §9.3](06-DATA-MODEL-AND-STORAGE.md), [06 §11](06-DATA-MODEL-AND-STORAGE.md)
- **Создаёт:** `Core/RaceControl/Storage/RaceArchive.cs`, `Core/RaceControl/Storage/Retention.cs`, `tests/ApexHUD.Tests/RaceControl/Storage/ArchiveRetentionTests.cs`
- **Меняет:** —
- **Выходы:** race.ahrace
- **Тесты:** T-STOR-07, T-STOR-08
- **Критерии приёмки:** AC-H-02
- **Риски:** R-05

Готово, когда:
- ZIP из System.IO.Compression; проверка обратным чтением до удаления сегментов
- RetentionMaxRaces и RetentionMaxGb; удаление в Корзину через RecordingCatalog.MoveToRecycleBin
- активную линию удалить нельзя
- копия архива — с предупреждением об именах

<a id="tel-05"></a>

#### TEL-05. Группы записей в TelemetryService

`TEL` · размер M · зависит от: RPL-02 · параллельно с: HIST-04, STOR-03, RPL-03

Плейбек и перемотка по всей многочастной записи.

- **Входы:** [05 §9.2](05-SYSTEM-ARCHITECTURE.md), [01 §3.1](01-PHASE2-INTEGRATION.md)
- **Создаёт:** `tests/ApexHUD.Tests/RaceControl/Extraction/GroupPlaybackServiceTests.cs`
- **Меняет:** `Core/Telemetry/TelemetryService.cs`
- **Выходы:** —
- **Тесты:** GroupPlaybackServiceTests
- **Критерии приёмки:** AC-H-03
- **Риски:** R-04

Готово, когда:
- фабрика источника отдаёт RecordingGroupSource для групп
- назад: сброс SnapshotBuilder, прогон от начала части, PlaybackEpoch++
- вперёд без кадров → событие разрыва
- SeekStep работает по группе

<a id="rpl-03"></a>

#### RPL-03. Горизонт H и перемотка истории записи

`RPL` · размер L · зависит от: RPL-02, STOR-02 · параллельно с: HIST-04, STOR-03, TEL-05

Состояние истории на любой позиции записи без данных из будущего.

- **Входы:** [05 §9.2](05-SYSTEM-ARCHITECTURE.md), [05 §9.3](05-SYSTEM-ARCHITECTURE.md)
- **Создаёт:** `Core/RaceControl/Replay/PlaybackTimeline.cs`, `tests/ApexHUD.Tests/RaceControl/Replay/PlaybackTimelineTests.cs`
- **Меняет:** —
- **Выходы:** PlaybackTimeline
- **Тесты:** T-SEEK-01 (модель), T-SEEK-04
- **Критерии приёмки:** AC-H-03
- **Риски:** R-04

Готово, когда:
- журнал-кэш событий ≤ H
- T = чекпоинт ≤ T + свёртка (чекпоинт, T]
- при T ≤ H события экстрактора не идут в историю; в отладке сравниваются с журналом
- назад — по журналу, живые колонки помечены «прогрев»
- петля → PlaybackEpoch++, T = 0

### Волна H4 — Хост с хранением, индексатор

<a id="int-04"></a>

#### INT-04. Хост: запись, восстановление, плейбек

`INT` · размер L · зависит от: HIST-04, STOR-03, RPL-03, TEL-05, HIST-05, INT-08 · параллельно с: RPL-04

Явная запись истории на диск, в том числе при закрытом окне, и плейбек записей.

- **Входы:** [04 §10](04-PRODUCT-REQUIREMENTS.md), [05 §9](05-SYSTEM-ARCHITECTURE.md), [05 §10](05-SYSTEM-ARCHITECTURE.md), [06 §2](06-DATA-MODEL-AND-STORAGE.md)
- **Создаёт:** `tests/ApexHUD.Tests/RaceControl/Integration/HostPersistenceTests.cs`
- **Меняет:** `Core/RaceControl/RaceControlHost.cs`, `Core/Settings/RaceControlSettings.cs`
- **Выходы:** —
- **Тесты:** HostPersistenceTests
- **Критерии приёмки:** —
- **Риски:** R-05

Готово, когда:
- HistoryRecording = LiveRaces: журнал живой гонки пишется, даже если окно не открывали; по умолчанию Off
- при первом открытии окна — вопрос о записи (UI-08)
- восстановление с чекпоинтов (базовое — INT-08)
- плейбек записи → PlaybackTimeline
- по закрытию гонки — архив и удержание
- Dispose: дочитать канал, сбросить журнал, финальный чекпоинт ≤ 5 с

<a id="rpl-04"></a>

#### RPL-04. Индексатор записей

`RPL` · размер M · зависит от: RPL-03 · параллельно с: INT-04

История записи строится быстрее реального времени в фоне.

- **Входы:** [05 §9.2 п. 9](05-SYSTEM-ARCHITECTURE.md), [11 §2 (B-15)](11-PERFORMANCE-ARCHITECTURE.md)
- **Создаёт:** `Core/RaceControl/Replay/RecordingIndexer.cs`, `tests/ApexHUD.Tests/RaceControl/Replay/RecordingIndexerTests.cs`
- **Меняет:** —
- **Выходы:** кэш в racecontrol\cache\playback\<RecordingGroupId>\
- **Тесты:** RecordingIndexerTests, T-PERF-09 — PERF-02
- **Критерии приёмки:** AC-H-04
- **Риски:** —

Готово, когда:
- отдельный SnapshotBuilder с LearnRefuelRate = false и LearnTrackMap = false (флаги уже есть в BuildOptions)
- без темпа, прогресс, отмена
- не пишет в RefuelRateStore и TrackMapStore

### Волна H5 — История в UI, длинные бюджеты, сценарии

<a id="ui-08"></a>

#### UI-08. История, справка, индикатор линии времени

`UI` · размер L · зависит от: INT-04, RPL-04 · параллельно с: PERF-02, QA-10, INT-06

Работа с сохранёнными гонками и записями из окна; справка с ограничениями.

- **Входы:** [04 §10](04-PRODUCT-REQUIREMENTS.md), [16 §1](16-RISKS-AND-LIMITATIONS.md), [06 §9.3](06-DATA-MODEL-AND-STORAGE.md), [06 §11](06-DATA-MODEL-AND-STORAGE.md), [10](10-UI-UX-SPECIFICATION.md)
- **Создаёт:** `Windows/RaceControl/Views/History/**`, `Windows/RaceControl/Help/**`, `tests/ApexHUD.Tests/RaceControl/UI/HistoryViewTests.cs`
- **Меняет:** `Windows/RaceControl/Shell/ShellViewModel.cs`, `Windows/RaceControl/Shell/Workspaces.cs`, `Windows/HubWindow.Telemetry.cs`
- **Выходы:** —
- **Тесты:** HistoryViewTests
- **Критерии приёмки:** AC-H-10, AC-H-11
- **Риски:** —

Готово, когда:
- гонки и группы записей, архив, Корзина, перемотка
- индикатор пространства и линии времени всегда виден
- вопрос о записи на диск при первом открытии
- справка: L-01…L-19 и ComplianceText
- в Hub видно, что запись идёт при закрытом окне

<a id="perf-02"></a>

#### PERF-02. Бюджеты 24–48 часов

`PERF` · размер M · зависит от: INT-04, RPL-04, QA-06 · параллельно с: UI-08, QA-10, INT-06

Замеры B-05, B-06, B-12…B-15.

- **Входы:** [11 §2](11-PERFORMANCE-ARCHITECTURE.md), [11 §5](11-PERFORMANCE-ARCHITECTURE.md), [12 §7](12-TEST-PLAN.md)
- **Создаёт:** `tests/ApexHUD.Tests/RaceControl/Performance/LongRunPerfTests.cs`, `docs/race-control/results/perf-hardening.md`
- **Меняет:** —
- **Выходы:** —
- **Тесты:** T-PERF-03 (B-05), T-PERF-04, T-PERF-06, T-PERF-07, T-PERF-08, T-PERF-09
- **Критерии приёмки:** AC-H-04, AC-H-05, AC-H-07
- **Риски:** R-03, R-14
- **Нужен пользователь:** Q-04 — soak класса B. Без ответа: AC-H-07 — BLOCKED

Готово, когда:
- класс A для всех чисел
- soak класса B ≥ 8 ч — только пользователем или с его разрешения, иначе BLOCKED

<a id="qa-10"></a>

#### QA-10. Сценарии Hardening

`QA` · размер M · зависит от: INT-04, RPL-04 · параллельно с: UI-08, PERF-02, INT-06

Перемотка, части записи и сбой сквозь TelemetryService и хост.

- **Входы:** [12 §4](12-TEST-PLAN.md), [05 §9.3](05-SYSTEM-ARCHITECTURE.md)
- **Создаёт:** `tests/ApexHUD.Tests/RaceControl/Scenarios/HardeningScenarioTests.cs`
- **Меняет:** —
- **Выходы:** —
- **Тесты:** SC-12, SC-13, SC-17, SC-22, T-SEEK-01…03
- **Критерии приёмки:** AC-H-03
- **Риски:** R-04

Готово, когда:
- SC-12: три равных хеша
- SC-13: круг на границе частей учтён ровно один раз
- SC-22 с группами записей

<a id="int-06"></a>

#### INT-06. Диагностика Hardening

`INT` · размер S · зависит от: INT-04 · параллельно с: UI-08, PERF-02, QA-10

Журнал, чекпоинты и плейбек в диагностическом отчёте.

- **Входы:** [01 §3.4](01-PHASE2-INTEGRATION.md)
- **Создаёт:** —
- **Меняет:** `Core/Diagnostics/DiagnosticReport.cs`, `tests/ApexHUD.Tests/RaceControl/Integration/DiagnosticSectionTests.cs`
- **Выходы:** —
- **Тесты:** DiagnosticSectionTests
- **Критерии приёмки:** —
- **Риски:** —

Готово, когда:
- размер журнала, последний чекпоинт, режим «только память», линия плейбека
- без путей пользователя

### Волна H6 — Мутации, документация, гейт

<a id="qa-07h"></a>

#### QA-07H. Мутации Hardening

`QA` · размер M · зависит от: INT-04, RPL-04, QA-10 · параллельно с: DOC-01, COMP-02H

Все мутации phase3.json убиты.

- **Входы:** [12 §6](12-TEST-PLAN.md)
- **Создаёт:** `tools/mutation/phase3-hardening-result.json`
- **Меняет:** `tools/mutation/phase3.json`
- **Выходы:** —
- **Тесты:** Invoke-Mutations.ps1
- **Критерии приёмки:** AC-H-09
- **Риски:** —

Готово, когда:
- включая проверку CRC и границу горизонта H
- каждая убита или есть обоснование эквивалентности

<a id="doc-01"></a>

#### DOC-01. Документация Race Control

`DOC` · размер S · зависит от: UI-08, DPI-01 · параллельно с: QA-07H, COMP-02H

Пользовательская и проектная документация ссылается на docs/race-control, не повторяя его.

- **Входы:** [16 §1](16-RISKS-AND-LIMITATIONS.md), [11](11-PERFORMANCE-ARCHITECTURE.md), [12](12-TEST-PLAN.md)
- **Создаёт:** —
- **Меняет:** `docs/KNOWN_LIMITATIONS.md`, `README.md`, `docs/ARCHITECTURE.md`, `docs/TESTING.md`, `docs/PERFORMANCE.md`
- **Выходы:** —
- **Тесты:** —
- **Критерии приёмки:** AC-H-10
- **Риски:** —

Готово, когда:
- KNOWN_LIMITATIONS: L-01…L-19
- README: раздел Race Control без обещаний одобрения
- ARCHITECTURE, TESTING, PERFORMANCE — ссылки на 05, 12, 11

<a id="comp-02h"></a>

#### COMP-02H. Гейт Hardening и пересмотр правил

`COMP` · размер S · зависит от: UI-08, INT-06, DPI-01, PERF-04, RPL-04 · параллельно с: QA-07H, DOC-01

Гейт, новые места записи, новые P/Invoke и дата проверки правил.

- **Входы:** [02 §7](02-IRACING-COMPLIANCE.md), [02 §8](02-IRACING-COMPLIANCE.md), [06 §2](06-DATA-MODEL-AND-STORAGE.md)
- **Создаёт:** —
- **Меняет:** `docs/race-control/02-IRACING-COMPLIANCE.md`
- **Выходы:** —
- **Тесты:** T-COMP-01…10
- **Критерии приёмки:** AC-M-18, AC-M-19
- **Риски:** R-12

Готово, когда:
- гейт зелёный
- новые P/Invoke DPI-01 — только с согласием и с записями в 02 §4.1
- места записи совпадают с 06 §2
- дата проверки S1–S6 в шапке 02 обновлена

### Волна H7 — Итоговый отчёт

<a id="qa-08h"></a>

#### QA-08H. Итоговый отчёт

`QA` · размер S · зависит от: QA-07H, DOC-01, COMP-02H, PERF-02, QA-06 · параллельно с: —

Раздел Hardening и итог фазы 3 в REPORT_PHASE3.md.

- **Входы:** [12 §10](12-TEST-PLAN.md), [15 §4](15-ACCEPTANCE-CRITERIA.md)
- **Создаёт:** —
- **Меняет:** `REPORT_PHASE3.md`
- **Выходы:** —
- **Тесты:** —
- **Критерии приёмки:** —
- **Риски:** —

Готово, когда:
- статус каждого AC-H с доказательствами
- сводка BLOCKED для пользователя: LV-xx, soak, мониторы, снимки

### Волна H8 — Приёмка Hardening

<a id="acc-h"></a>

#### ACC-H. Приёмка Hardening

`ORCH` · размер S · зависит от: QA-08H · параллельно с: —

Пользователь принимает Hardening по 15 §4.

- **Входы:** [15 §4](15-ACCEPTANCE-CRITERIA.md), REPORT_PHASE3.md
- **Создаёт:** —
- **Меняет:** —
- **Выходы:** —
- **Тесты:** —
- **Критерии приёмки:** —
- **Риски:** —
- **Нужен пользователь:** ACC-H — приёмка стадии и решение о релизе. Без ответа: релиза нет

Готово, когда:
- каждый AC-H — PASSED или BLOCKED с согласованной причиной
