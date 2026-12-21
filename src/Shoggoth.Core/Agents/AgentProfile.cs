using System.Text.Json.Serialization;

namespace Shoggoth.Core.Agents;

/// <summary>
/// Профиль агента — данные, а не класс (DESIGN.md §16.15): системный промпт,
/// тулзы, лимиты, пиннинг сервера. Хранится в config/profiles/*.json, версионируется.
/// </summary>
public sealed class AgentProfile
{
    public required string Id { get; init; }

    public string Name { get; set; } = "";

    public string SystemPrompt { get; set; } = "";

    /// <summary>
    /// Формат отчёта — забота профиля, харнесс маршрутизирует текст как есть
    /// (DESIGN.md §4.3, решение владельца 2026-12-10).
    /// </summary>
    public string ResultContract { get; set; } = "";

    /// <summary>Разрешённые имена тулз; пусто = все доступные (минус DeniedTools).</summary>
    public List<string> AllowedTools { get; set; } = [];

    /// <summary>
    /// Чёрный список, применяется ПЕРЕД AllowedTools (паттерн субагента QP:
    /// без spawn/rebuild — DESIGN.md §16.4).
    /// </summary>
    public List<string> DeniedTools { get; set; } = [];

    /// <summary>Минимум незакреплённых разрешённых MCP-тулз для поиска. 0 — все напрямую.</summary>
    public int McpSearchThreshold { get; set; }

    /// <summary>Имена server_tool, для которых схема всегда передаётся напрямую, если доступ разрешён.</summary>
    public List<string> DirectMcpTools { get; set; } = [];

    /// <summary>
    /// Полки, активные с спавна (TOOL_SHELVES §1.8): «у тебя он активен всегда» —
    /// профиль не платит ритуал активации. Spawn инициализирует
    /// AgentSession.ActiveShelves из этого списка (неизвестные имена игнорируются).
    /// Директор может спавнить агентов с заранее включёнными полками, но в
    /// процессе чужими полками не управляет — агент сам по себе.
    /// </summary>
    public List<string> DefaultShelves { get; set; } = [];

    /// <summary>
    /// Stance — дефолт для тулз без явного override (ROLE_TOOL_ACCESS §3):
    /// <see cref="ToolStance.Allow"/> — «чёрный список» (тулзы вне списков доступны),
    /// <see cref="ToolStance.Deny"/> — «белый список» (доступны только явно разрешённые).
    /// null — не задан (legacy-профиль): выводится из <see cref="AllowedTools"/>
    /// (пусто → Allow, непусто → Deny), поведение идентично старой модели — миграция
    /// не требуется.
    /// </summary>
    public ToolStance? Stance { get; set; }

    /// <summary>
    /// Эффективный stance: явное значение либо вывод из <see cref="AllowedTools"/>
    /// (legacy-профили без поля Stance). Производное — на диск не пишется.
    /// </summary>
    [JsonIgnore]
    public ToolStance EffectiveStance =>
        Stance ?? (AllowedTools.Count == 0 ? ToolStance.Allow : ToolStance.Deny);

    /// <summary>
    /// Baseline — снапшот tool-доступа (stance + AllowedTools/DeniedTools) для
    /// «сброса к дефолтам» (ROLE_TOOL_ACCESS). Задаётся при создании роли (копия
    /// шаблона), обновляется «сохранить как новые дефолты». null → сброс откатывается
    /// к текущему доступу директора (легаси-профили, решение владельца 2026-12-12).
    /// </summary>
    public ToolAccessBaseline? ToolBaseline { get; set; }

    /// <summary>
    /// Снапшот имён тулз на момент последнего сохранения роли (ROLE_TOOL_ACCESS):
    /// для подсказки «N новых тулз» — тулзы текущей модели, отсутствующие в снапшоте.
    /// Обновляется при сохранении роли; null — снапшот не снимался (легаси-профиль,
    /// подсказка не показывается).
    /// </summary>
    public List<string>? ToolSnapshot { get; set; }

