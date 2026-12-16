using Shoggoth.Core.Agents;
using Shoggoth.Core.Board;
using Shoggoth.Core.Events;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.Slots;
using Shoggoth.Core.Storage;
using Shoggoth.Core.Testing;
using Shoggoth.Core.Tools;
using Shoggoth.Core.Tools.Management;
using Shoggoth.Infrastructure.Storage;
using Xunit;
using TaskStatus = Shoggoth.Core.Board.TaskStatus;

namespace Shoggoth.Core.Tests;

public sealed class ProjectDecisionTests : IDisposable
{
    private const string Rule = "Сохранять даты в UTC";
    private readonly string _root = Directory.CreateTempSubdirectory("shoggoth_decisions_").FullName;
    private readonly List<FileEventLog> _logs = [];

    private (KanbanService Board, AgentSupervisor Supervisor, FileEventLog Events) Open(string project = "one")
    {
        var store = new JsonFileStore(Path.Combine(_root, project));
        var events = new FileEventLog(store);
        _logs.Add(events);
        var board = new KanbanService(new JsonTaskBoard(store), events);
        var slots = new SlotManager([new ServerEndpoint { Id = "test", BaseUrl = "http://test/v1" }],
            _ => new ScriptedLlmClient());
        var supervisor = new AgentSupervisor(new InMemoryToolRegistry(), events, board, slots, new FileAgentStore(store));
        supervisor.RegisterProfile(new AgentProfile { Id = "worker" });
        supervisor.RegisterProfile(new AgentProfile { Id = "director" });
        return (board, supervisor, events);
    }

    private static void Edit(KanbanService board, TaskCard card, DecisionEdit edit) =>
        board.ChangeDecision(board.DecisionsFor(card.Id), edit);

    [Fact]
    public async Task ReassignmentAfterRestartIncludesOnlyLinkedDecisionOnce()
    {
        var (board, supervisor, _) = Open();
        var first = board.Create("Первая");
        var task = board.Create("Вторая", description: "Экспорт");
        Edit(board, first, new DecisionEdit.Save(Rule));
        var decision = Assert.Single(board.DecisionsFor(first.Id).Decisions);
        Edit(board, task, new DecisionEdit.Link(decision.Id));
        Edit(board, task, new DecisionEdit.Link(decision.Id));
        Edit(board, task, new DecisionEdit.Save(" " + Rule + " "));
        Assert.Equal(task.Revision + 1, board.Find(task.Id)!.Revision);
        Assert.Single(board.DecisionsFor(task.Id).Decisions);
        Edit(board, first, new DecisionEdit.Save("Только для первой"));
        await supervisor.AssignTask(supervisor.Spawn("worker", "Старый"), task.Id);

        var (reopened, next, _) = Open();
        var worker = next.Spawn("worker", "Новый");
        await next.AssignTask(worker, task.Id, taskNote: "Без заголовка");
        var text = Assert.Single(next.GetSession(worker).Inbox).Text;
        Assert.Contains("Экспорт", text);
        Assert.Contains("Без заголовка", text);
        Assert.DoesNotContain("Только для первой", text);
        Assert.Equal(2, text.Split(Rule).Length);
        Assert.Equal(worker, reopened.Find(task.Id)!.Assignee);
    }

    [Fact]
    public async Task RevokeBetweenAssignmentAndSendOnlyAffectsLaterAssignments()
    {
        var (board, supervisor, _) = Open();
        var task = board.Create("Задача");
        Edit(board, task, new DecisionEdit.Save(Rule));
        var id = Assert.Single(board.DecisionsFor(task.Id).Decisions).Id;
        void Revoke()
        {
            board.Changed -= Revoke;
            Edit(board, task, new DecisionEdit.Revoke(id));
        }
        board.Changed += Revoke;
        var worker = supervisor.Spawn("worker", "Первый");
        await supervisor.AssignTask(worker, task.Id);
        Assert.Contains(Rule, Assert.Single(supervisor.GetSession(worker).Inbox).Text);

        var (reopened, next, _) = Open();
        var history = Assert.Single(reopened.DecisionsFor(task.Id).Decisions);
        Assert.NotNull(history.RevokedAt);
        Assert.Equal(Rule, history.Text);
        Assert.Throws<InvalidOperationException>(() => Edit(reopened, task, new DecisionEdit.Link(id)));
        var replacement = next.Spawn("worker", "Второй");
        await next.AssignTask(replacement, task.Id);
        Assert.DoesNotContain(Rule, Assert.Single(next.GetSession(replacement).Inbox).Text);
    }

