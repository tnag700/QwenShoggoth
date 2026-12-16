using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Shoggoth.Core.Board;
using Shoggoth.Core.Events;
using Shoggoth.Core.Git;
using Shoggoth.Core.Security;
using Shoggoth.Core.Serialization;
using Shoggoth.Core.Tools.Shell;
using TaskStatus = Shoggoth.Core.Board.TaskStatus;

namespace Shoggoth.Core.Review;

public enum MergeCheckStatus { MergeFailed, Failed, TimedOut, Unverified, NoTests, Passed }

public sealed record MergeInputs(string TaskId, string Base, string Task, string Agent, string Config);

public sealed record MergeCheckResult(MergeInputs Inputs, DateTimeOffset FinishedAt, MergeCheckStatus Status,
    string? Tree, string Command, int? ExitCode, int? Executed, string Log,
    string? CheckId = null, long? Revision = null)
{
    // У старых записей нет идентификатора или ревизии. Их по-прежнему можно читать.
    [JsonIgnore]
    public bool CanMerge => Status == MergeCheckStatus.Passed && Executed > 0 && ExitCode == 0
        && !string.IsNullOrWhiteSpace(CheckId) && Revision >= 0
        && Tree is { Length: 40 or 64 } && Tree.All(Uri.IsHexDigit);
}

public sealed partial class ReviewService
{
    // Кап лога проверки в отчёте: если лог длиннее — голова + хвост (по половине),
    // середина (обычно шум) отбрасывается, но начало и конец команды видны.
    private const int MaxReportLogChars = 8000;
    private const int ReportLogHeadTailChars = MaxReportLogChars / 2;
    public event Action<string>? MergeCheckRecorded;

    private (TaskCard Card, RepoConfig Repo) CheckTarget(string taskId)
    {
        var card = _kanban.Find(taskId);
        if (card?.Status != TaskStatus.Review || card.Assignee is null)
            throw new InvalidOperationException("Нужна задача на ревью с назначенным исполнителем.");
        var repo = _workspace.ResolveRepo(card.Repo);
        if (repo is null || (card.Repo is not null && !StringComparer.OrdinalIgnoreCase.Equals(card.Repo, repo.Name))
            || string.IsNullOrWhiteSpace(repo.MergeCheckCommand) || repo.MergeCheckTimeoutSeconds is < 1 or > 3600)
            throw new InvalidOperationException("Проверьте репозиторий, команду и тайм-аут (1–3600 с) в настройках.");
        return (card, repo);
    }

    private async Task<MergeInputs> InputsAsync(TaskCard card, RepoConfig repo, CancellationToken token)
    {
        var task = GitWorkspace.GetTaskBranch(card.Id, _workspace.ProjectId);
        var agent = GitWorkspace.GetAgentBranch(card.Id, card.Assignee!.Value.Value, _workspace.ProjectId);
        var refs = await _git.RunAsync(repo.Path, ["rev-parse", "--revs-only", "--end-of-options",
            $"refs/heads/{repo.BaseBranch}", $"refs/heads/{task}", $"refs/heads/{agent}"], token);
        var hashes = refs.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (!refs.Success || hashes.Length != 3 || hashes.Any(h => h.Length is not (40 or 64) || !h.All(Uri.IsHexDigit)))
            throw new InvalidOperationException($"Не удалось определить три локальные ветки — {repo.BaseBranch}, {task}, {agent}.");
        return new(card.Id, hashes[0], hashes[1], hashes[2], CheckConfig(card, repo));
    }

    private string CheckConfig(TaskCard card, RepoConfig repo)
    {
        var agent = GitWorkspace.GetAgentBranch(card.Id, card.Assignee!.Value.Value, _workspace.ProjectId);
        var context = JsonSerializer.SerializeToUtf8Bytes(new
        {
            repo.Name, repo.Path, repo.BaseBranch, repo.MergeCheckCommand, repo.MergeCheckTimeoutSeconds, agent,
            card.Description, card.DescriptionVersionId, card.AcceptanceCriteria, card.MergePolicy,
        });
        return Convert.ToHexString(SHA256.HashData(context));
    }

