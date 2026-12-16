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
using Stage = Shoggoth.Core.Board.TaskStatus;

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
        _worker = _supervisor.Spawn("worker", "Coder", spawnedBy: _lead, humanInitiated: true);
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
        var other = _supervisor.Spawn("worker", "Coder", spawnedBy: _peer, humanInitiated: true);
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

    [Theory]
    [InlineData(true, null)]
    [InlineData(false, "  ")]
    [InlineData(false, null)]
    public async Task ManagerCannotReplaceTaskIdWithAMessage(bool persistent, string? taskId)
    {
        var result = await Call(_lead, "spawn_agent", new
        {
            profile_id = "worker", task_id = taskId, persistent, first_message = "fix T-3"
        });
        Assert.StartsWith("Error:", result);
        Assert.Contains("task_id", result);
        Assert.Equal(4, _supervisor.Sessions.Count);
    }

    [Theory]
    [InlineData(Stage.Blocked)]
    [InlineData(Stage.Review)]
    [InlineData(Stage.Done)]
    public async Task UnavailableCardCannotStartAWorkerOrWakeAnExistingOne(Stage status)
    {
        var task = _board.Create("Unavailable");
        if (status == Stage.Done)
            _board.Move(task.Id, Stage.Review, "human");
        _board.Move(task.Id, status, "human");
        Assert.StartsWith("Error:", await Call(_lead, "spawn_agent", new { profile_id = "worker", task_id = task.Id }));
        Assert.StartsWith("Error:", await Call(_lead, "assign_task", new { agent = "Coder", task_id = task.Id }));
        Assert.Equal(4, _supervisor.Sessions.Count);
        Assert.Null(_board.Find(task.Id)!.Assignee);
        Assert.Empty(_supervisor.GetSession(_worker).Inbox);
    }

    [Fact]
    public async Task RejectedAdmissionReportsToolFailure()
    {
        var card = _board.Create("Unavailable");
        _board.Move(card.Id, Stage.Blocked, "human");
        var context = new ToolContext { AgentId = _lead };
        await _tools.ExecuteAsync("spawn_agent", """{"profile_id":"worker"}""", context);
        Assert.Equal(ToolFailure.Operation, context.Failure);
        var retry = new ToolContext { AgentId = _lead };
        await _tools.ExecuteAsync("assign_task", JsonSerializer.Serialize(new { agent = "Coder", task_id = card.Id }), retry);
        Assert.Equal(ToolFailure.Operation, retry.Failure);
    }

    [Fact]
    public async Task SpawnCannotStealFromAnIdleOwnerOrStartBeforeDependencies()
    {
        var task = _board.Create("In use");
        var next = _board.Create("Depends on it", dependencies: [task.Id]);
        await _supervisor.AssignTask(_worker, task.Id, notify: false);
        foreach (var id in new[] { next.Id, task.Id, "T-404" })
            Assert.StartsWith("Error:", await Call(_peer, "spawn_agent", new { profile_id = "worker", task_id = id }));
        Assert.Equal(4, _supervisor.Sessions.Count);
        Assert.Equal(_worker, _board.Find(task.Id)!.Assignee);
        Assert.Equal(task.Id, _supervisor.GetSession(_worker).Agent.CurrentTaskId);
        Assert.Null(_board.Find(next.Id)!.Assignee);
    }

    [Fact]
    public async Task DeadOwnerCanBeReplacedButUnknownOwnerIsPreserved()
    {
        var card = _board.Create("Active");
        var orphan = _board.Create("Unrestored");
        var unknown = AgentId.New();
        _board.Assign(orphan.Id, unknown, "human");
        await _supervisor.AssignTask(_worker, card.Id, notify: false);
        Assert.True(await _supervisor.Kill(_worker));
        Task<string> Start(string id) => Call(_lead, "spawn_agent", new { profile_id = "worker", task_id = id });
        Assert.StartsWith("Error:", await Start(orphan.Id));
        Assert.Equal(unknown, _board.Find(orphan.Id)!.Assignee);
        Assert.DoesNotContain("Error:", await Start(card.Id));
        var next = Assert.Single(_supervisor.Sessions, s => s.Agent.CurrentTaskId == card.Id);
        Assert.NotEqual(_worker, next.Agent.Id);
        Assert.Equal(next.Agent.Id, _board.Find(card.Id)!.Assignee);
    }

    [Fact]
    public async Task RestoreAllowsReplacingOnlyPersistedDeadOwners()
    {
        var store = new FileAgentStore(new JsonFileStore(_root.FullName));
        var slots = new SlotManager([new ServerEndpoint { Id = "test", BaseUrl = "http://test/v1" }], _ => _llm);
        var supervisor = new AgentSupervisor(_tools, _events, _board, slots, store) { ManagedTeams = true };
        supervisor.RegisterProfile(new AgentProfile { Id = "worker", Role = AgentRole.Worker });
        supervisor.RegisterProfile(new AgentProfile { Id = "manager", Role = AgentRole.Manager });
        var manager = supervisor.Spawn("manager", "Alpha");
        var task = _board.Create("Release");
        var skipped = _board.Create("Missing profile");
        var id = AgentId.New();
        store.SaveState(new() { Id = id.Value, ProfileId = "missing", CurrentTaskId = skipped.Id });
        _board.Assign(skipped.Id, id, "human");
        Task<AgentId> Start(AgentSupervisor target, string card) =>
            target.SpawnAndAssignAsync("worker", "Work", true, card, "manager", spawnedBy: manager, notify: false);
        var prior = await Start(supervisor, task.Id);
        Assert.True(await supervisor.Kill(prior));
        var restored = new AgentSupervisor(_tools, _events, _board, slots, store) { ManagedTeams = true };
        restored.RegisterProfile(new AgentProfile { Id = "manager", Role = AgentRole.Manager });
        restored.RegisterProfile(new AgentProfile { Id = "worker", Role = AgentRole.Worker });
        Assert.Equal(1, restored.RestoreSessions());
        await Assert.ThrowsAsync<InvalidOperationException>(() => Start(restored, skipped.Id));
        Assert.Equal(id, _board.Find(skipped.Id)!.Assignee);
        var replacement = await Start(restored, task.Id);
        Assert.Equal(replacement, _board.Find(task.Id)!.Assignee);
        Assert.Equal(task.Id, store.LoadState(replacement.Value)!.CurrentTaskId);
    }

    [Fact]
    public void CommitRejectsChangesAfterPreflightBeforePublishingWorker()
    {
        var card = _board.Create("Available");
        var published = false;
        var admission = new KanbanService.WorkerAdmission(() => published = true, null);
        admission.Check(card);
        _board.Move(card.Id, Stage.Blocked, "human");
        Assert.Throws<InvalidOperationException>(() =>
            _board.Assign(card.Id, AgentId.New(), "manager", out _, admission));
        Assert.False(published);
        Assert.Null(_board.Find(card.Id)!.Assignee);
        _board.Move(card.Id, Stage.Backlog, "human");
        var claimed = _board.Assign(card.Id, _worker, "human");
        Assert.Throws<InvalidOperationException>(() =>
            _board.Assign(card.Id, AgentId.New(), "manager", out _, admission));
        Assert.False(published);
        Assert.Equal(_worker, _board.Find(card.Id)!.Assignee);
        Assert.Equal(claimed!.Revision, _board.Find(card.Id)!.Revision);
    }

    [Fact]
    public async Task CardIsLinkedBeforeAnyWorkerIsVisibleAndOnlyOneRacingManagerWins()
    {
        var card = _board.Create("Ready");
        _board.Move(card.Id, Stage.InProgress, "owner");
        var unassigned = new System.Collections.Concurrent.ConcurrentQueue<AgentId>();
        _supervisor.SessionsChanged += () =>
        {
            foreach (var candidate in _supervisor.Sessions.Where(x => x.Agent.Name == "new"))
                if (candidate.Agent.CurrentTaskId != card.Id || _board.Find(card.Id)!.Assignee != candidate.Agent.Id)
                    unassigned.Enqueue(candidate.Agent.Id);
        };
        var race = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<string> Start(AgentId actor)
        {
            await race.Task;
            return await Call(actor, "spawn_agent", new { profile_id = "worker", name = "new", task_id = card.Id });
        }
        var candidates = new[] { Start(_lead), Start(_peer) };
        race.SetResult();
        var answers = await Task.WhenAll(candidates);
        Assert.Single(answers, text => text.StartsWith("Error:"));
        Assert.Empty(unassigned);
        var owner = Assert.Single(_supervisor.Sessions, s => s.Agent.Name == "new");
        Assert.Equal(owner.Agent.Id, _board.Find(card.Id)!.Assignee);
        Assert.Single(owner.Inbox);
    }

    [Fact]
    public async Task FailedPreparationNeverPublishesAWorker()
    {
        var task = _board.Create("Bad repo", repo: "unconfigured");
        var announced = false;
        _supervisor.SessionsChanged += () => announced |= _supervisor.Sessions.Count > 4;
        Assert.StartsWith("Error:", await Call(_lead, "spawn_agent", new { profile_id = "worker", task_id = task.Id }));
        Assert.False(announced);
        Assert.Equal(4, _supervisor.Sessions.Count);
        Assert.Null(_board.Find(task.Id)!.Assignee);
    }

    [Fact]
    public void RawSpawnCannotLeaveAWorkerWithoutAnAssignment()
    {
        var task = _board.Create("Exists");
        Assert.Throws<InvalidOperationException>(() => _supervisor.Spawn("worker", "Extra", spawnedBy: _lead));
        Assert.Throws<InvalidOperationException>(() => _supervisor.Spawn("worker", "Extra", taskId: task.Id, spawnedBy: _lead));
        Assert.Null(_board.Find(task.Id)!.Assignee);
        Assert.Equal(4, _supervisor.Sessions.Count);
    }

    public void Dispose()
    {
        _events.Dispose();
        _root.Delete(recursive: true);
    }
}
