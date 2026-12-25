using System.IO;
using System.Net.Http;
using System.Text.Json;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.Components.Routing;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;
using Shoggoth.Core.Agents;
using Shoggoth.Core.Background;
using Shoggoth.Core.BoardV2;
using Shoggoth.Core.Browser;
using Shoggoth.Core.Chat;
using Shoggoth.Core.Compaction;
using Shoggoth.Core.Events;
using Shoggoth.Core.IO;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Mcp;
using Shoggoth.Core.Projects;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.Security;
using Shoggoth.Core.SelfBuild;
using Shoggoth.Core.Slots;
using Shoggoth.Core.Storage;
using Shoggoth.Core.Todo;
using Shoggoth.Core.Toolbar;
using Shoggoth.Core.Tools;
using Shoggoth.Core.Tools.Images;
using Shoggoth.Core.Tools.Shell;
using Shoggoth.Host;
using Shoggoth.Host.Components;
using Shoggoth.Host.Components.Chat;
using Shoggoth.Host.Components.Layout;
using Shoggoth.Host.Components.Rail;
using Shoggoth.Infrastructure.Config;
using Shoggoth.Infrastructure.Llm;
using Shoggoth.Infrastructure.Profiles;

namespace Shoggoth.Host.Components.Pages;

public partial class Workspace
{
    // PROJECTS (волна 2, PROJECTS.md): граф рабочего пространства — per-project
    // (чаты, файлы, пины).
    [CascadingParameter] private ProjectContainer Proj { get; set; } = default!;

    private AgentSupervisor Supervisor => Proj.Supervisor;

    private PinnedFilesService Pinned => Proj.Pinned;

    private AgentFileService Files => Proj.Files;

    private IAgentStore Store => Proj.Agents;

    private TodoService Todos => Proj.Todos;

    // KANBAN_VISIBILITY волна 1: доска нужна, чтобы чип над нодой показывал не
    // только id задачи, но и её статус (цвет чипа). V2: источник правды —
    // KanbanV2 (опционален в контейнере — на всякий случай nullable).
    private V2KanbanService? Board => Proj.KanbanV2;

    /// <summary>
    /// Сколько последних сообщений рендерить в ноде. Хвост истории — это
    /// страховка от длинных историй И производительность: каждый узел лога —
    /// это DOM, а пересчёт стиля/лейаута/покраски пропорционален их числу
    /// (профайлер 2026-12-25: 5500 узлов = тормоза при стриме+драге, 1600 —
    /// плавно). Старое грузится по требованию кнопкой «показать старше»
    /// (LoadOlder), а не рендерится целиком.
    /// </summary>
    private const int MaxMessages = 40;

    /// <summary>Сколько старых сообщений добавляет одна кнопка «показать старше».</summary>
    private const int LoadOlderStep = 40;

    /// <summary>
    /// Подгрузить ещё <see cref="LoadOlderStep"/> старых сообщений в лог ноды
    /// (кнопка «↑ показать старше» в шапке хвоста). LoadedOlder живёт в
    /// WorkspaceNodeUi — переживает Rebuild() на каждый hub-тик.
    /// </summary>
    private void LoadOlder(string agentId)
    {
        var ui = Ui(agentId);
        ui.LoadedOlder += LoadOlderStep;
        Rebuild();
        StateHasChanged();
    }

    private readonly AgentNodeStore NodeStore = new();

    /// <summary>ChatComposer нод по id агента: page-level JSInvokable
    /// (paste / upload-state) маршрутизирует сюда (Фаза 2 WORKSPACE_DECOMPOSE).</summary>
    private readonly Dictionary<string, ChatComposer?> _composers = [];

    private void OnAgentNodeReady(AgentNode node) => _composers[node.Node.Id] = node.Composer;