    public async Task<bool> IsCurrentAsync(MergeCheckResult result, CancellationToken token = default)
        => result.CheckId is not null && result.Revision is { } revision
            && await IsCurrentAsync(result.Inputs, token)
            && _kanban.Find(result.Inputs.TaskId)?.Revision == revision
            && LastMergeCheck(result.Inputs.TaskId) == result;

    public async Task<bool> IsCurrentAsync(MergeInputs inputs, CancellationToken token = default)
    {
        try
        {
            var (card, repo) = CheckTarget(inputs.TaskId);
            return inputs == await InputsAsync(card, repo, token);
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    public MergeCheckResult? LastMergeCheck(string taskId)
    {
        foreach (var ev in _events.Read().Reverse())
        {
            try
            {
                if (ev.Type == DomainEventTypes.MergeCheckStarted)
                {
                    if (JsonSerializer.Deserialize<string>(ev.PayloadJson) == taskId) return null;
                    continue;
                }
                if (ev.Type != DomainEventTypes.MergeChecked) continue;
                var check = JsonSerializer.Deserialize<MergeCheckResult>(ev.PayloadJson, DomainJson.Options);
                if (string.IsNullOrWhiteSpace(check?.Inputs?.TaskId)) return null;
                if (check.Inputs.TaskId == taskId) return check;
            }
            catch (JsonException)
            {
                // Не выдаём более старый зелёный результат вместо повреждённой записи.
                return null;
            }
        }
        return null;
    }

    /// <summary>Явный запуск человеком. Обе стадии слияния выполняются на detached HEAD.</summary>
    public async Task<MergeCheckResult> CheckMergeAsync(string taskId, IShellService shell,
        CancellationToken token = default, RepoConfig? displayedRepo = null)
    {
        // AcquireAsync снимает регистрацию при отмене ожидания — слот не «зависает».
        var gate = await _reviewGates.AcquireAsync(taskId, token);
        try
        {
            var (card, repo) = CheckTarget(taskId);
            if (displayedRepo is not null && !ReferenceEquals(displayedRepo, repo))
                throw new InvalidOperationException("Настройки изменились. Обновите карточку и проверьте команду.");
            if (await PublicationBlockerAsync(repo, taskId, token) is { } blocker)
                throw new InvalidOperationException(blocker);
            // Обесцениваем старую проверку до чтения входных веток. Даже при
            // отмене чтения SHA или остановке хоста прежний Passed уже не выдаётся.
            _events.Append(new DomainEvent
            {
                Type = DomainEventTypes.MergeCheckStarted, Actor = Actors.Human,
                PayloadJson = JsonSerializer.Serialize(taskId),
            });
            NotifyCheckChanged(taskId);
            var inputs = await InputsAsync(card, repo, token);
            MergeCheckResult result;
            try
            {
                result = await RunCandidateAsync(repo, inputs, shell, token);
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or UnauthorizedAccessException
                or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // Прерванная повторная проверка также отменяет прежний успех.
                SaveCheck(new(inputs, DateTimeOffset.UtcNow, MergeCheckStatus.Unverified, null,
                    SecretRedactor.Redact(repo.MergeCheckCommand!), null, null, "Проверка прервана."), card.Revision);
                throw;
            }
            return SaveCheck(result, card.Revision);
        }
        finally
        {
            _reviewGates.Release(taskId, gate);
        }
    }

    private MergeCheckResult SaveCheck(MergeCheckResult result, long revision)
    {
        var saved = result with { CheckId = Guid.NewGuid().ToString("N"), Revision = revision };
        _events.Append(new DomainEvent
        {
            Type = DomainEventTypes.MergeChecked, Actor = Actors.Human,
            PayloadJson = JsonSerializer.Serialize(saved, DomainJson.Options),
        });
        NotifyCheckChanged(saved.Inputs.TaskId);
        return saved;
    }

    private void NotifyCheckChanged(string taskId) =>
        SafeEvents.Invoke(MergeCheckRecorded, taskId, ex => SafeEvents.ReportSubscriberError(_events, ex));

    private async Task<GitResult> MergeCandidateAsync(string dir, MergeInputs inputs, CancellationToken token)
    {
        var taskMerge = await _git.MergeAsync(dir, inputs.Agent, token);
        if (!taskMerge.Success) return taskMerge;
        var taskHead = await _git.RunAsync(dir, ["rev-parse", "HEAD"], token);
        if (!taskHead.Success) return taskHead;
        var checkout = await _git.RunAsync(dir, ["checkout", "--detach", inputs.Base], token);
        if (!checkout.Success) return checkout;
        return await _git.MergeAsync(dir, taskHead.Output.Trim(), token);
    }

    private async Task<MergeCheckResult> RunCandidateAsync(
        RepoConfig repo, MergeInputs inputs, IShellService shell, CancellationToken token)
    {
        var command = repo.MergeCheckCommand!;
        ShellRunResult? run = null;
        TrxSummary? summary = null;
        var candidate = await BuildCandidateAsync(repo, inputs, token, async dir =>
        {
            // Отчёты из репозитория не попадут в новый каталог.
            var results = "trx-" + Guid.NewGuid().ToString("N");
            var reports = Directory.CreateDirectory(Path.Combine(dir, results)).FullName;
            run = await shell.RunAsync(dir, command.Replace("{results}", results),
                ShellInterpreter.Cmd, repo.MergeCheckTimeoutSeconds, token, isBuild: true);
            if (!run.TimedOut) summary = TrxSummary.Read(reports);
        });
        var status = run switch
        {
            null => MergeCheckStatus.MergeFailed,
            { TimedOut: true } => MergeCheckStatus.TimedOut,
            { ExitCode: not 0 } => MergeCheckStatus.Failed,
            _ when summary is null => MergeCheckStatus.Unverified,
            _ when summary.Failed => MergeCheckStatus.Failed,
            _ when summary.Executed == 0 => MergeCheckStatus.NoTests,
            _ => MergeCheckStatus.Passed,
        };
        var log = SecretRedactor.Redact((run?.PartialOutput ?? run?.Combined) + candidate.Log);
        if (log.Length > MaxReportLogChars)
            log = log[..ReportLogHeadTailChars] + "\n…\n" + log[^ReportLogHeadTailChars..];
        return new(inputs, DateTimeOffset.UtcNow, status, candidate.Tree,
            SecretRedactor.Redact(command), run?.ExitCode, summary?.Executed, log);
    }

    private sealed record Candidate(string? Commit, string? Tree, string Log);

    // Обе операции собирают одно дерево по трём зафиксированным SHA.
    // Команду передаёт только явная проверка, уже после чтения хеша дерева.
    private async Task<Candidate> BuildCandidateAsync(RepoConfig repo, MergeInputs inputs,
        CancellationToken token, Func<string, Task>? test = null)
    {
        var parent = Directory.CreateDirectory(Path.Combine(_workspace.WorkspaceRoot, "_checks"));
        var dir = Path.Combine(parent.FullName, Guid.NewGuid().ToString("N"));
        var added = await _git.RunAsync(repo.Path, ["worktree", "add", "--detach", dir, inputs.Task]);
        Candidate? result = null;
        try
        {
            result = await BuildAsync();
        }
        finally
        {
            // При отказе post-checkout Git уже мог зарегистрировать рабочую копию.
            if (added.Success || Directory.Exists(dir))
            {
                var cleanup = await _git.WorktreeRemoveAsync(repo.Path, dir, CancellationToken.None);
                if (!cleanup.Success && result is not null)
                    result = result with
                    {
                        Log = result.Log + $"\n\nНе удалось удалить временный worktree {dir}: {cleanup.Combined}",
                    };
            }
        }
        return result;

        async Task<Candidate> BuildAsync()
        {
            if (!added.Success) return new(null, null, added.Combined);
            var merged = await MergeCandidateAsync(dir, inputs, token);
            if (!merged.Success) return new(null, null, merged.Combined);
            var head = await _git.RunAsync(dir, ["rev-parse", "HEAD", "HEAD^{tree}"], token);
            var hashes = head.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (!head.Success || hashes.Length != 2 || hashes.Any(h => h.Length != inputs.Base.Length || !h.All(Uri.IsHexDigit)))
                return new(null, null, $"Не удалось прочитать коммит и дерево. {head.Combined}");
            if (test != null) await test(dir);
            return new(hashes[0], hashes[1], "");
        }
    }
}
