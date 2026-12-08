using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using static Mcg.AgentOrchestrator.Infrastructure.Tests.LandingExecutorTestsDenylistOwnerHold;

internal sealed class PassedCohortReceiptScenarioFixture : AcceptanceCohortWorkflowTests, IDisposable
{
    // A nested solo-repair checkout can exceed Git's path limit for detached worktrees.
    internal string Repo { get; } = CreateReducedAcceptanceCohortRepository(containerParent: Path.GetTempPath());
    internal AgentOrchestratorKernel Kernel { get; } = new();
    internal Goal[] Goals { get; }
    internal string[] CandidateRevisions { get; }
    internal OrchestratorWorkspace Workspace { get; }
    internal ConductorDriver Driver { get; }
    internal BackgroundGateStartHarness.ScriptedAcceptanceVerifier Verifier { get; }
    internal CohortAcceptanceStore Store { get; }
    internal AcceptanceCohortReceipt Receipt { get; }

    internal PassedCohortReceiptScenarioFixture(int? protectedMemberIndex = 0)
    {
        AddAcceptanceManifest(Repo);
        Goals = [CreateCompletedGoal(Kernel, "Protected member", Repo), CreateCompletedGoal(Kernel, "Ordinary member", Repo)];
        CandidateRevisions =
        [
            CreateWorktreeCandidate(Repo, Goals[0].Id,
                protectedMemberIndex == 0 ? Protected : "src/Mcg.AgentOrchestrator.Infrastructure/ApprovalFirst.cs", "protected"),
            CreateWorktreeCandidate(Repo, Goals[1].Id,
                protectedMemberIndex == 1 ? Protected : "tests/ApprovalPartner.cs", "ordinary")
        ];
        foreach (var (goal, revision) in Goals.Zip(CandidateRevisions))
        {
            Kernel.RecordGoalRefinement(goal.Id, new RefinedSpec(goal.Objective,
                ["The full acceptance gate passes"], VerificationClass.TestVerifiable, [], [])
            { AcceptanceGateOwnedAcceptanceCriteria = ["The full acceptance gate passes"] });
            Kernel.MapCriterionEvidenceOwner(goal.Id, 0, 1, CriterionEvidenceOwner.Acceptance,
                "test", CriterionEvidenceScopes.FullAcceptanceGate, expectedCandidateSha: revision);
        }
        Workspace = OrchestratorWorkspace.ForDirectory(Repo);
        var trx = WritePassingTrx(Repo, "approval-green.trx");
        var cleanup = CreateIsolatedCleanupContext(Repo).Hooks;
        Verifier = new BackgroundGateStartHarness.ScriptedAcceptanceVerifier(
            new AcceptanceVerificationResult(true, false, 0, null,
                Checks: [new AcceptanceCheckResult("approval-hold", true, 0, null)],
                TestResultPaths: [trx]));
        Driver = new ConductorDriver(Kernel, Workspace, Verifier, AgentCatalog.Default().Agents,
            WorkerProfileCatalog.Default(), runAcceptanceAttemptsInCurrentProcess: true,
            cleanupHooks: cleanup);
        var selection = ProjectSelection(Driver, Goals[0], Goals[1]);
        Store = new CohortAcceptanceStore(Path.Combine(Workspace.OrchestratorDirectory, "cohort-acceptance.db"));
        SeedPassedCohortReceipt(Store, Workspace, Kernel, selection, cleanup, trx);
        Receipt = Assert.Single(Store.ReadPassedReceiptsForGoal(Goals[0].Id));
        Assert.True(Receipt.HasAuthoritativeLandingEvidence);
        Assert.Equal(0, Verifier.RunCount);
    }

    internal static IDisposable PauseNewGates() => GateLoadContextProbe.PushLiveGateOccupantProbe(() =>
        Enumerable.Range(0, ConductorBatchLoop.MaxParallelAcceptanceCapacity)
            .Select(slot => new GateLoadContextProbe.LiveGateOccupant(null, $"approval-fixture-{slot}",
                slot, TimeSpan.Zero, RunClass: GateHeartbeatRunClass.Acceptance,
                RunId: $"approval-fixture-run-{slot}")).ToArray());

    internal IReadOnlyList<string> Tick(bool waitForAdmissionFacts = true, ConductorBatchLoop? loop = null)
    {
        if (waitForAdmissionFacts) WarmAdmissionFacts();
        BatchTickSummary? tick = null;
        (loop ?? new ConductorBatchLoop()).Run(Kernel, Driver, ConductorAutonomyPolicy.Permissive,
            Path.Combine(Repo, "stop-does-not-exist"), maxIterations: 1, onTick: summary => tick = summary);
        return Assert.IsType<BatchTickSummary>(tick).ProgressLines!;
    }

    internal void WarmAdmissionFacts()
    {
        AdmissionFactsTestData.Warm(Driver, Kernel);
        // Setup derivation diagnostics are outside the tick/projection being observed.
        _ = Driver.AdmissionFacts.Reader!.DrainReports().ToArray();
    }

    public void Dispose()
    {
        Driver.AdmissionFacts.Stop();
        if (Driver.AdmissionFacts.Reader is { } reader)
            AdmissionFactsTestData.Wait(reader.Derivation.Completion, "Scenario admission worker did not exit.");
        DeleteDirectory(Path.GetDirectoryName(Repo)!);
    }

    private static void SeedPassedCohortReceipt(
        CohortAcceptanceStore store,
        OrchestratorWorkspace workspace,
        AgentOrchestratorKernel kernel,
        ConductorAcceptanceCohortSelection selection,
        GoalWorktreeCleanupHooks cleanup,
        string trx)
    {
        var bindings = selection.BindMembers(id => kernel.GetGoal(id).AuthoritativeBrief.Version);
        var main = selection.Members[0].MainRevision;
        using var integration = GoalWorktrees.CreateAcceptanceCohortWorkspace(
            workspace.ExecutionDirectory, main, bindings, workspace.IntegrationBranch, cleanup);
        var changedPaths = bindings.SelectMany(member => member.LandingPaths)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var plan = GoalAcceptanceVerifier.ComputeEffectiveAcceptancePlanIdentity(integration.Path, changedPaths);
        var identity = AcceptanceCohortIdentity.Create(bindings, main, integration.TreeRevision, plan);
        store.SaveGateReceipt(new AcceptanceCohortReceipt(
            $"cohort-receipt-v2-{identity.Value[(AcceptanceCohortIdentity.Version.Length + 1)..]}",
            identity, AcceptanceCohortGateOutcome.Passed, DateTimeOffset.UtcNow, 0, [],
            GateExitCode: 0, GateTestResultPaths: [trx], ValidForLanding: true));
    }
}
