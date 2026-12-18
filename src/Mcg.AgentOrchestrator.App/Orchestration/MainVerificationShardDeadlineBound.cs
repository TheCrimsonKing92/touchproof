namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class MainVerificationShardDeadlineBound
{
    internal const double PerGateFixedSeconds = 282;

    internal sealed record Result(
        IReadOnlyList<MainVerificationShard>? Plan, int ShardCount, double EstimatedSeconds, double BudgetSeconds);

    internal static Result Apply(IReadOnlyList<MainVerificationShard> plan, TimeSpan runDeadline, TimeSpan reserve,
        double perGateFixedSeconds)
    {
        var budgetTicks = (decimal)runDeadline.Ticks - reserve.Ticks;
        var budgetSeconds = (double)(budgetTicks / TimeSpan.TicksPerSecond);
        var estimatedSeconds = plan.Count * perGateFixedSeconds + plan.Sum(shard => shard.EstimatedSeconds);
        var fits = reserve >= TimeSpan.Zero && reserve < runDeadline &&
            double.IsFinite(perGateFixedSeconds) && perGateFixedSeconds >= 0 && estimatedSeconds <= budgetSeconds;
        return new(fits ? plan : null, plan.Count, estimatedSeconds, budgetSeconds);
    }
}
