namespace Shoggoth.Core.Background;

/// <summary>
/// Статус фоновой джобы (docs/internal/plans/BACKGROUND_JOBS.md).
/// Unknown требует ручной проверки. Возврат в Queued допустим только до первой успешной генерации.
/// </summary>
public enum BackgroundJobStatus
{
    Queued,
    Running,
    Done,
    Failed,
    Unknown,
}

/// <summary>
/// Один шаг джобы = один LLM-вызов. Цепочка шагов: выход шага N входит в шаг N+1
/// (вход первого шага — payload). v1: один шаг на джобу; схема допускает несколько.
/// </summary>
public sealed class BackgroundJobStep
{
    /// <summary>Инструкция пользователя («реинтерпретируй развёрнуто», …).</summary>
    public string Instruction { get; set; } = "";
}

/// <summary>
/// Фоновая джоба — единица «хвостовой» очереди низкоприоритетных операций
/// (BACKGROUND_JOBS.md). Живёт в data/background/, переживает рестарты.
/// </summary>
public sealed class BackgroundJob
{
    /// <summary>Короткий id («bg-0001»); счётчик восстанавливается с очереди.</summary>
    public required string Id { get; init; }

    /// <summary>Id типа джобы (реестр <see cref="IBackgroundJobType"/>), напр. «kanban-beautify».</summary>
    public required string Type { get; init; }

    // Исходная ревизия нужна только для применения в этом процессе. Ответы модели не сохраняем.
    internal long? DescriptionRevision { get; set; }
    internal string? DescriptionSourceId { get; set; }

    /// <summary>Полезная нагрузка типа (JSON): для бьютифая — taskId/baseVersionId/selection.</summary>
    public string PayloadJson { get; set; } = "{}";

    /// <summary>Упорядоченная цепочка LLM-вызовов (выход предыдущего → вход следующего).</summary>
    public List<BackgroundJobStep> Steps { get; set; } = [];

    public BackgroundJobStatus Status { get; set; } = BackgroundJobStatus.Queued;

    /// <summary>Число успешных генераций. Null у старых записей без учёта шагов.</summary>
    public int? CompletedSteps { get; set; }

    /// <summary>Индекс начатой генерации без подтверждённого результата.</summary>
    public int? DispatchingStep { get; set; }

    /// <summary>Число попыток исполнения (кап — <see cref="BackgroundJobOptions.MaxAttempts"/>).</summary>
    public int Attempts { get; set; }

    /// <summary>Не раньше этого момента джобу можно брать снова (кулдаун после отказа).</summary>
    public DateTimeOffset? CooldownUntil { get; set; }

    /// <summary>Последняя ошибка (видимость в UI/журнале).</summary>
    public string? LastError { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public DateTimeOffset? UpdatedAt { get; set; }
}
