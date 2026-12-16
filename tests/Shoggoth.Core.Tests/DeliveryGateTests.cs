using Shoggoth.Core.Agents;
using Shoggoth.Core.Board;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.Slots;
using Shoggoth.Core.Testing;
using Shoggoth.Core.Tools;
using Shoggoth.Infrastructure.Storage;
using Stage = Shoggoth.Core.Board.TaskStatus;

namespace Shoggoth.Core.Tests;

public sealed class DeliveryGateTests : IDisposable
{
    private sealed class Producer : IProjectBuild
    {
        public bool RequiresRuntime => true;
        public BuildProof Proof = new("A", true, "PE64");
        public string Digest() => Proof.Digest;
        public Task<BuildProof> CheckAsync(CancellationToken ct) => Task.FromResult(Proof);
    }

    [Fact]
    public async Task BrokenRuntimeOnApprovalReturnsWorkToManagerAndCannotSendDuplicate()
    {
        var lead = _supervisor.Spawn("manager", "QA", spawnedBy: _director);
        var id = _board.Create("delivery").Id;
        var worker = await _supervisor.SpawnAndAssignAsync("worker", "Verifier", false, id, "manager",
            spawnedBy: lead, notify: false);
        _board.Move(id, Stage.Review, "agent");
        _compiler.Proof = new("A", false, "0xC0000005", false);
        var git = new Shoggoth.Infrastructure.Git.GitService();
        var service = new Shoggoth.Core.Review.ReviewService(_board,
            new Shoggoth.Core.Git.GitWorkspace(git, [], _root.FullName), git, _supervisor,
            new FileEventLog(new JsonFileStore(_root.FullName)));
        var result = await service.ReviewAsync(id, Shoggoth.Core.Review.ReviewVerdict.Approve, null, "director");
        Assert.False(result.Success);
        Assert.Contains("0xC0000005", result.Message);
        Assert.Equal(Stage.InProgress, _board.Find(id)!.Status);
        var repeated = await service.ReviewAsync(id, Shoggoth.Core.Review.ReviewVerdict.Approve, null, "director");
        Assert.False(repeated.Success);
        Assert.Single(_supervisor.GetSession(lead).Inbox);
        Assert.Empty(_supervisor.GetSession(worker).Inbox);
        Assert.Empty(_supervisor.GetSession(_director).Inbox);
    }

    [Fact]
    public async Task RecheckRevokesPreviousSuccessForSameSource()
    {
        _compiler.Proof = new("A", true, "ok", true);
        var monitor = _board.Builds!;
        var first = await monitor.CheckAsync(default);
        Assert.True(first.Success);
        _compiler.Proof = new("A", false, "0xC0000005", false);
        var repeated = await monitor.CheckAsync(default, force: true);
        Assert.False(repeated.Success);
        Assert.Same(repeated, monitor.Current);
    }

    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("shoggoth-delivery-");
    private readonly Producer _compiler = new();
    private readonly KanbanService _board;
    private readonly AgentSupervisor _supervisor;
    private readonly ScriptedLlmClient _model = new();
    private readonly AgentId _director;

    public DeliveryGateTests()
    {
        var store = new JsonFileStore(_root.FullName);
        var events = new FileEventLog(store);
        _board = new KanbanService(new JsonTaskBoard(store), events) { Builds = new(_compiler) };
        var slots = new SlotManager([new ServerEndpoint { Id = "local", BaseUrl = "http://test/v1" }], _ => _model);
        _supervisor = new AgentSupervisor(new InMemoryToolRegistry(), events, _board, slots) { ManagedTeams = true };
        foreach (var role in new[] { AgentRole.Worker, AgentRole.Manager, AgentRole.Director })
            _supervisor.RegisterProfile(new AgentProfile { Id = role.ToString().ToLowerInvariant(), Role = role, SystemPrompt = "test" });
        _director = _supervisor.Spawn("director", "Director");
    }

    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    public async Task ACompiledFileDoesNotSatisfyRuntimeContract(bool? ran)
    {
        _compiler.Proof = new("A", true, "PE64", ran);
        var id = _board.Create("delivery").Id;
        _board.Move(id, Stage.Review, "worker");
        var result = await _board.Builds!.CheckAsync(default);
        Assert.False(result.Success);
        Assert.Throws<InvalidOperationException>(() => _board.Move(id, Stage.Done, "director"));
        _model.EnqueueText("Всё готово.");
        var response = await _supervisor.RunTurnAsync(_director);
        Assert.StartsWith("Результат не принят", response.FinalText);
    }

    [Fact]
    public async Task RejectedDeliveryWakesResponsibleManagerOnlyOnceWithEvidence()
    {
        var lead = _supervisor.Spawn("manager", "QA", spawnedBy: _director);
        var id = _board.Create("delivery").Id;
        var worker = await _supervisor.SpawnAndAssignAsync("worker", "Verifier", false, id, "manager",
            spawnedBy: lead, notify: false);
        _compiler.Proof = new("A", true, "ok", true);
        await _board.Builds!.CheckAsync(default);
        _board.Move(id, Stage.Review, "agent");
        _board.Move(id, Stage.Done, "director");
        _compiler.Proof = new("B", false, "0xC0000005", false);
        var failed = await _board.Builds.CheckAsync(default);
        _supervisor.ReconcileDelivery(failed, wake: false);
        _supervisor.ReconcileDelivery(failed, wake: false);
        Assert.Equal(Stage.InProgress, _board.Find(id)!.Status);
        var message = Assert.Single(_supervisor.GetSession(lead).Inbox);
        Assert.Contains(id, message.Text);
        Assert.Contains("0xC0000005", message.Text);
        Assert.Empty(_supervisor.GetSession(_director).Inbox);
        Assert.Empty(_supervisor.GetSession(worker).Inbox);
    }

    public void Dispose() => _root.Delete(true);
}
