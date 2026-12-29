using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;

public sealed class ReverseDependencyBreadthBoundTests
{
    private const string GitCliHubPath = "src/Mcg.AgentOrchestrator.Execution/Processes/GitCli.cs";
    private const string PipeDrainHubPath = "src/Mcg.AgentOrchestrator.Execution/Processes/PipeDrain.cs";
    private const string SqliteHubPath = "src/Mcg.AgentOrchestrator.Execution/Persistence/SqliteOrchestratorStateRepository.cs";

    [Fact]
    public void Apply_OverBound_RemovesOnlyReverseCheckAndPreservesSummary()
    {
        var unrelated = new RepositoryTestImpactCheck("changed tests", [], "existing reason");
        var plan = new RepositoryTestImpactPlan(true, false, "Original summary.", [ReverseCheck(34), unrelated]);

        var bounded = ReverseDependencyBreadthBound.Apply(plan, []);

        Assert.Same(unrelated, Assert.Single(bounded.Checks));
        Assert.StartsWith("Original summary. reach-deferred-breadth:", bounded.Summary);
        Assert.Contains("breadth was deferred to the full gate", bounded.Summary);
        Assert.EndsWith("selected_classes=34 exceeds bound=33", bounded.Summary);
    }

    [Fact]
    public void Apply_Exactly33DistinctClasses_KeepsCheck()
    {
        var plan = new RepositoryTestImpactPlan(true, false, "Original summary.", [ReverseCheck(33)]);

        Assert.Same(plan, ReverseDependencyBreadthBound.Apply(plan, []));
    }

    [Theory]
    [InlineData(GitCliHubPath)]
    [InlineData(PipeDrainHubPath)]
    [InlineData(SqliteHubPath)]
    public void Apply_HubFileBelowBound_RemovesReverseCheck(string hubPath)
    {
        var plan = new RepositoryTestImpactPlan(true, false, "", [ReverseCheck(1)]);

        var bounded = ReverseDependencyBreadthBound.Apply(plan, [hubPath]);

        Assert.Empty(bounded.Checks);
        Assert.StartsWith("reach-deferred-breadth:", bounded.Summary);
        Assert.Contains("breadth was deferred to the full gate", bounded.Summary);
        Assert.EndsWith($"reason=hub_file={hubPath}", bounded.Summary);
    }

    [Theory]
    [InlineData("src/Mcg.AgentOrchestrator.Execution/Processes/Other.cs")]
    [InlineData("src/Other/GitCli.cs")]
    [InlineData("nested/" + GitCliHubPath)]
    public void Apply_NonHubBelowBound_KeepsCheck(string changedPath)
    {
        var plan = new RepositoryTestImpactPlan(true, false, "Original summary.", [ReverseCheck(1)]);

        Assert.Same(plan, ReverseDependencyBreadthBound.Apply(plan, [changedPath]));
    }

    [Fact]
    public void Apply_OverBoundAndHubFiles_ReportsEveryReasonInStableOrder()
    {
        var plan = new RepositoryTestImpactPlan(true, false, "", [ReverseCheck(34)]);

        var bounded = ReverseDependencyBreadthBound.Apply(plan,
            [@".\SRC\MCG.AGENTORCHESTRATOR.EXECUTION\PROCESSES\GITCLI.CS", SqliteHubPath, SqliteHubPath]);

        Assert.Empty(bounded.Checks);
        Assert.EndsWith(
            $"reason=selected_classes=34 exceeds bound=33; hub_file={SqliteHubPath}; hub_file={GitCliHubPath}",
            bounded.Summary);
        Assert.DoesNotContain('\n', bounded.Summary);
    }

    [Fact]
    public void Apply_HubFileWithoutReverseCheck_KeepsPlan()
    {
        var plan = new RepositoryTestImpactPlan(true, false, "Original summary.", []);

        Assert.Same(plan, ReverseDependencyBreadthBound.Apply(plan, [GitCliHubPath]));
    }

