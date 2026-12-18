#:project ../../src/Shoggoth.Infrastructure/Shoggoth.Infrastructure.csproj
#:property PublishAot=false
using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Shoggoth.Core.Agents;
using Shoggoth.Core.Background;
using Shoggoth.Core.Board;
using Shoggoth.Core.Chat;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Mcp;
using Shoggoth.Core.Projects;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.Slots;
using Shoggoth.Core.Storage;
using Shoggoth.Core.Tools;
using Shoggoth.Infrastructure.Git;
using Shoggoth.Infrastructure.Llm;
using Shoggoth.Infrastructure.Storage;
using static Admission;

if (args is ["--self-test-4-6"])
{
    await WindowChecks.Run();
    return;
}
var checks = await TestProtocol();
await TestStaging(cancel: false);
checks.Add("failed second StageImage preserves only earlier calls");
await TestStaging(cancel: true);
checks.Add("cancellation during second StageImage discards both images");
if (args is ["--self-test"])
{
    Console.WriteLine(JsonSerializer.Serialize(new { checks }));
    return;
}
ushort port = 0;
if (args is not ["--self-test-3"] &&
    (args is not ["--receiver-port", var value] || !ushort.TryParse(value, out port) || port == 0))
    throw new ArgumentException("Expected --self-test, --self-test-3, --self-test-4-6 or --receiver-port PORT");
var input = await JsonSerializer.DeserializeAsync<Inputs>(Console.OpenStandardInput());
var root = Directory.CreateTempSubdirectory("qs-vision-");
try
{
    if (input?.Geometries != null || input?.Scene != null)
    {
        bool matrix = input.Geometries != null;
        int first = input.Scene ?? 0;
        await TestAdmission(root.CreateSubdirectory("admission").FullName, input.Frames[first]!, input.Frames[1-first]!, checks, matrix);
        List<object> results = [], blocked = [];
        if (port != 0)
        {
            for (int scene = first; scene < (matrix ? input.Frames.Length : first + 1); scene++)
                foreach (string route in new[] { "direct", "qcp" })
                    await Run3(port, root.CreateSubdirectory($"{route}-{scene}").FullName, input, scene, route, results, blocked, checks);
            if (matrix) checks.Add($"{results.Count} fresh observations checked for single-use publication");
        }
        Console.WriteLine(JsonSerializer.Serialize(new { checks, results, blocked }));
        return;
    }
    if (port == 0) throw new ArgumentException("Expected Scene");
    if (input?.Followup != null)
    {
        var direct = await RunSeries(port, root.CreateSubdirectory("direct").FullName, input, withDemo: false);
        var qcp = await RunSeries(port, root.CreateSubdirectory("qcp").FullName, input, withDemo: true);
        await TestBoundaries(port, root.CreateSubdirectory("switch").FullName, input, checks);
        Console.WriteLine(JsonSerializer.Serialize(new { checks, direct, qcp }));
        return;
    }
    var demo = await RunSeries(port, root.CreateSubdirectory("demo").FullName, input!, withDemo: true);
    var guide = await RunSeries(port, root.CreateSubdirectory("guide").FullName, input!, withDemo: false);
    Console.WriteLine(JsonSerializer.Serialize(new { checks, demo, guide }));
}
finally { root.Delete(true); }

static byte[] Envelope(string id, params string[] refs) => Frame(1,
    JsonSerializer.SerializeToUtf8Bytes(new { type = "response", @ref = id, name = "test",
        payload = new { text = "ok" }, binary_refs = refs }));
static byte[] Bin(byte id, byte value) =>
    Frame(2, [1, 1, 0, id, 137, 80, 78, 71, 13, 10, 26, 10, value]);

static async Task<List<string>> TestProtocol()
{
    List<string> passed = [];
    var a = Bin(97, 1);
    var b = Bin(98, 2);
    var one = Envelope("r", "a");
    var two = Envelope("r", "a", "b");
    var result = await ReadReply(new MemoryStream([.. b, .. two, .. a]), "r", "test", default);
    if (result.Text != "ok" || !result.Images.Select(p => p[^1]).SequenceEqual(new byte[] { 1, 2 }))
        throw new Exception("binary_refs order");
    passed.Add("early + late BIN ordered by binary_refs");

    async Task Reject<T>(string label, MemoryStream stream, CancellationToken token = default, int limit = 1024)
        where T : Exception
    {
        try { await ReadReply(stream, "r", "test", token, limit); }
        catch (T)
        {
            if (stream.CanRead) throw new Exception("Failed exchange still open");
            passed.Add(label);
            return;
        }
        throw new Exception("Unexpected success: " + label);
    }

    await Reject<InvalidDataException>("oversized header", new([1, 4, 0, 0, 2]));
    await Reject<InvalidDataException>("total limit", new([.. two, .. a, .. b]), limit: two.Length + 1);
    await Reject<InvalidDataException>("foreign ref", new([.. a, .. Envelope("other", "a")]));
    await Reject<InvalidDataException>("foreign BIN", new([.. one, .. b]));
    await Reject<InvalidDataException>("duplicate BIN", new([.. two, .. a, .. a]));
    await Reject<EndOfStreamException>("partial payload", new([.. one, .. a[..^1]]));
    byte[] truncated = Frame(2, [1, 1, 0, 97, 137, 80, 78, 71, 13, 10, 26, 10]);
    var context = new ToolContext { AgentId = AgentId.New(),
        StageImage = _ => throw new Exception("Truncated PNG reached StageImage") };
    try
    {
        await ReadAndStage(new MemoryStream([.. one, .. truncated]), "r", "test", context, Path.GetTempPath(),
            ["57cda64cead0869cd5f90dfebb024f4bd9a922aaea91d513de6fa3e949d88921"], default);
        throw new Exception("Truncated PNG accepted");
    }
    catch (InvalidDataException) { passed.Add("truncated PNG in a complete BIN"); }
    await Reject<EndOfStreamException>("missing BIN", new([.. two, .. a]));
    using var cts = new CancellationTokenSource();
    await Reject<OperationCanceledException>("cancel after early BIN",
        new CancelAfterBin([.. a, .. one], a.Length, cts), cts.Token);
    await Reject<EndOfStreamException>("no BIN inherited after reconnect", new(one));
    var clean = await ReadReply(new MemoryStream(Envelope("r")), "r", "test", default);
    var fresh = await ReadReply(new MemoryStream([.. one, .. Bin(97, 3)]), "r", "test", default);
    if (clean.Images.Length != 0 || fresh.Images.Single()[^1] != 3) throw new Exception("BIN leak");
    passed.Add("fresh text and reused BIN id");
    return passed;
}

static byte[] Frame(byte kind, byte[] payload) => [.. BitConverter.GetBytes(payload.Length), kind, .. payload];

