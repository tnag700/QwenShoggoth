using System.Text.Json;
using Shoggoth.Core.Agents;
using Shoggoth.Core.Chat;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.Slots;
using Shoggoth.Host;
using Shoggoth.Infrastructure.Storage;

namespace Shoggoth.Host.Tests;

public class AgentEfficiencyReportTests
{
    [Fact]
    public async Task VerifiedOutputSearchCountsLiteralMatchingLinesWithoutLeakingTextAndRejectsTampering()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var store = new FileAgentStore(new JsonFileStore(directory.FullName));
            const string agent = "alice";
            const string content = "secret\r\n.* private\nhidden\n.* secret .*\n";
            var path = store.SaveAttachment(agent, content);
            var output = OutputReceipt.FromSave(path, content, "preview")!;
            var check = new EfficiencyOutputCheck(store);
            var result = await check.RunAsync(agent, output, ".*", default);
            Assert.Equal("verified", result.Status);
            Assert.Equal(4, result.Lines);
            Assert.Equal(2, result.Matches);
            Assert.Equal([2,4], result.Numbers);
            var json = JsonSerializer.Serialize(result);
            foreach (var value in new[] { "secret", "private", ".*", path, output.Name, output.Sha256! })
                Assert.DoesNotContain(value, json);
            Assert.Equal(0, (await check.RunAsync(agent, output, "missing", default)).Matches);
            Assert.Equal("missing", (await check.RunAsync("bob", output, null, default)).Status);
            Assert.Equal("unavailable", (await check.RunAsync(agent, output with { Name = "../" + output.Name }, null, default)).Status);
            Assert.Equal("invalid-query", (await check.RunAsync(agent, output, new string('s', 257), default)).Status);
            Assert.Equal("unavailable", (await check.RunAsync(agent, null, null, default)).Status);
            using var cancel = new CancellationTokenSource();
            cancel.Cancel();
            Assert.Equal("canceled", (await check.RunAsync(agent, output, "secret", cancel.Token)).Status);
            File.WriteAllText(path, content.Replace("private", "changed"));
            var changed = await check.RunAsync(agent, output, "secret", default);
            Assert.Equal("changed", changed.Status);
            Assert.Empty(changed.Numbers);
            Assert.Null(changed.Matches);
            using (var stream = File.OpenWrite(path)) stream.SetLength(8 * 1024 * 1024 + 1);
            Assert.Equal("too-large", (await check.RunAsync(agent, output, "secret", default)).Status);
            File.Delete(path);
            Assert.Equal("missing", (await check.RunAsync(agent, output, null, default)).Status);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public void CurrentProfileChecksDoNotRewriteHistoricalDenials()
    {
        var session = Session();
        Batch(session, "write_file", 10, null, CallOutcome.Denied);
        var finding = Assert.Single(AgentEfficiencyReport.Build(session.EfficiencySnapshot()).Findings);
        Assert.Contains("разрешает", AgentEfficiencyReport.CheckPolicy(finding.Target, session.Profile));
        session.Profile.DeniedTools.Add("write_file");
        Assert.Contains("запрещает", AgentEfficiencyReport.CheckPolicy(finding.Target, session.Profile));
        Assert.Contains("Запрет профиля", finding.Title);
        Assert.Null(AgentEfficiencyReport.CheckPolicy(finding.Target with { Tool = null }, session.Profile));
        var terminal = finding.Target with { Tool = "send_message" };
        session.Profile.AllowedTools.Add("grep");
        Assert.Contains("разрешает", AgentEfficiencyReport.CheckPolicy(terminal, session.Profile));
    }