    [Fact, Trait("Priority", "P0")]
    public async Task ReissuingSameTextDoesNotReactivateOldLinksAfterRestart()
    {
        var board = Open().Board;
        var oldTask = board.Create("Прежняя задача");
        var newTask = board.Create("Новая задача");
        Edit(board, oldTask, new DecisionEdit.Save(Rule));
        var revoked = Assert.Single(board.DecisionsFor(oldTask.Id).Linked);
        Edit(board, oldTask, new DecisionEdit.Revoke(revoked));
        Edit(board, newTask, new DecisionEdit.Save(Rule));

        var (reopened, supervisor, _) = Open();
        var history = reopened.DecisionsFor(oldTask.Id);
        Assert.Equal(revoked, Assert.Single(history.Linked));
        Assert.NotNull(Assert.Single(history.Decisions, d => d.Id == revoked).RevokedAt);
        var active = Assert.Single(history.Decisions, d => d.RevokedAt is null);
        Assert.Equal(active.Id, Assert.Single(reopened.DecisionsFor(newTask.Id).Linked));

        var first = supervisor.Spawn("worker", "Первый");
        var second = supervisor.Spawn("worker", "Второй");
        await supervisor.AssignTask(first, oldTask.Id);
        await supervisor.AssignTask(second, newTask.Id);
        Assert.DoesNotContain(Rule, Assert.Single(supervisor.GetSession(first).Inbox).Text);
        Assert.Equal(2, Assert.Single(supervisor.GetSession(second).Inbox).Text.Split(Rule).Length);
    }

    [Fact]
    public async Task FirstMessageReplacesCardButRetainsOneDecisionBlock()
    {
        var (board, supervisor, _) = Open();
        var task = board.Create("Не отправлять");
        Edit(board, task, new DecisionEdit.Save(Rule));
        var context = new ToolContext { AgentId = AgentId.New() };
        await new SpawnAgentTool(supervisor).ExecuteAsync(
            $$"""{"profile_id":"worker","task_id":"{{task.Id}}","first_message":"Проверь выгрузку"}""", context);
        var message = Assert.Single(Assert.Single(supervisor.Sessions).Inbox);
        Assert.Equal(context.Actor, message.From);
        Assert.StartsWith("Проверь выгрузку", message.Text);
        Assert.DoesNotContain(task.Title, message.Text);
        Assert.Equal(2, message.Text.Split(Rule).Length);
    }

    [Fact]
    public async Task ApiSpawnWithTaskNotifiesOnlyForActiveLinkedDecisions()
    {
        var (board, supervisor, events) = Open();
        var task = board.Create("Экспорт", description: "Данные за май");
        var other = board.Create("Отдельная задача");
        Edit(board, other, new DecisionEdit.Save(Rule));
        var id = Assert.Single(board.DecisionsFor(other.Id).Decisions).Id;
        // Аргументы POST /api/agents. До привязки и после отзыва задача остаётся тихой.
        Task<AgentId> Spawn() => supervisor.SpawnAndAssignAsync(
            "worker", "Исполнитель", true, task.Id, Actors.Human, cancellationToken: CancellationToken.None);
        Assert.Empty(supervisor.GetSession(await Spawn()).Inbox);
        Edit(board, task, new DecisionEdit.Link(id));
        var worker = await Spawn();
        var message = Assert.Single(supervisor.GetSession(worker).Inbox);
        Assert.Equal(Actors.Human, message.From);
        Assert.Contains("Данные за май", message.Text);
        Assert.Equal(2, message.Text.Split(Rule).Length);
        Edit(board, task, new DecisionEdit.Revoke(id));
        Assert.Empty(supervisor.GetSession(await Spawn()).Inbox);
        Assert.Single(events.Read(), e => e.Type == DomainEventTypes.MessageEnqueued);
        var next = Open().Supervisor;
        next.RestoreSessions();
        Assert.Equal(message.Text, Assert.Single(next.GetSession(worker).Inbox).Text);
    }

