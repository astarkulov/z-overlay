# 01. Интеграция с фазой 2: baseline, checkpoint, переиспользование

Статус: **ПЛАН**. Baseline проверен 2026-12-05 на рабочем дереве, а не по GitHub.

Связанные документы:
- архитектура — [05](05-SYSTEM-ARCHITECTURE.md);
- задачи — [14](14-IMPLEMENTATION-BACKLOG.md);
- владельцы файлов — [13](13-WORKFLOW-DAG.md).

## 1. Baseline фазы 2

Сведения из задания сверены с фактом. Расхождения выделены. Статусы — по [12 §1](12-TEST-PLAN.md): PASSED значит, что факт установлен проверкой из столбца «Доказательство».

| Пункт | В задании | Факт | Доказательство | Статус |
|---|---|---|---|---|
| Изменения фазы 2 | не закоммичены | **закоммичены**: `ca125a4` «v1.4.0: phase 2 …». `HEAD` = `origin/main` (0 впереди / 0 позади на момент последнего fetch). В рабочем дереве только неотслеживаемые `docs/race-control/` и `AGENTS.md` (этот план) | `git status --short`, `git log`, `git rev-list --left-right --count HEAD...@{u}` | PASSED |
| Версия | 1.3.0 | **1.4.0** в `ApexHUD.csproj` и `installer/Z-Overlay.iss` | чтение файлов | PASSED |
| Тесты | 532 | 532 / 532 пройдено, 0 пропущено, 21 с, Release | `dotnet test tests/ApexHUD.Tests -c Release`, trx в scratchpad сессии | PASSED |
| Сборка Release `-warnaserror` | проходит | 0 предупреждений, 0 ошибок; повторено полной пересборкой | `dotnet build -c Release -warnaserror` (+ `--no-incremental`) | PASSED |
| Мутации | 36 | по `REPORT_PHASE2.md`: этап 1 — 14 / 14, фаза 2 — 22 / 22 | отчёт фазы 2 | NOT RUN: в этой сессии не перезапускались |
| Визуальные проверки / PNG | 32 / 26 | по `REPORT_PHASE2.md`: 32 OK, 26 PNG | отчёт фазы 2 | NOT RUN: харнесс открывает окна WPF, а ApexHUD без просьбы пользователя не запускается |
| Живой iRacing | не запускался | не запускался | — | BLOCKED |
| Per-monitor DPI | нет | нет `app.manifest`, нет DPI-настроек в `.csproj`, нет вызовов `SetProcessDpiAwareness*` | поиск по репозиторию | PASSED |
| Влияние на FPS | не измерено | не измерено | — | BLOCKED |
| Автообновление | только уведомление | только уведомление: `UpdateVerifier.TrustedManifestKeys` пуст, поэтому `CanAutoInstall = false` | `Core/Updates/UpdateVerifier.cs` | PASSED |

Найдено дополнительно:
- **Локальные теги.** Последний локальный тег — `v1.2.2`. Тегов `v1.3.0` и `v1.4.0` локально нет. Релиз v1.4.0 опубликован на GitHub, тег создан там.
- **Старые рабочие деревья агентов.** `.claude/worktrees/agent-a43e6df9f9dd8a273` и `agent-adeeffec914c82670` (второе — `locked`) стоят на `121785a` (v1.3.0). В них лежат устаревшие копии `SnapshotBuilder.cs`, `TelemetryService.cs` и других файлов. Поиск по репозиторию находит дубликаты классов. Из сборки они исключены (`.claude/**` в `.csproj`).

## 2. Checkpoint фазы 2

Phase 2 уже зафиксирована: коммит `ca125a4` на `main`, совпадает с `origin/main`. Новый коммит или ветка для checkpoint не нужны.

Рекомендуемые безопасные шаги. Ни один не меняет рабочее дерево и не теряет изменений.

