using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

internal sealed class GroupedGateScenarioSupport : AcceptanceCohortWorkflowTests
{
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
