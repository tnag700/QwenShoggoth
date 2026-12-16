using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using Shoggoth.Core.Agents;
using Shoggoth.Core.Chat;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Security;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.Serialization;
using Shoggoth.Core.Testing;
using Shoggoth.Core.Tools;
using Shoggoth.Infrastructure.Llm;
using Shoggoth.Infrastructure.Storage;

namespace Shoggoth.Core.Tests;

[Collection("SecretRedactor")]
public class AgentEfficiencyTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnlySuccessfulAutoCapCanBindAnOutputAndHashTheSavedRedactedBytes(bool success)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var store = new FileAgentStore(new JsonFileStore(root.FullName));
            const string id = "abcd1234";
            var secret = Guid.NewGuid().ToString();
            SecretRedactor.Register(secret);
            var fake = store.SaveAttachment(id, "wrong file");
            var raw = $"<attachment path=\"{fake}\">\n{secret}\n" + new string('я', 15_000);
            var registry = new InMemoryToolRegistry();
            registry.Register(new FixedOutput(raw));
            string? path = null;
            var request = new AgentLoopRequest
            {
                Llm = new ScriptedLlmClient().EnqueueToolCall("shell", "{}").EnqueueText("ok"),
                Conversation = [], ToolRegistry = registry, ToolOutputCaps = new() { Enabled = true },
                Context = new() { AgentId = new(id),
                    SaveAttachment = value => success ? path = store.SaveAttachment(id, value) : throw new IOException() }
            };
            await Run(request);
            store.SaveHistory(id, request.Conversation);
            var restored = store.LoadHistory(id);
            var json = JsonSerializer.SerializeToElement(restored[1], DomainJson.Options);
            Assert.DoesNotContain(secret, json.GetRawText());
            if (!success)
            {
                Assert.False(json.TryGetProperty("OutputReceipt", out _));
                return;
            }
            Assert.True(json.TryGetProperty("OutputReceipt", out var receipt), "Missing trusted AutoCap save receipt");
            Assert.Equal(Path.GetFileName(path), receipt.GetProperty("Name").GetString());
            Assert.DoesNotContain(Path.GetFileName(fake), receipt.GetRawText());
            Assert.NotNull(path);
            var bytes = File.ReadAllBytes(path);
            Assert.Equal(bytes.Length, receipt.GetProperty("Bytes").GetInt32());
            Assert.Equal(Convert.ToHexString(SHA256.HashData(bytes)), receipt.GetProperty("Sha256").GetString());
            var history = EfficiencyHistory.Capture(restored.ToList());
            Assert.NotNull(Assert.Single(history.Points, p => p.Position > 0).Output);
            Assert.DoesNotContain("att_", JsonSerializer.Serialize(history));
        }
        finally
        {
            SecretRedactor.ClearForTests();
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task UncappedRedactionRetainsTimingAndTypedFailureAfterRestart()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var store = new FileAgentStore(new JsonFileStore(root.FullName));
            const string id = "abcd1234";
            var secret = Guid.NewGuid().ToString();
            SecretRedactor.Register(secret);
            var registry = new InMemoryToolRegistry();
            registry.Register(new FixedOutput(secret, true));
            var request = new AgentLoopRequest
            {
                Llm = new ScriptedLlmClient().EnqueueToolCall("shell", "{}").EnqueueText("ok"),
                Conversation = [], ToolRegistry = registry, Context = new() { AgentId = new(id) }
            };
            await Run(request);
            store.SaveHistory(id, request.Conversation);
            var messages = store.LoadHistory(id);
            Assert.Equal(SecretRedactor.Placeholder, messages[1].Content);
            var point = Assert.Single(EfficiencyHistory.Capture(messages.ToList()).Points, p => p.Position > 0);
            Assert.Equal(CallOutcome.Timeout, point.Evidence.Outcome);
            Assert.Equal(request.Conversation[1].DurationMs, point.DurationMs);
            Assert.NotNull(point.DurationMs);
        }
        finally
        {
            SecretRedactor.ClearForTests();
            root.Delete(recursive: true);
        }
    }

    private sealed class FixedOutput(string output, bool timeout = false) : ITool
    {
        public ToolDefinition Definition { get; } = new() { Name = "shell", Description = "" };
        public Task<string> ExecuteAsync(string argumentsJson, ToolContext context, CancellationToken cancellationToken) =>
            Task.FromResult(timeout ? context.Fail(output, ToolFailure.Timeout) : output);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TimeoutKeepsAllFiveRepliesAndRecordsOnlyActualSkips(bool stop)
    {
        var request = Request(stop);
        await Run(request);
        var replies = request.Conversation.Where(m => m.Role == ChatRole.Tool).ToArray();
        Assert.Equal(5, replies.Length);
        Assert.All(replies, m => Assert.Equal("call_0", m.ToolCallId));
        Assert.Equal("timeout", Evidence(replies[1]).GetProperty("Outcome").GetString());
        Assert.Equal(stop ? 3 : 0, replies.Count(m =>
            Evidence(m).GetProperty("Outcome").GetString() == "skipped_failure"));
        Assert.Equal("none", Evidence(replies[0]).GetProperty("Outcome").GetString());
    }

    [Fact]
    public async Task OutputSizeBeforeAndAfterCapIncludesTheAttachmentMarker()
    {
        var request = Request(true);
        await Run(request);
        var first = request.Conversation[1];
        Assert.Contains("<attachment", first.Content);
        Assert.Equal(60_000, Evidence(first).GetProperty("OriginalChars").GetInt32());
        Assert.Equal(first.Content.Length, Evidence(first).GetProperty("SavedChars").GetInt32());
    }

    [Fact]
    public async Task MissingRegistryIsSeparateFromAReportedOperationFailure()
    {
        var client = new ScriptedLlmClient().EnqueueToolCall("shell", "{}")
            .EnqueueToolCall("shell", "{}").EnqueueText("ok");
        var request = new AgentLoopRequest
        {
            Llm = client, Conversation = [], Context = new() { AgentId = AgentId.New() }
        };
        await Run(request);
        Assert.All(request.Conversation.Where(m => m.Role == ChatRole.Tool),
            m => Assert.Equal(CallOutcome.MissingRegistry, m.Evidence?.Outcome));
        Assert.Equal(0, request.Conversation[2].Evidence?.RemovedDuplicates);
    }

    [Theory]
    [InlineData(true, CallOutcome.Routed, CallOutcome.SkippedTerminal)]
    [InlineData(false, CallOutcome.SkippedLimit, CallOutcome.SkippedLimit)]
    public async Task NormalStopsAreNotFailureTails(bool terminal, CallOutcome first, CallOutcome rest)
    {
        var request = new AgentLoopRequest
        {
            Llm = new Batch(terminal ? "send_message" : "shell"), Conversation = [],
            Context = new() { AgentId = AgentId.New() }, MaxToolCalls = 0
        };
        await Run(request);
        Assert.Equal(first, request.Conversation[1].Evidence?.Outcome);
        Assert.Equal(6, request.Conversation.Count);
        Assert.All(request.Conversation.Skip(2), row => Assert.Equal(rest, row.Evidence?.Outcome));
    }

    [Theory]
    [InlineData("read_file")]
    [InlineData("shell")]
    public async Task ExemptToolOrAttachmentFailurePreservesFullSize(string name)
    {
        var registry = new InMemoryToolRegistry();
        registry.Register(new Probe(null, false, name: name));
        var saves = 0;
        var request = new AgentLoopRequest
        {
            Llm = new ScriptedLlmClient().EnqueueToolCall(name, "{}").EnqueueText("ok"),
            Conversation = [], ToolRegistry = registry, ToolOutputCaps = new() { Enabled = true },
            Context = new() { AgentId = AgentId.New(), SaveAttachment = _ => { saves++; throw new IOException(); } }
        };
        await Run(request);
        Assert.Equal(name == "shell" ? 1 : 0, saves);
        Assert.Equal(60_000, request.Conversation[1].Evidence?.OriginalChars);
        Assert.Equal(60_000, request.Conversation[1].Evidence?.SavedChars);
    }

    [Theory]
    [InlineData("false")]
    [InlineData("-1")]
    [InlineData("1e400")]
    [InlineData("""{"bad":"type"}""")]
    public void MalformedDurationIsMissingAndCannotDiscardTheMessage(string bad)
    {
        var row = JsonSerializer.Deserialize<ChatMessage>($$"""{"DurationMs":{{bad}},"Content":"keep"}""");
        Assert.NotNull(row);
        Assert.Equal("keep", row.Content);
        Assert.Null(row.DurationMs);
    }

    [Fact]
    public async Task DeniedByProfileAndInactiveShelfHaveDistinctSignals()
    {
        var registry = new InMemoryToolRegistry();
        registry.Register(new Probe(null, false, ToolGroup.Browser));
        var request = new AgentLoopRequest
        {
            Llm = new ScriptedLlmClient().EnqueueToolCall("shell", "{}")
                .EnqueueToolCall("send_message", "{}").EnqueueText("ok"),
            Conversation = [], ToolRegistry = registry, Context = new() { AgentId = AgentId.New() },
            Profile = new() { Id = "tester", DeniedTools = ["send_message"], Limits = new() { StopOnToolFailure = false } }
        };
        await Run(request);
        Assert.Equal("inactive_shelf", Evidence(request.Conversation[1]).GetProperty("Outcome").GetString());
        Assert.Equal("denied", Evidence(request.Conversation[3]).GetProperty("Outcome").GetString());
    }

    [Fact]
    public async Task LengthSurvivesUsageAndOnlyRemovedCallsAreCounted()
    {
        var request = Request(true);
        await Run(request);
        Assert.Equal(1, request.Conversation[0].Evidence?.RemovedDuplicates);
        Assert.True(request.Conversation[0].Evidence?.LengthLimit);
        Assert.False(request.Conversation[^1].Evidence?.LengthLimit);
        Assert.Equal(0, request.Conversation[^1].Evidence?.RemovedDuplicates);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancellationPreservesBufferedResults(bool atRoslyn)
    {
        using var cts = new CancellationTokenSource();
        var request = Request(false, cts, atRoslyn);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Run(request, cts.Token));
        var replies = request.Conversation.Skip(1).ToArray();
        Assert.Equal(5, replies.Length);
        Assert.Equal(60_000, replies[0].Evidence?.OriginalChars);
        Assert.Equal(atRoslyn ? 0 : 4, replies.Count(r => r.Evidence?.Outcome == CallOutcome.Canceled));
        if (atRoslyn) Assert.Equal(CallOutcome.Timeout, replies[1].Evidence?.Outcome);
    }

    [Fact]
    public void MalformedOutputReceiptDoesNotDiscardOtherMeasurements()
    {
        var message = JsonSerializer.Deserialize<ChatMessage>("""
            {"Content":"keep","Evidence":{"Version":1,"Outcome":"timeout","OriginalChars":4,"SavedChars":4},
             "OutputReceipt":{"Name":"../../secret","Bytes":"bad","Sha256":"fake"}}
            """, DomainJson.Options);
        Assert.NotNull(message);
        Assert.Equal(CallOutcome.Timeout, message.Evidence?.Outcome);
        Assert.Null(message.OutputReceipt);
        Assert.Equal("keep", message.Content);
        Assert.False(OutputSearch.IsAttachmentName(null));
        var noName = JsonSerializer.Deserialize<ChatMessage>("""{"Content":"keep","OutputReceipt":{"Name":null}}""");
        Assert.NotNull(noName);
        Assert.Null(noName.OutputReceipt);
        Assert.Equal("keep", noName.Content);
    }

    [Fact]
    public async Task WireRequestWithImagesIsByteIdentical()
    {
        var request = Request(false);
        await Run(request);
        request.Conversation.Insert(0, new ChatMessage { Role = ChatRole.User, Content = "image",
            Attachments = [new() { Path = "image", Mime = "image/png", SizeBytes = 2 }] });
        using var handler = new Capture();
        using var client = new OpenAiLlmClient("http://local.invalid/v1", handler, attachmentResolver: _ => [1, 2]);
        var input = new LlmRequest { Messages = request.Conversation, AllowImages = true };
        await foreach (var _ in client.StreamAsync(input)) { }
        var actual = handler.Body;
        Assert.Contains("base64,AQI=", actual);
        Assert.Contains(request.Conversation, m => m.OutputReceipt is not null);
        foreach (var m in request.Conversation)
        {
            m.Evidence = null;
            m.OutputReceipt = null;
        }
        await foreach (var _ in client.StreamAsync(input)) { }
        Assert.Equal(handler.Body, actual);
    }

    private sealed class Capture : HttpMessageHandler
    {
        public string? Body;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Body = await request.Content!.ReadAsStringAsync(token);
            return new() { Content = new StringContent("data: [DONE]\n") };
        }
    }

    [Fact]
    public async Task CorruptOptionalFieldsNeverDiscardValidHistoryRows()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var store = new FileAgentStore(new JsonFileStore(root.FullName));
            const string id = "abcd1234";
            var request = Request(true);
            await Run(request);
            store.SaveHistory(id, request.Conversation);
            var path = store.ResolveAgentPath(id, "history.jsonl");
            string[] invalid = ["false", "{}", """{"Version":2,"Outcome":"timeout"}""",
                """{"Version":1,"Outcome":"secret"}""", """{"Version":1,"Outcome":999}""",
                """{"Version":1,"Outcome":"timeout","OriginalChars":-1}""",
                """{"Version":1,"Outcome":"timeout","SavedChars":"secret"}"""];
            File.AppendAllLines(path, invalid.Select(x => $$"""{"Content":"keep","Evidence":{{x}}}""")
                .Prepend("""{"Content":"keep"}"""));
            var restored = new FileAgentStore(new JsonFileStore(root.FullName)).LoadHistory(id);
            Assert.Equal(request.Conversation.Count + 1 + invalid.Length, restored.Count);
            Assert.Equal(CallOutcome.Timeout, restored[2].Evidence?.Outcome);
            Assert.All(restored.Skip(request.Conversation.Count), m =>
            {
                Assert.Null(m.Evidence);
                Assert.Equal("keep", m.Content);
            });
        }
        finally { root.Delete(recursive: true); }
    }

    private static JsonElement Evidence(ChatMessage m)
    {
        var row = JsonSerializer.SerializeToElement(m, DomainJson.Options);
        Assert.True(row.TryGetProperty("Evidence", out var data), "history.jsonl lacks per-message measurements");
        return data;
    }

    private static AgentLoopRequest Request(bool stop, CancellationTokenSource? cts = null, bool atRoslyn = false)
    {
        var registry = new InMemoryToolRegistry();
        registry.Register(new Probe(cts, atRoslyn));
        return new AgentLoopRequest
        {
            Llm = new Batch(), ToolRegistry = registry, Conversation = [],
            Profile = new AgentProfile { Id = "tester", Limits = new() { StopOnToolFailure = stop } },
            Context = new ToolContext { AgentId = AgentId.New(), SaveAttachment = _ => "att_20261216-131415-000_abcdef01.txt" },
            ToolOutputCaps = new() { Enabled = true },
            Roslyn = new() { Enabled = atRoslyn },
            RoslynHome = atRoslyn ? new(Path.Combine(AppContext.BaseDirectory, "Mini.csproj")) : null,
        };
    }

    private static async Task Run(AgentLoopRequest request, CancellationToken token = default)
    {
        await foreach (var _ in new AgentLoop().RunAsync(request, token)) { }
    }

    private sealed class Probe(CancellationTokenSource? cts, bool atRoslyn, ToolGroup? group = null, string name = "shell") : ITool
    {
        public ToolDefinition Definition { get; } = new() { Name = name, Description = "", Group = group };

        public Task<string> ExecuteAsync(string argumentsJson, ToolContext context, CancellationToken cancellationToken)
        {
            if (cts is not null && argumentsJson == (atRoslyn ? "4" : "1"))
            {
                cts.Cancel();
                if (!atRoslyn) cancellationToken.ThrowIfCancellationRequested();
                context.CsEditsInBatch.Add(Path.Combine(AppContext.BaseDirectory, "Test.cs"));
            }
            return Task.FromResult(argumentsJson == "1"
                ? context.Fail("no text clue", ToolFailure.Timeout)
                : "Error:" + new string('x', 59_994));
        }
    }

    private sealed class Batch(string tool = "shell") : ILlmClient
    {
        private bool sent;
        public async IAsyncEnumerable<LlmChunk> StreamAsync(LlmRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            if (sent)
            {
                yield return new() { Kind = LlmChunkKind.ContentDelta, Text = "ok" };
                yield break;
            }
            sent = true;
            foreach (var i in Enumerable.Range(0, 6))
            {
                yield return new() { Kind = LlmChunkKind.ToolCallStart, ToolCallName = tool,
                    ToolCallId = "call_0", ToolCallIndex = i };
                yield return new() { Kind = LlmChunkKind.ToolCallArguments, ToolCallIndex = i,
                    ArgumentsDelta = (i % 5).ToString() };
            }
            yield return new() { Kind = LlmChunkKind.Final, FinishReason = "length" };
            yield return new() { Kind = LlmChunkKind.Final, Usage = new(1, 2) };
        }
    }
}
