using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

using static LandingExecutorGitFixture;

public sealed class PassedFullGateDirectBindTests(ITestOutputHelper output) : ConductorBatchLoopTests(output)
{
    private const string GoalPath = "src/goal.txt";
    private const string OperatorScope = "operator:native-observation";

    [Xunit.Fact]
    public void FullGateOnlyStale_PassedGateBindsTestedCandidateAndLands()
    {
        using var fixture = CreateFixture();
        var result = RunPassedGate(fixture);

        Assert.Equal(1, result.LandCalls);
        Assert.Equal(0, result.Summary.Held);
        AssertDirectBinding(fixture, result.Attempt);
    }

    [Xunit.Fact]
    public void NonFullGateControl_ReportsCommitCountMismatchAndHoldsAlone()
    {
        using var fixture = CreateFixture(OperatorScope);
        var result = RunPassedGate(fixture);

        Assert.Equal(0, result.LandCalls);
        Assert.Equal(1, result.Summary.Held);
        AssertDirectBinding(fixture, result.Attempt);
        var control = Assert.Single(fixture.Goal.GetLandingPrerequisiteObligations(fixture.Candidate));
        Assert.Equal(CriterionEvidenceOwner.Operator, control.Owner);
        Assert.Equal(OperatorScope, control.RequiredScope);
        Assert.Equal(fixture.Bound, control.ExpectedCandidateSha);
        Assert.True(control.HasSatisfiedEvidenceFor(fixture.Bound));
        var hold = Assert.Single(result.Tick.ProgressLines!, line => line.Contains("result=held", StringComparison.Ordinal));
        Assert.Contains("reason=commit-count-mismatch", hold, StringComparison.Ordinal);
        var diagnostic = AcceptanceCriterionEvidence.RecordAndDescribeOutstanding(
            fixture.Goal, fixture.Candidate, fixture.Kernel, "main", fixture.Repository);
        Assert.Contains(control.DisplayLabel, diagnostic, StringComparison.Ordinal);
        Assert.Contains("reason=commit-count-mismatch", diagnostic, StringComparison.Ordinal);
    }

    [Xunit.Fact]
    public void NonAcceptanceOwnedFullGateObligation_IsNotBound()
    {
        using var fixture = CreateFixture(CriterionEvidenceScopes.FullAcceptanceGate);
        var result = RunPassedGate(fixture);

        Assert.Equal(0, result.LandCalls);
        Assert.Equal(1, result.Summary.Held);
        AssertDirectBinding(fixture, result.Attempt);
        var control = Assert.Single(fixture.Goal.GetLandingPrerequisiteObligations(fixture.Candidate));
        Assert.Equal(CriterionEvidenceOwner.Operator, control.Owner);
        Assert.Equal(CriterionEvidenceScopes.FullAcceptanceGate, control.RequiredScope);
        Assert.Equal(fixture.Bound, control.ExpectedCandidateSha);
        Assert.DoesNotContain(result.Attempt.AttemptId, control.Provenance, StringComparison.Ordinal);
    }

    private static void AssertDirectBinding(Fixture fixture, ConductorParallelAcceptanceAttempt attempt)
    {
        Assert.Equal(ConductorParallelAcceptanceAttemptOutcome.Passed, attempt.Outcome);
        Assert.Equal(fixture.Candidate, attempt.BranchHeadSha);
        var fullGate = fixture.Goal.CriterionEvidenceObligations
            .Where(item => item.Owner == CriterionEvidenceOwner.Acceptance).ToArray();
        Assert.Equal(2, fullGate.Length);
        Assert.All(fullGate, obligation =>
        {
            Assert.Equal(fixture.Candidate, obligation.ExpectedCandidateSha);
            Assert.True(obligation.HasSatisfiedEvidenceFor(fixture.Candidate));
            Assert.Equal($"operator mapping by acceptance:full-gate:attempt:{attempt.AttemptId}", obligation.Provenance);
        });
        Assert.DoesNotContain(GoalOperationJournal.ReadActive(fixture.Repository, fixture.Goal.Id).Entries, entry =>
            entry.Operation is "conductor:criterion-evidence-patch-carry" or "conductor:obligation-auto-rebind"
                or "conductor:criterion-evidence-refused-carry-hold");
    }

