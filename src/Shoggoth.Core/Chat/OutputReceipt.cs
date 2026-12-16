using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Shoggoth.Core.Security;
using Shoggoth.Core.Tools;

namespace Shoggoth.Core.Chat;

/// <summary>Ожидаемое содержимое сохранённого AutoCap. Имя допустимо только в каталоге агента.</summary>
public sealed record OutputReceipt(string Name, int Bytes, string? Sha256, int? StoredPreviewChars = null)
{
    public const int Limit = 8 * 1024 * 1024;

    public bool Valid() => OutputSearch.IsAttachmentName(Name) && Bytes >= 0 && StoredPreviewChars is not < 0 &&
        (Bytes > Limit ? Sha256 is null : Sha256 is { Length: 64 } && Sha256.All(char.IsAsciiHexDigitUpper));

    public static OutputReceipt? FromSave(string path, string content, string preview)
    {
        try
        {
            var name = Path.GetFileName(path);
            if (!OutputSearch.IsAttachmentName(name)) return null;
            // Тот же формат, что у FileAgentStore.SaveAttachment, UTF-8 без BOM.
            var clean = SecretRedactor.Redact(content);
            var length = Encoding.UTF8.GetByteCount(clean);
            var hash = length > Limit ? null : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(clean)));
            return new(name, length, hash, SecretRedactor.Redact(preview).Length);
        }
        catch (Exception)
        {
            // Проблема диагностики не должна отменить успешное сокращение результата.
            return null;
        }
    }

    public override string ToString() => nameof(OutputReceipt);
}

internal sealed class OutputReceiptConverter : JsonConverter<OutputReceipt>
{
    public override OutputReceipt? Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
    {
        using var document = JsonDocument.ParseValue(ref reader);
        try
        {
            var output = document.RootElement.Deserialize<OutputReceipt>(options);
            return output?.Valid() == true ? output : null;
        }
        catch (JsonException) { return null; }
    }

    public override void Write(Utf8JsonWriter writer, OutputReceipt value, JsonSerializerOptions options) =>
        JsonSerializer.Serialize(writer, value, options);
}
