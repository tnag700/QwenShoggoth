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
    private sealed record Grant(DeviceKey Key, GatewayDevice Device);
    private sealed record Waiter(ServerEndpoint Endpoint, TurnRequirements Needs, bool Substitute,
        int Priority, string? Agent, CancellationToken Token, PriorityGate? Admission)
    {
        public TaskCompletionSource<Grant> Ready { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly Dictionary<SlotLeaseLlmClient, DeviceKey?> _starting = [];
    private readonly HashSet<DeviceKey> _running = [];
    private readonly Dictionary<DeviceKey, DateTimeOffset> _lastUse = [];
    private readonly List<Waiter> _pending = [];
    private GatewayCapacity? _capacity;
    private DateTimeOffset _requirePollAfter;
    private string? _lastDecision;
    public string? LastDecision { get { lock (_gate) return _lastDecision; } }
    public bool HasFreshCapacity { get { lock (_gate) return Ready; } }
    public event Action? RefreshRequested;

    private bool Ready => _capacity is { Fresh: true } c && c.Started > _requirePollAfter;

    private Grant? FindDevice(ServerEndpoint endpoint, TurnRequirements needs, bool substitute, bool preview)
    {
        if (!Ready) return null;
        var source = _capacity!.Source;
        return _capacity.Devices
            .Where(d => d.Available && needs.Fits(d, endpoint, substitute))
            .Select(d => new Grant(new DeviceKey(source, d.Id), d))
            .Where(g => !_running.Contains(g.Key) && (!preview || !_starting.Values.Contains(g.Key)))
            .OrderBy(g => g.Device.Models.Count)
            .ThenBy(g => _lastUse.GetValueOrDefault(g.Key))
            .ThenBy(g => g.Key.Id, StringComparer.Ordinal)
            .FirstOrDefault();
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

    private bool HasAdmission(ServerEndpoint route)
    {
        var gate = _gates[route.Id];
        return gate.Active + _starting.Keys.Count(c => c.ServerId == route.Id && !c.IsSlotHeld) < gate.Capacity;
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
            _lastDecision = substitute
                ? $"AUTO · {baseline.Model} → {route.Model} · группа {ModelProfiles.Find(baseline)?.SubstitutionGroup} · свободный исполнитель"
                : $"{(pin is null ? "AUTO" : "Закреплено")} · {route.Model} · свободный исполнитель";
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
        foreach (var wait in PriorityGate.ByPriority(_pending, w => w.Priority).ToArray())
        {
            if (wait.Token.IsCancellationRequested)
                wait.Ready.TrySetCanceled(wait.Token);
            else if (!wait.Endpoint.Enabled || !_gatewayEnabled || !wait.Endpoint.GatewayOnline
                || !_endpoints.Contains(wait.Endpoint))
                wait.Ready.TrySetException(new InvalidOperationException("Маршрут шлюза изменён."));
            else if (!Ready) continue;
            else if (!_capacity!.Devices.Any(d => wait.Needs.Fits(d, wait.Endpoint, wait.Substitute)))
            {
                var withoutHistory = wait.Needs with { Prompt = 0 };
                wait.Ready.TrySetException(_capacity.Devices.Any(d =>
                    withoutHistory.Fits(d, wait.Endpoint, wait.Substitute))
                    ? new GatewayContextException(wait.Endpoint.Model)
                    : new InvalidOperationException(
                        $"Нет исполнителя {wait.Endpoint.Model}, поддерживающего параметры запроса."));
            }
            else if (FindDevice(wait.Endpoint, wait.Needs, wait.Substitute, preview: false) is { } grant)
            {
                if (wait.Admission?.TryAcquire() == false) continue;
                _running.Add(grant.Key);
                wait.Ready.SetResult(grant);
            }
            else continue;
            _pending.Remove(wait);
        }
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
            lock (_gate)
            {
                if (!_pending.Remove(wait) && wait.Ready.Task.IsCompletedSuccessfully)
                {
                    _running.Remove(wait.Ready.Task.Result.Key);
                    if (wait.Admission is not null) wait.Admission.Release();
                    else Dispatch();
                }
            }
            throw;
        }
        finally { NotifyQueueChanged(); }
    }

    private TurnRequirements WithActiveWindow(TurnRequirements needs, ServerEndpoint endpoint) =>
        needs with { ContextLimit = ModelProfiles.Find(endpoint)?.ContextFor(endpoint) ?? endpoint.ContextLimit };

    private void ValidateGrant(Waiter wait, Grant grant)
    {
        lock (_gate)
        {
            wait.Token.ThrowIfCancellationRequested();
            var actual = WithActiveWindow(wait.Needs, wait.Endpoint);
            if (!Current(wait.Endpoint) || !Ready || _capacity!.Source != grant.Key.Source
                || !_capacity.Devices.Any(d => d.Id == grant.Key.Id && d.Available
                    && d.Generation == grant.Device.Generation && actual.Fits(d, wait.Endpoint, wait.Substitute)))
                throw new InvalidOperationException("Снимок слотов изменился до отправки.");
        }
    }

    private void ReturnDevice(Grant grant, bool conflict)
    {
        lock (_gate)
        {
            if (conflict) _requirePollAfter = DateTimeOffset.UtcNow;
            _running.Remove(grant.Key);
            _lastUse[grant.Key] = DateTimeOffset.UtcNow;
            Dispatch();
        }
        SafeEvents.Invoke(RefreshRequested);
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
                var needs = _manager.WithActiveWindow(TurnRequirements.Actual(request, Requirements), Endpoint);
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
                        if (lastRejection is not null) throw lastRejection;
                        throw Timeout();
                    }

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
                            () => _manager.ValidateGrant(wait, grant), request.MarkDispatch,
                            request.ReportDispatch is { } report
                                ? () => report(_serverId, Endpoint.Model, waited, retryDelay) : null);
                        var addressed = request with { Assignment = assignment, Model = Endpoint.Model,
                            AllowImages = wait.Needs.Images, ReportGatewayPosition = null };
                        await using var stream = _inner.StreamAsync(addressed, token).GetAsyncEnumerator(token);
                        var received = false;
                        while (true)
                        {
                            bool moved;
                            try { moved = await stream.MoveNextAsync(); }
                            catch (SlotRejectedException ex) when (!received)
                            {
                                assignment.Complete();
                                rejection = ex;
                                break;
                            }
                            catch (OperationCanceledException) when (!assignment.Started && !token.IsCancellationRequested
                                && budget.IsCancellationRequested && lastRejection is not null)
                            {
                                throw lastRejection;
                            }
                            catch (Exception ex) when (assignment.Started)
                            {
                                if (!token.IsCancellationRequested && ex is HttpRequestException or IOException
                                    or LlmStreamTimeoutException or LlmStreamTruncatedException
                                    or OperationCanceledException or LlmHttpStatusException { StatusCode: >= 500 or 408 })
                                    _manager.ReportFailure(_serverId);
                                throw new UnknownGenerationException(ex);
                            }
                            if (!moved)
                            {
                                assignment.Complete();
                                _manager.ReportSuccess(_serverId);
                                yield break;
                            }
                            received = true;
                            yield return stream.Current;
                        }
                    }
                    finally { _manager.ReturnDevice(grant, rejection is not null); }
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

        private SlotWaitTimeoutException Timeout() =>
            new($"Истекло время ожидания свободного исполнителя {_serverId}.");
    }
}
