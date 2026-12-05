# Z-Overlay (ApexHUD) — Архитектура и документация разработчика

Этот документ описывает архитектуру, дизайн-систему, потоки данных и виджеты **Z-Overlay (ApexHUD)**, чтобы в любой новой сессии можно было продолжить разработку без потери контекста. Подробности телеметрии — в [TELEMETRY.md](TELEMETRY.md), тестов — в [TESTING.md](TESTING.md), производительности — в [PERFORMANCE.md](PERFORMANCE.md), ограничения — в [KNOWN_LIMITATIONS.md](KNOWN_LIMITATIONS.md).

- **Репозиторий:** https://github.com/astarkulov/z-overlay (ветка `main`)
- **Стек:** C# / .NET 10 LTS (`net10.0-windows`), WPF + минимальный WinForms (`NotifyIcon`, `Screen.AllScreens`), прямой бинарный ридер Shared Memory iRacing (`IRSDK`). У приложения **0 NuGet-зависимостей**; тестовый проект использует только xUnit.
- **Текущая версия:** `v1.3.0` (рабочая, не выпущена)

---

## 1. Карта проекта

```text
ApexHUD/
├── ApexHUD.csproj / ApexHUD.sln      # Приложение + тестовый проект tests/ApexHUD.Tests
├── App.xaml / App.xaml.cs            # Точка входа, Single-Instance, диспетчер снапшотов -> UI, SafeUpdate (изоляция сбоев виджетов),
│                                     # реакция на смену мониторов/сон, флаги --capture-screenshots / --capture-scenarios
├── Core/
│   ├── Native/Win32.cs               # P/Invoke: click-through, RegisterHotKey, фокус iRacing, GetCursorPos
│   ├── Settings/AppSettings.cs       # Настройки + Sanitize() + бэкап повреждённого файла (settings.corrupt-*.json)
│   ├── Updates/UpdateService.cs      # Автообновление через GitHub Releases
│   ├── Theme/LabTheme.cs             # Токены дизайна «Lab», подписи состояний (StateLabel / ModeLabel / EmptyStateText)
│   ├── Diagnostics/
│   │   ├── Log.cs                    # Потокобезопасный файловый лог %AppData%\ApexHUD\apexhud.log (ротация 2 МБ, rate-limit)
│   │   ├── ScreenshotExporter.cs     # --capture-screenshots: витрина для README (DemoTelemetryProvider)
│   │   └── ScenarioScreenshots.cs    # --capture-scenarios: визуальный тест всех виджетов на данных симулятора
│   └── Telemetry/
│       ├── Sdk/
│       │   ├── TelemetryFrame.cs     # VarLayout (схема переменных irsdk) + TelemetryFrame (кадр, безопасное чтение по имени)
│       │   └── ITelemetrySource.cs   # Абстракция источника: Live / Demo / Simulation / Playback
│       ├── IRacingSdkReader.cs       # ТОЛЬКО IO: Local\IRSDKMemMapFileName + IRSDKDataValidEvent, tick, torn-frame retry
│       ├── IRacingYamlParser.cs      # SessionInfo YAML: машины, классы, трасса, идентичность сессии; неизвестное = 0/""
│       ├── SnapshotBuilder.cs        # Единый конвейер кадр -> TelemetrySnapshot (состояния, фокус, Standings, Relative, Fuel, Radar)
│       ├── Engines/RelativeCalculator.cs # Чистая математика отрывов (мультикласс, S/F, fallback), покрыта тестами
│       ├── FuelTracker.cs            # Статистика расхода по чистым кругам + уровни уверенности
│       ├── TelemetryService.cs       # Рабочий поток: выбор источника, stall-детектор, reconnect с backoff, запись, диагностика
│       ├── Replay/TelemetryRecording.cs  # .ahtel: TelemetryRecorder + TelemetryPlaybackSource
│       ├── Simulation/RaceSimulator.cs   # Детерминированный симулятор гонки, пишет настоящие кадры формата irsdk
│       ├── Simulation/ScenarioSource.cs  # ScenarioSource + ScenarioLibrary (13 сценариев)
│       ├── DemoTelemetryProvider.cs  # Статичная «витрина» для README (не проходит через конвейер)
│       ├── CornerSpeedTracker.cs, IRatingEstimator.cs, CarBrand.cs, FormatHelpers.cs
│       └── TelemetrySnapshot.cs      # DTO + ConnectionState + PipelineDiagnostics
├── Controls/                         # Лёгкие WPF-контролы (DrawingContext)
├── Windows/                          # OverlayWindowBase (+ бейдж источника данных) и виджеты, HubWindow
├── tests/ApexHUD.Tests/              # 75 тестов: unit, property, сценарии, сервис, soak, perf
├── installer/                        # Inno Setup
└── docs/                             # AUDIT, ARCHITECTURE, TELEMETRY, TESTING, PERFORMANCE, KNOWN_LIMITATIONS, visual-tests/
```

