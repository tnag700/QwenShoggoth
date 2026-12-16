using System.Text.Json.Serialization;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Security;
using Shoggoth.Core.Storage;

namespace Shoggoth.Core.Runtime;

public enum TurnStatus { Incomplete, Succeeded, Failed, Canceled, HistoryFailed, StateFailed }

/// <summary>Только метаданные. Null у длительности означает отсутствие наблюдения.</summary>
public sealed record TurnTrace(Guid Id, string AgentId, string? TaskId, DateTimeOffset StartedAt)
{
    [JsonIgnore] public bool Active { get; init; }
    public TurnStatus Outcome { get; init; }
    public bool Canceled { get; init; }
    public double? DurationMs { get; init; }
    public int Attempts { get; init; }
    public int GenerationCount { get; init; }
    public IReadOnlyList<GenerationTrace> Generations { get; init; } = [];
    public long OutputChars { get; init; }
    public int ServerRetries { get; init; }
    public int NetworkRetries { get; init; }
    public int AddressedRetries { get; init; }
    public int OverflowRetries { get; init; }
    public int EmptyRetries { get; init; }
    public int ToolCount { get; init; }
    public long? ToolMs { get; init; }
    public double? LocalWaitMs { get; init; }
    public double? GatewayWaitMs { get; init; }
    public double? RetryWaitMs { get; init; }
}

/// <summary>Публикуем готовые снимки. Единственный писатель — владелец хода до EndTurn.</summary>
internal sealed class TurnJournal
{
    private const int Capacity = 100;
    private volatile TurnTrace[] _recent = [];
    private bool _restorePending;
    public IReadOnlyList<TurnTrace> Recent => _recent;

    public void Restore(ITurnTraceStore? store, string agentId)
    {
        if (store is null) return;
        try
        {
            _recent = _recent.Concat(store.LoadTurns(agentId))
                .Where(t => t?.AgentId == agentId && t.Id != Guid.Empty && t.Generations is not null
                    && t.Generations.All(g => g is not null))
                .DistinctBy(t => t.Id).Take(Capacity).ToArray();
            _restorePending = false;
        }
        catch (Exception) { _restorePending = true; }
    }

    public void Publish(ITurnTraceStore? store, TurnTrace trace)
    {
        _recent = _recent.Where(t => t.Id != trace.Id).Prepend(trace).Take(Capacity).ToArray();
        // Если при старте файл был заблокирован, не перезаписываем непрочитанные ходы.
        if (_restorePending) Restore(store, trace.AgentId);
        if (_restorePending) return;
        try { store?.SaveTurns(trace.AgentId, _recent); }
        catch (Exception) { /* Сводка остаётся в памяти. Не пишем текст ошибки. */ }
    }
}

/// <summary>Один экземпляр на допущенный ход, включая все повторы цикла и миграции.</summary>
internal sealed class TurnRecorder(string agentId, string? taskId)
{
    // У профиля могут быть неограниченные итерации. Счётчики относятся ко всему ходу.
    private const int MaxGenerations = 128;
    private readonly Queue<GenerationTrace> _generations = new();
    private TurnTrace _trace = new(Guid.NewGuid(), agentId,
        taskId is null ? null : SecretRedactor.Redact(taskId), DateTimeOffset.UtcNow);

    public TurnTrace Start => _trace with { Active = true };

    public TurnTrace Finish(TurnStatus status, TimeSpan duration, bool canceled) => _trace with
    {
        Outcome = status, Canceled = canceled, DurationMs = duration.TotalMilliseconds, Generations = _generations.ToArray()
    };

    public GenerationObservation BeginGeneration() => new(RecordGeneration);

    private void RecordGeneration(GenerationTrace generation)
    {
        if (_generations.Count == MaxGenerations) _generations.Dequeue();
        _generations.Enqueue(generation);
        _trace = _trace with
        {
            GenerationCount = _trace.GenerationCount + 1,
            Attempts = _trace.Attempts + generation.Attempts,
            OutputChars = _trace.OutputChars + generation.OutputChars,
            NetworkRetries = _trace.NetworkRetries + generation.NetworkRetries,
            AddressedRetries = _trace.AddressedRetries + generation.AddressedRetries,
            LocalWaitMs = Sum(_trace.LocalWaitMs, generation.LocalWaitMs),
            GatewayWaitMs = Sum(_trace.GatewayWaitMs, generation.GatewayWaitMs),
            RetryWaitMs = Sum(_trace.RetryWaitMs, generation.RetryWaitMs)
        };
    }

    private static double? Sum(double? total, double? sample) =>
        sample is null ? total : total.GetValueOrDefault() + sample.Value;

    public void ToolFinished(long durationMs) => _trace = _trace with
    {
        ToolCount = _trace.ToolCount + 1,
        ToolMs = _trace.ToolMs.GetValueOrDefault() + durationMs
    };

    public void RetryPaused(TimeSpan elapsed) =>
        _trace = _trace with { RetryWaitMs = Sum(_trace.RetryWaitMs, elapsed.TotalMilliseconds) };
    public void ServerRetried() => _trace = _trace with { ServerRetries = _trace.ServerRetries + 1 };
    public void OverflowRetried() => _trace = _trace with { OverflowRetries = _trace.OverflowRetries + 1 };
    public void EmptyRetried() => _trace = _trace with { EmptyRetries = _trace.EmptyRetries + 1 };
}
