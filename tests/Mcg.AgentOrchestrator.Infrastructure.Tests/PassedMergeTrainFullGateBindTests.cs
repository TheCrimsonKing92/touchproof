using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

using Recovery = Mcg.AgentOrchestrator.App.Orchestration.MergeTrainLandingRecovery;

public sealed class PassedMergeTrainFullGateBindTests : AcceptanceCohortWorkflowTests
{
    private const string GoalPath = "src/goal.txt";
    private const string SiblingPath = "docs/sibling.txt";
    private const string OperatorScope = "operator:native-observation";

    [Fact]
    public void StaleFullGateMember_PassedTrainReceiptBindsTestedCandidateAndLands()
    {
        using var fixture = CreateFixture();

        var result = ExecuteTrain(fixture);

        Assert.Equal(GroupedLandingOutcome.Advanced, result.Outcome);
        Assert.Null(result.EvidenceGaps);
        Assert.Equal(fixture.Train.CommitRevision, RunGitOutput(fixture.Repository, "rev-parse", "main").Trim());
        AssertDirectBinding(fixture);
        var sibling = Assert.Single(fixture.Goals[1].CriterionEvidenceObligations);
        Assert.Equal("operator mapping by reviewer", sibling.Provenance);
        Assert.True(sibling.HasSatisfiedEvidenceFor(fixture.Receipt.Identity.Members[1].CandidateRevision));
    }

    [Fact]
    public void OperatorOwnedControl_StaysBoundAndHoldsWithCommitCountMismatch()
    {
        using var fixture = CreateFixture(OperatorScope);

        var result = ExecuteTrain(fixture);

        Assert.Equal(GroupedLandingOutcome.RetryableHold, result.Outcome);
        Assert.NotNull(result.EvidenceGaps);
        Assert.Contains("reason=commit-count-mismatch", result.Message, StringComparison.Ordinal);
        Assert.Equal(fixture.Main, RunGitOutput(fixture.Repository, "rev-parse", "main").Trim());
        AssertDirectBinding(fixture);
        var control = Assert.Single(fixture.Goal.GetLandingPrerequisiteObligations(fixture.Candidate));
        Assert.Equal(CriterionEvidenceOwner.Operator, control.Owner);
        Assert.Equal(OperatorScope, control.RequiredScope);
        Assert.Equal(fixture.Bound, control.ExpectedCandidateSha);
        Assert.True(control.HasSatisfiedEvidenceFor(fixture.Bound));
    }

    [Fact]
    public void NonAcceptanceOwnedFullGateObligation_IsNotBound()
    {
        using var fixture = CreateFixture(CriterionEvidenceScopes.FullAcceptanceGate);

        var result = ExecuteTrain(fixture);

        Assert.Equal(GroupedLandingOutcome.RetryableHold, result.Outcome);
        AssertDirectBinding(fixture);
        var control = Assert.Single(fixture.Goal.GetLandingPrerequisiteObligations(fixture.Candidate));
        Assert.Equal(CriterionEvidenceOwner.Operator, control.Owner);
        Assert.Equal(CriterionEvidenceScopes.FullAcceptanceGate, control.RequiredScope);
        Assert.Equal(fixture.Bound, control.ExpectedCandidateSha);
        Assert.Equal("operator mapping by operator", control.Provenance);
        Assert.True(control.HasSatisfiedEvidenceFor(fixture.Bound));
    }

    [Fact]
    public void PreparedLandingRecovery_BindsStaleFullGateFromReceipt()
    {
        using var fixture = CreateFixture();
        fixture.Store.PrepareLanding(fixture.Receipt, fixture.Train.CommitRevision, fixture.Main);
        RunGit(fixture.Repository, "update-ref", "refs/heads/main", fixture.Train.CommitRevision, fixture.Main);
        var recovered = new List<GoalId>();

        Recovery.Recover(fixture.Kernel, fixture.Workspace, NullGoalLifecycleEventWriter.Instance,
            fixture.Store, "main", (_, _) => new MemoryStream(), [],
            (goal, result) =>
            {
                Assert.True(result.MainAdvanced);
                Assert.Equal(fixture.Train.CommitRevision, result.MergeCommitSha);
                recovered.Add(goal.Id);
            }, index: null, utcNow: () => DateTimeOffset.UnixEpoch, sink: null);

        Assert.Equal(fixture.Goals.Select(goal => goal.Id), recovered);
        AssertDirectBinding(fixture);
    }

