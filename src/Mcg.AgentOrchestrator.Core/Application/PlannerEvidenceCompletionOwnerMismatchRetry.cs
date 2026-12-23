namespace Mcg.AgentOrchestrator.Core;

internal static class PlannerEvidenceCompletionOwnerMismatchRetry
{
    internal static void Route(AgentOrchestratorKernel kernel, Goal goal, TaskId plannerId,
        PlannerWorkerOwnedOperatorEvidenceRefusal refusal)
    {
        var identity = FormattableString.Invariant(
            $"task={plannerId} brief=v{refusal.BriefVersion} criterion={refusal.CriterionIndex} key={refusal.EvidenceKey}");
        var routed = $"planner-evidence-owner-mismatch-completion-routed {identity}";
        var repeat = $"planner-evidence-owner-mismatch-completion-repeat {identity}";

        lock (kernel.PlannerEvidenceRequestLock)
        {
            if (HasNote(goal, plannerId, routed))
            {
                if (!HasNote(goal, plannerId, repeat))
                    kernel.RecordTaskNote(goal.Id, plannerId, repeat, CriteriaCorrectionSource.Escalation);
                return;
            }

            // The request consumes the allowance even when retry admission declines.
            kernel.RecordTaskNote(goal.Id, plannerId, routed, CriteriaCorrectionSource.Escalation);
            try
            {
                kernel.RetryTaskAutomatically(goal.Id, plannerId, refusal.Diagnostic, RetryCause.CriterionEvidenceOwnerMismatch);
            }
            catch (InvalidOperationException)
            {
                // The completion already recorded the rejection as Failed.
            }
        }
    }

    private static bool HasNote(Goal goal, TaskId plannerId, string note) =>
        goal.Timeline.Any(item => item.TaskId == plannerId && item.Kind == ProgressKind.TaskNote && item.Message == note);
}
