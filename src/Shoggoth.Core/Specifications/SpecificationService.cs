using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json.Serialization;
using Shoggoth.Core.Board;
using Shoggoth.Core.Events;

namespace Shoggoth.Core.Specifications;

public sealed record SpecVersion(long Revision, long CheckRevision, bool Reviewed);

public sealed record SpecChange(long Revision, DateTimeOffset At, ImmutableArray<string> Added,
    ImmutableArray<SpecNode> Previous, ImmutableDictionary<string, string?> Before,
    ImmutableDictionary<string, string?> After)
{
    [JsonIgnore] public IEnumerable<string> Affected => Before.Keys.Union(After.Keys);
    public string PathTo(string id)
    {
        var old = SpecificationGraph.PathTo(id, Before);
        var current = SpecificationGraph.PathTo(id, After);
        if (old.Length == 0 || current == old) return current;
        if (current.Length == 0) return old;
        return $"{old} / {current}";
    }
}

public sealed record SpecSnapshot(string Project, long Revision, Guid Operation, SpecDocument Document,
    ImmutableDictionary<string, SpecVersion> Versions, ImmutableDictionary<string, DateTimeOffset> Cards,
    ImmutableArray<SpecChange> Changes, ImmutableArray<SpecAttempt> Attempts, bool AgentRead)
{
    internal static SpecSnapshot Empty(string project) => new(project, 0, Guid.Empty, new(1, []),
        ImmutableDictionary<string, SpecVersion>.Empty, ImmutableDictionary<string, DateTimeOffset>.Empty, [], [], false);

    public bool Linked(TaskCard card) => Cards.TryGetValue(card.Id, out var created) && created == card.CreatedAt;
}

public sealed class SpecPreview
{
    internal SpecPreview(SpecSnapshot original, SpecSnapshot next, string? hash, string? backup)
    {
        Original = original;
        Next = next;
        Hash = hash;
        Backup = backup;
    }
    internal SpecSnapshot Original { get; }
    internal string? Hash { get; }
    internal string? Backup { get; }
    public SpecSnapshot Next { get; }
    public SpecChange? Change => Original == Next ? null : Next.Changes[0];
    public bool IsImport => Hash != null;
}

public sealed partial class SpecificationService
{
    private readonly KanbanService board;
    private readonly ISpecificationStore store;
    private readonly Action<Action> withOwner;
    private readonly object gate = new();
    private volatile SpecSnapshot snapshot;
    private string? hash;
    public string? Error { get; private set; }
    public int Size { get; private set; }
    public SpecSnapshot Snapshot => snapshot;
    public event Action? Changed;

    public SpecificationService(string project, KanbanService board, ISpecificationStore store, Action<Action> withOwner)
    {
        this.board = board;
        this.store = store;
        this.withOwner = withOwner;
        snapshot = SpecSnapshot.Empty(project);
        try
        {
            if (store.Read() is not { } data) return;
            snapshot = SpecJson.Load(data, project);
            hash = Fingerprint(data);
            Size = data.Length;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            Error = "Граф открыт только для диагностики. Исходный файл сохранён. " + ex.Message;
        }
    }

    private static string Fingerprint(byte[] data) => Convert.ToHexString(SHA256.HashData(data));

    private SpecSnapshot Current(long revision)
    {
        if (Error != null) throw new InvalidOperationException(Error);
        var current = snapshot;
        if (current.Revision != revision) throw Conflict();
        return current;
    }

    private static InvalidOperationException Conflict() =>
        new("Конфликт версий. Сохраните черновик, обновите данные и повторите предпросмотр.");

    public SpecPreview PreviewImport(long revision, string json) =>
        Plan(Current(revision), SpecJson.Import(json), SpecJson.Hash(json));

    public SpecPreview Preview(long revision, SpecDocument document) => Plan(Current(revision), document);

    // Повреждённый оригинал сначала уносит в архив оператор при остановленном хосте.
    public SpecPreview PreviewBackup(long revision)
    {
        var current = Current(revision);
        var data = store.Read(backup: true) ?? throw new InvalidOperationException("Резервной копии нет.");
        var backup = SpecJson.Load(data, current.Project);
        var preview = Plan(current, backup.Document, backup: Fingerprint(data), floor: backup.Revision);
        foreach (var (id, created) in preview.Next.Cards)
            if (!backup.Cards.TryGetValue(id, out var original) || original != created)
                throw new InvalidDataException($"Задача {id} заменена после записи копии. Восстановление отменено.");
        return preview;
    }

