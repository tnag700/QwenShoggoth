using Shoggoth.Core.Agents;
using Shoggoth.Core.Board;
using Shoggoth.Core.Events;
using Shoggoth.Core.Projects;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.Todo;

namespace Shoggoth.Host;

/// <summary>
/// Тулз, исполняющийся прямо сейчас (TOOL_VISIBILITY волна 3): имя, аргументы,
/// живой вывод (чанки ToolOutputEvent) и момент старта (таймер UI).
/// </summary>
public sealed record LiveTool(string Name, string? ArgumentsJson, string Output, DateTimeOffset StartedAt);

/// <summary>
/// Живая скорость генерации (счётчик символов/с в чате): честная метрика —
/// символы за скользящее окно (RateWindow в LiveHub), без оценок. Токены
/// сервер называет только в Final-чанке, поэтому в реальном времени их
/// нет — считаем символы, которые реально прилетели.
/// </summary>
public sealed record LiveRate(double CharsPerSecond, long CharsInWindow);

/// <summary>
/// Хаб live-обновлений UI (DESIGN.md §10): агрегирует события канбана, супервайзера
/// и ходов агентов; компоненты подписываются на <see cref="Changed"/> и перерисовываются
/// (InvokeAsync(StateHasChanged) — события приходят из фоновых потоков wake-цикла).
/// </summary>
public sealed class LiveHub : IDisposable
{
    private const int RecentEventsCap = 50;

    private readonly object _gate = new();
    private readonly Dictionary<AgentId, List<AgentEvent>> _recent = new();
    private readonly Dictionary<AgentId, StreamState> _streams = new();
    private bool _disposed;
    private readonly ProjectRegistry? _projects;
    private readonly TimeProvider _clock = TimeProvider.System;
    private ProjectContainer? _attachedProject;
    public event Action<ProjectContainer>? CanvasChanged;
    private AgentSupervisor? _supervisor;
    private KanbanService? _kanban;
    private TodoService? _todos;

    public event Action? Changed;

    /// <summary>Пришёл фрагмент стрима (токен/размышление) — для живого чата.</summary>
    public event Action<AgentId>? StreamChanged;

    /// <summary>Троттлинг живого стрима: не чаще раза в 100 мс на агента.</summary>
    private static readonly TimeSpan StreamThrottle = TimeSpan.FromMilliseconds(100);

    private sealed class StreamState
    {
        public CanvasRefresh? Notifications;
        public System.Text.StringBuilder Content { get; } = new();
        public System.Text.StringBuilder Reasoning { get; } = new();

        // ── Живой тулз (TOOL_VISIBILITY волна 3) ─────────────────────────────
        // Ставится на ToolCallStarted, снимается на ToolCallFinished; живёт
        // в буфере хода: чистится вместе с ним на завершении хода (W3-1).

        public string? CurrentToolName { get; set; }
        public string? CurrentToolArgs { get; set; }

        /// <summary>Живой вывод текущего тулза (чанки ToolOutputEvent).</summary>
        public System.Text.StringBuilder ToolOutput { get; } = new();

        /// <summary>Момент старта текущего тулза (таймер UI).</summary>
        public DateTimeOffset? ToolStartedAt { get; set; }

        /// <summary>
        /// Скользящее окно счётчика символов/с: сэмплы (момент, символов) на
        /// каждый фрагмент генерации, обрезаются до RateWindow (см.
        /// GetGenerationRate). Чистится вместе с буфером на коммите сообщения.
        /// </summary>
        public List<(DateTimeOffset At, int Chars)> RateSamples { get; } = [];
    }

    /// <summary>
    /// Прямой конструктор (тесты): фиксированный набор сервисов без реестра.
    /// </summary>
    public LiveHub(AgentSupervisor supervisor, KanbanService kanban, TodoService todos, TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
        Attach(supervisor, kanban, todos);
    }

