using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using static LandingExecutorGitFixture;

// Parallel-safe: each test uses its own git repository and state stores.
public sealed class PassedTerminalRecoveryFullGateBindTests : IClassFixture<IsolatedDotnetRootFixture>
{
    private const string GoalPath = "src/goal.txt";
    private const string OperatorScope = "operator:native-observation";
    private const string AttemptId = "accepted-attempt";
    private const string ReceiptId = "passed-train-receipt";

    [Fact]
    public void AcceptedAttempt_BindsStaleFullGateToPassedCandidate()
    {
        using var fixture = CreateFixture();
        WriteAcceptedAttempt(fixture);

        var result = Assert.IsType<AcceptanceCriterionEvidenceRecoveryResult>(Recover(fixture));

        AssertSuccessfulRecovery(fixture, result, "acceptance-attempt", AttemptId);
    }

    [Fact]
    public void PassedMergeTrainReceipt_BindsStaleFullGateToPassedCandidate()
    {
        using var fixture = CreateFixture();
        SavePassedTrainReceipt(fixture);

        var result = Assert.IsType<AcceptanceCriterionEvidenceRecoveryResult>(Recover(fixture));

        AssertSuccessfulRecovery(fixture, result, "merge-train-receipt", ReceiptId);
    }

    [Fact]
    public void OperatorOwnedControl_StaysBoundAndHoldsWithCommitCountMismatch()
    {
        using var fixture = CreateFixture(includeOperatorObligation: true);
        SavePassedTrainReceipt(fixture);

        var result = Assert.IsType<AcceptanceCriterionEvidenceRecoveryResult>(Recover(fixture));

        AssertDirectBindings(fixture, "merge-train-receipt", ReceiptId);
        Assert.False(result.CanComplete);
        Assert.Contains("reason=commit-count-mismatch", result.HoldDiagnostic, StringComparison.Ordinal);
        var control = Assert.Single(fixture.Goal.GetLandingPrerequisiteObligations(fixture.Candidate));
        Assert.Equal(CriterionEvidenceOwner.Operator, control.Owner);
        Assert.Equal(OperatorScope, control.RequiredScope);
        Assert.Equal(fixture.Bound, control.ExpectedCandidateSha);
        Assert.Equal("operator mapping by operator", control.Provenance);
        Assert.True(control.HasSatisfiedEvidenceFor(fixture.Bound));
    }

    [Fact]
    public void NoPassedSource_ReturnsNullAndKeepsStaleBinding()
    {
        using var fixture = CreateFixture();

        Assert.Null(Recover(fixture));

        var obligations = fixture.Goal.CriterionEvidenceObligations;
        Assert.Equal(2, obligations.Count);
        Assert.All(obligations, obligation =>
        {
            Assert.Equal(CriterionEvidenceState.Pending, obligation.State);
            Assert.Equal(fixture.Bound, obligation.ExpectedCandidateSha);
            Assert.Equal("operator mapping by reviewer", obligation.Provenance);
        });
    }

    private static AcceptanceCriterionEvidenceRecoveryResult? Recover(Fixture fixture) =>
        AcceptanceCriterionEvidenceRecovery.TryRecord(
            fixture.Kernel, fixture.Goal, fixture.Repository, "main", fixture.OrchestratorDirectory,
            fixture.ObservedMain, fixture.Candidate, fixture.MergeTrainStore, fixture.CohortStore,
            static (directory, args) => GitCli.Run(directory, args.ToArray()));

    private static void AssertSuccessfulRecovery(Fixture fixture, AcceptanceCriterionEvidenceRecoveryResult result,
        string sourceKind, string sourceId)
    {
        Assert.Equal(sourceKind, result.SourceKind);
        Assert.Equal(sourceId, result.SourceId);
        Assert.Equal(fixture.Candidate, result.CandidateSha);
        AssertDirectBindings(fixture, sourceKind, sourceId);
        Assert.Null(result.HoldDiagnostic);
        Assert.True(result.CanComplete);
        Assert.DoesNotContain("commit-count-mismatch", result.AuditDetail, StringComparison.Ordinal);
        Assert.Empty(GoalOperationJournal.ReadRefusedCarryHolds(fixture.Repository, fixture.Goal.Id));
    }

    private static void AssertDirectBindings(Fixture fixture, string sourceKind, string sourceId)
    {
        var obligations = fixture.Goal.CriterionEvidenceObligations
            .Where(item => item.Owner == CriterionEvidenceOwner.Acceptance).ToArray();
        Assert.Equal(2, obligations.Length);
        Assert.All(obligations, obligation =>
        {
            Assert.Equal(fixture.Candidate, obligation.ExpectedCandidateSha);
            Assert.True(obligation.HasSatisfiedEvidenceFor(fixture.Candidate));
            Assert.Equal($"operator mapping by acceptance:full-gate:terminal-recovery:{sourceKind}:{sourceId}",
                obligation.Provenance);
        });
    }

