using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class WorkerBuildInvocationJournalApplier(WorkerBuildInvocationOperations operations)
{
    // Replay and reconciliation share the task lock so a host's final append cannot be
    // missed between reading the journal and deciding the host is gone.
    internal void Apply(WorkerBuildInvocationJournal journal, GoalId goalId, TaskId taskId)
    {
        TaskSpec? task = null;
        Dictionary<string, WorkerBuildInvocation>? stored = null;
        foreach (var path in journal.Files())
        foreach (var (invocation, expected) in journal.Read(path))
        {
            task ??= operations.Load(goalId.Value).GetTask(goalId, taskId);
            stored ??= task.WorkerBuildInvocations.ToDictionary(i => i.Id);
            var dispatch = task.DispatchHistory.SingleOrDefault(d => d.DispatchedAt == invocation.DispatchAt);
            if (dispatch?.WorkerBuildProtocolVersion != 1 ||
                WorkerBuildInvocationOperations.BuildWorkerDispatchId(goalId, taskId, dispatch) != invocation.DispatchId)
                throw new UnauthorizedAccessException($"Worker build journal dispatch binding rejected: {path}");

            if (stored.TryGetValue(invocation.Id, out var current) && current.Version >= invocation.Version)
            {
                VerifyApplied(invocation, current);
                continue;
            }
            stored[invocation.Id] = operations.Store(invocation, expected);
        }
    }

    private static void VerifyApplied(WorkerBuildInvocation earlier, WorkerBuildInvocation current)
    {
        if (earlier.Version == current.Version)
        {
            if (!WorkerBuildInvocationJournal.SameValue(earlier, current))
                throw new InvalidOperationException("Worker build journal disagrees with the stored invocation.");
            return;
        }

        // The store keeps the latest value and its full observation list. Check that
        // older journal records are predecessors, including when the tick has consumed
        // the invocation or recorded host-death recovery beyond the journal's last version.
        earlier.RequireSuccessor(current with { Version = earlier.Version + 1 });
        if (earlier.IsTerminal && earlier.Diagnostic != current.Diagnostic)
            throw new InvalidOperationException("Worker build journal disagrees with the stored terminal diagnostic.");
    }
}
