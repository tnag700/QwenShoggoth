using System.Text.Json;
using System.Text.Json.Serialization;
using Shoggoth.Core.Agents;
using Shoggoth.Core.Background;
using Shoggoth.Core.Bundles;
using Shoggoth.Core.Browser;
using Shoggoth.Core.Chat;
using Shoggoth.Core.Compaction;
using Shoggoth.Core.Events;
using Shoggoth.Core.IO;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Mcp;
using Shoggoth.Core.Notifications;
using Shoggoth.Core.Projects;
using Shoggoth.Core.Roslyn;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.Scripts;
using Shoggoth.Core.Security;
using Shoggoth.Core.SelfBuild;
using Shoggoth.Core.Serialization;
using Shoggoth.Core.Slots;
using Shoggoth.Core.Storage;
using Shoggoth.Core.Todo;
using Shoggoth.Core.Tools;
using Shoggoth.Core.Tools.Browser;
using Shoggoth.Core.Tools.Files;
using Shoggoth.Core.Tools.Images;
using Shoggoth.Core.Tools.Roslyn;
using Shoggoth.Core.Tools.Management;
using Shoggoth.Core.Tools.SelfBuild;
using Shoggoth.Core.Tools.Shelf;
using Shoggoth.Core.Tools.Shell;
using Shoggoth.Core.Tools.Todo;
using Shoggoth.Core.Tools.Web;
using Shoggoth.Core.Toolbar;
using Shoggoth.Host;
using Shoggoth.Host.Components;
using Shoggoth.Infrastructure.Config;
using Shoggoth.Infrastructure.Browser;
using Shoggoth.Infrastructure.Llm;
using Shoggoth.Infrastructure.Migration;
using Shoggoth.Infrastructure.Profiles;
using Shoggoth.Infrastructure.SelfBuild;
using Shoggoth.Infrastructure.Shell;
using Shoggoth.Infrastructure.Storage;
using Microsoft.Extensions.Logging;

// Русский в логах должен быть читаемым: на Windows кодовая страница консоли может
// не содержать кириллицу, и тогда при записи в stdout/stderr русский превращается
// в «?». UTF-8 задаётся до билдера и до любых логов — Console.Out/Error подхватят
// эту кодировку. Без консоли (полный редирект) сеттер может бросить — не критично.
try
{
    Console.OutputEncoding = System.Text.Encoding.UTF8;
}
catch
{
    // нет консоли — кодировка не важна
}

var builder = WebApplication.CreateBuilder(args);

// HTTP 431 (Request Header Fields Too Large): куки браузер хранит на домен
// localhost БЕЗ учёта порта — после десятка dev-приложений в заголовке Cookie
// копится десяток чужих кук, и запрос к любому порту localhost упирается в
// дефолтный лимит Kestrel на размер заголовков. Для локалхост-приложения
// поднимаем лимиты (клиент-лечение — почистить куки localhost в браузере).
builder.WebHost.ConfigureKestrel(options =>
{
    options.Limits.MaxRequestHeadersTotalSize = 128 * 1024;
});

// Enum'ы строками в JSON API.
builder.Services.ConfigureHttpJsonOptions(options =>
    options.SerializerOptions.Converters.Add(
        new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower)));

// Blazor Server (DESIGN.md §10): интерактивный рендер. LiveHub регистрируется
// ниже фабрикой (подписки следят за АКТИВНЫМ проектом) — единственная
// регистрация; прежний дубль AddSingleton<LiveHub>() здесь был мёртвым
// (последняя регистрация побеждает, а конструкторы супервайзера в DI нет).
builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

// Композиционный корень (DESIGN.md §16.8): единственный владелец графа сервисов.

// Самосборка (DESIGN.md §17): корень репозитория + каталог run/.
var repoRoot = builder.Configuration["Shoggoth:RepoRoot"]
    ?? FindRepoRoot()
    ?? builder.Environment.ContentRootPath;
var runDir = Path.Combine(repoRoot, "run");

// C-1 (волна 2/v2): data/config резолвятся ОТ КОРНЯ РЕПОЗИТОРИЯ, а не от
// ContentRootPath. Иначе каждая версия run/<id> получает собственный data/ —
// канбан и история агентов теряются при ребилде/рестарте, а prune их уничтожает.
// Явные переопределения конфигурации имеют приоритет.
var dataDirectory = builder.Configuration["Shoggoth:DataDirectory"]
    ?? Path.Combine(repoRoot, "data");
var configDirectory = builder.Configuration["Shoggoth:ConfigDirectory"]
    ?? Path.Combine(repoRoot, "config");
// Дефолтный endpoint — dev-соглашение (llama.cpp на 8000); нормальный источник
// — appsettings/env (Shoggoth:ServerUrl) или config/servers.json. Фолбэк в коде
// живёт только если конфиг вообще отсутствует.
var serverUrl = builder.Configuration["Shoggoth:ServerUrl"]
    ?? "http://127.0.0.1:8000/v1";

// Одноразовая миграция legacy-состояния (C-1): из ContentRoot (src/Shoggoth.Host
// в dev, run/<version> в проде) в канонические repoRoot/data|config.
LegacyStateMigration.Migrate(builder.Environment.ContentRootPath, repoRoot, dataDirectory, configDirectory);
// Перенос из ZIP хранит прежние профили отдельно от шаблонов Git.
var profilesDir = Path.Combine(configDirectory, "profiles.local");
if (!Directory.Exists(profilesDir)) profilesDir = Path.Combine(configDirectory, "profiles");
var serversFile = Path.Combine(configDirectory, "servers.json");
var gatewayFile = Path.Combine(configDirectory, "gateway.json");
var routingFile = Path.Combine(configDirectory, "routing.json");
var reposFile = Path.Combine(configDirectory, "repos.json");
var toolsFile = Path.Combine(configDirectory, "tools.json");
var toolsOrderFile = Path.Combine(configDirectory, "tools-order.json");
var settingsFile = Path.Combine(configDirectory, "settings.json");
var backgroundFile = Path.Combine(configDirectory, "background.json");
var serverPreferenceFile = Path.Combine(configDirectory, "server-preference.json");
var serverStatesFile = Path.Combine(configDirectory, "server-states.json");
var toolbarFile = Path.Combine(configDirectory, "toolbar.json");
var mcpFile = Path.Combine(configDirectory, "mcp.json");
var browserFile = Path.Combine(configDirectory, "browser.json");
var roslynFile = Path.Combine(configDirectory, "roslyn.json");

// D-18 (волна 4): предупреждения загрузки конфигов/профилей видны в UI
// (баннер MainLayout), а не только в консоли — битый director.json раньше
// означал пустой экран без объяснений.
var startupNotices = new StartupNotices();
void Notice(string source, string message)
{
    Console.Error.WriteLine($"[{source}] {message}");
    startupNotices.Add($"{source}: {message}");
}

// LLM-эндпоинты (config/servers.json, DESIGN.md §5.3): при первом запуске
// создаём конфиг с дефолтным эндпоинтом из appsettings.
// W3-8: файл создаём ТОЛЬКО если его нет — битый servers.json не должен молча
// затираться дефолтом (конфиг пользователя; семья потери данных H-4).
var serversFileExists = File.Exists(serversFile);
var serverEndpoints = ServerConfigStore.Load(serversFile, message => Notice("servers", message));
if (serverEndpoints.Count == 0)
{
    serverEndpoints = [new ServerEndpoint { Id = "default", BaseUrl = serverUrl }];
    if (!serversFileExists)
    {
        ServerConfigStore.Save(serversFile, serverEndpoints);
    }
}

