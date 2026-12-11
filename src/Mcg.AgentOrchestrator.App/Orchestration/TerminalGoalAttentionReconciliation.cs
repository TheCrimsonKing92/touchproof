using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class TerminalGoalAttentionReconciliation
{
    internal const string EventKind = "terminal-goal-attention-reconciled";

    internal static int Run(
        ITransactionalOrchestratorStateRepository repository,
        string orchestratorDirectory,
        ConductEventLogWriter events)
    {
        var resolved = 0;
        if (File.Exists(Path.Combine(orchestratorDirectory, "collaboration-items.db")))
        {
            var goals = repository.ListTerminalAttentionGoalStatusesAsync().GetAwaiter().GetResult();
            resolved = CollaborationItemStore.ForDirectory(orchestratorDirectory)
                .ResolveOpenForTerminalGoalsAsync(goals).GetAwaiter().GetResult();
        }

        if (!events.AppendRequired(EventKind, goalId: null, detail: $"resolved={resolved}"))
            throw new IOException("Could not record terminal goal attention reconciliation.");
        return resolved;
    }
}
