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

    [Fact]
    public void ProjectMapKeepsEachLargeProjectInItsOwnShards()
    {
        var cost = MainVerificationShardDeadlineBound.PerGateFixedSeconds + 1;
        MainVerificationShardClass[] inventory = [new("A", cost), new("B", cost), new("C", cost)];
        var projects = new Dictionary<string, string> { ["A"] = "One", ["B"] = "Two", ["C"] = "One" };

        var plan = new MainVerificationShardPlanner().Plan(inventory, [], [], 3,
            MainVerificationShardPlanFeed.TargetSeconds, projects, 2);

        Assert.Equal(inventory.Select(c => c.FullName), plan.SelectMany(s => s.Classes).Order());
        Assert.All(plan, shard => Assert.Single(shard.Classes.Select(name => projects[name]).Distinct()));
    }

    [Fact]
    public void SmallProjectsShareHostShardsAndLargeProjectShardsHoldOneProject()
    {
        var cutoff = MainVerificationShardDeadlineBound.PerGateFixedSeconds;
        MainVerificationShardClass[] inventory =
        [
            new("A", cutoff / 2d), new("B", cutoff * 2), new("C", cutoff / 2d),
            new("D", cutoff), new("E", cutoff / 2d), new("F", cutoff * 2)
        ];
        var projects = new Dictionary<string, string>
        {
            ["A"] = "SmallA", ["C"] = "SmallC", ["E"] = "SmallE",
            ["B"] = "Large", ["F"] = "Large", ["D"] = "Boundary"
        };

        var plan = new MainVerificationShardPlanner().Plan(inventory, [], [], 3,
            MainVerificationShardPlanFeed.TargetSeconds, projects, 2);

        Assert.Collection(plan,
            pool => Assert.Equal(new[] { "A", "C", "E" }, pool.Classes),
            large => Assert.Equal(new[] { "B", "F" }, large.Classes),
            boundary => Assert.Equal("D", Assert.Single(boundary.Classes)));
    }

    [Fact]
    public void ProjectAboveTargetTimesExecutorSlotsSplitsAndHostShardUsesHostLanes()
    {
        var target = MainVerificationShardPlanFeed.TargetSeconds;
        var cost = MainVerificationShardDeadlineBound.PerGateFixedSeconds - 1d;
        var pool = Enumerable.Range(0, (int)(target / cost) + 1)
            .Select(i => new MainVerificationShardClass($"Small{i}", cost)).ToArray();
        MainVerificationShardClass[] large = [new("LargeA", target), new("LargeB", target)];
        var projects = pool.ToDictionary(c => c.FullName, c => c.FullName);
        projects.Add("LargeA", "Large");
        projects.Add("LargeB", "Large");
        var planner = new MainVerificationShardPlanner();
        var host = Assert.Single(planner.Plan(pool, [], [], 2, target));
        Assert.True(planner.Plan(pool, [], [], 1, target).Count > 1);

        var plan = planner.Plan([.. large, .. pool], [], [], 2, target, projects, 1);

        Assert.True(plan.Count(s => s.Classes.Any(name => projects[name] == "Large")) > 1);
        var pooled = Assert.Single(plan, s => s.Classes.Any(name => projects[name] != "Large"));
        Assert.Equal<string>(host.Classes, pooled.Classes);
        Assert.Equal(host.EstimatedSeconds, pooled.EstimatedSeconds);
    }

    [Fact]
    public void ClassMissingFromProjectMapThrows()
    {
        Assert.Throws<ArgumentException>("projects", () => new MainVerificationShardPlanner().Plan(
            [new("Missing", 1)], [], [], 2, MainVerificationShardPlanFeed.TargetSeconds,
            new Dictionary<string, string>(), 1));
    }

    [Fact]
    public void WithoutProjectMapOrExecutorSlotsPlanIsUnchanged()
    {
        var target = MainVerificationShardPlanFeed.TargetSeconds;
        MainVerificationShardClass[] inventory = [new("B", target), new("A", target), new("C", target)];
        var planner = new MainVerificationShardPlanner();
        var expected = planner.Plan(inventory, [], [], 2, target);
        var incomplete = new Dictionary<string, string> { ["A"] = "One" };

        foreach (var actual in new[]
        {
            planner.Plan(inventory, [], [], 2, target, incomplete),
            planner.Plan(inventory, [], [], 2, target, executorSlots: 1),
            planner.Plan(inventory, [], [], 2, target, null, null)
        })
        {
            Assert.Equal(expected.Select(s => s.EstimatedSeconds), actual.Select(s => s.EstimatedSeconds));
            Assert.All(expected.Zip(actual), pair => Assert.Equal<string>(pair.First.Classes, pair.Second.Classes));
        }
    }

    [Fact]
    public void ProjectClassesKeepFailingThenSkippedThenNameOrder()
    {
        var cost = MainVerificationShardDeadlineBound.PerGateFixedSeconds;
        var inventory = new[] { "B", "Other", "A", "Old", "Recent", "Z" }
            .Select(name => new MainVerificationShardClass(name, cost)).ToArray();
        var projects = inventory.ToDictionary(c => c.FullName, c => c.FullName == "Other" ? "Two" : "One");
        var plan = new MainVerificationShardPlanner().Plan(inventory, ["Z", "Other"],
            [Landing(1, Earlier, "Old"), Landing(2, Later, "Recent")], 3,
            MainVerificationShardPlanFeed.TargetSeconds, projects, 2);

        Assert.Equal(new[] { "Z", "Recent", "Old", "A", "B" }, Assert.Single(plan, s => s.Classes.Contains("Z")).Classes);
    }

    [Fact]
    public void EarliestOrderedClassShardComesFirst()
    {
        var target = MainVerificationShardPlanFeed.TargetSeconds;
        var projects = new Dictionary<string, string> { ["A"] = "One", ["B"] = "Two", ["Z"] = "One" };
        var plan = new MainVerificationShardPlanner().Plan([new("A", target), new("B", target), new("Z", target)],
            ["Z"], [Landing(1, Later, "B")], 3, target, projects, 1);

        Assert.Equal(new[] { "Z", "B", "A" }, plan.Select(s => Assert.Single(s.Classes)));
    }

    private static MainVerificationShardLanding Landing(long ordinal, DateTimeOffset recordedAt, params string[] skipped) =>
        new(new SelectedExecutionBackstopLanding(ordinal, "goal", "commit", true) { SkippedClasses = skipped }, recordedAt);
}
