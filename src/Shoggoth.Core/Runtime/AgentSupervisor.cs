using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Threading.Channels;
using Shoggoth.Core.Agents;
using Shoggoth.Core.Browser;
using Shoggoth.Core.Chat;
using Shoggoth.Core.Compaction;
using Shoggoth.Core.Concurrency;
using Shoggoth.Core.Events;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Mcp;
using Shoggoth.Core.Notifications;
using Shoggoth.Core.Roslyn;
using Shoggoth.Core.Scripts;
using Shoggoth.Core.Serialization;
using Shoggoth.Core.Slots;
using Shoggoth.Core.Storage;
using Shoggoth.Core.Tools;
using Shoggoth.Core.Tools.Images;
using Shoggoth.Core.Tools.Management;
using static Shoggoth.Core.Runtime.TurnRetryBudget;

namespace Shoggoth.Core.Runtime;

/// <summary>Сессия агента: профиль + разговор + inbox + состояние хода.</summary>
public sealed class AgentSession
{
    // Маркер ссылки живёт ровно столько, сколько этот экземпляр сессии.
    public Guid EfficiencySession { get; } = Guid.NewGuid();

    public required Agent Agent { get; init; }

    internal TurnJournal Turns { get; } = new();
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<TurnTrace> RecentTurns => Turns.Recent;

    /// <summary>
    /// Профиль агента. Подтягивается в начале каждого хода из реестра
    /// (DESIGN §16.1: правка в UI действует со СЛЕДУЮЩЕГО хода, волна 2, P3-22).
    /// </summary>
    public required AgentProfile Profile { get; set; }

    public List<ChatMessage> Conversation { get; init; } = [];

    /// <summary>
    /// Сколько сообщений разговора уже персистнуто в history.jsonl (аудит:
    /// append-only история). Конец хода дописывает только хвост
    /// Conversation[persisted..] — O(новых), а не O(всех). Surgery (правка/
    /// откат/реролл) и компакция делают полный SaveHistory и сбрасывают счётчик
    /// в Conversation.Count. На реставре = числу сообщений, прочитанных из
    /// файла (0 — если system-промпт синтезирован, а файл пуст).
    /// Мутируется потоком хода / surgery'ей (те под локом Running=false) —
    /// фактически сериализованы. Свойство (а не поле) — чтобы персист-
    /// счётчик нельзя было захватить по значению/передать как ref.
    /// </summary>
    public int HistoryPersistedCount { get; set; }

    public Queue<InboxMessage> Inbox { get; } = new();

    public MessageIdState MessageIds { get; init; } = new();

    /// <summary>Порядковый номер спавна (переизбрание директора, волна 2, P1-2).</summary>
    internal long SpawnOrder;

    private int _running;

    /// <summary>Ход идёт (гвард «один ход на агента», DESIGN.md §16.1).</summary>
    public bool Running => Volatile.Read(ref _running) != 0;

    /// <summary>Последний ход явно уступил слот. История сохраняет этот признак и после рестарта.</summary>
    public bool WaitingForMessage
    {
        get
        {
            if (Running || Agent.State != AgentState.Idle) return false;
            lock (ConversationGate)
            {
                return Conversation.Count >= 2
                    && Conversation[^1] is { Role: ChatRole.Tool, Evidence.Outcome: CallOutcome.Routed } result
                    && Conversation[^2].ToolCalls is [{ Name: TerminalTools.YieldUntilMessage } call]
                    && call.Id == result.ToolCallId;
            }
        }
    }

    /// <summary>
    /// Атомарный вход в ход (Interlocked): второй конкурентный вызов получает false —
    /// гвард «один ход на агента» не check-then-act, а compare-and-swap.
    /// </summary>
    internal bool TryBeginTurn() => Interlocked.CompareExchange(ref _running, 1, 0) == 0;

    internal void EndTurn() => Volatile.Write(ref _running, 0);

    /// <summary>
    /// Агента убили во время хода: ход не имеет права возвращать сессию в Idle
    /// и персистить состояние (иначе убитый агент «восстаёт» после рестарта).
    /// Читается/пишется под lock (см. AgentSupervisor.Kill / RunTurnAsync finally).
    /// </summary>
    internal bool Killed;

    /// <summary>
    /// Сериализация inbox-операций (Send / dequeue в ходе / RouteTerminal):
    /// очередь и её персистентность в сторе меняются атомарно.
    /// </summary>
    internal readonly object InboxGate = new();

    /// <summary>
    /// Сериализация мутаций разговора (AgentLoop, dequeue inbox, компакция)
    /// и снимков для читателей (волна 2, P1-3). Порядок локов: InboxGate →
    /// ConversationGate (обратного порядка нигде нет).
    /// </summary>
    internal readonly object ConversationGate = new();

    /// <summary>
    /// Снимок разговора для читателей (UI/тулзы): под тем же локом, что и
    /// мутации, иначе перечисление List падает на конкурентной мутации
    /// (волна 2, P1-3).
    /// </summary>
    public IReadOnlyList<ChatMessage> ConversationSnapshot()
    {
        lock (ConversationGate)
        {
            return Conversation.ToList();
        }
    }

    public EfficiencyHistory EfficiencySnapshot()
    {
        lock (ConversationGate)
        {
            return EfficiencyHistory.Capture(Conversation);
        }
    }

    /// <summary>
    /// Оверрайд усилия размышления для этой сессии (QP: комбо у ввода).
    /// Null — берётся из профиля. Персистится в state.json.
    /// </summary>
    public string? ReasoningEffortOverride { get; set; }

    /// <summary>
    /// Горячий оверрайд параметров семплера (set_agent_sampling): null-поля —
    /// значения профиля. Null — оверрайда нет. Персистится в state.json,
    /// действует со следующего хода (как <see cref="ReasoningEffortOverride"/>).
    /// </summary>
    public AgentSamplingOverride? SamplingOverride { get; set; }

    /// <summary>
    /// Активные полки (TOOL_SHELVES): имена групп, тулзы которых рекламируются
    /// агенту в этом ходу. Инициализируются из profile.DefaultShelves при спавне;
    /// персистятся в state.json (write-through). Мутации — только через
    /// супервайзер (ActivateShelf/DeactivateShelf/flush-хуки).
    /// </summary>
    public List<string> ActiveShelves { get; set; } = [];

    /// <summary>
    /// Полки, помеченные на staged-деактивацию (TOOL_SHELVES §3.6): остаются в
    /// ActiveShelves до ближайшей естественной смены промпта (компакция/смена
    /// сервера/реставр), тогда снимаются батчем. Пере-активация отменяет пометку.
    /// </summary>
    public List<string> PendingShelves { get; set; } = [];

    /// <summary>
    /// Тогл «кому уходит конечный ответ» (DIRECTOR_PROTOCOL, волна 2): true —
    /// на юзер-ходах финальный текст остаётся в чате (юзер принимает роль
    /// принимающего), false (default) — уходит спавнеру. Влияет ТОЛЬКО на
    /// юзер-ходы (весь батч human или пустой); автономные ходы (есть не-human
    /// источник) всегда идут спавнеру — тогл на них не влияет. Персистится
    /// в state.json.
    /// </summary>
    public bool FinalAnswerToUser { get; set; }

    /// <summary>
    /// Последний отчёт: чистовой финальный текст хода (ставит RouteFinalText,
    /// DIRECTOR_PROTOCOL §2). Читается agent_status/read_agent как отчёт агента.
    /// </summary>
    public string? LastReport { get; set; }

    /// <summary>
    /// Ошибка последнего хода (null — ошибок нет). Видимость отказов (P0):
    /// UI показывает бейдж, ошибка не глотается молча.
    /// </summary>
    public string? LastError { get; set; }

    public DateTimeOffset? LastErrorAt { get; set; }

    /// <summary>
    /// Endpoint, реально использованный последним ходом (id). Ставится в
    /// ResolveLlm; НЕ персистится (сбрасывается при рестарте, как токены).
    /// UI показывает видимость: если отличается от головы эффективного списка
    /// приоритетов (EffectiveServerPreference) — голова списка лёг/выключена,
    /// ходы уходят на следующий доступный (SERVER_PREFERENCE).
    /// </summary>
    public string? LastServerId { get; set; }

    /// <summary>
    /// Аренда слота, удерживаемая МЕЖДУ ходами (SLOT_LIFETIME). ставится ходом,
    /// завершившимся ответом ЧЕЛОВЕКУ (воркер/менеджер с живым спавнером): человек
    /// может продолжить, слот должен остаться тёплым (иначе — пересчёт KV-кеша с
    /// нуля на следующем ходе). Следующий ход переиспользует эту аренду вместо
    /// новой. Освобождается: ходом, отчитавшимся наверх / директору после ответа
    /// человеку / Kill. Не персистится (слот — in-memory ресурс gate'а).
    /// </summary>
    public SlotManager.TurnSlotLease? HeldSlotLease { get; internal set; }

    internal SlotManager.TurnSlotLease? TakeHeldSlot()
    {
        lock (this)
        {
            var lease = HeldSlotLease;
            HeldSlotLease = null;
            return lease;
        }
    }

    /// <summary>
    /// Накопленный расход токенов (статистика сессии; сбрасывается при рестарте).
    /// Аудит: счётчик пишет поток хода, читает UI — Interlocked/Volatile, чтобы
    /// инкремент не терял обновление, а чтение long не было torn (на 32-бит).
    /// </summary>
    private long _promptTokens;
    private long _completionTokens;

    public long PromptTokens
    {
        get => Volatile.Read(ref _promptTokens);
        set => Volatile.Write(ref _promptTokens, value);
    }

    public long CompletionTokens
    {
        get => Volatile.Read(ref _completionTokens);
        set => Volatile.Write(ref _completionTokens, value);
    }

    /// <summary>Атомарное добавление расхода хода (вызывается из цикла хода).</summary>
    internal void AddTokens(long prompt, long completion)
    {
        Interlocked.Add(ref _promptTokens, prompt);
        Interlocked.Add(ref _completionTokens, completion);
    }

    // — Компакция контекста (DESIGN §16.5): видимость для UI ————————

    private int _compacting;

    /// <summary>Идёт компакция (ручная или автоматическая) — UI показывает «сжатие…».</summary>
    public bool Compacting => Volatile.Read(ref _compacting) != 0;

    internal void SetCompacting(bool value) => Volatile.Write(ref _compacting, value ? 1 : 0);

    // — Пауза на ошибке сервера (DIRECTOR_PROTOCOL, волна 4): видимость для UI —

    private int _waitingForSlot;

    /// <summary>
    /// Агент на паузе из-за ошибки сервера (5xx): ждёт слота/восстановления
    /// сервера (ретраит ход в рамках бюджета). Это ФЛАГ, а не новая нода
    /// стейт-машины (Idle/Waiting/Running/Dead заняты). UI показывает
    /// «пауза — ждёт слот».
    /// </summary>
    public bool WaitingForSlot => Volatile.Read(ref _waitingForSlot) != 0;

    internal void SetWaitingForSlot(bool value) => Volatile.Write(ref _waitingForSlot, value ? 1 : 0);

    /// <summary>Стадия компакции («Суммаризация» / «Объединение слоёв») — для UI.</summary>
    public string? CompactionStage { get; set; }

    /// <summary>
    /// Живое превью компакции: стримящаяся сводка сегмента (паттерн QP
    /// CompactionPreview). Null — компакция не идёт / превью ещё не начато.
    /// </summary>
    public string? CompactionPreview { get; set; }

    /// <summary>Время последней успешной компакции (null — не было).</summary>
    public DateTimeOffset? LastCompactedAt { get; set; }

    /// <summary>Число успешных компакций за жизнь сессии.</summary>
    public int CompactionCount { get; set; }
}

/// <summary>
/// Итог хода (DESIGN.md §16.1): частичная статистика несётся и при отмене/ошибке —
/// это данные для постмортема.
/// </summary>
public sealed class TurnOutcome
{
    /// <summary>Ход не стартовал: агент занят.</summary>
    public bool Busy { get; set; }

    public bool Canceled { get; set; }

    public string? Error { get; set; }

    /// <summary>Какая терминальная тулза завершила ход.</summary>
    public string? TerminalTool { get; set; }

    public string? TerminalArguments { get; set; }

    /// <summary>Финальный текст, если модель закончила текстом (не терминальной тулзой).</summary>
    public string? FinalText { get; set; }

    public int Iterations { get; set; }

    public int ToolCalls { get; set; }

    /// <summary>
    /// Имя последней тулзы этого хода (для постмортема и уведомления спавнера
    /// об ошибке: «где умер» — FAILURE_NOTIFICATION).
    /// </summary>
    public string? LastToolCall { get; set; }

    /// <summary>Токены этого хода (из Final-чанков, DESIGN.md §16.1).</summary>
    public int PromptTokens { get; set; }

    public int CompletionTokens { get; set; }

    public TimeSpan Duration { get; set; }
}

/// <summary>Исход компакции контекста (для ручной кнопки UI и автоматической).</summary>
public enum CompactionOutcome
{
    /// <summary>Разговор сжат: слои памяти обновлены, история заменена.</summary>
    Compacted,

    /// <summary>Сжимать нечего: разговор короче порога или сводка пуста.</summary>
    NothingToCompact,

    /// <summary>Компакция упала (ход не ломается; история и бэкап целы, §16.5).</summary>
    Failed,

    /// <summary>Компакция не настроена (нет стора/опций — тесты, прямой запуск).</summary>
    NotConfigured,

    /// <summary>Сводка могла быть принята шлюзом, автоматика не должна повторять её.</summary>
    Unknown,
}

/// <summary>
/// Супервайзер агентов (DESIGN.md §3.3, §4): spawn/kill, исполнение ходов,
/// маршрутизация терминальных тулз, inbox, персистентность и восстановление
/// после рестарта (§8.3). Директор — обычный агент с профилем "director"
/// (первый заспавненный получает роль). Ходы запускаются явно
/// (RunTurnAsync/RunUntilIdleAsync) — фоновый цикл и wake-каналы подключит Host.
///
/// <para>
/// Этот код управляет <b>жизненным циклом агентов</b>: spawn/kill, сессии,
/// messaging (inbox/wake), слоты, исполнение ходов, компакция, маршрутизация
/// финального текста. Его функционал посвящён именно этому. Задачи, канбан и
/// назначения — НЕ его дело: это зона V2-канбана (ProjectContainer.KanbanV2),
/// мост — тулзы. При изменении будь внимателен к архитектуре: не тащи в
/// супервайзер логику задач/канбана.
/// </para>
/// </summary>
public sealed class AgentSupervisor
{
    private readonly IToolRegistry _tools;
    private readonly IEventLog _events;
    private readonly SlotManager _slots;
    private readonly IAgentStore? _store;
    private readonly CompactionOptions? _compaction;
    private readonly ToolLimitsOptions? _toolLimits;
    private readonly HostRuntimeOptions? _hostOptions;
    private readonly RoslynOptions? _roslynOptions;
    private readonly MultimodalOptions? _multimodal;

    /// <summary>
    /// Хаб браузеров агентов (BROWSER.md §4.3): вкладка закрывается при kill
    /// агента. Null — фича выключена (тесты/прямой запуск).
    /// </summary>
    private readonly IBrowserHub? _browserHub;

    /// <summary>
    /// Живой провайдер папки проекта (PROJECTS.md «Рабочая папка»): контекст
    /// «работаем тут» в промпте + WorkDir агента по умолчанию. Null — папка не
    /// задана (тесты/прямой запуск/проект без папки).
    /// </summary>
    private readonly Func<string?>? _projectWorkDir;

    /// <summary>
    /// #123: текущий корень проекта — единственная рабочая папка для всех
    /// агентов. Null — папка не задана. Используется AgentFileService (обзор
    /// файлов в UI) и AgentInbox (резолв пинов) вместо убранной per-agent
    /// WorkDir. Живой провайдер — смена корня видна сразу.
    /// </summary>
    public string? GetProjectWorkDir() => _projectWorkDir?.Invoke();

    /// <summary>
    /// Цель Roslyn-диагностики (ROSLYN.md волна 4): per-agent трек C#-проекта
    /// либо домашний солюшен. AgentLoop резолвит её на батч .cs-правок. Null —
    /// диагностика только по домашнему солюшену (прежнее поведение).
    /// </summary>
    private readonly Shoggoth.Core.Tools.Roslyn.RoslynToolTarget? _roslynTarget;

    private readonly AgentLoop _loop = new();

    // Коллабораторы (аудит: разрез бог-класса). Каждая область вынесена в
    // связный класс; супервайзер оркестрирует и делегирует публичный API.
    private readonly AgentHistorySurgery _history;
    private readonly ShelfManager _shelves;
    private readonly TurnLeaseAcquirer _leases;
    private readonly AgentCompactionCoordinator _compactionCoordinator;
    private readonly AgentInbox _inbox;
    private readonly FinalTextRouter _finalTextRouter;
    private readonly TerminalRouter _router;
    private readonly Channel<AgentId> _wakeQueue = Channel.CreateUnbounded<AgentId>();
    private readonly RefCountedGates _turnGates = new();
    private readonly ConcurrentDictionary<AgentId, CancellationTokenSource> _turnCts = new();
    private volatile bool _paused;

    // #145: продолжение хода после ребилда (T-17), отложенное пока проект на
    // паузе. Маркер потребляется хостом до ContinueAfterRebuildAsync, поэтому
    // «пропустить» нельзя — запоминаем агента и проводим ход в Resume
    // (активация проекта). Пишется/чистится под _deferredGate.
    private readonly object _deferredGate = new();
    private AgentId? _deferredContinueAfterRebuild;

