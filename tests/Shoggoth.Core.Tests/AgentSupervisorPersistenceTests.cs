using Shoggoth.Core.Agents;
using Shoggoth.Core.Chat;
using Shoggoth.Core.Compaction;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.Slots;
using Shoggoth.Core.Testing;
using Shoggoth.Core.Tools;
using Shoggoth.Infrastructure.Storage;
using Xunit;

namespace Shoggoth.Core.Tests;

public class AgentSupervisorPersistenceTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "shoggoth_persist_" + Guid.NewGuid().ToString("N")[..8]);
    private readonly JsonFileStore _fileStore;
    private readonly FileAgentStore _agentStore;
    private readonly FileEventLog _events;
    private readonly InMemoryToolRegistry _tools = new();
    private readonly ScriptedLlmClient _llm = new();
    private readonly SlotManager _slots;

    public AgentSupervisorPersistenceTests()
    {
        _fileStore = new JsonFileStore(_root);
        _agentStore = new FileAgentStore(_fileStore);
        _events = new FileEventLog(_fileStore);
        _slots = new SlotManager(
            [new ServerEndpoint { Id = "test", BaseUrl = "http://test/v1" }],
            _ => _llm);
    }

    private AgentSupervisor WithDirector()
    {
        var supervisor = CreateSupervisor();
        supervisor.RegisterProfile(new AgentProfile { Id = "director", Name = "Director" });
        return supervisor;
    }

    private AgentSupervisor CreateSupervisor(CompactionOptions? compaction = null)
    {
        var supervisor = new AgentSupervisor(
            _tools, _events, _slots, _agentStore, compaction);
        supervisor.RegisterProfile(new AgentProfile
        {
            Id = "worker",
            Name = "Worker",
            SystemPrompt = "Ты — исполнитель.",
        });
        return supervisor;
    }

    [Fact]
    public async Task WaitForTurnsToEnd_DoesNotReleaseProjectWhileHistoryIsBeingSaved()
    {
        var supervisor = CreateSupervisor();
        var id = supervisor.Spawn("worker", "Dev");
        var session = supervisor.GetSession(id);
        _llm.EnqueueText("first");
        var streamEnded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var proceed = new ManualResetEventSlim();
        supervisor.TurnEnded += _ =>
        {
            streamEnded.TrySetResult();
            proceed.Wait(TimeSpan.FromSeconds(10));
        };

        var turn = Task.Run(() => supervisor.RunTurnAsync(id));
        await streamEnded.Task.WaitAsync(TimeSpan.FromSeconds(5));
        bool returnedEarly;
        bool reachedIdle;
        Task wait;
        // Пока удерживаем снимок разговора, PersistHistory не сможет записать файл.
        // Idle уже выставлен, но удалять каталог в этом промежутке ещё рано.
        lock (session.ConversationGate)
        {
            proceed.Set();
            reachedIdle = SpinWait.SpinUntil(() =>
            {
                lock (session) return session.Agent.State == AgentState.Idle;
            }, TimeSpan.FromSeconds(5));
            wait = supervisor.WaitForTurnsToEndAsync(TimeSpan.FromSeconds(5));
            returnedEarly = wait.IsCompleted;
        }
        await turn;
        await wait;
        Assert.True(reachedIdle);
        Assert.False(returnedEarly);
        Assert.False(session.Running);
        Assert.Contains(_agentStore.LoadHistory(id.Value), message => message.Content == "first");
    }

    [Fact]
    public async Task FailedHistoryWrite_ReleasesSessionForAnotherTurn()
    {
        var supervisor = CreateSupervisor();
        var id = supervisor.Spawn("worker", "Dev");
        _llm.EnqueueText("first");
        var history = _agentStore.ResolveAgentPath(id.Value, "history.jsonl");
        using (File.Open(history, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            await Assert.ThrowsAnyAsync<IOException>(() => supervisor.RunTurnAsync(id));
        }

        Assert.False(supervisor.GetSession(id).Running);
        _llm.EnqueueText("second");
        Assert.Equal("second", (await supervisor.RunTurnAsync(id)).FinalText);
    }

    [Fact]
    public async Task Spawn_PersistsState()
    {
        var supervisor = CreateSupervisor();
        var id = supervisor.Spawn("worker", "Worker-1");

        var record = _agentStore.LoadState(id.Value);
        Assert.NotNull(record);
        Assert.Equal("Worker-1", record!.Name);
        Assert.Equal("worker", record.ProfileId);
        Assert.Equal(AgentState.Idle, record.State);
    }

    [Fact]
    public async Task Turn_PersistsHistoryAndState()
    {
        var supervisor = CreateSupervisor();
        var id = supervisor.Spawn("worker", "Worker-1");
        _llm.EnqueueText("Готово");

        await supervisor.RunTurnAsync(id);

        var history = _agentStore.LoadHistory(id.Value);
        Assert.True(history.Count >= 2); // system + assistant
        Assert.Equal(ChatRole.Assistant, history[^1].Role);

        var record = _agentStore.LoadState(id.Value);
        Assert.Equal(AgentState.Idle, record!.State);
        Assert.True(record.NextMessageId > 1);
    }

    [Fact]
    public async Task Turn_AppendOnly_SecondTurn_NoDuplication()
    {
        // Аудит (append-only история): конец второго хода дописывает только
        // НОВЫЙ хвост — сообщения первого хода не дублируются и не теряются.
        var supervisor = CreateSupervisor();
        var id = supervisor.Spawn("worker", "Worker-1");

        _llm.EnqueueText("первый");
        await supervisor.RunTurnAsync(id);
        var afterFirst = _agentStore.LoadHistory(id.Value).Count;

        supervisor.Send(id, "второй");
        _llm.EnqueueText("второй ответ");
        await supervisor.RunTurnAsync(id);
        var history = _agentStore.LoadHistory(id.Value);

        Assert.True(history.Count > afterFirst, "второй ход должен добавить сообщения");
        Assert.Equal(history.Count, history.Select(m => m.Id).Distinct().Count()); // нет дублей
        Assert.Single(history, m => m.Role == ChatRole.User && m.Content.Contains("второй"));
        Assert.Single(history, m => m.Role == ChatRole.Assistant && m.Content == "второй ответ");
        Assert.Contains(history, m => m.Role == ChatRole.Assistant && m.Content == "первый");
    }

    [Fact]
    public async Task Restart_ThenTurn_AppendsWithoutDuplication()
    {
        // Аудит: после рестарта HistoryPersistedCount восстанавливается из файла,
        // и следующий ход дописывает хвост — без дублей восстановленной истории.
        var supervisor = CreateSupervisor();
        var id = supervisor.Spawn("worker", "Worker-1");
        _llm.EnqueueText("первый");
        await supervisor.RunTurnAsync(id);

        var restarted = CreateSupervisor();
        restarted.RestoreSessions();

        restarted.Send(id, "второй");
        _llm.EnqueueText("второй ответ");
        await restarted.RunTurnAsync(id);

        var history = _agentStore.LoadHistory(id.Value);
        Assert.Equal(history.Count, history.Select(m => m.Id).Distinct().Count());
        Assert.Single(history, m => m.Role == ChatRole.User && m.Content.Contains("второй"));
        Assert.Contains(history, m => m.Role == ChatRole.Assistant && m.Content == "первый");
    }

    [Fact]
    public async Task Send_PersistsInbox_TurnDrainsIt()
    {
        var supervisor = CreateSupervisor();
        var id = supervisor.Spawn("worker", "Worker-1");
        supervisor.Send(id, "Сделай задачу");

        Assert.Single(_agentStore.LoadInbox(id.Value));

        _llm.EnqueueText("Готово");
        await supervisor.RunTurnAsync(id);

        Assert.Empty(_agentStore.LoadInbox(id.Value));
        var history = _agentStore.LoadHistory(id.Value);
        Assert.Contains(history,
            m => m.Role == ChatRole.User && m.Content.Contains("Сделай задачу"));
    }

    [Fact]
    public async Task RestoreSessions_YieldWaitsForInputAndResumesFromPersistedInbox()
    {
        var supervisor = WithDirector();
        var id = supervisor.Spawn("director", "Director");
        _llm.EnqueueToolCall(TerminalTools.YieldUntilMessage, "{}").EnqueueText("resumed");
        await supervisor.RunTurnAsync(id);

        var idle = WithDirector();
        idle.RestoreSessions();
        Assert.True(idle.GetSession(id).WaitingForMessage);
        await idle.RunUntilIdleAsync(id);
        Assert.Single(_llm.Requests);
        idle.Send(id, "continue after restart", wake: false);

        var resumed = WithDirector();
        resumed.RestoreSessions();
        await resumed.RunUntilIdleAsync(id);
        Assert.Equal(2, _llm.Requests.Count);
        Assert.Single(_llm.Requests[1].Messages, m => m.Content.Contains("continue after restart"));
        Assert.False(resumed.GetSession(id).WaitingForMessage);
    }

    [Fact]
    public async Task RestoreSessions_RebuildsConversationAndState()
    {
        var supervisor = CreateSupervisor();
        var id = supervisor.Spawn("worker", "Worker-1");
        _llm.EnqueueText("готово");
        await supervisor.RunTurnAsync(id);

        // «рестарт»: новый супервайзер на том же сторе
        var restarted = CreateSupervisor();
        var restored = restarted.RestoreSessions();

        Assert.Equal(1, restored);
        var session = restarted.GetSession(id);
        Assert.Equal("готово", session.LastReport);
        Assert.True(session.Conversation.Count >= 2);
        Assert.Equal(AgentState.Idle, session.Agent.State);
    }

    [Fact]
    public void FlushAllState_PersistsUnsavedSessionState()
    {
        // #122 / shutdown: state.json обычно пишется на каждое изменение, но
        // FlushAllState — страховка «на всякий случай» на выключение: персистит
        // состояние в памяти, ещё не легшее на диск (оверрайд, выставленный
        // прямо перед остановкой).
        var supervisor = CreateSupervisor();
        var id = supervisor.Spawn("worker", "Worker-1");
        var session = supervisor.GetSession(id);

        // Меняем состояние напрямую (в обход авто-SaveState) — на диске пока null.
        session.ReasoningEffortOverride = "high";

        supervisor.FlushAllState();

        // «рестарт»: новый супервайзер на том же сторе читает слитое состояние.
        var restarted = CreateSupervisor();
        restarted.RestoreSessions();
        Assert.Equal("high", restarted.GetSession(id).ReasoningEffortOverride);
    }

    [Fact]
    public void RestoreSessions_RepairUnclosedToolCalls_AppendsSyntheticResponses()
    {
        // #144: история, прерванная внутри инструмента (FlushAllHistory во время
        // вызова или жёсткое завершение процесса), обрывается на
        // assistant(tool_calls) без результатов. Восстановление восполняет пропуск
        // синтетическими tool-ответами — разговор well-formed для следующего
        // запроса, тулз НЕ переисполняется.
        var supervisor = CreateSupervisor();
        var id = supervisor.Spawn("worker", "Worker-1");

        _agentStore.SaveHistory(id.Value,
        [
            new ChatMessage { Id = 1, Role = ChatRole.System, Content = "sys" },
            new ChatMessage { Id = 2, Role = ChatRole.User, Content = "задача" },
            new ChatMessage
            {
                Id = 3,
                Role = ChatRole.Assistant,
                Content = "",
                ToolCalls = [new ToolCall { Id = "call_hold", Name = "hold", ArgumentsJson = "{}" }],
            },
        ]);

        var restarted = CreateSupervisor();
        restarted.RestoreSessions();

        var session = restarted.GetSession(id);
        var tool = Assert.Single(session.Conversation, m => m.Role == ChatRole.Tool);
        Assert.Equal("call_hold", tool.ToolCallId);
        Assert.Contains("результат неизвестен", tool.Content);
    }

    [Fact]
    public void RestoreSessions_ClosedToolCalls_NoSyntheticResponses()
    {
        // Контроль: корректная история (все вызовы получены) — восстановление
        // ничего не дописывает.
        var supervisor = CreateSupervisor();
        var id = supervisor.Spawn("worker", "Worker-1");

        _agentStore.SaveHistory(id.Value,
        [
            new ChatMessage { Id = 1, Role = ChatRole.System, Content = "sys" },
            new ChatMessage { Id = 2, Role = ChatRole.User, Content = "задача" },
            new ChatMessage
            {
                Id = 3,
                Role = ChatRole.Assistant,
                Content = "",
                ToolCalls = [new ToolCall { Id = "call_1", Name = "hold", ArgumentsJson = "{}" }],
            },
            new ChatMessage { Id = 4, Role = ChatRole.Tool, Content = "ок", ToolCallId = "call_1" },
        ]);

        var restarted = CreateSupervisor();
        restarted.RestoreSessions();

        var session = restarted.GetSession(id);
        Assert.Single(session.Conversation, m => m.Role == ChatRole.Tool); // только настоящий
    }

    [Fact]
    public async Task ContinueAfterRebuild_WhenPaused_DeferredUntilResume()
    {
        // #145: проект на паузе — продолжение после ребилда НЕ проводит ход
        // (nil-запроса к модели), а откладывается до Resume (активации). Маркер
        // уже потреблён хостом, а спящий проект не должен занимать слоты.
        var supervisor = CreateSupervisor();
        var id = supervisor.Spawn("worker", "Worker-1");
        supervisor.Pause();
        _llm.EnqueueText("продолжение");

        await supervisor.ContinueAfterRebuildAsync(id);
        Assert.Empty(_llm.Requests); // ход не проведён

        supervisor.Resume(); // активация: отложенное продолжение проводит ход ровно один раз
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (_llm.Requests.Count == 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }

        Assert.Single(_llm.Requests);
    }

    [Fact]
    public void FinalAnswerToUser_PersistsAndRestores()
    {
        // DIRECTOR_PROTOCOL волна 2: тогл «кому уходит ответ» персистится
        // в state.json и восстанавливается при рестарте.
        var supervisor = CreateSupervisor();
        var id = supervisor.Spawn("worker", "Worker-1");
        Assert.True(supervisor.SetFinalAnswerToUser(id, true));

        var record = _agentStore.LoadState(id.Value);
        Assert.True(record!.FinalAnswerToUser);

        // «рестарт»: новый супервайзер на том же сторе восстанавливает тогл.
        var restarted = CreateSupervisor();
        restarted.RestoreSessions();
        Assert.True(restarted.GetSession(id).FinalAnswerToUser);
    }

    [Fact]
    public async Task RestoreSessions_SkipsDead()
    {
        var supervisor = CreateSupervisor();
        var alive = supervisor.Spawn("worker", "Alive");
        var dead = supervisor.Spawn("worker", "Dead");
        await supervisor.Kill(dead);

        var restarted = CreateSupervisor();
        var restored = restarted.RestoreSessions();

        Assert.Equal(1, restored);
        Assert.NotNull(restarted.Sessions.FirstOrDefault(s => s.Agent.Id == alive));
        Assert.Null(restarted.Sessions.FirstOrDefault(s => s.Agent.Id == dead));
    }

    [Fact]
    public void RestoreSessions_MissingProfile_SkipsAndJourneys()
    {
        // D-18 (волна 4): сессия с исчезнувшим профилем не восстанавливается
        // молча — в журнале событий остаётся след agent.restore_skipped.
        var supervisor = CreateSupervisor();
        supervisor.Spawn("worker", "Worker-1");

        var restarted = new AgentSupervisor(_tools, _events, _slots, _agentStore);
        var restored = restarted.RestoreSessions();

        Assert.Equal(0, restored);
        Assert.Contains(_events.Read(), e => e.Type == "agent.restore_skipped");
    }

    [Fact]
    public void RestoreSessions_DirectorSelection_BySpawnOrder_NotUpdatedAt()
    {
        // D-22 (волна 4): «старший директор» — первый по SpawnOrder (то же
        // правило, что у ReelectDirector), а не по UpdatedAt (кто дольше не
        // сохранялся). При инверсии UpdatedAt старое правило выбирало после
        // рестарта другого директора.
        AgentSupervisor WithDirector()
        {
            var supervisor = CreateSupervisor();
            supervisor.RegisterProfile(new AgentProfile
            {
                Id = "director",
                Name = "Director",
                SystemPrompt = "Ты — директор.",
            });
            return supervisor;
        }

        var supervisor = WithDirector();
        var dir1 = supervisor.Spawn("director", "Dir-1"); // SpawnOrder = 1
        var dir2 = supervisor.Spawn("director", "Dir-2"); // SpawnOrder = 2

        // Dir-1 «сохранялся недавно»: UpdatedAt новее, чем у Dir-2.
        var record = _agentStore.LoadState(dir1.Value)!;
        record.UpdatedAt = DateTimeOffset.UtcNow.AddHours(1);
        _agentStore.SaveState(record);

        var restarted = WithDirector();
        restarted.RestoreSessions();

        // По SpawnOrder старший — Dir-1 (UpdatedAt-сортировка выбрала бы Dir-2).
        Assert.Equal(dir1, restarted.DirectorId);
    }

    [Fact]
    public async Task RestoreSessions_RunningOrphan_BecomesIdle()
    {
        var supervisor = CreateSupervisor();
        var id = supervisor.Spawn("worker", "Worker-1");

        // Имитация краша: руками пишем состояние Running.
        var record = _agentStore.LoadState(id.Value)!;
        record.State = AgentState.Running;
        _agentStore.SaveState(record);

        var restarted = CreateSupervisor();
        restarted.RestoreSessions();

        // Сирота сбрасывается в idle (§8.3).
        Assert.Equal(AgentState.Idle, restarted.GetSession(id).Agent.State);
    }

    [Fact]
    public async Task RestoreSessions_NonEmptyInbox_LeadsToTurn()
    {
        // D-6 (волна 4): поручение, поставленное в inbox до рестарта, не должно
        // висеть мёртвым грузом — wake-цикл обязан обработать восстановленный inbox.
        var supervisor = CreateSupervisor();
        var id = supervisor.Spawn("worker", "Worker-1");
        supervisor.Send(id, "Поручение директора"); // inbox персистится, ход не исполнен

        var restarted = CreateSupervisor();
        restarted.RestoreSessions();

        _llm.EnqueueText("Выполнено");
        using var cts = new CancellationTokenSource();
        var loop = restarted.RunWakeLoopAsync(cts.Token);

        try
        {
            // Ждём завершения восстановленного хода (история персистится в конце).
            List<ChatMessage> history = [];
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < deadline)
            {
                history = _agentStore.LoadHistory(id.Value).ToList();
                if (history.Any(m => m.Role == ChatRole.Assistant
                        && m.Content.Contains("Выполнено")))
                {
                    break;
                }

                await Task.Delay(20);
            }

            Assert.Empty(restarted.GetSession(id).Inbox);
            Assert.Contains(history,
                m => m.Role == ChatRole.User && m.Content.Contains("Поручение директора"));
            Assert.Contains(history,
                m => m.Role == ChatRole.Assistant && m.Content.Contains("Выполнено"));
        }
        finally
        {
            cts.Cancel();
            try { await loop; }
            catch (OperationCanceledException) { /* shutdown цикла — штатно */ }
        }
    }

    [Fact]
    public async Task TurnEnded_SubscriberThrows_TurnStillPersists()
    {
        // D-8 (волна 4): исключение подписчика события не должно срывать
        // критический путь хода (EndTurn, SaveHistory, SaveState) — иначе агент
        // залипает в Running, а история теряется.
        var supervisor = CreateSupervisor();
        var id = supervisor.Spawn("worker", "Worker-1");
        supervisor.TurnEnded += _ => throw new InvalidOperationException("подписчик упал");
        _llm.EnqueueText("Готово");

        var outcome = await supervisor.RunTurnAsync(id);

        Assert.Null(outcome.Error);
        Assert.Equal(AgentState.Idle, supervisor.GetSession(id).Agent.State);
        var history = _agentStore.LoadHistory(id.Value);
        Assert.Contains(history,
            m => m.Role == ChatRole.Assistant && m.Content.Contains("Готово"));
        var record = _agentStore.LoadState(id.Value);
        Assert.Equal(AgentState.Idle, record!.State);
    }

    [Fact]
    public async Task SessionsChanged_SubscriberThrows_RunTurnDoesNotThrow()
    {
        var supervisor = CreateSupervisor();
        var id = supervisor.Spawn("worker", "Worker-1");
        supervisor.SessionsChanged += () => throw new InvalidOperationException("UI упал");
        _llm.EnqueueText("Готово");

        var outcome = await supervisor.RunTurnAsync(id); // не бросает

        Assert.Null(outcome.Error);
        Assert.Equal(AgentState.Idle, supervisor.GetSession(id).Agent.State);
    }

    [Fact]
    public async Task OnAgentEvent_SubscriberThrows_OutcomeStaysClean()
    {
        var supervisor = CreateSupervisor();
        var id = supervisor.Spawn("worker", "Worker-1");
        supervisor.OnAgentEvent += (_, _) => throw new InvalidOperationException("подписчик упал");
        _llm.EnqueueText("Готово");

        var outcome = await supervisor.RunTurnAsync(id);

        Assert.Null(outcome.Error); // исключение не протекло в исход хода
        Assert.Equal("Готово", outcome.FinalText);
    }

    [Fact]
    public async Task Compaction_TriggersOnThreshold_WritesLayers()
    {
        var supervisor = CreateSupervisor(new CompactionOptions
        {
            MaxEstimatedTokens = 50,
            MinMessagesToCompact = 2,
            KeepRatio = 0.3,
        });
        var id = supervisor.Spawn("worker", "Worker-1");

        // Ход: tool-вызов (длинный результат) → текстовый ответ;
        // компакция съест третий скриптованный ответ (сводку).
        _tools.Register(new LongEchoTool(new string('x', 300)));
        _llm.EnqueueToolCall("long_echo", "{}");
        _llm.EnqueueText("Готово");
        _llm.EnqueueText("## Задача\nТестовая сводка");

        await supervisor.RunTurnAsync(id);

        var layers = _agentStore.LoadLayers(id.Value);
        Assert.NotNull(layers);
        Assert.Contains("Тестовая сводка", layers!.L3);

        var history = _agentStore.LoadHistory(id.Value);
        Assert.Contains("Слой памяти", history[0].Content); // system с блоком слоёв
        Assert.True(history.Count < 4, $"ожидалась компакция, сообщений: {history.Count}");
    }

    [Fact]
    public async Task Compaction_MaxParallelOne_UsesTurnSlot_NoDeadlock()
    {
        // Регресс дедлока: компакция после хода вызывается ДО освобождения
        // аренды SLOT_LIFETIME. На сервере с MaxParallel=1 отдельный клиент
        // компакции встал бы в очередь за слотом хода, который освободится
        // только после завершения компакции — висел бы до SlotWaitTimeout и
        // тихо падал. Компакция обязана идти на слоте хода (клиент хода).
        // Без фикса тест падает через ~slotWaitTimeout (слои не записаны).
        var slots = new SlotManager(
            [new ServerEndpoint { Id = "one", BaseUrl = "http://one/v1", MaxParallel = 1 }],
            _ => _llm,
            slotWaitTimeout: TimeSpan.FromSeconds(2));
        var supervisor = new AgentSupervisor(
            _tools, _events, slots, _agentStore,
            new CompactionOptions
            {
                MaxEstimatedTokens = 50,
                MinMessagesToCompact = 2,
                KeepRatio = 0.3,
            });
        supervisor.RegisterProfile(new AgentProfile
        {
            Id = "worker",
            Name = "Worker",
            SystemPrompt = "Ты — исполнитель.",
        });
        var id = supervisor.Spawn("worker", "Worker-1");

        _tools.Register(new LongEchoTool(new string('x', 300)));
        _llm.EnqueueToolCall("long_echo", "{}");
        _llm.EnqueueText("Готово");
        _llm.EnqueueText("## Задача\nТестовая сводка");

        await supervisor.RunTurnAsync(id);

        var layers = _agentStore.LoadLayers(id.Value);
        Assert.NotNull(layers);
        Assert.Contains("Тестовая сводка", layers!.L3);
    }

    // ── Бюджет-гвард (QP ContextMaintenance.EnsureBudgetAsync) ───────────────
    // Порог компакции — не фиксированная константа, а «свободное окно < генерация
    // + резерв»: окно из ContextLimit endpoint'а, точный размер следующего промпта
    // из серверного /tokenize (ITokenCounter), фолбэк chars/4.

    [Fact]
    public async Task Compaction_BudgetGuard_FitsWindow_NoCompaction()
    {
        // Окно 1000, разговор маленький (chars/4 ≈ десятки): свободно >> MaxTokens+Reserve.
        // TokenCount=null — сервер без счётчика, гвард на chars/4. Компакции нет.
        var (supervisor, id) = CreateBudgetScenario(contextLimit: 1000, tokenCount: null);
        SeedConversation(supervisor, id, messages: 3, charsPerMessage: 40);

        _llm.EnqueueText("Готово");
        await supervisor.RunTurnAsync(id);

        Assert.Null(_agentStore.LoadLayers(id.Value));
    }

    [Fact]
    public async Task Compaction_BudgetGuard_ExactCountOverflows_Compacts()
    {
        // chars/4 сказал бы «влезает» (разговор маленький), но серверный счётчик
        // даёт 900 токенов следующего промпта: 1000-900=100 < 100+50 → компакция.
        // Доказывает, что гвард использует /tokenize, а не chars/4.
        var (supervisor, id) = CreateBudgetScenario(contextLimit: 1000, tokenCount: 900);
        SeedConversation(supervisor, id, messages: 3, charsPerMessage: 40);

        _llm.EnqueueText("Готово");
        _llm.EnqueueText("## Задача\nТестовая сводка");
        await supervisor.RunTurnAsync(id);

        var layers = _agentStore.LoadLayers(id.Value);
        Assert.NotNull(layers);
        Assert.Contains("Тестовая сводка", layers!.L3);
    }

    [Fact]
    public async Task Compaction_BudgetGuard_ExactCountFits_DespiteBigChars_NoCompaction()
    {
        // chars/4 сказал бы «не влезает» (100k символов → 25000 > окно 20000),
        // но серверный счётчик даёт 5000: 20000-5000=15000 >= 100+50 → влезает.
        // Точный счёт перекрывает chars/4 — ложной компакции нет.
        var (supervisor, id) = CreateBudgetScenario(contextLimit: 20000, tokenCount: 5000);
        SeedConversation(supervisor, id, messages: 2, charsPerMessage: 50000);

        _llm.EnqueueText("Готово");
        await supervisor.RunTurnAsync(id);

        Assert.Null(_agentStore.LoadLayers(id.Value));
    }

    [Fact]
    public async Task Compaction_UsesLocalModelWindowAndReplyBudget()
    {
        // 1200 - 900 = 300 токенов. Ответ роли (100) помещается, выбранной модели (300 + резерв) — нет.
        var profile = new ModelProfile { ContextLimit = 1200, MaxTokens = 300 };
        var (supervisor, id) = CreateBudgetScenario(20000, 900, profile);
        SeedConversation(supervisor, id, messages: 3, charsPerMessage: 40);
        _llm.EnqueueText("Готово").EnqueueText("## Задача\nТестовая сводка");
        await supervisor.RunTurnAsync(id);
        Assert.NotNull(_agentStore.LoadLayers(id.Value));
    }

    private (AgentSupervisor Supervisor, AgentId Id) CreateBudgetScenario(
        int contextLimit, int? tokenCount, ModelProfile? profile = null)
    {
        var slots = new SlotManager(
            [new ServerEndpoint { Id = "win", BaseUrl = "http://win/v1", ContextLimit = contextLimit }],
            _ => _llm);
        if (profile is not null) slots.ModelProfiles.Save(slots.Endpoints.Single(), profile);
        var supervisor = new AgentSupervisor(
            _tools, _events, slots, _agentStore,
            new CompactionOptions
            {
                MinMessagesToCompact = 2,
                KeepRatio = 0.3,
                ReserveTokens = 50,
            });
        supervisor.RegisterProfile(new AgentProfile
        {
            Id = "worker",
            Name = "Worker",
            SystemPrompt = "Ты — исполнитель.",
            Limits = new AgentLimits { MaxTokens = 100 },
        });
        var id = supervisor.Spawn("worker", "W");
        _llm.TokenCount = tokenCount;
        return (supervisor, id);
    }

    private static void SeedConversation(
        AgentSupervisor supervisor, AgentId id, int messages, int charsPerMessage)
    {
        var session = supervisor.GetSession(id);
        for (var i = 0; i < messages; i++)
        {
            session.Conversation.Add(new ChatMessage
            {
                Role = ChatRole.User,
                Content = new string((char)('a' + i), charsPerMessage),
            });
        }
    }

    private sealed class LongEchoTool : ITool
    {
        private readonly string _result;

        public LongEchoTool(string result) => _result = result;

        public ToolDefinition Definition { get; } = new()
        {
            Name = "long_echo",
            Description = "Возвращает длинную строку",
        };

        public Task<string> ExecuteAsync(
            string argumentsJson,
            ToolContext context,
            CancellationToken cancellationToken = default)
            => Task.FromResult(_result);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); }
        catch { /* уборка фикстуры — не критична */ }
    }
}
