namespace Mcg.AgentOrchestrator.App.Orchestration;

internal enum FailedRoundCheckpointDeclineCause
{
    NoReceipt,
    ReceiptForOtherDispatchOrDirectory,
    DirtyStateHashMismatch,
    PathListMismatch,
    PathOutsideWorktree,
    UnrelatedStagedPath,
    IndexSnapshotFailed,
    CommitFailed,
    WorktreeScanDeadline
}

internal static class FailedRoundCheckpointDeclineCauseNames
{
    internal static string Format(this FailedRoundCheckpointDeclineCause cause) => cause switch
    {
        FailedRoundCheckpointDeclineCause.NoReceipt => "no-receipt",
        FailedRoundCheckpointDeclineCause.ReceiptForOtherDispatchOrDirectory => "receipt-for-other-dispatch-or-directory",
        FailedRoundCheckpointDeclineCause.DirtyStateHashMismatch => "dirty-state-hash-mismatch",
        FailedRoundCheckpointDeclineCause.PathListMismatch => "path-list-mismatch",
        FailedRoundCheckpointDeclineCause.PathOutsideWorktree => "path-outside-worktree",
        FailedRoundCheckpointDeclineCause.UnrelatedStagedPath => "unrelated-staged-path",
        FailedRoundCheckpointDeclineCause.IndexSnapshotFailed => "index-snapshot-failed",
        FailedRoundCheckpointDeclineCause.CommitFailed => "commit-failed",
        FailedRoundCheckpointDeclineCause.WorktreeScanDeadline => "worktree-scan-deadline",
        _ => throw new ArgumentOutOfRangeException(nameof(cause), cause, null)
    };
}
