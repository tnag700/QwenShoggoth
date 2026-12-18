#if CU410 || CU411
#define WINDOW_MARKER
#endif

using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Shoggoth.Core.Agents;
using Shoggoth.Core.Board;
using Shoggoth.Core.Chat;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Mcp;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.Slots;
using Shoggoth.Core.Storage;
using Shoggoth.Core.Tools;
using Shoggoth.Infrastructure.Llm;
using Shoggoth.Infrastructure.Storage;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// Тесты MCP-клиента по http (порт паттерна QP McpHttpClientTests): фейк-сервер
/// на HttpListener — герметично, без внешних зависимостей. Покрывает грабли QP:
/// 202/пустое тело (не парсить), SSE data:-строки, сессия Mcp-Session-Id,
/// таймаут handshake, HTTP-код в McpException.
/// </summary>
public class McpClientHttpTests : IAsyncLifetime
{
    private FakeHttpMcpServer? _server;
    private string _url = "";

    public async Task InitializeAsync()
    {
        _server = new FakeHttpMcpServer(FindFreePort());
        await _server.StartAsync();
        _url = $"http://localhost:{_server.Port}/";
    }

    public async Task DisposeAsync()
    {
        if (_server is not null)
        {
            await _server.StopAsync();
        }
    }

    private McpClient NewClient(int? handshakeTimeoutSeconds = null)
    {
        var options = new McpOptions();
        if (handshakeTimeoutSeconds is { } seconds)
        {
            options.HandshakeTimeoutSeconds = seconds;
        }

        return new McpClient(new McpServerConfig
        {
            Name = "fake",
            Transport = "http",
            Url = _url,
        }, options);
    }

    [Fact]
    public async Task Http_NormalLifecycle_ConnectsListsAndCalls()
    {
        await using var client = NewClient();
        await client.InitializeAsync();

        Assert.True(client.IsConnected);
        Assert.Equal("fake-http-test", client.ServerInfo?.Name);
        Assert.Equal(3, client.Tools.Count);

        var echo = await client.CallToolAsync("echo", new JsonObject { ["text"] = "hi" });
        Assert.Equal("echo: hi", echo);

        // isError → "Error: …" (QP CallToolAsync-контракт).
        var fail = await client.CallToolAsync("fail", new JsonObject { ["message"] = "boom" });
        Assert.Equal("Error: fail: boom", fail);

        // Сессия: сервер выдал Mcp-Session-Id на initialize; клиент реплеит его
        // на всех последующих запросах (уведомление + tools/list + 2 вызова = 4).
        Assert.Equal(4, _server!.SessionHeaderSeen);
    }

    [Fact]
    public async Task Http_TypedArguments_ForwardedAsJson()
    {
        await using var client = NewClient();
        await client.InitializeAsync();

        // Числа доходят до сервера числами (графля QP «всё строками» к нам не применима).
        var sum = await client.CallToolAsync("add", new JsonObject { ["a"] = 2, ["b"] = 3 });
        Assert.Equal("sum: 5", sum);
    }

    [Fact]
    public async Task Http_SseResponse_ParsesDataLines()
    {
        _server!.Mode = "sse";
        await using var client = NewClient();
        await client.InitializeAsync();

        // tools/list пришёл text/event-stream — клиент нашёл data:-строку.
        Assert.Equal(3, client.Tools.Count);
    }

    [Fact]
    public async Task Http_Hang_HandshakeTimeout_McpException()
    {
        _server!.Mode = "hang";
        await using var client = NewClient(handshakeTimeoutSeconds: 1);

        var ex = await Assert.ThrowsAsync<McpException>(() => client.InitializeAsync());
        Assert.Contains("handshake timeout", ex.Message);
        Assert.Equal(-1, ex.Code);
    }

    [Fact]
    public async Task Http_Error500_McpExceptionWithStatusCode()
    {
        _server!.Mode = "error500";
        await using var client = NewClient();

        var ex = await Assert.ThrowsAsync<McpException>(() => client.InitializeAsync());
        Assert.Equal(500, ex.Code);
        Assert.Contains("internal boom", ex.Message);
    }

    // Два RGB PNG 1×1: красный и синий.
    private static readonly string[] Pngs =
    [
        Convert.ToBase64String(TinyPng.Create()),
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR4nGNgYPgPAAEDAQAIicLsAAAAAElFTkSuQmCC",
    ];

    private const string Buttons = """{"buttons":[{"id":1,"label":"Open"},{"id":2,"label":"Close"}]}""";
    public enum ImageCase { Text, Structured, Selection, Error, Experiment }