    /// <summary>
    /// Продакшен-конструктор (PROJECTS.md, волна 2): подписки следуют за
    /// АКТИВНЫМ проектом — переключение переподписывает хаб и сбрасывает
    /// буферы (события/стримы старого проекта больше не нужны).
    /// </summary>
    public LiveHub(ProjectRegistry projects)
    {
        _projects = projects;
        projects.ActiveChanged += OnActiveChanged;
        Attach(projects.Active);
    }

    private void OnActiveChanged()
    {
        lock (_gate)
        {
            Attach(_projects?.Active);
        }

        RaiseChanged();
    }

    private void Attach(ProjectContainer? container)
    {
        lock (_gate)
        {
            _attachedProject = container;
            Attach(container?.Supervisor, container?.Kanban, container?.Todos);

            // Смена проекта: буферы старого проекта чистим (id агентов
            // глобально уникальны, но копить их вечно — память).
            _recent.Clear();
            foreach (var state in _streams.Values) state.Notifications?.Dispose();
            _streams.Clear();
        }
    }

    private void Attach(AgentSupervisor? supervisor, KanbanService? kanban, TodoService? todos)
    {
        Detach();
        _supervisor = supervisor;
        _kanban = kanban;
        _todos = todos;
        if (supervisor is null || kanban is null || todos is null)
        {
            return;
        }

        supervisor.OnAgentEvent += OnAgentEvent;
        supervisor.SessionsChanged += OnSessionsChanged;
        supervisor.SlotQueueChanged += RaiseChanged;
        supervisor.TurnEnded += OnTurnEnded;
        supervisor.CompactionChanged += OnCompactionChanged;
        // Хирургия истории (правка/откат/реролл): страницы перерисовываются —
        // /workspace держит кэш списка сообщений, без события старый разговор
        // висел бы до перезагрузки страницы.
        supervisor.HistoryChanged += OnHistoryChanged;
        kanban.Changed += RaiseChanged;
        // TODO-план агента изменился (тулза или правка человека) — страницы
        // перерисовываются и перечитывают план (AGENT_TODO.md).
        todos.Changed += OnTodoChanged;
    }

    private void Detach()
    {
        if (_supervisor is not null)
        {
            _supervisor.OnAgentEvent -= OnAgentEvent;
            _supervisor.SessionsChanged -= OnSessionsChanged;
            _supervisor.SlotQueueChanged -= RaiseChanged;
            _supervisor.TurnEnded -= OnTurnEnded;
            _supervisor.CompactionChanged -= OnCompactionChanged;
            _supervisor.HistoryChanged -= OnHistoryChanged;
        }

        if (_kanban is not null)
        {
            _kanban.Changed -= RaiseChanged;
        }

        if (_todos is not null)
        {
            _todos.Changed -= OnTodoChanged;
        }
    }

    private void OnTodoChanged(AgentId agentId) => RaiseChanged();

    /// <summary>
    /// Компакция контекста: старт/превью/конец — страницы перерисовываются
    /// (панель «сжатие…», баннер «история сжата»). Троттлинг превью — на
    /// стороне супервайзера (~100 мс), здесь только ретрансляция.
    /// </summary>
    private void OnCompactionChanged(AgentId agentId) => RaiseChanged();

    /// <summary>
    /// Хирургия истории (правка/откат/реролл): страницы перерисовываются —
    /// кэш сообщений (/workspace) обновляется без перезагрузки страницы.
    /// </summary>
    private void OnHistoryChanged(AgentId agentId) => RaiseChanged();

    private void OnTurnEnded(AgentId agentId)
    {
        // W3-1: ход завершился любым исходом — чистим live-буфер. Ход, упавший
        // с исключением или отменённый, не эмитит AgentDone/Error, и буфер иначе
        // прилипал бы к UI и дописывался следующим ходом.
        ClearStream(agentId);
        RaiseChanged();
    }

    private void OnSessionsChanged()
    {
        PruneDeadAgents();
        RaiseChanged();
    }

