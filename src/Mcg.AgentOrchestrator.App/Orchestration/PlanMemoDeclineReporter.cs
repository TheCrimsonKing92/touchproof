using System.Diagnostics.CodeAnalysis;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class PlanMemoDeclineReporter
{
    internal static bool TryInspect(string worktree, HashSet<string> changedPaths, Func<string, string?> environment,
        [NotNullWhen(true)] out PlanMemoWorktreeInspector.Inspection? inspection, out WorktreeScanDeadlineFailure? deadline)
    {
        if (PlanMemoWorktreeInspector.TryInspect(worktree, changedPaths, environment, out inspection, out var reason, out deadline))
            return true;

        GitLaunchWindowCensus.NotifyPlanMemoDecline(reason);
        return false;
    }
}