    /// <summary>
    /// Глобальные приоритеты серверов (SERVER_PREFERENCE): хвост цепочки
    /// «нода → профиль → глобал → авто». Ставится из Program.cs
    /// (config/server-preference.json); мутабельно — правка из UI действует
    /// немедленно (резолв читает на каждом ходе).
    /// </summary>
    public ServerPreferenceOptions ServerPreference { get; set; } = new();

    // Сессии и профили читаются из UI-потоков, wake-задач и тулз одновременно —
    // только конкурентные коллекции (иначе гонки и «collection was modified»).
    private ConcurrentDictionary<string, AgentProfile> _profiles = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<AgentId, AgentSession> _sessions = new();

    // AgentId записей на диске, НЕ ставших сессиями (Dead либо пропуск D-18 —
    // профиль не найден): их state.json/history.jsonl остаются в каталоге, и
    // новый Spawn не должен переиспользовать id — иначе затёр бы запись старого
    // агента (а при рестарте тот «восстал» бы с чужой историей). Заполняется
    // только в RestoreSessions (до старта обработки запросов), читается в Spawn.
    private readonly ConcurrentDictionary<AgentId, byte> _reservedAgentIds = new();

    // Порядок спавна — для детерминированного переизбрания директора (P1-2).
    private long _spawnCounter;

    public AgentSupervisor(
        IToolRegistry tools,
        IEventLog events,
        SlotManager slots,
        IAgentStore? store = null,
        CompactionOptions? compactionOptions = null,
        ToolLimitsOptions? toolLimits = null,
        HostRuntimeOptions? hostOptions = null,
        RoslynOptions? roslynOptions = null,
        MultimodalOptions? multimodal = null,
        PinnedFilesService? pinnedFiles = null,
        IBrowserHub? browserHub = null,
        Func<string?>? projectWorkDir = null,
        Shoggoth.Core.Tools.Roslyn.RoslynToolTarget? roslynTarget = null)
    {
        _tools = tools;
        _events = events;
        _slots = slots;
        _store = store;
        _compaction = compactionOptions;
        _toolLimits = toolLimits;
        _hostOptions = hostOptions;
        _roslynOptions = roslynOptions;
        _multimodal = multimodal;
        _browserHub = browserHub;
        // Папка проекта (PROJECTS.md «Рабочая папка»): живой провайдер — читает
        // Project.WorkDir в момент вызова (директор мог сменить её между ходами).
        _projectWorkDir = projectWorkDir;
        // Цель Roslyn-диагностики (per-agent трек либо домашний солюшен):
        // AgentLoop резолвит её на батч правок (ROSLYN.md волна 4).
        _roslynTarget = roslynTarget;

        // Хирургия истории: сессию ищет через FindSession, ход проводит
        // колбэком супервайзера (ContinueTurnAsync → RunTurnAsync); об изменении
        // истории оповещает UI безопасным raise'ом события HistoryChanged.
        _history = new AgentHistorySurgery(
            FindSession, store, id => ContinueTurnAsync(id), RaiseHistoryChanged);

        // Полки тулзов: сессию ищет через FindSession, персистит в store,
        // об изменении оповещает безопасным raise'ом SessionsChanged.
        _shelves = new ShelfManager(
            FindSession, store, tools, () => SafeEvents.Invoke(SessionsChanged, OnEventError));

        // Аренда слота хода: предпочтения резолвит супервайзер (резолвер),
        // SessionsChanged — безопасным raise'ом (D-8).
        _leases = new TurnLeaseAcquirer(
            slots, EffectiveServerPreference, IsSoftPreference, store, events, _shelves,
            () => SafeEvents.Invoke(SessionsChanged, OnEventError));

        // Компакция: тот же резолв LLM, что и у хода (слот/фолбэк/подпись),
        // оповещение UI — безопасным raise'ом события CompactionChanged.
        // onCompacted — TOOL_SHELVES: компакция есть естественная смена промпта,
        // батчим с ней staged-деактивации полок и снимаем неиспользуемые.
        _compactionCoordinator = new AgentCompactionCoordinator(
            store, compactionOptions, multimodal, events,
            FindSession, ResolveLlm, RaiseCompactionChanged, _shelves.OnCompacted, slots.ModelProfiles,
            AssembleSystemPrompt);

        // Inbox: общая коллекция сессий (FindAgent/Enqueue перебирают её),
        // wake-канал и raise SessionsChanged — собственность супервайзера.
        // pinnedFiles — список закреплённых файлов в ПЕРВОМ сообщении агенту
        // (документация проекта; null — фича выключена, тесты/прямой запуск).
        _inbox = new AgentInbox(
            _sessions, store, events, Links, Wake,
            () => SafeEvents.Invoke(SessionsChanged, OnEventError),
            pinnedFiles, _projectWorkDir);

        // Финальный текст хода: сессии и пробуждение — через делегаты,
        // Attention читается через провайдер (хост ставит его позже).
        _finalTextRouter = new FinalTextRouter(
            FindSession, () => Sessions, events, _inbox, Wake, Links, () => Attention);

        _router = new TerminalRouter(_inbox, events);
    }

    /// <summary>
    /// D-8 (волна 4): исключение подписчика публичного события не ломает вызывающий
    /// критический путь — фиксируем в журнале событий и идём дальше.
    /// </summary>
    private void OnEventError(Exception ex) => SafeEvents.ReportSubscriberError(_events, ex);

    /// <summary>Срабатывает на каждое событие каждого хода агентов (UI/харнесс).</summary>
    public event Action<AgentId, AgentEvent>? OnAgentEvent;

    /// <summary>Состав сессий изменился (spawn/kill/send/assign/конец хода) — для live-UI.</summary>
    public event Action? SessionsChanged;

    public SlotWait? QueueFor(AgentId id) => _slots.QueueFor(id.Value);

    public event Action? SlotQueueChanged
    {
        add => _slots.QueueChanged += value;
        remove => _slots.QueueChanged -= value;
    }

    /// <summary>
    /// Агент убит (kill_agent/UI). Хук для пост-уборки, привязанной к личности
    /// агента, а не к его вкладке: архивация скачиваний (BROWSER.md §4.4 —
    /// директор мог забыть, что агент что-то скачал). Срабатывает после удаления
    /// сессии и закрытия браузерной вкладки.
    /// </summary>
    public event Action<AgentId>? AgentKilled;

    /// <summary>
    /// Ход агента завершился ЛЮБЫМ исходом (успех/ошибка/отмена) — для очистки
    /// live-буферов UI (волна 3, W3-1): ход, упавший с исключением или отменённый,
    /// не эмитит AgentDone/Error, и буфер стрима иначе прилипает к следующему ходу.
    /// </summary>
    public event Action<AgentId>? TurnEnded;

    /// <summary>
    /// Состояние компакции изменилось (старт / порция превью / конец) — UI
    /// перерисовывает панель «сжатие…» и баннер «история сжата». Превью
    /// троттлится до ~10 раз в секунду на агента (сам супервайзер).
    /// </summary>
    public event Action<AgentId>? CompactionChanged;

    /// <summary>
    /// История разговора изменилась хирургией (правка/откат/реролл) — UI
    /// перерисовывает чат. Без этого события страницы с кэшированным списком
    /// сообщений (/workspace) показывают старый разговор до полной
    /// перезагрузки страницы (Ctrl+F5).
    /// </summary>
    public event Action<AgentId>? HistoryChanged;

    /// <summary>
    /// Буфер сигналов внимания (USER_ATTENTION): на каждый финальный ответ
    /// пишем элемент — UI (маркер ноды, колокольчик) показывает «агент закончил».
    /// Nullable: тесты/харнесс могут не заводить буфер.
    /// </summary>
    public AttentionService? Attention { get; set; }

    /// <summary>
    /// Глобальный сервис нотификаций (NOTIFICATIONS.md): ошибка закрытия
    /// browser-вкладки постится в панель уведомлений. Nullable: тесты/харнесс
    /// могут не заводить. Ставится композиционным корнем (фабрика контейнеров).
    /// </summary>
    public NotificationService? Notifications { get; set; }

    /// <summary>Компакция настроена (стор + опции) — кнопка «Сжать» в UI.</summary>
    public bool CompactionEnabled => _store is not null && _compaction is not null;

    // Сериализация мутаций DirectorId: Spawn-назначение vs Kill-сброс+переизбрание
    // (волна 3, W3-7) — иначе интерливинг оставляет двух «директоров».
    // Чтение (RouteTerminal, UI, Program) тоже идёт под тем же локом: протокол
    // единый, а lock-free чтение nullable-структуры не атомарно (аудит).
    private readonly object _directorLock = new();
    private AgentId? _directorId;

    public AgentId? DirectorId
    {
        get { lock (_directorLock) return _directorId; }
    }

    /// <summary>
    /// Поточные связи для рёбер-потоков графа /workspace (CHAT_STYLE_EDGES
    /// волна 4). Источники: межагентская почта (Send) и потоки браузерных
    /// тулзов (RecordBrowserToolFlow — «агент↔браузер»). Читает Workspace.razor
    /// (data-flow-in → workspace.js: комета по щупальцу). В памяти — иерархия
    /// персистится в state.json, поток — эфемерная визуализация.
    /// </summary>
    public AgentLinkTracker Links { get; } = new();

    /// <summary>
    /// Поток браузерного тулза в щупальце «агент↔браузер» (стандартизация
    /// импульсов): старт — агент → browser-{агент} (нисходящий импульс, запрос
    /// в браузер), финиш — browser-{агент} → агент (восходящий, ответ пришёл).
    /// Принадлежность к браузеру определяется полкой (ToolGroup.Browser), а не
    /// префиксом имени — MCP-тулз теоретически может носить префикс browser_.
    /// </summary>
    private void RecordBrowserToolFlow(AgentId agentId, string toolName, bool started)
    {
        if (!IsBrowserTool(toolName))
        {
            return;
        }

        var browserNodeId = BrowserNodeIds.For(agentId.Value);
        var at = DateTimeOffset.UtcNow;
        if (started)
        {
            Links.Record(agentId.Value, browserNodeId, at);
        }
        else
        {
            Links.Record(browserNodeId, agentId.Value, at);
        }
    }

    /// <summary>Тулуза на браузерной полке (ToolGroup.Browser)?</summary>
    private bool IsBrowserTool(string toolName)
    {
        foreach (var definition in _tools.Definitions)
        {
            if (definition.Name == toolName)
            {
                return definition.Group == ToolGroup.Browser;
            }
        }

        return false;
    }

    // Пауза перепроверки inbox, когда агента занял прямой ход (M-1).
    private static readonly TimeSpan BusyRetryDelay = TimeSpan.FromMilliseconds(200);

    // Шаг поллинга, пока ждём фактической остановки хода (WaitForTurnEndAsync /
    // WaitForTurnsToEndAsync): дедлайн меряется секундами, 50 мс — достаточно
    // частая проверка, чтобы уборка не опаздывала, и дешёвая.
    private static readonly TimeSpan TurnWaitPollInterval = TimeSpan.FromMilliseconds(50);

    // Grace-период ожидания конца хода при Kill: уборка best-effort, вечно
    // ждать нельзя — ход мог застрять в git-тулзе (волна 2, P3-11).
    private static readonly TimeSpan KillTurnEndGrace = TimeSpan.FromSeconds(5);

    // Снимки, а не живые виды: перечисление UI/тулз не должно падать на
    // конкурентной мутации (spawn/kill из wake-задач).
    public IReadOnlyCollection<AgentSession> Sessions => _sessions.Values.ToList();

    public IReadOnlyCollection<string> ProfileIds => _profiles.Keys.ToList();

    public void RegisterProfile(AgentProfile profile)
    {
        NormalizeServerPreference(profile);
        _profiles[profile.Id] = profile;
    }

    private static void NormalizeServerPreference(AgentProfile profile)
        => ServerPreferenceResolver.NormalizeProfile(profile);

    /// <summary>Все зарегистрированные профили (UI: каталог тулз, форма спавна).</summary>
    public IReadOnlyDictionary<string, AgentProfile> Profiles => _profiles;

    /// <summary>Полная замена профилей (горячая перезагрузка из конфига).</summary>
    public void SyncProfiles(IEnumerable<AgentProfile> profiles)
    {
        // Атомарная подмена: читатели видят либо старый, либо новый полный набор.
        var next = new ConcurrentDictionary<string, AgentProfile>(StringComparer.Ordinal);
        foreach (var profile in profiles)
        {
            NormalizeServerPreference(profile);
            next[profile.Id] = profile;
        }

        _profiles = next;
    }

    public bool UnregisterProfile(string profileId) => _profiles.TryRemove(profileId, out _);

    /// <summary>
    /// Может ли агент роли <paramref name="spawnerRole"/> спавнить агента роли
    /// <paramref name="targetRole"/> (DESIGN.md §4.6). Директор — любого;
    /// менеджер — только воркера; воркер — никого. Единая точка правды иерархии
    /// спавна (проверяется в <see cref="Spawn"/>).
    /// </summary>
    public static bool CanSpawn(AgentRole spawnerRole, AgentRole targetRole) => spawnerRole switch
    {
        AgentRole.Director => true,
        AgentRole.Manager => targetRole == AgentRole.Worker,
        AgentRole.Worker => false,
        _ => false,
    };

    internal void ValidateServerPreference(IReadOnlyList<string>? preference)
        => ServerPreferenceResolver.Validate(_slots.Endpoints, preference);

    /// <summary>
    /// Спавн с разрешением модели шлюза и первым сообщением. Канбан не при чём:
    /// назначение карточки — дело вызывающего (тулза spawn_agent); супервайзер
    /// отслеживает только жизненный цикл агентов (единый источник правды «какая
    /// карточка у агента» — V2-канбан, см. KANBAN_V2.md §3).
    /// </summary>
    public Task<AgentId> SpawnAsync(
        string profileId, string name, bool persistent, string actor,
        int slotPriority = 0, AgentId? spawnedBy = null, string? gatewayModel = null,
        IReadOnlyList<string>? serverPreference = null, string? firstMessage = null)
    {
        if (gatewayModel is not null && serverPreference is { Count: > 0 })
            throw new InvalidOperationException("gateway_model и servers взаимоисключающи — выберите одно.");
        if (gatewayModel != null)
        {
            if (spawnedBy is not { } parent || !_sessions.TryGetValue(parent, out var director)
                || director.Profile.EffectiveRole != AgentRole.Director)
                throw new InvalidOperationException("Выбирать модель шлюза при спавне может только директор.");
            var gatewayServer = GatewayAssignments.Resolve(_slots, gatewayModel);
            if (_profiles.TryGetValue(profileId, out var profile)
                && profile.ServerPreference.Count > 0 && !profile.ServerPreference.Contains(gatewayServer))
                throw new InvalidOperationException("В профиле закреплён другой сервер (список приоритетов).");
            serverPreference = [gatewayServer];
        }

        var id = Spawn(profileId, name, persistent, slotPriority: slotPriority, spawnedBy: spawnedBy, serverPreference: serverPreference);
        if (!string.IsNullOrWhiteSpace(firstMessage))
        {
            Send(id, firstMessage, from: actor);
        }

        return Task.FromResult(id);
    }