static async Task<(byte Kind, byte[] Body)> ReadFrame(Stream stream, int remaining, CancellationToken token)
{
    var header = new byte[5];
    await stream.ReadExactlyAsync(header, token);
    int size = BinaryPrimitives.ReadInt32LittleEndian(header);
    if (size <= 0 || size > remaining) throw new InvalidDataException("QCP frame size");
    var body = new byte[size];
    await stream.ReadExactlyAsync(body, token);
    return (header[4], body);
}

// One request per connection. Only this call owns early BINs. Do not stage a partial response.
static async Task<(string Text, byte[][] Images)> ReadReply(Stream stream, string id, string name,
    CancellationToken token, int limit = 1024 * 1024)
{
    using (stream)
    {
        Dictionary<string, byte[]> bins = [];
        string[]? refs = null;
        string? text = null;
        while (true)
        {
            var (kind, body) = await ReadFrame(stream, limit, token);
            limit -= body.Length;
            if (kind == 1 && refs == null)
            {
                var json = JsonSerializer.Deserialize<JsonElement>(body);
                if (json.GetProperty("type").GetString() != "response" ||
                    json.GetProperty("ref").GetString() != id || json.GetProperty("name").GetString() != name)
                    throw new InvalidDataException("Wrong QCP response");
                text = json.GetProperty("payload").GetProperty("text").GetString();
                refs = json.TryGetProperty("binary_refs", out var ids) ? ids.Deserialize<string[]>()! : [];
                if (refs.Distinct().Count() != refs.Length) throw new InvalidDataException("Duplicate ref");
            }
            else if (kind == 2 && body.Length >= 3 && body[0] == 1)
            {
                int n = BinaryPrimitives.ReadUInt16LittleEndian(body.AsSpan(1));
                ReadOnlySpan<byte> png = [137, 80, 78, 71, 13, 10, 26, 10];
                if (n == 0 || body.Length < 3 + n || !body.AsSpan(3 + n).StartsWith(png))
                    throw new InvalidDataException("Bad PNG BIN");
                if (!bins.TryAdd(Encoding.UTF8.GetString(body, 3, n), body[(3 + n)..]))
                    throw new InvalidDataException("Duplicate BIN");
            }
            else throw new InvalidDataException("Unexpected QCP frame");

            token.ThrowIfCancellationRequested();
            if (refs == null) continue;
            if (bins.Keys.Except(refs).Any()) throw new InvalidDataException("Undeclared BIN");
            if (bins.Count == refs.Length) return (text!, refs.Select(key => bins[key]).ToArray());
        }
    }
}

static ServerEndpoint LocalEndpoint(ushort port) => new()
{
    Id = "local", BaseUrl = $"http://127.0.0.1:{port}/v1", Model = "qwen3-vl-2b", Vision = true
};

static AgentSupervisor NewSupervisor(string root, InMemoryToolRegistry tools, FileEventLog events,
    KanbanService kanban, SlotManager slots, FileAgentStore agents, bool second)
{
    var options = new HostRuntimeOptions { MaxTurns = tools.Definitions.Any() ? 2 : 1 };
    if (second) options.RetryMaxAttempts = 0;
    var supervisor = new AgentSupervisor(tools, events, kanban, slots, agents,
        toolLimits: second ? new ToolLimitsOptions { MaxToolCallsPerTurn = 1 } : null,
        defaultWorkDir: root, multimodal: new MultimodalOptions(), hostOptions: options);
    supervisor.RegisterProfile(new AgentProfile
    {
        Id = "probe", Name = "Probe", Stance = ToolStance.Deny,
        AllowedTools = tools.Definitions.Select(d => d.Name).ToList(),
        DeniedTools = TerminalTools.Definitions.Select(d => d.Name).ToList(),
        Limits = new() { Temperature = 0, Seed = 42, MaxTokens = 128, MaxEmptyRerolls = 0 }
    });
    return supervisor;
}

static async Task<List<object>> RunSeries(ushort port, string root, Inputs input, bool withDemo)
{
    bool second = input.Followup != null;
    bool observe = second && withDemo;
    var guide = withDemo && !second ? null : input;
    string[] commands = ["png", "early_bin", "multi_png", "missing_bin", "echo"];
    var store = new JsonFileStore(root);
    var agents = new FileAgentStore(store);
    using var events = new FileEventLog(store);
    var tools = new InMemoryToolRegistry();
    Dictionary<AgentId, int> pending = [];
    if (observe)
        tools.Register(new DemoTool("observe", (context, token) =>
        {
            if (!pending.Remove(context.AgentId, out var scene)) throw new InvalidOperationException("No new image");
            return Demo("observe", context, root, input, token, scene);
        }));
    if (guide == null)
        foreach (string command in commands)
            tools.Register(new DemoTool(command, (context, token) => Demo(command, context, root, input, token)));

    var endpoint = LocalEndpoint(port);
    using var handler = new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false };
    var timeout = TimeSpan.FromMinutes(5);
    using var client = new OpenAiLlmClient(endpoint.BaseUrl, handler, timeout, timeout, agents.ReadDataFile);
    var supervisor = NewSupervisor(root, tools, events, new KanbanService(new JsonTaskBoard(store), events),
        new SlotManager([endpoint], _ => client), agents, second);

    List<object> observed = [];
    for (int i = 0; i < (guide?.Frames.Length ?? commands.Length); i++)
    {
        if (observe && input.Frames[i] == null) continue;
        var id = supervisor.Spawn("probe", $"Probe-{i}");
        List<ChatAttachment>? attachments = null;
        var start_ms = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (guide?.Frames[i] is byte[] data)
        {
            if (observe) pending.Add(id, i);
            else attachments = [new() { Path = agents.SaveUpload(id.Value, "screen.png", data),
                    Mime = "image/png", SizeBytes = data.Length }];
        }
        supervisor.Send(id, guide?.Prompt ?? commands[i], wake: false, attachments: attachments);
        var result = await supervisor.RunTurnAsync(id);
        if (result.Error != null) throw new Exception(result.Error);
        var next_ms = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        string? next_answer = null;
        if (guide == null || second)
        {
            supervisor.Send(id, input.Followup ?? "next", wake: false);
            var next = await supervisor.RunTurnAsync(id);
            if (next.Error != null) throw new Exception(next.Error);
            next_answer = next.FinalText;
        }
        var history = supervisor.GetSession(id).ConversationSnapshot();
        var pictures = history.Where(m => m.Attachments?.Count > 0).Select(m => new
        {
            m.From, hashes = m.Attachments!.Select(a => Hash(agents.ReadDataFile(a.Path)!)).ToArray()
        }).ToArray();
        if (second)
            observed.Add(new { agent = id.Value, pictures, answer = result.FinalText, next_answer, start_ms, next_ms });
        else observed.Add(new { agent = id.Value, pictures, answer = result.FinalText });
    }
    return observed;
}

