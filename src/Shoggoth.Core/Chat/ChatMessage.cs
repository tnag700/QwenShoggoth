using System.Text.Json.Serialization;
using Shoggoth.Core.Llm;

namespace Shoggoth.Core.Chat;

public enum ChatRole
{
    System,
    User,
    Assistant,
    Tool,
}

/// <summary>Сообщение разговора (история агента, DESIGN.md §8.2 history.jsonl).</summary>
public sealed class ChatMessage
{
    /// <summary>
    /// Стабильный id в сессии (монотонный счётчик, только растёт — ID не
    /// переиспользуются, DESIGN.md §16.16).
    /// </summary>
    public int Id { get; set; }

    /// <summary>Связь с inbox на случай перезапуска между записью истории и очисткой очереди.</summary>
    public Guid? DeliveryId { get; init; }

    public ChatRole Role { get; set; }

    public string Content { get; set; } = "";

    /// <summary>
    /// Размышления модели к этому сообщению (reasoning_content). Персистятся
    /// в history.jsonl — видимость thinking после рестарта (UI_PLAN §A1).
    /// </summary>
    public string? Reasoning { get; set; }

    /// <summary>Assistant-сообщение: запрошенные моделью tool-вызовы.</summary>
    public List<ToolCall> ToolCalls { get; set; } = [];

    /// <summary>Tool-сообщение: id вызова, на который это ответ.</summary>
    public string? ToolCallId { get; set; }

    /// <summary>
    /// Для assistant — длительность запроса в мс с локальным ожиданием.
    /// Tool-сообщение: длительность исполнения тулза в мс (TOOL_VISIBILITY
    /// волна 3). Вывод тулза — неизменяемый факт, поэтому длительность
    /// персистится в history.jsonl (старая история → null, UI скрывает).
    /// Null также у плейсхолдеров (маршрутизация/лимиты/отмена) — тулз
    /// не исполнялся.
    /// </summary>
    [JsonConverter(typeof(DurationConverter))]
    public long? DurationMs { get; set; }

    /// <summary>Локальные измерения истории. В протокол LLM не входят.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonConverter(typeof(EvidenceConverter))]
    public MessageEvidence? Evidence { get; set; }

    /// <summary>Только для реально сохранённого AutoCap. Тег из текста не разбираем.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonConverter(typeof(OutputReceiptConverter))]
    public OutputReceipt? OutputReceipt { get; set; }

    /// <summary>
    /// Расход токенов генерации этого сообщения (assistant; из Final-чанка).
    /// Null — сервер не прислал usage либо сообщение не генерировалось
    /// (старая история, tool-ответы). UI скрывает строку токенов, когда null.
    /// </summary>
    public LlmUsage? Usage { get; set; }

    /// <summary>
    /// Момент создания сообщения (видимость времени: QP-паттерн — timestamp
    /// в мета-строке сообщения). Null — старая история (поля не было).
    /// </summary>
    public DateTimeOffset? Timestamp { get; set; }

    /// <summary>
    /// Снапшот промпта-запроса к модели на момент генерации этого сообщения
    /// (кнопка «промпт» в UI; QP-паттерн Generation.Prompt). Пишется ТОЛЬКО
    /// при включённой настройке сохранения промптов (HostRuntimeOptions.SavePrompts,
    /// дефолт — выкл): полный промпт — копия растущего чата на каждую
    /// итерацию, запись его в историю раздувает history.jsonl (урок QP:
    /// «чтобы не раздувать chat.json», AgentLoop.cs:293-295).
    /// </summary>
    public string? PromptSnapshot { get; set; }

    // ── CHAT_STYLE_EDGES (волна 2): видимость отправителя и генератора ──────
    // Все поля nullable: старая история (поля не было) читается как null,
    // UI деградирует мягко (подпись «агент»/«user» вместо точной).

    /// <summary>
    /// Отправитель user-сообщения: «human» — человек; «agent:{id}» — другой
    /// агент (инжект из inbox, ToUserChatMessage); «runtime» — хост. Null —
    /// старая история. UI подписывает сообщение («user» / «от {имя}»); модель
    /// по-прежнему видит текстовый префикс «[сообщение от ...]» в контенте —
    /// префикс НЕ убирается (это контекст модели, а не только UI).
    /// </summary>
    public string? From { get; set; }

    /// <summary>
    /// Endpoint (id из servers.json), на котором реально сгенерировано
    /// assistant-сообщение (AgentLoop пришивает из AgentLoopRequest.ServerId).
    /// Null — старая история. UI-подпись: «{модель}@{слот}».
    /// </summary>
    public string? ServerId { get; set; }

    /// <summary>
    /// Имя модели этого assistant-сообщения (endpoint.Model; может быть
    /// пуст — D-10, одномодельные серверы). Null — старая история/не задана.
    /// </summary>
    public string? Model { get; set; }

    /// <summary>
    /// Вложения (MULTIMODAL волна 1): картинки, приложенные к сообщению. Null /
    /// пусто — текстовое сообщение (старая история читается как null, UI и
    /// клиент деградируют мягко). В history.jsonl хранится ссылкой (path/mime/
    /// size), не base64. Картинки уходят в запрос только user-сообщений и только
    /// если endpoint поддерживает зрение (ServerEndpoint.Vision → AllowImages).
    /// </summary>
    public List<ChatAttachment>? Attachments { get; set; }
}

/// <summary>Tool-вызов, запрошенный моделью.</summary>
public sealed class ToolCall
{
    public required string Id { get; init; }

    public required string Name { get; init; }

    /// <summary>Аргументы как raw JSON.</summary>
    public string ArgumentsJson { get; init; } = "{}";
}
