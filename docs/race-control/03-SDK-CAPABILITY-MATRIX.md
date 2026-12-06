# 03. Матрица возможностей SDK и происхождение данных

Статус: **ПЛАН**. Публичные источники проверены 2026-12-05.
- Ни одна строка не проверена на живом iRacing.
- Всё, что требует живой проверки, помечено LV-xx и имеет статус **BLOCKED** ([§4](#4-живые-проверки-lv)).
- Источники в квадратных скобках расшифрованы в [§6](#6-источники).

## 1. Главные ограничения

1. **Топливо, повреждения, настройки и смены шин соперников SDK не отдаёт.** Переменных `CarIdx*` для них нет [V1]. iRacing сам пишет, что приборные панели соперников синтезируются, а реальные данные есть только для своей машины [R26a].
   - Поэтому нет литров у соперников и нет автоматического подтверждения смены их шин.
   - Есть только окна по стинтам ([07 §5.2](07-STRATEGY-MATHEMATICS.md)) и ручные отметки ([04 §6](04-PRODUCT-REQUIREMENTS.md)).
2. **В `.ibt` нет массивов `CarIdx*`** — это документировано [A15][H]. Там только своя машина. Анализ соперников по `.ibt` невозможен.
3. **`.ahtel` (запись ApexHUD) хранит весь живой буфер SDK и SessionInfo.** Соперники в ней есть ровно в том объёме, в каком их отдавал живой SDK, кроме кадров, потерянных при переполнении очереди (записи `gap`).
4. **Данные своей машины при просмотре в роли crew или спектатора не гарантированы** (LV-02). Сообщество сообщает, что топливо видно только пилоту [RL].

## 2. Происхождение и свежесть

### 2.1. Два независимых свойства

У каждого значения Race Control два независимых свойства: **происхождение** (как получено) и **свежесть** (насколько актуально). Оценка может быть свежей, измерение — устаревшим. Интерфейс показывает оба ([09](09-DESIGN-SYSTEM.md)).

```csharp
public enum ValueOrigin : byte
{
    Unknown = 0,        // значения нет; показывается «—» или «?», никогда 0
    Measured,           // прямое значение SDK: FuelLevel, CarIdxLastLapTime, CarIdxOnPitRoad
    Observed,           // событие, выведенное из измерений по правилу: стоянка соперника, визит, смена пилота
    Computed,           // детерминированная функция измерений и наблюдений: отрыв в той же точке, потеря на пите
    Estimated,          // модель с допущениями по прошлому: вместимость стинта, остановки соперника
    Predicted,          // оценка будущего: окно пита, прогноз финиша, выезд из боксов
    Manual,             // отметка человека (Pit Wall)
    UserAssumption      // параметр, заданный пользователем: правило сервиса, лишний круг, поправка темпа
}

public enum Freshness : byte { Fresh = 0, Aging, Stale, Lost }
```

### 2.2. Правила свежести

| Свежесть | Значение | Правило |
|---|---|---|
| `Fresh` | значение отражает текущее состояние | источник в состоянии `DataFreshness.Fresh`, и значение обновлялось в своём ожидаемом ритме |
| `Aging` | источник жив, но значение давно не обновлялось | возраст больше двух ожидаемых интервалов (см. ниже) |
| `Stale` | последнее известное значение | у источника `DataFreshness.Stale` (нет кадров ≥ 0.5 с, `StaleAfterSeconds`), машина `NotInWorld`, или значение получено до разрыва истории |
| `Lost` | значение больше не поддерживается | у источника `DataFreshness.Lost`, или участник покинул сессию |

Ожидаемый ритм значения:
- кадровые значения — 1/60 с;
- значения по кругу — 1.5 × темп участника;
- значения SessionInfo — ритм не документирован (LV-11); по умолчанию 30 с, после проверки — уточнить.

Ручные отметки и допущения не стареют: их свежесть всегда `Fresh`, но у них есть время создания.

### 2.3. Соответствие типам фазы 2

| Фаза 2 | Race Control |
|---|---|
| `DataFreshness.Fresh / Stale / Lost` (снимок) | `Freshness.Fresh / Stale / Lost` |
| `TimingQuality.Measured` (по позициям машин) | `Computed`, `Fresh` |
| `TimingQuality.Estimated` (F2Time, EstTime, модель) | `Estimated`, `Fresh` |
| `TimingQuality.Stale` | происхождение прошлого значения, `Stale` |
| `TimingQuality.Unavailable` | `Unknown`; свежесть `Fresh` (уточнение реализации INT-02, 2026-12-06) |
| `RelativeGapSource.OwnLap`, `SameClassPass` | `Computed` |
| `RelativeGapSource.ClassReference` | `Estimated` |
| `RelativeGapSource.ScaledClassReference`, `Distance` | `Estimated` — грубые производные эталона класса, не лучше `ClassReference` (уточнение реализации INT-02, 2026-12-06) |
| `FuelConfidence.Good / Low / Estimate / None` | `Computed` (Good, Low), `Estimated` (Estimate), `Unknown` (None); уровень уверенности сохраняется как подсказка |

Флаги качества события (`EventQuality`: `Interpolated`, `AfterGap`, `Backfilled`, `Inferred`, `Partial`) — третье, событийное измерение ([05 §4.1](05-SYSTEM-ARCHITECTURE.md)). Они не заменяют происхождение.

## 3. Матрица

Обозначения доступности:
- ✔ — есть (документировано);
- ◐ — есть с оговоркой;
- ✖ — нет;
- ? — неизвестно, нужна живая проверка.

Колонки «Ист.»: T — телеметрия (60 Гц, тройная буферизация [H]); Y — SessionInfo (YAML, обновляется по `sessionInfoUpdate`). Колонка «Спект.» — клиент crew или спектатора.

### 3.1. Доступность

| ID | Показатель | Переменные | Ист. | Ед. | Своя | Спект. | Соперники | Реплей iRacing | `.ibt` | `.ahtel` |
|---|---|---|---|---|---|---|---|---|---|---|
| SDK-01 | Время сессии | `SessionTime`, `SessionTick`, `SessionNum` | T | с / — | ✔ | ✔ | — | ◐ время реплея [RO] | ✔ | ✔ |
| SDK-02 | Состояние и конец гонки | `SessionState`, `SessionTimeRemain`, `SessionLapsRemainEx`, `SessionTimeTotal`, `SessionLapsTotal`; Y: `Sessions[].SessionLaps`, `SessionTime`, `SessionType` | T, Y | с, круги | ✔ | ✔ | — | ◐ | ◐ `SessionTimeRemain` да, новые — ? | ✔ |
| SDK-03 | Прогресс | `CarIdxLapCompleted`, `CarIdxLap`, `CarIdxLapDistPct` (0…1, −1 вне мира) | T | круги, доля | ✔ (+ `Lap`, `LapDistPct`) | ✔ | ✔ | ◐ следует за реплеем [RO] | своя — ✔, `CarIdx` — ✖ | ✔ |
| SDK-04 | Время круга | `CarIdxLastLapTime`, `CarIdxBestLapTime`, `CarIdxBestLapNum`; своя: `LapLastLapTime`, `LapBestLapTime`, `LapCurrentLapTime` | T | с | ✔ | ✔ | ✔ | ◐ | своя — ✔ | ✔ |
| SDK-05 | Отрыв и интервал | `CarIdxF2Time` (в гонке — от лидера, на пересечении), `CarIdxEstTime` (оценка до точки круга) | T | с | ✔ | ✔ | ✔ | ◐ | ✖ | ✔ |
| SDK-06 | Позиции | `CarIdxPosition`, `CarIdxClassPosition`; Y: `ResultsPositions[].Position` (с 1), `ClassPosition` (в образце — **с 0**) [MS] | T, Y | — | ✔ | ✔ | ✔ | ◐ | своя: `PlayerCarPosition` | ✔ |
| SDK-07 | Пит-лейн и бокс | `CarIdxOnPitRoad`, `CarIdxTrackSurface` (−1 NotInWorld, 0 OffTrack, 1 InPitStall, 2 ApproachingPits, 3 OnTrack); своя: `OnPitRoad`, `PlayerCarInPitStall` | T | — | ✔ | ✔ | ✔ | ◐ [RO] | своя — ✔ | ✔ |
| SDK-08 | Стоянка | нет прямой переменной; выводится из `InPitStall` + неизменной доли круга (`PitStateTracker`) | T | с | ✔ (+ `PitstopActive`) | ✔ | ◐ вывод | ◐ | своя — ✔ | ✔ |
| SDK-09 | Время сервиса | `PitstopActive`, `PlayerCarPitSvStatus` | T | с | ✔ | ? LV-02 | ✖ | ? | ✔ | ✔ |
| SDK-10 | Смена пилота | Y: `Drivers[].UserName`, `UserID`, `AbbrevName` в том же `CarIdx` при `TeamRacing: 1` [SJ-ctx][CC]; T: `DCDriversSoFar`, `DCLapStatus` (только live [A15]) | Y, T | — | ✔ | ✔ | ◐ с задержкой SessionInfo (LV-06) | ◐ | ✖ | ✔ |
| SDK-11 | Идентичность участника | Y: `TeamRacing`, `TeamID`, `TeamName`, `UserID`, `CarNumber`, `CarNumberRaw`, `CarID`, `CarClassID`, `CarIsPaceCar`, `CarIsAI`, `IsSpectator`, `MinDrivers` / `MaxDrivers`, `DCRuleSet`; T: `CarIdxClass` | Y | — | ✔ | ✔ | ✔ | ✔ | Y в конце файла [A15] | ✔ |
| SDK-12 | Топливо | `FuelLevel` (л), `FuelLevelPct`, `FuelUsePerHour` (**кг/ч**); Y: `DriverCarFuelMaxLtr`, `DriverCarMaxFuelPct`, `DriverCarFuelKgPerLtr` | T, Y | л, кг/ч | ✔ | ? LV-02 | ✖ | ? | ✔ | ✔ |
| SDK-13 | Дозаправка | рост `FuelLevel` при `PitstopActive` (`FuelTracker`); запрос: `PitSvFuel`, `dpFuelFill`, `dpFuelAddKg` | T | л, л/с | ✔ | ? LV-02 | ✖ (только длительность стоянки) | ? | ✔ | ✔ |
| SDK-14 | Свои шины | `PlayerTireCompound`, `PitSvTireCompound`, `PitSvFlags` (0x01 LF, 0x02 RF, 0x04 LR, 0x08 RR), `TireSetsUsed` / `Available`, `{LF,RF,LR,RR}TiresUsed` / `Available`, `{LF..RR}wear{L,M,R}`, `dp{LF..RR}TireChange` (тип не подтверждён) | T | — , доля | ◐ LV-03, LV-04 | ? LV-02 | — | ? | ◐ износ — да [A15] | ✔ |
| SDK-15 | Шины соперников | `CarIdxTireCompound` — **только состав**; `CarIdxQualTireCompound`, `…Locked` | T | индекс | — | ✔ | ◐ состав; смена того же состава не видна | ◐ | ✖ | ✔ |
| SDK-16 | Ремонт и повреждения | своя: `PitRepairLeft`, `PitOptRepairLeft` (только в боксе), `FastRepairUsed` / `Available`; соперники: `CarIdxFastRepairsUsed` (только при лимите быстрых ремонтов) [R21c] | T | с, шт. | ✔ | ? | ◐ только быстрые ремонты | ? | ◐ | ✔ |
| SDK-17 | Флаги | `SessionFlags` (флаги этого клиента, **не пишется на диск**), `CarIdxSessionFlags`, `CarIdxPaceFlags`, `CarIdxPaceLine` / `PaceRow`; Y: `ResultsNumCautionFlags`, `ResultsNumCautionLaps` | T, Y | биты | ✔ | ✔ | ◐ состав флагов машины — LV-09 | ◐ | ✖ `SessionFlags` | ✔ |
| SDK-18 | Реплей и камера | `IsReplayPlaying`, `ReplayFrameNum`, `ReplayFrameNumEnd`, `ReplaySessionTime`, `ReplaySessionNum`, `CamCarIdx`, `CamCameraNumber`; Y: `WeekendInfo.SimMode` | T, Y | кадры (60/с) | ✔ | ✔ | — | ✔ | ✖ | ✔ |
| SDK-19 | Инциденты | своя: `PlayerCarTeamIncidentCount`, `…DriverIncidentCount`, `…MyIncidentCount`; Y соперников: −1 в официальной сессии [MS] | T, Y | шт. | ✔ | ? | ✖ | ? | ? | ✔ |
| SDK-20 | Правила сервиса | Y: `WeekendInfo.AltAssetTag` (2026 S4: пусто, IMSA, NEC, DTM …) [R26d], `DCRuleSet` | Y | — | ✔ | ✔ | ✔ | ✔ | ✔ | ✔ |
| SDK-21 | Трасса | Y: `TrackID`, `TrackLength` (строка, км), `TrackConfigName`, `SplitTimeInfo.Sectors[]` | Y | км | ✔ | ✔ | — | ✔ | ✔ | ✔ |
| SDK-22 | Сверка результатов | Y: `ResultsPositions[]`: `LapsComplete`, `Lap`, `LastTime`, `FastestTime`, `Time`, `ReasonOutId`, `Incidents`. Часть полей устанавливается только после сессии [SJ-yaml] | Y | круги, с | ✔ | ✔ | ✔ | ◐ | Y | ✔ |
| SDK-23 | Больше 64 машин | длина массивов `CarIdx*` из заголовка переменной; `irsdkLogAllCars=1` в `app.ini` [R26b] | T | — | — | — | ◐ конвейер видит 64 | ? | ✖ | ◐ запишется, но не используется |
| SDK-24 | Кодировка SessionInfo | cp1252 (так декодирует фаза 2); новые сборки могут помечать UTF-8 [Pc] | Y | — | ◐ | ◐ | ◐ | ◐ | ◐ | ◐ |

### 3.2. Достоверность, ограничения, проверки

| ID | Происхождение в Race Control | Ограничения | Проверка |
|---|---|---|---|
| SDK-01 | `Measured` | `SessionTime` идёт по времени реплея при просмотре реплея | LV-01, LV-15 |
| SDK-02 | `Measured`; правила окончания — `Computed` | `SessionTimeRemain` = −1 до старта гонки; 604800 с и 32767 кругов значат «без ограничения» [H]; `SessionLapsRemain` устарел, нужен `…Ex` [SJ] | тест разбора |
| SDK-03 | `Measured` | счётчик круга и доля меняются на разных тиках у линии — защита в `GetRaceProgress` и [07 §2.1](07-STRATEGY-MATHEMATICS.md); вне мира −1 | REUSE фазы 2 |
| SDK-04 | `Measured` (`SdkLastLap`) или `Computed` (`CrossingDelta`), [07 §2.3](07-STRATEGY-MATHEMATICS.md) | `CarIdxLastLapTime` обновляется с задержкой после линии; `CarIdxBestLapTime` сбрасывается в −1 при отключении [SJ]; признака «круг недействителен» нет | LV-05 |
| SDK-05 | собственные отрывы — `Computed` (`RaceTimingTracker`); `F2Time` / `EstTime` — `Estimated` | `F2Time` относится к последнему пересечению, `EstTime` — модель (с 2024 S2 с поправкой на мокрую трассу [R24]) | REUSE фазы 2 |
| SDK-06 | официальная позиция — `Measured`; позиция на трассе — `Computed` | официальная позиция обновляется на пересечениях линии; база `ClassPosition` в YAML — с 0 в образце | LV-11 |
| SDK-07 | `Measured` | `ApproachingPits` включает въезд и выезд | REUSE фазы 2 |
| SDK-08 | соперник — `Observed`; своя — `Measured` | короткий долив, stop-and-go и ремонт у соперника неразличимы ([07 §4.1](07-STRATEGY-MATHEMATICS.md)) | сценарии симулятора |
| SDK-09 | своя — `Measured`; соперник — **никогда** | у соперников сервис не показывается и не выдумывается | LV-02 |
| SDK-10 | `Observed`, с задержкой | задержка SessionInfo после смены не документирована. Смена возможна только в боксе, таймер 30 с идёт во время сервиса и останавливается при эвакуации или штрафе [TD] | LV-06, LV-07 |
| SDK-11 | `Measured` | `CarIdx` не стабильный ID; при отключении участник остаётся в таблице [SJ]; переиспользование слота не исключено [CC] | LV-07, LV-08 |
| SDK-12 | `Measured` | расход в кг/ч → л/ч через `DriverCarFuelKgPerLtr`; у электромобилей «топливо» — кВт·ч [SJ]; у crew может отсутствовать | LV-02 |
| SDK-13 | `Measured` | скорость — только по наблюдённому росту (`FuelTracker`, 0.3–15 л/с); заданная пользователем — `UserAssumption` | REUSE фазы 2 |
| SDK-14 | запрос сервиса — `Measured` («запрошено»); факт смены — **BLOCKED** до LV-03 | сообщество сообщает, что износ обновляется только в боксе (не подтверждено [IDK]); `dp*` есть не у всех машин [H] | LV-03, LV-04 |
| SDK-15 | смена состава на визите — `Observed` (вывод); смена шин того же состава — только `Manual` | `CarIdxTireCompound` у симулятора фазы 2 всегда 0 | LV-13 |
| SDK-16 | своя — `Measured`; соперники — `Observed` только по счётчику быстрых ремонтов | долгий ремонт соперника не виден, только длительная стоянка | LV-09 |
| SDK-17 | `Measured` | `SessionFlags` описывает флаги, показанные **этому** клиенту; локальные жёлтые в чужих секторах не видны; на диск не пишется [A15] | LV-09 |
| SDK-18 | `Measured` | порог «живого края» не документирован; поставщик инструментов трансляций использует 10 кадров [SDKG]; будет ли `IsReplayPlaying` = 1 при живом просмотре спектатором — неизвестно [BONO] | LV-01 |
| SDK-19 | своя — `Measured`; соперники — не показываются | — | — |
| SDK-20 | `UserAssumption` по умолчанию из `AltAssetTag` | правила сервиса менялись по сезонам ([07 §4.3](07-STRATEGY-MATHEMATICS.md)): с 2026 S3 по умолчанию топливо, затем шины; IMSA, NEC, DTM — одновременно; GT3 — 10 с на пару шин, GT4 — 18 с [R26a][R26d][REG] | LV-10 |
| SDK-21 | `Measured` | длина — строка с единицами; разрешение 10 см с 2025 S3 [R25] | тест разбора |
| SDK-22 | `Measured`, с задержкой | ритм обновления не документирован; служит только для сверки и пометки `Backfilled` ([05 §7.3](05-SYSTEM-ARCHITECTURE.md)) | LV-11 |
| SDK-23 | — | ограничение MVP: 64 машины ([01 P3-I05](01-PHASE2-INTEGRATION.md)); ApexHUD не меняет `app.ini` ([02 §6](02-IRACING-COMPLIANCE.md)) | LV-14 (только если пользователь уже сам включил) |
| SDK-24 | — | без проверки не менять ([01 P3-I06](01-PHASE2-INTEGRATION.md)) | LV-12 |

## 4. Живые проверки (LV)

Все проверки **BLOCKED**: агент не запускает iRacing и не входит в официальные гонки. Порядок сбора данных:

1. Проверки выполняет пользователь в своих обычных сессиях. Где возможно — офлайн с ИИ или в тестовой сессии; для командных проверок — в своей команде.
2. Во время сессии включена запись `.ahtel` (`RecordLiveTelemetry`).
3. Запись остаётся у пользователя. Анализ — локально, обезличенной копией (`RecordingAnonymizer.Export`). Сырые записи и имена в репозиторий не попадают ([02 §5](02-IRACING-COMPLIANCE.md)).
4. Результат проверки записывается в эту таблицу (статус, дата, версия сима). Тесты получают синтетический эквивалент или обезличенный фрагмент ([12](12-TEST-PLAN.md)).

| ID | Вопрос | Как проверить | Критерий | Если не подтвердится |
|---|---|---|---|---|
| LV-01 | Где «живой край» реплея и что показывает `IsReplayPlaying` у спектатора | записать live, перемотку назад и возврат к live; спектатором и пилотом | найден порог `ReplayFrameNumEnd`, на котором кадры совпадают с live | считать живым только `IsReplayPlaying = 0`; спектатор — режим «только live-сессия» с предупреждением |
| LV-02 | Есть ли топливо, `PitSv*`, шины и сервис своей машины у crew и спектатора | сессия в команде, пользователь не за рулём | значения меняются как у пилота | своя машина считается как соперник ([07 §5.1](07-STRATEGY-MATHEMATICS.md)), баннер «топливо недоступно» |
| LV-03 | Что меняется при смене 4, 2 и 0 шин у своей машины | три стоянки с разными запросами | однозначный признак (счётчики `*TiresUsed`, сброс `PitSvFlags`) | своя смена — `Measured` «запрошено» + ручная отметка |
| LV-04 | Наличие и тип `dp*TireChange` по машинам | разбор заголовков переменных записей разных машин | список машин и типов | не использовать `dp*` |
| LV-05 | Задержка `CarIdxLastLapTime` после линии, в том числе на пит-лейне | сравнить момент изменения с интерполированным пересечением | распределение задержки | тайм-аут 3 с и `CrossingDelta` (как в [05 §5](05-SYSTEM-ARCHITECTURE.md)) |
| LV-06 | Когда SessionInfo отражает смену пилота | командная смена пилота | задержка от остановки до нового `UserID` | смена привязывается к ближайшему визиту в пределах окна; без визита — `Inferred` |
| LV-07 | Стабилен ли `TeamID` при смене и переподключении | то же + переподключение | `TeamID` не меняется | `EntryKey` дополняется номером машины |
| LV-08 | Переиспользует ли iRacing `CarIdx` для другого участника | длинная публичная сессия с выходами и входами | случаи переиспользования | логика `EntryIdentityChanged` остаётся защитной |
| LV-09 | Какие биты `CarIdxSessionFlags` бывают у соперников (ремонт, чёрный) | гонка с инцидентами | список битов | `CarFlagChanged` (A) не включается |
| LV-10 | Последовательный или одновременный сервис по `AltAssetTag` | стоянки в сериях с разными правилами | время сервиса совпадает с правилом | правило — допущение пользователя без автоподстановки |
| LV-11 | Ритм обновления SessionInfo и `ResultsPositions` во время гонки | длинная гонка | интервалы обновления | значения по умолчанию §2.2 |
| LV-12 | Кодировка SessionInfo с не-ASCII именами | сессия с такими именами | признак UTF-8 и корректный разбор | оставить cp1252 |
| LV-13 | Меняется ли `CarIdxTireCompound` соперника на стоянке, в том числе в реплее | гонка со сменой состава (дождь, мягкие и жёсткие шины) | смена видна в момент стоянки | состав — только текущий, без выводов о смене |
| LV-14 | Длина массивов при `irsdkLogAllCars` | только если пользователь уже включил это сам | `Count` в заголовке > 64 | ограничение 64 остаётся |
| LV-15 | Что показывают `CarIdx*` и `SessionTime` во время реплея | реплей вперёд и назад | следуют за временем реплея | пространство `IracingReplay` без доверия к прогнозам |
| LV-16 | Что такое `PlayerCarIdx` и `DriverCarIdx` у спектатора | спектатор в чужой сессии | значение и `IsSpectator` | у спектатора наша команда не назначается автоматически ([05 §3.2](05-SYSTEM-ARCHITECTURE.md)) |

## 5. Что Race Control никогда не утверждает

| Утверждение | Почему нельзя | Что показываем вместо |
|---|---|---|
| «У #12 осталось 23 л» | нет данных топлива соперников | «пит на 54–57 круге», «2 (2–3) остановки» |
| «#12 сменил 4 шины» без отметки | нет данных о смене шин | «стоянка 41 с — возможно шины; не наблюдалось» + отметка PW |
| «Сервис #12 длился 31 с» | сервис соперника не измеряется | «стоянка 31 с (наблюдение)» |
| «У #12 повреждения» | нет данных | «стоянка длиннее обычной на 13 с — проверьте» |
| «Шины #12 изношены» по темпу | тренд темпа ≠ износ | «тренд темпа +0.08 с/круг; возможные причины: …» |
| «Вероятность победы 73 %» | нет калибровки | диапазон позиции и сценарии ([07 §9](07-STRATEGY-MATHEMATICS.md)) |

## 6. Источники

| Метка | Источник |
|---|---|
| [V1] | github.com/kutu/pyirsdk — `vars.txt` (живой список переменных) |
| [V2] | github.com/mpapenbr/goirsdk — `variables.md` (типы и размеры) |
| [H] | `irsdk_defines.h` (копия официального заголовка в github.com/bengsfort/irsdk-node) |
| [P], [Pc] | github.com/kutu/pyirsdk — `irsdk.py`, коммит 9880eea (кодировка YAML) |
| [A15] | официальный список переменных iRacing 2015 («Appendix A», транскрипция gist teknologika) |
| [SJ], [SJ-ctx], [SJ-yaml] | sajax.github.io/irsdkdocs — документация переменных, контексты, YAML (есть ошибки в типах; при расхождении верен [H]) |
| [GY] | github.com/mpapenbr/goirsdk — `irsdkyaml.go` |
| [MS] | github.com/bengsfort/irsdk-node — образец SessionInfo официальной сессии 2021 |
| [R20], [R21a], [R21b], [R21c], [R21p2], [R23], [R24], [R25], [R26a], [R26b], [R26c], [R26d] | release notes iRacing на support.iracing.com (2020 S4 … 2026 S4) |
| [REG] | support.iracing.com — Series Specific Sporting Regulations |
| [TD] | support.iracing.com — Team Driving |
| [SP] | support.iracing.com — Spotting |
| [RL] | racelab.app (сообщество, вторичный) |
| [CC] | Crew Chief V4, `iRacingGameStateMapper.cs` (сообщество, вторичный) |
| [RO] | vipoo/iRacingReplayOverlay.net, `RecordPitStops.cs` (сообщество, вторичный) |
| [SDKG] | sdk-gaming.co.uk (поставщик инструментов трансляций, вторичный) |
| [IDK], [BONO] | GitHub issues сообщества (вторичные, без подтверждения) |