    /// <summary>
    /// CHAT_VISUALS волна 4: строки виджета «Чат» на релсе — агенты проекта
    /// с сессией и число сообщений их разговоров.
    /// </summary>
    private IReadOnlyList<ChatProfilerWidget.AgentRow> ChatProfilerRows() =>
        Nodes
            .Where(n => n.Session is not null)
            .Select(n => new ChatProfilerWidget.AgentRow(
                n.Session!.Agent.Id,
                n.Session.Agent.Name,
                n.Session.Agent.State.ToString(),
                n.Session.ConversationSnapshot().Count))
            .ToList();

    /// <summary>Саммари свёрнутого виджета «Чат»: суммарные сообщения чатов.</summary>
    private string ChatProfilerSummary()
    {
        var total = Nodes
            .Where(n => n.Session is not null)
            .Sum(n => n.Session!.ConversationSnapshot().Count);
        return $"{total} msg";
    }

    private readonly Dictionary<string, WorkspaceNodeUi> _uis = [];

    /// <summary>
    /// MULTIMODAL волна 5: Ctrl+V — page-level paste-обработчик (chatPaste.
    /// attachPage в scroll.js). Textarea нод помечены data-paste-agent, JS
    /// грузит файл на сервер и маршрутизирует метаданные нужному агенту
    /// через OnUploadedFileForAgent.
    /// </summary>
    private DotNetObjectReference<Workspace>? _selfRef;

    private ReaderOverlay.ReaderView? reader;
    /// <summary>
    /// Множество агентов, у которых нода TODO-плана открыта вручную (T-5):
    /// переживает Rebuild (кэш нод пересобирается), пока агент жив.
    /// </summary>
    private readonly HashSet<string> _todoNodesOpendown = [];

    /// <summary>
    /// Агенты, у которых нода TODO-плана СКРЫТА кнопкой «×» (T-5): даже при
    /// наличии плана нода не рисуется, пока юзер не нажмёт «☑ TODO»
    /// (ToggleTodoNode — снимает скрытие и открывает).
    /// </summary>
    private readonly HashSet<string> _todoNodesHidden = [];

    /// <summary>Синглтон-ноды канвы («__board», «__files»), скрытые «×» в шапке
    /// или тумблером в меню агента. Переживает Rebuild — нода не рисуется, пока
    /// юзер её не вернёт (полный unmount, а не display:none).</summary>
    private readonly HashSet<string> _hiddenAuxNodes = [];

    private List<WorkspaceNodeModel> Nodes = [];
    private CanvasRefresh? _streamRefresh;
    private ProjectContainer? _streamProject;
    private bool _disposed;

    /// <summary>Хаб браузеров (BROWSER.md волна 3): null — фича выключена.</summary>
    private IBrowserHub? _browserHub;

    /// <summary>Оверлей браузера (BROWSER.md §7.2): id агента, либо null.</summary>
    private string? _browserOverlayAgentId;
    private string? _browserOverlayAgentName;

    /// <summary>
    /// Оверлей консоли фонового процесса: какой процесс смотрим, либо null.
    /// Снимок полей ноды — нода может исчезнуть (процесс вышел), а лог-файл
    /// остаётся читаемым.
    /// </summary>
    private ConsoleTarget? _console;

    private sealed record ConsoleTarget(
        string AgentId, string AgentName, string Command, int Pid, string LogPath);

    // CHAT_STYLE_EDGES (волна 3): личные настройки отображения (localStorage,
    // UiPrefs — тот же ключ, что у страницы чата и Settings). Волна 4: стиль
    // рёбер графа (реестр в workspace.js, выбор переживает перезагрузку).
    private bool ShowSignatures = true;

    /// <summary>
    /// Скрывать tool-вызовы/результаты в логе ноды (UiPrefs.HideToolMessages).
    /// Раньше/workspace всегда показывал полный ход; теперь — по_prefs.
    /// </summary>
    private bool HideWorkspaceTools;

    /// <summary>
    /// CHAT_VISUALS волна 2: результат тулзы инлайн в строке вызова
    /// (UiPrefs.InlineToolResults); отдельный пузырь role=tool в логе ноды
    /// не рендерится.
    /// </summary>
    private bool InlineToolResults = true;

