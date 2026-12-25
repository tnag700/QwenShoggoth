using System.Runtime.CompilerServices;
using Shoggoth.Core.Agents;
using Shoggoth.Core.Chat;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Testing;
using Shoggoth.Core.Tools;
using Shoggoth.Core.Tools.Files;
using Shoggoth.Core.Tools.Shell;
using Shoggoth.Infrastructure.Shell;
using Xunit;

namespace Shoggoth.Core.Tests;

public class AgentLoopTests
{
    [Theory]
    [InlineData(true, "edit_file", """{"path":"config","old_string":"flag = false","new_string":"x"}""", true)]
    [InlineData(true, "edit_file", """{"path":"config","old_string":"e","new_string":"x"}""", true)]
    [InlineData(true, "write_file", """{"path":"config"}""", true)]
    [InlineData(true, "write_file", """{"path":"config/sub","content":"x"}""", true)]
    [InlineData(true, "shell", """{"command":"exit /b 1"}""", true)]
    [InlineData(true, "shell", """{"command":"exit /b 1","success_exit_code":1}""", false)]
    [InlineData(true, "shell", """{"command":"echo Error: example"}""", false)]
    [InlineData(true, "read_file", """{"path":"missing"}""", false)]
    [InlineData(false, "write_file", """{"path":"config"}""", false)]
    [InlineData(true, "edit_file", """{"path":"config","old_string":"true","new_string":"false"}""", true, true)]
    public async Task StopBatch_RecordsEveryId_AndPreservesEarlierWrites(
        bool enabled, string name, string arguments, bool skip, bool denied = false)
    {
        if (name == "shell" && !OperatingSystem.IsWindows()) return;
        var root = Directory.CreateTempSubdirectory("shoggoth_batch_");
        try
        {
            var profile = new AgentProfile { Id = "tester", Limits = new() { StopOnToolFailure = enabled } };
            if (denied) profile.DeniedTools.Add(name);
            var registry = new InMemoryToolRegistry();
            registry.Register(new EditFileTool());
            registry.Register(new WriteFileTool());
            registry.Register(new ReadFileTool(new()));
            registry.Register(new ShellTool(new(), new ShellService(), new()));
            var request = new AgentLoopRequest
            {
                Profile = profile, ToolRegistry = registry, Tools = registry.Definitions, Conversation = [],
                Context = new ToolContext { AgentId = AgentId.New(), WorkDir = root.FullName },
                Llm = new TwoCallLlmClient(
                    (0, "first", "write_file", """{"path":"config","content":"flag = true here"}"""),
                    (1, "cause", name, arguments),
                    (2, "later", "write_file", """{"path":"flag","content":"done"}"""),
                    (3, "end", "send_message", "{}")),
            };

            var events = await CollectAsync(request);

            var replies = request.Conversation.Where(m => m.Role == ChatRole.Tool).ToList();
            Assert.Equal(["first", "cause", "later", "end"], replies.Select(m => m.ToolCallId));
            Assert.Equal("flag = true here", File.ReadAllText(Path.Combine(root.FullName, "config")));
            Assert.Equal(!skip, File.Exists(Path.Combine(root.FullName, "flag")));
            if (skip)
            {
                Assert.Contains("cause", replies[2].Content);
                Assert.Contains("cause", replies[3].Content);
                Assert.DoesNotContain(events, e => e is TerminalToolCalledEvent);
                Assert.Contains(events, e => e is AgentDoneEvent { FinalText: "Готово." });
            }
            if (arguments.Contains("flag = false"))
                Assert.Contains("flag = true here", replies[1].Content);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task TextAnswer_DoneWithFinalText()
    {
        var client = new ScriptedLlmClient();
        client.EnqueueText("Hello! ", "I am done.");
        var conversation = new List<ChatMessage>();

        var events = await CollectAsync(new AgentLoopRequest
        {
            Conversation = conversation,
            Llm = client,
            Context = NewContext(),
        });

        Assert.Contains(events, e => e is AgentDoneEvent { FinalText: "Hello! I am done." });
        var assistant = Assert.Single(conversation);
        Assert.Equal(ChatRole.Assistant, assistant.Role);
        Assert.Empty(assistant.ToolCalls);
    }

    [Fact]
    public async Task ToolCall_ExecutedThenDone()
    {
        var client = new ScriptedLlmClient();
        client.EnqueueToolCall("echo", "{\"text\":\"hi\"}");
        client.EnqueueText("Got it.");
        var registry = new InMemoryToolRegistry();
        registry.Register(new EchoTool());
        var conversation = new List<ChatMessage>();

        var events = await CollectAsync(new AgentLoopRequest
        {
            Conversation = conversation,
            Llm = client,
            ToolRegistry = registry,
            Tools = [new ToolDefinition { Name = "echo", Description = "Echo" }],
            Context = NewContext(),
        });

        Assert.Contains(events, e => e is ToolCallFinishedEvent { Name: "echo" });
        Assert.Contains(events, e => e is AgentDoneEvent { FinalText: "Got it." });

        // разговор: assistant(tool_call) + tool(результат) + assistant(текст)
        Assert.Equal(3, conversation.Count);
        Assert.Equal(ChatRole.Tool, conversation[1].Role);
        Assert.Contains("hi", conversation[1].Content);
    }

    [Fact]
    public async Task ToolCall_ArgumentsBeforeStart_NotLost()
    {
        // Аудит 2026-12-23 (раунд 2) #1: сервер прислал фрагмент аргументов
        // РАНЬШЕ ToolCallStart (id/name) — билдер создаётся и в ветке
        // ToolCallArguments, тулза получает реальные аргументы, а не {}.
        var client = new OutOfOrderToolCallClient("""{"text":"hi"}""", withStart: true);
        var registry = new InMemoryToolRegistry();
        registry.Register(new EchoTool());
        var conversation = new List<ChatMessage>();

        await CollectAsync(new AgentLoopRequest
        {
            Conversation = conversation,
            Llm = client,
            ToolRegistry = registry,
            Tools = [new ToolDefinition { Name = "echo", Description = "Echo" }],
            Context = NewContext(),
        });

        Assert.Contains(conversation,
            m => m.Role == ChatRole.Tool && m.Content.Contains("hi"));
    }

    [Fact]
    public async Task ToolCall_ArgumentsWithoutStart_DegradesToUnknown_NotLost()
    {
        // Аудит 2026-12-23 (раунд 2) #1: если Start не пришёл вовсе, вызов
        // деградирует в «unknown» (ToToolCall), а не пропадает целиком —
        // разговор остаётся well-formed (tool-ответ на вызов есть).
        var client = new OutOfOrderToolCallClient("""{"text":"hi"}""", withStart: false);
        var registry = new InMemoryToolRegistry();
        registry.Register(new EchoTool());
        var conversation = new List<ChatMessage>();

        await CollectAsync(new AgentLoopRequest
        {
            Conversation = conversation,
            Llm = client,
            ToolRegistry = registry,
            Tools = [new ToolDefinition { Name = "echo", Description = "Echo" }],
            Context = NewContext(),
        });

        var assistant = Assert.Single(conversation,
            m => m.Role == ChatRole.Assistant && m.ToolCalls.Count > 0);
        Assert.Equal("unknown", assistant.ToolCalls[0].Name);
        Assert.Contains(conversation,
            m => m.Role == ChatRole.Tool && m.Content.Contains("unknown tool"));
    }

    [Fact]
    public async Task TerminalTool_RoutedNotExecuted()
    {
        var client = new ScriptedLlmClient();
        client.EnqueueToolCall(TerminalTools.SendMessage, "{\"to\":\"x\",\"text\":\"y\"}");
        var conversation = new List<ChatMessage>();

        var events = await CollectAsync(new AgentLoopRequest
        {
            Conversation = conversation,
            Llm = client,
            ToolRegistry = new InMemoryToolRegistry(),
            Context = NewContext(),
        });

        Assert.Contains(events, e => e is TerminalToolCalledEvent { Name: TerminalTools.SendMessage });
        Assert.Contains(events, e => e is AgentDoneEvent);

        // плейсхолдер-ответ держит разговор well-formed
        var last = conversation[^1];
        Assert.Equal(ChatRole.Tool, last.Role);
        Assert.Contains("routed", last.Content);
    }

    [Fact]
    public async Task TerminalTool_DeniedByProfile_NotRouted()
    {
        // Новое finding (верификация волны 4): терминальные тулзы тоже под
        // политикой профиля — запрещённая DeniedTools не маршрутизируется
        // (H-1 закрыт полностью, а не только для тулз реестра).
        var client = new ScriptedLlmClient();
        client.EnqueueToolCall(TerminalTools.SendMessage, "{\"to\":\"x\",\"text\":\"y\"}");
        client.EnqueueText("Сделал.");
        var conversation = new List<ChatMessage>();

        var events = await CollectAsync(new AgentLoopRequest
        {
            Conversation = conversation,
            Llm = client,
            ToolRegistry = new InMemoryToolRegistry(),
            Context = NewContext(),
            Profile = new AgentProfile
            {
                Id = "restricted",
                Name = "Restricted",
                DeniedTools = [TerminalTools.SendMessage],
            },
        });

        Assert.DoesNotContain(events, e => e is TerminalToolCalledEvent);
        Assert.Contains(events, e => e is AgentDoneEvent { FinalText: "Сделал." });

        // разговор well-formed: тул получила ответ-отказ, а не повисла
        Assert.Contains(conversation,
            m => m.Role == ChatRole.Tool && m.Content.Contains("не разрешена"));
    }

    [Fact]
    public async Task IterationLimit_ErrorEvent()
    {
        var client = new ScriptedLlmClient();
        for (var i = 0; i < 5; i++)
        {
            client.EnqueueToolCall("echo", $"{{\"n\":{i}}}");
        }

        var registry = new InMemoryToolRegistry();
        registry.Register(new EchoTool());

        var events = await CollectAsync(new AgentLoopRequest
        {
            Conversation = [],
            Llm = client,
            ToolRegistry = registry,
            MaxIterations = 3,
            Context = NewContext(),
        });

        Assert.Contains(events, e => e is AgentErrorEvent);
    }

    [Fact]
    public async Task UnlimitedIterations_NegativeMaxIterations_NoCap()
    {
        // MaxIterations = -1 — без потолка итераций: 5 тулзов + финальный текст
        // выполняются полностью, ошибки лимита нет.
        var client = new ScriptedLlmClient();
        for (var i = 0; i < 5; i++)
        {
            client.EnqueueToolCall("echo", $"{{\"n\":{i}}}");
        }

        client.EnqueueText("Готово.");
        var registry = new InMemoryToolRegistry();
        registry.Register(new EchoTool());

        var events = await CollectAsync(new AgentLoopRequest
        {
            Conversation = [],
            Llm = client,
            ToolRegistry = registry,
            MaxIterations = -1,
            Context = NewContext(),
        });

        Assert.DoesNotContain(events, e => e is AgentErrorEvent);
        Assert.Contains(events, e => e is AgentDoneEvent { FinalText: "Готово." });
        Assert.Equal(6, client.Requests.Count); // 5 тулзов + финал
    }

    [Fact]
    public async Task UnlimitedToolCalls_NegativeMaxToolCalls_NoCap()
    {
        // MaxToolCalls = -1 — без потолка вызовов: оба вызова батча исполняются.
        // Аргументы различны — одинаковые схлопывает LoopGuard (не наш лимит).
        var conversation = new List<ChatMessage>();
        var registry = new InMemoryToolRegistry();
        registry.Register(new EchoTool());

        var events = await CollectAsync(new AgentLoopRequest
        {
            Conversation = conversation,
            Llm = new TwoCallLlmClient(
                (0, "a", "echo", """{"n":1}"""),
                (1, "b", "echo", """{"n":2}""")),
            ToolRegistry = registry,
            MaxToolCalls = -1,
            Context = NewContext(),
        });

        Assert.DoesNotContain(events, e => e is AgentErrorEvent);
        Assert.Contains(events, e => e is AgentDoneEvent { FinalText: "Готово." });
        Assert.Equal(2, conversation.Count(m => m.Role == ChatRole.Tool));
        Assert.DoesNotContain(conversation,
            m => m.Role == ChatRole.Tool && m.Content.Contains("лимит"));
    }

    [Fact]
    public async Task EmptyResponse_UnlimitedRerolls_KeepsRolling()
    {
        // MaxEmptyRerolls = -1 — рероллы без лимита: три пустых ответа, четвёртый
        // с текстом — ход завершился штатно (ошибки лимита нет).
        var client = new ScriptedLlmClient();
        client.EnqueueText("");
        client.EnqueueText("");
        client.EnqueueText("");
        client.EnqueueText("Готово.");

        var events = await CollectAsync(new AgentLoopRequest
        {
            Conversation = [],
            Llm = client,
            Context = NewContext(),
            MaxEmptyRerolls = -1,
        });

        Assert.DoesNotContain(events, e => e is AgentErrorEvent);
        Assert.Contains(events, e => e is AgentDoneEvent { FinalText: "Готово." });
        Assert.Equal(4, client.Requests.Count);
    }

    [Fact]
    public async Task UnknownTool_ErrorTextInConversation()
    {
        var client = new ScriptedLlmClient();
        client.EnqueueToolCall("nonexistent", "{}");
        client.EnqueueText("ok");
        var conversation = new List<ChatMessage>();

        await CollectAsync(new AgentLoopRequest
        {
            Conversation = conversation,
            Llm = client,
            Context = NewContext(),
        });

        Assert.Contains(conversation,
            m => m.Role == ChatRole.Tool && m.Content.Contains("Error"));
    }

    [Fact]
    public async Task Reasoning_ChunksBecomeEventsAndPersistOnMessage()
    {
        var client = new ScriptedLlmClient();
        client.EnqueueReasoning("размышляю о задаче", "готово");
        var conversation = new List<ChatMessage>();

        var events = await CollectAsync(new AgentLoopRequest
        {
            Conversation = conversation,
            Llm = client,
            Context = NewContext(),
        });

        Assert.Contains(events, e => e is ReasoningEvent { Text: "размышляю о задаче" });
        Assert.Contains(events, e => e is TokenEvent { Text: "готово" });

        var assistant = Assert.Single(conversation);
        Assert.Equal("размышляю о задаче", assistant.Reasoning);
        Assert.Equal("готово", assistant.Content);
    }

    [Fact]
    public async Task NoReasoning_MessageReasoningIsNull()
    {
        var client = new ScriptedLlmClient();
        client.EnqueueText("просто текст");
        var conversation = new List<ChatMessage>();

        await CollectAsync(new AgentLoopRequest
        {
            Conversation = conversation,
            Llm = client,
            Context = NewContext(),
        });

        Assert.Null(Assert.Single(conversation).Reasoning);
    }

    [Fact]
    public void LoopGuard_RemovesDuplicatesKeepsFirst()
    {
        var calls = new List<ToolCall>
        {
            new() { Id = "1", Name = "echo", ArgumentsJson = "{\"a\":1}" },
            new() { Id = "2", Name = "echo", ArgumentsJson = "{\"a\":1}" },
            new() { Id = "3", Name = "echo", ArgumentsJson = "{\"a\":2}" },
        };

        var result = LoopGuard.RemoveDuplicates(calls);

        Assert.Equal(2, result.Count);
        Assert.Equal("1", result[0].Id);
        Assert.Equal("3", result[1].Id);
    }

    [Fact]
    public async Task SavePrompts_Off_NoSnapshot()
    {
        // Дефолт (QP-урок «промпт жжёт память»): снапшот не пишется.
        var client = new ScriptedLlmClient();
        client.EnqueueText("ok");
        var conversation = new List<ChatMessage>();

        await CollectAsync(new AgentLoopRequest
        {
            Conversation = conversation,
            Llm = client,
            Context = NewContext(),
        });

        Assert.Null(Assert.Single(conversation).PromptSnapshot);
    }

    [Fact]
    public async Task SavePrompts_On_SnapshotPerIteration()
    {
        var client = new ScriptedLlmClient();
        client.EnqueueToolCall("echo", "{\"text\":\"hi\"}");
        client.EnqueueText("Готово.");
        var registry = new InMemoryToolRegistry();
        registry.Register(new EchoTool());
        var conversation = new List<ChatMessage>
        {
            new() { Id = 0, Role = ChatRole.System, Content = "Ты — агент." },
            new() { Id = 1, Role = ChatRole.User, Content = "Привет!" },
        };

        await CollectAsync(new AgentLoopRequest
        {
            Conversation = conversation,
            Llm = client,
            ToolRegistry = registry,
            Tools = [new ToolDefinition { Name = "echo", Description = "Echo" }],
            Context = NewContext(),
            SavePrompts = true,
        });

        // разговор: system, user, assistant(tool_call), tool, assistant(текст)
        var firstAssistant = conversation[2];
        var secondAssistant = conversation[4];

        Assert.NotNull(firstAssistant.PromptSnapshot);
        Assert.Contains("=== system ===", firstAssistant.PromptSnapshot);
        Assert.Contains("Привет!", firstAssistant.PromptSnapshot);

        // Снапшот второй итерации включает ответ тулза первой.
        Assert.NotNull(secondAssistant.PromptSnapshot);
        Assert.Contains("=== tool (call_1) ===", secondAssistant.PromptSnapshot);
        Assert.Contains("echo:", secondAssistant.PromptSnapshot);
    }

    // Mid-turn инъекция (QP QueuedMessageProvider): сообщение, пришедшее во
    // время хода, сливается в разговор на границе итераций — модель видит его
    // следующим вызовом. Инъекция проверяется в AgentSupervisorTests
    // (MidTurn_Send_InjectedAtNextIteration).

    [Fact]
    public async Task AssistantMessage_CarriesUsageAndTimestamp()
    {
        // Волна 2 (QP-паттерн TokenInfo): расход генерации и время — на самом
        // assistant-сообщении, персистятся в history.jsonl.
        var client = new ScriptedLlmClient();
        client.EnqueueTextWithUsage(new LlmUsage(120, 34), "Привет!");
        var conversation = new List<ChatMessage>();

        await CollectAsync(new AgentLoopRequest
        {
            Conversation = conversation,
            Llm = client,
            Context = NewContext(),
        });

        var assistant = Assert.Single(conversation);
        Assert.Equal(new LlmUsage(120, 34), assistant.Usage);
        Assert.NotNull(assistant.Timestamp);
    }

    [Fact]
    public async Task ToolResponse_CarriesTimestamp_NoUsage()
    {
        var client = new ScriptedLlmClient();
        client.EnqueueToolCall("echo", "{\"text\":\"hi\"}");
        client.EnqueueText("Готово.");
        var registry = new InMemoryToolRegistry();
        registry.Register(new EchoTool());
        var conversation = new List<ChatMessage>();

        await CollectAsync(new AgentLoopRequest
        {
            Conversation = conversation,
            Llm = client,
            ToolRegistry = registry,
            Tools = [new ToolDefinition { Name = "echo", Description = "Echo" }],
            Context = NewContext(),
        });

        // assistant(tool_call) + tool(результат) + assistant(текст)
        Assert.Equal(3, conversation.Count);
        Assert.NotNull(conversation[0].Timestamp);
        Assert.NotNull(conversation[1].Timestamp);
        Assert.Null(conversation[1].Usage); // tool-ответ не генерировался
    }

    [Fact]
    public async Task AssistantMessage_StampsServerIdAndModel()
    {
        // CHAT_STYLE_EDGES (волна 2): пер-сообщенческая подпись «модель@слот» —
        // цикл пришивает слот и модель запроса к assistant-сообщению.
        var client = new ScriptedLlmClient();
        client.EnqueueText("Готово.");
        var conversation = new List<ChatMessage>();

        await CollectAsync(new AgentLoopRequest
        {
            Conversation = conversation,
            Llm = client,
            Model = "qwen-test",
            ServerId = "slot-2",
            Context = NewContext(),
        });

        var assistant = Assert.Single(conversation);
        Assert.Equal("slot-2", assistant.ServerId);
        Assert.Equal("qwen-test", assistant.Model);
    }

    [Fact]
    public async Task AssistantMessage_DirectRun_NoServerId()
    {
        // Прямой запуск цикла (ServerId не задан) — подпись деградирует мягко.
        var client = new ScriptedLlmClient();
        client.EnqueueText("Готово.");
        var conversation = new List<ChatMessage>();

        await CollectAsync(new AgentLoopRequest
        {
            Conversation = conversation,
            Llm = client,
            Context = NewContext(),
        });

        var assistant = Assert.Single(conversation);
        Assert.Null(assistant.ServerId);
        Assert.Null(assistant.Model);
    }

    [Fact]
    public async Task EmptyResponse_Rerolls_ThenReturnsText()
    {
        // DIRECTOR_PROTOCOL волна 4: пустой ответ (ни текста, ни тулзов) —
        // пустое assistant-сообщение в разговор НЕ добавляется, запрос
        // рероллится. После рерола модель даёт текст — ход завершился штатно.
        var client = new ScriptedLlmClient();
        client.EnqueueText("");        // 1-й: пусто → реролл
        client.EnqueueText("Готово."); // 2-й: текст
        var conversation = new List<ChatMessage>();

        var events = await CollectAsync(new AgentLoopRequest
        {
            Conversation = conversation,
            Llm = client,
            Context = NewContext(),
        });

        Assert.Contains(events, e => e is AgentDoneEvent { FinalText: "Готово." });
        Assert.DoesNotContain(events, e => e is AgentErrorEvent);
        // В разговоре один assistant (текст), пустой не добавлен.
        var assistant = Assert.Single(conversation, m => m.Role == ChatRole.Assistant);
        Assert.Equal("Готово.", assistant.Content);
        // Два запроса к модели (пустой + текст).
        Assert.Equal(2, client.Requests.Count);
    }

    [Fact]
    public async Task EmptyResponse_Persists_ThenError()
    {
        // Волна 4: модель упорно возвращает пустой — после MaxEmptyRerolls
        // (default 2) рероллов ход завершается ошибкой (сломанная модель не
        // зациклит ход).
        var client = new ScriptedLlmClient();
        client.EnqueueText("");
        client.EnqueueText("");
        client.EnqueueText(""); // 3-й пустой — лимит исчерпан
        var conversation = new List<ChatMessage>();

        var events = await CollectAsync(new AgentLoopRequest
        {
            Conversation = conversation,
            Llm = client,
            Context = NewContext(),
        });

        Assert.Contains(events, e => e is AgentErrorEvent);
        Assert.DoesNotContain(events, e => e is AgentDoneEvent);
        // Пустые assistant-сообщения в разговор не добавлены.
        Assert.DoesNotContain(conversation, m => m.Role == ChatRole.Assistant);
        // Три запроса (первичный + 2 рерола).
        Assert.Equal(3, client.Requests.Count);
    }

    private static ToolContext NewContext() => new() { AgentId = AgentId.New() };

    private sealed class EchoTool : ITool
    {
        public ToolDefinition Definition { get; } = new()
        {
            Name = "echo",
            Description = "Эхо аргументов",
            ParametersJsonSchema =
                "{\"type\":\"object\",\"properties\":{\"text\":{\"type\":\"string\"}}}",
        };

        public Task<string> ExecuteAsync(
            string argumentsJson,
            ToolContext context,
            CancellationToken cancellationToken = default)
            => Task.FromResult($"echo: {argumentsJson}");
    }

    /// <summary>
    /// Враждебный порядок чанков для парсера (аудит 2026-12-23 раунд 2 #1):
    /// аргументы раньше id/name. Первый вызов — tool-вызов, второй — текст
    /// (ход завершается).
    /// </summary>
    private sealed class OutOfOrderToolCallClient : ILlmClient
    {
        private readonly string _arguments;
        private readonly bool _withStart;

        public OutOfOrderToolCallClient(string arguments, bool withStart)
        {
            _arguments = arguments;
            _withStart = withStart;
        }

        public async IAsyncEnumerable<LlmChunk> StreamAsync(
            LlmRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            if (request.Messages.Any(m => m.Role == ChatRole.Tool))
            {
                yield return new LlmChunk { Kind = LlmChunkKind.ContentDelta, Text = "done" };
                yield return new LlmChunk { Kind = LlmChunkKind.Final, FinishReason = "stop" };
                await Task.CompletedTask;
                yield break;
            }

            yield return new LlmChunk
            {
                Kind = LlmChunkKind.ToolCallArguments,
                ToolCallIndex = 0,
                ArgumentsDelta = _arguments,
            };

            if (_withStart)
            {
                yield return new LlmChunk
                {
                    Kind = LlmChunkKind.ToolCallStart,
                    ToolCallIndex = 0,
                    ToolCallId = "call_1",
                    ToolCallName = "echo",
                };
            }

            yield return new LlmChunk { Kind = LlmChunkKind.Final, FinishReason = "tool_calls" };
            await Task.CompletedTask;
        }
    }

    private static async Task<List<AgentEvent>> CollectAsync(AgentLoopRequest request)
    {
        var events = new List<AgentEvent>();
        await foreach (var agentEvent in new AgentLoop().RunAsync(request))
        {
            events.Add(agentEvent);
        }

        return events;
    }

    // ── TOOL_EXPANSION волна E: «глаза модели» — инжект стейдженых картинок ──

    /// <summary>Контекст с фейковым стейджингом: каждый вызов добавляет вложение.</summary>
    private static ToolContext NewContextWithStaging()
    {
        var context = new ToolContext { AgentId = AgentId.New() };
        context.StageImage = path =>
        {
            var attachment = new ChatAttachment { Path = path, Mime = "image/png", SizeBytes = 100 };
            context.StagedImages.Add(attachment);
            return attachment;
        };
        return context;
    }

    private sealed class StageImageTool : ITool
    {
        public ToolDefinition Definition { get; } = new()
        {
            Name = "stage",
            Description = "Стейджит картинку (тест инжекта)",
        };

        public Task<string> ExecuteAsync(
            string argumentsJson,
            ToolContext context,
            CancellationToken cancellationToken = default)
        {
            context.StageImage?.Invoke("/fake/screenshot.png");
            return Task.FromResult("staged");
        }
    }

    [Fact]
    public async Task StagedImages_InjectedAsUserMessage_AfterToolBatch()
    {
        var client = new ScriptedLlmClient();
        client.EnqueueToolCall("stage", "{}");
        client.EnqueueText("Вижу картинку.");
        var registry = new InMemoryToolRegistry();
        registry.Register(new StageImageTool());
        var conversation = new List<ChatMessage>();

        await CollectAsync(new AgentLoopRequest
        {
            Conversation = conversation,
            Llm = client,
            ToolRegistry = registry,
            Tools = [new ToolDefinition { Name = "stage", Description = "тест" }],
            Context = NewContextWithStaging(),
        });

        // разговор: assistant(tool_call) + tool(результат) + USER(вложение) + assistant(текст)
        Assert.Equal(4, conversation.Count);
        var injected = conversation[2];
        Assert.Equal(ChatRole.User, injected.Role);
        Assert.Equal("runtime", injected.From);
        Assert.NotNull(injected.Attachments);
        Assert.Single(injected.Attachments!);
        Assert.Equal("/fake/screenshot.png", injected.Attachments![0].Path);
        // список стейджинга очищен после инжекта
        // (контекст per-turn — проверяем на том же экземпляре нельзя, он внутри запроса)
    }

    [Fact]
    public async Task StagedImages_TwoCallsOneBatch_SingleUserMessage()
    {
        // Два вызова stage в ОДНОМ батче (разные аргументы — LoopGuard не дедупит)
        // → ОДНО user-сообщение с двумя вложениями.
        var client = new TwoCallLlmClient(
            (0, "call_1", "stage", "{\"n\":1}"),
            (1, "call_2", "stage", "{\"n\":2}"));
        var registry = new InMemoryToolRegistry();
        registry.Register(new StageImageTool());
        var conversation = new List<ChatMessage>();

        await CollectAsync(new AgentLoopRequest
        {
            Conversation = conversation,
            Llm = client,
            ToolRegistry = registry,
            Tools = [new ToolDefinition { Name = "stage", Description = "тест" }],
            Context = NewContextWithStaging(),
        });

        var injected = conversation.FirstOrDefault(m => m.Role == ChatRole.User);
        Assert.NotNull(injected);
        Assert.Equal(2, injected!.Attachments!.Count);
    }

    [Fact]
    public async Task YieldUntilMessage_MixedBatch_RejectsYieldAndExecutesRemainingTool()
    {
        var client = new TwoCallLlmClient(
            (0, "yield", TerminalTools.YieldUntilMessage, "{}"),
            (1, "image", "stage", """{"n":1}"""));
        var registry = new InMemoryToolRegistry();
        registry.Register(new StageImageTool());
        var conversation = new List<ChatMessage>();

        var events = await CollectAsync(new AgentLoopRequest
        {
            Conversation = conversation,
            Llm = client,
            Profile = new AgentProfile { Id = "director" },
            ToolRegistry = registry,
            Tools = [new ToolDefinition { Name = "stage", Description = "test" }],
            Context = NewContextWithStaging(),
        });

        Assert.DoesNotContain(events, e => e is TerminalToolCalledEvent);
        Assert.Contains(conversation, m => m.ToolCallId == "yield" && m.Content.Contains("alone"));
        Assert.Contains(conversation, m => m.Role == ChatRole.User && m.Attachments?.Count == 1);
    }

    [Fact]
    public async Task StagedImages_TerminalToolInBatch_NoInjection()
    {
        // Терминальная тулза в том же батче завершает ход — инжекта нет
        // (код после батча недостижим: yield break внутри цикла).
        var client = new TwoCallLlmClient(
            (0, "call_1", "stage", "{\"n\":1}"),
            (1, "call_2", TerminalTools.SendMessage, "{\"to\":\"x\",\"text\":\"y\"}"));
        var registry = new InMemoryToolRegistry();
        registry.Register(new StageImageTool());
        var conversation = new List<ChatMessage>();

        var events = await CollectAsync(new AgentLoopRequest
        {
            Conversation = conversation,
            Llm = client,
            ToolRegistry = registry,
            Tools = [new ToolDefinition { Name = "stage", Description = "тест" }],
            Context = NewContextWithStaging(),
        });

        Assert.Contains(events, e => e is TerminalToolCalledEvent);
        Assert.DoesNotContain(conversation, m => m.Role == ChatRole.User);
    }

    [Fact]
    public async Task NoStaging_NoUserInjection()
    {
        // Обычный тулз (не стейджит) — user-сообщений в разговоре нет.
        var client = new ScriptedLlmClient();
        client.EnqueueToolCall("echo", "{\"text\":\"hi\"}");
        client.EnqueueText("Got it.");
        var registry = new InMemoryToolRegistry();
        registry.Register(new EchoTool());
        var conversation = new List<ChatMessage>();

        await CollectAsync(new AgentLoopRequest
        {
            Conversation = conversation,
            Llm = client,
            ToolRegistry = registry,
            Tools = [new ToolDefinition { Name = "echo", Description = "тест" }],
            Context = NewContext(),
        });

        Assert.DoesNotContain(conversation, m => m.Role == ChatRole.User);
    }

    /// <summary>
    /// LLM с несколькими tool-вызовами в ОДНОМ ответе (батч); на второй запрос —
    /// текстовый ответ (иначе цикл зациклится на бесконечных батчах).
    /// </summary>
    private sealed class TwoCallLlmClient : ILlmClient
    {
        private readonly (int Index, string Id, string Name, string Arguments)[] _calls;
        private bool _firstResponse = true;

        public TwoCallLlmClient(params (int Index, string Id, string Name, string Arguments)[] calls)
            => _calls = calls;

        public Task<int?> CountTokensAsync(string text, CancellationToken cancellationToken = default)
            => Task.FromResult<int?>(null);

        public async IAsyncEnumerable<LlmChunk> StreamAsync(
            LlmRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            if (_firstResponse)
            {
                _firstResponse = false;
                foreach (var (index, id, name, arguments) in _calls)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    yield return new LlmChunk
                    {
                        Kind = LlmChunkKind.ToolCallStart,
                        ToolCallIndex = index,
                        ToolCallId = id,
                        ToolCallName = name,
                    };
                    yield return new LlmChunk
                    {
                        Kind = LlmChunkKind.ToolCallArguments,
                        ToolCallIndex = index,
                        ArgumentsDelta = arguments,
                    };
                }

                yield return new LlmChunk { Kind = LlmChunkKind.Final, FinishReason = "tool_calls" };
                yield break;
            }

            yield return new LlmChunk { Kind = LlmChunkKind.ContentDelta, Text = "Готово." };
            yield return new LlmChunk { Kind = LlmChunkKind.Final, FinishReason = "stop" };
            await Task.CompletedTask;
        }
    }
}
