using Shoggoth.Core.Agents;
using Shoggoth.Core.Roslyn;
using Shoggoth.Core.Tools;
using Shoggoth.Core.Tools.Roslyn;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// Roslyn-тулзы полки ToolGroup.Roslyn (ROSLYN.md волна 2): навигация/анализ
/// (symbol, definition, outline, class_map, references, callers, unused_usings,
/// reference_report) и безопасный рефакторинг (rename, move_type).
/// Интеграционные: гоняют реальный MSBuildWorkspace на временном солюшене
/// (паттерн RoslynServiceTests/AgentLoopRoslynDiagnosticsTests).
/// </summary>
public sealed class RoslynToolsTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "shoggoth_roslyntools_" + Guid.NewGuid().ToString("N")[..8]);

    private readonly string _csproj;
    private readonly RoslynService _service;
    private readonly RoslynToolTarget _target;

    // Фиксированные тексты: номера строк в тестах definition опираются на них.
    private const string SourceA = """
    namespace Mini
    {
        /// <summary>Основной тип.</summary>
        public class Foo
        {
            /// <summary>Прибавляет единицу.</summary>
            public int Bar(int x)
            {
                return x + 1;
            }
        }
    }
    """;

    private const string SourceB = """
    namespace Mini
    {
        public class Consumer
        {
            public int Use()
            {
                return new Foo().Bar(1);
            }
        }
    }
    """;

    public RoslynToolsTests()
    {
        Directory.CreateDirectory(_root);
        _csproj = Path.Combine(_root, "Mini.csproj");
        File.WriteAllText(_csproj, """
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <TargetFramework>net10.0</TargetFramework>
          </PropertyGroup>
        </Project>
        """);
        File.WriteAllText(Path.Combine(_root, "A.cs"), SourceA);
        File.WriteAllText(Path.Combine(_root, "B.cs"), SourceB);
        _service = new RoslynService(_csproj);
        _target = new RoslynToolTarget(_service);
    }

    private static ToolContext Context() => new() { AgentId = AgentId.New() };

    [Fact]
    public async Task Diagnostics_PropagatesCancellation_WithoutConfirmingSuccess()
    {
        var tool = new RoslynDiagnosticsTool(_target, new ToolLimitsOptions());
        var checks = new WorkerTurnChecks();
        var context = new ToolContext { AgentId = AgentId.New(), WorkerChecks = checks };
        using var stop = new CancellationTokenSource();
        stop.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => tool.ExecuteAsync("{}", context, stop.Token));
        Assert.Contains("Roslyn (решение) UNKNOWN ×1", checks.Summary());
    }

    [Fact]
    public async Task Diagnostics_TracksFileAndSolutionSeparately_AndMissingFileIsUnknown()
    {
        File.WriteAllText(Path.Combine(_root, "B.cs"), "class Broken { MissingType value; }");
        var tool = new RoslynDiagnosticsTool(_target, new ToolLimitsOptions());
        var checks = new WorkerTurnChecks();
        var context = new ToolContext { AgentId = AgentId.New(), WorkerChecks = checks };

        await tool.ExecuteAsync("""{"file_path":"A.cs"}""", context);
        await tool.ExecuteAsync("""{"file_path":"missing.cs"}""", context);
        await tool.ExecuteAsync("{}", context);

        var summary = checks.Summary();
        Assert.Contains("Roslyn (файл) PASS ×1, UNKNOWN ×1", summary);
        Assert.Contains("Roslyn (решение) FAIL ×1", summary);
        Assert.DoesNotContain("MissingType", summary);
        Assert.DoesNotContain("missing.cs", summary);
    }

    // ─────────────────────────── навигация/анализ ───────────────────────────

    [Fact]
    public async Task Symbol_FindsDeclaration_WithRangeAndDoc()
    {
        var tool = new RoslynSymbolTool(_target);
        var result = await tool.ExecuteAsync("""{"name":"Foo"}""", Context());

        Assert.Contains("namedtype", result); // Kind(symbol).ToLowerInvariant() для класса
        Assert.Contains("Mini.Foo", result);
        Assert.Contains("A.cs", result);
        Assert.Contains("Основной тип", result); // первая строка комментария над декларацией
    }

    [Fact]
    public async Task Symbol_NotFound_ReturnsHint()
    {
        var tool = new RoslynSymbolTool(_target);
        var result = await tool.ExecuteAsync("""{"name":"NoSuch"}""", Context());

        Assert.Contains("no symbol named 'NoSuch' found", result);
    }

    [Fact]
    public async Task Outline_ListsTypesAndMembers()
    {
        var tool = new RoslynOutlineTool(_target);
        var result = await tool.ExecuteAsync("""{"path":"A.cs"}""", Context());

        Assert.Contains("class Foo", result);
        Assert.Contains("method Bar(int)", result); // формат QP: типы параметров без имён
        Assert.Contains("Прибавляет единицу", result);
    }

    [Fact]
    public async Task ClassMap_BlueprintOfType()
    {
        var tool = new RoslynClassMapTool(_target);
        var result = await tool.ExecuteAsync("""{"name":"Foo"}""", Context());

        Assert.Contains("class Foo", result);
        Assert.Contains("method Bar(int)", result);
    }

    [Fact]
    public async Task References_FindsUsageInOtherFile()
    {
        var tool = new RoslynReferencesTool(_target);
        var result = await tool.ExecuteAsync("""{"name":"Bar"}""", Context());

        Assert.Contains("B.cs", result);              // использование
        Assert.Contains("new Foo().Bar(1)", result); // сниппет строки
    }

    [Fact]
    public async Task Callers_FindsCallingMethod()
    {
        var tool = new RoslynCallersTool(_target);
        var result = await tool.ExecuteAsync("""{"name":"Bar"}""", Context());

        Assert.Contains("Use", result);  // вызывающий метод
        Assert.Contains("B.cs", result);
    }

    [Fact]
    public async Task Definition_GoesToDeclaration()
    {
        var tool = new RoslynDefinitionTool(_target);
        // B.cs, строка 7: «return new Foo().Bar(1);» — Bar объявлен в A.cs.
        var result = await tool.ExecuteAsync(
            """{"path":"B.cs","line":7,"name":"Bar"}""", Context());

        Assert.Contains("A.cs", result);
        Assert.Contains("method", result);
    }

    [Fact]
    public async Task UnusedUsings_ReportsUnusedDirective()
    {
        File.WriteAllText(Path.Combine(_root, "C.cs"), """
        using System.Collections.Generic;

        namespace Mini
        {
            public class Unused
            {
                public int Value => 1;
            }
        }
        """);
        var tool = new RoslynUnusedUsingsTool(_target);
        var result = await tool.ExecuteAsync("""{}""", Context());

        Assert.Contains("C.cs", result);
        Assert.Contains("System.Collections.Generic", result);
    }

    [Fact]
    public async Task UnusedUsings_GlobalUsing_NotReported()
    {
        // global using живёт для всего проекта, а не для одного файла:
        // даже если ЭТОТ файл его не использует — отчитывать нельзя.
        File.WriteAllText(Path.Combine(_root, "C.cs"), """
        global using System.Collections.Generic;

        namespace Mini
        {
            public class Holder
            {
                public int Value => 1;
            }
        }
        """);
        var tool = new RoslynUnusedUsingsTool(_target);
        var result = await tool.ExecuteAsync("""{}""", Context());

        Assert.DoesNotContain("System.Collections.Generic", result);
    }

    [Fact]
    public async Task UnusedUsings_StaticUsing_UsedMember_NotReported()
    {
        // using static System.Math; + Max(...) в файле — using жив,
        // отчитывать его нельзя (удаление сломает сборку).
        File.WriteAllText(Path.Combine(_root, "C.cs"), """
        using static System.Math;

        namespace Mini
        {
            public class Calc
            {
                public double Value => Max(1, 2);
            }
        }
        """);
        var tool = new RoslynUnusedUsingsTool(_target);
        var result = await tool.ExecuteAsync("""{}""", Context());

        Assert.DoesNotContain("System.Math", result);
    }

    [Fact]
    public async Task UnusedUsings_AliasUsing_UsedAlias_NotReported()
    {
        // using Foo = Ns.Bar; + использование Foo — алиас нужен,
        // отчитывать его нельзя (удаление сломает сборку).
        File.WriteAllText(Path.Combine(_root, "C.cs"), """
        using Builder = System.Text.StringBuilder;

        namespace Mini
        {
            public class Holder
            {
                public int Value => new Builder().Length;
            }
        }
        """);
        var tool = new RoslynUnusedUsingsTool(_target);
        var result = await tool.ExecuteAsync("""{}""", Context());

        Assert.DoesNotContain("System.Text.StringBuilder", result);
    }

    [Fact]
    public async Task ReferenceReport_MembersMode_CountsRefs()
    {
        var tool = new RoslynReferenceReportTool(_target);
        var result = await tool.ExecuteAsync("""{"type":"Foo"}""", Context());

        Assert.Contains("reference report: Foo", result);
        Assert.Contains("Bar", result);
        Assert.Contains("summary:", result);
    }

    // ─────────────────────────── рефакторинг ───────────────────────────

    [Fact]
    public async Task Rename_UpdatesAllFiles_OnDisk()
    {
        var tool = new RoslynRenameTool(_target);
        var result = await tool.ExecuteAsync(
            """{"name":"Bar","new_name":"Baz"}""", Context());

        Assert.Contains("renamed 'Bar' → 'Baz'", result);
        Assert.Contains("diagnostics: clean", result);
        var a = await File.ReadAllTextAsync(Path.Combine(_root, "A.cs"));
        var b = await File.ReadAllTextAsync(Path.Combine(_root, "B.cs"));
        Assert.Contains("public int Baz(int x)", a);
        Assert.Contains(".Baz(1)", b);
        Assert.DoesNotContain("Bar", a);
        Assert.DoesNotContain("Bar", b);
    }

    [Fact]
    public async Task Rename_ToKeyword_Rejected_NothingChanged()
    {
        var tool = new RoslynRenameTool(_target);
        var result = await tool.ExecuteAsync(
            """{"name":"Bar","new_name":"class"}""", Context());

        Assert.Contains("keyword", result);
        // Отказ до записи: файл на диске не тронут.
        var a = await File.ReadAllTextAsync(Path.Combine(_root, "A.cs"));
        Assert.Contains("public int Bar(int x)", a);
    }

    [Fact]
    public async Task MoveType_WritesNewFile_UpdatesReferences()
    {
        var tool = new RoslynMoveTypeTool(_target);
        var result = await tool.ExecuteAsync(
            """{"name":"Foo","new_file":"D.cs","new_namespace":"Mini.Moved"}""", Context());

        Assert.Contains("moved 'Foo'", result);
        Assert.Contains("diagnostics: clean", result);
        var d = await File.ReadAllTextAsync(Path.Combine(_root, "D.cs"));
        Assert.Contains("namespace Mini.Moved", d);
        Assert.Contains("class Foo", d);
        var a = await File.ReadAllTextAsync(Path.Combine(_root, "A.cs"));
        Assert.DoesNotContain("class Foo", a);
        var b = await File.ReadAllTextAsync(Path.Combine(_root, "B.cs"));
        Assert.Contains("using Mini.Moved;", b); // неквалифицированная ссылка — using добавлен
    }

    [Fact]
    public async Task MoveType_TargetOutsideSolution_Rejected()
    {
        var tool = new RoslynMoveTypeTool(_target);
        var result = await tool.ExecuteAsync(
            """{"name":"Foo","new_file":"..\\escape.cs"}""", Context());

        Assert.Contains("вне корня солюшена", result);
        Assert.False(File.Exists(Path.Combine(_root, "..", "escape.cs")));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); }
        catch { /* best effort */ }
    }
}