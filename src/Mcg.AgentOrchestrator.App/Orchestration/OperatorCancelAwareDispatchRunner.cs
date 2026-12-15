using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

public static class OperatorCancelAwareDispatchRunner
{
    public static BackgroundDispatchRunner ForWorkspace(OrchestratorWorkspace workspace) =>
        ForWorkspace(workspace, null);

    internal static BackgroundDispatchRunner ForWorkspace(OrchestratorWorkspace workspace,
        ICompletionBuildEvidenceOperation? completionBuildEvidence, ConductorAutonomyPolicy? conductorPolicy = null,
        IDispatchLaunchGate? launchGate = null) =>
        new(completionBuildEvidence: completionBuildEvidence ?? new CompletionBuildEvidenceCoordinator(
            workspace.SqliteStatePath, workspace.ExecutionDirectory), launchGate: launchGate)
        {
            RetryCorrectionConditionOracle = SourceSizeRatchetObligationOracle.Evaluate,
            WorkerBuildInvocations = WorkerBuildInvocationOperations.ForWorkspace(
                workspace, OrchestratorHome.ResolveForLaunch(workspace.ExecutionDirectory), conductorPolicy: conductorPolicy),
            ExecutionThrottlingOptOut = () => DispatchJobExecutionQos.IsEnabled(workspace.SqliteStatePath),
            NodeDependencyInstall = WorkerNodeDependencyInstallSource.For(workspace.ProjectHomeDirectoryOrNull),
            DeclaredToolHomes = () => AcceptanceGateEngineSettings.Load(
                workspace.RootDirectory, workspace.ProjectHomeDirectoryOrNull).DeclaredToolHomes,
            OperatorIntents = SqliteOperatorIntentStore.ForDirectories(
                workspace.OrchestratorDirectory, workspace.LogDirectory)
        };
}
