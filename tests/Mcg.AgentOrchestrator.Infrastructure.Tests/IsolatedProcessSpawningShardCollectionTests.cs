using System.Reflection;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel safe: only reads collection metadata and the checked-in acceptance manifest.
public sealed class IsolatedProcessSpawningShardCollectionTests
{
    private const string OriginalCollection = "IsolatedProcessSpawning";
    private const string LaneName = "Process spawning parallel";
    private const string SerialLaneName = "Process spawning";

    private static readonly IReadOnlyDictionary<string, Type[]> Shards = new Dictionary<string, Type[]>(StringComparer.Ordinal)
    {
        [IsolatedProcessSpawningShardCollections.ShardA] = [typeof(ConductorDriverTestsFindingEvidenceReuse)],
        [IsolatedProcessSpawningShardCollections.ShardB] = [typeof(MtpManagedFilterDiscoveryTests), typeof(MtpNoBuildReceiptIdentityTests)],
        [IsolatedProcessSpawningShardCollections.ShardC] = [typeof(WorkerDispatchTestsModelSelection), typeof(CliHelpTests), typeof(ExcessWorkerRoundAnalysisScriptTests)]
    };

    [Xunit.Fact]
    public void ShardsHaveParallelIsolatedDefinitionsAndExactMembers()
    {
        var assembly = typeof(IsolatedProcessSpawningShardCollectionTests).Assembly;
        var types = assembly.GetTypes();
        var definitions = types.Select(type => (Type: type,
                Definition: type.GetCustomAttribute<Xunit.CollectionDefinitionAttribute>()))
            .Where(item => item.Definition?.Name?.StartsWith("IsolatedProcessSpawningShard", StringComparison.Ordinal) == true)
            .ToArray();

        Xunit.Assert.Equal(3, definitions.Length);
        Xunit.Assert.Equal(Shards.Keys.Order(StringComparer.Ordinal),
            definitions.Select(item => item.Definition!.Name!).Order(StringComparer.Ordinal));
        foreach (var (type, definition) in definitions)
        {
            Xunit.Assert.True(type.IsPublic && type.IsSealed);
            Xunit.Assert.False(definition!.DisableParallelization);
            Xunit.Assert.True(typeof(Xunit.ICollectionFixture<IsolatedDotnetRootFixture>).IsAssignableFrom(type));
            Xunit.Assert.Null(type.GetCustomAttribute<ProcessLocalTestCollectionAttribute>());
        }

        foreach (var (name, expected) in Shards)
        {
            var members = types.Where(type => DeclaredCollection(type) == name).ToArray();
            Xunit.Assert.Equal(expected.Select(type => type.FullName).Order(StringComparer.Ordinal),
                members.Select(type => type.FullName).Order(StringComparer.Ordinal));
            Xunit.Assert.Contains(name, LaneIsolatedRootScanner.IsolatedCollections(assembly));
        }
        Xunit.Assert.Contains(OriginalCollection, LaneIsolatedRootScanner.IsolatedCollections(assembly));
    }

    [Xunit.Fact]
    public void ShardMembersRemainInExactlyTheProcessSpawningParallelLane()
    {
        var lanes = LoadLanes();
        var resolved = AcceptanceLaneMembership.ResolveOwnedCollections(lanes, Descriptors(RunnableTypes()));
        AssertShardMembership(resolved);
    }

    [Xunit.Fact]
    public void UnchangedCandidateFindingRouteHasExplicitParallelMembership()
    {
        var className = typeof(ConductorDriverTestsUnchangedCandidateFindingRoute).FullName!;
        var lane = Xunit.Assert.Single(AcceptanceLaneMembership.LanesIncluding(LoadLanes(), className));

        Xunit.Assert.Equal(LaneName, lane.Name);
        Xunit.Assert.Contains($"FullyQualifiedName~{className}", lane.Filter.Split('|'));
    }

    [Xunit.Fact]
    public void ShardMovePreservesEveryClassLaneMembership() =>
        AssertProcessSpawningLaneInvariants(LoadLanes(), RunnableTypes());

    [Xunit.Fact]
    public void LaneInvariantsAcceptSingleClassMoveAndRejectDuplicateMembership()
    {
        var lanes = LoadLanes();
        var types = RunnableTypes();
        var descriptors = Descriptors(types);
        var (type, destination, moved, duplicate) = FindSingleClassMove(lanes, types, descriptors)
            ?? throw new Xunit.Sdk.XunitException("Neither Process spawning lane has an independently movable class selector.");

        var resolvedMove = AcceptanceLaneMembership.ResolveOwnedCollections(moved, descriptors);
        Xunit.Assert.Equal(destination, Xunit.Assert.Single(LaneNames(resolvedMove, type)));
        AssertProcessSpawningLaneInvariants(moved, types);

        var resolvedDuplicate = AcceptanceLaneMembership.ResolveOwnedCollections(duplicate, descriptors);
        Xunit.Assert.Equal(new[] { SerialLaneName, LaneName }, LaneNames(resolvedDuplicate, type));
        var failure = Xunit.Assert.ThrowsAny<Xunit.Sdk.XunitException>(
            () => AssertProcessSpawningLaneInvariants(duplicate, types));
        Xunit.Assert.Contains($"'{type.FullName}' belongs to both '{SerialLaneName}' and '{LaneName}'", failure.Message);
    }

