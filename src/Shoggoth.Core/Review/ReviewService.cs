using System.Text.Json;
using Shoggoth.Core.Agents;
using Shoggoth.Core.Board;
using Shoggoth.Core.Concurrency;
using Shoggoth.Core.Events;
using Shoggoth.Core.Git;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.Serialization;
using Shoggoth.Core.Storage;
using TaskStatus = Shoggoth.Core.Board.TaskStatus;

namespace Shoggoth.Core.Review;

public enum ReviewVerdict
{
    Approve,
    Reject,
}

public sealed record ReviewResult(bool Success, string Message);

/// <summary>
/// Review flow (DESIGN.md §9.2, открытый вопрос №5): директор смотрит дифф
/// git-тулзами, затем оформляет вердикт (review_task-тулза или API).
/// approve → цепочка мерджей агент→задача→base (policy human — ждём мерджа человеком);
/// reject → задача возвращается в работу + комментарии агенту (петля переделки).
/// </summary>
public sealed partial class ReviewService
{
    private readonly KanbanService _kanban;
    private readonly GitWorkspace _workspace;
    private readonly IGitService _git;
    private readonly AgentSupervisor _supervisor;
    private readonly IEventLog _events;

    /// <summary>
    /// Гейт на задачу (волна 2, P2-9): параллельные ревью одной задачи
    /// (тулза директора + UI + API) не должны гнать мердж-цепочки одновременно.
    /// D-11 (волна 4): рефнкаунтерный словарь — записи не копятся с каждой задачей.
    /// </summary>
    private readonly RefCountedGates _reviewGates = new();

    // У разных карточек и даже разных проектов может быть одна и та же base.
    private static readonly RefCountedGates BaseGates = new();

