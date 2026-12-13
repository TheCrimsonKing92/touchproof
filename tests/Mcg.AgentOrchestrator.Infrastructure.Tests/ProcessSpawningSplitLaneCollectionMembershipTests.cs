using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: immutable repository reads and synthetic lane inputs; no shared state.
[LiveTreeStructural]
public sealed class ProcessSpawningSplitLaneCollectionMembershipTests
{
    [Theory]
    [InlineData("ProcessSpawningHostBound")]
    [InlineData("ProcessSpawningProcessLocal")]
    public void CollectionMembersStayInTheirConstraint(string constraint)
    {
        var root = InfrastructureTestSupport.FindRepositoryRoot();
        var settings = AcceptanceGateEngineSettings.Load(root);
        var census = AcceptanceInfrastructureLaneResolver.ResolveClassCensus(settings, root);
        var members = census.Where(item => item.Collection == constraint).ToArray();
        Assert.NotEmpty(members);
        var lanes = AcceptanceInfrastructureLaneResolver.ResolveIdentity(settings, root).Lanes;
        Assert.All(members, member =>
        {
            Assert.Equal(constraint, member.Constraint);
            Assert.StartsWith(constraint + " ", Assert.Single(AcceptanceLaneMembership.LanesIncluding(lanes, member.FullName)).Name);
        });
    }
}
