using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;
using Shoggoth.Core.Agents;
using Shoggoth.Core.Background;
using Shoggoth.Core.Chat;
using Shoggoth.Core.Compaction;
using Shoggoth.Core.Events;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Projects;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.Slots;
using Shoggoth.Core.Storage;
using Shoggoth.Core.Todo;
using Shoggoth.Core.Tools;
using Shoggoth.Host;
using Shoggoth.Host.Components;
using Shoggoth.Host.Components.Chat;
using Shoggoth.Infrastructure.Config;
using Shoggoth.Infrastructure.Llm;
using Shoggoth.Infrastructure.Storage;
using System.IO;
using System.Text;

namespace Shoggoth.Host.Components.Pages;

public partial class AgentChat
{
    // PROJECTS (волна 2, PROJECTS.md): чат-сервисы — из контейнера активного проекта.
    private ProjectContainer Proj => Projects.Active
        ?? throw new InvalidOperationException("Проект не выбран");

    private AgentSupervisor Supervisor => Proj.Supervisor;

    private AgentFileService Files => Proj.Files;

    private IAgentStore Store => Proj.Agents;

    private TodoService Todos => Proj.Todos;
    [Parameter] public string AgentId { get; set; } = "";

    [SupplyParameterFromQuery(Name = "evidence")] private string? EvidenceKey { get; set; }
    private EfficiencyPoint? _target;
    private Guid _targetSession;
    private bool _jumpPending;

    private bool TargetCurrent() => session is not null && _target is not null &&
        _targetSession == session.EfficiencySession && Projects.Active?.Supervisor.FindSession(session.Agent.Id) == session &&
        session.EfficiencySnapshot().Contains(_target);

    private void ShowEvidence(EfficiencyPoint target)
    {
        _targetSession = session?.EfficiencySession ?? Guid.Empty;
        _target = target;
        if (TargetCurrent()) _jumpPending = true;
        else _target = null;
    }

    protected override void OnParametersSet()
    {
        _target = null;

        // COMPOSER_STATE: смена агента → выгрести старый драфт и перечитать
        // состояние композера нового с сервера. При SPA-переходе экземпляр
        // компонента переиспользуется (на странице нет @key), поэтому in-memory
        // драфт/вложения жили между чатами — первопричина бага #100. Проект не
        // выбран — откладываем (перечитаем на следующей смене параметров).
        if (_loadedAgentId != AgentId && Projects.Active is not null)
        {
            var prev = _loadedAgentId;
            _loadedAgentId = AgentId;
            ReloadComposer(prev);
        }

        if (session is null || EvidenceKey is not { Length: > 0 and < 90 }) return;
        var target = session.EfficiencySnapshot().Points.FirstOrDefault(point =>
            AgentEfficiencyPanel.Key(session, point) == EvidenceKey);
        if (target is not null) ShowEvidence(target);
    }

    /// <summary>
    /// COMPOSER_STATE: выгрести драфт ПРЕДЫДУЩЕГО агента (неуспевший при троттлинге
    /// ввод), затем перечитать состояние композера ТЕКУЩЕГО агента с сервера
    /// (источник истины). Вызывается на первом рендере и при каждой смене агента.
    /// </summary>
    private void ReloadComposer(string? prevAgentId)
    {
        // Выгрести старый драфт БЕЗУСЛОВНО: SaveDraft чистит файл при пустом
        // тексте — иначе очищенное в троттлинг-окне поле воскресло бы как
        // старый draft.txt при следующем открытии.
        if (prevAgentId is not null)
        {
            Drafts.SaveDraft(prevAgentId, draft);
        }

        // TTL-чистка сирот ПЕРВОЙ (протухшие отложенные + .part/.tmp-остатки краша) —
        // затем читаем чистое состояние, чтобы чипы не показывали уже выметенное.
        Drafts.CleanupStale(AgentId, AgentDraftStore.DefaultTtl);
        draft = Drafts.LoadDraft(AgentId) ?? "";
        pendingAttachments.Clear();
        pendingAttachments.AddRange(Drafts.LoadPending(AgentId));
        uploads = 0; // счётчик от загрузки ПРЕДЫДУЩЕГО агента — сброс при смене
        _lastDraftSave = DateTime.UtcNow; // только что загруженный драфт не пересохранять
        // высоту поля пересчитать всегда: при смене агента textarea могла остаться
        // распушенной от предыдущего драфта (autoGrow ставит height инлайн-стилем,
        // Blazor его не сбрасывает) — и пустой драфт должен сжаться, и полный разрастись.
        _autoGrowPending = true;
    }

