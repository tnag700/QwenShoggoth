using System.Text.Json;
using System.Text.Json.Serialization;

namespace Shoggoth.Core.Chat;

// None — отсутствует сигнал ошибки. Это не подтверждение успешной работы.
public enum CallOutcome
{
    None, Denied, Operation, ExitCode, Timeout, MissingRegistry, UnknownTool,
    InvalidArguments, Routed, SkippedTerminal, SkippedLimit, SkippedFailure, Canceled, Generation, InactiveShelf
}

public sealed record MessageEvidence(
    [property: JsonRequired] int Version,
    [property: JsonRequired] CallOutcome Outcome,
    int? OriginalChars = null, int? SavedChars = null,
    int? RemovedDuplicates = null, bool? LengthLimit = null)
{
    internal bool Valid() => Version == 1 && Enum.IsDefined(Outcome) &&
        (Outcome == CallOutcome.Generation
            ? RemovedDuplicates >= 0 && LengthLimit.HasValue && OriginalChars is null && SavedChars is null
            : OriginalChars >= 0 && SavedChars >= 0 && RemovedDuplicates is null && LengthLimit is null);
}

// Сначала дочитываем одно JSON-значение. Сбой типизации этого значения не
// должен сдвинуть reader или отправить валидную строку истории в карантин.
internal sealed class EvidenceConverter : JsonConverter<MessageEvidence>
{
    public override MessageEvidence? Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
    {
        using var document = JsonDocument.ParseValue(ref reader);
        try
        {
            var value = document.RootElement.Deserialize<MessageEvidence>(options);
            return value?.Valid() == true ? value : null;
        }
        catch (JsonException) { return null; }
    }

    public override void Write(Utf8JsonWriter writer, MessageEvidence value, JsonSerializerOptions options) =>
        JsonSerializer.Serialize(writer, value, options);
}

internal sealed class DurationConverter : JsonConverter<long?>
{
    public override long? Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt64(out var ms) && ms >= 0)
            return ms;
        reader.Skip();
        return null;
    }

    public override void Write(Utf8JsonWriter writer, long? value, JsonSerializerOptions options)
    {
        if (value is { } ms) writer.WriteNumberValue(ms);
        else writer.WriteNullValue();
    }
}
