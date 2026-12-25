using System.Diagnostics;
using System.Text.Encodings.Web;
using System.Text.Json;
using Shoggoth.Core.Agents;
using Shoggoth.Core.Chat;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Mcp;
using Shoggoth.Core.Roslyn;
using Shoggoth.Core.Tools;
using Shoggoth.Core.Tools.Files;
using Shoggoth.Core.Tools.Roslyn;
using Shoggoth.Infrastructure.Llm;

var hintOnly = args.Length == 5 && args[4] == "--hint";
if (args.Length != 4 && !hintOnly)
    throw new ArgumentException("Expected paths to target checkout, MCP executable, cases.json and output directory.");

var root = Path.GetFullPath(args[0]);
var cases = JsonSerializer.Deserialize<Scenario[]>(File.ReadAllText(args[2]))!;
var output = Directory.CreateDirectory(args[3]).FullName;
var json = new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
const string endpoint = "http://127.0.0.1:8081/";
using var http = new HttpClient { BaseAddress = new Uri(endpoint) };
using var models = JsonDocument.Parse(await http.GetStringAsync("v1/models"));
var model = models.RootElement.GetProperty("data").EnumerateArray().Single().GetProperty("id").GetString();
using var llm = new OpenAiLlmClient(endpoint + "v1");
var home = new RoslynService(Path.Combine(root, "Shoggoth.slnx"), pinned: true);
var limits = new ToolLimitsOptions();
var registry = new InMemoryToolRegistry();
registry.Register(new GrepTool(limits));
registry.Register(new ReadFileTool(limits));
RoslynTools.RegisterAll(registry, new RoslynToolTarget(home), limits);

await using var manager = new McpServerManager(new McpOptions(), Console.WriteLine);
manager.ConfigProvider = () => [new McpServerConfig { Name = "cw", Command = Path.GetFullPath(args[1]) }];
await manager.ConnectAllAsync();
McpToolRegistrar.RegisterAll(registry, manager);
string[] extensions = ["cw_get_context", "cw_trace_flow", "cw_get_architecture", "cw_analyze_async", "cw_analyze_changes"];
if (extensions.Except(registry.Definitions.Select(t => t.Name)).Any())
    throw new InvalidOperationException("Missing MCP tools.");

var common = registry.Definitions.Where(t => t.Group == ToolGroup.Roslyn ||
    t.Name is "read_file" or "grep").Select(t => t.Name)
    .Except(["roslyn_rename", "roslyn_move_type", "roslyn_track", "roslyn_untrack"]).ToList();

// Warm both providers before starting the timer. The warm-up responses never enter a conversation.
var warm = new ToolContext { AgentId = AgentId.New(), WorkDir = root };
var symbol = await registry.ExecuteAsync("roslyn_references", """{"name":"AgentId"}""", warm);
var index = await registry.ExecuteAsync("cw_get_context",
    JsonSerializer.Serialize(new { project_path = root, symbol = "AgentId", wait_for_index = true }), warm);
Console.WriteLine($"Warm-up {model} | {symbol[..Math.Min(60,symbol.Length)]} | {index[..Math.Min(60,index.Length)]}");
if (!symbol.Contains("AgentId") || !index.Contains("AgentId"))
    throw new InvalidOperationException("Warm-up failed.");

for (int round = 0; round < (hintOnly ? 1 : 2); round++)
{
    for (int i = 0; i < cases.Length; i++)
    {
        var order = (i + round) % 2 == 0 ? new[] { "A", "B" } : new[] { "B", "A" };
        foreach (var arm in hintOnly ? new[] { "C" } : order)
        {
            var id = $"{round + 1}-{cases[i].Id}-{arm}";
            var path = Path.Combine(output, id + ".json");
            if (File.Exists(path)) continue;
            Console.WriteLine($"{DateTime.Now:T} {id}");
            await RunAsync(cases[i], arm, 731 + round, path);
        }
    }
}