    public AgentId Spawn(
        string profileId,
        string name,
        bool persistent = false,
        int slotPriority = 0,
        AgentId? spawnedBy = null,
        IReadOnlyList<string>? serverPreference = null,
        string? systemPromptOverride = null,
        bool locked = false,
        bool humanInitiated = false)
    {
        if (!_profiles.TryGetValue(profileId, out var profile))
        {
            throw new InvalidOperationException($"Профиль '{profileId}' не зарегистрирован");
        }

        // Иерархия ролей спавна (DESIGN.md §4.6): директор спавнит кого угодно,
        // менеджер — только воркеров, воркер — никого. spawnedBy=null — человек
        // или бутстрап (API, директор при старте): без ограничений. Отказ ДО
        // мутации памяти (образ D-19): задача/сервер не трогаем.
        //
        // Гвард действует, когда сессия спавнера жива. В проде context.AgentId —
        // всегда живой агент (рантайм проставляет его в ToolContext), поэтому
        // иерархия проверяется для всех агентских спавнов. Сессия не найдена —
        // гонка «спавнера убили во время хода» либо тестовый вызов с фиктивным
        // id: не блокируем (сам спавненый агент ограничен своей ролью дальше).
        //
        // humanInitiated (TEAM_SETUP): ручная сборка команды (палитра, применение
        // воркфлоу, репарентинг) — человек полноправный архитектор графа
        // (DESIGN.md §0), иерархия ролей на него не распространяется: он может
        // собрать любое дерево, а не только director→manager→worker.
        if (!humanInitiated
            && spawnedBy is { } spawnerId
            && _sessions.TryGetValue(spawnerId, out var spawner))
        {
            if (!CanSpawn(spawner.Profile.EffectiveRole, profile.EffectiveRole))
            {
                throw new InvalidOperationException(
                    $"Роль '{spawner.Profile.Id}' ({spawner.Profile.EffectiveRole}) " +
                    $"не может спавнить профиль '{profileId}' ({profile.EffectiveRole}). " +
                    "Иерархия спавна: директор → любой, менеджер → только воркеры.");
            }
        }

        ValidateServerPreference(serverPreference);

        // AgentId — 32 бита: коллизия маловероятна, но молча перезаписать
        // сессию дороже, чем перепроверить. Зарезервированные id (записи, не
        // ставшие сессиями — Dead/пропуск профиля) тоже исключаем: их каталоги
        // на диске живы, перезапись затёрла бы историю.
        AgentId id;
        do
        {
            id = AgentId.New();
        }
        while (_sessions.ContainsKey(id) || _reservedAgentIds.ContainsKey(id));

        var session = new AgentSession
        {
            Agent = new Agent
            {
                Id = id,
                Name = name,
                ProfileId = profileId,
                Persistent = persistent,
                SlotPriority = slotPriority,
                SpawnedBy = spawnedBy,
                ServerPreference = serverPreference is { Count: > 0 } ? [.. serverPreference] : null,
                SystemPromptOverride = string.IsNullOrWhiteSpace(systemPromptOverride)
                    ? null
                    : systemPromptOverride,
                Locked = locked,
            },
            Profile = profile,
        };
        session.SpawnOrder = Interlocked.Increment(ref _spawnCounter);

        // TOOL_SHELVES: полки, активные с спавна (дефолты профиля; «у тебя он
        // активен всегда»). Неизвестные имена игнорируются (ShelfCatalog.Normalize).
        session.ActiveShelves = ShelfCatalog.Normalize(profile.DefaultShelves);

        // Системный промпт: оверрайд ноды (TEAM_SETUP) приоритетнее профиля —
        // «сетап» уникального агента без плодящего профиля в config/profiles.
        var systemPrompt = session.Agent.SystemPromptOverride ?? profile.SystemPrompt;
        if (!string.IsNullOrWhiteSpace(systemPrompt))
        {
            session.Conversation.Add(new ChatMessage
            {
                Id = session.MessageIds.Next++,
                Role = ChatRole.System,
                Content = systemPrompt,
            });
        }

        // Персист ДО мутации памяти (волна 3, W3-6): IO-сбой записи не оставляет
        // агента «в памяти, но не на диске» (после рестарта он бы исчез).
        _store?.SaveState(ToRecord(session));

        _sessions[id] = session;
        SafeEvents.Invoke(SessionsChanged, OnEventError);
        _events.Append(new DomainEvent
        {
            Type = DomainEventTypes.AgentSpawned,
            PayloadJson = JsonSerializer.Serialize(
                new { id = id.Value, name, profileId, persistent, slotPriority, spawnedBy = spawnedBy?.Value, serverPreference, locked },
                DomainJson.Options),
            Actor = Actors.System,
        });

        if (profileId == DefaultProfiles.Director)
        {
            lock (_directorLock)
            {
                if (_directorId is null)
                {
                    _directorId = id;
                }
            }
        }

        return id;
    }

    public async Task<bool> Kill(AgentId id, CancellationToken cancellationToken = default)
    {
        if (!_sessions.TryGetValue(id, out var session))
        {
            return false;
        }

        // Сначала флаг убитости, потом отмена хода (волна 2, P3-10): ход,
        // стартующий одновременно, проверяет Killed под тем же локом после
        // регистрации CTS — CancelTurn уже не может промахнуться мимо хода.
        lock (session)
        {
            session.Killed = true;
            session.Agent.State = AgentState.Dead;
        }

        // Останавливаем идущий ход: иначе LLM-вызовы продолжают жечь токены,
        // worktree удаляется из-под работающего хода, а finally хода
        // воскресил бы сессию в Idle на диске (см. RunTurnAsync).
        CancelTurn(id);

        // CancelTurn — лишь запрос отмены: ход мог быть в середине git-тулзы.
        // Ждём фактической остановки (ограниченно), чтобы не удалять worktree
        // из-под живого хода (волна 2, P3-11).
        await WaitForTurnEndAsync(session, KillTurnEndGrace);

        // SLOT_LIFETIME: освободить удерживаемый слот. К этому моменту идущий ход
        // (если был) уже завершился и свой finally отработал — здесь освобождаем
        // аренду, удерживаемую МЕЖДУ ходами (ответ человеку в прошлом ходе). Иначе
        // мёртвый агент вечно занял бы слот endpoint'а. Идемпотентно: если ход только
        // что освободил её сам — no-op.
        session.TakeHeldSlot()?.Release();

        // Персист Dead ДО удаления из памяти (волна 3, W3-6): IO-сбой не должен
        // оставлять state.json со старым состоянием — иначе убитый агент
        // «воскрешается» при следующем рестарте. Под тем же локом, что и finally
        // хода: Dead не будет перетёрт ни записью хода, ни наоборот.
        if (_store is not null)
        {
            lock (session)
            {
                _store.SaveState(ToRecord(session));
            }
        }

        _sessions.TryRemove(id, out _);

        // Директор убит — сбрасываем и переизбираем (волна 2, P1-2; лок W3-7):
        // иначе DirectorId висит на мёртвой сессии — сироты не к кому реаттачить,
        // пиннинг-пикер Workspace и бутстрап-директор Program слепнут.
        lock (_directorLock)
        {
            if (_directorId == id)
            {
                _directorId = null;
                ReelectDirector();
            }
        }

        // Реатач сирот (DIRECTOR_PROTOCOL §3): у агентов, чей спавнер только что
        // убит, SpawnedBy → доступный директор. Директора нет — SpawnedBy
        // остаётся мёртвым, RouteFinalText оставит текст в чате.
        ReattachOrphans(id);

        SafeEvents.Invoke(SessionsChanged, OnEventError);

        _events.Append(new DomainEvent
        {
            Type = DomainEventTypes.AgentKilled,
            PayloadJson = JsonSerializer.Serialize(
                new { id = id.Value, name = session.Agent.Name }, DomainJson.Options),
            Actor = Actors.System,
        });

        // BROWSER.md §4.3: вкладка агента закрывается при его смерти (глобальный
        // профиль жив — куки не теряются). Best-effort: сбой браузера не роняет
        // kill и не отменяет уже совершённые шаги (состояние Dead персистнуто).
        if (_browserHub is not null)
        {
            try
            {
                await _browserHub.ClosePageAsync(id);
            }
            catch (Exception ex)
            {
                _events.Append(new DomainEvent
                {
                    Type = DomainEventTypes.BrowserCloseFailed,
                    PayloadJson = JsonSerializer.Serialize(
                        new { id = id.Value, error = ex.Message }, DomainJson.Options),
                    Actor = Actors.System,
                });
                // NOTIFICATIONS: сбой закрытия вкладки — в панель уведомлений
                // (Warning, «Система»). Best-effort: Post не бросает.
                Notifications?.Post("Система", NotificationSeverity.Warning,
                    $"Не удалось закрыть вкладку браузера агента {session.Agent.Name}: {ex.Message}");
            }
        }

        // Пост-уборка, привязанная к личности агента (архивация скачиваний,
        // BROWSER.md §4.4) — подписчики в композиционном корне (Program.cs).
        SafeEvents.Invoke(AgentKilled, id, OnEventError);

        return true;
    }

    // ── TEAM_SETUP: ручное редактирование графа (сборка команды до работы) ──
    //
    // Мутации структуры/данных ноды, которые человек делает вручную до начала
    // генерации. Гейт «во время генерации» (EnsureNoTurnsRunning) стоит только
    // на структурных операциях (Reparent, применение воркфлоу); rename/лок/пин —
    // всегда (решение владельца 2026-12-12).

    /// <summary>
    /// Гейт «сборка команды до работы» (TEAM_SETUP): структурное редактирование
    /// графа (репарентинг, применение воркфлоу) запрещено, пока хоть один агент
    /// генерит ход — иначе сменим маршрутизацию/состав под идущей генерацией.
    /// Бросает <see cref="InvalidOperationException"/> с понятным текстом.
    /// Публичный — им пользуется <c>WorkflowService.Apply</c>.
    /// </summary>
    public void EnsureNoTurnsRunning(string operation)
    {
        foreach (var session in _sessions.Values)
        {
            if (session.Running)
            {
                throw new InvalidOperationException(
                    $"{operation}: идёт генерация (агент «{session.Agent.Name}»). " +
                    "Дождитесь окончания ходов — ручное редактирование графа " +
                    "это «сборка команды до работы».");
            }
        }
    }

    /// <summary>
    /// Переименовать агента (отображаемое имя). Всегда разрешено (не структурная
    /// операция). Персистится в state.json; UI перерисовывается через SessionsChanged.
    /// </summary>
    public bool Rename(AgentId id, string name)
    {
        if (string.IsNullOrWhiteSpace(name) || !_sessions.TryGetValue(id, out var session))
        {
            return false;
        }

        lock (session)
        {
            session.Agent.Name = name.Trim();
        }

        _store?.SaveState(ToRecord(session));
        _events.Append(new DomainEvent
        {
            Type = DomainEventTypes.AgentRenamed,
            PayloadJson = JsonSerializer.Serialize(
                new { id = id.Value, name = session.Agent.Name }, DomainJson.Options),
            Actor = Actors.Human,
        });
        SafeEvents.Invoke(SessionsChanged, OnEventError);
        return true;
    }

    /// <summary>
    /// Вкл/выкл защиту от удаления (TEAM_SETUP). Залоченного агента тулза
    /// kill_agent отклоняет; человек может убить через UI с подтверждением.
    /// Компакция локом не блокируется. Всегда разрешено.
    /// </summary>
    public bool SetLocked(AgentId id, bool locked)
    {
        if (!_sessions.TryGetValue(id, out var session))
        {
            return false;
        }

        lock (session)
        {
            session.Agent.Locked = locked;
        }

        _store?.SaveState(ToRecord(session));
        _events.Append(new DomainEvent
        {
            Type = DomainEventTypes.AgentLockToggled,
            PayloadJson = JsonSerializer.Serialize(
                new { id = id.Value, locked }, DomainJson.Options),
            Actor = Actors.Human,
        });
        SafeEvents.Invoke(SessionsChanged, OnEventError);
        return true;
    }

    /// <summary>
    /// Сменить родителя ноды (репарентинг, TEAM_SETUP): <paramref name="newParentId"/>
    /// — новый спавнер или null (нода становится корнем). Структурная операция —
    /// гейт «во время генерации» (<see cref="EnsureNoTurnsRunning"/>).
    /// </summary>
    /// <returns>false — сессии нет; бросает <see cref="InvalidOperationException"/>
    /// при нарушении иерархии (сам себе родитель / несуществующий родитель / цикл).</returns>
    public bool Reparent(AgentId id, AgentId? newParentId)
    {
        EnsureNoTurnsRunning("Репарентинг");

        if (!_sessions.TryGetValue(id, out var session))
        {
            return false;
        }

        if (newParentId is { } parentId)
        {
            if (parentId == id)
            {
                throw new InvalidOperationException("Агент не может быть родителем сам себе");
            }

            if (!_sessions.ContainsKey(parentId))
            {
                throw new InvalidOperationException("Родитель не найден");
            }

            // Защита от цикла: новый родитель не должен быть потомком перемещаемого
            // (иначе дерево превратится в граф с циклом — layout и маршрутизация разъедутся).
            if (IsDescendantOf(parentId, id))
            {
                throw new InvalidOperationException(
                    "Нельзя сделать потомка родителем — получится цикл в иерархии");
            }
        }

        lock (session)
        {
            session.Agent.SpawnedBy = newParentId;
        }

        _store?.SaveState(ToRecord(session));
        _events.Append(new DomainEvent
        {
            Type = DomainEventTypes.AgentReparented,
            PayloadJson = JsonSerializer.Serialize(
                new { id = id.Value, newParent = newParentId?.Value }, DomainJson.Options),
            Actor = Actors.Human,
        });
        SafeEvents.Invoke(SessionsChanged, OnEventError);
        return true;
    }

    /// <summary>
    /// Является ли <paramref name="candidate"/> потомком <paramref name="ancestor"/>
    /// (подъём по цепочке SpawnedBy). Защита от циклов при репарентинге. Guard
    /// от бесконечного цикла (на случай уже повреждённой иерархии).
    /// </summary>
    private bool IsDescendantOf(AgentId candidate, AgentId ancestor)
    {
        var current = candidate;
        var guard = 0;
        while (_sessions.TryGetValue(current, out var session)
               && session.Agent.SpawnedBy is { } parent
               && guard++ <= _sessions.Count)
        {
            if (parent == ancestor)
            {
                return true;
            }

            current = parent;
        }

        return false;
    }

    /// <summary>
    /// Оверрайд системного промпта ноды (TEAM_SETUP) + применение к живому агенту.
    /// Пишет <see cref="Agent.SystemPromptOverride"/> (персист в state.json) и
    /// перезаписывает system-сообщение в разговоре, чтобы агент реально поменял
    /// промпт со следующего хода. Только когда агент не в ходе (иначе цикл мутирует
    /// разговор параллельно — как у EditMessage).
    /// </summary>
    /// <param name="prompt">
    /// Новый промпт; null/пусто — сбросить оверрайд (system-сообщение возвращается
    /// к промпту профиля).
    /// </param>
    public bool SetSystemPromptOverride(AgentId id, string? prompt)
    {
        if (!_sessions.TryGetValue(id, out var session) || session.Running)
        {
            return false;
        }

        var normalized = string.IsNullOrWhiteSpace(prompt) ? null : prompt.Trim();
        var profilePrompt = session.Profile.SystemPrompt;

        lock (session.ConversationGate)
        {
            session.Agent.SystemPromptOverride = normalized;

            var systemMessage = session.Conversation
                .FirstOrDefault(m => m.Role == ChatRole.System);
            if (normalized is not null)
            {
                if (systemMessage is not null)
                {
                    systemMessage.Content = normalized;
                }
                else
                {
                    // System-сообщения ещё нет — вставляем в начало (у системного
                    // промпта штатно позиция 0; ContextCompactor это учитывает).
                    session.Conversation.Insert(0, new ChatMessage
                    {
                        Id = session.MessageIds.Next++,
                        Role = ChatRole.System,
                        Content = normalized,
                    });
                }
            }
            else if (systemMessage is not null)
            {
                // Сброс оверрайда — возвращаем промпт профиля (если он есть).
                systemMessage.Content = profilePrompt ?? "";
            }
        }

        _store?.SaveState(ToRecord(session));
        _store?.SaveHistory(id.Value, session.ConversationSnapshot());
        session.HistoryPersistedCount = session.Conversation.Count;
        RaiseHistoryChanged(id);
        _events.Append(new DomainEvent
        {
            Type = DomainEventTypes.AgentPromptOverridden,
            PayloadJson = JsonSerializer.Serialize(
                new { id = id.Value, overridden = normalized is not null }, DomainJson.Options),
            Actor = Actors.Human,
        });
        SafeEvents.Invoke(SessionsChanged, OnEventError);
        return true;
    }

    /// <summary>
    /// Ждёт фактической остановки хода (CancelTurn — лишь запрос отмены).
    /// Ограничен таймаутом: уборка best-effort и не должна висеть вечно
    /// (волна 2, P3-11).
    /// </summary>
    private static async Task WaitForTurnEndAsync(AgentSession session, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (session.Running && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(TurnWaitPollInterval);
        }
    }

    /// <summary>
    /// Ждёт завершения ВСЕХ идущих ходов проекта (ограниченно таймаутом).
    /// Для удаления проекта: ходы дописывают персистентность штатно, и
    /// каталоги удаляются уже не под работающим ходом (тот же паттерн,
    /// что и у <see cref="Kill"/> — но для всего контейнера). Ходы,
    /// стартующие после отмены wake-токена, не запускаются (ранняя
    /// проверка отмены в <see cref="RunTurnAsync"/>).
    /// </summary>
    public async Task WaitForTurnsToEndAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            var anyRunning = false;
            foreach (var session in _sessions.Values)
            {
                if (session.Running)
                {
                    anyRunning = true;
                    break;
                }
            }

            if (!anyRunning)
            {
                return;
            }