    private async Task<T> WithBaseLockAsync<T>(RepoConfig repo, CancellationToken token, Func<Task<T>> action)
    {
        var common = await _git.RunAsync(repo.Path, ["rev-parse", "--path-format=absolute", "--git-common-dir"], token);
        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(common.Success ? common.Output.Trim() : repo.Path));
        var key = path + "\0" + repo.BaseBranch;
        if (OperatingSystem.IsWindows()) key = key.ToUpperInvariant();
        var gate = await BaseGates.AcquireAsync(key, token);
        try { return await action(); }
        finally { BaseGates.Release(key, gate); }
    }

    public ReviewService(
        KanbanService kanban,
        GitWorkspace workspace,
        IGitService git,
        AgentSupervisor supervisor,
        IEventLog events)
    {
        _kanban = kanban;
        _workspace = workspace;
        _git = git;
        _supervisor = supervisor;
        _events = events;
    }

    public static bool TryParseVerdict(string? text, out ReviewVerdict verdict)
    {
        verdict = ReviewVerdict.Approve;
        if (string.Equals(text?.Trim(), "reject", StringComparison.OrdinalIgnoreCase))
        {
            verdict = ReviewVerdict.Reject;
            return true;
        }

        return string.Equals(text?.Trim(), "approve", StringComparison.OrdinalIgnoreCase);
    }

    public async Task<ReviewResult> ReviewAsync(
        string taskId,
        ReviewVerdict verdict,
        string? comments,
        string actor,
        CancellationToken cancellationToken = default,
        long? expectedRevision = null)
    {
        if (!Enum.IsDefined(verdict))
        {
            return new ReviewResult(false, "Допустимы только approve и reject");
        }

        // Гейт на задачу (волна 2, P2-9): второй конкурент после получения
        // гейта увидит уже изменённый статус и получит корректный отказ.
        var gate = await _reviewGates.AcquireAsync(taskId, cancellationToken);
        try
        {
            var card = _kanban.Find(taskId);
            if (card is null)
            {
                return new ReviewResult(false, $"Задача {taskId} не найдена");
            }

            if (expectedRevision.HasValue && card.Revision != expectedRevision) return StaleReview(taskId);
            if (card.Status != TaskStatus.Review)
            {
                return new ReviewResult(false,
                    $"Задача {taskId} не в статусе review (текущий: {card.Status})");
            }

            try
            {
                if (verdict == ReviewVerdict.Reject)
                    return await RejectAsync(card, comments, actor, cancellationToken);
                _kanban.EnsureDependenciesDone(taskId);
                if (_kanban.Builds is { } builds)
                {
                    if (_workspace.ResolveRepo(card.Repo) is not null)
                        return new(false, "Сборка общей папки не подтверждает изменения в git worktree.");
                    var proof = await builds.CheckAsync(cancellationToken);
                    if (!proof.Success)
                    {
                        if (proof.RuntimePassed is false)
                            _supervisor.ReconcileDelivery(proof, reviewing: card);
                        return new(false, ProjectBuildMonitor.Describe(proof));
                    }
                }
                return await ApproveAsync(card, actor, cancellationToken);
            }
            catch (InvalidOperationException ex) { return new(false, ex.Message); }
        }
        finally
        {
            _reviewGates.Release(taskId, gate);
        }
    }

    private async Task<ReviewResult> RejectAsync(
        TaskCard card,
        string? comments,
        string actor,
        CancellationToken cancellationToken)
    {
        // Смена ревизии после публикации в Git лишит карточку восстановления по журналу.
        if (card.Assignee is not null && _workspace.ResolveRepo(card.Repo) is { } repo &&
            await PublicationBlockerAsync(repo, card.Id, cancellationToken) is { } blocker)
            return new(false, blocker);

        if (!_kanban.ReturnForChanges(card, actor,
            reason: string.IsNullOrWhiteSpace(comments)
                ? "Ревью отклонено"
                : $"Ревью отклонено: {comments}")) return StaleReview(card.Id);
        _events.Append(new DomainEvent
        {
            Type = DomainEventTypes.ReviewRejected,
            PayloadJson = JsonSerializer.Serialize(
                new { task = card.Id, comments }, DomainJson.Options),
            Actor = actor,
        });

        var commentsSent = false;
        if (card.Assignee is { } assignee && !string.IsNullOrWhiteSpace(comments))
        {
            if (_supervisor.IsAgentAlive(assignee))
            {
                _supervisor.Send(assignee, $"Ревью отклонено ({card.Id}): {comments}", from: actor);
                commentsSent = true;
            }
            else
            {
                // Исполнитель мёртв (волна 2, P2-8): Send бросил бы исключение —
                // 500 в API и падение circuit в UI. Фиксируем событием, не падаем.
                _events.Append(new DomainEvent
                {
                    Type = DomainEventTypes.ReviewRejectedAssigneeGone,
                    PayloadJson = JsonSerializer.Serialize(
                        new { task = card.Id, assignee = assignee.Value, comments },
                        DomainJson.Options),
                    Actor = actor,
                });
            }
        }

        return new ReviewResult(true,
            $"Задача {card.Id} возвращена в работу" +
            (commentsSent ? ", комментарии отправлены исполнителю" : ""));
    }

    private async Task<ReviewResult> ApproveAsync(
        TaskCard card,
        string actor,
        CancellationToken cancellationToken)
    {
        var repo = _workspace.ResolveRepo(card.Repo);
        if (repo is null)
        {
            if (!string.IsNullOrWhiteSpace(card.Repo))
                return new ReviewResult(false, $"Репозиторий '{card.Repo}' не настроен");

            // Нет git-репозитория: мердж-цепочка невозможна и не нужна — агент
            // работал напрямую в рабочей папке, мерджить некуда. Вердикт
            // ревью фиксируем, задачу закрываем (Review → Done допустим).
            using var approval = _kanban.TryReserveMerge(card);
            if (approval is null) return StaleReview(card.Id);
            approval.Complete(actor, "Ревью одобрено (без мерджа: репозиторий не настроен)");
            _events.Append(new DomainEvent
            {
                Type = DomainEventTypes.ReviewApproved,
                PayloadJson = JsonSerializer.Serialize(
                    new { task = card.Id, merged = "(без мерджа: репозиторий не настроен)" },
                    DomainJson.Options),
                Actor = actor,
            });
            return new ReviewResult(true,
                $"Задача {card.Id} одобрена, статус Done " +
                "(без мерджа: репозиторий не настроен)");
        }

        if (card.Assignee is not { } assignee)
        {
            return new ReviewResult(false, $"У задачи {card.Id} нет исполнителя — мерджить нечего");
        }

        return await MergeReviewedAsync(repo, card, assignee, actor, manual: false, cancellationToken);
    }

    private static ReviewResult StaleReview(string taskId) =>
        new(false, $"Ревью {taskId} устарело или уже выполняется. Обновите карточку.");

    /// <summary>Новая ревизия от перетаскивания не должна делать восстановление Git невозможным.</summary>
    public async Task<TaskCard?> DropCardAsync(KanbanService.CardDrag drag, TaskStatus status,
        Func<bool> isCurrentProject, CancellationToken token = default)
    {
        if (drag.From is not (TaskStatus.Review or TaskStatus.Done))
            return isCurrentProject() ? drag.Drop(_kanban, status) : null;

        var gate = await _reviewGates.AcquireAsync(drag.Id, token);
        try
        {
            if (_kanban.Find(drag.Id) is { Assignee: not null } card &&
                _workspace.ResolveRepo(card.Repo) is { } repo &&
                await PublicationBlockerAsync(repo, drag.Id, token) is { } blocker)
                throw new InvalidOperationException(blocker);
            return isCurrentProject() ? drag.Drop(_kanban, status) : null;
        }
        finally
        {
            _reviewGates.Release(drag.Id, gate);
        }
    }

    private async Task<string?> PublicationBlockerAsync(RepoConfig repo, string taskId, CancellationToken token)
    {
        try
        {
            var pending = await ReadPublicationAsync(repo, taskId, token);
            if (pending == null) return null;
            var card = _kanban.Find(taskId);
            if (card == null || !await CanResumeAsync(card, repo, pending.Entry, token))
                return "Git уже обновлён. Чтобы восстановить запись по журналу, проверьте настройки, " +
                    "ревизию карточки и состояние основной ветки.";
            var action = card.Status == TaskStatus.Done
                ? "Дописать журнал" : "Завершить по журналу";
            return $"Git уже обновлён. Откройте карточку и выберите «{action}».";
        }
        catch (InvalidOperationException ex) { return ex.Message; }
    }

    private Task<ReviewResult> MergeReviewedAsync(
        RepoConfig repo, TaskCard card, AgentId assignee, string actor, bool manual,
        CancellationToken cancellationToken) =>
        WithBaseLockAsync(repo, cancellationToken, () =>
            MergeReviewedLockedAsync(repo, card, assignee, actor, manual, cancellationToken));

    private async Task<ReviewResult> MergeReviewedLockedAsync(
        RepoConfig repo, TaskCard card, AgentId assignee, string actor, bool manual,
        CancellationToken cancellationToken)
    {
        // Проверяем под общей блокировкой до любого изменения ветки задачи.
        if (await PublicationBlockerAsync(repo, card.Id, cancellationToken) is { } blocker)
            return new(false, blocker);

        if ((manual || card.MergePolicy != MergePolicy.Human) &&
            await BasePublicationBlockerAsync(repo, cancellationToken) is { } baseBlocker)
            return new(false, baseBlocker);

        // 1. Ветка агента → ветка задачи.
        var toTask = await _workspace.MergeAgentIntoTaskAsync(
            repo, card.Id, assignee.Value, cancellationToken);
        if (!toTask.Success)
        {
            return new ReviewResult(false, $"Мердж в ветку задачи не удался:\n{toTask.Combined}");
        }

        // Пока Git готовил дерево, карточку могли изменить или отозвать с ревью.
        using var approval = _kanban.TryReserveMerge(card);
        if (approval is null) return StaleReview(card.Id);

        // 2. Policy human — ждём мерджа человеком (UI/API).
        if (!manual && card.MergePolicy == MergePolicy.Human)
        {
            _events.Append(new DomainEvent
            {
                Type = DomainEventTypes.ReviewApprovedAwaitingHuman,
                PayloadJson = JsonSerializer.Serialize(
                    new { task = card.Id }, DomainJson.Options),
                Actor = actor,
            });
            return new ReviewResult(true,
                $"Задача {card.Id} одобрена; мердж в base выполняет человек " +
                $"(POST /api/board/{card.Id}/merge)");
        }

        // 3. Ветка задачи → base.
        var toBase = await MergeBaseAsync(repo, card, actor, cancellationToken);
        if (!toBase.Success)
        {
            return new ReviewResult(false, $"Мердж в base не удался:\n{toBase.Combined}");
        }

        approval.Complete(actor, manual ? "Ручной мердж человеком" : "Ревью одобрено, смерджено в base");
        _events.Append(new DomainEvent
        {
            Type = manual ? DomainEventTypes.ReviewMergedManually : DomainEventTypes.ReviewApproved,
            PayloadJson = JsonSerializer.Serialize(
                new { task = card.Id, merged = toBase.Output.Trim() }, DomainJson.Options),
            Actor = actor,
        });
        await CleanupDoneTaskAsync(repo, card.Id, actor, cancellationToken);
        return new ReviewResult(true, $"Задача {card.Id} смержена в base, статус Done");
    }

    /// <summary>
    /// D-5 (волна 4): best-effort уборка задачи после Done — _task-worktree и
    /// ветки task/agents. Сбой уборки не откатывает мердж (мердж уже состоялся,
    /// задача уже Done) — фиксируем событием task.cleanup_failed.
    /// </summary>
    private async Task CleanupDoneTaskAsync(
        RepoConfig repo,
        string taskId,
        string actor,
        CancellationToken cancellationToken)
    {
        var cleanup = await _workspace.CleanupTaskAsync(repo, taskId, cancellationToken);
        if (!cleanup.Success)
        {
            _events.Append(new DomainEvent
            {
                Type = DomainEventTypes.TaskCleanupFailed,
                PayloadJson = JsonSerializer.Serialize(
                    new { task = taskId, output = cleanup.Combined }, DomainJson.Options),
                Actor = actor,
            });
        }
    }

    /// <summary>
    /// Ручной мердж человеком (policy human или override): полная цепочка
    /// агент→задача→base + Done. Используется API и UI.
    /// </summary>
    public async Task<ReviewResult> MergeManuallyAsync(
        string taskId,
        string actor,
        CancellationToken cancellationToken = default)
    {
        // Гейт на задачу (волна 2, P2-9): параллельные мерджи не гонят
        // одну и ту же цепочку одновременно.
        var gate = await _reviewGates.AcquireAsync(taskId, cancellationToken);
        try
        {
            var card = _kanban.Find(taskId);
            if (card is null)
            {
                return new ReviewResult(false, $"Задача {taskId} не найдена");
            }

            if (card.Assignee is not { } assignee)
            {
                return new ReviewResult(false, "У задачи нет исполнителя");
            }

            // Переход к Done проверяем ДО мерджа (волна 2, P3-16): не закрываем
            // задачу мимо ревью и не оставляем смерженную, но открытую карточку.
            if (!KanbanService.IsTransitionAllowed(card.Status, TaskStatus.Done))
            {
                return new ReviewResult(false,
                    $"Нельзя закрыть задачу {taskId}: переход {card.Status} → Done " +
                    "недопустим (Done достижим только из Review, DESIGN §15)");
            }

            var repo = _workspace.ResolveRepo(card.Repo);
            if (repo is null)
            {
                return new ReviewResult(false, "Репозиторий не настроен (config/repos.json)");
            }

            if (_kanban.Builds is not null) return new(false, "Сборка общей папки не подтверждает изменения в git worktree.");
            _kanban.EnsureDependenciesDone(taskId);
            return await MergeReviewedAsync(repo, card, assignee, actor, manual: true, cancellationToken);
        }
        catch (InvalidOperationException ex) { return new(false, ex.Message); }
        finally
        {
            _reviewGates.Release(taskId, gate);
        }
    }

    /// <summary>
    /// Мердж ветки задачи в base-ветку (основной репозиторий). Требования:
    /// репозиторий чистый и стоит на base-ветке.
    /// </summary>
    public async Task<GitResult> MergeIntoBaseAsync(
        RepoConfig repo,
        string taskId,
        CancellationToken cancellationToken = default)
    {
        var card = _kanban.Find(taskId);
        if (card is null) return new GitResult(false, -1, "", StaleReview(taskId).Message);

        return await WithBaseLockAsync(repo, cancellationToken, async () =>
        {
            if (await PublicationBlockerAsync(repo, card.Id, cancellationToken) is { } blocker)
                return new GitResult(false, -1, "", blocker);
            if (await BasePublicationBlockerAsync(repo, cancellationToken) is { } baseBlocker)
                return new GitResult(false, -1, "", baseBlocker);
            if (_kanban.Builds is not null)
                return new GitResult(false, -1, "", "Сборка общей папки не подтверждает изменения в git worktree.");
            try
            {
                using var approval = _kanban.TryReserveMerge(card);
                return approval is null
                    ? new GitResult(false, -1, "", StaleReview(taskId).Message)
                    : await MergeBaseAsync(repo, card, Actors.Human, cancellationToken);
            }
            catch (InvalidOperationException ex) { return new GitResult(false, -1, "", ex.Message); }
        });
    }

    private async Task<GitResult> MergeBaseAsync(
        RepoConfig repo, TaskCard card, string actor, CancellationToken cancellationToken)
    {
        var taskBranch = GitWorkspace.GetTaskBranch(card.Id, _workspace.ProjectId);
        var source = await _git.RunAsync(repo.Path, ["rev-parse", "--verify", $"refs/heads/{taskBranch}"], cancellationToken);
        if (!source.Success) return source;
        var sha = source.Output.Trim();

        var status = await _git.RunAsync(repo.Path, ["status", "--porcelain"], cancellationToken);
        if (!status.Success)
        {
            return status;
        }

        if (!string.IsNullOrWhiteSpace(status.Output))
        {
            return new GitResult(false, -1, "",
                $"Base-репозиторий грязный — очисти перед мерджем:\n{status.Output}");
        }

        var branch = await _git.RunAsync(
            repo.Path, ["rev-parse", "--abbrev-ref", "HEAD"], cancellationToken);
        if (!branch.Success)
        {
            return branch;
        }

        var current = branch.Output.Trim();
        if (!string.Equals(current, repo.BaseBranch, StringComparison.Ordinal))
        {
            return new GitResult(false, -1, "",
                $"Репозиторий на ветке '{current}', ожидалась base '{repo.BaseBranch}'");
        }

        // Журнал позволяет сверить base с конкретным коммитом при сбое между
        // git merge и записью Done. Движение ветки не меняет выбранный коммит.
        _events.Append(new DomainEvent
        {
            Type = DomainEventTypes.ReviewMergeStarted,
            PayloadJson = JsonSerializer.Serialize(
                new { task = card.Id, card.Revision, repo = repo.Name, repo.BaseBranch, sha },
                DomainJson.Options),
            Actor = actor,
        });
        return await _git.MergeAsync(repo.Path, sha, cancellationToken);
    }

    /// <summary>
    /// Пробный мердж (UI_PLAN §C3): мердж ветки задачи в base во временном
    /// worktree. Конфликты подтверждаются индексом Git. Успех требует уборки.
    /// </summary>
    public async Task<TrialMergeResult> TrialMergeAsync(
        string taskId,
        CancellationToken cancellationToken = default)
    {
        var card = _kanban.Find(taskId);
        if (card is null)
        {
            return new TrialMergeResult(false, [], $"Задача {taskId} не найдена");
        }

        var repo = _workspace.ResolveRepo(card.Repo);
        if (repo is null)
        {
            return new TrialMergeResult(false, [], "Репозиторий не настроен (config/repos.json)");
        }

        var taskBranch = GitWorkspace.GetTaskBranch(taskId, _workspace.ProjectId);
        var cancelled = new TrialMergeResult(false, [], "Проверка отменена.");
        if (cancellationToken.IsCancellationRequested)
            return cancelled;

        var exists = await _git.BranchExistsAsync(repo.Path, taskBranch, cancellationToken);
        if (cancellationToken.IsCancellationRequested)
            return cancelled;
        if (!exists)
            return new TrialMergeResult(false, [], $"Ветки задачи {taskBranch} нет");

        var parent = Path.Combine(_workspace.WorkspaceRoot, "_trial", taskId);
        var tempWorktree = Path.Combine(parent, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(parent);
        TrialMergeResult result;
        GitResult? added = null;
        GitResult? cleanup = null;
        try
        {
            // Отмена посреди checkout может оставить зарегистрированное дерево.
            // Создание и удаление ограничены штатным тайм-аутом Git.
            added = await _git.RunAsync(repo.Path,
                ["worktree", "add", "--detach", tempWorktree, repo.BaseBranch], CancellationToken.None);
            if (!added.Success)
                result = new(false, [], $"Не удалось создать временный worktree:\n{added.Combined}");
            else if (cancellationToken.IsCancellationRequested)
                result = cancelled;
            else
                result = await CheckTrialMergeAsync(tempWorktree, taskBranch, cancellationToken);
        }
        finally
        {
            // post-checkout может вернуть ошибку уже после регистрации дерева.
            if (added is { Success: true } || Directory.Exists(tempWorktree))
                cleanup = await _git.WorktreeRemoveAsync(repo.Path, tempWorktree, CancellationToken.None);

            try
            {
                Directory.Delete(parent);
            }
            catch (IOException)
            {
                // У другого пробного слияния той же задачи может остаться свой каталог.
            }
        }

        if (cleanup is { Success: false })
            return new(false, result.Conflicts,
                $"Не удалось удалить временный worktree {tempWorktree}.\n{cleanup.Combined}");
        return cancellationToken.IsCancellationRequested ? cancelled : result;
    }

    private async Task<TrialMergeResult> CheckTrialMergeAsync(
        string worktree, string taskBranch, CancellationToken cancellationToken)
    {
        var merge = await _git.RunAsync(worktree,
            ["merge", "--no-commit", "--no-ff", taskBranch], cancellationToken);
        if (merge.Success)
            return new(true, [], "Мердж чистый — конфликтов нет, можно мерджить.");
        if (cancellationToken.IsCancellationRequested)
            return new(false, [], "Проверка отменена.");

        // -z сохраняет пробелы, переводы строк и Unicode в именах без кавычек Git.
        var paths = await _git.RunAsync(worktree,
            ["diff", "--name-only", "--diff-filter=U", "-z"], cancellationToken);
        if (!paths.Success || (paths.Output.Length > 0 && !paths.Output.EndsWith('\0')))
            return new(false, [], $"Не удалось получить список конфликтов.\n{merge.Combined}\n{paths.Combined}");

        var conflicts = paths.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        if (conflicts.Length == 0)
            return new(false, [], $"Не удалось выполнить пробный мердж.\n{merge.Combined}");

        return new(false, conflicts,
            $"Конфликты при мердже ветки задачи в base ({conflicts.Length} файлов)");
    }

    public sealed record TrialMergeResult(
        bool Clean,
        IReadOnlyList<string> Conflicts,
        string Message);
}
