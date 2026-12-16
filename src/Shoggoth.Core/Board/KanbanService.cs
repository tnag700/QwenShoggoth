using System.Text.Json;
using Shoggoth.Core.Agents;
using Shoggoth.Core.Events;
using Shoggoth.Core.Serialization;
using Shoggoth.Core.Storage;

namespace Shoggoth.Core.Board;

/// <summary>
/// Канбан-сервис (DESIGN.md §6): мутации идут через события (event-sourced),
/// tasks.json — материализованный кэш. Актор — "human", "director", "agent:&lt;id&gt;".
/// Счётчик id задач восстанавливается с доски (устойчив к рестарту, §8.3).
/// </summary>
public sealed partial class KanbanService
{
    private readonly ITaskBoard _board;
    private readonly IEventLog _events;
    private readonly object _gate = new();
    private int _taskCounter;
    private readonly Dictionary<string, MergeReservation> _merging = new();
    // Только для отмены ручного Done → Blocked. После перезапуска либо любой
    // новой ревизии восстановить право на отмену из истории нельзя.
    private readonly Dictionary<string, long> _blockedFromDone = new();

    // Блокировку доски не держим во время Git. До публикации защищаем
    // карточку и сохраняем готовность цепочки её предшественников.
    internal sealed class MergeReservation(KanbanService board, string id) : IDisposable
    {
        // Если Git уже обновлён, до очистки журнала сохраняем запрет записи
        // даже после выхода из операции. У маркера нет внешнего владельца.
        internal bool IsRecoveryMarker { get; init; }
        internal bool KeepForRecovery { get; set; }
        internal HashSet<string> Predecessors { get; } = [];

        public void Complete(string actor, string reason) =>
            board.MoveCore(id, TaskStatus.Done, actor, reason, this);

        public void Dispose()
        {
            lock (board._gate)
            {
                if (board._merging.GetValueOrDefault(id) != this) return;
                board._merging.Remove(id);
                if (KeepForRecovery) board.ProtectPublication(id);
            }
        }
    }

    internal void ProtectPublication(string id)
    {
        lock (_gate)
            _merging.TryAdd(id, new MergeReservation(this, id) { IsRecoveryMarker = true });
    }

    internal MergeReservation? TryReserveMerge(TaskCard expected, bool recovery = false)
    {
        lock (_gate)
        {
            var current = Find(expected.Id);
            if (current is null || current.Status != expected.Status || current.Revision != expected.Revision
                || current.Assignee != expected.Assignee || current.MergePolicy != expected.MergePolicy
                || current.Repo != expected.Repo)
                return null;
            if (current.Status != TaskStatus.Review && !(recovery && current.Status == TaskStatus.Done))
                return null;
            if (_merging.TryGetValue(expected.Id, out var existing) && !(recovery && existing.IsRecoveryMarker))
                return null;

            var reservation = new MergeReservation(this, expected.Id) { KeepForRecovery = recovery };
            if (!recovery) CheckDependencies(current, reservation.Predecessors);
            _merging[expected.Id] = reservation;
            return reservation;
        }
    }

    private TaskCard? FindForWrite(string id, MergeReservation? owner = null)
    {
        EnsureWritable(id, owner);
        return Find(id);
    }

    private void EnsureWritable(string id, MergeReservation? owner = null)
    {
        if (_writes.ContainsKey(id))
            throw new InvalidOperationException($"Дождитесь окончания записи файлов по {id}.");
        if (_merging.GetValueOrDefault(id) != owner)
            throw new InvalidOperationException($"Задача {id} сейчас сливается в base. Повторите после завершения.");
    }

    /// <summary>Проверка перед подготовкой исполнителя. При записи доска проверит цепочку повторно.</summary>
    public void EnsureDependenciesDone(string taskId)
    {
        lock (_gate)
        {
            var task = Find(taskId) ?? throw new InvalidOperationException($"Задача {taskId} не найдена.");
            CheckDependencies(task);
        }
    }

    private void CheckDependencies(TaskCard task, HashSet<string>? predecessors = null)
    {
        if (task.DependsOn.IsDefaultOrEmpty) return;
        var board = _board.Load().ToDictionary(card => card.Id);
        if (TaskDependencies.BlockReason(task.DependsOn, board, predecessors) is { } reason)
            throw new InvalidOperationException($"Задача {task.Id} пока недоступна. {reason}.");
    }

