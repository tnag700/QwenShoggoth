using System.Collections.Concurrent;
using System.Net.Http.Json;
using Shoggoth.Core.Chat;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Slots;
using Shoggoth.Infrastructure.Llm;

namespace Shoggoth.Host.Tests;

public sealed class GatewayLoadingTests : IDisposable
{
    private const string Device = "000000000001";
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("shoggoth-load-");
    private readonly Gateway _gateway = new();
    private readonly GatewayDiscovery _discovery;
    private readonly ServerStateService _states;
    private readonly SlotManager _slots;
    private readonly CancellationTokenSource _turn = new(TimeSpan.FromSeconds(8));

    public GatewayLoadingTests()
    {
        _slots = new SlotManager([], e => new RetryingLlmClient(new OpenAiLlmClient(
            e.BaseUrl, _gateway, timeout: _gateway.HeadersTimeout, gateway: true), baseDelay: TimeSpan.Zero),
            slotWaitTimeout: TimeSpan.FromSeconds(3));
        var config = Path.Combine(_root.FullName, "gateway.json");
        File.WriteAllText(config, """{"Url":"https://gateway.invalid/v1","ApiKey":"test-key"}""");
        var routes = Path.Combine(_root.FullName, "routing.json");
        File.WriteAllText(routes, """{"Direct":false,"Gateway":true,"Compatibility":false}""");
        _states = new ServerStateService(_slots, Path.Combine(_root.FullName, "server-states.json"));
        _discovery = new GatewayDiscovery(_slots, new RoutingConfig(_slots, routes), config, _gateway, _states);
    }

    private async Task Refresh(string state)
    {
        _gateway.State = state;
        await _discovery.RefreshAsync(_turn.Token);
    }

    private ServerEndpoint Selected => _slots.RoutedEndpoints.Single(e => e.GatewayOwner == "alice");

    private async Task Run(string agent, CancellationToken token)
    {
        var client = _slots.ResolveFromPreference([Selected.Id], agentId: agent);
        var request = new LlmRequest
        {
            Model = "m", MaxTokens = 1024,
            Messages = [new ChatMessage { Role = ChatRole.User, Content = "ping" }]
        };
        await foreach (var _ in client.StreamAsync(request, token)) { }
    }

    [Fact]
    public async Task ColdModelAcceptsOneAddressedPostAndWaitsForVerifiedReadiness()
    {
        await Refresh("loadable");
        var selected = Selected;
        Assert.Equal(0, _discovery.Status.Models.Single(m => m.Id == selected.Id).Free);
        var cold = Assert.Single(_discovery.Status.Models.Single(m => m.Id == selected.Id).LoadStatuses!);
        Assert.Equal(Device, cold.DeviceId);
        Assert.Equal(ModelLoadState.Loadable, cold.Model.LoadState);
        Assert.Equal("Загрузка по запросу", cold.Model.LoadLabel);
        Assert.Same(selected, _slots.TryResolveFromPreference([selected.Id], skipBusy: true));
        var first = Run("first", _turn.Token);
        await _gateway.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var second = Run("second", _turn.Token);
        await Refresh("loadable"); // Снимок ещё не отразил первый POST.
        await Refresh("loading");
        await Refresh("loading");
        Assert.Single(_gateway.Posts);
        var loading = Assert.Single(_discovery.Status.Models.Single(m => m.Id == selected.Id).LoadStatuses!);
        Assert.Equal(42, loading.Model.LoadProgress);
        var label = _slots.QueueFor("first")!.Label;
        Assert.Contains("@alice", label);
        Assert.Contains(Device, label);
        Assert.Contains("42%", label);
        Assert.Equal("Загрузка модели · 42%", _slots.QueueFor("first")!.LoadingPhase);
        Assert.Contains("42%", _slots.QueueFor("second")!.Label);
        _gateway.Release.TrySetResult();
        await _gateway.Headers.Task.WaitAsync(_turn.Token);
        Assert.False(first.IsCompleted);
        _gateway.Busy = true;
        await Refresh("ready");
        await first;
        Assert.Empty(_discovery.Status.Models.Single(m => m.Id == selected.Id).LoadStatuses!);
        Assert.False(second.IsCompleted);
        Assert.Single(_gateway.Posts);
        _gateway.Busy = false;
        await Refresh("ready");
        await second;
        Assert.Equal([true, false], _gateway.Posts.ToArray());
        Assert.Null(_slots.QueueFor("first"));
        Assert.Null(_slots.QueueFor("second"));
        Assert.Equal(0, _slots.GetGate(selected.Id)!.Active);
    }

