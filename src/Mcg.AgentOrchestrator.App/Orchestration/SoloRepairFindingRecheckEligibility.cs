using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal readonly record struct SoloRepairRecheckDecision(
    bool Affected, string Reason, string? ChangedPath = null, string? Detail = null);

internal sealed class SoloRepairFindingRecheckEligibility(SoloRepairRecheckScope scope)
{
    private readonly HashSet<string> _changedPaths = scope.ChangedPaths
        .Select(NormalizePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _selectedClasses = scope.Selection.TestClassNames.ToHashSet(StringComparer.Ordinal);
    private readonly bool _buildSystemChanged = RepositoryChangeClassifier.Classify(scope.ChangedPaths).HasBuildSystemChanges;

    internal bool IsAffected(SoloRepairFinding finding) => Decide(finding).Affected;

    internal SoloRepairRecheckDecision Decide(SoloRepairFinding finding)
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
        if (_selectedClasses.Contains(className) || _selectedClasses.Contains(className.Split('.', '+').Last()))
        {
            // The selector reports the union for the diff. A single input path identifies the source of the hit.
            var changedPath = _changedPaths.Count == 1 ? _changedPaths.Single() : null;
            return new(true, "closure-hit", changedPath, $"selected-class:{className}");
        }
        return new(false, "no-hit");
    }

    private static string? PathFromReason(string reason, string prefix) =>
        reason.StartsWith(prefix, StringComparison.Ordinal) ? reason[prefix.Length..] : null;

    private static string NormalizePath(string path) => path.Replace('\\', '/');
}
