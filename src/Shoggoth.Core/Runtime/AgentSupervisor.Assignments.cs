using Shoggoth.Core.Agents;
using Shoggoth.Core.Board;
using Stage = Shoggoth.Core.Board.TaskStatus;

namespace Shoggoth.Core.Runtime;

public sealed partial class AgentSupervisor
{
    // Проверка перед спавном и подготовкой git. При записи обязательно повторяем
    // под блокировкой доски, так как подготовка каталога может занять время.
    private TaskCard CheckAssignmentStart(string taskId, AgentId? next)
    {
        var card = _kanban.Find(taskId)
            ?? throw new InvalidOperationException($"Задача {taskId} не найдена на доске");
        _kanban.EnsureDependenciesDone(taskId);
        if (ManagedTeams && card.Assignee is { } id && id != next && _sessions.TryGetValue(id, out var previous)
            && previous.Agent.CurrentTaskId == taskId && !previous.Killed
            && (previous.Running || previous.Compacting || HasQueuedWork(previous)))
            throw StillWorking(id, taskId);
        return card;
    }

    private static bool HasQueuedWork(AgentSession session)
    {
        lock (session.InboxGate) return session.Inbox.Count != 0;
    }

    private static InvalidOperationException StillWorking(AgentId id, string taskId) =>
        new($"Задача {taskId} занята агентом {id.Value}. Дождитесь его отчёта или остановите его перед заменой.");

    // Доска уже захвачена. Не ждём входа в сессию под этой блокировкой.
    private KanbanService.AssignmentHandoff? ReservePrevious(AgentId id, string taskId)
    {
        if (!ManagedTeams || !_sessions.TryGetValue(id, out var prior)) return null;
        if (!prior.TryBeginTurn()) throw StillWorking(id, taskId);
        bool inbox = false, session = false;
        void Release()
        {
            if (session) Monitor.Exit(prior);
            if (inbox) Monitor.Exit(prior.InboxGate);
            prior.EndTurn();
        }
        try
        {
            Monitor.TryEnter(prior.InboxGate, ref inbox);
            if (inbox) Monitor.TryEnter(prior, ref session);
            if (!session || prior.Compacting || (!prior.Killed && prior.Inbox.Count != 0))
                throw StillWorking(id, taskId);
            return new KanbanService.AssignmentHandoff(() =>
            {
                if (prior.Agent.CurrentTaskId != taskId) return;
                prior.Agent.CurrentTaskId = null;
                if (prior.UsesTaskWorktree) prior.WorkDir = null;
                prior.UsesTaskWorktree = prior.CheckRestoredWorktree = false;
                try { _store?.SaveState(ToRecord(prior)); }
                catch (Exception ex) { OnEventError(ex); } // доска уже сохранена
            }, Release);
        }
        catch { Release(); throw; }
    }

    private IDisposable CheckWorkerWrite(AgentSession worker)
    {
        if (worker.Agent.CurrentTaskId is not { } id || _kanban.Find(id) is not { } card ||
            card.Assignee != worker.Agent.Id || worker.Killed)
            throw new InvalidOperationException("Для записи нужна своя карточка. Менеджер должен назначить её через task_id или assign_task.");
        if (card.Status is Stage.Done or Stage.Blocked or Stage.Review)
            throw new InvalidOperationException($"Запись по {id} закрыта. Верните карточку в работу.");
        return _kanban.BeginFileWrite(id, worker.Agent.Id);
    }
}
