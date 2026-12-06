using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class RecoveryFailureSourceChangedPathResolver
{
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
        var changedPaths = landingPaths
            .Select(path => path?.Replace('\\', '/').Trim() ?? string.Empty)
            .Where(path => path.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (changedPaths.Count == 0) return false;

        var declared = new HashSet<string>(StringComparer.Ordinal);
        CollectDeclarations(sourceRoot, rootProjects, changedPaths, openCheckout(sourceRoot), declared);
        if (goalWorktree is not null)
            CollectDeclarations(goalWorktree, worktreeProjects, changedPaths, openCheckout(goalWorktree), declared);

        return identities.All(identity =>
            !string.IsNullOrWhiteSpace(identity) &&
            AcceptanceTestSourceResolver.ExtractClassName(identity) is { Length: > 0 } name && declared.Contains(name));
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

    private static void CollectDeclarations(
        string checkout,
        IReadOnlyList<string> projects,
        IReadOnlyCollection<string> changedPaths,
        AcceptanceTestSourceResolver.Request sources,
        HashSet<string> declared)
    {
        var directories = projects.Select(project => Path.GetDirectoryName(project)!).ToArray();
        foreach (var changedPath in changedPaths)
        {
            if (!changedPath.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) ||
                Path.IsPathRooted(changedPath) ||
                PathInsideCheckout(checkout, changedPath) is not { } path ||
                !directories.Any(directory => AcceptanceTestSourceResolver.IsWithinDirectory(path, directory)) ||
                !File.Exists(path))
                continue;

            // ReadSyntax excludes generated paths and parses each path at most once per checkout.
            if (sources.ReadSyntax(Path.GetRelativePath(checkout, path)) is { } syntax)
                declared.UnionWith(AcceptanceTestSourceResolver.ExtractTypeNames(syntax));
        }
    }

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