    private AgentSession? session;
    private string draft = "";
    private IReadOnlyList<AgentEvent> recentEvents = [];

    /// <summary>Драфт восстановлен и ждёт отрисовки — после рендера подгоняем высоту textarea.</summary>
    private bool _autoGrowPending;

    // MULTIMODAL (волна 2): прикреплённые (ещё не отправленные) картинки.
    private readonly List<ChatAttachment> pendingAttachments = [];

    // Состояние загрузки вложений (#101): счётчик идущих пакетов paste/drag&drop
    // и 📎. >0 — отправка заблокирована (SendDisabled), спиннер виден. Счётчик,
    // не булево — корректен при перекрывающихся пакетах. Сбрасывается при смене
    // агента (ReloadComposer); сигналы из JS — OnUploadState (гард по agentId).
    private int uploads;

    // MULTIMODAL: Ctrl+V — файл/картинка из буфера в вложения. Перехватывает JS
    // (chatPaste.attach в scroll.js): Blazor-события не несут буфер обмена,
    // файл грузится на сервер HTTP-запросом, в OnUploadedFile ([JSInvokable])
    // приходят метаданные (путь/MIME/размер/имя).
    private ElementReference _pasteInput;
    private DotNetObjectReference<AgentChat>? _selfRef;
    private ElementReference _pasteAttachedTo;

    // Оконная история (волна D): ссылка на ChatHistory, чтобы RepeatPanel мог
    // центрировать окно на сообщении перед подсветкой (flashMessage по id не
    // найдёт сообщение вне текущего ~20-сообщенческого окна).
    private ChatHistory? _chatHistory;

    // Файлы агента (UI_PLAN §B4).
    private string? filesRoot;
    private IReadOnlyList<string> fileList = [];
    private string? openFileContent;

    // Кнопка-группа «Чат» и панели (открытость управляется меню; ручное
    // переключение <details> допустимо — поле синхронизируется само).
    private bool chatMenuOpen;
    private bool repeatsOpen;
    private bool filesOpen;
    private bool eventsOpen;
    private bool serverMenuOpen;
    private bool samplerMenuOpen;

    /// <summary>Профиль сервера для цепочки семплера: голова эффективного приоритета.</summary>
    private ModelProfile? ChatChainServer()
    {
        if (session is null) return null;
        var pref = Supervisor.EffectiveServerPreference(session);
        if (pref is null) return null;
        foreach (var id in pref)
        {
            var ep = Slots.Endpoints.FirstOrDefault(e => e.Id == id);
            if (ep is not null) return Slots.ModelProfiles.Find(ep);
        }
        return null;
    }

    private Task OnSamplingOverrideChanged(AgentSamplingOverride? o)
    {
        if (session is null) return Task.CompletedTask;
        Supervisor.SetSamplingOverride(session.Agent.Id, o);
        return Task.CompletedTask;
    }
    private bool turnsOpen;

    // Замок скролла чата (CHAT_VISUALS волна 1): 🔒 — клиентский pin-скролл
    // (chatPin в scroll.js) тянет чат к концу на рост контента, пока
    // пользователь у низа; 🔓 — чат сам не двигается. Состояние — per-agent
    // в localStorage (тот же паттерн, что у драфта ввода).
    private bool chatLocked = true;
    private bool contextOpen;

    /// <summary>Панель инспекции системного промпта (SHELF_PROMPT): ручная +
    /// процедурная части и список тулз — что реально видит модель на ходе.</summary>
    private bool promptOpen;

    /// <summary>Привязан ли pin-скролл (chatPin) к живому #chat-log. Элемент
    /// существует только при найденной сессии: если агент появился позже
    /// (ещё поднимался / убит и снова найден), pin переприцепляется.</summary>
    private bool _pinAttached;

    // CHAT_VISUALS волна 4: профайлер чата — «чат тормозит, что именно».
    // Браузерная сторона (DOM-узлы скроллера, longtasks) — из chatProfiler.stats
    // (scroll.js); серверная (Hub-события, время рендера) — NoteRender в
    // RefreshAsync и в AgentStream (через OnRender).
    private bool profilerOpen;
    private int _hubEvents;
    private long _lastRenderMs;
    private long _maxRenderMs;
    private ProfilerStats? _profilerStats;

    private sealed record ProfilerStats(int DomNodes, int Longtasks, long LongtaskMs);

    private async Task ToggleProfiler()
    {
        profilerOpen = !profilerOpen;
        if (!profilerOpen)
        {
            return;
        }

        try
        {
            _profilerStats = await JS.InvokeAsync<ProfilerStats>("chatProfiler.stats", "chat-log");
        }
        catch
        {
            // JS недоступен — панель покажет серверную половину счётчиков
        }
    }