            await Task.Delay(TurnWaitPollInterval, cancellationToken);
        }
    }

    /// <summary>
    /// Переизбрание директора после убийства (волна 2, P1-2): самый старый
    /// живой агент с профилем director. Если не осталось — DirectorId остаётся
    /// null: сироты остаются без начальства (RouteFinalText оставит их текст
    /// в чате), а новый Spawn("director") займёт роль.
    /// </summary>
    private void ReelectDirector()
    {
        var candidate = _sessions.Values
            .Where(session => session.Agent.ProfileId == DefaultProfiles.Director)
            .OrderBy(session => session.SpawnOrder)
            .FirstOrDefault();
        if (candidate is not null)
        {
            // Вызывается из Kill под _directorLock — пишем поле напрямую.
            _directorId = candidate.Agent.Id;
        }
    }

    /// <summary>
    /// Реатач сирот после смерти спавнера (DIRECTOR_PROTOCOL §3): у агентов, чей
    /// SpawnedBy — только что убитый id, SpawnedBy → доступный директор (результат
    /// ReelectDirector). Для v1-плоской иерархии подъём по цепочке вырождается в
    /// «первый доступный». Директора нет — SpawnedBy остаётся мёртвым,
    /// RouteFinalText оставит текст в чате. Событие agent.reattached — в журнал.
    /// </summary>
    private void ReattachOrphans(AgentId deadSpawnerId)
    {
        AgentId? newDirectorId;
        lock (_directorLock)
        {
            newDirectorId = _directorId;
        }

        if (newDirectorId is null)
        {
            return; // Директора нет — сироты остаются как есть (отчёт уйдёт в чат).
        }

        foreach (var orphan in _sessions.Values)
        {
            if (orphan.Agent.SpawnedBy != deadSpawnerId)
            {
                continue;
            }

            var old = orphan.Agent.SpawnedBy;
            orphan.Agent.SpawnedBy = newDirectorId;

            if (_store is not null)
            {
                lock (orphan)
                {
                    _store.SaveState(ToRecord(orphan));
                }
            }

            _events.Append(new DomainEvent
            {
                Type = DomainEventTypes.AgentReattached,
                PayloadJson = JsonSerializer.Serialize(
                    new { agent = orphan.Agent.Id.Value, old = old?.Value, @new = newDirectorId.Value.Value },
                    DomainJson.Options),
                Actor = Actors.System,
            });
        }
    }

    // — Inbox: логика в AgentInbox (аудит, разрез бог-класса) —

    /// <summary>
    /// Положить сообщение в inbox агента (DESIGN.md §7) — см. <see cref="AgentInbox"/>.
    /// </summary>
    public void Send(
        AgentId id,
        string text,
        string from = Actors.Human,
        bool wake = true,
        IReadOnlyList<ChatAttachment>? attachments = null) =>
        _inbox.Send(id, text, from, wake, attachments);

    /// <summary>Поставить агента в очередь пробуждения (wake-цикл крутит ходы).</summary>
    public void Wake(AgentId id) => _wakeQueue.Writer.TryWrite(id);

    /// <summary>
    /// Wake-цикл: потребляет очередь пробуждений, крутит агентов до простоя.
    /// Каждое пробуждение — независимая задача; сериализация на агента — через
    /// _turnGates. Параллелизм между агентами не ограничен (ограничит SlotManager).
    /// </summary>
    public async Task RunWakeLoopAsync(CancellationToken cancellationToken = default)
    {
        await foreach (var id in _wakeQueue.Reader.ReadAllAsync(cancellationToken))
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await RunUntilIdleAsync(id, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    // shutdown — штатно
                }
                catch (Exception ex)
                {
                    // Ошибка пробуждения не убивает цикл. Состояние персистентно;
                    // следующее событие (Send/assign/wake) снова разбудит агента.
                    // Но молча глотать нельзя (аудит): баг в ходе был бы невидим —
                    // след в журнале событий + консоль.
                    ReportWakeFailure(id, ex);
                }
            }, CancellationToken.None);
        }
    }

    private void ReportWakeFailure(AgentId id, Exception ex)
    {
        Console.Error.WriteLine($"[wake] агент {id.Value}: {ex}");
        try
        {
            _events.Append(new DomainEvent
            {
                Type = DomainEventTypes.AgentWakeFailed,
                PayloadJson = JsonSerializer.Serialize(
                    new { agent = id.Value, error = ex.Message },
                    DomainJson.Options),
                Actor = Actors.System,
            });
        }
        catch (Exception appendEx)
        {
            // Журнал сам не пишет — хотя бы консоль уже сказала (выше).
            Console.Error.WriteLine($"[wake] не удалось записать событие: {appendEx.Message}");
        }
    }

    public AgentSession GetSession(AgentId id) =>
        _sessions.TryGetValue(id, out var session)
            ? session
            : throw new InvalidOperationException($"Агент {id} не найден");

    /// <summary>
    /// Сессия по id без исключения (волна 2, P3-23): UI проверяет живость
    /// агента перед действием, между рендером и кликом его могли убить.
    /// </summary>
    public AgentSession? FindSession(AgentId id) =>
        _sessions.TryGetValue(id, out var session) ? session : null;

    /// <summary>Агент жив — точное совпадение id (волна 2, P2-8).</summary>
    public bool IsAgentAlive(AgentId id) => _sessions.ContainsKey(id);

    /// <summary>
    /// Провести один ход: inbox → conversation, цикл агента, маршрутизация терминалов,
    /// компакция при необходимости, персистентность. Гвард «один ход на агента»:
    /// второй вызов во время Running → Busy (паттерн QP, §16.1).
    /// </summary>
    public async Task<TurnOutcome> RunTurnAsync(
        AgentId id,
        CancellationToken cancellationToken = default)
    {
        var session = GetSession(id);

        // Токен уже отменён на входе (пауза проекта/shutdown: wake-токен
        // погашен, ходы отменены) — ход НЕ стартуем: иначе его finally
        // персистил бы состояние, а для удаляемого проекта это восставило
        // бы каталог (Delete закрывает персистентность только после
        // затихания). Отмена ДО TryBeginTurn — сессия остаётся нетронутой.
        if (cancellationToken.IsCancellationRequested)
        {
            return new TurnOutcome { Canceled = true };
        }

        if (!session.TryBeginTurn())
        {
            return new TurnOutcome { Busy = true };
        }

        try
        {
            return await RunClaimedTurnAsync(session, cancellationToken);
        }
        finally
        {
            // Running защищает и финальную запись истории, состояния и уведомлений.
            // После EndTurn разрешены новый ход и удаление проекта, даже при ошибке I/O.
            _turnCts.TryRemove(id, out _);
            session.EndTurn();
            SafeEvents.Invoke(SessionsChanged, OnEventError);
        }
    }

    private async Task<TurnOutcome> RunClaimedTurnAsync(
        AgentSession session, CancellationToken cancellationToken)
    {
        var id = session.Agent.Id;
        var stopwatch = Stopwatch.StartNew();
        var outcome = new TurnOutcome();

        // SLOT_LIFETIME: аренда слота на весь ход. Берётся/переиспользуется внутри
        // try, освобождается или удерживается в finally по интенту финального ответа
        // (отчёт наверх / директор → release; ответ человеку воркером → hold).
        SlotManager.TurnSlotLease? turnLease = null;

        // Горячая смена сервера (CHAT_SLOTS волна 4): клиент хода перечитывает
        // пиннинг перед КАЖДЫМ шагом генерации — переключение в UI действует
        // без остановки/продолжения хода. Аренда может смениться посредине
        // хода: finally освобождает/удерживает migrator.CurrentLease.
        MigratingTurnClient? migrator = null;
        var holdLease = false;
        string? turnWarning = null;

        // Отмена хода (P1): внешний токен + внутренний CTS для CancelTurn.
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _turnCts[id] = linkedCts;

        // Kill между TryBeginTurn и регистрацией CTS был невидим для CancelTurn
        // (волна 2, P3-10): проверяем Killed под тем же локом, что и Kill. Либо
        // CancelTurn catches зарегистрированный CTS, либо мы здесь видим Killed.
        TurnRecorder trace;
        lock (session)
        {
            if (session.Killed || _paused || linkedCts.IsCancellationRequested)
            {
                return new TurnOutcome { Canceled = true };
            }

            session.Agent.State = AgentState.Running;
            trace = new TurnRecorder(id.Value);
        }

        // Настройки выбора и повторов действуют со следующего хода (DESIGN §16.1).
        // Сам список серверов перечитываем при каждой попытке аренды.
        var retryPolicy = _hostOptions?.SnapshotRetryPolicy() ?? RetryPolicySnapshot.Default;
        var strategy = CompactionStrategies.Normalize(_hostOptions?.CompactionStrategy)
            == CompactionStrategies.FirstWithoutCompaction
                ? SlotManager.CompactionStrategy.FirstWithoutCompaction
                : SlotManager.CompactionStrategy.CompressOnFirstMatch;

        session.Turns.Publish(_store as ITurnTraceStore, trace.Start);
        try
        {
            // Профиль подтягивается в начале хода (DESIGN §16.1: правка в UI
            // действует со СЛЕДУЮЩЕГО хода, волна 2, P3-22).
            if (_profiles.TryGetValue(session.Agent.ProfileId, out var currentProfile)
                && !ReferenceEquals(currentProfile, session.Profile))
            {
                session.Profile = currentProfile;
            }

            // Inbox → conversation как user-сообщения (паттерн QP «отправить при
            // следующей возможности», §16.1). Слив — в AgentInbox.DrainInbox
            // (под InboxGate → ConversationGate; иначе потеря/дубли сообщения).
            // Состав батча (DIRECTOR_PROTOCOL, волна 2): был ли не-human источник
            // — от этого зависит, юзер-ход или автономный (тогл «кому уходит
            // ответ» влияет только на юзер-ходы).
            var hasNonHumanSource = _inbox.DrainInbox(session, PersistHistory);

            // SLOT_LIFETIME: аренда слота на весь ход (не на стрим). Переиспользуем
            // удерживаемую с прошлого хода (ответ человеку — слот тёплый), иначе берём
            // новую. Ход владеет арендой до finally; HeldSlotLease очищен под неё.
            // Части промпта хода (tools/каталог/системный промпт) — производные
            // от состояния сессии (полки, профиль). Собираются через BuildTurnPrompt,
            // чтобы пересобрать их при изменении авторитетного состояния в середине
            // хода: смена сервера (staged-снятие полок, issue #133) или компакция
            // (issue #134). Раньше tools/каталог захватывались один раз на старте
            // хода, и повторный запрос нёс схемы снятой полки.
            (IReadOnlyList<ToolDefinition> Tools, string? GatewayCatalog, string? SystemPrompt) BuildTurnPrompt()
            {
                var t = BuildToolDefinitions(session, out var gc);
                if (session.Profile.EffectiveRole == AgentRole.Director && _slots.ModelProfiles.DirectorNote(_slots) is { } note)
                    gc = gc is null ? note : gc + "\n" + note;
                return (t, gc, AssembleSystemPrompt(session));
            }

            // TOOL_SHELVES: mid-turn refresh (AgentLoop.RefreshPrompt) — активация
            // полки действует НЕМЕДЛЕННО (§3.6 «активация немедленная»): цикл зовёт
            // это на границе итераций, передавая снапшот полок, который сейчас
            // использует; если полки изменились (activate_shelf/deactivate_shelf/
            // тумблер в UI), следующие итерации получают новые тулзы/индекс/гейт —
            // модель продолжает работу в том же ходе, не дожидаясь следующего.
            // Детект изменения — по снапшоту цикла (а не по захваченному полю):
            // retry хода переиспользует request со старым снапшотом.
            AgentLoopPromptRefresh? RefreshPromptParts(IReadOnlyCollection<string> current)
            {
                if (session.ActiveShelves.SequenceEqual(current, StringComparer.OrdinalIgnoreCase))
                {
                    return null;
                }

                var (refreshedTools, refreshedCatalog, refreshedPrompt) = BuildTurnPrompt();
                return new AgentLoopPromptRefresh(
                    refreshedTools, refreshedCatalog, refreshedPrompt, [.. session.ActiveShelves]);
            }

            var (tools, gatewayCatalog, systemPrompt) = BuildTurnPrompt();
            // Снимок полок на момент сборки промпта: если за время аренды слота они
            // изменились (смена сервера сняла staged-полки), части пересобираются ниже.
            var shelvesAtPrompt = session.ActiveShelves.ToArray();
            // #121: снимок корня проекта на момент сборки промпта — если за время
            // аренды слота корень сменился (директор/юзер вызвал set_project_workdir),
            // промпт пересобирается ниже (тот же паттерн, что у полок).
            var workDirAtPrompt = _projectWorkDir?.Invoke();
            var limits = session.Profile.Limits;
            var advertised = McpToolSearch.ForTurn(session.Profile, _tools, tools)?.Tools ?? tools;
            var imageEstimate = _multimodal?.ImageTokenEstimate ?? MultimodalOptions.DefaultImageTokenEstimate;
            var conversation = session.ConversationSnapshot();
            // Промпт на ход (SHELF_PROMPT) собран в BuildTurnPrompt выше — до расчёта
            // бюджета: оценка влезет ли ход, должна учитывать собранный промпт
            // (индекс полок), а не запечённое system-сообщение истории.
            var promptConversation = WithAssembledSystemPrompt(conversation, systemPrompt);
            // Предрасчёт компакции (шаг 3): влезет ли после сжатия? 0 — сжимать нечего.
            var compactedPrompt = _compaction is null
                ? 0
                : ContextCompactor.EstimateCompactedPrompt(conversation, _compaction, imageEstimate);
            var requirements = TurnRequirements.From(promptConversation, advertised, limits.MaxTokens,
                // preserve_thinking НЕ учитывается в capability-чек: preserve —
                // про историю, а не про то, будет ли ход размышлять (иначе
                // дефолт true отсекать бы серверы без объявления Reasoning).
                limits.ReasoningEffort, limits.EnableThinking == true,
                _compaction?.ReserveTokens ?? 0, gatewayCatalog, imageEstimate)
                with { SessionEffort = session.ReasoningEffortOverride, CompactedPrompt = compactedPrompt };
            // «Список исчерпан» (SERVER_PREFERENCE) — ретраится политикой: агент ЖДЁТ
            // восстановления сервера, а не падает на авто-выбор. Занятые серверы
            // списка пропускаются (идём к следующему свободному); ждать на занятом —
            // оставь в списке один endpoint. requirements уходят в аренду — без них
            // device-routing (#73) для хода мёртв.
            turnLease = await _leases.AcquireWithRetryAsync(
                session, requirements, strategy, retryPolicy, linkedCts.Token);

            // TOOL_SHELVES (issue #133) + #121: смена сервера при аренде снимает
            // staged-полки, а директор/юзер мог сменить корень проекта. Части промпта
            // собраны ДО аренды — если полки или корень изменились, пересобираем
            // tools/каталог/промпт из актуального состояния, иначе первый запрос нёс бы
            // устаревшие схемы полок или устаревший «Корень проекта».
            var workDirNow = _projectWorkDir?.Invoke();
            if (!session.ActiveShelves.SequenceEqual(shelvesAtPrompt)
                || !string.Equals(workDirNow, workDirAtPrompt, StringComparison.Ordinal))
            {
                (tools, gatewayCatalog, systemPrompt) = BuildTurnPrompt();
            }

            // Горячая смена сервера (CHAT_SLOTS волна 4): перед каждым шагом
            // генерации клиент хода перечитывает пиннинг чата — переключение
            // в UI (SetServerPreference) действует со следующего шага, без ручной
            // остановки/продолжения хода.
            migrator = new MigratingTurnClient(
                _slots,
                turnLease,
                () => EffectiveServerPreference(session),
                session.Agent.SlotPriority,
                session.Agent.Id.Value,
                () => IsSoftPreference(session))
            {
                SessionReasoningEffort = session.ReasoningEffortOverride,
                BeginGeneration = trace.BeginGeneration
            };

            // Пересборка запроса при компакции продолжает тот же ход.
            var checks = session.Profile.EffectiveRole == AgentRole.Worker ? new WorkerTurnChecks() : null;
            var request = BuildLoopRequest(
                session,
                migrator,
                string.IsNullOrWhiteSpace(turnLease.Endpoint.Model) ? null : turnLease.Endpoint.Model,
                turnLease.ServerId,
                turnLease.Endpoint.Vision, tools, gatewayCatalog, systemPrompt,
                checks, RefreshPromptParts);

            // После миграции — обновить атрибуцию хода (модель/слот подписей
            // сообщений) и записать фолбэк/LastServerId (та же анти-спам-логика,
            // что и на старте хода).
            migrator.OnMigrated = endpoint => OnTurnMigrated(session, request, endpoint);
            request.OnEmptyRetry = trace.EmptyRetried;
            request.OnToolMeasured = trace.ToolFinished;

            // После принудительной компакции разговор и слои памяти меняются —
            // запрос пересобираем: собранный промпт производный (SHELF_PROMPT),
            // старый request нес бы до-компакционный промпт без слоёв. Компакция
            // снимает и staged-полки (ShelfManager.OnCompacted), поэтому tools и
            // каталог пересобираются ВМЕСТЕ с промптом (issue #134) — иначе повтор
            // нёс бы схемы снятой полки при уже обновлённом индексе.
            void RebuildRequestAfterCompaction()
            {
                (tools, gatewayCatalog, systemPrompt) = BuildTurnPrompt();
                request = BuildLoopRequest(
                    session,
                    migrator,
                    string.IsNullOrWhiteSpace(turnLease.Endpoint.Model) ? null : turnLease.Endpoint.Model,
                    turnLease.ServerId,
                    turnLease.Endpoint.Vision, tools, gatewayCatalog, systemPrompt,
                    checks, RefreshPromptParts);
                request.OnEmptyRetry = trace.EmptyRetried;
                request.OnToolMeasured = trace.ToolFinished;
            }

            // Overflow-retry строго один (DESIGN §16.1, волна 2, P2-5): 400 с
            // сигнатурой переполнения контекста → принудительная компакция →
            // повтор цикла. Флаг исключает зацикливание.
            var overflowRetried = false;

            // Политика ретраев хода (issue #48, config/settings.json): ошибки
            // сервера (5xx) и ожидание слота (SlotWaitTimeoutException) — пауза
            // (флаг WaitingForSlot), бэкофф-ожидание, повтор цикла. Режим:
            // failfast (повторов нет), bounded (бюджет RetryMaxAttempts),
            // persistent (пока не освободится слот или не выйдет
            // PersistentRetryMaxMinutes — кап от бесконечных циклов). По
            // исчерпании бюджета — ошибка (исключение уйдёт во внешний catch).
            migrator.RetryPolicy = retryPolicy;
            while (true)
            {
                try
                {
                    await foreach (var agentEvent in _loop.RunAsync(request, linkedCts.Token))
                    {
                        switch (agentEvent)
                        {
                            case AssistantMessageEvent:
                                outcome.Iterations++;
                                break;
                            case ToolCallStartedEvent toolCall:
                                outcome.ToolCalls++;
                                outcome.LastToolCall = toolCall.Name;
                                // Щупальце «агент↔браузер»: запрос в браузер —
                                // нисходящий импульс (агент → browser-{агент}).
                                RecordBrowserToolFlow(id, toolCall.Name, started: true);
                                // Щупальце «агент↔TODO» (T-5): todo_write —
                                // нисходящий импульс на ноду плана (агент →
                                // todo-{агент}); workspace.js даёт вспышку.
                                if (toolCall.Name == ToolNames.TodoWrite)
                                {
                                    Links.Record(id.Value, $"todo-{id.Value}", DateTimeOffset.UtcNow);
                                }
                                break;
                            case ToolCallFinishedEvent finished:
                                // Ответ из браузера — восходящий импульс
                                // (browser-{агент} → агент). Эмитится на каждом
                                // вызове (в т.ч. denied) — FlushBatch гарантирован.
                                RecordBrowserToolFlow(id, finished.Name, started: false);
                                break;
                            case TokenUsageEvent usage:
                                outcome.PromptTokens += usage.Usage.PromptTokens;
                                outcome.CompletionTokens += usage.Usage.CompletionTokens;
                                session.AddTokens(usage.Usage.PromptTokens, usage.Usage.CompletionTokens);
                                break;
                            case AgentDoneEvent done:
                                outcome.FinalText = done.FinalText;
                                break;
                            case TerminalToolCalledEvent terminal:
                                outcome.TerminalTool = terminal.Name;
                                outcome.TerminalArguments = terminal.ArgumentsJson;
                                // При yield ничего не отправляем. Уже пришедшее сообщение
                                // заберёт RunUntilIdleAsync после освобождения аренды.
                                if (terminal.Name != TerminalTools.YieldUntilMessage)
                                    _router.RouteTerminal(session, terminal);
                                break;
                            case AgentErrorEvent error:
                                outcome.Error ??= error.Message;
                                break;
                        }

                        SafeEvents.Invoke(OnAgentEvent, id, agentEvent, OnEventError);
                    }

                    break;
                }
                catch (GatewayContextException) when (!overflowRetried && outcome.Iterations == 0)
                {
                    // Диспетчер отклонил запрос локально. Ещё ни одного POST с историей не было.
                    overflowRetried = true;
                    var compacted = await _compactionCoordinator.ForceCompactAsync(session, linkedCts.Token, migrator);
                    if (compacted == CompactionOutcome.Unknown)
                        throw new InvalidOperationException(AgentCompactionCoordinator.UnknownSummary);
                    if (compacted != CompactionOutcome.Compacted) throw;
                    RebuildRequestAfterCompaction();
                }
                catch (LlmHttpStatusException ex) when (!migrator.CurrentLease.Endpoint.ExactRouting
                    && ex.IsContextOverflow && !overflowRetried)
                {
                    overflowRetried = true;
                    // Компакция идёт на слоте хода (клиент хода держит слот —
                    // отдельный клиент встал бы в очередь за ним до таймаута).
                    await _compactionCoordinator.ForceCompactAsync(
                        session, linkedCts.Token, migrator);
                    RebuildRequestAfterCompaction();
                    trace.OverflowRetried();
                }
                catch (Exception ex) when (TurnRetryPolicy.IsRetryable(ex, migrator.CurrentLease.Endpoint)
                    && migrator.Retries.CanRetry
                    && !linkedCts.IsCancellationRequested)
                {
                    // Серверная ошибка (5xx) или насыщенный endpoint (слот-таймаут) —
                    // пауза и ожидание восстановления, повтор цикла (DIRECTOR_PROTOCOL,
                    // волна 4; политика — issue #48).
                    var serverRetries = migrator.Retries.NextAttempt();
                    session.SetWaitingForSlot(true);
                    SafeEvents.Invoke(SessionsChanged, OnEventError);
                    var pauseStarted = Stopwatch.GetTimestamp();
                    try
                    {
                        var delay = TurnRetryBackoff(serverRetries, retryPolicy);
                        if (ex is LlmHttpStatusException { GatewayBusyRetryAfter: { } suggested } && suggested > delay)
                        {
                            // Подсказка шлюза не расширяет бюджет и предел паузы из настроек.
                            var limit = Math.Max(retryPolicy.BackoffBaseMs, retryPolicy.BackoffMaxMs);
                            delay = TimeSpan.FromMilliseconds(Math.Min(suggested.TotalMilliseconds, limit));
                        }
                        await Task.Delay(delay, linkedCts.Token);
                    }
                    finally
                    {
                        trace.RetryPaused(Stopwatch.GetElapsedTime(pauseStarted));
                        session.SetWaitingForSlot(false);
                        SafeEvents.Invoke(SessionsChanged, OnEventError);
                    }
                    trace.ServerRetried();

                    // Отмена во время ожидания: Task.Delay кинет
                    // OperationCanceledException — она уйдёт во внешний catch
                    // (outcome.Canceled); флаг снят в finally. По штатном
                    // завершении цикл продолжается (повтор).
                }
            }

            // Компакция после хода (ошибки компакции ход не ломают, §16.5).
            // linkedCts — чтобы CancelTurn/Kill прерывали и её. Клиент хода
            // (migrator) — компакция идёт на слоте хода: аренда SLOT_LIFETIME
            // ещё не освобождена (finally ниже), и на сервере с MaxParallel=1
            // отдельный клиент компакции встал бы в очередь за этим же слотом
            // (дедлок до SlotWaitTimeout).
            if (outcome.TerminalTool != TerminalTools.YieldUntilMessage
                && await _compactionCoordinator.MaybeCompactWithOutcomeAsync(session, linkedCts.Token, migrator)
                == CompactionOutcome.Unknown)
                turnWarning = AgentCompactionCoordinator.UnknownSummary;

            // Чистовой текст = отчёт начальству (DIRECTOR_PROTOCOL, волна 1):
            // маршрутизируем финальный текст спавнеру. Пустой текст не rout-ится
            // (реролл — волна 4); LastReport + событие пишутся в любом случае.
            // Волна 2: юзер-ход (весь батч human или пустой) + тогл «Юзер» —
            // текст остаётся в чате; автономный ход (есть не-human источник)
            // тогл игнорирует — всегда спавнеру.
            if (outcome.Error is null
                && !outcome.Canceled
                && !string.IsNullOrWhiteSpace(outcome.FinalText))
            {
                var route = _finalTextRouter.Route(
                    session,
                    outcome.FinalText!,
                    isUserTurn: !hasNonHumanSource,
                    // #136: результат текущего хода — для строки отправителя в блоке
                    // статуса (LastError обновится только в finally, после маршрутизации).
                    senderDiagnostic: outcome.Error ?? turnWarning,
                    workerChecks: checks);

                // SLOT_LIFETIME: слот держим ТОЛЬКО когда ответ ушёл человеку, а
                // отчитываться ещё есть кому (воркер/менеджер с живым спавнером) —
                // человек может продолжить, следующий ход переиспользует тёплый
                // слот. Всё остальное (отчёт наверх / директор / сирота / ошибка /
                // отмена) — слот освобождается в finally.
                holdLease = route == FinalTextRoute.AnsweredHuman;
            }
        }
        catch (UnknownGenerationException ex) when (ex.InnerException is OperationCanceledException
            && linkedCts.IsCancellationRequested)
        {
            // В журнале ход отменён, но для пользователя сохраняем предупреждение
            // о возможном выполнении уже отправленного задания.
            outcome.Canceled = true;
            turnWarning = ex.Message;
        }
        catch (OperationCanceledException) when (!linkedCts.IsCancellationRequested)
        {
            // Таймаут HttpClient (TaskCanceledException) — не отмена пользователя
            // (волна 2, P3-13): фиксируем как ошибку, UI покажет бейдж, а не
            // «кто-то нажал отмену».
            outcome.Error = "Таймаут запроса к LLM-серверу";
        }
        catch (OperationCanceledException)
        {
            outcome.Canceled = true;
        }
        catch (Exception ex)
        {
            outcome.Error = ex.Message;
        }
        finally
        {
            // SLOT_LIFETIME: освободить или удержать аренду хода. holdLease истинно
            // только когда ответ ушёл ЧЕЛОВЕКУ и ещё есть кому докладывать
            // (воркер/менеджер с живым спавнером) — слот остаётся тёплым для
            // следующего хода. Всё остальное (отчёт наверх / директор / сирота /
            // ошибка / отмена) — слот освобождается. Освобождение здесь, а не в
            // теле try, гарантирует отсутствие протечки аренды при любом исходе.
            // Горячая смена сервера: аренда могла смениться посредине хода —
            // освобождаем/удерживаем ТЕКУЩУЮ (migrator.CurrentLease), а не исходную.
            var lease = migrator?.CurrentLease ?? turnLease;
            if (lease is not null)
            {
                // Пауза/остановка либо заберёт удержанную аренду, либо не даст
                // её сохранить. Проверка и передача должны быть под одним локом.
                lock (session)
                {
                    holdLease &= !session.Killed && !_paused && !linkedCts.IsCancellationRequested;
                    if (holdLease) session.HeldSlotLease = lease;
                }
                if (!holdLease) lease.Release();
            }

            // W3-1: чистим live-буфер UI ДО EndTurn — пока ход ещё помечен
            // идущим, новый не стартует и не успеет дописать стрим, который мы
            // сейчас очистим. Ход, упавший с исключением/отменой, не эмитит
            // AgentDone/Error, и без этого буфер прилип бы к следующему ходу.
            // D-8 (волна 4): порядок «TurnEnded первым» сохранён осознанно (его
            // требует W3-1), а риск «исключение подписчика сорвёт EndTurn и
            // персистентность» закрыт изоляцией SafeEvents.
            SafeEvents.Invoke(TurnEnded, id, OnEventError);

            // Убитый во время хода — не возвращаем сессию в Idle (Kill уже
            // записал Dead); решение о записи состояния принимается под локом
            // в момент SaveState ниже.
            bool killed;
            lock (session)
            {
                killed = session.Killed;
                if (!killed)
                {
                    session.Agent.State = AgentState.Idle;
                }

                // Видимость отказов (P0): ошибка хода оседает на сессии — UI
                // показывает бейдж. Пара Error+At пишется под тем же локом, что
                // и переход состояния, чтобы читатель под локом видел согласованную
                // четвёрку (аудит: иначе рассинхрон Error/At между потоками).
                if ((outcome.Error ?? turnWarning) is { } diagnostic)
                {
                    session.LastError = diagnostic;
                    session.LastErrorAt = DateTimeOffset.UtcNow;
                }
                else
                {
                    session.LastError = null;
                    session.LastErrorAt = null;
                }
            }

            PersistTurn(session, outcome, trace, stopwatch);

            // Уведомление спавнера об отказе (FAILURE_NOTIFICATION): ошибка не
            // должна умирать внутри сессии — финальный текст маршрутизируется
            // только при Error==null, а спавнер просыпается лишь на inbox-
            // сообщения. Без этого мёртвый воркер вешает канбан: никто не
            // знает, что задача встала. Пропускаем: отмену/убийство (осознанное
            // действие человека).
            if (outcome.Error is not null
                && !outcome.Canceled
                && !killed)
            {
                NotifySpawnerOfFailure(session, outcome);
            }

            outcome.Duration = stopwatch.Elapsed;
        }

        return outcome;
    }

    private void PersistTurn(AgentSession session, TurnOutcome outcome, TurnRecorder trace, Stopwatch stopwatch)
    {
        // TurnEnded закрывает лишь поток UI. Ошибку сохранения передаём вызывающему как прежде.
        var status = TurnStatus.HistoryFailed;
        try
        {
            if (_store is not null)
            {
                PersistHistory(session);
                status = TurnStatus.StateFailed;
                lock (session)
                {
                    // Пока писалась история, Kill мог успеть записать Dead.
                    if (!session.Killed) _store.SaveState(ToRecord(session));
                }
            }
            status = outcome.Canceled ? TurnStatus.Canceled
                : outcome.Error is null ? TurnStatus.Succeeded : TurnStatus.Failed;
        }
        finally
        {
            session.Turns.Publish(_store as ITurnTraceStore, trace.Finish(status, stopwatch.Elapsed, outcome.Canceled));
        }
    }

    /// <summary>
    /// Персистентность разговора на конце хода (аудит: append-only история).
    /// Fast path — дописать только хвост Conversation[persisted..] (O(новых),
    /// а не O(всех)); slow path — полное переписывание, если разговор стал
    /// короче (truncate/reroll вне хода уменьшили Conversation). Счётчик
    /// HistoryPersistedCount держит, сколько сообщений уже на диске.
    /// </summary>
    private void PersistHistory(AgentSession session)
    {
        // Аудит 2026-12-23 #143: снимок + хвост + запись + счётчик под
        // ConversationGate. Иначе гонка завершения хода и FlushAllHistory
        // (shutdown): оба потока видят прежний HistoryPersistedCount и дописывают
        // один фрагмент дважды (дубль в истории). Именно ConversationGate, а не
        // lock(session): DrainInbox зовёт PersistHistory ПОД ConversationGate, и
        // lock(session) дал бы дедлок ConversationGate ↔ session (DrainInbox:
        // ConversationGate → session; конец хода: session → ConversationGate).
        // ConversationGate реентерабелен — повторный захват тем же потоком безопасен.
        lock (session.ConversationGate)
        {
            PersistHistoryLocked(session);
        }
    }

    private void PersistHistoryLocked(AgentSession session)
    {
        var snapshot = session.ConversationSnapshot();
        var persisted = session.HistoryPersistedCount;
        if (snapshot.Count == persisted)
        {
            return; // ничего нового — ход не добавил сообщений
        }

        if (snapshot.Count > persisted)
        {
            _store!.AppendHistory(session.Agent.Id.Value, snapshot.Skip(persisted).ToList());
        }
        else
        {
            // Разговор стал короче (сurgery вне хода) — хвост не дописать,
            // только полным переписыванием выровнять файл с памятью.
            _store!.SaveHistory(session.Agent.Id.Value, snapshot);
        }

        session.HistoryPersistedCount = snapshot.Count;
    }



    /// <summary>
    /// Уведомление спавнера об отказе хода (FAILURE_NOTIFICATION): детерминированная
    /// замена «отчёта об ошибке» — когда ход упал, финального текста нет, а спавнер
    /// просыпается лишь на inbox-сообщения, иначе мёртвый воркер вешает канбан молча.
    /// Складывает структурированную сводку (кто, какая задача, что за ошибка, где
    /// умер, сколько прогресса, последний отчёт) и кладёт её в inbox спавнера
    /// (EnqueueToAgent будит получателя). Спавнера нет / это сам агент / спавнер
    /// мёртв — уведомление некуда, бейдж виден человеку (реатач делает Kill).
    /// </summary>
    private void NotifySpawnerOfFailure(AgentSession session, TurnOutcome outcome)
    {
        var spawnerId = session.Agent.SpawnedBy;
        if (spawnerId is null || spawnerId == session.Agent.Id)
        {
            return; // Спавнера нет (директор на бутстрапе) — бейдж виден человеку.
        }

        if (FindSession(spawnerId.Value) is null)
        {
            return; // Спавнер мёртв — реатач делает Kill.
        }

        var agent = session.Agent;
        var lines = new List<string>
        {
            $"[Уведомление от рантайма] Агент «{agent.Name}» ({agent.Id.Value}) завершился с ошибкой.",
        };

        lines.Add($"Ошибка: {outcome.Error}");
        if (outcome.LastToolCall is { } lastTool)
        {
            lines.Add($"Последнее действие: {lastTool}");
        }

        lines.Add($"Прогресс: {outcome.Iterations} итераций, {outcome.ToolCalls} тулзов");
        if (session.LastReport is { } report)
        {
            lines.Add($"Последний отчёт: {FinalTextRouter.TruncateText(report, 200)}");
        }

        lines.Add("Агент в idle: разбуди send_to_agent или убей и спавни нового.");

        var turnFailed = new DomainEvent
        {
            Type = DomainEventTypes.AgentTurnFailed,
            PayloadJson = JsonSerializer.Serialize(
                new
                {
                    agent = agent.Id.Value,
                    error = outcome.Error,
                    lastTool = outcome.LastToolCall,
                },
                DomainJson.Options),
            Actor = Actors.System,
        };
        _events.Append(turnFailed);
        // USER_ATTENTION: упавший ход — сигнал «посмотри на меня» (директор
        // решает: разбудить / переделывать / убить). Время — из события журнала
        // (issue #51), чтобы живой путь и restore совпадали.
        Attention?.Record(agent.Id.Value, AttentionSignalKind.Failure, outcome.Error ?? "", turnFailed.Timestamp);

        _inbox.EnqueueToAgent(
            spawnerId.Value,
            new InboxMessage(string.Join("\n", lines), Actors.Runtime, DateTimeOffset.UtcNow));
    }


    /// <summary>
    /// «Продолжить» (▶, паттерн QP MessageCommandsViewModel.ContinueAsync):
    /// провести один ход по ТЕКУЩЕМУ разговору без новых user-сообщений.
    /// Если последнее сообщение — assistant, модель продолжает его текст
    /// (prefill-семантика OpenAI-совместимых серверов: разговор, обрывающийся
    /// на assistant, продолжением и является); если user/tool — обычный ответ.
    /// Занятой агент → Busy (тот же гвард «один ход на агента», §16.1).
    /// </summary>
    public Task<TurnOutcome> ContinueTurnAsync(AgentId id, CancellationToken cancellationToken = default) =>
        RunTurnAsync(id, cancellationToken);

    /// <summary>
    /// T-17: агент запросил rebuild посреди хода (tool-вызов — последний элемент
    /// разговора, ход прерван выключением хоста). После подъёма новой версии
    /// хост (Program.cs) вызывает это при старте и проводит continue-turn:
    /// модель получает разговор as-is (tool-результат rebuild уже записан) и
    /// продолжает работу — рестарт не точка паузы. Busy/мёртвый → тихий пропуск.
    /// Проект на паузе (#145) → продолжение откладывается до Resume: маркер уже
    /// потреблён хостом, а приостановленный проект не должен занимать слоты.
    /// </summary>
    public async Task ContinueAfterRebuildAsync(AgentId id, CancellationToken cancellationToken = default)
    {
        // Проверка _paused и запись отложенного — под одним _deferredGate:
        // иначе Resume успел бы между проверкой и записью (проект уже
        // возобновлён, а маркер записан после разбора Resume) — продолжение
        // потерялось бы. Атомарность закрывает гонку «отложенный ход × Resume».
        lock (_deferredGate)
        {
            if (_paused)
            {
                // Приостановленный проект не проводит ход (PROJECTS.md: агенты
                // спят, слоты не потребляются). Маркер continue.request хост уже
                // съел (TakeContinueRequest), поэтому не теряем продолжение:
                // запоминаем агента и проведём ход в Resume при активации.
                _deferredContinueAfterRebuild = id;
                return;
            }
        }

        try
        {
            // Если ход уже идёт (кто-то разбудил раньше) — RunTurnAsync вернёт
            // Busy и ничего не делает; иначе отработает ход по текущему разговору.
            await RunTurnAsync(id, cancellationToken);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[rebuild] continue-after-rebuild failed for {id}: {ex.Message}");
        }
    }

    /// <summary>
    /// Отменить текущий ход агента (P1: кнопка «отменить ход» в UI).
    /// Возвращает true, если запрос отмены отправлен.
    /// </summary>
    public bool CancelTurn(AgentId id)
    {
        if (!_turnCts.TryGetValue(id, out var cts))
        {
            return false;
        }

        try
        {
            cts.Cancel();
            return true;
        }
        catch (ObjectDisposedException)
        {
            // Ход уже завершился — отмена не нужна.
            return false;
        }
    }

    internal void Pause()
    {
        _paused = true;
        CancelAllTurns();
        foreach (var session in _sessions.Values)
            session.TakeHeldSlot()?.Release();
    }

    internal void Resume()
    {
        // #145: проект возобновлён — проводим отложенное на паузе продолжение
        // хода после ребилда (T-17). Асинхронно: Resume вызывается под локом
        // wake-цикла (StartWakeLoop), а ход — долгая операция.
        // Снятие паузы и забор отложенного — под одним _deferredGate (атомарно
        // относительно проверки в ContinueAfterRebuildAsync). Отложенный ход
        // сам перепроверит _paused (теперь false), а TryBeginTurn защитит от
        // параллельного хода.
        AgentId? deferred;
        lock (_deferredGate)
        {
            _paused = false;
            deferred = _deferredContinueAfterRebuild;
            _deferredContinueAfterRebuild = null;
        }

        if (deferred is { } id)
        {
            _ = Task.Run(() => ContinueAfterRebuildAsync(id));
        }
    }

    /// <summary>
    /// Отменить ВСЕ идущие ходы (пауза проекта, PROJECTS.md): семантика
    /// <see cref="CancelTurn"/> для каждого зарегистрированного CTS. Ходы,
    /// ещё не начавшиеся (лежат в wake-очереди), останавливает отмена
    /// wake-цикла; состояние персистится штатно — «продолжить ход» работает.
    /// </summary>
    /// <returns>Число запросов отмены (идущих ходов).</returns>
    public int CancelAllTurns()
    {
        var cancelled = 0;
        foreach (var cts in _turnCts.Values)
        {
            try
            {
                cts.Cancel();
                cancelled++;
            }
            catch (ObjectDisposedException)
            {
                // Ход уже завершился — отмена не нужна.
            }
        }

        return cancelled;
    }

    /// <summary>
    /// Разбудить всех агентов с непустым inbox (возврат из паузы, PROJECTS.md):
    /// wake-записи, накопленные на паузе, устарели, а inbox — правда;
    /// повторный wake безопасен (гейт хода сериализует).
    /// </summary>
    /// <returns>Число разбуженных агентов.</returns>
    public int WakePendingAgents()
    {
        var count = 0;
        foreach (var session in _sessions.Values)
        {
            int pending;
            lock (session.InboxGate)
            {
                pending = session.Inbox.Count;
            }

            if (pending > 0)
            {
                Wake(session.Agent.Id);
                count++;
            }
        }

        return count;
    }

    /// <summary>
    /// Крутить ходы, пока inbox непуст (семантика директора, DESIGN.md §4.5:
    /// очередь обрабатывается, пока не пуста). Сериализация на агента через
    /// семафор: конкурентные пробуждения не конфликтуют. Если inbox пуст на
    /// входе — ходы не крутятся.
    /// </summary>
    public async Task RunUntilIdleAsync(AgentId id, CancellationToken cancellationToken = default)
    {
        // D-11 (волна 4): рефнкаунтерный гейт — запись убирается из словаря,
        // когда последний пользователь агента вышел (словарь не растёт с числом
        // спавнов, включая dry-run'ы Diagnostics).
        var gate = await _turnGates.AcquireAsync(id.Value, cancellationToken);
        try
        {
            while (true)
            {
                // Агент мог быть убит, пока ждали шлюз — тогда молча выходим.
                if (!_sessions.TryGetValue(id, out var session))
                {
                    break;
                }

                int pending;
                lock (session.InboxGate)
                {
                    pending = session.Inbox.Count;
                }

                if (pending == 0)
                {
                    break;
                }

                var outcome = await RunTurnAsync(id, cancellationToken);
                if (outcome.Busy)
                {
                    // Агента занял прямой ход (Diagnostics): wake
                    // не потерян — ждём и перепроверяем inbox. Иначе сообщение,
                    // пришедшее во время прямого хода, зависнет до следующего
                    // внешнего события (M-1). Гейт удерживается — конкурентный
                    // wake-цикл этого агента встанет в очередь и добьёт работу.
                    await Task.Delay(BusyRetryDelay, cancellationToken);
                    continue;
                }

                if (outcome.Error is not null || outcome.Canceled)
                {
                    break;
                }
            }
        }
        finally
        {
            _turnGates.Release(id.Value, gate);
        }
    }

    /// <summary>
    /// #144: восполняет результаты tool_call в прерванной истории. Если у
    /// ПОСЛЕДНЕГО assistant-сообщения с вызовами нет tool-ответов на часть из
    /// них (история оборвалась посреди хода — FlushAllHistory во время тулза или
    /// жёсткое завершение процесса), дописывает синтетический Tool-ответ на
    /// каждый незакрытый вызов. Разговор остаётся well-formed для следующего
    /// запроса (сервер не отвергнет tool_call без tool-ответа), тулзы НЕ
    /// переисполняются. Вызывается под RestoreSessions до создания сессии.
    /// </summary>
    private static void RepairUnclosedToolCalls(List<ChatMessage> conversation)
    {
        // Незакрытым может быть только ПОСЛЕДНЕЕ assistant с вызовами: предыдущие
        // закрыты своими tool-ответами (иначе история сломалась бы раньше).
        var lastAssistant = conversation.LastOrDefault(m =>
            m.Role == ChatRole.Assistant && m.ToolCalls.Count > 0);
        if (lastAssistant is null)
        {
            return;
        }

        // Вызовы, уже получившие ответ (id уникальны, поэтому tool-ответ на
        // вызов может стоять только после самого assistant-сообщения).
        var answered = new HashSet<string>(StringComparer.Ordinal);
        foreach (var message in conversation)
        {
            if (message.Role == ChatRole.Tool && message.ToolCallId is { } callId)
            {
                answered.Add(callId);
            }
        }

        const string placeholder = "(результат неизвестен — вызов прерван остановкой хоста)";
        var nextId = conversation.Count > 0 ? conversation.Max(m => m.Id) + 1 : 1;
        foreach (var call in lastAssistant.ToolCalls)
        {
            if (call.Id is null || answered.Contains(call.Id))
            {
                continue;
            }

            conversation.Add(new ChatMessage
            {
                Id = nextId++,
                Role = ChatRole.Tool,
                ToolCallId = call.Id,
                Content = placeholder,
                Evidence = new(1, CallOutcome.Canceled, placeholder.Length, placeholder.Length),
                Timestamp = DateTimeOffset.UtcNow,
            });
        }
    }

    /// <summary>
    /// Восстановление сессий после рестарта (DESIGN.md §8.3): state.json → сессии,
    /// history.jsonl → разговоры, inbox.jsonl → inbox. Running → Idle (сирота
    /// сбрасывается). Профили должны быть зарегистрированы ДО вызова.
    /// Возвращает число восстановленных сессий.
    /// </summary>
    public int RestoreSessions()
    {
        if (_store is null)
        {
            return 0;
        }

        var restored = 0;

        // Детерминированный порядок: директор — самый старый (первый заспавненный),
        // иначе выбор зависел от порядка перечисления каталогов ФС.
        // D-22 (волна 4): сортировка по SpawnOrder — тому же правилу, что и
        // ReelectDirector; UpdatedAt пишется при КАЖДОМ SaveState и отражает
        // «кто дольше не сохранялся», а не порядок спавна (при двух директорах
        // правила расходились). Legacy-записи без SpawnOrder (== 0) — первыми,
        // внутри группы по UpdatedAt.
        foreach (var record in _store.LoadAllStates()
                     .OrderBy(r => r.SpawnOrder)
                     .ThenBy(r => r.UpdatedAt)
                     .ThenBy(r => r.Id, StringComparer.Ordinal))
        {
            if (record.State == AgentState.Dead)
            {
                // Мёртвая запись остаётся на диске (история) — id резервируем,
                // чтобы новый Spawn не переиспользовал его и не затёр каталог.
                _reservedAgentIds[new AgentId(record.Id)] = 0;
                continue;
            }

            if (!_profiles.TryGetValue(record.ProfileId, out var profile))
            {
                // D-18 (волна 4): пропуск не молчаливый — след в журнале событий
                // (иначе сессия навсегда остаётся сиротой в state.json, а UI пуст).
                // Id тоже резервируем: запись-сирота может «ожить» при возврате
                // профиля, а коллизия со свежим Spawn затёрла бы её историю.
                _reservedAgentIds[new AgentId(record.Id)] = 0;
                _events.Append(new DomainEvent
                {
                    Type = DomainEventTypes.AgentRestoreSkipped,
                    PayloadJson = JsonSerializer.Serialize(
                        new
                        {
                            agent = record.Id,
                            name = record.Name,
                            profileId = record.ProfileId,
                        },
                        DomainJson.Options),
                    Actor = Actors.System,
                });
                continue;
            }

            var conversation = _store.LoadHistory(record.Id).ToList();

            // Сколько сообщений уже в файле (аудит: append-only история).
            // Если файл пуст и system-промпт синтезирован ниже — он ещё НЕ
            // персистнут, счётчик = 0 (первый конец хода допишет его вместе
            // с сообщениями хода).
            var persistedCount = conversation.Count;
            var restoreSystemPrompt = record.SystemPromptOverride ?? profile.SystemPrompt;
            if (conversation.Count == 0 && !string.IsNullOrWhiteSpace(restoreSystemPrompt))
            {
                conversation.Add(new ChatMessage
                {
                    Id = 1,
                    Role = ChatRole.System,
                    Content = restoreSystemPrompt,
                });
                persistedCount = 0;
            }

            // #144: история, прерванная внутри инструмента (FlushAllHistory во
            // время вызова или жёсткое завершение процесса), обрывается на
            // assistant(tool_calls) без результатов. AgentLoop отправляет
            // разговор в запрос как есть — сервер отверг бы tool_call без
            // tool-ответа. Восполняем пропуск синтетическими ответами (без
            // повторного исполнения тулзов): исход явно помечен неизвестным.
            RepairUnclosedToolCalls(conversation);

            var session = new AgentSession
            {
                Agent = new Agent
                {
                    Id = new AgentId(record.Id),
                    Name = record.Name,
                    ProfileId = record.ProfileId,
                    Persistent = record.Persistent,
                    ServerPreference = record.EffectiveServerPreference,
                    SoftServerPreference = record.SoftServerPreference,
                    SlotPriority = record.SlotPriority,
                    SpawnedBy = record.SpawnedBy is null
                        ? null
                        : new AgentId(record.SpawnedBy),
                    SystemPromptOverride = record.SystemPromptOverride,
                    Locked = record.Locked,
                    State = AgentState.Idle, // сирота: сброс в idle (§8.3)
                },
                Profile = profile,
                Conversation = conversation,
                HistoryPersistedCount = persistedCount,
                ReasoningEffortOverride = record.ReasoningEffortOverride,
                SamplingOverride = record.SamplingOverride,
                FinalAnswerToUser = record.FinalAnswerToUser,
                // TOOL_SHELVES: восстановление полок; неизвестные имена отбрасываются.
                ActiveShelves = ShelfCatalog.Normalize(record.ActiveShelves),
                PendingShelves = ShelfCatalog.Normalize(record.PendingShelves),
                MessageIds = new MessageIdState
                {
                    Next = Math.Max(
                        record.NextMessageId,
                        conversation.Count > 0 ? conversation.Max(m => m.Id) + 1 : 1),
                },
                LastReport = record.LastReport,
            };

            session.Turns.Restore(_store as ITurnTraceStore, record.Id);
            var pending = _store.LoadInbox(record.Id);
            if (pending.Count > 0)
            {
                var delivered = conversation.Where(m => m.DeliveryId.HasValue)
                    .Select(m => m.DeliveryId).ToHashSet();
                foreach (var message in pending)
                {
                    if (delivered.Contains(message.DeliveryId)) continue;
                    session.Inbox.Enqueue(message.DeliveryId.HasValue
                        ? message : message with { DeliveryId = Guid.NewGuid() });
                }
                // Разрешаем пересечение файлов и сохраняем присвоенные старым сообщениям id.
                if (session.Inbox.Count != pending.Count || pending.Any(m => !m.DeliveryId.HasValue))
                    _store.SaveInbox(record.Id, session.Inbox.ToList());
            }

            // Порядок спавна восстанавливается из record (W3-5): иначе после
            // рестарта у всех сессий SpawnOrder == 0 и переизбрание директора
            // (ReelectDirector) становится недетерминированным.
            session.SpawnOrder = record.SpawnOrder;

            // TOOL_SHELVES: отложенные деактивации применяем при реставре (QP:
            // «flush pending при первом запросе после рестарта»). После рестарта
            // кеш холодный — снятие бесплатно. _store не ?. — он под guard'ом
            // начала метода и readonly; ?. внутри цикла вернул бы «maybe null»
            // в состояние итерации (CS8602 на LoadHistory ниже).
            if (_shelves.FlushPending(session))
            {
                _store.SaveState(ToRecord(session));
            }

            _sessions[session.Agent.Id] = session;

            // D-6 (волна 4): восстановленный inbox должен быть обработан, а не
            // лежать мёртвым грузом до внешнего события. Wake безопасен и до
            // запуска wake-цикла: _wakeQueue — unbounded Channel, запись буферизуется.
            if (session.Inbox.Count > 0)
            {
                Wake(session.Agent.Id);
            }

            if (record.ProfileId == DefaultProfiles.Director)
            {
                lock (_directorLock)
                {
                    if (_directorId is null)
                    {
                        _directorId = session.Agent.Id;
                    }
                }
            }

            restored++;
        }

        // Счётчик спавна продолжает с макс. восстановленного порядка (W3-5):
        // новые спавны не получат «меньший» порядок, чем восстановленные.
        foreach (var session in _sessions.Values)
        {
            _spawnCounter = Math.Max(_spawnCounter, session.SpawnOrder);
        }

        return restored;
    }

    /// <summary>
    /// Эффективный список приоритетов серверов (SERVER_PREFERENCE): нода →
    /// профиль → глобал. Null — авто по свободным слотам. Пустой список на
    /// уровне — «авто на этом уровне», идём дальше по цепочке. Публичный —
    /// UI-бейджи (голова списка оффлайн) читают то же разрешение. Снимок
    /// ([..]): списки мутабельны (ForgetServerPin правит на месте), а ход
    /// читает их с фонового потока — отдаём копию, чтобы итерация не ловила
    /// «collection was modified».
    /// </summary>
    public IReadOnlyList<string>? EffectiveServerPreference(AgentSession session)
        => ServerPreferenceResolver.Effective(session.Agent, session.Profile, ServerPreference);

    /// <summary>
    /// Мягкий ли эффективный список: мягкость берётся у того же уровня,
    /// чей список выбран (<see cref="EffectiveServerPreference"/>): нода →
    /// профиль → глобал. Пустой список уровня пропускает его (и его
    /// мягкость) и идёт дальше.
    /// </summary>
    public bool IsSoftPreference(AgentSession session)
        => ServerPreferenceResolver.IsSoft(session.Agent, session.Profile, ServerPreference);

    private (ServerEndpoint Endpoint, ILlmClient Client) ResolveLlm(AgentSession session)
    {
        var preference = EffectiveServerPreference(session);
        var (endpoint, client) =
            _slots.ResolveWithEndpointFromPreference(preference, session.Agent.SlotPriority, session.Agent.Id.Value,
                soft: IsSoftPreference(session));

        _leases.RecordServerFallback(session, preference, endpoint.Id);

        // D-10 (волна 4): пустая модель (одномодельный сервер) — не отправляем.
        // CHAT_STYLE_EDGES (волна 2): endpoint.Id — цепляется к assistant-
        // сообщениям (пер-сообщенческая подпись «модель@слот»). MULTIMODAL
        // (волна 1): endpoint.Vision разрешает ли слот картинки. Координатору
        // компакции нужен весь endpoint: ContextLimit — окно бюджет-гварда.
        return (endpoint, client);
    }


    /// <summary>
    /// Горячая смена сервера посредине хода (CHAT_SLOTS волна 4): обновить
    /// атрибуцию хода (модель/слот/зрение подписей сообщений — клиент и модель
    /// в запросе уже подменены <see cref="MigratingTurnClient"/>), записать
    /// LastServerId и событие slot.fallback (та же анти-спам-логика, что на
    /// старте хода), возвестить UI.
    /// </summary>
    private void OnTurnMigrated(AgentSession session, AgentLoopRequest request, ServerEndpoint endpoint)
    {
        request.Model = string.IsNullOrWhiteSpace(endpoint.Model) ? null : endpoint.Model;
        request.ServerId = endpoint.Id;
        request.AllowImages = endpoint.Vision;

        _leases.RecordServerFallback(
            session,
            EffectiveServerPreference(session),
            endpoint.Id);
        SafeEvents.Invoke(SessionsChanged, OnEventError);
    }

    /// <summary>
    /// Изменить приоритет агента на серверные слоты (горячо, DESIGN.md §5.2).
    /// Возвращает false, если агент не найден.
    /// </summary>
    public bool SetSlotPriority(AgentId id, int priority)
    {
        if (!_sessions.TryGetValue(id, out var session))
        {
            return false;
        }

        session.Agent.SlotPriority = priority;
        _store?.SaveState(ToRecord(session));
        SafeEvents.Invoke(SessionsChanged, OnEventError);
        return true;
    }

    /// <summary>
    /// Горячая замена оверрайда параметров семплера (set_agent_sampling).
    /// Null — сбросить все оверрайды (вернуться к профилю). Write-through
    /// в state.json; действует со следующего хода (снапшот в BuildLoopRequest).
    /// Возвращает false, если агент не найден.
    /// </summary>
    public bool SetSamplingOverride(AgentId id, AgentSamplingOverride? sampling)
    {
        if (!_sessions.TryGetValue(id, out var session))
        {
            return false;
        }

        session.SamplingOverride = sampling is { HasAny: true } ? sampling : null;
        _store?.SaveState(ToRecord(session));
        SafeEvents.Invoke(SessionsChanged, OnEventError);
        return true;
    }

    /// <summary>
    /// Приоритеты серверов ноды (горячо, SERVER_PREFERENCE): null — наследовать
    /// профиль; список — оверрайд (порядок = приоритет; пусто — «авто» на уровне
    /// ноды). <paramref name="soft"/> — «авто, порядок из списка»: список
    /// ранжирует, а не ограничивает. Валидация: каждый Id должен быть в
    /// конфигурации и включён. Write-through в state.json + домен-событие.
    /// Возвращает false, если агент не найден.
    /// </summary>
    public bool SetServerPreference(AgentId id, IReadOnlyList<string>? preference, bool soft = false)
    {
        if (!_sessions.TryGetValue(id, out var session))
        {
            return false;
        }

        ValidateServerPreference(preference);

        session.Agent.ServerPreference =
            preference is null ? null : [.. preference];
        // Мягкость без непустого списка бессмысленна (как SoftGlobal в
        // Settings.Save): пустой/нулевой список сбрасывает флаг, иначе он
        // «воскреснет» при добавлении первого сервера.
        session.Agent.SoftServerPreference = preference is { Count: > 0 } && soft;
        _store?.SaveState(ToRecord(session));
        SafeEvents.Invoke(SessionsChanged, OnEventError);
        _events.Append(new DomainEvent
        {
            Type = DomainEventTypes.AgentServerPinned,
            PayloadJson = JsonSerializer.Serialize(
                new
                {
                    agent = id.Value,
                    serverPreference = session.Agent.ServerPreference,
                    softServerPreference = session.Agent.SoftServerPreference,
                },
                DomainJson.Options),
            Actor = Actors.System,
        });
        return true;
    }

    /// <summary>
    /// Переименование endpoint'а (правка Id в настройках серверов): все пины
    /// агентов на <paramref name="oldServerId"/> переезжают на
    /// <paramref name="newServerId"/> (write-through в state.json). Валидация
    /// не нужна: новый Id только что создан переименованием. Возвращает число
    /// переехавших агентов.
    /// </summary>
    public int RenameServerPin(string oldServerId, string newServerId)
    {
        var moved = 0;
        foreach (var session in _sessions.Values)
        {
            var list = session.Agent.ServerPreference;
            if (list is null || !list.Contains(oldServerId, StringComparer.Ordinal))
            {
                continue;
            }

            var index = list.FindIndex(id => string.Equals(id, oldServerId, StringComparison.Ordinal));
            list[index] = newServerId;

            // Дедупликация: переименование могло слить Id с уже присутствующим в
            // списке (сирота от удалённого сервера) — дубль сломал бы @key строк
            // ServerPicker (паритет с EndpointEditor.RenameServerReferences).
            var distinct = new List<string>(list.Count);
            foreach (var id in list)
            {
                if (!distinct.Contains(id, StringComparer.Ordinal))
                {
                    distinct.Add(id);
                }
            }

            session.Agent.ServerPreference = distinct;
            if (string.Equals(session.LastServerId, oldServerId, StringComparison.Ordinal))
            {
                session.LastServerId = newServerId;
            }

            _store?.SaveState(ToRecord(session));
            moved++;
        }

        if (moved > 0)
        {
            SafeEvents.Invoke(SessionsChanged, OnEventError);
        }

        return moved;
    }

    /// <summary>
    /// Забывание endpoint'а (сервер удалён из конфигурации): все пины агентов
    /// на <paramref name="serverId"/> сбрасываются в авто (write-through в
    /// state.json), чтобы не оставлять висячих ссылок на несуществующий сервер.
    /// Валидация не нужна — сервер удаляется. Возвращает число разпиненных агентов.
    /// </summary>
    public int ForgetServerPin(string serverId)
    {
        var cleared = 0;
        var touched = false;
        foreach (var session in _sessions.Values)
        {
            var list = session.Agent.ServerPreference;
            var inList = list is not null && list.Remove(serverId);
            // Список опустел — оверрайда больше нет: возвращаем наследование
            // профиля (иначе остался бы «пустой оверрайд» без смысла). Мягкость
            // без списка тоже сбрасываем (как в SetServerPreference).
            if (inList && list!.Count == 0)
            {
                session.Agent.ServerPreference = null;
                session.Agent.SoftServerPreference = false;
            }

            var lastUsed = string.Equals(session.LastServerId, serverId, StringComparison.Ordinal);
            if (!inList && !lastUsed)
            {
                continue;
            }

            // Список и LastServerId чистятся независимо: забыть сервер из списка —
            // не значит сбросить LastServerId (и наоборот).
            if (inList)
            {
                cleared++;
            }

            if (lastUsed)
            {
                session.LastServerId = null;
            }

            // state.json хранит только список; LastServerId — runtime-only.
            if (inList)
            {
                _store?.SaveState(ToRecord(session));
            }

            touched = true;
        }

        if (touched)
        {
            SafeEvents.Invoke(SessionsChanged, OnEventError);
        }

        return cleared;
    }

    /// <summary>
    /// Тогл «кому уходит конечный ответ» (DIRECTOR_PROTOCOL, волна 2): true —
    /// на юзер-ходах финальный текст остаётся в чате (юзер принимает роль
    /// принимающего), false (default) — уходит спавнеру. Влияет только на
    /// юзер-ходы; автономные ходы всегда уходят спавнеру. Write-through в
    /// state.json + домен-событие. Возвращает false, если агент не найден.
    /// </summary>
    public bool SetFinalAnswerToUser(AgentId id, bool finalAnswerToUser)
    {
        if (!_sessions.TryGetValue(id, out var session))
        {
            return false;
        }

        session.FinalAnswerToUser = finalAnswerToUser;
        _store?.SaveState(ToRecord(session));
        SafeEvents.Invoke(SessionsChanged, OnEventError);
        _events.Append(new DomainEvent
        {
            Type = DomainEventTypes.AgentFinalAnswerTarget,
            PayloadJson = JsonSerializer.Serialize(
                new { agent = id.Value, finalAnswerToUser },
                DomainJson.Options),
            Actor = Actors.Human,
        });
        return true;
    }

    /// <summary>
    /// Потолок tool-вызовов за ход: единственный источник — глобальное
    /// значение из tools.json (Настройки → Инструменты). -1 — лимит
    /// отключён полностью. Пер-профильных капов нет (решение владельца
    /// 2026-12-14: пер-ролевые лимиты тулзов вредят автономии). Нет
    /// синглтона лимитов — потолка нет.
    /// </summary>
    internal static int ResolveMaxToolCalls(ToolLimitsOptions? toolLimits) =>
        toolLimits?.MaxToolCallsPerTurn ?? -1;

    /// <summary>
    /// Потолок итераций агентного цикла за ход: единственный источник —
    /// глобальное значение из config/settings.json (Настройки → Интерфейс →
    /// Рантайм). -1 — лимит отключён полностью. Пер-профильных капов нет —
    /// решение владельца 2026-12-14 (пер-ролевые лимиты, в т.ч. ходов, вредят
    /// автономии; тот же принцип, что у <see cref="ResolveMaxToolCalls"/>).
    /// Нет синглтона настроек (тесты) — дефолт HostRuntimeOptions.
    /// </summary>
    internal static int ResolveMaxTurns(HostRuntimeOptions? hostOptions) =>
        hostOptions?.MaxTurns ?? new HostRuntimeOptions().MaxTurns;

    /// <summary>
    /// Слои промпта (SHELF_PROMPT, порт SystemPromptAssembler из QwenPlayground):
    /// ручная часть (оверрайд ноды ?? профиль) + процедурная (корень проекта,
    /// индекс полок <see cref="ShelfIndex"/>, домейн-API, слои памяти L1–L3).
    /// Единственный источник для <see cref="AssembleSystemPrompt"/> (запрос
    /// хода) и <see cref="PreviewSystemPrompt"/> (инспекция UI) — инспекция и
    /// запрос совпадают по построению.
    /// </summary>
    private PromptParts BuildPromptParts(AgentSession session)
    {
        var basePrompt = session.Agent.SystemPromptOverride ?? session.Profile.SystemPrompt;
        // Источник ручной части — для инспекции («что написано руками, что
        // сгенерировано»): оверрайд ноды > профиль > пусто.
        var baseSource = !string.IsNullOrWhiteSpace(session.Agent.SystemPromptOverride)
            ? "override"
            : !string.IsNullOrWhiteSpace(session.Profile.SystemPrompt)
                ? "profile"
                : "empty";
        // Индекс полок перечисляет только тулзы, доступные профилю (issue #135):
        // обещание в промпте не должно расходиться с фактическим доступом.
        var index = ShelfIndex.Render(session.ActiveShelves, _tools.Definitions, session.Profile);
        // Push-контур discoverability V2 (SCRIPT_BUNDLES волна 4): компактный
        // индекс домейн-API для директор/менеджер; воркеру — пусто (роль-гейт).
        var domainApi = DomainApiIndex.Render(session.Profile.EffectiveRole);
        // Слои памяти L1–L3 (DESIGN §16.5): компакция складывает их в layers.json,
        // а не в промпт (QP-семантика: промпт производный). Раньше блок жил в
        // запечённом system-сообщении — замена ведущих system-сообщений циклом
        // теряла бы его, поэтому слои — отдельный слой сборки.
        var layersBlock = _store?.LoadLayers(session.Agent.Id.Value) is { IsEmpty: false } layers
            ? layers.ToPromptBlock()
            : string.Empty;
        // Папка проекта (PROJECTS.md «Рабочая папка»): контекст «работаем тут».
        // Живой провайдер — директор мог сменить папку между ходами. Явно
        // говорим, что это КОРЕНЬ проекта (не абстрактная «рабочая папка»).
        // Блок идёт сразу за базовым промптом: «кто я / где хачу» — важное.
        var projectWorkDir = _projectWorkDir?.Invoke();
        var projectBlock = !string.IsNullOrWhiteSpace(projectWorkDir)
            ? $"## Корень проекта\n{projectWorkDir}\n\n" +
              "Папка проекта вот тут — это корень проекта, здесь мы херачим. " +
              "Относительные пути файловых тулз резолвятся от этого корня, shell " +
              "работает из него. Нужна другая папка — укажи абсолютный путь."
            : string.Empty;
        return new PromptParts(basePrompt, baseSource, projectBlock, index, domainApi, layersBlock);
    }

    /// <summary>
    /// Системный промпт на ход (SHELF_PROMPT): редактируемая база + процедурный
    /// индекс полок. Собирается заново на каждый ход, поэтому активация полки
    /// анонсируется на следующем ходе без переписывания истории; цикл заменяет
    /// ведущие system-сообщения копии запроса. Пусто — null (старое поведение
    /// цикла).
    /// </summary>
    private string? AssembleSystemPrompt(AgentSession session) =>
        AssembleSystemPrompt(BuildPromptParts(session));

    /// <summary>Склейка слоёв промпта в системный промпт (общая для хода и
    /// инспекции): ручная часть + процедурная. Пусто — null (старое поведение
    /// цикла). Отдельный перегрузок по <see cref="PromptParts"/>, чтобы
    /// <see cref="PreviewSystemPrompt"/> не пересобирал слои второй раз.</summary>
    private static string? AssembleSystemPrompt(PromptParts p)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(p.BasePrompt))
        {
            parts.Add(p.BasePrompt);
        }
        if (p.ProjectBlock.Length > 0)
        {
            parts.Add(p.ProjectBlock);
        }
        if (p.ShelfIndex.Length > 0)
        {
            parts.Add(p.ShelfIndex);
        }
        if (p.DomainApi.Length > 0)
        {
            parts.Add(p.DomainApi);
        }
        if (p.LayersBlock.Length > 0)
        {
            parts.Add(p.LayersBlock);
        }
        return parts.Count > 0 ? string.Join("\n\n", parts) : null;
    }

    /// <summary>
    /// Инспекция промпта для отладки (панель UI «Системный промпт»): собранный
    /// промпт, разложенный по слоям — ручная часть (оверрайд ноды или профиль)
    /// и процедурная (корень проекта, индекс полок, домейн-API, слои памяти) —
    /// плюс список рекламируемых тулз. Собирается через тот же
    /// <see cref="BuildPromptParts"/>, что и ход: инспекция и запрос совпадают
    /// по построению. Запечённое system-сообщение в истории показывает только
    /// базу — этот метод показывает то, что реально видит модель.
    /// </summary>
    public SystemPromptPreview PreviewSystemPrompt(AgentSession session)
    {
        var p = BuildPromptParts(session);
        // Рекламируемые тулзы — тот же гейт (профиль + активные полки), что и в
        // запросе хода (BuildToolDefinitions). Сортировка: Core первыми, затем
        // полки по алфавиту, внутри — по имени (детерминированный список).
        var tools = BuildToolDefinitions(session, out _)
            .Select(d => new AdvertisedTool(d.Name, d.Group))
            .OrderBy(t => t.Group is null ? 0 : 1)
            .ThenBy(t => t.Group?.ToString() ?? string.Empty, StringComparer.Ordinal)
            .ThenBy(t => t.Name, StringComparer.Ordinal)
            .ToList();
        return new SystemPromptPreview
        {
            BasePrompt = p.BasePrompt,
            BasePromptSource = p.BasePromptSource,
            ProjectBlock = p.ProjectBlock,
            ShelfIndex = p.ShelfIndex,
            DomainApi = p.DomainApi,
            LayersBlock = p.LayersBlock,
            Assembled = AssembleSystemPrompt(p) ?? "",
            Tools = tools,
        };
    }

    /// <summary>Слои промпта до склейки (<see cref="BuildPromptParts"/>).</summary>
    private sealed record PromptParts(
        string BasePrompt,
        string BasePromptSource,
        string ProjectBlock,
        string ShelfIndex,
        string DomainApi,
        string LayersBlock);

    /// <summary>
    /// Копия разговора с собранным промптом вместо запечённых system-сообщений
    /// (только для оценки бюджета хода — сам цикл делает то же на своей копии).
    /// </summary>
    private static List<ChatMessage> WithAssembledSystemPrompt(
        IReadOnlyList<ChatMessage> conversation, string? systemPrompt)
    {
        if (string.IsNullOrWhiteSpace(systemPrompt))
        {
            return conversation.ToList();
        }

        var result = conversation.ToList();
        var leading = result.TakeWhile(m => m.Role == ChatRole.System).Count();
        result.RemoveRange(0, leading);
        result.Insert(0, new ChatMessage { Role = ChatRole.System, Content = systemPrompt });
        return result;
    }

    /// <summary>
    /// Собирает запрос агентного цикла для хода: сессия → разговор, профиль →
    /// лимиты, зарезолвленный LLM → слот/подпись. Вынесено из RunTurnAsync
    /// (аудит): тело хода не тонет в 60-строчном инициализаторе, а маппинг
    /// «лимиты профиля → параметры цикла» собран в одном месте (новое ограничение
    /// не забудут в одной из двух копий).
    /// </summary>
    /// <param name="llm">
    /// LLM-клиент хода. Для агентных ходов — клиент из turn-аренды слота
    /// (SLOT_LIFETIME: слот держится между итерациями); для сервисных вызовов —
    /// per-stream клиент. Разрешается вызывающим (RunTurnAsync), чтобы тот владел
    /// арендуой и освободил её по интенту финального ответа.
    /// </param>
    private AgentLoopRequest BuildLoopRequest(
        AgentSession session,
        ILlmClient llm,
        string? llmModel,
        string llmServerId,
        bool llmVision,
        IReadOnlyList<ToolDefinition> tools,
        string? gatewayCatalog,
        string? systemPrompt,
        WorkerTurnChecks? checks,
        Func<IReadOnlyCollection<string>, AgentLoopPromptRefresh?>? refreshPrompt = null)
    {
        var agentId = session.Agent.Id;
        return new AgentLoopRequest
        {
            Conversation = session.Conversation,
            SystemPrompt = systemPrompt,
            TurnContext = gatewayCatalog,
            ConversationGate = session.ConversationGate,
            MessageIds = session.MessageIds,
            Llm = llm,
            Model = llmModel,
            // CHAT_STYLE_EDGES (волна 2): слот хода — для подписи сообщений.
            ServerId = llmServerId,
            // MULTIMODAL (волна 1): зрение endpoint'а хода — разрешает ли
            // слот картинки (иначе вложения деградируют в заглушку).
            AllowImages = llmVision,
            Tools = tools,
            ToolRegistry = _tools,
            // TOOL_SHELVES: снапшот полок на старте хода; мутации в середине хода
            // (activate_shelf) подхватываются через RefreshPrompt — действуют сразу.
            ActiveShelves = [.. session.ActiveShelves],
            RefreshPrompt = refreshPrompt,
            // Политика профиля применяется при исполнении тулз (H-1), а не
            // только при их рекламировании в промпте.
            Profile = session.Profile,
            Context = CreateToolContext(session, checks),
            ToolOutputCaps = _toolLimits?.AutoCap,
            // ROSLYN.md волна 1: снапшот настроек Roslyn-диагностики (действует
            // со следующего хода — как ToolOutputCaps/Profile).
            Roslyn = _roslynOptions,
            // ROSLYN.md волна 4: цель диагностики (per-agent трек либо дом) —
            // AgentLoop резолвит её на батч .cs-правок.
            RoslynTarget = _roslynTarget,
            // Потолок итераций — глобальный (config/settings.json), не профильный
            // (решение владельца 2026-12-14): читается при сборке запроса хода.
            MaxIterations = ResolveMaxTurns(_hostOptions),
            MaxToolCalls = ResolveMaxToolCalls(_toolLimits),
            MaxEmptyRerolls = session.Profile.Limits.MaxEmptyRerolls,
            // Горячий оверрайд семплера (set_agent_sampling) приоритетнее
            // профиля — по каждому параметру отдельно (null = значение профиля).
            Temperature = session.SamplingOverride?.Temperature ?? session.Profile.Limits.Temperature,
            MaxTokens = session.SamplingOverride?.MaxTokens ?? session.Profile.Limits.MaxTokens,
            TopP = session.SamplingOverride?.TopP ?? session.Profile.Limits.TopP,
            TopK = session.SamplingOverride?.TopK ?? session.Profile.Limits.TopK,
            PresencePenalty = session.SamplingOverride?.PresencePenalty ?? session.Profile.Limits.PresencePenalty,
            FrequencyPenalty = session.SamplingOverride?.FrequencyPenalty ?? session.Profile.Limits.FrequencyPenalty,
            RepetitionPenalty = session.SamplingOverride?.RepetitionPenalty ?? session.Profile.Limits.RepetitionPenalty,
            MinP = session.Profile.Limits.MinP,
            Seed = session.SamplingOverride?.Seed ?? session.Profile.Limits.Seed,
            // Оверрайд сессии (комбо у ввода) приоритетнее профиля.
            ReasoningEffort = session.ReasoningEffortOverride ?? session.Profile.Limits.ReasoningEffort,
            EnableThinking = session.Profile.Limits.EnableThinking,
            PreserveThinking = session.Profile.Limits.PreserveThinking,

            // Волна 3 (QP-паттерны): снапшот промпта — только при включённой
            // настройке (дефолт выкл, промпт жжёт память).
            SavePrompts = _hostOptions?.SavePrompts ?? false,

            // Mid-turn инъекция (QP QueuedMessageProvider, «отправить при
            // следующей возможности»): цикл зовёт её на границе итераций —
            // отложенные inbox-сообщения сливаются в разговор, и модель видит
            // их следующим вызовом, не дожидаясь конца хода. DrainInbox: вся
            // очередь под InboxGate → ConversationGate, история персистится
            // (крах между записями сообщение не теряет).
            QueuedMessageProvider = () => _inbox.DrainInbox(session, PersistHistory),

            // Живая консоль (TOOL_VISIBILITY волна 3): чанки вывода тулз —
            // тем же путём, что события генератора (SafeEvents.Invoke →
            // OnAgentEvent). Генератор не трогаем: он заблокирован на
            // ExecuteAsync, чанки идут мимо него из потоков чтения пайпов.
            ToolOutputSink = (callId, chunk) => SafeEvents.Invoke(
                OnAgentEvent, agentId, new ToolOutputEvent(callId, chunk), OnEventError),
        };
    }

    /// <summary>
    /// Контекст тулз хода (per-turn): агент, WorkDir, артефакты, стейджинг
    /// картинок («глаза модели», TOOL_EXPANSION волна E). internal — шов для
    /// тестов дефолтного WorkDir (папка проекта как WorkDir агента по умолчанию).
    /// </summary>
    internal ToolContext CreateToolContext(AgentSession session, WorkerTurnChecks? checks = null)
    {
        var agentId = session.Agent.Id;
        var context = new ToolContext
        {
            AgentId = agentId,
            WorkerChecks = checks,
            // Профиль агента — для фильтрации описаний тулз по политике доступа
            // (activate_shelf/индекс полок, issue #135).
            Profile = session.Profile,
            // WorkDir агента = корень проекта (PROJECTS.md «Рабочая папка»:
            // «работаем тут»). Индивидуальная папка агента убрана (#123): у
            // проекта один корень. Живой резолвер (#123): смена корня посреди
            // хода действует немедленно, без снапшота на ход. Нет корня → null:
            // тулзы отвечают «нет рабочей директории». Фолбэка в корень харнесса
            // нет: молчаливая подстановка чужой папки запрещена (урок KANBAN_V2 §471).
            WorkDirResolver = _projectWorkDir,
            // Артефакты и пути данных агента (автокаппинг вывода, detach-логи).
            // Null без стора — тесты/прямой запуск цикла.
            SaveAttachment = _store is null
                ? null
                : content => _store.SaveAttachment(agentId.Value, content),
            ResolveAgentPath = _store is null
                ? null
                : relative => _store.ResolveAgentPath(agentId.Value, relative),
        };

        // Стейджинг картинок (load_image): провайдер копирует байты в uploads/
        // и добавляет ChatAttachment в StagedImages — AgentLoop инжектит их
        // user-сообщением после батча tool-ответов. Добавление в список —
        // обязанность провайдера (контракт ToolContext.StageImage): без него
        // цикл видит пустой StagedImages и инжекта не происходит.
        if (_store is not null)
        {
            context.StageImage = absolutePath =>
            {
                var attachment = TryStageImage(agentId, absolutePath);
                if (attachment is not null)
                {
                    context.StagedImages.Add(attachment);
                }

                return attachment;
            };
        }

        return context;
    }

    /// <summary>
    /// Копия картинки в agents/&lt;id&gt;/uploads/ → ChatAttachment (data-root путь).
    /// Валидация defense-in-depth (тулза валидирует раньше): существование,
    /// MIME-whitelist, размер. Любая неудача — null (тулз отчитается ошибкой
    /// по пути), исключение наружу не пускаем.
    /// </summary>
    private ChatAttachment? TryStageImage(AgentId agentId, string absolutePath)
    {
        try
        {
            if (!File.Exists(absolutePath) || !ImageMimes.TryGet(absolutePath, out var mime))
            {
                return null;
            }

            var multimodal = _multimodal ?? new MultimodalOptions();
            if (!multimodal.AllowedMimeTypes.Contains(mime, StringComparer.OrdinalIgnoreCase))
            {
                return null;
            }

            var size = new FileInfo(absolutePath).Length;
            if (size > multimodal.MaxUploadBytes)
            {
                return null;
            }

            var bytes = File.ReadAllBytes(absolutePath);
            var fileName = Path.GetFileName(absolutePath);
            var relative = _store!.SaveUpload(agentId.Value, fileName, bytes);
            return new ChatAttachment
            {
                Path = relative,
                Mime = mime,
                SizeBytes = size,
                Caption = fileName,
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public IReadOnlyList<ToolDefinition> ContextTools(AgentSession session, out string? gatewayCatalog)
    {
        var definitions = BuildToolDefinitions(session, out gatewayCatalog);
        return Shoggoth.Core.Mcp.McpToolSearch.ForTurn(session.Profile, _tools, definitions)?.Tools ?? definitions;
    }

    private IReadOnlyList<ToolDefinition> BuildToolDefinitions(AgentSession session, out string? gatewayCatalog)
    {
        gatewayCatalog = null;
        var profile = session.Profile;
        var definitions = new List<ToolDefinition>();
        foreach (var definition in _tools.Definitions)
        {
            if (!ToolPolicy.IsRegistryAllowed(profile, definition.Name))
            {
                continue;
            }

            // TOOL_SHELVES: сгруппированные тулзы рекламируются только при
            // активной полке (инвариант «рекламируется = разрешено» — гейт
            // исполнения в AgentLoop проверяет то же самое).
            if (!ShelfCatalog.IsAdvertised(definition, session.ActiveShelves))
            {
                continue;
            }

            if (definition.Name == ToolNames.SpawnAgent && profile.EffectiveRole == AgentRole.Director)
            {
                gatewayCatalog = GatewayAssignments.ForTurn(_slots);
                if (gatewayCatalog != null)
                {
                    definitions.Add(SpawnAgentTool.WithGatewayModel(definition));
                    continue;
                }
            }
            definitions.Add(definition);
        }

        // Терминальные тулзы учитывают роль и DeniedTools, но не AllowedTools.
        foreach (var definition in TerminalTools.Definitions)
        {
            if (ToolPolicy.IsTerminalAllowed(profile, definition.Name))
            {
                definitions.Add(definition);
            }
        }

        return definitions;
    }

    // — Маршрутизация терминальных тулз: логика в TerminalRouter (аудит) —

    /// <summary>Поиск агента по id (точному или префиксу) либо по имени — см. <see cref="AgentInbox"/>.</summary>
    public AgentSession? FindAgent(string reference) => _inbox.FindAgent(reference);

    // — Компакция: логика в AgentCompactionCoordinator (аудит, разрез бог-класса) —

    /// <summary>Ручная компакция из UI («Сжать контекст») — см. <see cref="AgentCompactionCoordinator"/>.</summary>
    public Task<(bool Ok, string Message)> CompactNowAsync(AgentId agentId) =>
        _compactionCoordinator.CompactNowAsync(agentId);

    /// <summary>Ручная «суммаризовать весь контекст» из UI — см. <see cref="AgentCompactionCoordinator"/>.</summary>
    public Task<(bool Ok, string Message)> CompactAllNowAsync(AgentId agentId) =>
        _compactionCoordinator.CompactAllNowAsync(agentId);

    /// <summary>
    /// Безопасный raise события CompactionChanged (культура D-8): падение
    /// подписчика UI не прерывает компакцию. Колбэк координатора компакции.
    /// </summary>
    private void RaiseCompactionChanged(AgentId agentId)
    {
        try
        {
            CompactionChanged?.Invoke(agentId);
        }
        catch (Exception)
        {
            // Подписчик UI упал — компакция продолжается.
        }
    }

    /// <summary>
    /// Безопасный raise события HistoryChanged (культура D-8): падение
    /// подписчика UI не прерывает хирургию истории. Колбэк AgentHistorySurgery.
    /// </summary>
    private void RaiseHistoryChanged(AgentId agentId) =>
        SafeEvents.Invoke(HistoryChanged, agentId, OnEventError);

    // — Хирургия истории: логика в AgentHistorySurgery (аудит, разрез бог-класса) —

    /// <summary>
    /// Оверрайд усилия размышления сессии (QP: комбо у ввода, write-through).
    /// Null — значение из профиля. Действует со следующего хода.
    /// </summary>
    public void SetReasoningEffort(AgentId agentId, string? effort) =>
        _history.SetReasoningEffort(agentId, effort);

    // — Полки инструментов (TOOL_SHELVES): единая точка мутации ActiveShelves/
    //   PendingShelves. Staged-деактивация (волна 3): Deactivate помечает полку
    //   в pending; снятие — при ближайшей ЕСТЕСТВЕННОЙ смене промпта (компакция/
    //   смена сервера/реставр), батчем с неизбежным KV-rebuild. Write-through
    //   в state.json.

    /// <summary>
    /// Активировать полку (QP-семантика): тулзы группы попадут в промпт со
    /// следующего хода. Пере-активация отменяет отложенную деактивацию
    /// (Reactivated — rebuild не происходит, группа и так в промпте).
    /// Идемпотентно: активная без pending — AlreadyActive. Null — сессия не найдена.
    /// </summary>
    public ShelfResult? ActivateShelf(AgentId agentId, ToolGroup group)
        => _shelves.Activate(agentId, group);

    /// <summary>
    /// Деактивировать полку (staged): пометить к снятию при ближайшей естественной
    /// смене промпта. Группа остаётся в промпте до того момента, тулзы по-прежнему
    /// доступны. Идемпотентно. Null — сессия не найдена.
    /// </summary>
    public ShelfResult? DeactivateShelf(AgentId agentId, ToolGroup group)
        => _shelves.Deactivate(agentId, group);

    /// <summary>Правка сообщения (QP EditMessageWindow) — см. <see cref="AgentHistorySurgery"/>.</summary>
    public bool EditMessage(AgentId agentId, int messageId, string content, string? reasoning) =>
        _history.EditMessage(agentId, messageId, content, reasoning);

    /// <summary>Откат от сообщения (QP ChatLog.RemoveFrom) — см. <see cref="AgentHistorySurgery"/>.</summary>
    public TruncateFailure TruncateFrom(AgentId agentId, int messageId) =>
        _history.TruncateFrom(agentId, messageId);

    /// <summary>Откат ДО сообщения (цель остаётся, хвост после неё удаляется) — см. <see cref="AgentHistorySurgery"/>.</summary>
    public TruncateFailure TruncateAfter(AgentId agentId, int messageId) =>
        _history.TruncateAfter(agentId, messageId);

    /// <summary>Реролл последнего assistant-сообщения — см. <see cref="AgentHistorySurgery"/>.</summary>
    public Task<(bool Ok, string Message)> RerollLastAsync(AgentId agentId) =>
        _history.RerollLastAsync(agentId);

    /// <summary>
    /// Очистка контекста агента (тулза clear_agent_history): разговор до
    /// system-промпта + inbox (старые задания не должны течь в новый). В ходе
    /// отказывает — мутация разговора параллельна циклу.
    /// </summary>
    public (bool Ok, string Message) ClearHistory(AgentId agentId)
    {
        var (failure, removed) = _history.ClearToSystem(agentId);
        if (failure != TruncateFailure.None)
        {
            return (false, failure switch
            {
                TruncateFailure.AgentNotFound => "Агент не найден",
                TruncateFailure.AgentBusy => "Агент занят: очистка контекста возможна в простое",
                _ => "Очистка не выполнена",
            });
        }

        var inboxRemoved = _inbox.ClearInbox(agentId);
        return (true,
            $"Контекст очищен: срезано {removed} сообщений (system-промпт сохранён), " +
            $"inbox очищен ({inboxRemoved} сообщ.).");
    }

    /// <summary>
    /// Принудительное сохранение истории всех активных агентов (T-12).
    /// Вызывается из ApplicationStopping перед graceful shutdown, чтобы
    /// последние сообщения не потерялись при rebuild/рестарте.
    /// </summary>
    public void FlushAllHistory()
    {
        foreach (var session in _sessions.Values)
        {
            try
            {
                PersistHistory(session);
            }
            catch (Exception ex)
            {
                // Не роняем shutdown из-за одного агента.
                Console.Error.WriteLine($"[supervisor] flush history failed for {session.Agent.Id}: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Принудительное сохранение состояния (state.json) всех агентов — страховка
    /// «на всякий случай» на выключение: всё, что менялось с последнего SaveState
    /// (семплер-оверрайд, полки, пины сервера и т.п.), ложится на диск. Вызывается
    /// из ApplicationStopping вместе с <see cref="FlushAllHistory"/>.
    /// </summary>
    public void FlushAllState()
    {
        foreach (var session in _sessions.Values)
        {
            try
            {
                _store?.SaveState(ToRecord(session));
            }
            catch (Exception ex)
            {
                // Не роняем shutdown из-за одного агента.
                Console.Error.WriteLine($"[supervisor] flush state failed for {session.Agent.Id}: {ex.Message}");
            }
        }
    }

    private static AgentStateRecord ToRecord(AgentSession session) =>
        SessionRecordMapper.ToRecord(session);
}
