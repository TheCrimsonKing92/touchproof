using Mcg.AgentOrchestrator.App.Orchestration;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

// Parallel-safe: pure calculations on local plans.
public sealed class MainVerificationShardDeadlineBoundTests
{
    [Theory]
    [InlineData(35.75, true)]
    [InlineData(36, true)]
    [InlineData(36.25, false)]
    public void Apply_UsesClassCostsAndFixedCostForEveryShard(double secondShardSeconds, bool fits)
    {
        MainVerificationShard[] plan = [new(["Example.FirstTests"], 100), new(["Example.SecondTests"], secondShardSeconds)];

        var result = MainVerificationShardDeadlineBound.Apply(plan, TimeSpan.FromSeconds(760), TimeSpan.FromSeconds(60),
            MainVerificationShardDeadlineBound.PerGateFixedSeconds);

        Assert.Equal(2, result.ShardCount);
        Assert.Equal(664 + secondShardSeconds, result.EstimatedSeconds);
        Assert.Equal(700d, result.BudgetSeconds);
        if (fits)
            Assert.Same(plan, result.Plan);
        else
            Assert.Null(result.Plan);
    }

    [Fact]
    public void Apply_AtFractionalBudget_ReturnsTheOriginalPlan()
    {
        MainVerificationShard[] plan = [new(["Example.FirstTests"], 0.2)];

        var result = MainVerificationShardDeadlineBound.Apply(plan, TimeSpan.FromMilliseconds(1200),
            TimeSpan.FromSeconds(1), perGateFixedSeconds: 0);

        Assert.Equal(0.2, result.BudgetSeconds);
        Assert.Same(plan, result.Plan);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(60)]
    [InlineData(61)]
    public void Apply_InvalidReserveRejectsPlan(int reserveSeconds)
    {
        MainVerificationShard[] plan = [new(["Example.FirstTests"], 1)];

        var result = MainVerificationShardDeadlineBound.Apply(plan, TimeSpan.FromSeconds(60),
            TimeSpan.FromSeconds(reserveSeconds), perGateFixedSeconds: 0);

        Assert.Null(result.Plan);
    }
}