    /// <summary>
    /// Канбан-чип над нодой (UiPrefs.ShowTaskChip, KANBAN_VISIBILITY волна 1):
    /// вкл — чип «T-42 · Ревью» над нодой (бейдж «задача T-XX» скрыт); выкл —
    /// чип не рисуется, бейдж в meta-ряду возвращается. Дефолт вкл.
    /// </summary>
    private bool ShowTaskChip = true;

    /// <summary>
    /// Эстетика ноды-доски (UiPrefs.BoardStyle, KANBAN_VISIBILITY волна 5):
    /// classic / aquarium / spores / abyss. Передаётся в BoardNode (класс стиля
    /// на аквариуме + data-атрибут для board.js). Дефолт classic.
    /// </summary>
    private string _boardStyle = "classic";

    // ── Виджет рельса «📋 Канбан» (KANBAN_VISIBILITY волна 2) ──────────────
    // Режим отображения (компакт/детально) — личная настройка этого браузера
    // (localStorage), переключается гаечным ключом виджета. Сам виджет и его
    // настройки живут в BuildRailWidgets(); релс — только механизм.
    private string _kanbanWidgetMode = "compact";

    protected override void OnInitialized()
    {
        _browserHub = Services.GetService<IBrowserHub>();
        Hub.Changed += OnChanged;
        Hub.CanvasChanged += OnStreamChanged;
        Slots.EnabledChanged += OnEnabledChanged;
        Rebuild();
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (firstRender)
        {
            await JS.InvokeVoidAsync("workspace.init", "ws-canvas");

            // MULTIMODAL волна 5: Ctrl+V в композеры нод — page-level привязка
            // (ref живёт вместе с компонентом; перерисовку канвы переживает).
            _selfRef ??= DotNetObjectReference.Create(this);
            try
            {
                await JS.InvokeVoidAsync("chatPaste.attachPage", _selfRef);
            }
            catch
            {
                // JS недоступен — Ctrl+V не сработает, страница жива.
            }

            // Драфты ввода теперь загружает сам ChatComposer на первый рендер
            // (Фаза 2 WORKSPACE_DECOMPOSE).

            // Замок скролла (🔒/🔓): те же ключи, что у страницы чата агента —
            // замок общий между нодой канвы и полным чатом. Нет записи — закрыт.
            var loadedLocks = false;
            foreach (var node in Nodes.Where(n => n.Kind == WorkspaceNodeKind.Agent))
            {
                try
                {
                    var lockVal = await JS.InvokeAsync<string?>("getItem", WorkspaceStorageKeys.ChatLock(node.Id));
                    NodeStore.ChatLocks[node.Id] = lockVal != "0";
                    if (lockVal == "0")
                    {
                        loadedLocks = true; // не-дефолт — перерисовать кнопку замка
                    }
                }
                catch
                {
                    // localStorage недоступен — замок остаётся закрытым (дефолт).
                }
            }

            // CHAT_STYLE_EDGES (волна 3/4): личные настройки (подписи) и стиль
            // рёбер графа. localStorage/JS-модуль недоступны — дефолты
            // (подписи вкл, прямые линии); косметика не убивает circuit.
            var loadedPrefs = false;
            try
            {
                var prefsJson = await JS.InvokeAsync<string?>("getItem", UiPrefs.StorageKey);
                var prefs = UiPrefs.Parse(prefsJson);
                ShowSignatures = prefs.ShowSignatures;
                HideWorkspaceTools = prefs.HideToolMessages; // вынос hide-tools и в workspace
                InlineToolResults = prefs.InlineToolResults; // CHAT_VISUALS волна 2
                ShowTaskChip = prefs.ShowTaskChip; // KANBAN_VISIBILITY волна 1
                _boardStyle = prefs.BoardStyle is "aquarium" or "spores" or "abyss"
                    ? prefs.BoardStyle
                    : "classic"; // KANBAN_VISIBILITY волна 5

                loadedPrefs = true;
            }
            catch
            {
                // best-effort
            }

            // KANBAN_VISIBILITY волна 2: режим виджета «📋 Канбан» — отдельный
            // ключ (настройка виджета, не UiPrefs). Битый/нет → дефолт compact.
            try
            {
                var mode = await JS.InvokeAsync<string?>("getItem", WorkspaceStorageKeys.KanbanMode);
                if (mode == "detailed")
                {
                    // Только не-дефолт требует перерисовки; «compact» и нет
                    // записи — уже дефолт, StateHasChanged лишний.
                    _kanbanWidgetMode = "detailed";
                    loadedPrefs = true;
                }
            }
            catch
            {
                // best-effort
            }

            if (loadedPrefs || loadedLocks)
            {
                StateHasChanged();
            }
        }

        // Залипание скролла нод к концу: при первой отрисовке — принудительно,
        // дальше — только если пользователь не уехал читать историю.
        // Best-effort: если JS-модуль устарел/не загрузился (нет функции),
        // косметика не должна убивать circuit — страница важнее залипания.
        try
        {
            await JS.InvokeVoidAsync("workspace.pinBodies", firstRender);
        }
        catch
        {
            // залипание скролла — best-effort
        }

        // Открытая панель «приоритеты» привязывается к фактической позиции
        // ноды (JS мог переопределить AutoX/AutoY из сохранённой раскладки).
        if (Nodes.Any(n => n.Session is not null && Ui(n.Id).PrioritiesOpen))
        {
            try
            {
                await JS.InvokeVoidAsync("workspace.syncPrioritiesPanels");
            }
            catch
            {
                // панель останется у AutoX/AutoY — best-effort
            }
        }
    }

