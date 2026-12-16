using Shoggoth.Core.Chat;
using Shoggoth.Core.Compaction;
using Shoggoth.Core.Llm;

namespace Shoggoth.Core.Slots;

public sealed record GatewayCapacity(string Source, DateTimeOffset Started, DateTimeOffset Received,
    TimeSpan Lifetime, IReadOnlyList<GatewayDevice> Devices)
{
    internal bool Fresh => DateTimeOffset.UtcNow - Received < Lifetime;
}

public sealed record GatewayDevice(string Id, string Generation, bool Available,
    bool ImageTransport, IReadOnlyDictionary<string, DeviceModel> Models);

public sealed record DeviceModel(int Context, bool? Tools = null, bool? Vision = null,
    int? MaxOutput = null, bool? Reasoning = null, IReadOnlyList<string>? Efforts = null);

internal sealed class GatewayContextException(string model) : InvalidOperationException(
    $"История, ответ и резерв не помещаются в окно модели {model}.");

/// <summary>Оценка на границе нового хода. На последующих шагах проверяется фактический запрос.</summary>
public sealed record TurnRequirements(int Prompt, int Output, bool Tools, bool Images,
    string? Effort = null, bool Thinking = false, int Reserve = 0, string? SessionEffort = null)
{
    internal int ImageEstimate { get; init; } = MultimodalOptions.DefaultImageTokenEstimate;
    internal int ContextLimit { get; init; }

    internal static TurnRequirements From(IReadOnlyList<ChatMessage> messages,
        IReadOnlyList<ToolDefinition> tools, int output, string? effort, bool thinking,
        int reserve = 0, string? note = null, int imageEstimate = MultimodalOptions.DefaultImageTokenEstimate)
    {
        var toolChars = tools.Sum(t => t.Name.Length + t.Description.Length + t.ParametersJsonSchema.Length + 32);
        var prompt = ContextCompactor.EstimateTokens(messages, imageEstimate) + (toolChars + (note?.Length ?? 0) + 3) / 4;
        return new(prompt, output, tools.Count > 0, messages.Any(m => m.Attachments?.Count > 0),
            effort, thinking, reserve) { ImageEstimate = imageEstimate };
    }

    internal static TurnRequirements Actual(LlmRequest request, TurnRequirements? turn) =>
        From(request.Messages, request.Tools, request.MaxTokens, request.ReasoningEffort,
            request.ChatTemplateKwargs?.GetValueOrDefault("enable_thinking") is true ||
            request.ChatTemplateKwargs?.GetValueOrDefault("preserve_thinking") is true,
            request.IsCompaction ? 0 : turn?.Reserve ?? 0,
            imageEstimate: turn?.ImageEstimate ?? MultimodalOptions.DefaultImageTokenEstimate);

    internal TurnRequirements ForProfile(ServerEndpoint route, ModelProfile profile) => this with
    {
        Output = profile.OutputFor(route, Output),
        Effort = SessionEffort ?? profile.ReasoningEffort ?? Effort,
        ContextLimit = profile.ContextFor(route)
    };

    internal bool Fits(GatewayDevice device, ServerEndpoint route, bool substitute)
    {
        if (!device.Models.TryGetValue(route.Model, out var support)) return false;
        var required = (long)Prompt + Output + Reserve;
        if (required > support.Context || ContextLimit > 0 && required > ContextLimit
            || route.ContextLimit > 0 && required > route.ContextLimit) return false;
        if (route.OutputLimit > 0 && Output > route.OutputLimit) return false;
        if (Images && (!device.ImageTransport || support.Vision != true)) return false;
        if (Tools && (support.Tools == false || substitute && support.Tools is null)) return false;
        if (Output > support.MaxOutput || substitute && support.MaxOutput is null) return false;
        if ((Thinking || Effort is not (null or "" or "none"))
            && (support.Reasoning == false || substitute && support.Reasoning is null)) return false;
        return string.IsNullOrEmpty(Effort) || (support.Efforts?.Contains(Effort) ?? !substitute);
    }
}
