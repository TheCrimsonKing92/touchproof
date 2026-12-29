using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class ReverseDependencyBreadthBound
{
    internal const int MaximumSelectedClasses = 33;

    private const string DeferredMarker = "reach-deferred-breadth:";
    private static readonly string[] HubFiles =
    [
        "src/Mcg.AgentOrchestrator.Execution/Processes/GitCli.cs",
        "src/Mcg.AgentOrchestrator.Execution/Processes/PipeDrain.cs",
        "src/Mcg.AgentOrchestrator.Execution/Persistence/SqliteOrchestratorStateRepository.cs"
    ];

    internal static bool IsDeferred(RepositoryTestImpactPlan plan) =>
        plan.Summary?.Contains(DeferredMarker, StringComparison.Ordinal) == true;

    internal static RepositoryTestImpactPlan Apply(RepositoryTestImpactPlan plan, IEnumerable<string> changedPaths)
    {
        var reverseChecks = plan.Checks.Where(RepositoryTestImpactPlanner.IsFocusedReverseDependentCheck).ToArray();
        if (reverseChecks.Length == 0) return plan;

        var selectedCount = reverseChecks.SelectMany(check => check.TestClassSelections ?? [])
            .Distinct(StringComparer.Ordinal).Count();
        var changed = changedPaths.Select(NormalizePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var reasons = new List<string>();
        if (selectedCount > MaximumSelectedClasses)
            reasons.Add(FormattableString.Invariant($"selected_classes={selectedCount} exceeds bound={MaximumSelectedClasses}"));

        reasons.AddRange(HubFiles.Where(changed.Contains).Order(StringComparer.Ordinal).Select(path => $"hub_file={path}"));
        if (reasons.Count == 0) return plan;

        var (checks, kept, dropped) = RetainDirectChecks(plan);
        var deferred = $"{DeferredMarker} reverse-dependent breadth was deferred to the full gate; " +
            $"kept_direct={Names(kept)}; dropped={Names(dropped)}; reason=" +
            string.Join("; ", reasons);
        return plan with
        {
            Checks = checks,
            Summary = string.IsNullOrEmpty(plan.Summary) ? deferred : $"{plan.Summary} {deferred}"
        };
    }

    private static string Names(string[] classes) => classes.Length == 0 ? "none" : string.Join(", ", classes);

    internal static (RepositoryTestImpactCheck[] Checks, string[] Kept, string[] Dropped) RetainDirectChecks(
        RepositoryTestImpactPlan plan)
    {
        var checks = new List<RepositoryTestImpactCheck>();
        var kept = new List<string>();
        var dropped = new List<string>();
        foreach (var check in plan.Checks)
        {
            if (!RepositoryTestImpactPlanner.IsFocusedReverseDependentCheck(check))
            {
                checks.Add(check);
                continue;
            }

            var direct = RepositoryTestImpactPlanner.RetainDirectReferences(check);
            if (direct is not null)
            {
                checks.Add(direct);
                kept.AddRange(direct.TestClassSelections!);
            }
            dropped.AddRange((check.TestClassSelections ?? []).Except(direct?.TestClassSelections ?? [], StringComparer.Ordinal));
        }
        return (checks.ToArray(), kept.Distinct(StringComparer.Ordinal).ToArray(), dropped.Distinct(StringComparer.Ordinal).ToArray());
    }

    private static string NormalizePath(string path)
    {
        var normalized = path.Replace('\\', '/');
        return normalized.StartsWith("./", StringComparison.Ordinal) ? normalized[2..] : normalized;
    }
}
