using System.Text.Json;

namespace Shoggoth.Host;

/// <summary>
/// Личные настройки интерфейса (CHAT_STYLE_EDGES волна 3): localStorage
/// ЭТОГО браузера. Пер-браузерные сознательно: у нас многопользовательский
/// доступ из нескольких браузеров (DESIGN §0), а то, что одному наблюдателю
/// шум, другому — рабочая видимость. Серверные настройки (SavePrompts) —
/// другая сущность:
/// config/settings.json, видны всем (HostRuntimeOptions).
///
/// Битый/пустой JSON → дефолты (та же политика, что у конфигов хоста).
/// </summary>
public static class UiPrefs
{
    public const string StorageKey = "shoggoth.ui-prefs-v1";

    public sealed class Prefs
    {
        /// <summary>
        /// Подписи сообщений в чатах («user» / «от {имя}» / «тип · модель@слот»).
        /// Выкл — компактный вид: шапка подписи скрыта, сообщения различаются
        /// цветами рамок. Дефолт — вкл.
        /// </summary>
        public bool ShowSignatures { get; set; } = true;

        /// <summary>
        /// Скрывать вызовы инструментов и их результаты в истории — действует и
        /// на чат агента (/agents/{id}/chat), и на ноды /workspace: ChatHistory
        /// применяет фильтр до выбора окна. Assistant-сообщение, состоящее
        /// только из tool-вызовов (без текста/мыслей), скрывается целиком.
        /// Живой статус исполняемого тулза скрыт только в отдельном чате (в ноде
        /// тулз — часть истории ноды, статус всегда виден).
        /// Выкл (дефолт) — виден весь ход агента. Настройка — Настройки →
        /// «Интерфейс» → Чат.
        /// </summary>
        public bool HideToolMessages { get; set; }

        /// <summary>
        /// CHAT_VISUALS волна 2: результат тулзы рендерится инлайн в строке
        /// вызова (чип статуса + разворачиваемое тело под строкой); отдельный
        /// пузырь role=tool не рендерится. Выкл — прежний вид: результат
        /// отдельным сообщением со ссылкой «↑ вызов». Настройка — Настройки →
        /// «Интерфейс» → «Чат». Действует на /workspace и /agents/{id}/chat.
        /// </summary>
        public bool InlineToolResults { get; set; } = true;

        /// <summary>
        /// Игнорировать системную настройку «уменьшение движения»
        /// (prefers-reduced-motion). Выкл (дефолт) — приложение уважает ОС:
        /// при выключенных в Windows анимациях щупальца /workspace статичны.
        /// Вкл — анимации работают независимо от ОС: юзер мог выключить их
        /// ради ресурсов (например, под LLM), но всё равно хочет видеть
        /// тентакли. Настройка — Настройки → «Анимации».
        /// </summary>
        public bool IgnoreReducedMotion { get; set; }

        /// <summary>
        /// Размер стикера внимания над нодой в /workspace, px (24–160,
        /// дефолт 48). Настройка — Настройки → «Внимание». Читает attention.js
        /// (кладёт в --ws-attn-size кнопки-маркера); C#-код размер не
        /// применяет, только хранит.
        /// </summary>
        public int AttentionStickerSize { get; set; } = 48;

        /// <summary>
        /// Максимум отображаемых уведомлений в панели (3–50, дефолт 10).
        /// Настройка — Настройки → «Интерфейс» → «Уведомления». Серверный
        /// буфер (NotificationService.Cap = 100) — отдельная величина: буфер
        /// может держать больше, чем панель показывает. Капится при чтении.
        /// </summary>
        public int NotificationsMax { get; set; } = 10;

        /// <summary>
        /// Положение кнопки уведомлений: «top» (под переключателем проектов,
        /// панель раскрывается вниз) или «bottom» (кнопка прижата к низу,
        /// панель раскрывается вверх). Дефолт «top». Настройка — Настройки →
        /// «Интерфейс» → «Уведомления».
        /// </summary>
        public string NotificationsPosition { get; set; } = "top";

        /// <summary>
        /// Канбан-чип над нодой агента в /workspace (KANBAN_VISIBILITY волна 1):
        /// id задачи + её статус, цвет по статусу, клик открывает /tasks/{id}.
        /// Вкл (дефолт) — над нодой виден чип, бейдж «задача T-XX» в meta-ряду
        /// скрыт (чип его заменяет). Выкл — чип не рисуется, в meta-ряде
        /// возвращается прежний бейдж «задача T-XX» (задача не теряется).
        /// Настройка — Настройки → «Интерфейс» → «Пространство».
        /// </summary>
        public bool ShowTaskChip { get; set; } = true;

        /// <summary>
        /// Эстетика ноды-доски «аквариум» в /workspace (KANBAN_VISIBILITY волна 5):
        /// «classic» — текущий вид (ёмкости-колонны + глянцевые горошины, дефолт);
        /// «aquarium» — глубоководный резервуар (вода, кастики, пузырек-свечение);
        /// «spores» — органические мембраны + дышащие блобы-споры;
        /// «abyss» — тёмные жёлоба бездны + сильное биолюминесцентное свечение.
        /// Настройка — Настройки → «Интерфейс» → «Пространство» → «Стиль ноды-доски».
        /// </summary>
        public string BoardStyle { get; set; } = "classic";

        /// <summary>
        /// Адаптивный троттлинг живого стрима (мс) — нода в /workspace. AgentStream
        /// меряет время реpaint'а (EMA) и плавает интервалом обновления внутри
        /// [Min, Max]: быстрый рендер → Min (чаще), тяжёлый → Max (реже). Жёсткий
        /// clamp [100, 1000] мс — safety-границы (применяются при чтении и в UI).
        /// Дефолт [200, 600] (прежние фиксированные 250 мс попадают внутрь).
        /// Настройка — Настройки → «Интерфейс» → «Производительность».
        /// </summary>
        public int NodeStreamThrottleMin { get; set; } = 200;
        public int NodeStreamThrottleMax { get; set; } = 600;

        /// <summary>
        /// Адаптивный троттлинг живого стрима (мс) — чат /agents/{id}/chat. Та же
        /// семантика, что у NodeStreamThrottle*, но для страницы чата. Дефолт
        /// [100, 400] (прежние 100 мс = пол LiveHub StreamThrottle — это Min).
        /// </summary>
        public int ChatStreamThrottleMin { get; set; } = 100;
        public int ChatStreamThrottleMax { get; set; } = 400;
    }

    /// <summary>Разобрать сохранённые настройки; null/битый JSON → дефолты.</summary>
    public static Prefs Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new Prefs();
        }

        try
        {
            return JsonSerializer.Deserialize<Prefs>(json) ?? new Prefs();
        }
        catch (JsonException)
        {
            return new Prefs();
        }
    }

    public static string Serialize(Prefs prefs) => JsonSerializer.Serialize(prefs);
}
