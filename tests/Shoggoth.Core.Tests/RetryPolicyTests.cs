using Shoggoth.Core.Agents;
using Shoggoth.Core.Board;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.Slots;
using Shoggoth.Core.Testing;
using Shoggoth.Core.Tools;
using Shoggoth.Infrastructure.Storage;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// Политика ретраев хода (issue #48): серверная ошибка (5xx) и нехватка слотов
/// (SlotWaitTimeoutException) обрабатываются по режиму из config/settings.json —
/// failfast (падение на первой ошибке), bounded (бюджет повторов, прежнее
/// поведение), persistent (повтор до освобождения слота с капом по времени).
/// </summary>
public class RetryPolicyTests : IDisposable
{
    // Временные каталоги сторов и журналы — чистятся в Dispose (конвенция
    // тест-классов Wave4ErrorPolicyTests и др.), иначе после каждого прогона
    // в %TEMP% копятся shoggoth_retry_* каталоги.
    private readonly List<string> _roots = [];
    private readonly List<IDisposable> _disposables = [];

    [Fact]
    public async Task FailFast_ServerError_NoRetry()
    {
        // failfast: 5xx роняет ход сразу, один запрос (прежний bounded-дефолт
        // сделал бы здесь 4 попытки).
        var llm = new FlakyLlmClient(10, new LlmHttpStatusException(500, "server error"));
        var supervisor = CreateSupervisor(llm, o => o.RetryMode = RetryModes.FailFast);
        var id = supervisor.Spawn("worker", "Воркер");

        var outcome = await supervisor.RunTurnAsync(id);

        Assert.NotNull(outcome.Error);
        Assert.Equal(1, llm.Attempts);
    }

    [Fact]
    public async Task FailFast_SlotTimeout_NoRetry()
    {
        // failfast: насыщенный endpoint (таймаут слота) — ошибка сразу.
        var llm = new FlakyLlmClient(10, new SlotWaitTimeoutException("нет свободного слота"));
        var supervisor = CreateSupervisor(llm, o => o.RetryMode = RetryModes.FailFast);
        var id = supervisor.Spawn("worker", "Воркер");

        var outcome = await supervisor.RunTurnAsync(id);

        Assert.NotNull(outcome.Error);
        Assert.Equal(1, llm.Attempts);
    }

    [Fact]
    public async Task Bounded_SlotTimeout_RetriesWithinBudget()
    {
        // Дефолтная политика (bounded, бюджет 3): таймаут слота НЕ роняет ход —
        // после освобождения ёмкости 4-я попытка проходит (issue #48: задача
        // не теряется при временной недоступности слота).
        var llm = new FlakyLlmClient(3, new SlotWaitTimeoutException("нет свободного слота"));
        var supervisor = CreateSupervisor(llm, null);
        var id = supervisor.Spawn("worker", "Воркер");

        var outcome = await supervisor.RunTurnAsync(id);

        Assert.Null(outcome.Error);
        Assert.Equal(4, llm.Attempts);
        // Пауза снята после хода (флаг не протёк).
        Assert.False(supervisor.GetSession(id).WaitingForSlot);
    }

    [Fact]
    public async Task Bounded_SlotTimeout_ExhaustsBudget_ThenError()
    {
        // Таймаут слота persists — после бюджета ретраев ход завершается
        // ошибкой (бесконечного цикла нет).
        var llm = new FlakyLlmClient(10, new SlotWaitTimeoutException("нет свободного слота"));
        var supervisor = CreateSupervisor(llm, null);
        var id = supervisor.Spawn("worker", "Воркер");

        var outcome = await supervisor.RunTurnAsync(id);

        Assert.NotNull(outcome.Error);
        Assert.Equal(4, llm.Attempts); // первичный + 3 ретрая
    }

