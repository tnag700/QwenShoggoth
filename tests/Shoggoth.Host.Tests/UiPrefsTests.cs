using Shoggoth.Host;
using Xunit;

namespace Shoggoth.Host.Tests;

/// <summary>
/// UiPrefs: личные настройки UI (localStorage этого браузера). Политика та же,
/// что у конфигов хоста: пустой/битый JSON → дефолты, а не падение. Отдельная
/// проверка — имена полей сериализации: их читает workspace.js
/// (ignoreReducedMotion), расхождение молча сломало бы оверрайд анимаций.
/// </summary>
public class UiPrefsTests
{
    // — Parse: дефолты —

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Parse_NullOrEmpty_Defaults(string? json)
    {
        var prefs = UiPrefs.Parse(json);
        Assert.True(prefs.ShowSignatures);
        Assert.False(prefs.HideToolMessages);
        Assert.False(prefs.IgnoreReducedMotion);
        Assert.Equal(48, prefs.AttentionStickerSize);
        Assert.True(prefs.ShowTaskChip); // KANBAN_VISIBILITY волна 1
        Assert.Equal("classic", prefs.BoardStyle); // волна 5
    }

    [Theory]
    [InlineData("{not json")]
    [InlineData("[1,2,3]")]
    [InlineData("""{"ShowSignatures":"да"}""")] // не-bool → JsonException
    public void Parse_BrokenJson_Defaults(string json)
    {
        var prefs = UiPrefs.Parse(json);
        Assert.True(prefs.ShowSignatures);
        Assert.False(prefs.HideToolMessages);
        Assert.False(prefs.IgnoreReducedMotion);
        Assert.Equal(48, prefs.AttentionStickerSize);
        Assert.True(prefs.ShowTaskChip);
        Assert.Equal("classic", prefs.BoardStyle);
    }

    [Fact]
    public void Parse_PartialJson_MissingFields_Default()
    {
        // Запись старого формата (до IgnoreReducedMotion) — поле по дефолту.
        var prefs = UiPrefs.Parse("""{"ShowSignatures":false}""");
        Assert.False(prefs.ShowSignatures);
        Assert.False(prefs.HideToolMessages);
        Assert.False(prefs.IgnoreReducedMotion);
        Assert.Equal(48, prefs.AttentionStickerSize);
        // Запись до KANBAN_VISIBILITY (волн 1/5): чип по дефолту виден,
        // стиль ноды-доски — classic.
        Assert.True(prefs.ShowTaskChip);
        Assert.Equal("classic", prefs.BoardStyle);
    }

    // — Round-trip —

    [Theory]
    [InlineData(true, true, true, 48)]
    [InlineData(false, false, false, 48)]
    [InlineData(true, false, false, 24)]
    [InlineData(false, true, true, 160)]
    public void RoundTrip_Preserves_AllFields(bool showSignatures, bool hideToolMessages, bool ignoreReducedMotion, int stickerSize)
    {
        var original = new UiPrefs.Prefs
        {
            ShowSignatures = showSignatures,
            HideToolMessages = hideToolMessages,
            IgnoreReducedMotion = ignoreReducedMotion,
            AttentionStickerSize = stickerSize,
        };

        var parsed = UiPrefs.Parse(UiPrefs.Serialize(original));

        Assert.Equal(original.ShowSignatures, parsed.ShowSignatures);
        Assert.Equal(original.HideToolMessages, parsed.HideToolMessages);
        Assert.Equal(original.IgnoreReducedMotion, parsed.IgnoreReducedMotion);
        Assert.Equal(original.AttentionStickerSize, parsed.AttentionStickerSize);
    }

    // — Контракт с workspace.js / attention.js —

    [Fact]
    public void Serialize_FieldNames_MatchJsReader()
    {
        // workspace.js читает p.IgnoreReducedMotion, attention.js —
        // p.AttentionStickerSize из этого же ключа (UI_PREFS_KEY). Имена
        // полей — PascalCase как свойства C#; если когда-нибудь появится
        // camelCase-политика, JS-ридеры надо править.
        var json = UiPrefs.Serialize(new UiPrefs.Prefs { IgnoreReducedMotion = true });
        Assert.Contains("\"IgnoreReducedMotion\":true", json);
        Assert.Contains("\"ShowSignatures\":true", json);
        Assert.Contains("\"AttentionStickerSize\":48", json);
    }

    // — NOTIFICATIONS (волна 1): NotificationsMax / NotificationsPosition —

    [Fact]
    public void Parse_NotificationDefaults()
    {
        var prefs = UiPrefs.Parse(null);
        Assert.Equal(10, prefs.NotificationsMax);
        Assert.Equal("top", prefs.NotificationsPosition);
    }

