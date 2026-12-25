using System.Text;
using System.Text.Json;
using Shoggoth.Core.Llm;

namespace Shoggoth.Core.Tools.Shell;

/// <summary>
/// Запуск shell-команд в worktree агента (порт QP ShellTool, DESIGN.md §18).
///
/// Режимы:
/// - sync (по умолчанию): таймаут → kill дерева + partial output; отмена → kill + rethrow;
/// - detach=true: фоновый процесс без пайпов, лог в data/agents/&lt;id&gt;/detach/,
///   переживает ход; выход отслеживает DetachedProcessManager → wake агента;
///   паттерн «start» (cmd-обёртка вышла сразу, потомок жив) — потомок находится
///   через WMI и трекается вместо умершей обёртки (порт QP FindLiveChildrenAsync);
/// - action=list: свои detach-процессы (pid, команда, лог).
///
/// «Опасные команды» (QP DangerousPatterns): осознанно БЕЗ confirm-диалога —
/// у агента нет UI-канала подтверждения mid-turn, а позиция v1: агент доверенный
/// (DESIGN.md §2, безопасность — «вишенка на торте»). Позиция зафиксирована здесь,
/// чтобы не потерялась.
/// </summary>
public sealed class ShellTool : ITool
{
    private readonly ToolLimitsOptions _limits;
    private readonly IShellService _shell;
    private readonly DetachedProcessManager _detached;

    public ShellTool(ToolLimitsOptions limits, IShellService shell, DetachedProcessManager detached)
    {
        _limits = limits;
        _shell = shell;
        _detached = detached;
    }

    /// <summary>Описание рендерится лениво ({{shell_timeout_policy}} →
    /// текущие значения настроек — ToolLimitTemplates).</summary>
    public ToolDefinition Definition => ToolLimitTemplates.Render(RawDefinition, _limits);

    private static readonly ToolDefinition RawDefinition = new()
    {
        Name = ToolNames.Shell,
        Description =
            "Run a shell command in the agent's working directory (cmd.exe /c by default; " +
            "interpreter=powershell passes the command via EncodedCommand, so quoting and " +
            "non-ASCII are safe). Returns exit code and output. With detach=true the command " +
            "runs as a background process (server, game): output goes to a log file, " +
            "the process survives the turn, and you are notified when it exits. " +
            "Set is_build=true for builds and test runs so the host can serialize them. " +
            "With action=list it lists the background processes you launched (pid, command, log).",
        ParametersJsonSchema =
            """{"type":"object","properties":{"command":{"type":"string","description":"Command to execute"},"timeout_seconds":{"type":"integer","description":"Timeout in seconds: {{shell_timeout_policy}}"},"interpreter":{"type":"string","enum":["cmd","powershell"],"description":"Interpreter: 'cmd' (default) or 'powershell'"},"success_exit_code":{"type":"integer","description":"Additional success exit code for a synchronous command (e.g. 1 for diff-like commands). Code 0 is always success."},"is_build":{"type":"boolean","description":"Mark a synchronous build or test run. Incompatible with detach=true."},"detach":{"type":"boolean","description":"Run as a background process (survives the turn; you are notified when it exits)"},"action":{"type":"string","enum":["run","list"],"description":"'run' (default) or 'list' (list your background processes)"}},"required":[]}""",
    };

    public async Task<string> ExecuteAsync(
        string argumentsJson,
        ToolContext context,
        CancellationToken cancellationToken = default)
    {
        using var document = ToolArguments.Parse(argumentsJson);
        var actionText = ToolArguments.GetString(document, "action");
        if (!TryParseAction(actionText, out ShellAction action))
        {
            return context.Fail($"Error: неизвестное действие «{actionText}» (допустимы: run, list)");
        }

        if (action == ShellAction.List)
        {
            return FormatList(context);
        }

        var command = ToolArguments.GetString(document, "command");
        if (string.IsNullOrWhiteSpace(command))
        {
            return context.Fail("Error: 'command' обязателен для action=run");
        }

        // #123: снимок корня на старте вызова — null-проверка, сверка перед
        // стартом и cwd команды идут от него (иначе корень может уехать между
        // проверкой и стартом: команда ушла бы в чужую папку или в null).
        var root = context.CaptureRoot();
        if (root is null)
        {
            return context.Fail("Error: у агента нет рабочей директории (назначь задачу)");
        }

        var interpreterText = ToolArguments.GetString(document, "interpreter");
        if (!ShellInterpreters.TryParse(interpreterText, out var interpreter))
        {
            return context.Fail($"Error: неизвестный интерпретатор «{interpreterText}» (допустимы: cmd, powershell)");
        }

        var detach = ToolArguments.GetBool(document, "detach");
        var isBuild = ToolArguments.GetBool(document, "is_build");
        if (detach && isBuild)
        {
            return context.Fail("Error: для is_build нужна синхронная команда, уберите detach=true");
        }

        var timeout = ResolveTimeoutSeconds(document, isBuild);

        // #123: корень уехал до старта — команду не запускаем, честный отказ.
        var mismatch = context.RootMismatch(root);
        if (mismatch is not null)
        {
            return context.Fail(mismatch);
        }

        return detach
            ? await RunDetachedAsync(context, root, command, interpreter, cancellationToken)
            : await RunSyncAsync(context, root, command, interpreter, timeout, isBuild,
                ToolArguments.TryGetInt(document, "success_exit_code", out var code) ? code : 0,
                cancellationToken);
    }