    [Fact]
    public async Task Persistent_SlotTimeout_RetriesBeyondBoundedBudget()
    {
        // persistent: бюджет не ограничен числом попыток — 5 таймаутов подряд,
        // затем успех (bounded умер бы на 4-й попытке).
        var llm = new FlakyLlmClient(5, new SlotWaitTimeoutException("нет свободного слота"));
        var supervisor = CreateSupervisor(llm, o =>
        {
            o.RetryMode = RetryModes.Persistent;
            o.RetryBackoffBaseMs = 1;
            o.RetryBackoffMaxMs = 1;
        });
        var id = supervisor.Spawn("worker", "Воркер");

        var outcome = await supervisor.RunTurnAsync(id);

        Assert.Null(outcome.Error);
        Assert.Equal(6, llm.Attempts);
    }

    [Fact]
    public async Task MidTurnSettingsChange_DoesNotAffectCurrentTurn()
    {
        // Issue #51: политика снимается снапшотом на старте хода. Переключение
        // на failfast посреди хода не убивает текущий ход (bounded-бюджет 2 —
        // успех на третьей попытке), хотя UI уже сохранил failfast.
        var llm = new FlakyLlmClient(2, new SlotWaitTimeoutException("нет свободного слота"));
        var options = new HostRuntimeOptions { RetryMaxAttempts = 2, RetryBackoffBaseMs = 1, RetryBackoffMaxMs = 1 };
        var supervisor = CreateSupervisor(llm, null, options);
        llm.OnAttempt = _ => options.RetryMode = RetryModes.FailFast; // «сохранение в UI» на первой попытке
        var id = supervisor.Spawn("worker", "Воркер");

        var outcome = await supervisor.RunTurnAsync(id);

        Assert.Null(outcome.Error);
        Assert.Equal(3, llm.Attempts);
    }

    [Fact]
    public async Task FirstLeaseWait_PolicyChangeAppliesNextTurn()
    {
        var failure = new LlmHttpStatusException(500, "server error");
        var llm = new FlakyLlmClient(1, failure, failuresAfterSuccess: 1);
        var options = new HostRuntimeOptions { RetryMaxAttempts = 1, RetryBackoffBaseMs = 1, RetryBackoffMaxMs = 1 };
        var supervisor = CreateSupervisor(llm, null, options);
        var id = supervisor.Spawn("worker", "Воркер");
        supervisor.ServerPreference.AllowedEndpoints = ["offline"];
        int? attemptsAtChange = null;
        supervisor.SessionsChanged += () =>
        {
            if (attemptsAtChange is not null || !supervisor.GetSession(id).WaitingForSlot) return;
            attemptsAtChange = llm.Attempts;
            options.ApplyRetryPolicy(RetryModes.FailFast, 1, 1, 1, 30);
            supervisor.ServerPreference.AllowedEndpoints = ["test"];
        };

        var first = await supervisor.RunTurnAsync(id);
        Assert.Equal(0, attemptsAtChange);
        Assert.Null(first.Error);
        Assert.Equal(2, llm.Attempts);

        var second = await supervisor.RunTurnAsync(id);
        Assert.Equal(failure.Message, second.Error);
        Assert.Equal(3, llm.Attempts);
    }

    [Fact]
    public async Task NextTurn_UsesNewSettings()
    {
        // Сохранённый mid-turn failfast действует со следующего хода: второй ход
        // падает на первой ошибке.
        // 1-2 попытки падают, 3-я успешна, 4-я снова падает: первый ход
        // (bounded-2) завершается успехом, второй (failfast) — ошибкой.
        var llm = new FlakyLlmClient(2, new SlotWaitTimeoutException("нет свободного слота"), failuresAfterSuccess: 1);
        var options = new HostRuntimeOptions { RetryMaxAttempts = 2, RetryBackoffBaseMs = 1, RetryBackoffMaxMs = 1 };
        var supervisor = CreateSupervisor(llm, null, options);
        llm.OnAttempt = _ => options.RetryMode = RetryModes.FailFast;
        var id = supervisor.Spawn("worker", "Воркер");

        var first = await supervisor.RunTurnAsync(id); // bounded: успех на 3-й попытке
        Assert.Null(first.Error);
        llm.OnAttempt = null;
        var second = await supervisor.RunTurnAsync(id); // failfast: ошибка на первой

        Assert.NotNull(second.Error);
        Assert.Equal(4, llm.Attempts);
    }

