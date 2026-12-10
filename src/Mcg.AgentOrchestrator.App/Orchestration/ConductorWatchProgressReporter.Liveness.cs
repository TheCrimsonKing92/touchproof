using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed partial class ConductorWatchProgressReporter
{
    private static bool IsProcessAlive(int processId) =>
        ProcessLivenessProbe.Probe(processId) switch
        {
            ProcessLiveness.Live => true,
            ProcessLiveness.Exited => false,
            ProcessLiveness.Unknown => true, // The recorded identity filter still runs.
            _ => throw new InvalidOperationException("Unexpected process liveness result.")
        };
}
