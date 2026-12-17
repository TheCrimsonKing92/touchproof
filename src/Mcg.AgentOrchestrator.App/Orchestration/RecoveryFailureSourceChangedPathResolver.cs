using System.Collections.Immutable;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class RecoveryFailureSourceChangedPathResolver
{
    internal sealed record ChangedDeclarations(
        ImmutableArray<string> Paths,
        ImmutableArray<FileDeclarations> RootFiles,
        ImmutableArray<FileDeclarations> WorktreeFiles);

    internal readonly record struct FileDeclarations(string Path, ImmutableArray<string> TypeNames);

    internal static string[] ResolveProjects(string checkout, IReadOnlyList<FindingEvidenceSelection> selections) =>
        selections.Select(selection => ResolveProject(checkout, selection.TestProject))
            .OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    internal static bool EveryIdentityDeclaredInChangedFiles(
        string sourceRoot,
        string? goalWorktree,
        IReadOnlyList<string> rootProjects,
        IReadOnlyList<string> worktreeProjects,
        IReadOnlyList<string> landingPaths,
        IReadOnlyList<string> identities,
        Func<string, AcceptanceTestSourceResolver.Request> openCheckout)
    {
        var changedPaths = NormalizeChangedPaths(landingPaths);
        if (changedPaths.Count == 0) return false;

        var declared = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in ReadDeclarations(sourceRoot, changedPaths, openCheckout(sourceRoot), ProjectDirectories(rootProjects)))
            declared.UnionWith(file.TypeNames);
        if (goalWorktree is not null)
        {
            foreach (var file in ReadDeclarations(goalWorktree, changedPaths, openCheckout(goalWorktree), ProjectDirectories(worktreeProjects)))
                declared.UnionWith(file.TypeNames);
        }

        return EveryIdentityDeclared(identities, declared);
    }

    internal static ChangedDeclarations CollectChangedDeclarations(
        string sourceRoot,
        string? goalWorktree,
        IReadOnlyList<string> landingPaths,
        Func<string, AcceptanceTestSourceResolver.Request> openCheckout)
    {
        var changedPaths = NormalizeChangedPaths(landingPaths);
        if (changedPaths.Count == 0) return new([], [], []);

        // Collect all eligible files so another project selection can use the same revision pair.
        var rootFiles = ReadDeclarations(sourceRoot, changedPaths, openCheckout(sourceRoot)).ToImmutableArray();
        var worktreeFiles = goalWorktree is null ? []
            : ReadDeclarations(goalWorktree, changedPaths, openCheckout(goalWorktree)).ToImmutableArray();
        return new([.. changedPaths], rootFiles, worktreeFiles);
    }

    internal static bool EveryIdentityDeclared(
        ChangedDeclarations declarations,
        IReadOnlyList<string> rootProjects,
        IReadOnlyList<string> worktreeProjects,
        IReadOnlyList<string> identities)
    {
        if (declarations.Paths.IsEmpty) return false;

        var declared = new HashSet<string>(StringComparer.Ordinal);
        AddProjectDeclarations(declarations.RootFiles, ProjectDirectories(rootProjects), declared);
        AddProjectDeclarations(declarations.WorktreeFiles, ProjectDirectories(worktreeProjects), declared);
        return EveryIdentityDeclared(identities, declared);
    }

    private static bool EveryIdentityDeclared(IReadOnlyList<string> identities, HashSet<string> declared) =>
        identities.All(identity =>
            !string.IsNullOrWhiteSpace(identity) &&
            AcceptanceTestSourceResolver.ExtractClassName(identity) is { Length: > 0 } name && declared.Contains(name));

    private static HashSet<string> NormalizeChangedPaths(IReadOnlyList<string> landingPaths) =>
        landingPaths.Select(path => path?.Replace('\\', '/').Trim() ?? string.Empty)
            .Where(path => path.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    internal static string[] ExistingChangedPaths(string checkout, IReadOnlyList<string> landingPaths) =>
        NormalizeChangedPaths(landingPaths).Where(path =>
            !Path.IsPathRooted(path) && PathInsideCheckout(checkout, path) is { } absolutePath &&
            File.Exists(absolutePath)).ToArray();

    private static string[] ProjectDirectories(IReadOnlyList<string> projects) =>
        projects.Select(project => Path.GetDirectoryName(project)!).ToArray();

    private static void AddProjectDeclarations(
        ImmutableArray<FileDeclarations> files, string[] directories, HashSet<string> declared)
    {
        foreach (var file in files)
        {
            if (IsInProject(file.Path, directories))
                declared.UnionWith(file.TypeNames);
        }
    }

    private static string? ResolveProject(string checkout, string project)
    {
        if (string.IsNullOrWhiteSpace(project)) return null;
        var path = project.Trim().Replace('\\', '/');
        if (!path.Contains('/'))
        {
            // Focused evidence can carry a project label in place of its path.
            if (GoalAcceptanceVerifier.TryResolveFocusedEvidenceProject(path, out var resolved))
                path = resolved;
            else
                path = AcceptancePolicyShardPlanner.ProjectTopology.Keys.FirstOrDefault(candidate =>
                    AcceptancePolicyShardPlanner.IsExtractedInfrastructureProject(candidate) &&
                    GoalAcceptanceVerifier.ProjectLabel(candidate).Equals(path, StringComparison.OrdinalIgnoreCase)) ?? path;
        }
        return Path.GetExtension(path).Equals(".csproj", StringComparison.OrdinalIgnoreCase)
            ? PathInsideCheckout(checkout, path)
            : null;
    }

    private static IEnumerable<FileDeclarations> ReadDeclarations(
        string checkout,
        IReadOnlyCollection<string> changedPaths,
        AcceptanceTestSourceResolver.Request sources,
        string[]? directories = null)
    {
        foreach (var changedPath in changedPaths)
        {
            if (!changedPath.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) ||
                Path.IsPathRooted(changedPath) ||
                PathInsideCheckout(checkout, changedPath) is not { } path ||
                (directories is not null && !IsInProject(path, directories)) ||
                !File.Exists(path))
                continue;

            // ReadSyntax excludes generated paths and parses each path at most once per checkout.
            if (sources.ReadSyntax(Path.GetRelativePath(checkout, path)) is { } syntax)
                yield return new(path, AcceptanceTestSourceResolver.ExtractTypeNames(syntax).ToImmutableArray());
        }
    }

    private static bool IsInProject(string path, string[] directories) =>
        directories.Any(directory => AcceptanceTestSourceResolver.IsWithinDirectory(path, directory));

    private static string? PathInsideCheckout(string checkout, string path)
    {
        try
        {
            var absolutePath = Path.GetFullPath(path, checkout);
            return AcceptanceTestSourceResolver.IsWithinDirectory(absolutePath, checkout) ? absolutePath : null;
        }
        catch (Exception ex) when (AcceptanceTestSourceResolver.IsResolutionFailure(ex))
        {
            return null;
        }
    }
}
