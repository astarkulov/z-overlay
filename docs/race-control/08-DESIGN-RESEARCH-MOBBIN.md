# 08. Исследование паттернов интерфейса: Mobbin и моторспорт

Статус: **ПЛАН** (исследование, код не менялся).

Берутся только паттерны: приём и его смысл. Экраны, фирменные элементы и раскладки других продуктов не копируются. Свой визуальный язык — в [09](09-DESIGN-SYSTEM.md).

Связанные документы:
- требования и восемь вопросов — [04](04-PRODUCT-REQUIREMENTS.md);
- итоговая спецификация экранов — [10](10-UI-UX-SPECIFICATION.md);
- макеты — [design/](design/README.md).

## 1. Метод

1. **Задача.** Плотное рабочее пространство на ПК для стратегии гонки на выносливость:
   - таблица тайминга;
   - пит-уолл;
   - дорожки стинтов;
   - графики темпа.
2. **Mobbin.** Инструмент `search_screens`, платформа web. Запросы — по категориям паттернов, а не по продуктам:
   - торговые терминалы;
   - мониторинг и наблюдаемость;
   - плотные таблицы;
   - временные шкалы и диаграммы Ганта;
   - ленты активности;
   - watchlist;
   - сравнение;
   - панели подробностей;
   - алерты;
   - отдельный запрос «live race leaderboard».

   Поле `task_intent` везде одно: «Design research for a dense desktop race-strategy workspace (live timing table, pit wall, stint timeline, pace charts).»
3. **Открытые источники по моторспорту** (§4) — потому что в Mobbin нет тайминга и пит-уолла (§2).
4. **Для каждого паттерна** записано:
   - что именно сделано на экране;
   - во что это превращается в Race Control;
   - или почему не берётся.
5. **Три концепции** (§5) собраны из этих паттернов и оценены по восьми вопросам [04 §2](04-PRODUCT-REQUIREMENTS.md). Итог — смесь, по которой нарисованы макеты.

## 2. Чего в Mobbin нет

- **Тайминга, пит-уолла, телеметрии и вообще моторспорта нет.** Запрос «live race leaderboard» вернул приложения не из этой области: внутренний инструмент, маркетплейс фрилансеров, редактор дизайна, криптобиржу (§3.10). Из них ничего не взято.
- **Mobbin описывает веб- и мобильные продукты.** Нативных настольных приложений (WPF и подобных) и профессиональных торговых терминалов для ПК там нет — только их веб-версии.
- **Поиск семантический.** Результаты подбираются по смыслу запроса и бывают не по теме. Описание паттерна ниже сделано по экрану, который вернул поиск, а не по пересказу.

## 3. Ссылки Mobbin

Все ссылки — формата `https://mobbin.com/screens/<id>?utm_source=claude-code&utm_medium=ai-assistant&utm_source_platform=mcp`.

### 3.1. Торговые терминалы

