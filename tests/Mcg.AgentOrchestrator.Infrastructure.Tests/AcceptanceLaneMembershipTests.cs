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
        Assert.All(classes, type =>
        {
            var lane = Assert.Single(AcceptanceLaneMembership.LanesIncluding(plan.Lanes, type.FullName!));
            Assert.StartsWith("DotnetBuildSlotsHostOnly ", lane.Name, StringComparison.Ordinal);
            Assert.Contains("host:DotnetBuildSlotsHostOnly", lane.ExclusiveResourceKeys);
        });
    }

    private static bool HasLocalHostTrait(MemberInfo member) =>
        member.GetCustomAttributes<Xunit.TraitAttribute>(inherit: true)
            .Any(trait => trait.Name == "Category" && trait.Value == "LocalHostOnly");
}
