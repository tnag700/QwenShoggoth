using System.Net;
using System.Net.Http.Json;
using Shoggoth.Core.Slots;
using Shoggoth.Infrastructure.Config;

namespace Shoggoth.Host.Tests;

public sealed class GatewayDiscoveryTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("shoggoth-gw-").FullName;
    private const string Url = "https://gateway.invalid/gpu/v1";
    private readonly SlotManager _slots = new([new ServerEndpoint { Id = "manual", BaseUrl = "http://local/v1" }],
        _ => throw new InvalidOperationException());
    private readonly Stub _stub = new();
    private RoutingConfig? _routing;
    private RoutingConfig Routing =>
        _routing ??= new(_slots, Path.Combine(_dir, "routing.json"), Path.Combine(_dir, "gateway.json"));
    // Этот стенд имитирует старый шлюз без slotRouting.
    private GatewayDiscovery Create()
    {
        Routing.SetCompatibility(true);
        return new(_slots, Routing, Path.Combine(_dir, "gateway.json"), _stub);
    }
    public void Dispose() => Directory.Delete(_dir, true);

    private sealed class Stub : HttpMessageHandler
    {
        public int Calls;
        public HttpStatusCode Code = HttpStatusCode.OK;
        public HttpStatusCode ServersCode = HttpStatusCode.OK;
        public object[] Rows = [Row()];
        public object[] Servers = [];
        public object[] Slots = [];
        public static object Row(string id = "test", int free = 1, int phantom = 2, int room = 2) =>
            new
            {
                id,
                n_ctx = 8192,
                total_slots = 1,
                free_slots = free,
                phantom_slots = phantom,
                free_phantom_slots = room,
                queued = phantom - room,
                path = "https://elsewhere.invalid"
            };

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            Calls++;
            Assert.Equal(HttpMethod.Get, req.Method);
            if (req.RequestUri!.AbsoluteUri == Url + "/servers")
            {
                Assert.Equal("Bearer example", req.Headers.Authorization!.ToString());
                return Task.FromResult(new HttpResponseMessage(ServersCode) { Content = JsonContent.Create(new { servers = Servers }) });
            }
            Assert.Equal(Url + "/capacity", req.RequestUri.AbsoluteUri);
            Assert.Equal("Bearer example", req.Headers.Authorization!.ToString());
            return Task.FromResult(new HttpResponseMessage(Code) { Content = JsonContent.Create(new { models = Rows, slots = Slots }) });
        }
    }

    [Fact]
    public async Task OwnersAndNotesFollowEachModelWithoutAddingSlots()
    {
        using var gateway = Create();
        _stub.Rows = [Stub.Row("one"), Stub.Row("two")];
        _stub.Slots = [
            new { owner = "alex", model = "one", engine = "Basalt", description = "Общий",
                models = new[] { new { id = "one", description = "C#" }, new { id = "two", description = "QA" } } },
            new { owner = "sam", model = "two", engine = "Ollama", description = "Тесты" },
            new { owner = "sam", model = "two", engine = "Ollama", description = "Тесты" },
            new { owner = (string?)null, model = "one" },
            new { owner = "<html>", model = "one", description = "a\nb" }
        ];
        await gateway.ConfigureAsync(Url, "example");
        var one = gateway.Status.Models.Single(m => m.Model == "one");
        var two = gateway.Status.Models.Single(m => m.Model == "two");
        Assert.Equal("@alex, Без привязки", one.Owners);
        Assert.Equal("@sam", two.Providers![1].Owner);
        Assert.Equal("@alex, @sam", two.Owners);
        Assert.Equal("Basalt · Общий · C#", Assert.Single(one.Servers!));
        Assert.Equal("@alex · Basalt · Общий · QA", two.Providers[0].Caption);
        Assert.Equal(2, _slots.RoutedEndpoints.Count(e => e.GatewayManaged));
        _stub.Slots = [new { model = "one", engine = "Basalt" }];
        await gateway.RefreshAsync(default);
        Assert.All(gateway.Status.Models, m => Assert.Empty(m.Owners));
    }

    [Fact]
    public async Task SameServerDescriptionAppearsOnEachSelectedModel()
    {
        using var gateway = Create();
        _stub.Rows = [Stub.Row("one"), Stub.Row("two:1")];
        _stub.Slots = [new { engine = "Ollama", model = "one", description = "RX 6700",
            models = new[] { new { id = "one" }, new { id = "two:1" } } }, new { bad = true }];
        await gateway.ConfigureAsync(Url, "example");
        Assert.Equal(2, gateway.Status.Models.Count);
        Assert.All(gateway.Status.Models, m => Assert.Equal("Ollama · RX 6700", Assert.Single(m.Servers!)));
        _stub.Slots = [];
        await gateway.RefreshAsync(default);
        Assert.All(gateway.Status.Models, m => Assert.Null(m.Servers));
    }

    [Fact]
    public async Task ServerDetailsUseOnlyTheConfiguredGatewayAndRespectDirectMode()
    {
        using var gateway = Create();
        _stub.Servers = [new { id = "test", protocol = "ollama", description = "RX 6700",
            details = new { context_length = 32768, model = "qwen:7b" } }];
        await gateway.ConfigureAsync(Url, "example");
        var details = await gateway.GetServersAsync();
        Assert.Contains("32768", details);
        Assert.Contains("qwen:7b", details);
        Routing.Set(true, false);
        int calls = _stub.Calls;
        await Assert.ThrowsAsync<InvalidOperationException>(() => gateway.GetServersAsync());
        Assert.Equal(calls, _stub.Calls);
    }

    [Fact]
    public async Task LegacyGatewayWithoutServerDetailsStillRefreshesCapacityAndRoutesModels()
    {
        using var gateway = Create();
        _stub.ServersCode = HttpStatusCode.NotFound;
        await gateway.ConfigureAsync(Url, "example");
        Routing.Set(false, true);
        var model = Assert.Single(gateway.Status.Models);

        var error = await Assert.ThrowsAsync<HttpRequestException>(() => gateway.GetServersAsync());
        Assert.Equal(HttpStatusCode.NotFound, error.StatusCode);
        Assert.Equal(model, Assert.Single(gateway.Status.Models));
        Assert.Equal(model.Id, Assert.Single(_slots.RoutedEndpoints).Id);

        _stub.Rows = [Stub.Row(free: 0)];
        await gateway.RefreshAsync(default);
        var refreshed = Assert.Single(gateway.Status.Models);
        Assert.Equal(0, refreshed.Free);
        Assert.Equal(model.Id, refreshed.Id);
        Assert.Equal(model.Id, Assert.Single(_slots.RoutedEndpoints).Id);
    }

    [Fact]
    public async Task SwitchKeepsDirectServersAndSkipsGatewayPollingUntilResumed()
    {
        using var gateway = Create();
        await gateway.ConfigureAsync(Url, "example");
        var id = gateway.Status.Models.Single().Id;
        Routing.Set(true, false);
        Assert.Equal("manual", _slots.ResolveEndpoint(id).Id);
        Assert.True(_slots.IsEndpointDisabled(id));
        using var restored = Create();
        Assert.True(Routing.DirectEnabled);
        Assert.False(Routing.GatewayEnabled);
        var calls = _stub.Calls;
        await restored.RefreshAsync(default);
        Assert.Equal(calls, _stub.Calls);
        Assert.Empty(restored.Status.Models);
        Routing.Set(false, true);
        await restored.RefreshAsync(default);
        Assert.Equal(id, Assert.Single(_slots.RoutedEndpoints).Id);
        Assert.Contains(_slots.Endpoints, endpoint => endpoint.Id == "manual");
        Assert.Equal(id, _slots.ResolveEndpoint("manual").Id);
        Assert.Null(_slots.TryResolveFromAllowed(["manual"], 1));
        _stub.Rows = [];
        await restored.RefreshAsync(default);
        Assert.Throws<InvalidOperationException>(() => _slots.ResolveEndpoint(null));
        _stub.Rows = [Stub.Row()];
        Routing.Set(true, true);
        await restored.RefreshAsync(default);
        Assert.Equal(2, _slots.RoutedEndpoints.Count);
        Assert.Equal("manual", _slots.ResolveEndpoint("manual").Id);
        Assert.Equal(id, _slots.ResolveEndpoint(id).Id);
    }

    [Fact]
    public async Task ModelsAreHotAndDoNotPolluteServersJson()
    {
        using var gateway = Create();
        await gateway.ConfigureAsync(Url, "example");
        var first = _slots.Endpoints.Single(e => e.GatewayManaged);
        Assert.Equal("https://gateway.invalid/gpu/p/dGVzdA/v1", first.BaseUrl);
        Assert.Equal(3, first.MaxParallel);
        Assert.Equal(8192, first.ContextLimit);
        var gate = _slots.GetGate(first.Id)!;
        _stub.Rows = [Stub.Row("other"), Stub.Row(phantom: 0, room: 0)];
        await gateway.RefreshAsync(default);
        Assert.Equal(3, _slots.Endpoints.Count);
        Assert.Same(gate, _slots.GetGate(first.Id));
        Assert.Equal(1, gate.Capacity);
        var path = Path.Combine(_dir, "servers.json");
        ServerConfigStore.Save(path, _slots.Endpoints);
        Assert.Equal("manual", Assert.Single(ServerConfigStore.Load(path)).Id);
        Assert.DoesNotContain("example", File.ReadAllText(path));
        _stub.Rows = [];
        await gateway.RefreshAsync(default);
        Assert.Equal("manual", Assert.Single(_slots.Endpoints).Id);
        Assert.True(_slots.IsEndpointDisabled(first.Id));
        _stub.Rows = [Stub.Row()];
        await gateway.RefreshAsync(default);
        Assert.Same(gate, _slots.GetGate(first.Id));
        Assert.False(_slots.IsEndpointDisabled(first.Id));
        await gateway.DisconnectAsync();
        Assert.Single(_slots.Endpoints);
    }

    [Theory]
    [InlineData("http://gateway.invalid/v1")]
    [InlineData("https://user@gateway.invalid/v1")]
    [InlineData("https://gateway.invalid/v1?key=test")]
    [InlineData("https://gateway.invalid/v1#fragment")]
    [InlineData("https://gateway.invalid/v2")]
    public async Task InvalidUrlDoesNotStartPollingOrPersistCredentials(string url)
    {
        using var gateway = Create();
        await Assert.ThrowsAsync<ArgumentException>(() => gateway.ConfigureAsync(url, "example"));
        Assert.Equal(0, _stub.Calls);
        Assert.False(File.Exists(Path.Combine(_dir, "gateway.json")));
        Assert.Equal("manual", Assert.Single(_slots.Endpoints).Id);
    }

    [Fact]
    public async Task InvalidRowsKeepLastValidSnapshotUntilRecovery()
    {
        using var gateway = Create();
        await gateway.ConfigureAsync(Url, "example");
        var first = Assert.Single(gateway.Status.Models);
        _stub.Rows = [Stub.Row("new"), Stub.Row(free: 2)];
        await gateway.RefreshAsync(default);
        Assert.Equal(first, Assert.Single(gateway.Status.Models));
        _stub.Rows = [Stub.Row("new"), Stub.Row("new")];
        await gateway.RefreshAsync(default);
        Assert.Equal(first.Id, _slots.Endpoints.Single(e => e.GatewayManaged).Id);
        _stub.Rows = [Stub.Row("new")];
        await gateway.RefreshAsync(default);
        Assert.Equal("new", Assert.Single(gateway.Status.Models).Model);
        Assert.True(_slots.IsEndpointDisabled(first.Id));
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task RetainsLastSnapshotBrieflyButDropsRevokedCapacityImmediately(HttpStatusCode denied)
    {
        using var gateway = Create();
        await gateway.ConfigureAsync(Url, "example");
        _stub.Code = HttpStatusCode.ServiceUnavailable;
        await gateway.RefreshAsync(default);
        Assert.Equal(2, _slots.Endpoints.Count);
        await gateway.RefreshAsync(default);
        await gateway.RefreshAsync(default);
        Assert.Single(_slots.Endpoints);
        _stub.Code = HttpStatusCode.OK;
        await gateway.RefreshAsync(default);
        Assert.Equal(2, _slots.Endpoints.Count);
        _stub.Code = denied;
        await gateway.RefreshAsync(default);
        Assert.Single(_slots.Endpoints);
    }

    [Fact]
    public async Task DirectorHintsFollowTheLatestCapacitySnapshot()
    {
        using var gateway = Create();
        _stub.Slots = [new { engine = "Basalt", model = "test", description = "Ревью" }];
        await gateway.ConfigureAsync(Url, "example");
        var endpoint = _slots.Endpoints.Single(e => e.GatewayManaged);
        Assert.Equal("Basalt · Ревью", Assert.Single(endpoint.GatewayHints));
        _stub.Slots = [new { engine = "Basalt", model = "test", description = "Планирование" }];
        await gateway.RefreshAsync(default);
        Assert.Equal("Basalt · Планирование", Assert.Single(endpoint.GatewayHints));
        _stub.Slots = [];
        await gateway.RefreshAsync(default);
        Assert.Empty(endpoint.GatewayHints);
    }
}
