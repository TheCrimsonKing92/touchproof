using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal sealed record AcceptanceChangedTestClassSeeds(
    HashSet<string> WholeProjects,
    HashSet<string> MappedSources,
    Dictionary<string, HashSet<string>> DeclaredClassesByProject,
    HashSet<string> HelperOnlyProjects)
{
    internal static AcceptanceChangedTestClassSeeds Classify(string worktreePath,
        ImpactReplayChangedSourceRouting routing, IReadOnlyList<string> changedPaths,
        IReadOnlyList<AcceptanceWholeProjectCheck> targets,
        Func<AcceptanceWholeProjectCheck, AcceptanceWholeProjectCheckInventory> inventoryFor)
    {
        var wholeProjects = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var mappedSources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var declaredClasses = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var helperOnlyProjects = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var check in targets)
        {
            var projectPath = Path.GetFullPath(check.Project, worktreePath);
            var project = routing.TestProjects.FirstOrDefault(item =>
                item.Path.Equals(projectPath, StringComparison.OrdinalIgnoreCase));
            var directory = Path.GetDirectoryName(projectPath)! + Path.DirectorySeparatorChar;
            HashSet<string>? inventory = null;
            AcceptanceChangedTestFileBoundary? boundary = null;
            foreach (var path in changedPaths)
            {
                var inDirectory = path.StartsWith(directory, StringComparison.OrdinalIgnoreCase);
                var inSources = project?.Sources.Contains(path, StringComparer.OrdinalIgnoreCase) == true;
                if (!inDirectory && !inSources) continue;

                var (classes, declaresNonClassType) = inDirectory && inSources && path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
                    ? ReadDeclaredTypes(path) : (Array.Empty<string>(), false);
                if (classes.Length > 0)
                {
                    mappedSources.Add(Path.GetRelativePath(worktreePath, path));
                    inventory ??= inventoryFor(check).Classes.Select(item => item.FullName).ToHashSet(StringComparer.Ordinal);
                    var present = classes.Where(inventory.Contains).ToArray();
                    if (present.Length > 0)
                    {
                        if (!declaredClasses.TryGetValue(check.Project, out var names))
                            declaredClasses.Add(check.Project, names = new(StringComparer.Ordinal));
                        names.UnionWith(present);
                    }
                    else
                    {
                        helperOnlyProjects.Add(check.Project);
                    }
                    continue;
                }

                if (declaresNonClassType)
                {
                    mappedSources.Add(Path.GetRelativePath(worktreePath, path));
                    helperOnlyProjects.Add(check.Project);
                    continue;
                }

                if (inDirectory && !path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) &&
                    (boundary ??= AcceptanceChangedTestFileBoundary.Read(projectPath)).IsBounded(path))
                    continue;

                wholeProjects.Add(check.Project);
            }
        }

        return new(wholeProjects, mappedSources, declaredClasses, helperOnlyProjects);
    }

    private static (string[] Classes, bool DeclaresNonClassType) ReadDeclaredTypes(string path)
    {
        try
        {
            var root = CSharpSourceFileRootReader.Read(path);
            if (root.GetDiagnostics().Any(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error))
                return ([], false);

            var types = root.DescendantNodes().OfType<BaseTypeDeclarationSyntax>().ToArray();
            var classes = types.OfType<ClassDeclarationSyntax>().Select(ImpactReplayTestSourceIndex.ClassName).ToArray();
            var declaresNonClassType = types.Any(type => type is RecordDeclarationSyntax or StructDeclarationSyntax
                or InterfaceDeclarationSyntax or EnumDeclarationSyntax);
            return (classes, declaresNonClassType);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ([], false);
        }
    }
}