    [Fact]
    public async Task CheckedOutputHasAnInclusiveByteLimitAndBoundedLineNumbers()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var store = new FileAgentStore(new JsonFileStore(root.FullName));
            const string agent = "abcd1234";
            var text = string.Concat(Enumerable.Repeat("x\n", 12)) + new string('a', OutputReceipt.Limit - 24);
            var path = store.SaveAttachment(agent, text);
            var output = OutputReceipt.FromSave(path, text, "")!;
            var check = new EfficiencyOutputCheck(store);
            var result = await check.RunAsync(agent, output, "X", default);
            Assert.Equal(12, result.Matches);
            Assert.Equal(Enumerable.Range(1, 10), result.Numbers);
            var over = OutputReceipt.FromSave(path, text + "b", "")!;
            Assert.Null(over.Sha256);
            Assert.Equal("too-large", (await check.RunAsync(agent, over, null, default)).Status);
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public void RepeatedIdenticalSavedOutputsAreCountedByRedactedHashAndNeverExposeTheName()
    {
        var session = Session();
        foreach (var i in Enumerable.Range(1, 3))
        {
            Batch(session, "shell", 10, 55, CallOutcome.None);
            session.Conversation[^1].Evidence = new(1, CallOutcome.None, 60000, 10);
            session.Conversation[^1].OutputReceipt = OutputReceipt.FromSave(
                $"att_20261216-131415-000_abcdef0{i}.txt", new string(i == 1 ? 'y' : 'x', 60000), "0123456789");
        }
        var report = AgentEfficiencyReport.Build(session.EfficiencySnapshot());
        var row = Assert.Single(report.Findings);
        Assert.False(row.Hypothesis);
        Assert.Equal(3, row.Outputs!.Count);
        Assert.Contains("совпадает у 2", row.Detail);
        Assert.DoesNotContain("att_", JsonSerializer.Serialize(report));
        Assert.DoesNotContain(row.Target.Output!.Sha256!, JsonSerializer.Serialize(report));
        var old = row.Target;
        var surgery = new AgentHistorySurgery(_ => session, null, _ => throw new Exception());
        Assert.True(surgery.EditMessage(session.Agent.Id, old.Id, "0123456789", null));
        Assert.Null(session.Conversation[^1].OutputReceipt);
        Assert.False(session.EfficiencySnapshot().Contains(old));
    }

    private static AgentSession Session() => new()
    {
        Agent = new Agent { Id = new("abcd1234"), Name = "secret", ProfileId = "test" },
        Profile = new AgentProfile { Id = "test" },
    };

    private static void Batch(AgentSession session, string name, int size, long? ms, params CallOutcome[] outcomes)
    {
        var messages = session.Conversation;
        messages.Add(new ChatMessage
        {
            Id = messages.Count + 1, Role = ChatRole.Assistant, Content = "secret",
            ToolCalls = outcomes.Select(_ => new ToolCall { Id = "call_0", Name = name, ArgumentsJson = "secret" }).ToList(),
            Evidence = new(1, CallOutcome.Generation, RemovedDuplicates: 0, LengthLimit: false)
        });
        foreach (var outcome in outcomes)
            messages.Add(new ChatMessage
            {
                Id = messages.Count + 1, Role = ChatRole.Tool, ToolCallId = "call_0", Content = new string('x', size),
                DurationMs = ms, Evidence = new(1, outcome, size, size)
            });
    }

