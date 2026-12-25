using Shoggoth.Core.Tools.Shell;

namespace Shoggoth.Core.Tools;

/// <summary>
/// Наблюдения за один ход Worker. Инструменты в AgentLoop исполняются последовательно.
/// Считаем вызовы, а не состояние файлов на конец хода. Повтор не стирает сбой.
/// </summary>
internal sealed class WorkerTurnChecks
{
    private readonly Counts _buildCommands = new();
    private int? _lastFailureExitCode;
    private readonly Counts _files = new();
    private readonly Counts _solutions = new();

    public void RecordBuild(ShellRunResult? result, int successExitCode)
    {
        // is_build задаёт модель. Даже нулевой код не доказывает запуск тестов.
        // Дополнительный код успеха тоже задан моделью, поэтому он неоднозначен.
        if (result is null || result.TimedOut || result.ExitCode == -1)
            _buildCommands.Unknown++;
        else if (result.ExitCode == 0)
            _buildCommands.Passed++;
        else if (result.ExitCode == successExitCode)
            _buildCommands.Unknown++;
        else
        {
            _buildCommands.Failed++;
            _lastFailureExitCode = result.ExitCode;
        }
    }

    public void RecordDiagnostics(bool singleFile, bool hasErrors, bool complete)
    {
        var counts = singleFile ? _files : _solutions;
        if (hasErrors)
            counts.Failed++;
        else if (complete)
            counts.Passed++;
        else
            counts.Unknown++;
    }

    public string Summary()
    {
        var groups = new List<string>(3);
        _buildCommands.AppendTo(groups, "shell(is_build)", "exit=0", _lastFailureExitCode);
        _files.AppendTo(groups, "Roslyn (файл)", "PASS");
        _solutions.AppendTo(groups, "Roslyn (решение)", "PASS");
        var facts = groups.Count == 0
            ? "UNKNOWN — нет данных shell(is_build) и roslyn_diagnostics"
            : string.Join(" / ", groups);
        return $"[Harness · вызовы за ход] {facts}. При расхождении приоритет у фактов Harness. " +
            "Сверь критерии задачи. Без независимых данных считай заявление Worker неподтверждённым (UNKNOWN).";
    }

    private sealed class Counts
    {
        public int Passed;
        public int Failed;
        public int Unknown;

        public void AppendTo(List<string> groups, string name, string success, int? lastFailureExitCode = null)
        {
            if (Passed == 0 && Failed == 0 && Unknown == 0) return;

            var results = new List<string>(3);
            if (Passed > 0) results.Add($"{success} ×{Passed}");
            if (Failed > 0)
            {
                var detail = lastFailureExitCode is int code ? $" (последний сбой exit={code})" : "";
                results.Add($"FAIL ×{Failed}{detail}");
            }
            if (Unknown > 0) results.Add($"UNKNOWN ×{Unknown}");
            groups.Add($"{name} {string.Join(", ", results)}");
        }
    }
}
