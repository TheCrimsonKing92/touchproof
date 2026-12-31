// Parallel-safe: reads repository lanes and builds options in a private workspace.
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;
using Mcg.AgentOrchestrator.Infrastructure.Tests;
using Cohort = AcceptanceCohortWorkflowTestsLongCohortRepeatedRuns;

[LiveTreeStructural]
public sealed class AcceptanceMainVerificationFullVerificationOnlyTests
{
    [Fact]
    public void MainOptionsIncludeTaggedMethodsForSuiteAndShard()
    {
        using var fixture = new ConductorStartSupport.Fixture();
        var suite = MainFullVerificationRunner.BuildMainVerificationOptions(fixture.Workspace, "abcdef123456");
        var shard = MainFullVerificationRunner.BuildMainVerificationOptions(fixture.Workspace, "abcdef123456",
            shardClasses: new HashSet<string> { typeof(Cohort).FullName! });

        Assert.Null(suite.MainShardClasses);
        Assert.Contains(typeof(Cohort).FullName!, shard.MainShardClasses!);
        Assert.False(suite.ExcludeFullVerificationOnly);
        Assert.False(shard.ExcludeFullVerificationOnly);
    }

    [Fact]
    public void OnlyMainLanesSelectTaggedCohortMethod()
    {
        var type = typeof(Cohort);
        var method = type.GetMethod(nameof(Cohort.ProductionBatch_LongCohortGateLandsBothGoalsAcrossRepeatedRuns))!;
        var traits = method.GetCustomAttributes(typeof(TraitAttribute), false).Cast<TraitAttribute>()
            .Select(trait => new KeyValuePair<string, string>(trait.Name, trait.Value)).ToArray();
        Assert.Contains(new KeyValuePair<string, string>("Category", "FullVerificationOnly"), traits);
        var test = new MtpTestRunnerScriptTests.ManagedTestDescriptor(
            method.Name, method.Name, type.FullName!, method.Name, traits);
        var root = InfrastructureTestSupport.FindRepositoryRoot();
        var settings = AcceptanceGateEngineSettings.Load(root);
        var main = AcceptanceInfrastructureLaneResolver.ResolveExecution(settings, root, excludeFullVerificationOnly: false);
        var routine = AcceptanceInfrastructureLaneResolver.ResolveExecution(settings, root);
        var lane = Assert.Single(AcceptanceLaneMembership.LanesIncluding(main.Lanes, test.TypeName));
        var defaultLane = Assert.Single(AcceptanceLaneMembership.LanesIncluding(routine.Lanes, test.TypeName));
        Assert.StartsWith("Balanced ", lane.Name, StringComparison.Ordinal);
        Assert.Equal(lane.Name, defaultLane.Name);

        var arguments = AcceptanceCheckCommandBuilder.TranslateResolvedLaneFilter(lane.Filter).ToArray();
        Assert.True(AcceptanceCheckCommandBuilder.HasMtpTraitExclusion(arguments, "Category=HostIntegration"));
        Assert.False(AcceptanceCheckCommandBuilder.HasMtpTraitExclusion(arguments, "Category=FullVerificationOnly"));
        Assert.Single(MtpFilterArgumentSemantics.Select(arguments, [test]));

        var defaults = AcceptanceCheckCommandBuilder.TranslateResolvedLaneFilter(defaultLane.Filter).ToArray();
        Assert.True(AcceptanceCheckCommandBuilder.HasMtpTraitExclusion(defaults, "Category=FullVerificationOnly"));
        Assert.Empty(MtpFilterArgumentSemantics.Select(defaults, [test]));
    }
}