1. `git fetch --tags` — получить теги `v1.3.0` и `v1.4.0` локально. Фаза 3 начинается от тега `v1.4.0` (= `ca125a4`).
2. Решение пользователя (Q-01): закоммитить `docs/race-control/` и `AGENTS.md` на `main` до начала реализации. План станет версионированным, а рабочие деревья агентов, которые создаются из `HEAD`, его увидят.
3. Решение пользователя: старые рабочие деревья в `.claude/worktrees/` удаляются только после проверки, что в них нет незакоммиченных изменений: `git -C <путь> status`. Удаление — `git worktree remove` (для `locked` — сначала `git worktree unlock`). Это необратимо для незакоммиченного, поэтому только с согласия пользователя. До удаления агенты исключают `.claude/` из поиска ([AGENTS.md](../../AGENTS.md)).

Не выполнялись и не рекомендуются: `reset`, `clean`, `checkout` с потерей изменений, `push`, публикация релиза.

## 3. Решения по компонентам

Обозначения:
- **REUSE** — без изменений;
- **EXTEND** — добавление без изменения существующего поведения: тесты фазы 2 проходят без правок;
- **ADAPTER** — новый класс поверх существующего;
- **REPLACE** — не требуется ни для одного компонента.

Номера задач — в [14](14-IMPLEMENTATION-BACKLOG.md).

### 3.1. Конвейер телеметрии

| Компонент | Файл | Решение | Что именно | Недостающий контракт |
|---|---|---|---|---|
| `IRacingSdkReader` | `Core/Telemetry/IRacingSdkReader.cs` | **REUSE** | Единственный ридер SDK. MMF открывается `MemoryMappedFileRights.Read`, событие — `SYNCHRONIZE`. Второй ридер запрещён ([05 §1](05-SYSTEM-ARCHITECTURE.md)) | — |
| `TelemetryService` | `Core/Telemetry/TelemetryService.cs` | **EXTEND** | Опция `TelemetryServiceOptions.RaceEvents` (`IRaceEventChannel?`). После `_builder.Build` — вычитать `RaceEventBuffer` в канал. Счётчики `ConnectionId` (успешный `TryConnect`) и `PlaybackEpoch` (перемотка назад, `Restart`, петля, перемотка вперёд без кадров). События разрывов: переходы `DataFreshness` (Fresh ↔ Stale / Lost), переподключение, рост `pb.GapFrames`, перемотка вперёд, смена `Generation`. Слот `LiveRaceSample`. На этапе Hardening — `RecordingGroupSource` в фабрике источника | `RaceEventDraft`, `IRaceEventChannel`, `LiveRaceSample` ([05 §12](05-SYSTEM-ARCHITECTURE.md)) |
| `TelemetryConfig` | `Core/Telemetry/TelemetryConfig.cs` | **EXTEND** | `bool EmitRaceEvents { get; init; }`. `App` выставляет его через `with`, когда активен `RaceControlHost`. **Не входит в `SourceKey`**: включение Race Control не увеличивает `Generation` и не сбрасывает оверлеи | — |
| `SnapshotBuilder` | `Core/Telemetry/SnapshotBuilder.cs` | **EXTEND** | `BuildOptions.EmitRaceEvents`. Свойство `RaceEventBuffer Events` очищается в начале `Build`. Извлечение событий после обновления движков ([05 §5](05-SYSTEM-ARCHITECTURE.md)). Идентичность — из `ApplyIdentityChanges`: правило `IdentityOf` (команда → пользователь → имя + номер) становится `internal static` и задаёт `EntryKey`. `LiveRaceSample` — на тяжёлом такте (`HeavyIntervalFrames` = 4 не меняется) | `RaceEventBuffer`, `LiveRaceSample`, `EntryKey` |
| `IRacingYamlParser` / `YamlSessionMeta` | `Core/Telemetry/IRacingYamlParser.cs` | **EXTEND** | Добавить ключи: `AltAssetTag`, `DCRuleSet`, `MinDrivers`, `MaxDrivers`, `NumCarClasses`, `DriverCarFuelKgPerLtr`. В `ResultsPositions[]`: `Lap`, `Time`, `FastestLap`, `LapsDriven`, `ReasonOutId`. Ключи сессий (`SessionType`, `SessionLaps`, `SessionTime`) и `ResultsPositions.LapsComplete` / `LastTime` / `FastestTime` уже читаются — REUSE. Кодировка остаётся cp1252, пока не проверено иначе (LV-12 в [03 §4](03-SDK-CAPABILITY-MATRIX.md)) | поля `YamlSessionMeta` |

