namespace Mcg.AgentOrchestrator.Core;

internal static class OperatorAnswerTranscriptionRoute
{
    private static AgentRole? TargetRole(HumanInputRequest request) =>
        request.EvidenceOwner?.Trim().ToLowerInvariant() switch
        {
            "developer" or "worker" => AgentRole.Developer,
            "tester" => AgentRole.Tester,
            "reviewer" => AgentRole.Reviewer,
            _ => null
        };

    internal static TaskSpec? LatestTarget(Goal goal, HumanInputRequest request) =>
        TargetRole(request) is { } role ? goal.Tasks.LastOrDefault(task => task.RequiredRole == role) : null;

    internal static bool Qualifies(Goal goal, HumanInputRequest request)
    {
        if (request.Kind != HumanWaitKind.ProspectiveAcceptanceEvidence ||
            !request.IsCompleted || request.WasDismissed || request.BriefSupersession is not null ||
            request.AuthoritativeAnswer is not { Origin: HumanInputAnswerOrigin.Operator, IsAutoDefaulted: false } answer ||
            answer.BriefVersion is int version && version != goal.AuthoritativeBrief.Version)
            return false;

        // Report recognition operates on open waits. Reconstruct only the request, never mutate history.
        return IsEligibleWait(goal, HumanInputRequest.FromSnapshot(request.ToSnapshot() with { IsCompleted = false }));
    }

    private static bool IsEligibleWait(Goal goal, HumanInputRequest request) =>
        request.Kind == HumanWaitKind.ProspectiveAcceptanceEvidence &&
        request.IsCurrentForBrief(goal.AuthoritativeBrief.Version) &&
        (TargetRole(request) switch
        {
            AgentRole.Developer => DeveloperReportWait.IsReportWait(goal, request),
            AgentRole.Tester or AgentRole.Reviewer => request.GoalId == goal.Id && !request.IsCompleted &&
                string.Equals(request.PlannerEvidence?.Availability, "post-implementation", StringComparison.OrdinalIgnoreCase) &&
                !DeveloperBuildReportEvidence.IsBuildReportRequest(request) &&
                ReportCriterionLookup.Find(goal, request.PlannerIdentity) is not null,
            _ => false
        });

    internal static TaskSpec? ValidateTarget(Goal goal, HumanInputRequest request,
        IEnumerable<HumanInputRequest> requests, Action<Goal> ensureGoalCanResumeWork,
        HumanInputAnswerOrigin origin = HumanInputAnswerOrigin.Operator, bool isAutoDefaulted = false)
    {
        if (origin != HumanInputAnswerOrigin.Operator || isAutoDefaulted ||
            !IsEligibleWait(goal, request) || LatestTarget(goal, request) is not { } target)
            return null;

        ensureGoalCanResumeWork(goal);
        if (target.Status == WorkTaskStatus.Running || target.LastProcess is { IsRunning: true })
            throw new InvalidOperationException($"Task '{target.Id}' is already running; refresh or cancel it before retrying.");
        if (PlannerEvidenceRecorder.HasCurrentBlockingHumanInput(goal, target, requests))
            throw new InvalidOperationException($"Task '{target.Id}' is waiting for human input; answer it before retrying.");
        TaskRetryValidation.EnsureNoRunningDownstreamTasks(goal, target);
        return target;
    }

    internal static bool TryAppend(TaskSpec target, HumanInputRequest request)
    {
        if (target.Status is not (WorkTaskStatus.Assigned or WorkTaskStatus.Pending))
            return false;

        var answer = request.AuthoritativeAnswer!;
        // The worker prompt requires a single feedback item matching the accepted message.
        var accepted = target.AcceptedRetryFeedback;
        var prior = accepted?.Message ?? string.Join("\n\n", target.CriterionRetryFeedback);
        var combined = string.IsNullOrEmpty(prior) ? answer.Text : $"{prior}\n\n---\n\n{answer.Text}";
        target.RecordCriterionRetryFeedback([combined], target.CriterionRetryFeedbackRoundAt);
        target.RecordAcceptedRetryFeedback(combined, accepted?.AcceptedAt ?? answer.AnsweredAt,
            accepted?.Source ?? CriteriaCorrectionSource.Operator, accepted?.Obligation);
        return true;
    }
}
