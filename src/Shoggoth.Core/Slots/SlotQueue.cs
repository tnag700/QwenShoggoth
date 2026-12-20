using Shoggoth.Core.Events;

namespace Shoggoth.Core.Slots;

/// <summary>Позиция среди ожидающих. Уже занятые слоты в неё не входят.</summary>
public sealed record SlotWait(string ServerId, bool Gateway, int Position)
{
    // Загрузка уже назначена, места в очереди у неё нет.
    public string? Loading { get; init; }
    public string? LoadingPhase { get; init; }
    public int Ahead => Math.Max(0, Position - 1);
    public string Label => Loading ?? $"{(Gateway ? "На шлюзе" : "В Shoggoth")} · место {Position} · впереди {Ahead}";
}

public sealed partial class SlotManager
{
    // Агент может вести ход и компакцию одновременно. Позднее завершение одного
    // стрима не должно снять показания другого.
    private readonly Dictionary<GatewayWait, SlotWait> _gatewayWaits = [];

    public event Action? QueueChanged;

    public int WaitingFor(string serverId)
    {
        lock (_gate)
            return (_gates.GetValueOrDefault(serverId)?.WaitCount ?? 0)
                + _pending.Count(wait => wait.Endpoint.Id == serverId);
    }

    public SlotWait? QueueFor(string agentId)
    {
        lock (_gate)
        {
            foreach (var load in _loads.Values)
                if (load.First.Agent == agentId && LoadingStatus(load.First, load.Grant) is { } status)
                    return status;
            foreach (var (stream, wait) in _gatewayWaits)
                if (stream.AgentId == agentId) return wait;
            var ordered = PriorityGate.ByPriority(_pending, w => w.Priority);
            if (ordered.FirstOrDefault(w => w.Agent == agentId) is { } own)
            {
                if (!Ready) return null;
                if (own.Bound is { } bound && LoadingStatus(own, bound) is { } loading) return loading;
                var ownNeeds = WithActiveWindow(own);
                // Соперники — устройства и ожидающие своего владельца: endpoint'ы
                // других владельцев не делят с ним пул (адресный режим).
                var compatible = _capacity!.Devices.Where(d =>
                    d.Owner == own.Endpoint.GatewayOwner
                    && ownNeeds.Fits(d, own.Endpoint, own.Substitute)).ToArray();
                if (compatible.Length == 0) return null;
                var ahead = ordered.TakeWhile(w => w != own)
                    .Count(w =>
                    {
                        var needs = WithActiveWindow(w);
                        return w.Endpoint.GatewayOwner == own.Endpoint.GatewayOwner
                            && compatible.Any(d => needs.Fits(d, w.Endpoint, w.Substitute));
                    });
                return new(own.Endpoint.Id, false, ahead + 1);
            }
            foreach (var (serverId, gate) in _gates)
                if (gate.PositionOf(agentId) is int position) return new(serverId, false, position);
            return null;
        }
    }

    private SlotWait? LoadingStatus(Waiter wait, Grant grant)
    {
        if (!Ready || BoundDevice(wait, grant) is not { } device) return null;
        var model = device.Models[wait.Endpoint.Model];
        if (model.LoadState is not (ModelLoadState.Loadable or ModelLoadState.Loading)) return null;
        var owner = device.Owner is null ? "Без привязки" : "@" + device.Owner;
        var phase = model.LoadState == ModelLoadState.Loadable ? "Ожидание загрузки" : model.LoadLabel;
        return new SlotWait(wait.Endpoint.Id, true, 0)
        {
            LoadingPhase = phase,
            Loading = $"{owner} · {device.Id} · {wait.Endpoint.Model} · {phase}"
        };
    }

    private void NotifyQueueChanged() => SafeEvents.Invoke(QueueChanged);

    private sealed class GatewayWait(SlotManager manager, string serverId, string agentId) : IDisposable
    {
        public string AgentId { get; } = agentId;

        public void Update(int? position)
        {
            lock (manager._gate)
            {
                if (position is > 0)
                {
                    if (manager._gatewayWaits.TryGetValue(this, out var old) && old.Position == position) return;
                    manager._gatewayWaits[this] = new(serverId, true, position.Value);
                }
                else if (!manager._gatewayWaits.Remove(this)) return;
            }
            manager.NotifyQueueChanged();
        }

        public void Dispose() => Update(null);
    }
}
