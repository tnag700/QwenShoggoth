namespace Shoggoth.Core.Board;

/// <summary>
/// Источник версии описания карточки (BACKGROUND_JOBS.md волна 2).
/// </summary>
public enum DescriptionVersionSource
{
    /// <summary>Исходный текст при создании задачи. НЕ удаляется и не скрывается.</summary>
    Original,

    /// <summary>Результат бьютифая (первая генерация).</summary>
    Beautify,

    /// <summary>Результат реролла (повторная генерация с контекстом).</summary>
    Reroll,

    /// <summary>Ручная правка человека (инлайн-редактор).</summary>
    Manual,
}

/// <summary>
/// Версия описания карточки канбана (append-only история; BACKGROUND_JOBS.md).
/// Живёт в отдельном сторе (board/task-descriptions.json), НЕ в tasks.json —
/// материализованный кэш доски целиком перезаписывается на каждое изменение,
/// версии его раздули бы.
/// </summary>
public sealed class TaskDescriptionVersion
{
    /// <summary>Короткий id («dv-0001»); счётчик восстанавливается со стора.</summary>
    public required string Id { get; init; }

    /// <summary>Id карточки (T-42).</summary>
    public required string TaskId { get; init; }

    public string Text { get; set; } = "";

    public DescriptionVersionSource Source { get; set; } = DescriptionVersionSource.Original;

    /// <summary>Id фоновой джобы, породившей версию (бьютифай/реролл); иначе null.</summary>
    public string? JobId { get; set; }

    /// <summary>Ревизия карточки на момент подготовки генерации. Старые версии не выбираем повторно.</summary>
    public long? SourceRevision { get; init; }

    /// <summary>
    /// Автор версии (BACKGROUND_JOBS.md волна 3, скетч карточки: «имя_автора (слот)»):
    /// human/director/agent:{id} — для правок и оригинала; id endpoint'а (слота),
    /// сгенерировавшего текст, — для бьютифая/рерола. Null в старых записях.
    /// </summary>
    public string? Author { get; set; }

    /// <summary>Id родительской версии (цепочка генераций); null — оригинал.</summary>
    public string? ParentId { get; set; }

    /// <summary>Скрыта из навигатора (✕). Оригинал скрыть нельзя.</summary>
    public bool Hidden { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}