    [Theory]
    [InlineData(ImageCase.Text, true)]
    [InlineData(ImageCase.Text, false)]
    [InlineData(ImageCase.Structured, true)]
    [InlineData(ImageCase.Structured, false)]
    [InlineData(ImageCase.Selection, true)]
    [InlineData(ImageCase.Selection, false)]
    [InlineData(ImageCase.Error, true)]
    [InlineData(ImageCase.Error, false)]
    public async Task Http_Images_Registered_V1(ImageCase scenario, bool vision)
    {
        var requests = await RunImageTurnsAsync(Pngs, scenario: scenario, vision: vision);
        var tool = requests[1][^1]!;
        Assert.Equal("tool", (string?)tool["role"]);
        Assert.True(JsonNode.DeepEquals(tool, Assert.Single(requests[2], m => (string?)m!["role"] == "tool")));
        Assert.Equal(["tool", "assistant", "user"], requests[2].Select(m => (string?)m!["role"]).SkipWhile(r => r != "tool"));
        var text = tool["content"]!.GetValue<string>();
        switch (scenario)
        {
            case ImageCase.Text: Assert.Equal("echo: shot", text); break;
            case ImageCase.Structured: Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Buttons), JsonNode.Parse(text))); break;
            case ImageCase.Error: Assert.Equal("Error: fail: boom", text); break;
            case ImageCase.Selection:
                var echo = Assert.Single(requests[0].Parent!["tools"]!.AsArray(), t => (string?)t!["function"]!["name"] == "fake_echo");
                var properties = echo!["function"]!["parameters"]!["properties"]!;
                Assert.Equal("string", (string?)properties["text"]!["type"]);
                Assert.Equal("object", (string?)properties["_shoggoth_select"]!["type"]);
                Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{"text":"shot"}"""), _server!.LastArguments));
                var selection = JsonNode.Parse(text)!;
                Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""[{"id":1},{"id":2}]"""), selection["rows"]));
                Assert.DoesNotContain("\"label\":", selection.ToJsonString());
                break;
        }
        Assert.All(requests, messages =>
        {
            AssertNoImages(messages);
            Assert.DoesNotContain(messages, m => m!["content"] is JsonArray);
            Assert.DoesNotContain(messages, m => m!["content"]!.ToString().Contains("изображение недоступно"));
            Assert.DoesNotContain("load_image", messages.ToJsonString());
        });
    }

    [Fact]
    public async Task Http_Images_V1_KeepsOnlyText()
    {
        var requests = await RunImageTurnsAsync(Pngs, stage: false);
        Assert.Equal("tool", (string?)requests[1][^1]!["role"]);
        Assert.Equal("echo: shot", (string?)requests[1][^1]!["content"]);
        Assert.All(requests, AssertNoImages);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(ImageCase.Experiment, true)]
    [InlineData(ImageCase.Experiment, false)]
    public async Task Http_Images_Experiment_StagesPairOnceAfterTool(ImageCase? scenario, bool vision)
    {
        var requests = await RunImageTurnsAsync(Pngs, scenario: scenario, vision: vision, expectPair: true);
        if (scenario is null) Assert.False(_server!.LastResult!.ContainsKey("structuredContent"));
        AssertNoImages(requests[0]);
        if (vision)
        {
            Assert.Equal(Pngs.Select(png => "data:image/png;base64," + png), ImageUrls(requests[1]));
            Assert.All(requests.Skip(1), messages => Assert.Equal(2, messages.ToJsonString().AsSpan().Count("iVBORw0KGgo")));
        }
        else
            Assert.All(requests, AssertNoImages);
        var tool = requests[1][^2]!;
        Assert.Equal("tool", (string?)tool["role"]);
        Assert.Equal("echo: shot", (string?)tool["content"]);
        var injected = requests[1][^1]!;
        Assert.Equal("user", (string?)injected["role"]);
        Assert.Same(injected, Assert.Single(requests[1], m => m!["content"] is JsonArray));
        Assert.All(requests.Skip(1), messages => Assert.Equal(1, messages.ToJsonString().AsSpan().Count("load_image")));

        var history = Assert.Single(requests[2], m => m!["content"] is JsonArray);
        Assert.True(JsonNode.DeepEquals(injected, history));
        var replay = Assert.Single(requests[2], m => (string?)m!["role"] == "tool");
        Assert.True(JsonNode.DeepEquals(tool, replay));
        Assert.Same(history, requests[2][requests[2].IndexOf(replay) + 1]);
    }

    [Fact]
    public async Task Http_Images_Experiment_TextThenErrorWithImages_DoesNotStage()
    {
        var requests = await RunImageTurnsAsync([], failNext: true);
        Assert.Equal("echo: shot", (string?)requests[1][^1]!["content"]);
        Assert.Equal("Error: fail: boom", (string?)requests[3][^1]!["content"]);
        Assert.Equal("user", (string?)requests[4][^1]!["role"]);
        Assert.Contains("После ошибки", (string?)requests[4][^1]!["content"]);
        Assert.All(requests, AssertNoImages);
    }

    [Theory]
    [InlineData("invalid!", "повреждён base64 изображения")]
    [InlineData("", "пустые данные изображения")]
    public async Task Http_Images_Experiment_BrokenSecondBlock_RejectsBoth(string data, string error)
    {
        var requests = await RunImageTurnsAsync([Pngs[0], data]);
        Assert.All(requests, AssertNoImages);
        Assert.Equal("Error: " + error, (string?)requests[1][^1]!["content"]);
    }

    public enum FrameChange { Same, Revision, Window, Return, Late, Turn }

    public static IEnumerable<object[]> FrameCases()
    {
        bool[] both = [false, true];
        foreach (var temporary in both)
        foreach (var vision in both)
        foreach (var next in both)
        foreach (var ordinary in both)
        foreach (var change in Enum.GetValues<FrameChange>())
            if (change != FrameChange.Turn || temporary && vision && next && !ordinary)
                yield return [temporary, vision, next, ordinary, change];
    }

    // Зелёный PNG 1×1 — обычное вложение. Снимки по порядку красный и синий.
    private const string OrdinaryPng = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR4nGNg+M8AAAICAQB7CYF4AAAAAElFTkSuQmCC";
    private const string FrameLabel = "[снимок окна]";

    [Theory]
    [MemberData(nameof(FrameCases))]
    public async Task Http_Images_CurrentFrame(bool temporary, bool vision, bool next, bool ordinary, FrameChange change)
    {
        var frames = new FrameTrial(temporary, next, ordinary, change);
        var requests = await RunImageTurnsAsync([Pngs[0]], vision: vision, frames: frames);
        AssertFrameRequests(requests, frames, temporary, vision, next, ordinary, change == FrameChange.Same);
    }

    private void AssertFrameRequests(List<JsonArray> requests, FrameTrial frames, bool temporary,
        bool vision, bool next, bool ordinary, bool current, string? markerResult = null)
    {
        int last = markerResult is null ? 4 : 5;
        Assert.Equal(last + 1, requests.Count);
        Assert.Equal(2, _server!.ToolCalls);
        var label = temporary ? FrameLabel : "[изображения из load_image]";
        for (int i = 0; i < requests.Count; i++)
        {
            var messages = requests[i];
            bool hasMarker = markerResult is not null && i >= 2;
            int step = hasMarker ? i - 1 : i;
            bool enabled = step < 2 ? vision : step == 2 ? next : true;
            bool first = temporary ? i == 1 && vision && current : i >= 1;
            var users = ExpectedUsers(step, ordinary, first, i == last, label);
            AssertFrameContent(messages, frames.Files, enabled, users);

            List<string> ids = i == 0 ? [] : ["a"];
            if (hasMarker) ids.Add("apply");
            if (i == last) ids.Add("b");
            var tools = messages.Where(m => (string?)m!["role"] == "tool").ToArray();
            Assert.Equal(ids, tools.Select(m => (string?)m!["tool_call_id"]));
            Assert.Equal(ids, messages.Where(m => (string?)m!["role"] == "assistant")
                .SelectMany(m => m!["tool_calls"] as JsonArray ?? []).Select(c => (string?)c!["id"]));
            Assert.Equal(ids.Select(id => id == "apply" ? markerResult : "echo: shot"),
                tools.Select(m => (string?)m!["content"]));
            if (i == 1 && !first) Assert.Same(tools[0], messages[^1]);
            if (hasMarker && i == 2) Assert.Same(tools[^1], messages[^1]);
            if (i == last || i == 1 && first) Assert.Same(tools[^1], messages[^2]);
        }
    }

    private static List<(string Text, string? Png)> ExpectedUsers(int index, bool ordinary, bool first, bool fresh, string label)
    {
        var users = new List<(string Text, string? Png)> { ("Снимки", ordinary ? OrdinaryPng : null) };
        if (first) users.Add((label, Pngs[0]));
        if (index >= 2) users.Add(("Дальше", null));
        if (index >= 3) users.Add(("Обнови", null));
        if (fresh) users.Add((label, Pngs[1]));
        return users;
    }

    private static void AssertFrameContent(JsonArray messages, Dictionary<string, ChatAttachment> files,
        bool enabled, List<(string Text, string? Png)> expected)
    {
        var users = messages.Where(m => (string?)m!["role"] == "user").ToArray();
        Assert.Equal(expected.Count, users.Length);
        for (int i = 0; i < users.Length; i++)
        {
            var (text, png) = expected[i];
            var content = users[i]!["content"]!;
            if (png is null)
            {
                Assert.EndsWith(text, content.GetValue<string>());
                continue;
            }

            var parts = content.AsArray();
            Assert.Equal(2, parts.Count);
            Assert.Equal("text", (string?)parts[0]!["type"]);
            Assert.EndsWith(text, (string?)parts[0]!["text"]);
            var file = files[png];
            Assert.Equal(enabled ? "image_url" : "text", (string?)parts[1]!["type"]);
            if (enabled)
                Assert.Equal("data:image/png;base64," + png, (string?)parts[1]!["image_url"]!["url"]);
            else
                Assert.Equal($"[изображение недоступно: {file.Path} ({file.SizeBytes} байт)]", (string?)parts[1]!["text"]);
        }

        var body = messages.Parent!.ToJsonString();
        Assert.Equal(enabled ? expected.Count(u => u.Png is not null) : 0, body.AsSpan().Count("iVBORw0KGgo"));
        foreach (var (png, file) in files)
            if (enabled || expected.All(u => u.Png != png)) Assert.DoesNotContain(Path.GetFileName(file.Path), body);
    }

    private static void AssertNoImages(JsonArray messages)
    {
        Assert.Empty(ImageUrls(messages));
        var body = messages.Parent!.ToJsonString();
        Assert.DoesNotContain("iVBORw0KGgo", body);
        Assert.DoesNotContain("image_url", body);
    }

    private static IEnumerable<string> ImageUrls(JsonArray messages) =>
        messages.SelectMany(m => m!["content"] as JsonArray ?? [])
            .Where(p => (string?)p!["type"] == "image_url")
            .Select(p => p!["image_url"]!["url"]!.GetValue<string>());

    private async Task<List<JsonArray>> RunImageTurnsAsync(string[] images, bool stage = true, bool failNext = false,
        ImageCase? scenario = null, bool vision = true, bool expectPair = false, FrameTrial? frames = null)
    {
        _server!.Images = images;
        _server.Scenario = scenario;
        await using var manager = new McpServerManager(new McpOptions());
        var client = await manager.ConnectAsync(new McpServerConfig
        {
            Name = "fake", Transport = "http", Url = _url, SelectableTools = ["echo"],
        });
        Assert.NotNull(client);
        var root = Directory.CreateTempSubdirectory("shoggoth-mcp-");
        try
        {
            var store = new JsonFileStore(root.FullName);
            var agents = new FileAgentStore(store);
            using var events = new FileEventLog(store);
            var endpoint = new ServerEndpoint { Id = "test", BaseUrl = "http://test/v1", Vision = vision };
            var model = new ImageModel(failNext, scenario, frames is not null, frames?.Window);
            using HttpMessageHandler handler = frames?.Window is { Rebuild: true } window
                ? new FrameGate(model, window) : model;
            using var llm = new OpenAiLlmClient(endpoint.BaseUrl, handler, attachmentResolver: agents.ReadDataFile);
            var tools = new InMemoryToolRegistry();
#if WINDOW_MARKER
            if (frames?.Window?.Marker is { } marker) tools.Register(marker);
#endif
            if (scenario is null or ImageCase.Experiment)
            {
                foreach (var tool in client.Tools.Where(t => t.Name is "echo" or "fail"))
                    tools.Register(new ImageTool(client, tool, root.FullName, stage, frames));
            }
            else
                McpToolRegistrar.RegisterAll(tools, manager);
            var supervisor = new AgentSupervisor(tools, events, new KanbanService(new JsonTaskBoard(store), events),
                new SlotManager([endpoint], _ => frames?.Wrap(llm) ?? llm), agents,
                defaultWorkDir: root.FullName, multimodal: new MultimodalOptions());
            supervisor.RegisterProfile(new AgentProfile { Id = "worker" });
            var id = supervisor.Spawn("worker", "Worker");
            if (frames is not null)
            {
                await frames.RunAsync(supervisor, id, agents, endpoint, _server, model);
                var files = frames.Files.Values.Select(a => Path.Combine(root.FullName, a.Path));
                Assert.Equal(files.Order(), Uploads(root.FullName, id.Value).Order());
                return model.Requests;
            }
            supervisor.Send(id, "Снимки", wake: false);
            Assert.Null((await supervisor.RunTurnAsync(id)).Error);
            Assert.Equal(1, _server.ToolCalls);
            if (failNext) _server.Images = Pngs;
            supervisor.Send(id, "Дальше", wake: false);
            Assert.Null((await supervisor.RunTurnAsync(id)).Error);
            if (failNext)
            {
                Assert.Equal(2, _server.ToolCalls);
                supervisor.Send(id, "После ошибки", wake: false);
                Assert.Null((await supervisor.RunTurnAsync(id)).Error);
            }
            Assert.Equal(failNext ? 5 : 3, model.Requests.Count);
            Assert.Equal(failNext ? 2 : 1, _server.ToolCalls);
            var result = _server.LastResult!;
            Assert.Equal(failNext || scenario == ImageCase.Error, (bool)result["isError"]!);
            var blocks = result["content"]!.AsArray().Where(b => (string?)b!["type"] == "image");
            Assert.Equal(failNext ? Pngs : images, blocks.Select(b => (string?)b!["data"]));
            Assert.All(blocks, b => Assert.Equal("image/png", (string?)b!["mimeType"]));
            Assert.Equal("user", (string?)model.Requests[2][^1]!["role"]);
            Assert.Contains("Дальше", (string?)model.Requests[2][^1]!["content"]);
            AssertImageFiles(scenario, vision, expectPair, model.Requests[failNext ? 3 : 1],
                agents.LoadHistory(id.Value), root.FullName, id.Value);
            return model.Requests;
        }
        finally { root.Delete(recursive: true); }
    }

    private static string[] Uploads(string root, string id)
    {
        var dir = Path.Combine(root, AgentFileNames.AgentsDir, id, AgentFileNames.UploadsDir);
        return Directory.Exists(dir) ? Directory.GetFiles(dir) : [];
    }

    private void AssertImageFiles(ImageCase? scenario, bool vision, bool expectPair, JsonArray messages,
        IReadOnlyList<ChatMessage> history, string root, string id)
    {
        var result = _server!.LastResult!;
        if (scenario is not null and not ImageCase.Error)
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Buttons), result["structuredContent"]));
        var uploads = Uploads(root, id);
        var tools = history.Where(m => m.Role == ChatRole.Tool).Select(m => m.Content).ToArray();
        Assert.Equal(_server.ToolCalls, tools.Length);
        Assert.Equal(tools, messages.Where(m => (string?)m!["role"] == "tool").Select(m => (string?)m!["content"]));
        var attached = history.Where(m => m.Attachments is { Count: > 0 });
        if (!expectPair)
        {
            Assert.Empty(uploads);
            Assert.Empty(attached);
            if (scenario == ImageCase.Selection)
            {
                var path = JsonNode.Parse(tools[0])!["attachment"]!.GetValue<string>();
                Assert.True(JsonNode.DeepEquals(result, JsonNode.Parse(File.ReadAllText(path))));
            }
            return;
        }

        var injected = Assert.Single(attached);
        Assert.Equal(ChatRole.User, injected.Role);
        Assert.Equal("[изображения из load_image]", injected.Content);
        Assert.Same(injected, Assert.Single(history, m => m.Content.Contains("load_image")));
        Assert.All(injected.Attachments!, a => Assert.False(Path.IsPathRooted(a.Path)));
        Assert.Equal(Pngs.Select(png => Convert.FromBase64String(png).LongLength), injected.Attachments!.Select(a => a.SizeBytes));
        var files = injected.Attachments!.Select(a => Path.Combine(root, a.Path)).ToArray();
        Assert.Equal(files.Order(), uploads.Order());
        Assert.Equal(Pngs, files.Select(file => Convert.ToBase64String(File.ReadAllBytes(file))));
        var parts = messages[^1]!["content"]!.AsArray();
        Assert.Equal(3, parts.Count);
        Assert.Equal(injected.Content, (string?)parts[0]!["text"]);
        if (!vision)
        {
            Assert.All(parts, part => Assert.Equal("text", (string?)part!["type"]));
            Assert.Equal(injected.Attachments!.Select(a => $"[изображение недоступно: {a.Path} ({a.SizeBytes} байт)]"),
                parts.Skip(1).Select(part => (string?)part!["text"]));
        }
    }

    // Опыты Windows. Запускать с -p:DefineConstants=CU47, CU48, CU49, CU410 или CU411 и фильтром нужного метода.
