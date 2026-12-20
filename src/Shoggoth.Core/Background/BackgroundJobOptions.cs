namespace Shoggoth.Core.Background;

/// <summary>
/// Настройки фоновых джоб (config/background.json, BACKGROUND_JOBS.md волна 1).
/// Битый/отсутствующий файл → дефолты (политика servers/repos/tools/settings).
/// </summary>
public sealed class BackgroundJobOptions
{
    /// <summary>
    /// Сколько джоб исполняется одновременно. Низкий кап — фоновые задачи не должны
    /// вытеснять агентов (приоритет слотов и так ниже, но ёмкость делят).
    /// </summary>
    public int Concurrency { get; set; } = 2;

    /// <summary>Кап попыток: после стольких отказов джоба → Failed (не крутится вечно).</summary>
    public int MaxAttempts { get; set; } = 5;

    /// <summary>Кулдаун перед повторной постановкой в очередь после отказа (секунды).</summary>
    public int RetryCooldownSeconds { get; set; } = 5;

    /// <summary>
    /// Сколько сообщений в чате с директором запускают авто-именование проекта
    /// (PROJECTS.md «Именование», джоба project-name). Дефолт 4 ≈ две реплики
    /// «человек — директор».
    /// </summary>
    public int AutoNameThreshold { get; set; } = 4;

    /// <summary>Пер-тип настройки по id типа джобы.</summary>
    public Dictionary<string, BackgroundJobTypeOptions> Types { get; set; } = new(StringComparer.Ordinal);

    /// <summary>Настройки типа (дефолт, если тип не описан в конфиге).</summary>
    public BackgroundJobTypeOptions GetOrAddType(string typeId)
    {
        if (!Types.TryGetValue(typeId, out var options))
        {
            options = new BackgroundJobTypeOptions();
            Types[typeId] = options;
        }

        return options;
    }
}

/// <summary>Настройки одного типа фоновых джоб (вкладка «какие слоты могут брать»).</summary>
public sealed class BackgroundJobTypeOptions
{
    /// <summary>Выключенный тип: джобы этого типа не берутся из очереди (копятся).</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Id endpoint'ов (config/servers.json), которым разрешено брать джобы этого типа.
    /// Пусто — глобальный список и разрешение на автовыбор. Пример: Gemma4 для русского текста.
    /// </summary>
    public List<string> AllowedEndpoints { get; set; } = [];

    /// <summary>
    /// Системная инструкция типа (что за операция). Подставляется в system-сообщение
    /// каждого шага. Пусто — без system-сообщения.
    /// </summary>
    public string SystemPrompt { get; set; } = "";
}