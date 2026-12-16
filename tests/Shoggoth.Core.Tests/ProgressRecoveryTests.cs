using Shoggoth.Core.Agents;
using Shoggoth.Core.Chat;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Testing;
using Shoggoth.Core.Tools;

namespace Shoggoth.Core.Tests;

public class ProgressRecoveryTests
{
    private const string Revision = """{"previous":"Bad entry point","alternative":"Wrong bitmap layout","check_tool":"grep","expected":"Two definitions of width"}""";
    private const string Read = """{"path":"src/main.s","offset":141,"limit":10}""";
    private sealed class Counter(string name) : ITool
    {
        public int Count;
        public ToolDefinition Definition { get; } = new()
        {
            Name = name, Description = "Test", ParametersJsonSchema = """{"type":"object"}"""
        };
        public Task<string> ExecuteAsync(string argumentsJson, ToolContext context, CancellationToken cancellationToken = default)
        {
            Count++;
            return Task.FromResult("same output");
        }
    }

    private readonly Counter _read = new("read_file"), _check = new("grep");
    private readonly ScriptedLlmClient _client = new();
    private readonly List<ChatMessage> _history = [];

    private void Repeat()
    {
        for (int i = 0; i < 3; i++) _client.EnqueueToolCall("read_file", Read);
    }

    private async Task<List<AgentEvent>> Run(bool managed = true, bool realRead = false)
    {
        var tools = new InMemoryToolRegistry();
        tools.Register(realRead ? new Shoggoth.Core.Tools.Files.ReadFileTool(new()) : _read);
        tools.Register(_check);
        var request = new AgentLoopRequest
        {
            ManagedTeams = managed, Llm = _client, Conversation = _history, MaxEmptyRerolls = -1,
            Context = new ToolContext { AgentId = AgentId.New() },
            ToolRegistry = tools, Tools = tools.Definitions, MaxToolCalls = -1, MaxIterations = -1
        };
        var events = new List<AgentEvent>();
        await foreach (var e in new AgentLoop().RunAsync(request)) events.Add(e);
        Assert.Equal(_history.SelectMany(m => m.ToolCalls).Select(c => c.Id),
            _history.Where(m => m.Role == ChatRole.Tool).Select(m => m.ToolCallId));
        return events;
    }

    [Fact]
    public async Task RequiresNewHypothesisThenRunsThePromisedCheck()
    {
        Repeat();
        _client.EnqueueToolCall("revise_hypothesis", Revision).EnqueueToolCall("grep", "{}").EnqueueText("tested");
        var events = await Run();
        Assert.Equal("revise_hypothesis", Assert.Single(_client.Requests[3].Tools).Name);
        Assert.Equal("grep", Assert.Single(_client.Requests[4].Tools).Name);
        Assert.Equal(1, _check.Count);
        Assert.Contains(events, e => e is AgentDoneEvent { FinalText: "tested" });
        Assert.Contains(_history, m => m.Role == ChatRole.User && m.Content.Contains("revise_hypothesis"));
    }

    [Theory]
    [InlineData("text")]
    [InlineData("empty")]
    [InlineData("send_message")]
    [InlineData("read_file")]
    [InlineData("no-change")]
    [InlineData("unknown")]
    [InlineData("malformed")]
    public async Task NoEscapeOrUnlimitedRetriesDuringRevision(string action)
    {
        Repeat();
        for (int i = 0; i < 2; i++)
        {
            if (action is "text" or "empty") _client.EnqueueText(action == "text" ? "done" : "");
            else if (action == "no-change") _client.EnqueueToolCall("revise_hypothesis", Revision.Replace("Wrong bitmap layout", "BAD entry POINT!"));
            else if (action == "unknown") _client.EnqueueToolCall("revise_hypothesis", Revision.Replace("grep", "shell"));
            else if (action == "malformed") _client.EnqueueToolCall("revise_hypothesis", "[");
            else _client.EnqueueToolCall(action, Read);
        }
        var events = await Run();
        Assert.Equal(3, _read.Count);
        Assert.DoesNotContain(events, e => e is TerminalToolCalledEvent or AgentDoneEvent or TokenEvent);
        Assert.StartsWith("[LOOP]", Assert.Single(events.OfType<AgentErrorEvent>()).Message);
        Assert.Equal(5, _client.Requests.Count);
    }

    [Fact]
    public async Task CannotClaimSuccessBeforeThePromisedCheck()
    {
        Repeat();
        _client.EnqueueToolCall("revise_hypothesis", Revision).EnqueueText("done").EnqueueToolCall("read_file", Read);
        var events = await Run();
        Assert.Equal(3, _read.Count);
        Assert.DoesNotContain(events, e => e is AgentDoneEvent or TokenEvent);
        Assert.Single(events.OfType<AgentErrorEvent>());
    }

    [Fact]
    public async Task RelapseEndsTurnInsteadOfGrantingEndlessReplans()
    {
        Repeat();
        _client.EnqueueToolCall("revise_hypothesis", Revision).EnqueueToolCall("grep", "{}");
        Repeat();
        var events = await Run();
        Assert.StartsWith("[LOOP]", Assert.Single(events.OfType<AgentErrorEvent>()).Message);
        Assert.DoesNotContain(events, e => e is AgentDoneEvent);
    }

    [Fact]
    public async Task RepeatedUnreadableCheckCannotUnlockReporting()
    {
        for (int i = 0; i < 3; i++) _client.EnqueueToolCall("grep", "{}");
        _client.EnqueueToolCall("revise_hypothesis", Revision.Replace("grep","read_file"))
            .EnqueueToolCall("read_file", Read).EnqueueToolCall("read_file", Read).EnqueueText("done");
        var events = await Run(realRead: true);
        Assert.Single(events.OfType<AgentErrorEvent>());
        Assert.DoesNotContain(events, e => e is AgentDoneEvent);
    }

    [Fact]
    public async Task CannotRepeatSameToolByChangingCase()
    {
        for (int i = 0; i < 3; i++) _client.EnqueueToolCall("READ_FILE", Read);
        _client.EnqueueToolCall("revise_hypothesis", Revision.Replace("grep", "read_file"))
            .EnqueueToolCall("read_file", Read).EnqueueText("done");
        var events = await Run();
        Assert.Equal(3, _read.Count);
        Assert.Single(events.OfType<AgentErrorEvent>());
    }

    [Fact]
    public async Task PreviouslySeenEvidenceIsNotANewCheck()
    {
        _client.EnqueueToolCall("grep", "{}");
        Repeat();
        _client.EnqueueToolCall("revise_hypothesis", Revision)
            .EnqueueToolCall("grep", "{}").EnqueueToolCall("grep", "{}").EnqueueText("done");
        var events = await Run();
        Assert.Single(events.OfType<AgentErrorEvent>());
        Assert.DoesNotContain(events, e => e is AgentDoneEvent);
    }

    [Fact]
    public async Task LegacyModeDoesNotInterrupt()
    {
        Repeat();
        _client.EnqueueText("done");
        Assert.Contains(await Run(false), e => e is AgentDoneEvent { FinalText: "done" });
    }
}