#if CU47 || CU48 || CU49 || WINDOW_MARKER
    private static async Task WithObserverAsync(Func<McpClient, Task> check, string mode = "--observe-4-7")
    {
        static string Probe([CallerFilePath] string file = "") =>
            Path.GetFullPath(Path.Combine(Path.GetDirectoryName(file)!, "../../experiments/qcp-cu/VisionProbe.py"));
        var client = new McpClient(new McpServerConfig
        {
            Name = "window-test", Transport = "stdio", Command = "python",
            Args = ["-I", "-B", "-u", Probe(), mode]
        }, new McpOptions { CallTimeoutSeconds = 5 });
        Process? process = null;
        try
        {
            await using (client)
            {
                await client.InitializeAsync();
                process = Process.GetProcessById(client.StdioProcessId!.Value);
                _ = process.Handle;
                var first = JsonNode.Parse(await client.CallToolAsync("stamp", new()))!;
                Assert.Equal(0, (int?)first["owner"]);
                await check(client);
            }
            Assert.True(process.HasExited && process.ExitCode == 0, client.StderrTail(800));
        }
        finally
        {
            process?.Dispose();
        }
    }
#endif

#if CU47
    [Fact]
    public Task Http_Images_ObservedFrame() =>
        WithObserverAsync(async observerClient =>
        {
            // Expected presence in the serialized body, before the final HTTP check.
            (string Mode, bool Streams, bool Owner, bool Recheck, bool Refuse)[] cases =
            [
                ("stable", true, true, true, false), ("aba", false, false, false, false),
                ("burst", false, false, false, false), ("gap", false, false, false, false),
                ("silent", false, false, false, false), ("both", true, false, false, false),
                ("missing-start", true, false, false, false), ("missing", true, false, false, false),
                ("missing-all", true, false, false, false),
                ("missing-recheck", true, true, false, false), ("late", true, true, false, false),
                ("revision", false, false, false, false), ("turn", false, false, false, false),
                ("race", true, true, true, true), ("missing-http", true, true, true, true),
                ("after-http", true, true, true, false)
            ];
            foreach (var row in cases)
            foreach (var policy in Enum.GetValues<WindowPolicy>())
            {
                _server!.ToolCalls = 0;
                var observer = new WindowTrial(observerClient, row.Mode, policy);
                var change = row.Mode switch
                {
                    "revision" => FrameChange.Revision, "turn" => FrameChange.Turn, _ => FrameChange.Same
                };
                var frames = new FrameTrial(true, true, true, change, observer);
                var requests = await RunImageTurnsAsync([Pngs[0]], frames: frames);
                bool present = policy switch
                {
                    WindowPolicy.Streams => row.Streams, WindowPolicy.Owner => row.Owner, _ => row.Recheck
                };
                AssertFrameRequests(requests, frames, true, true, true, true, present);
                Assert.Equal(row.Refuse && policy == WindowPolicy.Recheck, observer.Refused);
                Assert.Equal(present ? 2 : 1, observer.BodiesChecked);
                Assert.Equal(2, observer.Observations);
            }
        });
#endif

#if CU48
    [Fact]
    public Task Http_Images_RebuiltFrame() =>
        WithObserverAsync(async client =>
        {
            (string Mode, bool Ordinary, bool Next, bool Present, bool Refuse)[] cases =
            [
                ("race", true, false, false, true), ("race", false, true, false, true),
                ("race", true, true, false, true), ("retry-403", true, true, false, true),
                ("missing-http", true, false, false, true), ("missing-http", false, true, false, true),
                ("stable", true, true, true, false), ("both", true, true, false, false),
                ("late", true, true, false, false), ("after-http", true, true, true, false),
                ("forbidden", true, true, true, false), ("disconnect", true, true, true, false),
                ("cancel", true, true, false, true)
            ];
            foreach (var row in cases)
            {
                _server!.ToolCalls = 0;
                using var stop = row.Mode == "cancel" ? new CancellationTokenSource() : null;
                var observer = new WindowTrial(client, row.Mode, WindowPolicy.Recheck)
                {
                    Rebuild = true, CancelOnRefusal = stop
                };
                var frames = new FrameTrial(true, row.Next, row.Ordinary, FrameChange.Same, observer);
                var requests = await RunImageTurnsAsync([Pngs[0]], frames: frames);
                Assert.Equal(row.Refuse, observer.Refused);
                Assert.Equal(row.Refuse && stop is null ? 1 : 0, observer.Rebuilds);
                if (stop is not null)
                {
                    Assert.Equal(3, observer.Attempts);
                    Assert.Equal(1, observer.BodiesChecked);
                    Assert.Equal(1, observer.Observations);
                    AssertFrameContent(requests[1], frames.Files, true, ExpectedUsers(2, true, false, false, FrameLabel));
                    continue;
                }
                AssertFrameRequests(requests, frames, true, true, row.Next, row.Ordinary, row.Present);
                Assert.Equal(row.Refuse ? 6 : 5, observer.Attempts);
                Assert.Equal(row.Present || row.Refuse ? 2 : 1, observer.BodiesChecked);
                Assert.Equal(2, observer.Observations);
            }
        });
#endif