    private static void AssertProcessSpawningLaneInvariants(IReadOnlyList<AcceptanceTestLane> lanes, Type[] types)
    {
        var lane = Xunit.Assert.Single(lanes, item => item.Name == LaneName);
        Xunit.Assert.Empty(lane.ExclusiveResourceKeys);
        Xunit.Assert.Empty(lane.OwnedCollections);

        Xunit.Assert.NotEmpty(types);
        var actual = Descriptors(types);
        var baseline = actual.Select(item => Shards.ContainsKey(item.Collection ?? "")
            ? item with { Collection = OriginalCollection }
            : item).ToArray();
        var resolvedActual = AcceptanceLaneMembership.ResolveOwnedCollections(lanes, actual);
        var resolvedBaseline = AcceptanceLaneMembership.ResolveOwnedCollections(lanes, baseline);
        AssertShardMembership(resolvedActual);

        var memberships = types.Select(type => (Type: type, Names: LaneNames(resolvedActual, type))).ToArray();
        foreach (var (type, actualNames) in memberships)
        {
            var baselineNames = LaneNames(resolvedBaseline, type);
            Xunit.Assert.True(actualNames.SequenceEqual(baselineNames, StringComparer.Ordinal),
                $"{type.FullName}: actual={{{string.Join(", ", actualNames)}}}, baseline={{{string.Join(", ", baselineNames)}}}");
        }

        foreach (var (type, names) in memberships)
        {
            Xunit.Assert.False(names.Contains(SerialLaneName) && names.Contains(LaneName),
                $"'{type.FullName}' belongs to both '{SerialLaneName}' and '{LaneName}'.");
        }
    }

    private static void AssertShardMembership(IReadOnlyList<AcceptanceTestLane> resolved)
    {
        foreach (var type in Shards.Values.SelectMany(types => types))
        {
            Xunit.Assert.Equal(LaneName,
                Xunit.Assert.Single(AcceptanceLaneMembership.LanesIncluding(resolved, type.FullName!)).Name);
        }
    }

    private static (Type Type, string Destination, AcceptanceTestLane[] Moved, AcceptanceTestLane[] Duplicate)?
        FindSingleClassMove(IReadOnlyList<AcceptanceTestLane> lanes, Type[] types, AcceptanceTestClassDescriptor[] descriptors)
    {
        var parallel = Xunit.Assert.Single(lanes, lane => lane.Name == LaneName);
        var serial = Xunit.Assert.Single(lanes, lane => lane.Name == SerialLaneName);
        var resolved = AcceptanceLaneMembership.ResolveOwnedCollections(lanes, descriptors);

        foreach (var (source, destination) in new[] { (parallel, serial), (serial, parallel) })
        {
            var selectors = source.Filter.Split('|');
            foreach (var selector in selectors.Order(StringComparer.Ordinal))
            {
                if (selector.IndexOfAny(['(', ')', '&']) >= 0)
                    continue;

                var selectorLane = source with { Filter = selector };
                var matches = AcceptanceLaneMembership.CreateClassMatcher(selectorLane);
                var matchedTypes = types.Where(type => matches(type.FullName!)).Take(2).ToArray();
                if (matchedTypes.Length != 1)
                    continue;

                var type = matchedTypes[0];
                if (AcceptanceLaneMembership.MatchingIncludePatterns(selectorLane, type.FullName!).Count == 0 ||
                    Shards.ContainsKey(DeclaredCollection(type) ?? "") ||
                    type == typeof(ConductorDriverTestsUnchangedCandidateFindingRoute) ||
                    !LaneNames(resolved, type).SequenceEqual([source.Name]))
                    continue;

                var remainingSelectors = selectors.ToList();
                remainingSelectors.Remove(selector);
                var reducedSource = source with { Filter = string.Join('|', remainingSelectors) };
                var extendedDestination = destination with { Filter = string.Join('|', destination.Filter, selector) };
                var duplicate = lanes.Select(lane => lane.Name == destination.Name ? extendedDestination : lane).ToArray();
                var moved = duplicate.Select(lane => lane.Name == source.Name ? reducedSource : lane).ToArray();
                var resolvedMove = AcceptanceLaneMembership.ResolveOwnedCollections(moved, descriptors);
                if (LaneNames(resolvedMove, type).SequenceEqual([destination.Name]))
                    return (type, destination.Name, moved, duplicate);
            }
        }

        return null;
    }

    private static IReadOnlyList<AcceptanceTestLane> LoadLanes() =>
        AcceptanceGateEngineSettings.Load(InfrastructureTestSupport.FindRepositoryRoot()).InfrastructureTestLanes;

    private static Type[] RunnableTypes() =>
        typeof(IsolatedProcessSpawningShardCollectionTests).Assembly.GetTypes()
            .Where(type => type is { IsClass: true, IsAbstract: false, ContainsGenericParameters: false } &&
                type.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                    .Any(method => method.GetCustomAttributes(inherit: true).Any(attribute => attribute is Xunit.FactAttribute)))
            .ToArray();

    private static string? DeclaredCollection(Type type) =>
        type.GetCustomAttribute<Xunit.CollectionAttribute>(inherit: true)?.Name;

    private static AcceptanceTestClassDescriptor[] Descriptors(Type[] types) =>
        types.Select(type => new AcceptanceTestClassDescriptor(type.FullName!, DeclaredCollection(type))).ToArray();

    private static string[] LaneNames(IReadOnlyList<AcceptanceTestLane> lanes, Type type) =>
        AcceptanceLaneMembership.LanesIncluding(lanes, type.FullName!)
            .Select(lane => lane.Name).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
}
