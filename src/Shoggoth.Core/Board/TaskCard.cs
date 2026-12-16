using Shoggoth.Core.Agents;
using Shoggoth.Core.Events;

namespace Shoggoth.Core.Board;

/// <summary>Колонки канбана (DESIGN.md §6.1).</summary>
public enum TaskStatus
{
    Backlog,
    InProgress,
    Review,
    Done,
    Blocked,
}

/// <summary>Политика слияния задачи (DESIGN.md §9.2).</summary>
public enum MergePolicy
{
    /// <summary>Директор мерджит сам.</summary>
    Auto,

    /// <summary>Директор мерджит, человек может veto.</summary>
    Director,

    /// <summary>Только человек мерджит через UI.</summary>
    Human,
}

/// <summary>
/// Карточка канбана (DESIGN.md §6.1). Изменения идут через события (§6.2):
/// tasks.json — материализованный кэш, events.jsonl — source of truth.
/// </summary>
public sealed class TaskCard
{
    public required string Id { get; init; }

    /// <summary>Версия карточки. Даже возврат к прежнему тексту — новая редакция.</summary>
    public long Revision { get; set; }

    // У отозванных решений сохраняем привязки для истории.
    public System.Collections.Immutable.ImmutableArray<Guid> DecisionIds { get; set; } = [];

    // Все поля карточки — значения либо неизменяемые объекты. Отделяем
    // прочитанную версию от изменяемого кэша доски перед асинхронной работой.
    internal TaskCard Snapshot() => (TaskCard)MemberwiseClone();

    public string Title { get; set; } = "";

    public string Description { get; set; } = "";

    public TaskStatus Status { get; set; } = TaskStatus.Backlog;

    public AgentId? Assignee { get; set; }

    /// <summary>Id репозитория из harness.json (настраиваемый, DESIGN.md §15).</summary>
    public string? Repo { get; set; }

    public int Priority { get; set; }
    public System.Collections.Immutable.ImmutableArray<string> DependsOn { get; set; } = [];

    /// <summary>"human" | "director" | "agent:&lt;id&gt;" — кто создал (канон — <see cref="Actors"/>).</summary>
    public string CreatedBy { get; set; } = Actors.Human;

    public MergePolicy MergePolicy { get; set; } = MergePolicy.Director;

    public string AcceptanceCriteria { get; set; } = "";

    /// <summary>
    /// Id текущей версии описания (BACKGROUND_JOBS.md волна 2). Null — до первого
    /// версионирования (оригинал ещё не зафиксирован в сторе версий).
    /// </summary>
    public string? DescriptionVersionId { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public DateTimeOffset? UpdatedAt { get; set; }
}
