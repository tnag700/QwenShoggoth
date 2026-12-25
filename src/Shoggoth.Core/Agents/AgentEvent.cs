using Shoggoth.Core.Chat;
using Shoggoth.Core.Llm;

namespace Shoggoth.Core.Agents;

/// <summary>
/// Событийный поток агентного цикла (DESIGN.md §16.1): UI, харнесс и супервайзер
/// наблюдают прогресс, не зная внутренностей цикла.
/// </summary>
public abstract record AgentEvent;

/// <summary>Фрагмент текста ответа (стриминг).</summary>
public sealed record TokenEvent(string Text) : AgentEvent;

/// <summary>Фрагмент размышлений модели (reasoning_content) — видимость thinking.</summary>
public sealed record ReasoningEvent(string Text) : AgentEvent;

/// <summary>Собранный assistant-сообщение (итог итерации).</summary>
public sealed record AssistantMessageEvent(ChatMessage Message) : AgentEvent;

/// <summary>Начало выполнения тулзы.</summary>
public sealed record ToolCallStartedEvent(string Name, string ArgumentsJson) : AgentEvent;

/// <summary>
/// Завершение тулзы (результат — текст tool-сообщения).
/// DurationMs — длительность исполнения в мс (TOOL_VISIBILITY волна 3);
/// null — не измерялась (политика/плейсхолдеры/старая история).
/// </summary>
public sealed record ToolCallFinishedEvent(string Name, string Result, long? DurationMs = null) : AgentEvent;

/// <summary>
/// Фрагмент вывода тулзы (TOOL_VISIBILITY волна 3): живая консоль.
/// Эмитится ВО ВРЕМЯ исполнения тулзы напрямую в поток событий супервайзера
/// (генератор AgentLoop в этот момент заблокирован на ExecuteAsync — чанки
/// идут мимо него, порядок «начал → чанки → закончил» сохраняется).
/// UI-кольцо событий (LiveHub._recent) чанки НЕ фильтруют — они живут
/// в живом буфере хода.
/// </summary>
public sealed record ToolOutputEvent(string CallId, string Chunk) : AgentEvent;

/// <summary>
/// Вызвана терминальная тулза (отправка сообщения или тихое завершение хода).
/// Цикл её не исполняет — маршрутизирует супервайзер (DESIGN.md §4.3).
/// </summary>
public sealed record TerminalToolCalledEvent(string Name, string ArgumentsJson) : AgentEvent;

/// <summary>
/// Ход завершён. FinalText — если модель ответила текстом (без тулзов);
/// null — если ход завершён терминальной тулзой.
/// </summary>
public sealed record AgentDoneEvent(string? FinalText) : AgentEvent;

/// <summary>Ход провален (лимит итераций/тулзов, ошибка).</summary>
public sealed record AgentErrorEvent(string Message) : AgentEvent;

/// <summary>Расход токенов одной генерации (из Final-чанка, DESIGN.md §16.1).</summary>
public sealed record TokenUsageEvent(LlmUsage Usage) : AgentEvent;