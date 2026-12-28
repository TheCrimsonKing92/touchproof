using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class FailedGoalRetryApplicationExecutor
{
    internal static string? Apply(
        GoalId goalId,
        TaskId targetTaskId,
        FailedGoalRecoveryDecision decision,
        Func<IReadOnlyList<string>> buildCriterionFeedback,
        Action<GoalId, TaskId, string> recordTaskNote,
        Func<GoalId, TaskId, IReadOnlyList<string>, int> recordCriterionRetryFeedback,
        Func<GoalId, TaskId, string, RetryRoundKind?, RetryCause, TaskSpec> retryTask,
        Func<GoalId, TaskId, string, RetryRoundKind?, RetryCause, TaskRetryCauseReceipt, TaskSpec>? retryTaskWithCauseReceipt = null)
    {
        var message = decision.Reason;
        var recovery = decision.Action == FailedGoalRecoveryAction.CriterionRetry &&
            decision.DiscriminatingEvidence == "real-worker-or-command-failure" &&
            decision.RetryCause == RetryCause.ContractClarification &&
            decision.Identity.TaskId == targetTaskId && decision.Identity.GoalId == goalId &&
            !string.IsNullOrEmpty(decision.Identity.AttemptIdentity);
        if (recovery)
            message += $"\nconductor_recovery_retry attempt={decision.Identity.AttemptIdentity}";

        try
        {
            if (!string.IsNullOrWhiteSpace(decision.WarningMessage))
                recordTaskNote(goalId, targetTaskId, decision.WarningMessage);
            if (decision.Action == FailedGoalRecoveryAction.CriterionRetry)
                recordCriterionRetryFeedback(goalId, targetTaskId, buildCriterionFeedback());

            var cause = decision.RetryCause ?? throw new InvalidOperationException(
                $"Recovery action {decision.Action} must carry a typed retry cause.");
            TaskSpec retried;
            if (decision.RetryCauseReceipt is { } receipt && retryTaskWithCauseReceipt is not null)
                retried = retryTaskWithCauseReceipt(goalId, targetTaskId, message, decision.RoundKind, cause, receipt);
            else
                retried = retryTask(goalId, targetTaskId, message, decision.RoundKind, cause);

            if (!recovery || retried.RequiredRole != AgentRole.Developer ||
                retried.VerificationHistory.LastOrDefault() is not { AssignedScopeComplete: false, CandidateIdentity: not null } verdict)
                return null;
            if (retried.Id != targetTaskId || retried.Status is not (WorkTaskStatus.Pending or WorkTaskStatus.Assigned) ||
                retried.PendingRetryCause != cause || retried.LatestRetryAt is null || retried.LastDispatch is not null)
                return "unchanged-candidate-recovery-retry-not-issued: retry admission failed";
            recordTaskNote(goalId, targetTaskId, UnchangedCandidateRule.RecoveryMarker(retried, verdict));
        }
        catch (Exception ex) when (recovery && ex is InvalidOperationException or ArgumentException or KeyNotFoundException)
        {
            return $"unchanged-candidate-recovery-retry-not-issued: {ex.Message}";
        }
        catch (InvalidOperationException ex) when (
            decision.Reason.StartsWith("ACTIONABLE_CANDIDATE_RED", StringComparison.Ordinal) &&
            ex.Message.Contains("running process", StringComparison.OrdinalIgnoreCase))
        {
            return ex.Message;
        }

        return null;
    }
}
