using Shoggoth.Core.Events;
using Shoggoth.Core.Llm;

namespace Shoggoth.Core.Slots;

public sealed partial class SlotManager
{
    // Один адресный POST на загрузку в пределах модели и владельца. Как и _running,
    // этот словарь меняется под _gate. Между разными клиентами резерв держит шлюз.
    private readonly Dictionary<string, ModelLoad> _loads = [];

    private sealed class ModelLoad(Waiter first, Grant grant, TimeSpan confirmationTimeout) : IAsyncDisposable
    {
        public Waiter First { get; } = first;
        public Grant Grant { get; } = grant;
        public TimeSpan ConfirmationTimeout { get; } = confirmationTimeout;
        public TaskCompletionSource Confirmed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CancellationTokenSource Stop { get; } = new();
        private Task _stopping = Task.CompletedTask;
        public ModelLoadException? Failure { get; private set; }

        public void Fail(ModelLoadException error)
        {
            if (Failure is not null) return;
            Failure = error;
            // Не исполняем обработчики отмены HTTP под блокировкой диспетчера.
            _stopping = Stop.CancelAsync();
        }

        public async ValueTask DisposeAsync()
        {
            try { await _stopping; }
            finally { Stop.Dispose(); }
        }
    }

    private GatewayDevice? BoundDevice(Waiter wait, Grant grant)
    {
        if (_capacity?.Source != grant.Key.Source || !Current(wait.Endpoint)) return null;
        var needs = WithActiveWindow(wait);
        return _capacity.Devices.FirstOrDefault(d => d.Id == grant.Key.Id
            && d.Generation == grant.Device.Generation && d.Owner == grant.Device.Owner
            && d.Owner == wait.Endpoint.GatewayOwner
            && needs.Fits(d, wait.Endpoint, wait.Substitute));
    }

    private ModelLoadException? CheckLoad(Waiter wait, Grant grant, out GatewayDevice? device)
    {
        device = BoundDevice(wait, grant);
        if (device is null)
            return new("Во время загрузки изменился исполнитель или параметры модели.");
        var state = device.Models[wait.Endpoint.Model].LoadState;
        if (state is ModelLoadState.Loading or ModelLoadState.Ready)
            grant.ObservedLoad = true;
        return state switch
        {
            ModelLoadState.Loadable when grant.ObservedLoad => new("Загрузка модели прервана. Исполнитель снова ожидает запуска."),
            ModelLoadState.Paused => new("Владелец приостановил загрузку модели."),
            ModelLoadState.Failed => new("Исполнитель сообщил об ошибке загрузки модели."),
            ModelLoadState.Legacy => new("Шлюз перестал подтверждать состояние загрузки модели."),
            _ => null
        };
    }

    private void ObserveLoads()
    {
        foreach (var load in _loads.Values)
        {
            if (load.Failure is not null) continue;
            var endpoint = load.First.Endpoint;
            if (!_gatewayEnabled || !endpoint.Enabled || !endpoint.GatewayOnline || !_endpoints.Contains(endpoint))
                load.Fail(new("Маршрут отключён во время загрузки модели."));
            else if (Ready)
            {
                if (CheckLoad(load.First, load.Grant, out var device) is { } error)
                    load.Fail(error);
                else if (device!.Models[endpoint.Model].LoadState == ModelLoadState.Ready)
                    load.Confirmed.TrySetResult();
                else if (load.Confirmed.Task.IsCompleted)
                    load.Fail(new("После загрузки модель снова недоступна."));
            }
        }
    }

    // Первый фрагмент может прийти до очередного опроса capacity. Запрашиваем
    // свежий снимок, не повторяя POST и не отдавая непроверенный ответ агенту.
    private async Task ConfirmLoadAsync(ModelLoad load, CancellationToken token)
    {
        if (!load.Confirmed.Task.IsCompleted)
        {
            SafeEvents.Invoke(RefreshRequested);
            try { await load.Confirmed.Task.WaitAsync(load.ConfirmationTimeout, token); }
            catch (TimeoutException) { throw new ModelLoadException("Истёк срок подтверждения загрузки модели."); }
        }
        lock (_gate)
        {
            if (load.Failure is { } failure) throw failure;
            if (!Ready || BoundDevice(load.First, load.Grant)?.Models[load.First.Endpoint.Model].LoadState
                != ModelLoadState.Ready)
                throw new ModelLoadException("Шлюз не подтвердил готовность исполнителя после загрузки.");
        }
    }

    private bool TryGrantBoundDevice(Waiter wait, Grant bound)
    {
        var error = CheckLoad(wait, bound, out var device);
        if (error is not null)
        {
            wait.Ready.TrySetException(error);
            return true;
        }
        if (!device!.Available || !device.Models[wait.Endpoint.Model].Ready || _running.Contains(bound.Key))
            return false;
        return Admit(wait, new Grant(bound.Key, device));
    }

    private bool Admit(Waiter wait, Grant grant)
    {
        if (wait.Admission?.TryAcquire() == false) return false;
        _running.Add(grant.Key);
        if (grant.Cold)
        {
            grant.Load = new ModelLoad(wait, grant, _capacity!.Lifetime);
            _loads.Add(wait.Endpoint.Id, grant.Load);
        }
        wait.Ready.SetResult(grant);
        return true;
    }

    private void EndLoad(Grant grant)
    {
        if (grant.Load is not { } load) return;
        _loads.Remove(load.First.Endpoint.Id);
        if (load.Confirmed.Task.IsCompletedSuccessfully && load.Failure is null) return;
        // Не позволяем ожидающим начать ещё одну загрузку по старому снимку.
        foreach (var wait in _pending.Where(w => ReferenceEquals(w.Bound, grant)).ToArray())
        {
            _pending.Remove(wait);
            wait.Ready.TrySetException(load.Failure ?? new ModelLoadException("Загрузка модели прервана."));
        }
    }
}
