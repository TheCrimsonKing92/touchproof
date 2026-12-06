using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class SoloRepairTickRevisionMemoTests
{
    private static readonly ConductorAutonomyPolicy Policy = ConductorAutonomyPolicy.Permissive;

    [Fact]
    public async Task ThreeGatesInOneTickShareOneRevisionRead()
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var driver = await CreateDriverWithPassedRepair(fixture);
        var coordinator = Assert.IsType<SoloBaselineRepairCoordinator>(driver._soloBaselineRepair);
        var goal = fixture.Goal;
        var pair = new GateReadyCandidateRevisionPair(fixture.Context.CandidateSha, fixture.Context.MainSha);
        var reads = 0;
        driver.CohortAttributionRevisionReader = _ => { reads++; return pair; };

        using var tick = driver.BeginTestImpactPlanTick();
        driver.BeginTick(fixture.Kernel, 1);

        Assert.Null(coordinator.HoldIfUnprepared(goal, goal.Id.Value[..8], Policy));
        Assert.True(coordinator.HasObligations(goal));
        Assert.Equal(pair, coordinator.ReadCurrentPassedRetainedFindingPair(goal, _ => pair.MainRevision));
        Assert.Equal(1, reads);
    }

    [Fact]
    public async Task BeginTickReadsChangedHeadAndScopeDisposalBypassesMemo()
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var driver = await CreateDriverWithPassedRepair(fixture);
        var coordinator = Assert.IsType<SoloBaselineRepairCoordinator>(driver._soloBaselineRepair);
        var goal = fixture.Goal;
        var main = fixture.Context.MainSha;
        var first = new GateReadyCandidateRevisionPair(fixture.Context.CandidateSha, main);
        var reads = 0;
        driver.CohortAttributionRevisionReader = _ =>
        {
            reads++;
            return new(fixture.Git("rev-parse", "HEAD"), main);
        };

        GateReadyCandidateRevisionPair? ReadPassedPair() =>
            coordinator.ReadCurrentPassedRetainedFindingPair(goal, _ => main);

        using (driver.BeginTestImpactPlanTick())
        {
            driver.BeginTick(fixture.Kernel, 1);
            Assert.Equal(first, ReadPassedPair());

            fixture.Git("commit", "--allow-empty", "-m", "Advance candidate");
            var second = new GateReadyCandidateRevisionPair(fixture.Git("rev-parse", "HEAD"), main);
            Assert.NotEqual(first, second);

            driver.BeginTick(fixture.Kernel, 1);
            Assert.Equal(first, ReadPassedPair());
            Assert.Equal(1, reads);

            driver.BeginTick(fixture.Kernel, 2);
            Assert.Equal(second, ReadPassedPair());
            Assert.Equal(2, reads);
        }

        fixture.Git("commit", "--allow-empty", "-m", "Advance candidate outside tick");
        var third = new GateReadyCandidateRevisionPair(fixture.Git("rev-parse", "HEAD"), main);
        Assert.Equal(third, ReadPassedPair());
        Assert.Equal(third, ReadPassedPair());
        Assert.Equal(4, reads);

        driver.BeginTick(fixture.Kernel, 3);
        Assert.Equal(third, ReadPassedPair());
        Assert.Equal(third, ReadPassedPair());
        Assert.Equal(6, reads);
    }

    [Fact]
    public async Task WalkReconcilesAdvancedMainAfterAdmissionInSameTick()
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var workspace = SoloRepairWorkflowTests.Workspace(fixture);
        var driver = await CreateDriverWithPassedRepair(fixture, workspace);
        var coordinator = Assert.IsType<SoloBaselineRepairCoordinator>(driver._soloBaselineRepair);
        var goal = fixture.Goal;
        var worktree = GoalWorktrees.Ensure(fixture.Repo, goal.Id);
        SoloRepairWorkflowTests.RunGit(worktree, "merge", "--ff-only", fixture.Context.CandidateSha);
        var admissionPair = new GateReadyCandidateRevisionPair(fixture.Context.CandidateSha, fixture.Context.MainSha);
        Assert.Equal(admissionPair, ConductorGitRevisionReader.TryReadGoalPair(fixture.Repo, "main", goal.Id));
        Assert.True(fixture.Kernel.RouteRecordedAcceptanceFailure(goal.Id, "Fixture solo failure."));

        using var tick = driver.BeginTestImpactPlanTick();
        driver.BeginTick(fixture.Kernel, 1);
        Assert.True(coordinator.HasObligations(goal));

        fixture.Git("checkout", "main");
        fixture.Git("commit", "--allow-empty", "-m", "Advance main during admission");
        var main = fixture.Git("rev-parse", "HEAD");
        Assert.NotEqual(admissionPair.MainRevision, main);
        var walkPair = admissionPair with { MainRevision = main };
        Assert.Equal(walkPair, ConductorGitRevisionReader.TryReadGoalPair(fixture.Repo, "main", goal.Id));

        driver.BeginTick(fixture.Kernel, 1);
        Assert.Null(coordinator.HoldIfUnprepared(goal, goal.Id.Value[..8], Policy));
        var store = new SoloBaselineRepairStore(Path.Combine(workspace.OrchestratorDirectory, SoloBaselineRepairStore.FileName));
        SoloRepairWorkflowTests.RecordPassedValidation(store, Assert.Single(store.ReadFindings(goal.Id.Value)), main);

        SoloRepairWorkflowTests.AssertFreshRepairGate(driver.AdvanceOnce(goal, Policy), goal, main);
    }

    [Fact]
    public async Task NullRevisionResultIsSharedAndPreservesGateOutcomes()
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var driver = await CreateDriverWithPassedRepair(fixture);
        var coordinator = Assert.IsType<SoloBaselineRepairCoordinator>(driver._soloBaselineRepair);
        var goal = fixture.Goal;
        var prefix = goal.Id.Value[..8];
        var reads = 0;
        driver.CohortAttributionRevisionReader = _ => { reads++; return null; };

        var baseline = Assert.IsType<ConductorAdvanceResult>(coordinator.HoldIfUnprepared(goal, prefix, Policy));
        var baselineHold = Assert.IsType<ConductorAdvanceOutcome.Held>(baseline.Outcome);
        Assert.True(coordinator.HasObligations(goal));
        Assert.Null(coordinator.ReadCurrentPassedRetainedFindingPair(goal, _ => fixture.Context.MainSha));
        Assert.Equal(3, reads);

        using var tick = driver.BeginTestImpactPlanTick();
        driver.BeginTick(fixture.Kernel, 1);
        var result = Assert.IsType<ConductorAdvanceResult>(coordinator.HoldIfUnprepared(goal, prefix, Policy));
        var hold = Assert.IsType<ConductorAdvanceOutcome.Held>(result.Outcome);
        Assert.Equal(baselineHold.Reason, hold.Reason);
        Assert.True(coordinator.HasObligations(goal));
        Assert.Null(coordinator.ReadCurrentPassedRetainedFindingPair(goal, _ => fixture.Context.MainSha));
        Assert.Equal(4, reads);
    }

    [Fact]
    public void DistinctGoalsUseSeparateEntriesAndFailedReadsCanRetry()
    {
        var memo = new SoloRepairTickRevisionMemo();
        var firstGoal = GoalId.New();
        var secondGoal = GoalId.New();
        var first = new GateReadyCandidateRevisionPair("first", "main");
        var second = new GateReadyCandidateRevisionPair("second", "main");
        var failure = new InvalidOperationException("Revision read failed.");

        memo.SetTickScopeActive(true);

        Assert.Same(failure, Assert.Throws<InvalidOperationException>(() => memo.Read(firstGoal, () => throw failure)));
        Assert.Same(first, memo.Read(firstGoal, () => first));
        Assert.Same(second, memo.Read(secondGoal, () => second));
        Assert.Same(first, memo.Read(new GoalId(firstGoal.Value), () => throw failure));
        Assert.Same(second, memo.Read(secondGoal, () => throw failure));
    }

    private static async Task<ConductorDriver> CreateDriverWithPassedRepair(SoloAttributedFailureRouteFixture fixture,
        OrchestratorWorkspace? workspace = null)
    {
        workspace ??= SoloRepairWorkflowTests.Workspace(fixture);
        await fixture.Produce(baselineFails: true, singleRow: true);
        var failure = fixture.Summary;
        var receipt = Assert.IsType<SoloAcceptanceFailureReceipt>(failure.SoloFailureReceipt);
        fixture.Kernel.RecordAcceptanceFailure(fixture.Goal.Id, failure.FailedChecks!, failure.BranchHeadSha,
            failure.MainHeadSha, failure.CheckAttributions, failure.BaselineAttestation, failure.AttemptId, receipt);
        var partition = Assert.IsType<SoloRepairPartition>(SoloAcceptanceFailureReceiptReader.ReadRepairPartition(
            fixture.Goal, fixture.Context, failure));
        var finding = Assert.Single(partition.Findings);
        Assert.True(finding.Inherited, finding.Reason);
        var store = new SoloBaselineRepairStore(Path.Combine(workspace.OrchestratorDirectory, SoloBaselineRepairStore.FileName));
        store.Retain(fixture.Goal.Id.Value, [finding]);
        SoloRepairWorkflowTests.RecordPassedValidation(store, finding, fixture.Context.MainSha);
        return new(fixture.Kernel, workspace, new SoloRepairWorkflowTests.ControlledVerifier(fixture.Root),
            AgentCatalog.Default().Agents, WorkerProfileCatalog.Default(), runAcceptanceAttemptsInCurrentProcess: true);
    }
}