### 3.2. Движки

| Компонент | Файл | Решение | Что именно | Недостающий контракт |
|---|---|---|---|---|
| `RaceTimingTracker` | `Core/Telemetry/Engines/RaceTimingTracker.cs` | **REUSE** | API достаточно. `TryTimeAt(idx, progress)` даёт время пересечения линии. `TryCleanPassSeconds(idx, from, to)` даёт эталон участка пит-лейна ([07 §4.3](07-STRATEGY-MATHEMATICS.md)): история 2 круга покрывает отрезок `[p_in − 1, p_out − 1]`, пока пит-лейн короче круга. `TryTimeBehind` даёт отрывы, `TrySecondsStationary` — стоянку. Порог шага 0.15 круга и разрыв 2 с не дублируются | — |
| `RelativeGapModel` | `Core/Telemetry/Engines/RelativeGapModel.cs` | **REUSE** | Только запасной источник отрыва («оценка») в `LiveRaceSample`, когда `TryTimeBehind` не даёт ответа. `TryClassTravel` — для отрыва по профилю класса | — |
| `RelativeCalculator` | `Core/Telemetry/Engines/RelativeCalculator.cs` | **REUSE** | `WrapPct`, `ComputeLapRelation`, `IsNearLine` — в экстракторе у линии | — |
| `PitStateTracker` | `Core/Telemetry/Engines/PitStateTracker.cs` | **EXTEND** | На каждую машину: номер визита, время и доля круга въезда, начало и конец стоянки, время и доля выезда. Новая перегрузка `Update(..., RaceEventBuffer? events)` пишет переходы. Визиты, которые сейчас тихо закрываются в `EndVisit` (уход из мира, выезд в разрыве), выпускают `PitVisitCompleted` с видом `Garage` или `Unknown`. Существующие счётчики (`Stops`, `DriveThroughs`, `TowsOrResets`, `LastStopSeconds`) и пороги (`MinStopSeconds`, `StillToleranceMeters`, `ExitConfirmSeconds`, `MaxUpdateGapSeconds`) не меняются. `PitStateTests` и `PitStateRealDataTests` проходят без правок | — (PIT-01: отдельный тип не понадобился — используются контрактные `PitTransitionPayload` и `PitVisitCompletedPayload`; перегрузка получила необязательный `sessionNum`, `EntryId = -1` разрешает поток истории) |
| `LapPaceTracker` | `Core/Telemetry/Engines/LapPaceTracker.cs` | **REUSE** | Остаётся для оверлеев и `RaceEndModel` (5 кругов, полоса −20 % / +25 %). Модель темпа Race Control — отдельная, по истории ([07 §6](07-STRATEGY-MATHEMATICS.md)). Два разных назначения, не дублирование | — |
| `FuelTracker` | `Core/Telemetry/FuelTracker.cs` | **EXTEND** | Завершённая заправка как `RefuelObservation` (начало, конец, литры, скорость) — одноразовая очередь, отдельно от `TakeNewRefuelMeasurement`: его уже потребляет `SnapshotBuilder.cs:415`. Реализовано (PIT-02): `TryTakeRefuelObservation`; очередь до 8 заправок, при переполнении старшая отбрасывается и считается (`DroppedRefuelObservations`); долив < 0.2 л не наблюдается; скорость 0 (`HasRate = false`), если правило 2 с её не измерило; дополнительно `SessionNum`, топливо до и после. Формулы не меняются. `FuelTelemetry` (`PitStopsRemaining`, `FuelToAdd*`, `SaveNeededPerLap`, `RaceEndBasis`) — REUSE как есть. `RaceEndModel` — REUSE и независимый оракул ([07 §8.3](07-STRATEGY-MATHEMATICS.md)) | `RefuelObservation` |
| `RefuelRateStore` | `Core/Telemetry/RefuelRateStore.cs` | **REUSE** | Скорость заправки берётся через `FuelTelemetry.RefuelRateLps`. Индексатор записей и симуляция не пишут в хранилище (`LearnRefuelRate = false`) | — |
| `RadarEngine` | `Core/Telemetry/Engines/RadarEngine.cs` | **REUSE** | Race Control его не использует. Изменений нет | — |
| `TrackMap` (`TrackMapStore`, `TrackMapProjector`, `TrackMapData`, `TrackMapLearner`) | `Core/Telemetry/TrackMap/*`, `Windows/TrackMapWindow.cs` | **ADAPTER** | Раздел S-09 читает контур из `TrackMapStore` и проекцию из `TrackMapProjector`. Рисует новый контрол Race Control: окно-оверлей `TrackMapWindow` наследует `OverlayWindowBase` (topmost, click-through) и не переиспользуется. Индексатор не обучает и не сохраняет карты (`LearnTrackMap = false`) | `TrackMapView` (данные без окна) |

