namespace Mcg.AgentOrchestrator.Core;

internal static class TerminalHumanInputCleanup
{
    internal static void Run(AgentOrchestratorKernel kernel, Goal goal, GoalStatus outcome,
        Action<Goal, TaskId?, string> appendReceipt)
    {
        lock (kernel.PlannerEvidenceRequestLock)
        {
            PlannerEvidenceWaitRetirement.Retire(kernel.HumanInputRequests,
                id => id == goal.Id ? goal : null, kernel.LifecycleClock.UtcNow, appendReceipt);
            foreach (var request in kernel.HumanInputRequests.Where(request =>
                         request.GoalId == goal.Id && !request.IsCompleted && request.IsDismissible))
            {
                request.Dismiss(kernel.LifecycleClock.UtcNow);
                appendReceipt(goal, request.TaskId, $"Dismissed human wait {request.Id.Value[..8]}: goal {outcome}.");
            }
        }
    }
}

internal static class PlannerEvidenceWaitRetirement
{
    // The kernel holds the request lock across both dismissal and the corresponding receipt.
    internal static int Retire(IEnumerable<HumanInputRequest> requests, Func<GoalId, Goal?> resolveGoal,
        DateTimeOffset now, Action<Goal, TaskId?, string> appendReceipt)
    {
        var count = 0;
        foreach (var request in requests)
        {
            if (request.IsCompleted || request.Kind != HumanWaitKind.ProspectiveAcceptanceEvidence ||
                request.PlannerIdentity is not { } identity || identity.GoalId != request.GoalId.Value ||
                request.PlannerEvidence is not { } evidence || resolveGoal(request.GoalId) is not { } goal)
                continue;

            var outcome = goal.Status;
            var transition = PlannerEvidenceWaitSpec.Transition(PlannerEvidenceWaitState.Open,
                new PlannerEvidenceWaitInput.GoalTerminal(outcome, evidence.Availability, HasPlannerIdentity: true));
            if (transition.Next != PlannerEvidenceWaitState.Retired)
                continue;

            request.Dismiss(now);
            appendReceipt(goal, request.TaskId, $"Retired Planner evidence wait {request.Id.Value}: goal {outcome}.");
            count++;
        }
        return count;
    }
}