    [Fact]
    public void DamagedGenerationDoesNotRemovePairedToolMeasurements()
    {
        var session = Session();
        Batch(session, "shell", 10, 55, CallOutcome.Timeout);
        session.Conversation[0].Evidence = null;
        var snapshot = session.EfficiencySnapshot();
        Assert.Equal(1, Assert.Single(snapshot.Points).Position);
        Assert.Equal(55, Assert.Single(AgentEfficiencyReport.Build(snapshot).Findings).Target.DurationMs);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void IncompleteTailStillReportsTheTwoMeasuredSkips(int missing)
    {
        var session = Session();
        Batch(session, "shell", 3, 10, CallOutcome.Timeout,
            CallOutcome.SkippedFailure, CallOutcome.SkippedFailure, CallOutcome.SkippedFailure);
        session.Conversation[missing].Evidence = null;
        var row = Assert.Single(AgentEfficiencyReport.Build(session.EfficiencySnapshot()).Findings);
        Assert.Contains("пропущено не менее 2", row.Detail);
        Assert.Contains("неполные данные", row.Detail);
    }

    [Fact]
    public void AttachmentRemainsReachableWhenMarkerOutweighsSavings()
    {
        var session = Session();
        Batch(session, "shell", 180, 11, CallOutcome.None);
        var reply = session.Conversation[^1];
        reply.Evidence = new(1, CallOutcome.None, 100, 180);
        reply.OutputReceipt = OutputReceipt.FromSave("att_20261216-131415-000_abcdef01.txt",
            new string('x', 100), reply.Content);
        var row = Assert.Single(AgentEfficiencyReport.Build(session.EfficiencySnapshot()).Findings);
        Assert.Single(row.Outputs!);
        Assert.Contains("100 → 180", row.Detail);
        Assert.DoesNotContain("Сокращено", row.Detail);
    }

    [Fact]
    public void TimeoutAndThreeConsequencesAreOneFindingDespiteReusedCallId()
    {
        var session = Session();
        Batch(session, "shell", 10, 55, CallOutcome.None, CallOutcome.Timeout,
            CallOutcome.SkippedFailure, CallOutcome.SkippedFailure, CallOutcome.SkippedFailure);
        Batch(session, "shell", 10, 11, CallOutcome.None);
        var report = AgentEfficiencyReport.Build(session.EfficiencySnapshot());
        var item = Assert.Single(report.Findings);
        Assert.Equal(2, item.Target.Position);
        Assert.Equal(3, item.Target.Id);
        Assert.Contains("пропущено 3", item.Detail);
        Assert.Contains("55 мс", item.Detail);
        Assert.DoesNotContain("secret", JsonSerializer.Serialize(report));
        Assert.DoesNotContain("call_0", JsonSerializer.Serialize(report));
    }

    [Fact]
    public void RepeatedFailuresAggregateOnlyWithinToolAndLinkToLatestCause()
    {
        var session = Session();
        Batch(session, "shell", 10, 11, CallOutcome.Timeout, CallOutcome.SkippedFailure);
        Batch(session, "write_file", 10, 22, CallOutcome.Timeout, CallOutcome.SkippedFailure);
        Batch(session, "shell", 10, 33, CallOutcome.Timeout, CallOutcome.SkippedFailure, CallOutcome.SkippedFailure);
        var report = AgentEfficiencyReport.Build(session.EfficiencySnapshot());
        Assert.Equal(2, report.Findings.Count);
        var item = report.Findings[0];
        Assert.Equal(8, item.Target.Id);
        Assert.Contains("пропущено 3", item.Detail);
        Assert.Contains("33 мс", item.Detail);
        Assert.Contains("пропущено 1", report.Findings[1].Detail);
    }

    [Fact]
    public void AGlobalQueuePositionIsSuppressedUntilThePreviousProjectReleasesTheSameId()
    {
        var wait = new SlotWait("secret", true, 3);
        Assert.Null(AgentEfficiencyReport.Wait(wait, false, active: false, otherActive: true));
        Assert.Null(AgentEfficiencyReport.Wait(wait, false, active: true, otherActive: true));
        var retry = AgentEfficiencyReport.Wait(wait, true, active: true, otherActive: true);
        Assert.Contains("повтор", retry);
        Assert.DoesNotContain("шлюз", retry);
        Assert.Contains("шлюз", AgentEfficiencyReport.Wait(wait, false, active: true, otherActive: false));
    }

    [Fact]
    public void QueueAndRetryAreIndependentAndHaveNoInventedDuration()
    {
        var wait = AgentEfficiencyReport.Wait(new SlotWait("secret", false, 4), true);
        Assert.Contains("Shoggoth", wait);
        Assert.Contains("повтор", wait);
        Assert.DoesNotContain("сек", wait);
        Assert.DoesNotContain("secret", wait);
        Assert.Contains("шлюз", AgentEfficiencyReport.Wait(new("secret", true, 1), false));
        Assert.Null(AgentEfficiencyReport.Wait(null, false));
    }

    [Theory]
    [InlineData(2, 50000, 10000, "shell", 0)]
    [InlineData(3, 49999, 9999, "shell", 0)]
    [InlineData(3, 50000, 9999, "shell", 1)]
    [InlineData(3, 49999, 10000, "shell", 1)]
    [InlineData(3, 50000, 10000, "shell", 2)]
    [InlineData(3, 50000, 10000, "secret", 0)]
    public void ThresholdsAreInclusiveOnlyForTheSameKnownTool(int count, int size, int ms, string name, int expected)
    {
        var session = Session();
        for (var i = 0; i < count; i++) Batch(session, name, size, ms, CallOutcome.None);
        Batch(session, "grep", 50000, 10000, CallOutcome.None);
        var snapshot = session.EfficiencySnapshot();
        var report = AgentEfficiencyReport.Build(snapshot);
        Assert.Equal(expected, report.Findings.Count);
        Assert.All(report.Findings, f => Assert.False(f.Hypothesis));
        Assert.DoesNotContain("secret", JsonSerializer.Serialize(snapshot));
        var experimental = AgentEfficiencyReport.Build(snapshot, hypotheses: true);
        Assert.Equal(expected, experimental.Findings.Count(f => f.Hypothesis));
    }

    [Fact]
    public void WindowAndEditInvalidateLinksEvenWithUnchangedLength()
    {
        var session = Session();
        Batch(session, "write_file", 3, null, CallOutcome.Denied);
        var previous = session.EfficiencySnapshot();
        var item = Assert.Single(AgentEfficiencyReport.Build(previous).Findings);
        Assert.Contains("—", item.Detail);
        var surgery = new AgentHistorySurgery(_ => session, null, _ => throw new Exception());
        Assert.True(surgery.EditMessage(session.Agent.Id, 2, "xyz", null));
        Assert.False(session.EfficiencySnapshot().Contains(item.Target));
        Assert.Single(AgentEfficiencyReport.Build(previous).Findings);
        Assert.Empty(AgentEfficiencyReport.Build(session.EfficiencySnapshot()).Findings);
        Batch(session, "shell", 0, 0, CallOutcome.Timeout);
        for (var i = 0; i < 499; i++) session.Conversation.Add(new() { Id = i + 10, Role = ChatRole.User });
        var snapshot = session.EfficiencySnapshot();
        Assert.Equal(500, snapshot.Window);
        Assert.Empty(AgentEfficiencyReport.Build(snapshot).Findings);
    }

    [Fact]
    public void CapIsNotALargeSavedOutputAndZeroIsAMeasurement()
    {
        var session = Session();
        for (var i = 0; i < 3; i++)
        {
            Batch(session, "shell", 2048, 0, CallOutcome.None);
            session.Conversation[^1].Evidence = new(1, CallOutcome.None, 50_000, 2048);
        }
        var report = AgentEfficiencyReport.Build(session.EfficiencySnapshot(), hypotheses: true);
        var cap = Assert.Single(report.Findings);
        Assert.False(cap.Hypothesis);
        Assert.Contains("50000 → 2048", cap.Detail);
        Assert.Contains("3/3", report.Sample);
        Batch(session, "write_file", 0, 0, CallOutcome.Operation);
        var reason = AgentEfficiencyReport.Build(session.EfficiencySnapshot()).Findings[0];
        Assert.Contains("0 мс", reason.Detail);
        var surgery = new AgentHistorySurgery(_ => session, null, _ => throw new Exception());
        Assert.Equal(TruncateFailure.None, surgery.TruncateFrom(session.Agent.Id, reason.Target.Id));
        Assert.False(session.EfficiencySnapshot().Contains(reason.Target));
        Assert.Single(AgentEfficiencyReport.Build(session.EfficiencySnapshot()).Findings);
        session.Conversation.Clear();
        session.Conversation.Add(new() { Id = 13, Role = ChatRole.System });
        Assert.Empty(AgentEfficiencyReport.Build(session.EfficiencySnapshot()).Findings);
    }

    [Fact]
    public void UntrustedToolsAndUnpairedSkippedRepliesNeverLeakOrAttachToAnEarlierCall()
    {
        var session = Session();
        Batch(session, "secret", 50, null, CallOutcome.UnknownTool);
        Batch(session, "shell", 50, null, CallOutcome.SkippedFailure);
        var report = AgentEfficiencyReport.Build(session.EfficiencySnapshot());
        var finding = Assert.Single(report.Findings);
        Assert.DoesNotContain("secret", JsonSerializer.Serialize(report));
        Assert.DoesNotContain("пропущено", finding.Detail);
        session.Conversation[1].ToolCallId = "other";
        Assert.Empty(AgentEfficiencyReport.Build(session.EfficiencySnapshot()).Findings);
    }

    [Fact]
    public async Task JournalRejectsUntrustedInputsAndDoesNotEstimateFromGenerations()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            const string agent = "abcd1234";
            var folder = directory.CreateSubdirectory($"agents/{agent}");
            var path = Path.Combine(folder.FullName, "turns.json");
            var good = new { Id = Guid.NewGuid(), AgentId = agent, StartedAt = DateTimeOffset.UtcNow,
                Outcome = "succeeded", LocalWaitMs = 10, ServerRetries = 2,
                Generations = new[] { new { ServerRetries = 800 } } };
            var conflict = good with { Id = Guid.NewGuid() };
            var reader = new TurnEvidenceReader(directory.FullName);
            foreach (var invalid in new[] { "{", """{"Version":2,"Turns":[]}""",
                         JsonSerializer.Serialize(new[]{good with { AgentId = "secret" }}),
                         JsonSerializer.Serialize(new[]{good with { LocalWaitMs = -1 }}),
                         JsonSerializer.Serialize(Enumerable.Repeat(good, 101)) })
            {
                File.WriteAllText(path, invalid);
                var broken = await reader.ReadAsync(agent, default);
                Assert.False(broken.Available);
                Assert.DoesNotContain("secret", JsonSerializer.Serialize(broken));
            }
            var rows = new[] { good, good, conflict, conflict with { LocalWaitMs = 20 },
                good with { Id = Guid.NewGuid(), Outcome = "canceled" },
                good with { Id = Guid.NewGuid(), Outcome = "incomplete" },
                good with { Id = Guid.NewGuid(), Outcome = "unknown" } };
            foreach (var text in new[] { JsonSerializer.Serialize(rows),
                JsonSerializer.Serialize(new { Version = 1, Turns = rows }) })
            {
                File.WriteAllText(path, text);
                var summary = await reader.ReadAsync(agent, default);
                Assert.True(summary.Available);
                Assert.True(summary.Warning);
                Assert.Equal(1, summary.Count);
                Assert.Contains("2", summary.Detail);
                Assert.Contains("10 мс", summary.Detail);
                Assert.DoesNotContain("800", summary.Detail);
            }
            Assert.False((await reader.ReadAsync("../abcd1234", default)).Available);
            using (var stream = File.OpenWrite(path)) stream.SetLength(8 * 1024 * 1024 + 1);
            Assert.False((await reader.ReadAsync(agent, default)).Available);
            using var cancel = new CancellationTokenSource();
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reader.ReadAsync(agent, cancel.Token));
        }
        finally { directory.Delete(recursive: true); }
    }
}