    [Fact]
    public void Parse_BrokenJson_NotificationDefaults()
    {
        var prefs = UiPrefs.Parse("{not json");
        Assert.Equal(10, prefs.NotificationsMax);
        Assert.Equal("top", prefs.NotificationsPosition);
    }

    [Fact]
    public void RoundTrip_NotificationFields()
    {
        var original = new UiPrefs.Prefs
        {
            NotificationsMax = 25,
            NotificationsPosition = "bottom",
        };

        var parsed = UiPrefs.Parse(UiPrefs.Serialize(original));

        Assert.Equal(25, parsed.NotificationsMax);
        Assert.Equal("bottom", parsed.NotificationsPosition);
    }

    // — KANBAN_VISIBILITY (волны 1/5): ShowTaskChip / BoardStyle —

    [Theory]
    [InlineData(false, "aquarium")]
    [InlineData(true, "spores")]
    [InlineData(false, "abyss")]
    [InlineData(true, "classic")]
    public void RoundTrip_KanbanFields(bool showTaskChip, string boardStyle)
    {
        var original = new UiPrefs.Prefs
        {
            ShowTaskChip = showTaskChip,
            BoardStyle = boardStyle,
        };

        var parsed = UiPrefs.Parse(UiPrefs.Serialize(original));

        Assert.Equal(showTaskChip, parsed.ShowTaskChip);
        Assert.Equal(boardStyle, parsed.BoardStyle);
    }

    [Fact]
    public void Serialize_KanbanFieldNames()
    {
        // Имена полей PascalCase — Settings/Workspace читают их из того же
        // ключа (UiPrefs.StorageKey); camelCase-политика сломала бы молча.
        var json = UiPrefs.Serialize(new UiPrefs.Prefs
        {
            ShowTaskChip = false,
            BoardStyle = "abyss",
        });
        Assert.Contains("\"ShowTaskChip\":false", json);
        Assert.Contains("\"BoardStyle\":\"abyss\"", json);
    }

    [Fact]
    public void Serialize_NotificationFieldNames()
    {
        // NotificationPanel.razor читает эти поля из того же ключа (UiPrefs.StorageKey).
        var json = UiPrefs.Serialize(new UiPrefs.Prefs { NotificationsPosition = "bottom" });
        Assert.Contains("\"NotificationsMax\":10", json);
        Assert.Contains("\"NotificationsPosition\":\"bottom\"", json);
    }

    // — Адаптивный троттлинг стрима: NodeStreamThrottle* / ChatStreamThrottle* —

    [Theory]
    [InlineData(200, 600, 100, 400)]
    [InlineData(100, 1000, 150, 350)]
    [InlineData(300, 300, 250, 250)]
    public void RoundTrip_ThrottleFields(int nodeMin, int nodeMax, int chatMin, int chatMax)
    {
        var original = new UiPrefs.Prefs
        {
            NodeStreamThrottleMin = nodeMin,
            NodeStreamThrottleMax = nodeMax,
            ChatStreamThrottleMin = chatMin,
            ChatStreamThrottleMax = chatMax,
        };

        var parsed = UiPrefs.Parse(UiPrefs.Serialize(original));

        Assert.Equal(nodeMin, parsed.NodeStreamThrottleMin);
        Assert.Equal(nodeMax, parsed.NodeStreamThrottleMax);
        Assert.Equal(chatMin, parsed.ChatStreamThrottleMin);
        Assert.Equal(chatMax, parsed.ChatStreamThrottleMax);
    }

    [Fact]
    public void Parse_ThrottleDefaults()
    {
        // Дефолты должны совпадать с полями UiPrefs.Prefs и начальными значениями
        // в UiSettings (иначе при первом открытии настроек ползунры «прыгают»).
        var prefs = UiPrefs.Parse(null);
        Assert.Equal(200, prefs.NodeStreamThrottleMin);
        Assert.Equal(600, prefs.NodeStreamThrottleMax);
        Assert.Equal(100, prefs.ChatStreamThrottleMin);
        Assert.Equal(400, prefs.ChatStreamThrottleMax);
    }

    [Fact]
    public void Serialize_ThrottleFieldNames()
    {
        // Имена полей PascalCase — UiSettings/Workspace/AgentChat читают их из
        // того же ключа (UiPrefs.StorageKey); camelCase-политика сломала бы молча.
        var json = UiPrefs.Serialize(new UiPrefs.Prefs { NodeStreamThrottleMin = 250 });
        Assert.Contains("\"NodeStreamThrottleMin\":250", json);
        Assert.Contains("\"ChatStreamThrottleMax\":400", json);
    }
}