// Состояния серверов (config/server-states.json) — ЕДИНЫЙ источник правды toggle'а
// «включён в маршрутизацию» (SERVER_TOGGLE) для прямых и гейтвеевых. При первом
// запуске сидируем из servers.json (иначе выключенные там серверы воскресли бы);
// затем применяем сохранённый Enabled к прямым эндпоинтам ДО создания SlotManager.
// Гейтвеевые эндпоинты рождаются позже (GatewayDiscovery) — к ним Enabled навешивает
// ServerStateService.ApplyTo при создании.
var serverStates = ServerStateStore.Load(serverStatesFile, message => Notice("server-states", message));
var serverStatesNow = DateTimeOffset.UtcNow;
if (serverStates.States.Count == 0)
{
    foreach (var endpoint in serverEndpoints)
    {
        serverStates.States[endpoint.Id] = new ServerState
        {
            Enabled = endpoint.Enabled,
            Kind = ServerKind.Direct,
            LastSeen = serverStatesNow,
        };
    }
}
else
{
    foreach (var endpoint in serverEndpoints)
    {
        if (serverStates.States.TryGetValue(endpoint.Id, out var savedState))
        {
            endpoint.Enabled = savedState.Enabled;
            savedState.LastSeen = serverStatesNow; // замечены на старте
        }
    }
}

ServerStateStore.Prune(serverStates, serverStatesNow);
ServerStateStore.Save(serverStatesFile, serverStates);

var workspaceRoot = builder.Configuration["Shoggoth:WorkspaceDirectory"]
    ?? Path.Combine(dataDirectory, "workspaces");

// PROJECTS (волна 1, PROJECTS.md): миграция на проектный layout —
// data/{board,agents,…} → data/projects/default/, worktree'ы →
// data/workspaces/default/. Идемпотентна; сбой — старт не запускается
// (возобновление на следующем старте).
ProjectStateMigration.Migrate(dataDirectory, reposFile, message => Notice("migration", message));

// Лимиты тулз (config/tools.json, DESIGN.md §18): битый/отсутствующий файл →
// дефолты. Мутабельный синглтон: правка из UI (Настройки → Инструменты)
// действует немедленно — тулзы читают значения при каждом вызове.
var toolLimits = ToolLimitsStore.Load(toolsFile, message => Notice("tools", message));

// Runtime-порядок тулз (config/tools-order.json, ROLE_TOOL_ACCESS §4): sparse-карта
// «имя → order», ГЛОБАЛЬНА (одна карта на все проекты). Хост сетит один экземпляр в
// каждый реестр проекта; UI (Настройки → Инструменты → Каталог) правит его и сохраняет.
// Битый/отсутствующий файл → пустая карта (все тулзы на дефолтах).
var toolOrderOverrides = new System.Collections.Concurrent.ConcurrentDictionary<string, int>(
    ToolOrderStore.Load(toolsOrderFile, message => Notice("tools-order", message)),
    StringComparer.OrdinalIgnoreCase);

// Настройки рантайма (config/settings.json, волна 3): сохранение промптов —
// ВЫКЛ по умолчанию (QP-паттерн SaveGenerationPrompts: промпт жжёт память).
// Мутабельный синглтон: супервайзер читает значение при каждом ходе.
var hostOptions = HostSettingsStore.Load(settingsFile, message => Notice("settings", message));

// Настройки фоновых джоб (config/background.json, BACKGROUND_JOBS.md): кап
// параллельности, endpoint'ы и системные инструкции по типам. Мутабельный
// синглтон: раннер читает значения при каждой джобе.
var backgroundOptions = BackgroundConfigStore.Load(backgroundFile, message => Notice("background", message));

// Глобальные приоритеты серверов (config/server-preference.json, SERVER_PREFERENCE):
// хвост цепочки «нода → профиль → глобал → авто». Мутабельный синглтон: правка из
// UI (Настройки → Серверы) действует немедленно — резолв читает на каждом ходе.
var serverPreferenceOptions = ServerPreferenceStore.Load(
    serverPreferenceFile, message => Notice("server-preference", message));

// Конфигурация тулбаров (config/toolbar.json, TOOLBAR_WIDGETS): персонализация
// виджетов хедеров. Мутабельный синглтон: правка из редактора действует немедленно.
var toolbarConfig = ToolbarStore.Load(toolbarFile, message => Notice("toolbar", message));

// Roslyn-диагностика (config/roslyn.json, ROSLYN.md): батчевая проверка .cs-правок.
// Мутабельный синглтон: цикл/тулзы читают значение при каждом ходе — правка из UI
// действует без рестарта. Битый/отсутствующий файл → дефолты (Enabled=true).
var roslynOptions = RoslynConfigStore.Load(roslynFile, message => Notice("roslyn", message));

var fileStore = new JsonFileStore(dataDirectory);
AtomicFile.Warning = message => Notice("atomic", message);

// PROJECTS (волна 2, PROJECTS.md): индекс проектов (data/projects.json +
// projects/<id>/project.json). Сервисы проекта (борд, агенты, канбан,
// супервайзер, тулзы, фоновые джобы) больше НЕ синглтоны хоста — они
// собираются per-project фабрикой ProjectRegistry ниже.
var projectStore = new JsonProjectStore(fileStore);

builder.Services.AddSingleton(startupNotices);

// NOTIFICATIONS (волна 1): глобальный сервис нотификаций — host-синглтон.
// Снапшот в data/notifications.json: буфер переживает рестарт хоста (юзер
// возвращается туда же, где остановился). Restore до регистрации — панель
// при первом рендере уже видит восстановленные нотификации.
var notifications = new NotificationService
{
    SnapshotPath = Path.Combine(dataDirectory, "notifications.json"),
    OnError = message => Console.Error.WriteLine($"[notifications] {message}"),
};
notifications.Restore();
builder.Services.AddSingleton(notifications);

// MULTIMODAL (волна 1) + PROJECTS (волна 2): resolver байтов вложений. Путь
// agents/<id>/… резолвится в каталог ПРОЕКТА агента (реестр: FindByAgent);
// прочие пути — в корень data. Песочница: путь обязан лежать строго внутри
// корня (traversal отсечён). Файла нет / вне песочницы / битый путь → null
// (клиент деградирует вложения в текстовую заглушку, запрос не падает).
// Аудит: кап на инлайн — гигантский файл не тянем в память и base64; сам файл
// по-прежнему читается тулзами, а клиент получит заглушку с размером.
// Лимиты мультимодальности — секция Multimodal в config/tools.json (тот же
// мутабельный синглтон, тот же UI «Настройки → Инструменты»; backlog-заметка
// «config-файл — полировка» закрыта): правка действует немедленно.
var multimodal = toolLimits.Multimodal;
ProjectRegistry? projectsRef = null; // присваивается на бутстрапе (после Build)
Func<string, byte[]?> ResolveAttachment = relative =>
{
    try
    {
        var normalized = relative.Replace('\\', '/');
        var parts = normalized.Split('/');

        var root = Path.GetFullPath(dataDirectory);
        if (parts.Length >= 2
            && parts[0].Equals("agents", StringComparison.OrdinalIgnoreCase)
            && projectsRef is { } projects
            && projects.FindByAgent(new AgentId(parts[1])) is { } container)
        {
            root = Path.GetFullPath(container.ProjectDir);
        }

        var full = Path.GetFullPath(Path.Combine(root, normalized));
        if (!AttachmentSandbox.IsInsideRoot(full, root))
        {
            return null;
        }

        if (!File.Exists(full))
        {
            return null;
        }

        if (new FileInfo(full).Length > multimodal.MaxUploadBytes)
        {
            return null;
        }

        return File.ReadAllBytes(full);
    }
    catch (Exception)
    {
        return null;
    }
};

// Кэш клиентов по (baseUrl, apiKey, idle-таймаут): один HttpClient на
// комбинацию. Новый HttpClient на каждый LLM-вызов — исчерпание сокетов
// (TIME_WAIT) под многоагентной нагрузкой. RetryingLlmClient (stateless):
// connection-level retry с бэкоффом (DESIGN §5.1, волна 2, P2-5).
// Тайм-ауты входят в ключ. Новые генерации получают обновлённые настройки,
// старые клиенты остаются в кэше до вытеснения endpoint'а (onClientEvict).
var llmClients = new System.Collections.Concurrent.ConcurrentDictionary<string, OpenAiLlmClient>(
    StringComparer.Ordinal);