    /// <summary>
    /// Приоритеты серверов по порядку. Пустой список наследует общие настройки.
    /// </summary>
    public List<string> ServerPreference { get; set; } = [];

    /// <summary>
    /// Разрешить выход за пределы непустого списка, если автовыбор разрешён глобально.
    /// </summary>
    public bool SoftServerPreference { get; set; }

    /// <summary>
    /// Легаси-пин (старые профили): одиночный Id сервера. Мигрирует в
    /// <see cref="ServerPreference"/> при загрузке; новые профили не пишут.
    /// </summary>
    public string? ServerId { get; set; }

    /// <summary>
    /// Цвет отображения профиля (CHAT_STYLE_EDGES волна 3): «#rrggbb» или null.
    /// UI: рамка assistant-сообщений, шапка ноды в /workspace, карточка в
    /// /agents — «директор одним цветом, воркеры другим». Перед попаданием в
    /// style-атрибут валидируется ChatStyle.SanitizeColor (профиль —
    /// пользовательский JSON: CSS-инъекция через конфиг недопустима).
    /// </summary>
    public string? Color { get; set; }

    /// <summary>
    /// Роль в иерархии спавна (DESIGN.md §4.6, §16.4). null — выводится из id
    /// профиля: «director» → <see cref="AgentRole.Director"/>, остальные →
    /// <see cref="AgentRole.Worker"/> (наименьшие привилегии). Иерархия заложена
    /// в роль, а не в глубину рекурсии: кто кого может спавнить — см.
    /// <see cref="AgentRole"/> и <c>AgentSupervisor.CanSpawn</c>.
    /// </summary>
    public AgentRole? Role { get; set; }

    /// <summary>
    /// Эффективная роль: явное значение из JSON либо вывод из id (legacy-профили
    /// без поля role: «director» → Director, остальные → Worker). Производная —
    /// на диск не пишется.
    /// </summary>
    [JsonIgnore]
    public AgentRole EffectiveRole =>
        Role ?? (Id == DefaultProfiles.Director ? AgentRole.Director : AgentRole.Worker);

    public AgentLimits Limits { get; set; } = new();
}

/// <summary>
/// Снапшот tool-доступа роли для «сброса к дефолтам» (ROLE_TOOL_ACCESS): stance +
/// AllowedTools/DeniedTools. Создаётся при создании роли (копия шаблона), обновляется
/// «сохранить как новые дефолты». Хранится внутри <see cref="AgentProfile.ToolBaseline"/>.
/// </summary>
public sealed class ToolAccessBaseline
{
    public ToolStance? Stance { get; set; }

    public List<string> AllowedTools { get; set; } = [];

    public List<string> DeniedTools { get; set; } = [];
}

/// <summary>
/// Дефолтная политика доступа к тулзам без явного override (ROLE_TOOL_ACCESS §3).
/// Один флаг закрывает два вопроса: «белый/чёрный список» (режим) и «куда автоматически
/// попадают новые тулзы» (напр. подключённый MCP) — тулза без override получает stance.
/// </summary>
public enum ToolStance
{
    /// <summary>Тулзы вне списков доступны («чёрный список»: запрещены только DeniedTools).</summary>
    Allow,

    /// <summary>Доступны только явно разрешённые тулзы («белый список»: вне AllowedTools — запрещены).</summary>
    Deny,
}

/// <summary>
/// Роль агента в иерархии спавна (DESIGN.md §4.6, §16.4). Иерархия заложена в
/// роль, а не в глубину рекурсии: директор спавнит кого угодно, менеджер — только
/// воркеров, воркер — никого. Проверка — в <c>AgentSupervisor.Spawn</c>
/// (единая точка для тулз, API и бутстрапа).
/// </summary>
public enum AgentRole
{
    /// <summary>Исполнитель: никого не спавнит (лист иерархии).</summary>
    Worker,