    private void EnsureNotRequiredForMerge(string id)
    {
        if (_writes.Values.Any(required => required.Contains(id)))
            throw new InvalidOperationException($"Сейчас идёт запись по задаче, зависимой от {id}.");
        foreach (var (task, reservation) in _merging)
            if (reservation.Predecessors.Contains(id))
                throw new InvalidOperationException($"Сейчас сливается задача {task}, зависящая от {id}. Повторите после завершения.");
    }

    private static bool RequiresCompletedDependencies(TaskStatus status) =>
        status is TaskStatus.InProgress or TaskStatus.Review or TaskStatus.Done;

    /// <summary>Доска изменилась (создание/перемещение/назначение) — для live-UI.</summary>
    public event Action? Changed;

    /// <summary>
    /// Буфер сигналов внимания (USER_ATTENTION): ask_human — «агент ждёт
    /// ответа человека». Nullable: тесты могут не заводить буфер.
    /// </summary>
    public AttentionService? Attention { get; set; }

    public KanbanService(ITaskBoard board, IEventLog events)
    {
        _board = board;
        _events = events;
        foreach (var card in board.Load())
        {
            if (TryParseTaskId(card.Id, out var number))
            {
                _taskCounter = Math.Max(_taskCounter, number);
            }
        }

        // D-2 (волна 4): журнал событий — второй источник для счётчика. Битый или
        // очищенный tasks.json больше не сбрасывает счётчик в ноль: иначе T-1
        // переиспользуется и коллидирует со старыми worktree/ветками. Полная
        // карточка лежит в payload task.created/task.updated, дельты — в поле task.
        foreach (var ev in events.Read())
        {
            if (ev.Type.StartsWith(DomainEventTypes.TaskPrefix, StringComparison.Ordinal)
                && TryExtractTaskId(ev.PayloadJson, out var taskId)
                && TryParseTaskId(taskId, out var number))
            {
                _taskCounter = Math.Max(_taskCounter, number);
            }
        }
    }

    /// <summary>
    /// D-8 (волна 4): исключение подписчика Changed фиксируется в журнале
    /// событий и не ломает мутацию доски.
    /// </summary>
    private void OnEventError(Exception ex) => SafeEvents.ReportSubscriberError(_events, ex);

    public TaskCard Create(
        string title,
        string actor = Actors.Human,
        string description = "",
        string? repo = null,
        int priority = 0,
        string acceptanceCriteria = "",
        MergePolicy mergePolicy = MergePolicy.Director,
        IReadOnlyList<string>? dependencies = null)
    {
        // Мелочь (волна 4): title триммим и не даём создать карточку из пробелов
        // (агент мог передать «   » — пустая карточка молча попадала в бэклог).
        title = title?.Trim() ?? "";
        if (title.Length == 0)
        {
            throw new ArgumentException("title не может быть пустым", nameof(title));
        }

        TaskCard card;
        lock (_gate)
        {
            var id = $"T-{_taskCounter + 1}";
            var links = dependencies is { Count: > 0 }
                ? TaskDependencies.Validate(id, dependencies, _board.Load()) : [];
            _taskCounter++;
            card = new TaskCard
            {
                Id = id,
                DependsOn = links,
                Title = title,
                Description = description,
                Status = TaskStatus.Backlog,
                CreatedBy = actor,
                Repo = repo,
                Priority = priority,
                AcceptanceCriteria = acceptanceCriteria,
                MergePolicy = mergePolicy,
            };
            _board.Save(card);
            _events.Append(new DomainEvent
            {
                Type = DomainEventTypes.TaskCreated,
                PayloadJson = JsonSerializer.Serialize(card, DomainJson.Options),
                Actor = actor,
            });
        }

        // D-8 (волна 4): событие ВНЕ лока — код UI-обработчика не должен
        // исполняться под локом канбана, а его исключение не должно ломать
        // мутацию (SafeEvents изолирует подписчиков друг от друга).
        SafeEvents.Invoke(Changed, OnEventError);
        return card;
    }

    /// <summary>
    /// Переместить карточку. <paramref name="reason"/> — опциональная короткая
    /// причина (CARD_JOURNAL): попадает в payload события и в журнал карточки,
    /// чтобы человек видел, почему задача переезжает/прыгает туда-сюда.
    /// </summary>
    public TaskCard? Move(string taskId, TaskStatus status, string actor, string? reason = null) =>
        MoveCore(taskId, status, actor, reason, null);

