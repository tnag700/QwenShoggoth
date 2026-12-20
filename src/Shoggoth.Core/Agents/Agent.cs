namespace Shoggoth.Core.Agents;

/// <summary>Состояния агента (DESIGN.md §4.4): idle → running → waiting → idle / dead.</summary>
public enum AgentState
{
    Idle,
    Running,
    Waiting,
    Dead,
}

/// <summary>
/// Экземпляр агента: профиль + жизненный цикл. Persistent-агенты живут между
/// задачами и имеют историю; one-shot умирают после делегированного хода
/// (убиваются вместе с сессией; DESIGN.md §4.2).
/// </summary>
public sealed class Agent
{
    public required AgentId Id { get; init; }

    /// <summary>Отображаемое имя (из профиля; может быть переименовано человеком — TEAM_SETUP).</summary>
    public required string Name { get; set; }

    /// <summary>Id профиля (config/profiles/*.json).</summary>
    public required string ProfileId { get; init; }

    public AgentState State { get; set; } = AgentState.Idle;

    /// <summary>Persistent: живёт между задачами, получает push-сообщения.</summary>
    public bool Persistent { get; init; }

    /// <summary>Текущая задача (null — свободен).</summary>
    public string? CurrentTaskId { get; set; }

    /// <summary>
    /// Приоритеты серверов по порядку. Пустой список наследует список профиля.
    /// </summary>
    public List<string>? ServerPreference { get; set; }

    /// <summary>
    /// Разрешить выход за пределы непустого списка, если автовыбор разрешён глобально.
    /// </summary>
    public bool SoftServerPreference { get; set; }

    /// <summary>
    /// Кто заспавнил этого агента (иерархия директор→воркеры, UI_PLAN §B2).
    /// null — корень (директор или агент, спавненный человеком).
    /// </summary>
    public AgentId? SpawnedBy { get; set; }

    /// <summary>
    /// Приоритет внутри слота (DESIGN.md §5.2): когда слотов endpoint'а
    /// не хватает, агенты с большим приоритетом обслуживаются раньше —
    /// это порядок внутри очереди на слот, а не выбор сервера (выбор
    /// сервера — <see cref="ServerPreference"/>). Выставляется при спавне
    /// (директор); 0 — обычный приоритет.
    /// </summary>
    public int SlotPriority { get; set; }

    /// <summary>
    /// Оверрайд системного промпта ноды (TEAM_SETUP): если задан — именно он
    /// уходит system-сообщением при спавне/восстановлении вместо
    /// <see cref="AgentProfile.SystemPrompt"/>. Null — промпт из профиля.
    /// Позволяет «сетапить» уникального агента, не плодя профиль в
    /// config/profiles. Персистится в state.json.
    /// </summary>
    public string? SystemPromptOverride { get; set; }

    /// <summary>
    /// Защита от удаления (TEAM_SETUP): true — тулза <c>kill_agent</c> отклоняет
    /// убийство этого агента (директор случайно не снесёт «хорошего» агента с
    /// ценным промптом). Человек может убить залоченного через UI с подтверждением.
    /// Компакция («почистить контекст») локом НЕ блокируется. Персистится.
    /// </summary>
    public bool Locked { get; set; }
}