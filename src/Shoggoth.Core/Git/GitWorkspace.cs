namespace Shoggoth.Core.Git;

/// <summary>
/// Git-воркспейсы (DESIGN.md §9.1): worktree на агента, ветки задачи и агента.
///
/// В хосте ветки task/<projectId>/<taskId> и agents/<projectId>/<taskId>/<agentId>. В диздоке было
/// task/<taskId>/<agentId> — git запрещает ref, который одновременно файл и
/// директорию (task/T-1 и task/T-1/agent1 не могут сосуществовать), поэтому
/// ветки агентов вынесены в префикс agents/.
///
/// Layout: <workspaceRoot>/<taskId>/<agentId> — worktree агента;
///         <workspaceRoot>/<taskId>/_task — worktree ветки задачи (для мерджа).
/// </summary>
public sealed class GitWorkspace
{
    private readonly IGitService _git;
    private readonly Dictionary<string, RepoConfig> _repos;
    private readonly object _gate = new();

    public string WorkspaceRoot { get; }

    // Вне хоста старые автономные воркспейсы могут по-прежнему работать без проекта.
    public string? ProjectId { get; }

    /// <summary>Все настроенные репозитории (для UI/дашборда).</summary>
    public IReadOnlyCollection<RepoConfig> Repos
    {
        get { lock (_gate) return _repos.Values.ToList(); }
    }

    /// <summary>Добавить/заменить репозиторий (горячее обновление из UI).</summary>
    public void AddRepo(RepoConfig repo)
    {
        lock (_gate) _repos[repo.Name] = repo;
    }

    /// <summary>Удалить репозиторий из воркспейса (персист конфига — забота UI).</summary>
    public bool RemoveRepo(string name)
    {
        lock (_gate) return _repos.Remove(name);
    }

    public GitWorkspace(IGitService git, IEnumerable<RepoConfig> repos, string workspaceRoot,
        string? projectId = null)
    {
        _git = git;
        ProjectId = projectId;

        // W3-8: дубли имён репозиториев (без учёта регистра) в repos.json роняли
        // хост на старте (ToDictionary бросает ArgumentException). Оставляем
        // первое вхождение — дедупликация честнее краша.
        _repos = new Dictionary<string, RepoConfig>(StringComparer.OrdinalIgnoreCase);
        foreach (var repo in repos)
        {
            _repos.TryAdd(repo.Name, repo);
        }

        WorkspaceRoot = Path.GetFullPath(workspaceRoot);
    }

    /// <summary>Репозиторий по имени; только если имя не задано — первый (дефолт).</summary>
    public RepoConfig? ResolveRepo(string? repoName)
    {
        lock (_gate)
        {
            if (!string.IsNullOrWhiteSpace(repoName)) return _repos.GetValueOrDefault(repoName);
            return _repos.Values.OrderBy(r => r.Name, StringComparer.Ordinal).FirstOrDefault();
        }
    }

    public string GetWorktreePath(string taskId, string agentId) =>
        Path.Combine(WorkspaceRoot, taskId, agentId);

    public string GetTaskWorktreePath(string taskId) =>
        Path.Combine(WorkspaceRoot, taskId, "_task");

    private static string TaskKey(string taskId, string? projectId) =>
        projectId is null ? taskId : $"{projectId}/{taskId}";

    public static string GetTaskBranch(string taskId, string? projectId = null) =>
        $"task/{TaskKey(taskId, projectId)}";

    public static string GetAgentBranch(string taskId, string agentId, string? projectId = null) =>
        $"agents/{TaskKey(taskId, projectId)}/{agentId}";

    internal Task<GitResult> CheckAgentWorktreeAsync(
        RepoConfig repo, string taskId, string agentId, CancellationToken token) =>
        CheckWorktreeAsync(repo, GetWorktreePath(taskId, agentId),
            GetAgentBranch(taskId, agentId, ProjectId), token);

