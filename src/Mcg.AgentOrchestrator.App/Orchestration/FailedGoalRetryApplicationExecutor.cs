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
        var recovery = UnchangedCandidateRule.IsRecoveryRetry(goalId, targetTaskId, decision);
        var applyingRetry = false;
        try
        {
            if (!string.IsNullOrWhiteSpace(decision.WarningMessage))
                recordTaskNote(goalId, targetTaskId, decision.WarningMessage);
            if (decision.Action == FailedGoalRecoveryAction.CriterionRetry)
                recordCriterionRetryFeedback(goalId, targetTaskId, buildCriterionFeedback());

            var cause = decision.RetryCause ?? throw new InvalidOperationException(
                $"Recovery action {decision.Action} must carry a typed retry cause.");
            TaskSpec retried;
            applyingRetry = true;
            if (decision.RetryCauseReceipt is { } receipt && retryTaskWithCauseReceipt is not null)
                retried = retryTaskWithCauseReceipt(goalId, targetTaskId, message, decision.RoundKind, cause, receipt);
            else
                retried = retryTask(goalId, targetTaskId, message, decision.RoundKind, cause);

            applyingRetry = false;
            if (recovery && retried.RequiredRole == AgentRole.Developer &&
                retried.VerificationHistory.LastOrDefault() is { AssignedScopeComplete: false, CandidateIdentity: not null } &&
                (retried.Id != targetTaskId || retried.Status is not (WorkTaskStatus.Pending or WorkTaskStatus.Assigned) ||
                 retried.PendingRetryCause != cause || retried.LatestRetryAt is null || retried.LastDispatch is not null))
                return "unchanged-candidate-recovery-retry-not-issued: retry admission failed";
        }
        catch (Exception ex) when (recovery && ex is InvalidOperationException or ArgumentException or KeyNotFoundException)
        {
            return $"unchanged-candidate-recovery-retry-not-issued: {ex.Message}";
        }
        catch (InvalidOperationException ex) when (
            applyingRetry && decision.Reason.StartsWith("ACTIONABLE_CANDIDATE_RED", StringComparison.Ordinal) &&
            ex.Message.Contains("running process", StringComparison.OrdinalIgnoreCase))
        {
            return ex.Message;
        }

        return null;
    }
}
