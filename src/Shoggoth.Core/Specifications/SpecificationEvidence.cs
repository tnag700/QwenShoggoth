using System.Collections.Immutable;
using Shoggoth.Core.Board;
using Shoggoth.Core.Review;
using TaskStatus = Shoggoth.Core.Board.TaskStatus;

namespace Shoggoth.Core.Specifications;

// Данные фиксируются в порядке старта. Завершение не поднимает старую попытку над новой.
public sealed record SpecAttempt(Guid Id, SpecTest Test, ImmutableDictionary<string, long> Criteria,
    DateTimeOffset CreatedAt, long TaskRevision, DateTimeOffset Started, DateTimeOffset? Finished,
    MergeInputs? Inputs, string? Before, string? After, ImmutableArray<string> Regressed)
{
    internal bool Matches(RegressionAttempt a) => a.Inputs == Inputs && a.At == Finished
        && a.File == Test.File && a.Test == Test.Test && a.Comparison is { } result
        && result.Before == Before && result.After == After && Regressed.SequenceEqual(result.Regressed);
}

public sealed record SpecCheck(bool Passed, string Reason, DateTimeOffset CheckedAt);

public sealed partial class SpecificationService
{
    public Guid Begin(SpecTest test)
    {
        var current = snapshot;
        var criteria = current.Document.Nodes.Where(n => n.ActiveCriterion && n.Tests.Contains(test))
            .ToImmutableDictionary(n => n.Id, n => current.Versions[n.Id].CheckRevision);
        if (criteria.Count == 0) return Guid.Empty;
        var card = board.Find(test.TaskId);
        if (card?.Status != TaskStatus.Review || !current.Linked(card))
            throw new InvalidOperationException("Привязка устарела. Сверьте задачу и статус Review.");
        var attempt = new SpecAttempt(Guid.NewGuid(), test, criteria, card.CreatedAt, card.Revision,
            DateTimeOffset.UtcNow, null, null, null, null, []);
        Commit(current, Advance(current) with { Attempts = current.Attempts.Insert(0, attempt) }, cards =>
        {
            if (!cards.Any(c => c.Id == test.TaskId && c.CreatedAt == card.CreatedAt &&
                c.Status == TaskStatus.Review && c.Revision == card.Revision)) throw Conflict();
        });
        return attempt.Id;
    }

    public void Finish(Guid id, RegressionAttempt? result)
    {
        if (id == Guid.Empty) return;
        var current = snapshot;
        var attempt = current.Attempts.First(a => a.Id == id);
        if (attempt.Finished != null) return;
        if (result != null && (result.At < attempt.Started || result.Inputs.TaskId != attempt.Test.TaskId ||
            result.File != attempt.Test.File || result.Test != attempt.Test.Test))
            throw new InvalidOperationException("Время, задача, файл или имя теста не совпали с запуском.");
        var finished = attempt with
        {
            Finished = result?.At ?? DateTimeOffset.UtcNow,
            Inputs = result?.Inputs,
            Before = result?.Comparison?.Before,
            After = result?.Comparison?.After,
            Regressed = result?.Comparison is { } comparison ? [.. comparison.Regressed] : []
        };
        Commit(current, Advance(current) with { Attempts = current.Attempts.Replace(attempt, finished) });
    }

    private static Dictionary<(string, SpecTest), SpecAttempt> Latest(SpecSnapshot current)
    {
        var latest = new Dictionary<(string, SpecTest), SpecAttempt>();
        foreach (var attempt in current.Attempts)
            foreach (var id in attempt.Criteria.Keys)
                latest.TryAdd((id, attempt.Test), attempt);
        return latest;
    }