static ProjectRegistry Projects(string root, SlotManager slots, Func<string, InMemoryToolRegistry> toolsFor)
{
    var projects = new JsonProjectStore(new JsonFileStore(root));
    projects.Save(new Project { Id = "aaaaaaaa", Name = "A" });
    projects.Save(new Project { Id = "bbbbbbbb", Name = "B" });
    return new ProjectRegistry(projects, NewContainer);

    ProjectContainer NewContainer(Project project)
    {
        var dir = Path.Combine(root, "projects", project.Id);
        var work = Path.Combine(root, "workspaces", project.Id);
        var store = new JsonFileStore(dir);
        var agents = new FileAgentStore(store);
        var events = new FileEventLog(store);
        var board = new JsonTaskBoard(store);
        var kanban = new KanbanService(board, events);
        var tools = toolsFor(dir);
        var supervisor = NewSupervisor(dir, tools, events, kanban, slots, agents, second: true);
        var service = new GitService();
        var git = new Shoggoth.Core.Git.GitWorkspace(service, [], work);
        var queue = new BackgroundJobQueue(new JsonBackgroundJobStore(store));
        var types = new BackgroundJobTypeRegistry();
        return new ProjectContainer
        {
            Project = project, ProjectDir = dir, WorkspaceDir = work, Board = board, Events = events,
            Agents = agents, Kanban = kanban, Supervisor = supervisor, ToolRegistry = tools,
            Attention = new(), Git = git, Review = new(kanban, git, service, supervisor, events),
            Pinned = new(Path.Combine(dir, "pinned-files.json")), Todos = new(agents, events),
            Descriptions = new(new JsonTaskDescriptionStore(store), kanban, events), History = new(events),
            Background = queue, BackgroundTypes = types, BackgroundRunner = new(queue, types, new(), slots, events),
            Files = new(supervisor, agents), ClosePersistence = () => { events.Dispose(); store.Close(); }
        };
    }
}

static async Task TestBoundaries(ushort port, string root, Inputs input, List<string> checks)
{
    var attempts = 0;
    var endpoint = LocalEndpoint(port);
    using var handler = new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false };
    ProjectRegistry? registry = null;
    using var client = new OpenAiLlmClient(endpoint.BaseUrl, handler, attachmentResolver: path =>
        registry?.FindByAgent(new AgentId(path.Split(Path.DirectorySeparatorChar)[1]))?.Agents.ReadDataFile(path));
    var slots = new SlotManager([endpoint], _ => client);
    registry = Projects(root, slots, dir =>
    {
        var tools = new InMemoryToolRegistry();
        tools.Register(new DemoTool("observe", (context, token) =>
        {
            var index = attempts++;
            return Demo("observe", context, dir, input, token, index,
                index == 0 ? () => registry!.SetActive("bbbbbbbb") : null);
        }));
        return tools;
    });
    try
    {
        registry.LoadAll();
        registry.StartActiveWakeLoop();
        var a = registry.Active!;
        var id = a.Supervisor.Spawn("probe", "Probe");
        a.Supervisor.Send(id, "cancel-A", wake: false);
        var canceled = await a.Supervisor.RunTurnAsync(id);
        var b = registry.Active!;
        if (!canceled.Canceled || attempts != 1 || b == a ||
            a.Supervisor.GetSession(id).ConversationSnapshot().Last().Evidence?.Outcome != CallOutcome.Canceled)
            throw new Exception("Switch did not cancel before StageImage");
        checks.Add("A canceled after verified BIN before StageImage");

        var other = b.Supervisor.Spawn("probe", "Probe");
        b.Supervisor.Send(other, "project-B", wake: false);
        if ((await b.Supervisor.RunTurnAsync(other)).FinalText != "ok" ||
            b.Supervisor.GetSession(other).ConversationSnapshot().Any(m => m.Attachments?.Count > 0) ||
            !registry.SetActive(a.Project.Id)) throw new Exception("Project isolation");
        checks.Add("B starts clean and A resumes");

        a.Supervisor.Send(id, "return-A", wake: false);
        var limited = await a.Supervisor.RunTurnAsync(id);
        if (limited.Error != "tool call limit reached (1)" ||
            a.Supervisor.GetSession(id).ConversationSnapshot().Last().Evidence?.Outcome != CallOutcome.SkippedLimit)
            throw new Exception($"Repeat was not blocked: {limited.Error}, attempts={attempts}");
        a.Supervisor.Send(id, "after-limit", wake: false);
        if ((await a.Supervisor.RunTurnAsync(id)).FinalText != "ok" || attempts != 2)
            throw new Exception("Unexpected observation count");
        var fresh = a.Supervisor.GetSession(id).ConversationSnapshot().SelectMany(m => m.Attachments ?? []).Single();
        if (Hash(a.Agents.ReadDataFile(fresh.Path)!) != Hash(input.Frames[1]!))
            throw new Exception("Reconnected with stale PNG");
        checks.Add("A reconnected with new PNG, repeat SkippedLimit, 2 calls total including cancellation");
    }
    finally
    {
        foreach (var project in registry.Containers)
        {
            project.Pause();
            project.ClosePersistence?.Invoke();
        }
    }
}

