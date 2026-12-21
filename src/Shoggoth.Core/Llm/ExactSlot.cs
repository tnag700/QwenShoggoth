namespace Shoggoth.Core.Llm;

/// <summary>Назначение на одну попытку. Маркер фонового задания сохраняется перед SendAsync.</summary>
public sealed class ExactSlot
{
    private readonly Action<bool>? _mark;
    private readonly Action _validate;
    private readonly Action? _report;
    internal ExactSlot(string id, string generation, Action validate, Action<bool>? mark, Action? report = null)
    {
        Id = id;
        Generation = generation;
        _validate = validate;
        _mark = mark;
        _report = report;
    }

    public string Id { get; }
    public string Generation { get; }
    public bool LoadModel { get; internal init; }
    public bool Started { get; private set; }

    public void Begin(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        _validate();
        if (_mark is not null)
        {
            _mark(true);
            try
            {
                // Запись на диск и подписчики Changed могли изменить маршрут или отменить работу.
                token.ThrowIfCancellationRequested();
                _validate();
            }
            catch
            {
                _mark(false);
                throw;
            }
        }
        Events.SafeEvents.Invoke(_report);
        Started = true;
    }

    internal void Complete(bool keepMarker = false)
    {
        if (Started && !keepMarker) _mark?.Invoke(false);
        Started = false;
    }
}

public sealed class SlotRejectedException(TimeSpan delay) : Exception("Шлюз не принял назначение слота.")
{
    public TimeSpan Delay { get; } = delay;
}

/// <summary>Причина остановки не доказывает, что движок не принял задание.</summary>
public sealed class UnknownGenerationException(Exception cause, CancellationToken turnToken = default)
    : Exception(Describe(cause, turnToken) +
        "Исход отправки на шлюз неизвестен. Автоматический повтор отключён. Проверьте результат вручную.", cause)
{
    private static string Describe(Exception cause, CancellationToken turnToken) => cause switch
    {
        OperationCanceledException when turnToken.IsCancellationRequested => "Ход отменён после отправки запроса. ",
        // HttpClient с ResponseHeadersRead завершает свой таймер до чтения SSE.
        OperationCanceledException { InnerException: TimeoutException } => "Истёк срок ожидания заголовков шлюза. ",
        LlmStreamTimeoutException => "Превышен лимит простоя потока после получения заголовков. ",
        LlmHttpStatusException http => $"Шлюз вернул HTTP {http.StatusCode}. ",
        ModelLoadException load => load.Message + " ",
        _ => "",
    };
}

internal sealed class ModelLoadException(string message) : InvalidOperationException(message);