    /// <summary>
    /// Убрать буферы агентов, которых больше нет в сессиях (убиты): иначе
    /// _recent/_streams растут всю жизнь процесса.
    /// </summary>
    private void PruneDeadAgents()
    {
        lock (_gate)
        {
            var alive = new HashSet<AgentId>(
                (_supervisor?.Sessions ?? []).Select(s => s.Agent.Id));

            foreach (var key in _recent.Keys.ToList())
            {
                if (!alive.Contains(key))
                {
                    _recent.Remove(key);
                }
            }

            foreach (var key in _streams.Keys.ToList())
            {
                if (!alive.Contains(key))
                {
                    _streams[key].Notifications?.Dispose();
                    _streams.Remove(key);
                }
            }
        }
    }

    private void OnAgentEvent(AgentId agentId, AgentEvent agentEvent)
    {
        // Расход на генерацию слишком шумный для ленты — суммарное видно в списке.
        if (agentEvent is TokenUsageEvent)
        {
            return;
        }

        // Живой стрим: токены и размышления копятся в буфер хода (UI_PLAN §A3).
        switch (agentEvent)
        {
            case TokenEvent token:
                AppendStream(agentId, token.Text, reasoning: false);
                break;
            case ReasoningEvent reasoning:
                AppendStream(agentId, reasoning.Text, reasoning: true);
                break;
            case ToolCallStartedEvent started:
                // Живой статус тулза (паттерн QP TurnViewViewModel.OnToolStarted:
                // пузырёк «выполняется...» с момента старта). Волна 3: имя +
                // аргументы + момент старта (таймер) — данные уже в событии.
                SetCurrentTool(agentId, started.Name, started.ArgumentsJson);
                break;
            case ToolOutputEvent output:
                // Живая консоль (волна 3): чанки вывода текущего тулза.
                AppendToolOutput(agentId, output.Chunk);
                break;
            case ToolCallFinishedEvent:
                ClearCurrentTool(agentId);
                break;
            case AssistantMessageEvent:
                // Сообщение закоммичено в разговор (AgentLoop добавляет его в
                // историю ДО эмита события) — UI отрисует его из ConversationSnapshot.
                // Текстовый буфер очищаем: иначе текст следующей итерации дописался
                // бы к уже показанному, и все «публичные ответы» хода склеились бы
                // в один живой пузырёк. Состояние живого тулза не трогаем (тулз
                // ещё не стартовал — ToolCallStarted придёт после этого события).
                ClearStreamText(agentId);
                break;
            case AgentDoneEvent or AgentErrorEvent:
                // Ход закончился: буфер очищается — финал уже в истории разговора.
                ClearStream(agentId);
                break;
        }

        lock (_gate)
        {
            // Токены/размышления в ленту событий не кладём — они живут в стриме.
            // Чанки живого вывода тулза (волна 3) — тем более: кольцо на 50
            // событий заполнилось бы одним болтливым shell-вызовом.
            if (agentEvent is TokenEvent or ReasoningEvent or ToolOutputEvent)
            {
                return;
            }

            if (!_recent.TryGetValue(agentId, out var list))
            {
                _recent[agentId] = list = [];
            }

            list.Add(agentEvent);
            if (list.Count > RecentEventsCap)
            {
                list.RemoveAt(0);
            }
        }

        RaiseChanged();
    }

    private void AppendStream(AgentId agentId, string text, bool reasoning)
    {
        CanvasRefresh notifications;
        lock (_gate)
        {
            if (_disposed) return;
            var state = GetOrCreateStream(agentId);

            // Счётчик символов/с: сэмпл на каждый фрагмент + обрезка окна.
            state.RateSamples.Add((DateTimeOffset.UtcNow, text.Length));
            TrimRateSamples(state);
            (reasoning ? state.Reasoning : state.Content).Append(text);

            notifications = Notifications(agentId, state);
        }

        notifications.Request();
    }

