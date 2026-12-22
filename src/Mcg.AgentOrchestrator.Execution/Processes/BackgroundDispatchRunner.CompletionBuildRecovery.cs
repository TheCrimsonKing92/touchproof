using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.Infrastructure;

public sealed partial class BackgroundDispatchRunner
{
    // Lifecycle-only result: never feed historical WorkerProcess into ApplyRefreshOutcome.
    public CompletionBuildEvidenceOperation ReconcileCompletionBuildEvidence(
        AgentOrchestratorKernel kernel, GoalId goalId, TaskId taskId, CompletionBuildEvidenceTarget target) =>
        RequireCompletionBuildCoordinator().ReconcileAttached(kernel, goalId, taskId, target);

    public CompletionBuildEvidenceOperation CancelCompletionBuildEvidence(
        AgentOrchestratorKernel kernel, GoalId goalId, TaskId taskId, CompletionBuildEvidenceTarget target) =>
        RequireCompletionBuildCoordinator().CancelAttached(kernel, goalId, taskId, target);

    private ICompletionBuildEvidenceOperation RequireCompletionBuildCoordinator() =>
        _completionBuildEvidence ?? throw new InvalidOperationException("Completion build operation recovery requires its owning coordinator.");

    public static bool HasCurrentCompletionBuildWorker(TaskSpec task) =>
        CompletionBuildDispatchReconciliationPolicy.HasCurrentWorker(task);

    internal int SweepExitedProcesses(AgentOrchestratorKernel kernel, GoalId? onlyGoalId,
        SweepReceiptDigestMetrics receiptDigests)
    {
        var reconciled = 0;
        var processInspection = new ProcessInspectionSnapshotScope(_processCommandLineSnapshotFactory);
        foreach (var goal in kernel.Goals.Where(goal => onlyGoalId is null || goal.Id == onlyGoalId))
        {
            foreach (var task in goal.Tasks)
            {
                var process = task.LastProcess;
                if (!DispatchExitSweepEligibility.IsEligibleForExitSweep(task, process))
                {
                    continue;
                }
                if (ShouldDeferProcessReconciliationForOperatorCancelIntent(goal.Id, task))
                    continue;

                // Building the outcome can record completion build evidence on the live task.
                var previousStatus = task.Status;
                var previousProcess = SnapshotProcess(process);
                var previousVerificationCount = task.VerificationHistoryCount;
                var previousBuild = SnapshotCompletionBuild(task.CompletionBuildEvidence);
                var recoveryDecision = _recoveryPolicy.Evaluate(process, _recoveryService.AnyTrackedProcessStillRunning(process));
                if (!_recoveryService.TryCompleteFromExitFile(
                        process,
                        recoveryDecision,
                        heartbeat => RecordProviderSessionFromHeartbeat(
                            kernel,
                            goal.Id,
                            task.Id,
                            kernel.GetTask(goal.Id, task.Id),
                            heartbeat),
                        out var verdict))
                {
                    continue;
                }
                var outcome = verdict.Kind == DispatchProcessVerdictKind.CompletedFromExitFile
                    ? TryBuildPlannerSampleHold(task, process) ?? _completedProcessOutcomeBuilder.Build(
                        kernel,
                        goal.Id,
                        task.Id,
                        process,
                        verdict.ExitCode!.Value,
                        verdict.Diagnostic,
                        verdict.RecoveryDecision,
                        sweepReceiptDigests: receiptDigests)
                    : new DispatchRefreshOutcome(process, null, RecoveryDecision: verdict.RecoveryDecision);
                outcome = DispatchExitSweepEligibility.FenceAutoRequeue(task, outcome);
                ApplyRefreshOutcomeAndWriteDiagnostics(kernel, goal.Id, task.Id, outcome, processInspection.Get);
                var appliedTask = kernel.GetTask(goal.Id, task.Id);
                var taskChanged = previousStatus != appliedTask.Status ||
                    !SameProcessValues(previousProcess, appliedTask.LastProcess) ||
                    previousVerificationCount != appliedTask.VerificationHistoryCount ||
                    !SameCompletionBuildValues(previousBuild, appliedTask.CompletionBuildEvidence);
                if (taskChanged || outcome.RecoveryDecision is { Action: not DispatchRecoveryAction.Hold })
                {
                    reconciled++;
                }
            }
        }
        return reconciled;
    }

    private static TaskProcessRecord SnapshotProcess(TaskProcessRecord process) => process with
    {
        OwnedProcessIds = process.OwnedProcessIds?.ToArray(),
        NonBlockingProcessIds = process.NonBlockingProcessIds?.ToArray()
    };

    private static CompletionBuildEvidenceOperation? SnapshotCompletionBuild(CompletionBuildEvidenceOperation? build) =>
        build is null ? null : build with
        {
            Projects = build.Projects.ToArray(),
            BuildTargets = build.BuildTargets?.ToArray(),
            WorkerProcess = SnapshotProcess(build.WorkerProcess)
        };

    private static bool SameProcessValues(TaskProcessRecord previous, TaskProcessRecord? current) =>
        current is not null &&
        (previous with
        {
            OwnedProcessIds = current.OwnedProcessIds,
            NonBlockingProcessIds = current.NonBlockingProcessIds
        }) == current &&
        SameSequenceValues(previous.OwnedProcessIds, current.OwnedProcessIds) &&
        SameSequenceValues(previous.NonBlockingProcessIds, current.NonBlockingProcessIds);

    private static bool SameCompletionBuildValues(CompletionBuildEvidenceOperation? previous, CompletionBuildEvidenceOperation? current) =>
        previous is null || current is null ? previous == current :
        (previous with
        {
            Projects = current.Projects,
            BuildTargets = current.BuildTargets,
            WorkerProcess = current.WorkerProcess
        }) == current &&
        previous.Projects.SequenceEqual(current.Projects) &&
        SameSequenceValues(previous.BuildTargets, current.BuildTargets) &&
        SameProcessValues(previous.WorkerProcess, current.WorkerProcess);

    private static bool SameSequenceValues<T>(IReadOnlyList<T>? previous, IReadOnlyList<T>? current) =>
        previous is null ? current is null : current is not null && previous.SequenceEqual(current);
}
