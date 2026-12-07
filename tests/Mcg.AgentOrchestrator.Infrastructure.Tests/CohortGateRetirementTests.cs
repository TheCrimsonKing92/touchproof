using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: repositories, stores and process doubles belong to each scenario.
public sealed class CohortGateRetirementTests : AcceptanceCohortWorkflowTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RunAcceptanceCohort_WithoutPassedReceipt_RefusesWithCohortGateRetired(bool background)
    {
        using var scenario = new Scenario();
        Assert.Null(scenario.Store.TryReadReceipt(scenario.Identity.Value));
        Assert.Empty(scenario.Attempts.ReadAll());

        var result = scenario.Driver.RunAcceptanceCohort(scenario.Selection, scenario.Goals,
            ConductorAutonomyPolicy.Permissive, runGateInBackground: background);

        Assert.Equal($"outcome=refused reason=cohort-gate-retired fallback=ordinary cohort={scenario.Identity.Value}", result.Detail);
        Assert.Null(result.Receipt);
        Assert.Empty(result.MemberResults);
        Assert.Equal(0, scenario.Verifier.RunCount);
        Assert.Equal(0, scenario.Launches);
        Assert.Empty(scenario.Attempts.ReadAll());
        Assert.Null(scenario.Store.TryReadReceipt(scenario.Identity.Value));
    }

    [Fact]
    public void RunningCohortGroupedAttempt_ReconcilesAbandonedOnOneTick()
    {
        using var scenario = new Scenario();
        var attempt = scenario.Attempts.Create("cohort", scenario.Selection.Members,
            scenario.Identity.ObservedMainRevision, scenario.Identity.CombinedTreeRevision,
            scenario.Identity.ManifestIdentity, scenario.Identity.Value, scenario.Repo,
            ConductorAutonomyPolicy.Permissive) with { OwnerProcessId = 222 };
        ConductorGroupedGateAttemptCoordinator.Save(attempt);
        Assert.Equal("Running", Assert.Single(scenario.Attempts.ReadOpen()).Outcome);

        var stop = scenario.Workspace.ConductorStopFilePath;
        ConductorDrainSignal.Write(ConductorDrainSignal.PathFor(stop), 1800);
        var summary = new ConductorBatchLoop().Run(scenario.Kernel, scenario.Driver,
            ConductorAutonomyPolicy.Permissive, stop, maxIterations: 1);

        Assert.Equal(1, summary.Ticks);
        var reconciled = Assert.Single(scenario.Attempts.ReadAll());
        Assert.Equal(attempt.AttemptId, reconciled.AttemptId);
        Assert.Equal("Reconciled", reconciled.Outcome);
        Assert.Equal("refused:cohort-gate-retired", reconciled.Detail);
        Assert.NotNull(reconciled.ReconciledAt);
        Assert.Null(reconciled.AdoptedByGenerationId);
        Assert.Empty(scenario.Attempts.ReadOpen());
        Assert.Equal(0, scenario.Verifier.RunCount);
        Assert.Equal(0, scenario.Launches);
    }

    [Fact]
    public void PassedLandableCohortReceipt_StillLandsBothMembers()
    {
        using var scenario = new Scenario();
        var receipt = scenario.Store.SaveGateReceipt(new AcceptanceCohortReceipt(
            "retired-cohort-passed", scenario.Identity, AcceptanceCohortGateOutcome.Passed,
            DateTimeOffset.UtcNow, 1, [], 0, [WritePassingTrx(scenario.Repo, "retired-cohort-passed.trx")],
            ValidForLanding: true));
        Assert.True(receipt.HasAuthoritativeLandingEvidence);
        var landings = new List<ConductorLandingReceipt>();
        scenario.Driver.SuccessfulLandingSink = landings.Add;

        var result = scenario.Driver.RunAcceptanceCohort(scenario.Selection, scenario.Goals,
            ConductorAutonomyPolicy.Permissive, runGateInBackground: true);

        Assert.Equal(receipt.ReceiptId, result.Receipt?.ReceiptId);
        Assert.Equal(2, result.MemberResults.Count);
        foreach (var goal in scenario.Goals)
        {
            Assert.IsType<ConductorAdvanceOutcome.Executed>(result.MemberResults[goal.Id.Value].Outcome);
            Assert.Single(landings, landing => landing.GoalId == goal.Id.Value);
        }
        Assert.Equal(scenario.Identity.CombinedTreeRevision, RunGitOutput(scenario.Repo, "rev-parse", "main^{tree}").Trim());
        Assert.Equal(0, scenario.Verifier.RunCount);
        Assert.Equal(0, scenario.Launches);
        Assert.Empty(scenario.Attempts.ReadAll());
    }

    private sealed class Scenario : IDisposable
    {
        internal string Repo { get; } = CreateReducedAcceptanceCohortRepository();
        internal AgentOrchestratorKernel Kernel { get; } = new();
        internal OrchestratorWorkspace Workspace { get; }
        internal Goal[] Goals { get; }
        internal FakeAcceptanceVerifier Verifier { get; } =
            FakeAcceptanceVerifier.Throws(new InvalidOperationException("The cohort verifier must stay idle."));
        internal ConductorDriver Driver { get; }
        internal ConductorAcceptanceCohortSelection Selection { get; }
        internal AcceptanceCohortIdentity Identity { get; }
        internal CohortAcceptanceStore Store { get; }
        internal ConductorGroupedGateAttemptCoordinator Attempts { get; }
        internal int Launches { get; private set; }

        internal Scenario()
        {
            try
            {
                AddAcceptanceManifest(Repo);
                var first = CreateCompletedGoal(Kernel, "First retired cohort member", Repo);
                var second = CreateCompletedGoal(Kernel, "Second retired cohort member", Repo);
                Goals = [first, second];
                CreateWorktreeCandidate(Repo, first.Id, "src/Mcg.AgentOrchestrator.Infrastructure/First.cs", "first");
                CreateWorktreeCandidate(Repo, second.Id, "tests/Second.cs", "second");
                Workspace = OrchestratorWorkspace.ForDirectory(Repo);
                var cleanup = CreateIsolatedCleanupContext(Repo).Hooks;
                Driver = new ConductorDriver(Kernel, Workspace, Verifier, AgentCatalog.Default().Agents,
                    WorkerProfileCatalog.Default(), cleanupHooks: cleanup);
                Attempts = new ConductorGroupedGateAttemptCoordinator(
                    Path.Combine(Workspace.OrchestratorDirectory, "grouped-gate-attempts"),
                    launch: _ =>
                    {
                        Launches++;
                        throw new InvalidOperationException("The cohort launcher must stay idle.");
                    }, isProcessAlive: _ => false);
                Driver.EnableOwnedGroupedGateAttempts(Attempts);

                Selection = ProjectSelection(Driver, first, second);
                var bindings = Selection.BindMembers(id => Kernel.GetGoal(id).AuthoritativeBrief.Version);
                using var integration = GoalWorktrees.CreateAcceptanceCohortWorkspace(Repo,
                    Selection.Members[0].MainRevision, bindings, Workspace.IntegrationBranch, cleanup);
                Identity = AcceptanceCohortIdentity.Create(bindings, Selection.Members[0].MainRevision,
                    integration.TreeRevision, GoalAcceptanceVerifier.ComputeEffectiveAcceptancePlanIdentity(
                        integration.Path, bindings.SelectMany(member => member.LandingPaths).ToArray()));
                Store = new CohortAcceptanceStore(Path.Combine(Workspace.OrchestratorDirectory, "cohort-acceptance.db"));
            }
            catch
            {
                DeleteDirectory(Repo);
                throw;
            }
        }

        public void Dispose() => DeleteDirectory(Repo);
    }
}
