using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Provenance = Mcg.AgentOrchestrator.App.Orchestration.PreTesterChangedFileGuardClasses.Provenance;

namespace Mcg.AgentOrchestrator.App.Orchestration;

// Topology guards declare membership on their classes, independently of symbol impact bounds.
internal static class PreTesterLiveTreeStructuralSelections
{
    internal static (IReadOnlyList<FindingEvidenceSelection> Selections, IReadOnlyList<Provenance> Provenance) Select(
        string worktreePath, IReadOnlyList<string> changedPaths, IReadOnlyList<string>? structuralPaths,
        Action<string>? progress)
    {
        var changed = changedPaths.Select(PreTesterChangedFileGuardClasses.Normalize).ToArray();
        var triggers = changed.Where(IsProjectInput)
            .Concat(changed.Where(IsGuidancePath))
            .Concat(structuralPaths is null ? changed.Where(IsTreePath) :
                structuralPaths.Select(PreTesterChangedFileGuardClasses.Normalize).Where(IsTreePath))
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).ToArray();
        if (triggers.Length == 0) return ([], []);
        if (structuralPaths is null && changed.Any(IsTreePath))
            (progress ?? Console.WriteLine)(
                $"PRE_TESTER_GUARD_SELECTED class=none kind=live-tree-structural-unavailable reason=topology-unavailable path={triggers[0]}");
        var selections = DiscoverMarkedClasses(worktreePath);
        return (selections, selections.SelectMany(selection => triggers.Select(path =>
            new Provenance(selection.TestClass, "live-tree-structural", path))).ToArray());
    }

    internal static (IReadOnlyList<FindingEvidenceSelection> Selections, IReadOnlyList<Provenance> Provenance) SelectEdited(
        string worktreePath, IReadOnlyList<string> changedPaths, IReadOnlyList<string>? structuralPaths,
        AcceptanceGateEngineSettings? settings, string mainRevision, Action<string>? progress,
        Func<string, string, IReadOnlyList<string>, IReadOnlyDictionary<string, string>?>? diffReader)
    {
        // Select already picks every marked class for topology, project input, and guidance triggers.
        if (structuralPaths is null || structuralPaths.Any(IsTreePath)) return ([], []);
        var changed = changedPaths.Select(PreTesterChangedFileGuardClasses.Normalize).ToArray();
        if (changed.Any(IsProjectInput) || changed.Any(IsGuidancePath)) return ([], []);
        var edited = changed.Except(structuralPaths.Select(PreTesterChangedFileGuardClasses.Normalize),
            StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).ToArray();
        var triggers = PreTesterStructuralEditTriggers.Select(worktreePath, mainRevision, edited, progress, diffReader);
        if (triggers.Length == 0) return ([], []);

        var selections = DiscoverMarkedClasses(worktreePath)
            .Where(item => triggers.Any(trigger => trigger.Class == item.TestClass))
            .Select(item => settings is not null &&
                GoalAcceptanceVerifier.TryResolveFocusedEvidenceProject(item.TestProject, settings, out var project)
                    ? item with { TestProject = GoalAcceptanceVerifier.ProjectLabel(project) } : item)
            .ToArray();
        var provenance = triggers.Where(trigger => selections.Any(item => item.TestClass == trigger.Class)).ToArray();
        return (selections, provenance);
    }

    internal static bool IsTreePath(string path)
    {
        path = PreTesterChangedFileGuardClasses.Normalize(path);
        return path.StartsWith("src/", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("tests/", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsProjectInput(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".csproj" or ".sln" or ".slnx" ||
        Path.GetFileName(path).StartsWith("Directory.Build.", StringComparison.OrdinalIgnoreCase) ||
        path.Equals("config/acceptance-manifest.json", StringComparison.OrdinalIgnoreCase);

    private static bool IsGuidancePath(string normalizedPath) =>
        normalizedPath.Equals("AGENTS.md", StringComparison.OrdinalIgnoreCase) ||
        normalizedPath.Equals("CLAUDE.md", StringComparison.OrdinalIgnoreCase) ||
        normalizedPath.Equals("README.md", StringComparison.OrdinalIgnoreCase) ||
        (normalizedPath.StartsWith("docs/", StringComparison.OrdinalIgnoreCase) &&
            Path.GetExtension(normalizedPath).Equals(".md", StringComparison.OrdinalIgnoreCase));

    internal static IReadOnlyList<FindingEvidenceSelection> DiscoverMarkedClasses(string worktreePath)
    {
        var root = Path.Combine(worktreePath, "tests");
        if (!Directory.Exists(root)) return [];
        var projects = DeclaredTestProjectInventory.Registered
            .Where(project => File.Exists(Path.Combine(worktreePath, project.Path))).ToArray();
        var markedProjects = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var path in DeveloperDeferredTestSelections.EnumerateSourceFiles(root))
        {
            var text = File.ReadAllText(path);
            if (!text.Contains("LiveTreeStructural", StringComparison.Ordinal)) continue;
            var syntax = CSharpSyntaxTree.ParseText(text);
            if (syntax.GetDiagnostics().Any(item => item.Severity == DiagnosticSeverity.Error))
                throw new InvalidDataException($"Cannot discover live-tree structural attributes in '{path}'.");
            var relativePath = Path.GetRelativePath(worktreePath, path).Replace('\\', '/');
            var assemblyName = DeclaredTestProjectCatalog.OwningProject(relativePath, projects)?.AssemblyName;
            foreach (var declaration in syntax.GetRoot().DescendantNodes().OfType<ClassDeclarationSyntax>())
            {
                if (declaration.AttributeLists.SelectMany(list => list.Attributes).Any(attribute =>
                    attribute.Name switch
                    {
                        IdentifierNameSyntax name => IsMarker(name.Identifier.ValueText),
                        QualifiedNameSyntax name => IsMarker(name.Right.Identifier.ValueText),
                        AliasQualifiedNameSyntax name => IsMarker(name.Name.Identifier.ValueText),
                        _ => false
                    }))
                {
                    var name = declaration.Identifier.ValueText;
                    if (!markedProjects.TryAdd(name, assemblyName) && markedProjects[name] != assemblyName)
                        throw new InvalidDataException("Cannot resolve live-tree structural classes: " + name);
                }
            }
        }
        var resolved = DeveloperDeferredTestSelections.ResolveNames(worktreePath, markedProjects.Keys.Order().ToArray(),
            requireUniqueSourceFile: true);
        if (resolved.NotRun.Count != 0)
            throw new InvalidDataException("Cannot resolve live-tree structural classes: " + string.Join(",", resolved.NotRun));
        return resolved.Selections.Select(selection => selection with
        {
            TestProject = markedProjects[selection.TestClass] ?? selection.TestProject
        }).ToArray();
    }

    private static bool IsMarker(string name) => name is "LiveTreeStructural" or "LiveTreeStructuralAttribute";
}