    private string LockKey => WorkspaceStorageKeys.ChatLock(AgentId);

    /// <summary>
    /// CHAT_VISUALS волна 1: базовая линия анимации появления. Сообщения с
    /// id &gt; базовой линии получают класс <c>msg-enter</c> (слайд-ин снизу);
    /// класс НЕ снимается на ре-рендерах — анимация играет один раз на
    /// вставку узла, Hub-тики её не обрывают. Линия = max id разговора на
    /// момент инициализации/смены сессии: при открытии чата ничего не
    /// анимируется, при смене агента анимируется только новое.
    /// </summary>
    private int _animateBaseline = -1;

    private static int MaxConversationId(AgentSession? session)
    {
        var conversation = session?.ConversationSnapshot();
        return conversation is null || conversation.Count == 0 ? 0 : conversation.Max(m => m.Id);
    }

    // Память агента (слои L1/L2/L3) и компакция контекста.
    private bool memoryOpen;
    private AgentLayers? layers;

    // TODO-панель (AGENT_TODO.md): открытость. Мутации и ввод — в AgentTodoPanel
    // (аудит: разрез бог-страницы); перерисовка — Hub.Changed → OnChanged.
    private bool todoOpen;

    /// <summary>Бейдж кнопки тулбара: « 2/5» (пусто — плана нет).</summary>
    private string TodoBadge
    {
        get
        {
            if (session is null)
            {
                return "";
            }

            var todo = Todos.Get(session.Agent.Id);
            return todo is { Items.Count: > 0 } ? $" {todo.DoneCount}/{todo.Items.Count}" : "";
        }
    }

    private void ToggleTodoPanel() => todoOpen = !todoOpen;

    private void CloseTodoPanel() => todoOpen = false;

    // Хирургия истории (QP: правка/откат/реролл): состояние инлайн-редактора.
    private int? editingId;
    private string editContent = "";
    private string editReasoning = "";

    // CHAT_STYLE_EDGES (волна 3) + HIDE_TOOLS: личные настройки отображения
    // (localStorage, UiPrefs — тот же ключ, что у /workspace и Settings).
    // Хранится весь объект, а не отдельные поля: тоггл «скрыть инструменты»
    // в тулбаре пишет его обратно целиком, не сбрасывая остальные настройки.
    private UiPrefs.Prefs _prefs = new();
    private bool ShowSignatures => _prefs.ShowSignatures;
    private bool hideToolMessages => _prefs.HideToolMessages;
    // Адаптивный троттлинг стрима чата (волна «троттлинг-диапазон»): диапазон из
    // UiPrefs, AgentStream плавает интервалом реpaint'а внутри него по EMA рендера.
    private int chatStreamThrottleMin => _prefs.ChatStreamThrottleMin;
    private int chatStreamThrottleMax => _prefs.ChatStreamThrottleMax;

    // Статусная строка: отчёты о действиях (скопировано/сохранено).
    private string statusText = "";

    // Драфт ввода + отложенные вложения: серверное хранение (COMPOSER_STATE.md,
    // паттерн QP DraftKeeper). Сервер — источник истины, UI — тонкая проекция,
    // перечитываемая при смене агента (экземпляр компонента переиспользуется).
    // Троттлинг сейва — не чаще раза в интервал.
    private static readonly TimeSpan DraftSaveInterval = TimeSpan.FromSeconds(2);
    private DateTime _lastDraftSave = DateTime.MinValue;
    private AgentDraftStore? _drafts;
    private string? _loadedAgentId;

    private AgentDraftStore Drafts => _drafts ??= new AgentDraftStore(Store);

    // Метка времени ошибки хода для статусной строки (« (12:33)»).
    private string ErrorTimeSuffix =>
        session?.LastErrorAt is { } at ? $" ({at:HH:mm})" : "";

    // Очередь сообщений (DIRECTOR_PROTOCOL §3): сообщение, отправленное во
    // время генерации, падает в inbox и обрабатывается СЛЕДУЮЩИМ ходом
    // (wake-цикл крутит ходы, пока inbox непустой; DrainInbox сливает его на
    // входе хода). Отправка разрешена и на генерации — юзер ставит сообщения
    // в очередь, не прерывая ход. Заблокирована только загрузка вложений
    // (#101): иначе текст уходит без файла.
    private bool SendDisabled => uploads > 0;

