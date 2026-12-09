using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: fixture worktree, fake process lifecycle, and flow-scoped scan deadline.
public sealed class LiveWorkerScanDeadlineTests : WorkerDispatchTestSupport
{
    [Xunit.Fact]
    public void ProgressStallWithExpiredScanKeepsLiveWorker()
    {
        var root = CreateSeededDispatchRepository();
        try
        {
            var now = DateTimeOffset.Parse("2026-06-12T12:00:00Z");
            var kernel = new AgentOrchestratorKernel(new TestClock(now));
            var goal = kernel.CreateGoal("Keep a live worker when worktree progress is unknown");
            kernel.ActivateGoal(goal.Id, AgentCatalog.Default().Agents);
            var task = goal.Tasks.First(task => task.RequiredRole == AgentRole.Developer);
            var worktree = GoalWorktrees.Ensure(root, goal.Id);
            var started = now.AddMinutes(-40);
            kernel.RecordTaskDispatch(goal.Id, task.Id, new TaskDispatchRecord("claude-cli", "claude prompt", worktree, started));
            var process = new TaskProcessRecord(999999, "claude prompt", worktree,
                Path.Combine(root, "out.log"), Path.Combine(root, "err.log"), Path.Combine(root, "worker.exit.txt"),
                started, null, null);
            kernel.RecordTaskProcessStarted(goal.Id, task.Id, process);
            var lastProgress = now.AddMinutes(-31);
            WriteHeartbeat(process, lastProgress, lastProgress, "running", 12, 0, childPid: 4242);
            var killRequested = false;
            var runner = new BackgroundDispatchRunner(new TestClock(now),
                isStillRunning: _ => !killRequested,
                tryKillOwnedProcess: _ => killRequested = true,
                progressStallTimeout: TimeSpan.FromMinutes(10));
            var metrics = new SweepReceiptDigestMetrics(TimeProvider.System);
            using var deadline = WorktreeScanDeadline.UseFactory((path, site) =>
                path == worktree && site == "DispatchWorktreeCommitter.InspectGoalWorktreeCore"
                    ? WorktreeChangeSetScannerDeadlineTests.DeadlineAfter(0) : null);

            metrics.CollectRefresh(() => runner.RefreshLatestProcess(kernel, goal.Id, task.Id));

            Assert.False(killRequested);
            Assert.False(File.Exists(process.ExitCodePath));
            Assert.Null(task.LastVerification);
            Assert.Equal(WorkTaskStatus.Running, task.Status);
            Assert.Equal(0, metrics.Attempts);
            var deadlineEvent = Assert.Single(metrics.Deadlines);
            Assert.Equal(goal.Id, deadlineEvent.Goal);
            Assert.Equal(task.Id, deadlineEvent.Task);
            Assert.Equal(worktree, deadlineEvent.Worktree);
            Assert.Equal(new WorktreeScanDeadlineFailure(0, 60_000), deadlineEvent.Failure);
        }
        finally
        {
            SharedTestSupport.RemoveTempDirectory(root);
        }
    }
}
