using System.Collections.Immutable;
using System.Text.Json;
using Shoggoth.Core.Events;
using Shoggoth.Core.Serialization;

namespace Shoggoth.Core.Board;

/// <summary>Явное решение человека. Опросы и сообщения не пополняют этот каталог.</summary>
public sealed record ProjectDecision(Guid Id, string Text, DateTimeOffset CreatedAt, DateTimeOffset? RevokedAt = null)
{
    public const int MaxLength = 1000;
    public const int MaxCount = 100;
    public const int MaxActivePerCard = 5;
}

public abstract record DecisionEdit
{
    private DecisionEdit() { }
    public sealed record Save(string Text) : DecisionEdit;
    public sealed record Link(Guid Id) : DecisionEdit;
    public sealed record Revoke(Guid Id) : DecisionEdit;
}

internal readonly record struct DecisionChange(bool Changed, string? JournalWarning);

/// <summary>Снимок формы. Номера T-1 и ревизии могут совпадать у разных проектов.</summary>
public sealed class DecisionForm
{
    internal DecisionForm(KanbanService board, TaskCard card, ImmutableArray<ProjectDecision> decisions,
        IReadOnlyList<TaskCard> tasks)
    {
        Owner = board;
        TaskId = card.Id;
        Revision = card.Revision;
        Linked = card.DecisionIds;
        Decisions = decisions;
        // Отзыв затронет сразу несколько карточек. Не подтверждаем новые связи вслепую.
        Revisions = tasks.Where(t => t.DecisionIds.Any(Linked.Contains)).ToDictionary(t => t.Id, t => t.Revision);
    }

    internal KanbanService Owner { get; }
    internal IReadOnlyDictionary<string, long> Revisions { get; }
    public string TaskId { get; }
    public long Revision { get; }
    public ImmutableArray<Guid> Linked { get; }
    public ImmutableArray<ProjectDecision> Decisions { get; }
}

public sealed partial class KanbanService
{
    public DecisionForm DecisionsFor(string taskId)
    {
        lock (_gate)
        {
            var tasks = _board.Load();
            var card = tasks.FirstOrDefault(c => c.Id == taskId)
                ?? throw new InvalidOperationException("Карточка удалена.");
            return new DecisionForm(this, card, _board.Decisions, tasks);
        }
    }

    internal DecisionChange ChangeDecision(DecisionForm form, DecisionEdit edit)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(form.Owner, this))
                throw new InvalidOperationException("Сменился проект. Откройте карточку заново.");
            var card = FindForWrite(form.TaskId) ?? throw new InvalidOperationException("Карточка удалена.");
            CheckRevision(card, form.Revision);
            return edit is DecisionEdit.Revoke revoke ? RevokeDecision(form, revoke.Id) : LinkDecision(card, edit);
        }
    }

    internal void NotifyDecisionChanged() => SafeEvents.Invoke(Changed, OnEventError);

    private static void CheckRevision(TaskCard card, long? revision)
    {
        if (card.Revision != revision)
            throw new InvalidOperationException($"Карточка {card.Id} изменилась. Обновите решения перед сохранением.");
    }

    private IEnumerable<ProjectDecision> ActiveDecisions(TaskCard card) =>
        _board.Decisions.Where(d => d.RevokedAt is null && card.DecisionIds.Contains(d.Id));

    private DecisionChange LinkDecision(TaskCard card, DecisionEdit edit)
    {
        var decisions = _board.Decisions;
        var decision = edit switch
        {
            DecisionEdit.Save save => NewOrExisting(decisions, save.Text),
            DecisionEdit.Link link => decisions.FirstOrDefault(d => d.Id == link.Id && d.RevokedAt is null)
                ?? throw new InvalidOperationException("Решение недоступно или отозвано."),
            _ => throw new ArgumentOutOfRangeException(nameof(edit)),
        };
        if (card.DecisionIds.Contains(decision.Id)) return default;
        if (ActiveDecisions(card).Count() >= ProjectDecision.MaxActivePerCard)
            throw new InvalidOperationException($"На задачу можно привязать до {ProjectDecision.MaxActivePerCard} действующих решений.");

        if (!decisions.Contains(decision)) decisions = decisions.Add(decision);
        card.DecisionIds = card.DecisionIds.Add(decision.Id);
        return SaveDecisions(decisions, [card], decision.Id, DomainEventTypes.TaskDecisionLinked);
    }

    private static ProjectDecision NewOrExisting(ImmutableArray<ProjectDecision> decisions, string text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > ProjectDecision.MaxLength)
            throw new InvalidOperationException($"Введите текст решения до {ProjectDecision.MaxLength} символов.");
        text = text.Trim();
        var existing = decisions.FirstOrDefault(d => d.RevokedAt is null && d.Text == text);
        if (existing is not null) return existing;
        if (decisions.Length >= ProjectDecision.MaxCount)
            throw new InvalidOperationException($"В проекте уже {ProjectDecision.MaxCount} решений, включая отозванные.");
        return new ProjectDecision(Guid.NewGuid(), text, DateTimeOffset.UtcNow);
    }

    private DecisionChange RevokeDecision(DecisionForm form, Guid id)
    {
        var decisions = _board.Decisions;
        var decision = decisions.FirstOrDefault(d => d.Id == id && d.RevokedAt is null);
        if (decision is null || !form.Linked.Contains(id))
            throw new InvalidOperationException("У задачи нет такого действующего решения.");
        var changes = new List<TaskCard>();
        foreach (var task in _board.Load().Where(t => t.DecisionIds.Contains(id)))
        {
            EnsureWritable(task.Id);
            CheckRevision(task, form.Revisions.TryGetValue(task.Id, out var rev) ? rev : null);
            changes.Add(task.Snapshot());
        }
        return SaveDecisions(decisions.Replace(decision, decision with { RevokedAt = DateTimeOffset.UtcNow }),
            changes, id, DomainEventTypes.TaskDecisionRevoked);
    }

    private DecisionChange SaveDecisions(ImmutableArray<ProjectDecision> decisions, List<TaskCard> changes, Guid id, string eventType)
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var card in changes)
        {
            card.Revision++;
            card.UpdatedAt = now;
        }
        _board.SaveDecisions(decisions, changes);

        // Снимок уже содержит все связи и дату отзыва. Не повторяем запись и пробуем
        // записать остальные события, даже если на одной карточке журнал отказал.
        var failed = new List<string>();
        foreach (var card in changes)
        {
            var entry = new DomainEvent
            {
                Type = eventType,
                Actor = Actors.Human,
                PayloadJson = JsonSerializer.Serialize(new { task = card.Id, decision = id }, DomainJson.Options),
            };
            try { _events.Append(entry); }
            catch (Exception ex) { failed.Add($"{card.Id} ({ex.GetType().Name})"); }
        }
        return new DecisionChange(true, failed.Count == 0 ? null
            : $"Не удалось записать события в журнал для {string.Join(", ", failed)}. История сохранена в решениях задачи.");
    }
}
