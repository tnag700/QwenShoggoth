using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Shoggoth.Core.IO;
using Shoggoth.Core.Security;
using Shoggoth.Core.Slots;

namespace Shoggoth.Host;

public sealed record GatewayProvider(string? Owner, string Summary)
{
    public string Caption => string.Join(" · ", new[] { Owner, Summary }.Where(s => !string.IsNullOrEmpty(s)));
}

public sealed record GatewayModel(string Id, string Model, int Context, int Physical, int Free,
    int QueueLimit, int QueueFree, int Queued, GatewayProvider[]? Providers = null)
{
    public string[]? Servers => Providers?.Select(p => p.Summary).Where(s => s.Length > 0).Distinct().ToArray();
    public string Owners => string.Join(", ", (Providers ?? []).Select(p => p.Owner).OfType<string>().Distinct());
}

public sealed record GatewayStatus(string Url, string Message, IReadOnlyList<GatewayModel> Models,
    DateTimeOffset? Started = null, DateTimeOffset? Received = null, bool Failed = false,
    int? Addressable = null);

/// <summary>Один источник динамических моделей на хост. Снимки не попадают в servers.json.</summary>
public sealed class GatewayDiscovery : BackgroundService
{
    private sealed record Source(string Url, string ApiKey);
    private readonly SlotManager _slots;
    private readonly RoutingConfig _routing;
    private readonly string _file;
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _sync = new(1, 1);
    private Source? _source;
    private int _failures;
    private readonly object _state;
    private readonly SemaphoreSlim _refresh = new(0, 1);
    private sealed record Poll(List<GatewayModel> Models, DateTimeOffset Started,
        bool Compatibility, GatewayDevice[]? Devices, string? Error = null);

    /// <summary>
    /// Интервал опроса шлюза capacity. Тот же интервал декларируется в статусе
    /// UI — строка берётся из этой константы, чтобы не разойтись.
    /// </summary>
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(5);

    /// <summary>Таймаут одного HTTP-запроса к шлюзу (capacity/servers — лёгкие GET).</summary>
    private static readonly TimeSpan HttpRequestTimeout = TimeSpan.FromSeconds(5);

    /// <summary>Кап буфера ответа capacity/servers (списки моделей невелики).</summary>
    private const int MaxResponseBufferBytes = 1024 * 1024;

    /// <summary>Сколько опросов подряд без ответа — объявить шлюз недоступным.</summary>
    private const int MaxPollFailures = 3;

    /// <summary>
    /// ConfigureAsync/DisconnectAsync сами меняют routing (включают/выключают
    /// способ) — OnRoutingChanged на их Set() не должен запускать лишний
    /// RefreshAsync: снимок уже применён внутри, а двойной прогон тратил бы
    /// счётчик _failures (гейтвей «отваливался» на отказ раньше времени).
    /// </summary>
    private bool _routingSelfChange;
    public GatewayStatus Status { get; private set; } = new("", "Не подключён", []);
    public event Action? Changed;

