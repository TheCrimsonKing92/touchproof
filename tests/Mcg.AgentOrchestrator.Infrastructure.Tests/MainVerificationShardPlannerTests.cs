using Mcg.AgentOrchestrator.App.Orchestration;

// Pure planning; no shared state, clock or filesystem.
public sealed class MainVerificationShardPlannerTests
{
    private static readonly DateTimeOffset Earlier = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Later = Earlier.AddDays(1);

    [Fact]
    public void OrdersFailingThenSkippedThenUntouchedWithFailingClassFirst()
    {
        var shards = new MainVerificationShardPlanner().Plan(
            [new("Ns.AUntouched", 4), new("Ns.BSkipped", 4), new("Ns.CFailing", 4)],
            ["Ns.CFailing"], [Landing(1, Earlier, "Ns.BSkipped")], laneCount: 1, targetSeconds: 5);

        Assert.Equal(new[] { "Ns.CFailing", "Ns.BSkipped", "Ns.AUntouched" },
            shards.SelectMany(shard => shard.Classes));
        Assert.Equal("Ns.CFailing", Assert.Single(shards[0].Classes));
    }

    [Fact]
    public void ClassInSeveralTiersAppearsOnceInHighestTierAndShardsCoverInventory()
    {
        MainVerificationShardClass[] inventory =
            [new("Ns.Both", 3), new("Ns.ZUntouched", 2), new("Ns.ASkipped", 2), new("Ns.AFailing", 3)];
        var shards = new MainVerificationShardPlanner().Plan(inventory,
            ["Ns.Both", "Ns.AFailing", "Ns.Both", "Ns.UnknownFailure"],
            [Landing(1, Earlier, "Ns.Both"), Landing(2, Later, "Ns.ASkipped", "Ns.Both", "Ns.UnknownSkip")],
            laneCount: 1, targetSeconds: 6);

        var allClasses = shards.SelectMany(shard => shard.Classes).ToArray();
        Assert.Equal(new[] { "Ns.AFailing", "Ns.Both", "Ns.ASkipped", "Ns.ZUntouched" }, allClasses);
        Assert.Equal(inventory.Select(entry => entry.FullName).Order(StringComparer.Ordinal),
            allClasses.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void NoShardExceedsTargetUnlessItHoldsOneOversizedClass()
    {
        MainVerificationShardClass[] inventory =
        [
            new("Ns.A", 4.5), new("Ns.B", 5), new("Ns.C", 3), new("Ns.D", 25),
            new("Ns.E", 6), new("Ns.F", 10), new("Ns.G", 0)
        ];
        var costs = inventory.ToDictionary(entry => entry.FullName, entry => entry.EstimatedSeconds, StringComparer.Ordinal);
        const double target = 10;
        var shards = new MainVerificationShardPlanner().Plan(inventory, ["Ns.A"],
            [Landing(1, Earlier, "Ns.B")], laneCount: 1, targetSeconds: target);

        Assert.Collection(shards,
            shard => Assert.Equal(new[] { "Ns.A", "Ns.B" }, shard.Classes),
            shard => Assert.Equal("Ns.C", Assert.Single(shard.Classes)),
            shard => Assert.Equal("Ns.D", Assert.Single(shard.Classes)),
            shard => Assert.Equal("Ns.E", Assert.Single(shard.Classes)),
            shard => Assert.Equal(new[] { "Ns.F", "Ns.G" }, shard.Classes));
        Assert.All(shards, shard =>
        {
            Assert.Equal(shard.Classes.Sum(name => costs[name]), shard.EstimatedSeconds);
            if (shard.EstimatedSeconds > target)
                Assert.True(costs[Assert.Single(shard.Classes)] > target);
        });
    }

    [Fact]
    public void SerialSumAboveTargetButLaneSpreadFitsIsOneShard()
    {
        var inventory = Enumerable.Range(1, 12)
            .Select(index => new MainVerificationShardClass($"Ns.Class{index:D2}", 40)).ToArray();

        var shards = new MainVerificationShardPlanner().Plan(inventory, [], [], laneCount: 6, targetSeconds: 100);

        Assert.Equal(480d, inventory.Sum(entry => entry.EstimatedSeconds));
        var shard = Assert.Single(shards);
        Assert.Equal(inventory.Select(entry => entry.FullName), shard.Classes);
        Assert.Equal(80d, shard.EstimatedSeconds);
    }

    [Fact]
    public void LaneWallAboveTargetSplitsIntoShardsWithinTarget()
    {
        MainVerificationShardClass[] inventory =
        [
            new("Ns.A", 4), new("Ns.B", 6), new("Ns.C", 8),
            new("Ns.D", 8), new("Ns.E", 6), new("Ns.Z", 25)
        ];
        const double targetSeconds = 10;

        var shards = new MainVerificationShardPlanner().Plan(inventory, [], [], laneCount: 2, targetSeconds: targetSeconds);

        // For A, B and C, placing C first gives loads of 8 and 10. Adding D would give 12 and 14.
        Assert.Collection(shards,
            shard => Assert.Equal(new[] { "Ns.A", "Ns.B", "Ns.C" }, shard.Classes),
            shard => Assert.Equal(new[] { "Ns.D", "Ns.E" }, shard.Classes),
            shard => Assert.Equal("Ns.Z", Assert.Single(shard.Classes)));
        Assert.Equal(new[] { targetSeconds, 8d, 25d }, shards.Select(shard => shard.EstimatedSeconds));
        Assert.Equal(inventory.Select(entry => entry.FullName), shards.SelectMany(shard => shard.Classes));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void NonpositiveLaneCountIsRejected(int laneCount)
    {
        var error = Assert.Throws<ArgumentOutOfRangeException>(() =>
            new MainVerificationShardPlanner().Plan([], [], [], laneCount, targetSeconds: 10));

        Assert.Equal(nameof(laneCount), error.ParamName);
    }

    [Fact]
    public void EmptyInventoryYieldsNoShards()
    {
        var shards = new MainVerificationShardPlanner().Plan([], ["Ns.Failing"],
            [Landing(1, Earlier, "Ns.Skipped")], laneCount: 1, targetSeconds: 10);

        Assert.Empty(shards);
    }

    [Fact]
    public void SkippedClassesOrderNewestLandingFirstThenOrdinalName()
    {
        MainVerificationShardClass[] inventory =
        [
            new("Ns.b", 1), new("Ns.AOlder", 1), new("Ns.NewB", 1),
            new("Ns.a", 1), new("Ns.Newa", 1), new("Ns.B", 1)
        ];
        MainVerificationShardLanding[] landings =
        [
            Landing(3, Earlier, "Ns.AOlder", "Ns.NewB"),
            Landing(1, Later.ToOffset(TimeSpan.FromHours(-4)), "Ns.Newa"),
            Landing(2, Later, "Ns.NewB")
        ];
        var planner = new MainVerificationShardPlanner();
        var expected = new[] { "Ns.NewB", "Ns.Newa", "Ns.AOlder", "Ns.B", "Ns.a", "Ns.b" };

        Assert.Equal(expected, planner.Plan(inventory, [], landings, laneCount: 1, targetSeconds: 3).SelectMany(shard => shard.Classes));
        Assert.Equal(expected, planner.Plan(inventory, [], landings.Reverse().ToArray(), laneCount: 1, targetSeconds: 3)
            .SelectMany(shard => shard.Classes));
    }

    [Fact]
    public void PlanningSameInputTwiceYieldsIdenticalShards()
    {
        MainVerificationShardClass[] inventory = [new("Ns.Untouched", 2), new("Ns.Failing", 3), new("Ns.Skipped", 1)];
        var landings = new[] { Landing(1, Earlier, "Ns.Skipped") };
        var planner = new MainVerificationShardPlanner();

        var first = planner.Plan(inventory, ["Ns.Failing"], landings, laneCount: 1, targetSeconds: 4);
        var second = planner.Plan(inventory, ["Ns.Failing"], landings, laneCount: 1, targetSeconds: 4);

        Assert.Equal(2, first.Count);
        Assert.Equal(first.Count, second.Count);
        Assert.All(first.Zip(second), pair =>
        {
            Assert.Equal<string>(pair.First.Classes, pair.Second.Classes);
            Assert.Equal(pair.First.EstimatedSeconds, pair.Second.EstimatedSeconds);
        });
    }

    private static MainVerificationShardLanding Landing(long ordinal, DateTimeOffset recordedAt, params string[] skipped) =>
        new(new SelectedExecutionBackstopLanding(ordinal, "goal", "commit", true) { SkippedClasses = skipped }, recordedAt);
}
