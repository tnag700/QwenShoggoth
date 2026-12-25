using System.Text.Json;
using System.Text.RegularExpressions;
using Shoggoth.Core.Agents;
using Shoggoth.Core.Tools;
using Shoggoth.Core.Tools.Files;

// Replay only replaced calls against the same checkout, outside the agent timer.
// Count all matching lines, including any visible inside the surrounding snippet.
static class SnippetAudit
{
    internal static async Task RunAsync(string root, string trials)
    {
        var limits = new ToolLimitsOptions();
        limits.Grep.MaxMatches = limits.Grep.MaxOutputChars = -1;
        var grep = new SourceTool(new GrepTool(limits), null);
        var context = new ToolContext { AgentId = AgentId.New(), WorkDir = Path.GetFullPath(root) };
        Console.WriteLine("id,seed,call,anchors,visible,full");
        foreach (var path in Directory.GetFiles(trials, "*-G.json").Order())
        {
            using var json = JsonDocument.Parse(await File.ReadAllTextAsync(path));
            var trial = json.RootElement;
            var results = trial.GetProperty("results");
            for (int i = 0; i < results.GetArrayLength(); i++)
            {
                var snippet = results[i].GetProperty("Result").GetString()!;
                if (!snippet.StartsWith("CodeWaymark ranked snippets")) continue;
                var args = trial.GetProperty("calls")[i].GetProperty("ArgumentsJson").GetString()!;
                var full = await grep.ExecuteAsync(args, context);
                var matches = Regex.Matches(full, @"(?m)^(.+?):(\d+): ")
                    .Select(m => (Path.GetRelativePath(context.WorkDir!, m.Groups[1].Value).Replace('\\', '/'),
                        m.Groups[2].Value)).ToHashSet();
                var visible = new HashSet<(string, string)>();
                var anchors = 0;
                string file = "";
                foreach (var line in snippet.Split('\n').Skip(1))
                {
                    if (Regex.Match(line, @"^((?:src|tests)/.+\.cs):(\d+)") is { Success: true } header)
                    {
                        file = header.Groups[1].Value;
                        if (!matches.Contains((file, header.Groups[2].Value)))
                            throw new InvalidDataException($"Source mismatch at {header.Value}");
                        anchors++;
                    }
                    else if (Regex.Match(line, @"^(\d+): ") is { Success: true } number)
                        visible.Add((file, number.Groups[1].Value));
                }
                visible.IntersectWith(matches);
                Console.WriteLine($"{trial.GetProperty("Id")},{trial.GetProperty("seed")},{i+1},{anchors},{visible.Count},{matches.Count}");
            }
        }
    }
}
