using Shoggoth.Core.Chat;
using Shoggoth.Core.Tools;

namespace Shoggoth.Core.Llm;

/// <summary>Запрос к модели: сообщения + тулзы + семплер (DESIGN.md §5.1).</summary>
public sealed record LlmRequest
{
    /// <summary>Служебное уведомление о месте на шлюзе. null снимает ожидание.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public Action<int?>? ReportGatewayPosition { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    internal GenerationObservation? Observation { get; init; }

    /// <summary>Проверка разрешения на повтор после сетевой паузы. Адресные запросы проверяет ExactSlot.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    internal Func<bool>? RetryAllowed { get; init; }

    public required IReadOnlyList<ChatMessage> Messages { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public ExactSlot? Assignment { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public Action<bool>? MarkDispatch { get; init; }

    /// <summary>При успехе фоновая очередь сама снимет маркер вместе с записью номера шага.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    internal bool KeepDispatchUntilStepSaved { get; init; }

    // Суммаризация использует служебный резерв текущего хода.
    internal bool IsCompaction { get; init; }

    /// <summary>
    /// Имя модели с выбранного endpoint'а (D-10, волна 4). Пусто/null — не
    /// отправлять: сервер берёт дефолтную модель (одномодельный llama.cpp).
    /// </summary>
    public string? Model { get; init; }

    public IReadOnlyList<ToolDefinition> Tools { get; init; } = [];

    // Метаданные адресной отправки. Не передаются на сервер.
    [System.Text.Json.Serialization.JsonIgnore]
    internal Action<string, string, TimeSpan, TimeSpan>? ReportDispatch { get; init; }

    public double? Temperature { get; init; }

    public int MaxTokens { get; init; } = 4096;

    // ── Семплер (null = не отправлять, сервер берёт дефолт) ───────────────

    public double? TopP { get; init; }

    public int? TopK { get; init; }

    public double? PresencePenalty { get; init; }

    public double? FrequencyPenalty { get; init; }

    public double? RepetitionPenalty { get; init; }

    public double? MinP { get; init; }

    public int? Seed { get; init; }

    /// <summary>Усилие размышления (low/medium/high) — если сервер поддерживает.</summary>
    public string? ReasoningEffort { get; init; }

    /// <summary>
    /// kwargs чат-шаблона llama.cpp/vLLM: enable_thinking, preserve_thinking
    /// и прочие. Пусто/null — не отправлять.
    /// </summary>
    public IReadOnlyDictionary<string, object>? ChatTemplateKwargs { get; init; }

    /// <summary>
    /// Разрешены ли картинки в запросе (MULTIMODAL волна 1). Прокидывается из
    /// ServerEndpoint.Vision через AgentLoopRequest. false — вложения
    /// деградируют в текстовую заглушку (image-часть не строится), запрос не
    /// падает. Дефолт false — консервативно; супервайзер выставляет из
    /// endpoint.Vision.
    /// </summary>
    public bool AllowImages { get; init; }
}

/// <summary>Определение тулзы для запроса (формат OpenAI functions).</summary>
public sealed record ToolDefinition
{
    public required string Name { get; init; }

    public required string Description { get; init; }

    /// <summary>JSON Schema параметров.</summary>
    public string ParametersJsonSchema { get; init; } = "{\"type\":\"object\"}";

    /// <summary>
    /// Порядок в списке тулз запроса (порт QP [Tool(Order=N)], кластеризация
    /// путаниц-тулз). HARNESS-поле: на wire не уходит (BuildPayload берёт
    /// только Name/Description/ParametersJsonSchema). null — хвост: тулза
    /// стоит на своём месте в порядке регистрации (стабильная сортировка).
    /// </summary>
    public int? Order { get; init; }

    /// <summary>
    /// Группа (полка) тулзы (TOOL_SHELVES): null = Core — всегда рекламируется.
    /// Сгруппированная тулза рекламируется только при активной полке агента
    /// (гейт рекламы — BuildToolDefinitions, исполнения — AgentLoop; инвариант
    /// «рекламируется = разрешено»). HARNESS-поле: на wire не уходит.
    /// </summary>
    public ToolGroup? Group { get; init; }
}

public enum LlmChunkKind
{
    /// <summary>Фрагмент текста ответа.</summary>
    ContentDelta,

    /// <summary>Фрагмент размышлений (reasoning_content; llama.cpp/vLLM).</summary>
    ReasoningDelta,

    /// <summary>Начало tool-вызова (id + имя).</summary>
    ToolCallStart,

    /// <summary>Фрагмент аргументов tool-вызова.</summary>
    ToolCallArguments,

    /// <summary>Завершение генерации: usage + finish reason.</summary>
    Final,
}

/// <summary>Чанк стримингового ответа.</summary>
public sealed record LlmChunk
{
    public required LlmChunkKind Kind { get; init; }

    /// <summary>ContentDelta/ReasoningDelta: фрагмент текста (ответа или размышлений).</summary>
    public string? Text { get; init; }

    /// <summary>ToolCallStart/Arguments: индекс вызова в ответе.</summary>
    public int ToolCallIndex { get; init; }

    /// <summary>ToolCallStart: id вызова.</summary>
    public string? ToolCallId { get; init; }

    /// <summary>ToolCallStart: имя тулзы.</summary>
    public string? ToolCallName { get; init; }

    /// <summary>ToolCallArguments: фрагмент JSON аргументов.</summary>
    public string? ArgumentsDelta { get; init; }

    /// <summary>Final: расход токенов.</summary>
    public LlmUsage? Usage { get; init; }

    /// <summary>Final: причина завершения ("stop", "tool_calls", "length", …).</summary>
    public string? FinishReason { get; init; }
}

/// <summary>Расход токенов (только серверные значения, без оценок — DESIGN.md §16.1).</summary>
public sealed record LlmUsage(int PromptTokens, int CompletionTokens)
{
    // В старой истории 0 также означал отсутствие поля. Сохраняем числовые
    // счётчики для сумм сессии, наличие полей учитываем при отображении.
    public bool? HasPrompt { get; init; }
    public bool? HasCompletion { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public int? ReportedPrompt => (HasPrompt ?? PromptTokens > 0) ? PromptTokens : null;

    [System.Text.Json.Serialization.JsonIgnore]
    public int? ReportedCompletion => (HasCompletion ?? CompletionTokens > 0) ? CompletionTokens : null;

    /// <summary>Часть входа из кеша. Null — сервер не сообщил пригодное значение.</summary>
    public int? CachedTokens { get; init; }

    /// <summary>Размер отправленного массива tools в UTF-8. У старых сообщений неизвестен.</summary>
    public int? ToolBytes { get; init; }
}
