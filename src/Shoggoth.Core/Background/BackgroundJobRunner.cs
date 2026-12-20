using System.Text;
using System.Text.Json;
using Shoggoth.Core.Chat;
using Shoggoth.Core.Events;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Notifications;
using Shoggoth.Core.Serialization;
using Shoggoth.Core.Slots;
using Shoggoth.Core.Storage;

namespace Shoggoth.Core.Background;

/// <summary>
/// Исполнитель фоновых джоб (BACKGROUND_JOBS.md волна 1): тянет джобы из очереди,
/// резолвит endpoint из разрешённого списка типа, выполняет цепочку шагов (LLM-вызовы
/// через <see cref="SlotManager"/> с наименьшим приоритетом слотов), применяет результат.
///
/// Приоритет внутри слота: <see cref="BackgroundSlotPriority"/> (ниже дефолта агентов — 0),
/// поэтому джобы уступают агентам и подбирают только свободную ёмкость. Механика
/// агентов не меняется (§5.2): «передача слота в бэклог» — через очередь приоритетов.
///
/// Отказ: ре-энqueue с кулдауном (<see cref="BackgroundJobOptions.RetryCooldownSeconds"/>),
/// кап попыток (<see cref="BackgroundJobOptions.MaxAttempts"/>) → Failed. «Нет доступного
/// endpoint'а» — НЕ попытка (джоба ждёт). Отмена (shutdown) — ре-энqueue без учёта попытки.
/// </summary>
public sealed class BackgroundJobRunner
{
    /// <summary>
    /// Приоритет внутри слота фоновых джоб. Дефолт агентов — 0 (директор/persistent/one-shot
    /// выше), поэтому −10 гарантирует: джоба берёт слот только когда агентам не нужно.
    /// </summary>
    public const int BackgroundSlotPriority = -10;

    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);

    private readonly BackgroundJobQueue _queue;
    private readonly BackgroundJobTypeRegistry _registry;
    private readonly BackgroundJobOptions _options;
    private readonly SlotManager _slots;
    private readonly IEventLog _events;
    public ServerPreferenceOptions ServerPreference { get; init; } = new();

    public BackgroundJobRunner(
        BackgroundJobQueue queue,
        BackgroundJobTypeRegistry registry,
        BackgroundJobOptions options,
        SlotManager slots,
        IEventLog events)
    {
        _queue = queue;
        _registry = registry;
        _options = options;
        _slots = slots;
        _events = events;
    }

    /// <summary>Очередь (для UI/API: список джоб, статусы).</summary>
    public BackgroundJobQueue Queue => _queue;

    /// <summary>Глобальный сервис нотификаций (NOTIFICATIONS.md): job.done /
    /// job.failed постятся в панель уведомлений. Опционально — ставится
    /// композиционным корнем (фабрика контейнеров).</summary>
    public NotificationService? Notifications { get; set; }

    /// <summary>Поставить джобу в очередь (событие job.queued).</summary>
    public BackgroundJob Enqueue(
        string type,
        string payloadJson,
        IReadOnlyList<BackgroundJobStep>? steps = null)
    {
        var job = _queue.Enqueue(type, payloadJson, steps);
        Emit(DomainEventTypes.JobQueued, job, null);
        return job;
    }

    /// <summary>
    /// Цикл исполнения (вызывается из Host BackgroundService). Параллельность —
    /// <see cref="BackgroundJobOptions.Concurrency"/>; очередь пустая → опрос с
    /// интервалом (кулдаун-истечение тоже обнаруживается опросом).
    /// </summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        // Аудит: семафор НЕ диспозим (без using). Задачи-исполнители — fire-and-
        // forget (Task.Run с CancellationToken.None): при shutdown цикл выходит,
        // а идущие джобы всё ещё вызывают semaphore.Release() в finally. Диспоз
        // здесь дал бы ObjectDisposedException в этих finally (unobserved).
        // AvailableWaitHandle не трогаем — у SemaphoreSlim нет ресурса, диспоз
        // и так no-op, так что просто оставляем его жить до GC.
        var semaphore = new SemaphoreSlim(Math.Max(1, _options.Concurrency));
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await semaphore.WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                break; // shutdown
            }

            var job = _queue.TryDequeue(IsRunnable);
            if (job is null)
            {
                semaphore.Release();
                try
                {
                    await Task.Delay(PollInterval, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                continue;
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    await ProcessJobAsync(job, cancellationToken);
                }
                catch (Exception)
                {
                    // ProcessJobAsync обрабатывает отказы сам; страховка — чтобы
                    // упавшая джоба не оставила семафор занятым навсегда.
                }
                finally
                {
                    semaphore.Release();
                }
            }, CancellationToken.None);
        }
    }

    /// <summary>Джобу можно брать: тип зарегистрирован и включён в настройках.</summary>
    private bool IsRunnable(BackgroundJob job)
    {
        if (_registry.Find(job.Type) is null)
        {
            return true; // неизвестный тип — взять, ProcessJob пометит Failed
        }

        var options = _options.GetOrAddType(job.Type);
        return options.Enabled && !ServerPreference.ResolveBackground(options.AllowedEndpoints).Blocked;
    }

    private async Task ProcessJobAsync(BackgroundJob job, CancellationToken cancellationToken)
    {
        var type = _registry.Find(job.Type);
        if (type is null)
        {
            _queue.Fail(job.Id, $"Неизвестный тип джобы: {job.Type}", job.Attempts);
            Emit(DomainEventTypes.JobFailed, job, $"Неизвестный тип: {job.Type}");
            return;
        }

        var options = _options.GetOrAddType(job.Type);
        var completedSteps = 0;
        try
        {
            var resolved = _slots.TryResolveBackground(
                () => ServerPreference.ResolveBackground(options.AllowedEndpoints),
                BackgroundSlotPriority, "bg:" + job.Type);
            if (resolved is null)
            {
                // Нет доступного endpoint'а в разрешённом списке — ждём, попытку не тратим.
                _queue.Requeue(
                    job.Id,
                    countAttempt: false,
                    TimeSpan.FromSeconds(_options.RetryCooldownSeconds),
                    job.LastError);
                return;
            }

            var (endpoint, client) = resolved.Value;
            Emit(DomainEventTypes.JobStarted, job, endpoint.Id);

            var previous = "";
            for (var i = 0; i < job.Steps.Count; i++)
            {
                var prompt = type.BuildPrompt(job, i, job.Steps[i], previous, options);
                var step = i;
                previous = await CompleteAsync(client, endpoint.Model, options.SystemPrompt, prompt,
                    started => _queue.MarkDispatch(job.Id, step, started), cancellationToken);
                completedSteps++;
                Emit(DomainEventTypes.JobStepDone, job, $"шаг {i + 1}/{job.Steps.Count} на {endpoint.Id}");
            }

            await type.ApplyAsync(job, previous, endpoint.Id, cancellationToken);
            _queue.Complete(job.Id);
            Emit(DomainEventTypes.JobDone, job, null);
        }
        catch (Exception ex) when (ex is UnknownGenerationException || job.DispatchingStep is not null)
        {
            _queue.MarkUnknown(job.Id);
            Emit(DomainEventTypes.JobFailed, job, job.LastError);
        }
        catch (ServerListUnavailableException ex)
        {
            // Очередь возобновляет задание с нуля. Не повторяем уже выполненные шаги на другом сервере.
            if (completedSteps > 0)
            {
                _queue.Fail(job.Id, ex.Message, job.Attempts + 1);
                Emit(DomainEventTypes.JobFailed, job, ex.Message);
                return;
            }
            _queue.Requeue(job.Id, countAttempt: false, TimeSpan.FromSeconds(_options.RetryCooldownSeconds), job.LastError);
        }
        catch (SlotRejectedException ex)
        {
            _queue.Fail(job.Id, ex.Message, job.Attempts + 1);
            Emit(DomainEventTypes.JobFailed, job, ex.Message);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Shutdown — вернуть в очередь, попытку не тратить.
            _queue.Requeue(job.Id, countAttempt: false, cooldown: null, error: job.LastError);
        }
        catch (Exception ex)
        {
            var attempts = job.Attempts + 1;
            if (attempts >= _options.MaxAttempts)
            {
                _queue.Fail(job.Id, ex.Message, attempts);
                Emit(DomainEventTypes.JobFailed, job, ex.Message);
            }
            else
            {
                _queue.Requeue(
                    job.Id,
                    countAttempt: true,
                    TimeSpan.FromSeconds(_options.RetryCooldownSeconds),
                    ex.Message);
            }
        }
    }

    private static async Task<string> CompleteAsync(
        ILlmClient client,
        string? model,
        string systemPrompt,
        string prompt,
        Action<bool> markDispatch,
        CancellationToken cancellationToken)
    {
        var messages = new List<ChatMessage>();
        if (!string.IsNullOrWhiteSpace(systemPrompt))
        {
            messages.Add(new ChatMessage { Role = ChatRole.System, Content = systemPrompt });
        }

        messages.Add(new ChatMessage { Role = ChatRole.User, Content = prompt });

        var request = new LlmRequest
        {
            Messages = messages,
            MarkDispatch = markDispatch,
            Model = string.IsNullOrWhiteSpace(model) ? null : model,
            Temperature = 0.4,
            MaxTokens = 4096,
        };

        var text = new StringBuilder();
        await foreach (var chunk in client.StreamAsync(request, cancellationToken))
        {
            if (chunk.Kind == LlmChunkKind.ContentDelta)
            {
                text.Append(chunk.Text);
            }
        }

        return text.ToString();
    }

    private void Emit(string type, BackgroundJob job, string? detail)
    {
        _events.Append(new DomainEvent
        {
            Type = type,
            PayloadJson = JsonSerializer.Serialize(
                new { job = job.Id, jobType = job.Type, detail },
                DomainJson.Options),
            Actor = Actors.Background,
        });
        NotifyJob(type, job, detail);
    }

    /// <summary>NOTIFICATIONS.md: терминальные статусы джобы — в панель
    /// уведомлений (успех/провал). Промежуточные (queued/started/step) не
    /// шумим. Нотификация не роняет раннер (Post безопасен, но страхуемся).</summary>
    private void NotifyJob(string type, BackgroundJob job, string? detail)
    {
        if (Notifications is null)
        {
            return;
        }

        try
        {
            if (type == DomainEventTypes.JobDone)
            {
                Notifications.Post($"Job:{job.Type}", NotificationSeverity.Success,
                    $"Джоба «{job.Type}» завершена");
            }
            else if (type == DomainEventTypes.JobFailed)
            {
                Notifications.Post($"Job:{job.Type}", NotificationSeverity.Error,
                    $"Джоба «{job.Type}» провалилась{(string.IsNullOrEmpty(detail) ? "" : $": {detail}")}");
            }
        }
        catch
        {
            // Нотификации не должны ронять исполнение джобы.
        }
    }
}
