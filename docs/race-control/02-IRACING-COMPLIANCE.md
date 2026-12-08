# 02. Безопасность аккаунта iRacing и соответствие правилам

Статус: **ПЛАН + аудит кода v1.4.0** (`ca125a4`) **+ ревью кода MVP Race Control** (`ca125a4..8af17d5`, COMP-02M, [§4.6](#46-ревью-кода-mvp-race-control-comp-02m)). Проверено 2026-12-05.

Документ задаёт обязательные ограничения для всех остальных документов. Постоянная короткая версия — в [AGENTS.md](../../AGENTS.md).

## 1. Позиция

1. **Одобрения нет.** ApexHUD не одобрен iRacing. iRacing прямо пишет, что не проверяет, не одобряет заранее и не выдаёт разрешений сторонним разработчикам ([§2](#2-источники), S5). Нигде — в коде, интерфейсе, README, релизах — нельзя писать, что приложение одобрено, разрешено или гарантированно безопасно для аккаунта.
2. **Отдельного исключения для SDK в EULA нет.** Буквально прочитанные §6.1(e) и §20.1 EULA могут покрыть любой инструмент, читающий данные сима.
   - Опора — два факта: iRacing сам поставляет SDK, и его статья поддержки относит использование SDK к общим правилам.
   - Плюс собственные ограничения ApexHUD: пассивность, только чтение, личное некоммерческое использование, данные не покидают компьютер.
   - Это снижает риск, но не устраняет его. iRacing может закрыть аккаунт по своему усмотрению (EULA §13.1).
3. **При сомнении — не делать.** Функция с неясной допустимостью исключается из реализации до подтверждения пользователем и пересмотра этого документа.
4. **Отсутствие запрещённых API — не доказательство соответствия.** Автоматический гейт ([§7](#7-compliance-гейт)) ловит грубые нарушения. Решение о допустимости функции принимается по [§6](#6-решения-по-функциям-race-control) и правилам iRacing, а не по зелёному тесту.

## 2. Источники

Публичные документы, без входа в аккаунт. Тексты PDF извлечены локально для чтения. В репозиторий копии не кладутся.

| ID | Документ | Версия / дата | Где | Что важно |
|---|---|---|---|---|
| S1 | Terms of Use and End User License Agreement (ToU и EULA — один документ) | Last Updated 22.10.2026 | iracingstudios.com/legal/terms-of-use-eula/ | §3 личное некоммерческое использование; §4.1 «Data» принадлежит iRacing; §6.1(a) не менять файлы сервиса; §6.1(c) не реверсить; §6.1(d) читы, боты, моды, ИИ, ПО для изменения опыта; §6.1(e) ПО, которое перехватывает или «добывает» данные через сервис; §6.1(f) не продавать данные; §6.3 не коммерческое; §6.5 не перехватывать протоколы, не снифферы, не неодобренные компоненты; §6.7 античит; §13.1 прекращение аккаунта по усмотрению; §20.1 сканирование памяти на «Unauthorized Programs»; §22 правила меняются в любой момент |
| S2 | Official Sporting Code | V.2026.09.09 | ir-core-sites.iracing.com/members/pdfs/iRacing_Sporting_Code.pdf | §5.1.5.2 не ездить под чужим аккаунтом; §5.2.2.1 права на данные хронометража у iRacing; §6.2.2 crew; §8.1.1.2 запрет автоматизации управляющих воздействий; §8.1.1.4 читы; §8.1.1.9 «nefarious tactics» |
| S3 | Broadcast Policy | V.2021.12.15 | ir-core-sites.iracing.com/members/pdfs/iRacing_Broadcast_Policy.pdf | трансляции с оверлеями: упоминание и логотип iRacing, запрет ретрансляции официального эфира |
| S4 | Website Conditions of Use | 02.07.2025 | iracingstudios.com/legal/conditions-of-use/ | не скрейпить сайты без письменного согласия |
| S5 | «Third-Party Development: Please Review the iRacing Terms» | изменена 01.10.2026 | support.iracing.com, статья 31000179757 | iRacing не одобряет третьих лиц. SDK и /data подчиняются ToU/EULA. Пользователи API-ключей и OAuth не показывают display name и customer ID участника без его согласия |
| S6 | «OAuth Client Credentials» | изменена 23.03.2026 | support.iracing.com, статья 31000177790 | /data — «не тот API, что сим использует для локальной телеметрии»; выдача новых client ID приостановлена |
| S7 | Лицензия файлов SDK (`irsdk_defines.h`, `irsdk_utils.cpp`) | SDK 1.12, © 2013 iRacing | копии официальных файлов на GitHub | BSD-3: распространяется на код примеров, не на использование сервиса и данных. Эталонный клиент открывает память только для чтения, событие — только для ожидания |
| S8 | Release notes 2024 S2 (EAC → EOS), статья «Anticheat Not Installed» | 05.03.2024, 07.04.2025 | support.iracing.com | античит встроен в сим, сканирует его память |

Не найдено:
- документ «Third-Party Development Terms» или отдельная лицензия разработчика;
- официальный список разрешённых приложений;
- официальная позиция по оверлеям и по командам `IRSDK_BROADCASTMSG` в соревнованиях;
- форум с официальным постом про SDK — закрыт логином и не читался.

Утверждения сообщества («RaceLab, SimHub, Crew Chief разрешены») — **вторичные** и как основание не используются.

## 3. Допустимая архитектура и запреты

| Разрешено (пассивно, локально) | Основание |
|---|---|
| Документированная shared memory SDK — только чтение: `MemoryMappedFileRights.Read`, событие с правом `SYNCHRONIZE` | поставляется iRacing (S5, S7) |
| Чтение собственных `.ibt` пользователя и своих `.ahtel` | локальные файлы пользователя |
| Отдельные окна WPF в собственном процессе | не меняет сим (S1 §6.1(a),(d)) |
| Локальная аналитика, локальное хранение, ручные наблюдения пользователя | данные не покидают ПК (S1 §6.1(f), §6.3) |

| Запрещено навсегда | Основание |
|---|---|
| Внедрение DLL, графические хуки (Present / D3D / DXGI), замена системных библиотек | S1 §6.1(a),(d), §6.5, §20.1 |
| Чтение или запись памяти процесса сима, открытие его дескриптора | S1 §6.1(c),(e), §6.7, §20.1 |
| Изменение файлов и конфигураций iRacing (`app.ini`, `core.ini`, `rendererDX11.ini`, сетапы, ливреи) | S1 §6.1(a) |
| Перехват сетевого трафика, эмуляция протоколов, подключение к серверам iRacing | S1 §6.5 |
| Обход ограничений SDK; любые недокументированные источники данных | S1 §6.1(c),(e) |
| Автоматизация управления машиной: эмуляция ввода, `SendInput`, виртуальные контроллеры | S2 §8.1.1.2, S1 §6.1(d) |
| **Отправка любых сообщений `IRSDK_BROADCASTMSG`**: камера, реплей, чат, пит-команды, телеметрия, FFB, видеозахват | S2 §8.1.1.2, §8.1.1.4, §8.1.1.9; S1 §6.1(d). Строже исследовательского вывода ([§6](#6-решения-по-функциям-race-control)) |
| Компьютерное зрение и захват кадров игры | S1 §6.1(d),(e) + риск античита |
| Вмешательство в античит, драйверы ядра | S1 §6.7, §20.1 |
| /data API, OAuth, скрейпинг сайтов iRacing | S4, S6 |
| Продажа, монетизация и передача Data третьим лицам | S1 §3, §6.1(f), §6.3 |

## 4. Аудит кода v1.4.0

Метод:
- поиск по исходникам без `tests/`, `.claude/`, `bin/`, `obj/`;
- чтение мест вызова;
- инвентаризация всех `DllImport` (`LibraryImport` в проекте нет).

### 4.1. P/Invoke — 22 точки входа

| DLL | Функции | Назначение | Чьи объекты | Класс |
|---|---|---|---|---|
| `kernel32` | `OpenEvent`, `WaitForMultipleObjects` | ожидание события данных SDK `Local\IRSDKDataValidEvent` с правом `SYNCHRONIZE` (0x00100000) | объект ядра, созданный iRacing для клиентов | разрешено, только ожидание |
| `user32` | `SetWinEventHook`, `UnhookWinEvent` | `ForegroundWatcher` ([§4.2](#42-foregroundwatcher)) | события окон системы | разрешено, пассивно |
| `user32` | `GetForegroundWindow`, `GetWindowThreadProcessId`, `GetClassName`, `GetWindowRect`, `GetWindow`, `IsWindow`, `IsWindowVisible`, `IsIconic` | узнать, активно ли окно iRacing, и его границы | чужие окна, **только чтение** | разрешено |
| `dwmapi` | `DwmGetWindowAttribute` | видимые границы окна | чужие окна, только чтение | разрешено |
| `user32` | `GetWindowLong`, `SetWindowLong`, `SetWindowPos` | стиль и z-порядок **своих** оверлеев (`Win32.SetOverlayWindowStyle`, `OverlayWindowBase.EnsureTopmost`) | только свои HWND | разрешено |
| `user32` | `RegisterHotKey`, `UnregisterHotKey` | глобальные горячие клавиши ([§4.3](#43-горячие-клавиши)) | своё окно сообщений | разрешено |
| `user32` | `GetCursorPos` | изменение размера оверлея мышью | — | разрешено |
| `user32` | `DestroyIcon` | освобождение `HICON` трея | своя иконка | разрешено |
| `shell32` | `SHFileOperation` (`FO_DELETE` + `FOF_ALLOWUNDO`) | удаление своих записей в Корзину | свои файлы | разрешено |
| `wintrust` | `WinVerifyTrust` | проверка подписи загруженного обновления | свой файл | разрешено |

Shared memory SDK открывается через BCL: `MemoryMappedFile.OpenExisting(name, MemoryMappedFileRights.Read)` и `CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read)` (`Core/Telemetry/Sdk/SharedMemory.cs:66-67`). Интерфейс `ISharedMemory` не имеет методов записи. `WriteInt32` есть только у тестового двойника `ArraySharedMemory`.

### 4.2. `ForegroundWatcher`

Файл `Core/Native/ForegroundWatcher.cs`. Вызов: `SetWinEventHook(min, max, hmodWinEventProc: IntPtr.Zero, callback, idProcess: 0, idThread: 0, WINEVENT_OUTOFCONTEXT)`.

| Свойство | Значение | Следствие |
|---|---|---|
| События | `EVENT_SYSTEM_FOREGROUND` (0x0003), `EVENT_SYSTEM_MOVESIZEEND` (0x000B), `EVENT_SYSTEM_MINIMIZESTART…MINIMIZEEND` (0x0016–0x0017) | только смена активного окна, конец перемещения, сворачивание |
| Флаг | `WINEVENT_OUTOFCONTEXT` (0) | Windows ставит уведомление в очередь сообщений потока, который установил хук. Обратный вызов выполняется **в процессе ApexHUD**, в UI-потоке с циклом сообщений |
| `hmodWinEventProc` | `NULL` | DLL ни в какой процесс не загружается. Для out-of-context это обязательно |
| `idProcess`, `idThread` | 0, 0 | уведомления от всех процессов, но только уведомления |
| Что получает | тип события и HWND | дальше — только чтение состояния окна (§4.1) |
| Может ли изменить или заблокировать событие | нет — WinEvents только уведомляют | не перехват |

**Классификация: разрешено.** Это документированный механизм событий доступности Windows (тот же, что у экранных дикторов). Пассивное наблюдение за состоянием окон, без кода в чужих процессах. От запрещённого отличается по существу:
- `SetWindowsHookEx` (клавиатурные, CBT и message-хуки) может загружать DLL в чужие процессы — в проекте не используется;
- графические хуки (перехват `Present`) работают внутри процесса игры — не используются.

**Условие сохранения классификации:** только `WINEVENT_OUTOFCONTEXT` и `hmod = NULL`. `WINEVENT_INCONTEXT` запрещён (гейт C-02).

### 4.3. Горячие клавиши

`RegisterHotKey` на собственном окне сообщений (`Core/Native/HotkeyWindow.cs`). Клавиатурного хука нет:
- приложение получает только `WM_HOTKEY` для своих сочетаний;
- остальные нажатия оно не видит;
- в сим ничего не отправляет.

**Разрешено.** Горячие клавиши Race Control только открывают и закрывают его окно и никогда не действуют в iRacing.

### 4.4. Процессы

| Место | Что | Класс |
|---|---|---|
| `IRacingSdkReader.IsSimProcessRunning` | `Process.GetProcesses()` → `ProcessName` начинается с `iRacingSim`. Имена из системного списка, дескриптор сима не открывается | разрешено |
| `Win32.cs:255` | то же + `MainWindowHandle` (перечисление окон, без дескриптора процесса) → границы окна | разрешено |
| `App.EnsureSingleInstance`, `App.IsRunningDifferentApexBuild` (`App.xaml.cs`) | `GetProcessesByName("ApexHUD")` → `MainModule.FileName`, `Kill` — **только другие экземпляры ApexHUD** (single instance) | разрешено; к процессу iRacing не применяется |
| `UpdateService.cs:580-603` | `powershell.exe` с встроенным скриптом обновления; открытие страницы релиза (только `https://github.com`) | разрешено |
| `HubWindow.Telemetry.cs:648, 794` | `explorer.exe` для своих папок | разрешено |
| `RaceControlCapture.FindSimulatorProcesses` (`Core/Diagnostics/RaceControlCapture.cs`, MVP) | `GetProcessesByName` для `iRacingSim64DX11`, `iRacingSim64`, `iRacingUI` → только число найденных; объекты `Process` сразу освобождаются. Харнесс `--capture-*` отказывается работать, если сим запущен | разрешено: как `IsSimProcessRunning` — имена из системного списка, дескриптор сима не открывается |

### 4.5. Сеть, установщик, файлы, зависимости

- **Сеть.** `HttpClient` только в `Core/Updates/*`:
  - запрос последнего релиза `api.github.com/repos/astarkulov/z-overlay/releases/latest`;
  - загрузки только с `github.com`, `objects.githubusercontent.com`, `release-assets.githubusercontent.com`;
  - только https, не больше 5 переадресаций.

  Серверы iRacing не используются. Автоустановка выключена: `TrustedManifestKeys` пуст, поэтому обновление только уведомляет.
- **Установщик** (`installer/Z-Overlay.iss`):
  - установка для пользователя в `{autopf}\Z-Overlay`;
  - необязательное значение `HKCU\…\Run\ApexHUD`;
  - при удалении стираются только `{app}\*.log`.

  Файлы iRacing не затрагиваются.
- **Файлы.** Приложение пишет только в `%AppData%\ApexHUD\…`, `%TEMP%\ApexHUD-Update\…` и в выбранный пользователем путь (отчёт диагностики, экспорт). Путей iRacing в коде приложения нет. `.ibt` читают только тесты RealData.
  - Журнал истории Race Control (MVP) — только каталог [06 §2](06-DATA-MODEL-AND-STORAGE.md): `%AppData%\ApexHUD\racecontrol\live\<линия>\` (`race.json`, `events-*.rcj`; файлы, переименованные восстановлением, остаются в той же папке линии). Путь — `RaceDirectory.DefaultLiveRoot`; запись только при включённой записи истории (по умолчанию выключена, [04 §10](04-PRODUCT-REQUIREMENTS.md)) и никогда из потока телеметрии (`RaceDirectory.GuardThread`). Поправка A, согласовано пользователем 2026-12-06.
  - Харнессы разработчика `--capture-*` (не продукт, запускаются только с разрешения пользователя, [AGENTS.md](../../AGENTS.md) §3) пишут во временную папку `%TEMP%\ApexHUD.VisualTest\…` (удаляется после прогона) и в папку вывода из командной строки. Так было и в v1.4.0 (`ScenarioScreenshots`); харнесс Race Control (`RaceControlCapture`) пишет туда же.
- **Скриншоты** — `RenderTargetBitmap` собственных визуальных элементов WPF. Экран и кадры игры не захватываются.
- **Зависимости.** У `ApexHUD.csproj` нет `PackageReference`. У тестов — только `Microsoft.NET.Test.Sdk`, `xunit`, `xunit.runner.visualstudio`.

**Итог аудита:** запрещённых механизмов из [§3](#3-допустимая-архитектура-и-запреты) в коде v1.4.0 не найдено. Как оговорено в [§1](#1-позиция), это необходимое, но не достаточное условие.

### 4.6. Ревью кода MVP Race Control (COMP-02M)

Метод: `git diff ca125a4..8af17d5` без `docs/`; поиск по исходникам без `.claude/`, `bin/`, `obj/`; чтение мест вызова; гейт [§7.1](#71-автоматические-проверки) на `8af17d5`.

| Вопрос [§7.2](#72-ручная-проверка) и [§3](#3-допустимая-архитектура-и-запреты) | Результат |
|---|---|
| Команды и любые отправки в iRacing | нет. Новых обращений к SDK нет: единственный читатель — `IRacingSdkReader`, его создаёт только `TelemetryService`. Race Control камеру не переключает, `CamCarIdx` только читается |
| Новые P/Invoke и системные механизмы | нет: 22 точки §4.1, allowlist не менялся (C-01). Горячая клавиша «Открыть Race Control» — прежний `RegisterHotKey`. События синхронизации Race Control — неименованные, внутри процесса |
| Сеть | нет: в `Core/RaceControl/**` и `Windows/RaceControl/**` сетевых API ноль (C-08) |
| Запуск процессов | новых `Process.Start` нет (C-09). Новое чтение списка процессов — только имена, в харнессе (§4.4) |
| Новые места записи файлов | журнал истории — только каталог [06 §2](06-DATA-MODEL-AND-STORAGE.md) (§4.5, поправка A). Настройки Race Control — секция существующего `settings.json`. Харнесс — прежние места (§4.5) |
| Выход данных за пределы ПК | нет. Раздел диагностики Race Control — только статусы и счётчики, без имён, ID, ключа гонки и путей. Экспорта в MVP нет; `ExportAnonymize = true` по умолчанию |
| Показ данных других участников | номера, классы, машины и команды в окне Race Control на ПК пользователя — разрешено по [§5](#5-имена-и-идентификаторы-участников) |
| DLL injection, хуки, чтение памяти, автоматизация камер и управления, захват кадров | нет (C-02, C-04, ручной просмотр диффа) |
| Окно Race Control | обычное окно: не topmost, в панели задач, без owner; из горячей клавиши, трея и при старте гонки показывается без активации (C-06 статически и на STA). Что окно не забирает фокус у работающего iRacing, проверяет только пользователь вживую |
| Файлы iRacing, установщик | не затрагиваются (C-05); установщик не менялся (C-10) |

Расхождения документа с кодом, исправленные этой задачей: §4.4 (место харнесса, ссылки на строки), §4.5 (журнал и харнессы).

**Итог ревью:** запрещённых механизмов [§3](#3-допустимая-архитектура-и-запреты) в коде MVP не найдено. Это необходимое, но не достаточное условие ([§1](#1-позиция)).

## 5. Имена и идентификаторы участников

SessionInfo содержит display name, `UserID`, `TeamID` и названия команд других участников. Сим показывает их пользователю в своих экранах.

S5 запрещает пользователям API-ключей и OAuth показывать display name и customer ID участника без его согласия. Применимость этого правила к локальному SDK **не ясна**, поэтому принимается консервативная политика:

| Действие | Решение |
|---|---|
| Показ имён и номеров в окнах ApexHUD на компьютере пользователя | разрешено: те же данные, что сим показывает этому пользователю |
| Хранение на диске | разрешено, локально, минимальный набор ([06 §12](06-DATA-MODEL-AND-STORAGE.md)). iRating, лицензии, клубы и чат не хранятся |
| Экспорт CSV / JSON / архива | по умолчанию обезличен (`ExportAnonymize = true`, [06 §9.2](06-DATA-MODEL-AND-STORAGE.md)). Необезличенный архив — только явным выбором, с предупреждением |
| Передача по сети, загрузка куда-либо (облако, Mobbin, сервисы ИИ, issue-трекер) | **запрещено** — в продукте и в разработке |
| Реальные данные гонок в публичном репозитории (тесты, скриншоты, документы) | **запрещено**. Только синтетика симулятора или обезличенные записи ([AGENTS.md](../../AGENTS.md)) |
| Показ на стриме | ответственность пользователя (S3). В подсказке к полноэкранному режиму — ссылка на Broadcast Policy |

## 6. Решения по функциям Race Control

| Функция | Решение | Почему |
|---|---|---|
| Live Timing, история, стратегия по данным SDK | **разрешено** | только чтение, локально |
| Ручные отметки Pit Wall | **разрешено** | ввод человека, без взаимодействия с симом |
| Переключение камеры iRacing (`CamSwitchPos`, `CamSwitchNum`) | **запрещено** | пользователь сам переключает камеру средствами iRacing. Требование задания строже исследовательского вывода (вывод допускал команды камеры вне машины) |
| «Следовать за камерой» (`FollowCamera`) | **разрешено** | только чтение `CamCarIdx` |
| Управление реплеем iRacing (воспроизведение, поиск, стирание ленты) | **запрещено** | broadcast-сообщение |
| Пит-команды, чат-макросы, старт / стоп записи `.ibt`, FFB, видеозахват | **запрещено** | broadcast-сообщения; возможное влияние на гонку (S2 §8.1.1.2, §8.1.1.9) |
| Запись истории при закрытом окне | **разрешено**, по явной настройке | локальный файл |
| Чтение `.ibt` пользователя (Advanced и позже) | **разрешено** | его файлы; соперников в `.ibt` нет ([03](03-SDK-CAPABILITY-MATRIX.md)) |
| Массивы длиннее 64 (`irsdkLogAllCars`) | **только чтение того, что отдаёт SDK**. ApexHUD не меняет `app.ini` и не советует его менять | изменение конфигурации iRacing запрещено |
| Компьютерное зрение (распознавание шин, номеров, флагов по картинке) | **запрещено** | S1 §6.1(d),(e) |
| ИИ-подсказки по ходу гонки | **вне объёма** | S1 §6.1(d) упоминает ИИ; допустимость не ясна |
| Telemetry Relay (обмен между ПК команды) | **вне объёма первой реализации**. Если появится — отдельный пересмотр | S1 §6.1(e),(f), S2 §5.2.2.1; обмен данными с третьими лицами |
| /data API, результаты с сайта | **запрещено** | S4, S6 |
| Per-monitor DPI (своё окно) | **разрешено** | касается только процесса ApexHUD |

## 7. Compliance-гейт

### 7.1. Автоматические проверки

Тесты xUnit в `tests/ApexHUD.Tests/Compliance/` с `[Trait("Category", "Compliance")]`. Они идут в обычном прогоне CI: `ci.yml` уже запускает все тесты после сборки Release с `-warnaserror`. Источник правды — файлы рядом с тестами. Задачи в [14](14-IMPLEMENTATION-BACKLOG.md): COMP-01 — гейт без C-06 (окна ещё нет); COMP-02M — C-06 и ревью в конце MVP; COMP-02A и COMP-02H — гейт и ревью в конце Advanced и Hardening.

| ID | Проверка | Как | Падает, если |
|---|---|---|---|
| C-01 | Allowlist P/Invoke | Отражение по `ApexHUD.dll`: все методы с `MethodAttributes.PinvokeImpl` → пары (DLL, `EntryPoint` или имя) сравниваются с `tests/ApexHUD.Tests/Compliance/PInvokeAllowlist.cs` **на равенство**. У каждой записи — назначение и класс из §4.1 | новая или удалённая точка без правки allowlist |
| C-02 | Запрещённые API в исходниках | Регулярные выражения по `*.cs` вне `tests/`, `.claude/`, `bin/`, `obj/`: `WriteProcessMemory`, `ReadProcessMemory`, `VirtualAllocEx`, `VirtualProtectEx`, `CreateRemoteThread`, `NtCreateThreadEx`, `QueueUserAPC`, `OpenProcess`, `DebugActiveProcess`, `SetWindowsHookEx`, `WINEVENT_INCONTEXT`, `LoadLibrary`, `GetProcAddress`, `NativeLibrary.`, `GetDelegateForFunctionPointer`, `delegate* unmanaged`, `IRSDK_BROADCASTMSG`, `RegisterWindowMessage`, `HWND_BROADCAST`, `BroadcastSystemMessage`, `PostMessage`, `SendMessage`, `SendNotifyMessage`, `SendInput`, `keybd_event`, `mouse_event`, `CopyFromScreen`, `BitBlt`, `PrintWindow`, `Windows.Graphics.Capture`, `IDXGIOutputDuplication` | совпадение |
| C-03 | Нет runtime-зависимостей | Разбор `ApexHUD.csproj`: нет `PackageReference`, нет ссылок на нативные DLL | появилась зависимость без пересмотра 02 |
| C-04 | SDK только для чтения | В исходниках: `MemoryMappedFile.OpenExisting` только с `MemoryMappedFileRights.Read`, `CreateViewAccessor` только с `MemoryMappedFileAccess.Read`, нет `CreateNew` / `CreateOrOpen`. `OpenEvent` только с `Synchronize` = 0x00100000. Событие SDK не открывается через `EventWaitHandle`: ни `OpenExisting` / `TryOpenExisting`, ни конструктором с именем (`new EventWaitHandle(…, "…IRSDK…")`, права `EVENT_ALL_ACCESS`); имя, которое сканер не сводит к литералу, — нарушение. Литералы имён объектов SDK (`IRSDK…`) — только в `IRacingSdkReader.cs`. IL: именованный `EventWaitHandle` (конструктор с именем, `OpenExisting`, `TryOpenExisting`) — только в `ApexHUD.App` (single instance). Отражение: у `ISharedMemory` и `MappedSharedMemory` нет методов записи | доступ на запись |
| C-05 | Нет путей и конфигов iRacing на запись | В исходниках приложения нет литералов `\iRacing\`, `/iRacing/`, `app.ini`, `core.ini`, `rendererDX11.ini` вне allowlist только для чтения (будущий импорт `.ibt`) | новая запись туда |
| C-06 | Окно Race Control — обычное и не забирает фокус у iRacing | Исходники `Windows/RaceControl/**` (`*.cs` без комментариев, `*.xaml` без `<!-- -->`): нет `Topmost = true`, `SetOverlayWindowStyle`, `WS_EX_TRANSPARENT`, `WS_EX_LAYERED`, `WS_EX_NOACTIVATE`, `AllowsTransparency = true`, `SetForegroundWindow` ([10 §7.1](10-UI-UX-SPECIFICATION.md)); строже (COMP-02M): `ShowInTaskbar = false`, `ToolWindow`, `WS_EX_TOPMOST` / `HWND_TOPMOST`, `BringWindowToTop`, `SwitchToThisWindow`, `SetActiveWindow`, `AttachThreadInput`, `(Allow\|Lock)SetForegroundWindow`, `Activate(`, `Owner =`, `MainWindow =`, `Shutdown(`, `SetWindowLong` / `SetWindowPos`, `DllImport` / `LibraryImport`. IL типов `ApexHUD.Windows.RaceControl*` и `ApexHUD.Core.RaceControl*` (там фабрика окна): нет P/Invoke и вызовов `Window.set_Topmost`, `set_AllowsTransparency`, `set_Owner`, `set_ShowInTaskbar`, `Activate`, `Application.set_MainWindow`, `Shutdown`, `set_ShutdownMode`, `Win32.SetOverlayWindowStyle`. Тест WPF (STA): окно, созданное как в App (`RaceControlWindowFactory.Create`), с HWND, но не показанное, — после создания, после подготовки показа без активации, в полноэкранном режиме и после выхода из него: `Topmost == false`, `ShowInTaskbar == true`, `AllowsTransparency == false`, нет owner и `ToolWindow`, в расширенном стиле HWND нет `TRANSPARENT`, `LAYERED`, `NOACTIVATE`, `TOPMOST`, `TOOLWINDOW`; горячая клавиша, трей и старт гонки показывают окно без активации. Живая часть («не забирает фокус у работающего iRacing») — только ручная проверка пользователя | нарушение |
| C-07 | Чужие окна — только чтение | `SetWindowLong` и `SetWindowPos` вызываются только из `Win32.SetOverlayWindowStyle` и `OverlayWindowBase.EnsureTopmost` | новый вызов |
| C-08 | Сеть только в обновлениях | `HttpClient`, `Socket`, `TcpClient`, `UdpClient`, `WebSocket`, `HttpListener`, `Dns.` — только в `Core/Updates/*`. В `Core/RaceControl/**` и `Windows/RaceControl/**` — ноль. Хосты = allowlist `UpdateVerifier.AllowedDownloadHosts` + `api.github.com` | новая сеть |
| C-09 | Процессы | `MainModule`, `.Modules`, `.Handle` у `Process` — только в `App.xaml.cs` (single instance). `Process.Start` — только в allowlist мест §4.4 | новое место |
| C-10 | Установщик | Разбор `installer/Z-Overlay.iss`: реестр — только `HKCU\…\Run\ApexHUD`; нет путей `{userdocs}\iRacing`; `[UninstallDelete]` — только `{app}\*.log`, `[InstallDelete]` нет. Секция `[Code]` (Pascal Script, без `//`-комментариев): нет `RegWrite*`, `RegDelete*`, удаления, копирования и записи файлов (`DelTree`, `DeleteFile`, `RemoveDir`, `RenameFile`, `FileCopy`, `SaveStringToFile`…), запуска процессов (`Exec`, `ShellExec`…) | изменение |

Правила гейта:
- Тест не ослабляется ради прохождения.
- Новая запись в allowlist — только вместе с правкой §4 этого документа и с согласия пользователя ([AGENTS.md](../../AGENTS.md)).
- У каждой проверки — отрицательный пример внутри теста: нарушение подаётся проверке и должно быть поймано, затем проверка идёт по реальному коду.

Метод (COMP-01, COMP-02M):
- **Исходники.** `*.cs` от корня репозитория (найден по `ApexHUD.sln` + `ApexHUD.csproj`; не найден — гейт падает) без `tests/` верхнего уровня и без каталогов `.claude`, `bin`, `obj`, `.git`, `.vs` на любой глубине. Комментарии и строки препроцессора маскируются, строковые литералы остаются: имя в строке (`"IRSDK_BROADCASTMSG"`) считается. Для разбора аргументов вызовов маскируется и содержимое строк. Имена API — точные, с границами слова, с вариантами `A`/`W`/`Ex`/`Ptr`; подстрока «hook» не запрещена.
- **IL-скан** (C-02 для вызывающих `SetWinEventHook`, C-04 для именованных событий, C-06, C-07, C-09). Для каждого метода и конструктора каждого типа `ApexHUD.dll`, включая вложенные и сгенерированные компилятором, читается IL (`MethodBody.GetILAsByteArray`) и декодируется по всем кодам операций. Операнды-методы (`call`, `callvirt`, `newobj`, `ldftn`, `ldvirtftn`, `jmp`) разрешаются через `Module.ResolveMethod`. Вызов из лямбды, локальной функции, async- или iterator-автомата приписывается методу, где он написан. Нечитаемый IL, неизвестный код операции или неразрешённый токен — падение гейта, а не «ничего не найдено». P/Invoke — по `MethodAttributes.PinvokeImpl`, точка входа — `DllImport.EntryPoint` или имя метода.
  - C-07: `SetWindowLong`, `SetWindowLongA/W`, `SetWindowLongPtr`, `SetWindowLongPtrA/W`, `SetWindowPos` вызывают только `Win32.SetOverlayWindowStyle` и `OverlayWindowBase.EnsureTopmost`.
  - C-09: `Process.MainModule`, `Modules`, `Handle`, `SafeHandle`, `Kill` — только в типе `ApexHUD.App`; `Process.Start` — только из `UpdateService.RunDetachedPowerShell`, `UpdateService.OpenReleasesPage`, `HubWindow.RecOpenFolder_Click`, `HubWindow.DiagOpenLog_Click` (§4.4).
- **Строже таблицы.** C-01 — равенство в обе стороны с числом объявлений каждой точки. C-02 — у каждого вызова `SetWinEventHook` аргументы `hmod = IntPtr.Zero` и `WINEVENT_OUTOFCONTEXT` (0). C-03 — также `Reference`, `ProjectReference`, `COMReference`, `NativeReference`, `HintPath`, элементы с `*.dll` и файлы `Directory.Build.props`, `Directory.Build.targets`, `Directory.Packages.props`. C-04 — также `CreateViewStream`, `EventWaitHandleAcl`. C-05 — также `Path.Combine(…, "iRacing", …)`. C-08 — также `SocketsHttpHandler`, `TcpListener`, `WebClient`, `*WebRequest`, `NetworkStream`, пространства `System.Net.Sockets` / `WebSockets` / `Http`; URL в `Core/Updates` — только https и хосты allowlist.
- **Тексты** (COMP-03, `ComplianceTextTests`): README и `ComplianceText` без заявлений об одобрении и о защите от бана; детектор проверен положительными и отрицательными примерами, с COMP-02M ловит также «ApexHUD безопасен», «аккаунт в безопасности», «your account is safe», «approved for use in iRacing».

### 7.2. Ручная проверка

Задача, затрагивающая любое из перечисленного, **останавливается до согласия пользователя**:
- новая точка P/Invoke или новый системный механизм;
- новое место записи файлов;
- сеть;
- запуск процессов;
- любое действие, которое что-либо отправляет в iRacing или меняет в нём;
- выход данных за пределы компьютера;
- новый показ или экспорт данных других участников.

При этом:
- в описании изменения отвечаем на вопросы §6;
- обновляем §4 и allowlist.

### 7.3. Чего гейт не доказывает

Гейт не проверяет:
- поведение во время выполнения на машине с iRacing;
- реакцию античита;
- толкование правил iRacing.

Зелёный гейт означает только, что известные запрещённые механизмы не появились в коде.

## 8. Остаточный риск и пересмотр

| Риск | Оценка | Мера |
|---|---|---|
| iRacing сочтёт любое SDK-приложение «Unauthorized Program» (S1 §20.1) | маловероятно при пассивном чтении, но не исключено; от ApexHUD не зависит | пассивность; добавить явную оговорку в README и окно «О программе» (задача COMP-03 в [14](14-IMPLEMENTATION-BACKLOG.md)); без претензий на одобрение |
| Правила изменятся (S1 §22; iRacing пересматривает использование SDK и API, S6) | возможно | пересмотр S1–S6 **каждый сезон** (март, июнь, сентябрь, декабрь) и при новых статьях поддержки; дата проверки — в шапке документа |
| Античит заблокирует запуск сима при работающих оверлеях | известны жалобы на «overlays can interfere», без запрета | пользователю — совет закрыть ApexHUD при проблемах запуска; Race Control в процесс сима не вмешивается |
| Пользователь сам меняет `app.ini` или включает запрещённые сторонние инструменты | вне контроля ApexHUD | ApexHUD не советует этого |