    [Fact]
    public void ApplyRetryPolicy_NormalizesMode_SnapshotReturnsWholeSet()
    {
        // ApplyRetryPolicy — единственная точка записи политики (issue #51):
        // режим нормализуется (регистр/пробелы/дефисы), снапшот отдаёт весь
        // набор одним куском — то, что читает ход на старте.
        var options = new HostRuntimeOptions();
        options.ApplyRetryPolicy(" FAIL-FAST ", 5, 100, 500, 10);

        var snapshot = options.SnapshotRetryPolicy();

        Assert.Equal(RetryModes.FailFast, snapshot.Mode);
        Assert.Equal(5, snapshot.MaxAttempts);
        Assert.Equal(100, snapshot.BackoffBaseMs);
        Assert.Equal(500, snapshot.BackoffMaxMs);
        Assert.Equal(10, snapshot.PersistentMaxMinutes);
    }

    [Fact]
    public async Task Persistent_TimeCap_StopsRetries()
    {
        // Кап от бесконечных циклов (критерий приёмки issue #48):
        // PersistentRetryMaxMinutes = 0 — тестовое значение (Sanitize при
        // загрузке конфига такое не пропускает), ретраи останавливаются
        // сразу после первой неудачи.
        var llm = new FlakyLlmClient(10, new SlotWaitTimeoutException("нет свободного слота"));
        var supervisor = CreateSupervisor(llm, o =>
        {
            o.RetryMode = RetryModes.Persistent;
            o.PersistentRetryMaxMinutes = 0;
            o.RetryBackoffBaseMs = 1;
            o.RetryBackoffMaxMs = 1;
        });
        var id = supervisor.Spawn("worker", "Воркер");

        var outcome = await supervisor.RunTurnAsync(id);

        Assert.NotNull(outcome.Error);
        Assert.Equal(2, llm.Attempts); // первичный + один повтор до срабатывания капа
    }

    [Fact]
    public async Task BusyGateway_DelaysRetryWithinConfiguredLimit()
    {
        using var handler = new GatewaySlotTests.BusyHandler("all_slots_busy");
        using var client = new Shoggoth.Infrastructure.Llm.OpenAiLlmClient("https://gateway.invalid/v1", handler, gateway: true);
        var failure = await Assert.ThrowsAsync<LlmHttpStatusException>(async () =>
        {
            await foreach (var _ in client.StreamAsync(new LlmRequest { Messages = [] })) { }
        });
        var llm = new FlakyLlmClient(1, failure);
        var (slots, endpoint) = CompatibilityGateway(llm);
        var supervisor = CreateSupervisor(slots, new HostRuntimeOptions
        {
            RetryBackoffBaseMs = 1, RetryBackoffMaxMs = 300
        });
        var id = supervisor.Spawn("worker", "Воркер");
        supervisor.SessionsChanged += () =>
        {
            // После all_slots_busy повтор ждёт свежей сводки со свободным слотом.
            if (llm.Attempts == 1 && supervisor.GetSession(id).WaitingForSlot)
                slots.SyncGateway([(endpoint, 1)]);
        };
        var watch = new System.Diagnostics.Stopwatch();
        llm.OnAttempt = n =>
        {
            if (n == 1) watch.Start();
            if (n == 2) watch.Stop();
        };
        var outcome = await supervisor.RunTurnAsync(id);
        Assert.Null(outcome.Error);
        Assert.Equal(2, llm.Attempts);
        Assert.InRange(watch.ElapsedMilliseconds, 250, 1800);
        Assert.Equal(0, slots.GetGate(endpoint.Id)!.Active);
    }

