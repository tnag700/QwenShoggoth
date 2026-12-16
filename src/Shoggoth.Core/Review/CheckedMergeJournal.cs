using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Shoggoth.Core.Board;
using Shoggoth.Core.Git;
using Shoggoth.Core.Serialization;
using TaskStatus = Shoggoth.Core.Board.TaskStatus;

namespace Shoggoth.Core.Review;

public sealed partial class ReviewService
{
    // Вне ротируемой истории храним только идентификаторы, хеши и число тестов.
    // Команда, лог и пути пользователя в объекты Git не попадают.
    private sealed record CheckedMerge(string CheckId, [property: JsonRequired] long Revision, MergeInputs Inputs,
        string Commit, string Tree, int Executed, string? BaseBranch = null)
    {
        [JsonIgnore] public string Reason => $"Коммит {Commit}, дерево {Tree}";

        public bool Matches(MergeCheckResult check) => check.CanMerge && check.CheckId == CheckId &&
            check.Revision == Revision && check.Inputs == Inputs && check.Tree == Tree && check.Executed == Executed;
    }

    // До восстановления сессий находим незавершённые публикации одним запросом
    // на репозиторий. Журнал Git переживает и перезапуск, и ротацию событий.
    public async Task RestorePublicationGuardsAsync(Action<string>? warn = null, CancellationToken token = default)
    {
        var groups = _kanban.List()
            .Where(c => c.Assignee != null && c.Status is TaskStatus.Review or TaskStatus.Done)
            .GroupBy(c => _workspace.ResolveRepo(c.Repo));
        foreach (var group in groups)
        {
            if (group.Key is not { } repo) continue;
            var refs = await _git.RunAsync(repo.Path,
                ["for-each-ref", "--format=%(refname)", "refs/shoggoth/checked/"], token);
            if (!refs.Success)
            {
                // Если общий запрос недоступен, проверяем ссылки карточек по одной.
                foreach (var card in group)
                {
                    try
                    {
                        if (await ReadPublicationAsync(repo, card.Id, token) != null)
                            _kanban.ProtectPublication(card.Id);
                    }
                    catch (InvalidOperationException)
                    {
                        warn?.Invoke($"Не удалось проверить журнал слияния {card.Id} в {repo.Name}.");
                    }
                }
                continue;
            }

            var markers = refs.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToHashSet(StringComparer.Ordinal);
            foreach (var card in group)
                if (markers.Contains(PublicationRef(card.Id))) _kanban.ProtectPublication(card.Id);
        }
    }

    private sealed record Publication(CheckedMerge Entry, string ObjectId);

    private string PublicationRef(string taskId)
    {
        var scope = JsonSerializer.SerializeToUtf8Bytes(new { _workspace.ProjectId, taskId });
        return "refs/shoggoth/checked/" + Convert.ToHexStringLower(SHA256.HashData(scope));
    }

    private static bool IsObjectId(string? value, int length) =>
        length is 40 or 64 && value?.Length == length && value.All(Uri.IsHexDigit);

    private async Task<Publication> PreparePublicationAsync(RepoConfig repo, CheckedMerge entry, CancellationToken token)
    {
        var blob = await _git.RunWithInputAsync(repo.Path, ["hash-object", "-w", "--stdin"],
            JsonSerializer.Serialize(entry, DomainJson.Options), token);
        var oid = blob.Output.Trim();
        if (!blob.Success || !IsObjectId(oid, entry.Commit.Length))
            throw new InvalidOperationException("Не удалось подготовить запись о слиянии.");
        return new(entry, oid);
    }

    private async Task PublishAsync(RepoConfig repo, string agentId, Publication pending)
    {
        var entry = pending.Entry;
        var inputs = entry.Inputs;
        var task = GitWorkspace.GetTaskBranch(inputs.TaskId, _workspace.ProjectId);
        var agent = GitWorkspace.GetAgentBranch(inputs.TaskId, agentId, _workspace.ProjectId);
        // В режиме -z каждое имя заканчивается NUL. Отдельная транзакция start ...
        // commit не применится частично, даже если канал stdin оборвётся.
        if (task.Contains('\0') || agent.Contains('\0') || repo.BaseBranch.Contains('\0'))
            throw new InvalidOperationException("Недопустимое имя ссылки Git.");
        var transaction = "start\0" +
            $"verify refs/heads/{task}\0{inputs.Task}\0" +
            $"verify refs/heads/{agent}\0{inputs.Agent}\0" +
            $"update refs/heads/{repo.BaseBranch}\0{entry.Commit}\0{inputs.Base}\0" +
            $"create {PublicationRef(inputs.TaskId)}\0{pending.ObjectId}\0" +
            "prepare\0commit\0";
        var update = await _git.RunWithInputAsync(repo.Path, ["update-ref", "--stdin", "--no-deref", "-z"], transaction);
        // Потеря ответа после commit не означает, что транзакция не состоялась.
        if (!update.Success && await ReadPublicationAsync(repo, inputs.TaskId, CancellationToken.None) != pending)
            throw new InvalidOperationException($"Не удалось обновить ожидаемые ссылки Git. {update.Combined}");
    }

