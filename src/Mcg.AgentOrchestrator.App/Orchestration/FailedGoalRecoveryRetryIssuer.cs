using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class FailedGoalRecoveryRetryIssuer(
    Action<GoalId> ResetUnchangedCandidateHold,
    Action<Goal, GoalLifecycleState, string> RecordEscalation,
    Func<string, string, ConductorAutonomyPolicy, ConductorAdvanceOutcome, ConductorAdvanceResult> MakeResult,
    AgentOrchestratorKernel? recordingKernel)
{
    internal ConductorAdvanceResult? CheckApplication(Goal goal, string goalPrefix, ConductorAutonomyPolicy policy,
        GoalLifecycleState state, FailedGoalRecoveryDecision decision, TaskId targetTaskId,
        (bool Applied, string? Conflict) application)
    {
        if (!application.Applied && application.Conflict is null) return MakeResult(goal.Id.Value, goalPrefix, policy, FindingRoundBatchCoordinator.ClosedHold(state, decision.Identity));
        if (application.Conflict is { } conflictMessage)
        {
            if (conflictMessage.StartsWith("unchanged-candidate-recovery-retry-not-issued:", StringComparison.Ordinal) &&
                goal.FindTask(targetTaskId) is { RequiredRole: AgentRole.Developer,
                    LastVerification: { AssignedScopeComplete: false, CandidateIdentity: { } candidate } verdict })
            {
                var hold = new UnchangedCandidateHoldReason(AgentRole.Developer, targetTaskId, verdict.CompletedAt,
                    "revision-requested", candidate);
                return EscalateRecoveryRetry(goal, goalPrefix, policy, state, UnchangedCandidateFacts.From(goal.Id, hold), conflictMessage);
            }
        }
        if (application.Applied && application.Conflict is null &&
            UnchangedCandidateRule.IsRecoveryRetry(goal.Id, targetTaskId, decision) &&
            goal.FindTask(targetTaskId) is { RequiredRole: AgentRole.Developer } task &&
            task.VerificationHistory.LastOrDefault() is { AssignedScopeComplete: false, CandidateIdentity: { } identity } prior)
        {
            var attempt = decision.Identity.AttemptIdentity;
            var matchesVerification = attempt == $"verification:{prior.CompletedAt.UtcTicks}:{prior.ChildProcessId?.ToString() ?? "none"}";
            var matchesProcess = prior.DispatchStartedAt is { } start && prior.ChildProcessId is { } pid &&
                attempt == $"process:{pid}:{start.UtcTicks}";
            if (recordingKernel is null || !(matchesVerification || matchesProcess))
            {
                var hold = new UnchangedCandidateHoldReason(task.RequiredRole, task.Id, prior.CompletedAt,
                    "revision-requested", identity);
                return EscalateRecoveryRetry(goal, goalPrefix, policy, state,
                    UnchangedCandidateFacts.From(goal.Id, hold),
                    recordingKernel is null ? "decision-record-unavailable" : "attempt-mismatch");
            }
            var receipt = UnchangedCandidateRule.RecoveryReceipt(task, prior);
            recordingKernel.RecordGoalPolicyDecision(goal.Id, receipt.Reason,
                new ConductorTickOutcomePayload("Executed", state.ToString(), null, receipt));
        }
        return null;
    }

    internal ConductorAdvanceResult? CheckTarget(Goal refreshedGoal, string goalPrefix, ConductorAutonomyPolicy policy,
        TaskId targetTaskId, FailedGoalRecoveryDecision decision, Func<Goal, GoalLifecycleFacts> GetFacts)
    {
        var refreshedTarget = refreshedGoal.Tasks.FirstOrDefault(task => task.Id == targetTaskId);
        if (refreshedTarget is null || refreshedTarget.Status is not (WorkTaskStatus.Assigned or WorkTaskStatus.Pending) ||
            refreshedGoal.Tasks.Any(task => task.LastProcess is { IsRunning: true }))
        {
            var targetChangedReason = $"{decision.Reason} Dispatch start was re-observed and held because the target attempt changed after retry application (stale-recovery-facts).";
            return MakeResult(refreshedGoal.Id.Value, goalPrefix, policy,
                new ConductorAdvanceOutcome.Held(
                    GoalLifecycle.ResolveState(refreshedGoal, GetFacts(refreshedGoal)),
                    targetChangedReason)
                { Decision = FailedGoalRecoveryDecisionRecords.StaleRecoveryFacts(decision.Identity, targetChangedReason) });
        }
        return null;
    }

    internal ConductorAdvanceResult? CheckAdmission(Goal goal, string goalPrefix, ConductorAutonomyPolicy policy,
        GoalLifecycleState fromState, TaskSpec[] ready, CandidateIdentity identity, AgentOrchestratorKernel? kernel)
    {
        foreach (var task in ready)
        {
            if (UnchangedCandidateRule.RecoveryFacts(goal, task, identity) is not { } recovery)
                continue;

            ResetUnchangedCandidateHold(goal.Id);
            var decision = UnchangedCandidatePolicy.Evaluate(recovery);
            if (kernel is null || decision.Action != UnchangedCandidateAction.Route)
            {
                return EscalateRecoveryRetry(goal, goalPrefix, policy, fromState, recovery,
                    kernel is null ? "decision-record-unavailable" : recovery.RecoveryRetry);
            }
            if (!goal.Timeline.Any(evt => evt.TickOutcome?.Decision is { Stage: UnchangedCandidatePolicy.StageName } recorded &&
                recorded.Reason == decision.Reason))
                kernel.RecordGoalPolicyDecision(goal.Id, decision.Reason,
                    new ConductorTickOutcomePayload("Executed", fromState.ToString(), null, decision.ToRecord()));
        }
        return null;
    }

    private ConductorAdvanceResult EscalateRecoveryRetry(Goal goal, string goalPrefix, ConductorAutonomyPolicy policy,
        GoalLifecycleState state, UnchangedCandidateFacts facts, string step)
    {
        ResetUnchangedCandidateHold(goal.Id);
        var decision = UnchangedCandidatePolicy.Evaluate(facts with { RecoveryRetry = step });
        RecordEscalation(goal, state, decision.Reason);
        return MakeResult(goal.Id.Value, goalPrefix, policy,
            new ConductorAdvanceOutcome.Escalated(state, decision.Reason) { Decision = decision.ToRecord() });
    }
}
