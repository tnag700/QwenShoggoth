using Shoggoth.Core.Board;
using Shoggoth.Core.Events;
using Shoggoth.Core.Serialization;
using Shoggoth.Infrastructure.Storage;
using System.Text.Json;
using Shoggoth.Core.Review;
using Shoggoth.Core.Specifications;
using BoardStatus = Shoggoth.Core.Board.TaskStatus;

namespace Shoggoth.Core.Tests;

public sealed class SpecificationEvidenceTests
{
    [Fact]
    public async Task G4_ContradictedNeighbourNeedsANewSuccessOnTheSameInputs()
    {
        using var f = new SpecFixture();
        var a = f.Test with { Test = "A.Fast" };
        var b = f.Test with { Test = "Neighbour" };
        var nodes = f.Doc.Nodes;
        f.Save(new(1, nodes.SetItem(2, nodes[2] with { Tests = [a, b] })));
        var s = f.Service;
        var first = s.Begin(b);
        var old = Run(b) with { Comparison = new("Passed", "Passed", []) };
        s.Finish(first, old);
        var second = s.Begin(a);
        var newer = Run(a);
        s.Finish(second, newer);
        var checks = await s.VerifyAsync(_ => Task.FromResult(true), _ => [newer, old]);
        Assert.True(checks[("K", a)].Passed);
        Assert.False(checks[("K", b)].Passed);
        var other = newer with { Inputs = newer.Inputs with { Task = "other" } };
        Assert.True((await s.VerifyAsync(_ => Task.FromResult(true), _ => [other, old]))[("K", b)].Passed);
        var third = s.Begin(b);
        var rerun = old with { At = DateTimeOffset.UtcNow };
        s.Finish(third, rerun);
        Assert.True((await s.VerifyAsync(_ => Task.FromResult(true), _ => [rerun, newer, old]))[("K", b)].Passed);
    }

    [Fact]
    public async Task G3_VerificationTimeBelongsToEachInput()
    {
        using var f = new SpecFixture();
        var second = f.Test with { TaskId = f.Kanban.Create("Second").Id };
        f.Kanban.Move(second.TaskId, BoardStatus.Review, "human");
        var nodes = f.Doc.Nodes;
        f.Save(new(1, nodes.SetItem(2, nodes[2] with { Tests = [f.Test, second] })));
        var history = new Dictionary<string, RegressionAttempt>();
        foreach (var t in new[] { f.Test, second })
            f.Service.Finish(f.Service.Begin(t), history[t.TaskId] = Run(t));
        var starts = new Dictionary<string, DateTimeOffset>();
        var checks = await f.Service.VerifyAsync(async inputs =>
        {
            starts[inputs.TaskId] = DateTimeOffset.UtcNow;
            await Task.Delay(20);
            return true;
        }, id => [history[id]]);
        Assert.All(checks, pair => Assert.True(pair.Value.CheckedAt <= starts[pair.Key.Test.TaskId]));
        Assert.NotEqual(checks[("K", f.Test)].CheckedAt, checks[("K", second)].CheckedAt);
    }

    [Fact]
    public async Task G6_FourFileRotationsKeepLocalHistoryOnly()
    {
        using var f = new SpecFixture();
        f.Save(f.Doc);
        var id = f.Service.Begin(f.Test);
        var result = Run(f.Test);
        var dir = Path.Combine(Path.GetDirectoryName(f.Path)!, "review");
        using var log = new FileEventLog(new JsonFileStore(dir), maxFileSizeBytes: 1);
        log.Append(new DomainEvent { Type = DomainEventTypes.RegressionChecked,
            PayloadJson = JsonSerializer.Serialize(result, DomainJson.Options) });
        f.Service.Finish(id, result);
        RegressionAttempt[] History(string taskId) => log.Read()
            .Where(e => e.Type == DomainEventTypes.RegressionChecked)
            .Select(e => JsonSerializer.Deserialize<RegressionAttempt>(e.PayloadJson, DomainJson.Options)!)
            .Where(a => a.Inputs.TaskId == taskId).ToArray();
        Assert.True((await f.Service.VerifyAsync(_ => Task.FromResult(true), History))[("K", f.Test)].Passed);
        for (var i = 0; i < 4; i++)
        {
            await Task.Delay(20); // Архивы именуются с точностью до миллисекунд.
            log.Append(new DomainEvent { Type = "other" });
        }
        Assert.Empty(History("T-1"));
        var restarted = f.Open();
        Assert.Single(restarted.Snapshot.Attempts);
        Assert.False((await restarted.VerifyAsync(_ => Task.FromResult(true), History))[("K", f.Test)].Passed);
    }

    [Fact]
    public async Task G3_ChangedDependencyAndNewerAttemptDuringVerificationCannotReturnPass()
    {
        using var f = new SpecFixture();
        f.Save(f.Doc);
        var s = f.Service;
        var first = s.Begin(f.Test);
        var run = Run(f.Test);
        s.Finish(first, run);
        var status = await s.VerifyAsync(_ =>
        {
            s.Begin(f.Test);
            return Task.FromResult(true);
        }, _ => [run]);
        Assert.False(status[("K", f.Test)].Passed);
        var next = s.Begin(f.Test);
        run = Run(f.Test);
        s.Finish(next, run);
        var nodes = f.Doc.Nodes;
        f.Save(new(1, nodes.SetItem(1, nodes[1] with { DependsOn = ["X"] })));
        s.SetReviewed(s.Snapshot.Revision, "K", true);
        var stale = await s.VerifyAsync(_ => Task.FromResult(true), _ => [run]);
        Assert.False(stale[("K", f.Test)].Passed);
        Assert.Contains("R → K", stale[("K", f.Test)].Reason);
    }

