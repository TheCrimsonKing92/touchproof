using Mcg.AgentOrchestrator.Core;
using static Mcg.AgentOrchestrator.Infrastructure.GoalAcceptanceVerifier;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal static class FocusedEvidenceNestedProjectClassSelection
{
    internal static bool ProjectContainsClass(string worktreePath, string project, string className, FocusedEvidenceSourceIndex? sourceIndex = null)
    {
        // An external link makes a class selectable explicitly, but its directory owns umbrella routing.
        var directory = Path.GetDirectoryName(Path.GetFullPath(Path.Combine(worktreePath, project)))!;
        var prefix = Path.EndsInDirectorySeparator(directory) ? directory : directory + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return FocusedEvidenceRequestResolver.FindFocusedEvidenceClassFiles(worktreePath, project, className, sourceIndex).Any(path =>
            Path.GetFullPath(path).StartsWith(prefix, comparison) &&
            RepositoryProjectOwnership.FindNestedProjectFile(worktreePath, directory, path) is null);
    }

    internal static IEnumerable<string> ExcludeFixtureClasses(string worktreePath, string project, IEnumerable<string> classNames)
    {
        var sources = ReadDeclarations(worktreePath, project);
        return classNames.Where(className =>
            FindNestedOwner(worktreePath, project, sources, className, preserveExtractedProjects: true) is null);
    }

    internal static List<(string Target, string Project, FocusedEvidenceFilter? Filter)> Apply(
        string worktreePath,
        IReadOnlyList<(string Target, string Project, FocusedEvidenceFilter? Filter)> validated,
        IReadOnlyList<FocusedEvidenceDroppedSelection> priorDrops,
        out IReadOnlyList<FocusedEvidenceDroppedSelection> dropped, FocusedEvidenceSourceIndex? sourceIndex = null)
    {
        sourceIndex = FocusedEvidenceSourceIndex.For(worktreePath, sourceIndex);
        var result = new List<(string Target, string Project, FocusedEvidenceFilter? Filter)>();
        var omissions = new List<FocusedEvidenceDroppedSelection>(priorDrops);
        var discoveries = new Dictionary<string, SourceDeclarations[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in validated)
        {
            if (item.Filter is not { } filter)
            {
                result.Add(item);
                continue;
            }

            if (!discoveries.TryGetValue(item.Project, out var sources))
                discoveries[item.Project] = sources = ReadDeclarations(worktreePath, item.Project, sourceIndex);

            var retained = new List<FocusedEvidenceFilterToken>();
            foreach (var token in filter.Tokens)
            {
                var owner = IsPositive(token)
                    ? FindNestedOwner(worktreePath, item.Project, sources, token.ContainingClass)
                    : null;
                if (owner is null)
                    retained.Add(token);
                else
                    omissions.Add(new(item.Target, item.Project, token.Value, [$"owned-by-nested-project:{owner}"]));
            }

            if (retained.Count == filter.Tokens.Count)
                result.Add(item);
            // Repeated positives of one kind are ORed. Every original positive group must
            // survive because different kinds are ANDed together.
            else if (filter.Tokens.Where(IsPositive).Select(token => token.Kind).Distinct()
                .All(kind => retained.Any(token => token.Kind == kind)))
                result.Add((item.Target, item.Project, filter with { Tokens = retained,
                    CanonicalText = FocusedEvidenceRequestResolver.CanonicalLaunchFilter(retained) }));
        }

        dropped = omissions;
        return result;
    }

    private static bool IsPositive(FocusedEvidenceFilterToken token) =>
        token.Kind is FocusedEvidenceTokenKind.Class or FocusedEvidenceTokenKind.Method;

    private static SourceDeclarations[] ReadDeclarations(string worktreePath, string project, FocusedEvidenceSourceIndex? sourceIndex = null)
    {
        try
        {
            sourceIndex = FocusedEvidenceSourceIndex.For(worktreePath, sourceIndex);
            return sourceIndex.CompileItems(project)
                .Select(path => new SourceDeclarations(path, sourceIndex.Facts(path)))
                .ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static string? FindNestedOwner(
        string worktreePath, string project, SourceDeclarations[] sources, string containingClass,
        bool preserveExtractedProjects = false)
    {
        var projectDirectory = Path.GetDirectoryName(project)!;
        string? firstOwner = null;
        foreach (var source in sources)
        {
            // Launch filters can match a substring, so a parent-owned match keeps the selector.
            if (!source.Facts.Types.Any(type => type.QualifiedName.Contains(containingClass, StringComparison.OrdinalIgnoreCase)))
                continue;

            var owner = RepositoryProjectOwnership.FindNestedProjectFile(worktreePath, projectDirectory, source.Path);
            if (owner is null || (preserveExtractedProjects && RepositoryProjectOwnership.IsExtractedInfrastructureProject(owner)))
                return null;
            firstOwner ??= owner;
        }

        return firstOwner;
    }

    private sealed record SourceDeclarations(string Path, FocusedEvidenceDeclarationFacts Facts);
}
