using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class PreTesterLaunchBudgetGuardClasses
{
    internal sealed record Entry(string TestClass, string Reason);

    internal static IReadOnlyList<Entry> Entries { get; } = Array.AsReadOnly<Entry>(
    [
        new("MultiRepositoryLandingRepairLaunchBudgetTests", "Bound aggregate git launches across landing-repair call paths."),
        new("HeavyFixtureGitLaunchReductionTests", "Enforce measured git launch baselines across heavy fixture rows."),
        new("MergeTrainWorkspaceGitLaunchBudgetTests", "Pin per-verb git launch counts across merge-train workspace operations."),
        new("GoalWorktreeEnsureLaunchBudgetTests", "Pin the total git launches for goal worktree creation and reuse.")
    ]);

    internal static (IReadOnlyList<FindingEvidenceSelection> Selections, string? TriggerPath) Select(
        string worktreePath, IReadOnlyList<string> changedPaths)
    {
        var shippingPaths = PreTesterReverseDependencySelections.ShippingSourcePaths(changedPaths);
        if (shippingPaths.Length == 0) return ([], null);

        var selections = DeveloperDeferredTestSelections.ResolveNames(
            worktreePath, Entries.Select(entry => entry.TestClass).ToArray(),
            requireUniqueSourceFile: true).Selections;
        return (selections, shippingPaths[0]);
    }

    internal static bool ContainsClass(string? testClass) =>
        Entries.Any(entry => string.Equals(entry.TestClass, testClass, StringComparison.Ordinal));
}
