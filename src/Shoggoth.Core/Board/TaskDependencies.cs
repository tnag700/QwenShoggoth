using System.Collections.Immutable;

namespace Shoggoth.Core.Board;

public sealed record TaskReadiness(bool Ready, string Reason);

public static class TaskDependencies
{
    // Called inside the same KanbanService lock as the write, so concurrent links cannot form a cycle.
    internal static ImmutableArray<string> Validate(string task, IReadOnlyList<string> requested,
        IReadOnlyList<TaskCard> cards)
    {
        var ids = requested.Select(id => id.Trim()).Where(id => id != "").Distinct().ToImmutableArray();
        var board = cards.ToDictionary(card => card.Id);
        var visited = new HashSet<string>();
        var pending = new Stack<string>(ids);
        while (pending.TryPop(out var id))
        {
            if (id == task) throw new InvalidOperationException($"Цикл зависимостей через {task}.");
            if (!visited.Add(id)) continue;
            if (!board.TryGetValue(id, out var card))
                throw new InvalidOperationException($"Зависимость {id} не найдена в проекте.");
            foreach (var blocker in card.DependsOn) pending.Push(blocker);
        }
        return ids;
    }

    public static IReadOnlyDictionary<string, TaskReadiness> Evaluate(IReadOnlyList<TaskCard> cards)
    {
        var board = cards.ToDictionary(card => card.Id);
        return cards.ToDictionary(card => card.Id, Classify);

        TaskReadiness Classify(TaskCard card)
        {
            if (BlockReason(card.DependsOn, board) is { } reason) return new(false, reason);
            if (card.Status != TaskStatus.Backlog) return new(false, $"Статус {card.Status}");
            if (card.Assignee != null) return new(false, "Уже назначена");
            return new(true, "Готова к старту");
        }
    }

    // У завершённого предшественника могли заново открыть или удалить его зависимости.
    // Для слияния сохраняем посещённые ID до публикации, даже если препятствий нет.
    internal static string? BlockReason(ImmutableArray<string> dependencies,
        IReadOnlyDictionary<string, TaskCard> board, HashSet<string>? visited = null)
    {
        if (dependencies.IsDefaultOrEmpty) return null;
        visited ??= [];
        var pending = new Queue<string>(dependencies);
        var waiting = new List<string>();
        while (pending.TryDequeue(out var id))
        {
            if (!visited.Add(id)) continue;
            if (!board.TryGetValue(id, out var card))
            {
                waiting.Add($"{id} (удалена)");
                continue;
            }
            if (card.Status != TaskStatus.Done) waiting.Add(id);
            foreach (var predecessor in card.DependsOn) pending.Enqueue(predecessor);
        }
        return waiting.Count == 0 ? null : "Зависит от " + string.Join(", ", waiting);
    }
}
