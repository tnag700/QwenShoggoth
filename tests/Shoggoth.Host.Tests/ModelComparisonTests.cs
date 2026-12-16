using System.Net;
using System.Net.Http.Json;
using Shoggoth.Core.Chat;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Slots;
using Shoggoth.Infrastructure.Llm;

namespace Shoggoth.Host.Tests;

public sealed class ModelComparisonTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("comparison-").FullName;
    public void Dispose() => Directory.Delete(_dir, true);
    private sealed class Gateway : HttpMessageHandler
    {
        public bool Incomplete;
        public bool Legacy;
        public bool Offline;
        public Func<object[], object[]>? Modify;
        public string Stream = "data: [DONE]\n\n";
        public int Posts;
        public string? Path;
        public static object Row(string id, int free) => new
        {
            id, n_ctx = 16384, total_slots = 1, free_slots = free,
            phantom_slots = 3, free_phantom_slots = 2, queued = 7
        };
        public static object Slot(string id, string model, bool available) => new
        {
            id, model, available, generation = new string('a', 32), context = 16384,
            imageTransport = true, capabilitiesByModel = new Dictionary<string, object>
            {
                [model] = new { tools = true, maxOutputTokens = 8192 }
            }
        };
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            if (Offline) throw new HttpRequestException();
            if (req.Method == HttpMethod.Get)
            {
                object[] slots = [Slot("000000000001", "a", false), Slot("000000000002", "b", true)];
                slots = Modify?.Invoke(slots) ?? slots;
                object[] models = [Row("a", 0), Row("b", 1)];
                return Task.FromResult(new HttpResponseMessage
                {
                    Content = JsonContent.Create<object>(Legacy ? new { models } :
                        new { models, slots = Incomplete ? slots[..1] : slots, slotRouting = 1 })
                });
            }
            Posts++;
            Path = req.RequestUri!.AbsolutePath;
            return Task.FromResult(new HttpResponseMessage { Content = new StringContent(Stream) });
        }
    }

    private readonly Gateway _fake = new();

    [Theory]
    [InlineData("inferred", "a")]
    [InlineData("declared", "b")]
    [InlineData("confirmed", "b")]
    public async Task RequiredToolSupportIgnoresNameGuesses(string confidence, string expected)
    {
        var (gateway, slots, _) = Setup();
        using var lifetime = gateway;
        _fake.Modify = rows => [rows[0], new
        {
            id = "000000000002", model = "b", available = true, generation = new string('a', 32),
            context = 16384, imageTransport = true,
            capabilitiesByModel = new { b = new { tools = true, maxOutputTokens = 8192,
                confidence = new { tools = confidence } } }
        }];
        await gateway.ConfigureAsync("https://gateway.invalid/v1", "key");
        foreach (var route in slots.Endpoints)
        {
            if (route.Model == "a") route.Priority = 20;
            slots.ModelProfiles.Save(route, new ModelProfile { SubstitutionGroup = "fast" });
        }
        var lease = slots.AcquireTurnLease(null, 0, requirements: new(100, 512, true, false));
        try { Assert.Equal(expected, lease.Endpoint.Model); }
        finally { lease.Release(); }
    }

    private (GatewayDiscovery, SlotManager, RoutingConfig) Setup()
    {
        var slots = new SlotManager([], e => new OpenAiLlmClient(e.BaseUrl, _fake, gateway: true),
            slotWaitTimeout: TimeSpan.FromMilliseconds(150));
        var routing = new RoutingConfig(slots, Path.Combine(_dir, "routing.json"));
        return (new GatewayDiscovery(slots, routing, Path.Combine(_dir, "gateway.json"), _fake), slots, routing);
    }

    [Fact]
    public void HistoricalServerAndMetricCoverageAreIndependent()
    {
        static ChatMessage Reply(string? server, long? duration) => new()
        {
            Role = ChatRole.Assistant, ServerId = server, Model = "m", DurationMs = duration,
            Usage = duration is null ? null : new LlmUsage(100, 8)
        };
        var rows = ModelComparison.Build([Reply("a", 100), Reply("a", null), Reply("a", 200), Reply("a", 300),
            Reply("b", 200), Reply("b", null), Reply(null, null), new() { Role = ChatRole.User }]);
        Assert.Equal(3, rows.Count);
        var a = rows.Single(r => r.Server == "a");
        Assert.Equal(4, a.Total);
        Assert.Equal(1, a.Duration.Missing);
        Assert.Equal(200, a.Duration.Mean);
        var b = rows.Single(r => r.Server == "b");
        Assert.Equal(1, b.Output.Count);
        Assert.Null(b.Duration.Mean);
        Assert.Equal(1, rows.Single(r => r.Server is null).Total);
    }

    [Fact]
    public async Task OldGatewayRequiresExplicitOptInAndNeverDowngradesByItself()
    {
        var (gateway, slots, routing) = Setup();
        using var lifetime = gateway;
        _fake.Legacy = true;
        await gateway.ConfigureAsync("https://gateway.invalid/v1", "key");
        Assert.Empty(slots.RoutedEndpoints);
        Assert.Contains("совместимости", gateway.Status.Message);
        routing.SetCompatibility(true);
        await gateway.RefreshAsync(default);
        Assert.All(slots.RoutedEndpoints, e => Assert.False(e.ExactRouting));
        Assert.Equal(2, slots.RoutedEndpoints.Count);
        Assert.True(new RoutingConfig(new SlotManager([], _ => throw new Exception()),
            Path.Combine(_dir, "routing.json")).Compatibility);
        routing.SetCompatibility(false);
        _fake.Legacy = false;
        await gateway.RefreshAsync(default);
        Assert.All(slots.RoutedEndpoints, e => Assert.True(e.ExactRouting));
        _fake.Legacy = true;
        await gateway.RefreshAsync(default);
        Assert.Empty(slots.RoutedEndpoints);
        Assert.False(routing.Compatibility);
    }

    [Fact]
    public async Task GroupPermitsOnlyFreeModelAndUsesItsAddress()
    {
        var (gateway, slots, _) = Setup();
        using var lifetime = gateway;
        await gateway.ConfigureAsync("https://gateway.invalid/v1", "key");
        var a = slots.Endpoints.Single(e => e.Model == "a");
        a.Priority = 20;
        foreach (var route in slots.Endpoints)
            slots.ModelProfiles.Save(route, new ModelProfile { SubstitutionGroup = "fast" });
        var lease = slots.AcquireTurnLease(null, 0);
        try
        {
            Assert.Equal("b", lease.Endpoint.Model);
            await foreach (var _ in lease.Client.StreamAsync(new LlmRequest { Messages = [] })) { }
            Assert.Equal(1, _fake.Posts);
            Assert.Equal("/p/Yg/v1/slots/000000000002/chat/completions", _fake.Path);
        }
        finally { lease.Release(); }
        slots.ModelProfiles.Save(a, new ModelProfile { SubstitutionGroup = "  " });
        Assert.Equal(a, slots.ResolveEndpoint(null));
    }

    [Fact]
    public async Task PhantomRoomDoesNotAdmitPinnedPost()
    {
        var (gateway, slots, _) = Setup();
        using var lifetime = gateway;
        await gateway.ConfigureAsync("https://gateway.invalid/v1", "key");
        var first = slots.Endpoints.Single(e => e.Model == "a");
        Assert.Equal(2, gateway.Status.Models.Single(m => m.Model == "a").QueueFree);
        await Assert.ThrowsAsync<SlotWaitTimeoutException>(async () =>
        {
            await foreach (var _ in slots.Resolve(first.Id).StreamAsync(new LlmRequest { Messages = [] })) { }
        });
        Assert.Equal(0, _fake.Posts);
        Assert.Equal(1, slots.GetGate(first.Id)!.Capacity);
    }

    [Theory]
    [InlineData("badGeneration")]
    [InlineData("duplicate")]
    [InlineData("wrongAvailability")]
    [InlineData("wrongCapabilityType")]
    [InlineData("missingModel")]
    public async Task InvalidDeviceInvalidatesTheWholeSnapshot(string mistake)
    {
        var (gateway, slots, _) = Setup();
        using var lifetime = gateway;
        await gateway.ConfigureAsync("https://gateway.invalid/v1", "key");
        _fake.Modify = rows =>
        {
            var device = System.Text.Json.JsonSerializer.SerializeToNode(rows[1])!.AsObject();
            switch (mistake)
            {
                case "badGeneration": device["generation"] = "short"; break;
                case "duplicate": device["id"] = "000000000001"; break;
                case "wrongAvailability": device["available"] = "true"; break;
                case "wrongCapabilityType": device["capabilitiesByModel"]!["b"]!["tools"] = 1; break;
                case "missingModel": device["capabilitiesByModel"]!.AsObject().Clear(); break;
            }
            return [rows[0], device];
        };
        await gateway.RefreshAsync(default);
        Assert.True(gateway.Status.Failed);
        Assert.Empty(slots.RoutedEndpoints);
    }

    [Fact]
    public async Task OldDeviceIsNotAnAddressableModel()
    {
        var (gateway, slots, _) = Setup();
        using var lifetime = gateway;
        _fake.Modify = rows =>
        {
            var old = System.Text.Json.JsonSerializer.SerializeToNode(rows[0])!.AsObject();
            old.Remove("generation");
            return [old, rows[1]];
        };
        await gateway.ConfigureAsync("https://gateway.invalid/v1", "key");
        Assert.Equal("b", Assert.Single(slots.RoutedEndpoints).Model);
        Assert.Equal(1, gateway.Status.Addressable);
        Assert.Equal(2, gateway.Status.Models.Count);
    }

    [Fact]
    public async Task OnlyAnExplicitlyReportedZeroIsASample()
    {
        var (gateway, slots, _) = Setup();
        using var lifetime = gateway;
        await gateway.ConfigureAsync("https://gateway.invalid/v1", "key");
        _fake.Stream = "data: {\"usage\":{\"prompt_tokens\":0,\"completion_tokens\":0}}\n\ndata: [DONE]\n\n";
        var route = slots.Endpoints.Single(e => e.Model == "b");
        var history = new List<ChatMessage>
        {
            new() { Role = ChatRole.Assistant, Usage = new(0, 0), DurationMs = 50 }
        };
        await foreach (var piece in slots.Resolve(route.Id).StreamAsync(new LlmRequest { Messages = [] }))
            if (piece.Usage != null)
                history.Add(new ChatMessage { Role = ChatRole.Assistant, Usage = piece.Usage, DurationMs = 50 });
        var row = Assert.Single(ModelComparison.Build(history));
        Assert.Equal(1, row.Input.Count);
        Assert.Equal(1, row.Output.Count);
        Assert.Equal(1, row.Speed.Missing);
    }

    [Fact]
    public async Task MissingTokenFieldsAreNotZeroSamples()
    {
        var (gateway, slots, _) = Setup();
        using var lifetime = gateway;
        await gateway.ConfigureAsync("https://gateway.invalid/v1", "key");
        _fake.Stream = "data: {\"usage\":{\"prompt_tokens\":100}}\n\ndata: [DONE]\n\n";
        var route = slots.Endpoints.Single(e => e.Model == "b");
        var history = new List<ChatMessage>();
        for (var n = 0; n < 3; n++)
            await foreach (var piece in slots.Resolve(route.Id).StreamAsync(new LlmRequest { Messages = [] }))
                if (piece.Usage != null)
                    history.Add(new ChatMessage { Role = ChatRole.Assistant, Usage = piece.Usage, DurationMs = 50 });
        var row = Assert.Single(ModelComparison.Build(history));
        Assert.Equal(100, row.Input.Mean);
        Assert.Equal(3, row.Output.Missing);
        Assert.Null(row.Speed.Mean);
    }

    [Fact]
    public async Task CompatibilityChangeDuringRefreshCannotPublishLegacyRows()
    {
        var (gateway, slots, routing) = Setup();
        using var lifetime = gateway;
        routing.SetCompatibility(true);
        await gateway.ConfigureAsync("https://gateway.invalid/v1", "key");
        var duringGet = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        _fake.Modify = rows =>
        {
            duringGet.TrySetResult();
            Assert.True(release.Wait(TimeSpan.FromSeconds(3)));
            return rows;
        };
        var old = Task.Run(() => gateway.RefreshAsync(default));
        try
        {
            await duringGet.Task.WaitAsync(TimeSpan.FromSeconds(3));
            _fake.Modify = null;
            routing.SetCompatibility(false);
        }
        finally
        {
            release.Set();
            await old;
        }
        await gateway.RefreshAsync(default);
        Assert.False(routing.Compatibility);
        Assert.True(slots.HasFreshCapacity);
        Assert.All(slots.RoutedEndpoints, e => Assert.True(e.ExactRouting));
        Assert.Equal(2, gateway.Status.Addressable);
    }

    [Fact]
    public async Task RejectedStalePollDoesNotPublishNewStatusOrCapacity()
    {
        var (gateway, slots, _) = Setup();
        using var lifetime = gateway;
        await gateway.ConfigureAsync("https://gateway.invalid/v1", "key");
        var previous = gateway.Status;
        _fake.Modify = rows =>
        {
            slots.InvalidateGateway();
            return rows;
        };
        await gateway.RefreshAsync(default);
        Assert.False(slots.HasFreshCapacity);
        Assert.Same(previous, gateway.Status);
        _fake.Modify = null;
        await gateway.RefreshAsync(default);
        Assert.True(slots.HasFreshCapacity);
        Assert.NotSame(previous, gateway.Status);
    }

    [Fact]
    public async Task CompatibilityOffRejectsDelayedLegacySnapshot()
    {
        var (gateway, slots, routing) = Setup();
        using var lifetime = gateway;
        routing.SetCompatibility(true);
        await gateway.ConfigureAsync("https://gateway.invalid/v1", "key");
        var legacy = slots.RoutedEndpoints.Select(e => (e, 1)).ToList();
        Assert.All(legacy, row => Assert.False(row.e.ExactRouting));
        routing.SetCompatibility(false);
        await gateway.RefreshAsync(default);
        Assert.True(slots.HasFreshCapacity);
        slots.SyncGateway(legacy);
        Assert.True(slots.HasFreshCapacity);
        Assert.All(slots.RoutedEndpoints, e => Assert.True(e.ExactRouting));
    }

    [Fact]
    public async Task IncompleteSnapshotFailsClosedAndRecovers()
    {
        var (gateway, slots, _) = Setup();
        using var lifetime = gateway;
        await gateway.ConfigureAsync("https://gateway.invalid/v1", "key");
        _fake.Incomplete = true;
        await gateway.RefreshAsync(default);
        Assert.Empty(slots.RoutedEndpoints);
        _fake.Incomplete = false;
        await gateway.RefreshAsync(default);
        Assert.Equal(2, slots.RoutedEndpoints.Count);
        _fake.Offline = true;
        await gateway.RefreshAsync(default);
        Assert.Empty(slots.RoutedEndpoints);
    }
}
