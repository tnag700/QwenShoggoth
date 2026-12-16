using Shoggoth.Core.Slots;
using System.Text.Json;

namespace Shoggoth.Host.Tests;

public class QueueReplayTests
{
    [Fact]
    [Trait("Priority", "P0")]
    public async Task CapacityJumpGrantsInPriorityOrderAndCancelFillsOnlyOneVacancy()
    {
        var result = await QueueReplay.RunAsync(Case("""
            ["acquire",1,0],["acquire",3,4],["acquire",2,4],["acquire",4,9],["acquire",5,0],
            ["capacity",3],["cancel",2]
            """, "4,3,2,1", active: 3));

        Assert.Equal([4, 3, 2, 1], result.Grants);
        Assert.Equal(3, result.Active);
        Assert.True(result.Matches);
        var replay = await QueueReplay.RunAsync(result.Json);
        Assert.True(replay.Matches);
        Assert.Equal(result.Grants, replay.Grants);
    }

    [Fact]
    [Trait("Priority", "P1")]
    public async Task ActiveCountAloneCanFailAnOtherwiseMatchingReplay()
    {
        var result = await QueueReplay.RunAsync(Case("""["capacity",1],["acquire",7,1]""", "7", active: 0));
        Assert.Null(result.Mismatch);
        Assert.Equal(1, result.Active);
        Assert.Equal(0, result.ExpectedActive);
        Assert.False(result.Matches);
    }

    [Fact]
    [Trait("Priority", "P1")]
    public async Task AcceptsExactly256StepsAnd64KiBButRejectsOneExtraByte()
    {
        var steps = string.Join(",", Enumerable.Repeat("""["capacity",0]""", 256));
        var json = Case(steps).PadRight(65_536);
        Assert.True((await QueueReplay.RunAsync(json)).Matches);
        await Assert.ThrowsAsync<JsonException>(() => QueueReplay.RunAsync(json + " "));
    }

    static string Case(string steps, string grants = "", int active = 0) =>
        $$"""{"version":1,"steps":[{{steps}}],"expected":[{{grants}}],"active":{{active}}}""";

    [Fact]
    public async Task ZeroCapacityThenFifoByPriorityAndCancellation()
    {
        var result = await QueueReplay.RunAsync(QueueReplay.Example);
        Assert.True(result.Matches);
        Assert.Equal([2, 3, 1], result.Grants);
        Assert.Equal(0, result.Active);
        Assert.True((await QueueReplay.RunAsync(result.Json)).Matches);
    }

    [Fact]
    public async Task ShrinkDoesNotRevokeOrWakeEarly()
    {
        var result = await QueueReplay.RunAsync(Case("""
            ["capacity",2],["acquire",1,0],["acquire",2,0],["capacity",0],
            ["acquire",3,1],["release",1],["release",2],["cancel",3],["capacity",1]
            """, "1,2"));
        Assert.True(result.Matches);
    }

    [Fact]
    public async Task CancellationJustAfterGrantReleasesOnlyItsLease()
    {
        var result = await QueueReplay.RunAsync(Case("""
            ["acquire",1,2],["acquire",2,1],["capacity",1],["cancel",1],["release",2]
            """, "1,2"));
        Assert.True(result.Matches);
        Assert.Equal(0, result.Active);
        await Assert.ThrowsAsync<JsonException>(() => QueueReplay.RunAsync(Case("""["capacity",0]""", "1,1")));
    }

    [Fact]
    public async Task ShowsFirstMismatchAndRemainingLeases()
    {
        var result = await QueueReplay.RunAsync(Case("""["capacity",1],["acquire",7,1]""", "8"));
        Assert.False(result.Matches);
        Assert.Equal(1, result.Mismatch);
        Assert.Equal(1, result.Active);
    }

    [Theory]
    [InlineData("[\"acquire\",2,0],[\"acquire\",2,0]")]
    [InlineData("[\"release\",3]")]
    [InlineData("[\"model\",1]")]
    [InlineData("[\"gpu\",1]")]
    [InlineData("[\"capacity\",-1]")]
    [InlineData("[\"capacity\",1,2]")]
    [InlineData("[\"cancel\",9]")]
    public async Task RejectsInvalidOperations(string steps) =>
        await Assert.ThrowsAsync<JsonException>(() => QueueReplay.RunAsync(Case(steps)));

    [Fact]
    public async Task RejectsUnknownAndOversizeData()
    {
        var json = Case("""["capacity",0]""");
        foreach (var invalid in new[] {
            json.Replace("version\":1", "version\":2"),
            json.Replace("version", "extra\":0,\"version"),
            json.Replace("version", "version\":1,\"version"),
            new string(' ', 65537) + json,
            Case(string.Join(",", Enumerable.Repeat("[\"capacity\",0]", 257))),
            Case(new string('[', 10) + new string(']', 10))
        })
            await Assert.ThrowsAnyAsync<JsonException>(() => QueueReplay.RunAsync(invalid));
    }

    [Fact]
    public async Task ARealCancellationRaceReturnsThePermit()
    {
        for (var i = 0; i < 32; i++)
        {
            var gate = new PriorityGate(1);
            await gate.AcquireAsync(0);
            using var cancel = new CancellationTokenSource();
            var waiter = gate.AcquireAsync(0, cancel.Token);
            await Task.WhenAll(Task.Run(gate.Release), Task.Run(() => cancel.Cancel()));
            try { await waiter.WaitAsync(TimeSpan.FromSeconds(1)); gate.Release(); }
            catch (OperationCanceledException) { }
            Assert.Equal(0, gate.Active);
            Assert.Equal(0, gate.WaitCount);
        }
    }
}