    /// <summary>Перетаскивание в UI привязано к доске и ревизии на момент захвата.</summary>
    public sealed class CardDrag(KanbanService source, TaskCard card)
    {
        private readonly string _id = card.Id;
        private readonly long _revision = card.Revision;
        public string Id => _id;
        public TaskStatus From { get; } = card.Status;

        public TaskCard? Drop(KanbanService target, TaskStatus status) =>
            ReferenceEquals(source, target)
                ? source.MoveCore(_id, status, Actors.Human, null, null, _revision, boardDrop: true)
                : null;
    }

    internal bool ReturnForChanges(TaskCard card, string actor, string reason) =>
        MoveCore(card.Id, TaskStatus.InProgress, actor, reason, null, card.Revision) is not null;

    private string? ValidateMove(TaskCard card, TaskStatus target, string? reason, bool boardDrop)
    {
        if (IsTransitionAllowed(card.Status, target)) return reason;

        if (boardDrop && target == TaskStatus.Done)
        {
            if (card.Status == TaskStatus.Blocked
                && _blockedFromDone.TryGetValue(card.Id, out var revision) && revision == card.Revision)
                return "Отмена ручной блокировки готовой задачи";

            throw new InvalidOperationException(
                $"Чтобы перенести {card.Id} в «Готово», сначала проверьте задачу в «Ревью».");
        }

        throw new InvalidOperationException(
            $"Недопустимый переход задачи: {card.Status} → {target} " +
            "(Done достижим только из Review, DESIGN §15)");
    }

    private TaskCard? MoveCore(string taskId, TaskStatus status, string actor, string? reason,
        MergeReservation? owner, long? expectedRevision = null, bool boardDrop = false)
    {
        TaskCard? card;
        Exception? journalError = null;
        lock (_gate)
        {
            var found = FindForWrite(taskId, owner);
            if (found is null || (expectedRevision.HasValue && found.Revision != expectedRevision))
            {
                return null;
            }

            var from = found.Status;
            reason = ValidateMove(found, status, reason, boardDrop);
            if (from == TaskStatus.Done && status != from) EnsureNotRequiredForMerge(taskId);
            // После публикации Git осталось зафиксировать уже выполненное слияние в журнале.
            if (RequiresCompletedDependencies(status) && owner is not { KeepForRecovery: true })
                CheckDependencies(found);
            if (status == TaskStatus.Done) CheckCompletion(found, owner);

            var change = ApplyStatusChange(found, status, actor, reason);
            _board.Save(found);
            if (boardDrop && from == TaskStatus.Done && status == TaskStatus.Blocked)
                _blockedFromDone[taskId] = found.Revision;
            else
                _blockedFromDone.Remove(taskId);
            try
            {
                _events.Append(change);
            }
            catch (Exception ex) when (boardDrop)
            {
                // Перенос уже сохранён. При отказе журнала UI должен увидеть
                // новую ревизию и сохранить возможность отмены блокировки.
                journalError = ex;
            }
            card = found;
        }

        if (journalError is not null) OnEventError(journalError);
        SafeEvents.Invoke(Changed, OnEventError); // D-8: вне лока
        return card;
    }

    private static DomainEvent ApplyStatusChange(TaskCard card, TaskStatus status, string actor,
        string? reason, string? buildDigest = null)
    {
        var payload = new Dictionary<string, string?>
        {
            ["task"] = card.Id,
            ["from"] = card.Status.ToString(),
            ["to"] = status.ToString(),
            ["reason"] = NormalizeReason(reason),
        };
        if (buildDigest != null) payload["buildDigest"] = buildDigest;
        card.Status = status;
        card.Revision++;
        card.UpdatedAt = DateTimeOffset.UtcNow;
        return new DomainEvent
        {
            Type = DomainEventTypes.TaskStatusChanged,
            PayloadJson = JsonSerializer.Serialize(payload, DomainJson.Options),
            Actor = actor,
        };
    }

    /// <summary>Максимальная длина причины перемещения (журнал не должен пухнуть).</summary>
    public const int MaxReasonLength = 200;