// Один URL может использоваться с разными правилами отправки контекста.
static string LlmClientCacheKey(ServerEndpoint endpoint, int idleSeconds, int? gatewayHeadersSeconds) =>
    endpoint.BaseUrl + "\u0000" + (endpoint.ApiKey ?? string.Empty)
    + (gatewayHeadersSeconds.HasValue ? "\u0000gateway:" + gatewayHeadersSeconds : "") + "\u0000idle:" + idleSeconds;
var modelProfiles = new ModelProfiles(Path.Combine(configDirectory, "model-profiles.json"));
if (modelProfiles.LoadError is { } profileError) Notice("model-profiles", profileError);
builder.Services.AddSingleton<SlotManager>(services => new SlotManager(
    serverEndpoints,
    endpoint =>
    {
        // Ключ и клиент должны видеть одни значения даже при правке из UI.
        var idleSeconds = hostOptions.LlmStreamIdleTimeoutSeconds;
        int? headersSeconds = endpoint.GatewayManaged ? hostOptions.GatewayHeadersTimeoutSeconds : null;
        var client = llmClients.GetOrAdd(
            LlmClientCacheKey(endpoint, idleSeconds, headersSeconds),
            _ => new OpenAiLlmClient(
                endpoint.BaseUrl,
                timeout: headersSeconds is int seconds ? TimeSpan.FromSeconds(seconds) : null,
                attachmentResolver: ResolveAttachment,
                apiKey: endpoint.ApiKey,
                gateway: endpoint.GatewayManaged,
                idleTimeout: idleSeconds < 0 ? TimeSpan.Zero : TimeSpan.FromSeconds(idleSeconds)));
        return new RetryingLlmClient(client);
    },
    // Таймаут ожидания слота из config/settings.json (issue #48): насыщенный
    // endpoint не вешает ход вечно; по исчерпании — SlotWaitTimeoutException,
    // которую политика ретраев хода решает судьба хода. -1 = бесконечное
    // ожидание (TimeSpan.InfiniteTimeSpan) — валидацию мусора делает Sanitize.
    slotWaitTimeout: hostOptions.SlotWaitTimeoutSeconds < 0
        ? System.Threading.Timeout.InfiniteTimeSpan
        : TimeSpan.FromSeconds(hostOptions.SlotWaitTimeoutSeconds),
    // W3-9: при удалении endpoint'а / смене его URL или ключа вытеснять записи
    // кэша старого baseUrl. Аудит: вытесненный клиент ДИСПОЗИТСЯ — раньше
    // TryRemove(out _) ронял HttpClient (утечка сокетов на каждое изменение).
    onClientEvict: baseUrl =>
    {
        var prefix = baseUrl + "\u0000";
        foreach (var key in llmClients
                     .Keys
                     .Where(k => k.StartsWith(prefix, StringComparison.Ordinal))
                     .ToList())
        {
            if (llmClients.TryRemove(key, out var stale))
            {
                stale.Dispose();
            }
        }
    }, modelProfiles: modelProfiles));
builder.Services.AddSingleton(new ConfigPaths(
    repoRoot, configDirectory, profilesDir, serversFile, reposFile, toolsFile, dataDirectory, backgroundFile,
    settingsFile, mcpFile, browserFile, roslynFile, serverPreferenceFile, serverStatesFile, toolbarFile));
// Единая точка toggle'а «включён в маршрутизацию» (виджет + настройки зовут только
// его) + навешивание сохранённого Enabled на гейтвеевые эндпоинты при создании.
builder.Services.AddSingleton(sp => new ServerStateService(
    sp.GetRequiredService<SlotManager>(), serverStatesFile, serverStates));
builder.Services.AddSingleton<IProcessRunner>(sp =>
{
    var log = sp.GetRequiredService<ILoggerFactory>().CreateLogger("process");
    return new ProcessRunner(log: msg => log.LogInformation("{Message}", msg));
});
builder.Services.AddSingleton(toolLimits);
builder.Services.AddSingleton(hostOptions);
builder.Services.AddSingleton(roslynOptions);
// MULTIMODAL (волна 2): лимиты загрузок/компакции — секция Multimodal в
// config/tools.json (ToolLimitsStore уже загрузил toolLimits выше): мутабельный
// синглтон, правка из UI («Настройки → Инструменты») действует немедленно.
// Тот же инстанс читает ResolveAttachment (кап инлайн-вложений выше).
builder.Services.AddSingleton(multimodal);
builder.Services.AddSingleton<IShellService>(sp =>
{
    var log = sp.GetRequiredService<ILoggerFactory>().CreateLogger("shell");
    return new ShellService(msg => log.LogInformation("{Message}", msg), toolLimits.Shell);
});
builder.Services.AddSingleton<IPtyService>(sp =>
{
    var log = sp.GetRequiredService<ILoggerFactory>().CreateLogger("shell");
    return new PtyService(msg => log.LogInformation("{Message}", msg));
});
builder.Services.AddSingleton(sp => new DetachedProcessManager(sp.GetRequiredService<ToolLimitsOptions>()));

// Обзор диска для пикера закреплённых файлов (WORKSPACE_V2): stateless —
// один экземпляр на хост (PinFileModal/Workspace читают через DI).
builder.Services.AddSingleton<DiskFileBrowser>();

// Самосборка — уровень хоста (PROJECTS.md: глобальная). Квота тишины —
// по АКТИВНОМУ проекту (см. QuotaSource ниже): «цифровой коммунизм» —
// одна задача параллелится через Шоггота, чужие воркспейсы не блокируют.
// Roslyn pre-check (ROSLYN.md волна 2): диагностика домашнего солюшена
// (InitializeHome ниже — фабрика ленивая, Shared резолвится после старта)
// перед publish — флаг PreCheck в config/roslyn.json.
builder.Services.AddSingleton(sp => new RebuildService(
    repoRoot, runDir,
    sp.GetRequiredService<IProcessRunner>(),
    roslynOptions: sp.GetRequiredService<RoslynOptions>(),
    roslyn: RoslynService.Shared));

// Roslyn-диагностика (ROSLYN.md): домашний инстанс = солюшен харнесса. repoRoot —
// единый источник истины (конфиг Shoggoth:RepoRoot / FindRepoRoot). Ленивая загрузка:
// workspace поднимется при первой .cs-правке, не на старте.
RoslynService.InitializeHome(Path.Combine(repoRoot, "Shoggoth.slnx"));

// Настройки фоновых джоб — глобальные (конфиг); очереди/типы/раннеры —
// per-project (фабрика ниже, BACKGROUND_JOBS.md).
builder.Services.AddSingleton(backgroundOptions);
builder.Services.AddSingleton(serverPreferenceOptions);
builder.Services.AddSingleton(toolbarConfig);

// Единая точка «забыть сервер»: чистит Id endpoint'а из всех списков/пинов
// (агенты, профили, фоновые джобы, глобальные приоритеты) — см. ServerReferenceService.
builder.Services.AddSingleton<ServerReferenceService>();

// CHAT_VISUALS волна 4: серверные счётчики профайлера чата — страницы чата
// репортят рендеры, виджет «Чат» на релсе workspace читает снимок.
builder.Services.AddSingleton<ChatProfilerService>();

// MCP (волна 2): соединения глобальны на хост (config/mcp.json); тулзы
// регистрируются per-project (фабрика + ServersChanged → RegisterMcpTools
// в бутстрапе). ConfigProvider читает файл заново: reload подхватывает
// правки без рестарта. DI диспоузит менеджер на shutdown (DisconnectAll →
// tree-kill, сироты не остаются).
var mcpConfig = McpConfigStore.Load(mcpFile, message => Notice("mcp", message));
mcpConfig.Options.StderrLogDirectory = Path.Combine(repoRoot, "logs", "mcp");