    [Fact]
    public async Task ExplicitlySilentAssignmentDoesNotLaunchAgentWithDecisions()
    {
        var (board, supervisor, _) = Open();
        var task = board.Create("Тихое назначение");
        Edit(board, task, new DecisionEdit.Save(Rule));
        var first = await supervisor.SpawnAndAssignAsync("worker", "Первый", true, task.Id, Actors.Human, notify: false);
        Assert.Empty(supervisor.GetSession(first).Inbox);
        var second = supervisor.Spawn("worker", "Второй");
        await supervisor.AssignTask(second, task.Id, notify: false);
        Assert.Empty(supervisor.GetSession(second).Inbox);
    }

    [Fact]
    public async Task InboxFailureAfterSpawnPreservesAssignmentForOneManualDelivery()
    {
        var (board, supervisor, events) = Open();
        var task = board.Create("Экспорт");
        Edit(board, task, new DecisionEdit.Save(Rule));
        void BlockInbox()
        {
            var id = board.Find(task.Id)!.Assignee!.Value;
            Directory.CreateDirectory(Path.Combine(_root, "one", "agents", id.Value, "inbox.jsonl"));
        }
        board.Changed += BlockInbox;
        var context = new ToolContext { AgentId = AgentId.New() };
        var result = await new SpawnAgentTool(supervisor).ExecuteAsync(
            $$"""{"profile_id":"worker","task_id":"{{task.Id}}","first_message":"Проверь выгрузку"}""", context);
        board.Changed -= BlockInbox;
        var session = Assert.Single(supervisor.Sessions);
        var worker = session.Agent.Id;
        Assert.StartsWith("Error:", result);
        Assert.Contains(worker.Value, result);
        Assert.Contains(task.Id, result);
        Assert.Equal(worker, board.Find(task.Id)!.Assignee);
        Assert.Equal(task.Id, session.Agent.CurrentTaskId);
        Assert.Empty(session.Inbox);
        Assert.DoesNotContain(events.Read(), e => e.Type == DomainEventTypes.MessageEnqueued);

        Directory.Delete(Path.Combine(_root, "one", "agents", worker.Value, "inbox.jsonl"));
        await supervisor.AssignTask(worker, task.Id, context.Actor, firstMessage: "Проверь выгрузку");
        var message = Assert.Single(session.Inbox);
        Assert.StartsWith("Проверь выгрузку", message.Text);
        Assert.Equal(2, message.Text.Split(Rule).Length);
        Assert.Single(events.Read(), e => e.Type == DomainEventTypes.MessageEnqueued);
        var next = Open().Supervisor;
        next.RestoreSessions();
        Assert.Equal(message.Text, Assert.Single(next.GetSession(worker).Inbox).Text);
    }

    [Fact]
    public async Task AssignmentQueuesItsOwnDecisionsBeforeANestedAssignmentFromSessionsChanged()
    {
        var (board, supervisor, events) = Open();
        var first = board.Create("Экспорт");
        var second = board.Create("Импорт");
        Edit(board, first, new DecisionEdit.Save(Rule));
        Edit(board, second, new DecisionEdit.Save("Учитывать смещение"));
        var worker = supervisor.Spawn("worker", "Исполнитель");
        var session = supervisor.GetSession(worker);
        Task? nested = null;
        string? observed = null;
        void Reassign()
        {
            supervisor.SessionsChanged -= Reassign;
            observed = session.Inbox.FirstOrDefault()?.Text;
            nested = supervisor.AssignTask(worker, second.Id);
        }
        supervisor.SessionsChanged += Reassign;
        await supervisor.AssignTask(worker, first.Id, firstMessage: "Первое задание");
        Assert.NotNull(nested);
        await nested;
        Assert.Contains(Rule, observed);
        Assert.Equal(second.Id, session.Agent.CurrentTaskId);
        Assert.Collection(session.Inbox,
            m => Assert.Equal(observed, m.Text),
            m => Assert.Contains("Учитывать смещение", m.Text));
        Assert.Equal(2, events.Read().Count(e => e.Type == DomainEventTypes.MessageEnqueued));
        var next = Open().Supervisor;
        next.RestoreSessions();
        Assert.Equal(session.Inbox.Select(m => m.Text), next.GetSession(worker).Inbox.Select(m => m.Text));
    }

