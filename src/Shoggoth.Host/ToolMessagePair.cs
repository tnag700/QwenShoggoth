using Shoggoth.Core.Chat;

namespace Shoggoth.Host;

/// <summary>Только непрерывная группа assistant → tool × N. ID вызова может повторяться.</summary>
public sealed record ToolMessagePair(ChatMessage Owner, ToolCall Call, ChatMessage Result)
{
    public static ToolMessagePair? ByResult(IReadOnlyList<ChatMessage> history, ChatMessage result)
    {
        var index = IndexOf(history, result);
        var owner = index - 1;
        while (owner >= 0 && history[owner].Role == ChatRole.Tool) owner--;
        return Match(history, owner, index - owner - 1);
    }

    public static ToolMessagePair? ByCall(IReadOnlyList<ChatMessage> history, ChatMessage owner, int position) =>
        Match(history, IndexOf(history, owner), position);

    private static ToolMessagePair? Match(IReadOnlyList<ChatMessage> history, int index, int position)
    {
        if (index < 0 || position < 0 || position >= history.Count - index - 1 ||
            history[index] is not { Role: ChatRole.Assistant, ToolCalls: { } calls } owner ||
            position >= calls.Count) return null;
        for (var i = 0; i <= position; i++)
        {
            var result = history[index + 1 + i];
            if (result.Role != ChatRole.Tool || string.IsNullOrEmpty(calls[i]?.Id) ||
                result.ToolCallId != calls[i].Id) return null;
        }
        return new(owner, calls[position], history[index + 1 + position]);
    }

    private static int IndexOf(IReadOnlyList<ChatMessage> history, ChatMessage message)
    {
        for (var i = 0; i < history.Count; i++)
            if (history[i] == message) return i;
        return -1;
    }
}
