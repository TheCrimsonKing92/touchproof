using System.Reflection;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel safe: only reads collection metadata and the checked-in acceptance manifest.
public sealed class IsolatedProcessSpawningShardCollectionTests
{
    [Fact]
    public void ShardsKeepTheirSharedFixtureAndStayIndivisible()
    {
        var root = InfrastructureTestSupport.FindRepositoryRoot();
        var assembly = typeof(IsolatedProcessSpawningShardCollectionTests).Assembly;
        var settings = AcceptanceGateEngineSettings.Load(root);
        var pool = Assert.IsType<AcceptanceBalancedLanePoolSettings>(settings.BalancedLanePool);
        var definitions = assembly.GetTypes().Select(type => (Type: type,
                Attribute: type.GetCustomAttribute<Xunit.CollectionDefinitionAttribute>()))
            .Where(item => item.Attribute?.Name?.StartsWith("IsolatedProcessSpawningShard", StringComparison.Ordinal) == true)
            .ToArray();
        Assert.NotEmpty(definitions);

        var classes = AcceptanceInfrastructureLaneResolver.ResolveClassCensus(settings, root);
        var plan = AcceptanceInfrastructureLaneResolver.ResolveExecution(settings, root);
        foreach (var (type, definition) in definitions)
        {
            Assert.True(type.IsPublic && type.IsSealed);
            Assert.False(definition!.DisableParallelization);
            Assert.True(typeof(Xunit.ICollectionFixture<IsolatedDotnetRootFixture>).IsAssignableFrom(type));
            Assert.Null(type.GetCustomAttribute<ProcessLocalTestCollectionAttribute>());

            var members = classes.Where(item => item.Collection == definition.Name).ToArray();
            Assert.NotEmpty(members);
            var lane = Assert.Single(members.Select(item =>
                Assert.Single(AcceptanceLaneMembership.LanesIncluding(plan.Lanes, item.FullName))).Distinct());
            Assert.StartsWith(pool.LaneNamePrefix + " ", lane.Name);
            Assert.Empty(lane.ExclusiveResourceKeys);
        }
    }

    [Fact]
    public void CollectionsStayWithinFiftyMemberClasses()
    {
        const string collectionPrefix = "IsolatedProcessSpawning";
        const int maximumMemberCount = 50;
        var root = InfrastructureTestSupport.FindRepositoryRoot();
        var settings = AcceptanceGateEngineSettings.Load(root);
        var classes = AcceptanceInfrastructureLaneResolver.ResolveClassCensus(settings, root);
        var memberCounts = classes
            .Where(item => item.Collection?.StartsWith(collectionPrefix, StringComparison.Ordinal) == true)
            .GroupBy(item => item.Collection!, StringComparer.Ordinal)
            .Select(group => (Name: group.Key, Count: group.Select(item => item.FullName).Distinct(StringComparer.Ordinal).Count()))
            .ToArray();

        Assert.Contains(memberCounts, item => item.Name == collectionPrefix);
        var oversizedCollections = memberCounts
            .Where(item => item.Count > maximumMemberCount)
            .OrderBy(item => item.Name, StringComparer.Ordinal)
            .Select(item => $"{item.Name}: {item.Count} member classes")
            .ToArray();
        Assert.True(oversizedCollections.Length == 0, string.Join(Environment.NewLine, oversizedCollections));
    }
}
