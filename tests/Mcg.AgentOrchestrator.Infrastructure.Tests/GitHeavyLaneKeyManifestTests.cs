using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;

// Parallel-safe: reads shipped settings without mutating shared state.
public sealed class GitHeavyLaneKeyManifestTests
{
    private const string SharedKey = "machine:GitHeavyLanes";
    [Fact]
    public void NeitherConstraintNorBalancedLanesReintroduceTheGitHeavyKey()
    {
        var root = InfrastructureTestSupport.FindRepositoryRoot();
        var settings = AcceptanceGateEngineSettings.Load(root);
        var pool = Assert.IsType<AcceptanceBalancedLanePoolSettings>(settings.BalancedLanePool);
        var plan = AcceptanceInfrastructureLaneResolver.ResolveExecution(settings, root);
        Assert.NotEmpty(plan.Lanes);
        Assert.All(plan.Lanes, lane => Assert.DoesNotContain(SharedKey, lane.ExclusiveResourceKeys));
        var balanced = plan.Lanes.Where(lane => lane.Name.StartsWith(pool.LaneNamePrefix + " ", StringComparison.Ordinal)).ToArray();
        Assert.NotEmpty(balanced);
        Assert.All(balanced, lane =>
            Assert.Null(RemoteLaneResourceEligibility.ExclusionReason(lane.ExclusiveResourceKeys, lane.RequiresBuildSystemChange, [])));
    }
}
