using System.Text.Json;
using Shoggoth.Core.Agents;
using Shoggoth.Core.Board;
using Shoggoth.Core.Chat;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.Slots;
using Shoggoth.Core.Testing;
using Shoggoth.Core.Tools;
using Shoggoth.Core.Tools.Management;
using Shoggoth.Infrastructure.Storage;

namespace Shoggoth.Core.Tests;

public sealed class ManagedTeamToolsTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("shoggoth_team_");
    private readonly FileEventLog _events;
    private readonly KanbanService _board;
    private readonly InMemoryToolRegistry _tools = new();
    private readonly ScriptedLlmClient _llm = new();
    private readonly AgentSupervisor _supervisor;
    private readonly AgentId _director;
    private readonly AgentId _lead;
    private readonly AgentId _peer;
    private readonly AgentId _worker;

    public ManagedTeamToolsTests()
    {
        _events = new FileEventLog(new JsonFileStore(_root.FullName));
        _board = new KanbanService(new JsonTaskBoard(new JsonFileStore(_root.FullName)), _events);
        var slots = new SlotManager([new ServerEndpoint { Id = "test", BaseUrl = "http://test/v1" }], _ => _llm);
        _supervisor = new AgentSupervisor(_tools, _events, _board, slots) { ManagedTeams = true };
        foreach (var role in new[] { AgentRole.Director, AgentRole.Manager, AgentRole.Worker })
            _supervisor.RegisterProfile(new AgentProfile { Id = role.ToString().ToLowerInvariant(), Role = role });
        ManagementTools.RegisterAll(_tools, _board, _supervisor, new PinnedFilesService(), new TaskHistoryService(_events));

        _director = _supervisor.Spawn("director", "Director");
        _lead = _supervisor.Spawn("manager", "Alpha", spawnedBy: _director);
        _peer = _supervisor.Spawn("manager", "Beta", spawnedBy: _director);
        _worker = _supervisor.Spawn("worker", "Coder", spawnedBy: _lead);
        var session = _supervisor.GetSession(_worker);
        session.LastReport = "worker-private";
        session.Conversation.Add(new() { Role = ChatRole.Assistant, Content = "worker-private" });
    }

    private Task<string> Call(AgentId actor, string tool, object args) =>
        _tools.ExecuteAsync(tool, JsonSerializer.Serialize(args), new ToolContext { AgentId = actor });

    [Fact]
    public async Task ListAndDiagnosticsShowOnlyDirectSubordinates()
    {
        var directorList = await Call(_director, "list_agents", new { });
        Assert.Contains("Alpha", directorList);
        Assert.Contains("Beta", directorList);
        Assert.DoesNotContain(_worker.Value, directorList);
        Assert.DoesNotContain("worker-private", directorList);
        var managerList = await Call(_lead, "list_agents", new { });
        Assert.Contains("Coder", managerList);
        Assert.Contains("worker-private", managerList);
        Assert.DoesNotContain("Beta", managerList);
        Assert.DoesNotContain("Director", managerList);
        Assert.Equal("Агентов нет.", await Call(_peer, "list_agents", new { }));
        Assert.Equal("Агентов нет.", await Call(AgentId.New(), "list_agents", new { }));
        Assert.Contains("worker-private", await Call(_lead, "read_agent", new { agent = "Coder" }));
        Assert.Contains("worker-private", await Call(_lead, "agent_status", new { agent = _worker.Value }));
    }

    [Theory]
    [InlineData("read_agent")]
    [InlineData("agent_status")]
    [InlineData("list_agents")]
    public async Task ManagerHistoryDoesNotLeakWorkerMessagesToDirector(string tool)
    {
        var manager = _supervisor.GetSession(_lead);
        manager.LastReport = "[RESULT] T-1 verified\nworker-private";
        manager.LastError = "worker-private";
        manager.Conversation.Add(new() { Role = ChatRole.User, Content = "worker-private" });
        var result = await Call(_director, tool, new { agent = _lead.Value });
        Assert.DoesNotContain("worker-private", result);
        Assert.Contains("T-1 verified", result);
    }

    [Theory]
    [InlineData("read_agent")]
    [InlineData("agent_status")]
    [InlineData("set_slot_priority")]
    [InlineData("set_workdir")]
    [InlineData("assign_task")]
    [InlineData("kill_agent")]
    [InlineData("send_to_agent")]
    [InlineData("pin_file")]
    [InlineData("unpin_file")]
    public async Task ForeignTargetsLookUnavailableAndRemainUntouched(string tool)
    {
        var task = _board.Create("Build");
        object Args(string agent) => new
        {
            agent, priority = 7, work_dir = _root.FullName, task_id = task.Id, text = "hello", path = "a.txt"
        };
        var unavailable = await Call(_director, tool, Args("unknown"));
        Assert.StartsWith("Error:", unavailable);
        foreach (var actor in new[] { _director, _peer, AgentId.New() })
            foreach (var reference in new[] { "Coder", _worker.Value, "agent:" + _worker.Value, _worker.Value[..6] })
                Assert.Equal(unavailable, await Call(actor, tool, Args(reference)));
        var worker = _supervisor.GetSession(_worker);
        Assert.Null(worker.WorkDir);
        Assert.Null(worker.Agent.CurrentTaskId);
        Assert.Equal(0, worker.Agent.SlotPriority);
        Assert.Empty(worker.Inbox);
        Assert.Null(_board.Find(task.Id)!.Assignee);
    }

    [Fact]
    public async Task ManagerCanControlOwnWorkerAndUseDuplicateNameInsideTeam()
    {
        var other = _supervisor.Spawn("worker", "Coder", spawnedBy: _peer);
        await Call(_lead, "set_slot_priority", new { agent = "Coder", priority = 7 });
        await Call(_peer, "set_slot_priority", new { agent = "Coder", priority = 8 });
        Assert.Equal(7, _supervisor.GetSession(_worker).Agent.SlotPriority);
        Assert.Equal(8, _supervisor.GetSession(other).Agent.SlotPriority);
        var card = _board.Create("Build");
        await Call(_lead, "assign_task", new { agent = _worker.Value, task_id = card.Id });
        Assert.Equal(_worker, _board.Find(card.Id)!.Assignee);
        await Call(_peer, "kill_agent", new { agent = "agent:" + other.Value });
        Assert.Null(_supervisor.FindSession(other));
        Assert.NotNull(_supervisor.FindSession(_worker));
    }

    [Fact]
    public async Task OnlyAdjacentAgentsCanMessageAndManagerSendsABrief()
    {
        Task<string> Send(AgentId source, AgentId target, string text) =>
            Call(source, "send_to_agent", new { agent = "agent:" + target.Value, text });
        Assert.StartsWith("Error:", await Send(_worker, _director, "bypass"));
        Assert.StartsWith("Error:", await Send(_worker, _peer, "bypass"));
        Assert.StartsWith("Error:", await Send(_lead, _peer, "bypass"));
        Assert.StartsWith("Error:", await Send(_lead, _director, "[PROGRESS] still busy"));
        Assert.Empty(_supervisor.GetSession(_director).Inbox);
        await Send(_director, _lead, "Arrange");
        await Send(_lead, _worker, "Implement");
        await Send(_worker, _lead, "worker-private");
        await Send(_lead, _director, "[BLOCKED] T-3 permission\nworker-private");
        Assert.Equal("Implement", Assert.Single(_supervisor.GetSession(_worker).Inbox).Text);
        Assert.Equal(new[] { "Arrange", "worker-private" }, _supervisor.GetSession(_lead).Inbox.Select(m => m.Text));
        var received = Assert.Single(_supervisor.GetSession(_director).Inbox).Text;
        Assert.Contains("T-3 permission", received);
        Assert.DoesNotContain("worker-private", received);
    }

    [Fact]
    public async Task TeamModeRejectsOneShotDelegationBeforeItRuns()
    {
        _llm.EnqueueText("Unexpected").EnqueueText("Unexpected");
        foreach (var (actor, profile) in new[] { (_director, "manager"), (_lead, "worker") })
        {
            var result = await Call(actor, "delegate_task", new { profile, task = "build" });
            Assert.StartsWith("Error:", result);
            Assert.Contains("spawn_agent", result);
        }
        Assert.Empty(_llm.Requests);
        Assert.Equal(4, _supervisor.Sessions.Count);
    }

    public void Dispose()
    {
        _events.Dispose();
        _root.Delete(recursive: true);
    }
}
