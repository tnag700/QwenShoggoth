using Shoggoth.Core.Board;
using Shoggoth.Core.Git;
using Shoggoth.Core.Review;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.Slots;
using Shoggoth.Core.Testing;
using Shoggoth.Core.Tools;
using Shoggoth.Infrastructure.Git;
using Shoggoth.Infrastructure.Storage;
using Xunit;
using Stage = Shoggoth.Core.Board.TaskStatus;

namespace Shoggoth.Core.Tests;

public sealed class BuildGateTests : IDisposable
{
    private sealed class Compiler : IProjectBuild
    {
        public string Version = "bad";
        public int Calls;
        public string Digest() => Version;
        public async Task<BuildProof> CheckAsync(CancellationToken ct)
        {
            Calls++;
            string id = Version;
            await Task.Yield();
            return new(id, id != "bad", id == "bad" ? "audio.s:170 invalid operand" : "linked");
        }
    }

    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("shoggoth-buildgate-");

    [Fact]
    public async Task DoneRequiresFreshProofEvenOnDirectMove()
    {
        var store = new JsonFileStore(_root.FullName);
        var compiler = new Compiler();
        var monitor = new ProjectBuildMonitor(compiler);
        var board = new KanbanService(new JsonTaskBoard(store), new FileEventLog(store)) { Builds = monitor };
        var id = board.Create("build").Id;
        board.Move(id, Stage.InProgress, "agent");
        board.Move(id, Stage.Review, "agent");
        void Done() => board.Move(id, Stage.Done, "director");
        Assert.Throws<InvalidOperationException>(Done);
        Assert.False((await monitor.CheckAsync(default)).Success);
        Assert.Contains("audio.s:170", Assert.Throws<InvalidOperationException>(Done).Message);
        compiler.Version = "fixed";
        await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => monitor.CheckAsync(default)));
        Assert.Equal(2, compiler.Calls);
        compiler.Version = "changed";
        Assert.Throws<InvalidOperationException>(Done);
        Assert.Equal(Stage.Review, board.Find(id)!.Status);
        Assert.True((await monitor.CheckAsync(default)).Success);
        var worker = Shoggoth.Core.Agents.AgentId.New();
        var other = board.Create("concurrent").Id;
        board.Assign(other, worker, "actor");
        using (board.BeginFileWrite(other, worker))
        {
            Assert.Throws<InvalidOperationException>(Done);
            Assert.Throws<InvalidOperationException>(() => board.Assign(other, null, "actor"));
        }
        Done();
        Assert.Equal(Stage.Done, board.Find(id)!.Status);
    }

    [Fact]
    public async Task DirectorApprovalCannotReportSuccessOnBrokenFolder()
    {
        var store = new JsonFileStore(_root.FullName);
        var events = new FileEventLog(store);
        var compiler = new Compiler();
        var board = new KanbanService(new JsonTaskBoard(store), events) { Builds = new(compiler) };
        var slots = new SlotManager([new ServerEndpoint { Id = "test", BaseUrl = "http://test/v1" }],
            _ => new ScriptedLlmClient());
        var supervisor = new AgentSupervisor(new InMemoryToolRegistry(), events, board, slots);
        var git = new GitService();
        var review = new ReviewService(board, new GitWorkspace(git, [], _root.FullName), git, supervisor, events);
        var card = board.Create("check");
        board.Move(card.Id, Stage.Review, "test");
        var bad = await review.ReviewAsync(card.Id, ReviewVerdict.Approve, null, "director");
        Assert.False(bad.Success);
        Assert.Contains("audio.s:170", bad.Message);
        Assert.Equal(Stage.Review, board.Find(card.Id)!.Status);
        Assert.DoesNotContain(events.Read(), entry => entry.Type == "review.approved");
        compiler.Version = "fixed";
        var good = await review.ReviewAsync(card.Id, ReviewVerdict.Approve, null, "director");
        Assert.True(good.Success, good.Message);
        Assert.Equal(Stage.Done, board.Find(card.Id)!.Status);
    }

    public void Dispose() => _root.Delete(true);
}
