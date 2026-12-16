using Shoggoth.Core.Events;

namespace Shoggoth.Core.Board;

public sealed partial class KanbanService
{
    /// <summary>Отозвать приёмку завершённого проекта при подтверждённом сбое запуска.</summary>
    public IReadOnlyList<TaskCard> InvalidateFailedDelivery(BuildProof proof, TaskCard? reviewing = null)
    {
        if (proof is not { Success: false, RuntimePassed: false }) return [];

        TaskCard[] reopened;
        lock (_gate)
        {
            if (_writes.Count != 0 || _merging.Count != 0) return [];
            var cards = _board.Load();
            if (reviewing is null) reopened = DeliveryLeaves(cards);
            else
            {
                var current = cards.FirstOrDefault(c => c.Id == reviewing.Id);
                if (current?.Status != TaskStatus.Review || current.Revision != reviewing.Revision) return [];
                CheckDependencies(current);
                reopened = [current.Snapshot()];
            }
            if (reopened.Length == 0) return [];

            var reason = $"Сбой запуска [{proof.Digest[..Math.Min(12, proof.Digest.Length)]}]. " +
                proof.Detail[..Math.Min(140, proof.Detail.Length)];
            var changes = reopened.Select(card =>
                ApplyStatusChange(card, TaskStatus.InProgress, Actors.System, reason, proof.Digest)).ToArray();

            // Повторная проверка тех же исходников могла уже заменить этот результат.
            if (!ReferenceEquals(Builds?.Current, proof)) return [];
            // Одна замена снимка сохраняет все листья вместе с прежним каталогом решений.
            _board.SaveDecisions(_board.Decisions, reopened);
            foreach (var change in changes)
                SafeEvents.AppendAfterCommit(_events, change, "отзыв приёмки");
        }

        SafeEvents.Invoke(Changed, OnEventError);
        return reopened.Select(card => card.Snapshot()).ToArray();
    }

    private static TaskCard[] DeliveryLeaves(IReadOnlyList<TaskCard> cards)
    {
        if (cards.Count == 0 || cards.Any(card => card.Status != TaskStatus.Done)) return [];
        var predecessors = cards.SelectMany(card => card.DependsOn).ToHashSet();
        // Если предок удалён, цепочка не готова для InProgress.
        if (!predecessors.IsSubsetOf(cards.Select(card => card.Id))) return [];
        return cards.Where(card => !predecessors.Contains(card.Id))
            .Select(card => card.Snapshot()).ToArray();
    }
}
