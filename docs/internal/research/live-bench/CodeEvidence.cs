using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Tools;

// Each trial owns its evidence, including service calls the model never sees as tools.
sealed class CodeEvidence(IToolRegistry backend, ToolContext context) : ITool
{
    readonly string root = context.CaptureRoot() ?? throw new InvalidOperationException("No checkout.");
    public List<object> Events { get; } = [];
    public bool Fallback { get; private set; }
    public bool LookedUp { get; private set; }
    public ToolDefinition Definition { get; } = new()
    {
        Name = "code_lookup",
        Description = "Find source locations and short evidence via CodeWaymark. Use one identifier or task per request. Pass file and method name together for outgoing calls.",
        ParametersJsonSchema = """{"type":"object","properties":{"query":{"type":"string"},"file":{"type":"string"}},"required":["query"]}"""
    };

    internal async Task<string> CallAsync(string phase, string name, object args, CancellationToken token)
    {
        var clock = Stopwatch.StartNew();
        var input = JsonSerializer.Serialize(args);
        var text = await backend.ExecuteAsync(name, input, context, token);
        if (context.RootMismatch(root) is { } mismatch) throw new InvalidOperationException(mismatch);
        Events.Add(new { phase, name, input, ms = clock.ElapsedMilliseconds, text });
        if (text.StartsWith("Error:") || text.StartsWith("MCP error") || string.IsNullOrWhiteSpace(text))
        {
            Fallback = true;
            return "";
        }
        return text;
    }

    static string Hits(string raw) => string.Join('\n', raw.Split('\n')
        .Where(line => Regex.IsMatch(line, @"^(src|tests)[/\\]"))
        .Select(line => line.Trim()).Distinct().Take(8));

    async Task<string> SearchAsync(string query, string phase, CancellationToken token)
    {
        string raw = await CallAsync(phase, "cw_get_context",
            new { project_path = root, task = query, wait_for_index = true, budget_tokens = 1250 }, token);
        return Hits(raw);
    }

    // Only the question is available to retrieval. Never use the rubric or scenario ID.
    public async Task<string> StartAsync(string question, CancellationToken token, SeenSource? seen = null)
    {
        var evidence = new List<string> { await SearchAsync(question, "before", token) };
        var snippets = "";
        var identifiers = Regex.Matches(question, @"[A-Za-z][A-Za-z0-9]+(?:[._][A-Za-z][A-Za-z0-9]+)*")
            .Select(m => m.Value).Where(n => n.Contains('_') || n.Any(char.IsUpper)).Distinct().Take(4);
        foreach (var id in identifiers)
        {
            // Harness tool identifiers conventionally map to a PascalCase class ending in Tool.
            var name = id.Contains('_')
                ? string.Concat(id.Split('_').Select(p => char.ToUpperInvariant(p[0]) + p[1..])) + "Tool"
                : Path.GetFileNameWithoutExtension(id.EndsWith(".razor") ? id : id.Split('.').Last());
            var raw = await CallAsync("before", "cw_get_context",
                new { project_path = root, symbol = name, wait_for_index = true, budget_tokens = 650 }, token);
            if (seen != null) snippets += await seen.DeclarationAsync(name, raw, 1400 - snippets.Length, token);
            var locations = Hits(raw);
            evidence.Add(locations);
            var match = Regex.Match(locations, @"^(src/[^:\n]+):(\d+) ");
            if (!match.Success) continue;
            var file = match.Groups[1].Value;
            if (id.Contains('.') && file.EndsWith(".cs"))
            {
                var references = await CallAsync("before", "cw_navigate",
                    new { project_path = root, file, symbol = name, line = int.Parse(match.Groups[2].Value),
                        operation = "references", budget_tokens = 4500 }, token);
                evidence.Add(Compact(references, 10));
            }
            if (Regex.IsMatch(question, @"тайм-аут|конкурен|одновременно|await", RegexOptions.IgnoreCase))
            {
                var edges = await CallAsync("before", "cw_analyze_async",
                    new { project_path = root, path = file, budget_tokens = 3500 }, token);
                evidence.Add(Compact(edges, 12));
            }
        }
        var body = string.Join('\n', evidence.SelectMany(e => e.Split('\n')).Where(l => l.Length > 0).Distinct());
        if (body.Length == 0) Fallback = true;
        if (body.Length > 3400) body = body[..3400] + "\n[truncated]";
        return "CodeWaymark. Статические ориентиры, возможны пропуски. Используй номера строк для проверки.\n" + body + snippets;
    }

    public async Task<string> ExecuteAsync(string argumentsJson, ToolContext _, CancellationToken token = default)
    {
        var input = JsonNode.Parse(argumentsJson)!;
        var query = input["query"]?.GetValue<string>()?.Trim();
        if (string.IsNullOrEmpty(query)) return "Error: query required";
        LookedUp = true;
        string result;
        if (input["file"]?.GetValue<string>() is { Length: > 0 } file)
        {
            var graph = await CallAsync("lookup", "cw_trace_flow",
                new { project_path = root, file, symbol = query, max_hops = 2, budget_tokens = 3000 }, token);
            result = Compact(graph, 10);
        }
        else result = await SearchAsync(query, "lookup", token);
        return result.Length > 0 ? result : "No usable matches. Try Roslyn or grep.";
    }

    // The scenario fixture already contains an unrelated edit on most tasks.
    public static bool NeedsReview(string question) =>
        Regex.IsMatch(question, @"\bdiff\b|локальн\w* правк|изменени\w* на диске", RegexOptions.IgnoreCase);

    public async Task<string?> ReviewAsync(string question, CancellationToken token)
    {
        var diff = await CallAsync("after", "cw_analyze_changes",
            new { project_path = root, depth = 2, budget_tokens = 10000, page_size = 45 }, token);
        if (!NeedsReview(question))
            return null;
        return "Сверь черновик с анализом текущего diff. Это кандидаты, факт запуска тестов неизвестен. " +
            "Дай окончательный ответ на исходный вопрос.\n" + Compact(diff, 24);
    }

    string Compact(string raw, int limit)
    {
        if (raw.Length == 0) return "";
        try
        {
            var doc = JsonNode.Parse(raw);
            if (doc?["rows"] is not JsonArray rows)
            {
                Fallback = true;
                return "";
            }
            var lines = rows.Where(r => r?["file"] is not null).Take(limit)
                .Select(r => $"{r!["kind"]} {r["file"]}:{r["line"]} {r["label"]}").ToList();
            if (doc["incomplete"]?.GetValue<bool>() == true || rows.Count > limit || doc["next_cursor"] != null)
                lines.Add("[partial graph]");
            return string.Join('\n', lines);
        }
        catch (JsonException)
        {
            Fallback = true;
            return "";
        }
    }
}
