using System.Text;
using System.Text.RegularExpressions;
using Shoggoth.Core.Llm;

namespace Shoggoth.Core.Tools.Files;

/// <summary>
/// Поиск по содержимому (порт QP GrepTool): regex + include-фильтр (glob),
/// капы превью (совпадения/вывод/длина строки), ReDoS-таймаут, skip-директории.
/// При обрезке полный список совпадений сохраняется артефактом (attachment),
/// если контекст его поддерживает, — данные не теряются, контекст не взрывается.
/// </summary>
public sealed class GrepTool : ITool
{
    private readonly ToolLimitsOptions _limits;

    public GrepTool(ToolLimitsOptions limits) => _limits = limits;

    /// <summary>Описание рендерится лениво ({{grep_preview_policy}} →
    /// текущие значения настроек — ToolLimitTemplates).</summary>
    public ToolDefinition Definition => ToolLimitTemplates.Render(RawDefinition, _limits);

    private static readonly ToolDefinition RawDefinition = new()
    {
        Name = ToolNames.Grep,
        Description =
            "Search file contents with a regex in the agent's working directory. Returns matching " +
            "lines as path:line: text. include is a glob filter for files (*.cs, src/**/*.cs). " +
            "{{grep_preview_policy}}. Searches contents only - there is no filename search, " +
            "use shell for that.",
        ParametersJsonSchema =
            """{"type":"object","properties":{"pattern":{"type":"string","description":"Regex pattern to search for"},"include":{"type":"string","description":"Glob filter for files, e.g. *.cs or src/**/*.cs"}},"required":["pattern"]}""",
    };

    public async Task<string> ExecuteAsync(
        string argumentsJson,
        ToolContext context,
        CancellationToken cancellationToken = default)
    {
        using var document = ToolArguments.Parse(argumentsJson);
        var pattern = ToolArguments.GetString(document, "pattern");
        var include = ToolArguments.GetString(document, "include");
        if (string.IsNullOrWhiteSpace(pattern))
        {
            return context.Fail("Error: обязателен pattern");
        }

        if (context.WorkDir is null)
        {
            return context.Fail(ToolPaths.NoWorkDir);
        }

        var limits = _limits.Grep;
        Regex regex;
        try
        {
            regex = new Regex(pattern, RegexOptions.Compiled, TimeSpan.FromSeconds(limits.MatchTimeoutSeconds));
        }
        catch (ArgumentException ex)
        {
            return context.Fail($"Error: невалидный regex: {ex.Message}");
        }

        var builder = new StringBuilder();
        var fullResults = new StringBuilder();
        var fullTruncated = false;
        var matchCount = 0;
        var previewCount = 0;
        var truncated = false;

        foreach (var path in ProjectFiles.Enumerate(context.WorkDir, include))
        {
            cancellationToken.ThrowIfCancellationRequested();

            FileInfo info;
            try
            {
                info = new FileInfo(path);
            }
            catch (IOException)
            {
                continue;
            }

            if (info.Length > limits.MaxFileBytes)
            {
                continue;
            }

            string[] lines;
            try
            {
                lines = await File.ReadAllLinesAsync(path, cancellationToken);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            // Бинарники не сканируем (W5-5): мусор в выдаче и артефакте — та же
            // причина, что и отказ read_file читать бинарники как текст.
            if (IsBinary(lines))
            {
                continue;
            }

            for (var i = 0; i < lines.Length; i++)
            {
                if ((i & 255) == 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }

                if (!regex.IsMatch(lines[i]))
                {
                    continue;
                }

                matchCount++;
                var relative = ToolPaths.Display(context, path);

                // Полный список — в артефакт, но с капом памяти (W5-5): паттерн
                // вида «e» по большому дереву — это сотни МБ в StringBuilder.
                if (!fullTruncated)
                {
                    if (fullResults.Length + relative.Length + lines[i].Length + 8 <= MaxFullResultsChars)
                    {
                        fullResults.Append(relative).Append(':').Append(i + 1).Append(": ")
                            .Append(lines[i].Trim()).Append('\n');
                    }
                    else
                    {
                        fullTruncated = true;
                    }
                }

                // -1 = соответствующий кап выключен (все совпадения / неограниченный вывод).
                if ((limits.MaxMatches < 0 || previewCount < limits.MaxMatches)
                    && (limits.MaxOutputChars < 0 || builder.Length < limits.MaxOutputChars))
                {
                    previewCount++;
                    if (builder.Length > 0)
                    {
                        builder.Append('\n');
                    }

                    builder.Append(relative).Append(':').Append(i + 1).Append(": ")
                        .Append(TrimLine(lines[i], limits.MaxLineChars));
                }
                else
                {
                    truncated = true;
                }
            }
        }

        if (matchCount == 0)
        {
            return "no matches";
        }

        if (!truncated)
        {
            return builder.ToString();
        }

        // Обрезка: полный список — артефактом, в контекст только превью + подсказка.
        if (context.SaveAttachment is { } save)
        {
            try
            {
                var attachmentPath = save(fullResults.ToString());
                builder.Append("\n… (показано ").Append(previewCount).Append(" из ").Append(matchCount);
                if (fullTruncated)
                {
                    builder.Append("; список совпадений в артефакте обрезан — сузь паттерн или include");
                }

                builder.Append(" — полный список: ").Append(attachmentPath).Append(')');
                return builder.ToString();
            }
            catch (Exception ex)
            {
                // Артефакт не сохранён — честно говорим, что хвост потерян.
                builder.Append("\n… (показано ").Append(previewCount).Append(" из ").Append(matchCount)
                    .Append($"; полный список не сохранён: {ex.Message}; сузь паттерн или добавь include)");
                return builder.ToString();
            }
        }

        builder.Append("\n… (показано ").Append(previewCount).Append(" из ").Append(matchCount)
            .Append("; сузь паттерн или добавь include)");
        return builder.ToString();
    }

    /// <summary>
    /// Кап полного списка совпадений для артефакта (W5-5). Превью в контекст
    /// каппится отдельно (MaxMatches/MaxOutputChars); этот кап — про память.
    /// </summary>
    internal const int MaxFullResultsChars = 4 * 1024 * 1024;

    private static bool IsBinary(string[] lines)
    {
        // NUL в первых строках — почти верный признак бинарника (заголовки
        // PE/ELF, дампы). Полное сканирование не делаем: стоимость не оправдана.
        var check = Math.Min(lines.Length, 8);
        for (var i = 0; i < check; i++)
        {
            if (lines[i].Contains('\0'))
            {
                return true;
            }
        }

        return false;
    }

    private static string TrimLine(string line, int maxChars)
    {
        var trimmed = line.Trim();
        // maxChars < 0 — строки не режем (-1 = без лимита).
        return maxChars >= 0 && trimmed.Length > maxChars
            ? trimmed[..maxChars] + "…"
            : trimmed;
    }
}
