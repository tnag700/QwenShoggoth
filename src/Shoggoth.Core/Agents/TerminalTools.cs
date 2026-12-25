using Shoggoth.Core.Llm;
using Shoggoth.Core.Tools;

namespace Shoggoth.Core.Agents;

/// <summary>
/// Терминальные тулзы (DESIGN.md §4.3): завершают ход, слот снимается.
/// Цикл их не исполняет — эмитит TerminalToolCalledEvent, а маршрутизирует
/// супервайзер: send_message → inbox получателя, yield_until_message → выход без отправки.
/// Чистовой текст хода (модель ответила без тулз) маршрутизирует начальству RouteFinalText
/// (DIRECTOR_PROTOCOL, волна 1) — report_done/ask_director удалены.
/// </summary>
public static class TerminalTools
{
    public const string SendMessage = ToolNames.SendMessage;
    public const string YieldUntilMessage = ToolNames.YieldUntilMessage;

    public static bool IsTerminal(string name) =>
        name is SendMessage or YieldUntilMessage;

    /// <summary>Определения, рекламируемые модели помимо реестра тулз.</summary>
    public static IReadOnlyList<ToolDefinition> Definitions { get; } =
    [
        new()
        {
            Name = YieldUntilMessage,
            Description = "End this turn silently and release your slot. After delegating work, " +
                          "use this alone when you have no independent action left. The next incoming " +
                          "message (including a worker reply or failure) resumes you. Do not poll, " +
                          "sleep or repeat the assignment. Once you have the result, report it in final text.",
            ParametersJsonSchema = """{"type":"object","properties":{},"additionalProperties":false}""",
        },
        new()
        {
            Name = SendMessage,
            Description = "Send an addressed message to ANOTHER AGENT. Recipient: agent id, name, " +
                          "or «agent:{id}» actor format (as in incoming «[сообщение от agent:{id}]» " +
                          "prefixes). Unknown recipient → the message is dropped and you get a " +
                          "notification. The turn ends; the message lands in the recipient's inbox. " +
                          "To answer your boss (who spawned you) no tool is needed: your clean final " +
                          "text of the turn is routed to them automatically.",
            ParametersJsonSchema =
                """{"type":"object","properties":{"to":{"type":"string","description":"Recipient: agent id, name, or «agent:{id}»"},"text":{"type":"string","description":"Message text"}},"required":["to","text"]}""",
        },
    ];
}