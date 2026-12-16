using System.Text.Json;
using Shoggoth.Core.Slots;

namespace Shoggoth.Host;

internal static class GatewayDevices
{
    private static InvalidDataException Invalid() =>
        new("Адресная отправка недоступна. Шлюз передал неполный снимок устройств.");

    public static GatewayDevice[] Read(JsonElement root, IReadOnlyList<GatewayModel> rows)
    {
        if (!root.TryGetProperty("slots", out var slots) || slots.ValueKind != JsonValueKind.Array ||
            slots.GetArrayLength() > 4096) throw Invalid();
        var ids = new HashSet<string>();
        var devices = new List<GatewayDevice>();
        var summary = rows.ToDictionary(m => m.Model);
        var counts = new Dictionary<string, (int Total, int Free)>();
        foreach (var slot in slots.EnumerateArray())
        {
            var id = Hex(slot, "id", 12);
            if (!ids.Add(id)) throw Invalid();
            var free = Boolean(slot, "available") ?? throw Invalid();
            var models = Models(slot);
            foreach (var (model, context) in models)
            {
                if (!summary.TryGetValue(model, out var row) || row.Context > context) throw Invalid();
                var (total, available) = counts.GetValueOrDefault(model);
                counts[model] = (total + 1, available + (free ? 1 : 0));
            }
            // Старые коннекторы без instance входят в общие счётчики, но адресовать их нельзя.
            if (!slot.TryGetProperty("generation", out _)) continue;
            var generation = Hex(slot, "generation", 32);
            var images = Boolean(slot, "imageTransport") ?? throw Invalid();
            if (!slot.TryGetProperty("capabilitiesByModel", out var capabilities)
                || capabilities.ValueKind != JsonValueKind.Object) throw Invalid();
            var support = new Dictionary<string, DeviceModel>();
            foreach (var (name, context) in models)
            {
                if (!capabilities.TryGetProperty(name, out var properties)
                    || properties.ValueKind != JsonValueKind.Object) throw Invalid();
                support[name] = Capabilities(properties, context);
            }
            devices.Add(new GatewayDevice(id, generation, free, images, support));
        }
        foreach (var model in rows)
            if (counts.GetValueOrDefault(model.Model) != (model.Physical, model.Free)) throw Invalid();
        return devices.ToArray();
    }

    private static Dictionary<string, int> Models(JsonElement slot)
    {
        var models = new Dictionary<string, int>();
        void Add(JsonElement item, string key)
        {
            if (item.ValueKind != JsonValueKind.Object ||
                !item.TryGetProperty(key, out var name) || name.ValueKind != JsonValueKind.String ||
                !item.TryGetProperty("context", out var size) || size.ValueKind != JsonValueKind.Number ||
                !size.TryGetInt32(out var context) || context is < 512 or > 4194304 ||
                !models.TryAdd(name.GetString()!, context)) throw Invalid();
        }
        if (!slot.TryGetProperty("models", out var list)) Add(slot, "model");
        else
        {
            if (list.ValueKind != JsonValueKind.Array || list.GetArrayLength() is 0 or > 256)
                throw Invalid();
            foreach (var entry in list.EnumerateArray()) Add(entry, "id");
        }
        return models;
    }

    private static DeviceModel Capabilities(JsonElement node, int context)
    {
        var ranked = node.TryGetProperty("confidence", out var confidence);
        if (ranked && confidence.ValueKind != JsonValueKind.Object) throw Invalid();
        bool? Capability(string name)
        {
            var flag = Boolean(node, name);
            if (!ranked || !confidence.TryGetProperty(name, out var level)) return flag;
            if (level.ValueKind != JsonValueKind.String) throw Invalid();
            // Догадка по имени модели не подтверждает обязательную возможность.
            return flag == true && level.GetString() is not ("declared" or "confirmed") ? null : flag;
        }

        int? max = null;
        if (node.TryGetProperty("maxOutputTokens", out var limit))
        {
            if (limit.ValueKind != JsonValueKind.Number || !limit.TryGetInt32(out var n)
                || n is < 1 or > 4194304) throw Invalid();
            max = n;
        }
        string[]? efforts = null;
        if (node.TryGetProperty("reasoningEfforts", out var choices))
        {
            if (choices.ValueKind != JsonValueKind.Array ||
                choices.EnumerateArray().Any(v => v.ValueKind != JsonValueKind.String)) throw Invalid();
            efforts = choices.EnumerateArray().Select(v => v.GetString()!).ToArray();
        }
        return new DeviceModel(context, Capability("tools"), Capability("vision"),
            max, Capability("reasoning"), efforts);
    }

    private static bool? Boolean(JsonElement node, string key)
    {
        if (!node.TryGetProperty(key, out var value)) return null;
        return value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : throw Invalid();
    }

    private static string Hex(JsonElement node, string key, int length) =>
        node.ValueKind == JsonValueKind.Object && node.TryGetProperty(key, out var value)
        && value.ValueKind == JsonValueKind.String && value.GetString() is { } text
        && text.Length == length && text.All(char.IsAsciiHexDigitLower) ? text : throw Invalid();
}
