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

        var changed = shippingPaths.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var matched = Entries.Select(entry => entry.TestClass)
            .Where(name => GuardClassCallPaths.LaunchBudget[name].Any(changed.Contains)).ToArray();
        if (matched.Length == 0) return ([], null);

        var selections = DeveloperDeferredTestSelections.ResolveNames(
            worktreePath, matched,
            requireUniqueSourceFile: true).Selections;
        var trigger = shippingPaths.FirstOrDefault(path => selections.Any(selection =>
            GuardClassCallPaths.LaunchBudget[selection.TestClass].Contains(path, StringComparer.OrdinalIgnoreCase)));
        return (selections, trigger);
    }

    internal static bool ContainsClass(string? testClass) =>
        Entries.Any(entry => string.Equals(entry.TestClass, testClass, StringComparison.Ordinal));
}