---

## 2. Поток данных

```mermaid
flowchart LR
    IR["iRacing shared memory"] --> SDK["IRacingSdkReader (Live)"]
    SIM["RaceSimulator / ScenarioSource (Simulation)"] --> SRC
    PB["TelemetryPlaybackSource (.ahtel)"] --> SRC
    SDK --> SRC{{"ITelemetrySource"}}
    SRC -->|"TelemetryFrame + YAML"| SVC["TelemetryService (рабочий поток)"]
    SVC -->|"Build()"| SB["SnapshotBuilder"]
    SB --> SVC
    SVC -->|"запись (опц.)"| REC["TelemetryRecorder"]
    DEMO["DemoTelemetryProvider (витрина)"] --> SVC
    SVC -->|"SnapshotReady"| APP["App: Interlocked, drop-stale"]
    APP -->|"SafeUpdate 60 Гц"| W1["Inputs, Radar"]
    APP -->|"SafeUpdate ~15 Гц"| W2["Relative, Fuel, Standings, Hub"]
```

### Ключевые инварианты
- **Один конвейер для всех источников.** Live, симуляция и запись проходят через один и тот же `SnapshotBuilder`. Поэтому сценарные тесты проверяют production-код, а не копию. Исключение — витрина `DemoTelemetryProvider` (только для скриншотов README и демо-режима «Витрина»).
- **Дубли кадров не публикуются:** `Build()` возвращает `null`, если tick не изменился.
- **Тяжёлые расчёты** (Standings / Relative / порядок гонки) выполняются раз в `HeavyIntervalFrames = 4` кадра. Inputs, Radar и Fuel — каждый кадр.
- **Состояния подключения** (`ConnectionState`): Disconnected, WaitingForTelemetry, Reconnecting, InSession, InGarage, InPits, OnTrack, Spectating, Replay, ProcessingError. Определяются в `SnapshotBuilder.ResolveState` и `TelemetryService`.
- **Stall-детектор:** если источник подключён, но tick не растёт дольше `StallTimeout` (3 с), сервис публикует `Reconnecting`, отключается и переподключается с backoff 1→5 с. Устаревшие данные не показываются.
- **Ошибка обработки** не выдаётся за «нет подключения»: публикуется `ProcessingError`, исключение уходит в лог, счётчик — в `PipelineDiagnostics`.
- **Изоляция сбоев виджетов:** все `UpdateData` вызываются через `App.SafeUpdate`. Исключение в одном виджете логируется, виджет пропускает обновления 5 с, остальные работают дальше.
- **Не-live данные всегда помечены:** бейдж `SIM` / `REPLAY` / `DEMO` под каждым виджетом и метка источника в Hub.
- **Фокус:** за рулём — машина игрока; при наблюдении или повторе — `CamCarIdx`.
- **Локаль чисел:** `InvariantCulture` везде (включая лицензию `A 4.99`; найдено тестом под ru-RU).
- **Single-Instance, автоскрытие вне iRacing** — без изменений относительно v1.2.2 (см. историю git).
- **Смена мониторов / выход из сна** (`SystemEvents.DisplaySettingsChanged`, `PowerModeChanged`): раскладка виджетов переприменяется и прижимается к видимым границам.

## 3. Дизайн-система и визуальные стандарты

Единый дизайн **«Lab» (v2, `AppSettings.DesignVersion = 2`)**: эталонный макет — вариант A в `docs/design/redesign-mockup.html`. Все цвета и общие элементы — в `Core/Theme/LabTheme.cs`; **не хардкодить hex в окнах**, брать токены/билдеры оттуда. Старые скины (`UiSkin` = IRacingNative / ApexCarbon) больше не влияют на вид, выбор скина в Hub скрыт.
- шрифт по умолчанию: `Bahnschrift` (UI и цифры), старые дефолты Segoe/Cascadia мигрируются в `AppSettings.Load()`;
- карточка: `#141417` (альфа = `BackgroundOpacity`), скругление `6px`, рамка `#80000000`, без `DropShadowEffect`;
- строки: `#1D1D21` / `#202025` (чуть плотнее фона карточки, `OverlayWindowBase.MakeRowBrush`), между строками зазор `2px` цвета `#0A0A0B` (`MakeRowGapBrush`);
- тёмная ячейка позиции `#0F0F11` (`LabTheme.MakePosCell`), наклонная полоска класса (`MakeClassStripe`, Skew −18°);
- игрок: строка `#6E5A17`, ячейка позиции золотая `#F0B90B`, номер `#F3E3A8`;
- белый чип iRating `#ECECEF` с ±iR (`MakeIrChip`), лицензия — сдвоенный чип SR на `#24304A` + буква на цвете лицензии (`MakeLicenseChip`);
- статусы — контурные теги `PIT` (золото) / `OUT` (синий) / `OFF` (красный) через `LabTheme.SetStatus`; машины в питах / на out-lap — строка с прозрачностью `0.45`;
- шапка/футер — полосы с подписью `#8B8B93` + значение `#F4F4F5` (`LabTheme.MakeCaption`).

