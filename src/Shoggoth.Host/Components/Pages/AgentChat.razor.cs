using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;
using Shoggoth.Core.Agents;
using Shoggoth.Core.Background;
using Shoggoth.Core.Board;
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

    // Замок скролла чата (scroll.js): 🔒 — чат перемещается вниз на каждом
    // НОВОМ сообщении; 🔓 — свободный скролл, авто-перемещений нет.
    // Per-agent в localStorage (тот же паттерн, что у драфта ввода).
    private bool chatLocked = true;
    private bool contextOpen;

    private string LockKey => WorkspaceStorageKeys.ChatLock(AgentId);

    /// <summary>
    // Базовая линия для детекта нового сообщения: число сообщений последнего
    // отрисованного разговора. Замок скроллит вниз только при росте этого
    // числа — не на каждый Hub-событие (тики стрима, inbox, смена состояния
    // чат двигать не должны). -1 — ещё не инициализирована (первый рендер).
    /// </summary>
    private int _lastMessageCount = -1;

    /// <summary>
    /// Id сообщений, уже отрисованных хотя бы раз (T-4): анимация появления
    /// (<c>msg-enter</c>) вешается только на НОВЫЕ — иначе CSS-анимация
    /// проигрывалась бы на каждом MessageView при каждой перерисовке (тики
    /// стрима, Hub-события) и весь чат мигал при новом сообщении.
    /// </summary>
    private readonly HashSet<int> _seenMessageIds = [];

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

    // UI-поглощение ввода (DIRECTOR_PROTOCOL, волна 5): отправка гасится на
    // генерации (Running) — юзер не отправляет посреди хода. Инпут остаётся
    // активным (черновик персистится, «думать перед отправкой»); состояние
    // Waiting отправку разрешает (ход ещё не идёт). Выход из поглощения —
    // отмена хода (CancelTurn). Бэкенд-очередь (волна 1) для агент-агент
    // сообщений не трогается.
    private bool SendDisabled => uploads > 0 || session is null || session.Running || Supervisor.SelectionFor(session).Blocked;

    private string SendTitle => session is not null && Supervisor.SelectionFor(session).Blocked
        ? ServerSelection.Hint
        : uploads > 0
        ? "Загружаются вложения… — дождитесь окончания загрузки."
        : SendDisabled
            ? "Агент генерирует — отправка заблокирована на время хода. Черновик сохранится; дождитесь конца хода или отмените его."
            : "Отправить сообщение агенту (Enter). Сообщение попадёт в inbox и разбудит агента — будет обработано на ближайшем ходе.";

    protected override void OnInitialized()
    {
        session = FindSession();
        if (session is not null)
        {
            recentEvents = Hub.RecentEvents(session.Agent.Id);
            filesRoot = Files.ResolveRoot(session.Agent.Id);
            fileList = Files.List(session.Agent.Id);
        }

        Hub.Changed += OnChanged;
        Hub.StreamChanged += OnStreamChanged;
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

        // T-13: восстановление позиции скролла при первой загрузке.
        if (firstRender)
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

        // Базовая линия детекта нового сообщения: текущее число сообщений.
        // Первый рендер замок не двигает — стартовая позиция и так задаётся
        // force-скроллом ниже.
        _lastMessageCount = session?.ConversationSnapshot().Count ?? -1;

        StateHasChanged();

        // Открыть историю с конца (QP: полная пересборка → force, независимо
        // от позиции пользователя).
        if (!TargetCurrent()) await JS.InvokeVoidAsync("scrollToBottom", "chat-log");
    }

}
