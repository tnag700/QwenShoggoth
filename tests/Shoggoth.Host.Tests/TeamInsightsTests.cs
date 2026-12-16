using Shoggoth.Core.Chat;
using Shoggoth.Core.Slots;

namespace Shoggoth.Host.Tests;

public class TeamInsightsTests
{
    [Fact]
    [Trait("Priority", "P1")]
    public void ComplementaryPartialAnswersDoNotCreateAFullyMeasuredAnswer()
    {
        var row = TeamInsights.Measure("one", null, [
            new() { Role = ChatRole.Assistant, Usage = new(12, 0) { HasPrompt = true, HasCompletion = false } },
            new() { Role = ChatRole.Assistant, Usage = new(0, 0) { HasPrompt = false, HasCompletion = true } },
            new() { Role = ChatRole.Tool, Usage = new(100, 100), DurationMs = -1 },
            new() { Role = ChatRole.User, DurationMs = 7 }
        ], [], null);

        Assert.Equal((2, 0), (row.Answers, row.Measured));
        Assert.Equal((1, 1), (row.InputCount, row.OutputCount));
        Assert.Equal(12L, row.Input);
        Assert.Equal(0L, row.Output);
        Assert.Equal((1, 0), (row.Tools, row.Timed));
        Assert.Null(row.WorkMs);
    }

    [Fact]
    public void SeparatesCurrentAssignmentFromVisibleHistory()
    {
        ChatMessage[] history = [
            new() { Role = ChatRole.Assistant, Usage = new(0, 0) { HasPrompt = true, HasCompletion = true } },
            new() { Role = ChatRole.Assistant, Usage = new(10, 4) },
            new() { Role = ChatRole.Assistant },
            new() { Role = ChatRole.User, Content = "private" }
        ];
        var row = TeamInsights.Measure("one", "New", history, [], null);
        Assert.Equal("New", row.CurrentTask);
        Assert.Equal((3, 2), (row.Answers, row.Measured));
        Assert.Equal(10L, row.Input);
        Assert.Equal(4L, row.Output);
        Assert.DoesNotContain("private", row.ToString());
        var compacted = TeamInsights.Measure("one", "Next", [history[2]], [], null);
        Assert.Null(compacted.Input);
        Assert.Null(compacted.Output);
        Assert.Equal(0L, TeamInsights.Measure("one", null, [history[0]], [], null).Input);
    }

    [Fact]
    public void PartialCountersAreSummedIndependentlyAndUnconfirmedZerosAreUnknown()
    {
        var row = TeamInsights.Measure("one", null, [
            new() { Role = ChatRole.Assistant, Usage = new(0, 0) },
            new() { Role = ChatRole.Assistant, Usage = new(0, 7) { HasPrompt = false, HasCompletion = true } }
        ], [], null);
        Assert.Null(row.Input);
        Assert.Equal(7, row.Output);
        Assert.Equal((0, 1), (row.InputCount, row.OutputCount));
        Assert.Equal(0, row.Measured);
    }

    [Fact]
    public void CountsWorkAndZeroButSkipsUnknownToolTime()
    {
        var row = TeamInsights.Measure("one", null, [
            new() { Role = ChatRole.Tool, DurationMs = 22 },
            new() { Role = ChatRole.Tool, DurationMs = 22 },
            new() { Role = ChatRole.Tool, DurationMs = 0 },
            new() { Role = ChatRole.Tool }
        ], [], null);
        Assert.Equal((3, 4), (row.Timed, row.Tools));
        Assert.Equal(44L, row.WorkMs);
        Assert.Null(TeamInsights.Measure("one", null, [], [], null).WorkMs);
    }

    [Fact]
    public void LeasesAreSeparateFromGatewayWaitAndFilteredByAgent()
    {
        var usage = new SlotUsageTracker();
        usage.Acquire("one", "same", 2);
        usage.Acquire("two", "same", 2);
        var leases = usage.List();
        var one = TeamInsights.Measure("one", null, [], leases, new("same", true, 3));
        var two = TeamInsights.Measure("two", null, [], leases, null);
        var planned = TeamInsights.Measure("three", null, [], leases, new("same", false, 1));
        Assert.Equal("same", Assert.Single(one.Leases));
        Assert.Equal("same", Assert.Single(two.Leases));
        Assert.Equal(3, one.Wait?.Position);
        Assert.Null(two.Wait);
        Assert.Empty(planned.Leases);
        Assert.False(planned.Wait?.Gateway);
    }
}