#if CU49
    [Fact]
    public Task Http_Images_WindowAtSend() =>
        WithObserverAsync(async client =>
        {
            // Наличие временного PNG при одном и двух чтениях, совпадение метки при приёме.
            (string Mode, bool Single, bool Double, bool Current)[] cases =
            [
                ("after-read", true, true, false), ("connect", true, true, false),
                ("unchanged", true, true, true), ("before-read", false, false, false),
                ("between", true, false, false), ("wait-receipt", true, true, true)
            ];
            foreach (var row in cases)
            foreach (bool extra in new[] { false, true })
            foreach (bool direct in new[] { true, false })
            {
                _server!.ToolCalls = 0;
                var observer = new WindowTrial(client, row.Mode, WindowPolicy.Recheck)
                {
                    Rebuild = true, SendTrial = (direct, extra, _url + $"frame/{Guid.NewGuid():N}/")
                };
                var frames = new FrameTrial(true, true, true, FrameChange.Same, observer);
                var requests = await RunImageTurnsAsync([Pngs[0]], frames: frames);
                bool present = extra ? row.Double : row.Single;
                Assert.True(row.Current == observer.CurrentAtReceipt,
                    $"{row.Mode}, direct={direct}, extra={extra}, current={observer.CurrentAtReceipt}");
                Assert.Equal(!present, observer.Refused);
                Assert.Equal(present ? 0 : 1, observer.Rebuilds);
                Assert.Equal(present ? 5 : 6, observer.Attempts);
                Assert.Equal(2, observer.BodiesChecked);
                Assert.Equal(2, observer.Observations);
                AssertFrameRequests(requests, frames, true, true, true, true, present);
            }
        });
#endif

#if CU410
    [Fact]
    public Task Http_Images_WindowAtAction() => WindowAtActionAsync(owner: false);
#endif
#if CU411
    [Fact]
    public Task Http_Images_OwnerOperation() => WindowAtActionAsync(owner: true);
#endif

#if WINDOW_MARKER
    private sealed record MarkerState(string Outcome, string Epoch, int? A, int? B);
    private sealed record MarkerCommand(string Epoch, int Operation, JsonNode Stamp, string Op = "issue", string Action = "marker");

    private static async Task<MarkerState> CallMarkerAsync(McpClient client, object request, CancellationToken token = default)
    {
        var args = JsonSerializer.SerializeToNode(request, JsonSerializerOptions.Web)!.AsObject();
        var response = await client.CallToolAsync("marker", args, token);
        Assert.StartsWith("{", response);
        return JsonSerializer.Deserialize<MarkerState>(response, JsonSerializerOptions.Web)!;
    }

    private Task WindowAtActionAsync(bool owner) =>
        WithObserverAsync(async client =>
        {
            Assert.Equal(owner, client.Tools.Any(t => t.Name == "marker"));
            int operation = 0, revoked = 0, stale = 0;
            var state = owner ? await CallMarkerAsync(client, new { op = "state" }) : null;
            if (state is not null)
            {
                Assert.NotEmpty(state.Epoch);
                Assert.Equal(new MarkerState("state", state.Epoch, 0, 0), state);
            }
            (string Phase, string Shift)[] cases =
            [
                ("stable", "none"), ("missing-reply", "none"), ("missing-apply", "none"),
                ("wait", "leave"), ("wait", "aba"), ("wait", "both"), ("wait", "gap"),
                ("apply", "leave"), ("apply", "aba"), ("apply", "both"), ("apply", "gap"),
                ("tail", "leave"), ("tail", "both"),
                ("split", "leave"), ("split", "aba"), ("split", "both"), ("split", "gap")
            ];
            foreach (var (phase, shift) in cases)
            foreach (bool reply in new[] { false, true })
            foreach (bool apply in new[] { false, true })
            {
                _server!.ToolCalls = 0;
                var observer = new WindowTrial(client, "unchanged", WindowPolicy.Recheck)
                {
                    Rebuild = true, SendTrial = (false, false, _url + $"frame/{Guid.NewGuid():N}/")
                };
                var marker = observer.Marker = new WindowTrial.MarkerTool(observer, phase, shift, reply, apply, state, ++operation);
                var frames = new FrameTrial(true, true, true, FrameChange.Same, observer);
                var requests = await RunImageTurnsAsync([Pngs[0]], frames: frames);
                bool allowed = phase switch
                {
                    "wait" or "split" => !reply && !apply,
                    "apply" or "missing-apply" => !apply,
                    "missing-reply" => !reply,
                    _ => true // Даже обе сверки пропускают смену после последнего чтения.
                };
                if (state is not null)
                {
                    string outcome = !allowed ? "revoked" : shift == "none" ? "written" : "stale";
                    allowed = outcome == "written";
                    state = state with { A = state.A + (allowed ? 1 : 0) };
                    Assert.Equal(state with { Outcome = outcome }, marker.Result);
                    if (marker.Result?.Outcome == "revoked") revoked++;
                    if (marker.Result?.Outcome == "stale") stale++;
                    var retry = state with { Outcome = allowed ? "duplicate" : outcome };
                    Assert.Equal(retry, await CallMarkerAsync(client, marker.Issue));
                    Assert.Equal(retry, await CallMarkerAsync(client, marker.Issue with { Op = "apply" }));
                    Assert.Equal(state, await CallMarkerAsync(client, new { op = "state" }));
                }
                Assert.True(observer.CurrentAtReceipt);
                Assert.Equal(1, marker.Calls);
                Assert.Equal((reply ? 1 : 0) + (apply ? 1 : 0), marker.Reads);
                Assert.True(marker.Writes == (allowed ? 1 : 0),
                    $"{phase}/{shift}, reply={reply}, apply={apply}, writes={marker.Writes}");
                Assert.Equal(6, observer.Attempts);
                Assert.Equal(0, observer.Rebuilds);
                Assert.Equal(2, observer.Observations);
                Assert.Equal(2, observer.BodiesChecked);
                AssertFrameRequests(requests, frames, true, true, true, true, true,
                    allowed ? "marker accepted" : "marker rejected");
            }
            if (state is not null)
            {
                Assert.Equal((68, 36, 24), (operation, revoked, stale));
                Assert.Equal(8, state.A);
                await CheckRetriesAsync(client, state, operation);
            }
        }, owner ? "--observe-4-11" : "--observe-4-7");

    private static async Task CheckRetriesAsync(McpClient client, MarkerState state, int operation)
    {
        var stamp = JsonNode.Parse(await client.CallToolAsync("stamp", new()))!;
        var first = new MarkerCommand(state.Epoch, ++operation, stamp);
        var next = first with { Operation = ++operation };
        var issued = state with { Outcome = "issued" };
        var invalid = state with { Outcome = "invalid" };
        Assert.Equal(issued, await CallMarkerAsync(client, first));
        Assert.Equal(issued, await CallMarkerAsync(client, next));
        Assert.Equal(issued, await CallMarkerAsync(client, next));
        Assert.Equal(invalid, await CallMarkerAsync(client, first));
        Assert.Equal(invalid, await CallMarkerAsync(client, first with { Op = "apply" }));
        Assert.Equal(invalid, await CallMarkerAsync(client, next with { Op = "other" }));
        Assert.Equal(invalid, await CallMarkerAsync(client, next with { Operation = operation + 1, Epoch = "other" }));
        Assert.Equal(invalid, await CallMarkerAsync(client, next with { Operation = operation + 1, Action = "other" }));
        var apply = next with { Op = "apply" };
        Assert.Equal(invalid, await CallMarkerAsync(client, apply with { Epoch = "other" }));
        Assert.Equal(invalid, await CallMarkerAsync(client, apply with { Action = "other" }));
        var changed = stamp.DeepClone().AsObject();
        changed["session"] = "other";
        Assert.Equal(invalid, await CallMarkerAsync(client, apply with { Stamp = changed }));
        Assert.Equal(invalid, await CallMarkerAsync(client, next with { Operation = operation + 1, Stamp = changed }));
        changed = stamp.DeepClone().AsObject();
        changed.Remove("owner");
        Assert.Equal(invalid, await CallMarkerAsync(client, next with { Operation = operation + 1, Stamp = changed }));
        _ = await CallMarkerAsync(client, apply); // Ответ потерян. Повторяем выдачу с исходным номером.
        var duplicate = state with { Outcome = "duplicate", A = state.A + 1 };
        Assert.Equal(duplicate, await CallMarkerAsync(client, next));
        for (int i = 0; i < 8; i++) Assert.Equal(duplicate, await CallMarkerAsync(client, apply));
        Assert.Equal(duplicate with { Outcome = "state" }, await CallMarkerAsync(client, new { op = "state" }));
    }
