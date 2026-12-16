using Shoggoth.Core.Board;
using Shoggoth.Core.Tools;
using Shoggoth.Core.Tools.Management;
using Shoggoth.Infrastructure.Storage;
using TaskStatus = Shoggoth.Core.Board.TaskStatus;

namespace Shoggoth.Core.Tests;

public sealed class DependencyEnforcementTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("shoggoth-dependencies-");
    private readonly FileEventLog _events;
    private readonly KanbanService _board;

    public DependencyEnforcementTests()
    {
        var store = new JsonFileStore(_root.FullName);
        _events = new FileEventLog(store);
        _board = new KanbanService(new JsonTaskBoard(store), _events);
    }

    [Fact]
    public void SupervisorPreflightRejectsMissingTasksAndCannotReplaceTheFinalCheck()
    {
        var a = Complete(_board.Create("A"));
        var task = _board.Create("Integration", dependencies: [a.Id]);
        _board.EnsureDependenciesDone(task.Id);
        _board.Move(a.Id, TaskStatus.Backlog, "human");
        Assert.Throws<InvalidOperationException>(() => _board.Assign(task.Id, new("worker"), "director"));
        var blocked = Assert.Throws<InvalidOperationException>(() => _board.EnsureDependenciesDone(task.Id));
        Assert.Contains(a.Id, blocked.Message);
        _board.Delete(task.Id, "human");
        var missing = Assert.Throws<InvalidOperationException>(() => _board.EnsureDependenciesDone(task.Id));
        Assert.Contains(task.Id, missing.Message);
    }

    [Fact]
    public void AssignmentNeedsEveryPredecessorAndDoesNotMutateOnFailure()
    {
        var a = _board.Create("A");
        var b = _board.Create("B");
        var task = _board.Create("Integration", dependencies: [a.Id, b.Id]);
        var count = _events.Read().Count();
        var error = Assert.Throws<InvalidOperationException>(() => _board.Assign(task.Id, new("worker"), "director"));
        Assert.Contains(a.Id, error.Message);
        Assert.Contains(b.Id, error.Message);
        Assert.Equal(count, _events.Read().Count());
        Assert.Equal(task.Revision, _board.Find(task.Id)!.Revision);
        Complete(a);
        Assert.Throws<InvalidOperationException>(() => _board.Assign(task.Id, new("worker"), "human"));
        Complete(b);
        Assert.NotNull(_board.Assign(task.Id, new("worker"), "human")!.Assignee);
    }

    [Fact]
    public async Task DragAndMoveToolRecheckDependenciesEvenWhenTargetRevisionDidNotChange()
    {
        var a = Complete(_board.Create("A"));
        var task = _board.Create("Integration", dependencies: [a.Id]);
        var drag = new KanbanService.CardDrag(_board, task);
        _board.Move(a.Id, TaskStatus.Backlog, "human");
        Assert.Throws<InvalidOperationException>(() => drag.Drop(_board, TaskStatus.InProgress));
        var tool = new MoveTaskTool(_board);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => tool.ExecuteAsync(
            $$"""{"task_id":"{{task.Id}}","status":"review"}""", new ToolContext { AgentId = new("boss") }));
        Assert.Contains(a.Id, error.Message);
        Assert.Equal(task.Revision, _board.Find(task.Id)!.Revision);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void IncompleteAncestorBehindDoneBlocksReadinessAssignmentAndCompletion(bool deleted)
    {
        var a = Complete(_board.Create("A"));
        var b = Complete(_board.Create("B", dependencies: [a.Id]));
        var next = _board.Create("Next", dependencies: [b.Id]);
        var task = _board.Create("Integration", dependencies: [b.Id]);
        _board.Assign(task.Id, new("worker"), "human");
        var review = _board.Move(task.Id, TaskStatus.Review, "human")!;
        if (deleted) _board.Delete(a.Id, "human");
        else _board.Move(a.Id, TaskStatus.Blocked, "human");
        var ready = TaskDependencies.Evaluate(_board.List())[next.Id];
        Assert.False(ready.Ready);
        Assert.Contains(a.Id, ready.Reason);
        if (deleted) Assert.Contains("удалена", ready.Reason);
        Assert.Throws<InvalidOperationException>(() => _board.Assign(next.Id, new("worker"), "human"));
        Assert.Throws<InvalidOperationException>(() => _board.ReturnForChanges(review, "director", "Repeat"));
        Assert.Throws<InvalidOperationException>(() => _board.Move(task.Id, TaskStatus.Done, "human"));
        Assert.Throws<InvalidOperationException>(() => _board.TryReserveMerge(review));
        Assert.Null(_board.Assign(task.Id, null, "human")!.Assignee);
        Assert.NotNull(_board.Move(task.Id, TaskStatus.Blocked, "human"));
        Assert.NotNull(_board.Move(task.Id, TaskStatus.Backlog, "human"));
        _board.Update(b.Id, null, null, null, null, "human", dependencies: []);
        Assert.True(TaskDependencies.Evaluate(_board.List())[next.Id].Ready);
    }

    [Fact]
    public void UndoOfManualBlockRechecksDependenciesAndSurvivesARefusedDrop()
    {
        var a = Complete(_board.Create("A"));
        var done = Complete(_board.Create("Integration", dependencies: [a.Id]));
        var blocked = new KanbanService.CardDrag(_board, done).Drop(_board, TaskStatus.Blocked)!;
        var undo = new KanbanService.CardDrag(_board, blocked);
        _board.Move(a.Id, TaskStatus.Backlog, "human");
        var error = Assert.Throws<InvalidOperationException>(() => undo.Drop(_board, TaskStatus.Done));
        Assert.Contains(a.Id, error.Message);
        Assert.Equal(blocked.Revision, _board.Find(done.Id)!.Revision);
        Complete(a);
        Assert.Equal(TaskStatus.Done, undo.Drop(_board, TaskStatus.Done)!.Status);
    }

    [Theory]
    [InlineData(TaskStatus.Backlog)]
    [InlineData(TaskStatus.InProgress)]
    [InlineData(TaskStatus.Review)]
    [InlineData(TaskStatus.Done)]
    public void ActiveCardCannotAcquireAnIncompleteDependency(TaskStatus status)
    {
        var a = _board.Create("A");
        var task = _board.Create("Already active");
        if (status == TaskStatus.Backlog) _board.Assign(task.Id, new("worker"), "director");
        else if (status == TaskStatus.Done) Complete(task);
        else _board.Move(task.Id, status, "director");
        Assert.Throws<InvalidOperationException>(() =>
            _board.Update(task.Id, "changed", null, null, null, "human", dependencies: [a.Id]));
        Assert.Equal("Already active", _board.Find(task.Id)!.Title);
        Complete(a);
        _board.Update(task.Id, null, null, null, null, "human", dependencies: [a.Id]);
        Assert.Equal(a.Id, Assert.Single(_board.Find(task.Id)!.DependsOn));
    }

    [Fact]
    public void ReservationProtectsDependencyChainOnlyUntilPublicationFinishes()
    {
        var a = Complete(_board.Create("A"));
        var b = Complete(_board.Create("B", dependencies: [a.Id]));
        var task = _board.Create("Integration", dependencies: [b.Id]);
        var review = _board.Move(task.Id, TaskStatus.Review, "human")!;
        using (var reservation = _board.TryReserveMerge(review)!)
        {
            Assert.Throws<InvalidOperationException>(() => _board.Move(a.Id, TaskStatus.Backlog, "human"));
            Assert.Throws<InvalidOperationException>(() => _board.Delete(b.Id, "human"));
            Assert.Throws<InvalidOperationException>(() =>
                _board.Update(b.Id, null, null, null, null, "human", dependencies: []));
            Assert.NotNull(_board.Create("Unrelated"));
            reservation.Complete("human", "Published");
        }
        Assert.NotNull(_board.Move(a.Id, TaskStatus.Backlog, "human"));
    }

    [Fact]
    public void PublishedResultCanStillRecoverAfterPredecessorDisappears()
    {
        var a = Complete(_board.Create("A"));
        var task = _board.Create("Integration", dependencies: [a.Id]);
        var review = _board.Move(task.Id, TaskStatus.Review, "human")!;
        _board.Delete(a.Id, "human");
        _board.ProtectPublication(task.Id);
        using var recovery = _board.TryReserveMerge(review, recovery: true)!;
        recovery.Complete("human", "Already published");
        recovery.KeepForRecovery = false;
        Assert.Equal(TaskStatus.Done, _board.Find(task.Id)!.Status);
    }

    private TaskCard Complete(TaskCard task)
    {
        _board.Move(task.Id, TaskStatus.Review, "human");
        return _board.Move(task.Id, TaskStatus.Done, "human")!;
    }

    public void Dispose()
    {
        _events.Dispose();
        _root.Delete(true);
    }
}
