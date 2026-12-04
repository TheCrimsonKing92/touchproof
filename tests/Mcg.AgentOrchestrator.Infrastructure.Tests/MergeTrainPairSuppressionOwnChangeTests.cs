using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

// The red-train case owns a private repository, worktrees, cleanup hooks, and database.
public sealed class MergeTrainPairSuppressionOwnChangeTests(CohortCandidateTemplate template)
    : AcceptanceCohortWorkflowTests, IClassFixture<CohortCandidateTemplate>
{
    private static readonly string Main = new('f', 40);

    [Fact]
    public void PairFingerprint_SameOwnChangeAcrossCandidateRevisions_IsStable()
    {
        var first = Projection(1, 1, Main).WithOwnChangeIdentity(() => "first-change");
        var second = Projection(2, 2, Main).WithOwnChangeIdentity(() => "second-change");
        var revisedFirst = Projection(1, 3, Main).WithOwnChangeIdentity(() => "first-change");
        var revisedSecond = Projection(2, 4, Main).WithOwnChangeIdentity(() => "second-change");
        var differentSecond = revisedSecond.WithOwnChangeIdentity(() => "different-change");
        var advancedMain = new string('e', 40);
        var advancedFirst = Projection(1, 3, advancedMain).WithOwnChangeIdentity(() => "first-change");
        var advancedSecond = Projection(2, 4, advancedMain).WithOwnChangeIdentity(() => "second-change");

        var fingerprint = ConductorAcceptanceCohortSelector.PairFingerprint(first, second);
        Assert.Equal(
            $"{first.GoalId.Value}:first-change:{second.GoalId.Value}:second-change:{Main}",
            fingerprint);
        Assert.Equal(fingerprint, ConductorAcceptanceCohortSelector.PairFingerprint(revisedFirst, revisedSecond));
        Assert.NotEqual(fingerprint, ConductorAcceptanceCohortSelector.PairFingerprint(revisedFirst, differentSecond));
        Assert.NotEqual(fingerprint, ConductorAcceptanceCohortSelector.PairFingerprint(advancedFirst, advancedSecond));
        Assert.NotEqual(fingerprint, ConductorAcceptanceCohortSelector.PairFingerprint(second, first));
    }

    [Fact]
    public void RedPair_SameOwnChangesAfterMergingMain_RemainsSuppressed()
    {
        var copy = template.Copy("pair-own-change", 2, (repo, ids) =>
        {
            AddAcceptanceManifest(repo);
            CreateWorktreeCandidate(repo, ids[0], "tests/Mcg.AgentOrchestrator.Core.Tests/First.cs", "first");
            CreateWorktreeCandidate(repo, ids[1], "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Second.cs", "second");
            RunGit(repo, "commit", "--allow-empty", "-m", "Advance main before the first train");
        });
        var repo = copy.Repo;
        try
        {
            var kernel = new AgentOrchestratorKernel();
            var goals = copy.GoalIds.Select((_, index) =>
            {
                var goal = copy.CreateCompletedGoal(kernel, index, $"Train member {index}");
                kernel.RecordGoalRefinement(goal.Id, new RefinedSpec(goal.Objective,
                    ["The full acceptance gate passes"], VerificationClass.TestVerifiable, [], [])
                {
                    AcceptanceGateOwnedAcceptanceCriteria = ["The full acceptance gate passes"]
                });
                return goal;
            }).ToArray();
            var verifier = new SequenceAcceptanceVerifier(
                [FailedVerification(repo, "first-pair.trx", "pair"), FailedVerification(repo, "second-pair.trx", "pair")]);
            var driver = new ConductorDriver(kernel, OrchestratorWorkspace.ForDirectory(repo), verifier,
                AgentCatalog.Default().Agents, WorkerProfileCatalog.Default(),
                cleanupHooks: CreateIsolatedCleanupContext(repo).Hooks);
            var original = ProjectTrainSelection(driver, goals);
            var firstRed = AssertRedReceipt(driver.RunMergeTrain(original, goals, ConductorAutonomyPolicy.Permissive,
                gateOnly: true));
            Assert.Equal(1, verifier.RunCount);
            var originallySuppressed = driver.ReadSuppressedGroupedPairs();
            Assert.Equal(2, originallySuppressed.Count);
            Assert.Empty(driver.ReadSuppressedCohortPairs());
            Assert.Empty(driver.ReadTrainImplicatedMemberKeys());

            foreach (var goal in goals)
            {
                var worktree = Assert.IsType<string>(GoalWorktrees.TryResolve(repo, goal.Id));
                RunGit(worktree, "merge", "--no-ff", "--no-edit", "main");
            }

            var revised = ProjectTrainSelection(driver, goals);
            foreach (var (before, after) in original.Members.Zip(revised.Members))
            {
                Assert.Equal(before.GoalId, after.GoalId);
                Assert.Equal(before.MainRevision, after.MainRevision);
                Assert.NotEqual(before.CandidateRevision, after.CandidateRevision);
                Assert.Equal(Assert.IsType<string>(before.OwnChangeIdentity), after.OwnChangeIdentity);
            }

            // Only the original revisions have a red receipt at this point.
            AssertPairSuppressed(revised.Members[0], revised.Members[1], originallySuppressed);

            // Replay the second historical red through execution, independently of admission.
            var secondRed = AssertRedReceipt(driver.RunMergeTrain(revised, goals, ConductorAutonomyPolicy.Permissive,
                gateOnly: true));
            Assert.Equal(2, verifier.RunCount);
            Assert.NotEqual(firstRed.Identity.Value, secondRed.Identity.Value);
            Assert.Empty(driver.ReadTrainImplicatedMemberKeys());
            var suppressed = driver.ReadSuppressedGroupedPairs();
            Assert.True(originallySuppressed.SetEquals(suppressed));
            AssertPairSuppressed(revised.Members[0], revised.Members[1], suppressed);
            AssertPairSuppressed(revised.Members[1], revised.Members[0], suppressed);
            var changedSecond = revised.Members[1].WithOwnChangeIdentity(() => "different-change");
            AssertPairAdmitted(revised.Members[0], changedSecond, suppressed);
            AssertNoMergeTrainWorkspaces(repo);
        }
        finally
        {
            DeleteDirectory(repo);
        }
    }

    [Fact]
    public void PairWithoutOwnChangeIdentities_StillUsesStoredRevisionKey()
    {
        var first = Projection(1, 1, Main);
        var second = Projection(2, 2, Main);
        var revisionKey =
            $"{first.GoalId.Value}:{first.CandidateRevision}:{second.GoalId.Value}:{second.CandidateRevision}:{Main}";
        var suppressed = new HashSet<string>(StringComparer.Ordinal) { revisionKey };

        Assert.Equal(revisionKey, ConductorAcceptanceCohortSelector.PairFingerprint(first, second));
        AssertPairSuppressed(first, second, suppressed);
        AssertPairAdmitted(first, Projection(2, 3, Main), suppressed);
    }

    [Fact]
    public void EmptySuppressionSet_SelectsPairWithoutResolvingOwnChanges()
    {
        var resolutions = 0;
        string Resolve()
        {
            resolutions++;
            return "own-change";
        }

        var first = Projection(1, 1, Main).WithOwnChangeIdentity(Resolve);
        var second = Projection(2, 2, Main).WithOwnChangeIdentity(Resolve);
        var empty = new HashSet<string>(StringComparer.Ordinal);

        AssertPairAdmitted(first, second, empty);
        Assert.Equal(0, resolutions);

        var nonMatching = new HashSet<string>(StringComparer.Ordinal) { "unrelated-pair" };
        AssertPairAdmitted(first, second, nonMatching);
        Assert.Equal(2, resolutions);
    }

    private static MergeTrainReceipt AssertRedReceipt(ConductorMergeTrainRunResult result)
    {
        Assert.Null(result.Receipt);
        Assert.Empty(result.Ejections);
        var receipt = Assert.IsType<MergeTrainReceipt>(result.RecordedReceipt);
        Assert.Equal(MergeTrainGateOutcome.Failed, receipt.Outcome);
        return receipt;
    }

    private static void AssertPairAdmitted(
        GateReadyCandidateProjection first, GateReadyCandidateProjection second, IReadOnlySet<string> suppressed)
    {
        ConductorSpeculativeAcceptanceCandidate[] pair = [Candidate(first), Candidate(second)];
        var train = Assert.IsType<ConductorMergeTrainSelection>(ConductorMergeTrainSelector.Select(pair, suppressed));
        Assert.Equal([first.GoalId, second.GoalId], train.Members.Select(member => member.GoalId));
        var cohort = Assert.IsType<ConductorAcceptanceCohortSelection>(
            ConductorAcceptanceCohortSelector.Select(pair, suppressedPairFingerprints: suppressed).Selection);
        Assert.Equal([first.GoalId, second.GoalId], cohort.Members.Select(member => member.GoalId));
    }

    private static void AssertPairSuppressed(
        GateReadyCandidateProjection first, GateReadyCandidateProjection second, IReadOnlySet<string> suppressed)
    {
        ConductorSpeculativeAcceptanceCandidate[] pair = [Candidate(first), Candidate(second)];
        var skipped = new List<(GoalId GoalId, ConductorMergeTrainSkipReason Reason)>();
        Assert.Null(ConductorMergeTrainSelector.Select(pair, suppressed,
            onSkipped: (goalId, reason) => skipped.Add((goalId, reason))));
        Assert.Equal((second.GoalId, ConductorMergeTrainSkipReason.SuppressedPair), Assert.Single(skipped));

        var cohort = ConductorAcceptanceCohortSelector.Select(pair, suppressedPairFingerprints: suppressed);
        Assert.Null(cohort.Selection);
        var exclusion = Assert.Single(cohort.Exclusions);
        Assert.Equal(first.GoalId, exclusion.FirstGoalId);
        Assert.Equal(second.GoalId, exclusion.SecondGoalId);
        Assert.Equal(ConductorAcceptanceCohortPairExclusionReason.SuppressedInteraction, exclusion.Reason);
    }

    private static ConductorSpeculativeAcceptanceCandidate Candidate(GateReadyCandidateProjection projection) =>
        new(projection.GoalId, new GateReadyCandidateProjectionResult.Ready(projection));

    private static GateReadyCandidateProjection Projection(int goal, int revision, string main) =>
        new(new GoalId(goal.ToString("x32")), GoalLifecycleState.Verified,
            GateReadyVerificationState.Satisfied, ChangeRiskTier.Behavior, ConductorTransitionDecision.Auto,
            [$"src/Member{goal}.cs"], [$"member:{goal}"],
            new GateReadyMergeEvidence(revision.ToString("x40"), main,
                GateReadyMergeStatus.Clean, GateReadyMergeReason.NoConflictsDetected));
}
