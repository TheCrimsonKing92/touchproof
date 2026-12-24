using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using static Mcg.AgentOrchestrator.Infrastructure.Tests.LandingExecutorTestsDenylistOwnerHold;

// Parallel safe: each scenario owns its repository and stores; landing git hooks are flow-local.
public sealed class GroupedAdmissionOwnerApprovalHoldTests : Xunit.IClassFixture<IsolatedDotnetRootFixture>
{
    [Fact]
    public void Projection_PendingApproval_ExcludesUntilMatchingApprovalRecorded()
    {
        using var scenario = new PassedCohortReceiptScenarioFixture();
        var goal = scenario.Goals[0];
        Assert.Equal(GoalStatus.Verified, goal.Status);
        Assert.Empty(scenario.Kernel.GetPendingHumanInput(goal.Id));
        var solo = Assert.IsType<GateReadyCandidateProjectionResult.Ready>(
            scenario.Driver.ProjectGateReadyCandidate(goal, ConductorAutonomyPolicy.Permissive));
        Assert.Equal(GoalLifecycleState.Verified, solo.Projection.LifecycleState);
        Assert.Equal(scenario.CandidateRevisions[0], solo.Projection.CandidateRevision);

        var progress = new List<string>();
        var candidates = Project();
        var held = Assert.IsType<GateReadyCandidateProjectionResult.Excluded>(candidates[0].ProjectionResult);
        Assert.Equal(GateReadyCandidateExclusionReason.LandingHeld, held.Reason);
        Assert.Contains(LandingDenylistOwnerGate.HoldReasonPrefix, held.HoldReason!, StringComparison.Ordinal);
        Assert.Contains($"goal={goal.Id.Value[..8]}", held.HoldReason!, StringComparison.Ordinal);
        Assert.Contains(scenario.CandidateRevisions[0], held.HoldReason!, StringComparison.Ordinal);
        Assert.IsType<GateReadyCandidateProjectionResult.Ready>(candidates[1].ProjectionResult);
        Assert.Empty(ConductorSpeculativeAcceptanceCohortPlanner.Plan(candidates).Cohorts);
        Assert.Contains(progress, line => line.StartsWith("GROUPED_ADMISSION_HELD ", StringComparison.Ordinal) &&
            line.Contains($"goal={goal.Id.Value[..8]} reason={held.HoldReason}", StringComparison.Ordinal));
        Assert.IsType<GateReadyCandidateProjectionResult.Ready>(
            scenario.Driver.ProjectGateReadyCandidate(goal, ConductorAutonomyPolicy.Permissive));

        Approve(scenario.Workspace, goal, scenario.CandidateRevisions[0]);
        progress.Clear();
        var approved = Project();
        var ready = Assert.IsType<GateReadyCandidateProjectionResult.Ready>(approved[0].ProjectionResult);
        Assert.Equal(solo.Projection.CandidateRevision, ready.Projection.CandidateRevision);
        Assert.Equal(solo.Projection.MainRevision, ready.Projection.MainRevision);
        Assert.Equal(scenario.Goals.Select(member => member.Id),
            Assert.Single(ConductorSpeculativeAcceptanceCohortPlanner.Plan(approved).Cohorts)
                .Members.Select(member => member.GoalId));
        Assert.Empty(progress);

        ConductorSpeculativeAcceptanceCandidate[] Project()
        {
            // Observe the current approval input set, including the approval recorded above.
            scenario.WarmAdmissionFacts();
            return GroupedAdmissionCandidateProjection.ProjectAll(
                scenario.Goals, scenario.Driver, ConductorAutonomyPolicy.Permissive, scenario.Kernel, 1, progress.Add);
        }
    }

    [Fact]
    public void Projection_NoOwnerApprovalHold_PreservesOrdinaryEligibility()
    {
        using var scenario = new PassedCohortReceiptScenarioFixture(protectedMemberIndex: null);
        var progress = new List<string>();
        scenario.WarmAdmissionFacts();
        var candidates = GroupedAdmissionCandidateProjection.ProjectAll(scenario.Goals, scenario.Driver,
            ConductorAutonomyPolicy.Permissive, scenario.Kernel, 1, progress.Add);

        foreach (var (goal, candidate) in scenario.Goals.Zip(candidates))
        {
            var solo = Assert.IsType<GateReadyCandidateProjectionResult.Ready>(
                scenario.Driver.ProjectGateReadyCandidate(goal, ConductorAutonomyPolicy.Permissive));
            var grouped = Assert.IsType<GateReadyCandidateProjectionResult.Ready>(candidate.ProjectionResult);
            Assert.Equal(solo.Projection.CandidateRevision, grouped.Projection.CandidateRevision);
            Assert.Equal(solo.Projection.LandingPaths, grouped.Projection.LandingPaths);
        }
        Assert.Equal(scenario.Goals.Select(goal => goal.Id),
            Assert.Single(ConductorSpeculativeAcceptanceCohortPlanner.Plan(candidates).Cohorts)
                .Members.Select(member => member.GoalId));
        Assert.Empty(progress);
    }

