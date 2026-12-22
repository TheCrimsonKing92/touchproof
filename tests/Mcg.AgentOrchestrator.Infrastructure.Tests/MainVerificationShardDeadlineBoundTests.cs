using Mcg.AgentOrchestrator.App.Orchestration;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

// Parallel-safe: pure calculations on local plans.
public sealed class MainVerificationShardDeadlineBoundTests
{
    [Fact]
    public void PredictedWallFitsWhenSerialSumExceedsBudget()
    {
        var inventory = Enumerable.Range(1, 24)
            .Select(index => new MainVerificationShardClass($"Example.Class{index:D2}Tests", 2000)).ToArray();
        var plan = new MainVerificationShardPlanner().Plan(inventory, [], [], laneCount: 24, targetSeconds: 48000);
        const double fixedSeconds = MainVerificationShardDeadlineBound.PerGateFixedSeconds;

        var result = MainVerificationShardDeadlineBound.Apply(plan, TimeSpan.FromHours(3), TimeSpan.FromMinutes(10),
            fixedSeconds);

        Assert.Equal(24, Assert.Single(plan).Classes.Count);
        Assert.True(inventory.Sum(entry => entry.EstimatedSeconds) + fixedSeconds > result.BudgetSeconds);
        Assert.Equal(2282d, result.LargestShardSeconds);
        Assert.Same(plan, result.Plan);
    }

    [Fact]
    public void PredictedWallAboveBudgetIsRejected()
    {
        MainVerificationShardClass[] inventory = [new("Example.LongTests", 9918.25), new("Example.ShortTests", 5)];
        var plan = new MainVerificationShardPlanner().Plan(inventory, [], [], laneCount: 2, targetSeconds: 10000);

        var result = MainVerificationShardDeadlineBound.Apply(plan, TimeSpan.FromHours(3), TimeSpan.FromMinutes(10),
            MainVerificationShardDeadlineBound.PerGateFixedSeconds);

        Assert.Equal(2, Assert.Single(plan).Classes.Count);
        Assert.Equal(10200d, result.BudgetSeconds);
        Assert.Equal(10200.25, result.LargestShardSeconds);
        Assert.Null(result.Plan);
    }

    [Fact]
    public void Apply_CombinedCostExceedsBudgetButEveryShardFits()
    {
        var plan = Enumerable.Range(1, 95)
            .Select(index => new MainVerificationShard([$"Example.Class{index}Tests"], index == 95 ? 519 : 563))
            .ToArray();
        const double fixedSeconds = MainVerificationShardDeadlineBound.PerGateFixedSeconds;
        Assert.Equal(80231d, plan.Sum(shard => fixedSeconds + shard.EstimatedSeconds));

        var result = MainVerificationShardDeadlineBound.Apply(plan, TimeSpan.FromHours(3), TimeSpan.FromMinutes(10),
            fixedSeconds);

        Assert.Same(plan, result.Plan);
        Assert.Equal(95, result.ShardCount);
        Assert.Equal(845d, result.LargestShardSeconds);
        Assert.Equal(10200d, result.BudgetSeconds);
    }

    [Theory]
    [InlineData(9918, true)]
    [InlineData(9918.25, false)]
    public void Apply_ChecksASingleShardAtTheBudgetBoundary(double classSeconds, bool fits)
    {
        MainVerificationShard[] plan = [new(["Example.FirstTests"], classSeconds)];

        var result = MainVerificationShardDeadlineBound.Apply(plan, TimeSpan.FromHours(3), TimeSpan.FromMinutes(10),
            MainVerificationShardDeadlineBound.PerGateFixedSeconds);

        Assert.Equal(1, result.ShardCount);
        Assert.Equal(classSeconds + 282, result.LargestShardSeconds);
        Assert.Equal(10200d, result.BudgetSeconds);
        if (fits)
            Assert.Same(plan, result.Plan);
        else
            Assert.Null(result.Plan);
    }

    [Theory]
    [InlineData(9918.25)]
    [InlineData(double.NaN)]
    public void Apply_RejectsAPlanWhenAnyShardDoesNotFit(double secondShardSeconds)
    {
        MainVerificationShard[] plan =
            [new(["Example.FirstTests"], 100), new(["Example.SecondTests"], secondShardSeconds)];

        var result = MainVerificationShardDeadlineBound.Apply(plan, TimeSpan.FromHours(3), TimeSpan.FromMinutes(10),
            MainVerificationShardDeadlineBound.PerGateFixedSeconds);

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

    [Theory]
    [InlineData(-1)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void Apply_InvalidFixedCostRejectsPlan(double fixedSeconds)
    {
        MainVerificationShard[] plan = [new(["Example.FirstTests"], 1)];

        var result = MainVerificationShardDeadlineBound.Apply(plan, TimeSpan.FromSeconds(60),
            TimeSpan.Zero, fixedSeconds);

        Assert.Null(result.Plan);
    }
}
