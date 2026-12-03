using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class PreTesterLaunchBudgetGuardClasses
{
    internal static IReadOnlyList<LaunchBudgetGuardClasses.Entry> Entries => LaunchBudgetGuardClasses.Entries;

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
