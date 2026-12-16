using Shoggoth.Core.Chat;
using Shoggoth.Core.Llm;
using Shoggoth.Infrastructure.Llm;

namespace Shoggoth.Host;

public sealed record ContextBreakdown(LlmUsage? Latest, string? LastServer, int? Window,
    long SystemChars, long UserChars, long AssistantChars, long CallChars, long ResultChars,
    int ExtraChars, int Images, long? ImageTokens, int SchemaBytes, string? LastModel)
{
    public static string? ActiveRoute(string? pin, IEnumerable<string> leases) =>
        pin ?? (leases.Distinct().Take(2).ToArray() is [var only] ? only : null);

    public long TextTokens => (SystemChars + UserChars + AssistantChars + CallChars + ResultChars + ExtraChars) / 4;

    public static ContextBreakdown Read(IReadOnlyList<ChatMessage> history,
        IReadOnlyList<ToolDefinition> tools, string? extra, int window, bool? vision, int imageEstimate)
    {
        var last = history.LastOrDefault(m => m.Role == ChatRole.Assistant);
        long Chars(ChatRole role) => history.Where(m => m.Role == role).Sum(m => (long)m.Content.Length);
        int images = history.Sum(m => m.Attachments?.Count ?? 0);
        long calls = history.SelectMany(m => m.ToolCalls)
            .Sum(c => (long)c.Name.Length + c.ArgumentsJson.Length);
        return new(last?.Usage, last?.ServerId, window > 0 ? window : null,
            Chars(ChatRole.System), Chars(ChatRole.User), Chars(ChatRole.Assistant), calls,
            Chars(ChatRole.Tool), extra?.Length ?? 0, images,
            vision == true ? (long)images * imageEstimate : null, OpenAiLlmClient.ToolArrayBytes(tools), last?.Model);
    }
}
