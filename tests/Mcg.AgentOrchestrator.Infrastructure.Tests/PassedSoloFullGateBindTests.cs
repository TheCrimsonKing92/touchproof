using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using static LandingExecutorGitFixture;

// Parallel-safe: each test uses its own git repository and state stores.
public sealed class PassedSoloFullGateBindTests : IClassFixture<IsolatedDotnetRootFixture>
{
    private const string GoalPath = "src/goal.txt";
    private const string OperatorScope = "operator:native-observation";

    [Fact]
    public void StaleFullGate_PassedSoloOutcomeBindsCandidateAndLands()
    {
        using var fixture = CreateFixture();
        RecordPassedOutcome(fixture);

        var result = LandingExecutor.Execute(fixture.Kernel, fixture.Goal, fixture.Workspace);

        Assert.True(result.MainAdvanced, result.Message);
        Assert.DoesNotContain("commit-count-mismatch", result.Message, StringComparison.Ordinal);
        Assert.Equal(result.MergeCommitSha, ReadGit(fixture.Repository, "rev-parse", "main"));
        Assert.Equal("follow-up content", ReadGit(fixture.Repository, "show", $"main:{GoalPath}"));
        AssertDirectBindings(fixture);
        Assert.Empty(GoalOperationJournal.ReadRefusedCarryHolds(fixture.Repository, fixture.Goal.Id));
        Assert.DoesNotContain(GoalOperationJournal.ReadActive(fixture.Repository, fixture.Goal.Id).Entries, entry =>
            entry.Operation is "conductor:criterion-evidence-landing-carry" or
                "conductor:criterion-evidence-patch-carry" or "conductor:obligation-auto-rebind");
    }

    [Fact]
    public void NoPassedOutcome_KeepsRefusalAndStaleBinding()
    {
        using var fixture = CreateFixture();

        var result = LandingExecutor.Execute(fixture.Kernel, fixture.Goal, fixture.Workspace);

        Assert.False(result.MainAdvanced);
        Assert.Equal(fixture.Main, ReadGit(fixture.Repository, "rev-parse", "main"));
        var escalation = Assert.IsType<LandingDecision.Escalate>(result.Decision);
        Assert.Equal(
            $"Acceptance-owned criterion evidence remains outstanding, but no deterministic passed acceptance outcome matches candidate {fixture.Candidate} on main {fixture.Main}. No obligation was resolved.",
            escalation.Reason);
        var obligations = fixture.Goal.CriterionEvidenceObligations;
        Assert.Equal(2, obligations.Count);
        Assert.All(obligations, obligation =>
        {
            Assert.Equal(CriterionEvidenceState.Pending, obligation.State);
            Assert.Equal(fixture.Bound, obligation.ExpectedCandidateSha);
            Assert.Equal("operator mapping by reviewer", obligation.Provenance);
        });
    }

    [Fact]
    public void OperatorOwnedControl_StaysBoundAndHoldsWithCommitCountMismatch()
    {
        using var fixture = CreateFixture(includeOperatorObligation: true);
        RecordPassedOutcome(fixture);

        var result = LandingExecutor.Execute(fixture.Kernel, fixture.Goal, fixture.Workspace);

        Assert.False(result.MainAdvanced);
        Assert.Equal(fixture.Main, ReadGit(fixture.Repository, "rev-parse", "main"));
        var escalation = Assert.IsType<LandingDecision.Escalate>(result.Decision);
        Assert.Contains("reason=commit-count-mismatch", escalation.Reason, StringComparison.Ordinal);
        AssertDirectBindings(fixture);
        var control = Assert.Single(fixture.Goal.GetLandingPrerequisiteObligations(fixture.Candidate));
        Assert.Equal(CriterionEvidenceOwner.Operator, control.Owner);
        Assert.Equal(OperatorScope, control.RequiredScope);
        Assert.Equal(fixture.Bound, control.ExpectedCandidateSha);
        Assert.Equal("operator mapping by operator", control.Provenance);
        Assert.True(control.HasSatisfiedEvidenceFor(fixture.Bound));
    }

    private static void RecordPassedOutcome(Fixture fixture) =>
        GoalOperationJournal.AcceptancePassed(fixture.Repository, fixture.Goal, "conductor:acceptance",
            fixture.Candidate, fixture.Main, "passing acceptance for the solo candidate");

    private static void AssertDirectBindings(Fixture fixture)
    {
        var obligations = fixture.Goal.CriterionEvidenceObligations
            .Where(item => item.Owner == CriterionEvidenceOwner.Acceptance)
            .ToArray();
        Assert.Equal(2, obligations.Length);
        Assert.All(obligations, obligation =>
        {
            Assert.Equal(fixture.Candidate, obligation.ExpectedCandidateSha);
            Assert.True(obligation.HasSatisfiedEvidenceFor(fixture.Candidate));
            Assert.Equal("operator mapping by acceptance:full-gate:goal-operation:conductor:acceptance",
                obligation.Provenance);
            Assert.Contains("source=goal-operation:conductor:acceptance", obligation.Detail, StringComparison.Ordinal);
        });
    }

    private static Fixture CreateFixture(bool includeOperatorObligation = false)
    {
        var repository = CreateGitRepository();
        try
        {
            var workspace = OrchestratorWorkspace.ForDirectory(repository);
            var (kernel, goal) = CreateVerifiedGoal(repository);
            var branch = GoalWorktrees.BranchName(goal.Id);
            AddGoalBranchCommit(repository, branch, GoalPath, "reviewed content");
            var bound = ReadGit(repository, "rev-parse", branch);
            BindObligations(kernel, goal, bound, includeOperatorObligation);

            AppendCommit(repository, "src/main.txt", "main changes");
            var main = ReadGit(repository, "rev-parse", "main");
            ReadGit(repository, "checkout", branch);
            AppendCommit(repository, GoalPath, "follow-up content");
            ReadGit(repository, "merge", "--no-ff", "-m", "Integrate main", "main");
            var candidate = ReadGit(repository, "rev-parse", "HEAD");
            ReadGit(repository, "checkout", "main");

            Assert.False(GoalWorktrees.TryComputePatchEquivalence(repository, bound, candidate, "main",
                boundCandidateCarry: true, out _, out var refusal, out _));
            Assert.Equal("commit-count-mismatch", refusal);
            Assert.False(IntegrationOnlyCandidateDrift.TryProve(repository, bound, candidate, "main", branch, out _));

            return new Fixture(repository, kernel, goal, workspace, main, bound, candidate);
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

    private sealed record Fixture(string Repository, AgentOrchestratorKernel Kernel, Goal Goal,
        OrchestratorWorkspace Workspace, string Main, string Bound, string Candidate) : IDisposable
    {
        public void Dispose() => TryDeleteDirectory(Repository);
    }
}
