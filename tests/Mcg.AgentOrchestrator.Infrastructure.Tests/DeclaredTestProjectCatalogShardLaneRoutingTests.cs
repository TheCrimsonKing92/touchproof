using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class DeclaredTestProjectCatalogShardLaneRoutingTests
{
    private const string SharedSource = "src/Mcg.AgentOrchestrator.Core/CatalogSharedInput.cs";
    private const string SyntheticProject = "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Synthetic/Mcg.AgentOrchestrator.Infrastructure.Synthetic.Tests.csproj";
    private const string SyntheticTestSource = "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Synthetic/CatalogSharedInputTests.cs";
    private static readonly DeclaredTestProjectCatalog Catalog = DeclaredTestProjectCatalog.Default.WithProject(
        new(SyntheticProject, ImpactCheck: "synthetic tests", PolicyShardCheck: true, ExtractedInfrastructure: true,
            ShardInputs: DeclaredTestProjectCatalog.ShardDependencies.Core, SharesInfrastructureFallback: true));

    [Fact]
    public void SharedSourceAndSyntheticTestSourceSelectTheSyntheticLane()
    {
        var topology = AcceptanceProjectTopologySource.ForCatalog(Catalog);
        var switches = new AcceptanceShardPolicySwitches(FullShards: false, ChangeScoped: true);
        var check = new GoalAcceptanceVerifier.AcceptanceManifestCheck
        {
            Name = "synthetic tests",
            Type = "dotnet-test",
            Project = SyntheticProject
        };

        var sharedPlan = AcceptancePolicyShardPlanner.BuildPolicyShardPlan([SharedSource], switches,
            CandidateTreeProbe.AssumeAllPresent, topology);
        Assert.True(sharedPlan.Applies);
        Assert.False(sharedPlan.ForceFull);
        Assert.True(AcceptancePolicyShardPlanner.IsRunnablePolicyShardCheck(check, sharedPlan));

        var testPlan = AcceptancePolicyShardPlanner.BuildPolicyShardPlan([SyntheticTestSource], switches,
            CandidateTreeProbe.AssumeAllPresent, topology);
        Assert.True(testPlan.Applies);
        Assert.False(testPlan.ForceFull);
        Assert.Equal(SyntheticProject, Assert.Single(testPlan.DependencyClosure));
        Assert.True(AcceptancePolicyShardPlanner.IsRunnablePolicyShardCheck(check, testPlan));
    }

    [Fact]
    public void PreTesterSelectionsRetainEachReverseDependentClassProject()
    {
        using var repository = new PreTesterCoupledClassSelectionsTests.Fixture();
        repository.Write(SharedSource, "public class CatalogSharedInput {}");
        repository.Test("InfrastructureConsumerTests", "CatalogSharedInput");
        repository.Write(SyntheticProject, """
            <Project><ItemGroup>
              <ProjectReference Include="../../../src/Mcg.AgentOrchestrator.Core/Mcg.AgentOrchestrator.Core.csproj" />
            </ItemGroup></Project>
            """);
        repository.Write(SyntheticTestSource, """
            public class CatalogSharedInputTests
            {
                [Xunit.Fact] public void ReadsSharedInput() { _ = new CatalogSharedInput(); }
            }
            """);

        var result = PreTesterReverseDependencySelections.Select(repository.Root, [SharedSource],
            selector: (root, paths) => RepositoryRecheckTestSelection.Read(root, paths, sourceTexts: null, catalog: Catalog),
            costDecision: _ => new(true, "fixture"));

        Assert.Equal(2, result.Selections.Count);
        Assert.Single(result.Selections, selection => selection is
            { TestProject: "Infrastructure.Tests", TestClass: "InfrastructureConsumerTests" });
        Assert.Single(result.Selections, selection => selection is
            { TestProject: "Infrastructure.Synthetic.Tests", TestClass: "CatalogSharedInputTests" });
    }
}