    /// <summary>
    /// Чанк живого вывода тулза (TOOL_VISIBILITY волна 3): копится в буфере
    /// хода, перерисовка — под тем же троттлингом, что и токен-стрим.
    /// </summary>
    private void AppendToolOutput(AgentId agentId, string chunk)
    {
        CanvasRefresh notifications;
        lock (_gate)
        {
            if (_disposed) return;
            var state = GetOrCreateStream(agentId);
            state.ToolOutput.Append(chunk);

            notifications = Notifications(agentId, state);
        }

        notifications.Request();
    }

    private StreamState GetOrCreateStream(AgentId agentId)
    {
        if (!_streams.TryGetValue(agentId, out var state) || state is null)
        {
            state = new StreamState();
            _streams[agentId] = state;
        }

        return state;
    }

    private CanvasRefresh Notifications(AgentId id, StreamState state)
    {
        if (state.Notifications is not null) return state.Notifications;
        CanvasRefresh? source = null;
        var owner = _attachedProject;
        source = new CanvasRefresh(StreamThrottle, () =>
        {
            lock (_gate)
            {
                if (_disposed || _streams.GetValueOrDefault(id)?.Notifications != source) return;
            }
            SafeEvents.Invoke(StreamChanged, id);
            if (owner is not null) SafeEvents.Invoke(CanvasChanged, owner);
        }, _clock);
        return state.Notifications = source;
    }

    private void ClearStream(AgentId agentId)
    {
        lock (_gate)
        {
            if (_streams.Remove(agentId, out var state)) state.Notifications?.Dispose();
        }
    }

    /// <summary>
    /// Очистка текстовых буферов (контент + размышления) БЕЗ снятия состояния
    /// живого тулза. Вызывается на AssistantMessageEvent: текст сообщения переехал
    /// из живого пузырка в историю разговора, следующая итерация начинает буфер
    /// заново. Состояние тулза намеренно не трогаем — этот случай для него ещё
    /// не наступил (тулз стартует после коммита сообщения).
    /// </summary>
    private void ClearStreamText(AgentId agentId)
    {
        lock (_gate)
        {
            if (_streams.TryGetValue(agentId, out var state) && state is not null)
            {
                // Лимит уведомлений относится к агенту и сохраняется при смене итерации.
                state.Content.Clear();
                state.Reasoning.Clear();

                // Новый сегмент генерации — окно скорости начинается заново.
                state.RateSamples.Clear();
            }
        }
    }

    /// <summary>
    /// Пометить тулз исполняющимся: имя + аргументы + момент старта (таймер),
    /// живой вывод обнуляется (предыдущий тулз уже отчитался). Буфер хода мог
    /// не существовать (тулз без предшествующего текста) — создаём.
    /// Отдельного StreamChanged не эмитим: OnAgentEvent в любом случае
    /// поднимает Changed (перерисовка страниц уже есть).
    /// </summary>
    private void SetCurrentTool(AgentId agentId, string toolName, string? argumentsJson)
    {
        lock (_gate)
        {
            var state = GetOrCreateStream(agentId);
            state.CurrentToolName = toolName;
            state.CurrentToolArgs = argumentsJson;
            state.ToolOutput.Clear();
            state.ToolStartedAt = DateTimeOffset.UtcNow;
        }
    }

    private void ClearCurrentTool(AgentId agentId)
    {
        lock (_gate)
        {
            if (_streams.TryGetValue(agentId, out var state) && state is not null)
            {
                state.CurrentToolName = null;
                state.CurrentToolArgs = null;
                state.ToolOutput.Clear();
                state.ToolStartedAt = null;
            }
        }
    }

    /// <summary>
    /// Тулз, исполняющийся прямо сейчас в живом ходе агента (null — тулз не
    /// исполняется): имя, аргументы, живой вывод, момент старта. Живой статус
    /// в чате — терминальный пузырёк «→ имя … выполняется».
    /// </summary>
    public LiveTool? GetCurrentTool(AgentId agentId)
    {
        lock (_gate)
        {
            if (!_streams.TryGetValue(agentId, out var state)
                || state?.CurrentToolName is not { } name)
            {
                return null;
            }

            return new LiveTool(
                name,
                state.CurrentToolArgs,
                state.ToolOutput.ToString(),
                state.ToolStartedAt ?? DateTimeOffset.UtcNow);
        }
    }