    [Fact]
    public async Task FailedPreparationStillRemovesUnassignedAgent()
    {
        var (board, supervisor, _) = Open();
        var task = board.Create("Неизвестный репозиторий", repo: "missing");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            supervisor.SpawnAndAssignAsync("worker", "Новый", true, task.Id, Actors.Human));
        Assert.Empty(supervisor.Sessions);
        Assert.Null(board.Find(task.Id)!.Assignee);
    }

    [Fact]
    public void WrongProjectOrStaleRevisionCannotWriteEvenWithSameTaskId()
    {
        var board = Open().Board;
        var other = Open("two").Board;
        var task = board.Create("Один");
        Assert.Equal(task.Id, other.Create("Два").Id);
        var form = board.DecisionsFor(task.Id);
        var save = new DecisionEdit.Save(Rule);
        Assert.Throws<InvalidOperationException>(() => other.ChangeDecision(form, save));
        board.Move(task.Id, TaskStatus.InProgress, "director");
        Assert.Throws<InvalidOperationException>(() => board.ChangeDecision(form, save));
        Assert.Empty(Open().Board.DecisionsFor(task.Id).Decisions);
        Assert.Empty(Open("two").Board.DecisionsFor(task.Id).Decisions);
    }

    [Fact, Trait("Priority", "P0")]
    public void LocalFormRejectsForeignDecisionIdEvenWithMatchingTaskAndText()
    {
        var source = Open().Board;
        var (target, _, events) = Open("two");
        var first = source.Create("Экспорт");
        var second = target.Create("Экспорт");
        Edit(source, first, new DecisionEdit.Save(Rule));
        Edit(target, second, new DecisionEdit.Save(Rule));
        var foreign = Assert.Single(source.DecisionsFor(first.Id).Linked);
        var local = target.DecisionsFor(second.Id);
        var own = Assert.Single(local.Linked);
        Assert.Equal(first.Id, second.Id);
        Assert.NotEqual(foreign, own);

        Assert.Throws<InvalidOperationException>(() => target.ChangeDecision(local, new DecisionEdit.Link(foreign)));
        Assert.Throws<InvalidOperationException>(() => target.ChangeDecision(local, new DecisionEdit.Revoke(foreign)));

        var saved = Open("two").Board.DecisionsFor(second.Id);
        Assert.Equal(local.Revision, saved.Revision);
        Assert.Equal(own, Assert.Single(saved.Linked));
        Assert.Null(Assert.Single(saved.Decisions).RevokedAt);
        Assert.Single(events.Read(), e => e.Type == DomainEventTypes.TaskDecisionLinked);
        Assert.DoesNotContain(events.Read(), e => e.Type == DomainEventTypes.TaskDecisionRevoked);
    }

    [Fact, Trait("Priority", "P0")]
    public void RevokeRequiresConfirmationOfLinksAddedAfterOpeningTheForm()
    {
        var (board, _, events) = Open();
        var first = board.Create("Первая");
        var second = board.Create("Вторая");
        Edit(board, first, new DecisionEdit.Save(Rule));
        var form = board.DecisionsFor(first.Id);
        var id = Assert.Single(form.Linked);
        Edit(board, second, new DecisionEdit.Link(id));
        var secondRevision = board.Find(second.Id)!.Revision;
        var revoke = new DecisionEdit.Revoke(id);

        Assert.Throws<InvalidOperationException>(() => board.ChangeDecision(form, revoke));
        var saved = Open().Board;
        Assert.Null(Assert.Single(saved.DecisionsFor(first.Id).Decisions).RevokedAt);
        Assert.Equal(form.Revision, saved.Find(first.Id)!.Revision);
        Assert.Equal(secondRevision, saved.Find(second.Id)!.Revision);
        Assert.DoesNotContain(events.Read(), e => e.Type == DomainEventTypes.TaskDecisionRevoked);

        Edit(board, first, revoke);
        var reopened = Open().Board;
        Assert.NotNull(Assert.Single(reopened.DecisionsFor(first.Id).Decisions).RevokedAt);
        Assert.Equal(form.Revision + 1, reopened.Find(first.Id)!.Revision);
        Assert.Equal(secondRevision + 1, reopened.Find(second.Id)!.Revision);
    }

    [Fact]
    public void RevokeChecksEveryReservationBeforeChangingAnyCard()
    {
        var board = Open().Board;
        var task = board.Create("Один");
        var second = board.Create("Два");
        Edit(board, task, new DecisionEdit.Save(Rule));
        var form = board.DecisionsFor(task.Id);
        var id = Assert.Single(form.Decisions).Id;
        Edit(board, second, new DecisionEdit.Link(id));
        var beforeReview = board.DecisionsFor(task.Id);
        var review = board.Move(second.Id, TaskStatus.Review, "director")!;
        Assert.Throws<InvalidOperationException>(() => board.ChangeDecision(beforeReview, new DecisionEdit.Revoke(id)));
        using (var reservation = board.TryReserveMerge(review))
        {
            Assert.NotNull(reservation);
            Assert.Throws<InvalidOperationException>(() => Edit(board, second, new DecisionEdit.Save("Новое")));
            Assert.Throws<InvalidOperationException>(() => Edit(board, task, new DecisionEdit.Revoke(id)));
            Assert.Equal(form.Revision, board.Find(task.Id)!.Revision);
            Assert.Equal(review.Revision, board.Find(second.Id)!.Revision);
            Assert.Null(Assert.Single(Open().Board.DecisionsFor(task.Id).Decisions).RevokedAt);
        }
        Edit(board, task, new DecisionEdit.Revoke(id));
        Assert.Equal(form.Revision + 1, board.Find(task.Id)!.Revision);
        Assert.Equal(review.Revision + 1, board.Find(second.Id)!.Revision);
        Assert.Null(board.TryReserveMerge(review));
    }

    [Fact]
    public async Task SurveyAndMessagesCannotCreateDecisions()
    {
        var (board, supervisor, events) = Open();
        var task = board.Create("Задача");
        var director = supervisor.Spawn("director", "Директор");
        board.AskHuman(director,
            """{"questions":[{"header":"Часовой пояс","question":"Какой?","options":[{"label":"UTC"},{"label":"Местный"}]}]}""");
        var request = Assert.Single(HumanDecision.Pending(events.Read()));
        Assert.True(supervisor.AnswerDecision(request.Id, Rule));
        supervisor.Send(director, Rule, "agent:coder");
        var tools = new InMemoryToolRegistry();
        ManagementTools.RegisterAll(tools, board, supervisor, new PinnedFilesService(), new TaskHistoryService(events));
        Assert.DoesNotContain(tools.Definitions, t => t.Name.Contains("decision", StringComparison.OrdinalIgnoreCase));
        Assert.Empty(board.DecisionsFor(task.Id).Decisions);
        var worker = supervisor.Spawn("worker", "Исполнитель");
        await supervisor.AssignTask(worker, task.Id);
        Assert.DoesNotContain(Rule, Assert.Single(supervisor.GetSession(worker).Inbox).Text);
    }

    [Fact]
    public void LimitsRejectEntireWriteIncludingHistoryAndAllowAReplacementAfterRevoke()
    {
        var board = Open().Board;
        var task = board.Create("Задача");
        Assert.Throws<InvalidOperationException>(() => Edit(board, task, new DecisionEdit.Save("  ")));
        Assert.Throws<InvalidOperationException>(() => Edit(board, task, new DecisionEdit.Save(new string('x', 1001))));
        for (var i = 0; i < 5; i++)
            Edit(board, task, new DecisionEdit.Save(new string((char)('a' + i), 1000)));
        Assert.Throws<InvalidOperationException>(() => Edit(board, task, new DecisionEdit.Save("Шестое")));
        var form = board.DecisionsFor(task.Id);
        Assert.Equal(5, form.Decisions.Length);
        Assert.Equal(1000, form.Decisions[0].Text.Length);
        Edit(board, task, new DecisionEdit.Revoke(form.Decisions[0].Id));
        Edit(board, task, new DecisionEdit.Save("Шестое"));
        var next = board.Create("Ещё одна");
        for (var i = 6; i < 100; i++)
        {
            Edit(board, next, new DecisionEdit.Save($"Запись {i}"));
            Edit(board, next, new DecisionEdit.Revoke(board.DecisionsFor(next.Id).Decisions[^1].Id));
        }
        Assert.Throws<InvalidOperationException>(() => Edit(board, next, new DecisionEdit.Save("101")));
        Assert.Equal(100, Open().Board.DecisionsFor(task.Id).Decisions.Length);
    }

    [Fact]
    public void CardHistoryDistinguishesLinkAndRevocationFromAnOrdinaryEdit()
    {
        var (board, _, events) = Open();
        var task = board.Create("Задача");
        Edit(board, task, new DecisionEdit.Save(Rule));
        var rule = Assert.Single(board.DecisionsFor(task.Id).Decisions);
        Edit(board, task, new DecisionEdit.Revoke(rule.Id));
        var history = new TaskHistoryService(events).ForTask(task.Id);
        Assert.Equal("Решение отозвано", history[0].Summary);
        Assert.Equal("Решение привязано", history[1].Summary);
        Assert.All(history.Take(2), row => Assert.Equal("human", row.Actor));
    }

    [Fact]
    public void NullTaskListInV1IsAnEmptyBoardAndAllowsFirstDecision()
    {
        var store = new JsonFileStore(Path.Combine(_root, "one"));
        store.WriteText("board/tasks.json", """{"Version":1,"Tasks":null}""");
        var board = Open().Board;
        Assert.Empty(board.List());
        var task = board.Create("Новая");
        Edit(board, task, new DecisionEdit.Save(Rule));
        Assert.Equal(Rule, Assert.Single(Open().Board.DecisionsFor(task.Id).Decisions).Text);
    }

    private sealed class RejectFirstRevocation(IEventLog log) : IEventLog
    {
        public int Attempts { get; private set; }
        public void Append(DomainEvent ev)
        {
            if (ev.Type == DomainEventTypes.TaskDecisionRevoked && ++Attempts == 1)
                throw new IOException("Недоступен журнал первой задачи");
            log.Append(ev);
        }
        public IReadOnlyList<DomainEvent> Read() => log.Read();
    }

    [Fact]
    public void FailedRevocationEventDoesNotSuppressLaterCardsOrChangeRevisionsTwice()
    {
        var events = new RejectFirstRevocation(Open().Events);
        var board = new KanbanService(new JsonTaskBoard(new JsonFileStore(Path.Combine(_root, "one"))), events);
        var first = board.Create("Первая");
        var second = board.Create("Вторая");
        Edit(board, first, new DecisionEdit.Save(Rule));
        var id = Assert.Single(board.DecisionsFor(first.Id).Linked);
        Edit(board, second, new DecisionEdit.Link(id));
        var form = board.DecisionsFor(first.Id);
        var revoke = new DecisionEdit.Revoke(id);
        board.ChangeDecision(form, revoke);
        Assert.Equal(2, events.Attempts);
        Assert.Equal("Решение отозвано", new TaskHistoryService(events).ForTask(second.Id)[0].Summary);
        Assert.Throws<InvalidOperationException>(() => board.ChangeDecision(form, revoke));
        var reopened = Open().Board;
        foreach (var task in new[] { first, second })
        {
            var current = reopened.DecisionsFor(task.Id);
            Assert.Equal(task.Revision + 2, current.Revision);
            Assert.Equal(id, Assert.Single(current.Linked));
            Assert.NotNull(Assert.Single(current.Decisions).RevokedAt);
        }
    }

    [Fact]
    public void LegacyBoardKeepsCardsAndDecisionsThroughNormalWritesAndRestart()
    {
        var store = new JsonFileStore(Path.Combine(_root, "one"));
        store.WriteText("board/tasks.json", """{"Version":1,"Tasks":[{"Id":"T-9","Revision":3,"Title":"Старая"}]}""");
        var board = Open().Board;
        var original = board.DecisionsFor("T-9");
        Assert.Empty(original.Decisions);
        board.ChangeDecision(original, new DecisionEdit.Save(Rule));
        var other = board.Create("Временная");
        Assert.True(board.Delete(other.Id, "human"));
        board.Move("T-9", TaskStatus.InProgress, "director");
        var loaded = Open().Board;
        var task = Assert.Single(loaded.List());
        Assert.Equal("Старая", task.Title);
        Assert.Equal(5, task.Revision);
        Assert.Equal(Assert.Single(task.DecisionIds), Assert.Single(loaded.DecisionsFor("T-9").Decisions).Id);
        using var snapshot = System.Text.Json.JsonDocument.Parse(store.ReadText("board/tasks.json")!);
        Assert.Equal(2, snapshot.RootElement.GetProperty("Version").GetInt32());
    }

    [Fact]
    public void BlockedReplaceDoesNotOverwriteSnapshotOnFirstLinkOrLaterBoardWrites()
    {
        if (!OperatingSystem.IsWindows()) return; // Windows запрещает Replace без FileShare.Delete.
        var board = Open().Board;
        var task = board.Create("Экспорт");
        var file = Path.Combine(_root, "one", "board", "tasks.json");
        void CheckBlocked(Action write)
        {
            var before = File.ReadAllBytes(file);
            var revision = board.Find(task.Id)!.Revision;
            // Перезапись через Copy разрешена, замена файла запрещена.
            using (File.Open(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                Assert.ThrowsAny<IOException>(write);
            Assert.Equal(before, File.ReadAllBytes(file));
            Assert.Equal(revision, board.Find(task.Id)!.Revision);
            Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(file)!, "tasks.json.*.tmp"));
        }
        CheckBlocked(() => Edit(board, task, new DecisionEdit.Save(Rule)));
        Assert.Empty(board.DecisionsFor(task.Id).Decisions);
        Edit(board, task, new DecisionEdit.Save(Rule));
        CheckBlocked(() => board.Move(task.Id, TaskStatus.InProgress, Actors.Human));
        CheckBlocked(() => board.Delete(task.Id, Actors.Human));
        Assert.Equal(Rule, Assert.Single(Open().Board.DecisionsFor(task.Id).Decisions).Text);
    }

    [Fact, Trait("Priority", "P0")]
    public void ClosedProjectRejectsRevocationWithoutPublishingPartialChanges()
    {
        var store = new JsonFileStore(Path.Combine(_root, "one"));
        using var events = new FileEventLog(store);
        var board = new KanbanService(new JsonTaskBoard(store), events);
        var task = board.Create("Экспорт");
        Edit(board, task, new DecisionEdit.Save(Rule));
        var form = board.DecisionsFor(task.Id);
        var id = Assert.Single(form.Linked);

        store.Close();
        Assert.Throws<InvalidOperationException>(() => board.ChangeDecision(form, new DecisionEdit.Revoke(id)));

        foreach (var reader in new[] { board, Open().Board })
        {
            var current = reader.DecisionsFor(task.Id);
            Assert.Equal(form.Revision, current.Revision);
            Assert.Equal(id, Assert.Single(current.Linked));
            Assert.Null(Assert.Single(current.Decisions).RevokedAt);
        }
        Assert.DoesNotContain(events.Read(), e => e.Type == DomainEventTypes.TaskDecisionRevoked);
    }

    [Fact]
    public void FailedWriteCannotPublishHalfOfALinkAndCanBeRetried()
    {
        var board = Open().Board;
        var task = board.Create("Задача");
        var form = board.DecisionsFor(task.Id);
        var file = Path.Combine(_root, "one", "board", "tasks.json");
        File.Move(file, file + ".backup");
        Directory.CreateDirectory(file);
        try
        {
            var failure = Record.Exception(() => board.ChangeDecision(form, new DecisionEdit.Save(Rule)));
            Assert.True(failure is IOException or UnauthorizedAccessException);
            Assert.Empty(board.DecisionsFor(task.Id).Decisions);
            Assert.Empty(board.Find(task.Id)!.DecisionIds);
            Assert.Equal(task.Revision, board.Find(task.Id)!.Revision);
        }
        finally
        {
            Directory.Delete(file);
            File.Move(file + ".backup", file);
        }
        board.ChangeDecision(form, new DecisionEdit.Save(Rule));
        Assert.Single(Open().Board.DecisionsFor(task.Id).Decisions);
    }

    public void Dispose()
    {
        foreach (var log in _logs) log.Dispose();
        Directory.Delete(_root, recursive: true);
    }
}