    /// <summary>
    /// Разрешение таймаута (-1 = «без таймаута»):
    /// - модель не передала timeout_seconds → дефолт из настроек как есть
    ///   (-1 = без таймаута; потолок MaxTimeoutSeconds — про явные запросы
    ///   модели, к дефолту оператора не применяется);
    /// - is_build=true без явного timeout → DefaultBuildTimeoutSeconds
    ///   (сборки/тесты идут минутами, 60с дефолта недостаточно);
    /// - явный timeout_seconds: потолок -1 → любое значение (-1 = без
    ///   таймаута, 0 → 1); потолок ≥ 0 → клампинг в [1..потолок] (W5-11:
    ///   модель не может запросить больше потолка).
    /// </summary>
    private int ResolveTimeoutSeconds(JsonDocument document, bool isBuild = false)
    {
        var max = _limits.Shell.MaxTimeoutSeconds;
        if (!ToolArguments.TryGetInt(document, "timeout_seconds", out var requested))
        {
            return isBuild
                ? _limits.Shell.DefaultBuildTimeoutSeconds
                : _limits.Shell.DefaultTimeoutSeconds;
        }

        if (max < 0)
        {
            return requested < 0 ? -1 : Math.Max(requested, 1);
        }

        // Math.Max(max, 1): max=0 до сюда не должен доходить (Sanitize/UI
        // отсекают), но кламп с min > max бросил бы исключение.
        return Math.Clamp(requested, 1, Math.Max(max, 1));
    }

    private async Task<string> RunSyncAsync(
        ToolContext context, string workDir, string command, ShellInterpreter interpreter, int timeout,
        bool isBuild, int successExitCode, CancellationToken cancellationToken)
    {
        // Живая консоль (TOOL_VISIBILITY волна 3): ReportOutput привязан
        // AgentLoop'ом к callId вызова — стримим вывод в UI по мере чтения.
        ShellRunResult? result = null;
        try
        {
            result = await _shell.RunAsync(
                workDir, command, interpreter, timeout, cancellationToken,
                context.ReportOutput, isBuild);
        }
        finally
        {
            if (isBuild) context.WorkerChecks?.RecordBuild(result, successExitCode);
        }

        if (result.TimedOut)
        {
            var partial = (result.PartialOutput ?? string.Empty).Trim();
            return context.Fail("Error: таймаут " + timeout + "s — процесс убит" +
                   (partial.Length > 0 ? "\n--- partial output ---\n" + partial : string.Empty), ToolFailure.Timeout);
        }

        var output = result.Combined.Trim();
        var header = $"exit code: {result.ExitCode}";
        var message = output.Length == 0 ? header : header + "\n" + output;
        return result.ExitCode == 0 || result.ExitCode == successExitCode
            ? message
            : context.Fail(message, ToolFailure.ExitCode);
    }