    /// <summary>
    /// Причина: трим + кап по длине. Пустая → null (в payload «reason»: null —
    /// старые события без причины читаются так же, wire-формат совместим).
    /// </summary>
    public static string? NormalizeReason(string? reason)
    {
        if (string.IsNullOrWhiteSpace(reason))
        {
            return null;
        }

        reason = reason.Trim();
        return reason.Length <= MaxReasonLength ? reason : reason[..MaxReasonLength] + "…";
    }

    public TaskCard? Assign(string taskId, AgentId? agentId, string actor) =>
        Assign(taskId, agentId, actor, out _);

    internal sealed record WorkerAdmission(Action? Publish, AgentId? RetiredOwner)
    {
        internal void Check(TaskCard card)
        {
            if (card.Status is not (TaskStatus.Backlog or TaskStatus.InProgress))
                throw new InvalidOperationException($"Задача {card.Id} в статусе {card.Status}. Для воркера нужна карточка Backlog или InProgress с выполненными зависимостями.");
            if (Publish is not null && card.Assignee is { } owner && owner != RetiredOwner)
                throw new InvalidOperationException($"У задачи {card.Id} уже есть исполнитель. Проверьте его отчёт или выберите свободную карточку через list_tasks(ready_only=true).");
        }
    }

    // Проверку дублируем под блокировкой после подготовки рабочего каталога.
    // Publish только добавляет подготовленную сессию в реестр до рассылки Changed.
    internal TaskCard? Assign(string taskId, AgentId? agentId, string actor, out string[] decisions,
        WorkerAdmission? admission = null)
    {
        decisions = [];
        TaskCard? card;
        lock (_gate)
        {
            var found = FindForWrite(taskId);
            if (found is null)
            {
                return null;
            }

            admission?.Check(found);
            if (agentId is not null) CheckDependencies(found);
            decisions = ActiveDecisions(found).Select(d => d.Text).ToArray();
            using var handoff = CheckAssignment(found, agentId);
            found.Assignee = agentId;
            found.Revision++;
            found.UpdatedAt = DateTimeOffset.UtcNow;
            _board.Save(found);
            handoff?.Commit();
            admission?.Publish?.Invoke();
            SafeEvents.AppendAfterCommit(_events, new DomainEvent
            {
                Type = DomainEventTypes.TaskAssigned,
                PayloadJson = JsonSerializer.Serialize(
                    new { task = taskId, assignee = agentId?.Value }, DomainJson.Options),
                Actor = actor,
            }, $"задача {taskId}, исполнитель {agentId?.Value ?? "снят"}");
            card = found;
        }

        SafeEvents.Invoke(Changed, OnEventError); // D-8: вне лока
        return card;
    }

    /// <summary>
    /// Правка полей карточки (null — поле не меняется). Событие task.updated.
    /// </summary>
    public TaskCard? Update(
        string taskId,
        string? title,
        string? description,
        int? priority,
        string? acceptanceCriteria,
        string actor,
        long? expectedRevision = null,
        IReadOnlyList<string>? dependencies = null)
    {
        TaskCard? card;
        lock (_gate)
        {
            var found = FindForWrite(taskId);
            if (found is null)
            {
                return null;
            }

            if (expectedRevision.HasValue && found.Revision != expectedRevision)
                throw new InvalidOperationException("Карточка изменилась. Обновите её перед сохранением.");

            if (dependencies != null)
            {
                EnsureNotRequiredForMerge(taskId);
                found.DependsOn = TaskDependencies.Validate(taskId, dependencies, _board.Load());
                if (found.Assignee != null || RequiresCompletedDependencies(found.Status))
                    CheckDependencies(found);
            }
            if (title is not null)
            {
                found.Title = title;
            }

            if (description is not null)
            {
                found.Description = description;
            }

            if (priority is not null)
            {
                found.Priority = priority.Value;
            }

            if (acceptanceCriteria is not null)
            {
                found.AcceptanceCriteria = acceptanceCriteria;
            }

            found.Revision++;
            found.UpdatedAt = DateTimeOffset.UtcNow;
            _board.Save(found);
            _events.Append(new DomainEvent
            {
                Type = DomainEventTypes.TaskUpdated,
                PayloadJson = JsonSerializer.Serialize(found, DomainJson.Options),
                Actor = actor,
            });
            card = found;
        }

        SafeEvents.Invoke(Changed, OnEventError); // D-8: вне лока
        return card;
    }

