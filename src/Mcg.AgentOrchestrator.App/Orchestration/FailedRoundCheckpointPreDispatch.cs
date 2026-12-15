using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class FailedRoundCheckpointPreDispatch(
    AgentOrchestratorKernel kernel, string executionDirectory, string integrationBranch, DispatchWorktreeCommitter? committer = null)
{
    private readonly DispatchWorktreeCommitter _committer = committer ?? new();

    internal DeveloperBranchIntegrationResult IntegrateMainBeforeDeveloperDispatch(Goal goal)
    {
        var checkpoint = TryCheckpoint(goal);
        if (checkpoint is CheckpointResult.ScanDeadline deadline)
            return new(DeveloperBranchIntegrationStatus.Failed,
                $"Could not inspect the failed-round checkpoint worktree ({deadline.Failure.Describe()}).", []);

        var integration = ConductorDriver.IntegrateMainBeforeDeveloperDispatch(executionDirectory, goal, integrationBranch);
        if (checkpoint is CheckpointResult.Declined declined &&
            integration.Status == DeveloperBranchIntegrationStatus.Failed &&
            integration.Message.Contains("conductor integration cannot start from a dirty worktree.", StringComparison.Ordinal))
        {
            return integration with
            {
                Message = integration.Message + Environment.NewLine + $"Failed-round checkpoint declined: {declined.Cause.Format()}."
            };
        }
        return integration;
    }

    private CheckpointResult TryCheckpoint(Goal goal)
    {
        var worktree = GoalWorktrees.TryResolve(executionDirectory, goal.Id);
        if (worktree is null || !GoalWorktreeLayout.IsExclusiveGoalWorktree(worktree, goal.Id))
            return new CheckpointResult.Declined(FailedRoundCheckpointDeclineCause.NoReceipt);
        var assigned = goal.Tasks.Where(task => task.RequiredRole == AgentRole.Developer &&
            task.Status == WorkTaskStatus.Assigned).ToArray();
        if (assigned.Length != 1 || assigned[0].DispatchHistory.Count == 0)
            return new CheckpointResult.Declined(FailedRoundCheckpointDeclineCause.NoReceipt);
        var task = assigned[0];
        var dispatch = task.DispatchHistory[^1];
        if (dispatch.FailedRoundCheckpointReceipt is not { } receipt)
            return new CheckpointResult.Declined(FailedRoundCheckpointDeclineCause.NoReceipt);
        if (receipt.DispatchId != BackgroundDispatchRunner.BuildDispatchId(goal.Id, task.Id, dispatch) ||
            !string.Equals(Path.GetFullPath(dispatch.WorkingDirectory), Path.GetFullPath(worktree), PathComparison))
            return new CheckpointResult.Declined(FailedRoundCheckpointDeclineCause.ReceiptForOtherDispatchOrDirectory);
        var inspection = _committer.InspectGoalWorktree(worktree, goal.Id, dispatch.DispatchedAt, forceRefresh: true);
        if (inspection.ScanDeadline is { } deadline)
            return new CheckpointResult.ScanDeadline(deadline);
        if (!inspection.IsAvailable)
            return new CheckpointResult.Declined(FailedRoundCheckpointDeclineCause.DirtyStateHashMismatch);
        if (inspection.Evidence.IsClean)
            return new CheckpointResult.Clean();
        if (receipt.DirtyPaths.Count == 0)
            return new CheckpointResult.Declined(FailedRoundCheckpointDeclineCause.PathListMismatch);
        if (!string.Equals(inspection.Evidence.DirtyStateHash, receipt.DirtyStateHash, StringComparison.Ordinal))
            return new CheckpointResult.Declined(FailedRoundCheckpointDeclineCause.DirtyStateHashMismatch);
        if (!inspection.Evidence.DirtyPaths.SequenceEqual(receipt.DirtyPaths, StringComparer.Ordinal))
            return new CheckpointResult.Declined(FailedRoundCheckpointDeclineCause.PathListMismatch);
        if (receipt.DirtyPaths.Any(path => !IsContainedPath(worktree, path)))
            return new CheckpointResult.Declined(FailedRoundCheckpointDeclineCause.PathOutsideWorktree);

        // git commit includes the entire index. Refuse unrelated staged artifacts even when
        // the status inspection filtered them out of the commit-worthy path list.
        var staged = GitCli.Run(worktree, "diff", "--cached", "--name-only", "-z");
        if (!staged.Succeeded)
            return new CheckpointResult.Declined(FailedRoundCheckpointDeclineCause.IndexSnapshotFailed);
        if (staged.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .Any(path => !receipt.DirtyPaths.Contains(path, StringComparer.Ordinal)))
            return new CheckpointResult.Declined(FailedRoundCheckpointDeclineCause.UnrelatedStagedPath);
        var index = GitCli.Run(worktree, "write-tree");
        if (!index.Succeeded)
        {
            RecordFailure(index.Error);
            return new CheckpointResult.Declined(FailedRoundCheckpointDeclineCause.IndexSnapshotFailed);
        }
        var message = OrchestratorCommitMessage.ForWorker(goal, task, receipt.DispatchId,
            $"preserved uncommitted edits from failed dispatch {receipt.DispatchId}", receipt.DirtyPaths);
        var result = _committer.TryCommitWorktreeEdits(worktree, message, receipt.DirtyPaths);
        if (!result.Succeeded)
        {
            // Restore staged/unstaged attribution as well as preserving file contents.
            var restored = GitCli.Run(worktree, "read-tree", index.Output.Trim());
            RecordFailure(result.Diagnostic + (restored.Succeeded ? "" : " Index restore failed: " + restored.Error));
            return new CheckpointResult.Declined(FailedRoundCheckpointDeclineCause.CommitFailed);
        }
        var head = GitCli.Run(worktree, "rev-parse", "--verify", "HEAD^{commit}");
        if (!head.Succeeded || string.IsNullOrWhiteSpace(head.Output))
            throw new InvalidOperationException("Checkpoint committed, but its resulting HEAD could not be recorded.");
        kernel.RecordFailedRoundCheckpointDecision(goal.Id, task.Id, dispatch.DispatchedAt,
            new(receipt.DispatchId, FailedRoundCheckpointOutcome.Committed, head.Output.Trim(), null));
        return new CheckpointResult.Committed();

        void RecordFailure(string diagnostic) => kernel.RecordFailedRoundCheckpointDecision(
            goal.Id, task.Id, dispatch.DispatchedAt,
            new(receipt.DispatchId, FailedRoundCheckpointOutcome.CommitFailed, null, diagnostic));
    }

    private static StringComparison PathComparison => OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static bool IsContainedPath(string worktree, string path)
    {
        if (string.IsNullOrWhiteSpace(path) || Path.IsPathRooted(path) || path.Contains(':') ||
            path.Split('/', '\\').Any(segment => segment == ".."))
            return false;
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(worktree)) + Path.DirectorySeparatorChar;
        return Path.GetFullPath(Path.Combine(worktree, path)).StartsWith(root, PathComparison);
    }

    private abstract record CheckpointResult
    {
        internal sealed record Clean : CheckpointResult;
        internal sealed record Committed : CheckpointResult;
        internal sealed record Declined(FailedRoundCheckpointDeclineCause Cause) : CheckpointResult;
        internal sealed record ScanDeadline(WorktreeScanDeadlineFailure Failure) : CheckpointResult;
    }
}