#endif

    private enum WindowPolicy { Streams, Owner, Recheck }

    private sealed class WindowTrial(McpClient client, string scenario, WindowPolicy policy)
    {
        private readonly string mode = scenario is "cancel" or "retry-403" ? "race" : scenario;
        private sealed record Stamp(string Session, string Window, int Generation, bool Valid, int? Owner);
        private Stamp _start = null!;
        private Stamp? _confirmed;
        public int Observations { get; private set; }
        public int BodiesChecked { get; private set; }
        public bool Refused { get; private set; }
        public bool Rebuild { get; init; }
        public string Scenario => scenario;
        public int Rebuilds { get; set; }
        public CancellationTokenSource? CancelOnRefusal { get; init; }
        public int Attempts { get; set; }
#if WINDOW_MARKER
        public MarkerTool? Marker { get; set; }
        private Stamp? _afterAction;
        private Task<MarkerState> SendMarkerAsync(MarkerCommand command, CancellationToken token) =>
            CallMarkerAsync(client, command, token);

        public sealed class MarkerTool(WindowTrial trial, string phase, string shift, bool reply, bool apply,
            MarkerState? before, int operation) : ITool
        {
            public ToolDefinition Definition { get; } = new()
            {
                Name = "commit_marker", Description = "Mark the synthetic window.",
                ParametersJsonSchema = """{"type":"object","properties":{"target":{"type":"string"}},"required":["target"]}"""
            };
            public int Calls { get; private set; }
            public int Writes { get; private set; }
            public int Reads { get; private set; }
            public MarkerCommand Issue { get; private set; } = null!;
            public MarkerState? Result { get; private set; }
            private Stamp _bound = null!;
            private int _fragments;
            private bool _complete, _allowed = true;

            private async Task ChangeAsync(CancellationToken token)
            {
                Assert.Equal(phase is "wait" or "split" ? 0 : 1, Calls);
                Assert.Equal(phase == "wait" ? 0 : 1, _fragments);
                Assert.Equal((reply && _complete ? 1 : 0) + (apply && phase == "tail" ? 1 : 0), Reads);
                Assert.Equal(0, Writes);
                if (shift == "leave") await trial.SwitchAsync(true, token);
                else await trial.MoveAsync(shift, token);
            }

            public async Task<string> ProposeAsync(JsonNode body, CancellationToken token)
            {
                Assert.True(trial.CurrentAtReceipt);
                Assert.True(HasFrame(body["messages"]!.AsArray()));
                Assert.Single(body["tools"]!.AsArray(), t => (string?)t!["function"]!["name"] == Definition.Name);
                _bound = trial._start;
                if (before is not null)
                {
                    Issue = new(before.Epoch, operation, JsonSerializer.SerializeToNode(_bound, JsonSerializerOptions.Web)!);
                    Assert.Equal(before with { Outcome = "issued" }, await trial.SendMarkerAsync(Issue, token));
                }
                if (phase == "wait") await ChangeAsync(token);
                Assert.Equal(0, Calls);
                return phase == "split"
                    ? """data: {"choices":[{"delta":{"tool_calls":[{"index":0,"id":"apply","function":{"name":"commit_marker","arguments":"{\"target\":"}}]}}]}"""
                      + "\n\n" + """data: {"choices":[{"delta":{"tool_calls":[{"index":0,"function":{"arguments":"\"A\"}"}}]}}]}"""
                    : """data: {"choices":[{"delta":{"tool_calls":[{"index":0,"id":"apply","function":{"name":"commit_marker","arguments":"{\"target\":\"A\"}"}}]}}]}""";
            }

            // AgentLoop уже получил этот фрагмент, следующий ещё не запрошен.
            public async Task ConsumedAsync(LlmChunk chunk, CancellationToken token)
            {
                if (chunk.Kind != LlmChunkKind.ToolCallArguments) return;
                _fragments++;
                if (phase == "split")
                {
                    Assert.Equal(_fragments == 1 ? "{\"target\":" : "\"A\"}", chunk.ArgumentsDelta);
                    if (_fragments == 1) await ChangeAsync(token);
                }
                Assert.Equal(0, Calls);
                Assert.Equal(0, Writes);
            }

            private bool Matches(Stamp now) => _bound.Valid && _bound.Owner >= 0 && _bound == now;

            private async Task<bool> CurrentAsync(string missing, CancellationToken token)
            {
                Assert.Equal(missing == "missing-apply" ? 1 : 0, Calls);
                var now = await trial.ReadAsync("marker", token, phase == missing);
                Reads++;
                if (phase == missing) Assert.Null(now.Owner);
                // Новая сессия должна отменить допуск даже при совпадении всех счётчиков.
                if (now.Session != _bound.Session) Assert.False(Matches(_bound with { Session = now.Session }));
                return Matches(now);
            }

            public async Task CompleteAsync(CancellationToken token)
            {
                Assert.Equal(phase == "split" ? 2 : 1, _fragments);
                Assert.Equal(0, Calls);
                if (reply) _allowed = await CurrentAsync("missing-reply", token);
                _complete = true;
            }

            public async Task<string> ExecuteAsync(string argumentsJson, ToolContext context, CancellationToken token)
            {
                Calls++;
                Assert.True(_complete);
                Assert.Equal("A", (string?)JsonNode.Parse(argumentsJson)!["target"]);
                if (phase == "apply") await ChangeAsync(token);
                if (apply) _allowed &= await CurrentAsync("missing-apply", token);
                if (phase == "tail") await ChangeAsync(token);
                if (before is not null)
                {
                    Result = await trial.SendMarkerAsync(Issue with { Op = _allowed ? "apply" : "revoke" }, token);
                    Writes = (Result.A - before.A)!.Value;
                    _allowed = Result.Outcome == "written";
                }
                else if (_allowed) Writes++;

                var actual = await trial.ReadAsync("written", token);
                int changes = shift switch { "none" => 0, "leave" => 1, _ => 2 };
                Assert.Equal(shift == "gap", actual.Session != _bound.Session);
                Assert.Equal(_bound with
                {
                    Window = shift == "leave" ? "B" : "A", Owner = _bound.Owner + changes,
                    Session = actual.Session, Generation = shift switch
                    {
                        "gap" => 0, "leave" or "aba" => _bound.Generation + changes, _ => _bound.Generation
                    }
                }, actual);
                if (shift == "leave") await trial.SwitchAsync(true, token, back: true);
                trial._afterAction = shift == "leave" ? trial._switched : actual;
                return _allowed ? "marker accepted" : "marker rejected";
            }
        }
#endif
#if CU49 || WINDOW_MARKER
        public (bool Direct, bool ExtraRead, string Url)? SendTrial { get; init; }
        private Stamp? _switched;
        public bool? CurrentAtReceipt { get; private set; }
#endif

        private async Task<Stamp> ReadAsync(string missing, CancellationToken token, bool omitOwner = false)
        {
            var data = JsonNode.Parse(await client.CallToolAsync("stamp", new(), token))!.AsObject();
            if (omitOwner || Observations == 1 && (mode == missing || mode == "missing-all")) Assert.True(data.Remove("owner"));
            return data.Deserialize<Stamp>(JsonSerializerOptions.Web)!;
        }

        private async Task<Stamp> MoveAsync(string scenario, CancellationToken token)
        {
            string to = scenario switch { "stable" => "AA", "burst" => "BABABABA", _ => "BA" };
            var json = await client.CallToolAsync("trial", new() { ["mode"] = scenario, ["to"] = to }, token);
            var result = JsonNode.Parse(json)!;
            Assert.Equal(to, (string?)result["actual"]);
            var stamp = result["confirmed"].Deserialize<Stamp>(JsonSerializerOptions.Web)!;
            string events = scenario is "aba" or "burst" ? to : "";
            Assert.Equal(events, (string?)result["events"]);
            Assert.Equal(scenario == "silent" ? "BA" : events, (string?)result["focus"]);
            var raw = _start with { Owner = _start.Owner + (scenario == "stable" ? 0 : to.Length) };
            Assert.Equal(raw.Owner, (int?)result["raw"]!["owner"]);
            Assert.Equal(raw, result["raw"].Deserialize<Stamp>(JsonSerializerOptions.Web));
            Assert.Equal(raw with { Generation = raw.Generation + events.Length,
                Valid = scenario is not ("gap" or "silent") }, stamp);
            return stamp;
        }

        public async Task BeginAsync(CancellationToken token)
        {
            Observations++;
            _confirmed = null;
            var next = await ReadAsync("missing-start", token);
#if CU49 || WINDOW_MARKER
            if (Observations == 2 && SendTrial is { } trial)
            {
                int changes = mode == "unchanged" ? 0 : 2;
                var expected = _start with { Owner = _start.Owner + changes,
                    Generation = _start.Generation + (trial.Direct ? changes : 0) };
#if WINDOW_MARKER
                if (Marker is not null) expected = Assert.IsType<Stamp>(_afterAction);
#endif
                Assert.Equal(expected, next);
            }
#endif
            if (Observations == 2 && mode is "both" or "late" or "race" or "after-http")
                Assert.Equal(_start with { Owner = _start.Owner + 2 }, next);
            if (Observations == 2 && mode is "gap" or "silent")
            {
                Assert.NotEqual(_start.Session, next.Session);
                Assert.Equal(0, next.Generation);
                Assert.Equal(_start.Owner + 2, next.Owner);
            }
            _start = next;
            Assert.True(_start.Valid && _start.Window == "A");
            Assert.False(await CurrentAsync(token));
        }

        public async Task ConfirmAsync(CancellationToken token)
        {
            var confirmed = Observations == 1 && mode is "stable" or "aba" or "burst" or "gap" or "silent" or "both"
                ? await MoveAsync(mode, token) : await ReadAsync("missing", token);
            if (Observations == 1 && mode == "late") await MoveAsync("both", token);
            _confirmed = confirmed;
        }

        private bool Matches(Stamp stamp) =>
            policy == WindowPolicy.Streams ? _start == (stamp with { Owner = _start.Owner }) :
                _start.Owner >= 0 && _start == stamp;

        public async Task<bool> CurrentAsync(CancellationToken token) =>
            _confirmed is { } current && Matches(current) &&
            (policy != WindowPolicy.Recheck || Matches(await ReadAsync("missing-recheck", token)));

        public async Task<bool> AcceptBodyAsync(CancellationToken token)
        {
            BodiesChecked++;
            if (Observations == 1 && mode == "race") await MoveAsync("both", token);
            if (policy == WindowPolicy.Recheck)
            {
#if CU49 || WINDOW_MARKER
                var send = Observations == 1 ? SendTrial : null;
                if (send is { } before && mode == "before-read") await SwitchAsync(before.Direct, token);
#endif
                var latest = await ReadAsync("missing-http", token);
#if CU49 || WINDOW_MARKER
                if (send is { } trial && Matches(latest))
                {
                    if (mode == "between") await SwitchAsync(trial.Direct, token);
                    if (trial.ExtraRead) latest = await ReadAsync("extra", token);
                    if (mode == "after-read") await SwitchAsync(trial.Direct, token);
                }
#endif
                if (!Matches(latest))
                {
                    Refused = true;
                    return false;
                }
            }
            // Negative control: even the final read cannot cover a change after that read.
            if (Observations == 1 && mode == "after-http") await MoveAsync("both", token);
            return true;
        }

#if CU49 || WINDOW_MARKER
        private async Task SwitchAsync(bool direct, CancellationToken token, bool back = false)
        {
            if (!direct)
            {
                _switched = await MoveAsync("both", token);
                return;
            }
            string to = back ? "A" : "B";
            var json = await client.CallToolAsync("trial", new() { ["mode"] = back ? "return" : "leave", ["to"] = to }, token);
            var result = JsonNode.Parse(json)!;
            Assert.Equal(to, (string?)result["actual"]);
            Assert.Equal(to, (string?)result["events"]);
            Assert.Equal(to, (string?)result["focus"]);
            int steps = back ? 2 : 1;
            _switched = result["confirmed"].Deserialize<Stamp>(JsonSerializerOptions.Web);
            Assert.Equal(_start with { Window = to, Owner = _start.Owner + steps, Generation = _start.Generation + steps },
                _switched);
        }

        public async Task<JsonNode> DeliverAsync(HttpContent content, bool direct, string url, CancellationToken token)
        {
            Assert.Null(CurrentAtReceipt);
            Assert.Equal(1, Observations);
            Assert.Equal(1, BodiesChecked);
            Assert.Equal(Refused ? 3 : 2, Attempts);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            var ct = timeout.Token;
            var expected = await content.ReadAsByteArrayAsync(ct);
            var received = new byte[expected.Length];
            using var listener = new HttpListener();
            listener.Prefixes.Add(url);
            listener.Start();
            using var stop = ct.Register(listener.Stop);

            async Task ReceiveAsync()
            {
                var incoming = await listener.GetContextAsync();
                using var response = incoming.Response;
                var request = incoming.Request;
                Assert.True(IPAddress.IsLoopback(request.RemoteEndPoint.Address));
                Assert.Equal("POST", request.HttpMethod);
                Assert.Null(request.Headers["Authorization"]);
                Assert.Equal(received.Length, request.ContentLength64);
                await request.InputStream.ReadExactlyAsync(received, ct);
                Assert.True(expected.AsSpan().SequenceEqual(received));
                var actual = await ReadAsync("receipt", ct);
                Assert.Equal(_switched ?? _start, actual);
                CurrentAtReceipt = Matches(actual);
                response.StatusCode = 204;
            }

            async Task PostAsync()
            {
                using var transport = new HttpClient(new SocketsHttpHandler
                {
                    UseProxy = false, AllowAutoRedirect = false,
                    ConnectCallback = async (context, cancel) =>
                    {
                        if (mode == "connect")
                        {
                            Assert.Null(_switched);
                            await SwitchAsync(direct, ct);
                        }
                        Assert.Equal(mode is not ("unchanged" or "wait-receipt"), _switched is not null);
                        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                        try
                        {
                            await socket.ConnectAsync(IPAddress.Loopback, context.DnsEndPoint.Port, cancel);
                            return new NetworkStream(socket, ownsSocket: true);
                        }
                        catch { socket.Dispose(); throw; }
                    }
                });
                using var body = new ByteArrayContent(expected);
                using var response = await transport.PostAsync(url, body, ct);
                Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
            }

            // Только сотрудничающий владелец может отложить смену до подтверждения приёма.
            var receipt = ReceiveAsync();
            async Task WaitThenSwitchAsync()
            {
                await receipt;
                await SwitchAsync(direct, ct);
            }
            var waiting = mode == "wait-receipt" ? WaitThenSwitchAsync() : Task.CompletedTask;
            if (mode == "wait-receipt") Assert.False(waiting.IsCompleted);
            await Task.WhenAll(receipt, waiting, PostAsync());
            if (direct && mode != "unchanged") await SwitchAsync(true, ct, back: true);
            return JsonNode.Parse(received)!;
        }
#endif
    }

    private sealed class FrameTrial(bool temporary, bool next, bool ordinary, FrameChange change, WindowTrial? window = null)
    {
        public WindowTrial? Window { get; } = window;
        public Dictionary<string, ChatAttachment> Files { get; } = [];
        private (int Turn, string Window, int Revision, int Generation) _now = (1, "A", 1, 0), _observed;
        private ChatAttachment? _pending;

        public ILlmClient Wrap(ILlmClient client) => temporary ? new FrameClient(this, client) : client;

        public void Begin() => _observed = _now;

        public void BeforeSend()
        {
            if (_now.Turn == 1 && change == FrameChange.Late) _now.Revision++;
        }

        // Один синтетический снимок на вызов. Обычные вложения не трогаем.
        public void Capture(ToolContext context, ChatAttachment file, byte[] bytes)
        {
            Files.Add(Convert.ToBase64String(bytes), file);
            if (temporary)
            {
                Assert.True(context.StagedImages.Remove(file));
                _pending = file;
            }
            if (_now.Turn != 1) return;
            switch (change)
            {
                case FrameChange.Window: _now.Window = "B"; break;
                case FrameChange.Revision: _now.Revision++; break;
                case FrameChange.Turn: _now.Turn++; break;
                case FrameChange.Return:
                    _now.Window = "B";
                    _now.Generation++;
                    _now.Window = "A";
                    _now.Generation++;
                    break;
            }
        }

        private sealed class FrameClient(FrameTrial trial, ILlmClient client) : ILlmClient
        {
            public async IAsyncEnumerable<LlmChunk> StreamAsync(LlmRequest request,
                [EnumeratorCancellation] CancellationToken cancellationToken = default)
            {
                var original = request;
                var file = trial._pending;
                trial._pending = null;
                if (file is not null && request.AllowImages && trial._observed == trial._now &&
                    request.Messages[^1].Role == ChatRole.Tool &&
                    (trial.Window is null || await trial.Window.CurrentAsync(cancellationToken)))
                {
                    var frame = new ChatMessage { Role = ChatRole.User, Content = FrameLabel, Attachments = [file] };
                    request = request with { Messages = [.. request.Messages, frame] };
                }
                bool rebuild = false;
                await using (var chunks = client.StreamAsync(request, cancellationToken).GetAsyncEnumerator(cancellationToken))
                {
                    bool more;
                    try { more = await chunks.MoveNextAsync(); }
                    catch (FrameRevoked) when (!ReferenceEquals(request, original))
                    {
                        rebuild = true;
                        more = false;
                    }
                    while (more)
                    {
                        yield return chunks.Current;
#if WINDOW_MARKER
                        if (trial.Window is { Attempts: 2, Marker: { } marker })
                            await marker.ConsumedAsync(chunks.Current, cancellationToken);
#endif
                        more = await chunks.MoveNextAsync();
                    }
                }
#if WINDOW_MARKER
                if (trial.Window is { Attempts: 2, Marker: { } action }) await action.CompleteAsync(cancellationToken);
#endif
                if (!rebuild) yield break;
                trial.Window!.CancelOnRefusal?.Cancel();
                cancellationToken.ThrowIfCancellationRequested();
                trial.Window.Rebuilds++;
                await foreach (var chunk in client.StreamAsync(original, cancellationToken)) yield return chunk;
            }
        }

        public async Task RunAsync(AgentSupervisor supervisor, AgentId id, FileAgentStore agents,
            ServerEndpoint endpoint, FakeHttpMcpServer server, ImageModel model)
        {
            if (ordinary)
            {
                var bytes = Convert.FromBase64String(OrdinaryPng);
                Files[OrdinaryPng] = new ChatAttachment
                {
                    Path = agents.SaveUpload(id.Value, "ordinary.png", bytes), Mime = "image/png", SizeBytes = bytes.Length,
                };
            }
            supervisor.Send(id, "Снимки", wake: false, attachments: ordinary ? [Files[OrdinaryPng]] : null);
            var stop = Window?.CancelOnRefusal;
            var first = await supervisor.RunTurnAsync(id, stop?.Token ?? default);
            Assert.Equal(stop is not null, first.Canceled);
            if (Window is { Rebuild: false, Refused: true } || Window?.Scenario is "forbidden" or "retry-403")
                Assert.Contains("HTTP 403: stale frame", first.Error);
            else if (Window?.Scenario == "disconnect") Assert.Contains("test disconnect", first.Error);
            else
            {
                Assert.Null(first.Error);
                if (stop is null) Assert.Equal("Готово", first.FinalText);
            }
            int count = stop is null ? 2 : 1;
#if WINDOW_MARKER
            if (Window?.Marker is not null) count++;
#endif
            Assert.Equal(count, model.Requests.Count);
            if (stop is not null) Assert.Equal(2, Window!.Attempts);
            Assert.Null(_pending);
            AssertHistory(agents.LoadHistory(id.Value), finished: false);
            _now = (2, "A", 1, _now.Generation);
            endpoint.Vision = next;
            supervisor.Send(id, "Дальше", wake: false);
            var second = await supervisor.RunTurnAsync(id);
            Assert.False(second.Canceled);
            Assert.Null(second.Error);
            Assert.Equal(count + 1, model.Requests.Count);
            Assert.Equal(1, server.ToolCalls);
            if (stop is not null) return;
            _now.Turn = 3;
            endpoint.Vision = true;
            server.Images = [Pngs[1]];
            supervisor.Send(id, "Обнови", wake: false);
            Assert.Null((await supervisor.RunTurnAsync(id)).Error);
            Assert.Null(_pending);
            Assert.Equal(ordinary ? 3 : 2, Files.Count);
            AssertHistory(agents.LoadHistory(id.Value), finished: true);
            foreach (var (png, file) in Files)
            {
                Assert.False(Path.IsPathRooted(file.Path));
                Assert.Equal(Convert.FromBase64String(png).LongLength, file.SizeBytes);
                Assert.Equal(png, Convert.ToBase64String(agents.ReadDataFile(file.Path)!));
            }
        }

        private void AssertHistory(IReadOnlyList<ChatMessage> history, bool finished)
        {
#if WINDOW_MARKER
            if (Window?.Marker is { } marker)
            {
                var result = Assert.Single(history, m => m.Role == ChatRole.Tool && m.ToolCallId == "apply");
                var proposal = Assert.Single(history.Where(m => m.Role == ChatRole.Assistant)
                    .SelectMany(m => m.ToolCalls), c => c.Id == result.ToolCallId);
                Assert.Equal(marker.Definition.Name, proposal.Name);
                Assert.Equal("A", (string?)JsonNode.Parse(proposal.ArgumentsJson)!["target"]);
                Assert.Equal(marker.Writes == 1 ? "marker accepted" : "marker rejected", result.Content);
            }
#endif
            var users = history.Where(m => m.Role == ChatRole.User).ToArray();
            var expected = ExpectedUsers(finished ? 4 : 1, ordinary, !temporary, finished && !temporary, "[изображения из load_image]");
            Assert.Equal(expected.Count, users.Length);
            for (int i = 0; i < users.Length; i++)
            {
                var (text, png) = expected[i];
                Assert.EndsWith(text, users[i].Content);
                Assert.Equal(png is null ? null : Files[png].Path, users[i].Attachments?.SingleOrDefault()?.Path);
            }
            Assert.DoesNotContain(history, m => m.Role != ChatRole.User && m.Attachments is { Count: > 0 });
        }
    }

    private sealed class ImageTool(McpClient client, McpToolInfo tool, string root, bool stage, FrameTrial? frames) : ITool
    {
        public ToolDefinition Definition { get; } = new() { Name = "fake_" + tool.Name, Description = tool.Description };

        public async Task<string> ExecuteAsync(string argumentsJson, ToolContext context, CancellationToken cancellationToken)
        {
            var args = JsonNode.Parse(argumentsJson)!.AsObject();
            if (frames?.Window is { } window) await window.BeginAsync(cancellationToken);
            frames?.Begin();
            frames?.BeforeSend();
            var text = stage
                ? await client.CallToolAsync(tool.Name, args, result => StagePngs(result, context), cancellationToken)
                : await client.CallToolAsync(tool.Name, args, cancellationToken);
            if (frames?.Window is { } observer) await observer.ConfirmAsync(cancellationToken);
            return text;
        }

        // Только для ответа тестового сервера. Декодируем всю пару до первого StageImage.
        private string StagePngs(JsonObject result, ToolContext context)
        {
            var content = result["content"]!.AsArray();
            byte[][] images;
            try
            {
                images = content.Where(b => (string?)b!["type"] == "image" && (string?)b["mimeType"] == "image/png")
                    .Select(b => Convert.FromBase64String(b!["data"]!.GetValue<string>())).ToArray();
            }
            catch (FormatException) { return "Error: повреждён base64 изображения"; }
            if (images.Any(bytes => bytes.Length == 0)) return "Error: пустые данные изображения";

            foreach (var bytes in images)
            {
                var path = Path.Combine(root, $"{Guid.NewGuid():N}.png");
                File.WriteAllBytes(path, bytes);
                var file = context.StageImage!(path) ?? throw new IOException("StageImage");
                frames?.Capture(context, file, bytes);
            }
            return content[0]!["text"]!.GetValue<string>();
        }
    }

    private static bool HasFrame(JsonArray messages) =>
        messages.Count >= 2 && (string?)messages[^2]!["role"] == "tool" &&
        (string?)messages[^1]!["role"] == "user" &&
        messages[^1]!["content"] is JsonArray { Count: 2 } parts &&
        (string?)parts[0]!["text"] == FrameLabel &&
        (string?)parts[1]!["type"] == "image_url";

    private sealed class FrameRevoked : Exception;

    private sealed class FrameGate(ImageModel model, WindowTrial window) : DelegatingHandler(model)
    {
        private JsonNode? _expected;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            window.Attempts++;
            var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!;
            var messages = body["messages"]!.AsArray();
            if (_expected is not null)
            {
                Assert.Equal(3, window.Attempts);
                Assert.True(JsonNode.DeepEquals(_expected, body), "При пересборке изменилось что-то кроме снимка");
                _expected = null;
            }
            if (HasFrame(messages) && !await window.AcceptBodyAsync(ct))
            {
                Assert.Equal(2, window.Attempts);
                Assert.True(JsonNode.DeepEquals(messages[^1], JsonSerializer.SerializeToNode(new
                {
                    role = "user",
                    content = new object[] { new { type = "text", text = FrameLabel },
                        new { type = "image_url", image_url = new { url = "data:image/png;base64," + Pngs[0] } } }
                })));
                messages.RemoveAt(messages.Count - 1);
                if (window.CancelOnRefusal is null) _expected = body;
                throw new FrameRevoked();
            }
            return await base.SendAsync(request, ct);
        }
    }

    private sealed class ImageModel(bool failNext, ImageCase? scenario, bool refresh, WindowTrial? window) : HttpMessageHandler
    {
        public List<JsonArray> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct));
