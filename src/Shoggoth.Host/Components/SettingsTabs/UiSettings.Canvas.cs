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

namespace Shoggoth.Host.Components.SettingsTabs;

public partial class UiSettings
{
    private static readonly (string Value, string Label, string Title)[] BgStyleOptions =
    [
        ("dots", "точки", "Классическая точечная сетка — как было раньше"),
        ("grid", "сетка", "Мелкая миллиметровка-чертёж"),
        ("dust", "пыль бездны", "Частицы всплывают и обтекают ноды; живут в координатах графа"),
    ];
    /// <summary>Мини-превью фона для карточки пикера (статичный SVG).</summary>
    private static MarkupString BgPreview(string value) => value switch
    {
        "dots" => new MarkupString(
            "<svg viewBox='0 0 150 44' class='edge-style-preview' aria-hidden='true'>"
            + DotsPreview() + "</svg>"),
        "grid" => new MarkupString(
            "<svg viewBox='0 0 150 44' class='edge-style-preview' aria-hidden='true'>"
            + GridPreview() + "</svg>"),
        _ => new MarkupString(
            "<svg viewBox='0 0 150 44' class='edge-style-preview' aria-hidden='true'>"
            + "<defs><radialGradient id='bgprev-dust'>"
            + "<stop offset='55%' stop-color='var(--muted)' stop-opacity='0'/>"
            + "<stop offset='100%' stop-color='var(--muted)' stop-opacity='0.3'/>"
            + "</radialGradient></defs>"
            + "<rect width='150' height='44' fill='url(#bgprev-dust)'/>"
            + "<g fill='var(--muted)'>"
            + "<circle cx='20' cy='12' r='1.2'/><circle cx='55' cy='30' r='1'/>"
            + "<circle cx='85' cy='14' r='1.4'/><circle cx='115' cy='34' r='1'/>"
            + "<circle cx='135' cy='10' r='1.1'/><circle cx='40' cy='38' r='0.9'/>"
            + "<circle cx='100' cy='24' r='0.8'/><circle cx='70' cy='8' r='0.9'/>"
            + "</g></svg>"),
    };
    private static string DotsPreview()
    {
        string dots = "<g fill='var(--muted)'>";
        for (var y = 10; y <= 34; y += 12)
        {
            for (var x = 15; x <= 135; x += 30)
            {
                dots += $"<circle cx='{x}' cy='{y}' r='1.5'/>";
            }
        }
        return dots + "</g>";
    }
    private static string GridPreview()
    {
        string lines = "<g stroke='var(--muted)' stroke-width='0.6' opacity='0.5'>";
        for (var x = 15; x < 150; x += 15)
        {
            lines += $"<line x1='{x}' y1='0' x2='{x}' y2='44'/>";
        }
        for (var y = 11; y < 44; y += 11)
        {
            lines += $"<line x1='0' y1='{y}' x2='150' y2='{y}'/>";
        }
        return lines + "</g>";
    }
    private async Task LoadBgAsync()
    {
        try
        {
            // workspace.getBgSaved читает localStorage напрямую: eval
            // заблокирован CSP, а state.bgStyle наполняется лишь после
            // workspace.init (на канве).
            var saved = await JS.InvokeAsync<string?>("workspace.getBgSaved");
            if (string.IsNullOrEmpty(saved)) return;
            using var doc = System.Text.Json.JsonDocument.Parse(saved);
            // ValueKind-проверка: битое поле (не строка) игнорируем, а не
            // роняем весь разбор — как в loadBg (workspace.js), где каждое
            // поле проверяется по типу.
            if (doc.RootElement.TryGetProperty("style", out var style) &&
                style.ValueKind == System.Text.Json.JsonValueKind.String)
            {
                var s = style.GetString();
                if (s is not null && BgStyleOptions.Any(o => o.Value == s))
                {
                    _bgStyle = s;
                }
            }
            if (doc.RootElement.TryGetProperty("anchor", out var anchor) &&
                anchor.ValueKind == System.Text.Json.JsonValueKind.String)
            {
                _bgAnchorWorld = (anchor.GetString() ?? "world") == "world";
            }
            if (doc.RootElement.TryGetProperty("dustCount", out var dustCount) &&
                dustCount.TryGetInt32(out var dustCountValue))
            {
                _bgDustCount = Math.Clamp(dustCountValue, 5, 400);
            }
            if (doc.RootElement.TryGetProperty("dustLife", out var dustLife) &&
                dustLife.TryGetInt32(out var dustLifeValue))
            {
                _bgDustLife = Math.Clamp(dustLifeValue, 3, 120);
            }
            if (doc.RootElement.TryGetProperty("gridMajor", out var gridMajor))
            {
                _bgGridMajor = gridMajor.ValueKind ==
                    System.Text.Json.JsonValueKind.True;
            }
            // BIOLUMINESCENCE: те же поля с проверкой типа (битое — игнор).
            if (doc.RootElement.TryGetProperty("bio", out var bio))
            {
                _bgBio = bio.ValueKind == System.Text.Json.JsonValueKind.True;
            }
            if (doc.RootElement.TryGetProperty("bioHalo", out var bioHalo))
            {
                _bgBioHalo = bioHalo.ValueKind == System.Text.Json.JsonValueKind.True;
            }
            if (doc.RootElement.TryGetProperty("bioColorMode", out var bioColorMode) &&
                bioColorMode.ValueKind == System.Text.Json.JsonValueKind.String)
            {
                var bcm = bioColorMode.GetString();
                if (bcm is "accent" or "custom") _bgBioColorMode = bcm;
            }
            if (doc.RootElement.TryGetProperty("bioColor", out var bioColor) &&
                bioColor.ValueKind == System.Text.Json.JsonValueKind.String)
            {
                var bc = bioColor.GetString();
                if (bc != null && bc.Length == 7 && bc[0] == '#') _bgBioColor = bc;
            }
            if (doc.RootElement.TryGetProperty("bubbleGap", out var bubbleGap) &&
                bubbleGap.TryGetInt32(out var bubbleGapValue))
            {
                _bgBubbleGap = Math.Clamp(bubbleGapValue, 15, 180);
            }
        }
        catch
        {
            // workspace.js не загружен или localStorage недоступен — дефолт.
        }
    }
    private async Task SelectBgStyle(string value)
    {
        _bgStyle = value;
        await PersistBgAsync();
    }
    private async Task OnBgAnchorChanged(Microsoft.AspNetCore.Components.ChangeEventArgs e)
    {
        _bgAnchorWorld = e.Value is true;
        await PersistBgAsync();
    }
    private async Task OnBgGridMajorChanged(Microsoft.AspNetCore.Components.ChangeEventArgs e)
    {
        _bgGridMajor = e.Value is true;
        await PersistBgAsync();
    }
    // BIOLUMINESCENCE: тумблеры/цвет/пауза выбросов — та же схема (persist → setBg).
    private async Task OnBgBioChanged(Microsoft.AspNetCore.Components.ChangeEventArgs e)
    {
        _bgBio = e.Value is true;
        await PersistBgAsync();
    }
    private async Task OnBgBioHaloChanged(Microsoft.AspNetCore.Components.ChangeEventArgs e)
    {
        _bgBioHalo = e.Value is true;
        await PersistBgAsync();
    }
    private async Task OnBgBioColorChanged(ChangeEventArgs e)
    {
        var v = e.Value?.ToString();
        if (v != null && v.Length == 7 && v[0] == '#') _bgBioColor = v;
        await PersistBgAsync();
    }
    private async Task PersistBgAsync()
    {
        try
        {
            // workspace.setBg(patch): пишет localStorage + обновляет state +
            // применяет на канве (no-op без канвы, безопасно и на странице
            // настроек). Передаём только актуальные поля — JS мерджит.
            await JS.InvokeVoidAsync("workspace.setBg", new
            {
                style = _bgStyle,
                anchor = _bgAnchorWorld ? "world" : "screen",
                dustCount = _bgDustCount,
                dustLife = _bgDustLife,
                gridMajor = _bgGridMajor,
                bio = _bgBio,
                bioHalo = _bgBioHalo,
                bioColorMode = _bgBioColorMode,
                bioColor = _bgBioColor,
                bubbleGap = _bgBubbleGap,
            });
        }
        catch
        {
            // workspace.js не загружен — фон применится при следующем
            // открытии канвы.
        }
    }
    // Перетаскивание слайдера даёт непрерывные change-события: без дебаунса
    // каждое = JS-interop + localStorage + workspace.setBg. Применяем, когда
    // юзер перестал двигать (300 мс); число в лейбле обновляется сразу (@bind).
    private System.Threading.Timer? _bgPersistTimer;

