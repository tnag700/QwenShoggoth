using Shoggoth.Core.Agents;
using Shoggoth.Core.Board;
using Shoggoth.Core.Chat;
using Shoggoth.Core.Testing;
using Shoggoth.Core.Tools;
using Xunit;

namespace Shoggoth.Core.Tests;

public sealed class DeliveryReportTests
{
    [Theory]
    [InlineData(false, null, true, "Сборка")]
    [InlineData(true, null, true, "запуска")]
    [InlineData(true, false, true, "запуска")]
    [InlineData(false, false, true, "запуска")]
    [InlineData(true, true, false, "задач")]
    public void RefusalUsesEvidenceEvenIfAgentDeclaresVictory(bool build, bool? runtime, bool done, string reason)
    {
        var proof = new BuildProof("a123", build, "диагностика", runtime);
        var text = DeliveryReport.Format("Готово!\nВсе тесты прошли.", proof, done);
        Assert.StartsWith("Результат не принят", text);
        Assert.Contains(reason, text);
        Assert.Contains("Комментарий агента", text);
        Assert.Contains("Готово!", text);
        Assert.Contains("Все тесты прошли.", text);
    }

    [Fact]
    public void AcceptedUsesArtifactFingerprintIndependentlyOfAgentText()
    {
        var proof = new BuildProof("deadbeef", true, "OK", true, "0123456789abcdef");
        var text = DeliveryReport.Format("Не знаю.", proof, true);
        Assert.StartsWith("Результат принят", text);
        Assert.Contains("0123456789ab", text);
        Assert.Contains("Комментарий агента", text);
        Assert.Contains("Не знаю.", text);
    }

    [Fact]
    public async Task NoRawFinalTextCanEscapeBeforeEvidenceDecision()
    {
        var calls = 0;
        var client = new ScriptedLlmClient().EnqueueText("  ").EnqueueText("Всё ", "работает");
        var request = Request(client, text =>
        {
            calls++;
            Assert.Equal("Всё работает", text);
            return DeliveryReport.Format(text, null, true);
        });
        var events = await Collect(request);
        Assert.Equal(1, calls);
        var text = Assert.Single(events.OfType<TokenEvent>()).Text;
        Assert.StartsWith("Результат не принят", text);
        Assert.Contains("проверки", text);
        Assert.Equal(text, Assert.Single(request.Conversation).Content);
        Assert.Equal(text, Assert.Single(events.OfType<AssistantMessageEvent>()).Message.Content);
        Assert.Equal(text, Assert.Single(events.OfType<AgentDoneEvent>()).FinalText);
    }

    [Fact]
    public async Task ToolMessageIsUnchangedAndOnlyFinalTextIsPrepared()
    {
        var client = new ScriptedLlmClient().EnqueueTextWithToolCall("В работе", "echo", "{}", "first")
            .EnqueueText("Ответ");
        var request = Request(client, text => "Проверено. " + text);
        var events = await Collect(request);
        Assert.Equal("В работе", request.Conversation[0].Content);
        Assert.Equal("first", Assert.Single(request.Conversation[0].ToolCalls).Id);
        Assert.Equal(ChatRole.Tool, request.Conversation[1].Role);
        Assert.Equal("first", request.Conversation[1].ToolCallId);
        Assert.Equal("Проверено. Ответ", request.Conversation[2].Content);
        Assert.Equal(["В работе", "Проверено. Ответ"], events.OfType<TokenEvent>().Select(e => e.Text));
    }

    [Fact]
    public async Task FailureToCheckDoesNotPublishFallbackFromModel()
    {
        var client = new ScriptedLlmClient().EnqueueText("Успех");
        var request = Request(client, _ => throw new InvalidOperationException("Проверка недоступна"));
        var events = new List<AgentEvent>();
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var e in new AgentLoop().RunAsync(request)) events.Add(e);
        });
        Assert.Empty(request.Conversation);
        Assert.DoesNotContain(events, e => e is TokenEvent or AssistantMessageEvent or AgentDoneEvent);
    }

    [Fact]
    public async Task TerminalCallNeverCreatesFinalReport()
    {
        const string args = """{"to":"x","text":"y"}""";
        var client = new ScriptedLlmClient().EnqueueToolCall(TerminalTools.SendMessage, args);
        var events = await Collect(Request(client, _ => throw new InvalidOperationException()));
        Assert.Empty(events.OfType<TokenEvent>());
        Assert.Null(Assert.Single(events.OfType<AgentDoneEvent>()).FinalText);
        Assert.Equal(args, Assert.Single(events.OfType<TerminalToolCalledEvent>()).ArgumentsJson);
    }

    [Fact]
    public async Task NoCallbackPreservesOriginalDeltasAndFinal()
    {
        var events = await Collect(Request(new ScriptedLlmClient().EnqueueText("a", "b"), null));
        Assert.Equal(["a", "b"], events.OfType<TokenEvent>().Select(e => e.Text));
        Assert.Equal("ab", Assert.Single(events.OfType<AgentDoneEvent>()).FinalText);
    }

    private static AgentLoopRequest Request(ScriptedLlmClient client, Func<string, string>? report) => new()
    {
        Llm = client,
        Conversation = [],
        Context = new ToolContext { AgentId = AgentId.New() },
        PrepareFinalReport = report,
    };

    private static async Task<List<AgentEvent>> Collect(AgentLoopRequest request)
    {
        var events = new List<AgentEvent>();
        await foreach (var e in new AgentLoop().RunAsync(request)) events.Add(e);
        return events;
    }
}
