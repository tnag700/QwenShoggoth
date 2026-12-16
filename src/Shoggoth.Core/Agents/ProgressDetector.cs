using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Shoggoth.Core.Tools;

namespace Shoggoth.Core.Agents;

/// <summary>Один экземпляр на ход. После срабатывания требуется явный Reset.</summary>
public sealed class ProgressDetector
{
    private const int RepeatWindow = 8, TinyReads = 12;
    private readonly record struct Range(string PathHash, int Start, int Limit)
    {
        public int DirectionTo(Range next)
        {
            if (next.PathHash != PathHash || next.Limit is < 1 or > 10) return 0;
            int delta = next.Start - Start;
            return delta > Limit || -delta > next.Limit ? 0 : Math.Sign(delta);
        }
    }

    private readonly record struct Request(string Name, string Input, Range? Read);
    private readonly record struct Sample(Request Request, string Output, bool Failed);

    private readonly List<Sample> _history = new(TinyReads);
    private readonly HashSet<string> _snapshots = new(StringComparer.OrdinalIgnoreCase);
    private string? _failure;
    private string? _reason;

    public void Reset()
    {
        _history.Clear();
        _snapshots.Clear();
        _failure = _reason = null;
    }

    public string? Observe(string name, string argumentsJson, string result, bool failed)
    {
        if (_reason != null) return _reason;
        name = name.ToLowerInvariant(); // Имена инструментов в реестре нечувствительны к регистру.
        if (name == "check_build" && RepeatedCrash(result, failed))
            return _reason = "Три разные сборки завершились одинаковым сбоем запуска.";

        // Правка меняет контекст чтения, но её полезность подтверждает следующая сборка.
        if (!failed && name is ToolNames.EditFile or ToolNames.WriteFile or ToolNames.SpawnAgent
            or ToolNames.AssignTask or ToolNames.MoveTask or ToolNames.CreateTask)
        {
            _history.Clear();
            return null;
        }

        if (_history.Count == TinyReads) _history.RemoveAt(0);
        _history.Add(Describe(name, argumentsJson, result, failed));
        if (IsRepetition())
            return _reason = failed ? "Одна и та же ошибка инструмента повторилась трижды."
                : "Один и тот же запрос трижды дал неизменный результат.";
        if (IsTinyWalk())
            return _reason = "Двенадцать чтений соседних фрагментов одного файла по 1–10 строк. Читай блоками или используй поиск.";
        return null;
    }

    // Если проверка уже давала тот же вывод, она не добавила наблюдений.
    internal bool AlreadyObserved(string name, string output)
    {
        string digest = Hash(output);
        return _history.Any(s => !s.Failed && s.Request.Name == name && s.Output == digest);
    }

    private static Sample Describe(string name, string arguments, string result, bool failed)
    {
        if (!failed && name is not (ToolNames.ReadFile or ToolNames.Grep or "check_build" or
            ToolNames.ListTasks or ToolNames.TaskHistory or ToolNames.ListAgents))
            return default; // Продвигаем окно без обработки произвольного вывода, например shell.
        var read = name == ToolNames.ReadFile && !failed ? ParseRange(arguments) : null;
        // Не хранить исходники, диагностику и аргументы. Имя нового воркера
        // не влияет на причину отказа в назначении.
        var input = name is ToolNames.SpawnAgent or ToolNames.AssignTask or "check_build" || read != null
            ? "" : Hash(arguments);
        return new(new Request(name, input, read), Hash(result), failed);
    }

    private bool IsRepetition()
    {
        var last = _history[^1];
        if (last == default) return false;
        int count = 1;
        for (int i = _history.Count - 2; i >= Math.Max(0, _history.Count - RepeatWindow); i--)
        {
            var previous = _history[i];
            if (previous.Request != last.Request) continue;
            if (previous.Output != last.Output || previous.Failed != last.Failed) break;
            if (++count == 3) return true;
        }
        return false;
    }

    private bool IsTinyWalk()
    {
        if (_history.Count < TinyReads || _history[0].Request.Read is not { Limit: >= 1 and <= 10 } prior) return false;
        int direction = 0;
        for (int i = 1; i < _history.Count; i++)
        {
            if (_history[i].Request.Read is not { } next) return false;
            int step = prior.DirectionTo(next);
            if (step == 0 || (direction != 0 && step != direction)) return false;
            direction = step;
            prior = next;
        }
        return true;
    }

    private static Range? ParseRange(string arguments)
    {
        try
        {
            using var doc = ToolArguments.Parse(arguments);
            var path = ToolArguments.GetString(doc, "path");
            if (string.IsNullOrWhiteSpace(path)) return null;
            return new(Hash(path), Math.Max(1, ToolArguments.GetInt(doc, "offset")), ToolArguments.GetInt(doc, "limit"));
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { return null; }
    }

    private bool RepeatedCrash(string result, bool failed)
    {
        // Формат ProjectBuildMonitor.Describe. Для этой проверки исключаем
        // только SHA-256 исходников. Смена этапа или кода ошибки прерывает серию.
        var match = Regex.Match(result, @"\A(?:Error: )?Проверка запуска провалена \[([0-9a-fA-F]{12})\]\. ");
        if (!failed || !match.Success)
        {
            _failure = null;
            _snapshots.Clear();
            return false;
        }
        var signature = Hash(result.AsSpan(match.Length));
        if (_failure != signature) _snapshots.Clear();
        _failure = signature;
        _snapshots.Add(match.Groups[1].Value);
        return _snapshots.Count >= 3;
    }

    private static string Hash(ReadOnlySpan<char> text) =>
        Convert.ToHexString(SHA256.HashData(MemoryMarshal.AsBytes(text)));
}
