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

if (args is ["--audit-snippets", var checkout, var trials])
{
    await SnippetAudit.RunAsync(checkout, trials);
    return;
}

var replay = args.Length == 4 && args[0] == "--review";
var hintOnly = args.Length == 5 && args[4] == "--hint";
var stable = args.Length == 5 && args[4] == "--stable";
var redirect = args.Length == 5 && args[4] == "--redirect";
var remember = args.Length == 5 && args[4] == "--seen";
var isolated = args.Length == 5 && args[4] == "--isolated";
var automatic = isolated || remember || redirect || stable || (args.Length == 5 && args[4] == "--auto");
if (args.Length != 4 && !hintOnly && !automatic)
    throw new ArgumentException("Expected paths to target checkout, MCP executable, cases.json and output directory. Or --review, trial directory, cases.json and output directory.");

var root = Path.GetFullPath(replay ? args[1] : args[0]);
var cases = JsonSerializer.Deserialize<Scenario[]>(File.ReadAllText(args[2]))!;
var output = Directory.CreateDirectory(args[3]).FullName;
var json = new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
const string endpoint = "http://127.0.0.1:8081/";
using var http = new HttpClient { BaseAddress = new Uri(endpoint) };
using var models = JsonDocument.Parse(await http.GetStringAsync("v1/models"));
var model = models.RootElement.GetProperty("data").EnumerateArray().Single().GetProperty("id").GetString();
using var llm = new OpenAiLlmClient(endpoint + "v1");
if (replay)
{
    await ReviewDraftsAsync(root, output, cases, llm, model, json);
    return;
}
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
        if (automatic)
        {
            string[] sequences = ["ADE", "DEA", "EAD"];
            var sequence = sequences[i % 3];
            if (isolated) sequence = sequence.Replace('E', 'I');
            if (redirect || remember) sequence = sequence.Replace('E', remember ? 'H' : 'G');
            order = (round == 0 ? sequence.AsEnumerable() : sequence.Reverse()).Select(c => c.ToString()).ToArray();
        }
        if (stable) order = ["F"];
        if (hintOnly) order = ["C"];
        foreach (var arm in order)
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
        AllowedTools = arm is "B" or "C" ? [.. common, .. extensions] : [.. common]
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
    using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(4));
    var timer = Stopwatch.StartNew();
    var evidence = arm is "D" or "E" or "F" or "G" or "H" or "I" ? new CodeEvidence(registry, context) : null;
    var router = arm is "G" or "H" ? new SearchRouter(evidence!, root) : null;
    var seen = arm == "H" ? new SeenSource(evidence!, router!, root, limits.AutoCap.ThresholdChars) : null;
    var brief = evidence == null ? null : await evidence.StartAsync(task.Question, deadline.Token, seen);
    var trialRegistry = registry;
    ILlmClient client = llm;
    const string policy = """

        До текстового поиска используй code_lookup для недостающих символов или связей. После этого доступны до двух grep.
        Можно сразу читать точные фрагменты (до пяти read_file суммарно). Не повторяй одинаковые запросы.
        """;
    if (automatic)
    {
        trialRegistry = new InMemoryToolRegistry();
        var guided = arm is "E" or "F" ? evidence : null;
        var grep = new SourceTool(new GrepTool(limits), guided, arm == "G" ? router : null, seen);
        var read = new SourceTool(new ReadFileTool(limits), guided, seen: seen);
        trialRegistry.Register(grep);
        trialRegistry.Register(read);
        RoslynTools.RegisterAll(trialRegistry, new RoslynToolTarget(home), limits);
        if (guided != null)
        {
            trialRegistry.Register(guided);
            profile.AllowedTools.Add(guided.Definition.Name);
        }
        var reserveReview = evidence != null && CodeEvidence.NeedsReview(task.Question);
        client = new TrialClient(llm, grep, read, reserveReview ? 11 : 12, stable);
    }
    var conversation = new List<ChatMessage> { new() { Id = 0, Role = ChatRole.User, Content = task.Question } };
    var ids = new MessageIdState();
    AgentLoopRequest Request(bool review) => new()
    {
        Llm = client, Model = model, ToolRegistry = trialRegistry, Context = context, Profile = profile,
        Tools = review ? [] : trialRegistry.Definitions.Where(t => ToolPolicy.IsRegistryAllowed(profile, t.Name)).ToList(),
        ActiveShelves = profile.DefaultShelves, ToolOutputCaps = limits.AutoCap,
        Temperature = 0.25, Seed = seed, EnableThinking = true, ReasoningEffort = "low",
        MaxTokens = 4096, MaxIterations = review ? 1 : 12, MaxToolCalls = 18, MaxEmptyRerolls = 0,
        SystemPrompt = $"""
            Ты исследуешь код QwenShoggoth. Корень проекта и решения: {root.Replace('\\','/')}.
            Работай только с исходниками src/ и tests/ этого проекта. Не читай готовые отчёты, документацию и служебные папки.
            Выбирай инструменты самостоятельно. Проверь утверждения по коду. У тебя до 11 обращений к модели с инструментами
            и до 18 вызовов инструментов суммарно. Затем дай короткий ответ по-русски с указанием файлов и строк.
            """ + (arm == "C" ? hint : arm is "E" or "F" ? policy : ""),
        Conversation = conversation, MessageIds = ids, TurnContext = brief
    };

    var usage = new List<LlmUsage>();
    var calls = new List<object>();
    var results = new List<object>();
    string? answer = null, failure = null;
    int responses = 0;
    async Task CollectAsync(AgentLoopRequest request)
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
    long reviewMs = 0;
    string? draft = null, reviewNote = null;
    try
    {
        await CollectAsync(Request(false));
        responses = conversation.Count(m => m.Role == ChatRole.Assistant);
        if (evidence != null)
        {
            reviewNote = await evidence.ReviewAsync(task.Question, deadline.Token);
            if (reviewNote != null && answer != null && failure == null && usage.Count < 12)
            {
                var reviewClock = Stopwatch.StartNew();
                draft = answer;
                answer = null;
                if (router != null) reviewNote = await router.WithSourceAsync(reviewNote, deadline.Token);
                if (stable || router != null || arm == "I")
                {
                    var material = seen != null && draft.Contains("<tool_call>")
                        ? "Черновой ответ отсутствует. Запрос инструмента не доказывает его исполнение."
                        : draft;
                    var editor = FinalReview(llm, model, seed, task.Question, material, reviewNote);
                    await CollectAsync(editor);
                    responses += editor.Conversation.Count(m => m.Role == ChatRole.Assistant);
                }
                else
                {
                    conversation.Add(new ChatMessage { Id = ids.Next++, Role = ChatRole.User, Content = reviewNote });
                    await CollectAsync(Request(true));
                    responses = conversation.Count(m => m.Role == ChatRole.Assistant);
                }
                reviewMs = reviewClock.ElapsedMilliseconds;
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
    var result = new { task.Id, arm, seed, model, ms = timer.ElapsedMilliseconds, responses,
        usage, calls, results, answer, failure, brief, draft, reviewNote, reviewMs, seen = seen?.Events, routes = router?.Decisions, evidence = evidence?.Events };
    await File.WriteAllTextAsync(path, JsonSerializer.Serialize(result, json));
    Console.WriteLine($" | {timer.Elapsed.TotalSeconds:F1}s | {answer?.Length} chars | {failure}");
    if (failure != null && usage.Count == 0) throw new InvalidOperationException(failure);
}

static AgentLoopRequest FinalReview(ILlmClient llm, string? model, int seed, string question, string draft, string? review) => new()
{
    Llm = llm, Model = model, Context = new ToolContext { AgentId = AgentId.New() },
    Temperature = 0.25, Seed = seed, EnableThinking = true,
    ReasoningEffort = "low", MaxTokens = 4096, MaxIterations = 1, MaxEmptyRerolls = 0,
    SystemPrompt = "Ты редактор ответа по коду. У тебя только приведённые материалы. " +
        "Верни итоговый ответ по-русски с указанием файлов и строк. Не вызывай инструменты.",
    Conversation = [new ChatMessage
    {
        Id = 0, Role = ChatRole.User,
        Content = $"Вопрос\n{question}\n\nЧерновик\n{draft}\n\n{review}"
    }]
};

// Replay only the final step. Reuse the exact draft and diff from each completed trial.
static async Task ReviewDraftsAsync(string source, string destination, Scenario[] cases, ILlmClient llm,
    string? model, JsonSerializerOptions json)
{
    Directory.CreateDirectory(destination);
    foreach (var path in Directory.GetFiles(source, "*.json").Order())
    {
        using var trial = JsonDocument.Parse(await File.ReadAllTextAsync(path));
        var row = trial.RootElement;
        if (row.GetProperty("draft").GetString() is not { } draft) continue;
        var output = Path.Combine(destination, Path.GetFileName(path));
        if (File.Exists(output)) continue;
        if (model != row.GetProperty("model").GetString()) throw new InvalidOperationException("Model changed.");
        var question = cases.Single(c => c.Id == row.GetProperty("Id").GetString()).Question;
        var review = row.GetProperty("reviewNote").GetString();
        var request = FinalReview(llm, model, row.GetProperty("seed").GetInt32(), question, draft, review);
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        var timer = Stopwatch.StartNew();
        var usage = new List<LlmUsage>();
        string? answer = null, failure = null;
        await foreach (var item in new AgentLoop().RunAsync(request, deadline.Token))
        {
            if (item is TokenUsageEvent u) usage.Add(u.Usage);
            if (item is AgentDoneEvent done) answer = done.FinalText;
            if (item is AgentErrorEvent error) failure = error.Message;
        }
        var result = new { ms = timer.ElapsedMilliseconds, usage, answer, failure };
        await File.WriteAllTextAsync(output, JsonSerializer.Serialize(result, json));
        Console.WriteLine($"{Path.GetFileName(path)} | {result.ms}ms | {answer?.Length} chars | {failure}");
    }
}

record Scenario(string Id, string Question, string[] Checks);
