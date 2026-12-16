using Shoggoth.Core.Events;

namespace Shoggoth.Core.Background;

/// <summary>
/// Очередь фоновых джоб (BACKGROUND_JOBS.md волна 1): потокобезопасный снимок в
/// памяти + write-through в <see cref="IBackgroundJobStore"/> (паттерн
/// <c>JsonTaskBoard</c>). Единственный писатель — рантайм (§8.1).
///
/// Восстановление после рестарта: джобы в статусе Running (процесс упал, не успел
/// завершить) возвращаются в Queued — их никто не исполняет.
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

            job.Status = BackgroundJobStatus.Running;
            job.UpdatedAt = now;
            _store.Save(job);
            return job;
        }
    }

    /// <summary>Джоба успешно завершена → done.</summary>
    public void MarkDispatch(string jobId, int step, bool started) => Mutate(jobId, job =>
    {
        job.DispatchingStep = started ? step : null;
        job.UpdatedAt = DateTimeOffset.UtcNow;
    });

    public void MarkUnknown(string jobId) => Mutate(jobId, Unknown);

    private static void Unknown(BackgroundJob job)
    {
        job.Status = BackgroundJobStatus.Unknown;
        job.LastError = $"Исход отправки шага {job.DispatchingStep + 1} неизвестен. Проверьте результат вручную.";
        job.CooldownUntil = null;
        job.UpdatedAt = DateTimeOffset.UtcNow;
    }

    public void Complete(string jobId) => Mutate(jobId, job =>
    {
        job.Status = BackgroundJobStatus.Done;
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

                if (job.Status == BackgroundJobStatus.Running)
                {
                    if (job.DispatchingStep is not null) Unknown(job);
                    else job.Status = BackgroundJobStatus.Queued;
                    job.UpdatedAt = DateTimeOffset.UtcNow;
                    _store.Save(job);
                }
            }

            return _snapshot;
        }
    }
}
