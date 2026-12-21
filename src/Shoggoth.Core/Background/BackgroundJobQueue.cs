using Shoggoth.Core.Events;

namespace Shoggoth.Core.Background;

/// <summary>
/// Очередь фоновых джоб (BACKGROUND_JOBS.md волна 1): потокобезопасный снимок в
/// памяти + write-through в <see cref="IBackgroundJobStore"/> (паттерн
/// <c>JsonTaskBoard</c>). Единственный писатель — рантайм (§8.1).
///
/// После рестарта можно продолжать только до первой генерации. Ответы модели в очередь не пишем.
/// </summary>
public sealed class BackgroundJobQueue
{
    private readonly IBackgroundJobStore _store;
    private readonly object _gate = new();
    private List<BackgroundJob>? _snapshot;
    private int _counter;

    /// <summary>Очередь изменилась (enqueue/complete/requeue) — для live-UI.</summary>
    public event Action? Changed;

    public BackgroundJobQueue(IBackgroundJobStore store) => _store = store;

    /// <summary>Поставить джобу в очередь (queued). Возвращает созданную карточку.</summary>
    public BackgroundJob Enqueue(string type, string payloadJson, IReadOnlyList<BackgroundJobStep>? steps = null)
    {
        BackgroundJob job;
        lock (_gate)
        {
            // Снимок читаем ДО присвоения id: ленивая загрузка восстанавливает
            // счётчик из уже занятых id (иначе после рестарта коллизия bg-0001).
            var snapshot = Snapshot;
            job = new BackgroundJob
            {
                Id = $"bg-{++_counter:D4}",
                Type = type,
                PayloadJson = payloadJson,
                CompletedSteps = 0,
                Steps = steps is null ? [] : [.. steps],
            };
            snapshot.Add(job);
            _store.Save(job);
        }

        SafeEvents.Invoke(Changed);
        return job;
    }

    /// <summary>
    /// Взять первую готовую джобу (queued, кулдаун истёк, filter допускает) и
    /// пометить running. Null — брать нечего.
    /// </summary>
    public BackgroundJob? TryDequeue(Func<BackgroundJob, bool>? filter = null)
    {
        lock (_gate)
        {
            var now = DateTimeOffset.UtcNow;
            var job = Snapshot.FirstOrDefault(candidate =>
                candidate.Status == BackgroundJobStatus.Queued
                && (candidate.CooldownUntil is null || candidate.CooldownUntil <= now)
                && (filter is null || filter(candidate)));
            if (job is null)
            {
                return null;
            }

            job.CompletedSteps ??= 0;
            job.Status = BackgroundJobStatus.Running;
            job.UpdatedAt = now;
            _store.Save(job);
            return job;
        }
    }

    /// <summary>Сброс без результата допустим при подтверждённом отказе до отправки.</summary>
    public void MarkDispatch(string jobId, int step, bool started) => Mutate(jobId, job =>
    {
        job.DispatchingStep = started ? step : null;
        job.UpdatedAt = DateTimeOffset.UtcNow;
    });

    /// <summary>Одна запись закрывает отправку и запрещает повтор всей цепочки, даже после рестарта.</summary>
    internal void CompleteStep(string jobId, int step) => Mutate(jobId, job =>
    {
        if (job.Status != BackgroundJobStatus.Running || job.CompletedSteps != step || job.DispatchingStep != step)
            throw new InvalidOperationException("Нарушен порядок завершения фоновой генерации.");
        job.CompletedSteps = step + 1;
        job.DispatchingStep = null;
        job.UpdatedAt = DateTimeOffset.UtcNow;
    });

    internal void RecordApplyFailure(string jobId) => Mutate(jobId, job =>
    {
        job.Attempts++;
        job.UpdatedAt = DateTimeOffset.UtcNow;
    });

    public void MarkUnknown(string jobId) => Mutate(jobId, Unknown);

