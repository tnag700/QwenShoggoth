using System.Text.Json;
using Shoggoth.Core.Agents;
using Shoggoth.Core.Board;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.Slots;
using Shoggoth.Core.Testing;
using Shoggoth.Core.Tools;
using Shoggoth.Infrastructure.Storage;
using Xunit;

namespace Shoggoth.Core.Tests;

public sealed class ManagedTeamRoutingTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("shoggoth-teams-");
    private readonly ScriptedLlmClient _model = new();
    private readonly AgentSupervisor _supervisor;
    private readonly AgentId _director;
    private readonly AgentId _manager;
    private readonly KanbanService _board;

    public ManagedTeamRoutingTests()
    {
        var store = new JsonFileStore(_root.FullName);
        var events = new FileEventLog(store);
        var board = _board = new KanbanService(new JsonTaskBoard(store), events);
        var slots = new SlotManager([new ServerEndpoint { Id = "local", BaseUrl = "http://test/v1" }], _ => _model);
        var registry = new InMemoryToolRegistry();
        registry.Register(new Shoggoth.Core.Tools.Files.WriteFileTool());
        registry.Register(new Shoggoth.Core.Tools.Files.ReadFileTool(new()));
        registry.Register(new Shoggoth.Core.Tools.Files.GrepTool(new()));
        _supervisor = new AgentSupervisor(registry, events, board, slots, defaultWorkDir: _root.FullName) { ManagedTeams = true };
        foreach (var role in new[] { AgentRole.Worker, AgentRole.Manager, AgentRole.Director })
        {
            _supervisor.RegisterProfile(new AgentProfile { Id = role == AgentRole.Director ? "director" : role.ToString(), Role = role, SystemPrompt = "Test" });
        }
        _director = _supervisor.Spawn("director", "Owner");
        _manager = _supervisor.Spawn("Manager", "Lead", spawnedBy: _director);
    }

    [Fact]
    public async Task TeamLeadReceivesBriefButWorkerOwnsCard()
    {
        var card = _board.Create("files");
        var manager = await _supervisor.SpawnAndAssignAsync("Manager", "Lead2", true, card.Id, "Director",
            spawnedBy: _director, notify: true);
        Assert.Contains(card.Id, Assert.Single(_supervisor.GetSession(manager).Inbox).Text);
        Assert.Null(_board.Find(card.Id)!.Assignee);
        Assert.Null(_supervisor.GetSession(manager).Agent.CurrentTaskId);
        var worker = await _supervisor.SpawnAndAssignAsync("Worker", "First", true, card.Id, "Lead2",
            spawnedBy: manager, notify: true);
        Assert.Equal(worker, _board.Find(card.Id)!.Assignee);
        var next = _board.Create("new");
        await Assert.ThrowsAsync<InvalidOperationException>(() => _supervisor.AssignTask(worker, next.Id));
        Assert.Null(_board.Find(next.Id)!.Assignee);
    }

    [Fact]
    public async Task ChangedHandlerCannotStealHalfAssignedCard()
    {
        var card = _board.Create("files");
        bool fired = false, denied = false;
        _board.Changed += () =>
        {
            if (fired) return;
            fired = true;
            try { _board.Assign(card.Id, AgentId.New(), "other"); }
            catch (InvalidOperationException) { denied = true; }
        };
        var first = await _supervisor.SpawnAndAssignAsync("Worker", "First", false, card.Id,
            "manager", spawnedBy: _manager, notify: false);
        Assert.True(denied);
        Assert.Equal(first, _board.Find(card.Id)!.Assignee);
    }

    [Fact]
    public async Task ReplacedWorkerCannotContinueWritingThroughMessages()
    {
        var card = _board.Create("files");
        var first = await _supervisor.SpawnAndAssignAsync("Worker", "First", false, card.Id,
            "manager", spawnedBy: _manager, notify: false);
        var second = _supervisor.Spawn("Worker", "Second", spawnedBy: _manager, humanInitiated: true);
        _model.EnqueueToolCall("write_file", """{"path":"before.txt","content":"ok"}""").EnqueueText("done");
        await _supervisor.RunTurnAsync(first);
        Assert.True(File.Exists(Path.Combine(_root.FullName, "before.txt")));
        await _supervisor.AssignTask(second, card.Id, notify: false);
        _model.EnqueueToolCall("WRITE_FILE", """{"path":"after.txt","content":"bad"}""").EnqueueText("done");
        await _supervisor.RunTurnAsync(first);
        Assert.False(File.Exists(Path.Combine(_root.FullName, "after.txt")));
    }

    [Fact]
    public async Task IdleHandoffDetachesOnlyPreviousOwner()
    {
        var card = _board.Create("old");
        var first = await _supervisor.SpawnAndAssignAsync("Worker", "First", false, card.Id,
            "manager", spawnedBy: _manager, notify: false);
        var second = _supervisor.Spawn("Worker", "Second", spawnedBy: _manager, humanInitiated: true);
        await _supervisor.AssignTask(second, card.Id, notify: false);
        Assert.Null(_supervisor.GetSession(first).Agent.CurrentTaskId);
        Assert.Equal(card.Id, _supervisor.GetSession(second).Agent.CurrentTaskId);
        Assert.Equal(second, _board.Find(card.Id)!.Assignee);
        _board.Assign(card.Id, null, "human");
        Assert.Null(_supervisor.GetSession(second).Agent.CurrentTaskId);
    }

    [Fact]
    public async Task NoReplacementDuringActiveOrQueuedWork()
    {
        var card = _board.Create("active");
        var first = await _supervisor.SpawnAndAssignAsync("Worker", "First", false, card.Id,
            "manager", spawnedBy: _manager, notify: false);
        var session = _supervisor.GetSession(first);
        Assert.True(session.TryBeginTurn());
        try
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                _supervisor.SpawnAndAssignAsync("Worker", "Extra", false, card.Id, "mgr", spawnedBy: _manager));
            Assert.Throws<InvalidOperationException>(() => _board.Assign(card.Id, null, "human"));
        }
        finally { session.EndTurn(); }
        _supervisor.Send(first, "queued", wake: false);
        Assert.Throws<InvalidOperationException>(() => _board.Assign(card.Id, AgentId.New(), "human"));
        Assert.Equal(first, _board.Find(card.Id)!.Assignee);
        Assert.False(session.Running);
    }

    [Fact]
    public void DirectorCannotSkipManagerButHumanCan()
    {
        Assert.Throws<InvalidOperationException>(() => _supervisor.Spawn("Worker", "Direct", spawnedBy: _director));
        Assert.Throws<InvalidOperationException>(() => _supervisor.Spawn("director", "Peer", spawnedBy: _director));
        Assert.Throws<InvalidOperationException>(() => _supervisor.Spawn("Worker", "Missing", spawnedBy: AgentId.New()));
        var manual = _supervisor.Spawn("Worker", "Manual", spawnedBy: _director, humanInitiated: true);
        Assert.Equal(_director, _supervisor.GetSession(manual).Agent.SpawnedBy);
    }

    [Fact]
    public async Task ManagerKeepsFullWorkerReportButDirectorGetsOnlyDecision()
    {
        var worker = _supervisor.Spawn("Worker", "internal-name", spawnedBy: _manager, humanInitiated: true);
        _model.EnqueueText("internal-report");
        await _supervisor.RunTurnAsync(worker);
        Assert.Empty(_supervisor.GetSession(_director).Inbox);
        Assert.Contains("internal-report", Assert.Single(_supervisor.GetSession(_manager).Inbox).Text);
        _model.EnqueueText("[DECISION] T-4 choose device\ninternal-dump");
        await _supervisor.RunTurnAsync(_manager);
        var message = Assert.Single(_supervisor.GetSession(_director).Inbox);
        Assert.Equal("[DECISION] T-4 choose device", message.Text);
        Assert.Contains("internal-dump", _supervisor.GetSession(_manager).LastReport);
        Assert.Contains(_model.Requests.Last().Messages, m => m.Content.Contains("[DECISION]"));
    }

    [Fact]
    public async Task WorkerFailureAndManagerProgressDoNotWakeDirector()
    {
        var worker = _supervisor.Spawn("Worker", "local", spawnedBy: _manager, humanInitiated: true);
        var failed = await _supervisor.RunTurnAsync(worker);
        Assert.NotNull(failed.Error);
        Assert.Contains("local", Assert.Single(_supervisor.GetSession(_manager).Inbox).Text);
        _model.EnqueueText("[PROGRESS] retrying");
        await _supervisor.RunTurnAsync(_manager);
        Assert.Empty(_supervisor.GetSession(_director).Inbox);
        Assert.Equal(_manager, _supervisor.GetSession(worker).Agent.SpawnedBy);
    }

    [Fact]
    public async Task ManagerFailureDoesReachDirector()
    {
        _model.EnqueueText("[RESULT] T-1 verified\ninternal-dump");
        await _supervisor.RunTurnAsync(_manager);
        Assert.True(_supervisor.GetSession(_director).Inbox.TryDequeue(out _));
        var failed = await _supervisor.RunTurnAsync(_manager);
        Assert.NotNull(failed.Error);
        var text = Assert.Single(_supervisor.GetSession(_director).Inbox).Text;
        Assert.Contains("Lead", text);
        Assert.Contains("[BLOCKED]", text);
        Assert.DoesNotContain("internal-dump", text);
    }

    [Fact]
    public async Task LegacyTerminalCannotBypassTeamMessaging()
    {
        var worker = _supervisor.Spawn("Worker", "private", spawnedBy: _manager, humanInitiated: true);
        _model.EnqueueToolCall("send_message", JsonSerializer.Serialize(new { to = _director.Value, text = "private" }))
            .EnqueueText("worker report");
        await _supervisor.RunTurnAsync(worker);
        Assert.Empty(_supervisor.GetSession(_director).Inbox);
        Assert.Contains("worker report", Assert.Single(_supervisor.GetSession(_manager).Inbox).Text);
        Assert.DoesNotContain(_model.Requests.First().Tools!, t => t.Name == "send_message");
    }

    [Fact]
    public async Task RemovedManagerDoesNotRedirectPrivateWorkerReportsToDirector()
    {
        var child = _supervisor.Spawn("Worker", "private", spawnedBy: _manager, humanInitiated: true);
        Assert.True(await _supervisor.Kill(_manager));
        Assert.NotEqual(_director, _supervisor.GetSession(child).Agent.SpawnedBy);
        _model.EnqueueText("internal-report");
        await _supervisor.RunTurnAsync(child);
        await _supervisor.RunTurnAsync(child);
        Assert.Empty(_supervisor.GetSession(_director).Inbox);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LoopGoesOnlyToImmediateParentWithSanitizedReason(bool worker)
    {
        File.WriteAllText(Path.Combine(_root.FullName, "sample"), "private-evidence");
        var id = worker ? await _supervisor.SpawnAndAssignAsync("Worker", "test", true,
            _board.Create("probe").Id, "manager", spawnedBy: _manager) : _manager;
        for (int i = 0; i < 3; i++)
            _model.EnqueueToolCall("read_file", """{"path":"sample","limit":5}""");
        _model.EnqueueText("done").EnqueueText("done");

        var turn = await _supervisor.RunTurnAsync(id);
        Assert.StartsWith("[LOOP]", turn.Error);
        var parent = _supervisor.GetSession(worker ? _manager : _director);
        var report = Assert.Single(parent.Inbox).Text;
        Assert.Contains("[LOOP]", report);
        Assert.Contains("гипотез", report);
        Assert.DoesNotContain("private-evidence", report);
        Assert.DoesNotContain("убей", report);
        if (worker) Assert.Empty(_supervisor.GetSession(_director).Inbox);
    }

    public void Dispose() => _root.Delete(true);
}
