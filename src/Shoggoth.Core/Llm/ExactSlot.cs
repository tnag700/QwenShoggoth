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

    internal void Complete()
    {
        if (Started) _mark?.Invoke(false);
        Started = false;
    }
}

public sealed class SlotRejectedException(TimeSpan delay) : Exception("Шлюз не принял назначение слота.")
{
    public TimeSpan Delay { get; } = delay;
}

public sealed class UnknownGenerationException(Exception cause)
    : Exception("Исход отправки на шлюз неизвестен. Автоматический повтор отключён. Проверьте результат вручную.", cause);