    private static void Unknown(BackgroundJob job)
    {
        job.Status = BackgroundJobStatus.Unknown;
        job.LastError = job.DispatchingStep is { } started
            ? $"Исход отправки шага {started + 1} неизвестен. Проверьте результат вручную."
            : job.CompletedSteps switch
            {
                null => "У старой задачи нет данных о выполненных шагах. Проверьте результат вручную.",
                > 0 when job.CompletedSteps == job.Steps.Count =>
                    "Генерация завершена. Проверьте применение результата вручную. Ответ в очереди не сохранён.",
                > 0 => $"Выполнено шагов {job.CompletedSteps} из {job.Steps.Count}. Ответ не сохранён. Проверьте задачу вручную.",
                _ => "Исход отправки неизвестен. Проверьте результат вручную.",
            };
        job.CooldownUntil = null;
        job.UpdatedAt = DateTimeOffset.UtcNow;
    }

    public void Complete(string jobId) => Mutate(jobId, job =>
    {
        job.Status = BackgroundJobStatus.Done;
        job.LastError = null;
        job.CooldownUntil = null;
        job.UpdatedAt = DateTimeOffset.UtcNow;
    });

    /// <summary>Джоба провалена окончательно (кап попыток) → failed.</summary>
    public void Fail(string jobId, string error, int attempts) => Mutate(jobId, job =>
    {
        job.Status = BackgroundJobStatus.Failed;
        job.Attempts = attempts;
        job.LastError = error;
        job.CooldownUntil = null;
        job.UpdatedAt = DateTimeOffset.UtcNow;
    });

    /// <summary>
    /// Вернуть джобу в очередь (queued). <paramref name="countAttempt"/> — учесть
    /// попытку (кулдаун после отказа); false — отмена/нет ёмкости (попытка не тратится).
    /// </summary>
    public void Requeue(string jobId, bool countAttempt, TimeSpan? cooldown, string? error) =>
        Mutate(jobId, job =>
        {
            if (job.DispatchingStep is not null || job.CompletedSteps > 0)
            {
                Unknown(job);
                return;
            }
            job.Status = BackgroundJobStatus.Queued;
            if (countAttempt)
            {
                job.Attempts++;
            }

            job.CooldownUntil = cooldown is null ? null : DateTimeOffset.UtcNow + cooldown.Value;
            job.LastError = error;
            job.UpdatedAt = DateTimeOffset.UtcNow;
        });

    /// <summary>Снимок всех джоб (для UI/дашборда).</summary>
    public IReadOnlyList<BackgroundJob> List()
    {
        lock (_gate)
        {
            return Snapshot.ToList();
        }
    }

    public BackgroundJob? Get(string jobId)
    {
        lock (_gate)
        {
            return Snapshot.Find(job => job.Id == jobId);
        }
    }

    private void Mutate(string jobId, Action<BackgroundJob> mutate)
    {
        lock (_gate)
        {
            var job = Snapshot.Find(candidate => candidate.Id == jobId);
            if (job is null)
            {
                return;
            }

            mutate(job);
            _store.Save(job);
        }

        SafeEvents.Invoke(Changed);
    }

    /// <summary>Снимок (под _gate): ленивое чтение файла + восстановление счётчика и running→queued.</summary>
    private List<BackgroundJob> Snapshot
    {
        get
        {
            if (_snapshot is not null)
            {
                return _snapshot;
            }

            _snapshot = [.. _store.Load()];
            foreach (var job in _snapshot)
            {
                // Счётчик id — из уже занятых (иначе после рестарта коллизия bg-0001).
                if (job.Id.StartsWith("bg-", StringComparison.Ordinal)
                    && int.TryParse(job.Id[3..], out var number)
                    && number > _counter)
                {
                    _counter = number;
                }

                if (job.Status is not (BackgroundJobStatus.Running or BackgroundJobStatus.Queued)) continue;

                // Старый Running мог уже применить результат. У свежей Queued ещё нет следов запуска.
                var legacyAttempt = job.CompletedSteps is null &&
                    (job.Status == BackgroundJobStatus.Running || job.Attempts > 0 || job.UpdatedAt is not null
                     || job.LastError is not null || job.CooldownUntil is not null);
                if (job.DispatchingStep is not null || job.CompletedSteps > 0 || legacyAttempt)
                    Unknown(job);
                else if (job.Status == BackgroundJobStatus.Running)
                {
                    job.Status = BackgroundJobStatus.Queued;
                    job.UpdatedAt = DateTimeOffset.UtcNow;
                }
                else continue;
                _store.Save(job);
            }

            return _snapshot;
        }
    }
}