    private string SendTitle => uploads > 0
        ? "Загружаются вложения… — дождитесь окончания загрузки."
        : session is { Running: true }
            ? "Агент генерирует — сообщение встанет в очередь и будет обработано при ближайшей возможности (ход прерывать не нужно)."
            : "Отправить сообщение агенту (Enter). Сообщение попадёт в inbox и разбудит агента — будет обработано на ближайшем ходе.";

    protected override void OnInitialized()
    {
        session = FindSession();
        _animateBaseline = MaxConversationId(session);
        if (session is not null)
        {
            recentEvents = Hub.RecentEvents(session.Agent.Id);
            filesRoot = Files.ResolveRoot(session.Agent.Id);
            fileList = Files.List(session.Agent.Id);
        }

        Hub.Changed += OnChanged;
        Slots.EnabledChanged += OnEnabledChanged;
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (_jumpPending)
        {
            _jumpPending = false;
            if (TargetCurrent())
            {
                try { await JS.InvokeVoidAsync("flashMessage", "efficiency-source"); }
                catch (JSDisconnectedException) { }
            }
        }
        // MULTIMODAL: Ctrl+V — paste-обработчик на поле ввода. Элемент может
        // быть пересоздан (session null↔не null) — вешаем на новый.
        await AttachPasteAsync();

        // T-13: восстановление позиции скролла при первой загрузке. Но если
        // пришли с целью диагностики (выше _jumpPending уже отфлешен к цели) —
        // НЕ восстанавливаем старую позицию: она затрёт прыжок к цели.
        if (firstRender && !TargetCurrent())
        {
            await RestoreScrollPosition();
        }

        if (!firstRender)
        {
            // Драфт отрисован — высота поля подогнана под контент.
            if (_autoGrowPending)
            {
                _autoGrowPending = false;
                try
                {
                    await JS.InvokeVoidAsync("autoGrowAll", "[data-autogrow]");
                }
                catch
                {
                    // автовысота — best-effort
                }
            }

            // CHAT_VISUALS волна 1: #chat-log существует только при найденной
            // сессии — если она появилась позже (агент ещё поднимался, убит и
            // снова найден), переприцепляем pin-скролл. Attach идемпотентен.
            if (session is null)
            {
                _pinAttached = false;
            }
            else if (!_pinAttached)
            {
                _pinAttached = true;
                try
                {
                    await JS.InvokeVoidAsync("chatPin.attach", "chat-log", chatLocked);
                }
                catch (JSDisconnectedException)
                {
                    // circuit мёртв — скролл не критичен
                }
            }

            return;
        }

        // Драфт + отложенные вложения уже загружены в OnParametersSet
        // (ReloadComposer) — сервер источник истины (COMPOSER_STATE.md).

        // CHAT_STYLE_EDGES (волна 3) + HIDE_TOOLS: личные настройки (localStorage).
        // Недоступен — дефолты (подписи вкл, инструменты видны).
        try
        {
            var prefsJson = await JS.InvokeAsync<string?>("getItem", UiPrefs.StorageKey);
            _prefs = UiPrefs.Parse(prefsJson);
        }
        catch
        {
            // best-effort
        }

        // Замок скролла: восстанови состояние этого чата. Дефолт — закрыт
        // («0» в хранилище = открыт). Недоступен — дефолт.
        try
        {
            var lockVal = await JS.InvokeAsync<string?>("getItem", LockKey);
            chatLocked = lockVal != "0";
        }
        catch
        {
            // best-effort
        }

        StateHasChanged();

        // Открыть историю с конца (QP: полная пересборка → force, независимо
        // от позиции пользователя) + attach pin-скролла и longtask-наблюдателя.
        // Всё best-effort: при разрыве circuit (закрытие вкладки посреди
        // рендера) JS-вызовы бросают JSDisconnectedException — ронять circuit
        // из-за косметики скролла нельзя.
        try
        {
            if (!TargetCurrent()) await JS.InvokeVoidAsync("scrollToBottom", "chat-log");

            // CHAT_VISUALS волна 1: pin-скролл на клиенте (chatPin в scroll.js) —
            // сервер сообщает только состояние замка (follow). Элемент #chat-log
            // существует только при найденной сессии — без неё attach no-op,
            // флаг остаётся false и pin переприцепляется при появлении сессии.
            await JS.InvokeVoidAsync("chatPin.attach", "chat-log", chatLocked);
            _pinAttached = session is not null;

            // CHAT_VISUALS волна 4: longtask-наблюдатель профайлера — один раз на окно.
            await JS.InvokeVoidAsync("chatProfiler.start");
        }
        catch (JSDisconnectedException)
        {
            // circuit мёртв — скролл/наблюдатель не критичны
        }
    }

}
