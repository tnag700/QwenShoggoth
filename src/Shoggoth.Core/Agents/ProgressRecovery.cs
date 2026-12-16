using System.Text.Json;
using Shoggoth.Core.Chat;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Tools;

namespace Shoggoth.Core.Agents;

/// <summary>Один ход, включая сетевые повторы. Пересмотр не выполняет произвольный код.
/// Обещанная проверка проходит через обычную политику исполнения инструментов.</summary>
internal sealed class ProgressRecovery
{
    internal const string Marker = "[LOOP]";
    private const string Revise = "revise_hypothesis";
    private readonly ProgressDetector _detector = new();
    private ToolDefinition[] _choices = [];
    private ToolDefinition? _check;
    private string? _reason;
    private int _rejections;
    private bool _recovered;

    internal bool Pending => _reason != null;
    internal string? Error { get; private set; }
    internal string Instruction => $"{Marker} {_reason} " + (_check != null
        ? $"Выполни одну обещанную проверку через {_check.Name}. Нужен новый результат без ошибки."
        : $"Вызови только {Revise}. Укажи прежнюю и другую техническую гипотезу, ожидаемый признак и одну проверку из списка {string.Join(", ", _choices.Select(t => t.Name))}.");

    internal IReadOnlyList<ToolDefinition> Tools(IReadOnlyList<ToolDefinition> available)
    {
        if (!Pending) return available;
        if (_check != null) return [_check];
        return [new ToolDefinition
        {
            Name = Revise,
            Description = "Replace the stalled hypothesis. State two distinct short technical claims and one observable prediction. Then run the selected check.",
            ParametersJsonSchema = JsonSerializer.Serialize(new
            {
                type = "object", additionalProperties = false,
                required = new[] { "previous", "alternative", "expected", "check_tool" },
                properties = new
                {
                    previous = Claim, alternative = Claim, expected = Claim,
                    check_tool = new { type = "string", @enum = _choices.Select(t => t.Name) }
                }
            })
        }];
    }

    private static readonly object Claim = new { type = "string", minLength = 4, maxLength = 320 };

    // Проверяем фактические вызовы, даже если провайдер игнорирует ограничения схемы.
    internal bool Accept(IReadOnlyList<ToolCall> calls)
    {
        if (calls.Count == 1 && (_check == null ? TryRevise(calls[0]) : calls[0].Name == _check.Name))
            return true;
        Reject();
        return false;
    }

    private void Reject()
    {
        if (++_rejections >= 2) Stop("Не удалось сменить гипотезу и проверить её за две попытки.");
    }

    private void Stop(string detail) => Error = $"{Marker} {_reason} {detail}";

    private bool TryRevise(ToolCall call)
    {
        if (call.Name != Revise) return false;
        try
        {
            using var doc = JsonDocument.Parse(call.ArgumentsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object || doc.RootElement.EnumerateObject().Count() != 4)
                return false;
            var previous = Key(ToolArguments.GetString(doc, "previous"));
            var alternative = Key(ToolArguments.GetString(doc, "alternative"));
            var expected = Key(ToolArguments.GetString(doc, "expected"));
            if (previous == null || alternative == null || expected == null ||
                previous == alternative || previous == expected || alternative == expected) return false;
            var name = ToolArguments.GetString(doc, "check_tool");
            _check = _choices.FirstOrDefault(t => t.Name == name);
            return _check != null;
        }
        catch (JsonException) { return false; }
    }

    private static string? Key(string? text)
    {
        if (text is not { Length: >= 4 and <= 320 }) return null;
        var key = new string(text.Where(char.IsLetterOrDigit).ToArray()).ToUpperInvariant();
        return key.Length >= 3 ? key : null;
    }

    // true останавливает пакет. На все оставшиеся tool_call_id будут записаны заглушки.
    internal bool Observe(ToolCall call, string result, bool failed, IReadOnlyList<ToolDefinition> available)
    {
        if (_check != null)
        {
            if (failed || _detector.AlreadyObserved(call.Name, result))
            {
                Reject();
                return true;
            }
            _check = null;
            _reason = null;
            _recovered = true;
            _detector.Reset();
        }

        _reason = _detector.Observe(call.Name, call.ArgumentsJson, result, failed);
        if (!Pending) return false;
        _choices = available.Where(t => !string.Equals(t.Name, call.Name, StringComparison.OrdinalIgnoreCase) &&
            t.Name is
            ToolNames.Grep or ToolNames.ReadFile or ToolNames.ListTasks or
            ToolNames.TaskHistory or ToolNames.ListAgents).ToArray();
        // Для чтения кода и диагностики сборки приоритет имеет другой способ изучения исходников.
        if (call.Name.ToLowerInvariant() is ToolNames.Grep or ToolNames.ReadFile or "check_build")
        {
            var codeChecks = _choices.Where(t => t.Name is ToolNames.ReadFile or ToolNames.Grep).ToArray();
            if (codeChecks.Length > 0) _choices = codeChecks;
        }
        if (_recovered) Stop("Повторный цикл после смены гипотезы.");
        else if (_choices.Length == 0) Stop("Нет другого доступного инструмента проверки.");
        return true;
    }
}