// BROWSER (волна 1): глобальный профиль на всё приложение (решение владельца
// 2026-12-12, BROWSER.md §1.2) — один хаб на хост, куки общие для всех агентов
// всех проектов. Enabled=false — тулзы не регистрируются, браузер не стартует.
var browserConfig = BrowserConfigStore.Load(browserFile, message => Notice("browser", message));
PlaywrightBrowserHub? browserHub = null;
if (browserConfig.Enabled)
{
    var browserUserDataDir = Path.IsPathRooted(browserConfig.UserDataDir)
        ? browserConfig.UserDataDir
        : Path.Combine(dataDirectory, browserConfig.UserDataDir);
    browserHub = new PlaywrightBrowserHub(
        browserConfig,
        browserUserDataDir,
        message => Console.Error.WriteLine($"[browser] {message}"));

    // BROWSER.md волна 3: хаб в DI — эндпоинты API/WS и workspace-нода 🌐
    // резолвят его через сервис-провайдер.
    builder.Services.AddSingleton<Shoggoth.Core.Browser.IBrowserHub>(browserHub);
}
builder.Services.AddSingleton(sp =>
{
    var manager = new McpServerManager(
        mcpConfig.Options,
        message => Console.Error.WriteLine($"[mcp] {message}"),
        message => Console.Error.WriteLine($"[mcp] {message}"));
    manager.ConfigProvider = () => McpConfigStore.Load(mcpFile, null)
        .Servers.Where(server => server.Enabled).ToList();
    return manager;
});

// ── PROJECTS (волна 2, PROJECTS.md) ────────────────────────────────────────
// Реестр проектов: контейнеры per-project (борд, агенты, канбан, супервайзер,
// git-воркспейс, тулзы, фоновые джобы), глобальные — SlotManager, тулзы-инфра,
// конфиги, самосборка. Профили загружаются ДО первой резолв-реестра и
// регистрируются фабрикой в каждый контейнер.

// Загруженные профили (mutable: фабрика регистрирует их в новых контейнерах).
List<AgentProfile> loadedProfiles = [];

// Реестр для late-bound резолва в джобе project-name (фабрика контейнеров
// создаётся до построения реестра; присваивается на бутстрапе).
ProjectRegistry? projectsHolder = null;

