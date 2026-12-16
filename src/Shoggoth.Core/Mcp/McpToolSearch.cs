using System.Text.Json;
using System.Text.Json.Nodes;
using Shoggoth.Core.Agents;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Tools;

namespace Shoggoth.Core.Mcp;

/// <summary>
/// Представление каталога на один ход. Посредники не попадают в общий реестр:
/// у параллельных агентов разные разрешения и разные закреплённые инструменты.
/// </summary>
internal sealed class McpToolSearch
{
    private const string Search = "mcp_tool_search";
    private const string Use = "mcp_tool_use";

    private readonly Dictionary<string, McpTool> _deferred;
    private readonly InMemoryToolRegistry _registry;
    private readonly AgentProfile _profile;

    public IReadOnlyList<ToolDefinition> Tools { get; }

    private McpToolSearch(IReadOnlyList<ToolDefinition> definitions, InMemoryToolRegistry registry, AgentProfile profile,
        Dictionary<string, McpTool> deferred)
    {
        _registry = registry;
        _profile = profile;
        _deferred = deferred;
        var tools = definitions.Where(d => !deferred.ContainsKey(d.Name)).ToList();
        var names = deferred.Keys.Order(StringComparer.Ordinal).ToList();
        tools.Add(new ToolDefinition
        {
            Name = Search,
            Description = "Find up to 5 MCP tool schemas by name or words from their descriptions. " +
                "After searching, call mcp_tool_use. Available: " + JsonSerializer.Serialize(names),
            ParametersJsonSchema = """{"type":"object","properties":{"query":{"type":"string"}},"required":["query"]}""",
        });
        tools.Add(new ToolDefinition
        {
            Name = Use,
            Description = "Call a found MCP tool by its exact name with an arguments object matching its schema.",
            ParametersJsonSchema = """{"type":"object","properties":{"name":{"type":"string"},"arguments":{"type":"object"}},"required":["name","arguments"]}""",
        });
        Tools = tools;
    }

    public static McpToolSearch? ForTurn(AgentLoopRequest request) =>
        ForTurn(request.Profile, request.ToolRegistry, request.Tools);

    public static McpToolSearch? ForTurn(AgentProfile? agent, IToolRegistry? source, IReadOnlyList<ToolDefinition> definitions)
    {
        if (agent is not { McpSearchThreshold: > 0 } profile ||
            source is not InMemoryToolRegistry registry ||
            registry.Find(Search) is not null || registry.Find(Use) is not null ||
            profile.DeniedTools.Contains(Search, StringComparer.OrdinalIgnoreCase) ||
            profile.DeniedTools.Contains(Use, StringComparer.OrdinalIgnoreCase))
        {
            return null;
        }

        var deferred = new Dictionary<string, McpTool>(StringComparer.OrdinalIgnoreCase);
        foreach (var definition in definitions)
        {
            var name = definition.Name;
            if (registry.Find(name) is McpTool tool && ReferenceEquals(tool.Definition, definition)
                && ToolPolicy.IsRegistryAllowed(profile, name)
                && !profile.DirectMcpTools.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                deferred.Add(name, tool);
            }
        }

        return deferred.Count >= Math.Max(2, profile.McpSearchThreshold)
            ? new McpToolSearch(definitions, registry, profile, deferred)
            : null;
    }

    public bool Handles(string name) => name is Search or Use || _deferred.ContainsKey(name);

    // Если сервер перерегистрирован, старая схема больше не гарантирует, что
    // те же аргументы уйдут той же операции. Новый каталог появится со следующего хода.
    private bool Available(McpTool tool) =>
        ReferenceEquals(_registry.Find(tool.Definition.Name), tool)
        && ToolPolicy.IsRegistryAllowed(_profile, tool.Definition.Name);

    public async Task<string> ExecuteAsync(string gateway, string json, ToolContext context, CancellationToken token)
    {
        // Модель может повторить прямой вызов из истории после смены каталога.
        if (gateway is not (Search or Use))
            return "Error: вызовите эту операцию через mcp_tool_use";

        var input = JsonNode.Parse(json) as JsonObject;
        if (gateway == Search)
        {
            var query = input?["query"]?.GetValue<string>().Trim();
            if (string.IsNullOrEmpty(query)) return "Error: укажите query";

            var words = query.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var results = _deferred.Values.Where(Available).Select(t => t.Definition)
                .Where(d => words.All(word => d.Name.Contains(word, StringComparison.OrdinalIgnoreCase) ||
                                              d.Description.Contains(word, StringComparison.OrdinalIgnoreCase)))
                .OrderByDescending(d => d.Name.Equals(query, StringComparison.OrdinalIgnoreCase))
                .ThenBy(d => d.Name, StringComparer.Ordinal)
                .Take(5)
                .Select(d => new { name = d.Name, description = d.Description, parameters = JsonNode.Parse(d.ParametersJsonSchema) });
            return JsonSerializer.Serialize(results);
        }

        var name = input?["name"]?.GetValue<string>();
        if (name is null || !_deferred.TryGetValue(name, out var target) || !Available(target))
        {
            return "Error: MCP-тулза недоступна на этом ходу. Проверьте имя и актуальность каталога.";
        }

        if (input?["arguments"] is not JsonObject arguments)
        {
            return "Error: arguments должен быть объектом JSON";
        }

        return await target.ExecuteAsync(arguments.ToJsonString(), context, token);
    }
}