### 3.3. Записи и воспроизведение

| Компонент | Файл | Решение | Что именно | Недостающий контракт |
|---|---|---|---|---|
| `RecordingFormat` / `RecordingMeta` | `Core/Telemetry/Replay/RecordingFormat.cs` | **EXTEND** | `RecordingMeta.RecordingId` (Guid). Формат кадров и версия `.ahtel` не меняются. Неизвестные поля JSON старые версии игнорируют | — |
| `TelemetryRecorder` | `Core/Telemetry/Replay/TelemetryRecording.cs` | **EXTEND** | Один `RecordingId` во всех частях. Запись `.ahtel` остаётся независимой от истории Race Control (лимиты 512 МБ / 30 мин / 5 ГБ не трогаются) | — |
| `TelemetryPlaybackSource` | там же | **ADAPTER** | `RecordingGroupSource : ITelemetrySource` (Hardening). Внутри — по одному `TelemetryPlaybackSource` на часть. Позиция и длительность — по группе. Перемотка → часть + локальная позиция. Петля — в конце группы ([05 §9.2](05-SYSTEM-ARCHITECTURE.md)) | `RecordingGroup` |
| `PlaybackControl` | `Core/Telemetry/Replay/PlaybackControl.cs` | **EXTEND** | `PlaybackStatus` получает `PartIndex`, `PartCount` и длительность группы. `PlaybackSeek.Advance` — REUSE внутри части | — |
| `RecordingCatalog` | `Core/Telemetry/Replay/RecordingCatalog.cs` | **EXTEND** | `ListGroups(directory)`: по `RecordingId`, для старых записей — по основе имени + `_N` + непрерывности «сырых» секунд. `RecoverIncomplete` берёт номер части из суффикса `_N`, а не оставляет 1. `MoveToRecycleBin` — REUSE для удаления истории гонок ([06 §9.3](06-DATA-MODEL-AND-STORAGE.md)) | — |
| `RecordingAnonymizer` | `Core/Telemetry/Replay/RecordingAnonymizer.cs` | **REUSE + ADAPTER** | `Pseudonyms` и нумерация — общие с `RaceExportAnonymizer` ([06 §9.2](06-DATA-MODEL-AND-STORAGE.md)). Исправление: обезличенный экспорт сохраняет `Segment` и `RecordingId` — это не личные данные, без них группа частей распадается | — |

### 3.4. Симулятор, настройки, интерфейс, диагностика

