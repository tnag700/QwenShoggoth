using System.Text.RegularExpressions;

namespace Shoggoth.Core.Runtime;

/// <summary>Одна строка для директора. Полный текст остаётся у менеджера.</summary>
public static class ManagerBrief
{
    private const int Limit = 600;
    private static readonly string[] CutMarkers = ["[Статус подчинённых", "```", "~~~"];
    private static readonly Regex Header = new(
        @"^(?:T-[0-9]+[ \t:—-]+)?\[(RESULT|BLOCKED|DECISION|PROGRESS)\]",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static string? ForDirector(string text, bool hasActiveChildren)
    {
        var source = text.AsSpan().TrimStart();
        string line = SummaryLine(source);
        var header = Header.Match(line);
        if (!header.Success)
            return hasActiveChildren || line.Length == 0 ? null : Shorten(line);

        if (header.Groups[1].Value.Equals("PROGRESS", StringComparison.OrdinalIgnoreCase))
            return null;

        if (line.Length == header.Length)
        {
            // Самостоятельная строка с тегом перед кратким итогом.
            var body = SummaryLine(source[header.Length..].TrimStart());
            if (body.Length == 0 || Header.IsMatch(body)) return null;
            line += " " + body;
        }

        return Shorten(line);
    }

    private static string SummaryLine(ReadOnlySpan<char> text)
    {
        var lines = text.EnumerateLines();
        if (!lines.MoveNext()) return "";
        var line = lines.Current;
        foreach (var marker in CutMarkers)
        {
            int cut = line.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (cut >= 0) line = line[..cut];
        }
        line = line.TrimEnd();
        return line is "{" or "[" ? "" : line.ToString();
    }

    private static string Shorten(string text)
    {
        if (text.Length <= Limit) return text;
        int take = Limit - 1;
        if (char.IsHighSurrogate(text[take - 1])) take--;
        return text[..take] + "…";
    }
}