### Палитра состояний
| Назначение | Цвет |
|---|---|
| Игрок / золотой акцент | строка `#6E5A17`, ячейка и акцент `#F0B90B`
| Отыгрыш позиции / быстрее / мой PB в повороте | `#3DDC84`
| Потеря позиции / медленнее / соперник сбоку (Radar) | `#FF4D5E`
| Fastest Lap класса | `#C86BFF`
| На круг впереди / круг позади (Relative) | `#FF8A95` / `#7FB0FF`
| Теги `PIT` / `OUT` / `OFF` | контур `#F0B90B` / `#2F7BFF` / `#FF4D5E` |

### Принцип плотности (важное требование пользователя)
- **Минимум «воздуха»:** высота строк `24 px` (Standings) и `26 px` (Relative) с зазором `2px`, внешние поля карточек `1–3 px`, крупные цифры в шапках (`12–12.5 pt`), никаких лишних `MinWidth` между колонками.
- **Никакой обрезки имён:** `Relative` и `Standings` используют `Grid.IsSharedSizeScope = true` — ширина колонок динамически подстраивается под реальную длину имён и активных столбцов.

---

## 4. Подробно о каждом виджете

### 4.1 Standings (`Windows/StandingsWindow.cs`)
- **Пул переиспользуемых строк (`_rowCache` по `CarIdx`, `_classCache` по `ClassId`):** DOM таблицы мутируется только при реальной смене порядка/состава машин. Обновление цифр происходит in-place без аллокаций.
- **GPU-анимации (60 FPS):**
  - *Обгон:* `TranslateTransform.Y` от `(oldSlot - newSlot) * rowH` -> `0` за `340 мс` (`CubicEase EaseOut`); обгоняющей строке временно повышается `Panel.ZIndex = 20`, чтобы она скользила поверх обогнанной.
  - *Вспышка позиции:* `FlashOverlay` (`Opacity` `0.95 -> 0`), зелёная (`#5222C55E`, `1050 мс`) при отыгрыше, красная (`#48EF4444`, `950 мс`) при потере.
  - *Фиолетовая вспышка Fastest Lap:* `#66D946EF` (`1450 мс`) при установке нового лучшего круга класса.
- **Practice / Qualifying vs Race:**
  - В `Practice / Quali` (`!IsRaceSession`): сортировка по `BestLapSeconds` (подтягивается и из `CarIdxBestLapTime`, и из YAML `ResultsPositions -> FastestTime`, чтобы отображались машины в боксах), колонка называется `BEST`, а колонки `±` и `±iR` автоматически скрываются.
  - В `Race`: сортировка по `ClassPosition`, живой `±iR`, `Gap / Interval`, `LAST`, `PIT / P1·6 / L11`.

### 4.2 Relative (`Windows/RelativeWindow.cs`)
- Пул из `MaxRowPool = 13` предсозданных строк с `SharedSizeGroup`.
- В шапке: `RELATIVE`, `SOF`, инциденты `X/17x` (желтеет при >0, краснеет за 4x до лимита), температуры трека и воздуха, бейдж `WET`, бейдж флага (`GREEN / YELLOW / BLUE / BLACK / MEATBALL / FINISH / DEMO`).
- В строках: полоса класса, позиция (золотая плашка у игрока), `#` машины, векторный логотип бренда, полное имя, статус (`PIT / OUT / OFF`), лицензия + SR, `iR`, дельта темпа (`▼0.4s` / `▲0.5s`), отрыв `Gap`.

