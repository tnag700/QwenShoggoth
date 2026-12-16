using System.Collections.Frozen;
using System.Reflection;
using System.Text.Json.Serialization;
using Shoggoth.Core.Chat;
using Shoggoth.Core.Tools;

namespace Shoggoth.Core.Runtime;

/// <summary>Позиция 0 у самого ответа модели, 1..N у результатов его вызовов.</summary>
public sealed record EfficiencyPoint(int Id, int AssistantId, int Position, string? Tool,
    long? DurationMs, MessageEvidence Evidence, [property: JsonIgnore] OutputReceipt? Output = null,
    int BatchSize = 0, bool SizeVerified = true);

/// <summary>Пригодные измерения в окне. Объекты чата за пределы блокировки не передаём.</summary>
public sealed record EfficiencyHistory(int Total, int Window, int Tools, int Answers,
    IReadOnlyList<EfficiencyPoint> Points)
{
    public const int Limit = 500;

    // Имена из модели могут содержать произвольный текст. Возвращаем исключительно
    // константу из реестра имён, включая канонический регистр.
    private static readonly FrozenSet<string> KnownTools = typeof(ToolNames)
        .GetFields(BindingFlags.Public | BindingFlags.Static)
        .Where(f => f.IsLiteral && f.FieldType == typeof(string))
        .Select(f => (string)f.GetRawConstantValue()!)
        .ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    internal static EfficiencyHistory Capture(List<ChatMessage> messages)
    {
        var start = Math.Max(0, messages.Count - Limit);
        var tools = 0;
        var answers = 0;
        var points = new List<EfficiencyPoint>(messages.Count - start);
        ChatMessage? assistant = null;
        var position = 0;
        for (var i = start; i < messages.Count; i++)
        {
            var message = messages[i];
            var evidence = message.Evidence;
            if (message.Role != ChatRole.Tool)
            {
                position = 0;
                assistant = null;
                if (message.Role != ChatRole.Assistant) continue;
                answers++;
                assistant = message;
                if (evidence is not { Outcome: CallOutcome.Generation } || !evidence.Valid()) continue;
                points.Add(new(message.Id, message.Id, 0, null, null, evidence));
                continue;
            }

            // Не искать по одному call_id. Начало пакета могло остаться за границей окна.
            tools++;
            position++;
            if (assistant?.ToolCalls is not { } calls || position > calls.Count ||
                calls[position - 1] is not { } call || string.IsNullOrEmpty(call.Id) ||
                call.Id != message.ToolCallId)
            {
                assistant = null;
                continue;
            }
            if (evidence is null || !evidence.Valid() || evidence.Outcome == CallOutcome.Generation) continue;
            var output = message.OutputReceipt;
            // При записи history.jsonl секреты заменяются и без AutoCap.
            // Несовпадение размера не отменяет измеренные причину и время.
            var sizeVerified = message.Content is { } content &&
                (evidence.SavedChars == content.Length || output?.StoredPreviewChars == content.Length);

            var tool = call.Name is { Length: <= 64 } name && KnownTools.TryGetValue(name, out var known)
                ? known : null;
            points.Add(new(message.Id, assistant.Id, position, tool,
                message.DurationMs >= 0 ? message.DurationMs : null, evidence, output, calls.Count, sizeVerified));
        }

        return new(messages.Count, messages.Count - start, tools, answers, points);
    }

    public bool Contains(EfficiencyPoint point) => Points.Contains(point);
}
