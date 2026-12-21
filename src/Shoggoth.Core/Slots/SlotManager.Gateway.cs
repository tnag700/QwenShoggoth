namespace Shoggoth.Core.Slots;

public sealed partial class SlotManager
{
    // Два независимых выключателя способа подключения (config/routing.json,
    // RoutingConfig): комбинация — это старый трёхпозиционный ServerRoute
    // (вкл+выкл = Напрямую, выкл+вкл = Гейтвей, вкл+вкл = Оба).
    private bool _directEnabled = true;
    private bool _gatewayEnabled = true;
    private bool? _gatewayCompatibility;
    private DateTimeOffset _lastPollStarted;

    public bool DirectEnabled { get { lock (_gate) return _directEnabled; } }
    public bool GatewayEnabled { get { lock (_gate) return _gatewayEnabled; } }

    /// <summary>Для наблюдения сохраняем строки с устаревшими показаниями, но не допускаем их к отправке.</summary>
    public IReadOnlyList<ServerEndpoint> MonitoredEndpoints
    {
        get { lock (_gate) return _endpoints.Where(InSelectedMode).ToArray(); }
    }

    /// <summary>Каждый физический исполнитель входит в снимок один раз, независимо от числа моделей.</summary>
    public (int Free, int Total)? GatewayAvailability(string? model = null)
    {
        lock (_gate)
        {
            if (!Ready) return null;
            var capacity = _capacity!;
            var total = 0;
            var free = 0;
            foreach (var device in capacity.Devices)
            {
                if (model is not null && !device.Models.ContainsKey(model)) continue;
                total++;
                if (device.Available && !_running.Contains(new(capacity.Source, device.Id))) free++;
            }
            return (free, total);
        }
    }

    /// <summary>Серверы для выбора в текущем режиме. Для сохранения настроек нужен полный список Endpoints.</summary>
    public IReadOnlyList<ServerEndpoint> RoutedEndpoints
    {
        get
        {
            lock (_gate)
            {
                return _endpoints.Where(Allows).ToArray();
            }
        }
    }

    /// <summary>Переключает способы подключения; хотя бы один обязан остаться включённым.</summary>
    public void SetRouting(bool direct, bool gateway)
    {
        if (!direct && !gateway)
            throw new ArgumentException("Хотя бы один способ подключения должен быть включён.");
        lock (_gate)
        {
            if (_directEnabled == direct && _gatewayEnabled == gateway) return;
            _directEnabled = direct;
            if (_gatewayEnabled && !gateway) InvalidateGateway();
            _gatewayEnabled = gateway;
            Dispatch();
            foreach (var endpoint in _endpoints)
            {
                if (!Allows(endpoint))
                {
                    _gates[endpoint.Id].RejectWaiters();
                }
            }
        }
    }

    private bool InSelectedMode(ServerEndpoint endpoint) =>
        endpoint.GatewayOnline && (endpoint.GatewayManaged ? _gatewayEnabled : _directEnabled);

    private bool Allows(ServerEndpoint endpoint) =>
        InSelectedMode(endpoint) && (!endpoint.ExactRouting || _capacity is { Fresh: true });

    private bool IsCurrentEndpoint(ServerEndpoint endpoint)
    {
        lock (_gate) return Current(endpoint);
    }

    public void InvalidateGateway()
    {
        lock (_gate)
        {
            _capacity = null;
            _requirePollAfter = DateTimeOffset.UtcNow;
        }
    }

    public void SwitchGatewayMode(bool? compatibility = null)
    {
        lock (_gate)
        {
            if (_starting.Count != 0 || _running.Count != 0 || _pending.Count != 0 ||
                _endpoints.Any(e => e.GatewayManaged && (_gates[e.Id].Active != 0 || _gates[e.Id].WaitCount != 0)))
                throw new InvalidOperationException("Сначала завершите работу и освободите аренды шлюза.");
            _gatewayCompatibility = compatibility ?? _gatewayCompatibility;
            SyncGateway([]);
        }
    }

    private bool RouteAllows(string serverId)
    {
        lock (_gate)
        {
            var endpoint = _endpoints.Find(e => e.Id == serverId);
            return endpoint is null || Allows(endpoint);
        }
    }

