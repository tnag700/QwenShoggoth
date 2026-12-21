using Shoggoth.Core.Chat;
using Shoggoth.Core.Compaction;
using Shoggoth.Core.Llm;

namespace Shoggoth.Core.Slots;

public sealed record GatewayCapacity(string Source, DateTimeOffset Started, DateTimeOffset Received,
    TimeSpan Lifetime, IReadOnlyList<GatewayDevice> Devices)
{
    internal bool Fresh => DateTimeOffset.UtcNow - Received < Lifetime;
}

/// <summary>
/// Физический исполнитель в снимке шлюза. <paramref name="Owner"/> — аккаунт
/// владельца слота (null — без привязки): endpoint'ы шлюза делятся по владельцам,
/// и выбор исполнителя ограничивается устройствами своего владельца.
/// </summary>
public sealed record GatewayDevice(string Id, string Generation, bool Available,
    bool ImageTransport, IReadOnlyDictionary<string, DeviceModel> Models, string? Owner = null);

// Legacy использует только available. Запуск разрешает исключительно Loadable.
public enum ModelLoadState { Legacy, Ready, Loadable, Loading, Paused, Failed }

public sealed record DeviceModel(int Context, bool? Tools = null, bool? Vision = null,
    int? MaxOutput = null, bool? Reasoning = null, IReadOnlyList<string>? Efforts = null,
    ModelLoadState LoadState = ModelLoadState.Legacy, int? LoadProgress = null)
{
    public bool Ready => LoadState is ModelLoadState.Legacy or ModelLoadState.Ready;
    public string? LoadLabel => LoadState switch
    {
        ModelLoadState.Loadable => "Загрузка по запросу",
        ModelLoadState.Loading => LoadProgress is { } p ? $"Загрузка модели · {p}%" : "Загрузка модели",
        ModelLoadState.Paused => "Приостановлено владельцем",
        ModelLoadState.Failed => "Ошибка загрузки",
        _ => null
    };
}

internal sealed class GatewayContextException(string model) : InvalidOperationException(
    $"История, ответ и резерв не помещаются в окно модели {model}.");

/// <summary>Оценка на границе нового хода. На последующих шагах проверяется фактический запрос.</summary>
public sealed record TurnRequirements(int Prompt, int Output, bool Tools, bool Images,
    string? Effort = null, bool Thinking = false, int Reserve = 0, string? SessionEffort = null)
{
    internal int ImageEstimate { get; init; } = MultimodalOptions.DefaultImageTokenEstimate;
    internal int ContextLimit { get; init; }

    /// <summary>
    /// Оценка размера промпта после компакции — дословный хвост (нижняя оценка:
    /// сводка и инструменты не учитываются, см.
    /// <see cref="ContextCompactor.EstimateCompactedPrompt"/>);
    /// 0 — сжимать нечего. Для проверки «влезет ли после сжатия» в вердикте
    /// кандидата (шаг 3), а не для записи истории.
    /// </summary>
    internal int CompactedPrompt { get; init; }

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
            // preserve_thinking намеренно не считается thinking-флагом: preserve
            // дефолтен (true) и не означает, что ход размышляет (capability-чек).
            request.ChatTemplateKwargs?.GetValueOrDefault("enable_thinking") is true,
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
        if (!FitsCapabilities(device, route, substitute)) return false;
        var support = device.Models[route.Model];
        var required = (long)Prompt + Output + Reserve;
        return !(required > support.Context
            || ContextLimit > 0 && required > ContextLimit
            || route.ContextLimit > 0 && required > route.ContextLimit);
    }

    /// <summary>
    /// Есть ли у устройства модель и требуемые возможности (зрение/инструменты/
    /// режим рассуждения/effort/макс. вывод) БЕЗ учёта окна контекста. Нужно для
    /// решения <c>Skip</c> в проверке кандидата: если возможности нет ни у одного
    /// устройства, сервер не обслужит ход даже со сжатием (в отличие от нехватки
    /// контекста, которую компакция исправить может).
    /// </summary>
    internal bool FitsCapabilities(GatewayDevice device, ServerEndpoint route, bool substitute)
    {
        if (!device.Models.TryGetValue(route.Model, out var support)) return false;
        if (route.OutputLimit > 0 && Output > route.OutputLimit) return false;
        if (Images && (!device.ImageTransport || support.Vision != true)) return false;
        if (Tools && (support.Tools == false || substitute && support.Tools is null)) return false;
        if (Output > support.MaxOutput || substitute && support.MaxOutput is null) return false;
        if ((Thinking || Effort is not (null or "" or "none"))
            && (support.Reasoning == false || substitute && support.Reasoning is null)) return false;
        return string.IsNullOrEmpty(Effort) || (support.Efforts?.Contains(Effort) ?? !substitute);
    }
}
