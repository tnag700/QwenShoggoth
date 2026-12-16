using Shoggoth.Core.Chat;

namespace Shoggoth.Host;

/// <summary>Совпадение сохранённых вызовов, без выводов о прогрессе агента.</summary>
public static class RepeatReport
{
    public sealed record Run(int First, int Last, int Count)
    {
        public bool IsCurrent(IReadOnlyList<ChatMessage> history) => Find(history).Contains(this);
    }
    private readonly record struct Observation(string Name, string Arguments, string Result);

    public static IReadOnlyList<Run> Find(IReadOnlyList<ChatMessage> history)
    {
        Dictionary<Observation, Run> active = [];
        var finished = new List<Run>();
        for (int i = 0; i < history.Count;)
        {
            var answer = history[i++];
            var first = i;
            while (i < history.Count && history[i].Role == ChatRole.Tool) i++;

            Dictionary<Observation, Run> next = [];
            if (answer.Role == ChatRole.Assistant)
            {
                foreach (var item in Observations(answer, history, first, i))
                {
                    if (next.ContainsKey(item)) continue;
                    next[item] = active.Remove(item, out var previous)
                        ? previous with { Last = answer.Id, Count = previous.Count + 1 }
                        : new Run(answer.Id, answer.Id, 1);
                }
            }
            finished.AddRange(active.Values.Where(run => run.Count >= 3));
            active = next;
        }
        return finished.Concat(active.Values.Where(run => run.Count >= 3))
            .OrderByDescending(run => run.Last).Take(20).ToArray();
    }

    private static IEnumerable<Observation> Observations(ChatMessage answer,
        IReadOnlyList<ChatMessage> history, int start, int end)
    {
        var results = new Dictionary<string, ChatMessage?>(StringComparer.Ordinal);
        for (var i = start; i < end; i++)
        {
            if (history[i].ToolCallId is { Length: > 0 } id && !results.TryAdd(id, history[i]))
                results[id] = null;
        }
        foreach (var calls in answer.ToolCalls.GroupBy(call => call.Id))
        {
            if (calls.Key is not { Length: > 0 } || calls.Count() != 1
                || results.GetValueOrDefault(calls.Key) is not { DurationMs: >= 0 } result) continue;
            var call = calls.First();
            yield return new(call.Name, call.ArgumentsJson, result.Content);
        }
    }
}