    [Fact]
    public void NonAuthoritativeReceipt_DoesNotBind()
    {
        using var fixture = CreateFixture();
        var receipt = fixture.Receipt with { ValidForLanding = false };

        AcceptanceCriterionEvidence.BindPassedMergeTrainFullGateObligations(fixture.Goal, receipt, fixture.Kernel);

        Assert.All(fixture.Goal.CriterionEvidenceObligations, obligation =>
        {
            Assert.Equal(fixture.Bound, obligation.ExpectedCandidateSha);
            Assert.Equal("operator mapping by reviewer", obligation.Provenance);
        });
    }

    private static GroupedLandingResult ExecuteTrain(Fixture fixture) =>
        LandingExecutor.ExecuteMergeTrain(fixture.Kernel, fixture.Goals, fixture.Workspace,
            fixture.Receipt, fixture.Train.CommitRevision, fixture.Store, ConductorAutonomyPolicy.Permissive);

    private static void AssertDirectBinding(Fixture fixture)
    {
        var fullGate = fixture.Goal.CriterionEvidenceObligations.Where(item =>
            item.Owner == CriterionEvidenceOwner.Acceptance &&
            item.RequiredScope == CriterionEvidenceScopes.FullAcceptanceGate).ToArray();
        Assert.Equal(2, fullGate.Length);
        Assert.All(fullGate, obligation =>
        {
            Assert.Equal(fixture.Candidate, obligation.ExpectedCandidateSha);
            Assert.True(obligation.HasSatisfiedEvidenceFor(fixture.Candidate));
            Assert.Equal($"operator mapping by acceptance:full-gate:merge-train-receipt:{fixture.Receipt.ReceiptId}",
                obligation.Provenance);
            Assert.Contains($"source=merge-train-receipt:{fixture.Receipt.ReceiptId}", obligation.Detail,
                StringComparison.Ordinal);
        });
        Assert.Empty(GoalOperationJournal.ReadRefusedCarryHolds(fixture.Repository, fixture.Goal.Id));
        Assert.DoesNotContain(GoalOperationJournal.ReadActive(fixture.Repository, fixture.Goal.Id).Entries, entry =>
            entry.Operation is "conductor:criterion-evidence-patch-carry" or "conductor:obligation-auto-rebind");
    }

