# COMPUTER_USE — computer-use полка: локальный десктоп + QCP-удалёнка

> **Статус: анализ + предложение (2026-12-25).** Решения владельца не приняты —
> открытые вопросы в §8. Источник: разбор QP-полки (`src/QwenPlayground.App/Desktop/`,
> `qcp/modules/remote/`, `qcp/docs/QCP.md` + `QCP-MODULE.md`) и инвентарь Shoggoth
> (tools-inventory.md §4, TOOL_SHELVES.md, BROWSER.md, DESIGN.md §16.6/§18.5).
>
> Этот документ — тот самый «отдельный брейншторм про внешние полки/адаптеры
> (аналог QCP)», который TOOL_SHELVES §1.2 отложил за скобки скелета полок.

## 0. Резюме

«Computer use» на полке QP — это **две сущности**:

1. **Локальная desktop-полка** (`App/Desktop/`, 10 тулз): Win32-скриншоты, мышь,
   клавиатура, окна. Принцип **perceptual action** — каждое действие возвращает
   скриншот с виртуальным курсором (модель видит, куда навела/нажала).
2. **`remote` — QCP-модуль** (`qcp/modules/remote/`, 25 тулз): то же самое, но на
   **удалённой машине** (shell, файлы, десктоп, ConPTY), QCP-протокол поверх
   TCP/WebSocket, модель безопасности (ручной гейт, токен, гарды, аудит, WebUI-пульт,
   Cloudflare-туннель).

**Предложение для Shoggoth — две волны:**

- **Волна 1 — локальная desktop-полка** (`ToolGroup.Desktop`): нативные Win32-тулзы
  по образцу браузерного паттерна (IDesktopHub в Core → Win32DesktopHub в
  Infrastructure → тулзы захватывают хаб замыканием). Главное новое по сравнению с QP:
  **лок/аренда десктопа** — десктоп эксклюзивный ресурс, а Shoggoth мультиагентный.
- **Волна 2 — QCP-клиент** (`config/qcp.json`, тулзы `{module}_{tool}`): подключение
  внешних QCP-модулей — QP-шного `remote` (контроль соседнего компа) и `sandbox3d`
  (3D-моделирование для геймдев-агентов), будущих периферий. BIN-кадры → StageImage,
  events → wake.

Волна 1 независима и даёт немедленную ценность (плейтест игр, GUI-приложения без CLI).
Волна 2 открывает удалёнку и периферии. Порядок — на решение владельца (§8.1).

## 1. Что на полке QP

### 1.1 Локальная desktop-полка (App/Desktop)

10 тулз, Win32 P/Invoke (user32.dll): `SetCursorPos`/`GetCursorPos`, `mouse_event`,
`SendInput` (клавиатура), `EnumWindows`/`GetWindowRect`/`WindowFromPoint`/
`SetForegroundWindow`, захват экрана (`Graphics.CopyFromScreen`).

| Тулз | Что делает |
|---|---|
| `desktop_screenshot` | Весь виртуальный экран (все мониторы) → PNG, приложен к ответу |
| `desktop_grid_screenshot` | То же + координатная сетка (синие линии каждые 200px + подписи) |
| `desktop_move(x,y)` | Навести курсор + доложить окно под точкой + скриншот («hover to inspect») |
| `desktop_click(x,y,button,clicks)` | Клик (движение → клик → пауза 300мс → скриншот) |
| `desktop_scroll(x,y,delta)` | Скролл колесом + скриншот |
| `desktop_drag(x1,y1,x2,y2,button)` | Перетаскивание + скриншот |
| `desktop_type(text)` | Unicode-ввод (layout-independent) + скриншот |
| `desktop_key(key,modifiers)` | Клавиша/комбинация (ctrl/shift/alt/win) + скриншот |
| `list_windows` | Видимые окна (заголовок/класс/границы/активное) |
| `focus_window` | Вывести окно на передний план по части заголовка |

Ключевые паттерны:

- **Perceptual action**: наблюдение вшито в действие — модель не просит «покажи
  результат», оно приходит автоматически. Это референс-реализация всего computer-use
  подхода QP (master-design §1.1: «harness — cockpit, OS for computer-use»).
