using Shoggoth.Core.Chat;

namespace Shoggoth.Host.Tests;

public class MessageViewPairTests
{
    [Fact]
    public void SameIdResolvesByPositionWithinTheOwningAnswerInBothDirections()
    {
        ChatMessage first = new() { Id = 1, Role = ChatRole.Assistant,
            ToolCalls = [new() { Id = "call_0", Name = "read_file" }] };
        ChatMessage answer = new() { Id = 3, Role = ChatRole.Assistant, ToolCalls =
            [new() { Id = "call_0", Name = "shell" }, new() { Id = "call_0", Name = "write_file" }] };
        ChatMessage Result(int id) => new() { Id = id, Role = ChatRole.Tool, ToolCallId = "call_0" };
        ChatMessage[] history = [first, Result(2), answer, Result(4), Result(5)];
        var match = ToolMessagePair.ByResult(history, history[4]);
        Assert.NotNull(match);
        Assert.Same(answer, match.Owner);
        Assert.Equal("write_file", match.Call.Name);
        Assert.Same(history[4], ToolMessagePair.ByCall(history, answer, 1)?.Result);
        Assert.Same(history[3], ToolMessagePair.ByCall(history, answer, 0)?.Result);
        Assert.Same(history[1], ToolMessagePair.ByCall(history, first, 0)?.Result);
        Assert.Null(ToolMessagePair.ByResult(history[3..], history[4]));
        history[3].Role = ChatRole.User;
        Assert.Null(ToolMessagePair.ByResult(history, history[4]));
        Assert.Null(ToolMessagePair.ByCall(history, answer, 1));
        history[3].Role = ChatRole.Tool;
        history[4].ToolCallId = "other";
        Assert.Null(ToolMessagePair.ByCall(history, answer, 1));
        Assert.Null(ToolMessagePair.ByResult(history, history[4]));
    }
}