#if CU49 || WINDOW_MARKER
            if (Requests.Count == 1 && window?.SendTrial is { } trial)
                body = await window.DeliverAsync(request.Content, trial.Direct, trial.Url, ct);
#endif
            Requests.Add(body!["messages"]!.AsArray());
            if (Requests.Count == 2 && window?.Scenario == "disconnect") throw new HttpRequestException("test disconnect");
            if (window is not null && (window.Rebuild ? Requests.Count == 2 && window.Scenario is "forbidden" or "retry-403"
                : HasFrame(Requests[^1]) && !await window.AcceptBodyAsync(ct)))
                return new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("stale frame") };
            const string fail = """data: {"choices":[{"delta":{"tool_calls":[{"index":0,"id":"b","function":{"name":"fake_fail","arguments":"{\"message\":\"boom\"}"}}]}}]}""";
            int refreshAt = 4;
#if WINDOW_MARKER
            if (window?.Marker is not null) refreshAt++;
#endif
            var reply = Requests.Count switch
            {
#if WINDOW_MARKER
                2 when window?.Marker is { } marker => await marker.ProposeAsync(body!, ct) + "\n",
#endif
                1 when scenario == ImageCase.Error => fail,
                1 when scenario == ImageCase.Selection => """data: {"choices":[{"delta":{"tool_calls":[{"index":0,"id":"a","function":{"name":"fake_echo","arguments":"{\"text\":\"shot\",\"_shoggoth_select\":{\"array\":\"buttons\",\"fields\":[\"id\"]}}"}}]}}]}""",
                1 => """data: {"choices":[{"delta":{"tool_calls":[{"index":0,"id":"a","function":{"name":"fake_echo","arguments":"{\"text\":\"shot\"}"}}]}}]}""",
                3 when failNext => fail,
                _ when refresh && Requests.Count == refreshAt => """data: {"choices":[{"delta":{"tool_calls":[{"index":0,"id":"b","function":{"name":"fake_echo","arguments":"{\"text\":\"shot\"}"}}]}}]}""",
                _ => """data: {"choices":[{"delta":{"content":"Готово"}}]}""",
            };
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(reply + "\ndata: [DONE]", Encoding.UTF8, "text/event-stream"),
            };
        }
    }

    private static int FindFreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    /// <summary>Фейк MCP-сервер (HttpListener): режимы normal | sse | hang | error500.</summary>
    private sealed class FakeHttpMcpServer
    {
        private readonly HttpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private Task? _loop;

        public int Port { get; }

        public string Mode { get; set; } = "normal";
        public string[] Images { get; set; } = [];
        public ImageCase? Scenario { get; set; }
        public JsonObject? LastArguments { get; private set; }
        public JsonObject? LastResult { get; private set; }
        public int ToolCalls;

        /// <summary>Сколько запросов пришли с заголовком Mcp-Session-Id (реплей сессии).</summary>
        public int SessionHeaderSeen { get; private set; }

        public FakeHttpMcpServer(int port)
        {
            Port = port;
            _listener = new HttpListener();
            _listener.Prefixes.Add($"http://localhost:{port}/");
        }

        public Task StartAsync()
        {
            _listener.Start();
            _loop = Task.Run(RunAsync);
            return Task.CompletedTask;
        }

        public async Task StopAsync()
        {
            _cts.Cancel();
            try
            {
                _listener.Stop();
            }
            catch (Exception)
            {
                // уже остановлен
            }

            if (_loop is not null)
            {
                await _loop;
            }

            _listener.Close();
            _cts.Dispose();
        }

        private async Task RunAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                HttpListenerContext context;
                try
                {
                    context = await _listener.GetContextAsync();
                }
                catch (Exception)
                {
                    break; // listener остановлен
                }

                _ = Task.Run(() => Handle(context));
            }
        }

        private void Handle(HttpListenerContext context)
        {
            try
            {
                var body = new StreamReader(context.Request.InputStream, Encoding.UTF8).ReadToEnd();
                var request = JsonNode.Parse(body) as JsonObject;
                var method = request?["method"]?.GetValue<string>();
                var id = request?["id"]?.DeepClone();

                if (context.Request.Headers["Mcp-Session-Id"] is not null)
                {
                    SessionHeaderSeen++;
                }

                if (Mode == "hang")
                {
                    Thread.Sleep(TimeSpan.FromSeconds(30)); // клиент отвалится по таймауту
                    return;
                }

                if (Mode == "error500")
                {
                    context.Response.StatusCode = 500;
                    context.Response.OutputStream.Write(Encoding.UTF8.GetBytes("internal boom"));
                    context.Response.Close();
                    return;
                }

                if (method == "initialize")
                {
                    context.Response.Headers["Mcp-Session-Id"] = "test-session-123";
                    WriteJson(context, Response(id, new JsonObject
                    {
                        ["protocolVersion"] = "2024-11-05",
                        ["capabilities"] = new JsonObject(),
                        ["serverInfo"] = new JsonObject { ["name"] = "fake-http-test", ["version"] = "0.1" },
                    }));
                    return;
                }

                if (method is null)
                {
                    // Уведомление: 202 + пустое тело (клиент НЕ парсит — урок QP №6).
                    context.Response.StatusCode = 202;
                    context.Response.Close();
                    return;
                }

                if (method == "tools/list")
                {
                    var result = new JsonObject { ["tools"] = Tools() };
                    if (Mode == "sse")
                    {
                        context.Response.ContentType = "text/event-stream";
                        var sse = $"event: message\ndata: {Response(id, result).ToJsonString()}\n\n";
                        context.Response.OutputStream.Write(Encoding.UTF8.GetBytes(sse));
                        context.Response.Close();
                        return;
                    }

                    WriteJson(context, Response(id, result));
                    return;
                }

                if (method == "tools/call")
                {
                    Interlocked.Increment(ref ToolCalls);
                    var name = request!["params"]?["name"]?.GetValue<string>();
                    var arguments = request["params"]?["arguments"] as JsonObject;
                    LastArguments = arguments;
                    var text = name switch
                    {
                        "echo" => $"echo: {arguments?["text"]?.GetValue<string>() ?? ""}",
                        "add" => $"sum: {(arguments?["a"]?.GetValue<int>() ?? 0) + (arguments?["b"]?.GetValue<int>() ?? 0)}",
                        "fail" => $"fail: {arguments?["message"]?.GetValue<string>() ?? ""}",
                        _ => $"unknown tool: {name}",
                    };
                    var content = new JsonArray();
                    if (Scenario != ImageCase.Structured)
                        content.Add(new JsonObject { ["type"] = "text", ["text"] = text });
                    foreach (var data in Images)
                        content.Add(new JsonObject { ["type"] = "image", ["mimeType"] = "image/png", ["data"] = data });
                    var result = new JsonObject
                    {
                        ["content"] = content,
                        ["isError"] = name == "fail",
                    };
                    if (Scenario is not null && name == "echo") result["structuredContent"] = JsonNode.Parse(Buttons);
                    LastResult = result;
                    WriteJson(context, Response(id, result));
                    return;
                }

                WriteJson(context, new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = id,
                    ["error"] = new JsonObject { ["code"] = -32601, ["message"] = $"Method not found: {method}" },
                });
            }
            catch (Exception)
            {
                try
                {
                    context.Response.StatusCode = 500;
                    context.Response.Close();
                }
                catch (Exception)
                {
                    // соединение уже закрыто клиентом (таймаут)
                }
            }
        }

        private static JsonArray Tools() =>
        [
            new JsonObject { ["name"] = "echo", ["description"] = "Echo",
                ["inputSchema"] = JsonNode.Parse("""{"type":"object","properties":{"text":{"type":"string"}}}""") },
            new JsonObject { ["name"] = "add", ["description"] = "Sum", ["inputSchema"] = new JsonObject { ["type"] = "object" } },
            new JsonObject { ["name"] = "fail", ["description"] = "Fail", ["inputSchema"] = new JsonObject { ["type"] = "object" } },
        ];

        private static JsonObject Response(JsonNode? id, JsonObject result) => new()
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["result"] = result,
        };

        private static void WriteJson(HttpListenerContext context, JsonObject obj)
        {
            context.Response.ContentType = "application/json";
            context.Response.OutputStream.Write(Encoding.UTF8.GetBytes(obj.ToJsonString()));
            context.Response.Close();
        }
    }
}

