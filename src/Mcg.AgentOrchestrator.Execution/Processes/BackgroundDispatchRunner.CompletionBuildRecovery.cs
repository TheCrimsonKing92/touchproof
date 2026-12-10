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
                if (outcome.RecoveryDecision?.Action != DispatchRecoveryAction.Hold)
                {
                    reconciled++;
                }
            }
        }
        return reconciled;
    }
}
