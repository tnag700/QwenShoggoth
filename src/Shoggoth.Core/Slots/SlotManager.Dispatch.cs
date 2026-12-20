using System.Diagnostics;
using System.Runtime.CompilerServices;
using Shoggoth.Core.Events;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Runtime;

namespace Shoggoth.Core.Slots;

public sealed partial class SlotManager
{
    // Все коллекции защищены _gate. Намерение до первой генерации влияет на выбор
    // модели, но не мешает PriorityGate и диспетчеру отдать место более срочной работе.
    private readonly record struct DeviceKey(string Source, string Id);
    private sealed class Grant(DeviceKey key, GatewayDevice device, bool cold = false)
    {
        public DeviceKey Key { get; } = key;
        public GatewayDevice Device { get; } = device;
        public bool Cold { get; } = cold;
        // К уже идущей загрузке присоединяемся со снимком loading, к собственной — с loadable.
        public bool ObservedLoad { get; set; } = !cold;
        public ModelLoad? Load { get; set; }
    }
    private sealed record Waiter(ServerEndpoint Endpoint, TurnRequirements Needs, bool Substitute,
        int Priority, string? Agent, CancellationToken Token, PriorityGate? Admission)
    {
        public TaskCompletionSource<Grant> Ready { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Grant? Bound { get; set; }
    }

    private readonly Dictionary<SlotLeaseLlmClient, DeviceKey?> _starting = [];
    private readonly HashSet<DeviceKey> _running = [];
    private readonly Dictionary<DeviceKey, DateTimeOffset> _lastUse = [];
    /// <summary>EWMA длительности успешного хода по устройству — первичный ключ выбора: сначала самые быстрые.</summary>
    private readonly Dictionary<DeviceKey, double> _latency = [];
    private readonly List<Waiter> _pending = [];
    private GatewayCapacity? _capacity;
    private DateTimeOffset _requirePollAfter;
    private string? _lastDecision;
    public string? LastDecision { get { lock (_gate) return _lastDecision; } }
    public bool HasFreshCapacity { get { lock (_gate) return Ready; } }
    public event Action? RefreshRequested;

    private bool Ready => _capacity is { Fresh: true } c && c.Started > _requirePollAfter;

    private Grant? FindDevice(ServerEndpoint endpoint, TurnRequirements needs, bool substitute, bool preview,
        SlotLeaseLlmClient? current = null)
    {
        if (!Ready) return null;
        var source = _capacity!.Source;
        var canLoad = !_loads.ContainsKey(endpoint.Id) && !DevicesOf(endpoint).Any(d =>
            d.Models.GetValueOrDefault(endpoint.Model)?.LoadState == ModelLoadState.Loading);
        return DevicesOf(endpoint)
            .Where(d => needs.Fits(d, endpoint, substitute))
            .Where(d => d.Available && d.Models[endpoint.Model].Ready ||
                canLoad && d.Models[endpoint.Model].LoadState == ModelLoadState.Loadable)
            .Select(d => new Grant(new DeviceKey(source, d.Id), d, !d.Models[endpoint.Model].Ready))
            .Where(g => !_running.Contains(g.Key) && (!preview ||
                !_starting.Any(pair => pair.Key != current && pair.Value == g.Key)))
            .OrderBy(g => g.Cold)
            .ThenBy(g => _latency.GetValueOrDefault(g.Key, double.PositiveInfinity))
            .ThenBy(g => g.Device.Models.Count)
            .ThenBy(g => _lastUse.GetValueOrDefault(g.Key))
            .ThenBy(g => g.Key.Id, StringComparer.Ordinal)
            .FirstOrDefault();
    }

    /// <summary>Устройства endpoint'а: только свой владелец (null — без привязки).</summary>
    private IEnumerable<GatewayDevice> DevicesOf(ServerEndpoint endpoint) =>
        _capacity!.Devices.Where(d => d.Owner == endpoint.GatewayOwner);

    /// <summary>Скоростной EWMA устройства; обновление после успешного хода.</summary>
    private void ReportLatency(DeviceKey key, double milliseconds)
    {
        lock (_gate)
        {
            _latency[key] = _latency.TryGetValue(key, out var prev)
                ? prev * 0.5 + milliseconds * 0.5
                : milliseconds;
        }
    }

    private TurnRequirements? Candidate(ServerEndpoint baseline, ServerEndpoint route, string? pin,
        TurnRequirements needs)
    {
        var profile = ModelProfiles.Find(baseline) ?? new();
        var original = needs.ForProfile(baseline, profile);
        if (route == baseline) return original;
        if (baseline.Id == pin || !baseline.ExactRouting || string.IsNullOrWhiteSpace(profile.SubstitutionGroup)
            || ModelProfiles.Find(route) is not { } target || target.SubstitutionGroup != profile.SubstitutionGroup)
            return null;
        var alternate = needs.ForProfile(route, target);
        if (alternate.Output < original.Output ||
            !string.IsNullOrEmpty(original.Effort) && alternate.Effort != original.Effort) return null;
        return alternate;
    }

    private bool HasAdmission(ServerEndpoint route, SlotLeaseLlmClient? current = null)
    {
        var gate = _gates[route.Id];
        if (current?.HeldGate == gate) return true;
        return gate.Active + _starting.Keys.Count(c => c != current && c.ServerId == route.Id && !c.IsSlotHeld) < gate.Capacity;
    }

    private (ServerEndpoint Route, Grant? Preview, bool Substitute) SelectExact(
        ServerEndpoint baseline, string? pin, TurnRequirements needs, IReadOnlyList<ServerEndpoint> ordered)
    {
        foreach (var route in ordered)
        {
            if (!route.ExactRouting || !HasAdmission(route)
                || Candidate(baseline, route, pin, needs) is not { } candidate) continue;
            bool substitute = route != baseline;
            var preview = FindDevice(route, candidate, substitute, preview: true);
            if (preview is null) continue;
            var status = preview.Cold ? "загрузка по запросу" : "свободный исполнитель";
            _lastDecision = substitute
                ? $"AUTO · {baseline.Model} → {route.Model} · группа {ModelProfiles.Find(baseline)?.SubstitutionGroup} · {status}"
                : $"{(pin is null ? "AUTO" : "Закреплено")} · {route.Model} · {status}";
            return (route, preview, substitute);
        }
        _lastDecision = $"{baseline.Model} · ожидание совместимого исполнителя в Shoggoth";
        return (baseline, null, false);
    }

    private bool Current(ServerEndpoint endpoint) =>
        endpoint.Enabled && Allows(endpoint) && _endpoints.Contains(endpoint);

    private void OnAdmissionReleased()
    {
        lock (_gate) Dispatch();
    }

    private void Dispatch()
    {
        ObserveLoads();
        foreach (var wait in PriorityGate.ByPriority(_pending, w => w.Priority).ToArray())
        {
            if (wait.Token.IsCancellationRequested)
                wait.Ready.TrySetCanceled(wait.Token);
            else if (!wait.Endpoint.Enabled || !_gatewayEnabled || !wait.Endpoint.GatewayOnline
                || !_endpoints.Contains(wait.Endpoint))
                wait.Ready.TrySetException(new InvalidOperationException("Маршрут шлюза изменён."));
            else if (!Ready || !TryCompleteWaiter(wait)) continue;
            _pending.Remove(wait);
        }
    }

    private bool TryCompleteWaiter(Waiter wait)
    {
        if (wait.Bound is { } bound) return TryGrantBoundDevice(wait, bound);
        // Пока запрос ждал, могли измениться профиль или окно модели в снимке шлюза.
        var needs = WithActiveWindow(wait);
        var devices = DevicesOf(wait.Endpoint);
        if (!devices.Any(d => needs.Fits(d, wait.Endpoint, wait.Substitute)))
        {
            var withoutHistory = needs with { Prompt = 0 };
            wait.Ready.TrySetException(devices.Any(d =>
                withoutHistory.Fits(d, wait.Endpoint, wait.Substitute))
                ? new GatewayContextException(wait.Endpoint.Model)
                : new InvalidOperationException(
                    $"Нет исполнителя {wait.Endpoint.Model}, поддерживающего параметры запроса."));
            return true;
        }
        var grant = FindDevice(wait.Endpoint, needs, wait.Substitute, preview: false);
        if (grant is not null) return Admit(wait, grant);
        if (_loads.TryGetValue(wait.Endpoint.Id, out var load))
        {
            wait.Bound = load.Grant;
            return TryGrantBoundDevice(wait, load.Grant);
        }
        var compatible = devices.Where(d => needs.Fits(d, wait.Endpoint, wait.Substitute)).ToArray();
        var loading = compatible.FirstOrDefault(d =>
            d.Models[wait.Endpoint.Model].LoadState == ModelLoadState.Loading);
        if (loading is not null)
            wait.Bound = new Grant(new DeviceKey(_capacity!.Source, loading.Id), loading);
        else if (compatible.All(d => d.Models[wait.Endpoint.Model].LoadState
            is ModelLoadState.Failed or ModelLoadState.Paused))
        {
            wait.Ready.TrySetException(new ModelLoadException("Загрузка модели приостановлена или завершилась ошибкой."));
            return true;
        }
        return false;
    }

    private async Task<Grant> WaitForDevice(Waiter wait, SlotLeaseLlmClient client)
    {
        lock (_gate)
        {
            _starting.Remove(client);
            _pending.Add(wait);
            Dispatch();
            if (!wait.Ready.Task.IsCompleted)
                _lastDecision = $"{wait.Endpoint.Model} · локальная очередь · приоритет {wait.Priority}";
        }
        NotifyQueueChanged();
        try { return await wait.Ready.Task.WaitAsync(wait.Token); }
        catch (OperationCanceledException)
        {
            ModelLoad? abandonedLoad = null;
            lock (_gate)
            {
                if (!_pending.Remove(wait) && wait.Ready.Task.IsCompletedSuccessfully)
                {
                    var abandoned = wait.Ready.Task.Result;
                    _running.Remove(abandoned.Key);
                    EndLoad(abandoned);
                    abandonedLoad = abandoned.Load;
                    if (wait.Admission is not null) wait.Admission.Release();
                    else Dispatch();
                }
            }
            if (abandonedLoad is not null) await abandonedLoad.DisposeAsync();
            throw;
        }
        finally { NotifyQueueChanged(); }
    }

    private TurnRequirements WithActiveWindow(Waiter wait)
    {
        var endpoint = wait.Endpoint;
        return wait.Needs with { ContextLimit = ModelProfiles.Find(endpoint)?.ContextFor(endpoint) ?? endpoint.ContextLimit };
    }

    private void ValidateGrant(Waiter wait, Grant grant)
    {
        lock (_gate)
        {
            wait.Token.ThrowIfCancellationRequested();
            // Владелец устройства должен совпадать с владельцем endpoint'а: если слот
            // переназначили другому владельцу, отправлять на него нельзя (изоляция пула).
            if (!Ready || BoundDevice(wait, grant) is not { } device
                || (grant.Cold
                    ? device.Models[wait.Endpoint.Model].LoadState != ModelLoadState.Loadable
                    : !device.Available || !device.Models[wait.Endpoint.Model].Ready))
                throw new InvalidOperationException("Снимок слотов изменился до отправки.");
        }
    }

    private void ReturnDevice(Grant grant, bool conflict)
    {
        lock (_gate)
        {
            if (conflict) _requirePollAfter = DateTimeOffset.UtcNow;
            EndLoad(grant);
            _running.Remove(grant.Key);
            _lastUse[grant.Key] = DateTimeOffset.UtcNow;
            Dispatch();
        }
        SafeEvents.Invoke(RefreshRequested);
        if (grant.Cold) NotifyQueueChanged();
    }

    internal sealed partial class SlotLeaseLlmClient
    {
        internal ServerEndpoint Endpoint { get; }
        internal bool Substitute { get; set; }
        internal TurnRequirements? Requirements { get; set; }
        internal TurnRetryBudget Retries { get; set; } = new();

        private async IAsyncEnumerable<LlmChunk> AddressedAsync(LlmRequest request,
            [EnumeratorCancellation] CancellationToken token)
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
            var retries = _holdSlot ? Retries : new TurnRetryBudget();
            var timeout = _manager.SlotWaitTimeout;
            var started = Stopwatch.GetTimestamp();
            budget.CancelAfter(timeout);
            var admitted = IsSlotHeld;
            try
            {
                var needs = TurnRequirements.Actual(request, Requirements);
                var retryDelay = TimeSpan.Zero;
                SlotRejectedException? lastRejection = null;
                while (true)
                {
                    var wait = new Waiter(Endpoint, needs, Substitute, _slotPriority, _agentId,
                        budget.Token, admitted ? null : _gate);
                    Grant grant;
                    var queued = Stopwatch.GetTimestamp();
                    try { grant = await _manager.WaitForDevice(wait, this); }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested)
                    {
                        throw Timeout(lastRejection);
                    }

                    var grantedAt = Stopwatch.GetTimestamp();

                    SlotRejectedException? rejection = null;
                    try
                    {
                        var waited = Stopwatch.GetElapsedTime(queued);
                        if (!admitted)
                        {
                            admitted = true;
                            if (_holdSlot) Interlocked.Exchange(ref _slotHeld, 1);
                            if (_agentId is not null) _manager.Usage.Acquire(_agentId, _serverId, _gate.Capacity);
                        }
                        var assignment = new ExactSlot(grant.Device.Id, grant.Device.Generation,
                            () =>
                            {
                                CheckServerPermission();
                                _manager.ValidateGrant(wait, grant);
                            }, request.MarkDispatch,
                            () =>
                            {
                                request.ReportDispatch?.Invoke(_serverId, Endpoint.Model, waited, retryDelay);
                                var load = grant.Cold ? ", загрузка по запросу" : "";
                                ReportRoute?.Invoke($"{_serverId} (владелец {grant.Device.Owner}, слот {grant.Device.Id}{load})");
                            })
                        { LoadModel = grant.Cold };
                        var addressed = request with { Assignment = assignment, Model = Endpoint.Model,
                            AllowImages = wait.Needs.Images, ReportGatewayPosition = null };
                        using var loading = grant.Load is { } load
                            ? CancellationTokenSource.CreateLinkedTokenSource(token, load.Stop.Token) : null;
                        var streamToken = loading?.Token ?? token;
                        await using var stream = _inner.StreamAsync(addressed, streamToken).GetAsyncEnumerator(streamToken);
                        var received = false;
                        while (true)
                        {
                            bool moved;
                            try
                            {
                                moved = await stream.MoveNextAsync();
                                if (grant.Load is { } pending)
                                {
                                    streamToken.ThrowIfCancellationRequested();
                                    if (!received) await _manager.ConfirmLoadAsync(pending, streamToken);
                                }
                            }
                            catch (SlotRejectedException ex) when (!received)
                            {
                                assignment.Complete();
                                rejection = ex;
                                // Запрос на загрузку нельзя переназначить другому устройству.
                                if (grant.Cold) throw;
                                break;
                            }
                            catch (OperationCanceledException) when (!assignment.Started && !token.IsCancellationRequested
                                && budget.IsCancellationRequested)
                            {
                                throw Timeout(lastRejection);
                            }
                            catch (Exception ex) when (assignment.Started)
                            {
                                if (grant.Load?.Failure is { } failure && !token.IsCancellationRequested)
                                    throw new UnknownGenerationException(failure);
                                if (!token.IsCancellationRequested && ex is HttpRequestException or IOException
                                    or LlmStreamTimeoutException or LlmStreamTruncatedException
                                    or OperationCanceledException or LlmHttpStatusException { StatusCode: >= 500 or 408 })
                                    _manager.ReportFailure(_serverId);
                                throw new UnknownGenerationException(ex, token);
                            }
                            if (!moved)
                            {
                                assignment.Complete(keepMarker: request.KeepDispatchUntilStepSaved);
                                _manager.ReportLatency(grant.Key, Stopwatch.GetElapsedTime(grantedAt).TotalMilliseconds);
                                _manager.ReportSuccess(_serverId);
                                yield break;
                            }
                            received = true;
                            yield return stream.Current;
                        }
                    }
                    finally
                    {
                        _manager.ReturnDevice(grant, rejection is not null);
                        if (grant.Load is { } finished) await finished.DisposeAsync();
                    }
                    ReleasePerStream();
                    token.ThrowIfCancellationRequested();
                    lastRejection = rejection;
                    if (!retries.CanRetry) throw rejection;
                    var delay = retries.NextDelay(rejection.Delay);
                    var remaining = timeout - Stopwatch.GetElapsedTime(started);
                    if (retries.Policy.Mode == RetryModes.Persistent && retries.Remaining < remaining)
                    {
                        remaining = retries.Remaining;
                        if (remaining > TimeSpan.Zero) budget.CancelAfter(remaining);
                    }
                    if (remaining <= TimeSpan.Zero) throw rejection;
                    try
                    {
                        var paused = Stopwatch.GetTimestamp();
                        // Если Retry-After выходит за срок, дождаться отмены или таймаута, не повторять раньше.
                        await Task.Delay(delay >= remaining ? System.Threading.Timeout.InfiniteTimeSpan : delay, budget.Token);
                        retryDelay = Stopwatch.GetElapsedTime(paused);
                    }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested)
                    {
                        throw rejection;
                    }
                }
            }
            finally
            {
                lock (_manager._gate) _manager._starting.Remove(this);
                ReleasePerStream();
            }

            void ReleasePerStream()
            {
                if (_holdSlot || !admitted) return;
                admitted = false;
                if (_agentId is not null) _manager.Usage.Release(_agentId, _serverId);
                _gate.Release();
            }
        }

        private Exception Timeout(SlotRejectedException? lastRejection) =>
            lastRejection is not null ? lastRejection :
                new SlotWaitTimeoutException($"Истекло время ожидания свободного исполнителя {_serverId}.");
    }
}