/// <summary>
/// Тесты MCP-клиента по stdio: герметичный C# тест-сервер
/// (tests/Shoggoth.Mcp.TestServer, dll в выходных тестах через ProjectReference).
/// Покрывает грабли QP: skip-уведомления и матчинг по id, stderr-pump (дедлок),
/// таймаут с диагностикой, kill-дерево (сироты), событие выхода процесса.
/// </summary>
public class McpClientStdioTests
{
    private static string TestServerDll =>
        Path.Combine(AppContext.BaseDirectory, "Shoggoth.Mcp.TestServer.dll");

    private static McpServerConfig Config(string mode) => new()
    {
        Name = "test-" + mode.Replace('-', '_'),
        Transport = "stdio",
        Command = "dotnet",
        Args = [TestServerDll, "--mode", mode],
    };

    [Fact]
    public async Task Stdio_WellBehaved_ConnectsAndCalls()
    {
        await using var client = new McpClient(Config("notify"), new McpOptions());
        await client.InitializeAsync();

        Assert.True(client.IsConnected);
        Assert.Equal("shoggoth-mcp-test", client.ServerInfo?.Name);
        Assert.Equal(3, client.Tools.Count);

        // Сервер шлёт уведомление перед КАЖДЫМ ответом — клиент обязан его
        // пропустить и сматчить ответ по id (графля QP: read-цикл отбрасывает всё
        // до совпадения по id).
        var echo = await client.CallToolAsync("echo", new JsonObject { ["text"] = "hi" });
        Assert.Equal("echo: hi", echo);

        // Строгий тип аргументов: серверу нужны числа —GetValue<int> уронил бы
        // стрингифицированный аргумент.
        var sum = await client.CallToolAsync("add", new JsonObject { ["a"] = 2, ["b"] = 3 });
        Assert.Equal("sum: 5", sum);

        var fail = await client.CallToolAsync("fail", new JsonObject { ["message"] = "boom" });
        Assert.Equal("Error: fail: boom", fail);
    }

