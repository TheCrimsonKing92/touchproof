using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using LiveAcceptanceAdmissionDecision = Mcg.AgentOrchestrator.App.Orchestration.ConductorBatchLoop.LiveAcceptanceAdmissionDecision;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class FallbackAcceptanceSeniority
{
    internal static LiveAcceptanceAdmissionDecision Apply(
        LiveAcceptanceAdmissionDecision admission,
        IReadOnlyCollection<Goal> goals,
        IReadOnlyList<ConductorParallelAcceptanceAttempt> attempts,
        string goalId,
        ConductorDriver? driver)
    {
        if (!admission.IsAdmitted)
        {
            return admission;
        }

        // Include the visited goal when relaunching a Verifying goal whose attempt is missing.
        var orderedWaiters = GoalSchedulingOrder.ForAcceptance(
            goals.Where(goal => goal.Status == GoalStatus.Verified || goal.Id.Value == goalId));
        var liveAttemptGoalIds = attempts.Select(attempt => attempt.GoalId).ToHashSet(StringComparer.Ordinal);
        var senior = driver is null
            ? ParallelAcceptanceWaiterSelection.SelectOldestWaiter(orderedWaiters, liveAttemptGoalIds)
            : ParallelAcceptanceWaiterSelection.SelectForAdmission(orderedWaiters, liveAttemptGoalIds, driver);
        if (senior is not null && senior.Id.Value != goalId)
        {
            return new LiveAcceptanceAdmissionDecision(
                false,
                $"Goal {senior.Id.Value} has seniority for the available acceptance slot. Retry on the next conduct tick.",
                ConductorHoldOwner.AcceptanceQueue);
        }

        return admission;
    }
}
