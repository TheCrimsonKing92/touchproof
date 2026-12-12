using System.Reflection;
using Mcg.AgentOrchestrator.Infrastructure;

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
}
