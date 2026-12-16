using System.Text.Json;
using Shoggoth.Core.Agents;
using Shoggoth.Core.Board;
using Shoggoth.Core.Events;
using Shoggoth.Core.Git;
using Shoggoth.Core.Review;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.Serialization;
using Shoggoth.Core.Slots;
using Shoggoth.Core.Storage;
using Shoggoth.Core.Testing;
using Shoggoth.Core.Tools;
using Shoggoth.Core.Tools.Shell;
using Shoggoth.Infrastructure.Git;
using Shoggoth.Infrastructure.Storage;
using Shoggoth.Infrastructure.Shell;
using Xunit;
using TaskStatus = Shoggoth.Core.Board.TaskStatus;

namespace Shoggoth.Core.Tests;

/// <summary>
/// Review flow: reject → возврат в работу + комментарии агенту;
/// approve → цепочка мерджей агент→задача→base (или ожидание человека).
/// </summary>
public class ReviewServiceTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "shoggoth_review_" + Guid.NewGuid().ToString("N")[..8]);
    private readonly GitService _git = new();
    private readonly string _repo;
    private readonly GitWorkspace _workspace;
    private readonly FileEventLog _events;
    private readonly KanbanService _kanban;
    private readonly AgentSupervisor _supervisor;
    private readonly ReviewService _review;

    public ReviewServiceTests()
    {
        _repo = Path.Combine(_root, "repo");
        Directory.CreateDirectory(_repo);
        _git.RunAsync(_repo, ["init", "-b", "main"]).GetAwaiter().GetResult();
        _git.RunAsync(_repo, ["config", "user.email", "test@shoggoth"]).GetAwaiter().GetResult();
        _git.RunAsync(_repo, ["config", "user.name", "Shoggoth Test"]).GetAwaiter().GetResult();
        File.WriteAllText(Path.Combine(_repo, "README.md"), "# test");
        _git.RunAsync(_repo, ["add", "."]).GetAwaiter().GetResult();
        _git.RunAsync(_repo, ["commit", "-m", "init"]).GetAwaiter().GetResult();

        _workspace = new GitWorkspace(
            _git, [new RepoConfig { Name = "main", Path = _repo }],
            Path.Combine(_root, "workspaces"));

        var store = new JsonFileStore(Path.Combine(_root, "data"));
        _events = new FileEventLog(store);
        _kanban = new KanbanService(new JsonTaskBoard(store), _events);
        var slots = new SlotManager(
            [new ServerEndpoint { Id = "test", BaseUrl = "http://test/v1" }],
            _ => new ScriptedLlmClient());
        _supervisor = new AgentSupervisor(
            new InMemoryToolRegistry(), _events, _kanban, slots,
            new FileAgentStore(store), gitWorkspace: _workspace);
        _supervisor.RegisterProfile(new AgentProfile
        {
            Id = "worker",
            Name = "Worker",
            SystemPrompt = "Ты — исполнитель.",
        });
        _review = new ReviewService(_kanban, _workspace, _git, _supervisor, _events);
    }

    [Fact, Trait("Priority", "P0")]
    public async Task MergeChecked_LostDeleteReplyDoesNotLeaveTheCardLocked()
    {
        var (card, _) = await PrepareAsync();
        var check = await PassedAsync(card);
        bool lost = false;
        var review = InterceptGit(args =>
        {
            if (args is not ["update-ref", "--no-deref", "-d", _, _]) return null;
            var result = _git.RunAsync(_repo, args).GetAwaiter().GetResult();
            Assert.True(result.Success, result.Combined);
            lost = true;
            return new(false, -1, "", "lost reply");
        });

        var merged = await review.MergeCheckedAsync(card.Id, check.CheckId!);
        Assert.True(lost);
        Assert.True(merged.Success, merged.Message);
        Assert.NotNull(_kanban.Update(card.Id, "Правка", null, null, null, Actors.Human));
        Assert.Single(_events.Read(), e => e.Type == DomainEventTypes.ReviewMergedManually);
    }

    [Fact, Trait("Priority", "P1")]
    public async Task MergeChecked_LegacyJournalDoesNotRepeatAnExistingFinalEvent()
    {
        var (card, _) = await PrepareAsync();
        var check = await PassedAsync(card);
        var interrupted = InterceptGit(args => args is ["update-ref", "--no-deref", "-d", _, _]
            ? new(false, -1, "", "cannot delete") : null);
        Assert.False((await interrupted.MergeCheckedAsync(card.Id, check.CheckId!)).Success);
        Assert.Single(_events.Read(), e => e.Type == DomainEventTypes.ReviewMergedManually);

        var marker = (await _git.RunAsync(_repo, ["for-each-ref", "--format=%(refname)", "refs/shoggoth/checked/"])).Output.Trim();
        var blob = await _git.RunAsync(_repo, ["cat-file", "blob", marker]);
        var old = System.Text.Json.Nodes.JsonNode.Parse(blob.Output)!.AsObject();
        var branchField = Assert.Single(old, pair => pair.Key.Equals("BaseBranch", StringComparison.OrdinalIgnoreCase));
        old.Remove(branchField.Key);
        var saved = await _git.RunWithInputAsync(_repo, ["hash-object", "-w", "--stdin"], old.ToJsonString());
        Assert.True((await _git.RunAsync(_repo, ["update-ref", marker, saved.Output.Trim()])).Success);

        var retry = await _review.MergeCheckedAsync(card.Id, check.CheckId!);
        Assert.True(retry.Success, retry.Message);
        Assert.Single(_events.Read(), e => e.Type == DomainEventTypes.ReviewMergedManually);
    }

    [Fact, Trait("Priority", "P0")]
    public async Task MergeChecked_UnfinishedPublicationPreventsAnotherCardAdvancingTheBase()
    {
        var (first, _) = await PrepareAsync();
        var check = await PassedAsync(first);
        await FailDoneWriteAsync(first, check);
        var head = await ResolveAsync("HEAD");

        var (second, agent) = await PrepareAsync(commitFeature: false);
        var worktree = _supervisor.GetSession(agent).WorkDir!;
        File.WriteAllText(Path.Combine(worktree, "other.txt"), "more");
        Assert.True((await _git.CommitAsync(worktree, "other")).Success);
        var next = await PassedAsync(second);
        var attempt = await _review.MergeCheckedAsync(second.Id, next.CheckId!);
        Assert.False(attempt.Success);
        Assert.Contains("журнал", attempt.Message);
        var manual = await _review.MergeManuallyAsync(second.Id, Actors.Human);
        Assert.False(manual.Success);
        Assert.Contains("журнал", manual.Message);
        Assert.Equal(head, await ResolveAsync("HEAD"));

        Assert.True((await _review.MergeCheckedAsync(first.Id, check.CheckId!)).Success);
        var retry = await _review.MergeCheckedAsync(second.Id, next.CheckId!);
        Assert.True(retry.Success, retry.Message);
        Assert.Equal(next.Tree, await ResolveAsync("HEAD^{tree}"));
    }

    /// <summary>Задача + агент + worktree + (опционально) закоммиченный файл + статус.</summary>
    private async Task<(TaskCard Card, AgentId Agent)> PrepareAsync(
        bool commitFeature = true,
        MergePolicy policy = MergePolicy.Director,
        TaskStatus finalStatus = TaskStatus.Review,
        string? repo = null)
    {
        var card = _kanban.Create("Задача", repo: repo, mergePolicy: policy);
        var agentId = _supervisor.Spawn("worker", "Worker-1");
        await _supervisor.AssignTask(agentId, card.Id);

        if (commitFeature)
        {
            var worktree = _supervisor.GetSession(agentId).WorkDir!;
            File.WriteAllText(Path.Combine(worktree, "feature.txt"), "code");
            var commit = await _git.CommitAsync(worktree, "feature");
            Assert.True(commit.Success, commit.Combined);
        }

        if (finalStatus != TaskStatus.Backlog)
        {
            _kanban.Move(card.Id, finalStatus, "test");
        }

        return (_kanban.Find(card.Id)!, agentId);
    }

    private void ConfigureCheck(string command, int timeout = 60) => _workspace.AddRepo(new RepoConfig
    {
        Name = "main", Path = _repo, MergeCheckCommand = command, MergeCheckTimeoutSeconds = timeout,
    });

    [Fact, Trait("Priority", "P0")]
    public async Task MergeChecked_UnfinishedPublicationProtectsOnlyItsCardUntilRecovery()
    {
        var (card, _) = await PrepareAsync();
        var check = await PassedAsync(card);
        await FailDoneWriteAsync(card, check);

        TaskCard? Rename(TaskCard target) =>
            _kanban.Update(target.Id, "Правка", null, null, null, Actors.Human);
        Assert.Throws<InvalidOperationException>(() => Rename(card));
        Assert.Equal(card.Revision, _kanban.Find(card.Id)!.Revision);
        Assert.Equal("Правка", Rename(_kanban.Create("Другая задача"))!.Title);
        Assert.True(await _review.CanCompleteCheckedAsync(check));
        var retry = await _review.MergeCheckedAsync(card.Id, check.CheckId!);
        Assert.True(retry.Success, retry.Message);
        Assert.Equal("Правка", Rename(card)!.Title);
    }

    [Fact]
    public async Task MergeCheck_TitleEditInvalidatesTheReviewedRevision()
    {
        var (card, _) = await PrepareAsync();
        ConfigureCheck("echo checked");
        var check = await _review.CheckMergeAsync(card.Id, new ShellService());
        Assert.True(await _review.IsCurrentAsync(check));

        _kanban.Update(card.Id, "Другая задача", null, null, null, "human");

        Assert.False(await _review.IsCurrentAsync(check));
    }

    [Fact]
    public async Task MergeChecked_AppliesExactlyTheTreeWithoutRerunningTheCommand()
    {
        var (card, _) = await PrepareAsync(policy: MergePolicy.Human);
        File.WriteAllText(Path.Combine(_repo, "base.txt"), "base");
        Assert.True((await _git.CommitAsync(_repo, "parallel base")).Success);
        var shell = new TrxShell();
        var check = await PassedAsync(card, shell);
        File.AppendAllText(Path.Combine(_repo, ".git", "info", "exclude"), "\ncache/\n");
        var cached = Path.Combine(Directory.CreateDirectory(Path.Combine(_repo, "cache")).FullName, "local");
        File.WriteAllText(cached, "local");

        var result = await _review.MergeCheckedAsync(card.Id, check.CheckId!);

        Assert.True(result.Success, result.Message);
        Assert.Equal(1, shell.Calls);
        Assert.Equal(TaskStatus.Done, _kanban.Find(card.Id)!.Status);
        Assert.Equal(check.Tree, await ResolveAsync("HEAD^{tree}"));
        Assert.Equal("code", File.ReadAllText(Path.Combine(_repo, "feature.txt")));
        Assert.Equal("base", File.ReadAllText(Path.Combine(_repo, "base.txt")));
        Assert.Equal("local", File.ReadAllText(cached));
        Assert.Empty((await _git.RunAsync(_repo, ["status", "--porcelain"])).Output);
        var head = await ResolveAsync("HEAD");
        foreach (var type in new[] { DomainEventTypes.ReviewMergeStarted, DomainEventTypes.ReviewMergedManually })
        {
            var ev = Assert.Single(_events.Read(), e => e.Type == type);
            Assert.Contains(check.CheckId!, ev.PayloadJson);
            Assert.Contains(check.Tree!, ev.PayloadJson);
            Assert.Contains(head, ev.PayloadJson);
            Assert.Contains(check.Inputs.Base, ev.PayloadJson);
        }
    }

    [Theory]
    [InlineData("revision")]
    [InlineData("assignee")]
    [InlineData("policy")]
    [InlineData("agent")]
    [InlineData("task")]
    [InlineData("base")]
    [InlineData("settings")]
    public async Task MergeChecked_RejectsMovedInputsWithoutChangingAnyBranch(string change)
    {
        var (card, agent) = await PrepareAsync();
        var check = await PassedAsync(card);
        switch (change)
        {
            case "revision":
                _kanban.Update(card.Id, "new", null, null, null, "human");
                _kanban.Update(card.Id, card.Title, null, null, null, "human");
                break;
            case "assignee": _kanban.Assign(card.Id, null, "human"); break;
            case "policy": _kanban.List().Single().MergePolicy = MergePolicy.Human; break;
            case "agent": await CommitLateAsync(agent); break;
            case "task":
                Assert.True((await _workspace.MergeAgentIntoTaskAsync(
                    _workspace.ResolveRepo(null)!, card.Id, agent.Value)).Success);
                break;
            case "base":
                File.WriteAllText(Path.Combine(_repo, "late.txt"), "base");
                Assert.True((await _git.CommitAsync(_repo, "late base")).Success);
                break;
            case "settings": ConfigureCheck("different"); break;
        }
        Assert.False(await _review.IsCurrentAsync(check));
        await AssertRejectedAsync(card, check);
    }

    [Fact]
    public async Task MergeChecked_CancelledRetryCannotExposeOlderSuccess()
    {
        var (card, _) = await PrepareAsync();
        var check = await PassedAsync(card);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _review.CheckMergeAsync(card.Id, new TrxShell(cancel: true)));
        Assert.False(await _review.IsCurrentAsync(check));
        await AssertRejectedAsync(card, check);
    }

    [Fact]
    public async Task MergeChecked_RequiresTheIdShownEvenIfBothChecksPassed()
    {
        var (card, _) = await PrepareAsync();
        var old = await PassedAsync(card);
        var latest = await PassedAsync(card);

        Assert.NotEqual(old.CheckId, latest.CheckId);
        Assert.True(await _review.IsCurrentAsync(latest));
        await AssertRejectedAsync(card, old);
    }

    [Fact, Trait("Priority", "P0")]
    public async Task MergeChecked_CorruptLatestReportCannotExposeEarlierSuccess()
    {
        var (card, _) = await PrepareAsync();
        var check = await PassedAsync(card);
        Assert.True(await _review.IsCurrentAsync(check));

        _events.Append(new DomainEvent
        {
            Type = DomainEventTypes.MergeChecked, Actor = Actors.Human, PayloadJson = "{",
        });

        Assert.Null(_review.LastMergeCheck(card.Id));
        Assert.False(await _review.IsCurrentAsync(check));
        await AssertRejectedAsync(card, check);
    }

    [Fact]
    public async Task MergeChecked_FailedRetrySupersedesSuccessButAllowsManualMerge()
    {
        var (card, _) = await PrepareAsync();
        var check = await PassedAsync(card);
        var failed = await _review.CheckMergeAsync(card.Id, new TrxShell(exitCode: 1));
        Assert.Equal(MergeCheckStatus.Failed, failed.Status);
        Assert.False(await _review.IsCurrentAsync(check));
        await AssertRejectedAsync(card, check);
        await AssertRejectedAsync(card, failed);
        Assert.True((await _review.MergeManuallyAsync(card.Id, "human")).Success);
    }

    [Theory]
    [InlineData("CheckId")]
    [InlineData("Revision")]
    [InlineData("Executed")]
    [InlineData("Tree")]
    public async Task MergeChecked_RequiresCompleteLatestRecordAndMatchingTree(string field)
    {
        var (card, _) = await PrepareAsync();
        var check = await PassedAsync(card);
        var payload = JsonSerializer.SerializeToNode(check, DomainJson.Options)!.AsObject();
        if (field == "Tree") payload[field] = await ResolveAsync("HEAD^{tree}");
        else Assert.True(payload.Remove(field));
        _events.Append(new DomainEvent
        {
            Type = DomainEventTypes.MergeChecked, Actor = Actors.Human, PayloadJson = payload.ToJsonString(),
        });
        if (field != "Tree") Assert.False(_review.LastMergeCheck(card.Id)!.CanMerge);
        await AssertRejectedAsync(card, check);
    }

    [Fact]
    public async Task MergeChecked_TwoCardsOnOneBaseOnlyOneCanAdvance()
    {
        var (first, _) = await PrepareAsync();
        var (second, _) = await PrepareAsync();
        var checks = new[] { await PassedAsync(first), await PassedAsync(second) };
        var results = await Task.WhenAll(checks.Select(c => _review.MergeCheckedAsync(c.Inputs.TaskId, c.CheckId!)));

        Assert.Single(results, r => r.Success);
        Assert.Single(_kanban.List(TaskStatus.Done));
        Assert.Single(_kanban.List(TaskStatus.Review));
        Assert.Single(_events.Read(), e => e.Type == DomainEventTypes.ReviewMergeStarted);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MergeChecked_PreservesLocalChanges(bool staged)
    {
        var (card, _) = await PrepareAsync();
        var check = await PassedAsync(card);
        var path = Path.Combine(_repo, "README.md");
        File.WriteAllText(path, "local");
        if (staged) Assert.True((await _git.RunAsync(_repo, ["add", "README.md"])).Success);
        var index = await ResolveAsync(":README.md");
        await AssertRejectedAsync(card, check);
        Assert.Equal("local", File.ReadAllText(path));
        Assert.Equal(index, await ResolveAsync(":README.md"));
    }

    [Fact]
    public async Task MergeChecked_IgnoredFileInTheWaySurvives()
    {
        var (card, _) = await PrepareAsync();
        var check = await PassedAsync(card);
        File.AppendAllText(Path.Combine(_repo, ".git", "info", "exclude"), "\nfeature.txt\n");
        var path = Path.Combine(_repo, "feature.txt");
        File.WriteAllText(path, "local");
        Assert.Empty((await _git.RunAsync(_repo, ["status", "--porcelain"])).Output);

        await AssertRejectedAsync(card, check);
        Assert.Equal("local", File.ReadAllText(path));
    }

    private async Task FailDoneWriteAsync(TaskCard card, MergeCheckResult check)
    {
        var boardPath = Path.Combine(_root, "data", "board", "tasks.json");
        File.Move(boardPath, boardPath + ".backup");
        Directory.CreateDirectory(boardPath);
        try
        {
            var partial = await _review.MergeCheckedAsync(card.Id, check.CheckId!);
            Assert.False(partial.Success);
            Assert.Equal(check.Tree, await ResolveAsync("HEAD^{tree}"));
            Assert.Equal(TaskStatus.Review, _kanban.Find(card.Id)!.Status);
        }
        finally
        {
            Directory.Delete(boardPath);
            File.Move(boardPath + ".backup", boardPath);
        }
    }

    [Theory, Trait("Priority", "P0")]
    [InlineData("check")]
    [InlineData("manual")]
    [InlineData("approve")]
    [InlineData("reject")]
    [InlineData("base")]
    public async Task MergeChecked_PendingPublicationRequiresRecovery(string action)
    {
        var (card, agent) = await PrepareAsync();
        var check = await PassedAsync(card);
        await FailDoneWriteAsync(card, check);
        await CommitLateAsync(agent);
        var head = await ResolveAsync("HEAD");
        var refs = (await _git.RunAsync(_repo, ["show-ref"])).Output;
        var shell = new TrxShell();
        string message;
        if (action == "check")
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => _review.CheckMergeAsync(card.Id, shell));
            message = error.Message;
        }
        else if (action == "base")
        {
            var result = await _review.MergeIntoBaseAsync(_workspace.ResolveRepo(null)!, card.Id);
            Assert.False(result.Success);
            message = result.Combined;
        }
        else
        {
            var result = action switch
            {
                "approve" => await _review.ReviewAsync(card.Id, ReviewVerdict.Approve, null, "director"),
                "reject" => await _review.ReviewAsync(card.Id, ReviewVerdict.Reject, null, "director"),
                _ => await _review.MergeManuallyAsync(card.Id, "human"),
            };
            Assert.False(result.Success);
            message = result.Message;
        }

        Assert.Contains("Завершить по журналу", message);
        Assert.Equal(0, shell.Calls);
        Assert.Equal(refs, (await _git.RunAsync(_repo, ["show-ref"])).Output);
        Assert.Equal(check, _review.LastMergeCheck(card.Id));
        Assert.True(await _review.CanCompleteCheckedAsync(check));
        Assert.True((await _review.MergeCheckedAsync(card.Id, check.CheckId!)).Success);
        Assert.Equal(head, await ResolveAsync("HEAD"));
        Assert.False(File.Exists(Path.Combine(_repo, "late.txt")));
        Assert.Single(_events.Read(), e => e.Type == DomainEventTypes.ReviewMergeStarted);
    }

    [Fact]
    public async Task MergeChecked_DoneWriteFailed_RecoversAfterRestartDespiteLateCommit()
    {
        var (card, agent) = await PrepareAsync();
        var check = await PassedAsync(card);
        await FailDoneWriteAsync(card, check);

        var head = await ResolveAsync("HEAD");
        await CommitLateAsync(agent);
        var branch = GitWorkspace.GetAgentBranch(card.Id, agent.Value);
        var late = await ResolveAsync(branch);
        // Убираем рабочую копию, чтобы от удаления ветку защищала именно сверка SHA.
        Assert.True((await _workspace.RemoveWorktreeAsync(_workspace.ResolveRepo(null)!, card.Id, agent.Value)).Success);
        var store = new JsonFileStore(Path.Combine(_root, "data"));
        using var log = new FileEventLog(store);
        var board = new KanbanService(new JsonTaskBoard(store), log);
        var restarted = new ReviewService(board, _workspace, _git, _supervisor, log);
        await restarted.RestorePublicationGuardsAsync();
        Assert.Throws<InvalidOperationException>(() => board.Move(card.Id, TaskStatus.Blocked, Actors.Human));
        Assert.True(await restarted.CanCompleteCheckedAsync(check));
        var retry = await restarted.MergeCheckedAsync(card.Id, check.CheckId!);

        Assert.True(retry.Success, retry.Message);
        Assert.Equal(TaskStatus.Done, board.Find(card.Id)!.Status);
        Assert.Equal(head, await ResolveAsync("HEAD"));
        Assert.Equal(late, await ResolveAsync(branch));
        Assert.False(File.Exists(Path.Combine(_repo, "late.txt")));
        Assert.Single(log.Read(), e => e.Type == DomainEventTypes.ReviewMergeStarted);
        Assert.Single(log.Read(), e => e.Type == DomainEventTypes.ReviewMergedManually);
    }

    [Fact, Trait("Priority", "P0")]
    public async Task MergeChecked_RecoveryRejectsDifferentBaseCommitWithIdenticalTree()
    {
        var (card, _) = await PrepareAsync();
        var check = await PassedAsync(card);
        await FailDoneWriteAsync(card, check);
        Assert.True(await _review.CanCompleteCheckedAsync(check));
        var published = await ResolveAsync("HEAD");

        var commit = await _git.RunAsync(_repo, ["commit", "--allow-empty", "-m", "external"]);
        Assert.True(commit.Success, commit.Combined);
        var external = await ResolveAsync("HEAD");
        Assert.NotEqual(published, external);
        Assert.Equal(check.Tree, await ResolveAsync("HEAD^{tree}"));

        Assert.Null(await _review.PendingCheckedAsync(card.Id));
        Assert.False(await _review.CanCompleteCheckedAsync(check));
        Assert.False((await _review.MergeCheckedAsync(card.Id, check.CheckId!)).Success);
        Assert.Equal(external, await ResolveAsync("HEAD"));
        Assert.Equal(TaskStatus.Review, _kanban.Find(card.Id)!.Status);
        Assert.Single(_events.Read(), e => e.Type == DomainEventTypes.ReviewMergeStarted);
        Assert.DoesNotContain(_events.Read(), e => e.Type == DomainEventTypes.ReviewMergedManually);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MergeChecked_AtomicUpdateRejectsMovedSourceAtPublication(bool task)
    {
        var (card, agent) = await PrepareAsync();
        var check = await PassedAsync(card);
        var name = task ? GitWorkspace.GetTaskBranch(card.Id) : GitWorkspace.GetAgentBranch(card.Id, agent.Value);
        var moved = task ? check.Inputs.Agent : check.Inputs.Base;
        bool intercepted = false;
        var review = InterceptGit(args =>
        {
            if (args[0] != "update-ref" || intercepted) return null;
            intercepted = true;
            var change = _git.RunAsync(_repo, ["update-ref", "refs/heads/" + name, moved]).GetAwaiter().GetResult();
            Assert.True(change.Success, change.Combined);
            return null;
        });

        var result = await review.MergeCheckedAsync(card.Id, check.CheckId!);

        Assert.True(intercepted);
        Assert.False(result.Success);
        Assert.Equal(check.Inputs.Base, await ResolveAsync("HEAD"));
        Assert.Equal(moved, await ResolveAsync(name));
        Assert.False(File.Exists(Path.Combine(_repo, "feature.txt")));
        Assert.Equal(TaskStatus.Review, _kanban.Find(card.Id)!.Status);
        Assert.False(await review.CanCompleteCheckedAsync(check));
        Assert.Empty((await _git.RunAsync(_repo, ["for-each-ref", "refs/shoggoth/checked/"])).Output);
    }

    [Theory]
    [InlineData("local")]
    [InlineData("staged")]
    [InlineData("commit")]
    public async Task MergeChecked_ExternalWriterAtPublicationKeepsItsChanges(string change)
    {
        var (card, _) = await PrepareAsync();
        var check = await PassedAsync(card);
        var path = Path.Combine(_repo, "feature.txt");
        string? externalHead = null, externalIndex = null;
        var review = InterceptGit(args =>
        {
            if (args[0] != "update-ref" || externalHead != null) return null;
            File.WriteAllText(path, "external");
            if (change == "commit")
                Assert.True(_git.CommitAsync(_repo, "external").GetAwaiter().GetResult().Success);
            if (change == "staged")
                Assert.True(_git.RunAsync(_repo, ["add", "feature.txt"]).GetAwaiter().GetResult().Success);
            externalHead = ResolveAsync("HEAD").GetAwaiter().GetResult();
            externalIndex = _git.RunAsync(_repo, ["ls-files", "-s"]).GetAwaiter().GetResult().Output;
            return null;
        });

        var result = await review.MergeCheckedAsync(card.Id, check.CheckId!);

        Assert.False(result.Success);
        Assert.Equal("external", File.ReadAllText(path));
        Assert.Equal(externalIndex, (await _git.RunAsync(_repo, ["ls-files", "-s"])).Output);
        Assert.Equal(TaskStatus.Review, _kanban.Find(card.Id)!.Status);
        if (change == "commit") Assert.Equal(externalHead, await ResolveAsync("HEAD"));
        else Assert.True(await _review.CanCompleteCheckedAsync(check));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MergeChecked_EarlyInputFailureInvalidatesSuccess(bool cancel)
    {
        var (card, _) = await PrepareAsync();
        var check = await PassedAsync(card);
        var shell = new TrxShell();
        var review = InterceptGit(args =>
        {
            if (!args.Contains("--revs-only")) return null;
            Assert.Null(_review.LastMergeCheck(card.Id));
            if (cancel) throw new OperationCanceledException();
            return new(false, 128, "", "missing ref");
        });
        if (cancel)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => review.CheckMergeAsync(card.Id, shell));
        else
            await Assert.ThrowsAsync<InvalidOperationException>(() => review.CheckMergeAsync(card.Id, shell));

        Assert.Equal(0, shell.Calls);
        Assert.False(await _review.IsCurrentAsync(check));
        await AssertRejectedAsync(card, check);
    }

    [Theory]
    [InlineData("clean")]
    [InlineData("staged")]
    [InlineData("unstaged")]
    [InlineData("untracked")]
    [InlineData("ignored")]
    [InlineData("branch")]
    public async Task MergeChecked_ResumeCheckoutOnlyFromCleanOriginalState(string state)
    {
        var (card, agent) = await PrepareAsync();
        var check = await PassedAsync(card);
        var review = InterceptGit(args => args[0] == "read-tree" && !args.Contains("--dry-run")
            ? new(false, 1, "", "simulated checkout interruption") : null);
        var partial = await review.MergeCheckedAsync(card.Id, check.CheckId!);
        Assert.False(partial.Success);
        var head = await ResolveAsync("HEAD");
        Assert.Equal(check.Tree, await ResolveAsync("HEAD^{tree}"));
        Assert.False(File.Exists(Path.Combine(_repo, "feature.txt")));
        await CommitLateAsync(agent);
        var branch = GitWorkspace.GetAgentBranch(card.Id, agent.Value);
        var late = await ResolveAsync(branch);
        var path = Path.Combine(_repo, state is "ignored" or "untracked" ? "feature.txt" : "README.md");
        if (state == "branch")
        {
            Assert.True((await _git.BranchAsync(_repo, "other")).Success);
            Assert.True((await _git.RunAsync(_repo, ["symbolic-ref", "HEAD", "refs/heads/other"])).Success);
        }
        else if (state != "clean")
        {
            if (state == "ignored")
                File.AppendAllText(Path.Combine(_repo, ".git", "info", "exclude"), "\nfeature.txt\n");
            File.WriteAllText(path, "local");
            if (state == "staged") Assert.True((await _git.RunAsync(_repo, ["add", "README.md"])).Success);
        }
        var index = await ResolveAsync(":README.md");
        var result = await _review.MergeCheckedAsync(card.Id, check.CheckId!);

        Assert.Equal(head, await ResolveAsync("HEAD"));
        Assert.Equal(late, await ResolveAsync(branch));
        Assert.Single(_events.Read(), e => e.Type == DomainEventTypes.ReviewMergeStarted);
        if (state == "clean")
        {
            Assert.True(result.Success, result.Message);
            Assert.Equal("code", File.ReadAllText(Path.Combine(_repo, "feature.txt")));
            Assert.Empty((await _git.RunAsync(_repo, ["status", "--porcelain"])).Output);
            Assert.Equal(TaskStatus.Done, _kanban.Find(card.Id)!.Status);
        }
        else
        {
            Assert.False(result.Success);
            Assert.Equal(TaskStatus.Review, _kanban.Find(card.Id)!.Status);
            Assert.Equal(index, await ResolveAsync(":README.md"));
            if (state != "branch") Assert.Equal("local", File.ReadAllText(path));
        }
    }

    [Fact]
    public async Task MergeChecked_CompleteFinalJournalWhenCardAlreadyDone()
    {
        var (card, _) = await PrepareAsync();
        var check = await PassedAsync(card);
        var review = new ReviewService(_kanban, _workspace, _git, _supervisor, new FailFinalEvent(_events));
        Assert.False((await review.MergeCheckedAsync(card.Id, check.CheckId!)).Success);
        var done = _kanban.Find(card.Id)!;
        Assert.Equal(TaskStatus.Done, done.Status);
        Assert.Throws<InvalidOperationException>(() => _kanban.Move(card.Id, TaskStatus.Blocked, Actors.Human));
        var head = await ResolveAsync("HEAD");
        Assert.True(await _review.CanCompleteCheckedAsync(check));
        Assert.Equal(new ReviewService.CheckedMergeRecovery(check.CheckId!, head, check.Tree!),
            await _review.PendingCheckedAsync(card.Id));
        var drag = new KanbanService.CardDrag(_kanban, done);
        var blocked = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _review.DropCardAsync(drag, TaskStatus.Blocked, () => true));
        Assert.Contains("Дописать журнал", blocked.Message);
        Assert.Equal(done.Revision, _kanban.Find(card.Id)!.Revision);
        ConfigureCheck("changed");
        Assert.Null(await _review.PendingCheckedAsync(card.Id));
        var unavailable = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _review.DropCardAsync(drag, TaskStatus.Blocked, () => true));
        Assert.DoesNotContain("Дописать журнал", unavailable.Message);
        Assert.Contains("восстановить", unavailable.Message);
        Assert.Equal(done.Revision, _kanban.Find(card.Id)!.Revision);
        Assert.False((await _review.MergeCheckedAsync(card.Id, check.CheckId!)).Success);
        ConfigureCheck("{results}");
        Assert.False((await _review.MergeCheckedAsync(card.Id, "wrong-id")).Success);
        var retry = await _review.MergeCheckedAsync(card.Id, check.CheckId!);

        Assert.True(retry.Success, retry.Message);
        Assert.False(await _review.CanCompleteCheckedAsync(check));
        Assert.Null(await _review.PendingCheckedAsync(card.Id));
        Assert.Empty((await _git.RunAsync(_repo, ["for-each-ref", "refs/shoggoth/checked/"])).Output);
        Assert.False((await _review.MergeCheckedAsync(card.Id, check.CheckId!)).Success);
        Assert.Equal(done.Revision, _kanban.Find(card.Id)!.Revision);
        Assert.Null(await _review.DropCardAsync(drag, TaskStatus.Blocked, () => false));
        Assert.NotNull(await _review.DropCardAsync(drag, TaskStatus.Blocked, () => true));
        Assert.Equal(head, await ResolveAsync("HEAD"));
        Assert.Single(_events.Read(), e => e.Type == DomainEventTypes.ReviewMergedManually);
    }

    [Fact]
    public async Task MergeChecked_RecoverySurvivesRotationWithoutEnablingStaleMerge()
    {
        var (card, agent) = await PrepareAsync();
        var check = await PassedAsync(card);
        var review = InterceptGit(args => args[0] == "read-tree" && !args.Contains("--dry-run")
            ? new(false, 1, "", "interrupted") : null);
        Assert.False((await review.MergeCheckedAsync(card.Id, check.CheckId!)).Success);
        var head = await ResolveAsync("HEAD");
        await CommitLateAsync(agent);
        _events.Dispose();
        var store = new JsonFileStore(Path.Combine(_root, "data"));
        using (var rotating = new FileEventLog(store, maxFileSizeBytes: 1))
        {
            for (var i = 0; i < 6; i++)
            {
                await Task.Delay(10);
                rotating.Append(new DomainEvent { Type = "rotate", Actor = Actors.Human, PayloadJson = "{}" });
            }
        }
        using var log = new FileEventLog(store);
        Assert.All(log.Read(), e => Assert.Equal("rotate", e.Type));
        var board = new KanbanService(new JsonTaskBoard(store), log);
        var restarted = new ReviewService(board, _workspace, _git, _supervisor, log);
        Assert.Null(restarted.LastMergeCheck(card.Id));
        var other = new GitWorkspace(_git, _workspace.Repos, _workspace.WorkspaceRoot, projectId: "other");
        var differentProject = new ReviewService(board, other, _git, _supervisor, log);
        Assert.Null(await differentProject.PendingCheckedAsync(card.Id));
        Assert.False((await differentProject.MergeCheckedAsync(card.Id, check.CheckId!)).Success);
        Assert.False(await restarted.IsCurrentAsync(check));
        Assert.True(await restarted.CanCompleteCheckedAsync(check));
        Assert.Equal(new ReviewService.CheckedMergeRecovery(check.CheckId!, head, check.Tree!),
            await restarted.PendingCheckedAsync(card.Id));
        Assert.False((await restarted.MergeCheckedAsync(card.Id, "wrong-id")).Success);
        var retry = await restarted.MergeCheckedAsync(card.Id, check.CheckId!);
        Assert.True(retry.Success, retry.Message);
        Assert.Equal(TaskStatus.Done, board.Find(card.Id)!.Status);
        Assert.Equal(head, await ResolveAsync("HEAD"));
        Assert.False(File.Exists(Path.Combine(_repo, "late.txt")));
        Assert.DoesNotContain(log.Read(), e => e.Type == DomainEventTypes.ReviewMergeStarted);
        Assert.Single(log.Read(), e => e.Type == DomainEventTypes.ReviewMergedManually);
        Assert.False(await restarted.CanCompleteCheckedAsync(check));
    }

    [Fact]
    public async Task MergeChecked_IntentAndMatchingHeadAloneCannotProvePublication()
    {
        var (card, _) = await PrepareAsync();
        var check = await PassedAsync(card);
        var review = InterceptGit(args => args[0] == "update-ref"
            ? new(false, 1, "", "transaction rejected") : null);
        Assert.False((await review.MergeCheckedAsync(card.Id, check.CheckId!)).Success);
        Assert.Single(_events.Read(), e => e.Type == DomainEventTypes.ReviewMergeStarted);
        Assert.True((await _git.MergeAsync(_repo, check.Inputs.Agent)).Success);
        Assert.Equal(check.Tree, await ResolveAsync("HEAD^{tree}"));
        Assert.False(await _review.CanCompleteCheckedAsync(check));
        Assert.False((await _review.MergeCheckedAsync(card.Id, check.CheckId!)).Success);
        Assert.Equal(TaskStatus.Review, _kanban.Find(card.Id)!.Status);
    }

    private sealed class FailFinalEvent(IEventLog log) : IEventLog
    {
        public void Append(DomainEvent ev)
        {
            if (ev.Type == DomainEventTypes.ReviewMergedManually) throw new IOException("final event failed");
            log.Append(ev);
        }
        public IReadOnlyList<DomainEvent> Read() => log.Read();
    }

    // Подменяем ровно один шаг, остальные операции проходят через настоящий Git.
    private ReviewService InterceptGit(Func<IReadOnlyList<string>, GitResult?> intercept)
    {
        var git = System.Reflection.DispatchProxy.Create<IGitService, GitInterceptor>();
        ((GitInterceptor)git).Execute = (method, args) =>
        {
            if (args[1] is IReadOnlyList<string> command && intercept(command) is { } result)
                return Task.FromResult(result);
            return method.Invoke(_git, args);
        };
        var workspace = new GitWorkspace(git, _workspace.Repos, _workspace.WorkspaceRoot);
        return new ReviewService(_kanban, workspace, git, _supervisor, _events);
    }

    public class GitInterceptor : System.Reflection.DispatchProxy
    {
        public Func<System.Reflection.MethodInfo, object?[], object?> Execute { get; set; } = null!;
        protected override object? Invoke(System.Reflection.MethodInfo? targetMethod, object?[]? args) =>
            Execute(targetMethod!, args!);
    }

    private async Task CommitLateAsync(AgentId agent)
    {
        var dir = _supervisor.GetSession(agent).WorkDir!;
        File.WriteAllText(Path.Combine(dir, "late.txt"), "late");
        Assert.True((await _git.CommitAsync(dir, "after check")).Success);
    }

    private async Task<string> ResolveAsync(string revision)
    {
        var result = await _git.RunAsync(_repo, ["rev-parse", "--verify", revision]);
        Assert.True(result.Success, result.Combined);
        return result.Output.Trim();
    }

    private async Task<MergeCheckResult> PassedAsync(TaskCard card, TrxShell? shell = null)
    {
        ConfigureCheck("{results}");
        var check = await _review.CheckMergeAsync(card.Id, shell ?? new TrxShell());
        Assert.Equal(MergeCheckStatus.Passed, check.Status);
        Assert.True(check.CanMerge);
        Assert.Equal(card.Revision, check.Revision);
        return check;
    }

    private async Task AssertRejectedAsync(TaskCard card, MergeCheckResult check)
    {
        var before = (await _git.RunAsync(_repo, ["show-ref"])).Output;
        Assert.False((await _review.MergeCheckedAsync(card.Id, check.CheckId!)).Success);
        Assert.Equal(before, (await _git.RunAsync(_repo, ["show-ref"])).Output);
        Assert.Equal(TaskStatus.Review, _kanban.Find(card.Id)!.Status);
        Assert.DoesNotContain(_events.Read(), e => e.Type == DomainEventTypes.ReviewMergeStarted);
    }

    private sealed class TrxShell(int exitCode = 0, bool cancel = false) : IShellService
    {
        public int Calls { get; private set; }

        public Task<ShellRunResult> RunAsync(string workDir, string command, ShellInterpreter interpreter,
            int timeoutSeconds, CancellationToken cancellationToken = default, Action<string>? onOutput = null,
            bool isBuild = false)
        {
            Calls++;
            if (cancel) throw new OperationCanceledException();
            File.WriteAllText(Path.Combine(workDir, command, "run.trx"), """
                <TestRun><ResultSummary outcome="Completed">
                  <Counters executed="1" passed="1" failed="0"/>
                </ResultSummary></TestRun>
                """);
            return Task.FromResult(new ShellRunResult(exitCode, "", ""));
        }

        public Task<(System.Diagnostics.Process Process, string LogPath)> StartDetachedAsync(string workDir,
            string command, ShellInterpreter interpreter, string logPath, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<ChildProcessInfo>> FindLiveChildrenAsync(int parentPid,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    [Fact]
    public async Task MergeCheck_AcceptsSameRepoNameInDifferentCase()
    {
        var (card, _) = await PrepareAsync(repo: "MAIN");
        ConfigureCheck("echo checked");
        var result = await _review.CheckMergeAsync(card.Id, new ShellService());

        Assert.NotNull(result.Tree);
        Assert.True(await _review.IsCurrentAsync(result));
    }

    [Fact]
    public async Task MergeCheck_UnknownRepoCannotUseDefaultCommand()
    {
        // #14: неизвестный репозиторий отклоняется уже при назначении. Назначаем
        // с существующим, затем снимаем его конфигурацию — проверка не должна
        // откатываться на команду чужого (дефолтного) репозитория.
        _workspace.AddRepo(new RepoConfig { Name = "temp", Path = _repo });
        var (card, _) = await PrepareAsync(repo: "temp");
        Assert.True(_workspace.RemoveRepo("temp"));
        ConfigureCheck("echo unexpected");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _review.CheckMergeAsync(card.Id, new ShellService()));
        Assert.Null(_review.LastMergeCheck(card.Id));
    }

    [Fact]
    public async Task MergeCheck_TimeoutInReportOverridesSuccessfulCommand()
    {
        if (!OperatingSystem.IsWindows()) return;
        var (card, _) = await PrepareAsync();
        const string trx = """
            <TestRun><ResultSummary outcome="Timeout">
              <Counters executed="1" passed="1" failed="0"/>
            </ResultSummary></TestRun>
            """;
        File.WriteAllText(Path.Combine(_repo, "run.xml"), trx);
        Assert.True((await _git.CommitAsync(_repo, "timed out report")).Success);
        ConfigureCheck("copy run.xml {results}\\sample.trx");

        var result = await _review.CheckMergeAsync(card.Id, new ShellService());

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(MergeCheckStatus.Failed, result.Status);
        Assert.Equal(result, _review.LastMergeCheck(card.Id));
    }

    [Fact]
    public async Task MergeCheck_CheckoutHookFailed_RemovesPartiallyCreatedWorktree()
    {
        var (card, _) = await PrepareAsync();
        ConfigureCheck("echo unexpected");
        var path = Path.Combine(_root, "post-checkout");
        File.WriteAllText(path, "#!/bin/sh\nexit 1\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        var config = await _git.RunAsync(_repo, ["config", "core.hooksPath", _root.Replace('\\', '/')]);
        Assert.True(config.Success, config.Combined);

        var result = await _review.CheckMergeAsync(card.Id, new ShellService());

        Assert.Equal(MergeCheckStatus.MergeFailed, result.Status);
        Assert.Null(result.ExitCode);
        var trees = await _git.RunAsync(_repo, ["worktree", "list", "--porcelain"]);
        Assert.True(trees.Success, trees.Error);
        Assert.DoesNotContain("_checks", trees.Output);
    }

    [Fact]
    public async Task MergeCheck_UsesBothBranchesBeforeApproval_AndDoesNotAdvanceAnyRef()
    {
        if (!OperatingSystem.IsWindows()) return;
        var (card, agent) = await PrepareAsync(policy: MergePolicy.Human);
        File.WriteAllText(Path.Combine(_repo, "base.txt"), "base");
        Assert.True((await _git.CommitAsync(_repo, "base only")).Success);
        const string command = "if exist feature.txt if exist base.txt exit /b 17";
        ConfigureCheck(command);
        var before = (await _git.RunAsync(_repo, ["show-ref"])).Output;
        var result = await _review.CheckMergeAsync(card.Id, new ShellService());
        Assert.Equal(MergeCheckStatus.Failed, result.Status);
        Assert.Equal(17, result.ExitCode);
        Assert.NotEmpty(result.Tree!);
        Assert.Equal(before, (await _git.RunAsync(_repo, ["show-ref"])).Output);
        Assert.Equal(TaskStatus.Review, _kanban.Find(card.Id)!.Status);
        Assert.False(File.Exists(Path.Combine(_repo, "feature.txt")));
        Assert.Equal(result, _review.LastMergeCheck(card.Id));
        Assert.True(await _review.IsCurrentAsync(result));

        var agentDir = _supervisor.GetSession(agent).WorkDir!;
        File.WriteAllText(Path.Combine(agentDir, "new.txt"), "later");
        Assert.True((await _git.CommitAsync(agentDir, "subsequent change")).Success);
        Assert.False(await _review.IsCurrentAsync(result));
        Assert.DoesNotContain("_checks", (await _git.RunAsync(_repo, ["worktree", "list"])).Output);
    }

    [Fact]
    public async Task MergeCheck_ConflictSkipsCommandAndCleansWorktree()
    {
        var (card, _) = await PrepareAsync(policy: MergePolicy.Human);
        File.WriteAllText(Path.Combine(_repo, "feature.txt"), "competing version");
        Assert.True((await _git.CommitAsync(_repo, "conflict")).Success);
        ConfigureCheck("exit /b 33");
        var result = await _review.CheckMergeAsync(card.Id, new ShellService());
        Assert.Equal(MergeCheckStatus.MergeFailed, result.Status);
        Assert.Null(result.ExitCode);
        Assert.Null(result.Tree);
        Assert.DoesNotContain("_checks", (await _git.RunAsync(_repo, ["worktree", "list"])).Output);
        Assert.Equal("competing version", File.ReadAllText(Path.Combine(_repo, "feature.txt")));
    }

    [Theory]
    [InlineData(0, 0, MergeCheckStatus.NoTests)]
    [InlineData(4, 0, MergeCheckStatus.Passed)]
    [InlineData(4, 1, MergeCheckStatus.Failed)]
    public async Task MergeCheck_UsesFreshTrx_AndExpiresOnSettingsOrCriteriaChange(
        int executed, int failed, MergeCheckStatus expected)
    {
        if (!OperatingSystem.IsWindows()) return;
        var (card, _) = await PrepareAsync(policy: MergePolicy.Human);
        var approved = await _review.ReviewAsync(card.Id, ReviewVerdict.Approve, null, "human");
        Assert.True(approved.Success, approved.Message);
        var trx = $"<TestRun><ResultSummary outcome='Completed'><Counters executed='{executed}' failed='{failed}' passed='{executed - failed}'/></ResultSummary></TestRun>";
        File.WriteAllText(Path.Combine(_repo, "source.xml"), trx);
        Assert.True((await _git.CommitAsync(_repo, "test input")).Success);
        const string command = "copy source.xml {results}\\sample.trx";
        ConfigureCheck(command);
        var result = await _review.CheckMergeAsync(card.Id, new ShellService());
        Assert.Equal(expected, result.Status);
        Assert.Equal(executed, result.Executed);
        Assert.True(await _review.IsCurrentAsync(result));
        ConfigureCheck("echo changed");
        Assert.False(await _review.IsCurrentAsync(result));
        ConfigureCheck(command);
        _kanban.Update(card.Id, null, null, null, "new acceptance", "human");
        Assert.False(await _review.IsCurrentAsync(result));
    }

    [Theory]
    [InlineData("exit /b 0", MergeCheckStatus.Unverified)]
    [InlineData("echo {results}", MergeCheckStatus.Unverified)]
    [InlineData("ping 127.0.0.1 -n 10 > nul", MergeCheckStatus.TimedOut)]
    public async Task MergeCheck_NoProofCannotReportGreen(string command, MergeCheckStatus expected)
    {
        if (!OperatingSystem.IsWindows()) return;
        var (card, _) = await PrepareAsync();
        ConfigureCheck(command, 1);
        var result = await _review.CheckMergeAsync(card.Id, new ShellService());
        Assert.Equal(expected, result.Status);
        Assert.DoesNotContain("_checks", (await _git.RunAsync(_repo, ["worktree", "list"])).Output);
    }

    [Fact]
    public async Task MergeCheck_CancellationRemovesTemporaryWorktreeAndReleasesReview()
    {
        if (!OperatingSystem.IsWindows()) return;
        var (card, _) = await PrepareAsync();
        ConfigureCheck("echo running>started.txt & ping 127.0.0.1 -n 25 > nul");
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var check = _review.CheckMergeAsync(card.Id, new ShellService(), cancel.Token);
        var parent = Path.Combine(_workspace.WorkspaceRoot, "_checks");
        while (!Directory.Exists(parent) || !Directory.EnumerateFiles(parent, "started.txt", SearchOption.AllDirectories).Any())
            await Task.Delay(50, cancel.Token);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => check);
        Assert.Empty(Directory.GetDirectories(parent));
        var review = await _review.ReviewAsync(card.Id, ReviewVerdict.Reject, "retry", "human")
            .WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(review.Success, review.Message);
    }

    [Fact]
    public async Task MergeCheck_ActualManualMergeHasTheCheckedTree()
    {
        if (!OperatingSystem.IsWindows()) return;
        var (card, _) = await PrepareAsync(policy: MergePolicy.Human);
        ConfigureCheck("exit /b 0");
        var result = await _review.CheckMergeAsync(card.Id, new ShellService());
        var merged = await _review.MergeManuallyAsync(card.Id, "human");
        Assert.True(merged.Success, merged.Message);
        var tree = await _git.RunAsync(_repo, ["rev-parse", "HEAD^{tree}"]);
        Assert.Equal(tree.Output.Trim(), result.Tree);
        Assert.False(await _review.IsCurrentAsync(result));
    }

    [Fact]
    public async Task MergeCheck_ChangedCommandAfterRenderingRequiresAnotherClick()
    {
        var (card, _) = await PrepareAsync();
        ConfigureCheck("echo first");
        var shown = _workspace.ResolveRepo(card.Repo)!;
        ConfigureCheck("echo replaced");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _review.CheckMergeAsync(card.Id, new ShellService(), displayedRepo: shown));
        Assert.Null(_review.LastMergeCheck(card.Id));
    }

    [Fact]
    public async Task MergeCheck_DisabledByDefault()
    {
        var (card, _) = await PrepareAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => _review.CheckMergeAsync(card.Id, new ShellService()));
        Assert.Null(_review.LastMergeCheck(card.Id));
    }

    [Fact]
    public async Task Reject_ReturnsTaskToWork_SendsComments()
    {
        var (card, agentId) = await PrepareAsync();

        var result = await _review.ReviewAsync(card.Id, ReviewVerdict.Reject, "Переделай функцию", "director");

        Assert.True(result.Success);
        Assert.Equal(TaskStatus.InProgress, _kanban.Find(card.Id)!.Status);
        Assert.Contains(_supervisor.GetSession(agentId).Inbox,
            m => m.Text.Contains("Переделай функцию"));
        Assert.Contains(_events.Read(), e => e.Type == "review.rejected");
    }

    [Fact]
    public async Task Approve_DirectorPolicy_MergesToBase()
    {
        var (card, _) = await PrepareAsync();

        var result = await _review.ReviewAsync(card.Id, ReviewVerdict.Approve, null, "director");

        Assert.True(result.Success, result.Message);
        Assert.Equal(TaskStatus.Done, _kanban.Find(card.Id)!.Status);
        Assert.True(File.Exists(Path.Combine(_repo, "feature.txt")));
        Assert.Contains(_events.Read(), e => e.Type == "review.approved");
    }

    [Fact]
    public async Task Approve_WithoutRepo_MarksDoneWithoutMerge()
    {
        // Воркспейс без репозиториев: ResolveRepo → null. Ревью деградирует
        // штатно, а не отказом: вердикт фиксируется, задача закрывается,
        // мердж-цепочка пропускается (мерджить некуда — работа в рабочей папке).
        var emptyWorkspace = new GitWorkspace(_git, [], Path.Combine(_root, "ws_empty"));
        var review = new ReviewService(_kanban, emptyWorkspace, _git, _supervisor, _events);
        var card = _kanban.Create("Задача без репо");
        _kanban.Move(card.Id, TaskStatus.Review, "test");

        var result = await review.ReviewAsync(card.Id, ReviewVerdict.Approve, null, "director");

        Assert.True(result.Success, result.Message);
        Assert.Equal(TaskStatus.Done, _kanban.Find(card.Id)!.Status);
        Assert.Contains(_events.Read(), e => e.Type == "review.approved");
    }

    [Fact]
    public async Task Approve_DirectorPolicy_CleansTaskWorktreeAndBranches()
    {
        // D-5 (волна 4): после Done _task-worktree и ветка задачи не остаются
        // копиться (диск + git worktree list).
        var (card, _) = await PrepareAsync();

        var result = await _review.ReviewAsync(card.Id, ReviewVerdict.Approve, null, "director");

        Assert.True(result.Success, result.Message);

        // _task-worktree убран
        Assert.False(Directory.Exists(_workspace.GetTaskWorktreePath(card.Id)));

        // ветка задачи убрана (в base смержена — безопасное -d прошло)
        Assert.False(await _git.BranchExistsAsync(_repo, GitWorkspace.GetTaskBranch(card.Id)));
    }

    [Fact]
    public async Task MergeManually_CleansTaskWorktreeAndBranch()
    {
        var (card, _) = await PrepareAsync(policy: MergePolicy.Human);
        await _review.ReviewAsync(card.Id, ReviewVerdict.Approve, null, "director");

        var result = await _review.MergeManuallyAsync(card.Id, "human");

        Assert.True(result.Success, result.Message);
        Assert.False(Directory.Exists(_workspace.GetTaskWorktreePath(card.Id)));
        Assert.False(await _git.BranchExistsAsync(_repo, GitWorkspace.GetTaskBranch(card.Id)));
    }

    [Fact]
    public async Task CleanupTask_UnmergedBranch_Kept()
    {
        // D-5: безопасное удаление — неслитая работа остаётся в git.
        var card = _kanban.Create("Задача");
        var repo = _workspace.ResolveRepo(null)!;

        await _git.RunAsync(_repo, ["checkout", "-b", GitWorkspace.GetTaskBranch(card.Id)]);
        File.WriteAllText(Path.Combine(_repo, "unmerged.txt"), "x");
        await _git.RunAsync(_repo, ["add", "."]);
        await _git.RunAsync(_repo, ["commit", "-m", "unmerged work"]);
        await _git.RunAsync(_repo, ["checkout", "main"]);

        var cleanup = await _workspace.CleanupTaskAsync(repo, card.Id);

        Assert.True(cleanup.Success, cleanup.Combined);
        Assert.True(await _git.BranchExistsAsync(
            _repo, GitWorkspace.GetTaskBranch(card.Id))); // ветка на месте
    }

    [Fact]
    public async Task Approve_HumanPolicy_AwaitsHumanMerge()
    {
        var (card, _) = await PrepareAsync(policy: MergePolicy.Human);

        var result = await _review.ReviewAsync(card.Id, ReviewVerdict.Approve, null, "director");

        Assert.True(result.Success, result.Message);
        Assert.Equal(TaskStatus.Review, _kanban.Find(card.Id)!.Status); // ждём человека
        Assert.False(File.Exists(Path.Combine(_repo, "feature.txt"))); // base не тронут
        Assert.Contains(_events.Read(), e => e.Type == "review.approved_awaiting_human");

        // человек домердживает
        var repo = _workspace.ResolveRepo(null)!;
        var merge = await _review.MergeIntoBaseAsync(repo, card.Id);
        Assert.True(merge.Success, merge.Combined);
        Assert.True(File.Exists(Path.Combine(_repo, "feature.txt")));
    }

    [Fact]
    public async Task Approve_NoAssignee_Error()
    {
        var card = _kanban.Create("Задача");
        _kanban.Move(card.Id, TaskStatus.Review, "test");

        var result = await _review.ReviewAsync(card.Id, ReviewVerdict.Approve, null, "director");

        Assert.False(result.Success);
        Assert.Contains("исполнителя", result.Message);
    }

    [Fact]
    public async Task Approve_DirtyBase_Error_TaskStaysInReview()
    {
        var (card, _) = await PrepareAsync();
        File.WriteAllText(Path.Combine(_repo, "dirty.txt"), "x"); // пачкаем base

        var result = await _review.ReviewAsync(card.Id, ReviewVerdict.Approve, null, "director");

        Assert.False(result.Success);
        Assert.Contains("грязный", result.Message);
        Assert.Equal(TaskStatus.Review, _kanban.Find(card.Id)!.Status);
    }

    [Fact]
    public async Task MergeManually_HumanPolicy_CompletesTask()
    {
        var (card, _) = await PrepareAsync(policy: MergePolicy.Human);
        await _review.ReviewAsync(card.Id, ReviewVerdict.Approve, null, "director");

        var result = await _review.MergeManuallyAsync(card.Id, "human");

        Assert.True(result.Success, result.Message);
        Assert.Equal(TaskStatus.Done, _kanban.Find(card.Id)!.Status);
        Assert.True(File.Exists(Path.Combine(_repo, "feature.txt")));
    }

    [Fact]
    public async Task Review_NotInReview_Error()
    {
        var card = _kanban.Create("Задача"); // backlog

        var result = await _review.ReviewAsync(card.Id, ReviewVerdict.Approve, null, "director");

        Assert.False(result.Success);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); }
        catch { /* уборка фикстуры — не критична */ }
    }
}

