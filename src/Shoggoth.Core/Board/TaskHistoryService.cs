using System.Text.Json;
using Shoggoth.Core.Events;
using Shoggoth.Core.Storage;

namespace Shoggoth.Core.Board;

/// <summary>
/// Одна запись журнала карточки (CARD_JOURNAL): событие event-лога,
/// отфильтрованное по задаче, с человекочитаемым summary и причиной.
/// </summary>
/// <param name="Seq">Порядковый номер в журнале.</param>
/// <param name="Timestamp">Когда произошло.</param>
/// <param name="Type">Тип события (wire-формат, <see cref="DomainEventTypes"/>).</param>
/// <param name="Actor">Кто сделал.</param>
/// <param name="Summary">Человекочитаемое описание («Бэклог → В работе»).</param>
/// <param name="Reason">Причина (перемещения/ревью), если есть.</param>
public sealed record TaskHistoryEntry(
    long Seq,
    DateTimeOffset Timestamp,
    string Type,
    string Actor,
    string Summary,
    string? Reason);

/// <summary>
/// Журнал карточки (CARD_JOURNAL): виртуальное представление event-лога —
/// события с полем задачи (<c>task</c>/<c>id</c> в payload). Отдельного
/// хранилища нет: events.jsonl — source of truth (§6.2 DESIGN.md), журнал
/// существует с момента создания карточки (первое событие — task.created).
/// </summary>
public sealed class TaskHistoryService
{
    private readonly IEventLog _events;

    public TaskHistoryService(IEventLog events) => _events = events;

    /// <summary>
    /// Журнал карточки: новые записи сверху. <paramref name="limit"/> —
    /// максимум записей (0 — все).
    /// </summary>
    public IReadOnlyList<TaskHistoryEntry> ForTask(string taskId, int limit = 0)
    {
        var result = new List<TaskHistoryEntry>();
        foreach (var ev in _events.Read())
        {
            if (!MatchesTask(ev.PayloadJson, taskId))
            {
                continue;
            }

            var summary = Summarize(ev.Type, ev.PayloadJson);
            result.Add(new TaskHistoryEntry(
                ev.Seq, ev.Timestamp, ev.Type, ev.Actor, summary, ExtractReason(ev.Type, ev.PayloadJson)));
        }

        // Журнал храним в хронологическом порядке — разворачиваем (новые сверху).
        result.Reverse();
        return limit > 0 && result.Count > limit ? result.Take(limit).ToList() : result;
    }

    /// <summary>
    /// Счётчик записей журнала по карточкам одним проходом журнала — для
    /// бейджей «📜 n» на канбане (не дёргать ForTask на каждую карточку).
    /// </summary>
    public IReadOnlyDictionary<string, int> CountsByTask()
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var ev in _events.Read())
        {
            var taskId = TryExtractTaskId(ev.PayloadJson);
            if (taskId is not null)
            {
                counts[taskId] = counts.GetValueOrDefault(taskId) + 1;
            }
        }

        return counts;
    }

    /// <summary>
    /// Событие относится к задаче: поле <c>task</c> (дельты) или <c>Id</c>
    /// (полная карточка в payload) равно taskId. Точное сравнение — T-1 не
    /// ловит события T-12 (старый греп по подстроке в TaskDetails так грешил).
    /// </summary>
    private static bool MatchesTask(string payloadJson, string taskId) =>
        string.Equals(TryExtractTaskId(payloadJson), taskId, StringComparison.Ordinal);

    private static string? TryExtractTaskId(string payloadJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(payloadJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if ((prop.NameEquals("task") || prop.NameEquals("Id"))
                    && prop.Value.ValueKind == JsonValueKind.String)
                {
                    return prop.Value.GetString();
                }
            }

            return null;
        }
        catch (JsonException)
        {
            return null; // битая строка payload — журнал append-only, история цела
        }
    }

    /// <summary>Причина записи: <c>reason</c> (перемещения), иначе <c>comments</c> (ревью).</summary>
    private static string? ExtractReason(string type, string payloadJson)
    {
        var reason = GetStringField(payloadJson, "reason");
        if (!string.IsNullOrWhiteSpace(reason))
        {
            return reason;
        }

        if (type == DomainEventTypes.ReviewRejected)
        {
            var comments = GetStringField(payloadJson, "comments");
            return string.IsNullOrWhiteSpace(comments)
                ? null
                : Truncate(comments.Trim(), 200);
        }

        return null;
    }

    private static string? GetStringField(string payloadJson, string name)
    {
        try
        {
            using var doc = JsonDocument.Parse(payloadJson);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty(name, out var value)
                && value.ValueKind == JsonValueKind.String
                    ? value.GetString()
                    : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Человекочитаемое summary события для журнала.</summary>
    private static string Summarize(string type, string payloadJson) => type switch
    {
        DomainEventTypes.TaskCreated => "Карточка создана",
        DomainEventTypes.TaskStatusChanged => StatusChangeSummary(payloadJson),
        DomainEventTypes.TaskAssigned => AssignSummary(payloadJson),
        DomainEventTypes.TaskUpdated => "Карточка обновлена",
        DomainEventTypes.TaskDecisionLinked => "Решение привязано",
        DomainEventTypes.TaskDecisionRevoked => "Решение отозвано",
        DomainEventTypes.TaskDeleted => "Карточка удалена",
        DomainEventTypes.TaskDescriptionVersioned => "Описание: новая версия",
        DomainEventTypes.TaskDescriptionVersionHidden => "Описание: версия скрыта",
        DomainEventTypes.TaskCleanupFailed => "Ошибка уборки worktree после Done",
        DomainEventTypes.ReviewApproved => "Ревью: одобрено",
        DomainEventTypes.ReviewRejected => "Ревью: отклонено",
        DomainEventTypes.ReviewMergedManually => "Ревью: ручной мердж",
        DomainEventTypes.ReviewApprovedAwaitingHuman => "Ревью: одобрено, ждём мерджа человеком",
        DomainEventTypes.ReviewRejectedAssigneeGone => "Ревью: отклонено (исполнитель недоступен)",
        _ => type, // неизвестный тип — показываем как есть (журнал не молчит)
    };

    private static string StatusChangeSummary(string payloadJson)
    {
        var from = GetStringField(payloadJson, "from");
        var to = GetStringField(payloadJson, "to");
        return from is null || to is null
            ? "Статус изменён"
            : $"{StatusLabel(from)} → {StatusLabel(to)}";
    }

    private static string AssignSummary(string payloadJson)
    {
        var assignee = GetStringField(payloadJson, "assignee");
        return string.IsNullOrWhiteSpace(assignee)
            ? "Исполнитель снят"
            : $"Назначен: {assignee}";
    }

    /// <summary>Статусы в payload — enum.ToString() («InProgress»); показываем по-русски.</summary>
    private static string StatusLabel(string raw) => raw switch
    {
        "Backlog" => "Бэклог",
        "InProgress" => "В работе",
        "Review" => "Ревью",
        "Done" => "Готово",
        "Blocked" => "Заблокировано",
        _ => raw,
    };

    private static string Truncate(string text, int max) =>
        text.Length <= max ? text : text[..max] + "…";
}
