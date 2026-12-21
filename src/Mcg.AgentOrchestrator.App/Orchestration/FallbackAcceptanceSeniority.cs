using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using LiveAcceptanceAdmissionDecision = Mcg.AgentOrchestrator.App.Orchestration.ConductorBatchLoop.LiveAcceptanceAdmissionDecision;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class FallbackAcceptanceSeniority
{
    internal static void BeginWalk(
        ConductorDriver driver, AgentOrchestratorKernel kernel, int tick, ISet<GoalId> changedGoalIds,
        IReadOnlyList<Goal> eligible, IReadOnlyDictionary<string, GoalSnapshotCheckpointResult> checkpointHeldGoals,
        IReadOnlyDictionary<string, BatchSetAsideEntry> setAsideGoals, HashSet<string> completedGoals, HashSet<string> escalatedGoals)
    {
        var walkGoalIds = eligible.Select(goal => goal.Id).ToHashSet();
        ConductorTickStepLedger.Measure("begin-tick", () => driver.BeginTick(kernel, tick, changedGoalIds, IsEligible));

        bool IsEligible(Goal goal) => walkGoalIds.Contains(goal.Id) && !checkpointHeldGoals.ContainsKey(goal.Id.Value) &&
            !setAsideGoals.ContainsKey(goal.Id.Value) &&
            ParallelAcceptanceLifecycleEligibility.IsParallelAcceptanceInputEligible(goal, driver, kernel, completedGoals, escalatedGoals);
    }

    internal static LiveAcceptanceAdmissionDecision Apply(
        LiveAcceptanceAdmissionDecision admission,
        IReadOnlyCollection<Goal> goals,
        IReadOnlyList<ConductorParallelAcceptanceAttempt> attempts,
        string goalId,
        ConductorDriver? driver,
        Func<Goal, bool>? isWaiterEligible)
    {
        if (!admission.IsAdmitted)
        {
            return admission;
        }

        isWaiterEligible ??= goal => driver is null ||
            VerifiedAcceptanceEscalationDecision.TryHasUnresolvedPersistedVerifiedAcceptanceEscalation(goal, driver) == false;
        // Include the visited goal when relaunching a Verifying goal whose attempt is missing.
        var orderedWaiters = GoalSchedulingOrder.ForAcceptance(goals.Where(goal =>
            goal.Id.Value == goalId || (goal.Status == GoalStatus.Verified && isWaiterEligible(goal))));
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
