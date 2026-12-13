using System.Text.Json;
using Mcg.AgentOrchestrator.Infrastructure;
using Mcg.AgentOrchestrator.Infrastructure.Tests;

// Parallel-safe: immutable manifest, fixture and source reads; no history, git or test hosts.
[LiveTreeStructural]
public sealed class AcceptanceExecutedLaneCoverageTests
{
    [Fact]
    public void BeforeAndAfterLaneSets_EveryRetainedScannedClassExecutesExactlyOnce()
    {
        var root = InfrastructureTestSupport.FindRepositoryRoot();
        var current = AcceptanceGateEngineSettings.Load(root);
        // Snapshot of the pool and 30 lanes before the first manifest cleanup.
        var baseline = LoadBaseline(root);
        var classes = AcceptanceTestClassSourceScanner.Scan(root);
        Assert.NotEmpty(classes);

        var before = Expand(baseline, classes.Select(item => item with { Constraint = null }).ToArray());
        var after = Expand(current, classes);
        Assert.Empty(CoverageErrors(before.Lanes, classes));
        Assert.Empty(CoverageErrors(after.Lanes, classes));
        var beforePool = before.Layout!.Lanes.SelectMany(lane => lane.Members).ToHashSet(StringComparer.Ordinal);
        var afterPool = after.Layout!.Lanes.SelectMany(lane => lane.Members).ToHashSet(StringComparer.Ordinal);
        var movedClassNames = ProcessSpawningExclusivityRecord.Entries.Where(entry => !entry.NeedsExclusivity)
            .Select(entry => entry.ClassName).ToHashSet(StringComparer.Ordinal);
        var moved = classes.Select(item => item.FullName)
            .Where(name => movedClassNames.Contains(name[(name.LastIndexOfAny(['.', '+']) + 1)..]))
            // This class was added after the exclusivity record and moved out of the baseline's prefix match.
            .Append(typeof(GoalWorktreeIsolatedDotnetTestsPatchEquivalenceParity).FullName!)
            .ToHashSet(StringComparer.Ordinal);
        Assert.NotEmpty(beforePool);
        var tagged = classes.Where(item => item.Constraint is not null).Select(item => item.FullName).ToHashSet(StringComparer.Ordinal);
        Assert.All(tagged, name => Assert.Contains(name, beforePool));

        // The registry tests were added after the snapshot and share the verifier lane's job accounting resource.
        var registryClass = typeof(Mcg.AgentOrchestrator.Infrastructure.Tests.ProcessOwnerRegistryTests).FullName!;
        Assert.Contains(registryClass, beforePool);
        var registryLane = Assert.Single(AcceptanceLaneMembership.LanesIncluding(after.Lanes, registryClass));
        Assert.Equal("Goal acceptance verifier", registryLane.Name);
        Assert.Contains("xunit:" + TestCollections.JobAccounting, registryLane.ExclusiveResourceKeys);

        var executionScopeClass = typeof(Mcg.AgentOrchestrator.Infrastructure.Tests.ProcessOwnerRegistryTestsExecutionScope).FullName!;
        Assert.Contains(executionScopeClass, beforePool);
        var executionScopeLane = Assert.Single(AcceptanceLaneMembership.LanesIncluding(after.Lanes, executionScopeClass));
        Assert.Equal(registryLane.Name, executionScopeLane.Name);
        Assert.Contains("xunit:" + TestCollections.JobAccounting, executionScopeLane.ExclusiveResourceKeys);
        var configuredRegistryLane = Assert.Single(current.InfrastructureTestLanes, lane => lane.Name == registryLane.Name);
        Assert.Contains($"*{executionScopeClass}*", AcceptanceLaneMembership.MatchingIncludePatterns(configuredRegistryLane, executionScopeClass));

        var currentLanes = AcceptanceLaneMembership.ResolveOwnedCollections(current.InfrastructureTestLanes, classes);
        foreach (var fixtureClass in new[]
        {
            typeof(GateStatsHostMeasurementReadTests), typeof(TaskResourceKernelTimeTests),
            typeof(ConductorApiHoldIdentityMigrationTests), typeof(ConductorApiHoldIdentityMigrationTickTests),
        })
        {
            var name = fixtureClass.FullName!;
            Assert.Equal("Remainder", Assert.Single(AcceptanceLaneMembership.LanesIncluding(currentLanes, name)).Name);
            Assert.Contains(name, afterPool);
        }

        var replayVerdictClass = typeof(PassedReceiptReplayVerdictTests).FullName!;
        Assert.DoesNotContain(replayVerdictClass, beforePool);
        Assert.DoesNotContain(replayVerdictClass, afterPool);
        var replayVerdictLane = Assert.Single(AcceptanceLaneMembership.LanesIncluding(currentLanes, replayVerdictClass));
        Assert.Equal("Dotnet build slots", replayVerdictLane.Name);
        Assert.Contains("xunit:" + TestCollections.DotnetBuildSlots, replayVerdictLane.ExclusiveResourceKeys);
        var configuredReplayVerdictLane = Assert.Single(current.InfrastructureTestLanes, lane => lane.Name == replayVerdictLane.Name);
        Assert.Contains($"*{replayVerdictClass}*", AcceptanceLaneMembership.MatchingIncludePatterns(configuredReplayVerdictLane, replayVerdictClass));

        var expectedPool = beforePool.Except(tagged.Append(registryClass).Append(executionScopeClass)).Union(moved)
            .ToHashSet(StringComparer.Ordinal);
        var unexpected = afterPool.Except(expectedPool, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var missing = expectedPool.Except(afterPool, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        Assert.True(unexpected.Length == 0 && missing.Length == 0,
            "Placing a class explicitly in config/acceptance-manifest.json requires both the manifest filter edit " +
            "and an entry in this test's pinned exclusions (the Except list or moved set, as applicable). " +
            "Both edits must land together." + Environment.NewLine +
            $"Unexpected in the executed pool: [{string.Join(", ", unexpected)}]" + Environment.NewLine +
            $"Missing from the executed pool: [{string.Join(", ", missing)}]");

        // The parallel manifest lane contributes its members to the executed balanced pool.
        foreach (var name in moved)
        {
            Assert.Equal("Process spawning", Assert.Single(AcceptanceLaneMembership.LanesIncluding(before.Lanes, name)).Name);
            Assert.Equal("Process spawning parallel", Assert.Single(AcceptanceLaneMembership.LanesIncluding(currentLanes, name)).Name);
        }

        var selfHandoffClass = typeof(ConductorBatchLoopTestsSelfHandoff).FullName!;
        Assert.Equal("Dotnet build slots",
            Assert.Single(AcceptanceLaneMembership.LanesIncluding(before.Lanes, selfHandoffClass)).Name);
        Assert.Equal("Dotnet build slots local-only",
            Assert.Single(AcceptanceLaneMembership.LanesIncluding(after.Lanes, selfHandoffClass)).Name);

        foreach (var item in classes.Where(item => !beforePool.Contains(item.FullName) &&
                     !moved.Contains(item.FullName) && item.FullName != selfHandoffClass))
            Assert.Equal(Assert.Single(AcceptanceLaneMembership.LanesIncluding(before.Lanes, item.FullName)).Name,
                Assert.Single(AcceptanceLaneMembership.LanesIncluding(after.Lanes, item.FullName)).Name);

        // Raw local partitions and the Developer preflight still need exactly one owner too.
        Assert.Empty(TestCollectionGuardRules.FindLaneViolations(current.InfrastructureTestLanes, classes));
    }

    [Theory]
    [InlineData(false, "Synthetic.RetainedTests: []")]
    [InlineData(true, "Synthetic.RetainedTests: [first, second]")]
    public void Coverage_MissingOrDuplicateSelection_ReportsClassAndOwners(bool duplicate, string expected)
    {
        AcceptanceTestClassDescriptor[] classes = [new("Synthetic.RetainedTests", null)];
        AcceptanceTestLane[] lanes = duplicate
            ? [new("first", "FullyQualifiedName~RetainedTests"), new("second", "FullyQualifiedName~RetainedTests")]
            : [];

        Assert.Equal(expected, Assert.Single(CoverageErrors(lanes, classes)));
    }

    private static AcceptanceBalancedLaneExpansion Expand(AcceptanceGateEngineSettings settings,
        IReadOnlyList<AcceptanceTestClassDescriptor> classes) =>
        AcceptanceBalancedLaneExpander.Expand(settings.InfrastructureTestLanes, classes,
            new Dictionary<string, double>(), Assert.IsType<AcceptanceBalancedLanePoolSettings>(settings.BalancedLanePool));

    private static string[] CoverageErrors(IReadOnlyList<AcceptanceTestLane> lanes,
        IReadOnlyList<AcceptanceTestClassDescriptor> classes) =>
        classes.Select(item => (item.FullName, Owners: AcceptanceLaneMembership.LanesIncluding(lanes, item.FullName)))
            .Where(item => item.Owners.Count != 1)
            .Select(item => $"{item.FullName}: [{string.Join(", ", item.Owners.Select(lane => lane.Name))}]").ToArray();

    private static AcceptanceGateEngineSettings LoadBaseline(string root)
    {
        var path = Path.Combine(root, "tests", "Mcg.AgentOrchestrator.Infrastructure.Tests", "Fixtures",
            "AcceptanceLaneBaseline", "lanes-before-e855c460.json");
        try
        {
            return AcceptanceGateEngineSettings.Parse(File.ReadAllText(path));
        }
        catch (Exception exception) when (exception is IOException or JsonException or InvalidDataException)
        {
            throw new InvalidDataException($"Cannot load pre-change lane fixture '{path}'.", exception);
        }
    }
}