    [Fact]
    public void Apply_OverBoundWithDirectReference_KeepsOnlyDirectClassesAndNamesDropped()
    {
        using var fixture = new PreTesterReverseDependencySelectionFixture();
        var plan = PlanWithConsumers(fixture, PreTesterCoupledClassSelectionsFixture.Source,
            "NewContract", "DirectContractTests", 34);
        Assert.Equal(35, ReverseCheck(plan).TestClassSelections!.Count);

        var bounded = ReverseDependencyBreadthBound.Apply(plan, []);

        AssertDirectCheck(bounded, "DirectContractTests");
        var dropped = string.Join(", ", Enumerable.Range(0, 34).Select(index => $"LaterHopTests{index:D2}"));
        Assert.EndsWith($"dropped={dropped}; reason=selected_classes=35 exceeds bound=33", bounded.Summary);
    }

    [Fact]
    public void CostGateSkip_WithDirectReference_KeepsDirectClassesAndNamesDropped()
    {
        using var fixture = new PreTesterReverseDependencySelectionFixture();
        var plan = PlanWithConsumers(fixture, PreTesterCoupledClassSelectionsFixture.Source,
            "NewContract", "DirectContractTests", 2);
        var lines = new List<string>();
        var filtered = ReverseDependencyEvidenceCostGate.Apply(plan, selections =>
        {
            Assert.Equal(new[] { "DirectContractTests", "LaterHopTests00", "LaterHopTests01" }, selections);
            return new(50, 100, 0);
        }, lines.Add);

        AssertDirectCheck(filtered, "DirectContractTests");
        var line = Assert.Single(lines);
        Assert.Contains("decision=skip", line);
        Assert.EndsWith("reach-skipped-cost: LaterHopTests00, LaterHopTests01 not run before review; " +
            $"kept_direct=DirectContractTests; {line}", filtered.Summary);
    }

    [Fact]
    public void Plan_MainFullVerificationRunnerChange_KeepsTreeReuseTestsThroughBothGates()
    {
        const string path = "src/Mcg.AgentOrchestrator.App/Orchestration/MainFullVerificationRunner.cs";
        const string direct = "MainFullVerificationTreeReuseTests";
        using var fixture = new PreTesterReverseDependencySelectionFixture();
        var plan = PlanWithConsumers(fixture, path, "MainFullVerificationRunner", direct, 34);
        Assert.Equal(35, ReverseCheck(plan).TestClassSelections!.Count);

        var bounded = ReverseDependencyBreadthBound.Apply(plan, [path]);
        AssertDirectCheck(bounded, direct);
        var lines = new List<string>();
        var filtered = ReverseDependencyEvidenceCostGate.Apply(bounded, _ => new(50, 100, 0), lines.Add);

        Assert.Contains("decision=skip", Assert.Single(lines));
        AssertDirectCheck(filtered, direct);
    }

    private static RepositoryTestImpactPlan PlanWithConsumers(PreTesterReverseDependencySelectionFixture fixture,
        string path, string type, string direct, int laterCount)
    {
        fixture.Write(path, $"public class {type} {{ }}");
        fixture.Test(direct, type);
        fixture.Write(PreTesterReverseDependencySelectionFixture.TestRoot + "ContractHelper.cs",
            $"public class ContractHelper {{ public {type} Create() => new {type}(); }}");
        for (var index = 0; index < laterCount; index++)
            fixture.Test($"LaterHopTests{index:D2}", "ContractHelper");

        return RepositoryTestImpactPlanner.Plan(RepositoryChangeClassifier.Classify([path]), fixture.Root);
    }

    private static RepositoryTestImpactCheck ReverseCheck(RepositoryTestImpactPlan plan) =>
        Assert.Single(plan.Checks, RepositoryTestImpactPlanner.IsFocusedReverseDependentCheck);

    private static void AssertDirectCheck(RepositoryTestImpactPlan plan, string expected)
    {
        var check = ReverseCheck(plan);
        Assert.Equal(expected, Assert.Single(check.TestClassSelections!));
        Assert.Equal($"FullyQualifiedName~{expected}", check.Command[^1]);
    }

    private static RepositoryTestImpactCheck ReverseCheck(int distinctClassCount)
    {
        var classes = Enumerable.Range(0, distinctClassCount).Select(index => $"DependentTests{index}").ToArray();
        return new RepositoryTestImpactCheck(ReverseDependencyEvidenceCostGate.CheckName,
            [], "reverse-dependent coverage", RepositoryTestProject.Infrastructure, [.. classes, classes[0]]);
    }
}
