using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class ParallelAcceptanceWaiterSelection
{
    internal static Goal? SelectOldestWaiter(
        IReadOnlyList<Goal> orderedEligible,
        IReadOnlySet<string> liveAttemptGoalIds,
        Func<Goal, bool>? hasOperatorOwnedSoloRepairHold = null) =>
        orderedEligible.FirstOrDefault(goal => !liveAttemptGoalIds.Contains(goal.Id.Value) &&
            hasOperatorOwnedSoloRepairHold?.Invoke(goal) != true);

    internal static Goal? SelectForAdmission(
        IReadOnlyList<Goal> orderedEligible,
        IReadOnlySet<string> liveAttemptGoalIds,
        ConductorDriver driver) =>
        SelectOldestWaiter(orderedEligible, liveAttemptGoalIds, goal => HasOperatorOwnedSoloRepairHold(goal, driver));

    private static bool HasOperatorOwnedSoloRepairHold(Goal goal, ConductorDriver driver)
    {
        if (goal.Status != GoalStatus.Verified || driver._soloBaselineRepair is not { } repair) return false;

        try
        {
            var (candidate, main) = driver.ResolveCurrentAcceptanceHeads(goal);
            return repair.HasOperatorOwnedAdmissionHold(goal, candidate, main);
        }
        catch (Exception)
        {
            // Keep the waiter eligible for fairness when the hold cannot be read. Admission handles the read failure.
            return false;
        }
    }
}
