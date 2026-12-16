using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Shoggoth.Core.Specifications;

public static class SpecJson
{
    public const int MaxBytes = 8 * 1024 * 1024;
    public const int MaxStorageBytes = 64 * 1024 * 1024;

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        MaxDepth = 32,
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) }
    };

    internal static string Hash(string data) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(data)));

    public static SpecDocument Import(string data)
    {
        Limit(data);
        return Read<SpecDocument>(Encoding.UTF8.GetBytes(data));
    }

    public static string Export(SpecDocument document)
    {
        var data = JsonSerializer.Serialize(document, Options);
        Limit(data);
        return data;
    }

    private static void Limit(string data)
    {
        if (Encoding.UTF8.GetByteCount(data) > MaxBytes)
            throw new InvalidDataException("Допустимо до 8 МиБ в UTF-8.");
    }

    private static T Read<T>(byte[] data) where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(data, Options) ?? throw new InvalidDataException("Пустой документ.");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"Некорректный JSON · {ex.Path} · строка {ex.LineNumber + 1}. Проверьте поля и дубли ключей.", ex);
        }
    }

    // Контроль целостности локального снимка, включая версии, разрешение и историю.
    private sealed record FileData(int Format, string Digest, JsonElement Snapshot);

    internal static byte[] Serialize(SpecSnapshot s)
    {
        var payload = JsonSerializer.SerializeToElement(s, Options);
        var data = JsonSerializer.SerializeToUtf8Bytes(new FileData(1, Hash(JsonSerializer.Serialize(payload, Options)), payload), Options);
        if (data.Length > MaxStorageBytes) throw new InvalidDataException("История заняла более 64 МиБ. Сохраните архив.");
        return data;
    }

    internal static SpecSnapshot Load(byte[] data, string project)
    {
        var file = Read<FileData>(data);
        var payload = file.Snapshot.GetRawText();
        if (file.Format != 1 || Hash(payload) != file.Digest)
            throw new InvalidDataException("Неизвестная версия или повреждённый снимок.");
        var s = Read<SpecSnapshot>(Encoding.UTF8.GetBytes(payload));
        if (s.Project != project || s.Revision <= 0)
            throw new InvalidDataException("Неизвестная версия, другой проект или повреждённый снимок.");
        var graph = SpecificationGraph.Create(s.Document);
        Export(s.Document);
        if (graph.Nodes.Count != s.Versions.Count || graph.Nodes.Keys.Any(id => !s.Versions.ContainsKey(id)))
            throw new InvalidDataException("Неверные версии узлов.");
        return s;
    }
}
