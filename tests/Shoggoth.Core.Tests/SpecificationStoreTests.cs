using Shoggoth.Core.Board;
using Shoggoth.Core.Agents;
using Shoggoth.Core.Tools;
using Shoggoth.Core.Tools.Management;
using Shoggoth.Core.Specifications;
using Shoggoth.Infrastructure.Storage;
using BoardStatus = Shoggoth.Core.Board.TaskStatus;
using static Shoggoth.Core.Specifications.SpecKind;

namespace Shoggoth.Core.Tests;

public sealed class SpecificationStoreTests
{
    [Fact]
    public void G6_BackupCannotAdoptAReusedTaskNumber()
    {
        using var f = new SpecFixture();
        f.Save(f.Doc);
        f.Save(f.Edit("New"));
        File.Move(f.Path, f.Path + ".bad");
        f.Board.Save(new TaskCard { Id = "T-1", CreatedAt = DateTimeOffset.UtcNow.AddDays(1) });
        Assert.Throws<InvalidDataException>(() => f.Open().PreviewBackup(0));
        Assert.False(File.Exists(f.Path));
    }

    [Fact]
    public void G5_StaleHostCannotCreateTheProjectRoot()
    {
        using var f = new SpecFixture();
        var root = Directory.CreateTempSubdirectory("spec-closed-");
        try
        {
            var service = new SpecificationService("gone", f.Kanban, new JsonSpecificationStore(root.FullName), action => action());
            service.Apply(service.Preview(0, f.Doc));
            var pending = service.Preview(1, f.Edit("New"));
            root.Delete(true);
            Assert.Throws<DirectoryNotFoundException>(() => service.Apply(pending));
            Assert.False(Directory.Exists(root.FullName));
        }
        finally { if (Directory.Exists(root.FullName)) root.Delete(true); }
    }

