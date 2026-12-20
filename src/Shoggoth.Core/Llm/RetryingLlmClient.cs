using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace Shoggoth.Core.Llm;

/// <summary>
/// Сетевой retry с экспоненциальным бэкоффом (DESIGN §5.1, волна 2, P2-5).
/// Повторяются ТОЛЬКО сбои до первого чанка (начавшийся стрим нельзя повторить
/// без дублей контента) и ТОЛЬКО на connection-level: HTTP-статусы (включая 5xx)
/// не ретраятся — overflow-retry живёт уровнем выше (супервайзер, DESIGN §16.1).
/// </summary>
public sealed class RetryingLlmClient : ILlmClient, ITokenCounter
{
    private readonly ILlmClient _inner;
    private readonly int _maxAttempts;
    private readonly TimeSpan _baseDelay;

    public RetryingLlmClient(ILlmClient inner, int maxAttempts = 3, TimeSpan? baseDelay = null)
    {
        _inner = inner;
        _maxAttempts = Math.Max(1, maxAttempts);
        _baseDelay = baseDelay ?? TimeSpan.FromMilliseconds(500);
    }

    /// <summary>Счёт токенов — прозрачно внутреннему клиенту (если умеет).</summary>
    public Task<int?> CountTokensAsync(string text, CancellationToken cancellationToken = default) =>
        _inner is ITokenCounter counter
            ? counter.CountTokensAsync(text, cancellationToken)
            : Task.FromResult<int?>(null);

    public async IAsyncEnumerable<LlmChunk> StreamAsync(
        LlmRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        // Адресными повторами управляет диспетчер слотов. У фоновой задачи
        // после записи маркера даже обрыв до первого чанка не разрешает второй POST.
        if (request.Assignment is not null || request.KeepDispatchUntilStepSaved)
        {
            await foreach (var chunk in _inner.StreamAsync(request, cancellationToken)) yield return chunk;
            yield break;
        }
        for (var attempt = 1; ; attempt++)
        {
            var yieldedAny = false;
            var enumerator = _inner
                .StreamAsync(request, cancellationToken)
                .GetAsyncEnumerator(cancellationToken);
            try
            {
                while (true)
                {
                    bool moved;
                    try
                    {
                        moved = await enumerator.MoveNextAsync();
                    }
                    catch (Exception ex) when (
                        attempt < _maxAttempts && !yieldedAny && IsRetryable(ex, cancellationToken))
                    {
                        // Connection-level сбой до первого чанка — повтор.
                        break;
                    }

                    if (!moved)
                    {
                        yield break; // стрим завершился штатно
                    }

                    yieldedAny = true;
                    yield return enumerator.Current;
                }
            }
            finally
            {
                await enumerator.DisposeAsync();
            }

            // Экспоненциальный бэкофф и новая попытка.
            var started = Stopwatch.GetTimestamp();
            try
            {
                await Task.Delay(
                    TimeSpan.FromMilliseconds(_baseDelay.TotalMilliseconds * Math.Pow(2, attempt - 1)),
                    cancellationToken);
            }
            finally { request.Observation?.RetryPaused(Stopwatch.GetElapsedTime(started)); }
            if (request.RetryAllowed?.Invoke() == false)
                throw new InvalidOperationException("Сервер больше не разрешён. Сетевой повтор отменён.");
            request.Observation?.NetworkRetried();
        }
    }

    private static bool IsRetryable(Exception exception, CancellationToken cancellationToken) =>
        exception switch
        {
            // Сервер ответил (даже 5xx) — повтор того же запроса бессмысленен.
            LlmHttpStatusException or LlmStreamErrorException => false,
            // Отмена пользователя — не сбой.
            OperationCanceledException => !cancellationToken.IsCancellationRequested,
            HttpRequestException => true,         // сеть
            LlmStreamTruncatedException => true,  // обрыв стрима
            LlmStreamTimeoutException => true,    // зависший стрим
            _ => false,
        };
}