public sealed partial class CoreReviewTests
{
    private sealed class RejectEvent(IEventLog log, string rejectedType) : IEventLog
    {
        public void Append(DomainEvent ev)
        {
            if (ev.Type == rejectedType) throw new IOException("Сбой журнала");
            log.Append(ev);
        }
        public IReadOnlyList<DomainEvent> Read() => log.Read();
    }

    [Theory]
    [InlineData(DomainEventTypes.TaskAssigned)]
    [InlineData(DomainEventTypes.MessageEnqueued)]
    public async Task ProjectDecision_AssignmentJournalFailureStillPersistsWorktreeAndWakesAgent(string failedEvent)
    {
        await InitRepo();
        var project = Standalone();
        var events = new RejectEvent(project.Events, failedEvent);
        var board = new KanbanService(project.Board, events);
        var supervisor = new AgentSupervisor(project.ToolRegistry, events, board, _slots, project.Agents,
            gitWorkspace: project.Git);
        supervisor.RegisterProfile(new AgentProfile { Id = "worker" });
        var task = board.Create("Экспорт", repo: "repo");
        board.ChangeDecision(board.DecisionsFor(task.Id), new DecisionEdit.Save("Хранить даты в UTC"));
        var changes = 0;
        board.Changed += () => changes++;
        var worker = await supervisor.SpawnAndAssignAsync("worker", "Исполнитель", true, task.Id, Actors.Human);
        var session = Assert.Single(supervisor.Sessions);
        var path = project.Git.GetWorktreePath(task.Id, worker.Value);
        Assert.Equal(1, changes);
        Assert.Equal(worker, board.Find(task.Id)!.Assignee);
        Assert.Equal(task.Id, session.Agent.CurrentTaskId);
        Assert.Equal(path, session.WorkDir);
        var state = project.Agents.LoadState(worker.Value)!;
        Assert.Equal(task.Id, state.CurrentTaskId);
        Assert.Equal(path, state.WorkDir);
        Assert.True(state.UsesTaskWorktree);
        Assert.Contains("Хранить даты в UTC", Assert.Single(project.Agents.LoadInbox(worker.Value)).Text);
        var error = Assert.Single(events.Read(), e => e.Type == DomainEventTypes.SystemEventError);
        Assert.Contains(failedEvent, error.PayloadJson);
        Assert.Contains(task.Id, error.PayloadJson);
        Assert.Contains(worker.Value, error.PayloadJson);

        _first.EnqueueText("Проверено");
        using var cts = new CancellationTokenSource();
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        supervisor.SessionsChanged += () =>
        {
            if (!session.Running && session.Inbox.Count == 0) finished.TrySetResult();
        };
        var loop = supervisor.RunWakeLoopAsync(cts.Token);
        try { await finished.Task.WaitAsync(TimeSpan.FromSeconds(5)); }
        finally
        {
            cts.Cancel();
            try { await loop; }
            catch (OperationCanceledException) { }
        }
        Assert.Contains(Assert.Single(_first.Requests).Messages, m => m.Content.Contains("Хранить даты в UTC"));
    }