    [Theory]
    [InlineData("paused")]
    [InlineData("failed")]
    [InlineData("loadable")]
    [InlineData("owner")]
    [InlineData("generation")]
    [InlineData("context")]
    [InlineData("output")]
    [InlineData("disconnected")]
    public async Task InvalidatedLoadStopsWithoutChangingDeviceOrReplaying(string change)
    {
        await Refresh("loadable");
        var selected = Selected;
        var first = Run("first", _turn.Token);
        await _gateway.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var second = Run("second", _turn.Token);
        await Refresh("loading");
        _gateway.Change = change;
        await Refresh(change is "paused" or "failed" or "loadable" ? change : "ready");
        var failure = await Assert.ThrowsAsync<UnknownGenerationException>(() => first);
        Assert.Contains("загруз", failure.Message, StringComparison.OrdinalIgnoreCase);
        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => second);
        Assert.Single(_gateway.Posts);
        Assert.Equal(0, _slots.GetGate(selected.Id)!.Active);
        Assert.Null(_slots.QueueFor("first"));
        Assert.Null(_slots.QueueFor("second"));
    }

    [Fact]
    public async Task ParallelColdSlotsOfOneOwnerDoNotStartTwoLoads()
    {
        _gateway.SecondColdSlot = true;
        await Refresh("loadable");
        var first = Run("first", _turn.Token);
        await _gateway.Started.Task.WaitAsync(_turn.Token);
        using var cancelSecond = new CancellationTokenSource();
        var second = Run("second", cancelSecond.Token);
        Assert.Single(_gateway.Posts);
        cancelSecond.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);
        Assert.Null(_slots.QueueFor("second"));
        Assert.False(first.IsCompleted);
        await Refresh("ready");
        _gateway.Release.SetResult();
        await first;
        Assert.True(Assert.Single(_gateway.Posts));
        Assert.Equal(0, _slots.GetGate(Selected.Id)!.Active);
    }

    [Theory]
    [InlineData("paused")]
    [InlineData("failed")]
    public async Task UnavailableModelDoesNotInitiateLoading(string state)
    {
        await Refresh(state);
        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => Run("first", _turn.Token));
        Assert.Empty(_gateway.Posts);
        Assert.Equal(0, _slots.GetGate(Selected.Id)!.Active);
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("badProgress")]
    [InlineData("falseFree")]
    public async Task InvalidLoadingInformationCannotAuthorizeDispatch(string change)
    {
        _gateway.Change = change;
        await Refresh(change == "unknown" ? "future-state" : "loading");
        Assert.True(_discovery.Status.Failed);
        Assert.Empty(_slots.RoutedEndpoints);
        Assert.Empty(_gateway.Posts);
    }

    [Fact]
    public async Task APreexistingLoadDoesNotAllowSwitchingToANewGeneration()
    {
        await Refresh("loading");
        var selected = Selected;
        var wait = Run("first", _turn.Token);
        Assert.Contains("42%", _slots.QueueFor("first")!.Label);
        _gateway.Change = "generation";
        await Refresh("ready");
        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => wait);
        Assert.Empty(_gateway.Posts);
        Assert.Equal(0, _slots.GetGate(selected.Id)!.Active);
    }

    [Fact]
    public async Task InterruptedExternalLoadCannotResumeOnAnUnrelatedRestart()
    {
        await Refresh("loading");
        var wait = Run("first", _turn.Token);
        Assert.NotNull(_slots.QueueFor("first"));

        await Refresh("loadable");
        await Refresh("ready");
        _gateway.Release.TrySetResult();

        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => wait);
        Assert.Empty(_gateway.Posts);
        Assert.Null(_slots.QueueFor("first"));
        Assert.Equal(0, _slots.GetGate(Selected.Id)!.Active);
    }

    [Fact]
    public async Task DisablingServerDuringLoadStopsWaitersAndSurvivesRefresh()
    {
        await Refresh("loadable");
        var id = Selected.Id;
        var first = Run("first", _turn.Token);
        await _gateway.Started.Task.WaitAsync(_turn.Token);
        var second = Run("second", _turn.Token);
        await Refresh("loading");

        _states.SetEnabled(id, false);

        await Assert.ThrowsAsync<UnknownGenerationException>(() => first);
        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => second);
        await Refresh("loadable");
        Assert.False(_slots.Endpoints.Single(e => e.Id == id).Enabled);
        var restored = new ServerStateService(_slots, Path.Combine(_root.FullName, "server-states.json"));
        Assert.False(restored.IsEnabled(id));
        Assert.Null(_slots.TryResolveFromPreference([id], skipBusy: true));
        Assert.Single(_gateway.Posts);
        Assert.Equal(0, _slots.GetGate(id)!.Active);
    }

    [Fact]
    public async Task CancelDuringLoadReleasesTheReservation()
    {
        await Refresh("loadable");
        var first = Run("first", _turn.Token);
        await _gateway.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await Refresh("loading");
        _turn.Cancel();
        var error = await Assert.ThrowsAsync<UnknownGenerationException>(() => first);
        Assert.IsAssignableFrom<OperationCanceledException>(error.InnerException);
        Assert.Single(_gateway.Posts);
        Assert.Equal(0, _slots.GetGate(Selected.Id)!.Active);
        Assert.Null(_slots.QueueFor("first"));
    }

    [Fact]
    public async Task HeaderTimeoutOnHeldTurnKeepsUnknownOutcomeAndReleasesOnTurnEnd()
    {
        _gateway.HeadersTimeout = TimeSpan.FromMilliseconds(150);
        await Refresh("loadable");
        var endpoint = Selected;
        var lease = _slots.AcquireTurnLeaseFromPreference([endpoint.Id], 0, "agent");
        try
        {
            var failure = await Assert.ThrowsAsync<UnknownGenerationException>(async () =>
            {
                var request = new LlmRequest { Model = "m", MaxTokens = 512, Messages = [] };
                await foreach (var _ in lease.Client.StreamAsync(request, _turn.Token)) { }
            });
            Assert.IsAssignableFrom<OperationCanceledException>(failure.InnerException);
        }
        finally { lease.Release(); }
        Assert.True(Assert.Single(_gateway.Posts));
        Assert.Null(_slots.QueueFor("agent"));
        Assert.Equal(0, _slots.GetGate(endpoint.Id)!.Active);
        Assert.Empty(_slots.Usage.List());
    }

    [Fact]
    public async Task AlreadyLoadingWaitsWithoutPostingAndExpiresLocally()
    {
        await Refresh("loading");
        _slots.SlotWaitTimeout = TimeSpan.FromMilliseconds(120);
        await Assert.ThrowsAsync<SlotWaitTimeoutException>(() => Run("first", _turn.Token));
        Assert.Empty(_gateway.Posts);
        Assert.Null(_slots.QueueFor("first"));
        Assert.Equal(0, _slots.GetGate(Selected.Id)!.Active);
    }

    public void Dispose()
    {
        _turn.Cancel();
        _turn.Dispose();
        _discovery.Dispose();
        _gateway.Dispose();
        _root.Delete(true);
    }

    private sealed class Gateway : HttpMessageHandler
    {
        public string State = "loadable";
        public TimeSpan? HeadersTimeout;
        public string? Change;
        public bool Busy;
        public bool SecondColdSlot;
        public ConcurrentQueue<bool> Posts { get; } = new();
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Headers { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private object Slot(string id, string owner, string state)
        {
            var selected = id == Device;
            var caps = new Dictionary<string, object>
            {
                ["loadState"] = state,
                ["maxOutputTokens"] = selected && Change == "output" ? 128 : 4096
            };
            if (state == "loading") caps["loadProgress"] = Change == "badProgress" ? 101 : 42;
            return new
            {
                id, model = "m", owner, available = state == "ready" && (!selected || !Busy) || Change == "falseFree",
                imageTransport = false,
                context = selected && Change == "context" ? 512 : 8192,
                generation = new string(selected && Change == "generation" ? 'c' : 'b', 32),
                capabilitiesByModel = new { m = caps }
            };
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Get)
            {
                var slots = new List<object> { Slot("000000000002", "bob", "ready") };
                if (SecondColdSlot) slots.Add(Slot("000000000003", "alice", "loadable"));
                if (Change != "disconnected") slots.Add(Slot(Device, Change == "owner" ? "charlie" : "alice", State));
                var row = new
                {
                    id = "m", n_ctx = 512, total_slots = slots.Count,
                    free_slots = (State == "ready" && !Busy || Change == "falseFree") && Change != "disconnected" ? 2 : 1,
                    phantom_slots = 0, free_phantom_slots = 0, queued = 0
                };
                return new HttpResponseMessage { Content = JsonContent.Create(new { slotRouting = 1, models = new[] { row }, slots }) };
            }
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal($"/p/bQ/v1/slots/{Device}/chat/completions", request.RequestUri!.AbsolutePath);
            Assert.Equal(new string('b', 32), Assert.Single(request.Headers.GetValues("X-Shoggoth-Slot-Generation")));
            Posts.Enqueue(request.Headers.Contains("X-Shoggoth-Load-Model"));
            Started.TrySetResult();
            await Release.Task.WaitAsync(ct);
            Headers.TrySetResult();
            return new HttpResponseMessage { Content = new StringContent("data: [DONE]\n\n") };
        }
    }
}
