using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: repositories, stores, clocks and process/job seams belong to each scenario.
public sealed class RelaunchDrainV1GroupedGateScenarioTests : AcceptanceCohortWorkflowTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DriverCount_DefaultRetainsAllLiveAttempts(bool legacy)
    {
        using var scenario = new Scenario();
        if (legacy)
        {
            var coordinator = new ConductorGroupedGateAttemptCoordinator(scenario.AttemptRoot,
                generationId: 111, isProcessAlive: pid => pid == 222);
            var attempt = ConductorLiveGroupedGateCountTests.SaveAttempt(coordinator, scenario.Repo, "cohort");
            Assert.Equal(0, attempt.HolderContractVersion);
            var driver = scenario.Driver(coordinator);
            Assert.Equal(1, driver.CountLiveGroupedGateAttempts());
            Assert.Equal(1, driver.CountLiveGroupedGateAttempts(relaunchBlockingOnly: true));
        }
        else
        {
            using var fixture = new ConductorGroupedGateAttemptRelaunchDrainCountTests.DurableHolderFixture(
                scenario.AttemptRoot, "cohort");
            var driver = scenario.Driver(fixture.Coordinator);
            Assert.Equal(1, driver.CountLiveGroupedGateAttempts());
            Assert.Equal(0, driver.CountLiveGroupedGateAttempts(relaunchBlockingOnly: true));
        }
    }

    internal sealed class Scenario : IDisposable
    {
        private readonly AgentOrchestratorKernel _kernel = new();
        private readonly GoalWorktreeCleanupHooks _cleanup;
        private readonly OrchestratorWorkspace _workspace;

        internal string Repo { get; } = CreateReducedAcceptanceCohortRepository();
        internal string AttemptRoot => Path.Combine(_workspace.OrchestratorDirectory, "grouped-gate-attempts");

        internal Scenario()
        {
            try
            {
                _workspace = OrchestratorWorkspace.ForDirectory(Repo);
                _cleanup = CreateIsolatedCleanupContext(Repo).Hooks;
            }
            catch { DeleteDirectory(Repo); throw; }
        }

        internal ConductorDriver Driver(ConductorGroupedGateAttemptCoordinator coordinator)
        {
            var driver = new ConductorDriver(_kernel, _workspace, new SequenceAcceptanceVerifier([]),
                AgentCatalog.Default().Agents, WorkerProfileCatalog.Default(), cleanupHooks: _cleanup);
            driver.EnableOwnedGroupedGateAttempts(coordinator);
            return driver;
        }

        public void Dispose() => DeleteDirectory(Repo);
    }
}