    private async Task<GitResult> CheckWorktreeAsync(
        RepoConfig repo, string path, string branch, CancellationToken token)
    {
        // Один .git не доказывает принадлежность каталога этому проекту.
        if (!File.Exists(Path.Combine(path, ".git")))
            return new GitResult(false, -1, "", $"Каталог занят (не worktree): {path}");

        string[] commonDir = ["rev-parse", "--path-format=absolute", "--git-common-dir"];
        var expected = await _git.RunAsync(repo.Path, commonDir, token);
        var actual = await _git.RunAsync(path, commonDir, token);
        var current = await _git.RunAsync(path, ["symbolic-ref", "HEAD"], token);
        if (!expected.Success || !actual.Success || !current.Success
            || expected.Output.Trim() != actual.Output.Trim()
            || current.Output.Trim() != $"refs/heads/{branch}")
        {
            return new GitResult(false, -1, "",
                $"Проверьте репозиторий и ветку в {path}. Ожидалась {branch}. Файлы сохранены.");
        }
        return new GitResult(true, 0, $"Worktree уже существует: {path}", "");
    }

    /// <summary>
    /// Гарантировать worktree агента: ветка задачи (от BaseBranch) → ветка агента
    /// (от ветки задачи) → worktree. Идемпотентно.
    /// </summary>
    public async Task<GitResult> EnsureWorktreeAsync(
        RepoConfig repo,
        string taskId,
        string agentId,
        CancellationToken cancellationToken = default)
    {
        var worktreePath = GetWorktreePath(taskId, agentId);
        var taskBranch = GetTaskBranch(taskId, ProjectId);
        var agentBranch = GetAgentBranch(taskId, agentId, ProjectId);
        if (Directory.Exists(worktreePath))
        {
            return await CheckWorktreeAsync(repo, worktreePath, agentBranch, cancellationToken);
        }

        if (!await _git.BranchExistsAsync(repo.Path, taskBranch, cancellationToken))
        {
            // D-4 (волна 4): ветка задачи форкается ОТ BaseBranch, а не от текущего
            // HEAD — иначе репозиторий, оставленный на feature-ветке, засоряет все
            // задачи чужими коммитами. Если BaseBranch нет локально — явный отказ
            // (конфиг репозитория нужно починить), а не тихий форк от HEAD.
            var created = await _git.RunAsync(
                repo.Path, ["branch", taskBranch, repo.BaseBranch], cancellationToken);

            // Гонка: конкурентное создание той же ветки (двух агентов назначили
            // на одну задачу) — «already exists» НЕ ошибка, ветка пригодна.
            // Перепроверка отделяет гонку от настоящего отказа (BaseBranch нет).
            if (!created.Success
                && !await _git.BranchExistsAsync(repo.Path, taskBranch, cancellationToken))
            {
                return new GitResult(
                    false, created.ExitCode, created.Output,
                    $"Не удалось создать {taskBranch} от BaseBranch '{repo.BaseBranch}': " +
                    created.Error);
            }
        }

        if (!await _git.BranchExistsAsync(repo.Path, agentBranch, cancellationToken))
        {
            var created = await _git.RunAsync(
                repo.Path, ["branch", agentBranch, taskBranch], cancellationToken);

            // Та же гонка на ветке агента: перепроверка — уже существует или отказ.
            if (!created.Success
                && !await _git.BranchExistsAsync(repo.Path, agentBranch, cancellationToken))
            {
                return created;
            }
        }

        Directory.CreateDirectory(Path.GetDirectoryName(worktreePath)!);
        return await _git.WorktreeAddAsync(repo.Path, worktreePath, agentBranch, cancellationToken);
    }