- **Виртуальный курсор**: PNG-курсор Qwen (96×72, хотспот 34,15) рисуется на скриншоте
  в точке действия — видно, куда наведён/нажат курсор; фолбэк — прицел.
- **Сетка координат** (`grid_screenshot`): workflow точного прицеливания —
  grid → прочитать координаты цели → move (прицел) → click (выстрел).
- **Pixel-perfect**: координаты скриншота == координаты ввода (весь виртуальный экран).
- **Unicode-ввод** не зависит от раскладки клавиатуры.

### 1.2 `remote` — QCP-модуль удалённого контроля машины

Модуль **живёт на удалённой машине**; харнесс не может его запустить, поэтому
подключается как **TCP/WS-клиент** (`QcpServerConfig.Url = tcp://host:port` или
`wss://...`). QCP транспорт-агностичен — framing/handshake/events не отличаются от
stdio-модулей, меняется только канал. Идея владельца: «ты сам мог пользоваться
ресурсами соседнего компа» (например, эмулятором мобильных, который не запускается
локально).

25 тулз в четырёх группах:

| Группа | Тулзы |
|---|---|
| Shell | `shell` (cmd/sh; таймаут 120с/кап 3600с; stdout/stderr кап 10МБ на поток; дренуаж после выхода) |
| Файлы | `read_file`, `write_file`, `list_dir`, `grep`, `glob`, `get_file`, `put_file` (кап transferring 40МБ) |
| Десктоп | `screenshot` (BIN-кадр + виртуальный курсор), `move`, `click`, `scroll`, `drag`, `type`, `key`, `list_windows`, `focus_window`, `info_at_point`, `cursor_pos`, `whoami` |
| Консоль | `pty_start`, `pty_send`, `pty_read`, `pty_stop`, `pty_list` (ConPTY; логи в %LOCALAPPDATA%) |

Модель безопасности (R6a/R6b):

- **Ручной гейт**: сервер выключен, пока владелец не нажмёт «Активировать» в WebUI;
  опциональный **токен в auth-кадре** хендшейка (модуль ждёт ≤10с < таймаут харнесса 15с).
