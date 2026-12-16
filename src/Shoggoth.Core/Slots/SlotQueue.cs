using Shoggoth.Core.Events;

namespace Shoggoth.Core.Slots;

/// <summary>Позиция среди ожидающих. Уже занятые слоты в неё не входят.</summary>
public sealed record SlotWait(string ServerId, bool Gateway, int Position)
{
    public int Ahead => Position - 1;
    public string Label => $"{(Gateway ? "На шлюзе" : "В Shoggoth")} · место {Position} · впереди {Ahead}";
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
            foreach (var (stream, wait) in _gatewayWaits)
                if (stream.AgentId == agentId) return wait;
            var ordered = PriorityGate.ByPriority(_pending, w => w.Priority);
            if (ordered.FirstOrDefault(w => w.Agent == agentId) is { } own)
            {
                if (!Ready) return null;
                var compatible = _capacity!.Devices.Where(d =>
                    own.Needs.Fits(d, own.Endpoint, own.Substitute)).ToArray();
                var ahead = ordered.TakeWhile(w => w != own)
                    .Count(w => compatible.Any(d => w.Needs.Fits(d, w.Endpoint, w.Substitute)));
                return new(own.Endpoint.Id, false, ahead + 1);
            }
            foreach (var (serverId, gate) in _gates)
                if (gate.PositionOf(agentId) is int position) return new(serverId, false, position);
            return null;
        }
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