    [Fact]
    public async Task G4_MismatchedFileNameAndUnexpectedJournalNeverCertify()
    {
        using var f = new SpecFixture();
        f.Save(f.Doc);
        var s = f.Service;
        var attempt = s.Begin(f.Test);
        var run = Run(f.Test);
        Assert.Throws<InvalidOperationException>(() => s.Finish(attempt, run with { At = DateTimeOffset.UtcNow.AddMinutes(-1) }));
        Assert.Throws<InvalidOperationException>(() => s.Finish(attempt, run with { File = "tests/B.cs" }));
        Assert.Throws<InvalidOperationException>(() => s.Finish(attempt, run with { Test = "Other" }));
        s.Finish(attempt, run);
        var check = await s.VerifyAsync(_ => Task.FromResult(true), _ => [run with { Test = "Other" }]);
        Assert.False(check[("K", f.Test)].Passed);
        Assert.False((await s.VerifyAsync(_ => throw new IOException(), _ => [run]))[("K", f.Test)].Passed);
        Assert.False((await s.VerifyAsync(_ => Task.FromResult(true), _ => throw new IOException()))[("K", f.Test)].Passed);
    }

    private static RegressionAttempt Run(SpecTest test, string before = "Failed", string after = "Passed") =>
        new(new(test.TaskId, "base", "task", "agent", "config"), DateTimeOffset.UtcNow, test.File, test.Test,
            new(before, after, ["Neighbour"]), "DO NOT COPY THIS LOG");

    [Fact]
    public async Task G3_ChangeDuringRun_PreservesHistoricalEvidence_AndDoesNotCertifyRevertedText()
    {
        using var f = new SpecFixture();
        f.Save(f.Doc);
        var s = f.Service;
        var id = s.Begin(f.Test);
        f.Save(f.Edit("30 s"));
        var result = Run(f.Test);
        s.Finish(id, result);
        f.Save(f.Doc);
        var status = await s.VerifyAsync(_ => Task.FromResult(true), _ => [result]);
        Assert.False(status[("K", f.Test)].Passed);
        Assert.Contains("S → R → K", status[("K", f.Test)].Reason);
        Assert.DoesNotContain("DO NOT COPY", File.ReadAllText(f.Path));
        Assert.Single(f.Open().Snapshot.Attempts);
    }

    [Fact]
    public async Task G3_UnrelatedEditReferenceAndTagsKeepProof_BranchAndMidCheckEditInvalidate()
    {
        using var f = new SpecFixture();
        f.Save(f.Doc);
        var s = f.Service;
        var id = s.Begin(f.Test);
        var result = Run(f.Test, "Passed");
        s.Finish(id, result);
        var nodes = f.Doc.Nodes;
        f.Save(new(1, nodes.SetItem(3, nodes[3] with { Title = "Other!" })
            .SetItem(0, nodes[0] with { Tags = ["tag"], References = ["X"] })));
        Assert.True((await s.VerifyAsync(_ => Task.FromResult(true), _ => [result]))[("K", f.Test)].Passed);
        Assert.False((await s.VerifyAsync(_ => Task.FromResult(false), _ => [result]))[("K", f.Test)].Passed);
        var late = await s.VerifyAsync(_ => { f.Save(f.Edit("30 s")); return Task.FromResult(true); }, _ => [result]);
        Assert.False(late[("K", f.Test)].Passed);
    }

    [Fact]
    public async Task G4_CancelledAttemptWinsOverLateSuccess_SkippedTestDoesNotCount()
    {
        using var f = new SpecFixture();
        f.Save(f.Doc);
        var s = f.Service;
        var first = s.Begin(f.Test);
        var second = s.Begin(f.Test);
        s.Finish(second, null);
        var result = Run(f.Test);
        s.Finish(first, result);
        Assert.False((await s.VerifyAsync(_ => Task.FromResult(true), _ => [result]))[("K", f.Test)].Passed);
        var third = s.Begin(f.Test);
        var skipped = Run(f.Test, after: "NotExecuted");
        s.Finish(third, skipped);
        Assert.False((await s.VerifyAsync(_ => Task.FromResult(true), _ => [skipped]))[("K", f.Test)].Passed);
        Assert.Equal("Neighbour", Assert.Single(s.Snapshot.Attempts[0].Regressed));
    }

    [Fact]
    public async Task G6_Rotation_NewAttempt_ReopenedOrReusedTaskNeverRecoversOldSuccess()
    {
        using var f = new SpecFixture();
        f.Save(f.Doc);
        var id = f.Service.Begin(f.Test);
        var result = Run(f.Test);
        f.Service.Finish(id, result);
        var s = f.Open();
        async Task<bool> IsCurrent(params RegressionAttempt[] history) =>
            (await s.VerifyAsync(_ => Task.FromResult(true), _ => history))[("K", f.Test)].Passed;
        Assert.True(await IsCurrent(result));
        Assert.False(await IsCurrent());
        Assert.False(await IsCurrent(Run(f.Test, after: "Failed"), result));
        f.Kanban.Move("T-1", BoardStatus.Done, "human");
        f.Kanban.Move("T-1", BoardStatus.Review, "human");
        Assert.False(await IsCurrent(result));
        f.Board.Save(new TaskCard { Id = "T-1", Status = BoardStatus.Review, Revision = 1, CreatedAt = DateTimeOffset.UtcNow.AddSeconds(1) });
        Assert.False(await IsCurrent(result));
        Assert.Single(s.Snapshot.Attempts);
    }
}
