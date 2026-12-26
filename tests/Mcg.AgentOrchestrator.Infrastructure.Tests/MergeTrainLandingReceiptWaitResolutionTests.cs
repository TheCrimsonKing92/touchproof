using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: each train owns its repository, worktrees and evidence stores.
public sealed class MergeTrainLandingReceiptWaitResolutionTests : AcceptanceCohortWorkflowTests
{
    private const string Covered = "MergeTrainReceiptCoveredTests";
    private const string Absent = "MergeTrainReceiptAbsentTests";

    [Fact]
    public void SelectorlessTypedWait_PassedTrainReceiptAtCurrentBrief_AnswersWaitAndLands()
    {
        ExecuteTrain(null, false);
    }

    [Fact]
    public void NamedWait_ClassesPassInReceiptTrx_AnswersFromReceiptWithoutGap()
    {
        ExecuteTrain([Covered], false);
    }

    [Fact]
    public void NamedWait_ClassAbsentFromReceiptTrx_HoldsWithUncoveredClassNamed()
    {
        var gap = ExecuteTrain([Covered, Absent], true);
        Assert.Contains($"missing: {Absent}", gap, StringComparison.Ordinal);
    }

    [Fact]
    public void SelectorlessTypedWait_ReceiptBriefVersionDiffers_StaysOpenWithEvidenceGap()
    {
        var gap = ExecuteTrain(null, true, differentBrief: true);
        Assert.Contains(nameof(HumanWaitKind.ProspectiveAcceptanceEvidence), gap, StringComparison.Ordinal);
        Assert.DoesNotContain("submission failed:", gap, StringComparison.Ordinal);
    }

    private static string? ExecuteTrain(string[]? names, bool expectHold, bool differentBrief = false)
    {
        var repo = CreateAcceptanceCohortRepository();
        try
        {
            var kernel = new AgentOrchestratorKernel();
            var main = RunGitOutput(repo, "rev-parse", "main").Trim();
            var goal = CreateCompletedGoal(kernel, "Update first member", repo);
            var sibling = CreateCompletedGoal(kernel, "Update second member", repo);

            MergeTrainMemberBinding BindMember(Goal member, string path, string resource)
            {
                var candidate = CreateCandidate(repo, member.Id.Value, path, resource);
                kernel.RecordGoalRefinement(member.Id, new RefinedSpec(member.Objective,
                    ["Full gate passes"], VerificationClass.TestVerifiable, [], []));
                kernel.MapCriterionEvidenceOwner(member.Id, 0, 1, CriterionEvidenceOwner.Acceptance,
                    "reviewer", CriterionEvidenceScopes.FullAcceptanceGate, expectedCandidateSha: candidate.Revision);
                return TrainBind(member.Id, candidate.Revision, path, resource) with
                {
                    BriefVersion = member.AuthoritativeBrief.Version
                };
            }

            var first = BindMember(goal, "src/first.txt", "resource:first");
            var second = BindMember(sibling, "docs/second.txt", "resource:second");
            if (differentBrief) first = first with { BriefVersion = goal.AuthoritativeBrief.Version + 1 };
            var wait = ProspectiveEvidenceGateResolverSelectorlessTests.CreateWait(kernel, goal, names, typed: names is null);
            Assert.Equal(wait.Id, Assert.Single(kernel.GetPendingHumanInput(goal.Id)).Id);

            var workspace = OrchestratorWorkspace.ForDirectory(repo);
            var state = new SqliteOrchestratorStateRepository(workspace.SqliteStatePath);
            state.SaveAsync(kernel).GetAwaiter().GetResult();
            var store = new MergeTrainAcceptanceStore(Path.Combine(workspace.OrchestratorDirectory, "merge-train-acceptance.db"));
            using var train = GoalWorktrees.CreateMergeTrainWorkspace(repo, main, [first, second], "main");
            var identity = MergeTrainIdentity.Create(train.Members, main, train.TreeRevision, "manifest-v1");
            var trx = MergeTrainFocusedRecheckTests.WriteTrx(workspace.OrchestratorDirectory, "train.trx",
                [($"{Covered}.Passes", "Passed")]);
            var receipt = store.SaveGateReceipt(new MergeTrainReceipt(
                "receipt-train-wait", identity, MergeTrainGateOutcome.Passed, DateTimeOffset.UtcNow,
                100, [], GateExitCode: 0, GateTestResultPaths: [trx], ValidForLanding: true));
            Assert.True(receipt.HasAuthoritativeLandingEvidence);

            var result = LandingExecutor.ExecuteMergeTrain(kernel, [goal, sibling], workspace,
                receipt, train.CommitRevision, store, ConductorAutonomyPolicy.Permissive);

            var head = RunGitOutput(repo, "rev-parse", "main").Trim();
            if (expectHold)
            {
                Assert.Equal(GroupedLandingOutcome.RetryableHold, result.Outcome);
                Assert.Equal(main, head);
                Assert.False(wait.IsCompleted);
                Assert.Empty(wait.AnswerHistory);
                Assert.Equal(wait.Id, Assert.Single(kernel.GetPendingHumanInput(goal.Id)).Id);
                var gap = Assert.Single(Assert.IsType<MergeTrainLandingEvidenceGaps>(result.EvidenceGaps).ByGoal);
                Assert.Equal(goal.Id, gap.Key);
                Assert.Contains(wait.Id.Value, gap.Value, StringComparison.Ordinal);
                return gap.Value;
            }

            Assert.Equal(GroupedLandingOutcome.Advanced, result.Outcome);
            Assert.Null(result.EvidenceGaps);
            Assert.Equal(train.CommitRevision, head);
            Assert.Empty(kernel.GetPendingHumanInput(goal.Id));
            Assert.True(wait.IsCompleted);
            Assert.Equal(HumanInputAnswerOrigin.Worker, wait.AuthoritativeAnswer!.Origin);
            Assert.Contains($"merge-train receipt {receipt.ReceiptId}", wait.Answer, StringComparison.Ordinal);
            Assert.Contains(first.CandidateRevision, wait.Answer, StringComparison.Ordinal);
            Assert.Contains(Assert.Single(receipt.GateTestResultPaths), wait.Answer, StringComparison.Ordinal);
            return null;
        }
        finally
        {
            DeleteDirectory(repo);
        }
    }
}
