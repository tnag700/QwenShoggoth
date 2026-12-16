using System.Text;
using System.Text.RegularExpressions;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Security;
using Shoggoth.Core.Storage;

namespace Shoggoth.Core.Tools;

public sealed class OutputSearch(IAgentStore store) : ITool
{
    private static readonly Regex Name = new(@"\Aatt_[0-9]{8}-[0-9]{6}-[0-9]{3}_[a-f0-9]{8}\.txt\z");
    private const int MaxBytes = 32 * 1024 * 1024;

    public ToolDefinition Definition { get; } = new()
    {
        Name = ToolNames.SearchOutput,
        Description = "Search case-insensitively in your own saved output (attachment files). file - path from <attachment path> or the file name. context - 0-5 neighbouring lines. group=false expands repeats. from - first line to search.",
        ParametersJsonSchema = """{"type":"object","properties":{"file":{"type":"string"},"query":{"type":"string"},"group":{"type":"boolean"},"context":{"type":"integer"},"from":{"type":"integer"}},"required":["file","query"]}"""
    };

    private string? DirectoryFor(string agent)
    {
        if (!Regex.IsMatch(agent, @"\A[a-zA-Z0-9_-]+\z")) return null;
        var dir = new DirectoryInfo(store.ResolveAgentPath(agent, AgentFileNames.AttachmentsDir));
        if (!dir.Exists || dir.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
            dir.Parent!.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
            dir.Parent.Parent!.Attributes.HasFlag(FileAttributes.ReparsePoint)) return null;
        return dir.FullName;
    }

    public string[] Recent(string agent)
    {
        var dir = DirectoryFor(agent);
        return dir == null ? [] : Directory.EnumerateFiles(dir, "att_*.txt")
            .Select(path => Path.GetFileName(path)).Where(name => Name.IsMatch(name))
            .OrderDescending(StringComparer.Ordinal).Take(100).ToArray();
    }

    public static bool IsAttachmentName(string? name) => name is not null && Name.IsMatch(name);

    public string? Resolve(string agent, string input) => Resolve(agent, input, MaxBytes, out _);

    public string? Resolve(string agent, string input, int limit, out bool tooLarge)
    {
        tooLarge = false;
        var name = Path.GetFileName(input);
        if (!IsAttachmentName(name) || DirectoryFor(agent) is not { } dir) return null;
        var path = Path.Combine(dir, name);
        if (input != name && input != path) return null;
        var info = new FileInfo(path);
        if (!info.Exists || info.Attributes.HasFlag(FileAttributes.ReparsePoint)) return null;
        tooLarge = info.Length > Math.Min(limit, MaxBytes);
        return tooLarge ? null : path;
    }

    public Task<string> ExecuteAsync(string argumentsJson, ToolContext context, CancellationToken cancellationToken = default)
    {
        using var args = ToolArguments.Parse(argumentsJson);
        return SearchAsync(context.AgentId.Value, ToolArguments.GetString(args, "file") ?? "",
            ToolArguments.GetString(args, "query") ?? "", ToolArguments.GetInt(args, "context", 2),
            ToolArguments.GetBool(args, "group", true), ToolArguments.GetInt(args, "from", 1), cancellationToken);
    }

    private sealed class MatchBlock(int line, IEnumerable<string> before)
    {
        public int Line { get; } = line;
        public List<string> Lines { get; } = [.. before];
        public int Count { get; set; } = 1;
    }

    public async Task<string> SearchAsync(string agent, string input, string query, int context, bool group,
        int from, CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(query) || query.Length > 256)
            return "Error: укажите текст до 256 символов";
        var path = Resolve(agent, input);
        if (path == null) return "Error: вложение недоступно или больше 32 МБ";
        context = Math.Clamp(context, 0, 5);
        var previous = new Queue<string>();
        var blocks = new List<MatchBlock>();
        var grouped = new Dictionary<string, MatchBlock>(StringComparer.Ordinal);
        var number = 0;
        var omitted = false;
        using var reader = File.OpenText(path);
        while (await reader.ReadLineAsync(token) is { } raw)
        {
            token.ThrowIfCancellationRequested();
            number++;
            var line = SecretRedactor.Redact(raw);
            var position = line.IndexOf(query, StringComparison.OrdinalIgnoreCase);
            var start = Math.Max(0, position - 200);
            var preview = line.Length <= 640 ? line :
                (start > 0 ? "…" : "") + line.Substring(start, Math.Min(640, line.Length - start)) + "…";
            var labelled = $"{number}  {preview}";
            if (number >= from && position >= 0)
            {
                if (group && grouped.TryGetValue(line, out var existing)) existing.Count++;
                else if (blocks.Count >= 30) omitted = true;
                else
                {
                    var block = new MatchBlock(number, previous);
                    blocks.Add(block);
                    if (group) grouped.Add(line, block);
                }
            }
            // Only the most recent blocks can still need trailing context.
            for (var i = blocks.Count - 1; i >= 0 && blocks[i].Line >= number - context; i--)
                blocks[i].Lines.Add(labelled);
            previous.Enqueue(labelled);
            if (previous.Count > context) previous.Dequeue();
        }

        var output = new StringBuilder(Path.GetFileName(path));
        if (blocks.Count == 0) output.AppendLine().Append("Совпадений нет.");
        foreach (var block in blocks)
        {
            var text = $"\n\n{block.Line} ×{block.Count}\n" + string.Join('\n', block.Lines);
            if (output.Length + text.Length > 8100) { omitted = true; break; }
            output.Append(text);
        }
        if (omitted) output.Append("\n… Сузьте запрос или продолжите с from.");
        return output.ToString();
    }
}
