using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using System.Text.Encodings.Web;
using System.Text.Unicode;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.JSInterop;
using Shoggoth.Core.Board;
using Shoggoth.Core.Projects;
using Shoggoth.Core.Specifications;

namespace Shoggoth.Host.Components.Pages;

public partial class Specifications : IAsyncDisposable
{
    [CascadingParameter] private ProjectContainer Project { get; set; } = default!;
    [Inject] private ProjectRegistry Projects { get; set; } = default!;
    [Inject] private IJSRuntime JS { get; set; } = default!;
    [SupplyParameterFromQuery(Name = "id")] public string? Id { get; set; }

    private SpecificationService Service => Project.Specifications!;
    private SpecSnapshot state = default!;
    private SpecificationGraph graph = default!;
    private SpecNode? selected;
    private SpecPreview? preview;
    private string? error, message;
    private bool editing, saving, disposed;
    private string? lastId;
    private string query = "", kindFilter = "", statusFilter = "";
    private int page, neighboursPage;
    private string nodeId = "", title = "", parent = "", tags = "", depends = "", implementsText = "",
        references = "", tasks = "", tests = "";
    private SpecKind kind;
    private SpecStatus status;
    private ElementReference jsonInput, textInput;
    private IJSObjectReference? module;
    private long verification, editorKey;
    private Dictionary<(string, SpecTest), SpecCheck> checks = [];
    private Dictionary<string, TaskCard> cards = [];
    private readonly List<(SpecNode Node, int Depth)> tree = [];
    private bool Active => !disposed && ReferenceEquals(Project, Projects.Active);
    private bool Stale => !ReferenceEquals(state, Service.Snapshot);
    private static readonly string[] KindNames = ["Спецификация", "Требование", "Критерий", "Решение"];
    private static readonly string[] StatusNames = ["Черновик", "Действует", "Снято"];
    private static string Label(SpecKind k) => KindNames[(int)k];
    private static string Label(SpecStatus s) => StatusNames[(int)s];

    protected override void OnInitialized()
    {
        if (Project.Specifications == null) return;
        Service.Changed += OnChange;
        Project.Kanban.Changed += OnChange;
        Load(Id);
    }

    protected override void OnParametersSet()
    {
        if (Project.Specifications != null && Id != lastId)
        {
            lastId = Id;
            if (Id != null) Choose(graph.Nodes.GetValueOrDefault(Id));
        }
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (firstRender && Project.Specifications != null && Service.Error == null)
        {
            await Verify();
            if (Active) StateHasChanged();
        }
    }

    private void OnChange() => _ = InvokeAsync(() =>
    {
        if (!Active) return;
        if (Stale)
        {
            checks.Clear();
            verification++;
        }
        ReadCards();
        StateHasChanged();
    });

    private void ReadCards()
    {
        var previous = cards;
        cards = Project.Kanban.List().Where(state.Linked).ToDictionary(c => c.Id);
        InvalidateChangedTasks(previous);
    }

    private void InvalidateChangedTasks(Dictionary<string, TaskCard> previous)
    {
        foreach (var key in checks.Keys)
        {
            var old = previous.GetValueOrDefault(key.Item2.TaskId);
            var current = cards.GetValueOrDefault(key.Item2.TaskId);
            if (old?.Revision != current?.Revision || old?.Status != current?.Status || old?.CreatedAt != current?.CreatedAt)
                checks.Remove(key);
        }
    }

    private void Load(string? prefer)
    {
        state = Service.Snapshot;
        graph = SpecificationGraph.Create(state.Document);
        checks.Clear();
        verification++;
        ReadCards();
        page = 0;
        tree.Clear();
        var pending = new Stack<(SpecNode Node, int Depth)>();
        foreach (var root in state.Document.Nodes.Reverse().Where(n => n.Parent == null)) pending.Push((root, 0));
        while (pending.TryPop(out var row))
        {
            tree.Add(row);
            foreach (var child in graph.Children[row.Node.Id].Reverse()) pending.Push((graph.Nodes[child], row.Depth + 1));
        }
        Choose(prefer == null ? state.Document.Nodes.FirstOrDefault() : graph.Nodes.GetValueOrDefault(prefer));
    }