/// <summary>
/// Kill агента: worktree снимается, ветки сохраняются (работа остаётся в git).
/// </summary>
public class KillWorktreeTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "shoggoth_kill_" + Guid.NewGuid().ToString("N")[..8]);
    private readonly GitService _git = new();
    private readonly string _repo;
    private readonly GitWorkspace _workspace;
    private readonly KanbanService _kanban;
    private readonly AgentSupervisor _supervisor;

    public KillWorktreeTests()
    {
        _repo = Path.Combine(_root, "repo");
        Directory.CreateDirectory(_repo);
        _git.RunAsync(_repo, ["init", "-b", "main"]).GetAwaiter().GetResult();
        _git.RunAsync(_repo, ["config", "user.email", "test@shoggoth"]).GetAwaiter().GetResult();
        _git.RunAsync(_repo, ["config", "user.name", "Shoggoth Test"]).GetAwaiter().GetResult();
        File.WriteAllText(Path.Combine(_repo, "README.md"), "# test");
        _git.RunAsync(_repo, ["add", "."]).GetAwaiter().GetResult();
        _git.RunAsync(_repo, ["commit", "-m", "init"]).GetAwaiter().GetResult();

        _workspace = new GitWorkspace(
            _git, [new RepoConfig { Name = "main", Path = _repo }],
            Path.Combine(_root, "workspaces"));

        var store = new JsonFileStore(Path.Combine(_root, "data"));
        var events = new FileEventLog(store);
        _kanban = new KanbanService(new JsonTaskBoard(store), events);
        var slots = new SlotManager(
            [new ServerEndpoint { Id = "test", BaseUrl = "http://test/v1" }],
            _ => new ScriptedLlmClient());
        _supervisor = new AgentSupervisor(
            new InMemoryToolRegistry(), events, _kanban, slots,
            new FileAgentStore(store), gitWorkspace: _workspace);
        _supervisor.RegisterProfile(new AgentProfile
        {
            Id = "worker",
            Name = "Worker",
            SystemPrompt = "Ты — исполнитель.",
        });
    }

    [Fact]
    public async Task Kill_RemovesWorktree_KeepsBranch()
    {
        var card = _kanban.Create("Задача");
        var agentId = _supervisor.Spawn("worker", "Worker-1");
        await _supervisor.AssignTask(agentId, card.Id);

        var worktree = _supervisor.GetSession(agentId).WorkDir!;
        Assert.True(Directory.Exists(worktree));

        var killed = await _supervisor.Kill(agentId);

        Assert.True(killed);
        Assert.False(Directory.Exists(worktree));
        // ветка агента живёт — работа не потеряна
        Assert.True(await _git.BranchExistsAsync(
            _repo, GitWorkspace.GetAgentBranch(card.Id, agentId.Value)));
    }

    [Fact]
    public async Task Kill_CardDeleted_SingleRepo_StillCleansUp()
    {
        // Новое finding (верификация волны 4): карточка исчезла — в однорепо-воркспейсе
        // уборка однозначна и выполняется (регрессии нет); пропуск со следом
        // в журнале — только мультирепо-случай.
        var card = _kanban.Create("Задача");
        var agentId = _supervisor.Spawn("worker", "Worker-1");
        await _supervisor.AssignTask(agentId, card.Id);
        var worktree = _supervisor.GetSession(agentId).WorkDir!;

        _kanban.Delete(card.Id, "human");
        var killed = await _supervisor.Kill(agentId);

        Assert.True(killed);
        Assert.False(Directory.Exists(worktree));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); }
        catch { /* уборка фикстуры — не критична */ }
    }
}
