namespace Mcg.AgentOrchestrator.Core;

internal static class OperatorAnswerTranscriptionRoute
{
    internal static TaskSpec? LatestDeveloper(Goal goal) =>
        goal.Tasks.LastOrDefault(task => task.RequiredRole == AgentRole.Developer);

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
        DeveloperReportWait.IsReportWait(goal, request);

    internal static TaskSpec? ValidateTarget(Goal goal, HumanInputRequest request,
        IEnumerable<HumanInputRequest> requests, Action<Goal> ensureGoalCanResumeWork,
        HumanInputAnswerOrigin origin = HumanInputAnswerOrigin.Operator, bool isAutoDefaulted = false)
    {
        if (origin != HumanInputAnswerOrigin.Operator || isAutoDefaulted ||
            !IsEligibleWait(goal, request) || LatestDeveloper(goal) is not { } developer)
            return null;

        ensureGoalCanResumeWork(goal);
        if (developer.Status == WorkTaskStatus.Running || developer.LastProcess is { IsRunning: true })
            throw new InvalidOperationException($"Task '{developer.Id}' is already running; refresh or cancel it before retrying.");
        if (PlannerEvidenceRecorder.HasCurrentBlockingHumanInput(goal, developer, requests))
            throw new InvalidOperationException($"Task '{developer.Id}' is waiting for human input; answer it before retrying.");
        TaskRetryValidation.EnsureNoRunningDownstreamTasks(goal, developer);
        return developer;
    }

    internal static bool TryAppend(TaskSpec developer, HumanInputRequest request)
    {
        if (developer.Status is not (WorkTaskStatus.Assigned or WorkTaskStatus.Pending))
            return false;

        var answer = request.AuthoritativeAnswer!;
        // The worker prompt requires a single feedback item matching the accepted message.
        var accepted = developer.AcceptedRetryFeedback;
        var prior = accepted?.Message ?? string.Join("\n\n", developer.CriterionRetryFeedback);
        var combined = string.IsNullOrEmpty(prior) ? answer.Text : $"{prior}\n\n---\n\n{answer.Text}";
        developer.RecordCriterionRetryFeedback([combined], developer.CriterionRetryFeedbackRoundAt);
        developer.RecordAcceptedRetryFeedback(combined, accepted?.AcceptedAt ?? answer.AnsweredAt,
            accepted?.Source ?? CriteriaCorrectionSource.Operator, accepted?.Obligation);
        return true;
    }
}