    [Fact]
    public void G5_ClosedStoreNeverRecreatesDeletedDirectoryDuringPreparation()
    {
        using var f = new SpecFixture();
        var directory = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(f.Path)!, "gone");
        Directory.CreateDirectory(directory);
        var service = new SpecificationService("gone", f.Kanban, new JsonSpecificationStore(directory),
            action =>
            {
                if (!f.Active) throw new InvalidOperationException();
                action();
                f.Active = false;
                Directory.Delete(directory, recursive: true);
            });
        var plan = service.Preview(0, f.Doc);
        Assert.Throws<DirectoryNotFoundException>(() => service.Apply(plan));
        Assert.False(Directory.Exists(directory));
        Assert.Equal(0, service.Snapshot.Revision);
    }

    [Fact]
    public void G2_UnknownFormatAfterPreviewIsNotOverwritten()
    {
        using var f = new SpecFixture();
        f.Save(f.Doc);
        var preview = f.Service.Preview(1, f.Edit("New"));
        const string replacement = """{"format":342}""";
        File.WriteAllText(f.Path, replacement);
        Assert.Throws<InvalidOperationException>(() => f.Service.Apply(preview));
        Assert.Equal(replacement, File.ReadAllText(f.Path));
        Assert.Equal(1, f.Service.Snapshot.Revision);
    }

    [Fact]
    public void G5_ConcurrentDraftsAndChangedTaskIdentity()
    {
        using var f = new SpecFixture();
        var service = f.Service;
        var a = service.Preview(0, f.Doc);
        var b = service.Preview(0, f.Edit("Other"));
        var errors = new System.Collections.Concurrent.ConcurrentQueue<Exception>();
        Parallel.ForEach(new[] { a, b }, draft =>
        {
            try { service.Apply(draft); }
            catch (Exception ex) { errors.Enqueue(ex); }
        });
        Assert.IsType<InvalidOperationException>(Assert.Single(errors));
        Assert.Equal(1, service.Snapshot.Revision);
        var pending = service.Preview(1, f.Edit("Latest"));
        f.Board.Delete("T-1");
        Assert.Throws<InvalidOperationException>(() => service.Apply(pending));
        Assert.Throws<InvalidDataException>(() => service.PreviewImport(1, SpecJson.Export(f.Doc)));
        Assert.Equal(1, f.Open().Snapshot.Revision);
    }

    [Fact]
    public void G6_BackupNeedsFreshPreviewAndCannotImportOldProofOrPermissions()
    {
        using var f = new SpecFixture();
        f.Save(f.Doc);
        f.Service.SetAgentRead(1, true);
        f.Save(f.Edit("New"));
        File.Move(f.Path, f.Path + ".damaged");
        var restored = f.Open();
        var preview = restored.PreviewBackup(0);
        Assert.False(File.Exists(f.Path));
        restored.Apply(preview);
        Assert.True(restored.Snapshot.Revision > 2);
        Assert.False(restored.Snapshot.AgentRead);
        Assert.Equal("60 s", f.Open().Snapshot.Document.Nodes[0].Title);
    }

    [Fact]
    public async Task G5_ProjectAndProfileMustBothPermitReading()
    {
        using var f = new SpecFixture();
        f.Save(f.Doc);
        var profile = new AgentProfile { Id = "worker" };
        var context = new ToolContext { AgentId = AgentId.New() };
        var tool = new ReadSpecificationsTool(f.Service, _ => profile);
        var registry = new InMemoryToolRegistry();
        registry.Register(tool);
        Assert.DoesNotContain(tool.Definition, registry.Definitions);
        const string query = """{"task_id":"T-1"}""";
        Assert.DoesNotContain("Elapsed", await tool.ExecuteAsync(query, context));
        f.Service.SetAgentRead(1, true);
        Assert.Contains(tool.Definition, registry.Definitions);
        Assert.Contains("Elapsed", await tool.ExecuteAsync(query, context));
        Assert.Contains("Elapsed", await tool.ExecuteAsync("""{"id":"K"}""", context));
        Assert.Contains("Elapsed", await tool.ExecuteAsync("""{"query":"elapsed"}""", context));
        profile.DeniedTools.Add(tool.Definition.Name);
        Assert.DoesNotContain("Elapsed", await tool.ExecuteAsync(query, context));
        profile.DeniedTools.Clear();
        f.Active = false;
        Assert.DoesNotContain("Elapsed", await tool.ExecuteAsync(query, context));
        f.Active = true;
        f.Service.SetAgentRead(2, false);
        Assert.DoesNotContain(tool.Definition, registry.Definitions);
        Assert.DoesNotContain("Elapsed", await tool.ExecuteAsync(query, context));
    }

    [Fact]
    public void G2_PreviewIsBoundToBytesAndVersion_IdempotentAndAllOrNothing()
    {
        using var f = new SpecFixture();
        var service = f.Service;
        var json = SpecJson.Export(f.Doc);
        var preview = service.PreviewImport(0, json);
        Assert.Throws<InvalidOperationException>(() => service.Apply(preview, json + " "));
        Assert.False(File.Exists(f.Path));
        service.Apply(preview, json);
        service.Apply(preview, json);
        service.Apply(service.PreviewImport(1, json), json);
        Assert.Equal(1, service.Snapshot.Revision);
        Assert.Throws<InvalidDataException>(() => service.Preview(1, f.Doc with { Nodes = f.Doc.Nodes.RemoveAt(0) }));
        Assert.Equal(1, f.Open().Snapshot.Revision);
    }

    [Fact]
    public void G5_StaleWriter_OtherContainer_ReplacementFailureAndDeletion()
    {
        using var f = new SpecFixture();
        var service = f.Service;
        var other = f.Open();
        var first = service.Preview(0, f.Doc);
        var stale = other.Preview(0, f.Doc);
        Assert.Throws<InvalidOperationException>(() => other.Apply(first));
        service.Apply(first);
        Assert.Throws<InvalidOperationException>(() => other.Apply(stale));
        var edit = service.Preview(1, f.Edit("New"));
        var old = File.ReadAllText(f.Path);
        Directory.CreateDirectory(f.Path + ".bak");
        Assert.ThrowsAny<Exception>(() => service.Apply(edit));
        Assert.Equal(old, File.ReadAllText(f.Path));
        Assert.Equal(1, service.Snapshot.Revision);
        f.Active = false;
        Directory.Delete(f.Path + ".bak");
        Assert.Throws<InvalidOperationException>(() => service.Apply(edit));
        Assert.Equal(old, File.ReadAllText(f.Path));
    }

    [Fact]
    public void G6_CorruptOrUnknownFileIsNeverSilentlyReplaced()
    {
        using var f = new SpecFixture();
        f.Save(f.Doc);
        f.Save(f.Edit("New"));
        Assert.True(File.Exists(f.Path + ".bak"));
        foreach (var bytes in new[] { "{", """{"format":95}""" })
        {
            File.WriteAllText(f.Path, bytes);
            var service = f.Open();
            Assert.NotNull(service.Error);
            Assert.Throws<InvalidOperationException>(() => service.Preview(0, f.Doc));
            Assert.Equal(bytes, File.ReadAllText(f.Path));
        }
    }
}

internal sealed class SpecFixture : IDisposable
{
    private readonly DirectoryInfo dir = Directory.CreateTempSubdirectory("spec-");
    private readonly FileEventLog events;
    public JsonTaskBoard Board { get; }
    public KanbanService Kanban { get; }
    public SpecificationService Service { get; }
    public bool Active { get; set; } = true;
    public string Path => System.IO.Path.Combine(dir.FullName, "board", "specification.json");
    public readonly SpecTest Test = new("T-1", "tests/A.cs", "B.Wait");
    public SpecDocument Doc => Edit("60 s");

    public SpecDocument Edit(string title) => new(1, [
        new("S", Specification, title),
        new("R", Requirement, "Timeout") { Parent = "S" },
        new("K", Criterion, "Elapsed") { Parent = "R", Tests = [Test] },
        new("X", Specification, "Other")
    ]);

    public SpecFixture()
    {
        var store = new JsonFileStore(dir.FullName);
        events = new FileEventLog(store);
        Board = new JsonTaskBoard(store);
        Kanban = new KanbanService(Board, events);
        Kanban.Create("Task");
        Kanban.Move("T-1", BoardStatus.Review, "human");
        Service = Open();
    }

    public SpecificationService Open() => new("project", Kanban, new JsonSpecificationStore(dir.FullName),
        action => { if (!Active) throw new InvalidOperationException(); action(); });

    public void Save(SpecDocument doc) => Service.Apply(Service.Preview(Service.Snapshot.Revision, doc));

    public void Dispose()
    {
        events.Dispose();
        dir.Delete(true);
    }
}
