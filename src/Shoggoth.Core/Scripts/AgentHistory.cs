using Shoggoth.Core.Chat;
using Shoggoth.Core.Runtime;

namespace Shoggoth.Core.Scripts;

/// <summary>Строка для локальной выборки. Текст возвращается модели только при явном выборе.</summary>
public sealed record AgentMessage(int Id, string Role, string Content, string? Tool, string? Outcome,
    long? DurationMs, int? PromptTokens, int? CompletionTokens)
{
    public override string ToString() => $"#{Id} {Role} {Tool} {Outcome} ({Content.Length} chars)";
}

/// <summary>Снимок доступного хвоста разговора. Полное содержимое чата и объекты сессии не выдаются.</summary>
public sealed class AgentHistory
{
    public IReadOnlyList<AgentMessage> Messages { get; }
    public bool HasEarlierMessages { get; }

    private AgentHistory(List<AgentMessage> messages, bool hasEarlierMessages)
    {
        Messages = messages.AsReadOnly();
        HasEarlierMessages = hasEarlierMessages;
    }

    internal static AgentHistory Capture(AgentSession session)
    {
        lock (session.ConversationGate)
        {
            var source = session.Conversation;
            var start = Math.Max(0, source.Count - EfficiencyHistory.Limit);
            var rows = new List<AgentMessage>(source.Count - start);
            foreach (var (message, assistant, position) in ToolResultPairs.Enumerate(source, start))
            {
                if (message.Role == ChatRole.System) continue;

                var tool = position > 0 ? assistant?.ToolCalls[position - 1].Name : null;
                var outcome = message.Role == ChatRole.Tool && message.Evidence is { } evidence &&
                    evidence.Valid() && evidence.Outcome != CallOutcome.Generation
                    ? evidence.Outcome.ToString() : null;
                rows.Add(new AgentMessage(message.Id, message.Role.ToString(), message.Content, tool, outcome,
                    message.DurationMs, message.Usage?.ReportedPrompt, message.Usage?.ReportedCompletion));
            }

            return new AgentHistory(rows, start > 0);
        }
    }

    public string Statistics()
    {
        var tools = Messages.Where(m => m.Role == nameof(ChatRole.Tool)).ToList();
        var counts = tools.GroupBy(m => m.Tool ?? "?")
            .OrderByDescending(group => group.Count())
            .Select(group => $"{group.Key}={group.Count()}");
        return $"messages={Messages.Count} earlier={HasEarlierMessages} toolResults={tools.Count}" +
            $" measured={tools.Count(m => m.Outcome != null)}\n" + string.Join(", ", counts);
    }

    public IEnumerable<AgentMessage> Search(string text) =>
        Messages.Where(m => m.Content.Contains(text, StringComparison.OrdinalIgnoreCase));

    public string? Read(int id) => Messages.FirstOrDefault(m => m.Id == id)?.Content;

    public override string ToString() => Statistics();
}
