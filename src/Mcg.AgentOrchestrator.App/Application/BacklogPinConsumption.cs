using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Application;

internal static class BacklogPinConsumption
{
    internal static async Task ConsumeForNewLinkAsync(
        OrchestratorWorkspace workspace, string goalId, string itemId, CancellationToken cancellationToken = default)
    {
        var store = new BacklogStore(workspace.BacklogStorePath);
        await store.ReleasePinAsync(itemId, goalId, cancellationToken).ConfigureAwait(false);
    }
}
