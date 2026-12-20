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
/// До первой успешной генерации возможен возврат в очередь. После неё ответ живёт только в
/// памяти, поэтому повторить можно лишь безопасное применение в пределах текущей попытки.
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
        // При смене проекта не отдаём очередь новому раннеру до записи статусов старым.
        var concurrency = Math.Max(1, _options.Concurrency);
        var workers = new List<Task>();
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                workers.RemoveAll(task => task.IsCompleted);
                if (workers.Count >= concurrency)
                {
                    await Task.WhenAny(workers);
                    continue;
                }

                var job = _queue.TryDequeue(IsRunnable);
                if (job is null)
                {
                    await Task.Delay(PollInterval, cancellationToken);
                    continue;
                }

                // После TryDequeue даже отменённая задача должна записать свой конечный статус.
                workers.Add(Task.Run(async () =>
                {
                    try
                    {
                        await ProcessJobAsync(job, cancellationToken);
                    }
                    catch (Exception ex)
                    {
                        // Отказ самого хранилища или журнала не должен останавливать остальные задачи.
                        Console.Error.WriteLine($"Фоновая задача {job.Id}, сбой записи состояния: {ex.GetType().Name}");
                    }
                }, CancellationToken.None));
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Отмена во время опроса пустой очереди.
        }
        finally
        {
            await Task.WhenAll(workers);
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
                cancellationToken.ThrowIfCancellationRequested();
                var prompt = type.BuildPrompt(job, i, job.Steps[i], previous, options);
                var step = i;
                previous = await GenerateStepAsync(client, endpoint, options.SystemPrompt, prompt,
                    started => _queue.MarkDispatch(job.Id, step, started), cancellationToken);
                _queue.CompleteStep(job.Id, step);
                Emit(DomainEventTypes.JobStepDone, job, $"шаг {i + 1}/{job.Steps.Count} на {endpoint.Id}");
            }

            await ApplyResultAsync(type, job, previous, endpoint.Id, cancellationToken);
            _queue.Complete(job.Id);
        }
        catch (Exception ex) when (ex is UnknownGenerationException || job.DispatchingStep is not null
                                   || job.CompletedSteps > 0)
        {
            // Ошибка может содержать ответ модели. Не пишем его в очередь, события или уведомления.
            _queue.MarkUnknown(job.Id);
            Emit(DomainEventTypes.JobFailed, job, job.LastError);
            return;
        }
        catch (ServerListUnavailableException)
        {
            _queue.Requeue(job.Id, countAttempt: false, TimeSpan.FromSeconds(_options.RetryCooldownSeconds), job.LastError);
            return;
        }
        catch (SlotRejectedException ex)
        {
            _queue.Fail(job.Id, ex.Message, job.Attempts + 1);
            Emit(DomainEventTypes.JobFailed, job, ex.Message);
            return;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Shutdown — вернуть в очередь, попытку не тратить.
            _queue.Requeue(job.Id, countAttempt: false, cooldown: null, error: job.LastError);
            return;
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
            return;
        }

        // Сбой уведомления после сохранённого Done не должен менять статус задачи.
        Emit(DomainEventTypes.JobDone, job, null);
    }

    /// <summary>Повторяем только применение того же ответа, без аренды слота и без новой генерации.</summary>
    internal async Task ApplyResultAsync(IBackgroundJobType type, BackgroundJob job, string output,
        string endpointId, CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await type.ApplyAsync(job, output, endpointId, cancellationToken);
                return;
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                _queue.RecordApplyFailure(job.Id);
                if (!type.CanReplayApply || job.Attempts >= _options.MaxAttempts) throw;
            }
            await Task.Delay(TimeSpan.FromSeconds(_options.RetryCooldownSeconds), cancellationToken);
        }
    }

    private static async Task<string> GenerateStepAsync(
        ILlmClient client,
        ServerEndpoint endpoint,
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
            KeepDispatchUntilStepSaved = true,
            Model = string.IsNullOrWhiteSpace(endpoint.Model) ? null : endpoint.Model,
            Temperature = 0.4,
            MaxTokens = 4096,
        };

        var text = new StringBuilder();
        var received = false;
        try
        {
            await foreach (var chunk in client.StreamAsync(request, cancellationToken))
            {
                received = true;
                if (chunk.Kind == LlmChunkKind.ContentDelta) text.Append(chunk.Text);
            }
        }
        catch (Exception ex) when (!endpoint.ExactRouting && !received
                                   && ex is not (UnknownGenerationException or OperationCanceledException))
        {
            // Для адресных запросов маркер снимает только подтверждённый отказ до назначения.
            // Прямые вызовы без ответа сохраняют прежнюю политику повторов.
            markDispatch(false);
            throw;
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
