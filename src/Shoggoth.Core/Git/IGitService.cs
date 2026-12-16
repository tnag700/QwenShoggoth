namespace Shoggoth.Core.Git;

/// <summary>Результат команды git (CLI-обёртка, DESIGN.md §9.4).</summary>
public sealed record GitResult(bool Success, int ExitCode, string Output, string Error)
{
    /// <summary>stdout + stderr — для вывода тулзам/модели.</summary>
    public string Combined => string.IsNullOrWhiteSpace(Error) ? Output : Output + "\n" + Error;
}

/// <summary>
/// Git-сервис (DESIGN.md §9.4): обёртка над git CLI. Реализация — Infrastructure;
/// домен и тулзы знают только этот интерфейс.
/// </summary>
public interface IGitService
{
    /// <summary>Произвольная команда в директории workDir. Timeout → kill дерева + partial output.</summary>
    Task<GitResult> RunAsync(
        string workDir,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken = default,
        int timeoutSeconds = 60);

    /// <summary>Передача данных Git через stdin в UTF-8 без BOM, включая NUL-разделители.</summary>
    Task<GitResult> RunWithInputAsync(string workDir, IReadOnlyList<string> arguments, string input,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(new GitResult(false, -1, "", "Этот Git-сервис не поддерживает stdin."));

    Task<GitResult> StatusAsync(string workDir, CancellationToken cancellationToken = default);

    Task<GitResult> DiffAsync(string workDir, string? target = null, CancellationToken cancellationToken = default);

    Task<GitResult> LogAsync(string workDir, int count = 10, CancellationToken cancellationToken = default);

    /// <summary>add (paths или -A) + commit -m message.</summary>
    Task<GitResult> CommitAsync(
        string workDir,
        string message,
        IReadOnlyList<string>? paths = null,
        CancellationToken cancellationToken = default);

    Task<GitResult> BranchAsync(string workDir, string name, CancellationToken cancellationToken = default);

    Task<GitResult> MergeAsync(string workDir, string branch, CancellationToken cancellationToken = default);

    Task<GitResult> WorktreeAddAsync(
        string repoPath,
        string worktreePath,
        string branch,
        CancellationToken cancellationToken = default);

    Task<GitResult> WorktreeRemoveAsync(
        string repoPath,
        string worktreePath,
        CancellationToken cancellationToken = default);

    Task<bool> BranchExistsAsync(string repoPath, string branch, CancellationToken cancellationToken = default);
}