| Компонент | Файл | Решение | Что именно | Недостающий контракт |
|---|---|---|---|---|
| `RaceSimulator` / `ScenarioLibrary` | `Core/Telemetry/Simulation/*` | **EXTEND** (только тестовая инфраструктура) | Реализовано в QA-03: `EnduranceScenarios.cs` (SC-01…SC-24, `SC-03a`/`SC-03b`), новый сценарий `telemetry-loss-zero-est` исправляет расхождение описания `telemetry-loss` (старое описание в `ScenarioSource.cs` остаётся до задачи, владеющей файлом). Нужны для сценариев [12](12-TEST-PLAN.md): <ul><li>командная гонка (`TeamRacing: 1`, `TeamID`, `TeamName`);</li><li>смены пилотов: новый `UserName` / `UserID` в том же `CarIdx`, `SessionInfoVersion++`, таймер 30 с;</li><li>переиспользование `CarIdx`;</li><li>смена состава шин (`CarIdxTireCompound`);</li><li>короткие доливы и stop-and-go у соперников;</li><li>старт записи с середины гонки (позднее подключение);</li><li>24-часовой сценарий без темпа.</li></ul>Исправить несоответствие: описание `telemetry-loss` обещает машину с нулевым `EstTime`, а `Loss()` не заполняет `ZeroEstTimeCars`. Существующие 13 сценариев не меняются | `SimDriverSwap`, `SimTeam` |
| `AppSettings` / `SettingsPersistence` | `Core/Settings/*` | **EXTEND** | Раздел `RaceControl` ([04 §10](04-PRODUCT-REQUIREMENTS.md)). `CurrentSchemaVersion` 3 → 4. Миграция только добавляет значения по умолчанию. `Sanitize` ограничивает диапазоны | `RaceControlSettings` |
| `LayoutProfiles` | `Core/Settings/LayoutProfiles.cs` | **REUSE** без изменений | Рабочие пространства и пресеты колонок Race Control хранятся в `RaceControlSettings`, не в профилях оверлеев. Статический инициализатор `OptionKeys` падает на неизвестном ключе, а профили описывают только виджеты | — |
| `LabTheme` | `Core/Theme/LabTheme.cs` | **EXTEND** | Токены аналитического пространства в отдельном классе, существующие токены не меняются ([09](09-DESIGN-SYSTEM.md)) | токены 09 |
| `OverlayFeed` | `Windows/OverlayFeed.cs` | **REUSE** (образец) | Компоновщик Race Control делает свою производную модель для потребителя — тот же приём. Код не меняется | — |
| `ScenarioScreenshots` | `Core/Diagnostics/ScenarioScreenshots.cs` | **EXTEND** | Ключ `--racecontrol` к существующему `--capture-scenarios <dir>` (читается через `Environment.GetCommandLineArgs()`, `App.xaml.cs` не меняется): настоящее окно Race Control на данных симулятора с фиксированным временем, сцены — [12 §8](12-TEST-PLAN.md). Данные пользователя не трогаются: тот же приём временной подмены `DefaultDirectory` у хранилищ, что в существующем харнессе (`ScenarioScreenshots.cs:111-116`). Задача QA-05, стадия MVP | — |
| `DiagnosticReport` | `Core/Diagnostics/DiagnosticReport.cs` | **EXTEND** | Раздел «Race Control»: <ul><li>состояние хоста;</li><li>пространство истории и линия времени;</li><li>событий в секунду, потери канала;</li><li>журнал: `DurableSeq` и счётчики; размер журнала и последний чекпоинт — вместе с чекпоинтами в Hardening (STOR-02, HIST-04; DL-054);</li><li>время расчёта стратегии p50 / p99;</li><li>время кадра компоновщика.</li></ul>Время — p50/p99 по ближайшему рангу (⌈q·n⌉-е значение по возрастанию) из 256 последних успешных проходов стратегии или кадров компоновщика, строка «p50 X.XX мс · p99 Y.YY мс (последних N)», до первого замера — «нет данных»; упавшие и отменённые только считаются (INT-08-f2, DL-055). Без имён и путей пользователя (`ScrubPaths`) | — |

### 3.5. Связующие точки

У каждой точки один владелец на стадию ([13](13-WORKFLOW-DAG.md)).

| Компонент | Решение | Что именно |
|---|---|---|
| `App.xaml.cs` | **EXTEND** | Создать `RaceControlHost` после `TelemetryService`. Открытие из Hub, трея и горячей клавиши. В `CleanShutdown` после остановки телеметрии — `RaceControlHost.Dispose()` с лимитом 5 с. Race Control **не** становится `MainWindow`, `ShutdownMode` = `OnExplicitShutdown` уже стоит |
| `HubWindow` | **EXTEND** | Кнопка «Race Control» и строка состояния записи истории |
| `Hotkeys` | **EXTEND** | Действие «Открыть Race Control», по умолчанию не назначено. Через `RegisterHotKey`, как остальные |
| `ForegroundWatcher` | **REUSE** | Окно Race Control — не оверлей, правило «скрывать, когда не за рулём» к нему не применяется |
| `Win32.SetOverlayWindowStyle` | **не применяется** | Окно Race Control не получает `WS_EX_TRANSPARENT`, `WS_EX_LAYERED`, `WS_EX_NOACTIVATE` и `HWND_TOPMOST` ([05 §11.1](05-SYSTEM-ARCHITECTURE.md)) |
| `PipelineHarness` (тесты) | **REUSE** | Прямой прогон `RaceSimulator.Step` → `SnapshotBuilder.Build` — основа тестов экстрактора и истории |

