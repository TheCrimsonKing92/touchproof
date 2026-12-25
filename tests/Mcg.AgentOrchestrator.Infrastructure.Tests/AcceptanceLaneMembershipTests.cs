using System.Reflection;
using Mcg.AgentOrchestrator.Infrastructure;

[LiveTreeStructural]
public sealed class AcceptanceLaneMembershipTests
{
    [Fact]
    public void LocalHostOnlyMethodsUseTheHostBoundBuildSlotConstraint()
    {
        var repository = InfrastructureTestSupport.FindRepositoryRoot();
        var settings = AcceptanceGateEngineSettings.Load(repository);
        var plan = AcceptanceInfrastructureLaneResolver.ResolveIdentity(settings, repository);
        var classes = typeof(AcceptanceLaneMembershipTests).Assembly.GetTypes()
            .Where(type => !type.IsAbstract)
            .Where(type => type.GetMethods().Any(method =>
                method.IsDefined(typeof(Xunit.FactAttribute), inherit: true) &&
                (HasLocalHostTrait(type) || HasLocalHostTrait(method)))).ToArray();

        Assert.NotEmpty(classes);
        var hostOnlyLane = Assert.Single(plan.Lanes, lane =>
            lane.Name.StartsWith("DotnetBuildSlotsHostOnly ", StringComparison.Ordinal));
        Assert.All(classes, type =>
        {
            var lane = Assert.Single(AcceptanceLaneMembership.LanesIncluding(plan.Lanes, type.FullName!));
            Assert.Equal(hostOnlyLane.Name, lane.Name);
        });

        const string sharedKey = "xunit:DotnetBuildSlots";
        const string hostKey = "host:DotnetBuildSlotsHostOnly";
        var standardLane = Assert.Single(plan.Lanes, lane =>
            lane.Name.StartsWith("DotnetBuildSlots ", StringComparison.Ordinal));
        Assert.Contains(sharedKey, standardLane.ExclusiveResourceKeys);
        Assert.Contains(sharedKey, hostOnlyLane.ExclusiveResourceKeys);
        Assert.Contains(hostKey, hostOnlyLane.ExclusiveResourceKeys);

        // Even an executor configured to accept the host key must keep this lane local.
        string[] allowedKeys = [sharedKey, hostKey];
        Assert.Null(RemoteLaneResourceEligibility.ExclusionReason(
            standardLane.ExclusiveResourceKeys, standardLane.RequiresBuildSystemChange, allowedKeys));
        Assert.Equal($"exclusive-key:{hostKey}", RemoteLaneResourceEligibility.ExclusionReason(
            hostOnlyLane.ExclusiveResourceKeys, hostOnlyLane.RequiresBuildSystemChange, allowedKeys));
    }

    private static bool HasLocalHostTrait(MemberInfo member) =>
        member.GetCustomAttributes<Xunit.TraitAttribute>(inherit: true)
            .Any(trait => trait.Name == "Category" && trait.Value == "LocalHostOnly");

    [Fact]
    public void ClassificationRestrictsHostOnlyTraitsAndLaneMembership()
    {
        var repository = InfrastructureTestSupport.FindRepositoryRoot();
        var rows = DotnetBuildSlotsHostOnlyClassificationTests.ReadClassification(repository);
        var tests = DotnetBuildSlotsHostOnlyClassificationTests.DiscoverTests()
            .ToLookup(test => (test.Class.FullName!, test.Method.Name));
        foreach (var row in rows.Where(row => row.Verdict == DotnetBuildSlotsHostOnlyClassificationTests.Ordinary))
        {
            var test = Assert.Single(tests[(row.CurrentClass, row.Test)]);
            Assert.False(DotnetBuildSlotsHostOnlyClassificationTests.HasHostOnlyCollection(test.Class));
            Assert.False(HasLocalHostTrait(test.Class) || HasLocalHostTrait(test.Method), row.Test);
            Assert.False(HasHostOnlyIsolation(test.Class) || HasHostOnlyIsolation(test.Method), row.Test);
        }

        var settings = AcceptanceGateEngineSettings.Load(repository);
        var plan = AcceptanceInfrastructureLaneResolver.ResolveIdentity(settings, repository);
        var hostLanes = plan.Lanes.Where(lane =>
            lane.Name.StartsWith(DotnetBuildSlotsHostOnlyClassificationTests.HostOnly + " ", StringComparison.Ordinal)).ToArray();
        var rootAssembly = typeof(AcceptanceLaneMembershipTests).Assembly;
        var retained = rows.Where(row => row.Verdict is DotnetBuildSlotsHostOnlyClassificationTests.BreakawayRequired
                or DotnetBuildSlotsHostOnlyClassificationTests.HostToolRequired)
            .Where(row => rootAssembly.GetType(row.CurrentClass) is not null)
            .ToLookup(row => row.CurrentClass, StringComparer.Ordinal);
        var members = AcceptanceInfrastructureLaneResolver.ResolveClassCensus(settings, repository)
            .Where(test => AcceptanceLaneMembership.LanesIncluding(hostLanes, test.FullName).Count > 0)
            .Select(test => test.FullName).ToHashSet(StringComparer.Ordinal);

        Assert.Equal(retained.Select(group => group.Key).Order(StringComparer.Ordinal), members.Order(StringComparer.Ordinal));
        Assert.All(rows.Where(row => members.Contains(row.CurrentClass)),
            row => Assert.NotEqual(DotnetBuildSlotsHostOnlyClassificationTests.Ordinary, row.Verdict));
    }

    private static bool HasHostOnlyIsolation(MemberInfo member) =>
        member.GetCustomAttributes<Xunit.TraitAttribute>(inherit: true)
            .Any(trait => trait.Name == "Isolation" && trait.Value == DotnetBuildSlotsHostOnlyClassificationTests.HostOnly);
}