    // Вызывается под общей блокировкой base. Другой проект может использовать
    // тот же репозиторий, поэтому смотрим журнал Git, а не только текущую доску.
    private async Task<string?> BasePublicationBlockerAsync(RepoConfig repo, CancellationToken token)
    {
        var refs = await _git.RunAsync(repo.Path,
            ["for-each-ref", "--format=%(objectname)", "refs/shoggoth/checked/"], token);
        const string unreadable = "Не удалось проверить журнал слияний основной ветки.";
        if (!refs.Success) return unreadable;
        if (string.IsNullOrWhiteSpace(refs.Output)) return null;

        var head = await _git.RunAsync(repo.Path, ["rev-parse", "--verify", $"refs/heads/{repo.BaseBranch}"], token);
        if (!head.Success) return unreadable;
        foreach (var oid in refs.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!IsObjectId(oid, oid.Length)) return unreadable;
            var blob = await _git.RunAsync(repo.Path, ["cat-file", "blob", oid], token);
            if (!blob.Success) return unreadable;
            try
            {
                var entry = JsonSerializer.Deserialize<CheckedMerge>(blob.Output, DomainJson.Options);
                if (entry?.Inputs == null) return unreadable;
                if ((entry.BaseBranch == null || entry.BaseBranch == repo.BaseBranch) && entry.Commit == head.Output.Trim())
                    return $"Сначала завершите по журналу слияние задачи {entry.Inputs.TaskId} в {repo.BaseBranch}.";
            }
            catch (JsonException) { return unreadable; }
        }
        return null;
    }

    private async Task<Publication?> ReadPublicationAsync(RepoConfig repo, string taskId, CancellationToken token)
    {
        var marker = await _git.RunAsync(repo.Path, ["rev-parse", "--verify", "--quiet", PublicationRef(taskId)], token);
        if (marker.ExitCode == 1) return null;
        var oid = marker.Output.Trim();
        if (!marker.Success || !IsObjectId(oid, oid.Length))
            throw new InvalidOperationException("Не удалось прочитать ссылку незавершённого слияния.");
        var blob = await _git.RunAsync(repo.Path, ["cat-file", "blob", oid], token);
        try
        {
            var entry = blob.Success ? JsonSerializer.Deserialize<CheckedMerge>(blob.Output, DomainJson.Options) : null;
            if (entry?.Inputs?.TaskId == taskId && !string.IsNullOrWhiteSpace(entry.CheckId) &&
                entry.Revision >= 0 && entry.Executed > 0 &&
                IsObjectId(entry.Commit, oid.Length) && IsObjectId(entry.Tree, oid.Length) &&
                IsObjectId(entry.Inputs.Base, oid.Length) && IsObjectId(entry.Inputs.Task, oid.Length) &&
                IsObjectId(entry.Inputs.Agent, oid.Length))
                return new(entry, oid);
        }
        catch (JsonException) { /* Любое повреждение блокирует и повтор, и новую запись. */ }
        throw new InvalidOperationException("Повреждена запись о незавершённом слиянии.");
    }

    private async Task ClearPublicationAsync(RepoConfig repo, Publication pending)
    {
        var result = await _git.RunAsync(repo.Path,
            ["update-ref", "--no-deref", "-d", PublicationRef(pending.Entry.Inputs.TaskId), pending.ObjectId]);
        if (!result.Success && await ReadPublicationAsync(repo, pending.Entry.Inputs.TaskId, CancellationToken.None) != null)
            throw new InvalidOperationException("Не удалось снять отметку незавершённого слияния.");
    }

    private async Task<bool> CanResumeAsync(TaskCard card, RepoConfig repo, CheckedMerge entry, CancellationToken token)
    {
        var expectedRevision = card.Status switch
        {
            TaskStatus.Review => entry.Revision,
            TaskStatus.Done => entry.Revision + 1,
            _ => -1,
        };
        return card.Revision == expectedRevision && card.Assignee != null &&
            CheckConfig(card, repo) == entry.Inputs.Config &&
            (LastMergeCheck(card.Id) is not { } latest || entry.Matches(latest)) &&
            await _workspace.IsBaseAtAsync(repo, entry.Commit, entry.Tree, token) &&
            _kanban.Find(card.Id)?.Revision == card.Revision && ReferenceEquals(_workspace.ResolveRepo(card.Repo), repo);
    }

    private async Task<CheckedMerge?> RecoverableAsync(string taskId, CancellationToken token)
    {
        var card = _kanban.Find(taskId);
        if (card == null || _workspace.ResolveRepo(card.Repo) is not { } repo) return null;
        try
        {
            var publication = await ReadPublicationAsync(repo, taskId, token);
            return publication != null && await CanResumeAsync(card, repo, publication.Entry, token)
                ? publication.Entry : null;
        }
        catch (InvalidOperationException) { return null; }
    }

    public async Task<bool> CanCompleteCheckedAsync(MergeCheckResult check, CancellationToken token = default) =>
        check.CanMerge && await RecoverableAsync(check.Inputs.TaskId, token) is { } entry && entry.Matches(check);

    // Для UI после ротации: эта запись разрешает только завершение по журналу.
    public sealed record CheckedMergeRecovery(string CheckId, string Commit, string Tree);

    public async Task<CheckedMergeRecovery?> PendingCheckedAsync(string taskId, CancellationToken token = default)
    {
        var entry = await RecoverableAsync(taskId, token);
        return entry == null ? null : new(entry.CheckId, entry.Commit, entry.Tree);
    }
}