    private static Fixture CreateFixture(string? controlScope = null)
    {
        var repository = CreateAcceptanceCohortRepository();
        MergeTrainWorkspace? train = null;
        try
        {
            var kernel = new AgentOrchestratorKernel();
            var goal = CreateCompletedGoal(kernel, $"Update {GoalPath}", repository);
            var sibling = CreateCompletedGoal(kernel, $"Update {SiblingPath}", repository);
            var firstBranch = GoalWorktrees.BranchName(goal.Id);
            var (_, bound) = CreateCandidate(repository, goal.Id.Value, GoalPath, "reviewed content");
            BindObligations(kernel, goal, bound, ["Full acceptance passes", "Goal content preserved"], controlScope);

            CommitFixtureFile(repository, "src/main.txt", "main changes");
            var main = RunGitOutput(repository, "rev-parse", "main").Trim();
            var (_, siblingCandidate) = CreateCandidate(repository, sibling.Id.Value, SiblingPath, "sibling content");
            BindObligations(kernel, sibling, siblingCandidate, ["Sibling full acceptance passes"]);

            RunGit(repository, "checkout", firstBranch);
            CommitFixtureFile(repository, GoalPath, "follow-up content");
            RunGit(repository, "merge", "--no-ff", "-m", "Integrate main", "main");
            var candidate = RunGitOutput(repository, "rev-parse", "HEAD").Trim();
            RunGit(repository, "checkout", "main");

            Assert.False(GoalWorktrees.TryComputePatchEquivalence(repository, bound, candidate, "main",
                boundCandidateCarry: true, out _, out var refusal, out _));
            Assert.Equal("commit-count-mismatch", refusal);
            Assert.False(IntegrationOnlyCandidateDrift.TryProve(repository, bound, candidate, "main", firstBranch, out _));
            Assert.False(PassedHeadCandidateDrift.TryProve(repository, bound, candidate, "main", out _));

            var workspace = OrchestratorWorkspace.ForDirectory(repository);
            var state = new SqliteOrchestratorStateRepository(workspace.SqliteStatePath);
            state.SaveAsync(kernel).GetAwaiter().GetResult();
            var store = new MergeTrainAcceptanceStore(Path.Combine(workspace.OrchestratorDirectory, "merge-train-acceptance.db"));
            train = GoalWorktrees.CreateMergeTrainWorkspace(repository, main,
                [TrainBind(goal.Id, candidate, GoalPath, "resource:first"),
                 TrainBind(sibling.Id, siblingCandidate, SiblingPath, "resource:second")], "main");
            var identity = MergeTrainIdentity.Create(train.Members, main, train.TreeRevision, "manifest-v1");
            var receipt = store.SaveGateReceipt(new MergeTrainReceipt(
                "receipt-stale-full-gate", identity, MergeTrainGateOutcome.Passed, DateTimeOffset.UtcNow,
                100, [], GateExitCode: 0,
                GateTestResultPaths: [WritePassingTrx(workspace.OrchestratorDirectory, "passed-merge-train.trx")],
                ValidForLanding: true));
            Assert.True(receipt.HasAuthoritativeLandingEvidence);
            return new Fixture(repository, kernel, [goal, sibling], workspace, store, train, receipt, main, bound, candidate);
        }
        catch
        {
            train?.Dispose();
            DeleteDirectory(repository);
            throw;
        }
    }

    private static void CommitFixtureFile(string repository, string relativePath, string content)
    {
        var path = Path.Combine(repository, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        RunGit(repository, "add", relativePath);
        RunGit(repository, "commit", "-m", $"Add {relativePath}");
    }

    private static void BindObligations(
        AgentOrchestratorKernel kernel, Goal goal, string bound, string[] acceptanceCriteria, string? controlScope = null)
    {
        const string controlCriterion = "Operator observes the result";
        string[] criteria = controlScope is null ? acceptanceCriteria : [.. acceptanceCriteria, controlCriterion];
        kernel.RecordGoalRefinement(goal.Id, new RefinedSpec(goal.Objective, criteria, VerificationClass.TestVerifiable, [], [])
        {
            OperatorOwnedAcceptanceCriteria = controlScope is null ? [] : [controlCriterion]
        });
        for (var index = 0; index < acceptanceCriteria.Length; index++)
            kernel.MapCriterionEvidenceOwner(goal.Id, index, 1, CriterionEvidenceOwner.Acceptance,
                "reviewer", CriterionEvidenceScopes.FullAcceptanceGate, expectedCandidateSha: bound);

        if (controlScope is null) return;
        var control = kernel.MapCriterionEvidenceOwner(goal.Id, acceptanceCriteria.Length, 1, CriterionEvidenceOwner.Operator,
            "operator", controlScope, expectedCandidateSha: bound);
        kernel.RecordCriterionEvidence(goal.Id, control.Id, control.Owner, bound, "operator-evidence", controlScope,
            passed: true, detail: "Observed the bound candidate.");
    }

    private sealed record Fixture(
        string Repository, AgentOrchestratorKernel Kernel, Goal[] Goals, OrchestratorWorkspace Workspace,
        MergeTrainAcceptanceStore Store, MergeTrainWorkspace Train, MergeTrainReceipt Receipt,
        string Main, string Bound, string Candidate) : IDisposable
    {
        public Goal Goal => Goals[0];

        public void Dispose()
        {
            Train.Dispose();
            DeleteDirectory(Repository);
        }
    }
}
