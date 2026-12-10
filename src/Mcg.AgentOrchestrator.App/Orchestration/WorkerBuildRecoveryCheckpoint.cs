using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal abstract record WorkerBuildRecoveryCheckpoint
{
    private WorkerBuildRecoveryCheckpoint() { }

    internal enum FailureKind { InspectionUnavailable, CommitFailed, DirtyAfterCommit }

    internal sealed record Ready(string Head, bool Committed) : WorkerBuildRecoveryCheckpoint;
    internal sealed record ScanExpired(WorktreeScanDeadlineFailure Deadline) : WorkerBuildRecoveryCheckpoint;
    internal sealed record Failed(FailureKind Kind, string Diagnostic) : WorkerBuildRecoveryCheckpoint;

    internal static WorkerBuildRecoveryCheckpoint Prepare(
        string worktreePath, GoalId goalId, DateTimeOffset dispatchedAt, string subject)
    {
        var committer = new DispatchWorktreeCommitter();
        var inspection = committer.InspectGoalWorktree(worktreePath, goalId, dispatchedAt, forceRefresh: true);
        if (inspection.ScanDeadline is { } inspectionDeadline)
            return new ScanExpired(inspectionDeadline);
        if (!inspection.IsAvailable)
            return InspectionUnavailable();
        if (inspection.Evidence.IsClean)
            return new Ready(inspection.Evidence.Head, Committed: false);

        var commit = committer.TryCommitWorktreeEdits(worktreePath, subject, inspection.Evidence.DirtyPaths);
        if (!commit.Succeeded)
            return new Failed(FailureKind.CommitFailed, $"checkpoint commit failed: {commit.Diagnostic}");

        var after = committer.InspectGoalWorktree(worktreePath, goalId, dispatchedAt, forceRefresh: true);
        if (after.ScanDeadline is { } afterDeadline)
            return new ScanExpired(afterDeadline);
        if (!after.IsAvailable)
            return InspectionUnavailable();
        if (!after.Evidence.IsClean)
            return new Failed(FailureKind.DirtyAfterCommit, "checkpoint commit failed: worktree remained dirty after commit.");
        return new Ready(after.Evidence.Head, Committed: true);
    }

    private static Failed InspectionUnavailable() =>
        new(FailureKind.InspectionUnavailable, "checkpoint commit failed: goal worktree inspection unavailable.");
}