ProjectContainer Factory(
    Project project,
    SlotManager slots,
    IShellService shellService,
    IPtyService ptyService,
    DetachedProcessManager detachedManager,
    RebuildService rebuildService,
    McpServerManager mcpManager)
{
    var projectDir = Path.Combine(dataDirectory, "projects", project.Id);
    var workspaceDir = Path.Combine(workspaceRoot, project.Id);

    var store = new JsonFileStore(projectDir);
    var events = new FileEventLog(store);
    // USER_ATTENTION (волна 1): буфер сигналов «агент закончил/упал».
    // Хук — супервайзер (финальный ответ и отказ хода); восстановление
    // из журнала — переживает рестарт хоста.
    var attention = new AttentionService();
    attention.Restore(events);
    // NOTIFICATIONS (волна 1): живые сигналы внимания зеркалятся в глобальную
    // панель уведомлений (sink — host-синглтон, захвачен замыканием фабрики).
    attention.Notifications = notifications;
    // Канбан V2 (KANBAN_V2.md): данные в board-v2/, свои тулзы. V1 снесён.
    var v2Store = new Shoggoth.Infrastructure.Storage.JsonV2CardStore(
        Path.Combine(projectDir, "board-v2"));
    // D-2 культура (аудит 2026-12-23): битый assignments.json карантинится и
    // виден в логе/UI, а не молча сбрасывает все назначения канбана.
    v2Store.CorruptFile = message => Notice("board-v2", message);
    var v2Kanban = new Shoggoth.Core.BoardV2.V2KanbanService(v2Store);
    var agents = new FileAgentStore(store);
    // D-2 культура: битые строки history/inbox видны в логе и UI, а не
    // исчезают молча (тихий пропуск = тихая потеря сообщений).
    agents.CorruptLine = message => Notice("agents", message);

    // Реестр тулз проекта: менеджмент/todo-тулзы захватывают сервисы
    // контейнера; глобальные тулзы (файлы/shell/PTY/ребилд) делят экземпляры —
    // они от проекта не зависят (WorkDir приходит из ToolContext).
    var toolRegistry = new InMemoryToolRegistry
    {
        // Глобальный runtime-порядок (ROLE_TOOL_ACCESS §4): один экземпляр карты на все
        // проекты — правка из каталога тулз действует везде сразу.
        OrderOverrides = toolOrderOverrides,
    };

    // Закреплённые файлы — ДО супервайзера: список уходит первому сообщению
    // каждого агента (AgentInbox), тулзы pin_file/unpin_file — после.
    var pinned = new PinnedFilesService(
        Path.Combine(projectDir, "pinned-files.json"),
        // D-15 (волна 4): сбой чтения — предупреждение, а не падение старта хоста.
        message => Console.Error.WriteLine($"[pinned] {message}"));

    // Цель Roslyn-диагностики (ROSLYN.md волна 4): per-agent трек C#-проекта
    // либо домашний солюшен. Один экземпляр на проект — тулзы и батч-диагностика
    // AgentLoop резолвят цель на каждый вызов/батч (состояние не копится).
    var roslynTarget = new Shoggoth.Core.Tools.Roslyn.RoslynToolTarget(RoslynService.Shared);

    var supervisor = new AgentSupervisor(
        toolRegistry,
        events,
        slots,
        agents,
        compactionOptions: new CompactionOptions(),
        toolLimits: toolLimits,
        hostOptions: hostOptions,
        roslynOptions: roslynOptions,
        multimodal: multimodal,
        pinnedFiles: pinned,
        browserHub: browserHub,
        // Папка проекта (PROJECTS.md «Рабочая папка»): живой провайдер читает
        // Project.WorkDir (тот же объект, что в контейнере) — контекст «работаем
        // тут» + WorkDir агента по умолчанию.
        projectWorkDir: () => project.WorkDir,
        roslynTarget: roslynTarget);
    supervisor.ServerPreference = serverPreferenceOptions;
    supervisor.Attention = attention;
    // NOTIFICATIONS: ошибка закрытия browser-вкладки — в глобальную панель.
    supervisor.Notifications = notifications;
    // NOTIFICATIONS: для зеркалирования сигналов внимания нужны имя агента и
    // цвет профиля (source + цвет подсветки). Резолвер захватывает супервайзер
    // этого проекта; агент не найден → null (фолбэк: id агента, цвет важности).
    attention.DisplayResolver = agentId =>
    {
        var session = supervisor.Sessions.FirstOrDefault(s => s.Agent.Id.Value == agentId);
        return session is null ? null : (session.Agent.Name, session.Profile.Color);
    };

    // BROWSER.md §4.4: архивация скачиваний при удалении агента — директор мог
    // забыть, что агент что-то скачал; файлы переезжают в archive/agents/<id>/
    // проекта под айдишником (перемещение, не копирование) + событие в журнал.
    supervisor.AgentKilled += agentId =>
    {
        try
        {
            var downloadsDir = agents.ResolveAgentPath(
                agentId.Value, AgentArchive.DownloadsDirName);
            var archiveDir = Path.Combine(
                projectDir,
                AgentArchive.ArchiveRootName,
                "agents",
                agentId.Value,
                AgentArchive.DownloadsDirName);
            AgentArchive.ArchiveDownloads(downloadsDir, archiveDir, events, agentId);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(
                $"[browser] сбой архивации скачиваний агента {agentId.Value}: {ex.Message}");
        }
    };

    // KANBAN_V2 (§3, §5): убийство агента снимает его назначения с карточек —
    // иначе мёртвый агент висит исполнителем вечно, а подтверждение удаления
    // врёт про «карточка в работе у агента X». Файлы карточек не трогаются.
    supervisor.AgentKilled += agentId =>
    {
        try
        {
            v2Kanban.UnassignAgent(agentId.Value);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(
                $"[kanban] сбой снятия назначений агента {agentId.Value}: {ex.Message}");
        }
    };

    // KANBAN_V2 (§5): при удалении карточки уведомить исполнителя в inbox —
    // «задача отменена удалением, прекращай работу». Сервис не знает про inbox,
    // проводка здесь (после создания супервайзера). Без пробуждения: агент сам
    // дочитает ход и увидит сообщение в следующем.
    v2Kanban.NotifyAssigneeOfDeletion = (agentId, message) =>
    {
        try
        {
            supervisor.Send(new AgentId(agentId), message, Actors.Human, wake: false);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(
                $"[kanban] не удалось уведомить исполнителя {agentId}: {ex.Message}");
        }
    };

    var todos = new TodoService(agents, events);
    var files = new AgentFileService(supervisor, agents);

    // SCRIPT_BUNDLES волна 3: загрузчик бандлов (манифесты config/bundles +
    // builtin-бандлы). Создаётся ДО регистрации тулз: браузер регистрируется
    // как builtin-бандл, а не прямой вызов RegisterAll.
    var bundlesDir = Path.Combine(configDirectory, "bundles");
    var bundleLoader = new BundleLoader(bundlesDir, supervisor, todos, toolRegistry);

    ProjectContainer? owner = null;
    ManagementTools.RegisterAll(toolRegistry, v2Kanban, supervisor, pinned);
    // set_project_workdir (PROJECTS.md «Рабочая папка»): директор задаёт корень
    // проекта. Резолвит проект агента через late-bound реестр (projectsHolder
    // присваивается на бутстрапе; к моменту вызова тулзы он уже жив).
    // Единственный писатель — ProjectRegistry.SetWorkDir (валидация + персист +
    // событие в UI).
    Func<AgentId, string, bool> setProjectWorkDir = (agentId, path) =>
    {
        var registry = projectsHolder;
        if (registry is null)
        {
            return false;
        }

        var container = registry.FindByAgent(agentId);
        return container is not null && registry.SetWorkDir(container.Project.Id, path);
    };
    Shoggoth.Core.Tools.Management.V2ManagementTools.RegisterAll(toolRegistry, v2Kanban, supervisor, setProjectWorkDir);
    ShelfTools.RegisterAll(toolRegistry, supervisor);
    FileTools.RegisterAll(toolRegistry, toolLimits);
    toolRegistry.Register(new OutputSearch(agents));
    LoadImageTools.RegisterAll(toolRegistry, multimodal, toolLimits);
    WebFetchTools.RegisterAll(toolRegistry, toolLimits);

    // BROWSER.md волна 1: браузерные тулзы (полка ToolGroup.Browser —
    // TOOL_SHELVES волна 2; без активной полки не рекламируются). Хаб глобален
    // на хост (профиль общий), тулзы — per-project реестр.
    if (browserHub is not null)
    {
        // T-5 (владелец 2026-12-18): тулза настройки браузера агентом.
        // SCRIPT_BUNDLES волна 3, пилот: браузер — управляемый builtin-бандл
        // (bundle_status/load/unload/reload); код остаётся встроенным, а
        // загрузчик треканет список зарегистрированных тулз для type-aware
        // выгрузки бандла.
        var configStore = new BrowserConfigStoreAdapter(browserFile);
        bundleLoader.RegisterBuiltin("browser", "Browser", () =>
            BrowserTools.RegisterAll(toolRegistry, browserHub, toolLimits, configStore));
        var browserLoad = bundleLoader.Load("browser");
        if (!browserLoad.Ok)
        {
            Console.Error.WriteLine($"[bundles] browser: {browserLoad.Message}");
        }
    }

    // ROSLYN.md волны 2-3: тулзы анализа/рефакторинга C#-кода (полка
    // ToolGroup.Roslyn). Цель — per-agent трек (внешние проекты/worktrees)
    // либо домашний солюшен (InitializeHome выше, пиннутый инстанс).
    RoslynTools.RegisterAll(toolRegistry, roslynTarget, toolLimits);

    ShellTools.RegisterAll(toolRegistry, toolLimits, shellService, detachedManager);
    if (OperatingSystem.IsWindows())
    {
        PtyTools.RegisterAll(toolRegistry, ptyService, detachedManager, toolLimits);
    }

    toolRegistry.Register(new RebuildTool(rebuildService));
    toolRegistry.Register(new TodoWriteTool(todos));

    // SCRIPT_BUNDLES волны 1–3: домейн-API V2 (скрипты против фасада agents),
    // генерация тулз, бандлы (source + builtin). Роль-гейт — внутри тулз.
    ScriptTools.RegisterAll(toolRegistry, supervisor, todos, bundlesDir);
    BundleTools.RegisterAll(toolRegistry, supervisor, bundleLoader);

    // Автозагрузка source-бандлов на старте: сбой одного бандла не роняет старт
    // (compile-гейт: не зарегистрировали — не отчитались).
    foreach (var (bundleId, bundleError) in bundleLoader.LoadAllFromStore())
    {
        Console.Error.WriteLine($"[bundles] {bundleId}: {bundleError}");
    }

    // MCP (волна 2): управляющие тулзы. Динамические тулзы подключённых
    // серверов ({server}_{tool}) добавляет McpToolRegistrar (бутстрап +
    // ServersChanged/ContainersChanged).
    toolRegistry.Register(new McpStatusTool(mcpManager));
    toolRegistry.Register(new McpReloadTool(mcpManager));

    foreach (var profile in loadedProfiles)
    {
        supervisor.RegisterProfile(profile);
    }

    // Фоновые джобы проекта (BACKGROUND_QUEUE.md §7): очередь (рантайм, без персиста)
    // + типы + раннер + фасад.
    var backgroundQueue = new BackgroundJobQueue();
    var backgroundTypes = new BackgroundJobTypeRegistry();
    backgroundTypes.Register(new Shoggoth.Core.Background.V2KanbanBeautifyJobType(v2Kanban));
    backgroundTypes.Register(new ProjectNameJobType(() => projectsHolder, agents));
    var backgroundRunner = new BackgroundJobRunner(
        backgroundQueue, backgroundTypes, backgroundOptions, slots, events);
    // NOTIFICATIONS: job.done / job.failed — в глобальную панель уведомлений.
    backgroundRunner.Notifications = notifications;
    // Единая точка входа в подсистему (постановка/чтение/управление) — фасад.
    var backgroundJobs = new BackgroundJobs(backgroundQueue, backgroundRunner, backgroundTypes, events);

    var container = new ProjectContainer
    {
        Project = project,
        ProjectDir = projectDir,
        WorkspaceDir = workspaceDir,
        Events = events,
        Agents = agents,
        KanbanV2 = v2Kanban,
        Supervisor = supervisor,
        Attention = attention,
        Pinned = pinned,
        Todos = todos,
        Background = backgroundJobs,
        ToolRegistry = toolRegistry,
        Files = files,
        // Удаление проекта: закрыть персистентность ДО удаления каталогов —
        // запоздалый персист идущего хода не восставит удалённый каталог
        // (AtomicFile/AppendText создают каталог при записи). Пины — вне
        // JsonFileStore (свой путь), глушатся тем же хуком.
        ClosePersistence = () =>
        {
            store.Close();
            pinned.Close();
        },
        // Удаление проекта: убить фоновые detach/PTY-процессы агентов — их
        // хендлы на логи detach/*.log держат каталоги проекта от удаления
        // (IOException на Directory.Delete). Пакетно, без OnExit-уведомлений.
        KillBackgroundProcesses = () =>
        {
            var killed = 0;
            foreach (var session in supervisor.Sessions)
            {
                killed += detachedManager.KillAgent(session.Agent.Id);
            }

            return killed;
        },
        // Сироты с потерянным реестром (processes.json уничтожен полудалением
        // каталога): поиск в ОС по путям логов — обёртка detach держит редирект
        // в командной строке, потомки унаследовали хендл на лог-файл.
        KillOrphanedLockHolders = paths => shellService.KillProcessesReferencingAsync(paths),
    };

    owner = container;
    // BROWSER.md §4.3: пауза проекта — закрыть вкладки браузеров его агентов
    // (глобальный профиль жив, куки не теряются; при повторном заходе вкладки
    // всплывут лениво). Fire-and-forget: Pause вызывается под локом.
    container.OnPaused = () =>
    {
        if (browserHub is null)
        {
            return;
        }

        var agentIds = supervisor.Sessions.Select(session => session.Agent.Id).ToList();
        if (agentIds.Count == 0)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await browserHub.ClosePagesAsync(agentIds);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[browser] сбой закрытия вкладок на паузе проекта: {ex.Message}");
            }
        });
    };

    // Авто-именование (PROJECTS.md «Именование», волна 4): триггер подписан
    // на ходы директора; экземпляр жив через подписку на событие супервайзера.
    _ = new ProjectNameTrigger(container, backgroundJobs, backgroundOptions);
    return container;
}