| Приложение | Ссылка | Паттерн | В Race Control |
|---|---|---|---|
| Binance | [be13d39d…](https://mobbin.com/screens/be13d39d-afc1-4ede-ac82-0ed90db46dc3?utm_source=claude-code&utm_medium=ai-assistant&utm_source_platform=mcp) | полоса тикера над рабочей областью; полосы глубины в строках стакана; лента сделок в реальном времени | полоса состояния гонки S-01; встроенная полоса покрытия наблюдений (LT-35); лента событий S-10 |
| Binance | [8d1b7823…](https://mobbin.com/screens/8d1b7823-6418-44c5-b3d5-ab69b3bfd6e3?utm_source=claude-code&utm_medium=ai-assistant&utm_source_platform=mcp) | второй экран той же раскладки. Отдельный паттерн при сборе не записан | только подтверждение раскладки из фиксированных плотных панелей |
| Gemini | [43bf8711…](https://mobbin.com/screens/43bf8711-bcb4-4fe8-959b-c24177d90e2d?utm_source=claude-code&utm_medium=ai-assistant&utm_source_platform=mcp) | строка-разделитель спреда внутри стакана; нижний док со вкладками; строка состояния «Online» | строки-заголовки классов при группировке (10 §4.4); нижние панели «Пит-уолла» (история визитов, события); чип свежести «данные свежие · 0.1 с» |
| Coinbase | [317799d6…](https://mobbin.com/screens/317799d6-d0c5-4572-87a0-de614cffb0dc?utm_source=claude-code&utm_medium=ai-assistant&utm_source_platform=mcp) | узкий рельс иконок; информационный баннер; пустое состояние дока | рельс рабочих пространств; баннеры режимов (10 §10); пустые состояния без нулей |
| Kraken | [75a2fce0…](https://mobbin.com/screens/75a2fce0-ab46-47e8-9c6e-e0bfc9000c9a?utm_source=claude-code&utm_medium=ai-assistant&utm_source_platform=mcp) | панели со вкладками, «+» и «развернуть» | вкладки внутри слотов (10 §2.1). Произвольное добавление панелей не берём |
| OKX | [c3ca83ef…](https://mobbin.com/screens/c3ca83ef-f1de-4703-abbf-aa02ff6fa1ff?utm_source=claude-code&utm_medium=ai-assistant&utm_source_platform=mcp) | заметная плашка «Demo trading» | баннеры ДЕМО, СИМУЛЯЦИЯ, ВОСПРОИЗВЕДЕНИЕ ФАЙЛА, РЕПЛЕЙ IRACING — не закрываются, пока режим активен |

### 3.2. Мониторинг и наблюдаемость

| Приложение | Ссылка | Паттерн | В Race Control |
|---|---|---|---|
| WRITER | [32414e6a…](https://mobbin.com/screens/32414e6a-da6f-44d3-bf38-bcf415fb544f?utm_source=claude-code&utm_medium=ai-assistant&utm_source_platform=mcp) | пресеты диапазона времени; линии P90 / P95 / P99 | 30 мин / 2 ч / 6 ч / Стинт / Гонка (10 §6.1). Вместо линий перцентилей — полоса медианы класса ± разброс |
| Vercel | [900a1f2b…](https://mobbin.com/screens/900a1f2b-eb37-43b0-9992-3533b4d91c7d?utm_source=claude-code&utm_medium=ai-assistant&utm_source_platform=mcp) | чипы фильтров запроса; подсказка по корзине на графике; спарклайн в строке | сегменты классов и «Только watchlist»; подсказка с происхождением (09 §6.9). Спарклайн в строке не берём: в строке 24 px при 4 Гц это шум, тренд — колонка LT-18 |
| Supabase | [2c76143f…](https://mobbin.com/screens/2c76143f-5288-4d09-bae5-8715c5a17d56?utm_source=claude-code&utm_medium=ai-assistant&utm_source_platform=mcp) | графики друг под другом с одинаковой осью X | общая `ChartTimeAxis`: дорожки, темп, отрыв (10 §6.1) |
| Sentry | [6ab05b5f…](https://mobbin.com/screens/6ab05b5f-3384-492f-882b-bf2aa462a2f8?utm_source=claude-code&utm_medium=ai-assistant&utm_source_platform=mcp) | график и рядом ранжированная таблица | «Анализ»: графики слева, сравнение команд справа |
| Modal | [8d4aae1f…](https://mobbin.com/screens/8d4aae1f-56e1-474d-9151-2e2a59b6c262?utm_source=claude-code&utm_medium=ai-assistant&utm_source_platform=mcp) | гистограмма над таблицей с фильтром по статусу; управление «live» и шагом | история визитов с фильтрами «Все 307 / Не наблюдались 101 / …»; режим «● Сейчас» на оси |
| Braintrust | [ed03194f…](https://mobbin.com/screens/ed03194f-3d9c-4190-b0b2-dbff3ad4a255?utm_source=claude-code&utm_medium=ai-assistant&utm_source_platform=mcp) | меню панели с «Export data»; состояние «No data» | экспорт из панели (A); «мало данных: 2 круга» вместо пустого графика |

### 3.3. Плотные таблицы

| Приложение | Ссылка | Паттерн | В Race Control |
|---|---|---|---|
| Retool | [90acc70b…](https://mobbin.com/screens/90acc70b-2f91-42a9-96a0-2e49e3811f9d?utm_source=claude-code&utm_medium=ai-assistant&utm_source_platform=mcp) | конструктор фильтров, счётчик результатов, выгрузка | счётчики в сегментах и фильтрах; «Экспорт CSV» истории визитов (A). Конструктор не берём |
| Basedash | [3c0665b0…](https://mobbin.com/screens/3c0665b0-f64a-450f-bcaf-d724ba20f717?utm_source=claude-code&utm_medium=ai-assistant&utm_source_platform=mcp) | выбор колонок с поиском | окно выбора колонок (10 §4.2) |
| Rows | [ad7a2d7d…](https://mobbin.com/screens/ad7a2d7d-27cc-46b6-9ad4-339601258804?utm_source=claude-code&utm_medium=ai-assistant&utm_source_platform=mcp) | условный фильтр | не берём: в гонке нужны готовые фильтры, а не построение условий |
| Amplitude | [d654b329…](https://mobbin.com/screens/d654b329-4208-4c68-bc48-e1cb535e44f3?utm_source=claude-code&utm_medium=ai-assistant&utm_source_platform=mcp) | меню в шапке колонки; подпись «Data from 36 min ago» | сортировка и скрытие из шапки; подпись возраста данных — чип свежести и строка подсказки (09 §3.2) |
| Attio | [3c2d207c…](https://mobbin.com/screens/3c2d207c-037e-495b-b6c8-50fe3045ed0c?utm_source=claude-code&utm_medium=ai-assistant&utm_source_platform=mcp) | закреплённая первая колонка; итог под колонкой; скрытие колонки | закреплённая группа Кл / ★ / № / Команда (10 §4.3); итоги — блок «Покрытие наблюдений» |
| Twenty | [378afbed…](https://mobbin.com/screens/378afbed-05be-40c9-9cad-0ecc6c36f8cd?utm_source=claude-code&utm_medium=ai-assistant&utm_source_platform=mcp) | чипы фильтров; «Save as new view»; итоги, включая долю пустых | «Свой (на основе Стратегии)»; доля пустых → доля ненаблюдённых визитов (33 % в макете) |

### 3.4. Временные шкалы

| Приложение | Ссылка | Паттерн | В Race Control |
|---|---|---|---|
| Plane | [5f63b05f…](https://mobbin.com/screens/5f63b05f-bf4c-44d9-89c1-556204c5231a?utm_source=claude-code&utm_medium=ai-assistant&utm_source_platform=mcp) | масштаб диаграммы Ганта; кнопка «Today»; подсвеченная текущая колонка | пресеты оси, «● Сейчас», линия «сейчас» и тень будущего |
| Wrike | [3d3a349f…](https://mobbin.com/screens/3d3a349f-8fbb-4065-b353-c8f125fefb5f?utm_source=claude-code&utm_medium=ai-assistant&utm_source_platform=mcp) | полосы-заголовки групп; красная линия «сегодня»; ромбы вех | группы дорожек (мы, выбранная, ★, ±2 Net); отметки питов и треугольник смены пилота. Красную линию не берём: красный зарезервирован за «плохо», линия «сейчас» золотая |
| Asana | [00f987f3…](https://mobbin.com/screens/00f987f3-2f97-4563-b801-c395a3b8fc2a?utm_source=claude-code&utm_medium=ai-assistant&utm_source_platform=mcp) | дорожки; тост «Undo» | дорожка на машину (S-06); тост отмены отметки (09 §6.10) |
| Miro | [0e0bae61…](https://mobbin.com/screens/0e0bae61-13e4-40e6-a0f3-7d9b37bc06b8?utm_source=claude-code&utm_medium=ai-assistant&utm_source_platform=mcp) | пунктирные вертикали вех | вертикали: перекрестие, закреплённый курсор времени |
| Airtable | [286aa805…](https://mobbin.com/screens/286aa805-8d70-4bcf-b636-7acd6387a630?utm_source=claude-code&utm_medium=ai-assistant&utm_source_platform=mcp) | полосы с текстом статуса внутри; строка среднего | инициалы пилота на полосе стинта; полоса медианы класса |

### 3.5. Ленты активности

| Приложение | Ссылка | Паттерн | В Race Control |
|---|---|---|---|
| incident.io | [f0f12826…](https://mobbin.com/screens/f0f12826-61d2-4dd0-a57e-c84f3db62f88?utm_source=claude-code&utm_medium=ai-assistant&utm_source_platform=mcp) | колонка времени слева; свёрнутые паузы «2 hours later…»; «next update expected» | колонка времени ленты; «9 мин без событий»; «пересчёт 3 с назад», «наш пит 362–364» |
| Better Stack | [4c651809…](https://mobbin.com/screens/4c651809-caad-4824-af3f-248d63e18c2a?utm_source=claude-code&utm_medium=ai-assistant&utm_source_platform=mcp) | действующее лицо + предложение + время справа | строка события: «#77 Kestrel Autosport въехал · визит 14 · соперник ±2» (09 §6.6) |
| GitLab | [b86a07bd…](https://mobbin.com/screens/b86a07bd-de40-4ec9-ab9c-a98a462b71fe?utm_source=claude-code&utm_medium=ai-assistant&utm_source_platform=mcp) | вкладки; правая панель редактируемых свойств; «Add new timeline event»; теги событий | вкладки S-05; заметка к команде; теги типов ПИТ, NET, ✎, ПИЛОТ, ⚠, ФЛАГ, СТРАТ |
| Plain | [03143e01…](https://mobbin.com/screens/03143e01-39f7-4352-a836-041ff5e3260e?utm_source=claude-code&utm_medium=ai-assistant&utm_source_platform=mcp) | три панели; подсказки клавиш на действиях | три зоны «Пит-уолла» (очередь, монитор и таблица, история и события); клавиши 1–0 на кнопках отметок |

### 3.6. Watchlist

| Приложение | Ссылка | Паттерн | В Race Control |
|---|---|---|---|
| Fey | [e6774f81…](https://mobbin.com/screens/e6774f81-b465-4de5-9020-eb7dfca726f5?utm_source=claude-code&utm_medium=ai-assistant&utm_source_platform=mcp) | тёмный компактный watchlist; чипы периода; список предстоящего | фильтр ★; список «Скоро в боксы ≈» по окнам пита |
| Kraken | [15074da3…](https://mobbin.com/screens/15074da3-efca-4b69-ac7a-52b3188fab51?utm_source=claude-code&utm_medium=ai-assistant&utm_source_platform=mcp) | палитра команд ⌘K; спарклайны | Ctrl+K: поиск машины и команды (`CommandPalette`) |
| OKX | [e1788cb5…](https://mobbin.com/screens/e1788cb5-4baf-4097-966e-527f1193cc64?utm_source=claude-code&utm_medium=ai-assistant&utm_source_platform=mcp) | колонка со звёздочкой; выдвижная панель фильтров по диапазону | колонка ★ (S). Выдвижную панель не берём: закрывает данные |
| Uniswap | [7c1bb7cf…](https://mobbin.com/screens/7c1bb7cf-80d2-48d7-aa2e-82fb152cfc08?utm_source=claude-code&utm_medium=ai-assistant&utm_source_platform=mcp) | раскрываемые родительские и дочерние строки; стрелка сортировки | группировка по классам; ▲/▼ в шапке |

### 3.7. Сравнение

| Приложение | Ссылка | Паттерн | В Race Control |
|---|---|---|---|
| Intercom | [d0943ef0…](https://mobbin.com/screens/d0943ef0-31f0-4bf4-9f20-c24b8fc0fa85?utm_source=claude-code&utm_medium=ai-assistant&utm_source_platform=mcp) | одинаковые цвета серий на всех графиках | цвет закреплён за командой во всех панелях (09 §2.6) |
| Profound | [8dfd92df…](https://mobbin.com/screens/8dfd92df-f43e-4951-8c89-d1f23e3cddbf?utm_source=claude-code&utm_medium=ai-assistant&utm_source_platform=mcp) | «vs. previous period»; разницы прямо в строке | сдвиги в «Почему изменилось»: «▲ 1», «шире», «+1 кр» |
| Vapi | [1bd5c747…](https://mobbin.com/screens/1bd5c747-466a-4a3e-9b8c-5aab2b05cfbc?utm_source=claude-code&utm_medium=ai-assistant&utm_source_platform=mcp) | сохранённые доски: клонировать, переименовать | свои пресеты колонок и раскладки (`WorkspaceLayout`) |
| Pinterest | [eddd7e37…](https://mobbin.com/screens/eddd7e37-bc02-436e-aaa4-031b14631452?utm_source=claude-code&utm_medium=ai-assistant&utm_source_platform=mcp) | вкладка «Compare»: два селектора с цветом, парные столбцы, «Export CSV» | слоты сравнения «#17 мы / #8 / #31 / + ещё — максимум 3» с цветом серии; экспорт (A) |

### 3.8. Панели подробностей

| Приложение | Ссылка | Паттерн | В Race Control |
|---|---|---|---|
| Square | [af6a9d55…](https://mobbin.com/screens/af6a9d55-8c5c-41b5-b742-edea7495065c?utm_source=claude-code&utm_medium=ai-assistant&utm_source_platform=mcp) | выезжающая справа панель подробностей | идея «подробности рядом со списком» → S-05 в фиксированном слоте. Выезжающую панель не берём: закрывает таблицу |
| Mixpanel | [3099958d…](https://mobbin.com/screens/3099958d-8328-4c5f-aff0-4d190e981c3b?utm_source=claude-code&utm_medium=ai-assistant&utm_source_platform=mcp) | раскрываемая панель подробностей | сворачивание S-04 до компактной очереди в «Стратеге» |
| Twenty | [ddc70bb6…](https://mobbin.com/screens/ddc70bb6-5a08-444c-8ef8-a12a0050a428?utm_source=claude-code&utm_medium=ai-assistant&utm_source_platform=mcp) | подробности со вкладками; сворачиваемые группы; клавиша открытия | вкладки S-05 (Обзор, Стинты, Визиты, Пилоты, Заметки); Enter открывает карточку |
| Navattic | [79a31934…](https://mobbin.com/screens/79a31934-4ca2-4700-86a5-c180fa735404?utm_source=claude-code&utm_medium=ai-assistant&utm_source_platform=mcp) | плитки сводки; мини-лента событий | плитки «Стинт / Визитов / Стоянка ○ / Чистый темп» и последние визиты в S-05 |

### 3.9. Алерты

| Приложение | Ссылка | Паттерн | В Race Control |
|---|---|---|---|
| incident.io | [17cf085a…](https://mobbin.com/screens/17cf085a-f013-4461-832f-b1c914b0d153?utm_source=claude-code&utm_medium=ai-assistant&utm_source_platform=mcp) | таблица алертов с точкой статуса и плашкой приоритета | теги типа в ленте; чипы причин приоритета в карточках очереди |
| Sentry | [3f302b42…](https://mobbin.com/screens/3f302b42-c710-4b24-a157-2abcf8767753?utm_source=claude-code&utm_medium=ai-assistant&utm_source_platform=mcp) | список правил алертов | настройки алертов и «тихий режим» ([04 §7.4](04-PRODUCT-REQUIREMENTS.md)) |
| Stripe | [1d54a8a8…](https://mobbin.com/screens/1d54a8a8-7019-48a2-bb04-31e3e673b6d5?utm_source=claude-code&utm_medium=ai-assistant&utm_source_platform=mcp) | переключатель «активно», порог, «последний раз сработал», тост | правило алерта: вкл/выкл, порог ([07 §4.4](07-STRATEGY-MATHEMATICS.md)), время последнего срабатывания; тост подтверждения |
| Navan | [9090b7f2…](https://mobbin.com/screens/9090b7f2-2386-4f04-8be9-04392be229f7?utm_source=claude-code&utm_medium=ai-assistant&utm_source_platform=mcp) | раскрываемые карточки важности с действиями | карточка наблюдения с кнопками отметок прямо в карточке |

### 3.10. «Live race leaderboard» — не по теме

| Приложение | Ссылка | Итог |
|---|---|---|
| Retool | [937d0ba2…](https://mobbin.com/screens/937d0ba2-6711-4a51-ac9e-22d4ab4be2db?utm_source=claude-code&utm_medium=ai-assistant&utm_source_platform=mcp) | не моторспорт, паттернов не взято |
| Contra | [18b0e8b5…](https://mobbin.com/screens/18b0e8b5-1310-4fc2-9bf4-49dee5da1810?utm_source=claude-code&utm_medium=ai-assistant&utm_source_platform=mcp) | не моторспорт, паттернов не взято |
| Canva | [3432c373…](https://mobbin.com/screens/3432c373-0eaf-4821-a335-4fdb7b55f56a?utm_source=claude-code&utm_medium=ai-assistant&utm_source_platform=mcp) | не моторспорт, паттернов не взято |
| Uniswap | [b4082215…](https://mobbin.com/screens/b4082215-0ada-4c53-859f-28365ed54bfd?utm_source=claude-code&utm_medium=ai-assistant&utm_source_platform=mcp) | не моторспорт, паттернов не взято |

## 4. Источники по моторспорту

Открытые страницы, прочитаны в этой сессии 2026-12-05. Ниже — пересказ приёмов, а не цитаты. Содержимое страниц может измениться.

| Источник | Паттерны | В Race Control |
|---|---|---|
| [24h-lemans.com: гид по Live Timing](https://www.24h-lemans.com/en/news/live-timing-at-the-24-hours-of-le-mans-a-handy-guide-59698) | **Колонки:** позиция, полоса статуса, № и класс, команда и пилот, машина, марка шин, позиция в классе, лучший круг, отрыв, секторы, последний круг, макс. скорость, круги, питы. **Статус цветом:** на трассе, пит-лейн, круг выезда, остановилась. **Цвет номера = класс.** Смена пилота — по транспондеру. Подтверждённое время — белое, неподтверждённое — серое. Личный лучший — зелёный, абсолютный — фиолетовый. Режим «Expert» с секторами. Фильтр «All categories». Выбор машины в строке или на карте | набор и порядок колонок LT; цвет класса у номера; зелёный и фиолетовый ◆ (09 §2.4); «Muted» для неподтверждённого и медленного; фильтр классов; выбор в таблице или на карте S-09. Статус у нас всегда с текстом (ПИТ, БОКС, ВЫЕЗД), золото — как в оверлеях |
| [24h-lemans.com: Live Timing Pro 2026](https://www.24h-lemans.com/en/news/2026-24-hours-of-le-mans-enjoy-the-race-even-more-thanks-to-live-timing-pro-60702) | карта со всеми машинами; сравнение пилот против пилота; изменение позиций по часам; флаги, нейтрализации, сообщения дирекции, обгоны, лента ключевых событий; выбор одного класса или своей подборки | S-09; сравнение до трёх команд (S-08, S-11); S-10 с флагами; фильтр класса и watchlist. «Позиции по часам» — кандидат в Optional для «Анализа» |
| [MultiViewer: Race Trace](https://multiviewer.app/docs/usage/race-trace) | проекции «отрыв от лидера», «отклонение от среднего», «отрыв от пилота»; цвета команд сплошные и пунктирные; подсказка сразу для всех; фильтр Top 3/5/10; автоскрытие границ оси; «только последние круги»; честное предупреждение, что график неточен и не для одной лишь стратегии | график «Отрыв от #17 (мы)» — проекция «отрыв от пилота» с поправкой на питы и подписью «≈»; подсказка по всем сравниваемым; вместо Top N — набор дорожек «мы, выбранная, ★, ±2 Net»; пресеты диапазона; подписи «оценка» и «расчёт» вместо скрытой точности |
| [MultiViewer](https://multiviewer.app/) | карта с флагами секторов; сообщения дирекции с фильтром по типу; возраст шин в кругах, по клику — история стинтов | фильтры ленты S-10 по типу; колонка «Шины ✎», по клику — вкладка «Визиты» в S-05 |
| [iRacePlan: Stint Planner](https://iraceplan.com/blog/introducing-the-stint-planner-revolutionize-your-race-strategy-with-iraceplan-s-most-powerful-tool-yet) | несколько вариантов стратегии; совместная работа команды; база стратегий | What-If (A) — сравнение вариантов своего плана. Совместная работа вне объёма: Relay исключён ([04 §9](04-PRODUCT-REQUIREMENTS.md)) |
| [iRacing: данные стинта в Cosworth Pi Toolbox](https://www.iracing.com/?p=289765) | данные стинта: кругов в последнем стинте, круг пита, расход топлива | своя карточка топлива и стинта: измеренный расход, кругов в стинте, круг пита |
| [Fanatec: стратегия питов в sim racing](https://fanatec.com/explorer/games/gaming-tips/pit-stop-strategy-in-endurance-sim-racing) | расход на круг, кругов на стинт, число стинтов, таблица в Excel | плитки плана в S-03 заменяют таблицу Excel: измеренные значения + диапазоны вместо ручных чисел |

## 5. Три концепции и выбор

Схемы: [design/concepts.png](design/concepts.png).

- **A. Motorsport Pit Wall** — экран как на пит-уолле:
  - одна большая «башня» тайминга на всю ширину;
  - полоса статуса сверху;
  - карта и сообщения дирекции справа;
  - бегущая строка событий.
- **B. Professional Trading Terminal** — много плотных панелей со вкладками:
  - watchlist;
  - график с вкладками;
  - «лестница» Net;
  - лента событий;
  - командная строка;
  - горячие клавиши на всё.
- **C. Modern Analytics Workspace** — рабочее пространство аналитики:
  - рельс разделов;
  - строка фильтров и периодов;
  - графики с общей осью;
  - таблица;
  - контекстная панель справа.

Оценки 1–5 — экспертное суждение, а не измерение. Критерии — восемь вопросов [04 §2](04-PRODUCT-REQUIREMENTS.md) и ограничения WPF без сторонних библиотек.

| Критерий | A | B | C |
|---|---|---|---|
| Ответов из 8 без прокрутки при 1920 × 1080 | 5/8 | 7/8 | 6/8 |
| Плотность данных | 4 | 5 | 2 |
| Ответ за один взгляд пилоту | 4 | 2 | 3 |
| Обучаемость | 4 | 2 | 4 |
| Место для диапазонов и объяснений | 2 | 3 | 5 |
| Стоимость в WPF без библиотек (больше = дешевле) | 3 | 1 | 4 |

Почему так:
- **A — 5/8.** Колонки башни отвечают на Q1–Q5. Для Q6 (топливо), Q7 (выезд) и Q8 («почему изменилось») места нет: башня занимает всё. В колонках нет места для диапазонов и объяснений — отсюда 2. Взгляд пилота — 4: язык знаком по трансляциям.
- **B — 7/8.** Панели вмещают почти всё. Но Q3 (окна) и Q4 (шины) живут на разных вкладках нижней панели и одновременно не видны. Плотность максимальная. Взгляд и обучаемость хуже: много одинаковых панелей, смысл держится на памяти пользователя. Свободный docking в WPF без библиотек — самый дорогой вариант, отсюда 1.
- **C — 6/8.** Крупные карточки KPI и воздух забирают место у таблицы: колонки окон пита и шин не помещаются, Q3 и Q4 — за прокруткой. Зато есть контекстная панель и общая ось для диапазонов и объяснений — 5. Фиксированные слоты дёшевы в WPF — 4.

**Выбор — смесь C + A + B:**
- **C — каркас:** рельс шести пространств, фиксированная сетка слотов, общая ось времени и выбор команды, контекстная панель. Это даёт место для диапазонов, объяснений и происхождения — главное для честности данных — и дешёвую раскладку.
- **A — ядро:** большая таблица тайминга в центре, полоса состояния гонки, язык статусов и цвета классов. Таблица отвечает на Q1–Q5 за один взгляд.
- **B — приёмы:** плотность 24 px на строку, Ctrl+K, клавиши 1–0 для отметок, лента событий, вкладки внутри слотов.

Что не берём:
- свободный docking из B;
- крупные KPI-карточки и воздух из C;
- «всё в колонках башни» из A.

Итог на макете [design/strategist.png](design/strategist.png): все восемь ответов на одном экране. Это проверка раскладки, а не работающего интерфейса. Критерий приёмки — UX-01 в [10 §8](10-UI-UX-SPECIFICATION.md).

## 6. Антипаттерны

| Не делаем | Почему | Вместо |
|---|---|---|
| Вид «генерированной админки»: градиенты, свечение, большие скруглённые карточки с тенью, эмодзи-иконки | шум, ниже плотность, выглядит как шаблон | матовый графит, разделители 1 px, значки-геометрии (09 §8) |
| Крупные KPI-карточки с воздухом | при 1920 × 1080 не помещаются 8 ответов | плитки 19–22 px в S-03, по 4 в ряд |
| Спарклайн в каждой строке | шум при 4 Гц, мало пользы в 24 px | колонка тренда (A) и график S-08 |
| Свободный docking, плавающие панели | дорого в WPF, панели теряются, снимки несравнимы | слоты со вкладками |
| Выезжающие поверх данных панели | закрывают таблицу в момент, когда она нужна | фиксированный слот S-05 |
| Красная линия «сегодня» | красный зарезервирован за «плохо» | золотая линия «сейчас» |
| Статус только цветом (как в публичном тайминге) | дефицит цветового зрения, взгляд с прямой | текстовый тег + цвет |
| Проценты вероятности («73 % победа») | модель не откалибрована ([03 §5](03-SDK-CAPABILITY-MATRIX.md)) | диапазоны и сценарии |
| Автопереключение камеры на машину в фокусе | запрещено ([02](02-IRACING-COMPLIANCE.md)) | строка-напоминание в «Пит-уолле» |
| Вторая ось Y | читается неверно | два графика на общей оси времени |

## 7. Ограничения исследования

- **Mobbin.** Нет моторспорта, нет нативных настольных приложений; поиск семантический (§2). Паттерны перенесены по смыслу, их удобство в гонке не проверено.
- **Моторспорт.** Источники — публичные страницы. «Live Timing Pro 2026» — анонс продукта: функции описаны так, как их описывает издатель, и не проверены.
- **Никакие данные пользователя никуда не загружались.**
  - Запросы в Mobbin содержали только общее описание задачи.
  - Записи, имена, снимки ApexHUD в Mobbin и другие сервисы не отправлялись.
  - Сохранения и коллекции в Mobbin не создавались.
- **Оценки §5 — суждение.** Проверка пользователями рекомендуется ([10 §8](10-UI-UX-SPECIFICATION.md)), но условием приёмки не является.
