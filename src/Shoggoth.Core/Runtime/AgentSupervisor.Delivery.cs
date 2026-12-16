using Shoggoth.Core.Agents;
using Shoggoth.Core.Board;
using Shoggoth.Core.Events;
using Stage = Shoggoth.Core.Board.TaskStatus;

namespace Shoggoth.Core.Runtime;

public sealed partial class AgentSupervisor
{
    private string FormatDeliveryReport(string text)
    {
        var cards = _kanban.List();
        return DeliveryReport.Format(text, _kanban.Builds?.Current,
            cards.Count > 0 && cards.All(c => c.Status == Stage.Done));
    }

    /// <summary>Один сигнал на фактический возврат, без новых сообщений на каждом опросе.</summary>
    public void ReconcileDelivery(BuildProof proof, bool wake = true, TaskCard? reviewing = null)
    {
        if (proof.RuntimePassed != false || proof.Success) return;
        var reopened = _kanban.InvalidateFailedDelivery(proof, reviewing);
        foreach (var group in reopened.GroupBy(DeliveryOwner))
        {
            if (group.Key is not { } target) continue;
            var ids = string.Join(", ", group.Select(c => c.Id));
            var reason = ProjectBuildMonitor.Describe(proof);
            if (reason.Length > 720) reason = reason[..720];
            var message = $"[Проверка результата] Возврат в работу — {ids}. " +
                "Поручите исправление причины и повторите check_build. " +
                "Сообщение проверяющей программы приведено ниже.\n" + reason;
            if (!TryNotifyOwner(target, message, wake) && DirectorId is { } director && director != target)
                TryNotifyOwner(director, message, wake);
        }
    }

    private bool TryNotifyOwner(AgentId id, string message, bool wake)
    {
        try
        {
            var entry = _inbox.EnqueueMessage(id, message, Actors.System);
            SafeEvents.AppendAfterCommit(_events, entry, "сбой проверки результата");
            SafeEvents.Invoke(SessionsChanged, OnEventError);
            if (wake) Wake(id);
            return true;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or KeyNotFoundException)
        {
            OnEventError(ex);
            return false;
        }
    }

    private AgentId? DeliveryOwner(TaskCard card)
    {
        if (ManagedTeams && card.Assignee is { } actor && FindSession(actor) is { } worker)
        {
            if (!worker.Killed && worker.Profile.EffectiveRole == AgentRole.Manager) return actor;
            if (worker.Agent.SpawnedBy is { } lead && FindSession(lead) is { } supervisor
                && supervisor.Profile.EffectiveRole == AgentRole.Manager && !supervisor.Killed)
                return lead;
        }
        return DirectorId;
    }
}