    private static Fixture CreateFixture(bool includeOperatorObligation = false)
    {
        var repository = CreateGitRepository();
        try
        {
            var (kernel, goal) = CreateVerifiedGoal(repository);
            var branch = GoalWorktrees.BranchName(goal.Id);
            AddGoalBranchCommit(repository, branch, GoalPath, "reviewed content");
            var bound = ReadGit(repository, "rev-parse", branch);
            BindObligations(kernel, goal, bound, includeOperatorObligation);

            AppendCommit(repository, "src/main.txt", "main changes");
            var gateBase = ReadGit(repository, "rev-parse", "main");
            ReadGit(repository, "checkout", branch);
            ReadGit(repository, "rebase", "main");
            AppendCommit(repository, GoalPath, "follow-up content");
            var candidate = ReadGit(repository, "rev-parse", "HEAD");

            // Recovery checks ancestry against the observed main SHA. Patch comparison uses the local
            // main ref, which stays at the gate base so the candidate still has a nonempty range.
            ReadGit(repository, "checkout", "-b", "landed-main");
            AppendCommit(repository, "src/later-main.txt", "main advances after landing");
            var observedMain = ReadGit(repository, "rev-parse", "HEAD");
            ReadGit(repository, "checkout", "main");

            Assert.False(GoalWorktrees.TryComputePatchEquivalence(repository, bound, candidate, "main",
                boundCandidateCarry: true, out _, out var refusal, out _));
            Assert.Equal("commit-count-mismatch", refusal);
            Assert.False(IntegrationOnlyCandidateDrift.TryProve(repository, bound, candidate, "main", branch, out _));

            var orchestratorDirectory = OrchestratorWorkspace.ForDirectory(repository).OrchestratorDirectory;
            Directory.CreateDirectory(orchestratorDirectory);
            return new Fixture(repository, kernel, goal, orchestratorDirectory, gateBase, observedMain, bound, candidate,
                new MergeTrainAcceptanceStore(Path.Combine(orchestratorDirectory, "merge-train-acceptance.db")),
                new CohortAcceptanceStore(Path.Combine(orchestratorDirectory, "cohort-acceptance.db")));
        }
        catch
        {
            TryDeleteDirectory(repository);
            throw;
        }
    }

    private static void BindObligations(AgentOrchestratorKernel kernel, Goal goal, string bound, bool includeOperatorObligation)
    {
        const string operatorCriterion = "Operator observes the result";
        string[] criteria = ["Full acceptance passes", "Goal content preserved"];
        kernel.RecordGoalRefinement(goal.Id, new RefinedSpec(goal.Objective,
            includeOperatorObligation ? [.. criteria, operatorCriterion] : criteria,
            VerificationClass.TestVerifiable, [], [])
        {
            OperatorOwnedAcceptanceCriteria = includeOperatorObligation ? [operatorCriterion] : []
        });
        for (var index = 0; index < criteria.Length; index++)
        {
            kernel.MapCriterionEvidenceOwner(goal.Id, index, 1, CriterionEvidenceOwner.Acceptance,
                "reviewer", CriterionEvidenceScopes.FullAcceptanceGate, expectedCandidateSha: bound);
        }

        if (!includeOperatorObligation) return;
        var control = kernel.MapCriterionEvidenceOwner(goal.Id, criteria.Length, 1, CriterionEvidenceOwner.Operator,
            "operator", OperatorScope, expectedCandidateSha: bound);
        kernel.RecordCriterionEvidence(goal.Id, control.Id, control.Owner, bound, "operator-evidence", OperatorScope,
            passed: true, detail: "Observed the bound candidate.");
    }

    private static void WriteAcceptedAttempt(Fixture fixture)
    {
        var directory = Path.Combine(fixture.OrchestratorDirectory, "acceptance-gate-attempts", fixture.Goal.Id.Value);
        Directory.CreateDirectory(directory);
        var prefix = Path.Combine(directory, AttemptId);
        File.WriteAllText(prefix + ".attempt.json", JsonSerializer.Serialize(new
        {
            attemptId = AttemptId,
            goalId = fixture.Goal.Id.Value,
            branchHeadSha = fixture.Candidate,
            kind = ConductorParallelAcceptanceAttemptCoordinator.GateDispatchKind,
            startedAt = DateTimeOffset.UtcNow,
            executionProtocol = "out-of-process"
        }));
        File.WriteAllText(prefix + ".result.json", JsonSerializer.Serialize(new
        {
            kind = "accepted",
            acceptance = new { passed = true }
        }));
        File.WriteAllText(prefix + ".exit.txt", "0");
    }

    private static void SavePassedTrainReceipt(Fixture fixture)
    {
        MergeTrainMemberBinding Member(GoalId goalId, string path, string resource) =>
            new MergeTrainMemberBinding(goalId, fixture.Candidate, fixture.Candidate, [path], [resource],
                ChangeRiskTier.Behavior, ConductorTransitionDecision.Auto,
                GateReadyMergeStatus.Clean.ToString(), GateReadyMergeReason.NoConflictsDetected.ToString())
            .WithRebasedHead(fixture.Candidate);

        var tree = ReadGit(fixture.Repository, "rev-parse", $"{fixture.Candidate}^{{tree}}");
        var identity = MergeTrainIdentity.Create(
            [Member(fixture.Goal.Id, GoalPath, "resource:goal"), Member(GoalId.New(), "src/other.txt", "resource:other")],
            fixture.GateBase, tree, "manifest-v1");
        var trx = Path.Combine(fixture.OrchestratorDirectory, $"{ReceiptId}.trx");
        File.WriteAllText(trx, """
            <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
              <Results><UnitTestResult testId="1" testName="Passes" outcome="Passed" /></Results>
              <ResultSummary outcome="Completed"><Counters total="1" executed="1" passed="1" failed="0" /></ResultSummary>
            </TestRun>
            """);
        fixture.MergeTrainStore.SaveGateReceipt(new MergeTrainReceipt(
            ReceiptId, identity, MergeTrainGateOutcome.Passed, DateTimeOffset.UtcNow,
            10, [], 0, [trx], ValidForLanding: true));
    }

    private sealed record Fixture(string Repository, AgentOrchestratorKernel Kernel, Goal Goal,
        string OrchestratorDirectory, string GateBase, string ObservedMain, string Bound, string Candidate,
        MergeTrainAcceptanceStore MergeTrainStore, CohortAcceptanceStore CohortStore) : IDisposable
    {
        public void Dispose() => TryDeleteDirectory(Repository);
    }
}
