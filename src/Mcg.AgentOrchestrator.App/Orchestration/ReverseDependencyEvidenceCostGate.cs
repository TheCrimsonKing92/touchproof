using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class ReverseDependencyEvidenceCostGate
{
    internal const string CheckName = RepositoryTestImpactPlanner.FocusedReverseDependentInfrastructureCheckName;

    internal static RepositoryTestImpactPlan Apply(RepositoryTestImpactPlan plan,
        Func<IReadOnlyList<string>, ReverseDependencyEvidenceCostInputs> readInputs, Action<string>? log = null)
    {
        var checks = plan.Checks.Where(RepositoryTestImpactPlanner.IsFocusedReverseDependentCheck).ToArray();
        if (checks.Length == 0) return plan;
        var selections = checks.SelectMany(check => check.TestClassSelections ?? [])
            .Distinct(StringComparer.Ordinal).ToArray();
        var inputs = checks.Any(check => check.TestClassSelections is null)
            ? ReverseDependencyEvidenceCostInputs.Unavailable("selection classes unavailable") : readInputs(selections);
        var decision = ReverseDependencyEvidenceCostRule.Evaluate(
            inputs.SelectionSeconds, inputs.FullGateSeconds, inputs.FailureRate);
        var line = inputs.UnavailableReason is { } reason
            ? $"{decision.Line} input_unavailable={reason.Replace('\r', ' ').Replace('\n', ' ')}" : decision.Line;
        (log ?? Console.WriteLine)(line);
        if (decision.Run && inputs.UnavailableReason is null) return plan;
        var (retained, kept, dropped) = ReverseDependencyBreadthBound.RetainDirectChecks(plan);
        if (dropped.Length == 0 && retained.Length == plan.Checks.Count) return plan;

        var classes = dropped.Length == 0 || (inputs.UnavailableReason is not null && kept.Length == 0)
            ? "selection classes unavailable" : string.Join(", ", dropped);
        var direct = kept.Length == 0 ? "" : $"kept_direct={string.Join(", ", kept)}; ";
        var skipped = $"reach-skipped-cost: {classes} not run before review; {direct}{line}";
        return plan with
        {
            Checks = retained,
            Summary = string.IsNullOrEmpty(plan.Summary) ? skipped : $"{plan.Summary} {skipped}"
        };
    }
}