static async Task TestAdmission(string root, byte[] png, byte[] other, List<string> checks, bool geometryChecks = false)
{
    var store = new FileAgentStore(new JsonFileStore(root));
    var owner = new Owner("A", AgentId.New(), Guid.NewGuid(), 1, Guid.NewGuid());
    var gate = new Admission();
    var sha = Hash(png);
    var ticket = gate.Capture(owner, sha);
    string Save(byte[] data) => store.SaveUpload(owner.Agent.Value, ticket.FileName, data);
    object Image(byte[] data) => new { role = "user", content = new object[] {
        new { type = "text", text = "probe" },
        new { type = "image_url", image_url = new { url = "data:image/png;base64," + Convert.ToBase64String(data) } } } };
    byte[] Body(params object[] messages) => JsonSerializer.SerializeToUtf8Bytes(new { messages });
    var body = Body(Image(png));
    int posts = 0;
    using var response = new HttpResponseMessage();
    Task<HttpResponseMessage> Post()
    {
        Interlocked.Increment(ref posts);
        return Task.FromResult(response);
    }
    void Check(bool success, string label)
    {
        if (!success) throw new Exception(label);
        checks.Add(label);
    }
    var path = Save(png);
    bool Send(Owner actor, string? resolved, byte[] raw, CancellationToken ct = default)
        => gate.Dispatch(ticket, actor, resolved, raw, ct, Post) != null;
    Check(!Send(owner, path, body) && !gate.Accept(ticket, owner, default), "no confirmation or dispatch");
    var missing = Path.Combine(Path.GetDirectoryName(path)!, "missing_" + ticket.FileName);
    Check(!gate.Confirm(ticket, store, missing) && !gate.Confirm(ticket, store, Save([])) &&
          !gate.Confirm(ticket, store, Save(other)) &&
          !gate.Confirm(ticket, store, store.SaveUpload(AgentId.New().Value, ticket.FileName, png)),
          "missing, empty, changed or foreign upload");
    Check(gate.Confirm(ticket, store, path) && !gate.Confirm(ticket, store, Save(png)),
          "one confirmation from saved bytes");
    Check(!Send(owner, path, Body(Image(other))) && !Send(owner, Save(png), body) &&
          !Send(owner, path, Body(Image(png), new { role = "user", content = "new turn" })) &&
          !Send(owner, path, Body(Image(other), Image(png))), "wrong PNG, path or history as current frame");
    Owner[] foreign = [owner with { Project = "B" }, owner with { Agent = AgentId.New() },
        owner with { Session = Guid.NewGuid() }, owner with { Turn = 2 }, owner with { Connection = Guid.NewGuid() }];
    Check(!foreign.Any(actor => Send(actor, path, body)) && posts == 0,
          "wrong owner, session, turn or connection before POST");
    Check(!Send(owner, path, body, new(true)) && !Send(owner, path, body) && posts == 0,
          "canceled send cannot be replayed with a fresh token");
    ticket = gate.Capture(owner, sha);
    path = Save(png);
    if (!gate.Confirm(ticket, store, path)) throw new Exception("Fresh save failed");
    gate.Invalidate();
    Check(!Send(owner, path, body) && !gate.Confirm(ticket, store, path) && posts == 0, "revoked before POST");
    ticket = gate.Capture(owner, sha);
    var pending = ticket;
    var unconfirmed = Save(png);
    ticket = gate.Capture(owner, sha);
    Check(!gate.Confirm(pending, store, unconfirmed) && !gate.Confirm(ticket, store, path),
          "late save and previous upload cannot confirm a new observation");
    var restart = new Admission();
    var reused = gate.Confirm(ticket, store, unconfirmed);
    var restored = restart.Confirm(restart.Capture(owner, sha), store, unconfirmed);
    Check(!reused && !restored, "unconfirmed PNG rejected both before and after restart");
    path = Save(png);
    if (!gate.Confirm(ticket, store, path)) throw new Exception("Fresh save failed");
    Check(!foreign.Any(actor => Send(actor, path, body, new(true))) && posts == 0,
          "foreign cancellation cannot consume the current send");
    Parallel.For(0, 16, _ => Send(owner, path, body));
    Check(posts == 1 && !Send(owner, path, body) && !foreign.Any(actor => gate.Accept(ticket, actor, default)),
          "concurrent duplicate POST and foreign replies");
    var old = ticket;
    gate.Capture(owner, Hash(other));
    ticket = gate.Capture(owner, sha);
    path = Save(png);
    Check(gate.Confirm(ticket, store, path) && Send(owner, path, body) &&
          !gate.Accept(old, owner, default) && !new Admission().Accept(ticket, owner, default),
          "image A-B-A and restart with identical bytes and numbers");
    int accepted = 0;
    gate.Revoke(old);
    Check(!foreign.Any(actor => gate.Accept(ticket, actor, new(true))),
          "foreign cancellation cannot consume the current reply");
    Parallel.For(0, 16, _ => { if (gate.Accept(ticket, owner, default)) Interlocked.Increment(ref accepted); });
    Check(accepted == 1 && !gate.Accept(ticket, owner, default) && posts == 2,
          "one fresh reply survives stale and concurrent duplicates");
    ticket = gate.Capture(owner, sha);
    path = Save(png);
    Check(gate.Confirm(ticket, store, path) && Send(owner, path, body) &&
          !gate.Accept(ticket, owner, new(true)) && !gate.Accept(ticket, owner, default),
          "canceled response cannot be replayed with a fresh token");

    using var handler = new AdmissionHandler(gate);
    async Task<bool> Failure(bool cancel, bool replace, bool synchronous = false)
    {
        ticket = gate.Capture(owner, sha);
        path = Save(png);
        if (!gate.Confirm(ticket, store, path)) throw new Exception("Fresh save failed");
        var failed = new Attempt(owner, ticket, store, false) { Resolved = path };
        var pendingPost = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = handler.VisualPost(failed, body, default,
            () => synchronous ? throw new OperationCanceledException() : pendingPost.Task);
        if (replace)
        {
            ticket = gate.Capture(owner, sha);
            path = Save(png);
            if (!gate.Confirm(ticket, store, path) || !Send(owner, path, body)) throw new Exception("Replacement failed");
        }
        if (cancel) pendingPost.SetCanceled();
        else
        {
            var broken = new HttpResponseMessage { Content = new ByteArrayContent([]) };
            broken.Content.Dispose();
            pendingPost.SetResult(broken);
        }
        try { using var unexpected = await run; throw new Exception("Expected transport failure"); }
        catch (OperationCanceledException) when (cancel) { }
        catch (ObjectDisposedException) when (!cancel) { }
        return gate.Accept(ticket, owner, default);
    }
    bool canceled = await Failure(true, false), broken = await Failure(false, false);
    Check(!canceled && !broken, "canceled POST and failed buffering cannot be replayed");
    Check(await Failure(true, true), "late POST failure cannot revoke a replacement observation");
    Check(!await Failure(true, false, synchronous: true), "synchronous POST cancellation cannot be replayed");

    if (!geometryChecks) return;
    var geometry = new { Scale = 100, Crop = new[] { 4, 8, 804, 408 }, Padding = new[] { 8, 12, 16, 20 },
        Window = new[] { 840, 480 } };
    var initial = JsonSerializer.SerializeToElement(geometry);
    async Task Verify(string label, JsonElement changed, bool before = false, bool invalid = false, bool fresh = false)
    {
        ticket = gate.Capture(owner, sha, initial);
        path = Save(png);
        if (!gate.Confirm(ticket, store, path)) throw new Exception("Fresh save failed");
        var attempt = new Attempt(owner, ticket, store, false) { Resolved = path };
        int sent = 0;
        if (before) attempt.ChangeGeometry(gate, changed);
        var run = handler.VisualPost(attempt, body, default, () =>
        {
            sent++;
            return Task.FromResult(new HttpResponseMessage(invalid ? System.Net.HttpStatusCode.UnprocessableEntity
                                                                  : System.Net.HttpStatusCode.OK));
        });
        if (!before && await Task.WhenAny(attempt.Arrived.Task, run) == run)
            throw new Exception($"{label}: no held response", run.Exception);
        if (!before) attempt.ChangeGeometry(gate, changed);
        attempt.ChangeGeometry(gate, initial); // Returning to A cannot revive a revoked observation.
        attempt.Release.SetResult();
        using var result = await run;
        Check(sent == (before ? 0 : 1) && attempt.Accepted == fresh && attempt.Denied != fresh &&
              attempt.Invalid == invalid && result.IsSuccessStatusCode == fresh && !gate.Accept(ticket, owner, default),
              $"{label}: {(before ? "before POST" : "before publication")}");
    }
    foreach (var (label, next) in new[] {
        ("scale", geometry with { Scale = 125 }),
        ("crop", geometry with { Crop = [8, 8, 808, 408] }),
        ("offset", geometry with { Padding = [12, 12, 12, 20] }) })
    {
        var changed = JsonSerializer.SerializeToElement(next);
        await Verify(label, changed, before: true);
        await Verify(label, changed);
    }
    await Verify("invalid HTTP 422", initial, invalid: true);
    await Verify("unchanged", JsonSerializer.SerializeToElement(geometry), fresh: true);
}

