using System.Text;
using Shoggoth.Core.Agents;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.Todo;
using Shoggoth.Core.Tools;

namespace Shoggoth.Core.Scripts;

/// <summary>
/// Тулза домейн-API «управление агентами» (SCRIPT_BUNDLES волна 1): директор
/// (и менеджер) композит менеджерские действия C#-скриптом вместо россыпи
/// одноразовых тулз — циклы, условия, локальные переменные. Поверхность —
/// <see cref="AgentsFacade"/> над теми же доменными сервисами, что V1-тулзы.
///
/// Роль-гейт исполнения: V2-поверхность для директор/менеджер; воркеры живут на
/// V1-тулзах (их DeniedTools дополняется agents_api в кодовых дефолтах профиля).
/// Гейт механический (роль из сессии), не в промпте.
/// </summary>
[Tool(
    ToolNames.AgentsApi,
    "Run a C# script against the agents domain API (spawn/send/todo/kill/list/history). " +
    "Composes management actions in code instead of many tool calls: loops, conditions, " +
    "local variables. Injected: agents (AgentsFacade), Out (ScriptOutput for images). " +
    "Return text directly, e.g. return agents.History(\"W1\").Messages.LastOrDefault(m => m.Tool == \"read_file\")?.Content; " +
    "For history queries and statistics see describe_api(domain='agents.history'). " +
    "Role hierarchy and tool policy are enforced by the runtime.")]
public sealed class AgentsApiTool : ITool
{
    private readonly AgentSupervisor _supervisor;
    private readonly TodoService _todos;

    public AgentsApiTool(AgentSupervisor supervisor, TodoService todos)
    {
        _supervisor = supervisor;
        _todos = todos;
    }

    public ToolDefinition Definition { get; } = ToolSchema.From<AgentsApiTool>();

    public sealed class Args
    {
        [ToolParameter(
            "C# script body. Injected fields: agents (AgentsFacade), Out (ScriptOutput). " +
            "The return value becomes the tool text; Out.Image(path) stages an image into your context.",
            Required = true)]
        public string Code { get; set; } = string.Empty;
    }

    public async Task<string> ExecuteAsync(
        string argumentsJson,
        ToolContext context,
        CancellationToken cancellationToken = default)
    {
        // Роль-гейт V2-поверхности: воркеры остаются на V1-тулзах.
        if (ScriptAccess.Denial(_supervisor, context.AgentId) is { } denial)
        {
            return denial;
        }

        using var document = ToolArguments.Parse(argumentsJson);
        var args = ToolBinding.Bind<Args>(document);

        var facade = new AgentsFacade(_supervisor, _todos, context.AgentId);
        var engine = new ScriptEngine();
        var result = await engine.RunAsync(
            args.Code,
            [new ScriptInject(typeof(AgentsFacade), "agents", facade)],
            context,
            cancellationToken);

        if (!result.Ok)
        {
            return result.Text;
        }

        // Картинки скрипта — стейджинг в мультимодальный контекст (AgentLoop
        // инжектит user-сообщение с вложениями после батча tool-ответов).
        var builder = new StringBuilder(result.Text);
        foreach (var path in result.ImagePaths)
        {
            if (context.StageImage is null)
            {
                builder.AppendLine($"<attachment path=\"{path}\" />");
            }
            else if (context.StageImage(path) is null)
            {
                builder.AppendLine($"Error: стейджинг картинки не удался: {path}");
            }
        }

        return builder.ToString();
    }
}

/// <summary>
/// Pull-контур discoverability (SCRIPT_BUNDLES): сгенерированные доки домейна —
/// сигнатуры фасада + однострочники из [ScriptApiDoc]. Источник истины — тип
/// фасада; рукописных схем нет.
/// </summary>
[Tool(
    ToolNames.DescribeApi,
    "Show the generated API surface of a domain bundle: signatures and one-line docs " +
    "of the facade types (source of truth is the facade type itself).")]
public sealed class DescribeApiTool : ITool
{
    public ToolDefinition Definition { get; } = ToolSchema.From<DescribeApiTool>();

    public sealed class Args
    {
        [ToolParameter("agents for methods, agents.history for message queries and examples.")]
        public string Domain { get; set; } = FacadeDocs.AgentsDomain;
    }

    public Task<string> ExecuteAsync(
        string argumentsJson,
        ToolContext context,
        CancellationToken cancellationToken = default)
    {
        using var document = ToolArguments.Parse(argumentsJson);
        var args = ToolBinding.Bind<Args>(document);
        return Task.FromResult(FacadeDocs.Render(args.Domain));
    }
}

/// <summary>Регистрация скриптовых тулз (Program.cs, композиционный корень).</summary>
public static class ScriptTools
{
    public static void RegisterAll(
        InMemoryToolRegistry registry, AgentSupervisor supervisor, TodoService todos,
        string? bundlesDir = null)
    {
        registry.Register(new AgentsApiTool(supervisor, todos));
        registry.Register(new DescribeApiTool());
        registry.Register(new CreateToolTool(supervisor, todos, registry, bundlesDir));
        registry.Register(new RemoveToolTool(supervisor, registry));
    }
}