    private sealed class GatewayFailure(int status, string body) : HttpMessageHandler
    {
        public const int ConnectionLost = 0;
        public const int HttpTimeout = -1;

        public int Posts { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Posts++;
            if (status == HttpTimeout) throw new TaskCanceledException("Тайм-аут HTTP");
            if (status == ConnectionLost) throw new HttpRequestException("Соединение потеряно после отправки");
            return Task.FromResult(new HttpResponseMessage((System.Net.HttpStatusCode)status)
            {
                Content = new StringContent(body)
            });
        }
    }

    [Theory]
    [InlineData(GatewayFailure.HttpTimeout, "")]
    [InlineData(GatewayFailure.ConnectionLost, "")]
    [InlineData(200, "")]
    [InlineData(200, "data: {\"choices\":[{\"delta\":{\"content\":\"часть ответа\"}}]}\n\n")]
    [InlineData(408, "")]
    [InlineData(429, "{\"error\":{\"message\":\"engine_busy\"}}")]
    [InlineData(504, "{\"error\":{\"message\":\"generation_timeout\"}}")]
    [InlineData(502, "{\"error\":{\"message\":\"worker_lost_job\"}}")]
    public async Task CompatibilityGateway_DoesNotReplayTransportOrTurn(int status, string body)
    {
        using var handler = new GatewayFailure(status, body);
        using var client = new Shoggoth.Infrastructure.Llm.OpenAiLlmClient("https://gateway.invalid/v1", handler, gateway: true);
        var (slots, endpoint) = CompatibilityGateway(new RetryingLlmClient(client, baseDelay: TimeSpan.Zero));
        var supervisor = CreateSupervisor(slots, new HostRuntimeOptions
        {
            RetryMaxAttempts = 1, RetryBackoffBaseMs = 1, RetryBackoffMaxMs = 1
        });
        var id = supervisor.Spawn("worker", "Воркер");
        supervisor.Send(id, "ping", wake: false);

        var outcome = await supervisor.RunTurnAsync(id);

        Assert.Equal(1, handler.Posts);
        Assert.Contains(status == 429 ? "HTTP 429" : "Исход отправки на шлюз неизвестен", outcome.Error);
        Assert.Equal(0, slots.GetGate(endpoint.Id)!.Active);
        Assert.False(supervisor.GetSession(id).WaitingForSlot);
    }

    private static (SlotManager, ServerEndpoint) CompatibilityGateway(ILlmClient client)
    {
        var endpoint = new ServerEndpoint
        {
            Id = "remote", Model = "test", BaseUrl = "https://gateway.invalid/v1", GatewayManaged = true
        };
        var slots = new SlotManager([], _ => client);
        slots.SyncGateway([(endpoint, 1)]);
        return (slots, endpoint);
    }

    private sealed class LostConnection : HttpMessageHandler
    {
        public Action? OnPost { get; set; }
        public int Posts { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Posts++;
            OnPost?.Invoke();
            throw new HttpRequestException("Соединение потеряно");
        }
    }