builder.Services.AddSingleton<ProjectRegistry>(sp =>
{
    var slots = sp.GetRequiredService<SlotManager>();
    var shellService = sp.GetRequiredService<IShellService>();
    var ptyService = sp.GetRequiredService<IPtyService>();
    var detachedManager = sp.GetRequiredService<DetachedProcessManager>();
    var rebuildService = sp.GetRequiredService<RebuildService>();
    var mcpManager = sp.GetRequiredService<McpServerManager>();

    return new ProjectRegistry(
        projectStore,
        project => Factory(
            project, slots, shellService, ptyService, detachedManager, rebuildService,
            mcpManager))
    {
        // #122: сбой записи project.json → красное сообщение на доске.
        Notifications = sp.GetRequiredService<NotificationService>(),
    };
});

// LiveHub следует за активным проектом (PROJECTS.md волна 2).
builder.Services.AddSingleton(sp => new LiveHub(sp.GetRequiredService<ProjectRegistry>()));

builder.Services.AddSingleton(sp => new RoutingConfig(
    sp.GetRequiredService<SlotManager>(), routingFile, gatewayFile));
builder.Services.AddSingleton(sp => new GatewayDiscovery(
    sp.GetRequiredService<SlotManager>(), sp.GetRequiredService<RoutingConfig>(), gatewayFile,
    stateService: sp.GetRequiredService<ServerStateService>()));
builder.Services.AddHostedService(sp => sp.GetRequiredService<GatewayDiscovery>());
builder.Services.AddHostedService<BackgroundJobRunnerService>();
builder.Services.AddHostedService<ProjectWakeService>();
builder.Services.AddHostedService<DetachedProcessWatcher>();
builder.Services.AddHostedService<BrowserWatcherService>();

// Warmup gateway-эндпоинтов (баг «именованный сервер не резолвится»):
// GatewayDiscovery добавляет endpoint'ы шлюза АСИНХРОННО (первый поллинг ~5с
// после старта). В это окно spawn с serverPreference=[gw-*] падает в
// ValidateServerPreference («не найден в конфигурации»), а agents/state.json
// переживает рестарт — и мёртвый пин висит в профиле вечно. При старте
// дожидаемся первого снапшота capacity и сразу пересинхронизируем пины всех
// сохранённых агентов: пин, которого нет среди живых эндпоинтов, сбрасывается
// в авто (с событием в журнал), вместо тихой смерти при каждом ходе.
builder.Services.AddHostedService(sp => new GatewayWarmupService(
    sp.GetRequiredService<SlotManager>(),
    sp.GetRequiredService<GatewayDiscovery>(),
    sp.GetRequiredService<ProjectRegistry>(),
    sp.GetRequiredService<ILogger<GatewayWarmupService>>()));

var app = builder.Build();

// Почасовое обслуживание server-states.json: обновить lastSeen у всех СЕЙЧАС
// видимых серверов (присутствующие не вычистятся по TTL) и вычистить пропавших
// дольше TTL. Гейтвеевых помечает и GatewayDiscovery на каждом снимке, а прямые
// — только на старте, так что таймер держит их lastSeen свежим и чистит файл
// между рестартами. Best-effort: сбой обслуживания хост не касается.
var serverStateTimer = new System.Threading.Timer(_ =>
{
    try
    {
        var slots = app.Services.GetRequiredService<SlotManager>();
        var states = app.Services.GetRequiredService<ServerStateService>();
        foreach (var endpoint in slots.Endpoints)
        {
            states.MarkSeen(endpoint.Id, endpoint.GatewayManaged ? ServerKind.Gateway : ServerKind.Direct);
        }

        states.PruneExpired();
        // Персистить обновлённые отметки: MarkSeen правит только память, а
        // PruneExpired сохраняет лишь при удалениях. Без этого на рестарте
        // устаревший дисковый LastSeen вычистил бы по TTL ещё видимый сервер,
        // и тот вернулся бы включённым (issue #130).
        states.Save();
    }
    catch
    {
        // best-effort
    }
}, null, TimeSpan.FromHours(1), TimeSpan.FromHours(1));
app.Lifetime.ApplicationStopping.Register(() => serverStateTimer.Dispose());

// BROWSER.md §4.3: остановка браузера на shutdown — закрыть вкладки, остановить
// Chromium (профиль персистентен: куки переживают рестарт).
if (browserHub is not null)
{
    var hub = browserHub;
    app.Lifetime.ApplicationStopping.Register(() =>
    {
        try
        {
            hub.ShutdownAsync().GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[browser] сбой остановки: {ex.Message}");
        }
    });
}

// D-9 (волна 4): graceful restart — вместо Environment.Exit(42) из потока
// запроса (тулза директора / кнопка UI) хост останавливается штатно:
// hosted-сервисы получают stopping token, ходы отменяются и дописывают
// персистентность в finally; процесс завершается кодом 42, watchdog
// поднимает новую версию по pointer (маркер уже записан).
RestartRequest.Requested += () =>
{
    app.Logger.LogInformation("Запрошен рестарт — штатная остановка хоста");
    Environment.ExitCode = RestartRequest.ExitCode;
    app.Lifetime.StopApplication();
};

// D-2 (волна 4): битые JSON-файлы видны в логе и UI, а не исчезают молча.
fileStore.CorruptFile = message =>
{
    app.Logger.LogWarning("Хранилище: {Message}", message);
    Notice("storage", message);
};

// D-1 (волна 4): defense-in-depth — даже при обходе санитизации маркдауна
// браузер не исполнит инлайн-скрипты. Blazor Server обходится без inline-script
// (все скрипты — _framework/blazor.web.js, scroll.js, workspace.js).
app.Use(async (context, next) =>
{
    context.Response.Headers["Content-Security-Policy"] =
        "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; " +
        "img-src 'self' data: http: https:; connect-src 'self' ws: wss:; " +
        "frame-ancestors 'none'; base-uri 'self'";
    await next();
});

// Локалхост-приложение: JS/CSS браузер не должен кэшировать молча. Иначе
// после подмены версии watchdog'ом браузер выполняет СТАРЫЙ скрипт (без
// cache-busting у <script src>): новый серверный код зовёт функцию, которой
// в старом JS нет → JSException и смерть circuit (инцидент: stale
// workspace.js без pinBodies). no-cache = ревалидация каждый запрос:
// ETag/Last-Modified проставляет сам middleware, неизменное отдаётся 304.
app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = ctx =>
    {
        var path = ctx.Context.Request.Path.Value;
        if (path is not null
            && (path.EndsWith(".js", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith(".mjs", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith(".css", StringComparison.OrdinalIgnoreCase)))
        {
            ctx.Context.Response.Headers.CacheControl = "no-cache";
        }
    },
});
app.UseAntiforgery();