    /// <summary>Менеджер: спавнит только воркеров.</summary>
    Manager,

    /// <summary>Директор: спавнит агента любой роли.</summary>
    Director,
}

/// <summary>Лимиты генерации и цикла (аналог SamplerProfile, DESIGN.md §16.15).</summary>
public sealed class AgentLimits
{
    /// <summary>Пропуск остатка одного ответа модели после ошибки записи, правки или shell.</summary>
    public bool StopOnToolFailure { get; set; }

    // Потолка итераций цикла (MaxTurns) здесь больше нет: единственный источник
    // — глобальный HostRuntimeOptions.MaxTurns (config/settings.json). Решение
    // владельца 2026-12-14: пер-ролевые лимиты (тулзов и ходов) вредят
    // автономии. Легаси-файлы с "maxTurns" в limits — поле молча игнорируется.

    /// <summary>
    /// Потолок рероллов пустого ответа модели за ход (AgentLoop.MaxEmptyRerolls):
    /// модель не дала ни текста, ни тулзов — запрос рероллится (пустое
    /// assistant-сообщение в разговор не добавляется). -1 — рероллы без лимита
    /// (профиль отвечает за то, чем зацикливание ловят вместо потолка).
    /// </summary>
    public int MaxEmptyRerolls { get; set; } = 2;

    // Цепочка семплера: оверрайд агента → профиль → сервер → дефолт
    // (SamplingDefaults, карточка Qwen4). null здесь = «уровень не задаёт
    // значение» — значение берётся со следующего уровня цепочки.
    public double? Temperature { get; set; }

    public int MaxTokens { get; set; } = 4096;

    // ── Семплер (null = не задано на уровне профиля) ──────────────────────

    public double? TopP { get; set; }

    public int? TopK { get; set; }

    public double? PresencePenalty { get; set; }

    public double? FrequencyPenalty { get; set; }

    public double? RepetitionPenalty { get; set; }

    public double? MinP { get; set; }

    public int? Seed { get; set; }

    // ── Thinking (Qwen3-подобные модели; llama.cpp chat_template_kwargs) ──

    /// <summary>Включить/выключить размышления модели (enable_thinking).</summary>
    public bool? EnableThinking { get; set; }

    /// <summary>
    /// Сохранять блоки размышлений в истории разговора (preserve_thinking).
    /// Дефолт true — размышления копятся между ходами (карточка Qwen4); опция
    /// оставлена на случай, если какому-то профилю нужен выключенный preserve.
    /// </summary>
    public bool? PreserveThinking { get; set; } = true;

    /// <summary>Усилие размышления: low/medium/high (reasoning_effort).</summary>
    public string? ReasoningEffort { get; set; }
}

/// <summary>
/// Горячий оверрайд параметров семплера сессии (тулза set_agent_sampling):
/// Director/менеджер правит temperature/top_p/… «залупившегося» агента без
/// рестарта. Null-поле = «взять значение из профиля» (AgentLimits).
/// Персистится в state.json (паттерн ReasoningEffortOverride), действует
/// со следующего хода. Валидация диапазонов — <see cref="Slots.ModelProfile.Validate"/>.
/// </summary>
public sealed class AgentSamplingOverride
{
    public double? Temperature { get; set; }

    public double? TopP { get; set; }

    public int? TopK { get; set; }

    public double? PresencePenalty { get; set; }

    public double? FrequencyPenalty { get; set; }

    public double? RepetitionPenalty { get; set; }

    public int? Seed { get; set; }

    public int? MaxTokens { get; set; }

    /// <summary>Есть ли хоть один заданный параметр (иначе оверрайд пуст — сбрасываем).</summary>
    public bool HasAny =>
        Temperature is not null || TopP is not null || TopK is not null
        || PresencePenalty is not null || FrequencyPenalty is not null
        || RepetitionPenalty is not null || Seed is not null || MaxTokens is not null;
}