    [Fact]
    public void ParallelCandidate_PendingApproval_DeclinesWithoutGate()
    {
        using var scenario = new AcceptanceAdmissionScenario(Protected);
        var retries = scenario.Goal.AutomaticAcceptanceRetryCount;
        var tasks = scenario.ReadTasks();

        for (var visit = 0; visit < 2; visit++)
        {
            Assert.Null(scenario.TryRunParallel(out var declineReason));
            Assert.Equal(ConductorDriver.CandidateDeclineHoldActive, declineReason);
            Assert.Equal(0, scenario.GateRuns);
            Assert.Equal(GoalStatus.Verified, scenario.Goal.Status);
            Assert.Equal(retries, scenario.Goal.AutomaticAcceptanceRetryCount);
            Assert.Equal(tasks, scenario.ReadTasks());
        }
    }

    [Fact]
    public void SoloLanding_PendingApproval_HoldsVerifiedWithApproveCommand()
    {
        using var scenario = new AcceptanceAdmissionScenario(Protected);
        var retries = scenario.Goal.AutomaticAcceptanceRetryCount;
        var tasks = scenario.ReadTasks();

        for (var visit = 0; visit < 2; visit++)
        {
            var held = Assert.IsType<ConductorAdvanceOutcome.Held>(scenario.AdvanceSolo());
            Assert.Equal(GoalLifecycleState.Verified, held.State);
            Assert.Contains(scenario.ApproveCommand, held.Reason, StringComparison.Ordinal);
            Assert.Equal(0, scenario.GateRuns);
            Assert.Equal(GoalStatus.Verified, scenario.Goal.Status);
            Assert.Equal(retries, scenario.Goal.AutomaticAcceptanceRetryCount);
            Assert.Equal(tasks, scenario.ReadTasks());
        }
    }

    [Fact]
    public void BothPaths_ApprovalRecorded_ProceedToGate()
    {
        using var scenario = new AcceptanceAdmissionScenario(Protected);
        Assert.Null(scenario.TryRunParallel(out var declineReason));
        Assert.Equal(ConductorDriver.CandidateDeclineHoldActive, declineReason);
        var held = Assert.IsType<ConductorAdvanceOutcome.Held>(scenario.AdvanceSolo());
        Assert.Contains(scenario.ApproveCommand, held.Reason, StringComparison.Ordinal);
        Assert.Equal(0, scenario.GateRuns);

        Approve(scenario.Workspace, scenario.Goal, scenario.CandidateRevision);

        AssertBothPathsReachGate(scenario);
    }