    private static (BatchLoopSummary Summary, BatchTickSummary Tick, int LandCalls, ConductorParallelAcceptanceAttempt Attempt)
        RunPassedGate(Fixture fixture)
    {
        var landCalls = 0;
        var acceptanceRuns = 0;
        var main = ReadGit(fixture.Repository, "rev-parse", "main");
        var coordinator = new ConductorParallelAcceptanceAttemptCoordinator(
            Path.Combine(fixture.Repository, ".orchestrator", "test-attempts"), "main", fixture.Repository, runInline: true);
        var driver = MakeDriver(
            getFacts: _ => new GoalLifecycleFacts(WorkspaceExists: true),
            runAcceptanceWithSlot: (_, _) =>
            {
                acceptanceRuns++;
                return new AcceptanceVerificationSummary(true, [], BranchHeadSha: fixture.Candidate, MainHeadSha: main);
            },
            resolveAcceptanceHeads: _ => (fixture.Candidate, main),
            getLandingFileScopes: _ => [GoalPath],
            land: goal =>
            {
                landCalls++;
                return new LandingResult(goal.Id.Value, goal.Id.Value[..8],
                    new LandingDecision.Promote(), "integration", true, "Landed");
            },
            executionDirectory: fixture.Repository,
            parallelAcceptanceAttemptCoordinator: coordinator);
        BatchTickSummary? tick = null;
        var summary = new ConductorBatchLoop().Run(fixture.Kernel, driver, ConductorAutonomyPolicy.Conservative,
            NoStopPath(), maxIterations: 1, onTick: observed => tick = observed);
        Assert.Equal(1, acceptanceRuns);
        return (summary, Assert.IsType<BatchTickSummary>(tick), landCalls,
            Assert.IsType<ConductorParallelAcceptanceAttempt>(coordinator.TryReadLatest(fixture.Goal.Id.Value)));
    }

    private static Fixture CreateFixture(string? controlScope = null)
    {
        var repository = CreateGitRepository();
        try
        {
            var kernel = new AgentOrchestratorKernel();
            var goal = CreateVerifiedSimpleGoal(kernel, "Update src/goal.txt");
            var worktree = GoalWorktrees.Ensure(repository, goal.Id);
            AppendCommit(worktree, GoalPath, "reviewed content");
            var bound = ReadGit(worktree, "rev-parse", "HEAD");
            BindObligations(kernel, goal, bound, controlScope);

            AppendCommit(repository, "src/main.txt", "main changes");
            AppendCommit(worktree, GoalPath, "follow-up content");
            ReadGit(worktree, "merge", "--no-ff", "-m", $"Integrate main into {GoalWorktrees.BranchName(goal.Id)}", "main");
            var candidate = ReadGit(worktree, "rev-parse", "HEAD");

            Assert.False(GoalWorktrees.TryComputePatchEquivalence(repository, bound, candidate, "main",
                boundCandidateCarry: true, out _, out var refusal, out _));
            Assert.Equal("commit-count-mismatch", refusal);
            Assert.False(IntegrationOnlyCandidateDrift.TryProve(repository, bound, candidate, "main",
                GoalWorktrees.BranchName(goal.Id), out _));
            Assert.False(PassedHeadCandidateDrift.TryProve(repository, bound, candidate, "main", out _));
            return new Fixture(repository, kernel, goal, bound, candidate);
        }
        catch
        {
            TryDeleteDirectory(repository);
            throw;
        }
    }

    private static void BindObligations(AgentOrchestratorKernel kernel, Goal goal, string bound, string? controlScope)
    {
        const string controlCriterion = "Operator observes the result";
        string[] criteria = controlScope is null
            ? ["Full acceptance passes", "Goal content preserved"]
            : ["Full acceptance passes", "Goal content preserved", controlCriterion];
        kernel.RecordGoalRefinement(goal.Id, new RefinedSpec(goal.Objective, criteria, VerificationClass.TestVerifiable, [], [])
        {
            OperatorOwnedAcceptanceCriteria = controlScope is null ? [] : [controlCriterion]
        });
        for (var index = 0; index < 2; index++)
            kernel.MapCriterionEvidenceOwner(goal.Id, index, 1, CriterionEvidenceOwner.Acceptance,
                "reviewer", CriterionEvidenceScopes.FullAcceptanceGate, expectedCandidateSha: bound);

        if (controlScope is null) return;
        var control = kernel.MapCriterionEvidenceOwner(goal.Id, 2, 1, CriterionEvidenceOwner.Operator,
            "operator", controlScope, expectedCandidateSha: bound);
        kernel.RecordCriterionEvidence(goal.Id, control.Id, control.Owner, bound, "operator-evidence", controlScope,
            passed: true, detail: "Observed the bound candidate.");
    }

    private sealed record Fixture(string Repository, AgentOrchestratorKernel Kernel, Goal Goal, string Bound, string Candidate)
        : IDisposable
    {
        public void Dispose() => TryDeleteDirectory(Repository);
    }
}
