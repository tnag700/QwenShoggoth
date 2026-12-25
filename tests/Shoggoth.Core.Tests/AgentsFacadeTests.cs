using Shoggoth.Core.Agents;
using Shoggoth.Core.Chat;
using Shoggoth.Core.Events;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.Scripts;
using Shoggoth.Core.Slots;
using Shoggoth.Core.Testing;
using Shoggoth.Core.Todo;
using Shoggoth.Core.Tools;
using Shoggoth.Infrastructure.Storage;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// Фасад agents (SCRIPT_BUNDLES волна 1): V2-поверхность паритетна V1-тулзам —
/// tool-политика профиля вызывающего + доменные guardrails (иерархия ролей,
/// лока нод). Матрица «кто что может» — механически, не в промпте.
/// </summary>
public class AgentsFacadeTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "shoggoth_scripts_" + Guid.NewGuid().ToString("N")[..8]);
    private readonly JsonFileStore _store;
    private readonly FileEventLog _events;
    private readonly InMemoryToolRegistry _tools = new();
    private readonly ScriptedLlmClient _llm = new();
    private readonly AgentSupervisor _supervisor;
    private readonly TodoService _todos;

    public AgentsFacadeTests()
    {
        _store = new JsonFileStore(_root);
        _events = new FileEventLog(_store);
        var slots = new SlotManager(
            [new ServerEndpoint { Id = "test", BaseUrl = "http://test/v1" }],
            _ => _llm);
        _supervisor = new AgentSupervisor(_tools, _events, slots);
        _todos = new TodoService(new FileAgentStore(_store), _events);
        _supervisor.RegisterProfile(new AgentProfile
        {
            Id = "worker", Name = "Worker", SystemPrompt = "w", Role = AgentRole.Worker,
        });
        _supervisor.RegisterProfile(new AgentProfile
        {
            Id = "director", Name = "Director", SystemPrompt = "d", Role = AgentRole.Director,
        });
        _supervisor.RegisterProfile(new AgentProfile
        {
            Id = "manager", Name = "Manager", SystemPrompt = "m", Role = AgentRole.Manager,
        });
    }

    private AgentHandle Caller(string profileId) =>
        new(_supervisor.Spawn(profileId, profileId + "-caller"));

    private AgentsFacade Facade(AgentHandle caller) =>
        new(_supervisor, _todos, caller.Id);

    [Fact]
    public void History_MatchesByBatchPosition_AndDoesNotExposeLiveMessages()
    {
        var facade = Facade(Caller("director"));
        var worker = Caller("worker");
        var conversation = _supervisor.GetSession(worker.Id).Conversation;
        var text = new string('x', 600) + "Timeout";
        conversation.AddRange([
            new ChatMessage
            {
                Id = 20, Role = ChatRole.Assistant, Reasoning = "private", PromptSnapshot = "private",
                Usage = new LlmUsage(100, 8),
                ToolCalls = [new ToolCall { Id = "dup", Name = "read_file" },
                    new ToolCall { Id = "dup", Name = "custom_tool", ArgumentsJson = "private" }]
            },
            new ChatMessage { Id = 21, Role = ChatRole.Tool, ToolCallId = "dup", Content = "one" },
            new ChatMessage
            {
                Id = 22, Role = ChatRole.Tool, ToolCallId = "dup", Content = text, DurationMs = 42,
                Evidence = new MessageEvidence(1, CallOutcome.Timeout, text.Length, text.Length)
            }
        ]);

        var history = facade.History("WORKER-caller");
        Assert.Equal(history.Statistics(), facade.History(worker).Statistics());
        conversation[^1].Content = "changed";
        Assert.Equal(3, history.Messages.Count);
        Assert.Equal(100, history.Messages[0].PromptTokens);
        Assert.Equal(8, history.Messages[0].CompletionTokens);
        Assert.Equal("read_file", history.Messages[1].Tool);
        Assert.Null(history.Messages[1].Outcome);
        var match = Assert.Single(history.Search("timeout"));
        Assert.Equal("custom_tool", match.Tool);
        Assert.Equal("Timeout", match.Outcome);
        Assert.Equal(42, match.DurationMs);
        Assert.Equal(text, history.Read(22));
        Assert.Null(history.Read(19));
        Assert.DoesNotContain(text, match.ToString());
        Assert.DoesNotContain("private", System.Text.Json.JsonSerializer.Serialize(history));
        Assert.Contains("toolResults=2 measured=1", history.Statistics());
        Assert.Contains("custom_tool=1", history.Statistics());
    }

    [Fact]
    public void History_WindowDoesNotPairOrphanWithEarlierCall()
    {
        var facade = Facade(Caller("director"));
        var worker = Caller("worker");
        var conversation = _supervisor.GetSession(worker.Id).Conversation;
        conversation.Add(new ChatMessage
        {
            Id = 10, Role = ChatRole.Assistant, ToolCalls = [new ToolCall { Id = "id", Name = "shell" }]
        });
        conversation.Add(new ChatMessage { Id = 11, Role = ChatRole.Tool, ToolCallId = "id" });
        for (var i = 1; i < EfficiencyHistory.Limit; i++)
            conversation.Add(new ChatMessage { Id = 11 + i, Role = ChatRole.User });

        var history = facade.History(worker);
        Assert.True(history.HasEarlierMessages);
        Assert.Equal(EfficiencyHistory.Limit, history.Messages.Count);
        Assert.Null(history.Read(10));
        Assert.Null(history.Messages[0].Tool);
        Assert.Contains("?=1", history.Statistics());
    }

    [Fact]
    public void History_RequiresReadAgent_ForBothOverloads()
    {
        var director = Caller("director");
        _supervisor.GetSession(director.Id).Profile.DeniedTools = [ToolNames.ReadAgent];
        var worker = Caller("worker");
        var facade = Facade(director);
        Assert.Throws<InvalidOperationException>(() => facade.History(worker));
        Assert.Throws<InvalidOperationException>(() => facade.History("worker-caller"));
    }

    [Fact]
    public async Task History_ToolRejectsWorkerAndRespectsDirectorPolicy()
    {
        var api = new AgentsApiTool(_supervisor, _todos);
        var worker = Caller("worker");
        var director = Caller("director");
        _supervisor.GetSession(director.Id).Profile.DeniedTools = [ToolNames.ReadAgent];
        const string query = """{"code":"return agents.History(\"worker-caller\");"}""";
        var denied = await api.ExecuteAsync(query, new ToolContext { AgentId = director.Id });
        Assert.StartsWith("Error:", denied);
        Assert.Contains("read_agent", denied);
        Assert.StartsWith("Error:", await api.ExecuteAsync(query, new ToolContext { AgentId = worker.Id }));
    }

    [Fact]
    public async Task History_ExamplesFromDescribeApi_RunAsDirector_AndStayOutOfCompactIndex()
    {
        var director = Caller("director");
        var worker = _supervisor.Spawn("worker", "W1", spawnedBy: director.Id);
        _supervisor.GetSession(worker).Conversation.AddRange([
            new ChatMessage { Id = 41, Role = ChatRole.Assistant, Usage = new LlmUsage(10, 7),
                ToolCalls = [new ToolCall { Id = "a", Name = "read_file" }] },
            new ChatMessage { Id = 42, Role = ChatRole.Tool, ToolCallId = "a", Content = "Timeout here" }
        ]);
        var context = new ToolContext { AgentId = director.Id };
        var docs = await new DescribeApiTool().ExecuteAsync("""{"domain":"agents.history"}""", context);
        var examples = docs.Split('\n').Where(line => line.StartsWith("return agents.History(")).ToArray();
        Assert.DoesNotContain("return agents.History(", DomainApiIndex.Render(AgentRole.Director));
        var api = new AgentsApiTool(_supervisor, _todos);
        var results = new List<string>();
        foreach (var code in examples)
        {
            var args = System.Text.Json.JsonSerializer.Serialize(new { code });
            results.Add(await api.ExecuteAsync(args, context));
        }

        Assert.Equal(6, results.Count);
        Assert.Contains("read_file=1", results[0]);
        Assert.Contains("#42 Tool read_file", results[1]);
        Assert.Equal("Timeout here", results[2]);
        Assert.Equal("42", results[3]);
        Assert.Equal("Timeout here", results[4]);
        Assert.Equal("7", results[5]);
    }

    [Fact]
    public async Task Spawn_DirectorCaller_CreatesWorker()
    {
        var caller = Caller("director");
        var handle = await Facade(caller).Spawn(new SpawnSpec { ProfileId = "worker", Name = "W1" });

        var session = _supervisor.Sessions.First(s => s.Agent.Id == handle.Id);
        Assert.Equal("W1", session.Agent.Name);
        Assert.Equal(caller.Id, session.Agent.SpawnedBy);
    }

    [Fact]
    public async Task Spawn_ManagerCaller_CreatesWorker()
    {
        var caller = Caller("manager");
        var handle = await Facade(caller).Spawn(new SpawnSpec { ProfileId = "worker" });
        Assert.True(_supervisor.IsAgentAlive(handle.Id));
    }

    [Fact]
    public async Task Spawn_WorkerCaller_DeniedByHierarchy()
    {
        var caller = Caller("worker");
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => Facade(caller).Spawn(new SpawnSpec { ProfileId = "worker" }));
    }

    [Fact]
    public async Task Spawn_DeniedByToolPolicy_ParityWithV1()
    {
        // Паритет с V1: DeniedTools профиля блокируют V2-поверхность так же,
        // как блокируют тулзу spawn_agent.
        _supervisor.RegisterProfile(new AgentProfile
        {
            Id = "dir2", Name = "Dir2", SystemPrompt = "d", Role = AgentRole.Director,
            DeniedTools = [ToolNames.SpawnAgent],
        });
        var caller = new AgentHandle(_supervisor.Spawn("dir2", "dir2-caller"));

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => Facade(caller).Spawn(new SpawnSpec { ProfileId = "worker" }));
    }

    [Fact]
    public void SetTodo_Self_Allowed()
    {
        var caller = Caller("worker");
        Facade(caller).SetTodo(caller, ["херачим", "ещё херачим"]);

        var list = _todos.Get(caller.Id);
        Assert.NotNull(list);
        Assert.Equal(2, list!.Items.Count);
    }

    [Fact]
    public void SetTodo_Other_WorkerDenied()
    {
        var caller = Caller("worker");
        var other = Caller("worker");

        Assert.Throws<InvalidOperationException>(() => Facade(caller).SetTodo(other, ["x"]));
    }

    [Fact]
    public void SetTodo_Other_DirectorAllowed()
    {
        var caller = Caller("director");
        var other = Caller("worker");

        Facade(caller).SetTodo(other, ["план от директора"]);
        Assert.NotNull(_todos.Get(other.Id));
    }

    [Fact]
    public async Task Kill_Locked_Denied_ParityWithTool()
    {
        var caller = Caller("director");
        var target = Caller("worker");
        _supervisor.Sessions.First(s => s.Agent.Id == target.Id).Agent.Locked = true;

        await Assert.ThrowsAsync<InvalidOperationException>(() => Facade(caller).Kill(target));
    }

    [Fact]
    public async Task Find_By_Id_And_Name_CaseInsensitive()
    {
        var caller = Caller("director");
        var facade = Facade(caller);
        var handle = await facade.Spawn(new SpawnSpec { ProfileId = "worker", Name = "W1" });

        Assert.Equal(handle.Id, facade.Find(handle.Id.Value)!.Id);
        Assert.Equal(handle.Id, facade.Find("w1")!.Id);
        Assert.Null(facade.Find("nobody"));
    }

    [Fact]
    public async Task SetTodo_ByStringId_DirectorAllowed_ParityWithHandle()
    {
        var caller = Caller("director");
        var other = Caller("worker");
        var facade = Facade(caller);

        facade.SetTodo(other.Id.Value, ["план по id"]);
        Assert.Equal("план по id", _todos.Get(other.Id)!.Items[0].Content);

        // имя (профиль worker спавнится как «worker-caller») — та же семантика, что у V1 send_agent
        facade.SetTodo("WORKER-CALLER", ["план по имени"]);
        Assert.Equal("план по имени", _todos.Get(other.Id)!.Items[0].Content);
    }

    [Fact]
    public void Send_ByStringId_ReachesInbox()
    {
        var caller = Caller("director");
        var target = Caller("worker");

        Facade(caller).Send(target.Id.Value, "hello");

        var session = _supervisor.Sessions.First(s => s.Agent.Id == target.Id);
        Assert.Contains(session.Inbox, m => m.Text == "hello");
    }

    [Fact]
    public async Task Get_ByStringId_ReturnsInfo_AndNullWhenNotFound()
    {
        var caller = Caller("director");
        var facade = Facade(caller);
        var handle = await facade.Spawn(new SpawnSpec { ProfileId = "worker", Name = "W1" });

        Assert.Equal("W1", facade.Get(handle.Id.Value)!.Name);
        Assert.Null(facade.Get("nobody"));
    }

    [Fact]
    public async Task Kill_ByStringId_Kills()
    {
        var caller = Caller("director");
        var target = Caller("worker");

        Assert.True(await Facade(caller).Kill(target.Id.Value));
        Assert.False(_supervisor.IsAgentAlive(target.Id));
    }

    [Fact]
    public void StringOverloads_NotFound_ThrowClearError()
    {
        var caller = Caller("director");
        var facade = Facade(caller);

        var ex = Assert.Throws<InvalidOperationException>(() => facade.Send("nobody", "hi"));
        Assert.Contains("nobody", ex.Message);
    }

    [Fact]
    public void AgentHandle_ImplicitConversion_FromAgentId()
    {
        AgentHandle handle = new AgentId("1d60c680");
        Assert.Equal("1d60c680", handle.Id.Value);
    }

    [Fact]
    public async Task ListAndGet_SnapshotAgents()
    {
        var caller = Caller("director");
        var handle = await Facade(caller).Spawn(new SpawnSpec { ProfileId = "worker", Name = "W1" });

        var facade = Facade(caller);
        Assert.Contains(facade.List(), info => info.Id == handle.Id && info.Name == "W1");
        Assert.Equal("Worker", facade.Get(handle)!.Role);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // temp-каталог может быть занят антивирусом — не роняем тест-прогон
        }
    }
}