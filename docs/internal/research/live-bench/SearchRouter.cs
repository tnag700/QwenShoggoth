using System.Text;
using System.Text.RegularExpressions;

// A ranked result is deliberately partial. Repeating the same query requests full native grep.
sealed class SearchRouter(CodeEvidence evidence, string root)
{
    readonly HashSet<(string Pattern, string Include)> tried = [];
    public List<string> Decisions { get; } = [];

    public async Task<string?> SearchAsync(string pattern, string include, CancellationToken token)
    {
        if (!tried.Add((pattern, include))) return Native("repeat");
        if (include is not ("" or "*" or "*.cs" or "**/*.cs" or "src/**/*.cs" or "tests/**/*.cs"))
            return Native("scope");

        var terms = Regex.Matches(pattern, @"[A-Za-z_][A-Za-z_0-9]{2,}")
            .Select(m => m.Value).Distinct().Take(8);
        var task = string.Join(' ', terms);
        if (task.Length == 0) return Native("no terms");
        Regex filter;
        try { filter = new Regex(pattern, RegexOptions.None, TimeSpan.FromMilliseconds(100)); }
        catch (ArgumentException) { return Native("invalid regex"); }

        var raw = await evidence.CallAsync("search", "cw_get_context",
            new { project_path = root, task, wait_for_index = true, include_tests = true, budget_tokens = 2500 }, token);
        var snippets = new StringBuilder();
        var seen = new HashSet<(string File, int Line)>();
        foreach (Match hit in Regex.Matches(raw, @"(?m)^((?:src|tests)/[^:\r\n]+\.cs):(\d+)\b"))
        {
            token.ThrowIfCancellationRequested();
            var file = hit.Groups[1].Value;
            if (include.StartsWith("src/") && !file.StartsWith("src/")) continue;
            if (include.StartsWith("tests/") && !file.StartsWith("tests/")) continue;
            if (!int.TryParse(hit.Groups[2].Value, out var line) || !seen.Add((file, line))) continue;
            var lines = await LinesAsync(file, line, token);
            if (lines == null) continue;
            try
            {
                if (!filter.IsMatch(lines[line - 1])) continue;
            }
            catch (RegexMatchTimeoutException) { return Native("timeout"); }
            var fragment = Window(file, lines, line, 3, 5);
            if (snippets.Length + fragment.Length > 3000) break;
            snippets.Append(fragment);
        }
        if (snippets.Length == 0) return Native("no verified hits");
        Decisions.Add("snippets");
        return "CodeWaymark ranked snippets, partial. Repeat identical grep for exhaustive text search.\n" + snippets;
    }

    string? Native(string reason)
    {
        Decisions.Add(reason);
        return null;
    }

    // A diff can attribute a call to a lambda. Give the editor source lines around the call
    // so it can also identify the containing method without access to the agent's tool history.
    public async Task<string> WithSourceAsync(string review, CancellationToken token)
    {
        var extra = new StringBuilder();
        foreach (Match hit in Regex.Matches(review, @"(?m)^test (tests/[^:\r\n]+\.cs):(\d+) <anonymous>"))
        {
            if (!int.TryParse(hit.Groups[2].Value, out var line)) continue;
            var file = hit.Groups[1].Value;
            if (await LinesAsync(file, line, token) is not { } lines) continue;
            var fragment = Window(file, lines, line, 12, 1);
            if (extra.Length + fragment.Length > 2200) break;
            extra.Append(fragment);
        }
        return review + "\nСохрани установленные по коду имена из черновика. Граф может быть неполным.\n" + extra;
    }

    internal async Task<string[]?> LinesAsync(string file, int line, CancellationToken token)
    {
        if (line < 1 || file.Contains('\\') || file.Split('/').Contains("..")) return null;
        var path = Path.Combine(root, file);
        try
        {
            if (new FileInfo(path).Length > 1_000_000) return null;
            var lines = await File.ReadAllLinesAsync(path, token);
            return line <= lines.Length ? lines : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    static string Window(string file, string[] lines, int line, int before, int after)
    {
        var text = new StringBuilder().Append(file).Append(':').AppendLine(line.ToString());
        for (int i = Math.Max(1, line - before); i <= Math.Min(lines.Length, line + after); i++)
            text.Append(i).Append(": ").AppendLine(lines[i - 1]);
        return text.ToString();
    }
}