    public GatewayDiscovery(SlotManager slots, RoutingConfig routing, string file, HttpMessageHandler? handler = null)
    {
        _slots = slots;
        _routing = routing;
        _state = routing.SyncRoot;
        _file = file;
        _http = new HttpClient(handler ?? new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        {
            Timeout = HttpRequestTimeout,
            MaxResponseContentBufferSize = MaxResponseBufferBytes,
        };
        routing.Changed += OnRoutingChanged;
        _slots.RefreshRequested += RequestRefresh;
        if (!File.Exists(file)) return;
        try
        {
            var stored = JsonSerializer.Deserialize<Source>(File.ReadAllText(file));
            if (stored is null) return;
            _source = Validate(stored.Url, stored.ApiKey);
            Status = new(_source.Url, _routing.GatewayEnabled ? "Получаем список моделей…" : "Опрос приостановлен", []);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            Status = new("", "Проверьте config/gateway.json", []);
        }
    }

    private static Source Validate(string url, string key)
    {
        if (!Uri.TryCreate(url?.Trim().TrimEnd('/'), UriKind.Absolute, out var uri)
            || (uri.Scheme != "https" && !(uri.Scheme == "http" && uri.IsLoopback))
            || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0
            || !uri.AbsolutePath.EndsWith("/v1", StringComparison.Ordinal))
            throw new ArgumentException("Нужен HTTPS-адрес шлюза с окончанием /v1.");
        if (string.IsNullOrWhiteSpace(key) || key.Any(char.IsWhiteSpace))
            throw new ArgumentException("Нужен ключ харнеса без Bearer.");
        SecretRedactor.Register(key);
        return new Source(uri.AbsoluteUri, key);
    }

    public async Task ConfigureAsync(string url, string key, CancellationToken ct = default)
    {
        await _sync.WaitAsync(ct);
        try
        {
            var source = Validate(url, key.Trim());
            long version;
            lock (_state) version = _routing.Version;
            var models = await FetchAsync(source, ct);
            lock (_state)
            {
                if (version != _routing.Version || models.Compatibility != _routing.Compatibility) return;
                AtomicFile.WriteAllText(_file, JsonSerializer.Serialize(source));
                _source = source;
                if (!_routing.GatewayEnabled) SetRouting(_routing.DirectEnabled, true);
                if (!Apply(source, models)) return;
            }
        }
        finally { _sync.Release(); }
        Changed?.Invoke();
    }

    private void SetRouting(bool direct, bool gateway)
    {
        _routingSelfChange = true;
        try { _routing.Set(direct, gateway); }
        finally { _routingSelfChange = false; }
    }

    public async Task DisconnectAsync()
    {
        await _sync.WaitAsync();
        try
        {
            lock (_state)
            {
                File.Delete(_file);
                _source = null;
                SetRouting(true, false);
                _slots.SyncGateway([]);
                Status = new("", "Не подключён", []);
            }
        }
        finally { _sync.Release(); }
        Changed?.Invoke();
    }

    /// <summary>Реакция на переключение способов: выключенный шлюз гасит снимок, включённый — переподхватывает.</summary>
    private void OnRoutingChanged()
    {
        // Собственные переключения Configure/Disconnect уже обслуживаются там
        // (см. _routingSelfChange) — лишний опрос не нужен.
        lock (_state)
        {
            if (_routingSelfChange) return;
            _slots.InvalidateGateway();
            if (!_routing.GatewayEnabled)
            {
                _slots.SyncGateway([]);
                Status = _source is { } source
                    ? new(source.Url, "Опрос приостановлен (способ выключен)", [])
                    : Status;
            }
        }
        if (_routing.GatewayEnabled) _ = RefreshAsync(default);
        Changed?.Invoke();
    }

    private void RequestRefresh()
    {
        lock (_state)
            if (_refresh.CurrentCount == 0) _refresh.Release();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            await RefreshAsync(stoppingToken);
            await _refresh.WaitAsync(RefreshInterval, stoppingToken);
        }
    }

    public async Task RefreshAsync(CancellationToken ct)
    {
        await _sync.WaitAsync(ct);
        try
        {
            if (_source is not { } source) return;
            long version;
            lock (_state)
            {
                if (!_routing.GatewayEnabled) return;
                version = _routing.Version;
            }
            try
            {
                var poll = await FetchAsync(source, ct);
                lock (_state)
                {
                    if (version != _routing.Version || !_routing.GatewayEnabled || poll.Compatibility != _routing.Compatibility)
                        return;
                    if (!Apply(source, poll)) return;
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is
                HttpRequestException or TaskCanceledException or JsonException or InvalidDataException)
            {
                lock (_state)
                {
                    if (version != _routing.Version || !_routing.GatewayEnabled) return;
                    _slots.InvalidateGateway();
                    bool denied = ex is HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden };
                    if (denied || ++_failures >= MaxPollFailures)
                    {
                        _slots.SyncGateway([]);
                        Status = new(source.Url, denied ? "Проверьте ключ шлюза" : "Шлюз недоступен. Повторяем подключение",
                            [], Received: Status.Received, Failed: true);
                    }
                    else Status = Status with { Failed = true, Message = _routing.Compatibility
                        ? "Нет связи. Показаны последние данные"
                        : "Адресная отправка недоступна. Показаны последние данные." };
                }
            }
        }
        finally { _sync.Release(); }
        Changed?.Invoke();
    }

