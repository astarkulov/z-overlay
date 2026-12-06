# 05. Архитектура системы Race Control

Статус: **ПЛАН**. Все решения — для реализации без перепроектирования. Связанные документы: требования — [04](04-PRODUCT-REQUIREMENTS.md), интеграция с фазой 2 — [01](01-PHASE2-INTEGRATION.md), хранение — [06](06-DATA-MODEL-AND-STORAGE.md), формулы — [07](07-STRATEGY-MATHEMATICS.md), бюджеты — [11](11-PERFORMANCE-ARCHITECTURE.md), запреты — [02](02-IRACING-COMPLIANCE.md).

## 1. Принципы

1. **Один источник данных.** Race Control не читает SDK сам. Он получает данные из того же `TelemetryService`, `ITelemetrySource` и `SnapshotBuilder`, что и оверлеи. Второго ридера нет.
2. **Слои не смешиваются:** обработка кадра → извлечение событий → очередь → история (проекции) → хранение (журнал) → стратегия → компоновка кадра UI → WPF.
3. **Поток телеметрии не делает IO и не ждёт.** Он только кладёт события в ограниченную очередь. Диск, стратегия и UI — в своих потоках.
4. **События не теряются молча.** Любая потеря отмечается событием-разрывом с границами по времени. Идеальной доставки система не обещает ([§7](#7-очереди-последовательности-идемпотентность-разрывы)).
5. **История — чистая свёртка событий.** Состояние в момент T = свёртка всех событий с временем ≤ T. На этом держатся перемотка, восстановление, отмена ручных отметок и тесты ([§6](#6-история-проекции-ручные-отметки-отмена), [§9](#9-пространства-истории-и-перемотка)).
6. **Между потоками — только неизменяемые снимки.** Передача — по образцу уже работающего drop-stale (`Interlocked`): последний снимок побеждает.
7. **Стратегия — по событиям, не по кадрам.** Не чаще 1 раза в секунду, с отменой устаревшего расчёта ([§8](#8-стратегический-движок-и-публикация)).

## 2. Потоки и конвейер

```
 iRacing SDK (MMF, только чтение)   группа .ahtel   RaceSimulator / Demo
              └───────────────► ITelemetrySource (один активный) ◄────┘
                                        │ ReadNext — поток «ApexHUD-Telemetry» (как сейчас)
                                        ▼
                          SnapshotBuilder.Build(frame, options)
                          ├─ движки: RaceTimingTracker, PitStateTracker, LapPaceTracker,
                          │          FuelTracker, RelativeGapModel … (существующие, расширенные)
                          ├─ RaceEventBuffer   ← события кадра (без аллокаций)
                          └─ LiveRaceSample    ← сводка по машинам на «тяжёлом» такте (~15 Гц)
                                        │
          ┌─────────────────────────────┼─────────────────────────────────┐
          ▼                             ▼                                 ▼
 RaceEventChannel             Publish(TelemetrySnapshot)          Volatile-слот LiveRaceSample
 (SPSC, 8192, без блокировок)  → оверлеи (как сейчас, с потерями)   (последний побеждает)
          │                                                               │
          ▼  поток «ApexHUD-History» (BelowNormal)                         │
 TimelineRouter → Reducers → RaceHistoryState (неизменяемое) → HistoryVersion++
          │            │                                                  │
          │            └→ JournalWriter (пакеты, flush ≤ 1 с) → диск (этап Hardening)
          ▼  поток «ApexHUD-Strategy» (BelowNormal, debounce 250 мс, ≤ 1 Гц, отмена)
 StrategyEngine(HistoryState, LiveRaceSample, FuelTelemetry, допущения) → StrategySnapshot
          ▼  таймер компоновщика 4 Гц (пул потоков)
 RaceControlComposer → RaceControlFrame (неизменяемый) → слот + Dispatcher.BeginInvoke
          ▼  UI-поток
 RaceControlWindow (WPF) ── команды пользователя ─► CommandQueue ─► поток истории
```

| Поток | Владеет | Пишет | Читает | Запрещено |
|---|---|---|---|---|
| ApexHUD-Telemetry (есть) | источник, `SnapshotBuilder`, движки, `RaceEventBuffer` | канал событий, слот `LiveRaceSample`, `SnapshotReady` | кадры | файлы истории, ожидание очередей, стратегия |
| ApexHUD-History (новый) | `TimelineRouter`, `RaceHistoryState`, `JournalWriter`, чекпоинты | журнал, манифест, `HistoryVersion` | канал событий, очередь команд | UI-объекты, SDK |
| ApexHUD-Strategy (новый) | `StrategyEngine` | `StrategySnapshot` | неизменяемые снимки истории и `LiveRaceSample` | изменение истории |
| Компоновщик (таймер) | — | `RaceControlFrame` | три последних снимка | долгие расчёты |
| UI | окно, view-модели, стек отмены | очередь команд | `RaceControlFrame` | ожидание других потоков |

Единственный владелец всей цепочки — `RaceControlHost` (создаётся в `App`, [§10](#10-интеграция-в-приложение)).

## 3. Идентичность

### 3.1. Уровни идентичности

| Сущность | Тип | Откуда | Меняется когда |
|---|---|---|---|
| Пространство истории | `HistorySpace` = `Live`, `IracingReplay`, `FilePlayback`, `Simulation`, `Demo` | вид источника + режим реплея iRacing | смена источника, вход в реплей iRacing |
| Поколение источника | `long SourceGeneration` | существующий `TelemetryService.Generation` | смена `SourceKey` |
| Подключение | `int ConnectionId` | новый счётчик в `TelemetryService` | каждое успешное подключение к SDK |
| Эпоха воспроизведения | `int PlaybackEpoch` | новый счётчик в `TelemetryService` | перемотка, перезапуск, петля, скачок реплея iRacing |
| Гонка | `RaceKey` | SessionInfo + пространство | новая сессия |
| Линия времени | `Guid TimelineId` | `TimelineRouter` | первая встреча `RaceKey` в пространстве |
| Участник | `EntryKey` → `int EntryId` | SessionInfo | регистрация; `CarIdx` может переходить к другому участнику |
| Пилот | `DriverKey` → `int DriverId` | SessionInfo | регистрация пилота |
| Слот машины | `CarIdx` 0…63 | SDK | **не является стабильным ID** |

`RaceKey` по пространствам:

| Пространство | `RaceKey` | Непрерывность при переподключении |
|---|---|---|
| Live, онлайн | (`SubSessionId`, `SessionNum`) | та же гонка → та же линия времени, разрыв помечается |
| Live, офлайн (`SubSessionId = 0`) | (0, `SessionNum`, `TrackId`, хеш состава, время первого кадра) | продолжение только если совпали трасса и хеш состава и `SessionTime` не уменьшилось; иначе новая линия времени с пометкой «непрерывность не гарантирована» |
| FilePlayback | (`RecordingGroupId`, `SubSessionId`, `SessionNum`) | по эпохам ([§9](#9-пространства-истории-и-перемотка)) |
| IracingReplay | (`SubSessionId`, `SessionNum`, «replay») | только в памяти |
| Simulation | (`ScenarioId`, номер прогона) | только в памяти (тесты могут включить диск во временной папке) |
| Demo | константа | только в памяти |

`EntryKey` строится по тем же трём уровням, что и существующее правило `SnapshotBuilder.IdentityOf` ([01 §3.1](01-PHASE2-INTEGRATION.md)):
- командная гонка (`TeamRacing = 1`, `TeamID > 0`): `T{TeamID}` — стабилен при смене пилота;
- одиночная (`UserID > 0`, не AI): `U{UserID}`;
- иначе (AI, офлайн): `C{CarIdx}:{CarNumber}:{первый Seq}` — только внутри линии времени. `CarNumber` — строка SessionInfo с ведущими нулями.

### 3.2. Чья машина и что выбрано

| Понятие | Определение | Правило |
|---|---|---|
| `PlayerCarIdx` | `DriverInfo.DriverCarIdx` из SessionInfo | слот, к которому подключён пользователь |
| `CameraCarIdx` | переменная SDK камеры ([03](03-SDK-CAPABILITY-MATRIX.md)) | что показывает трансляция; **только чтение** |
| `OwnEntryId` | «наша команда» | один раз на линию времени: участник `PlayerCarIdx`, если это реальный участник гонки (не спектатор и не пейс-кар); иначе не задан, и окно просит выбрать. Выбор пользователя — событие `OwnEntryAssigned`. **Смена камеры не меняет `OwnEntryId`** |
| `SelectedEntryId` | фокус интерфейса | по умолчанию `OwnEntryId`; при `FollowCamera = true` следует за `CameraCarIdx`; приложение камеру не трогает |

### 3.3. Пограничные случаи

| Случай | Поведение |
|---|---|
| Смена пилота в команде | тот же `CarIdx` и `TeamID`, новый `UserID` → `DriverChanged`; состояние участника не сбрасывается |
| Переподключение к той же онлайн-гонке | `ConnectionId++`, та же линия времени, `TelemetryGapDetected` на время отсутствия, затем сверка по `ResultsSnapshotObserved` |
| Повторное использование `CarIdx` | идентичность в слоте сменилась → `EntryIdentityChanged`: у старого участника закрываются открытый стинт и визит («конец неизвестен»), новый регистрируется |
| Позднее подключение | линия времени начинается с `LateJoin`-разрыва от старта гонки до первого кадра; базовые круги — из `ResultsSnapshotObserved`; стинты и питы — «≥» |
| Офлайн-сессия | см. таблицу `RaceKey` |
| Реплей iRacing | кадры не на «живом краю» идут в `IracingReplay`, в живую историю — разрыв `ReplayNotLive` ([§9.4](#94-реплей-iracing)) |
| Воспроизведение файла | `FilePlayback`, линия времени — на группу частей записи |
| Смена источника | новое `SourceGeneration`: открытая линия времени закрывается, события поколений не смешиваются |
| Перемотка назад, петля | `PlaybackEpoch++`, состояние строится как префикс ([§9](#9-пространства-истории-и-перемотка)) |

## 4. Доменные события

### 4.1. Конверт

```csharp
public readonly record struct RaceEventHeader(
    long Seq,                 // назначает поток истории; непрерывен в линии времени
    uint ExtractorSeq,        // назначает поток телеметрии; монотонен в процессе
    RaceEventKind Kind,       // ushort
    byte SchemaVersion,
    double SessionTime,       // секунды сессии сима; для ручных — SessionTime момента создания
    int SessionNum,
    int EntryId,              // -1, если событие не про участника
    int CarIdx,               // -1, если неприменимо
    ValueOrigin Origin,       // Measured | Observed | Computed | Manual (+ др., см. 03 §2)
    EventQuality Quality);    // флаги: Interpolated, AfterGap, Backfilled, Inferred, Partial
```

Полезная нагрузка — отдельная структура для каждого `Kind`. Сериализация на диск — [06 §4](06-DATA-MODEL-AND-STORAGE.md).

### 4.2. Каталог

Естественный ключ задаёт идемпотентность ([§7.3](#73-идемпотентность)). Этап: M — MVP, A — Advanced.

| Kind | Производитель | Основные поля | Естественный ключ | Этап |
|---|---|---|---|---|
| `RaceSessionStarted` | экстрактор | тип сессии, трасса, круги/время, правила окончания | `RaceKey` | M |
| `RaceSessionEnded` | экстрактор / роутер | причина: Checkered, SessionChanged, Disconnected, SourceChanged | `RaceKey` | M |
| `EntryRegistered` | экстрактор (SessionInfo) | `EntryKey`, `CarIdx`, номер, класс, машина, команда, пилот | `EntryKey` | M |
| `EntryIdentityChanged` | экстрактор | `CarIdx`, старый и новый `EntryId` | (`CarIdx`, `Seq` смены) | M |
| `DriverChanged` | экстрактор (SessionInfo), ручная отметка | старый/новый `DriverId`, способ, связанный визит | (`EntryId`, новый `DriverId`, визит) | M |
| `LapCompleted` | экстрактор | номер круга, время пересечения (интерполяция), время круга и его источник, позиции, флаги круга, пилот | (`EntryId`, номер круга) | M |
| `PitEntered` | `PitStateTracker` | номер визита, круг, доля круга, время | (`EntryId`, визит) | M |
| `PitStallReached` | `PitStateTracker` | время, способ: свой бокс по SDK (измерение) или остановка на пит-лейне (вывод) | (`EntryId`, визит) | M |
| `PitStallLeft` | `PitStateTracker` | время, длительность стоянки | (`EntryId`, визит) | M |
| `PitExited` | `PitStateTracker` | время, круг, доля круга | (`EntryId`, визит) | M |
| `PitVisitCompleted` | `PitStateTracker` | итог: времена, пит-лейн, стоянка, потеря на участке, вид визита, качество | (`EntryId`, визит) | M |
| `RefuelObserved` | `FuelTracker` (только наша машина) | начало, конец, литры, скорость | (`EntryId`, визит) | M |
| `OwnPitServiceObserved` | экстрактор (только наша машина) | запрошенный сервис, счётчики шин, ремонт — если доступно ([03](03-SDK-CAPABILITY-MATRIX.md)) | (`EntryId`, визит) | M (поля — BLOCKED до живой проверки) |
| `RaceFlagChanged` | экстрактор | старые/новые флаги сессии, фаза | (`SessionTime`, флаги) | M |
| `CarFlagChanged` | экстрактор | флаги машины (чёрный, ремонт, дисквалификация), если доступны | (`EntryId`, `SessionTime`) | A |
| `TelemetryGapDetected` | сервис, роутер, канал | от, до, причина, число потерянных событий | (причина, от) | M |
| `ResultsSnapshotObserved` | экстрактор (SessionInfo) | по участникам: кругов, последний и лучший круг, позиция | (версия SessionInfo) | M |
| `ManualObservationAdded` | UI → команда | `ObservationId`, визит, отметки PW-01…PW-10, заметка | `ObservationId` | M |
| `ManualObservationCorrected` | UI | `ObservationId`, новые отметки | (`ObservationId`, `Seq`) | M |
| `ManualObservationRetracted` / `Reinstated` | UI | `ObservationId` | (`ObservationId`, `Seq`) | M |
| `OwnEntryAssigned` | роутер / UI | `EntryId`, источник: Auto, User | `Seq` | M |
| `WatchlistChanged` | UI | `EntryId`, вкл/выкл | `Seq` | M |
| `StrategySnapshotRecorded` | стратегия | сжатая сводка прогноза (на каждый наш круг и при значимом изменении) | (`SessionTime`) | A |

## 5. Извлечение событий (расширения движков)

Извлечение — часть `SnapshotBuilder.Build`, после обновления движков, на каждом кадре (проверки дешёвые: 64 слота). Время события берётся из интерполяции по точкам хронометража (`RaceTimingTracker`), а не из момента обнаружения.

| Компонент | Изменение | Решение |
|---|---|---|
| `RaceEventBuffer` (новый) | массив `RaceEventDraft` на 256 событий на кадр, очищается в начале `Build`, вычитывается `TelemetryService` после `Build` | переполнение буфера кадра → счётчик и `TelemetryGapDetected{ChannelOverflow}` |
| `PitStateTracker` | EXTEND: номер визита и время начала визита; переходы пишутся в буфер (`Update(..., RaceEventBuffer? events)`); вид визита по существующей классификации | события только на переходах, без аллокаций |
| `RaceTimingTracker` | EXTEND: при пересечении целого круга — время пересечения через `TryTimeAt(idx, lap)`; при выезде с пит-лейна — эталон участка через `TryCleanPassSeconds` ([07 §4.3](07-STRATEGY-MATHEMATICS.md)) | без новой истории: хватает двух кругов |
| Ожидающий круг | `LapCompleted` выпускается, когда обновилось `CarIdxLastLapTime`, либо через 3 с после пересечения, либо на следующем пересечении | источник времени круга записывается в событие (TEL-02: обновление определяется сравнением с прошлым значением `CarIdxLastLapTime`; если два круга подряд побитово равны, второй выпускается по таймауту с `CrossingDelta`. Позднее значение SDK для уже выпущенного круга его не переписывает — повышение источника делают редьюсеры, 07 §2.3) |
| `FuelTracker` | EXTEND: завершённая заправка как `RefuelObservation` (отдельно от `TakeNewRefuelMeasurement`, который уже потребляет `SnapshotBuilder`) | только наша машина |
| `SnapshotBuilder.ApplyIdentityChanges` | EXTEND: `EntryRegistered`, `EntryIdentityChanged`, `DriverChanged` | существующая логика переназначения `CarIdx` переиспользуется |
| Флаги и сессия | EXTEND: `RaceFlagChanged`, `RaceSessionStarted/Ended`, `ResultsSnapshotObserved` при новой версии SessionInfo (не чаще раза в 10 с) | |
| Режим реплея | `ReplayMode` = NotReplay, LiveEdge, Replay — по переменным реплея ([03](03-SDK-CAPABILITY-MATRIX.md)) | порог «живого края» — BLOCKED до живой проверки |
| `LiveRaceSample` (новый) | сводка на тяжёлом такте: прогресс, пит-лейн, поверхность, последние/лучшие круги, позиции, отрывы и интервалы, время/круги до конца, флаги, свежесть | неизменяемый объект в `Volatile`-слоте; стратегия не вызывает движки потока телеметрии |
| `BuildOptions.EmitRaceEvents` | новый флаг | `true`, когда работает `RaceControlHost`; у индексатора — свой экземпляр `SnapshotBuilder` |

`TelemetryService` сам добавляет в канал события разрывов: переход свежести Fresh→Stale/Lost и обратно, переподключение, `gap`-записи файла, перемотка вперёд без прогона кадров, смена источника.

## 6. История: проекции, ручные отметки, отмена

### 6.1. Состояние

```csharp
public sealed record RaceHistoryState(
    TimelineInfo Timeline, long LastSeq, double LastSessionTime,
    ImmutableArray<EntryHistory> Entries,              // индекс = EntryId
    ImmutableArray<DriverRecord> Drivers,              // индекс = DriverId
    ImmutableList<FlagPeriod> FlagPeriods,
    ImmutableList<GapPeriod> Gaps,
    ImmutableDictionary<Guid, ManualObservation> Observations,
    int? OwnEntryId, ImmutableHashSet<int> Watchlist);

public sealed record EntryHistory(
    int EntryId, EntryIdentity Identity, EntryStatus Status,
    ImmutableList<LapRecord> Laps, ImmutableList<PitVisit> Visits,
    ImmutableList<StintRecord> Stints, ImmutableList<DriverSpell> DriverSpells,
    TireHistory Tires, HistoryCoverage Coverage);
```

Сущности и поля — [06 §5](06-DATA-MODEL-AND-STORAGE.md).

### 6.2. Редьюсеры

- `static RaceHistoryState Apply(RaceHistoryState s, in RaceEvent e)` — чистая детерминированная функция, без времени системы, случайности и IO.
- Стинт выводится из визитов: стинт k — от выезда после визита k−1 (или старта, или подключения) до въезда визита k.
- Шины выводятся из отметок по визитам: исход смены по визиту = `Changed{FL,FR,RL,RR}`, `NotChanged` (подтверждено), `PossiblyChanged` (только «поднимали»), `Unknown` (не наблюдался). Возраст колеса — диапазон: если после последней известной смены был визит `Unknown` или `PossiblyChanged`, возраст = [кругов с того визита; кругов с последней известной смены] ([07 §5.4](07-STRATEGY-MATHEMATICS.md)).
  - Уточнение реализации INT-02 (2026-12-06): диапазон возраста шин — зона HIST-02. Пока его нет, ячейку LT-26 считает `RaceControlComposer.TireAge` по `WheelAgeBasis` истории: значение строки — охват четырёх колёс, одно неизвестное колесо даёт «?»; центр — нижняя граница; сила `Strong` для точного значения, `Medium` для ограниченного диапазона, `Weak` для открытого «≥ n». Основа шин, полученная до разрыва истории, свежесть пока не понижает. Это временно: после HIST-02 компоновщик берёт диапазон из истории и формулу не дублирует (INT-02-f1, [14](14-IMPLEMENTATION-BACKLOG.md)).
- Повторное событие с тем же естественным ключом не меняет состояние (`LapCompleted` с источником лучше прежнего заменяет время круга — порядок источников в [07 §2.3](07-STRATEGY-MATHEMATICS.md)).

### 6.3. Ручные отметки и отмена

1. UI отправляет команду (`AddObservation`, `CorrectObservation`, `RetractObservation`, `ReinstateObservation`, `SetOwnEntry`, `SetWatch`) в очередь команд (1024, только UI-поток пишет).
2. Поток истории превращает команду в событие, присваивает `Seq`, применяет редьюсер и сразу сбрасывает журнал на диск ([06 §7](06-DATA-MODEL-AND-STORAGE.md)): ручной ввод не теряется при сбое.
3. Отмена и повтор — стек в UI. Отмена = обратное событие (`Retracted` для `Added`, `Corrected` со старыми отметками для `Corrected`). События не удаляются.
4. Пересчёт: проекция участника выводится заново, затем стратегия получает новый `HistoryVersion`.

## 7. Очереди, последовательности, идемпотентность, разрывы

### 7.1. Канал событий

- SPSC-кольцо на 8192 элемента, без блокировок. Писатель — поток телеметрии, читатель — поток истории. Элемент — структура фиксированного размера: заголовок + объединение полезных нагрузок (строки SessionInfo передаются ссылкой на неизменяемый объект идентичности, создаваемый только при смене версии SessionInfo).
- Запись: `TryWrite`. При полном кольце событие **не** ждёт: увеличивается счётчик потерь, запоминаются первый и последний `ExtractorSeq` и `SessionTime`. Когда место появится (нужно ≥ 2 слота), первым пишется `TelemetryGapDetected{ChannelOverflow, from, to, dropped}`.
- Читатель ждёт `AutoResetEvent` с таймаутом 250 мс (тот же цикл обслуживает команды, сброс журнала и чекпоинты).
- Читатель проверяет непрерывность `ExtractorSeq`: скачок без маркера = разрыв (защита от ошибки писателя).
- Уточнения реализации TEL-01 (2026-12-06, DL-021):
  - `ExtractorSeq` маркера равен `ToExtractorSeq` закрываемого разрыва; новый номер маркер не получает. Правило непрерывности читателя: у данных `seq == expected`, у маркера `From == expected` и `seq == To`.
  - Правило «≥ 2 свободных слота» действует в `TryWrite`. `AccountDropped` и `BeginGeneration` пишут маркер открытого разрыва сразу, если свободен хотя бы 1 слот: границы маркера точные, а следующий не поместившийся черновик открывает новый разрыв.
  - `TryTakeFinalGap` отдаёт по одному разрыву за вызов, старший первым; читатель вызывает его, пока не вернёт `false`. Несколько разрывов бывает, только если поколение сменилось при полном кольце до `Complete`.
  - `Complete` окончателен: потом `TryWrite` возвращает `false`, черновик получает номер и учитывается в `DroppedTotal`, но не доставляется.
  - Ёмкость — степень двойки, не меньше 2. Внутренний счётчик 64-битный; в контракте `ExtractorSeq` — `uint`, после 2³²−1 номеров штамп переполняется, границы разрывов обрезаются до `uint.MaxValue`, а число потерь остаётся точным (`u64`). При 1000 событий/с это около 50 суток.

### 7.2. Нумерация

- `ExtractorSeq` — монотонный в процессе, только для обнаружения потерь.
- `Seq` — назначается потоком истории при применении; непрерывен в линии времени; им адресуются чекпоинты и журнал.

### 7.3. Идемпотентность

- Естественные ключи — в каталоге §4.2. Дубликат (повторное извлечение после переподключения, сверка после разрыва) не применяется и не пишется в журнал, только считается.
- `ResultsSnapshotObserved` не создаёт круги задним числом: он сверяет счётчики и помечает недостающие круги как «пропущены, время неизвестно» (`Backfilled`).
- Реализация HIST-01 (контракты v1, DL-021). Набора применённых естественных ключей в состоянии нет, поэтому дубликат распознаётся по проекции:
  - событие с `0 < Seq ≤ LastSeq` — дубликат; дубликат не расходует `Seq`;
  - `DriverChanged` — дубликат, если новый пилот уже текущий и событие не добавляет привязку к визиту;
  - `EntryRegistered` с известным ключом в другом `CarIdx` переносит запись в этот слот (R-07), а не считается дубликатом;
  - `ResultsSnapshotObserved` считается дубликатом, только если ничего не меняет.
- Уточнение реализации HIST-01-f1 (2026-12-06, DL-021, DL-025):
  - `BackfilledLaps` монотонен по участнику: это число дыр до самого дальнего уже сверенного круга. Строка снимка, которая уменьшила бы его (устаревший снимок v5 после v6, повтор после разрыва), ничего не меняет. Уменьшается счётчик только тогда, когда круг, засчитанный пропущенным, всё же приходит (`LapCompleted`): на 1.
  - `SessionInfoVersion` не сравнивается глобально: после перезапуска iRacing она начинается заново ([06 §14.4](06-DATA-MODEL-AND-STORAGE.md)), и проверка версии отбросила бы все новые снимки.
  - `LateJoin`, узнанный после сверки, обнуляет `BackfilledLaps` для новой базы; следующий снимок пересчитывает пропуски от неё.
  - Остаток: хвост снимка выше последнего увиденного круга, который при первой сверке ещё мог быть в пути (разрыва не было), не запоминается — в контрактах v1 нет поля для `LapsComplete` по участнику. Повтор такого снимка после следующего разрыва или более старый снимок засчитывают этот хвост пропущенным. Счёт при этом идёт к истинному числу кругов и не завышает его. Закрывается полем `ResultsLapsComplete` в CORE-02; до этого тест SKIPPED ([DL-025](DECISION_LOG_RACE_CONTROL.md)).
  - Флаги пит-лейна круга (`PitIn`, `PitOut`) берутся только из части окна круга после последнего разрыва внутри него (`GapReducer.ObservedFrom`): пит-переход до разрыва относится к кругу, потерянному в разрыве. Сейчас это действует для любого разрыва, кроме `LateJoin`, поэтому наблюдённый перед коротким разрывом въезд теряется во флагах круга; исправляет доработка HIST-01-f2 ([14](14-IMPLEMENTATION-BACKLOG.md)).
  - Разрыв `ProcessRestart` до конца гонки делит открытое: визит до разрыва — «конец неизвестен», стинт до разрыва — `PartialEnd`, с конца разрыва открывается стинт `PartialStart`; его начальный круг — первый увиденный после разрыва минус 1, текущий пилот сохраняется, период пилота не делится. Разрывы других причин стинт только помечают `Gap`, не деля его; деление при разрыве не короче `Λ_min` — HIST-01-f2.

### 7.4. Что гарантируется и что нет

| Гарантия | Есть |
|---|---|
| Каждая потеря событий имеет маркер разрыва с границами | да |
| Проекции знают покрытие истории по каждому участнику | да |
| UI показывает разрывы на оси времени и в качестве строки | да |
| Порядок событий одного участника сохраняется | да |
| Все события доставлены | **нет** — при переполнении, паузе сима, реплее, сбое процесса данные теряются, но это видно |

### 7.5. Пограничные случаи потерь (поправка C, 2026-12-06)

Модель §7.1 (ограниченное кольцо, SPSC, телеметрия никогда не ждёт) сохраняется. Ниже — что обязано выполняться на границах. Проверки — T-CHAN-05…08 и SC-23 ([12 §4](12-TEST-PLAN.md)).

| Случай | Требование |
|---|---|
| Переполнение `RaceEventBuffer` внутри одного кадра | лишние события кадра не теряются молча: счётчик и границы `ExtractorSeq` попадают в тот же накопленный разрыв, что и переполнение канала |
| Переполнение исторической очереди (канал полон долго) | один накопленный разрыв с минимальным и максимальным `ExtractorSeq` и `SessionTime`; число потерь не насыщается и не переполняется (`u64`) |
| Закрытие источника при незаписанном маркере | при `Complete` писатель отдаёт накопленный разрыв читателю в обход кольца (поле «последний разрыв» в состоянии канала); читатель применяет его до завершения линии |
| Штатное завершение (`Dispose`) | поток истории дочитывает канал, применяет накопленный разрыв и, если запись включена, сбрасывает его в журнал. Если сброс не успел за бюджет, линия помечается `Incomplete` с причиной — в состоянии истории и в манифесте |
| Смена поколения источника при накопленном разрыве | разрыв закрывается в **старом** поколении до первого события нового; события нового поколения не попадают в старую линию |
| Конец гонки после переполнения | `TelemetryGapDetected` применяется раньше `RaceSessionEnded`; покрытие участников помечает конец как неполный |
| Отмена рабочего потока | отмена не теряет применённые события: текущий пакет журнала либо записан целиком, либо не записан ([06 §7](06-DATA-MODEL-AND-STORAGE.md)); при следующем запуске — разрыв `ProcessRestart` |
| Переподключение после потерь | `ExtractorSeq` продолжает расти в процессе; `Seq` линии не переиспользуется и не имеет дыр; дубликаты после сверки отсекаются естественным ключом (§7.3) |

Телеметрия ради доставки не блокируется никогда. Гарантия — не доставка каждого события, а то, что каждая потеря видна.

## 8. Стратегический движок и публикация

| Аспект | Решение |
|---|---|
| Триггеры | новый `HistoryVersion` с событием значимых видов (круг, пит, ручная отметка, флаг, смена пилота), тик 1 Гц для времени до конца, изменение допущений What-If |
| Частота | debounce 250 мс, минимум 1 с между расчётами; во время перемотки — только после завершения |
| Отмена | новый триггер отменяет текущий расчёт (`CancellationToken` проверяется между участниками) |
| Входы | `RaceHistoryState` (ссылка), `LiveRaceSample`, `FuelTelemetry` нашей машины, допущения пользователя, правила окончания гонки |
| Выход | `StrategySnapshot` (неизменяемый): по участникам — чистая позиция, остановки, окно пита, модель темпа, прогноз финиша (A); алерты; объяснения (сравнение с прошлым снимком) |
| Ошибка | остаётся прошлый снимок с пометкой «устарел», ошибка в журнал приложения с ограничением частоты |

Компоновщик (4 Гц) собирает `RaceControlFrame` из последних `LiveRaceSample`, `RaceHistoryState`, `StrategySnapshot`: строки таблицы (`RowModel` по `EntryId`), сводку, карточки очереди наблюдений, алерты. UI применяет разницу к стабильным view-моделям строк по `EntryId`, поэтому выделение и прокрутка сохраняются.

## 9. Пространства истории и перемотка

### 9.1. Политика хранения

| Пространство | В памяти | На диске | Где |
|---|---|---|---|
| Live | да | если `HistoryRecording = LiveRaces` | `%AppData%\ApexHUD\racecontrol\live\` ([06 §2](06-DATA-MODEL-AND-STORAGE.md)) |
| FilePlayback | да | кэш индекса записи, удаляемый | `…\racecontrol\cache\playback\<RecordingGroupId>\` |
| IracingReplay | да | нет | — |
| Simulation | да | нет (тесты — временная папка) | — |
| Demo | да | нет | — |

Линии времени разных пространств никогда не сливаются, события разных `SourceGeneration` не смешиваются.

### 9.2. Воспроизведение записи (этап Hardening)

1. **Группа частей.** `RecordingGroupSource : ITelemetrySource` последовательно читает части `session-…ahtel`, `_2`, `_3` … как одну запись. В `.ahtel.json` добавляются `RecordingId` (GUID) и `Segment`. Для старых записей группа выводится по имени, номеру части и непрерывности «сырых» секунд (рекордер считает их одним `Stopwatch` через все части). Формат кадров не меняется.
2. **Горизонт.** `H` — самое позднее время, до которого события записи уже получены последовательным проходом. Журнал записи (кэш) хранит события ≤ H.
3. **Просмотр.** Состояние истории на позиции T = ближайший чекпоинт ≤ T + свёртка событий журнала (чекпоинт, T]. Будущих данных после перемотки назад нет по построению.
4. **Пока T ≤ H**, события, которые экстрактор выдаёт при проигрывании, в историю не идут: истина — журнал последовательного прохода (после сброса `SnapshotBuilder` в начале части движки «холодные»). В отладочном режиме эти события сравниваются с журналом.
5. **Когда T > H**, события добавляются, H растёт.
6. **Перемотка назад:** как сейчас — сброс `SnapshotBuilder` и прогон кадров от начала **части**, содержащей T (не всей записи); `PlaybackEpoch++`. Живые колонки помечаются «прогрев» до первого полного круга. История — из журнала, точная.
7. **Перемотка вперёд за H:** кадры от H до T прогоняются без темпа (как `PlaybackSeek.Advance`), события пишутся.
8. **Петля:** `PlaybackEpoch++`, просмотр сбрасывается на T = 0, журнал сохраняется.
9. **Индексатор** (быстрее реального времени): фоновая задача с отдельным экземпляром `SnapshotBuilder`, экстрактором, редьюсерами и журналом; темп не ограничен; прогресс в UI; отмена. Побочные эффекты отключены: `LearnRefuelRate = false`, `LearnTrackMap = false`, без записи в `RefuelRateStore`. Бюджет скорости — B-15 в [11 §2](11-PERFORMANCE-ARCHITECTURE.md).

### 9.3. Проверка детерминизма

Независимый тест ([12](12-TEST-PLAN.md)): канонический хеш проекций после (а) последовательного прогона до T, (б) прогона до T2 > T и перемотки назад к T, (в) прогона до T3 < T и перемотки вперёд к T. Все три хеша равны. Хеш считается по канонической сериализации состояния, а не по коду редьюсеров.

### 9.4. Реплей iRacing

- Кадр живой, если реплей не идёт или идёт на «живом краю» (порог по кадрам до конца реплея — BLOCKED до живой проверки, [03](03-SDK-CAPABILITY-MATRIX.md)). До LV-01 реализация TEL-02 строже: живым считается только кадр без реплея (`IsReplayPlaying = 0`); `LiveEdge` сообщается, только если задан порог, и живым не считается (запасной путь [03 §4](03-SDK-CAPABILITY-MATRIX.md)).
- Остальные кадры уходят в пространство `IracingReplay`: своя линия времени в памяти, чекпоинты каждые 2 минуты времени сессии, скачок назад — восстановление чекпоинта, скачок вперёд — разрыв.
- Живая линия времени получает `TelemetryGapDetected{ReplayNotLive}` на всё время просмотра реплея.

## 10. Интеграция в приложение

| Точка | Изменение | Единственный владелец этапа |
|---|---|---|
| `App.xaml.cs` | создать `RaceControlHost` после `TelemetryService`; открыть окно из Hub, трея и горячей клавиши; в `CleanShutdown` после остановки телеметрии — `RaceControlHost.Dispose()` (дочитать канал, сбросить журнал, финальный чекпоинт, ≤ 5 с) | интеграционный агент ([13](13-WORKFLOW-DAG.md)) |
| `TelemetryService.cs` | канал событий, `ConnectionId`, `PlaybackEpoch`, события разрывов, слот `LiveRaceSample`, группа частей записи | агент Telemetry Integration |
| `SnapshotBuilder.cs` | буфер событий, вызовы расширенных движков, идентичность, флаги, `LiveRaceSample` | агент Telemetry Integration |
| `AppSettings` / `SettingsPersistence` | раздел `RaceControl` (поля — [04 §10](04-PRODUCT-REQUIREMENTS.md)); `CurrentSchemaVersion` 3 → 4; миграция только добавляет значения по умолчанию; `Sanitize` ограничивает диапазоны; `ResetToDefault` не трогает `RaceControl.Window` | интеграционный агент |
| `TelemetryConfig.FromSettings` | `EmitRaceEvents` | агент Telemetry Integration |
| `HubWindow` | кнопка «Race Control», строка состояния записи истории | агент WPF UI |
| Горячие клавиши | новая команда «Открыть Race Control» (по умолчанию не назначена) | интеграционный агент |

Оверлеи не меняются. Race Control не является `MainWindow`; `ShutdownMode = OnExplicitShutdown` уже есть, поэтому закрытие окна не завершает приложение.

## 11. Окна и DPI

### 11.1. Окно Race Control

- Обычное окно WPF: в панели задач, активируется, `Topmost = false`, без `WS_EX_TRANSPARENT`, `WS_EX_LAYERED` и `WS_EX_NOACTIVATE`. Владельца нет (сворачивание Hub его не сворачивает).
- Состояния: обычное, развёрнутое, полноэкранное без рамки (F11: `WindowStyle = None`, границы = `Bounds` монитора, не рабочая область). Выход из полноэкранного — F11 или Esc.
- Положение хранится как: `DeviceName` монитора, границы в DIP, состояние, флаг полноэкранного режима. Восстановление: монитор по `DeviceName`, если его нет — основной; границы обрезаются по рабочей области; окно не может оказаться вне экранов.
- Выбор монитора — в меню окна («Переместить на монитор…»).
- Закрытие — обычное закрытие окна. `RaceControlHost` продолжает вести историю по правилу [04 §10](04-PRODUCT-REQUIREMENTS.md); ApexHUD продолжает работать всегда.

### 11.2. DPI: анализ

Факт: в репозитории нет `app.manifest`, нет настроек DPI в `.csproj` и нет вызовов `SetProcessDpiAwareness*` ([01](01-PHASE2-INTEGRATION.md)). Процесс работает в режиме WPF по умолчанию. По чтению кода это system-aware, но **это вывод, а не проверка**: первым шагом задачи DPI-01 режим проверяется во время выполнения (`GetAwarenessFromDpiAwarenessContext(GetThreadDpiAwarenessContext())`).

| Режим | Race Control | Оверлеи | Риск |
|---|---|---|---|
| System-aware (сейчас, по выводу) | на мониторе с другим масштабом DWM растягивает картинку — размыто | работают как сейчас; один коэффициент на все мониторы (приближение) | только качество картинки |
| PerMonitorV2 для всего процесса | чётко на любом мониторе | WPF сам масштабирует окна при смене DPI; `Forms.Screen.Bounds`, `GetCursorPos` и сохранённые координаты начинают значить другое | оверлеи могут сместиться или поменять размер; нужна миграция положения |
| PMv2 только для окна Race Control | — | — | WPF выбирает поведение DPI на уровне процесса; смешанный режим окон WPF не поддерживает — **отклонено** |
| Отдельный процесс для Race Control | — | — | второй читатель SDK и сложная связь — **отклонено** |

### 11.3. DPI: план

1. **MVP:** режим не меняется. Race Control пользуется только DIP-API WPF и `VisualTreeHelper.GetDpi`; на мониторе с другим масштабом может быть размыт — это записано в ограничения ([16](16-RISKS-AND-LIMITATIONS.md)).
2. **Hardening, DPI-01 (spike):** настройка `PerMonitorDpi` (по умолчанию выкл., применяется после перезапуска). `SetProcessDpiAwarenessContext(PER_MONITOR_AWARE_V2)` вызывается в собственном `Main` до создания `Application` и любого HWND. Позиционирование оверлеев переводится на DPI монитора (`MonitorFromPoint` + `GetDpiForMonitor`). Сохранённые позиции мигрируют в «монитор + DIP относительно монитора».
3. **Матрица проверки** до смены значения по умолчанию: 1080p/100 %, 1440p/125 %, 4K/150 % и 200 %, ультраширокий 3440×1440, смешанные пары мониторов, перенос окна между мониторами, отключение монитора; оверлеи не смещаются больше чем на 1 DIP; визуальные снимки ([12](12-TEST-PLAN.md)).
4. **Безопасный режим:** если вызов не удался или пользователь выключил настройку, всё работает как сейчас (system-aware).

## 12. Контракты и раскладка кода

```
Core/RaceControl/
  Contracts/   RaceEvent.cs, RaceEventKind.cs, Payloads.cs, Identity.cs (HistorySpace, RaceKey, EntryKey…),
               ValueOrigin.cs (+ Freshness), RaceEventBuffer.cs, IRaceEventChannel.cs, Views.cs,
               LiveRaceSample.cs, Commands.cs, HistoryState.cs (RaceHistoryState и сущности),
               StrategySnapshot.cs, RaceControlFrame.cs (+ RowModel);
               Persistence.cs (MVP, поправка A; расширяется в Hardening);
               Advanced: AdvancedStrategy.cs; Hardening: Playback.cs
  Extraction/  RaceEventChannel.cs, PendingLapTable.cs, ReplayModeDetector.cs, RaceEventExtractor.cs,
               LiveRaceSampleBuilder.cs
  History/     Reducers/*.cs, CanonicalHash.cs, TimelineRouter.cs, HistoryEngine.cs
  Storage/     Crc32.cs, JournalFormat.cs, EventCodec.cs, JournalWriter.cs, JournalReader.cs,
               Checkpoints.cs, RaceManifest.cs, Recovery.cs, RaceArchive.cs, Retention.cs,
               RaceExport.cs, RaceExportAnonymizer.cs
  Strategy/    PaceModel.cs, PaceTrend.cs, PositionModel.cs, NetPositionModel.cs, StopsModel.cs,
               PitLossModel.cs, PitAnomaly.cs, FinishModel.cs, WhatIf.cs, RejoinModel.cs,
               UndercutModel.cs, Explanations.cs, Alerts.cs, StrategyEngine.cs
  Composition/ RaceControlComposer.cs, ObservationQueue.cs, OriginMapping.cs, SeriesDecimator.cs
  Replay/      PlaybackTimeline.cs, RecordingIndexer.cs
  ComplianceText.cs, RaceControlHost.cs
Core/Telemetry/Replay/RecordingGroupSource.cs
Windows/RaceControl/  RaceControlWindow.xaml(.cs), RaceControlWindowLauncher.cs, WindowPlacement.cs,
               Shell/*, Views/<Раздел>/* (view и view-model рядом), Controls/TimingGrid/*,
               Controls/Charts/*, Help/*
tests/ApexHUD.Tests/RaceControl/<Область>/…   tests/ApexHUD.Tests/Compliance/…   tests/ApexHUD.CrashHelper/
```

Все типы, через которые общаются потоки (события, состояние истории, снимок стратегии, кадр), лежат в `Contracts/` и меняются только задачами CORE. Так задачи разных потоков работают параллельно против замороженных форм. Файлы по задачам — [workflow.json](workflow.json), порядок — [13](13-WORKFLOW-DAG.md).

Ключевые интерфейсы:

```csharp
public interface IRaceEventChannel            // писатель — поток телеметрии, читатель — поток истории
{
    bool TryWrite(in RaceEventDraft draft);   // никогда не блокирует; ставит ExtractorSeq
    void AccountDropped(int count, double fromSessionTime, double toSessionTime); // переполнение буфера кадра (§7.5)
    void BeginGeneration(long sourceGeneration); // закрывает накопленный разрыв в старом поколении (§7.5)
    void Complete();                          // накопленный разрыв отдаётся в обход кольца (§7.5)
    int Drain(Span<RaceEventDraft> into);     // только поток истории
    bool TryTakeFinalGap(out AccumulatedGap gap);
    WaitHandle DataAvailable { get; }
    ulong DroppedTotal { get; }               // u64 (поправка C)
    RaceEventChannelState State { get; }      // точная форма — Core/RaceControl/Contracts/IRaceEventChannel.cs (CORE-01)
}

public interface IHistoryView                 // для стратегии, компоновщика, UI
{
    RaceHistoryState Current { get; }         // Volatile.Read
    long Version { get; }
    event Action<long>? VersionChanged;       // вызывается в потоке истории; подписчики только ставят флаг
}

public interface IRaceCommandSink             // для UI
{
    bool TryEnqueue(RaceCommand command);     // false → UI показывает ошибку, ничего не применено
}

public interface IStrategyView
{
    StrategySnapshot? Current { get; }
}
```

## 13. Отказы и деградация

| Отказ | Поведение |
|---|---|
| Исключение в потоке истории | `RaceControlHost` ловит, пишет в лог, показывает «история остановлена», перезапускает поток с разрывом; оверлеи не затронуты |
| Ошибка диска или нет места | журнал переходит в режим «только память», алерт, запись возобновляется после освобождения места новым сегментом |
| Исключение стратегии | прошлый снимок с пометкой «устарел» |
| Исключение в UI-панели | панель скрывает содержимое на 5 с (как `SafeUpdate`), остальное работает |
| Переполнение канала | маркер разрыва ([§7.1](#71-канал-событий)), алерт качества данных |
| Сбой процесса | восстановление при старте ([06 §8](06-DATA-MODEL-AND-STORAGE.md)) |