    private void Choose(SpecNode? node)
    {
        selected = node;
        editorKey++;
        neighboursPage = 0;
        preview = null;
        message = error = null;
        nodeId = node?.Id ?? "";
        kind = node?.Kind ?? SpecKind.Specification;
        title = node?.Title ?? "";
        parent = node?.Parent ?? "";
        tags = FormatTags(node?.Tags ?? []);
        depends = string.Join(", ", node?.DependsOn ?? []);
        implementsText = string.Join(", ", node?.Implements ?? []);
        references = string.Join(", ", node?.References ?? []);
        tasks = string.Join(", ", node?.Tasks ?? []);
        tests = FormatTests(node?.Tests ?? []);
        status = node?.Status ?? SpecStatus.Active;
    }

    private IEnumerable<(SpecNode Node, int Depth)> Filtered() => tree.Where(row =>
        (kindFilter == "" || row.Node.Kind.ToString() == kindFilter) &&
        (statusFilter == "" || row.Node.Status.ToString() == statusFilter) && row.Node.Matches(query));

    private IEnumerable<(string Edge, string Target)> Neighbours(SpecNode node)
    {
        if (node.Parent != null) yield return ("Родитель", node.Parent);
        foreach (var id in node.DependsOn) yield return ("Зависит от", id);
        foreach (var id in node.Implements) yield return ("Реализует", id);
        foreach (var id in graph.Dependents[node.Id].Distinct())
        {
            var n = graph.Nodes[id];
            if (n.Parent == node.Id) yield return ("Уточняет", id);
            if (n.Implements.Contains(node.Id)) yield return ("Реализация", id);
            if (n.DependsOn.Contains(node.Id)) yield return ("Зависимое", id);
        }
        foreach (var id in node.References) yield return ("Ссылка", id);
        foreach (var id in graph.Referrers[node.Id]) yield return ("Ссылается", id);
    }

