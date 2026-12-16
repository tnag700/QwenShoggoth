using System.Text.Json;
using Shoggoth.Core.Board;
using Shoggoth.Core.Events;
using Shoggoth.Infrastructure.Storage;
using Stage = Shoggoth.Core.Board.TaskStatus;

namespace Shoggoth.Core.Tests;

public sealed class ResultInvalidationTests : IDisposable
{
    private sealed class Compiler : IProjectBuild
    {
        public string Version = new('a', 64);
        public bool Success;
        public bool? RuntimePassed = false;
        public Action? BeforeDigest;
        public string Digest()
        {
            Interlocked.Exchange(ref BeforeDigest, null)?.Invoke();
            return Version;
        }
        public Task<BuildProof> CheckAsync(CancellationToken ct) => Task.FromResult(
            new BuildProof(Version, Success, "crash " + new string('x', 134) + "omit", RuntimePassed));
    }

    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("shoggoth-invalidation-");
    private readonly JsonFileStore _store;
    private readonly FileEventLog _events;
    private readonly Compiler _compiler = new();
    private readonly KanbanService _previous;

    public ResultInvalidationTests()
    {
        _store = new JsonFileStore(_root.FullName);
        _events = new FileEventLog(_store);
        _previous = new KanbanService(new JsonTaskBoard(_store), _events);
    }

    private KanbanService Restart() => new(new JsonTaskBoard(_store), _events) { Builds = new(_compiler) };

    private TaskCard Complete(params string[] dependencies)
    {
        var card = _previous.Create("Delivery", dependencies: dependencies);
        _previous.Assign(card.Id, new("worker"), "director");
        _previous.Move(card.Id, Stage.Review, "worker");
        return _previous.Move(card.Id, Stage.Done, "director")!;
    }

    [Fact]
    public async Task FirstRealFailureAfterRestartReopensOnlyDeliveryAndPreservesAssignee()
    {
        var root = Complete();
        var setup = Complete(root.Id);
        var delivery = Complete(setup.Id);
        var board = Restart();
        Assert.Null(board.Builds!.Current);
        var proof = await board.Builds.CheckAsync(default);
        var count = _events.Read().Count;
        var returned = Assert.Single(board.InvalidateFailedDelivery(proof));
        Assert.Equal(delivery.Id, returned.Id);
        Assert.Equal(delivery.Revision + 1, returned.Revision);
        Assert.Equal(Stage.InProgress, returned.Status);
        Assert.Equal(delivery.Assignee, returned.Assignee);
        using (board.BeginFileWrite(returned.Id, returned.Assignee!.Value)) { }
        Assert.Equal(setup.Revision, board.Find(setup.Id)!.Revision);
        Assert.Equal(Stage.Done, board.Find(root.Id)!.Status);
        var change = Assert.Single(_events.Read().Skip(count));
        Assert.Equal(DomainEventTypes.TaskStatusChanged, change.Type);
        Assert.Equal(Actors.System, change.Actor);
        using var payload = JsonDocument.Parse(change.PayloadJson);
        var data = payload.RootElement;
        Assert.Equal(delivery.Id, data.GetProperty("task").GetString());
        Assert.Equal("Done", data.GetProperty("from").GetString());
        Assert.Equal("InProgress", data.GetProperty("to").GetString());
        Assert.Equal(proof.Digest, data.GetProperty("buildDigest").GetString());
        var reason = data.GetProperty("reason").GetString();
        Assert.Contains(proof.Digest[..12], reason);
        Assert.Contains(proof.Detail[..140], reason);
        Assert.DoesNotContain("omit", reason);
        returned.Status = Stage.Done;
        Assert.Equal(Stage.InProgress, board.Find(delivery.Id)!.Status);
        var restored = Restart();
        Assert.Equal(Stage.InProgress, restored.Find(delivery.Id)!.Status);
        Assert.Empty(restored.InvalidateFailedDelivery(await restored.Builds!.CheckAsync(default)));
    }