// Опциональный ключ для /api/* (Shoggoth:ApiKey). Blazor UI работает через
// DI и ключ не требует; ключ нужен, когда порт проброшен наружу.
var apiKey = builder.Configuration["Shoggoth:ApiKey"];

// Цензура секретов (TOOL_EXPANSION волна S, порт QP SecretRedactor): известные
// credentials регистрируются — history/inbox/attachments редактируются при
// записи («секреты не персистятся»). Бэклог: endpoint'ы, добавленные из UI
// в рантайме, не регистрируются (только стартовый набор).
SecretRedactor.Register(apiKey);
foreach (var endpoint in serverEndpoints)
{
    SecretRedactor.Register(endpoint.ApiKey);
}

if (!string.IsNullOrWhiteSpace(apiKey))
{
    app.Use(async (context, next) =>
    {
        if (context.Request.Path.StartsWithSegments("/api")
            && !SecureApiKeyEquals((string?)context.Request.Headers["X-API-Key"], apiKey)
            && !SecureApiKeyEquals((string?)context.Request.Query["api-key"], apiKey))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        await next();
    });
}

// Инициализация корня (порядок важен):
// 1. профили → 2. контейнеры проектов (LoadAll) → 3. восстановление сессий
// → 4. бустрап директоров (PROJECTS.md волна 2: всё per-project).
ProfileLoader.EnsureDefaults(profilesDir);
var profiles = ProfileLoader.Load(
    profilesDir, message =>
    {
        app.Logger.LogWarning("Профиль: {Message}", message);
        Notice("profile", message);
    });
loadedProfiles.AddRange(profiles);

// Реестр проектов: загрузка контейнеров (фабрика регистрирует загруженные
// профили), восстановление сессий, бустрап директоров. Резолвер вложений
// (ResolveAttachment) получает ссылку на реестр — agents/<id>/… резолвится
// в каталог проекта агента.
var projects = app.Services.GetRequiredService<ProjectRegistry>();
projectsRef = projects;
projectsHolder = projects;

// Унифицированный персист на выключение (T-12 + #122): метаданные проектов +
// состояние и история агентов. Без этого последние данные теряются, так как
// finally-блоки RunTurnAsync не успевают выполниться при принудительной
// остановке. FlushAll — best-effort (сбой логируется, не бросается).
app.Lifetime.ApplicationStopping.Register(() => projects.FlushAll());

// BROWSER.md §4.4: резолв «помойки» агента (downloads/) для перехвата
// скачиваний — через реестр (паттерн detachedManager.ResolveRecordsPath ниже).
if (browserHub is not null)
{
    browserHub.DownloadsDirResolver = agentId =>
    {
        var container = projects.FindByAgent(agentId);
        return container is null || container.Agents.IsClosed
            ? null
            : container.Agents.ResolveAgentPath(agentId.Value, AgentArchive.DownloadsDirName);
    };
}

projects.LoadAll();
app.Logger.LogInformation("Загружено проектов: {Count}", projects.Containers.Count);

var restoredSessions = 0;
foreach (var container in projects.Containers)
{
    restoredSessions += container.Supervisor.RestoreSessions();
}

app.Logger.LogInformation("Восстановлено сессий агентов: {Restored}", restoredSessions);

projects.EnsureDirectors();

// Recovery незакрытых намерений (BACKGROUND_QUEUE.md §7.6): бэклог — рантайм-данные,
// при рестарте очередь пуста. Бьютифай юзер-инициируемый и событийного ре-триггера
// не имеет, поэтому приёмщик ре-энqueue'ит свои незакрытые намерения — карточки с
// намерением BeautifyRequest. (Именование trigger-driven: ProjectNameTrigger
// ре-энqueue'ит на ходах директора, в рестарт-рекавери не входит.) Шаг стоит после
// загрузки состояния (LoadAll/RestoreSessions/EnsureDirectors) и до запуска
// раннера/wake-цикла. Best-effort: сбой рекавери не роняет старт.
if (projects.Active is { } activeProject && activeProject.KanbanV2 is { } kanban)
{
    try
    {
        foreach (var card in kanban.ListBeautifyRequested())
        {
            var req = card.Beautify!;
            activeProject.Background.Enqueue(
                V2KanbanBeautifyJobType.TypeId,
                JsonSerializer.Serialize(new BeautifyPayload
                {
                    CardId = card.Id,
                    Instruction = req.Instruction,
                    Reroll = req.Reroll,
                    BaseVersion = req.BaseVersion,
                }, DomainJson.Options),
                [new BackgroundJobStep { Instruction = req.Instruction }]);
        }
    }
    catch (Exception ex)
    {
        app.Logger.LogWarning(ex, "Recovery намерений бьютифая не удался (best-effort)");
    }
}

// T-17: агент запросил rebuild посреди хода → продолжаем его работу после
// подъёма новой версии. Маркер записал RebuildTool перед рестартом; история
// сессии переживает рестарт, continue-turn отправляет разговор as-is — модель
// получает tool-result ребилда и продолжает с того же места (кнопка «продолжить»
// без нового user-сообщения). Провал молчит: если сессии нет/Busy — пропуск.
var continueAgentRaw = RestartRequest.TakeContinueRequest(runDir);
if (continueAgentRaw is { } continueRaw)
{
    var continueId = new AgentId(continueRaw);
    // FindByAgent (не GetSession в FirstOrDefault): GetSession бросает на
    // отсутствующей сессии, а нам нужен тихий пропуск, если агента нет.
    var continueContainer = projects.FindByAgent(continueId);
    if (continueContainer is not null)
    {
        app.Logger.LogInformation(
            "T-17: продолжение хода агента {Agent} после ребилда", continueId);
        _ = Task.Run(async () =>
        {
            try
            {
                await continueContainer.Supervisor.ContinueAfterRebuildAsync(continueId);
            }
            catch (Exception ex)
            {
                app.Logger.LogWarning(ex, "T-17: продолжение после ребилда не удалось");
            }
        });
    }
}

// BROWSER.md §7.3: жизненный цикл вкладок → журнал домена (events.jsonl
// проекта-владельца агента) + перерисовка UI (LiveHub → нода 🌐).
// Резолв «агент → проект» — через реестр (паттерн detachedManager.ResolveRecordsPath).
if (browserHub is not null)
{
    var liveHub = app.Services.GetRequiredService<LiveHub>();
    browserHub.Changed += hubEvent =>
    {
        try
        {
            var container = projects.FindByAgent(hubEvent.AgentId);
            if (container is not null && !container.Agents.IsClosed)
            {
                var type = hubEvent.Kind switch
                {
                    BrowserHubEventKind.Spawned => DomainEventTypes.BrowserSpawned,
                    BrowserHubEventKind.Closed => DomainEventTypes.BrowserClosed,
                    _ => DomainEventTypes.BrowserNavigated,
                };
                container.Events.Append(new DomainEvent
                {
                    Type = type,
                    PayloadJson = JsonSerializer.Serialize(
                        new { agent = hubEvent.AgentId.Value, url = hubEvent.Url, title = hubEvent.Title },
                        DomainJson.Options),
                    Actor = Actors.System,
                });
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[browser] сбой записи журнала: {ex.Message}");
        }

        liveHub.NotifyBrowserChanged();
    };
}

// MCP (волна 2): тулзы подключённых серверов → во все живые реестры проектов.
// Перерегистрация: ServersChanged (подключение/отключение/reload/ленивый
// реконнект) + ContainersChanged (новый проект). Обработчик итерирует ЖИВЫЕ
// контейнеры — реестр удалённого проекта не трогает (утечки подписок нет).
var mcpManager = app.Services.GetRequiredService<McpServerManager>();
void RegisterMcpTools()
{
    foreach (var container in projects.Containers)
    {
        var (_, warnings) = McpToolRegistrar.RegisterAll(container.ToolRegistry, mcpManager);
        foreach (var warning in warnings)
        {
            Notice("mcp", warning);
        }
    }
}

projects.ContainersChanged += RegisterMcpTools;
mcpManager.ServersChanged += RegisterMcpTools;
RegisterMcpTools(); // снапшот уже подключённых (ConnectAll ниже — в фоне)

// Стартовое подключение — в фоне: handshake каждого сервера ограничен таймаутом
// (15 с), зависший сервер не блокирует старт хоста. Готовые тулзы доедут по
// ServersChanged → RegisterMcpTools.
_ = Task.Run(async () =>
{
    try
    {
        await mcpManager.ConnectAllAsync(app.Lifetime.ApplicationStopping);
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"[mcp] ConnectAll не удался: {ex.Message}");
    }
});