- **Гарды**: CSRF (state-changing POST: чужой Origin → 403, тело только application/json),
  Host (DNS-rebinding: принимается только Host 127.0.0.1/localhost/[::1]),
  **WS Origin** (браузеры считают 127.0.0.1 trusted-origin — без гарда ЛЮБАА webpage
  могла подключиться к ws://127.0.0.1 и получить shell/десктоп).
- **Кап подключений** (16) — страховка от resource exhaustion.
- **Аудит-лог** каждого вызова (best-effort: логирование никогда не роняет вызов).
- **WebUI-пульт** (HttpListener, бинд 127.0.0.1): live-превью экрана (~2с), статус,
  аудит, управление гейтом, список подключений, лог событий гейта.
- **Cloudflare quick tunnel**: модуль сам поднимает cloudflared → публичный
  `wss://<random>.trycloudflare.com` (WS-транспорт, потому что сырой TCP туннель не
  прокидывает). Токен обязателен для реального доступа: эфемерный URL — obscurity,
  а не защита.

### 1.3 QCP-протокол (что нужно клиенту)

Полная спека: `qcp/docs/QCP.md` (дизайн) + `QCP-MODULE.md` (developer guide). Кратко:

- **Framing**: `[4-byte LE len][1-byte kind][payload]`; kind: `0x01`=JSON envelope,
  `0x02`=BIN. Кап кадра 64МБ — **общие константы** `qcp/shared/QcpProtocolLimits.cs`:
  ОДИН файл, компилируемый и в харнесс, и в модуль; значения запинены тестами на обеих
  сторонах (история расхождения 128 vs 64МБ — багхант-итерация 2, H1).
- **BIN-кадр**: `[1-byte mime][2-byte LE id_len][id][raw]`; mime: 1=png, 2=glb, 3=obj,
  4=stl, 5=txt, 0=unknown. Бинарь — не base64-in-JSON. Привязка к envelope по `id`
  (порядок в потоке не важен).
- **Envelope**: `{id, type, ref, chat, name, payload, binary_refs}`; типы:
  `capabilities` (первое сообщение, таймаут 15с), `request`, `response`, `event`,
  `state`, `query`.
- **capabilities**: tools (name/description/JSON Schema), events (флаг `wake`),
  state, shelf (short/long). Тулзы становятся `{module}_{tool}` — парсятся по первому
  подчёркиванию, поэтому имя модуля не должно содержать `_`.
- **events/wake**: модуль может разбудить агента (busy-guard: агент mid-turn → wake
  дропается); `error` всегда будит.
- **ambient state**: однострочный статус в `<state>`-блоке агента (label `qcp:<module>`)
  — виден без tool call.
- **reverse query**: модуль спрашивает харнесс (`chat.status`/`chat.focused`/`chat.list`)
  — read-only.
- **chat GUID**: модуль видит, из какого чата пришёл запрос.

### 1.4 Ключевые принципы полки (что крадём)

1. **Perceptual action** — наблюдение вшито в ответ на действие.
2. **Pixel-perfect** — координаты скриншота == координаты ввода.
3. **whoami** — якорь «тут/там»: какую машину я контролирую (критично для удалёнки).
4. **Лимиты в одном файле** + запинены тестами (`Limits.cs` + `QcpProtocolLimits.cs`).
5. **Аудит best-effort** — логирование никогда не роняет вызов.
6. **Честная безопасность** — URL-obscurity не защита; токен обязателен; гейт ручной.
7. **InvariantCulture везде** (ru-RU локаль: `float.TryParse("0.9")` падает — грабля QP).

## 2. Shoggoth: что уже есть, чего нет

**Есть (готово к использованию):**

- **Полки** (TOOL_SHELVES волны 1–3): `ToolGroup` enum (Core/Browser/Roslyn),
  `ShelfCatalog`, `ActiveShelves` (state.json, write-through), staged-деактивация
  (flush при компакции/смене сервера/реставре), `activate_shelf`/`deactivate_shelf`,
  `DefaultShelves` в профиле, UI-тумблеры. Новая полка = строка enum + строка каталога.
- **Путь perceptual action**: `ToolContext.StageImage` → uploads/ → ChatAttachment →
  AgentLoop инжектит user-сообщение с картинками после батча tool-ответов
  (используют `browser_screenshot` и `load_image`). Картинки только в user-роли.
- **Слоистый паттерн** (браузер, BROWSER.md §4.2): `IBrowserHub` (Core) →
  `PlaywrightBrowserHub` (Infrastructure) → тулзы (Core/Tools/Browser, захват хаба
  замыканием в фабрике Program.cs) → Host (синглтон + WS + API + хуки Kill).
- **Windows-only регистрация**: `if (OperatingSystem.IsWindows())` для PTY
  (Program.cs ~677) — ровно тот же паттерн нужен для десктопа.
- **MCP-регистратор**: `{server}_{tool}` через **пары замыканий** (сплита имён нет —
  грабля QP №2 уже обойдена), коллизия с builtin → warn+skip, `mcp_status`/`mcp_reload`,
  `McpToolSearch`, ленивый реконнект, вкладка «MCP» в настройках.
- **EventLog** (event sourcing — готовый аудит-трейл), **kill switch**, **ToolPolicy**
  (stance/DeniedTools/AllowedTools per-профиль), **лимиты тулз** (config/tools.json +
  UI «Настройки → Инструменты», `ToolLimitTemplates` с плейсхолдерами).
- **Руки уже есть**: файлы (read/write/edit/grep), shell (detach + tree-kill),
  PTY (ConPTY), браузер (Playwright), load_image, webfetch. Десктоп добавляет то,
  чего из этого не получить: **GUI-приложения без CLI** (игры, установщики, эмуляторы,
  графические редакторы) и плейтест «глазами + руками».

**Нет:**

- **Desktop-тулз** — сознательно отложены (tools-inventory §4: «Win32 GUI-автоматизация;
  specialized. Кандидат на плейтест геймдева»; DESIGN §18.5). Этот документ — пересмотр
  решения.
- **QCP-клиент** — MCP есть, QCP нет. DESIGN §16.6 упоминает «MCP/QCP» парой.
- **Лок десктопа** — мультиагентная арбитрация (QP не нужна: single-agent cockpit).

## 3. Главные отличия от QP — что переосмыслить

### 3.1 Мультиагентность: десктоп — эксклюзивный ресурс

QP — один агент, один cockpit. Shoggoth — N агентов, **одна мышь/клавиатура/экран**.
Два агента, кликающих одновременно — хаос. Это главное новое по сравнению с QP, и
единственное по-настоящему новое в архитектуре.

**Решение: глобальный лок/аренда** (паттерн SlotManager/DetachedProcessManager):

- Первый **мутящий** вызов десктоп-тулзы → неявный acquire (лениво, как вкладка браузера).
- **Аренда (lease)**: idle-таймаут (дефолт ~120с, продлевается любым вызовом) →
  авто-release. Агент может «думать» между вызовами — lease щедрый.
- `desktop_release` — явное освобождение.
- Другой агент при занятом локе → честная ошибка «десктоп занят агентом X (осталось
  Ns аренды)» — агент ждёт, просит директора или работает дальше (у него есть shell).
- **Read-only тулзы лок не берут** (screenshot/list_windows/info_at_point/whoami/
  cursor_pos) — наблюдение бесплатно, мутации — эксклюзивны.
- UI: бейдж держателя на ноде агента + «форс-освободить» (kill-switch-паттерн).
- Смерть агента (хук `AgentSupervisor.Kill`, как ClosePage у браузера), пауза проекта
  (`OnPaused`), kill switch → лок освобождается. Рестарт хоста → лок в памяти,
  десктоп свободен (персист не нужен).

Отклонённая альтернатива для v1: **пер-проектный лок** — физический десктоп глобален,
два проекта, кликающих одновременно, — тот же хаос; пер-проектный лок — иллюзия
изолированности. Эволюция — именованные «десктоп-сессии» (отдельная учётка Windows/RDP)
— сложно, не сейчас.

### 3.2 Безопасность: шире, чем shell

Позиция Shoggoth: агенты доверенные (DESIGN §2, YoloMode; «подтверждение — не граница
безопасности» — позиция зафиксирована в ShellTool). Но десктоп шире shell: shell
скаут-нут в ворктри соглашением, десктоп — вся ОС.

Митигации — все из существующих паттернов, новых механизмов не нужно:

- **Opt-in полка**: не рекламируется без активной полки; `DefaultShelves` в профиле или
  агент активирует сам.
- **ToolPolicy**: директор может запретить десктоп-тулзы воркерам (stance/DeniedTools).
- **Windows-only** регистрация (как PTY).
- **EventLog**: каждое десктоп-действие → событие (аудит + журнал UI).
- **UI-превью**: последний скриншот на ноде агента (как browser thumb) — человек видит,
  что делает агент; виртуальный курсор — видно, где «рука».
- **Kill switch** освобождает лок (существующий механизм).

Открытый вопрос (§8.6): рестрикции клавиш/действий (ctrl+alt+del, win, shutdown)?
QP не рестрикционит (доверие). Рекомендация: v1 — чистое доверие + аудит + видимость
(честная позиция QP); конфигурируемый список restricted keys — позже, если плейтест
покажет.

### 3.3 Perceptual action vs экономия токенов

QP desktop: скриншот после **каждого** действия. Shoggoth browser (BROWSER.md §1.6):
**без** автоскриншотов после мутаций («паттерн QP отклонён — экономия токенов; модель
сама решает, когда посмотреть»).

Десктоп отличается от браузера: у него нет дешёвой текстовой альтернативы (у браузера
есть `browser_extract`; у десктопа нет аналога UI Automation). Без фидбэка агент слеп —
это ровно failure-режим bpy (master-design §1.3: «агент вынужден держать всё состояние
сцены в голове»).

**Рекомендация**: автоскриншот после мутящих действий (click/move/type/key/scroll/drag/
focus_window), **даунскейл** (макс ~1280px по ширине) для контроля токенов, config-флаг
`Desktop.AutoScreenshotAfterAction` (дефолт on). После плейтеста — пересмотр (может
выключим, как браузер). Ориентир цены: скриншот 1280px ≈ 1–1.5K токенов зрения; 20
кликов за задачу ≈ 20–30K токенов — заметно, поэтому флаг и даунскейл.

Предусловие: endpoint'ы пула должны поддерживать зрение (мульти модальность Shoggoth:
«модель видит их при поддержке зрения endpoint'а»). Без vision-модели десктоп-полка
полуслепа (остаются только текст: окна, info_at_point, whoami).

### 3.4 Слои и guard-тесты

Ровно по браузерному образцу (BROWSER.md §4.2):

- **Core** (`Core/Desktop/`): `IDesktopHub` (screenshot/mouse/keyboard/windows/lock),
  `DesktopConfig` POCO, состояние лока. **Никакого Win32** (guard-тест: Core TFM no
  `-windows`, нет WindowsDesktop.App).
- **Infrastructure** (`Infrastructure/Desktop/`): `Win32DesktopHub` — P/Invoke
  (user32.dll) + захват экрана (Graphics.CopyFromScreen / System.Drawing.Common) +
  overlay курсора/сетки. Runtime-гейт `OperatingSystem.IsWindows()` (как PtyService).
  System.Drawing.Common — Windows-only пакет, в Infrastructure это допустимо.
- **Core/Tools/Desktop/**: `DesktopTools.cs` — атрибутные тулзы,
  `Group = ToolGroup.Desktop`, захват хаба замыканием (как `BrowserTools.RegisterAll`).
- **Host**: композиция (DesktopHub — синглтон наравне с BrowserHub), UI (бейдж,
  thumb, форс-освободить), API (`/api/desktop/thumb`, `/api/desktop/lock`), хуки
  (Kill, OnPaused).

### 3.5 QCP в контексте Shoggoth (волна 2)

QCP-клиент QP ≈ 120КБ C#: QcpClient (44КБ), QcpServerManager (17КБ), QcpToolRegistrar
(11КБ), QcpService (11КБ), QcpFrame (10КБ), QcpModels (8КБ), WsStream (8КБ), QcpTools
(6КБ), QcpServerConfig (4КБ), QcpStateAnnouncer (1.4КБ). Для Shoggoth — порт с адаптацией:

- **Framing/клиент/менеджер** — портим почти как есть (протокол простой, QCP-MODULE.md
  — полный reference; WsStream для wss://).
- **Регистратор** — паттерн Shoggoth лучше (пары замыканий, без сплита по `_`;
  коллизия → warn+skip): QCP-тулзы регистрируются как MCP-тулзы.
- **BIN-кадры** → `StageImage` (mime=1=png) — путь perceptual action уже есть.
- **events/wake** → `Supervisor.Send(wake: true)` (существует; busy-guard — wake-цикл
  Shoggoth уже умеет: агент mid-turn → сообщение в inbox).
- **ambient state** → у Shoggoth нет state-блока (tools-inventory §3.3) — v1: только UI
  (строчка статуса модуля в вкладке QCP) или inbox-wake; state-блок — отдельный
  брейншторм.
- **reverse query** — v1 не портим (модулям это не критично; `chat.status` можно
  отвечать заглушкой или не отвечать).
- **config/qcp.json** — как mcp.json: `Name`/`Command`/`Args`/`Url`/`Token`/`Enabled`/
  `Description`; stdio-модули (Command) и удалённые (Url tcp:// или wss://).
- **UI** — вкладка «QCP» как «MCP» (статус, тест, переподключение) + тулзы
  `qcp_status`/`qcp_reload`.

Ценность: подключение к QP-шному `remote` (контроль соседнего компа — исходная идея
модуля) и `sandbox3d` (3D-моделирование: 18 тулз с рендерами — геймдев-агенты получают
периферию), будущие периферии. Это и есть «внешние полки» из TOOL_SHELVES §1.2.

## 4. Волна 1 — локальная desktop-полка

### 4.1 Тулзы (~14)

Имена — консистентный префикс `desktop_*` (у QP в локальной полке list_windows/
focus_window без префикса — inconsistency, не копируем):

| Тулз | Параметры | Возврат | Лок |
|---|---|---|---|
| `desktop_screenshot` | — | PNG (StageImage) + текст | нет |
| `desktop_grid_screenshot` | — | PNG с сеткой (200px) + текст | нет |
| `desktop_move` | x, y | инфо окна под точкой + скриншот | да |
| `desktop_click` | x, y, button?, clicks? | текст + скриншот | да |
| `desktop_scroll` | x, y, delta | текст + скриншот | да |
| `desktop_drag` | x1, y1, x2, y2, button? | текст + скриншот | да |
| `desktop_type` | text | текст + скриншот | да |
| `desktop_key` | key, modifiers? | текст + скриншот | да |
| `desktop_focus_window` | title_fragment | текст + скриншот | да |
| `desktop_cursor_pos` | — | x, y | нет |
| `desktop_list_windows` | — | список (title/class/bounds/active) | нет |
| `desktop_info_at_point` | x, y | инфо окна | нет |
| `desktop_whoami` | — | host/OS/user/разрешение | нет |
| `desktop_release` | — | подтверждение release | — |

Опционально: `desktop_status` (кто держит лок, сколько аренды) — для отладки/UI.

### 4.2 Лок/аренда (DesktopLock, Core)

- Состояние: holder (AgentId), acquiredAt, lastActivity; lease (дефолт 120с idle).
- Acquire: неявный в мутящих тулзах; продление — любым вызовом (мутящим или read-only).
- Release: явный (desktop_release), истечение lease, смерть агента, пауза проекта,
  kill switch, рестарт хоста (в памяти — не персится).
- Занят → честная ошибка: «Error: десктоп занят агентом <id> (осталось Ns аренды).
  Подожди, попроси директора или работай через shell.»
- Единственная точка мутации — хаб (паттерн: супервайзер — единственная точка мутации
  полок).

### 4.3 Скриншоты

- Захват: весь виртуальный экран (все мониторы), кап ~100 Мпикс (QP
  Limits.MaxScreenshotPixels).
- Даунскейл для модели (макс ~1280px по ширине) — токены; конфиг.
- Overlay виртуального курсора в точке действия (хотспот из PNG, QP-паттерн);
  фолбэк — прицел.
- Overlay сетки: синие линии каждые 200px + числовые подписи (QP grid_screenshot).
- Путь: temp-файл → `context.StageImage(path)` → uploads/ → user-сообщение после батча
  (паттерн BrowserScreenshotTool; после стейджинга temp удаляется).
- Колесо: 120 юнитов на щелчок, кап на событие (QP Limits.WheelNotchUnits).

### 4.4 Lifecycle

- Хаб — синглтон хоста, ленивая инициализация (до первого вызова Win32-ресурсов нет).
- Смерть агента (`AgentSupervisor.Kill`) → release лока (идемпотентно; как ClosePage).
- Пауза проекта (`ProjectContainer.OnPaused`) → release, если лок держит агент проекта.
- Рестарт хоста: лок не персится — десктоп свободен. Ок.

### 4.5 UI

- Нода агента: 🖥-бейдж (полка активна / лок держится).
- Thumb: последний скриншот (редкий ре-рендер, как browser «небольшая смотрелка»).
- Кнопка «форс-освободить» (kill-switch-паттерн) + счётчик аренды.
- Позже (волна 2 полировки): live-превью + takeover человека (форвард клавиатуры/мыши —
  паттерн browser-overlay.js, WS `/ws/desktop/{agentId}`; пароль/капча проходят мимо
  модели — как в браузере, BROWSER.md §1.8/§1.12).

### 4.6 Лимиты (config/tools.json → секция Desktop)

| Параметр | Дефолт |
|---|---|
| `AutoScreenshotAfterAction` | true |
| `ScreenshotMaxWidth` | 1280 |
| `ScreenshotMaxPixels` | 100 000 000 |
| `LockLeaseSeconds` | 120 |
| `GridSizePx` | 200 |
| `CursorOverlay` | true |

+ `ToolLimitTemplates` (плейсхолдеры в описаниях) + guard-тесты (конвенция §22.5).

## 5. Волна 2 — QCP-клиент (удалёнка + периферия)

### 5.1 Что портим из QP (`src/QwenPlayground.Core/Qcp/`)

| Файл QP | Что делаем |
|---|---|
| QcpFrame.cs (framing) | Портим как есть (протокол простой) |
| QcpClient.cs (handshake, request/response, events, state, query) | Портим с адаптацией под Shoggoth (без state-блока) |
| QcpServerManager.cs (lifecycle, reconnect, автоперезапуск) | Портим; паттерн как McpServerManager |
| QcpToolRegistrar.cs | **Не портим** — используем MCP-паттерн (пары замыканий) |
| QcpTools.cs (status/reload/disconnect) | Пишем по образцу McpTools |
| QcpServerConfig.cs | По образцу McpServerConfig (+ Token, Url tcp/wss) |
| WsStream.cs (WebSocket→Stream) | Портим (нужен для wss:// и CF-туннеля) |
| QcpStateAnnouncer.cs | Откладываем (нет state-блока) |
| QcpService.cs | Адаптируем: events → Supervisor.Send(wake), BIN → StageImage |

### 5.2 Конфиг и регистрация

- `config/qcp.json` — как mcp.json: `{ "Modules": [ { Name, Enabled, Command, Args,
  Env, Url, Token, Description, AutoRestart } ] }`.
- Имя модуля на wire — без `_` (namespaced-тулы `{module}_{tool}`); наш регистратор
  использует пары замыканий, но валидацию имени оставляем (QP-грабля).
- Тулзы `qcp_status`/`qcp_reload` (как mcp_status/mcp_reload) — Core.
- UI: вкладка «QCP» в настройках (статус модулей, тест, переподключение) — по образцу
  вкладки «MCP».

### 5.3 BIN-кадры / events / state

- **BIN (mime=1=png)** → `StageImage` — perceptual action для удалённых скриншотов
  и рендеров sandbox3d.
- **events (wake: true)** → `Supervisor.Send(agentId, payload, wake: true)` — модуль
  может разбудить агента («build finished», «render ready»). Busy-guard: если агент
  mid-turn — сообщение в inbox (wake-цикл Shoggoth уже это умеет).
- **state** → v1: UI-only (строчка статуса в вкладке QCP); в промпт не идёт (нет
  state-блока).
- **reverse query** → v1: не реализуем (или заглушка `{"busy": false}`).

### 5.4 Безопасность

- **Token** в auth-кадре хендшейка (QCP.md §5.2): `QcpServerConfig.Token` → модуль
  сверяет до capabilities. Хендшейк-таймауты: общие константы (один файл на обе стороны —
  `QcpProtocolLimits.cs`, запинен тестами).
- Удалённые модули (Url tcp:// или wss://) — токен обязателен для реального доступа
  (честная позиция QP: URL-obscurity не защита).
- Гарды (CSRF/Host/Origin) — сторона модуля, не клиента; но если у Shoggoth появится
  WebUI-подобная поверхность — помнить про Host/Origin-гарды (история WS Origin-граба).

## 6. Волны и оценка

| Волна | Что | Оценка |
|---|---|---|
| **1** | Локальная desktop-полка: Core (IDesktopHub, DesktopConfig, DesktopLock, ToolGroup.Desktop + ShelfCatalog, DesktopTools ~14) + Infrastructure (Win32DesktopHub: P/Invoke, захват, overlay) + Program.cs (регистрация под IsWindows) + минимальный UI (бейдж, thumb, форс-освободить) + тесты (схемы, группа, лок-семантика, лимиты) | ~2–3K строк, 2–3 сессии |
| **2** | UI-полировка: live-превью, takeover человека (форвард ввода), настройки в UI | ~1K строк |
| **3** | QCP-клиент: Core/Qcp (frame/client/manager/tools) + config/qcp.json + вкладка UI + qcp_status/qcp_reload + тесты (framing roundtrip, handshake-таймауты, токен, коллизии регистратора) | ~2–3K строк, 2–3 сессии |
| **4** | Подключение периферий: QP `remote` (удалённый десктоп/shell/PTY на соседнем compе), `sandbox3d` (3D-моделирование) — фактически волна 3 + коннект; проверка perceptual action через BIN-кадры | — |

Волна 1 независима (не ждёт QCP) и даёт немедленную ценность: плейтест игр, GUI-
приложения, «глаза + руки» на локальной машине. Волна 3 открывает удалёнку и периферию.

## 7. Грабли QP, которые крадём (чеклист)

- [ ] InvariantCulture для всего float-парсинга (ru-RU локаль).
- [ ] Pixel-perfect: координаты скриншота == координаты ввода.
- [ ] Виртуальный курсор на скриншоте (хотспот) — модель и человек видят, где «рука».
- [ ] Grid-скриншот для точного прицеливания (workflow: grid → координаты → move → click).
- [ ] whoami — якорь «тут/там» (критично для удалёнки).
- [ ] Лимиты в одном файле + запинены тестами.
- [ ] Общие протокольные константы (QcpProtocolLimits) — один файл на обе стороны (волна 3).
- [ ] Аудит best-effort — логирование никогда не роняет вызов.
- [ ] WS Origin-гард (браузеры считают 127.0.0.1 trusted-origin) — волна 3, сторона модуля.
- [ ] Host-гард (DNS-rebinding) — если появится WebUI-поверхность.
- [ ] Кап подключений (resource exhaustion).
- [ ] Кап скриншота (100 Мпикс), юниты колеса (120/щелчок, кап на событие).
- [ ] Имя модуля без `_` (QCP) — валидация при коннекте.
- [ ] Таймауты хендшейка: модуль < харнесс (10с < 15с) — инвариант, запинен тестом.
- [ ] EOF = shutdown (модуль чисто завершается); не крашиться на плохом запросе —
      вернуть text-ошибку.
- [ ] Flush stdout после каждого кадра (если модуль на Python/другом рантайме).

## 8. Открытые вопросы (решения владельца)

1. **Порядок волн**: локальный десктоп сначала (рекомендация) или QCP/удалёнка сначала?
   Если реальная потребность — «контролировать соседний комп» (эмулятор и т.п.), можно
   начать с волны 3.
2. **Автоскриншоты**: on (паттерн QP, perceptual action) или off (паттерн браузера,
   экономия токенов)? Даунскейл до 1280px? Рекомендация: on + даунскейл + флаг,
   пересмотр после плейтеста.
3. **Лок**: глобальный (рекомендация для v1) или пер-проектный? Lease-таймаут (120с)?
4. **Takeover** (форвард клавиатуры/мыши человеку): волна 2 или позже?
5. **QCP-приоритет**: нужно ли подключение к QP-шным remote/sandbox3d сейчас?
6. **Безопасность**: рестрикции клавиш/действий или чистое доверие + аудит
   (рекомендация)?
7. **Кросс-платформенность**: Windows-only для v1 (как PTY)? Linux/macOS-бэкенды
   (IDesktopHub это позволяет) — позже?
8. **Vision-предусловие**: все ли endpoint'ы пула поддерживают зрение? Без vision-модели
   десктоп-полка полуслепа (останутся текст: окна, info_at_point, whoami).

## 9. Связи

- **TOOL_SHELVES**: скелет полок готов; Desktop = новый жилец (строка enum + строка
  каталога). §1.2 «внешние полки/адаптеры (аналог QCP) — отдельный брейншторм» — этот
  документ и есть тот брейншторм (волна 3).
- **BROWSER**: паттерн хаб+тулзы+UI+takeover (волна 1 повторяет §4.2 слои; §1.6
  автоскриншоты — контраст, см. §3.3; §1.8/§1.12 — takeover-протокол).
- **MCP**: паттерн регистратора для QCP-тулз (пары замыканий, warn+skip коллизий);
  mcp.json ↔ qcp.json; вкладка «MCP» ↔ вкладка «QCP».
- **tools-inventory §4 / DESIGN §18.5**: desktop_* сознательно отложены — этот документ
  пересматривает решение (плейтест геймдева назван кандидатом ещё в инвентаре).
- **ROLE_TOOL_ACCESS**: ToolPolicy гейтит десктоп-тулзы (директор может запретить
  воркерам); stance-модель не трогаем.
- **DESIGN §16.6**: «MCP/QCP — динамическая регистрация {server}_{tool}» — QCP
  дополняет пару; коллизии → warn+skip.
- **MULTIMODAL**: StageImage-путь (картинки только в user-роли; оценка контекста
  учитывает вес картинок) — транспорт для скриншотов.
- **TOOL_VISIBILITY**: «ни одного чёрного ящика» — десктоп-действия в EventLog,
  превью в UI, live-видимость.