### 4.3 Inputs (`Windows/InputsWindow.cs` + `CornerSpeedTracker.cs`)
- **100% модульность:** каждый из 8 блоков (`ShiftBar`, `Graph`, `PedalBars`, `Clutch`, `GearCluster`, `Steering`, `Electronics`, `DeltaBar`, `CornerSpeed`) включается/выключается независимо; разделители скрываются автоматически.
- **4 последних поворота (`T14 110/96/99`) в 1 строку:**
  - `CornerSpeedTracker` ведёт 100-бакетный профиль трассы (`1%` длины круга) для **каждой** машины твоего класса (`_carCurLapSectorMs` и `_carBestLapSectorMs`).
  - Когда машина бьёт свой личный рекорд круга, её текущие сектора сохраняются как снимок быстрого круга.
  - Повороты авто-нумеруются `T1..Tn` по возрастанию `LapDistPct` от линии старта/финиша.
  - Формат слота: `[ T14  110/96/99 ]` — **белый** (текущая/последняя мин. скорость), **зелёный** (твой PB в этом повороте), **фиолетовый** (мин. скорость именно обладателя Fastest Lap класса).

### 4.4 Fuel Strategy (`Windows/FuelWindow.cs` + `FuelTracker.cs`)
- Расход считается только по **чистым кругам** (`FuelTracker`): исключаются круги с питом/доливом, жёлтым флагом, вне гоночного состояния (формационный круг), с телепортом/сбросом и неполный первый круг. Окно — 8 кругов, выбросы за ±12 % от медианы отбрасываются.
- Режимы расхода: `AVG`, `LAST`, `MAX`. Уровень уверенности в шапке: `NO DATA` → `ESTIMATE` (только эталонный круг iRacing) → `1 LAP · LOW CONF` → `N LAPS` (≥3 чистых кругов). Оценки отмечаются `~`.
- Гонка на время: оставшиеся круги оцениваются по собственному темпу и помечаются как оценка. Неограниченная сессия → `--`.
- Неизвестный объём бака (`DriverCarFuelMaxLtr` = 0) → `TANK --`; количество стопов и пит-окно не выдумываются (`STOP NEEDED`).
- Футер: `PIT FILL ~Ns` (оценка 2.4 л/с) и вторая строка экономии — `NO-STOP: SAVE x → y` (реально, если ≤10 % от расхода) или `NOT REALISTIC`.
- При наблюдении/повторе карточка показывает `--`: топливо доступно только для машины игрока.

### 4.5 Radar (`Windows/RadarWindow.cs` + `Controls/RadarCanvas.cs`)
- Минималистичный стиль **RaceLab** без тёмного круга:
  - плавающее перекрестие с градиентным затуханием к концам + тонкие линии переднего и заднего бампера + белая машина (`13×30 px`);
  - при сопернике сбоку: горизонтальные красные градиентные крылья, смещающиеся по `Y` по фактическому перекрытию (`OffsetY`);
  - при сопернике сзади (`< 14 м`): золотой радиальный полукруг (`#F2B830` -> оранжевый впритык) с чёткой горизонтальной верхней границей;
  - в Lock-режиме при `RadarAutoHideWhenClear = true` полностью прозрачен (`Opacity = 0`), пока рядом никого нет.

---

## 5. Как добавить новый виджет или настройку

### Добавить настройку (чек-лист)
1. Добавить свойство со значением по умолчанию в `Core/Settings/AppSettings.cs` (+ миграционный фолбэк в `AppSettings.Load()` через `!json.Contains("PropName")`, чтобы у старых пользователей не сбрасывалось в `false` / `0`!).
2. Добавить контрол в `Windows/HubWindow.xaml` и обработчик + синхронизацию в `Windows/HubWindow.xaml.cs` (`SyncUiFromSettings`, не забывая `if (_syncingUi || _settings == null) return;`).
3. Применить настройку в `OnAppearanceUpdated()` или `UpdateData()` нужного виджета.

### Добавить новый виджет (чек-лист)
1. Создать `Windows/MyWidgetWindow.cs : OverlayWindowBase` (вызвать `AttachOverlayRoot(root, "MyWidget")` в конструкторе, реализовать `OnAppearanceUpdated()` и `UpdateData(TelemetrySnapshot snap)`).
2. Зарегистрировать дефолтную позицию в `AppSettings.CreateDefaultWidgets()` (ключ `"MyWidget"`).
3. Подключить окно в `App.xaml.cs` (`_myWin = new ...`, добавить в `_overlays`, вызывать `UpdateData` в `ProcessLatestSnapshot` с нужной частотой — 60 Гц или 15 Гц).
4. Добавить строку виджета в `HubWindow.WidgetDefs` (`Windows/HubWindow.xaml.cs`).
5. Добавить в `Core/Diagnostics/ScenarioScreenshots.cs` (визуальный тест) и при желании в `ScreenshotExporter.cs` (превью README).
6. Все входные данные брать из `TelemetrySnapshot`; неизвестное значение показывать как `--`, оценку — с `~`.
