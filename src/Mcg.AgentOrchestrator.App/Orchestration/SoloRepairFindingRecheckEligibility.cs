using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class SoloRepairFindingRecheckEligibility(SoloRepairRecheckScope scope)
{
    private readonly HashSet<string> _changedPaths = scope.ChangedPaths
        .Select(NormalizePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _selectedClasses = scope.Selection.TestClassNames.ToHashSet(StringComparer.Ordinal);
    private readonly bool _affectsAll = !scope.CanSuppress ||
        RepositoryChangeClassifier.Classify(scope.ChangedPaths).HasBuildSystemChanges;

    internal bool IsAffected(SoloRepairFinding finding)
    {
        if (_affectsAll) return true;
        if (_changedPaths.Count == 0) return false;

        var selector = AcceptanceTrxTestIdentityResolver.NormalizeSelector(finding.Identity);
        var methodSeparator = selector.LastIndexOf('.');
        if (methodSeparator <= 0) return true;

        var className = selector[..methodSeparator];
        return !scope.TestSources.TryGetValue(className, out var files) || files.Count == 0 ||
            files.Any(path => _changedPaths.Contains(NormalizePath(path))) ||
            _selectedClasses.Contains(className) ||
            _selectedClasses.Contains(className.Split('.', '+').Last());
    }

    private static string NormalizePath(string path) => path.Replace('\\', '/');
}