    public void Dispose()
    {
        _bgPersistTimer?.Dispose();
        _uiPrefsPersistTimer?.Dispose();
    }

    private void ScheduleBgPersist()
    {
        _bgPersistTimer?.Dispose();
        _bgPersistTimer = new System.Threading.Timer(
            _ =>
            {
                // Тикер мог дожить до удаления страницы: InvokeAsync на удалённом
                // компоненте — ObjectDisposedException, а необработанное исключение
                // в колбэке таймера роняет пул-поток. Сохранение косметики не
                // критично — гасим (Dispose выше не дождётся запущенный колбэк).
                try { _ = InvokeAsync(PersistBgAsync); }
                catch (ObjectDisposedException) { }
            },
            null, 300, System.Threading.Timeout.Infinite);
    }
    // ── Пространство: расталкивание нод (separation) ────────────────────────
    // Поведенческий параметр + производительность: выключено — перекрывающиеся
    // ноды не расходятся (можно складывать стопкой). Хранится в localStorage
    // (workspace.js: SEP_KEY), применяется на канве сразу.
    private bool _sepEnabled = true;
    private async Task LoadSepAsync()
    {
        try
        {
            // workspace.getNodeSepSaved читает localStorage напрямую: eval
            // заблокирован CSP, а state.sepEnabled наполняется лишь после
            // workspace.init (на канве).
            var saved = await JS.InvokeAsync<string?>("workspace.getNodeSepSaved");
            if (saved is not null) _sepEnabled = saved == "1";
        }
        catch
        {
            // workspace.js не загружен или localStorage недоступен — дефолт.
        }
    }
    private async Task OnSepChanged(Microsoft.AspNetCore.Components.ChangeEventArgs e)
    {
        _sepEnabled = e.Value is true;
        try
        {
            // workspace.setNodeSep: пишет localStorage + обновляет state +
            // гасит запущенный цикл разведения (no-op без канвы).
            await JS.InvokeVoidAsync("workspace.setNodeSep", _sepEnabled);
        }
        catch
        {
            // workspace.js не загружен — применится при следующем открытии канвы.
        }
    }

    // ── Интерфейс (CHAT_STYLE_EDGES волна 3) ──────────────────────────────
}