static async Task Run3(ushort port, string root, Inputs input, int scene, string route,
    List<object> results, List<object> blocked, List<string> checks)
{
    bool qcp = route == "qcp";
    var png = input.Frames[scene]!;
    var gate = new Admission();
    var endpoint = LocalEndpoint(port);
    using var handler = new AdmissionHandler(gate);
    var timeout = TimeSpan.FromMinutes(5);
    using var client = new OpenAiLlmClient(endpoint.BaseUrl, handler, timeout, timeout, handler.Resolve);
    var slots = new SlotManager([endpoint], _ => new CurrentTurnClient(client, handler.Turn));
    var registry = Projects(root, slots, dir =>
    {
        var tools = new InMemoryToolRegistry();
        if (qcp) tools.Register(new DemoTool("observe", async (context, token) =>
        {
            var attempt = handler.Turn.Value!;
            if (context.AgentId != attempt.Actor.Agent) throw new Exception("Wrong observer");
            var text = await Demo("observe", context, dir, input, token, scene, fileName: attempt.Ticket.FileName);
            if (!gate.Confirm(attempt.Ticket, attempt.Store, context.StagedImages.Single().Path))
                throw new Exception("Unconfirmed staged image");
            return text;
        }));
        return tools;
    });
    registry.ActiveChanged += gate.Invalidate;
    try
    {
        registry.LoadAll();
        var project = registry.Active!;
        var supervisor = project.Supervisor;
        var store = project.Agents;
        supervisor.OnAgentEvent += (id, ev) =>
        {
            var turn = handler.Turn.Value!;
            if (id == turn.Actor.Agent) turn.Events.Add(ev);
        };
        string[] scenarios = input.Geometries != null ? ["fresh"] :
            ["fresh", "frame", "turn", "project", "session", "cancel", "revoke", "reconnect", "recovery"];
        Owner? resumed = null;
        foreach (var scenario in scenarios)
        {
            var id = resumed?.Agent ?? supervisor.Spawn("probe", "Probe");
            var session = supervisor.GetSession(id);
            var owner = resumed ?? new Owner(project.Project.Id, id, session.EfficiencySession, 1, Guid.NewGuid());
            var prior = session.ConversationSnapshot();
            var prefix = JsonSerializer.Serialize(prior);
            if (scenario == "recovery" && (resumed == null || session.EfficiencySession != owner.Session ||
                prior.SelectMany(m => m.Attachments ?? []).Count() != 1))
                throw new Exception("Recovery must resume the same session and previous observation");
            var ticket = gate.Capture(owner, Hash(png), input.Geometries?[scene]);
            if (resumed != null)
            {
                var reconnected = new MemoryStream([.. Envelope("r", "a"), .. Frame(2, [1, 1, 0, 97, .. png])]);
                png = (await ReadReply(reconnected, "r", "test", default)).Images.Single();
                if (Hash(png) != ticket.Expected) throw new Exception("Stale BIN after reconnect");
            }
            var attempt = handler.Turn.Value = new Attempt(owner, ticket, store, qcp) { Start = prior.Count };
            List<ChatAttachment>? attachments = null;
            if (!qcp)
            {
                var path = store.SaveUpload(id.Value, ticket.FileName, png);
                if (!gate.Confirm(ticket, store, path)) throw new Exception("Unconfirmed upload");
                attachments = [new() { Path = path, Mime = "image/png", SizeBytes = png.Length }];
            }
            supervisor.Send(id, input.Prompt, wake: false, attachments: attachments);
            var run = supervisor.RunTurnAsync(id);
            if (await Task.WhenAny(attempt.Arrived.Task, run) == run)
                throw new Exception($"{route}/{scenario} ended before visual reply: {(await run).Error}");
            try
            {
                switch (scenario)
                {
                    case "frame":
                        var other = input.Frames[1 - scene]!;
                        var newer = gate.Capture(owner, Hash(other));
                        if (!gate.Confirm(newer, store, store.SaveUpload(id.Value, newer.FileName, other)))
                            throw new Exception("Frame replacement failed");
                        break;
                    case "turn":
                        attempt.ChangeOwner(gate, owner with { Turn = 2 });
                        break;
                    case "project":
                        if (!registry.SetActive("bbbbbbbb") || registry.Active == project ||
                            !registry.SetActive(project.Project.Id) || registry.Active != project)
                            throw new Exception("Project A-B-A failed");
                        break;
                    case "session":
                        var restarted = NewSupervisor(project.ProjectDir, (InMemoryToolRegistry)project.ToolRegistry,
                            (FileEventLog)project.Events, project.Kanban, slots, (FileAgentStore)store, second: true);
                        restarted.RestoreSessions();
                        var restored = restarted.GetSession(id);
                        if (restored.EfficiencySession == owner.Session) throw new Exception("Session reused");
                        attempt.ChangeOwner(gate, owner with { Session = restored.EfficiencySession });
                        break;
                    case "cancel":
                        if (!supervisor.CancelTurn(id)) throw new Exception("Missed cancellation");
                        break;
                    case "revoke":
                        gate.Revoke(ticket);
                        break;
                    case "reconnect":
                        // A separate in-flight exchange breaks mid-BIN. A normal one-shot observer exits cleanly.
                        var broken = new MemoryStream([.. Envelope("r", "a"), .. Bin(97, 1)[..^1]]);
                        try
                        {
                            await ReadReply(broken, "r", "test", default);
                            throw new Exception("Accepted a broken connection");
                        }
                        catch (EndOfStreamException)
                        {
                            attempt.ChangeOwner(gate, owner with { Connection = Guid.NewGuid() });
                            resumed = attempt.Actor with { Turn = 2 };
                        }
                        break;
                }
            }
            finally { attempt.Release.SetResult(); }
            var outcome = await run;
            if (gate.Accept(ticket, owner, default))
                throw new Exception($"{route}/{scenario} ticket still live after completion");
            var history = session.ConversationSnapshot();
            var saved = history.Skip(prior.Count).SelectMany(m => m.Attachments ?? []).Single();
            if (prior.Count > 0 && (prefix != JsonSerializer.Serialize(history.Take(prior.Count)) ||
                prefix != JsonSerializer.Serialize(store.LoadHistory(id.Value).Take(prior.Count)) ||
                prior.SelectMany(m => m.Attachments ?? []).Any(a => a.Path == saved.Path)))
                throw new Exception("Recovery changed history or reused an old upload");
            var source = Hash(store.ReadDataFile(saved.Path)!);
            if (source != ticket.Expected || saved.Path != attempt.Resolved)
                throw new Exception("History does not match sent upload");
            results.Add(attempt.Report(route, attempt.Invalid ? "invalid" : scenario, outcome, session, source));
            if (input.Geometries != null) return;
            if (scenario != "fresh") continue;

            var next = handler.Turn.Value = new Attempt(owner with { Turn = 2 }, ticket, store, false);
            supervisor.Send(id, input.Followup!, wake: false);
            var denied = await supervisor.RunTurnAsync(id);
            blocked.Add(next.Report(route, "history", denied, session, source, outcome.FinalText));
        }
        checks.Add($"{route}: fresh and recovery published, seven late replies and history blocked");
    }
    finally
    {
        foreach (var project in registry.Containers)
        {
            project.Pause();
            project.ClosePersistence?.Invoke();
        }
    }
}

