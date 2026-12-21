using System.Net;
using System.Text.Json;
using Shoggoth.Core.Events;

namespace Shoggoth.Infrastructure.Llm;

public sealed partial class OpenAiLlmClient
{
    private const string QueueHeader = "X-Shoggoth-Queue-Id";

    // Стратегия наблюдения за очередью шлюза (gateway queue): первый опрос —
    // сразу после постановки в очередь, затем поллинг позиции; дедлайн чтения
    // статуса — чтобы зависший GET не держал наблюдателя вечно.
    private static readonly TimeSpan FirstProbeDelay = TimeSpan.FromMilliseconds(750);
    private static readonly TimeSpan QueuePollInterval = TimeSpan.FromMilliseconds(1500);
    private static readonly TimeSpan QueueStatusReadTimeout = TimeSpan.FromSeconds(2);

    // Билет отслеживает позицию одного POST и не защищает от повторной отправки.
    // Обычные серверы и запросы без наблюдателя сохраняют исходный протокол.
    private async Task<HttpResponseMessage> SendForStreamAsync(
        HttpRequestMessage request, Action<int?>? report, CancellationToken token)
    {
        const HttpCompletionOption headers = HttpCompletionOption.ResponseHeadersRead;
        if (!_gateway || report is null)
            return await _http.SendAsync(request, headers, token);

        var ticket = Guid.NewGuid().ToString("N");
        request.Headers.Add(QueueHeader, ticket);
        var response = _http.SendAsync(request, headers, token);
        if (response.IsCompleted) return await response;

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var observer = ObserveQueueAsync(ticket, report, stop.Token);
        try { return await response; }
        finally
        {
            stop.Cancel();
            await observer;
        }
    }

    private async Task ObserveQueueAsync(string ticket, Action<int?> report, CancellationToken token)
    {
        int? previous = null;
        try
        {
            // Быстрые ответы не требуют опроса. До первого waiting статус
            // unknown возможен, пока шлюз читает тело POST. Срок ограничен
            // самим POST. После waiting потеря билета снимает позицию.
            await Task.Delay(FirstProbeDelay, token);
            while (true)
            {
                var status = await ReadQueueAsync(ticket, token);
                if (status.State == "unknown" && previous is null)
                {
                    await Task.Delay(QueuePollInterval, token);
                    continue;
                }
                if (status.State != "waiting" || status.Position is null) return;
                if (previous != status.Position)
                {
                    previous = status.Position;
                    SafeEvents.Invoke(report, previous);
                }
                await Task.Delay(QueuePollInterval, token);
            }
        }
        // Диагностика необязательна. Ошибка GET не влияет на выдачу слота,
        // повторы генерации, состояние здоровья сервера или ошибку самого POST.
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException
            or IOException or JsonException or InvalidOperationException) { }
        finally
        {
            if (previous.HasValue) SafeEvents.Invoke(report, (int?)null);
        }
    }

    private async Task<(string? State, int? Position)> ReadQueueAsync(string ticket, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(QueueStatusReadTimeout);
        using var request = new HttpRequestMessage(HttpMethod.Get, "queue");
        request.Headers.Add(QueueHeader, ticket);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
        if (response.StatusCode != HttpStatusCode.OK) return default; // в т.ч. старый шлюз
        await response.Content.LoadIntoBufferAsync(1024, deadline.Token);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(deadline.Token));
        var root = doc.RootElement;
        if (!root.TryGetProperty("state", out var state)) return default;
        if (state.GetString() == "unknown") return ("unknown", null);
        if (state.GetString() != "waiting"
            || !root.TryGetProperty("position", out var place) || !place.TryGetInt32(out int position)
            || position is < 1 or > 32
            || !root.TryGetProperty("ahead", out var earlier) || !earlier.TryGetInt32(out int ahead)
            || ahead != position - 1) return default;
        return ("waiting", position);
    }
}
