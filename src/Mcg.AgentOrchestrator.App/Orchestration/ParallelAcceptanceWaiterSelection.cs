using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;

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
        ConductorDriver driver,
        ConductorAutonomyPolicy policy) =>
        SelectOldestWaiter(orderedEligible, liveAttemptGoalIds, goal => HasOperatorOwnedSoloRepairHold(goal, driver, policy));

    private static bool HasOperatorOwnedSoloRepairHold(Goal goal, ConductorDriver driver, ConductorAutonomyPolicy policy)
    {
        if (goal.Status != GoalStatus.Verified) return false;

        // CreateSoloRepairHold assigns operator ownership to this current solo repair decline.
        SoloAcceptanceCandidatePreparation.TryBuild(driver, goal, policy, 0, out _, out var decline);
        return decline == SoloHoldReasons.RepairEvidenceRequired;
    }
}