static async Task TestStaging(bool cancel)
{
    using var cts = new CancellationTokenSource();
    var earlier = new ChatAttachment { Path = "earlier.png", Mime = "image/png" };
    var context = new ToolContext { AgentId = AgentId.New() };
    context.StagedImages.Add(earlier);
    int calls = 0;
    context.StageImage = path =>
    {
        if (++calls == 2)
        {
            if (!cancel) return null;
            cts.Cancel();
        }
        var image = new ChatAttachment { Path = path, Mime = "image/png" };
        context.StagedImages.Add(image);
        return image;
    };
    try { await StageAll(context, Path.GetTempPath(), [[1], [2]], cts.Token); }
    catch (Exception ex) when (calls == 2 && (cancel ? ex is OperationCanceledException : ex is IOException))
    {
        if (!context.StagedImages.SequenceEqual([earlier])) throw new Exception("Partial batch leaked");
        return;
    }
    throw new Exception(cancel ? "StageImage cancellation missed" : "Second StageImage should fail");
}

static async Task StageAll(ToolContext context, string root, byte[][] images, CancellationToken ct, string? fileName = null)
{
    int start = context.StagedImages.Count;
    try
    {
        foreach (byte[] bytes in images)
        {
            var file = Path.Combine(root, fileName ?? $"{Guid.NewGuid():N}.png");
            try
            {
                await File.WriteAllBytesAsync(file, bytes, ct);
                ct.ThrowIfCancellationRequested();
                if (context.StageImage!(file) == null) throw new IOException("StageImage");
                ct.ThrowIfCancellationRequested();
            }
            finally { File.Delete(file); }
        }
    }
    catch
    {
        context.StagedImages.RemoveRange(start, context.StagedImages.Count - start);
        throw;
    }
}

static async Task<string> ReadAndStage(Stream stream, string id, string name, ToolContext context,
    string root, string[] expected, CancellationToken ct, Action? beforeStage = null, string? fileName = null)
{
    var (text, images) = await ReadReply(stream, id, name, ct);
    if (!images.Select(Hash).SequenceEqual(expected)) throw new InvalidDataException("Unexpected demo PNG");
    beforeStage?.Invoke();
    ct.ThrowIfCancellationRequested();
    await StageAll(context, root, images, ct, fileName);
    return text;
}

static async Task<string> Demo(string name, ToolContext context, string root,
    Inputs input, CancellationToken token, int? scene = null, Action? beforeStage = null, string? fileName = null)
{
    if (name == "missing_bin")
    {
        var partial = new MemoryStream([.. Envelope("r", "a", "b"), .. Bin(97, 1)]);
        try { return await ReadAndStage(partial, "r", "test", context, root, input.Hashes["multi_png"], token); }
        catch (EndOfStreamException) { throw new InvalidDataException("missing BIN"); }
    }

    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
    deadline.CancelAfter(TimeSpan.FromSeconds(10));
    var ct = deadline.Token;
    var start = new ProcessStartInfo("python")
    {
        ArgumentList = { "-I", "-B", "-X", "utf8", scene == null ? "../../qcp_test_server.py" : "VisionProbe.py" },
        UseShellExecute = false, CreateNoWindow = true,
        RedirectStandardInput = true, RedirectStandardOutput = true
    };
    if (scene != null) start.ArgumentList.Add(input.Geometries != null ? "--observe-3-2" : "--observe");
    using var process = Process.Start(start)!;
    try
    {
        var stdout = process.StandardOutput.BaseStream;
        var (kind, body) = await ReadFrame(stdout, 64 * 1024, ct);
        var hello = JsonSerializer.Deserialize<JsonElement>(body);
        var module = hello.GetProperty("payload");
        if (kind != 1 || hello.GetProperty("type").GetString() != "capabilities"
            || module.GetProperty("name").GetString() != (scene == null ? "qcp-test" : "qcp-observer") ||
            module.GetProperty("version").GetString() != "0.1.0" ||
            !module.GetProperty("tools").EnumerateArray().Any(t => t.GetProperty("name").GetString() == name))
            throw new InvalidDataException("Unexpected capabilities");

        var id = Guid.NewGuid().ToString();
        var request = new { type = "request", id, name, chat = context.AgentId.Value,
            payload = scene != null ? (object)new { scene } : name == "echo" ? new { text = "probe" } : new { } };
        await process.StandardInput.BaseStream.WriteAsync(Frame(1, JsonSerializer.SerializeToUtf8Bytes(request)), ct);
        await process.StandardInput.BaseStream.FlushAsync(ct);
        string[] expected = scene is int i ? [Hash(input.Frames[i]!)] : input.Hashes[name];
        return await ReadAndStage(stdout, id, name, context, root, expected, ct, beforeStage, fileName);
    }
    finally
    {
        process.StandardInput.Close();
        if (!process.WaitForExit(2000))
        {
            process.Kill();
            await process.WaitForExitAsync();
        }
    }
}

sealed record Inputs(string Prompt, byte[]?[] Frames, Dictionary<string, string[]> Hashes, string? Followup = null,
    int? Scene = null, JsonElement[]? Geometries = null);

