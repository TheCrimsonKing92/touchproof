using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Cli;

internal static class CliWorkerDispatchRunnerFactory
{
    internal static BackgroundDispatchRunner Create(OrchestratorWorkspace workspace, IDispatchLaunchGate launchGate) =>
        new(launchGate: launchGate)
        {
            NodeDependencyInstall = WorkerNodeDependencyInstallSource.For(workspace.ProjectHomeDirectoryOrNull),
            DeclaredToolHomes = () => AcceptanceGateEngineSettings.Load(
                workspace.RootDirectory, workspace.ProjectHomeDirectoryOrNull).DeclaredToolHomes
        };
}
