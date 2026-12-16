using System.Runtime.CompilerServices;
using System.Text.Json;
using Shoggoth.Core.Agents;
using Shoggoth.Core.Board;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.Slots;
using Shoggoth.Core.Testing;
using Shoggoth.Core.Tools;
using Shoggoth.Infrastructure.Storage;

namespace Shoggoth.Core.Tests;

public sealed class TurnTraceTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("shoggoth_trace_");
    private readonly FileAgentStore _store;
    private readonly FileEventLog _events;
    private readonly KanbanService _board;
    private readonly ScriptedLlmClient _llm = new();
    private readonly InMemoryToolRegistry _tools = new();

    [Fact]
    public void MissingUsageCountersRemainUnknownInSavedGeneration()
    {
        GenerationTrace? saved = null;
        using (var observation = new GenerationObservation(row => saved = row))
        {
            observation.Observe(new LlmChunk { Kind = LlmChunkKind.Final,
                Usage = new LlmUsage(0, 7) { HasPrompt = false, HasCompletion = true } });
        }
        Assert.NotNull(saved);
        Assert.Null(saved.PromptTokens);
        Assert.Equal(7, saved.CompletionTokens);
    }

    [Fact]
    public void AddressedGeneration_SumsDistinctWaitsAndRecordsOnlyTheActualModel()
    {
        GenerationTrace? saved = null;
        using (var observation = new GenerationObservation(row => saved = row))
        {
            var request = new LlmRequest { Messages = [], ReportDispatch = observation.Addressed };
            request.ReportDispatch!("server", "model", TimeSpan.FromMilliseconds(20), TimeSpan.Zero);
            request.ReportDispatch!("server", "model", TimeSpan.FromMilliseconds(7), TimeSpan.FromMilliseconds(12));
        }
        Assert.NotNull(saved);
        Assert.True(saved.Gateway);
        Assert.Equal("model", saved.Model);
        Assert.Equal(2, saved.Attempts);
        Assert.Equal(27, saved.LocalWaitMs);
        Assert.Equal(12, saved.RetryWaitMs);
        Assert.Null(saved.GatewayWaitMs);
    }

    [Fact]
    [Trait("Priority", "P1")]
    public void LongTurn_KeepsTotalsWhenOldestGenerationLeavesTheSnapshot()
    {
        var recorder = new TurnRecorder("worker", null);
        using (var first = recorder.BeginGeneration())
        {
            first.Addressed("a", "model-a", TimeSpan.FromMilliseconds(11), TimeSpan.Zero);
            first.Addressed("a", "model-a", TimeSpan.FromMilliseconds(7), TimeSpan.FromMilliseconds(5));
            first.Observe(new LlmChunk { Kind = LlmChunkKind.ContentDelta, Text = "abc" });
        }
        for (var i = 1; i <= 128; i++)
        {
            using var next = recorder.BeginGeneration();
            next.Dispatch("b", "model-b", false);
            next.Observe(new LlmChunk { Kind = LlmChunkKind.Final, Usage = new LlmUsage(1, i) });
        }

        var turn = recorder.Finish(TurnStatus.Succeeded, TimeSpan.FromSeconds(1), canceled: false);
        Assert.Equal(Enumerable.Range(1, 128).Select(i => (int?)i), turn.Generations.Select(g => g.CompletionTokens));
        Assert.Equal(129, turn.GenerationCount);
        Assert.Equal(130, turn.Attempts);
        Assert.Equal(1, turn.AddressedRetries);
        Assert.Equal(0, turn.NetworkRetries);
        Assert.Equal(3, turn.OutputChars);
        Assert.Equal(18, turn.LocalWaitMs);
        Assert.Equal(5, turn.RetryWaitMs);
        Assert.Null(turn.GatewayWaitMs);
    }

    public TurnTraceTests()
    {
        var files = new JsonFileStore(_root.FullName);
        _store = new FileAgentStore(files);
        _events = new FileEventLog(files);
        _board = new KanbanService(new JsonTaskBoard(files), _events);
    }

    private static ServerEndpoint Endpoint(string id, bool gateway = false) => new()
    {
        Id = id, Model = "model-" + id, MaxParallel = 1, GatewayManaged = gateway,
        BaseUrl = "http://secret-url/v1", ApiKey = "secret-key", GatewayHints = ["secret-worker"]
    };

    private AgentSupervisor Create(SlotManager? slots = null, int backoff = 1, int? maxTurns = null)
    {
        var options = new HostRuntimeOptions { RetryBackoffBaseMs = backoff, RetryBackoffMaxMs = backoff };
        if (maxTurns.HasValue) options.MaxTurns = maxTurns.Value;
        var supervisor = new AgentSupervisor(_tools, _events, _board,
            slots ?? new SlotManager([Endpoint("a")], _ => _llm), _store,
            hostOptions: options);
        supervisor.RegisterProfile(new AgentProfile { Id = "worker", SystemPrompt = "secret-system" });
        return supervisor;
    }

    private string FileFor(AgentId id) => _store.ResolveAgentPath(id.Value, "turns.json");
    private JsonElement[] Read(AgentId id)
    {
        var root = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(FileFor(id)));
        return (root.ValueKind == JsonValueKind.Array ? root : root.GetProperty("Turns")).EnumerateArray().ToArray();
    }

    [Fact]
    public async Task LegacyArray_RestoresAndUpgradesOnNextWrite()
    {
        var supervisor = Create();
        var id = supervisor.Spawn("worker", "Test", persistent: true);
        var legacyId = Guid.NewGuid();
        File.WriteAllText(FileFor(id), $$"""
            [{"Id":"{{legacyId}}","AgentId":"{{id.Value}}","Outcome":"succeeded","Attempts":1,
              "GenerationCount":1,"Generations":[{"ServerId":"demo","Model":"old","Attempts":1}]}]
            """);
        var restored = Create();
        Assert.Equal(1, restored.RestoreSessions());
        var old = Assert.Single(restored.GetSession(id).RecentTurns);
        Assert.Equal(legacyId, old.Id);
        Assert.Equal("demo", Assert.Single(old.Generations).ServerId);
        _llm.EnqueueText("secret-reply");
        await restored.RunTurnAsync(id);
        var root = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(FileFor(id)));
        Assert.Equal(JsonValueKind.Object, root.ValueKind);
        Assert.Equal(1, root.GetProperty("Version").GetInt32());
        Assert.Equal(legacyId, root.GetProperty("Turns")[1].GetProperty("Id").GetGuid());
        Assert.DoesNotContain("secret-", root.GetRawText());
    }

    [Fact]
    [Trait("Priority", "P1")]
    public async Task Restart_FiltersForeignAndInvalidTurnsBeforeDeduplicating()
    {
        var id = Create().Spawn("worker", "Test", persistent: true);
        var own = new TurnTrace(Guid.NewGuid(), id.Value, null, DateTimeOffset.UtcNow)
            { Outcome = TurnStatus.Succeeded };
        _store.SaveTurns(id.Value, [
            own with { AgentId = "other", Outcome = TurnStatus.Failed },
            own with { Id = Guid.Empty },
            own,
            own with { Outcome = TurnStatus.Incomplete }
        ]);

        var restored = Create();
        Assert.Equal(1, restored.RestoreSessions());
        var previous = Assert.Single(restored.GetSession(id).RecentTurns);
        Assert.Equal(own.Id, previous.Id);
        Assert.Equal(TurnStatus.Succeeded, previous.Outcome);

        _llm.EnqueueText("next");
        Assert.Equal("next", (await restored.RunTurnAsync(id)).FinalText);
        Assert.Collection(_store.LoadTurns(id.Value),
            latest =>
            {
                Assert.NotEqual(Guid.Empty, latest.Id);
                Assert.NotEqual(own.Id, latest.Id);
                Assert.Equal(restored.GetSession(id).RecentTurns[0].Id, latest.Id);
                Assert.Equal(id.Value, latest.AgentId);
                Assert.Equal(TurnStatus.Succeeded, latest.Outcome);
            },
            original =>
            {
                Assert.Equal(id.Value, original.AgentId);
                Assert.Equal(own.Id, original.Id);
                Assert.Equal(TurnStatus.Succeeded, original.Outcome);
            });
    }

    [Fact]
    public async Task LaterVersion_IsNotOverwrittenAndDoesNotBlockTheAgent()
    {
        var supervisor = Create();
        var id = supervisor.Spawn("worker", "Test", persistent: true);
        const string future = """{"Version":999,"Turns":[]}""";
        File.WriteAllText(FileFor(id), future);
        var restored = Create();
        Assert.Equal(1, restored.RestoreSessions());
        _llm.EnqueueText("answer");
        Assert.Equal("answer", (await restored.RunTurnAsync(id)).FinalText);
        Assert.Equal(future, File.ReadAllText(FileFor(id)));
        Assert.Equal(TurnStatus.Succeeded, Assert.Single(restored.GetSession(id).RecentTurns).Outcome);
    }

    [Fact]
    public async Task RejectedBeforeStart_DoesNotCreateTurns()
    {
        var supervisor = Create();
        var id = supervisor.Spawn("worker", "Test");
        Assert.True((await supervisor.RunTurnAsync(id, new CancellationToken(true))).Canceled);
        Assert.False(File.Exists(FileFor(id)));
        supervisor.Pause();
        Assert.True((await supervisor.RunTurnAsync(id)).Canceled);
        Assert.False(File.Exists(FileFor(id)));
    }

    [Fact]
    public async Task CanceledDuringAdmission_DoesNotLeaveAnUnstartedTurn()
    {
        var supervisor = Create();
        var id = supervisor.Spawn("worker", "Test");
        var session = supervisor.GetSession(id);
        using var cancel = new CancellationTokenSource();
        Task<TurnOutcome> turn;
        bool claimed;
        lock (session)
        {
            turn = Task.Run(() => supervisor.RunTurnAsync(id, cancel.Token));
            claimed = SpinWait.SpinUntil(() => session.Running, TimeSpan.FromSeconds(5));
            cancel.Cancel();
        }
        var outcome = await turn;
        Assert.True(claimed);
        Assert.True(outcome.Canceled);
        Assert.Empty(session.RecentTurns);
        Assert.False(File.Exists(FileFor(id)));
    }

    [Fact]
    public async Task SlotWait_CancelAndConcurrentRequest_RecordOneCancellationWithoutDispatch()
    {
        var slots = new SlotManager([Endpoint("a")], _ => _llm);
        var supervisor = Create(slots);
        var id = supervisor.Spawn("worker", "Test");
        var gate = slots.GetGate("a")!;
        await gate.AcquireAsync(0, CancellationToken.None);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var turn = supervisor.RunTurnAsync(id, timeout.Token);
            Assert.NotNull(slots.QueueFor(id.Value));
            Assert.True((await supervisor.RunTurnAsync(id)).Busy);
            supervisor.CancelTurn(id);
            Assert.True((await turn).Canceled);
            Assert.Empty(_llm.Requests);
            var trace = Assert.Single(Read(id));
            Assert.Equal("canceled", trace.GetProperty("Outcome").GetString());
            Assert.True(trace.GetProperty("LocalWaitMs").GetDouble() >= 0);
            Assert.Equal(JsonValueKind.Null, trace.GetProperty("RetryWaitMs").ValueKind);
            Assert.Equal(0, trace.GetProperty("Attempts").GetInt32());
        }
        finally { gate.Release(); }
    }

    [Fact]
    public async Task ServerRetryAndMigration_KeepOriginalTaskAndActualRoutes()
    {
        var fail = new FailedClient(new LlmHttpStatusException(500, "secret-error"));
        var supervisor = Create(new SlotManager([Endpoint("a"), Endpoint("b")], e => e.Id == "a" ? fail : _llm));
        var task = _board.Create("secret-task");
        var id = supervisor.Spawn("worker", "secret-agent", taskId: task.Id, serverId: "a");
        fail.OnAttempt = () =>
        {
            supervisor.SetServerPin(id, "b");
            supervisor.GetSession(id).Agent.CurrentTaskId = null;
        };
        supervisor.Send(id, "secret-prompt");
        _llm.EnqueueTextWithUsage(new LlmUsage(12, 4), "secret-answer");
        Assert.Null((await supervisor.RunTurnAsync(id)).Error);
        var trace = Assert.Single(Read(id));
        Assert.Equal("succeeded", trace.GetProperty("Outcome").GetString());
        Assert.Equal(id.Value, trace.GetProperty("AgentId").GetString());
        Assert.Equal(task.Id, trace.GetProperty("TaskId").GetString());
        Assert.Equal(1, trace.GetProperty("ServerRetries").GetInt32());
        Assert.Equal(2, trace.GetProperty("Attempts").GetInt32());
        var generations = trace.GetProperty("Generations");
        Assert.Equal("a", generations[0].GetProperty("ServerId").GetString());
        Assert.Equal("b", generations[1].GetProperty("ServerId").GetString());
        Assert.Equal("model-b", generations[1].GetProperty("Model").GetString());
        Assert.Equal(4, generations[1].GetProperty("CompletionTokens").GetInt32());
        Assert.Equal(JsonValueKind.Null, trace.GetProperty("GatewayWaitMs").ValueKind);
        Assert.DoesNotContain("secret-", trace.GetRawText());
    }

    [Fact]
    public async Task CanceledBackoff_ObservesPauseButNoSlotWaitOrSecondRequest()
    {
        var fail = new FailedClient(new LlmHttpStatusException(429, "secret-error"));
        var supervisor = Create(new SlotManager([Endpoint("a")], _ => fail), 30000);
        var id = supervisor.Spawn("worker", "Test");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var turn = supervisor.RunTurnAsync(id, timeout.Token);
        Assert.True(supervisor.GetSession(id).WaitingForSlot);
        supervisor.CancelTurn(id);
        Assert.True((await turn).Canceled);
        var trace = Assert.Single(Read(id));
        Assert.Equal("canceled", trace.GetProperty("Outcome").GetString());
        Assert.Equal(1, trace.GetProperty("Attempts").GetInt32());
        Assert.True(trace.GetProperty("RetryWaitMs").GetDouble() >= 0);
        Assert.Equal(JsonValueKind.Null, trace.GetProperty("LocalWaitMs").ValueKind);
        Assert.DoesNotContain("secret-", trace.GetRawText());
    }

    [Fact]
    public async Task TurnEnded_PrecedesHistoryFailure_AndNeverPublishesSuccess()
    {
        var supervisor = Create();
        var id = supervisor.Spawn("worker", "Test");
        _llm.EnqueueText("secret-reply");
        JsonElement[]? before = null;
        supervisor.TurnEnded += _ => before = Read(id);
        var history = _store.ResolveAgentPath(id.Value, "history.jsonl");
        using (File.Open(history, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            await Assert.ThrowsAnyAsync<IOException>(() => supervisor.RunTurnAsync(id));

        var start = Assert.Single(before!);
        Assert.Equal("incomplete", start.GetProperty("Outcome").GetString());
        var end = Assert.Single(Read(id));
        Assert.Equal(start.GetProperty("Id").GetGuid(), end.GetProperty("Id").GetGuid());
        Assert.Equal("history_failed", end.GetProperty("Outcome").GetString());
        Assert.DoesNotContain("secret-", end.GetRawText());
    }

    [Fact]
    public async Task HistoryFailureAfterCancel_RestoresBothFacts()
    {
        using var cancel = new CancellationTokenSource();
        _tools.Register(new TestTool(onCall: _ => { cancel.Cancel(); throw new OperationCanceledException(); }));
        var supervisor = Create();
        var id = supervisor.Spawn("worker", "Test", persistent: true);
        _llm.EnqueueToolCall("test", "{}");
        var history = _store.ResolveAgentPath(id.Value, "history.jsonl");
        using (File.Open(history, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            await Assert.ThrowsAnyAsync<IOException>(() => supervisor.RunTurnAsync(id, cancel.Token));
        var restored = Create();
        Assert.Equal(1, restored.RestoreSessions());
        var trace = Assert.Single(restored.GetSession(id).RecentTurns);
        Assert.Equal(TurnStatus.HistoryFailed, trace.Outcome);
        Assert.True(Assert.Single(Read(id)).GetProperty("Canceled").GetBoolean());
    }

    [Fact]
    public async Task RestartAfterOnlyStart_KeepsIncompleteTurnAndAddsNextTurn()
    {
        var supervisor = Create();
        var id = supervisor.Spawn("worker", "Test", persistent: true);
        string? start = null;
        supervisor.TurnEnded += _ => start = File.ReadAllText(FileFor(id));
        _llm.EnqueueText("secret-answer").EnqueueText("next");
        await supervisor.RunTurnAsync(id);
        Assert.NotNull(start);
        File.WriteAllText(FileFor(id), start);
        var restored = Create();
        Assert.Equal(1, restored.RestoreSessions());
        var incomplete = Assert.Single(restored.GetSession(id).RecentTurns);
        Assert.False(incomplete.Active);
        Assert.Equal(TurnStatus.Incomplete, incomplete.Outcome);
        await restored.RunTurnAsync(id);
        var traces = Read(id);
        Assert.Equal(2, traces.Length);
        Assert.Equal("succeeded", traces[0].GetProperty("Outcome").GetString());
        Assert.Equal("incomplete", traces[1].GetProperty("Outcome").GetString());
        Assert.Equal(JsonValueKind.Null, traces[1].GetProperty("DurationMs").ValueKind);
    }

    [Fact]
    public async Task TraceWriteFailure_DoesNotPreventHistoryOrNextTurn()
    {
        var supervisor = Create();
        var id = supervisor.Spawn("worker", "Test");
        Directory.CreateDirectory(FileFor(id));
        _llm.EnqueueText("first").EnqueueText("second");
        Assert.Equal("first", (await supervisor.RunTurnAsync(id)).FinalText);
        Assert.Equal("first", _store.LoadHistory(id.Value)[^1].Content);
        Directory.Delete(FileFor(id));
        Assert.Equal("second", (await supervisor.RunTurnAsync(id)).FinalText);
        Assert.Equal("succeeded", Read(id)[0].GetProperty("Outcome").GetString());
    }

    [Fact]
    public async Task LockedSnapshot_DoesNotFallBackToOverwritingThePublishedFile()
    {
        // Запрет переноса при разрешённой записи действует только на Windows.
        if (!OperatingSystem.IsWindows()) return;
        var supervisor = Create();
        var id = supervisor.Spawn("worker", "Test");
        _llm.EnqueueText("first").EnqueueText("second");
        await supervisor.RunTurnAsync(id);
        var path = FileFor(id);
        var first = File.ReadAllText(path);
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            Assert.Equal("second", (await supervisor.RunTurnAsync(id)).FinalText);
        Assert.Equal(first, File.ReadAllText(path));
        Assert.Equal(2, supervisor.GetSession(id).RecentTurns.Count);
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(path)!, "turns.json.*.tmp"));
    }

    [Fact]
    public async Task SnapshotUnavailableAtRestart_RecoversWhenReadableWithoutLosingOldTurns()
    {
        var supervisor = Create();
        var id = supervisor.Spawn("worker", "Test", persistent: true);
        _llm.EnqueueText("first").EnqueueText("second");
        await supervisor.RunTurnAsync(id);
        var firstId = Assert.Single(supervisor.GetSession(id).RecentTurns).Id;
        var restored = Create();
        using (File.Open(FileFor(id), FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.Equal(1, restored.RestoreSessions());
        Assert.Equal("second", (await restored.RunTurnAsync(id)).FinalText);
        var turns = restored.GetSession(id).RecentTurns;
        Assert.Equal(2, turns.Count);
        Assert.Equal(firstId, turns[1].Id);
        Assert.Equal(2, Read(id).Length);
    }

    [Fact]
    public async Task ModelFailure_ReopensAsFailureWithoutExceptionText()
    {
        var fail = new FailedClient(new LlmHttpStatusException(400, "secret-error"));
        var supervisor = Create(new SlotManager([Endpoint("a")], _ => fail));
        var id = supervisor.Spawn("worker", "Test", persistent: true);
        Assert.NotNull((await supervisor.RunTurnAsync(id)).Error);
        var restored = Create();
        restored.RestoreSessions();
        var trace = Assert.Single(restored.GetSession(id).RecentTurns);
        Assert.Equal(TurnStatus.Failed, trace.Outcome);
        Assert.Equal(1, trace.Attempts);
        Assert.DoesNotContain("secret-", File.ReadAllText(FileFor(id)));
    }

    [Fact]
    public async Task Auto_RecordsOnlyAssignedRouteAndObservedGatewayPosition()
    {
        var remote = new GatewayClient(_llm);
        var slots = new SlotManager([Endpoint("a"), Endpoint("b", true)], e => e.Id == "b" ? remote : _llm);
        var supervisor = Create(slots);
        var id = supervisor.Spawn("worker", "Test");
        Assert.Equal("a", slots.ResolveEndpoint(null).Id);
        var gate = slots.GetGate("a")!;
        await gate.AcquireAsync(0, CancellationToken.None);
        try
        {
            _llm.EnqueueReasoning("secret-thought", "secret-answer");
            Assert.Null((await supervisor.RunTurnAsync(id)).Error);
        }
        finally { gate.Release(); }
        var trace = Assert.Single(Read(id));
        var generation = Assert.Single(trace.GetProperty("Generations").EnumerateArray());
        Assert.Equal("b", generation.GetProperty("ServerId").GetString());
        Assert.True(generation.GetProperty("Gateway").GetBoolean());
        Assert.True(trace.GetProperty("GatewayWaitMs").GetDouble() >= 0);
        Assert.Equal(JsonValueKind.Null, trace.GetProperty("LocalWaitMs").ValueKind);
        Assert.DoesNotContain("secret-", trace.GetRawText());
    }

    [Theory]
    [InlineData(false, 1, 0)]
    [InlineData(true, 2, 1)]
    public async Task Auto_AddressedDispatchReplacesCandidate_OnlyConfirmed409Reassigns(
        bool rejected, int attempts, int reassignments)
    {
        var proxy = new AddressedClient(_llm, rejected);
        var slots = new SlotManager([Endpoint("a", true), Endpoint("b", true)], _ => proxy);
        var supervisor = Create(slots);
        var id = supervisor.Spawn("worker", "Test");
        _llm.EnqueueText("secret-answer");
        Assert.Equal("secret-answer", (await supervisor.RunTurnAsync(id)).FinalText);
        Assert.Equal("model-a", proxy.Candidate);
        Assert.Equal("model-b", Assert.Single(_llm.Requests).Model);
        var trace = Assert.Single(Read(id));
        var generation = Assert.Single(trace.GetProperty("Generations").EnumerateArray());
        Assert.Equal("b", generation.GetProperty("ServerId").GetString());
        Assert.Equal("model-b", generation.GetProperty("Model").GetString());
        Assert.Equal(0, trace.GetProperty("NetworkRetries").GetInt32());
        Assert.Equal(attempts, trace.GetProperty("Attempts").GetInt32());
        Assert.Equal(reassignments, trace.GetProperty("AddressedRetries").GetInt32());
        Assert.DoesNotContain("secret-", trace.GetRawText());
    }

    [Fact]
    public async Task AddressedDispatch_WithoutAcknowledgement_DoesNotProveAnyRetry()
    {
        var proxy = new AddressedClient(new FailedClient(new HttpRequestException("secret-error")), false);
        var supervisor = Create(new SlotManager([Endpoint("a", true)], _ => proxy));
        var id = supervisor.Spawn("worker", "Test");
        Assert.NotNull((await supervisor.RunTurnAsync(id)).Error);
        var trace = Assert.Single(Read(id));
        Assert.Equal(0, trace.GetProperty("NetworkRetries").GetInt32());
        Assert.Equal(0, trace.GetProperty("AddressedRetries").GetInt32());
        Assert.Equal(1, trace.GetProperty("Attempts").GetInt32());
        Assert.DoesNotContain("secret-", trace.GetRawText());
    }

    [Fact]
    public async Task EmptyAnswerAtIterationLimit_NoRetryWasMade()
    {
        var supervisor = Create(maxTurns: 1);
        var id = supervisor.Spawn("worker", "Test");
        _llm.EnqueueText("");
        Assert.NotNull((await supervisor.RunTurnAsync(id)).Error);
        Assert.Single(_llm.Requests);
        Assert.Equal(0, Assert.Single(Read(id)).GetProperty("EmptyRetries").GetInt32());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Batch_OnlyMeasuredResultsCount_BeforeCancelOrSkippedCall(bool cancelSecond)
    {
        using var cancel = new CancellationTokenSource();
        _tools.Register(new TestTool("write_file", c => cancelSecond ? "done" : c.Fail("secret-error")));
        _tools.Register(new TestTool(onCall: _ => { cancel.Cancel(); throw new OperationCanceledException(); }));
        var supervisor = Create(new SlotManager([Endpoint("a")], _ => new BatchClient()));
        var id = supervisor.Spawn("worker", "Test");
        supervisor.GetSession(id).Profile.Limits.StopOnToolFailure = true;
        var outcome = await supervisor.RunTurnAsync(id, cancel.Token);
        Assert.Equal(cancelSecond, outcome.Canceled);
        Assert.Null(outcome.Error);
        var tools = _store.LoadHistory(id.Value).Where(m => m.ToolCallId is not null).ToArray();
        Assert.Equal(2, tools.Length);
        Assert.NotNull(tools[0].DurationMs);
        Assert.Null(tools[1].DurationMs);
        var trace = Assert.Single(Read(id));
        Assert.Equal(1, trace.GetProperty("ToolCount").GetInt32());
        Assert.Equal(tools[0].DurationMs, trace.GetProperty("ToolMs").GetInt64());
        Assert.DoesNotContain("secret-", trace.GetRawText());
    }

    [Fact]
    public async Task ToolsAndEmptyReroll_KeepOnlyNumbers()
    {
        _tools.Register(new TestTool());
        var supervisor = Create();
        var id = supervisor.Spawn("worker", "Test");
        _llm.EnqueueText("").EnqueueToolCall("test", """{"arg":"secret-argument"}""", "secret-call")
            .EnqueueText("secret-answer");
        Assert.Null((await supervisor.RunTurnAsync(id)).Error);
        var trace = Assert.Single(Read(id));
        Assert.Equal(1, trace.GetProperty("EmptyRetries").GetInt32());
        Assert.Equal(3, trace.GetProperty("GenerationCount").GetInt32());
        Assert.Equal(1, trace.GetProperty("ToolCount").GetInt32());
        Assert.True(trace.GetProperty("ToolMs").GetInt64() >= 0);
        Assert.DoesNotContain("secret-", trace.GetRawText());
    }

    [Fact]
    public async Task NetworkRetry_MeasuresOnlyItsOwnPauseAndDoesNotInventUsage()
    {
        var client = new RetryingLlmClient(new NetworkFailureOnce(), baseDelay: TimeSpan.FromMilliseconds(2));
        var supervisor = Create(new SlotManager([Endpoint("a")], _ => client));
        var id = supervisor.Spawn("worker", "Test");
        Assert.Equal("secret-answer", (await supervisor.RunTurnAsync(id)).FinalText);
        var trace = Assert.Single(Read(id));
        Assert.Equal(1, trace.GetProperty("GenerationCount").GetInt32());
        Assert.Equal(2, trace.GetProperty("Attempts").GetInt32());
        Assert.Equal(1, trace.GetProperty("NetworkRetries").GetInt32());
        Assert.Equal(0, trace.GetProperty("ServerRetries").GetInt32());
        Assert.True(trace.GetProperty("RetryWaitMs").GetDouble() > 0);
        Assert.Equal(JsonValueKind.Null, trace.GetProperty("Generations")[0].GetProperty("CompletionTokens").ValueKind);
        Assert.DoesNotContain("secret-", trace.GetRawText());
    }

    [Fact]
    public async Task RetainsLatestHundredPerAgent()
    {
        var supervisor = Create();
        var id = supervisor.Spawn("worker", "Test");
        for (int i = 0; i < 101; i++)
        {
            _llm.EnqueueTextWithUsage(new LlmUsage(3, i), "ok");
            await supervisor.RunTurnAsync(id);
        }
        var traces = Read(id);
        Assert.Equal(100, traces.Length);
        Assert.Equal(100, traces.Select(t => t.GetProperty("Id").GetGuid()).Distinct().Count());
        Assert.Equal(100, traces[0].GetProperty("Generations")[0].GetProperty("CompletionTokens").GetInt32());
        Assert.Equal(1, traces[^1].GetProperty("Generations")[0].GetProperty("CompletionTokens").GetInt32());
    }

    private sealed class NetworkFailureOnce : ILlmClient
    {
        private int _attempt;

        public async IAsyncEnumerable<LlmChunk> StreamAsync(
            LlmRequest request, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            if (++_attempt == 1) throw new HttpRequestException("secret-error");
            yield return new LlmChunk { Kind = LlmChunkKind.ContentDelta, Text = "secret-answer" };
            yield return new LlmChunk { Kind = LlmChunkKind.Final };
        }
    }

    private sealed class FailedClient(Exception error) : ILlmClient
    {
        public Action? OnAttempt { get; set; }
        public IAsyncEnumerable<LlmChunk> StreamAsync(LlmRequest request, CancellationToken cancellationToken = default)
        {
            OnAttempt?.Invoke();
            throw error;
        }
    }

    private sealed class GatewayClient(ILlmClient client) : ILlmClient
    {
        public IAsyncEnumerable<LlmChunk> StreamAsync(LlmRequest request, CancellationToken cancellationToken = default)
        {
            request.ReportGatewayPosition?.Invoke(2);
            request.ReportGatewayPosition?.Invoke(1);
            request.ReportGatewayPosition?.Invoke(null);
            return client.StreamAsync(request, cancellationToken);
        }
    }

    // Подмена внутри AUTO-запроса. Только подтверждённый отказ до выполнения
    // (409) даёт второе событие адресной отправки в этой генерации.
    private sealed class AddressedClient(ILlmClient client, bool rejected) : ILlmClient
    {
        public string? Candidate { get; private set; }

        public IAsyncEnumerable<LlmChunk> StreamAsync(LlmRequest request, CancellationToken cancellationToken = default)
        {
            Candidate = request.Model;
            var actual = request with { Model = "model-b" };
            request.ReportDispatch!("b", actual.Model, TimeSpan.FromMilliseconds(1), TimeSpan.Zero);
            if (rejected)
                request.ReportDispatch("b", actual.Model, TimeSpan.FromMilliseconds(2), TimeSpan.FromMilliseconds(3));
            return client.StreamAsync(actual, cancellationToken);
        }
    }

    private sealed class BatchClient : ILlmClient
    {
        private bool _first = true;
        public async IAsyncEnumerable<LlmChunk> StreamAsync(
            LlmRequest request, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            if (_first)
            {
                _first = false;
                yield return new LlmChunk { Kind = LlmChunkKind.ToolCallStart, ToolCallIndex = 0,
                    ToolCallId = "secret-first", ToolCallName = "write_file" };
                yield return new LlmChunk { Kind = LlmChunkKind.ToolCallStart, ToolCallIndex = 1,
                    ToolCallId = "secret-next", ToolCallName = "test" };
            }
            else yield return new LlmChunk { Kind = LlmChunkKind.ContentDelta, Text = "secret-reply" };
            yield return new LlmChunk { Kind = LlmChunkKind.Final };
            await Task.CompletedTask;
        }
    }

    private sealed class TestTool(string name = "test", Func<ToolContext, string>? onCall = null) : ITool
    {
        public ToolDefinition Definition { get; } = new() { Name = name, Description = "Test" };
        public Task<string> ExecuteAsync(string argumentsJson, ToolContext context, CancellationToken cancellationToken = default)
            => Task.FromResult(onCall?.Invoke(context) ?? "secret-tool-output");
    }

    public void Dispose()
    {
        _events.Dispose();
        _root.Delete(true);
    }
}
