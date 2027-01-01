using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class FailedRoundCheckpointPreDispatch(
    AgentOrchestratorKernel kernel, string executionDirectory, string integrationBranch, DispatchWorktreeCommitter? committer = null)
{
    private readonly DispatchWorktreeCommitter _committer = committer ?? new();

    internal DeveloperBranchIntegrationResult IntegrateMainBeforeDeveloperDispatch(Goal goal) =>
        IntegrateAfterCheckpoint(goal, AgentRole.Developer,
            () => ConductorDriver.IntegrateMainBeforeDeveloperDispatch(executionDirectory, goal, integrationBranch));

    internal DeveloperBranchIntegrationResult IntegrateMainBeforeReadOnlyDispatch(Goal goal, AgentRole role) =>
        IntegrateAfterCheckpoint(goal, role,
            () => ConductorDriver.IntegrateMainBeforeReadOnlyDispatch(executionDirectory, goal, role, integrationBranch));

    private DeveloperBranchIntegrationResult IntegrateAfterCheckpoint(
        Goal goal, AgentRole role, Func<DeveloperBranchIntegrationResult> integrate)
    {
        var checkpoint = TryCheckpoint(goal, role);
        if (checkpoint is CheckpointResult.ScanDeadline deadline)
            return new(DeveloperBranchIntegrationStatus.Failed,
                $"Could not inspect the failed-round checkpoint worktree ({deadline.Failure.Describe()}).", []);

        var integration = integrate();
        if (checkpoint is CheckpointResult.Declined declined &&
            integration.FailureCause is DeveloperBranchIntegrationFailureCause.DirtyWorktree
                or DeveloperBranchIntegrationFailureCause.WorktreeStatusUnavailable)
        {
            return integration with
            {
                Message = integration.Message + Environment.NewLine + $"Failed-round checkpoint declined: {declined.Cause.Format()}."
            };
        }
        return integration;
    }

    internal CheckpointResult CheckpointDeveloperClose(Goal goal, TaskSpec task)
    {
        if (task.RequiredRole != AgentRole.Developer || task.DispatchHistory.LastOrDefault()?.FailedRoundCheckpointReceipt is null)
            return new CheckpointResult.Declined(FailedRoundCheckpointDeclineCause.NoReceipt);

        var worktree = GoalWorktrees.TryResolve(executionDirectory, goal.Id);
        if (worktree is null || !GoalWorktreeLayout.IsExclusiveGoalWorktree(worktree, goal.Id))
            return new CheckpointResult.Declined(FailedRoundCheckpointDeclineCause.NoReceipt);

        return ValidateReceipt(goal, task, worktree) switch
        {
            CheckpointResult.Valid => CommitCheckpoint(goal, task, worktree),
            CheckpointResult.ScanDeadline => new CheckpointResult.Declined(FailedRoundCheckpointDeclineCause.WorktreeScanDeadline),
            var result => result
        };
    }

    private CheckpointResult TryCheckpoint(Goal goal, AgentRole role)
    {
        var worktree = GoalWorktrees.TryResolve(executionDirectory, goal.Id);
        if (worktree is null || !GoalWorktreeLayout.IsExclusiveGoalWorktree(worktree, goal.Id))
            return new CheckpointResult.Declined(FailedRoundCheckpointDeclineCause.NoReceipt);
        var developers = goal.Tasks.Where(task => task.RequiredRole == AgentRole.Developer);
        if (role == AgentRole.Developer)
        {
            var assigned = developers.Where(task => task.Status == WorkTaskStatus.Assigned).ToArray();
            if (assigned.Length != 1)
                return new CheckpointResult.Declined(FailedRoundCheckpointDeclineCause.NoReceipt);
            developers = assigned;
        }

        TaskSpec? match = null;
        CheckpointResult refusal = new CheckpointResult.Declined(FailedRoundCheckpointDeclineCause.NoReceipt);
        foreach (var candidate in developers)
        {
            if (candidate.DispatchHistory.Count == 0 ||
                candidate.DispatchHistory[^1].FailedRoundCheckpointReceipt is null)
                continue;
            var validation = ValidateReceipt(goal, candidate, worktree);
            if (validation is CheckpointResult.Declined)
            {
                refusal = validation;
                continue;
            }
            if (validation is not CheckpointResult.Valid)
                return validation;
            if (match is not null)
                return new CheckpointResult.Declined(FailedRoundCheckpointDeclineCause.NoReceipt);
            match = candidate;
        }
        return match is null ? refusal : CommitCheckpoint(goal, match, worktree);
    }

    private CheckpointResult ValidateReceipt(Goal goal, TaskSpec task, string worktree)
    {
        var dispatch = task.DispatchHistory[^1];
        var receipt = dispatch.FailedRoundCheckpointReceipt!;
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

        return new CheckpointResult.Valid();
    }

    private CheckpointResult CommitCheckpoint(Goal goal, TaskSpec task, string worktree)
    {
        var dispatch = task.DispatchHistory[^1];
        var receipt = dispatch.FailedRoundCheckpointReceipt!;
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

    internal abstract record CheckpointResult
    {
        internal sealed record Valid : CheckpointResult;
        internal sealed record Clean : CheckpointResult;
        internal sealed record Committed : CheckpointResult;
        internal sealed record Declined(FailedRoundCheckpointDeclineCause Cause) : CheckpointResult;
        internal sealed record ScanDeadline(WorktreeScanDeadlineFailure Failure) : CheckpointResult;
    }
}