    [Fact]
    public void BothPaths_NoDenylistPath_ReachGate()
    {
        using var scenario = new AcceptanceAdmissionScenario("docs/admission-probe.md");
        AssertBothPathsReachGate(scenario);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void IntegrationChangesProtectedPatch_RequiresFreshApproval(bool parallel)
    {
        using var scenario = new AcceptanceAdmissionScenario(Protected, changeCandidateOnIntegration: true);
        var approvedRevision = scenario.CandidateRevision;
        Approve(scenario.Workspace, scenario.Goal, approvedRevision);
        var retries = scenario.Goal.AutomaticAcceptanceRetryCount;
        var tasks = scenario.ReadTasks();

        if (parallel)
        {
            Assert.Null(scenario.TryRunParallel(out var declineReason));
            Assert.Equal(ConductorDriver.CandidateDeclineHoldActive, declineReason);
        }
        else
        {
            var held = Assert.IsType<ConductorAdvanceOutcome.Held>(scenario.AdvanceSolo());
            Assert.Equal(GoalLifecycleState.Verified, held.State);
            Assert.Contains(scenario.ApproveCommand, held.Reason, StringComparison.Ordinal);
        }

        Assert.NotEqual(approvedRevision, scenario.CandidateRevision);
        Assert.Equal(0, scenario.GateRuns);
        Assert.Equal(GoalStatus.Verified, scenario.Goal.Status);
        Assert.Equal(retries, scenario.Goal.AutomaticAcceptanceRetryCount);
        Assert.Equal(tasks, scenario.ReadTasks());

        Approve(scenario.Workspace, scenario.Goal, scenario.CandidateRevision);
        AssertBothPathsReachGate(scenario);
    }

    private static void AssertBothPathsReachGate(AcceptanceAdmissionScenario scenario)
    {
        var parallel = Assert.IsType<ConductorParallelAcceptanceRunResult>(scenario.TryRunParallel(out var declineReason));
        Assert.Null(declineReason);
        Assert.Equal(scenario.CandidateRevision, parallel.Candidate.BranchHeadSha);
        Assert.True(parallel.Acceptance?.Passed);
        Assert.Equal(1, scenario.GateRuns);

        Assert.IsType<ConductorAdvanceOutcome.Executed>(scenario.AdvanceSolo());
        Assert.Equal(2, scenario.GateRuns);
    }

    private sealed class AcceptanceAdmissionScenario : AcceptanceCohortWorkflowTests, IDisposable
    {
        private readonly AgentOrchestratorKernel _kernel = new();
        private readonly GoalId _goalId;
        private readonly string _repo = CreateReducedAcceptanceCohortRepository(containerParent: Path.GetTempPath());
        private readonly ConductorDriver _driver;

        internal Goal Goal => _kernel.GetGoal(_goalId);
        internal OrchestratorWorkspace Workspace { get; }
        internal string CandidateRevision { get; private set; }
        internal int GateRuns { get; private set; }
        internal string ApproveCommand => LandingDenylistOwnerGate.ApproveCommand(_goalId.Value, CandidateRevision);

        internal AcceptanceAdmissionScenario(string changedPath, bool changeCandidateOnIntegration = false)
        {
            try
            {
                _goalId = CreateCompletedGoal(_kernel, "Acceptance admission candidate", _repo).Id;
                Workspace = OrchestratorWorkspace.ForDirectory(_repo);
                var main = RunGitOutput(_repo, "rev-parse", "HEAD").Trim();
                CandidateRevision = CreateWorktreeCandidate(_repo, _goalId, changedPath, "candidate");
                var originalRevision = CandidateRevision;
                _driver = ConductorDriverTests.MakeDriver(
                    executionDirectory: _repo,
                    resolveAcceptanceHeads: _ => (CandidateRevision, main),
                    getLandingFileScopes: _ => [changedPath],
                    rebaseOntoMain: !changeCandidateOnIntegration ? null : goal =>
                    {
                        if (CandidateRevision != originalRevision)
                            return new(GoalWorktreeRebaseStatus.AlreadyFastForwardable, GoalWorktrees.BranchName(goal.Id), "Already integrated", [], null);

                        CandidateRevision = CreateWorktreeCandidate(_repo, goal.Id, changedPath, "integrated candidate");
                        return new(GoalWorktreeRebaseStatus.Rebased, GoalWorktrees.BranchName(goal.Id), "Integrated candidate", [], null);
                    },
                    runAcceptanceSummary: _ =>
                    {
                        GateRuns++;
                        return AcceptanceVerificationSummary.PassedWithNoUnmetCriteria;
                    },
                    dispatchAndStart: _ => throw new InvalidOperationException("Acceptance admission dispatched a worker."),
                    retryTask: (_, _, _) => throw new InvalidOperationException("Acceptance admission retried a task."));
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal (TaskId, AgentRole, WorkTaskStatus)[] ReadTasks() =>
            Goal.Tasks.Select(task => (task.Id, task.RequiredRole, task.Status)).ToArray();

        internal ConductorAdvanceOutcome AdvanceSolo() =>
            _driver.AdvanceOnce(Goal, ConductorAutonomyPolicy.Permissive).Outcome;

        internal ConductorParallelAcceptanceRunResult? TryRunParallel(out string? declineReason)
        {
            var policy = ConductorAutonomyPolicy.Permissive;
            var candidate = _driver.TryBuildParallelAcceptanceCandidate(Goal, policy, 0, out declineReason);
            return candidate is null
                ? null
                : _driver.RunParallelLandingAcceptance(candidate, policy, null, CancellationToken.None, new());
        }

        public void Dispose() => DeleteDirectory(Path.GetDirectoryName(_repo)!);
    }
}