    private static int Count(JsonElement item, string name, int min = 0, int max = 4096)
    {
        if (!item.TryGetProperty(name, out var field) || field.ValueKind != JsonValueKind.Number ||
            !field.TryGetInt32(out int n) || n < min || n > max) throw new InvalidDataException("Неверная ёмкость");
        return n;
    }

    // Large, optional diagnostics must not delay the periodic capacity updates.
    public async Task<string> GetServersAsync(CancellationToken ct = default)
    {
        var source = _source;
        if (source is null || !_routing.GatewayEnabled)
            throw new InvalidOperationException("Шлюз отключён или выключен");
        using var request = new HttpRequestMessage(HttpMethod.Get, source.Url + "/servers");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", source.ApiKey);
        using var response = await _http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        using var payload = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct));
        if (source != _source || !payload.RootElement.TryGetProperty("servers", out var servers)
            || servers.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Сведения о серверах недоступны");
        return JsonSerializer.Serialize(servers, new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.Create(System.Text.Unicode.UnicodeRanges.All)
        });
    }

    private async Task<Poll> FetchAsync(Source source, CancellationToken ct)
    {
        var started = DateTimeOffset.UtcNow;
        var compatibility = _routing.Compatibility;
        using var req = new HttpRequestMessage(HttpMethod.Get, source.Url + "/capacity");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", source.ApiKey);
        using var res = await _http.SendAsync(req, ct);
        res.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await res.Content.ReadAsByteArrayAsync(ct),
            new JsonDocumentOptions { AllowDuplicateProperties = false });
        if (json.RootElement.ValueKind != JsonValueKind.Object || !json.RootElement.TryGetProperty("models", out var rows)
            || rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() > 256)
            throw new InvalidDataException("Не получен список моделей");
        var summaries = ServerSummaries(json.RootElement);
        var models = new List<GatewayModel>();
        var seen = new HashSet<string>();
        foreach (var row in rows.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Object || !row.TryGetProperty("id", out var id)
                || id.ValueKind != JsonValueKind.String || id.GetString() is not { Length: > 0 and <= 160 } model
                || model.Any(char.IsControl) || !seen.Add(model))
                throw new InvalidDataException("Неизвестный идентификатор модели");
            int physical = Count(row, "total_slots", 1);
            int waiting = Count(row, "phantom_slots");
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(source.Url + "\n" + model));
            var label = new string(model.Where(c => char.IsAsciiLetterOrDigit(c) || c == '-').Take(32).ToArray());
            string endpointId = "gw-" + label + "-" + Convert.ToHexStringLower(hash)[..10];
            models.Add(new(endpointId, model, Count(row, "n_ctx", 512, 4194304), physical,
                Count(row, "free_slots", 0, physical), waiting, Count(row, "free_phantom_slots", 0, waiting),
                Count(row, "queued"), summaries.GetValueOrDefault(model)?.ToArray()));
        }
        if (compatibility) return new(models, started, true, null);
        if (!json.RootElement.TryGetProperty("slotRouting", out var protocol) ||
            protocol.ValueKind != JsonValueKind.Number || !protocol.TryGetInt32(out int version) || version != 1)
            return new(models, started, false, null,
                "Адресная отправка недоступна. Обновите шлюз или включите режим совместимости.");
        try { return new(models, started, false, GatewayDevices.Read(json.RootElement, models)); }
        catch (InvalidDataException ex) { return new(models, started, false, null, ex.Message); }
    }

    // Подсказки для интерфейса не участвуют в проверке возможностей.
    private static Dictionary<string, List<GatewayProvider>> ServerSummaries(JsonElement capacity)
    {
        var result = new Dictionary<string, List<GatewayProvider>>(StringComparer.Ordinal);
        if (!capacity.TryGetProperty("slots", out var slots) || slots.ValueKind != JsonValueKind.Array) return result;
        static string? Field(JsonElement node, string key) =>
            node.ValueKind == JsonValueKind.Object && node.TryGetProperty(key, out var value)
            && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 and <= 200 } s
            && !s.Any(char.IsControl) ? s : null;
        foreach (var slot in slots.EnumerateArray())
        {
            if (Field(slot, "model") is not { } primary) continue;
            // Older gateways do not report owners. Only an explicit null means an unlinked device.
            string? owner = null;
            if (slot.TryGetProperty("owner", out var account) && account.ValueKind == JsonValueKind.Null)
                owner = "Без привязки";
            else if (Field(slot, "owner") is { Length: >= 3 and <= 32 } name
                && char.IsAsciiLetterOrDigit(name[0]) && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-'))
                owner = "@" + name;

            var engine = Field(slot, "engine") ?? Field(slot, "protocol");
            var description = Field(slot, "description");
            void Include(string id, string? note)
            {
                var summary = string.Join(" · ", new[] { engine, description, note }.Where(s => s != null));
                if (owner == null && summary.Length == 0) return;
                var provider = new GatewayProvider(owner, summary);
                if (!result.TryGetValue(id, out var entries)) result[id] = entries = [];
                if (entries.Count < 32 && !entries.Contains(provider)) entries.Add(provider);
            }
            if (slot.TryGetProperty("models", out var models) && models.ValueKind == JsonValueKind.Array)
            {
                foreach (var model in models.EnumerateArray().Take(16))
                    if (Field(model, "id") is { } id) Include(id, Field(model, "description"));
            }
            else Include(primary, null);
        }
        return result;
    }

    private bool Apply(Source source, Poll poll)
    {
        if (poll.Error is { } reason)
        {
            if (!_slots.TrySyncGateway([], null, poll.Started)) return false;
            Status = new(source.Url, reason, [], poll.Started, Status.Received, true);
            return true;
        }

        // Ответ удалённого сервера не может перенаправить Bearer на произвольный URL.
        var root = source.Url[..^3];
        var received = DateTimeOffset.UtcNow;
        var capacity = poll.Devices is null ? null :
            new GatewayCapacity(source.Url, poll.Started, received, RefreshInterval * 2, poll.Devices);
        var routes = new List<(ServerEndpoint, int)>();
        foreach (var m in poll.Models)
        {
            var devices = poll.Devices?.Where(d => d.Models.ContainsKey(m.Model)).ToArray();
            if (devices?.Length == 0) continue;
            string encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(m.Model))
                .TrimEnd('=').Replace('+', '-').Replace('/', '_');
            routes.Add((new ServerEndpoint
            {
                GatewayManaged = true,
                ExactRouting = !poll.Compatibility,
                GatewayHints = m.Servers ?? [],
                Id = m.Id,
                BaseUrl = $"{root}/p/{encoded}/v1",
                Model = m.Model,
                MaxParallel = devices?.Length ?? m.Physical + m.QueueLimit,
                Vision = devices?.Any(d => d.ImageTransport && d.Models[m.Model].Vision == true) == true,
                ContextLimit = m.Context,
                ApiKey = source.ApiKey
            }, devices?.Count(d => d.Available) ?? m.Free + m.QueueFree));
        }
        if (!_slots.TrySyncGateway(routes, capacity, poll.Started)) return false;
        _failures = 0;
        var mode = poll.Compatibility ? "Режим совместимости" : "Адресная отправка v1";
        var message = !poll.Compatibility && routes.Count == 0 && poll.Models.Count > 0
            ? "Адресная отправка недоступна. Обновите коннекторы или включите режим совместимости."
            : $"{mode} · обновлено в {received.LocalDateTime:HH:mm:ss} · каждые {RefreshInterval.TotalSeconds:F0} с";
        Status = new(source.Url, message, poll.Models, poll.Started, received, false, poll.Devices?.Length);
        return true;
    }

    public override void Dispose()
    {
        _routing.Changed -= OnRoutingChanged;
        _slots.RefreshRequested -= RequestRefresh;
        _http.Dispose();
        base.Dispose();
    }
}