    private void OnEnabledChanged() => InvokeAsync(StateHasChanged);

    private void OnChanged() => InvokeAsync(() =>
    {
        if (_disposed || Projects.Active != Proj) return;
        Rebuild();
        StateHasChanged();
    });

    private void OnStreamChanged(ProjectContainer project)
    {
        if (_disposed || Projects.Active != project) return;
        _ = InvokeAsync(() =>
        {
            if (_disposed || Projects.Active != project) return;
            if (_streamProject != project)
            {
                _streamRefresh?.Dispose();
                _streamProject = project;
                _streamRefresh = new CanvasRefresh(TimeSpan.FromMilliseconds(250), () =>
                {
                    if (_disposed) return;
                    _ = InvokeAsync(() =>
                    {
                        if (_disposed || Projects.Active != project || _streamProject != project) return;
                        Rebuild();
                        StateHasChanged();
                    });
                });
            }
            _streamRefresh?.Request();
        });
    }

    [JSInvokable]
    public void OnUploadedFileForAgent(
        string agentId,
        string path,
        string mime,
        long size,
        string fileName)
    {
        // Вложения владеет ChatComposer ноды (Фаза 2 WORKSPACE_DECOMPOSE).
        if (_composers.TryGetValue(agentId, out var composer) && composer is not null)
        {
            composer.AddUploadedFile(path, mime, size, fileName);
        }
    }

    /// <summary>
    /// Состояние загрузки вложений (#101): JS сигналит о старте/финише пакета
    /// paste/drag&drop конкретной ноды. Счётчик >0 блокирует отправку (кнопка
    /// disabled + guard в SendAsync). Вызывается из JS (scroll.js).
    /// </summary>
    [JSInvokable]
    public void OnUploadState(string agentId, bool started, string? error)
    {
        // Счётчик uploads владеет ChatComposer ноды (Фаза 2 WORKSPACE_DECOMPOSE).
        if (_composers.TryGetValue(agentId, out var composer) && composer is not null)
        {
            composer.NotifyUploadState(started, error);
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _streamRefresh?.Dispose();
        _selfRef?.Dispose();
        Hub.Changed -= OnChanged;
        Hub.CanvasChanged -= OnStreamChanged;
        Slots.EnabledChanged -= OnEnabledChanged;
    }
}
