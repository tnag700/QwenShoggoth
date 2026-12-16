using Shoggoth.Core.Chat;

namespace Shoggoth.Host;

public sealed record Metric(int Count, int Missing, double? Mean)
{
    internal static Metric Measure(IEnumerable<double?> values, int total)
    {
        var samples = values.OfType<double>().Where(v => v >= 0 && double.IsFinite(v)).ToArray();
        return new(samples.Length, total - samples.Length, samples.Length >= 3 ? samples.Average() : null);
    }

    public override string ToString() =>
        $"{Mean?.ToString("N1") ?? "—"} · n={Count} · пропусков {Missing}";
}

public sealed record ModelComparison(string? Server, string? Model, int Total, Metric Duration,
    Metric Input, Metric Output, Metric Cached, Metric Speed)
{
    public static IReadOnlyList<ModelComparison> Build(IEnumerable<ChatMessage> messages) =>
        messages.Where(m => m.Role == ChatRole.Assistant)
            .GroupBy(m => (m.ServerId, m.Model))
            .OrderBy(g => g.Key.ServerId, StringComparer.Ordinal).ThenBy(g => g.Key.Model, StringComparer.Ordinal)
            .Select(g =>
            {
                var count = g.Count();
                Metric Sample(Func<ChatMessage, double?> select) => Metric.Measure(g.Select(select), count);
                return new ModelComparison(g.Key.ServerId, g.Key.Model, count,
                    Sample(m => m.DurationMs), Sample(m => m.Usage?.ReportedPrompt),
                    Sample(m => m.Usage?.ReportedCompletion),
                    Sample(m => m.Usage?.CachedTokens),
                    Sample(m => m.DurationMs > 0 ? 1000d * m.Usage?.ReportedCompletion / m.DurationMs : null));
            }).ToArray();
}
