using System.Text.Json;
using Shoggoth.Core.Events;
using Shoggoth.Core.Serialization;
using Shoggoth.Core.Storage;

namespace Shoggoth.Core.Board;

/// <summary>
/// Версионирование описаний карточек (BACKGROUND_JOBS.md волна 2): append-only
/// история (оригинал + все сгенерированные/отредактированные варианты), выбор
/// текущей версии, скрытие версий (оригинал — никогда). Координирует
/// <see cref="ITaskDescriptionStore"/> (история), <see cref="KanbanService"/>
/// (текущий текст карточки) и журнал событий.
/// </summary>
public sealed class TaskDescriptionService
{
    private readonly ITaskDescriptionStore _store;
    private readonly KanbanService _kanban;
    private readonly IEventLog _events;
    private readonly object _gate = new();
    private int _counter;
    private bool _counterLoaded;

    public TaskDescriptionService(
        ITaskDescriptionStore store,
        KanbanService kanban,
        IEventLog events)
    {
        _store = store;
        _kanban = kanban;
        _events = events;
    }

    /// <summary>Все версии карточки (по возрастанию создания).</summary>
    public IReadOnlyList<TaskDescriptionVersion> List(string taskId)
    {
        lock (_gate)
        {
            EnsureCounterLoaded();
        }

        return _store.Load()
            .Where(version => version.TaskId == taskId)
            .OrderBy(version => version.CreatedAt)
            .ToList();
    }

    public TaskDescriptionVersion? Find(string taskId, string versionId) =>
        List(taskId).FirstOrDefault(version => version.Id == versionId);

    /// <summary>
    /// Зафиксировать оригинал: если версий у карточки ещё нет, создать версию
    /// source=Original из текущего описания и сделать её текущей. Идемпотентно.
    /// </summary>
    public TaskDescriptionVersion? EnsureOriginal(TaskCard card)
    {
        var existing = List(card.Id);
        if (existing.Count > 0)
        {
            return existing[0];
        }

        lock (_gate)
        {
            // Повторная проверка под локом (гонка двух потоков на первую версию).
            var already = _store.Load().Any(version => version.TaskId == card.Id);
            if (already)
            {
                return List(card.Id)[0];
            }

            EnsureCounterLoaded();
            var version = new TaskDescriptionVersion
            {
                Id = $"dv-{++_counter:D4}",
                TaskId = card.Id,
                Text = card.Description,
                Source = DescriptionVersionSource.Original,
                Author = card.CreatedBy,
            };
            _store.Save(version);
            _kanban.SetDescription(card.Id, card.Description, version.Id, Actors.System);
            EmitVersioned(version);
            return version;
        }
    }

    /// <summary>
    /// Добавить версию (сгенерированную или отредактированную) и сделать текущей:
    /// обновить текст карточки и DescriptionVersionId. Родитель — текущая версия.
    /// <paramref name="author"/> — автор версии для UI («имя_автора (слот)»):
    /// null — автор = <paramref name="actor"/>.
    /// </summary>
    public TaskDescriptionVersion Add(
        string taskId,
        string text,
        DescriptionVersionSource source,
        string? jobId,
        string actor,
        string? author = null,
        long? expectedRevision = null,
        string? sourceVersionId = null)
    {
        lock (_gate)
        {
            EnsureCounterLoaded();

            // Идемпотентность по jobId (краш между записью версии и Complete в
            // раннере): повторный ApplyAsync той же джобы не плодит дубль.
            if (jobId is not null)
            {
                var existing = _store.Load()
                    .FirstOrDefault(v => v.JobId == jobId && v.TaskId == taskId);
                if (existing is not null)
                {
                    // Версия могла сохраниться до сбоя записи карточки. Повторный выбор допустим
                    // только на исходной ревизии. После успеха или ручной правки ревизия уже другая.
                    if (expectedRevision.HasValue && existing.SourceRevision == expectedRevision && existing.Text == text &&
                        _kanban.SetDescription(taskId, existing.Text, existing.Id, actor, expectedRevision) is not null)
                        EmitVersioned(existing);
                    return existing;
                }
            }

            var card = _kanban.Find(taskId)
                ?? throw new InvalidOperationException($"Карточка {taskId} не найдена");

            var version = new TaskDescriptionVersion
            {
                Id = $"dv-{++_counter:D4}",
                TaskId = taskId,
                Text = text,
                Source = source,
                JobId = jobId,
                SourceRevision = expectedRevision,
                ParentId = expectedRevision.HasValue ? sourceVersionId : card.DescriptionVersionId,
                Author = author ?? actor,
            };
            _store.Save(version);
            // Сохраняем вариант даже при конфликте, но выбор версии и проверка
            // ревизии выполняются вместе под блокировкой доски.
            if (_kanban.SetDescription(taskId, text, version.Id, actor, expectedRevision) is not null)
                EmitVersioned(version);
            return version;
        }
    }

    /// <summary>Сделать версию текущей (навигатор ←/→): текст карточки = текст версии.</summary>
    public bool Select(string taskId, string versionId, string actor)
    {
        var version = Find(taskId, versionId);
        if (version is null)
        {
            return false;
        }

        _kanban.SetDescription(taskId, version.Text, version.Id, actor);
        return true;
    }

    /// <summary>
    /// Скрыть версию из навигатора (✕). Оригинал скрыть нельзя — false.
    /// </summary>
    public bool Hide(string taskId, string versionId, string actor)
    {
        var version = Find(taskId, versionId);
        if (version is null || version.Source == DescriptionVersionSource.Original)
        {
            return false;
        }

        // Под локом — как Add/EnsureOriginal (иначе гонка с параллельной
        // записью версии; событие — внутри, по конвенции класса).
        lock (_gate)
        {
            version.Hidden = true;
            _store.Save(version);
            _events.Append(new DomainEvent
            {
                Type = DomainEventTypes.TaskDescriptionVersionHidden,
                PayloadJson = JsonSerializer.Serialize(
                    new { task = taskId, version = versionId, actor }, DomainJson.Options),
                Actor = actor,
            });
        }

        return true;
    }

    private void EnsureCounterLoaded()
    {
        if (_counterLoaded)
        {
            return;
        }

        _counterLoaded = true;
        foreach (var version in _store.Load())
        {
            if (version.Id.StartsWith("dv-", StringComparison.Ordinal)
                && int.TryParse(version.Id[3..], out var number)
                && number > _counter)
            {
                _counter = number;
            }
        }
    }

    private void EmitVersioned(TaskDescriptionVersion version) =>
        _events.Append(new DomainEvent
        {
            Type = DomainEventTypes.TaskDescriptionVersioned,
            PayloadJson = JsonSerializer.Serialize(
                new
                {
                    task = version.TaskId,
                    version = version.Id,
                    source = version.Source.ToString(),
                    job = version.JobId,
                },
                DomainJson.Options),
            Actor = Actors.System,
        });
}