    public async Task<Dictionary<(string Id, SpecTest Test), SpecCheck>> VerifyAsync(
        Func<MergeInputs, Task<bool>> isCurrent, Func<string, IReadOnlyList<RegressionAttempt>> history)
    {
        var current = snapshot;
        var latest = Latest(current);
        var links = current.Document.Nodes.Where(n => n.ActiveCriterion)
            .SelectMany(n => n.Tests.Select(t => (n.Id, Test: t))).ToArray();
        var candidates = links.Select(k => latest.GetValueOrDefault(k)).OfType<SpecAttempt>()
            .Where(a => a.After == "Passed" && a.Before is "Passed" or "Failed").DistinctBy(a => a.Id).ToArray();

        var inputs = new Dictionary<MergeInputs, (bool Current, DateTimeOffset CheckedAt)>();
        foreach (var attempt in candidates)
        {
            if (attempt.Inputs is not { } target || inputs.ContainsKey(target)) continue;
            var started = DateTimeOffset.UtcNow;
            try { inputs[target] = (await isCurrent(target), started); }
            catch (Exception) { inputs[target] = (false, started); }
        }

        // Сверяем запись именно этого запуска, включая соседние тесты. Общий успех сборки не участвует.
        var recorded = new HashSet<Guid>();
        foreach (var group in candidates.GroupBy(a => a.Test.TaskId))
        {
            try
            {
                var journal = history(group.Key);
                foreach (var attempt in group)
                {
                    // Журнал идёт от новых к старым. Проверка другого сценария может опровергнуть успех соседа.
                    var last = journal.FirstOrDefault(e =>
                        (e.File == attempt.Test.File && e.Test == attempt.Test.Test)
                        || (e.Inputs == attempt.Inputs && e.Comparison?.Regressed.Contains(attempt.Test.Test) == true));
                    if (last != null && attempt.Matches(last)) recorded.Add(attempt.Id);
                }
            }
            catch (Exception) { /* Нечитаемый журнал не подтверждает результат. */ }
        }

        var now = DateTimeOffset.UtcNow;
        var checks = new Dictionary<(string, SpecTest), SpecCheck>();
        var live = snapshot;
        var final = Latest(live);
        var valid = false;
        var tasks = new Dictionary<string, TaskCard>();
        try
        {
            if (store.Matches(hash))
                withOwner(() => board.WithCards(cards =>
                {
                    tasks = cards.ToDictionary(c => c.Id, c => c.Snapshot());
                    valid = ReferenceEquals(live, snapshot);
                }));
        }
        catch (Exception) { /* Проект недоступен. Старый снимок нельзя считать подтверждённым. */ }
        foreach (var key in links)
        {
            var a = latest.GetValueOrDefault(key);
            var reason = !valid ? "Проект или снимок изменился"
                : a == null ? "Нет связанной попытки"
                : final.GetValueOrDefault(key) != a ? "Попытка изменилась во время сверки"
                : StaleReason(live, key.Id, a, tasks.GetValueOrDefault(key.Test.TaskId), recorded, inputs);
            var checkedAt = a?.Inputs is { } target && inputs.TryGetValue(target, out var verification)
                ? verification.CheckedAt : now;
            checks[key] = new(reason == null, reason ?? (a?.Before == "Failed" ? "Воспроизведено и исправлено" : "Пройден"), checkedAt);
        }
        return checks;
    }

    private static string? StaleReason(SpecSnapshot live, string id, SpecAttempt attempt, TaskCard? task,
        HashSet<Guid> recorded, Dictionary<MergeInputs, (bool Current, DateTimeOffset CheckedAt)> inputs)
    {
        if (!live.Versions.TryGetValue(id, out var version)) return "Критерий удалён";
        if (version.CheckRevision != attempt.Criteria[id])
        {
            var change = live.Changes.FirstOrDefault(c => c.Revision == version.CheckRevision);
            return $"Изменено в редакции {version.CheckRevision} · {change?.PathTo(id)}";
        }
        if (task == null || task.CreatedAt != attempt.CreatedAt) return "Задача удалена или заменена";
        if (task.Revision != attempt.TaskRevision || task.Status != TaskStatus.Review) return "Задача изменена или вышла из Review";
        if (attempt.Finished == null) return "Идёт проверка или результат не сохранён";
        if (attempt.Inputs == null || attempt.After == null) return "Отмена или ошибка сравнения";
        if (attempt.After != "Passed" || attempt.Before is not ("Failed" or "Passed")) return "Нет подтверждённого прохождения";
        if (!recorded.Contains(attempt.Id)) return "Попытка недоступна или в журнале есть более новая";
        if (!inputs.GetValueOrDefault(attempt.Inputs).Current) return "Изменились SHA, конфигурация или сверка не удалась";
        return null;
    }
}
