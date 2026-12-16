using System.Security.Cryptography;
using System.Text;
using Shoggoth.Core.Chat;
using Shoggoth.Core.Projects;
using Shoggoth.Core.Security;
using Shoggoth.Core.Storage;
using Shoggoth.Core.Tools;

namespace Shoggoth.Host;

/// <summary>Ограниченный результат проверки. Без текста запроса, файла, имени или хеша.</summary>
public sealed record OutputVerification(string Status, string Advice,
    int? Lines = null, int? Matches = null, IReadOnlyList<int>? FirstLines = null)
{
    public IReadOnlyList<int> Numbers => FirstLines ?? [];
}

/// <summary>Проверяем и ищем в одних и тех же байтах, без повторного открытия по пути.</summary>
public sealed class EfficiencyOutputCheck(IAgentStore store)
{
    private static readonly OutputVerification Unavailable = new("unavailable",
        "Вложение недоступно для проверки. Сверьте исходное сообщение.");
    private static readonly OutputVerification Missing = new("missing",
        "Файл не найден или недоступен. Проверьте, сохранилось ли вложение этого агента.");
    private static readonly OutputVerification Changed = new("changed",
        "Содержимое изменилось. Поиск остановлен. Сверьте источник файла с исходным вызовом.");
    private static readonly OutputVerification TooLarge = new("too-large",
        "Размер превышает 8 МиБ. Ограничьте вывод инструмента нужным диапазоном.");
    private static readonly OutputVerification Canceled = new("canceled", "Проверка отменена.");

    private readonly SemaphoreSlim _slots = new(2);
    public EfficiencyOutputCheck(ProjectContainer project) : this(project.Agents) =>
        _slots = TurnEvidenceReader.For(project).ReadSlots;

    public async Task<OutputVerification> RunAsync(string agent, OutputReceipt? output, string? query,
        CancellationToken token)
    {
        if (output is null || !output.Valid()) return Unavailable;
        if (output.Bytes > OutputReceipt.Limit) return TooLarge;
        if (query is { Length: > 0 } &&
            (query.Length > 256 || string.IsNullOrWhiteSpace(query) || query.Contains('\n') || query.Contains('\r') ||
             SecretRedactor.Redact(query) != query))
            return new("invalid-query", "Укажите одну непустую строку до 256 символов без секретов.");
        try
        {
            await _slots.WaitAsync(token).ConfigureAwait(false);
            try
            {
                return await Task.Run(() => ExamineAsync(agent, output, query, token), token).ConfigureAwait(false);
            }
            finally { _slots.Release(); }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return Canceled; }
        catch (FileNotFoundException) { return Missing; }
        catch (DirectoryNotFoundException) { return Missing; }
        catch (DecoderFallbackException) { return Changed; }
        catch (Exception) { return Unavailable; }
    }

    private async Task<OutputVerification> ExamineAsync(string agent, OutputReceipt output, string? query,
        CancellationToken token)
    {
        var path = new OutputSearch(store).Resolve(agent, output.Name, OutputReceipt.Limit, out var tooLarge);
        if (tooLarge) return TooLarge;
        if (path is null) return Missing;
        if (path.StartsWith(@"\\") || path.StartsWith("//", StringComparison.Ordinal)) return Unavailable;
        var project = new FileInfo(path).Directory?.Parent?.Parent?.Parent;
        if (project is null || project.Attributes.HasFlag(FileAttributes.ReparsePoint)) return Unavailable;
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
            4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (file.Length > OutputReceipt.Limit) return TooLarge;
        if (file.Length != output.Bytes) return Changed;
        var bytes = new byte[output.Bytes];
        await file.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        var text = new UTF8Encoding(false, true).GetString(bytes);
        if (file.Length != bytes.Length || SecretRedactor.Redact(text) != text ||
            Convert.ToHexString(SHA256.HashData(bytes)) != output.Sha256) return Changed;
        return Count(text, query, token);
    }

    private static OutputVerification Count(string text, string? query, CancellationToken token)
    {
        var lines = 0;
        var matches = 0;
        var numbers = new List<int>(10);
        var remaining = text.AsSpan();
        while (!remaining.IsEmpty)
        {
            token.ThrowIfCancellationRequested();
            var end = remaining.IndexOfAny('\n', '\r');
            var line = end < 0 ? remaining : remaining[..end];
            lines++;
            if (!string.IsNullOrEmpty(query) && line.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                matches++;
                if (numbers.Count < 10) numbers.Add(lines);
            }
            if (end < 0) break;
            remaining = remaining[(end + (remaining[end..].StartsWith("\r\n") ? 2 : 1))..];
        }

        var advice = string.IsNullOrEmpty(query) ? "Для поиска в полном выводе введите фразу." :
            matches == 0 ? "Фраза не найдена. Проверьте написание или сократите запрос." :
            matches > numbers.Count ? "Показаны первые 10 номеров. Уточните фразу, чтобы сузить выборку." :
            "Сверьте указанные строки в сохранённом результате.";
        return new("verified", advice, lines, string.IsNullOrEmpty(query) ? null : matches, numbers);
    }
}
