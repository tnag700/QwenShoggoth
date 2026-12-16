using Shoggoth.Core.Agents;
using Shoggoth.Core.Board;
using Shoggoth.Core.Events;
using Shoggoth.Core.Storage;
using Shoggoth.Infrastructure.Storage;
using Xunit;
using TaskStatus = Shoggoth.Core.Board.TaskStatus;

namespace Shoggoth.Core.Tests;

public class KanbanServiceTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "shoggoth_kanban_" + Guid.NewGuid().ToString("N")[..8]);

    private KanbanService CreateService(out JsonFileStore store)
    {
        store = new JsonFileStore(_root);
        return new KanbanService(new JsonTaskBoard(store), new FileEventLog(store));
    }

    [Fact]
    public void Create_AssignsSequentialIds_AndLogsEvents()
    {
        var service = CreateService(out var store);

        var first = service.Create("Задача 1");
        var second = service.Create("Задача 2");

        Assert.Equal("T-1", first.Id);
        Assert.Equal("T-2", second.Id);
        Assert.Equal(TaskStatus.Backlog, first.Status);

        var events = new FileEventLog(store).Read();
        Assert.Equal(2, events.Count);
        Assert.All(events, e => Assert.Equal("task.created", e.Type));
        Assert.Equal(1, events[0].Seq);
        Assert.Equal(2, events[1].Seq);
    }

    [Fact]
    public void IdCounter_SurvivesRestart()
    {
        CreateService(out _).Create("Задача 1");
        CreateService(out _).Create("Задача 2");

        // «рестарт»: новый сервис на той же доске
        var restarted = CreateService(out _);
        Assert.Equal("T-3", restarted.Create("Задача 3").Id);
    }

    [Fact]
    public void Move_ChangesStatus_AndLogsEvent()
    {
        var service = CreateService(out var store);
        var card = service.Create("Задача");

        service.Move(card.Id, TaskStatus.InProgress, "director");

        Assert.Equal(TaskStatus.InProgress, service.Find(card.Id)!.Status);
        Assert.Contains(new FileEventLog(store).Read(),
            e => e.Type == "task.status_changed" && e.Actor == "director");
    }

    [Fact]
    public void Drag_UndoesManualBlockOfCompletedCard_WithoutUnlockingMove()
    {
        var service = CreateService(out var store);
        var done = CreateDone(service);
        var blocked = Drag(service, done, TaskStatus.Blocked);

        Assert.False(KanbanService.IsTransitionAllowed(TaskStatus.Blocked, TaskStatus.Done));
        Assert.Throws<InvalidOperationException>(() => service.Move(done.Id, TaskStatus.Done, "human"));
        var repeat = new KanbanService.CardDrag(service, blocked);
        var restored = Drag(service, blocked, TaskStatus.Done);
        Assert.Null(repeat.Drop(service, TaskStatus.Done));

        Assert.Equal(TaskStatus.Done, service.Find(done.Id)!.Status);
        Assert.Equal(done.Revision + 2, restored.Revision);
        var last = new FileEventLog(store).Read().Last();
        Assert.Equal("task.status_changed", last.Type);
        Assert.Equal("human", last.Actor);
        using var entry = System.Text.Json.JsonDocument.Parse(last.PayloadJson);
        Assert.Equal("Blocked", entry.RootElement.GetProperty("from").GetString());
        Assert.Equal("Done", entry.RootElement.GetProperty("to").GetString());
        Assert.Contains("блокировк", entry.RootElement.GetProperty("reason").GetString());
    }

    [Fact]
    public void Drag_JournalFailureAfterSave_NotifiesBoardAndKeepsUndo()
    {
        var store = new JsonFileStore(_root);
        using var log = new FileEventLog(store);
        var journal = new FailingJournal(log);
        var service = new KanbanService(new JsonTaskBoard(store), journal);
        var review = Drag(service, service.Create("Проверено"), TaskStatus.Review);
        var done = Drag(service, review, TaskStatus.Done);
        var seen = new List<TaskStatus>();
        service.Changed += () => seen.Add(service.Find(done.Id)!.Status);

        journal.Failure = new IOException("Сбой журнала");
        var blocked = Drag(service, done, TaskStatus.Blocked);
        Assert.Equal(DomainEventTypes.SystemEventError, log.Read().Last().Type);
        Assert.Equal(TaskStatus.Blocked, new JsonTaskBoard(store).Load().Single().Status);

        journal.Failure = new UnauthorizedAccessException("Журнал недоступен");
        journal.FailDiagnostics = true;
        var restored = Drag(service, blocked, TaskStatus.Done);
        Assert.Equal(done.Revision + 2, restored.Revision);
        Assert.Equal(TaskStatus.Done, new JsonTaskBoard(store).Load().Single().Status);
        Assert.Equal([TaskStatus.Blocked, TaskStatus.Done], seen);

        Assert.Throws<UnauthorizedAccessException>(() =>
            service.Move(done.Id, TaskStatus.Blocked, "human"));
    }

    private sealed class FailingJournal(IEventLog log) : IEventLog
    {
        public Exception? Failure { get; set; }
        public bool FailDiagnostics { get; set; }

        public void Append(DomainEvent ev)
        {
            if (Failure is not null && (ev.Type == DomainEventTypes.TaskStatusChanged || FailDiagnostics))
                throw Failure;
            log.Append(ev);
        }

        public IReadOnlyList<DomainEvent> Read() => log.Read();
    }

    [Fact]
    public void Drag_CannotCompleteAnUnreviewedOrProgrammaticallyBlockedCard()
    {
        var service = CreateService(out _);
        var fresh = service.Create("Без ревью");
        var blocked = Drag(service, fresh, TaskStatus.Blocked);
        var error = Assert.Throws<InvalidOperationException>(() => Drag(service, blocked, TaskStatus.Done));
        Assert.Contains("Ревью", error.Message);

        var done = CreateDone(service);
        var viaApi = service.Move(done.Id, TaskStatus.Blocked, "human")!;
        Assert.Throws<InvalidOperationException>(() => Drag(service, viaApi, TaskStatus.Done));
        Assert.Equal(2, service.List(TaskStatus.Blocked).Count);
    }

    [Fact]
    public void Drag_RejectsStaleRevision_AndCannotUndoAfterAnEdit()
    {
        var service = CreateService(out _);
        var blocked = Drag(service, CreateDone(service), TaskStatus.Blocked);
        var drag = new KanbanService.CardDrag(service, blocked);
        var edited = service.Update(blocked.Id, "Изменено", null, null, null, "human")!;

        Assert.Null(drag.Drop(service, TaskStatus.Review));
        Assert.Throws<InvalidOperationException>(() => Drag(service, edited, TaskStatus.Done));
        Assert.Equal(edited.Revision, service.Find(blocked.Id)!.Revision);
        Assert.Equal(TaskStatus.Blocked, service.Find(blocked.Id)!.Status);
    }

    [Fact]
    public void Drag_IsBoundToOriginalBoard_EvenWithMatchingIdAndRevision()
    {
        var service = CreateService(out _);
        var otherStore = new JsonFileStore(Path.Combine(_root, "other"));
        var other = new KanbanService(new JsonTaskBoard(otherStore), new FileEventLog(otherStore));
        var blocked = Drag(service, CreateDone(service), TaskStatus.Blocked);
        var otherBlocked = Drag(other, CreateDone(other), TaskStatus.Blocked);
        var drag = new KanbanService.CardDrag(service, blocked);

        Assert.Equal((blocked.Id, blocked.Revision), (otherBlocked.Id, otherBlocked.Revision));
        Assert.Null(drag.Drop(other, TaskStatus.Done));
        Assert.Equal(TaskStatus.Blocked, service.Find(blocked.Id)!.Status);
        Assert.Equal(TaskStatus.Blocked, other.Find(blocked.Id)!.Status);
    }

    [Fact]
    public void Drag_DoesNotRecreateUndoFromJournalAfterRestart()
    {
        var service = CreateService(out _);
        var blocked = Drag(service, CreateDone(service), TaskStatus.Blocked);
        var restarted = CreateService(out _);

        Assert.Throws<InvalidOperationException>(() =>
            Drag(restarted, restarted.Find(blocked.Id)!, TaskStatus.Done));
    }

    [Fact]
    public void Drag_RespectsMergeReservation_AndRejectsLateDrop()
    {
        var service = CreateService(out _);
        var card = service.Create("Проверка");
        var review = Drag(service, card, TaskStatus.Review);
        var drag = new KanbanService.CardDrag(service, review);
        using (var reservation = service.TryReserveMerge(review)!)
        {
            Assert.Throws<InvalidOperationException>(() => drag.Drop(service, TaskStatus.Blocked));
            reservation.Complete("director", "Проверено");
        }
        Assert.Null(drag.Drop(service, TaskStatus.Blocked));
        Assert.Equal(TaskStatus.Done, service.Find(card.Id)!.Status);
    }

    [Fact, Trait("Priority", "P0")]
    public void MergeReservation_ReleasedOwnerCannotCompleteOrReleaseItsReplacement()
    {
        var store = new JsonFileStore(_root);
        using var log = new FileEventLog(store);
        var service = new KanbanService(new JsonTaskBoard(store), log);
        var card = service.Create("Проверка");
        var review = service.Move(card.Id, TaskStatus.Review, Actors.Human)!;
        var first = service.TryReserveMerge(review);
        Assert.NotNull(first);
        first.Dispose();

        using var current = service.TryReserveMerge(review);
        Assert.NotNull(current);
        first.Dispose();
        Assert.Null(service.TryReserveMerge(review));
        Assert.Throws<InvalidOperationException>(() => first.Complete(Actors.Human, "Поздний ответ"));
        Assert.Equal(review.Revision, service.Find(card.Id)!.Revision);

        current.Complete(Actors.Human, "Проверено");
        var saved = Assert.Single(new JsonTaskBoard(store).Load());
        Assert.Equal(TaskStatus.Done, saved.Status);
        Assert.Equal(review.Revision + 1, saved.Revision);
    }

    private static TaskCard CreateDone(KanbanService service)
    {
        var card = service.Create("Проверенная задача");
        service.Move(card.Id, TaskStatus.Review, "director");
        return service.Move(card.Id, TaskStatus.Done, "director")!;
    }

    private static TaskCard Drag(KanbanService service, TaskCard card, TaskStatus status) =>
        new KanbanService.CardDrag(service, card).Drop(service, status)!;

    [Fact]
    public void Move_WithReason_LogsReasonInPayload()
    {
        // CARD_JOURNAL: причина перемещения — в payload события (журнал карточки).
        var service = CreateService(out var store);
        var card = service.Create("Задача");

        service.Move(card.Id, TaskStatus.InProgress, "director", reason: "исполнитель отчитался");

        var ev = new FileEventLog(store).Read()
            .Single(e => e.Type == "task.status_changed");
        using var doc = System.Text.Json.JsonDocument.Parse(ev.PayloadJson);
        Assert.Equal("исполнитель отчитался",
            doc.RootElement.GetProperty("reason").GetString());
    }

    [Fact]
    public void Move_WithoutReason_ReasonIsNull()
    {
        // Обратная совместимость: старые события и вызовы без причины — reason null.
        var service = CreateService(out var store);
        var card = service.Create("Задача");

        service.Move(card.Id, TaskStatus.InProgress, "director");

        var ev = new FileEventLog(store).Read()
            .Single(e => e.Type == "task.status_changed");
        using var doc = System.Text.Json.JsonDocument.Parse(ev.PayloadJson);
        Assert.Equal(System.Text.Json.JsonValueKind.Null,
            doc.RootElement.GetProperty("reason").ValueKind);
    }

    [Fact]
    public void Move_Reason_TrimmedAndCapped()
    {
        var service = CreateService(out var store);
        var card = service.Create("Задача");

        service.Move(card.Id, TaskStatus.InProgress, "director",
            reason: "  " + new string('ы', 500) + "  ");

        var normalized = KanbanService.NormalizeReason("  короткая  ");
        Assert.Equal("короткая", normalized);

        var ev = new FileEventLog(store).Read()
            .Single(e => e.Type == "task.status_changed");
        using var doc = System.Text.Json.JsonDocument.Parse(ev.PayloadJson);
        var reason = doc.RootElement.GetProperty("reason").GetString()!;
        Assert.Equal(KanbanService.MaxReasonLength + 1, reason.Length); // кап + «…»
        Assert.EndsWith("…", reason);
    }

    [Fact]
    public void Assign_SetsAssignee()
    {
        var service = CreateService(out _);
        var card = service.Create("Задача");
        var agentId = AgentId.New();

        service.Assign(card.Id, agentId, "director");

        Assert.Equal(agentId, service.Find(card.Id)!.Assignee);
    }

    [Fact]
    public void List_FiltersByStatus()
    {
        var service = CreateService(out _);
        var a = service.Create("A");
        service.Create("B");
        // Легальный путь к Done: Backlog → Review → Done (машина состояний,
        // волна 2 P3-16: Done достижим только из Review).
        service.Move(a.Id, TaskStatus.Review, "director");
        service.Move(a.Id, TaskStatus.Done, "director");

        Assert.Single(service.List(TaskStatus.Done));
        Assert.Single(service.List(TaskStatus.Backlog));
        Assert.Equal(2, service.List().Count);
    }

    [Fact]
    public void Move_UnknownTask_ReturnsNull()
    {
        var service = CreateService(out _);
        Assert.Null(service.Move("T-999", TaskStatus.Done, "human"));
    }

    [Fact]
    public void Changed_SubscriberThrows_MutationSucceeds_AndErrorJournaled()
    {
        // D-8 (волна 4): исключение UI-подписчика Changed не ломает мутацию
        // доски и не исполняется под локом канбана.
        var service = CreateService(out var store);
        service.Changed += () => throw new InvalidOperationException("UI упал");

        var card = service.Create("Задача"); // не бросает

        Assert.NotNull(card);
        Assert.Single(service.List());
        Assert.Contains(new FileEventLog(store).Read(),
            e => e.Type == "system.event_error");
    }

    [Fact]
    public void Create_TitleTrimmed_WhitespaceRejected()
    {
        // Мелочь (волна 4): карточку из пробелов создать нельзя, title триммится.
        var service = CreateService(out _);

        var card = service.Create("  Задача  ");
        Assert.Equal("Задача", card.Title);

        Assert.Throws<ArgumentException>(() => service.Create("   "));
        Assert.Throws<ArgumentException>(() => service.Create(""));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); }
        catch { /* уборка фикстуры — не критична */ }
    }
}