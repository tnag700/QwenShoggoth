using System.Text.Json.Nodes;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Tools;
using Shoggoth.Core.Tools.Files;

// The built-in grep also scans generated .codewaymark cards unless the glob is scoped.
// Use identical file boundaries for the control and both treatments.
sealed class SourceTool(ITool inner, CodeEvidence? guided, SearchRouter? router = null, SeenSource? seen = null) : ITool
{
    public ToolDefinition Definition => inner.Definition;
    int count;
    bool IsGrep => Definition.Name == "grep";
    public bool Available => guided == null || guided.Fallback ||
        (IsGrep ? guided.LookedUp && count < 2 : count < 5);

    public async Task<string> ExecuteAsync(string argumentsJson, ToolContext context, CancellationToken token = default)
    {
        if (!Available) return "Error: file budget or search gate. Use code_lookup or Roslyn.";
        count++;
        var args = JsonNode.Parse(argumentsJson)!.AsObject();
        if (!IsGrep)
        {
            var root = context.CaptureRoot()!;
            var path = args["path"]?.GetValue<string>() ?? "";
            var local = Path.GetRelativePath(root, Path.GetFullPath(path, root)).Replace('\\', '/');
            if (!InSources(local)) return "Error: read only src/ and tests/.";
            var result = await inner.ExecuteAsync(argumentsJson, context, token);
            return seen?.CompactRead(local, result) ?? result;
        }
        var pattern = args["include"]?.GetValue<string>()?.Replace('\\', '/').Trim() ?? "";
        if (router != null && args["pattern"]?.GetValue<string>() is { Length: > 0 } query)
        {
            var snippets = await router.SearchAsync(query, pattern, token);
            if (snippets != null) return snippets;
        }
        var native = await NativeGrepAsync(argumentsJson, context, token, pattern, args);
        return seen == null ? native : await seen.SupplementAsync(args["pattern"]?.GetValue<string>() ?? "", native, token);
    }

    async Task<string> NativeGrepAsync(string argumentsJson, ToolContext context, CancellationToken token,
        string pattern, JsonObject args)
    {
        if (InSources(pattern)) return await inner.ExecuteAsync(argumentsJson, context, token);
        if (pattern.Length == 0) pattern = "*";
        if (!pattern.Contains('/')) pattern = "**/" + pattern;
        var matches = new List<string>();
        foreach (var dir in new[] { "src", "tests" })
        {
            args["include"] = dir + "/" + pattern;
            var text = await inner.ExecuteAsync(args.ToJsonString(), context, token);
            if (text != "no matches") matches.Add(text);
        }
        return matches.Count == 0 ? "no matches" : string.Join('\n', matches);
    }

    static bool InSources(string path) => path.StartsWith("src/", StringComparison.OrdinalIgnoreCase)
        || path.StartsWith("tests/", StringComparison.OrdinalIgnoreCase);
}

// Remove exhausted schemas on each request. SourceTool enforces the same gate within a batch.
sealed class TrialClient(ILlmClient client, SourceTool grep, SourceTool read, int lastRequest, bool stable) : ILlmClient
{
    int iteration;
    public IAsyncEnumerable<LlmChunk> StreamAsync(LlmRequest request, CancellationToken cancellationToken = default)
    {
        var tools = stable ? request.Tools : request.Tools.Where(t => t.Name switch
        {
            "grep" => grep.Available,
            "read_file" => read.Available,
            _ => true
        }).ToArray();
        return client.StreamAsync(request with { Tools = ++iteration >= lastRequest ? [] : tools }, cancellationToken);
    }
}
