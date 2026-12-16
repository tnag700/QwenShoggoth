using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace Shoggoth.Core.Specifications;

public enum SpecKind { Specification, Requirement, Criterion, Decision }
public enum SpecStatus { Draft, Active, Retired }

public sealed record SpecDocument(int Format, ImmutableArray<SpecNode> Nodes);
public sealed record SpecTest(string TaskId, string File, string Test);
public sealed record SpecNode(string Id, SpecKind Kind, string Title)
{
    public SpecStatus Status { get; init; } = SpecStatus.Active;
    public string Text { get; init; } = "";
    public string? Parent { get; init; }
    public ImmutableArray<string> Tags { get; init; } = [];
    public ImmutableArray<string> DependsOn { get; init; } = [];
    public ImmutableArray<string> Implements { get; init; } = [];
    public ImmutableArray<string> References { get; init; } = [];
    public ImmutableArray<string> Tasks { get; init; } = [];
    public ImmutableArray<SpecTest> Tests { get; init; } = [];

    [JsonIgnore] public IEnumerable<string> TaskIds => Tasks.Concat(Tests.Select(t => t.TaskId)).Distinct();
    [JsonIgnore] public IEnumerable<string> Bases =>
        (Parent == null ? DependsOn.AsEnumerable() : DependsOn.Prepend(Parent)).Concat(Implements);
    [JsonIgnore] public bool ActiveCriterion => Kind == SpecKind.Criterion && Status == SpecStatus.Active;

    public bool Matches(string query) => Id.Contains(query, StringComparison.OrdinalIgnoreCase)
        || Title.Contains(query, StringComparison.OrdinalIgnoreCase)
        || Text.Contains(query, StringComparison.OrdinalIgnoreCase)
        || Tags.Any(t => t.Contains(query, StringComparison.OrdinalIgnoreCase))
        || TaskIds.Any(t => t.Contains(query, StringComparison.OrdinalIgnoreCase))
        || Tests.Any(t => t.Test.Contains(query, StringComparison.OrdinalIgnoreCase));

    internal bool SameBasis(SpecNode other) => Kind == other.Kind && Title == other.Title && Text == other.Text
        && Status == other.Status && Parent == other.Parent && DependsOn.ToHashSet().SetEquals(other.DependsOn)
        && Implements.ToHashSet().SetEquals(other.Implements) && Tasks.ToHashSet().SetEquals(other.Tasks)
        && Tests.ToHashSet().SetEquals(other.Tests);
}

/// <summary>Все обязательные дуги направлены от уточнения к основанию. Справочные ссылки хранятся отдельно.</summary>
public sealed class SpecificationGraph
{
    public FrozenDictionary<string, SpecNode> Nodes { get; }
    public ILookup<string, string> Dependents { get; }
    public ILookup<string, string> Referrers { get; }
    public ILookup<string, string> Children { get; }

    private SpecificationGraph(Dictionary<string, SpecNode> nodes)
    {
        Nodes = nodes.ToFrozenDictionary();
        Dependents = nodes.Values.SelectMany(n => n.Bases.Select(b => (b, n.Id))).ToLookup(p => p.b, p => p.Id);
        Referrers = nodes.Values.SelectMany(n => n.References.Select(b => (b, n.Id))).ToLookup(p => p.b, p => p.Id);
        Children = nodes.Values.Where(n => n.Parent != null).ToLookup(n => n.Parent!, n => n.Id);
    }

    public static SpecificationGraph Create(SpecDocument document)
    {
        if (document.Format != 1 || document.Nodes.IsDefault || document.Nodes.Length > 5000)
            throw new InvalidDataException("Нужен format 1 и массив nodes до 5000 узлов.");
        var nodes = new Dictionary<string, SpecNode>(StringComparer.Ordinal);
        foreach (var n in document.Nodes)
        {
            if (n == null || !ValidId(n.Id) || !nodes.TryAdd(n.Id, n))
                throw new InvalidDataException($"Пустой, некорректный или повторный ID «{n?.Id}».");
        }

        int edges = 0;
        foreach (var n in document.Nodes)
        {
            Validate(n, nodes);
            edges += n.Bases.Count() + n.References.Length + n.Tasks.Length + n.Tests.Length;
            if (edges > 20000) throw new InvalidDataException("Допустимо до 20000 связей.");
        }
        CheckCycles(nodes);
        return new(nodes);
    }

