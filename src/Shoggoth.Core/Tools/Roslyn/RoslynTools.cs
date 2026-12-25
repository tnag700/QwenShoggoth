using Microsoft.CodeAnalysis;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Roslyn;
using Shoggoth.Core.Tools;

namespace Shoggoth.Core.Tools.Roslyn;

/// <summary>
/// Roslyn-тулзы для анализа и рефакторинга C#-кода (ROSLYN.md волны 2-3).
/// Полка ToolGroup.Roslyn — активируется через activate_shelf/deactivate_shelf.
/// Цель — на каждый вызов (<see cref="RoslynToolTarget"/>): per-agent трек
/// (внешний проект/worktree, волна 3) либо домашний солюшен харнесса
/// (ROSLYN.md «Скоуп»). Пути в аргументах — относительные от корня целевого
/// солюшена.
/// </summary>
public static class RoslynTools
{
    public static void RegisterAll(
        InMemoryToolRegistry registry,
        RoslynToolTarget target,
        ToolLimitsOptions limits)
    {
        // Трек внешних проектов (волна 3): worktrees/чужие репозитории.
        registry.Register(new RoslynTrackTool());
        registry.Register(new RoslynUntrackTool());
        registry.Register(new RoslynProjectsTool(target));
        // Диагностика.
        registry.Register(new RoslynDiagnosticsTool(target, limits));
        // Навигация/анализ (порт QP csharp_*): символ, определение, outline,
        // чертёж типа, ссылки, вызывающие, неиспользуемые using.
        registry.Register(new RoslynSymbolTool(target));
        registry.Register(new RoslynDefinitionTool(target));
        registry.Register(new RoslynOutlineTool(target));
        registry.Register(new RoslynClassMapTool(target));
        registry.Register(new RoslynReferencesTool(target));
        registry.Register(new RoslynCallersTool(target));
        registry.Register(new RoslynUnusedUsingsTool(target));
        // Рефакторинг (безопасный: пробная компиляция до записи на диск).
        registry.Register(new RoslynRenameTool(target));
        registry.Register(new RoslynMoveTypeTool(target));
        // Пакетный репорт счётчиков ссылок (здоровье кода).
        registry.Register(new RoslynReferenceReportTool(target));
    }
}

/// <summary>
/// Диагностика: ошибки и предупреждения в файле или проекте.
/// </summary>
[Tool(ToolNames.RoslynDiagnostics,
    "Get compiler diagnostics (errors, warnings) for a C# file or project. " +
    "Provide filePath for single file diagnostics, or omit for entire project.",
    Group = ToolGroup.Roslyn)]
public sealed class RoslynDiagnosticsTool : ITool
{
    public sealed class Args
    {
        [ToolParameter("Path to C# file for diagnostics. Omit for entire project.")]
        public string? FilePath { get; set; }
    }

    private readonly RoslynToolTarget _target;
    private readonly ToolLimitsOptions _limits;

    public RoslynDiagnosticsTool(RoslynToolTarget target, ToolLimitsOptions limits)
    {
        _target = target;
        _limits = limits;
    }

    public ToolDefinition Definition { get; } = ToolSchema.From<RoslynDiagnosticsTool>();

    public async Task<string> ExecuteAsync(
        string argumentsJson,
        ToolContext context,
        CancellationToken cancellationToken = default)
    {
        using var document = ToolArguments.Parse(argumentsJson);
        var args = ToolBinding.Bind<Args>(document);
        var hasErrors = false;
        var complete = false;
        try
        {
            var (service, resolveError) = _target.Resolve(context);
            if (service is null)
            {
                return resolveError!;
            }

            var solution = await service.GetSolutionAsync(cancellationToken);
            
            // Если указан файл — диагностика только для него
            if (!string.IsNullOrWhiteSpace(args.FilePath))
            {
                var (fullPath, pathError) = RoslynToolPaths.Resolve(service, args.FilePath, "file_path");
                if (fullPath is null)
                {
                    return pathError!;
                }
                
                // Находим проект, содержащий этот файл
                Project? targetProject = null;
                foreach (var project in solution.Projects)
                {
                    foreach (var doc in project.Documents)
                    {
                        if (doc.FilePath != null && 
                            Path.GetFullPath(doc.FilePath).Equals(fullPath, StringComparison.OrdinalIgnoreCase))
                        {
                            targetProject = project;
                            break;
                        }
                    }
                    if (targetProject != null) break;
                }

                if (targetProject == null)
                {
                    return $"Error: файл не найден в решении: {args.FilePath}";
                }

                var compilation = await targetProject.GetCompilationAsync(cancellationToken);
                if (compilation == null)
                {
                    return $"Error: не удалось скомпилировать проект для {args.FilePath}";
                }

                // Фильтруем диагностику только по этому файлу
                var fileDiagnostics = compilation.GetDiagnostics(cancellationToken)
                    .Where(d => d.Location.SourceTree?.FilePath != null &&
                                Path.GetFullPath(d.Location.SourceTree.FilePath).Equals(fullPath, StringComparison.OrdinalIgnoreCase))
                    .ToList();

                hasErrors = fileDiagnostics.Any(d => d.Severity == DiagnosticSeverity.Error);
                complete = context.WorkerChecks is not null && compilation.SyntaxTrees.Any(tree =>
                    !string.IsNullOrEmpty(tree.FilePath) &&
                    Path.GetFullPath(tree.FilePath).Equals(fullPath, StringComparison.OrdinalIgnoreCase));
                return FormatDiagnostics(fileDiagnostics, args.FilePath);
            }
            else
            {
                // Вся solution — только ошибки (предупреждений может быть тысячи)
                var errors = new List<Diagnostic>();
                var compiled = 0;
                foreach (var project in solution.Projects)
                {
                    var compilation = await project.GetCompilationAsync(cancellationToken);
                    if (compilation != null)
                    {
                        errors.AddRange(compilation.GetDiagnostics(cancellationToken)
                            .Where(d => d.Severity == DiagnosticSeverity.Error));
                        hasErrors = errors.Count > 0;
                        compiled++;
                    }
                }

                complete = compiled > 0 && compiled == solution.ProjectIds.Count;
                if (errors.Count == 0)
                {
                    return "Ошибок компиляции не найдено.";
                }

                return FormatDiagnostics(errors, "проект");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return $"Error: {ex.Message}";
        }
        finally
        {
            context.WorkerChecks?.RecordDiagnostics(!string.IsNullOrWhiteSpace(args.FilePath), hasErrors, complete);
        }
    }

    private static string FormatDiagnostics(IEnumerable<Diagnostic> diagnostics, string target)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"Диагностика для: {target}");
        sb.AppendLine();

        foreach (var diag in diagnostics.Take(50)) // Ограничение на 50 штук
        {
            var severity = diag.Severity switch
            {
                DiagnosticSeverity.Error => "ERROR",
                DiagnosticSeverity.Warning => "WARNING",
                _ => "INFO"
            };
            
            var location = diag.Location;
            var file = location.SourceTree?.FilePath ?? "unknown";
            var line = location.GetLineSpan().StartLinePosition.Line + 1;
            var col = location.GetLineSpan().StartLinePosition.Character + 1;

            sb.AppendLine($"[{severity}] {file}({line},{col}): {diag.Id}");
            sb.AppendLine($"  {diag.GetMessage()}");
            sb.AppendLine();
        }

        if (diagnostics.Count() > 50)
        {
            sb.AppendLine($"... и ещё {diagnostics.Count() - 50} элементов.");
        }

        return sb.ToString();
    }
}