    /// <summary>
    /// Смержить ветку агента в ветку задачи (в worktree задачи). Конфликт →
    /// ненулевой exit и вывод с конфликтами (эскалация директору/человеку).
    /// </summary>
    public async Task<GitResult> MergeAgentIntoTaskAsync(
        RepoConfig repo,
        string taskId,
        string agentId,
        CancellationToken cancellationToken = default)
    {
        var taskWorktree = GetTaskWorktreePath(taskId);
        var taskBranch = GetTaskBranch(taskId, ProjectId);
        var agentBranch = GetAgentBranch(taskId, agentId, ProjectId);

        if (Directory.Exists(taskWorktree))
        {
            var check = await CheckWorktreeAsync(repo, taskWorktree, taskBranch, cancellationToken);
            if (!check.Success) return check;
        }
        else
        {
            Directory.CreateDirectory(Path.GetDirectoryName(taskWorktree)!);
            var added = await _git.WorktreeAddAsync(repo.Path, taskWorktree, taskBranch, cancellationToken);
            if (!added.Success)
            {
                return added;
            }
        }

        return await _git.MergeAsync(taskWorktree, agentBranch, cancellationToken);
    }

    /// <summary>Удалить worktree агента (ветки сохраняются — работа остаётся в git).</summary>
    public async Task<GitResult> RemoveWorktreeAsync(
        RepoConfig repo,
        string taskId,
        string agentId,
        CancellationToken cancellationToken = default)
    {
        var worktreePath = GetWorktreePath(taskId, agentId);
        if (!Directory.Exists(worktreePath))
        {
            return new GitResult(true, 0, "Worktree не существует", "");
        }

        return await RemoveCleanWorktreeAsync(repo, worktreePath,
            GetAgentBranch(taskId, agentId, ProjectId), cancellationToken);
    }

    private async Task<GitResult> RemoveCleanWorktreeAsync(
        RepoConfig repo, string path, string branch, CancellationToken token)
    {
        var check = await CheckWorktreeAsync(repo, path, branch, token);
        if (!check.Success) return check;

        // В отличие от временного пробного мерджа здесь могут быть единственные
        // копии файлов пользователя, в том числе игнорируемые .gitignore.
        var status = await _git.RunAsync(path, ["status", "--porcelain", "--ignored"], token);
        if (!status.Success) return status;
        if (!string.IsNullOrWhiteSpace(status.Output))
            return new GitResult(false, -1, "", $"В {path} остались локальные файлы. Worktree сохранён.");

        return await _git.RunAsync(repo.Path, ["worktree", "remove", path], token);
    }

    /// <summary>
    /// Уборка задачи после Done (D-5, аудит волны 4): _task-worktree и ветки
    /// task/&lt;id&gt; / agents/&lt;id&gt;/* больше не копятся вечно (диск + git worktree list).
    ///
    /// Ветки удаляются ТОЛЬКО безопасным <c>git branch -d</c>: неслитая работа
    /// остаётся в git и видна оператору. Ветки, занятые живыми worktree'ами,
    /// git тоже не отдаст — это нормально. Уборка best-effort: сбой не откатывает
    /// мердж (вызывающий фиксирует событие task.cleanup_failed).
    /// </summary>
    public async Task<GitResult> CleanupTaskAsync(
        RepoConfig repo,
        string taskId,
        CancellationToken cancellationToken = default)
    {
        var outputs = new List<string>();

        // 1. _task-worktree (создаётся при мердже агента в ветку задачи).
        var taskWorktree = GetTaskWorktreePath(taskId);
        if (Directory.Exists(taskWorktree))
        {
            var removed = await RemoveCleanWorktreeAsync(
                repo, taskWorktree, GetTaskBranch(taskId, ProjectId), cancellationToken);
            outputs.Add($"worktree _task: {removed.Combined}");
            if (!removed.Success)
            {
                return new GitResult(
                    false, removed.ExitCode, string.Join("\n", outputs), removed.Error);
            }

            // Опустевший каталог задачи убираем, если агентских worktree не осталось.
            TryRemoveEmptyDirectory(Path.GetDirectoryName(taskWorktree)!);
        }

        // 2. Ветка задачи: -d — только если слита в base (после успешного мерджа — да).
        var taskBranch = GetTaskBranch(taskId, ProjectId);
        if (await _git.BranchExistsAsync(repo.Path, taskBranch, cancellationToken))
        {
            var deleted = await _git.RunAsync(
                repo.Path, ["branch", "-d", taskBranch], cancellationToken);
            outputs.Add($"branch {taskBranch}: {deleted.Combined}");
            // Отказ -d (ветка не слита / занята worktree) — не ошибка уборки:
            // работа остаётся в git, решение об удалении — за оператором.
        }

        // 3. Ветки агентов задачи: agents/<taskId>/*.
        var list = await _git.RunAsync(
            repo.Path, ["branch", "--format=%(refname:short)", "--list", GetAgentBranch(taskId, "*", ProjectId)], cancellationToken);
        if (list.Success)
        {
            foreach (var line in list.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var name = line.Trim().TrimStart('*', ' ');
                if (name.Length == 0)
                {
                    continue;
                }

                var deleted = await _git.RunAsync(
                    repo.Path, ["branch", "-d", name], cancellationToken);
                outputs.Add($"branch {name}: {deleted.Combined}");
            }
        }

        return new GitResult(true, 0, string.Join("\n", outputs), "");
    }