    private static bool ValidId(string? id) => id is { Length: > 0 and <= 128 }
        && id.All(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.');

    private static bool Unique<T>(ImmutableArray<T> items) => !items.IsDefault && items.Distinct().Count() == items.Length;

    private static void Validate(SpecNode n, Dictionary<string, SpecNode> nodes)
    {
        if (string.IsNullOrWhiteSpace(n.Title) || n.Text == null || !Enum.IsDefined(n.Kind) || !Enum.IsDefined(n.Status)
            || !Unique(n.Tags) || n.Tags.Any(string.IsNullOrWhiteSpace) || !Unique(n.DependsOn)
            || !Unique(n.Implements) || !Unique(n.References) || !Unique(n.Tasks) || !Unique(n.Tests))
            throw new InvalidDataException($"{n.Id} · проверьте тип, название, статус и повторы в списках.");

        foreach (var target in n.Bases.Concat(n.References))
            if (!ValidId(target) || !nodes.ContainsKey(target))
                throw new InvalidDataException($"Разрыв связи {n.Id} → {target}.");

        var parent = n.Parent == null ? (SpecKind?)null : nodes[n.Parent].Kind;
        bool valid = n.Kind switch
        {
            SpecKind.Specification => parent is null or SpecKind.Specification,
            SpecKind.Requirement => parent is null or SpecKind.Specification or SpecKind.Requirement,
            SpecKind.Criterion => parent == SpecKind.Requirement,
            SpecKind.Decision => parent == null,
            _ => false
        };
        if (!valid || n.Implements.Any(t => n.Kind != SpecKind.Decision || nodes[t].Kind != SpecKind.Requirement))
            throw new InvalidDataException($"{n.Id} · недопустимый родитель или реализация. Критерию нужно требование.");

        if (n.Tasks.Any(id => !ValidId(id)) || n.Tests.Any(t => n.Kind != SpecKind.Criterion || t == null
                || !ValidId(t.TaskId) || !ValidFile(t.File) || string.IsNullOrWhiteSpace(t.Test)
                || t.Test.Length > 1024 || t.Test != t.Test.Trim()))
            throw new InvalidDataException($"{n.Id} · нужны ID задачи, относительный путь tests/*.cs и полное имя теста критерия.");
    }

    private static bool ValidFile(string? file)
    {
        if (file is not { Length: > 0 and <= 1024 } || file != file.Trim() || file.Contains(':')
            || file.Contains('\\') || !file.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)) return false;
        var parts = file.Split('/');
        return !parts.Any(s => s is "" or "." or ".." or ".git")
            && parts.Any(s => s.Equals("tests", StringComparison.OrdinalIgnoreCase)
                || s.EndsWith(".Tests", StringComparison.OrdinalIgnoreCase));
    }

    // Явный стек выдерживает цепочку из 5000 вершин и фиксирует точный путь цикла.
    private static void CheckCycles(Dictionary<string, SpecNode> nodes)
    {
        var done = new HashSet<string>();
        var walking = new HashSet<string>();
        var path = new List<string>();
        var stack = new Stack<(string Id, bool Exit)>();
        foreach (var start in nodes.Keys)
        {
            stack.Push((start, false));
            while (stack.TryPop(out var item))
            {
                if (item.Exit)
                {
                    walking.Remove(item.Id);
                    done.Add(item.Id);
                    path.RemoveAt(path.Count - 1);
                    continue;
                }
                if (done.Contains(item.Id)) continue;
                if (!walking.Add(item.Id))
                    throw new InvalidDataException("Цикл " + string.Join(" → ", path.Skip(path.IndexOf(item.Id)).Append(item.Id)));
                path.Add(item.Id);
                stack.Push((item.Id, true));
                foreach (var target in nodes[item.Id].Bases.Reverse()) stack.Push((target, false));
            }
        }
    }

    // Один предшественник на узел вместо хранения всех путей в ромбах.
    public ImmutableDictionary<string, string?> Impact(IEnumerable<string> roots)
    {
        var via = ImmutableDictionary.CreateBuilder<string, string?>();
        var queue = new Queue<string>();
        foreach (var id in roots)
            if (Nodes.ContainsKey(id) && via.TryAdd(id, null)) queue.Enqueue(id);
        while (queue.TryDequeue(out var current))
            foreach (var id in Dependents[current])
                if (via.TryAdd(id, current)) queue.Enqueue(id);
        return via.ToImmutable();
    }

    public static string PathTo(string id, IReadOnlyDictionary<string, string?> via)
    {
        var path = new Stack<string>();
        string? at = id;
        if (!via.ContainsKey(id)) return "";
        while (at != null && path.Count <= via.Count)
        {
            path.Push(at);
            at = via.GetValueOrDefault(at);
        }
        return string.Join(" → ", path);
    }
}