    [Fact]
    public async Task DirectRouteDisabledAfterPost_BlocksRetryEvenIfServerRemainsListed()
    {
        using var handler = new LostConnection();
        using var client = new Shoggoth.Infrastructure.Llm.OpenAiLlmClient("https://direct.invalid/v1", handler);
        var endpoint = new ServerEndpoint { Id = "a", BaseUrl = "https://direct.invalid/v1" };
        var slots = new SlotManager([endpoint], _ => new RetryingLlmClient(client, baseDelay: TimeSpan.Zero));
        handler.OnPost = () => slots.SetRouting(direct: false, gateway: true);
        var options = new ServerPreferenceOptions { AllowedEndpoints = ["a"] };
        var lease = slots.AcquireTurnLeaseFromPreference(options.AllowedEndpoints, 0);
        var turn = new MigratingTurnClient(slots, lease, () => options.Resolve(), 0, "agent");
        try
        {
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            {
                await foreach (var _ in turn.StreamAsync(new LlmRequest { Messages = [] })) { }
            });
        }
        finally { turn.CurrentLease.Release(); }
        Assert.Equal(1, handler.Posts);
        Assert.Equal(0, slots.GetGate("a")!.Active);
    }

    [Fact]
    public async Task DirectConnectionLoss_RevokedPermissionBlocksNetworkRetry()
    {
        using var handler = new LostConnection();
        using var client = new Shoggoth.Infrastructure.Llm.OpenAiLlmClient("https://direct.invalid/v1", handler);
        var retrying = new RetryingLlmClient(client, baseDelay: TimeSpan.Zero);
        var request = new LlmRequest { Messages = [], RetryAllowed = () => handler.Posts == 0 };
        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in retrying.StreamAsync(request)) { }
        });
        Assert.Contains("Сетевой повтор отменён", error.Message);
        Assert.Equal(1, handler.Posts);
    }

    private AgentSupervisor CreateSupervisor(
        ILlmClient llm, Action<HostRuntimeOptions>? configure, HostRuntimeOptions? existing = null)
    {
        var slots = new SlotManager(
            [new ServerEndpoint { Id = "test", BaseUrl = "http://test/v1" }],
            _ => llm);
        var options = existing ?? new HostRuntimeOptions();
        configure?.Invoke(options);
        return CreateSupervisor(slots, options);
    }

    private AgentSupervisor CreateSupervisor(SlotManager slots, HostRuntimeOptions options)
    {
        var root = Path.Combine(
            Path.GetTempPath(), "shoggoth_retry_" + Guid.NewGuid().ToString("N")[..8]);
        _roots.Add(root);
        var store = new JsonFileStore(root);
        var events = new FileEventLog(store);
        _disposables.Add(events);
        var kanban = new KanbanService(new JsonTaskBoard(store), events);
        var supervisor = new AgentSupervisor(
            new InMemoryToolRegistry(), events, kanban, slots, hostOptions: options);
        supervisor.RegisterProfile(new AgentProfile { Id = "worker", Name = "Worker" });
        return supervisor;
    }

    public void Dispose()
    {
        foreach (var disposable in _disposables)
        {
            try { disposable.Dispose(); }
            catch { /* best effort */ }
        }

        foreach (var root in _roots)
        {
            try { Directory.Delete(root, true); }
            catch { /* best effort */ }
        }
    }

    /// <summary>
    /// Клиент, бросающий <paramref name="failure"/> на первых
    /// <paramref name="failuresBeforeSuccess"/> вызовах, дальше — текст «ок».
    /// </summary>
    private sealed class FlakyLlmClient : ILlmClient
    {
        private readonly Exception _failure;
        private readonly int _failuresBeforeSuccess;
        private int _failuresAfterSuccess;
        private bool _succeeded;

        public int Attempts { get; private set; }

        /// <summary>Хук на каждую попытку: позволяет менять настройки mid-turn.</summary>
        public Action<int>? OnAttempt { get; set; }

        public FlakyLlmClient(int failuresBeforeSuccess, Exception failure, int failuresAfterSuccess = 0)
        {
            _failuresBeforeSuccess = failuresBeforeSuccess;
            _failuresAfterSuccess = failuresAfterSuccess;
            _failure = failure;
        }

        public async IAsyncEnumerable<LlmChunk> StreamAsync(
            LlmRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Attempts++;
            OnAttempt?.Invoke(Attempts);
            if (Attempts <= _failuresBeforeSuccess)
            {
                throw _failure;
            }

            if (_succeeded && _failuresAfterSuccess > 0)
            {
                _failuresAfterSuccess--;
                throw _failure;
            }

            _succeeded = true;
            yield return new LlmChunk { Kind = LlmChunkKind.ContentDelta, Text = "ок" };
            yield return new LlmChunk { Kind = LlmChunkKind.Final, FinishReason = "stop" };
        }
    }
}
