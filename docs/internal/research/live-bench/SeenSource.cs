using System.Text;
using System.Text.RegularExpressions;

// Per conversation on the read-only benchmark snapshot. A line number alone is not evidence:
// only suppress the exact content the earlier tool response actually showed.
sealed class SeenSource(CodeEvidence evidence, SearchRouter source, string root, int grepCap)
{
    readonly Dictionary<string, Dictionary<int, string>> shown = new(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<(string Path, int Start, int End)> ranges = [];
    public List<object> Events { get; } = [];

    Dictionary<int, string> FileLines(string file)
    {
        if (!shown.TryGetValue(file, out var lines)) shown[file] = lines = [];
        return lines;
    }

    // Only read_file is exempt from AgentLoop output caps. Preserve its header and continuation hint.
    public string CompactRead(string file, string result)
    {
        var rows = result.Split('\n');
        if (!rows[0].Contains(" — строки ")) return result;
        var known = FileLines(file);
        var body = new List<(int Number, string Text)>();
        foreach (var row in rows.Skip(1))
        {
            var sep = row.IndexOf(": ", StringComparison.Ordinal);
            if (sep < 1 || !int.TryParse(row.AsSpan(0, sep), out var number)) break;
            body.Add((number, row[(sep + 2)..]));
        }
        if (body.Count == 0) return result;
        // An explicit retry of the same range always gets the full text.
        bool first = ranges.Add((file, body[0].Number, body[^1].Number));
        int omitted = 0;
        var text = new StringBuilder(rows[0]).Append('\n');
        for (int i = 0; i < body.Count;)
        {
            var start = i;
            while (first && i < body.Count && known.GetValueOrDefault(body[i].Number) == body[i].Text) i++;
            if (i - start >= 3)
            {
                text.Append($"[lines {body[start].Number}-{body[i-1].Number} shown earlier, retry range to expand]\n");
                omitted += i - start;
                continue;
            }
            if (i == start) i++;
            for (int j = start; j < i; j++)
            {
                known[body[j].Number] = body[j].Text;
                text.Append(rows[j + 1]).Append('\n');
            }
        }
        text.AppendJoin('\n', rows.Skip(1 + body.Count));
        if (text.Length >= result.Length) return result;
        Events.Add(new { kind = "read", file, lines = body.Count, omitted, retry = !first,
            savedChars = result.Length - text.Length });
        return text.ToString();
    }

    public async Task<string> DeclarationAsync(string name, string raw, int budget, CancellationToken token)
    {
        // Require an exact C# declaration from the symbol endpoint, never a task ranking.
        var match = Regex.Match(raw, @"\A((?:src|tests)/[^:\r\n]+\.cs):(\d+) [^\r\n]*::(\w+)\r?\n");
        if (!match.Success || match.Groups[3].Value != name ||
            !int.TryParse(match.Groups[2].Value, out var anchor)) return "";
        var file = match.Groups[1].Value;
        var lines = await source.LinesAsync(file, anchor, token);
        if (lines == null || !Regex.IsMatch(lines[anchor - 1], $@"\b{Regex.Escape(name)}\b")) return "";
        var known = FileLines(file);
        var extra = new List<int>();
        for (int n = anchor; n <= Math.Min(anchor + 7, lines.Length); n++)
            if (known.GetValueOrDefault(n)?.Trim() != lines[n - 1].Trim()) extra.Add(n);
        if (extra.Count == 0) return "";
        var window = new StringBuilder($"\n[CodeWaymark {name} | {file}:{anchor}]\n");
        foreach (int n in extra) window.Append($"{n}: {lines[n - 1]}\n");
        if (window.Length > budget) return "";
        foreach (int n in extra) known[n] = lines[n - 1];
        Events.Add(new { kind = "symbol", file, name, anchor, lines = extra.Count, chars = window.Length });
        return window.ToString();
    }

    // A broad regex stays native. Never displace native matches or trigger a new output cap.
    public async Task<string> SupplementAsync(string pattern, string result, CancellationToken token)
    {
        if (result.Length >= grepCap || result == "no matches" || result.StartsWith("Error:")) return result;
        var locations = new HashSet<(string File, int Line)>();
        foreach (Match hit in Regex.Matches(result, @"(?m)^(.+?):(\d+): ([^\r\n]*)"))
        {
            var file = Path.GetRelativePath(root, hit.Groups[1].Value).Replace('\\', '/');
            if (!file.EndsWith(".cs") || !int.TryParse(hit.Groups[2].Value, out var line)) continue;
            locations.Add((file, line));
            FileLines(file).TryAdd(line, hit.Groups[3].Value);
        }
        var symbol = Regex.Match(pattern, @"\A(?:\\b)?([A-Za-z_][A-Za-z0-9_]{2,})(?:\\b)?\z");
        if (!symbol.Success || locations.Count == 0) return result;
        var name = symbol.Groups[1].Value;
        var raw = await evidence.CallAsync("search", "cw_get_context",
            new { project_path = root, symbol = name, include_tests = true, wait_for_index = true, budget_tokens = 850 }, token);
        var first = Regex.Match(raw, @"\A([^:\r\n]+):(\d+) ");
        if (!first.Success || !int.TryParse(first.Groups[2].Value, out var anchor) ||
            !locations.Contains((first.Groups[1].Value, anchor))) return result;
        var extra = await DeclarationAsync(name, raw, Math.Min(900, grepCap - result.Length), token);
        return result + extra;
    }
}
