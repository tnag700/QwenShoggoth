using System.Runtime.CompilerServices;
using System.Text.Json;
using Shoggoth.Core.Projects;
using Shoggoth.Core.Storage;

namespace Shoggoth.Host;

public sealed record TurnEvidence(bool Available, int Count, string Detail, bool Warning = false)
{
    internal static readonly TurnEvidence Missing = new(false, 0, "Источник недоступен");
}

/// <summary>Необязательный файл #72. Чтение не создаёт каталог, не меняет и не восстанавливает журнал.</summary>
public sealed class TurnEvidenceReader(string projectDir)
{
    private const int MaxBytes = 8 * 1024 * 1024;
    private const int MaxTurns = 100;
    private static readonly ConditionalWeakTable<ProjectContainer, TurnEvidenceReader> Readers = new();
    // Общая квота дисковых проверок для всех панелей проекта, включая поиск по вложению.
    internal SemaphoreSlim ReadSlots { get; } = new(2);
    private readonly Dictionary<string, (DateTime Updated, long Size, TurnEvidence Summary)> _cache = [];

    public static TurnEvidenceReader For(ProjectContainer owner) =>
        Readers.GetValue(owner, project => new(project.ProjectDir));

    public async Task<TurnEvidence> ReadAsync(string agentId, CancellationToken token, bool refresh = true)
    {
        await ReadSlots.WaitAsync(token).ConfigureAwait(false);
        try
        {
            return await Task.Run(() => ReadFileAsync(agentId, refresh, token), token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception)
        {
            // Отсутствие #72, битый файл или сбой диска не блокируют историю.
            // Исключение может содержать не предназначенные для UI данные.
            lock (_cache) _cache.Remove(agentId);
            return TurnEvidence.Missing;
        }
        finally { ReadSlots.Release(); }
    }

    private async Task<TurnEvidence> ReadFileAsync(string agentId, bool refresh, CancellationToken token)
    {
        if (agentId.Length is < 1 or > 128 ||
            !agentId.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            return TurnEvidence.Missing;
        var path = Path.GetFullPath(projectDir);
        if (path.StartsWith(@"\\") || path.StartsWith("//", StringComparison.Ordinal))
            return TurnEvidence.Missing;

        foreach (var leaf in new[] { "", AgentFileNames.AgentsDir, agentId, "turns.json" })
        {
            path = Path.Combine(path, leaf);
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                return TurnEvidence.Missing;
        }
        var file = new FileInfo(path);
        var size = file.Length;
        var updated = file.LastWriteTimeUtc;
        if (size is < 1 or > MaxBytes) return TurnEvidence.Missing;
        lock (_cache)
            if (!refresh && _cache.TryGetValue(agentId, out var saved) &&
                saved.Updated == updated && saved.Size == size)
                return saved.Summary;

        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.Read | FileShare.Delete, 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (stream.Length != size) return TurnEvidence.Missing;
        var bytes = new byte[(int)size];
        await stream.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 32, AllowDuplicateProperties = false });
        var result = Summarize(document.RootElement, agentId);
        file.Refresh();
        if (updated != file.LastWriteTimeUtc || size != file.Length) return TurnEvidence.Missing;
        lock (_cache) _cache[agentId] = (updated, size, result);
        return result;
    }

    private static TurnEvidence Summarize(JsonElement root, string agentId)
    {
        if (root.ValueKind == JsonValueKind.Object)
        {
            if (root.GetProperty("Version").GetInt32() != 1) return TurnEvidence.Missing;
            root = root.GetProperty("Turns");
        }
        if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() > MaxTurns)
            return TurnEvidence.Missing;

        var seen = new Dictionary<Guid, JsonElement>();
        var conflicts = new HashSet<Guid>();
        foreach (var row in root.EnumerateArray())
        {
            if (row.GetProperty("AgentId").GetString() != agentId) return TurnEvidence.Missing;
            var id = row.GetProperty("Id").GetGuid();
            if (id == Guid.Empty) return TurnEvidence.Missing;
            if (!seen.TryAdd(id, row) && !JsonElement.DeepEquals(seen[id], row))
                conflicts.Add(id);
        }

        var rows = seen.Where(pair => !conflicts.Contains(pair.Key)).Select(pair => pair.Value)
            .Where(Completed).ToArray();
        if (rows.Length == 0) return new(true, 0, "Нет завершённых ходов", conflicts.Count > 0);
        var newest = rows.Max(row => row.GetProperty("StartedAt").GetDateTimeOffset());
        var failed = rows.Count(row => row.GetProperty("Outcome").GetString() != "succeeded");
        var detail = $"{rows.Length} из {root.GetArrayLength()} записей · с ошибкой {failed} · " +
            $"последний старт {newest.UtcDateTime:dd.MM.yyyy HH:mm:ss} UTC. " +
            $"Длительность {Measure(rows, "DurationMs")}. Ожидание в Shoggoth {Measure(rows, "LocalWaitMs")}, " +
            $"на шлюзе {Measure(rows, "GatewayWaitMs")}, перед повтором {Measure(rows, "RetryWaitMs")}. " +
            $"Начатые повторы по счётчикам журнала · сервер {Measure(rows, "ServerRetries", true)}, " +
            $"сеть {Measure(rows, "NetworkRetries", true)}, адресные {Measure(rows, "AddressedRetries", true)}, " +
            $"переполнение {Measure(rows, "OverflowRetries", true)}, пустой ответ {Measure(rows, "EmptyRetries", true)}.";
        return new(true, rows.Length, detail, conflicts.Count > 0);
    }

    private static bool Completed(JsonElement row) =>
        (!row.TryGetProperty("Canceled", out var canceled) || !canceled.GetBoolean()) &&
        (!row.TryGetProperty("Active", out var active) || !active.GetBoolean()) &&
        row.TryGetProperty("Outcome", out var outcome) &&
        outcome.GetString() is "succeeded" or "failed" or "history_failed" or "state_failed";

    private static string Measure(JsonElement[] rows, string field, bool counter = false)
    {
        double sum = 0;
        var count = 0;
        foreach (var row in rows)
        {
            if (!row.TryGetProperty(field, out var value) || value.ValueKind == JsonValueKind.Null) continue;
            var number = counter ? value.GetInt32() : value.GetDouble();
            if (number < 0 || !double.IsFinite(sum + number)) throw new InvalidDataException();
            sum += number;
            count++;
        }
        var unit = counter ? "" : " мс";
        return count == 0 ? "—" : $"{sum:0.##}{unit} ({count}/{rows.Length})";
    }
}
