using Shoggoth.Core.Chat;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Roslyn;
using Shoggoth.Core.Tools;

namespace Shoggoth.Core.Agents;

/// <summary>
/// Запрос агентного цикла. Конфигурация снапшотится на старте хода
/// (DESIGN.md §16.1): смена настроек действует со следующего хода.
/// </summary>
public sealed class AgentLoopRequest
{
    public bool ManagedTeams { get; init; }
    internal ProgressRecovery Recovery { get; } = new();

    /// <summary>
    /// Итог пользователя перед публикацией. Если задан, текст накапливается до
    /// конца ответа, когда можно отличить отчёт от вызова инструмента.
    /// </summary>
    public Func<string, string>? PrepareFinalReport { get; init; }

    /// <summary>Разговор; цикл мутирует его (добавляет assistant- и tool-сообщения).</summary>
    public required List<ChatMessage> Conversation { get; init; }

    /// <summary>Справка рантайма на текущий ход. Не добавляется в историю или системную роль.</summary>
    public string? TurnContext { get; init; }

    /// <summary>
    /// Gate мутаций разговора (волна 2, P1-3): UI-читатели берут снимок под тем
    /// же локом. Null — мутации без лока (тесты/прямой запуск цикла).
    /// </summary>
    public object? ConversationGate { get; init; }

    /// <summary>Счётчик id сообщений (монотонный, id не переиспользуются — §16.16).</summary>
    public MessageIdState MessageIds { get; init; } = new();

    /// <summary>LLM-клиент (уже разрешён через SlotManager).</summary>
    public required ILlmClient Llm { get; init; }

    internal Action? OnEmptyRetry { get; set; }
    internal Action<long>? OnToolMeasured { get; set; }

    /// <summary>
    /// Имя модели с выбранного endpoint'а (D-10, волна 4). Null — серверная
    /// дефолтная модель. Set (не init): горячая смена сервера посредине хода
    /// (MigratingTurnClient) обновляет подпись на модель НОВОГО endpoint'а.
    /// </summary>
    public string? Model { get; set; }

    /// <summary>
    /// Endpoint (id из servers.json), разрешённый для хода (ResolveLlm).
    /// Цепляется к assistant-сообщениям (CHAT_STYLE_EDGES волна 2):
    /// пер-сообщенческая подпись «модель@слот» в UI. Null — прямой запуск
    /// цикла (тесты). Set (не init): горячая смена сервера посредине хода
    /// (MigratingTurnClient) обновляет подпись на новый endpoint.
    /// </summary>
    public string? ServerId { get; set; }

    /// <summary>
    /// Разрешены ли картинки этому ходу (MULTIMODAL волна 1): выставляется из
    /// ServerEndpoint.Vision при ResolveLlm. Прокидывается в LlmRequest.
    /// AllowImages; false — вложения деградируют в заглушку. Дефолт false
    /// (прямой запуск цикла в тестах картинок не шлёт). Set (не init):
    /// горячая смена сервера обновляет зрение нового endpoint'а.
    /// </summary>
    public bool AllowImages { get; set; }

    /// <summary>Тулзы, рекламируемые модели (реестр + терминальные).</summary>
    public IReadOnlyList<ToolDefinition> Tools { get; init; } = [];

    /// <summary>Исполнитель тулз для не-терминальных вызовов.</summary>
    public IToolRegistry? ToolRegistry { get; init; }

    /// <summary>
    /// Профиль агента — политика тулз применяется ПРИ ИСПОЛНЕНИИ (волна 2/v2 H-1):
    /// DeniedTools/AllowedTools проверяются до ExecuteAsync, а не только при
    /// рекламировании тулз в промпте. Иначе галлюцинация модели или prompt-инъекция
    /// исполняет запрещённый тул. Null — проверки нет (прямой запуск цикла в тестах).
    /// </summary>
    public AgentProfile? Profile { get; init; }

    /// <summary>
    /// Активные полки этого хода (TOOL_SHELVES): снапшот на старте хода — как
    /// Profile/Tools (конфигурация действует со следующего хода). Гейт сгруппированных
    /// тулз при исполнении: тулза, чья полка не в списке, не исполняется, даже если
    /// зарегистрирована (инвариант «рекламируется = разрешено», DESIGN.md §16.6).
    /// Пусто — все полки неактивны (сгруппированные тулзы закрыты; у существующих
    /// тулз групп нет — поведение не меняется).
    /// </summary>
    public IReadOnlyCollection<string> ActiveShelves { get; init; } = [];

