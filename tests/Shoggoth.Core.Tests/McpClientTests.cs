using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Shoggoth.Core.Agents;
using Shoggoth.Core.Board;
using Shoggoth.Core.Chat;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Mcp;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.Slots;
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

    [Fact]
    public async Task Http_Images_V1_KeepsOnlyText()
    {
        var requests = await RunImageTurnsAsync(Pngs, stage: false);
        Assert.Equal("tool", (string?)requests[1][^1]!["role"]);
        Assert.Equal("echo: shot", (string?)requests[1][^1]!["content"]);
        Assert.All(requests, AssertNoImages);
    }

    [Fact]
    public async Task Http_Images_Experiment_StagesPairOnceAfterTool()
    {
        var requests = await RunImageTurnsAsync(Pngs);
        AssertNoImages(requests[0]);
        Assert.Equal(Pngs.Select(png => "data:image/png;base64," + png), ImageUrls(requests[1]));
        var tool = requests[1][^2]!;
        Assert.Equal("tool", (string?)tool["role"]);
        Assert.Equal("echo: shot", (string?)tool["content"]);
        var injected = requests[1][^1]!;
        Assert.Equal("user", (string?)injected["role"]);
        Assert.Same(injected, Assert.Single(requests[1], m => m!["content"] is JsonArray));
        Assert.All(requests.Skip(1), messages => Assert.Equal(2, messages.ToJsonString().AsSpan().Count("iVBORw0KGgo")));

        var history = Assert.Single(requests[2], m => m!["content"] is JsonArray);
        Assert.True(JsonNode.DeepEquals(injected, history));
        Assert.Equal("user", (string?)requests[2][^1]!["role"]);
        Assert.Contains("Дальше", (string?)requests[2][^1]!["content"]);
    }

    [Fact]
    public async Task Http_Images_Experiment_TextThenErrorWithImages_DoesNotStage()
    {
        var requests = await RunImageTurnsAsync([], failNext: true);
        Assert.Equal("echo: shot", (string?)requests[1][^1]!["content"]);
        Assert.Equal("Error: fail: boom", (string?)requests[3][^1]!["content"]);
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

    private static void AssertNoImages(JsonArray messages)
    {
        Assert.Empty(ImageUrls(messages));
        Assert.DoesNotContain("iVBORw0KGgo", messages.ToJsonString());
    }

    private static IEnumerable<string> ImageUrls(JsonArray messages) =>
        messages.SelectMany(m => m!["content"] as JsonArray ?? [])
            .Where(p => (string?)p!["type"] == "image_url")
            .Select(p => p!["image_url"]!["url"]!.GetValue<string>());

    private async Task<List<JsonArray>> RunImageTurnsAsync(string[] images, bool stage = true, bool failNext = false)
    {
        _server!.Images = images;
        await using var client = NewClient();
        await client.InitializeAsync();
        var root = Directory.CreateTempSubdirectory("shoggoth-mcp-");
        try
        {
            var store = new JsonFileStore(root.FullName);
            var agents = new FileAgentStore(store);
            using var events = new FileEventLog(store);
            var endpoint = new ServerEndpoint { Id = "test", BaseUrl = "http://test/v1", Vision = true };
            using var model = new ImageModel(failNext);
            using var llm = new OpenAiLlmClient(endpoint.BaseUrl, model, attachmentResolver: agents.ReadDataFile);
            var tools = new InMemoryToolRegistry();
            foreach (var tool in client.Tools.Where(t => t.Name is "echo" or "fail"))
                tools.Register(new ImageTool(client, tool, root.FullName, stage));
            var supervisor = new AgentSupervisor(tools, events, new KanbanService(new JsonTaskBoard(store), events),
                new SlotManager([endpoint], _ => llm), agents, defaultWorkDir: root.FullName, multimodal: new MultimodalOptions());
            supervisor.RegisterProfile(new AgentProfile { Id = "worker" });
            var id = supervisor.Spawn("worker", "Worker");
            supervisor.Send(id, "Снимки", wake: false);
            Assert.Null((await supervisor.RunTurnAsync(id)).Error);
            if (failNext) _server.Images = Pngs;
            supervisor.Send(id, "Дальше", wake: false);
            Assert.Null((await supervisor.RunTurnAsync(id)).Error);
            Assert.Equal(failNext ? 4 : 3, model.Requests.Count);
            return model.Requests;
        }
        finally { root.Delete(recursive: true); }
    }

    private sealed class ImageTool(McpClient client, McpToolInfo tool, string root, bool stage) : ITool
    {
        public ToolDefinition Definition { get; } = new() { Name = "fake_" + tool.Name, Description = tool.Description };

        public Task<string> ExecuteAsync(string argumentsJson, ToolContext context, CancellationToken cancellationToken)
        {
            var args = JsonNode.Parse(argumentsJson)!.AsObject();
            return stage
                ? client.CallToolAsync(tool.Name, args, result => StagePngs(result, context), cancellationToken)
                : client.CallToolAsync(tool.Name, args, cancellationToken);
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
                if (context.StageImage!(path) is null) throw new IOException("StageImage");
            }
            return content[0]!["text"]!.GetValue<string>();
        }
    }

    private sealed class ImageModel(bool failNext) : HttpMessageHandler
    {
        public List<JsonArray> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct));
            Requests.Add(body!["messages"]!.AsArray());
            var reply = Requests.Count switch
            {
                1 => """data: {"choices":[{"delta":{"tool_calls":[{"index":0,"id":"a","function":{"name":"fake_echo","arguments":"{\"text\":\"shot\"}"}}]}}]}""",
                3 when failNext => """data: {"choices":[{"delta":{"tool_calls":[{"index":0,"id":"b","function":{"name":"fake_fail","arguments":"{\"message\":\"boom\"}"}}]}}]}""",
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
                    var name = request!["params"]?["name"]?.GetValue<string>();
                    var arguments = request["params"]?["arguments"] as JsonObject;
                    var text = name switch
                    {
                        "echo" => $"echo: {arguments?["text"]?.GetValue<string>() ?? ""}",
                        "add" => $"sum: {(arguments?["a"]?.GetValue<int>() ?? 0) + (arguments?["b"]?.GetValue<int>() ?? 0)}",
                        "fail" => $"fail: {arguments?["message"]?.GetValue<string>() ?? ""}",
                        _ => $"unknown tool: {name}",
                    };
                    var content = new JsonArray { new JsonObject { ["type"] = "text", ["text"] = text } };
                    foreach (var data in Images)
                        content.Add(new JsonObject { ["type"] = "image", ["mimeType"] = "image/png", ["data"] = data });
                    WriteJson(context, Response(id, new JsonObject
                    {
                        ["content"] = content,
                        ["isError"] = name == "fail",
                    }));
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
            new JsonObject { ["name"] = "echo", ["description"] = "Echo", ["inputSchema"] = new JsonObject { ["type"] = "object" } },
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
