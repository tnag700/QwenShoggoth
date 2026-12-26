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

    /// <summary>Сообщение пользователю: родитель показывает его в общей строке status.</summary>
    [Parameter] public EventCallback<string> OnStatus { get; set; }
    protected override void OnInitialized()
    {
        _ = LoadEdgeStyleAsync();
        _ = LoadSpawnStyleAsync();
        _ = LoadAnimAsync();
        _ = LoadSquirmEcoAsync();
        _ = LoadBgAsync();
        _ = LoadSepAsync();
    }

    private string _edgeStyle = "line";
    /// <summary>Пресеты стиля рёбер для пикера (реестр в workspace.js: EDGE_STYLES).</summary>
    private static readonly (string Value, string Label, string D, string Cls)[] EdgeStyleOptions =
    [
        ("line", "прямые", "M 12 22 L 138 22", "ws-edge"),
        ("tentacle", "щупальца", "M 12 14 L 138 20 L 138 24 L 12 30 Z", "ws-edge ws-edge--tentacle"),
        ("pulse", "пульс", "M 12 22 Q 75 12 138 22", "ws-edge ws-edge--pulse"),
        ("glow", "свечение", "M 12 22 Q 75 12 138 22", "ws-edge ws-edge--glow"),
        ("squirm", "живое щупальце", "M 12 15 Q 50 8 75 22 Q 100 36 138 21 L 138 23 Q 100 38 75 26 Q 50 12 12 31 Z", "ws-edge ws-edge--squirm"),
    ];
    private async Task LoadEdgeStyleAsync()
    {
        try
        {
            // workspace.getEdgeStyleSaved читает localStorage напрямую: eval
            // заблокирован CSP, а state.edgeStyle наполняется лишь после
            // workspace.init (на канве).
            var saved = await JS.InvokeAsync<string?>("workspace.getEdgeStyleSaved");
            if (!string.IsNullOrEmpty(saved))
            {
                _edgeStyle = saved;
            }
        }
        catch
        {
            // workspace.js не загружен или localStorage недоступен — дефолт.
        }
    }
    private async Task SelectEdgeStyle(string value)
    {
        _edgeStyle = value;
        try
        {
            // workspace.setEdgeStyle: пишет localStorage + обновляет state +
            // перерисовывает рёбра (drawEdges — no-op без канвы, безопасно
            // и на странице настроек).
            await JS.InvokeVoidAsync("workspace.setEdgeStyle", value);
        }
        catch
        {
            // workspace.js не загружен — стиль применится при следующем
            // открытии канвы.
        }
    }
    /// <summary>
    /// Выбор стиля ноды-доски (KANBAN_VISIBILITY волна 5): состояние в UiPrefs
    /// (PersistUiPrefs пишет весь блоб целиком), применяет Workspace.razor.
    /// </summary>
    private async Task SelectBoardStyle(string value)
    {
        _boardStyle = value;
        await PersistUiPrefs();
    }
    // ── Пространство: стиль спавна нод (WORKSPACE_AESTHETICS волна 1) ──────
    private string _spawnStyle = "tree";
    /// <summary>Пресеты стиля спавна для пикера (реестр в workspace.js: SPAWN_STYLES).</summary>
    private static readonly (string Value, string Label, string Title)[] SpawnStyleOptions =
    [
        ("tree", "дерево", "Строгая иерархия: дети в колонку под родителем, порядок всегда читаем"),
        ("colony", "колония", "Органика: дети вокруг родителя, семья «пузырём», separation разводит"),
        ("tentacle", "щупальце", "Шогготская эстетика: дети раскрываются веером из родителя, как щупальца"),
        ("spiral", "спираль", "Филлотаксис: дети по золотому углу вокруг родителя — органично и детерминированно"),
    ];
    /// <summary>Мини-превью раскладки для карточки пикера (статичный SVG).</summary>
    private static MarkupString SpawnPreview(string value) => value switch
    {
        "tree" => new MarkupString(SpawnSvg(SpawnTreeBody())),
        "colony" => new MarkupString(SpawnSvg(SpawnColonyBody())),
        "tentacle" => new MarkupString(SpawnSvg(SpawnTentacleBody())),
        _ => new MarkupString(SpawnSvg(SpawnSpiralBody())),
    };
    private static string SpawnSvg(string body) =>
        "<svg viewBox='0 0 150 44' class='edge-style-preview' aria-hidden='true'>" + body + "</svg>";
    private static string SpawnTreeBody() =>
        "<g stroke='var(--muted)' stroke-width='1' opacity='0.5'>"
        + "<line x1='75' y1='15' x2='30' y2='27'/><line x1='75' y1='15' x2='75' y2='27'/><line x1='75' y1='15' x2='120' y2='27'/></g>"
        + "<g fill='var(--muted)' opacity='0.85'>"
        + "<rect x='58' y='4' width='34' height='11' rx='2'/>"
        + "<rect x='17' y='27' width='26' height='11' rx='2'/>"
        + "<rect x='62' y='27' width='26' height='11' rx='2'/>"
        + "<rect x='107' y='27' width='26' height='11' rx='2'/></g>";
    private static string SpawnColonyBody() =>
        "<g stroke='var(--muted)' stroke-width='0.8' opacity='0.3'>"
        + "<line x1='75' y1='22' x2='30' y2='10'/><line x1='75' y1='22' x2='118' y2='12'/>"
        + "<line x1='75' y1='22' x2='24' y2='33'/><line x1='75' y1='22' x2='120' y2='32'/>"
        + "<line x1='75' y1='22' x2='75' y2='36'/></g>"
        + "<g fill='var(--muted)' opacity='0.85'>"
        + "<rect x='62' y='16' width='26' height='12' rx='3'/>"
        + "<rect x='22' y='5' width='16' height='10' rx='3'/>"
        + "<rect x='110' y='7' width='16' height='10' rx='3'/>"
        + "<rect x='16' y='28' width='16' height='10' rx='3'/>"
        + "<rect x='112' y='27' width='16' height='10' rx='3'/>"
        + "<rect x='67' y='31' width='16' height='10' rx='3'/></g>";
    private static string SpawnTentacleBody() =>
        "<g stroke='var(--muted)' stroke-width='1' opacity='0.5' fill='none'>"
        + "<path d='M75 15 Q60 22 40 26'/><path d='M75 15 Q75 22 75 28'/>"
        + "<path d='M75 15 Q90 22 110 26'/><path d='M75 15 Q45 20 18 30'/>"
        + "<path d='M75 15 Q105 20 132 30'/></g>"
        + "<g fill='var(--muted)' opacity='0.85'>"
        + "<rect x='62' y='4' width='26' height='11' rx='2'/>"
        + "<rect x='32' y='24' width='16' height='10' rx='2'/>"
        + "<rect x='67' y='26' width='16' height='10' rx='2'/>"
        + "<rect x='102' y='24' width='16' height='10' rx='2'/>"
        + "<rect x='10' y='28' width='16' height='10' rx='2'/>"
        + "<rect x='124' y='28' width='16' height='10' rx='2'/></g>";
    private static string SpawnSpiralBody()
    {
        // Филлотаксис: дети вокруг родителя по золотому углу (радиус √i).
        const double cx = 75, cy = 22;
        // Инвариантная культура: под ru-RU формат «F1» даёт «58,4» — SVG-атрибут
        // с запятой браузер не парсит, и превью съезжает в левый верхний угол.
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        string lines = "", rects = "";
        for (var i = 0; i < 5; i++)
        {
            var ang = Math.PI / 2 + i * 2.399963; // золотой угол
            var r = 10 + 3.2 * Math.Sqrt(i + 1);
            var x = cx + Math.Cos(ang) * r * 1.7;
            var y = cy + Math.Sin(ang) * r * 0.75;
            lines += $"<line x1='{cx.ToString("F1", inv)}' y1='{cy.ToString("F1", inv)}' "
                + $"x2='{x.ToString("F1", inv)}' y2='{y.ToString("F1", inv)}'/>";
            rects += $"<rect x='{(x - 8).ToString("F1", inv)}' "
                + $"y='{(y - 5).ToString("F1", inv)}' width='16' height='10' rx='2'/>";
        }
        return "<g stroke='var(--muted)' stroke-width='1' opacity='0.4'>" + lines + "</g>"
            + "<g fill='var(--muted)' opacity='0.85'>"
            + $"<rect x='{(cx - 13).ToString("F1", inv)}' y='{(cy - 6).ToString("F1", inv)}' "
            + "width='26' height='12' rx='2'/>" + rects + "</g>";
    }
    private async Task LoadSpawnStyleAsync()
    {
        try
        {
            // workspace.getSpawnStyleSaved читает localStorage напрямую: eval
            // заблокирован CSP, а state.spawnStyle наполняется лишь после
            // workspace.init (на канве).
            var saved = await JS.InvokeAsync<string?>("workspace.getSpawnStyleSaved");
            if (!string.IsNullOrEmpty(saved) && SpawnStyleOptions.Any(o => o.Value == saved))
            {
                _spawnStyle = saved;
            }
        }
        catch
        {
            // workspace.js не загружен или localStorage недоступен — дефолт.
        }
    }
    private async Task SelectSpawnStyle(string value)
    {
        _spawnStyle = value;
        try
        {
            // workspace.setSpawnStyle: пишет localStorage + обновляет state
            // (no-op без канвы, безопасно и на странице настроек).
            await JS.InvokeVoidAsync("workspace.setSpawnStyle", value);
        }
        catch
        {
            // workspace.js не загружен — стиль применится при следующем
            // открытии канвы.
        }
    }
    // ── Пространство: анимации рождения/смерти (WORKSPACE_AESTHETICS волна 2) ──
    private bool _animEnabled = true;
    private async Task LoadAnimAsync()
    {
        try
        {
            // workspace.getAnimSaved читает localStorage напрямую: eval
            // заблокирован CSP, а state.animEnabled наполняется лишь после
            // workspace.init (на канве).
            var saved = await JS.InvokeAsync<string?>("workspace.getAnimSaved");
            if (saved is not null) _animEnabled = saved == "1";
        }
        catch
        {
            // workspace.js не загружен или localStorage недоступен — дефолт.
        }
    }
    private async Task OnAnimChanged(Microsoft.AspNetCore.Components.ChangeEventArgs e)
    {
        _animEnabled = e.Value is true;
        try
        {
            // workspace.setAnimEnabled: пишет localStorage + обновляет state
            // (no-op без канвы, безопасно и на странице настроек).
            await JS.InvokeVoidAsync("workspace.setAnimEnabled", _animEnabled);
        }
        catch
        {
            // workspace.js не загружен — применится при следующем открытии канвы.
        }
    }
    // ── Производительность интерфейса: экономный режим щупалец ──────────────
    // Кап ~30 fps физики squirm (Настройки → Производительность интерфейса).
    // По умолчанию выключен (плавные 60 fps); включённый — вдвое дешевле на
    // слабых машинах. Хранится в localStorage (workspace.js: SQUIRM_ECO_KEY).
    private bool _squirmEco;
    private async Task LoadSquirmEcoAsync()
    {
        try
        {
            // workspace.getSquirmEcoSaved читает localStorage напрямую: eval
            // заблокирован CSP, а state.squirmEco наполняется лишь после
            // workspace.init (на канве).
            var saved = await JS.InvokeAsync<string?>("workspace.getSquirmEcoSaved");
            if (saved is not null) _squirmEco = saved == "1";
        }
        catch
        {
            // workspace.js не загружен или localStorage недоступен — дефолт.
        }
    }
    private async Task OnSquirmEcoChanged(Microsoft.AspNetCore.Components.ChangeEventArgs e)
    {
        _squirmEco = e.Value is true;
        try
        {
            // workspace.setSquirmEco: пишет localStorage + обновляет state
            // (no-op без канвы, безопасно и на странице настроек).
            await JS.InvokeVoidAsync("workspace.setSquirmEco", _squirmEco);
        }
        catch
        {
            // workspace.js не загружен — применится при следующем открытии канвы.
        }
    }
    // ── Пространство: фон канвы (реестр в workspace.js: BG_STYLES) ──────────
    private string _bgStyle = "dust";
    private bool _bgAnchorWorld = true;
    private int _bgDustCount = 150;
    private int _bgDustLife = 20;
    private bool _bgGridMajor = true;
    // BIOLUMINESCENCE: свечение активных нод в пыли бездны (только тёмная тема).
    private bool _bgBio = true;
    private bool _bgBioHalo = true;
    private string _bgBioColorMode = "accent"; // 'accent' | 'custom'
    private string _bgBioColor = "#67e8f9";
    private int _bgBubbleGap = 60;             // пауза выбросов пузырей, сек
    /// <summary>Пресеты фона канвы для пикера (реестр в workspace.js: BG_STYLES).</summary>
    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!firstRender)
        {
            return;
        }
        try
        {
            _themePref = await JS.InvokeAsync<string?>("shoggothTheme.get")
                         ?? "dark";
        }
        catch
        {
            // best-effort: дефолт «тёмная».
        }
        // Личные настройки — из localStorage этого браузера (UiPrefs).
        // Недоступен — дефолт (подписи вкл).
        try
        {
            var json = await JS.InvokeAsync<string?>("getItem", UiPrefs.StorageKey);
            var prefs = UiPrefs.Parse(json);
            ShowSignatures = prefs.ShowSignatures;
            HideToolMessages = prefs.HideToolMessages;
            IgnoreReducedMotion = prefs.IgnoreReducedMotion;
            InlineToolResults = prefs.InlineToolResults;
            ShowTaskChip = prefs.ShowTaskChip;
            _boardStyle = BoardStyleOptions.Any(o => o.Value == prefs.BoardStyle)
                ? prefs.BoardStyle
                : "classic";
            _attentionStickerSize = Math.Clamp(prefs.AttentionStickerSize, 24, 160);
            _notificationsMax = Math.Clamp(prefs.NotificationsMax, 3, 50);
            _notificationsPosition = prefs.NotificationsPosition == "bottom" ? "bottom" : "top";
            _nodeStreamThrottleMin = Math.Clamp(prefs.NodeStreamThrottleMin, ThrottleHardMin, ThrottleHardMax);
            _nodeStreamThrottleMax = Math.Clamp(prefs.NodeStreamThrottleMax, ThrottleHardMin, ThrottleHardMax);
            _chatStreamThrottleMin = Math.Clamp(prefs.ChatStreamThrottleMin, ThrottleHardMin, ThrottleHardMax);
            _chatStreamThrottleMax = Math.Clamp(prefs.ChatStreamThrottleMax, ThrottleHardMin, ThrottleHardMax);
            if (_nodeStreamThrottleMin > _nodeStreamThrottleMax) _nodeStreamThrottleMax = _nodeStreamThrottleMin;
            if (_chatStreamThrottleMin > _chatStreamThrottleMax) _chatStreamThrottleMax = _chatStreamThrottleMin;
            // Звук внимания: хранится инверсией (mute=true → звук выкл).
            // attention.js читает ключ через JSON.parse: сырое true/false →
            // boolean, любая кавычковая строка → truthy («заглушено»). Чекбокс
            // пишет сырое "true"/"false"; кавычковое значение тоже считаем
            // «выключено» — повторяем truthiness readJson (страховка на всякий
            // случай, хотя текущие писатели ключа его не создают).
            var muteRaw = await JS.InvokeAsync<string?>("getItem", AttentionMuteKey);
            var muted = muteRaw is not null
                && (muteRaw.StartsWith('"') || (bool.TryParse(muteRaw, out var m) && m));
            _attentionSounds = !muted;
            var assignJson = await JS.InvokeAsync<string?>("getItem", AttentionAssignKey);
            _attentionAssign = string.IsNullOrWhiteSpace(assignJson)
                ? new()
                : JsonSerializer.Deserialize<Dictionary<string, string>>(assignJson) ?? new();
            var presetsJson = await JS.InvokeAsync<string?>("getItem", AttentionPresetsKey);
            _attentionPresets = string.IsNullOrWhiteSpace(presetsJson)
                ? new()
                : JsonSerializer.Deserialize<Dictionary<string, AttentionPresetDraft>>(
                    presetsJson, AttentionJson) ?? new();
        }
        catch
        {
            // best-effort
        }
        StateHasChanged();
    }
    // Перетаскивание слайдера (BoundedSlider) даёт непрерывные @oninput-события:
    // без дебаунса каждое = JS-interop + localStorage + мигание статус-строки.
    // Тот же паттерн, что у ScheduleBgPersist (UiSettings.Canvas.cs): сохраняем,
    // когда юзер перестал двигать (300 мс); само значение обновляется сразу (@bind).
    private System.Threading.Timer? _uiPrefsPersistTimer;

    // Ползунки min/max независимы — юзер может тянуть min выше max. Нормализуем
    // здесь же (паритет с чтением настроек: max подтягивается к min), иначе
    // сессия жила бы с переставленными границами (AgentStream плавает в
    // [max,min]), а перезагрузка — уже с нормализованными: расхождение вида.
    private void OnThrottleRangeChanged()
    {
        if (_nodeStreamThrottleMax < _nodeStreamThrottleMin) _nodeStreamThrottleMax = _nodeStreamThrottleMin;
        if (_chatStreamThrottleMax < _chatStreamThrottleMin) _chatStreamThrottleMax = _chatStreamThrottleMin;
        ScheduleUiPrefsPersist();
    }

    private void ScheduleUiPrefsPersist()
    {
        _uiPrefsPersistTimer?.Dispose();
        _uiPrefsPersistTimer = new System.Threading.Timer(
            _ =>
            {
                // Тикер мог дожить до удаления страницы: InvokeAsync на удалённом
                // компоненте — ObjectDisposedException, гасим (Dispose выше не
                // дождётся запущенный колбэк).
                try { _ = InvokeAsync(PersistUiPrefs); }
                catch (ObjectDisposedException) { }
            },
            null, 300, System.Threading.Timeout.Infinite);
    }

    /// <summary>
    /// Сохраняет весь UiPrefs целиком (ShowSignatures + HideToolMessages +
    /// IgnoreReducedMotion + ShowTaskChip + BoardStyle + AttentionStickerSize +
    /// NotificationsMax + NotificationsPosition + NodeStreamThrottle* +
    /// ChatStreamThrottle*): сериализация идёт по полям, поэтому любой
    /// контрол пишет все — иначе остальные сбрасывались бы в дефолт.
    /// </summary>
    private async Task PersistUiPrefs()
    {
        try
        {
            await JS.InvokeVoidAsync("setItem", UiPrefs.StorageKey,
                UiPrefs.Serialize(new UiPrefs.Prefs
                {
                    ShowSignatures = ShowSignatures,
                    HideToolMessages = HideToolMessages,
                    IgnoreReducedMotion = IgnoreReducedMotion,
                    InlineToolResults = InlineToolResults,
                    ShowTaskChip = ShowTaskChip,
                    BoardStyle = _boardStyle,
                    AttentionStickerSize = _attentionStickerSize,
                    NotificationsMax = _notificationsMax,
                    NotificationsPosition = _notificationsPosition,
                    NodeStreamThrottleMin = _nodeStreamThrottleMin,
                    NodeStreamThrottleMax = _nodeStreamThrottleMax,
                    ChatStreamThrottleMin = _chatStreamThrottleMin,
                    ChatStreamThrottleMax = _chatStreamThrottleMax,
                }));
            await OnStatus.InvokeAsync("Настройка сохранена (этот браузер).");
        }
        catch
        {
            await OnStatus.InvokeAsync("Не удалось сохранить: localStorage недоступен.");
        }
    }
    /// <summary>Звук внимания — в shoggoth.attention-mute-v1 (инверсия:
    /// чекбокс «звуки вкл» = mute=false). Читает и attention.js (пресеты).</summary>
    private async Task PersistAttentionSounds()
    {
        try
        {
            await JS.InvokeVoidAsync("setItem", AttentionMuteKey,
                (!_attentionSounds).ToString().ToLowerInvariant());
            await OnStatus.InvokeAsync("Настройка сохранена (этот браузер).");
        }
        catch
        {
            await OnStatus.InvokeAsync("Не удалось сохранить: localStorage недоступен.");
        }
    }
}
