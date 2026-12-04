using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: each run owns its repository, worktrees, cleanup hooks and stores.
public sealed class MergeTrainUnattributedFailureReplayTests(CohortCandidateTemplate template)
    : AcceptanceCohortWorkflowTests, IClassFixture<CohortCandidateTemplate>
{
    [Fact]
    public void InfrastructureFailure_StoresAllPairsAndPreventsSameMainReadmission()
    {
        WithTrain(InfrastructureFailure, (selection, result, pairs, verifier) =>
        {
            AssertInfrastructureFailure(result, verifier);
            MergeTrainUnattributedFailureSuppressionTests.AssertAllPairs(selection.Members, pairs);
            var candidates = selection.Members.Select(Candidate).ToArray();
            Assert.Null(ConductorMergeTrainSelector.Select(candidates, pairs));
            Assert.Null(ConductorMergeTrainSelector.Select([candidates[0], candidates[1]], pairs));
            Assert.Null(ConductorMergeTrainSelector.Select([candidates[0], candidates[2]], pairs));
            Assert.Null(ConductorMergeTrainSelector.Select([candidates[1], candidates[2]], pairs));
        });
    }

    [Fact]
    public void InfrastructureFailure_PermitsEitherOldMemberToTrainWithNewMember()
    {
        WithTrain(InfrastructureFailure, (selection, result, pairs, verifier) =>
        {
            AssertInfrastructureFailure(result, verifier);
            var a = Candidate(selection.Members[0]);
            var b = Candidate(selection.Members[1]);
            var d = Candidate(MergeTrainUnattributedFailureSuppressionTests.CreateProjection(
                'd', selection.Members[0].MainRevision));

            foreach (var (first, second) in new[] { (a, b), (b, a) })
            {
                var skipped = new List<(GoalId, ConductorMergeTrainSkipReason)>();
                var next = Assert.IsType<ConductorMergeTrainSelection>(ConductorMergeTrainSelector.Select(
                    [first, second, d], pairs, onSkipped: (id, reason) => skipped.Add((id, reason))));
                Assert.Equal([first.GoalId, d.GoalId], next.Members.Select(member => member.GoalId));
                Assert.Equal((second.GoalId, ConductorMergeTrainSkipReason.SuppressedPair), Assert.Single(skipped));
            }

            var cohort = ConductorAcceptanceCohortSelector.Select([a, b], suppressedPairFingerprints: pairs);
            Assert.Null(cohort.Selection);
            Assert.Contains(cohort.Exclusions, exclusion =>
                exclusion.Reason == ConductorAcceptanceCohortPairExclusionReason.SuppressedInteraction);
        });
    }

    [Fact]
    public void InfrastructureFailure_MainAdvanceRequalifiesAllMembers()
    {
        WithTrain(InfrastructureFailure, (selection, result, pairs, verifier) =>
        {
            AssertInfrastructureFailure(result, verifier);
            Assert.Null(ConductorMergeTrainSelector.Select(selection.Members.Select(Candidate).ToArray(), pairs));

            var movedMain = new string('f', 40);
            Assert.NotEqual(selection.Members[0].MainRevision, movedMain);
            var moved = selection.Members.Select(member => Candidate(AtMain(member, movedMain))).ToArray();
            var next = Assert.IsType<ConductorMergeTrainSelection>(ConductorMergeTrainSelector.Select(moved, pairs));
            Assert.Equal(selection.Members.Select(member => member.GoalId), next.Members.Select(member => member.GoalId));
        });
    }

    [Fact]
    public void UnattributedFailure_StoresAllPairs()
    {
        WithTrain(repo => [FailedVerification(repo, "red.trx", "train")], (selection, result, pairs, verifier) =>
        {
            Assert.Equal(1, verifier.RunCount);
            Assert.Equal(MergeTrainGateOutcome.Failed, Assert.IsType<MergeTrainReceipt>(result.RecordedReceipt).Outcome);
            Assert.Contains("fallback=ordinary reason=inconclusive", result.Detail);
            Assert.Empty(result.Ejections);
            MergeTrainUnattributedFailureSuppressionTests.AssertAllPairs(selection.Members, pairs);
        });
    }

    [Fact]
    public void AttributedFailure_WithPassingRemainderLeavesNonCulpritPairEligible()
    {
        WithTrain(repo =>
        [
            new AcceptanceVerificationResult(false, false, 1, "train failed",
                Checks: [new AcceptanceCheckResult("train", false, 1, "train failed")],
                TestResultPaths: [MergeTrainFocusedRecheckTests.WriteTrx(
                    repo, "owned-red.trx", [("NewestTests.Fails", "Failed")])]),
            new AcceptanceVerificationResult(true, false, 0, null,
                Checks: [new AcceptanceCheckResult("remainder", true, 0, null)],
                TestResultPaths: [WritePassingTrx(repo, "pass.trx")])
        ], (selection, result, pairs, verifier) =>
        {
            Assert.Equal(2, verifier.RunCount);
            Assert.Equal(MergeTrainGateOutcome.Passed, Assert.IsType<MergeTrainReceipt>(result.Receipt).Outcome);
            var ejection = Assert.Single(result.Ejections);
            Assert.Equal(selection.Members[2].GoalId, ejection.GoalId);
            Assert.Equal(MergeTrainEjectionReason.RedAttributedMember, ejection.Reason);
            Assert.Empty(pairs);
            Assert.NotNull(ConductorMergeTrainSelector.Select(
                [Candidate(selection.Members[0]), Candidate(selection.Members[1])], pairs));
        });
    }

    private void WithTrain(Func<string, IReadOnlyList<AcceptanceVerificationResult>> results,
        Action<ConductorMergeTrainSelection, ConductorMergeTrainRunResult, IReadOnlySet<string>,
            SequenceAcceptanceVerifier> assert)
    {
        string[] paths = ["tests/Mcg.AgentOrchestrator.Core.Tests/First.cs",
            "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Second.cs",
            "tests/Mcg.AgentOrchestrator.Dashboard.Tests/Newest.cs"];
        var copy = template.Copy("unattributed-replay", paths.Length, (repo, ids) =>
        {
            AddAcceptanceManifest(repo);
            for (var index = 0; index < ids.Length; index++)
                CreateWorktreeCandidate(repo, ids[index], paths[index],
                    index == 2 ? "public class NewestTests { }" : $"member {index}");
        });
        var repo = copy.Repo;
        try
        {
            var cleanup = CreateIsolatedCleanupContext(repo);
            var kernel = new AgentOrchestratorKernel();
            var goals = Enumerable.Range(0, paths.Length).Select(index =>
            {
                var goal = copy.CreateCompletedGoal(kernel, index, $"Train member {index}");
                kernel.RecordGoalRefinement(goal.Id, new RefinedSpec(goal.Objective,
                    ["The full acceptance gate passes"], VerificationClass.TestVerifiable, [], [])
                {
                    AcceptanceGateOwnedAcceptanceCriteria = ["The full acceptance gate passes"]
                });
                return goal;
            }).ToArray();
            var verifier = new SequenceAcceptanceVerifier(results(repo));
            var driver = new ConductorDriver(kernel, OrchestratorWorkspace.ForDirectory(repo), verifier,
                AgentCatalog.Default().Agents, WorkerProfileCatalog.Default(), cleanupHooks: cleanup.Hooks);
            var policy = ConductorAutonomyPolicy.Permissive;
            var candidates = goals.Select(goal =>
                new ConductorSpeculativeAcceptanceCandidate(goal.Id, driver.ProjectGateReadyCandidate(goal, policy))).ToArray();
            var selection = Assert.IsType<ConductorMergeTrainSelection>(ConductorMergeTrainSelector.Select(candidates));
            Assert.Equal(goals.Select(goal => goal.Id), selection.Members.Select(member => member.GoalId));
            var result = driver.RunMergeTrain(selection, goals, policy, gateOnly: true);
            assert(selection, result, driver.ReadSuppressedGroupedPairs(), verifier);
            AssertNoMergeTrainWorkspaces(repo);
        }
        finally
        {
            DeleteDirectory(repo);
        }
    }

    private static IReadOnlyList<AcceptanceVerificationResult> InfrastructureFailure(string _) =>
        [new AcceptanceVerificationResult(false, false, null, "missing exit code",
            Checks: [new AcceptanceCheckResult("combined", false, null, "missing exit code")], TestResultPaths: [])];

    private static void AssertInfrastructureFailure(ConductorMergeTrainRunResult result, SequenceAcceptanceVerifier verifier)
    {
        Assert.Equal(1, verifier.RunCount);
        Assert.Equal(MergeTrainGateOutcome.InfrastructureFailure, Assert.IsType<MergeTrainReceipt>(result.RecordedReceipt).Outcome);
        Assert.Contains("fallback=ordinary", result.Detail);
    }

    private static ConductorSpeculativeAcceptanceCandidate Candidate(GateReadyCandidateProjection projection) =>
        new(projection.GoalId, new GateReadyCandidateProjectionResult.Ready(projection));

    private static GateReadyCandidateProjection AtMain(GateReadyCandidateProjection projection, string main) =>
        new(projection.GoalId, projection.LifecycleState, projection.VerificationState, projection.ChangeRiskTier,
            projection.AutoPromotionDisposition, projection.LandingPaths, projection.ResourceKeys,
            projection.MergeEvidence with { MainRevision = main })
        {
            OwnChangeIdentity = projection.OwnChangeIdentity
        };
}