    private static ImmutableArray<string> Split(string value) =>
        [.. value.Split([',', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];

    private static readonly JsonSerializerOptions TagOptions = new()
    {
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.BasicLatin, UnicodeRanges.Cyrillic)
    };

    private static string FormatTags(ImmutableArray<string> values) =>
        values.Any(t => t.Contains(',') || t.Contains('\n') || t.Contains('\r') || t.StartsWith('[') || t != t.Trim())
            ? JsonSerializer.Serialize(values, TagOptions) : string.Join(", ", values);

    private static ImmutableArray<string> ParseTags(string value) => value.TrimStart().StartsWith('[')
        ? JsonSerializer.Deserialize<ImmutableArray<string>>(value) : Split(value);

    private static string FormatTests(ImmutableArray<SpecTest> values) =>
        string.Join("\n", values.Select(t => $"{t.TaskId} | {t.File} | {t.Test}"));

    private static SpecTest ParseTest(string line)
    {
        var parts = line.Split('|', 3, StringSplitOptions.TrimEntries);
        if (parts.Length != 3) throw new InvalidDataException("Укажите задачу | файл | полное имя теста.");
        return new(parts[0], parts[1], parts[2]);
    }

    private async Task<IJSObjectReference> Module() =>
        module ??= await JS.InvokeAsync<IJSObjectReference>("import", "./specifications.js");

    private async Task<string> Read(ElementReference input)
    {
        await using var reference = await (await Module()).InvokeAsync<IJSStreamReference>("readText", input, SpecJson.MaxBytes);
        await using var stream = await reference.OpenReadStreamAsync(SpecJson.MaxBytes + 1);
        using var reader = new StreamReader(stream, new UTF8Encoding(false, true), false);
        return (await reader.ReadToEndAsync())[1..];
    }

    private async Task<SpecDocument> Edited()
    {
        var text = await Read(textInput);
        var node = new SpecNode(nodeId.Trim(), kind, title == selected?.Title.ReplaceLineEndings("") ? selected.Title : title)
        {
            Text = text == selected?.Text.ReplaceLineEndings("\n") ? selected.Text : text,
            Parent = string.IsNullOrWhiteSpace(parent) ? null : parent.Trim(),
            Tags = ParseTags(tags), DependsOn = Split(depends), Implements = Split(implementsText),
            References = Split(references), Status = status, Tasks = Split(tasks),
            Tests = selected != null && FormatTests(selected.Tests).ReplaceLineEndings("\n") == tests
                ? selected.Tests : [.. tests.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(ParseTest)]
        };
        var nodes = state.Document.Nodes;
        return new(1, selected == null ? nodes.Add(node) : nodes.Replace(selected, node));
    }

    private async Task Guard(Func<Task> action)
    {
        if (!Active || saving) return;
        saving = true;
        error = message = null;
        try { await action(); }
        catch (Exception ex) { error = ex.Message; }
        finally { saving = false; }
    }

    private Task Plan(string mode) => Guard(async () =>
    {
        preview = null;
        editing = mode == "edit";
        preview = mode switch
        {
            "import" => Service.PreviewImport(state.Revision, await Read(jsonInput)),
            "backup" => Service.PreviewBackup(state.Revision),
            "delete" => Service.Preview(state.Revision, new(1, state.Document.Nodes.Remove(selected!))),
            _ => Service.Preview(state.Revision, await Edited())
        };
        if (preview.Change == null) message = "Изменений нет.";
    });

    private Task Apply() => Guard(async () =>
    {
        if (preview == null) return;
        var pending = preview;
        if (editing && SpecJson.Export(await Edited()) != SpecJson.Export(pending.Next.Document))
            throw new InvalidOperationException("Черновик изменился. Повторите предпросмотр.");
        var json = pending.IsImport ? await Read(jsonInput) : null;
        if (!Active || !ReferenceEquals(pending, preview)) return;
        Service.Apply(pending, json);
        Load(editing ? nodeId.Trim() : null);
        message = $"Сохранено · редакция {state.Revision}";
        await Verify();
    });

    private Task Export(bool download) => Guard(async () =>
    {
        var js = await Module();
        if (!Active) return;
        var json = SpecJson.Export(state.Document);
        if (download) await js.InvokeVoidAsync("download", json);
        else await js.InvokeVoidAsync("setText", jsonInput, json);
        preview = null;
    });

    private Task FileSelected(InputFileChangeEventArgs args) => Guard(async () =>
    {
        preview = null;
        await using var stream = args.File.OpenReadStream(SpecJson.MaxBytes);
        using var reader = new StreamReader(stream, new UTF8Encoding(false, true), false);
        var json = await reader.ReadToEndAsync();
        if (Active) await (await Module()).InvokeVoidAsync("setText", jsonInput, json);
    });

    private Task Reload() => Guard(async () =>
    {
        Load(selected?.Id);
        await Verify();
    });

    private Task Update(Func<SpecSnapshot> action) => Guard(async () =>
    {
        if (Stale) throw new InvalidOperationException("Конфликт версий. Обновите проект.");
        var next = action();
        if (!ReferenceEquals(Service.Snapshot, next) || !ReferenceEquals(next.Document, state.Document)
            || next.Revision != state.Revision + 1 && !ReferenceEquals(next, state))
            throw new InvalidOperationException("Проект изменился во время записи. Обновите проект.");
        state = next;
        preview = null;
        await Verify();
    });

    private async Task Verify()
    {
        var request = ++verification;
        checks.Clear();
        if (Stale || state.Attempts.IsEmpty) return;
        var previous = cards;
        var result = await Service.VerifyAsync(i => Project.Review.IsCurrentAsync(i), Project.Review.RegressionHistory);
        if (Active && !Stale && verification == request)
        {
            checks = result;
            InvalidateChangedTasks(previous);
        }
    }

    private bool Confirmed(SpecNode node) => !Stale && node.Tests.Length > 0
        && node.Tests.All(t => checks.GetValueOrDefault((node.Id, t))?.Passed == true);

    public async ValueTask DisposeAsync()
    {
        disposed = true;
        if (Project.Specifications != null)
        {
            Service.Changed -= OnChange;
            Project.Kanban.Changed -= OnChange;
        }
        if (module != null)
        {
            try { await module.DisposeAsync(); }
            catch (JSDisconnectedException) { }
        }
    }
}