    [Fact]
    public async Task ConcurrentReportsReopenAllFinalTasksExactlyOnce()
    {
        var setup = Complete();
        var first = Complete(setup.Id);
        var second = Complete(setup.Id);
        _previous.ChangeDecision(_previous.DecisionsFor(first.Id), new DecisionEdit.Save("Keep the API"));
        var board = Restart();
        var proof = await board.Builds!.CheckAsync(default);
        var count = _events.Read().Count;
        var changes = 0;
        board.Changed += () => Interlocked.Increment(ref changes);
        var calls = await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(_ => Task.Run(() => board.InvalidateFailedDelivery(proof))));
        var reopened = Assert.Single(calls, result => result.Count > 0);
        Assert.Equal(new[] { first.Id, second.Id }, reopened.Select(card => card.Id).Order());
        Assert.Equal(1, changes);
        Assert.Equal(count + 2, _events.Read().Count);
        Assert.Equal(Stage.Done, board.Find(setup.Id)!.Status);
        var restored = Restart();
        Assert.Equal(2, restored.List(Stage.InProgress).Count);
        var decision = restored.DecisionsFor(first.Id);
        Assert.Equal(Assert.Single(decision.Linked), Assert.Single(decision.Decisions).Id);
    }

    [Fact]
    public async Task RejectedSnapshotDoesNotPublishPartialStateOrNewJournalEntries()
    {
        Complete();
        Complete();
        var board = Restart();
        var proof = await board.Builds!.CheckAsync(default);
        var count = _events.Read().Count;
        var changes = 0;
        board.Changed += () => changes++;
        _store.Close();
        Assert.Throws<InvalidOperationException>(() => board.InvalidateFailedDelivery(proof));
        Assert.Equal(2, board.List(Stage.Done).Count);
        Assert.Equal(count, _events.Read().Count);
        Assert.Equal(0, changes);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, null)]
    [InlineData(false, null)]
    [InlineData(false, true)]
    public async Task OnlyAnExplicitFailedRuntimeCheckCanRevokeAcceptance(bool success, bool? runtime)
    {
        var delivery = Complete();
        _compiler.Success = success;
        _compiler.RuntimePassed = runtime;
        var board = Restart();
        Assert.Empty(board.InvalidateFailedDelivery(await board.Builds!.CheckAsync(default)));
        Assert.Equal(Stage.Done, board.Find(delivery.Id)!.Status);
    }

    [Fact]
    public async Task FailedRuntimeDespiteSuccessfulCompilationRequiresTheMonitorsFinalVerdict()
    {
        var delivery = Complete();
        _compiler.Success = true;
        var board = Restart();
        var result = await board.Builds!.CheckAsync(default);
        Assert.False(result.Success);
        Assert.False(result.RuntimePassed);
        Assert.Empty(board.InvalidateFailedDelivery(result with { Success = true }));
        Assert.Equal(delivery.Id, Assert.Single(board.InvalidateFailedDelivery(result)).Id);
    }

    [Fact]
    public async Task NeitherAnEmptyBoardNorAnIncompleteGraphCanBeReopened()
    {
        var empty = Restart();
        Assert.Empty(empty.InvalidateFailedDelivery(await empty.Builds!.CheckAsync(default)));
        var setup = Complete();
        var delivery = Complete(setup.Id);
        _previous.Delete(setup.Id, "human");
        var board = Restart();
        Assert.Empty(board.InvalidateFailedDelivery(await board.Builds!.CheckAsync(default)));
        Assert.Equal(Stage.Done, board.Find(delivery.Id)!.Status);
    }

    [Fact]
    public async Task MissingSupersededOrStaleEvidenceCannotReopenCards()
    {
        var delivery = Complete();
        var board = Restart();
        var proof = await board.Builds!.CheckAsync(default);
        Assert.Empty(_previous.InvalidateFailedDelivery(proof));
        Assert.Empty(Restart().InvalidateFailedDelivery(proof));
        var newer = await board.Builds.CheckAsync(default, retryFailure: true);
        Assert.Empty(board.InvalidateFailedDelivery(proof));
        _compiler.Version = "changed";
        Assert.Empty(board.InvalidateFailedDelivery(newer));
        Assert.Equal(Stage.Done, board.Find(delivery.Id)!.Status);
    }

    [Fact]
    public async Task ANewVerdictArrivingDuringDigestValidationWins()
    {
        var delivery = Complete();
        var board = Restart();
        var monitor = board.Builds!;
        var failed = await monitor.CheckAsync(default);
        _compiler.Success = true;
        _compiler.RuntimePassed = true;
        Task<BuildProof>? retry = null;
        _compiler.BeforeDigest = () => retry = monitor.CheckAsync(default, retryFailure: true);
        Assert.Empty(board.InvalidateFailedDelivery(failed));
        Assert.NotNull(retry);
        Assert.True((await retry).Accepted);
        Assert.Equal(Stage.Done, board.Find(delivery.Id)!.Status);
    }

    [Theory]
    [InlineData(Stage.Backlog)]
    [InlineData(Stage.InProgress)]
    [InlineData(Stage.Blocked)]
    [InlineData(Stage.Review)]
    public async Task OpenWorkProtectsCompletedCards(Stage stage)
    {
        var delivery = Complete();
        var pending = _previous.Create("Outstanding");
        _previous.Assign(pending.Id, new("writer"), "director");
        _previous.Move(pending.Id, stage, "director");
        var board = Restart();
        var proof = await board.Builds!.CheckAsync(default);
        using var write = stage == Stage.InProgress ? board.BeginFileWrite(pending.Id, new("writer")) : null;
        Assert.Empty(board.InvalidateFailedDelivery(proof));
        Assert.Equal(delivery.Revision, board.Find(delivery.Id)!.Revision);
    }

    [Fact]
    public async Task PendingPublicationPreventsPartialReopening()
    {
        var published = Complete();
        var independent = Complete();
        var board = Restart();
        board.ProtectPublication(published.Id);
        var proof = await board.Builds!.CheckAsync(default);
        Assert.Empty(board.InvalidateFailedDelivery(proof));
        Assert.Equal(Stage.Done, board.Find(independent.Id)!.Status);
    }

    public void Dispose()
    {
        _events.Dispose();
        _root.Delete(true);
    }
}