    /// <summary>Контекст исполнения тулз (агент, рабочая директория, задача).</summary>
    public required ToolContext Context { get; init; }

    /// <summary>
    /// Автокаппинг вывода тулз (DESIGN.md §18): вывод крупнее порога сохраняется
    /// в attachment (Context.SaveAttachment), в разговор идёт превью + тег.
    /// Null — каппинг выключен (тесты/прямой запуск цикла).
    /// </summary>
    public AutoCapLimits? ToolOutputCaps { get; init; }

    /// <summary>
    /// Roslyn-диагностика (ROSLYN.md волна 1): снапшот на старте хода (как
    /// ToolOutputCaps — смена настроек действует со следующего хода). Null или
    /// Enabled=false — батчевая диагностика .cs-правок пропускается.
    /// </summary>
    public RoslynOptions? Roslyn { get; init; }

    /// <summary>
    /// Домашний RoslynService для диагностики (ROSLYN.md). Null — берётся
    /// <see cref="RoslynService.Shared"/> (пиндант из Program.cs). Задаётся в
    /// тестах, чтобы не зависеть от статического дома.
    /// </summary>
    public RoslynService? RoslynHome { get; init; }

    /// <summary>
    /// Лимит итераций цикла за ход. Единственный источник — глобальная настройка
    /// (HostRuntimeOptions.MaxTurns, config/settings.json). -1 — без лимита
    /// (глобальная настройка отвечает за то, чем зацикливание ловят вместо
    /// потолка).
    /// </summary>
    public int MaxIterations { get; init; } = 50;

    /// <summary>
    /// Лимит tool-вызовов за ход. -1 — без лимита (см. <see cref="MaxIterations"/>).
    /// </summary>
    public int MaxToolCalls { get; init; } = 50;

    /// <summary>
    /// Лимит рероллов пустого ответа модели (DIRECTOR_PROTOCOL, волна 4): модель
    /// не дала ни текста, ни тулзов — пустое assistant-сообщение в разговор НЕ
    /// добавляется (засорение контекста, поломка well-formedness), запрос
    /// рероллится. По исчерпании лимита — ошибка (иначе сломанная модель зациклит
    /// ход). -1 — рероллы без лимита.
    /// </summary>
    public int MaxEmptyRerolls { get; init; } = 2;

    public double Temperature { get; init; } = 0.2;

    public int MaxTokens { get; init; } = 4096;

    // ── Семплер и thinking (профиль → цикл → LlmRequest; null = дефолт сервера) ──

    public double? TopP { get; init; }

    public int? TopK { get; init; }

    public double? PresencePenalty { get; init; }

    public double? FrequencyPenalty { get; init; }

    public double? RepetitionPenalty { get; init; }

    public double? MinP { get; init; }

    public int? Seed { get; init; }

    public string? ReasoningEffort { get; init; }

    public bool? EnableThinking { get; init; }

    public bool? PreserveThinking { get; init; }

    // ── Волна 3: диагностика промпта и mid-turn очередь (паттерны QP) ──

    /// <summary>
    /// Сохранять снапшот промпта в assistant-сообщение (HostRuntimeOptions.SavePrompts;
    /// QP-паттерн SaveGenerationPrompts — дефолт ВЫКЛ: промпт жжёт память,
    /// копия растущего чата на каждую итерацию).
    /// </summary>
    public bool SavePrompts { get; init; }

    // ── TOOL_VISIBILITY волна 3: живая консоль тулз ──

    /// <summary>
    /// Живой вывод тулз (callId, chunk): супервайзер провязывает в поток
    /// событий (ToolOutputEvent). AgentLoop привязывает
    /// Context.ReportOutput на каждом вызове с callId этого вызова.
    /// Null — стрим не привязан (тесты/прямой запуск цикла).
    /// </summary>
    public Action<string, string>? ToolOutputSink { get; init; }
}

/// <summary>Мутабельный счётчик id сообщений (общий между сессией и циклом).</summary>
public sealed class MessageIdState
{
    public int Next { get; set; } = 1;
}
