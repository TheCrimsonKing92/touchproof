using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using Scenario = SoloRepairFindingRetirementTests.Scenario;

// Parallel-safe. The reconcile test owns its repository and database.
public sealed class SoloRepairMainMergeBaseMemoTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void UnchangedPairComputesOnce(bool expected)
    {
        var memo = new SoloRepairMainMergeBaseMemo();
        var goal = GoalId.New();
        var checks = 0;

        Assert.Equal(expected, memo.Read(goal, "candidate", "main", Check));
        Assert.Equal(expected, memo.Read(goal, "candidate", "main", Check));
        Assert.Equal(1, checks);

        Assert.Equal(expected, memo.Read(GoalId.New(), "candidate", "main", Check));
        Assert.Equal(expected, memo.Read(goal, "candidate", "main", Check));
        Assert.Equal(2, checks);

        bool? Check()
        {
            checks++;
            return expected;
        }
    }

    [Theory]
    [InlineData("next-candidate", "main")]
    [InlineData("candidate", "next-main")]
    public void ChangedCandidateOrMainRecomputes(string candidate, string main)
    {
        var memo = new SoloRepairMainMergeBaseMemo();
        var goal = GoalId.New();
        var checks = 0;

        Assert.True(memo.Read(goal, "candidate", "main", Check));
        Assert.False(memo.Read(goal, candidate, main, Check));
        Assert.False(memo.Read(goal, candidate, main, Check));
        Assert.Equal(2, checks);
        Assert.True(memo.Read(goal, "candidate", "main", Check));
        Assert.Equal(3, checks);

        bool? Check() => ++checks != 2;
    }

    [Fact]
    public void FailedCheckReturnsFalseAndIsNotCached()
    {
        var memo = new SoloRepairMainMergeBaseMemo();
        var goal = GoalId.New();
        var checks = 0;

        Assert.False(memo.Read(goal, "candidate", "main", Check));
        Assert.True(memo.Read(goal, "candidate", "main", Check));
        Assert.True(memo.Read(goal, "candidate", "main", Check));
        Assert.Equal(2, checks);

        bool? Check() => ++checks == 1 ? null : true;
    }

    [Fact]
    public void ThrownCheckLeavesNoEntry()
    {
        var memo = new SoloRepairMainMergeBaseMemo();
        var goal = GoalId.New();
        var checks = 0;
        var failure = new InvalidOperationException("Merge-base check failed.");

        Assert.Same(failure, Assert.Throws<InvalidOperationException>(() => memo.Read(goal, "candidate", "main", Check)));
        Assert.True(memo.Read(goal, "candidate", "main", Check));
        Assert.True(memo.Read(goal, "candidate", "main", Check));
        Assert.Equal(2, checks);

        bool? Check() => ++checks == 1 ? throw failure : true;
    }

    [Fact]
    public void ReconcileOnUnchangedRevisionsChecksMergeBaseOnce()
    {
        using var scenario = new Scenario();
        var finding = scenario.Finding(scenario.Candidate, "current");
        scenario.Retain(finding);
        var retained = Assert.Single(scenario.Store.ReadFindings(scenario.Goal.Id.Value));
        Assert.False(retained.Inherited);
        Assert.NotNull(retained.Request);

        var workspace = OrchestratorWorkspace.ForProject("solo-repair-test", Path.Combine(scenario.Root, "repo"),
            integrationBranch: "main", dataRootDirectory: Path.Combine(scenario.Root, "data"));
        Assert.Equal(scenario.StorePath, Path.Combine(workspace.OrchestratorDirectory, SoloBaselineRepairStore.FileName));
        var checks = new List<(string Candidate, string Main)>();
        var observed = scenario.Pair;
        var coordinator = new SoloBaselineRepairCoordinator(workspace, new AgentOrchestratorKernel(),
            new SoloRepairWorkflowTests.ControlledVerifier(scenario.Root), _ => observed,
            _ => null, () => throw new InvalidOperationException("Unexpected routing."),
            _ => GoalLifecycleFacts.None, (_, _, _, _) => LandingEscalationWriteResult.CompletedWithoutExternalSinks,
            (_, _) => throw new InvalidOperationException("Unexpected inline execution."),
            checkMainMergeBase: (_, candidate, main) =>
            {
                checks.Add((candidate, main));
                return false;
            });

        var firstPair = (scenario.Candidate, scenario.Main);
        Reconcile();
        Assert.Equal(firstPair, Assert.Single(checks));
        Reconcile();
        Assert.Equal(firstPair, Assert.Single(checks));

        scenario.MoveMain();
        Assert.NotEqual(firstPair.Main, scenario.Main);
        observed = observed with { MainRevision = scenario.Main };
        Reconcile();
        Assert.Equal(new[] { firstPair, (firstPair.Candidate, scenario.Main) }, checks);

        void Reconcile()
        {
            var result = coordinator.TryAdvance(scenario.Goal, scenario.Goal.Id.Value[..8], ConductorAutonomyPolicy.Permissive);
            var hold = Assert.IsType<ConductorAdvanceOutcome.Held>(result?.Outcome);
            Assert.Equal(SoloHoldReasons.RepairPending, hold.Decision?.DiscriminatingEvidence);
        }
    }
}
