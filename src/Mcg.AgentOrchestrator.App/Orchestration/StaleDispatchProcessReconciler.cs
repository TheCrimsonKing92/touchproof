using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using System.Diagnostics;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class StaleDispatchProcessReconciler
{
    internal static readonly IReadOnlySet<WorkTaskStatus> AssignedOnly =
        new HashSet<WorkTaskStatus> { WorkTaskStatus.Assigned };

    internal static int Reconcile(AgentOrchestratorKernel kernel, OrchestratorWorkspace? workspace = null) =>
        Reconcile(kernel, workspace is null
            ? new BackgroundDispatchRunner { RetryCorrectionConditionOracle = SourceSizeRatchetObligationOracle.Evaluate }
            : OperatorCancelAwareDispatchRunner.ForWorkspace(workspace));

    internal static int Reconcile(
        AgentOrchestratorKernel kernel,
        BackgroundDispatchRunner runner)
    {
        ArgumentNullException.ThrowIfNull(kernel);
        ArgumentNullException.ThrowIfNull(runner);
        return kernel.Goals.Sum(goal => Reconcile(kernel, runner, goal, AssignedOnly));
    }

    internal static int Reconcile(
        AgentOrchestratorKernel kernel,
        BackgroundDispatchRunner runner,
        Goal goal,
        IReadOnlySet<WorkTaskStatus> eligibleStatuses,
        Func<int, bool>? isProcessRunning = null,
        Func<int, SpawnProcessIdentity?>? readProcessIdentity = null)
    {
        ArgumentNullException.ThrowIfNull(kernel);
        ArgumentNullException.ThrowIfNull(runner);
        ArgumentNullException.ThrowIfNull(goal);
        ArgumentNullException.ThrowIfNull(eligibleStatuses);
        return goal.Tasks.ToArray().Count(task => TryReconcileTask(
            kernel, runner, goal, task, eligibleStatuses, isProcessRunning, readProcessIdentity));
    }

    internal static bool TryReconcileTask(
        AgentOrchestratorKernel kernel,
        BackgroundDispatchRunner runner,
        Goal goal,
        TaskSpec task,
        IReadOnlySet<WorkTaskStatus> eligibleStatuses,
        Func<int, bool>? isProcessRunning = null,
        Func<int, SpawnProcessIdentity?>? readProcessIdentity = null)
    {
        isProcessRunning ??= IsProcessRunning;
        readProcessIdentity ??= DispatchProcessIdentityEvidence.ReadCurrent;
        if (!eligibleStatuses.Contains(task.Status) ||
            task.LastProcess is not { IsRunning: true } process ||
            !File.Exists(process.ExitCodePath) ||
            (DispatchExitArtifacts.TryRead(process.ExitCodePath, out var exitArtifact) &&
             exitArtifact.Origin == DispatchExitArtifactOrigin.Synthetic))
        {
            return false;
        }

        if (HasLiveOrUnknownTrackedProcess(process, isProcessRunning, readProcessIdentity))
        {
            return false;
        }

        var outcome = runner.ReconcileLatestProcess(kernel, goal.Id, task.Id);
        if (outcome.ProcessRecord.IsRunning)
        {
            return false;
        }

        runner.ApplyRefreshOutcomeAndWriteDiagnostics(kernel, goal.Id, task.Id, outcome);
        var refreshedTask = kernel.GetTask(goal.Id, task.Id);
        if (refreshedTask.LastProcess is not { IsRunning: false } completed ||
            !DispatchProcessCompletionState.HasAlreadyBeenApplied(refreshedTask, completed))
        {
            return false;
        }

        kernel.RecordTaskNote(
            goal.Id,
            task.Id,
            $"Reconciled completed dispatch before preparing another dispatch; pid {process.ProcessId} exited with {completed.ExitCode}.");
        return true;
    }

    internal static bool HasLiveOrUnknownTrackedProcess(
        TaskProcessRecord process,
        Func<int, bool> isProcessRunning,
        Func<int, SpawnProcessIdentity?> readProcessIdentity)
    {
        var heartbeat = ProcessLogReader.ReadHeartbeat(process);
        if (!heartbeat.IsAvailable)
        {
            return false;
        }

        var candidates = process.CompletionTrackedProcessIds
            .Concat(heartbeat.OwnedProcessIds)
            .Concat(heartbeat.ChildProcessId is > 0 ? [heartbeat.ChildProcessId.Value] : [])
            .Concat(heartbeat.ProcessId > 0 ? [heartbeat.ProcessId] : []);
        return candidates
            .Where(processId => processId > 0)
            .Distinct()
            .Where(isProcessRunning)
            .Any(processId => DispatchProcessIdentityEvidence.ClassifyRecordedOwner(
                processId,
                heartbeat.OwnedProcessIdentities,
                readProcessIdentity) != SpawnTrackedProcessStatus.DeadOrRecycled);
    }

    private static bool IsProcessRunning(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return !process.HasExited;
        }
        catch
        {
            return false;
        }
    }
}
