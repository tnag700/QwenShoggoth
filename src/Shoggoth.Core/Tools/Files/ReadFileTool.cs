using System.Text;
using Shoggoth.Core.Llm;

namespace Shoggoth.Core.Tools.Files;

/// <summary>
/// Чтение файла с защитой контекста (порт QP ReadFileTool, лимиты — ToolLimitsOptions):
/// нумерованные строки, капы строки/вывода, отказ читать большой файл целиком без
/// offset/limit, подсказка продолжения при обрезке. Бинарники отсекаются (NUL в первых
/// 8 КБ) — мусор в контексте дороже отказа.
///
/// Исключение из автокаппинга AgentLoop: вывод тулзы — сам файл проекта, копия в
/// attachment бессмысленна (урок QP: «безопасное чтение» уводило копию в артефакты).
/// </summary>
public sealed class ReadFileTool : ITool
{
    private readonly ToolLimitsOptions _limits;

    public ReadFileTool(ToolLimitsOptions limits) => _limits = limits;

    /// <summary>Описание рендерится лениво ({{read_file_whole_policy}} /
    /// {{read_file_line_policy}} → текущие значения настроек — ToolLimitTemplates).</summary>
    public ToolDefinition Definition => ToolLimitTemplates.Render(RawDefinition, _limits);

    private static readonly ToolDefinition RawDefinition = new()
    {
        Name = ToolNames.ReadFile,
        Description =
            "Read a text file (path relative to the agent's working directory, or absolute). " +
            "Returns numbered lines. {{read_file_whole_policy}}. Pass offset/limit to read " +
            "exactly what you need (e.g. offset=1 limit=200). {{read_file_line_policy}}; when " +
            "truncated, the reply says which line to continue from. Binary files are refused. " +
            "Use when you already know the file; to search file contents use grep.",
        ParametersJsonSchema =
            """{"type":"object","properties":{"path":{"type":"string","description":"File path (relative to the agent's working directory, or absolute)"},"offset":{"type":"integer","description":"First line to read (1-based)"},"limit":{"type":"integer","description":"Maximum number of lines to read"}},"required":["path"]}""",
    };

    public async Task<string> ExecuteAsync(
        string argumentsJson,
        ToolContext context,
        CancellationToken cancellationToken = default)
    {
        using var document = ToolArguments.Parse(argumentsJson);
        var path = ToolArguments.GetString(document, "path");
        var (fullPath, error) = ToolPaths.Resolve(context, path);
        if (fullPath is null)
        {
            return context.Fail(error!);
        }

        var limits = _limits.ReadFile;
        if (!File.Exists(fullPath))
        {
            return context.Fail($"Error: файл не найден: {ToolPaths.Display(context, fullPath)}");
        }

        var size = new FileInfo(fullPath).Length;
        if (size > limits.MaxFileBytes)
        {
            return context.Fail($"Error: файл слишком большой ({size / 1024 / 1024} МБ > лимита " +
                   $"{limits.MaxFileBytes / 1024 / 1024} МБ). Режь через shell " +
                   "(Get-Content -TotalCount / -Tail), целиком не читаем.");
        }

        var offset = ToolArguments.GetInt(document, "offset", 0);
        var limit = ToolArguments.GetInt(document, "limit", 0);
        var hasRange = offset > 0 || limit > 0;

        // MaxWholeFileBytes < 0 — файл читается целиком при любом размере.
        if (limits.MaxWholeFileBytes >= 0 && !hasRange && size > limits.MaxWholeFileBytes)
        {
            return context.Fail(TooLargeToReadWhole(context, fullPath, size, limits));
        }

        string[] lines;
        try
        {
            await using var stream = File.OpenRead(fullPath);
            var head = new byte[Math.Min(8192, stream.Length)];
            var read = await stream.ReadAsync(head, cancellationToken);
            if (head.AsSpan(0, read).IndexOf((byte)0) >= 0)
            {
                return context.Fail("Error: бинарный файл — не читаем как текст.");
            }

            lines = await File.ReadAllLinesAsync(fullPath, cancellationToken);
        }
        catch (IOException ex)
        {
            return context.Fail($"Error: не удалось прочитать файл: {ex.Message}");
        }

        if (lines.Length == 0)
        {
            return $"{ToolPaths.Display(context, fullPath)} — пустой файл (0 строк)";
        }

        var start = Math.Max(hasRange ? offset : 1, 1);
        if (start > lines.Length)
        {
            return context.Fail($"{ToolPaths.Display(context, fullPath)} — offset {start} за концом файла " +
                   $"({lines.Length} строк); читать нечего.");
        }

        // DefaultLimit < 0 — читать все строки до конца файла (кап выключен).
        var requested = limit > 0 ? limit : limits.DefaultLimit;
        var end = requested < 0
            ? lines.Length
            : Math.Min(start + Math.Max(requested, 1) - 1, lines.Length);

        var builder = new StringBuilder();
        builder.Append(ToolPaths.Display(context, fullPath))
            .Append(" — строки ").Append(start).Append('-').Append(end)
            .Append(" из ").Append(lines.Length).Append('\n');

        var truncated = false;
        var nextOffset = 0;
        for (var i = start - 1; i < end; i++)
        {
            var line = lines[i];
            // MaxLineChars/MaxOutputChars < 0 — капы выключены (-1 = без лимита).
            var rendered = limits.MaxLineChars >= 0 && line.Length > limits.MaxLineChars
                ? line[..limits.MaxLineChars] + $"… [+{line.Length - limits.MaxLineChars} симв.]"
                : line;
            if (limits.MaxOutputChars >= 0
                && i > start - 1 && builder.Length + rendered.Length > limits.MaxOutputChars)
            {
                truncated = true;
                nextOffset = i + 1;
                break;
            }

            builder.Append(i + 1).Append(": ").Append(rendered).Append('\n');
        }

        if (truncated)
        {
            builder.Append("… (лимит вывода — перечитай с offset=").Append(nextOffset).Append(")");
        }

        return builder.ToString();
    }

    private static string TooLargeToReadWhole(
        ToolContext context, string fullPath, long size, ReadFileLimits limits)
    {
        var lines = 0;
        try
        {
            foreach (var _ in File.ReadLines(fullPath))
            {
                lines++;
            }
        }
        catch (IOException)
        {
            // Не удалось посчитать строки — не критично, ответ ниже без них.
        }

        var tail = limits.DefaultLimit > 0 && lines > limits.DefaultLimit
            ? $", offset={lines - limits.DefaultLimit + 1} limit={limits.DefaultLimit} для хвоста"
            : string.Empty;
        // Пример limit — положительный: DefaultLimit=-1 (кап выключен) — значение
        // НАСТРОЙКИ, не параметр модели. limit=-1 диапазоном не считается
        // (hasRange: limit > 0) — модель получила бы тот же совет повторно.
        var exampleLimit = limits.DefaultLimit > 0 ? limits.DefaultLimit : 200;
        return $"{ToolPaths.Display(context, fullPath)} — {size / 1024} КБ, {lines} строк: " +
               "слишком большой, чтобы читать целиком. Ничего не прочитано — укажи offset/limit " +
               $"(например offset=1 limit={exampleLimit} для начала{tail}).";
    }
}