    private async Task<string> RunDetachedAsync(
        ToolContext context, string workDir, string command, ShellInterpreter interpreter,
        CancellationToken cancellationToken)
    {
        if (context.ResolveAgentPath is null)
        {
            return context.Fail("Error: detach-режим требует каталог данных агента (недоступен в этом контексте)");
        }

        var logPath = context.ResolveAgentPath(
            $"detach/detach_{DateTime.UtcNow:yyyyMMdd-HHmmss}_{Guid.NewGuid().ToString("N")[..8]}.log");

        System.Diagnostics.Process process;
        try
        {
            (process, logPath) = await _shell.StartDetachedAsync(
                workDir, command, interpreter, logPath, cancellationToken);
        }
        catch (Exception ex)
        {
            return context.Fail($"Error: не удалось запустить detach-процесс: {ex.Message}");
        }

        // pid фиксируем ДО трекинга: объект Process может быть диспознут поллингом
        // хоста (Forget/PollExits) — после диспоза доступ к .Id/.HasExited бросает.
        var pid = process.Id;
        _detached.Track(context.AgentId, pid, command, logPath, process);

        // Короткий поллинг (CrashProbe): поймать мгновенный краш (опечатка в
        // пути и т.п.) — раньше фиксированная пауза (урок QP). Диспоз поллингом
        // хоста (гонка) считаем «процесс мёртв».
        var deadline = DateTime.UtcNow + CrashProbe.Window;
        var exited = false;
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                if (process.HasExited)
                {
                    exited = true;
                    break;
                }
            }
            catch (InvalidOperationException)
            {
                exited = true;
                break;
            }

            await Task.Delay(CrashProbe.PollInterval, cancellationToken);
        }

        if (exited)
        {
            var exitCode = SafeExitCode(process);

            // Обёртка мертва — снимаем с трекинга (тулз уже отчитался), иначе
            // поллинг хоста пришлёт лишнее «процесс завершился» поверх ответа.
            _detached.Forget(context.AgentId, pid, exitCode);

            // Паттерн «start»: cmd умер, но породил живого потомка (порт QP
            // DetachManager.FindLiveChildrenAsync) — находим и трекать его, иначе
            // процесс живёт неучтённым и агент не узнает о его завершении.
            var children = await _shell.FindLiveChildrenAsync(pid, cancellationToken);
            foreach (var child in children)
            {
                _detached.Track(context.AgentId, child.Pid, command, logPath);
            }

            if (children.Count > 0)
            {
                var names = string.Join(", ", children.Select(c => $"{c.Name} (pid {c.Pid})"));
                return $"detached: shell завершился (код {exitCode}), но породил {names} — " +
                       $"трекаю их, о завершении придёт уведомление. Лог: {logPath}";
            }

            var tail = ReadLogTail(logPath, 10);
            return $"detached: процесс завершился сразу (код {exitCode}). Лог: {logPath}{tail}";
        }

        return $"detached: запущен (pid {pid}). Лог: {logPath}\n" +
               "Процесс переживает ход; о завершении придёт уведомление. " +
               "Список своих фоновых процессов: shell action=list.";
    }

    private string FormatList(ToolContext context)
    {
        var processes = _detached.List(context.AgentId);
        if (processes.Count == 0)
        {
            return "Фоновых процессов нет.";
        }

        var sb = new StringBuilder("Фоновые процессы:");
        foreach (var p in processes)
        {
            sb.Append("\n- pid ").Append(p.Pid)
              .Append(" [").Append(p.StartedAt.ToString("yyyy-MM-dd HH:mm:ss")).Append("] ")
              .Append(p.Command)
              .Append("\n  лог: ").Append(p.LogPath);
        }

        return sb.ToString();
    }

    private static string ReadLogTail(string logPath, int lines)
    {
        try
        {
            if (!File.Exists(logPath))
            {
                return string.Empty;
            }

            var tail = File.ReadLines(logPath).TakeLast(lines).ToList();
            return tail.Count == 0
                ? string.Empty
                : "\n--- хвост лога ---\n" + string.Join("\n", tail);
        }
        catch (IOException)
        {
            return string.Empty;
        }
    }

    private static int SafeExitCode(System.Diagnostics.Process process)
    {
        try
        {
            return process.ExitCode;
        }
        catch (Exception)
        {
            return -1;
        }
    }

    /// <summary>Действие тулзы (wire: "run" | "list", enum в JSON-схеме).</summary>
    private enum ShellAction
    {
        Run,
        List,
    }

    /// <summary>Разбор действия: пусто/«run» — Run; «list» — List; иначе false.</summary>
    private static bool TryParseAction(string? text, out ShellAction action)
    {
        action = ShellAction.Run;
        if (string.IsNullOrWhiteSpace(text)
            || string.Equals(text.Trim(), "run", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (string.Equals(text.Trim(), "list", StringComparison.OrdinalIgnoreCase))
        {
            action = ShellAction.List;
            return true;
        }

        return false;
    }
}
