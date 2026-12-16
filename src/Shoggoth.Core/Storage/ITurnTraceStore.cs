using Shoggoth.Core.Runtime;

namespace Shoggoth.Core.Storage;

/// <summary>Необязательный журнал сводок в хранилище проекта.</summary>
public interface ITurnTraceStore
{
    IReadOnlyList<TurnTrace> LoadTurns(string agentId);
    void SaveTurns(string agentId, IReadOnlyList<TurnTrace> turns);
}
