using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: immutable manifest/source reads and synthetic inputs.
public sealed class AcceptanceBalancedLanePoolMembershipTests
{
    [Fact]
    public void ConstraintKinds_KeepTheirFilters_AndEveryClassHasOneLane()
    {
        AcceptanceTestLane[] lanes = [
            new("key", "FullyQualifiedName~Key") { ExclusiveResourceKeys = ["machine:resource"] },
            new("collection", "FullyQualifiedName~Owned") { OwnedCollections = ["owned"] },
            new("build", "FullyQualifiedName~Build") { RequiresBuildSystemChange = true },
            new("local", "FullyQualifiedName~Local&Category!=HostIntegration"),
            new("old catch all", "FullyQualifiedName!~Key&FullyQualifiedName!~Owned&FullyQualifiedName!~Build&FullyQualifiedName!~Local")];
        AcceptanceTestClassDescriptor[] classes = [new("Tests.Key", null), new("Tests.Owned", "owned"),
            new("Tests.Build", null), new("Tests.Local", null), new("Tests.New", null)];
        var expanded = AcceptanceBalancedLaneExpander.Expand(lanes, classes, new Dictionary<string, double>(), new());
        Assert.Equal(lanes.Take(4), expanded.Lanes.Take(4));
        foreach (var item in classes)
            Assert.Single(AcceptanceLaneMembership.LanesIncluding(expanded.Lanes, item.FullName));
        Assert.Equal(["Tests.New"], Assert.Single(expanded.Layout!.Lanes).Members);
        Assert.True(Assert.Single(expanded.Lanes, lane => lane.Name == "Infrastructure residual").AllowsEmptySelection);
    }

    [Fact]
    public void SharedUnownedCollection_KeepsConstrainedFilters_AndGroupsRemainingPoolMembers()
    {
        AcceptanceTestLane[] lanes = [
            new("key", "FullyQualifiedName=Tests.Key") { ExclusiveResourceKeys = ["machine:resource"] },
            new("local", "FullyQualifiedName=Tests.Local&Category!=HostIntegration")];
        AcceptanceTestClassDescriptor[] classes = [new("Tests.Key", "shared"), new("Tests.Local", "shared"),
            new("Tests.PoolA", "shared"), new("Tests.PoolB", "shared"), new("Tests.Other", null)];

        var expanded = AcceptanceBalancedLaneExpander.Expand(lanes, classes, new Dictionary<string, double>(),
            new() { LaneCount = 2 });

        Assert.Equal(lanes, expanded.Lanes.Take(2));
        foreach (var item in classes)
            Assert.Single(AcceptanceLaneMembership.LanesIncluding(expanded.Lanes, item.FullName));
        var sharedLane = Assert.Single(expanded.Layout!.Lanes, lane => lane.Members.Contains("Tests.PoolA"));
        Assert.Equal(["Tests.PoolA", "Tests.PoolB"], sharedLane.Members);
        Assert.DoesNotContain(expanded.Layout.Lanes.SelectMany(lane => lane.Members), name =>
            name is "Tests.Key" or "Tests.Local");
    }

    [Fact]
    public void ShippedPoolSettings_PlaceUnlistedClassInBalancedLane()
    {
        var root = InfrastructureTestSupport.FindRepositoryRoot();
        var settings = AcceptanceGateEngineSettings.Load(root);
        var pool = Assert.IsType<AcceptanceBalancedLanePoolSettings>(settings.BalancedLanePool);
        var scanned = AcceptanceInfrastructureLaneResolver.ResolveClassCensus(settings, root);
        const string newClass = "Synthetic.UnlistedInfrastructureTests";
        AcceptanceTestClassDescriptor[] classes = [.. scanned, new(newClass, null)];
        var expanded = AcceptanceBalancedLaneExpander.Expand(settings.InfrastructureTestLanes, classes,
            new Dictionary<string, double>(), pool);

        var lane = Assert.Single(AcceptanceLaneMembership.LanesIncluding(expanded.Lanes, newClass));
        Assert.StartsWith(pool.LaneNamePrefix + " ", lane.Name, StringComparison.Ordinal);
        Assert.Contains(newClass, Assert.Single(expanded.Layout!.Lanes, item => item.Name == lane.Name).Members);
    }
}
