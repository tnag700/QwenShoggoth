using System.Diagnostics;
using Shoggoth.Core.Security;

namespace Shoggoth.Core.Llm;

/// <summary>Нет маршрута, если генерация не дошла до отправки запроса.</summary>
public sealed record GenerationTrace(
    string? ServerId, string? Model, bool Gateway, int Attempts, double DurationMs,
    int? PromptTokens, int? CompletionTokens, long OutputChars,
    double? LocalWaitMs, double? GatewayWaitMs, double? RetryWaitMs)
{
    public int NetworkRetries { get; init; }
    public int AddressedRetries { get; init; }
}

/// <summary>
/// Срок жизни — одно перечисление стрима. Наблюдатель шлюза завершается до возврата
/// из SendForStreamAsync. Интервалы могут пересекаться с общей длительностью запроса.
/// </summary>
internal sealed class GenerationObservation(Action<GenerationTrace> publish) : IDisposable
{
    private readonly long _started = Stopwatch.GetTimestamp();
    private string? _serverId;
    private string? _model;
    private bool _gateway;
    private int _networkRetries, _addressedDispatches;
    private long _outputChars;
    private int? _promptTokens, _completionTokens;
    private double? _localWaitMs, _gatewayWaitMs, _retryWaitMs;
    private long? _waitingSince;

    public void Dispatch(string serverId, string? model, bool gateway)
    {
        _serverId = SecretRedactor.Redact(serverId);
        _model = model is null ? null : SecretRedactor.Redact(model);
        _gateway = gateway;
    }

    public void Addressed(string serverId, string model, TimeSpan localWait, TimeSpan retryWait)
    {
        // Первая адресная отправка уточняет маршрут. Каждая следующая допустима
        // только после подтверждённого 409, потеря связи такого сигнала не даёт.
        _addressedDispatches++;
        Dispatch(serverId, model, true);
        _localWaitMs = _localWaitMs.GetValueOrDefault() + localWait.TotalMilliseconds;
        if (retryWait > TimeSpan.Zero) RetryPaused(retryWait);
    }

    public void Observe(LlmChunk chunk)
    {
        _outputChars += (chunk.Text?.Length ?? 0) + (chunk.ArgumentsDelta?.Length ?? 0);
        if (chunk is { Kind: LlmChunkKind.Final, Usage: { } usage })
        {
            _promptTokens = usage.ReportedPrompt;
            _completionTokens = usage.ReportedCompletion;
        }
    }

    public void LocalWait(TimeSpan elapsed) => _localWaitMs = elapsed.TotalMilliseconds;
    public void NetworkRetried() => _networkRetries++;
    public void RetryPaused(TimeSpan elapsed) => _retryWaitMs = _retryWaitMs.GetValueOrDefault() + elapsed.TotalMilliseconds;

    public void GatewayPosition(int? position)
    {
        if (position > 0) _waitingSince ??= Stopwatch.GetTimestamp();
        else if (_waitingSince is long started)
        {
            _gatewayWaitMs = _gatewayWaitMs.GetValueOrDefault() + Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            _waitingSince = null;
        }
    }

    public void Dispose()
    {
        GatewayPosition(null);
        var addressedRetries = Math.Max(0, _addressedDispatches - 1);
        var attempts = (_serverId is null ? 0 : 1) + _networkRetries + addressedRetries;
        publish(new GenerationTrace(_serverId, _model, _gateway, attempts,
            Stopwatch.GetElapsedTime(_started).TotalMilliseconds, _promptTokens, _completionTokens,
            _outputChars, _localWaitMs, _gatewayWaitMs, _retryWaitMs)
        {
            NetworkRetries = _networkRetries, AddressedRetries = addressedRetries
        });
    }
}