    /// <summary>
    /// Живой стрим текущего хода агента (null — ход не идёт / только что закончился).
    /// </summary>
    public (string Content, string Reasoning)? GetStream(AgentId agentId)
    {
        lock (_gate)
        {
            return _streams.TryGetValue(agentId, out var state)
                ? (state.Content.ToString(), state.Reasoning.ToString())
                : null;
        }
    }

    /// <summary>
    /// Скользящее окно счётчика символов/с: скорость считается по последним
    /// RateWindow секундам (или по всей генерации, если она короче).
    /// </summary>
    private static readonly TimeSpan RateWindow = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Обрезать сэмплы старше RateWindow. Сэмплы хронологичны — идём с начала,
    /// пока не попадём в окно; RemoveRange(0, i) — редкий и короткий сдвиг.
    /// </summary>
    private static void TrimRateSamples(StreamState state)
    {
        var cutoff = DateTimeOffset.UtcNow - RateWindow;
        var i = 0;
        while (i < state.RateSamples.Count && state.RateSamples[i].At < cutoff)
        {
            i++;
        }

        if (i > 0)
        {
            state.RateSamples.RemoveRange(0, i);
        }
    }

    /// <summary>
    /// Минимальное окно счётчика: первые сэмплы делятся на почти нулевое
    /// время — скорость взлетала бы до тысяч; до истечения окна счётчик
    /// скрыт (null).
    /// </summary>
    private static readonly TimeSpan MinRateWindow = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// Живая скорость генерации (счётчик символов/с рядом с селектором сервера
    /// в чате): честная метрика — символы за последние RateWindow секунд (или
    /// за всю генерацию, если она короче). Токены сервер называет только в
    /// Final-чанке, поэтому в реальном времени их нет — не оцениваем.
    /// Null — генерации нет (простой, исполнение тулза, ход закончился).
    /// </summary>
    public LiveRate? GetGenerationRate(AgentId agentId)
    {
        lock (_gate)
        {
            if (!_streams.TryGetValue(agentId, out var state)
                || state?.RateSamples is not { Count: > 0 } samples)
            {
                return null;
            }

            var now = DateTimeOffset.UtcNow;
            var cutoff = now - RateWindow;
            var chars = 0;
            DateTimeOffset? firstAt = null;
            foreach (var (at, len) in samples)
            {
                if (at < cutoff)
                {
                    continue; // сэмпл постарел окна (обрезка — на записи)
                }

                chars += len;
                firstAt ??= at; // сэмплы хронологичны — первый валидный самый старый
            }

            if (chars == 0 || firstAt is not { } start)
            {
                return null;
            }

            var span = (now - start).TotalSeconds;
            if (span < MinRateWindow.TotalSeconds)
            {
                return null;
            }

            return new LiveRate(chars / span, chars);
        }
    }

    /// <summary>Последние события агента (кольцевой буфер, без токенов).</summary>
    public IReadOnlyList<AgentEvent> RecentEvents(AgentId agentId)
    {
        lock (_gate)
        {
            return _recent.TryGetValue(agentId, out var list)
                ? list.ToList()
                : [];
        }
    }

    private void RaiseChanged() => Changed?.Invoke();

    /// <summary>
    /// Событие браузера (BROWSER.md §7.3): нода 🌐 появилась/исчезла/навигация —
    /// страницы перерисовываются. Вызывается из проводки Program.cs
    /// (browserHub.Changed → журнал + этот хук).
    /// </summary>
    public void NotifyBrowserChanged() => RaiseChanged();

    public void Dispose()
    {
        if (_projects is not null)
        {
            _projects.ActiveChanged -= OnActiveChanged;
        }

        lock (_gate)
        {
            _disposed = true;
            foreach (var state in _streams.Values) state.Notifications?.Dispose();
            Detach();
        }
    }
}
