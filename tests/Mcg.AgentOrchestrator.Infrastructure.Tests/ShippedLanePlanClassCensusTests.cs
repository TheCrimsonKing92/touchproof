using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;

[LiveTreeStructural]
public sealed class ShippedLanePlanClassCensusTests(ITestOutputHelper output)
{
    [Fact]
    public void ShippedPlanPlacesEveryDiscoveredClassExactlyOnce()
    {
        var root = InfrastructureTestSupport.FindRepositoryRoot();
        var settings = AcceptanceGateEngineSettings.Load(root);
        var pool = Assert.IsType<AcceptanceBalancedLanePoolSettings>(settings.BalancedLanePool);
        var constraints = pool.IsolationConstraints!.ToDictionary(item => item.Name, StringComparer.Ordinal);
        var census = AcceptanceInfrastructureLaneResolver.ResolveClassCensus(settings, root);
        var plan = AcceptanceInfrastructureLaneResolver.ResolveExecution(settings, root);
        var matchers = plan.Lanes.Select(lane => (Lane: lane, Matches: AcceptanceLaneMembership.CreateClassMatcher(lane))).ToArray();
        var placements = census.Select(item => (Class: item,
            Lanes: matchers.Where(matcher => matcher.Matches(item.FullName)).Select(matcher => matcher.Lane).ToArray())).ToArray();
        var unplaced = placements.Where(item => item.Lanes.Length == 0).Select(item => item.Class.FullName).ToArray();
        var memberships = placements.Sum(item => item.Lanes.Length);
        output.WriteLine($"Discovered {census.Count}, placed {memberships}, unplaced [{string.Join(", ", unplaced)}].");
        foreach (var lane in plan.Lanes)
            output.WriteLine($"{lane.Name}: {placements.Count(item => item.Lanes.Contains(lane))} classes");

        Assert.NotEmpty(census);
        Assert.Empty(unplaced);
        Assert.Equal(census.Count, memberships);
        Assert.All(placements, item =>
        {
            var lane = Assert.Single(item.Lanes);
            if (item.Class.Constraint is { } name)
            {
                Assert.StartsWith(name + " ", lane.Name, StringComparison.Ordinal);
                Assert.Equal(constraints[name].ExclusiveResourceKeys, lane.ExclusiveResourceKeys);
                Assert.Equal(constraints[name].RequiresBuildSystemChange, lane.RequiresBuildSystemChange);
            }
            else
                Assert.StartsWith(pool.LaneNamePrefix + " ", lane.Name, StringComparison.Ordinal);
        });
    }
}
