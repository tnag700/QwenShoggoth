using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;
using Shoggoth.Core.Agents;
using Shoggoth.Core.Chat;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Projects;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.Slots;
using Shoggoth.Core.Storage;
using Shoggoth.Host;
using Shoggoth.Host.Components;
using Shoggoth.Infrastructure.Config;
using System.IO;
using System.Text.Json;

namespace Shoggoth.Host.Components.SettingsTabs;

public partial class UiSettings
{
    private bool ShowSignatures = true;
    private bool HideToolMessages;
    private bool IgnoreReducedMotion;
    // CHAT_VISUALS волна 2: результаты тулз инлайн в строке вызова. Хранится в
    // UiPrefs (тот же ключ); применяет MessageView через страницы чата/workspace.
    private bool InlineToolResults = true;
    // Канбан-чип над нодой /workspace (KANBAN_VISIBILITY волна 1). Хранится в
    // UiPrefs (тот же ключ, что у подписей/анимаций); применяет Workspace.razor.
    private bool ShowTaskChip = true;
    // Эстетика ноды-доски «аквариум» (KANBAN_VISIBILITY волна 5). Хранится в
    // UiPrefs.BoardStyle; применяет Workspace.razor → BoardNode.
    private string _boardStyle = "classic";
    /// <summary>Варианты стиля ноды-доски: (значение, подпись, подсказка).</summary>
    private static readonly (string Value, string Label, string Title)[] BoardStyleOptions =
    [
        ("classic", "Классика", "Ёмкости-колонны + глянцевые горошины, сетка на всю высоту."),
        ("aquarium", "Аквариум", "Глубоководный резервуар: горошины плавают на уровне воды, каустики и пузырьки."),
        ("spores", "Споры", "Органические мембраны + блобы-споры с ядром и squash&stretch."),
        ("abyss", "Бездна", "Тёмные жёлоба, морской снег и пульсирующее биолюминесцентное свечение у дна."),
    ];
    // Размер стикера внимания над нодой (/workspace), px. Хранится в UiPrefs
    // (тот же ключ, что у подписей/анимаций); применяет attention.js.
    private int _attentionStickerSize = 48;
    // NOTIFICATIONS (волна 1): максимум отображаемых уведомлений и положение
    // кнопки в сайдбаре. Хранятся в UiPrefs (тот же ключ); применяет
    // NotificationPanel. Звук — инверсия shoggoth.attention-mute-v1 (читает
    // и attention.js, и этот чекбокс).
    private int _notificationsMax = 10;
    private string _notificationsPosition = "top";
    // Адаптивный троттлинг живого стрима (мс): диапазон [Min, Max] для ноды
    // (/workspace) и чата (/agents/{id}/chat). AgentStream плавает интервалом
    // реpaint'а внутри диапазона по времени рендера (EMA): быстрый рендер → Min,
    // тяжёлый → Max. Жёсткий clamp [ThrottleHardMin, ThrottleHardMax] — safety-
    // границы (юзер не выставит дикие значения). Хранятся в UiPrefs.
    private int _nodeStreamThrottleMin = 200;
    private int _nodeStreamThrottleMax = 600;
    private int _chatStreamThrottleMin = 100;
    private int _chatStreamThrottleMax = 400;
    private const int ThrottleHardMin = 100;
    private const int ThrottleHardMax = 1000;
    private bool _attentionSounds = true;
    private const string AttentionMuteKey = "shoggoth.attention-mute-v1";
    // ── Внимание (USER_ATTENTION волны 1–3) ──────────────────────────────
    // агент → имя пресета; пользовательские пресеты (маркер/цвет/свечение/
    // звук/картинка) — localStorage этого браузера. Встроенные имена
    // off/mark/glow зарезервированы (attention.js).
    private const string AttentionAssignKey = "shoggoth.attention-assign-v1";
    private const string AttentionPresetsKey = "shoggoth.attention-presets-v1";
    private static readonly string[] BuiltinAttentionPresets = ["off", "mark", "glow"];
    private static readonly JsonSerializerOptions AttentionJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };
    private Dictionary<string, string> _attentionAssign = new();
    private Dictionary<string, AttentionPresetDraft> _attentionPresets = new();
    private AttentionPresetDraft? _attentionPresetEdit;
    private string? _attentionPresetEditingName;
    private sealed class AttentionPresetDraft
    {
        public string Name { get; set; } = "";
        public string Marker { get; set; } = "!";
        public string Color { get; set; } = "";
        public int Glow { get; set; }
        public string Sound { get; set; } = "";
        public string? SoundData { get; set; }
        public string? Image { get; set; }
    }
    private IReadOnlyCollection<AgentSession> AttentionSessions =>
        Projects.Active?.Supervisor.Sessions ?? [];
    private string AttentionAssign(string agentId) =>
        _attentionAssign.TryGetValue(agentId, out var v) ? v : "off";
    private async Task OnAttentionChange(string agentId, ChangeEventArgs e)
    {
        _attentionAssign[agentId] = e.Value?.ToString() ?? "off";
        await PersistAssign();
    }
    private async Task PersistAssign()
    {
        try
        {
            await JS.InvokeVoidAsync("setItem", AttentionAssignKey,
                JsonSerializer.Serialize(_attentionAssign));
            await OnStatus.InvokeAsync("Настройка сохранена (этот браузер).");
        }
        catch
        {
            await OnStatus.InvokeAsync("Не удалось сохранить: localStorage недоступен.");
        }
    }
    private async Task PersistPresets()
    {
        try
        {
            await JS.InvokeVoidAsync("setItem", AttentionPresetsKey,
                JsonSerializer.Serialize(_attentionPresets, AttentionJson));
        }
        catch
        {
            await OnStatus.InvokeAsync("Не удалось сохранить: localStorage недоступен.");
        }
    }
    private void NewPreset()
    {
        _attentionPresetEdit = new AttentionPresetDraft();
        _attentionPresetEditingName = null;
    }
    private void EditPreset(string name)
    {
        if (!_attentionPresets.TryGetValue(name, out var def)) return;
        _attentionPresetEdit = new AttentionPresetDraft
        {
            Name = name,
            Marker = def.Marker,
            Color = def.Color,
            Glow = def.Glow,
            Sound = def.Sound,
            SoundData = def.SoundData,
            Image = def.Image,
        };
        _attentionPresetEditingName = name;
    }
    private void CancelPreset()
    {
        _attentionPresetEdit = null;
        _attentionPresetEditingName = null;
    }
    private async Task SavePreset()
    {
        var draft = _attentionPresetEdit;
        if (draft is null) return;
        var name = draft.Name.Trim();
        if (name.Length == 0 || BuiltinAttentionPresets.Contains(name))
        {
            await OnStatus.InvokeAsync("Имя пресета пустое или зарезервировано (off/mark/glow).");
            return;
        }
        if (_attentionPresetEditingName is { } old && old != name)
        {
            _attentionPresets.Remove(old);
            // Агенты, назначенные на старое имя, переезжают на новое — иначе
            // они молча откатились бы к «выкл» (assign ссылается на имя).
            var renamed = false;
            foreach (var key in _attentionAssign.Keys.ToList())
            {
                if (_attentionAssign[key] == old)
                {
                    _attentionAssign[key] = name;
                    renamed = true;
                }
            }
            if (renamed)
            {
                await PersistAssign();
            }
        }
        _attentionPresets[name] = draft;
        _attentionPresetEdit = null;
        _attentionPresetEditingName = null;
        await PersistPresets();
        await OnStatus.InvokeAsync($"Пресет «{name}» сохранён (этот браузер).");
    }
    private async Task DeletePreset(string name)
    {
        _attentionPresets.Remove(name);
        await PersistPresets();
        await OnStatus.InvokeAsync($"Пресет «{name}» удалён.");
    }
    private async Task ExportPresets()
    {
        var json = JsonSerializer.Serialize(_attentionPresets, AttentionJson);
        await JS.InvokeVoidAsync("attentionExport", json);
    }
    private async Task ImportPresets(InputFileChangeEventArgs e)
    {
        const long max = 512 * 1024;
        if (e.File.Size > max)
        {
            await OnStatus.InvokeAsync("Файл больше 512 КиБ.");
            return;
        }
        try
        {
            using var reader = new StreamReader(e.File.OpenReadStream(max));
            var imported = JsonSerializer.Deserialize<Dictionary<string, AttentionPresetDraft>>(
                await reader.ReadToEndAsync(), AttentionJson);
            if (imported is null) throw new JsonException();
            foreach (var (name, def) in imported)
            {
                if (BuiltinAttentionPresets.Contains(name)) continue;
                // Импорт — чужой файл: зажимаем значения в диапазоны редактора,
                // иначе битый JSON может раздуть localStorage (длинный маркер)
                // или выставить свечение вне 0..3.
                var marker = def.Marker ?? "";
                def.Marker = marker.Length > 8 ? marker[..8] : marker;
                def.Glow = Math.Clamp(def.Glow, 0, 3);
                _attentionPresets[name] = def;
            }
            await PersistPresets();
            await OnStatus.InvokeAsync($"Импортировано пресетов: {imported.Count}.");
        }
        catch (JsonException)
        {
            await OnStatus.InvokeAsync("Не удалось разобрать JSON пресетов.");
        }
    }
    private async Task OnPresetSoundFile(InputFileChangeEventArgs e)
    {
        if (_attentionPresetEdit is null) return;
        const long max = 300 * 1024;
        if (e.File.Size > max)
        {
            await OnStatus.InvokeAsync("Файл звука больше 300 КиБ.");
            return;
        }
        _attentionPresetEdit.SoundData = await ReadDataUrl(e, max);
    }
    private async Task OnPresetImageFile(InputFileChangeEventArgs e)
    {
        if (_attentionPresetEdit is null) return;
        const long max = 200 * 1024;
        if (e.File.Size > max)
        {
            await OnStatus.InvokeAsync("Картинка больше 200 КиБ.");
            return;
        }
        _attentionPresetEdit.Image = await ReadDataUrl(e, max);
    }
    private static async Task<string> ReadDataUrl(InputFileChangeEventArgs e, long max)
    {
        var file = e.File;
        await using var ms = new MemoryStream((int)file.Size);
        await file.OpenReadStream(max).CopyToAsync(ms);
        return $"data:{file.ContentType};base64,{Convert.ToBase64String(ms.ToArray())}";
    }
    // Пачка дефолтных стикеров (tools/slice-stickers.ps1 нарезал лист в
    // wwwroot/assets/stickers). В пресете хранится путь, не data-URL —
    // localStorage не раздувается, экспорт/импорт остаётся лёгким.
    private static readonly string[] AttentionStickerNames =
    [
        "idle", "attention", "question", "success", "error", "thinking",
        "busy", "sleeping", "confused", "happy", "concerned", "exhausted",
        "working", "report-ready", "waiting", "critical", "info", "warning",
        "idea", "done", "asking", "please", "tired", "stressed",
    ];
    private static string AttentionStickerPath(string name) =>
        "/assets/stickers/" + name + ".png";
    private void PickSticker(string? name)
    {
        if (_attentionPresetEdit is not null)
        {
            _attentionPresetEdit.Image = name is null ? null : AttentionStickerPath(name);
        }
    }
    private static string DescribePreset(AttentionPresetDraft def)
    {
        var parts = new List<string>();
        if (!string.IsNullOrEmpty(def.Image)) parts.Add("картинка");
        else if (!string.IsNullOrEmpty(def.Marker)) parts.Add($"маркер «{def.Marker}»");
        if (!string.IsNullOrEmpty(def.Color)) parts.Add($"цвет {def.Color}");
        if (def.Glow > 0) parts.Add($"свечение {def.Glow}");
        if (!string.IsNullOrEmpty(def.Sound)) parts.Add($"звук {def.Sound}");
        return parts.Count == 0 ? "пустой" : string.Join(", ", parts);
    }
    // ── Тема (тёмная/светлая/системная) — localStorage этого браузера ────
    // Применяет theme.js (атрибут data-theme на <html>); здесь — выбор юзера.
    private string _themePref = "dark";
    private async Task OnThemeChanged(ChangeEventArgs e)
    {
        _themePref = e.Value?.ToString() ?? "dark";
        try
        {
            await JS.InvokeVoidAsync("shoggothTheme.set", _themePref);
        }
        catch
        {
            // theme.js не загружен — тема не применится, настройка не критична.
        }
    }
}
