using Shoggoth.Core.Agents;
using Shoggoth.Core.Chat;
using Shoggoth.Core.Compaction;
using Shoggoth.Core.Runtime;

namespace Shoggoth.Host;

/// <summary>Виды нод канвы «Пространство». Вынесено из Workspace.razor (Фаза 1 WORKSPACE_DECOMPOSE).</summary>
public enum WorkspaceNodeKind { Agent, Files, Browser, Process, Todo, Board }

/// <summary>
/// Снимок одной ноды канвы для рендера (Фаза 1 WORKSPACE_DECOMPOSE):
/// строится в Workspace.Rebuild() на каждый Hub.Changed, живёт один
/// рендер. Общие типы страницы и компонента AgentNode.
/// </summary>
public sealed class WorkspaceNodeModel
{
    public required string Id { get; init; }
    public string? ParentId { get; init; }
    public required string Name { get; init; }
    public WorkspaceNodeKind Kind { get; init; }
    public string State { get; init; } = "";
    public AgentSession? Session { get; init; }
    public List<ChatMessage> Messages { get; set; } = [];
    public bool Truncated { get; set; }
    public (string Content, string Reasoning)? LiveTail { get; set; }

    /// <summary>Живой тулз ноды (TOOL_VISIBILITY волна 3): имя, аргументы, вывод, старт.</summary>
    public LiveTool? CurrentTool { get; set; }
    public double AutoX { get; set; }
    public double AutoY { get; set; }

    /// <summary>
    /// Рёбра-потоки «кто писал в эту ноду» (CHAT_STYLE_EDGES волна 4):
    /// "fromId:epochMs,..." для data-flow-in; свежесть считает JS.
    /// </summary>
    public string FlowIn { get; set; } = "";

    /// <summary>
    /// Создан вручную (корень, не директор) — TEAM_SETUP: маркер «важной»
    /// ноды, в отличие от disposable-нод, которых спавнит директор.
    /// </summary>
    public bool IsHumanCreated { get; init; }

    /// <summary>
    /// Залочена (защита от kill_agent) — TEAM_SETUP: визуально отличается
    /// от обычных нод (замок в заголовке), чтобы «важные» ноды не терялись.
    /// </summary>
    public bool Locked { get; init; }

    /// <summary>
    /// Фоновый процесс (WorkspaceNodeKind.Process): pid, команда и путь к логу —
    /// летающая нода «чем агент занят» (живой хвост лога + оверлей консоли).
    /// </summary>
    public int Pid { get; init; }
    public string Command { get; init; } = "";
    public string LogPath { get; init; } = "";

    /// <summary>
    /// TODO-план агента (WorkspaceNodeKind.Todo, T-5): «тентакль с записной
    /// книжкой» — нода на канвасе с планом целей. Показ: есть план ИЛИ
    /// открыта вручную (ToggleTodoNode).
    /// </summary>
    public bool TodoForced { get; init; }
}

/// <summary>
/// UI-состояние ноды, переживающее перестроения списка нод: меню, панели,
/// инлайн-редактор сообщения, статусная строка. Ключ — id агента.
/// Владелец — страница (словарь _uis), компонент AgentNode получает
/// экземпляр параметром и мутирует его напрямую.
/// </summary>
public sealed class WorkspaceNodeUi
{
    public bool Collapsed;
    public bool MenuOpen;
    public bool PrioritiesOpen;
    // Пояснение механики в панели приоритетов ([?] в шапке) — по умолчанию
    // скрыто, чтобы панель не занимала лишнего места.
    public bool PrioritiesExtraOpen;
    public bool MemoryOpen;
    public bool FilesOpen;
    public bool ProcessesOpen;
    public bool EventsOpen;

    /// <summary>Панель инспекции системного промпта (SHELF_PROMPT): ручная +
    /// процедурная части и список тулз — что реально видит модель на ходе.</summary>
    public bool PromptOpen;
    public string StatusText = "";
    public int Uploads; // #101: идущие загрузки вложений — >0 блокирует отправку
    /// <summary>Сколько старых сообщений дополнительно подгружено в лог ноды
    /// кнопкой «показать старше» (к MaxMessages). Переживает Rebuild().</summary>
    public int LoadedOlder;
    public int? EditMessageId;
    public string EditContent = "";
    public string EditReasoning = "";
    public AgentLayers? Layers;
    public IReadOnlyList<string> FileList = [];
    public string? FilesRoot;
    public string? OpenFileContent;
}

/// <summary>
/// Общее изменяемое состояние нод канвы, которое страница и AgentNode
/// трогают вместе: замки скролла (🔒/🔓, общий ключ localStorage с
/// AgentChat — страница загружает их на первый рендер). Драфты,
/// вложения и in-flight отправок с Фазой 2 WORKSPACE_DECOMPOSE живут
/// в ChatComposer, а не здесь.
/// </summary>
public sealed class AgentNodeStore
{
    public Dictionary<string, bool> ChatLocks { get; } = [];
}
