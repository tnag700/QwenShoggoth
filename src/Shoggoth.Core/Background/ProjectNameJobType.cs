using System.Text;
using System.Text.Json;
using Shoggoth.Core.Chat;
using Shoggoth.Core.Projects;
using Shoggoth.Core.Serialization;
using Shoggoth.Core.Storage;

namespace Shoggoth.Core.Background;

/// <summary>
/// Авто-именование проекта (PROJECTS.md «Именование», волна 4): читает
/// последние сообщения чата с директором и просит модель дать короткое
/// осмысленное имя. Applier пишет имя, только если проект ещё ждёт
/// именования (nameSource: pending) — переименование пользователя
/// выигрывает. Джоба едет «хвостовой» очередью (наименьший приоритет
/// слотов): дождётся свободного слота, уступает ходу агента.
/// </summary>
public sealed class ProjectNameJobType : IBackgroundJobType
{
    public const string TypeId = "project-name";

    /// <summary>Сколько последних сообщений чата директора давать модели.</summary>
    public const int ContextMessages = 8;

    /// <summary>Кап длины имени (обрезка по словам).</summary>
    public const int MaxNameLength = 60;

    private readonly Func<ProjectRegistry?> _registry;
    private readonly IAgentStore _agents;

    /// <param name="registry">
    /// Реестр проектов — late-bound (фабрика контейнеров создаётся до
    /// построения реестра; резолв happens-before ApplyAsync).
    /// </param>
    /// <param name="agents">Стор агентов проекта (история директора).</param>
    public ProjectNameJobType(Func<ProjectRegistry?> registry, IAgentStore agents)
    {
        _registry = registry;
        _agents = agents;
    }

    public string Id => TypeId;
    public bool CanReplayApply => true; // ApplyAutoName меняет только проект, всё ещё ожидающий имени.

    public string DisplayName => "Имя проекта";

    public string BuildPrompt(
        BackgroundJob job,
        int stepIndex,
        BackgroundJobStep step,
        string previousOutput,
        BackgroundJobTypeOptions options)
    {
        var payload = Parse(job.PayloadJson);
        var history = _agents.LoadHistory(payload.DirectorId);

        var dialog = history
            .Where(m => m.Role is ChatRole.User or ChatRole.Assistant)
            .TakeLast(ContextMessages)
            .Select(m => $"{(m.Role == ChatRole.User ? "Человек" : "Директор")}: {Truncate(m.Content, 500)}");

        var sb = new StringBuilder();
        sb.AppendLine("Ниже — фрагмент переписки с директором проекта (агентом, который управляет проектом).");
        sb.AppendLine("Придумай короткое осмысленное название проекта (2–4 слова) по смыслу переписки.");
        sb.AppendLine("Название должно отражать суть работы. Выведи только название:");
        sb.AppendLine("без кавычек, без точек в конце, без пояснений.");
        sb.AppendLine();
        sb.AppendLine("Переписка:");
        foreach (var line in dialog)
        {
            sb.AppendLine(line);
        }

        return sb.ToString();
    }

    public Task ApplyAsync(
        BackgroundJob job,
        string output,
        string? endpointId = null,
        CancellationToken cancellationToken = default)
    {
        var payload = Parse(job.PayloadJson);
        var name = Sanitize(output);
        if (name.Length == 0)
        {
            throw new InvalidOperationException("Модель не вернула название.");
        }

        var registry = _registry();
        if (registry is null)
        {
            throw new InvalidOperationException("Реестр проектов недоступен");
        }

        // Пользовательское переименование выигрывает: ApplyAutoName вернёт
        // false, если проект уже не ждёт именования (джоба завершается тихо).
        registry.ApplyAutoName(payload.ProjectId, name);
        return Task.CompletedTask;
    }

    private static ProjectNamePayload Parse(string payloadJson)
    {
        var payload = JsonSerializer.Deserialize<ProjectNamePayload>(payloadJson, DomainJson.Options);
        if (payload is null || string.IsNullOrWhiteSpace(payload.ProjectId))
        {
            throw new InvalidOperationException("project_name: payload без projectId");
        }

        return payload;
    }

    /// <summary>
    /// Очистка вывода модели: кавычки/точки по краям, пробелы, кап длины
    /// (по границам слов). Пустой результат — отказ (ретрай джобы).
    /// </summary>
    internal static string Sanitize(string output)
    {
        var name = output.Trim();
        name = name.Trim('"', '«', '»', '\'', '`', '.', '!', '?', ':', ';');
        name = name.Trim();

        // Первая строка — если модель всё же добавила пояснение.
        var newline = name.IndexOf('\n');
        if (newline >= 0)
        {
            name = name[..newline].Trim();
        }

        if (name.Length > MaxNameLength)
        {
            var cut = name[..MaxNameLength];
            var lastSpace = cut.LastIndexOf(' ');
            name = (lastSpace > 20 ? cut[..lastSpace] : cut).Trim();
        }

        return name;
    }

    private static string Truncate(string text, int max) =>
        text.Length <= max ? text : text[..max] + "…";

    private sealed class ProjectNamePayload
    {
        public string ProjectId { get; set; } = "";
        public string DirectorId { get; set; } = "";
    }
}
