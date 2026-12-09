using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal readonly record struct SoloRepairRecheckDecision(
    bool Affected, string Reason, string? ChangedPath = null, string? Detail = null,
    IReadOnlyList<string>? ChangedPaths = null);

internal sealed class SoloRepairFindingRecheckEligibility(SoloRepairRecheckScope scope)
{
    private readonly HashSet<string> _changedPaths = scope.ChangedPaths
        .Select(NormalizePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _selectedClasses = scope.Selection.TestClassNames.ToHashSet(StringComparer.Ordinal);
    private readonly bool _buildSystemChanged = RepositoryChangeClassifier.Classify(scope.ChangedPaths).HasBuildSystemChanges;

    internal bool IsAffected(SoloRepairFinding finding) => Decide(finding).Affected;

    internal SoloRepairRecheckDecision Decide(SoloRepairFinding finding,
        Func<IReadOnlyList<string>, IReadOnlySet<string>>? selectClasses = null)
    {
        if (_buildSystemChanged) return new(true, "build-system-change");
        if (!scope.CanSuppress)
        {
            var path = PathFromReason(scope.Reason, "abandoned:changed-file-unmapped:") ??
                PathFromReason(scope.Reason, "abandoned:support-full-run:");
            return new(true, "unmapped-path", path, scope.Reason);
        }
        if (_changedPaths.Count == 0) return new(false, "no-hit");

        var selector = AcceptanceTrxTestIdentityResolver.NormalizeSelector(finding.Identity);
        var methodSeparator = selector.LastIndexOf('.');
        if (methodSeparator <= 0) return new(true, "unmapped-path", Detail: selector);

        var className = selector[..methodSeparator];
        if (!scope.TestSources.TryGetValue(className, out var files) || files.Count == 0)
            return new(true, "unmapped-path", Detail: className);
        foreach (var path in files)
        {
            if (_changedPaths.TryGetValue(NormalizePath(path), out var changedPath))
                return new(true, "closure-hit", changedPath);
        }
        if (scope.ProjectClosureHits.TryGetValue(className, out var projectHit))
            return new(true, "closure-hit", projectHit.Path, $"test-project:{projectHit.Owner}");

        var shortName = className.Split('.', '+').Last();
        bool SelectsFinding(IReadOnlySet<string> classes) => classes.Contains(className) || classes.Contains(shortName);
        if (SelectsFinding(_selectedClasses))
        {
            var paths = _changedPaths.Order(StringComparer.Ordinal).ToArray();
            if (selectClasses is not null)
                paths = NarrowClosureHit(paths, subset => SelectsFinding(selectClasses(subset)));

            return paths.Length == 1
                ? new(true, "closure-hit", paths[0], $"selected-class:{className}")
                : new(true, "closure-hit", Detail: $"selected-class:{className}", ChangedPaths: paths);
        }
        return new(false, "no-hit");
    }

    private static string[] NarrowClosureHit(string[] paths, Func<string[], bool> selectsFinding)
    {
        // Replay disjoint halves until a file accounts for the hit. Keep the verified input set
        // when the full selection cannot be reproduced from either half alone.
        while (paths.Length > 1)
        {
            var mid = paths.Length / 2;
            var left = paths[..mid];
            if (selectsFinding(left))
            {
                paths = left;
                continue;
            }
            var right = paths[mid..];
            if (!selectsFinding(right)) break;
            paths = right;
        }
        return paths;
    }

    private static string? PathFromReason(string reason, string prefix) =>
        reason.StartsWith(prefix, StringComparison.Ordinal) ? reason[prefix.Length..] : null;

    private static string NormalizePath(string path) => path.Replace('\\', '/');
}
