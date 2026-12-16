using Shoggoth.Core.Chat;
using Shoggoth.Core.Slots;

namespace Shoggoth.Host;

public sealed record TeamInsights(string AgentId, string? CurrentTask, int Answers, int Measured,
    long? Input, long? Output, int Tools, int Timed, long? WorkMs, string[] Leases, SlotWait? Wait,
    int InputCount, int OutputCount)
{
    public static TeamInsights Measure(string id, string? task, IReadOnlyList<ChatMessage> history,
        IReadOnlyList<SlotLease> leases, SlotWait? wait)
    {
        int answers = 0, measured = 0, tools = 0, timed = 0, inputs = 0, outputs = 0;
        long input = 0, output = 0, work = 0;
        foreach (var message in history)
        {
            if (message.Role == ChatRole.Assistant)
            {
                answers++;
                if (message.Usage is not { } usage) continue;
                if (usage.ReportedPrompt is int prompt) { inputs++; input += prompt; }
                if (usage.ReportedCompletion is int completion) { outputs++; output += completion; }
                if (usage is { ReportedPrompt: not null, ReportedCompletion: not null }) measured++;
            }
            else if (message.Role == ChatRole.Tool)
            {
                tools++;
                if (message.DurationMs is not long ms || ms < 0) continue;
                timed++;
                work += ms;
            }
        }

        return new(id, task, answers, measured, inputs == 0 ? null : input,
            outputs == 0 ? null : output, tools, timed, timed == 0 ? null : work,
            leases.Where(l => l.AgentId == id).Select(l => l.ServerId).ToArray(), wait, inputs, outputs);
    }
}
