using System.Runtime.CompilerServices;
using Shoggoth.Core.Agents;
using Shoggoth.Core.Board;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.Slots;
using Shoggoth.Core.Testing;
using Shoggoth.Core.Todo;
using Shoggoth.Core.Tools;
using Shoggoth.Infrastructure.Storage;
using Xunit;

namespace Shoggoth.Host.Tests;

/// <summary>
/// Живой статус тулза в буфере хода (волна 2, паттерн QP
/// TurnViewViewModel.OnToolStarted): ToolCallStarted выставляет CurrentTool,
/// ToolCallFinished/конец хода — снимают. SafeEvents.Invoke синхронен, поэтому
/// к моменту исполнения тулзы статус уже виден (порядок гарантирован).
/// </summary>
public class LiveHubTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "shoggoth_hub_" + Guid.NewGuid().ToString("N")[..8]);
    private readonly InMemoryToolRegistry _tools = new();
    private readonly ScriptedLlmClient _llm = new();
    private readonly SlotManager _slots;
    private readonly AgentSupervisor _supervisor;
    private readonly TodoService _todos;
    private readonly LiveHub _hub;
    private readonly KanbanService _kanban;

    public LiveHubTests()
    {
        var store = new JsonFileStore(_root);
        var events = new FileEventLog(store);
        var kanban = new KanbanService(new JsonTaskBoard(store), events);
        _kanban = kanban;
        _todos = new TodoService(new FileAgentStore(store), events);
        _slots = new SlotManager(
            [new ServerEndpoint { Id = "test", BaseUrl = "http://test/v1" }],
            _ => _llm);
        _supervisor = new AgentSupervisor(_tools, events, kanban, _slots);
        _supervisor.RegisterProfile(new AgentProfile
        {
            Id = "worker",
            Name = "Worker",
            SystemPrompt = "Ты — исполнитель.",
        });
        _hub = new LiveHub(_supervisor, kanban, _todos);
    }

    [Fact]
    public void TwoAgentsAndAnIterationBoundaryRespectBothRefreshIntervals()
    {
        var a = AgentId.New();
        var b = AgentId.New();
        var clock = new CanvasRefreshTests.Clock();
        var pageClock = new CanvasRefreshTests.Clock();
        using var hub = new LiveHub(_supervisor, _kanban, _todos, clock);
        var paints = new List<string>();
        var events = new List<AgentId>();
        using var page = new CanvasRefresh(TimeSpan.FromMilliseconds(250), () =>
            paints.Add($"{hub.GetStream(a)?.Content}/{hub.GetStream(b)?.Content}"), pageClock);
        hub.StreamChanged += agent => { events.Add(agent); page.Request(); };
        void Emit(AgentId id, AgentEvent e) => typeof(LiveHub)
            .GetMethod("OnAgentEvent", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(hub, [id, e]);
        Emit(a, new TokenEvent("A"));
        clock.Now = pageClock.Now = 10;
        Emit(a, new AssistantMessageEvent(new() { Role = Shoggoth.Core.Chat.ChatRole.Assistant }));
        Emit(a, new TokenEvent("next"));
        Emit(b, new TokenEvent("B"));
        Assert.Equal([a,b], events);
        clock.Tick();
        Assert.Equal([a,b,a], events);
        pageClock.Tick();
        Assert.Equal(["A/", "next/B"], paints);
        clock.Now = 110;
        Emit(a, new TokenEvent("late"));
        hub.Dispose();
        clock.Tick();
        Assert.Equal(3, events.Count);
    }

    [Fact]
    public async Task LastToolOutputIsObservableBeforeTheToolCompletes()
    {
        var tool = new PausedOutput();
        _tools.Register(tool);
        var agent = _supervisor.Spawn("worker", "Stream");
        _llm.EnqueueToolCall(tool.Definition.Name, "{}").EnqueueText("готово");
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var seen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _hub.StreamChanged += id =>
        {
            if (id == agent && _hub.GetCurrentTool(id)?.Output == "ab") seen.TrySetResult();
        };
        var turn = _supervisor.RunTurnAsync(agent, limit.Token);
        try { await seen.Task.WaitAsync(TimeSpan.FromSeconds(3)); }
        finally { tool.Resume.TrySetResult(); await turn; }
    }

    private sealed class PausedOutput : ITool
    {
        public ToolDefinition Definition { get; } = new() { Name = "paused", Description = "Stream" };
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<string> ExecuteAsync(string argumentsJson, ToolContext context, CancellationToken cancellationToken = default)
        {
            context.ReportOutput?.Invoke("a");
            context.ReportOutput?.Invoke("b");
            await Resume.Task.WaitAsync(cancellationToken);
            return "ок";
        }
    }

    [Fact]
    public async Task QueuedTurnNotifiesViewsOnEntryAndAdmission()
    {
        var id = _supervisor.Spawn("worker", "Queued");
        var gate = _slots.GetGate("test")!;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        for (var i = 0; i < gate.Capacity; i++) await gate.AcquireAsync(0, limit.Token);
        var waiting = new TaskCompletionSource<SlotWait>(TaskCreationOptions.RunContinuationsAsynchronously);
        var admitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _hub.Changed += () =>
        {
            if (_supervisor.QueueFor(id) is { } wait) waiting.TrySetResult(wait);
            else if (waiting.Task.IsCompleted) admitted.TrySetResult();
        };
        _llm.EnqueueText("готово");
        var turn = _supervisor.RunTurnAsync(id, limit.Token);
        try
        {
            var position = await waiting.Task.WaitAsync(limit.Token);
            Assert.Equal(new SlotWait("test", false, 1), position);
            Assert.Empty(_llm.Requests);
        }
        finally
        {
            for (var i = 0; i < gate.Capacity; i++) gate.Release();
        }
        await admitted.Task.WaitAsync(limit.Token);
        await turn;
        Assert.Single(_llm.Requests);
        Assert.Null(_supervisor.QueueFor(id));
    }

    [Fact]
    public async Task CurrentTool_VisibleDuringExecution_ClearedAfterTurn()
    {
        var id = _supervisor.Spawn("worker", "Worker-1");
        var probe = new ProbeTool(() => _hub.GetCurrentTool(id));
        _tools.Register(probe);
        _llm.EnqueueToolCall("probe", "{}");
        _llm.EnqueueText("готово");

        await _supervisor.RunTurnAsync(id);

        // Во время исполнения тулза живой статус виден…
        Assert.Equal("probe", probe.SeenDuringExecution?.Name);
        // …после завершения хода снят (Finished + очистка буфера хода).
        Assert.Null(_hub.GetCurrentTool(id));
    }

    [Fact]
    public async Task ToolOutput_AccumulatesDuringExecution_ClearedAfterTurn()
    {
        // Живая консоль (TOOL_VISIBILITY волна 3): чанки ReportOutput копятся
        // в живом выводе тулза; после завершения хода статус снят (результат
        // уехал в историю разговора).
        var id = _supervisor.Spawn("worker", "Worker-4");
        var probe = new StreamingProbeTool(() => _hub.GetCurrentTool(id));
        _tools.Register(probe);
        _llm.EnqueueToolCall("streaming-probe", "{}");
        _llm.EnqueueText("готово");

        await _supervisor.RunTurnAsync(id);

        Assert.Equal("строка1\nстрока2", probe.SeenDuringExecution?.Output);
        Assert.NotNull(probe.SeenDuringExecution?.StartedAt);
        Assert.Null(_hub.GetCurrentTool(id));
    }

    [Fact]
    public async Task ToolOutput_NotInRecentEvents()
    {
        // Кольцо событий (50) не должно забиваться чанками живого вывода —
        // болтливый shell-вызов вытеснил бы осмысленные события.
        var id = _supervisor.Spawn("worker", "Worker-5");
        _tools.Register(new StreamingProbeTool(() => _hub.GetCurrentTool(id)));
        _llm.EnqueueToolCall("streaming-probe", "{}");
        _llm.EnqueueText("готово");

        await _supervisor.RunTurnAsync(id);

        var recent = _hub.RecentEvents(id);
        Assert.DoesNotContain(recent, e => e is ToolOutputEvent);
        // Сам вызов в ленте виден: Started/Finished на месте.
        Assert.Contains(recent, e => e is ToolCallStartedEvent);
        Assert.Contains(recent, e => e is ToolCallFinishedEvent);
    }

    [Fact]
    public void GetCurrentTool_UnknownAgent_Null()
    {
        Assert.Null(_hub.GetCurrentTool(new AgentId("no-such-agent")));
    }

    [Fact]
    public void GetCurrentTool_BeforeAnyTurn_Null()
    {
        var id = _supervisor.Spawn("worker", "Worker-2");
        Assert.Null(_hub.GetCurrentTool(id));
    }

    [Fact]
    public async Task StreamBuffer_CommittedMessageClearsBuffer_NotAccumulatedAcrossIterations()
    {
        // Регрессия «публичные ответы склеиваются»: за ход агент делает несколько
        // итераций (текст+тулз, текст+тулз, …), и каждая коммитит assistant-
        // сообщение в разговор. Живой буфер обязан очищаться на коммите — иначе
        // весь текст хода копился бы в одном live-пузыре поверх истории.
        var id = _supervisor.Spawn("worker", "Worker-6");
        var probe = new StreamProbeTool(() => _hub.GetStream(id));
        _tools.Register(probe);
        _llm.EnqueueTextWithToolCall("первый", "stream-probe", "{}");
        _llm.EnqueueText("второй");

        await _supervisor.RunTurnAsync(id);

        // Зонд обязан был отработать (иначе проверки ниже — пустой прогон).
        Assert.NotNull(probe.SeenDuringExecution);

        // На момент исполнения тулза текст первой итерации уже в истории —
        // живой буфер пуст (иначе там висело бы «первый»).
        Assert.True(string.IsNullOrEmpty(probe.SeenDuringExecution?.Content));
        Assert.True(string.IsNullOrEmpty(probe.SeenDuringExecution?.Reasoning));

        // Текст не потерян: он в conversation-истории, а не только в буфере.
        var conversation = _supervisor.GetSession(id).ConversationSnapshot();
        Assert.Contains(conversation, m => m.Content == "первый");
        Assert.Contains(conversation, m => m.Content == "второй");

        // Ход завершён — буфер снят полностью.
        Assert.Null(_hub.GetStream(id));
    }

    [Fact]
    public void GetGenerationRate_BeforeTurn_Null()
    {
        // Счётчик символов/с: до первого хода буфера нет — скорости нет.
        var id = _supervisor.Spawn("worker", "Worker-7");
        Assert.Null(_hub.GetGenerationRate(id));
    }

    [Fact]
    public async Task GenerationRate_VisibleDuringStreaming_ClearedAfterTurn()
    {
        // Счётчик символов/с (рядом с селектором сервера в чате): при задержках
        // между чанками скорость видна во время стрима (StreamChanged срабатывает
        // после минимального окна MinRateWindow), после конца хода исчезает —
        // буфер и окно скорости чистятся вместе с ходом.
        var inner = new ScriptedLlmClient();
        inner.EnqueueText("раз", "два", "три", "четыре", "пять", "шесть", "семь", "восемь");
        var store = new JsonFileStore(Path.Combine(_root, "rate"));
        var events = new FileEventLog(store);
        var kanban = new KanbanService(new JsonTaskBoard(store), events);
        var todos = new TodoService(new FileAgentStore(store), events);
        var slots = new SlotManager(
            [new ServerEndpoint { Id = "test", BaseUrl = "http://test/v1" }],
            _ => new DelayedLlmClient(inner, TimeSpan.FromMilliseconds(60)));
        var supervisor = new AgentSupervisor(_tools, events, kanban, slots);
        supervisor.RegisterProfile(new AgentProfile
        {
            Id = "worker",
            Name = "Worker",
            SystemPrompt = "Ты — исполнитель.",
        });
        using var hub = new LiveHub(supervisor, kanban, todos);

        var id = supervisor.Spawn("worker", "Worker-rate");
        LiveRate? seen = null;
        void OnStream(AgentId agentId)
        {
            if (agentId == id)
            {
                // Первая перерисовка приходит до истечения минимального окна —
                // запоминаем первую НЕ-null скорость.
                seen ??= hub.GetGenerationRate(agentId);
            }
        }

        hub.StreamChanged += OnStream;
        try
        {
            await supervisor.RunTurnAsync(id);
        }
        finally
        {
            hub.StreamChanged -= OnStream;
        }

        var rate = seen
            ?? throw new InvalidOperationException("скорость не была видна во время стрима");
        Assert.True(rate.CharsPerSecond > 0);
        Assert.True(rate.CharsInWindow > 0);

        // Ход закончился — буфер снят, счётчик скрыт.
        Assert.Null(hub.GetGenerationRate(id));
    }

    [Fact]
    public async Task GenerationRate_NullWhileToolExecuting()
    {
        // Между сегментами генерации (исполнение тулза) счётчик скрыт: окно
        // скорости чистится на коммите assistant-сообщения — скорость
        // принадлежит текущей генерации, а не всему ходу.
        var id = _supervisor.Spawn("worker", "Worker-8");
        var probe = new RateProbeTool(() => _hub.GetGenerationRate(id));
        _tools.Register(probe);
        _llm.EnqueueTextWithToolCall("текст", "rate-probe", "{}");
        _llm.EnqueueText("готово");

        await _supervisor.RunTurnAsync(id);

        Assert.True(probe.Executed);
        Assert.Null(probe.Seen);
    }

    [Fact]
    public void TodoChanged_RaisesHubChanged()
    {
        // AGENT_TODO.md: правка плана (тулза/человек) → Changed хаба →
        // страницы перерисовываются (паттерн KanbanService.Changed).
        var id = _supervisor.Spawn("worker", "Worker-3");
        var raised = 0;
        _hub.Changed += () => raised++;

        Assert.True(_todos.Add(id, "цель один"));
        Assert.True(raised > 0);
    }

    public void Dispose()
    {
        _hub.Dispose();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, true);
        }
    }

    /// <summary>Тулза-зонд: читает живой статус хабов в момент исполнения.</summary>
    private sealed class ProbeTool : ITool
    {
        private readonly Func<LiveTool?> _readCurrentTool;

        public ProbeTool(Func<LiveTool?> readCurrentTool) => _readCurrentTool = readCurrentTool;

        public LiveTool? SeenDuringExecution { get; private set; }

        public ToolDefinition Definition { get; } = new()
        {
            Name = "probe",
            Description = "Зонд состояния во время исполнения",
        };

        public Task<string> ExecuteAsync(
            string argumentsJson,
            ToolContext context,
            CancellationToken cancellationToken = default)
        {
            SeenDuringExecution = _readCurrentTool();
            return Task.FromResult("ok");
        }
    }

    /// <summary>
    /// Тулза-зонд живого текстового буфера: читает GetStream в момент исполнения
    /// (проверка очистки буфера на коммите assistant-сообщения).
    /// </summary>
    private sealed class StreamProbeTool : ITool
    {
        private readonly Func<(string Content, string Reasoning)?> _readStream;

        public StreamProbeTool(Func<(string Content, string Reasoning)?> readStream) =>
            _readStream = readStream;

        public (string Content, string Reasoning)? SeenDuringExecution { get; private set; }

        public ToolDefinition Definition { get; } = new()
        {
            Name = "stream-probe",
            Description = "Зонд живого текстового буфера",
        };

        public Task<string> ExecuteAsync(
            string argumentsJson,
            ToolContext context,
            CancellationToken cancellationToken = default)
        {
            SeenDuringExecution = _readStream();
            return Task.FromResult("ok");
        }
    }

    /// <summary>
    /// Тулза-зонд живого вывода (TOOL_VISIBILITY волна 3): стримит чанки
    /// через ReportOutput и читает состояние хаба в момент исполнения.
    /// SafeEvents.Invoke синхронен — чанки гарантированно в буфере к моменту
    /// чтения статуса.
    /// </summary>
    private sealed class StreamingProbeTool : ITool
    {
        private readonly Func<LiveTool?> _readCurrentTool;

        public StreamingProbeTool(Func<LiveTool?> readCurrentTool) => _readCurrentTool = readCurrentTool;

        public LiveTool? SeenDuringExecution { get; private set; }

        public ToolDefinition Definition { get; } = new()
        {
            Name = "streaming-probe",
            Description = "Зонд живого вывода тулза",
        };

        public Task<string> ExecuteAsync(
            string argumentsJson,
            ToolContext context,
            CancellationToken cancellationToken = default)
        {
            context.ReportOutput?.Invoke("строка1\n");
            context.ReportOutput?.Invoke("строка2");
            SeenDuringExecution = _readCurrentTool();
            return Task.FromResult("ok");
        }
    }

    /// <summary>
    /// Тулза-зонд счётчика символов/с: читает скорость в момент исполнения
    /// (проверка сброса окна между сегментами генерации).
    /// </summary>
    private sealed class RateProbeTool : ITool
    {
        private readonly Func<LiveRate?> _readRate;

        public RateProbeTool(Func<LiveRate?> readRate) => _readRate = readRate;

        public bool Executed { get; private set; }

        public LiveRate? Seen { get; private set; }

        public ToolDefinition Definition { get; } = new()
        {
            Name = "rate-probe",
            Description = "Зонд счётчика символов/с",
        };

        public Task<string> ExecuteAsync(
            string argumentsJson,
            ToolContext context,
            CancellationToken cancellationToken = default)
        {
            Executed = true;
            Seen = _readRate();
            return Task.FromResult("ok");
        }
    }

    /// <summary>
    /// LLM-клиент с задержкой между чанками: счётчику символов/с нужно реальное
    /// время между чанками (окна MinRateWindow/RateWindow измеряются в
    /// миллисекундах/секундах), а ScriptedLlmClient выдаёт чанки мгновенно.
    /// </summary>
    private sealed class DelayedLlmClient : ILlmClient
    {
        private readonly ILlmClient _inner;
        private readonly TimeSpan _delay;

        public DelayedLlmClient(ILlmClient inner, TimeSpan delay)
        {
            _inner = inner;
            _delay = delay;
        }

        public async IAsyncEnumerable<LlmChunk> StreamAsync(
            LlmRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await foreach (var chunk in _inner.StreamAsync(request, cancellationToken))
            {
                yield return chunk;
                await Task.Delay(_delay, cancellationToken);
            }
        }
    }
}