// Квота тишины ребилда — по АКТИВНОМУ проекту (решение владельца
// 2026-12-17, «цифровой коммунизм»): одна задача параллелится через
// Шоггота, а не несколько работ сразу; что происходит в других
// воркспейсах — нас не интересует (у каждого свой директор). Раньше
// квота проверялась по ВСЕМ проектам, и чужие активные агенты
// вечно блокировали ребилд активного.
app.Services.GetRequiredService<RebuildService>().QuotaSource = () =>
{
    var active = projects.Active;
    return active is null ? [] : [active.Supervisor];
};

// Выход detach/PTY-процесса → уведомление агенту (inbox + wake). Батч: все
// выходы одного цикла поллинга — одно сообщение на агента. Мёртвому агенту
// уведомление не нужно; ошибка Send не роняет поллинг и не съедает батч:
// каждая группа изолирована (агент мог быть убит между IsAgentAlive и Send),
// сбой рапортует OnError (культура W5-6 волны 5). Резолв «агент → проект» —
// через реестр (PROJECTS.md).
var detachedManager = app.Services.GetRequiredService<DetachedProcessManager>();

// Реестр detach-процессов переживает рестарт хоста (processes.json в каталоге
// агента): выжившие перерегистрируются, смерти простоя репортятся агенту.
// Проект удаляется (стор закрыт) — путь null: PersistLocked — best-effort
// AtomicFile-запись, СОЗДАЮЩАЯ каталог; запоздалая запись восставила бы
// удалённый каталог проекта («зомби-каталог», тот же класс, что глушит
// ClosePersistence).
detachedManager.ResolveRecordsPath = agentId =>
{
    var container = projects.FindByAgent(agentId);
    return container is null || container.Agents.IsClosed
        ? null
        : container.Agents.ResolveAgentPath(
            agentId.Value, Path.Combine("detach", "processes.json"));
};

detachedManager.OnExit = exits =>
{
    foreach (var group in exits.GroupBy(exit => exit.AgentId))
    {
        var container = projects.FindByAgent(group.Key);
        // NOTIFICATIONS: пользовательский сигнал о завершении фоновых процессов —
        // вне зависимости от того, жив ли агент (юзеру важно событие, не агент).
        try
        {
            var groupExits = group.ToList();
            notifications.Post(
                container is null ? "Система" : $"Система · {container.Project.Name}",
                NotificationSeverity.Info,
                groupExits.Count == 1
                    ? ToolResult.FormatDetachedExit(groupExits[0])
                    : $"Фоновые процессы завершились: {groupExits.Count}",
                null,
                container is null ? null : $"/processes?project={container.Project.Id}");
        }
        catch
        {
            // Нотификации не роняют поллинг.
        }

        try
        {
            if (container is null || !container.Supervisor.IsAgentAlive(group.Key))
            {
                continue;
            }

            var text = group.Count() == 1
                ? ToolResult.FormatDetachedExit(group.Single())
                : "Фоновые процессы завершились:\n"
                    + string.Join("\n", group.Select(exit => "- " + ToolResult.FormatDetachedExit(exit)));
            container.Supervisor.Send(group.Key, text, from: Actors.Runtime);
        }
        catch (Exception ex)
        {
            detachedManager.OnError?.Invoke(
                $"DetachedProcessManager: сбой уведомления агента {group.Key.Value}: {ex.Message}");
        }
    }
};
detachedManager.OnError = message =>
    Console.Error.WriteLine($"[detached] {message}");

// Перерегистрировать detach-процессы, пережившие рестарт (уведомления о их
// выходах продолжают работать; смерти во время простоя уйдут в inbox агентов).
foreach (var container in projects.Containers)
{
    foreach (var session in container.Supervisor.Sessions)
    {
        detachedManager.LoadAgent(session.Agent.Id);
    }
}

// Визуальная связь агент→процесс (WORKSPACE_AESTHETICS): спавн detach-процесса
// пишет ребро-поток «агент запустил эту консоль» — нода процесса пульсирует как
// таргетированное событие (по образцу браузер-нод). Вешаем ПОСЛЕ перерегистрации
// переживших рестарт, чтобы восстановление не давало всплеск пульсов при старте.
detachedManager.OnSpawn = (agentId, pid, command) =>
{
    try
    {
        var container = projects.FindByAgent(agentId);
        container?.Supervisor.Links.Record(
            agentId.Value, $"proc-{agentId.Value}-{pid}", DateTimeOffset.UtcNow);
    }
    catch
    {
        // Визуализация не критична — не роняем трекинг процессов.
    }
};

app.MapGet("/health", () => Results.Ok(new
{
    status = "ok",
    dataDirectory,
    restoredSessions,
    agents = projects.Containers.Sum(c => c.Supervisor.Sessions.Count),
    projects = projects.Containers.Count,
    activeProject = projects.Active?.Project.Id,
}));

// USER_ATTENTION (волна 1): данные для колокольчика и маркеров нод — опрашивает
// attention.js. Не под /api: браузер не знает API-ключ, а данные не чувствительнее
// того, что Blazor UI и так показывает любому посетителю.
app.MapGet("/ui/attention", () =>
{
    var container = projects.Active;
    if (container is null)
    {
        return Results.Json(Array.Empty<object>());
    }

    var names = container.Supervisor.Sessions.ToDictionary(
        s => s.Agent.Id.Value, s => s.Agent.Name);
    return Results.Json(container.Attention.Items.Select(i => new
    {
        agent = i.AgentId,
        name = names.TryGetValue(i.AgentId, out var n) ? n : i.AgentId,
        // Ключи читает attention.js: «question» — спрашивает, «failure» — упал,
        // «final» — закончил. Failure раньше терялся за «final» (баг).
        kind = i.Kind switch
        {
            AttentionSignalKind.Question => "question",
            AttentionSignalKind.Failure => "failure",
            _ => "final",
        },
        ts = i.Ts.ToUnixTimeMilliseconds(),
        snippet = i.Snippet,
    }).ToArray());
});
app.UseWebSockets(); // BROWSER.md волна 3: /ws/browser/{agentId} (takeover-стрим)
app.MapShoggothApi();
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

app.Run();

// Поиск корня репозитория (вверх от bin-каталога до *.slnx/*.sln).
string? FindRepoRoot()
{
    var dir = new DirectoryInfo(AppContext.BaseDirectory);
    while (dir is not null)
    {
        if (dir.EnumerateFiles("*.slnx").Any() || dir.EnumerateFiles("*.sln").Any())
        {
            return dir.FullName;
        }

        dir = dir.Parent;
    }

    return null;
}

// Сравнение API-ключа за постоянное время (аудит): string.Equals — ранний выход
// на первом несовпавшем байте, по времени сравнения атакующий вычисляет префикс
// ключа. FixedTimeEquals сравнивает все байты. Длина ключа не секрет — ранний
// выход на несовпадении длин допустим.
static bool SecureApiKeyEquals(string? provided, string expected)
{
    if (provided is null)
    {
        return false;
    }

    var a = System.Text.Encoding.UTF8.GetBytes(provided);
    var b = System.Text.Encoding.UTF8.GetBytes(expected);
    return a.Length == b.Length && System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(a, b);
}