    private SpecPreview Plan(SpecSnapshot current, SpecDocument document, string? import = null,
        string? backup = null, long floor = 0)
    {
        var graph = SpecificationGraph.Create(document);
        var old = SpecificationGraph.Create(current.Document);
        var before = SpecJson.Export(current.Document);
        var after = SpecJson.Export(document);
        var cards = CheckBindings(current, document);
        if (before == after) return new(current, current, import, backup);

        var revision = checked(Math.Max(current.Revision, floor) + 1);
        var added = graph.Nodes.Keys.Except(old.Nodes.Keys).ToImmutableArray();
        var changed = new HashSet<string>(added);
        var previous = ImmutableArray.CreateBuilder<SpecNode>();
        foreach (var node in current.Document.Nodes)
        {
            if (graph.Nodes.TryGetValue(node.Id, out var next))
            {
                if (node.Kind != next.Kind) throw new InvalidDataException($"Нельзя менять тип {node.Id}.");
                if (node.SameBasis(next))
                {
                    if (node.Tags.SequenceEqual(next.Tags) && node.References.SequenceEqual(next.References)
                        && node.Tasks.SequenceEqual(next.Tasks) && node.Tests.SequenceEqual(next.Tests)
                        && node.DependsOn.SequenceEqual(next.DependsOn) && node.Implements.SequenceEqual(next.Implements)) continue;
                    previous.Add(node);
                    continue;
                }
            }
            previous.Add(node);
            changed.Add(node.Id);
        }
        var oldImpact = old.Impact(changed).ToBuilder();
        var newImpact = graph.Impact(changed).ToBuilder();
        foreach (var node in previous)
        {
            if (!graph.Nodes.TryGetValue(node.Id, out var updated) || node.Parent == updated.Parent) continue;
            // При переносе показать оба основания, не помечая самих родителей как изменённые.
            oldImpact[node.Id] = node.Parent;
            newImpact[node.Id] = updated.Parent;
        }
        var change = new SpecChange(revision, DateTimeOffset.UtcNow, added, previous.ToImmutable(),
            oldImpact.ToImmutable(), newImpact.ToImmutable());
        var affected = change.Affected.ToHashSet();
        var edits = change.Previous.Select(n => n.Id).Concat(added).ToHashSet();
        var versions = graph.Nodes.Keys.ToImmutableDictionary(id => id, id =>
        {
            var v = current.Versions.GetValueOrDefault(id) ?? new SpecVersion(revision, revision, false);
            return new SpecVersion(edits.Contains(id) ? revision : v.Revision,
                affected.Contains(id) ? revision : v.CheckRevision, !affected.Contains(id) && v.Reviewed);
        });
        var proposed = current with
        {
            Document = document, Operation = Guid.NewGuid(), Revision = revision, Cards = cards,
            Versions = versions, Changes = current.Changes.Insert(0, change)
        };
        return new(current, proposed, import, backup);
    }

    private ImmutableDictionary<string, DateTimeOffset> CheckBindings(SpecSnapshot current, SpecDocument document)
    {
        var cards = board.List().ToDictionary(c => c.Id);
        var result = ImmutableDictionary.CreateBuilder<string, DateTimeOffset>();
        foreach (var id in document.Nodes.SelectMany(n => n.TaskIds).Distinct())
        {
            if (!cards.TryGetValue(id, out var card) ||
                current.Cards.TryGetValue(id, out var created) && card.CreatedAt != created)
                throw new InvalidDataException($"Задача {id} отсутствует или заменена. Удалите или исправьте связь.");
            result[id] = card.CreatedAt;
        }
        return result.ToImmutable();
    }

    public void Apply(SpecPreview preview, string? json = null)
    {
        if (preview.Hash != (json == null ? null : SpecJson.Hash(json)))
            throw new InvalidOperationException("Содержимое изменилось после предпросмотра.");
        if (preview.Backup != null && (store.Read(true) is not { } bytes || Fingerprint(bytes) != preview.Backup))
            throw new InvalidOperationException("Копия изменилась после предпросмотра.");
        if (ReferenceEquals(snapshot, preview.Next)) return;
        Commit(preview.Original, preview.Next, cards =>
        {
            if (preview.Next.Cards.Count != cards.Count(preview.Next.Linked)) throw Conflict();
        });
    }

    public SpecSnapshot SetAgentRead(long revision, bool value)
    {
        var current = Current(revision);
        if (current.AgentRead == value) return current;
        var next = Advance(current) with { AgentRead = value };
        Commit(current, next);
        return next;
    }

    internal bool AllowsReading(SpecSnapshot expected)
    {
        if (!expected.AgentRead || Error != null) return false;
        try
        {
            if (!store.Matches(hash)) return false;
            bool allowed = false;
            withOwner(() => allowed = ReferenceEquals(expected, snapshot));
            return allowed;
        }
        catch (Exception) { return false; }
    }

    internal bool MatchesTask(SpecSnapshot expected, string id) =>
        board.Find(id) is { } task && expected.Linked(task);

    public SpecSnapshot SetReviewed(long revision, string id, bool reviewed)
    {
        var current = Current(revision);
        var version = current.Versions[id];
        var next = Advance(current) with
        {
            Versions = current.Versions.SetItem(id, version with { Reviewed = reviewed })
        };
        Commit(current, next);
        return next;
    }

    private static SpecSnapshot Advance(SpecSnapshot current) =>
        current with { Revision = checked(current.Revision + 1), Operation = Guid.NewGuid() };

    private void Commit(SpecSnapshot original, SpecSnapshot next, Action<IReadOnlyList<TaskCard>>? check = null)
    {
        if (!ReferenceEquals(snapshot, original) || Error != null) throw Conflict();
        var data = SpecJson.Serialize(next);
        SpecJson.Load(data, original.Project);
        var digest = Fingerprint(data);
        withOwner(store.EnsureDirectory);
        // Порядок блокировок: проект → канбан → снимок. Подготовка и уведомление снаружи.
        using (var prepared = store.Prepare(data, hash))
            withOwner(() => board.WithCards(cards =>
            {
                check?.Invoke(cards);
                lock (gate)
                {
                    if (!ReferenceEquals(snapshot, original)) throw Conflict();
                    prepared.Commit();
                    Size = data.Length;
                    hash = digest;
                    snapshot = next;
                }
            }));
        SafeEvents.Invoke(Changed);
    }
}