    [Fact]
    public void ProjectDecision_SnapshotIsPublishedAndNotifiedEvenWhenTheLogCannotBeWritten()
    {
        var project = _registry.Create("Проект");
        var board = project.Kanban;
        var task = board.Create("Задача");
        var events = Path.Combine(project.ProjectDir, "board", "events.jsonl");
        ((FileEventLog)project.Events).Dispose();
        File.Move(events, events + ".bak");
        Directory.CreateDirectory(events);
        var notifications = 0;
        board.Changed += () => notifications++;
        var save = new DecisionEdit.Save("Правило");
        _registry.ChangeDecision(board.DecisionsFor(task.Id), save, out var warning);
        Assert.Contains("журнал", warning);
        Assert.Contains(task.Id, warning);
        _registry.ChangeDecision(board.DecisionsFor(task.Id), save, out var repeat);
        Assert.Null(repeat);
        Assert.Equal(1, notifications);
        var form = board.DecisionsFor(task.Id);
        Assert.Equal(task.Revision + 1, form.Revision);
        _registry.ChangeDecision(form, new DecisionEdit.Revoke(Assert.Single(form.Linked)), out warning);
        Assert.Contains("журнал", warning);
        Assert.Contains(task.Id, warning);
        Assert.Equal(2, notifications);
        var reopened = new JsonTaskBoard(new JsonFileStore(project.ProjectDir));
        Assert.NotNull(Assert.Single(reopened.Decisions).RevokedAt);
        Assert.Equal(task.Revision + 2, Assert.Single(reopened.Load()).Revision);
    }

    [Fact]
    public void ProjectDecision_IgnoresOldTabAfterSwitchWithMatchingIdAndRevision()
    {
        var a = _registry.Create("Первый");
        var task = a.Kanban.Create("А");
        var form = a.Kanban.DecisionsFor(task.Id);
        var b = _registry.Create("Второй");
        Assert.Equal(task.Id, b.Kanban.Create("Б").Id);
        var edit = new DecisionEdit.Save("Правило первого проекта");
        Assert.Throws<InvalidOperationException>(() => _registry.ChangeDecision(form, edit));
        Assert.Empty(a.Kanban.DecisionsFor(task.Id).Decisions);
        Assert.Empty(b.Kanban.DecisionsFor(task.Id).Decisions);
        Assert.True(_registry.SetActive(a.Project.Id));
        var changes = 0;
        a.Kanban.Changed += () => changes++;
        _registry.ChangeDecision(form, edit);
        _registry.ChangeDecision(a.Kanban.DecisionsFor(task.Id), edit);
        Assert.Equal(1, changes);
        Assert.Single(a.Kanban.DecisionsFor(task.Id).Decisions);
        Assert.Empty(b.Kanban.DecisionsFor(task.Id).Decisions);
    }
}
