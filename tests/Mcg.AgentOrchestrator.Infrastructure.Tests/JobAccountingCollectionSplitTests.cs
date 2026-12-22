using System.Reflection;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: reads repository sources and settings without running a verifier or taking a slot.
public sealed class JobAccountingCollectionSplitTests
{
    [Xunit.Theory]
    [Xunit.InlineData(TestCollections.GoalAcceptanceRemoteExecutorSlots)]
    [Xunit.InlineData(TestCollections.GoalAcceptanceBaselineWorktrees)]
    [Xunit.InlineData(TestCollections.GoalAcceptanceLaneScheduling)]
    public void Resource_collection_definitions_are_serial_and_use_the_isolated_root(string name)
    {
        var definition = Assert.Single(GetType().Assembly.GetTypes()
            .Select(type => (Type: type, Attribute: type.GetCustomAttribute<Xunit.CollectionDefinitionAttribute>()))
            .Where(entry => entry.Attribute?.Name == name));

        Assert.True(definition.Attribute!.DisableParallelization);
        Assert.True(typeof(Xunit.ICollectionFixture<IsolatedDotnetRootFixture>).IsAssignableFrom(definition.Type));
        Assert.Contains(name, JobAccountingCollectionFamily.Members);
    }

    [Xunit.Fact]
    public void Verifier_classes_span_at_least_four_collections_with_at_most_one_third_in_each()
    {
        var root = VerifiedRepositoryRoot.Find();
        var settings = AcceptanceGateEngineSettings.Load(root);
        var verifierClasses = VerifierClasses(AcceptanceInfrastructureLaneResolver.ResolveClassCensus(settings, root));

        Assert.DoesNotContain(verifierClasses, item => item.CollectionUnknown || string.IsNullOrWhiteSpace(item.Collection));
        var collections = verifierClasses.GroupBy(item => item.Collection!, StringComparer.Ordinal)
            .Select(group => (Name: group.Key, Count: group.Count())).ToArray();
        var distribution = string.Join(", ", collections.Select(group => $"{group.Name}={group.Count}"));
        Assert.True(collections.Length >= 4, $"Expected at least four populated collections. Found {distribution}.");
        Assert.True(collections.All(group => 3 * group.Count <= verifierClasses.Length),
            $"Expected at most one third of {verifierClasses.Length} classes per collection. Found {distribution}.");
    }

    [Xunit.Fact]
    public void Verifier_collections_resolve_to_verifier_lanes_and_each_class_has_one_owner()
    {
        var root = VerifiedRepositoryRoot.Find();
        var settings = AcceptanceGateEngineSettings.Load(root);
        var pool = Assert.IsType<AcceptanceBalancedLanePoolSettings>(settings.BalancedLanePool);
        var census = AcceptanceInfrastructureLaneResolver.ResolveClassCensus(settings, root);
        var verifierClasses = VerifierClasses(census);
        Assert.NotEmpty(verifierClasses);
        var expanded = AcceptanceBalancedLaneExpander.Expand(settings.InfrastructureTestLanes, census,
            new Dictionary<string, double>(), pool);
        var identity = AcceptanceInfrastructureLaneResolver.ResolveIdentity(settings, root);

        foreach (var layout in new[] { expanded, identity })
        {
            var owners = verifierClasses.ToDictionary(item => item.FullName,
                item => Assert.Single(AcceptanceLaneMembership.LanesIncluding(layout.Lanes, item.FullName)).Name,
                StringComparer.Ordinal);
            Assert.All(owners.Values, name => Assert.StartsWith(TestCollections.GoalAcceptanceVerifier + " ", name));
            foreach (var collection in JobAccountingCollectionFamily.Members)
                Assert.Single(verifierClasses.Where(item => item.Collection == collection)
                    .Select(item => owners[item.FullName]).Distinct(StringComparer.Ordinal));
        }

        Assert.StartsWith(pool.LaneNamePrefix + " ", Assert.Single(
            AcceptanceLaneMembership.LanesIncluding(expanded.Lanes, GetType().FullName!)).Name);
    }

    private static AcceptanceTestClassDescriptor[] VerifierClasses(IEnumerable<AcceptanceTestClassDescriptor> census) =>
        census.Where(item => item.Constraint == TestCollections.GoalAcceptanceVerifier).ToArray();
}