async Task RunAsync(Scenario task, string arm, int seed, string path)
{
    var profile = new AgentProfile
    {
        Id = "reviewer", DefaultShelves = ["Roslyn"], McpSearchThreshold = 3,
        DirectMcpTools = ["cw_get_context", "cw_trace_flow"],
        AllowedTools = arm == "A" ? [.. common] : [.. common, .. extensions]
    };
    var context = new ToolContext
    {
        AgentId = AgentId.New(), WorkDir = root, Profile = profile,
        SaveAttachment = text =>
        {
            var file = Path.Combine(output, Guid.NewGuid() + ".txt");
            File.WriteAllText(file, text);
            return file;
        }
    };
    const string hint = """

        Для исследования кода доступен CodeWaymark. cw_get_context ищет контекст, cw_trace_flow прослеживает цепочку вызовов.
        Через mcp_tool_search и mcp_tool_use доступны cw_analyze_changes для локального diff, cw_analyze_async для ожиданий и cw_get_architecture для обзора.
        Используй их, если это поможет. Выбор за тобой.
        """;
    var request = new AgentLoopRequest
    {
        Llm = llm, Model = model, ToolRegistry = registry, Context = context, Profile = profile,
        Tools = registry.Definitions.Where(t => ToolPolicy.IsRegistryAllowed(profile, t.Name)).ToList(),
        ActiveShelves = profile.DefaultShelves, ToolOutputCaps = limits.AutoCap,
        Temperature = 0.25, Seed = seed, EnableThinking = true, ReasoningEffort = "low",
        MaxTokens = 4096, MaxIterations = 12, MaxToolCalls = 18, MaxEmptyRerolls = 0,
        SystemPrompt = $"""
            Ты исследуешь код QwenShoggoth. Корень проекта и решения: {root.Replace('\\','/')}.
            Работай только с исходниками src/ и tests/ этого проекта. Не читай готовые отчёты, документацию и служебные папки.
            Выбирай инструменты самостоятельно. Проверь утверждения по коду. У тебя до 11 обращений к модели с инструментами
            и до 18 вызовов инструментов суммарно. Затем дай короткий ответ по-русски с указанием файлов и строк.
            """ + (arm == "C" ? hint : ""),
        Conversation = [new ChatMessage { Id = 0, Role = ChatRole.User, Content = task.Question }]
    };

    using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(4));
    var timer = Stopwatch.StartNew();
    var usage = new List<LlmUsage>();
    var calls = new List<object>();
    var results = new List<object>();
    string? answer = null, failure = null;
    try
    {
        await foreach (var item in new AgentLoop().RunAsync(request, deadline.Token))
        {
            switch (item)
            {
                case TokenUsageEvent u:
                    usage.Add(u.Usage);
                    Console.Write($" {u.Usage.PromptTokens}+{u.Usage.CompletionTokens}");
                    break;
                case ToolCallStartedEvent start:
                    calls.Add(new { start.Name, start.ArgumentsJson });
                    Console.Write(" " + start.Name);
                    break;
                case ToolCallFinishedEvent end:
                    results.Add(new { end.Name, end.DurationMs, end.Result });
                    break;
                case AgentDoneEvent done: answer = done.FinalText; break;
                case AgentErrorEvent error: failure = error.Message; break;
            }
        }
    }
    catch (OperationCanceledException) when (deadline.IsCancellationRequested)
    {
        failure = "240s timeout";
    }
    catch (Exception ex)
    {
        failure = ex.GetType().Name + ": " + ex.Message;
    }
    timer.Stop();
    int responses = request.Conversation.Count(m => m.Role == ChatRole.Assistant);
    var result = new { task.Id, arm, seed, model, ms = timer.ElapsedMilliseconds, responses,
        usage, calls, results, answer, failure };
    await File.WriteAllTextAsync(path, JsonSerializer.Serialize(result, json));
    Console.WriteLine($" | {timer.Elapsed.TotalSeconds:F1}s | {answer?.Length} chars | {failure}");
    if (failure != null && usage.Count == 0) throw new InvalidOperationException(failure);
}

record Scenario(string Id, string Question, string[] Checks);
