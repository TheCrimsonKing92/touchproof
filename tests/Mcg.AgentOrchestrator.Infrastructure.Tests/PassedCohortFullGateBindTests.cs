using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: each case owns its repository and stores, and console capture is local.
public sealed class PassedCohortFullGateBindTests : AcceptanceCohortWorkflowTests
{
    private const string GoalPath = "src/goal.txt";
    private const string SiblingPath = "docs/sibling.txt";

    [Fact]
    public void CohortLandingRecovery_BindsStaleFullGateFromReceiptAndRecordsLanded()
    {
        using var fixture = CreateFixture();
        RunGit(fixture.Repository, "branch", LandingExecutor.IntegrationBranchName, fixture.Main);
        fixture.Store.PrepareLanding(fixture.Receipt, fixture.Cohort.CommitRevision, fixture.Main);
        RunGit(fixture.Repository, "update-ref", $"refs/heads/{LandingExecutor.IntegrationBranchName}",
            fixture.Cohort.CommitRevision, fixture.Main);
        RunGit(fixture.Repository, "update-ref", "refs/heads/main", fixture.Cohort.CommitRevision, fixture.Main);
        Assert.False(GoalWorktrees.TryComputePatchEquivalence(fixture.Repository, fixture.Bound, fixture.Candidate,
            "main", boundCandidateCarry: true, out _, out _, out _));
        Assert.False(IntegrationOnlyCandidateDrift.TryProve(fixture.Repository, fixture.Bound, fixture.Candidate,
            "main", GoalWorktrees.BranchName(fixture.Goal.Id), out _));

        var recovered = new List<ConductorLandingReceipt>();
        var output = AsyncLocalConsoleRouter.Capture(() =>
        {
            var driver = new ConductorDriver(
                fixture.Kernel,
                fixture.Workspace,
                FakeAcceptanceVerifier.Throws(new InvalidOperationException("Recovery must not run a gate.")),
                AgentCatalog.Default().Agents,
                WorkerProfileCatalog.Default(),
                cleanupHooks: CreateIsolatedCleanupContext(fixture.Workspace.ExecutionDirectory).Hooks);
            driver.SuccessfulLandingSink = recovered.Add;
        });

        Assert.DoesNotContain("COHORT_RECOVERY_HELD", output, StringComparison.Ordinal);
        Assert.Equal(fixture.Goals.Select(goal => goal.Id.Value).Order(StringComparer.Ordinal),
            recovered.Select(receipt => receipt.GoalId).Order(StringComparer.Ordinal));
        Assert.All(fixture.Goals, goal => Assert.True(GoalOperationJournal.HasCompletedLandingEvidence(
            GoalOperationJournal.Read(fixture.Repository, goal.Id))));
        var lifecycleText = string.Join('\n', Directory.EnumerateFiles(fixture.Workspace.GoalLifecycleEventsDirectory, "*.jsonl")
            .Select(File.ReadAllText));
        Assert.Equal(2, lifecycleText.Split("\"eventType\":\"GoalLanded\"", StringSplitOptions.None).Length - 1);
        Assert.Empty(fixture.Store.RecoverPreparedLandings(fixture.Repository, "main"));
        AssertDirectBinding(fixture);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    public void NonAuthoritativeCohortReceipt_DoesNotBind(bool validForLanding, int gateExitCode)
    {
        using var fixture = CreateFixture();
        var receipt = fixture.Receipt with { ValidForLanding = validForLanding, GateExitCode = gateExitCode };
        Assert.False(receipt.HasAuthoritativeLandingEvidence);
        var original = fixture.Goal.CriterionEvidenceObligations.ToArray();

        AcceptanceCriterionEvidence.BindPassedCohortFullGateObligations(fixture.Goal, receipt, fixture.Kernel);

        Assert.Equal(original, fixture.Goal.CriterionEvidenceObligations.ToArray());
    }

    [Fact]
    public void GoalAbsentFromReceipt_DoesNotBind()
    {
        using var fixture = CreateFixture();
        var absent = CreateCompletedGoal(fixture.Kernel, "Goal outside the tested cohort", fixture.Repository);
        BindObligations(fixture.Kernel, absent, fixture.Bound, ["Full acceptance passes"]);
        var original = Assert.Single(absent.CriterionEvidenceObligations);
        Assert.DoesNotContain(fixture.Receipt.Identity.Members, member => member.GoalId == absent.Id);

        AcceptanceCriterionEvidence.BindPassedCohortFullGateObligations(absent, fixture.Receipt, fixture.Kernel);

        Assert.Equal(original, Assert.Single(absent.CriterionEvidenceObligations));
    }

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
            Assert.Equal($"operator mapping by acceptance:full-gate:cohort-receipt:{fixture.Receipt.ReceiptId}",
                obligation.Provenance);
            Assert.Contains($"source=cohort-receipt:{fixture.Receipt.ReceiptId}", obligation.Detail,
                StringComparison.Ordinal);
        });
        Assert.Empty(GoalOperationJournal.ReadRefusedCarryHolds(fixture.Repository, fixture.Goal.Id));
        Assert.DoesNotContain(GoalOperationJournal.ReadActive(fixture.Repository, fixture.Goal.Id).Entries, entry =>
            entry.Operation is "conductor:criterion-evidence-landing-carry" or
                "conductor:criterion-evidence-patch-carry" or "conductor:obligation-auto-rebind");
    }

    private static Fixture CreateFixture()
    {
        var repository = CreateAcceptanceCohortRepository();
        AcceptanceCohortWorkspace? cohort = null;
        try
        {
            AddAcceptanceManifest(repository);
            var kernel = new AgentOrchestratorKernel();
            var goal = CreateCompletedGoal(kernel, $"Update {GoalPath}", repository);
            var sibling = CreateCompletedGoal(kernel, $"Update {SiblingPath}", repository);
            var firstBranch = GoalWorktrees.BranchName(goal.Id);
            var (_, bound) = CreateCandidate(repository, goal.Id.Value, GoalPath, "reviewed content");
            BindObligations(kernel, goal, bound, ["Full acceptance passes", "Goal content preserved"]);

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
            var store = new CohortAcceptanceStore(Path.Combine(workspace.OrchestratorDirectory, "cohort-acceptance.db"));
            var members = new[]
            {
                Bind(goal.Id, candidate, GoalPath, "resource:first"),
                Bind(sibling.Id, siblingCandidate, SiblingPath, "resource:second")
            };
            cohort = GoalWorktrees.CreateAcceptanceCohortWorkspace(repository, main, members, "main");
            var identity = AcceptanceCohortIdentity.Create(members, main, cohort.TreeRevision,
                GoalAcceptanceVerifier.ComputeEffectiveAcceptancePlanIdentity(
                    cohort.Path, members.SelectMany(member => member.LandingPaths).ToArray()));
            var receipt = store.SaveGateReceipt(new AcceptanceCohortReceipt(
                "receipt-stale-cohort-full-gate", identity, AcceptanceCohortGateOutcome.Passed, DateTimeOffset.UtcNow,
                100, [], GateExitCode: 0,
                GateTestResultPaths: [WritePassingTrx(workspace.OrchestratorDirectory, "passed-cohort.trx")],
                ValidForLanding: true));
            Assert.True(receipt.HasAuthoritativeLandingEvidence);
            return new Fixture(repository, kernel, [goal, sibling], workspace, store, cohort, receipt, main, bound, candidate);
        }
        catch
        {
            cohort?.Dispose();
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
        AgentOrchestratorKernel kernel, Goal goal, string bound, string[] acceptanceCriteria)
    {
        kernel.RecordGoalRefinement(goal.Id, new RefinedSpec(goal.Objective, acceptanceCriteria, VerificationClass.TestVerifiable, [], []));
        for (var index = 0; index < acceptanceCriteria.Length; index++)
            kernel.MapCriterionEvidenceOwner(goal.Id, index, 1, CriterionEvidenceOwner.Acceptance,
                "reviewer", CriterionEvidenceScopes.FullAcceptanceGate, expectedCandidateSha: bound);
    }

    private sealed record Fixture(
        string Repository, AgentOrchestratorKernel Kernel, Goal[] Goals, OrchestratorWorkspace Workspace,
        CohortAcceptanceStore Store, AcceptanceCohortWorkspace Cohort, AcceptanceCohortReceipt Receipt,
        string Main, string Bound, string Candidate) : IDisposable
    {
        public Goal Goal => Goals[0];

        public void Dispose()
        {
            Cohort.Dispose();
            DeleteDirectory(Repository);
        }
    }
}
