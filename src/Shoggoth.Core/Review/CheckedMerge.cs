using System.Text.Json;
using Shoggoth.Core.Board;
using Shoggoth.Core.Events;
using Shoggoth.Core.Git;
using Shoggoth.Core.Security;
using Shoggoth.Core.Serialization;
using TaskStatus = Shoggoth.Core.Board.TaskStatus;

namespace Shoggoth.Core.Review;

public sealed partial class ReviewService
{
    /// <summary>Явное решение человека по ID последней проверки. Команда тестов здесь недоступна.</summary>
    public async Task<ReviewResult> MergeCheckedAsync(string taskId, string checkId, CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(checkId)) return StaleReview(taskId);
        var gate = await _reviewGates.AcquireAsync(taskId, token);
        try
        {
            var card = _kanban.Find(taskId);
            if (card?.Assignee is null || _workspace.ResolveRepo(card.Repo) is not { } repo)
                return StaleReview(taskId);
            return await WithBaseLockAsync(repo, token, () => MergeLatestAsync(card, repo, checkId, token));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return new(false, SecretRedactor.Redact(ex.Message));
        }
        finally
        {
            _reviewGates.Release(taskId, gate);
            NotifyCheckChanged(taskId);
        }
    }

    private async Task<ReviewResult> MergeLatestAsync(TaskCard card, RepoConfig repo, string checkId,
        CancellationToken token)
    {
        var pending = await ReadPublicationAsync(repo, card.Id, token);
        if (pending != null)
        {
            // Отдельный путь восстановления никогда не строит и не публикует кандидата.
            if (pending.Entry.CheckId != checkId || !await CanResumeAsync(card, repo, pending.Entry, token))
                return StaleReview(card.Id);
        }
        else if (_kanban.Builds is not null)
            return new(false, "Сборка общей папки не подтверждает изменения в git worktree.");
        else if (card.Status != TaskStatus.Review) return StaleReview(card.Id);

        using var approval = _kanban.TryReserveMerge(card, recovery: pending != null);
        if (approval is null) return StaleReview(card.Id);

        if (pending == null)
        {
            var check = LastMergeCheck(card.Id);
            if (check is not { CanMerge: true } || check.CheckId != checkId || card.Revision != check.Revision ||
                !ReferenceEquals(_workspace.ResolveRepo(card.Repo), repo) ||
                await InputsAsync(card, repo, token) != check.Inputs)
                return StaleReview(card.Id);
            if (await BasePublicationBlockerAsync(repo, token) is { } blocker) return new(false, blocker);
            pending = await PublishCandidateAsync(card, repo, check, token);
            approval.KeepForRecovery = true;
        }
        return await CompleteCheckedAsync(card, repo, approval, pending);
    }

    private async Task<Publication> PublishCandidateAsync(TaskCard card, RepoConfig repo, MergeCheckResult check,
        CancellationToken token)
    {
        var candidate = await BuildCandidateAsync(repo, check.Inputs, token);
        if (candidate.Commit is null || candidate.Tree is null || candidate.Log.Length > 0)
            throw new InvalidOperationException($"Не удалось подготовить результат слияния. {candidate.Log}");
        if (candidate.Tree != check.Tree)
            throw new InvalidOperationException("Дерево слияния отличается от проверенного. Проверьте слияние снова.");

        await _workspace.CheckCleanBaseAsync(repo, check.Inputs.Base, token, candidate.Commit);
        var dryRun = await _git.RunAsync(repo.Path, ["read-tree", "--dry-run", "-m", "-u",
            check.Inputs.Base, candidate.Commit], token);
        if (!dryRun.Success) throw new InvalidOperationException($"Не удалось проверить рабочую копию. {dryRun.Combined}");
        token.ThrowIfCancellationRequested();
        var entry = new CheckedMerge(check.CheckId!, card.Revision, check.Inputs, candidate.Commit,
            candidate.Tree, check.Executed!.Value, repo.BaseBranch);
        RecordMerge(DomainEventTypes.ReviewMergeStarted, repo, entry);
        var pending = await PreparePublicationAsync(repo, entry, token);
        if (LastMergeCheck(card.Id) != check || await InputsAsync(card, repo, token) != check.Inputs ||
            !ReferenceEquals(_workspace.ResolveRepo(card.Repo), repo))
            throw new InvalidOperationException(StaleReview(card.Id).Message);
        await _workspace.CheckCleanBaseAsync(repo, check.Inputs.Base, token, candidate.Commit);
        token.ThrowIfCancellationRequested();
        await PublishAsync(repo, card.Assignee!.Value.Value, pending);
        return pending;
    }

    private async Task<ReviewResult> CompleteCheckedAsync(TaskCard card, RepoConfig repo,
        KanbanService.MergeReservation approval, Publication pending)
    {
        var entry = pending.Entry;
        try
        {
            if (card.Status == TaskStatus.Review)
            {
                await _workspace.FinishCheckoutAsync(repo, entry.Inputs.Base, entry.Commit, entry.Tree);
                approval.Complete(Actors.Human, "Слит проверенный результат. " + entry.Reason);
            }
            if (_kanban.Find(card.Id) is not { Status: TaskStatus.Done } done || done.Revision != entry.Revision + 1 ||
                !await _workspace.IsBaseAtAsync(repo, entry.Commit, entry.Tree, CancellationToken.None))
                return StaleReview(card.Id);
            // В прежней записи Git ветка входила только в хеш проверенной конфигурации.
            if (!HasFinalEvent(entry with { BaseBranch = entry.BaseBranch ?? repo.BaseBranch }))
                RecordMerge(DomainEventTypes.ReviewMergedManually, repo, entry);
            await ClearPublicationAsync(repo, pending);
            approval.KeepForRecovery = false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return new(false, $"Git обновлён до {entry.Commit}. Повторите завершение по журналу. " +
                SecretRedactor.Redact(ex.Message));
        }

        var cleanup = await _workspace.CleanupCheckedAsync(repo, card.Id, card.Assignee!.Value.Value,
            entry.Inputs.Task, entry.Inputs.Agent);
        if (!cleanup.Success)
            _events.Append(new DomainEvent
            {
                Type = DomainEventTypes.TaskCleanupFailed, Actor = Actors.Human,
                PayloadJson = JsonSerializer.Serialize(new { task = card.Id, output = cleanup.Combined }, DomainJson.Options),
            });
        return new(true, $"Задача {card.Id} завершена. {entry.Reason}");
    }

    private void RecordMerge(string type, RepoConfig repo, CheckedMerge entry)
    {
        var payload = JsonSerializer.Serialize(new
        {
            task = entry.Inputs.TaskId, entry.CheckId, entry.Revision, entry.Inputs, repo = repo.Name,
            repo.BaseBranch, entry.Commit, entry.Tree, entry.Executed, reason = entry.Reason,
        }, DomainJson.Options);
        _events.Append(new DomainEvent { Type = type, Actor = Actors.Human, PayloadJson = payload });
        if (!_events.Read().Any(ev => ev.Type == type && ev.PayloadJson == payload))
            throw new InvalidOperationException("Не удалось подтвердить запись события слияния.");
    }

    private bool HasFinalEvent(CheckedMerge entry)
    {
        foreach (var ev in _events.Read().Reverse())
        {
            if (ev.Type != DomainEventTypes.ReviewMergedManually) continue;
            try
            {
                if (JsonSerializer.Deserialize<CheckedMerge>(ev.PayloadJson, DomainJson.Options) == entry)
                    return true;
            }
            catch (JsonException) { /* Старые ручные слияния не содержат ID проверки. */ }
        }
        return false;
    }
}