readonly record struct Owner(string Project, AgentId Agent, Guid Session, int Turn, Guid Connection);
sealed class Observation(Owner owner, string expected, JsonElement? geometry)
{
    public string FileName { get; } = Guid.NewGuid().ToString("N") + ".png";
    public Owner Owner { get; } = owner;
    public string Expected { get; } = expected;
    public JsonElement? Geometry { get; } = geometry;
}

sealed class Admission
{
    // Only the local capture can create this identity. No wire field or restored history can recreate it.
    private readonly Lock sync = new();
    private Observation? current;
    private string? saved;
    private bool sent;

    public static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    public Observation Capture(Owner owner, string expected, JsonElement? geometry = null)
    {
        lock (sync)
        {
            saved = null;
            sent = false;
            return current = new(owner, expected, geometry);
        }
    }

    public void Invalidate()
    {
        lock (sync) current = null;
    }

    public void Revoke(Observation ticket)
    {
        lock (sync) if (ticket == current) current = null;
    }

    public bool Confirm(Observation ticket, IAgentStore store, string path)
    {
        var dir = Path.Combine(AgentFileNames.AgentsDir, ticket.Owner.Agent.Value, AgentFileNames.UploadsDir);
        if (Path.GetDirectoryName(path) != dir || !path.EndsWith("_" + ticket.FileName, StringComparison.Ordinal) ||
            store.ReadDataFile(path) is not { Length: > 0 } bytes || Hash(bytes) != ticket.Expected) return false;
        lock (sync)
        {
            if (ticket != current || saved != null) return false;
            saved = path;
            return true;
        }
    }

    private static bool CurrentImage(byte[] raw, string expected)
    {
        var messages = JsonSerializer.Deserialize<JsonElement>(raw).GetProperty("messages");
        var last = messages[messages.GetArrayLength() - 1];
        var parts = last.GetProperty("content");
        if (last.GetProperty("role").GetString() != "user" || parts.ValueKind != JsonValueKind.Array ||
            messages.EnumerateArray().SkipLast(1).Any(m => m.GetProperty("content").ValueKind == JsonValueKind.Array))
            return false;
        var urls = parts.EnumerateArray().Where(p => p.GetProperty("type").GetString() == "image_url").ToArray();
        const string prefix = "data:image/png;base64,";
        if (urls.Length != 1) return false;
        var url = urls[0].GetProperty("image_url").GetProperty("url").GetString()!;
        return url.StartsWith(prefix, StringComparison.Ordinal) && Hash(Convert.FromBase64String(url[prefix.Length..])) == expected;
    }

    public Task<HttpResponseMessage>? Dispatch(Observation ticket, Owner owner, string? path,
        byte[] raw, CancellationToken ct, Func<Task<HttpResponseMessage>> send)
    {
        var matches = CurrentImage(raw, ticket.Expected);
        lock (sync)
        {
            if (ticket != current || owner != ticket.Owner) return null;
            if (ct.IsCancellationRequested)
            {
                current = null;
                return null;
            }
            if (saved == null || path != saved || sent || !matches) return null;
            sent = true;
            try { return send(); }
            catch { Revoke(ticket); throw; }
        }
    }

    public bool Accept(Observation ticket, Owner owner, CancellationToken ct)
    {
        lock (sync)
        {
            if (ticket != current || owner != ticket.Owner || !sent) return false;
            current = null;
            return !ct.IsCancellationRequested;
        }
    }
}

sealed class CurrentTurnClient(ILlmClient client, AsyncLocal<Attempt> turn) : ILlmClient
{
    public IAsyncEnumerable<LlmChunk> StreamAsync(LlmRequest request, CancellationToken cancellationToken = default)
    {
        // Only fresh captures set a boundary. Keep the unmodified history for the no-frame control.
        int start = turn.Value!.Start;
        if (start > 0) request = request with { Messages = request.Messages.Skip(start).ToArray() };
        return client.StreamAsync(request, cancellationToken);
    }
}

sealed class Attempt(Owner owner, Observation ticket, IAgentStore store, bool chooseTool)
{
    public int Start { get; init; }
    public Owner Actor { get; private set; } = owner;
    public readonly Observation Ticket = ticket;
    public readonly IAgentStore Store = store;
    public bool ChooseTool = chooseTool;
    public string? Resolved;
    public byte[]? Raw;
    public bool Accepted;
    public bool Denied;
    public bool Invalid;
    public readonly List<AgentEvent> Events = [];
    public readonly TaskCompletionSource Arrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void ChangeOwner(Admission gate, Owner actor)
    {
        gate.Revoke(Ticket);
        Actor = actor;
    }

    public void ChangeGeometry(Admission gate, JsonElement geometry)
    {
        if (Ticket.Geometry is not { } captured || !JsonElement.DeepEquals(captured, geometry))
            gate.Revoke(Ticket);
    }

    public object Report(string route, string scenario, TurnOutcome outcome, AgentSession session,
        string source, string? previous = null)
    {
        static string[] Text(IEnumerable<ChatMessage> items) => items
            .Where(m => m.Role == ChatRole.Assistant && m.Content.Length > 0).Select(m => m.Content).ToArray();
        var agent = session.Agent.Id.Value;
        var tokens = Events.OfType<TokenEvent>().Select(e => e.Text).ToArray();
        var messages = Text(Events.OfType<AssistantMessageEvent>().Select(e => e.Message));
        var history = Text(session.ConversationSnapshot());
        var answer = outcome.FinalText;
        var fresh = scenario is "fresh" or "recovery";
        string[] expected = answer == null ? [] : [answer];
        string[] prior = previous == null ? [] : [previous];
        if (Accepted != fresh || Denied == fresh || (answer != null) != fresh || Raw == null ||
            (fresh ? outcome.Error != null || string.Concat(tokens) != answer : tokens.Length != 0) ||
            !messages.SequenceEqual(expected) || !history.SequenceEqual(prior.Concat(expected)) ||
            !history.SequenceEqual(Text(Store.LoadHistory(agent))) ||
            !Events.OfType<AgentDoneEvent>().Select(e => e.FinalText).SequenceEqual(expected))
            throw new Exception($"{route}/{scenario} invalid publication: {outcome.Error}");
        return new { route, scenario, agent, post_sha256 = Hash(Raw), raw = scenario == "history" ? Raw : null,
            source, geometry = Ticket.Geometry, accepted = Accepted, answer, tokens, messages, history };
    }
}

