using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: each conductor scenario owns its repository, receipt stores and build root.
public sealed class MergeTrainHoldDecisionTests : AcceptanceCohortWorkflowTests
{
    private static readonly ConductorAutonomyPolicy Policy = ConductorAutonomyPolicy.Permissive;

    [Fact]
    public void Hold_MultiMemberTrain_AttachesSuppliedDecisionToEveryMember()
    {
        var kernel = new AgentOrchestratorKernel();
        Goal[] goals = [kernel.CreateGoal("First train member"), kernel.CreateGoal("Second train member")];
        const string detail = "Acceptance slot unavailable.";
        var decision = MergeTrainHoldPolicy.Evaluate(new(
            MergeTrainHoldPolicy.StableSlotLeaseUnavailable, "merge-train-v2:test-train", detail)).ToRecord();

        var results = MergeTrainLandingCompletion.Hold(goals, Policy, detail, decision);

        Assert.Equal(goals.Length, results.Count);
        Assert.All(goals, goal =>
        {
            var held = Assert.IsType<ConductorAdvanceOutcome.Held>(results[goal.Id.Value].Outcome);
            Assert.Equal(GoalLifecycleState.Verified, held.State);
            Assert.Equal(detail, held.Reason);
            Assert.Same(decision, held.Decision);
            Assert.Equal("merge-train-hold", decision.Stage);
        });
    }

    [Fact]
    public void RunMergeTrain_LandingBlocked_HoldsEveryMemberWithLandingDecision() =>
        WithTrain((driver, selection, goals, _) =>
        {
            driver.LandingMutationBlocker = () => "Operator paused landing";

            var result = driver.RunMergeTrain(selection, goals, Policy);

            const string message = "Merge train landing held at mutation boundary: Operator paused landing";
            Assert.Equal(AcceptanceCohortLandingOutcome.RetryableHold, result.LandingOutcome);
            Assert.Equal(message, result.Detail);
            AssertMemberDecisions(result, goals, 4, "landing-did-not-advance-main", "RetryableHold", message);
        });

    [Fact]
    public void RunMergeTrain_PostGateBranchMove_HoldsEveryMemberWithBranchChangedDecision() =>
        WithTrain((driver, selection, goals, repo) =>
        {
            var movedGoal = goals[0];
            var branch = GoalWorktrees.BranchName(movedGoal.Id);
            var original = RunGitOutput(repo, "rev-parse", branch).Trim();
            driver.BeforeMergeTrainBranchRevalidationForTests = () =>
                CreateWorktreeCandidate(repo, movedGoal.Id, "post-gate.txt", "branch moved");

            var result = driver.RunMergeTrain(selection, goals, Policy);

            Assert.NotEqual(original, RunGitOutput(repo, "rev-parse", branch).Trim());
            Assert.Null(result.LandingOutcome);
            Assert.Contains($"Goal branch {branch} changed", result.Detail, StringComparison.Ordinal);
            AssertMemberDecisions(result, goals, 3, "post-gate-branch-changed", "", "");
        });

    private static void AssertMemberDecisions(ConductorMergeTrainRunResult result, IReadOnlyList<Goal> goals,
        int rung, string cause, string landingOutcome, string landingMessage)
    {
        var receipt = Assert.IsType<MergeTrainReceipt>(result.Receipt);
        Assert.Equal(MergeTrainGateOutcome.Passed, receipt.Outcome);
        Assert.Empty(result.Ejections);
        Assert.Equal(goals.Count, result.MemberResults.Count);
        Assert.All(goals, goal =>
        {
            var held = Assert.IsType<ConductorAdvanceOutcome.Held>(result.MemberResults[goal.Id.Value].Outcome);
            Assert.Equal(result.Detail, held.Reason);
            var decision = Assert.IsType<PolicyDecisionRecord>(held.Decision);
            Assert.Equal("merge-train-hold", decision.Stage);
            Assert.Equal("Hold", decision.Action);
            Assert.Equal(rung, decision.Rung);
            Assert.Equal(cause, decision.DiscriminatingEvidence);
            Assert.Equal(new MergeTrainHoldFacts(cause, receipt.Identity.Value, result.Detail, landingOutcome, landingMessage),
                MergeTrainHoldFacts.FromRecordedFacts(decision.Facts));
        });
    }

    private static void WithTrain(Action<ConductorDriver, ConductorMergeTrainSelection, Goal[], string> check)
    {
        var repo = CreateReducedAcceptanceCohortRepository();
        try
        {
            AddAcceptanceManifest(repo);
            var kernel = new AgentOrchestratorKernel();
            string[] paths = [
                "tests/Mcg.AgentOrchestrator.Core.Tests/TrainFirst.cs",
                "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/TrainSecond.cs",
                "tests/Mcg.AgentOrchestrator.Dashboard.Tests/TrainThird.cs"
            ];
            var goals = paths.Select((path, index) =>
            {
                var goal = CreateCompletedGoal(kernel, $"Train member {index + 1}", repo);
                var candidate = CreateWorktreeCandidate(repo, goal.Id, path, $"// Member {index + 1}");
                const string criterion = "The full train acceptance gate passes";
                kernel.RecordGoalRefinement(goal.Id, new RefinedSpec(goal.Objective, [criterion],
                    VerificationClass.TestVerifiable, [], []) { AcceptanceGateOwnedAcceptanceCriteria = [criterion] });
                kernel.MapCriterionEvidenceOwner(goal.Id, 0, 1, CriterionEvidenceOwner.Acceptance, "test",
                    CriterionEvidenceScopes.FullAcceptanceGate, expectedCandidateSha: candidate);
                return goal;
            }).ToArray();
            var verifier = new SequenceAcceptanceVerifier([
                new AcceptanceVerificationResult(true, false, 0, null,
                    Checks: [new AcceptanceCheckResult("merge train", true, 0, null)],
                    TestResultPaths: [WritePassingTrx(repo, "merge-train-hold.trx")])
            ]);
            var workspace = OrchestratorWorkspace.ForDirectory(repo);
            var driver = new ConductorDriver(kernel, workspace, verifier, AgentCatalog.Default().Agents,
                WorkerProfileCatalog.Default(), runAcceptanceAttemptsInCurrentProcess: true,
                cleanupHooks: CreateIsolatedCleanupContext(repo).Hooks);
            var selection = ProjectTrainSelection(driver, goals);
            Assert.Equal(goals.Length, selection.Members.Count);
            var mainBefore = RunGitOutput(repo, "rev-parse", workspace.IntegrationBranch).Trim();

            check(driver, selection, goals, repo);

            Assert.Equal(1, verifier.RunCount);
            Assert.Equal(mainBefore, RunGitOutput(repo, "rev-parse", workspace.IntegrationBranch).Trim());
        }
        finally
        {
            DeleteDirectory(repo);
        }
    }
}
