using System.Text.Json;
using Shoggoth.Core.Events;
using Shoggoth.Core.Serialization;
using Shoggoth.Core.Slots;
using Shoggoth.Core.Storage;

namespace Shoggoth.Core.Runtime;

/// <summary>
/// Аренда слота на весь ход (SLOT_LIFETIME), вынесена из
/// <see cref="AgentSupervisor"/> (CONSOLIDATION, фронт AgentSupervisor):
/// тёплая аренда прошлого хода, честный фолбэк на доступный endpoint при
/// упавшем пиннутом и ретрай с бэкоффом на «список исчерпан»
/// (SERVER_PREFERENCE, issue #48). Резолв предпочтений и raise
/// SessionsChanged — через делегаты супервайзера; flush staged-деактиваций
/// полок при смене сервера — через <see cref="ShelfManager"/>.
/// </summary>
public sealed class TurnLeaseAcquirer
{
    private readonly SlotManager _slots;
    private readonly Func<AgentSession, ServerSelection> _selectionFor;
    private readonly IAgentStore? _store;
    private readonly IEventLog _events;
    private readonly ShelfManager _shelves;
    private readonly Action _raiseSessionsChanged;

    public TurnLeaseAcquirer(
        SlotManager slots,
        Func<AgentSession, ServerSelection> selectionFor,
        IAgentStore? store,
        IEventLog events,
        ShelfManager shelves,
        Action raiseSessionsChanged)
    {
        _slots = slots;
        _selectionFor = selectionFor;
        _store = store;
        _events = events;
        _shelves = shelves;
        _raiseSessionsChanged = raiseSessionsChanged;
    }

    /// <summary>
    /// Аренда хода с ретраем на «список исчерпан» (SERVER_PREFERENCE): если в
    /// явном списке приоритетов нет доступных серверов, агент ЖДЁТ с бэкоффом
    /// (политика ретраев, issue #48), а не падает на авто-выбор — юзер знает,
    /// какая модель нужна задаче.
    /// </summary>
    public async Task<SlotManager.TurnSlotLease> AcquireWithRetryAsync(
        AgentSession session, TurnRequirements requirements, SlotManager.CompactionStrategy strategy,
        bool skipBusy, RetryPolicySnapshot retryPolicy, CancellationToken cancellationToken)
    {
        var budget = new TurnRetryBudget { Policy = retryPolicy };
        while (true)
        {
            try
            {
                return AcquireOrReuse(session, requirements, strategy, skipBusy);
            }
            catch (ServerListUnavailableException) when (
                budget.CanRetry && !cancellationToken.IsCancellationRequested)
            {
                session.SetWaitingForSlot(true);
                _raiseSessionsChanged();
                try
                {
                    await Task.Delay(budget.NextDelay(), cancellationToken);
                }
                finally
                {
                    session.SetWaitingForSlot(false);
                    _raiseSessionsChanged();
                }
            }
        }
    }

    /// <summary>
    /// Аренда слота на ВЕСЬ ход (SLOT_LIFETIME) + честный фолбэк (CHAT_SLOTS волна 1):
    /// пиннутый endpoint упал — ход уходит на доступный, событие slot.fallback только
    /// при смене цели. В отличие от <see cref="AgentSupervisor.ResolveLlm"/> (per-stream,
    /// для компакции и сервисных вызовов) возвращает <see cref="SlotManager.TurnSlotLease"/>:
    /// слот держится между итерациями хода и освобождается явно по интенту финального ответа.
    /// </summary>
    private SlotManager.TurnSlotLease AcquireOrReuse(
        AgentSession session, TurnRequirements requirements, SlotManager.CompactionStrategy strategy, bool skipBusy)
    {
        var selection = _selectionFor(session);
        var preference = selection.Listed;
        var soft = selection.ExpandList;
        // Тёплую аренду проверяем по тем же условиям нового хода, что и свежую.
        var held = session.TakeHeldSlot();
        if (held is { IsHeld: true })
        {
            if (!selection.Blocked && held.CanReuseForTurn(preference, requirements, strategy, skipBusy, soft)) return held;
            held.Release();
        }

        selection.EnsureAllowed();
        var lease = _slots.AcquireTurnLeaseFromPreference(
            preference, session.Agent.SlotPriority, session.Agent.Id.Value, requirements, strategy, skipBusy, soft);
        try
        {
            RecordServerFallback(session, preference, lease.ServerId);
            return lease;
        }
        catch
        {
            lease.Release();
            throw;
        }
    }

    /// <summary>
    /// Фиксирует endpoint хода в <see cref="AgentSession.LastServerId"/> и пишет событие
    /// slot.fallback, только если список приоритетов задан, фактический endpoint !=
    /// головы списка и цель сменилась с прошлого хода (анти-спам при лежащей голове).
    /// </summary>
    public void RecordServerFallback(
        AgentSession session, IReadOnlyList<string>? preference, string actualServerId)
    {
        var pinned = preference is { Count: > 0 } ? preference[0] : null;
        var previous = session.LastServerId;
        session.LastServerId = actualServerId;

        // TOOL_SHELVES: смена сервера = естественная смена промпта (на новом
        // сервере нет KV-кеша разговора — префилл в любом случае полный).
        // Батчим с ней staged-деактивации полок бесплатно.
        if (previous is not null
            && !string.Equals(previous, actualServerId, StringComparison.Ordinal)
            && _shelves.FlushPending(session))
        {
            _store?.SaveState(SessionRecordMapper.ToRecord(session));
        }

        if (pinned is not null && actualServerId != pinned && previous != actualServerId)
        {
            _events.Append(new DomainEvent
            {
                Type = DomainEventTypes.SlotFallback,
                PayloadJson = JsonSerializer.Serialize(
                    new
                    {
                        agent = session.Agent.Id.Value,
                        pinned,
                        actual = actualServerId,
                    },
                    DomainJson.Options),
                Actor = Actors.System,
            });
        }
    }
}
