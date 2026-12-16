using System.Diagnostics;
using System.Globalization;
using Shoggoth.Core.Git;

namespace Shoggoth.Infrastructure.Git;

/// <summary>
/// Git через CLI (без библиотечных зависимостей, DESIGN.md §9.4). ArgumentList —
/// инъекция аргументов невозможна (урок QP). Timeout → kill всего дерева процессов
/// + partial output («сколько успело» — ценная диагностика, §16.6).
///
/// D-7 (волна 4): чтение пайпов ограничено grace-дедлайном (раньше был дубликат
/// ProcessRunner с тем же дефектом — вечное ожидание пайпов, которые держит потомок).
/// </summary>
public sealed class GitService : IGitService
{
    private readonly TimeSpan _pipeReadGrace;

    public GitService(TimeSpan? pipeReadGrace = null)
    {
        _pipeReadGrace = pipeReadGrace ?? ProcessSupport.DefaultPipeReadGrace;
    }

    public Task<GitResult> RunAsync(
        string workDir,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken = default,
        int timeoutSeconds = 60) =>
        RunCoreAsync(workDir, arguments, null, cancellationToken, timeoutSeconds);

    public Task<GitResult> RunWithInputAsync(string workDir, IReadOnlyList<string> arguments, string input,
        CancellationToken cancellationToken = default) =>
        RunCoreAsync(workDir, arguments, input, cancellationToken, 60);

    private async Task<GitResult> RunCoreAsync(string workDir, IReadOnlyList<string> arguments,
        string? input, CancellationToken cancellationToken, int timeoutSeconds)
    {
        var startInfo = new ProcessStartInfo("git")
        {
            WorkingDirectory = workDir,
            RedirectStandardInput = input is not null,
            StandardInputEncoding = input is null ? null : new System.Text.UTF8Encoding(false),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            // Git for Windows отдаёт пути (-z) в UTF-8 даже при OEM-кодировке консоли.
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = new Process { StartInfo = startInfo };
        try
        {
            process.Start();
        }
        catch (Exception ex)
        {
            return new GitResult(false, -1, "", $"Не удалось запустить git: {ex.Message}");
        }

        // W5-4: чтение с капом (ReadToEndAsync без капа — OOM хоста на гигантском выводе).
        var stdoutTask = ProcessSupport.ReadCappedAsync(process.StandardOutput);
        var stderrTask = ProcessSupport.ReadCappedAsync(process.StandardError);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));

        try
        {
            if (input is not null)
            {
                await process.StandardInput.WriteAsync(input.AsMemory(), timeoutCts.Token);
                await process.StandardInput.FlushAsync(timeoutCts.Token);
                process.StandardInput.Close();
            }
            await process.WaitForExitAsync(timeoutCts.Token);
        }
        catch (IOException ex) when (input is not null)
        {
            ProcessSupport.KillTree(process);
            var (stdout, _) = await ProcessSupport.SafeAsync(stdoutTask);
            var (stderr, _) = await ProcessSupport.SafeAsync(stderrTask);
            return new(false, -1, stdout, $"Не удалось передать данные Git. {ex.Message}\n{stderr}");
        }
        catch (OperationCanceledException)
        {
            ProcessSupport.KillTree(process);

            var (stdout, _) = await ProcessSupport.SafeAsync(stdoutTask);
            var (stderr, _) = await ProcessSupport.SafeAsync(stderrTask);

            // D-7: внешняя отмена — не таймаут.
            var note = cancellationToken.IsCancellationRequested
                ? "Процесс отменён вызывающей стороной (git)"
                : $"Таймаут {timeoutSeconds}s — процесс убит";
            return new GitResult(
                false,
                -1,
                stdout,
                string.IsNullOrWhiteSpace(stderr) ? note : stderr + "\n" + note);
        }

        // D-7: пайпы читаем с grace-дедлайном.
        var (output, error, pipesStuck, truncated) = await ProcessSupport.ReadOutputAfterExitAsync(
            stdoutTask, stderrTask, process, _pipeReadGrace);
        if (pipesStuck)
        {
            var note = $"Вывод не дочитан за {_pipeReadGrace.TotalSeconds:F0}s — " +
                       "дерево процессов убито (потомок держал пайпы)";
            error = string.IsNullOrWhiteSpace(error) ? note : error + "\n" + note;
        }

        if (truncated)
        {
            output += $"\n[вывод обрезан: превышен лимит {ProcessSupport.DefaultMaxOutputChars / 1024 / 1024} МБ символов]";
        }

        return new GitResult(process.ExitCode == 0, process.ExitCode, output, error);
    }

    public Task<GitResult> StatusAsync(string workDir, CancellationToken cancellationToken = default) =>
        RunAsync(workDir, ["status"], cancellationToken);

    public Task<GitResult> DiffAsync(string workDir, string? target = null, CancellationToken cancellationToken = default)
    {
        // Цель — ревизия; значение с '-' git принял бы за опцию (option injection).
        if (StartsWithDash(target))
        {
            return Task.FromResult(new GitResult(
                false, -1, "", "Цель diff не может начинаться с '-'"));
        }

        return RunAsync(workDir, target is null ? ["diff"] : ["diff", target], cancellationToken);
    }

    public Task<GitResult> LogAsync(string workDir, int count = 10, CancellationToken cancellationToken = default) =>
        RunAsync(workDir, ["log", "--oneline", "-n", count.ToString(CultureInfo.InvariantCulture)], cancellationToken);

    public async Task<GitResult> CommitAsync(
        string workDir,
        string message,
        IReadOnlyList<string>? paths = null,
        CancellationToken cancellationToken = default)
    {
        // '--' отделяет пути от опций: файл с именем '-foo' не станет флагом.
        var add = paths is null or { Count: 0 }
            ? await RunAsync(workDir, ["add", "-A"], cancellationToken)
            : await RunAsync(workDir, ["add", "--", .. paths], cancellationToken);
        if (!add.Success)
        {
            return add;
        }

        return await RunAsync(workDir, ["commit", "-m", message], cancellationToken);
    }

    public Task<GitResult> BranchAsync(string workDir, string name, CancellationToken cancellationToken = default) =>
        StartsWithDash(name)
            ? Task.FromResult(new GitResult(false, -1, "", "Имя ветки не может начинаться с '-'"))
            : RunAsync(workDir, ["branch", name], cancellationToken);

    public Task<GitResult> MergeAsync(string workDir, string branch, CancellationToken cancellationToken = default) =>
        StartsWithDash(branch)
            ? Task.FromResult(new GitResult(false, -1, "", "Имя ветки не может начинаться с '-'"))
            : RunAsync(workDir, ["merge", branch, "--no-edit"], cancellationToken);

    public Task<GitResult> WorktreeAddAsync(
        string repoPath,
        string worktreePath,
        string branch,
        CancellationToken cancellationToken = default) =>
        RunAsync(repoPath, ["worktree", "add", worktreePath, branch], cancellationToken);

    public Task<GitResult> WorktreeRemoveAsync(
        string repoPath,
        string worktreePath,
        CancellationToken cancellationToken = default) =>
        RunAsync(repoPath, ["worktree", "remove", worktreePath, "--force"], cancellationToken);

    public async Task<bool> BranchExistsAsync(
        string repoPath,
        string branch,
        CancellationToken cancellationToken = default)
    {
        var result = await RunAsync(
            repoPath,
            ["show-ref", "--verify", "--quiet", $"refs/heads/{branch}"],
            cancellationToken);
        return result.ExitCode == 0;
    }

    private static bool StartsWithDash(string? value) =>
        value is { Length: > 0 } && value[0] == '-';
}
