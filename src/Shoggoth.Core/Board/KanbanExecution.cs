using Shoggoth.Core.Agents;

namespace Shoggoth.Core.Board;

public sealed partial class KanbanService
{
    public ProjectBuildMonitor? Builds { get; init; }

    private readonly Dictionary<string, HashSet<string>> _writes = new();

    private sealed class WriteLease(Action release) : IDisposable
    {
        public void Dispose() => release();
    }

    internal IDisposable BeginFileWrite(string id, AgentId worker)
    {
        lock (_gate)
        {
            var card = FindForWrite(id);
            if (card is null || card.Assignee != worker || card.Status is not (TaskStatus.Backlog or TaskStatus.InProgress))
                throw new InvalidOperationException($"Задача {id} больше не доступна для записи.");
            HashSet<string> required = [];
            CheckDependencies(card, required);
            if (!_writes.TryAdd(id, required))
                throw new InvalidOperationException($"Запись по {id} ещё идёт.");
            return new WriteLease(() => { lock (_gate) _writes.Remove(id); });
        }
    }

    private void CheckCompletion(TaskCard card, MergeReservation? owner)
    {
        // Recovery фиксирует уже выполненную публикацию. Проверка относится к
        // рабочей папке проекта, она не может удостоверять чужой git worktree.
        if (Builds is null || owner?.KeepForRecovery == true) return;
        if (_writes.Count > 0) throw new InvalidOperationException("Идёт запись файлов. Дождитесь проверки новой версии.");
        var proof = Builds.Current;
        if (proof?.Accepted != true || Builds.RequiresRuntime && proof.RuntimePassed != true)
            throw new InvalidOperationException($"{card.Id} нельзя закрыть. " + ProjectBuildMonitor.Describe(proof));
    }

    internal Func<AgentId, string, AssignmentHandoff?>? ReservePrevious { private get; set; }
    private AssignmentHandoff? CheckAssignment(TaskCard card, AgentId? assignee) =>
        card.Assignee is { } previous && previous != assignee
            ? ReservePrevious?.Invoke(previous, card.Id) : null;

    internal sealed class AssignmentHandoff(Action detach, Action release) : IDisposable
    {
        internal void Commit() => detach();
        public void Dispose() => release();
    }
}
