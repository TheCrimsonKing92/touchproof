namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class MainVerificationShardDeadlineBound
{
    internal const double PerGateFixedSeconds = 282;

    internal sealed record Result(
        IReadOnlyList<MainVerificationShard>? Plan, int ShardCount, double LargestShardSeconds, double BudgetSeconds);

    internal static Result Apply(IReadOnlyList<MainVerificationShard> plan, TimeSpan runDeadline, TimeSpan reserve,
        double perGateFixedSeconds)
    {
        var budgetTicks = (decimal)runDeadline.Ticks - reserve.Ticks;
        var budgetSeconds = (double)(budgetTicks / TimeSpan.TicksPerSecond);
        var largestShardSeconds = plan.Count == 0 ? 0 : double.NegativeInfinity;
        // EstimatedSeconds is the predicted wall time of the shard's largest lane.
        foreach (var shard in plan)
            largestShardSeconds = Math.Max(largestShardSeconds, perGateFixedSeconds + shard.EstimatedSeconds);

        var fits = reserve >= TimeSpan.Zero && reserve < runDeadline &&
            double.IsFinite(perGateFixedSeconds) && perGateFixedSeconds >= 0 && largestShardSeconds <= budgetSeconds;
        return new(fits ? plan : null, plan.Count, largestShardSeconds, budgetSeconds);
    }
}
