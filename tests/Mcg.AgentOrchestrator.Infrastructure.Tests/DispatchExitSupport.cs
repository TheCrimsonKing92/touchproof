using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using static ConductorDriverSharedHelpers;

internal static class DispatchExitSupport
{
    internal static (AgentOrchestratorKernel Kernel, Goal Goal, TaskSpec Task, TaskProcessRecord Process) SeedExitedRound(
        WorkTaskStatus status,
        string? root = null)
    {
        root ??= Path.Combine(Path.GetTempPath(), $"mcg-exit-sweep-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var (kernel, goal) = SimpleGoal("Apply an exited round whose task is already terminal");
        var task = goal.Tasks.First();
        var startedAt = DateTimeOffset.Parse("2026-09-05T15:05:00Z");
        kernel.RecordTaskDispatch(goal.Id, task.Id, new TaskDispatchRecord("developer", "worker.exe", root, startedAt));
        var stdout = Path.Combine(root, "worker.out.log");
        var stderr = Path.Combine(root, "worker.err.log");
        var exit = Path.Combine(root, "worker.exit.txt");
        File.WriteAllText(stdout, "no WORKER_RESULT block was emitted");
        File.WriteAllText(stderr, string.Empty);
        File.WriteAllText(exit, "1");
        var process = new TaskProcessRecord(
            4242,
            "worker.exe",
            root,
            stdout,
            stderr,
            exit,
            startedAt,
            null,
            null,
            OwnedProcessIds: [4242]);
        kernel.RecordTaskProcessStarted(goal.Id, task.Id, process);
        kernel.ReportTaskProgress(goal.Id, task.Id, status, $"round terminalized as {status} before its exit was applied");
        return (kernel, goal, kernel.GetTask(goal.Id, task.Id), process);
    }
}