## 4. Дефекты и риски фазы 2, влияющие на фазу 3

| ID | Наблюдение | Где | Влияние | Решение |
|---|---|---|---|---|
| P3-I01 | У записи нет ID: части связаны только именем, `Segment` и «сырыми» секундами. Восстановленные `.part` получают `Segment = 1`, обезличенные — тоже | `TelemetryRecording.cs`, `RecordingCatalog.cs`, `RecordingAnonymizer` | группа частей может распасться | `RecordingId` и номер части из имени (§3.3) |
| P3-I02 | Перемотка работает только в пределах одного файла | `TelemetryPlaybackSource`, `TelemetryService.SeekStep` | многочасовая запись не перематывается целиком | `RecordingGroupSource` (Hardening) |
| P3-I03 | `TakeNewRefuelMeasurement` одноразовый и уже потреблён | `FuelTracker`, `SnapshotBuilder.cs:415` | второй потребитель не увидит заправку | `RefuelObservation` (§3.2) |
| P3-I04 | Визиты, закрытые уходом из мира или разрывом, не классифицируются | `PitStateTracker.EndVisit` | без доработки они пропадут из истории | вид `Garage` / `Unknown` (§3.2) |
| P3-I05 | Массивы `CarIdx` ограничены 64 (`MaxCars`) по всему конвейеру. С 2026 S3 P1 iRacing может отдавать больше при `irsdkLogAllCars=1` | `SnapshotBuilder`, движки | машины с `CarIdx` ≥ 64 не видны | ограничение MVP ([16](16-RISKS-AND-LIMITATIONS.md)). ApexHUD сам `app.ini` не меняет ([02](02-IRACING-COMPLIANCE.md)) |
| P3-I06 | SessionInfo декодируется как cp1252. По сообщению сообщества, новые сборки могут помечать YAML как UTF-8 | `IRacingSdkReader.SessionInfoEncoding` | искажённые имена | проверка LV-12 ([03 §4](03-SDK-CAPABILITY-MATRIX.md)); без проверки не менять |
| P3-I07 | Применяется один коэффициент DPI на все мониторы. В `ClampToMonitorBounds` одинаковые ветки тернарного оператора | `OverlayWindowBase`, `App.xaml.cs` | приближённое положение оверлеев на смешанных DPI | DPI-01 ([05 §11.3](05-SYSTEM-ARCHITECTURE.md)) |
| P3-I08 | `Log` дописывает файл синхронно под блокировкой в вызывающем потоке, включая поток телеметрии | `Core/Diagnostics/Log.cs` | новые сообщения Race Control в горячем пути добавят IO | правило: в потоке телеметрии лог только с ограничением частоты, как сейчас ([AGENTS.md](../../AGENTS.md)) |
| P3-I09 | `RefuelRateStore.Get` читает файл синхронно в потоке телеметрии при смене машины | `RefuelRateStore` | разовая задержка; файл ≤ 256 КБ | принять; не добавлять похожих чтений |
| P3-I10 | Симулятор не моделирует смены пилотов, команды, шины, переиспользование `CarIdx`, локальные жёлтые | `RaceSimulator` | основные сценарии Race Control без него не тестируются | §3.4 |
| P3-I11 | Модальный `MessageBox` о проблеме загрузки настроек показывается до старта телеметрии | `App.xaml.cs:221-223` | при восстановлении истории запуск задерживается до закрытия окна | восстановление истории стартует после телеметрии, в фоне ([06 §8.2](06-DATA-MODEL-AND-STORAGE.md)) |
| P3-I12 | Старые рабочие деревья агентов с копиями кода | `.claude/worktrees/` | агенты могут править или читать не тот файл | §2, [AGENTS.md](../../AGENTS.md) |