sealed class AdmissionHandler(Admission gate) : DelegatingHandler(
    new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
{
    public readonly AsyncLocal<Attempt> Turn = new();

    public byte[]? Resolve(string path)
    {
        var attempt = Turn.Value!;
        attempt.Resolved = path;
        return attempt.Store.ReadDataFile(path);
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var attempt = Turn.Value!;
        var raw = await request.Content!.ReadAsByteArrayAsync(ct);
        if (attempt.ChooseTool)
        {
            attempt.ChooseTool = false;
            var messages = JsonSerializer.Deserialize<JsonElement>(raw).GetProperty("messages");
            if (messages.GetArrayLength() != 1 || messages[0].GetProperty("content").ValueKind != JsonValueKind.String)
                throw new Exception("Expected a text-only local tool selection");
            return await base.SendAsync(request, ct);
        }
        return await VisualPost(attempt, raw, ct, () => base.SendAsync(request, ct));
    }

    public async Task<HttpResponseMessage> VisualPost(Attempt attempt, byte[] raw, CancellationToken ct,
        Func<Task<HttpResponseMessage>> send)
    {
        attempt.Raw = raw;
        var post = gate.Dispatch(attempt.Ticket, attempt.Actor, attempt.Resolved, raw, ct, send);
        if (post != null)
        {
            HttpResponseMessage? response = null;
            try
            {
                response = await post;
                if (attempt.Ticket.Geometry != null && response.StatusCode == System.Net.HttpStatusCode.UnprocessableEntity)
                {
                    attempt.Invalid = true;
                    gate.Revoke(attempt.Ticket);
                }
                else
                {
                    response.EnsureSuccessStatusCode();
                    await response.Content.LoadIntoBufferAsync(ct);
                }
                attempt.Arrived.SetResult();
                await attempt.Release.Task;
                attempt.Accepted = gate.Accept(attempt.Ticket, attempt.Actor, ct);
                if (attempt.Accepted) return response;
            }
            finally
            {
                if (!attempt.Accepted)
                {
                    gate.Revoke(attempt.Ticket);
                    response?.Dispose();
                }
            }
        }
        attempt.Denied = true;
        return new HttpResponseMessage(System.Net.HttpStatusCode.Forbidden);
    }
}

sealed class DemoTool(string command, Func<ToolContext, CancellationToken, Task<string>> execute) : ITool
{
    public ToolDefinition Definition { get; } = new()
    {
        Name = "qcp_" + command, Description = command == "observe" ? "Observe a single image." :
            $"Run the fixed local QCP test operation {command}."
    };
    public Task<string> ExecuteAsync(string argumentsJson, ToolContext context, CancellationToken token)
        => execute(context, token);
}

sealed class CancelAfterBin(byte[] wire, int boundary, CancellationTokenSource cts) : MemoryStream(wire)
{
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
    {
        int n = await base.ReadAsync(buffer, token);
        if (Position == boundary) cts.Cancel();
        return n;
    }
}

static class WindowChecks
{
    sealed record Stamp(string Session, string Window, int Generation, bool Valid);
    sealed record Trial(Stamp Raw, Stamp Confirmed, string Events, string Focus, string Actual);

    public static async Task Run([System.Runtime.CompilerServices.CallerFilePath] string file = "")
    {
        var config = new McpServerConfig
        {
            Name = "window-test", Transport = "stdio", Command = "python",
            Args = ["-I", "-B", "-u", Path.Combine(Path.GetDirectoryName(file)!, "VisionProbe.py"), "--observe-4-6"]
        };
        (string Mode, string To, string Events, string Focus)[] cases =
        [
            ("stable", "AA", "", ""), ("leave", "B", "B", "B"), ("return", "A", "A", "A"),
            ("gap", "BA", "", ""), ("aba", "BA", "BA", "BA"),
            ("silent", "BA", "", "BA"), ("burst", "BABABABA", "BABABABA", "BABABABA"),
            ("both", "BA", "", ""), ("recovery", "A", "", "")
        ];
        HashSet<string> sessions = [];
        for (int pass = 1; pass <= 2; pass++)
        {
            int calls = 0, ignored = 0;
            var client = new McpClient(config, new McpOptions { CallTimeoutSeconds = 5 },
                line => { if (line.Contains("notifications/cu_window")) ignored++; });
            async Task<T> Call<T>(string tool, System.Text.Json.Nodes.JsonObject args)
            {
                calls++;
                return JsonSerializer.Deserialize<T>(await client.CallToolAsync(tool, args), JsonSerializerOptions.Web)!;
            }

            var timer = Stopwatch.StartNew();
            List<(string Mode, bool Window, bool Raw, bool Confirmed)> samples = [];
            await client.InitializeAsync();
            using var process = Process.GetProcessById(client.StdioProcessId!.Value);
            await using (client)
            {
                _ = process.Handle; // Keep the exit code available after EOF.
                if (!client.Tools.Select(t => t.Name).Order().SequenceEqual(["stamp", "trial"]))
                    throw new InvalidOperationException("Window tools missing");
                var current = await Call<Stamp>("stamp", new());
                bool Fresh(Stamp s) => s is { Valid: true, Window: "A", Generation: 0, Session.Length: > 0 }
                    && sessions.Add(s.Session);
                if (!Fresh(current)) throw new InvalidOperationException("Expected a fresh A session");
                calls++;
                var invalid = await client.CallToolAsync("trial", new() { ["mode"] = "stable", ["to"] = "B" });
                if (!invalid.StartsWith("MCP error [-32602]")) throw new InvalidOperationException(invalid);
                for (int round = 0; round < 10; round++)
                foreach (var (mode, to, events, focus) in cases)
                {
                    var before = await Call<Stamp>("stamp", new());
                    int previous = ignored;
                    var sample = await Call<Trial>("trial", new() { ["mode"] = mode, ["to"] = to });
                    var after = await Call<Stamp>("stamp", new());
                    var raw = before with { Window = to[^1].ToString() };
                    bool revoked = mode is "gap" or "silent";
                    var expected = raw with { Generation = before.Generation + events.Length };
                    if (before != current || sample.Actual != to || sample.Raw != raw ||
                        sample.Events != events || sample.Focus != focus || ignored - previous != (events.Length == 0 ? 0 : 1) ||
                        (revoked ? sample.Confirmed != (raw with { Valid = false }) || !Fresh(after) :
                            sample.Confirmed != expected || after != expected))
                        throw new InvalidOperationException($"Window mismatch {pass}/{round}/{mode}: {before}, {sample}, {after}");
                    current = after;
                    // Negative control: losing BOTH event streams hides A → B → A even after confirmation.
                    samples.Add((mode, before.Window == sample.Raw.Window, before == sample.Raw, before == sample.Confirmed));
                }
            }
            if (!process.HasExited || process.ExitCode != 0)
                throw new InvalidOperationException("Window observer shutdown failed: " + client.StderrTail(800));
            var results = samples.GroupBy(s => s.Mode).Select(g => new { mode = g.Key, trials = g.Count(),
                sameWindow = g.Count(s => s.Window), sameRaw = g.Count(s => s.Raw), admitted = g.Count(s => s.Confirmed) });
            Console.WriteLine(JsonSerializer.Serialize(new { pass, calls, ignored, elapsedMs = timer.ElapsedMilliseconds, results }));
        }
    }
}
