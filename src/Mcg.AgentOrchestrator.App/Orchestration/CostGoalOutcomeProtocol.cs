namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class CostGoalOutcomeProtocol
{
    internal static string Sentence { get; } =
        "The orchestrator judges this outcome after landing from recorded data against the baseline stored at filing, " +
        $"over a window counted in {string.Join(", ", CostGoalOutcomeMetric.WindowUnits)}, " +
        $"using the {CostGoalOutcomeMetric.MedianStatistic} (the {CostGoalOutcomeMetric.MeanStatistic} for " +
        $"{string.Join(", ", CostGoalOutcomeMetric.MetricNames.Where(name =>
            CostGoalOutcomeMetric.StatisticFor(name) == CostGoalOutcomeMetric.MeanStatistic))}), " +
        "with measurement outside the acceptance criteria and no evidence collected for it during the work.";
}