    private async Task<bool> OnBaseBranchAsync(RepoConfig repo, CancellationToken token)
    {
        var branch = await _git.RunAsync(repo.Path, ["symbolic-ref", "-q", "HEAD"], token);
        return branch.Success && branch.Output.Trim() == $"refs/heads/{repo.BaseBranch}";
    }

    internal async Task<bool> IsBaseAtAsync(RepoConfig repo, string commit, string tree, CancellationToken token)
    {
        if (!await OnBaseBranchAsync(repo, token)) return false;
        var head = await _git.RunAsync(repo.Path, ["rev-parse", "HEAD", "HEAD^{tree}"], token);
        return head.Success && head.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries |
            StringSplitOptions.TrimEntries).SequenceEqual([commit, tree]);
    }

    internal async Task CheckCleanBaseAsync(RepoConfig repo, string expected, CancellationToken token,
        string? incoming = null)
    {
        if (!await OnBaseBranchAsync(repo, token))
            throw new InvalidOperationException($"Рабочая копия должна быть на ветке {repo.BaseBranch}.");
        var index = await _git.RunAsync(repo.Path, ["diff", "--cached", "--quiet", expected, "--"], token);
        var status = await _git.RunAsync(repo.Path,
            ["status", "--porcelain", "--untracked-files=normal", "--ignore-submodules=none"], token);
        if (!index.Success || !status.Success || status.Output.Length != 0)
            throw new InvalidOperationException("Проверьте индекс и локальные изменения в рабочей копии базы.");
        if (incoming != null) await CheckIgnoredPathsAsync(repo, expected, incoming, token);
    }

    // read-tree --dry-run допускает перезапись игнорируемого файла. Проверяем
    // пересечения с новыми путями отдельно, включая замену каталога файлом.
    private async Task CheckIgnoredPathsAsync(RepoConfig repo, string expected, string incoming, CancellationToken token)
    {
        async Task<string[]> PathsAsync(string[] args)
        {
            var result = await _git.RunAsync(repo.Path, args, token);
            if (!result.Success || (result.Output.Length != 0 && !result.Output.EndsWith('\0')))
                throw new InvalidOperationException("Не удалось сверить пути в рабочей копии базы.");
            return result.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        }

        var ignored = await PathsAsync(["ls-files", "-z", "--others", "--ignored", "--exclude-standard", "--directory"]);
        if (ignored.Length == 0) return;
        var added = await PathsAsync(["diff", "-z", "--name-only", "--no-renames", "--diff-filter=A",
            expected, incoming, "--"]);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (var local in ignored)
        {
            var path = local.TrimEnd('/') + "/";
            if (added.Any(name => (name + "/").StartsWith(path, comparison) || path.StartsWith(name + "/", comparison)))
                throw new InvalidOperationException($"Слияние затрагивает игнорируемый путь {local}. Файлы сохранены.");
        }
    }

    // HEAD уже опубликован. Сверяем индекс с деревьями явно: status относительно
    // нового HEAD посчитает чистый старый индекс локальной правкой.
    internal async Task FinishCheckoutAsync(RepoConfig repo, string expected, string commit, string tree)
    {
        var index = await _git.RunAsync(repo.Path, ["diff", "--cached", "--quiet", commit, "--"]);
        if (index.ExitCode == 1)
        {
            var old = await _git.RunAsync(repo.Path, ["diff", "--cached", "--quiet", expected, "--"]);
            var worktree = await _git.RunAsync(repo.Path, ["diff", "--quiet", "--ignore-submodules=none", "--"]);
            var untracked = await _git.RunAsync(repo.Path, ["ls-files", "-z", "--others", "--exclude-standard"]);
            if (!old.Success || !worktree.Success || !untracked.Success || untracked.Output.Length != 0)
                throw new InvalidOperationException("Рабочая копия или индекс изменились. Локальные файлы сохранены.");
            await CheckIgnoredPathsAsync(repo, expected, commit, CancellationToken.None);
            if (!await IsBaseAtAsync(repo, commit, tree, CancellationToken.None))
                throw new InvalidOperationException("После записи ветка изменилась. Сверьте HEAD и журнал.");
            var checkout = await _git.RunAsync(repo.Path, ["read-tree", "-m", "-u", expected, commit]);
            if (!checkout.Success)
                throw new InvalidOperationException($"Ветка обновлена. Проверьте рабочую копию. {checkout.Combined}");
        }
        else if (!index.Success)
            throw new InvalidOperationException("Не удалось проверить индекс базы.");

        await CheckCleanBaseAsync(repo, commit, CancellationToken.None);
        if (!await IsBaseAtAsync(repo, commit, tree, CancellationToken.None))
            throw new InvalidOperationException("Вершина базы изменилась. Сверьте коммит с журналом.");
    }

    // Ссылки, занятые живыми worktree или сдвинувшиеся после проверки, оставляем.
    // Не обходим чужие ветки агентов по маске.
    internal async Task<GitResult> CleanupCheckedAsync(RepoConfig repo, string taskId, string agentId,
        string taskSha, string agentSha)
    {
        var task = GetTaskBranch(taskId, ProjectId);
        var path = GetTaskWorktreePath(taskId);
        if (Directory.Exists(path))
        {
            var head = await _git.RunAsync(path, ["rev-parse", "HEAD"]);
            if (!head.Success || head.Output.Trim() != taskSha)
                return new(true, 0, "Рабочая копия задачи изменилась и сохранена.", "");
            var removed = await RemoveCleanWorktreeAsync(repo, path, task, CancellationToken.None);
            if (!removed.Success) return removed;
        }

        foreach (var (name, sha) in new[] { (task, taskSha), (GetAgentBranch(taskId, agentId, ProjectId), agentSha) })
        {
            var reference = $"refs/heads/{name}";
            var info = await _git.RunAsync(repo.Path, ["for-each-ref", "--format=%(objectname) %(worktreepath)", reference]);
            if (!info.Success) return info;
            if (info.Output.Trim() != sha) continue;
            var deleted = await _git.RunAsync(repo.Path, ["update-ref", "--no-deref", "-d", reference, sha]);
            if (!deleted.Success) return deleted;
        }
        return new(true, 0, "", "");
    }

    private static void TryRemoveEmptyDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path) && !Directory.EnumerateFileSystemEntries(path).Any())
            {
                Directory.Delete(path);
            }
        }
        catch (IOException)
        {
            // уборка best-effort
        }
    }
}