    /// <summary>
    /// Обновить описание и текущую версию описания (BACKGROUND_JOBS.md волна 2).
    /// Событие task.updated; история версий (task.description_versioned) эмитит
    /// <c>TaskDescriptionService</c>.
    /// </summary>
    public TaskCard? SetDescription(string taskId, string description, string? versionId, string actor,
        long? expectedRevision = null)
    {
        TaskCard? card;
        lock (_gate)
        {
            if (expectedRevision.HasValue && _merging.ContainsKey(taskId)) return null;
            var found = FindForWrite(taskId);
            if (found is null || (expectedRevision.HasValue && found.Revision != expectedRevision))
            {
                return null;
            }

            found.Description = description;
            found.DescriptionVersionId = versionId;
            found.Revision++;
            found.UpdatedAt = DateTimeOffset.UtcNow;
            _board.Save(found);
            _events.Append(new DomainEvent
            {
                Type = DomainEventTypes.TaskUpdated,
                PayloadJson = JsonSerializer.Serialize(found, DomainJson.Options),
                Actor = actor,
            });
            card = found;
        }

        SafeEvents.Invoke(Changed, OnEventError); // D-8: вне лока
        return card;
    }

    /// <summary>
    /// Удалить карточку (история остаётся в event-логе — source of truth, §6.2).
    /// </summary>
    public bool Delete(string taskId, string actor)
    {
        bool deleted;
        lock (_gate)
        {
            var found = FindForWrite(taskId);
            if (found is null)
            {
                return false;
            }

            EnsureNotRequiredForMerge(taskId);
            _board.Delete(taskId);
            _blockedFromDone.Remove(taskId);
            _events.Append(new DomainEvent
            {
                Type = DomainEventTypes.TaskDeleted,
                PayloadJson = JsonSerializer.Serialize(new { task = taskId }, DomainJson.Options),
                Actor = actor,
            });
            deleted = true;
        }

        SafeEvents.Invoke(Changed, OnEventError); // D-8: вне лока
        return deleted;
    }

    public TaskCard? Find(string taskId) =>
        _board.Load().FirstOrDefault(card => card.Id == taskId)?.Snapshot();

    // Сверка привязок спецификации и короткая атомарная замена её файла.
    // Без вызовов UI, Git или ожиданий под блокировкой доски.
    internal void WithCards(Action<IReadOnlyList<TaskCard>> action)
    {
        lock (_gate) action(_board.Load());
    }

    /// <summary>
    /// Машина состояний канбана (волна 2, P3-16, DESIGN §15): Done достижим
    /// только из Review (критерий done = review approve + мердж), но не терминален —
    /// задачу можно вернуть на доработку (issue #50). Прочие переходы свободны
    /// (осознанный допуск: канбан — рабочий инструмент директора и человека).
    /// </summary>
    public static bool IsTransitionAllowed(TaskStatus from, TaskStatus to)
    {
        if (!Enum.IsDefined(from) || !Enum.IsDefined(to)) return false;
        if (from == to)
        {
            return true;
        }

        return to != TaskStatus.Done || from == TaskStatus.Review;
    }

    public IReadOnlyList<TaskCard> List(TaskStatus? status = null)
    {
        var cards = _board.Load();
        return status is null ? cards : cards.Where(card => card.Status == status).ToList();
    }

    private static bool TryParseTaskId(string id, out int number)
    {
        number = 0;
        if (!id.StartsWith("T-", StringComparison.Ordinal) || id.Length < 3)
        {
            return false;
        }

        return int.TryParse(id[2..], out number) && number > 0;
    }

    /// <summary>
    /// Достаёт id задачи из payload события журнала: полная карточка (поле Id)
    /// или дельта (поле task). Имена полей сверяются без учёта регистра —
    /// DomainJson не фиксирует policy имён.
    /// </summary>
    private static bool TryExtractTaskId(string payloadJson, out string taskId)
    {
        taskId = "";
        try
        {
            using var doc = JsonDocument.Parse(payloadJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if ((prop.Name.Equals("id", StringComparison.OrdinalIgnoreCase)
                        || prop.Name.Equals("task", StringComparison.OrdinalIgnoreCase))
                    && prop.Value.ValueKind == JsonValueKind.String)
                {
                    taskId = prop.Value.GetString() ?? "";
                    return taskId.Length > 0;
                }
            }

            return false;
        }
        catch (JsonException)
        {
            return false; // битая строка payload — журнал append-only, история цела
        }
    }
}