    // Регистрация в очереди и смена маршрута исключают друг друга.
    // Само ожидание идёт вне лока SlotManager.
    private Task AcquireForRouteAsync(string serverId, PriorityGate gate, int priority, string? agentId, CancellationToken token)
    {
        lock (_gate)
        {
            if (!RouteAllows(serverId))
            {
                throw new InvalidOperationException("Маршрут изменён. Выберите сервер заново.");
            }
            return gate.AcquireAsync(priority, agentId, token);
        }
    }

    /// <summary>Применяет целый снимок шлюза, сохраняя аренды, пины и ручные выключатели.</summary>
    public void SyncGateway(IReadOnlyList<(ServerEndpoint Endpoint, int Free)> snapshot,
        GatewayCapacity? capacity = null) => TrySyncGateway(snapshot, capacity, capacity?.Started);

    public bool TrySyncGateway(IReadOnlyList<(ServerEndpoint Endpoint, int Free)> snapshot,
        GatewayCapacity? capacity, DateTimeOffset? started)
    {
        // Ошибка в последней строке не должна оставить частично применённый снимок.
        foreach (var (endpoint, free) in snapshot)
        {
            if (!endpoint.GatewayManaged || endpoint.MaxParallel < 1 || free < 0 || free > endpoint.MaxParallel)
                throw new ArgumentException("Некорректный снимок шлюза", nameof(snapshot));
        }

        bool notifyLoading;
        lock (_gate)
        {
            started = capacity?.Started ?? started;
            if (started is not null && (!_gatewayEnabled || started <= _requirePollAfter
                || started < _lastPollStarted)) return false;
            // Устаревший ответ старого протокола не должен вернуть общий пул.
            if (snapshot.Count > 0 && _gatewayCompatibility is bool compatibility
                && (compatibility != (capacity is null) || snapshot.Any(s => s.Endpoint.ExactRouting == compatibility)))
                return false;
            if (started is { } time) _lastPollStarted = time;
            if (capacity is null && _capacity is not null) InvalidateGateway();
            _capacity = capacity;
            var seen = new HashSet<string>();
            foreach (var (next, free) in snapshot)
            {
                var existing = _endpoints.Find(e => e.Id == next.Id);
                if (existing is { GatewayManaged: false } ||
                    _endpoints.Any(e => !e.GatewayManaged && e.BaseUrl.TrimEnd('/') == next.BaseUrl))
                    continue;

                if (existing is null)
                {
                    AddEndpoint(next);
                }
                else
                {
                    // При смене ключа не переиспользуем клиента со старыми учётными данными.
                    if (existing.ApiKey != next.ApiKey || existing.BaseUrl != next.BaseUrl ||
                        existing.ExactRouting != next.ExactRouting)
                    {
                        next.Enabled = existing.Enabled;
                        next.OutputLimit = existing.OutputLimit;
                        _endpoints[_endpoints.IndexOf(existing)] = next;
                        _onClientEvict?.Invoke(existing.BaseUrl);
                    }
                    else
                    {
                        existing.MaxParallel = next.MaxParallel;
                        existing.ContextLimit = next.ContextLimit;
                        existing.GatewayHints = next.GatewayHints;
                        existing.Vision = next.Vision;
                        existing.GatewayOwner = next.GatewayOwner;
                        existing.GatewayOnline = true;
                    }
                }
                seen.Add(next.Id);
                _gates[next.Id].OnRelease = next.ExactRouting ? OnAdmissionReleased : null;
                if (next.ExactRouting) _gates[next.Id].Capacity = next.MaxParallel;
                else _gates[next.Id].UpdateRemoteCapacity(next.MaxParallel, free);
            }

            foreach (var old in _endpoints.Where(e => e.GatewayManaged && !seen.Contains(e.Id)))
            {
                old.GatewayOnline = false;
                old.GatewayHints = [];
                _gates[old.Id].RejectWaiters();
                _gates[old.Id].UpdateRemoteCapacity(0, 0);
            }
            notifyLoading = _loads.Count != 0 || _pending.Any(w => w.Bound is not null);
            Dispatch();
        }
        if (notifyLoading) NotifyQueueChanged();
        return true;
    }
}
