using System.Net;
using System.Text.Json;
using Shoggoth.Core.Agents;
using Shoggoth.Core.Board;
using Shoggoth.Core.Chat;
using Shoggoth.Core.Compaction;
using Shoggoth.Core.Mcp;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.Tools;
using Shoggoth.Infrastructure.Storage;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Slots;
using Shoggoth.Infrastructure.Llm;

namespace Shoggoth.Core.Tests;

public sealed class AutoRoutingTests
{
    private static ServerEndpoint Endpoint(string model = "a", int count = 1) => new()
    {
        Id = model, Model = model, BaseUrl = $"https://gateway.invalid/p/{model}/v1",
        GatewayManaged = true, ExactRouting = true, MaxParallel = count, ContextLimit = 16384
    };

    private static readonly LlmRequest Request = new() { Messages = [], MaxTokens = 512 };

    private static async Task Drain(ILlmClient client, CancellationToken ct = default, LlmRequest? request = null)
    {
        await foreach (var _ in client.StreamAsync(request ?? Request, ct)) { }
    }

    private sealed class Receiver : HttpMessageHandler
    {
        public List<string> Paths { get; } = [];
        public bool Truncate;
        public Func<int, HttpResponseMessage>? Reply;
        public List<string> Bodies { get; } = [];
        public List<string> Generations { get; } = [];
        public TaskCompletionSource Blocked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = await request.Content!.ReadAsStringAsync(ct);
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.False(request.Headers.Contains("X-Shoggoth-Queue-Id"));
            lock (Paths)
            {
                Paths.Add(request.RequestUri!.AbsolutePath);
                Generations.Add(Assert.Single(request.Headers.GetValues("X-Shoggoth-Slot-Generation")));
                Bodies.Add(body);
            }
            if (Reply is not null) return Reply(Paths.Count);
            if (!Truncate) await Blocked.Task.WaitAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(Truncate ? "" : "data: [DONE]\n\n")
            };
        }
    }

    private static SlotManager Setup(Receiver receiver, int count = 1,
        TimeSpan? headersTimeout = null, TimeSpan? idleTimeout = null)
    {
        var slots = new SlotManager([], ep => new RetryingLlmClient(
            new OpenAiLlmClient(ep.BaseUrl, receiver, timeout: headersTimeout,
                idleTimeout: idleTimeout, gateway: true), baseDelay: TimeSpan.Zero));
        var devices = Enumerable.Range(1, count).Select(i => Device(i, "a")).ToArray();
        slots.SyncGateway([(Endpoint(count: count), count)], Snapshot(devices));
        return slots;
    }

    private static GatewayDevice Device(int id, params string[] models) =>
        new(id.ToString("x12"), new string('b', 32), true, false,
            models.ToDictionary(m => m, _ => new DeviceModel(16384, Tools: true, MaxOutput: 8192)));

    private static GatewayCapacity Snapshot(params GatewayDevice[] devices) =>
        new("https://gateway.invalid/v1", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow,
            TimeSpan.FromSeconds(10), devices);

    [Fact]
    public async Task LostStreamBeforeFirstTokenHasJustOnePost()
    {
        var receiver = new Receiver { Truncate = true };
        var slots = Setup(receiver);
        await Assert.ThrowsAsync<UnknownGenerationException>(() => Drain(slots.Resolve("a")));
        Assert.Single(receiver.Paths);
        Assert.Equal(0, slots.GetGate("a")!.Active);
    }

    [Fact]
    public async Task GatewayHeaderDeadlineStopsOnePostEvenWithIdleDisabled()
    {
        var receiver = new Receiver();
        var slots = Setup(receiver, headersTimeout: TimeSpan.FromMilliseconds(150), idleTimeout: TimeSpan.Zero);
        using var turn = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        var failure = await Assert.ThrowsAsync<UnknownGenerationException>(() => Drain(slots.Resolve("a"), turn.Token));

        Assert.False(turn.IsCancellationRequested);
        Assert.Contains("заголовков", failure.Message);
        Assert.Single(receiver.Paths);
        Assert.Equal(0, slots.GetGate("a")!.Active);
        Assert.Equal((1, 1), slots.GatewayAvailability());
    }

    [Fact]
    public async Task SlotAndIdleDeadlinesDoNotLimitColdStartAfterDispatch()
    {
        var receiver = new Receiver();
        var slots = Setup(receiver, idleTimeout: TimeSpan.FromMilliseconds(50));
        slots.SlotWaitTimeout = TimeSpan.FromMilliseconds(100);
        using var turn = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var pending = Drain(slots.Resolve("a"), turn.Token);
        await Task.Delay(200);
        receiver.Blocked.SetResult();
        await pending;
        Assert.Single(receiver.Paths);
        Assert.Equal(0, slots.GetGate("a")!.Active);
    }

    private sealed class SilentStream : MemoryStream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            await Task.Delay(Timeout.Infinite, token);
            return 0;
        }
    }

    [Theory]
    [InlineData(HttpStatusCode.Conflict)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.BadGateway)]
    public async Task SilentGatewayErrorBodyCannotHoldSlotOrAuthorizeRetry(HttpStatusCode status)
    {
        var receiver = new Receiver
        {
            Reply = _ => new HttpResponseMessage(status) { Content = new StreamContent(new SilentStream()) }
        };
        var slots = Setup(receiver, headersTimeout: TimeSpan.FromMilliseconds(150), idleTimeout: TimeSpan.Zero);
        using var turn = new CancellationTokenSource(TimeSpan.FromSeconds(2));

        var failure = await Assert.ThrowsAsync<UnknownGenerationException>(() => Drain(slots.Resolve("a"), turn.Token));

        Assert.False(turn.IsCancellationRequested);
        Assert.Contains($"HTTP {(int)status}", failure.Message);
        Assert.Single(receiver.Paths);
        Assert.Equal(0, slots.GetGate("a")!.Active);
    }

    [Fact]
    public async Task OversizedGatewayErrorCannotAuthorizeRetry()
    {
        var receiver = new Receiver { Reply = _ => Response(HttpStatusCode.Conflict, Busy + new string(' ', 65536)) };
        var slots = Setup(receiver);
        slots.SlotWaitTimeout = TimeSpan.FromSeconds(1);

        var failure = await Assert.ThrowsAsync<UnknownGenerationException>(() => Drain(slots.Resolve("a")));

        Assert.Contains("HTTP 409", failure.Message);
        Assert.Single(receiver.Paths);
        Assert.Equal(0, slots.GetGate("a")!.Active);
    }

    [Theory]
    [InlineData(true, "HTTP 504")]
    [InlineData(false, "простоя")]
    public async Task GatewayTimeoutAndSilentStreamHaveDistinctCauses(bool gatewayTimeout, string reason)
    {
        var receiver = new Receiver { Reply = _ => gatewayTimeout
            ? Response(HttpStatusCode.GatewayTimeout, "private text")
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new SilentStream()) } };
        var slots = Setup(receiver, idleTimeout: TimeSpan.FromMilliseconds(100));
        using var turn = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        var failure = await Assert.ThrowsAsync<UnknownGenerationException>(() => Drain(slots.Resolve("a"), turn.Token));

        Assert.False(turn.IsCancellationRequested);
        Assert.Contains(reason, failure.Message);
        Assert.DoesNotContain("private text", failure.Message);
        Assert.Single(receiver.Paths);
        Assert.Equal(0, slots.GetGate("a")!.Active);
        Assert.Equal((1, 1), slots.GatewayAvailability());
    }

    [Fact]
    public async Task SupervisorCancellationAfterDispatchLeavesWarningWithoutFailingTurn()
    {
        using var turn = new CancellationTokenSource();
        var receiver = new Receiver { Reply = _ =>
        {
            turn.Cancel();
            throw new OperationCanceledException(turn.Token);
        } };
        var slots = Setup(receiver);
        var root = Directory.CreateTempSubdirectory("shoggoth-supervisor");
        try
        {
            var supervisor = Supervisor(root.FullName, slots);
            var agent = supervisor.Spawn("worker", "Worker");
            supervisor.Send(agent, "ping", wake: false);
            var outcome = await supervisor.RunTurnAsync(agent, turn.Token);
            Assert.True(outcome.Canceled);
            Assert.Null(outcome.Error);
            Assert.Contains("отмен", supervisor.GetSession(agent).LastError);
            Assert.Single(receiver.Paths);
            Assert.Equal(0, slots.GetGate("a")!.Active);
            Assert.Equal((1, 1), slots.GatewayAvailability());
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task SimultaneousPostsUseDistinctPhysicalAddresses()
    {
        var receiver = new Receiver();
        var slots = Setup(receiver, 2);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var first = Drain(slots.Resolve("a"), cts.Token);
        var second = Drain(slots.Resolve("a"), cts.Token);
        receiver.Blocked.SetResult();
        await Task.WhenAll(first, second);
        Assert.Equal(2, receiver.Paths.Distinct().Count());
        Assert.Contains("/p/a/v1/slots/000000000001/chat/completions", receiver.Paths);
        Assert.Contains("/p/a/v1/slots/000000000002/chat/completions", receiver.Paths);
        Assert.All(receiver.Bodies, body =>
        {
            Assert.DoesNotContain("00000000000", body);
            Assert.DoesNotContain(new string('b', 32), body);
            Assert.Contains("\"model\":\"a\"", body);
        });
    }

    [Fact]
    [Trait("Priority", "P0")]
    public async Task DedicatedDeviceLeavesSharedDeviceForConcurrentModel()
    {
        var receiver = new Receiver { Reply = _ => ReplyText("ok") };
        var slots = Setup(receiver);
        var shared = Device(1, "a", "b");
        var dedicated = Device(2, "a") with { Generation = new string('d', 32) };
        slots.SyncGateway([(Endpoint(count: 2), 2), (Endpoint("b"), 1)], Snapshot(shared, dedicated));

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var first = slots.Resolve("a").StreamAsync(Request, timeout.Token).GetAsyncEnumerator();
        Assert.True(await first.MoveNextAsync());
        Assert.Equal((1, 1), slots.GatewayAvailability("b"));

        await Drain(slots.Resolve("b"), timeout.Token);
        Assert.Equal([$"/p/a/v1/slots/{dedicated.Id}/chat/completions",
            $"/p/b/v1/slots/{shared.Id}/chat/completions"], receiver.Paths);
        Assert.Equal([dedicated.Generation, shared.Generation], receiver.Generations);
        Assert.Equal((1, 2), slots.GatewayAvailability());
        while (await first.MoveNextAsync()) { }
        Assert.Equal((2, 2), slots.GatewayAvailability());
    }

    private static HttpResponseMessage Response(HttpStatusCode code, string content, int seconds = 0)
    {
        var response = new HttpResponseMessage(code) { Content = new StringContent(content) };
        response.Headers.RetryAfter = new(TimeSpan.FromSeconds(seconds));
        return response;
    }

    private const string Busy = """{"accepted":false,"error":{"message":"slot_busy"}}""";
    private const string Done = "data: [DONE]\n\n";

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public async Task BlankFinishReasonIsNotTerminal(string reason)
    {
        var receiver = new Receiver { Reply = _ => Response(HttpStatusCode.OK,
            "data: {\"choices\":[{\"finish_reason\":\"" + reason + "\"}]}\n\n") };
        await Assert.ThrowsAsync<UnknownGenerationException>(() => Drain(Setup(receiver).Resolve("a")));
        Assert.Single(receiver.Paths);
    }

    [Fact]
    public async Task MarkerCallbackCannotInvalidateGrantBetweenValidationAndSend()
    {
        var receiver = new Receiver { Reply = _ => Response(HttpStatusCode.OK, Done) };
        var slots = Setup(receiver);
        var changes = new List<bool>();
        var request = Request with { MarkDispatch = active =>
        {
            changes.Add(active);
            if (active) slots.SetEnabled("a", false);
        } };
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in slots.Resolve("a").StreamAsync(request)) { }
        });
        Assert.Equal([true, false], changes);
        Assert.Empty(receiver.Paths);
        Assert.Equal(0, slots.GetGate("a")!.Active);
    }

    [Fact]
    [Trait("Priority", "P0")]
    public async Task CancellationWhileMarkingDispatchClearsMarkerAndReleasesDeviceWithoutPost()
    {
        var receiver = new Receiver { Reply = _ => Response(HttpStatusCode.OK, Done) };
        var slots = Setup(receiver);
        using var cancel = new CancellationTokenSource();
        var marks = new List<bool>();
        var request = Request with { MarkDispatch = active =>
        {
            marks.Add(active);
            if (active) cancel.Cancel();
        } };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Drain(slots.Resolve("a", 0, "agent"), cancel.Token, request));
        Assert.Equal([true, false], marks);
        Assert.Empty(receiver.Paths);
        Assert.Empty(slots.Usage.List());
        Assert.Equal(0, slots.GetGate("a")!.Active);
        Assert.Equal((1, 1), slots.GatewayAvailability());
        await Drain(slots.Resolve("a"));
        Assert.Single(receiver.Paths);
    }

    [Fact]
    public async Task AdmissionTimeoutWhileMarkingDispatchReleasesDeviceWithoutPost()
    {
        var receiver = new Receiver { Reply = _ => Response(HttpStatusCode.OK, Done) };
        var slots = Setup(receiver);
        slots.SlotWaitTimeout = TimeSpan.FromMilliseconds(250);
        var marks = new List<bool>();
        var request = Request with { MarkDispatch = active =>
        {
            marks.Add(active);
            // Синхронная запись маркера длится дольше допуска. Токен вызывающего не отменён.
            if (active) Thread.Sleep(750);
        } };

        await Assert.ThrowsAsync<SlotWaitTimeoutException>(() =>
            Drain(slots.Resolve(null, 0, "job"), request: request));
        Assert.Equal([true, false], marks);
        Assert.Empty(receiver.Paths);
        Assert.Empty(slots.Usage.List());
        Assert.Equal(0, slots.GetGate("a")!.Active);
        Assert.Equal((1, 1), slots.GatewayAvailability());
    }

    [Fact]
    [Trait("Priority", "P0")]
    public async Task CancellationAfterPostPreservesUncertainMarkerAndNeverReplays()
    {
        using var cancel = new CancellationTokenSource();
        var receiver = new Receiver { Reply = _ =>
        {
            cancel.Cancel();
            throw new OperationCanceledException(cancel.Token);
        } };
        var slots = Setup(receiver);
        var marks = new List<bool>();
        var request = Request with { MarkDispatch = marks.Add };

        var failure = await Assert.ThrowsAsync<UnknownGenerationException>(() =>
            Drain(slots.Resolve("a", 0, "agent"), cancel.Token, request));
        Assert.IsAssignableFrom<OperationCanceledException>(failure.InnerException);
        Assert.Equal([true], marks);
        Assert.Single(receiver.Paths);
        Assert.Empty(slots.Usage.List());
        Assert.Equal(0, slots.GetGate("a")!.Active);
        Assert.Equal((1, 1), slots.GatewayAvailability());
    }

    [Fact]
    [Trait("Priority", "P0")]
    public async Task ReconnectedDeviceWithSameIdInvalidatesGrantBeforePost()
    {
        var receiver = new Receiver { Reply = _ => Response(HttpStatusCode.OK, Done) };
        var slots = Setup(receiver);
        var replacement = Device(1, "a") with { Generation = new string('c', 32) };
        var marks = new List<bool>();
        var request = Request with { MarkDispatch = active =>
        {
            marks.Add(active);
            if (active) slots.SyncGateway([(Endpoint(), 1)], Snapshot(replacement));
        } };

        await Assert.ThrowsAsync<InvalidOperationException>(() => Drain(slots.Resolve("a"), request: request));
        Assert.Equal([true, false], marks);
        Assert.Empty(receiver.Paths);
        Assert.Equal(0, slots.GetGate("a")!.Active);
        Assert.Equal((1, 1), slots.GatewayAvailability());
        await Drain(slots.Resolve("a"));
        Assert.Equal(replacement.Generation, Assert.Single(receiver.Generations));
    }

    [Theory]
    [InlineData(0, EndpointState.Down)]
    [InlineData(503, EndpointState.Down)]
    [InlineData(409, EndpointState.Up)]
    [InlineData(429, EndpointState.Up)]
    [InlineData(400, EndpointState.Up)]
    public async Task AmbiguousOutcomeAffectsOnlyFutureRouting(int status, EndpointState expected)
    {
        var receiver = new Receiver { Reply = _ => status == 0 ? throw new HttpRequestException()
            : Response((HttpStatusCode)status, "unknown") };
        var slots = Setup(receiver);
        slots.SyncGateway([(Endpoint(), 1), (Endpoint("b"), 1)], Snapshot(Device(1, "a"), Device(2, "b")));
        for (var i = 0; i < slots.FailureThreshold; i++)
            await Assert.ThrowsAsync<UnknownGenerationException>(() => Drain(slots.Resolve("a")));
        Assert.Equal(slots.FailureThreshold, receiver.Paths.Count);
        Assert.Equal(expected, slots.GetState("a"));
        Assert.Equal(expected == EndpointState.Down ? "b" : "a", slots.ResolveEndpoint("a").Id);
    }

    [Fact]
    public async Task ConflictBudgetSpansStepsAndRestartsOnWarmTurn()
    {
        var receiver = new Receiver { Reply = n => n is 1 or 3 or 4
            ? Response(HttpStatusCode.Conflict, Busy) : Response(HttpStatusCode.OK, Done) };
        var slots = Setup(receiver);
        slots.RefreshRequested += () => slots.SyncGateway([(Endpoint(), 1)],
            Snapshot(Device(1, "a")) with { Started = DateTimeOffset.UtcNow.AddMilliseconds(1) });
        var lease = slots.AcquireTurnLease("a", 0);
        MigratingTurnClient NewTurn() => new(slots, lease, () => new[] { "a" }, 0, "agent")
            { RetryPolicy = new(RetryModes.Bounded, 1, 80, 80, 1) };
        try
        {
            var client = NewTurn();
            var before = System.Diagnostics.Stopwatch.StartNew();
            var attempts = new List<(string Server, string Model, TimeSpan Wait, TimeSpan Delay)>();
            var observed = Request with { ReportDispatch = (server, model, wait, delay) =>
                attempts.Add((server, model, wait, delay)) };
            await foreach (var _ in client.StreamAsync(observed)) { }
            var elapsed = before.ElapsedMilliseconds;
            Assert.Equal(2, attempts.Count);
            Assert.All(attempts, attempt =>
            {
                Assert.Equal(("a", "a"), (attempt.Server, attempt.Model));
                Assert.True(attempt.Wait >= TimeSpan.Zero);
            });
            Assert.Equal(TimeSpan.Zero, attempts[0].Delay);
            Assert.True(attempts[1].Delay.TotalMilliseconds >= 60);
            await Assert.ThrowsAsync<SlotRejectedException>(() => Drain(client));
            Assert.Equal(3, receiver.Paths.Count);
            Assert.True(elapsed >= 60, "409 must apply the turn backoff");
            await Drain(NewTurn());
            Assert.Equal(5, receiver.Paths.Count);
        }
        finally { lease.Release(); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RetryAfterLongerThanAdmissionTimeoutCannotCauseAnotherPost(bool hold)
    {
        var receiver = new Receiver { Reply = _ => Response(HttpStatusCode.Conflict, Busy, 60) };
        var slots = Setup(receiver);
        slots.SlotWaitTimeout = TimeSpan.FromMilliseconds(100);
        slots.RefreshRequested += () => slots.SyncGateway([(Endpoint(), 1)],
            Snapshot(Device(1, "a")) with { Started = DateTimeOffset.UtcNow.AddMilliseconds(1) });
        var lease = hold ? slots.AcquireTurnLease("a", 0) : null;
        try
        {
            await Assert.ThrowsAsync<SlotRejectedException>(() => Drain(lease?.Client ?? slots.Resolve("a")));
            Assert.Single(receiver.Paths);
            Assert.Equal(EndpointState.Up, slots.GetState("a"));
        }
        finally { lease?.Release(); }
    }

    [Fact]
    public async Task MonitoredCapacityCountsSharedDevicesAndShowsStaleAsUnknown()
    {
        var slots = Setup(new Receiver());
        var shared = Device(1, "a", "b") with { Available = false };
        slots.SyncGateway([(Endpoint(), 0), (Endpoint("b"), 0), (Endpoint("c"), 1)],
            Snapshot(shared, Device(2, "c")));
        Assert.Equal((1, 2), slots.GatewayAvailability());
        Assert.Equal((0, 1), slots.GatewayAvailability("b"));
        Assert.Equal((1, 1), slots.GatewayAvailability("c"));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var wait = Drain(slots.Resolve("b", 1, "agent"), cts.Token);
        try
        {
            slots.InvalidateGateway();
            Assert.Empty(slots.RoutedEndpoints);
            Assert.Null(slots.GatewayAvailability());
            Assert.Null(slots.GatewayAvailability("b"));
            Assert.Equal(1, slots.MonitoredEndpoints.Sum(e => slots.WaitingFor(e.Id)));
        }
        finally
        {
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait);
        }
    }

    [Fact]
    public async Task RefusalIsPreservedIfReplacementPollNeverArrives()
    {
        var receiver = new Receiver { Reply = _ => Response(HttpStatusCode.Conflict, Busy) };
        var slots = Setup(receiver);
        slots.SlotWaitTimeout = TimeSpan.FromMilliseconds(350);
        await Assert.ThrowsAsync<SlotRejectedException>(() => Drain(slots.Resolve("a")));
        Assert.Single(receiver.Paths);
        Assert.Equal(0, slots.GetGate("a")!.Active);
    }

    [Fact]
    public async Task ConflictReleasesPerStreamAdmissionBeforeBackoff()
    {
        var receiver = new Receiver { Reply = n => n == 1
            ? Response(HttpStatusCode.Conflict, Busy, 60) : Response(HttpStatusCode.OK, Done) };
        var slots = Setup(receiver);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var waiting = Drain(slots.Resolve("a", -1, "low"), cts.Token);
        try
        {
            Assert.Single(receiver.Paths);
            Assert.Empty(slots.Usage.List());
            Assert.Equal(0, slots.GetGate("a")!.Active);
            slots.SyncGateway([(Endpoint(), 1)],
                Snapshot(Device(1, "a")) with { Started = DateTimeOffset.UtcNow.AddMilliseconds(1) });
            await Drain(slots.Resolve("a", 9, "high"), cts.Token);
            Assert.Equal(2, receiver.Paths.Count);
            Assert.False(waiting.IsCompleted);
        }
        finally
        {
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        }
        Assert.Equal(0, slots.GetGate("a")!.Active);
    }

    [Fact]
    public async Task BrokenPinUsesFreeCompatibleFallbackForTheWholeTurn()
    {
        var receiver = new Receiver { Reply = _ => Response(HttpStatusCode.OK, Done) };
        var slots = Setup(receiver);
        slots.SlotWaitTimeout = TimeSpan.FromMilliseconds(200);
        slots.SyncGateway([(Endpoint(), 0), (Endpoint("b"), 0), (Endpoint("c"), 1)],
            Snapshot(Device(1, "a", "b") with { Available = false }, Device(2, "c")));
        foreach (var e in slots.Endpoints.Where(e => e.Id != "a"))
            slots.ModelProfiles.Save(e, new() { SubstitutionGroup = "fast" });
        Assert.Equal("b", slots.ResolveEndpoint("b").Id);
        for (var n = 0; n < slots.FailureThreshold; n++) slots.ReportFailure("a");
        var lease = slots.AcquireTurnLease("a", 0, requirements: new(1, 512, false, false));
        var client = new MigratingTurnClient(slots, lease, () => new[] { "a" }, 0, "agent");
        try
        {
            Assert.Equal("c", lease.ServerId);
            await Drain(client);
            await Drain(client);
            Assert.All(receiver.Paths, p => Assert.Contains("/p/c/", p));
        }
        finally { client.CurrentLease.Release(); }
    }

    [Fact]
    public async Task SupervisorRoutesUsingTheAdvertisedMcpSearchTools()
    {
        var receiver = new Receiver { Reply = _ => ReplyText("ok") };
        var slots = Setup(receiver);
        slots.SlotWaitTimeout = TimeSpan.FromMilliseconds(200);
        slots.SyncGateway([(Endpoint(), 0), (Endpoint("b"), 1)],
            Snapshot(Device(1, "a") with { Available = false }, Device(2, "b")));
        Group(slots);
        await using var manager = new McpServerManager(new McpOptions());
        var registry = new InMemoryToolRegistry();
        foreach (var name in new[] { "one", "two" })
            registry.Register(new McpTool("lab_" + name, new(name, new string('x', 32000), null), "lab", manager));
        var root = Directory.CreateTempSubdirectory("shoggoth-supervisor");
        try
        {
            var store = new JsonFileStore(root.FullName);
            var events = new FileEventLog(store);
            var supervisor = new AgentSupervisor(registry, events, new KanbanService(new JsonTaskBoard(store), events), slots);
            supervisor.RegisterProfile(new AgentProfile { Id = "worker", Name = "Worker", McpSearchThreshold = 2 });
            var agent = supervisor.Spawn("worker", "Worker");
            supervisor.Send(agent, "hello", wake: false);
            var outcome = await supervisor.RunTurnAsync(agent);
            Assert.Null(outcome.Error);
            Assert.Contains("/p/b/", Assert.Single(receiver.Paths));
            Assert.Contains("mcp_tool_search", Assert.Single(receiver.Bodies));
            Assert.DoesNotContain(new string('x', 32000), receiver.Bodies[0]);
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task QueueCountsOnlyEarlierWaitersWithOverlappingDevices()
    {
        var slots = Setup(new Receiver());
        slots.SyncGateway([(Endpoint(), 0), (Endpoint("b"), 0), (Endpoint("c"), 0)],
            Snapshot(Device(1, "a") with { Available = false }, Device(2, "b", "c") with { Available = false }));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var request = Request with { MaxTokens = 1024 };
        var pending = new[] { "a", "b", "c" }.Select(m => Drain(slots.Resolve(m, 1, m), cts.Token, request)).ToArray();
        try
        {
            Assert.Equal(1, slots.QueueFor("b")?.Position);
            Assert.Equal(2, slots.QueueFor("c")?.Position);
            slots.ModelProfiles.Save(slots.Endpoints.Single(e => e.Id == "b"), new() { ContextLimit = 512 });
            Assert.Equal(1, slots.QueueFor("c")?.Position);
            Assert.Null(slots.QueueFor("b"));
        }
        finally
        {
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Task.WhenAll(pending));
        }
    }

    [Fact]
    public async Task SaturatedDirectSkipsBusyGatewayForFreeDirect()
    {
        var slots = Setup(new Receiver());
        slots.SyncGateway([(Endpoint(), 0)], Snapshot(Device(1, "a") with { Available = false }));
        slots.AddEndpoint(new() { Id = "direct", MaxParallel = 1, BaseUrl = "http://direct" });
        slots.AddEndpoint(new() { Id = "spare", BaseUrl = "http://spare" });
        var gate = slots.GetGate("direct")!;
        await gate.AcquireAsync(1);
        try { Assert.Equal("spare", slots.ResolveEndpoint(null).Id); }
        finally { gate.Release(); }
    }

    [Theory]
    [InlineData(true, "slot_busy")]
    [InlineData(false, "slot_changed")]
    public async Task OnlyConfirmedConflictWaitsForANewPoll(bool hold, string code)
    {
        var receiver = new Receiver { Reply = n => n == 1
            ? Response(HttpStatusCode.Conflict, Busy.Replace("slot_busy", code))
            : Response(HttpStatusCode.OK, Done) };
        var slots = Setup(receiver);
        var old = Snapshot(Device(1, "a"));
        var refresh = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        slots.RefreshRequested += () => refresh.TrySetResult();
        var lease = hold ? slots.AcquireTurnLease("a", 0) : null;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var job = Drain(lease?.Client ?? slots.Resolve("a"), cts.Token);
        await refresh.Task.WaitAsync(cts.Token);
        slots.SyncGateway([(Endpoint(), 1)], old with { Received = DateTimeOffset.UtcNow });
        Assert.False(job.IsCompleted);
        Assert.Single(receiver.Paths);
        await Task.Delay(5, cts.Token);
        slots.SyncGateway([(Endpoint(), 1)], Snapshot(Device(2, "a") with { Generation = new string('d', 32) }));
        await job;
        lease?.Release();
        Assert.Equal([new string('b', 32), new string('d', 32)], receiver.Generations);
        Assert.Contains("000000000002", receiver.Paths.Last());
        Assert.Equal(EndpointState.Up, slots.GetState("a"));
        Assert.Equal(0, slots.GetGate("a")!.Active);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RetryAfterCanBeCancelledBeforeAnyNewPost(bool hold)
    {
        var receiver = new Receiver { Reply = _ => Response(HttpStatusCode.Conflict, Busy, 60) };
        var slots = Setup(receiver);
        var lease = hold ? slots.AcquireTurnLease("a", 0) : null;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var job = Drain(lease?.Client ?? slots.Resolve("a"), cts.Token);
        Assert.Single(receiver.Paths);
        slots.SyncGateway([(Endpoint(), 1)], Snapshot(Device(2, "a")));
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => job);
        lease?.Release();
        Assert.Single(receiver.Paths);
        Assert.Equal(0, slots.GetGate("a")!.Active);
    }

    [Theory]
    [InlineData(429, "all_slots_busy")]
    [InlineData(429, "engine_busy")]
    [InlineData(429, "обычный отказ")]
    [InlineData(409, "slot_busy")]
    [InlineData(409, "{\"accepted\":false,\"error\":{\"message\":\"engine_busy\"}}")]
    [InlineData(409, "{\"accepted\":true,\"error\":{\"message\":\"slot_busy\"}}")]
    [InlineData(200, "data: {\"error\":{\"message\":\"slot_busy\"}}\n\n")]
    public async Task AmbiguousHttpAndSseNeverReplay(int status, string body)
    {
        foreach (var hold in new[] { true, false })
        {
            var receiver = new Receiver { Reply = _ => Response((HttpStatusCode)status, body) };
            var slots = Setup(receiver);
            var lease = hold ? slots.AcquireTurnLease("a", 0) : null;
            await Assert.ThrowsAsync<UnknownGenerationException>(() => Drain(lease?.Client ?? slots.Resolve("a")));
            lease?.Release();
            Assert.Single(receiver.Paths);
            Assert.Equal(0, slots.GetGate("a")!.Active);
        }
    }

    private static void Group(SlotManager slots)
    {
        foreach (var e in slots.Endpoints)
            slots.ModelProfiles.Save(e, new ModelProfile { SubstitutionGroup = "fast" });
    }

    [Theory]
    [InlineData("high", "none", "none", "a")]
    [InlineData("high", "low", "low", "a")]
    [InlineData("none", "none", "high", "a")]
    [InlineData("none", "none", "none", "b")]
    [InlineData("high", "high", "high", "b")]
    public void AlternateMustPreserveEffectiveEffort(string baseline, string alternate, string supported, string expected)
    {
        var slots = Setup(new Receiver());
        var b = Endpoint("b");
        slots.SyncGateway([(Endpoint(), 0), (b, 1)], Snapshot(Device(1, "a") with { Available = false },
            Device(2, "b") with { Models = new Dictionary<string, DeviceModel>
                { ["b"] = new(16384, MaxOutput: 8192, Reasoning: true, Efforts: [supported]) } }));
        foreach (var e in slots.Endpoints)
            slots.ModelProfiles.Save(e, new() { SubstitutionGroup = "fast",
                ReasoningEffort = e.Id == "a" ? baseline : alternate });
        var lease = slots.AcquireTurnLease(null, 0, requirements: new(100, 512, false, false));
        try { Assert.Equal(expected, lease.ServerId); }
        finally { lease.Release(); }
    }

    [Theory]
    [InlineData("reserve")]
    [InlineData("profile")]
    [InlineData("device")]
    [InlineData("output")]
    public async Task PinnedFinalRequestRespectsAllActiveLimits(string limit)
    {
        var receiver = new Receiver { Reply = _ => Response(HttpStatusCode.OK, Done) };
        var slots = Setup(receiver);
        var endpoint = slots.Endpoints.Single();
        if (limit == "profile") slots.ModelProfiles.Save(endpoint, new() { ContextLimit = 1024 });
        if (limit == "output") endpoint.OutputLimit = 128;
        if (limit == "device") slots.SyncGateway([(Endpoint(), 1)],
            Snapshot(Device(1, "a") with { Models = new Dictionary<string, DeviceModel> { ["a"] = new(1024) } }));
        var lease = slots.AcquireTurnLease("a", 0,
            requirements: new(1, 512, false, false, Reserve: limit == "reserve" ? 15000 : 0));
        try
        {
            var request = Request with { Messages = [new() { Role = ChatRole.User, Content = new string('x', 4000) }] };
            await Assert.ThrowsAnyAsync<InvalidOperationException>(async () =>
            {
                await foreach (var _ in lease.Client.StreamAsync(request)) { }
            });
            Assert.Empty(receiver.Paths);
            Assert.False(lease.IsHeld);
        }
        finally { lease.Release(); }
    }

    [Fact]
    public async Task ActualImageCostChoosesLargerDevice()
    {
        var receiver = new Receiver { Reply = _ => Response(HttpStatusCode.OK, Done) };
        var slots = new SlotManager([], e => new OpenAiLlmClient(e.BaseUrl, receiver,
            gateway: true, attachmentResolver: _ => [1,2,3]));
        GatewayDevice Vision(int id, int context) => Device(id, "a") with { ImageTransport = true,
            Models = new Dictionary<string, DeviceModel> { ["a"] = new(context, Vision: true) } };
        slots.SyncGateway([(Endpoint(count: 2), 2)], Snapshot(Vision(1, 2048), Vision(2, 16384)));
        var request = Request with { Messages = [new() { Role = ChatRole.User,
            Attachments = [new() { Path = "img", Mime = "image/png" }] }] };
        var needs = TurnRequirements.From(request.Messages, [], 512, null, false, imageEstimate: 4096);
        var lease = slots.AcquireTurnLease("a", 0, requirements: needs);
        try
        {
            await foreach (var _ in lease.Client.StreamAsync(request)) { }
            Assert.Contains("000000000002", Assert.Single(receiver.Paths));
            Assert.Contains("data:image/png", Assert.Single(receiver.Bodies));
        }
        finally { lease.Release(); }
    }

    [Fact]
    public void PreferenceSkipsIncompatibleButKeepsOrder()
    {
        var receiver = new Receiver { Reply = _ => Response(HttpStatusCode.OK, Done) };
        var slots = new SlotManager([], e => new OpenAiLlmClient(e.BaseUrl, receiver, gateway: true));
        GatewayDevice Dev(int id, string model, bool vision) => Device(id, model) with
        {
            ImageTransport = vision,
            Models = new Dictionary<string, DeviceModel>
            {
                [model] = new DeviceModel(16384, Tools: true, Vision: vision, MaxOutput: 8192),
            },
        };
        var imageReqs = TurnRequirements.From(
            [new() { Role = ChatRole.User, Attachments = [new() { Path = "img", Mime = "image/png" }] }],
            [], 512, null, false, imageEstimate: 4096);

        // A (модель "a") — только устройства БЕЗ зрения; у B устройство со зрением.
        // Запрос с картинкой: A несовместим (Skip) → берём B.
        slots.SyncGateway([(Endpoint("a"), 1), (Endpoint("b"), 1)],
            Snapshot(Dev(1, "a", vision: false), Dev(2, "b", vision: true)));
        Assert.Equal("b", slots.TryResolveFromPreference(["a", "b"], imageReqs)?.Id);

        // У A тоже есть зрение → порядок свят: берём A (не перескакиваем на B).
        slots.SyncGateway([(Endpoint("a"), 1), (Endpoint("b"), 1)],
            Snapshot(Dev(1, "a", vision: true), Dev(2, "b", vision: true)));
        Assert.Equal("a", slots.TryResolveFromPreference(["a", "b"], imageReqs)?.Id);
    }

    [Fact]
    public void CandidatePreviewRespectsDisabledServersWithoutLosingTheirPosition()
    {
        var slots = new SlotManager([new ServerEndpoint { Id = "a", BaseUrl = "http://a/v1" },
            new ServerEndpoint { Id = "b", BaseUrl = "http://b/v1" }], _ => throw new InvalidOperationException("preview only"));
        var options = new ServerPreferenceOptions { AllowedEndpoints = ["gone", "b", "b"], SoftGlobal = true };
        slots.SetEnabled("b", false);
        Assert.Empty(slots.CandidateIds(options.Resolve()));
        Assert.Null(slots.TryResolveFromPreference(options.AllowedEndpoints));
        options.AllowAutoSelection = true;
        Assert.Equal(["a"], slots.CandidateIds(options.Resolve()));
        slots.SetEnabled("b", true);
        Assert.Equal(["b", "a"], slots.CandidateIds(options.Resolve()));
        Assert.Equal(["gone", "b", "b"], options.AllowedEndpoints);
    }

    [Fact]
    public void SoftExpansionRequiresPermissionForBusyAndUnavailableGateways()
    {
        var direct = new ServerEndpoint { Id = "c", BaseUrl = "http://direct/v1" };
        var slots = new SlotManager([direct], _ => throw new InvalidOperationException("preview only"), failureThreshold: 1);
        slots.SyncGateway([(Endpoint("b"), 0), (Endpoint("a"), 0)],
            Snapshot(Device(1, "a") with { Available = false }, Device(2, "b") with { Available = false }));
        var options = new ServerPreferenceOptions { AllowedEndpoints = ["b", "a"], SoftGlobal = true };
        string? Pick(bool skipBusy)
        {
            var selection = options.Resolve();
            return slots.TryResolveFromPreference(selection.Listed, skipBusy: skipBusy, soft: selection.ExpandList)?.Id;
        }

        Assert.Equal("b", Pick(false));
        Assert.Null(Pick(true));
        Assert.Equal(["b", "a"], slots.CandidateIds(options.Resolve()));
        options.AllowAutoSelection = true;
        Assert.Equal(["b", "a", "c"], slots.CandidateIds(options.Resolve()));
        Assert.Equal("c", Pick(true));
        options.SoftGlobal = false;
        Assert.Null(Pick(true));
        slots.ReportFailure("b");
        Assert.Equal("a", Pick(false));
        slots.ReportFailure("a");
        Assert.Null(Pick(false));
        options.SoftGlobal = true;
        Assert.Equal("c", Pick(false));
        options.AllowAutoSelection = false;
        Assert.Null(Pick(false));
    }

    [Fact]
    public async Task AddressedRetry_ReportsTheActualReplacementDevice()
    {
        var receiver = new Receiver { Reply = n => n == 1
            ? Response(HttpStatusCode.Conflict, Busy) : Response(HttpStatusCode.OK, Done) };
        var slots = Setup(receiver);
        var options = new ServerPreferenceOptions { AllowedEndpoints = ["a"] };
        slots.RefreshRequested += () => slots.SyncGateway([(Endpoint(), 1)],
            Snapshot(Device(2, "a")) with { Started = DateTimeOffset.UtcNow.AddMilliseconds(1) });
        var routes = new List<string>();
        var lease = slots.AcquireTurnLeaseFromPreference(options.AllowedEndpoints, 0);
        var turn = new MigratingTurnClient(slots, lease, () => options.Resolve(), 0, "agent")
            { ReportRoute = routes.Add, RetryPolicy = new(RetryModes.Bounded, 1, 10, 10, 1) };
        try
        {
            await Drain(turn);
            Assert.Equal(2, routes.Count);
            Assert.Equal(2, receiver.Paths.Count);
            for (var i = 0; i < routes.Count; i++)
            {
                var slotId = (i + 1).ToString("x12");
                Assert.Contains(slotId, routes[i]);
                Assert.Equal($"/p/a/v1/slots/{slotId}/chat/completions", receiver.Paths[i]);
            }
        }
        finally { turn.CurrentLease.Release(); }
    }

    [Fact]
    public async Task PermissionRevokedAfterRejectedDispatch_PreventsSecondPost()
    {
        var receiver = new Receiver { Reply = _ => Response(HttpStatusCode.Conflict, Busy) };
        var slots = Setup(receiver);
        var options = new ServerPreferenceOptions { AllowAutoSelection = true };
        slots.RefreshRequested += () =>
        {
            options.AllowAutoSelection = false;
            slots.SyncGateway([(Endpoint(), 1)],
                Snapshot(Device(2, "a")) with { Started = DateTimeOffset.UtcNow.AddMilliseconds(1) });
        };
        var lease = slots.AcquireTurnLeaseFromPreference(null, 0);
        var turn = new MigratingTurnClient(slots, lease, () => options.Resolve(), 0, "agent")
            { RetryPolicy = new(RetryModes.Bounded, 1, 10, 10, 1) };
        try
        {
            await Assert.ThrowsAsync<ServerListUnavailableException>(() => Drain(turn));
            Assert.Equal(["/p/a/v1/slots/000000000001/chat/completions"], receiver.Paths);
        }
        finally { turn.CurrentLease.Release(); }
        Assert.Equal(0, slots.GetGate("a")!.Active);
    }

    [Fact]
    public async Task SoftFallbackCannotKeepUnlistedLeaseWhenAutoIsDisabled()
    {
        var receiver = new Receiver { Reply = _ => Response(HttpStatusCode.OK, Done) };
        var slots = Setup(receiver);
        var options = new ServerPreferenceOptions { AllowAutoSelection = true, SoftGlobal = true, AllowedEndpoints = ["b"] };
        var lease = slots.AcquireTurnLeaseFromPreference(options.AllowedEndpoints, 0, soft: true);
        var routes = new List<string>();
        var turn = new MigratingTurnClient(slots, lease, () => options.Resolve(), 0, "agent") { ReportRoute = routes.Add };
        try
        {
            await Drain(turn);
            Assert.Contains("000000000001", Assert.Single(routes));
            options.AllowAutoSelection = false;
            await Assert.ThrowsAsync<ServerListUnavailableException>(() => Drain(turn));
            options.AllowedEndpoints.Clear();
            await Assert.ThrowsAsync<InvalidOperationException>(() => Drain(turn));
            Assert.Single(receiver.Paths);
        }
        finally { turn.CurrentLease.Release(); }
        Assert.Equal(0, slots.GetGate("a")!.Active);
    }

    [Fact]
    public void PreferenceRespectsOwnerDevicePool()
    {
        var receiver = new Receiver { Reply = _ => Response(HttpStatusCode.OK, Done) };
        var slots = new SlotManager([], e => new OpenAiLlmClient(e.BaseUrl, receiver, gateway: true));
        GatewayDevice Dev(int id, string owner, bool vision) => Device(id, "a") with
        {
            Owner = owner,
            ImageTransport = vision,
            Models = new Dictionary<string, DeviceModel>
            {
                ["a"] = new DeviceModel(16384, Tools: true, Vision: vision, MaxOutput: 8192),
            },
        };
        ServerEndpoint OwnerEndpoint(string id, string owner) => new()
        {
            Id = id, Model = "a", BaseUrl = $"https://gateway.invalid/p/{id}/v1",
            GatewayManaged = true, ExactRouting = true, MaxParallel = 1, ContextLimit = 16384,
            GatewayOwner = owner,
        };
        var imageReqs = TurnRequirements.From(
            [new() { Role = ChatRole.User, Attachments = [new() { Path = "img", Mime = "image/png" }] }],
            [], 512, null, false, imageEstimate: 4096);

        // «a» — устройства владельца jev (БЕЗ зрения); «b» — устройства sos (со зрением).
        // Запрос с картинкой: jev не обслужит ход (Skip), хотя у sos есть устройство
        // со зрением — чужой пул устройств не помогает выбору endpoint'а.
        slots.SyncGateway([(OwnerEndpoint("a", "jev"), 1), (OwnerEndpoint("b", "sos"), 1)],
            Snapshot(Dev(1, "jev", vision: false), Dev(2, "sos", vision: true)));
        Assert.Equal("b", slots.TryResolveFromPreference(["a", "b"], imageReqs)?.Id);
    }

    [Fact]
    public async Task FirstWithoutCompactionPrefersServerThatFitsWhole()
    {
        var receiver = new Receiver { Reply = _ => Response(HttpStatusCode.OK, Done) };
        var slots = new SlotManager([], e => new OpenAiLlmClient(e.BaseUrl, receiver, gateway: true));
        GatewayDevice Dev(int id, string model, int context) => Device(id, model) with
        {
            Models = new Dictionary<string, DeviceModel> { [model] = new DeviceModel(context, Tools: true, MaxOutput: 8192) },
        };
        // «a» — маленькое окно (ход влезет только со сжатием); «b» — большое (влезет целиком).
        slots.SyncGateway([(Endpoint("a"), 1), (Endpoint("b"), 1), (Endpoint("c"), 1)],
            Snapshot(Dev(1, "a", 2048), Dev(2, "b", 16384), Device(3, "c")));
        // CompactedPrompt=1000 — после сжатия хвост+сводка влезают в окно «a» (2048).
        var reqs = new TurnRequirements(4000, 512, false, false) with { CompactedPrompt = 1000 };

        // Строгий порядок (дефолт): «a» первый, обслужит со сжатием → берём «a».
        Assert.Equal("a", slots.TryResolveFromPreference(["a", "b"], reqs)?.Id);
        // Сначала без сжатия: «a» требует сжатия, «b» влезет целиком → берём «b».
        Assert.Equal("b", slots.TryResolveFromPreference(["a", "b"], reqs,
            SlotManager.CompactionStrategy.FirstWithoutCompaction)?.Id);
        await AssertTurnStaysOnB(slots, receiver, reqs, SlotManager.CompactionStrategy.FirstWithoutCompaction);
    }

    [Fact]
    public async Task SkipBusyToggleMovesPastOccupiedServer()
    {
        var receiver = new Receiver { Reply = _ => Response(HttpStatusCode.OK, Done) };
        var slots = new SlotManager([], e => new OpenAiLlmClient(e.BaseUrl, receiver, gateway: true));
        GatewayDevice Dev(int id, string model, bool available) => Device(id, model) with
        {
            Available = available,
            Models = new Dictionary<string, DeviceModel> { [model] = new DeviceModel(16384, Tools: true, MaxOutput: 8192) },
        };
        // «a» совместим, но устройство недоступно (занято); «b» свободен.
        slots.SyncGateway([(Endpoint("a"), 1), (Endpoint("b"), 1), (Endpoint("c"), 1)],
            Snapshot(Dev(1, "a", available: false), Dev(2, "b", available: true), Device(3, "c")));
        var reqs = new TurnRequirements(512, 512, false, false);

        // По умолчанию: «a» первый и совместим — ждём на нём (порядок свят).
        Assert.Equal("a", slots.TryResolveFromPreference(["a", "b"], reqs)?.Id);
        // «Пропускать занятые»: a → Skip, берём свободный b.
        Assert.Equal("b", slots.TryResolveFromPreference(["a", "b"], reqs, skipBusy: true)?.Id);
        await AssertTurnStaysOnB(slots, receiver, reqs, skipBusy: true);
    }

    private static async Task AssertTurnStaysOnB(SlotManager slots, Receiver receiver, TurnRequirements reqs,
        SlotManager.CompactionStrategy strategy = SlotManager.CompactionStrategy.CompressOnFirstMatch, bool skipBusy = false)
    {
        slots.SlotWaitTimeout = TimeSpan.FromMilliseconds(300);
        // Своя бронь на «b» не должна увести ход на свободный «c».
        IReadOnlyList<string> preference = ["a", "b", "c"];
        var lease = slots.AcquireTurnLeaseFromPreference(preference, 0, "agent", reqs, strategy, skipBusy);
        var turn = new MigratingTurnClient(slots, lease, () => preference, 0, "agent");
        try
        {
            Assert.Equal("b", lease.ServerId);
            var request = Request with { Messages = [new() { Role = ChatRole.User, Content = new string('x', reqs.Prompt * 4) }] };
            await Drain(turn, request: request);
            Assert.True(lease.IsHeld);
            await Drain(turn);
            Assert.Equal(2, receiver.Paths.Count);
            Assert.All(receiver.Paths, p => Assert.Equal("/p/b/v1/slots/000000000002/chat/completions", p));
            Assert.All(receiver.Bodies, body => Assert.Contains("\"model\":\"b\"", body));
        }
        finally { turn.CurrentLease.Release(); }
        Assert.All(slots.Endpoints, endpoint => Assert.Equal(0, slots.GetGate(endpoint.Id)!.Active));
    }

    [Fact]
    public async Task HeldAdmissionDoesNotHideBusyDeviceAfterSwitchFromAuto()
    {
        var receiver = new Receiver { Reply = _ => Response(HttpStatusCode.OK, Done) };
        var slots = Setup(receiver);
        slots.SlotWaitTimeout = TimeSpan.FromMilliseconds(300);
        var primary = Endpoint("primary");
        slots.SyncGateway([(primary, 0), (Endpoint(), 1)],
            Snapshot(Device(3, "primary") with { Available = false }, Device(1, "a")));
        Group(slots);
        IReadOnlyList<string>? preference = null;
        var lease = slots.AcquireTurnLeaseFromPreference(preference, 0, requirements: new(1, 512, false, false), skipBusy: true);
        var turn = new MigratingTurnClient(slots, lease, () => preference, 0, null);
        try
        {
            await Drain(turn);
            // Явно выбранная «a» больше не подмена AUTO и допускает неизвестный лимит ответа.
            preference = ["a", "b"];
            slots.SyncGateway([(Endpoint(), 1)], Snapshot(Device(1, "a") with
            {
                Models = new Dictionary<string, DeviceModel> { ["a"] = new(16384) },
            }));
            await Drain(turn);
            // Между шагами локальный слот удерживается, но устройство занял другой запрос.
            slots.SyncGateway([(Endpoint(), 0), (Endpoint("b"), 1)],
                Snapshot(Device(1, "a") with { Available = false }, Device(2, "b")));
            await Drain(turn);
            Assert.False(lease.IsHeld);
            // После обновления ключа меняется клиент, но допуск по-прежнему наш.
            var updated = Endpoint("b");
            updated.ApiKey = "rotated";
            slots.SyncGateway([(Endpoint(), 0), (updated, 1)],
                Snapshot(Device(1, "a") with { Available = false }, Device(2, "b")));
            await Drain(turn);
            Assert.Same(updated, turn.CurrentLease.Endpoint);
            Assert.Equal(["a", "a", "b", "b"], receiver.Paths.Select(p => p.Split('/')[2]));
        }
        finally { turn.CurrentLease.Release(); }
        Assert.Equal(0, slots.GetGate("b")!.Active);
    }

    [Theory]
    [InlineData("a")] // занят
    [InlineData("b")] // только со сжатием
    public async Task LeaseRetryKeepsTurnSettingsButFollowsUpdatedPreference(string preferred)
    {
        var receiver = new Receiver { Reply = _ => ReplyText("ok") };
        var slots = Setup(receiver);
        slots.SlotWaitTimeout = TimeSpan.FromSeconds(2);
        var b = Endpoint("b");
        b.ContextLimit = 5600;
        slots.SyncGateway([(Endpoint(), 1), (b, 1), (Endpoint("c"), 1)],
            Snapshot(Device(1, "a"), Device(2, "b"), Device(3, "c")));
        var gate = slots.GetGate("a")!;
        await gate.AcquireAsync(0);
        slots.QueueChanged += () => { if (slots.WaitingFor("a") > 0) gate.Release(); };
        var root = Directory.CreateTempSubdirectory("shoggoth-supervisor");
        try
        {
            var options = new HostRuntimeOptions { RetryMaxAttempts = 1, RetryBackoffBaseMs = 1,
                SkipBusyServers = true, CompactionStrategy = CompactionStrategies.FirstWithoutCompaction };
            var supervisor = Supervisor(root.FullName, slots, options);
            var agent = supervisor.Spawn("worker", "Worker", serverPreference: ["a"]);
            var session = supervisor.GetSession(agent);
            session.Conversation.Add(new() { Role = ChatRole.User, Content = new string('x', 2600) });
            supervisor.SessionsChanged += () =>
            {
                if (!session.WaitingForSlot || !options.SkipBusyServers) return;
                options.SkipBusyServers = false;
                options.CompactionStrategy = CompactionStrategies.CompressOnFirstMatch;
                supervisor.SetServerPreference(agent, [preferred, "c"]);
            };
            foreach (var server in new[] { "c", preferred })
            {
                var before = receiver.Paths.Count;
                supervisor.Send(agent, "hello", wake: false);
                Assert.Null((await supervisor.RunTurnAsync(agent)).Error);
                var sent = receiver.Paths.Skip(before);
                Assert.NotEmpty(sent);
                Assert.All(sent, path => Assert.Contains($"/p/{server}/", path));
            }
        }
        finally { if (gate.Active > 0) gate.Release(); root.Delete(true); }
    }

    [Fact]
    public async Task WarmTurnUsesUpdatedSkipBusyWithoutReplacingItsOwnLease()
    {
        var receiver = new Receiver { Reply = _ => ReplyText("ok") };
        var slots = Setup(receiver);
        slots.SlotWaitTimeout = TimeSpan.FromMilliseconds(300);
        slots.SyncGateway([(Endpoint(), 0), (Endpoint("b"), 1)],
            Snapshot(Device(1, "a") with { Available = false }, Device(2, "b")));
        var root = Directory.CreateTempSubdirectory("shoggoth-supervisor");
        try
        {
            var options = new HostRuntimeOptions { RetryMode = RetryModes.FailFast };
            var supervisor = Supervisor(root.FullName, slots, options);
            supervisor.RegisterProfile(new AgentProfile { Id = "director", Name = "Director" });
            var agent = supervisor.Spawn("worker", "Worker", spawnedBy: supervisor.Spawn("director", "Director"),
                serverPreference: ["b"]);
            supervisor.SetFinalAnswerToUser(agent, true);
            supervisor.Send(agent, "first", wake: false);
            Assert.Null((await supervisor.RunTurnAsync(agent)).Error);
            var session = supervisor.GetSession(agent);
            var warm = Assert.IsType<SlotManager.TurnSlotLease>(session.HeldSlotLease);
            options.SkipBusyServers = true;
            supervisor.SetServerPreference(agent, ["a", "b"]);
            supervisor.Send(agent, "second", wake: false);
            Assert.Null((await supervisor.RunTurnAsync(agent)).Error);
            Assert.Same(warm, session.HeldSlotLease);
            Assert.Equal(["b", "b"], receiver.Paths.Select(p => p.Split('/')[2]));
            await supervisor.Kill(agent);
            Assert.False(warm.IsHeld);
        }
        finally { root.Delete(true); }
    }

    private static HttpResponseMessage ReplyText(string text) => Response(HttpStatusCode.OK,
        "data: " + JsonSerializer.Serialize(new
        {
            choices = new[] { new { delta = new { content = text }, finish_reason = "stop" } }
        }) + "\n\n" + Done);

    [Theory]
    [InlineData("group")]
    [InlineData("context")]
    [InlineData("pin")]
    [InlineData("warm")]
    public async Task WarmReplacementValidatedAgainstNextTurn(string change)
    {
        var receiver = new Receiver { Reply = _ => ReplyText("ok") };
        var slots = Setup(receiver);
        var b = Endpoint("b");
        slots.SyncGateway([(Endpoint(), 0), (b, 1)],
            Snapshot(Device(1, "a") with { Available = false }, Device(2, "b")));
        Group(slots);
        var warm = slots.AcquireTurnLease(null, 0);
        Assert.Equal("b", warm.ServerId);
        var root = Directory.CreateTempSubdirectory("shoggoth-supervisor");
        try
        {
            var supervisor = Supervisor(root.FullName, slots);
            var agent = supervisor.Spawn("worker", "Worker", serverPreference: change == "pin" ? new[] { "b" } : null);
            var session = supervisor.GetSession(agent);
            await Drain(warm.Client);
            session.HeldSlotLease = warm;
            slots.SyncGateway([(Endpoint(), 1), (b, 1)], Snapshot(Device(1, "a"), Device(2, "b")));
            if (change is "group" or "pin") slots.ModelProfiles.Save(b, null);
            if (change == "context") slots.ModelProfiles.Save(b,
                new() { SubstitutionGroup = "fast", ContextLimit = 4700 });
            supervisor.Send(agent, "hello", wake: false);
            var outcome = await supervisor.RunTurnAsync(agent);
            Assert.Null(outcome.Error);
            Assert.Contains(change is "warm" or "pin" ? "/p/b/" : "/p/a/", receiver.Paths.Last());
        }
        finally { warm.Release(); root.Delete(true); }
    }

    [Fact]
    public async Task UncertainAutoCompactionPreservesSuccessfulAnswer()
    {
        var receiver = new Receiver { Reply = n => n == 1 ? ReplyText(new string('x', 1600))
            : Response(HttpStatusCode.OK, "") };
        var slots = Setup(receiver);
        // +254: собранный промпт на ход включает индекс полок (~1020 символов),
        // бюджет считается по нему (SHELF_PROMPT), а не по запечённому «test».
        slots.ModelProfiles.Save(slots.Endpoints.Single(), new() { ContextLimit = 5554 });
        var root = Directory.CreateTempSubdirectory("shoggoth-supervisor");
        try
        {
            var supervisor = Supervisor(root.FullName, slots);
            var agent = supervisor.Spawn("worker", "Worker");
            supervisor.Send(agent, "hello", wake: false);
            var outcome = await supervisor.RunTurnAsync(agent);
            Assert.Equal(2, receiver.Paths.Count);
            Assert.Equal(new string('x', 1600), outcome.FinalText);
            Assert.Null(outcome.Error);
            var session = supervisor.GetSession(agent);
            Assert.Contains("неизвестен", session.LastError);
            Assert.Equal(0, session.CompactionCount);
            Assert.Equal(outcome.FinalText, session.ConversationSnapshot().Last().Content);
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task UncertainManualCompactionReturnsDiagnosticWithoutRetry()
    {
        var receiver = new Receiver { Truncate = true };
        var slots = Setup(receiver);
        var root = Directory.CreateTempSubdirectory("shoggoth-supervisor");
        try
        {
            var supervisor = Supervisor(root.FullName, slots);
            var agent = supervisor.Spawn("worker", "Worker");
            var session = supervisor.GetSession(agent);
            session.Conversation.Add(new() { Role = ChatRole.User, Content = "important" });
            var result = await supervisor.CompactAllNowAsync(agent);
            Assert.False(result.Ok);
            Assert.Contains("неизвестен", result.Message);
            Assert.Equal("important", session.ConversationSnapshot().Last().Content);
            Assert.Single(receiver.Paths);
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task ManualCompactionNeverGuessesCompatibilityFromEmptyRequirements()
    {
        var receiver = new Receiver { Reply = _ => ReplyText("summary") };
        var slots = Setup(receiver);
        slots.SlotWaitTimeout = TimeSpan.FromMilliseconds(100);
        var b = Endpoint("b");
        slots.SyncGateway([(Endpoint(), 0), (b, 1)],
            Snapshot(Device(1, "a") with { Available = false }, Device(2, "b")));
        Group(slots);
        slots.ModelProfiles.Save(b, new() { SubstitutionGroup = "fast", ContextLimit = 2200 });
        var root = Directory.CreateTempSubdirectory("shoggoth-supervisor");
        try
        {
            var supervisor = Supervisor(root.FullName, slots);
            var agent = supervisor.Spawn("worker", "Worker");
            var session = supervisor.GetSession(agent);
            session.Conversation.Add(new() { Role = ChatRole.User, Content = new string('x', 1000) });
            Assert.False((await supervisor.CompactAllNowAsync(agent)).Ok);
            Assert.Empty(receiver.Paths);
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task OverlongInitialHistoryIsCompactedBeforeAddressedPost()
    {
        var receiver = new Receiver { Reply = n => ReplyText(n == 1 ? "summary" : "answer") };
        var slots = Setup(receiver);
        // +254: собранный промпт на ход включает индекс полок (~1020 символов),
        // бюджет считается по нему (SHELF_PROMPT), а не по запечённому «test».
        slots.ModelProfiles.Save(slots.Endpoints.Single(), new() { ContextLimit = 5854 });
        var root = Directory.CreateTempSubdirectory("shoggoth-supervisor");
        try
        {
            var supervisor = Supervisor(root.FullName, slots);
            var agent = supervisor.Spawn("worker", "Worker", serverPreference: new[] { "a" });
            var session = supervisor.GetSession(agent);
            session.Conversation.Add(new() { Role = ChatRole.User, Content = new string('x', 2600) });
            supervisor.Send(agent, "hello", wake: false);
            var outcome = await supervisor.RunTurnAsync(agent);
            Assert.Null(outcome.Error);
            Assert.Equal("answer", outcome.FinalText);
            Assert.Equal(2, receiver.Paths.Count);
            Assert.Contains("summary", receiver.Bodies[1]);
            Assert.DoesNotContain(new string('x', 2600), receiver.Bodies[1]);
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void PendingTurnsAccountForSharedDevicesAndReleaseBeforePosting()
    {
        var slots = Setup(new Receiver());
        slots.SyncGateway([(Endpoint("b"), 1), (Endpoint("a"), 1), (Endpoint("c"), 1)],
            Snapshot(Device(1, "a", "b"), Device(2, "c")));
        Group(slots);
        var one = slots.AcquireTurnLease(null, 0);
        var two = slots.AcquireTurnLease(null, 0);
        Assert.Equal("a", one.ServerId);
        Assert.Equal("c", two.ServerId);
        one.Release();
        one.Release();
        var three = slots.AcquireTurnLease(null, 0);
        Assert.Equal("a", three.ServerId);
        two.Release();
        three.Release();
    }

    [Theory]
    [InlineData("unknownTools")]
    [InlineData("noTools")]
    [InlineData("noVision")]
    [InlineData("noTransport")]
    [InlineData("smallWindow")]
    [InlineData("profileContext")]
    [InlineData("profileOutput")]
    [InlineData("deviceOutput")]
    [InlineData("unknownOutput")]
    [InlineData("differentGroup")]
    [InlineData("emptyGroup")]
    [InlineData("unknownReasoning")]
    [InlineData("compatible")]
    public void SubstitutionRequiresExplicitCompatibleProfileAndDevice(string mode)
    {
        var slots = Setup(new Receiver());
        var a = Endpoint();
        var b = Endpoint("b");
        var device = Device(2, "b") with
        {
            ImageTransport = mode != "noTransport",
            Models = new Dictionary<string, DeviceModel>
            {
                ["b"] = new(mode == "smallWindow" ? 8192 : 16384,
                    mode == "unknownTools" ? null : mode != "noTools",
                    mode != "noVision", mode == "deviceOutput" ? 100 : mode == "unknownOutput" ? null : 8192,
                    mode == "unknownReasoning" ? null : true, ["high"])
            }
        };
        slots.SyncGateway([(a, 0), (b, 1)], Snapshot(Device(1, "a") with { Available = false }, device));
        Group(slots);
        slots.ModelProfiles.Save(b, new ModelProfile
        {
            SubstitutionGroup = mode switch { "differentGroup" => "other", "emptyGroup" => " ", _ => "fast" },
            ContextLimit = mode == "profileContext" ? 8192 : null,
            MaxTokens = mode == "profileOutput" ? 200 : null
        });
        var lease = slots.AcquireTurnLease(null, 0, requirements: new TurnRequirements(
            7500, 512, true, true, "high", Reserve: 512));
        Assert.Equal(mode == "compatible" ? "b" : "a", lease.ServerId);
        lease.Release();
        Assert.Equal("a", slots.ResolveEndpoint("a").Id);
        Assert.Equal("a", slots.TryResolveFromAllowed(["a", "b"], -1)!.Value.Endpoint.Id);
    }

    [Fact]
    public async Task StableFinishReasonCanTerminateWithoutDone()
    {
        var receiver = new Receiver { Reply = _ => Response(HttpStatusCode.OK,
            "data: {\"choices\":[{\"finish_reason\":\"stop\"}]}\n\n") };
        await Drain(Setup(receiver).Resolve("a"));
        Assert.Single(receiver.Paths);
    }

    [Fact]
    public async Task UsageWithoutCompletionIsNotProofOfSuccess()
    {
        var receiver = new Receiver { Reply = _ => Response(HttpStatusCode.OK,
            "data: {\"usage\":{\"prompt_tokens\":1,\"completion_tokens\":0}}\n\n") };
        await Assert.ThrowsAsync<UnknownGenerationException>(() => Drain(Setup(receiver).Resolve("a")));
        Assert.Single(receiver.Paths);
    }

    [Fact]
    public async Task RefusalUsesFailFastPolicyOfTheCurrentTurn()
    {
        var receiver = new Receiver { Reply = _ => Response(HttpStatusCode.Conflict, Busy) };
        var slots = Setup(receiver);
        slots.SlotWaitTimeout = TimeSpan.FromMilliseconds(500);
        slots.RefreshRequested += () => slots.SyncGateway([(Endpoint(), 1)],
            Snapshot(Device(1, "a")) with { Started = DateTimeOffset.UtcNow.AddMilliseconds(1) });
        var root = Directory.CreateTempSubdirectory("shoggoth-supervisor");
        try
        {
            var supervisor = Supervisor(root.FullName, slots, new HostRuntimeOptions { RetryMode = RetryModes.FailFast });
            var agent = supervisor.Spawn("worker", "Worker");
            supervisor.Send(agent, "hello", wake: false);
            var outcome = await supervisor.RunTurnAsync(agent);
            Assert.NotNull(outcome.Error);
            Assert.Single(receiver.Paths);
        }
        finally { root.Delete(true); }
    }

    private static AgentSupervisor Supervisor(string root, SlotManager slots, HostRuntimeOptions? options = null)
    {
        var store = new JsonFileStore(root);
        var events = new FileEventLog(store);
        var agent = new AgentSupervisor(new InMemoryToolRegistry(), events, new KanbanService(
            new JsonTaskBoard(store), events), slots, new FileAgentStore(store),
            new CompactionOptions { MinMessagesToCompact = 2, ReserveTokens = 1000 }, hostOptions: options);
        agent.RegisterProfile(new AgentProfile { Id = "worker", Name = "Worker", SystemPrompt = "test" });
        return agent;
    }

    [Fact]
    public async Task SupervisorPreservesChosenModelForCompactionAndHistory()
    {
        var receiver = new Receiver { Reply = n => Response(HttpStatusCode.OK,
            "data: " + JsonSerializer.Serialize(new
            {
                choices = new[] { new { delta = new { content = n == 1 ? new string('x', 1600) : "summary" },
                    finish_reason = "stop" } }
            }) + "\n\n" + Done) };
        var slots = Setup(receiver);
        slots.SlotWaitTimeout = TimeSpan.FromMilliseconds(300);
        slots.SyncGateway([(Endpoint(), 0), (Endpoint("b"), 1)],
            Snapshot(Device(1, "a") with { Available = false }, Device(2, "b")));
        Group(slots);
        slots.ModelProfiles.Save(slots.Endpoints.Single(e => e.Model == "b"),
            // +254: собранный промпт на ход включает индекс полок (~1020 символов).
            new() { SubstitutionGroup = "fast", ContextLimit = 5554, Temperature = 0.73, MaxTokens = 4096 });
        var root = Directory.CreateTempSubdirectory("shoggoth-supervisor");
        try
        {
            var supervisor = Supervisor(root.FullName, slots);
            var agent = supervisor.Spawn("worker", "Worker");
            supervisor.Send(agent, "hello", wake: false);
            var outcome = await supervisor.RunTurnAsync(agent);
            Assert.Null(outcome.Error);
            Assert.Equal(2, receiver.Paths.Count);
            Assert.All(receiver.Paths, p => Assert.Contains("/p/b/v1/slots/000000000002/", p));
            Assert.All(receiver.Bodies, b =>
            {
                Assert.Contains("\"temperature\":0.73", b);
                Assert.Contains("\"model\":\"b\"", b);
            });
            var session = supervisor.GetSession(agent);
            Assert.Equal(1, session.CompactionCount);
            var message = Assert.Single(session.ConversationSnapshot(), m => m.Role == ChatRole.Assistant);
            Assert.Equal("b", message.ServerId);
            Assert.Equal("b", message.Model);
            Assert.NotNull(message.DurationMs);
            session.HeldSlotLease?.Release();
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task WarmTurnAccountsForSharedDeviceUntilItsFirstPostOrRelease()
    {
        var receiver = new Receiver { Reply = _ => Response(HttpStatusCode.OK, Done) };
        var slots = Setup(receiver);
        slots.SyncGateway([(Endpoint(), 1), (Endpoint("b"), 1), (Endpoint("c"), 1)],
            Snapshot(Device(1, "a", "b"), Device(2, "c")));
        Group(slots);
        var warm = slots.AcquireTurnLease(null, 0);
        try
        {
            await Drain(warm.Client);
            Assert.True(warm.CanReuse(new TurnRequirements(100, 512, false, false)));
            var concurrent = slots.AcquireTurnLease(null, 0);
            try { Assert.Equal("c", concurrent.ServerId); }
            finally { concurrent.Release(); }
            await Drain(warm.Client);
            var idle = slots.AcquireTurnLease(null, 0);
            try { Assert.Equal("b", idle.ServerId); }
            finally { idle.Release(); }
        }
        finally { warm.Release(); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task QueuedProfileOverflowSignalsCompactionBeforeAdmission(bool deviceFreed)
    {
        var receiver = new Receiver { Reply = _ => Response(HttpStatusCode.OK, Done) };
        var slots = Setup(receiver);
        slots.SlotWaitTimeout = TimeSpan.FromSeconds(2);
        var route = slots.Endpoints.Single();
        void Publish(bool free) => slots.SyncGateway([(route, free ? 1 : 0)],
            Snapshot(Device(1, "a") with { Available = free }));
        Publish(false);
        var request = Request with
        {
            Messages = [new() { Role = ChatRole.User, Content = new string('x', 4000) }]
        };
        var lease = slots.AcquireTurnLease(null, 0, requirements: new(1000, request.MaxTokens, false, false));
        try
        {
            var pending = Drain(lease.Client, request: request);
            Assert.Equal(1, slots.WaitingFor(route.Id));
            slots.ModelProfiles.Save(route, new() { ContextLimit = 1024 });
            Publish(deviceFreed);

            await Assert.ThrowsAsync<GatewayContextException>(() => pending);
            Assert.Empty(receiver.Paths);
            Assert.Equal(0, slots.WaitingFor(route.Id));
            Assert.False(lease.IsHeld);
        }
        finally { lease.Release(); }
    }

    [Fact]
    public async Task CurrentProfileWindowIsCheckedAfterMarkerChange()
    {
        var receiver = new Receiver { Reply = _ => Response(HttpStatusCode.OK, Done) };
        var slots = Setup(receiver);
        var route = slots.Endpoints.Single();
        var marks = new List<bool>();
        var request = Request with
        {
            Messages = [new() { Role = ChatRole.User, Content = new string('x', 4000) }],
            MarkDispatch = active =>
            {
                marks.Add(active);
                if (active) slots.ModelProfiles.Save(route, new() { ContextLimit = 1024 });
            }
        };
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in slots.Resolve(route.Id).StreamAsync(request)) { }
        });
        Assert.Equal([true, false], marks);
        Assert.Empty(receiver.Paths);
        Assert.Equal(0, slots.GetGate(route.Id)!.Active);
    }

    [Fact]
    public async Task WarmLeaseDoesNotHoldPhysicalSlotAndCanMoveToAnotherDevice()
    {
        var receiver = new Receiver { Reply = _ => Response(HttpStatusCode.OK, Done) };
        var slots = Setup(receiver, 2);
        var lease = slots.AcquireTurnLease("a", 0);
        await Drain(lease.Client);
        Assert.True(lease.IsHeld);
        slots.SyncGateway([(Endpoint(count: 2), 1)],
            Snapshot(Device(1, "a") with { Available = false }, Device(2, "a")));
        await Drain(lease.Client);
        Assert.Equal(1, slots.GetGate("a")!.Active);
        lease.Release();
        Assert.Contains("000000000001", receiver.Paths[0]);
        Assert.Contains("000000000002", receiver.Paths[1]);
    }

    [Fact]
    public async Task FailedPreparationNeverPostsOrLeaksReservations()
    {
        var receiver = new Receiver { Reply = _ => Response(HttpStatusCode.OK, Done) };
        var slots = Setup(receiver);
        var invalid = Request with { Tools = [new ToolDefinition
            { Name = "x", Description = "bad", ParametersJsonSchema = "bad" }] };
        await Assert.ThrowsAnyAsync<System.Text.Json.JsonException>(async () =>
        {
            await foreach (var _ in slots.Resolve("a").StreamAsync(invalid)) { }
        });
        Assert.Empty(receiver.Paths);
        Assert.Equal(0, slots.GetGate("a")!.Active);
        await Drain(slots.Resolve("a"));
        Assert.Single(receiver.Paths);
    }

    [Fact]
    public async Task PhysicalWaitersForOneBusyModelRespectPriorityBeforeAdmission()
    {
        var receiver = new Receiver { Reply = _ => Response(HttpStatusCode.OK, Done) };
        var slots = Setup(receiver);
        slots.SyncGateway([(Endpoint(), 0)], Snapshot(Device(1, "a") with { Available = false }));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var order = new List<string>();
        async Task Run(string agent, int priority)
        {
            var client = slots.Resolve("a", priority, agent);
            var request = Request with { MarkDispatch = started => { if (started) order.Add(agent); } };
            await foreach (var _ in client.StreamAsync(request, cts.Token)) { }
        }
        var a = Run("low", 1);
        var b = Run("high", 2);
        Assert.Empty(receiver.Paths);
        slots.SyncGateway([(Endpoint(), 1)], Snapshot(Device(1, "a")));
        await Task.WhenAll(a, b);
        Assert.Equal(["high", "low"], order);
    }

    [Fact]
    public async Task HalfOpenCheckAndStaleSnapshotCannotClaimUnselectedRoute()
    {
        var slots = new SlotManager([], _ => throw new InvalidOperationException(),
            downCooldown: TimeSpan.Zero, failureThreshold: 1);
        var good = Endpoint();
        var probe = Endpoint("b");
        slots.SyncGateway([(good, 1), (probe, 1)], Snapshot(Device(1, "a"), Device(2, "b")));
        slots.ReportFailure("b");
        Assert.Same(good, slots.ResolveEndpoint(null));
        Assert.Same(probe, slots.ResolveEndpoint("b"));
        Assert.Same(good, slots.ResolveEndpoint("b"));
        var stale = Snapshot(Device(1, "a"));
        await Task.Delay(1);
        slots.InvalidateGateway();
        slots.SyncGateway([(good, 1)], stale);
        Assert.Empty(slots.RoutedEndpoints);
    }

    [Fact]
    public async Task PhysicalWaitersAcrossModelsRespectPriorityThenArrival()
    {
        var receiver = new Receiver { Reply = _ => Response(HttpStatusCode.OK, Done) };
        var slots = Setup(receiver);
        var shared = Device(1, "a", "b", "c");
        void Publish(bool free) => slots.SyncGateway(
            [(Endpoint(), free ? 1 : 0), (Endpoint("b"), free ? 1 : 0), (Endpoint("c"), free ? 1 : 0)],
            Snapshot(shared with { Available = free }));
        Publish(false);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var a = Drain(slots.Resolve("a", 0, "aa"), cts.Token);
        var b = Drain(slots.Resolve("b", 20, "bb"), cts.Token);
        var c = Drain(slots.Resolve("c", 20, "cc"), cts.Token);
        Assert.Empty(receiver.Paths);
        Assert.Equal(3, slots.QueueFor("aa")?.Position);
        Assert.Equal(1, slots.QueueFor("bb")?.Position);
        Publish(true);
        await Task.WhenAll(a, b, c);
        Assert.Equal(["b", "c", "a"], receiver.Paths.Select(p => p.Split('/')[2]));
    }

    [Fact]
    public async Task CancelledWaiterAndDisabledRouteNeverPostFromOldSnapshot()
    {
        var receiver = new Receiver { Reply = _ => Response(HttpStatusCode.OK, Done) };
        var slots = Setup(receiver);
        slots.SyncGateway([(Endpoint(), 0)], Snapshot(Device(1, "a") with { Available = false }));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var pending = Drain(slots.Resolve("a", 0, "agent"), cts.Token);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Null(slots.QueueFor("agent"));
        var waiting = Drain(slots.Resolve("a"));
        slots.SetEnabled("a", false);
        await Assert.ThrowsAsync<InvalidOperationException>(() => waiting);
        slots.SyncGateway([(Endpoint(), 1)], Snapshot(Device(1, "a")));
        Assert.True(slots.IsEndpointDisabled("a"));
        Assert.Empty(receiver.Paths);
        Assert.Equal(0, slots.GetGate("a")!.Active);
    }
}
