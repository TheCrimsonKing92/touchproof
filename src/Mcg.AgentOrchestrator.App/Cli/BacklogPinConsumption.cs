using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Cli;

internal static class BacklogPinConsumption
{
    internal static void ConsumeForNewLink(OrchestratorWorkspace workspace, Goal goal, string itemId)
    {
        if (!string.Equals(goal.SourceBacklogItemId, itemId, StringComparison.Ordinal) ||
            !File.Exists(workspace.BacklogStorePath))
            return;

        var store = new BacklogStore(workspace.BacklogStorePath);
        store.ReleasePinAsync(itemId, goal.Id.Value).GetAwaiter().GetResult();
    }
}
