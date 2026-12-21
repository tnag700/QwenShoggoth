using System.Runtime.CompilerServices;
using Shoggoth.Core.Background;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Slots;
using Shoggoth.Core.Testing;
using Shoggoth.Infrastructure.Storage;
using Shoggoth.Infrastructure.Llm;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// Фоновые джобы (BACKGROUND_JOBS.md волна 1): очередь + восстановление, раннер
/// (цепочка шагов, ретраи с кулдауном, кап попыток, «нет endpoint'а» ≠ попытка),
/// резолв endpoint'а из разрешённого списка.
/// </summary>
public class BackgroundJobTests : IDisposable
{
    [Theory]
    [InlineData("kanban-beautify", """{"taskId":"T-001","instruction":"example"}""", "T-001")]
    [InlineData("kanban-beautify", """{"TaskId":"T-002"}""", "T-002")]
    [InlineData("project-name", """{"taskId":"T-001"}""", null)]
    [InlineData("kanban-beautify", "{}", null)]
    [InlineData("kanban-beautify", "{", null)]
    public void TaskIdForDashboardAndKanban(string type, string payload, string? expected)
    {
        var job = new BackgroundJob { Id = "bg-0001", Type = type, PayloadJson = payload };
        Assert.Equal(expected, KanbanBeautifyJobType.TaskIdFor(job));
    }

    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "shoggoth_bg_" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch (IOException)
        {
            // best-effort уборка
        }
    }

    private JsonFileStore Store() => new(_root);

    // ── Очередь ────────────────────────────────────────────────────────────

    [Fact]
    public void Queue_EnqueueDequeue_Completes()
    {
        var queue = new BackgroundJobQueue(new JsonBackgroundJobStore(Store()));

        var job = queue.Enqueue("test", "{}");
        Assert.Equal(BackgroundJobStatus.Queued, job.Status);

        var dequeued = queue.TryDequeue();
        Assert.NotNull(dequeued);
        Assert.Equal(job.Id, dequeued!.Id);
        Assert.Equal(BackgroundJobStatus.Running, dequeued.Status);

        queue.Complete(job.Id);
        Assert.Equal(BackgroundJobStatus.Done, queue.Get(job.Id)!.Status);
    }

    [Fact]
    public void Queue_Persistence_ReloadsJobs()
    {
        var store = new JsonBackgroundJobStore(Store());
        var queue1 = new BackgroundJobQueue(store);
        queue1.Enqueue("test", "{\"a\":1}");

        var queue2 = new BackgroundJobQueue(store);
        var job = Assert.Single(queue2.List());
        Assert.Equal("test", job.Type);
        Assert.Equal("{\"a\":1}", job.PayloadJson);
    }

    [Fact]
    public void Queue_RunningJob_RecoveredToQueuedOnReload()
    {
        // Упавший процесс оставил running — исполнять некому, при перечитании
        // джоба возвращается в queued (иначе зависла бы навсегда).
        var store = new JsonBackgroundJobStore(Store());
        var queue1 = new BackgroundJobQueue(store);
        var job = queue1.Enqueue("test", "{}");
        queue1.TryDequeue(); // → Running
        Assert.Equal(BackgroundJobStatus.Running, queue1.Get(job.Id)!.Status);

        var queue2 = new BackgroundJobQueue(store);
        Assert.Equal(BackgroundJobStatus.Queued, queue2.Get(job.Id)!.Status);
    }

    [Fact]
    public void InFlightExactStepRequiresManualDecisionOnReload()
    {
        var store = new JsonBackgroundJobStore(Store());
        var queue = new BackgroundJobQueue(store);
        var job = queue.Enqueue("test", "{}");
        queue.TryDequeue();
        queue.MarkDispatch(job.Id, 0, true);
        var recovered = new BackgroundJobQueue(store);
        Assert.Null(recovered.TryDequeue());
        Assert.Equal(BackgroundJobStatus.Unknown, recovered.Get(job.Id)!.Status);
        Assert.Contains("вручную", recovered.Get(job.Id)!.LastError);
        Assert.Null(new BackgroundJobQueue(store).TryDequeue());
    }

    [Fact]
    public void ConfirmedRejectionClearsMarkerBeforeReload()
    {
        var store = new JsonBackgroundJobStore(Store());
        var queue = new BackgroundJobQueue(store);
        var job = queue.Enqueue("test", "{}");
        queue.TryDequeue();
        queue.MarkDispatch(job.Id, 0, true);
        queue.MarkDispatch(job.Id, 0, false);
        Assert.Equal(job.Id, new BackgroundJobQueue(store).TryDequeue()!.Id);
    }

    [Fact]
    public void Queue_CounterRestored_NoIdCollisionAfterReload()
    {
        var store = new JsonBackgroundJobStore(Store());
        var queue1 = new BackgroundJobQueue(store);
        queue1.Enqueue("test", "{}"); // bg-0001

        var queue2 = new BackgroundJobQueue(store);
        var second = queue2.Enqueue("test", "{}");
        Assert.Equal("bg-0002", second.Id); // счётчик восстановлен, коллизии нет
    }

    [Fact]
    public void Queue_Cooldown_JobNotDequeuedUntilExpired()
    {
        var queue = new BackgroundJobQueue(new JsonBackgroundJobStore(Store()));
        var job = queue.Enqueue("test", "{}");

        // Кулдаун в будущем — джобу не берут.
        queue.Requeue(job.Id, countAttempt: false, TimeSpan.FromMinutes(5), null);
        Assert.Null(queue.TryDequeue());

        // Кулдаун в прошлом — берут.
        queue.Requeue(job.Id, countAttempt: false, TimeSpan.FromMinutes(-5), null);
        Assert.NotNull(queue.TryDequeue());
    }

    // ── Раннер ─────────────────────────────────────────────────────────────

    private sealed class InterruptAfterPost(Action onPost, bool rejected = false, bool success = false,
        string? rateLimitBody = null) : HttpMessageHandler
    {
        public int Posts { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Posts++;
            onPost();
            if (rateLimitBody is not null)
                return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.TooManyRequests)
                {
                    Content = new StringContent(rateLimitBody)
                });
            if (success)
                return Task.FromResult(new HttpResponseMessage { Content = new StringContent("data: [DONE]\n\n") });
            if (rejected)
            {
                var response = new HttpResponseMessage(System.Net.HttpStatusCode.Conflict)
                {
                    Content = new StringContent("""{"accepted":false,"error":{"message":"slot_busy"}}""")
                };
                response.Headers.RetryAfter = new(TimeSpan.FromSeconds(60));
                return Task.FromResult(response);
            }
            throw new HttpRequestException("lost");
        }
    }

    [Theory]
    [InlineData(false, false, BackgroundJobStatus.Unknown)]
    [InlineData(true, false, BackgroundJobStatus.Failed)]
    [InlineData(false, true, BackgroundJobStatus.Done)]
    public async Task AddressedBackgroundStepPersistsBeforePostAndDoesNotRunTwice(
        bool rejected, bool success, BackgroundJobStatus expected)
    {
        var store = new JsonBackgroundJobStore(Store());
        var queue = new BackgroundJobQueue(store);
        var type = new RecordingJobType();
        var job = queue.Enqueue("test", "{}", [new BackgroundJobStep()]);
        int? persisted = null;
        var snapshots = new List<(int? Dispatching, int? Completed)>();
        queue.Changed += () =>
        {
            var saved = store.Load().Single();
            if (saved.Status == BackgroundJobStatus.Running)
                snapshots.Add((saved.DispatchingStep, saved.CompletedSteps));
        };
        var handler = new InterruptAfterPost(() => persisted = store.Load().Single().DispatchingStep, rejected, success);
        var slots = new SlotManager([], e => new RetryingLlmClient(
            new OpenAiLlmClient(e.BaseUrl, handler, gateway: true)));
        var endpoint = new ServerEndpoint { Id = "x", BaseUrl = "https://gateway.invalid/p/eA/v1",
            Model = "x", GatewayManaged = true, ExactRouting = true, MaxParallel = 1 };
        var device = new GatewayDevice("abcd12345678", new string('e', 32), true, false,
            new Dictionary<string, DeviceModel> { ["x"] = new(16384) });
        if (rejected)
        {
            slots.SlotWaitTimeout = TimeSpan.FromMilliseconds(200);
            slots.RefreshRequested += () => slots.SyncGateway([(endpoint, 1)],
                new GatewayCapacity("https://gateway.invalid/v1", DateTimeOffset.UtcNow.AddMilliseconds(1),
                    DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1), [device]));
        }
        slots.SyncGateway([(endpoint, 1)], new GatewayCapacity("https://gateway.invalid/v1", DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1), [device]));
        var types = new BackgroundJobTypeRegistry();
        types.Register(type);
        var runner = new BackgroundJobRunner(queue, types,
            new BackgroundJobOptions { Concurrency = 1, RetryCooldownSeconds = 0, MaxAttempts = 3 },
            slots, new FileEventLog(Store())) { ServerPreference = { AllowAutoSelection = true } };
        await RunUntilTerminalAsync(runner, job.Id, CancellationToken.None);
        Assert.Equal(0, persisted);
        Assert.Equal(1, handler.Posts);
        Assert.Equal(expected, job.Status);
        if (success)
        {
            // Между отправкой и готовым шагом нет состояния, которое разрешит генерацию с нуля.
            Assert.Equal([(0, 0), (null, 1)], snapshots);
            Assert.Single(type.ApplyCalls);
        }
        else
        {
            if (rejected) Assert.Null(job.DispatchingStep);
            Assert.Null(type.AppliedOutput);
        }
        Assert.Null(new BackgroundJobQueue(store).TryDequeue());
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, null)]
    [InlineData(true, "{\"error\":{\"message\":\"engine_busy\"}}")]
    [InlineData(true, "{\"accepted\":true,\"error\":{\"message\":\"all_slots_busy\"}}")]
    public async Task UnconfirmedOutcomeBeforeFirstChunkCannotReplayBackgroundPost(bool gateway, string? rateLimitBody)
    {
        var store = new JsonBackgroundJobStore(Store());
        var queue = new BackgroundJobQueue(store);
        var job = queue.Enqueue("test", "{}", [new BackgroundJobStep()]);
        using var handler = new InterruptAfterPost(() => { }, rateLimitBody: rateLimitBody);
        var endpoint = new ServerEndpoint { Id = "a", Model = "m", GatewayManaged = gateway,
            BaseUrl = "https://server.invalid/v1" };
        using var client = new OpenAiLlmClient(endpoint.BaseUrl, handler, gateway: gateway);
        var slots = new SlotManager(gateway ? [] : [endpoint],
            _ => new RetryingLlmClient(client, baseDelay: TimeSpan.Zero), failureThreshold: 100);
        if (gateway) slots.SyncGateway([(endpoint, 1)]);
        var types = new BackgroundJobTypeRegistry();
        var type = new RecordingJobType();
        types.Register(type);
        var options = new BackgroundJobOptions { Concurrency = 1, RetryCooldownSeconds = 0, MaxAttempts = 2 };
        options.GetOrAddType("test").AllowedEndpoints = [endpoint.Id];
        var runner = new BackgroundJobRunner(queue, types, options, slots, new FileEventLog(Store()));

        await RunUntilTerminalAsync(runner, job.Id, CancellationToken.None);

        Assert.Equal(1, handler.Posts);
        Assert.Equal(BackgroundJobStatus.Unknown, job.Status);
        Assert.Equal(0, job.DispatchingStep);
        Assert.Empty(type.ApplyCalls);
        Assert.Null(new BackgroundJobQueue(store).TryDequeue());
        Assert.Equal(0, slots.GetGate(endpoint.Id)!.Active);
    }

    [Fact]
    public async Task Runner_EmptyListWaitsWithoutAttemptThenInheritsGlobal()
    {
        var llm = new ScriptedLlmClient().EnqueueText("ok");
        var options = new BackgroundJobOptions();
        var slots = new SlotManager([new ServerEndpoint { Id = "test", BaseUrl = "http://test/v1" }], _ => llm);
        var registry = new BackgroundJobTypeRegistry();
        registry.Register(new RecordingJobType());
        var queue = new BackgroundJobQueue(new JsonBackgroundJobStore(Store()));
        var runner = new BackgroundJobRunner(queue, registry, options, slots, new FileEventLog(Store()));
        var job = runner.Enqueue("test", "{}", [new BackgroundJobStep { Instruction = "i" }]);
        using var cts = new CancellationTokenSource();
        var blocked = runner.RunAsync(cts.Token);
        cts.Cancel();
        await blocked;
        Assert.Equal(BackgroundJobStatus.Queued, job.Status);
        Assert.Equal(0, job.Attempts);
        Assert.Empty(llm.Requests);
        runner.ServerPreference.AllowedEndpoints = ["test"];
        await RunUntilTerminalAsync(runner, job.Id, CancellationToken.None);
        Assert.Equal(BackgroundJobStatus.Done, job.Status);
        Assert.Single(llm.Requests);
        Assert.False(runner.ServerPreference.ResolveBackground(["other"]).Permits("test"));
    }

    [Fact]
    public async Task Runner_RevokedAfterFirstStep_DoesNotReplayPreviousWork()
    {
        var llm = new ScriptedLlmClient().EnqueueText("first").EnqueueText("unexpected");
        var type = new RecordingJobType();
        var (runner, cts) = CreateRunner(llm, type, options => options.RetryCooldownSeconds = 0);
        type.OnBuildPrompt = step =>
        {
            if (step == 1) runner.ServerPreference.AllowAutoSelection = false;
        };
        var job = runner.Enqueue("test", "{}", [new() { Instruction = "1" }, new() { Instruction = "2" }]);
        await RunUntilTerminalAsync(runner, job.Id, cts.Token);
        // В совместной сборке #107 сохраняет завершённый шаг и выводит задачу на ручную проверку.
        Assert.Equal(BackgroundJobStatus.Unknown, job.Status);
        Assert.Equal(1, job.CompletedSteps);
        Assert.Null(job.DispatchingStep);
        Assert.Single(llm.Requests);
        Assert.Null(type.AppliedOutput);
    }

    [Fact]
    public async Task Runner_SingleStep_CompletesAndApplies()
    {
        var llm = new ScriptedLlmClient();
        llm.EnqueueText("отредактированный текст");
        var type = new RecordingJobType();
        var (runner, cts) = CreateRunner(llm, type, options =>
        {
            options.MaxAttempts = 3;
            options.RetryCooldownSeconds = 0;
        });
        var job = runner.Enqueue("test", "{}", [new BackgroundJobStep { Instruction = "бьютифай" }]);
        await RunUntilTerminalAsync(runner, job.Id, cts.Token);

        Assert.Equal(BackgroundJobStatus.Done, runner.Queue.Get(job.Id)!.Status);
        Assert.Equal("отредактированный текст", type.AppliedOutput);
        Assert.Single(type.Prompts);
        Assert.Contains("бьютифай", type.Prompts[0]);
    }

    [Fact]
    public async Task ApplyFailure_DoesNotRegenerateCompletedSteps()
    {
        var llm = new ScriptedLlmClient().EnqueueText("first").EnqueueText("final")
            .EnqueueText("duplicate first").EnqueueText("duplicate final");
        var type = new RecordingJobType { FailFirstApply = true, CanReplayApply = true };
        var (runner, cts) = CreateRunner(llm, type, options => options.RetryCooldownSeconds = 0);
        var job = runner.Enqueue("test", "{}", [new(), new()]);
        await RunUntilTerminalAsync(runner, job.Id, cts.Token);

        Assert.Equal(2, llm.Requests.Count);
        Assert.Equal(["final", "final"], type.ApplyCalls);
        Assert.Equal(BackgroundJobStatus.Done, job.Status);
        Assert.Equal("final", type.AppliedOutput);
    }

    [Fact]
    public async Task StopAfterFirstStep_RestartRequiresReviewWithoutPersistingAnswer()
    {
        const string answer = "MODEL_OUTPUT_19a0";
        var llm = new ScriptedLlmClient().EnqueueText(answer);
        var type = new RecordingJobType();
        var (runner, cts) = CreateRunner(llm, type, _ => { });
        var job = runner.Enqueue("test", "{}", [new(), new()]);
        var path = Path.Combine(_root, "background", "jobs.json");
        var checkpoint = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        runner.Queue.Changed += () =>
        {
            if (job is { Status: BackgroundJobStatus.Running, CompletedSteps: 1, DispatchingStep: null })
            {
                checkpoint.TrySetResult(File.ReadAllText(path));
                cts.Cancel();
            }
        };
        var run = runner.RunAsync(cts.Token);
        var snapshot = await checkpoint.Task.WaitAsync(stop.Token);
        await run.WaitAsync(stop.Token);
        Assert.Equal(BackgroundJobStatus.Unknown, job.Status);
        Assert.Single(llm.Requests);
        Assert.Single(type.Prompts);
        Assert.Empty(type.ApplyCalls);
        Assert.DoesNotContain(answer, snapshot);

        // Перезапуск именно с дискового состояния на границе шагов, до обработки отмены.
        var restarted = new JsonFileStore(Path.Combine(_root, "restarted"));
        restarted.WriteText("background/jobs.json", snapshot);
        var queue = new BackgroundJobQueue(new JsonBackgroundJobStore(restarted));
        Assert.Null(queue.TryDequeue());
        var recovered = Assert.Single(queue.List());
        Assert.Equal(BackgroundJobStatus.Unknown, recovered.Status);
        Assert.Equal(1, recovered.CompletedSteps);
        Assert.Contains("вручную", recovered.LastError);
    }

    [Theory]
    [InlineData(false, 5, 1)]
    [InlineData(true, 1, 1)]
    public async Task ApplyFailure_UnsafeOrNoBudget_StopsForReview(bool safe, int maxAttempts, int calls)
    {
        var llm = new ScriptedLlmClient().EnqueueText("private-final-answer");
        var type = new RecordingJobType { FailFirstApply = true, CanReplayApply = safe };
        var (runner, cts) = CreateRunner(llm, type, options =>
        {
            options.RetryCooldownSeconds = 0;
            options.MaxAttempts = maxAttempts;
        });
        var job = runner.Enqueue("test", "{}", [new()]);
        await RunUntilTerminalAsync(runner, job.Id, cts.Token);
        Assert.Single(llm.Requests);
        Assert.Equal(calls, type.ApplyCalls.Count);
        Assert.Equal(BackgroundJobStatus.Unknown, job.Status);
        Assert.Contains("вручную", job.LastError);
        Assert.DoesNotContain("private-final-answer", File.ReadAllText(Path.Combine(_root, "background", "jobs.json")));
        Assert.DoesNotContain(new FileEventLog(Store()).Read(), e => e.PayloadJson.Contains("private-final-answer"));
        Assert.Null(new BackgroundJobQueue(new JsonBackgroundJobStore(Store())).TryDequeue());
    }

    [Theory]
    [InlineData("running", 0, true)]
    [InlineData("queued", 2, true)]
    [InlineData("queued", 0, false)]
    public void LegacyQueue_OnlyUntouchedQueuedJobsCanStart(string state, int attempts, bool manual)
    {
        var store = Store();
        store.WriteText("background/jobs.json", $$$"""
            {"Version":1,"Jobs":[{"Id":"bg-0001","Type":"test","Status":"{{{state}}}","Attempts":{{{attempts}}},"Steps":[{}]}]}
            """);
        var queue = new BackgroundJobQueue(new JsonBackgroundJobStore(store));
        var taken = queue.TryDequeue();
        if (manual)
        {
            Assert.Null(taken);
            Assert.Equal(BackgroundJobStatus.Unknown, Assert.Single(queue.List()).Status);
        }
        else
        {
            Assert.NotNull(taken);
            Assert.Equal(0, taken.CompletedSteps);
        }
    }

    [Fact]
    public async Task Runner_MultiStep_ChainsOutputBetweenSteps()
    {
        var llm = new ScriptedLlmClient();
        llm.EnqueueText("шаг1");
        llm.EnqueueText("шаг2");
        var type = new RecordingJobType();
        var (runner, cts) = CreateRunner(llm, type, options =>
        {
            options.RetryCooldownSeconds = 0;
        });

        var job = runner.Enqueue("test", "{}",
        [
            new BackgroundJobStep { Instruction = "instr0" },
            new BackgroundJobStep { Instruction = "instr1" },
        ]);
        await RunUntilTerminalAsync(runner, job.Id, cts.Token);

        Assert.Equal(BackgroundJobStatus.Done, runner.Queue.Get(job.Id)!.Status);
        Assert.Equal(2, type.Prompts.Count);
        Assert.Contains("prev=", type.Prompts[0]);
        Assert.Contains("prev=шаг1", type.Prompts[1]); // выход шага 1 → вход шага 2
        Assert.Equal("шаг2", type.AppliedOutput);
    }

    [Fact]
    public async Task Runner_LlmFailure_ThenSuccess_Completes()
    {
        // Первый вызов падает, второй успешен: джоба ре-энqueueится и доходит до Done.
        var llm = new FlakyLlmClient(failuresBeforeSuccess: 1, successText: "успех");
        var type = new RecordingJobType();
        var (runner, cts) = CreateRunner(llm, type, options =>
        {
            options.MaxAttempts = 5;
            options.RetryCooldownSeconds = 0;
        });

        var job = runner.Enqueue("test", "{}", [new BackgroundJobStep { Instruction = "i" }]);
        await RunUntilTerminalAsync(runner, job.Id, cts.Token);

        Assert.Equal(BackgroundJobStatus.Done, runner.Queue.Get(job.Id)!.Status);
        Assert.Equal("успех", type.AppliedOutput);
        Assert.Equal(1, runner.Queue.Get(job.Id)!.Attempts); // одна неудача засчитана
    }

    [Fact]
    public async Task Runner_PersistentFailure_HitsAttemptCap_MarksFailed()
    {
        var llm = new FlakyLlmClient(failuresBeforeSuccess: int.MaxValue, successText: "не придёт");
        var type = new RecordingJobType();
        var (runner, cts) = CreateRunner(llm, type, options =>
        {
            options.MaxAttempts = 2;
            options.RetryCooldownSeconds = 0;
        });

        var job = runner.Enqueue("test", "{}", [new BackgroundJobStep { Instruction = "i" }]);
        await RunUntilTerminalAsync(runner, job.Id, cts.Token);

        var final = runner.Queue.Get(job.Id)!;
        Assert.Equal(BackgroundJobStatus.Failed, final.Status);
        Assert.Equal(2, final.Attempts);
        Assert.Null(type.AppliedOutput); // applier не вызывался
    }

    [Fact]
    public async Task Runner_NoAvailableEndpoint_RequeuesWithoutCountingAttempt()
    {
        // Разрешённый endpoint лежит → джоба ждёт, попытка НЕ тратится (иначе
        // временный даун сервера сжёг бы все попытки джобы).
        var llm = new ScriptedLlmClient();
        var type = new RecordingJobType();
        var slots = new SlotManager(
            [new ServerEndpoint { Id = "only", BaseUrl = "http://only/v1" }],
            _ => llm,
            failureThreshold: 1);
        slots.ReportFailure("only"); // → Down
        Assert.Equal(EndpointState.Down, slots.GetState("only"));

        var options = new BackgroundJobOptions { MaxAttempts = 5, RetryCooldownSeconds = 3 };
        options.GetOrAddType("test").AllowedEndpoints = ["only"];
        var registry = new BackgroundJobTypeRegistry();
        registry.Register(type);
        var queue = new BackgroundJobQueue(new JsonBackgroundJobStore(Store()));
        var runner = new BackgroundJobRunner(queue, registry, options, slots, new FileEventLog(Store()));

        var job = runner.Enqueue("test", "{}", [new BackgroundJobStep { Instruction = "i" }]);

        // Даём раннеру один цикл: джоба должна вернуться в Queued без роста attempts.
        await Task.Delay(600);
        var current = queue.Get(job.Id)!;
        Assert.Equal(BackgroundJobStatus.Queued, current.Status);
        Assert.Equal(0, current.Attempts);
    }

    // ── Резолв endpoint'а из разрешённого списка ───────────────────────────

    [Fact]
    public void ResolveFromAllowed_ListOrderBeatsAutoOrder()
    {
        var slots = new SlotManager(
            [
                new ServerEndpoint { Id = "low", BaseUrl = "http://low/v1" },
                new ServerEndpoint { Id = "high", BaseUrl = "http://high/v1" },
            ],
            _ => new ScriptedLlmClient());

        // «low» стоит в списке первым, хотя в авто-порядке (свободные слоты, затем
        // Id) он идёт после «high». Порядок в списке важнее авто-порядка.
        var resolved = slots.TryResolveFromAllowed(["low", "high"], slotPriority: -10);
        Assert.NotNull(resolved);
        Assert.Equal("low", resolved!.Value.Endpoint.Id);
    }

    [Fact]
    public void ResolveFromAllowed_EmptyList_UsesAutoOrder()
    {
        var slots = new SlotManager(
            [
                new ServerEndpoint { Id = "low", BaseUrl = "http://low/v1" },
                new ServerEndpoint { Id = "high", BaseUrl = "http://high/v1" },
            ],
            _ => new ScriptedLlmClient());

        // Пустой список = авто: оба со свободными слотами — первый по Id.
        var resolved = slots.TryResolveFromAllowed([], slotPriority: -10);
        Assert.NotNull(resolved);
        Assert.Equal("high", resolved!.Value.Endpoint.Id);
    }

    [Fact]
    public void ResolveFromAllowed_ExcludesDownEndpoints()
    {
        var slots = new SlotManager(
            [
                new ServerEndpoint { Id = "a", BaseUrl = "http://a/v1" },
                new ServerEndpoint { Id = "b", BaseUrl = "http://b/v1" },
            ],
            _ => new ScriptedLlmClient(),
            failureThreshold: 1);
        slots.ReportFailure("a"); // лучший лежит

        var resolved = slots.TryResolveFromAllowed(["a", "b"], slotPriority: -10);
        Assert.NotNull(resolved);
        Assert.Equal("b", resolved!.Value.Endpoint.Id);
    }

    [Fact]
    public void ResolveFromAllowed_EmptyList_AnyAvailable()
    {
        var slots = new SlotManager(
            [new ServerEndpoint { Id = "x", BaseUrl = "http://x/v1" }],
            _ => new ScriptedLlmClient());

        var resolved = slots.TryResolveFromAllowed([], slotPriority: -10);
        Assert.NotNull(resolved);
        Assert.Equal("x", resolved!.Value.Endpoint.Id);
    }

    [Fact]
    public void ResolveFromAllowed_AllDown_ReturnsNull()
    {
        var slots = new SlotManager(
            [new ServerEndpoint { Id = "x", BaseUrl = "http://x/v1" }],
            _ => new ScriptedLlmClient(),
            failureThreshold: 1);
        slots.ReportFailure("x");

        Assert.Null(slots.TryResolveFromAllowed(["x"], slotPriority: -10));
    }

    // ── Хелперы ────────────────────────────────────────────────────────────

    private (BackgroundJobRunner Runner, CancellationTokenSource Cts) CreateRunner(
        ILlmClient llm,
        RecordingJobType type,
        Action<BackgroundJobOptions> configure)
    {
        var options = new BackgroundJobOptions { Concurrency = 1 };
        configure(options);
        var slots = new SlotManager(
            [new ServerEndpoint { Id = "test", BaseUrl = "http://test/v1" }],
            _ => llm,
            failureThreshold: 100); // ретраи не должны ронять endpoint в Down
        var registry = new BackgroundJobTypeRegistry();
        registry.Register(type);
        var queue = new BackgroundJobQueue(new JsonBackgroundJobStore(Store()));
        var runner = new BackgroundJobRunner(
            queue, registry, options, slots, new FileEventLog(Store())) { ServerPreference = { AllowAutoSelection = true } };
        return (runner, new CancellationTokenSource());
    }

    private static async Task RunUntilTerminalAsync(
        BackgroundJobRunner runner,
        string jobId,
        CancellationToken token)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token);
        var run = runner.RunAsync(linked.Token);
        try
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < deadline)
            {
                var job = runner.Queue.Get(jobId);
                if (job is { Status: BackgroundJobStatus.Done or BackgroundJobStatus.Failed or BackgroundJobStatus.Unknown })
                {
                    return;
                }

                await Task.Delay(50, linked.Token);
            }

            throw new TimeoutException($"Джоба {jobId} не достигла терминального состояния");
        }
        finally
        {
            linked.Cancel();
            try
            {
                await run;
            }
            catch (OperationCanceledException)
            {
                // штатный shutdown цикла
            }
        }
    }

    private sealed class RecordingJobType : IBackgroundJobType
    {
        public string Id => "test";

        public string DisplayName => "Тест";

        public List<string> Prompts { get; } = [];
        public Action<int>? OnBuildPrompt { get; set; }

        public string? AppliedOutput { get; private set; }
        public List<string> ApplyCalls { get; } = [];
        public bool FailFirstApply { get; init; }
        public bool CanReplayApply { get; init; }

        public string BuildPrompt(
            BackgroundJob job,
            int stepIndex,
            BackgroundJobStep step,
            string previousOutput,
            BackgroundJobTypeOptions options)
        {
            OnBuildPrompt?.Invoke(stepIndex);
            Prompts.Add($"[{stepIndex}] {step.Instruction} prev={previousOutput}");
            return $"prompt-{stepIndex}";
        }

        public Task ApplyAsync(
            BackgroundJob job,
            string output,
            string? endpointId = null,
            CancellationToken cancellationToken = default)
        {
            ApplyCalls.Add(output);
            if (FailFirstApply && ApplyCalls.Count == 1) throw new IOException("apply failed: " + output);
            AppliedOutput = output;
            return Task.CompletedTask;
        }
    }

    private sealed class FlakyLlmClient : ILlmClient
    {
        private readonly int _failuresBeforeSuccess;
        private readonly string _successText;
        private int _calls;

        public FlakyLlmClient(int failuresBeforeSuccess, string successText)
        {
            _failuresBeforeSuccess = failuresBeforeSuccess;
            _successText = successText;
        }

        public IAsyncEnumerable<LlmChunk> StreamAsync(
            LlmRequest request,
            CancellationToken cancellationToken = default)
        {
            _calls++;
            if (_calls <= _failuresBeforeSuccess)
            {
                // Исполнитель явно подтвердил отказ в приёме, поэтому повтор безопасен.
                throw new LlmHttpStatusException(429, "Все слоты заняты.")
                {
                    GatewayBusyRetryAfter = TimeSpan.Zero
                };
            }

            return TextAsync();

            async IAsyncEnumerable<LlmChunk> TextAsync()
            {
                await Task.CompletedTask;
                yield return new LlmChunk { Kind = LlmChunkKind.ContentDelta, Text = _successText };
                yield return new LlmChunk
                {
                    Kind = LlmChunkKind.Final,
                    Usage = new LlmUsage(0, 0),
                    FinishReason = "stop",
                };
            }
        }
    }
}