    [Fact]
    public async Task Stdio_Chatty_HandshakeTimeout_StderrCaptured_ProcessKilled()
    {
        var logDir = Path.Combine(
            Path.GetTempPath(), "shoggoth_mcp_stderr_" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var options = new McpOptions
            {
                HandshakeTimeoutSeconds = 2,
                StderrLogDirectory = logDir,
            };
            await using var client = new McpClient(Config("chatty"), options);

            // 200 строк stderr (~12 КБ > pipe buffer) + висение: без pump сервер
            // заблокировался бы на write навсегда (урок QP №3).
            var ex = await Assert.ThrowsAsync<McpException>(() => client.InitializeAsync());
            Assert.Contains("handshake timeout", ex.Message);
            Assert.Contains("stderr", ex.Message); // диагностика: хвост + путь лога

            Assert.True(client.StderrLineCount >= 200, $"строк stderr: {client.StderrLineCount}");
            Assert.NotNull(client.StderrLogPath);
            var lines = File.ReadAllLines(client.StderrLogPath!);
            Assert.True(lines.Length >= 200, $"строк в логе: {lines.Length}");

            // Сироты (урок QP №5): после провала handshake процесс убит.
            var pid = client.StdioProcessId;
            Assert.NotNull(pid);
            Assert.True(await HasProcessExitedAsync(pid.Value), "процесс-сирота выжил");
        }
        finally
        {
            if (Directory.Exists(logDir))
            {
                Directory.Delete(logDir, true);
            }
        }
    }

    [Fact]
    public async Task Stdio_ExitMode_ProcessExitedEvent()
    {
        var exited = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var client = new McpClient(Config("exit"), new McpOptions());
        client.ProcessExited += message => exited.TrySetResult(message);

        await client.InitializeAsync(); // сервер выходит с кодом 3 после tools/list

        var message = await exited.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Contains("код 3", message);
    }

    private static async Task<bool> HasProcessExitedAsync(int pid, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                using var process = Process.GetProcessById(pid);
                if (process.HasExited)
                {
                    return true;
                }
            }
            catch (ArgumentException)
            {
                return true; // процесса уже нет
            }

            await Task.Delay(100);
        }

        return false;
    }
}
